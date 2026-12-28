using System.Buffers.Binary;
using ArcProbe.Domain.Diagnostics;
using ArcProbe.Domain.Identifiers;
using ArcProbe.Domain.Schema;
using ArcProbe.Domain.Ui;
using ArcProbe.Inspectors.Anmc;
using ArcProbe.Tests.Synthetic.Anmc;

namespace ArcProbe.Inspectors.Tests.Anmc;

public sealed class AnmcUiInspectorTests : IDisposable
{
    private const uint KnownTextureCrc32 = 0x1234ABCD;
    private const uint UnknownTextureCrc32 = 0x0000BCDE;
    private readonly string _schemaDirectory = Path.Combine(
        Path.GetTempPath(),
        "arcprobe-inspectors-tests",
        Guid.NewGuid().ToString("N"));

    public AnmcUiInspectorTests()
    {
        Directory.CreateDirectory(_schemaDirectory);
    }

    [Fact]
    public async Task InspectAsyncResolvesTextureNamesAndNormalizesUvCoordinates()
    {
        var bytes = new SyntheticAnmcBuilder(sourceWidth: 400, sourceHeight: 200)
            .AddLayoutReference(
                KnownTextureCrc32,
                minU: 50,
                minV: 20,
                maxU: 150,
                maxV: 70,
                cellX: 20,
                cellY: 21,
                slotIndex: 7)
            .AddLayoutReference(
                UnknownTextureCrc32,
                minU: 200,
                minV: 100,
                maxU: 400,
                maxV: 200,
                cellX: 0,
                cellY: 2,
                slotIndex: 11)
            .Build();
        var registry = await LoadRegistryAsync();

        var result = await InspectAsync(bytes, registry);

        Assert.Equal(2, result.Count);
        Assert.Equal(result.References, result);
        var unknown = result[0];
        Assert.Equal(UnknownTextureCrc32, unknown.TextureCrc32.Value);
        Assert.Equal("0x0000BCDE", unknown.TextureName);
        Assert.Equal(new UvRectangle(0.5f, 0.5f, 1f, 1f), unknown.UvRectangle);
        Assert.Equal(new CellCoordinate(0, 2), unknown.CellCoordinate);
        Assert.Equal(11, unknown.SlotIndex);

        var known = result[1];
        Assert.Equal("anmc://stream", known.LayoutUri);
        Assert.Equal(KnownTextureCrc32, known.TextureCrc32.Value);
        Assert.Equal("known_texture.xi", known.TextureName);
        Assert.Equal(new UvRectangle(0.125f, 0.1f, 0.375f, 0.35f), known.UvRectangle);
        Assert.Equal(new CellCoordinate(20, 21), known.CellCoordinate);
        Assert.Equal(7, known.SlotIndex);
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public async Task InspectAsyncOrdersReferencesCanonicallyForPermutedLayoutEntries()
    {
        var firstBytes = new SyntheticAnmcBuilder()
            .AddLayoutReference(KnownTextureCrc32, 0, 0, 10, 10, 4, 5, 6)
            .AddLayoutReference(UnknownTextureCrc32, 10, 10, 20, 20, 1, 2, 3)
            .Build();
        var secondBytes = new SyntheticAnmcBuilder()
            .AddLayoutReference(UnknownTextureCrc32, 10, 10, 20, 20, 1, 2, 3)
            .AddLayoutReference(KnownTextureCrc32, 0, 0, 10, 10, 4, 5, 6)
            .Build();
        var registry = await LoadRegistryAsync();

        var first = await InspectAsync(firstBytes, registry);
        var second = await InspectAsync(secondBytes, registry);

        Assert.Equal(first.References, second.References);
        Assert.Equal(
            ["0x0000BCDE", "known_texture.xi"],
            first.References.Select(reference => reference.TextureName));
    }

    [Fact]
    public void AnmcInspectionResultCanonicalizesPermutedPublicCollections()
    {
        var zetaReference = CreateLayoutReference(0x22222222, "zeta.xi", 2, 2, 2);
        var alphaReference = CreateLayoutReference(0x11111111, "alpha.xi", 1, 1, 1);
        var highChunk = new AnmcUnknownChunk(0x22222222, 100, 2);
        var lowChunk = new AnmcUnknownChunk(0x11111111, 20, 3);
        var zetaDiagnostic = DiagnosticAt("L5-Z", "anmc://z");
        var alphaDiagnostic = DiagnosticAt("L5-A", "anmc://a");

        var forward = new AnmcInspectionResult(
            [zetaReference, alphaReference],
            [highChunk, lowChunk],
            [zetaDiagnostic, alphaDiagnostic]);
        var reverse = new AnmcInspectionResult(
            [alphaReference, zetaReference],
            [lowChunk, highChunk],
            [alphaDiagnostic, zetaDiagnostic]);

        Assert.Equal(forward.References, reverse.References);
        Assert.Equal(["alpha.xi", "zeta.xi"], forward.References.Select(reference => reference.TextureName));
        Assert.Equal(forward.UnknownChunks, reverse.UnknownChunks);
        Assert.Equal([20u, 100u], forward.UnknownChunks.Select(chunk => chunk.Offset));
        Assert.Equal(forward.Diagnostics, reverse.Diagnostics);
        Assert.Equal(["L5-A", "L5-Z"], forward.Diagnostics.Select(diagnostic => diagnostic.Code));
    }

    [Fact]
    public async Task InspectAsyncRetainsUnknownChunkOffsetsAndLengths()
    {
        var payload = Enumerable.Range(1, 37).Select(value => (byte)value).ToArray();
        const uint unknownChunkType = 0x58595A57;
        var bytes = new SyntheticAnmcBuilder()
            .AddUnknownChunk(unknownChunkType, payload)
            .AddLayoutReference(KnownTextureCrc32, 0, 0, 10, 10, 1, 2, 3)
            .Build();
        var registry = await LoadRegistryAsync();

        var result = await InspectAsync(bytes, registry);

        var unknownChunk = Assert.Single(result.UnknownChunks);
        Assert.Equal(new AnmcUnknownChunk(unknownChunkType, 80, 37), unknownChunk);
        Assert.Equal(
            payload,
            bytes.AsSpan(checked((int)unknownChunk.Offset), checked((int)unknownChunk.Length)).ToArray());
        Assert.Single(result.References);
    }

    [Fact]
    public async Task InspectAsyncReturnsExactDiagnosticForOutOfStreamChunkReference()
    {
        var bytes = new SyntheticAnmcBuilder()
            .AddLayoutReference(KnownTextureCrc32, 0, 0, 10, 10, 1, 2, 3)
            .Build();
        var layoutDirectoryEntry = SyntheticAnmcBuilder.DirectoryOffset + SyntheticAnmcBuilder.DirectoryEntryLength;
        var outOfStreamOffset = checked((uint)(bytes.Length - sizeof(uint)));
        var outOfStreamLength = 8u;
        BinaryPrimitives.WriteUInt32LittleEndian(
            bytes.AsSpan(layoutDirectoryEntry + SyntheticAnmcBuilder.DirectoryChunkOffset, sizeof(uint)),
            outOfStreamOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(
            bytes.AsSpan(layoutDirectoryEntry + SyntheticAnmcBuilder.DirectoryChunkLength, sizeof(uint)),
            outOfStreamLength);
        var registry = await LoadRegistryAsync();

        var result = await InspectAsync(bytes, registry);

        Assert.Empty(result.References);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(
            new Diagnostic(
                "L5-ANMC-REF-001",
                DiagnosticSeverity.Error,
                "anmc://stream#0x00000030",
                "chunk range [0x00000068, 0x00000070) within ANMC stream length 0x0000006C",
                "chunk range [0x00000068, 0x00000070) extends outside the ANMC stream",
                "Correct the ANMC chunk offset and length so the referenced range stays within the stream."),
            diagnostic);
    }

    [Fact]
    public async Task InspectAsyncReturnsReferenceDiagnosticWhenReferencedChunkIsTruncated()
    {
        var complete = new SyntheticAnmcBuilder()
            .AddLayoutReference(KnownTextureCrc32, 0, 0, 10, 10, 1, 2, 3)
            .Build();
        var bytes = complete[..^sizeof(uint)];
        var registry = await LoadRegistryAsync();

        var result = await InspectAsync(bytes, registry);

        Assert.Empty(result.References);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(
            new Diagnostic(
                "L5-ANMC-REF-001",
                DiagnosticSeverity.Error,
                "anmc://stream#0x00000030",
                $"referenced chunk range [0x00000048, 0x{complete.Length:X8}) within the ANMC stream",
                $"stream ended before the referenced chunk range [0x00000048, 0x{complete.Length:X8}) could be read",
                "Restore the complete ANMC chunk or reduce its declared offset and length."),
            diagnostic);
    }

    [Fact]
    public async Task InspectAsyncValidatesUnreferencedTailWithBoundedReads()
    {
        var fixture = new SyntheticAnmcBuilder()
            .AddLayoutReference(KnownTextureCrc32, 0, 0, 10, 10, 1, 2, 3)
            .Build();
        var bytes = new byte[fixture.Length + 10_000];
        fixture.CopyTo(bytes, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16, sizeof(uint)), checked((uint)bytes.Length));
        var registry = await LoadRegistryAsync();
        using var stream = new ObservingReadOnlyStream(bytes, maxBytesPerRead: 37);

        var result = await new AnmcUiInspector().InspectAsync(stream, registry, CancellationToken.None);

        Assert.Single(result.References);
        Assert.Empty(result.Diagnostics);
        Assert.True(stream.LargestRequestedRead <= 4096);
        Assert.Equal(bytes.Length, stream.TotalBytesRead);
    }

    [Fact]
    public async Task InspectAsyncReturnsStableDiagnosticWhenUnreferencedTailIsTruncated()
    {
        var bytes = new SyntheticAnmcBuilder()
            .AddLayoutReference(KnownTextureCrc32, 0, 0, 10, 10, 1, 2, 3)
            .Build();
        var declaredLength = checked((uint)(bytes.Length + 8));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16, sizeof(uint)), declaredLength);
        var registry = await LoadRegistryAsync();

