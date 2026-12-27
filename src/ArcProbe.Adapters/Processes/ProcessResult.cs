namespace ArcProbe.Adapters.Processes;

public sealed record ProcessResult
{
    public ProcessResult(
        int exitCode,
        string standardOutput,
        string standardError,
        TimeSpan duration,
        bool timedOut,
        bool outputTruncated = false)
    {
        ArgumentNullException.ThrowIfNull(standardOutput);
        ArgumentNullException.ThrowIfNull(standardError);

        if (duration < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(duration), duration, "The duration cannot be negative.");
        }

        ExitCode = exitCode;
        StandardOutput = standardOutput;
        StandardError = standardError;
        Duration = duration;
        TimedOut = timedOut;
        OutputTruncated = outputTruncated;
    }

    public int ExitCode { get; }

    public string StandardOutput { get; }

    public string StandardError { get; }

    public TimeSpan Duration { get; }

    public bool TimedOut { get; }

    public bool OutputTruncated { get; }
}
