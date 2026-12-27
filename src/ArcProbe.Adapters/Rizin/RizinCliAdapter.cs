using System.Text;
using System.Text.Json;
using System.Globalization;
using ArcProbe.Adapters.Processes;
using ArcProbe.Domain.Addresses;
using ArcProbe.Vfs.Ips;

namespace ArcProbe.Adapters.Rizin;

public sealed class RizinCliAdapter
{
    private const int XrefBatchSize = 128;
    private const int DefaultMaxCapturedBytes = 4_194_304;
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = false,
    };

    private readonly string _rizinExecutablePath;
    private readonly IExternalProcessRunner _processRunner;
    private readonly TimeSpan _timeout;
    private readonly int _maxCapturedBytes;

    public RizinCliAdapter(
        string rizinExecutablePath,
        IExternalProcessRunner processRunner,
        TimeSpan? timeout = null,
        int maxCapturedBytes = DefaultMaxCapturedBytes)
    {
        if (string.IsNullOrWhiteSpace(rizinExecutablePath))
        {
            throw new ArgumentException("A Rizin executable path is required.", nameof(rizinExecutablePath));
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

        _rizinExecutablePath = ResolveExecutablePath(rizinExecutablePath);
        _processRunner = processRunner;
        _timeout = timeout ?? DefaultTimeout;
        _maxCapturedBytes = maxCapturedBytes;
    }

    public async Task<RizinDisassembly> DisassembleAsync(
        IpsMemoryMap memoryMap,
        Address3DS address,
        int count,
        bool thumb = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(memoryMap);
        if (count <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(count), count, "The instruction count must be positive.");
        }

        await using var snapshot = await RizinSegmentSnapshot.CreateAsync(memoryMap, cancellationToken);
        var command = $"{snapshot.CreateMapCommands()} pdj {count} @ 0x{address.Value:X8}";
        var result = await RunAsync(snapshot, command, thumb, cancellationToken);
        return ParseDisassembly(result);
    }

    public async Task<IReadOnlyList<RizinSearchHit>> SearchImmediateValuesAsync(
        IpsMemoryMap memoryMap,
        ulong value,
        int byteWidth = 4,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(memoryMap);
        ValidateSearchValue(value, byteWidth);

        await using var snapshot = await RizinSegmentSnapshot.CreateAsync(memoryMap, cancellationToken);
        var ranges = string.Join(
            " ",
            memoryMap.Segments.Select(segment =>
            {
                var start = segment.VirtualAddress.Value;
                var endInclusive = (ulong)start + (ulong)segment.Length - 1;
                return $"\"[0x{start:X8},0x{endInclusive:X8}]\"";
            }));
        var formattedValue = value.ToString($"X{byteWidth * 2}", CultureInfo.InvariantCulture);
        var searchCommand =
            $"{snapshot.CreateMapCommands()} /vj {byteWidth}le 0x{formattedValue} {ranges}";
        var searchResult = await RunAsync(snapshot, searchCommand, thumb: false, cancellationToken);
        var hits = ParseSearchHits(searchResult);
        if (hits.Count == 0)
        {
            return Array.AsReadOnly(Array.Empty<RizinSearchHit>());
        }

        var xrefsByHit = new List<IReadOnlyList<RizinXref>>(hits.Count);
        for (var batchStart = 0; batchStart < hits.Count; batchStart += XrefBatchSize)
        {
            var batchEnd = Math.Min(batchStart + XrefBatchSize, hits.Count);
            var xrefCommand = new StringBuilder(snapshot.CreateMapCommands());
            xrefCommand.Append(" aac;");
            for (var index = batchStart; index < batchEnd; index++)
            {
                xrefCommand.Append($" axtj @ 0x{hits[index].Address:X8};");
            }

            var xrefResult = await RunAsync(
                snapshot,
                xrefCommand.ToString(),
                thumb: false,
                cancellationToken);
            xrefsByHit.AddRange(ParseXrefGroups(xrefResult, batchEnd - batchStart));
        }

        var hitsWithXrefs = hits
            .Select((hit, index) => new RizinSearchHit(hit.Address, hit.Size, hit.Flag, xrefsByHit[index]))
            .ToArray();
        return Array.AsReadOnly(hitsWithXrefs);
    }

    private async Task<ProcessResult> RunAsync(
        RizinSegmentSnapshot snapshot,
        string command,
        bool thumb,
        CancellationToken cancellationToken)
    {
        var specification = new ProcessSpec(
            _rizinExecutablePath,
            [
                "-NN",
                "-q",
                "-n",
                "-e",
                "scr.color=0",
                "-e",
                "io.va=true",
                "-a",
                "arm",
                "-b",
                thumb ? "16" : "32",
                "-c",
                command,
                "--",
                snapshot.FirstSegmentFileName,
            ],
            snapshot.DirectoryPath,
            timeout: _timeout,
            maxCapturedBytes: _maxCapturedBytes);
        var result = await _processRunner.RunAsync(specification, cancellationToken);

        if (result.TimedOut)
        {
            throw CreateException(
                RizinAdapterFailureKind.TimedOut,
                $"Rizin process '{_rizinExecutablePath}' timed out after {result.Duration.TotalMilliseconds:F0} ms.",
                result,
                rawOutput: null,
                innerException: null);
        }

        if (result.ExitCode != 0)
        {
            var errorSummary = SummarizeError(result.StandardError);
            throw CreateException(
                RizinAdapterFailureKind.NonZeroExit,
                $"Rizin process '{_rizinExecutablePath}' exited with code {result.ExitCode}: {errorSummary}",
                result,
                rawOutput: null,
                innerException: null);
        }

        if (result.OutputTruncated)
        {
            throw CreateException(
                RizinAdapterFailureKind.OutputLimitExceeded,
                $"Rizin output exceeded the configured limit of {_maxCapturedBytes} bytes.",
                result,
                rawOutput: null,
                innerException: null);
        }

        return result;
    }

    private RizinDisassembly ParseDisassembly(ProcessResult result)
    {
        try
        {
            var json = NormalizeJsonOutput(result.StandardOutput);
            var items = JsonSerializer.Deserialize<List<RizinInstructionDto>>(json, JsonOptions)
                ?? throw new FormatException("The disassembly response was null.");
            var instructions = items.Select(item =>
            {
                if (item is null || item.Offset is null || item.Size is null || item.Bytes is null ||
                    item.Opcode is null || item.Disassembly is null)
                {
                    throw new FormatException("A disassembly instruction is missing a required field.");
                }

                return new RizinInstruction(
                    item.Offset.Value,
                    item.Size.Value,
                    item.Bytes,
                    item.Opcode,
                    item.Disassembly,
                    item.Esil,
                    item.Family,
                    item.Type,
                    item.Jump,
                    item.Fail,
                    item.FunctionAddress,
                    item.ReferencePointer);
            }).ToArray();
            return new RizinDisassembly(instructions);
        }
        catch (Exception exception) when (exception is JsonException or FormatException or ArgumentException)
        {
            throw CreateMalformedJsonException(result, exception);
        }
    }

    private IReadOnlyList<RizinSearchHit> ParseSearchHits(ProcessResult result)
    {
        try
        {
            var json = NormalizeJsonOutput(result.StandardOutput);
            var items = JsonSerializer.Deserialize<List<RizinSearchHitDto>>(json, JsonOptions)
                ?? throw new FormatException("The value search response was null.");
            var hits = items.Select(item =>
            {
                if (item is null || item.Address is null || item.Size is null || item.Flag is null)
                {
                    throw new FormatException("A value search hit is missing a required field.");
                }

                return new RizinSearchHit(item.Address.Value, item.Size.Value, item.Flag);
            }).ToArray();
            return Array.AsReadOnly(hits);
        }
        catch (Exception exception) when (exception is JsonException or FormatException or ArgumentException)
        {
            throw CreateMalformedJsonException(result, exception);
        }
    }

    private IReadOnlyList<IReadOnlyList<RizinXref>> ParseXrefGroups(ProcessResult result, int expectedCount)
    {
        try
        {
            var json = NormalizeJsonOutput(result.StandardOutput);
            var groups = SplitTopLevelJsonArrays(json)
                .Select(value =>
                    JsonSerializer.Deserialize<List<RizinXrefDto>>(value, JsonOptions)
                    ?? throw new FormatException("An xref response group was null."))
                .ToArray();

            if (groups.Length != expectedCount)
            {
                throw new FormatException(
                    $"Expected {expectedCount} xref groups but received {groups.Length}.");
            }

            return Array.AsReadOnly(groups.Select(group =>
            {
                var xrefs = group.Select(item =>
                {
                    if (item is null || item.From is null || item.To is null || item.Type is null)
                    {
                        throw new FormatException("An xref is missing a required field.");
                    }

                    return new RizinXref(item.From.Value, item.To.Value, item.Type);
                }).ToArray();
                return (IReadOnlyList<RizinXref>)Array.AsReadOnly(xrefs);
            }).ToArray());
        }
        catch (Exception exception) when (exception is JsonException or FormatException or ArgumentException)
        {
            throw CreateMalformedJsonException(result, exception);
        }
    }

    private RizinAdapterException CreateMalformedJsonException(
        ProcessResult result,
        Exception innerException)
    {
        return CreateException(
            RizinAdapterFailureKind.MalformedJson,
            $"Rizin process '{_rizinExecutablePath}' returned malformed JSON after {result.Duration.TotalMilliseconds:F0} ms.",
            result,
            result.StandardOutput,
            innerException);
    }

    private RizinAdapterException CreateException(
        RizinAdapterFailureKind failureKind,
        string message,
        ProcessResult result,
        string? rawOutput,
        Exception? innerException)
    {
        return new RizinAdapterException(
            message,
            failureKind,
            _rizinExecutablePath,
            result.ExitCode,
            result.Duration,
            result.StandardError,
            rawOutput,
            innerException);
    }

    private static void ValidateSearchValue(ulong value, int byteWidth)
    {
        if (byteWidth is not (1 or 2 or 4 or 8))
        {
            throw new ArgumentOutOfRangeException(
                nameof(byteWidth),
                byteWidth,
                "The search byte width must be 1, 2, 4, or 8.");
        }

        if (byteWidth < 8)
        {
            var maximumValue = (1UL << (byteWidth * 8)) - 1;
            if (value > maximumValue)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(value),
                    value,
                    $"The value does not fit within {byteWidth} bytes.");
            }
        }
    }

    private static string NormalizeJsonOutput(string output)
    {
        const string clearLine = "\u001b[2K\r";
        var offset = 0;
        while (output.AsSpan(offset).StartsWith(clearLine, StringComparison.Ordinal))
        {
            offset += clearLine.Length;
        }

        return output[offset..].Trim();
    }

    private static IReadOnlyList<string> SplitTopLevelJsonArrays(string json)
    {
        var values = new List<string>();
        var index = 0;
        while (index < json.Length)
        {
            while (index < json.Length && char.IsWhiteSpace(json[index]))
            {
                index++;
            }

            if (index == json.Length)
            {
                break;
            }

            if (json[index] != '[')
            {
                throw new FormatException("Each xref response must be a JSON array.");
            }

            var start = index;
            var depth = 0;
            var inString = false;
            var escaped = false;
            for (; index < json.Length; index++)
            {
                var character = json[index];
                if (inString)
                {
                    if (escaped)
                    {
                        escaped = false;
                    }
                    else if (character == '\\')
                    {
                        escaped = true;
                    }
                    else if (character == '"')
                    {
                        inString = false;
                    }

                    continue;
                }

                if (character == '"')
                {
                    inString = true;
                }
                else if (character is '[' or '{')
                {
                    depth++;
                }
                else if (character is ']' or '}')
                {
                    depth--;
                    if (depth == 0)
                    {
                        values.Add(json[start..(index + 1)]);
                        index++;
                        break;
                    }
                }
            }

            if (depth != 0 || inString)
            {
                throw new FormatException("The xref JSON response is incomplete.");
            }
        }

        if (values.Count == 0)
        {
            throw new FormatException("The xref response was empty.");
        }

        return values;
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

    private static string ResolveExecutablePath(string executablePath)
    {
        if (Path.IsPathFullyQualified(executablePath) ||
            (!executablePath.Contains(Path.DirectorySeparatorChar) &&
             !executablePath.Contains(Path.AltDirectorySeparatorChar)))
        {
            return executablePath;
        }

        return Path.GetFullPath(executablePath);
    }

    private sealed class RizinSegmentSnapshot : IAsyncDisposable
    {
        private RizinSegmentSnapshot(
            string directoryPath,
            IReadOnlyList<string> segmentFileNames,
            IReadOnlyList<MemorySegment> segments)
        {
            DirectoryPath = directoryPath;
            SegmentFileNames = segmentFileNames;
            _segments = segments;
        }

        private readonly IReadOnlyList<MemorySegment> _segments;

        public string DirectoryPath { get; }

        public IReadOnlyList<string> SegmentFileNames { get; }

        public string FirstSegmentFileName => SegmentFileNames[0];

        public static async Task<RizinSegmentSnapshot> CreateAsync(
            IpsMemoryMap memoryMap,
            CancellationToken cancellationToken)
        {
            if (memoryMap.Segments.Count == 0)
            {
                throw new ArgumentException(
                    "The Rizin adapter requires at least one memory segment.",
                    nameof(memoryMap));
            }

            var directoryPath = Path.Combine(
                Path.GetTempPath(),
                $"ArcProbe.Rizin.{Guid.NewGuid():N}");
            var segmentFileNames = new List<string>(memoryMap.Segments.Count);
            var snapshot = new RizinSegmentSnapshot(
                directoryPath,
                segmentFileNames,
                memoryMap.Segments);

            try
            {
                Directory.CreateDirectory(directoryPath);
                for (var index = 0; index < memoryMap.Segments.Count; index++)
                {
                    var fileName = $"segment-{index:D5}.bin";
                    var filePath = Path.Combine(directoryPath, fileName);
                    await using var stream = new FileStream(
                        filePath,
                        FileMode.CreateNew,
                        FileAccess.Write,
                        FileShare.None,
                        bufferSize: 8192,
                        FileOptions.Asynchronous | FileOptions.SequentialScan);
                    await stream.WriteAsync(memoryMap.Segments[index].Bytes, cancellationToken);
                    segmentFileNames.Add(fileName);
                }

                return snapshot;
            }
            catch
            {
                snapshot.DisposeAsync().AsTask().GetAwaiter().GetResult();
                throw;
            }
        }

        public string CreateMapCommands()
        {
            var commands = new StringBuilder();
            for (var index = 1; index < SegmentFileNames.Count; index++)
            {
                commands.Append($"o {SegmentFileNames[index]}; ");
            }

            commands.Append("om-*; ");
            // The controlled invocation receives its first file as fd 3 and opens each later file sequentially.
            for (var index = 0; index < SegmentFileNames.Count; index++)
            {
                var segment = _segments[index];
                commands.Append(
                    $"om {index + 3} 0x{segment.VirtualAddress.Value:X8} 0x{segment.Length:X} " +
                    $"0x00000000 7 segment-{index:D5}; ");
            }

            return commands.ToString();
        }

        public ValueTask DisposeAsync()
        {
            try
            {
                if (Directory.Exists(DirectoryPath))
                {
                    Directory.Delete(DirectoryPath, recursive: true);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }

            return ValueTask.CompletedTask;
        }
    }
}

public enum RizinAdapterFailureKind
{
    NonZeroExit,
    TimedOut,
    OutputLimitExceeded,
    MalformedJson,
}

public sealed class RizinAdapterException : Exception
{
    internal RizinAdapterException(
        string message,
        RizinAdapterFailureKind failureKind,
        string executablePath,
        int? exitCode,
        TimeSpan duration,
        string standardError,
        string? rawOutput,
        Exception? innerException)
        : base(message, innerException)
    {
        FailureKind = failureKind;
        ExecutablePath = executablePath;
        ExitCode = exitCode;
        Duration = duration;
        StandardError = standardError;
        RawOutput = rawOutput;
    }

    public RizinAdapterFailureKind FailureKind { get; }

    public string ExecutablePath { get; }

    public int? ExitCode { get; }

    public TimeSpan Duration { get; }

    public string StandardError { get; }

    public string? RawOutput { get; }
}
