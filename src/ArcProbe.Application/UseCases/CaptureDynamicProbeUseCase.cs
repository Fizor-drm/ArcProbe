using ArcProbe.Domain.Contracts;
using ArcProbe.Domain.Diagnostics;
using ArcProbe.Domain.Workspace;
using ArcProbe.DynamicProbe;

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
        var diagnostics = new List<Diagnostic>();
        if (exception is AggregateException aggregateException)
        {
            var flattened = aggregateException.Flatten().InnerExceptions;
            var primaryFailure = flattened.FirstOrDefault(
                inner => inner is not GdbOneShotProbeException);
            if (primaryFailure is not null)
            {
                diagnostics.Add(UseCaseDiagnostics.Map(primaryFailure, Operation));
            }

            foreach (var cleanupFailure in flattened.OfType<GdbOneShotProbeException>())
            {
                diagnostics.AddRange(cleanupFailure.Diagnostics);
            }

            if (diagnostics.Count == 0)
            {
                diagnostics.Add(UseCaseDiagnostics.Map(exception, Operation));
            }
        }
        else if (exception is GdbOneShotProbeException probeException)
        {
            diagnostics.Add(UseCaseDiagnostics.Map(
                probeException.CleanupFailure ??
                    new InvalidOperationException("GDB cleanup did not complete cleanly."),
                Operation));
            diagnostics.AddRange(probeException.Diagnostics);
        }
        else
        {
            diagnostics.Add(UseCaseDiagnostics.Map(exception, Operation));
        }

        return new ProbeCaptureResult(
            spec.TargetAddress,
            symbolName: null,
            detachedCleanly: false,
            hits: [],
            diagnostics: diagnostics);
    }
}
