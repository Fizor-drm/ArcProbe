using System.Buffers.Binary;
using System.Text;

namespace ArcProbe.Inspectors.CfgBin;

public sealed class T2bReader
{
    public CfgBinDocument Read(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return Parse(CfgBinReaderCore.ReadBytes(stream));
    }

    public async Task<CfgBinDocument> ReadAsync(
        Stream stream,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var bytes = await CfgBinReaderCore.ReadBytesAsync(stream, cancellationToken);
        return Parse(bytes);
    }

    public CfgBinDocument Parse(ReadOnlyMemory<byte> bytes) =>
        CfgBinReaderCore.Parse(bytes.ToArray(), CfgBinFormat.T2b);
}

internal static class CfgBinReaderCore
{
    private const int HeaderLength = 32;
    private const int FooterLength = 16;
    private const int EntryFixedLength = 16;

    public static byte[] ReadBytes(Stream stream)
    {
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    public static async Task<byte[]> ReadBytesAsync(
        Stream stream,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, 81920, cancellationToken);
        return buffer.ToArray();
    }

    public static CfgBinDocument Parse(byte[] bytes, CfgBinFormat expectedFormat)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        var issues = new List<CfgBinStructuralIssue>();
        var paddingRegions = new List<CfgBinPaddingRegion>();
        var unknownRegions = new List<CfgBinUnknownRegion>();
        var entries = new List<CfgBinEntry>();
        var actualFormat = ReadMagic(bytes);
        var issuePrefix = CfgBinDiagnosticFormatting.Prefix(actualFormat == CfgBinFormat.Unknown ? expectedFormat : actualFormat);

        if (bytes.Length < HeaderLength)
        {
            issues.Add(new CfgBinStructuralIssue(
                issuePrefix + "-STRUCT-001",
                0,
                $"at least {HeaderLength} header bytes",
                $"{bytes.Length} bytes",
                "Restore the complete fixed CfgBin header."));
            return CreateDocument(
                bytes,
                actualFormat,
                0,
                0,
                0,
                0,
                0,
                0,
                0,
                CfgBinParseStatus.Invalid,
                entries,
                paddingRegions,
                unknownRegions,
                issues);
        }

        if (actualFormat == CfgBinFormat.Unknown)
        {
            issues.Add(new CfgBinStructuralIssue(
                issuePrefix + "-STRUCT-001",
                0,
                $"header magic {ExpectedMagic(expectedFormat)}",
                DescribeMagic(bytes),
                "Write a complete T2B or RDBN header before running lint checks."));
        }
        else if (actualFormat != expectedFormat)
        {
            issues.Add(new CfgBinStructuralIssue(
                issuePrefix + "-STRUCT-001",
                0,
                $"header magic {ExpectedMagic(expectedFormat)}",
                $"header magic {ExpectedMagic(actualFormat)}",
                "Open the file with the reader that matches its CfgBin magic."));
        }

