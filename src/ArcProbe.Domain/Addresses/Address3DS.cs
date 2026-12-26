namespace ArcProbe.Domain.Addresses;

public readonly record struct Address3DS
{
    private Address3DS(uint value)
    {
        Value = value;
    }

    public uint Value { get; }

    public static Address3DS FromUInt32(uint value) => new(value);

    public uint ToUInt32() => Value;

    public Address3DS AddSignedOffset(long offset)
    {
        if ((offset < 0 && offset < -(long)Value) ||
            (offset > 0 && offset > (long)uint.MaxValue - Value))
        {
            throw new ArgumentOutOfRangeException(
                nameof(offset),
                offset,
                "The resulting address must be within the UInt32 range.");
        }

        return new Address3DS((uint)((long)Value + offset));
    }
}
