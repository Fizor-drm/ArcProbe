using ArcProbe.Domain.Diagnostics;

namespace ArcProbe.Vfs.Archives;

public sealed class CiaFormatException : Exception
{
    public const string HeaderDiagnosticCode = "L5-CIA-HEADER-001";
    public const string BoundaryDiagnosticCode = "L5-CIA-BOUNDARY-001";
    public const string ContentDiagnosticCode = "L5-CIA-CONTENT-001";

    private const string DefaultRemediationHint =
        "Provide a well-formed, decrypted 3DS CIA container with valid header alignment, TMD records, and bounded content ranges.";

    public CiaFormatException(
        string diagnosticCode,
        string location,
        string expected,
        string actual,
        string? remediationHint = null,
        Exception? innerException = null)
        : base($"{diagnosticCode}: {actual}", innerException)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(diagnosticCode);
        ArgumentException.ThrowIfNullOrWhiteSpace(location);
        ArgumentException.ThrowIfNullOrWhiteSpace(expected);
        ArgumentException.ThrowIfNullOrWhiteSpace(actual);

        DiagnosticCode = diagnosticCode;
        Location = location;
        Expected = expected;
        Actual = actual;
        RemediationHint = string.IsNullOrWhiteSpace(remediationHint)
            ? DefaultRemediationHint
            : remediationHint;
    }

    public string DiagnosticCode { get; }

    public string Location { get; }

    public string Expected { get; }

    public string Actual { get; }

    public string RemediationHint { get; }

    public Diagnostic ToDiagnostic()
    {
        return new Diagnostic(
            DiagnosticCode,
            DiagnosticSeverity.Error,
            Location,
            Expected,
            Actual,
            RemediationHint);
    }
}
