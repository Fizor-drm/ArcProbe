using System.Buffers.Binary;
using ArcProbe.Domain.Addresses;
using ArcProbe.Domain.Diagnostics;

namespace ArcProbe.DynamicProbe.Heap;

public static class ExpHeapParser
{
    /// <summary>
    /// The conventional FCRAM heap start used by the two-argument overload.
    /// </summary>
    public const uint DefaultCaptureStartAddress = 0x08000000u;

    public const int HeaderLength = 20;
    public const int BlockAlignment = 4;
    public const int MaximumCaptureLength = 16 * 1024 * 1024;
    public const int MaximumBlockCount = 262_144;

    private const ushort InUseSignature = 0x5544;
    private const ushort FreeSignature = 0x4652;
    private const int SignatureOffset = 0;
    private const int IdOffset = 2;
    private const int FlagsOffset = 3;
    private const int SizeOffset = 4;
    private const int PreviousOffset = 8;
    private const int NextOffset = 12;
    private const byte AlignmentMask = 0x7F;
    private const byte RearAllocationMask = 0x80;

    /// <summary>
    /// Finds the ExpHeap block containing a pointer when the capture begins at
    /// <see cref="DefaultCaptureStartAddress"/>.
    /// </summary>
    public static HeapPointerContext FindContainingBlock(
        ReadOnlySpan<byte> capture,
        Address3DS pointer)
    {
        return FindContainingBlock(
            capture,
            pointer,
            Address3DS.FromUInt32(DefaultCaptureStartAddress));
    }

