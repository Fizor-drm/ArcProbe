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

    internal int PayloadLength => _payload.Length;
}

public enum IpsRecordApplicationStatus
{
    Applied,
    Rejected,
}

public sealed record IpsRecordApplication
{
    public IpsRecordApplication(
        IpsRecord record,
        IpsRecordApplicationStatus status,
        string? rejectionCode,
        string? rejectionReason)
    {
        ArgumentNullException.ThrowIfNull(record);

        switch (status)
        {
            case IpsRecordApplicationStatus.Applied:
                if (rejectionCode is not null || rejectionReason is not null)
                {
                    throw new ArgumentException("An applied record cannot have rejection metadata.");
                }

                break;
            case IpsRecordApplicationStatus.Rejected:
                if (string.IsNullOrWhiteSpace(rejectionCode) || string.IsNullOrWhiteSpace(rejectionReason))
                {
                    throw new ArgumentException("A rejected record requires a code and reason.");
                }

                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(status), status, "The record status is not supported.");
        }

        Record = record;
        Status = status;
        RejectionCode = rejectionCode;
        RejectionReason = rejectionReason;
    }

    public IpsRecord Record { get; }

    public IpsRecordApplicationStatus Status { get; }

    public string? RejectionCode { get; }

    public string? RejectionReason { get; }

    public bool IsApplied => Status == IpsRecordApplicationStatus.Applied;
}
