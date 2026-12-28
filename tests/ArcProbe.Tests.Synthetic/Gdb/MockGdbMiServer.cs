using System.Globalization;
using System.Text;
using System.Threading.Channels;
using ArcProbe.Adapters.Processes;

namespace ArcProbe.Tests.Synthetic.Gdb;

public enum MockGdbMiScenario
{
    NormalHit,
    NormalReturnHit,
    Timeout,
    TargetTerminated,
    OversizedOutputLine,
    ExcessAsyncOutput,
}

public sealed record MockGdbMiServerOptions(
    MockGdbMiScenario Scenario,
    bool AcknowledgeDetach = true,
    bool FailTargetSelection = false,
    bool FailProcessTermination = false,
    bool FailBreakInsert = false,
    bool FailBreakDelete = false);

public sealed class MockGdbMiServer : IExternalProcessSessionFactory, IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly List<string> _commands = [];
    private readonly List<string> _lifecycle = [];
    private readonly MockGdbMiServerOptions _options;
    private readonly CancellationTokenSource _shutdownSource = new();
    private Task? _serverTask;
    private MockProcessSession? _session;
    private int _nextBreakpointNumber;
    private int _continueCount;

    public MockGdbMiServer(MockGdbMiServerOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    public ProcessSpec? ProcessSpecification { get; private set; }

    public bool ProcessTerminationRequested => _session?.TerminationRequested == true;

    public bool ProcessTerminationFailed => _session?.TerminationFailed == true;

    public bool DetachRequested { get; private set; }

    public bool DetachAcknowledged { get; private set; }

    public IReadOnlyList<string> Commands
    {
        get
        {
            lock (_gate)
            {
                return _commands.ToArray();
            }
        }
    }

    public IReadOnlyList<string> Lifecycle
    {
        get
        {
            lock (_gate)
            {
                return _lifecycle.ToArray();
            }
        }
    }

    public Task<IExternalProcessSession> StartSessionAsync(
        ProcessSpec specification,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(specification);
        cancellationToken.ThrowIfCancellationRequested();
        if (_session is not null)
        {
            throw new InvalidOperationException("The mock server accepts one process session.");
        }

        ProcessSpecification = specification;
        var session = new MockProcessSession(
            _options.FailProcessTermination,
            succeeded => RecordLifecycle(
                succeeded ? "process-terminated" : "process-termination-failed"));
        _session = session;
        _serverTask = RunAsync(session, _shutdownSource.Token);
        return Task.FromResult<IExternalProcessSession>(session);
    }

    public async Task WaitForServerAsync()
    {
        if (_serverTask is not null)
        {
            await _serverTask;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_session is not null)
        {
            await _session.TerminateAsync();
        }

        _shutdownSource.Cancel();
        if (_serverTask is not null)
        {
            try
            {
                await _serverTask;
            }
            catch (OperationCanceledException) when (_shutdownSource.IsCancellationRequested)
            {
            }
        }

        _shutdownSource.Dispose();
    }

    private async Task RunAsync(MockProcessSession session, CancellationToken cancellationToken)
    {
        using var input = new StreamReader(
            session.ServerInput,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            detectEncodingFromByteOrderMarks: false,
            bufferSize: 4096,
            leaveOpen: true);
        using var output = new StreamWriter(
            session.ServerOutput,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            bufferSize: 4096,
            leaveOpen: true)
        {
            AutoFlush = true,
            NewLine = "\n",
        };

        while (!cancellationToken.IsCancellationRequested)
        {
            string? line;
            try
            {
                line = await input.ReadLineAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            if (line is null)
            {
                break;
            }

            if (line.Length == 0)
            {
                continue;
            }

            lock (_gate)
            {
                _commands.Add(line);
                _lifecycle.Add($"command:{line}");
            }

            try
            {
                await HandleCommandAsync(line, output, cancellationToken);
            }
            catch (Exception exception) when (
                session.TerminationRequested &&
                exception is ChannelClosedException or IOException or ObjectDisposedException)
            {
                break;
            }
        }
    }

    private async Task HandleCommandAsync(
        string line,
        StreamWriter output,
        CancellationToken cancellationToken)
    {
        var (token, command) = SplitToken(line);
        var prefix = token is null ? string.Empty : token.Value.ToString(CultureInfo.InvariantCulture);

        if (command.StartsWith("-target-select remote ", StringComparison.Ordinal))
        {
            await EmitTargetSelectionNoiseAsync(output, cancellationToken);
            await WriteAsync(
                output,
                _options.FailTargetSelection
                    ? $"{prefix}^error,msg=\"synthetic connection refused\""
                    : $"{prefix}^connected",
                cancellationToken);
        }
        else if (command.StartsWith("-gdb-set ", StringComparison.Ordinal) ||
                 command.StartsWith("-break-condition ", StringComparison.Ordinal) ||
                 command.StartsWith("-data-evaluate-expression ", StringComparison.Ordinal))
        {
            await WriteAsync(output, $"{prefix}^done", cancellationToken);
        }
        else if (command.StartsWith("-break-insert ", StringComparison.Ordinal))
        {
            if (_options.FailBreakInsert)
            {
                await WriteAsync(
                    output,
                    $"{prefix}^error,msg=\"synthetic breakpoint insertion failure\"",
                    cancellationToken);
                return;
            }

            var breakpointNumber = Interlocked.Increment(ref _nextBreakpointNumber);
            await WriteAsync(
                output,
                $"{prefix}^done,bkpt={{number=\"{breakpointNumber}\",addr=\"0x004EBA0C\"}}",
                cancellationToken);
        }
        else if (command == "-exec-continue")
        {
            var continueNumber = Interlocked.Increment(ref _continueCount);
            await WriteAsync(output, $"{prefix}^running", cancellationToken);
            await EmitContinueEventAsync(continueNumber, output, cancellationToken);
        }
        else if (command.StartsWith("-data-list-register-values ", StringComparison.Ordinal))
        {
            await WriteRegisterValuesAsync(prefix, command, output, cancellationToken);
        }
        else if (command.StartsWith("-data-read-memory-bytes ", StringComparison.Ordinal))
        {
            var response =
                $"{prefix}^done,memory=[{{begin=\"0x20000100\",offset=\"0\"," +
                "contents=\"00112233445566778899aabbccddeeff\"}]";
            await WriteAsync(output, response, cancellationToken);
        }
        else if (command == "-break-delete")
        {
            await WriteAsync(
                output,
                _options.FailBreakDelete
                    ? $"{prefix}^error,msg=\"synthetic breakpoint deletion failure\""
                    : $"{prefix}^done",
                cancellationToken);
        }
        else if (command == "-target-detach")
        {
            DetachRequested = true;
            DetachAcknowledged = _options.AcknowledgeDetach;
            await WriteAsync(
                output,
                _options.AcknowledgeDetach
                    ? $"{prefix}^done"
                    : $"{prefix}^error,msg=\"detach was not acknowledged\"",
                cancellationToken);
        }
        else
        {
            await WriteAsync(
                output,
                $"{prefix}^error,msg=\"unsupported synthetic command: {command}\"",
                cancellationToken);
        }
    }

    private async Task EmitTargetSelectionNoiseAsync(
        StreamWriter output,
        CancellationToken cancellationToken)
    {
        if (_options.Scenario == MockGdbMiScenario.OversizedOutputLine)
        {
            await WriteAsync(output, "~" + new string('x', 256), cancellationToken);
        }
        else if (_options.Scenario == MockGdbMiScenario.ExcessAsyncOutput)
        {
            for (var index = 0; index < 8; index++)
            {
                await WriteAsync(
                    output,
                    $"=synthetic,index=\"{index}\",payload=\"{new string('x', 32)}\"",
                    cancellationToken);
            }
        }
    }

    private async Task EmitContinueEventAsync(
        int continueNumber,
        StreamWriter output,
        CancellationToken cancellationToken)
    {
        switch (_options.Scenario)
        {
            case MockGdbMiScenario.NormalHit:
                await WriteAsync(
                    output,
                    "*stopped,reason=\"breakpoint-hit\",bkptno=\"1\"," +
                    "frame={addr=\"0x004EBA0C\",func=\"synthetic_target\"}",
                    cancellationToken);
                break;
            case MockGdbMiScenario.NormalReturnHit:
                var breakpointNumber = continueNumber == 1 ? 1 : 2;
                await WriteAsync(
                    output,
                    $"*stopped,reason=\"breakpoint-hit\",bkptno=\"{breakpointNumber}\"," +
                    "frame={addr=\"0x004EBA0C\",func=\"synthetic_target\"}",
                    cancellationToken);
                break;
            case MockGdbMiScenario.TargetTerminated:
                await WriteAsync(
                    output,
                    "*stopped,reason=\"exited\",exit-code=\"01\"",
                    cancellationToken);
                break;
            case MockGdbMiScenario.Timeout:
            case MockGdbMiScenario.OversizedOutputLine:
            case MockGdbMiScenario.ExcessAsyncOutput:
                break;
            default:
                throw new InvalidOperationException("Unsupported mock GDB/MI scenario.");
        }
    }

    private static async Task WriteRegisterValuesAsync(
        string prefix,
        string command,
        StreamWriter output,
        CancellationToken cancellationToken)
    {
        var parts = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var values = new List<string>();
        foreach (var part in parts.Skip(2))
        {
            if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            {
                continue;
            }

            values.Add($"{{number=\"{number}\",value=\"{GetRegisterValue(number)}\"}}");
        }

        await WriteAsync(
            output,
            $"{prefix}^done,register-values=[{string.Join(',', values)}]",
            cancellationToken);
    }

    private static string GetRegisterValue(int number)
    {
        return number switch
        {
            0 => "0x20000100",
            1 => "0x00000001",
            2 => "0x00000002",
            3 => "0x00000003",
            4 => "0x00000004",
            5 => "0x00000005",
            6 => "0x00000006",
            7 => "0x00000007",
            8 => "0x00000008",
            9 => "0x00000009",
            10 => "0x0000000a",
            11 => "0x0000000b",
            12 => "0x0000000c",
            13 => "0x0ffff000",
            14 => "0x00401001",
            15 => "0x004eba0c",
            25 => "0x60000030",
            _ => "0x00000000",
        };
    }

    private static async Task WriteAsync(
        StreamWriter output,
        string value,
        CancellationToken cancellationToken)
    {
        await output.WriteLineAsync(value.AsMemory(), cancellationToken);
    }

    private static (int? Token, string Command) SplitToken(string line)
    {
        var index = 0;
        while (index < line.Length && char.IsAsciiDigit(line[index]))
        {
            index++;
        }

        return index == 0
            ? (null, line)
            : (int.Parse(line[..index], CultureInfo.InvariantCulture), line[index..]);
    }

    private void RecordLifecycle(string value)
    {
        lock (_gate)
        {
            _lifecycle.Add(value);
        }
    }

    private sealed class MockProcessSession : IExternalProcessSession
    {
        private readonly bool _failTermination;
        private readonly Action<bool> _onTermination;
        private readonly Channel<byte[]> _adapterToServer = Channel.CreateUnbounded<byte[]>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        private readonly Channel<byte[]> _serverToAdapter = Channel.CreateUnbounded<byte[]>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        private int _terminationRequested;
        private int _terminationFailed;

        public MockProcessSession(bool failTermination, Action<bool> onTermination)
        {
            _failTermination = failTermination;
            _onTermination = onTermination;
            StandardInput = new ChannelWriteStream(_adapterToServer.Writer);
            StandardOutput = new ChannelReadStream(_serverToAdapter.Reader);
            StandardError = Stream.Null;
            ServerInput = new ChannelReadStream(_adapterToServer.Reader);
            ServerOutput = new ChannelWriteStream(_serverToAdapter.Writer);
        }

        public Stream StandardInput { get; }

        public Stream StandardOutput { get; }

        public Stream StandardError { get; }

        public Stream ServerInput { get; }

        public Stream ServerOutput { get; }

        public bool TerminationRequested => Volatile.Read(ref _terminationRequested) != 0;

        public bool TerminationFailed => Volatile.Read(ref _terminationFailed) != 0;

        public Task TerminateAsync()
        {
            if (Interlocked.Exchange(ref _terminationRequested, 1) == 0)
            {
                if (_failTermination)
                {
                    Volatile.Write(ref _terminationFailed, 1);
                    _onTermination(false);
                    return Task.FromException(new IOException("synthetic process termination failure"));
                }

                _adapterToServer.Writer.TryComplete();
                _serverToAdapter.Writer.TryComplete();
                _onTermination(true);
            }

            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            return new ValueTask(TerminateAsync());
        }
    }

    private sealed class ChannelReadStream(ChannelReader<byte[]> reader) : Stream
    {
        private byte[]? _current;
        private int _offset;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            return ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (_current is not null && _offset < _current.Length)
            {
                return CopyCurrent(buffer.Span);
            }

            if (!await reader.WaitToReadAsync(cancellationToken))
            {
                return 0;
            }

            if (!reader.TryRead(out _current))
            {
                return 0;
            }

            _offset = 0;
            return CopyCurrent(buffer.Span);
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            throw new NotSupportedException();
        }

        public override void SetLength(long value)
        {
            throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            throw new NotSupportedException();
        }

        private int CopyCurrent(Span<byte> destination)
        {
            var count = Math.Min(destination.Length, _current!.Length - _offset);
            _current.AsSpan(_offset, count).CopyTo(destination);
            _offset += count;
            return count;
        }
    }

    private sealed class ChannelWriteStream(ChannelWriter<byte[]> writer) : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            throw new NotSupportedException();
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            throw new NotSupportedException();
        }

        public override void SetLength(long value)
        {
            throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        }

        public override ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (buffer.IsEmpty)
            {
                return ValueTask.CompletedTask;
            }

            var copy = buffer.ToArray();
            return writer.WriteAsync(copy, cancellationToken);
        }
    }
}
