using System.Buffers.Binary;
using System.Text;
using ArcProbe.Tests.Synthetic.Archives;
using ArcProbe.Vfs.Archives;

namespace ArcProbe.Vfs.Tests.Archives;

public sealed class ArchiveVfsReaderTests
{
    [Theory]
    [InlineData("ARC0")]
    [InlineData("XPCK")]
    [InlineData("XFSP")]
    public void FactoryClassifiesSupportedPathBasedArchiveHeaderMagic(string magic)
    {
        Assert.True(ArchiveDirectoryFactory.IsArchiveHeader(Encoding.ASCII.GetBytes(magic)));
        Assert.False(ArchiveDirectoryFactory.IsArchiveHeader(Encoding.ASCII.GetBytes("XPC")));
    }

    [Theory]
    [InlineData("ARC0")]
    [InlineData("XPCK")]
    public async Task ReaderStreamsNestedPathWithoutExtractingFiles(string magic)
    {
        var archive = new SyntheticArc0Builder(magic)
            .AddFile("data/nested/example.bin", [0x10, 0x20, 0x30])
            .Build();
        IArchiveDirectory directory = magic == "ARC0"
            ? new Arc0VfsReader(archive)
            : new XpckVfsReader(archive);
        archive[0] = 0xFF;

        Assert.Equal(["data/nested/example.bin"], directory.VirtualPaths);
        await using var stream = await directory.OpenReadAsync(
            "data/nested/example.bin",
            CancellationToken.None);
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy, CancellationToken.None);

        Assert.True(stream.CanSeek);
        Assert.False(stream.CanWrite);
        Assert.Equal(new byte[] { 0x10, 0x20, 0x30 }, copy.ToArray());
    }

    [Fact]
    public void Arc0ReaderMapsMalformedHeaderToStableArchiveDiagnosticData()
    {
        var malformed = Encoding.ASCII.GetBytes("NOT0");

        var exception = Assert.Throws<ArchiveFormatException>(() => new Arc0VfsReader(malformed));
        var diagnostic = exception.ToDiagnostic();

        Assert.Equal("L5-ARCHIVE-001", exception.Code);
        Assert.Equal("L5-ARCHIVE-001", diagnostic.Code);
        Assert.Equal("ARC0", diagnostic.Expected);
    }

    [Fact]
    public void XpckReaderRejectsUnsupportedVersionWithStableArchiveDiagnosticData()
    {
        var archive = new SyntheticArc0Builder("XPCK").Build();
        archive[4] = 0x02;

        var exception = Assert.Throws<ArchiveFormatException>(() => new XpckVfsReader(archive));

        Assert.Equal("L5-ARCHIVE-001", exception.Code);
        Assert.Equal("XPCK", exception.ToDiagnostic().Expected);
    }

    [Theory]
    [InlineData("C:/escape.bin")]
    [InlineData("C:../escape.bin")]
    [InlineData("C:escape.bin")]
    [InlineData("../escape.bin")]
    public void ReaderRejectsRootedAndDriveQualifiedPaths(string path)
    {
        var archive = new SyntheticArc0Builder()
            .AddFile(path, [0x01])
            .Build();

        var exception = Assert.Throws<ArchiveFormatException>(() => new Arc0VfsReader(archive));

        Assert.Equal("L5-ARCHIVE-001", exception.Code);
    }

    [Theory]
    [InlineData("ARC0", typeof(Arc0VfsReader))]
    [InlineData("XPCK", typeof(XpckVfsReader))]
    public async Task FactoryPreservesSyntheticPathBasedSelection(string magic, Type expectedType)
    {
        var payload = Enumerable.Repeat((byte)0x44, 96).ToArray();
        var archive = new SyntheticArc0Builder(magic)
            .AddFile("data/example.bin", payload)
            .Build();
        var path = Path.Combine(
            Path.GetTempPath(),
            $"arcprobe-factory-{magic}-{Guid.NewGuid():N}.fa");
        await File.WriteAllBytesAsync(path, archive);
        try
        {
            var directory = await ArchiveDirectoryFactory.OpenAsync(path, CancellationToken.None);

            Assert.IsType(expectedType, directory);
            await using var stream = await directory.OpenReadAsync("data/example.bin", CancellationToken.None);
            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy);
            Assert.Equal(payload, copy.ToArray());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task FactoryRejectsMalformedRealShapedArc0AtBoundedHeaderBoundary()
    {
        var archive = new Level5Arc0ArchiveBuilder()
            .AddFile("data", "example.bin", [0x44])
            .Build();
        BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(4, 4), 0x00010001u);
        var path = Path.Combine(
            Path.GetTempPath(),
            $"arcprobe-malformed-real-{Guid.NewGuid():N}.fa");
        await File.WriteAllBytesAsync(path, archive);
        try
        {
            var exception = await Assert.ThrowsAsync<ArchiveFormatException>(() =>
                ArchiveDirectoryFactory.OpenAsync(path, CancellationToken.None));

            var diagnostic = exception.ToDiagnostic();
            Assert.Equal("header@0x0", diagnostic.Location);
            Assert.Contains("aligned", diagnostic.Actual, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task FactoryRoutesTruncatedRealShapedArc0ToTypedHeaderBoundary()
    {
        var archive = new Level5Arc0ArchiveBuilder()
            .AddFile("data", "example.bin", [0x44])
            .Build();
        var path = Path.Combine(
            Path.GetTempPath(),
            $"arcprobe-truncated-real-{Guid.NewGuid():N}.fa");
        await File.WriteAllBytesAsync(path, archive[..40]);
        try
        {
            var exception = await Assert.ThrowsAsync<ArchiveFormatException>(() =>
                ArchiveDirectoryFactory.OpenAsync(path, CancellationToken.None));

            Assert.Equal("header@0x0", exception.ToDiagnostic().Location);
            Assert.Contains("truncated", exception.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
