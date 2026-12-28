using System.Globalization;
using System.Text;

namespace ArcProbe.Adapters.Gdb;

public sealed record GdbMiCommand
{
    public GdbMiCommand(string operation, params string[] arguments)
    {
        if (string.IsNullOrWhiteSpace(operation) ||
            !operation.StartsWith('-') ||
            operation.Any(char.IsWhiteSpace) ||
            operation.Contains('\r') ||
            operation.Contains('\n'))
        {
            throw new ArgumentException("An MI operation beginning with '-' is required.", nameof(operation));
        }

        ArgumentNullException.ThrowIfNull(arguments);
        foreach (var argument in arguments)
        {
            if (argument is null)
            {
                throw new ArgumentException("MI arguments cannot contain null values.", nameof(arguments));
            }

            if (argument.Contains('\r') || argument.Contains('\n'))
            {
                throw new ArgumentException(
                    "MI arguments cannot contain line breaks.",
                    nameof(arguments));
            }
        }

        Operation = operation;
        Arguments = Array.AsReadOnly(arguments.ToArray());
    }

    public string Operation { get; }

    public IReadOnlyList<string> Arguments { get; }

    public string Serialize(int? token = null)
    {
        if (token < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(token), token, "The token cannot be negative.");
        }

        var builder = new StringBuilder();
        if (token is not null)
        {
            builder.Append(token.Value.ToString(CultureInfo.InvariantCulture));
        }

        builder.Append(Operation);
        foreach (var argument in Arguments)
        {
            builder.Append(' ');
            if (RequiresQuoting(argument))
            {
                AppendQuoted(builder, argument);
            }
            else
            {
                builder.Append(argument);
            }
        }

        return builder.ToString();
    }

    public static GdbMiCommand TargetSelectRemote(string host, int port)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            throw new ArgumentException("A remote host is required.", nameof(host));
        }

        if (port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port), port, "The port must be between 1 and 65535.");
        }

        return new GdbMiCommand(
            "-target-select",
            "remote",
            $"{host}:{port.ToString(CultureInfo.InvariantCulture)}");
    }

    public static GdbMiCommand BreakInsert(string location, bool temporary = false)
    {
        if (string.IsNullOrWhiteSpace(location))
        {
            throw new ArgumentException("A breakpoint location is required.", nameof(location));
        }

        return temporary
            ? new GdbMiCommand("-break-insert", "-f", "-t", location)
            : new GdbMiCommand("-break-insert", "-f", location);
    }

    public static GdbMiCommand BreakCondition(int breakpointNumber, string condition)
    {
        if (breakpointNumber <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(breakpointNumber),
                breakpointNumber,
                "The breakpoint number must be positive.");
        }

        if (string.IsNullOrWhiteSpace(condition))
        {
            throw new ArgumentException("A breakpoint condition is required.", nameof(condition));
        }

        return new GdbMiCommand(
            "-break-condition",
            breakpointNumber.ToString(CultureInfo.InvariantCulture),
            condition);
    }

    public static GdbMiCommand BreakDelete() => new("-break-delete");

    public static GdbMiCommand TargetDetach() => new("-target-detach");

    public static GdbMiCommand ContinueExecution() => new("-exec-continue");

    private static bool RequiresQuoting(string argument)
    {
        return argument.Length == 0 || argument.Any(character =>
            char.IsWhiteSpace(character) || character is '"' or '\\' or ',' or '{' or '}');
    }

    private static void AppendQuoted(StringBuilder builder, string value)
    {
        builder.Append('"');
        foreach (var character in value)
        {
            switch (character)
            {
                case '"':
                    builder.Append("\\\"");
                    break;
                case '\\':
                    builder.Append("\\\\");
                    break;
                case '\n':
                    builder.Append("\\n");
                    break;
                case '\r':
                    builder.Append("\\r");
                    break;
                case '\t':
                    builder.Append("\\t");
                    break;
                default:
                    builder.Append(character);
                    break;
            }
        }

        builder.Append('"');
    }
}
