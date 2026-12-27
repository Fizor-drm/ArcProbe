using System.Buffers.Binary;
using ArcProbe.Domain.Diagnostics;
using ArcProbe.Domain.Ui;
using ArcProbe.Inspectors.Imgc;
using ArcProbe.Tests.Synthetic.Imgc;

namespace ArcProbe.Inspectors.Tests.Imgc;

public sealed class ImgcAtlasCheckerTests
{
    private const string AtlasUri = "fixture://atlas/menu.xi";

    [Fact]
    public async Task InspectAsyncDistinguishesOpaqueEmptyAndOutOfRangeCells()
    {
        var bytes = new SyntheticImgcBuilder()
            .WithCompression(SyntheticImgcCompression.Rle)
            .SetOpaqueCell(0, 0)
            .SetTransparentCell(1, 0)
            .Build();

        var result = await InspectAsync(
            bytes,
            [new CellCoordinate(0, 0), new CellCoordinate(1, 0), new CellCoordinate(20, 0)]);

        Assert.Equal(ImgcCellStatus.Valid, result.Cells[0].Status);
        Assert.Equal(ImgcCellStatus.Transparent, result.Cells[1].Status);
        Assert.Equal(ImgcCellStatus.OutOfRange, result.Cells[2].Status);
        Assert.Collection(
            result.Diagnostics,
            diagnostic =>
            {
                Assert.Equal("L5-IMGC-EMPTY-001", diagnostic.Code);
                Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
                Assert.Equal(AtlasUri + "#cell=1,0", diagnostic.Location);
            },
            diagnostic =>
            {
                Assert.Equal("L5-IMGC-CELL-001", diagnostic.Code);
                Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
                Assert.Equal(AtlasUri + "#cell=20,0", diagnostic.Location);
            });
        Assert.Equal(new ImgcCellRectangle(200, 0, 10, 10), result.Cells[2].Rectangle);
    }

    [Fact]
    public async Task InspectAsyncStreamsRlePixelsFromReadOnlyNonSeekableSourceWithBoundedReads()
    {
        var bytes = new SyntheticImgcBuilder(
                width: 20,
                height: 20,
                tileWidth: 20,
                tileHeight: 20,
                compression: SyntheticImgcCompression.Rle)
            .SetOpaqueCell(0, 0)
            .Build();
        await using var stream = new ObservingReadOnlyStream(bytes);

        var result = await InspectAsync(stream, [new CellCoordinate(0, 0)]);

        Assert.Empty(result.Diagnostics);
        Assert.True(result.Cells[0].HasVisiblePixels);
        Assert.False(stream.CanWrite);
        Assert.False(stream.CanSeek);
        Assert.InRange(stream.LargestRequestedRead, 1, 4096);
    }

    [Fact]
    public async Task InspectAsyncAcceptsRawCellWhenAnyPixelHasNonzeroAlpha()
    {
        var pixels = new byte[20 * 20 * 4];
        pixels[^1] = 1;
        var bytes = new SyntheticImgcBuilder(
                width: 20,
                height: 20,
                tileWidth: 20,
                tileHeight: 20)
            .SetCell(0, 0, pixels)
            .Build();

        var result = await InspectAsync(bytes, [new CellCoordinate(0, 0)]);

        Assert.Empty(result.Diagnostics);
        Assert.Equal(ImgcCellStatus.Valid, result.Cells[0].Status);
    }

    [Fact]
    public async Task InspectAsyncRejectsCellWhoseOriginIsInsideGridButRectangleExceedsImage()
    {
        var bytes = new SyntheticImgcBuilder(
                width: 25,
                height: 25,
                tileWidth: 10,
                tileHeight: 10)
            .Build();

        var result = await InspectAsync(bytes, [new CellCoordinate(2, 2)]);

        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("L5-IMGC-CELL-001", diagnostic.Code);
        Assert.Equal(AtlasUri + "#cell=2,2", diagnostic.Location);
        Assert.Equal(new ImgcCellRectangle(20, 20, 10, 10), result.Cells[0].Rectangle);
        Assert.Equal(ImgcCellStatus.OutOfRange, result.Cells[0].Status);
    }

