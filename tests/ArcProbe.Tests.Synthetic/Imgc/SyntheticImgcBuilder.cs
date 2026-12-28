using System.Buffers.Binary;

namespace ArcProbe.Tests.Synthetic.Imgc;

public enum SyntheticImgcPixelFormat : byte
{
    /// <summary>Bytes are ordered R, G, B, A.</summary>
    Rgba8888 = 1,

    /// <summary>Bytes are ordered R, G, B and have no alpha channel.</summary>
    Rgb888 = 2,

    /// <summary>A little-endian 16-bit RGB565 word with no alpha channel.</summary>
    Rgb565 = 3,

    /// <summary>
    /// A little-endian packed 16-bit word with R in bits 0-3, G in bits 4-7,
    /// B in bits 8-11, and A in bits 12-15. Alpha is the high nibble of byte 1.
    /// </summary>
    Rgba4444 = 4,

    /// <summary>Bytes are ordered luminance, alpha.</summary>
    LuminanceAlpha88 = 5,

    /// <summary>A single grayscale byte with no alpha channel.</summary>
    Grayscale8 = 6,
}

public enum SyntheticImgcCompression : byte
{
    None = 0,
    Rle = 1,
}

/// <summary>
/// Builds deterministic, title-independent IMGC fixtures for inspector tests.
/// </summary>
public sealed class SyntheticImgcBuilder
{
    public const int HeaderLength = 32;
    private readonly Dictionary<(int X, int Y), byte[]> _cells = new();
    private int _width;
    private int _height;
    private int _tileWidth;
    private int _tileHeight;

    public SyntheticImgcBuilder(
        int width = 20,
        int height = 20,
        int tileWidth = 10,
        int tileHeight = 10,
        SyntheticImgcPixelFormat pixelFormat = SyntheticImgcPixelFormat.Rgba8888,
        SyntheticImgcCompression compression = SyntheticImgcCompression.None)
    {
        SetDimensions(width, height);
        SetTileSize(tileWidth, tileHeight);
        PixelFormat = pixelFormat;
        Compression = compression;
    }

    public SyntheticImgcPixelFormat PixelFormat { get; private set; }

    public SyntheticImgcCompression Compression { get; private set; }

    public SyntheticImgcBuilder WithDimensions(int width, int height)
    {
        SetDimensions(width, height);
        return this;
    }

    public SyntheticImgcBuilder WithTileSize(int tileWidth, int tileHeight)
    {
        SetTileSize(tileWidth, tileHeight);
        return this;
    }

    public SyntheticImgcBuilder WithPixelFormat(SyntheticImgcPixelFormat pixelFormat)
    {
        if (!Enum.IsDefined(pixelFormat))
        {
            throw new ArgumentOutOfRangeException(nameof(pixelFormat));
        }

        PixelFormat = pixelFormat;
        return this;
    }

    public SyntheticImgcBuilder WithCompression(SyntheticImgcCompression compression)
    {
        if (!Enum.IsDefined(compression))
        {
            throw new ArgumentOutOfRangeException(nameof(compression));
        }

        Compression = compression;
        return this;
    }

    public SyntheticImgcBuilder SetCell(int x, int y, ReadOnlySpan<byte> pixels)
    {
        ValidateCellOrigin(x, y);
        var expectedLength = checked(_tileWidth * _tileHeight * BytesPerPixel(PixelFormat));
        if (pixels.Length != expectedLength)
        {
            throw new ArgumentException(
                $"The cell payload must contain exactly {expectedLength} bytes.",
                nameof(pixels));
        }

        _cells[(x, y)] = pixels.ToArray();
        return this;
    }

    public SyntheticImgcBuilder WithCell(int x, int y, ReadOnlySpan<byte> pixels) =>
        SetCell(x, y, pixels);

    public SyntheticImgcBuilder SetOpaqueCell(int x, int y)
    {
        var pixels = new byte[checked(_tileWidth * _tileHeight * BytesPerPixel(PixelFormat))];
        Array.Fill(pixels, (byte)0xFF);
        return SetCell(x, y, pixels);
    }

    public SyntheticImgcBuilder SetTransparentCell(int x, int y)
    {
        var pixels = new byte[checked(_tileWidth * _tileHeight * BytesPerPixel(PixelFormat))];
        return SetCell(x, y, pixels);
    }

