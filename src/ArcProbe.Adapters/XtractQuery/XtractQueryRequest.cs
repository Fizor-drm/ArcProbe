namespace ArcProbe.Adapters.XtractQuery;

public enum XtractQueryOperation
{
    Decompile,
}

public sealed record XtractQueryRequest
{
    public XtractQueryRequest(string xqPath, XtractQueryOperation operation = XtractQueryOperation.Decompile)
    {
        if (string.IsNullOrWhiteSpace(xqPath))
        {
            throw new ArgumentException("An XQ script path is required.", nameof(xqPath));
        }

        if (!Enum.IsDefined(operation))
        {
            throw new ArgumentOutOfRangeException(nameof(operation), operation, "The operation is not supported.");
        }

        XqPath = xqPath;
        Operation = operation;
    }

    public string XqPath { get; }

    public XtractQueryOperation Operation { get; }
}
