using System.Buffers.Binary;
using ArcProbe.Domain.Contracts;
using ArcProbe.Domain.Diagnostics;
using ArcProbe.Domain.Workspace;
using ArcProbe.Inspectors.CfgBin;
using ArcProbe.Tests.Synthetic.CfgBin;

namespace ArcProbe.Inspectors.Tests.CfgBin;

public sealed class Level5CfgBinaryCodecTests
{
    private const string VirtualPath = "fixture://cfg/level5.cfg.bin";

    [Fact]
    public void ParseExposesCommonMetadataAndPreservesOriginalBytes()
    {
        var builder = new Level5CfgBinBuilder();
        var stringOffset = builder.AddString("synthetic-value");
        builder.AddEntry(
            "fixture-entry",
            SyntheticLevel5CfgValue.String(stringOffset),
            SyntheticLevel5CfgValue.Integer(17));
        var bytes = builder.Build();

        var document = new Level5CfgBinaryCodec().Parse(bytes);

        Assert.Equal(CfgBinFormat.Level5, document.Format);
        Assert.Equal(CfgBinTextEncoding.ShiftJis, document.TextEncoding);
        Assert.Equal((short?)0, document.EncodingId);
        Assert.Equal(CfgBinHashVariant.Crc32Standard, document.HashVariant);
        Assert.NotNull(document.StringLayout);
        Assert.Equal(document.StringTableOffset, document.StringLayout!.ValueTableOffset);
        Assert.Equal(document.StringTableLength, document.StringLayout.ValueTableLength);
        Assert.Equal(1u, document.StringLayout.DeclaredValueCount);
        Assert.True(document.StringLayout.AllowsSharedSuffixes);
        Assert.NotNull(document.Checksum);
        Assert.Equal(1, document.Checksum!.RecordCount);
        Assert.True(document.ParseStatus.CanLintEntries);
        Assert.Empty(document.StructuralIssues);
        Assert.Equal(bytes, document.OriginalBytes.ToArray());
        Assert.Contains(document.UnknownRegions, region => region.Kind == "footer-reserved");

        var entry = Assert.Single(document.Entries);
        Assert.Equal(2, entry.ParameterCount);
        Assert.Equal(new byte[] { 0x04 }, entry.DescriptorBytes.ToArray());
        Assert.Equal(new byte[] { 0xFF, 0xFF }, entry.UnknownBytes.ToArray());
        Assert.Contains(document.UnknownRegions, region =>
            region.Kind == "entry-descriptor-alignment" &&
            region.Bytes.Span.SequenceEqual(entry.UnknownBytes.Span));
        var reference = Assert.Single(entry.StringReferences);
        Assert.Equal(stringOffset, reference.Value);
        Assert.Equal(entry.RecordOffset + 8, reference.Offset);
    }

    [Theory]
    [InlineData((short)1)]
    [InlineData((short)256)]
    [InlineData((short)257)]
    public async Task ParseAcceptsUtf8FooterEncodingIds(short encodingId)
    {
        var builder = new Level5CfgBinBuilder().WithEncoding(SyntheticLevel5CfgEncoding.Utf8);
        var stringOffset = builder.AddString("fixture-é");
        builder.AddEntry("fixture-é", SyntheticLevel5CfgValue.String(stringOffset));
        var bytes = builder.Build();
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(bytes.Length - 10, 2), encodingId);

        var document = new Level5CfgBinaryCodec().Parse(bytes);

