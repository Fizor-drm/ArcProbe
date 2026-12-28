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

    public async Task<bool> IsRealFormatAsync(CancellationToken cancellationToken)
    {
        var archive = await LoadArchiveAsync(cancellationToken);
        return ArchiveDirectoryFactory.IsRealFormat(archive);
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
                _archive = await ArchiveDirectoryFactory.OpenAsync(_archivePath, cancellationToken);
            }

            return _archive;
        }
        finally
        {
            _loadGate.Release();
        }
    }
}
