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
using ArcProbe.Tests.Synthetic.Archives;
using ArcProbe.Tests.Synthetic.CfgBin;
using ArcProbe.Tests.Synthetic.Ips;
using ArcProbe.Xref.Queries;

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
        var diffQuery = new RecordingXrefDiffQuery();
        var services = FixtureServices.Create(xrefDiffQuery: diffQuery);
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
        Assert.Equal("1626", diffQuery.BaseQuery?.QueryId);
        Assert.Equal("1761", diffQuery.TargetQuery?.QueryId);
        Assert.Equal("battle_command", diffQuery.BaseQuery?.Domain);
        Assert.Equal("battle_command", diffQuery.TargetQuery?.Domain);
        using var document = JsonDocument.Parse(GetOutput(console));
        var missingEdge = Assert.Single(document.RootElement.GetProperty("missingEdges").EnumerateArray());
        Assert.Equal("References", missingEdge.GetProperty("relation").GetString());
        Assert.Equal("script", missingEdge.GetProperty("targetDomainKey").GetString());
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
    public async Task LintReadsFilesystemArchiveAndForwardsIpsOverlayWithoutMutatingInput()
    {
        var directory = Directory.CreateTempSubdirectory("arcprobe-cli-lint-");
        try
        {
            var cfgBinBuilder = new SyntheticT2bBuilder();
            var stringOffset = cfgBinBuilder.AddString(new string('a', 15));
            cfgBinBuilder.AddEntry(
                descriptorBytes: [0x01],
                parameterCount: 2,
                stringOffsets: [stringOffset]);
            var archiveBytes = new SyntheticArc0Builder()
                .AddFile("cfg.bin", cfgBinBuilder.Build())
                .AddFile("code.bin", [0x11, 0x22, 0x33, 0x44])
                .Build();
            var ipsBytes = new SyntheticIpsBuilder()
                .AddReplacement(1, [0xAA, 0xBB])
                .Build();
            var archivePath = Path.Combine(directory.FullName, "valid.arc0");
            var ipsPath = Path.Combine(directory.FullName, "code.ips");
            await File.WriteAllBytesAsync(archivePath, archiveBytes);
            var inspector = new VfsReadingInspector();
            string? requestedIpsPath = null;
            var services = FixtureServices.Create(
                inspectors: [inspector],
                ipsReader: (path, _) =>
                {
                    requestedIpsPath = path;
                    return Task.FromResult(ipsBytes);
                });
            var root = CommandFactory.CreateRootCommand(services);
            var console = new TestConsole();

            var exitCode = await root.InvokeAsync(
                [
                    "lint",
                    "--profile",
                    "synthetic.profile.json",
                    "--target",
                    archivePath,
                    "--ips",
                    ipsPath,
                    "--format",
                    "json",
                ],
                console);

            Assert.Equal(0, exitCode);
            Assert.Equal(ipsPath, requestedIpsPath);
            Assert.Equal("cfg.bin", Assert.Single(inspector.VirtualPaths));
            Assert.Equal([0x11, 0xAA, 0xBB, 0x44], Assert.Single(inspector.CodeBytes));
            Assert.Equal(archiveBytes, await File.ReadAllBytesAsync(archivePath));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [MemberData(nameof(InvalidUsageCases))]
    public async Task InvalidCommandUsageReturnsValidationExitCode(string[] arguments)
    {
        var services = FixtureServices.Create();
        var root = CommandFactory.CreateRootCommand(services);
        var console = new TestConsole();

        var exitCode = await root.InvokeAsync(arguments, console);

        Assert.Equal(1, exitCode);
        Assert.Contains("L5-CLI-001", GetOutput(console));
    }

    [Theory]
    [InlineData("GDB_TIMEOUT", DiagnosticSeverity.Error)]
    [InlineData("GDB_TARGET_TERMINATED", DiagnosticSeverity.Error)]
    [InlineData("GDB_CLEANUP_DIAGNOSTIC", DiagnosticSeverity.Warning)]
    public async Task ProbeEnvironmentDiagnosticsReturnEnvironmentExitCode(
        string diagnosticCode,
        DiagnosticSeverity severity)
    {
        var diagnostic = new Diagnostic(
            diagnosticCode,
            severity,
            "gdb://synthetic",
            "A healthy GDB capture and cleanup",
            "Synthetic GDB failure",
            "Inspect the emulator connection and retry.");
        var probe = new StaticDynamicProbe(new ProbeCaptureResult(
            Address3DS.FromUInt32(0x004EBA0C),
            null,
            detachedCleanly: true,
            [],
            [diagnostic]));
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
                "--format",
                "json",
            ],
            console);

        Assert.Equal(2, exitCode);
        using var document = JsonDocument.Parse(GetOutput(console));
        Assert.Equal(
            diagnosticCode,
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
    public async Task StaticInspectResolvesProfileCodeFileWhenBaseVfsOmitsCodeBin()
    {
        var directory = Directory.CreateTempSubdirectory("arcprobe-cli-static-code-");
        try
        {
            var fallbackPath = Path.Combine(directory.FullName, "vanilla-code.bin");
            var fallbackBytes = new byte[] { 0x10, 0x20, 0x30, 0x40 };
            await File.WriteAllBytesAsync(fallbackPath, fallbackBytes);
            var analyzer = new RecordingStaticAnalyzer();
            var services = FixtureServices.Create(
                workspaceLoader: new FixtureWorkspaceLoader(fallbackPath),
                staticAnalyzer: analyzer,
                baseVfs: new FixtureVfs(includeCode: false));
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
                    "--format",
                    "json",
                ],
                console);

            Assert.Equal(0, exitCode);
            var request = Assert.Single(analyzer.Requests);
            await using var stream = await request.Overlay.OpenReadAsync(
                "code.bin",
                CancellationToken.None);
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer);
            Assert.Equal(fallbackBytes, buffer.ToArray());
            Assert.Equal(fallbackBytes, await File.ReadAllBytesAsync(fallbackPath));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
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
        Assert.Equal(TimeSpan.FromSeconds(30), spec.Timeout);
        using var document = JsonDocument.Parse(GetOutput(console));
        Assert.True(document.RootElement.GetProperty("detachedCleanly").GetBoolean());
    }

    [Fact]
    public void XrefDiffFormattersEmitMissingEdgesDeterministically()
    {
        var result = new XrefDiffResult(
            [
                new XrefDiffEdge(
                    new XrefEdge("1626", "script-42", "References", "{}"),
                    "XqScript",
                    "script",
                    "arc0://base/cfg.bin",
                    "arc0://target/cfg.bin"),
            ],
            new Dictionary<string, string>
            {
                ["target"] = "target-sha256",
                ["base"] = "base-sha256",
            });
        var formatter = new ResultFormatter();

        var firstJson = formatter.Format(result, OutputFormat.Json);
        var firstMarkdown = formatter.Format(result, OutputFormat.Markdown);

        Assert.Equal(firstJson, formatter.Format(result, OutputFormat.Json));
        Assert.Equal(firstMarkdown, formatter.Format(result, OutputFormat.Markdown));
        using var document = JsonDocument.Parse(firstJson);
        Assert.Equal(
            "References",
            document.RootElement.GetProperty("missingEdges")[0].GetProperty("relation").GetString());
        Assert.Contains("## Missing edges", firstMarkdown);
        Assert.Contains("script-42", firstMarkdown);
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
                    "Pad the | section to the next 16-byte boundary."),
            ]);
        var formatter = new ResultFormatter();

        var table = formatter.Format(result, OutputFormat.Table);
        var firstMarkdown = formatter.Format(result, OutputFormat.Markdown);
        var secondMarkdown = formatter.Format(result, OutputFormat.Markdown);

        Assert.Contains("Code", table, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Severity", table, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Location", table, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Remediation", table, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Pad the \\| section", table);
        Assert.Contains("L5-T2B-ALIGN-001", firstMarkdown);
        Assert.Contains("Pad the \\| section to the next 16-byte boundary.", firstMarkdown);
        Assert.Equal(firstMarkdown, secondMarkdown);
        Assert.Equal(
            formatter.Format(result, OutputFormat.Json),
            formatter.Format(result, OutputFormat.Json));
        Assert.DoesNotContain("17 ms", firstMarkdown, StringComparison.OrdinalIgnoreCase);
    }

    private static string GetOutput(TestConsole console) =>
        console.Out.ToString() ?? throw new InvalidOperationException("The test console did not capture output.");

    public static TheoryData<string[]> InvalidUsageCases => new()
    {
        new[] { "lint", "--format", "yaml", "--target", "synthetic.cfg.bin" },
        new[] { "lint", "--format", "json" },
        new[] { "static", "inspect", "--addr", "not-an-address", "--format", "json" },
        new[] { "probe", "once", "--addr", "0x004EBA0C", "--max-hits", "0", "--format", "json" },
        new[] { "probe", "once", "--addr", "0x004EBA0C", "--max-hits", "-1", "--format", "json" },
        new[] { "probe", "once", "--addr", "0x004EBA0C", "--max-hits", "many", "--format", "json" },
        new[] { "probe", "once", "--addr", "0x004EBA0C", "--timeout-sec", "0", "--format", "json" },
    };

    private sealed class FixtureServices
    {
        public static ApplicationServices Create(
            IWorkspaceLoader? workspaceLoader = null,
            IEnumerable<IInspector>? inspectors = null,
            IXrefQuery? xrefQuery = null,
            IXrefDiffQuery? xrefDiffQuery = null,
            IStaticAnalyzer? staticAnalyzer = null,
            IDynamicProbe? dynamicProbe = null,
            Func<string, CancellationToken, Task<byte[]>>? ipsReader = null,
            IReadOnlyVfs? baseVfs = null)
        {
            return new ApplicationServices(
                workspaceLoader ?? new FixtureWorkspaceLoader(),
                baseVfs ?? new FixtureVfs(),
                inspectors ?? [new StaticInspector([])],
                xrefQuery ?? new EmptyXrefQuery(),
                _ => staticAnalyzer ?? new EmptyStaticAnalyzer(),
                _ => dynamicProbe ?? new EmptyDynamicProbe(),
                ipsReader,
                xrefDiffQuery);
        }
    }

    private sealed class FixtureWorkspaceLoader(string vanillaCodeBinPath = "synthetic.code.bin")
        : IWorkspaceLoader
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

        private WorkspaceProfile CreateProfile() =>
            new(
                "synthetic",
                ["0004000000000000"],
                new WorkspacePaths(
                    "synthetic.fa",
                    vanillaCodeBinPath,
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

    private sealed class FixtureVfs(bool includeCode = true) : IReadOnlyVfs
    {
        public Task<Stream> OpenReadAsync(string virtualPath, CancellationToken cancellationToken)
        {
            if (includeCode && virtualPath == "code.bin")
            {
                Stream stream = new MemoryStream([0x00, 0xBF, 0x70, 0x47], writable: false);
                return Task.FromResult(stream);
            }

            return Task.FromException<Stream>(new FileNotFoundException(virtualPath, virtualPath));
        }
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

    private sealed class VfsReadingInspector : IInspector
    {
        public List<string> VirtualPaths { get; } = [];

        public List<byte[]> CodeBytes { get; } = [];

        public async Task<IReadOnlyList<Diagnostic>> InspectAsync(
            InspectionContext context,
            CancellationToken cancellationToken)
        {
            VirtualPaths.Add(context.VirtualPath);
            await using var stream = await context.Vfs.OpenReadAsync("code.bin", cancellationToken);
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, cancellationToken);
            CodeBytes.Add(buffer.ToArray());
            return [];
        }
    }

    private sealed class EmptyXrefQuery : IXrefQuery
    {
        public Task<XrefQueryResult> QueryAsync(
            XrefQuery query,
            CancellationToken cancellationToken) =>
            Task.FromResult(new XrefQueryResult([], [], new Dictionary<string, string>()));
    }

    private sealed class RecordingXrefDiffQuery : IXrefDiffQuery
    {
        public XrefQuery? BaseQuery { get; private set; }

        public XrefQuery? TargetQuery { get; private set; }

        public Task<XrefDiffResult> CompareAsync(
            XrefQuery baseQuery,
            XrefQuery targetQuery,
            CancellationToken cancellationToken)
        {
            BaseQuery = baseQuery;
            TargetQuery = targetQuery;
            return Task.FromResult(new XrefDiffResult(
                [
                    new XrefDiffEdge(
                        new XrefEdge("1626", "script-42", "References", "{}"),
                        "XqScript",
                        "script",
                        "arc0://base/cfg.bin",
                        "arc0://target/cfg.bin"),
                ],
                new Dictionary<string, string>
                {
                    ["base"] = "base-sha256",
                    ["target"] = "target-sha256",
                }));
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

    private sealed class StaticDynamicProbe(ProbeCaptureResult result) : IDynamicProbe
    {
        public Task<ProbeCaptureResult> CaptureAsync(
            ProbeSpec spec,
            CancellationToken cancellationToken) =>
            Task.FromResult(result);
    }
}
