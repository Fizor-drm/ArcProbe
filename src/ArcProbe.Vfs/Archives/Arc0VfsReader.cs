namespace ArcProbe.Vfs.Archives;

public sealed class Arc0VfsReader : IArchiveDirectory
{
    private readonly SyntheticArchiveDirectory _directory;

    public Arc0VfsReader(ReadOnlyMemory<byte> archive)
    {
        _directory = SyntheticArchiveDirectory.Parse("ARC0", archive.Span);
    }

    public IReadOnlyList<string> VirtualPaths => _directory.VirtualPaths;

    public Task<Stream> OpenReadAsync(
        string virtualPath,
        CancellationToken cancellationToken)
    {
        return _directory.OpenReadAsync(virtualPath, cancellationToken);
    }
}
