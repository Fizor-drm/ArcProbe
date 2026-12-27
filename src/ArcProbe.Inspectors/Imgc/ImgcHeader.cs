using System.Buffers.Binary;

namespace ArcProbe.Inspectors.Imgc;

public enum ImgcPixelFormat : byte
{
    Rgba8888 = 1,
    Rgb888 = 2,
    Rgb565 = 3,
    Rgba4444 = 4,
    LuminanceAlpha88 = 5,
    Grayscale8 = 6,
}

public enum ImgcCompression : byte
{
    None = 0,
    Rle = 1,
}

public sealed record ImgcHeader
{
    public const int Length = 32;
    public const ushort CurrentVersion = 1;

    public ImgcHeader(
        int width,
        int height,
        int tileWidth,
        int tileHeight,
        ImgcPixelFormat pixelFormat,
        ImgcCompression compression,
        uint payloadLength = 0)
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
        PayloadLength = payloadLength;
    }

    public int Width { get; }

    public int Height { get; }

    public int TileWidth { get; }

    public int TileHeight { get; }

    public ImgcPixelFormat PixelFormat { get; }

    public ImgcCompression Compression { get; }

    public uint PayloadLength { get; }

    public bool IsCompressed => Compression != ImgcCompression.None;

    public int BytesPerPixel => PixelFormat switch
    {
        ImgcPixelFormat.Rgba8888 => 4,
        ImgcPixelFormat.Rgb888 => 3,
        ImgcPixelFormat.Rgb565 => 2,
        ImgcPixelFormat.Rgba4444 => 2,
        ImgcPixelFormat.LuminanceAlpha88 => 2,
        ImgcPixelFormat.Grayscale8 => 1,
        _ => throw new InvalidOperationException("The IMGC pixel format is unsupported."),
    };

    public bool HasAlpha => PixelFormat is
        ImgcPixelFormat.Rgba8888 or
        ImgcPixelFormat.Rgba4444 or
        ImgcPixelFormat.LuminanceAlpha88;

    public int GridColumns => GridLength(Width, TileWidth);

    public int GridRows => GridLength(Height, TileHeight);

    public static ImgcHeader Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < Length)
        {
            throw new InvalidDataException(
                $"The IMGC header requires {Length} bytes; only {bytes.Length} bytes are available.");
        }

        if (!bytes[..4].SequenceEqual("IMGC"u8))
        {
            throw new InvalidDataException("The stream does not contain an IMGC header.");
        }

        var version = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(4, 2));
        var headerLength = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(6, 2));
        if (version != CurrentVersion)
        {
            throw new InvalidDataException($"Unsupported IMGC version {version}.");
        }

        if (headerLength != Length)
        {
            throw new InvalidDataException(
                $"The IMGC header length must be {Length}; the stream declares {headerLength}.");
        }

        var width = ReadPositiveDimension(bytes.Slice(8, 4), "width");
        var height = ReadPositiveDimension(bytes.Slice(12, 4), "height");
        var tileWidth = ReadPositiveDimension(bytes.Slice(16, 4), "tile width");
        var tileHeight = ReadPositiveDimension(bytes.Slice(20, 4), "tile height");
        var pixelFormat = (ImgcPixelFormat)bytes[24];
        if (!Enum.IsDefined(pixelFormat))
        {
            throw new InvalidDataException($"Unsupported IMGC pixel format {bytes[24]}.");
        }

        var compression = (ImgcCompression)bytes[25];
        if (!Enum.IsDefined(compression))
        {
            throw new InvalidDataException($"Unsupported IMGC compression flag {bytes[25]}.");
        }

        var payloadLength = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(28, 4));
        return new ImgcHeader(
            width,
            height,
            tileWidth,
            tileHeight,
            pixelFormat,
            compression,
            payloadLength);
    }

    private static int ReadPositiveDimension(ReadOnlySpan<byte> bytes, string name)
    {
        var value = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        if (value == 0 || value > int.MaxValue)
        {
            throw new InvalidDataException($"The IMGC {name} is outside the supported range.");
        }

        return checked((int)value);
    }

    private static int GridLength(int length, int tileLength) =>
        checked((int)(((long)length + tileLength - 1) / tileLength));
}
