using ArcProbe.Domain.Contracts;
using ArcProbe.Xref.Indexing;
using ArcProbe.Xref.Queries;
using ArcProbe.Xref.Storage;

namespace ArcProbe.Xref.Tests.Queries;

public sealed class XrefDiffServiceTests
{
    [Fact]
    public async Task CompareAsyncReportsTheXqEdgeMissingFromCommand1761()
    {
        using var fixture = await DiffFixture.CreateAsync();

        var result = await fixture.Service.CompareAsync(
            new XrefQuery("1626", "battle_command"),
            new XrefQuery("1761", "battle_command"),
            CancellationToken.None);

        var missing = Assert.Single(result.MissingEdges);
        Assert.Equal("Xq", missing.Edge.Relation);
        Assert.Equal("400", missing.TargetDomainKey);
        Assert.Equal("synthetic://commands/1626.cfg", missing.BaseSourceUri);
        Assert.Equal("synthetic://commands/1761.cfg", missing.TargetSourceUri);
    }

    [Fact]
    public async Task CompareAsyncNormalizesJsonAndHonorsRequestedRelationships()
    {
        using var fixture = await DiffFixture.CreateAsync(includeSecondMissingEffect: true);

        var result = await fixture.Service.CompareAsync(
            new XrefQuery("1626", "battle_command"),
            new XrefQuery("1761", "battle_command"),
            ["child", "effect"],
            CancellationToken.None);

        var missing = Assert.Single(result.MissingEdges);
        Assert.Equal("Effect", missing.Edge.Relation);
        Assert.Equal("301", missing.TargetDomainKey);
        Assert.Equal("synthetic://commands/1626.cfg", missing.BaseSourceUri);
        Assert.Equal("synthetic://commands/1761.cfg", missing.TargetSourceUri);
    }

    [Fact]
    public async Task CompareAsyncSortsMissingEdgesByRelationAndTargetKey()
    {
        using var fixture = await DiffFixture.CreateAsync(includeMultipleMissingEdges: true);

        var result = await fixture.Service.CompareAsync(
            new XrefQuery("1626", "battle_command"),
            new XrefQuery("1761", "battle_command"),
            CancellationToken.None);

        Assert.Equal(
            [("Effect", "301"), ("Effect", "302"), ("Xq", "400")],
            result.MissingEdges.Select(edge => (edge.Edge.Relation, edge.TargetDomainKey)));
    }

    [Fact]
    public async Task CompareAsyncAppliesNativeTableInclusionToBothGraphs()
    {
        using var fixture = await DiffFixture.CreateAsync(includeNativeLookup: true);
        var baseQuery = new XrefQuery("1626", "battle_command", IncludeNativeTables: true);

        var targetExcluded = await fixture.Service.CompareAsync(
            baseQuery,
            new XrefQuery("1761", "battle_command", IncludeNativeTables: false),
            ["lookup_table"],
            CancellationToken.None);
        var bothIncluded = await fixture.Service.CompareAsync(
            baseQuery,
            new XrefQuery("1761", "battle_command", IncludeNativeTables: true),
            ["lookup_table"],
            CancellationToken.None);

        var missing = Assert.Single(targetExcluded.MissingEdges);
        Assert.Equal("LookupTable", missing.Edge.Relation);
        Assert.Equal("500", missing.TargetDomainKey);
        Assert.Equal("synthetic://commands/1626.cfg", missing.BaseSourceUri);
        Assert.Equal("synthetic://commands/1761.cfg", missing.TargetSourceUri);
        Assert.Empty(bothIncluded.MissingEdges);
    }

    private sealed class DiffFixture : IDisposable
    {
        private DiffFixture(XrefDiffService service, string directoryPath)
        {
            Service = service;
            DirectoryPath = directoryPath;
        }

        public XrefDiffService Service { get; }

        public string DirectoryPath { get; }

        public static async Task<DiffFixture> CreateAsync(
            bool includeSecondMissingEffect = false,
            bool includeMultipleMissingEdges = false,
            bool includeNativeLookup = false)
        {
            var directoryPath = Path.Combine(
                Path.GetTempPath(),
                "ArcProbe.Xref.Tests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directoryPath);
            var database = new XrefDatabase(Path.Combine(directoryPath, "xref.db"));
            var nodes = new List<XrefNode>
            {
                Node("command:1626", "BattleCommand", "1626", "synthetic://commands/1626.cfg"),
                Node("command:1761", "BattleCommand", "1761", "synthetic://commands/1761.cfg"),
                Node("command:200", "BattleCommand", "200", "synthetic://commands/200.cfg"),
                Node("effect:300", "EffectArchive", "300", "synthetic://effects/300.arc"),
                Node("xq:400", "XqScript", "400", "synthetic://scripts/400.xq")
            };
            var edges = new List<XrefEdge>
            {
                new XrefEdge("command:1626", "command:200", "Child", "{\"index\":0}"),
                new XrefEdge(
                    "command:1626",
                    "effect:300",
                    "Effect",
                    "{\"slot\":1,\"label\":\"spark\"}"),
                new XrefEdge("command:1626", "xq:400", "Xq", "{}"),
                new XrefEdge("command:1761", "command:200", "Child", "{\"index\":0}"),
                new XrefEdge(
                    "command:1761",
                    "effect:300",
                    "Effect",
                    "{\"label\":\"spark\",\"slot\":1}")
            };
            if (includeSecondMissingEffect)
            {
                nodes.Add(Node("effect:301", "EffectArchive", "301", "synthetic://effects/301.arc"));
                edges.Add(new XrefEdge("command:1626", "effect:301", "Effect", "{\"slot\":2}"));
            }

            if (includeMultipleMissingEdges)
            {
                nodes.Add(Node("effect:301", "EffectArchive", "301", "synthetic://effects/301.arc"));
                nodes.Add(Node("effect:302", "EffectArchive", "302", "synthetic://effects/302.arc"));
                edges.Add(new XrefEdge("command:1626", "effect:302", "Effect", "{\"slot\":3}"));
                edges.Add(new XrefEdge("command:1626", "effect:301", "Effect", "{\"slot\":2}"));
            }

            if (includeNativeLookup)
            {
                nodes.Add(Node("native:500", "NativeCode", "500", "synthetic://native/500.bin"));
                edges.Add(new XrefEdge("command:1626", "native:500", "LookupTable", "{}"));
                edges.Add(new XrefEdge("command:1761", "native:500", "LookupTable", "{}"));
            }

            var snapshot = new XrefSnapshot(
                nodes,
                edges,
                new Dictionary<string, string> { ["synthetic://profile.json"] = "hash" });
            var indexer = new XrefIndexer(
                database,
                (_, _) => throw new InvalidOperationException());
            await indexer.IndexAsync(snapshot, "synthetic", CancellationToken.None);
            return new DiffFixture(new XrefDiffService(database), directoryPath);
        }

        public void Dispose()
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(DirectoryPath))
            {
                Directory.Delete(DirectoryPath, recursive: true);
            }
        }

        private static XrefNode Node(string id, string kind, string key, string uri) =>
            new(id, kind, key, uri, "content-hash", "{}");
    }
}
