using System.Globalization;
using System.Text.Json;
using ArcProbe.Adapters.Processes;
using ArcProbe.Adapters.XtractQuery;
using ArcProbe.Application.Requests;
using ArcProbe.Domain.Contracts;
using ArcProbe.Domain.Diagnostics;
using ArcProbe.Domain.Identifiers;
using ArcProbe.Domain.Schema;
using ArcProbe.Domain.Ui;
using ArcProbe.Domain.Workspace;
using ArcProbe.Domain.Xref;
using ArcProbe.Inspectors.Anmc;
using ArcProbe.Inspectors.Imgc;
using ArcProbe.Vfs.Archives;
using ArcProbe.Xref.Model;

namespace ArcProbe.Application.UseCases;

public sealed class TraceMenuIconSourceUseCase
{
    private const string Operation = "UI icon trace";
    private const string FaceIconCellDomain = "FaceIconCell";
    private const string UiLayoutDomain = "UiLayout";
    private const string XqScriptDomain = "XqScript";

    private readonly IWorkspaceLoader _workspaceLoader;
    private readonly IUiTraceAssetSource _assetSource;
    private readonly IUiTraceAnmcExtractor _anmcExtractor;
    private readonly IUiTraceImgcValidator _imgcValidator;
    private readonly IUiTraceXqAnalyzer _xqAnalyzer;
    private readonly IXrefQuery _xrefQuery;

    public TraceMenuIconSourceUseCase(
        IWorkspaceLoader workspaceLoader,
        IUiTraceAssetSource assetSource,
        IUiTraceAnmcExtractor anmcExtractor,
        IUiTraceImgcValidator imgcValidator,
        IUiTraceXqAnalyzer xqAnalyzer,
        IXrefQuery xrefQuery)
    {
        ArgumentNullException.ThrowIfNull(workspaceLoader);
        ArgumentNullException.ThrowIfNull(assetSource);
        ArgumentNullException.ThrowIfNull(anmcExtractor);
        ArgumentNullException.ThrowIfNull(imgcValidator);
        ArgumentNullException.ThrowIfNull(xqAnalyzer);
        ArgumentNullException.ThrowIfNull(xrefQuery);

        _workspaceLoader = workspaceLoader;
        _assetSource = assetSource;
        _anmcExtractor = anmcExtractor;
        _imgcValidator = imgcValidator;
        _xqAnalyzer = xqAnalyzer;
        _xrefQuery = xrefQuery;
    }

    public async Task<UiTraceResult> ExecuteAsync(
        UiTraceRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ProfilePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.TextureName);

        var requestedCell = CreateRequestedCell(request);
        var diagnostics = new List<Diagnostic>();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var workspace = await _workspaceLoader.LoadAsync(request.ProfilePath, cancellationToken);
            var schema = await SchemaRegistry.LoadAsync(
                workspace.Profile.Paths.SchemaDir,
                cancellationToken);
            diagnostics.AddRange(schema.Diagnostics);

            var assets = await _assetSource.GetAssetsAsync(workspace, cancellationToken);
            var textureIdentity = ResolveTextureIdentity(schema, request.TextureName);
            var extractedLayouts = await ExtractLayoutsAsync(
                assets,
                schema,
                diagnostics,
                cancellationToken);
            if (!extractedLayouts.Any(layout => MatchesTexture(layout, textureIdentity)))
            {
                return CreateResult(request, requestedCell, [], [], diagnostics);
            }

            await ValidateTextureAsync(
                request,
                requestedCell,
                assets,
                textureIdentity,
                diagnostics,
                cancellationToken);

            var layouts = await QueryLayoutsAsync(
                textureIdentity,
                requestedCell,
                diagnostics,
                cancellationToken);
            if (layouts.Count == 0)
            {
                return CreateResult(request, requestedCell, [], [], diagnostics);
            }

