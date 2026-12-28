using ArcProbe.Domain.Contracts;
using ArcProbe.Domain.Workspace;
using ArcProbe.Xref.Storage;

namespace ArcProbe.Xref.Indexing;

public sealed class XrefIndexer : IXrefIndexer
{
    private readonly XrefDatabase _database;
    private readonly Func<WorkspaceContext, CancellationToken, Task<XrefSnapshot>> _snapshotFactory;
    private readonly TimeProvider _timeProvider;

    public XrefIndexer(
        XrefDatabase database,
        Func<WorkspaceContext, CancellationToken, Task<XrefSnapshot>> snapshotFactory,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(snapshotFactory);
        _database = database;
        _snapshotFactory = snapshotFactory;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<XrefSnapshot> BuildAsync(
        WorkspaceContext workspace,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var snapshot = await _snapshotFactory(workspace, cancellationToken);
        ArgumentNullException.ThrowIfNull(snapshot);
        if (!SnapshotsHaveSameInputHashes(workspace.InputSha256, snapshot.InputSha256))
        {
            throw new InvalidOperationException(
                "The snapshot input hashes do not match the workspace input hashes.");
        }

        return await IndexAsync(snapshot, workspace.Profile.ProfileName, cancellationToken);
    }

    public Task<XrefSnapshot> IndexAsync(
        XrefSnapshot snapshot,
        string profileName,
        CancellationToken cancellationToken) =>
        _database.ReplaceAsync(snapshot, profileName, _timeProvider.GetUtcNow(), cancellationToken);

    private static bool SnapshotsHaveSameInputHashes(
        IReadOnlyDictionary<string, string> workspaceHashes,
        IReadOnlyDictionary<string, string> snapshotHashes)
    {
        if (workspaceHashes.Count != snapshotHashes.Count)
        {
            return false;
        }

        foreach (var item in workspaceHashes)
        {
            if (!snapshotHashes.TryGetValue(item.Key, out var hash) ||
                !string.Equals(item.Value, hash, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }
}
