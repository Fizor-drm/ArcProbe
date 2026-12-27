using System.Text;
using System.Text.Json;
using ArcProbe.Domain.Contracts;

namespace ArcProbe.Xref.Indexing;

internal static class XrefGraphNormalizer
{
    public static XrefSnapshot Normalize(XrefSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var nodesByIdentity = new Dictionary<string, NormalizedNode>(StringComparer.Ordinal);
        var identitiesById = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var inputNode in snapshot.Nodes)
        {
            ArgumentNullException.ThrowIfNull(inputNode);
            var node = NormalizeNode(inputNode);
            var identityKey = IdentityKey(node.KindKey, node.DomainKey);

            if (nodesByIdentity.TryGetValue(identityKey, out var existing))
            {
                if (!SameNodeData(existing.Node, node.Node))
                {
                    throw new InvalidOperationException(
                        $"Node identity '{node.KindKey}:{node.DomainKey}' has conflicting data.");
                }

                if (StringComparer.Ordinal.Compare(node.Node.Kind, existing.Node.Kind) < 0)
                {
                    nodesByIdentity[identityKey] = node;
                }
            }
            else
            {
                nodesByIdentity.Add(identityKey, node);
            }

            if (identitiesById.TryGetValue(node.Node.Id, out var existingIdentity) &&
                !string.Equals(existingIdentity, identityKey, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Node ID '{node.Node.Id}' resolves to more than one domain identity.");
            }

            identitiesById[node.Node.Id] = identityKey;
        }

        var nodes = OrderNodes(nodesByIdentity);
        var edgesBySignature = new Dictionary<string, NormalizedEdge>(StringComparer.Ordinal);
        foreach (var inputEdge in snapshot.Edges)
        {
            ArgumentNullException.ThrowIfNull(inputEdge);
            var sourceId = RequireValue(inputEdge.SourceId, nameof(inputEdge.SourceId));
            var targetId = RequireValue(inputEdge.TargetId, nameof(inputEdge.TargetId));
            if (!identitiesById.TryGetValue(sourceId, out var sourceIdentity))
            {
                throw new InvalidOperationException($"Edge source ID '{sourceId}' does not match a node.");
            }

            if (!identitiesById.TryGetValue(targetId, out var targetIdentity))
            {
                throw new InvalidOperationException($"Edge target ID '{targetId}' does not match a node.");
            }

            var source = nodesByIdentity[sourceIdentity];
            var target = nodesByIdentity[targetIdentity];
            var relation = RequireValue(inputEdge.Relation, nameof(inputEdge.Relation));
            var relationKey = NormalizeToken(relation);
            var argumentsJson = CanonicalizeJson(inputEdge.ArgumentsJson, nameof(inputEdge.ArgumentsJson));
            var edge = new XrefEdge(source.Node.Id, target.Node.Id, relation, argumentsJson);
            var signature = string.Join(
                '\u001f',
                sourceIdentity,
                targetIdentity,
                relationKey,
                argumentsJson);

            if (edgesBySignature.TryGetValue(signature, out var existing) &&
                !string.Equals(existing.Edge.Relation, edge.Relation, StringComparison.Ordinal) &&
                StringComparer.Ordinal.Compare(edge.Relation, existing.Edge.Relation) >= 0)
            {
                continue;
            }

            edgesBySignature[signature] = new NormalizedEdge(source, target, relationKey, edge);
        }

        var edges = edgesBySignature.Values
            .OrderBy(edge => edge.Source.Node.SourceUri, StringComparer.Ordinal)
            .ThenBy(edge => edge.Edge.Relation, StringComparer.Ordinal)
            .ThenBy(edge => edge.Target.DomainKey, StringComparer.Ordinal)
            .ThenBy(edge => edge.Source.DomainKey, StringComparer.Ordinal)
            .ThenBy(edge => edge.Source.KindKey, StringComparer.Ordinal)
            .ThenBy(edge => edge.Target.KindKey, StringComparer.Ordinal)
            .ThenBy(edge => edge.Edge.ArgumentsJson, StringComparer.Ordinal)
            .ThenBy(edge => edge.Source.Node.Id, StringComparer.Ordinal)
            .ThenBy(edge => edge.Target.Node.Id, StringComparer.Ordinal)
            .Select(edge => edge.Edge)
            .ToArray();
        var inputSha256 = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in snapshot.InputSha256)
        {
            if (string.IsNullOrWhiteSpace(item.Key))
            {
                throw new ArgumentException("Input hash keys must not be empty.", nameof(snapshot));
            }

            if (string.IsNullOrWhiteSpace(item.Value))
            {
                throw new ArgumentException("Input hash values must not be empty.", nameof(snapshot));
            }

            inputSha256.Add(item.Key, item.Value);
        }

