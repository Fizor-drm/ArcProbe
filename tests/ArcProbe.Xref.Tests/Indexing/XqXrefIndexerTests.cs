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

        var uiControlsEdge = Assert.Single(
            result.Edges,
            edge => edge.Relation == XrefRelations.ControlsUiLayout &&
                edge.SourceId == string.Concat("ui-layout:", layoutUri));
        Assert.Equal("face-icon-cell:face_icon.xi", uiControlsEdge.TargetId);
        var scriptControlsEdge = Assert.Single(
            result.Edges,
            edge => edge.Relation == XrefRelations.ControlsUiLayout &&
                edge.SourceId == "xq-script:sub15470");
        Assert.Equal(string.Concat("ui-layout:", layoutUri), scriptControlsEdge.TargetId);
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

        Assert.Single(snapshot.Nodes, node => node.Kind == "XqScript" && node.DomainKey == "sub15470");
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
                edge.TargetId == "xq-script:sub15471");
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
        var unresolvedNode = Assert.Single(snapshot.Nodes, node => node.DomainKey == "sub15471");
        using var unresolvedNodeMetadata = JsonDocument.Parse(unresolvedNode.MetadataJson);
        Assert.False(unresolvedNodeMetadata.RootElement.TryGetProperty("mappedName", out _));

        var resolvedCall = Assert.Single(
            snapshot.Edges,
            edge => edge.Relation == XrefRelations.CallsExternalSub &&
                edge.TargetId == "xq-script:sub15472");
        using var resolvedMetadata = JsonDocument.Parse(resolvedCall.ArgumentsJson);
        Assert.Equal("CloseMenu", resolvedMetadata.RootElement.GetProperty("calleeMappedName").GetString());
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
