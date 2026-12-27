using ArcProbe.Domain.Diagnostics;

namespace ArcProbe.Adapters.XtractQuery;

public enum XtractQueryConstantKind
{
    String,
    Number,
    Boolean,
    Null,
}

public sealed record XtractQuerySourceLocation
{
    public XtractQuerySourceLocation(
        string? filePath,
        int? line,
        int? column,
        int? endLine,
        int? endColumn,
        string rawJson)
    {
        ArgumentNullException.ThrowIfNull(rawJson);
        ValidatePosition(line, nameof(line));
        ValidatePosition(column, nameof(column));
        ValidatePosition(endLine, nameof(endLine));
        ValidatePosition(endColumn, nameof(endColumn));

        FilePath = filePath;
        Line = line;
        Column = column;
        EndLine = endLine;
        EndColumn = endColumn;
        RawJson = rawJson;
    }

    public string? FilePath { get; }

    public int? Line { get; }

    public int? Column { get; }

    public int? EndLine { get; }

    public int? EndColumn { get; }

    public string RawJson { get; }

    private static void ValidatePosition(int? value, string parameterName)
    {
        if (value < 0)
        {
            throw new ArgumentOutOfRangeException(parameterName, value, "Source positions cannot be negative.");
        }
    }
}

public sealed record XtractQueryFunction
{
    public XtractQueryFunction(
        string subId,
        string name,
        IReadOnlyList<string> arguments,
        XtractQuerySourceLocation? sourceLocation)
    {
        ValidateName(subId, nameof(subId));
        ValidateName(name, nameof(name));
        ArgumentNullException.ThrowIfNull(arguments);

        SubId = subId;
        Name = name;
        Arguments = Array.AsReadOnly(arguments.ToArray());
        SourceLocation = sourceLocation;
    }

    public string SubId { get; }

    public string OriginalName => SubId;

    public string Name { get; }

    public string MappedName => Name;

    public IReadOnlyList<string> Arguments { get; }

    public XtractQuerySourceLocation? SourceLocation { get; }

    private static void ValidateName(string value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("A function name is required.", parameterName);
        }
    }
}

public sealed record XtractQueryCall
{
    public XtractQueryCall(
        string callerSubId,
        string callerName,
        string targetSubId,
        string targetName,
        XtractQuerySourceLocation? sourceLocation)
    {
        ValidateName(callerSubId, nameof(callerSubId));
        ValidateName(callerName, nameof(callerName));
        ValidateName(targetSubId, nameof(targetSubId));
        ValidateName(targetName, nameof(targetName));

        CallerSubId = callerSubId;
        CallerName = callerName;
        TargetSubId = targetSubId;
        TargetName = targetName;
        SourceLocation = sourceLocation;
    }

    public string CallerSubId { get; }

    public string CallerName { get; }

    public string TargetSubId { get; }

    public string TargetName { get; }

    public XtractQuerySourceLocation? SourceLocation { get; }

    private static void ValidateName(string value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("A call endpoint name is required.", parameterName);
        }
    }
}

public sealed record XtractQueryConstant
{
    public XtractQueryConstant(
        string? name,
        string value,
        string rawValue,
        XtractQueryConstantKind kind,
        XtractQuerySourceLocation? sourceLocation)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(rawValue);

        Name = name;
        Value = value;
        RawValue = rawValue;
        Kind = kind;
        SourceLocation = sourceLocation;
    }

    public string? Name { get; }

    public string Value { get; }

    public string RawValue { get; }

    public XtractQueryConstantKind Kind { get; }

    public XtractQuerySourceLocation? SourceLocation { get; }
}

public sealed record XtractQueryResult
{
    public XtractQueryResult(
        IReadOnlyList<XtractQueryFunction> functions,
        IReadOnlyList<XtractQueryCall> calls,
        IReadOnlyList<XtractQueryConstant> constants,
        IReadOnlyList<XtractQuerySourceLocation> sourceLocations,
        string rawJson,
        IReadOnlyList<Diagnostic> warnings)
    {
        ArgumentNullException.ThrowIfNull(functions);
        ArgumentNullException.ThrowIfNull(calls);
        ArgumentNullException.ThrowIfNull(constants);
        ArgumentNullException.ThrowIfNull(sourceLocations);
        ArgumentNullException.ThrowIfNull(rawJson);
        ArgumentNullException.ThrowIfNull(warnings);

        Functions = Array.AsReadOnly(functions.OrderBy(static item => item, FunctionComparer.Instance).ToArray());
        Calls = Array.AsReadOnly(calls.OrderBy(static item => item, CallComparer.Instance).ToArray());
        Constants = Array.AsReadOnly(constants.OrderBy(static item => item, ConstantComparer.Instance).ToArray());
        SourceLocations = Array.AsReadOnly(
            sourceLocations.OrderBy(static item => item, SourceLocationComparer.Instance).ToArray());
        RawJson = rawJson;
        Warnings = Array.AsReadOnly(warnings.OrderBy(static item => item, DiagnosticComparer.Instance).ToArray());
    }

    public IReadOnlyList<XtractQueryFunction> Functions { get; }

    public IReadOnlyList<XtractQueryCall> Calls { get; }

