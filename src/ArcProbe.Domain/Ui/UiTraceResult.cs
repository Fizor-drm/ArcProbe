using System.Text.Json.Serialization;
using ArcProbe.Domain.Diagnostics;
using ArcProbe.Domain.Xref;

namespace ArcProbe.Domain.Ui;

public sealed record UiTraceResult
{
    public UiTraceResult(
        string requestedTextureName,
        CellCoordinate? requestedCell,
        IEnumerable<UiLayoutReference> layouts,
        IEnumerable<XqCallReference> scriptCalls,
        IEnumerable<Diagnostic> diagnostics)
    {
        if (string.IsNullOrWhiteSpace(requestedTextureName))
        {
            throw new ArgumentException("A requested texture name is required.", nameof(requestedTextureName));
        }

        ArgumentNullException.ThrowIfNull(layouts);
        ArgumentNullException.ThrowIfNull(scriptCalls);
        ArgumentNullException.ThrowIfNull(diagnostics);

        RequestedTextureName = requestedTextureName;
        RequestedCell = requestedCell;
        Layouts = Array.AsReadOnly(layouts
            .OrderBy(layout => layout.LayoutUri, StringComparer.Ordinal)
            .ThenBy(layout => layout.TextureName, StringComparer.Ordinal)
            .ThenBy(layout => layout.CellCoordinate.X)
            .ThenBy(layout => layout.CellCoordinate.Y)
            .ThenBy(layout => layout.SlotIndex)
            .ThenBy(layout => layout.UvRectangle.MinU)
            .ThenBy(layout => layout.UvRectangle.MinV)
            .ThenBy(layout => layout.UvRectangle.MaxU)
            .ThenBy(layout => layout.UvRectangle.MaxV)
            .ThenBy(layout => layout.TextureCrc32.Value)
            .ToArray());
        ScriptCalls = Array.AsReadOnly(scriptCalls
            .OrderBy(call => call.ScriptUri, StringComparer.Ordinal)
            .ThenBy(call => call.Caller, StringComparer.Ordinal)
            .ThenBy(call => call.Callee, StringComparer.Ordinal)
            .ThenBy(call => call.SourceLine ?? int.MaxValue)
            .ToArray());
        Diagnostics = Array.AsReadOnly(diagnostics
            .OrderBy(diagnostic => diagnostic.Code, StringComparer.Ordinal)
            .ThenBy(diagnostic => diagnostic.Severity)
            .ThenBy(diagnostic => diagnostic.Location, StringComparer.Ordinal)
            .ThenBy(diagnostic => diagnostic.Expected, StringComparer.Ordinal)
            .ThenBy(diagnostic => diagnostic.Actual, StringComparer.Ordinal)
            .ThenBy(diagnostic => diagnostic.RemediationHint, StringComparer.Ordinal)
            .ToArray());
    }

    public string RequestedTextureName { get; }

    [JsonIgnore]
    public string TextureName => RequestedTextureName;

    public CellCoordinate? RequestedCell { get; }

    public IReadOnlyList<UiLayoutReference> Layouts { get; }

    public IReadOnlyList<XqCallReference> ScriptCalls { get; }

    public IReadOnlyList<Diagnostic> Diagnostics { get; }
}
