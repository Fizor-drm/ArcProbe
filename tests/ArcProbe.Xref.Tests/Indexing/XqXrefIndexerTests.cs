using System.Text.Json;
using ArcProbe.Domain.Contracts;
using ArcProbe.Domain.Identifiers;
using ArcProbe.Domain.Ui;
using ArcProbe.Domain.Xref;
using ArcProbe.Xref.Indexing;
using ArcProbe.Xref.Model;
using ArcProbe.Xref.Queries;
using ArcProbe.Xref.Storage;

namespace ArcProbe.Xref.Tests.Indexing;

public sealed class XqXrefIndexerTests
{
    [Fact]
    public async Task IndexConnectsTextureCellToLayoutAndScriptPath()
    {
        using var fixture = await Fixture.CreateAsync();
        const string layoutUri = "synthetic://ui/menu.xa";
        const string scriptUri = "synthetic://scripts/menu.xq";
        var uiReference = new UiLayoutReference(
            layoutUri,
            Crc32Id.FromUInt32(0x1234ABCD),
            "face_icon.xi",
            new UvRectangle(0, 0, 1, 1),
            new CellCoordinate(20, 20),
            slotIndex: 1);
        var uiSnapshot = new UiXrefIndexer().Index([uiReference]);
        var xqSnapshot = new XqXrefIndexer().Index(
            [new XqFunctionReference(scriptUri, "sub15470", "DrawMenuIcon", ["slot"], 10)],
            [new XqCallReference(scriptUri, "sub15470", "DrawMenuIcon", "sub15471", null, 12, ["slot"])],
            layouts: [new XqLayoutReference(scriptUri, "sub15470", layoutUri, 14)]);
        var combined = new XrefSnapshot(
            uiSnapshot.Nodes.Concat(xqSnapshot.Nodes),
            uiSnapshot.Edges.Concat(xqSnapshot.Edges),
            new Dictionary<string, string> { ["synthetic://profile.json"] = "hash" });

        await fixture.IndexAsync(combined);
        var result = await fixture.Service.QueryAsync(
            new XrefQuery("face_icon.xi", "FaceIconCell"),
            [XrefRelations.ReferencesTexture, XrefRelations.ControlsUiLayout],
            CancellationToken.None);

        Assert.Contains(result.Nodes, node => node.Kind == "UiLayout" && node.SourceUri == layoutUri);
        Assert.Contains(result.Nodes, node => node.Kind == "XqScript" && node.SourceUri == scriptUri);
        var textureEdge = Assert.Single(result.Edges, edge => edge.Relation == XrefRelations.ReferencesTexture);
        Assert.Equal(string.Concat("ui-layout:", layoutUri), textureEdge.SourceId);
        Assert.Equal("face-icon-cell:face_icon.xi", textureEdge.TargetId);
        using var metadata = JsonDocument.Parse(textureEdge.ArgumentsJson);
        Assert.Equal(20, metadata.RootElement.GetProperty("cellX").GetInt32());
        Assert.Equal(20, metadata.RootElement.GetProperty("cellY").GetInt32());

        Assert.DoesNotContain(
            result.Edges,
            edge => edge.Relation == XrefRelations.ControlsUiLayout &&
                edge.SourceId == string.Concat("ui-layout:", layoutUri));
        var scriptControlsEdge = Assert.Single(
            result.Edges,
            edge => edge.Relation == XrefRelations.ControlsUiLayout &&
                edge.SourceId == string.Concat(
                    "xq-script:",
                    XqXrefIndexer.CreateSubscriptionDomainKey(scriptUri, "sub15470")));
        Assert.Equal(string.Concat("ui-layout:", layoutUri), scriptControlsEdge.TargetId);

        var trace = await new UiTraceXrefQueryService(fixture.Service).QueryAsync(
            new UiTraceXrefQuery(["face_icon.xi"]),
            CancellationToken.None);
        var tracedCall = Assert.Single(trace.ScriptCalls);
        Assert.Equal(scriptUri, tracedCall.ScriptUri);
        Assert.Equal("sub15470", tracedCall.CallerSubId);
        Assert.Equal("sub15471", tracedCall.CalleeSubId);
        Assert.Equal(["slot"], tracedCall.Arguments);
    }

