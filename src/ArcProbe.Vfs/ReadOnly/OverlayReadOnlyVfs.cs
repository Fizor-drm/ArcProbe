using ArcProbe.Domain.Contracts;

namespace ArcProbe.Vfs.ReadOnly;

public sealed class OverlayReadOnlyVfs : IReadOnlyVfs
{
    private readonly IReadOnlyVfs _baseVfs;
    private readonly MemoryReadOnlyVfs _patchVfs;

    public OverlayReadOnlyVfs(
        IReadOnlyVfs baseVfs,
        IReadOnlyDictionary<string, byte[]> patches)
    {
        ArgumentNullException.ThrowIfNull(baseVfs);
        ArgumentNullException.ThrowIfNull(patches);

        _baseVfs = baseVfs;
        _patchVfs = new MemoryReadOnlyVfs(patches);
    }

    public async Task<Stream> OpenReadAsync(
        string virtualPath,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(virtualPath))
        {
            throw new ArgumentException("A virtual path is required.", nameof(virtualPath));
        }

        try
        {
            return await _patchVfs.OpenReadAsync(virtualPath, cancellationToken).ConfigureAwait(false);
        }
        catch (FileNotFoundException)
        {
            return await _baseVfs.OpenReadAsync(virtualPath, cancellationToken).ConfigureAwait(false);
        }
    }
}
