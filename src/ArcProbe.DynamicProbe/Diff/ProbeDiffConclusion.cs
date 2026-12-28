namespace ArcProbe.DynamicProbe.Diff;

public static class ProbeDiffConclusionCodes
{
    public const string NativeLookupUnregistered = "NATIVE_LOOKUP_UNREGISTERED";
    public const string NativeLookupRegistered = "NATIVE_LOOKUP_REGISTERED";
    public const string InvalidHeapPointer = "INVALID_HEAP_POINTER";
    public const string StaticDynamicMismatch = "STATIC_DYNAMIC_MISMATCH";
    public const string InsufficientEvidence = "INSUFFICIENT_EVIDENCE";
    public const string InsufficientEnvironment = "INSUFFICIENT_ENVIRONMENT";
}

public sealed record ProbeDiffConclusion
{
    public ProbeDiffConclusion(
        string code,
        string message,
        IEnumerable<string> references)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        ArgumentNullException.ThrowIfNull(references);
        if (message.Contains('\r', StringComparison.Ordinal) ||
            message.Contains('\n', StringComparison.Ordinal))
        {
            throw new ArgumentException("The conclusion message must be one line.", nameof(message));
        }

        Code = code;
        Message = message;
        References = Array.AsReadOnly(references.ToArray());
    }

    public string Code { get; }

    public string Message { get; }

    public IReadOnlyList<string> References { get; }
}
