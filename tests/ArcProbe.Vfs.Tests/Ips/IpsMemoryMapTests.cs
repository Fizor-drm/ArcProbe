using ArcProbe.Domain.Addresses;
using ArcProbe.Domain.Diagnostics;
using ArcProbe.Tests.Synthetic.Ips;
using ArcProbe.Vfs.Ips;

namespace ArcProbe.Vfs.Tests.Ips;

public sealed class IpsMemoryMapTests
{
    private static readonly Address3DS SectionAddress = Address3DS.FromUInt32(0x00100000);

    [Fact]
    public void MapAppliesReplacementAtFileOffsetAndConvertsAddresses()
    {
        var originalBytes = Enumerable.Range(0, 16).Select(value => (byte)value).ToArray();
        var segment = new MemorySegment(0, SectionAddress, originalBytes);
        var records = IpsParser.Parse(
            new SyntheticIpsBuilder()
                .AddReplacement(0x04, [0xAA, 0xBB])
                .Build());

        var map = new IpsMemoryMap([segment], records);

        Assert.Empty(map.Diagnostics);
        Assert.Equal(0xAA, map.ReadByte(SectionAddress.AddSignedOffset(4)));
        Assert.Equal(
            new byte[] { 0xAA, 0xBB },
            map.ReadBytes(SectionAddress.AddSignedOffset(4), 2));
        Assert.Equal(
            SectionAddress.AddSignedOffset(4),
            map.FileOffsetToVirtualAddress(0x04));
        Assert.Equal(0x04u, map.VirtualAddressToFileOffset(SectionAddress.AddSignedOffset(4)));

        var patch = Assert.Single(map.PatchRecords);
        Assert.Single(map.AppliedPatchRecords);
        Assert.Equal(0x04u, patch.FileOffset);
        Assert.Equal(new byte[] { 0xAA, 0xBB }, patch.Payload.ToArray());
        Assert.True(patch.IsFromPatchFile);
        Assert.Equal(new byte[] { 0x04, 0x05 }, segment.Bytes.Slice(4, 2).ToArray());
        Assert.True(map.IsPatched(SectionAddress.AddSignedOffset(4)));
        Assert.True(map.IsPatched(SectionAddress.AddSignedOffset(5)));
        Assert.False(map.IsPatched(SectionAddress.AddSignedOffset(6)));
        var application = Assert.Single(map.RecordApplications);
        Assert.Equal(IpsRecordApplicationStatus.Applied, application.Status);
        Assert.Null(application.RejectionCode);
        Assert.Null(application.RejectionReason);
    }

    [Fact]
    public void MapCopiesSegmentBytesBeforeApplyingPatch()
    {
        var input = new byte[16];
        input[5] = 0x04;
        var records = IpsParser.Parse(
            new SyntheticIpsBuilder()
                .AddReplacement(0x04, [0x99])
                .Build());
        var map = new IpsMemoryMap([new MemorySegment(0, SectionAddress, input)], records);
        input[4] = 0xFF;

        Assert.Equal(0x99, map.ReadByte(SectionAddress.AddSignedOffset(4)));
        Assert.Equal(0x04, map.ReadByte(SectionAddress.AddSignedOffset(5)));
    }

    [Fact]
    public void SegmentRejectsFileOffsetRangeThatOverflowsUInt32()
    {
        var exception = Assert.Throws<ArgumentOutOfRangeException>(() => new MemorySegment(
            uint.MaxValue,
            SectionAddress,
            new byte[2]));

        Assert.Equal("fileOffset", exception.ParamName);
    }

    [Fact]
    public void SegmentAcceptsFileRangeEndingAtUInt32ExclusiveBoundary()
    {
        var segment = new MemorySegment(
            uint.MaxValue - 1,
            Address3DS.FromUInt32(0xFFFFFFFE),
            new byte[] { 0x11, 0x22 });
        var map = new IpsMemoryMap([segment], []);

        Assert.Equal(
            Address3DS.FromUInt32(uint.MaxValue),
            map.FileOffsetToVirtualAddress(uint.MaxValue));
        Assert.Equal(
            uint.MaxValue,
            map.VirtualAddressToFileOffset(Address3DS.FromUInt32(uint.MaxValue)));
        Assert.Equal(0x22, map.ReadByte(Address3DS.FromUInt32(uint.MaxValue)));
    }

    [Fact]
    public void MapRejectsRecordThatWouldCrossSectionBoundaryWithRangeDiagnostic()
    {
        var originalBytes = Enumerable.Range(0, 16).Select(value => (byte)value).ToArray();
        var segment = new MemorySegment(0, SectionAddress, originalBytes);
        var records = IpsParser.Parse(
            new SyntheticIpsBuilder()
                .AddReplacement(0x0F, [0xAA, 0xBB])
                .Build());

        var map = new IpsMemoryMap([segment], records);

        var diagnostic = Assert.Single(map.Diagnostics);
        Assert.Equal("IPS-RANGE", diagnostic.Code);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal(originalBytes, map.ReadBytes(SectionAddress, originalBytes.Length));
        Assert.Empty(map.AppliedPatchRecords);
        Assert.False(map.IsPatched(SectionAddress.AddSignedOffset(15)));
        var patch = Assert.Single(map.PatchRecords);
        Assert.Equal(0x0Fu, patch.FileOffset);
        Assert.Equal(new byte[] { 0xAA, 0xBB }, patch.Payload.ToArray());
        var application = Assert.Single(map.RecordApplications);
        Assert.Equal(IpsRecordApplicationStatus.Rejected, application.Status);
        Assert.Equal("IPS-RANGE", application.RejectionCode);
        Assert.Contains("0x0000000F", application.RejectionReason);
    }

    [Fact]
    public void MapRaisesKeyNotFoundForUnmappedAddressAndFileOffset()
    {
        var map = new IpsMemoryMap(
            [new MemorySegment(0, SectionAddress, new byte[16])],
            []);

        Assert.Throws<KeyNotFoundException>(() => map.ReadByte(Address3DS.FromUInt32(0x00200000)));
        Assert.Throws<KeyNotFoundException>(() => map.VirtualAddressToFileOffset(Address3DS.FromUInt32(0x00200000)));
        Assert.Throws<KeyNotFoundException>(() => map.FileOffsetToVirtualAddress(0x20));
    }

    [Fact]
    public void ParserPreservesReplacementAndRunLengthRecords()
    {
        var patch = new SyntheticIpsBuilder()
            .AddReplacement(0x000004, [0x11, 0x22])
            .AddRunLengthRecord(0x000010, 3, 0x7F)
            .Build();

        var records = IpsParser.Parse(patch);

        Assert.Collection(
            records,
            record =>
            {
                Assert.Equal(0x000004u, record.FileOffset);
                Assert.Equal(new byte[] { 0x11, 0x22 }, record.Payload.ToArray());
                Assert.True(record.IsFromPatchFile);
            },
            record =>
            {
                Assert.Equal(0x000010u, record.FileOffset);
                Assert.Equal(new byte[] { 0x7F, 0x7F, 0x7F }, record.Payload.ToArray());
                Assert.True(record.IsFromPatchFile);
            });
    }
}