        var header = bytes.AsSpan(0, HeaderLength);
        var version = BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(4, 2));
        var declaredHeaderLength = BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(6, 2));
        var declaredEntryCount = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(8, 4));
        var declaredEntryOffset = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(12, 4));
        var declaredEntryLength = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(16, 4));
        var declaredStringOffset = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(20, 4));
        var declaredStringLength = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(24, 4));
        var declaredFooterOffset = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(28, 4));

        if (declaredHeaderLength < HeaderLength)
        {
            issues.Add(new CfgBinStructuralIssue(
                issuePrefix + "-STRUCT-001",
                6,
                $"header length >= {HeaderLength}",
                $"header length {declaredHeaderLength}",
                "Use a fixed CfgBin header of at least 32 bytes."));
        }
        else if (declaredHeaderLength > bytes.Length)
        {
            issues.Add(new CfgBinStructuralIssue(
                issuePrefix + "-STRUCT-001",
                6,
                $"header length <= file length {bytes.Length}",
                $"header length {declaredHeaderLength}",
                "Restore the complete header extension."));
        }
        else if (declaredHeaderLength > HeaderLength)
        {
            unknownRegions.Add(new CfgBinUnknownRegion(
                "header-extension",
                HeaderLength,
                bytes.AsMemory(HeaderLength, declaredHeaderLength - HeaderLength)));
        }

        var headerLength = declaredHeaderLength < HeaderLength ? HeaderLength : declaredHeaderLength;
        var entryOffset = ToOffset(declaredEntryOffset, bytes.Length);
        var entryLength = ToLength(declaredEntryLength, bytes.Length);
        var stringOffset = ToOffset(declaredStringOffset, bytes.Length);
        var stringLength = ToLength(declaredStringLength, bytes.Length);
        var footerOffset = ToOffset(declaredFooterOffset, bytes.Length);
        var headerIsValid = actualFormat == expectedFormat &&
            declaredHeaderLength >= HeaderLength &&
            declaredHeaderLength <= bytes.Length;

        if (declaredEntryOffset < headerLength)
        {
            issues.Add(new CfgBinStructuralIssue(
                issuePrefix + "-STRUCT-001",
                12,
                $"entry region offset >= header length {headerLength}",
                $"entry region offset {FormatUInt32(declaredEntryOffset)}",
                "Place the entry region after the complete header."));
        }

        var entryRangeValid = ValidateRange(
            issues,
            issuePrefix,
            bytes.Length,
            "entry region",
            declaredEntryOffset,
            declaredEntryLength,
            12,
            minimumLength: 0);
        var stringRangeValid = ValidateRange(
            issues,
            issuePrefix,
            bytes.Length,
            "string table",
            declaredStringOffset,
            declaredStringLength,
            20,
            minimumLength: 0);
        var footerRangeValid = ValidateRange(
            issues,
            issuePrefix,
            bytes.Length,
            "footer",
            declaredFooterOffset,
            FooterLength,
            28,
            minimumLength: FooterLength);
        entryRangeValid = headerIsValid && entryRangeValid && declaredEntryOffset >= headerLength;
        stringRangeValid = headerIsValid && stringRangeValid;
        footerRangeValid = headerIsValid && footerRangeValid;

        var entryAndStringRangesValid = entryRangeValid && stringRangeValid;
        var entryAndStringContiguous = entryAndStringRangesValid &&
            (ulong)declaredEntryOffset + declaredEntryLength == declaredStringOffset;
        if (entryAndStringRangesValid &&
            !entryAndStringContiguous)
        {
            issues.Add(new CfgBinStructuralIssue(
                issuePrefix + "-STRUCT-001",
                20,
                $"string table offset {FormatUInt64((ulong)declaredEntryOffset + declaredEntryLength)}",
                $"string table offset {FormatUInt32(declaredStringOffset)}",
                "Keep the string table contiguous with the entry region; represent entry alignment with padding bytes."));
        }

        var stringAndFooterRangesValid = stringRangeValid && footerRangeValid;
        var stringBeforeFooter = stringAndFooterRangesValid &&
            (ulong)declaredStringOffset + declaredStringLength <= declaredFooterOffset;
        if (stringAndFooterRangesValid &&
            !stringBeforeFooter)
        {
            issues.Add(new CfgBinStructuralIssue(
                issuePrefix + "-STRUCT-001",
                28,
                "footer after the complete string table",
                $"footer offset {FormatUInt32(declaredFooterOffset)}",
                "Move the footer after the string table and its alignment padding."));
        }

        var layoutIsValid = headerIsValid &&
            entryRangeValid &&
            stringRangeValid &&
            footerRangeValid &&
            entryAndStringContiguous &&
            stringBeforeFooter;
        var entriesParsed = false;
        var entryRegionEnd = (long)entryOffset + entryLength;
        if (layoutIsValid)
        {
            entriesParsed = ParseEntries(
                bytes,
                issuePrefix,
                declaredEntryCount,
                entryOffset,
                (int)entryRegionEnd,
                entries,
                unknownRegions,
                paddingRegions,
                issues);
        }

        var stringEnd = (long)stringOffset + stringLength;
        if (layoutIsValid)
        {
            var paddingLength = footerOffset - (int)stringEnd;
            if (paddingLength > 0)
            {
                paddingRegions.Add(new CfgBinPaddingRegion(
                    "string-table",
                    (int)stringEnd,
                    bytes.AsMemory((int)stringEnd, paddingLength)));
            }
        }

        if (footerRangeValid)
        {
            ValidateFooter(bytes, issuePrefix, actualFormat, footerOffset, issues);
        }

        var parseStatus = new CfgBinParseStatus(
            headerIsValid,
            entryRangeValid,
            stringRangeValid,
            footerRangeValid,
            layoutIsValid,
            entriesParsed);

        return CreateDocument(
            bytes,
            actualFormat,
            version,
            headerLength,
            entryOffset,
            entryLength,
            stringOffset,
            stringLength,
            footerOffset,
            parseStatus,
            entries,
            paddingRegions,
            unknownRegions,
            issues);
    }

    private static bool ParseEntries(
        byte[] bytes,
        string issuePrefix,
        uint declaredEntryCount,
        int entryOffset,
        int entryRegionEnd,
        List<CfgBinEntry> entries,
        List<CfgBinUnknownRegion> unknownRegions,
        List<CfgBinPaddingRegion> paddingRegions,
        List<CfgBinStructuralIssue> issues)
    {
        var position = entryOffset;
        for (var index = 0u; index < declaredEntryCount; index++)
        {
            if (position > entryRegionEnd - EntryFixedLength)
            {
                issues.Add(new CfgBinStructuralIssue(
                    issuePrefix + "-STRUCT-001",
                    Math.Min(position, bytes.Length),
                    "complete 16-byte entry header",
                    "truncated entry",
                    "Restore the declared entry or reduce the entry count."));
                return false;
            }

            var span = bytes.AsSpan(position, entryRegionEnd - position);
            var recordLength = BinaryPrimitives.ReadUInt32LittleEndian(span[..4]);
            if (recordLength < EntryFixedLength || recordLength > (uint)span.Length)
            {
                issues.Add(new CfgBinStructuralIssue(
                    issuePrefix + "-STRUCT-001",
                    position,
                    $"record length between {EntryFixedLength} and {span.Length}",
                    $"record length {FormatUInt32(recordLength)}",
                    "Restore the entry record length and bounds."));
                return false;
            }

            var record = span[..checked((int)recordLength)];
            var parentId = BinaryPrimitives.ReadInt32LittleEndian(record.Slice(4, 4));
            var declaredChildCount = BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(8, 2));
            var parameterCount = BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(10, 2));
            var descriptorCount = record[12];
            var stringReferenceCount = record[13];
            var actualChildCount = BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(14, 2));
            var requiredLength = checked(
                EntryFixedLength +
                descriptorCount +
                (actualChildCount * sizeof(int)) +
                (stringReferenceCount * sizeof(uint)));

            if (requiredLength > record.Length)
            {
                issues.Add(new CfgBinStructuralIssue(
                    issuePrefix + "-STRUCT-001",
                    position,
                    $"record length >= {requiredLength}",
                    $"record length {record.Length}",
                    "Restore the complete descriptor, child, and string-reference arrays."));
                return false;
            }

            var descriptorBytes = record.Slice(EntryFixedLength, descriptorCount).ToArray();
            var childPosition = EntryFixedLength + descriptorCount;
            var childIndexes = new int[actualChildCount];
            for (var childIndex = 0; childIndex < childIndexes.Length; childIndex++)
            {
                childIndexes[childIndex] = BinaryPrimitives.ReadInt32LittleEndian(
                    record.Slice(childPosition + (childIndex * sizeof(int)), sizeof(int)));
            }

            childPosition += childIndexes.Length * sizeof(int);
            var stringOffsets = new uint[stringReferenceCount];
            for (var referenceIndex = 0; referenceIndex < stringOffsets.Length; referenceIndex++)
            {
                stringOffsets[referenceIndex] = BinaryPrimitives.ReadUInt32LittleEndian(
                    record.Slice(childPosition + (referenceIndex * sizeof(uint)), sizeof(uint)));
            }

            var unknownOffset = childPosition + (stringOffsets.Length * sizeof(uint));
            var unknownBytes = record[unknownOffset..].ToArray();
            var entry = new CfgBinEntry(
                checked((int)index),
                position,
                record.Length,
                parentId,
                declaredChildCount,
                actualChildCount,
                parameterCount,
                descriptorBytes,
                childIndexes,
                stringOffsets,
                unknownBytes);
            entries.Add(entry);

            if (unknownBytes.Length > 0)
            {
                unknownRegions.Add(new CfgBinUnknownRegion(
                    $"entry-{entry.Index}-payload",
                    entry.UnknownBytesOffset,
                    bytes.AsMemory(entry.UnknownBytesOffset, unknownBytes.Length)));
            }

            position = checked(position + record.Length);
        }

        if (position < entryRegionEnd)
        {
            paddingRegions.Add(new CfgBinPaddingRegion(
                "entry-region",
                position,
                bytes.AsMemory(position, entryRegionEnd - position)));
        }

        return true;
    }

    private static void ValidateFooter(
        byte[] bytes,
        string issuePrefix,
        CfgBinFormat actualFormat,
        int footerOffset,
        List<CfgBinStructuralIssue> issues)
    {
        if (footerOffset < 0 || footerOffset > bytes.Length || FooterLength > bytes.Length - footerOffset)
        {
            return;
        }

        var footer = bytes.AsSpan(footerOffset, FooterLength);
        var isT2b = footer[0] == 0x01 &&
            footer[1] == (byte)'T' &&
            footer[2] == (byte)'2' &&
            footer[3] == (byte)'B' &&
            footer[4] == 0xFE;
        var isRdbn = footer[0] == 0x01 &&
            footer[1] == (byte)'R' &&
            footer[2] == (byte)'D' &&
            footer[3] == (byte)'B' &&
            footer[4] == (byte)'N' &&
            footer[5] == 0xFE;

        var validFooter = actualFormat switch
        {
            CfgBinFormat.T2b => isT2b,
            CfgBinFormat.Rdbn => isRdbn,
            _ => isT2b || isRdbn,
        };
        if (!validFooter)
        {
            issues.Add(new CfgBinStructuralIssue(
                issuePrefix + "-STRUCT-001",
                footerOffset,
                "a valid T2B or RDBN footer signature",
                $"footer bytes {Convert.ToHexString(footer[..Math.Min(6, footer.Length)])}",
                "Restore the footer signature before the trailing reserved bytes."));
        }
    }

    private static bool ValidateRange(
        List<CfgBinStructuralIssue> issues,
        string issuePrefix,
        int fileLength,
        string name,
        uint start,
        uint length,
        int headerFieldOffset,
        int minimumLength)
    {
        var end = (ulong)start + length;
        if (length < minimumLength || start > (uint)fileLength || end > (ulong)fileLength)
        {
            issues.Add(new CfgBinStructuralIssue(
                issuePrefix + "-STRUCT-001",
                headerFieldOffset,
                $"{name} within file bounds 0x00000000..{FormatUInt32((uint)fileLength)} with at least {minimumLength} bytes",
                $"{name} 0x{start:X8}..0x{end:X8} ({FormatUInt32(length)} bytes)",
                $"Restore the {name} offset and length in the CfgBin header."));
            return false;
        }

        return true;
    }

    private static CfgBinFormat ReadMagic(byte[] bytes)
    {
        if (bytes.Length < 4)
        {
            return CfgBinFormat.Unknown;
        }

        var magic = bytes.AsSpan(0, 4);
        if (magic.SequenceEqual("T2B\0"u8))
        {
            return CfgBinFormat.T2b;
        }

        return magic.SequenceEqual("RDBN"u8) ? CfgBinFormat.Rdbn : CfgBinFormat.Unknown;
    }

    private static string ExpectedMagic(CfgBinFormat format) => format switch
    {
        CfgBinFormat.T2b => "T2B\\0",
        CfgBinFormat.Rdbn => "RDBN",
        _ => "T2B\\0 or RDBN",
    };

    private static string DescribeMagic(byte[] bytes)
    {
        if (bytes.Length == 0)
        {
            return "empty file";
        }

        return $"header magic {Convert.ToHexString(bytes.AsSpan(0, Math.Min(4, bytes.Length)))}";
    }

    private static int ToOffset(uint value, int fileLength) =>
        value <= (uint)fileLength ? (int)value : fileLength;

    private static int ToLength(uint value, int fileLength) =>
        value <= (uint)fileLength ? (int)value : 0;

    private static string FormatUInt32(uint value) => FormattableString.Invariant($"0x{value:X8}");

    private static string FormatUInt64(ulong value) => FormattableString.Invariant($"0x{value:X8}");

    private static CfgBinDocument CreateDocument(
        byte[] bytes,
        CfgBinFormat format,
        ushort version,
        int headerLength,
        int entryOffset,
        int entryLength,
        int stringOffset,
        int stringLength,
        int footerOffset,
        CfgBinParseStatus parseStatus,
        List<CfgBinEntry> entries,
        List<CfgBinPaddingRegion> paddingRegions,
        List<CfgBinUnknownRegion> unknownRegions,
        List<CfgBinStructuralIssue> issues)
    {
        var document = new CfgBinDocument(
            bytes,
            format,
            version,
            headerLength,
            entryOffset,
            entryLength,
            stringOffset,
            stringLength,
            footerOffset,
            parseStatus,
            entries,
            paddingRegions,
            unknownRegions,
            issues);
        if (footerOffset >= 0 && FooterLength <= bytes.Length - footerOffset)
        {
            document.FooterLength = FooterLength;
        }

        return document;
    }
}
