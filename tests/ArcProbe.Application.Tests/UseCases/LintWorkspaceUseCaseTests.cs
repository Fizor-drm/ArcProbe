using ArcProbe.Adapters.Gdb;
using ArcProbe.Application.UseCases;
using ArcProbe.Application.Workspace;
using ArcProbe.Domain.Contracts;
using ArcProbe.Domain.Diagnostics;
using ArcProbe.Domain.Workspace;

namespace ArcProbe.Application.Tests.UseCases;

public sealed class LintWorkspaceUseCaseTests
{
    [Fact]
    public async Task ExecuteAggregatesConfiguredInspectorDiagnosticsInConfigurationOrder()
    {
        var workspace = UseCaseTestData.CreateWorkspace();
        var vfs = new FixtureVfs();
        var warning = Diagnostic("SYNTHETIC-WARNING", DiagnosticSeverity.Warning);
        var error = Diagnostic("SYNTHETIC-ERROR", DiagnosticSeverity.Error);
        var info = Diagnostic("SYNTHETIC-INFO", DiagnosticSeverity.Info);
        var first = new RecordingInspector([warning, error]);
        var second = new RecordingInspector([info]);
        var useCase = new LintWorkspaceUseCase(
            new FixtureWorkspaceLoader(workspace),
            [first, second]);

        var result = await useCase.ExecuteAsync(
            workspace,
            vfs,
            "synthetic/cfg.bin",
            CancellationToken.None);

        Assert.Equal("FAILED", result.Status);
        Assert.Equal(1, result.ErrorCount);
        Assert.Equal(1, result.WarningCount);
        Assert.Equal([warning, error, info], result.Diagnostics);
        Assert.Same(warning, result.Diagnostics[0]);
        Assert.Same(error, result.Diagnostics[1]);
        Assert.Same(info, result.Diagnostics[2]);
        Assert.Equal(
            ["synthetic/cfg.bin", "synthetic/cfg.bin"],
            first.Contexts.Concat(second.Contexts).Select(context => context.VirtualPath));
        Assert.All(first.Contexts.Concat(second.Contexts), context => Assert.Same(vfs, context.Vfs));
    }

    [Fact]
    public async Task ExecuteLoadsProfileAndMapsValidationFailureToStableDiagnostic()
    {
        var loader = new FailingWorkspaceLoader(
            new WorkspaceProfileValidationException("gdbStub.port", "The port is invalid."));
        var useCase = new LintWorkspaceUseCase(loader, []);

        var result = await useCase.ExecuteAsync(
            "synthetic.profile.json",
            new FixtureVfs(),
            "synthetic/cfg.bin",
            CancellationToken.None);

        Assert.Equal("FAILED", result.Status);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("L5-PROFILE-001", diagnostic.Code);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal("gdbStub.port", diagnostic.Location);
    }

    [Fact]
    public async Task ExecuteMapsAdapterFailureAndContinuesWithRemainingInspectors()
    {
        var workspace = UseCaseTestData.CreateWorkspace();
        var failure = new GdbMiAdapterException(
            GdbMiAdapterFailureKind.ConnectionFailed,
            "Synthetic connection failure.",
            command: null,
            response: null);
        var successful = new RecordingInspector(
            [Diagnostic("SYNTHETIC-OK", DiagnosticSeverity.Info)]);
        var useCase = new LintWorkspaceUseCase(
            new FixtureWorkspaceLoader(workspace),
            [new FailingInspector(failure), successful]);

        var result = await useCase.ExecuteAsync(
            workspace,
            new FixtureVfs(),
            "synthetic/cfg.bin",
            CancellationToken.None);

        Assert.Equal("FAILED", result.Status);
        Assert.Equal(2, result.Diagnostics.Count);
        Assert.Equal("L5-ADAPTER-001", result.Diagnostics[0].Code);
        Assert.Equal(DiagnosticSeverity.Error, result.Diagnostics[0].Severity);
        Assert.Equal("SYNTHETIC-OK", result.Diagnostics[1].Code);
    }

    [Fact]
    public async Task ExecuteMapsCancellationToStableDiagnostic()
    {
        var workspace = UseCaseTestData.CreateWorkspace();
        var useCase = new LintWorkspaceUseCase(
            new FixtureWorkspaceLoader(workspace),
            [new FailingInspector(new OperationCanceledException("Synthetic cancellation."))]);

        var result = await useCase.ExecuteAsync(
            workspace,
            new FixtureVfs(),
            "synthetic/cfg.bin",
            CancellationToken.None);

        Assert.Equal("FAILED", result.Status);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("L5-CANCEL-001", diagnostic.Code);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
    }

    private static Diagnostic Diagnostic(string code, DiagnosticSeverity severity) =>
        new(code, severity, "memory://synthetic#0x0", "expected", "actual", "synthetic remediation");

    private sealed class FixtureVfs : IReadOnlyVfs
    {
        public Task<Stream> OpenReadAsync(string virtualPath, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Stream stream = new MemoryStream([0x01], writable: false);
            return Task.FromResult(stream);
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

    private sealed class FailingWorkspaceLoader(Exception failure) : IWorkspaceLoader
    {
        public Task<WorkspaceContext> LoadAsync(string profilePath, CancellationToken cancellationToken) =>
            Task.FromException<WorkspaceContext>(failure);
    }

    private sealed class RecordingInspector(IReadOnlyList<Diagnostic> diagnostics) : IInspector
    {
        public List<InspectionContext> Contexts { get; } = [];

        public Task<IReadOnlyList<Diagnostic>> InspectAsync(
            InspectionContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Contexts.Add(context);
            return Task.FromResult(diagnostics);
        }
    }

    private sealed class FailingInspector(Exception failure) : IInspector
    {
        public Task<IReadOnlyList<Diagnostic>> InspectAsync(
            InspectionContext context,
            CancellationToken cancellationToken) =>
            Task.FromException<IReadOnlyList<Diagnostic>>(failure);
    }
}
