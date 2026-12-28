using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using ArcProbe.McpServer;
using ArcProbe.McpServer.Transport;

namespace ArcProbe.McpServer.Tests;

public sealed class SseTransportTests
{
    [Fact]
    public async Task SseSessionUsesTheSameFacadeResultAsJsonRpcContract()
    {
        var fixture = TransportFixture.Create();
        await using var application = await StartApplicationAsync(fixture.Host);
        using var client = application.GetTestClient();
        using var response = await client.GetAsync(
            SseTransport.EventsPath,
            HttpCompletionOption.ResponseHeadersRead);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        await using var stream = await response.Content.ReadAsStreamAsync();
        using var reader = new StreamReader(stream);
        var endpoint = await ReadEventAsync(reader);
        Assert.Equal("endpoint", endpoint.Event);
        Assert.StartsWith("/messages?sessionId=", endpoint.Data, StringComparison.Ordinal);
        var endpointUri = new Uri(endpoint.Data, UriKind.Relative);

        await PostAsync(client, endpointUri, """
            {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05","capabilities":{},"clientInfo":{"name":"test-client","version":"1.0"}}}
            """);
        var initialize = await ReadEventAsync(reader);
        Assert.Equal("message", initialize.Event);
        Assert.Equal(1, JsonDocument.Parse(initialize.Data).RootElement.GetProperty("id").GetInt32());

        await PostAsync(
            client,
            endpointUri,
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        await PostAsync(
            client,
            endpointUri,
            """{"jsonrpc":"2.0","method":"tools/list","params":true}""");
        await PostAsync(
            client,
            endpointUri,
            """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
        var list = await ReadEventAsync(reader);
        Assert.Equal(2, JsonDocument.Parse(list.Data).RootElement.GetProperty("id").GetInt32());

        await PostAsync(client, endpointUri, """
            {"jsonrpc":"2.0","id":"same-call","method":"tools/call","params":{"name":"arcprobe_xref_query","arguments":{"queryId":"42","domain":"battle_command"}}}
            """);
        var call = await ReadEventAsync(reader);
        using var callDocument = JsonDocument.Parse(call.Data);
        Assert.Equal("same-call", callDocument.RootElement.GetProperty("id").GetString());
        Assert.False(callDocument.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.Equal(
            "synthetic-sha256",
            callDocument.RootElement
                .GetProperty("result")
                .GetProperty("result")
                .GetProperty("inputSha256")
                .GetProperty("profile")
                .GetString());

        var stdioCall = await RunStdioToolCallAsync(fixture.Host);
        Assert.Equal(
            stdioCall.GetProperty("result").GetRawText(),
            callDocument.RootElement.GetProperty("result").GetRawText());
        Assert.Equal(2, fixture.XrefQuery.CallCount);
    }

    [Fact]
    public async Task CancelledSseConnectionRemovesItsPostEndpoint()
    {
        var fixture = TransportFixture.Create();
        await using var application = await StartApplicationAsync(fixture.Host);
        using var client = application.GetTestClient();
        using var cancellation = new CancellationTokenSource();
        using var response = await client.GetAsync(
            SseTransport.EventsPath,
            HttpCompletionOption.ResponseHeadersRead,
            cancellation.Token);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellation.Token);
        using var reader = new StreamReader(stream);
        var endpoint = await ReadEventAsync(reader, cancellation.Token);
        var endpointUri = new Uri(endpoint.Data, UriKind.Relative);

        client.CancelPendingRequests();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            _ = await reader.ReadLineAsync(cancellation.Token);
        });
        await stream.DisposeAsync();
        response.Dispose();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        HttpStatusCode status;
        do
        {
            using var post = await client.PostAsync(
                endpointUri,
                new StringContent("not-json", Encoding.UTF8, "application/json"),
                timeout.Token);
            status = post.StatusCode;
            if (status == HttpStatusCode.NotFound)
            {
                break;
            }

            await Task.Delay(25, timeout.Token);
        }
        while (status != HttpStatusCode.NotFound);

        Assert.Equal(HttpStatusCode.NotFound, status);
    }

    [Fact]
    public void SseOptionsRequireAnExplicitListenAddress()
    {
        var options = McpServerOptions.Parse(
        [
            "--transport",
            "sse",
            "--profile",
            "workspace.profile.json",
            "--url",
            "http://127.0.0.1:43123",
        ]);

        Assert.Equal(McpTransportKind.Sse, options.Transport);
        Assert.Equal(new Uri("http://127.0.0.1:43123/"), Assert.Single(options.ListenAddresses));
        Assert.Throws<ArgumentException>(() => McpServerOptions.Parse(
        [
            "--transport",
            "sse",
            "--profile",
            "workspace.profile.json",
        ]));
        Assert.Throws<ArgumentException>(() => new SseTransport(FixtureHost()).BuildApplication([]));
    }

    private static async Task<WebApplication> StartApplicationAsync(McpServerHost host)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var application = builder.Build();
        new SseTransport(host).Map(application);
        await application.StartAsync();
        return application;
    }

    private static async Task<JsonElement> RunStdioToolCallAsync(McpServerHost host)
    {
        var inputText = string.Join('\n',
        [
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05","capabilities":{},"clientInfo":{"name":"test-client","version":"1.0"}}}""",
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
            """{"jsonrpc":"2.0","id":"same-call","method":"tools/call","params":{"name":"arcprobe_xref_query","arguments":{"queryId":"42","domain":"battle_command"}}}""",
        ]) + "\n";
        await using var input = new MemoryStream(Encoding.UTF8.GetBytes(inputText));
        await using var output = new MemoryStream();
        await new StdioTransport(host, input, output, new StringWriter())
            .RunAsync(CancellationToken.None);
        var lines = Encoding.UTF8
            .GetString(output.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        using var document = JsonDocument.Parse(lines[^1]);
        return document.RootElement.Clone();
    }

    private static McpServerHost FixtureHost() => TransportFixture.Create().Host;

    private static async Task PostAsync(
        HttpClient client,
        Uri endpoint,
        string json)
    {
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await client.PostAsync(endpoint, content);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
    }

    private static async Task<SseEvent> ReadEventAsync(
        StreamReader reader,
        CancellationToken cancellationToken = default)
    {
        string? eventName = null;
        var data = new List<string>();
        while (true)
        {
            var line = await reader.ReadLineAsync(cancellationToken);
            Assert.NotNull(line);
            if (line.Length == 0)
            {
                return new SseEvent(eventName, string.Join('\n', data));
            }

            if (line.StartsWith("event:", StringComparison.Ordinal))
            {
                eventName = line[6..].TrimStart();
            }
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                data.Add(line[5..].TrimStart());
            }
        }
    }

    private sealed record SseEvent(string? Event, string Data);
}
