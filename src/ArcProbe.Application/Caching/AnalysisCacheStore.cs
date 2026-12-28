using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using ArcProbe.Adapters.Ghidra;

namespace ArcProbe.Application.Caching;

public sealed class AnalysisCacheStore : IGhidraAnalysisCache
{
    public const string DefaultSchemaVersion = "1";
    public const int MaximumEntryBytes = 33_554_432;
    private const int MaximumJsonDepth = 32;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = MaximumJsonDepth,
    };

    private readonly string _cacheDirectory;
    private readonly string _adapterVersion;
    private readonly string _schemaVersion;

    public AnalysisCacheStore(
        string cacheDirectory,
        string adapterVersion = GhidraHeadlessAdapter.DefaultAdapterVersion,
        string schemaVersion = DefaultSchemaVersion)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(adapterVersion);
        ArgumentException.ThrowIfNullOrWhiteSpace(schemaVersion);

        _cacheDirectory = GhidraCachePathPolicy.NormalizeCacheRoot(cacheDirectory);
        _adapterVersion = adapterVersion;
        _schemaVersion = schemaVersion;
    }

    public string CacheDirectory => _cacheDirectory;

    public string AdapterVersion => _adapterVersion;

    public string SchemaVersion => _schemaVersion;

    public async Task<GhidraResult?> GetAsync(
        AnalysisCacheKey key,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        cancellationToken.ThrowIfCancellationRequested();

        var cachePath = GetCachePath(key);
        GhidraCachePathPolicy.ValidateCacheEntry(_cacheDirectory, cachePath);
        byte[] bytes;
        try
        {
            await using var stream = new FileStream(
                cachePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read | FileShare.Delete,
                bufferSize: 8192,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length > MaximumEntryBytes)
            {
                return null;
            }

            bytes = new byte[checked((int)stream.Length)];
            await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var result = ParseEntry(bytes, key, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
        catch (Exception exception) when (
            exception is JsonException or
                DecoderFallbackException or
                FormatException or
                InvalidOperationException)
        {
            return null;
        }
    }

    public async Task PutAsync(
        AnalysisCacheKey key,
        GhidraResult result,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(result);
        cancellationToken.ThrowIfCancellationRequested();

        if (result.Address != key.VirtualAddress)
        {
            throw new ArgumentException(
                "The cache key virtual address must match the Ghidra result address.",
                nameof(result));
        }

        var targetPath = GetCachePath(key);
        GhidraCachePathPolicy.ValidateCacheEntry(_cacheDirectory, targetPath);
        var bytes = SerializeEntry(key, result);
        cancellationToken.ThrowIfCancellationRequested();
        if (bytes.Length > MaximumEntryBytes)
        {
            throw new InvalidDataException(
                $"The Ghidra cache entry exceeds {MaximumEntryBytes} bytes.");
        }

        Directory.CreateDirectory(_cacheDirectory);
        cancellationToken.ThrowIfCancellationRequested();
        var temporaryPath = Path.Combine(
            _cacheDirectory,
            $".{Path.GetFileName(targetPath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            await using (var stream = new FileStream(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 8192,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                stream.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            GhidraCachePathPolicy.ValidateCacheEntry(_cacheDirectory, targetPath);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryPath, targetPath, overwrite: true);
            cancellationToken.ThrowIfCancellationRequested();
        }
        finally
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    public Task<GhidraResult?> GetAsync(
        GhidraRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return GetAsync(CreateKey(request), cancellationToken);
    }

    public Task PutAsync(
        GhidraRequest request,
        GhidraResult result,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PutAsync(CreateKey(request), result, cancellationToken);
    }

    private AnalysisCacheKey CreateKey(GhidraRequest request)
    {
        return new AnalysisCacheKey(
            request.InputSha256,
            request.VirtualAddress,
            request.GhidraVersion,
            request.SymbolsHash,
            request.RequestOptions);
    }

    private string GetCachePath(AnalysisCacheKey key)
    {
        return Path.Combine(_cacheDirectory, key.CacheFileName);
    }

    private byte[] SerializeEntry(AnalysisCacheKey key, GhidraResult result)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("adapterVersion", _adapterVersion);
            writer.WriteString("schemaVersion", _schemaVersion);
            writer.WritePropertyName("key");
            writer.WriteRawValue(key.ToCanonicalJson(), skipInputValidation: false);
            writer.WritePropertyName("result");
            WriteResult(writer, result);
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    private GhidraResult? ParseEntry(
        byte[] bytes,
        AnalysisCacheKey expectedKey,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var json = StrictUtf8.GetString(bytes);
        cancellationToken.ThrowIfCancellationRequested();
        using var document = JsonDocument.Parse(json, DocumentOptions);
        cancellationToken.ThrowIfCancellationRequested();
        var root = RequireObject(document.RootElement, "cache entry");
        if (!string.Equals(ReadRequiredString(root, "adapterVersion"), _adapterVersion, StringComparison.Ordinal) ||
            !string.Equals(ReadRequiredString(root, "schemaVersion"), _schemaVersion, StringComparison.Ordinal))
        {
            return null;
        }

        var keyElement = RequireObject(ReadRequiredProperty(root, "key"), "cache key");
        var cachedInputHash = ReadRequiredString(keyElement, "inputSha256");
        var cachedAddressText = ReadRequiredString(keyElement, "virtualAddress");
        var cachedGhidraVersion = ReadRequiredString(keyElement, "ghidraVersion");
        var cachedSymbolsHash = ReadRequiredString(keyElement, "symbolsHash");
        var cachedOptions = ReadRequiredStringAllowEmpty(keyElement, "requestOptions");
        if (!string.Equals(cachedInputHash, expectedKey.InputSha256, StringComparison.OrdinalIgnoreCase) ||
            !TryParseHexAddress(cachedAddressText, out var cachedAddress) ||
            cachedAddress != expectedKey.VirtualAddress ||
            !string.Equals(cachedGhidraVersion, expectedKey.GhidraVersion, StringComparison.Ordinal) ||
            !string.Equals(cachedSymbolsHash, expectedKey.SymbolsHash, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(cachedOptions, expectedKey.RequestOptions, StringComparison.Ordinal))
        {
            return null;
        }

        var resultElement = RequireObject(ReadRequiredProperty(root, "result"), "cache result");
        var addressText = ReadRequiredString(resultElement, "address");
        if (!TryParseHexAddress(addressText, out var address) || address != expectedKey.VirtualAddress)
        {
            return null;
        }

        var functionElement = RequireObject(ReadRequiredProperty(resultElement, "function"), "function metadata");
        var function = new GhidraFunctionMetadata(
            ReadRequiredString(functionElement, "name"),
            ReadRequiredString(functionElement, "signature"),
            ReadOptionalString(functionElement, "returnType"),
            ReadOptionalString(functionElement, "callingConvention"),
            ReadOptionalBoolean(functionElement, "isThunk") ?? false);
        var pseudocode = ReadRequiredString(resultElement, "pseudocode");
        var localTypesElement = ReadRequiredProperty(resultElement, "localTypes");
        if (localTypesElement.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var localTypes = new List<GhidraLocalType>();
        foreach (var item in localTypesElement.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var itemObject = RequireObject(item, "local type");
            localTypes.Add(new GhidraLocalType(
                ReadRequiredString(itemObject, "name"),
                ReadRequiredString(itemObject, "declaration")));
        }

        cancellationToken.ThrowIfCancellationRequested();
        return new GhidraResult(address, function, pseudocode, localTypes);
    }

    private static void WriteResult(Utf8JsonWriter writer, GhidraResult result)
    {
        writer.WriteStartObject();
        writer.WriteString(
            "address",
            string.Create(CultureInfo.InvariantCulture, $"0x{result.Address:X8}"));
        writer.WritePropertyName("function");
        writer.WriteStartObject();
        writer.WriteString("name", result.Function.Name);
        writer.WriteString("signature", result.Function.Signature);
        if (result.Function.ReturnType is null)
        {
            writer.WriteNull("returnType");
        }
        else
        {
            writer.WriteString("returnType", result.Function.ReturnType);
        }

        if (result.Function.CallingConvention is null)
        {
            writer.WriteNull("callingConvention");
        }
        else
        {
            writer.WriteString("callingConvention", result.Function.CallingConvention);
        }

        writer.WriteBoolean("isThunk", result.Function.IsThunk);
        writer.WriteEndObject();
        writer.WriteString("pseudocode", result.Pseudocode);
        writer.WritePropertyName("localTypes");
        writer.WriteStartArray();
        foreach (var localType in result.LocalTypes)
        {
            writer.WriteStartObject();
            writer.WriteString("name", localType.Name);
            writer.WriteString("declaration", localType.Declaration);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static JsonElement RequireObject(JsonElement element, string description)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException($"The {description} must be a JSON object.");
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!names.Add(property.Name))
            {
                throw new FormatException($"The {description} contains duplicate property '{property.Name}'.");
            }
        }

        return element;
    }

    private static JsonElement ReadRequiredProperty(JsonElement parent, string propertyName)
    {
        if (!parent.TryGetProperty(propertyName, out var element))
        {
            throw new FormatException($"The cache entry is missing field '{propertyName}'.");
        }

        return element;
    }

    private static string ReadRequiredString(JsonElement parent, string propertyName)
    {
        var element = ReadRequiredProperty(parent, propertyName);
        if (element.ValueKind != JsonValueKind.String)
        {
            throw new FormatException($"The cache field '{propertyName}' must be a string.");
        }

        var value = element.GetString();
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new FormatException($"The cache field '{propertyName}' cannot be empty.");
        }

        return value;
    }

    private static string ReadRequiredStringAllowEmpty(JsonElement parent, string propertyName)
    {
        var element = ReadRequiredProperty(parent, propertyName);
        if (element.ValueKind != JsonValueKind.String)
        {
            throw new FormatException($"The cache field '{propertyName}' must be a string.");
        }

        return element.GetString() ?? string.Empty;
    }

    private static string? ReadOptionalString(JsonElement parent, string propertyName)
    {
        if (!parent.TryGetProperty(propertyName, out var element) ||
            element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            throw new FormatException($"The cache field '{propertyName}' must be a string or null.");
        }

        return element.GetString();
    }

    private static bool? ReadOptionalBoolean(JsonElement parent, string propertyName)
    {
        if (!parent.TryGetProperty(propertyName, out var element) ||
            element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw new FormatException($"The cache field '{propertyName}' must be a boolean or null.");
        }

        return element.GetBoolean();
    }

    private static bool TryParseHexAddress(string text, out ulong address)
    {
        address = 0;
        var value = text.Trim();
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            value = value[2..];
        }

        return value.Length is > 0 and <= 16 &&
            ulong.TryParse(value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out address);
    }
}
