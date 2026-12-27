using ArcProbe.Adapters.Processes;
using ArcProbe.Adapters.XtractQuery;

namespace ArcProbe.Adapters.Tests.XtractQuery;

public sealed class XqCliAdapterTests
{
    private const string ExecutablePath = "C:/tools/XtractQuery.exe";
    private const string XqPath = "C:/workspace/menu.xq";

    [Fact]
    public async Task DecompileAsync_UsesSeparateProcessArgumentsAndNormalizesMappedRecords()
    {
        const string output = """
            {
              "functions": [
                {
                  "subId": "sub15470",
                  "arguments": ["screen", "index"],
                  "source": {"file": "menu.xq", "line": 12, "column": 5},
                  "calls": [
                    {"targetSubId": "sub24680", "source": {"file": "menu.xq", "line": 15, "column": 9}}
                  ],
                  "constants": [
                    {"name": "menuMode", "value": 3, "source": {"file": "menu.xq", "line": 18, "column": 11}}
                  ]
                }
              ]
            }
            """;
        var mappings = new MethodMappingStore(new Dictionary<string, string>
        {
            ["sub15470"] = "DrawMenuIcon",
            ["sub24680"] = "ResolveMenuAsset",
        });
        var runner = new FakeExternalProcessRunner(CreateResult(output));
        var adapter = new XqCliAdapter(
            ExecutablePath,
            runner,
            TimeSpan.FromSeconds(12),
            maxCapturedBytes: 8_192,
            mappings);

        var result = await adapter.DecompileAsync(XqPath, CancellationToken.None);

        var specification = Assert.Single(runner.Specifications);
        Assert.Equal(ExecutablePath, specification.ExecutablePath);
        Assert.Equal(["-o", "e", "-f", XqPath], specification.Arguments);
        Assert.Equal(TimeSpan.FromSeconds(12), specification.Timeout);
        Assert.Equal(8_192, specification.MaxCapturedBytes);

        var function = Assert.Single(result.Functions);
        Assert.Equal("sub15470", function.SubId);
        Assert.Equal("DrawMenuIcon", function.Name);
        Assert.Equal(["screen", "index"], function.Arguments);
        Assert.Equal("menu.xq", function.SourceLocation?.FilePath);
        Assert.Equal(12, function.SourceLocation?.Line);
        Assert.Equal(5, function.SourceLocation?.Column);

        var call = Assert.Single(result.Calls);
        Assert.Equal("sub15470", call.CallerSubId);
        Assert.Equal("DrawMenuIcon", call.CallerName);
        Assert.Equal("sub24680", call.TargetSubId);
        Assert.Equal("ResolveMenuAsset", call.TargetName);

        var constant = Assert.Single(result.Constants);
        Assert.Equal("menuMode", constant.Name);
        Assert.Equal("3", constant.Value);
        Assert.Equal("3", constant.RawValue);
        Assert.Equal(XtractQueryConstantKind.Number, constant.Kind);

        Assert.Equal(3, result.SourceLocations.Count);
        Assert.Equal("{\"file\": \"menu.xq\", \"line\": 12, \"column\": 5}", function.SourceLocation?.RawJson);
        Assert.Equal(output, result.RawJson);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public async Task DecompileAsync_ReturnsTypedMalformedJsonError()
    {
        const string output = "{\"functions\": [";
        var runner = new FakeExternalProcessRunner(CreateResult(output));
        var adapter = new XqCliAdapter(ExecutablePath, runner);

        var exception = await Assert.ThrowsAsync<XqCliAdapterException>(
            () => adapter.DecompileAsync(XqPath, CancellationToken.None));

        Assert.Equal(XqCliAdapterFailureKind.MalformedJson, exception.FailureKind);
        Assert.Equal(0, exception.ExitCode);
        Assert.Equal(output, exception.RawOutput);
        Assert.Equal(ExecutablePath, exception.ExecutablePath);
        Assert.IsAssignableFrom<System.Text.Json.JsonException>(exception.InnerException);
    }

    [Fact]
    public async Task DecompileAsync_RejectsDuplicateResponseProperties()
    {
        const string output = "{\"functions\":[],\"functions\":[]}";
        var adapter = new XqCliAdapter(
            ExecutablePath,
            new FakeExternalProcessRunner(CreateResult(output)));

        var exception = await Assert.ThrowsAsync<XqCliAdapterException>(
            () => adapter.DecompileAsync(XqPath, CancellationToken.None));

        Assert.Equal(XqCliAdapterFailureKind.MalformedJson, exception.FailureKind);
        Assert.Equal(output, exception.RawOutput);
    }

    [Fact]
    public async Task DecompileAsync_ReturnsTypedMalformedJsonErrorForMalformedLocation()
    {
        const string output = """
            {"functions":[{"subId":"sub15470","source":{"file":"menu.xq","line":"twelve"}}]}
            """;
        var adapter = new XqCliAdapter(
            ExecutablePath,
            new FakeExternalProcessRunner(CreateResult(output)));

        var exception = await Assert.ThrowsAsync<XqCliAdapterException>(
            () => adapter.DecompileAsync(XqPath, CancellationToken.None));

        Assert.Equal(XqCliAdapterFailureKind.MalformedJson, exception.FailureKind);
        Assert.IsType<FormatException>(exception.InnerException);
        Assert.Contains("source position", exception.InnerException?.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DecompileAsync_PreservesTopLevelRawLocationsAndAcceptsArgumentAliases()
    {
        const string output = """
            {
              "functions": [
                {"subId":"sub15470","name":"ignoredDisplayName","args":["a","b"],"constants":[1]}
              ],
              "rawSourceLocations": ["menu.xq:4:2"]
            }
            """;
        var adapter = new XqCliAdapter(
            ExecutablePath,
            new FakeExternalProcessRunner(CreateResult(output)));

        var result = await adapter.DecompileAsync(XqPath, CancellationToken.None);

        var function = Assert.Single(result.Functions);
        Assert.Equal("sub15470", function.SubId);
        Assert.Equal("sub15470", function.Name);
        Assert.Equal(["a", "b"], function.Arguments);
        var location = Assert.Single(result.SourceLocations);
        Assert.Equal("menu.xq:4:2", location.FilePath);
        Assert.Equal("\"menu.xq:4:2\"", location.RawJson);
    }

    [Fact]
    public async Task DecompileAsync_ProducesCanonicalNormalizedCollectionsIndependentOfJsonOrder()
    {
        const string firstOutput = """
            {
              "functions": [
                {
                  "subId": "sub200",
                  "arguments": ["second"],
                  "source": {"file": "b.xq", "line": 2, "column": 1}
                },
                {
                  "subId": "sub100",
                  "arguments": ["first"],
                  "source": {"file": "a.xq", "line": 1, "column": 1}
                }
              ],
              "calls": [
                {"callerSubId": "sub100", "targetSubId": "sub999"},
                {"callerSubId": "sub200", "targetSubId": "sub300"}
              ],
              "constants": [
                {"name": "zeta", "value": 2},
                {"name": "alpha", "value": 1}
              ],
              "rawSourceLocations": [
                {"file": "z.xq", "line": 1, "column": 1},
                {"file": "a.xq", "line": 1, "column": 1}
              ]
            }
            """;
        const string secondOutput = """
            {
              "functions": [
                {
                  "subId": "sub100",
                  "arguments": ["first"],
                  "source": {"file": "a.xq", "line": 1, "column": 1}
                },
                {
                  "subId": "sub200",
                  "arguments": ["second"],
                  "source": {"file": "b.xq", "line": 2, "column": 1}
                }
              ],
              "calls": [
                {"callerSubId": "sub200", "targetSubId": "sub300"},
                {"callerSubId": "sub100", "targetSubId": "sub999"}
              ],
              "constants": [
                {"name": "alpha", "value": 1},
                {"name": "zeta", "value": 2}
              ],
              "rawSourceLocations": [
                {"file": "a.xq", "line": 1, "column": 1},
                {"file": "z.xq", "line": 1, "column": 1}
              ]
            }
            """;
        var firstAdapter = new XqCliAdapter(
            ExecutablePath,
            new FakeExternalProcessRunner(CreateResult(firstOutput)));
        var secondAdapter = new XqCliAdapter(
            ExecutablePath,
            new FakeExternalProcessRunner(CreateResult(secondOutput)));

        var first = await firstAdapter.DecompileAsync(XqPath, CancellationToken.None);
        var second = await secondAdapter.DecompileAsync(XqPath, CancellationToken.None);

        Assert.Equal(ProjectFunctions(first), ProjectFunctions(second));
        Assert.Equal(first.Calls, second.Calls);
        Assert.Equal(first.Constants, second.Constants);
        Assert.Equal(first.SourceLocations, second.SourceLocations);
        Assert.Equal(first.Warnings, second.Warnings);
        Assert.Equal(["sub100", "sub200"], first.Functions.Select(function => function.SubId));
        Assert.Equal(["alpha", "zeta"], first.Constants.Select(constant => constant.Name));
        Assert.Equal(
            ["a.xq", "a.xq", "b.xq", "z.xq"],
            first.SourceLocations.Select(location => location.FilePath));
        Assert.Equal(
            ["sub100", "sub200", "sub300", "sub999"],
            first.Warnings.Select(warning => warning.Actual));
        Assert.Equal(firstOutput, first.RawJson);
        Assert.Equal(secondOutput, second.RawJson);
    }

    [Fact]
    public async Task DecompileAsync_PreservesNonZeroExternalExitCode()
    {
        var runner = new FakeExternalProcessRunner(
            new ProcessResult(23, string.Empty, "unsupported script", TimeSpan.FromMilliseconds(40), false));
        var adapter = new XqCliAdapter(ExecutablePath, runner);

        var exception = await Assert.ThrowsAsync<XqCliAdapterException>(
            () => adapter.DecompileAsync(XqPath, CancellationToken.None));

        Assert.Equal(XqCliAdapterFailureKind.NonZeroExit, exception.FailureKind);
        Assert.Equal(23, exception.ExitCode);
        Assert.Equal("unsupported script", exception.StandardError);
        Assert.Null(exception.RawOutput);
    }

    [Fact]
    public async Task DecompileAsync_ReturnsTypedTimeoutAndPreservesProcessMetadata()
    {
        var result = new ProcessResult(-1, string.Empty, string.Empty, TimeSpan.FromSeconds(2), true);
        var runner = new FakeExternalProcessRunner(result);
        var adapter = new XqCliAdapter(ExecutablePath, runner, TimeSpan.FromSeconds(2));

        var exception = await Assert.ThrowsAsync<XqCliAdapterException>(
            () => adapter.DecompileAsync(XqPath, CancellationToken.None));

        Assert.Equal(XqCliAdapterFailureKind.TimedOut, exception.FailureKind);
        Assert.Equal(-1, exception.ExitCode);
        Assert.Equal(TimeSpan.FromSeconds(2), exception.Duration);
    }

    [Fact]
    public async Task DecompileAsync_RejectsTruncatedAndOversizedOutput()
    {
        var truncated = new ProcessResult(0, "{}", string.Empty, TimeSpan.Zero, false, outputTruncated: true);
        var truncatedAdapter = new XqCliAdapter(
            ExecutablePath,
            new FakeExternalProcessRunner(truncated),
            maxCapturedBytes: 32);

        var truncatedException = await Assert.ThrowsAsync<XqCliAdapterException>(
            () => truncatedAdapter.DecompileAsync(XqPath, CancellationToken.None));
        Assert.Equal(XqCliAdapterFailureKind.OutputLimitExceeded, truncatedException.FailureKind);
        Assert.Equal(0, truncatedException.ExitCode);

        var oversized = CreateResult("{" + new string(' ', 33) + "}");
        var oversizedAdapter = new XqCliAdapter(
            ExecutablePath,
            new FakeExternalProcessRunner(oversized),
            maxCapturedBytes: 32);

        var oversizedException = await Assert.ThrowsAsync<XqCliAdapterException>(
            () => oversizedAdapter.DecompileAsync(XqPath, CancellationToken.None));
        Assert.Equal(XqCliAdapterFailureKind.OutputLimitExceeded, oversizedException.FailureKind);
    }

    [Fact]
    public async Task DecompileAsync_KeepsOriginalSubIdAndAddsWarningWhenMappingIsMissing()
    {
        const string output = """
            {"functions":[{"name":"sub15470","arguments":["a","b"],"constants":[{"value":"literal"}]}]}
            """;
        var adapter = new XqCliAdapter(
            ExecutablePath,
            new FakeExternalProcessRunner(CreateResult(output)));

        var result = await adapter.DecompileAsync(XqPath, CancellationToken.None);

        Assert.Equal("sub15470", Assert.Single(result.Functions).Name);
        var warning = Assert.Single(result.Warnings);
        Assert.Equal(MethodMappingStore.UnmappedMethodWarningCode, warning.Code);
        Assert.Equal("sub15470", warning.Actual);
    }

    [Fact]
    public async Task DecompileAsync_ForwardsCancellationWithoutInvokingProcess()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();
        var runner = new FakeExternalProcessRunner(CreateResult("{\"functions\":[]}"));
        var adapter = new XqCliAdapter(ExecutablePath, runner);

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => adapter.DecompileAsync(XqPath, source.Token));
        Assert.Empty(runner.Specifications);
    }

    [Fact]
    public async Task DecompileAsync_ObservesCancellationAfterProcessReturnsDuringNormalization()
    {
        using var source = new CancellationTokenSource();
        var functions = string.Join(
            ",",
            Enumerable.Range(0, 40_000).Select(index => $"{{\"subId\":\"sub{index:D5}\"}}"));
        var output = $"{{\"functions\":[{functions}]}}";
        var runner = new FakeExternalProcessRunner(
            CreateResult(output),
            () => source.CancelAfter(TimeSpan.FromMilliseconds(10)));
        var adapter = new XqCliAdapter(ExecutablePath, runner);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => adapter.DecompileAsync(XqPath, source.Token));

        Assert.True(runner.ProcessReturned);
        Assert.True(source.IsCancellationRequested);
    }

    private static ProcessResult CreateResult(string standardOutput)
    {
        return new ProcessResult(0, standardOutput, string.Empty, TimeSpan.FromMilliseconds(5), false);
    }

    private static (string SubId, string Name, string Arguments, XtractQuerySourceLocation? Location)[] ProjectFunctions(
        XtractQueryResult result)
    {
        return result.Functions.Select(function =>
            (
                function.SubId,
                function.Name,
                string.Join('\u001F', function.Arguments),
                function.SourceLocation)).ToArray();
    }

    private sealed class FakeExternalProcessRunner : IExternalProcessRunner
    {
        private readonly ProcessResult _result;
        private readonly Action? _onRun;

        public FakeExternalProcessRunner(ProcessResult result, Action? onRun = null)
        {
            _result = result;
            _onRun = onRun;
        }

        public List<ProcessSpec> Specifications { get; } = [];

        public bool ProcessReturned { get; private set; }

        public Task<ProcessResult> RunAsync(
            ProcessSpec specification,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Specifications.Add(specification);
            _onRun?.Invoke();
            ProcessReturned = true;
            return Task.FromResult(_result);
        }
    }
}
