using System.Text;

namespace ArcProbe.McpServer.Transport;

public sealed class StdioTransport
{
    private readonly McpServerHost _server;
    private readonly Stream _input;
    private readonly Stream _output;
    private readonly TextWriter _diagnostics;

    public StdioTransport(
        McpServerHost server,
        Stream input,
        Stream output,
        TextWriter? diagnostics = null)
    {
        _server = server ?? throw new ArgumentNullException(nameof(server));
        _input = input ?? throw new ArgumentNullException(nameof(input));
        _output = output ?? throw new ArgumentNullException(nameof(output));
        _diagnostics = diagnostics ?? Console.Error;
    }

    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        var session = _server.CreateSession();
        try
        {
            using var reader = new StreamReader(
                _input,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true),
                detectEncodingFromByteOrderMarks: true,
                bufferSize: 4096,
                leaveOpen: true);
            using var writer = new StreamWriter(
                _output,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                bufferSize: 4096,
                leaveOpen: true)
            {
                AutoFlush = false,
            };

            while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                var response = await _server.HandleAsync(
                    line,
                    session,
                    cancellationToken).ConfigureAwait(false);
                if (response is null)
                {
                    continue;
                }

                await writer.WriteLineAsync(
                    response.ToJson().AsMemory(),
                    cancellationToken).ConfigureAwait(false);
                await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _diagnostics.WriteLine(
                $"ArcProbe MCP stdio transport error at {DateTimeOffset.UtcNow:O}: {exception}");
            throw;
        }
    }
}
