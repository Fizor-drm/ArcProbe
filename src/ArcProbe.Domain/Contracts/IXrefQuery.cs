namespace ArcProbe.Domain.Contracts;

public interface IXrefQuery
{
    Task<XrefQueryResult> QueryAsync(
        XrefQuery query,
        CancellationToken cancellationToken);
}

public sealed record XrefQuery(
    string QueryId,
    string Domain,
    bool IncludeNativeTables = false);

public sealed record XrefQueryResult
{
    public XrefQueryResult(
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
