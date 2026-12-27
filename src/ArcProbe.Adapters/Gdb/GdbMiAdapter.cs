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
    private readonly IExternalProcessSessionFactory _sessionFactory;
    private readonly TimeSpan _cleanupTimeout;
    private readonly SemaphoreSlim _connectionGate = new(1, 1);
    private readonly SemaphoreSlim _commandGate = new(1, 1);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<GdbMiResponse>> _pending = new();
    private readonly Channel<GdbMiResponse> _events = Channel.CreateUnbounded<GdbMiResponse>(
        new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = true,
            AllowSynchronousContinuations = false,
        });
    private readonly object _cleanupGate = new();
    private readonly object _diagnosticGate = new();
    private readonly List<string> _cleanupDiagnostics = [];
    private readonly StringBuilder _standardError = new();
    private IExternalProcessSession? _session;
    private StreamWriter? _standardInput;
    private Task? _standardOutputTask;
    private Task? _standardErrorTask;
    private Task? _cleanupTask;
    private int _nextToken;

    public GdbMiAdapter(
        string gdbExecutablePath,
        string host,
        int port,
        IExternalProcessSessionFactory sessionFactory,
        TimeSpan? cleanupTimeout = null)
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

        GdbExecutablePath = gdbExecutablePath;
        Host = host;
        Port = port;
        _sessionFactory = sessionFactory;
        _cleanupTimeout = cleanupTimeout ?? TimeSpan.FromSeconds(5);
    }

    public GdbMiAdapter(
        IExternalProcessSessionFactory sessionFactory,
        string host,
        int port,
        string gdbExecutablePath = "arm-none-eabi-gdb.exe",
        TimeSpan? cleanupTimeout = null)
        : this(gdbExecutablePath, host, port, sessionFactory, cleanupTimeout)
    {
    }

    public string GdbExecutablePath { get; }

    public string Host { get; }

    public int Port { get; }

    public bool TargetSelected { get; private set; }

    public bool CleanupCompleted { get; private set; }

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
                ["--interpreter=mi3", "-nx"]);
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
        return await _events.Reader.ReadAsync(cancellationToken);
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
        using var reader = new StreamReader(
            session.StandardOutput,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            detectEncodingFromByteOrderMarks: false,
            bufferSize: 4096,
            leaveOpen: true);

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
                    await _events.Writer.WriteAsync(response);
                }
            }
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

        Exception? terminationFailure = null;
        try
        {
            _ = await TryCleanupCommandAsync(GdbMiCommand.BreakDelete());
            var detachResponse = await TryCleanupCommandAsync(GdbMiCommand.TargetDetach());
            DetachedCleanly = detachResponse?.IsCommandResult == true &&
                              detachResponse.RecordClass == "done";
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
            if (!response.IsSuccess)
            {
                RecordCleanupDiagnostic(FormatCommandFailure(command.Operation, response));
                return response;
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
}

public enum GdbMiAdapterFailureKind
{
    ProcessNotStarted,
    ConnectionFailed,
    CommandFailed,
    ProtocolError,
    ProcessExited,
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
