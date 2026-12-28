using System.Text.Json;
using ArcProbe.Adapters.Processes;
using ArcProbe.Adapters.XtractQuery;
using ArcProbe.Application.Requests;
using ArcProbe.Application.UseCases;
using ArcProbe.Domain.Contracts;
using ArcProbe.Domain.Diagnostics;
using ArcProbe.Domain.Identifiers;
using ArcProbe.Domain.Schema;
using ArcProbe.Domain.Ui;
using ArcProbe.Domain.Workspace;
using ArcProbe.Domain.Xref;
using ArcProbe.Inspectors.Anmc;
using ArcProbe.Inspectors.Imgc;
using ArcProbe.Xref.Queries;

namespace ArcProbe.Application.Tests.UseCases;

public sealed class TraceMenuIconSourceUseCaseTests
{
    private const uint TextureCrc32 = 0x1234ABCD;
    private const string TextureName = "synthetic_texture.xi";
    private const string LayoutUri = "synthetic://ui/menu.xa";
    private const string ScriptUri = "synthetic://scripts/menu.xq";

    [Fact]
    public async Task ExecutePassesExplicitCellAndUsesTypedXrefResult()
    {
        await using var context = await TraceTestContext.CreateAsync();
        var requestedCell = new CellCoordinate(3, 4);
        var assets = new FakeAssetSource(context.Workspace)
            .Add(UiTraceAssetKind.Anmc, LayoutUri, "ui/menu.xa", [0x01])
            .Add(UiTraceAssetKind.Imgc, "synthetic://atlas/" + TextureName, TextureName, [0x02])
            .Add(UiTraceAssetKind.Xq, ScriptUri, "scripts/menu.xq", [0x03]);
        var anmcDiagnostic = Diagnostic("ANMC-TEST", DiagnosticSeverity.Warning);
        var imgcDiagnostic = Diagnostic("IMGC-TEST", DiagnosticSeverity.Info);
        var xqDiagnostic = Diagnostic("XQ-TEST", DiagnosticSeverity.Warning);
        var anmc = new FakeAnmcExtractor(
            [Layout(TextureCrc32, TextureName, requestedCell.X, requestedCell.Y)],
            [anmcDiagnostic]);
        var imgc = new FakeImgcValidator([imgcDiagnostic]);
        var xq = new FakeXqAnalyzer([xqDiagnostic]);
        var xref = new FakeXrefQuery(CreateTraceResult());
        var useCase = CreateUseCase(context, assets, anmc, imgc, xq, xref);
        var request = new UiTraceRequest(
            context.ProfilePath,
            TextureName,
            requestedCell.X,
            requestedCell.Y);

        var result = await useCase.ExecuteAsync(request, CancellationToken.None);

        var layout = Assert.Single(result.Layouts);
        Assert.Equal(LayoutUri, layout.LayoutUri);
        Assert.Equal(TextureName, layout.TextureName);
        Assert.Equal(requestedCell, layout.CellCoordinate);
        var call = Assert.Single(result.ScriptCalls);
        Assert.Equal(ScriptUri, call.ScriptUri);
        Assert.Equal("OpenMenu", call.Caller);
        Assert.Equal("DrawIcon", call.Callee);
        Assert.Equal(["slot", "cell"], call.Arguments);
        Assert.Equal(12, call.SourceLine);
        Assert.Equal([requestedCell], Assert.Single(imgc.Inspections).Cells);
        Assert.True(anmc.SourceWasReadOnly);
        Assert.True(imgc.SourceWasReadOnly);
        Assert.True(xq.SourceWasReadOnly);
        Assert.Equal([
            anmcDiagnostic,
            imgcDiagnostic,
            xqDiagnostic,
        ], result.Diagnostics);
        var query = Assert.Single(xref.Queries);
        Assert.Equal([TextureName, "0x1234ABCD"], query.TextureKeys);
        Assert.Equal(requestedCell, query.RequestedCell);
    }

