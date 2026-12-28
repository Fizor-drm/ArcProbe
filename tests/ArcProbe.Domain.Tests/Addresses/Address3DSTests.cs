using ArcProbe.Domain.Addresses;

namespace ArcProbe.Domain.Tests.Addresses;

public sealed class Address3DSTests
{
    [Theory]
    [InlineData(0u)]
    [InlineData(0x00100000u)]
    [InlineData(uint.MaxValue)]
    public void UInt32RoundTripsThroughAddress(uint value)
    {
        var address = Address3DS.FromUInt32(value);

        Assert.Equal(value, address.ToUInt32());
    }

    [Fact]
    public void AddSignedOffsetSupportsPositiveAndNegativeOffsets()
    {
        var address = Address3DS.FromUInt32(0x00100010);

        Assert.Equal(0x00100020u, address.AddSignedOffset(0x10).ToUInt32());
        Assert.Equal(0x00100000u, address.AddSignedOffset(-0x10).ToUInt32());
    }

    [Fact]
    public void AddSignedOffsetAllowsBoundaryResults()
    {
        Assert.Equal(uint.MaxValue, Address3DS.FromUInt32(uint.MaxValue - 1).AddSignedOffset(1).ToUInt32());
        Assert.Equal(0u, Address3DS.FromUInt32(1).AddSignedOffset(-1).ToUInt32());
    }

    [Theory]
    [InlineData(uint.MaxValue, 1L)]
    [InlineData(0u, -1L)]
    [InlineData(uint.MaxValue, long.MaxValue)]
    [InlineData(0u, long.MinValue)]
    public void AddSignedOffsetRejectsResultsOutsideUInt32(uint value, long offset)
    {
        var address = Address3DS.FromUInt32(value);

        Assert.Throws<ArgumentOutOfRangeException>(() => address.AddSignedOffset(offset));
    }
}
