using System.Globalization;
using System.Text;
using ArcProbe.Domain.Diagnostics;

namespace ArcProbe.Domain.Schema;

public enum SymbolCsvParseMode
{
    Shared,
    Schema,
}

public enum SymbolCsvIssueKind
{
    Malformed,
    DuplicateAddress,
    Empty,
    InvalidUtf8,
}

public sealed record SymbolCsvRow
{
    public SymbolCsvRow(
        ulong address,
        string addressText,
        string symbolName,
        string? kind,
        int lineNumber)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(addressText);
        ArgumentException.ThrowIfNullOrWhiteSpace(symbolName);
        if (kind is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        }

        Address = address;
        AddressText = addressText;
        SymbolName = symbolName;
        Kind = kind;
        LineNumber = lineNumber;
    }

    public ulong Address { get; }

    public string AddressText { get; }

    public string SymbolName { get; }

    public string? Kind { get; }

    public int LineNumber { get; }
}

public sealed record SymbolCsvIssue(
    SymbolCsvIssueKind Kind,
    string Detail,
    int? LineNumber,
    ulong? Address,
    int? PreviousLineNumber,
    Diagnostic Diagnostic);

public sealed record SymbolCsvParseResult
{
    public SymbolCsvParseResult(
        IEnumerable<SymbolCsvRow> rows,
        IEnumerable<SymbolCsvIssue> issues)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(issues);
        Rows = Array.AsReadOnly(rows.ToArray());
        Issues = Array.AsReadOnly(issues.ToArray());
    }

    public IReadOnlyList<SymbolCsvRow> Rows { get; }

    public IReadOnlyList<SymbolCsvIssue> Issues { get; }
}

public static class SymbolCsvParser
{
    public const string DefaultFileName = "symbols.csv";
    public const string DuplicateAddressCode = "L5-SYMBOL-001";
    public const string InvalidCsvCode = "L5-SYMBOL-002";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static SymbolCsvParseResult Parse(
        ReadOnlySpan<byte> utf8,
        SymbolCsvParseMode mode,
        string sourcePath = "<memory>")
    {
        string csv;
        try
        {
            csv = StrictUtf8.GetString(utf8);
        }
        catch (DecoderFallbackException)
        {
            var issue = CreateIssue(
                SymbolCsvIssueKind.InvalidUtf8,
                sourcePath,
                lineNumber: null,
                "symbols.csv must be valid UTF-8",
                address: null,
                previousLineNumber: null);
            return new SymbolCsvParseResult([], [issue]);
        }

        return Parse(csv, mode, sourcePath);
    }

