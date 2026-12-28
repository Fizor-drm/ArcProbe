using ArcProbe.Adapters.Processes;
using ArcProbe.Adapters.XtractQuery;
using ArcProbe.Domain.Schema;
using ArcProbe.Domain.Ui;
using ArcProbe.Domain.Workspace;
using ArcProbe.Inspectors.Anmc;
using ArcProbe.Inspectors.Imgc;
using ArcProbe.Vfs.Archives;

namespace ArcProbe.Application.UseCases;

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
