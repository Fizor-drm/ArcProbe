namespace ArcProbe.Inspectors.CfgBin;

public enum CfgBinFormat
{
    Unknown,
    T2b,
    Rdbn,
    Level5,
}

public enum CfgBinTextEncoding
{
    Unknown,
    ShiftJis,
    Utf8,
}

public enum CfgBinHashVariant
{
    Unknown,
    Crc32Standard,
    Crc32Jam,
}

public sealed record CfgBinStructuralIssue(
    string Code,
    int Offset,
    string Expected,
    string Actual,
    string RemediationHint);

public sealed record CfgBinUnknownRegion(
    string Kind,
    int Offset,
    ReadOnlyMemory<byte> Bytes);

public sealed record CfgBinPaddingRegion(
    string Kind,
    int Offset,
    ReadOnlyMemory<byte> Bytes);

public sealed record CfgBinStringReference(
    int Offset,
    long Value);

public sealed record CfgBinStringLayout(
    int ValueTableOffset,
    int ValueTableLength,
    uint DeclaredValueCount,
    int NameTableOffset,
    int NameTableLength,
    bool AllowsSharedSuffixes);

public sealed record CfgBinChecksumMetadata(
    int SectionOffset,
    int SectionLength,
    int RecordCount,
    int NameTableOffset,
    int NameTableLength);

public sealed record CfgBinAlignmentBoundary(
    string Name,
    int Offset);

public sealed record CfgBinParseStatus(
    bool HasValidHeader,
    bool HasValidEntryRegion,
    bool HasValidStringTable,
    bool HasValidFooterRange,
    bool HasValidLayout,
    bool EntriesParsed)
{
    public static CfgBinParseStatus Invalid { get; } = new(
        HasValidHeader: false,
        HasValidEntryRegion: false,
        HasValidStringTable: false,
        HasValidFooterRange: false,
        HasValidLayout: false,
        EntriesParsed: false);

    public bool CanLintLayout =>
        HasValidHeader &&
        HasValidEntryRegion &&
        HasValidStringTable &&
        HasValidFooterRange &&
        HasValidLayout;

    public bool CanLintEntries => CanLintLayout && EntriesParsed;
}

public sealed record CfgBinEntry
{
    public CfgBinEntry(
        int index,
        int recordOffset,
        int recordLength,
        int parentId,
        ushort declaredChildCount,
        ushort actualChildCount,
        ushort parameterCount,
        IReadOnlyList<byte> descriptorBytes,
        IReadOnlyList<int> childIndexes,
        IReadOnlyList<uint> stringOffsets,
        IReadOnlyList<byte> unknownBytes,
        IReadOnlyList<CfgBinStringReference>? stringReferences = null,
        int? descriptorOffset = null,
        int? childIndexesOffset = null,
        int? stringReferenceOffset = null,
        int? unknownBytesOffset = null)
    {
        ArgumentNullException.ThrowIfNull(descriptorBytes);
        ArgumentNullException.ThrowIfNull(childIndexes);
        ArgumentNullException.ThrowIfNull(stringOffsets);
        ArgumentNullException.ThrowIfNull(unknownBytes);

        Index = index;
        RecordOffset = recordOffset;
        RecordLength = recordLength;
        ParentId = parentId;
        DeclaredChildCount = declaredChildCount;
        ActualChildCount = actualChildCount;
        ParameterCount = parameterCount;
        DescriptorBytes = descriptorBytes.ToArray();
        ChildIndexes = Array.AsReadOnly(childIndexes.ToArray());
        StringOffsets = Array.AsReadOnly(stringOffsets.ToArray());
        UnknownBytes = unknownBytes.ToArray();
        DescriptorOffset = descriptorOffset ?? checked(recordOffset + 16);
        ChildIndexesOffset = childIndexesOffset ?? checked(DescriptorOffset + DescriptorBytes.Length);
        StringReferenceOffset = stringReferenceOffset ??
            checked(ChildIndexesOffset + (ChildIndexes.Count * sizeof(int)));
        UnknownBytesOffset = unknownBytesOffset ??
            checked(StringReferenceOffset + (StringOffsets.Count * sizeof(uint)));
        StringReferences = Array.AsReadOnly(
            stringReferences?.ToArray() ??
            StringOffsets
                .Select((value, index) => new CfgBinStringReference(
                    checked(StringReferenceOffset + (index * sizeof(uint))),
                    value))
                .ToArray());
    }

    public int Index { get; }

    public int RecordOffset { get; }

    public int RecordLength { get; }

    public int ParentId { get; }

    public ushort DeclaredChildCount { get; }

    public ushort ActualChildCount { get; }

    public ushort ParameterCount { get; }

    public ReadOnlyMemory<byte> DescriptorBytes { get; }

    public IReadOnlyList<int> ChildIndexes { get; }

    public IReadOnlyList<uint> StringOffsets { get; }

    public IReadOnlyList<CfgBinStringReference> StringReferences { get; }

    public ReadOnlyMemory<byte> UnknownBytes { get; }

    public int DescriptorOffset { get; }

    public int ChildIndexesOffset { get; }

    public int StringReferenceOffset { get; }

    public int UnknownBytesOffset { get; }
}

