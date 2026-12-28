using System.Buffers.Binary;
using ArcProbe.Domain.Addresses;

namespace ArcProbe.Tests.Synthetic.Heap;

/// <summary>
/// Builds deterministic, title-independent ExpHeap memory captures.
/// </summary>
public sealed class SyntheticExpHeapBuilder
{
    public const uint DefaultCaptureStartAddress = 0x08000000u;
    public const int HeaderLength = 20;
    public const int BlockAlignment = 4;
    public const int IdOffset = 2;
    public const int AlignmentOffset = 3;
    public const int SizeOffset = 4;
    public const int PreviousOffset = 8;
    public const int NextOffset = 12;

    private readonly List<SyntheticBlock> _blocks = [];

    public SyntheticExpHeapBuilder(uint captureStartAddress = DefaultCaptureStartAddress)
    {
        CaptureStartAddress = Address3DS.FromUInt32(captureStartAddress);
    }

    public Address3DS CaptureStartAddress { get; }

    public SyntheticExpHeapBuilder AddBlock(
        uint startAddress,
        string signature,
        uint payloadSize,
        byte alignment = 0,
        bool isRearAllocation = false,
        byte id = 0,
        uint previousAddress = 0,
        uint nextAddress = 0)
    {
        if (signature is not ("DU" or "RF"))
        {
            throw new ArgumentException("The signature must be DU or RF.", nameof(signature));
        }

        if ((startAddress % BlockAlignment) != 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(startAddress),
                "A synthetic ExpHeap block must be 4-byte aligned.");
        }

        if (payloadSize == 0 || (payloadSize % BlockAlignment) != 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(payloadSize),
                "A synthetic ExpHeap payload size must be positive and aligned.");
        }

        if (alignment > 64 || (alignment & (alignment - 1)) != 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(alignment),
                "A synthetic ExpHeap alignment must be zero or a supported power of two.");
        }

        _blocks.Add(new SyntheticBlock(
            Address3DS.FromUInt32(startAddress),
            signature,
            payloadSize,
            alignment,
            isRearAllocation,
            id,
            previousAddress,
            nextAddress));
        return this;
    }

    public byte[] Build()
    {
        if (_blocks.Count == 0)
        {
            return [];
        }

        var expectedAddress = CaptureStartAddress.Value;
        foreach (var block in _blocks)
        {
            if (block.StartAddress.Value != expectedAddress)
            {
                throw new InvalidOperationException(
                    $"ExpHeap blocks must be contiguous; expected 0x{expectedAddress:X8} " +
                    $"but found 0x{block.StartAddress.Value:X8}.");
            }

            expectedAddress = checked(expectedAddress + HeaderLength + block.PayloadSize);
        }

        var captureLength = checked((int)(expectedAddress - CaptureStartAddress.Value));
        var capture = new byte[captureLength];
        var offset = 0;
        foreach (var block in _blocks)
        {
            capture[offset] = (byte)block.Signature[0];
            capture[offset + 1] = (byte)block.Signature[1];
            capture[offset + IdOffset] = block.Id;
            capture[offset + AlignmentOffset] = (byte)(
                block.Alignment | (block.IsRearAllocation ? 0x80 : 0));
            BinaryPrimitives.WriteUInt32LittleEndian(
                capture.AsSpan(offset + SizeOffset, sizeof(uint)),
                block.PayloadSize);
            BinaryPrimitives.WriteUInt32LittleEndian(
                capture.AsSpan(offset + PreviousOffset, sizeof(uint)),
                block.PreviousAddress);
            BinaryPrimitives.WriteUInt32LittleEndian(
                capture.AsSpan(offset + NextOffset, sizeof(uint)),
                block.NextAddress);
            offset = checked(offset + HeaderLength + (int)block.PayloadSize);
        }

        return capture;
    }

    private sealed record SyntheticBlock(
        Address3DS StartAddress,
        string Signature,
        uint PayloadSize,
        byte Alignment,
        bool IsRearAllocation,
        byte Id,
        uint PreviousAddress,
        uint NextAddress);
}
