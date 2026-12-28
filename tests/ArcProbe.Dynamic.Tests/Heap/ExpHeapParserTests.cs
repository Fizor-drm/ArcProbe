using System.Buffers.Binary;
using ArcProbe.Domain.Addresses;
using ArcProbe.DynamicProbe.Heap;
using ArcProbe.Tests.Synthetic.Heap;

namespace ArcProbe.Dynamic.Tests.Heap;

public sealed class ExpHeapParserTests
{
    private const uint CaptureStart = SyntheticExpHeapBuilder.DefaultCaptureStartAddress;
    private const uint LeadingFreePayloadSize = 0x004219ECu;
    private const uint InUseBlockStart = 0x08421A00u;
    private const uint InUseBlockSize = 0x00000120u;
    private const uint InUsePayloadStart = 0x08421A14u;
    private const uint LastInUseHeaderByte = 0x08421A13u;
    private const uint LastInUsePayloadByte = 0x08421B33u;
    private const uint FreeBlockStart = 0x08421B34u;
    private const uint FreeBlockSize = 0x00000100u;
    private const uint CaptureEnd = 0x08421C48u;

    [Fact]
    public void FindContainingBlock_InUseBlock_ReturnsOffsetAndState()
    {
        var capture = CreateValidCapture();
        var pointer = Address3DS.FromUInt32(0x08421A40u);

        var context = ExpHeapParser.FindContainingBlock(capture, pointer);

        Assert.Equal(HeapPointerContextStatus.Found, context.Status);
        Assert.True(context.IsFound);
        Assert.Equal(pointer, context.Pointer);
        Assert.Equal(Address3DS.FromUInt32(InUseBlockStart), context.BlockStart);
        Assert.Equal(InUseBlockSize, context.BlockSize);
        Assert.Equal(0x0000002Cu, context.OffsetInStruct);
        Assert.Equal("DU", context.Signature);
        Assert.Equal(ExpHeapAllocationState.InUse, context.AllocationState);
        Assert.True(context.IsInUse);
        Assert.False(context.IsFree);
        Assert.Empty(context.Diagnostics);
        Assert.Equal(7, context.BlockId);
        Assert.Equal(16, context.BlockAlignment);
        Assert.True(context.IsRearAllocation);
        Assert.Equal(Address3DS.FromUInt32(CaptureStart), context.PreviousBlock);
        Assert.Equal(Address3DS.FromUInt32(FreeBlockStart), context.NextBlock);
    }

    [Fact]
    public void FindContainingBlock_FreeBlock_ReturnsFreeAllocationState()
    {
        var capture = CreateValidCapture();
        var pointer = Address3DS.FromUInt32(0x08421B68u);

        var context = ExpHeapParser.FindContainingBlock(capture, pointer);

        Assert.Equal(HeapPointerContextStatus.Found, context.Status);
        Assert.Equal(Address3DS.FromUInt32(FreeBlockStart), context.BlockStart);
        Assert.Equal(FreeBlockSize, context.BlockSize);
        Assert.Equal(0x20u, context.OffsetInStruct);
        Assert.Equal("RF", context.Signature);
        Assert.Equal(ExpHeapAllocationState.Free, context.AllocationState);
        Assert.False(context.IsInUse);
        Assert.True(context.IsFree);
    }

    [Fact]
    public void FindContainingBlock_PointerInHeader_ReturnsNotFoundHeaderDiagnostic()
    {
        var capture = CreateSingleBlockCapture();
        var pointer = Address3DS.FromUInt32(LastInUseHeaderByte);

        var context = ExpHeapParser.FindContainingBlock(
            capture,
            pointer,
            Address3DS.FromUInt32(InUseBlockStart));

        Assert.Equal(HeapPointerContextStatus.NotFound, context.Status);
        Assert.False(context.IsFound);
        Assert.Equal(
            ExpHeapDiagnosticCodes.PointerInHeader,
            Assert.Single(context.Diagnostics).Code);
    }

