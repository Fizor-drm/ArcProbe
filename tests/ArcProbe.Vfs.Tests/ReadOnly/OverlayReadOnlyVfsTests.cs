using ArcProbe.Vfs.ReadOnly;

namespace ArcProbe.Vfs.Tests.ReadOnly;

public sealed class OverlayReadOnlyVfsTests
{
    [Fact]
    public async Task OverlayReadsPatchBytesWithoutChangingBase()
    {
        var baseVfs = new MemoryReadOnlyVfs(new Dictionary<string, byte[]> { ["code.bin"] = [0x10, 0x20] });
        var overlay = new OverlayReadOnlyVfs(baseVfs, new Dictionary<string, byte[]> { ["code.bin"] = [0x10, 0x99] });

        await using var stream = await overlay.OpenReadAsync("code.bin", CancellationToken.None);
        Assert.Equal(new byte[] { 0x10, 0x99 }, await ReadAllAsync(stream));
        await using var original = await baseVfs.OpenReadAsync("code.bin", CancellationToken.None);
        Assert.Equal(new byte[] { 0x10, 0x20 }, await ReadAllAsync(original));
    }

    [Fact]
    public async Task OverlayDelegatesUnpatchedPathsToBase()
    {
        var baseVfs = new MemoryReadOnlyVfs(new Dictionary<string, byte[]>
        {
            ["base.bin"] = [0x10, 0x20],
            ["shared.bin"] = [0x30, 0x40],
        });
        var overlay = new OverlayReadOnlyVfs(baseVfs, new Dictionary<string, byte[]>
        {
            ["shared.bin"] = [0x30, 0x99],
        });

        await using var stream = await overlay.OpenReadAsync("base.bin", CancellationToken.None);

        Assert.Equal(new byte[] { 0x10, 0x20 }, await ReadAllAsync(stream));
    }

    [Fact]
    public async Task ConstructorsCopyInputsAndStreamsAreReadOnlyAndSeekable()
    {
        var baseBytes = new byte[] { 0x10, 0x20 };
        var patchBytes = new byte[] { 0x10, 0x30 };
        var baseVfs = new MemoryReadOnlyVfs(new Dictionary<string, byte[]> { ["code.bin"] = baseBytes });
        var overlay = new OverlayReadOnlyVfs(baseVfs, new Dictionary<string, byte[]> { ["code.bin"] = patchBytes });
        baseBytes[0] = 0xFF;
        patchBytes[1] = 0xEE;

        await using var stream = await overlay.OpenReadAsync("code.bin", CancellationToken.None);
        stream.Seek(1, SeekOrigin.Begin);

        Assert.True(stream.CanRead);
        Assert.True(stream.CanSeek);
        Assert.False(stream.CanWrite);
        Assert.Equal(0x30, stream.ReadByte());
        await using var original = await baseVfs.OpenReadAsync("code.bin", CancellationToken.None);
        Assert.Equal(new byte[] { 0x10, 0x20 }, await ReadAllAsync(original));
    }

    private static async Task<byte[]> ReadAllAsync(Stream stream)
    {
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy, CancellationToken.None);
        return copy.ToArray();
    }
}
