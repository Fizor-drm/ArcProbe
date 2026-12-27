using ArcProbe.Domain.Contracts;

namespace ArcProbe.Vfs.ReadOnly;

public sealed class MemoryReadOnlyVfs : IReadOnlyVfs
{
    private readonly IReadOnlyDictionary<string, byte[]> _files;

    public MemoryReadOnlyVfs(IReadOnlyDictionary<string, byte[]> files)
    {
        ArgumentNullException.ThrowIfNull(files);

        var copies = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (path, bytes) in files)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                throw new ArgumentException("Virtual paths must be non-empty.", nameof(files));
            }

            ArgumentNullException.ThrowIfNull(bytes);
            copies.Add(path, bytes.ToArray());
        }

        _files = copies;
    }

    public Task<Stream> OpenReadAsync(
        string virtualPath,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(virtualPath))
        {
            throw new ArgumentException("A virtual path is required.", nameof(virtualPath));
        }

        if (!_files.TryGetValue(virtualPath, out var bytes))
        {
            throw new FileNotFoundException(
                $"The virtual file '{virtualPath}' was not found.",
                virtualPath);
        }

        Stream stream = new MemoryStream(bytes, writable: false);
        return Task.FromResult(stream);
    }
}
