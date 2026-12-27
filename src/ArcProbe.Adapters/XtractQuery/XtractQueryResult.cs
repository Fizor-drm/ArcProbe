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

        Functions = Array.AsReadOnly(functions.ToArray());
        Calls = Array.AsReadOnly(calls.ToArray());
        Constants = Array.AsReadOnly(constants.ToArray());
        SourceLocations = Array.AsReadOnly(sourceLocations.ToArray());
        RawJson = rawJson;
        Warnings = Array.AsReadOnly(warnings.ToArray());
    }

    public IReadOnlyList<XtractQueryFunction> Functions { get; }

    public IReadOnlyList<XtractQueryCall> Calls { get; }

    public IReadOnlyList<XtractQueryConstant> Constants { get; }

    public IReadOnlyList<XtractQuerySourceLocation> SourceLocations { get; }

    public string RawJson { get; }

    public string RawOutput => RawJson;

    public IReadOnlyList<XtractQuerySourceLocation> RawSourceLocations => SourceLocations;

    public IReadOnlyList<Diagnostic> Warnings { get; }
}
