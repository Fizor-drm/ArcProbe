using System.Collections;
using ArcProbe.Domain.Diagnostics;
using ArcProbe.Domain.Identifiers;
using ArcProbe.Domain.Schema;
using ArcProbe.Domain.Ui;

namespace ArcProbe.Inspectors.Anmc;

public sealed class AnmcUiInspector
{
    public const string DefaultVirtualUri = AnmcLayout.DefaultVirtualUri;
    public const string OutOfStreamReferenceCode = AnmcLayout.OutOfStreamReferenceCode;
    public const string DirectoryStructureCode = AnmcLayout.DirectoryStructureCode;
    public const string StreamLengthCode = AnmcLayout.StreamLengthCode;
    public const uint MaximumStreamLength = AnmcLayout.MaximumStreamLength;

    public Task<AnmcInspectionResult> InspectAsync(
        Stream source,
        SchemaRegistry schemaRegistry,
        CancellationToken cancellationToken = default) =>
        InspectAsync(source, schemaRegistry, DefaultVirtualUri, cancellationToken);

    public async Task<AnmcInspectionResult> InspectAsync(
        Stream source,
        SchemaRegistry schemaRegistry,
        string layoutUri,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(schemaRegistry);
        ArgumentException.ThrowIfNullOrWhiteSpace(layoutUri);
        cancellationToken.ThrowIfCancellationRequested();

        var layout = await AnmcLayout.ReadAsync(source, layoutUri, cancellationToken);
        if (layout.Diagnostics.Count > 0)
        {
            return new AnmcInspectionResult([], layout.UnknownChunks, layout.Diagnostics);
        }

        var references = new List<UiLayoutReference>(layout.References.Count);
        foreach (var rawReference in layout.References)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (rawReference.TextureIndex >= layout.TextureCrc32Values.Count)
            {
                throw new InvalidDataException(
                    $"ANMC layout entry references missing texture index {rawReference.TextureIndex}.");
            }

            if (rawReference.MinU > rawReference.MaxU ||
                rawReference.MinV > rawReference.MaxV ||
                rawReference.MaxU > layout.SourceWidth ||
                rawReference.MaxV > layout.SourceHeight)
            {
                throw new InvalidDataException(
                    "An ANMC layout entry contains a UV rectangle outside its source dimensions.");
            }

            if (rawReference.CellX > int.MaxValue ||
                rawReference.CellY > int.MaxValue ||
                rawReference.SlotIndex > int.MaxValue)
            {
                throw new InvalidDataException(
                    "An ANMC layout entry contains a cell coordinate or slot outside the supported range.");
            }

            var crc32Value = layout.TextureCrc32Values[checked((int)rawReference.TextureIndex)];
            var textureCrc32 = Crc32Id.FromUInt32(crc32Value);
            var textureName = schemaRegistry.ResolveCrc32Name(textureCrc32) ??
                FormattableString.Invariant($"0x{crc32Value:X8}");
            var uvRectangle = new UvRectangle(
                Normalize(rawReference.MinU, layout.SourceWidth),
                Normalize(rawReference.MinV, layout.SourceHeight),
                Normalize(rawReference.MaxU, layout.SourceWidth),
                Normalize(rawReference.MaxV, layout.SourceHeight));
            var cellCoordinate = new CellCoordinate(
                checked((int)rawReference.CellX),
                checked((int)rawReference.CellY));
            references.Add(new UiLayoutReference(
                layoutUri,
                textureCrc32,
                textureName,
                uvRectangle,
                cellCoordinate,
                checked((int)rawReference.SlotIndex)));
        }

        return new AnmcInspectionResult(
            references,
            layout.UnknownChunks,
            layout.Diagnostics);
    }

    private static float Normalize(uint coordinate, uint sourceDimension) =>
        (float)((double)coordinate / sourceDimension);
}

public sealed class AnmcInspectionResult : IReadOnlyList<UiLayoutReference>
{
    private readonly IReadOnlyList<UiLayoutReference> _references;

    public AnmcInspectionResult(
        IEnumerable<UiLayoutReference> references,
        IEnumerable<AnmcUnknownChunk> unknownChunks,
        IEnumerable<Diagnostic> diagnostics)
    {
        ArgumentNullException.ThrowIfNull(references);
        ArgumentNullException.ThrowIfNull(unknownChunks);
        ArgumentNullException.ThrowIfNull(diagnostics);
        _references = Array.AsReadOnly(references
            .OrderBy(reference => reference.LayoutUri, StringComparer.Ordinal)
            .ThenBy(reference => reference.TextureName, StringComparer.Ordinal)
            .ThenBy(reference => reference.CellCoordinate.X)
            .ThenBy(reference => reference.CellCoordinate.Y)
            .ThenBy(reference => reference.SlotIndex)
            .ThenBy(reference => reference.UvRectangle.MinU)
            .ThenBy(reference => reference.UvRectangle.MinV)
            .ThenBy(reference => reference.UvRectangle.MaxU)
            .ThenBy(reference => reference.UvRectangle.MaxV)
            .ThenBy(reference => reference.TextureCrc32.Value)
            .ToArray());
        References = _references;
        UnknownChunks = AnmcLayout.CanonicalUnknownChunks(unknownChunks);
        Diagnostics = AnmcLayout.CanonicalDiagnostics(diagnostics);
    }

    public IReadOnlyList<UiLayoutReference> References { get; }

    public IReadOnlyList<AnmcUnknownChunk> UnknownChunks { get; }

    public IReadOnlyList<Diagnostic> Diagnostics { get; }

    public int Count => _references.Count;

    public UiLayoutReference this[int index] => _references[index];

    public IEnumerator<UiLayoutReference> GetEnumerator() => _references.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
