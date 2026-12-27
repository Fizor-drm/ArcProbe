using ArcProbe.Adapters.Ghidra;
using ArcProbe.Adapters.Processes;
using ArcProbe.Domain.Diagnostics;

namespace ArcProbe.Adapters.Tests.Ghidra;

public sealed class GhidraHeadlessAdapterTests
{
    private const ulong TargetAddress = 0x004EBA0C;
    private const string GhidraJson =
        "{" +
        "\"address\":\"0x004EBA0C\"," +
        "\"function\":{\"name\":\"MenuIcon_Update\",\"signature\":\"void MenuIcon_Update(void)\"," +
        "\"returnType\":\"void\",\"callingConvention\":\"__cdecl\",\"isThunk\":false}," +
        "\"pseudocode\":\"void MenuIcon_Update(void)\\n{\\n}\"," +
        "\"localTypes\":[{\"name\":\"MenuIconState\",\"declaration\":\"struct MenuIconState;\"}]" +
        "}";

    [Fact]
    public async Task DecompileAsync_PassesInvocationPartsSeparatelyAndParsesDocumentedFields()
    {
        var runner = new FakeExternalProcessRunner([CreateSuccess(GhidraJson)]);
        var adapter = new GhidraHeadlessAdapter(
            "analyzeHeadless.bat",
            runner,
            timeout: TimeSpan.FromSeconds(7),
            maxCapturedBytes: 4096,
            projectName: "SyntheticProject",
            postScriptName: "SyntheticDecompile.py",
            scriptDirectory: "synthetic-scripts");
        var request = CreateRequest();

        var result = await adapter.DecompileAsync(request);

        Assert.Equal(TargetAddress, result.Address);
        Assert.Equal("MenuIcon_Update", result.Function.Name);
        Assert.Equal("void MenuIcon_Update(void)", result.Function.Signature);
        Assert.Equal("void", result.Function.ReturnType);
        Assert.Equal("__cdecl", result.Function.CallingConvention);
        Assert.False(result.Function.IsThunk);
        Assert.Equal("void MenuIcon_Update(void)\n{\n}", result.Pseudocode);
        Assert.Equal("struct MenuIconState;", Assert.Single(result.LocalTypes).Declaration);

        var specification = Assert.Single(runner.Specifications);
        Assert.Equal("analyzeHeadless.bat", specification.ExecutablePath);
        Assert.Equal(request.ProjectDirectory, specification.Arguments[0]);
        Assert.Equal("-import", specification.Arguments[2]);
        Assert.Equal(request.BinaryPath, specification.Arguments[3]);
        Assert.Equal("synthetic-scripts", specification.Arguments[5]);
        Assert.Equal("-postScript", specification.Arguments[6]);
        Assert.Equal("SyntheticDecompile.py", specification.Arguments[7]);
        Assert.Equal("0x004EBA0C", specification.Arguments[^1]);
        Assert.Equal(TimeSpan.FromSeconds(7), specification.Timeout);
        Assert.Equal(4096, specification.MaxCapturedBytes);
        Assert.DoesNotContain(
            specification.Arguments,
            argument => argument.Contains(request.ProjectDirectory, StringComparison.Ordinal) &&
                argument.Contains(request.BinaryPath, StringComparison.Ordinal));
    }

    [Fact]
    public async Task DecompileAsync_UsesCacheBeforeInvokingExternalProcess()
    {
        var cache = new InMemoryCache();
        var runner = new FakeExternalProcessRunner([CreateSuccess(GhidraJson)]);
        var adapter = new GhidraHeadlessAdapter("analyzeHeadless.bat", runner, cache);
        var request = CreateRequest();

        var first = await adapter.DecompileAsync(request);
        var second = await adapter.DecompileAsync(request);

        Assert.Single(runner.Specifications);
        Assert.Equal(TargetAddress, second.Address);
        Assert.Equal(first.Pseudocode, second.Pseudocode);
        Assert.Equal(1, cache.PutCount);
    }

