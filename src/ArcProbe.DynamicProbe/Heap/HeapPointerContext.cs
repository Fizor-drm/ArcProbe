using ArcProbe.Domain.Addresses;
using ArcProbe.Domain.Diagnostics;

namespace ArcProbe.DynamicProbe.Heap;

public enum HeapPointerContextStatus
{
    Found,
    NotFound,
    Malformed,
}

public static class ExpHeapDiagnosticCodes
{
    public const string CaptureEmpty = "EXP_HEAP_CAPTURE_EMPTY";
    public const string CaptureTooLarge = "EXP_HEAP_CAPTURE_TOO_LARGE";
    public const string UnalignedHeader = "EXP_HEAP_UNALIGNED_HEADER";
    public const string InvalidBlockAlignment = "EXP_HEAP_INVALID_BLOCK_ALIGNMENT";
    public const string CaptureAddressOverflow = "EXP_HEAP_CAPTURE_ADDRESS_OVERFLOW";
    public const string PointerNotFound = "EXP_HEAP_POINTER_NOT_FOUND";
    public const string PointerInHeader = "EXP_HEAP_POINTER_IN_HEADER";
    public const string TruncatedHeader = "EXP_HEAP_TRUNCATED_HEADER";
    public const string UnknownSignature = "EXP_HEAP_UNKNOWN_SIGNATURE";
    public const string BlockSizeTooSmall = "EXP_HEAP_BLOCK_SIZE_TOO_SMALL";
    public const string UnalignedBlockSize = "EXP_HEAP_UNALIGNED_BLOCK_SIZE";
    public const string BlockOutOfBounds = "EXP_HEAP_BLOCK_OUT_OF_BOUNDS";
    public const string BlockLimitExceeded = "EXP_HEAP_BLOCK_LIMIT_EXCEEDED";
}

public sealed record HeapPointerContext
{
    private HeapPointerContext(
        Address3DS pointer,
        HeapPointerContextStatus status,
        Address3DS blockStart,
        uint blockSize,
        uint offsetInStruct,
        string signature,
        ExpHeapAllocationState allocationState,
        byte blockId,
        byte blockAlignment,
        bool isRearAllocation,
        Address3DS previousBlock,
        Address3DS nextBlock,
        IReadOnlyList<Diagnostic> diagnostics)
    {
        Pointer = pointer;
        Status = status;
        BlockStart = blockStart;
        BlockSize = blockSize;
        OffsetInStruct = offsetInStruct;
        Signature = signature;
        AllocationState = allocationState;
        BlockId = blockId;
        BlockAlignment = blockAlignment;
        IsRearAllocation = isRearAllocation;
        PreviousBlock = previousBlock;
        NextBlock = nextBlock;
        Diagnostics = diagnostics;
    }

    public Address3DS Pointer { get; }

    public HeapPointerContextStatus Status { get; }

    public Address3DS BlockStart { get; }

    /// <summary>Gets the payload size recorded by the ExpHeap block header.</summary>
    public uint BlockSize { get; }

    /// <summary>Gets the byte offset from the block payload to the captured pointer.</summary>
    public uint OffsetInStruct { get; }

    public string Signature { get; }

    public ExpHeapAllocationState AllocationState { get; }

    public byte BlockId { get; }

    public byte BlockAlignment { get; }

    public bool IsRearAllocation { get; }

    public Address3DS PreviousBlock { get; }

    public Address3DS NextBlock { get; }

    public IReadOnlyList<Diagnostic> Diagnostics { get; }

    public bool IsFound => Status == HeapPointerContextStatus.Found;

    public bool IsInUse => AllocationState == ExpHeapAllocationState.InUse;

    public bool IsFree => AllocationState == ExpHeapAllocationState.Free;

    internal static HeapPointerContext Found(ExpHeapBlock block, Address3DS pointer, uint offsetInStruct)
    {
        return new HeapPointerContext(
            pointer,
            HeapPointerContextStatus.Found,
            block.BlockStart,
            block.BlockSize,
            offsetInStruct,
            block.Signature,
            block.AllocationState,
            block.Id,
            block.Alignment,
            block.IsRearAllocation,
            block.PreviousAddress,
            block.NextAddress,
            Array.AsReadOnly(Array.Empty<Diagnostic>()));
    }

    internal static HeapPointerContext NotFound(Address3DS pointer, Diagnostic diagnostic)
    {
        return CreateWithoutBlock(pointer, HeapPointerContextStatus.NotFound, diagnostic);
    }

    internal static HeapPointerContext Malformed(Address3DS pointer, Diagnostic diagnostic)
    {
        return CreateWithoutBlock(pointer, HeapPointerContextStatus.Malformed, diagnostic);
    }

    private static HeapPointerContext CreateWithoutBlock(
        Address3DS pointer,
        HeapPointerContextStatus status,
        Diagnostic diagnostic)
    {
        return new HeapPointerContext(
            pointer,
            status,
            Address3DS.FromUInt32(0),
            0,
            0,
            string.Empty,
            ExpHeapAllocationState.NotFound,
            0,
            0,
            false,
            Address3DS.FromUInt32(0),
            Address3DS.FromUInt32(0),
            Array.AsReadOnly([diagnostic]));
    }
}
