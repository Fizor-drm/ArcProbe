using ArcProbe.Domain.Contracts;
using ArcProbe.Xref.Indexing;
using ArcProbe.Xref.Queries;
using ArcProbe.Xref.Storage;

namespace ArcProbe.Xref.Tests.Queries;

public sealed class XrefQueryServiceTests
{
    [Fact]
    public async Task QueryAsyncReturnsOnlyRequestedRelationshipsInStableOrder()
    {
        using var fixture = await QueryFixture.CreateAsync();
        var query = new XrefQuery("1626", "battle_command");

        var result = await fixture.Service.QueryAsync(
            query,
            ["effect", "child"],
            CancellationToken.None);

        Assert.Equal(["Child", "Effect"], result.Edges.Select(edge => edge.Relation));
        Assert.DoesNotContain(result.Edges, edge => edge.Relation == "Xq");
        Assert.DoesNotContain(result.Nodes, node => node.DomainKey == "400");
        Assert.Equal(
            ["synthetic://commands/1626.cfg", "synthetic://commands/200.cfg", "synthetic://effects/300.arc"],
            result.Nodes.Select(node => node.SourceUri));
        Assert.Equal("hash", result.InputSha256["synthetic://profile.json"]);
    }

    [Fact]
    public async Task QueryAsyncIncludesNativeLookupOnlyWhenRequested()
    {
        using var fixture = await QueryFixture.CreateAsync(includeLookup: true);

        var withoutNative = await fixture.Service.QueryAsync(
            new XrefQuery("1626", "battle_command", IncludeNativeTables: false),
            CancellationToken.None);
        var withNative = await fixture.Service.QueryAsync(
            new XrefQuery("1626", "battle_command", IncludeNativeTables: true),
            CancellationToken.None);

        Assert.DoesNotContain(withoutNative.Edges, edge => edge.Relation == "LookupTable");
        Assert.Contains(withNative.Edges, edge => edge.Relation == "LookupTable");
    }

    [Fact]
    public async Task QueryAsyncSortsBySourceUriRelationAndTargetKey()
    {
        using var fixture = await QueryFixture.CreateAsync(includeOrderingEdges: true);

        var result = await fixture.Service.QueryAsync(
            new XrefQuery("1626", "battle_command"),
            ["effect", "reference"],
            CancellationToken.None);

        Assert.Equal(
            [
                ("Reference", "command:1626"),
                ("Effect", "effect:300"),
                ("Effect", "effect:301"),
                ("Effect", "effect:302"),
                ("Reference", "command:1626")
            ],
            result.Edges.Select(edge => (edge.Relation, edge.TargetId)));
        Assert.Equal(
            [
                "synthetic://a-source/100.cfg",
                "synthetic://commands/1626.cfg",
                "synthetic://commands/1626.cfg",
                "synthetic://commands/1626.cfg",
                "synthetic://z-source/50.cfg"
            ],
            result.Edges.Select(edge => result.Nodes.Single(node => node.Id == edge.SourceId).SourceUri));
    }

    [Fact]
    public async Task QueryAsyncTraversesRequestedRelationshipsAcrossMultipleHops()
    {
        using var fixture = await QueryFixture.CreateAsync(includeTraversalChain: true);

        var result = await fixture.Service.QueryAsync(
            new XrefQuery("1626", "battle_command"),
            ["child", "effect"],
            CancellationToken.None);

        Assert.Contains(result.Edges, edge => edge.TargetId == "effect:303");
        Assert.Contains(result.Nodes, node => node.DomainKey == "303");
        Assert.DoesNotContain(result.Edges, edge => edge.Relation == "Xq");
        Assert.DoesNotContain(result.Nodes, node => node.DomainKey == "401");
    }

    private sealed class QueryFixture : IDisposable
    {
        private QueryFixture(XrefDatabase database, XrefQueryService service, string directoryPath)
        {
            Database = database;
            Service = service;
            DirectoryPath = directoryPath;
        }

        public XrefDatabase Database { get; }

        public XrefQueryService Service { get; }

        public string DirectoryPath { get; }

        public static async Task<QueryFixture> CreateAsync(
            bool includeLookup = false,
            bool includeOrderingEdges = false,
            bool includeTraversalChain = false)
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
                Node("effect:300", "EffectArchive", "300", "synthetic://effects/300.arc"),
                Node("command:200", "BattleCommand", "200", "synthetic://commands/200.cfg"),
                Node("xq:400", "XqScript", "400", "synthetic://scripts/400.xq")
            };
            var edges = new List<XrefEdge>
            {
                new("command:1626", "xq:400", "Xq", "{}"),
                new("command:1626", "effect:300", "Effect", "{}"),
                new("command:1626", "command:200", "Child", "{}")
            };
            if (includeLookup)
            {
                nodes.Add(Node("native:500", "NativeCode", "500", "synthetic://native/500.bin"));
                edges.Add(new("command:1626", "native:500", "LookupTable", "{}"));
            }

            if (includeOrderingEdges)
            {
                nodes.Add(Node("command:100", "BattleCommand", "100", "synthetic://a-source/100.cfg"));
                nodes.Add(Node("command:50", "BattleCommand", "50", "synthetic://z-source/50.cfg"));
                nodes.Add(Node("effect:301", "EffectArchive", "301", "synthetic://effects/301.arc"));
                nodes.Add(Node("effect:302", "EffectArchive", "302", "synthetic://effects/302.arc"));
                edges.Add(new("command:100", "command:1626", "Reference", "{}"));
                edges.Add(new("command:50", "command:1626", "Reference", "{}"));
                edges.Add(new("command:1626", "effect:302", "Effect", "{}"));
                edges.Add(new("command:1626", "effect:301", "Effect", "{}"));
            }

            if (includeTraversalChain)
            {
                nodes.Add(Node("effect:303", "EffectArchive", "303", "synthetic://effects/303.arc"));
                nodes.Add(Node("xq:401", "XqScript", "401", "synthetic://scripts/401.xq"));
                edges.Add(new("command:200", "effect:303", "Effect", "{}"));
                edges.Add(new("command:200", "xq:401", "Xq", "{}"));
            }

            var snapshot = new XrefSnapshot(
                nodes,
                edges,
                new Dictionary<string, string> { ["synthetic://profile.json"] = "hash" });
            var indexer = new XrefIndexer(
                database,
                (_, _) => throw new InvalidOperationException());
            await indexer.IndexAsync(snapshot, "synthetic", CancellationToken.None);
            return new QueryFixture(database, new XrefQueryService(database), directoryPath);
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
