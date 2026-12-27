namespace ArcProbe.Domain.Xref;

public sealed record XqLayoutReference
{
    public XqLayoutReference(
        string scriptUri,
        string? functionSubId,
        string layoutUri,
        int? sourceLine = null)
    {
        if (string.IsNullOrWhiteSpace(scriptUri))
        {
            throw new ArgumentException("A script URI is required.", nameof(scriptUri));
        }

        if (functionSubId is not null && string.IsNullOrWhiteSpace(functionSubId))
        {
            throw new ArgumentException("A function sub ID cannot be empty.", nameof(functionSubId));
        }

        if (string.IsNullOrWhiteSpace(layoutUri))
        {
            throw new ArgumentException("A layout URI is required.", nameof(layoutUri));
        }

        if (sourceLine <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(sourceLine),
                "A source line must be positive when present.");
        }

        ScriptUri = scriptUri.Trim();
        FunctionSubId = functionSubId?.Trim();
        LayoutUri = layoutUri.Trim();
        SourceLine = sourceLine;
    }

    public string ScriptUri { get; }

    public string? FunctionSubId { get; }

    public string LayoutUri { get; }

    public int? SourceLine { get; }
}
