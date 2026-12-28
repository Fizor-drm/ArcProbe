using ArcProbe.Tests.Synthetic.Archives;
using ArcProbe.Vfs.Archives;

namespace ArcProbe.Vfs.Tests.Archives;

public sealed class Level5CompressionTests
{
    [Fact]
    public void DecodeNoneReturnsDeclaredPayload()
    {
        byte[] expected = [0x10, 0x20, 0x30, 0x40];
        var stream = Level5ArchiveFixtureBuilder.CreateNone(expected);

        var actual = Level5CompressionDecoder.Decode(stream, expected.Length, CancellationToken.None);

        Assert.Equal(expected, actual);
        Assert.NotSame(stream, actual);
    }

    [Fact]
    public void DecodeLz10ReadsLiteralsAndBackReference()
    {
        var stream = Level5ArchiveFixtureBuilder.CreateLz10BackReference("ABC"u8, 3, 7);

        var actual = Level5CompressionDecoder.Decode(stream, 10, CancellationToken.None);

        Assert.Equal("ABCABCABCA"u8.ToArray(), actual);
    }

    [Fact]
    public void DecodeHuffman4ReadsLowNibbleThenHighNibble()
    {
        var stream = Level5ArchiveFixtureBuilder.CreateHuffman4([0x10, 0x21]);

        var actual = Level5CompressionDecoder.Decode(stream, 2, CancellationToken.None);

        Assert.Equal(new byte[] { 0x10, 0x21 }, actual);
    }

    [Fact]
    public void DecodeHuffman8ReadsWholeByteSymbols()
    {
        var stream = Level5ArchiveFixtureBuilder.CreateHuffman8([0x00, 0x01, 0x01, 0x00]);

        var actual = Level5CompressionDecoder.Decode(stream, 4, CancellationToken.None);

        Assert.Equal(new byte[] { 0x00, 0x01, 0x01, 0x00 }, actual);
    }