    [Fact]
    public async Task DecompileAsync_RetainsRawMalformedOutputInTypedDiagnostic()
    {
        const string malformed = "{\"address\":\"0x004EBA0C\",\"function\":{\"name\":\"OnlyName\"}}";
        var runner = new FakeExternalProcessRunner([CreateSuccess(malformed)]);
        var adapter = new GhidraHeadlessAdapter("analyzeHeadless.bat", runner);

        var exception = await Assert.ThrowsAsync<GhidraAdapterException>(
            () => adapter.DecompileAsync(CreateRequest()));

        Assert.Equal(GhidraAdapterFailureKind.MalformedJson, exception.FailureKind);
        Assert.Equal(malformed, exception.RawOutput);
        Assert.Equal(malformed, exception.Diagnostic.Actual);
        Assert.Equal(GhidraHeadlessAdapter.AdapterErrorCode, exception.Diagnostic.Code);
        Assert.Equal(DiagnosticSeverity.Error, exception.Diagnostic.Severity);
    }

    [Fact]
    public async Task DecompileAsync_MapsTimeoutAndOutputLimitToTypedFailures()
    {
        var timedOutRunner = new FakeExternalProcessRunner(
            [new ProcessResult(-1, "partial", "late", TimeSpan.FromSeconds(2), timedOut: true)]);
        var timeoutAdapter = new GhidraHeadlessAdapter("analyzeHeadless.bat", timedOutRunner);

        var timeout = await Assert.ThrowsAsync<GhidraAdapterException>(
            () => timeoutAdapter.DecompileAsync(CreateRequest()));
        Assert.Equal(GhidraAdapterFailureKind.TimedOut, timeout.FailureKind);
        Assert.Equal("late", timeout.Diagnostic.Actual);

        var truncatedRunner = new FakeExternalProcessRunner(
            [new ProcessResult(0, "partial", string.Empty, TimeSpan.FromMilliseconds(4), false, outputTruncated: true)]);
        var outputAdapter = new GhidraHeadlessAdapter("analyzeHeadless.bat", truncatedRunner);

        var outputLimit = await Assert.ThrowsAsync<GhidraAdapterException>(
            () => outputAdapter.DecompileAsync(CreateRequest()));
        Assert.Equal(GhidraAdapterFailureKind.OutputLimitExceeded, outputLimit.FailureKind);
        Assert.Equal("partial", outputLimit.RawOutput);
    }

    [Fact]
    public async Task DecompileAsync_MapsNonZeroExitAndRetainsStandardError()
    {
        var runner = new FakeExternalProcessRunner(
            [new ProcessResult(23, string.Empty, "script failed", TimeSpan.FromMilliseconds(5), false)]);
        var adapter = new GhidraHeadlessAdapter("analyzeHeadless.bat", runner);

        var exception = await Assert.ThrowsAsync<GhidraAdapterException>(
            () => adapter.DecompileAsync(CreateRequest()));

        Assert.Equal(GhidraAdapterFailureKind.NonZeroExit, exception.FailureKind);
        Assert.Equal(23, exception.ExitCode);
        Assert.Equal("script failed", exception.StandardError);
        Assert.Equal("script failed", exception.Diagnostic.Actual);
    }

    private static GhidraRequest CreateRequest() =>
        new(
            "D:/synthetic/ghidra-project",
            "D:/synthetic/code.bin",
            TargetAddress,
            inputSha256: new string('a', 64),
            ghidraVersion: "12.2",
            symbolsHash: new string('b', 64),
            requestOptions: new Dictionary<string, string> { ["decompiler"] = "normal" });

    private static ProcessResult CreateSuccess(string output) =>
        new(0, output, string.Empty, TimeSpan.FromMilliseconds(12), timedOut: false);

    private sealed class FakeExternalProcessRunner(IEnumerable<ProcessResult> results) : IExternalProcessRunner
    {
        private readonly Queue<ProcessResult> _results = new(results);

        public List<ProcessSpec> Specifications { get; } = [];

        public Task<ProcessResult> RunAsync(
            ProcessSpec specification,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Specifications.Add(specification);
            return Task.FromResult(_results.Dequeue());
        }
    }

    private sealed class InMemoryCache : IGhidraAnalysisCache
    {
        private GhidraResult? _result;

        public int PutCount { get; private set; }

        public Task<GhidraResult?> GetAsync(
            GhidraRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(_result);
        }

        public Task PutAsync(
            GhidraRequest request,
            GhidraResult result,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _result = result;
            PutCount++;
            return Task.CompletedTask;
        }
    }
}
