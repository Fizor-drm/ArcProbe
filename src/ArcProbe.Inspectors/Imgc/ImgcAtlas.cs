using ArcProbe.Domain.Ui;

namespace ArcProbe.Inspectors.Imgc;

public enum ImgcCellStatus
{
    Valid,
    OutOfRange,
    Transparent,
    Malformed,
}

public readonly record struct ImgcCellRectangle(
    long Left,
    long Top,
    long Width,
    long Height)
{
    public long Right => checked(Left + Width);

    public long Bottom => checked(Top + Height);
}

public sealed record ImgcBaselineDescriptor
{
    public ImgcBaselineDescriptor(
        int width,
        int height,
        int tileWidth,
        int tileHeight,
        ImgcPixelFormat pixelFormat,
        ImgcCompression compression)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tileWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tileHeight);
        if (!Enum.IsDefined(pixelFormat))
        {
            throw new ArgumentOutOfRangeException(nameof(pixelFormat));
        }

        if (!Enum.IsDefined(compression))
        {
            throw new ArgumentOutOfRangeException(nameof(compression));
        }

        Width = width;
        Height = height;
        TileWidth = tileWidth;
        TileHeight = tileHeight;
        PixelFormat = pixelFormat;
        Compression = compression;
    }

    public ImgcBaselineDescriptor(ImgcHeader header)
        : this(
            header.Width,
            header.Height,
            header.TileWidth,
            header.TileHeight,
            header.PixelFormat,
            header.Compression)
    {
    }

    public int Width { get; }

    public int Height { get; }

    public int TileWidth { get; }

    public int TileHeight { get; }

    public ImgcPixelFormat PixelFormat { get; }

    public ImgcCompression Compression { get; }
}

public sealed record ImgcCellMetadata
{
    public ImgcCellMetadata(
        CellCoordinate coordinate,
        ImgcCellRectangle rectangle,
        ImgcCellStatus status)
    {
        Coordinate = coordinate;
        Rectangle = rectangle;
        Status = status;
    }

    public CellCoordinate Coordinate { get; }

    public ImgcCellRectangle Rectangle { get; }

    public ImgcCellStatus Status { get; }

    public bool IsValid => Status == ImgcCellStatus.Valid;

    public bool HasVisiblePixels => Status == ImgcCellStatus.Valid;
}

internal sealed record ImgcCellSamplingIssue(string Actual);

internal sealed record ImgcCellSamplingResult(
    IReadOnlyDictionary<CellCoordinate, ImgcCellStatus> Statuses,
    ImgcCellSamplingIssue? Issue);

public sealed class ImgcAtlas
{
    private const int ReadBufferLength = 4096;

    private ImgcAtlas(ImgcHeader header)
    {
        Header = header;
    }

    public ImgcHeader Header { get; }

    public static async Task<ImgcAtlas> ReadAsync(
        Stream source,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        cancellationToken.ThrowIfCancellationRequested();
        var headerBytes = new byte[ImgcHeader.Length];
        await ReadExactlyAsync(source, headerBytes, cancellationToken);
        return new ImgcAtlas(ImgcHeader.Parse(headerBytes));
    }

    public ImgcCellRectangle GetCellRectangle(CellCoordinate coordinate) =>
        new(
            checked((long)coordinate.X * Header.TileWidth),
            checked((long)coordinate.Y * Header.TileHeight),
            Header.TileWidth,
            Header.TileHeight);

    public bool IsCellInside(CellCoordinate coordinate)
    {
        var rectangle = GetCellRectangle(coordinate);
        return rectangle.Right <= Header.Width && rectangle.Bottom <= Header.Height;
    }

