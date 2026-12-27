using System.CommandLine;
using System.CommandLine.IO;
using System.Text.Json;
using ArcProbe.Application.Composition;
using ArcProbe.Application.Workspace;
using ArcProbe.Cli;
using ArcProbe.Cli.Commands;
using ArcProbe.Cli.Formatting;
using ArcProbe.Domain.Addresses;
using ArcProbe.Domain.Contracts;
using ArcProbe.Domain.Diagnostics;
using ArcProbe.Domain.Workspace;

namespace ArcProbe.Cli.Tests;

public sealed class CliContractTests
{
    [Fact]
    public async Task LintJsonEmitsSummaryAndDiagnosticsAndReturnsSuccess()
    {
        var services = FixtureServices.Create();
        var root = CommandFactory.CreateRootCommand(services);
        var console = new TestConsole();

        var exitCode = await root.InvokeAsync(
            [
                "lint",
                "--profile",
                "synthetic.profile.json",
                "--target",
                "synthetic.cfg.bin",
                "--format",
                "json",
            ],
            console);

        Assert.Equal(0, exitCode);
        using var document = JsonDocument.Parse(GetOutput(console));
        Assert.True(document.RootElement.TryGetProperty("summary", out var summary));
        Assert.Equal("PASS", summary.GetProperty("status").GetString());
        Assert.Equal(0, document.RootElement.GetProperty("diagnostics").GetArrayLength());
    }

    [Fact]
    public async Task LintReturnsValidationErrorForAnInspectionDiagnostic()
    {
        var diagnostic = new Diagnostic(
            "L5-T2B-ALIGN-001",
            DiagnosticSeverity.Error,
            "arc0://target/cfg.bin#0x10",
            "16-byte alignment",
            "offset 15",
            "Pad the section to the next 16-byte boundary.");
        var services = FixtureServices.Create(inspectors: [new StaticInspector([diagnostic])]);
        var root = CommandFactory.CreateRootCommand(services);
        var console = new TestConsole();

        var exitCode = await root.InvokeAsync(
            [
                "lint",
                "--profile",
                "synthetic.profile.json",
                "--target",
                "synthetic.cfg.bin",
                "--format",
                "json",
            ],
            console);

        Assert.Equal(1, exitCode);
        using var document = JsonDocument.Parse(GetOutput(console));
        Assert.Equal(1, document.RootElement.GetProperty("summary").GetProperty("errorCount").GetInt32());
        Assert.Equal(
            "L5-T2B-ALIGN-001",
            document.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString());
    }

    [Fact]
    public async Task XrefCompareAcceptsBaseTargetAndDomainFlags()
    {
        var query = new RecordingXrefQuery();
        var services = FixtureServices.Create(xrefQuery: query);
        var root = CommandFactory.CreateRootCommand(services);
        var console = new TestConsole();

        var exitCode = await root.InvokeAsync(
            [
                "xref",
                "compare",
                "--id-base",
                "1626",
                "--id-target",
                "1761",
                "--domain",
                "battle_command",
                "--format",
                "json",
            ],
            console);

        Assert.Equal(0, exitCode);
        Assert.Collection(
            query.Queries,
            baseQuery =>
            {
                Assert.Equal("1626", baseQuery.QueryId);
                Assert.Equal("battle_command", baseQuery.Domain);
            },
            targetQuery =>
            {
                Assert.Equal("1761", targetQuery.QueryId);
                Assert.Equal("battle_command", targetQuery.Domain);
            });
        using var document = JsonDocument.Parse(GetOutput(console));
        Assert.True(document.RootElement.TryGetProperty("base", out _));
        Assert.True(document.RootElement.TryGetProperty("target", out _));
    }

    [Fact]
    public async Task LintReturnsEnvironmentErrorWhenApplicationReportsProfileFailure()
    {
        var services = FixtureServices.Create(
            workspaceLoader: new FailingWorkspaceLoader(
                new WorkspaceProfileValidationException(
                    "paths.vanillaFaPath",
                    "The required vanillaFaPath field is missing.")));
        var root = CommandFactory.CreateRootCommand(services);
        var console = new TestConsole();

        var exitCode = await root.InvokeAsync(
            [
                "lint",
                "--profile",
                "missing.profile.json",
                "--target",
                "synthetic.cfg.bin",
                "--format",
                "json",
            ],
            console);

        Assert.Equal(2, exitCode);
        using var document = JsonDocument.Parse(GetOutput(console));
        Assert.Equal(
            WorkspaceProfileValidationException.DefaultCode,
            document.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString());
    }

