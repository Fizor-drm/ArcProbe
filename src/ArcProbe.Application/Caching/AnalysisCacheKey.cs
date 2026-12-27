using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ArcProbe.Application.Caching;

public sealed record AnalysisCacheKey
{
    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 16,
    };

    public AnalysisCacheKey(
        string inputSha256,
        ulong virtualAddress,
        string ghidraVersion,
        string symbolsHash,
        string requestOptions)
    {
        InputSha256 = NormalizeSha256(inputSha256, nameof(inputSha256));
        VirtualAddress = virtualAddress;
        GhidraVersion = RequireText(ghidraVersion, nameof(ghidraVersion));
        SymbolsHash = NormalizeSha256(symbolsHash, nameof(symbolsHash));
        RequestOptions = CanonicalizeRequestOptions(requestOptions);
    }

    public AnalysisCacheKey(
        string inputSha256,
        ulong virtualAddress,
        string ghidraVersion,
        string symbolsHash,
        IReadOnlyDictionary<string, string> requestOptions)
        : this(
            inputSha256,
            virtualAddress,
            ghidraVersion,
            symbolsHash,
            CanonicalizeRequestOptions(requestOptions))
    {
    }

    public string InputSha256 { get; }

    public ulong VirtualAddress { get; }

    public string GhidraVersion { get; }

    public string SymbolsHash { get; }

    public string RequestOptions { get; }

    public string CacheFileName
    {
        get
        {
            var canonicalBytes = Encoding.UTF8.GetBytes(ToCanonicalJson());
            return $"{Convert.ToHexString(SHA256.HashData(canonicalBytes)).ToLowerInvariant()}.json";
        }
    }

    public string ToCanonicalJson()
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("inputSha256", InputSha256);
            writer.WriteString(
                "virtualAddress",
                string.Create(CultureInfo.InvariantCulture, $"0x{VirtualAddress:X8}"));
            writer.WriteString("ghidraVersion", GhidraVersion);
            writer.WriteString("symbolsHash", SymbolsHash);
            writer.WriteString("requestOptions", RequestOptions);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    public string GetCanonicalJson() => ToCanonicalJson();

    public static string CanonicalizeRequestOptions(IReadOnlyDictionary<string, string> requestOptions)
    {
        ArgumentNullException.ThrowIfNull(requestOptions);
        var sortedOptions = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var option in requestOptions)
        {
            if (string.IsNullOrWhiteSpace(option.Key))
            {
                throw new ArgumentException(
                    "Request option names cannot be empty.",
                    nameof(requestOptions));
            }

            if (option.Value is null)
            {
                throw new ArgumentException(
                    "Request option values cannot be null.",
                    nameof(requestOptions));
            }

            sortedOptions.Add(option.Key, option.Value);
        }

        return SerializeRequestOptions(sortedOptions);
    }

    public static string CanonicalizeRequestOptions(string requestOptions)
    {
        ArgumentNullException.ThrowIfNull(requestOptions);
        var serialized = requestOptions.Trim();
        if (serialized.Length == 0)
        {
            return "{}";
        }

        if (TryCanonicalizeJsonOptions(serialized, out var canonicalJson))
        {
            return canonicalJson;
        }

        if (TryCanonicalizeQueryOptions(serialized, out var canonicalQuery))
        {
            return canonicalQuery;
        }

        return serialized;
    }

    private static bool TryCanonicalizeJsonOptions(
        string serialized,
        out string canonicalOptions)
    {
        canonicalOptions = string.Empty;
        if (serialized[0] != '{')
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(serialized, DocumentOptions);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var sortedOptions = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (string.IsNullOrWhiteSpace(property.Name))
                {
                    return false;
                }

                if (property.Value.ValueKind != JsonValueKind.String)
                {
                    return false;
                }

                if (!sortedOptions.TryAdd(property.Name, property.Value.GetString() ?? string.Empty))
                {
                    return false;
                }
            }

            canonicalOptions = SerializeRequestOptions(sortedOptions);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryCanonicalizeQueryOptions(
        string serialized,
        out string canonicalOptions)
    {
        canonicalOptions = string.Empty;
        if (serialized.IndexOf('=') < 0)
        {
            return false;
        }

        var sortedOptions = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var segment in serialized.Split('&'))
        {
            if (segment.Length == 0)
            {
                return false;
            }

            var separator = segment.IndexOf('=');
            if (separator <= 0)
            {
                return false;
            }

            var key = segment[..separator].Trim();
            var value = segment[(separator + 1)..].Trim();
            if (!IsQueryOptionName(key) || !sortedOptions.TryAdd(key, value))
            {
                return false;
            }
        }

        canonicalOptions = SerializeRequestOptions(sortedOptions);
        return true;
    }

    private static bool IsQueryOptionName(string value)
    {
        return value.Length > 0 && value.All(character =>
            char.IsAsciiLetterOrDigit(character) ||
            character is '_' or '-' or '.');
    }

    private static string SerializeRequestOptions(
        IReadOnlyDictionary<string, string> requestOptions)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var option in requestOptions)
            {
                writer.WriteString(option.Key, option.Value);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static string NormalizeSha256(string value, string parameterName)
    {
        var normalized = RequireText(value, parameterName);
        if (normalized.Length != 64 || normalized.Any(character =>
                character is not (>= '0' and <= '9') and
                    not (>= 'a' and <= 'f') and
                    not (>= 'A' and <= 'F')))
        {
            throw new ArgumentException(
                "A 64-character hexadecimal SHA-256 value is required.",
                parameterName);
        }

        return normalized.ToLowerInvariant();
    }

    private static string RequireText(string value, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameterName);
        return value.Trim();
    }
}
