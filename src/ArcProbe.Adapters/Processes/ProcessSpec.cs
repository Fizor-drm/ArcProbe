using System.Collections.ObjectModel;

namespace ArcProbe.Adapters.Processes;

public sealed record ProcessSpec
{
    public ProcessSpec(
        string executablePath,
        IEnumerable<string>? arguments = null,
        string? workingDirectory = null,
        IReadOnlyDictionary<string, string>? environmentOverrides = null,
        TimeSpan? timeout = null,
        int maxCapturedBytes = 1_048_576)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            throw new ArgumentException("An executable path is required.", nameof(executablePath));
        }

        if (timeout is not null && timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "The timeout must be positive.");
        }

        if (maxCapturedBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxCapturedBytes),
                maxCapturedBytes,
                "The maximum captured byte count must be positive.");
        }

        var copiedArguments = arguments?.ToArray() ?? [];
        if (copiedArguments.Any(argument => argument is null))
        {
            throw new ArgumentException("Arguments cannot contain null values.", nameof(arguments));
        }

        var copiedEnvironment = new Dictionary<string, string>(StringComparer.Ordinal);
        if (environmentOverrides is not null)
        {
            foreach (var entry in environmentOverrides)
            {
                if (string.IsNullOrWhiteSpace(entry.Key))
                {
                    throw new ArgumentException(
                        "Environment variable names cannot be empty.",
                        nameof(environmentOverrides));
                }

                if (entry.Value is null)
                {
                    throw new ArgumentException(
                        "Environment variable values cannot be null.",
                        nameof(environmentOverrides));
                }

                copiedEnvironment.Add(entry.Key, entry.Value);
            }
        }

        ExecutablePath = executablePath;
        Arguments = Array.AsReadOnly(copiedArguments);
        WorkingDirectory = workingDirectory;
        EnvironmentOverrides = new ReadOnlyDictionary<string, string>(copiedEnvironment);
        Timeout = timeout ?? TimeSpan.FromSeconds(30);
        MaxCapturedBytes = maxCapturedBytes;
    }

    public string ExecutablePath { get; }

    public IReadOnlyList<string> Arguments { get; }

    public string? WorkingDirectory { get; }

    public IReadOnlyDictionary<string, string> EnvironmentOverrides { get; }

    public TimeSpan Timeout { get; }

    public int MaxCapturedBytes { get; }
}
