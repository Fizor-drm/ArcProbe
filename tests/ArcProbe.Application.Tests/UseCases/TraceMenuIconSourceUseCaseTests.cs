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
using ArcProbe.Xref.Model;

namespace ArcProbe.Application.Tests.UseCases;

public sealed class TraceMenuIconSourceUseCaseTests
{
    private const uint TextureCrc32 = 0x1234ABCD;
    private const string TextureName = "synthetic_texture.xi";
    private const string LayoutUri = "synthetic://ui/menu.xa";
    private const string ScriptUri = "synthetic://scripts/menu.xq";

    [Fact]
    public async Task ExecutePassesExplicitCellAndUsesQueriedGraphEdges()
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
        var xref = new FakeXrefQuery(CreateGraph());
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
        ], result.Diagnostics.OrderBy(item => item.Code, StringComparer.Ordinal));
        Assert.Contains(xref.Queries, query =>
            query.Domain == "FaceIconCell" && query.QueryId == TextureName);
        Assert.Contains(xref.Queries, query =>
            query.Domain == "UiLayout" && query.QueryId == LayoutUri);
        Assert.Contains(xref.Queries, query =>
            query.Domain == "XqScript" && query.QueryId == "sub100");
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
        var xref = new FakeXrefQuery(new Dictionary<XrefQuery, XrefQueryResult>());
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
    public async Task ExecuteMapsXqTimeoutToEnvironmentErrorAndKeepsGraphResults()
    {
        await using var context = await TraceTestContext.CreateAsync();
        var assets = new FakeAssetSource(context.Workspace)
            .Add(UiTraceAssetKind.Anmc, LayoutUri, "ui/menu.xa", [0x01])
            .Add(UiTraceAssetKind.Imgc, "synthetic://atlas/" + TextureName, TextureName, [0x02])
            .Add(UiTraceAssetKind.Xq, ScriptUri, "scripts/menu.xq", [0x03]);
        var useCase = CreateUseCase(
            context,
            assets,
            new FakeAnmcExtractor([Layout(TextureCrc32, TextureName, 0, 0)], []),
            new FakeImgcValidator([]),
            new AdapterBackedXqAnalyzer(
                new XqCliAdapter(
                    "synthetic-xtractquery.exe",
                    new TimedOutProcessRunner(),
                    TimeSpan.FromSeconds(1))),
            new FakeXrefQuery(CreateGraph()));

        var result = await useCase.ExecuteAsync(
            new UiTraceRequest(context.ProfilePath, TextureName),
            CancellationToken.None);

        Assert.Single(result.Layouts);
        Assert.Single(result.ScriptCalls);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(UseCaseDiagnostics.EnvironmentErrorCode, diagnostic.Code);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains("timed out", diagnostic.Actual, StringComparison.OrdinalIgnoreCase);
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
            new FakeXrefQuery(CreateGraph()));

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
            new FakeXrefQuery(new Dictionary<XrefQuery, XrefQueryResult>()));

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
        IXrefQuery xref) =>
        new(
            new FixtureWorkspaceLoader(context.Workspace),
            assets,
            anmc,
            imgc,
            xq,
            xref);

    private static Dictionary<XrefQuery, XrefQueryResult> CreateGraph()
    {
        var texture = Node(
            "face-icon-cell:" + TextureName,
            "FaceIconCell",
            TextureName,
            "texture://" + TextureName);
        var layout = Node(
            "ui-layout:" + LayoutUri,
            "UiLayout",
            LayoutUri,
            LayoutUri);
        var script = Node(
            "xq-script:sub100",
            "XqScript",
            "sub100",
            ScriptUri);
        var callee = Node(
            "xq-script:sub200",
            "XqScript",
            "sub200",
            ScriptUri);
        var textureEdge = new XrefEdge(
            layout.Id,
            texture.Id,
            XrefRelations.ReferencesTexture,
            $$"""
                {"cellX":3,"cellY":4,"slotIndex":2,"textureCrc32":"0x{{TextureCrc32:X8}}","textureName":"{{TextureName}}","uvMaxU":0.5,"uvMaxV":0.75,"uvMinU":0.25,"uvMinV":0.5}
                """);
        var controlsEdge = new XrefEdge(
            script.Id,
            layout.Id,
            XrefRelations.ControlsUiLayout,
            $$"""{"layoutUri":"{{LayoutUri}}","sourceLine":10}""");
        var callEdge = new XrefEdge(
            script.Id,
            callee.Id,
            XrefRelations.CallsExternalSub,
            """{"arguments":["slot","cell"],"calleeMappedName":"DrawIcon","calleeSubId":"sub200","callerMappedName":"OpenMenu","callerSubId":"sub100","sourceLine":12}""");

        return new Dictionary<XrefQuery, XrefQueryResult>
        {
            [new XrefQuery(TextureName, "FaceIconCell")] = Result(
                [layout, texture],
                [textureEdge]),
            [new XrefQuery(LayoutUri, "UiLayout")] = Result(
                [layout, script],
                [controlsEdge]),
            [new XrefQuery("sub100", "XqScript")] = Result(
                [script, callee],
                [callEdge]),
        };
    }

    private static XrefQueryResult Result(
        IReadOnlyList<XrefNode> nodes,
        IReadOnlyList<XrefEdge> edges) =>
        new(nodes, edges, new Dictionary<string, string>());

    private static XrefNode Node(
        string id,
        string kind,
        string domainKey,
        string sourceUri) =>
        new(id, kind, domainKey, sourceUri, "sha256:fixture", "{}");

    private static UiLayoutReference Layout(
        uint crc32,
        string textureName,
        int cellX,
        int cellY) =>
        new(
            LayoutUri,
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
                _ => Task.FromResult<Stream>(new TrackingReadOnlyStream(bytes))));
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
                new TrackingReadOnlyStream(_comparisonFiles[comparisonPath]));
        }
    }

    private sealed class FakeAnmcExtractor(
        IReadOnlyList<UiLayoutReference> layouts,
        IReadOnlyList<Diagnostic> diagnostics) : IUiTraceAnmcExtractor
    {
        public bool SourceWasReadOnly { get; private set; } = true;

        public async Task<AnmcInspectionResult> InspectAsync(
            Stream source,
            SchemaRegistry schemaRegistry,
            string layoutUri,
            CancellationToken cancellationToken)
        {
            SourceWasReadOnly &= !source.CanWrite;
            await source.CopyToAsync(Stream.Null, cancellationToken);
            Assert.Equal(LayoutUri, layoutUri);
            Assert.Equal(TextureName, schemaRegistry.ResolveCrc32Name(TextureCrc32));
            return new AnmcInspectionResult(layouts, [], diagnostics);
        }
    }

    private sealed class FakeImgcValidator : IUiTraceImgcValidator
    {
        private readonly IReadOnlyList<Diagnostic> _diagnostics;
        private readonly ImgcHeader? _header;

        public FakeImgcValidator(IReadOnlyList<Diagnostic> diagnostics, ImgcHeader? header = null)
        {
            _diagnostics = diagnostics;
            _header = header;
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

        public FakeXqAnalyzer(Exception failure)
            : this([], failure)
        {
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

    private sealed class AdapterBackedXqAnalyzer(XqCliAdapter adapter) : IUiTraceXqAnalyzer
    {
        public async Task<XtractQueryResult> AnalyzeAsync(
            Stream source,
            string scriptUri,
            SchemaRegistry schemaRegistry,
            CancellationToken cancellationToken)
        {
            await source.CopyToAsync(Stream.Null, cancellationToken);
            return await adapter.DecompileAsync("synthetic-script.xq", cancellationToken);
        }
    }

    private sealed class TimedOutProcessRunner : IExternalProcessRunner
    {
        public Task<ProcessResult> RunAsync(
            ProcessSpec specification,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new ProcessResult(
                -1,
                string.Empty,
                string.Empty,
                TimeSpan.FromSeconds(1),
                timedOut: true));
        }
    }

    private sealed class FakeXrefQuery : IXrefQuery
    {
        private readonly IReadOnlyDictionary<XrefQuery, XrefQueryResult> _results;

        public FakeXrefQuery(IReadOnlyDictionary<XrefQuery, XrefQueryResult> results)
        {
            _results = results;
        }

        public List<XrefQuery> Queries { get; } = [];

        public Task<XrefQueryResult> QueryAsync(XrefQuery query, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Queries.Add(query);
            return Task.FromResult(
                _results.TryGetValue(query, out var result)
                    ? result
                    : new XrefQueryResult([], [], new Dictionary<string, string>()));
        }
    }

    private sealed record ImgcInspection(
        IReadOnlyList<CellCoordinate> Cells,
        ImgcBaselineDescriptor? Baseline);

    private sealed class TrackingReadOnlyStream(byte[] bytes) : MemoryStream(bytes, writable: false)
    {
        public bool WasDisposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            WasDisposed = true;
            base.Dispose(disposing);
        }
    }
}
