using ArcProbe.Domain.Contracts;

namespace ArcProbe.Xref.Queries;

public interface IXrefDiffQuery
{
    Task<XrefDiffResult> CompareAsync(
        XrefQuery baseQuery,
        XrefQuery targetQuery,
        CancellationToken cancellationToken);
}
