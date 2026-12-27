using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using ArcProbe.Domain.Diagnostics;

namespace ArcProbe.Adapters.XtractQuery;

public enum MethodMappingStoreFailureKind
{
    InvalidJson,
    InvalidData,
    FileTooLarge,
    Unreadable,
}

public sealed class MethodMappingStoreException : Exception
{
    internal MethodMappingStoreException(
        string message,
        MethodMappingStoreFailureKind failureKind,
        string mappingFilePath,
        Exception? innerException = null)
        : base(message, innerException)
    {
        FailureKind = failureKind;
        MappingFilePath = mappingFilePath;
    }

    public MethodMappingStoreFailureKind FailureKind { get; }

    public string MappingFilePath { get; }
}

public sealed record MethodResolution
{
    internal MethodResolution(
        string subId,
        string methodName,
        bool isMapped,
        Diagnostic? warning)
    {
        SubId = subId;
        MethodName = methodName;
        IsMapped = isMapped;
        Warning = warning;
    }

    public string SubId { get; }

    public string MethodName { get; }

    public string ResolvedName => MethodName;

    public bool IsMapped { get; }

    public Diagnostic? Warning { get; }
}

public sealed class MethodMappingStore
{
    public const string DefaultFileName = "methodMapping.json";
    public const string UnmappedMethodWarningCode = "XQ-METHOD-UNMAPPED";
    public const int MaxMappingFileBytes = 1_048_576;
    private const int MaximumJsonDepth = 32;
    private const int MaximumMappings = 65_536;
    private const int MaximumPropertiesPerObject = 16;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = MaximumJsonDepth,
    };

    private readonly IReadOnlyDictionary<string, string> _mappings;

    public MethodMappingStore(IReadOnlyDictionary<string, string> mappings)
        : this(mappings, DefaultFileName)
    {
    }

    private MethodMappingStore(IReadOnlyDictionary<string, string> mappings, string mappingFilePath)
    {
        ArgumentNullException.ThrowIfNull(mappings);
        ArgumentException.ThrowIfNullOrWhiteSpace(mappingFilePath);

        var copy = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in mappings)
        {
            ValidateMapping(pair.Key, pair.Value, DefaultFileName);
            copy.Add(pair.Key, pair.Value);
        }

        _mappings = new ReadOnlyDictionary<string, string>(copy);
        MappingFilePath = mappingFilePath;
    }

    public string MappingFilePath { get; }

    public IReadOnlyDictionary<string, string> Mappings => _mappings;

    public static async Task<MethodMappingStore> LoadAsync(
        string schemaDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(schemaDirectory);
        cancellationToken.ThrowIfCancellationRequested();

        var mappingFilePath = Path.Combine(Path.GetFullPath(schemaDirectory), DefaultFileName);
        var bytes = await ReadBoundedFileAsync(mappingFilePath, cancellationToken).ConfigureAwait(false);

        string json;
        try
        {
            json = StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException exception)
        {
            throw new MethodMappingStoreException(
                $"Method mapping file '{mappingFilePath}' is not valid UTF-8 JSON.",
                MethodMappingStoreFailureKind.InvalidJson,
                mappingFilePath,
                exception);
        }

        if (json.Length > 0 && json[0] == '\uFEFF')
        {
            json = json[1..];
        }

        try
        {
            using var document = JsonDocument.Parse(json, DocumentOptions);
            var mappings = ParseMappings(document.RootElement, mappingFilePath);
            return new MethodMappingStore(mappings, mappingFilePath);
        }
        catch (JsonException exception)
        {
            throw new MethodMappingStoreException(
                $"Method mapping file '{mappingFilePath}' contains malformed JSON.",
                MethodMappingStoreFailureKind.InvalidJson,
                mappingFilePath,
                exception);
        }
        catch (FormatException exception)
        {
            throw new MethodMappingStoreException(
                $"Method mapping file '{mappingFilePath}' does not contain a valid method dictionary.",
                MethodMappingStoreFailureKind.InvalidData,
                mappingFilePath,
                exception);
        }
    }

    public string Resolve(string subId)
    {
        return ResolveWithDiagnostic(subId).MethodName;
    }

    public MethodResolution ResolveWithDiagnostic(string subId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subId);

        if (_mappings.TryGetValue(subId, out var methodName))
        {
            return new MethodResolution(subId, methodName, isMapped: true, warning: null);
        }

        var warning = new Diagnostic(
            UnmappedMethodWarningCode,
            DiagnosticSeverity.Warning,
            MappingFilePath,
            $"a method name for '{subId}' in {DefaultFileName}",
            subId,
            "Add a verified mapping to methodMapping.json; the original identifier is preserved until one exists.");
        return new MethodResolution(subId, subId, isMapped: false, warning);
    }

    private static async Task<byte[]> ReadBoundedFileAsync(
        string mappingFilePath,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = new FileStream(
                mappingFilePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 4096,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var buffer = new byte[MaxMappingFileBytes + 1];
            var length = 0;
            while (length < buffer.Length)
            {
                var read = await stream.ReadAsync(
                    buffer.AsMemory(length, buffer.Length - length),
                    cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                length += read;
                cancellationToken.ThrowIfCancellationRequested();
            }

            if (length > MaxMappingFileBytes)
            {
                throw new MethodMappingStoreException(
                    $"Method mapping file '{mappingFilePath}' exceeds {MaxMappingFileBytes} bytes.",
                    MethodMappingStoreFailureKind.FileTooLarge,
                    mappingFilePath);
            }

            return buffer[..length];
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (MethodMappingStoreException)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new MethodMappingStoreException(
                $"Method mapping file '{mappingFilePath}' could not be read.",
                MethodMappingStoreFailureKind.Unreadable,
                mappingFilePath,
                exception);
        }
    }

    private static Dictionary<string, string> ParseMappings(JsonElement root, string mappingFilePath)
    {
        var rootProperties = ReadProperties(root, "method mapping document", MaximumMappings);
        var mappings = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in rootProperties)
        {
            var value = ReadMappingValue(property.Value, property.Name, mappingFilePath);
            ValidateMapping(property.Name, value, mappingFilePath);
            mappings.Add(property.Name, value);
        }

        return mappings;
    }

    private static string ReadMappingValue(JsonElement element, string key, string mappingFilePath)
    {
        if (element.ValueKind == JsonValueKind.String)
        {
            return element.GetString() ?? string.Empty;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            throw InvalidData(mappingFilePath, $"mapping '{key}' must be a string or an object");
        }

        var properties = ReadProperties(element, $"mapping '{key}'", MaximumPropertiesPerObject);
        if (properties.Count != 1)
        {
            throw InvalidData(
                mappingFilePath,
                $"mapping '{key}' must contain exactly one string 'name' or 'value' property");
        }

        var property = properties[0];
        if (property.Name is not ("name" or "value") || property.Value.ValueKind != JsonValueKind.String)
        {
            throw InvalidData(
                mappingFilePath,
                $"mapping '{key}' must contain exactly one string 'name' or 'value' property");
        }

        return property.Value.GetString() ?? string.Empty;
    }

    private static List<JsonProperty> ReadProperties(
        JsonElement element,
        string description,
        int maximumProperties)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException($"The {description} must be a JSON object.");
        }

        var properties = new List<JsonProperty>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (properties.Count >= maximumProperties)
            {
                throw new FormatException($"The {description} has too many properties.");
            }

            if (!names.Add(property.Name))
            {
                throw new FormatException($"The {description} contains duplicate property '{property.Name}'.");
            }

            properties.Add(property);
        }

        return properties;
    }

    private static void ValidateMapping(string subId, string methodName, string mappingFilePath)
    {
        if (string.IsNullOrWhiteSpace(subId) || subId.Contains('\0', StringComparison.Ordinal))
        {
            throw InvalidData(mappingFilePath, "method identifiers must be non-empty strings");
        }

        if (string.IsNullOrWhiteSpace(methodName) || methodName.Contains('\0', StringComparison.Ordinal))
        {
            throw InvalidData(mappingFilePath, $"the method name for '{subId}' must be a non-empty string");
        }
    }

    private static MethodMappingStoreException InvalidData(string mappingFilePath, string detail)
    {
        return new MethodMappingStoreException(
            $"Method mapping file '{mappingFilePath}' is invalid: {detail}.",
            MethodMappingStoreFailureKind.InvalidData,
            mappingFilePath,
            new FormatException(detail));
    }

}