    [Fact]
    public async Task ExecuteReturnsEmptyDeterministicResultWhenNoLayoutReferencesTexture()
    {
        await using var context = await TraceTestContext.CreateAsync();
        var assets = new FakeAssetSource(context.Workspace)
            .Add(UiTraceAssetKind.Anmc, LayoutUri, "ui/menu.xa", [0x01]);
        var anmc = new FakeAnmcExtractor(
            [Layout(0xDEADBEEF, "other_texture.xi", 0, 0)],
            []);
        var imgc = new FakeImgcValidator([]);
        var xq = new FakeXqAnalyzer([]);
        var xref = new FakeXrefQuery(new UiTraceXrefResult([], [], [], []));
        var useCase = CreateUseCase(context, assets, anmc, imgc, xq, xref);
        var request = new UiTraceRequest(context.ProfilePath, TextureName);

        var first = await useCase.ExecuteAsync(request, CancellationToken.None);
        var second = await useCase.ExecuteAsync(request, CancellationToken.None);

        Assert.Empty(first.Layouts);
        Assert.Empty(first.ScriptCalls);
        Assert.Empty(first.Diagnostics);
        Assert.Equal(JsonSerializer.Serialize(first), JsonSerializer.Serialize(second));
        Assert.Empty(imgc.Inspections);
        Assert.Empty(xq.ScriptUris);
        Assert.Empty(xref.Queries);
    }

    [Fact]
    public async Task ExecuteUsesProductionXqSeamAndDeletesTimedOutTemporaryFile()
    {
        await using var context = await TraceTestContext.CreateAsync();
        var assets = new FakeAssetSource(context.Workspace)
            .Add(UiTraceAssetKind.Anmc, LayoutUri, "ui/menu.xa", [0x01])
            .Add(UiTraceAssetKind.Imgc, "synthetic://atlas/" + TextureName, TextureName, [0x02])
            .Add(UiTraceAssetKind.Xq, ScriptUri, "scripts/menu.xq", [0x03]);
        var runner = new TimedOutProcessRunner();
        var xq = new TemporaryFileXqScriptAnalyzer(
            "synthetic-xtractquery.exe",
            TimeSpan.FromSeconds(1),
            runner);
        var useCase = CreateUseCase(
            context,
            assets,
            new FakeAnmcExtractor([Layout(TextureCrc32, TextureName, 0, 0)], []),
            new FakeImgcValidator([]),
            xq,
            new FakeXrefQuery(CreateTraceResult()));

        var result = await useCase.ExecuteAsync(
            new UiTraceRequest(context.ProfilePath, TextureName),
            CancellationToken.None);

        Assert.Single(result.Layouts);
        Assert.Single(result.ScriptCalls);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(UseCaseDiagnostics.EnvironmentErrorCode, diagnostic.Code);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains("timed out", diagnostic.Actual, StringComparison.OrdinalIgnoreCase);
        var specification = Assert.Single(runner.Specifications);
        Assert.Equal("synthetic-xtractquery.exe", specification.ExecutablePath);
        Assert.Equal(["-o", "e", "-f", runner.TemporaryPath!], specification.Arguments);
        Assert.Equal([0x03], runner.TemporaryBytes);
        Assert.False(File.Exists(runner.TemporaryPath));
    }

    [Fact]
    public async Task ExecuteUsesComparisonPathOnlyToBuildImgcBaselineDescriptor()
    {
        await using var context = await TraceTestContext.CreateAsync();
        var comparisonPath = "independent/baseline.xi";
        var assets = new FakeAssetSource(context.Workspace)
            .Add(UiTraceAssetKind.Anmc, LayoutUri, "ui/menu.xa", [0x01])
            .Add(UiTraceAssetKind.Imgc, "synthetic://atlas/" + TextureName, TextureName, [0x02])
            .Add(UiTraceAssetKind.Xq, ScriptUri, "scripts/menu.xq", [0x03])
            .AddComparison(comparisonPath, [0x09]);
        var baselineHeader = Header(width: 64, height: 64, tileWidth: 16, tileHeight: 16);
        var imgc = new FakeImgcValidator([], baselineHeader);
        var useCase = CreateUseCase(
            context,
            assets,
            new FakeAnmcExtractor([Layout(TextureCrc32, TextureName, 3, 4)], []),
            imgc,
            new FakeXqAnalyzer([]),
            new FakeXrefQuery(CreateTraceResult()));

        var result = await useCase.ExecuteAsync(
            new UiTraceRequest(
                context.ProfilePath,
                TextureName,
                CellX: 3,
                CellY: 4,
                CompareIndependentPath: comparisonPath),
            CancellationToken.None);

        Assert.Single(result.Layouts);
        Assert.Equal([comparisonPath], assets.ComparisonPaths);
        var inspection = Assert.Single(imgc.Inspections);
        Assert.Equal(new CellCoordinate(3, 4), Assert.Single(inspection.Cells));
        Assert.Equal(new ImgcBaselineDescriptor(baselineHeader), inspection.Baseline);
        Assert.Equal(1, imgc.HeaderReadCount);
        Assert.DoesNotContain(assets.Assets, asset => asset.Uri == comparisonPath);
    }

