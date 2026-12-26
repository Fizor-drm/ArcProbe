namespace ArcProbe.Domain.Tests;

public sealed class SmokeTests
{
    [Fact]
    public void ObjectAssemblyIsAvailable()
    {
        Assert.True(typeof(object).Assembly is not null);
    }
}
