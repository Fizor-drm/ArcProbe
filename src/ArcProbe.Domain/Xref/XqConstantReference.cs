namespace ArcProbe.Domain.Xref;

public enum XqConstantKind
{
    String,
    Number,
    Boolean,
    Null,
    Crc32,
}

public sealed record XqConstantReference
{
    public XqConstantReference(
        string scriptUri,
        string? functionSubId,
        string? name,
        string value,
        string rawValue,
        XqConstantKind kind,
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

        if (name is not null && string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("A constant name cannot be empty.", nameof(name));
        }

        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(rawValue);
        if (!Enum.IsDefined(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "The constant kind is not supported.");
        }

        if (sourceLine <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(sourceLine),
                "A source line must be positive when present.");
        }

        ScriptUri = scriptUri.Trim();
        FunctionSubId = functionSubId?.Trim();
        Name = name?.Trim();
        Value = value;
        RawValue = rawValue;
        Kind = kind;
        SourceLine = sourceLine;
    }

    public string ScriptUri { get; }

    public string? FunctionSubId { get; }

    public string? Name { get; }

    public string Value { get; }

    public string RawValue { get; }

    public XqConstantKind Kind { get; }

    public int? SourceLine { get; }
}
