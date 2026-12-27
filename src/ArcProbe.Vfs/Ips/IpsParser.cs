namespace ArcProbe.Vfs.Ips;

public static class IpsParser
{
    private const int HeaderLength = 5;
    private const int EofMarker = 0x454F46;

    public static IReadOnlyList<IpsRecord> Parse(ReadOnlySpan<byte> patch)
    {
        if (patch.Length < HeaderLength ||
            patch[0] != (byte)'P' ||
            patch[1] != (byte)'A' ||
            patch[2] != (byte)'T' ||
            patch[3] != (byte)'C' ||
            patch[4] != (byte)'H')
        {
            throw Malformed("The IPS header must be 'PATCH'.");
        }

        var records = new List<IpsRecord>();
        var position = HeaderLength;
        while (true)
        {
            if (patch.Length - position < 3)
            {
                throw Malformed("The IPS stream ended before an offset or EOF marker.");
            }

            var marker = ReadUInt24BigEndian(patch.Slice(position, 3));
            position += 3;
            if (marker == EofMarker)
            {
                if (position != patch.Length)
                {
                    throw Malformed("The IPS stream contains bytes after its EOF marker.");
                }

                break;
            }

            if (patch.Length - position < 2)
            {
                throw Malformed("The IPS record is missing its payload size.");
            }

            var size = ReadUInt16BigEndian(patch.Slice(position, 2));
            position += 2;
            byte[] payload;
            if (size == 0)
            {
                if (patch.Length - position < 3)
                {
                    throw Malformed("The IPS run-length record is incomplete.");
                }

                var runLength = ReadUInt16BigEndian(patch.Slice(position, 2));
                var value = patch[position + 2];
                position += 3;
                if (runLength == 0)
                {
                    throw Malformed("The IPS run-length record must have a non-zero length.");
                }

                payload = new byte[runLength];
                payload.AsSpan().Fill(value);
            }
            else
            {
                if (patch.Length - position < size)
                {
                    throw Malformed("The IPS replacement record payload is incomplete.");
                }

                payload = patch.Slice(position, size).ToArray();
                position += size;
            }

            records.Add(new IpsRecord(marker, payload, isFromPatchFile: true));
        }

        return Array.AsReadOnly(records.ToArray());
    }

    private static ushort ReadUInt16BigEndian(ReadOnlySpan<byte> bytes)
    {
        return (ushort)((bytes[0] << 8) | bytes[1]);
    }

    private static uint ReadUInt24BigEndian(ReadOnlySpan<byte> bytes)
    {
        return (uint)((bytes[0] << 16) | (bytes[1] << 8) | bytes[2]);
    }

    private static InvalidDataException Malformed(string message)
    {
        return new InvalidDataException($"IPS-FORMAT: {message}");
    }
}