    [Fact]
    public void FindContainingBlock_FirstPayloadByte_ReturnsOffsetZero()
    {
        var capture = CreateSingleBlockCapture();
        var pointer = Address3DS.FromUInt32(InUsePayloadStart);

        var context = ExpHeapParser.FindContainingBlock(
            capture,
            pointer,
            Address3DS.FromUInt32(InUseBlockStart));

        Assert.Equal(HeapPointerContextStatus.Found, context.Status);
        Assert.Equal(pointer, context.Pointer);
        Assert.Equal(0u, context.OffsetInStruct);
    }

    [Fact]
    public void FindContainingBlock_LastPayloadByte_ReturnsLastPayloadOffset()
    {
        var capture = CreateSingleBlockCapture();
        var pointer = Address3DS.FromUInt32(LastInUsePayloadByte);

        var context = ExpHeapParser.FindContainingBlock(
            capture,
            pointer,
            Address3DS.FromUInt32(InUseBlockStart));

        Assert.Equal(HeapPointerContextStatus.Found, context.Status);
        Assert.Equal(pointer, context.Pointer);
        Assert.Equal(InUseBlockSize - 1, context.OffsetInStruct);
    }

    [Fact]
    public void FindContainingBlock_FirstByteAfterPayload_IsNotPartOfPreviousBlock()
    {
        var capture = new SyntheticExpHeapBuilder(InUseBlockStart)
            .AddBlock(InUseBlockStart, "DU", InUseBlockSize)
            .AddBlock(FreeBlockStart, "RF", FreeBlockSize)
            .Build();
        var pointer = Address3DS.FromUInt32(FreeBlockStart);

        var context = ExpHeapParser.FindContainingBlock(
            capture,
            pointer,
            Address3DS.FromUInt32(InUseBlockStart));

        Assert.Equal(HeapPointerContextStatus.NotFound, context.Status);
        Assert.False(context.IsFound);
        Assert.Equal(
            ExpHeapDiagnosticCodes.PointerInHeader,
            Assert.Single(context.Diagnostics).Code);
    }

    [Fact]
    public void FindContainingBlock_PointerOutsideCapture_ReturnsExplicitNotFoundContext()
    {
        var capture = CreateValidCapture();
        var pointer = Address3DS.FromUInt32(CaptureEnd);

        var context = ExpHeapParser.FindContainingBlock(capture, pointer);

        Assert.Equal(HeapPointerContextStatus.NotFound, context.Status);
        Assert.False(context.IsFound);
        Assert.Equal(ExpHeapAllocationState.NotFound, context.AllocationState);
        Assert.Equal(Address3DS.FromUInt32(0), context.BlockStart);
        Assert.Equal(0u, context.BlockSize);
        Assert.Equal(0u, context.OffsetInStruct);
        Assert.Equal(string.Empty, context.Signature);
        var diagnostic = Assert.Single(context.Diagnostics);
        Assert.Equal(ExpHeapDiagnosticCodes.PointerNotFound, diagnostic.Code);
    }

    [Fact]
    public void FindContainingBlock_TruncatedHeader_ReturnsStableMalformedDiagnostic()
    {
        var validCapture = CreateValidCapture();
        var truncatedCapture = validCapture.AsSpan(
            0,
            checked((int)LeadingFreePayloadSize + ExpHeapParser.HeaderLength) + 4).ToArray();
        var pointer = Address3DS.FromUInt32(InUseBlockStart);

        var first = ExpHeapParser.FindContainingBlock(truncatedCapture, pointer);
        var second = ExpHeapParser.FindContainingBlock(truncatedCapture, pointer);

        Assert.Equal(HeapPointerContextStatus.Malformed, first.Status);
        var diagnostic = Assert.Single(first.Diagnostics);
        Assert.Equal(ExpHeapDiagnosticCodes.TruncatedHeader, diagnostic.Code);
        Assert.Equal(diagnostic, Assert.Single(second.Diagnostics));
    }

