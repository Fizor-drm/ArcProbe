using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using ArcProbe.Domain.Contracts;
using ArcProbe.Xref.Indexing;
using Microsoft.Data.Sqlite;

namespace ArcProbe.Xref.Storage;

public sealed class XrefDatabase
{
    public const int CurrentSchemaVersion = 1;

    private const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS Nodes (
            Id TEXT NOT NULL,
            Kind TEXT NOT NULL,
            KindKey TEXT NOT NULL,
            DomainKey TEXT NOT NULL,
            SourceUri TEXT NOT NULL,
            ContentHash TEXT NOT NULL,
            MetadataJson TEXT NOT NULL,
            CONSTRAINT PK_Nodes PRIMARY KEY (KindKey, DomainKey),
            CONSTRAINT UQ_Nodes_Id UNIQUE (Id)
        );

        CREATE TABLE IF NOT EXISTS Edges (
            SourceKindKey TEXT NOT NULL,
            SourceDomainKey TEXT NOT NULL,
            TargetKindKey TEXT NOT NULL,
            TargetDomainKey TEXT NOT NULL,
            Relation TEXT NOT NULL,
            RelationKey TEXT NOT NULL,
            ArgumentsJson TEXT NOT NULL,
            CONSTRAINT PK_Edges PRIMARY KEY (
                SourceKindKey,
                SourceDomainKey,
                TargetKindKey,
                TargetDomainKey,
                RelationKey,
                ArgumentsJson
            ),
            CONSTRAINT FK_Edges_Source FOREIGN KEY (SourceKindKey, SourceDomainKey)
                REFERENCES Nodes (KindKey, DomainKey),
            CONSTRAINT FK_Edges_Target FOREIGN KEY (TargetKindKey, TargetDomainKey)
                REFERENCES Nodes (KindKey, DomainKey)
        );

        CREATE TABLE IF NOT EXISTS IndexMetadata (
            SingletonId INTEGER NOT NULL,
            SchemaVersion INTEGER NOT NULL,
            ProfileName TEXT NOT NULL,
            GeneratedAtUtc TEXT NOT NULL,
            InputSha256Json TEXT NOT NULL,
            CONSTRAINT PK_IndexMetadata PRIMARY KEY (SingletonId),
            CONSTRAINT CK_IndexMetadata_Singleton CHECK (SingletonId = 1)
        );

