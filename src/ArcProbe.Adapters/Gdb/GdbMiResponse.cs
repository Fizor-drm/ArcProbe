using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;

namespace ArcProbe.Adapters.Gdb;

public enum GdbMiRecordKind
{
    Result,
    ExecutionAsync,
    StatusAsync,
    NotificationAsync,
    ConsoleStream,
    TargetStream,
    LogStream,
    Prompt,
}

public sealed record GdbMiTuple(IReadOnlyDictionary<string, string> Fields)
{
    public GdbMiTuple(IDictionary<string, string> fields)
        : this((IReadOnlyDictionary<string, string>)new ReadOnlyDictionary<string, string>(
            new Dictionary<string, string>(fields, StringComparer.Ordinal)))
    {
    }

    public string? GetString(string name)
    {
        return Fields.TryGetValue(name, out var value) ? value : null;
    }
}

public sealed record GdbMiRegisterValue(int Number, string Value);

public sealed record GdbMiMemoryValue
{
    public GdbMiMemoryValue(ulong begin, ulong offset, string contents)
    {
        if (string.IsNullOrEmpty(contents) || contents.Length % 2 != 0)
        {
            throw new ArgumentException(
                "Memory contents must contain an even, non-zero number of hexadecimal digits.",
                nameof(contents));
        }

        try
        {
            _ = Convert.FromHexString(contents);
        }
        catch (FormatException exception)
        {
            throw new ArgumentException("Memory contents must be hexadecimal.", nameof(contents), exception);
        }

        Begin = begin;
        Offset = offset;
        Contents = contents;
        Bytes = Array.AsReadOnly(Convert.FromHexString(contents));
    }

    public ulong Begin { get; }

    public ulong Offset { get; }

    public string Contents { get; }

    public IReadOnlyList<byte> Bytes { get; }
}

public sealed record GdbMiResponse
{
    private GdbMiResponse(
        int? token,
        GdbMiRecordKind kind,
        string? recordClass,
        string rawText,
        string? text,
        IReadOnlyDictionary<string, ParsedValue> values)
    {
        Token = token;
        Kind = kind;
        RecordClass = recordClass;
        RawText = rawText;
        Text = text;
        _values = values;
    }

    private readonly IReadOnlyDictionary<string, ParsedValue> _values;

    public int? Token { get; }

    public GdbMiRecordKind Kind { get; }

    public string? RecordClass { get; }

    public string RawText { get; }

    public string? Text { get; }

    public bool IsCommandResult => Kind == GdbMiRecordKind.Result;

    public bool IsSuccess => IsCommandResult && RecordClass is "done" or "connected" or "running";

    public bool IsError => IsCommandResult && RecordClass == "error";

    public string? Message => GetString("msg");

    public string? GetString(string name)
    {
        return _values.TryGetValue(name, out var value) ? value.Scalar : null;
    }

    public GdbMiTuple? GetTuple(string name)
    {
        return _values.TryGetValue(name, out var value) && value.Tuple is not null
            ? CreateTuple(value.Tuple)
            : null;
    }

    public IReadOnlyList<GdbMiTuple> GetTupleList(string name)
    {
        if (!_values.TryGetValue(name, out var value) || value.List is null)
        {
            return Array.Empty<GdbMiTuple>();
        }

        return Array.AsReadOnly(value.List
            .Where(item => item.Tuple is not null)
            .Select(item => CreateTuple(item.Tuple!))
            .ToArray());
    }

