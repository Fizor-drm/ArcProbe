using System.Globalization;

namespace ArcProbe.Vfs.Archives;

public sealed class CiaVfsReader : IArchiveDirectory, IAsyncDisposable, IDisposable
{
    private readonly IArchiveByteSource _source;
    private readonly bool _ownsSource;
    private readonly CiaContentCatalog _catalog;
    private readonly IReadOnlyDictionary<string, CiaContentRecord> _entries;
    private readonly IReadOnlyList<string> _virtualPaths;
    private int _disposed;

    private CiaVfsReader(
        IArchiveByteSource source,
        bool ownsSource,
        CiaContentCatalog catalog,
        IReadOnlyDictionary<string, CiaContentRecord> entries,
        IReadOnlyList<string> virtualPaths)
    {
        _source = source;
        _ownsSource = ownsSource;
        _catalog = catalog;
        _entries = entries;
        _virtualPaths = virtualPaths;
    }

    public IReadOnlyList<string> VirtualPaths => _virtualPaths;

    internal CiaContentCatalog Catalog => _catalog;

    internal IArchiveByteSource Source => _source;

    internal static bool CanOpen(ReadOnlySpan<byte> header, long fileLength)
    {
        return CiaContentCatalog.CanOpen(header, fileLength);
    }

    public static async Task<CiaVfsReader> OpenAsync(
        string ciaPath,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ciaPath);
        cancellationToken.ThrowIfCancellationRequested();

        var fullPath = Path.GetFullPath(ciaPath);
        var source = FileRandomAccessSource.Open(fullPath);
        try
        {
            return await OpenCoreAsync(source, ownsSource: true, fullPath, cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            await source.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal static Task<CiaVfsReader> OpenAsync(
        IArchiveByteSource source,
        string location,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(location);
        return OpenCoreAsync(source, ownsSource: false, location, cancellationToken);
    }

    public Task<Stream> OpenReadAsync(
        string virtualPath,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        if (string.IsNullOrWhiteSpace(virtualPath))
        {
            throw new ArgumentException("A virtual path is required.", nameof(virtualPath));
        }

        if (!_entries.TryGetValue(virtualPath, out var record))
        {
            throw new FileNotFoundException(
                $"The CIA virtual path '{virtualPath}' was not found.",
                virtualPath);
        }

        return Task.FromResult(_source.OpenSlice(record.Offset, record.Length));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0 && _ownsSource && _source is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0 && _ownsSource)
        {
            await _source.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task<CiaVfsReader> OpenCoreAsync(
        IArchiveByteSource source,
        bool ownsSource,
        string location,
        CancellationToken cancellationToken)
    {
        var catalog = await CiaContentCatalog.ReadAsync(source, location, cancellationToken)
            .ConfigureAwait(false);

        var entries = new Dictionary<string, CiaContentRecord>(catalog.Records.Length, StringComparer.Ordinal);
        var virtualPaths = new List<string>(catalog.Records.Length);
        foreach (var record in catalog.Records)
        {
            var contentIdHex = record.ContentId.ToString("x8", CultureInfo.InvariantCulture);
            var virtualPath = $"content/{contentIdHex}.ncch";
            entries.Add(virtualPath, record);
            virtualPaths.Add(virtualPath);
        }

        virtualPaths.Sort(StringComparer.Ordinal);
        return new CiaVfsReader(source, ownsSource, catalog, entries, virtualPaths.AsReadOnly());
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }
}
