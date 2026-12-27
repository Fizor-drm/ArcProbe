using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using ArcProbe.Domain.Diagnostics;
using ArcProbe.Domain.Schema;

namespace ArcProbe.Application.StaticBridge;

public enum SymbolStoreFailureKind
{
    InvalidCsv,
    DuplicateAddress,
    FileTooLarge,
    Unreadable,
}

public sealed class SymbolStoreException : Exception
{
    internal SymbolStoreException(
        string message,
        SymbolStoreFailureKind failureKind,
        string sourcePath,
        int? lineNumber,
        string code,
        Diagnostic diagnostic,
        Exception? innerException = null)
        : base(message, innerException)
    {
        FailureKind = failureKind;
        SourcePath = sourcePath;
        LineNumber = lineNumber;
        Code = code;
        DiagnosticCode = code;
        Diagnostic = diagnostic;
    }

    public SymbolStoreFailureKind FailureKind { get; }

    public string SourcePath { get; }

    public int? LineNumber { get; }

    public string Code { get; }

    public string DiagnosticCode { get; }

    public Diagnostic Diagnostic { get; }
}

public sealed record SymbolEntry
{
    public SymbolEntry(ulong address, string symbolName, string kind)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbolName);
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        Address = address;
        SymbolName = symbolName;
        Kind = kind;
    }

    public ulong Address { get; }

    public string SymbolName { get; }

    public string Kind { get; }

    public string Name => SymbolName;
}

public sealed class SymbolStore
{
    public const string DefaultFileName = SymbolCsvParser.DefaultFileName;
    public const string DuplicateAddressCode = SymbolCsvParser.DuplicateAddressCode;
    public const string InvalidCsvCode = SymbolCsvParser.InvalidCsvCode;
    public const int MaximumFileBytes = 8_388_608;
    private static readonly UTF8Encoding Utf8WithoutBom = new(false);

    private readonly IReadOnlyList<SymbolEntry> _symbols;
    private readonly IReadOnlyDictionary<ulong, SymbolEntry> _symbolsByAddress;

    public SymbolStore(IEnumerable<SymbolEntry> symbols)
        : this(symbols, "<memory>")
    {
    }

    private SymbolStore(IEnumerable<SymbolEntry> symbols, string sourcePath)
    {
        ArgumentNullException.ThrowIfNull(symbols);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);

        var byAddress = new Dictionary<ulong, SymbolEntry>();
        foreach (var symbol in symbols)
        {
            ArgumentNullException.ThrowIfNull(symbol);
            if (!byAddress.TryAdd(symbol.Address, symbol))
            {
                var diagnostic = SymbolCsvParser.CreateDuplicateAddressDiagnostic(
                    sourcePath,
                    lineNumber: null,
                    symbol.Address,
                    previousLineNumber: null);
                throw new SymbolStoreException(
                    $"{diagnostic.Code}: {diagnostic.Actual}.",
                    SymbolStoreFailureKind.DuplicateAddress,
                    sourcePath,
                    lineNumber: null,
                    diagnostic.Code,
                    diagnostic);
            }
        }

