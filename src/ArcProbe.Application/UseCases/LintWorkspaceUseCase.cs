using System.Diagnostics;
using ArcProbe.Domain.Contracts;
using ArcProbe.Domain.Diagnostics;
using ArcProbe.Domain.Workspace;

namespace ArcProbe.Application.UseCases;

public sealed class LintWorkspaceUseCase
{
    private const string Operation = "workspace lint";
    private readonly IWorkspaceLoader _workspaceLoader;
    private readonly IReadOnlyList<IInspector> _inspectors;

    public LintWorkspaceUseCase(
        IWorkspaceLoader workspaceLoader,
        IEnumerable<IInspector> inspectors)
    {
        ArgumentNullException.ThrowIfNull(workspaceLoader);
        ArgumentNullException.ThrowIfNull(inspectors);

        _workspaceLoader = workspaceLoader;
        _inspectors = Array.AsReadOnly(inspectors.ToArray());
        if (_inspectors.Any(inspector => inspector is null))
        {
            throw new ArgumentException("Configured inspectors cannot be null.", nameof(inspectors));
        }
    }

    public async Task<DiagnosticResult> ExecuteAsync(
        string profilePath,
        IReadOnlyVfs vfs,
        string targetVirtualPath,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profilePath);
        ArgumentNullException.ThrowIfNull(vfs);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetVirtualPath);

        var stopwatch = Stopwatch.StartNew();
        WorkspaceContext workspace;
        try
        {
            workspace = await _workspaceLoader.LoadAsync(profilePath, cancellationToken);
        }
        catch (Exception exception) when (UseCaseDiagnostics.TryMap(
            exception,
            Operation,
            out var diagnostic))
        {
            return DiagnosticResult.From(stopwatch.Elapsed, [diagnostic!]);
        }

        return await ExecuteCoreAsync(
            workspace,
            vfs,
            targetVirtualPath,
            stopwatch,
            cancellationToken);
    }

    public Task<DiagnosticResult> ExecuteAsync(
        WorkspaceContext workspace,
        IReadOnlyVfs vfs,
        string targetVirtualPath,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(vfs);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetVirtualPath);
        return ExecuteCoreAsync(
            workspace,
            vfs,
            targetVirtualPath,
            Stopwatch.StartNew(),
            cancellationToken);
    }

    private async Task<DiagnosticResult> ExecuteCoreAsync(
        WorkspaceContext workspace,
        IReadOnlyVfs vfs,
        string targetVirtualPath,
        Stopwatch stopwatch,
        CancellationToken cancellationToken)
    {
        var diagnostics = new List<Diagnostic>();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var context = new InspectionContext(workspace, vfs, targetVirtualPath);
            foreach (var inspector in _inspectors)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    diagnostics.AddRange(await inspector.InspectAsync(context, cancellationToken));
                }
                catch (Exception exception) when (UseCaseDiagnostics.TryMap(
                    exception,
                    Operation,
                    out var diagnostic))
                {
                    diagnostics.Add(diagnostic!);
                    if (diagnostic!.Code == UseCaseDiagnostics.CancellationCode)
                    {
                        break;
                    }
                }
            }
        }
        catch (Exception exception) when (UseCaseDiagnostics.TryMap(
            exception,
            Operation,
            out var diagnostic))
        {
            diagnostics.Add(diagnostic!);
        }

        return DiagnosticResult.From(stopwatch.Elapsed, diagnostics);
    }
}
