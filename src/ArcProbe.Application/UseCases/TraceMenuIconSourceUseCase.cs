using System.Globalization;
using ArcProbe.Application.Requests;
using ArcProbe.Domain.Contracts;
using ArcProbe.Domain.Diagnostics;
using ArcProbe.Domain.Identifiers;
using ArcProbe.Domain.Schema;
using ArcProbe.Domain.Ui;
using ArcProbe.Domain.Xref;
using ArcProbe.Inspectors.Imgc;
using ArcProbe.Xref.Queries;

namespace ArcProbe.Application.UseCases;

public sealed class TraceMenuIconSourceUseCase
{
    public const string MissingTextureCode = "L5-UI-TRACE-001";

    private const string Operation = "UI icon trace";

    private readonly IWorkspaceLoader _workspaceLoader;
    private readonly IUiTraceAssetSource _assetSource;
    private readonly IUiTraceAnmcExtractor _anmcExtractor;
    private readonly IUiTraceImgcValidator _imgcValidator;
    private readonly IUiTraceXqAnalyzer _xqAnalyzer;
    private readonly IUiTraceXrefQuery _xrefQuery;

    public TraceMenuIconSourceUseCase(
        IWorkspaceLoader workspaceLoader,
        IUiTraceAssetSource assetSource,
        IUiTraceAnmcExtractor anmcExtractor,
        IUiTraceImgcValidator imgcValidator,
        IUiTraceXqAnalyzer xqAnalyzer,
        IUiTraceXrefQuery xrefQuery)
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

            UiTraceXrefResult traceResult;
            try
            {
                traceResult = await _xrefQuery.QueryAsync(
                    new UiTraceXrefQuery(textureIdentity.QueryIds, requestedCell),
                    cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                diagnostics.Add(UseCaseDiagnostics.Map(exception, Operation));
                return CreateResult(request, requestedCell, [], [], diagnostics);
            }

            diagnostics.AddRange(traceResult.Diagnostics);
            if (traceResult.Layouts.Count == 0)
            {
                return CreateResult(request, requestedCell, [], [], diagnostics);
            }

            await AnalyzeScriptsAsync(
                traceResult.ScriptUris,
                assets,
                schema,
                diagnostics,
                cancellationToken);
            return CreateResult(
                request,
                requestedCell,
                traceResult.Layouts,
                traceResult.ScriptCalls,
                diagnostics);
        }
        catch (OperationCanceledException)
        {
            throw;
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
            try
            {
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
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                diagnostics.Add(UseCaseDiagnostics.Map(exception, Operation));
            }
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
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                diagnostics.Add(UseCaseDiagnostics.Map(exception, Operation));
            }
        }

        var textureAsset = FindTextureAsset(assets, textureIdentity);
        if (textureAsset is null)
        {
            diagnostics.Add(new Diagnostic(
                MissingTextureCode,
                DiagnosticSeverity.Error,
                $"texture:{textureIdentity.CanonicalName}",
                "The requested IMGC texture is present in the workspace",
                $"The IMGC texture '{textureIdentity.CanonicalName}' is not present in the workspace.",
                "Check the texture name and refresh the workspace UI assets before retrying."));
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
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            diagnostics.Add(UseCaseDiagnostics.Map(exception, Operation));
        }
    }

    private async Task AnalyzeScriptsAsync(
        IReadOnlyList<string> scriptUris,
        IReadOnlyList<UiTraceAsset> assets,
        SchemaRegistry schema,
        List<Diagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        foreach (var scriptUri in scriptUris
                     .Distinct(StringComparer.Ordinal)
                     .OrderBy(uri => uri, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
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
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                diagnostics.Add(UseCaseDiagnostics.Map(exception, Operation));
            }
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
