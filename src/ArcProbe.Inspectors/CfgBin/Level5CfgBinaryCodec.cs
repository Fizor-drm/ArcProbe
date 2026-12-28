using System.Buffers.Binary;
using System.Text;

namespace ArcProbe.Inspectors.CfgBin;

public sealed class Level5CfgBinaryCodec
{
    private const int EntryHeaderLength = 16;
    private const int ChecksumHeaderLength = 16;
    private const int FooterLength = 16;
    private const uint FooterMagic = 0x62327401;
    private const int Alignment = 16;
    private const string IssuePrefix = "L5-CFG-LEVEL5";
    private static readonly UTF8Encoding StrictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);
    private static readonly Encoding StrictShiftJis = CreateStrictShiftJis();

    public CfgBinDocument Parse(ReadOnlyMemory<byte> bytes) => Parse(bytes.ToArray());

    public CfgBinDocument ParseUnsupportedRdbn(ReadOnlyMemory<byte> bytes)
        => ParseUnsupported(
            bytes,
            "L5-CFG-LEVEL5-UNSUPPORTED-RDBN",
            "the complete 32-byte synthetic RDBN header contract",
            "an RDBN or RDBNP header that does not match the synthetic contract",
            "Use a dedicated real RDBN codec; do not reinterpret this file as the synthetic fixture format.");

    public CfgBinDocument ParseUnsupportedT2b(ReadOnlyMemory<byte> bytes)
        => ParseUnsupported(
            bytes,
            "L5-CFG-LEVEL5-UNSUPPORTED-T2B",
            "the complete synthetic T2B header and footer contract",
            "a T2B-prefixed input that does not match the synthetic contract",
            "Use a valid synthetic T2B fixture or a complete real Level-5 CfgBin layout.");

    public CfgBinDocument ParseUnsupportedHeader(ReadOnlyMemory<byte> bytes)
        => ParseUnsupported(
            bytes,
            "L5-CFG-LEVEL5-UNSUPPORTED-HEADER",
            "a complete real Level-5 CfgBin layout or a complete synthetic T2B/RDBN header",
            "unrecognized or incomplete CfgBin structure",
            "Restore a complete supported header, section layout, and footer before inspection.");

    private static CfgBinDocument ParseUnsupported(
        ReadOnlyMemory<byte> bytes,
        string code,
        string expected,
        string actual,
        string remediationHint)
    {
        var originalBytes = bytes.ToArray();
        var issues = new List<CfgBinStructuralIssue>
        {
            new(code, 0, expected, actual, remediationHint),
        };
        return CreateDocument(
            originalBytes,
            0,
            EntryHeaderLength,
            0,
            0,
            0,
            0,
            Math.Max(0, originalBytes.Length - FooterLength),
            CfgBinParseStatus.Invalid,
            [],
            [],
            [],
            issues,
            CfgBinTextEncoding.Unknown,
            null,
            CfgBinHashVariant.Unknown,
            null,
            null,
            null);
    }

    internal static bool HasLayoutEvidence(ReadOnlySpan<byte> bytes)
    {
        var document = new Level5CfgBinaryCodec().Parse(bytes.ToArray());
        return HasCompleteRealLayoutEvidence(document);
    }

    internal static bool TryParseRealLayoutEvidence(
        ReadOnlyMemory<byte> bytes,
        out CfgBinDocument document)
    {
        document = new Level5CfgBinaryCodec().Parse(bytes);
        return HasCompleteRealLayoutEvidence(document);
    }

    internal static bool HasCompleteSyntheticT2bContract(ReadOnlySpan<byte> bytes) =>
        HasCompleteSyntheticContract(bytes, "T2B\0"u8, "T2B"u8);

    internal static bool HasCompleteSyntheticRdbnContract(ReadOnlySpan<byte> bytes) =>
        HasCompleteSyntheticContract(bytes, "RDBN"u8, "RDBN"u8);

    private static bool HasCompleteSyntheticContract(
        ReadOnlySpan<byte> bytes,
        ReadOnlySpan<byte> headerMagic,
        ReadOnlySpan<byte> footerMagic)
    {
        if (bytes.Length < 32 || !bytes[..4].SequenceEqual(headerMagic))
        {
            return false;
        }

        var version = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(4, 2));
        var headerLength = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(6, 2));
        var entryOffset = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(12, 4));
        var entryLength = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(16, 4));
        var stringOffset = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(20, 4));
        var stringLength = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(24, 4));
        var footerOffset = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(28, 4));
        if (version != 1 || headerLength < 32 || headerLength > bytes.Length || entryOffset != headerLength)
        {
            return false;
        }

        if ((long)entryOffset + entryLength != stringOffset ||
            (long)stringOffset + stringLength > footerOffset ||
            (long)footerOffset + FooterLength != bytes.Length)
        {
            return false;
        }

        var footer = bytes.Slice((int)footerOffset, FooterLength);
        return footer[0] == 0x01 &&
            footer.Slice(1, footerMagic.Length).SequenceEqual(footerMagic) &&
            footer[1 + footerMagic.Length] == 0xFE;
    }

    private static bool HasCompleteRealLayoutEvidence(CfgBinDocument document) =>
        document.TextEncoding != CfgBinTextEncoding.Unknown &&
        document.EncodingId.HasValue &&
        document.Checksum is not null &&
        document.ParseStatus.HasValidHeader &&
        document.ParseStatus.HasValidEntryRegion &&
        document.ParseStatus.HasValidStringTable &&
        document.ParseStatus.HasValidFooterRange &&
        document.ParseStatus.EntriesParsed &&
        document.StructuralIssues.All(issue => issue.Code == IssuePrefix + "-CHECKSUM-001");

    public static bool IsCompleteRealLayoutEvidence(ReadOnlyMemory<byte> bytes)
    {
        var document = new Level5CfgBinaryCodec().Parse(bytes);
        return HasCompleteRealLayoutEvidence(document) &&
            document.StructuralIssues.Count == 0 &&
            HasCompleteEntryEvidence(document) &&
            HasCompleteChecksumEvidence(document);
    }

    private static bool HasCompleteEntryEvidence(CfgBinDocument document)
    {
        var bytes = document.OriginalBytes.Span;
        if (document.StringTableOffset % Alignment != 0 ||
            document.StringTableOffset < EntryHeaderLength ||
            !IsValidEncoding(
                document.TextEncoding,
                bytes,
                document.StringTableOffset,
                document.StringTableLength))
        {
            return false;
        }

        var cursor = EntryHeaderLength;
        var valueWidth = 0;
        var referencedStrings = new HashSet<int>();
        foreach (var entry in document.Entries)
        {
            if (entry.RecordOffset != cursor ||
                entry.DescriptorOffset != entry.RecordOffset + 5 ||
                entry.DescriptorBytes.Length != (entry.ParameterCount + 3) / 4)
            {
                return false;
            }

            var descriptor = entry.DescriptorBytes.Span;
            var stringReferenceCount = 0;
            for (var parameter = 0; parameter < entry.ParameterCount; parameter++)
            {
                var type = (descriptor[parameter / 4] >> ((parameter % 4) * 2)) & 0b11;
                if (type == 3)
                {
                    return false;
                }

                if (type == 0)
                {
                    stringReferenceCount++;
                }
            }

            for (var parameter = entry.ParameterCount; parameter < descriptor.Length * 4; parameter++)
            {
                if (((descriptor[parameter / 4] >> ((parameter % 4) * 2)) & 0b11) != 0)
                {
                    return false;
                }
            }

            if (entry.StringReferences.Count != stringReferenceCount)
            {
                return false;
            }

            var descriptorEnd = checked(entry.DescriptorOffset + descriptor.Length);
            var valuesStart = checked((descriptorEnd + 3) & ~3);
            var valuesLength = entry.RecordLength - (valuesStart - entry.RecordOffset);
            var entryValueWidth = 0;
            if (entry.ParameterCount == 0)
            {
                if (valuesLength != 0)
                {
                    return false;
                }
            }
            else
            {
                if (valuesLength <= 0 || valuesLength % entry.ParameterCount != 0)
                {
                    return false;
                }

                entryValueWidth = valuesLength / entry.ParameterCount;
                if (entryValueWidth is not (sizeof(int) or sizeof(long)) ||
                    (valueWidth != 0 && valueWidth != entryValueWidth))
                {
                    return false;
                }

                valueWidth = entryValueWidth;
            }

            var recordEnd = checked(entry.RecordOffset + entry.RecordLength);
            if (recordEnd > document.StringTableOffset)
            {
                return false;
            }

            foreach (var reference in entry.StringReferences)
            {
                if (reference.Offset < valuesStart ||
                    reference.Offset > recordEnd - entryValueWidth ||
                    !IsValidStringReference(
                        bytes,
                        document,
                        reference.Value,
                        referencedStrings))
                {
                    return false;
                }
            }

            cursor = recordEnd;
        }

        if (document.StringTableOffset - cursor is < 0 or >= Alignment)
        {
            return false;
        }

        return AreAllStringSegmentsReferenced(
            bytes,
            document.StringTableOffset,
            document.StringTableLength,
            referencedStrings);
    }

    private static bool IsValidStringReference(
        ReadOnlySpan<byte> bytes,
        CfgBinDocument document,
        long value,
        HashSet<int> referencedStrings)
    {
        if (value == -1)
        {
            return true;
        }

        if (value < 0 || value >= document.StringTableLength)
        {
            return false;
        }

        var stringOffset = document.StringTableOffset + checked((int)value);
        var remaining = bytes[stringOffset..(document.StringTableOffset + document.StringTableLength)];
        if (remaining.IndexOf((byte)0) < 0)
        {
            return false;
        }

        if (value > 0 &&
            bytes[stringOffset - 1] != 0 &&
            !IsCharacterBoundary(
                bytes,
                document.StringTableOffset,
                stringOffset,
                document.TextEncoding))
        {
            return false;
        }

        referencedStrings.Add(checked((int)value));
        return true;
    }

    private static bool AreAllStringSegmentsReferenced(
        ReadOnlySpan<byte> bytes,
        int tableOffset,
        int tableLength,
        HashSet<int> references)
    {
        if (tableLength == 0)
        {
            return references.Count == 0;
        }

        var segmentStart = 0;
        for (var position = 0; position < tableLength; position++)
        {
            if (bytes[tableOffset + position] != 0)
            {
                continue;
            }

            var segmentEnd = position;
            var referenced = segmentStart == segmentEnd
                ? references.Contains(segmentStart)
                : references.Any(reference =>
                    reference >= segmentStart && reference < segmentEnd);
            if (!referenced)
            {
                return false;
            }

            segmentStart = position + 1;
        }

        return segmentStart == tableLength;
    }

    private static bool HasCompleteChecksumEvidence(CfgBinDocument document)
    {
        var bytes = document.OriginalBytes.ToArray();
        if (document.Checksum is not { } checksum ||
            !TryParseChecksumLayout(
                bytes,
                checksum.SectionOffset,
                document.FooterOffset,
                out var layout))
        {
            return false;
        }

        if (!IsValidEncoding(
                document.TextEncoding,
                bytes,
                layout.NameStart,
                layout.NameLength))
        {
            return false;
        }

        var standardMatches = true;
        var jamMatches = true;
        var hashes = new HashSet<uint>();
        for (var index = 0; index < layout.RecordCount; index++)
        {
            var recordOffset = checked(layout.Offset + ChecksumHeaderLength + (index * 8));
            var storedHash = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(recordOffset, 4));
            var nameOffset = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(recordOffset + 4, 4));
            if (nameOffset >= layout.NameLength)
            {
                return false;
            }

            var nameStart = checked(layout.NameStart + (int)nameOffset);
            var nameEnd = bytes.AsSpan(nameStart, layout.NameEnd - nameStart).IndexOf((byte)0);
            if (nameEnd < 0 ||
                (nameOffset > 0 &&
                 bytes[nameStart - 1] != 0 &&
                 !IsCharacterBoundary(bytes, layout.NameStart, nameStart, document.TextEncoding)))
            {
                return false;
            }

            standardMatches &= ComputeCrc32(bytes, nameStart, nameEnd, uint.MaxValue) == storedHash;
            jamMatches &= ComputeCrc32(bytes, nameStart, nameEnd, 0) == storedHash;
            hashes.Add(storedHash);
        }

        if (!standardMatches && !jamMatches)
        {
            return false;
        }

        foreach (var entry in document.Entries)
        {
            var entryHash = BinaryPrimitives.ReadUInt32LittleEndian(
                bytes.AsSpan(entry.RecordOffset, 4));
            if (!hashes.Contains(entryHash))
            {
                return false;
            }
        }

        return true;
    }

    private static CfgBinDocument Parse(byte[] originalBytes)
    {
        var issues = new List<CfgBinStructuralIssue>();
        var paddingRegions = new List<CfgBinPaddingRegion>();
        var unknownRegions = new List<CfgBinUnknownRegion>();
        if (originalBytes.Length < EntryHeaderLength + ChecksumHeaderLength + FooterLength)
        {
            issues.Add(new CfgBinStructuralIssue(
                IssuePrefix + "-STRUCT-001",
                0,
                $"at least {EntryHeaderLength + ChecksumHeaderLength + FooterLength} bytes",
                $"{originalBytes.Length} bytes",
                "Restore the complete Level-5 CfgBin header, sections, and footer."));
            return CreateDocument(
                originalBytes,
                0,
                EntryHeaderLength,
                0,
                0,
                0,
                0,
                0,
                CfgBinParseStatus.Invalid,
                [],
                paddingRegions,
                unknownRegions,
                issues,
                CfgBinTextEncoding.Unknown,
                null,
                CfgBinHashVariant.Unknown,
                null,
                null,
                null);
        }

        var declaredEntryCount = BinaryPrimitives.ReadUInt32LittleEndian(originalBytes.AsSpan(0, 4));
        var declaredStringOffset = BinaryPrimitives.ReadUInt32LittleEndian(originalBytes.AsSpan(4, 4));
        var declaredStringLength = BinaryPrimitives.ReadUInt32LittleEndian(originalBytes.AsSpan(8, 4));
        var declaredStringCount = BinaryPrimitives.ReadUInt32LittleEndian(originalBytes.AsSpan(12, 4));
        var footerOffset = originalBytes.Length - FooterLength;
        var footer = originalBytes.AsSpan(footerOffset, FooterLength);
        var footerMagicValid = BinaryPrimitives.ReadUInt32LittleEndian(footer[..4]) == FooterMagic;
        var encodingId = BinaryPrimitives.ReadInt16LittleEndian(footer.Slice(6, 2));
        var textEncoding = DecodeTextEncoding(encodingId);
        var footerValid = footerMagicValid && textEncoding != CfgBinTextEncoding.Unknown;

        if (!footerMagicValid)
        {
            issues.Add(new CfgBinStructuralIssue(
                IssuePrefix + "-FOOTER-001",
                footerOffset,
                "the 0x62327401 Level-5 T2B footer signature",
                $"footer signature 0x{BinaryPrimitives.ReadUInt32LittleEndian(footer[..4]):X8}",
                "Restore the footer signature at the final 16 bytes of the file."));
        }

        if (textEncoding == CfgBinTextEncoding.Unknown)
        {
            issues.Add(new CfgBinStructuralIssue(
                IssuePrefix + "-FOOTER-002",
                footerOffset + 6,
                "footer string encoding id 0 (Shift-JIS), 1 (UTF-8), 256, or 257",
                $"encoding id {encodingId}",
                "Use a supported footer string encoding id."));
        }

        unknownRegions.Add(new CfgBinUnknownRegion(
            "footer-reserved",
            footerOffset + 4,
            originalBytes.AsMemory(footerOffset + 4, 2)));
        unknownRegions.Add(new CfgBinUnknownRegion(
            "footer-reserved",
            footerOffset + 8,
            originalBytes.AsMemory(footerOffset + 8, 2)));

        var stringEndLong = (long)declaredStringOffset + declaredStringLength;
        if (declaredStringOffset < EntryHeaderLength ||
            stringEndLong > footerOffset ||
            declaredStringCount > declaredStringLength)
        {
            issues.Add(new CfgBinStructuralIssue(
                IssuePrefix + "-STRUCT-001",
                4,
                "string data after the 16-byte header and before the checksum section",
                $"string range 0x{declaredStringOffset:X8}..0x{stringEndLong:X8} with {declaredStringCount} strings",
                "Restore the string-data offset, length, and declared count."));
            return CreateDocument(
                originalBytes,
                0,
                EntryHeaderLength,
                0,
                0,
                0,
                0,
                footerOffset,
                new CfgBinParseStatus(false, false, false, footerValid, false, false),
                [],
                paddingRegions,
                unknownRegions,
                issues,
                textEncoding,
                encodingId,
                CfgBinHashVariant.Unknown,
                null,
                null,
                null);
        }

        var stringOffset = checked((int)declaredStringOffset);
        var stringLength = checked((int)declaredStringLength);
        var stringEnd = checked((int)stringEndLong);
        var valueStringsValid = ValidateStringBlob(
            originalBytes,
            stringOffset,
            stringLength,
            declaredStringCount,
            12,
            "value string",
            issues);

        var checksumOffsetLong = Align16(stringEndLong);
        if (checksumOffsetLong < 0 || checksumOffsetLong > footerOffset)
        {
            issues.Add(new CfgBinStructuralIssue(
                IssuePrefix + "-CHECKSUM-002",
                stringEnd,
                "a checksum section between string data and the footer",
                $"aligned checksum offset 0x{checksumOffsetLong:X8} beyond footer 0x{footerOffset:X8}",
                "Remove the overlap between the string data and checksum section."));
            return CreateDocument(
                originalBytes,
                0,
                EntryHeaderLength,
                EntryHeaderLength,
                checked(stringOffset - EntryHeaderLength),
                stringOffset,
                stringLength,
                footerOffset,
                new CfgBinParseStatus(true, false, valueStringsValid, footerValid, false, false),
                [],
                paddingRegions,
                unknownRegions,
                issues,
                textEncoding,
                encodingId,
                CfgBinHashVariant.Unknown,
                new CfgBinStringLayout(
                    stringOffset,
                    stringLength,
                    declaredStringCount,
                    0,
                    0,
                    AllowsSharedSuffixes: true),
                null,
                null);
        }

        var checksumOffset = checked((int)checksumOffsetLong);
        if (stringEnd < checksumOffset)
        {
            paddingRegions.Add(new CfgBinPaddingRegion(
                "string-table",
                stringEnd,
                originalBytes.AsMemory(stringEnd, checksumOffset - stringEnd)));
        }

        if (!TryParseChecksumLayout(
                originalBytes,
                checksumOffset,
                footerOffset,
                out var checksumLayout))
        {
            issues.Add(new CfgBinStructuralIssue(
                IssuePrefix + "-CHECKSUM-002",
                checksumOffset,
                "a checksum header, records, and name strings ending exactly at the footer",
                "checksum section overlaps a neighboring region or does not end at the footer",
                "Restore the checksum section size, record count, string offset, and string size."));
            return CreateDocument(
                originalBytes,
                0,
                EntryHeaderLength,
                EntryHeaderLength,
                checked(stringOffset - EntryHeaderLength),
                stringOffset,
                stringLength,
                footerOffset,
                new CfgBinParseStatus(true, false, valueStringsValid, footerValid, false, false),
                [],
                paddingRegions,
                unknownRegions,
                issues,
                textEncoding,
                encodingId,
                CfgBinHashVariant.Unknown,
                new CfgBinStringLayout(
                    stringOffset,
                    stringLength,
                    declaredStringCount,
                    0,
                    0,
                    AllowsSharedSuffixes: true),
                null,
                null);
        }

        var intLayoutValid = TryParseEntryLayout(
            originalBytes,
            declaredEntryCount,
            sizeof(int),
            stringOffset,
            out var intCandidate);
        var longLayoutValid = TryParseEntryLayout(
            originalBytes,
            declaredEntryCount,
            sizeof(long),
            stringOffset,
            out var longCandidate);
        if (!intLayoutValid && !longLayoutValid)
        {
            issues.Add(new CfgBinStructuralIssue(
                IssuePrefix + "-STRUCT-001",
                EntryHeaderLength,
                "complete 4-byte or 8-byte value entries ending within 15 bytes of the string data",
                $"{declaredEntryCount} declared entries before string offset 0x{stringOffset:X8}",
                "Restore the entry count, packed type bytes, values, and alignment before the string data."));
            return CreateEntrySelectionFailure(
                originalBytes,
                stringOffset,
                stringLength,
                footerOffset,
                valueStringsValid,
                footerValid,
                checksumLayout,
                textEncoding,
                encodingId,
                paddingRegions,
                unknownRegions,
                issues);
        }

        var entryCandidate = SelectEntryLayout(
            originalBytes,
            intLayoutValid ? intCandidate : null,
            longLayoutValid ? longCandidate : null,
            checksumLayout,
            stringOffset,
            stringLength,
            textEncoding,
            valueStringsValid,
            issues);
        if (entryCandidate is null)
        {
            return CreateEntrySelectionFailure(
                originalBytes,
                stringOffset,
                stringLength,
                footerOffset,
                valueStringsValid,
                footerValid,
                checksumLayout,
                textEncoding,
                encodingId,
                paddingRegions,
                unknownRegions,
                issues);
        }

        var rawEntries = entryCandidate.Entries;
        var entries = ConvertEntries(rawEntries, paddingRegions, unknownRegions);
        if (entryCandidate.RawEnd < stringOffset)
        {
            paddingRegions.Add(new CfgBinPaddingRegion(
                "entry-region",
                entryCandidate.RawEnd,
                originalBytes.AsMemory(entryCandidate.RawEnd, stringOffset - entryCandidate.RawEnd)));
        }

        if (checksumLayout.RecordEnd < checksumLayout.NameStart)
        {
            paddingRegions.Add(new CfgBinPaddingRegion(
                "checksum-dictionary",
                checksumLayout.RecordEnd,
                originalBytes.AsMemory(
                    checksumLayout.RecordEnd,
                    checksumLayout.NameStart - checksumLayout.RecordEnd)));
        }

        if (checksumLayout.NameEnd < checksumLayout.End)
        {
            paddingRegions.Add(new CfgBinPaddingRegion(
                "checksum-string-table",
                checksumLayout.NameEnd,
                originalBytes.AsMemory(
                    checksumLayout.NameEnd,
                    checksumLayout.End - checksumLayout.NameEnd)));
        }

        paddingRegions.Add(new CfgBinPaddingRegion(
            "footer",
            footerOffset + 10,
            originalBytes.AsMemory(footerOffset + 10, FooterLength - 10)));

        var checksumNamesValid = ValidateStringBlob(
            originalBytes,
            checksumLayout.NameStart,
            checksumLayout.NameLength,
            checked((uint)checksumLayout.RecordCount),
            checksumLayout.Offset + 4,
            "checksum name",
            issues);
        var hashVariant = CfgBinHashVariant.Unknown;
        if (checksumNamesValid)
        {
            bool checksumValid;
            (hashVariant, checksumValid) = ValidateChecksums(
                originalBytes,
                checksumLayout,
                textEncoding,
                issues);
            if (checksumValid)
            {
                _ = ValidateEntryChecksums(originalBytes, rawEntries, checksumLayout, issues);
            }
        }

        var stringLayout = new CfgBinStringLayout(
            stringOffset,
            stringLength,
            declaredStringCount,
            checksumLayout.NameStart,
            checksumLayout.NameLength,
            AllowsSharedSuffixes: true);
        var checksumMetadata = new CfgBinChecksumMetadata(
            checksumLayout.Offset,
            checksumLayout.Length,
            checksumLayout.RecordCount,
            checksumLayout.NameStart,
            checksumLayout.NameLength);
        var boundaries = new CfgBinAlignmentBoundary[]
        {
            new("entry region start", EntryHeaderLength),
            new("entry region end", stringOffset),
            new("string table start", stringOffset),
            new("checksum section start", checksumOffset),
            new("checksum name table start", checksumLayout.NameStart),
            new("footer start", footerOffset),
            new("file length", originalBytes.Length),
        };
        var layoutValid = issues.Count == 0;
        var parseStatus = new CfgBinParseStatus(
            HasValidHeader: true,
            HasValidEntryRegion: true,
            HasValidStringTable: valueStringsValid && checksumNamesValid,
            HasValidFooterRange: footerValid,
            HasValidLayout: layoutValid,
            EntriesParsed: true);
        return CreateDocument(
            originalBytes,
            0,
            EntryHeaderLength,
            EntryHeaderLength,
            checked(stringOffset - EntryHeaderLength),
            stringOffset,
            stringLength,
            footerOffset,
            parseStatus,
            entries,
            paddingRegions,
            unknownRegions,
            issues,
            textEncoding,
            encodingId,
            hashVariant,
            stringLayout,
            checksumMetadata,
            boundaries);
    }

    private static EntryCandidate? SelectEntryLayout(
        byte[] bytes,
        EntryCandidate? intCandidate,
        EntryCandidate? longCandidate,
        ChecksumLayout checksumLayout,
        int stringOffset,
        int stringLength,
        CfgBinTextEncoding encoding,
        bool valueStringsValid,
        List<CfgBinStructuralIssue> issues)
    {
        if (intCandidate is null)
        {
            return longCandidate;
        }

        if (longCandidate is null || AreLayoutsEquivalent(intCandidate, longCandidate))
        {
            return intCandidate;
        }

        var checksumHashes = new HashSet<uint>();
        for (var index = 0; index < checksumLayout.RecordCount; index++)
        {
            var recordOffset = checksumLayout.Offset + ChecksumHeaderLength + (index * 8);
            checksumHashes.Add(BinaryPrimitives.ReadUInt32LittleEndian(
                bytes.AsSpan(recordOffset, 4)));
        }

        var intValidReferences = CountValidStringReferences(
            bytes,
            intCandidate.Entries,
            stringOffset,
            stringLength,
            encoding,
            valueStringsValid);
        var longValidReferences = CountValidStringReferences(
            bytes,
            longCandidate.Entries,
            stringOffset,
            stringLength,
            encoding,
            valueStringsValid);
        if (intValidReferences != longValidReferences)
        {
            return intValidReferences > longValidReferences ? intCandidate : longCandidate;
        }

        var intChecksumMatches = CountChecksumMatches(intCandidate.Entries, checksumHashes);
        var longChecksumMatches = CountChecksumMatches(longCandidate.Entries, checksumHashes);
        if (intChecksumMatches != longChecksumMatches)
        {
            return intChecksumMatches > longChecksumMatches ? intCandidate : longCandidate;
        }

        issues.Add(new CfgBinStructuralIssue(
            IssuePrefix + "-ENTRY-LAYOUT-AMBIGUOUS",
            EntryHeaderLength,
            "a unique 4-byte or 8-byte entry layout supported by string references and checksum names",
            "both entry value widths produce complete candidate layouts with equal evidence",
            "Use a non-ambiguous entry layout or a dedicated schema that identifies the value width."));
        return null;
    }

    private static bool AreLayoutsEquivalent(EntryCandidate left, EntryCandidate right)
    {
        if (left.Entries.Length != right.Entries.Length)
        {
            return false;
        }

        for (var index = 0; index < left.Entries.Length; index++)
        {
            var leftEntry = left.Entries[index];
            var rightEntry = right.Entries[index];
            if (leftEntry.RecordOffset != rightEntry.RecordOffset ||
                leftEntry.RecordLength != rightEntry.RecordLength ||
                leftEntry.NameHash != rightEntry.NameHash ||
                !leftEntry.DescriptorBytes.AsSpan().SequenceEqual(rightEntry.DescriptorBytes) ||
                !leftEntry.Types.AsSpan().SequenceEqual(rightEntry.Types) ||
                !leftEntry.Values.AsSpan().SequenceEqual(rightEntry.Values))
            {
                return false;
            }
        }

        return true;
    }

    private static int CountValidStringReferences(
        byte[] bytes,
        IReadOnlyList<RawEntry> entries,
        int stringOffset,
        int stringLength,
        CfgBinTextEncoding encoding,
        bool valueStringsValid)
    {
        if (!valueStringsValid)
        {
            return 0;
        }

        var valid = 0;
        foreach (var entry in entries)
        {
            for (var parameterIndex = 0; parameterIndex < entry.Types.Length; parameterIndex++)
            {
                if (entry.Types[parameterIndex] != 0)
                {
                    continue;
                }

                var value = entry.Values[parameterIndex];
                if (value == -1)
                {
                    valid++;
                    continue;
                }

                if (value < 0 || value >= stringLength)
                {
                    continue;
                }

                var referenceOffset = checked(stringOffset + (int)value);
                if (bytes.AsSpan(referenceOffset, stringLength - (int)value).IndexOf((byte)0) < 0)
                {
                    continue;
                }

                if (value > 0 &&
                    bytes[referenceOffset - 1] != 0 &&
                    !IsCharacterBoundary(bytes, stringOffset, referenceOffset, encoding))
                {
                    continue;
                }

                valid++;
            }
        }

        return valid;
    }

    private static int CountChecksumMatches(
        IReadOnlyList<RawEntry> entries,
        IReadOnlySet<uint> checksumHashes)
    {
        var matches = 0;
        foreach (var entry in entries)
        {
            if (checksumHashes.Contains(entry.NameHash))
            {
                matches++;
            }
        }

        return matches;
    }

    private static bool ValidateStringBlob(
        byte[] bytes,
        int offset,
        int length,
        uint declaredCount,
        int countFieldOffset,
        string kind,
        List<CfgBinStructuralIssue> issues)
    {
        if (length == 0)
        {
            if (declaredCount == 0)
            {
                return true;
            }

            issues.Add(new CfgBinStructuralIssue(
                IssuePrefix + "-STRING-002",
                countFieldOffset,
                $"declared string count 0 matching an empty {kind} blob",
                $"declared string count {declaredCount}",
                $"Restore the {kind} data or its declared string count."));
            return false;
        }

        var segmentStart = offset;
        var terminatorCount = 0u;
        for (var index = offset; index < offset + length; index++)
        {
            if (bytes[index] != 0)
            {
                continue;
            }

            terminatorCount++;
            segmentStart = index + 1;
        }

        if (segmentStart != offset + length)
        {
            issues.Add(new CfgBinStructuralIssue(
                IssuePrefix + "-STRING-002",
                segmentStart,
                $"every stored {kind} value terminated by a NUL byte inside the blob",
                $"unterminated {kind} bytes begin at offset 0x{segmentStart:X8}",
                $"Restore the final {kind} terminator or remove the unreferenced trailing bytes."));
            return false;
        }

        if (terminatorCount != declaredCount)
        {
            issues.Add(new CfgBinStructuralIssue(
                IssuePrefix + "-STRING-002",
                countFieldOffset,
                $"declared string count {terminatorCount} matching the {kind} blob",
                $"declared string count {declaredCount}",
                $"Restore the {kind} blob or its declared string count."));
            return false;
        }

        return true;
    }

    private static CfgBinDocument CreateEntrySelectionFailure(
        byte[] originalBytes,
        int stringOffset,
        int stringLength,
        int footerOffset,
        bool valueStringsValid,
        bool footerValid,
        ChecksumLayout checksumLayout,
        CfgBinTextEncoding textEncoding,
        short encodingId,
        IReadOnlyList<CfgBinPaddingRegion> paddingRegions,
        IReadOnlyList<CfgBinUnknownRegion> unknownRegions,
        IReadOnlyList<CfgBinStructuralIssue> issues)
    {
        var stringLayout = new CfgBinStringLayout(
            stringOffset,
            stringLength,
            BinaryPrimitives.ReadUInt32LittleEndian(originalBytes.AsSpan(12, 4)),
            checksumLayout.NameStart,
            checksumLayout.NameLength,
            AllowsSharedSuffixes: true);
        var checksumMetadata = new CfgBinChecksumMetadata(
            checksumLayout.Offset,
            checksumLayout.Length,
            checksumLayout.RecordCount,
            checksumLayout.NameStart,
            checksumLayout.NameLength);
        var boundaries = new CfgBinAlignmentBoundary[]
        {
            new("entry region start", EntryHeaderLength),
            new("entry region end", stringOffset),
            new("string table start", stringOffset),
            new("checksum section start", checksumLayout.Offset),
            new("checksum name table start", checksumLayout.NameStart),
            new("footer start", footerOffset),
            new("file length", originalBytes.Length),
        };
        return CreateDocument(
            originalBytes,
            0,
            EntryHeaderLength,
            EntryHeaderLength,
            checked(stringOffset - EntryHeaderLength),
            stringOffset,
            stringLength,
            footerOffset,
            new CfgBinParseStatus(true, false, valueStringsValid, footerValid, false, false),
            [],
            paddingRegions,
            unknownRegions,
            issues,
            textEncoding,
            encodingId,
            CfgBinHashVariant.Unknown,
            stringLayout,
            checksumMetadata,
            boundaries);
    }

    private static bool TryParseEntryLayout(
        byte[] bytes,
        uint entryCount,
        int valueLength,
        int stringOffset,
        out EntryCandidate candidate)
    {
        candidate = null!;
        var maximumEntryCount = (uint)((stringOffset - EntryHeaderLength) / 8);
        if (entryCount > maximumEntryCount)
        {
            return false;
        }

        var parsedEntries = new RawEntry[checked((int)entryCount)];
        var position = EntryHeaderLength;
        for (var index = 0; index < parsedEntries.Length; index++)
        {
            var recordOffset = position;
            if (position > stringOffset - 5)
            {
                return false;
            }

            var parameterCount = bytes[position + 4];
            var typeByteCount = (parameterCount + 3) / 4;
            var descriptorOffset = checked(position + 5);
            var descriptorEnd = checked(descriptorOffset + typeByteCount);
            var valuesStart = checked((descriptorEnd + 3) & ~3);
            var valueEnd = checked(valuesStart + (parameterCount * valueLength));
            if (valueEnd > stringOffset)
            {
                return false;
            }

            var descriptorBytes = bytes.AsSpan(descriptorOffset, typeByteCount).ToArray();
            var types = new byte[parameterCount];
            for (var parameterIndex = 0; parameterIndex < parameterCount; parameterIndex++)
            {
                types[parameterIndex] = (byte)(
                    (descriptorBytes[parameterIndex / 4] >> ((parameterIndex % 4) * 2)) & 0b11);
            }

            var values = new long[parameterCount];
            var valueOffsets = new int[parameterCount];
            for (var valueIndex = 0; valueIndex < parameterCount; valueIndex++)
            {
                var valueOffset = checked(valuesStart + (valueIndex * valueLength));
                valueOffsets[valueIndex] = valueOffset;
                values[valueIndex] = valueLength == sizeof(int)
                    ? BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(valueOffset, sizeof(int)))
                    : BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(valueOffset, sizeof(long)));
            }

            var descriptorPadding = bytes.AsSpan(
                descriptorEnd,
                valuesStart - descriptorEnd).ToArray();
            parsedEntries[index] = new RawEntry(
                recordOffset,
                checked(valueEnd - recordOffset),
                BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(recordOffset, 4)),
                descriptorOffset,
                descriptorBytes,
                types,
                values,
                valueOffsets,
                descriptorEnd,
                descriptorPadding);
            position = valueEnd;
        }

        if (stringOffset - position is < 0 or >= Alignment)
        {
            return false;
        }

        candidate = new EntryCandidate(parsedEntries, valueLength, position);
        return true;
    }

    private static List<CfgBinEntry> ConvertEntries(
        IReadOnlyList<RawEntry> rawEntries,
        List<CfgBinPaddingRegion> paddingRegions,
        List<CfgBinUnknownRegion> unknownRegions)
    {
        var entries = new List<CfgBinEntry>(rawEntries.Count);
        for (var index = 0; index < rawEntries.Count; index++)
        {
            var raw = rawEntries[index];
            var stringOffsets = new List<uint>();
            var stringReferences = new List<CfgBinStringReference>();
            for (var parameterIndex = 0; parameterIndex < raw.Types.Length; parameterIndex++)
            {
                if (raw.Types[parameterIndex] != 0)
                {
                    continue;
                }

                var value = raw.Values[parameterIndex];
                stringReferences.Add(new CfgBinStringReference(
                    raw.ValueOffsets[parameterIndex],
                    value));
                if (value is >= 0 and <= uint.MaxValue)
                {
                    stringOffsets.Add((uint)value);
                }
            }

            var firstReferenceOffset = stringReferences.Count == 0
                ? raw.RecordOffset + raw.RecordLength
                : stringReferences[0].Offset;
            entries.Add(new CfgBinEntry(
                index,
                raw.RecordOffset,
                raw.RecordLength,
                parentId: 0,
                declaredChildCount: 0,
                actualChildCount: 0,
                parameterCount: checked((ushort)raw.Types.Length),
                raw.DescriptorBytes,
                childIndexes: [],
                stringOffsets,
                raw.DescriptorPadding,
                stringReferences,
                descriptorOffset: raw.DescriptorOffset,
                childIndexesOffset: raw.DescriptorOffset + raw.DescriptorBytes.Length,
                stringReferenceOffset: firstReferenceOffset,
                unknownBytesOffset: raw.DescriptorPaddingOffset));
            if (raw.DescriptorPadding.Length > 0)
            {
                paddingRegions.Add(new CfgBinPaddingRegion(
                    "entry-descriptor",
                    raw.DescriptorPaddingOffset,
                    raw.DescriptorPadding));
                unknownRegions.Add(new CfgBinUnknownRegion(
                    "entry-descriptor-alignment",
                    raw.DescriptorPaddingOffset,
                    raw.DescriptorPadding));
            }
        }

        return entries;
    }

    private static bool TryParseChecksumLayout(
        byte[] bytes,
        int checksumOffset,
        int footerOffset,
        out ChecksumLayout layout)
    {
        layout = null!;
        if (checksumOffset > footerOffset - ChecksumHeaderLength)
        {
            return false;
        }

        var declaredSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(checksumOffset, 4));
        var declaredCount = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(checksumOffset + 4, 4));
        var declaredNameOffset = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(checksumOffset + 8, 4));
        var declaredNameSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(checksumOffset + 12, 4));
        var declaredEnd = (long)checksumOffset + declaredSize;
        if (declaredEnd != footerOffset ||
            declaredNameOffset < ChecksumHeaderLength ||
            declaredNameOffset > declaredSize ||
            declaredNameSize > declaredSize - declaredNameOffset ||
            declaredCount > int.MaxValue)
        {
            return false;
        }

        var recordEndLong = (long)checksumOffset +
            ChecksumHeaderLength +
            ((long)declaredCount * 8);
        var nameStartLong = (long)checksumOffset + declaredNameOffset;
        var nameEndLong = nameStartLong + declaredNameSize;
        var expectedSize = (long)declaredNameOffset + Align16(declaredNameSize);
        if (recordEndLong > nameStartLong ||
            nameEndLong > declaredEnd ||
            expectedSize != declaredSize ||
            nameStartLong > int.MaxValue ||
            nameEndLong > int.MaxValue)
        {
            return false;
        }

        layout = new ChecksumLayout(
            checksumOffset,
            checked((int)declaredSize),
            checked((int)declaredCount),
            checked((int)recordEndLong),
            checked((int)nameStartLong),
            checked((int)declaredNameSize),
            checked((int)nameEndLong),
            checked((int)declaredEnd));
        return true;
    }

    private static (CfgBinHashVariant Variant, bool IsValid) ValidateChecksums(
        byte[] bytes,
        ChecksumLayout layout,
        CfgBinTextEncoding encoding,
        List<CfgBinStructuralIssue> issues)
    {
        if (layout.RecordCount == 0)
        {
            return (CfgBinHashVariant.Unknown, true);
        }

        var records = new ChecksumRecord[layout.RecordCount];
        var matchesStandard = new bool[records.Length];
        var matchesJam = new bool[records.Length];
        var validNames = new bool[records.Length];
        var standardCount = 0;
        var jamCount = 0;
        for (var index = 0; index < records.Length; index++)
        {
            var recordOffset = checked(layout.Offset + ChecksumHeaderLength + (index * 8));
            var storedHash = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(recordOffset, 4));
            var nameOffset = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(recordOffset + 4, 4));
            if (nameOffset >= layout.NameLength)
            {
                issues.Add(new CfgBinStructuralIssue(
                    IssuePrefix + "-CHECKSUM-001",
                    recordOffset + 4,
                    $"checksum name offset inside the {layout.NameLength}-byte name table",
                    $"name offset 0x{nameOffset:X8}",
                    "Point the checksum record at a NUL-terminated name in the checksum string table."));
                continue;
            }

            var nameStart = checked(layout.NameStart + (int)nameOffset);
            if (nameOffset > 0 &&
                bytes[nameStart - 1] != 0 &&
                !IsCharacterBoundary(bytes, layout.NameStart, nameStart, encoding))
            {
                issues.Add(new CfgBinStructuralIssue(
                    IssuePrefix + "-CHECKSUM-001",
                    recordOffset + 4,
                    "a checksum name offset at an encoded-character boundary",
                    $"name offset 0x{nameOffset:X8} splits an encoded character",
                    "Move the checksum name offset to the first byte of an encoded character."));
                continue;
            }

            var terminator = bytes.AsSpan(nameStart, layout.NameLength - (int)nameOffset).IndexOf((byte)0);
            if (terminator < 0)
            {
                issues.Add(new CfgBinStructuralIssue(
                    IssuePrefix + "-CHECKSUM-001",
                    recordOffset + 4,
                    "a NUL-terminated checksum name inside the checksum string table",
                    $"unterminated name at offset 0x{nameOffset:X8}",
                    "Restore the name terminator and string-size boundary."));
                continue;
            }

            if (!IsValidEncoding(encoding, bytes, nameStart, terminator))
            {
                issues.Add(new CfgBinStructuralIssue(
                    IssuePrefix + "-CHECKSUM-001",
                    recordOffset + 4,
                    "a checksum name encoded with the footer-declared string encoding",
                    $"invalid byte sequence at name offset 0x{nameOffset:X8}",
                    "Re-encode the checksum name with the footer-declared encoding."));
                continue;
            }

            validNames[index] = true;
            matchesStandard[index] = ComputeCrc32(bytes, nameStart, terminator, xorOut: uint.MaxValue) == storedHash;
            matchesJam[index] = ComputeCrc32(bytes, nameStart, terminator, xorOut: 0) == storedHash;
            if (matchesStandard[index])
            {
                standardCount++;
            }

            if (matchesJam[index])
            {
                jamCount++;
            }

            records[index] = new ChecksumRecord(recordOffset, storedHash);
        }

        var variant = standardCount >= jamCount
            ? CfgBinHashVariant.Crc32Standard
            : CfgBinHashVariant.Crc32Jam;
        var allValid = true;
        for (var index = 0; index < records.Length; index++)
        {
            if (!validNames[index])
            {
                allValid = false;
                continue;
            }

            var matches = variant == CfgBinHashVariant.Crc32Standard
                ? matchesStandard[index]
                : matchesJam[index];
            if (matches)
            {
                continue;
            }

            allValid = false;
            issues.Add(new CfgBinStructuralIssue(
                IssuePrefix + "-CHECKSUM-001",
                records[index].Offset,
                $"{variant} CRC32 of the associated encoded checksum name",
                $"stored checksum 0x{records[index].StoredHash:X8}",
                "Recompute the checksum record from its encoded key name."));
        }

        return (variant, allValid);
    }

    private static bool ValidateEntryChecksums(
        byte[] bytes,
        IReadOnlyList<RawEntry> entries,
        ChecksumLayout layout,
        List<CfgBinStructuralIssue> issues)
    {
        var checksumHashes = new HashSet<uint>();
        for (var index = 0; index < layout.RecordCount; index++)
        {
            var recordOffset = layout.Offset + ChecksumHeaderLength + (index * 8);
            checksumHashes.Add(BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(recordOffset, 4)));
        }

        var valid = true;
        foreach (var entry in entries)
        {
            if (checksumHashes.Contains(entry.NameHash))
            {
                continue;
            }

            valid = false;
            issues.Add(new CfgBinStructuralIssue(
                IssuePrefix + "-CHECKSUM-001",
                entry.RecordOffset,
                "an entry name hash present in the checksum/name dictionary",
                $"entry hash 0x{entry.NameHash:X8}",
                "Restore the matching checksum record and encoded key name."));
        }

        return valid;
    }

    private static CfgBinTextEncoding DecodeTextEncoding(short encodingId) => encodingId switch
    {
        0 => CfgBinTextEncoding.ShiftJis,
        1 or 256 or 257 => CfgBinTextEncoding.Utf8,
        _ => CfgBinTextEncoding.Unknown,
    };

    private static bool IsValidEncoding(
        CfgBinTextEncoding encoding,
        ReadOnlySpan<byte> bytes,
        int offset,
        int length)
    {
        try
        {
            var selected = encoding == CfgBinTextEncoding.Utf8 ? StrictUtf8 : StrictShiftJis;
            _ = selected.GetCharCount(bytes.Slice(offset, length));
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    private static bool IsCharacterBoundary(
        ReadOnlySpan<byte> bytes,
        int tableStart,
        int offset,
        CfgBinTextEncoding encoding)
    {
        var segmentStart = offset - 1;
        while (segmentStart >= tableStart && bytes[segmentStart] != 0)
        {
            segmentStart--;
        }

        segmentStart++;
        return IsValidEncoding(encoding, bytes, segmentStart, offset - segmentStart);
    }

    private static uint ComputeCrc32(byte[] bytes, int offset, int length, uint xorOut)
    {
        var crc = uint.MaxValue;
        for (var index = 0; index < length; index++)
        {
            crc ^= bytes[offset + index];
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) == 0
                    ? crc >> 1
                    : (crc >> 1) ^ 0xEDB88320u;
            }
        }

        return crc ^ xorOut;
    }

    private static long Align16(long value) => checked((value + (Alignment - 1)) & ~(Alignment - 1L));

    private static CfgBinDocument CreateDocument(
        byte[] originalBytes,
        ushort version,
        int headerLength,
        int entryOffset,
        int entryLength,
        int stringOffset,
        int stringLength,
        int footerOffset,
        CfgBinParseStatus parseStatus,
        IReadOnlyList<CfgBinEntry> entries,
        IReadOnlyList<CfgBinPaddingRegion> paddingRegions,
        IReadOnlyList<CfgBinUnknownRegion> unknownRegions,
        IReadOnlyList<CfgBinStructuralIssue> issues,
        CfgBinTextEncoding textEncoding,
        short? encodingId,
        CfgBinHashVariant hashVariant,
        CfgBinStringLayout? stringLayout,
        CfgBinChecksumMetadata? checksum,
        IReadOnlyList<CfgBinAlignmentBoundary>? alignmentBoundaries)
    {
        var document = new CfgBinDocument(
            originalBytes,
            CfgBinFormat.Level5,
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
            issues,
            textEncoding,
            encodingId,
            hashVariant,
            stringLayout,
            checksum,
            alignmentBoundaries);
        if (footerOffset >= 0 && FooterLength <= originalBytes.Length - footerOffset)
        {
            document.FooterLength = FooterLength;
        }

        return document;
    }

    private static Encoding CreateStrictShiftJis()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(
            932,
            EncoderFallback.ExceptionFallback,
            DecoderFallback.ExceptionFallback);
    }

    private sealed record RawEntry(
        int RecordOffset,
        int RecordLength,
        uint NameHash,
        int DescriptorOffset,
        byte[] DescriptorBytes,
        byte[] Types,
        long[] Values,
        int[] ValueOffsets,
        int DescriptorPaddingOffset,
        byte[] DescriptorPadding);

    private sealed record EntryCandidate(
        RawEntry[] Entries,
        int ValueLength,
        int RawEnd);

    private sealed record ChecksumRecord(
        int Offset,
        uint StoredHash);

    private sealed record ChecksumLayout(
        int Offset,
        int Length,
        int RecordCount,
        int RecordEnd,
        int NameStart,
        int NameLength,
        int NameEnd,
        int End);

}
