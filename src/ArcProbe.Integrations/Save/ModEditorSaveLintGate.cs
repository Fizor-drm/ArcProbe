using ArcProbe.Application.UseCases;
using ArcProbe.Application.Workspace;
using ArcProbe.Domain.Contracts;
using ArcProbe.Domain.Diagnostics;

namespace ArcProbe.Integrations.Save;

public sealed class ModEditorSaveLintGate
{
    private static readonly IReadOnlyVfs MissingTargetVfs = new MissingTargetVfsReader();
    private static readonly HashSet<string> EnvironmentFailureCodes = new(StringComparer.Ordinal)
    {
        UseCaseDiagnostics.EnvironmentErrorCode,
        UseCaseDiagnostics.AdapterErrorCode,
        UseCaseDiagnostics.CancellationCode,
        UseCaseDiagnostics.IpsErrorCode,
        WorkspaceProfileValidationException.DefaultCode,
    };

    private readonly LintWorkspaceUseCase _lintWorkspace;

    public ModEditorSaveLintGate(LintWorkspaceUseCase lintWorkspace)
    {
        ArgumentNullException.ThrowIfNull(lintWorkspace);
        _lintWorkspace = lintWorkspace;
    }

    public async Task<SaveLintDecision> CheckAsync(
        SaveLintRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ProfilePath, nameof(request.ProfilePath));
        ArgumentException.ThrowIfNullOrWhiteSpace(request.TargetArchivePath, nameof(request.TargetArchivePath));
        ArgumentException.ThrowIfNullOrWhiteSpace(
            request.EditorTransactionId,
            nameof(request.EditorTransactionId));

        if (request.IpsPath is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(request.IpsPath, nameof(request.IpsPath));
        }

        var lintResult = await _lintWorkspace.ExecuteAsync(
            new LintWorkspaceRequest(
                request.ProfilePath,
                request.TargetArchivePath,
                request.IpsPath),
            MissingTargetVfs,
            cancellationToken);

        return new SaveLintDecision(Classify(lintResult), lintResult.Diagnostics);
    }

    private static SaveLintDecisionKind Classify(DiagnosticResult lintResult)
    {
        if (lintResult.Diagnostics.Any(IsEnvironmentFailure))
        {
            return SaveLintDecisionKind.EnvironmentFailure;
        }

        return lintResult.ErrorCount > 0
            ? SaveLintDecisionKind.Block
            : SaveLintDecisionKind.Allow;
    }

    private static bool IsEnvironmentFailure(Diagnostic diagnostic) =>
        diagnostic.Severity == DiagnosticSeverity.Error &&
        EnvironmentFailureCodes.Contains(diagnostic.Code);

    private sealed class MissingTargetVfsReader : IReadOnlyVfs
    {
        public Task<Stream> OpenReadAsync(
            string virtualPath,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromException<Stream>(
                new FileNotFoundException(
                    "The target archive does not exist.",
                    virtualPath));
        }
    }
}
