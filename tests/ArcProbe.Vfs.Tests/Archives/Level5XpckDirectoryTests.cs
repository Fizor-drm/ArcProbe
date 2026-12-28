using System.Buffers.Binary;
using System.Text;
using ArcProbe.Tests.Synthetic.Archives;
using ArcProbe.Vfs.Archives;

namespace ArcProbe.Vfs.Tests.Archives;

public sealed class Level5XpckDirectoryTests
{
    [Fact]
    public async Task OpenAsyncEnumeratesCompressedNameTableAndOpensEveryBoundedMember()
    {
        var bytes = new Level5XpckArchiveBuilder()
            .AddFile("ui/layout.xa", [0x01, 0x02, 0x03])
            .AddFile("ui/texture.xi", [0x04, 0x05])
            .AddFile("data/ignored.bin", [0x06])
            .Build();
        await using var archive = await TemporaryArchive.CreateAsync(bytes);

        var reader = await XpckVfsReader.OpenAsync(archive.Path, CancellationToken.None);

        Assert.True(reader.IsRealFormat);
        Assert.Equal(
            ["data/ignored.bin", "ui/layout.xa", "ui/texture.xi"],
            reader.VirtualPaths);
        foreach (var (path, expected) in new[]
                 {
                     ("data/ignored.bin", new byte[] { 0x06 }),
                     ("ui/layout.xa", new byte[] { 0x01, 0x02, 0x03 }),
                     ("ui/texture.xi", new byte[] { 0x04, 0x05 }),
                 })
        {
            await using var stream = await reader.OpenReadAsync(path, CancellationToken.None);
            Assert.True(stream.CanRead);
            Assert.True(stream.CanSeek);
            Assert.False(stream.CanWrite);
            Assert.Equal(expected.Length, stream.Length);
            Assert.Equal(expected, await ReadAllAsync(stream));
            Assert.Equal(0, await stream.ReadAsync(new byte[1]));
        }

        var verification = await reader.VerifyAllMembersAsync(CancellationToken.None);
        Assert.Equal(3, verification.Count);
        Assert.Equal(6, verification.Sum(member => member.BytesRead));
    }

    [Fact]
    public async Task OpenAsyncReadsXfspWithCrc16Rows()
    {
        var bytes = new Level5XpckArchiveBuilder(isXfsp: true)
            .AddFile("sky/first.xk", [0x10, 0x11])
            .AddFile("sky/second.xk", [0x12])
            .WithNameTableMethod(0)
            .Build();
        await using var archive = await TemporaryArchive.CreateAsync(bytes, ".xk");

        var reader = await XpckVfsReader.OpenAsync(archive.Path, CancellationToken.None);

        Assert.True(reader.IsRealFormat);
        Assert.Equal(["sky/first.xk", "sky/second.xk"], reader.VirtualPaths);
        await using var stream = await reader.OpenReadAsync("sky/first.xk", CancellationToken.None);
        Assert.Equal(new byte[] { 0x10, 0x11 }, await ReadAllAsync(stream));
        var verification = await reader.VerifyMemberAsync("sky/second.xk", CancellationToken.None);
        Assert.InRange(verification.RowIndex, 0, 1);
        Assert.Equal(1, verification.BytesRead);
    }

    [Fact]
    public async Task OpenAsyncAllowsPayloadOrderDifferentFromNameOrder()
    {
        var bytes = new Level5XpckArchiveBuilder()
            .AddFile("data/a.bin", [0xa1])
            .AddFile("data/b.bin", [0xb2])
            .WithPayloadOrder("data/b.bin", "data/a.bin")
            .Build();
        await using var archive = await TemporaryArchive.CreateAsync(bytes);

        var reader = await XpckVfsReader.OpenAsync(archive.Path, CancellationToken.None);

        Assert.Equal(["data/a.bin", "data/b.bin"], reader.VirtualPaths);
        await using var first = await reader.OpenReadAsync("data/a.bin", CancellationToken.None);
        await using var second = await reader.OpenReadAsync("data/b.bin", CancellationToken.None);
        Assert.Equal(new byte[] { 0xa1 }, await ReadAllAsync(first));
        Assert.Equal(new byte[] { 0xb2 }, await ReadAllAsync(second));
    }

    [Fact]
    public async Task OpenAsyncAcceptsXfspRowWhoseCrc16IsZero()
    {
        var bytes = new Level5XpckArchiveBuilder(isXfsp: true)
            .AddFile(")e@", [0x01])
            .AddFile("z.xk", [0x02])
            .WithNameTableMethod(0)
            .Build();
        Assert.Equal(0, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(20, 2)));
        await using var archive = await TemporaryArchive.CreateAsync(bytes, ".xk");

