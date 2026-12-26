namespace ArcProbe.Domain.Diagnostics;

public sealed record Diagnostic(
    string Code,
    DiagnosticSeverity Severity,
    string Location,
    string Expected,
    string Actual,
    string RemediationHint);
