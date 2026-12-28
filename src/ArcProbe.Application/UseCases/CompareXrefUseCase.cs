using ArcProbe.Domain.Contracts;
using ArcProbe.Xref.Queries;

namespace ArcProbe.Application.UseCases;

public sealed class CompareXrefUseCase
{
    private const string Operation = "xref comparison";
    private readonly IXrefDiffQuery _query;

    public CompareXrefUseCase(IXrefDiffQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        _query = query;
    }

    public async Task<XrefDiffResult> ExecuteAsync(
        XrefQuery baseQuery,
        XrefQuery targetQuery,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(baseQuery);
        ArgumentNullException.ThrowIfNull(targetQuery);

        try
        {
            return await _query.CompareAsync(baseQuery, targetQuery, cancellationToken);
        }
        catch (Exception exception)
        {
            throw new ApplicationOperationException(
                UseCaseDiagnostics.Map(exception, Operation),
                exception);
        }
    }
}
