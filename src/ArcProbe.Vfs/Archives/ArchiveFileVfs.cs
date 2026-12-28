using ArcProbe.Domain.Contracts;

namespace ArcProbe.Vfs.Archives;

public sealed class ArchiveFileVfs : IReadOnlyVfs
{
    private readonly string _archivePath;
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private IArchiveDirectory? _archive;

    public ArchiveFileVfs(string archivePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        _archivePath = archivePath;
    }

    public async Task<Stream> OpenReadAsync(
        string virtualPath,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);
        var archive = await LoadArchiveAsync(cancellationToken);
        return await archive.OpenReadAsync(virtualPath, cancellationToken);
    }

    private async Task<IArchiveDirectory> LoadArchiveAsync(CancellationToken cancellationToken)
    {
        if (_archive is not null)
        {
            return _archive;
        }

        await _loadGate.WaitAsync(cancellationToken);
        try
        {
            if (_archive is null)
            {
                var bytes = await File.ReadAllBytesAsync(_archivePath, cancellationToken);
                _archive = bytes.Length >= 4 && bytes.AsSpan(0, 4).SequenceEqual("XPCK"u8)
                    ? new XpckVfsReader(bytes)
                    : new Arc0VfsReader(bytes);
            }

            return _archive;
        }
        finally
        {
            _loadGate.Release();
        }
    }
}
