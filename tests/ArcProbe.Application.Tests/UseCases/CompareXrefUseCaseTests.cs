using ArcProbe.Application.UseCases;
using ArcProbe.Domain.Contracts;
using ArcProbe.Xref.Queries;

namespace ArcProbe.Application.Tests.UseCases;

public sealed class CompareXrefUseCaseTests
{
    [Fact]
    public async Task ExecuteDelegatesBothQueriesAndReturnsTheDiffResult()
    {
        var expected = new XrefDiffResult(
            [
                new XrefDiffEdge(
                    new XrefEdge("1626", "script-42", "References", "{}"),
                    "XqScript",
                    "script",
                    "arc0://base/cfg.bin",
                    "arc0://target/cfg.bin"),
            ],
            new Dictionary<string, string> { ["input"] = "sha256" });
        var query = new RecordingXrefDiffQuery(expected);
        var useCase = new CompareXrefUseCase(query);
        var baseQuery = new XrefQuery("1626", "battle_command", IncludeNativeTables: true);
        var targetQuery = new XrefQuery("1761", "battle_command", IncludeNativeTables: true);

        var result = await useCase.ExecuteAsync(baseQuery, targetQuery, CancellationToken.None);

        Assert.Same(expected, result);
        Assert.Same(baseQuery, query.BaseQuery);
        Assert.Same(targetQuery, query.TargetQuery);
    }

    private sealed class RecordingXrefDiffQuery(XrefDiffResult result) : IXrefDiffQuery
    {
        public XrefQuery? BaseQuery { get; private set; }

        public XrefQuery? TargetQuery { get; private set; }

        public Task<XrefDiffResult> CompareAsync(
            XrefQuery baseQuery,
            XrefQuery targetQuery,
            CancellationToken cancellationToken)
        {
            BaseQuery = baseQuery;
            TargetQuery = targetQuery;
            return Task.FromResult(result);
        }
    }
}
