using ArcProbe.Domain.Diagnostics;
using ArcProbe.Domain.Identifiers;
using ArcProbe.Domain.Schema;

namespace ArcProbe.Domain.Tests.Schema;

public sealed class SchemaRegistryTests : IDisposable
{
    private readonly string _schemaDirectory = Path.Combine(
        Path.GetTempPath(),
        "arcprobe-domain-tests",
        Guid.NewGuid().ToString("N"));

    public SchemaRegistryTests()
    {
        Directory.CreateDirectory(_schemaDirectory);
    }

    [Fact]
    public async Task LoadAsyncResolvesCrc32AndLoadsDictionaries()
    {
        await File.WriteAllTextAsync(
            Path.Combine(_schemaDirectory, "crc32.json"),
            """
            {
              "1234ABCD": "face_icon.xi",
              "0xDEADBEEF": { "name": "menu_icon.xi", "unknown": true }
            }
            """);
        await File.WriteAllTextAsync(
            Path.Combine(_schemaDirectory, "methodMapping.json"),
            """{ "sub15470": "DrawMenuIcon", "sub00001": { "value": "SelectCell" } }""");
        await File.WriteAllTextAsync(
            Path.Combine(_schemaDirectory, "symbols.csv"),
            "Address,Name,Unknown\n0x08001000,DrawMenuIcon,ignored\n");

        var registry = await SchemaRegistry.LoadAsync(_schemaDirectory, CancellationToken.None);

        Assert.Equal("face_icon.xi", registry.ResolveCrc32Name(Crc32Id.FromUInt32(0x1234ABCD)));
        Assert.Equal("menu_icon.xi", registry.ResolveCrc32Name(0xDEADBEEF));
        Assert.Equal("DrawMenuIcon", registry.MethodMappings["sub15470"]);
        Assert.Equal("SelectCell", registry.MethodMappings["sub00001"]);
        Assert.Equal("DrawMenuIcon", registry.Symbols["0x08001000"]);
        Assert.Empty(registry.Diagnostics);
    }

    [Fact]
    public async Task LoadAsyncWarnsWhenOptionalCrc32DictionaryIsAbsent()
    {
        await WriteRequiredFilesAsync();

        var registry = await SchemaRegistry.LoadAsync(_schemaDirectory, CancellationToken.None);

        var warning = Assert.Single(registry.Diagnostics);
        Assert.Equal(SchemaRegistry.MissingOptionalFileCode, warning.Code);
        Assert.Equal(DiagnosticSeverity.Warning, warning.Severity);
        Assert.Equal(Path.Combine(_schemaDirectory, "crc32.json"), warning.Location);
        Assert.Null(registry.ResolveCrc32Name(Crc32Id.FromUInt32(0x1234ABCD)));
    }

    [Fact]
    public async Task LoadAsyncWarnsForMalformedUnknownOptionalDictionaryWithoutThrowing()
    {
        await WriteRequiredFilesAsync();
        await File.WriteAllTextAsync(Path.Combine(_schemaDirectory, "custom-items.json"), "{ not-json");

        var registry = await SchemaRegistry.LoadAsync(_schemaDirectory, CancellationToken.None);

        Assert.Contains(
            registry.Diagnostics,
            diagnostic => diagnostic.Code == SchemaRegistry.MalformedOptionalDataCode &&
                          diagnostic.Severity == DiagnosticSeverity.Warning &&
                          diagnostic.Location == Path.Combine(_schemaDirectory, "custom-items.json"));
    }

