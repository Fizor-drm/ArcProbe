using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading.Channels;
using ArcProbe.Adapters.Processes;

namespace ArcProbe.Adapters.Gdb;

public sealed class GdbMiAdapter : IAsyncDisposable
{
    private const int MaximumStandardErrorCharacters = 8192;
    private const int StandardOutputReadBufferSize = 4096;
    public const int DefaultMaximumStandardOutputBytes = 1_048_576;
    public const int DefaultMaximumBufferedEventBytes = 262_144;
    public const int DefaultMaximumBufferedEventCount = 64;
    private readonly IExternalProcessSessionFactory _sessionFactory;
    private readonly TimeSpan _cleanupTimeout;
    private readonly int _maximumStandardOutputBytes;
    private readonly int _maximumBufferedEventBytes;
    private readonly int _maximumBufferedEventCount;
    private readonly SemaphoreSlim _connectionGate = new(1, 1);
    private readonly SemaphoreSlim _commandGate = new(1, 1);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<GdbMiResponse>> _pending = new();
    private readonly Channel<GdbMiResponse> _events;
    private readonly object _cleanupGate = new();
    private readonly object _diagnosticGate = new();
    private readonly List<string> _cleanupDiagnostics = [];
    private readonly StringBuilder _standardError = new();
    private IExternalProcessSession? _session;
    private StreamWriter? _standardInput;
    private Task? _standardOutputTask;
    private Task? _standardErrorTask;
    private Task? _cleanupTask;
    private Exception? _outputLimitFailure;
    private long _bufferedEventBytes;
    private int _bufferedEventCount;
    private int _nextToken;