    internal async Task<ImgcCellSamplingResult> SampleCellsAsync(
        Stream source,
        IReadOnlyList<CellCoordinate> validCells,
        CancellationToken cancellationToken)
    {
        var results = new Dictionary<CellCoordinate, ImgcCellStatus>();
        var requestedBlocks = new Dictionary<long, CellCoordinate>();
        var maximumBlockIndex = -1L;
        foreach (var cell in validCells)
        {
            var blockIndex = checked(
                ((long)cell.Y * Header.GridColumns) + cell.X);
            requestedBlocks.TryAdd(blockIndex, cell);
            maximumBlockIndex = Math.Max(maximumBlockIndex, blockIndex);
        }

        if (maximumBlockIndex < 0)
        {
            return new ImgcCellSamplingResult(results, Issue: null);
        }

        var failureBlockIndex = 0L;
        try
        {
            var minimumPayloadLength = checked((ulong)(maximumBlockIndex + 1) * sizeof(uint));
            if (minimumPayloadLength > Header.PayloadLength)
            {
                failureBlockIndex = maximumBlockIndex;
                throw new InvalidDataException(
                    "The IMGC payload is too short to contain the requested cell records.");
            }

            var payloadRemaining = (ulong)Header.PayloadLength;
            var readBuffer = new byte[ReadBufferLength];
            for (var blockIndex = 0L; blockIndex <= maximumBlockIndex; blockIndex++)
            {
                failureBlockIndex = blockIndex;
                cancellationToken.ThrowIfCancellationRequested();
                if (payloadRemaining < sizeof(uint))
                {
                    throw new InvalidDataException("The IMGC payload ended before a cell record length.");
                }

                await ReadExactlyAsync(source, readBuffer.AsMemory(0, sizeof(uint)), cancellationToken);
                var encodedLength = (ulong)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(
                    readBuffer.AsSpan(0, sizeof(uint)));
                payloadRemaining -= sizeof(uint);
                if (encodedLength > payloadRemaining)
                {
                    throw new InvalidDataException(
                        "An IMGC cell record extends beyond the declared payload length.");
                }

                if (requestedBlocks.TryGetValue(blockIndex, out var coordinate))
                {
                    var hasVisiblePixel = await SampleCellRecordAsync(
                        source,
                        encodedLength,
                        readBuffer,
                        cancellationToken);
                    results.Add(
                        coordinate,
                        hasVisiblePixel ? ImgcCellStatus.Valid : ImgcCellStatus.Transparent);
                }
                else
                {
                    await SkipAsync(source, encodedLength, readBuffer, cancellationToken);
                }

                payloadRemaining -= encodedLength;
            }

            return new ImgcCellSamplingResult(results, Issue: null);
        }
        catch (InvalidDataException)
        {
            return MarkMalformed(
                results,
                requestedBlocks,
                failureBlockIndex,
                "cell record is truncated or inconsistent with its declared bounds");
        }
        catch (OverflowException)
        {
            return MarkMalformed(
                results,
                requestedBlocks,
                failureBlockIndex,
                "cell record arithmetic exceeds the supported bounds");
        }
    }

    private async Task<bool> SampleCellRecordAsync(
        Stream source,
        ulong encodedLength,
        byte[] buffer,
        CancellationToken cancellationToken)
    {
        return Header.Compression switch
        {
            ImgcCompression.None => await SampleRawCellAsync(
                source,
                encodedLength,
                buffer,
                cancellationToken),
            ImgcCompression.Rle => await SampleRleCellAsync(
                source,
                encodedLength,
                cancellationToken),
            _ => throw new InvalidDataException("The IMGC compression mode is unsupported."),
        };
    }

    private async Task<bool> SampleRawCellAsync(
        Stream source,
        ulong encodedLength,
        byte[] buffer,
        CancellationToken cancellationToken)
    {
        var expectedLength = checked(
            (ulong)Header.TileWidth *
            (ulong)Header.TileHeight *
            (ulong)Header.BytesPerPixel);
        if (encodedLength != expectedLength)
        {
            throw new InvalidDataException(
                "An uncompressed IMGC cell record does not match the declared tile size and pixel format.");
        }

        if (!Header.HasAlpha)
        {
            await SkipAsync(source, encodedLength, buffer, cancellationToken);
            return true;
        }

        var pixelsRemaining = checked(
            (long)Header.TileWidth * Header.TileHeight);
        var bytesPerPixel = Header.BytesPerPixel;
        var pixelsPerBuffer = ReadBufferLength / bytesPerPixel;
        var hasVisiblePixel = false;
        while (pixelsRemaining > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pixelsInChunk = checked((int)Math.Min(pixelsPerBuffer, pixelsRemaining));
            var bytesInChunk = checked(pixelsInChunk * bytesPerPixel);
            await ReadExactlyAsync(source, buffer.AsMemory(0, bytesInChunk), cancellationToken);
            hasVisiblePixel |= ChunkHasVisibleAlpha(buffer, pixelsInChunk, bytesPerPixel);

            pixelsRemaining -= pixelsInChunk;
        }

        return hasVisiblePixel;
    }

