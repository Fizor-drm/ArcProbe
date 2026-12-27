using System.Text.Json;
using ArcProbe.Domain.Contracts;
using ArcProbe.Domain.Identifiers;
using ArcProbe.Domain.Ui;
using ArcProbe.Xref.Indexing;
using ArcProbe.Xref.Model;
using ArcProbe.Xref.Queries;
using ArcProbe.Xref.Storage;

namespace ArcProbe.Xref.Tests.Indexing;

public sealed class UiXrefIndexerTests
{
    [Fact]
    public async Task IndexPreservesCellCoordinatesAndUnknownCrc32Key()
    {
        using var fixture = await Fixture.CreateAsync();
        var reference = Reference(
            "synthetic://ui/menu.xa",
            0x0000BCDE,
            "0x0000bcde",
            20,
            20);
        var snapshot = new UiXrefIndexer().Index([reference]);

        await fixture.IndexAsync(snapshot);
        var result = await fixture.Service.QueryAsync(
            new XrefQuery("0x0000BCDE", "FaceIconCell"),
            [XrefRelations.ReferencesTexture],
            CancellationToken.None);

        var cell = Assert.Single(result.Nodes, node => node.Kind == "FaceIconCell");
        Assert.Equal("0x0000BCDE", cell.DomainKey);
        var edge = Assert.Single(result.Edges);
        Assert.Equal(XrefRelations.ReferencesTexture, edge.Relation);
        using var metadata = JsonDocument.Parse(edge.ArgumentsJson);
        Assert.Equal(20, metadata.RootElement.GetProperty("cellX").GetInt32());
        Assert.Equal(20, metadata.RootElement.GetProperty("cellY").GetInt32());
        Assert.Equal("0x0000BCDE", metadata.RootElement.GetProperty("textureCrc32").GetString());
    }

    [Fact]
    public async Task IndexReturnsLayoutsForKnownTextureInStableOrder()
    {
        using var fixture = await Fixture.CreateAsync();
        var references = new[]
        {
            Reference("synthetic://ui/z-layout.xa", 0x1234ABCD, "face_icon.xi", 3, 4),
            Reference(
                "synthetic://ui/a-layout.xa",
                0x1234ABCD,
                "face_icon.xi",
                1,
                2,
                slotIndex: 3,
                uv: new UvRectangle(0.1f, 0.2f, 0.8f, 0.9f)),
        };
        var snapshot = new UiXrefIndexer().Index(references);

        await fixture.IndexAsync(snapshot);
        var result = await fixture.Service.QueryAsync(
            new XrefQuery("face_icon.xi", "FaceIconCell"),
            [XrefRelations.ReferencesTexture, XrefRelations.ControlsUiLayout],
            CancellationToken.None);

        Assert.Equal(
            ["synthetic://ui/a-layout.xa", "synthetic://ui/z-layout.xa"],
            result.Nodes.Where(node => node.Kind == "UiLayout").Select(node => node.SourceUri));
        Assert.Equal(2, result.Edges.Count(edge => edge.Relation == XrefRelations.ReferencesTexture));
        Assert.Equal(2, result.Edges.Count(edge => edge.Relation == XrefRelations.ControlsUiLayout));
        var controlsEdge = Assert.Single(
            result.Edges,
            edge => edge.Relation == XrefRelations.ControlsUiLayout &&
                edge.SourceId == "ui-layout:synthetic://ui/a-layout.xa");
        Assert.Equal("face-icon-cell:face_icon.xi", controlsEdge.TargetId);
        using var controlsMetadata = JsonDocument.Parse(controlsEdge.ArgumentsJson);
        Assert.Equal(3, controlsMetadata.RootElement.GetProperty("slotIndex").GetInt32());
        Assert.Equal(0.1f, controlsMetadata.RootElement.GetProperty("uvMinU").GetSingle());
        Assert.Equal(0.2f, controlsMetadata.RootElement.GetProperty("uvMinV").GetSingle());
        Assert.Equal(0.8f, controlsMetadata.RootElement.GetProperty("uvMaxU").GetSingle());
        Assert.Equal(0.9f, controlsMetadata.RootElement.GetProperty("uvMaxV").GetSingle());
    }

    private static UiLayoutReference Reference(
        string layoutUri,
        uint crc32,
        string textureName,
        int cellX,
        int cellY,
        int slotIndex = 0,
        UvRectangle? uv = null)
    {
        return new UiLayoutReference(
            layoutUri,
            Crc32Id.FromUInt32(crc32),
            textureName,
            uv ?? new UvRectangle(0, 0, 1, 1),
            new CellCoordinate(cellX, cellY),
            slotIndex);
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
