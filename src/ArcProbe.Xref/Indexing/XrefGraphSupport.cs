using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ArcProbe.Domain.Contracts;

namespace ArcProbe.Xref.Indexing;

internal static class XrefGraphSupport
{
    public static XrefNode CreateNode(
        string id,
        string kind,
        string domainKey,
        string sourceUri,
        Action<Utf8JsonWriter>? writeMetadata = null)
    {
        var metadataJson = CreateMetadataJson(writeMetadata);
        var contentHash = CreateContentHash(kind, domainKey, metadataJson);
        return new XrefNode(id, kind, domainKey, sourceUri, contentHash, metadataJson);
    }

    public static XrefNode CreateUiLayoutNode(string layoutUri)
    {
        var normalizedUri = layoutUri.Trim();
        return CreateNode(
            string.Concat("ui-layout:", normalizedUri),
            "UiLayout",
            normalizedUri,
            normalizedUri);
    }

    public static string CreateMetadataJson(Action<Utf8JsonWriter>? writeMetadata)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writeMetadata?.Invoke(writer);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    public static void WriteOptionalString(Utf8JsonWriter writer, string propertyName, string? value)
    {
        if (value is not null)
        {
            writer.WriteString(propertyName, value);
        }
    }

    public static XrefSnapshot Finish(
        IEnumerable<XrefNode> nodes,
        IEnumerable<XrefEdge> edges,
        IReadOnlyDictionary<string, string>? inputSha256)
    {
        var snapshot = new XrefSnapshot(
            nodes,
            edges,
            inputSha256 ?? new Dictionary<string, string>(StringComparer.Ordinal));
        return XrefGraphNormalizer.Normalize(snapshot);
    }

    private static string CreateContentHash(string kind, string domainKey, string metadataJson)
    {
        var bytes = Encoding.UTF8.GetBytes(string.Concat(kind, "\u001f", domainKey, "\u001f", metadataJson));
        return string.Concat("sha256:", Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
    }
}