    [Fact]
    public async Task ExecuteAggregatesAnmcFailureAndContinuesWithOtherLayouts()
    {
        await using var context = await TraceTestContext.CreateAsync();
        const string failedLayoutUri = "synthetic://ui/a-broken.xa";
        const string successfulLayoutUri = "synthetic://ui/z-good.xa";
        var assets = new FakeAssetSource(context.Workspace)
            .Add(UiTraceAssetKind.Anmc, failedLayoutUri, "ui/a-broken.xa", [0x01])
            .Add(UiTraceAssetKind.Anmc, successfulLayoutUri, "ui/z-good.xa", [0x04])
            .Add(UiTraceAssetKind.Imgc, "synthetic://atlas/" + TextureName, TextureName, [0x02]);
        var goodLayout = Layout(
            TextureCrc32,
            TextureName,
            3,
            4,
            successfulLayoutUri);
        var anmc = new FakeAnmcExtractor((layoutUri, _) =>
        {
            if (layoutUri == failedLayoutUri)
            {
                throw new InvalidDataException("Synthetic malformed ANMC layout.");
            }

            return new AnmcInspectionResult([goodLayout], [], []);
        });
        var imgc = new FakeImgcValidator([]);
        var xref = new FakeXrefQuery(CreateTraceResult(
            layouts: [goodLayout],
            scriptUris: [],
            scriptCalls: []));
        var useCase = CreateUseCase(
            context,
            assets,
            anmc,
            imgc,
            new FakeXqAnalyzer([]),
            xref);

        var result = await useCase.ExecuteAsync(
            new UiTraceRequest(context.ProfilePath, TextureName, CellX: 3, CellY: 4),
            CancellationToken.None);

        Assert.Equal(successfulLayoutUri, Assert.Single(result.Layouts).LayoutUri);
        Assert.Single(imgc.Inspections);
        Assert.Single(xref.Queries);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(UseCaseDiagnostics.EnvironmentErrorCode, diagnostic.Code);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains("Synthetic malformed ANMC layout.", diagnostic.Actual, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecutePropagatesImgcCancellationBeforeQueryingXref()
    {
        await using var context = await TraceTestContext.CreateAsync();
        var assets = new FakeAssetSource(context.Workspace)
            .Add(UiTraceAssetKind.Anmc, LayoutUri, "ui/menu.xa", [0x01])
            .Add(UiTraceAssetKind.Imgc, "synthetic://atlas/" + TextureName, TextureName, [0x02]);
        var xref = new FakeXrefQuery(CreateTraceResult());
        var useCase = CreateUseCase(
            context,
            assets,
            new FakeAnmcExtractor([Layout(TextureCrc32, TextureName, 3, 4)], []),
            new FakeImgcValidator([], failure: new OperationCanceledException("Synthetic IMGC cancellation.")),
            new FakeXqAnalyzer([]),
            xref);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => useCase.ExecuteAsync(
            new UiTraceRequest(context.ProfilePath, TextureName, CellX: 3, CellY: 4),
            CancellationToken.None));

        Assert.Empty(xref.Queries);
    }

    [Fact]
    public async Task ExecutePropagatesXqCancellationWithoutAnalyzingLaterScripts()
    {
        await using var context = await TraceTestContext.CreateAsync();
        const string firstScript = "synthetic://scripts/a.xq";
        const string secondScript = "synthetic://scripts/z.xq";
        var assets = new FakeAssetSource(context.Workspace)
            .Add(UiTraceAssetKind.Anmc, LayoutUri, "ui/menu.xa", [0x01])
            .Add(UiTraceAssetKind.Imgc, "synthetic://atlas/" + TextureName, TextureName, [0x02])
            .Add(UiTraceAssetKind.Xq, firstScript, "scripts/a.xq", [0x03])
            .Add(UiTraceAssetKind.Xq, secondScript, "scripts/z.xq", [0x04]);
        var xq = new FakeXqAnalyzer(
            [],
            new OperationCanceledException("Synthetic XQ cancellation."));
        var useCase = CreateUseCase(
            context,
            assets,
            new FakeAnmcExtractor([Layout(TextureCrc32, TextureName, 0, 0)], []),
            new FakeImgcValidator([]),
            xq,
            new FakeXrefQuery(CreateTraceResult(scriptUris: [firstScript, secondScript])));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => useCase.ExecuteAsync(
            new UiTraceRequest(context.ProfilePath, TextureName),
            CancellationToken.None));

        Assert.Equal([firstScript], xq.ScriptUris);
    }

