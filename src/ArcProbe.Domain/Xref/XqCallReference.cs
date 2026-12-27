namespace ArcProbe.Domain.Xref;

public sealed record XqCallReference
{
    public XqCallReference(
        string scriptUri,
        string caller,
        string callee,
        int? sourceLine = null)
    {
        if (string.IsNullOrWhiteSpace(scriptUri))
        {
            throw new ArgumentException("A script URI is required.", nameof(scriptUri));
        }

        if (string.IsNullOrWhiteSpace(caller))
        {
            throw new ArgumentException("A caller name is required.", nameof(caller));
        }

        if (string.IsNullOrWhiteSpace(callee))
        {
            throw new ArgumentException("A callee name is required.", nameof(callee));
        }

        if (sourceLine <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(sourceLine),
                "A source line must be positive when present.");
        }

        ScriptUri = scriptUri;
        Caller = caller;
        Callee = callee;
        SourceLine = sourceLine;
    }

    public string ScriptUri { get; }

    public string Caller { get; }

    public string Callee { get; }

    public int? SourceLine { get; }
}
