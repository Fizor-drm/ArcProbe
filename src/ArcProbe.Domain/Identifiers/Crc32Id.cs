namespace ArcProbe.Domain.Identifiers;

public readonly record struct Crc32Id
{
    private Crc32Id(uint value)
    {
        Value = value;
    }

    public uint Value { get; }

    public static Crc32Id FromUInt32(uint value) => new(value);

    public uint ToUInt32() => Value;
}