    [Fact]
    public async Task IndexNormalizesFunctionsCallsAndConstantsWithoutInventingNames()
    {
        using var fixture = await Fixture.CreateAsync();
        const string scriptUri = "synthetic://scripts/menu.xq";
        var functions = new[]
        {
            new XqFunctionReference(scriptUri, "sub15470", "DrawMenuIcon", ["slot"], 10),
            new XqFunctionReference(scriptUri, "sub15470", "DrawMenuIcon", ["slot"], 10),
            new XqFunctionReference(scriptUri, "sub15472", "CloseMenu", [], 20),
        };
        var calls = new[]
        {
            new XqCallReference(
                scriptUri,
                "sub15470",
                "DrawMenuIcon",
                "sub15471",
                "sub15471",
                12,
                ["actual-slot"]),
            new XqCallReference(
                string.Concat(" ", scriptUri, " "),
                " sub15470 ",
                " DrawMenuIcon ",
                " sub15471 ",
                " sub15471 ",
                12,
                [" actual-slot "]),
            new XqCallReference(
                scriptUri,
                "sub15470",
                "DrawMenuIcon",
                "sub15472",
                "CloseMenu",
                13,
                ["result"]),
        };
        var constants = new[]
        {
            new XqConstantReference(scriptUri, "sub15470", "OldCommand", "1626", "1626", XqConstantKind.Number, 14),
            new XqConstantReference(scriptUri, "sub15470", "OldCommand", "1626", "1626", XqConstantKind.Number, 14),
            new XqConstantReference(scriptUri, "sub15470", null, "0xbcde", "\"0xbcde\"", XqConstantKind.Crc32, 15),
            new XqConstantReference(scriptUri, "sub15470", null, "not-an-id", "\"not-an-id\"", XqConstantKind.String, 16),
            new XqConstantReference(scriptUri, "sub15470", null, "deadbeef", "\"deadbeef\"", XqConstantKind.String, 17),
            new XqConstantReference(scriptUri, "sub15470", null, "0xDEADBEEF", "\"0xDEADBEEF\"", XqConstantKind.String, 18),
        };
        var snapshot = new XqXrefIndexer().Index(functions, calls, constants);

        await fixture.IndexAsync(snapshot);

        var callerDomainKey = XqXrefIndexer.CreateSubscriptionDomainKey(scriptUri, "sub15470");
        var unresolvedDomainKey = XqXrefIndexer.CreateUnresolvedSubscriptionDomainKey("sub15471");
        var resolvedDomainKey = XqXrefIndexer.CreateSubscriptionDomainKey(scriptUri, "sub15472");
        Assert.Single(snapshot.Nodes, node => node.Kind == "XqScript" && node.DomainKey == callerDomainKey);
        Assert.Equal(
            ["crc32:0x0000BCDE", "int:1626"],
            snapshot.Nodes
                .Where(node => node.Kind == "ConstantId")
                .Select(node => node.DomainKey)
                .Order(StringComparer.Ordinal));
        Assert.Equal(2, snapshot.Edges.Count(edge => edge.Relation == XrefRelations.CallsExternalSub));
        Assert.Equal(2, snapshot.Edges.Count(edge => edge.Relation == XrefRelations.ReferencesConstantId));

        var unresolvedCall = Assert.Single(
            snapshot.Edges,
            edge => edge.Relation == XrefRelations.CallsExternalSub &&
                edge.TargetId == string.Concat("xq-script:", unresolvedDomainKey));
        using var unresolvedMetadata = JsonDocument.Parse(unresolvedCall.ArgumentsJson);
        Assert.False(unresolvedMetadata.RootElement.TryGetProperty("calleeMappedName", out _));
        Assert.Equal("sub15470", unresolvedMetadata.RootElement.GetProperty("callerSubId").GetString());
        Assert.Equal("sub15471", unresolvedMetadata.RootElement.GetProperty("calleeSubId").GetString());
        Assert.Equal(
            ["actual-slot"],
            unresolvedMetadata.RootElement.GetProperty("arguments")
                .EnumerateArray()
                .Select(element => element.GetString()));
        Assert.DoesNotContain(
            "slot",
            unresolvedMetadata.RootElement.GetProperty("arguments")
                .EnumerateArray()
                .Select(element => element.GetString()));
        var unresolvedNode = Assert.Single(snapshot.Nodes, node => node.DomainKey == unresolvedDomainKey);
        using var unresolvedNodeMetadata = JsonDocument.Parse(unresolvedNode.MetadataJson);
        Assert.False(unresolvedNodeMetadata.RootElement.TryGetProperty("mappedName", out _));

        var resolvedCall = Assert.Single(
            snapshot.Edges,
            edge => edge.Relation == XrefRelations.CallsExternalSub &&
                edge.TargetId == string.Concat("xq-script:", resolvedDomainKey));
        using var resolvedMetadata = JsonDocument.Parse(resolvedCall.ArgumentsJson);
        Assert.Equal("CloseMenu", resolvedMetadata.RootElement.GetProperty("calleeMappedName").GetString());
    }

