using System.Text.Json;
using System.Text.RegularExpressions;
using ArcProbe.Application.Composition;
using ArcProbe.Application.Mcp;
using ArcProbe.Application.Tests.UseCases;
using ArcProbe.Domain.Addresses;
using ArcProbe.Domain.Contracts;
using ArcProbe.Domain.Diagnostics;
using ArcProbe.Domain.Workspace;
using ArcProbe.Xref.Queries;

namespace ArcProbe.Application.Tests.Mcp;

public sealed class ArcProbeToolFacadeTests
{
    [Fact]
    public void ToolsExposeExactlyTheRequiredReadOnlyDescriptors()
    {
        var fixture = CreateFixture();

        Assert.Equal(
            [
                "arcprobe_lint_archive",
                "arcprobe_xref_query",
                "arcprobe_xref_diff_ids",
                "arcprobe_ui_icon_trace",
                "arcprobe_static_function",
                "arcprobe_gdb_oneshot_probe",
            ],
            fixture.Facade.Tools.Select(tool => tool.Name));
        Assert.All(fixture.Facade.Tools, tool =>
        {
            Assert.False(string.IsNullOrWhiteSpace(tool.Description));
            Assert.True(tool.ReadOnly);
            Assert.Equal(JsonValueKind.Object, tool.InputSchema.ValueKind);
            Assert.Equal("object", tool.InputSchema.GetProperty("type").GetString());
            Assert.Equal(JsonValueKind.Object, tool.InputSchema.GetProperty("properties").ValueKind);
            Assert.Equal(JsonValueKind.Array, tool.InputSchema.GetProperty("required").ValueKind);
        });
    }

    [Fact]
    public async Task UnknownToolReturnsStructuredMethodNotFoundError()
    {
        var fixture = CreateFixture();

        var response = await fixture.Facade.InvokeAsync(
            Request("arcprobe_missing", "{}"),
            CancellationToken.None);

        Assert.True(response.IsError);
        Assert.Null(response.Result);
        Assert.Equal("METHOD_NOT_FOUND", response.Error?.Code);
        Assert.Equal(0, fixture.Loader.CallCount);
    }

    [Fact]
    public async Task MissingRequiredFieldReturnsStructuredInvalidParamsError()
    {
        var fixture = CreateFixture();

        var response = await fixture.Facade.InvokeAsync(
            Request("arcprobe_lint_archive", "{}"),
            CancellationToken.None);

        Assert.True(response.IsError);
        Assert.Equal("INVALID_PARAMS", response.Error?.Code);
        Assert.Equal("targetPath", response.Error?.Field);
        Assert.Equal(0, fixture.Loader.CallCount);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{\"targetPath\":\"virtual/cfg.bin\",\"unknown\":true}")]
    [InlineData("{\"targetPath\":7}")]
    public async Task InvalidArgumentShapeReturnsStructuredInvalidParamsError(string arguments)
    {
        var fixture = CreateFixture();

        var response = await fixture.Facade.InvokeAsync(
            Request("arcprobe_lint_archive", arguments),
            CancellationToken.None);

        Assert.True(response.IsError);
        Assert.Equal("INVALID_PARAMS", response.Error?.Code);
        Assert.Equal(0, fixture.Loader.CallCount);
    }

    [Fact]
    public async Task ValidLintCallInvokesTheApplicationUseCaseOnce()
    {
        var fixture = CreateFixture();

        var response = await fixture.Facade.InvokeAsync(
            Request(
                "arcprobe_lint_archive",
                "{\"targetPath\":\"virtual/cfg.bin\"}"),
            CancellationToken.None);

        Assert.False(response.IsError);
        Assert.NotNull(response.Result);
        Assert.Equal(1, fixture.Loader.CallCount);
        Assert.Equal(1, fixture.Inspector.CallCount);
        Assert.Equal("synthetic.profile.json", fixture.Loader.ProfilePaths.Single());
    }

    [Fact]
    public async Task LintScopeIsPassedToApplicationTargetSelection()
    {
        var fixture = CreateFixture();

        var response = await fixture.Facade.InvokeAsync(
            Request(
                "arcprobe_lint_archive",
                "{\"targetPath\":\"virtual/readme.bin\",\"scope\":\"cfg\"}"),
            CancellationToken.None);

        Assert.False(response.IsError);
        Assert.Equal(1, fixture.Loader.CallCount);
        Assert.Equal(0, fixture.Inspector.CallCount);
    }

