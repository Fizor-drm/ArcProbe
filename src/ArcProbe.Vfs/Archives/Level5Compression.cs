using System.Buffers.Binary;

namespace ArcProbe.Vfs.Archives;

public static class Level5CompressionDecoder
{
    private const int HeaderLength = sizeof(uint);
    private const string ExpectedFormat = "Level-5 compressed stream";

    public static byte[] Decode(
        ReadOnlySpan<byte> stream,
        int maximumOutputBytes,
        CancellationToken cancellationToken)
    {
        return DecodeCore(
            stream,
            maximumOutputBytes,
            allowTrailingBytes: false,
            cancellationToken).Bytes;
    }

    internal static Level5DecodedStream DecodeWithUsage(
        ReadOnlySpan<byte> stream,
        int maximumOutputBytes,
        CancellationToken cancellationToken)
    {
        return DecodeCore(
            stream,
            maximumOutputBytes,
            allowTrailingBytes: true,
            cancellationToken);
    }

    private static Level5DecodedStream DecodeCore(
        ReadOnlySpan<byte> stream,
        int maximumOutputBytes,
        bool allowTrailingBytes,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maximumOutputBytes);
        cancellationToken.ThrowIfCancellationRequested();

        if (stream.Length < HeaderLength)
        {
            throw Failure("compressed stream header is truncated", 0);
        }

        var header = BinaryPrimitives.ReadUInt32LittleEndian(stream);
        var method = (int)(header & 0x7u);
        var declaredOutputBytes = header >> 3;
        if (declaredOutputBytes > (uint)maximumOutputBytes)
        {
            throw Failure(
                $"declared output size {declaredOutputBytes} exceeds configured maximum {maximumOutputBytes}",
                0);
        }

        if (method > 4)
        {
            throw Failure($"compression method {method} is unsupported", 0);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var outputLength = checked((int)declaredOutputBytes);
        var payload = stream[HeaderLength..];
        var decoded = method switch
        {
            0 => DecodeNone(payload, outputLength, allowTrailingBytes),
            1 => DecodeLz10(payload, outputLength, cancellationToken),
            2 => DecodeHuffman(payload, outputLength, nibbles: true, cancellationToken),
            3 => DecodeHuffman(payload, outputLength, nibbles: false, cancellationToken),
            4 => DecodeRle(payload, outputLength, cancellationToken),
            _ => throw new InvalidOperationException("The supported compression method dispatch is incomplete."),
        };
        return new Level5DecodedStream(
            decoded.Bytes,
            checked(HeaderLength + decoded.PayloadBytesConsumed));
    }

    private static DecodedPayload DecodeNone(
        ReadOnlySpan<byte> source,
        int outputLength,
        bool allowTrailingBytes)
    {
        if (source.Length < outputLength || (!allowTrailingBytes && source.Length != outputLength))
        {
            throw Failure(
                $"uncompressed payload size {source.Length} does not match declared output size {outputLength}",
                HeaderLength);
        }

        return new DecodedPayload(source[..outputLength].ToArray(), outputLength);
    }

