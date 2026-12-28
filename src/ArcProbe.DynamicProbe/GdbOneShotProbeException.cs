using ArcProbe.Domain.Diagnostics;

namespace ArcProbe.DynamicProbe;

public sealed class GdbOneShotProbeException : Exception
{
    internal GdbOneShotProbeException(
        string message,
        Exception? cleanupFailure,
        IEnumerable<Diagnostic> diagnostics)
        : base(message, cleanupFailure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        ArgumentNullException.ThrowIfNull(diagnostics);
        Diagnostics = Array.AsReadOnly(diagnostics.ToArray());
    }

    public Exception? CleanupFailure => InnerException;

    public IReadOnlyList<Diagnostic> Diagnostics { get; }
}
