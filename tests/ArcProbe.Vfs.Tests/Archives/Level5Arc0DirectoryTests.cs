using System.Buffers.Binary;
using ArcProbe.Tests.Synthetic.Archives;
using ArcProbe.Vfs.Archives;

namespace ArcProbe.Vfs.Tests.Archives;

public sealed class Level5Arc0DirectoryTests
{
    [Fact]
    public async Task OpenAsyncDecodesCompressedTablesAndOpensBoundedPayloadSlices()
    {
        var alphaPayload = new byte[] { 0x10, 0x20, 0x30, 0x40 };
        var cp932Payload = new byte[] { 0x51, 0x52, 0x53 };
        var rootPayload = new byte[] { 0x71, 0x72 };
        var bytes = new Level5Arc0ArchiveBuilder()
            .AddFile("alpha", "one.bin", alphaPayload)
            .AddFile("検証", "資料.bin", cp932Payload)
            .AddFile(string.Empty, "root.bin", rootPayload)
            .WithTrailingDirectorySeparators()
            .WithMethods(4, 0, 2, 3)
            .Build();
        await using var archive = await TemporaryArchive.CreateAsync(bytes);

        IArchiveDirectory directory = await ArchiveDirectoryFactory.OpenAsync(
            archive.Path,
            CancellationToken.None);

        Assert.IsType<Arc0VfsReader>(directory);
        Assert.Equal(
            new[] { "alpha/one.bin", "root.bin", "検証/資料.bin" }.Order(StringComparer.Ordinal),
            directory.VirtualPaths);

        using (new FileStream(archive.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
        }

        await using var stream = await directory.OpenReadAsync("alpha/one.bin", CancellationToken.None);
        using (new FileStream(archive.Path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
        {
        }

        Assert.True(stream.CanRead);
        Assert.True(stream.CanSeek);
        Assert.False(stream.CanWrite);
        Assert.Equal(alphaPayload.Length, stream.Length);
        Assert.Equal(alphaPayload.Length, stream.Seek(0, SeekOrigin.End));
        Assert.Equal(-1, stream.ReadByte());
        Assert.Equal(0, await stream.ReadAsync(new byte[1], CancellationToken.None));
        stream.Position = 0;
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy, CancellationToken.None);
        Assert.Equal(alphaPayload, copy.ToArray());
        Assert.Throws<IOException>(() => stream.Seek(1, SeekOrigin.End));

        await using var cp932Stream = await directory.OpenReadAsync("検証/資料.bin", CancellationToken.None);
        Assert.Equal(cp932Payload, await ReadAllAsync(cp932Stream));
        await using var rootStream = await directory.OpenReadAsync("root.bin", CancellationToken.None);
        Assert.Equal(rootPayload, await ReadAllAsync(rootStream));
    }

    [Fact]
    public async Task OpenAsyncExcludesAlignmentPaddingFromMethodZeroNameStream()
    {
        var bytes = new Level5Arc0ArchiveBuilder()
            .AddFile(string.Empty, "x", [0x5A])
            .WithMethods(0, 0, 0, 0)
            .Build();
        await using var archive = await TemporaryArchive.CreateAsync(bytes);

        IArchiveDirectory directory = await ArchiveDirectoryFactory.OpenAsync(
            archive.Path,
            CancellationToken.None);

        await using var stream = await directory.OpenReadAsync("x", CancellationToken.None);
        Assert.Equal(new byte[] { 0x5A }, await ReadAllAsync(stream));
    }

    [Fact]
    public async Task OpenAsyncAcceptsUnsortedAuxiliaryDirectoryHashesWithMatchingMembership()
    {
        var bytes = new Level5Arc0ArchiveBuilder()
            .AddFile("a", "one.bin", [0x01])
            .AddFile("b", "two.bin", [0x02])
            .AddFile("c", "three.bin", [0x03])
            .WithUnsortedDirectoryHashes()
            .WithMethods(0, 0, 0, 0)
            .Build();
        await using var archive = await TemporaryArchive.CreateAsync(bytes);

        IArchiveDirectory directory = await ArchiveDirectoryFactory.OpenAsync(
            archive.Path,
            CancellationToken.None);

        Assert.Equal(3, directory.VirtualPaths.Count);
    }

    [Fact]
    public async Task OpenAsyncRejectsDirectoryHashMembershipMismatch()
    {
        var bytes = new Level5Arc0ArchiveBuilder()
            .AddFile("a", "one.bin", [0x01])
            .AddFile("b", "two.bin", [0x02])
            .WithDirectoryHashTableTransform(table =>
            {
                table[0] ^= 0xFF;
                return table;
            })
            .WithMethods(0, 0, 0, 0)
            .Build();

        var exception = await AssertRejectedAsync(bytes);

        Assert.Contains("directory-hash-table", exception.Message, StringComparison.Ordinal);
        Assert.Contains("membership", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OpenAsyncRejectsNonMonotonicHeaderOffsets()
    {
        var bytes = new Level5Arc0ArchiveBuilder()
            .AddFile("a", "one.bin", [0x01])
            .Build();
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8, 4), 64);

        var exception = await AssertRejectedAsync(bytes);

        Assert.Contains("monotonic", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OpenAsyncMapsTruncatedHeaderToTypedArchiveBoundary()
    {
        var bytes = new Level5Arc0ArchiveBuilder()
            .AddFile("a", "one.bin", [0x01])
            .Build();
        await using var archive = await TemporaryArchive.CreateAsync(bytes[..40]);

        var exception = await Assert.ThrowsAsync<ArchiveFormatException>(() =>
            Level5Arc0Directory.OpenAsync(archive.Path, CancellationToken.None));

        Assert.Equal("header@0x0", exception.ToDiagnostic().Location);
        Assert.Contains("truncated", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReadTableAsyncMapsEofToTypedArchiveBoundaryWithTableLocation()
    {
        await using var stream = new MemoryStream([0x00, 0x01, 0x02, 0x03]);

        var exception = await Assert.ThrowsAsync<ArchiveFormatException>(() =>
            Level5Arc0Directory.ReadTableAsync(
                stream,
                "file-table",
                0x48,
                0x50,
                CancellationToken.None));

        Assert.Equal("file-table@0x48", exception.ToDiagnostic().Location);
        Assert.Contains("file-table", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("truncated", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.IsType<EndOfStreamException>(exception.InnerException);
    }

    [Fact]
    public async Task ReadTableAsyncMapsIoFailureToTypedArchiveBoundaryWithTableLocation()
    {
        await using var stream = new FailingPositionStream();

        var exception = await Assert.ThrowsAsync<ArchiveFormatException>(() =>
            Level5Arc0Directory.ReadTableAsync(
                stream,
                "name-table",
                0x60,
                0x68,
                CancellationToken.None));

        Assert.Equal("name-table@0x60", exception.ToDiagnostic().Location);
        Assert.Contains("name-table", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("failed", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.IsType<IOException>(exception.InnerException);
    }

    [Fact]
    public async Task OpenAsyncPreservesPreCancellationBeforeArchiveBoundaryMapping()
    {
        var bytes = new Level5Arc0ArchiveBuilder()
            .AddFile("a", "one.bin", [0x01])
            .Build();
        await using var archive = await TemporaryArchive.CreateAsync(bytes);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Level5Arc0Directory.OpenAsync(archive.Path, cancellation.Token));
    }

    [Fact]
    public async Task OpenAsyncRejectsDirectoryRowHashOrderingViolation()
    {
        var bytes = new Level5Arc0ArchiveBuilder()
            .AddFile("a", "one.bin", [0x01])
            .AddFile("b", "two.bin", [0x02])
            .AddFile("c", "three.bin", [0x03])
            .WithDirectoryTableTransform(table => SwapRows(table, 20, 0, 1))
            .WithMethods(0, 0, 0, 0)
            .Build();

        var exception = await AssertRejectedAsync(bytes);

        Assert.Contains("directory-table", exception.Message, StringComparison.Ordinal);
        Assert.Contains("unsigned", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OpenAsyncRejectsFileRowHashOrderingViolationWithinDirectory()
    {
        var bytes = new Level5Arc0ArchiveBuilder()
            .AddFile("a", "one.bin", [0x01])
            .AddFile("a", "two.bin", [0x02])
            .WithFileTableTransform(table => SwapRows(table, 16, 0, 1))
            .WithMethods(0, 0, 0, 0)
            .Build();

        var exception = await AssertRejectedAsync(bytes);

        Assert.Contains("file-table", exception.Message, StringComparison.Ordinal);
        Assert.Contains("unsigned", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OpenAsyncRejectsTableCountMismatch()
    {
        var bytes = new Level5Arc0ArchiveBuilder()
            .AddFile("a", "one.bin", [0x01])
            .Build();
        var fileCount = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(28, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28, 4), fileCount + 1);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(60, 4), fileCount + 1);

        var exception = await AssertRejectedAsync(bytes);

        Assert.Contains("file-table", exception.Message, StringComparison.Ordinal);
        Assert.Contains("count", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OpenAsyncRejectsRepeatedHeaderCountMismatch()
    {
        var bytes = new Level5Arc0ArchiveBuilder()
            .AddFile("a", "one.bin", [0x01])
            .Build();
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(56, 4), 99);

        var exception = await AssertRejectedAsync(bytes);

        Assert.Contains("repeated directory count", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OpenAsyncRejectsRecordedTableBufferSmallerThanDecodedTables()
    {
        var bytes = new Level5Arc0ArchiveBuilder()
            .AddFile("a", "one.bin", [0x01])
            .Build();
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(32, 4), 1);

        var exception = await AssertRejectedAsync(bytes);

        Assert.Contains("table buffer size", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("decoded table", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OpenAsyncRejectsDuplicateNormalizedFullPath()
    {
        var bytes = new Level5Arc0ArchiveBuilder()
            .AddFile("a", "same.bin", [0x01])
            .AddFile("a", "same.bin", [0x02])
            .WithMethods(0, 0, 0, 0)
            .Build();

        var exception = await AssertRejectedAsync(bytes);

        Assert.Contains("duplicate", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OpenAsyncRejectsOverlappingPayloadRanges()
    {
        var bytes = new Level5Arc0ArchiveBuilder()
            .AddFile("a", "one.bin", [0x01, 0x02])
            .AddFile("a", "two.bin", [0x03, 0x04, 0x05])
            .WithOverlappingPayloads()
            .WithMethods(0, 0, 0, 0)
            .Build();

        var exception = await AssertRejectedAsync(bytes);

        Assert.Contains("overlap", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("../escape", "file.bin")]
    [InlineData("safe/./nested", "file.bin")]
    [InlineData("safe//nested", "file.bin")]
    [InlineData("", "../escape.bin")]
    [InlineData("", "/escape.bin")]
    [InlineData("", "C:escape.bin")]
    [InlineData("", "nested/escape.bin")]
    public async Task OpenAsyncRejectsNonNormalizedPaths(string directoryPath, string fileName)
    {
        var bytes = new Level5Arc0ArchiveBuilder()
            .AddFile(directoryPath, fileName, [0x01])
            .WithMethods(0, 0, 0, 0)
            .Build();

        var exception = await AssertRejectedAsync(bytes);

        Assert.Contains("normalized", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OpenAsyncRejectsMissingNameTerminator()
    {
        var bytes = new Level5Arc0ArchiveBuilder()
            .AddFile("a", "one.bin", [0x01])
            .WithNameTableTransform(table => table[..^1])
            .WithMethods(0, 0, 0, 0)
            .Build();

        var exception = await AssertRejectedAsync(bytes);

        Assert.Contains("terminator", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OpenAsyncRejectsInvalidCp932Name()
    {
        var bytes = new Level5Arc0ArchiveBuilder()
            .AddFile("a", "one.bin", [0x01])
            .WithNameTableTransform(table =>
            {
                table[1] = 0x81;
                return table;
            })
            .WithMethods(0, 0, 0, 0)
            .Build();

        var exception = await AssertRejectedAsync(bytes);

        Assert.Contains("CP932", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OpenAsyncRejectsDirectoryHashMismatch()
    {
        uint originalHash = 0;
        var bytes = new Level5Arc0ArchiveBuilder()
            .AddFile("a", "one.bin", [0x01])
            .WithDirectoryTableTransform(table =>
            {
                originalHash = BinaryPrimitives.ReadUInt32LittleEndian(table);
                BinaryPrimitives.WriteUInt32LittleEndian(table, originalHash + 1);
                return table;
            })
            .WithDirectoryHashTableTransform(table =>
            {
                BinaryPrimitives.WriteUInt32LittleEndian(table, originalHash + 1);
                return table;
            })
            .WithMethods(0, 0, 0, 0)
            .Build();

        var exception = await AssertRejectedAsync(bytes);

        Assert.Contains("directory CRC32", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("stored directory-name", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("normalized CP932", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OpenAsyncRejectsFileHashMismatch()
    {
        var bytes = new Level5Arc0ArchiveBuilder()
            .AddFile("a", "one.bin", [0x01])
            .WithFileTableTransform(table =>
            {
                BinaryPrimitives.WriteUInt32LittleEndian(
                    table,
                    BinaryPrimitives.ReadUInt32LittleEndian(table) + 1);
                return table;
            })
            .WithMethods(0, 0, 0, 0)
            .Build();

        var exception = await AssertRejectedAsync(bytes);

        Assert.Contains("file CRC32", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OpenAsyncRejectsRootDirectoryWithoutSpecialHash()
    {
        var bytes = new Level5Arc0ArchiveBuilder()
            .WithMethods(0, 0, 0, 0)
            .Build();
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(76, 4), 0);

        var exception = await AssertRejectedAsync(bytes);

        Assert.Contains("root", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("hash", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OpenAsyncRejectsPayloadRangeOutsideArchiveUsingRelativeOffset()
    {
        var bytes = new Level5Arc0ArchiveBuilder()
            .AddFile("a", "one.bin", [0x01])
            .WithFileTableTransform(table =>
            {
                BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(8, 4), uint.MaxValue);
                return table;
            })
            .WithMethods(0, 0, 0, 0)
            .Build();

        var exception = await AssertRejectedAsync(bytes);

        Assert.Contains("payload range", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OpenAsyncPreservesSyntheticByteArrayConstructors()
    {
        var arc0 = new SyntheticArc0Builder("ARC0")
            .AddFile("a/one.bin", [0x01])
            .Build();
        var xpck = new SyntheticArc0Builder("XPCK")
            .AddFile("b/two.bin", [0x02])
            .Build();

        IArchiveDirectory arc0Directory = new Arc0VfsReader(arc0);
        IArchiveDirectory xpckDirectory = new XpckVfsReader(xpck);

        await using var arc0Stream = await arc0Directory.OpenReadAsync("a/one.bin", CancellationToken.None);
        await using var xpckStream = await xpckDirectory.OpenReadAsync("b/two.bin", CancellationToken.None);
        Assert.Equal(new byte[] { 0x01 }, await ReadAllAsync(arc0Stream));
        Assert.Equal(new byte[] { 0x02 }, await ReadAllAsync(xpckStream));
    }

    private static async Task<ArchiveFormatException> AssertRejectedAsync(byte[] bytes)
    {
        await using var archive = await TemporaryArchive.CreateAsync(bytes);
        return await Assert.ThrowsAsync<ArchiveFormatException>(() =>
            ArchiveDirectoryFactory.OpenAsync(archive.Path, CancellationToken.None));
    }

    private static byte[] SwapRows(byte[] table, int rowLength, int first, int second)
    {
        var firstRow = table.AsSpan(first * rowLength, rowLength).ToArray();
        table.AsSpan(second * rowLength, rowLength).CopyTo(table.AsSpan(first * rowLength, rowLength));
        firstRow.CopyTo(table, second * rowLength);
        return table;
    }

    private static async Task<byte[]> ReadAllAsync(Stream stream)
    {
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy, CancellationToken.None);
        return copy.ToArray();
    }

    private sealed class TemporaryArchive : IAsyncDisposable
    {
        private TemporaryArchive(string path)
        {
            Path = path;
        }

        public string Path { get; }

        public static async Task<TemporaryArchive> CreateAsync(byte[] bytes)
        {
            var path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                $"arcprobe-level5-{Guid.NewGuid():N}.fa");
            await File.WriteAllBytesAsync(path, bytes);
            return new TemporaryArchive(path);
        }

        public ValueTask DisposeAsync()
        {
            File.Delete(Path);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FailingPositionStream : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => true;

        public override bool CanWrite => false;

        public override long Length => 8;

        public override long Position
        {
            get => 0;
            set => throw new IOException("Synthetic table read failure.");
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new IOException("Synthetic table read failure.");

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new IOException("Synthetic table read failure.");

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }
}
