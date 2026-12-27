namespace ArcProbe.Cli.Formatting;

public enum OutputFormat
{
    Table,
    Json,
    Markdown,
}

public static class OutputFormatParser
{
    public static bool TryParse(string? value, out OutputFormat format)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case null:
            case "":
            case "table":
                format = OutputFormat.Table;
                return true;
            case "json":
                format = OutputFormat.Json;
                return true;
            case "md":
            case "markdown":
                format = OutputFormat.Markdown;
                return true;
            default:
                format = default;
                return false;
        }
    }
}
