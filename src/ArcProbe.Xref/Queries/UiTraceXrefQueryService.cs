using System.Globalization;
using System.Text.Json;
using ArcProbe.Domain.Contracts;
using ArcProbe.Domain.Diagnostics;
using ArcProbe.Domain.Identifiers;
using ArcProbe.Domain.Ui;
using ArcProbe.Domain.Xref;
using ArcProbe.Xref.Model;

namespace ArcProbe.Xref.Queries;

public interface IUiTraceXrefQuery
{
    Task<UiTraceXrefResult> QueryAsync(
        UiTraceXrefQuery query,
        CancellationToken cancellationToken);
}

public sealed record UiTraceXrefQuery
{
    public UiTraceXrefQuery(
        IEnumerable<string> textureKeys,
        CellCoordinate? requestedCell = null)
    {
        ArgumentNullException.ThrowIfNull(textureKeys);
        var normalizedKeys = new List<string>();
        foreach (var key in textureKeys)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                throw new ArgumentException("Texture keys must not be empty.", nameof(textureKeys));
            }

            normalizedKeys.Add(key.Trim());
        }

        if (normalizedKeys.Count == 0)
        {
            throw new ArgumentException("At least one texture key is required.", nameof(textureKeys));
        }

        TextureKeys = Array.AsReadOnly(normalizedKeys.Distinct(StringComparer.Ordinal).ToArray());
        RequestedCell = requestedCell;
    }

    public IReadOnlyList<string> TextureKeys { get; }

    public CellCoordinate? RequestedCell { get; }
}

