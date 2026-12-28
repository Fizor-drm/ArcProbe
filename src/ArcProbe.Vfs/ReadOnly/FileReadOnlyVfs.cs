using ArcProbe.Domain.Contracts;

namespace ArcProbe.Vfs.ReadOnly;

public sealed class FileReadOnlyVfs : IReadOnlyVfs
{
    private readonly string _filePath;
    private readonly string _virtualPath;

    public FileReadOnlyVfs(string filePath, string virtualPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);

        _filePath = Path.GetFullPath(filePath);
        _virtualPath = virtualPath;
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

        if (!string.Equals(virtualPath, _virtualPath, StringComparison.Ordinal))
        {
            return Task.FromException<Stream>(new FileNotFoundException(
                $"The virtual file '{virtualPath}' was not found.",
                virtualPath));
        }

        Stream stream = new FileStream(
            _filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 8192,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Task.FromResult(stream);
    }
}