    [Theory]
    [InlineData("")]
    [InlineData("ui")]
    public async Task LintSchemaRejectsUnsupportedScopeWithInvalidParams(string scope)
    {
        var fixture = CreateFixture();
        var descriptor = Assert.Single(
            fixture.Facade.Tools,
            tool => tool.Name == "arcprobe_lint_archive");

        var scopeSchema = descriptor.InputSchema
            .GetProperty("properties")
            .GetProperty("scope");
        Assert.Equal(
            ["auto", "cfg", "all"],
            scopeSchema.GetProperty("enum").EnumerateArray().Select(value => value.GetString()));

        var response = await fixture.Facade.InvokeAsync(
            Request(
                "arcprobe_lint_archive",
                JsonSerializer.Serialize(new { targetPath = "virtual/cfg.bin", scope })),
            CancellationToken.None);

        Assert.True(response.IsError);
        Assert.Equal("INVALID_PARAMS", response.Error?.Code);
        Assert.Equal("scope", response.Error?.Field);
        Assert.Equal(0, fixture.Loader.CallCount);
    }

    [Theory]
    [InlineData("0x0", true, 0L)]
    [InlineData("0XfF", true, 255L)]
    [InlineData("0x00000000", true, 0L)]
    [InlineData("0xFFFFFFFF", true, 4294967295L)]
    [InlineData("0", true, 0L)]
    [InlineData("0000000001", true, 1L)]
    [InlineData("4294967295", true, 4294967295L)]
    [InlineData("", false, -1L)]
    [InlineData("0x", false, -1L)]
    [InlineData(" 0x1", false, -1L)]
    [InlineData("0x1 ", false, -1L)]
    [InlineData("0x1\n", false, -1L)]
    [InlineData("1\n", false, -1L)]
    [InlineData("0x000000001", false, -1L)]
    [InlineData("00000000001", false, -1L)]
    [InlineData("4294967296", false, -1L)]
    [InlineData("4295000000", false, -1L)]
    [InlineData("4300000000", false, -1L)]
    [InlineData("+1", false, -1L)]
    [InlineData("-1", false, -1L)]
    [InlineData("0x1G", false, -1L)]
    public async Task AddressSchemaPatternAndFacadeParserAgreeAtBoundaries(
        string value,
        bool expectedValid,
        long expectedAddress)
    {
        var fixture = CreateFixture();
        var descriptor = Assert.Single(
            fixture.Facade.Tools,
            tool => tool.Name == "arcprobe_static_function");
        var pattern = descriptor.InputSchema
            .GetProperty("properties")
            .GetProperty("virtualAddress")
            .GetProperty("pattern")
            .GetString();
        Assert.NotNull(pattern);
        Assert.Equal(
            expectedValid,
            Regex.IsMatch(value, pattern, RegexOptions.CultureInvariant));

        var probePattern = fixture.Facade.Tools
            .Single(tool => tool.Name == "arcprobe_gdb_oneshot_probe")
            .InputSchema
            .GetProperty("properties")
            .GetProperty("virtualAddress")
            .GetProperty("pattern")
            .GetString();
        Assert.Equal(pattern, probePattern);

        var response = await fixture.Facade.InvokeAsync(
            Request(
                "arcprobe_static_function",
                JsonSerializer.Serialize(new { virtualAddress = value })),
            CancellationToken.None);

        if (expectedValid)
        {
            Assert.False(response.IsError);
            var request = Assert.Single(fixture.StaticAnalyzer.Requests);
            Assert.Equal((uint)expectedAddress, request.VirtualAddress.ToUInt32());
        }
        else
        {
            Assert.True(response.IsError);
            Assert.Equal("INVALID_PARAMS", response.Error?.Code);
            Assert.Equal("virtualAddress", response.Error?.Field);
            Assert.Empty(fixture.StaticAnalyzer.Requests);
            Assert.Equal(0, fixture.Loader.CallCount);
        }
    }

