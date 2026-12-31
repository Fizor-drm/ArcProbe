using System.Buffers.Binary;

namespace ArcProbe.Vfs.Archives;

internal static class BlzCompression
{
    internal const string DiagnosticCode = "L5-CIA-NCCH-BLZ-001";
    internal const int FooterSize = 8;
    internal const int MaximumHeaderLength = 0x0B;
    internal const int MaximumInputBytes = 32 * 1024 * 1024;
    internal const int MaximumOutputBytes = 64 * 1024 * 1024;

    private const string DefaultRemediationHint =
        "Provide a valid BLZ-compressed ExeFS .code stream with a consistent footer, distances, and bounded output size.";

    internal static byte[] Decompress(
        ReadOnlySpan<byte> compressed,
        string location,
        int maxOutputBytes = MaximumOutputBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(location);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxOutputBytes);
        cancellationToken.ThrowIfCancellationRequested();

        if (compressed.Length < FooterSize)
        {
            throw CreateException(
                location,
                $"at least {FooterSize} bytes containing a BLZ footer",
                $"{compressed.Length} bytes");
        }

        if (compressed.Length > MaximumInputBytes)
        {
            throw CreateException(
                location,
                $"BLZ input length <= {MaximumInputBytes} bytes",
                $"{compressed.Length} bytes");
        }

        var footer = compressed.Slice(compressed.Length - FooterSize, FooterSize);
        var bufferTopAndBottom = BinaryPrimitives.ReadUInt32LittleEndian(footer[0..4]);
        var extraSize = BinaryPrimitives.ReadUInt32LittleEndian(footer[4..8]);

        var headerLength = (int)(bufferTopAndBottom >> 24);
        var compressedLength = (int)(bufferTopAndBottom & 0x00FFFFFFu);

        if (compressedLength == 0 ||
            headerLength < FooterSize ||
            headerLength > MaximumHeaderLength ||
            headerLength > compressedLength ||
            compressedLength > compressed.Length)
        {
            throw CreateException(
                location,
                $"valid BLZ footer with headerLength in [{FooterSize}, {MaximumHeaderLength}] (<= compressedLength) and compressedLength in [1, {compressed.Length}]",
                $"headerLength={headerLength}, compressedLength={compressedLength}, inputLength={compressed.Length}");
        }

        var prefixLength = compressed.Length - compressedLength;
        long decompressedLengthLong;
        try
        {
            decompressedLengthLong = checked((long)compressed.Length + extraSize);
        }
        catch (OverflowException ex)
        {
            throw new CiaFormatException(
                DiagnosticCode,
                location,
                "BLZ decompressed size that fits in signed 64-bit integer",
                $"overflow for inputLength={compressed.Length} + extraSize={extraSize}",
                DefaultRemediationHint,
                ex);
        }

        if (decompressedLengthLong > maxOutputBytes)
        {
            throw CreateException(
                location,
                $"BLZ decompressed size <= {maxOutputBytes} bytes",
                $"{decompressedLengthLong} bytes");
        }

        if (decompressedLengthLong < prefixLength)
        {
            throw CreateException(
                location,
                $"BLZ decompressed size >= prefix length {prefixLength}",
                $"{decompressedLengthLong} bytes");
        }

        var decompressedLength = checked((int)decompressedLengthLong);
        var output = new byte[decompressedLength];
        if (prefixLength > 0)
        {
            compressed[..prefixLength].CopyTo(output.AsSpan(0, prefixLength));
        }

        var inPos = compressed.Length - headerLength;
        var outPos = decompressedLength;

        while (outPos > prefixLength)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (inPos <= prefixLength)
            {
                throw CreateException(
                    location,
                    "BLZ flag byte before start of compressed region",
                    $"truncated input at inPos={inPos}, outPos={outPos}, prefixLength={prefixLength}");
            }

            var flags = compressed[--inPos];
            for (var bit = 0; bit < 8 && outPos > prefixLength; bit++)
            {
                if ((flags & (0x80 >> bit)) == 0)
                {
                    if (inPos <= prefixLength)
                    {
                        throw CreateException(
                            location,
                            "BLZ literal byte before start of compressed region",
                            $"truncated literal at inPos={inPos}, outPos={outPos}");
                    }

                    output[--outPos] = compressed[--inPos];
                }
                else
                {
                    if (inPos - prefixLength < 2)
                    {
                        throw CreateException(
                            location,
                            "2-byte BLZ backward-reference token",
                            $"truncated token with {inPos - prefixLength} bytes remaining");
                    }

                    var high = compressed[--inPos];
                    var low = compressed[--inPos];
                    var length = (high >> 4) + 3;
                    var distance = (((high & 0x0F) << 8) | low) + 3;

                    if (outPos - prefixLength < length)
                    {
                        throw CreateException(
                            location,
                            $"at least {length} remaining output bytes before prefix",
                            $"only {outPos - prefixLength} bytes remaining at outPos={outPos}");
                    }

                    for (var i = 0; i < length; i++)
                    {
                        var dstIndex = outPos - 1;
                        var srcIndex = checked(dstIndex + distance);
                        if (srcIndex >= decompressedLength)
                        {
                            throw CreateException(
                                location,
                                $"backward distance within emitted output (< {decompressedLength})",
                                $"srcIndex={srcIndex} (dstIndex={dstIndex}, distance={distance})");
                        }

                        output[dstIndex] = output[srcIndex];
                        outPos = dstIndex;
                    }
                }
            }
        }

        if (inPos != prefixLength)
        {
            throw CreateException(
                location,
                $"compressed stream to end exactly at prefixLength={prefixLength}",
                $"inPos={inPos} remaining unconsumed bytes");
        }

        return output;
    }

    private static CiaFormatException CreateException(string location, string expected, string actual)
    {
        return new CiaFormatException(
            DiagnosticCode,
            location,
            expected,
            actual,
            DefaultRemediationHint);
    }
}