    [Fact]
    public void FindContainingBlock_BlockSizeExceedsCapture_ReturnsStableMalformedDiagnostic()
    {
        var capture = CreateValidCapture();
        var freeHeaderOffset = checked(
            (int)LeadingFreePayloadSize +
            ExpHeapParser.HeaderLength +
            (int)InUseBlockSize +
            ExpHeapParser.HeaderLength);
        BinaryPrimitives.WriteUInt32LittleEndian(
            capture.AsSpan(freeHeaderOffset + SyntheticExpHeapBuilder.SizeOffset, sizeof(uint)),
            0x00000200u);
        var pointer = Address3DS.FromUInt32(FreeBlockStart);

        var first = ExpHeapParser.FindContainingBlock(capture, pointer);
        var second = ExpHeapParser.FindContainingBlock(capture, pointer);

        Assert.Equal(HeapPointerContextStatus.Malformed, first.Status);
        var diagnostic = Assert.Single(first.Diagnostics);
        Assert.Equal(ExpHeapDiagnosticCodes.BlockOutOfBounds, diagnostic.Code);
        Assert.Equal(diagnostic, Assert.Single(second.Diagnostics));
    }

    [Fact]
    public void FindContainingBlock_UnalignedBlockSize_ReturnsMalformedDiagnostic()
    {
        var capture = CreateValidCapture();
        var inUseHeaderOffset = checked(
            (int)LeadingFreePayloadSize + ExpHeapParser.HeaderLength);
        BinaryPrimitives.WriteUInt32LittleEndian(
            capture.AsSpan(inUseHeaderOffset + SyntheticExpHeapBuilder.SizeOffset, sizeof(uint)),
            0x00000122u);
        var pointer = Address3DS.FromUInt32(InUseBlockStart);

        var context = ExpHeapParser.FindContainingBlock(capture, pointer);

        Assert.Equal(HeapPointerContextStatus.Malformed, context.Status);
        Assert.Equal(
            ExpHeapDiagnosticCodes.UnalignedBlockSize,
            Assert.Single(context.Diagnostics).Code);
    }

    [Fact]
    public void FindContainingBlock_UnalignedCaptureStart_ReturnsMalformedDiagnostic()
    {
        var capture = new SyntheticExpHeapBuilder(0x08421A00u)
            .AddBlock(0x08421A00u, "DU", 0x20)
            .Build();
        var pointer = Address3DS.FromUInt32(0x08421A19u);

        var context = ExpHeapParser.FindContainingBlock(
            capture,
            pointer,
            Address3DS.FromUInt32(0x08421A05u));

        Assert.Equal(HeapPointerContextStatus.Malformed, context.Status);
        Assert.Equal(
            ExpHeapDiagnosticCodes.UnalignedHeader,
            Assert.Single(context.Diagnostics).Code);
    }

    [Fact]
    public void FindContainingBlock_UnknownSignature_ReturnsMalformedDiagnostic()
    {
        var capture = new SyntheticExpHeapBuilder(0x08421A00u)
            .AddBlock(0x08421A00u, "DU", 0x20)
            .Build();
        capture[0] = (byte)'X';

        var context = ExpHeapParser.FindContainingBlock(
            capture,
            Address3DS.FromUInt32(0x08421A08u),
            Address3DS.FromUInt32(0x08421A00u));

        Assert.Equal(HeapPointerContextStatus.Malformed, context.Status);
        Assert.Equal(
            ExpHeapDiagnosticCodes.UnknownSignature,
            Assert.Single(context.Diagnostics).Code);
    }

    [Fact]
    public void FindContainingBlock_ZeroPayloadSize_ReturnsMalformedDiagnostic()
    {
        var capture = new SyntheticExpHeapBuilder(0x08421A00u)
            .AddBlock(0x08421A00u, "DU", 0x20)
            .Build();
        BinaryPrimitives.WriteUInt32LittleEndian(capture.AsSpan(4, sizeof(uint)), 0u);

        var context = ExpHeapParser.FindContainingBlock(
            capture,
            Address3DS.FromUInt32(0x08421A08u),
            Address3DS.FromUInt32(0x08421A00u));

        Assert.Equal(HeapPointerContextStatus.Malformed, context.Status);
        Assert.Equal(
            ExpHeapDiagnosticCodes.BlockSizeTooSmall,
            Assert.Single(context.Diagnostics).Code);
    }