    [Fact]
    public async Task XrefQueryMapsArgumentsAndSerializesDeterministically()
    {
        var fixture = CreateFixture();
        var request = Request(
            "arcprobe_xref_query",
            "{\"queryId\":\"42\",\"domain\":\"battle_command\",\"includeNativeTables\":true}");

        var first = await fixture.Facade.InvokeAsync(request, CancellationToken.None);
        var second = await fixture.Facade.InvokeAsync(request, CancellationToken.None);

        Assert.False(first.IsError);
        Assert.Equal(2, fixture.XrefQuery.CallCount);
        Assert.All(fixture.XrefQuery.Queries, query =>
        {
            Assert.Equal("42", query.QueryId);
            Assert.Equal("battle_command", query.Domain);
            Assert.True(query.IncludeNativeTables);
        });
        Assert.Equal(JsonSerializer.Serialize(first), JsonSerializer.Serialize(second));
    }

    [Fact]
    public async Task XrefDiffMapsBothIdsToTheSameDomain()
    {
        var fixture = CreateFixture();

        var response = await fixture.Facade.InvokeAsync(
            Request(
                "arcprobe_xref_diff_ids",
                "{\"baseId\":\"base\",\"targetId\":\"target\",\"domain\":\"item\"}"),
            CancellationToken.None);

        Assert.False(response.IsError);
        var call = Assert.Single(fixture.XrefDiffQuery.Calls);
        Assert.Equal(("base", "item"), (call.Base.QueryId, call.Base.Domain));
        Assert.Equal(("target", "item"), (call.Target.QueryId, call.Target.Domain));
        Assert.False(call.Base.IncludeNativeTables);
        Assert.False(call.Target.IncludeNativeTables);
    }

    [Fact]
    public async Task UiTraceRejectsHalfSpecifiedCellBeforeCallingTheUseCase()
    {
        var fixture = CreateFixture();

        var response = await fixture.Facade.InvokeAsync(
            Request("arcprobe_ui_icon_trace", "{\"textureName\":\"icon\",\"cellX\":2}"),
            CancellationToken.None);

        Assert.True(response.IsError);
        Assert.Equal("INVALID_PARAMS", response.Error?.Code);
        Assert.Equal("cellY", response.Error?.Field);
        Assert.Equal(0, fixture.Loader.CallCount);
    }

    [Fact]
    public async Task ValidUiTraceInvokesTheApplicationUseCase()
    {
        var fixture = CreateFixture();

        var response = await fixture.Facade.InvokeAsync(
            Request(
                "arcprobe_ui_icon_trace",
                "{\"textureName\":\"icon\",\"cellX\":2,\"cellY\":3}"),
            CancellationToken.None);

        Assert.False(response.IsError);
        Assert.Equal(1, fixture.Loader.CallCount);
        Assert.Equal("synthetic.profile.json", fixture.Loader.ProfilePaths.Single());
    }

    [Fact]
    public async Task StaticFunctionMapsAddressAndDecompilationThroughTheUseCase()
    {
        var fixture = CreateFixture();

        var response = await fixture.Facade.InvokeAsync(
            Request(
                "arcprobe_static_function",
                "{\"virtualAddress\":\"0x004EBA0C\",\"decompile\":true}"),
            CancellationToken.None);

        Assert.False(response.IsError);
        var request = Assert.Single(fixture.StaticAnalyzer.Requests);
        Assert.Equal(0x004EBA0Cu, request.VirtualAddress.ToUInt32());
        Assert.True(request.IncludeDecompilation);
        Assert.Empty(request.ImmediateSearchValues);
        Assert.Equal(1, fixture.Loader.CallCount);
    }

    [Fact]
    public async Task DynamicProbeMapsDefaultsAndOptionsThroughTheUseCase()
    {
        var fixture = CreateFixture();

        var response = await fixture.Facade.InvokeAsync(
            Request(
                "arcprobe_gdb_oneshot_probe",
                "{\"virtualAddress\":\"5159436\",\"condition\":\"r0 == 1\",\"captureReturn\":true,\"maxHits\":3,\"timeoutSec\":12}"),
            CancellationToken.None);

        Assert.False(response.IsError);
        var spec = Assert.Single(fixture.DynamicProbe.Specs);
        Assert.Equal(0x004EBA0Cu, spec.TargetAddress.ToUInt32());
        Assert.Equal("r0 == 1", spec.Condition);
        Assert.True(spec.CaptureReturn);
        Assert.Equal(3, spec.MaxHits);
        Assert.Equal(TimeSpan.FromSeconds(12), spec.Timeout);
        Assert.Equal(1, fixture.Loader.CallCount);
    }