    public GdbMiAdapter(
        string gdbExecutablePath,
        string host,
        int port,
        IExternalProcessSessionFactory sessionFactory,
        TimeSpan? cleanupTimeout = null,
        int maximumStandardOutputBytes = DefaultMaximumStandardOutputBytes,
        int maximumBufferedEventBytes = DefaultMaximumBufferedEventBytes,
        int maximumBufferedEventCount = DefaultMaximumBufferedEventCount)
    {
        if (string.IsNullOrWhiteSpace(gdbExecutablePath))
        {
            throw new ArgumentException("A GDB executable path is required.", nameof(gdbExecutablePath));
        }

        if (string.IsNullOrWhiteSpace(host))
        {
            throw new ArgumentException("A GDB remote host is required.", nameof(host));
        }

        if (port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port), port, "The port must be between 1 and 65535.");
        }

        ArgumentNullException.ThrowIfNull(sessionFactory);
        if (cleanupTimeout is not null && cleanupTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(cleanupTimeout),
                cleanupTimeout,
                "The cleanup timeout must be positive.");
        }

        ValidatePositiveLimit(maximumStandardOutputBytes, nameof(maximumStandardOutputBytes));
        ValidatePositiveLimit(maximumBufferedEventBytes, nameof(maximumBufferedEventBytes));
        ValidatePositiveLimit(maximumBufferedEventCount, nameof(maximumBufferedEventCount));

        GdbExecutablePath = gdbExecutablePath;
        Host = host;
        Port = port;
        _sessionFactory = sessionFactory;
        _cleanupTimeout = cleanupTimeout ?? TimeSpan.FromSeconds(5);
        _maximumStandardOutputBytes = maximumStandardOutputBytes;
        _maximumBufferedEventBytes = maximumBufferedEventBytes;
        _maximumBufferedEventCount = maximumBufferedEventCount;
        _events = Channel.CreateBounded<GdbMiResponse>(
            new BoundedChannelOptions(maximumBufferedEventCount)
            {
                SingleReader = true,
                SingleWriter = true,
                AllowSynchronousContinuations = false,
                FullMode = BoundedChannelFullMode.Wait,
            });
    }

    public GdbMiAdapter(
        IExternalProcessSessionFactory sessionFactory,
        string host,
        int port,
        string gdbExecutablePath = "arm-none-eabi-gdb.exe",
        TimeSpan? cleanupTimeout = null,
        int maximumStandardOutputBytes = DefaultMaximumStandardOutputBytes,
        int maximumBufferedEventBytes = DefaultMaximumBufferedEventBytes,
        int maximumBufferedEventCount = DefaultMaximumBufferedEventCount)
        : this(
            gdbExecutablePath,
            host,
            port,
            sessionFactory,
            cleanupTimeout,
            maximumStandardOutputBytes,
            maximumBufferedEventBytes,
            maximumBufferedEventCount)
    {
    }

    public string GdbExecutablePath { get; }

    public string Host { get; }

    public int Port { get; }

    public int MaximumStandardOutputBytes => _maximumStandardOutputBytes;

    public int MaximumBufferedEventBytes => _maximumBufferedEventBytes;

    public int MaximumBufferedEventCount => _maximumBufferedEventCount;

    public bool TargetSelected { get; private set; }

    public bool CleanupCompleted { get; private set; }

    public bool CleanupAttempted { get; private set; }

    public bool BreakpointsDeletedCleanly { get; private set; }

    public bool DetachAcknowledged { get; private set; }

    public bool DetachedCleanly { get; private set; }

    public Exception? TerminationFailure { get; private set; }

    public string StandardError
    {
        get
        {
            lock (_standardError)
            {
                return _standardError.ToString();
            }
        }
    }

    public IReadOnlyList<string> GetCleanupDiagnostics()
    {
        lock (_diagnosticGate)
        {
            return _cleanupDiagnostics.ToArray();
        }
    }

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        await _connectionGate.WaitAsync(cancellationToken);
        try
        {
            if (_cleanupTask is not null)
            {
                throw new InvalidOperationException("The GDB/MI adapter cannot connect after cleanup.");
            }

            if (_session is not null)
            {
                throw new InvalidOperationException("The GDB/MI adapter is already connected.");
            }

            var specification = new ProcessSpec(
                GdbExecutablePath,
                ["--interpreter=mi3", "-nx"],
                maxCapturedBytes: _maximumStandardOutputBytes);
            var session = await _sessionFactory.StartSessionAsync(specification, cancellationToken);
            _session = session;
            _standardInput = new StreamWriter(
                session.StandardInput,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                bufferSize: 4096,
                leaveOpen: true)
            {
                AutoFlush = false,
                NewLine = "\n",
            };
            _standardOutputTask = ReadStandardOutputAsync(session);
            _standardErrorTask = ReadStandardErrorAsync(session);

            var response = await SendCommandCoreAsync(
                GdbMiCommand.TargetSelectRemote(Host, Port),
                cancellationToken);
            if (!response.IsSuccess)
            {
                RecordCleanupDiagnostic(FormatCommandFailure("-target-select", response));
                throw new GdbMiAdapterException(
                    GdbMiAdapterFailureKind.ConnectionFailed,
                    response.Message ?? "The GDB target connection failed.",
                    "-target-select",
                    response);
            }

            TargetSelected = true;
        }
        finally
        {
            _connectionGate.Release();
        }
    }

    public async Task<GdbMiResponse> SendCommandAsync(
        GdbMiCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        var response = await SendCommandCoreAsync(command, cancellationToken);
        if (response.IsError)
        {
            throw new GdbMiAdapterException(
                GdbMiAdapterFailureKind.CommandFailed,
                response.Message ?? $"The GDB/MI command '{command.Operation}' failed.",
                command.Operation,
                response);
        }

        return response;
    }

    public Task<GdbMiResponse> ExecuteAsync(
        GdbMiCommand command,
        CancellationToken cancellationToken = default)
    {
        return SendCommandAsync(command, cancellationToken);
    }

    public async Task<GdbMiResponse> ReadEventAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfOutputLimitExceeded();
        var response = await _events.Reader.ReadAsync(cancellationToken);
        ReleaseBufferedEvent(response);
        ThrowIfOutputLimitExceeded();
        return response;
    }

    public Task CleanupAsync()
    {
        lock (_cleanupGate)
        {
            return _cleanupTask ??= CleanupCoreAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await CleanupAsync();
    }

    private async Task<GdbMiResponse> SendCommandCoreAsync(
        GdbMiCommand command,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_standardInput is null || _session is null)
        {
            throw new GdbMiAdapterException(
                GdbMiAdapterFailureKind.ProcessNotStarted,
                "The GDB/MI process has not been started.",
                command.Operation,
                response: null);
        }

        await _commandGate.WaitAsync(cancellationToken);
        var token = Interlocked.Increment(ref _nextToken);
        var completion = new TaskCompletionSource<GdbMiResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[token] = completion;
        try
        {
            var serializedCommand = command.Serialize(token);
            await _standardInput.WriteLineAsync(serializedCommand.AsMemory(), cancellationToken);
            await _standardInput.FlushAsync(cancellationToken);
            return await completion.Task.WaitAsync(cancellationToken);
        }
        finally
        {
            _pending.TryRemove(token, out _);
            _commandGate.Release();
        }
    }

    private async Task ReadStandardOutputAsync(IExternalProcessSession session)
    {
        var reader = new BoundedMiLineReader(
            session.StandardOutput,
            _maximumStandardOutputBytes,
            StandardOutputReadBufferSize);

        try
        {
            while (await reader.ReadLineAsync(CancellationToken.None) is { } line)
            {
                if (!GdbMiResponse.TryParse(line, out var response) || response is null)
                {
                    continue;
                }

                if (response.Token is { } token && response.IsCommandResult &&
                    _pending.TryRemove(token, out var completion))
                {
                    completion.TrySetResult(response);
                    continue;
                }

                if (response.Kind is GdbMiRecordKind.ExecutionAsync or
                    GdbMiRecordKind.StatusAsync or
                    GdbMiRecordKind.NotificationAsync)
                {
                    if (!TryBufferEvent(response))
                    {
                        return;
                    }
                }
            }
        }
        catch (GdbMiOutputBudgetException exception)
        {
            CompleteOutput(
                GdbMiAdapterFailureKind.OutputLimitExceeded,
                exception.Message,
                exception);
            return;
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            CompleteOutput(GdbMiAdapterFailureKind.ProcessExited, "The GDB/MI output stream closed unexpectedly.", exception);
            return;
        }

        CompleteOutput(
            GdbMiAdapterFailureKind.ProcessExited,
            "The GDB process ended before the MI session completed.",
            innerException: null);
    }

    private bool TryBufferEvent(GdbMiResponse response)
    {
        var byteCount = Encoding.UTF8.GetByteCount(response.RawText);
        if (Volatile.Read(ref _bufferedEventCount) >= _maximumBufferedEventCount)
        {
            FailEventBudget(
                $"The buffered GDB/MI async event count exceeded the limit of " +
                $"{_maximumBufferedEventCount} events.");
            return false;
        }

        var bufferedBytes = Interlocked.Add(ref _bufferedEventBytes, byteCount);
        if (bufferedBytes > _maximumBufferedEventBytes)
        {
            Interlocked.Add(ref _bufferedEventBytes, -byteCount);
            FailEventBudget(
                $"The buffered GDB/MI async event data exceeded the limit of " +
                $"{_maximumBufferedEventBytes} bytes.");
            return false;
        }

        Interlocked.Increment(ref _bufferedEventCount);
        if (!_events.Writer.TryWrite(response))
        {
            ReleaseBufferedEvent(response);
            FailEventBudget("The bounded GDB/MI async event buffer rejected a record.");
            return false;
        }

        return true;
    }

    private void ReleaseBufferedEvent(GdbMiResponse response)
    {
        Interlocked.Decrement(ref _bufferedEventCount);
        Interlocked.Add(
            ref _bufferedEventBytes,
            -Encoding.UTF8.GetByteCount(response.RawText));
    }

    private void FailEventBudget(string message)
    {
        CompleteOutput(
            GdbMiAdapterFailureKind.OutputLimitExceeded,
            message,
            innerException: null);
    }

    private void ThrowIfOutputLimitExceeded()
    {
        if (Volatile.Read(ref _outputLimitFailure) is { } failure)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    private async Task ReadStandardErrorAsync(IExternalProcessSession session)
    {
        using var reader = new StreamReader(
            session.StandardError,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            detectEncodingFromByteOrderMarks: false,
            bufferSize: 4096,
            leaveOpen: true);
        var buffer = new char[1024];
        try
        {
            while (true)
            {
                var count = await reader.ReadAsync(buffer.AsMemory(), CancellationToken.None);
                if (count == 0)
                {
                    break;
                }

                lock (_standardError)
                {
                    var remaining = MaximumStandardErrorCharacters - _standardError.Length;
                    if (remaining > 0)
                    {
                        _standardError.Append(buffer, 0, Math.Min(count, remaining));
                    }
                }
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
        }
    }

    private async Task CleanupCoreAsync()
    {
        await _connectionGate.WaitAsync();
        try
        {
            await CleanupSessionCoreAsync();
        }
        finally
        {
            _connectionGate.Release();
        }
    }

    private async Task CleanupSessionCoreAsync()
    {
        var session = _session;
        if (session is null)
        {
            CleanupCompleted = true;
            return;
        }

        CleanupAttempted = true;
        Exception? terminationFailure = null;
        var breakpointsDeletedCleanly = false;
        var detachAcknowledged = false;
        try
        {
            var breakDeleteResponse = await TryCleanupCommandAsync(GdbMiCommand.BreakDelete());
            breakpointsDeletedCleanly = IsSuccessfulCleanupCommand(breakDeleteResponse);
            var detachResponse = await TryCleanupCommandAsync(GdbMiCommand.TargetDetach());
            detachAcknowledged = IsSuccessfulCleanupCommand(detachResponse);
        }
        finally
        {
            try
            {
                await session.TerminateAsync();
            }
            catch (Exception exception)
            {
                TerminationFailure = exception;
                terminationFailure = exception;
                RecordCleanupDiagnostic(
                    $"Process termination failed: {exception.GetType().Name}: {exception.Message}");
            }
            finally
            {
                BreakpointsDeletedCleanly = breakpointsDeletedCleanly;
                DetachAcknowledged = detachAcknowledged;
                DetachedCleanly =
                    breakpointsDeletedCleanly &&
                    detachAcknowledged &&
                    terminationFailure is null;
                CleanupCompleted = true;
            }
        }

        if (terminationFailure is not null)
        {
            ExceptionDispatchInfo.Capture(terminationFailure).Throw();
        }
    }

    private async Task<GdbMiResponse?> TryCleanupCommandAsync(GdbMiCommand command)
    {
        using var timeoutSource = new CancellationTokenSource(_cleanupTimeout);
        try
        {
            var response = await SendCommandCoreAsync(command, timeoutSource.Token);
            if (!IsSuccessfulCleanupCommand(response))
            {
                RecordCleanupDiagnostic(FormatCommandFailure(command.Operation, response));
            }

            return response;
        }
        catch (Exception exception)
        {
            RecordCleanupDiagnostic(
                $"{command.Operation} failed during cleanup: {exception.GetType().Name}: {exception.Message}");
            return null;
        }
    }

    private static bool IsSuccessfulCleanupCommand(GdbMiResponse? response) =>
        response?.IsCommandResult == true &&
        response.RecordClass == "done";

    private void CompleteOutput(
        GdbMiAdapterFailureKind failureKind,
        string message,
        Exception? innerException)
    {
        var exception = new GdbMiAdapterException(
            failureKind,
            message,
            command: null,
            response: null,
            innerException);
        if (failureKind == GdbMiAdapterFailureKind.OutputLimitExceeded)
        {
            Interlocked.CompareExchange(ref _outputLimitFailure, exception, comparand: null);
        }

        foreach (var entry in _pending)
        {
            if (_pending.TryRemove(entry.Key, out var completion))
            {
                completion.TrySetException(exception);
            }
        }

        _events.Writer.TryComplete(exception);
    }

    private void RecordCleanupDiagnostic(string message)
    {
        lock (_diagnosticGate)
        {
            _cleanupDiagnostics.Add(message);
        }
    }

    private static string FormatCommandFailure(string operation, GdbMiResponse response)
    {
        return response.Message is null
            ? $"{operation} returned {response.RawText}"
            : $"{operation} failed: {response.Message}";
    }

    private static void ValidatePositiveLimit(int value, string parameterName)
    {
        if (value <= 0)
        {
            throw new ArgumentOutOfRangeException(
                parameterName,
                value,
                "The configured GDB/MI output limit must be positive.");
        }
    }

    private sealed class BoundedMiLineReader
    {
        private readonly Stream _stream;
        private readonly int _maximumBytes;
        private readonly byte[] _buffer;
        private readonly MemoryStream _line;
        private int _bufferOffset;
        private int _bufferCount;
        private long _totalBytes;

        public BoundedMiLineReader(Stream stream, int maximumBytes, int bufferSize)
        {
            _stream = stream;
            _maximumBytes = maximumBytes;
            _buffer = new byte[Math.Min(bufferSize, maximumBytes)];
            _line = new MemoryStream(Math.Min(bufferSize, maximumBytes));
        }

        public async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            while (true)
            {
                if (_bufferOffset == _bufferCount)
                {
                    _bufferCount = await _stream.ReadAsync(_buffer.AsMemory(), cancellationToken);
                    _bufferOffset = 0;
                    if (_bufferCount == 0)
                    {
                        return _line.Length == 0 ? null : DecodeLine();
                    }
                }

                var newlineIndex = Array.IndexOf(
                    _buffer,
                    (byte)'\n',
                    _bufferOffset,
                    _bufferCount - _bufferOffset);
                var segmentEnd = newlineIndex >= 0 ? newlineIndex : _bufferCount;
                AppendSegment(_buffer.AsSpan(_bufferOffset, segmentEnd - _bufferOffset));
                _bufferOffset = segmentEnd;
                if (newlineIndex < 0)
                {
                    continue;
                }

                AppendNewline();
                _bufferOffset++;
                return DecodeLine();
            }
        }

        private void AppendSegment(ReadOnlySpan<byte> segment)
        {
            if (_line.Length + segment.Length > _maximumBytes)
            {
                throw new GdbMiOutputBudgetException(
                    $"The raw stdout line exceeded the GDB/MI limit of {_maximumBytes} bytes.");
            }

            EnsureTotalBudget(segment.Length);
            _line.Write(segment);
            _totalBytes += segment.Length;
        }

        private void AppendNewline()
        {
            if (_line.Length + 1 > _maximumBytes)
            {
                throw new GdbMiOutputBudgetException(
                    $"The raw stdout line exceeded the GDB/MI limit of {_maximumBytes} bytes.");
            }

            EnsureTotalBudget(1);
            _totalBytes++;
        }

        private void EnsureTotalBudget(int byteCount)
        {
            if (_totalBytes + byteCount > _maximumBytes)
            {
                throw new GdbMiOutputBudgetException(
                    $"The raw stdout total exceeded the GDB/MI limit of {_maximumBytes} bytes.");
            }
        }

        private string DecodeLine()
        {
            if (!_line.TryGetBuffer(out var buffer))
            {
                buffer = new ArraySegment<byte>(_line.ToArray());
            }

            var line = buffer.AsSpan();
            if (!line.IsEmpty && line[^1] == (byte)'\r')
            {
                line = line[..^1];
            }

            var value = Encoding.UTF8.GetString(line);
            _line.SetLength(0);
            _line.Position = 0;
            return value;
        }
    }

    private sealed class GdbMiOutputBudgetException(string message) : Exception(message);
}

public enum GdbMiAdapterFailureKind
{
    ProcessNotStarted,
    ConnectionFailed,
    CommandFailed,
    ProtocolError,
    ProcessExited,
    OutputLimitExceeded,
}

public sealed class GdbMiAdapterException : Exception
{
    public GdbMiAdapterException(
        GdbMiAdapterFailureKind failureKind,
        string message,
        string? command,
        GdbMiResponse? response,
        Exception? innerException = null)
        : base(message, innerException)
    {
        FailureKind = failureKind;
        Command = command;
        Response = response;
    }

    public GdbMiAdapterFailureKind FailureKind { get; }

    public string? Command { get; }

    public GdbMiResponse? Response { get; }
}
