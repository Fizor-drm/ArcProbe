using ArcProbe.Domain.Contracts;
using ArcProbe.Domain.Ui;
using ArcProbe.Xref.Model;

namespace ArcProbe.Xref.Indexing;

public sealed class UiXrefIndexer
{
    public const string ControlsUiLayout = XrefRelations.ControlsUiLayout;
    public const string ReferencesTexture = XrefRelations.ReferencesTexture;

    public XrefSnapshot Index(
        IEnumerable<UiLayoutReference> references,
        IReadOnlyDictionary<string, string>? inputSha256 = null)
    {
        ArgumentNullException.ThrowIfNull(references);

        var nodes = new List<XrefNode>();
        var edges = new List<XrefEdge>();
        foreach (var reference in references)
        {
            ArgumentNullException.ThrowIfNull(reference);

            var layoutUri = reference.LayoutUri.Trim();
            var textureKey = NormalizeTextureKey(reference);
            var textureCrc32 = FormatCrc32(reference.TextureCrc32.Value);
            var layoutId = string.Concat("ui-layout:", layoutUri);
            var cellId = string.Concat("face-icon-cell:", textureKey);

            nodes.Add(XrefGraphSupport.CreateUiLayoutNode(layoutUri));
            nodes.Add(XrefGraphSupport.CreateNode(
                cellId,
                "FaceIconCell",
                textureKey,
                string.Concat("texture://", textureKey),
                writer =>
                {
                    writer.WriteString("textureName", textureKey);
                    writer.WriteString("textureCrc32", textureCrc32);
                }));
            var metadata = CreateReferenceMetadata(reference, textureKey, textureCrc32);
            edges.Add(new XrefEdge(
                layoutId,
                cellId,
                ReferencesTexture,
                metadata));
            edges.Add(new XrefEdge(
                layoutId,
                cellId,
                ControlsUiLayout,
                metadata));
        }

        return XrefGraphSupport.Finish(nodes, edges, inputSha256);
    }

    private static string NormalizeTextureKey(UiLayoutReference reference)
    {
        var name = reference.TextureName.Trim();
        return TryReadCrc32Hex(name, out var crc32) && crc32 == reference.TextureCrc32.Value
            ? FormatCrc32(crc32)
            : name;
    }

    private static bool TryReadCrc32Hex(string value, out uint crc32)
    {
        var digits = value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? value[2..] : value;
        if (digits.Length != 8)
        {
            crc32 = 0;
            return false;
        }

        return uint.TryParse(digits, System.Globalization.NumberStyles.AllowHexSpecifier, null, out crc32);
    }

    private static string FormatCrc32(uint crc32) => $"0x{crc32:X8}";

    private static string CreateReferenceMetadata(
        UiLayoutReference reference,
        string textureKey,
        string textureCrc32)
    {
        return XrefGraphSupport.CreateMetadataJson(writer =>
        {
            writer.WriteString("textureName", textureKey);
            writer.WriteString("textureCrc32", textureCrc32);
            writer.WriteNumber("cellX", reference.CellCoordinate.X);
            writer.WriteNumber("cellY", reference.CellCoordinate.Y);
            writer.WriteNumber("slotIndex", reference.SlotIndex);
            writer.WriteNumber("uvMinU", reference.UvRectangle.MinU);
            writer.WriteNumber("uvMinV", reference.UvRectangle.MinV);
            writer.WriteNumber("uvMaxU", reference.UvRectangle.MaxU);
            writer.WriteNumber("uvMaxV", reference.UvRectangle.MaxV);
        });
    }
}