            var scripts = await QueryControllingScriptsAsync(
                layouts,
                diagnostics,
                cancellationToken);
            var scriptCalls = await QueryScriptCallsAsync(
                scripts,
                diagnostics,
                cancellationToken);
            await AnalyzeScriptsAsync(
                scripts,
                assets,
                schema,
                diagnostics,
                cancellationToken);

            return CreateResult(
                request,
                requestedCell,
                layouts,
                scriptCalls,
                diagnostics);
        }
        catch (Exception exception)
        {
            diagnostics.Add(UseCaseDiagnostics.Map(exception, Operation));
            return CreateResult(request, requestedCell, [], [], diagnostics);
        }
    }

    private static CellCoordinate? CreateRequestedCell(UiTraceRequest request)
    {
        if (request.CellX is null && request.CellY is null)
        {
            return null;
        }

        if (request.CellX is null || request.CellY is null)
        {
            throw new ArgumentException(
                "CellX and CellY must be supplied together.",
                nameof(request));
        }

        return new CellCoordinate(request.CellX.Value, request.CellY.Value);
    }

    private async Task<IReadOnlyList<UiLayoutReference>> ExtractLayoutsAsync(
        IReadOnlyList<UiTraceAsset> assets,
        SchemaRegistry schema,
        List<Diagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        var layouts = new List<UiLayoutReference>();
        foreach (var asset in assets
                     .Where(asset => asset.Kind == UiTraceAssetKind.Anmc)
                     .OrderBy(asset => asset.Uri, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var source = await asset.OpenReadAsync(cancellationToken);
            EnsureReadOnly(source, asset.Uri);
            var inspection = await _anmcExtractor.InspectAsync(
                source,
                schema,
                asset.Uri,
                cancellationToken);
            layouts.AddRange(inspection.References);
            diagnostics.AddRange(inspection.Diagnostics);
        }

        return layouts;
    }

    private async Task ValidateTextureAsync(
        UiTraceRequest request,
        CellCoordinate? requestedCell,
        IReadOnlyList<UiTraceAsset> assets,
        TextureIdentity textureIdentity,
        List<Diagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        ImgcBaselineDescriptor? baseline = null;
        if (!string.IsNullOrWhiteSpace(request.CompareIndependentPath))
        {
            try
            {
                await using var comparison = await _assetSource.OpenComparisonAsync(
                    request.CompareIndependentPath,
                    cancellationToken);
                EnsureReadOnly(comparison, request.CompareIndependentPath);
                var baselineHeader = await _imgcValidator.ReadHeaderAsync(
                    comparison,
                    cancellationToken);
                baseline = new ImgcBaselineDescriptor(baselineHeader);
            }
            catch (Exception exception)
            {
                diagnostics.Add(UseCaseDiagnostics.Map(exception, Operation));
            }
        }

        var textureAsset = FindTextureAsset(assets, textureIdentity);
        if (textureAsset is null)
        {
            diagnostics.Add(UseCaseDiagnostics.Map(
                new FileNotFoundException(
                    $"The IMGC texture '{textureIdentity.CanonicalName}' is not present in the workspace."),
                Operation));
            return;
        }

        try
        {
            await using var source = await textureAsset.OpenReadAsync(cancellationToken);
            EnsureReadOnly(source, textureAsset.Uri);
            IReadOnlyList<CellCoordinate> cells = requestedCell is null
                ? Array.Empty<CellCoordinate>()
                : [requestedCell.Value];
            var inspection = await _imgcValidator.InspectAsync(
                source,
                textureAsset.Uri,
                cells,
                baseline,
                cancellationToken);
            diagnostics.AddRange(inspection.Diagnostics);
        }
        catch (Exception exception)
        {
            diagnostics.Add(UseCaseDiagnostics.Map(exception, Operation));
        }
    }

    private async Task<IReadOnlyList<UiLayoutReference>> QueryLayoutsAsync(
        TextureIdentity textureIdentity,
        CellCoordinate? requestedCell,
        List<Diagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        foreach (var queryId in textureIdentity.QueryIds)
        {
            var result = await QueryXrefAsync(
                new XrefQuery(queryId, FaceIconCellDomain),
                diagnostics,
                cancellationToken);
            var layouts = ReadLayouts(result, diagnostics);
            if (layouts.Count == 0)
            {
                continue;
            }

            return layouts
                .Where(layout => MatchesTexture(layout, textureIdentity))
                .Where(layout => requestedCell is null || layout.CellCoordinate == requestedCell.Value)
                .ToArray();
        }

        return [];
    }

    private IReadOnlyList<UiLayoutReference> ReadLayouts(
        XrefQueryResult result,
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
                    !string.Equals(textureNode.Kind, FaceIconCellDomain, StringComparison.Ordinal))
                {
                    throw new InvalidDataException(
                        "A ReferencesTexture edge does not connect UiLayout to FaceIconCell.");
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
                diagnostics.Add(MapMetadataFailure(exception));
            }
        }

        return layouts;
    }

    private async Task<IReadOnlyList<XrefNode>> QueryControllingScriptsAsync(
        IReadOnlyList<UiLayoutReference> layouts,
        List<Diagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        var scripts = new Dictionary<string, XrefNode>(StringComparer.Ordinal);
        foreach (var layoutUri in layouts
                     .Select(layout => layout.LayoutUri)
                     .Distinct(StringComparer.Ordinal)
                     .OrderBy(uri => uri, StringComparer.Ordinal))
        {
            var result = await QueryXrefAsync(
                new XrefQuery(layoutUri, UiLayoutDomain),
                diagnostics,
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
            var result = await QueryXrefAsync(
                new XrefQuery(script.DomainKey, XqScriptDomain),
                diagnostics,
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
                    diagnostics.Add(MapMetadataFailure(exception));
                }
            }
        }

        return calls.Values.ToArray();
    }

    private async Task AnalyzeScriptsAsync(
        IReadOnlyList<XrefNode> scripts,
        IReadOnlyList<UiTraceAsset> assets,
        SchemaRegistry schema,
        List<Diagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        foreach (var scriptUri in scripts
                     .Select(script => script.SourceUri)
                     .Distinct(StringComparer.Ordinal)
                     .OrderBy(uri => uri, StringComparer.Ordinal))
        {
            var asset = FindScriptAsset(assets, scriptUri);
            if (asset is null)
            {
                diagnostics.Add(UseCaseDiagnostics.Map(
                    new FileNotFoundException(
                        $"The XQ script '{scriptUri}' is not present in the workspace."),
                    Operation));
                continue;
            }

            try
            {
                await using var source = await asset.OpenReadAsync(cancellationToken);
                EnsureReadOnly(source, asset.Uri);
                var analysis = await _xqAnalyzer.AnalyzeAsync(
                    source,
                    scriptUri,
                    schema,
                    cancellationToken);
                diagnostics.AddRange(analysis.Warnings);
            }
            catch (Exception exception)
            {
                diagnostics.Add(UseCaseDiagnostics.Map(exception, Operation));
            }
        }
    }

    private async Task<XrefQueryResult> QueryXrefAsync(
        XrefQuery query,
        List<Diagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _xrefQuery.QueryAsync(query, cancellationToken);
        }
        catch (Exception exception)
        {
            diagnostics.Add(UseCaseDiagnostics.Map(exception, Operation));
            return new XrefQueryResult(
                [],
                [],
                new Dictionary<string, string>(StringComparer.Ordinal));
        }
    }

    private static TextureIdentity ResolveTextureIdentity(
        SchemaRegistry schema,
        string requestedTextureName)
    {
        var requested = requestedTextureName.Trim();
        var canonicalName = requested;
        var crc32Values = new HashSet<uint>();
        if (TryParseCrc32(requested, out var requestedCrc32))
        {
            crc32Values.Add(requestedCrc32);
            canonicalName = schema.ResolveCrc32Name(requestedCrc32) ?? FormatCrc32(requestedCrc32);
        }

        foreach (var item in schema.Crc32Names)
        {
            if (string.Equals(item.Value, canonicalName, StringComparison.Ordinal) ||
                string.Equals(item.Value, requested, StringComparison.Ordinal))
            {
                crc32Values.Add(item.Key.Value);
            }
        }

        var queryIds = new List<string> { canonicalName };
        if (!string.Equals(canonicalName, requested, StringComparison.Ordinal))
        {
            queryIds.Add(requested);
        }

        foreach (var item in schema.Crc32Names
                     .Where(item => crc32Values.Contains(item.Key.Value))
                     .OrderBy(item => item.Value, StringComparer.Ordinal))
        {
            queryIds.Add(item.Value);
        }

        queryIds.AddRange(crc32Values
            .OrderBy(value => value)
            .Select(FormatCrc32));
        return new TextureIdentity(
            canonicalName,
            queryIds.Distinct(StringComparer.Ordinal).ToArray(),
            crc32Values);
    }

    private static bool MatchesTexture(
        UiLayoutReference layout,
        TextureIdentity textureIdentity) =>
        textureIdentity.QueryIds.Contains(layout.TextureName, StringComparer.Ordinal) ||
        textureIdentity.Crc32Values.Contains(layout.TextureCrc32.Value);

    private static UiTraceAsset? FindTextureAsset(
        IReadOnlyList<UiTraceAsset> assets,
        TextureIdentity textureIdentity) =>
        assets
            .Where(asset => asset.Kind == UiTraceAssetKind.Imgc)
            .OrderBy(asset => asset.Uri, StringComparer.Ordinal)
            .FirstOrDefault(asset => textureIdentity.QueryIds.Contains(
                GetFileName(asset.VirtualPath),
                StringComparer.Ordinal));

    private static UiTraceAsset? FindScriptAsset(
        IReadOnlyList<UiTraceAsset> assets,
        string sourceUri)
    {
        var candidates = assets
            .Where(asset => asset.Kind == UiTraceAssetKind.Xq)
            .OrderBy(asset => asset.Uri, StringComparer.Ordinal)
            .ToArray();
        var exact = candidates.FirstOrDefault(asset =>
            string.Equals(asset.Uri, sourceUri, StringComparison.Ordinal));
        if (exact is not null)
        {
            return exact;
        }

        var suffixMatches = candidates
            .Where(asset => sourceUri.EndsWith(
                "/" + asset.VirtualPath.Replace('\\', '/'),
                StringComparison.Ordinal))
            .ToArray();
        if (suffixMatches.Length == 1)
        {
            return suffixMatches[0];
        }

        var fileName = GetFileName(sourceUri);
        var fileNameMatches = candidates
            .Where(asset => string.Equals(
                GetFileName(asset.VirtualPath),
                fileName,
                StringComparison.Ordinal))
            .ToArray();
        return fileNameMatches.Length == 1 ? fileNameMatches[0] : null;
    }

    private static string GetFileName(string path)
    {
        var normalized = path.Replace('\\', '/');
        var separator = normalized.LastIndexOf('/');
        return separator < 0 ? normalized : normalized[(separator + 1)..];
    }

    private static void EnsureReadOnly(Stream source, string location)
    {
        if (source.CanWrite)
        {
            throw new InvalidOperationException(
                $"The source stream '{location}' must be opened read-only.");
        }
    }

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

    private static string FormatCrc32(uint crc32) =>
        string.Create(CultureInfo.InvariantCulture, $"0x{crc32:X8}");

    private static bool IsMetadataFailure(Exception exception) =>
        exception is JsonException or InvalidDataException or InvalidOperationException or
            ArgumentException or OverflowException;

    private static Diagnostic MapMetadataFailure(Exception exception) =>
        UseCaseDiagnostics.Map(
            exception as InvalidDataException ?? new InvalidDataException(exception.Message, exception),
            Operation);

    private static UiTraceResult CreateResult(
        UiTraceRequest request,
        CellCoordinate? requestedCell,
        IEnumerable<UiLayoutReference> layouts,
        IEnumerable<XqCallReference> scriptCalls,
        IEnumerable<Diagnostic> diagnostics) =>
        new(
            request.TextureName,
            requestedCell,
            layouts,
            scriptCalls,
            diagnostics);

    private sealed record TextureIdentity(
        string CanonicalName,
        IReadOnlyList<string> QueryIds,
        IReadOnlySet<uint> Crc32Values);
}