    public SyntheticImgcBuilder ClearCell(int x, int y)
    {
        _cells.Remove((x, y));
        return this;
    }

    public byte[] Build()
    {
        var pixelBytes = checked(_tileWidth * _tileHeight * BytesPerPixel(PixelFormat));
        var transparentTile = new byte[pixelBytes];
        var columns = GridLength(_width, _tileWidth);
        var rows = GridLength(_height, _tileHeight);
        _ = checked(columns * rows);
        using var payload = new MemoryStream();
        Span<byte> length = stackalloc byte[sizeof(uint)];

        for (var cellY = 0; cellY < rows; cellY++)
        {
            for (var cellX = 0; cellX < columns; cellX++)
            {
                var pixels = _cells.TryGetValue((cellX, cellY), out var configured)
                    ? configured
                    : transparentTile;
                var encoded = Compression == SyntheticImgcCompression.Rle
                    ? EncodeRle(pixels, BytesPerPixel(PixelFormat))
                    : pixels;
                BinaryPrimitives.WriteUInt32LittleEndian(length, checked((uint)encoded.Length));
                payload.Write(length);
                payload.Write(encoded);
            }
        }

        if (payload.Length > uint.MaxValue)
        {
            throw new InvalidOperationException("The IMGC payload is too large for its 32-bit length field.");
        }

        var result = new byte[checked(HeaderLength + (int)payload.Length)];
        "IMGC"u8.CopyTo(result.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(4, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(6, 2), HeaderLength);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(8, 4), _width);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(12, 4), _height);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(16, 4), _tileWidth);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(20, 4), _tileHeight);
        result[24] = (byte)PixelFormat;
        result[25] = (byte)Compression;
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(28, 4), checked((uint)payload.Length));
        payload.Position = 0;
        payload.ReadExactly(result.AsSpan(HeaderLength));

        return result;
    }

    private static byte[] EncodeRle(byte[] pixels, int bytesPerPixel)
    {
        using var encoded = new MemoryStream();
        var pixelCount = pixels.Length / bytesPerPixel;
        var index = 0;
        while (index < pixelCount)
        {
            var pixel = pixels.AsSpan(index * bytesPerPixel, bytesPerPixel);
            var runLength = 1;
            while (runLength < byte.MaxValue &&
                   index + runLength < pixelCount &&
                   pixels.AsSpan((index + runLength) * bytesPerPixel, bytesPerPixel).SequenceEqual(pixel))
            {
                runLength++;
            }

            encoded.WriteByte(checked((byte)runLength));
            encoded.Write(pixel);
            index += runLength;
        }

        return encoded.ToArray();
    }

    private static int GridLength(int length, int tileLength) =>
        checked((int)(((long)length + tileLength - 1) / tileLength));

    private static int BytesPerPixel(SyntheticImgcPixelFormat pixelFormat) => pixelFormat switch
    {
        SyntheticImgcPixelFormat.Rgba8888 => 4,
        SyntheticImgcPixelFormat.Rgb888 => 3,
        SyntheticImgcPixelFormat.Rgb565 => 2,
        SyntheticImgcPixelFormat.Rgba4444 => 2,
        SyntheticImgcPixelFormat.LuminanceAlpha88 => 2,
        SyntheticImgcPixelFormat.Grayscale8 => 1,
        _ => throw new ArgumentOutOfRangeException(nameof(pixelFormat)),
    };

    private void ValidateCellOrigin(int x, int y)
    {
        if (x < 0 || x >= GridLength(_width, _tileWidth))
        {
            throw new ArgumentOutOfRangeException(nameof(x));
        }

        if (y < 0 || y >= GridLength(_height, _tileHeight))
        {
            throw new ArgumentOutOfRangeException(nameof(y));
        }
    }

    private void SetDimensions(int width, int height)
    {
        if (width <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width));
        }

        if (height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(height));
        }

        _width = width;
        _height = height;
    }

    private void SetTileSize(int tileWidth, int tileHeight)
    {
        if (tileWidth <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(tileWidth));
        }

        if (tileHeight <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(tileHeight));
        }

        _tileWidth = tileWidth;
        _tileHeight = tileHeight;
    }
}
