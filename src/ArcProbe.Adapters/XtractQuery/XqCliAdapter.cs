using System.Text;
using System.Text.Json;
using ArcProbe.Adapters.Processes;
using ArcProbe.Domain.Diagnostics;

namespace ArcProbe.Adapters.XtractQuery;

public enum XqCliAdapterFailureKind
{
    TimedOut,
    NonZeroExit,
    OutputLimitExceeded,
    MalformedJson,
}

public sealed class XqCliAdapterException : Exception
{
    internal XqCliAdapterException(
        string message,
        XqCliAdapterFailureKind failureKind,
        string executablePath,
        int exitCode,
        TimeSpan duration,
        string standardError,
        bool outputTruncated,
        string? rawOutput,
        Exception? innerException = null)
        : base(message, innerException)
    {
        FailureKind = failureKind;
        ExecutablePath = executablePath;
        ExitCode = exitCode;
        Duration = duration;
        StandardError = standardError;
        OutputTruncated = outputTruncated;
        RawOutput = rawOutput;
    }

    public XqCliAdapterFailureKind FailureKind { get; }

    public string ExecutablePath { get; }

    public int ExitCode { get; }

    public TimeSpan Duration { get; }

    public string StandardError { get; }

    public bool OutputTruncated { get; }

    public string? RawOutput { get; }
}