        var ordered = byAddress.Values
            .OrderBy(symbol => symbol.Address)
            .ToArray();
        _symbols = Array.AsReadOnly(ordered);
        _symbolsByAddress = new ReadOnlyDictionary<ulong, SymbolEntry>(byAddress);
        SourcePath = sourcePath;
    }

    public string SourcePath { get; }

    public IReadOnlyList<SymbolEntry> Symbols => _symbols;

    public static SymbolStore Parse(string csv, string sourcePath = "<memory>")
    {
        ArgumentNullException.ThrowIfNull(csv);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        var parsed = SymbolCsvParser.Parse(csv, SymbolCsvParseMode.Shared, sourcePath);
        ThrowIfIssues(parsed.Issues, sourcePath);
        return FromParsedRows(parsed.Rows, sourcePath);
    }

    public static SymbolStore Import(string csv, string sourcePath = "<memory>") =>
        Parse(csv, sourcePath);

    public static async Task<SymbolStore> LoadAsync(
        string filePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        cancellationToken.ThrowIfCancellationRequested();
        var fullPath = Path.GetFullPath(filePath);

        byte[] bytes;
        try
        {
            await using var stream = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 8192,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length > MaximumFileBytes)
            {
                throw FileTooLarge(fullPath);
            }

            bytes = new byte[checked((int)stream.Length)];
            await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SymbolStoreException)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw Unreadable(fullPath, exception);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var parsed = SymbolCsvParser.Parse(bytes, SymbolCsvParseMode.Shared, fullPath);
        ThrowIfIssues(parsed.Issues, fullPath);
        return FromParsedRows(parsed.Rows, fullPath);
    }

    public static Task<SymbolStore> ImportAsync(
        string filePath,
        CancellationToken cancellationToken = default) =>
        LoadAsync(filePath, cancellationToken);

    public string Export()
    {
        var rows = _symbols.Select(symbol => new SymbolCsvRow(
            symbol.Address,
            string.Create(
                CultureInfo.InvariantCulture,
                $"0x{symbol.Address:X8}"),
            symbol.SymbolName,
            symbol.Kind,
            lineNumber: 0));
        return SymbolCsvParser.Format(rows);
    }

    public string ToCsv() => Export();

    public void Export(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        File.WriteAllText(Path.GetFullPath(filePath), Export(), Utf8WithoutBom);
    }

    public Task SaveAsync(string filePath, CancellationToken cancellationToken = default) =>
        ExportAsync(filePath, cancellationToken);

    public async Task ExportAsync(
        string filePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        cancellationToken.ThrowIfCancellationRequested();
        await File.WriteAllTextAsync(
            Path.GetFullPath(filePath),
            Export(),
            Utf8WithoutBom,
            cancellationToken).ConfigureAwait(false);
    }

    public bool TryGetSymbol(ulong address, out SymbolEntry? symbol) =>
        _symbolsByAddress.TryGetValue(address, out symbol);

    public SymbolEntry? Find(ulong address)
    {
        _symbolsByAddress.TryGetValue(address, out var symbol);
        return symbol;
    }

    private static SymbolStore FromParsedRows(
        IEnumerable<SymbolCsvRow> rows,
        string sourcePath)
    {
        return new SymbolStore(
            rows.Select(row => new SymbolEntry(
                row.Address,
                row.SymbolName,
                row.Kind ?? throw new InvalidOperationException("A shared symbol row requires a kind."))),
            sourcePath);
    }

    private static void ThrowIfIssues(
        IReadOnlyList<SymbolCsvIssue> issues,
        string sourcePath)
    {
        if (issues.Count == 0)
        {
            return;
        }

        var issue = issues[0];
        var failureKind = issue.Kind == SymbolCsvIssueKind.DuplicateAddress
            ? SymbolStoreFailureKind.DuplicateAddress
            : SymbolStoreFailureKind.InvalidCsv;
        throw new SymbolStoreException(
            $"{issue.Diagnostic.Code}: {issue.Detail}.",
            failureKind,
            sourcePath,
            issue.LineNumber,
            issue.Diagnostic.Code,
            issue.Diagnostic);
    }

    private static SymbolStoreException FileTooLarge(string sourcePath)
    {
        var diagnostic = new Diagnostic(
            InvalidCsvCode,
            DiagnosticSeverity.Error,
            sourcePath,
            $"symbols.csv no larger than {MaximumFileBytes} bytes",
            "file exceeds the configured size limit",
            "Split or reduce the symbol table before retrying.");
        return new SymbolStoreException(
            $"{InvalidCsvCode}: symbols.csv exceeds {MaximumFileBytes} bytes.",
            SymbolStoreFailureKind.FileTooLarge,
            sourcePath,
            lineNumber: null,
            InvalidCsvCode,
            diagnostic);
    }

    private static SymbolStoreException Unreadable(string sourcePath, Exception innerException)
    {
        var diagnostic = new Diagnostic(
            InvalidCsvCode,
            DiagnosticSeverity.Error,
            sourcePath,
            "a readable symbols.csv file",
            "the file could not be read",
            "Check the path and file permissions before retrying.");
        return new SymbolStoreException(
            $"{InvalidCsvCode}: symbols.csv could not be read.",
            SymbolStoreFailureKind.Unreadable,
            sourcePath,
            lineNumber: null,
            InvalidCsvCode,
            diagnostic,
            innerException);
    }

}