        var result = await InspectAsync(bytes, registry);

        Assert.Empty(result.References);
        Assert.Equal(
            new Diagnostic(
                "L5-ANMC-LEN-001",
                DiagnosticSeverity.Error,
                "anmc://stream#0x00000010",
                $"ANMC stream length 0x{declaredLength:X8}",
                $"stream ended after 0x{bytes.Length:X8} bytes",
                "Restore the bytes required to reach the declared ANMC stream length or correct the length field."),
            Assert.Single(result.Diagnostics));
    }

    [Fact]
    public async Task InspectAsyncRejectsOversizedDeclaredStreamBeforeTraversal()
    {
        var bytes = new SyntheticAnmcBuilder()
            .AddLayoutReference(KnownTextureCrc32, 0, 0, 10, 10, 1, 2, 3)
            .Build();
        var declaredLength = AnmcUiInspector.MaximumStreamLength + 1;
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16, sizeof(uint)), declaredLength);
        var registry = await LoadRegistryAsync();
        using var stream = new ObservingReadOnlyStream(bytes, maxBytesPerRead: 37);

        var result = await new AnmcUiInspector().InspectAsync(stream, registry, CancellationToken.None);

        Assert.Empty(result.References);
        Assert.Equal(
            new Diagnostic(
                "L5-ANMC-LEN-001",
                DiagnosticSeverity.Error,
                "anmc://stream#0x00000010",
                "ANMC stream length at most 0x04000000",
                "declared ANMC stream length 0x04000001 exceeds the supported maximum",
                "Reduce the declared ANMC stream length to the supported maximum or restore a valid layout."),
            Assert.Single(result.Diagnostics));
        Assert.Equal(SyntheticAnmcBuilder.HeaderLength, stream.TotalBytesRead);
        Assert.True(stream.LargestRequestedRead <= 4096);
    }

    [Fact]
    public async Task InspectAsyncReadsOnlyInBoundedReadOnlyNonSeekableRequests()
    {
        var bytes = new SyntheticAnmcBuilder()
            .AddUnknownChunk(0x58595A57, new byte[10_000])
            .AddLayoutReference(KnownTextureCrc32, 0, 0, 10, 10, 1, 2, 3)
            .Build();
        var original = bytes.ToArray();
        var registry = await LoadRegistryAsync();
        using var stream = new ObservingReadOnlyStream(bytes, maxBytesPerRead: 37);

        var result = await new AnmcUiInspector().InspectAsync(stream, registry, CancellationToken.None);

        Assert.Single(result.References);
        Assert.Empty(result.Diagnostics);
        Assert.True(stream.LargestRequestedRead <= 4096);
        Assert.Equal(bytes.Length, stream.TotalBytesRead);
        Assert.False(stream.CanWrite);
        Assert.False(stream.CanSeek);
        Assert.Equal(original, bytes);
    }

    [Fact]
    public async Task InspectAsyncHonorsCancellationBeforeReading()
    {
        var bytes = new SyntheticAnmcBuilder().Build();
        var registry = await LoadRegistryAsync();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        using var stream = new ObservingReadOnlyStream(bytes);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new AnmcUiInspector().InspectAsync(stream, registry, cancellation.Token));

        Assert.Equal(0, stream.TotalBytesRead);
    }

    [Fact]
    public async Task InspectAsyncPropagatesCancellationDuringTraversalWithBoundedReads()
    {
        var bytes = new SyntheticAnmcBuilder()
            .AddUnknownChunk(0x58595A57, new byte[10_000])
            .AddLayoutReference(KnownTextureCrc32, 0, 0, 10, 10, 1, 2, 3)
            .Build();
        var registry = await LoadRegistryAsync();
        using var cancellation = new CancellationTokenSource();
        using var stream = new ObservingReadOnlyStream(
            bytes,
            maxBytesPerRead: 37,
            cancellation,
            cancelAfterBytes: 100);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new AnmcUiInspector().InspectAsync(stream, registry, cancellation.Token));

        Assert.True(stream.LargestRequestedRead <= 4096);
        Assert.InRange(stream.TotalBytesRead, 100, bytes.Length - 1);
    }

    [Fact]
    public async Task InspectAsyncHonorsCancellationTriggeredByFinalRead()
    {
        var bytes = new SyntheticAnmcBuilder()
            .AddLayoutReference(KnownTextureCrc32, 0, 0, 10, 10, 1, 2, 3)
            .Build();
        var registry = await LoadRegistryAsync();
        using var cancellation = new CancellationTokenSource();
        using var stream = new ObservingReadOnlyStream(
            bytes,
            maxBytesPerRead: 37,
            cancellation,
            cancelAfterBytes: bytes.Length);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new AnmcUiInspector().InspectAsync(stream, registry, cancellation.Token));

        Assert.Equal(bytes.Length, stream.TotalBytesRead);
        Assert.True(stream.LargestRequestedRead <= 4096);
    }

    [Fact]
    public async Task InspectAsyncKeepsCancellationObservableWhenTailReadHitsEof()
    {
        var bytes = new SyntheticAnmcBuilder()
            .AddLayoutReference(KnownTextureCrc32, 0, 0, 10, 10, 1, 2, 3)
            .Build();
        var declaredLength = checked((uint)(bytes.Length + 8));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16, sizeof(uint)), declaredLength);
        var registry = await LoadRegistryAsync();
        using var cancellation = new CancellationTokenSource();
        using var stream = new ObservingReadOnlyStream(
            bytes,
            maxBytesPerRead: 37,
            cancellation,
            cancelOnEndOfStream: true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new AnmcUiInspector().InspectAsync(stream, registry, cancellation.Token));

        Assert.Equal(bytes.Length, stream.TotalBytesRead);
        Assert.True(stream.LargestRequestedRead <= 4096);
    }

    [Fact]
    public async Task InspectAsyncKeepsCancellationObservableWhenDirectoryReadHitsEof()
    {
        var bytes = new SyntheticAnmcBuilder().Build()[..40];
        var registry = await LoadRegistryAsync();
        using var cancellation = new CancellationTokenSource();
        using var stream = new ObservingReadOnlyStream(
            bytes,
            maxBytesPerRead: 37,
            cancellation,
            cancelOnEndOfStream: true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new AnmcUiInspector().InspectAsync(stream, registry, cancellation.Token));

        Assert.Equal(bytes.Length, stream.TotalBytesRead);
    }

    [Fact]
    public async Task InspectAsyncKeepsCancellationObservableWhenChunkReadHitsEof()
    {
        var complete = new SyntheticAnmcBuilder()
            .AddUnknownChunk(0x58595A57, new byte[10])
            .Build();
        var bytes = complete[..85];
        var registry = await LoadRegistryAsync();
        using var cancellation = new CancellationTokenSource();
        using var stream = new ObservingReadOnlyStream(
            bytes,
            maxBytesPerRead: 37,
            cancellation,
            cancelOnEndOfStream: true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new AnmcUiInspector().InspectAsync(stream, registry, cancellation.Token));

        Assert.Equal(bytes.Length, stream.TotalBytesRead);
    }

    [Theory]
    [InlineData(0, 0x00)]
    [InlineData(4, 0x02)]
    [InlineData(6, 0x1F)]
    [InlineData(9, 0x00)]
    [InlineData(12, 0x00)]
    [InlineData(24, 0x1F)]
    public async Task InspectAsyncRejectsInvalidHeaderFields(int offset, byte value)
    {
        var bytes = new SyntheticAnmcBuilder().Build();
        bytes[offset] = value;
        var registry = await LoadRegistryAsync();

        await Assert.ThrowsAsync<InvalidDataException>(() => InspectAsync(bytes, registry));
    }

    [Fact]
    public async Task InspectAsyncRejectsTruncatedHeader()
    {
        var bytes = new SyntheticAnmcBuilder().Build()[..31];
        var registry = await LoadRegistryAsync();

        await Assert.ThrowsAsync<InvalidDataException>(() => InspectAsync(bytes, registry));
    }

    [Fact]
    public async Task InspectAsyncReturnsStableDiagnosticWhenDirectoryIsTruncated()
    {
        var bytes = new SyntheticAnmcBuilder().Build()[..40];
        var registry = await LoadRegistryAsync();

        var result = await InspectAsync(bytes, registry);

        Assert.Empty(result.References);
        Assert.Equal(
            new Diagnostic(
                "L5-ANMC-DIR-001",
                DiagnosticSeverity.Error,
                "anmc://stream#0x00000014",
                "complete 2-entry ANMC chunk directory ending at 0x00000040",
                "stream ended after 0x00000028 bytes before the chunk directory was complete",
                "Restore the complete ANMC chunk directory or reduce the declared chunk count."),
            Assert.Single(result.Diagnostics));
    }

    [Fact]
    public async Task InspectAsyncReturnsStableDiagnosticWhenDeclaredLengthCannotContainDirectory()
    {
        var bytes = new SyntheticAnmcBuilder().Build();
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16, sizeof(uint)), 63);
        var registry = await LoadRegistryAsync();

        var result = await InspectAsync(bytes, registry);

        Assert.Empty(result.References);
        Assert.Equal(
            new Diagnostic(
                "L5-ANMC-DIR-001",
                DiagnosticSeverity.Error,
                "anmc://stream#0x00000014",
                "complete 2-entry ANMC chunk directory ending at 0x00000040",
                "declared stream length 0x0000003F is shorter than the chunk directory end",
                "Restore the complete ANMC chunk directory or reduce the declared chunk count."),
            Assert.Single(result.Diagnostics));
    }

    [Fact]
    public async Task InspectAsyncReturnsStableDiagnosticWhenUnknownChunkIsTruncated()
    {
        var complete = new SyntheticAnmcBuilder()
            .AddUnknownChunk(0x58595A57, new byte[10])
            .Build();
        var bytes = complete[..85];
        var registry = await LoadRegistryAsync();

        var result = await InspectAsync(bytes, registry);

        Assert.Empty(result.References);
        Assert.Equal(
            new Diagnostic(
                "L5-ANMC-REF-001",
                DiagnosticSeverity.Error,
                "anmc://stream#0x00000020",
                "referenced chunk range [0x00000050, 0x0000005A) within the ANMC stream",
                "stream ended before the referenced chunk range [0x00000050, 0x0000005A) could be read",
                "Restore the complete ANMC chunk or reduce its declared offset and length."),
            Assert.Single(result.Diagnostics));
    }

    [Fact]
    public async Task InspectAsyncReturnsStableDiagnosticWhenChunkRangeExceedsUInt32()
    {
        var bytes = new SyntheticAnmcBuilder().Build();
        BinaryPrimitives.WriteUInt32LittleEndian(
            bytes.AsSpan(SyntheticAnmcBuilder.DirectoryOffset + SyntheticAnmcBuilder.DirectoryChunkOffset, sizeof(uint)),
            0xFFFFFFF0);
        BinaryPrimitives.WriteUInt32LittleEndian(
            bytes.AsSpan(SyntheticAnmcBuilder.DirectoryOffset + SyntheticAnmcBuilder.DirectoryChunkLength, sizeof(uint)),
            0x20);
        var registry = await LoadRegistryAsync();

        var result = await InspectAsync(bytes, registry);

        Assert.Empty(result.References);
        Assert.Equal(
            new Diagnostic(
                "L5-ANMC-REF-001",
                DiagnosticSeverity.Error,
                "anmc://stream#0x00000020",
                "chunk range [0xFFFFFFF0, 0x100000010) within ANMC stream length 0x00000048",
                "chunk range [0xFFFFFFF0, 0x100000010) extends outside the ANMC stream",
                "Correct the ANMC chunk offset and length so the referenced range stays within the stream."),
            Assert.Single(result.Diagnostics));
    }

    [Fact]
    public async Task InspectAsyncRejectsTextureCountAboveSupportedMaximum()
    {
        var bytes = new SyntheticAnmcBuilder().Build();
        var directoryEnd = SyntheticAnmcBuilder.DirectoryOffset +
            (2 * SyntheticAnmcBuilder.DirectoryEntryLength);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(directoryEnd, sizeof(uint)), 65_537);
        var registry = await LoadRegistryAsync();

        await Assert.ThrowsAsync<InvalidDataException>(() => InspectAsync(bytes, registry));
    }

    [Fact]
    public async Task InspectAsyncRejectsKnownChunkLengthThatDoesNotMatchCount()
    {
        var bytes = new SyntheticAnmcBuilder().Build();
        var textureLengthOffset = SyntheticAnmcBuilder.DirectoryOffset +
            SyntheticAnmcBuilder.DirectoryChunkLength;
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(textureLengthOffset, sizeof(uint)), 7);
        var registry = await LoadRegistryAsync();

        await Assert.ThrowsAsync<InvalidDataException>(() => InspectAsync(bytes, registry));
    }

    [Fact]
    public async Task InspectAsyncRejectsOverlappingChunkRanges()
    {
        var bytes = new SyntheticAnmcBuilder()
            .AddLayoutReference(KnownTextureCrc32, 0, 0, 10, 10, 1, 2, 3)
            .Build();
        var layoutOffset = SyntheticAnmcBuilder.DirectoryOffset +
            SyntheticAnmcBuilder.DirectoryEntryLength +
            SyntheticAnmcBuilder.DirectoryChunkOffset;
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(layoutOffset, sizeof(uint)), 68);
        var registry = await LoadRegistryAsync();

        await Assert.ThrowsAsync<InvalidDataException>(() => InspectAsync(bytes, registry));
    }

    [Fact]
    public async Task InspectAsyncRejectsLayoutTextureIndexOutsideTable()
    {
        var bytes = new SyntheticAnmcBuilder()
            .AddLayoutReference(KnownTextureCrc32, 0, 0, 10, 10, 1, 2, 3)
            .Build();
        var layoutPayloadOffset = SyntheticAnmcBuilder.DirectoryOffset +
            (2 * SyntheticAnmcBuilder.DirectoryEntryLength) +
            8;
        BinaryPrimitives.WriteUInt32LittleEndian(
            bytes.AsSpan(layoutPayloadOffset + sizeof(uint), sizeof(uint)),
            1);
        var registry = await LoadRegistryAsync();

        await Assert.ThrowsAsync<InvalidDataException>(() => InspectAsync(bytes, registry));
    }

    private static UiLayoutReference CreateLayoutReference(
        uint crc32,
        string textureName,
        int cellX,
        int cellY,
        int slotIndex) =>
        new(
            "anmc://stream",
            Crc32Id.FromUInt32(crc32),
            textureName,
            new UvRectangle(0, 0, 1, 1),
            new CellCoordinate(cellX, cellY),
            slotIndex);

    private static Diagnostic DiagnosticAt(string code, string location) =>
        new(
            code,
            DiagnosticSeverity.Error,
            location,
            "expected",
            "actual",
            "remediation");

    private async Task<SchemaRegistry> LoadRegistryAsync()
    {
        await File.WriteAllTextAsync(
            Path.Combine(_schemaDirectory, "crc32.json"),
            $$"""{ "0x{{KnownTextureCrc32:X8}}": "known_texture.xi" }""");
        await File.WriteAllTextAsync(
            Path.Combine(_schemaDirectory, "methodMapping.json"),
            "{}");
        await File.WriteAllTextAsync(
            Path.Combine(_schemaDirectory, "symbols.csv"),
            "Address,Name\n0x08001000,SyntheticSymbol\n");
        return await SchemaRegistry.LoadAsync(_schemaDirectory, CancellationToken.None);
    }

    private static async Task<AnmcInspectionResult> InspectAsync(
        byte[] bytes,
        SchemaRegistry registry)
    {
        await using var stream = new MemoryStream(bytes, writable: false);
        return await new AnmcUiInspector().InspectAsync(stream, registry, CancellationToken.None);
    }

    public void Dispose()
    {
        if (Directory.Exists(_schemaDirectory))
        {
            Directory.Delete(_schemaDirectory, recursive: true);
        }
    }

    private sealed class ObservingReadOnlyStream : Stream
    {
        private readonly MemoryStream _inner;
        private readonly int _maxBytesPerRead;
        private readonly CancellationTokenSource? _cancellation;
        private readonly long? _cancelAfterBytes;
        private readonly bool _cancelOnEndOfStream;
        private bool _cancellationRequested;

        public ObservingReadOnlyStream(
            byte[] bytes,
            int maxBytesPerRead = int.MaxValue,
            CancellationTokenSource? cancellation = null,
            long? cancelAfterBytes = null,
            bool cancelOnEndOfStream = false)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytesPerRead);
            if (cancellation is null && (cancelAfterBytes is not null || cancelOnEndOfStream))
            {
                throw new ArgumentException(
                    "A cancellation source is required when cancellation behavior is configured.");
            }

            if (cancellation is not null && cancelAfterBytes is null && !cancelOnEndOfStream)
            {
                throw new ArgumentException(
                    "Configure cancellation by byte count, end of stream, or both.");
            }

            if (cancelAfterBytes <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(cancelAfterBytes));
            }

            _maxBytesPerRead = maxBytesPerRead;
            _cancellation = cancellation;
            _cancelAfterBytes = cancelAfterBytes;
            _cancelOnEndOfStream = cancelOnEndOfStream;
            _inner = new MemoryStream(bytes, writable: false);
        }

        public int LargestRequestedRead { get; private set; }

        public long TotalBytesRead { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => ReadCore(buffer.AsSpan(offset, count));

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(ReadCore(buffer.Span));
        }

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(ReadCore(buffer.AsSpan(offset, count)));
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }

        private int ReadCore(Span<byte> destination)
        {
            LargestRequestedRead = Math.Max(LargestRequestedRead, destination.Length);
            var bytesToRead = Math.Min(destination.Length, _maxBytesPerRead);
            var read = _inner.Read(destination[..bytesToRead]);
            TotalBytesRead += read;
            if (!_cancellationRequested &&
                _cancellation is not null &&
                ((_cancelOnEndOfStream && read == 0) ||
                 (_cancelAfterBytes is { } cancelAfterBytes && TotalBytesRead >= cancelAfterBytes)))
            {
                _cancellationRequested = true;
                _cancellation.Cancel();
            }

            return read;
        }
    }
}
