using System.Buffers.Binary;
using ArcProbe.Vfs.Archives;

namespace ArcProbe.Vfs.Tests.Archives;

public sealed class BlzCompressionTests
{
    [Fact]
    public void Decompress_DecodesLiteralsAndBackwardReferences()
    {
        var original = BuildPatternWithRepeats();
        var compressed = EncodeBlzFixture(original, extraFooterPadding: 0);

        var decoded = BlzCompression.Decompress(compressed, "exefs/code.bin");

        Assert.Equal(original, decoded);
    }

    [Fact]
    public void Decompress_HandlesFooterPaddingBytes()
    {
        var original = BuildPatternWithRepeats();
        var compressed = EncodeBlzFixture(original, extraFooterPadding: 3);

        var decoded = BlzCompression.Decompress(compressed, "exefs/code.bin");

        Assert.Equal(original, decoded);
    }

    [Fact]
    public void Decompress_CopiesUncompressedPrefixVerbatim()
    {
        var prefix = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 0x10, 0x20, 0x30, 0x40 };
        var tail = new byte[64]; for (var i = 0; i < tail.Length; i++) tail[i] = (byte)(0xA0 + (i % 4));
        var original = new byte[prefix.Length + tail.Length];
        prefix.CopyTo(original, 0);
        tail.CopyTo(original, prefix.Length);

        var compressed = EncodeBlzFixture(original, prefixLength: prefix.Length);

        var decoded = BlzCompression.Decompress(compressed, "exefs/code.bin");

