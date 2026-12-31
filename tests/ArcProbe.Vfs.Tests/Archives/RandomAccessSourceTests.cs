using ArcProbe.Vfs.Archives;

namespace ArcProbe.Vfs.Tests.Archives;

public sealed class RandomAccessSourceTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(),
        "arcprobe-ra-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task FileRandomAccessSource_ReadsArbitraryOffsetsAndClampsAtEof()
    {
        var data = CiaFixtureBuilder.CreatePayload(256, 0x11);
        var path = CiaFixtureBuilder.WriteTempFile(_tempDir, "source.bin", data);

        await using var source = FileRandomAccessSource.Open(path);
        Assert.Equal(256, source.Length);

        var buffer = new byte[32];
        var read = await source.ReadAtAsync(100, buffer, CancellationToken.None);
        Assert.Equal(32, read);
        Assert.Equal(data.AsSpan(100, 32).ToArray(), buffer);

        var tail = new byte[64];
        var tailRead = await source.ReadAtAsync(240, tail, CancellationToken.None);
        Assert.Equal(16, tailRead);
        Assert.Equal(data.AsSpan(240, 16).ToArray(), tail.AsSpan(0, 16).ToArray());

        var eofRead = await source.ReadAtAsync(256, buffer, CancellationToken.None);
        Assert.Equal(0, eofRead);
    }

    [Fact]
    public async Task FileRandomAccessSource_RejectsOutOfRangeOffsetsAndAllowsSharedReadWrite()
    {
        var data = CiaFixtureBuilder.CreatePayload(64, 0x22);
        var path = CiaFixtureBuilder.WriteTempFile(_tempDir, "shared.bin", data);

        await using var source = FileRandomAccessSource.Open(path);
        using (var coReader = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            Assert.Equal(64, coReader.Length);
            var buf = new byte[8];
            var read = await source.ReadAtAsync(0, buf, CancellationToken.None);
            Assert.Equal(8, read);
        }

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await source.ReadAtAsync(-1, new byte[4], CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await source.ReadAtAsync(65, new byte[4], CancellationToken.None));
    }

    [Fact]
    public async Task BoundedRandomAccessStream_KeepsIndependentPositionsUnderConcurrentReads()
    {
        var data = CiaFixtureBuilder.CreatePayload(4096, 0x33);
        var path = CiaFixtureBuilder.WriteTempFile(_tempDir, "concurrent.bin", data);

        await using var source = FileRandomAccessSource.Open(path);
        var tasks = Enumerable.Range(0, 8).Select(async worker =>
        {
            var start = worker * 256;
            var length = 512;
            await using var stream = source.OpenSlice(start, length);

            var chunk = new byte[16];
            for (var round = 0; round < 32; round++)
            {
                var localOffset = ((round * 97) + (worker * 13)) % (length - chunk.Length);
                Assert.Equal(localOffset, stream.Seek(localOffset, SeekOrigin.Begin));
                var read = await stream.ReadAsync(chunk, CancellationToken.None);
                Assert.Equal(chunk.Length, read);
                Assert.Equal(localOffset + chunk.Length, stream.Position);
                Assert.Equal(data.AsSpan(start + localOffset, chunk.Length).ToArray(), chunk);
            }
        });

        await Task.WhenAll(tasks);
    }

    [Fact]
    public async Task BoundedRandomAccessStream_RejectsInvalidBoundsWritesAndOutOfRangeSeeks()
    {
        var data = CiaFixtureBuilder.CreatePayload(128, 0x44);
        var path = CiaFixtureBuilder.WriteTempFile(_tempDir, "bounds.bin", data);

        await using var source = FileRandomAccessSource.Open(path);
        Assert.Throws<ArgumentOutOfRangeException>(() => source.OpenSlice(-1, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => source.OpenSlice(10, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => source.OpenSlice(120, 9));

        await using var stream = source.OpenSlice(16, 32);
        Assert.True(stream.CanRead);
        Assert.True(stream.CanSeek);
        Assert.False(stream.CanWrite);
        Assert.Equal(32, stream.Length);
        Assert.Equal(0, stream.Position);

        Assert.Throws<IOException>(() => stream.Seek(-1, SeekOrigin.Begin));
        Assert.Throws<IOException>(() => stream.Seek(33, SeekOrigin.Begin));
        Assert.Throws<IOException>(() => stream.Seek(1, SeekOrigin.End));
        Assert.Throws<NotSupportedException>(() => stream.SetLength(10));
        Assert.Throws<NotSupportedException>(() => stream.Write(new byte[1], 0, 1));
        Assert.Throws<NotSupportedException>(() => stream.Write(new byte[1].AsSpan()));
        await Assert.ThrowsAsync<NotSupportedException>(async () =>
            await stream.WriteAsync(new byte[1], 0, 1, CancellationToken.None));
        await Assert.ThrowsAsync<NotSupportedException>(async () =>
            await stream.WriteAsync(new byte[1].AsMemory(), CancellationToken.None));
    }

    [Fact]
    public async Task NestedSlices_ComposeOffsetsInConstantDepthWithoutDisposingParent()
    {
        var data = CiaFixtureBuilder.CreatePayload(512, 0x55);
        var path = CiaFixtureBuilder.WriteTempFile(_tempDir, "nested.bin", data);

        await using var root = FileRandomAccessSource.Open(path);
        await using var level1 = root.Slice(64, 256);
        await using var level2 = level1.Slice(32, 128);
        await using var level3 = level2.Slice(16, 48);

        Assert.Equal(48, level3.Length);

        var actual = new byte[48];
        await using (var sliceStream = level3.OpenSlice(0, 48))
        {
            var read = await sliceStream.ReadAsync(actual, CancellationToken.None);
            Assert.Equal(48, read);
            Assert.Equal(0, await sliceStream.ReadAsync(new byte[4], CancellationToken.None));
        }

        Assert.Equal(data.AsSpan(64 + 32 + 16, 48).ToArray(), actual);

        await level3.DisposeAsync();
        await level2.DisposeAsync();
        await level1.DisposeAsync();

        var rootCheck = new byte[16];
        var rootRead = await root.ReadAtAsync(0, rootCheck, CancellationToken.None);
        Assert.Equal(16, rootRead);
        Assert.Equal(data.AsSpan(0, 16).ToArray(), rootCheck);

        await using var outerSlice = root.OpenSlice(10, 40);
        var bounded = Assert.IsType<BoundedRandomAccessStream>(outerSlice);
        await using var innerStream = bounded.OpenSlice(5, 10);
        var innerBytes = new byte[10];
        Assert.Equal(10, innerStream.Read(innerBytes));
        Assert.Equal(data.AsSpan(15, 10).ToArray(), innerBytes);
        Assert.Throws<ArgumentOutOfRangeException>(() => bounded.OpenSlice(35, 6));
    }

    [Fact]
    public async Task ReadAtAsyncAndStreamReadAsync_RespectCancellationAndDispose()
    {
        var data = CiaFixtureBuilder.CreatePayload(64, 0x66);
        var path = CiaFixtureBuilder.WriteTempFile(_tempDir, "cancel.bin", data);

        await using var source = FileRandomAccessSource.Open(path);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await source.ReadAtAsync(0, new byte[8], cts.Token));

        await using var stream = source.OpenSlice(0, 32);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await stream.ReadAsync(new byte[8], cts.Token));

        Assert.Equal(data[0], stream.ReadByte());
        Assert.Equal(1, stream.Position);
        Assert.Equal(32, stream.Seek(0, SeekOrigin.End));
        Assert.Equal(-1, stream.ReadByte());

        stream.Flush();
        await stream.FlushAsync(CancellationToken.None);

        await stream.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => _ = stream.Position);
        Assert.Throws<ObjectDisposedException>(() => stream.Read(new byte[1], 0, 1));

        await source.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            await source.ReadAtAsync(0, new byte[1], CancellationToken.None));

        // Handle is released after DisposeAsync.
        File.Delete(path);
        Assert.False(File.Exists(path));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
}
