using ArcProbe.Adapters.Gdb;
using ArcProbe.Application.UseCases;
using ArcProbe.Domain.Contracts;

namespace ArcProbe.Application.Tests.UseCases;

public sealed class QueryXrefUseCaseTests
{
    [Fact]
    public async Task ExecuteDelegatesQueryAndReturnsResultWithoutReordering()
    {
        var query = new XrefQuery("1626", "BattleCommand", IncludeNativeTables: true);
        var expected = new XrefQueryResult(
            [],
            [],
            new Dictionary<string, string> { ["code.bin"] = "synthetic-sha256" });
        var dependency = new RecordingQuery(expected);
        var useCase = new QueryXrefUseCase(dependency);

        var first = await useCase.ExecuteAsync(query, CancellationToken.None);
        var second = await useCase.ExecuteAsync(query, CancellationToken.None);

        Assert.Same(expected, first);
        Assert.Same(expected, second);
        Assert.Equal([query, query], dependency.Queries);
        Assert.All(dependency.CancellationTokens, token => Assert.Equal(CancellationToken.None, token));
    }

    [Fact]
    public async Task ExecuteMapsCancellationToStableDiagnosticException()
    {
        var useCase = new QueryXrefUseCase(
            new FailingQuery(new OperationCanceledException("Synthetic cancellation.")));

        var exception = await Assert.ThrowsAsync<ApplicationOperationException>(() =>
            useCase.ExecuteAsync(
                new XrefQuery("1626", "BattleCommand"),
                CancellationToken.None));

        Assert.Equal("L5-CANCEL-001", exception.Diagnostic.Code);
    }

    [Fact]
    public async Task ExecuteMapsAdapterFailureToStableDiagnosticException()
    {
        var failure = new GdbMiAdapterException(
            GdbMiAdapterFailureKind.CommandFailed,
            "Synthetic query failure.",
            "-query",
            response: null);
        var useCase = new QueryXrefUseCase(new FailingQuery(failure));

        var exception = await Assert.ThrowsAsync<ApplicationOperationException>(() =>
            useCase.ExecuteAsync(
                new XrefQuery("1626", "BattleCommand"),
                CancellationToken.None));

        Assert.Equal("L5-ADAPTER-001", exception.Diagnostic.Code);
        Assert.Equal("-query", exception.Diagnostic.Location);
    }

    private sealed class RecordingQuery(XrefQueryResult result) : IXrefQuery
    {
        public List<XrefQuery> Queries { get; } = [];

        public List<CancellationToken> CancellationTokens { get; } = [];

        public Task<XrefQueryResult> QueryAsync(XrefQuery query, CancellationToken cancellationToken)
        {
            Queries.Add(query);
            CancellationTokens.Add(cancellationToken);
            return Task.FromResult(result);
        }
    }

    private sealed class FailingQuery(Exception failure) : IXrefQuery
    {
        public Task<XrefQueryResult> QueryAsync(XrefQuery query, CancellationToken cancellationToken) =>
            Task.FromException<XrefQueryResult>(failure);
    }
}