        Assert.Equal(original, decoded);
    }

    [Fact]
    public void Decompress_HandlesOverlappingBackwardReferenceWithDistanceThree()
    {
        var original = new byte[36];
        for (var i = 0; i < original.Length; i++)
        {
            original[i] = (byte)(0x11 + (i % 3));
        }

        // Backward stream bytes (in forward file order):
        //   [0x00, 0xC0, 0x00, 0xF0, 0x11, 0x12, 0x13, 0x18]
        // Flags 0x18 = 0001_1000: 3 literals (0x13, 0x12, 0x11), back-ref len=18 disp=3, back-ref len=15 disp=3.
        var compressed = new byte[16];
        byte[] stream = [0x00, 0xC0, 0x00, 0xF0, 0x11, 0x12, 0x13, 0x18];
        stream.CopyTo(compressed, 0);
        WriteFooter(compressed.AsSpan(8, 8), headerLength: 8, compressedLength: 16, extraSize: 20);

        var decoded = BlzCompression.Decompress(compressed, "exefs/code.bin");

        Assert.Equal(original, decoded);
    }

    [Fact]
    public void Decompress_RejectsShortInputWithoutFooter()
    {
        var ex = Assert.Throws<CiaFormatException>(() =>
            BlzCompression.Decompress(new byte[7], "exefs/code.bin"));

        Assert.Equal("L5-CIA-NCCH-BLZ-001", ex.DiagnosticCode);
    }

    [Theory]
    [InlineData(7, 16, 4)]   // headerLen < 8
    [InlineData(12, 16, 4)]  // headerLen > 0x0B
    [InlineData(16, 16, 4)]  // headerLen > 0x0B and == compressedLen
    [InlineData(17, 16, 4)]  // headerLen > compressedLen
    [InlineData(8, 0, 4)]    // compressedLen == 0
    [InlineData(8, 17, 4)]   // compressedLen > input length
    public void Decompress_RejectsInvalidFooter(int headerLen, int compressedLen, int extraSize)
    {
        var input = new byte[16];
        WriteFooter(input.AsSpan(8, 8), headerLen, compressedLen, extraSize);

        var ex = Assert.Throws<CiaFormatException>(() =>
            BlzCompression.Decompress(input, "exefs/code.bin"));

        Assert.Equal("L5-CIA-NCCH-BLZ-001", ex.DiagnosticCode);
    }

    [Fact]
    public void Decompress_RejectsHeaderLengthAbove0x0BEvenWhenStreamIsOtherwiseValid()
    {
        var original = BuildPatternWithRepeats();
        var compressed = EncodeBlzFixture(original, extraFooterPadding: 4); // headerLength = 12 (0x0C)

        var ex = Assert.Throws<CiaFormatException>(() =>
            BlzCompression.Decompress(compressed, "exefs/code.bin"));

        Assert.Equal("L5-CIA-NCCH-BLZ-001", ex.DiagnosticCode);
        Assert.Contains("headerLength=12", ex.Actual, StringComparison.Ordinal);
    }

    [Fact]
    public void Decompress_RejectsInvalidBackwardDistanceBeyondOutputEnd()
    {
        // One back-reference token right at the start of decoding -> distance 3 exceeds 0 emitted bytes.
        var input = new byte[11];
        input[0] = 0x00; // low
        input[1] = 0x00; // high: len=3, disp=3
        input[2] = 0x80; // flag: bit 7 is back-ref
        WriteFooter(input.AsSpan(3, 8), headerLength: 8, compressedLength: 11, extraSize: 0);

        var ex = Assert.Throws<CiaFormatException>(() =>
            BlzCompression.Decompress(input, "exefs/code.bin"));

        Assert.Equal("L5-CIA-NCCH-BLZ-001", ex.DiagnosticCode);
    }

    [Fact]
    public void Decompress_RejectsOutputExceedingLimit()
    {
        var original = BuildPatternWithRepeats();
        var compressed = EncodeBlzFixture(original);

        var ex = Assert.Throws<CiaFormatException>(() =>
            BlzCompression.Decompress(compressed, "exefs/code.bin", maxOutputBytes: original.Length - 1));

        Assert.Equal("L5-CIA-NCCH-BLZ-001", ex.DiagnosticCode);
    }

    [Fact]
    public void Decompress_RejectsExtraSizeOverflowingOutputLimit()
    {
        var input = new byte[10];
        BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(2, 4), (8u << 24) | 10u);
        BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(6, 4), uint.MaxValue);

        var ex = Assert.Throws<CiaFormatException>(() =>
            BlzCompression.Decompress(input, "exefs/code.bin"));

        Assert.Equal("L5-CIA-NCCH-BLZ-001", ex.DiagnosticCode);
    }

    [Fact]
    public void Decompress_RejectsTruncatedLiteralStream()
    {
        var input = new byte[10];
        input[0] = 0x42; // 1 literal byte
        input[1] = 0x00; // all literals
        WriteFooter(input.AsSpan(2, 8), headerLength: 8, compressedLength: 10, extraSize: 1);

        var ex = Assert.Throws<CiaFormatException>(() =>
            BlzCompression.Decompress(input, "exefs/code.bin"));

        Assert.Equal("L5-CIA-NCCH-BLZ-001", ex.DiagnosticCode);
    }

    [Fact]
    public void Decompress_RejectsTruncatedBackReferenceToken()
    {
        var input = new byte[10];
        input[0] = 0x00; // only 1 byte
        input[1] = 0x80; // flag: back-ref
        WriteFooter(input.AsSpan(2, 8), headerLength: 8, compressedLength: 10, extraSize: 2);

        var ex = Assert.Throws<CiaFormatException>(() =>
            BlzCompression.Decompress(input, "exefs/code.bin"));

        Assert.Equal("L5-CIA-NCCH-BLZ-001", ex.DiagnosticCode);
    }

    [Fact]
    public void Decompress_RejectsOutputUnderflowOnBackReference()
    {
        var underflow = new byte[16];
        // Stream: [0x00, 0xF0 (len=18), 0x11, 0x12, 0x13, 0x10 (3 lits then len=18)]
        // prefixLen = 0, decompressedLen = 16 -> after 3 lits only 13 output bytes remain, len=18 underflows.
        byte[] badStream = [0x00, 0xF0, 0x11, 0x12, 0x13, 0x10];
        badStream.CopyTo(underflow, 2);
        WriteFooter(underflow.AsSpan(8, 8), headerLength: 8, compressedLength: 16, extraSize: 0);

        var ex = Assert.Throws<CiaFormatException>(() =>
            BlzCompression.Decompress(underflow, "exefs/code.bin"));

        Assert.Equal("L5-CIA-NCCH-BLZ-001", ex.DiagnosticCode);
    }

    [Fact]
    public void Decompress_HonorsCancellationToken()
    {
        var compressed = EncodeBlzFixture(BuildPatternWithRepeats());
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(() =>
            BlzCompression.Decompress(compressed, "exefs/code.bin", cancellationToken: cts.Token));
    }

    internal static byte[] EncodeBlzFixture(byte[] original, int prefixLength = 0, int extraFooterPadding = 0)
    {
        var stream = new List<byte>();
        var pos = original.Length;
        while (pos > prefixLength)
        {
            var flagIndex = stream.Count;
            stream.Add(0);
            byte flags = 0;

            for (var bit = 0; bit < 8 && pos > prefixLength; bit++)
            {
                var bestLength = 0;
                var bestDistance = 0;
                var maxLen = Math.Min(18, pos - prefixLength);
                if (maxLen >= 3)
                {
                    var maxDist = Math.Min(4098, original.Length - pos);
                    for (var dist = 3; dist <= maxDist; dist++)
                    {
                        var matchLen = 0;
                        while (matchLen < maxLen &&
                               original[pos - 1 - matchLen] == original[pos - 1 - matchLen + dist])
                        {
                            matchLen++;
                        }

                        if (matchLen >= 3 && matchLen > bestLength)
                        {
                            bestLength = matchLen;
                            bestDistance = dist;
                            if (bestLength == 18)
                            {
                                break;
                            }
                        }
                    }
                }

                if (bestLength >= 3)
                {
                    flags |= (byte)(0x80 >> bit);
                    var encodedLength = bestLength - 3;
                    var encodedDistance = bestDistance - 3;
                    stream.Add((byte)((encodedLength << 4) | (encodedDistance >> 8)));
                    stream.Add((byte)(encodedDistance & 0xFF));
                    pos -= bestLength;
                }
                else
                {
                    stream.Add(original[--pos]);
                }
            }

            stream[flagIndex] = flags;
        }

        stream.Reverse();

        var headerLength = 8 + extraFooterPadding;
        var compressedLength = stream.Count + headerLength;
        var totalLength = prefixLength + compressedLength;
        var result = new byte[totalLength];
        original.AsSpan(0, prefixLength).CopyTo(result);
        stream.CopyTo(result, prefixLength);
        for (var i = 0; i < extraFooterPadding; i++)
        {
            result[prefixLength + stream.Count + i] = 0xFF;
        }

        var extraSize = original.Length - totalLength;
        if (extraSize < 0)
        {
            throw new InvalidOperationException(
                $"Test fixture did not compress (orig={original.Length}, total={totalLength}).");
        }

        WriteFooter(result.AsSpan(totalLength - 8, 8), headerLength, compressedLength, extraSize);
        return result;
    }

    internal static byte[] BuildPatternWithRepeats()
    {
        var data = new byte[128];
        for (var i = 0; i < data.Length; i++)
        {
            data[i] = i switch
            {
                < 16 => (byte)(0x30 + i),
                < 64 => (byte)(0x30 + (i % 8)),
                < 96 => 0x5A,
                _ => (byte)(0x70 + (i % 16)),
            };
        }

        return data;
    }

    private static void WriteFooter(Span<byte> footer, int headerLength, int compressedLength, int extraSize)
    {
        var topAndBottom = (unchecked((uint)headerLength) << 24) | (unchecked((uint)compressedLength) & 0x00FFFFFFu);
        BinaryPrimitives.WriteUInt32LittleEndian(footer[0..4], topAndBottom);
        BinaryPrimitives.WriteUInt32LittleEndian(footer[4..8], unchecked((uint)extraSize));
    }
}
