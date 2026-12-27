namespace ArcProbe.Vfs.Archives;

public sealed class XpckVfsReader : IArchiveDirectory
{
    private readonly SyntheticArchiveDirectory _directory;

    public XpckVfsReader(ReadOnlyMemory<byte> archive)
    {
        _directory = SyntheticArchiveDirectory.Parse("XPCK", archive.Span);
    }

    public IReadOnlyList<string> VirtualPaths => _directory.VirtualPaths;

    public Task<Stream> OpenReadAsync(
        string virtualPath,
        CancellationToken cancellationToken)
    {
        return _directory.OpenReadAsync(virtualPath, cancellationToken);
    }
}
