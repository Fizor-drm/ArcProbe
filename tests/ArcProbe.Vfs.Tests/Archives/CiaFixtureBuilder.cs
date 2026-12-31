using System.Buffers.Binary;

namespace ArcProbe.Vfs.Tests.Archives;

internal static class CiaFixtureBuilder
{
    public const uint CiaHeaderSize = 0x2020;
    public const uint Rsa4096SignatureType = 0x00010003;
    public const uint Rsa2048SignatureType = 0x00010004;
    public const uint EcdsaSignatureType = 0x00010005;
    public const int OptionalCertificateChainLength = 0x700;
    public const int TmdHeaderAndInfoLength = 0x9C4;
    public const int TmdContentChunkLength = 0x30;

    internal sealed record ContentSpec(
        ushort ContentIndex,
        uint ContentId,
        ushort TmdContentType,
        byte[] Payload,
        bool PresentInBitmap = true,
        ulong? OverrideTmdContentSize = null);

    internal sealed record BuildOptions(
        uint SignatureType = Rsa2048SignatureType,
        int CertificateChainSize = 0x35,
        int TicketSize = 0x45,
        int MetaSize = 0x15,
        bool AppendOptionalCertificateChain = false,
        int ExtraTmdTrailingBytes = 0,
        int TruncateTmdByBytes = 0,
        ulong? OverrideHeaderContentSize = null,
        ushort? OverrideTmdContentCount = null,
        uint HeaderSize = CiaHeaderSize,
        ushort Type = 0,
        ushort Version = 0,
        int[]? ExtraBitmapIndices = null,
        int TruncateFileByBytes = 0);

