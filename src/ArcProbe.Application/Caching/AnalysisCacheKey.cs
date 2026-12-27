using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ArcProbe.Application.Caching;

public sealed record AnalysisCacheKey
{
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
        RequestOptions = requestOptions ?? throw new ArgumentNullException(nameof(requestOptions));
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

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var option in sortedOptions)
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
