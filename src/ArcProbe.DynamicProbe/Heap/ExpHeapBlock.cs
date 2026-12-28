using ArcProbe.Domain.Addresses;

namespace ArcProbe.DynamicProbe.Heap;

public enum ExpHeapAllocationState
{
    NotFound,
    InUse,
    Free,
}

public sealed record ExpHeapBlock
{
    public ExpHeapBlock(
        Address3DS blockStart,
        uint blockSize,
        string signature,
        ExpHeapAllocationState allocationState,
        byte id = 0,
        byte alignment = 0,
        bool isRearAllocation = false,
        uint previousAddress = 0,
        uint nextAddress = 0)
    {
        if ((blockStart.Value % ExpHeapParser.BlockAlignment) != 0)
        {
            throw new ArgumentException("The block start must be aligned.", nameof(blockStart));
        }

        if (blockSize == 0 || (blockSize % ExpHeapParser.BlockAlignment) != 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(blockSize),
                "The block payload size must be positive and aligned.");
        }

        if (alignment > 64 || (alignment & (alignment - 1)) != 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(alignment),
                "The block alignment must be zero or a supported power of two.");
        }

        var expectedState = signature switch
        {
            "DU" => ExpHeapAllocationState.InUse,
            "RF" => ExpHeapAllocationState.Free,
            _ => throw new ArgumentException("The signature must be DU or RF.", nameof(signature)),
        };
        if (allocationState != expectedState)
        {
            throw new ArgumentException(
                "The allocation state does not match the block signature.",
                nameof(allocationState));
        }

        BlockStart = blockStart;
        BlockSize = blockSize;
        Signature = signature;
        AllocationState = allocationState;
        Id = id;
        Alignment = alignment;
        IsRearAllocation = isRearAllocation;
        PreviousAddress = Address3DS.FromUInt32(previousAddress);
        NextAddress = Address3DS.FromUInt32(nextAddress);
    }

    public Address3DS BlockStart { get; }

    public uint BlockSize { get; }

    public string Signature { get; }

    public ExpHeapAllocationState AllocationState { get; }

    public byte Id { get; }

    public byte Alignment { get; }

    public bool IsRearAllocation { get; }

    public Address3DS PreviousAddress { get; }

    public Address3DS NextAddress { get; }

    public Address3DS Start => BlockStart;

    public uint Size => BlockSize;

    public uint PayloadSize => BlockSize;

    public uint BlockLength => checked((uint)ExpHeapParser.HeaderLength + BlockSize);

    public bool IsInUse => AllocationState == ExpHeapAllocationState.InUse;

    public bool IsFree => AllocationState == ExpHeapAllocationState.Free;
}
