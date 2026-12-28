using ArcProbe.Domain.Contracts;
using ArcProbe.Domain.Workspace;
using ArcProbe.Xref.Indexing;
using ArcProbe.Xref.Storage;
using Microsoft.Data.Sqlite;

namespace ArcProbe.Xref.Tests.Storage;

public sealed class XrefDatabaseTests
{
    [Fact]
    public async Task IndexAsyncStoresSchemaMetadataAndUniqueGraphIdentities()
    {
        using var fixture = new DatabaseFixture();
        var snapshot = new XrefSnapshot(
            [
                Node("command:1626", "BattleCommand", "1626", "synthetic://commands/1626.cfg"),
                Node("effect:300", "EffectArchive", "300", "synthetic://effects/300.arc"),
                Node("command:1626", "BattleCommand", " 1626 ", "synthetic://commands/1626.cfg")
            ],
            [
                new XrefEdge(
                    "command:1626",
                    "effect:300",
                    "Effect",
                    "{\"slot\":0,\"kind\":\"spark\"}"),
                new XrefEdge(
                    "command:1626",
                    "effect:300",
                    "effect",
                    "{\"kind\":\"spark\",\"slot\":0}")
            ],
            new Dictionary<string, string>
            {
                ["synthetic://profile's.json"] = "hash-'quoted'"
            });

        var indexer = fixture.CreateIndexer();
        var indexed = await indexer.IndexAsync(snapshot, "synthetic's profile", CancellationToken.None);

        Assert.Equal(2, indexed.Nodes.Count);
        Assert.Single(indexed.Edges);
        Assert.Equal("{\"kind\":\"spark\",\"slot\":0}", indexed.Edges[0].ArgumentsJson);

        var metadata = await fixture.Database.ReadMetadataAsync(CancellationToken.None);
        Assert.Equal(XrefDatabase.CurrentSchemaVersion, metadata.SchemaVersion);
        Assert.Equal("synthetic's profile", metadata.ProfileName);
        Assert.Equal("hash-'quoted'", metadata.InputSha256["synthetic://profile's.json"]);

        await using var connection = fixture.OpenConnection();
        Assert.Equal(2L, await CountAsync(connection, "Nodes"));
        Assert.Equal(1L, await CountAsync(connection, "Edges"));
        Assert.Equal(1L, await CountAsync(connection, "IndexMetadata"));

        var exception = await Assert.ThrowsAsync<SqliteException>(() =>
            ExecuteAsync(
                connection,
                "INSERT INTO Nodes (Id, Kind, KindKey, DomainKey, SourceUri, ContentHash, MetadataJson) " +
                "VALUES ('duplicate', 'BattleCommand', 'battlecommand', '1626', 'synthetic://duplicate', 'hash', '{}');"));
        Assert.Contains("UNIQUE", exception.Message, StringComparison.OrdinalIgnoreCase);

        var edgeException = await Assert.ThrowsAsync<SqliteException>(() =>
            ExecuteAsync(
                connection,
                "INSERT INTO Edges SELECT * FROM Edges LIMIT 1;"));
        Assert.Contains("UNIQUE", edgeException.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task IndexAsyncRollsBackGraphAndMetadataWhenAWriteFails()
    {
        using var fixture = new DatabaseFixture();
        var indexer = fixture.CreateIndexer();
        var original = new XrefSnapshot(
            [Node("command:1626", "BattleCommand", "1626", "synthetic://commands/1626.cfg")],
            [],
            new Dictionary<string, string> { ["synthetic://old.cfg"] = "old-hash" });
        await indexer.IndexAsync(original, "old-profile", CancellationToken.None);

        await using (var connection = fixture.OpenConnection())
        {
            await ExecuteAsync(
                connection,
                "CREATE TRIGGER RejectNewCommand BEFORE INSERT ON Nodes " +
                "WHEN NEW.DomainKey = '1761' " +
                "BEGIN SELECT RAISE(ABORT, 'synthetic write failure'); END;");
        }

        var replacement = new XrefSnapshot(
            [Node("command:1761", "BattleCommand", "1761", "synthetic://commands/1761.cfg")],
            [],
            new Dictionary<string, string> { ["synthetic://new.cfg"] = "new-hash" });

        var exception = await Assert.ThrowsAsync<SqliteException>(() =>
            indexer.IndexAsync(replacement, "new-profile", CancellationToken.None));

        Assert.Contains("synthetic write failure", exception.Message, StringComparison.Ordinal);
        var metadata = await fixture.Database.ReadMetadataAsync(CancellationToken.None);
        Assert.Equal("old-profile", metadata.ProfileName);
        Assert.Equal("old-hash", metadata.InputSha256["synthetic://old.cfg"]);

        await using var connectionAfterFailure = fixture.OpenConnection();
        Assert.Equal(1L, await CountAsync(connectionAfterFailure, "Nodes"));
        Assert.Equal(
            "command:1626",
            await ScalarAsync(connectionAfterFailure, "SELECT Id FROM Nodes;"));
    }

    [Fact]
    public async Task BuildAsyncReadsTheSyntheticAssetWithoutChangingIt()
    {
        using var fixture = new DatabaseFixture();
        var assetPath = Path.Combine(fixture.DirectoryPath, "synthetic-command.bin");
        byte[] originalBytes = [0x16, 0x26, 0x00, 0xFF];
        await File.WriteAllBytesAsync(assetPath, originalBytes);
        var workspace = SyntheticWorkspace.Create(assetPath, "synthetic-hash");
        var indexer = new XrefIndexer(
            fixture.Database,
            async (context, cancellationToken) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                _ = await File.ReadAllBytesAsync(assetPath, cancellationToken);
                var hash = context.InputSha256.Single().Value;
                return new XrefSnapshot(
                    [Node("command:1626", "BattleCommand", "1626", "synthetic://commands/1626.cfg")],
                    [],
                    new Dictionary<string, string> { [assetPath] = hash });
            });

        await indexer.BuildAsync(workspace, CancellationToken.None);

        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(assetPath));
        Assert.Equal(originalBytes.Length, new FileInfo(assetPath).Length);
    }

