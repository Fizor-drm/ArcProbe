using ArcProbe.Tests.Synthetic.Archives;
using ArcProbe.Vfs.Archives;

namespace ArcProbe.Vfs.Tests.Archives;

public sealed class ArchiveFileVfsTests
{
    [Fact]
    public async Task OpenReadAsyncLoadsTheArchiveReadOnlyOnFirstAccess()
    {
        var directory = Directory.CreateTempSubdirectory("arcprobe-archive-vfs-");
        try
        {
            var archivePath = Path.Combine(directory.FullName, "synthetic.arc0");
            var bytes = new SyntheticArc0Builder()
                .AddFile("nested/cfg.bin", [0x10, 0x20, 0x30])
                .Build();
            await File.WriteAllBytesAsync(archivePath, bytes);
            var vfs = new ArchiveFileVfs(archivePath);

            await using var stream = await vfs.OpenReadAsync("nested/cfg.bin", CancellationToken.None);
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer);

            Assert.False(stream.CanWrite);
            Assert.Equal([0x10, 0x20, 0x30], buffer.ToArray());
            Assert.Equal(bytes, await File.ReadAllBytesAsync(archivePath));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