public sealed record UiTraceXrefResult
{
    public UiTraceXrefResult(
        IEnumerable<UiLayoutReference> layouts,
        IEnumerable<string> scriptUris,
        IEnumerable<XqCallReference> scriptCalls,
        IEnumerable<Diagnostic> diagnostics)
    {
        ArgumentNullException.ThrowIfNull(layouts);
        ArgumentNullException.ThrowIfNull(scriptUris);
        ArgumentNullException.ThrowIfNull(scriptCalls);
        ArgumentNullException.ThrowIfNull(diagnostics);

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
        ScriptUris = Array.AsReadOnly(scriptUris
            .Select(uri => uri?.Trim() ?? string.Empty)
            .Select(uri => string.IsNullOrEmpty(uri)
                ? throw new ArgumentException("Script URIs must not be empty.", nameof(scriptUris))
                : uri)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(uri => uri, StringComparer.Ordinal)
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

    public IReadOnlyList<UiLayoutReference> Layouts { get; }

    public IReadOnlyList<string> ScriptUris { get; }

    public IReadOnlyList<XqCallReference> ScriptCalls { get; }

    public IReadOnlyList<Diagnostic> Diagnostics { get; }
}

public sealed class UiTraceXrefQueryService : IUiTraceXrefQuery
{
    public const string MalformedMetadataCode = "L5-XREF-TRACE-001";

    private const string FaceIconCellDomain = "FaceIconCell";
    private const string UiLayoutDomain = "UiLayout";
    private const string XqScriptDomain = "XqScript";

    private readonly IXrefQuery _query;

    public UiTraceXrefQueryService(IXrefQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        _query = query;
    }

    public async Task<UiTraceXrefResult> QueryAsync(
        UiTraceXrefQuery query,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        cancellationToken.ThrowIfCancellationRequested();

        var diagnostics = new List<Diagnostic>();
        foreach (var textureKey in query.TextureKeys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var textureResult = await _query.QueryAsync(
                new XrefQuery(textureKey, FaceIconCellDomain),
                cancellationToken);
            var layouts = DecodeLayouts(textureResult, query.TextureKeys, diagnostics);
            if (layouts.Count == 0)
            {
                continue;
            }

            var matchingLayouts = layouts
                .Where(layout => query.RequestedCell is null ||
                                 layout.CellCoordinate == query.RequestedCell.Value)
                .ToArray();
            if (matchingLayouts.Length == 0)
            {
                return new UiTraceXrefResult([], [], [], diagnostics);
            }

            var scriptNodes = await QueryControllingScriptsAsync(
                matchingLayouts,
                cancellationToken);
            var scriptCalls = await QueryScriptCallsAsync(
                scriptNodes,
                diagnostics,
                cancellationToken);
            return new UiTraceXrefResult(
                matchingLayouts,
                scriptNodes.Select(node => node.SourceUri),
                scriptCalls,
                diagnostics);
        }

        return new UiTraceXrefResult([], [], [], diagnostics);
    }

    private IReadOnlyList<UiLayoutReference> DecodeLayouts(
        XrefQueryResult result,
        IReadOnlyList<string> textureKeys,
        List<Diagnostic> diagnostics)
    {
        var nodesById = result.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        var layouts = new List<UiLayoutReference>();
        foreach (var edge in result.Edges.Where(edge =>
                     string.Equals(
                         edge.Relation,
                         XrefRelations.ReferencesTexture,
                         StringComparison.Ordinal)))
        {
            try
            {
                if (!nodesById.TryGetValue(edge.SourceId, out var layoutNode) ||
                    !nodesById.TryGetValue(edge.TargetId, out var textureNode) ||
                    !string.Equals(layoutNode.Kind, UiLayoutDomain, StringComparison.Ordinal) ||
                    !string.Equals(textureNode.Kind, FaceIconCellDomain, StringComparison.Ordinal) ||
                    !textureKeys.Contains(textureNode.DomainKey, StringComparer.Ordinal))
                {
                    throw new InvalidDataException(
                        "A ReferencesTexture edge does not connect the queried UiLayout and FaceIconCell nodes.");
                }

                using var metadata = ParseMetadata(edge.ArgumentsJson, "ReferencesTexture edge");
                var root = metadata.RootElement;
                var textureName = RequireString(root, "textureName", "ReferencesTexture edge");
                var textureCrc32 = ParseCrc32(
                    RequireString(root, "textureCrc32", "ReferencesTexture edge"));
                var cell = new CellCoordinate(
                    RequireInt32(root, "cellX", "ReferencesTexture edge"),
                    RequireInt32(root, "cellY", "ReferencesTexture edge"));
                var slotIndex = RequireInt32(root, "slotIndex", "ReferencesTexture edge");
                var uv = new UvRectangle(
                    RequireSingle(root, "uvMinU", "ReferencesTexture edge"),
                    RequireSingle(root, "uvMinV", "ReferencesTexture edge"),
                    RequireSingle(root, "uvMaxU", "ReferencesTexture edge"),
                    RequireSingle(root, "uvMaxV", "ReferencesTexture edge"));
                layouts.Add(new UiLayoutReference(
                    layoutNode.SourceUri,
                    Crc32Id.FromUInt32(textureCrc32),
                    textureName,
                    uv,
                    cell,
                    slotIndex));
            }
            catch (Exception exception) when (IsMetadataFailure(exception))
            {
                diagnostics.Add(MalformedMetadata(edge, exception));
            }
        }

        return layouts;
    }

    private async Task<IReadOnlyList<XrefNode>> QueryControllingScriptsAsync(
        IReadOnlyList<UiLayoutReference> layouts,
        CancellationToken cancellationToken)
    {
        var scripts = new Dictionary<string, XrefNode>(StringComparer.Ordinal);
        foreach (var layoutUri in layouts
                     .Select(layout => layout.LayoutUri)
                     .Distinct(StringComparer.Ordinal)
                     .OrderBy(uri => uri, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await _query.QueryAsync(
                new XrefQuery(layoutUri, UiLayoutDomain),
                cancellationToken);
            var nodesById = result.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
            foreach (var edge in result.Edges.Where(edge =>
                         string.Equals(
                             edge.Relation,
                             XrefRelations.ControlsUiLayout,
                             StringComparison.Ordinal)))
            {
                if (!nodesById.TryGetValue(edge.SourceId, out var source) ||
                    !nodesById.TryGetValue(edge.TargetId, out var target) ||
                    !string.Equals(source.Kind, XqScriptDomain, StringComparison.Ordinal) ||
                    !string.Equals(target.Kind, UiLayoutDomain, StringComparison.Ordinal) ||
                    !string.Equals(target.DomainKey, layoutUri, StringComparison.Ordinal))
                {
                    continue;
                }

                scripts.TryAdd(source.Id, source);
            }
        }

        return scripts.Values
            .OrderBy(node => node.SourceUri, StringComparer.Ordinal)
            .ThenBy(node => node.DomainKey, StringComparer.Ordinal)
            .ToArray();
    }

    private async Task<IReadOnlyList<XqCallReference>> QueryScriptCallsAsync(
        IReadOnlyList<XrefNode> scripts,
        List<Diagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        var calls = new Dictionary<string, XqCallReference>(StringComparer.Ordinal);
        foreach (var script in scripts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await _query.QueryAsync(
                new XrefQuery(script.DomainKey, XqScriptDomain),
                cancellationToken);
            var nodesById = result.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
            foreach (var edge in result.Edges.Where(edge =>
                         string.Equals(edge.SourceId, script.Id, StringComparison.Ordinal) &&
                         string.Equals(
                             edge.Relation,
                             XrefRelations.CallsExternalSub,
                             StringComparison.Ordinal)))
            {
                try
                {
                    if (!nodesById.TryGetValue(edge.TargetId, out var target) ||
                        !string.Equals(target.Kind, XqScriptDomain, StringComparison.Ordinal))
                    {
                        throw new InvalidDataException(
                            "A CallsExternalSub edge does not target an XqScript node.");
                    }

                    using var metadata = ParseMetadata(edge.ArgumentsJson, "CallsExternalSub edge");
                    var root = metadata.RootElement;
                    var callerSubId = ReadOptionalString(root, "callerSubId") ?? script.DomainKey;
                    var callerName = ReadOptionalString(root, "callerMappedName");
                    var calleeSubId = ReadOptionalString(root, "calleeSubId") ?? target.DomainKey;
                    var calleeName = ReadOptionalString(root, "calleeMappedName");
                    var arguments = ReadOptionalArguments(root);
                    var sourceLine = ReadOptionalInt32(root, "sourceLine");
                    var call = new XqCallReference(
                        script.SourceUri,
                        callerSubId,
                        callerName,
                        calleeSubId,
                        calleeName,
                        sourceLine,
                        arguments);
                    var key = string.Join(
                        '\u001f',
                        call.ScriptUri,
                        call.CallerSubId,
                        call.CalleeSubId,
                        call.SourceLine?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                        call.Arguments is null ? string.Empty : string.Join('\u001e', call.Arguments));
                    calls.TryAdd(key, call);
                }
                catch (Exception exception) when (IsMetadataFailure(exception))
                {
                    diagnostics.Add(MalformedMetadata(edge, exception));
                }
            }
        }

        return calls.Values.ToArray();
    }

    private static Diagnostic MalformedMetadata(XrefEdge edge, Exception exception) =>
        new(
            MalformedMetadataCode,
            DiagnosticSeverity.Error,
            string.Concat(edge.Relation, ":", edge.SourceId, "->", edge.TargetId),
            "well-formed typed UI trace graph metadata",
            exception.Message,
            "Rebuild the xref graph and retry the UI trace.");

    private static JsonDocument ParseMetadata(string json, string context)
    {
        try
        {
            return JsonDocument.Parse(json);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException($"The {context} contains malformed metadata JSON.", exception);
        }
    }

    private static string RequireString(JsonElement root, string propertyName, string context)
    {
        if (!root.TryGetProperty(propertyName, out var property) ||
            property.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(property.GetString()))
        {
            throw new InvalidDataException(
                $"The {context} metadata property '{propertyName}' must be a non-empty string.");
        }

        return property.GetString()!;
    }

    private static string? ReadOptionalString(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var property) ||
            property.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (property.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(property.GetString()))
        {
            throw new InvalidDataException(
                $"The graph metadata property '{propertyName}' must be a non-empty string when present.");
        }

        return property.GetString();
    }

    private static int RequireInt32(JsonElement root, string propertyName, string context)
    {
        if (!root.TryGetProperty(propertyName, out var property) ||
            property.ValueKind != JsonValueKind.Number ||
            !property.TryGetInt32(out var value))
        {
            throw new InvalidDataException(
                $"The {context} metadata property '{propertyName}' must be a 32-bit integer.");
        }

        return value;
    }

    private static int? ReadOptionalInt32(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var property) ||
            property.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (property.ValueKind != JsonValueKind.Number || !property.TryGetInt32(out var value))
        {
            throw new InvalidDataException(
                $"The graph metadata property '{propertyName}' must be a 32-bit integer when present.");
        }

        return value;
    }

    private static float RequireSingle(JsonElement root, string propertyName, string context)
    {
        if (!root.TryGetProperty(propertyName, out var property) ||
            property.ValueKind != JsonValueKind.Number ||
            !property.TryGetSingle(out var value))
        {
            throw new InvalidDataException(
                $"The {context} metadata property '{propertyName}' must be a finite number.");
        }

        return value;
    }

    private static IReadOnlyList<string>? ReadOptionalArguments(JsonElement root)
    {
        if (!root.TryGetProperty("arguments", out var property) ||
            property.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (property.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException(
                "The CallsExternalSub graph metadata 'arguments' property must be an array when present.");
        }

        var arguments = new List<string>();
        foreach (var argument in property.EnumerateArray())
        {
            if (argument.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(argument.GetString()))
            {
                throw new InvalidDataException(
                    "Every CallsExternalSub graph argument must be a non-empty string.");
            }

            arguments.Add(argument.GetString()!);
        }

        return arguments;
    }

    private static uint ParseCrc32(string value)
    {
        if (!TryParseCrc32(value, out var crc32))
        {
            throw new InvalidDataException(
                $"The graph metadata CRC32 '{value}' must contain one to eight hexadecimal digits.");
        }

        return crc32;
    }

    private static bool TryParseCrc32(string value, out uint crc32)
    {
        var trimmed = value.Trim();
        var digits = trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? trimmed[2..] : trimmed;
        if (digits.Length is < 1 or > 8)
        {
            crc32 = 0;
            return false;
        }

        return uint.TryParse(
            digits,
            NumberStyles.AllowHexSpecifier,
            CultureInfo.InvariantCulture,
            out crc32);
    }

    private static bool IsMetadataFailure(Exception exception) =>
        exception is JsonException or InvalidDataException or InvalidOperationException or
            ArgumentException or OverflowException;
}
