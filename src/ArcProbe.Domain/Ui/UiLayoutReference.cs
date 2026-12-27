using ArcProbe.Domain.Identifiers;

namespace ArcProbe.Domain.Ui;

public sealed record UiLayoutReference
{
    public UiLayoutReference(
        string layoutUri,
        TextureReference texture,
        UvRectangle uvRectangle,
        CellCoordinate cellCoordinate,
        int slotIndex)
    {
        if (string.IsNullOrWhiteSpace(layoutUri))
        {
            throw new ArgumentException("A layout URI is required.", nameof(layoutUri));
        }

        ArgumentNullException.ThrowIfNull(texture);
        if (slotIndex < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(slotIndex), "A slot index cannot be negative.");
        }

        LayoutUri = layoutUri;
        Texture = texture;
        UvRectangle = uvRectangle;
        CellCoordinate = cellCoordinate;
        SlotIndex = slotIndex;
    }

    public UiLayoutReference(
        string layoutUri,
        Crc32Id textureCrc32,
        string textureName,
        UvRectangle uvRectangle,
        CellCoordinate cellCoordinate,
        int slotIndex)
        : this(
            layoutUri,
            new TextureReference(textureCrc32, textureName),
            uvRectangle,
            cellCoordinate,
            slotIndex)
    {
    }

    public string LayoutUri { get; }

    public TextureReference Texture { get; }

    public UvRectangle UvRectangle { get; }

    public CellCoordinate CellCoordinate { get; }

    public int SlotIndex { get; }

    public string LayoutPath => LayoutUri;

    public Crc32Id TextureCrc32 => Texture.Crc32;

    public string TextureName => Texture.Name;

    public UvRectangle Uv => UvRectangle;

    public CellCoordinate Cell => CellCoordinate;

    public int Slot => SlotIndex;
}