    private static XrefNode Node(string id, string kind, string domainKey, string sourceUri) =>
        new(id, kind, domainKey, sourceUri, "content-hash", "{}");

    private static async Task ExecuteAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> CountAsync(SqliteConnection connection, string table)
    {
        var result = await ScalarAsync(connection, $"SELECT COUNT(*) FROM {table};");
        return long.Parse(result, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<string> ScalarAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(
            await command.ExecuteScalarAsync(),
            System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
    }

    private sealed class DatabaseFixture : IDisposable
    {
        public DatabaseFixture()
        {
            DirectoryPath = Path.Combine(
                Path.GetTempPath(),
                "ArcProbe.Xref.Tests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(DirectoryPath);
            Database = new XrefDatabase(Path.Combine(DirectoryPath, "xref.db"));
        }

        public string DirectoryPath { get; }

        public XrefDatabase Database { get; }

        public XrefIndexer CreateIndexer() => new(
            Database,
            (_, _) => throw new InvalidOperationException("The direct index API should be used."));

        public SqliteConnection OpenConnection()
        {
            var connection = new SqliteConnection($"Data Source={Database.DatabasePath};Foreign Keys=True");
            connection.Open();
            return connection;
        }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(DirectoryPath))
            {
                Directory.Delete(DirectoryPath, recursive: true);
            }
        }
    }

    private static class SyntheticWorkspace
    {
        public static WorkspaceContext Create(string assetPath, string hash) => new(
            new WorkspaceProfile(
                "synthetic-profile",
                ["synthetic-title"],
                new WorkspacePaths(
                    VanillaFaPath: assetPath,
                    VanillaCodeBinPath: assetPath,
                    VanillaExheaderPath: assetPath,
                    ModFaPath: null,
                    ModCodeIpsPath: null,
                    CacheDir: Path.GetDirectoryName(assetPath) ?? string.Empty,
                    SchemaDir: Path.GetDirectoryName(assetPath) ?? string.Empty),
                new ExternalToolPaths(null, null, null, null),
                new GdbStubSettings("127.0.0.1", 0, 1)),
            new Dictionary<string, string> { [assetPath] = hash });
    }
}
