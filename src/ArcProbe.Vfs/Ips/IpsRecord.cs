namespace ArcProbe.Vfs.Ips;

public sealed record IpsRecord
{
    private readonly byte[] _payload;

    public IpsRecord(
        uint fileOffset,
        ReadOnlyMemory<byte> payload,
        bool isFromPatchFile)
    {
        if (payload.IsEmpty)
        {
            throw new ArgumentException("An IPS record payload must be non-empty.", nameof(payload));
        }

        FileOffset = fileOffset;
        _payload = payload.ToArray();
        IsFromPatchFile = isFromPatchFile;
    }

    public uint FileOffset { get; }

    public ReadOnlyMemory<byte> Payload => _payload.ToArray();

    public bool IsFromPatchFile { get; }

    internal ReadOnlySpan<byte> PayloadSpan => _payload;
}
