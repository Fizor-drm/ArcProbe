namespace ArcProbe.Application.Workspace;

public sealed class WorkspaceProfileValidationException : Exception
{
    public const string DefaultCode = "L5-PROFILE-001";

    public WorkspaceProfileValidationException(string fieldName, string message)
        : this(fieldName, message, innerException: null)
    {
    }

    public WorkspaceProfileValidationException(string fieldName, string message, Exception? innerException)
        : base($"{DefaultCode}: {message}", innerException)
    {
        if (string.IsNullOrWhiteSpace(fieldName))
        {
            throw new ArgumentException("A field name is required.", nameof(fieldName));
        }

        if (string.IsNullOrWhiteSpace(message))
        {
            throw new ArgumentException("A validation message is required.", nameof(message));
        }

        FieldName = fieldName;
        Code = DefaultCode;
    }

    public string FieldName { get; }

    public string Code { get; }

    public string DiagnosticCode => Code;
}
