using ArcProbe.Domain.Addresses;
using ArcProbe.Domain.Diagnostics;

namespace ArcProbe.Vfs.Ips;

public sealed class IpsMemoryMap
{
    private readonly IReadOnlyList<MemorySegment> _segments;
    private readonly IReadOnlyList<IpsRecord> _patchRecords;
    private readonly IReadOnlyList<IpsRecord> _appliedPatchRecords;
    private readonly IReadOnlyList<IpsRecordApplication> _recordApplications;
    private readonly IReadOnlyList<Diagnostic> _diagnostics;

    public IpsMemoryMap(
        IEnumerable<MemorySegment> segments,
        IEnumerable<IpsRecord> records)
    {
        ArgumentNullException.ThrowIfNull(segments);
        ArgumentNullException.ThrowIfNull(records);

        var copiedSegments = new List<MemorySegment>();
        foreach (var segment in segments)
        {
            ArgumentNullException.ThrowIfNull(segment);
            ValidateNoOverlap(copiedSegments, segment);
            copiedSegments.Add(segment.Copy());
        }

        var patchRecords = new List<IpsRecord>();
        var appliedRecords = new List<IpsRecord>();
        var recordApplications = new List<IpsRecordApplication>();
        var diagnostics = new List<Diagnostic>();
        foreach (var record in records)
        {
            ArgumentNullException.ThrowIfNull(record);
            if (!record.IsFromPatchFile)
            {
                recordApplications.Add(new IpsRecordApplication(
                    record,
                    IpsRecordApplicationStatus.Rejected,
                    "IPS-ORIGIN",
                    "The record is not marked as originating from a patch file."));
                continue;
            }

            patchRecords.Add(record);
            var target = FindSegmentForFileRange(copiedSegments, record);
            if (target is null)
            {
                var reason = FormatRangeReason(record);
                diagnostics.Add(CreateRangeDiagnostic(record, reason));
                recordApplications.Add(new IpsRecordApplication(
                    record,
                    IpsRecordApplicationStatus.Rejected,
                    "IPS-RANGE",
                    reason));
                continue;
            }

            target.Apply(record);
            appliedRecords.Add(record);
            recordApplications.Add(new IpsRecordApplication(
                record,
                IpsRecordApplicationStatus.Applied,
                rejectionCode: null,
                rejectionReason: null));
        }

        _segments = Array.AsReadOnly(copiedSegments.ToArray());
        _patchRecords = Array.AsReadOnly(patchRecords.ToArray());
        _appliedPatchRecords = Array.AsReadOnly(appliedRecords.ToArray());
        _recordApplications = Array.AsReadOnly(recordApplications.ToArray());
        _diagnostics = Array.AsReadOnly(diagnostics.ToArray());
    }

    public IReadOnlyList<MemorySegment> Segments => _segments;

    public IReadOnlyList<IpsRecord> PatchRecords => _patchRecords;

    public IReadOnlyList<IpsRecord> AppliedPatchRecords => _appliedPatchRecords;

    public IReadOnlyList<IpsRecordApplication> RecordApplications => _recordApplications;

    public IReadOnlyList<Diagnostic> Diagnostics => _diagnostics;

    public byte ReadByte(Address3DS virtualAddress)
    {
        var segment = FindSegmentForVirtualAddress(virtualAddress.Value);
        var relativeOffset = checked((int)(virtualAddress.Value - segment.VirtualAddress.Value));
        return segment.BytesSpan[relativeOffset];
    }

    public byte[] ReadBytes(Address3DS virtualAddress, int count)
    {
        if (count < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(count), count, "The byte count cannot be negative.");
        }

        if (count == 0)
        {
            return [];
        }