public enum UiTraceAssetKind
{
    Anmc,
    Imgc,
    Xq,
}

public sealed record UiTraceAsset
{
    public UiTraceAsset(
        UiTraceAssetKind kind,
        string uri,
        string virtualPath,
        Func<CancellationToken, Task<Stream>> openReadAsync)
    {
        if (!Enum.IsDefined(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(uri);
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);
        ArgumentNullException.ThrowIfNull(openReadAsync);

        Kind = kind;
        Uri = uri;
        VirtualPath = virtualPath;
        OpenReadAsync = openReadAsync;
    }

    public UiTraceAssetKind Kind { get; }

    public string Uri { get; }

    public string VirtualPath { get; }

    public Func<CancellationToken, Task<Stream>> OpenReadAsync { get; }
}

public interface IUiTraceAssetSource
{
    Task<IReadOnlyList<UiTraceAsset>> GetAssetsAsync(
        WorkspaceContext workspace,
        CancellationToken cancellationToken);

    Task<Stream> OpenComparisonAsync(
        string comparisonPath,
        CancellationToken cancellationToken);
}

public interface IUiTraceAnmcExtractor
{
    Task<AnmcInspectionResult> InspectAsync(
        Stream source,
        SchemaRegistry schemaRegistry,
        string layoutUri,
        CancellationToken cancellationToken);
}

public interface IUiTraceImgcValidator
{
    Task<ImgcInspectionResult> InspectAsync(
        Stream source,
        string virtualUri,
        IReadOnlyList<CellCoordinate> cells,
        ImgcBaselineDescriptor? baseline,
        CancellationToken cancellationToken);

