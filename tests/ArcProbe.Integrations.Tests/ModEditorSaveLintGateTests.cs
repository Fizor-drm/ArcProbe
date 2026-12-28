using System.Text;
using ArcProbe.Application.UseCases;
using ArcProbe.Application.Workspace;
using ArcProbe.Domain.Contracts;
using ArcProbe.Domain.Diagnostics;
using ArcProbe.Domain.Workspace;
using ArcProbe.Integrations.Save;

namespace ArcProbe.Integrations.Tests;

public sealed class ModEditorSaveLintGateTests
{
    [Fact]
    public async Task CheckAsyncAllowsCleanLintAndPreservesDiagnostics()
    {
        var warning = Diagnostic("SYNTHETIC-WARNING", DiagnosticSeverity.Warning);
        var info = Diagnostic("SYNTHETIC-INFO", DiagnosticSeverity.Info);
        var inspector = new RecordingInspector([warning, info]);
        var gate = CreateGate(CreateWorkspace(), inspector);

        await WithTargetArchiveAsync(async archivePath =>
        {
            var decision = await gate.CheckAsync(
                CreateRequest(archivePath, "transaction-clean"),
                CancellationToken.None);

            Assert.Equal(SaveLintDecisionKind.Allow, decision.Kind);
            Assert.Equal([warning, info], decision.Diagnostics);
        });
    }

    [Fact]
    public async Task CheckAsyncBlocksAnyErrorDiagnostic()
    {
        var error = Diagnostic("SYNTHETIC-ERROR", DiagnosticSeverity.Error);
        var inspector = new RecordingInspector([error]);
        var gate = CreateGate(CreateWorkspace(), inspector);

        await WithTargetArchiveAsync(async archivePath =>
        {
            var decision = await gate.CheckAsync(
                CreateRequest(archivePath, "transaction-block"),
                CancellationToken.None);

            Assert.Equal(SaveLintDecisionKind.Block, decision.Kind);
            Assert.Equal([error], decision.Diagnostics);
        });
    }

    [Fact]
    public async Task CheckAsyncReturnsEnvironmentFailureForProfileFailure()
    {
        var failure = new WorkspaceProfileValidationException(
            "externalTools.armGdbExe",
            "The required external tool is unavailable.");
        var useCase = new LintWorkspaceUseCase(
            new FailingWorkspaceLoader(failure),
            []);
        var gate = new ModEditorSaveLintGate(useCase);

        await WithTargetArchiveAsync(async archivePath =>
        {
            var decision = await gate.CheckAsync(
                CreateRequest(archivePath, "transaction-profile"),
                CancellationToken.None);

            Assert.Equal(SaveLintDecisionKind.EnvironmentFailure, decision.Kind);
            var diagnostic = Assert.Single(decision.Diagnostics);
            Assert.Equal(WorkspaceProfileValidationException.DefaultCode, diagnostic.Code);
            Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        });
    }

    [Fact]
    public async Task CheckAsyncReturnsEnvironmentFailureForRequiredAdapterFailure()
    {
        var adapterDiagnostic = new Diagnostic(
            UseCaseDiagnostics.AdapterErrorCode,
            DiagnosticSeverity.Error,
            "synthetic-adapter.exe",
            "workspace lint completes without an adapter failure",
            "Unavailable: The required adapter could not be started.",
            "Configure the adapter and retry.");
        var inspector = new FailingInspector(
            new ApplicationOperationException(adapterDiagnostic, new IOException("Unavailable.")));
        var gate = CreateGate(CreateWorkspace(), inspector);

        await WithTargetArchiveAsync(async archivePath =>
        {
            var decision = await gate.CheckAsync(
                CreateRequest(archivePath, "transaction-adapter"),
                CancellationToken.None);

            Assert.Equal(SaveLintDecisionKind.EnvironmentFailure, decision.Kind);
            Assert.Equal([adapterDiagnostic], decision.Diagnostics);
        });
    }

