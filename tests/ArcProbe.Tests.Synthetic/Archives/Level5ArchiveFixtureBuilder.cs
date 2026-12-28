using System.Buffers.Binary;

namespace ArcProbe.Tests.Synthetic.Archives;

public static class Level5ArchiveFixtureBuilder
{
    private const int HeaderLength = sizeof(uint);
    private const int MaximumDeclaredOutputBytes = 0x1fffffff;

    public static byte[] CreateNone(ReadOnlySpan<byte> content)
    {
        return CreateStream(0, content.Length, content);
    }

    public static byte[] CreateLz10(ReadOnlySpan<byte> content)
    {
        using var payload = new MemoryStream();
        for (var position = 0; position < content.Length; position = checked(position + 8))
        {
            var count = Math.Min(8, content.Length - position);
            payload.WriteByte(0);
            payload.Write(content[position..checked(position + count)]);
        }

        return CreateStream(1, content.Length, payload.ToArray());
    }

    public static byte[] CreateLz10BackReference(
        ReadOnlySpan<byte> literals,
        int distance,
        int matchLength)
    {
        if (literals.Length > 7)
        {
            throw new ArgumentOutOfRangeException(
                nameof(literals),
                "The synthetic back-reference fixture supports at most seven literals.");
        }

        if (distance < 1 || distance > literals.Length || distance > 0x1000)
        {
            throw new ArgumentOutOfRangeException(nameof(distance));
        }

        if (matchLength is < 3 or > 18)
        {
            throw new ArgumentOutOfRangeException(nameof(matchLength));
        }

        var encodedDistance = checked(distance - 1);
        var payload = new byte[checked(3 + literals.Length)];
        payload[0] = checked((byte)(1 << (7 - literals.Length)));
        literals.CopyTo(payload.AsSpan(1));
        payload[checked(1 + literals.Length)] = checked((byte)(((matchLength - 3) << 4) | (encodedDistance >> 8)));
        payload[checked(2 + literals.Length)] = checked((byte)encodedDistance);
        return CreateStream(1, checked(literals.Length + matchLength), payload);
    }

    public static byte[] CreateHuffman4(ReadOnlySpan<byte> content)
    {
        return CreateHuffman(content, nibbles: true);
    }

    public static byte[] CreateHuffman8(ReadOnlySpan<byte> content)
    {
        return CreateHuffman(content, nibbles: false);
    }

    public static byte[] CreateRle(ReadOnlySpan<byte> content)
    {
        using var payload = new MemoryStream();
        for (var position = 0; position < content.Length; position = checked(position + 128))
        {
            var count = Math.Min(128, content.Length - position);
            payload.WriteByte(checked((byte)(count - 1)));
            payload.Write(content[position..checked(position + count)]);
        }

        return CreateStream(4, content.Length, payload.ToArray());
    }

    public static byte[] CreateStream(int method, int declaredOutputBytes, ReadOnlySpan<byte> payload)
    {
        if (method is < 0 or > 7)
        {
            throw new ArgumentOutOfRangeException(nameof(method));
        }

        if (declaredOutputBytes is < 0 or > MaximumDeclaredOutputBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(declaredOutputBytes));
        }

        var stream = new byte[checked(HeaderLength + payload.Length)];
        BinaryPrimitives.WriteUInt32LittleEndian(
            stream,
            checked(((uint)declaredOutputBytes << 3) | (uint)method));
        payload.CopyTo(stream.AsSpan(HeaderLength));
        return stream;
    }

    private static byte[] CreateHuffman(ReadOnlySpan<byte> content, bool nibbles)
    {
        var symbolLimit = nibbles ? 16 : 256;
        var frequencies = new int[symbolLimit];
        foreach (var value in content)
        {
            if (nibbles)
            {
                frequencies[value & 0x0f] = checked(frequencies[value & 0x0f] + 1);
                frequencies[value >> 4] = checked(frequencies[value >> 4] + 1);
            }
            else
            {
                frequencies[value] = checked(frequencies[value] + 1);
            }
        }

        var symbols = Enumerable.Range(0, symbolLimit)
            .Where(symbol => frequencies[symbol] > 0)
            .Select(symbol => (byte)symbol)
            .ToArray();
        if (symbols.Length == 0)
        {
            symbols = [0, 1];
        }
        else if (symbols.Length == 1)
        {
            symbols = [symbols[0], symbols[0]];
        }

        var internalNodeCount = checked(symbols.Length - 1);
        var tree = new byte[checked(internalNodeCount * 2)];
        var codes = new Dictionary<byte, byte[]>();
        for (var index = 0; index < symbols.Length - 1; index = checked(index + 1))
        {
            var code = new byte[checked(index + 1)];
            Array.Fill(code, (byte)1, 0, index);
            code[index] = 0;
            codes.TryAdd(symbols[index], code);
            tree[checked(index * 2)] = symbols[index];
            tree[checked(index * 2 + 1)] = index == internalNodeCount - 1
                ? symbols[checked(index + 1)]
                : index == internalNodeCount - 2
                    ? (byte)0xc0
                    : (byte)0x80;
        }

        var lastCode = new byte[internalNodeCount];
        Array.Fill(lastCode, (byte)1);
        codes.TryAdd(symbols[^1], lastCode);
        var totalBits = 0L;
        foreach (var value in content)
        {
            totalBits = checked(totalBits + GetCode(codes, nibbles ? value & 0x0f : value).Length);
            if (nibbles)
            {
                totalBits = checked(totalBits + GetCode(codes, value >> 4).Length);
            }
        }

        var wordCount = checked((int)(checked(totalBits + 31) / 32));
        var payload = new byte[checked(2 + tree.Length + wordCount * sizeof(uint))];
        payload[0] = checked((byte)internalNodeCount);
        payload[1] = internalNodeCount == 1 ? (byte)0xc0 : (byte)0x80;
        tree.CopyTo(payload, 2);
        var writer = new MsbBitWriter(payload.AsSpan(checked(2 + tree.Length)));
        foreach (var value in content)
        {
            writer.WriteCode(GetCode(codes, nibbles ? value & 0x0f : value));
            if (nibbles)
            {
                writer.WriteCode(GetCode(codes, value >> 4));
            }
        }

        writer.Finish();
        return CreateStream(nibbles ? 2 : 3, content.Length, payload);
    }

    private static byte[] GetCode(IReadOnlyDictionary<byte, byte[]> codes, int symbol)
    {
        return codes[checked((byte)symbol)];
    }

    private ref struct MsbBitWriter
    {
        private readonly Span<byte> _destination;
        private int _position;
        private uint _word;
        private int _bitCount;

        public MsbBitWriter(Span<byte> destination)
        {
            _destination = destination;
        }

        public void WriteCode(ReadOnlySpan<byte> bits)
        {
            foreach (var bit in bits)
            {
                _word = (_word << 1) | bit;
                _bitCount = checked(_bitCount + 1);
                if (_bitCount == 32)
                {
                    FlushWord();
                }
            }
        }

        public void Finish()
        {
            if (_bitCount == 0)
            {
                return;
            }

            _word <<= 32 - _bitCount;
            FlushWord();
        }

        private void FlushWord()
        {
            BinaryPrimitives.WriteUInt32LittleEndian(_destination[_position..], _word);
            _position = checked(_position + sizeof(uint));
            _word = 0;
            _bitCount = 0;
        }
    }
}
