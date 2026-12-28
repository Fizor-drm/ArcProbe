using System.Buffers.Binary;
using System.Text;

namespace ArcProbe.Vfs.Archives;

internal enum Level5CfgLayoutEvidenceKind
{
    None,
    Incomplete,
    Complete,
}

internal static class Level5CfgLayoutEvidence
{
    private const int HeaderLength = 16;
    private const int ChecksumHeaderLength = 16;
    private const int FooterLength = 16;
    private const int Alignment = 16;
    private const uint FooterMagic = 0x62327401;
    private const uint MaximumEntryCount = 1_000_000;
    private static readonly UTF8Encoding StrictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);
    private static readonly Encoding StrictCp932 = CreateCp932();

    public static Level5CfgLayoutEvidenceKind Inspect(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < HeaderLength + ChecksumHeaderLength + FooterLength)
        {
            return Level5CfgLayoutEvidenceKind.None;
        }

        var entryCount = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        var stringOffset = BinaryPrimitives.ReadUInt32LittleEndian(bytes[4..]);
        var stringLength = BinaryPrimitives.ReadUInt32LittleEndian(bytes[8..]);
        var stringCount = BinaryPrimitives.ReadUInt32LittleEndian(bytes[12..]);
        var footerOffset = bytes.Length - FooterLength;
        var footer = bytes[footerOffset..];
        var footerMagicValid = BinaryPrimitives.ReadUInt32LittleEndian(footer) == FooterMagic;
        var encodingId = BinaryPrimitives.ReadInt16LittleEndian(footer[6..]);
        var encoding = DecodeEncoding(encodingId);
        var headerInBounds = entryCount is > 0 and <= MaximumEntryCount &&
            stringOffset >= HeaderLength &&
            stringOffset <= footerOffset &&
            stringLength <= footerOffset - stringOffset &&
            stringCount <= stringLength;
        var structurallyPlausibleHeader = headerInBounds &&
            (stringOffset % Alignment) == 0 &&
            (footerOffset % Alignment) == 0;
        var footerEvidence = footerMagicValid &&
            entryCount is > 0 and <= MaximumEntryCount &&
            stringOffset >= HeaderLength &&
            stringOffset <= footerOffset;

        var structuralEvidence = structurallyPlausibleHeader &&
            encoding is not null &&
            ValidateStringBlob(bytes, (int)stringOffset, (int)stringLength, stringCount, encoding) &&
            TryGetChecksumOffset(stringOffset, stringLength, footerOffset, out var checksumOffset) &&
            ValidateChecksumLayout(bytes, checksumOffset, footerOffset, encoding) &&
            (HasEntryLayout(bytes, entryCount, sizeof(int), (int)stringOffset) ||
             HasEntryLayout(bytes, entryCount, sizeof(long), (int)stringOffset));
        if (!footerEvidence && !structuralEvidence)
        {
            return Level5CfgLayoutEvidenceKind.None;
        }

        return footerMagicValid &&
            encoding is not null &&
            structuralEvidence
                ? Level5CfgLayoutEvidenceKind.Complete
                : Level5CfgLayoutEvidenceKind.Incomplete;
    }

    private static bool ValidateStringBlob(
        ReadOnlySpan<byte> bytes,
        int offset,
        int length,
        uint declaredCount,
        Encoding encoding)
    {
        if (length == 0)
        {
            return declaredCount == 0;
        }

        var blob = bytes.Slice(offset, length);
        if (blob[^1] != 0)
        {
            return false;
        }

        var terminatorCount = 0u;
        foreach (var value in blob)
        {
            if (value == 0)
            {
                terminatorCount++;
            }
        }

        if (terminatorCount != declaredCount)
        {
            return false;
        }

        try
        {
            _ = encoding.GetCharCount(blob);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    private static bool TryGetChecksumOffset(
        uint stringOffset,
        uint stringLength,
        int footerOffset,
        out int checksumOffset)
    {
        var stringEnd = (long)stringOffset + stringLength;
        var aligned = checked((stringEnd + (Alignment - 1)) & ~(Alignment - 1L));
        if (aligned > footerOffset - ChecksumHeaderLength)
        {
            checksumOffset = 0;
            return false;
        }

        checksumOffset = checked((int)aligned);
        return true;
    }

    private static bool ValidateChecksumLayout(
        ReadOnlySpan<byte> bytes,
        int checksumOffset,
        int footerOffset,
        Encoding encoding)
    {
        if (checksumOffset > footerOffset - ChecksumHeaderLength)
        {
            return false;
        }

        var header = bytes.Slice(checksumOffset, ChecksumHeaderLength);
        var declaredSize = BinaryPrimitives.ReadUInt32LittleEndian(header);
        var declaredCount = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
        var declaredNameOffset = BinaryPrimitives.ReadUInt32LittleEndian(header[8..]);
        var declaredNameSize = BinaryPrimitives.ReadUInt32LittleEndian(header[12..]);
        var declaredEnd = (long)checksumOffset + declaredSize;
        if (declaredEnd != footerOffset ||
            declaredNameOffset < ChecksumHeaderLength ||
            declaredNameOffset > declaredSize ||
            declaredNameSize > declaredSize - declaredNameOffset ||
            declaredCount > int.MaxValue ||
            (declaredNameOffset % Alignment) != 0)
        {
            return false;
        }

        var recordEnd = (long)checksumOffset +
            ChecksumHeaderLength +
            ((long)declaredCount * 8);
        var nameStart = (long)checksumOffset + declaredNameOffset;
        var nameEnd = nameStart + declaredNameSize;
        var expectedSize = (long)declaredNameOffset + Align16(declaredNameSize);
        if (recordEnd > nameStart ||
            nameEnd > declaredEnd ||
            expectedSize != declaredSize ||
            nameStart > int.MaxValue ||
            nameEnd > int.MaxValue)
        {
            return false;
        }

        return ValidateStringBlob(
            bytes,
            checked((int)nameStart),
            checked((int)declaredNameSize),
            declaredCount,
            encoding);
    }

    private static bool HasEntryLayout(
        ReadOnlySpan<byte> bytes,
        uint entryCount,
        int valueLength,
        int stringOffset)
    {
        var maximumEntryCount = (uint)((stringOffset - HeaderLength) / 8);
        if (entryCount > maximumEntryCount)
        {
            return false;
        }

        long position = HeaderLength;
        for (var index = 0u; index < entryCount; index++)
        {
            if (position > stringOffset - 5)
            {
                return false;
            }

            var parameterCount = bytes[(int)position + 4];
            var typeByteCount = (parameterCount + 3) / 4;
            var descriptorEnd = position + 5 + typeByteCount;
            var valuesStart = (descriptorEnd + 3) & ~3L;
            var valueEnd = valuesStart + ((long)parameterCount * valueLength);
            if (valueEnd > stringOffset)
            {
                return false;
            }

            position = valueEnd;
        }

        var paddingLength = stringOffset - position;
        return paddingLength is >= 0 and < Alignment;
    }

    private static long Align16(uint value) => (value + (Alignment - 1L)) & ~(Alignment - 1L);

    private static Encoding? DecodeEncoding(short encodingId) => encodingId switch
    {
        0 => StrictCp932,
        1 or 256 or 257 => StrictUtf8,
        _ => null,
    };

    private static Encoding CreateCp932()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(
            932,
            EncoderFallback.ExceptionFallback,
            DecoderFallback.ExceptionFallback);
    }
}