        return new XrefSnapshot(nodes.Select(node => node.Node), edges, inputSha256);
    }

    public static string NormalizeToken(string value, string parameterName = "value")
    {
        var trimmed = RequireValue(value, parameterName);
        var normalized = new StringBuilder(trimmed.Length);
        foreach (var character in trimmed)
        {
            if (char.IsLetterOrDigit(character))
            {
                normalized.Append(char.ToLowerInvariant(character));
            }
        }

        if (normalized.Length == 0)
        {
            throw new ArgumentException("A normalized token must contain a letter or digit.", parameterName);
        }

        return normalized.ToString();
    }

    public static string NormalizeDomainKey(string value, string parameterName = "domainKey") =>
        RequireValue(value, parameterName);

    public static string CanonicalizeJson(string json, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new ArgumentException("JSON metadata must not be empty.", parameterName);
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                WriteCanonicalJson(document.RootElement, writer);
            }

            return Encoding.UTF8.GetString(stream.ToArray());
        }
        catch (JsonException exception)
        {
            throw new ArgumentException("JSON metadata is malformed.", parameterName, exception);
        }
    }

    public static string IdentityKey(string kindKey, string domainKey) =>
        string.Concat(kindKey, "\u001f", domainKey);

    private static NormalizedNode NormalizeNode(XrefNode input)
    {
        var id = RequireValue(input.Id, nameof(input.Id));
        var kind = RequireValue(input.Kind, nameof(input.Kind));
        var domainKey = NormalizeDomainKey(input.DomainKey, nameof(input.DomainKey));
        var sourceUri = RequireValue(input.SourceUri, nameof(input.SourceUri));
        var contentHash = RequireValue(input.ContentHash, nameof(input.ContentHash));
        var metadataJson = CanonicalizeJson(input.MetadataJson, nameof(input.MetadataJson));
        return new NormalizedNode(
            new XrefNode(id, kind, domainKey, sourceUri, contentHash, metadataJson),
            NormalizeToken(kind, nameof(input.Kind)),
            domainKey);
    }

    private static IReadOnlyList<NormalizedNode> OrderNodes(
        IReadOnlyDictionary<string, NormalizedNode> nodesByIdentity) =>
        nodesByIdentity.Values
            .OrderBy(node => node.Node.SourceUri, StringComparer.Ordinal)
            .ThenBy(node => node.Node.Kind, StringComparer.Ordinal)
            .ThenBy(node => node.DomainKey, StringComparer.Ordinal)
            .ThenBy(node => node.Node.Id, StringComparer.Ordinal)
            .ToArray();

    private static bool SameNodeData(XrefNode left, XrefNode right) =>
        string.Equals(left.Id, right.Id, StringComparison.Ordinal) &&
        string.Equals(left.DomainKey, right.DomainKey, StringComparison.Ordinal) &&
        string.Equals(left.SourceUri, right.SourceUri, StringComparison.Ordinal) &&
        string.Equals(left.ContentHash, right.ContentHash, StringComparison.Ordinal) &&
        string.Equals(left.MetadataJson, right.MetadataJson, StringComparison.Ordinal);

    private static string RequireValue(string value, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameterName);
        return value.Trim();
    }

    private static void WriteCanonicalJson(JsonElement element, Utf8JsonWriter writer)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject().OrderBy(item => item.Name, StringComparer.Ordinal))
                {
                    if (!names.Add(property.Name))
                    {
                        throw new ArgumentException("JSON object property names must be unique.", "json");
                    }

                    writer.WritePropertyName(property.Name);
                    WriteCanonicalJson(property.Value, writer);
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteCanonicalJson(item, writer);
                }

                writer.WriteEndArray();
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }
}

internal sealed record NormalizedNode(XrefNode Node, string KindKey, string DomainKey)
{
    public string IdentityKey => XrefGraphNormalizer.IdentityKey(KindKey, DomainKey);
}

internal sealed record NormalizedEdge(
    NormalizedNode Source,
    NormalizedNode Target,
    string RelationKey,
    XrefEdge Edge);
