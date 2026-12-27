using System.Diagnostics;
using ArcProbe.Adapters.Ghidra;
using ArcProbe.Adapters.Processes;
using ArcProbe.Domain.Diagnostics;

namespace ArcProbe.Adapters.Tests.Ghidra;

public sealed class GhidraHeadlessAdapterTests
{
    private const ulong TargetAddress = 0x004EBA0C;
    private const string CacheDirectory = "D:/synthetic/cache";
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
            scriptDirectory: "synthetic-scripts",
            cacheDirectory: CacheDirectory);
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
        var adapter = new GhidraHeadlessAdapter(
            "analyzeHeadless.bat",
            runner,
            cacheDirectory: CacheDirectory);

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
        var timeoutAdapter = new GhidraHeadlessAdapter(
            "analyzeHeadless.bat",
            timedOutRunner,
            cacheDirectory: CacheDirectory);

        var timeout = await Assert.ThrowsAsync<GhidraAdapterException>(
            () => timeoutAdapter.DecompileAsync(CreateRequest()));
        Assert.Equal(GhidraAdapterFailureKind.TimedOut, timeout.FailureKind);
        Assert.True(timeout.TimedOut);
        Assert.Equal(TimeSpan.FromSeconds(2), timeout.Duration);
        Assert.Equal("late", timeout.Diagnostic.Actual);

        var truncatedRunner = new FakeExternalProcessRunner(
            [new ProcessResult(0, "partial", string.Empty, TimeSpan.FromMilliseconds(4), false, outputTruncated: true)]);
        var outputAdapter = new GhidraHeadlessAdapter(
            "analyzeHeadless.bat",
            truncatedRunner,
            cacheDirectory: CacheDirectory);

        var outputLimit = await Assert.ThrowsAsync<GhidraAdapterException>(
            () => outputAdapter.DecompileAsync(CreateRequest()));
        Assert.Equal(GhidraAdapterFailureKind.OutputLimitExceeded, outputLimit.FailureKind);
        Assert.True(outputLimit.OutputTruncated);
        Assert.Equal("partial", outputLimit.RawOutput);
    }

    [Fact]
    public async Task DecompileAsync_MapsNonZeroExitAndRetainsStandardError()
    {
        var runner = new FakeExternalProcessRunner(
            [new ProcessResult(23, string.Empty, "script failed", TimeSpan.FromMilliseconds(5), false)]);
        var adapter = new GhidraHeadlessAdapter(
            "analyzeHeadless.bat",
            runner,
            cacheDirectory: CacheDirectory);

        var exception = await Assert.ThrowsAsync<GhidraAdapterException>(
            () => adapter.DecompileAsync(CreateRequest()));

        Assert.Equal(GhidraAdapterFailureKind.NonZeroExit, exception.FailureKind);
        Assert.Equal(23, exception.ExitCode);
        Assert.Equal(TimeSpan.FromMilliseconds(5), exception.Duration);
        Assert.Equal("script failed", exception.StandardError);
        Assert.Equal("script failed", exception.Diagnostic.Actual);
    }

    [Fact]
    public async Task DecompileAsync_CountsUtf8BytesInsteadOfTrustingOnlyTruncatedFlag()
    {
        var oversizedOutput = new string('é', 17);
        var runner = new FakeExternalProcessRunner(
            [new ProcessResult(0, oversizedOutput, string.Empty, TimeSpan.FromMilliseconds(3), false)]);
        var adapter = new GhidraHeadlessAdapter(
            "analyzeHeadless.bat",
            runner,
            maxCapturedBytes: 32,
            cacheDirectory: CacheDirectory);

        var exception = await Assert.ThrowsAsync<GhidraAdapterException>(
            () => adapter.DecompileAsync(CreateRequest()));

        Assert.Equal(GhidraAdapterFailureKind.OutputLimitExceeded, exception.FailureKind);
        Assert.Contains("34 captured bytes", exception.Message, StringComparison.Ordinal);
        Assert.Equal(oversizedOutput, exception.RawOutput);
    }

    [Fact]
    public async Task DecompileAsync_MapsRunnerExceptionAndRetainsEmbeddedProcessResult()
    {
        var processResult = new ProcessResult(
            exitCode: 9,
            "partial-output",
            "runner-stderr",
            TimeSpan.FromMilliseconds(17),
            timedOut: false,
            outputTruncated: true);
        var runnerFailure = new InvalidOperationException("runner cleanup failed");
        runnerFailure.Data["ProcessResult"] = processResult;
        var adapter = new GhidraHeadlessAdapter(
            "analyzeHeadless.bat",
            new ThrowingExternalProcessRunner(runnerFailure),
            cacheDirectory: CacheDirectory);

        var exception = await Assert.ThrowsAsync<GhidraAdapterException>(
            () => adapter.DecompileAsync(CreateRequest()));

        Assert.Equal(GhidraAdapterFailureKind.RunnerFailure, exception.FailureKind);
        Assert.Equal(9, exception.ExitCode);
        Assert.Equal(TimeSpan.FromMilliseconds(17), exception.Duration);
        Assert.Equal("runner-stderr", exception.StandardError);
        Assert.True(exception.OutputTruncated);
        Assert.Equal(processResult.StandardOutput, exception.RawOutput);
        Assert.Contains("runner cleanup failed", exception.Diagnostic.Actual, StringComparison.Ordinal);
        Assert.Same(runnerFailure, exception.InnerException);
    }

    [Fact]
    public async Task DecompileAsync_MapsStartFailureWithoutProcessResultToTypedDiagnostic()
    {
        var runnerFailure = new InvalidOperationException("could not start analyzeHeadless");
        var adapter = new GhidraHeadlessAdapter(
            "analyzeHeadless.bat",
            new ThrowingExternalProcessRunner(runnerFailure),
            cacheDirectory: CacheDirectory);

        var exception = await Assert.ThrowsAsync<GhidraAdapterException>(
            () => adapter.DecompileAsync(CreateRequest()));

        Assert.Equal(GhidraAdapterFailureKind.RunnerFailure, exception.FailureKind);
        Assert.Null(exception.ExitCode);
        Assert.Equal(TimeSpan.Zero, exception.Duration);
        Assert.Null(exception.RawOutput);
        Assert.False(exception.TimedOut);
        Assert.False(exception.OutputTruncated);
        Assert.Contains("could not start analyzeHeadless", exception.StandardError, StringComparison.Ordinal);
        Assert.Equal(GhidraHeadlessAdapter.AdapterErrorCode, exception.Diagnostic.Code);
        Assert.Same(runnerFailure, exception.InnerException);
    }

    [Fact]
    public async Task DecompileAsync_RejectsProjectDirectoryOutsideCacheBeforeInvocation()
    {
        var runner = new FakeExternalProcessRunner([CreateSuccess(GhidraJson)]);
        var adapter = new GhidraHeadlessAdapter(
            "analyzeHeadless.bat",
            runner,
            cacheDirectory: CacheDirectory);
        var outsideRequest = CreateRequest(projectDirectory: "D:/synthetic/source/ghidra-project");
        var traversalRequest = CreateRequest(projectDirectory: $"{CacheDirectory}/../source/ghidra-project");

        await Assert.ThrowsAsync<ArgumentException>(() => adapter.DecompileAsync(outsideRequest));
        await Assert.ThrowsAsync<ArgumentException>(() => adapter.DecompileAsync(traversalRequest));
        Assert.Empty(runner.Specifications);
    }

    [Fact]
    public async Task DecompileAsync_AllowsProjectLocationEqualToCacheRoot()
    {
        var runner = new FakeExternalProcessRunner([CreateSuccess(GhidraJson)]);
        var adapter = new GhidraHeadlessAdapter(
            "analyzeHeadless.bat",
            runner,
            cacheDirectory: CacheDirectory);
        var request = CreateRequest(projectDirectory: CacheDirectory);

        var result = await adapter.DecompileAsync(request);

        Assert.Equal(TargetAddress, result.Address);
        var specification = Assert.Single(runner.Specifications);
        Assert.Equal(CacheDirectory, specification.Arguments[0]);
    }

    [Fact]
    public async Task DecompileAsync_RejectsReparsePointCacheRootWithoutTouchingTarget()
    {
        var testRoot = Path.Combine(
            Path.GetTempPath(),
            "ArcProbe.Adapters.Tests",
            Guid.NewGuid().ToString("N"));
        var targetDirectory = Path.Combine(testRoot, "target");
        var linkedCacheRoot = Path.Combine(testRoot, "cache-link");
        Directory.CreateDirectory(targetDirectory);
        var sentinelPath = Path.Combine(targetDirectory, "sentinel.txt");
        await File.WriteAllTextAsync(sentinelPath, "unchanged");
        try
        {
            Assert.True(
                TryCreateDirectoryLink(linkedCacheRoot, targetDirectory),
                "The filesystem must support a symbolic link or Windows junction for this safety regression.");
            var runner = new FakeExternalProcessRunner([CreateSuccess(GhidraJson)]);
            var adapter = new GhidraHeadlessAdapter(
                "analyzeHeadless.bat",
                runner,
                cacheDirectory: linkedCacheRoot);
            var request = CreateRequest(
                projectDirectory: Path.Combine(linkedCacheRoot, "ghidra-project"));

            await Assert.ThrowsAsync<InvalidOperationException>(
                () => adapter.DecompileAsync(request));
            Assert.Throws<InvalidOperationException>(
                () => GhidraCachePathPolicy.ValidateCacheRoot(linkedCacheRoot));
            Assert.Empty(runner.Specifications);
            Assert.False(Directory.Exists(Path.Combine(targetDirectory, "ghidra-project")));
            Assert.Equal("unchanged", await File.ReadAllTextAsync(sentinelPath));

            var regularCacheRoot = Path.Combine(testRoot, "regular-cache");
            var linkedDescendant = Path.Combine(regularCacheRoot, "linked-descendant");
            Directory.CreateDirectory(regularCacheRoot);
            Assert.True(TryCreateDirectoryLink(linkedDescendant, targetDirectory));
            var descendantAdapter = new GhidraHeadlessAdapter(
                "analyzeHeadless.bat",
                runner,
                cacheDirectory: regularCacheRoot);
            var descendantRequest = CreateRequest(
                projectDirectory: Path.Combine(linkedDescendant, "ghidra-project"));

            await Assert.ThrowsAsync<InvalidOperationException>(
                () => descendantAdapter.DecompileAsync(descendantRequest));
            Assert.Empty(runner.Specifications);

            var linkedAncestor = Path.Combine(testRoot, "linked-ancestor");
            Assert.True(TryCreateDirectoryLink(linkedAncestor, targetDirectory));
            var ancestorCacheRoot = Path.Combine(linkedAncestor, "cache");
            var ancestorAdapter = new GhidraHeadlessAdapter(
                "analyzeHeadless.bat",
                runner,
                cacheDirectory: ancestorCacheRoot);
            var ancestorRequest = CreateRequest(projectDirectory: ancestorCacheRoot);

            await Assert.ThrowsAsync<InvalidOperationException>(
                () => ancestorAdapter.DecompileAsync(ancestorRequest));
            Assert.Empty(runner.Specifications);

            Assert.False(Directory.Exists(Path.Combine(targetDirectory, "cache")));
            Assert.Equal("unchanged", await File.ReadAllTextAsync(sentinelPath));
        }
        finally
        {
            Directory.Delete(testRoot, recursive: true);
        }
    }

    [Fact]
    public async Task DecompileAsync_RejectsMissingCacheDirectoryBeforeInvocation()
    {
        var runner = new FakeExternalProcessRunner([CreateSuccess(GhidraJson)]);
        var adapter = new GhidraHeadlessAdapter("analyzeHeadless.bat", runner);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => adapter.DecompileAsync(CreateRequest()));

        Assert.Contains("cache directory", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(runner.Specifications);
    }

    [Fact]
    public async Task DecompileAsync_ObservesCancellationRaisedByCacheReadProcessAndCacheWrite()
    {
        var readRequest = CreateRequest();
        using (var readCancellation = new CancellationTokenSource())
        {
            var readCache = new InMemoryCache
            {
                CachedResult = CreateResult(),
                OnGet = readCancellation.Cancel,
            };
            var runner = new FakeExternalProcessRunner([CreateSuccess(GhidraJson)]);
            var adapter = new GhidraHeadlessAdapter("analyzeHeadless.bat", runner, readCache);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => adapter.DecompileAsync(readRequest, readCancellation.Token));
            Assert.Empty(runner.Specifications);
        }

        using (var processCancellation = new CancellationTokenSource())
        {
            var runner = new CancelingExternalProcessRunner(
                processCancellation,
                CreateSuccess(GhidraJson));
            var adapter = new GhidraHeadlessAdapter(
                "analyzeHeadless.bat",
                runner,
                cacheDirectory: CacheDirectory);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => adapter.DecompileAsync(readRequest, processCancellation.Token));
            Assert.Equal(1, runner.RunCount);
        }

        using (var writeCancellation = new CancellationTokenSource())
        {
            var writeCache = new InMemoryCache { OnPut = writeCancellation.Cancel };
            var runner = new FakeExternalProcessRunner([CreateSuccess(GhidraJson)]);
            var adapter = new GhidraHeadlessAdapter("analyzeHeadless.bat", runner, writeCache);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => adapter.DecompileAsync(readRequest, writeCancellation.Token));
            Assert.Single(runner.Specifications);
            Assert.Equal(1, writeCache.PutCount);
        }
    }

    private static GhidraRequest CreateRequest(string? projectDirectory = null) =>
        new(
            projectDirectory ?? $"{CacheDirectory}/ghidra-project",
            "D:/synthetic/code.bin",
            TargetAddress,
            inputSha256: new string('a', 64),
            ghidraVersion: "12.2",
            symbolsHash: new string('b', 64),
            requestOptions: new Dictionary<string, string> { ["decompiler"] = "normal" });

    private static ProcessResult CreateSuccess(string output) =>
        new(0, output, string.Empty, TimeSpan.FromMilliseconds(12), timedOut: false);

    private static bool TryCreateDirectoryLink(string linkPath, string targetPath)
    {
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            if (!OperatingSystem.IsWindows())
            {
                return false;
            }
        }

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            startInfo.ArgumentList.Add("/d");
            startInfo.ArgumentList.Add("/c");
            startInfo.ArgumentList.Add("mklink");
            startInfo.ArgumentList.Add("/J");
            startInfo.ArgumentList.Add(linkPath);
            startInfo.ArgumentList.Add(targetPath);
            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return false;
            }

            if (!process.WaitForExit(5000))
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
                return false;
            }

            return process.ExitCode == 0 && Directory.Exists(linkPath);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }

    private static GhidraResult CreateResult() =>
        new(
            TargetAddress,
            new GhidraFunctionMetadata("MenuIcon_Update", "void MenuIcon_Update(void)", "void", "__cdecl", false),
            "void MenuIcon_Update(void)\n{\n}",
            [new GhidraLocalType("MenuIconState", "struct MenuIconState;")]);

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

    private sealed class ThrowingExternalProcessRunner(Exception failure) : IExternalProcessRunner
    {
        public Task<ProcessResult> RunAsync(
            ProcessSpec specification,
            CancellationToken cancellationToken = default)
        {
            return Task.FromException<ProcessResult>(failure);
        }
    }

    private sealed class CancelingExternalProcessRunner(
        CancellationTokenSource cancellationSource,
        ProcessResult result) : IExternalProcessRunner
    {
        public int RunCount { get; private set; }

        public Task<ProcessResult> RunAsync(
            ProcessSpec specification,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RunCount++;
            cancellationSource.Cancel();
            return Task.FromResult(result);
        }
    }

    private sealed class InMemoryCache : IGhidraAnalysisCache
    {
        public string CacheDirectory => GhidraHeadlessAdapterTests.CacheDirectory;

        public GhidraResult? CachedResult { get; set; }

        public Action? OnGet { get; set; }

        public Action? OnPut { get; set; }

        public int PutCount { get; private set; }

        public Task<GhidraResult?> GetAsync(
            GhidraRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            OnGet?.Invoke();
            return Task.FromResult(CachedResult);
        }

        public Task PutAsync(
            GhidraRequest request,
            GhidraResult result,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            OnPut?.Invoke();
            CachedResult = result;
            PutCount++;
            return Task.CompletedTask;
        }
    }
}
