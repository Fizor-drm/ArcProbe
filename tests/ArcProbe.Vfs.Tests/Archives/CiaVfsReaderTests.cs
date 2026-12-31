using System.Buffers.Binary;
using ArcProbe.Domain.Diagnostics;
using ArcProbe.Vfs.Archives;

namespace ArcProbe.Vfs.Tests.Archives;

public sealed class CiaVfsReaderTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(),
        "arcprobe-cia-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task OpenAsync_ParsesTwoNonOverlappingContentsWith64ByteAlignment()
    {
        var payload0 = CiaFixtureBuilder.CreatePayload(101, 0x10);
        var payload1 = CiaFixtureBuilder.CreatePayload(75, 0x80);
        var bytes = CiaFixtureBuilder.Build(
        [
            new CiaFixtureBuilder.ContentSpec(0, 0x0000000A, 0x0000, payload0),
            new CiaFixtureBuilder.ContentSpec(1, 0x00000002, 0x0001, payload1),
        ],
        new CiaFixtureBuilder.BuildOptions(
            CertificateChainSize: 0x13,
            TicketSize: 0x25,
            MetaSize: 0x09));
        var path = CiaFixtureBuilder.WriteTempFile(_tempDir, "valid.cia", bytes);

        Assert.True(CiaVfsReader.CanOpen(bytes.AsSpan(0, (int)CiaFixtureBuilder.CiaHeaderSize), bytes.LongLength));

        await using var reader = await CiaVfsReader.OpenAsync(path, CancellationToken.None);

        Assert.Equal(
            ["content/00000002.ncch", "content/0000000a.ncch"],
            reader.VirtualPaths);

        Assert.Equal(2, reader.Catalog.Records.Length);
        Assert.Equal(0, reader.Catalog.Records[0].ContentIndex);
        Assert.Equal(0x0000000Au, reader.Catalog.Records[0].ContentId);
        Assert.Equal(TmdEncryptionState.Unencrypted, reader.Catalog.Records[0].EncryptionState);
        Assert.Equal(0, reader.Catalog.Records[0].Offset % 64);
        Assert.Equal(payload0.LongLength, reader.Catalog.Records[0].Length);

        Assert.Equal(1, reader.Catalog.Records[1].ContentIndex);
        Assert.Equal(0x00000002u, reader.Catalog.Records[1].ContentId);
        Assert.Equal(TmdEncryptionState.Encrypted, reader.Catalog.Records[1].EncryptionState);
        Assert.Equal(0, reader.Catalog.Records[1].Offset % 64);
        Assert.True(reader.Catalog.Records[1].Offset >= reader.Catalog.Records[0].Offset + reader.Catalog.Records[0].Length);
        Assert.Equal(payload1.LongLength, reader.Catalog.Records[1].Length);

        await using var stream0 = await reader.OpenReadAsync("content/0000000a.ncch", CancellationToken.None);
        await using var stream1 = await reader.OpenReadAsync("content/00000002.ncch", CancellationToken.None);

        var read0 = new byte[payload0.Length];
        var read1 = new byte[payload1.Length];
        Assert.Equal(payload0.Length, await stream0.ReadAsync(read0, CancellationToken.None));
        Assert.Equal(payload1.Length, await stream1.ReadAsync(read1, CancellationToken.None));
        Assert.Equal(payload0, read0);
        Assert.Equal(payload1, read1);
        Assert.Equal(0, await stream0.ReadAsync(new byte[1], CancellationToken.None));
    }

    [Theory]
    [InlineData(CiaFixtureBuilder.Rsa4096SignatureType)]
    [InlineData(CiaFixtureBuilder.Rsa2048SignatureType)]
    [InlineData(CiaFixtureBuilder.EcdsaSignatureType)]
    public async Task OpenAsync_AcceptsSupportedTmdSignatureTypes(uint signatureType)
    {
        var payload = CiaFixtureBuilder.CreatePayload(96, 0x33);
        var bytes = CiaFixtureBuilder.Build(
            [new CiaFixtureBuilder.ContentSpec(0, 1, 0, payload)],
            new CiaFixtureBuilder.BuildOptions(SignatureType: signatureType));
        var path = CiaFixtureBuilder.WriteTempFile(_tempDir, $"sig-{signatureType:x8}.cia", bytes);

        await using var reader = await CiaVfsReader.OpenAsync(path, CancellationToken.None);
        Assert.Single(reader.Catalog.Records);
        Assert.False(reader.Catalog.HasOptionalCertificateChain);
        Assert.Equal(payload, await ReadAllAsync(reader, "content/00000001.ncch"));
    }

    [Fact]
    public async Task OpenAsync_AcceptsOptional0x700CertificateChainSuffixInTmd()
    {
        var payload = CiaFixtureBuilder.CreatePayload(128, 0x42);
        var bytes = CiaFixtureBuilder.Build(
            [new CiaFixtureBuilder.ContentSpec(0, 0x100, 0, payload)],
            new CiaFixtureBuilder.BuildOptions(AppendOptionalCertificateChain: true));
        var path = CiaFixtureBuilder.WriteTempFile(_tempDir, "tmd-cert-suffix.cia", bytes);

        await using var reader = await CiaVfsReader.OpenAsync(path, CancellationToken.None);
        Assert.True(reader.Catalog.HasOptionalCertificateChain);
        Assert.Equal(payload, await ReadAllAsync(reader, "content/00000100.ncch"));
    }

    [Fact]
    public async Task OpenAsync_InterpretsContentIndexBitmapMsbFirstAndSkipsAbsentTmdChunks()
    {
        var payload0 = CiaFixtureBuilder.CreatePayload(64, 0x11);
        var absentPayload1 = CiaFixtureBuilder.CreatePayload(64, 0x22);
        var payload2 = CiaFixtureBuilder.CreatePayload(80, 0x33);
        var payload15 = CiaFixtureBuilder.CreatePayload(48, 0x44);

        // Bitmap byte[0] = 0xA0 (indices 0 and 2), byte[1] = 0x01 (index 15).
        var bytes = CiaFixtureBuilder.Build(
        [
            new CiaFixtureBuilder.ContentSpec(15, 0x0000000F, 0, payload15),
            new CiaFixtureBuilder.ContentSpec(1, 0x00000099, 0, absentPayload1, PresentInBitmap: false),
            new CiaFixtureBuilder.ContentSpec(2, 0x00000002, 0, payload2),
            new CiaFixtureBuilder.ContentSpec(0, 0x00000000, 0, payload0),
        ]);

        Assert.Equal(0xA0, bytes[0x20]);
        Assert.Equal(0x01, bytes[0x21]);

        var path = CiaFixtureBuilder.WriteTempFile(_tempDir, "sparse-bitmap.cia", bytes);
        await using var reader = await CiaVfsReader.OpenAsync(path, CancellationToken.None);

        Assert.Equal(4, reader.Catalog.TotalTmdContentCount);
        Assert.Equal(
            [0, 2, 15],
            reader.Catalog.Records.Select(static r => r.ContentIndex).ToArray());
        Assert.Equal(
            ["content/00000000.ncch", "content/00000002.ncch", "content/0000000f.ncch"],
            reader.VirtualPaths);
        Assert.Equal(payload0, await ReadAllAsync(reader, "content/00000000.ncch"));
        Assert.Equal(payload2, await ReadAllAsync(reader, "content/00000002.ncch"));
        Assert.Equal(payload15, await ReadAllAsync(reader, "content/0000000f.ncch"));
    }

    [Fact]
    public async Task OpenAsync_RejectsDuplicateContentIdsAndDuplicateContentIndices()
    {
        var payload = CiaFixtureBuilder.CreatePayload(64, 0x10);
        var dupIdBytes = CiaFixtureBuilder.Build(
        [
            new CiaFixtureBuilder.ContentSpec(0, 0x00000005, 0, payload),
            new CiaFixtureBuilder.ContentSpec(1, 0x00000005, 0, payload),
        ]);
        var dupIdPath = CiaFixtureBuilder.WriteTempFile(_tempDir, "dup-id.cia", dupIdBytes);

        var dupIdEx = await Assert.ThrowsAsync<CiaFormatException>(() =>
            CiaVfsReader.OpenAsync(dupIdPath, CancellationToken.None));
        Assert.Equal(CiaFormatException.ContentDiagnosticCode, dupIdEx.DiagnosticCode);

        var dupIndexBytes = CiaFixtureBuilder.Build(
        [
            new CiaFixtureBuilder.ContentSpec(0, 0x00000005, 0, payload),
            new CiaFixtureBuilder.ContentSpec(0, 0x00000006, 0, payload),
        ]);
        var dupIndexPath = CiaFixtureBuilder.WriteTempFile(_tempDir, "dup-index.cia", dupIndexBytes);

        var dupIndexEx = await Assert.ThrowsAsync<CiaFormatException>(() =>
            CiaVfsReader.OpenAsync(dupIndexPath, CancellationToken.None));
        Assert.Equal(CiaFormatException.ContentDiagnosticCode, dupIndexEx.DiagnosticCode);
    }

    [Fact]
    public async Task OpenAsync_RejectsBitmapIndexMissingFromTmdAndUnsupportedSignatureAndTruncatedTmd()
    {
        var payload = CiaFixtureBuilder.CreatePayload(64, 0x10);

        var missingBitmapBytes = CiaFixtureBuilder.Build(
            [new CiaFixtureBuilder.ContentSpec(0, 1, 0, payload)],
            new CiaFixtureBuilder.BuildOptions(ExtraBitmapIndices: [3]));
        var missingBitmapPath = CiaFixtureBuilder.WriteTempFile(_tempDir, "missing-tmd.cia", missingBitmapBytes);
        var missingEx = await Assert.ThrowsAsync<CiaFormatException>(() =>
            CiaVfsReader.OpenAsync(missingBitmapPath, CancellationToken.None));
        Assert.Equal(CiaFormatException.ContentDiagnosticCode, missingEx.DiagnosticCode);

        var badSigBytes = CiaFixtureBuilder.Build(
            [new CiaFixtureBuilder.ContentSpec(0, 1, 0, payload)],
            new CiaFixtureBuilder.BuildOptions(SignatureType: 0x00010099));
        var badSigPath = CiaFixtureBuilder.WriteTempFile(_tempDir, "bad-sig.cia", badSigBytes);
        var badSigEx = await Assert.ThrowsAsync<CiaFormatException>(() =>
            CiaVfsReader.OpenAsync(badSigPath, CancellationToken.None));
        Assert.Equal(CiaFormatException.ContentDiagnosticCode, badSigEx.DiagnosticCode);

        var truncatedTmdBytes = CiaFixtureBuilder.Build(
            [new CiaFixtureBuilder.ContentSpec(0, 1, 0, payload)],
            new CiaFixtureBuilder.BuildOptions(TruncateTmdByBytes: 1));
        var truncatedTmdPath = CiaFixtureBuilder.WriteTempFile(_tempDir, "short-tmd.cia", truncatedTmdBytes);
        var truncatedTmdEx = await Assert.ThrowsAsync<CiaFormatException>(() =>
            CiaVfsReader.OpenAsync(truncatedTmdPath, CancellationToken.None));
        Assert.Equal(CiaFormatException.ContentDiagnosticCode, truncatedTmdEx.DiagnosticCode);
    }

    [Fact]
    public async Task OpenAsync_RejectsMalformedHeadersWithHeaderDiagnosticCode()
    {
        var shortPath = CiaFixtureBuilder.WriteTempFile(_tempDir, "short.cia", new byte[0x100]);
        Assert.False(CiaVfsReader.CanOpen(new byte[0x100], 0x100));
        var shortEx = await Assert.ThrowsAsync<CiaFormatException>(() =>
            CiaVfsReader.OpenAsync(shortPath, CancellationToken.None));
        Assert.Equal(CiaFormatException.HeaderDiagnosticCode, shortEx.DiagnosticCode);

        var payload = CiaFixtureBuilder.CreatePayload(64, 0x01);

        var badHeaderSizeBytes = CiaFixtureBuilder.Build(
            [new CiaFixtureBuilder.ContentSpec(0, 1, 0, payload)],
            new CiaFixtureBuilder.BuildOptions(HeaderSize: 0x2000));
        Assert.False(CiaVfsReader.CanOpen(badHeaderSizeBytes.AsSpan(0, 0x2020), badHeaderSizeBytes.LongLength));
        var badHeaderSizePath = CiaFixtureBuilder.WriteTempFile(_tempDir, "bad-size.cia", badHeaderSizeBytes);
        var badHeaderSizeEx = await Assert.ThrowsAsync<CiaFormatException>(() =>
            CiaVfsReader.OpenAsync(badHeaderSizePath, CancellationToken.None));
        Assert.Equal(CiaFormatException.HeaderDiagnosticCode, badHeaderSizeEx.DiagnosticCode);

        var badTypeBytes = CiaFixtureBuilder.Build(
            [new CiaFixtureBuilder.ContentSpec(0, 1, 0, payload)],
            new CiaFixtureBuilder.BuildOptions(Type: 1));
        Assert.False(CiaVfsReader.CanOpen(badTypeBytes.AsSpan(0, 0x2020), badTypeBytes.LongLength));
        var badTypePath = CiaFixtureBuilder.WriteTempFile(_tempDir, "bad-type.cia", badTypeBytes);
        var badTypeEx = await Assert.ThrowsAsync<CiaFormatException>(() =>
            CiaVfsReader.OpenAsync(badTypePath, CancellationToken.None));
        Assert.Equal(CiaFormatException.HeaderDiagnosticCode, badTypeEx.DiagnosticCode);

        var zeroContentBytes = CiaFixtureBuilder.Build(
            [new CiaFixtureBuilder.ContentSpec(0, 1, 0, payload)],
            new CiaFixtureBuilder.BuildOptions(OverrideHeaderContentSize: 0));
        Assert.False(CiaVfsReader.CanOpen(zeroContentBytes.AsSpan(0, 0x2020), zeroContentBytes.LongLength));
        var zeroContentPath = CiaFixtureBuilder.WriteTempFile(_tempDir, "zero-content.cia", zeroContentBytes);
        var zeroContentEx = await Assert.ThrowsAsync<CiaFormatException>(() =>
            CiaVfsReader.OpenAsync(zeroContentPath, CancellationToken.None));
        Assert.Equal(CiaFormatException.HeaderDiagnosticCode, zeroContentEx.DiagnosticCode);
    }

    [Fact]
    public async Task OpenAsync_RejectsOverflowAndTruncatedBoundsWithBoundaryDiagnosticCode()
    {
        var payload = CiaFixtureBuilder.CreatePayload(64, 0x07);

        var overflowHeader = CiaFixtureBuilder.Build(
            [new CiaFixtureBuilder.ContentSpec(0, 1, 0, payload)],
            new CiaFixtureBuilder.BuildOptions(OverrideHeaderContentSize: ulong.MaxValue));
        Assert.False(CiaVfsReader.CanOpen(overflowHeader.AsSpan(0, 0x2020), overflowHeader.LongLength));
        var overflowPath = CiaFixtureBuilder.WriteTempFile(_tempDir, "overflow.cia", overflowHeader);
        var overflowEx = await Assert.ThrowsAsync<CiaFormatException>(() =>
            CiaVfsReader.OpenAsync(overflowPath, CancellationToken.None));
        Assert.Equal(CiaFormatException.BoundaryDiagnosticCode, overflowEx.DiagnosticCode);

        var truncatedFile = CiaFixtureBuilder.Build(
            [new CiaFixtureBuilder.ContentSpec(0, 1, 0, payload)],
            new CiaFixtureBuilder.BuildOptions(TruncateFileByBytes: 1));
        Assert.False(CiaVfsReader.CanOpen(truncatedFile.AsSpan(0, 0x2020), truncatedFile.LongLength));
        var truncatedPath = CiaFixtureBuilder.WriteTempFile(_tempDir, "truncated.cia", truncatedFile);
        var truncatedEx = await Assert.ThrowsAsync<CiaFormatException>(() =>
            CiaVfsReader.OpenAsync(truncatedPath, CancellationToken.None));
        Assert.Equal(CiaFormatException.BoundaryDiagnosticCode, truncatedEx.DiagnosticCode);

        var oversizedRecord = CiaFixtureBuilder.Build(
            [new CiaFixtureBuilder.ContentSpec(0, 1, 0, payload, OverrideTmdContentSize: 128)]);
        var oversizedPath = CiaFixtureBuilder.WriteTempFile(_tempDir, "oversized-record.cia", oversizedRecord);
        var oversizedEx = await Assert.ThrowsAsync<CiaFormatException>(() =>
            CiaVfsReader.OpenAsync(oversizedPath, CancellationToken.None));
        Assert.Equal(CiaFormatException.BoundaryDiagnosticCode, oversizedEx.DiagnosticCode);

        var certOverflow = CiaFixtureBuilder.Build([new CiaFixtureBuilder.ContentSpec(0, 1, 0, payload)]);
        BinaryPrimitives.WriteUInt32LittleEndian(certOverflow.AsSpan(0x08, 4), uint.MaxValue);
        BinaryPrimitives.WriteUInt64LittleEndian(certOverflow.AsSpan(0x18, 8), long.MaxValue);
        Assert.False(CiaVfsReader.CanOpen(certOverflow.AsSpan(0, 0x2020), certOverflow.LongLength));
    }

    [Fact]
    public async Task OpenAsync_DoesNotExposeMetadataRegionsAndRejectsInvalidPaths()
    {
        var payload = CiaFixtureBuilder.CreatePayload(64, 0x51);
        var bytes = CiaFixtureBuilder.Build([new CiaFixtureBuilder.ContentSpec(0, 0xABCD, 0, payload)]);
        var path = CiaFixtureBuilder.WriteTempFile(_tempDir, "paths.cia", bytes);

        await using var reader = await CiaVfsReader.OpenAsync(path, CancellationToken.None);
        Assert.DoesNotContain(reader.VirtualPaths, static p => p.Contains("cert", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(reader.VirtualPaths, static p => p.Contains("ticket", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(reader.VirtualPaths, static p => p.Contains("tmd", StringComparison.OrdinalIgnoreCase));

        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            reader.OpenReadAsync("cert", CancellationToken.None));
        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            reader.OpenReadAsync("content/../0000abcd.ncch", CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            reader.OpenReadAsync(" ", CancellationToken.None));
    }

    [Fact]
    public async Task OpenAsync_SupportsCancellationAndExceptionToDiagnostic()
    {
        var payload = CiaFixtureBuilder.CreatePayload(64, 0x77);
        var bytes = CiaFixtureBuilder.Build([new CiaFixtureBuilder.ContentSpec(0, 1, 0, payload)]);
        var path = CiaFixtureBuilder.WriteTempFile(_tempDir, "cancel.cia", bytes);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CiaVfsReader.OpenAsync(path, cts.Token));

        var ex = new CiaFormatException(
            CiaFormatException.HeaderDiagnosticCode,
            "test.cia@0x0",
            "HeaderSize == 0x2020",
            "HeaderSize == 0x10");
        Assert.Equal("L5-CIA-HEADER-001", ex.DiagnosticCode);
        Assert.Equal("test.cia@0x0", ex.Location);
        Assert.Equal("HeaderSize == 0x2020", ex.Expected);
        Assert.Equal("HeaderSize == 0x10", ex.Actual);

        var diagnostic = ex.ToDiagnostic();
        Assert.Equal("L5-CIA-HEADER-001", diagnostic.Code);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal("test.cia@0x0", diagnostic.Location);
    }

    private static async Task<byte[]> ReadAllAsync(CiaVfsReader reader, string path)
    {
        await using var stream = await reader.OpenReadAsync(path, CancellationToken.None);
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
