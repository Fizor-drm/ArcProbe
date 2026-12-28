using ArcProbe.Vfs.ReadOnly;

namespace ArcProbe.Vfs.Tests.ReadOnly;

public sealed class FileReadOnlyVfsTests
{
    [Fact]
    public async Task OpenReadAsyncExposesMappedFileAsReadOnlyAndRejectsOtherPaths()
    {
        var directory = Directory.CreateTempSubdirectory("arcprobe-file-vfs-");
        try
        {
            var filePath = Path.Combine(directory.FullName, "vanilla-code.bin");
            var expected = new byte[] { 0x10, 0x20, 0x30, 0x40 };
            await File.WriteAllBytesAsync(filePath, expected);
            var vfs = new FileReadOnlyVfs(filePath, "code.bin");

            await using (var stream = await vfs.OpenReadAsync("code.bin", CancellationToken.None))
            {
                Assert.True(stream.CanRead);
                Assert.False(stream.CanWrite);
                using var buffer = new MemoryStream();
                await stream.CopyToAsync(buffer);
                Assert.Equal(expected, buffer.ToArray());
            }

            await Assert.ThrowsAsync<FileNotFoundException>(
                () => vfs.OpenReadAsync("other.bin", CancellationToken.None));
            Assert.Equal(expected, await File.ReadAllBytesAsync(filePath));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
