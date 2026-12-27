using ArcProbe.Domain.Addresses;

namespace ArcProbe.Vfs.Ips;

public sealed class MemorySegment
{
    private readonly byte[] _originalBytes;
    private readonly byte[] _bytes;
    private readonly List<IpsRecord> _patchRecords = [];
    private readonly IReadOnlyList<IpsRecord> _readOnlyPatchRecords;

    public MemorySegment(
        uint fileOffset,
        Address3DS virtualAddress,
        ReadOnlyMemory<byte> bytes)
    {
        if (bytes.IsEmpty)
        {
            throw new ArgumentException("A memory segment must contain at least one byte.", nameof(bytes));
        }

        if ((ulong)fileOffset + (uint)bytes.Length > (ulong)uint.MaxValue + 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(fileOffset),
                "The segment must fit within the 32-bit file-offset space.");
        }

        if ((ulong)virtualAddress.Value + (uint)bytes.Length > (ulong)uint.MaxValue + 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(virtualAddress),
                "The segment must fit within the 32-bit virtual address space.");
        }

        FileOffset = fileOffset;
        VirtualAddress = virtualAddress;
        _originalBytes = bytes.ToArray();
        _bytes = _originalBytes.ToArray();
        _readOnlyPatchRecords = _patchRecords.AsReadOnly();
    }

    private MemorySegment(MemorySegment source)
    {
        FileOffset = source.FileOffset;
        VirtualAddress = source.VirtualAddress;
        _originalBytes = source._originalBytes.ToArray();
        _bytes = source._bytes.ToArray();
        _patchRecords.AddRange(source._patchRecords);
        _readOnlyPatchRecords = _patchRecords.AsReadOnly();
    }

    public uint FileOffset { get; }

    public Address3DS VirtualAddress { get; }

    public int Length => _bytes.Length;

    public ReadOnlyMemory<byte> OriginalBytes => _originalBytes.ToArray();

    public ReadOnlyMemory<byte> Bytes => _bytes.ToArray();

    public IReadOnlyList<IpsRecord> PatchRecords => _readOnlyPatchRecords;

    internal ReadOnlySpan<byte> BytesSpan => _bytes;

    internal ulong FileOffsetEndExclusive => (ulong)FileOffset + (uint)Length;

    internal ulong VirtualAddressEndExclusive => (ulong)VirtualAddress.Value + (uint)Length;

    internal MemorySegment Copy() => new(this);

    internal void Apply(IpsRecord record)
    {
        var relativeOffset = checked((int)(record.FileOffset - FileOffset));
        record.PayloadSpan.CopyTo(_bytes.AsSpan(relativeOffset, record.PayloadLength));
        _patchRecords.Add(record);
    }
}