    public IReadOnlyList<XtractQueryConstant> Constants { get; }

    public IReadOnlyList<XtractQuerySourceLocation> SourceLocations { get; }

    public string RawJson { get; }

    public string RawOutput => RawJson;

    public IReadOnlyList<Diagnostic> Warnings { get; }

    private static int CompareNullable(int? left, int? right)
    {
        return Nullable.Compare(left, right);
    }

    private static int CompareSourceLocations(
        XtractQuerySourceLocation? left,
        XtractQuerySourceLocation? right)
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

        return SourceLocationComparer.Instance.Compare(left, right);
    }

    private static int CompareArguments(IReadOnlyList<string> left, IReadOnlyList<string> right)
    {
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

    private sealed class FunctionComparer : IComparer<XtractQueryFunction>
    {
        public static FunctionComparer Instance { get; } = new();

        public int Compare(XtractQueryFunction? left, XtractQueryFunction? right)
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

            var comparison = StringComparer.Ordinal.Compare(left.SubId, right.SubId);
            if (comparison != 0)
            {
                return comparison;
            }

            comparison = StringComparer.Ordinal.Compare(left.Name, right.Name);
            if (comparison != 0)
            {
                return comparison;
            }

            comparison = CompareArguments(left.Arguments, right.Arguments);
            return comparison != 0
                ? comparison
                : CompareSourceLocations(left.SourceLocation, right.SourceLocation);
        }
    }

    private sealed class CallComparer : IComparer<XtractQueryCall>
    {
        public static CallComparer Instance { get; } = new();

        public int Compare(XtractQueryCall? left, XtractQueryCall? right)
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

            var comparison = StringComparer.Ordinal.Compare(left.CallerSubId, right.CallerSubId);
            if (comparison != 0)
            {
                return comparison;
            }

            comparison = StringComparer.Ordinal.Compare(left.CallerName, right.CallerName);
            if (comparison != 0)
            {
                return comparison;
            }

            comparison = StringComparer.Ordinal.Compare(left.TargetSubId, right.TargetSubId);
            if (comparison != 0)
            {
                return comparison;
            }

            comparison = StringComparer.Ordinal.Compare(left.TargetName, right.TargetName);
            return comparison != 0
                ? comparison
                : CompareSourceLocations(left.SourceLocation, right.SourceLocation);
        }
    }

    private sealed class ConstantComparer : IComparer<XtractQueryConstant>
    {
        public static ConstantComparer Instance { get; } = new();

        public int Compare(XtractQueryConstant? left, XtractQueryConstant? right)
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

            var comparison = StringComparer.Ordinal.Compare(left.Name, right.Name);
            if (comparison != 0)
            {
                return comparison;
            }

            comparison = left.Kind.CompareTo(right.Kind);
            if (comparison != 0)
            {
                return comparison;
            }

            comparison = StringComparer.Ordinal.Compare(left.Value, right.Value);
            if (comparison != 0)
            {
                return comparison;
            }

            comparison = StringComparer.Ordinal.Compare(left.RawValue, right.RawValue);
            return comparison != 0
                ? comparison
                : CompareSourceLocations(left.SourceLocation, right.SourceLocation);
        }
    }

    private sealed class SourceLocationComparer : IComparer<XtractQuerySourceLocation>
    {
        public static SourceLocationComparer Instance { get; } = new();

        public int Compare(XtractQuerySourceLocation? left, XtractQuerySourceLocation? right)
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

            var comparison = StringComparer.Ordinal.Compare(left.FilePath, right.FilePath);
            if (comparison != 0)
            {
                return comparison;
            }

            comparison = CompareNullable(left.Line, right.Line);
            if (comparison != 0)
            {
                return comparison;
            }

            comparison = CompareNullable(left.Column, right.Column);
            if (comparison != 0)
            {
                return comparison;
            }

            comparison = CompareNullable(left.EndLine, right.EndLine);
            if (comparison != 0)
            {
                return comparison;
            }

            comparison = CompareNullable(left.EndColumn, right.EndColumn);
            return comparison != 0
                ? comparison
                : StringComparer.Ordinal.Compare(left.RawJson, right.RawJson);
        }
    }

    private sealed class DiagnosticComparer : IComparer<Diagnostic>
    {
        public static DiagnosticComparer Instance { get; } = new();

        public int Compare(Diagnostic? left, Diagnostic? right)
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

            var comparison = StringComparer.Ordinal.Compare(left.Code, right.Code);
            if (comparison != 0)
            {
                return comparison;
            }

            comparison = left.Severity.CompareTo(right.Severity);
            if (comparison != 0)
            {
                return comparison;
            }

            comparison = StringComparer.Ordinal.Compare(left.Location, right.Location);
            if (comparison != 0)
            {
                return comparison;
            }

            comparison = StringComparer.Ordinal.Compare(left.Expected, right.Expected);
            if (comparison != 0)
            {
                return comparison;
            }

            comparison = StringComparer.Ordinal.Compare(left.Actual, right.Actual);
            return comparison != 0
                ? comparison
                : StringComparer.Ordinal.Compare(left.RemediationHint, right.RemediationHint);
        }
    }
}