    [Fact]
    public async Task StaticInspectMapsAddressDecompileAndImmediateSearchOptions()
    {
        var analyzer = new RecordingStaticAnalyzer();
        var services = FixtureServices.Create(staticAnalyzer: analyzer);
        var root = CommandFactory.CreateRootCommand(services);
        var console = new TestConsole();

        var exitCode = await root.InvokeAsync(
            [
                "static",
                "inspect",
                "--profile",
                "synthetic.profile.json",
                "--addr",
                "0x004EBA0C",
                "--with-decompile",
                "--search-imm",
                "1626,1761",
                "--format",
                "json",
            ],
            console);

        Assert.Equal(0, exitCode);
        var request = Assert.Single(analyzer.Requests);
        Assert.Equal(0x004EBA0Cu, request.VirtualAddress.ToUInt32());
        Assert.True(request.IncludeDecompilation);
        Assert.Equal([1626u, 1761u], request.ImmediateSearchValues);
        using var document = JsonDocument.Parse(GetOutput(console));
        Assert.Equal("nop", document.RootElement.GetProperty("disassembly").GetString());
    }

    [Fact]
    public async Task ProbeOnceMapsTargetCaptureAndHitOptions()
    {
        var probe = new RecordingDynamicProbe();
        var services = FixtureServices.Create(dynamicProbe: probe);
        var root = CommandFactory.CreateRootCommand(services);
        var console = new TestConsole();

        var exitCode = await root.InvokeAsync(
            [
                "probe",
                "once",
                "--profile",
                "synthetic.profile.json",
                "--addr",
                "0x004EBA0C",
                "--capture-return",
                "--max-hits",
                "3",
                "--timeout-sec",
                "30",
                "--format",
                "json",
            ],
            console);

        Assert.Equal(0, exitCode);
        var spec = Assert.Single(probe.Specifications);
        Assert.Equal(0x004EBA0Cu, spec.TargetAddress.ToUInt32());
        Assert.True(spec.CaptureReturn);
        Assert.Equal(3, spec.MaxHits);
        using var document = JsonDocument.Parse(GetOutput(console));
        Assert.True(document.RootElement.GetProperty("detachedCleanly").GetBoolean());
    }