        var reader = await XpckVfsReader.OpenAsync(archive.Path, CancellationToken.None);

        Assert.Equal([")e@", "z.xk"], reader.VirtualPaths);
        var verification = await reader.VerifyMemberAsync(")e@", CancellationToken.None);
        Assert.Equal(1, verification.BytesRead);
    }

    [Fact]
    public async Task OpenAsyncAcceptsOddXfspRowTableWithWordPadding()
    {
        var bytes = new Level5XpckArchiveBuilder(isXfsp: true)
            .AddFile("sky/one.xk", [0x01])
            .AddFile("sky/two.xk", [0x02])
            .AddFile("sky/three.xk", [0x03])
            .WithNameTableMethod(0)
            .Build();
        Assert.Equal(32, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(12, 2)) << 2);
        Assert.Equal(52, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(8, 2)) << 2);
        Assert.Equal(new byte[] { 0x00, 0x00 }, bytes[50..52]);
        await using var archive = await TemporaryArchive.CreateAsync(bytes, ".xk");

        var reader = await XpckVfsReader.OpenAsync(archive.Path, CancellationToken.None);

        Assert.Equal(3, reader.VirtualPaths.Count);
        var verification = await reader.VerifyAllMembersAsync(CancellationToken.None);
        Assert.Equal(3, verification.Count);
    }

    [Fact]
    public async Task OpenAsyncRejectsMalformedOddXfspRowTablePaddingAndLength()
    {
        var valid = new Level5XpckArchiveBuilder(isXfsp: true)
            .AddFile("sky/one.xk", [0x01])
            .AddFile("sky/two.xk", [0x02])
            .AddFile("sky/three.xk", [0x03])
            .WithNameTableMethod(0)
            .Build();
        var nonzeroPadding = valid.ToArray();
        nonzeroPadding[50] = 0x7f;
        var shortRows = valid.ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(shortRows.AsSpan(12, 2), 7);
        var longRows = valid.ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(longRows.AsSpan(12, 2), 9);

        var paddingException = await AssertRejectedAsync(nonzeroPadding);
        var shortException = await AssertRejectedAsync(shortRows);
        var longException = await AssertRejectedAsync(longRows);

        Assert.Contains("row-table-padding", paddingException.ToDiagnostic().Location, StringComparison.Ordinal);
        Assert.Contains("four-byte", shortException.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("four-byte", longException.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OpenAsyncDecodesUtf8AndCp932MemberNames()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var cp932 = Encoding.GetEncoding(
            932,
            EncoderFallback.ExceptionFallback,
            DecoderFallback.ExceptionFallback);
        var bytes = new Level5XpckArchiveBuilder()
            .AddFile("部品/layout.xa", [0x01])
            .AddFile(cp932.GetBytes("設定/texture.xi"), [0x02])
            .Build();
        await using var archive = await TemporaryArchive.CreateAsync(bytes);

        var reader = await XpckVfsReader.OpenAsync(archive.Path, CancellationToken.None);

        Assert.Equal(["設定/texture.xi", "部品/layout.xa"], reader.VirtualPaths);
        await using var stream = await reader.OpenReadAsync("設定/texture.xi", CancellationToken.None);
        Assert.Equal(new byte[] { 0x02 }, await ReadAllAsync(stream));
    }

    [Fact]
    public async Task FactorySelectsRealXpckAndXfspWithoutUsingSyntheticReader()
    {
        var xpck = new Level5XpckArchiveBuilder()
            .AddFile("data/example.bin", [0x01])
            .Build();
        var xfsp = new Level5XpckArchiveBuilder(isXfsp: true)
            .AddFile("sky/one.xk", [0x02])
            .AddFile("sky/two.xk", [0x03])
            .Build();
        await using var xpckArchive = await TemporaryArchive.CreateAsync(xpck);
        await using var xfspArchive = await TemporaryArchive.CreateAsync(xfsp, ".xk");

        var xpckDirectory = await ArchiveDirectoryFactory.OpenAsync(
            xpckArchive.Path,
            CancellationToken.None);
        var xfspDirectory = await ArchiveDirectoryFactory.OpenAsync(
            xfspArchive.Path,
            CancellationToken.None);

        var xpckReader = Assert.IsType<XpckVfsReader>(xpckDirectory);
        var xfspReader = Assert.IsType<XpckVfsReader>(xfspDirectory);
        Assert.True(xpckReader.IsRealFormat);
        Assert.True(xfspReader.IsRealFormat);
    }

    [Fact]
    public async Task OpenAsyncRejectsMalformedHeaderSectionBoundaries()
    {
        var valid = new Level5XpckArchiveBuilder()
            .AddFile("data/one.bin", [0x01])
            .Build();
        var mutations = new Action<byte[]>[]
        {
            bytes => BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(8, 2), 0),
            bytes => BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(12, 2), 0),
            bytes => BinaryPrimitives.WriteUInt32LittleEndian(
                bytes.AsSpan(16, 4),
                BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(16, 4)) + 1),
            bytes => BinaryPrimitives.WriteUInt16LittleEndian(
                bytes.AsSpan(4, 2),
                (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(4, 2)) & 0xf000)),
            bytes => BinaryPrimitives.WriteUInt16LittleEndian(
                bytes.AsSpan(4, 2),
                (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(4, 2)) | 0x1000)),
        };

        foreach (var mutate in mutations)
        {
            var malformed = valid.ToArray();
            mutate(malformed);
            var exception = await AssertRejectedAsync(malformed);
            Assert.Contains("header", exception.ToDiagnostic().Location, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task OpenAsyncRejectsTruncatedRealContainers()
    {
        var xpck = new Level5XpckArchiveBuilder()
            .AddFile("data/one.bin", [0x01])
            .Build();
        var xfsp = new Level5XpckArchiveBuilder(isXfsp: true)
            .AddFile("sky/one.xk", [0x01])
            .AddFile("sky/two.xk", [0x02])
            .Build();

        foreach (var (bytes, length) in new[] { (xpck, 12), (xfsp, xfsp.Length - 1) })
        {
            await using var archive = await TemporaryArchive.CreateAsync(bytes[..length]);
            var exception = await Assert.ThrowsAsync<ArchiveFormatException>(() =>
                XpckVfsReader.OpenAsync(archive.Path, CancellationToken.None));
            Assert.Equal(ArchiveFormatException.DiagnosticCode, exception.Code);
        }
    }

    [Fact]
    public async Task OpenAsyncRejectsRowHashMembershipMismatch()
    {
        var bytes = new Level5XpckArchiveBuilder()
            .AddFile("data/one.bin", [0x01])
            .Build();
        BinaryPrimitives.WriteUInt32LittleEndian(
            bytes.AsSpan(20, 4),
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(20, 4)) + 1);

        var exception = await AssertRejectedAsync(bytes);

        Assert.Contains("CRC-32", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("row", exception.ToDiagnostic().Location, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OpenAsyncRejectsUnsortedRowHashes()
    {
        var bytes = new Level5XpckArchiveBuilder()
            .AddFile("data/one.bin", [0x01])
            .AddFile("data/two.bin", [0x02])
            .WithUnsortedRows()
            .Build();

        var exception = await AssertRejectedAsync(bytes);

        Assert.Contains("ascending", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OpenAsyncRejectsDuplicateNameMembership()
    {
        var bytes = new Level5XpckArchiveBuilder()
            .AddFile("data/one.bin", [0x01])
            .AddFile("data/two.bin", [0x02])
            .WithRowTableTransform(rows =>
            {
                var firstOffset = BinaryPrimitives.ReadUInt16LittleEndian(rows.AsSpan(4, 2));
                BinaryPrimitives.WriteUInt16LittleEndian(rows.AsSpan(16, 2), firstOffset);
                return rows;
            })
            .Build();

        var exception = await AssertRejectedAsync(bytes);

        Assert.Contains("duplicate", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OpenAsyncRejectsDuplicateNamesInTable()
    {
        var bytes = new Level5XpckArchiveBuilder()
            .AddFile("data/one.bin", [0x01])
            .AddFile("data/one.bin", [0x02])
            .Build();

        var exception = await AssertRejectedAsync(bytes);

        Assert.Contains("duplicate", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OpenAsyncRejectsNameOffsetThatIsNotANameBoundary()
    {
        var bytes = new Level5XpckArchiveBuilder()
            .AddFile("data/one.bin", [0x01])
            .Build();
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(24, 2), 1);

        var exception = await AssertRejectedAsync(bytes);

        Assert.Contains("name offset", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OpenAsyncRejectsNameCountThatDoesNotMatchMemberRows()
    {
        var bytes = new Level5XpckArchiveBuilder()
            .AddFile("data/one.bin", [0x01])
            .WithNameTableMethod(0)
            .WithDecodedNameTableTransform(table =>
                table.Concat("extra\0"u8.ToArray()).ToArray())
            .Build();

        var exception = await AssertRejectedAsync(bytes);

        Assert.Contains("2 names for 1 member rows", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OpenAsyncRejectsMissingNameTerminator()
    {
        var bytes = new Level5XpckArchiveBuilder()
            .AddFile("data/one.bin", [0x01])
            .WithNameTableMethod(0)
            .WithDecodedNameTableTransform(table => table[..^1])
            .Build();

        var exception = await AssertRejectedAsync(bytes);

        Assert.Contains("terminator", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OpenAsyncRejectsNonNormalizedAndInvalidEncodedNames()
    {
        var traversal = new Level5XpckArchiveBuilder()
            .AddFile("safe.bin", [0x01])
            .WithNameTableMethod(0)
            .WithDecodedNameTableTransform(_ => "../escape.bin\0"u8.ToArray())
            .Build();
        var invalidEncoding = new Level5XpckArchiveBuilder()
            .AddFile([0x81], [0x01])
            .WithNameTableMethod(0)
            .Build();

        var traversalException = await AssertRejectedAsync(traversal);
        var encodingException = await AssertRejectedAsync(invalidEncoding);

        Assert.Contains("normalized", traversalException.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("UTF-8", encodingException.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CP932", encodingException.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OpenAsyncRejectsColonQualifiedPathSegment()
    {
        var bytes = new Level5XpckArchiveBuilder()
            .AddFile("safe.bin", [0x01])
            .WithNameTableMethod(0)
            .WithDecodedNameTableTransform(_ => "dir/a:b\0"u8.ToArray())
            .Build();

        var exception = await AssertRejectedAsync(bytes);

        Assert.Contains("normalized", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OpenAsyncRejectsUnsupportedNameTableMethod()
    {
        var bytes = new Level5XpckArchiveBuilder()
            .AddFile("data/one.bin", [0x01])
            .WithNameTableMethod(5)
            .Build();

        var exception = await AssertRejectedAsync(bytes);

        Assert.Contains("name-table", exception.ToDiagnostic().Location, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("method 5", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OpenAsyncRejectsOversizedNameTableDeclarationAndNonzeroPadding()
    {
        var oversized = new Level5XpckArchiveBuilder()
            .AddFile("data/one.bin", [0x01])
            .Build();
        var namesOffset = BinaryPrimitives.ReadUInt16LittleEndian(oversized.AsSpan(8, 2)) << 2;
        BinaryPrimitives.WriteUInt32LittleEndian(
            oversized.AsSpan(namesOffset, 4),
            ((16u * 1024 * 1024 + 1) << 3) | 1);

        var padded = new Level5XpckArchiveBuilder()
            .AddFile("aa", [0x01])
            .AddFile("b", [0x02])
            .WithNameTableMethod(0)
            .Build();
        var paddedNamesOffset = BinaryPrimitives.ReadUInt16LittleEndian(padded.AsSpan(8, 2)) << 2;
        var paddedNamesLength = BinaryPrimitives.ReadUInt16LittleEndian(padded.AsSpan(14, 2)) << 2;
        padded[paddedNamesOffset + paddedNamesLength - 1] = 1;

        var oversizedException = await AssertRejectedAsync(oversized);
        var paddingException = await AssertRejectedAsync(padded);

        Assert.Contains("maximum", oversizedException.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("padding", paddingException.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OpenAsyncRejectsOverlappingAndOutOfRangePayloads()
    {
        var overlapping = new Level5XpckArchiveBuilder()
            .AddFile("data/one.bin", [0x01, 0x02])
            .AddFile("data/two.bin", [0x03, 0x04, 0x05])
            .WithOverlappingPayloads()
            .Build();
        var outOfRange = new Level5XpckArchiveBuilder()
            .AddFile("data/one.bin", [0x01])
            .Build();
        var rowOffset = 20 + (BinaryPrimitives.ReadUInt16LittleEndian(outOfRange.AsSpan(4, 2)) & 0x0fff) * 12 - 12;
        outOfRange[rowOffset + 11] = 0xff;

        var overlapException = await AssertRejectedAsync(overlapping);
        var rangeException = await AssertRejectedAsync(outOfRange);

        Assert.Contains("overlap", overlapException.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("payload range", rangeException.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OpenAsyncAcceptsAlignedPayloadWithoutExtraPaddingWord()
    {
        var bytes = new Level5XpckArchiveBuilder()
            .AddFile("data/one.bin", [0x01, 0x02, 0x03, 0x04])
            .Build();
        var dataOffset = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(10, 2)) << 2;
        Array.Resize(ref bytes, dataOffset + 4);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16, 4), 1);
        await using var archive = await TemporaryArchive.CreateAsync(bytes);

        var reader = await XpckVfsReader.OpenAsync(archive.Path, CancellationToken.None);

        await using var stream = await reader.OpenReadAsync("data/one.bin", CancellationToken.None);
        Assert.Equal(new byte[] { 0x01, 0x02, 0x03, 0x04 }, await ReadAllAsync(stream));
    }

    [Fact]
    public async Task DecodeLevel5MemberAsyncDecodesPayloadAndAddsFailureContext()
    {
        var compressed = Level5ArchiveFixtureBuilder.CreateLz10([0x10, 0x20, 0x30]);
        var valid = new Level5XpckArchiveBuilder()
            .AddFile("data/compressed.bin", compressed)
            .Build();
        await using var validArchive = await TemporaryArchive.CreateAsync(valid);
        var reader = await XpckVfsReader.OpenAsync(validArchive.Path, CancellationToken.None);
        Assert.True(reader.IsRealFormat);

        var decoded = await reader.DecodeLevel5MemberAsync(
            "data/compressed.bin",
            maximumOutputBytes: 16,
            CancellationToken.None);

        Assert.Equal(new byte[] { 0x10, 0x20, 0x30 }, decoded);

        var invalid = new Level5XpckArchiveBuilder()
            .AddFile(
                "data/broken.bin",
                Level5ArchiveFixtureBuilder.CreateStream(1, 4, [0x80, 0x00]))
            .Build();
        await using var invalidArchive = await TemporaryArchive.CreateAsync(invalid);
        var invalidReader = await XpckVfsReader.OpenAsync(
            invalidArchive.Path,
            CancellationToken.None);

        var exception = await Assert.ThrowsAsync<ArchiveFormatException>(() =>
            invalidReader.DecodeLevel5MemberAsync(
                "data/broken.bin",
                maximumOutputBytes: 16,
                CancellationToken.None));

        Assert.Contains("member[0]", exception.ToDiagnostic().Location, StringComparison.Ordinal);
        Assert.Contains("row+0x14", exception.ToDiagnostic().Location, StringComparison.Ordinal);
        Assert.Contains("payload+0x", exception.ToDiagnostic().Location, StringComparison.Ordinal);
        Assert.Contains("compression+0x", exception.ToDiagnostic().Location, StringComparison.Ordinal);
    }

    [Fact]
    public async Task VerifyMemberAsyncReportsMemberAndPayloadOffsetsWhenFileShrinks()
    {
        var bytes = new Level5XpckArchiveBuilder()
            .AddFile("data/one.bin", [0x01, 0x02])
            .Build();
        var dataOffset = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(10, 2)) << 2;
        await using var archive = await TemporaryArchive.CreateAsync(bytes);
        var reader = await XpckVfsReader.OpenAsync(archive.Path, CancellationToken.None);
        await File.WriteAllBytesAsync(archive.Path, bytes[..dataOffset]);

        var exception = await Assert.ThrowsAsync<ArchiveFormatException>(() =>
            reader.VerifyMemberAsync("data/one.bin", CancellationToken.None));

        Assert.Contains("member[0]", exception.ToDiagnostic().Location, StringComparison.Ordinal);
        Assert.Contains("row+0x14", exception.ToDiagnostic().Location, StringComparison.Ordinal);
        Assert.Contains("payload+0x", exception.ToDiagnostic().Location, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OpenAsyncPreservesSyntheticXpckConstructor()
    {
        var synthetic = new SyntheticArc0Builder("XPCK")
            .AddFile("data/synthetic.bin", [0x55])
            .Build();

        IArchiveDirectory reader = new XpckVfsReader(synthetic);

        Assert.False(Assert.IsType<XpckVfsReader>(reader).IsRealFormat);
        await using var stream = await reader.OpenReadAsync("data/synthetic.bin", CancellationToken.None);
        Assert.Equal(new byte[] { 0x55 }, await ReadAllAsync(stream));
    }

    private static async Task<ArchiveFormatException> AssertRejectedAsync(byte[] bytes)
    {
        await using var archive = await TemporaryArchive.CreateAsync(bytes);
        return await Assert.ThrowsAsync<ArchiveFormatException>(() =>
            XpckVfsReader.OpenAsync(archive.Path, CancellationToken.None));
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

        public static async Task<TemporaryArchive> CreateAsync(
            byte[] bytes,
            string extension = ".xpck")
        {
            var path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                $"arcprobe-level5-{Guid.NewGuid():N}{extension}");
            await File.WriteAllBytesAsync(path, bytes);
            return new TemporaryArchive(path);
        }

        public ValueTask DisposeAsync()
        {
            File.Delete(Path);
            return ValueTask.CompletedTask;
        }
    }
}
