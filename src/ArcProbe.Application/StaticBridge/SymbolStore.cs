using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using ArcProbe.Domain.Diagnostics;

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
    public const string DefaultFileName = "symbols.csv";
    public const string DuplicateAddressCode = "L5-SYMBOL-001";
    public const string InvalidCsvCode = "L5-SYMBOL-002";
    public const int MaximumFileBytes = 8_388_608;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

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
                throw DuplicateAddress(sourcePath, lineNumber: null, symbol.Address);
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

        if (csv.Length > 0 && csv[0] == '\uFEFF')
        {
            csv = csv[1..];
        }

        var records = ParseRecords(csv, sourcePath);
        var headerIndex = 0;
        while (headerIndex < records.Count && IsBlankRecord(records[headerIndex]))
        {
            headerIndex++;
        }

        if (headerIndex == records.Count)
        {
            throw InvalidCsv(sourcePath, lineNumber: 1, "symbols.csv is empty");
        }

        var header = records[headerIndex];
        if (header.Fields.Length != 3 ||
            !string.Equals(header.Fields[0], "address", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(header.Fields[1], "symbolName", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(header.Fields[2], "kind", StringComparison.OrdinalIgnoreCase))
        {
            throw InvalidCsv(
                sourcePath,
                header.LineNumber,
                "the header must be address,symbolName,kind");
        }

        var symbols = new List<SymbolEntry>();
        var addresses = new Dictionary<ulong, int>();
        for (var index = headerIndex + 1; index < records.Count; index++)
        {
            var record = records[index];
            if (IsBlankRecord(record))
            {
                continue;
            }

            if (record.Fields.Length != 3)
            {
                throw InvalidCsv(
                    sourcePath,
                    record.LineNumber,
                    "each symbol row must contain address, symbolName, and kind fields");
            }

            var addressText = record.Fields[0].Trim();
            var symbolName = record.Fields[1].Trim();
            var kind = record.Fields[2].Trim();
            if (!TryParseHexAddress(addressText, out var address))
            {
                throw InvalidCsv(
                    sourcePath,
                    record.LineNumber,
                    "symbol addresses must be hexadecimal numbers");
            }

            if (string.IsNullOrWhiteSpace(symbolName) || string.IsNullOrWhiteSpace(kind))
            {
                throw InvalidCsv(
                    sourcePath,
                    record.LineNumber,
                    "symbol names and kinds must be non-empty");
            }

            if (addresses.TryGetValue(address, out var previousLine))
            {
                throw DuplicateAddress(
                    sourcePath,
                    record.LineNumber,
                    address,
                    previousLine);
            }

            addresses.Add(address, record.LineNumber);
            symbols.Add(new SymbolEntry(address, symbolName, kind));
        }

        return new SymbolStore(symbols, sourcePath);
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

        string csv;
        try
        {
            csv = StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException exception)
        {
            throw InvalidCsv(fullPath, lineNumber: null, "symbols.csv must be valid UTF-8", exception);
        }

        return Parse(csv, fullPath);
    }

    public static Task<SymbolStore> ImportAsync(
        string filePath,
        CancellationToken cancellationToken = default) =>
        LoadAsync(filePath, cancellationToken);

    public string Export()
    {
        var builder = new StringBuilder();
        builder.Append("address,symbolName,kind\n");
        foreach (var symbol in _symbols)
        {
            builder.Append(string.Create(
                CultureInfo.InvariantCulture,
                $"0x{symbol.Address:X8}"));
            builder.Append(',');
            builder.Append(EscapeCsv(symbol.SymbolName));
            builder.Append(',');
            builder.Append(EscapeCsv(symbol.Kind));
            builder.Append('\n');
        }

        return builder.ToString();
    }

    public string ToCsv() => Export();

    public void Export(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        File.WriteAllText(Path.GetFullPath(filePath), Export(), StrictUtf8);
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
            StrictUtf8,
            cancellationToken).ConfigureAwait(false);
    }

    public bool TryGetSymbol(ulong address, out SymbolEntry? symbol) =>
        _symbolsByAddress.TryGetValue(address, out symbol);

    public SymbolEntry? Find(ulong address)
    {
        _symbolsByAddress.TryGetValue(address, out var symbol);
        return symbol;
    }

    private static List<CsvRecord> ParseRecords(string csv, string sourcePath)
    {
        var records = new List<CsvRecord>();
        var fields = new List<string>();
        var field = new StringBuilder();
        var inQuotes = false;
        var quoteClosed = false;
        var lineNumber = 1;
        var recordLineNumber = 1;

        for (var index = 0; index < csv.Length; index++)
        {
            var character = csv[index];
            if (inQuotes)
            {
                if (character == '"')
                {
                    if (index + 1 < csv.Length && csv[index + 1] == '"')
                    {
                        field.Append('"');
                        index++;
                    }
                    else
                    {
                        inQuotes = false;
                        quoteClosed = true;
                    }
                }
                else
                {
                    field.Append(character);
                    if (character == '\n')
                    {
                        lineNumber++;
                    }
                }

                continue;
            }

            if (quoteClosed && character is not (',' or '\r' or '\n'))
            {
                throw InvalidCsv(
                    sourcePath,
                    lineNumber,
                    "unexpected characters must follow a closing quote with a comma or line ending");
            }

            if (character == '"')
            {
                if (field.Length != 0)
                {
                    throw InvalidCsv(sourcePath, lineNumber, "quotes must begin a CSV field");
                }

                inQuotes = true;
            }
            else if (character == ',')
            {
                fields.Add(field.ToString());
                field.Clear();
                quoteClosed = false;
            }
            else if (character is '\r' or '\n')
            {
                if (character == '\r' && index + 1 < csv.Length && csv[index + 1] == '\n')
                {
                    index++;
                }

                fields.Add(field.ToString());
                field.Clear();
                quoteClosed = false;
                records.Add(new CsvRecord(fields.ToArray(), recordLineNumber));
                fields.Clear();
                lineNumber++;
                recordLineNumber = lineNumber;
            }
            else
            {
                field.Append(character);
            }
        }

        if (inQuotes)
        {
            throw InvalidCsv(sourcePath, lineNumber, "the final CSV field has an unterminated quote");
        }

        if (field.Length > 0 || fields.Count > 0)
        {
            fields.Add(field.ToString());
            records.Add(new CsvRecord(fields.ToArray(), recordLineNumber));
        }

        return records;
    }

    private static bool IsBlankRecord(CsvRecord record) =>
        record.Fields.All(string.IsNullOrWhiteSpace);

    private static bool TryParseHexAddress(string text, out ulong address)
    {
        address = 0;
        var value = text;
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            value = value[2..];
        }

        return value.Length is > 0 and <= 16 &&
            ulong.TryParse(value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out address);
    }

    private static string EscapeCsv(string value)
    {
        if (value.IndexOf(',') < 0 &&
            value.IndexOf('"') < 0 &&
            value.IndexOf('\r') < 0 &&
            value.IndexOf('\n') < 0 &&
            !char.IsWhiteSpace(value[0]) &&
            !char.IsWhiteSpace(value[^1]))
        {
            return value;
        }

        return $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
    }

    private static SymbolStoreException DuplicateAddress(
        string sourcePath,
        int? lineNumber,
        ulong address,
        int? previousLine = null)
    {
        var addressText = string.Create(CultureInfo.InvariantCulture, $"0x{address:X8}");
        var detail = previousLine is null
            ? $"duplicate numeric address {addressText}"
            : $"duplicate numeric address {addressText}; first declared on line {previousLine}";
        var location = lineNumber is null
            ? sourcePath
            : $"{sourcePath}#line={lineNumber}";
        var diagnostic = new Diagnostic(
            DuplicateAddressCode,
            DiagnosticSeverity.Error,
            location,
            "unique numeric symbol addresses",
            detail,
            "Remove or merge the duplicate symbol row.");
        return new SymbolStoreException(
            $"{DuplicateAddressCode}: {detail}.",
            SymbolStoreFailureKind.DuplicateAddress,
            sourcePath,
            lineNumber,
            DuplicateAddressCode,
            diagnostic);
    }

    private static SymbolStoreException InvalidCsv(
        string sourcePath,
        int? lineNumber,
        string detail,
        Exception? innerException = null)
    {
        var location = lineNumber is null
            ? sourcePath
            : $"{sourcePath}#line={lineNumber}";
        var diagnostic = new Diagnostic(
            InvalidCsvCode,
            DiagnosticSeverity.Error,
            location,
            "address,symbolName,kind rows with numeric addresses",
            detail,
            "Correct the symbols.csv row and retry the import.");
        return new SymbolStoreException(
            $"{InvalidCsvCode}: {detail}.",
            SymbolStoreFailureKind.InvalidCsv,
            sourcePath,
            lineNumber,
            InvalidCsvCode,
            diagnostic,
            innerException);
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

    private sealed record CsvRecord(string[] Fields, int LineNumber);
}
