namespace ArcProbe.Vfs.Archives;

public interface IArchiveByteSource : IAsyncDisposable
{
    long Length { get; }

    ValueTask<int> ReadAtAsync(
        long offset,
        Memory<byte> destination,
        CancellationToken cancellationToken);

    Stream OpenSlice(long offset, long length);
}