    Task<ImgcHeader> ReadHeaderAsync(
        Stream source,
        CancellationToken cancellationToken);
}

public interface IUiTraceXqAnalyzer
{
    Task<XtractQueryResult> AnalyzeAsync(
        Stream source,
        string scriptUri,
        SchemaRegistry schemaRegistry,
        CancellationToken cancellationToken);
}

public sealed class AnmcUiTraceExtractor : IUiTraceAnmcExtractor
{
    private readonly AnmcUiInspector _inspector = new();

    public Task<AnmcInspectionResult> InspectAsync(
        Stream source,
        SchemaRegistry schemaRegistry,
        string layoutUri,
        CancellationToken cancellationToken) =>
        _inspector.InspectAsync(source, schemaRegistry, layoutUri, cancellationToken);
}

public sealed class ImgcUiTraceValidator : IUiTraceImgcValidator
{
    private readonly ImgcAtlasChecker _checker = new();

    public Task<ImgcInspectionResult> InspectAsync(
        Stream source,
        string virtualUri,
        IReadOnlyList<CellCoordinate> cells,
        ImgcBaselineDescriptor? baseline,
        CancellationToken cancellationToken) =>
        _checker.InspectAsync(source, virtualUri, cells, baseline, cancellationToken);

    public async Task<ImgcHeader> ReadHeaderAsync(
        Stream source,
        CancellationToken cancellationToken)
    {
        var inspection = await _checker.InspectAsync(
            source,
            "imgc://baseline",
            [],
            baseline: null,
            cancellationToken);
        return inspection.Header;
    }
}

public sealed class TemporaryFileXqScriptAnalyzer : IUiTraceXqAnalyzer
{
    private readonly string? _executablePath;
    private readonly IExternalProcessRunner _processRunner;
    private readonly TimeSpan _timeout;

