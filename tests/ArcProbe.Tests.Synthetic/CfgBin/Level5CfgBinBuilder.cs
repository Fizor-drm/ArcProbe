using System.Buffers.Binary;
using System.Text;

namespace ArcProbe.Tests.Synthetic.CfgBin;

public enum SyntheticLevel5CfgEncoding
{
    ShiftJis,
    Utf8,
}

public enum SyntheticLevel5CfgHashVariant
{
    Standard,
    Jam,
}

public readonly record struct SyntheticLevel5CfgValue(byte Type, long Value)
{
    public static SyntheticLevel5CfgValue String(int offset) => new(0, offset);

    public static SyntheticLevel5CfgValue Integer(long value) => new(1, value);
}

public sealed class Level5CfgBinBuilder
{
    public const int EntryHeaderLength = 16;
    public const int ChecksumHeaderLength = 16;
    public const int FooterLength = 16;

    private static readonly Encoding Cp932 = CreateCp932();
    private readonly List<Entry> _entries = [];
    private readonly List<byte> _valueStringData = [];
    private SyntheticLevel5CfgEncoding _encoding = SyntheticLevel5CfgEncoding.ShiftJis;
    private SyntheticLevel5CfgHashVariant _hashVariant = SyntheticLevel5CfgHashVariant.Standard;
    private int _valueLength = sizeof(int);
    private byte _paddingValue = 0xFF;
    private uint _stringCount;
    private int _stringStartMisalignment;
    private int _checksumSizeDelta;

    public Level5CfgBinBuilder WithEncoding(SyntheticLevel5CfgEncoding encoding)
    {
        _encoding = encoding;
        return this;
    }

    public Level5CfgBinBuilder WithHashVariant(SyntheticLevel5CfgHashVariant variant)
    {
        _hashVariant = variant;
        return this;
    }

    public Level5CfgBinBuilder WithValueLength(int valueLength)
    {
        if (valueLength is not (sizeof(int) or sizeof(long)))
        {
            throw new ArgumentOutOfRangeException(nameof(valueLength));
        }

        _valueLength = valueLength;
        return this;
    }

    public Level5CfgBinBuilder WithPadding(byte value)
    {
        _paddingValue = value;
        return this;
    }

    public Level5CfgBinBuilder WithStringStartMisalignment(int bytes)
    {
        if (bytes is < 0 or >= 16)
        {
            throw new ArgumentOutOfRangeException(nameof(bytes));
        }

        _stringStartMisalignment = bytes;
        return this;
    }

    public Level5CfgBinBuilder WithChecksumSizeDelta(int bytes)
    {
        _checksumSizeDelta = bytes;
        return this;
    }

    public int AddString(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var encoded = GetEncoding().GetBytes(value);
        if (encoded.AsSpan().IndexOf((byte)0) >= 0)
        {
            throw new ArgumentException("A synthetic string cannot contain a NUL byte.", nameof(value));
        }

        var offset = _valueStringData.Count;
        _valueStringData.AddRange(encoded);
        _valueStringData.Add(0);
        _stringCount++;
        return offset;
    }