    private static FacadeFixture CreateFixture()
    {
        var workspace = UseCaseTestData.CreateWorkspace(modCodeIpsPath: null);
        var loader = new RecordingWorkspaceLoader(workspace);
        var inspector = new RecordingInspector();
        var xrefQuery = new RecordingXrefQuery();
        var xrefDiffQuery = new RecordingXrefDiffQuery();
        var staticAnalyzer = new RecordingStaticAnalyzer();
        var dynamicProbe = new RecordingDynamicProbe();
        var services = new ApplicationServices(
            loader,
            new FixtureVfs(),
            [inspector],
            xrefQuery,
            _ => staticAnalyzer,
            _ => dynamicProbe,
            xrefDiffQuery: xrefDiffQuery);
        return new FacadeFixture(
            new ArcProbeToolFacade(services, "synthetic.profile.json"),
            loader,
            inspector,
            xrefQuery,
            xrefDiffQuery,
            staticAnalyzer,
            dynamicProbe);
    }

    private static McpToolRequest Request(string name, string argumentsJson)
    {
        using var document = JsonDocument.Parse(argumentsJson);
        return new McpToolRequest(name, document.RootElement.Clone());
    }

    private sealed record FacadeFixture(
        ArcProbeToolFacade Facade,
        RecordingWorkspaceLoader Loader,
        RecordingInspector Inspector,
        RecordingXrefQuery XrefQuery,
        RecordingXrefDiffQuery XrefDiffQuery,
        RecordingStaticAnalyzer StaticAnalyzer,
        RecordingDynamicProbe DynamicProbe);

    private sealed class RecordingWorkspaceLoader(WorkspaceContext workspace) : IWorkspaceLoader
    {
        public int CallCount { get; private set; }

        public List<string> ProfilePaths { get; } = [];

        public Task<WorkspaceContext> LoadAsync(
            string profilePath,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CallCount++;
            ProfilePaths.Add(profilePath);
            return Task.FromResult(workspace);
        }
    }

    private sealed class RecordingInspector : IInspector
    {
        public int CallCount { get; private set; }

        public Task<IReadOnlyList<Diagnostic>> InspectAsync(
            InspectionContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CallCount++;
            return Task.FromResult<IReadOnlyList<Diagnostic>>([]);
        }
    }

    private sealed class RecordingXrefQuery : IXrefQuery
    {
        public int CallCount { get; private set; }

        public List<XrefQuery> Queries { get; } = [];

        public Task<XrefQueryResult> QueryAsync(
            XrefQuery query,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CallCount++;
            Queries.Add(query);
            IReadOnlyDictionary<string, string> hashes = CallCount % 2 == 0
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["alpha"] = "1",
                    ["zeta"] = "2",
                }
                : new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["zeta"] = "2",
                    ["alpha"] = "1",
                };
            return Task.FromResult(new XrefQueryResult([], [], hashes));
        }
    }

    private sealed class RecordingXrefDiffQuery : IXrefDiffQuery
    {
        public List<(XrefQuery Base, XrefQuery Target)> Calls { get; } = [];

        public Task<XrefDiffResult> CompareAsync(
            XrefQuery baseQuery,
            XrefQuery targetQuery,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls.Add((baseQuery, targetQuery));
            return Task.FromResult(new XrefDiffResult([], new Dictionary<string, string>()));
        }
    }

    private sealed class RecordingStaticAnalyzer : IStaticAnalyzer
    {
        public List<StaticFunctionRequest> Requests { get; } = [];

        public Task<StaticAnalysisResult> AnalyzeAsync(
            StaticFunctionRequest request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
            return Task.FromResult(new StaticAnalysisResult(
                "nop",
                new XrefQueryResult([], [], new Dictionary<string, string>()),
                [],
                "void function(void) {}"));
        }
    }

    private sealed class RecordingDynamicProbe : IDynamicProbe
    {
        public List<ProbeSpec> Specs { get; } = [];

        public Task<ProbeCaptureResult> CaptureAsync(
            ProbeSpec spec,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Specs.Add(spec);
            return Task.FromResult(new ProbeCaptureResult(
                spec.TargetAddress,
                symbolName: null,
                detachedCleanly: true,
                [],
                []));
        }
    }

    private sealed class FixtureVfs : IReadOnlyVfs
    {
        public Task<Stream> OpenReadAsync(string virtualPath, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Stream stream = new MemoryStream([0x00, 0x08, 0x70, 0x47], writable: false);
            return Task.FromResult(stream);
        }
    }
}
