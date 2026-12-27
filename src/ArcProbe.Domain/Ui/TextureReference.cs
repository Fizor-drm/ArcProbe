using ArcProbe.Domain.Identifiers;

namespace ArcProbe.Domain.Ui;

public sealed record TextureReference
{
    public TextureReference(Crc32Id crc32, string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("A texture name is required.", nameof(name));
        }

        Crc32 = crc32;
        Name = name;
    }

    public Crc32Id Crc32 { get; }

    public string Name { get; }

    public string TextureName => Name;

    public string Crc32Hex => $"0x{Crc32.Value:X8}";
}

public readonly record struct UvRectangle
{
    public UvRectangle(float minU, float minV, float maxU, float maxV)
    {
        if (!float.IsFinite(minU) ||
            !float.IsFinite(minV) ||
            !float.IsFinite(maxU) ||
            !float.IsFinite(maxV))
        {
            throw new ArgumentOutOfRangeException(
                nameof(minU),
                "UV rectangle coordinates must be finite.");
        }

        if (minU > maxU || minV > maxV)
        {
            throw new ArgumentOutOfRangeException(
                nameof(minU),
                "The UV rectangle minimum must not exceed its maximum.");
        }

        MinU = minU;
        MinV = minV;
        MaxU = maxU;
        MaxV = maxV;
    }

    public float MinU { get; }

    public float MinV { get; }

    public float MaxU { get; }

    public float MaxV { get; }

    public float Left => MinU;

    public float Top => MinV;

    public float Right => MaxU;

    public float Bottom => MaxV;

    public float Width => MaxU - MinU;

    public float Height => MaxV - MinV;
}

public readonly record struct CellCoordinate
{
    public CellCoordinate(int x, int y)
    {
        if (x < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(x), "A cell X coordinate cannot be negative.");
        }

        if (y < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(y), "A cell Y coordinate cannot be negative.");
        }

        X = x;
        Y = y;
    }

    public int X { get; }

    public int Y { get; }
}
