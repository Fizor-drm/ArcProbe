using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using ArcProbe.Domain.Diagnostics;
using ArcProbe.Domain.Identifiers;

namespace ArcProbe.Domain.Schema;

public sealed class SchemaRegistry
{
    public const string MissingOptionalFileCode = "L5-SCHEMA-MISSING-001";
    public const string MissingRequiredFileCode = "L5-SCHEMA-MISSING-002";
    public const string MalformedRequiredDataCode = "L5-SCHEMA-FORMAT-001";
    public const string MalformedOptionalDataCode = "L5-SCHEMA-FORMAT-002";
    public const string DuplicateDataCode = "L5-SCHEMA-DUPLICATE-001";
    public const string UnreadableFileCode = "L5-SCHEMA-IO-001";

    private SchemaRegistry(
        SchemaRegistryProfile profile,
        IReadOnlyDictionary<Crc32Id, string> crc32Names,
        IReadOnlyDictionary<string, string> methodMappings,
        IReadOnlyDictionary<string, string> symbols,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> idDictionaries,
        IReadOnlyList<Diagnostic> diagnostics)
    {
        Profile = profile;
        Crc32Names = crc32Names;
        MethodMappings = methodMappings;
        Symbols = symbols;
        IdDictionaries = idDictionaries;
        Diagnostics = diagnostics;
    }

    public SchemaRegistryProfile Profile { get; }

    public IReadOnlyDictionary<Crc32Id, string> Crc32Names { get; }

    public IReadOnlyDictionary<string, string> MethodMappings { get; }

    public IReadOnlyDictionary<string, string> Symbols { get; }

    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> IdDictionaries { get; }

    public IReadOnlyList<Diagnostic> Diagnostics { get; }

    public bool HasErrors => Diagnostics.Any(
        diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);

    public static Task<SchemaRegistry> LoadAsync(
        string schemaDirectory,
        CancellationToken cancellationToken = default)
    {
        return LoadAsync(new SchemaRegistryProfile(schemaDirectory), cancellationToken);
    }

    public static async Task<SchemaRegistry> LoadAsync(
        SchemaRegistryProfile profile,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        cancellationToken.ThrowIfCancellationRequested();

        var diagnostics = new List<Diagnostic>();
        var crc32Names = new Dictionary<Crc32Id, string>();
        var methodMappings = new Dictionary<string, string>(StringComparer.Ordinal);
        var symbols = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var idDictionaries = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
        var loadedOptionalPaths = new HashSet<string>(PathComparer);

        foreach (var fileName in profile.OptionalDictionaryFileNames)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = profile.ResolvePath(fileName);
            loadedOptionalPaths.Add(path);

            if (!File.Exists(path))
            {
                diagnostics.Add(MissingOptionalFile(path));
                continue;
            }

            var values = await ReadJsonDictionaryAsync(
                path,
                optional: true,
                diagnostics,
                cancellationToken).ConfigureAwait(false);
            if (values is null)
            {
                continue;
            }

            if (string.Equals(path, profile.Crc32Path, PathComparison))
            {
                AddCrc32Names(values, path, crc32Names, diagnostics);
            }
            else
            {
                AddIdDictionary(
                    Path.GetFileNameWithoutExtension(path),
                    values,
                    path,
                    idDictionaries,
                    diagnostics);
            }
        }

        var methodMappingsLoaded = await LoadRequiredJsonDictionaryAsync(
            profile.MethodMappingPath,
            methodMappings,
            diagnostics,
            cancellationToken).ConfigureAwait(false);
        var symbolsLoaded = await LoadSymbolsAsync(
            profile.SymbolsPath,
            symbols,
            diagnostics,
            cancellationToken).ConfigureAwait(false);

        await DiscoverOptionalIdDictionariesAsync(
            profile,
            loadedOptionalPaths,
            idDictionaries,
            diagnostics,
            cancellationToken).ConfigureAwait(false);