public sealed class CfgBinDocument
{
    internal CfgBinDocument(
        byte[] originalBytes,
        CfgBinFormat format,
        ushort version,
        int headerLength,
        int entryRegionOffset,
        int entryRegionLength,
        int stringTableOffset,
        int stringTableLength,
        int footerOffset,
        CfgBinParseStatus parseStatus,
        IReadOnlyList<CfgBinEntry> entries,
        IReadOnlyList<CfgBinPaddingRegion> paddingRegions,
        IReadOnlyList<CfgBinUnknownRegion> unknownRegions,
        IReadOnlyList<CfgBinStructuralIssue> structuralIssues,
        CfgBinTextEncoding textEncoding = CfgBinTextEncoding.Unknown,
        short? encodingId = null,
        CfgBinHashVariant hashVariant = CfgBinHashVariant.Unknown,
        CfgBinStringLayout? stringLayout = null,
        CfgBinChecksumMetadata? checksum = null,
        IReadOnlyList<CfgBinAlignmentBoundary>? alignmentBoundaries = null)
    {
        ArgumentNullException.ThrowIfNull(originalBytes);
        ArgumentNullException.ThrowIfNull(parseStatus);
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(paddingRegions);
        ArgumentNullException.ThrowIfNull(unknownRegions);
        ArgumentNullException.ThrowIfNull(structuralIssues);

        OriginalBytes = originalBytes.AsMemory();
        Format = format;
        Version = version;
        HeaderLength = headerLength;
        EntryRegionOffset = entryRegionOffset;
        EntryRegionLength = entryRegionLength;
        StringTableOffset = stringTableOffset;
        StringTableLength = stringTableLength;
        FooterOffset = footerOffset;
        FooterLength = 0;
        ParseStatus = parseStatus;
        Entries = Array.AsReadOnly(entries.ToArray());
        PaddingRegions = Array.AsReadOnly(paddingRegions.ToArray());
        UnknownRegions = Array.AsReadOnly(unknownRegions.ToArray());
        StructuralIssues = Array.AsReadOnly(structuralIssues.ToArray());
        TextEncoding = textEncoding;
        EncodingId = encodingId;
        HashVariant = hashVariant;
        StringLayout = stringLayout ?? new CfgBinStringLayout(
            stringTableOffset,
            stringTableLength,
            0,
            0,
            0,
            AllowsSharedSuffixes: false);
        Checksum = checksum;
        AlignmentBoundaries = Array.AsReadOnly(
            alignmentBoundaries?.ToArray() ??
            [
                new CfgBinAlignmentBoundary("entry region start", entryRegionOffset),
                new CfgBinAlignmentBoundary(
                    "entry region end",
                    checked(entryRegionOffset + entryRegionLength)),
                new CfgBinAlignmentBoundary("string table start", stringTableOffset),
                new CfgBinAlignmentBoundary(
                    "string table end",
                    checked(stringTableOffset + stringTableLength)),
                new CfgBinAlignmentBoundary("footer start", footerOffset),
                new CfgBinAlignmentBoundary("file length", originalBytes.Length),
            ]);
    }

    public ReadOnlyMemory<byte> OriginalBytes { get; }

    public CfgBinFormat Format { get; }

    public CfgBinTextEncoding TextEncoding { get; }

    public short? EncodingId { get; }

    public CfgBinHashVariant HashVariant { get; }

    public CfgBinStringLayout StringLayout { get; }

    public CfgBinChecksumMetadata? Checksum { get; }

    public IReadOnlyList<CfgBinAlignmentBoundary> AlignmentBoundaries { get; }

    public ushort Version { get; }

    public int HeaderLength { get; }

    public int EntryRegionOffset { get; }

    public int EntryRegionLength { get; }

    public int StringTableOffset { get; }

    public int StringTableLength { get; }

    public int FooterOffset { get; }

    public int FooterLength { get; internal set; }

    public CfgBinParseStatus ParseStatus { get; }

    public IReadOnlyList<CfgBinEntry> Entries { get; }

    public IReadOnlyList<CfgBinPaddingRegion> PaddingRegions { get; }

    public IReadOnlyList<CfgBinUnknownRegion> UnknownRegions { get; }

    public IReadOnlyList<CfgBinStructuralIssue> StructuralIssues { get; }

    public ReadOnlyMemory<byte> StringTableBytes => SliceOrEmpty(StringTableOffset, StringTableLength);

    internal ReadOnlyMemory<byte> SliceOrEmpty(int offset, int length)
    {
        if (offset < 0 || length < 0 || offset > OriginalBytes.Length || length > OriginalBytes.Length - offset)
        {
            return ReadOnlyMemory<byte>.Empty;
        }

        return OriginalBytes.Slice(offset, length);
    }
}

internal static class CfgBinDiagnosticFormatting
{
    public static string Location(string virtualPath, int offset)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);
        return FormattableString.Invariant($"{virtualPath}#0x{offset:X8}");
    }

    public static string Prefix(CfgBinFormat format) => format switch
    {
        CfgBinFormat.T2b => "L5-T2B",
        CfgBinFormat.Rdbn => "L5-RDBN",
        CfgBinFormat.Level5 => "L5-CFG-LEVEL5",
        _ => "L5-CFGBIN",
    };
}
