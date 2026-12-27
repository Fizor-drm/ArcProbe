using System.Collections.ObjectModel;
using ArcProbe.Domain.Contracts;
using ArcProbe.Xref.Indexing;
using ArcProbe.Xref.Model;
using ArcProbe.Xref.Storage;

namespace ArcProbe.Xref.Queries;

public sealed class XrefDiffService : IXrefDiffQuery
{
    private readonly XrefDatabase _database;

    public XrefDiffService(XrefDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
    }

    public Task<XrefDiffResult> CompareAsync(
        XrefQuery baseQuery,
        XrefQuery targetQuery,
        CancellationToken cancellationToken) =>
        CompareCoreAsync(baseQuery, targetQuery, requestedRelationships: null, cancellationToken);

    public Task<XrefDiffResult> CompareAsync(
        XrefQuery baseQuery,
        XrefQuery targetQuery,
        IReadOnlyCollection<string> requestedRelationships,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(requestedRelationships);
        return CompareCoreAsync(baseQuery, targetQuery, requestedRelationships, cancellationToken);
    }

    private async Task<XrefDiffResult> CompareCoreAsync(
        XrefQuery baseQuery,
        XrefQuery targetQuery,
        IReadOnlyCollection<string>? requestedRelationships,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(baseQuery);
        ArgumentNullException.ThrowIfNull(targetQuery);
        var state = await _database.ReadStateAsync(cancellationToken);
        var baseNode = FindNode(state.Nodes, baseQuery.Domain, baseQuery.QueryId);
        if (baseNode is null)
        {
            return new XrefDiffResult([], state.InputSha256);
        }

        var targetNode = FindNode(state.Nodes, targetQuery.Domain, targetQuery.QueryId);
        var relationFilter = CreateRelationFilter(requestedRelationships);
        var targetEdgeSignatures = state.Edges
            .Where(edge => targetNode is not null &&
                           string.Equals(edge.Source.IdentityKey, targetNode.IdentityKey, StringComparison.Ordinal))
            .Where(edge => IsIncludedByQuery(edge, targetQuery))
            .Select(CreateSignature)
            .ToHashSet();
        var missingEdges = state.Edges
            .Where(edge => string.Equals(edge.Source.IdentityKey, baseNode.IdentityKey, StringComparison.Ordinal))
            .Where(edge => relationFilter is null || relationFilter.Contains(edge.RelationKey))
            .Where(edge => IsIncludedByQuery(edge, baseQuery))
            .Where(edge => !targetEdgeSignatures.Contains(CreateSignature(edge)))
            .Select(edge => new XrefDiffEdge(
                edge.Edge,
                edge.Target.KindKey,
                edge.Target.Node.DomainKey,
                edge.Source.Node.SourceUri,
                targetNode?.Node.SourceUri))
            .OrderBy(edge => edge.BaseSourceUri, StringComparer.Ordinal)
            .ThenBy(edge => edge.Edge.Relation, StringComparer.Ordinal)
            .ThenBy(edge => edge.TargetDomainKey, StringComparer.Ordinal)
            .ThenBy(edge => edge.TargetKind, StringComparer.Ordinal)
            .ThenBy(edge => edge.Edge.ArgumentsJson, StringComparer.Ordinal)
            .ToArray();

        return new XrefDiffResult(missingEdges, state.InputSha256);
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

    private static DiffEdgeSignature CreateSignature(XrefStoredEdge edge) =>
        new(
            edge.RelationKey,
            edge.Source.KindKey,
            edge.Target.KindKey,
            edge.Target.Node.DomainKey,
            edge.Edge.ArgumentsJson);

    private static bool IsIncludedByQuery(XrefStoredEdge edge, XrefQuery query) =>
        query.IncludeNativeTables ||
        !string.Equals(edge.RelationKey, XrefRelations.LookupTableKey, StringComparison.Ordinal);

    private readonly record struct DiffEdgeSignature(
        string RelationKey,
        string SourceKindKey,
        string TargetKindKey,
        string TargetDomainKey,
        string ArgumentsJson);
}

public sealed record XrefDiffEdge(
    XrefEdge Edge,
    string TargetKind,
    string TargetDomainKey,
    string BaseSourceUri,
    string? TargetSourceUri);

public sealed record XrefDiffResult
{
    public XrefDiffResult(
        IEnumerable<XrefDiffEdge> missingEdges,
        IReadOnlyDictionary<string, string> inputSha256)
    {
        ArgumentNullException.ThrowIfNull(missingEdges);
        ArgumentNullException.ThrowIfNull(inputSha256);
        MissingEdges = Array.AsReadOnly(missingEdges.ToArray());
        InputSha256 = new ReadOnlyDictionary<string, string>(
            new Dictionary<string, string>(inputSha256, StringComparer.Ordinal));
    }

    public IReadOnlyList<XrefDiffEdge> MissingEdges { get; }

    public IReadOnlyDictionary<string, string> InputSha256 { get; }
}
