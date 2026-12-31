using Microsoft.Win32.SafeHandles;

namespace ArcProbe.Vfs.Archives;

public sealed class FileRandomAccessSource : IArchiveByteSource, IDisposable
{
    private readonly SafeFileHandle _handle;
    private readonly long _length;
    private int _disposed;

    private FileRandomAccessSource(SafeFileHandle handle, long length)
    {
        _handle = handle;
        _length = length;
    }

    public long Length
    {
        get
        {
            ThrowIfDisposed();
            return _length;
        }
    }

    public static FileRandomAccessSource Open(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.GetFullPath(path);
        var handle = File.OpenHandle(
            fullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            FileOptions.Asynchronous | FileOptions.RandomAccess);
        try
        {
            var length = RandomAccess.GetLength(handle);
            return new FileRandomAccessSource(handle, length);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    public ValueTask<int> ReadAtAsync(
        long offset,
        Memory<byte> destination,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ValidateReadOffset(_length, offset);

        var remaining = _length - offset;
        if (remaining == 0 || destination.Length == 0)
        {
            return ValueTask.FromResult(0);
        }

        var count = checked((int)Math.Min(destination.Length, remaining));
        return RandomAccess.ReadAsync(_handle, destination[..count], offset, cancellationToken);
    }

    internal int ReadAt(long offset, Span<byte> destination)
    {
        ThrowIfDisposed();
        ValidateReadOffset(_length, offset);

        var remaining = _length - offset;
        if (remaining == 0 || destination.Length == 0)
        {
            return 0;
        }

        var count = checked((int)Math.Min(destination.Length, remaining));
        return RandomAccess.Read(_handle, destination[..count], offset);
    }

    public Stream OpenSlice(long offset, long length)
    {
        ThrowIfDisposed();
        ValidateSliceRange(_length, offset, length);
        return new BoundedRandomAccessStream(this, offset, length);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _handle.Dispose();
        }
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    internal static void ValidateReadOffset(long sourceLength, long offset)
    {
        if (offset < 0 || offset > sourceLength)
        {
            throw new ArgumentOutOfRangeException(
                nameof(offset),
                offset,
                $"Read offset must be within [0, {sourceLength}].");
        }
    }

    internal static void ValidateSliceRange(long sourceLength, long offset, long length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        if (offset > sourceLength || length > sourceLength - offset)
        {
            throw new ArgumentOutOfRangeException(
                nameof(length),
                length,
                $"Slice range [{offset}, length {length}] exceeds source length {sourceLength}.");
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }
}

internal static class ArchiveByteSourceExtensions
{
    internal static IArchiveByteSource Slice(this IArchiveByteSource source, long offset, long length)
    {
        ArgumentNullException.ThrowIfNull(source);
        return new SlicedArchiveByteSource(source, offset, length);
    }
}

internal sealed class SlicedArchiveByteSource : IArchiveByteSource
{
    private readonly IArchiveByteSource _root;
    private readonly long _baseOffset;
    private readonly long _length;
    private int _disposed;

    internal SlicedArchiveByteSource(IArchiveByteSource parent, long offset, long length)
    {
        ArgumentNullException.ThrowIfNull(parent);
        FileRandomAccessSource.ValidateSliceRange(parent.Length, offset, length);

        if (parent is SlicedArchiveByteSource existing)
        {
            _root = existing._root;
            _baseOffset = checked(existing._baseOffset + offset);
        }
        else
        {
            _root = parent;
            _baseOffset = offset;
        }

        _length = length;
    }

    internal IArchiveByteSource Root => _root;

    internal long BaseOffset => _baseOffset;

    public long Length
    {
        get
        {
            ThrowIfDisposed();
            return _length;
        }
    }

    public ValueTask<int> ReadAtAsync(
        long offset,
        Memory<byte> destination,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        FileRandomAccessSource.ValidateReadOffset(_length, offset);

        var remaining = _length - offset;
        if (remaining == 0 || destination.Length == 0)
        {
            return ValueTask.FromResult(0);
        }

        var count = checked((int)Math.Min(destination.Length, remaining));
        return _root.ReadAtAsync(checked(_baseOffset + offset), destination[..count], cancellationToken);
    }

    public Stream OpenSlice(long offset, long length)
    {
        ThrowIfDisposed();
        FileRandomAccessSource.ValidateSliceRange(_length, offset, length);
        return new BoundedRandomAccessStream(_root, checked(_baseOffset + offset), length);
    }

    public ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _disposed, 1);
        return ValueTask.CompletedTask;
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }
}