        CREATE INDEX IF NOT EXISTS IX_Edges_Source
            ON Edges (SourceKindKey, SourceDomainKey);
        CREATE INDEX IF NOT EXISTS IX_Edges_Target
            ON Edges (TargetKindKey, TargetDomainKey);
        """;

    private readonly SemaphoreSlim _initializationGate = new(1, 1);
    private bool _initialized;

    public XrefDatabase(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        DatabasePath = Path.GetFullPath(databasePath);
    }

    public string DatabasePath { get; }

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await _initializationGate.WaitAsync(cancellationToken);
        try
        {
            if (_initialized)
            {
                return;
            }

            await using var connection = CreateConnection();
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = SchemaSql;
            await command.ExecuteNonQueryAsync(cancellationToken);
            _initialized = true;
        }
        finally
        {
            _initializationGate.Release();
        }
    }

    public async Task<XrefSnapshot> ReplaceAsync(
        XrefSnapshot snapshot,
        string profileName,
        DateTimeOffset generatedAtUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentException.ThrowIfNullOrWhiteSpace(profileName);
        var normalized = XrefGraphNormalizer.Normalize(snapshot);
        var inputSha256Json = JsonSerializer.Serialize(normalized.InputSha256);
        await InitializeAsync(cancellationToken);

        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            await ExecuteAsync(connection, transaction, "DELETE FROM Edges;", cancellationToken);
            await ExecuteAsync(connection, transaction, "DELETE FROM Nodes;", cancellationToken);
            await ExecuteAsync(connection, transaction, "DELETE FROM IndexMetadata;", cancellationToken);

            foreach (var node in normalized.Nodes)
            {
                await InsertNodeAsync(connection, transaction, node, cancellationToken);
            }

            var nodesById = normalized.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
            foreach (var edge in normalized.Edges)
            {
                await InsertEdgeAsync(
                    connection,
                    transaction,
                    nodesById[edge.SourceId],
                    nodesById[edge.TargetId],
                    edge,
                    cancellationToken);
            }

            await using var metadata = connection.CreateCommand();
            metadata.Transaction = transaction;
            metadata.CommandText = """
                INSERT INTO IndexMetadata (
                    SingletonId,
                    SchemaVersion,
                    ProfileName,
                    GeneratedAtUtc,
                    InputSha256Json
                ) VALUES (1, $schemaVersion, $profileName, $generatedAtUtc, $inputSha256Json);
                """;
            metadata.Parameters.AddWithValue("$schemaVersion", CurrentSchemaVersion);
            metadata.Parameters.AddWithValue("$profileName", profileName.Trim());
            metadata.Parameters.AddWithValue(
                "$generatedAtUtc",
                generatedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            metadata.Parameters.AddWithValue("$inputSha256Json", inputSha256Json);
            await metadata.ExecuteNonQueryAsync(cancellationToken);

            await transaction.CommitAsync(cancellationToken);
            return normalized;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    public async Task<XrefIndexMetadata> ReadMetadataAsync(CancellationToken cancellationToken)
    {
        var state = await ReadStateAsync(cancellationToken);
        return state.Metadata ?? throw new InvalidOperationException("The xref database has no indexed snapshot.");
    }

    internal async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        var connection = CreateConnection();
        try
        {
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    internal async Task<XrefStoredGraph> ReadStateAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var metadata = await ReadMetadataAsync(connection, transaction, cancellationToken);
        var nodes = await ReadNodesAsync(connection, transaction, cancellationToken);
        var edges = await ReadEdgesAsync(connection, transaction, nodes, cancellationToken);
        return new XrefStoredGraph(nodes, edges, metadata);
    }

    private SqliteConnection CreateConnection()
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            ForeignKeys = true
        };
        return new SqliteConnection(builder.ToString());
    }

    private static async Task InsertNodeAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        XrefNode node,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO Nodes (
                Id,
                Kind,
                KindKey,
                DomainKey,
                SourceUri,
                ContentHash,
                MetadataJson
            ) VALUES ($id, $kind, $kindKey, $domainKey, $sourceUri, $contentHash, $metadataJson);
            """;
        command.Parameters.AddWithValue("$id", node.Id);
        command.Parameters.AddWithValue("$kind", node.Kind);
        command.Parameters.AddWithValue("$kindKey", XrefGraphNormalizer.NormalizeToken(node.Kind));
        command.Parameters.AddWithValue("$domainKey", XrefGraphNormalizer.NormalizeDomainKey(node.DomainKey));
        command.Parameters.AddWithValue("$sourceUri", node.SourceUri);
        command.Parameters.AddWithValue("$contentHash", node.ContentHash);
        command.Parameters.AddWithValue("$metadataJson", node.MetadataJson);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertEdgeAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        XrefNode source,
        XrefNode target,
        XrefEdge edge,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO Edges (
                SourceKindKey,
                SourceDomainKey,
                TargetKindKey,
                TargetDomainKey,
                Relation,
                RelationKey,
                ArgumentsJson
            ) VALUES (
                $sourceKindKey,
                $sourceDomainKey,
                $targetKindKey,
                $targetDomainKey,
                $relation,
                $relationKey,
                $argumentsJson
            );
            """;
        command.Parameters.AddWithValue("$sourceKindKey", XrefGraphNormalizer.NormalizeToken(source.Kind));
        command.Parameters.AddWithValue("$sourceDomainKey", source.DomainKey);
        command.Parameters.AddWithValue("$targetKindKey", XrefGraphNormalizer.NormalizeToken(target.Kind));
        command.Parameters.AddWithValue("$targetDomainKey", target.DomainKey);
        command.Parameters.AddWithValue("$relation", edge.Relation);
        command.Parameters.AddWithValue("$relationKey", XrefGraphNormalizer.NormalizeToken(edge.Relation));
        command.Parameters.AddWithValue("$argumentsJson", edge.ArgumentsJson);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task ExecuteAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<XrefIndexMetadata?> ReadMetadataAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT SchemaVersion, ProfileName, GeneratedAtUtc, InputSha256Json
            FROM IndexMetadata
            WHERE SingletonId = 1;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        using var inputHashDocument = JsonDocument.Parse(reader.GetString(3));
        var inputHashes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in inputHashDocument.RootElement.EnumerateObject())
        {
            inputHashes.Add(property.Name, property.Value.GetString() ?? string.Empty);
        }

        return new XrefIndexMetadata(
            reader.GetInt32(0),
            reader.GetString(1),
            DateTimeOffset.Parse(
                reader.GetString(2),
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind),
            inputHashes);
    }

    private static async Task<IReadOnlyList<XrefStoredNode>> ReadNodesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        var nodes = new List<XrefStoredNode>();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT Id, Kind, KindKey, DomainKey, SourceUri, ContentHash, MetadataJson
            FROM Nodes
            ORDER BY SourceUri, Kind, DomainKey, Id;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var node = new XrefNode(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetString(6));
            nodes.Add(new XrefStoredNode(node, reader.GetString(2)));
        }

        return nodes;
    }

    private static async Task<IReadOnlyList<XrefStoredEdge>> ReadEdgesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyList<XrefStoredNode> nodes,
        CancellationToken cancellationToken)
    {
        var nodesById = nodes.ToDictionary(
            node => XrefGraphNormalizer.IdentityKey(node.KindKey, node.Node.DomainKey),
            StringComparer.Ordinal);
        var edges = new List<XrefStoredEdge>();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT
                SourceKindKey,
                SourceDomainKey,
                TargetKindKey,
                TargetDomainKey,
                Relation,
                RelationKey,
                ArgumentsJson
            FROM Edges;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var sourceIdentity = XrefGraphNormalizer.IdentityKey(reader.GetString(0), reader.GetString(1));
            var targetIdentity = XrefGraphNormalizer.IdentityKey(reader.GetString(2), reader.GetString(3));
            var source = nodesById[sourceIdentity];
            var target = nodesById[targetIdentity];
            edges.Add(new XrefStoredEdge(
                source,
                target,
                reader.GetString(5),
                new XrefEdge(
                    source.Node.Id,
                    target.Node.Id,
                    reader.GetString(4),
                    reader.GetString(6))));
        }

        return edges;
    }
}

public sealed record XrefIndexMetadata
{
    public XrefIndexMetadata(
        int schemaVersion,
        string profileName,
        DateTimeOffset generatedAtUtc,
        IReadOnlyDictionary<string, string> inputSha256)
    {
        ArgumentNullException.ThrowIfNull(profileName);
        ArgumentNullException.ThrowIfNull(inputSha256);
        SchemaVersion = schemaVersion;
        ProfileName = profileName;
        GeneratedAtUtc = generatedAtUtc;
        InputSha256 = new ReadOnlyDictionary<string, string>(
            new Dictionary<string, string>(inputSha256, StringComparer.Ordinal));
    }

    public int SchemaVersion { get; }

    public string ProfileName { get; }

    public DateTimeOffset GeneratedAtUtc { get; }

    public IReadOnlyDictionary<string, string> InputSha256 { get; }
}

internal sealed record XrefStoredNode(XrefNode Node, string KindKey)
{
    public string IdentityKey => XrefGraphNormalizer.IdentityKey(KindKey, Node.DomainKey);
}

internal sealed record XrefStoredEdge(
    XrefStoredNode Source,
    XrefStoredNode Target,
    string RelationKey,
    XrefEdge Edge);

internal sealed record XrefStoredGraph(
    IReadOnlyList<XrefStoredNode> Nodes,
    IReadOnlyList<XrefStoredEdge> Edges,
    XrefIndexMetadata? Metadata)
{
    public IReadOnlyDictionary<string, string> InputSha256 =>
        Metadata?.InputSha256 ?? new Dictionary<string, string>();
}