    /// <summary>
    /// Finds the ExpHeap block containing a pointer in a capture mapped at an
    /// explicit virtual start address.
    /// </summary>
    public static HeapPointerContext FindContainingBlock(
        ReadOnlySpan<byte> capture,
        Address3DS pointer,
        Address3DS captureStartAddress)
    {
        var captureValidation = ValidateCapture(capture, captureStartAddress, pointer);
        if (captureValidation is not null)
        {
            return captureValidation;
        }

        var relativePointer = pointer.Value - captureStartAddress.Value;
        var blockOffset = 0;
        var blockCount = 0;
        while (true)
        {
            var blockStart = captureStartAddress.AddSignedOffset(blockOffset);
            if ((capture.Length - blockOffset) < HeaderLength)
            {
                return HeapPointerContext.Malformed(
                    pointer,
                    CreateDiagnostic(
                        ExpHeapDiagnosticCodes.TruncatedHeader,
                        DiagnosticSeverity.Error,
                        FormatBlockLocation(blockStart),
                        $"{HeaderLength} header bytes",
                        $"{capture.Length - blockOffset} header bytes",
                        "Capture the complete block header or repair the truncated heap capture."));
            }

            if (blockCount >= MaximumBlockCount)
            {
                return HeapPointerContext.Malformed(
                    pointer,
                    CreateDiagnostic(
                        ExpHeapDiagnosticCodes.BlockLimitExceeded,
                        DiagnosticSeverity.Error,
                        FormatBlockLocation(blockStart),
                        $"at most {MaximumBlockCount} blocks",
                        $"more than {MaximumBlockCount} blocks",
                        "Capture a smaller heap range or repair the block chain."));
            }

            if ((blockStart.Value % BlockAlignment) != 0)
            {
                return HeapPointerContext.Malformed(
                    pointer,
                    CreateDiagnostic(
                        ExpHeapDiagnosticCodes.UnalignedHeader,
                        DiagnosticSeverity.Error,
                        FormatBlockLocation(blockStart),
                        $"an address aligned to {BlockAlignment} bytes",
                        FormatAddress(blockStart),
                        "Start the capture on an aligned ExpHeap block boundary."));
            }

            var header = capture.Slice(blockOffset, HeaderLength);
            var signatureValue = BinaryPrimitives.ReadUInt16LittleEndian(
                header[SignatureOffset..]);
            var signature = signatureValue switch
            {
                InUseSignature => "DU",
                FreeSignature => "RF",
                _ => null,
            };
            if (signature is null)
            {
                return HeapPointerContext.Malformed(
                    pointer,
                    CreateDiagnostic(
                        ExpHeapDiagnosticCodes.UnknownSignature,
                        DiagnosticSeverity.Error,
                        FormatBlockLocation(blockStart),
                        "DU or RF",
                        FormatSignature(signatureValue),
                        "Verify the heap capture base address and block-chain integrity."));
            }

            var id = header[IdOffset];
            var flags = header[FlagsOffset];
            var alignment = (byte)(flags & AlignmentMask);
            var isRearAllocation = (flags & RearAllocationMask) != 0;
            if (alignment > 64 || (alignment & (alignment - 1)) != 0)
            {
                return HeapPointerContext.Malformed(
                    pointer,
                    CreateDiagnostic(
                        ExpHeapDiagnosticCodes.InvalidBlockAlignment,
                        DiagnosticSeverity.Error,
                        FormatBlockLocation(blockStart),
                        "zero or a power of two up to 64",
                        $"0x{alignment:X2}",
                        "Repair the block alignment bits before parsing the heap."));
            }

            var payloadSize = BinaryPrimitives.ReadUInt32LittleEndian(header[SizeOffset..]);
            var previousAddress = BinaryPrimitives.ReadUInt32LittleEndian(header[PreviousOffset..]);
            var nextAddress = BinaryPrimitives.ReadUInt32LittleEndian(header[NextOffset..]);
            if (payloadSize == 0)
            {
                return HeapPointerContext.Malformed(
                    pointer,
                    CreateDiagnostic(
                        ExpHeapDiagnosticCodes.BlockSizeTooSmall,
                        DiagnosticSeverity.Error,
                        FormatBlockLocation(blockStart),
                        $"a positive payload size aligned to {BlockAlignment} bytes",
                        "0 bytes",
                        "Repair the block-size field before parsing the heap."));
            }

            if ((payloadSize % BlockAlignment) != 0)
            {
                return HeapPointerContext.Malformed(
                    pointer,
                    CreateDiagnostic(
                        ExpHeapDiagnosticCodes.UnalignedBlockSize,
                        DiagnosticSeverity.Error,
                        FormatBlockLocation(blockStart),
                        $"a size aligned to {BlockAlignment} bytes",
                        $"0x{payloadSize:X8}",
                        "Repair the block-size field before parsing the heap."));
            }

            var remainingCaptureBytes = (uint)(capture.Length - blockOffset);
            var remainingAfterHeader = remainingCaptureBytes - HeaderLength;
            if (payloadSize > remainingAfterHeader)
            {
                return HeapPointerContext.Malformed(
                    pointer,
                    CreateDiagnostic(
                        ExpHeapDiagnosticCodes.BlockOutOfBounds,
                        DiagnosticSeverity.Error,
                        FormatBlockLocation(blockStart),
                        $"a payload of at most {remainingAfterHeader} bytes in the capture",
                        $"0x{payloadSize:X8} bytes",
                        "Capture the complete block or repair its size field."));
            }

            var blockLength = checked((uint)HeaderLength + payloadSize);
            var payloadOffset = checked((uint)blockOffset + HeaderLength);
            if (relativePointer >= (uint)blockOffset && relativePointer < payloadOffset)
            {
                var payloadStart = blockStart.AddSignedOffset(HeaderLength);
                var payloadEnd = payloadStart.AddSignedOffset(payloadSize);
                return HeapPointerContext.NotFound(
                    pointer,
                    CreateDiagnostic(
                        ExpHeapDiagnosticCodes.PointerInHeader,
                        DiagnosticSeverity.Warning,
                        FormatAddress(pointer),
                        $"a pointer from {FormatAddress(payloadStart)} through " +
                        $"{FormatAddress(payloadEnd.AddSignedOffset(-1))}",
                        FormatAddress(pointer),
                        "Point to the allocation payload rather than its ExpHeap block header."));
            }

            if (relativePointer >= payloadOffset &&
                relativePointer - payloadOffset < payloadSize)
            {
                var allocationState = signature == "DU"
                    ? ExpHeapAllocationState.InUse
                    : ExpHeapAllocationState.Free;
                var block = new ExpHeapBlock(
                    blockStart,
                    payloadSize,
                    signature,
                    allocationState,
                    id,
                    alignment,
                    isRearAllocation,
                    previousAddress,
                    nextAddress);
                var offsetInStruct = relativePointer - payloadOffset;
                return HeapPointerContext.Found(block, pointer, offsetInStruct);
            }

            blockOffset = checked(blockOffset + (int)blockLength);
            blockCount++;
        }
    }

