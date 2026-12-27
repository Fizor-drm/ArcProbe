using System.Text.Json.Serialization;
using System.Text;

namespace ArcProbe.Domain.Xref;

public sealed record XqCallReference
{
    public static IComparer<XqCallReference> SemanticComparer { get; } = new Comparer();

    public XqCallReference(
        string scriptUri,
        string caller,
        string callee,
        int? sourceLine = null,
        IEnumerable<string>? arguments = null,
        string? calleeScriptUri = null)
        : this(
            scriptUri,
            caller,
            callerName: null,
            callee,
            calleeName: null,
            sourceLine,
            arguments,
            calleeScriptUri)
    {
    }

    public XqCallReference(
        string scriptUri,
        string callerSubId,
        string? callerName,
        string calleeSubId,
        string? calleeName,
        int? sourceLine = null,
        IEnumerable<string>? arguments = null,
        string? calleeScriptUri = null)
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

        if (calleeScriptUri is not null && string.IsNullOrWhiteSpace(calleeScriptUri))
        {
            throw new ArgumentException("A callee script URI cannot be empty.", nameof(calleeScriptUri));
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
        CalleeScriptUri = calleeScriptUri?.Trim();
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

    [JsonIgnore]
    public string? CalleeScriptUri { get; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Arguments { get; }

    public int? SourceLine { get; }

    public string CreateSemanticKey()
    {
        var builder = new StringBuilder();
        AppendField(builder, ScriptUri);
        AppendField(builder, CallerSubId);
        AppendField(builder, CallerName);
        AppendField(builder, CalleeScriptUri);
        AppendField(builder, CalleeSubId);
        AppendField(builder, CalleeName);
        AppendField(builder, SourceLine?.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (Arguments is null)
        {
            builder.Append("-1;");
        }
        else
        {
            builder.Append(Arguments.Count).Append(';');
            foreach (var argument in Arguments)
            {
                AppendField(builder, argument);
            }
        }

        return builder.ToString();
    }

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

    private static void AppendField(StringBuilder builder, string? value)
    {
        if (value is null)
        {
            builder.Append("-1;");
            return;
        }

        builder.Append(value.Length).Append(':').Append(value).Append(';');
    }

    private sealed class Comparer : IComparer<XqCallReference>
    {
        public int Compare(XqCallReference? left, XqCallReference? right)
        {
            if (ReferenceEquals(left, right))
            {
                return 0;
            }

            if (left is null)
            {
                return -1;
            }

            if (right is null)
            {
                return 1;
            }

            var comparison = StringComparer.Ordinal.Compare(left.ScriptUri, right.ScriptUri);
            comparison = comparison != 0
                ? comparison
                : StringComparer.Ordinal.Compare(left.CallerSubId, right.CallerSubId);
            comparison = comparison != 0
                ? comparison
                : CompareOptionalString(left.CallerName, right.CallerName);
            comparison = comparison != 0
                ? comparison
                : CompareOptionalString(left.CalleeScriptUri, right.CalleeScriptUri);
            comparison = comparison != 0
                ? comparison
                : StringComparer.Ordinal.Compare(left.CalleeSubId, right.CalleeSubId);
            comparison = comparison != 0
                ? comparison
                : CompareOptionalString(left.CalleeName, right.CalleeName);
            comparison = comparison != 0
                ? comparison
                : CompareOptionalInt32(left.SourceLine, right.SourceLine);
            return comparison != 0
                ? comparison
                : CompareArguments(left.Arguments, right.Arguments);
        }

        private static int CompareOptionalString(string? left, string? right) =>
            left is null
                ? right is null ? 0 : -1
                : right is null ? 1 : StringComparer.Ordinal.Compare(left, right);

        private static int CompareOptionalInt32(int? left, int? right)
        {
            if (left == right)
            {
                return 0;
            }

            if (left is null)
            {
                return 1;
            }

            return right is null ? -1 : left.Value.CompareTo(right.Value);
        }

        private static int CompareArguments(
            IReadOnlyList<string>? left,
            IReadOnlyList<string>? right)
        {
            if (ReferenceEquals(left, right))
            {
                return 0;
            }

            if (left is null)
            {
                return -1;
            }

            if (right is null)
            {
                return 1;
            }

            var count = Math.Min(left.Count, right.Count);
            for (var index = 0; index < count; index++)
            {
                var comparison = StringComparer.Ordinal.Compare(left[index], right[index]);
                if (comparison != 0)
                {
                    return comparison;
                }
            }

            return left.Count.CompareTo(right.Count);
        }
    }
}