    public static byte[] Build(IReadOnlyList<ContentSpec> contents, BuildOptions? options = null)
    {
        options ??= new BuildOptions();
        var tmd = BuildTmd(contents, options);

        var presentContents = contents
            .Where(static content => content.PresentInBitmap)
            .OrderBy(static content => content.ContentIndex)
            .ToArray();

        long contentAreaSize = 0;
        for (var i = 0; i < presentContents.Length; i++)
        {
            var payloadLength = presentContents[i].Payload.LongLength;
            contentAreaSize = AlignUp64(checked(contentAreaSize + payloadLength));
        }

        var certOffset = AlignUp64(CiaHeaderSize);
        var ticketOffset = AlignUp64(checked(certOffset + options.CertificateChainSize));
        var tmdOffset = AlignUp64(checked(ticketOffset + options.TicketSize));
        var contentOffset = AlignUp64(checked(tmdOffset + tmd.Length));
        var metaOffset = AlignUp64(checked(contentOffset + contentAreaSize));
        var totalLength = checked(metaOffset + options.MetaSize);

        var buffer = new byte[totalLength];
        var header = buffer.AsSpan(0, (int)CiaHeaderSize);
        BinaryPrimitives.WriteUInt32LittleEndian(header[0x00..0x04], options.HeaderSize);
        BinaryPrimitives.WriteUInt16LittleEndian(header[0x04..0x06], options.Type);
        BinaryPrimitives.WriteUInt16LittleEndian(header[0x06..0x08], options.Version);
        BinaryPrimitives.WriteUInt32LittleEndian(header[0x08..0x0C], checked((uint)options.CertificateChainSize));
        BinaryPrimitives.WriteUInt32LittleEndian(header[0x0C..0x10], checked((uint)options.TicketSize));
        BinaryPrimitives.WriteUInt32LittleEndian(header[0x10..0x14], checked((uint)tmd.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(header[0x14..0x18], checked((uint)options.MetaSize));
        BinaryPrimitives.WriteUInt64LittleEndian(
            header[0x18..0x20],
            options.OverrideHeaderContentSize ?? checked((ulong)contentAreaSize));

        var bitmap = header[0x20..0x2020];
        foreach (var content in presentContents)
        {
            SetBitmapBitMsbFirst(bitmap, content.ContentIndex);
        }

        if (options.ExtraBitmapIndices is not null)
        {
            foreach (var index in options.ExtraBitmapIndices)
            {
                SetBitmapBitMsbFirst(bitmap, index);
            }
        }

        FillPattern(buffer.AsSpan((int)certOffset, options.CertificateChainSize), 0xC1);
        FillPattern(buffer.AsSpan((int)ticketOffset, options.TicketSize), 0x71);
        tmd.CopyTo(buffer, (int)tmdOffset);

        var writeOffset = contentOffset;
        foreach (var content in presentContents)
        {
            content.Payload.CopyTo(buffer, (int)writeOffset);
            writeOffset = AlignUp64(checked(writeOffset + content.Payload.LongLength));
        }

        FillPattern(buffer.AsSpan((int)metaOffset, options.MetaSize), 0xE5);

        if (options.TruncateFileByBytes > 0)
        {
            return buffer.AsSpan(0, Math.Max(0, buffer.Length - options.TruncateFileByBytes)).ToArray();
        }

        return buffer;
    }

    public static byte[] BuildTmd(IReadOnlyList<ContentSpec> contents, BuildOptions options)
    {
        var signatureLength = options.SignatureType switch
        {
            Rsa4096SignatureType => 0x240,
            Rsa2048SignatureType => 0x140,
            EcdsaSignatureType => 0x80,
            _ => 0x140,
        };

        var trailingLength = (options.AppendOptionalCertificateChain ? OptionalCertificateChainLength : 0) +
                             options.ExtraTmdTrailingBytes;
        var fullLength = checked(
            signatureLength +
            TmdHeaderAndInfoLength +
            contents.Count * TmdContentChunkLength +
            trailingLength);
        var actualLength = Math.Max(0, fullLength - options.TruncateTmdByBytes);

        var full = new byte[fullLength];
        BinaryPrimitives.WriteUInt32BigEndian(full.AsSpan(0, 4), options.SignatureType);
        FillPattern(full.AsSpan(4, signatureLength - 4), 0x5A);

        var tmdHeaderOffset = signatureLength;
        full[tmdHeaderOffset + 0x40] = 1;
        BinaryPrimitives.WriteUInt64BigEndian(full.AsSpan(tmdHeaderOffset + 0x4C, 8), 0x0004000000000001UL);
        BinaryPrimitives.WriteUInt16BigEndian(
            full.AsSpan(tmdHeaderOffset + 0x9E, 2),
            options.OverrideTmdContentCount ?? checked((ushort)contents.Count));

        var chunksOffset = tmdHeaderOffset + TmdHeaderAndInfoLength;
        for (var i = 0; i < contents.Count; i++)
        {
            var content = contents[i];
            var chunk = full.AsSpan(chunksOffset + i * TmdContentChunkLength, TmdContentChunkLength);
            BinaryPrimitives.WriteUInt32BigEndian(chunk[0x00..0x04], content.ContentId);
            BinaryPrimitives.WriteUInt16BigEndian(chunk[0x04..0x06], content.ContentIndex);
            BinaryPrimitives.WriteUInt16BigEndian(chunk[0x06..0x08], content.TmdContentType);
            BinaryPrimitives.WriteUInt64BigEndian(
                chunk[0x08..0x10],
                content.OverrideTmdContentSize ?? checked((ulong)content.Payload.LongLength));
            FillPattern(chunk[0x10..0x30], (byte)(0x20 + i));
        }

        if (trailingLength > 0)
        {
            FillPattern(full.AsSpan(fullLength - trailingLength, trailingLength), 0xCC);
        }

        return actualLength == fullLength ? full : full.AsSpan(0, actualLength).ToArray();
    }

    public static byte[] CreatePayload(int length, byte seed)
    {
        var payload = new byte[length];
        for (var i = 0; i < payload.Length; i++)
        {
            payload[i] = unchecked((byte)(seed + (i * 31) + (i >> 3)));
        }

        return payload;
    }

    public static void SetBitmapBitMsbFirst(Span<byte> bitmap, int contentIndex)
    {
        var byteOffset = contentIndex >> 3;
        var bitMask = (byte)(0x80 >> (contentIndex & 7));
        bitmap[byteOffset] |= bitMask;
    }

    public static long AlignUp64(long value)
    {
        const long mask = 63;
        return checked((value + mask) & ~mask);
    }

    public static string WriteTempFile(string directory, string fileName, byte[] content)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, fileName);
        File.WriteAllBytes(path, content);
        return path;
    }

    private static void FillPattern(Span<byte> destination, byte seed)
    {
        for (var i = 0; i < destination.Length; i++)
        {
            destination[i] = unchecked((byte)(seed + i));
        }
    }
}
