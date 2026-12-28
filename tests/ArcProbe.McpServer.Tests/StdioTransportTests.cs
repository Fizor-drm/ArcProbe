using System.Text;
using System.Text.Json;
using ArcProbe.McpServer;
using ArcProbe.McpServer.Transport;

namespace ArcProbe.McpServer.Tests;

public sealed class StdioTransportTests
{
    [Fact]
    public async Task RunAsyncWritesOnlyJsonRpcResponsesAndUsesTheFacade()
    {
        var fixture = TransportFixture.Create();
        var inputText = string.Join('\n',
        [
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05","capabilities":{},"clientInfo":{"name":"test-client","version":"1.0"}}}""",
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
            """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""",
            """{"jsonrpc":"2.0","id":"call","method":"tools/call","params":{"name":"arcprobe_xref_query","arguments":{"queryId":"42","domain":"battle_command"}}}""",
            """{"jsonrpc":"2.0","method":"tools/list","params":true}""",
            "not-json",
        ]) + "\n";
        await using var input = new MemoryStream(Encoding.UTF8.GetBytes(inputText));
        await using var output = new MemoryStream();
        var diagnostics = new StringWriter();
        var transport = new StdioTransport(fixture.Host, input, output, diagnostics);

        await transport.RunAsync(CancellationToken.None);

        var lines = Encoding.UTF8
            .GetString(output.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.TrimEnd('\r'))
            .ToArray();
        Assert.Equal(4, lines.Length);
        Assert.All(lines, line =>
        {
            using var document = JsonDocument.Parse(line);
            Assert.Equal("2.0", document.RootElement.GetProperty("jsonrpc").GetString());
        });

        using var initialize = JsonDocument.Parse(lines[0]);
        using var list = JsonDocument.Parse(lines[1]);
        using var call = JsonDocument.Parse(lines[2]);
        using var parseError = JsonDocument.Parse(lines[3]);
        Assert.Equal(1, initialize.RootElement.GetProperty("id").GetInt32());
        Assert.Equal(2, list.RootElement.GetProperty("id").GetInt32());
        Assert.Equal("call", call.RootElement.GetProperty("id").GetString());
        Assert.Equal(6, list.RootElement.GetProperty("result").GetProperty("tools").GetArrayLength());
        Assert.False(call.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.Equal(
            "synthetic-sha256",
            call.RootElement.GetProperty("result").GetProperty("result").GetProperty("inputSha256").GetProperty("profile").GetString());
        Assert.Equal(-32700, parseError.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(JsonValueKind.Null, parseError.RootElement.GetProperty("id").ValueKind);
        Assert.Equal(string.Empty, diagnostics.ToString());
        Assert.Equal(1, fixture.XrefQuery.CallCount);
    }

    [Fact]
    public async Task RunAsyncStopsCleanlyAtEndOfInput()
    {
        var fixture = TransportFixture.Create();
        await using var input = new MemoryStream();
        await using var output = new MemoryStream();
        var transport = new StdioTransport(
            fixture.Host,
            input,
            output,
            new StringWriter());

        await transport.RunAsync(CancellationToken.None);

        Assert.Empty(output.ToArray());
    }
}