    private static HeapPointerContext? ValidateCapture(
        ReadOnlySpan<byte> capture,
        Address3DS captureStartAddress,
        Address3DS pointer)
    {
        if (capture.IsEmpty)
        {
            return HeapPointerContext.Malformed(
                pointer,
                CreateDiagnostic(
                    ExpHeapDiagnosticCodes.CaptureEmpty,
                    DiagnosticSeverity.Error,
                    "ExpHeap capture",
                    $"between 1 and {MaximumCaptureLength} bytes",
                    "0 bytes",
                    "Capture at least one complete ExpHeap block."));
        }

        if (capture.Length > MaximumCaptureLength)
        {
            return HeapPointerContext.Malformed(
                pointer,
                CreateDiagnostic(
                    ExpHeapDiagnosticCodes.CaptureTooLarge,
                    DiagnosticSeverity.Error,
                    "ExpHeap capture",
                    $"at most {MaximumCaptureLength} bytes",
                    $"{capture.Length} bytes",
                    "Capture a bounded heap range before invoking the parser."));
        }

        if ((captureStartAddress.Value % BlockAlignment) != 0)
        {
            return HeapPointerContext.Malformed(
                pointer,
                CreateDiagnostic(
                    ExpHeapDiagnosticCodes.UnalignedHeader,
                    DiagnosticSeverity.Error,
                    FormatBlockLocation(captureStartAddress),
                    $"an address aligned to {BlockAlignment} bytes",
                    FormatAddress(captureStartAddress),
                    "Start the capture on an aligned ExpHeap block boundary."));
        }

        if (!TryGetEnd(captureStartAddress, (uint)capture.Length, out var captureEnd))
        {
            return HeapPointerContext.Malformed(
                pointer,
                CreateDiagnostic(
                    ExpHeapDiagnosticCodes.CaptureAddressOverflow,
                    DiagnosticSeverity.Error,
                    "ExpHeap capture",
                    "a UInt32 address range",
                    $"{FormatAddress(captureStartAddress)} + 0x{capture.Length:X8}",
                    "Capture a range that remains within the 32-bit address space."));
        }

        if (pointer.Value < captureStartAddress.Value || pointer.Value >= captureEnd.Value)
        {
            return HeapPointerContext.NotFound(
                pointer,
                CreateDiagnostic(
                    ExpHeapDiagnosticCodes.PointerNotFound,
                    DiagnosticSeverity.Warning,
                    FormatAddress(pointer),
                    $"a pointer from {FormatAddress(captureStartAddress)} through " +
                    $"{FormatAddress(captureEnd.AddSignedOffset(-1))}",
                    FormatAddress(pointer),
                    "Verify the capture base address and whether the pointer still belongs to this heap."));
        }

        return null;
    }

    private static bool TryGetEnd(
        Address3DS start,
        uint length,
        out Address3DS end)
    {
        if (length > uint.MaxValue - start.Value)
        {
            end = default;
            return false;
        }

        end = start.AddSignedOffset(length);
        return true;
    }

    private static Diagnostic CreateDiagnostic(
        string code,
        DiagnosticSeverity severity,
        string location,
        string expected,
        string actual,
        string remediationHint)
    {
        return new Diagnostic(
            code,
            severity,
            location,
            expected,
            actual,
            remediationHint);
    }

    private static string FormatBlockLocation(Address3DS address) =>
        $"ExpHeap block at {FormatAddress(address)}";

    private static string FormatAddress(Address3DS address) => $"0x{address.Value:X8}";

    private static string FormatSignature(ushort value) =>
        $"0x{value:X4} ({FormatByte(value),2}{FormatByte(value >> 8),2})";

    private static char FormatByte(int value) =>
        (value & 0xFF) is >= 0x20 and <= 0x7E
            ? (char)(value & 0xFF)
            : '?';
}