public sealed class XqCliAdapter
{
    public const int DefaultMaxCapturedBytes = 4_194_304;
    private const int MaximumJsonDepth = 64;
    private const int MaximumPropertiesPerObject = 64;
    private const int MaximumArgumentsPerFunction = 4_096;
    private const int MaximumNormalizedRecords = 65_536;
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);
    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = MaximumJsonDepth,
    };

    private readonly string _executablePath;
    private readonly IExternalProcessRunner _processRunner;
    private readonly TimeSpan _timeout;
    private readonly int _maxCapturedBytes;
    private readonly MethodMappingStore _methodMappings;

    public XqCliAdapter(
        string executablePath,
        IExternalProcessRunner processRunner,
        TimeSpan? timeout = null,
        int maxCapturedBytes = DefaultMaxCapturedBytes,
        MethodMappingStore? methodMappings = null)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            throw new ArgumentException("An XtractQuery executable path is required.", nameof(executablePath));
        }

        ArgumentNullException.ThrowIfNull(processRunner);
        if (timeout is not null && timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "The timeout must be positive.");
        }

        if (maxCapturedBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxCapturedBytes),
                maxCapturedBytes,
                "The maximum captured byte count must be positive.");
        }

        _executablePath = executablePath;
        _processRunner = processRunner;
        _timeout = timeout ?? DefaultTimeout;
        _maxCapturedBytes = maxCapturedBytes;
        _methodMappings = methodMappings ?? new MethodMappingStore(
            new Dictionary<string, string>(StringComparer.Ordinal));
    }

    public XqCliAdapter(
        string executablePath,
        IExternalProcessRunner processRunner,
        MethodMappingStore methodMappings,
        TimeSpan? timeout = null,
        int maxCapturedBytes = DefaultMaxCapturedBytes)
        : this(executablePath, processRunner, timeout, maxCapturedBytes, methodMappings)
    {
    }

    public async Task<XtractQueryResult> DecompileAsync(
        string xqPath,
        CancellationToken cancellationToken = default)
    {
        return await DecompileAsync(new XtractQueryRequest(xqPath), cancellationToken).ConfigureAwait(false);
    }

    public async Task<XtractQueryResult> DecompileAsync(
        XtractQueryRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        if (request.Operation != XtractQueryOperation.Decompile)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                request.Operation,
                "The XtractQuery operation is not supported.");
        }

        var specification = new ProcessSpec(
            _executablePath,
            ["-o", "e", "-f", request.XqPath],
            timeout: _timeout,
            maxCapturedBytes: _maxCapturedBytes);
        var result = await _processRunner.RunAsync(specification, cancellationToken).ConfigureAwait(false);
        ArgumentNullException.ThrowIfNull(result);
        cancellationToken.ThrowIfCancellationRequested();

        EnsureSuccessfulResult(result);
        return await ParseResultAsync(result, cancellationToken).ConfigureAwait(false);
    }

    private void EnsureSuccessfulResult(ProcessResult result)
    {
        if (result.TimedOut)
        {
            throw CreateException(
                XqCliAdapterFailureKind.TimedOut,
                $"XtractQuery process '{_executablePath}' timed out after {result.Duration.TotalMilliseconds:F0} ms.",
                result,
                rawOutput: null);
        }

        if (result.ExitCode != 0)
        {
            throw CreateException(
                XqCliAdapterFailureKind.NonZeroExit,
                $"XtractQuery process '{_executablePath}' exited with code {result.ExitCode}: {SummarizeError(result.StandardError)}",
                result,
                rawOutput: null);
        }

        if (result.OutputTruncated || Encoding.UTF8.GetByteCount(result.StandardOutput) > _maxCapturedBytes)
        {
            throw CreateException(
                XqCliAdapterFailureKind.OutputLimitExceeded,
                $"XtractQuery output exceeded the configured limit of {_maxCapturedBytes} bytes.",
                result,
                rawOutput: null);
        }
    }

    private async Task<XtractQueryResult> ParseResultAsync(
        ProcessResult result,
        CancellationToken cancellationToken)
    {
        try
        {
            var json = result.StandardOutput;
            if (json.Length > 0 && json[0] == '\uFEFF')
            {
                json = json[1..];
            }

            json = json.Trim();
            using var document = JsonDocument.Parse(json, DocumentOptions);
            var context = new NormalizationContext(cancellationToken);
            return await NormalizeAsync(document.RootElement, result.StandardOutput, context)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is JsonException or FormatException or ArgumentException)
        {
            throw CreateException(
                XqCliAdapterFailureKind.MalformedJson,
                $"XtractQuery process '{_executablePath}' returned malformed JSON after {result.Duration.TotalMilliseconds:F0} ms.",
                result,
                result.StandardOutput,
                exception);
        }
    }

    private async Task<XtractQueryResult> NormalizeAsync(
        JsonElement root,
        string rawJson,
        NormalizationContext context)
    {
        await Task.Yield();
        context.ThrowIfCancellationRequested();

        var rootProperties = ReadProperties(root, "response", MaximumPropertiesPerObject, context);
        if (!TryGetProperty(rootProperties, "functions", out var functionsElement) ||
            functionsElement.ValueKind != JsonValueKind.Array)
        {
            throw new FormatException("The XtractQuery response must contain a 'functions' array.");
        }

        var functions = new List<XtractQueryFunction>();
        var calls = new List<XtractQueryCall>();
        var constants = new List<XtractQueryConstant>();
        var sourceLocations = new List<XtractQuerySourceLocation>();

        foreach (var functionElement in functionsElement.EnumerateArray())
        {
            context.ThrowIfCancellationRequested();
            context.AddRecord();
            var function = NormalizeFunction(
                functionElement,
                context,
                calls,
                constants,
                sourceLocations);
            functions.Add(function);
            context.ThrowIfCancellationRequested();
        }

        if (TryGetProperty(rootProperties, "calls", out var topLevelCalls))
        {
            if (topLevelCalls.ValueKind != JsonValueKind.Array)
            {
                throw new FormatException("The 'calls' property must be an array.");
            }

            foreach (var callElement in topLevelCalls.EnumerateArray())
            {
                context.ThrowIfCancellationRequested();
                context.AddRecord();
                calls.Add(NormalizeCall(callElement, callerSubId: null, context, sourceLocations));
                context.ThrowIfCancellationRequested();
            }
        }

        if (TryGetProperty(rootProperties, "constants", out var topLevelConstants))
        {
            if (topLevelConstants.ValueKind != JsonValueKind.Array)
            {
                throw new FormatException("The 'constants' property must be an array.");
            }

            foreach (var constantElement in topLevelConstants.EnumerateArray())
            {
                context.ThrowIfCancellationRequested();
                context.AddRecord();
                constants.Add(NormalizeConstant(constantElement, context, sourceLocations));
                context.ThrowIfCancellationRequested();
            }
        }

        var rawLocations = GetSingleAlias(
            rootProperties,
            ["rawSourceLocations", "sourceLocations"],
            required: false,
            "raw source locations");
        if (rawLocations is not null)
        {
            if (rawLocations.Value.ValueKind != JsonValueKind.Array)
            {
                throw new FormatException("Raw source locations must be an array.");
            }

            foreach (var locationElement in rawLocations.Value.EnumerateArray())
            {
                context.ThrowIfCancellationRequested();
                context.AddRecord();
                sourceLocations.Add(NormalizeLocation(locationElement, context));
                context.ThrowIfCancellationRequested();
            }
        }

        var result = new XtractQueryResult(
            functions,
            calls,
            constants,
            sourceLocations,
            rawJson,
            context.Warnings);
        context.ThrowIfCancellationRequested();
        return result;
    }

    private XtractQueryFunction NormalizeFunction(
        JsonElement element,
        NormalizationContext context,
        List<XtractQueryCall> calls,
        List<XtractQueryConstant> constants,
        List<XtractQuerySourceLocation> sourceLocations)
    {
        context.ThrowIfCancellationRequested();
        var properties = ReadProperties(element, "function", MaximumPropertiesPerObject, context);
        var subIdElement = GetSingleAlias(properties, ["subId", "id"], required: false, "function identifier") ??
            GetSingleAlias(properties, ["name"], required: true, "function identifier");
        context.ThrowIfCancellationRequested();
        var subId = ReadRequiredString(
            subIdElement!.Value,
            "function identifier");
        var name = ResolveName(subId, context);
        var arguments = ReadArguments(properties, context);
        var sourceLocation = ReadOptionalLocation(properties, sourceLocations, context);

        if (TryGetProperty(properties, "calls", out var nestedCalls))
        {
            if (nestedCalls.ValueKind != JsonValueKind.Array)
            {
                throw new FormatException("A function's 'calls' property must be an array.");
            }

            foreach (var callElement in nestedCalls.EnumerateArray())
            {
                context.ThrowIfCancellationRequested();
                context.AddRecord();
                calls.Add(NormalizeCall(callElement, subId, context, sourceLocations));
                context.ThrowIfCancellationRequested();
            }
        }

        if (TryGetProperty(properties, "constants", out var nestedConstants))
        {
            if (nestedConstants.ValueKind != JsonValueKind.Array)
            {
                throw new FormatException("A function's 'constants' property must be an array.");
            }

            foreach (var constantElement in nestedConstants.EnumerateArray())
            {
                context.ThrowIfCancellationRequested();
                context.AddRecord();
                constants.Add(NormalizeConstant(constantElement, context, sourceLocations));
                context.ThrowIfCancellationRequested();
            }
        }

        context.ThrowIfCancellationRequested();
        return new XtractQueryFunction(subId, name, arguments, sourceLocation);
    }

    private IReadOnlyList<string> ReadArguments(
        List<JsonProperty> functionProperties,
        NormalizationContext context)
    {
        context.ThrowIfCancellationRequested();
        var argumentsAlias = GetSingleAlias(
            functionProperties,
            ["arguments", "args"],
            required: false,
            "function arguments");
        if (argumentsAlias is null)
        {
            return Array.Empty<string>();
        }

        var argumentsElement = argumentsAlias.Value;
        if (argumentsElement.ValueKind != JsonValueKind.Array)
        {
            throw new FormatException("A function's 'arguments' property must be an array.");
        }

        var arguments = new List<string>();
        foreach (var argumentElement in argumentsElement.EnumerateArray())
        {
            context.ThrowIfCancellationRequested();
            if (arguments.Count >= MaximumArgumentsPerFunction)
            {
                throw new FormatException("A function has too many arguments.");
            }

            if (argumentElement.ValueKind == JsonValueKind.String)
            {
                arguments.Add(ReadRequiredString(argumentElement, "argument name"));
                continue;
            }

            if (argumentElement.ValueKind != JsonValueKind.Object)
            {
                throw new FormatException("An argument must be a string or an object with a string name or value.");
            }

            var properties = ReadProperties(argumentElement, "argument", MaximumPropertiesPerObject, context);
            arguments.Add(ReadRequiredString(
                GetSingleAlias(properties, ["name", "value"], required: true, "argument name")!.Value,
                "argument name"));
        }

        context.ThrowIfCancellationRequested();
        return arguments;
    }

    private XtractQueryCall NormalizeCall(
        JsonElement element,
        string? callerSubId,
        NormalizationContext context,
        List<XtractQuerySourceLocation> sourceLocations)
    {
        context.ThrowIfCancellationRequested();
        if (element.ValueKind == JsonValueKind.String)
        {
            if (callerSubId is null)
            {
                throw new FormatException("A top-level call must identify both caller and target.");
            }

            var stringTarget = ReadRequiredString(element, "call target");
            var stringCall = new XtractQueryCall(
                callerSubId,
                ResolveName(callerSubId, context),
                stringTarget,
                ResolveName(stringTarget, context),
                sourceLocation: null);
            context.ThrowIfCancellationRequested();
            return stringCall;
        }

        var properties = ReadProperties(element, "call", MaximumPropertiesPerObject, context);
        context.ThrowIfCancellationRequested();
        var targetSubId = ReadRequiredString(
            GetSingleAlias(
                properties,
                ["targetSubId", "target", "callee", "subId", "name"],
                required: true,
                "call target")!.Value,
            "call target");
        var callerElement = GetSingleAlias(
            properties,
            ["callerSubId", "caller", "from", "sourceSubId"],
            required: callerSubId is null,
            "call caller");
        var normalizedCaller = callerSubId;
        if (callerElement is not null)
        {
            var explicitCaller = ReadRequiredString(callerElement.Value, "call caller");
            if (callerSubId is not null && !string.Equals(callerSubId, explicitCaller, StringComparison.Ordinal))
            {
                throw new FormatException("A nested call's caller does not match its containing function.");
            }

            normalizedCaller = explicitCaller;
        }

        if (normalizedCaller is null)
        {
            throw new FormatException("A call must identify its caller.");
        }

        var sourceLocation = ReadOptionalLocation(properties, sourceLocations, context);
        var call = new XtractQueryCall(
            normalizedCaller,
            ResolveName(normalizedCaller, context),
            targetSubId,
            ResolveName(targetSubId, context),
            sourceLocation);
        context.ThrowIfCancellationRequested();
        return call;
    }

    private XtractQueryConstant NormalizeConstant(
        JsonElement element,
        NormalizationContext context,
        List<XtractQuerySourceLocation> sourceLocations)
    {
        context.ThrowIfCancellationRequested();
        if (element.ValueKind != JsonValueKind.Object)
        {
            return CreateConstant(
                name: null,
                element,
                sourceLocation: null,
                context);
        }

        var properties = ReadProperties(element, "constant", MaximumPropertiesPerObject, context);
        if (!TryGetProperty(properties, "value", out var valueElement))
        {
            throw new FormatException("A constant object must contain a 'value' property.");
        }

        string? name = null;
        if (TryGetProperty(properties, "name", out var nameElement))
        {
            name = ReadRequiredString(nameElement, "constant name");
        }

        var sourceLocation = ReadOptionalLocation(properties, sourceLocations, context);
        return CreateConstant(name, valueElement, sourceLocation, context);
    }

    private static XtractQueryConstant CreateConstant(
        string? name,
        JsonElement valueElement,
        XtractQuerySourceLocation? sourceLocation,
        NormalizationContext context)
    {
        context.ThrowIfCancellationRequested();
        var rawValue = valueElement.GetRawText();
        var (value, kind) = valueElement.ValueKind switch
        {
            JsonValueKind.String => (valueElement.GetString() ?? string.Empty, XtractQueryConstantKind.String),
            JsonValueKind.Number => (rawValue, XtractQueryConstantKind.Number),
            JsonValueKind.True => ("true", XtractQueryConstantKind.Boolean),
            JsonValueKind.False => ("false", XtractQueryConstantKind.Boolean),
            JsonValueKind.Null => ("null", XtractQueryConstantKind.Null),
            _ => throw new FormatException("A constant value must be a JSON primitive."),
        };

        context.ThrowIfCancellationRequested();
        return new XtractQueryConstant(name, value, rawValue, kind, sourceLocation);
    }

    private static XtractQuerySourceLocation? ReadOptionalLocation(
        List<JsonProperty> properties,
        List<XtractQuerySourceLocation> sourceLocations,
        NormalizationContext context)
    {
        context.ThrowIfCancellationRequested();
        var locationElement = GetSingleAlias(
            properties,
            ["source", "sourceLocation", "location"],
            required: false,
            "source location");
        if (locationElement is null || locationElement.Value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        var location = NormalizeLocation(locationElement.Value, context);
        sourceLocations.Add(location);
        context.ThrowIfCancellationRequested();
        return location;
    }

    private static XtractQuerySourceLocation NormalizeLocation(
        JsonElement element,
        NormalizationContext context)
    {
        context.ThrowIfCancellationRequested();
        var rawJson = element.GetRawText();
        if (element.ValueKind == JsonValueKind.String)
        {
            return new XtractQuerySourceLocation(
                element.GetString(),
                line: null,
                column: null,
                endLine: null,
                endColumn: null,
                rawJson);
        }

        var properties = ReadProperties(element, "source location", MaximumPropertiesPerObject, context);
        var filePathElement = GetSingleAlias(properties, ["file", "path"], required: false, "source file");
        string? filePath = null;
        if (filePathElement is not null && filePathElement.Value.ValueKind != JsonValueKind.Null)
        {
            filePath = ReadRequiredString(filePathElement.Value, "source file");
        }

        var line = ReadOptionalPosition(properties, ["line", "startLine"], context);
        var column = ReadOptionalPosition(properties, ["column", "startColumn"], context);
        var endLine = ReadOptionalPosition(properties, ["endLine"], context);
        var endColumn = ReadOptionalPosition(properties, ["endColumn"], context);
        context.ThrowIfCancellationRequested();
        return new XtractQuerySourceLocation(filePath, line, column, endLine, endColumn, rawJson);
    }

    private static int? ReadOptionalPosition(
        List<JsonProperty> properties,
        IReadOnlyList<string> aliases,
        NormalizationContext context)
    {
        context.ThrowIfCancellationRequested();
        var element = GetSingleAlias(properties, aliases, required: false, "source position");
        if (element is null || element.Value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.Value.ValueKind != JsonValueKind.Number || !element.Value.TryGetInt32(out var position))
        {
            throw new FormatException("A source position must be a 32-bit integer.");
        }

        if (position < 0)
        {
            throw new FormatException("Source positions cannot be negative.");
        }

        return position;
    }

    private string ResolveName(string subId, NormalizationContext context)
    {
        context.ThrowIfCancellationRequested();
        var resolution = _methodMappings.ResolveWithDiagnostic(subId);
        context.ThrowIfCancellationRequested();
        if (resolution.Warning is not null && context.WarnedSubIds.Add(subId))
        {
            context.Warnings.Add(resolution.Warning);
        }

        context.ThrowIfCancellationRequested();
        return resolution.MethodName;
    }

    private static List<JsonProperty> ReadProperties(
        JsonElement element,
        string description,
        int maximumProperties,
        NormalizationContext context)
    {
        context.ThrowIfCancellationRequested();
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException($"The {description} must be a JSON object.");
        }

        var properties = new List<JsonProperty>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            context.ThrowIfCancellationRequested();
            if (properties.Count >= maximumProperties)
            {
                throw new FormatException($"The {description} has too many properties.");
            }

            if (!names.Add(property.Name))
            {
                throw new FormatException($"The {description} contains duplicate property '{property.Name}'.");
            }

            properties.Add(property);
        }

        return properties;
    }

    private static JsonElement? GetSingleAlias(
        List<JsonProperty> properties,
        IReadOnlyList<string> aliases,
        bool required,
        string description)
    {
        JsonElement? selected = null;
        foreach (var alias in aliases)
        {
            if (!TryGetProperty(properties, alias, out var element))
            {
                continue;
            }

            if (selected is not null)
            {
                throw new FormatException($"The {description} is specified more than once.");
            }

            selected = element;
        }

        if (required && selected is null)
        {
            throw new FormatException($"The {description} is required.");
        }

        return selected;
    }

    private static bool TryGetProperty(
        List<JsonProperty> properties,
        string name,
        out JsonElement value)
    {
        foreach (var property in properties)
        {
            if (string.Equals(property.Name, name, StringComparison.Ordinal))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string ReadRequiredString(JsonElement element, string description)
    {
        if (element.ValueKind != JsonValueKind.String)
        {
            throw new FormatException($"The {description} must be a string.");
        }

        var value = element.GetString();
        if (string.IsNullOrWhiteSpace(value) || value.Contains('\0', StringComparison.Ordinal))
        {
            throw new FormatException($"The {description} must be a non-empty string.");
        }

        return value;
    }

    private XqCliAdapterException CreateException(
        XqCliAdapterFailureKind failureKind,
        string message,
        ProcessResult result,
        string? rawOutput,
        Exception? innerException = null)
    {
        return new XqCliAdapterException(
            message,
            failureKind,
            _executablePath,
            result.ExitCode,
            result.Duration,
            result.StandardError,
            result.OutputTruncated || Encoding.UTF8.GetByteCount(result.StandardOutput) > _maxCapturedBytes,
            rawOutput,
            innerException);
    }

    private static string SummarizeError(string standardError)
    {
        var trimmed = standardError.Trim();
        if (trimmed.Length == 0)
        {
            return "no standard error output";
        }

        const int maximumLength = 512;
        return trimmed.Length <= maximumLength ? trimmed : $"{trimmed[..maximumLength]}...";
    }

    private sealed class NormalizationContext
    {
        private int _recordCount;

        public NormalizationContext(CancellationToken cancellationToken)
        {
            CancellationToken = cancellationToken;
        }

        public CancellationToken CancellationToken { get; }

        public List<Diagnostic> Warnings { get; } = [];

        public HashSet<string> WarnedSubIds { get; } = new(StringComparer.Ordinal);

        public void AddRecord()
        {
            ThrowIfCancellationRequested();
            _recordCount++;
            if (_recordCount > MaximumNormalizedRecords)
            {
                throw new FormatException("The XtractQuery response contains too many records.");
            }
        }

        public void ThrowIfCancellationRequested()
        {
            CancellationToken.ThrowIfCancellationRequested();
        }
    }
}
