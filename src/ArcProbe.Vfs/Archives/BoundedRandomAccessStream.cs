using System.Buffers;

namespace ArcProbe.Vfs.Archives;

public sealed class BoundedRandomAccessStream : Stream
{
    private readonly IArchiveByteSource _source;
    private readonly long _baseOffset;
    private readonly long _length;
    private long _position;
    private bool _disposed;

    public BoundedRandomAccessStream(IArchiveByteSource source, long offset, long length)
    {
        ArgumentNullException.ThrowIfNull(source);
        FileRandomAccessSource.ValidateSliceRange(source.Length, offset, length);

        if (source is SlicedArchiveByteSource sliced)
        {
            _source = sliced.Root;
            _baseOffset = checked(sliced.BaseOffset + offset);
        }
        else
        {
            _source = source;
            _baseOffset = offset;
        }

        _length = length;
    }

    public override bool CanRead => !_disposed;

    public override bool CanSeek => !_disposed;

    public override bool CanWrite => false;

    public override bool CanTimeout => false;

    public override long Length
    {
        get
        {
            ThrowIfDisposed();
            return _length;
        }
    }

    public override long Position
    {
        get
        {
            ThrowIfDisposed();
            return _position;
        }
        set => Seek(value, SeekOrigin.Begin);
    }

    public Stream OpenSlice(long offset, long length)
    {
        ThrowIfDisposed();
        FileRandomAccessSource.ValidateSliceRange(_length, offset, length);
        return new BoundedRandomAccessStream(_source, checked(_baseOffset + offset), length);
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        return Read(buffer.AsSpan(offset, count));
    }

    public override int Read(Span<byte> buffer)
    {
        ThrowIfDisposed();
        var remaining = _length - _position;
        if (remaining <= 0 || buffer.Length == 0)
        {
            return 0;
        }

        var count = checked((int)Math.Min(buffer.Length, remaining));
        var absoluteOffset = checked(_baseOffset + _position);
        int read;
        if (_source is FileRandomAccessSource fileSource)
        {
            read = fileSource.ReadAt(absoluteOffset, buffer[..count]);
        }
        else
        {
            var rented = ArrayPool<byte>.Shared.Rent(count);
            try
            {
                read = _source
                    .ReadAtAsync(absoluteOffset, rented.AsMemory(0, count), CancellationToken.None)
                    .AsTask()
                    .GetAwaiter()
                    .GetResult();
                rented.AsSpan(0, read).CopyTo(buffer);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        _position = checked(_position + read);
        return read;
    }

    public override Task<int> ReadAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken)
    {
        ValidateBufferArguments(buffer, offset, count);
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        var remaining = _length - _position;
        if (remaining <= 0 || buffer.Length == 0)
        {
            return 0;
        }

        var count = checked((int)Math.Min(buffer.Length, remaining));
        var absoluteOffset = checked(_baseOffset + _position);
        var read = await _source
            .ReadAtAsync(absoluteOffset, buffer[..count], cancellationToken)
            .ConfigureAwait(false);
        _position = checked(_position + read);
        return read;
    }

    public override int ReadByte()
    {
        Span<byte> value = stackalloc byte[1];
        return Read(value) == 0 ? -1 : value[0];
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        ThrowIfDisposed();
        var target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => checked(_position + offset),
            SeekOrigin.End => checked(_length + offset),
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
        };

        if (target < 0 || target > _length)
        {
            throw new IOException("The seek target is outside the bounded random-access stream slice.");
        }

        _position = target;
        return _position;
    }

    public override void Flush()
    {
        ThrowIfDisposed();
    }

    public override Task FlushAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override void Write(ReadOnlySpan<byte> buffer) => throw new NotSupportedException();

    public override Task WriteAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken) => throw new NotSupportedException();

    public override ValueTask WriteAsync(
        ReadOnlyMemory<byte> buffer,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        _disposed = true;
        base.Dispose(disposing);
    }

    public override ValueTask DisposeAsync()
    {
        _disposed = true;
        GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }
}
