using ArcProbe.Adapters.Gdb;
using ArcProbe.Application.Composition;
using ArcProbe.Application.UseCases;
using ArcProbe.Application.Workspace;
using ArcProbe.Domain.Addresses;
using ArcProbe.Domain.Contracts;
using ArcProbe.Domain.Diagnostics;
using ArcProbe.Domain.Workspace;
using ArcProbe.Tests.Synthetic.Gdb;

namespace ArcProbe.Application.Tests.UseCases;

public sealed class CaptureDynamicProbeUseCaseTests
{
    [Fact]
    public async Task ExecutePassesProfileTimeoutAndSpecAndMarksDirtyDetachAsEnvironmentError()
    {
        var workspace = UseCaseTestData.CreateWorkspace(timeoutSeconds: 17);
        var spec = CreateSpec();
        var hit = new ProbeCaptureHit(
            0,
            DateTimeOffset.UnixEpoch,
            Address3DS.FromUInt32(0x2000),
            new Dictionary<string, string> { ["r0"] = "1" },
            Address3DS.FromUInt32(2),
            heapContext: null);
        var existing = new Diagnostic(
            "GDB_DETACH_FAILED",
            DiagnosticSeverity.Error,
            "GDB/MI cleanup",
            "clean detach",
            "detach failed",
            "restart the target");
        var probe = new RecordingProbe(new ProbeCaptureResult(
            spec.TargetAddress,
            "SyntheticFunction",
            detachedCleanly: false,
            [hit],
            [existing]));
        GdbStubSettings? capturedSettings = null;
        var useCase = new CaptureDynamicProbeUseCase(
            new FixtureWorkspaceLoader(workspace),
            settings =>
            {
                capturedSettings = settings;
                return probe;
            });

        var result = await useCase.ExecuteAsync(workspace, spec, CancellationToken.None);

        Assert.NotNull(capturedSettings);
        Assert.Equal(17, capturedSettings.DefaultTimeoutSec);
        Assert.Same(spec, Assert.Single(probe.Specs));
        Assert.False(result.DetachedCleanly);
        Assert.Equal("SyntheticFunction", result.SymbolName);
        Assert.Same(hit, Assert.Single(result.Hits));
        Assert.Same(existing, result.Diagnostics[0]);
        var environmentError = result.Diagnostics[^1];
        Assert.Equal("L5-ENV-001", environmentError.Code);
        Assert.Equal(DiagnosticSeverity.Error, environmentError.Severity);
    }

    [Fact]
    public async Task ExecuteReturnsCleanResultWithoutChangingCleanupStatusOrDiagnostics()
    {
        var workspace = UseCaseTestData.CreateWorkspace();
        var spec = CreateSpec();
        var expected = new ProbeCaptureResult(
            spec.TargetAddress,
            symbolName: null,
            detachedCleanly: true,
            hits: [],
            diagnostics: []);
        var useCase = new CaptureDynamicProbeUseCase(
            new FixtureWorkspaceLoader(workspace),
            _ => new RecordingProbe(expected));

        var result = await useCase.ExecuteAsync(workspace, spec, CancellationToken.None);

        Assert.Same(expected, result);
        Assert.True(result.DetachedCleanly);
    }

    [Fact]
    public async Task ExecuteMapsProbeFailureToEnvironmentResultWithDirtyCleanupStatus()
    {
        var workspace = UseCaseTestData.CreateWorkspace();
        var spec = CreateSpec();
        var failure = new GdbMiAdapterException(
            GdbMiAdapterFailureKind.ProcessNotStarted,
            "Synthetic process failure.",
            command: null,
            response: null);
        var useCase = new CaptureDynamicProbeUseCase(
            new FixtureWorkspaceLoader(workspace),
            _ => new FailingProbe(failure));

        var result = await useCase.ExecuteAsync(workspace, spec, CancellationToken.None);

        Assert.False(result.DetachedCleanly);
        Assert.Empty(result.Hits);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("L5-ADAPTER-001", diagnostic.Code);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
    }