    public IReadOnlyList<GdbMiRegisterValue> GetRegisterValues()
    {
        var values = new List<GdbMiRegisterValue>();
        foreach (var tuple in GetTupleList("register-values"))
        {
            if (tuple.GetString("number") is { } numberText &&
                tuple.GetString("value") is { } value &&
                int.TryParse(numberText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
            {
                values.Add(new GdbMiRegisterValue(number, value));
            }
        }

        return Array.AsReadOnly(values.ToArray());
    }

    public IReadOnlyList<GdbMiMemoryValue> GetMemoryValues()
    {
        var values = new List<GdbMiMemoryValue>();
        foreach (var tuple in GetTupleList("memory"))
        {
            if (tuple.GetString("begin") is not { } beginText ||
                tuple.GetString("offset") is not { } offsetText ||
                tuple.GetString("contents") is not { } contents)
            {
                continue;
            }

            if (TryParseUnsigned(beginText, out var begin) &&
                TryParseUnsigned(offsetText, out var offset))
            {
                try
                {
                    values.Add(new GdbMiMemoryValue(begin, offset, contents));
                }
                catch (ArgumentException)
                {
                }
            }
        }

        return Array.AsReadOnly(values.ToArray());
    }

    public static bool TryParse(string line, out GdbMiResponse? response)
    {
        response = null;
        if (line == "(gdb)")
        {
            response = new GdbMiResponse(
                null,
                GdbMiRecordKind.Prompt,
                null,
                line,
                null,
                new Dictionary<string, ParsedValue>(StringComparer.Ordinal));
            return true;
        }

        if (string.IsNullOrEmpty(line))
        {
            return false;
        }

        var index = 0;
        while (index < line.Length && char.IsAsciiDigit(line[index]))
        {
            index++;
        }

        int? token = null;
        if (index > 0)
        {
            if (!int.TryParse(line[..index], NumberStyles.None, CultureInfo.InvariantCulture, out var parsedToken))
            {
                return false;
            }

            token = parsedToken;
        }

        if (index >= line.Length)
        {
            return false;
        }

        var prefix = line[index++];
        var kind = prefix switch
        {
            '^' => GdbMiRecordKind.Result,
            '*' => GdbMiRecordKind.ExecutionAsync,
            '+' => GdbMiRecordKind.StatusAsync,
            '=' => GdbMiRecordKind.NotificationAsync,
            '~' => GdbMiRecordKind.ConsoleStream,
            '@' => GdbMiRecordKind.TargetStream,
            '&' => GdbMiRecordKind.LogStream,
            _ => (GdbMiRecordKind?)null,
        };
        if (kind is null)
        {
            return false;
        }

        if (kind is GdbMiRecordKind.ConsoleStream or
            GdbMiRecordKind.TargetStream or
            GdbMiRecordKind.LogStream)
        {
            var text = TryParseCString(line, index, out var streamText, out var nextIndex) &&
                       nextIndex == line.Length
                ? streamText
                : null;
            response = new GdbMiResponse(
                token,
                kind.Value,
                null,
                line,
                text,
                new Dictionary<string, ParsedValue>(StringComparer.Ordinal));
            return true;
        }

        var classStart = index;
        while (index < line.Length && line[index] != ',')
        {
            index++;
        }

        var recordClass = line[classStart..index];
        if (recordClass.Length == 0)
        {
            return false;
        }

        if (index == line.Length)
        {
            response = new GdbMiResponse(
                token,
                kind.Value,
                recordClass,
                line,
                null,
                new Dictionary<string, ParsedValue>(StringComparer.Ordinal));
            return true;
        }

        index++;
        try
        {
            var values = ParseTupleBody(line, ref index, closingCharacter: '\0');
            if (index != line.Length)
            {
                return false;
            }

            response = new GdbMiResponse(token, kind.Value, recordClass, line, null, values);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static Dictionary<string, ParsedValue> ParseTupleBody(
        string text,
        ref int index,
        char closingCharacter)
    {
        var values = new Dictionary<string, ParsedValue>(StringComparer.Ordinal);
        while (true)
        {
            if (closingCharacter != '\0' && index < text.Length && text[index] == closingCharacter)
            {
                index++;
                return values;
            }

            var nameStart = index;
            while (index < text.Length && text[index] != '=')
            {
                if (text[index] is ',' or '}' or ']')
                {
                    throw new FormatException("An MI tuple field is missing '='.");
                }

                index++;
            }

            if (index == text.Length || index == nameStart)
            {
                throw new FormatException("An MI tuple field name is missing.");
            }

            var name = text[nameStart..index];
            index++;
            values[name] = ParseValue(text, ref index);

            if (index == text.Length)
            {
                if (closingCharacter != '\0')
                {
                    throw new FormatException("An MI tuple is incomplete.");
                }

                return values;
            }

            if (text[index] == closingCharacter && closingCharacter != '\0')
            {
                index++;
                return values;
            }

            if (text[index] != ',')
            {
                throw new FormatException("An MI tuple field separator is missing.");
            }

            index++;
        }
    }

    private static ParsedValue ParseValue(string text, ref int index)
    {
        if (index >= text.Length)
        {
            throw new FormatException("An MI tuple value is missing.");
        }

        if (text[index] == '"')
        {
            if (!TryParseCString(text, index, out var value, out index))
            {
                throw new FormatException("An MI string is malformed.");
            }

            return ParsedValue.FromScalar(value!);
        }

        if (text[index] == '{')
        {
            index++;
            return ParsedValue.FromTuple(ParseTupleBody(text, ref index, '}'));
        }

        if (text[index] == '[')
        {
            index++;
            return ParseList(text, ref index);
        }

        var start = index;
        while (index < text.Length && text[index] is not ',' and not '}' and not ']')
        {
            index++;
        }

        return ParsedValue.FromScalar(text[start..index]);
    }

    private static ParsedValue ParseList(string text, ref int index)
    {
        var values = new List<ParsedValue>();
        if (index < text.Length && text[index] == ']')
        {
            index++;
            return ParsedValue.FromList(values);
        }

        while (true)
        {
            values.Add(ParseValue(text, ref index));
            if (index >= text.Length)
            {
                throw new FormatException("An MI list is incomplete.");
            }

            if (text[index] == ']')
            {
                index++;
                return ParsedValue.FromList(values);
            }

            if (text[index] != ',')
            {
                throw new FormatException("An MI list separator is missing.");
            }

            index++;
        }
    }

    private static bool TryParseCString(
        string text,
        int start,
        out string? value,
        out int nextIndex)
    {
        value = null;
        nextIndex = start;
        if (start >= text.Length || text[start] != '"')
        {
            return false;
        }

        var builder = new StringBuilder();
        var index = start + 1;
        while (index < text.Length)
        {
            var character = text[index++];
            if (character == '"')
            {
                value = builder.ToString();
                nextIndex = index;
                return true;
            }

            if (character != '\\')
            {
                builder.Append(character);
                continue;
            }

            if (index >= text.Length)
            {
                return false;
            }

            var escaped = text[index++];
            switch (escaped)
            {
                case 'n':
                    builder.Append('\n');
                    break;
                case 'r':
                    builder.Append('\r');
                    break;
                case 't':
                    builder.Append('\t');
                    break;
                case '\\':
                    builder.Append('\\');
                    break;
                case '"':
                    builder.Append('"');
                    break;
                default:
                    builder.Append(escaped);
                    break;
            }
        }

        return false;
    }

    private static bool TryParseUnsigned(string text, out ulong value)
    {
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return ulong.TryParse(
                text[2..],
                NumberStyles.AllowHexSpecifier,
                CultureInfo.InvariantCulture,
                out value);
        }

        return ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    private static GdbMiTuple CreateTuple(Dictionary<string, ParsedValue> values)
    {
        var fields = values
            .Where(entry => entry.Value.Scalar is not null)
            .ToDictionary(entry => entry.Key, entry => entry.Value.Scalar!, StringComparer.Ordinal);
        return new GdbMiTuple((IDictionary<string, string>)fields);
    }

    private sealed record ParsedValue(
        string? Scalar,
        Dictionary<string, ParsedValue>? Tuple,
        List<ParsedValue>? List)
    {
        public static ParsedValue FromScalar(string value) => new(value, null, null);

        public static ParsedValue FromTuple(Dictionary<string, ParsedValue> value) => new(null, value, null);

        public static ParsedValue FromList(List<ParsedValue> value) => new(null, null, value);
    }
}
