using System.Buffers.Binary;

namespace ArcProbe.Tests.Synthetic.Ips;

public sealed class SyntheticIpsBuilder
{
    private const uint MaximumOffset = 0x00FFFFFF;
    private readonly List<byte[]> _records = [];

    public SyntheticIpsBuilder AddReplacement(uint fileOffset, byte[] payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (payload.Length is < 1 or > ushort.MaxValue)
        {
            throw new ArgumentOutOfRangeException(
                nameof(payload),
                payload.Length,
                "An IPS replacement payload must contain between 1 and 65535 bytes.");
        }

        ValidateOffset(fileOffset);
        var record = new byte[5 + payload.Length];
        WriteOffset(record.AsSpan(0, 3), fileOffset);
        BinaryPrimitives.WriteUInt16BigEndian(record.AsSpan(3, 2), (ushort)payload.Length);
        payload.CopyTo(record, 5);
        _records.Add(record);
        return this;
    }

    public SyntheticIpsBuilder AddRunLengthRecord(uint fileOffset, ushort length, byte value)
    {
        ValidateOffset(fileOffset);
        if (length == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length), "An IPS run-length record must be non-empty.");
        }

        var record = new byte[8];
        WriteOffset(record.AsSpan(0, 3), fileOffset);
        BinaryPrimitives.WriteUInt16BigEndian(record.AsSpan(3, 2), 0);
        BinaryPrimitives.WriteUInt16BigEndian(record.AsSpan(5, 2), length);
        record[7] = value;
        _records.Add(record);
        return this;
    }

    public byte[] Build()
    {
        using var stream = new MemoryStream();
        stream.Write("PATCH"u8);
        foreach (var record in _records)
        {
            stream.Write(record);
        }

        stream.Write("EOF"u8);
        return stream.ToArray();
    }

    private static void ValidateOffset(uint fileOffset)
    {
        if (fileOffset > MaximumOffset)
        {
            throw new ArgumentOutOfRangeException(
                nameof(fileOffset),
                fileOffset,
                "An IPS file offset must fit in 24 bits.");
        }
    }

    private static void WriteOffset(Span<byte> destination, uint fileOffset)
    {
        destination[0] = (byte)(fileOffset >> 16);
        destination[1] = (byte)(fileOffset >> 8);
        destination[2] = (byte)fileOffset;
    }
}
