using ArcProbe.Domain.Contracts;
using ArcProbe.Xref.Indexing;
using ArcProbe.Xref.Model;
using ArcProbe.Xref.Storage;

namespace ArcProbe.Xref.Queries;

public sealed class XrefQueryService : IXrefQuery
{
    private readonly XrefDatabase _database;

    public XrefQueryService(XrefDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
    }

    public Task<XrefQueryResult> QueryAsync(
        XrefQuery query,
        CancellationToken cancellationToken) =>
        QueryCoreAsync(query, requestedRelationships: null, cancellationToken);

    public Task<XrefQueryResult> QueryAsync(
        XrefQuery query,
        IReadOnlyCollection<string> requestedRelationships,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(requestedRelationships);
        return QueryCoreAsync(query, requestedRelationships, cancellationToken);
    }

    private async Task<XrefQueryResult> QueryCoreAsync(
        XrefQuery query,
        IReadOnlyCollection<string>? requestedRelationships,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var state = await _database.ReadStateAsync(cancellationToken);
        var root = FindNode(state.Nodes, query.Domain, query.QueryId);
        if (root is null)
        {
            return new XrefQueryResult([], [], state.InputSha256);
        }

        var relationFilter = CreateRelationFilter(requestedRelationships);
        var selectedEdges = SelectEdges(
                state.Edges,
                root,
                relationFilter,
                query.IncludeNativeTables)
            .OrderBy(edge => edge.Source.Node.SourceUri, StringComparer.Ordinal)
            .ThenBy(edge => edge.Edge.Relation, StringComparer.Ordinal)
            .ThenBy(edge => edge.Target.Node.DomainKey, StringComparer.Ordinal)
            .ThenBy(edge => edge.Target.Node.SourceUri, StringComparer.Ordinal)
            .ThenBy(edge => edge.Source.Node.DomainKey, StringComparer.Ordinal)
            .ThenBy(edge => edge.Source.KindKey, StringComparer.Ordinal)
            .ThenBy(edge => edge.Target.KindKey, StringComparer.Ordinal)
            .ThenBy(edge => edge.Edge.ArgumentsJson, StringComparer.Ordinal)
            .ThenBy(edge => edge.Source.Node.Id, StringComparer.Ordinal)
            .ThenBy(edge => edge.Target.Node.Id, StringComparer.Ordinal)
            .ToArray();
        var selectedNodes = new Dictionary<string, XrefStoredNode>(StringComparer.Ordinal)
        {
            [root.IdentityKey] = root
        };
        foreach (var edge in selectedEdges)
        {
            selectedNodes[edge.Source.IdentityKey] = edge.Source;
            selectedNodes[edge.Target.IdentityKey] = edge.Target;
        }

        return new XrefQueryResult(
            selectedNodes.Values
                .Select(node => node.Node)
                .OrderBy(node => node.SourceUri, StringComparer.Ordinal)
                .ThenBy(node => node.Kind, StringComparer.Ordinal)
                .ThenBy(node => node.DomainKey, StringComparer.Ordinal)
                .ThenBy(node => node.Id, StringComparer.Ordinal),
            selectedEdges.Select(edge => edge.Edge),
            state.InputSha256);
    }

    private static XrefStoredNode? FindNode(
        IReadOnlyList<XrefStoredNode> nodes,
        string domain,
        string queryId)
    {
        var kindKey = XrefGraphNormalizer.NormalizeToken(domain, nameof(domain));
        var domainKey = XrefGraphNormalizer.NormalizeDomainKey(queryId, nameof(queryId));
        return nodes.SingleOrDefault(node =>
            string.Equals(node.KindKey, kindKey, StringComparison.Ordinal) &&
            string.Equals(node.Node.DomainKey, domainKey, StringComparison.Ordinal));
    }

    private static HashSet<string>? CreateRelationFilter(
        IReadOnlyCollection<string>? requestedRelationships)
    {
        if (requestedRelationships is null)
        {
            return null;
        }

        return requestedRelationships
            .Select(relation => XrefGraphNormalizer.NormalizeToken(relation, nameof(requestedRelationships)))
            .ToHashSet(StringComparer.Ordinal);
    }

    private static IEnumerable<XrefStoredEdge> SelectEdges(
        IReadOnlyList<XrefStoredEdge> edges,
        XrefStoredNode root,
        HashSet<string>? relationFilter,
        bool includeNativeTables)
    {
        if (relationFilter is null)
        {
            return edges.Where(edge =>
                IsIncident(edge, root) &&
                (includeNativeTables ||
                 !string.Equals(edge.RelationKey, XrefRelations.LookupTableKey, StringComparison.Ordinal)));
        }

        var visited = new HashSet<string>(StringComparer.Ordinal) { root.IdentityKey };
        var selected = new List<XrefStoredEdge>();
        var frontier = new Queue<XrefStoredNode>();
        frontier.Enqueue(root);
        while (frontier.TryDequeue(out var current))
        {
            foreach (var edge in edges)
            {
                if (!relationFilter.Contains(edge.RelationKey) ||
                    (!includeNativeTables &&
                     string.Equals(edge.RelationKey, XrefRelations.LookupTableKey, StringComparison.Ordinal)) ||
                    !IsIncident(edge, current))
                {
                    continue;
                }

                selected.Add(edge);
                var neighbor = string.Equals(edge.Source.IdentityKey, current.IdentityKey, StringComparison.Ordinal)
                    ? edge.Target
                    : edge.Source;
                if (visited.Add(neighbor.IdentityKey))
                {
                    frontier.Enqueue(neighbor);
                }
            }
        }

        return selected.DistinctBy(edge => CreateEdgeIdentity(edge));
    }

    private static bool IsIncident(XrefStoredEdge edge, XrefStoredNode node) =>
        string.Equals(edge.Source.IdentityKey, node.IdentityKey, StringComparison.Ordinal) ||
        string.Equals(edge.Target.IdentityKey, node.IdentityKey, StringComparison.Ordinal);

    private static string CreateEdgeIdentity(XrefStoredEdge edge) =>
        string.Join(
            '\u001f',
            edge.Source.IdentityKey,
            edge.Target.IdentityKey,
            edge.RelationKey,
            edge.Edge.ArgumentsJson);
}
