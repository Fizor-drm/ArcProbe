using System.Buffers.Binary;
using ArcProbe.Domain.Contracts;
using ArcProbe.Domain.Diagnostics;
using ArcProbe.Domain.Workspace;
using ArcProbe.Inspectors.CfgBin;
using ArcProbe.Tests.Synthetic.CfgBin;

namespace ArcProbe.Inspectors.Tests.CfgBin;

public sealed class CfgBinInspectorTests
{
    private const string VirtualPath = "fixture://cfg/valid.cfg.bin";

    [Fact]
    public async Task InspectAsyncReturnsNoDiagnosticsForValidT2b()
    {
        var stringOffset = 0u;
        var builder = CreateBaseBuilder(ref stringOffset);

        var diagnostics = await InspectAsync(builder.Build());

        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task InspectAsyncReturnsNoDiagnosticsForValidRealLevel5Cfg()
    {
        var builder = new Level5CfgBinBuilder();
        var stringOffset = builder.AddString("fixture-value");
        var bytes = builder
            .AddEntry(
                "fixture-entry",
                SyntheticLevel5CfgValue.String(stringOffset),
                SyntheticLevel5CfgValue.Integer(7))
            .Build();

        var diagnostics = await InspectAsync(bytes);

        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task InspectAsyncReportsOneAlignmentErrorForEveryUnpaddedLengthDelta()
    {
        for (var delta = 1; delta <= 15; delta++)
        {
            var stringOffset = 0u;
            var bytes = CreateBaseBuilder(ref stringOffset)
                .AppendStringTableBytes(new byte[delta])
                .WithoutPadding()
                .Build();

            var diagnostics = await InspectAsync(bytes);

            var diagnostic = Assert.Single(diagnostics);
            Assert.Equal("L5-T2B-ALIGN-001", diagnostic.Code);
            Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        }
    }

    [Fact]
    public async Task InspectAsyncReportsStringOffsetOutsideStringTable()
    {
        var stringOffset = 0u;
        var builder = CreateBaseBuilder(ref stringOffset);
        builder.AddEntry(
            descriptorBytes: [0x00],
            parameterCount: 1,
            stringOffsets: [16]);

        var diagnostics = await InspectAsync(builder.Build());

        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("L5-T2B-STRING-001", diagnostic.Code);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.StartsWith(VirtualPath + "#0x", diagnostic.Location);
    }

    [Fact]
    public async Task InspectAsyncReportsStringOffsetThatDoesNotFollowNulBoundary()
    {
        var builder = new SyntheticT2bBuilder()
            .AppendStringTableBytes("abcdefghijklmno\0"u8.ToArray());
        builder.AddEntry(
            descriptorBytes: [0x00],
            parameterCount: 1,
            stringOffsets: [1]);

        var diagnostics = await InspectAsync(builder.Build());

        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("L5-T2B-STRING-001", diagnostic.Code);
        Assert.Contains("NUL", diagnostic.Expected, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InspectAsyncReportsDescriptorCountMismatch()
    {
        var stringOffset = 0u;
        var builder = CreateBaseBuilder(ref stringOffset);
        builder.AddEntry(
            descriptorBytes: [0x00],
            parameterCount: 5);

        var diagnostics = await InspectAsync(builder.Build());

        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("L5-T2B-TYPE-001", diagnostic.Code);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
    }

    [Fact]
    public async Task InspectAsyncReportsReservedTypeDescriptor()
    {
        var builder = new SyntheticT2bBuilder();
        var stringOffset = builder.AddString(new string('a', 15));
        builder.AddEntry(
            descriptorBytes: [0x03],
            parameterCount: 1,
            stringOffsets: [stringOffset]);

        var diagnostics = await InspectAsync(builder.Build());

        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("L5-T2B-TYPE-002", diagnostic.Code);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
    }

    [Fact]
    public async Task InspectAsyncAcceptsShiftJisStringLeadBytes()
    {
        var builder = new SyntheticT2bBuilder();
        var stringOffset = builder.AddRawString([0x82, 0xA0]);
        builder.AppendStringTableBytes(new byte[13]);
        builder.AddEntry(
            descriptorBytes: [0x00],
            parameterCount: 1,
            stringOffsets: [stringOffset]);

        var diagnostics = await InspectAsync(builder.Build());

        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task InspectAsyncRejectsInvalidStringEncoding()
    {
        var builder = new SyntheticT2bBuilder();
        var stringOffset = builder.AddRawString([0xFF]);
        builder.AppendStringTableBytes(new byte[14]);
        builder.AddEntry(
            descriptorBytes: [0x00],
            parameterCount: 1,
            stringOffsets: [stringOffset]);

        var diagnostics = await InspectAsync(builder.Build());

        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("L5-T2B-STRING-001", diagnostic.Code);
        Assert.Contains("UTF-8 or Shift-JIS", diagnostic.Expected, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InspectAsyncReportsNonStandardPaddingAsWarning()
    {
        var stringOffset = 0u;
        var bytes = CreateBaseBuilder(ref stringOffset)
            .WithPadding(0x00)
            .Build();

        var diagnostics = await InspectAsync(bytes);

        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("L5-T2B-PADDING-001", diagnostic.Code);
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
    }

    [Fact]
    public async Task InspectAsyncReportsBattleCommandParentChildMismatch()
    {
        var stringOffset = 0u;
        var builder = CreateBaseBuilder(ref stringOffset);
        builder.AddEntry(
            parentId: 7,
            childIndexes: [11, 12],
            declaredChildCount: 3,
            descriptorBytes: [0x00],
            parameterCount: 1,
            stringOffsets: [stringOffset]);
        var rule = new BattleCommandRelationshipRule(
            1,
            8,
            [12, 11],
            2);

        var diagnostics = await InspectAsync(builder.Build(), rule);

        Assert.Collection(
            diagnostics,
            diagnostic => Assert.Equal("L5-T2B-RELATION-PARENT-001", diagnostic.Code),
            diagnostic => Assert.Equal("L5-T2B-RELATION-CHILDREN-001", diagnostic.Code),
            diagnostic => Assert.Equal("L5-T2B-RELATION-COUNT-001", diagnostic.Code));
    }

    [Fact]
    public async Task InspectAsyncAcceptsValidRdbn()
    {
        var stringOffset = 0u;
        var bytes = CreateBaseBuilder(ref stringOffset)
            .WithMagic("RDBN")
            .Build();

        var diagnostics = await InspectAsync(bytes);

        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task InspectAsyncReportsRdbnDescriptorCountMismatch()
    {
        var stringOffset = 0u;
        var builder = CreateBaseBuilder(ref stringOffset);
        builder.AddEntry(
            descriptorBytes: [0x00],
            parameterCount: 5);

        var diagnostics = await InspectAsync(builder.WithMagic("RDBN").Build());

        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("L5-RDBN-TYPE-001", diagnostic.Code);
    }

    [Fact]
    public void RdbnReaderParsesDeclaredFormat()
    {
        var stringOffset = 0u;
        var bytes = CreateBaseBuilder(ref stringOffset)
            .WithMagic("RDBN")
            .Build();

        var document = new RdbnReader().Parse(bytes);

        Assert.Equal(CfgBinFormat.Rdbn, document.Format);
        Assert.Empty(document.StructuralIssues);
        Assert.Equal(bytes, document.OriginalBytes.ToArray());
    }

    [Fact]
    public async Task InspectAsyncRejectsEntryRangeThatBreaksTheSyntheticContract()
    {
        var stringOffset = 0u;
        var bytes = CreateBaseBuilder(ref stringOffset).Build();
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16, 4), uint.MaxValue);

        var document = new T2bReader().Parse(bytes);

        Assert.True(document.ParseStatus.HasValidHeader);
        Assert.False(document.ParseStatus.HasValidEntryRegion);
        Assert.False(document.ParseStatus.HasValidLayout);
        Assert.False(document.ParseStatus.EntriesParsed);

        var diagnostics = await InspectAsync(bytes);

        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("L5-CFG-LEVEL5-UNSUPPORTED-T2B", diagnostic.Code);
    }

    [Fact]
    public async Task InspectAsyncKeepsSyntheticT2bForInvalidEntriesUnderACompleteHeaderContract()
    {
        var stringOffset = 0u;
        var bytes = CreateBaseBuilder(ref stringOffset).Build();
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8, 4), uint.MaxValue);

        var diagnostic = Assert.Single(await InspectAsync(bytes));

        Assert.Equal("L5-T2B-STRUCT-001", diagnostic.Code);
    }

    [Fact]
    public async Task InspectAsyncRejectsStringRangeThatBreaksTheSyntheticContract()
    {
        var stringOffset = 0u;
        var bytes = CreateBaseBuilder(ref stringOffset).Build();
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(24, 4), uint.MaxValue);

        var document = new T2bReader().Parse(bytes);

        Assert.True(document.ParseStatus.HasValidHeader);
        Assert.False(document.ParseStatus.HasValidStringTable);
        Assert.False(document.ParseStatus.HasValidLayout);
        Assert.False(document.ParseStatus.EntriesParsed);
        Assert.Empty(document.Entries);

        var diagnostics = await InspectAsync(bytes);

        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("L5-CFG-LEVEL5-UNSUPPORTED-T2B", diagnostic.Code);
        Assert.Equal(VirtualPath + "#0x00000000", diagnostic.Location);
    }

    [Fact]
    public async Task InspectAsyncRejectsOneByteInputAsUnsupported()
    {
        byte[] bytes = [0x54];

        var document = new T2bReader().Parse(bytes);

        Assert.False(document.ParseStatus.HasValidHeader);
        Assert.False(document.ParseStatus.HasValidEntryRegion);
        Assert.False(document.ParseStatus.HasValidStringTable);
        Assert.False(document.ParseStatus.HasValidLayout);

        var diagnostics = await InspectAsync(bytes);

        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("L5-CFG-LEVEL5-UNSUPPORTED-HEADER", diagnostic.Code);
        Assert.Equal(VirtualPath + "#0x00000000", diagnostic.Location);
    }

    [Fact]
    public async Task InspectAsyncReportsNonalignedExclusiveStringTableEndWithAlignedFooter()
    {
        var stringOffset = 0u;
        var bytes = CreateBaseBuilder(ref stringOffset)
            .AppendStringTableBytes([0x00])
            .Build();

        var document = new T2bReader().Parse(bytes);

        Assert.True(document.ParseStatus.HasValidStringTable);
        Assert.Equal(0, document.FooterOffset % 16);
        Assert.NotEqual(0, (document.StringTableOffset + document.StringTableLength) % 16);

        var diagnostics = await InspectAsync(bytes);

        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("L5-T2B-ALIGN-001", diagnostic.Code);
        Assert.Contains("string table end", diagnostic.Actual, StringComparison.Ordinal);
    }

    [Fact]
    public async Task T2bReaderPreservesOriginalBytesAndUnknownEntryBytesWithoutWriting()
    {
        var stringOffset = 0u;
        var bytes = CreateBaseBuilder(ref stringOffset, [0xAA, 0xBB, 0xCC]).Build();
        using var stream = new MemoryStream(bytes, writable: false);

        var document = await new T2bReader().ReadAsync(stream, CancellationToken.None);

        Assert.False(stream.CanWrite);
        Assert.Equal(bytes, document.OriginalBytes.ToArray());
        Assert.Equal(new byte[] { 0xAA, 0xBB, 0xCC }, document.Entries[0].UnknownBytes.ToArray());
        var unknown = Assert.Single(document.UnknownRegions);
        Assert.Equal(new byte[] { 0xAA, 0xBB, 0xCC }, unknown.Bytes.ToArray());
    }

    private static SyntheticT2bBuilder CreateBaseBuilder(
        ref uint stringOffset,
        byte[]? unknownBytes = null)
    {
        var builder = new SyntheticT2bBuilder();
        stringOffset = builder.AddString(new string('a', 15));
        builder.AddEntry(
            descriptorBytes: [0x01],
            parameterCount: 2,
            stringOffsets: [stringOffset],
            unknownBytes: unknownBytes);
        return builder;
    }

    private static async Task<IReadOnlyList<Diagnostic>> InspectAsync(
        byte[] bytes,
        BattleCommandRelationshipRule? rule = null)
    {
        var vfs = new FixtureVfs(bytes);
        var context = new InspectionContext(CreateWorkspace(), vfs, VirtualPath);
        var inspector = rule is null
            ? new CfgBinInspector()
            : new CfgBinInspector(rule);
        return await inspector.InspectAsync(context, CancellationToken.None);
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