    private async Task<bool> SampleRleCellAsync(
        Stream source,
        ulong encodedLength,
        CancellationToken cancellationToken)
    {
        var expectedPixels = checked(
            (long)Header.TileWidth * Header.TileHeight);
        var bytesPerPixel = Header.BytesPerPixel;
        var encodedRemaining = encodedLength;
        var decodedPixels = 0L;
        var hasVisiblePixel = false;
        var pixel = new byte[bytesPerPixel];
        var count = new byte[1];

        while (encodedRemaining > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (encodedRemaining < checked((ulong)1 + (uint)bytesPerPixel))
            {
                throw new InvalidDataException("An RLE token is truncated in the IMGC cell record.");
            }

            await ReadExactlyAsync(source, count, cancellationToken);
            await ReadExactlyAsync(source, pixel, cancellationToken);
            encodedRemaining -= checked((ulong)1 + (uint)bytesPerPixel);
            if (count[0] == 0)
            {
                throw new InvalidDataException("An IMGC RLE token cannot have a zero repeat count.");
            }

            decodedPixels = checked(decodedPixels + count[0]);
            if (decodedPixels > expectedPixels)
            {
                throw new InvalidDataException(
                    "An RLE-encoded IMGC cell decodes beyond the declared tile size.");
            }

            hasVisiblePixel |= HasVisibleAlpha(pixel);
        }

        if (decodedPixels != expectedPixels)
        {
            throw new InvalidDataException(
                "An RLE-encoded IMGC cell does not decode to the declared tile size.");
        }

        return hasVisiblePixel;
    }

    private bool ChunkHasVisibleAlpha(byte[] buffer, int pixelCount, int bytesPerPixel)
    {
        for (var pixelIndex = 0; pixelIndex < pixelCount; pixelIndex++)
        {
            var offset = checked(pixelIndex * bytesPerPixel);
            if (HasVisibleAlpha(buffer, offset))
            {
                return true;
            }
        }

        return false;
    }

    private bool HasVisibleAlpha(byte[] pixel) => HasVisibleAlpha(pixel, 0);

    private bool HasVisibleAlpha(byte[] pixel, int offset) =>
        !Header.HasAlpha ||
        (pixel[checked(offset + Header.AlphaByteOffset)] & Header.AlphaMask) != 0;

    private static ImgcCellSamplingResult MarkMalformed(
        Dictionary<CellCoordinate, ImgcCellStatus> results,
        IReadOnlyDictionary<long, CellCoordinate> requestedBlocks,
        long failureBlockIndex,
        string actual)
    {
        foreach (var requestedBlock in requestedBlocks)
        {
            if (requestedBlock.Key >= failureBlockIndex)
            {
                results[requestedBlock.Value] = ImgcCellStatus.Malformed;
            }
        }

        return new ImgcCellSamplingResult(
            results,
            new ImgcCellSamplingIssue(actual));
    }

    private static async Task SkipAsync(
        Stream source,
        ulong length,
        byte[] buffer,
        CancellationToken cancellationToken)
    {
        while (length > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var bytesToRead = checked((int)Math.Min((ulong)buffer.Length, length));
            await ReadExactlyAsync(source, buffer.AsMemory(0, bytesToRead), cancellationToken);
            length -= checked((ulong)bytesToRead);
        }
    }

    private static async Task ReadExactlyAsync(
        Stream source,
        Memory<byte> destination,
        CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < destination.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = await source.ReadAsync(destination[offset..], cancellationToken);
            if (read == 0)
            {
                throw new InvalidDataException("The IMGC stream ended before the declared data was read.");
            }

            offset += read;
        }
    }
}
