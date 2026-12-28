using ArcProbe.Domain.Diagnostics;
using ArcProbe.Domain.Ui;

namespace ArcProbe.Inspectors.Imgc;

public sealed class ImgcAtlasChecker
{
    public const string DefaultVirtualUri = "imgc://stream";
    public const string OutOfRangeCellCode = "L5-IMGC-CELL-001";
    public const string TransparentCellCode = "L5-IMGC-EMPTY-001";
    public const string StructuralCellCode = "L5-IMGC-STRUCT-001";
    public const string FormatDifferenceCode = "L5-IMGC-FORMAT-001";
    public const string CompressionDifferenceCode = "L5-IMGC-COMPRESSION-001";
    public const string ResolutionDifferenceCode = "L5-IMGC-RESOLUTION-001";

    public Task<ImgcInspectionResult> InspectAsync(
        Stream source,
        IReadOnlyList<CellCoordinate> cells,
        CancellationToken cancellationToken = default) =>
        InspectAsync(source, DefaultVirtualUri, cells, baseline: null, cancellationToken);

    public Task<ImgcInspectionResult> InspectAsync(
        Stream source,
        string virtualUri,
        IReadOnlyList<CellCoordinate> cells,
        CancellationToken cancellationToken = default) =>
        InspectAsync(source, virtualUri, cells, baseline: null, cancellationToken);

    public async Task<ImgcInspectionResult> InspectAsync(
        Stream source,
        string virtualUri,
        IReadOnlyList<CellCoordinate> cells,
        ImgcBaselineDescriptor? baseline,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualUri);
        ArgumentNullException.ThrowIfNull(cells);
        cancellationToken.ThrowIfCancellationRequested();

        var requestedCells = cells.ToArray();
        var atlas = await ImgcAtlas.ReadAsync(source, cancellationToken);
        var validCells = requestedCells
            .Where(atlas.IsCellInside)
            .Distinct()
            .ToArray();
        var sampling = await atlas.SampleCellsAsync(
            source,
            validCells,
            cancellationToken);

        var diagnostics = new List<Diagnostic>();
        AddBaselineDiagnostics(diagnostics, virtualUri, atlas.Header, baseline);
        var metadata = new List<ImgcCellMetadata>(requestedCells.Length);
        foreach (var cell in requestedCells)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rectangle = atlas.GetCellRectangle(cell);
            var status = sampling.Statuses.TryGetValue(cell, out var sampledStatus)
                ? sampledStatus
                : atlas.IsCellInside(cell)
                    ? ImgcCellStatus.Malformed
                    : ImgcCellStatus.OutOfRange;
            metadata.Add(new ImgcCellMetadata(cell, rectangle, status));

            if (status == ImgcCellStatus.OutOfRange)
            {
                diagnostics.Add(new Diagnostic(
                    OutOfRangeCellCode,
                    DiagnosticSeverity.Error,
                    CellLocation(virtualUri, cell),
                    FormattableString.Invariant(
                        $"rectangle inside {atlas.Header.Width}x{atlas.Header.Height} image bounds"),
                    FormattableString.Invariant(
                        $"rectangle [{rectangle.Left},{rectangle.Top})-[{rectangle.Right},{rectangle.Bottom})"),
                    "Choose a cell whose complete tile fits inside the image dimensions."));
            }
            else if (status == ImgcCellStatus.Malformed)
            {
                diagnostics.Add(new Diagnostic(
                    StructuralCellCode,
                    DiagnosticSeverity.Error,
                    CellLocation(virtualUri, cell),
                    "complete cell record within the declared payload and stream bounds",
                    sampling.Issue?.Actual ?? "cell record could not be sampled",
                    "Restore the complete IMGC cell record or reduce its declared bounds."));
            }
            else if (status == ImgcCellStatus.Transparent)
            {
                diagnostics.Add(new Diagnostic(
                    TransparentCellCode,
                    DiagnosticSeverity.Error,
                    CellLocation(virtualUri, cell),
                    "at least one pixel with nonzero alpha",
                    "all sampled pixels have zero alpha",
                    "Choose a nonempty cell or verify the tile size and encoded payload."));
            }
        }

        return new ImgcInspectionResult(atlas.Header, metadata, diagnostics);
    }

    private static void AddBaselineDiagnostics(
        List<Diagnostic> diagnostics,
        string virtualUri,
        ImgcHeader actual,
        ImgcBaselineDescriptor? baseline)
    {
        if (baseline is null)
        {
            return;
        }

        var location = CellLocation(virtualUri, new CellCoordinate(0, 0));
        if (actual.PixelFormat != baseline.PixelFormat)
        {
            diagnostics.Add(new Diagnostic(
                FormatDifferenceCode,
                DiagnosticSeverity.Warning,
                location,
                baseline.PixelFormat.ToString(),
                actual.PixelFormat.ToString(),
                "Confirm the pixel format difference against the synthetic baseline descriptor."));
        }

        if (actual.Compression != baseline.Compression)
        {
            diagnostics.Add(new Diagnostic(
                CompressionDifferenceCode,
                DiagnosticSeverity.Warning,
                location,
                baseline.Compression.ToString(),
                actual.Compression.ToString(),
                "Confirm the compression difference against the synthetic baseline descriptor."));
        }

        if (actual.Width != baseline.Width ||
            actual.Height != baseline.Height ||
            actual.TileWidth != baseline.TileWidth ||
            actual.TileHeight != baseline.TileHeight)
        {
            diagnostics.Add(new Diagnostic(
                ResolutionDifferenceCode,
                DiagnosticSeverity.Warning,
                location,
                FormattableString.Invariant(
                    $"{baseline.Width}x{baseline.Height} image with {baseline.TileWidth}x{baseline.TileHeight} tiles"),
                FormattableString.Invariant(
                    $"{actual.Width}x{actual.Height} image with {actual.TileWidth}x{actual.TileHeight} tiles"),
                "Confirm the image and tile dimensions against the synthetic baseline descriptor."));
        }
    }

    private static string CellLocation(string virtualUri, CellCoordinate cell) =>
        FormattableString.Invariant($"{virtualUri}#cell={cell.X},{cell.Y}");
}

public sealed class ImgcInspectionResult
{
    public ImgcInspectionResult(
        ImgcHeader header,
        IReadOnlyList<ImgcCellMetadata> cells,
        IReadOnlyList<Diagnostic> diagnostics)
    {
        ArgumentNullException.ThrowIfNull(header);
        ArgumentNullException.ThrowIfNull(cells);
        ArgumentNullException.ThrowIfNull(diagnostics);
        Header = header;
        Cells = Array.AsReadOnly(cells.ToArray());
        CellMetadata = Cells;
        Diagnostics = Array.AsReadOnly(diagnostics
            .OrderBy(diagnostic => diagnostic.Code, StringComparer.Ordinal)
            .ThenBy(diagnostic => diagnostic.Severity)
            .ThenBy(diagnostic => diagnostic.Location, StringComparer.Ordinal)
            .ThenBy(diagnostic => diagnostic.Expected, StringComparer.Ordinal)
            .ThenBy(diagnostic => diagnostic.Actual, StringComparer.Ordinal)
            .ThenBy(diagnostic => diagnostic.RemediationHint, StringComparer.Ordinal)
            .ToArray());
    }

    public ImgcHeader Header { get; }

    public IReadOnlyList<ImgcCellMetadata> Cells { get; }

    public IReadOnlyList<ImgcCellMetadata> CellMetadata { get; }

    public IReadOnlyList<Diagnostic> Diagnostics { get; }
}
