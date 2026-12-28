using System.Buffers.Binary;

namespace ArcProbe.Tests.Synthetic.Archives;

public sealed class Level5XpckArchiveBuilder
{
    private const int HeaderLength = 20;
    private readonly List<MemberSpec> _members = [];
    private readonly bool _isXfsp;
    private int _nameTableMethod = 1;
    private Func<byte[], byte[]>? _nameTableTransform;
    private Func<byte[], byte[]>? _rowTableTransform;
    private IReadOnlyList<byte[]>? _payloadOrder;
    private bool _unsortedRows;
    private bool _overlappingPayloads;

    public Level5XpckArchiveBuilder(bool isXfsp = false)
    {
        _isXfsp = isXfsp;
    }

    public Level5XpckArchiveBuilder AddFile(string name, ReadOnlySpan<byte> payload)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return AddFile(System.Text.Encoding.UTF8.GetBytes(name), payload);
    }

    public Level5XpckArchiveBuilder AddFile(byte[] encodedName, ReadOnlySpan<byte> payload)
    {
        ArgumentNullException.ThrowIfNull(encodedName);
        _members.Add(new MemberSpec(encodedName.ToArray(), payload.ToArray()));
        return this;
    }

    public Level5XpckArchiveBuilder WithNameTableMethod(int method)
    {
        if (method is < 0 or > 7)
        {
            throw new ArgumentOutOfRangeException(nameof(method));
        }

        _nameTableMethod = method;
        return this;
    }

    public Level5XpckArchiveBuilder WithDecodedNameTableTransform(
        Func<byte[], byte[]> transform)
    {
        ArgumentNullException.ThrowIfNull(transform);
        _nameTableTransform = transform;
        return this;
    }

    public Level5XpckArchiveBuilder WithRowTableTransform(Func<byte[], byte[]> transform)
    {
        ArgumentNullException.ThrowIfNull(transform);
        _rowTableTransform = transform;
        return this;
    }

    public Level5XpckArchiveBuilder WithUnsortedRows()
    {
        _unsortedRows = true;
        return this;
    }

    public Level5XpckArchiveBuilder WithOverlappingPayloads()
    {
        _overlappingPayloads = true;
        return this;
    }

    public Level5XpckArchiveBuilder WithPayloadOrder(params string[] names)
    {
        ArgumentNullException.ThrowIfNull(names);
        _payloadOrder = names
            .Select(name => System.Text.Encoding.UTF8.GetBytes(name))
            .ToArray();
        return this;
    }

    public byte[] Build()
    {
        if (_members.Count is 0 or > 0x0fff)
        {
            throw new InvalidOperationException("A real-layout fixture must contain 1 to 4095 members.");
        }

        var rowLength = _isXfsp ? 10 : 12;
        var rawRowsLength = checked(_members.Count * rowLength);
        var rowsLength = AlignToFour(rawRowsLength);

        var names = _members
            .OrderBy(member => member.NameBytes, ByteArrayComparer.Instance)
            .ToArray();
        var nameTable = BuildNameTable(names);
        if (_nameTableTransform is not null)
        {
            nameTable = _nameTableTransform(nameTable);
        }

        var nameStream = Encode(_nameTableMethod, nameTable);
        Array.Resize(ref nameStream, AlignToFour(nameStream.Length));
        var namesOffset = checked(HeaderLength + rowsLength);
        var dataOffset = checked(namesOffset + nameStream.Length);
        var data = BuildPayloads(names);

        var rows = BuildRows(names, rowLength);
        if (_rowTableTransform is not null)
        {
            rows = _rowTableTransform(rows);
        }

        Array.Resize(ref rows, rowsLength);

        if (_unsortedRows && rows.Length >= rowLength * 2)
        {
            var first = rows.AsSpan(0, rowLength).ToArray();
            rows.AsSpan(rowLength, rowLength).CopyTo(rows.AsSpan(0, rowLength));
            first.CopyTo(rows, rowLength);
        }

        var archive = new byte[checked(dataOffset + data.Length)];
        (_isXfsp ? "XFSP"u8 : "XPCK"u8).CopyTo(archive);
        var packedCount = checked((ushort)(_members.Count | (SearchDepth(_members.Count) << 12)));
        BinaryPrimitives.WriteUInt16LittleEndian(archive.AsSpan(4, 2), packedCount);
        BinaryPrimitives.WriteUInt16LittleEndian(archive.AsSpan(6, 2), checked((ushort)(HeaderLength >> 2)));
        BinaryPrimitives.WriteUInt16LittleEndian(archive.AsSpan(8, 2), checked((ushort)(namesOffset >> 2)));
        BinaryPrimitives.WriteUInt16LittleEndian(archive.AsSpan(10, 2), checked((ushort)(dataOffset >> 2)));
        BinaryPrimitives.WriteUInt16LittleEndian(archive.AsSpan(12, 2), checked((ushort)(rowsLength >> 2)));
        BinaryPrimitives.WriteUInt16LittleEndian(archive.AsSpan(14, 2), checked((ushort)(nameStream.Length >> 2)));
        BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(16, 4), checked((uint)(data.Length >> 2)));
        rows.CopyTo(archive, HeaderLength);
        nameStream.CopyTo(archive, namesOffset);
        data.CopyTo(archive, dataOffset);
        return archive;
    }

    private byte[] BuildNameTable(IReadOnlyList<MemberSpec> members)
    {
        using var table = new MemoryStream();
        foreach (var member in members)
        {
            member.NameOffset = checked((ushort)table.Length);
            table.Write(member.NameBytes);
            table.WriteByte(0);
        }

        return table.ToArray();
    }

    private byte[] BuildPayloads(IReadOnlyList<MemberSpec> members)
    {
        if (_overlappingPayloads)
        {
            var length = members.Max(member => member.Payload.Length);
            var overlapping = new byte[AlignPast(length)];
            foreach (var member in members)
            {
                member.PayloadOffset = 0;
                if (member.Payload.Length > 0)
                {
                    overlapping.AsSpan(0, member.Payload.Length).CopyTo(overlapping);
                }
            }

            return overlapping;
        }

        var payloadMembers = OrderPayloadMembers(members);
        using var data = new MemoryStream();
        foreach (var member in payloadMembers)
        {
            member.PayloadOffset = checked((uint)data.Length);
            data.Write(member.Payload);
            var paddedLength = AlignPast(checked((int)data.Length));
            data.SetLength(paddedLength);
            data.Position = paddedLength;
        }

        return data.ToArray();
    }

    private IReadOnlyList<MemberSpec> OrderPayloadMembers(IReadOnlyList<MemberSpec> members)
    {
        if (_payloadOrder is null)
        {
            return members;
        }

        var remaining = members.ToList();
        var ordered = new List<MemberSpec>(members.Count);
        foreach (var name in _payloadOrder)
        {
            var index = remaining.FindIndex(member =>
                member.NameBytes.AsSpan().SequenceEqual(name));
            if (index < 0)
            {
                throw new InvalidOperationException("The payload order names a member that is not in the fixture.");
            }

            ordered.Add(remaining[index]);
            remaining.RemoveAt(index);
        }

        ordered.AddRange(remaining);
        return ordered;
    }

    private byte[] BuildRows(IReadOnlyList<MemberSpec> members, int rowLength)
    {
        var rows = new byte[checked(members.Count * rowLength)];
        var hashLength = _isXfsp ? 2 : 4;
        var ordered = members
            .OrderBy(member => Hash(member.NameBytes))
            .ToArray();
        for (var index = 0; index < ordered.Length; index++)
        {
            var member = ordered[index];
            var row = rows.AsSpan(index * rowLength, rowLength);
            var hash = Hash(member.NameBytes);
            if (_isXfsp)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(row, checked((ushort)hash));
            }
            else
            {
                BinaryPrimitives.WriteUInt32LittleEndian(row, hash);
            }

            BinaryPrimitives.WriteUInt16LittleEndian(row[hashLength..], member.NameOffset);
            var offsetWords = member.PayloadOffset >> 2;
            BinaryPrimitives.WriteUInt16LittleEndian(row[(hashLength + 2)..], checked((ushort)offsetWords));
            BinaryPrimitives.WriteUInt16LittleEndian(
                row[(hashLength + 4)..],
                checked((ushort)member.Payload.Length));
            row[hashLength + 6] = checked((byte)(offsetWords >> 16));
            row[hashLength + 7] = checked((byte)(member.Payload.Length >> 16));
        }

        return rows;
    }

    private static byte[] Encode(int method, ReadOnlySpan<byte> content) => method switch
    {
        0 => Level5ArchiveFixtureBuilder.CreateNone(content),
        1 => Level5ArchiveFixtureBuilder.CreateLz10(content),
        2 => Level5ArchiveFixtureBuilder.CreateHuffman4(content),
        3 => Level5ArchiveFixtureBuilder.CreateHuffman8(content),
        4 => Level5ArchiveFixtureBuilder.CreateRle(content),
        5 => Level5ArchiveFixtureBuilder.CreateStream(method, content.Length, content),
        6 => Level5ArchiveFixtureBuilder.CreateStream(method, content.Length, content),
        7 => Level5ArchiveFixtureBuilder.CreateStream(method, content.Length, content),
        _ => throw new ArgumentOutOfRangeException(nameof(method)),
    };

    private static int SearchDepth(int count)
    {
        var depth = 0;
        while ((1 << depth) < count)
        {
            depth++;
        }

        return depth;
    }

    private uint Hash(ReadOnlySpan<byte> name)
    {
        return _isXfsp ? ComputeCrc16(name) : ComputeCrc32(name);
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> bytes)
    {
        var crc = uint.MaxValue;
        foreach (var value in bytes)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) == 0 ? crc >> 1 : (crc >> 1) ^ 0xedb88320u;
            }
        }

        return ~crc;
    }

    private static uint ComputeCrc16(ReadOnlySpan<byte> bytes)
    {
        ushort crc = ushort.MaxValue;
        foreach (var value in bytes)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) == 0 ? (ushort)(crc >> 1) : (ushort)((crc >> 1) ^ 0x8408);
            }
        }

        return (ushort)~crc;
    }

    private static int AlignPast(int end) => checked((end + 4) & ~3);

    private static int AlignToFour(int length) => checked((length + 3) & ~3);

    private sealed class MemberSpec(byte[] nameBytes, byte[] payload)
    {
        public byte[] NameBytes { get; } = nameBytes;
        public byte[] Payload { get; } = payload;
        public ushort NameOffset { get; set; }
        public uint PayloadOffset { get; set; }
    }

    private sealed class ByteArrayComparer : IComparer<byte[]>
    {
        public static ByteArrayComparer Instance { get; } = new();

        public int Compare(byte[]? left, byte[]? right)
        {
            return left.AsSpan().SequenceCompareTo(right);
        }
    }
}