    [Fact]
    public async Task ExecutePropagatesTypedXrefCancellationWithoutAnalyzingScripts()
    {
        await using var context = await TraceTestContext.CreateAsync();
        var assets = new FakeAssetSource(context.Workspace)
            .Add(UiTraceAssetKind.Anmc, LayoutUri, "ui/menu.xa", [0x01])
            .Add(UiTraceAssetKind.Imgc, "synthetic://atlas/" + TextureName, TextureName, [0x02])
            .Add(UiTraceAssetKind.Xq, ScriptUri, "scripts/menu.xq", [0x03]);
        var xq = new FakeXqAnalyzer([]);
        var useCase = CreateUseCase(
            context,
            assets,
            new FakeAnmcExtractor([Layout(TextureCrc32, TextureName, 0, 0)], []),
            new FakeImgcValidator([]),
            xq,
            new FakeXrefQuery(
                CreateTraceResult(),
                new OperationCanceledException("Synthetic typed xref cancellation.")));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => useCase.ExecuteAsync(
            new UiTraceRequest(context.ProfilePath, TextureName),
            CancellationToken.None));

        Assert.Empty(xq.ScriptUris);
    }

    [Theory]
    [InlineData(1, null)]
    [InlineData(null, 1)]
    public async Task ExecuteRejectsPartialCellPair(int? cellX, int? cellY)
    {
        await using var context = await TraceTestContext.CreateAsync();
        var useCase = CreateUseCase(
            context,
            new FakeAssetSource(context.Workspace),
            new FakeAnmcExtractor([], []),
            new FakeImgcValidator([]),
            new FakeXqAnalyzer([]),
            new FakeXrefQuery(new UiTraceXrefResult([], [], [], [])));

        await Assert.ThrowsAsync<ArgumentException>(() => useCase.ExecuteAsync(
            new UiTraceRequest(context.ProfilePath, TextureName, cellX, cellY),
            CancellationToken.None));
    }

    private static TraceMenuIconSourceUseCase CreateUseCase(
        TraceTestContext context,
        IUiTraceAssetSource assets,
        IUiTraceAnmcExtractor anmc,
        IUiTraceImgcValidator imgc,
        IUiTraceXqAnalyzer xq,
        IUiTraceXrefQuery xref) =>
        new(
            new FixtureWorkspaceLoader(context.Workspace),
            assets,
            anmc,
            imgc,
            xq,
            xref);

    private static UiTraceXrefResult CreateTraceResult(
        IReadOnlyList<UiLayoutReference>? layouts = null,
        IReadOnlyList<string>? scriptUris = null,
        IReadOnlyList<XqCallReference>? scriptCalls = null) =>
        new(
            layouts ?? [Layout(TextureCrc32, TextureName, 3, 4)],
            scriptUris ?? [ScriptUri],
            scriptCalls ??
            [
                new XqCallReference(
                    ScriptUri,
                    "sub100",
                    "OpenMenu",
                    "sub200",
                    "DrawIcon",
                    sourceLine: 12,
                    arguments: ["slot", "cell"]),
            ],
            []);

    private static UiLayoutReference Layout(
        uint crc32,
        string textureName,
        int cellX,
        int cellY,
        string layoutUri = LayoutUri) =>
        new(
            layoutUri,
            Crc32Id.FromUInt32(crc32),
            textureName,
            new UvRectangle(0.25f, 0.5f, 0.5f, 0.75f),
            new CellCoordinate(cellX, cellY),
            slotIndex: 2);

    private static ImgcHeader Header(int width, int height, int tileWidth, int tileHeight) =>
        new(width, height, tileWidth, tileHeight, ImgcPixelFormat.Rgba8888, ImgcCompression.None);

    private static Diagnostic Diagnostic(string code, DiagnosticSeverity severity) =>
        new(code, severity, "synthetic://fixture", "expected", "actual", "remediation");

    private sealed class TraceTestContext : IAsyncDisposable
    {
        private TraceTestContext(string directory, string profilePath, WorkspaceContext workspace)
        {
            Directory = directory;
            ProfilePath = profilePath;
            Workspace = workspace;
        }

        public string Directory { get; }

        public string ProfilePath { get; }

        public WorkspaceContext Workspace { get; }

        public static async Task<TraceTestContext> CreateAsync()
        {
            var directory = System.IO.Directory.CreateTempSubdirectory("arcprobe-ui-trace-app-").FullName;
            var schemaDirectory = Path.Combine(directory, "schema");
            System.IO.Directory.CreateDirectory(schemaDirectory);
            await File.WriteAllTextAsync(
                Path.Combine(schemaDirectory, "crc32.json"),
                $$"""{"0x{{TextureCrc32:X8}}":"{{TextureName}}"}""");
            await File.WriteAllTextAsync(
                Path.Combine(schemaDirectory, "methodMapping.json"),
                "{}");
            await File.WriteAllTextAsync(
                Path.Combine(schemaDirectory, "symbols.csv"),
                "Address,Name\n0x08001000,SyntheticSymbol\n");

            var profile = new WorkspaceProfile(
                "synthetic",
                ["0004000000000000"],
                new WorkspacePaths(
                    Path.Combine(directory, "vanilla.fa"),
                    Path.Combine(directory, "code.bin"),
                    Path.Combine(directory, "code.exheader"),
                    null,
                    null,
                    Path.Combine(directory, "cache"),
                    schemaDirectory),
                new ExternalToolPaths(null, null, null, null),
                new GdbStubSettings("127.0.0.1", 2345, 30));
            var workspace = new WorkspaceContext(
                profile,
                new Dictionary<string, string> { ["profile"] = "synthetic-sha256" });
            return new TraceTestContext(directory, Path.Combine(directory, "profile.json"), workspace);
        }

        public ValueTask DisposeAsync()
        {
            if (System.IO.Directory.Exists(Directory))
            {
                System.IO.Directory.Delete(Directory, recursive: true);
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed class FixtureWorkspaceLoader(WorkspaceContext workspace) : IWorkspaceLoader
    {
        public Task<WorkspaceContext> LoadAsync(string profilePath, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(workspace);
        }
    }

    private sealed class FakeAssetSource : IUiTraceAssetSource
    {
        private readonly WorkspaceContext _workspace;
        private readonly Dictionary<string, byte[]> _comparisonFiles = new(StringComparer.Ordinal);

        public FakeAssetSource(WorkspaceContext workspace)
        {
            _workspace = workspace;
        }

        public List<UiTraceAsset> Assets { get; } = [];

        public List<string> ComparisonPaths { get; } = [];

        public FakeAssetSource Add(
            UiTraceAssetKind kind,
            string uri,
            string virtualPath,
            byte[] bytes)
        {
            Assets.Add(new UiTraceAsset(
                kind,
                uri,
                virtualPath,
                _ => Task.FromResult<Stream>(new MemoryStream(bytes, writable: false))));
            return this;
        }

        public FakeAssetSource AddComparison(string path, byte[] bytes)
        {
            _comparisonFiles.Add(path, bytes);
            return this;
        }

        public Task<IReadOnlyList<UiTraceAsset>> GetAssetsAsync(
            WorkspaceContext workspace,
            CancellationToken cancellationToken)
        {
            Assert.Same(_workspace, workspace);
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlyList<UiTraceAsset>>(Assets);
        }

        public Task<Stream> OpenComparisonAsync(string comparisonPath, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ComparisonPaths.Add(comparisonPath);
            return Task.FromResult<Stream>(
                new MemoryStream(_comparisonFiles[comparisonPath], writable: false));
        }
    }

    private sealed class FakeAnmcExtractor : IUiTraceAnmcExtractor
    {
        private readonly Func<string, SchemaRegistry, AnmcInspectionResult> _handler;

        public FakeAnmcExtractor(
            IReadOnlyList<UiLayoutReference> layouts,
            IReadOnlyList<Diagnostic> diagnostics)
            : this((_, _) => new AnmcInspectionResult(layouts, [], diagnostics))
        {
        }

        public FakeAnmcExtractor(Func<string, SchemaRegistry, AnmcInspectionResult> handler)
        {
            _handler = handler;
        }

        public bool SourceWasReadOnly { get; private set; } = true;

        public async Task<AnmcInspectionResult> InspectAsync(
            Stream source,
            SchemaRegistry schemaRegistry,
            string layoutUri,
            CancellationToken cancellationToken)
        {
            SourceWasReadOnly &= !source.CanWrite;
            await source.CopyToAsync(Stream.Null, cancellationToken);
            Assert.Equal(TextureName, schemaRegistry.ResolveCrc32Name(TextureCrc32));
            return _handler(layoutUri, schemaRegistry);
        }
    }

    private sealed class FakeImgcValidator : IUiTraceImgcValidator
    {
        private readonly IReadOnlyList<Diagnostic> _diagnostics;
        private readonly ImgcHeader? _header;
        private readonly Exception? _failure;

        public FakeImgcValidator(
            IReadOnlyList<Diagnostic> diagnostics,
            ImgcHeader? header = null,
            Exception? failure = null)
        {
            _diagnostics = diagnostics;
            _header = header;
            _failure = failure;
        }

        public List<ImgcInspection> Inspections { get; } = [];

        public int HeaderReadCount { get; private set; }

        public bool SourceWasReadOnly { get; private set; } = true;

        public async Task<ImgcInspectionResult> InspectAsync(
            Stream source,
            string virtualUri,
            IReadOnlyList<CellCoordinate> cells,
            ImgcBaselineDescriptor? baseline,
            CancellationToken cancellationToken)
        {
            SourceWasReadOnly &= !source.CanWrite;
            await source.CopyToAsync(Stream.Null, cancellationToken);
            if (_failure is not null)
            {
                throw _failure;
            }

            Inspections.Add(new ImgcInspection(cells.ToArray(), baseline));
            return new ImgcInspectionResult(
                Header(20, 20, 10, 10),
                [],
                _diagnostics);
        }

        public async Task<ImgcHeader> ReadHeaderAsync(Stream source, CancellationToken cancellationToken)
        {
            SourceWasReadOnly &= !source.CanWrite;
            await source.CopyToAsync(Stream.Null, cancellationToken);
            HeaderReadCount++;
            return _header ?? throw new InvalidOperationException("No fake baseline header was configured.");
        }
    }

    private sealed class FakeXqAnalyzer : IUiTraceXqAnalyzer
    {
        private readonly IReadOnlyList<Diagnostic> _warnings;
        private readonly Exception? _failure;

        public FakeXqAnalyzer(IReadOnlyList<Diagnostic> warnings, Exception? failure = null)
        {
            _warnings = warnings;
            _failure = failure;
        }

        public List<string> ScriptUris { get; } = [];

        public bool SourceWasReadOnly { get; private set; } = true;

        public async Task<XtractQueryResult> AnalyzeAsync(
            Stream source,
            string scriptUri,
            SchemaRegistry schemaRegistry,
            CancellationToken cancellationToken)
        {
            SourceWasReadOnly &= !source.CanWrite;
            await source.CopyToAsync(Stream.Null, cancellationToken);
            ScriptUris.Add(scriptUri);
            if (_failure is not null)
            {
                throw _failure;
            }

            return new XtractQueryResult([], [], [], [], "{}", _warnings);
        }
    }

    private sealed class TimedOutProcessRunner : IExternalProcessRunner
    {
        public List<ProcessSpec> Specifications { get; } = [];

        public string? TemporaryPath { get; private set; }

        public byte[]? TemporaryBytes { get; private set; }

        public Task<ProcessResult> RunAsync(
            ProcessSpec specification,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Specifications.Add(specification);
            TemporaryPath = specification.Arguments[^1];
            TemporaryBytes = File.ReadAllBytes(TemporaryPath);
            return Task.FromResult(new ProcessResult(
                -1,
                string.Empty,
                string.Empty,
                TimeSpan.FromSeconds(1),
                timedOut: true));
        }
    }

    private sealed class FakeXrefQuery : IUiTraceXrefQuery
    {
        private readonly UiTraceXrefResult _result;
        private readonly Exception? _failure;

        public FakeXrefQuery(UiTraceXrefResult result, Exception? failure = null)
        {
            _result = result;
            _failure = failure;
        }

        public List<UiTraceXrefQuery> Queries { get; } = [];

        public Task<UiTraceXrefResult> QueryAsync(
            UiTraceXrefQuery query,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Queries.Add(query);
            return _failure is null
                ? Task.FromResult(_result)
                : Task.FromException<UiTraceXrefResult>(_failure);
        }
    }

    private sealed record ImgcInspection(
        IReadOnlyList<CellCoordinate> Cells,
        ImgcBaselineDescriptor? Baseline);
}