    [Fact]
    public void FindContainingBlock_InvalidAlignmentField_ReturnsMalformedDiagnostic()
    {
        var capture = new SyntheticExpHeapBuilder(0x08421A00u)
            .AddBlock(0x08421A00u, "DU", 0x20)
            .Build();
        capture[SyntheticExpHeapBuilder.AlignmentOffset] = 3;

        var context = ExpHeapParser.FindContainingBlock(
            capture,
            Address3DS.FromUInt32(0x08421A14u),
            Address3DS.FromUInt32(0x08421A00u));

        Assert.Equal(HeapPointerContextStatus.Malformed, context.Status);
        Assert.Equal(
            ExpHeapDiagnosticCodes.InvalidBlockAlignment,
            Assert.Single(context.Diagnostics).Code);
    }

    [Fact]
    public void FindContainingBlock_CaptureAboveLimit_ReturnsMalformedDiagnosticWithoutWalking()
    {
        var capture = new byte[checked(ExpHeapParser.MaximumCaptureLength + 1)];

        var context = ExpHeapParser.FindContainingBlock(
            capture,
            Address3DS.FromUInt32(CaptureStart));

        Assert.Equal(HeapPointerContextStatus.Malformed, context.Status);
        Assert.Equal(
            ExpHeapDiagnosticCodes.CaptureTooLarge,
            Assert.Single(context.Diagnostics).Code);
    }

    [Fact]
    public void FindContainingBlock_BlockCountAboveLimit_ReturnsMalformedDiagnostic()
    {
        const int minimumPayloadSize = 4;
        const int minimumBlockLength = ExpHeapParser.HeaderLength + minimumPayloadSize;
        var captureLength = checked((ExpHeapParser.MaximumBlockCount + 1) * minimumBlockLength);
        var capture = new byte[captureLength];
        for (var offset = 0; offset < captureLength; offset += minimumBlockLength)
        {
            capture[offset] = (byte)'D';
            capture[offset + 1] = (byte)'U';
            BinaryPrimitives.WriteUInt32LittleEndian(
                capture.AsSpan(offset + SyntheticExpHeapBuilder.SizeOffset, sizeof(uint)),
                minimumPayloadSize);
        }

        var pointerOffset = checked(ExpHeapParser.MaximumBlockCount * minimumBlockLength);
        var context = ExpHeapParser.FindContainingBlock(
            capture,
            Address3DS.FromUInt32(checked(CaptureStart + (uint)pointerOffset)));

        Assert.Equal(HeapPointerContextStatus.Malformed, context.Status);
        Assert.Equal(
            ExpHeapDiagnosticCodes.BlockLimitExceeded,
            Assert.Single(context.Diagnostics).Code);
    }

    [Fact]
    public void FindContainingBlock_CaptureAddressRangeOverflow_ReturnsMalformedDiagnostic()
    {
        var capture = new byte[0x20];

        var context = ExpHeapParser.FindContainingBlock(
            capture,
            Address3DS.FromUInt32(0xFFFFFFF8u),
            Address3DS.FromUInt32(0xFFFFFFF0u));

        Assert.Equal(HeapPointerContextStatus.Malformed, context.Status);
        Assert.Equal(
            ExpHeapDiagnosticCodes.CaptureAddressOverflow,
            Assert.Single(context.Diagnostics).Code);
    }

    private static byte[] CreateValidCapture()
    {
        return new SyntheticExpHeapBuilder(CaptureStart)
            .AddBlock(
                CaptureStart,
                "RF",
                LeadingFreePayloadSize,
                nextAddress: InUseBlockStart)
            .AddBlock(
                InUseBlockStart,
                "DU",
                InUseBlockSize,
                alignment: 16,
                isRearAllocation: true,
                id: 7,
                previousAddress: CaptureStart,
                nextAddress: FreeBlockStart)
            .AddBlock(
                FreeBlockStart,
                "RF",
                FreeBlockSize,
                previousAddress: InUseBlockStart)
            .Build();
    }

    private static byte[] CreateSingleBlockCapture()
    {
        return new SyntheticExpHeapBuilder(InUseBlockStart)
            .AddBlock(InUseBlockStart, "DU", InUseBlockSize)
            .Build();
    }
}
