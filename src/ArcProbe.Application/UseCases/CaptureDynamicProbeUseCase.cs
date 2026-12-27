using ArcProbe.Domain.Contracts;
using ArcProbe.Domain.Diagnostics;
using ArcProbe.Domain.Workspace;

namespace ArcProbe.Application.UseCases;

public sealed class CaptureDynamicProbeUseCase
{
    private const string Operation = "dynamic probe capture";
    private readonly IWorkspaceLoader _workspaceLoader;
    private readonly Func<GdbStubSettings, IDynamicProbe> _probeFactory;

    public CaptureDynamicProbeUseCase(
        IWorkspaceLoader workspaceLoader,
        Func<GdbStubSettings, IDynamicProbe> probeFactory)
    {
        ArgumentNullException.ThrowIfNull(workspaceLoader);
        ArgumentNullException.ThrowIfNull(probeFactory);
        _workspaceLoader = workspaceLoader;
        _probeFactory = probeFactory;
    }

    public async Task<ProbeCaptureResult> ExecuteAsync(
        string profilePath,
        ProbeSpec spec,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profilePath);
        ArgumentNullException.ThrowIfNull(spec);

        try
        {
            var workspace = await _workspaceLoader.LoadAsync(profilePath, cancellationToken);
            return await ExecuteCoreAsync(workspace, spec, cancellationToken);
        }
        catch (Exception exception)
        {
            return Failure(spec, exception);
        }
    }

    public async Task<ProbeCaptureResult> ExecuteAsync(
        WorkspaceContext workspace,
        ProbeSpec spec,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(spec);

        try
        {
            return await ExecuteCoreAsync(workspace, spec, cancellationToken);
        }
        catch (Exception exception)
        {
            return Failure(spec, exception);
        }
    }

    private async Task<ProbeCaptureResult> ExecuteCoreAsync(
        WorkspaceContext workspace,
        ProbeSpec spec,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var settings = workspace.Profile.GdbStub;
        var probe = _probeFactory(settings)
            ?? throw new InvalidOperationException("The dynamic probe factory returned null.");
        var result = await probe.CaptureAsync(spec, cancellationToken);
        if (result.DetachedCleanly)
        {
            return result;
        }

        var diagnostics = result.Diagnostics.ToList();
        if (!diagnostics.Any(diagnostic => diagnostic.Code == UseCaseDiagnostics.EnvironmentErrorCode))
        {
            diagnostics.Add(new Diagnostic(
                UseCaseDiagnostics.EnvironmentErrorCode,
                DiagnosticSeverity.Error,
                $"gdb://{settings.Host}:{settings.Port}/target/0x{spec.TargetAddress.Value:X8}",
                "The GDB target detaches cleanly before capture returns",
                "ProbeCaptureResult.DetachedCleanly was false.",
                "Verify that the target is attached and stopped, then retry the one-shot capture."));
        }

        return new ProbeCaptureResult(
            result.TargetAddress,
            result.SymbolName,
            detachedCleanly: false,
            result.Hits,
            diagnostics);
    }

    private static ProbeCaptureResult Failure(ProbeSpec spec, Exception exception)
    {
        var diagnostic = UseCaseDiagnostics.Map(exception, Operation);
        return new ProbeCaptureResult(
            spec.TargetAddress,
            symbolName: null,
            detachedCleanly: false,
            hits: [],
            diagnostics: [diagnostic]);
    }
}