        var segment = FindSegmentForVirtualAddressRange(virtualAddress.Value, count);
        var relativeOffset = checked((int)(virtualAddress.Value - segment.VirtualAddress.Value));
        return segment.BytesSpan.Slice(relativeOffset, count).ToArray();
    }

    public Address3DS FileOffsetToVirtualAddress(uint fileOffset)
    {
        var segment = FindSegmentForFileOffset(fileOffset);
        var relativeOffset = (ulong)fileOffset - segment.FileOffset;
        return Address3DS.FromUInt32(checked((uint)(segment.VirtualAddress.Value + relativeOffset)));
    }

    public uint VirtualAddressToFileOffset(Address3DS virtualAddress)
    {
        var segment = FindSegmentForVirtualAddress(virtualAddress.Value);
        var relativeOffset = (ulong)virtualAddress.Value - segment.VirtualAddress.Value;
        return checked((uint)(segment.FileOffset + relativeOffset));
    }

    public bool IsPatched(Address3DS virtualAddress)
    {
        var fileOffset = VirtualAddressToFileOffset(virtualAddress);
        return _appliedPatchRecords.Any(record =>
            fileOffset >= record.FileOffset &&
            (ulong)fileOffset < (ulong)record.FileOffset + (uint)record.PayloadLength);
    }

    private static void ValidateNoOverlap(
        IReadOnlyList<MemorySegment> existingSegments,
        MemorySegment candidate)
    {
        foreach (var existing in existingSegments)
        {
            if (RangesOverlap(
                    existing.FileOffset,
                    existing.FileOffsetEndExclusive,
                    candidate.FileOffset,
                    candidate.FileOffsetEndExclusive) ||
                RangesOverlap(
                    existing.VirtualAddress.Value,
                    existing.VirtualAddressEndExclusive,
                    candidate.VirtualAddress.Value,
                    candidate.VirtualAddressEndExclusive))
            {
                throw new ArgumentException("Memory segments cannot overlap in file or virtual address space.");
            }
        }
    }

    private static bool RangesOverlap(ulong firstStart, ulong firstEnd, ulong secondStart, ulong secondEnd)
    {
        return firstStart < secondEnd && secondStart < firstEnd;
    }

    private static MemorySegment? FindSegmentForFileRange(
        IReadOnlyList<MemorySegment> segments,
        IpsRecord record)
    {
        var recordEndExclusive = (ulong)record.FileOffset + (uint)record.PayloadLength;
        return segments.FirstOrDefault(segment =>
            record.FileOffset >= segment.FileOffset &&
            recordEndExclusive <= segment.FileOffsetEndExclusive);
    }

    private MemorySegment FindSegmentForFileOffset(uint fileOffset)
    {
        return _segments.FirstOrDefault(segment =>
                   fileOffset >= segment.FileOffset &&
                   (ulong)fileOffset < segment.FileOffsetEndExclusive)
               ?? throw new KeyNotFoundException(
                   $"File offset 0x{fileOffset:X8} is not mapped to a virtual address.");
    }

    private MemorySegment FindSegmentForVirtualAddress(uint virtualAddress)
    {
        return _segments.FirstOrDefault(segment =>
                   virtualAddress >= segment.VirtualAddress.Value &&
                   (ulong)virtualAddress < segment.VirtualAddressEndExclusive)
               ?? throw new KeyNotFoundException(
                   $"Virtual address 0x{virtualAddress:X8} is not mapped.");
    }

    private MemorySegment FindSegmentForVirtualAddressRange(uint virtualAddress, int count)
    {
        var endExclusive = (ulong)virtualAddress + (uint)count;
        return _segments.FirstOrDefault(segment =>
                   virtualAddress >= segment.VirtualAddress.Value &&
                   endExclusive <= segment.VirtualAddressEndExclusive)
               ?? throw new KeyNotFoundException(
                   $"Virtual range 0x{virtualAddress:X8} (+{count} bytes) is not mapped.");
    }

    private static string FormatRangeReason(IpsRecord record)
    {
        var endExclusive = (ulong)record.FileOffset + (uint)record.PayloadLength;
        return $"Record range 0x{record.FileOffset:X8}-0x{endExclusive:X8} (exclusive end) does not fit within one mapped memory segment.";
    }

    private static Diagnostic CreateRangeDiagnostic(IpsRecord record, string reason)
    {
        return new Diagnostic(
            "IPS-RANGE",
            DiagnosticSeverity.Error,
            $"ips://code.ips#0x{record.FileOffset:X8}",
            "record within one mapped memory segment",
            reason,
            "Trim or relocate the IPS record so its complete payload fits within one mapped segment.");
    }
}
