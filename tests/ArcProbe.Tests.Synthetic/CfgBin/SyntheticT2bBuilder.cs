using System.Buffers.Binary;
using System.Text;

namespace ArcProbe.Tests.Synthetic.CfgBin;

public sealed class SyntheticT2bBuilder
{
    public const int HeaderLength = 32;
    public const int FooterLength = 16;
    public const int EntryFixedLength = 16;

    private readonly List<SyntheticEntry> _entries = [];
    private readonly List<byte> _stringTable = [];
    private string _magic = "T2B";
    private bool _includePadding = true;
    private byte _paddingValue = 0xFF;

    public uint AddString(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return AddRawString(Encoding.UTF8.GetBytes(value));
    }

    public uint AddRawString(IReadOnlyList<byte> bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Any(value => value == 0))
        {
            throw new ArgumentException("A synthetic string cannot contain a NUL byte.", nameof(bytes));
        }

        var offset = checked((uint)_stringTable.Count);
        _stringTable.AddRange(bytes);
        _stringTable.Add(0);
        return offset;
    }

    public SyntheticT2bBuilder AppendStringTableBytes(IReadOnlyList<byte> bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        _stringTable.AddRange(bytes);
        return this;
    }

    public SyntheticT2bBuilder AddEntry(
        int parentId = -1,
        IReadOnlyList<int>? childIndexes = null,
        ushort? declaredChildCount = null,
        IReadOnlyList<byte>? descriptorBytes = null,
        ushort? parameterCount = null,
        IReadOnlyList<uint>? stringOffsets = null,
        IReadOnlyList<byte>? unknownBytes = null)
    {
        var children = childIndexes?.ToArray() ?? [];
        var descriptors = descriptorBytes?.ToArray() ?? [];
        var strings = stringOffsets?.ToArray() ?? [];
        var unknown = unknownBytes?.ToArray() ?? [];

        if (children.Length > ushort.MaxValue)
        {
            throw new ArgumentOutOfRangeException(
                nameof(childIndexes),
                children.Length,
                "A synthetic entry cannot contain more than 65535 child indexes.");
        }

        if (descriptors.Length > byte.MaxValue)
        {
            throw new ArgumentOutOfRangeException(
                nameof(descriptorBytes),
                descriptors.Length,
                "A synthetic entry cannot contain more than 255 descriptor bytes.");
        }

        if (strings.Length > byte.MaxValue)
        {
            throw new ArgumentOutOfRangeException(
                nameof(stringOffsets),
                strings.Length,
                "A synthetic entry cannot contain more than 255 string references.");
        }

        var actualChildCount = checked((ushort)children.Length);
        _entries.Add(new SyntheticEntry(
            parentId,
            declaredChildCount ?? actualChildCount,
            actualChildCount,
            parameterCount ?? checked((ushort)(descriptors.Length * 4)),
            descriptors,
            children,
            strings,
            unknown));
        return this;
    }

    public SyntheticT2bBuilder WithMagic(string magic)
    {
        if (magic is not ("T2B" or "RDBN"))
        {
            throw new ArgumentException("The synthetic CfgBin magic must be T2B or RDBN.", nameof(magic));
        }

        _magic = magic;
        return this;
    }

    public SyntheticT2bBuilder WithPadding(byte value = 0xFF)
    {
        _includePadding = true;
        _paddingValue = value;
        return this;
    }

    public SyntheticT2bBuilder WithoutPadding()
    {
        _includePadding = false;
        return this;
    }

    public byte[] Build()
    {
        var encodedEntries = _entries.Select(EncodeEntry).ToArray();
        var rawEntryLength = encodedEntries.Sum(entry => entry.Length);
        var entryRegionLength = _includePadding ? Align16(rawEntryLength) : rawEntryLength;
        var stringTableOffset = checked(HeaderLength + entryRegionLength);
        var footerOffset = checked(stringTableOffset + _stringTable.Count);
        var alignedFooterOffset = _includePadding ? Align16(footerOffset) : footerOffset;
        var paddingAfterStrings = alignedFooterOffset - footerOffset;
        var bytes = new byte[checked(alignedFooterOffset + FooterLength)];

        WriteHeader(bytes, entryRegionLength, stringTableOffset, alignedFooterOffset);

        var position = HeaderLength;
        foreach (var entry in encodedEntries)
        {
            entry.CopyTo(bytes, position);
            position += entry.Length;
        }

        bytes.AsSpan(position, entryRegionLength - rawEntryLength).Fill(_paddingValue);
        _stringTable.CopyTo(bytes, stringTableOffset);
        bytes.AsSpan(footerOffset, paddingAfterStrings).Fill(_paddingValue);
        WriteFooter(bytes.AsSpan(alignedFooterOffset, FooterLength));
        return bytes;
    }

    private static byte[] EncodeEntry(SyntheticEntry entry)
    {
        var length = checked(
            EntryFixedLength +
            entry.DescriptorBytes.Length +
            (entry.ChildIndexes.Length * sizeof(int)) +
            (entry.StringOffsets.Length * sizeof(uint)) +
            entry.UnknownBytes.Length);
        var bytes = new byte[length];
        var span = bytes.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(span[..4], checked((uint)length));
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(4, 4), entry.ParentId);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(8, 2), entry.DeclaredChildCount);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(10, 2), entry.ParameterCount);
        span[12] = checked((byte)entry.DescriptorBytes.Length);
        span[13] = checked((byte)entry.StringOffsets.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(14, 2), entry.ActualChildCount);

        var position = EntryFixedLength;
        entry.DescriptorBytes.CopyTo(span[position..]);
        position += entry.DescriptorBytes.Length;
        foreach (var childIndex in entry.ChildIndexes)
        {
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(position, sizeof(int)), childIndex);
            position += sizeof(int);
        }

        foreach (var stringOffset in entry.StringOffsets)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(position, sizeof(uint)), stringOffset);
            position += sizeof(uint);
        }

        entry.UnknownBytes.CopyTo(span[position..]);
        return bytes;
    }

    private void WriteHeader(
        byte[] destination,
        int entryRegionLength,
        int stringTableOffset,
        int footerOffset)
    {
        var span = destination.AsSpan(0, HeaderLength);
        WriteMagic(span[..4]);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(4, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(6, 2), HeaderLength);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(8, 4), checked((uint)_entries.Count));
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(12, 4), HeaderLength);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(16, 4), checked((uint)entryRegionLength));
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(20, 4), checked((uint)stringTableOffset));
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(24, 4), checked((uint)_stringTable.Count));
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(28, 4), checked((uint)footerOffset));
    }

    private void WriteMagic(Span<byte> destination)
    {
        destination.Clear();
        Encoding.ASCII.GetBytes(_magic).CopyTo(destination);
    }

    private void WriteFooter(Span<byte> destination)
    {
        destination.Clear();
        destination[0] = 0x01;
        Encoding.ASCII.GetBytes(_magic).CopyTo(destination[1..]);
        destination[_magic.Length + 1] = 0xFE;
    }

    private static int Align16(int value) => checked((value + 15) & ~15);

    private sealed record SyntheticEntry(
        int ParentId,
        ushort DeclaredChildCount,
        ushort ActualChildCount,
        ushort ParameterCount,
        byte[] DescriptorBytes,
        int[] ChildIndexes,
        uint[] StringOffsets,
        byte[] UnknownBytes);
}