    public static SymbolCsvParseResult Parse(
        string csv,
        SymbolCsvParseMode mode,
        string sourcePath = "<memory>")
    {
        ArgumentNullException.ThrowIfNull(csv);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        if (csv.Length > 0 && csv[0] == '\uFEFF')
        {
            csv = csv[1..];
        }

        var issues = new List<SymbolCsvIssue>();
        var records = ParseRecords(csv, mode, sourcePath, issues);
        var dataRecords = records
            .Where(record => !IsIgnoredRecord(record, mode))
            .ToArray();
        if (dataRecords.Length == 0)
        {
            issues.Add(CreateMalformedIssue(
                sourcePath,
                lineNumber: 1,
                mode == SymbolCsvParseMode.Shared
                    ? "symbols.csv is empty"
                    : "symbols.csv must contain at least one symbol"));
            return new SymbolCsvParseResult([], issues);
        }

        var addressIndex = 0;
        var nameIndex = 1;
        var kindIndex = mode == SymbolCsvParseMode.Shared ? 2 : -1;
        var firstRowIndex = 0;

        if (mode == SymbolCsvParseMode.Shared)
        {
            if (!IsSharedHeader(dataRecords[0]))
            {
                issues.Add(CreateMalformedIssue(
                    sourcePath,
                    dataRecords[0].LineNumber,
                    "the header must be address,symbolName,kind"));
                return new SymbolCsvParseResult([], issues);
            }

            firstRowIndex = 1;
        }
        else
        {
            var header = FindSchemaHeader(dataRecords[0]);
            if (header.Recognized)
            {
                firstRowIndex = 1;
                if (header.Address < 0 || header.Name < 0)
                {
                    issues.Add(CreateMalformedIssue(
                        sourcePath,
                        dataRecords[0].LineNumber,
                        "the header must contain address and name columns"));
                }
                else
                {
                    addressIndex = header.Address;
                    nameIndex = header.Name;
                    kindIndex = header.Kind;
                }
            }
            else if (dataRecords[0].Fields.Length >= 2 &&
                     !TryParseHexAddress(dataRecords[0].Fields[0].Trim(), out _) &&
                     TryParseHexAddress(dataRecords[0].Fields[1].Trim(), out _))
            {
                addressIndex = 1;
                nameIndex = 0;
            }
        }

        var rows = new List<SymbolCsvRow>();
        var firstLines = new Dictionary<ulong, int>();
        for (var index = firstRowIndex; index < dataRecords.Length; index++)
        {
            var record = dataRecords[index];
            var requiredFieldCount = Math.Max(addressIndex, Math.Max(nameIndex, kindIndex)) + 1;
            if ((mode == SymbolCsvParseMode.Shared && record.Fields.Length != 3) ||
                record.Fields.Length < requiredFieldCount)
            {
                issues.Add(CreateMalformedIssue(
                    sourcePath,
                    record.LineNumber,
                    mode == SymbolCsvParseMode.Shared
                        ? "each symbol row must contain address, symbolName, and kind fields"
                        : "each symbol row must contain address and name fields"));
                continue;
            }

            var addressText = record.Fields[addressIndex].Trim();
            var symbolName = record.Fields[nameIndex].Trim();
            var kind = kindIndex >= 0 ? record.Fields[kindIndex].Trim() : null;
            if (string.IsNullOrWhiteSpace(addressText) || string.IsNullOrWhiteSpace(symbolName))
            {
                issues.Add(CreateMalformedIssue(
                    sourcePath,
                    record.LineNumber,
                    "symbol addresses and names must be non-empty"));
                continue;
            }

            if (!TryParseHexAddress(addressText, out var address))
            {
                issues.Add(CreateMalformedIssue(
                    sourcePath,
                    record.LineNumber,
                    "symbol address must be numeric hexadecimal"));
                continue;
            }

            if (mode == SymbolCsvParseMode.Shared && string.IsNullOrWhiteSpace(kind))
            {
                issues.Add(CreateMalformedIssue(
                    sourcePath,
                    record.LineNumber,
                    "symbol kinds must be non-empty"));
                continue;
            }

            if (firstLines.TryGetValue(address, out var previousLineNumber))
            {
                issues.Add(CreateIssue(
                    SymbolCsvIssueKind.DuplicateAddress,
                    sourcePath,
                    record.LineNumber,
                    CreateDuplicateDetail(address, previousLineNumber),
                    address,
                    previousLineNumber));
                continue;
            }

            firstLines.Add(address, record.LineNumber);
            rows.Add(new SymbolCsvRow(
                address,
                addressText,
                symbolName,
                kind,
                record.LineNumber));
        }

        if (mode == SymbolCsvParseMode.Schema && rows.Count == 0)
        {
            issues.Add(CreateIssue(
                SymbolCsvIssueKind.Empty,
                sourcePath,
                lineNumber: null,
                "symbols.csv must contain at least one symbol",
                address: null,
                previousLineNumber: null));
        }

        return new SymbolCsvParseResult(rows, issues);
    }

    public static string Format(IEnumerable<SymbolCsvRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var builder = new StringBuilder();
        builder.Append("address,symbolName,kind\n");
        foreach (var row in rows.OrderBy(row => row.Address))
        {
            ArgumentNullException.ThrowIfNull(row);
            if (row.Kind is null)
            {
                throw new ArgumentException("Every formatted symbol row requires a kind.", nameof(rows));
            }

            builder.Append(string.Create(
                CultureInfo.InvariantCulture,
                $"0x{row.Address:X8}"));
            builder.Append(',');
            builder.Append(EscapeCsv(row.SymbolName));
            builder.Append(',');
            builder.Append(EscapeCsv(row.Kind));
            builder.Append('\n');
        }

        return builder.ToString();
    }