        return new SchemaRegistry(
            profile,
            new ReadOnlyDictionary<Crc32Id, string>(crc32Names),
            new ReadOnlyDictionary<string, string>(methodMappings),
            new ReadOnlyDictionary<string, string>(symbols),
            CopyNestedDictionary(idDictionaries),
            Array.AsReadOnly(diagnostics.ToArray()));
    }

    public string? ResolveCrc32Name(Crc32Id crc32)
    {
        return TryResolveCrc32Name(crc32, out var name) ? name : null;
    }

    public string? ResolveCrc32Name(uint crc32)
    {
        return ResolveCrc32Name(Crc32Id.FromUInt32(crc32));
    }

    public bool TryResolveCrc32Name(Crc32Id crc32, out string? name)
    {
        if (Crc32Names.TryGetValue(crc32, out var resolvedName))
        {
            name = resolvedName;
            return true;
        }

        name = null;
        return false;
    }

    public bool TryResolveCrc32Name(uint crc32, out string? name)
    {
        return TryResolveCrc32Name(Crc32Id.FromUInt32(crc32), out name);
    }

    public bool TryResolveMethod(string subId, out string? methodName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subId);
        if (MethodMappings.TryGetValue(subId, out var resolvedName))
        {
            methodName = resolvedName;
            return true;
        }

        methodName = null;
        return false;
    }

    public bool TryResolveId(
        string dictionaryName,
        string id,
        out string? value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dictionaryName);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (IdDictionaries.TryGetValue(dictionaryName, out var dictionary) &&
            dictionary.TryGetValue(id, out var resolvedValue))
        {
            value = resolvedValue;
            return true;
        }

        value = null;
        return false;
    }

    public string? ResolveSymbol(string address)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(address);
        return Symbols.TryGetValue(address, out var symbol) ? symbol : null;
    }

    private static async Task<bool> LoadRequiredJsonDictionaryAsync(
        string path,
        Dictionary<string, string> target,
        List<Diagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            diagnostics.Add(MissingRequiredFile(path));
            return false;
        }

        var values = await ReadJsonDictionaryAsync(
            path,
            optional: false,
            diagnostics,
            cancellationToken).ConfigureAwait(false);
        if (values is null)
        {
            return false;
        }

        foreach (var pair in values)
        {
            target[pair.Key] = pair.Value;
        }

        return true;
    }

    private static async Task<Dictionary<string, string>?> ReadJsonDictionaryAsync(
        string path,
        bool optional,
        List<Diagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        JsonDocument document;
        try
        {
            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 4096,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            document = await JsonDocument.ParseAsync(
                stream,
                new JsonDocumentOptions
                {
                    AllowTrailingCommas = false,
                    CommentHandling = JsonCommentHandling.Disallow,
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            diagnostics.Add(Malformed(path, optional, "invalid JSON"));
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            diagnostics.Add(Unreadable(path, optional));
            return null;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                diagnostics.Add(Malformed(path, optional, "the root must be a JSON object"));
                return null;
            }

            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
            {
                if (string.IsNullOrWhiteSpace(property.Name))
                {
                    diagnostics.Add(Malformed(path, optional, "dictionary keys must be non-empty strings"));
                    continue;
                }

                if (values.ContainsKey(property.Name))
                {
                    diagnostics.Add(Duplicate(path, optional, property.Name));
                    continue;
                }

                if (!TryReadDictionaryValue(property.Value, out var value))
                {
                    diagnostics.Add(Malformed(
                        path,
                        optional,
                        $"dictionary value for '{property.Name}' must be a string or an object with a string name or value"));
                    continue;
                }

                values.Add(property.Name, value);
            }

            return values;
        }
    }

    private static bool TryReadDictionaryValue(JsonElement element, out string value)
    {
        if (element.ValueKind == JsonValueKind.String)
        {
            value = element.GetString() ?? string.Empty;
            return !string.IsNullOrWhiteSpace(value);
        }

        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var candidateName in new[] { "name", "value" })
            {
                if (element.TryGetProperty(candidateName, out var candidate) &&
                    candidate.ValueKind == JsonValueKind.String)
                {
                    value = candidate.GetString() ?? string.Empty;
                    return !string.IsNullOrWhiteSpace(value);
                }
            }
        }

        value = string.Empty;
        return false;
    }

    private static void AddCrc32Names(
        IReadOnlyDictionary<string, string> values,
        string path,
        Dictionary<Crc32Id, string> target,
        List<Diagnostic> diagnostics)
    {
        foreach (var pair in values)
        {
            if (!TryParseCrc32(pair.Key, out var crc32))
            {
                diagnostics.Add(Malformed(
                    path,
                    optional: true,
                    $"invalid CRC32 key '{pair.Key}'"));
                continue;
            }

            if (target.ContainsKey(crc32))
            {
                diagnostics.Add(Duplicate(path, optional: true, pair.Key));
                continue;
            }

            target.Add(crc32, pair.Value);
        }
    }

    private static bool TryParseCrc32(string text, out Crc32Id crc32)
    {
        var valueText = text.Trim();
        if (valueText.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            valueText = valueText[2..];
        }

        if (valueText.Length is > 0 and <= 8 &&
            uint.TryParse(
                valueText,
                NumberStyles.AllowHexSpecifier,
                CultureInfo.InvariantCulture,
                out var value))
        {
            crc32 = Crc32Id.FromUInt32(value);
            return true;
        }

        crc32 = default;
        return false;
    }

    private static void AddIdDictionary(
        string dictionaryName,
        IReadOnlyDictionary<string, string> values,
        string path,
        Dictionary<string, IReadOnlyDictionary<string, string>> target,
        List<Diagnostic> diagnostics)
    {
        if (target.ContainsKey(dictionaryName))
        {
            diagnostics.Add(Duplicate(path, optional: true, dictionaryName));
            return;
        }

        target.Add(
            dictionaryName,
            new ReadOnlyDictionary<string, string>(
                new Dictionary<string, string>(values, StringComparer.Ordinal)));
    }

    private static async Task<bool> LoadSymbolsAsync(
        string path,
        Dictionary<string, string> target,
        List<Diagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            diagnostics.Add(MissingRequiredFile(path));
            return false;
        }

        try
        {
            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 4096,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var reader = new StreamReader(
                stream,
                Encoding.UTF8,
                detectEncodingFromByteOrderMarks: true,
                bufferSize: 4096,
                leaveOpen: false);

            var firstDataRow = true;
            var addressIndex = 0;
            var nameIndex = 1;
            var dataRowCount = 0;
            var lineNumber = 0;

            while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                lineNumber++;
                if (string.IsNullOrWhiteSpace(line) || line.TrimStart().StartsWith('#'))
                {
                    continue;
                }

                var fields = ParseCsvLine(line);
                if (fields is null)
                {
                    diagnostics.Add(MalformedAtLine(path, lineNumber, "unterminated quoted CSV field"));
                    continue;
                }

                if (firstDataRow)
                {
                    firstDataRow = false;
                    var headerColumns = FindHeaderColumns(fields);
                    if (headerColumns is not null)
                    {
                        if (headerColumns.Value.Address < 0 || headerColumns.Value.Name < 0)
                        {
                            diagnostics.Add(MalformedAtLine(
                                path,
                                lineNumber,
                                "the header must contain address and name columns"));
                        }
                        else
                        {
                            addressIndex = headerColumns.Value.Address;
                            nameIndex = headerColumns.Value.Name;
                        }

                        continue;
                    }

                    if (fields.Length >= 2 &&
                        !IsHexadecimalAddress(fields[0]) &&
                        IsHexadecimalAddress(fields[1]))
                    {
                        addressIndex = 1;
                        nameIndex = 0;
                    }
                }

                if (fields.Length <= Math.Max(addressIndex, nameIndex))
                {
                    diagnostics.Add(MalformedAtLine(
                        path,
                        lineNumber,
                        "each symbol row must contain address and name fields"));
                    continue;
                }

                var address = fields[addressIndex].Trim();
                var name = fields[nameIndex].Trim();
                if (string.IsNullOrWhiteSpace(address) || string.IsNullOrWhiteSpace(name))
                {
                    diagnostics.Add(MalformedAtLine(
                        path,
                        lineNumber,
                        "symbol addresses and names must be non-empty"));
                    continue;
                }

                if (!IsHexadecimalAddress(address))
                {
                    diagnostics.Add(MalformedAtLine(
                        path,
                        lineNumber,
                        "symbol address must be numeric hexadecimal"));
                    continue;
                }

                if (!target.TryAdd(address, name))
                {
                    diagnostics.Add(DuplicateAtLine(path, lineNumber, address));
                    continue;
                }

                dataRowCount++;
            }

            if (dataRowCount == 0)
            {
                diagnostics.Add(Malformed(path, optional: false, "symbols.csv must contain at least one symbol"));
                return false;
            }

            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            diagnostics.Add(Unreadable(path, optional: false));
            return false;
        }
    }

    private static (int Address, int Name)? FindHeaderColumns(string[] fields)
    {
        var address = -1;
        var name = -1;
        var foundHeader = false;

        for (var index = 0; index < fields.Length; index++)
        {
            var field = fields[index].Trim().TrimStart('\uFEFF');
            if (field.Equals("address", StringComparison.OrdinalIgnoreCase))
            {
                address = index;
                foundHeader = true;
            }
            else if (field.Equals("name", StringComparison.OrdinalIgnoreCase) ||
                     field.Equals("symbol", StringComparison.OrdinalIgnoreCase))
            {
                name = index;
                foundHeader = true;
            }
        }

        return foundHeader ? (address, name) : null;
    }

    private static bool IsHexadecimalAddress(string text)
    {
        var value = text.Trim();
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            value = value[2..];
        }

        return value.Length > 0 && value.All(IsAsciiHexDigit);
    }

    private static bool IsAsciiHexDigit(char character)
    {
        return character is >= '0' and <= '9' or
            >= 'a' and <= 'f' or
            >= 'A' and <= 'F';
    }

    private static string[]? ParseCsvLine(string line)
    {
        var fields = new List<string>();
        var field = new StringBuilder();
        var inQuotes = false;

        for (var index = 0; index < line.Length; index++)
        {
            var character = line[index];
            if (inQuotes)
            {
                if (character != '"')
                {
                    field.Append(character);
                }
                else if (index + 1 < line.Length && line[index + 1] == '"')
                {
                    field.Append('"');
                    index++;
                }
                else
                {
                    inQuotes = false;
                }

                continue;
            }

            if (character == '"' && field.Length == 0)
            {
                inQuotes = true;
            }
            else if (character == ',')
            {
                fields.Add(field.ToString());
                field.Clear();
            }
            else
            {
                field.Append(character);
            }
        }

        if (inQuotes)
        {
            return null;
        }

        fields.Add(field.ToString());
        return fields.ToArray();
    }

    private static async Task DiscoverOptionalIdDictionariesAsync(
        SchemaRegistryProfile profile,
        HashSet<string> loadedOptionalPaths,
        Dictionary<string, IReadOnlyDictionary<string, string>> target,
        List<Diagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(profile.SchemaDirectory))
        {
            return;
        }

        string[] files;
        try
        {
            files = Directory.EnumerateFiles(
                    profile.SchemaDirectory,
                    "*.json",
                    SearchOption.TopDirectoryOnly)
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToArray();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            diagnostics.Add(Unreadable(profile.SchemaDirectory, optional: false));
            return;
        }

        foreach (var path in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.Equals(path, profile.MethodMappingPath, PathComparison) ||
                loadedOptionalPaths.Contains(path))
            {
                continue;
            }

            var values = await ReadJsonDictionaryAsync(
                path,
                optional: true,
                diagnostics,
                cancellationToken).ConfigureAwait(false);
            if (values is null)
            {
                continue;
            }

            AddIdDictionary(
                Path.GetFileNameWithoutExtension(path),
                values,
                path,
                target,
                diagnostics);
        }
    }

    private static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> CopyNestedDictionary(
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> values)
    {
        var copy = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
        foreach (var pair in values)
        {
            copy.Add(
                pair.Key,
                new ReadOnlyDictionary<string, string>(
                    new Dictionary<string, string>(pair.Value, StringComparer.Ordinal)));
        }

        return new ReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>(copy);
    }

    private static Diagnostic MissingOptionalFile(string path)
    {
        return new Diagnostic(
            MissingOptionalFileCode,
            DiagnosticSeverity.Warning,
            path,
            "optional schema dictionary present",
            "file not found",
            "Add the optional dictionary or remove it from the schema profile.");
    }

    private static Diagnostic MissingRequiredFile(string path)
    {
        return new Diagnostic(
            MissingRequiredFileCode,
            DiagnosticSeverity.Error,
            path,
            "required schema file present",
            "file not found",
            "Add the required schema file or correct the schema profile.");
    }

    private static Diagnostic Malformed(string path, bool optional, string actual)
    {
        return new Diagnostic(
            optional ? MalformedOptionalDataCode : MalformedRequiredDataCode,
            optional ? DiagnosticSeverity.Warning : DiagnosticSeverity.Error,
            path,
            "valid schema dictionary data",
            actual,
            optional
                ? "Correct or remove the optional schema dictionary."
                : "Correct the required schema data before tracing UI references.");
    }

    private static Diagnostic MalformedAtLine(string path, int lineNumber, string actual)
    {
        return new Diagnostic(
            MalformedRequiredDataCode,
            DiagnosticSeverity.Error,
            $"{path}#line={lineNumber}",
            "valid address and name columns",
            actual,
            "Correct the symbols.csv row before tracing UI references.");
    }

    private static Diagnostic Duplicate(string path, bool optional, string key)
    {
        return new Diagnostic(
            DuplicateDataCode,
            optional ? DiagnosticSeverity.Warning : DiagnosticSeverity.Error,
            path,
            "unique schema dictionary keys",
            $"duplicate key '{key}'",
            "Remove or merge the duplicate schema entry.");
    }

    private static Diagnostic DuplicateAtLine(string path, int lineNumber, string key)
    {
        return new Diagnostic(
            DuplicateDataCode,
            DiagnosticSeverity.Error,
            $"{path}#line={lineNumber}",
            "unique symbol addresses",
            $"duplicate key '{key}'",
            "Remove or merge the duplicate symbol row.");
    }

    private static Diagnostic Unreadable(string path, bool optional)
    {
        return new Diagnostic(
            UnreadableFileCode,
            optional ? DiagnosticSeverity.Warning : DiagnosticSeverity.Error,
            path,
            optional ? "readable optional schema file" : "readable required schema file",
            "file could not be read",
            "Check file permissions and retry loading the schema.");
    }

    private static StringComparison PathComparison => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    private static StringComparer PathComparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;
}
