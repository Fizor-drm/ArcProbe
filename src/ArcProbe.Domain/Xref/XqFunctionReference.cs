namespace ArcProbe.Domain.Xref;

public sealed record XqFunctionReference
{
    public XqFunctionReference(
        string scriptUri,
        string subId,
        string? name,
        IEnumerable<string> arguments,
        int? sourceLine = null)
    {
        RequireValue(scriptUri, nameof(scriptUri), "A script URI is required.");
        RequireValue(subId, nameof(subId), "A function sub ID is required.");
        if (name is not null)
        {
            RequireValue(name, nameof(name), "A function name cannot be empty.");
        }

        ArgumentNullException.ThrowIfNull(arguments);
        if (sourceLine <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(sourceLine),
                "A source line must be positive when present.");
        }

        var copiedArguments = new List<string>();
        foreach (var argument in arguments)
        {
            RequireValue(argument, nameof(arguments), "A function argument cannot be empty.");
            copiedArguments.Add(argument.Trim());
        }

        ScriptUri = scriptUri.Trim();
        SubId = subId.Trim();
        Name = name?.Trim();
        Arguments = Array.AsReadOnly(copiedArguments.ToArray());
        SourceLine = sourceLine;
    }

    public string ScriptUri { get; }

    public string SubId { get; }

    public string? Name { get; }

    public IReadOnlyList<string> Arguments { get; }

    public int? SourceLine { get; }

    private static void RequireValue(string value, string parameterName, string message)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException(message, parameterName);
        }
    }
}