    [Fact]
    public async Task CheckAsyncTurnsAnUnknownLintExceptionIntoAStableEnvironmentFailure()
    {
        var useCase = new LintWorkspaceUseCase(
            new FailingWorkspaceLoader(
                new InvalidProgramException("Synthetic unknown lint failure.")),
            []);
        var gate = new ModEditorSaveLintGate(useCase);

        await WithTargetArchiveAsync(async archivePath =>
        {
            var request = CreateRequest(archivePath, "transaction-unknown");
            var first = await gate.CheckAsync(request, CancellationToken.None);
            var second = await gate.CheckAsync(request, CancellationToken.None);

            Assert.Equal(SaveLintDecisionKind.EnvironmentFailure, first.Kind);
            Assert.Equal(first.Kind, second.Kind);
            Assert.Equal(first.Diagnostics, second.Diagnostics);
            var diagnostic = Assert.Single(first.Diagnostics);
            Assert.Equal(ModEditorSaveLintGate.UnknownFailureCode, diagnostic.Code);
            Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
            Assert.Contains(
                "InvalidProgramException",
                diagnostic.Actual,
                StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task CheckAsyncForwardsOptionalIpsPathToLintWorkspace()
    {
        string? capturedIpsPath = null;
        var useCase = new LintWorkspaceUseCase(
            new FixtureWorkspaceLoader(CreateWorkspace()),
            [new RecordingInspector([])],
            (ipsPath, cancellationToken) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                capturedIpsPath = ipsPath;
                return Task.FromResult(Encoding.ASCII.GetBytes("PATCHEOF"));
            });
        var gate = new ModEditorSaveLintGate(useCase);

        await WithTargetArchiveAsync(async archivePath =>
        {
            var decision = await gate.CheckAsync(
                new SaveLintRequest(
                    "synthetic.profile.json",
                    archivePath,
                    "synthetic/code.ips",
                    "transaction-ips"),
                CancellationToken.None);

            Assert.Equal(SaveLintDecisionKind.Allow, decision.Kind);
            Assert.Equal("synthetic/code.ips", capturedIpsPath);
        }, fileName: "code.bin");
    }

    [Fact]
    public async Task CheckAsyncIsDeterministicAndReadOnlyWhenRepeatedForOneTransaction()
    {
        var error = Diagnostic("SYNTHETIC-ERROR", DiagnosticSeverity.Error);
        var inspector = new RecordingInspector([error]);
        var gate = CreateGate(CreateWorkspace(), inspector);

        await WithTargetArchiveAsync(async archivePath =>
        {
            var originalBytes = await File.ReadAllBytesAsync(archivePath);
            var originalWriteTime = File.GetLastWriteTimeUtc(archivePath);
            var request = CreateRequest(archivePath, "transaction-repeat");

            var first = await gate.CheckAsync(request, CancellationToken.None);
            var second = await gate.CheckAsync(request, CancellationToken.None);

            Assert.Equal(SaveLintDecisionKind.Block, first.Kind);
            Assert.Equal(first.Kind, second.Kind);
            Assert.Equal(first.Diagnostics, second.Diagnostics);
            Assert.Equal(2, inspector.CallCount);
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(archivePath));
            Assert.Equal(originalWriteTime, File.GetLastWriteTimeUtc(archivePath));
        });
    }

    [Fact]
    public void SaveLintRequestPreservesProfileArchiveIpsAndTransactionId()
    {
        var request = new SaveLintRequest(
            "synthetic.profile.json",
            "synthetic/target.fa",
            "synthetic/code.ips",
            "editor-transaction-42");

        Assert.Equal("synthetic.profile.json", request.ProfilePath);
        Assert.Equal("synthetic/target.fa", request.TargetArchivePath);
        Assert.Equal("synthetic/code.ips", request.IpsPath);
        Assert.Equal("editor-transaction-42", request.EditorTransactionId);
    }

    private static ModEditorSaveLintGate CreateGate(
        WorkspaceContext workspace,
        IInspector inspector) =>
        new(new LintWorkspaceUseCase(new FixtureWorkspaceLoader(workspace), [inspector]));

    private static SaveLintRequest CreateRequest(string archivePath, string transactionId) =>
        new(
            "synthetic.profile.json",
            archivePath,
            IpsPath: null,
            transactionId);

    private static WorkspaceContext CreateWorkspace()
    {
        var profile = new WorkspaceProfile(
            "synthetic",
            ["0004000000000000"],
            new WorkspacePaths(
                "synthetic/vanilla.fa",
                "synthetic/code.bin",
                "synthetic/code.exheader",
                null,
                null,
                "synthetic/cache",
                "synthetic/schema"),
            new ExternalToolPaths(null, null, "synthetic-gdb.exe", null),
            new GdbStubSettings("127.0.0.1", 2345, 30));
        return new WorkspaceContext(
            profile,
            new Dictionary<string, string>(StringComparer.Ordinal));
    }

    private static Diagnostic Diagnostic(string code, DiagnosticSeverity severity) =>
        new(code, severity, "memory://synthetic#0x0", "expected", "actual", "synthetic remediation");

    private static async Task WithTargetArchiveAsync(
        Func<string, Task> test,
        string fileName = "target.fa")
    {
        var directory = Path.Combine(Path.GetTempPath(), $"arcprobe-save-lint-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var archivePath = Path.Combine(directory, fileName);
        await File.WriteAllBytesAsync(archivePath, [0x01, 0x02, 0x03]);
        try
        {
            await test(archivePath);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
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
        public int CallCount { get; private set; }

        public Task<IReadOnlyList<Diagnostic>> InspectAsync(
            InspectionContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CallCount++;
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