    [Fact]
    public async Task ExecutePreservesCleanupDiagnosticsWhenCaptureAndCleanupFailTogether()
    {
        await using var server = new MockGdbMiServer(
            new MockGdbMiServerOptions(
                MockGdbMiScenario.NormalHit,
                FailBreakInsert: true,
                FailBreakDelete: true));
        var workspace = UseCaseTestData.CreateWorkspace();
        var services = ApplicationServices.CreateProduction(
            workspace.Profile,
            new EmptyVfs(),
            _ => throw new InvalidOperationException("The static analyzer is unused."),
            server);

        var result = await services.CaptureDynamicProbe.ExecuteAsync(
            workspace,
            CreateSpec(),
            CancellationToken.None);

        Assert.False(result.DetachedCleanly);
        Assert.Empty(result.Hits);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "L5-ADAPTER-001");
        Assert.Contains(
            result.Diagnostics,
            diagnostic => diagnostic.Code == "GDB_CLEANUP_DIAGNOSTIC" &&
                          diagnostic.Actual.Contains("breakpoint deletion", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "GDB_CLEANUP_FAILED");
        Assert.All(
            result.Diagnostics,
            diagnostic => Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity));
        Assert.Contains(
            server.Commands,
            command => command.EndsWith("-break-delete", StringComparison.Ordinal));
        Assert.Contains(
            server.Commands,
            command => command.EndsWith("-target-detach", StringComparison.Ordinal));
        Assert.True(server.ProcessTerminationRequested);
    }

    [Fact]
    public async Task ExecuteMapsProfileValidationFailureAndCancellationToStableDiagnostics()
    {
        var spec = CreateSpec();
        var validation = new WorkspaceProfileValidationException("gdbStub.defaultTimeoutSec", "Invalid timeout.");
        var validationUseCase = new CaptureDynamicProbeUseCase(
            new FailingWorkspaceLoader(validation),
            _ => new RecordingProbe(new ProbeCaptureResult(spec.TargetAddress, null, true, [], [])));

        var validationResult = await validationUseCase.ExecuteAsync(
            "synthetic.profile.json",
            spec,
            CancellationToken.None);
        var cancellationUseCase = new CaptureDynamicProbeUseCase(
            new FixtureWorkspaceLoader(UseCaseTestData.CreateWorkspace()),
            _ => new FailingProbe(new OperationCanceledException("Synthetic cancellation.")));
        var cancellationResult = await cancellationUseCase.ExecuteAsync(
            UseCaseTestData.CreateWorkspace(),
            spec,
            CancellationToken.None);

        Assert.False(validationResult.DetachedCleanly);
        Assert.Equal("L5-PROFILE-001", Assert.Single(validationResult.Diagnostics).Code);
        Assert.False(cancellationResult.DetachedCleanly);
        Assert.Equal("L5-CANCEL-001", Assert.Single(cancellationResult.Diagnostics).Code);
    }

    private static ProbeSpec CreateSpec() =>
        new(
            Address3DS.FromUInt32(0x004EBA0C),
            ProbeInstructionSet.Arm,
            condition: null,
            maxHits: 2,
            registers: ["r4"],
            memoryDumps: [],
            captureReturn: true);

    private sealed class FixtureWorkspaceLoader(WorkspaceContext workspace) : IWorkspaceLoader
    {
        public Task<WorkspaceContext> LoadAsync(string profilePath, CancellationToken cancellationToken) =>
            Task.FromResult(workspace);
    }

    private sealed class FailingWorkspaceLoader(Exception failure) : IWorkspaceLoader
    {
        public Task<WorkspaceContext> LoadAsync(string profilePath, CancellationToken cancellationToken) =>
            Task.FromException<WorkspaceContext>(failure);
    }

    private sealed class RecordingProbe(ProbeCaptureResult result) : IDynamicProbe
    {
        public List<ProbeSpec> Specs { get; } = [];

        public Task<ProbeCaptureResult> CaptureAsync(ProbeSpec spec, CancellationToken cancellationToken)
        {
            Specs.Add(spec);
            return Task.FromResult(result);
        }
    }

    private sealed class FailingProbe(Exception failure) : IDynamicProbe
    {
        public Task<ProbeCaptureResult> CaptureAsync(ProbeSpec spec, CancellationToken cancellationToken) =>
            Task.FromException<ProbeCaptureResult>(failure);
    }

    private sealed class EmptyVfs : IReadOnlyVfs
    {
        public Task<Stream> OpenReadAsync(string virtualPath, CancellationToken cancellationToken) =>
            Task.FromException<Stream>(new FileNotFoundException(virtualPath, virtualPath));
    }
}