        Assert.Equal(CfgBinTextEncoding.Utf8, document.TextEncoding);
        Assert.Equal(encodingId, document.EncodingId);
        Assert.True(document.ParseStatus.CanLintEntries);
        Assert.Empty(await InspectAsync(bytes));
    }

    [Fact]
    public async Task SharedStringOffsetsAreValid()
    {
        var builder = new Level5CfgBinBuilder();
        var stringOffset = builder.AddString("shared-value");
        builder.AddEntry("fixture-first", SyntheticLevel5CfgValue.String(stringOffset));
        builder.AddEntry("fixture-second", SyntheticLevel5CfgValue.String(stringOffset));

        var document = new Level5CfgBinaryCodec().Parse(builder.Build());

        Assert.Equal(1u, document.StringLayout!.DeclaredValueCount);
        Assert.All(document.Entries, entry => Assert.Equal(stringOffset, Assert.Single(entry.StringReferences).Value));
        Assert.Empty(await InspectAsync(builder.Build()));
    }

    [Fact]
    public async Task SharedStringSuffixOffsetsAtCharacterBoundariesAreValid()
    {
        var builder = new Level5CfgBinBuilder();
        var stringOffset = builder.AddString("prefix-suffix");
        builder.AddEntry("fixture-first", SyntheticLevel5CfgValue.String(stringOffset));
        builder.AddEntry("fixture-second", SyntheticLevel5CfgValue.String(stringOffset + 7));

        var document = new Level5CfgBinaryCodec().Parse(builder.Build());

        Assert.True(document.ParseStatus.CanLintEntries);
        Assert.Empty(await InspectAsync(builder.Build()));
    }

    [Fact]
    public async Task SharedStringSuffixCannotSplitAnEncodedCharacter()
    {
        var builder = new Level5CfgBinBuilder();
        var stringOffset = builder.AddString("xx");
        builder.AddEntry("fixture-first", SyntheticLevel5CfgValue.String(stringOffset));
        builder.AddEntry("fixture-second", SyntheticLevel5CfgValue.String(stringOffset + 1));
        var bytes = builder.Build();
        var valueStringOffset = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4, 4));
        bytes[valueStringOffset] = 0x82;
        bytes[valueStringOffset + 1] = 0xA0;

        var diagnostic = Assert.Single(await InspectAsync(bytes));

        Assert.Equal("L5-CFG-LEVEL5-STRING-001", diagnostic.Code);
        Assert.Contains("splits an encoded character", diagnostic.Actual, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StringValidationUsesTheFooterEncoding()
    {
        var cp932Bytes = CreateTwoByteStringBytes(SyntheticLevel5CfgEncoding.ShiftJis);
        var utf8Bytes = CreateTwoByteStringBytes(SyntheticLevel5CfgEncoding.Utf8);

        Assert.Empty(await InspectAsync(cp932Bytes));
        var diagnostic = Assert.Single(await InspectAsync(utf8Bytes));
        Assert.Equal("L5-CFG-LEVEL5-STRING-001", diagnostic.Code);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
    }

    [Fact]
    public async Task ZeroLengthValueStringDataIsValidWhenNoStringIsReferenced()
    {
        var bytes = new Level5CfgBinBuilder()
            .AddEntry("fixture-first", SyntheticLevel5CfgValue.Integer(7))
            .AddEntry("fixture-second", SyntheticLevel5CfgValue.Integer(8))
            .Build();

        var document = new Level5CfgBinaryCodec().Parse(bytes);

        Assert.Equal(0, document.StringTableLength);
        Assert.Equal(0u, document.StringLayout!.DeclaredValueCount);
        Assert.True(document.ParseStatus.CanLintEntries);
        Assert.Empty(await InspectAsync(bytes));
    }

    [Fact]
    public async Task ParseDetectsJamCrc32Variant()
    {
        var builder = new Level5CfgBinBuilder().WithHashVariant(SyntheticLevel5CfgHashVariant.Jam);
        builder.AddEntry("fixture-first", SyntheticLevel5CfgValue.Integer(7));
        builder.AddEntry("fixture-second", SyntheticLevel5CfgValue.Integer(8));

        var document = new Level5CfgBinaryCodec().Parse(builder.Build());

        Assert.Equal(CfgBinHashVariant.Crc32Jam, document.HashVariant);
        Assert.True(document.ParseStatus.CanLintEntries);
        Assert.Empty(await InspectAsync(builder.Build()));
    }

    [Fact]
    public void UnreferencedUnterminatedValueStringIsAStringStructureIssue()
    {
        var builder = new Level5CfgBinBuilder();
        builder.AddString("orphan");
        builder.AddEntry("fixture-first", SyntheticLevel5CfgValue.Integer(1));
        builder.AddEntry("fixture-second", SyntheticLevel5CfgValue.Integer(2));
        var bytes = builder.Build();
        var stringOffset = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4, 4));
        bytes[stringOffset + 6] = (byte)'x';

        var document = new Level5CfgBinaryCodec().Parse(bytes);

        var issue = Assert.Single(document.StructuralIssues);
        Assert.Equal("L5-CFG-LEVEL5-STRING-002", issue.Code);
        Assert.False(document.ParseStatus.HasValidStringTable);
    }

    [Fact]
    public void DeclaredValueStringCountMustMatchTheCompleteBlob()
    {
        var builder = new Level5CfgBinBuilder();
        builder.AddString("orphan");
        builder.AddEntry("fixture-first", SyntheticLevel5CfgValue.Integer(1));
        builder.AddEntry("fixture-second", SyntheticLevel5CfgValue.Integer(2));
        var bytes = builder.Build();
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(12, 4), 2);

        var document = new Level5CfgBinaryCodec().Parse(bytes);

        var issue = Assert.Single(document.StructuralIssues);
        Assert.Equal("L5-CFG-LEVEL5-STRING-002", issue.Code);
        Assert.Contains("declared string count", issue.Expected, StringComparison.Ordinal);
    }

    [Fact]
    public void UnreferencedUnterminatedChecksumNameIsAStringStructureIssue()
    {
        var bytes = CreateTwoIntegerEntryBytes();
        var checksumOffset = GetChecksumOffset(bytes);
        var nameTableOffset = checksumOffset + checked((int)BinaryPrimitives.ReadUInt32LittleEndian(
            bytes.AsSpan(checksumOffset + 8, 4)));
        var nameSize = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(
            bytes.AsSpan(checksumOffset + 12, 4)));
        bytes[nameTableOffset + nameSize - 1] = (byte)'x';

        var document = new Level5CfgBinaryCodec().Parse(bytes);

        var issue = Assert.Single(document.StructuralIssues);
        Assert.Equal("L5-CFG-LEVEL5-STRING-002", issue.Code);
        Assert.False(document.ParseStatus.HasValidStringTable);
    }

    [Fact]
    public void ChecksumNameCountMustMatchTheCompleteBlob()
    {
        var bytes = CreateTwoIntegerEntryBytes();
        var checksumOffset = GetChecksumOffset(bytes);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(checksumOffset + 4, 4), 1);

        var document = new Level5CfgBinaryCodec().Parse(bytes);

        var issue = Assert.Single(document.StructuralIssues);
        Assert.Equal("L5-CFG-LEVEL5-STRING-002", issue.Code);
        Assert.False(document.ParseStatus.HasValidStringTable);
    }

    [Fact]
    public async Task UniqueEightByteEntryLayoutIsParsed()
    {
        var builder = new Level5CfgBinBuilder().WithValueLength(sizeof(long));
        builder.AddEntry("fixture-first", SyntheticLevel5CfgValue.Integer(0x00000001_00000001L));
        builder.AddEntry("fixture-second", SyntheticLevel5CfgValue.Integer(0x00000002_00000002L));
        var bytes = builder.Build();

        var document = new Level5CfgBinaryCodec().Parse(bytes);

        Assert.True(document.ParseStatus.CanLintEntries);
        Assert.Empty(document.StructuralIssues);
        Assert.All(document.Entries, entry => Assert.Equal(16, entry.RecordLength));
        Assert.Empty(await InspectAsync(bytes));
    }

    [Theory]
    [InlineData(sizeof(int))]
    [InlineData(sizeof(long))]
    public void AmbiguousSingleIntegerEntryLayoutIsTyped(int valueLength)
    {
        var bytes = new Level5CfgBinBuilder()
            .WithValueLength(valueLength)
            .AddEntry("fixture-entry", SyntheticLevel5CfgValue.Integer(7))
            .Build();

        var document = new Level5CfgBinaryCodec().Parse(bytes);

        var issue = Assert.Single(document.StructuralIssues);
        Assert.Equal("L5-CFG-LEVEL5-ENTRY-LAYOUT-AMBIGUOUS", issue.Code);
        Assert.False(document.ParseStatus.EntriesParsed);
    }

    [Fact]
    public async Task ParseReportsChecksumMismatch()
    {
        var bytes = CreateSingleEntryBytes();
        var checksumOffset = GetChecksumOffset(bytes);
        bytes[checksumOffset + 16] ^= 0xFF;

        var document = new Level5CfgBinaryCodec().Parse(bytes);

        var issue = Assert.Single(document.StructuralIssues);
        Assert.Equal("L5-CFG-LEVEL5-CHECKSUM-001", issue.Code);
        Assert.False(document.ParseStatus.CanLintLayout);
        var diagnostic = Assert.Single(await InspectAsync(bytes));
        Assert.Equal(issue.Code, diagnostic.Code);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
    }

    [Fact]
    public async Task ChecksumNameOffsetCannotSplitAnEncodedCharacter()
    {
        var builder = new Level5CfgBinBuilder();
        builder.AddEntry("aa", SyntheticLevel5CfgValue.Integer(1));
        builder.AddEntry("a", SyntheticLevel5CfgValue.Integer(2));
        var bytes = builder.Build();
        var checksumOffset = GetChecksumOffset(bytes);
        var nameTableOffset = checksumOffset + checked((int)BinaryPrimitives.ReadUInt32LittleEndian(
            bytes.AsSpan(checksumOffset + 8, 4)));
        bytes[nameTableOffset] = 0x82;
        bytes[nameTableOffset + 1] = 0xA0;
        BinaryPrimitives.WriteUInt32LittleEndian(
            bytes.AsSpan(checksumOffset + 16, 4),
            ComputeCrc32(0x82, 0xA0));
        BinaryPrimitives.WriteUInt32LittleEndian(
            bytes.AsSpan(checksumOffset + 24, 4),
            ComputeCrc32(0xA0));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(checksumOffset + 28, 4), 1);

        var document = new Level5CfgBinaryCodec().Parse(bytes);

        var issue = Assert.Single(document.StructuralIssues);
        Assert.Equal("L5-CFG-LEVEL5-CHECKSUM-001", issue.Code);
        Assert.Contains("splits an encoded character", issue.Actual, StringComparison.Ordinal);
        Assert.Equal(issue.Code, Assert.Single(await InspectAsync(bytes)).Code);
    }

    [Fact]
    public async Task ParseReportsChecksumRegionOverlap()
    {
        var bytes = new Level5CfgBinBuilder()
            .WithChecksumSizeDelta(16)
            .AddEntry("fixture-entry", SyntheticLevel5CfgValue.Integer(7))
            .Build();

        var document = new Level5CfgBinaryCodec().Parse(bytes);

        var issue = Assert.Single(document.StructuralIssues);
        Assert.Equal("L5-CFG-LEVEL5-CHECKSUM-002", issue.Code);
        var diagnostic = Assert.Single(await InspectAsync(bytes));
        Assert.Equal("L5-CFG-LEVEL5-UNSUPPORTED-HEADER", diagnostic.Code);
    }

    [Fact]
    public async Task ParseReportsFooterMismatch()
    {
        var bytes = CreateSingleEntryBytes();
        bytes[^16] ^= 0xFF;

        var document = new Level5CfgBinaryCodec().Parse(bytes);

        var issue = Assert.Single(document.StructuralIssues);
        Assert.Equal("L5-CFG-LEVEL5-FOOTER-001", issue.Code);
        var diagnostic = Assert.Single(await InspectAsync(bytes));
        Assert.Equal("L5-CFG-LEVEL5-UNSUPPORTED-HEADER", diagnostic.Code);
    }

    [Fact]
    public async Task NonStandardPaddingIsOnlyAWarning()
    {
        var bytes = new Level5CfgBinBuilder()
            .WithPadding(0)
            .AddEntry("fixture-first", SyntheticLevel5CfgValue.Integer(7))
            .AddEntry("fixture-second", SyntheticLevel5CfgValue.Integer(8))
            .Build();

        var document = new Level5CfgBinaryCodec().Parse(bytes);
        var diagnostics = await InspectAsync(bytes);

        Assert.True(document.ParseStatus.CanLintEntries);
        Assert.NotEmpty(document.PaddingRegions);
        Assert.NotEmpty(diagnostics);
        Assert.All(diagnostics, diagnostic =>
        {
            Assert.Equal("L5-CFG-LEVEL5-PADDING-001", diagnostic.Code);
            Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        });
    }

    [Fact]
    public async Task BoundaryMisalignmentIsAnError()
    {
        var builder = new Level5CfgBinBuilder().WithStringStartMisalignment(4);
        var stringOffset = builder.AddString("synthetic-value");
        builder.AddEntry("fixture-entry", SyntheticLevel5CfgValue.String(stringOffset));
        var bytes = builder.Build();

        var document = new Level5CfgBinaryCodec().Parse(bytes);
        var diagnostics = await InspectAsync(bytes);

        Assert.True(document.ParseStatus.CanLintEntries);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("L5-T2B-ALIGN-001", diagnostic.Code);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
    }

    [Fact]
    public async Task RealEntryRunsTheCommonTypeDescriptorValidator()
    {
        var bytes = CreateTwoEntryStringBytes();
        bytes[21] = 0x03;

        var diagnostics = await InspectAsync(bytes);

        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("L5-CFG-LEVEL5-TYPE-002", diagnostic.Code);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
    }

    [Theory]
    [InlineData("RDBN")]
    [InlineData("RDBNP")]
    public async Task RealRdbnDoesNotEnterTheSyntheticReader(string magic)
    {
        var bytes = new byte[96];
        System.Text.Encoding.ASCII.GetBytes(magic).CopyTo(bytes, 0);

        var document = new Level5CfgBinaryCodec().ParseUnsupportedRdbn(bytes);
        var diagnostics = await InspectAsync(bytes);

        Assert.Equal("L5-CFG-LEVEL5-UNSUPPORTED-RDBN", Assert.Single(document.StructuralIssues).Code);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("L5-CFG-LEVEL5-UNSUPPORTED-RDBN", diagnostic.Code);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
    }

    [Fact]
    public async Task RdbnWithAnIncompleteSyntheticContractIsTypedUnsupported()
    {
        var bytes = new SyntheticT2bBuilder()
            .WithMagic("RDBN")
            .AddEntry(descriptorBytes: [0x01], parameterCount: 2, stringOffsets: [0])
            .AppendStringTableBytes("synthetic-value\0"u8.ToArray())
            .Build();
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(4, 2), 2);

        var diagnostic = Assert.Single(await InspectAsync(bytes));

        Assert.Equal("L5-CFG-LEVEL5-UNSUPPORTED-RDBN", diagnostic.Code);
    }

    [Fact]
    public async Task FooterSignatureAloneDoesNotSelectTheRealCodec()
    {
        var bytes = new byte[64];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(bytes.Length - 16, 4), 0x62327401);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(bytes.Length - 10, 2), 0);

        var diagnostic = Assert.Single(await InspectAsync(bytes));

        Assert.Equal("L5-CFG-LEVEL5-UNSUPPORTED-HEADER", diagnostic.Code);
    }

    [Fact]
    public async Task IncompleteSyntheticT2bContractIsNotSelected()
    {
        var bytes = new SyntheticT2bBuilder()
            .AddEntry(descriptorBytes: [0x01], parameterCount: 2, stringOffsets: [0])
            .AppendStringTableBytes("synthetic-value\0"u8.ToArray())
            .Build();
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(4, 2), 2);

        var diagnostic = Assert.Single(await InspectAsync(bytes));

        Assert.Equal("L5-CFG-LEVEL5-UNSUPPORTED-T2B", diagnostic.Code);
    }

    [Fact]
    public async Task SyntheticPrefixCollisionDoesNotSelectEitherCodec()
    {
        var bytes = CreateSingleEntryBytes();
        "T2B\0"u8.CopyTo(bytes);

        var diagnostic = Assert.Single(await InspectAsync(bytes));

        Assert.Equal("L5-CFG-LEVEL5-UNSUPPORTED-T2B", diagnostic.Code);
    }

    private static byte[] CreateSingleEntryBytes()
    {
        var builder = new Level5CfgBinBuilder();
        var stringOffset = builder.AddString("synthetic-value");
        builder.AddEntry("fixture-entry", SyntheticLevel5CfgValue.String(stringOffset));
        return builder.Build();
    }

    private static byte[] CreateTwoIntegerEntryBytes()
    {
        return new Level5CfgBinBuilder()
            .AddEntry("fixture-first", SyntheticLevel5CfgValue.Integer(1))
            .AddEntry("fixture-second", SyntheticLevel5CfgValue.Integer(2))
            .Build();
    }

    private static byte[] CreateTwoEntryStringBytes()
    {
        var builder = new Level5CfgBinBuilder();
        var stringOffset = builder.AddString("synthetic-value");
        builder.AddEntry("fixture-first", SyntheticLevel5CfgValue.String(stringOffset));
        builder.AddEntry("fixture-second", SyntheticLevel5CfgValue.String(stringOffset));
        return builder.Build();
    }

    private static byte[] CreateTwoByteStringBytes(SyntheticLevel5CfgEncoding encoding)
    {
        var builder = new Level5CfgBinBuilder().WithEncoding(encoding);
        var stringOffset = builder.AddString("xx");
        builder.AddEntry("fixture-entry", SyntheticLevel5CfgValue.String(stringOffset));
        var bytes = builder.Build();
        var valueStringOffset = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4, 4));
        bytes[valueStringOffset] = 0x82;
        bytes[valueStringOffset + 1] = 0xA0;
        return bytes;
    }

    private static int GetChecksumOffset(byte[] bytes)
    {
        var stringOffset = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4, 4));
        var stringLength = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(8, 4));
        return checked((int)((stringOffset + stringLength + 15u) & ~15u));
    }

    private static uint ComputeCrc32(params byte[] bytes)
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

        return ~crc;
    }

    private static async Task<IReadOnlyList<Diagnostic>> InspectAsync(byte[] bytes)
    {
        var context = new InspectionContext(CreateWorkspace(), new FixtureVfs(bytes), VirtualPath);
        return await new CfgBinInspector().InspectAsync(context, CancellationToken.None);
    }

    private static WorkspaceContext CreateWorkspace()
    {
        var profile = new WorkspaceProfile(
            "synthetic",
            ["test-title"],
            new WorkspacePaths(
                "vanilla.fa",
                "code.bin",
                "exheader.bin",
                null,
                null,
                "cache",
                "schemas"),
            new ExternalToolPaths(null, null, null, null),
            new GdbStubSettings("127.0.0.1", 4000, 5));
        return new WorkspaceContext(profile, new Dictionary<string, string>());
    }

    private sealed class FixtureVfs(byte[] bytes) : IReadOnlyVfs
    {
        public Task<Stream> OpenReadAsync(
            string virtualPath,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal(VirtualPath, virtualPath);
            Stream stream = new MemoryStream(bytes.ToArray(), writable: false);
            return Task.FromResult(stream);
        }
    }
}
