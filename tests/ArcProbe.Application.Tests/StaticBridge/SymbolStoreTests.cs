using ArcProbe.Application.StaticBridge;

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

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }
}