    public Level5CfgBinBuilder AddEntry(
        string name,
        params SyntheticLevel5CfgValue[] values)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(values);
        if (values.Length > byte.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(values));
        }

        _entries.Add(new Entry(name, values.ToArray()));
        return this;
    }

    public byte[] Build()
    {
        var encoding = GetEncoding();
        var encodedEntries = _entries.Select(entry => EncodeEntry(entry, encoding)).ToArray();
        var rawEntryEnd = checked(EntryHeaderLength + encodedEntries.Sum(entry => entry.Length));
        var stringDataOffset = checked(Align16(rawEntryEnd) + _stringStartMisalignment);
        var stringDataEnd = checked(stringDataOffset + _valueStringData.Count);
        var checksumOffset = Align16(stringDataEnd);

        var names = _entries.Select(entry => entry.Name).Distinct(StringComparer.Ordinal).ToArray();
        var checksumNameOffset = Align16(checked(ChecksumHeaderLength + (names.Length * 8)));
        var checksumNameData = new List<byte>();
        var nameRecords = new List<(uint Hash, uint Offset)>();
        foreach (var name in names)
        {
            var encoded = encoding.GetBytes(name);
            nameRecords.Add((ComputeHash(encoded), checked((uint)checksumNameData.Count)));
            checksumNameData.AddRange(encoded);
            checksumNameData.Add(0);
        }

        var checksumSize = checked(checksumNameOffset + Align16(checksumNameData.Count));
        var footerOffset = checked(checksumOffset + checksumSize);
        var bytes = new byte[checked(footerOffset + FooterLength)];

        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), checked((uint)_entries.Count));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), checked((uint)stringDataOffset));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8, 4), checked((uint)_valueStringData.Count));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(12, 4), _stringCount);

        var position = EntryHeaderLength;
        foreach (var entry in encodedEntries)
        {
            entry.CopyTo(bytes, position);
            position += entry.Length;
        }

        FillPadding(bytes, position, stringDataOffset);
        _valueStringData.CopyTo(bytes, stringDataOffset);
        FillPadding(bytes, stringDataEnd, checksumOffset);

        BinaryPrimitives.WriteUInt32LittleEndian(
            bytes.AsSpan(checksumOffset, 4),
            checked((uint)(checksumSize + _checksumSizeDelta)));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(checksumOffset + 4, 4), checked((uint)nameRecords.Count));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(checksumOffset + 8, 4), checked((uint)checksumNameOffset));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(checksumOffset + 12, 4), checked((uint)checksumNameData.Count));

        for (var index = 0; index < nameRecords.Count; index++)
        {
            var recordOffset = checksumOffset + ChecksumHeaderLength + (index * 8);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(recordOffset, 4), nameRecords[index].Hash);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(recordOffset + 4, 4), nameRecords[index].Offset);
        }

        FillPadding(bytes, checksumOffset + ChecksumHeaderLength + (nameRecords.Count * 8), checksumOffset + checksumNameOffset);
        checksumNameData.CopyTo(bytes, checksumOffset + checksumNameOffset);
        FillPadding(bytes, checksumOffset + checksumNameOffset + checksumNameData.Count, footerOffset);

        var footer = bytes.AsSpan(footerOffset, FooterLength);
        BinaryPrimitives.WriteUInt32LittleEndian(footer[..4], 0x62327401);
        BinaryPrimitives.WriteInt16LittleEndian(footer.Slice(4, 2), 0x01FE);
        BinaryPrimitives.WriteInt16LittleEndian(footer.Slice(6, 2), GetEncodingId());
        BinaryPrimitives.WriteInt16LittleEndian(footer.Slice(8, 2), 1);
        FillPadding(bytes, footerOffset + 10, footerOffset + FooterLength);
        return bytes;
    }

    private byte[] EncodeEntry(Entry entry, Encoding encoding)
    {
        var nameBytes = encoding.GetBytes(entry.Name);
        var typeByteCount = (entry.Values.Length + 3) / 4;
        var headerLength = Align4(5 + typeByteCount);
        var bytes = new byte[checked(headerLength + (entry.Values.Length * _valueLength))];
        var span = bytes.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(span[..4], ComputeHash(nameBytes));
        span[4] = checked((byte)entry.Values.Length);
        for (var index = 0; index < entry.Values.Length; index++)
        {
            var value = entry.Values[index];
            if (value.Type == 3)
            {
                throw new ArgumentException("A synthetic Level-5 entry cannot use the reserved type descriptor.", nameof(entry));
            }

            span[5 + (index / 4)] |= (byte)(value.Type << ((index % 4) * 2));
        }

        span.Slice(5 + typeByteCount, headerLength - (5 + typeByteCount)).Fill(_paddingValue);
        var position = headerLength;
        foreach (var value in entry.Values)
        {
            if (_valueLength == sizeof(int))
            {
                BinaryPrimitives.WriteInt32LittleEndian(span.Slice(position, 4), checked((int)value.Value));
            }
            else
            {
                BinaryPrimitives.WriteInt64LittleEndian(span.Slice(position, 8), value.Value);
            }

            position += _valueLength;
        }

        return bytes;
    }

    private uint ComputeHash(ReadOnlySpan<byte> bytes)
    {
        var crc = uint.MaxValue;
        foreach (var value in bytes)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) == 0
                    ? crc >> 1
                    : (crc >> 1) ^ 0xEDB88320u;
            }
        }

        return _hashVariant == SyntheticLevel5CfgHashVariant.Standard ? ~crc : crc;
    }

    private void FillPadding(byte[] bytes, int start, int end)
    {
        if (end < start)
        {
            throw new InvalidOperationException("Synthetic Level-5 CfgBin regions overlap.");
        }

        bytes.AsSpan(start, end - start).Fill(_paddingValue);
    }

    private short GetEncodingId() => _encoding == SyntheticLevel5CfgEncoding.ShiftJis ? (short)0 : (short)1;

    private Encoding GetEncoding() => _encoding == SyntheticLevel5CfgEncoding.ShiftJis ? Cp932 : new UTF8Encoding(false, true);

    private static int Align4(int value) => checked((value + 3) & ~3);

    private static int Align16(int value) => checked((value + 15) & ~15);

    private static Encoding CreateCp932()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(932, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    }

    private sealed record Entry(string Name, SyntheticLevel5CfgValue[] Values);
}
