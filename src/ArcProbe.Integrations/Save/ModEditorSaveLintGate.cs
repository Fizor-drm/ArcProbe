using ArcProbe.Application.UseCases;
using ArcProbe.Application.Workspace;
using ArcProbe.Domain.Contracts;
using ArcProbe.Domain.Diagnostics;

namespace ArcProbe.Integrations.Save;

public sealed class ModEditorSaveLintGate
{
    public const string UnknownFailureCode = "L5-SAVE-GATE-001";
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

        DiagnosticResult lintResult;
        try
        {
            lintResult = await _lintWorkspace.ExecuteAsync(
                new LintWorkspaceRequest(
                    request.ProfilePath,
                    request.TargetArchivePath,
                    request.IpsPath),
                MissingTargetVfs,
                cancellationToken);
        }
        catch (Exception exception)
        {
            return new SaveLintDecision(
                SaveLintDecisionKind.EnvironmentFailure,
                [UnknownFailure(exception)]);
        }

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

    private static Diagnostic UnknownFailure(Exception exception) =>
        new(
            UnknownFailureCode,
            DiagnosticSeverity.Error,
            "MOD editor save transaction",
            "workspace lint returns a typed result before the save is allowed",
            $"{exception.GetType().Name} escaped without a typed DiagnosticResult.",
            "Inspect the workspace lint failure, correct the environment, and retry the save.");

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