    [Fact]
    public void TableAndMarkdownIncludeDiagnosticContractFieldsAndMarkdownIsStable()
    {
        var result = DiagnosticResult.From(
            TimeSpan.FromMilliseconds(17),
            [
                new Diagnostic(
                    "L5-T2B-ALIGN-001",
                    DiagnosticSeverity.Warning,
                    "arc0://target/cfg.bin#0x10",
                    "16-byte alignment",
                    "offset 15",
                    "Pad the section to the next 16-byte boundary."),
            ]);
        var formatter = new ResultFormatter();

        var table = formatter.Format(result, OutputFormat.Table);
        var firstMarkdown = formatter.Format(result, OutputFormat.Markdown);
        var secondMarkdown = formatter.Format(result, OutputFormat.Markdown);

        Assert.Contains("Code", table, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Severity", table, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Location", table, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Remediation", table, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("L5-T2B-ALIGN-001", firstMarkdown);
        Assert.Contains("Pad the section to the next 16-byte boundary.", firstMarkdown);
        Assert.Equal(firstMarkdown, secondMarkdown);
        Assert.DoesNotContain("17 ms", firstMarkdown, StringComparison.OrdinalIgnoreCase);
    }

    private static string GetOutput(TestConsole console) =>
        console.Out.ToString() ?? throw new InvalidOperationException("The test console did not capture output.");

    private sealed class FixtureServices
    {
        public static ApplicationServices Create(
            IWorkspaceLoader? workspaceLoader = null,
            IEnumerable<IInspector>? inspectors = null,
            IXrefQuery? xrefQuery = null,
            IStaticAnalyzer? staticAnalyzer = null,
            IDynamicProbe? dynamicProbe = null)
        {
            return new ApplicationServices(
                workspaceLoader ?? new FixtureWorkspaceLoader(),
                new FixtureVfs(),
                inspectors ?? [new StaticInspector([])],
                xrefQuery ?? new EmptyXrefQuery(),
                _ => staticAnalyzer ?? new EmptyStaticAnalyzer(),
                _ => dynamicProbe ?? new EmptyDynamicProbe());
        }
    }

    private sealed class FixtureWorkspaceLoader : IWorkspaceLoader
    {
        public Task<WorkspaceProfile> LoadAsync(
            string profilePath,
            CancellationToken cancellationToken) =>
            Task.FromResult(CreateProfile());

        async Task<WorkspaceContext> IWorkspaceLoader.LoadAsync(
            string profilePath,
            CancellationToken cancellationToken)
        {
            var profile = await LoadAsync(profilePath, cancellationToken);
            return new WorkspaceContext(profile, new Dictionary<string, string>());
        }

        private static WorkspaceProfile CreateProfile() =>
            new(
                "synthetic",
                ["0004000000000000"],
                new WorkspacePaths(
                    "synthetic.fa",
                    "synthetic.code.bin",
                    "synthetic.exheader",
                    null,
                    null,
                    "synthetic.cache",
                    "synthetic.schema"),
                new ExternalToolPaths(null, null, null, null),
                new GdbStubSettings("127.0.0.1", 2345, 30));
    }

    private sealed class FailingWorkspaceLoader : IWorkspaceLoader
    {
        private readonly Exception _exception;

        public FailingWorkspaceLoader(Exception exception)
        {
            _exception = exception;
        }

        public Task<WorkspaceProfile> LoadAsync(
            string profilePath,
            CancellationToken cancellationToken) =>
            Task.FromException<WorkspaceProfile>(_exception);

        Task<WorkspaceContext> IWorkspaceLoader.LoadAsync(
            string profilePath,
            CancellationToken cancellationToken) =>
            Task.FromException<WorkspaceContext>(_exception);
    }

    private sealed class FixtureVfs : IReadOnlyVfs
    {
        public Task<Stream> OpenReadAsync(string virtualPath, CancellationToken cancellationToken) =>
            Task.FromException<Stream>(new FileNotFoundException(virtualPath, virtualPath));
    }

    private sealed class StaticInspector : IInspector
    {
        private readonly IReadOnlyList<Diagnostic> _diagnostics;

        public StaticInspector(IReadOnlyList<Diagnostic> diagnostics)
        {
            _diagnostics = diagnostics;
        }

        public Task<IReadOnlyList<Diagnostic>> InspectAsync(
            InspectionContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult(_diagnostics);
    }

    private sealed class EmptyXrefQuery : IXrefQuery
    {
        public Task<XrefQueryResult> QueryAsync(
            XrefQuery query,
            CancellationToken cancellationToken) =>
            Task.FromResult(new XrefQueryResult([], [], new Dictionary<string, string>()));
    }

    private sealed class RecordingXrefQuery : IXrefQuery
    {
        public List<XrefQuery> Queries { get; } = [];

        public Task<XrefQueryResult> QueryAsync(
            XrefQuery query,
            CancellationToken cancellationToken)
        {
            Queries.Add(query);
            return Task.FromResult(new XrefQueryResult([], [], new Dictionary<string, string>()));
        }
    }

    private sealed class EmptyStaticAnalyzer : IStaticAnalyzer
    {
        public Task<StaticAnalysisResult> AnalyzeAsync(
            StaticFunctionRequest request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new StaticAnalysisResult(
                string.Empty,
                new XrefQueryResult([], [], new Dictionary<string, string>()),
                [],
                null));
    }

    private sealed class RecordingStaticAnalyzer : IStaticAnalyzer
    {
        public List<StaticFunctionRequest> Requests { get; } = [];

        public Task<StaticAnalysisResult> AnalyzeAsync(
            StaticFunctionRequest request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(new StaticAnalysisResult(
                "nop",
                new XrefQueryResult([], [], new Dictionary<string, string>()),
                [],
                "return;"));
        }
    }

    private sealed class EmptyDynamicProbe : IDynamicProbe
    {
        public Task<ProbeCaptureResult> CaptureAsync(
            ProbeSpec spec,
            CancellationToken cancellationToken) =>
            Task.FromResult(new ProbeCaptureResult(
                spec.TargetAddress,
                null,
                detachedCleanly: true,
                [],
                []));
    }

    private sealed class RecordingDynamicProbe : IDynamicProbe
    {
        public List<ProbeSpec> Specifications { get; } = [];

        public Task<ProbeCaptureResult> CaptureAsync(
            ProbeSpec spec,
            CancellationToken cancellationToken)
        {
            Specifications.Add(spec);
            return Task.FromResult(new ProbeCaptureResult(
                spec.TargetAddress,
                null,
                detachedCleanly: true,
                [],
                []));
        }
    }
}
