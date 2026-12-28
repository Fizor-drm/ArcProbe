namespace ArcProbe.Inspectors.CfgBin;

public enum CfgBinFormat
{
    Unknown,
    T2b,
    Rdbn,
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
        IReadOnlyList<byte> unknownBytes)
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
        DescriptorOffset = checked(recordOffset + 16);
        ChildIndexesOffset = checked(DescriptorOffset + DescriptorBytes.Length);
        StringReferenceOffset = checked(ChildIndexesOffset + (ChildIndexes.Count * sizeof(int)));
        UnknownBytesOffset = checked(StringReferenceOffset + (StringOffsets.Count * sizeof(uint)));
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
        IReadOnlyList<CfgBinStructuralIssue> structuralIssues)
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
    }

    public ReadOnlyMemory<byte> OriginalBytes { get; }

    public CfgBinFormat Format { get; }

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
        _ => "L5-CFGBIN",
    };
}
