using ArcProbe.Tests.Synthetic.Archives;
using ArcProbe.Vfs.Archives;

namespace ArcProbe.Vfs.Tests.Archives;

public sealed class ArchiveFileVfsTests
{
    [Theory]
    [InlineData("ARC0")]
    [InlineData("XPCK")]
    [InlineData("XFSP")]
    public async Task IsRealFormatAsyncPreservesPathBasedReaderFlag(string format)
    {
        var directory = Directory.CreateTempSubdirectory("arcprobe-archive-vfs-format-");
        try
        {
            var archivePath = Path.Combine(directory.FullName, $"archive.{format.ToLowerInvariant()}");
            var bytes = format switch
            {
                "ARC0" => new Level5Arc0ArchiveBuilder()
                    .AddFile("data", "cfg.bin", [0x01])
                    .Build(),
                "XPCK" => new Level5XpckArchiveBuilder()
                    .AddFile("data/example.bin", [0x01])
                    .Build(),
                "XFSP" => new Level5XpckArchiveBuilder(isXfsp: true)
                    .AddFile("sky/one.xk", [0x01])
                    .AddFile("sky/two.xk", [0x02])
                    .Build(),
                _ => throw new ArgumentOutOfRangeException(nameof(format)),
            };
            await File.WriteAllBytesAsync(archivePath, bytes);
            var vfs = new ArchiveFileVfs(archivePath);

            Assert.True(await vfs.IsRealFormatAsync(CancellationToken.None));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task IsRealFormatAsyncKeepsSyntheticArchiveFlagFalse()
    {
        var directory = Directory.CreateTempSubdirectory("arcprobe-archive-vfs-synthetic-");
        try
        {
            var archivePath = Path.Combine(directory.FullName, "synthetic.arc0");
            await File.WriteAllBytesAsync(
                archivePath,
                new SyntheticArc0Builder()
                    .AddFile("data/example.bin", [0x01])
                    .Build());
            var vfs = new ArchiveFileVfs(archivePath);

            Assert.False(await vfs.IsRealFormatAsync(CancellationToken.None));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task OpenReadAsyncLoadsCompressedLevel5ArchiveThroughFactory()
    {
        var directory = Directory.CreateTempSubdirectory("arcprobe-archive-vfs-level5-");
        try
        {
            var archivePath = Path.Combine(directory.FullName, "level5.fa");
            var bytes = new Level5Arc0ArchiveBuilder()
                .AddFile("nested", "cfg.bin", [0x10, 0x20, 0x30])
                .WithMethods(3, 0, 2, 1)
                .Build();
            await File.WriteAllBytesAsync(archivePath, bytes);
            var vfs = new ArchiveFileVfs(archivePath);

            await using var stream = await vfs.OpenReadAsync("nested/cfg.bin", CancellationToken.None);
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer);

            Assert.False(stream.CanWrite);
            Assert.Equal([0x10, 0x20, 0x30], buffer.ToArray());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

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
