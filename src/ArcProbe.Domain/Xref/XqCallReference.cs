using System.Text.Json.Serialization;

namespace ArcProbe.Domain.Xref;

public sealed record XqCallReference
{
    public XqCallReference(
        string scriptUri,
        string caller,
        string callee,
        int? sourceLine = null,
        IEnumerable<string>? arguments = null)
        : this(scriptUri, caller, callerName: null, callee, calleeName: null, sourceLine, arguments)
    {
    }

    public XqCallReference(
        string scriptUri,
        string callerSubId,
        string? callerName,
        string calleeSubId,
        string? calleeName,
        int? sourceLine = null,
        IEnumerable<string>? arguments = null)
    {
        if (string.IsNullOrWhiteSpace(scriptUri))
        {
            throw new ArgumentException("A script URI is required.", nameof(scriptUri));
        }

        if (string.IsNullOrWhiteSpace(callerSubId))
        {
            throw new ArgumentException("A caller sub ID is required.", nameof(callerSubId));
        }

        if (callerName is not null && string.IsNullOrWhiteSpace(callerName))
        {
            throw new ArgumentException("A caller name cannot be empty.", nameof(callerName));
        }

        if (string.IsNullOrWhiteSpace(calleeSubId))
        {
            throw new ArgumentException("A callee sub ID is required.", nameof(calleeSubId));
        }

        if (calleeName is not null && string.IsNullOrWhiteSpace(calleeName))
        {
            throw new ArgumentException("A callee name cannot be empty.", nameof(calleeName));
        }

        if (sourceLine <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(sourceLine),
                "A source line must be positive when present.");
        }

        ScriptUri = scriptUri.Trim();
        CallerSubId = callerSubId.Trim();
        CallerName = callerName?.Trim();
        CalleeSubId = calleeSubId.Trim();
        CalleeName = calleeName?.Trim();
        Arguments = CopyArguments(arguments);
        SourceLine = sourceLine;
    }

    public string ScriptUri { get; }

    [JsonIgnore]
    public string CallerSubId { get; }

    [JsonIgnore]
    public string? CallerName { get; }

    [JsonIgnore]
    public string CalleeSubId { get; }

    [JsonIgnore]
    public string? CalleeName { get; }

    public string Caller => CallerName ?? CallerSubId;

    public string Callee => CalleeName ?? CalleeSubId;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Arguments { get; }

    public int? SourceLine { get; }

    private static IReadOnlyList<string>? CopyArguments(IEnumerable<string>? arguments)
    {
        if (arguments is null)
        {
            return null;
        }

        var copied = new List<string>();
        foreach (var argument in arguments)
        {
            if (string.IsNullOrWhiteSpace(argument))
            {
                throw new ArgumentException("A call argument cannot be empty.", nameof(arguments));
            }

            copied.Add(argument.Trim());
        }

        return Array.AsReadOnly(copied.ToArray());
    }
}
