using System.Buffers.Binary;
using System.Text;
using ArcProbe.Vfs.Archives;

namespace ArcProbe.Vfs.Tests.Archives;

public sealed class ExeFsDirectoryTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(),
        "arcprobe-exefs-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task OpenAsync_ExposesRawDotCodeAndUncompressedCodeBinAliasAndAuxiliaryEntry()
    {
        var rawCode = CiaFixtureBuilder.CreatePayload(96, 0x22);
        var auxIcon = CiaFixtureBuilder.CreatePayload(48, 0x99);
        var exeFs = BuildExeFs(
        [
            (".code", 0u, rawCode),
            ("icon", 0x60u, auxIcon),
        ]);

        var (source, layout) = await OpenNcchWithExeFsAsync(exeFs, compressExefsCode: false);
        await using var _ = source;

        var dir = await ExeFsDirectory.OpenAsync(source, layout, CancellationToken.None);

        Assert.Equal([".code", "code.bin", "icon"], dir.VirtualPaths);
        Assert.Equal(rawCode, await ReadAllAsync(dir, ".code"));
        Assert.Equal(rawCode, await ReadAllAsync(dir, "code.bin"));
        Assert.Equal(auxIcon, await ReadAllAsync(dir, "icon"));
    }

    [Fact]
    public async Task OpenAsync_ExpandsBlzCodeOnDemandThroughCodeBinAliasWhilePreservingRawDotCode()
    {
        var originalCode = BlzCompressionTests.BuildPatternWithRepeats();
        var compressedCode = BlzCompressionTests.EncodeBlzFixture(originalCode);
        var exeFs = BuildExeFs(
        [
            (".code", 0u, compressedCode),
            ("banner", 0x80u, CiaFixtureBuilder.CreatePayload(20, 0x44)),
        ]);

        var (source, layout) = await OpenNcchWithExeFsAsync(exeFs, compressExefsCode: true);
        await using var _ = source;

        var dir = await ExeFsDirectory.OpenAsync(source, layout, CancellationToken.None);

        Assert.Equal([".code", "banner", "code.bin"], dir.VirtualPaths);
        Assert.Equal(compressedCode, await ReadAllAsync(dir, ".code"));
        Assert.Equal(originalCode, await ReadAllAsync(dir, "code.bin"));
    }

    [Fact]
    public async Task OpenAsync_DoesNotDecompressCorruptBlzUntilCodeBinIsOpened()
    {
        var badBlz = new byte[12];
        var exeFs = BuildExeFs([(".code", 0u, badBlz)]);

        var (source, layout) = await OpenNcchWithExeFsAsync(exeFs, compressExefsCode: true);
        await using var _ = source;

        var dir = await ExeFsDirectory.OpenAsync(source, layout, CancellationToken.None);

        Assert.Equal(badBlz, await ReadAllAsync(dir, ".code"));

        var ex = await Assert.ThrowsAsync<CiaFormatException>(() =>
            dir.OpenReadAsync("code.bin", CancellationToken.None));
        Assert.Equal("L5-CIA-NCCH-BLZ-001", ex.DiagnosticCode);
    }

    [Fact]
    public async Task OpenAsync_RejectsOutOfRangeExeFsEntry()
    {
        var exeFs = new byte[0x400];
        WriteEntryHeader(exeFs.AsSpan(0, 0x10), ".code", 0x100, 0x200);

        var (source, layout) = await OpenNcchWithExeFsAsync(exeFs, compressExefsCode: false);
        await using var _ = source;

        var ex = await Assert.ThrowsAsync<CiaFormatException>(() =>
            ExeFsDirectory.OpenAsync(source, layout, CancellationToken.None));

        Assert.Equal("L5-CIA-NCCH-BOUNDARY-001", ex.DiagnosticCode);
    }

    [Fact]
    public async Task OpenAsync_RejectsOverlappingExeFsEntries()
    {
        var exeFs = new byte[0x400];
        WriteEntryHeader(exeFs.AsSpan(0x00, 0x10), ".code", 0x00, 0x60);
        WriteEntryHeader(exeFs.AsSpan(0x10, 0x10), "icon", 0x40, 0x40);

        var (source, layout) = await OpenNcchWithExeFsAsync(exeFs, compressExefsCode: false);
        await using var _ = source;

        var ex = await Assert.ThrowsAsync<CiaFormatException>(() =>
            ExeFsDirectory.OpenAsync(source, layout, CancellationToken.None));

        Assert.Equal("L5-CIA-NCCH-BOUNDARY-001", ex.DiagnosticCode);
    }

    [Fact]
    public async Task OpenAsync_RejectsDuplicateExeFsNamesCaseInsensitively()
    {
        var exeFs = new byte[0x400];
        WriteEntryHeader(exeFs.AsSpan(0x00, 0x10), "icon", 0x00, 0x20);
        WriteEntryHeader(exeFs.AsSpan(0x10, 0x10), "ICON", 0x20, 0x20);

        var (source, layout) = await OpenNcchWithExeFsAsync(exeFs, compressExefsCode: false);
        await using var _ = source;

        var ex = await Assert.ThrowsAsync<CiaFormatException>(() =>
            ExeFsDirectory.OpenAsync(source, layout, CancellationToken.None));

        Assert.Equal("L5-CIA-NCCH-BOUNDARY-001", ex.DiagnosticCode);
    }

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    public async Task OpenAsync_RejectsTraversalAndSeparatorEntryNames(string invalidName)
    {
        var exeFs = new byte[0x400];
        WriteEntryHeader(exeFs.AsSpan(0x00, 0x10), invalidName, 0x00, 0x10);

        var (source, layout) = await OpenNcchWithExeFsAsync(exeFs, compressExefsCode: false);
        await using var _ = source;

        var ex = await Assert.ThrowsAsync<CiaFormatException>(() =>
            ExeFsDirectory.OpenAsync(source, layout, CancellationToken.None));

        Assert.Equal("L5-CIA-NCCH-BOUNDARY-001", ex.DiagnosticCode);
    }

    [Fact]
    public async Task OpenAsync_RejectsEmbeddedNulInEntryName()
    {
        var exeFs = BuildExeFsWithRawName([(byte)'a', 0, (byte)'b', 0, 0, 0, 0, 0], 0, 0x10);

        var (source, layout) = await OpenNcchWithExeFsAsync(exeFs, compressExefsCode: false);
        await using var _ = source;

        var ex = await Assert.ThrowsAsync<CiaFormatException>(() =>
            ExeFsDirectory.OpenAsync(source, layout, CancellationToken.None));

        Assert.Equal("L5-CIA-NCCH-BOUNDARY-001", ex.DiagnosticCode);
    }

    [Fact]
    public async Task OpenAsync_RejectsNonPrintableAsciiEntryName()
    {
        var exeFs = BuildExeFsWithRawName([(byte)'a', 0x01, (byte)'b', 0, 0, 0, 0, 0], 0, 0x10);

        var (source, layout) = await OpenNcchWithExeFsAsync(exeFs, compressExefsCode: false);
        await using var _ = source;

        var ex = await Assert.ThrowsAsync<CiaFormatException>(() =>
            ExeFsDirectory.OpenAsync(source, layout, CancellationToken.None));

        Assert.Equal("L5-CIA-NCCH-BOUNDARY-001", ex.DiagnosticCode);
    }

    [Fact]
    public async Task OpenAsync_RejectsEmptySlotWithNonZeroOffsetOrSize()
    {
        var exeFs = BuildExeFsWithRawName(new byte[8], 0x10, 0x20);

        var (source, layout) = await OpenNcchWithExeFsAsync(exeFs, compressExefsCode: false);
        await using var _ = source;

        var ex = await Assert.ThrowsAsync<CiaFormatException>(() =>
            ExeFsDirectory.OpenAsync(source, layout, CancellationToken.None));

        Assert.Equal("L5-CIA-NCCH-BOUNDARY-001", ex.DiagnosticCode);
    }

    [Fact]
    public async Task OpenAsync_RejectsPhysicalCodeBinConflictingWithDotCodeAlias()
    {
        var exeFs = BuildExeFs(
        [
            (".code", 0u, CiaFixtureBuilder.CreatePayload(16, 0x11)),
            ("code.bin", 0x20u, CiaFixtureBuilder.CreatePayload(16, 0x22)),
        ]);

        var (source, layout) = await OpenNcchWithExeFsAsync(exeFs, compressExefsCode: false);
        await using var _ = source;

        var ex = await Assert.ThrowsAsync<CiaFormatException>(() =>
            ExeFsDirectory.OpenAsync(source, layout, CancellationToken.None));

        Assert.Equal("L5-CIA-NCCH-BOUNDARY-001", ex.DiagnosticCode);
    }

    [Fact]
    public async Task OpenAsync_RejectsEncryptedNcchLayout()
    {
        var exeFs = BuildExeFs([(".code", 0u, CiaFixtureBuilder.CreatePayload(16, 0x11))]);
        var (source, layout) = await OpenNcchWithExeFsAsync(exeFs, compressExefsCode: false);
        await using var _ = source;

        var encryptedLayout = layout with { EncryptionState = NcchEncryptionState.Encrypted };
        var ex = await Assert.ThrowsAsync<CiaFormatException>(() =>
            ExeFsDirectory.OpenAsync(source, encryptedLayout, CancellationToken.None));

        Assert.Equal("L5-CIA-NCCH-ENCRYPTED-001", ex.DiagnosticCode);
    }

    [Fact]
    public async Task OpenReadAsync_ThrowsFileNotFoundForUnknownEntry()
    {
        var exeFs = BuildExeFs([(".code", 0u, CiaFixtureBuilder.CreatePayload(16, 0x11))]);
        var (source, layout) = await OpenNcchWithExeFsAsync(exeFs, compressExefsCode: false);
        await using var _ = source;

        var dir = await ExeFsDirectory.OpenAsync(source, layout, CancellationToken.None);

        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            dir.OpenReadAsync("missing", CancellationToken.None));
    }

    private async Task<(FileRandomAccessSource Source, NcchLayout Layout)> OpenNcchWithExeFsAsync(
        byte[] exeFs,
        bool compressExefsCode)
    {
        var exeFsUnits = checked((uint)((exeFs.Length + 0x1FF) / 0x200));
        var ncch = NcchVfsReaderTests.BuildNcch(
            flags5: 0x02,
            flags6: 0,
            flags7: 0x04,
            exHeaderSizeBytes: 0x400,
            compressExefsCode: compressExefsCode,
            exeFsOffsetUnits: 0x05,
            exeFsSizeUnits: exeFsUnits,
            exeFsPayload: exeFs);
        var ciaBytes = CiaFixtureBuilder.Build(
            [new CiaFixtureBuilder.ContentSpec(0, 0x00000001, 0x0000, ncch)]);
        var path = CiaFixtureBuilder.WriteTempFile(_tempDir, Guid.NewGuid().ToString("N") + ".cia", ciaBytes);
        var source = FileRandomAccessSource.Open(path);
        var catalog = await CiaContentCatalog.ReadAsync(source, path, CancellationToken.None);
        var layout = await NcchVfsReader.ReadLayoutAsync(source, catalog.Records[0], CancellationToken.None);
        return (source, layout);
    }

    private static byte[] BuildExeFsWithRawName(byte[] rawName, uint offset, uint size)
    {
        var exeFs = new byte[0x400];
        rawName.CopyTo(exeFs, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(exeFs.AsSpan(0x08, 4), offset);
        BinaryPrimitives.WriteUInt32LittleEndian(exeFs.AsSpan(0x0C, 4), size);
        return exeFs;
    }

    private static byte[] BuildExeFs(IReadOnlyList<(string Name, uint Offset, byte[] Payload)> entries)
    {
        var maxEnd = 0L;
        foreach (var (_, offset, payload) in entries)
        {
            maxEnd = Math.Max(maxEnd, checked((long)offset + payload.Length));
        }

        var totalSize = checked((int)(0x200 + ((maxEnd + 0x1FF) & ~0x1FFL)));
        var exeFs = new byte[totalSize];
        for (var i = 0; i < entries.Count; i++)
        {
            var (name, offset, payload) = entries[i];
            WriteEntryHeader(exeFs.AsSpan(i * 0x10, 0x10), name, offset, (uint)payload.Length);
            payload.CopyTo(exeFs, checked((int)(0x200 + offset)));
        }

        return exeFs;
    }

    private static void WriteEntryHeader(Span<byte> slot, string name, uint offset, uint size)
    {
        slot.Clear();
        Encoding.ASCII.GetBytes(name).CopyTo(slot[0..8]);
        BinaryPrimitives.WriteUInt32LittleEndian(slot[0x08..0x0C], offset);
        BinaryPrimitives.WriteUInt32LittleEndian(slot[0x0C..0x10], size);
    }

    private static async Task<byte[]> ReadAllAsync(ExeFsDirectory dir, string path)
    {
        await using var stream = await dir.OpenReadAsync(path, CancellationToken.None);
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms, CancellationToken.None);
        return ms.ToArray();
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
}