    [Fact]
    public async Task IndexScopesSharedSubIdsToTheirScriptsAndKeepsEdgesExact()
    {
        using var fixture = await Fixture.CreateAsync();
        const string scriptA = "synthetic://scripts/a.xq";
        const string scriptB = "synthetic://scripts/b.xq";
        const string layoutA = "synthetic://ui/a.xa";
        const string layoutB = "synthetic://ui/b.xa";
        var functions = new[]
        {
            new XqFunctionReference(scriptA, "sub100", "OpenA", [], 10),
            new XqFunctionReference(scriptA, "sub200", "DrawA", [], 20),
            new XqFunctionReference(scriptB, "sub100", "OpenB", [], 30),
            new XqFunctionReference(scriptB, "sub200", "DrawB", [], 40),
        };
        var calls = new[]
        {
            new XqCallReference(scriptA, "sub100", "OpenA", "sub200", "DrawB", 12, calleeScriptUri: scriptB),
            new XqCallReference(scriptB, "sub100", "OpenB", "sub200", "DrawA", 32, calleeScriptUri: scriptA),
        };
        var constants = new[]
        {
            new XqConstantReference(scriptA, "sub100", null, "100", "100", XqConstantKind.Number),
            new XqConstantReference(scriptB, "sub100", null, "100", "100", XqConstantKind.Number),
        };
        var layouts = new[]
        {
            new XqLayoutReference(scriptA, "sub100", layoutA),
            new XqLayoutReference(scriptB, "sub100", layoutB),
        };

        var snapshot = new XqXrefIndexer().Index(functions, calls, constants, layouts);
        await fixture.IndexAsync(snapshot);

        var domainKeyA = XqXrefIndexer.CreateSubscriptionDomainKey(scriptA, "sub100");
        var domainKeyB = XqXrefIndexer.CreateSubscriptionDomainKey(scriptB, "sub100");
        Assert.NotEqual(domainKeyA, domainKeyB);
        Assert.Equal(
            [scriptA, scriptB],
            snapshot.Nodes
                .Where(node => node.Kind == "XqScript" && node.SourceUri != "xref://xq/sub/sub200")
                .Where(node => node.MetadataJson.Contains("\"subId\":\"sub100\"", StringComparison.Ordinal))
                .Select(node => node.SourceUri)
                .Order(StringComparer.Ordinal));

        var nodeIdA = string.Concat("xq-script:", domainKeyA);
        var nodeIdB = string.Concat("xq-script:", domainKeyB);
        var controlsEdges = snapshot.Edges
            .Where(edge => edge.Relation == XrefRelations.ControlsUiLayout)
            .OrderBy(edge => edge.SourceId, StringComparer.Ordinal)
            .ToArray();
        Assert.Contains(controlsEdges, edge => edge.SourceId == nodeIdA && edge.TargetId == string.Concat("ui-layout:", layoutA));
        Assert.Contains(controlsEdges, edge => edge.SourceId == nodeIdB && edge.TargetId == string.Concat("ui-layout:", layoutB));

        var constantEdges = snapshot.Edges
            .Where(edge => edge.Relation == XrefRelations.ReferencesConstantId)
            .ToArray();
        Assert.Contains(constantEdges, edge => edge.SourceId == nodeIdA);
        Assert.Contains(constantEdges, edge => edge.SourceId == nodeIdB);

        var callFromA = Assert.Single(
            snapshot.Edges,
            edge => edge.Relation == XrefRelations.CallsExternalSub && edge.SourceId == nodeIdA);
        Assert.Equal(
            string.Concat("xq-script:", XqXrefIndexer.CreateSubscriptionDomainKey(scriptB, "sub200")),
            callFromA.TargetId);
        using var callMetadata = JsonDocument.Parse(callFromA.ArgumentsJson);
        Assert.Equal(scriptA, callMetadata.RootElement.GetProperty("callerScriptUri").GetString());
        Assert.Equal(scriptB, callMetadata.RootElement.GetProperty("calleeScriptUri").GetString());

        var queryResult = await fixture.Service.QueryAsync(
            new XrefQuery(domainKeyA, "XqScript"),
            [XrefRelations.CallsExternalSub],
            CancellationToken.None);
        Assert.Contains(queryResult.Edges, edge => edge.SourceId == nodeIdA && edge.TargetId == callFromA.TargetId);
        Assert.DoesNotContain(queryResult.Nodes, node => node.SourceUri == scriptB && node.MetadataJson.Contains("\"subId\":\"sub100\"", StringComparison.Ordinal));
    }

    private sealed class Fixture : IDisposable
    {
        private Fixture(XrefDatabase database, string directoryPath)
        {
            Database = database;
            Service = new XrefQueryService(database);
            DirectoryPath = directoryPath;
        }

        public XrefDatabase Database { get; }

        public XrefQueryService Service { get; }

        public string DirectoryPath { get; }

        public static Task<Fixture> CreateAsync()
        {
            var directoryPath = Path.Combine(
                Path.GetTempPath(),
                "ArcProbe.Xref.Tests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directoryPath);
            return Task.FromResult(new Fixture(
                new XrefDatabase(Path.Combine(directoryPath, "xref.db")),
                directoryPath));
        }

        public Task IndexAsync(XrefSnapshot snapshot)
        {
            var indexer = new XrefIndexer(Database, (_, _) => throw new InvalidOperationException());
            return indexer.IndexAsync(snapshot, "synthetic", CancellationToken.None);
        }

        public void Dispose()
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(DirectoryPath))
            {
                Directory.Delete(DirectoryPath, recursive: true);
            }
        }
    }
}
