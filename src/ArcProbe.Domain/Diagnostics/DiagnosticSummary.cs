namespace ArcProbe.Domain.Diagnostics;

public sealed record DiagnosticSummary(
    string Status,
    int ErrorCount,
    int WarningCount,
    long ElapsedMs);