    [Fact]
    public async Task LoadAsyncReportsMalformedRequiredDataWithStableDiagnostics()
    {
        await File.WriteAllTextAsync(Path.Combine(_schemaDirectory, "crc32.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(_schemaDirectory, "methodMapping.json"), "{ broken");
        await File.WriteAllTextAsync(
            Path.Combine(_schemaDirectory, "symbols.csv"),
            "Address,Name\n0x08001000,\n");

        var registry = await SchemaRegistry.LoadAsync(_schemaDirectory, CancellationToken.None);

        Assert.Contains(
            registry.Diagnostics,
            diagnostic => diagnostic.Code == SchemaRegistry.MalformedRequiredDataCode &&
                          diagnostic.Severity == DiagnosticSeverity.Error &&
                          diagnostic.Location == Path.Combine(_schemaDirectory, "methodMapping.json"));
        Assert.Contains(
            registry.Diagnostics,
            diagnostic => diagnostic.Code == SchemaRegistry.MalformedRequiredDataCode &&
                          diagnostic.Severity == DiagnosticSeverity.Error &&
                          diagnostic.Location == $"{Path.Combine(_schemaDirectory, "symbols.csv")}#line=2");
        Assert.Empty(registry.MethodMappings);
        Assert.Empty(registry.Symbols);
    }

    [Fact]
    public async Task RegistryCollectionsAreReadOnlyAndIndependentOfProfileInput()
    {
        await WriteRequiredFilesAsync();
        var optionalFiles = new List<string> { "crc32.json" };
        var profile = new SchemaRegistryProfile(_schemaDirectory, optionalDictionaryFileNames: optionalFiles);
        optionalFiles.Clear();

        var registry = await SchemaRegistry.LoadAsync(profile, CancellationToken.None);

        Assert.True(registry.MethodMappings is IReadOnlyDictionary<string, string>);
        var methodMappings = Assert.IsAssignableFrom<ICollection<KeyValuePair<string, string>>>(registry.MethodMappings);
        Assert.True(methodMappings.IsReadOnly);
        Assert.Throws<NotSupportedException>(() => methodMappings.Add(
            new KeyValuePair<string, string>("sub99999", "ShouldFail")));
        Assert.Equal("DrawMenuIcon", registry.MethodMappings["sub15470"]);
    }

    [Fact]
    public async Task LoadAsyncLoadsIdDictionaryAndResolvesId()
    {
        await WriteRequiredFilesAsync();
        await File.WriteAllTextAsync(Path.Combine(_schemaDirectory, "crc32.json"), "{}");
        await File.WriteAllTextAsync(
            Path.Combine(_schemaDirectory, "items.json"),
            """{ "1": "Potion", "2": { "name": "Herb", "unknown": true } }""");

        var registry = await SchemaRegistry.LoadAsync(_schemaDirectory, CancellationToken.None);

        Assert.True(registry.TryResolveId("items", "1", out var potion));
        Assert.Equal("Potion", potion);
        Assert.True(registry.TryResolveId("items", "2", out var herb));
        Assert.Equal("Herb", herb);
        Assert.False(registry.TryResolveId("items", "3", out var missing));
        Assert.Null(missing);
        Assert.Empty(registry.Diagnostics);
    }

    [Theory]
    [InlineData("Address,Name\n0x08001000,ValidSymbol\nnot-an-address,InvalidSymbol\n")]
    [InlineData("Name,Address\nValidSymbol,0x08001000\nInvalidSymbol,not-an-address\n")]
    public async Task LoadAsyncRejectsNonHexadecimalSymbolAddressesInAnyColumnOrder(string symbolsCsv)
    {
        await WriteRequiredFilesAsync();
        await File.WriteAllTextAsync(Path.Combine(_schemaDirectory, "crc32.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(_schemaDirectory, "symbols.csv"), symbolsCsv);

        var registry = await SchemaRegistry.LoadAsync(_schemaDirectory, CancellationToken.None);

        Assert.Contains(
            registry.Diagnostics,
            diagnostic => diagnostic.Code == SchemaRegistry.MalformedRequiredDataCode &&
                          diagnostic.Severity == DiagnosticSeverity.Error &&
                          diagnostic.Location == $"{Path.Combine(_schemaDirectory, "symbols.csv")}#line=3");
        Assert.Equal("ValidSymbol", Assert.Single(registry.Symbols).Value);
        Assert.Equal("0x08001000", Assert.Single(registry.Symbols).Key);
    }

    private Task WriteRequiredFilesAsync()
    {
        return Task.WhenAll(
            File.WriteAllTextAsync(
                Path.Combine(_schemaDirectory, "methodMapping.json"),
                """{ "sub15470": "DrawMenuIcon" }"""),
            File.WriteAllTextAsync(
                Path.Combine(_schemaDirectory, "symbols.csv"),
                "Address,Name\n0x08001000,DrawMenuIcon\n"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_schemaDirectory))
        {
            Directory.Delete(_schemaDirectory, recursive: true);
        }
    }
}