    [Theory]
    [InlineData(SyntheticImgcPixelFormat.Rgb888)]
    [InlineData(SyntheticImgcPixelFormat.Rgb565)]
    [InlineData(SyntheticImgcPixelFormat.Grayscale8)]
    public async Task InspectAsyncTreatsZeroPixelsInOpaqueFormatsAsVisible(
        SyntheticImgcPixelFormat pixelFormat)
    {
        var bytes = new SyntheticImgcBuilder(pixelFormat: pixelFormat)
            .SetTransparentCell(0, 0)
            .Build();

        var result = await InspectAsync(bytes, [new CellCoordinate(0, 0)]);

        Assert.Empty(result.Diagnostics);
        Assert.Equal(ImgcCellStatus.Valid, result.Cells[0].Status);
    }

    [Fact]
    public async Task InspectAsyncReportsFormatCompressionAndResolutionDifferencesWithoutReadingPayload()
    {
        var completeBytes = new SyntheticImgcBuilder(
                width: 20,
                height: 20,
                tileWidth: 10,
                tileHeight: 10,
                pixelFormat: SyntheticImgcPixelFormat.Rgba8888,
                compression: SyntheticImgcCompression.Rle)
            .Build();
        var headerOnly = completeBytes[..SyntheticImgcBuilder.HeaderLength];
        var baseline = new ImgcBaselineDescriptor(
            40,
            20,
            10,
            10,
            ImgcPixelFormat.Rgb888,
            ImgcCompression.None);

        var result = await InspectAsync(headerOnly, [], baseline);

        Assert.Collection(
            result.Diagnostics,
            diagnostic => Assert.Equal("L5-IMGC-FORMAT-001", diagnostic.Code),
            diagnostic => Assert.Equal("L5-IMGC-COMPRESSION-001", diagnostic.Code),
            diagnostic => Assert.Equal("L5-IMGC-RESOLUTION-001", diagnostic.Code));
        Assert.All(result.Diagnostics, diagnostic =>
        {
            Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
            Assert.Equal(AtlasUri + "#cell=0,0", diagnostic.Location);
        });
    }

    [Fact]
    public async Task InspectAsyncDoesNotOverflowForMaximumCellCoordinates()
    {
        var bytes = new SyntheticImgcBuilder().Build();

        var result = await InspectAsync(
            bytes,
            [new CellCoordinate(int.MaxValue, int.MaxValue)]);

        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("L5-IMGC-CELL-001", diagnostic.Code);
        Assert.Equal(AtlasUri + "#cell=2147483647,2147483647", diagnostic.Location);
        Assert.Equal(ImgcCellStatus.OutOfRange, result.Cells[0].Status);
    }

    [Fact]
    public async Task InspectAsyncRejectsMalformedCompressedCellRecord()
    {
        var bytes = new SyntheticImgcBuilder(compression: SyntheticImgcCompression.Rle)
            .SetOpaqueCell(0, 0)
            .Build();
        bytes[SyntheticImgcBuilder.HeaderLength + sizeof(uint)] = 0;

        await Assert.ThrowsAsync<InvalidDataException>(
            () => InspectAsync(bytes, [new CellCoordinate(0, 0)]));
    }

    [Fact]
    public async Task InspectAsyncHonorsCancellationBeforeReading()
    {
        var bytes = new SyntheticImgcBuilder().Build();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var checker = new ImgcAtlasChecker();
        using var stream = new MemoryStream(bytes, writable: false);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => checker.InspectAsync(
                stream,
                AtlasUri,
                [new CellCoordinate(0, 0)],
                baseline: null,
                cancellation.Token));
    }

    private static Task<ImgcInspectionResult> InspectAsync(
        byte[] bytes,
        IReadOnlyList<CellCoordinate> cells,
        ImgcBaselineDescriptor? baseline = null)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        return InspectAsync(stream, cells, baseline);
    }

    private static Task<ImgcInspectionResult> InspectAsync(
        Stream stream,
        IReadOnlyList<CellCoordinate> cells,
        ImgcBaselineDescriptor? baseline = null)
    {
        var checker = new ImgcAtlasChecker();
        return checker.InspectAsync(stream, AtlasUri, cells, baseline, CancellationToken.None);
    }

    private sealed class ObservingReadOnlyStream(byte[] bytes) : Stream
    {
        private readonly MemoryStream _inner = new(bytes, writable: false);

        public int LargestRequestedRead { get; private set; }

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
            var read = _inner.Read(destination);
            return read;
        }
    }
}