    [Fact]
    public void DecodeHuffman8SupportsFullByteAlphabet()
    {
        var expected = Enumerable.Range(0, 256).Select(value => checked((byte)value)).ToArray();
        var stream = Level5ArchiveFixtureBuilder.CreateHuffman8(expected);

        var actual = Level5CompressionDecoder.Decode(stream, expected.Length, CancellationToken.None);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void DecodeRleReadsLiteralAndRepeatedRuns()
    {
        var stream = Level5ArchiveFixtureBuilder.CreateStream(
            4,
            8,
            [0x82, 0x42, 0x02, 0x01, 0x02, 0x03]);

        var actual = Level5CompressionDecoder.Decode(stream, 8, CancellationToken.None);

        Assert.Equal(new byte[] { 0x42, 0x42, 0x42, 0x42, 0x42, 0x01, 0x02, 0x03 }, actual);
    }

    [Fact]
    public void DecodeRejectsDeclaredOutputAboveConfiguredLimit()
    {
        var stream = Level5ArchiveFixtureBuilder.CreateNone([0x01, 0x02, 0x03, 0x04]);

        var exception = AssertFailure(
            stream,
            3,
            "declared output size 4 exceeds configured maximum 3");

        Assert.Equal(ArchiveFormatException.DiagnosticCode, exception.Code);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    public void DecodeRejectsUnsupportedMethods(int method)
    {
        var stream = Level5ArchiveFixtureBuilder.CreateStream(method, 0, []);

        AssertFailure(stream, 0, $"compression method {method} is unsupported");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void DecodeRejectsTruncatedHeader(int length)
    {
        var stream = Level5ArchiveFixtureBuilder.CreateNone([0x01]);

        AssertFailure(stream[..length], 1, "header is truncated");
    }

    [Theory]
    [InlineData(2)]
    [InlineData(6)]
    public void DecodeNoneRejectsPayloadSizeMismatch(int payloadLength)
    {
        var stream = Level5ArchiveFixtureBuilder.CreateStream(0, 4, new byte[payloadLength]);

        AssertFailure(stream, 4, "uncompressed payload size");
    }

    [Fact]
    public void DecodeLz10RejectsBackReferenceBeforeOutputStart()
    {
        var stream = Level5ArchiveFixtureBuilder.CreateStream(1, 3, [0x80, 0x00, 0x00]);

        AssertFailure(stream, 3, "LZ10 back-reference distance 1 exceeds produced output size 0");
    }

    [Fact]
    public void DecodeLz10RejectsTruncatedPayload()
    {
        var stream = Level5ArchiveFixtureBuilder.CreateStream(1, 2, [0x00, 0x41]);

        AssertFailure(stream, 2, "LZ10 payload is truncated");
    }

    [Fact]
    public void DecodeHuffmanRejectsChildOutsideEncodedTree()
    {
        var stream = Level5ArchiveFixtureBuilder.CreateStream(
            3,
            1,
            [0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00]);

        AssertFailure(stream, 1, "Huffman tree child node is outside the encoded tree");
    }

    [Fact]
    public void DecodeHuffmanRejectsInvalidChildFlagsWhenSamePairIsReachedByAnotherPath()
    {
        var stream = Level5ArchiveFixtureBuilder.CreateStream(
            3,
            1,
            [0x02, 0x00, 0x00, 0xc0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x80]);

        AssertFailure(stream, 1, "Huffman tree child node is outside the encoded tree");
    }

    [Fact]
    public void DecodeHuffman4RejectsLeafOutsideSymbolRange()
    {
        var stream = Level5ArchiveFixtureBuilder.CreateStream(
            2,
            1,
            [0x01, 0xc0, 0x10, 0x00, 0x00, 0x00, 0x00, 0x00]);

        AssertFailure(stream, 1, "Huffman4 leaf symbol 16 exceeds the maximum 15");
    }

    [Fact]
    public void DecodeHuffmanRejectsTruncatedTree()
    {
        var stream = Level5ArchiveFixtureBuilder.CreateStream(3, 1, [0x01, 0x80, 0x00]);

        AssertFailure(stream, 1, "Huffman tree is truncated");
    }

    [Fact]
    public void DecodeHuffmanRejectsTruncatedBitstream()
    {
        var stream = Level5ArchiveFixtureBuilder.CreateStream(3, 1, [0x01, 0xc0, 0x00, 0x01]);

        AssertFailure(stream, 1, "Huffman bitstream is truncated");
    }

    [Fact]
    public void DecodeRleRejectsRepeatedRunOverflow()
    {
        var stream = Level5ArchiveFixtureBuilder.CreateStream(4, 4, [0x82, 0x42]);

        AssertFailure(stream, 4, "RLE repeated run length 5 exceeds remaining output size 4");
    }

    [Fact]
    public void DecodeRleRejectsLiteralRunOverflow()
    {
        var stream = Level5ArchiveFixtureBuilder.CreateStream(4, 2, [0x02, 0x01, 0x02, 0x03]);

        AssertFailure(stream, 4, "RLE literal run length 3 exceeds remaining output size 2");
    }

    [Fact]
    public void DecodeRleRejectsTruncatedRun()
    {
        var stream = Level5ArchiveFixtureBuilder.CreateStream(4, 3, [0x80]);

        AssertFailure(stream, 4, "RLE payload is truncated");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void DecodeHonorsCancellationBeforeReadingAnyMethod(int method)
    {
        var stream = CreateValidStream(method);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(
            () => Level5CompressionDecoder.Decode(stream, 8, cancellation.Token));
    }

    [Fact]
    public void DecodeRejectsNegativeOutputLimit()
    {
        var stream = Level5ArchiveFixtureBuilder.CreateNone([]);

        Assert.Throws<ArgumentOutOfRangeException>(
            () => Level5CompressionDecoder.Decode(stream, -1, CancellationToken.None));
    }

    private static ArchiveFormatException AssertFailure(
        byte[] stream,
        int maximumOutputBytes,
        string expectedMessage)
    {
        var exception = Assert.Throws<ArchiveFormatException>(
            () => Level5CompressionDecoder.Decode(stream, maximumOutputBytes, CancellationToken.None));

        Assert.Equal(ArchiveFormatException.DiagnosticCode, exception.Code);
        Assert.Equal(ArchiveFormatException.DiagnosticCode, exception.ToDiagnostic().Code);
        Assert.Contains(expectedMessage, exception.Message);
        return exception;
    }

    private static byte[] CreateValidStream(int method)
    {
        return method switch
        {
            0 => Level5ArchiveFixtureBuilder.CreateNone([0x10, 0x20]),
            1 => Level5ArchiveFixtureBuilder.CreateLz10([0x10, 0x20]),
            2 => Level5ArchiveFixtureBuilder.CreateHuffman4([0x10]),
            3 => Level5ArchiveFixtureBuilder.CreateHuffman8([0x10]),
            4 => Level5ArchiveFixtureBuilder.CreateRle([0x10, 0x20]),
            _ => throw new ArgumentOutOfRangeException(nameof(method)),
        };
    }
}
