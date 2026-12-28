using ArcProbe.Application.StaticBridge;
using ArcProbe.Domain.Schema;

namespace ArcProbe.Application.Tests.StaticBridge;

public sealed class SymbolStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        "ArcProbe.Application.Tests",
        Guid.NewGuid().ToString("N"));

    public SymbolStoreTests()
    {
        Directory.CreateDirectory(_directory);
    }

    [Fact]
    public void ImportAndExport_SortByNumericAddressAndUseCanonicalAddressText()
    {
        const string csv =
            "address,symbolName,kind\n" +
            "0x004EBA0C,MenuIcon_Update,function\n" +
            "0x100,EarlyData,data\n" +
            "0x004EBA0A,MenuIcon_Reset,function\n";

        var store = SymbolStore.Import(csv);

        Assert.Equal([0x100UL, 0x004EBA0AUL, 0x004EBA0CUL], store.Symbols.Select(symbol => symbol.Address));
        Assert.Equal(
            "address,symbolName,kind\n" +
            "0x00000100,EarlyData,data\n" +
            "0x004EBA0A,MenuIcon_Reset,function\n" +
            "0x004EBA0C,MenuIcon_Update,function\n",
            store.Export());
    }

    [Fact]
    public void Import_RejectsDuplicateNumericAddressesWithStableCode()
    {
        const string csv =
            "address,symbolName,kind\n" +
            "0x004EBA0C,First,function\n" +
            "004eba0c,Second,function\n";

        var exception = Assert.Throws<SymbolStoreException>(() => SymbolStore.Import(csv, "synthetic.csv"));

        Assert.Equal("L5-SYMBOL-001", exception.Code);
        Assert.Equal("L5-SYMBOL-001", exception.Diagnostic.Code);
        Assert.Equal(SymbolStoreFailureKind.DuplicateAddress, exception.FailureKind);
        Assert.Equal(3, exception.LineNumber);
        Assert.Equal("synthetic.csv#line=3", exception.Diagnostic.Location);
        Assert.StartsWith("L5-SYMBOL-001:", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LoadAndExport_RoundTripQuotedFieldsWithoutChangingSourceFile()
    {
        var sourcePath = Path.Combine(_directory, "symbols.csv");
        var exportedPath = Path.Combine(_directory, "exported.csv");
        const string csv =
            "address,symbolName,kind\n" +
            "0x00000100,\"Menu, \"\"Main\"\"\",function\n";
        await File.WriteAllTextAsync(sourcePath, csv);
        var originalBytes = await File.ReadAllBytesAsync(sourcePath);

        var store = await SymbolStore.LoadAsync(sourcePath);
        await store.ExportAsync(exportedPath);
        var reloaded = await SymbolStore.LoadAsync(exportedPath);

        var symbol = Assert.Single(reloaded.Symbols);
        Assert.Equal("Menu, \"Main\"", symbol.SymbolName);
        Assert.Equal(csv, await File.ReadAllTextAsync(exportedPath));
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(sourcePath));
    }

    [Fact]
    public async Task ExportAndSchemaRegistry_ShareCanonicalImportContract()
    {
        const string csv =
            "address,symbolName,kind\n" +
            "0x004EBA0C,MenuIcon_Update,function\n" +
            "0x100,EarlyData,data\n";
        var store = SymbolStore.Import(csv);
        await WriteSchemaSupportFilesAsync();
        var symbolsPath = Path.Combine(_directory, "symbols.csv");
        await File.WriteAllTextAsync(symbolsPath, store.Export());

        var registry = await SchemaRegistry.LoadAsync(_directory);

        Assert.Empty(registry.Diagnostics);
        Assert.Equal("MenuIcon_Update", registry.Symbols["0x004EBA0C"]);
        Assert.Equal("EarlyData", registry.Symbols["0x00000100"]);
        Assert.Equal(store.Export(), SymbolCsvParser.Format(
            store.Symbols.Select(symbol => new SymbolCsvRow(
                symbol.Address,
                $"0x{symbol.Address:X8}",
                symbol.SymbolName,
                symbol.Kind,
                lineNumber: 0))));
    }

    [Fact]
    public async Task DuplicateAddressDiagnostic_IsIdenticalThroughSymbolStoreAndSchemaRegistry()
    {
        const string duplicateCsv =
            "address,symbolName,kind\n" +
            "0x004EBA0C,First,function\n" +
            "004eba0c,Second,function\n";
        await WriteSchemaSupportFilesAsync();
        var symbolsPath = Path.Combine(_directory, "symbols.csv");
        await File.WriteAllTextAsync(symbolsPath, duplicateCsv);

        var exception = Assert.Throws<SymbolStoreException>(
            () => SymbolStore.Import(duplicateCsv, symbolsPath));
        var registry = await SchemaRegistry.LoadAsync(_directory);
        var registryDiagnostic = Assert.Single(registry.Diagnostics);

        Assert.Equal("L5-SYMBOL-001", registryDiagnostic.Code);
        Assert.Equal(exception.Diagnostic, registryDiagnostic);
        Assert.Equal(symbolsPath + "#line=3", registryDiagnostic.Location);
    }

    [Fact]
    public async Task MalformedAndInvalidUtf8Symbols_ProduceStableLineDiagnostics()
    {
        await WriteSchemaSupportFilesAsync();
        var symbolsPath = Path.Combine(_directory, "symbols.csv");
        await File.WriteAllTextAsync(
            symbolsPath,
            "address,symbolName,kind\n0x100,Valid,function\n0x200,\"unterminated,function\n");

        var malformed = await Assert.ThrowsAsync<SymbolStoreException>(
            () => SymbolStore.LoadAsync(symbolsPath));
        var malformedRegistry = await SchemaRegistry.LoadAsync(_directory);

        Assert.Equal(SymbolStore.InvalidCsvCode, malformed.Code);
        Assert.Equal(3, malformed.LineNumber);
        Assert.Contains(
            malformedRegistry.Diagnostics,
            diagnostic => diagnostic.Code == SchemaRegistry.MalformedRequiredDataCode &&
                diagnostic.Location == $"{symbolsPath}#line=3");

        await File.WriteAllBytesAsync(symbolsPath, [0xFF, 0xFE, 0xFD]);
        var invalidUtf8 = await Assert.ThrowsAsync<SymbolStoreException>(
            () => SymbolStore.LoadAsync(symbolsPath));
        var invalidUtf8Registry = await SchemaRegistry.LoadAsync(_directory);

        Assert.Equal(SymbolStore.InvalidCsvCode, invalidUtf8.Code);
        Assert.Contains(
            invalidUtf8Registry.Diagnostics,
            diagnostic => diagnostic.Code == SchemaRegistry.MalformedRequiredDataCode &&
                diagnostic.Actual == "symbols.csv must be valid UTF-8");
    }

    private async Task WriteSchemaSupportFilesAsync()
    {
        await File.WriteAllTextAsync(
            Path.Combine(_directory, "crc32.json"),
            "{}");
        await File.WriteAllTextAsync(
            Path.Combine(_directory, "methodMapping.json"),
            "{}");
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }
}
