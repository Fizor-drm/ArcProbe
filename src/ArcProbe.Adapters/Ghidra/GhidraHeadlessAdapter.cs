using System.Globalization;
using System.Text;
using System.Text.Json;
using ArcProbe.Adapters.Processes;
using ArcProbe.Domain.Diagnostics;

namespace ArcProbe.Adapters.Ghidra;

public interface IGhidraAnalysisCache
{
    string CacheDirectory { get; }

    Task<GhidraResult?> GetAsync(GhidraRequest request, CancellationToken cancellationToken = default);

    Task PutAsync(
        GhidraRequest request,
        GhidraResult result,
        CancellationToken cancellationToken = default);
}

public sealed class GhidraHeadlessAdapter
{
    public const string DefaultAdapterVersion = "1.0.0";
    public const string DefaultProjectName = "ArcProbe";
    public const string DefaultPostScriptName = "ArcProbeDecompile.py";
    public const string AdapterErrorCode = "L5-GHIDRA-001";
    public const int DefaultMaxCapturedBytes = 4_194_304;
    private const int MaximumJsonDepth = 32;
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);
    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = MaximumJsonDepth,
    };

    private readonly string _executablePath;
    private readonly IExternalProcessRunner _processRunner;
    private readonly IGhidraAnalysisCache? _cache;
    private readonly string? _cacheDirectory;
    private readonly TimeSpan _timeout;
    private readonly int _maxCapturedBytes;
    private readonly string _projectName;
    private readonly string _postScriptName;
    private readonly string? _scriptDirectory;

    public GhidraHeadlessAdapter(
        string executablePath,
        IExternalProcessRunner processRunner,
        IGhidraAnalysisCache? cache = null,
        TimeSpan? timeout = null,
        int maxCapturedBytes = DefaultMaxCapturedBytes,
        string projectName = DefaultProjectName,
        string postScriptName = DefaultPostScriptName,
        string? scriptDirectory = null,
        string? cacheDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        ArgumentNullException.ThrowIfNull(processRunner);
        ArgumentException.ThrowIfNullOrWhiteSpace(projectName);
        ArgumentException.ThrowIfNullOrWhiteSpace(postScriptName);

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

        if (scriptDirectory is not null && string.IsNullOrWhiteSpace(scriptDirectory))
        {
            throw new ArgumentException("A script directory cannot be empty.", nameof(scriptDirectory));
        }

        if (cacheDirectory is not null && string.IsNullOrWhiteSpace(cacheDirectory))
        {
            throw new ArgumentException("A cache directory cannot be empty.", nameof(cacheDirectory));
        }

        var resolvedCacheDirectory = cacheDirectory is null
            ? null
            : Path.TrimEndingDirectorySeparator(Path.GetFullPath(cacheDirectory));
        if (cache is not null)
        {
            if (string.IsNullOrWhiteSpace(cache.CacheDirectory))
            {
                throw new ArgumentException(
                    "The configured Ghidra cache must expose its cache directory.",
                    nameof(cache));
            }

            var cacheProvidedDirectory = Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(cache.CacheDirectory));
            if (resolvedCacheDirectory is not null &&
                !string.Equals(
                    resolvedCacheDirectory,
                    cacheProvidedDirectory,
                    PathComparison))
            {
                throw new ArgumentException(
                    "The explicit cache directory must match the configured Ghidra cache directory.",
                    nameof(cacheDirectory));
            }

            resolvedCacheDirectory = cacheProvidedDirectory;
        }

        _executablePath = executablePath;
        _processRunner = processRunner;
        _cache = cache;
        _cacheDirectory = resolvedCacheDirectory;
        _timeout = timeout ?? DefaultTimeout;
        _maxCapturedBytes = maxCapturedBytes;
        _projectName = projectName;
        _postScriptName = postScriptName;
        _scriptDirectory = scriptDirectory;
    }

    public string AdapterVersion => DefaultAdapterVersion;

    public async Task<GhidraResult> DecompileAsync(
        GhidraRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        ValidateProjectDirectory(request.ProjectDirectory);

        if (_cache is not null)
        {
            var cached = await _cache.GetAsync(request, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (cached is not null)
            {
                if (cached.Address != request.VirtualAddress)
                {
                    throw new InvalidDataException(
                        "The Ghidra cache returned a result for a different virtual address.");
                }

                return cached;
            }
        }

        ProcessResult processResult;
        try
        {
            processResult = await _processRunner.RunAsync(
                CreateProcessSpecification(request),
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw CreateRunnerException(exception);
        }

        cancellationToken.ThrowIfCancellationRequested();
        ValidateProcessResult(processResult);
        cancellationToken.ThrowIfCancellationRequested();
        var parsed = ParseResult(request, processResult, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        if (_cache is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await _cache.PutAsync(request, parsed, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }

        return parsed;
    }

    private void ValidateProjectDirectory(string projectDirectory)
    {
        if (_cacheDirectory is null)
        {
            throw new InvalidOperationException(
                "A configured Ghidra cache directory is required to contain the headless project directory.");
        }

        var cacheRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_cacheDirectory));
        var projectPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectDirectory));
        var relativePath = Path.GetRelativePath(cacheRoot, projectPath);
        if (relativePath == "." ||
            relativePath == ".." ||
            relativePath.StartsWith(
                $"..{Path.DirectorySeparatorChar}",
                StringComparison.Ordinal) ||
            Path.IsPathRooted(relativePath))
        {
            throw new ArgumentException(
                "The Ghidra project directory must be a child of the configured cache directory.",
                nameof(projectDirectory));
        }

        RejectReparsePointAncestors(cacheRoot, projectPath);
    }

    private static void RejectReparsePointAncestors(string cacheRoot, string projectPath)
    {
        var current = projectPath;
        while (!string.Equals(current, cacheRoot, PathComparison))
        {
            try
            {
                var attributes = File.GetAttributes(current);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new ArgumentException(
                        "The Ghidra project directory cannot traverse a reparse point inside the cache directory.",
                        nameof(projectPath));
                }

                if ((attributes & FileAttributes.Directory) == 0)
                {
                    throw new ArgumentException(
                        "Every existing component of the Ghidra project path must be a directory.",
                        nameof(projectPath));
                }
            }
            catch (ArgumentException)
            {
                throw;
            }
            catch (FileNotFoundException)
            {
            }
            catch (DirectoryNotFoundException)
            {
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException(
                    "The Ghidra project directory containment could not be verified.",
                    exception);
            }

            var parent = Path.GetDirectoryName(current);
            if (parent is null || string.Equals(parent, current, PathComparison))
            {
                throw new ArgumentException(
                    "The Ghidra project directory must be a child of the configured cache directory.",
                    nameof(projectPath));
            }

            current = Path.TrimEndingDirectorySeparator(parent);
        }
    }

    private ProcessSpec CreateProcessSpecification(GhidraRequest request)
    {
        var arguments = new List<string>
        {
            request.ProjectDirectory,
            _projectName,
            "-import",
            request.BinaryPath,
        };

        if (_scriptDirectory is not null)
        {
            arguments.Add("-scriptPath");
            arguments.Add(_scriptDirectory);
        }

        arguments.Add("-postScript");
        arguments.Add(_postScriptName);
        arguments.Add(FormatAddress(request.VirtualAddress));
        return new ProcessSpec(
            _executablePath,
            arguments,
            timeout: _timeout,
            maxCapturedBytes: _maxCapturedBytes);
    }

    private void ValidateProcessResult(ProcessResult result)
    {
        if (result.TimedOut)
        {
            throw CreateException(
                GhidraAdapterFailureKind.TimedOut,
                $"Ghidra process '{_executablePath}' timed out after {result.Duration.TotalMilliseconds:F0} ms.",
                result,
                result.StandardError);
        }

        var standardOutputBytes = Encoding.UTF8.GetByteCount(result.StandardOutput);
        var standardErrorBytes = Encoding.UTF8.GetByteCount(result.StandardError);
        if (result.OutputTruncated ||
            standardOutputBytes > _maxCapturedBytes ||
            standardErrorBytes > _maxCapturedBytes)
        {
            var actual = standardErrorBytes > standardOutputBytes
                ? result.StandardError
                : result.StandardOutput;
            var capturedBytes = Math.Max(standardOutputBytes, standardErrorBytes);
            throw CreateException(
                GhidraAdapterFailureKind.OutputLimitExceeded,
                $"Ghidra output exceeded the configured limit of {_maxCapturedBytes} bytes " +
                $"({capturedBytes} captured bytes).",
                result,
                actual);
        }

        if (result.ExitCode != 0)
        {
            throw CreateException(
                GhidraAdapterFailureKind.NonZeroExit,
                $"Ghidra process '{_executablePath}' exited with code {result.ExitCode}.",
                result,
                result.StandardError);
        }
    }

    private GhidraResult ParseResult(
        GhidraRequest request,
        ProcessResult processResult,
        CancellationToken cancellationToken)
    {
        // The external post-script contract is deliberately narrow:
        // address, function {name, signature, returnType, callingConvention, isThunk},
        // pseudocode, and localTypes [{name, declaration}]. Other JSON properties are ignored.
        var rawOutput = processResult.StandardOutput;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var document = JsonDocument.Parse(rawOutput, DocumentOptions);
            cancellationToken.ThrowIfCancellationRequested();
            var root = RequireObject(document.RootElement, "Ghidra response");
            var addressText = ReadRequiredString(root, "address");
            if (!TryParseHexAddress(addressText, out var address) || address != request.VirtualAddress)
            {
                throw new FormatException(
                    "The documented address field does not match the requested virtual address.");
            }

            var functionElement = ReadRequiredObject(root, "function");
            cancellationToken.ThrowIfCancellationRequested();
            var function = new GhidraFunctionMetadata(
                ReadRequiredString(functionElement, "name"),
                ReadRequiredString(functionElement, "signature"),
                ReadOptionalString(functionElement, "returnType"),
                ReadOptionalString(functionElement, "callingConvention"),
                ReadOptionalBoolean(functionElement, "isThunk") ?? false);
            var pseudocode = ReadRequiredString(root, "pseudocode");
            var localTypes = ReadLocalTypes(root, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return new GhidraResult(address, function, pseudocode, localTypes);
        }
        catch (Exception exception) when (
            exception is JsonException or FormatException or InvalidOperationException)
        {
            throw CreateException(
                GhidraAdapterFailureKind.MalformedJson,
                $"Ghidra process '{_executablePath}' returned an invalid documented result.",
                processResult,
                rawOutput,
                exception);
        }
    }

    private GhidraAdapterException CreateException(
        GhidraAdapterFailureKind failureKind,
        string message,
        ProcessResult result,
        string actual,
        Exception? innerException = null)
    {
        var diagnostic = new Diagnostic(
            AdapterErrorCode,
            DiagnosticSeverity.Error,
            _executablePath,
            "valid Ghidra function analysis output",
            actual,
            "Inspect the raw Ghidra output and correct the external tool invocation before retrying.");
        return new GhidraAdapterException(
            message,
            failureKind,
            _executablePath,
            result.ExitCode,
            result.Duration,
            result.StandardError,
            result.StandardOutput,
            diagnostic,
            result.TimedOut,
            result.OutputTruncated,
            innerException);
    }

    private GhidraAdapterException CreateRunnerException(Exception exception)
    {
        var processResult = FindProcessResult(exception);
        var detail = DescribeRunnerFailure(exception);
        if (processResult is not null)
        {
            return CreateException(
                GhidraAdapterFailureKind.RunnerFailure,
                $"Ghidra process '{_executablePath}' failed after producing a process result: {detail}",
                processResult,
                detail,
                exception);
        }

        var diagnostic = new Diagnostic(
            AdapterErrorCode,
            DiagnosticSeverity.Error,
            _executablePath,
            "the Ghidra external process starts and completes",
            detail,
            "Check the configured Ghidra executable, project directory, script, and runtime before retrying.");
        return new GhidraAdapterException(
            $"Ghidra process '{_executablePath}' failed to start or complete: {detail}",
            GhidraAdapterFailureKind.RunnerFailure,
            _executablePath,
            exitCode: null,
            duration: TimeSpan.Zero,
            standardError: detail,
            rawOutput: null,
            diagnostic: diagnostic,
            timedOut: false,
            outputTruncated: false,
            innerException: exception);
    }

    private static ProcessResult? FindProcessResult(Exception exception)
    {
        if (exception.Data["ProcessResult"] is ProcessResult processResult)
        {
            return processResult;
        }

        if (exception is AggregateException aggregateException)
        {
            return aggregateException
                .Flatten()
                .InnerExceptions
                .Select(FindProcessResult)
                .FirstOrDefault(result => result is not null);
        }

        return exception.InnerException is null
            ? null
            : FindProcessResult(exception.InnerException);
    }

    private static string DescribeRunnerFailure(Exception exception)
    {
        if (exception is AggregateException aggregateException)
        {
            return string.Join(
                "; ",
                aggregateException.Flatten().InnerExceptions.Select(DescribeRunnerFailure));
        }

        var message = exception.Message.Trim();
        return message.Length == 0
            ? exception.GetType().Name
            : $"{exception.GetType().Name}: {message}";
    }

    private static IReadOnlyList<GhidraLocalType> ReadLocalTypes(
        JsonElement root,
        CancellationToken cancellationToken)
    {
        var localTypesElement = ReadRequiredProperty(root, "localTypes");
        if (localTypesElement.ValueKind != JsonValueKind.Array)
        {
            throw new FormatException("The documented localTypes field must be an array.");
        }

        var localTypes = new List<GhidraLocalType>();
        foreach (var item in localTypesElement.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var itemObject = RequireObject(item, "local type");
            localTypes.Add(new GhidraLocalType(
                ReadRequiredString(itemObject, "name"),
                ReadRequiredString(itemObject, "declaration")));
        }

        cancellationToken.ThrowIfCancellationRequested();
        return localTypes;
    }

    private static JsonElement RequireObject(JsonElement element, string description)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException($"The {description} must be a JSON object.");
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!names.Add(property.Name))
            {
                throw new FormatException($"The {description} contains duplicate property '{property.Name}'.");
            }
        }

        return element;
    }

    private static JsonElement ReadRequiredObject(JsonElement parent, string propertyName) =>
        RequireObject(ReadRequiredProperty(parent, propertyName), $"documented {propertyName} field");

    private static string ReadRequiredString(JsonElement parent, string propertyName)
    {
        var element = ReadRequiredProperty(parent, propertyName);
        if (element.ValueKind != JsonValueKind.String)
        {
            throw new FormatException($"The documented {propertyName} field must be a string.");
        }

        var value = element.GetString();
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new FormatException($"The documented {propertyName} field cannot be empty.");
        }

        return value;
    }

    private static string? ReadOptionalString(JsonElement parent, string propertyName)
    {
        if (!parent.TryGetProperty(propertyName, out var element) ||
            element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            throw new FormatException($"The documented {propertyName} field must be a string or null.");
        }

        return element.GetString();
    }

    private static bool? ReadOptionalBoolean(JsonElement parent, string propertyName)
    {
        if (!parent.TryGetProperty(propertyName, out var element) ||
            element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw new FormatException($"The documented {propertyName} field must be a boolean or null.");
        }

        return element.GetBoolean();
    }

    private static JsonElement ReadRequiredProperty(JsonElement parent, string propertyName)
    {
        if (!parent.TryGetProperty(propertyName, out var element))
        {
            throw new FormatException($"The Ghidra response is missing documented field '{propertyName}'.");
        }

        return element;
    }

    private static bool TryParseHexAddress(string text, out ulong address)
    {
        address = 0;
        var value = text.Trim();
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            value = value[2..];
        }

        return value.Length is > 0 and <= 16 &&
            ulong.TryParse(value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out address);
    }

    private static string FormatAddress(ulong address) =>
        string.Create(CultureInfo.InvariantCulture, $"0x{address:X8}");

    private static StringComparison PathComparison => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;
}

public enum GhidraAdapterFailureKind
{
    NonZeroExit,
    TimedOut,
    OutputLimitExceeded,
    MalformedJson,
    RunnerFailure,
}

public sealed class GhidraAdapterException : Exception
{
    internal GhidraAdapterException(
        string message,
        GhidraAdapterFailureKind failureKind,
        string executablePath,
        int? exitCode,
        TimeSpan duration,
        string standardError,
        string? rawOutput,
        Diagnostic diagnostic,
        bool timedOut,
        bool outputTruncated,
        Exception? innerException)
        : base(message, innerException)
    {
        FailureKind = failureKind;
        ExecutablePath = executablePath;
        ExitCode = exitCode;
        Duration = duration;
        StandardError = standardError;
        RawOutput = rawOutput;
        Diagnostic = diagnostic;
        TimedOut = timedOut;
        OutputTruncated = outputTruncated;
    }

    public GhidraAdapterFailureKind FailureKind { get; }

    public string ExecutablePath { get; }

    public int? ExitCode { get; }

    public TimeSpan Duration { get; }

    public string StandardError { get; }

    public string? RawOutput { get; }

    public Diagnostic Diagnostic { get; }

    public bool TimedOut { get; }

    public bool OutputTruncated { get; }
}
