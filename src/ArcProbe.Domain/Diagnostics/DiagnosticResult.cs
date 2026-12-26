namespace ArcProbe.Domain.Diagnostics;

public sealed record DiagnosticResult
{
    private DiagnosticResult(DiagnosticSummary summary, IReadOnlyList<Diagnostic> diagnostics)
    {
        Summary = summary;
        Diagnostics = diagnostics;
    }

    public DiagnosticSummary Summary { get; }

    public IReadOnlyList<Diagnostic> Diagnostics { get; }

    public string Status => Summary.Status;

    public int ErrorCount => Summary.ErrorCount;

    public int WarningCount => Summary.WarningCount;

    public long ElapsedMs => Summary.ElapsedMs;

    public static DiagnosticResult From(TimeSpan elapsed, IReadOnlyList<Diagnostic> diagnostics)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);

        var errorCount = 0;
        var warningCount = 0;

        foreach (var diagnostic in diagnostics)
        {
            switch (diagnostic.Severity)
            {
                case DiagnosticSeverity.Error:
                    errorCount++;
                    break;
                case DiagnosticSeverity.Warning:
                    warningCount++;
                    break;
                case DiagnosticSeverity.Info:
                    break;
                default:
                    throw new ArgumentOutOfRangeException(
                        nameof(diagnostics),
                        diagnostic.Severity,
                        "The diagnostic severity is not supported.");
            }
        }

        var summary = new DiagnosticSummary(
            errorCount == 0 ? "PASS" : "FAILED",
            errorCount,
            warningCount,
            (long)Math.Round(elapsed.TotalMilliseconds, MidpointRounding.AwayFromZero));

        return new DiagnosticResult(summary, Array.AsReadOnly(diagnostics.ToArray()));
    }
}
