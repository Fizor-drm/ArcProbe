using System.Buffers.Binary;
using System.Text;
using ArcProbe.Domain.Diagnostics;
using ArcProbe.Vfs.Archives;

namespace ArcProbe.Vfs.Tests.Archives;

public sealed class NcchVfsReaderTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(),
        "arcprobe-ncch-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task ReadLayoutAsync_ParsesDecryptedExecutableNcchWithCompressExefsOff()
    {
        var ncch = BuildNcch(
            flags5: 0x02,
            flags6: 0,
            flags7: 0x04,
            exHeaderSizeBytes: 0x400,
            compressExefsCode: false,
            exeFsOffsetUnits: 0x05,
            exeFsSizeUnits: 0x02,
            romFsOffsetUnits: 0x08,
            romFsSizeUnits: 0x04);
        var (source, record) = OpenSingleContentCia(ncch, tmdContentType: 0x0000);
        await using var _ = source;

        var layout = await NcchVfsReader.ReadLayoutAsync(source, record, CancellationToken.None);

        Assert.Equal(record.Offset, layout.ContentOffset);
        Assert.Equal(record.Length, layout.ContentLength);
        Assert.Equal(0x05L * 0x200L, layout.ExeFsOffset);
        Assert.Equal(0x02L * 0x200L, layout.ExeFsLength);
        Assert.Equal(0x08L * 0x200L, layout.RomFsOffset);
        Assert.Equal(0x04L * 0x200L, layout.RomFsLength);
        Assert.Equal(NcchKind.Executable, layout.Kind);
        Assert.Equal(NcchEncryptionState.Decrypted, layout.EncryptionState);
        Assert.False(layout.CompressExefsCode);
        Assert.Empty(layout.Warnings);
    }

    [Fact]
    public async Task ReadLayoutAsync_ReadsExHeaderCompressExefsCodeFlag()
    {
        var ncch = BuildNcch(
            flags5: 0x02,
            flags6: 0,
            flags7: 0x04,
            exHeaderSizeBytes: 0x400,
            compressExefsCode: true,
            exeFsOffsetUnits: 0x05,
            exeFsSizeUnits: 0x02);
        var (source, record) = OpenSingleContentCia(ncch, tmdContentType: 0x0000);
        await using var _ = source;

        var layout = await NcchVfsReader.ReadLayoutAsync(source, record, CancellationToken.None);

        Assert.True(layout.CompressExefsCode);
        Assert.Equal(NcchEncryptionState.Decrypted, layout.EncryptionState);
    }

    [Fact]
    public async Task ReadLayoutAsync_PrefersNoCryptoOverEncryptedTmdFlagAndEmitsWarning()
    {
        var ncch = BuildNcch(
            flags5: 0x02,
            flags6: 0,
            flags7: 0x04,
            exHeaderSizeBytes: 0x400,
            compressExefsCode: false,
            exeFsOffsetUnits: 0x05,
            exeFsSizeUnits: 0x02);
        var (source, record) = OpenSingleContentCia(ncch, tmdContentType: 0x0001);
        await using var _ = source;

        var layout = await NcchVfsReader.ReadLayoutAsync(source, record, CancellationToken.None);

        Assert.Equal(NcchEncryptionState.Decrypted, layout.EncryptionState);
        var warning = Assert.Single(layout.Warnings);
        Assert.Equal("L5-CIA-CONTENT-002", warning.Code);
        Assert.Equal(DiagnosticSeverity.Warning, warning.Severity);
    }

    [Fact]
    public async Task ReadLayoutAsync_RejectsMissingMagicWithEncryptedTmdAsEncrypted()
    {
        var payload = CiaFixtureBuilder.CreatePayload(0x400, 0x77);
        var (source, record) = OpenSingleContentCia(payload, tmdContentType: 0x0001);
        await using var _ = source;

        var ex = await Assert.ThrowsAsync<CiaFormatException>(() =>
            NcchVfsReader.ReadLayoutAsync(source, record, CancellationToken.None));

        Assert.Equal("L5-CIA-NCCH-ENCRYPTED-001", ex.DiagnosticCode);
    }

    [Fact]
    public async Task ReadLayoutAsync_RejectsMissingMagicWithUnencryptedTmdAsUnsupported()
    {
        var payload = CiaFixtureBuilder.CreatePayload(0x400, 0x55);
        var (source, record) = OpenSingleContentCia(payload, tmdContentType: 0x0000);
        await using var _ = source;

        var ex = await Assert.ThrowsAsync<CiaFormatException>(() =>
            NcchVfsReader.ReadLayoutAsync(source, record, CancellationToken.None));

        Assert.Equal("L5-CIA-NCCH-UNSUPPORTED-001", ex.DiagnosticCode);
    }

    [Theory]
    [InlineData((ushort)0x0000)]
    [InlineData((ushort)0x0001)]
    public async Task ReadLayoutAsync_RejectsNcchWithMagicWhenNoCryptoBitIsClear(ushort tmdContentType)
    {
        var ncch = BuildNcch(flags5: 0x02, flags6: 0, flags7: 0x00, exHeaderSizeBytes: 0x400);
        var (source, record) = OpenSingleContentCia(ncch, tmdContentType);
        await using var _ = source;

        var ex = await Assert.ThrowsAsync<CiaFormatException>(() =>
            NcchVfsReader.ReadLayoutAsync(source, record, CancellationToken.None));

        Assert.Equal("L5-CIA-NCCH-ENCRYPTED-001", ex.DiagnosticCode);
    }

    [Theory]
    [InlineData((byte)0, 0x200L)]
    [InlineData((byte)1, 0x400L)]
    [InlineData((byte)2, 0x800L)]
    [InlineData((byte)3, 0x1000L)]
    public async Task ReadLayoutAsync_ComputesMediaUnitFromFlags6(byte flags6, long expectedMediaUnit)
    {
        var ncch = BuildNcch(
            flags5: 0x01,
            flags6: flags6,
            flags7: 0x04,
            exHeaderSizeBytes: 0,
            exeFsOffsetUnits: 0,
            exeFsSizeUnits: 0,
            romFsOffsetUnits: 1,
            romFsSizeUnits: 2);
        var (source, record) = OpenSingleContentCia(ncch, tmdContentType: 0x0000);
        await using var _ = source;

        var layout = await NcchVfsReader.ReadLayoutAsync(source, record, CancellationToken.None);

        Assert.Equal(expectedMediaUnit, layout.RomFsOffset);
        Assert.Equal(expectedMediaUnit * 2, layout.RomFsLength);
        Assert.Equal(NcchKind.Data, layout.Kind);
    }

    [Theory]
    [InlineData((byte)32)]
    [InlineData((byte)54)]
    [InlineData((byte)63)]
    [InlineData((byte)255)]
    public async Task ReadLayoutAsync_RejectsOutOfRangeFlags6Shift(byte flags6)
    {
        var ncch = BuildNcch(flags5: 0x02, flags6: 0, flags7: 0x04, exHeaderSizeBytes: 0);
        ncch[0x18E] = flags6;
        var (source, record) = OpenSingleContentCia(ncch, tmdContentType: 0x0000);
        await using var _ = source;

        var ex = await Assert.ThrowsAsync<CiaFormatException>(() =>
            NcchVfsReader.ReadLayoutAsync(source, record, CancellationToken.None));

        Assert.Equal("L5-CIA-NCCH-BOUNDARY-001", ex.DiagnosticCode);
    }

    [Fact]
    public async Task ReadLayoutAsync_RejectsOverlappingSections()
    {
        var ncch = BuildNcch(
            flags5: 0x02,
            flags6: 0,
            flags7: 0x04,
            exHeaderSizeBytes: 0x400,
            exeFsOffsetUnits: 0x04,
            exeFsSizeUnits: 0x04,
            romFsOffsetUnits: 0x06,
            romFsSizeUnits: 0x02);
        var (source, record) = OpenSingleContentCia(ncch, tmdContentType: 0x0000);
        await using var _ = source;

        var ex = await Assert.ThrowsAsync<CiaFormatException>(() =>
            NcchVfsReader.ReadLayoutAsync(source, record, CancellationToken.None));

        Assert.Equal("L5-CIA-NCCH-BOUNDARY-001", ex.DiagnosticCode);
    }

    [Fact]
    public async Task ReadLayoutAsync_RejectsPlainRegionOverlappingExeFs()
    {
        var ncch = BuildNcch(
            flags5: 0x02,
            flags6: 0,
            flags7: 0x04,
            exHeaderSizeBytes: 0x400,
            exeFsOffsetUnits: 0x05,
            exeFsSizeUnits: 0x02);
        BinaryPrimitives.WriteUInt32LittleEndian(ncch.AsSpan(0x190, 4), 0x04);
        BinaryPrimitives.WriteUInt32LittleEndian(ncch.AsSpan(0x194, 4), 0x02);
        var (source, record) = OpenSingleContentCia(ncch, tmdContentType: 0x0000);
        await using var _ = source;

        var ex = await Assert.ThrowsAsync<CiaFormatException>(() =>
            NcchVfsReader.ReadLayoutAsync(source, record, CancellationToken.None));

        Assert.Equal("L5-CIA-NCCH-BOUNDARY-001", ex.DiagnosticCode);
    }

    [Fact]
    public async Task ReadLayoutAsync_RejectsSectionPastContentEnd()
    {
        var ncch = BuildNcch(
            flags5: 0x02,
            flags6: 0,
            flags7: 0x04,
            exHeaderSizeBytes: 0x400,
            exeFsOffsetUnits: 0x05,
            exeFsSizeUnits: 0x02);
        BinaryPrimitives.WriteUInt32LittleEndian(ncch.AsSpan(0x1A4, 4), 0x80);
        var (source, record) = OpenSingleContentCia(ncch, tmdContentType: 0x0000);
        await using var _ = source;

        var ex = await Assert.ThrowsAsync<CiaFormatException>(() =>
            NcchVfsReader.ReadLayoutAsync(source, record, CancellationToken.None));

        Assert.Equal("L5-CIA-NCCH-BOUNDARY-001", ex.DiagnosticCode);
    }

    [Fact]
    public async Task ReadLayoutAsync_RejectsHashRegionExceedingExeFsLength()
    {
        var ncch = BuildNcch(
            flags5: 0x02,
            flags6: 0,
            flags7: 0x04,
            exHeaderSizeBytes: 0x400,
            exeFsOffsetUnits: 0x05,
            exeFsSizeUnits: 0x02);
        BinaryPrimitives.WriteUInt32LittleEndian(ncch.AsSpan(0x1A8, 4), 0x03);
        var (source, record) = OpenSingleContentCia(ncch, tmdContentType: 0x0000);
        await using var _ = source;

        var ex = await Assert.ThrowsAsync<CiaFormatException>(() =>
            NcchVfsReader.ReadLayoutAsync(source, record, CancellationToken.None));

        Assert.Equal("L5-CIA-NCCH-BOUNDARY-001", ex.DiagnosticCode);
    }

    [Fact]
    public async Task ReadLayoutAsync_RejectsHashRegionExceedingRomFsLength()
    {
        var ncch = BuildNcch(
            flags5: 0x01,
            flags6: 0,
            flags7: 0x04,
            exHeaderSizeBytes: 0,
            romFsOffsetUnits: 0x01,
            romFsSizeUnits: 0x02);
        BinaryPrimitives.WriteUInt32LittleEndian(ncch.AsSpan(0x1B8, 4), 0x03);
        var (source, record) = OpenSingleContentCia(ncch, tmdContentType: 0x0000);
        await using var _ = source;

        var ex = await Assert.ThrowsAsync<CiaFormatException>(() =>
            NcchVfsReader.ReadLayoutAsync(source, record, CancellationToken.None));

        Assert.Equal("L5-CIA-NCCH-BOUNDARY-001", ex.DiagnosticCode);
    }

    [Fact]
    public async Task ReadLayoutAsync_UsesDecodedHeaderContentSizeAsSectionBoundaryWhenSmallerThanTmdLength()
    {
        // Build an NCCH payload of 0x1000 bytes (TMD length), but set NCCH header ContentSize to 6 units (0x0C00 bytes).
        // ExeFS [0x0A00, 0x0E00) stays inside TMD length 0x1000, yet exceeds decoded NCCH ContentSize 0x0C00.
        var ncch = BuildNcch(
            flags5: 0x02,
            flags6: 0,
            flags7: 0x04,
            exHeaderSizeBytes: 0x400,
            exeFsOffsetUnits: 0x05,
            exeFsSizeUnits: 0x02);
        var padded = new byte[0x1000];
        ncch.CopyTo(padded, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(padded.AsSpan(0x104, 4), 6);

        var (source, record) = OpenSingleContentCia(padded, tmdContentType: 0x0000);
        await using var _ = source;

        var ex = await Assert.ThrowsAsync<CiaFormatException>(() =>
            NcchVfsReader.ReadLayoutAsync(source, record, CancellationToken.None));

        Assert.Equal("L5-CIA-NCCH-BOUNDARY-001", ex.DiagnosticCode);
    }

    [Fact]
    public async Task ReadLayoutAsync_RejectsExHeaderExceedingDecodedHeaderContentSizeWhenSmallerThanTmdLength()
    {
        var ncch = BuildNcch(
            flags5: 0x02,
            flags6: 0,
            flags7: 0x04,
            exHeaderSizeBytes: 0x400);
        var padded = new byte[0x1000];
        ncch.CopyTo(padded, 0);
        // Header ContentSize = 2 units (0x400 bytes) leaves only 0x200 bytes for ExHeader, less than 0x400.
        BinaryPrimitives.WriteUInt32LittleEndian(padded.AsSpan(0x104, 4), 2);

        var (source, record) = OpenSingleContentCia(padded, tmdContentType: 0x0000);
        await using var _ = source;

        var ex = await Assert.ThrowsAsync<CiaFormatException>(() =>
            NcchVfsReader.ReadLayoutAsync(source, record, CancellationToken.None));

        Assert.Equal("L5-CIA-NCCH-BOUNDARY-001", ex.DiagnosticCode);
    }

    [Fact]
    public async Task ReadLayoutAsync_ReturnsDecodedHeaderContentSizeAsLayoutContentLength()
    {
        var ncch = BuildNcch(
            flags5: 0x02,
            flags6: 0,
            flags7: 0x04,
            exHeaderSizeBytes: 0x400,
            exeFsOffsetUnits: 0x05,
            exeFsSizeUnits: 0x02);
        var padded = new byte[0x1200];
        ncch.CopyTo(padded, 0);
        var headerContentSize = BinaryPrimitives.ReadUInt32LittleEndian(ncch.AsSpan(0x104, 4)) * 0x200L;

        var (source, record) = OpenSingleContentCia(padded, tmdContentType: 0x0000);
        await using var _ = source;

        var layout = await NcchVfsReader.ReadLayoutAsync(source, record, CancellationToken.None);

        Assert.True(headerContentSize < record.Length);
        Assert.Equal(headerContentSize, layout.ContentLength);
    }

    [Fact]
    public async Task ReadLayoutAsync_RejectsHeaderContentSizeExceedingRecordLength()
    {
        var ncch = BuildNcch(flags5: 0x01, flags6: 0, flags7: 0x04, exHeaderSizeBytes: 0);
        BinaryPrimitives.WriteUInt32LittleEndian(ncch.AsSpan(0x104, 4), 99);
        var (source, record) = OpenSingleContentCia(ncch, tmdContentType: 0x0000);
        await using var _ = source;

        var ex = await Assert.ThrowsAsync<CiaFormatException>(() =>
            NcchVfsReader.ReadLayoutAsync(source, record, CancellationToken.None));

        Assert.Equal("L5-CIA-NCCH-BOUNDARY-001", ex.DiagnosticCode);
    }

    [Fact]
    public async Task ReadLayoutAsync_RejectsExHeaderPastContentEnd()
    {
        var ncch = new byte[0x400];
        Encoding.ASCII.GetBytes("NCCH").CopyTo(ncch, 0x100);
        BinaryPrimitives.WriteUInt32LittleEndian(ncch.AsSpan(0x104, 4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(ncch.AsSpan(0x180, 4), 0x400);
        ncch[0x18D] = 0x02;
        ncch[0x18E] = 0x00;
        ncch[0x18F] = 0x04;
        var (source, record) = OpenSingleContentCia(ncch, tmdContentType: 0x0000);
        await using var _ = source;

        var ex = await Assert.ThrowsAsync<CiaFormatException>(() =>
            NcchVfsReader.ReadLayoutAsync(source, record, CancellationToken.None));

        Assert.Equal("L5-CIA-NCCH-BOUNDARY-001", ex.DiagnosticCode);
    }

    [Fact]
    public async Task ReadLayoutAsync_RejectsTruncatedExHeaderTooSmallForSciFlags()
    {
        var ncch = BuildNcch(flags5: 0x02, flags6: 0, flags7: 0x04, exHeaderSizeBytes: 0x0D);
        var (source, record) = OpenSingleContentCia(ncch, tmdContentType: 0x0000);
        await using var _ = source;

        var ex = await Assert.ThrowsAsync<CiaFormatException>(() =>
            NcchVfsReader.ReadLayoutAsync(source, record, CancellationToken.None));

        Assert.Equal("L5-CIA-NCCH-BOUNDARY-001", ex.DiagnosticCode);
    }

    [Fact]
    public async Task ReadLayoutAsync_RejectsTruncatedNcchHeader()
    {
        var shortPayload = new byte[0x1FF];
        var (source, record) = OpenSingleContentCia(shortPayload, tmdContentType: 0x0000);
        await using var _ = source;

        var ex = await Assert.ThrowsAsync<CiaFormatException>(() =>
            NcchVfsReader.ReadLayoutAsync(source, record, CancellationToken.None));

        Assert.Equal("L5-CIA-NCCH-BOUNDARY-001", ex.DiagnosticCode);
    }

    [Fact]
    public async Task ReadLayoutAsync_ClassifiesUpdateKind()
    {
        var ncch = BuildNcch(
            flags5: 0x04,
            flags6: 0,
            flags7: 0x04,
            exHeaderSizeBytes: 0,
            romFsOffsetUnits: 1,
            romFsSizeUnits: 1);
        var (source, record) = OpenSingleContentCia(ncch, tmdContentType: 0x0000);
        await using var _ = source;

        var layout = await NcchVfsReader.ReadLayoutAsync(source, record, CancellationToken.None);

        Assert.Equal(NcchKind.Update, layout.Kind);
    }

    private (FileRandomAccessSource Source, CiaContentRecord Record) OpenSingleContentCia(
        byte[] ncchPayload,
        ushort tmdContentType)
    {
        var ciaBytes = CiaFixtureBuilder.Build(
            [new CiaFixtureBuilder.ContentSpec(0, 0x00000001, tmdContentType, ncchPayload)]);
        var path = CiaFixtureBuilder.WriteTempFile(_tempDir, Guid.NewGuid().ToString("N") + ".cia", ciaBytes);
        var source = FileRandomAccessSource.Open(path);
        var catalog = CiaContentCatalog.ReadAsync(source, path, CancellationToken.None)
            .GetAwaiter()
            .GetResult();
        return (source, catalog.Records[0]);
    }

    internal static byte[] BuildNcch(
        byte flags5,
        byte flags6,
        byte flags7,
        uint exHeaderSizeBytes,
        bool compressExefsCode = false,
        uint exeFsOffsetUnits = 0,
        uint exeFsSizeUnits = 0,
        uint romFsOffsetUnits = 0,
        uint romFsSizeUnits = 0,
        byte[]? exeFsPayload = null)
    {
        var mediaUnit = flags6 > 31 ? 0x200L : checked(0x200L * (1L << flags6));
        var endBytes = 0x200L;
        if (exHeaderSizeBytes > 0)
        {
            endBytes = Math.Max(endBytes, checked(0x200L + exHeaderSizeBytes));
        }

        if (exeFsSizeUnits > 0)
        {
            endBytes = Math.Max(endBytes, checked((exeFsOffsetUnits + exeFsSizeUnits) * mediaUnit));
        }

        if (romFsSizeUnits > 0)
        {
            endBytes = Math.Max(endBytes, checked((romFsOffsetUnits + romFsSizeUnits) * mediaUnit));
        }

        var contentUnits = (endBytes + mediaUnit - 1) / mediaUnit;
        var totalBytes = checked((int)(contentUnits * mediaUnit));
        var ncch = new byte[totalBytes];

        Encoding.ASCII.GetBytes("NCCH").CopyTo(ncch, 0x100);
        BinaryPrimitives.WriteUInt32LittleEndian(ncch.AsSpan(0x104, 4), checked((uint)contentUnits));
        BinaryPrimitives.WriteUInt32LittleEndian(ncch.AsSpan(0x180, 4), exHeaderSizeBytes);
        ncch[0x18D] = flags5;
        ncch[0x18E] = flags6;
        ncch[0x18F] = flags7;

        BinaryPrimitives.WriteUInt32LittleEndian(ncch.AsSpan(0x1A0, 4), exeFsOffsetUnits);
        BinaryPrimitives.WriteUInt32LittleEndian(ncch.AsSpan(0x1A4, 4), exeFsSizeUnits);
        BinaryPrimitives.WriteUInt32LittleEndian(ncch.AsSpan(0x1B0, 4), romFsOffsetUnits);
        BinaryPrimitives.WriteUInt32LittleEndian(ncch.AsSpan(0x1B4, 4), romFsSizeUnits);

        if (exHeaderSizeBytes >= 0x0E)
        {
            ncch[0x200 + 0x0D] = compressExefsCode ? (byte)0x01 : (byte)0x00;
        }

        if (exeFsPayload is not null && exeFsSizeUnits > 0)
        {
            var exeFsOffset = checked((int)(exeFsOffsetUnits * mediaUnit));
            exeFsPayload.CopyTo(ncch, exeFsOffset);
        }

        return ncch;
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
}