    private static DecodedPayload DecodeLz10(
        ReadOnlySpan<byte> source,
        int outputLength,
        CancellationToken cancellationToken)
    {
        var output = new byte[outputLength];
        var inputPosition = 0;
        var written = 0;
        while (written < outputLength)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequireAvailable(source, inputPosition, 1, "LZ10 payload", cancellationToken);
            var flags = source[inputPosition];
            inputPosition = checked(inputPosition + 1);

            for (var bit = 7; bit >= 0 && written < outputLength; bit = checked(bit - 1))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if ((flags & (1 << bit)) == 0)
                {
                    RequireAvailable(source, inputPosition, 1, "LZ10 payload", cancellationToken);
                    output[written] = source[inputPosition];
                    written = checked(written + 1);
                    inputPosition = checked(inputPosition + 1);
                    continue;
                }

                RequireAvailable(source, inputPosition, 2, "LZ10 payload", cancellationToken);
                var first = source[inputPosition];
                var second = source[checked(inputPosition + 1)];
                inputPosition = checked(inputPosition + 2);
                var length = checked((first >> 4) + 3);
                var encodedDistance = checked(((first & 0x0f) << 8) | second);
                var distance = checked(encodedDistance + 1);
                if (distance > written)
                {
                    throw Failure(
                        $"LZ10 back-reference distance {distance} exceeds produced output size {written}",
                        checked(HeaderLength + inputPosition - 2));
                }

                var remaining = checked(outputLength - written);
                var copyLength = Math.Min(length, remaining);
                for (var copied = 0; copied < copyLength; copied = checked(copied + 1))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    output[written] = output[checked(written - distance)];
                    written = checked(written + 1);
                }
            }
        }

        return new DecodedPayload(output, inputPosition);
    }

    private static DecodedPayload DecodeHuffman(
        ReadOnlySpan<byte> source,
        int outputLength,
        bool nibbles,
        CancellationToken cancellationToken)
    {
        if (source.Length < 2)
        {
            throw Failure("Huffman tree is truncated", HeaderLength);
        }

        var treeNodeCount = source[0];
        if (treeNodeCount == 0)
        {
            throw Failure("Huffman tree is empty", HeaderLength);
        }

        var treeLength = checked(treeNodeCount * 2);
        RequireAvailable(source, 2, treeLength, "Huffman tree", cancellationToken);
        var rootFlags = source[1];
        var tree = source.Slice(2, treeLength);
        var maximumSymbol = nibbles ? 0x0f : 0xff;
        ValidateHuffmanTree(
            tree,
            treeNodeCount,
            rootFlags,
            maximumSymbol,
            nibbles,
            cancellationToken);

        var bitstreamOffset = checked(2 + treeLength);
        var bits = new MsbBitReader(source, bitstreamOffset, cancellationToken);
        var output = new byte[outputLength];
        for (var index = 0; index < outputLength; index = checked(index + 1))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!nibbles)
            {
                output[index] = checked((byte)DecodeSymbol(
                    tree,
                    treeNodeCount,
                    rootFlags,
                    ref bits,
                    maximumSymbol,
                    nibbles,
                    cancellationToken));
                continue;
            }

            var low = DecodeSymbol(
                tree,
                treeNodeCount,
                rootFlags,
                ref bits,
                maximumSymbol,
                nibbles,
                cancellationToken);
            var high = DecodeSymbol(
                tree,
                treeNodeCount,
                rootFlags,
                ref bits,
                maximumSymbol,
                nibbles,
                cancellationToken);
            output[index] = checked((byte)(low | (high << 4)));
        }

        return new DecodedPayload(output, bits.ConsumedBytes);
    }

    private static void ValidateHuffmanTree(
        ReadOnlySpan<byte> tree,
        int treeNodeCount,
        byte rootFlags,
        int maximumSymbol,
        bool nibbles,
        CancellationToken cancellationToken)
    {
        var pending = new Stack<HuffmanNodeState>();
        pending.Push(new HuffmanNodeState(0, rootFlags, 0));
        var visited = new HashSet<HuffmanNodeKey>();
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var node = pending.Pop();
            if (node.Pair < 0 || node.Pair >= treeNodeCount)
            {
                throw Failure("Huffman tree child node is outside the encoded tree", HeaderLength);
            }

            if (node.Depth >= treeNodeCount)
            {
                throw Failure("Huffman tree contains a cycle or is too deep", HeaderLength);
            }

            if (!visited.Add(new HuffmanNodeKey(node.Pair, node.Flags)))
            {
                continue;
            }
            for (var branch = 0; branch < 2; branch = checked(branch + 1))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var treeOffset = checked(node.Pair * 2 + branch);
                var value = tree[treeOffset];
                var leafFlag = branch == 0 ? 0x80 : 0x40;
                if ((node.Flags & leafFlag) != 0)
                {
                    if (value > maximumSymbol)
                    {
                        var methodName = nibbles ? "Huffman4" : "Huffman8";
                        throw Failure(
                            $"{methodName} leaf symbol {value} exceeds the maximum {maximumSymbol}",
                            HeaderLength);
                    }

                    continue;
                }

                var childPair = checked(node.Pair + 1 + (value & 0x3f));
                if (childPair >= treeNodeCount)
                {
                    throw Failure(
                        "Huffman tree child node is outside the encoded tree",
                        HeaderLength);
                }

                pending.Push(new HuffmanNodeState(
                    childPair,
                    value,
                    checked(node.Depth + 1)));
            }
        }
    }

    private static int DecodeSymbol(
        ReadOnlySpan<byte> tree,
        int treeNodeCount,
        byte rootFlags,
        ref MsbBitReader bits,
        int maximumSymbol,
        bool nibbles,
        CancellationToken cancellationToken)
    {
        var pair = 0;
        var flags = rootFlags;
        for (var depth = 0; depth < treeNodeCount; depth = checked(depth + 1))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var branch = bits.ReadBit();
            var treeOffset = checked(pair * 2 + branch);
            var value = tree[treeOffset];
            var leafFlag = branch == 0 ? 0x80 : 0x40;
            if ((flags & leafFlag) != 0)
            {
                if (value > maximumSymbol)
                {
                    var methodName = nibbles ? "Huffman4" : "Huffman8";
                    throw Failure(
                        $"{methodName} leaf symbol {value} exceeds the maximum {maximumSymbol}",
                        HeaderLength);
                }

                return value;
            }

            pair = checked(pair + 1 + (value & 0x3f));
            if (pair >= treeNodeCount)
            {
                throw Failure("Huffman tree child node is outside the encoded tree", HeaderLength);
            }

            flags = value;
        }

        throw Failure("Huffman tree contains a cycle or is too deep", HeaderLength);
    }

    private static DecodedPayload DecodeRle(
        ReadOnlySpan<byte> source,
        int outputLength,
        CancellationToken cancellationToken)
    {
        var output = new byte[outputLength];
        var inputPosition = 0;
        var written = 0;
        while (written < outputLength)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequireAvailable(source, inputPosition, 1, "RLE payload", cancellationToken);
            var flag = source[inputPosition];
            inputPosition = checked(inputPosition + 1);
            var remaining = checked(outputLength - written);

            if ((flag & 0x80) != 0)
            {
                var runLength = checked((flag & 0x7f) + 3);
                if (runLength > remaining)
                {
                    throw Failure(
                        $"RLE repeated run length {runLength} exceeds remaining output size {remaining}",
                        checked(HeaderLength + inputPosition - 1));
                }

                RequireAvailable(source, inputPosition, 1, "RLE payload", cancellationToken);
                var value = source[inputPosition];
                inputPosition = checked(inputPosition + 1);
                for (var copied = 0; copied < runLength; copied = checked(copied + 1))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    output[written] = value;
                    written = checked(written + 1);
                }

                continue;
            }

            var literalLength = checked(flag + 1);
            if (literalLength > remaining)
            {
                throw Failure(
                    $"RLE literal run length {literalLength} exceeds remaining output size {remaining}",
                    checked(HeaderLength + inputPosition - 1));
            }

            RequireAvailable(source, inputPosition, literalLength, "RLE payload", cancellationToken);
            for (var copied = 0; copied < literalLength; copied = checked(copied + 1))
            {
                cancellationToken.ThrowIfCancellationRequested();
                output[written] = source[checked(inputPosition + copied)];
                written = checked(written + 1);
            }

            inputPosition = checked(inputPosition + literalLength);
        }

        return new DecodedPayload(output, inputPosition);
    }

    private static void RequireAvailable(
        ReadOnlySpan<byte> source,
        int offset,
        int count,
        string sectionName,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (offset < 0 || count < 0 || offset > source.Length || count > source.Length - offset)
        {
            var streamOffset = offset >= 0 && offset <= int.MaxValue - HeaderLength
                ? checked(HeaderLength + offset)
                : int.MaxValue;
            throw Failure($"{sectionName} is truncated", streamOffset);
        }
    }

    private static ArchiveFormatException Failure(string actual, int streamOffset)
    {
        return new ArchiveFormatException(
            ExpectedFormat,
            $"compression+0x{streamOffset:X}",
            $"{actual} at stream byte offset {streamOffset}");
    }

    private readonly record struct HuffmanNodeState(int Pair, byte Flags, int Depth);

    private readonly record struct HuffmanNodeKey(int Pair, byte Flags);

    private readonly record struct DecodedPayload(byte[] Bytes, int PayloadBytesConsumed);

    private ref struct MsbBitReader
    {
        private readonly ReadOnlySpan<byte> _source;
        private readonly CancellationToken _cancellationToken;
        private int _position;
        private uint _word;
        private int _remaining;

        public MsbBitReader(
            ReadOnlySpan<byte> source,
            int position,
            CancellationToken cancellationToken)
        {
            _source = source;
            _position = position;
            _cancellationToken = cancellationToken;
        }

        public int ReadBit()
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (_remaining == 0)
            {
                RequireAvailable(
                    _source,
                    _position,
                    sizeof(uint),
                    "Huffman bitstream",
                    _cancellationToken);
                _word = BinaryPrimitives.ReadUInt32LittleEndian(_source.Slice(_position, sizeof(uint)));
                _position = checked(_position + sizeof(uint));
                _remaining = 32;
            }

            var bit = (int)((_word >> 31) & 1);
            _word <<= 1;
            _remaining = checked(_remaining - 1);
            return bit;
        }

        public int ConsumedBytes => _position;
    }
}

internal readonly record struct Level5DecodedStream(byte[] Bytes, int ConsumedInputBytes);
