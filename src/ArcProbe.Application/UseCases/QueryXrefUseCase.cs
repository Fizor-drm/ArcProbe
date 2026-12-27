using ArcProbe.Domain.Contracts;

namespace ArcProbe.Application.UseCases;

public sealed class QueryXrefUseCase
{
    private const string Operation = "xref query";
    private readonly IXrefQuery _query;

    public QueryXrefUseCase(IXrefQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        _query = query;
    }

    public async Task<XrefQueryResult> ExecuteAsync(
        XrefQuery query,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);

        try
        {
            return await _query.QueryAsync(query, cancellationToken);
        }
        catch (Exception exception)
        {
            throw new ApplicationOperationException(
                UseCaseDiagnostics.Map(exception, Operation),
                exception);
        }
    }
}