    public TemporaryFileXqScriptAnalyzer(
        string? executablePath,
        TimeSpan timeout,
        IExternalProcessRunner? processRunner = null)
    {
        if (timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "The timeout must be positive.");
        }

        _executablePath = executablePath;
        _timeout = timeout;
        _processRunner = processRunner ?? new ExternalProcessRunner();
    }

    public async Task<XtractQueryResult> AnalyzeAsync(
        Stream source,
        string scriptUri,
        SchemaRegistry schemaRegistry,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(scriptUri);
        ArgumentNullException.ThrowIfNull(schemaRegistry);
        if (string.IsNullOrWhiteSpace(_executablePath))
        {
            throw new InvalidOperationException(
                "The workspace profile does not configure externalTools.xtractQueryExe.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        var temporaryPath = Path.Combine(
            Path.GetTempPath(),
            string.Concat("arcprobe-ui-trace-", Guid.NewGuid().ToString("N"), ".xq"));
        try
        {
            await using (var target = new FileStream(
                             temporaryPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             bufferSize: 4096,
                             FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await source.CopyToAsync(target, cancellationToken);
            }

            var mappings = new MethodMappingStore(schemaRegistry.MethodMappings);
            var adapter = new XqCliAdapter(
                _executablePath,
                _processRunner,
                _timeout,
                XqCliAdapter.DefaultMaxCapturedBytes,
                mappings);
            return await adapter.DecompileAsync(temporaryPath, cancellationToken);
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }
}

public sealed class WorkspaceArchiveUiTraceAssetSource : IUiTraceAssetSource
{
    public async Task<IReadOnlyList<UiTraceAsset>> GetAssetsAsync(
        WorkspaceContext workspace,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var assets = new List<UiTraceAsset>();
        var archivePaths = new[]
            {
                workspace.Profile.Paths.VanillaFaPath,
                workspace.Profile.Paths.ModFaPath,
            }
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => path!)
            .Distinct(StringComparer.Ordinal);
        foreach (var archivePath in archivePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var bytes = await File.ReadAllBytesAsync(archivePath, cancellationToken);
            var isXpck = bytes.Length >= 4 && bytes.AsSpan(0, 4).SequenceEqual("XPCK"u8);
            IArchiveDirectory directory = isXpck
                ? new XpckVfsReader(bytes)
                : new Arc0VfsReader(bytes);
            var scheme = isXpck ? "xpck" : "arc0";
            var archiveName = Path.GetFileName(archivePath);
            foreach (var virtualPath in directory.VirtualPaths)
            {
                var kind = GetAssetKind(virtualPath);
                if (kind is null)
                {
                    continue;
                }

                var uri = string.Concat(scheme, "://", archiveName, "/", virtualPath);
                assets.Add(new UiTraceAsset(
                    kind.Value,
                    uri,
                    virtualPath,
                    token => directory.OpenReadAsync(virtualPath, token)));
            }
        }

        return assets
            .OrderBy(asset => asset.Uri, StringComparer.Ordinal)
            .ToArray();
    }

    public Task<Stream> OpenComparisonAsync(
        string comparisonPath,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(comparisonPath);
        cancellationToken.ThrowIfCancellationRequested();
        Stream stream = new FileStream(
            comparisonPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Task.FromResult(stream);
    }

    private static UiTraceAssetKind? GetAssetKind(string virtualPath)
    {
        var extension = Path.GetExtension(virtualPath);
        if (string.Equals(extension, ".xa", StringComparison.OrdinalIgnoreCase))
        {
            return UiTraceAssetKind.Anmc;
        }

        if (string.Equals(extension, ".xi", StringComparison.OrdinalIgnoreCase))
        {
            return UiTraceAssetKind.Imgc;
        }

        return string.Equals(extension, ".xq", StringComparison.OrdinalIgnoreCase)
            ? UiTraceAssetKind.Xq
            : null;
    }
}
