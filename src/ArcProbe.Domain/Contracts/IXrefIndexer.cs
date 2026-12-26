using ArcProbe.Domain.Workspace;

namespace ArcProbe.Domain.Contracts;

public interface IXrefIndexer
{
    Task<XrefSnapshot> BuildAsync(
        WorkspaceContext workspace,
        CancellationToken cancellationToken);
}

public sealed record XrefNode(
    string Id,
    string Kind,
    string DomainKey,
    string SourceUri,
    string ContentHash,
    string MetadataJson);

public sealed record XrefEdge(
    string SourceId,
    string TargetId,
    string Relation,
    string ArgumentsJson);

public sealed record XrefSnapshot
{
    public XrefSnapshot(
        IEnumerable<XrefNode> nodes,
        IEnumerable<XrefEdge> edges,
        IReadOnlyDictionary<string, string> inputSha256)
    {
        Nodes = ContractCollections.Copy(nodes, nameof(nodes));
        Edges = ContractCollections.Copy(edges, nameof(edges));
        InputSha256 = ContractCollections.Copy(inputSha256, nameof(inputSha256));
    }

    public IReadOnlyList<XrefNode> Nodes { get; }

    public IReadOnlyList<XrefEdge> Edges { get; }

    public IReadOnlyDictionary<string, string> InputSha256 { get; }
}
