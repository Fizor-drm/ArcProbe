using ArcProbe.Domain.Diagnostics;

namespace ArcProbe.Integrations.Save;

public enum SaveLintDecisionKind
{
    Allow,
    Block,
    EnvironmentFailure,
}

public sealed record SaveLintDecision
{
    public SaveLintDecision(
        SaveLintDecisionKind kind,
        IReadOnlyList<Diagnostic> diagnostics)
    {
        if (!Enum.IsDefined(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "The decision kind is not supported.");
        }

        ArgumentNullException.ThrowIfNull(diagnostics);

        Kind = kind;
        Diagnostics = Array.AsReadOnly(diagnostics.ToArray());
    }

    public SaveLintDecisionKind Kind { get; }

    public IReadOnlyList<Diagnostic> Diagnostics { get; }
}