    public static Diagnostic CreateDuplicateAddressDiagnostic(
        string sourcePath,
        int? lineNumber,
        ulong address,
        int? previousLineNumber)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        return CreateIssue(
            SymbolCsvIssueKind.DuplicateAddress,
            sourcePath,
            lineNumber,
            CreateDuplicateDetail(address, previousLineNumber),
            address,
            previousLineNumber).Diagnostic;
    }

    private static List<CsvRecord> ParseRecords(
        string csv,
        SymbolCsvParseMode mode,
        string sourcePath,
        List<SymbolCsvIssue> issues)
    {
        var records = new List<CsvRecord>();
        var fields = new List<string>();
        var field = new StringBuilder();
        var inQuotes = false;
        var quoteClosed = false;
        var quoteStartLine = 1;
        var inComment = false;
        var lineNumber = 1;
        var recordLineNumber = 1;

        for (var index = 0; index < csv.Length; index++)
        {
            var character = csv[index];
            if (inComment)
            {
                if (character is '\r' or '\n')
                {
                    if (character == '\r' && index + 1 < csv.Length && csv[index + 1] == '\n')
                    {
                        index++;
                    }

                    inComment = false;
                    lineNumber++;
                    recordLineNumber = lineNumber;
                }

                continue;
            }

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

            if (mode == SymbolCsvParseMode.Schema &&
                fields.Count == 0 &&
                !quoteClosed &&
                character == '#' &&
                field.ToString().All(char.IsWhiteSpace))
            {
                field.Clear();
                inComment = true;
                continue;
            }

            if (quoteClosed && character is not (',' or '\r' or '\n'))
            {
                issues.Add(CreateMalformedIssue(
                    sourcePath,
                    lineNumber,
                    "unexpected characters must follow a closing quote with a comma or line ending"));
                return records;
            }

            if (character == '"')
            {
                if (field.Length != 0)
                {
                    issues.Add(CreateMalformedIssue(
                        sourcePath,
                        lineNumber,
                        "quotes must begin a CSV field"));
                    return records;
                }

                inQuotes = true;
                quoteStartLine = lineNumber;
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
            issues.Add(CreateMalformedIssue(
                sourcePath,
                quoteStartLine,
                "the final CSV field has an unterminated quote"));
            return records;
        }

        if (field.Length > 0 || fields.Count > 0)
        {
            fields.Add(field.ToString());
            records.Add(new CsvRecord(fields.ToArray(), recordLineNumber));
        }

        return records;
    }

    private static bool IsIgnoredRecord(CsvRecord record, SymbolCsvParseMode mode)
    {
        if (record.Fields.All(string.IsNullOrWhiteSpace))
        {
            return true;
        }

        return mode == SymbolCsvParseMode.Schema &&
            record.Fields.Length > 0 &&
            record.Fields[0].TrimStart('\uFEFF').StartsWith('#');
    }

    private static bool IsSharedHeader(CsvRecord record)
    {
        if (record.Fields.Length != 3)
        {
            return false;
        }

        return string.Equals(
                record.Fields[0].Trim().TrimStart('\uFEFF'),
                "address",
                StringComparison.OrdinalIgnoreCase) &&
            string.Equals(
                record.Fields[1].Trim(),
                "symbolName",
                StringComparison.OrdinalIgnoreCase) &&
            string.Equals(
                record.Fields[2].Trim(),
                "kind",
                StringComparison.OrdinalIgnoreCase);
    }

    private static SchemaHeader FindSchemaHeader(CsvRecord record)
    {
        var address = -1;
        var name = -1;
        var kind = -1;
        for (var index = 0; index < record.Fields.Length; index++)
        {
            var field = record.Fields[index].Trim().TrimStart('\uFEFF');
            if (field.Equals("address", StringComparison.OrdinalIgnoreCase))
            {
                address = index;
            }
            else if (field.Equals("name", StringComparison.OrdinalIgnoreCase) ||
                     field.Equals("symbol", StringComparison.OrdinalIgnoreCase) ||
                     field.Equals("symbolName", StringComparison.OrdinalIgnoreCase))
            {
                name = index;
            }
            else if (field.Equals("kind", StringComparison.OrdinalIgnoreCase))
            {
                kind = index;
            }
        }

        return new SchemaHeader(address, name, kind, address >= 0 || name >= 0 || kind >= 0);
    }

    private static bool TryParseHexAddress(string text, out ulong address)
    {
        address = 0;
        var value = text;
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            value = value[2..];
        }

        return value.Length is > 0 and <= 16 &&
            ulong.TryParse(
                value,
                NumberStyles.AllowHexSpecifier,
                CultureInfo.InvariantCulture,
                out address);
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

    private static string CreateDuplicateDetail(ulong address, int? previousLineNumber)
    {
        var addressText = string.Create(CultureInfo.InvariantCulture, $"0x{address:X8}");
        return previousLineNumber is null
            ? $"duplicate numeric address {addressText}"
            : $"duplicate numeric address {addressText}; first declared on line {previousLineNumber}";
    }

    private static SymbolCsvIssue CreateMalformedIssue(
        string sourcePath,
        int? lineNumber,
        string detail)
    {
        return CreateIssue(
            SymbolCsvIssueKind.Malformed,
            sourcePath,
            lineNumber,
            detail,
            address: null,
            previousLineNumber: null);
    }

    private static SymbolCsvIssue CreateIssue(
        SymbolCsvIssueKind kind,
        string sourcePath,
        int? lineNumber,
        string detail,
        ulong? address,
        int? previousLineNumber)
    {
        var code = kind == SymbolCsvIssueKind.DuplicateAddress
            ? DuplicateAddressCode
            : InvalidCsvCode;
        var location = lineNumber is null
            ? sourcePath
            : $"{sourcePath}#line={lineNumber}";
        var diagnostic = new Diagnostic(
            code,
            DiagnosticSeverity.Error,
            location,
            kind == SymbolCsvIssueKind.DuplicateAddress
                ? "unique numeric symbol addresses"
                : "valid address,symbolName,kind rows",
            detail,
            kind == SymbolCsvIssueKind.DuplicateAddress
                ? "Remove or merge the duplicate symbol row."
                : "Correct the symbols.csv row and retry the import.");
        return new SymbolCsvIssue(
            kind,
            detail,
            lineNumber,
            address,
            previousLineNumber,
            diagnostic);
    }

    private sealed record CsvRecord(string[] Fields, int LineNumber);

    private readonly record struct SchemaHeader(
        int Address,
        int Name,
        int Kind,
        bool Recognized);
}
