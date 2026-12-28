using System.Text.Json;
using ArcProbe.Application.Composition;
using ArcProbe.Application.Mcp;
using ArcProbe.Domain.Contracts;
using ArcProbe.Domain.Workspace;
using ArcProbe.McpServer;
using ArcProbe.McpServer.Protocol;
using ArcProbe.Xref.Queries;

namespace ArcProbe.McpServer.Tests;

public sealed class McpProtocolContractTests
{
    [Fact]
    public async Task InitializeThenInitializedEnablesToolListAndCall()
    {
        var fixture = TransportFixture.Create();
        var session = fixture.Host.CreateSession();

        var initialize = await SendAsync(fixture.Host, session, """
            {"jsonrpc":"2.0","id":"init-1","method":"initialize","params":{"protocolVersion":"2024-11-05","capabilities":{},"clientInfo":{"name":"test-client","version":"1.0"}}}
            """);

        Assert.Equal("init-1", initialize.GetProperty("id").GetString());
        var initializeResult = initialize.GetProperty("result");
        Assert.Equal(
            McpServerHost.SupportedProtocolVersion,
            initializeResult.GetProperty("protocolVersion").GetString());
        var capabilities = initializeResult.GetProperty("capabilities");
        Assert.Equal(JsonValueKind.Object, capabilities.ValueKind);
        Assert.Equal(JsonValueKind.Object, capabilities.GetProperty("tools").ValueKind);
        Assert.Equal(
            McpServerHost.ServerName,
            initializeResult.GetProperty("serverInfo").GetProperty("name").GetString());
        Assert.Equal(
            McpServerHost.ServerVersion,
            initializeResult.GetProperty("serverInfo").GetProperty("version").GetString());

        var initialized = await fixture.Host.HandleAsync(
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
            session,
            CancellationToken.None);
        Assert.Null(initialized);

        var list = await SendAsync(fixture.Host, session, """
            {"jsonrpc":"2.0","id":2,"method":"tools/list"}
            """);
        var tools = list.GetProperty("result").GetProperty("tools");
        Assert.Equal(6, tools.GetArrayLength());
        Assert.Equal(
            fixture.Facade.Tools.Select(tool => tool.Name),
            tools.EnumerateArray().Select(tool => tool.GetProperty("name").GetString()));
        Assert.All(
            tools.EnumerateArray(),
            tool => Assert.True(tool.GetProperty("readOnly").GetBoolean()));

        const string callId = "call-3";
        var call = await SendAsync(fixture.Host, session, """
            {"jsonrpc":"2.0","id":"call-3","method":"tools/call","params":{"name":"arcprobe_xref_query","arguments":{"queryId":"42","domain":"battle_command"}}}
            """);
        Assert.Equal(callId, call.GetProperty("id").GetString());
        var callResult = call.GetProperty("result");
        Assert.False(callResult.GetProperty("isError").GetBoolean());
        Assert.Equal(
            "synthetic-sha256",
            callResult.GetProperty("result").GetProperty("inputSha256").GetProperty("profile").GetString());
        Assert.Equal(1, fixture.XrefQuery.CallCount);
    }

    [Fact]
    public async Task ToolRequestsAreRejectedUntilTheInitializedNotification()
    {
        var fixture = TransportFixture.Create();
        var session = fixture.Host.CreateSession();

        var beforeInitialize = await SendAsync(
            fixture.Host,
            session,
            """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
        AssertError(beforeInitialize, 1, JsonRpcErrorCodes.ServerNotInitialized);

        var strayNotification = await fixture.Host.HandleAsync(
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
            session,
            CancellationToken.None);
        Assert.Null(strayNotification);

        var initialize = await SendAsync(fixture.Host, session, """
            {"jsonrpc":"2.0","id":2,"method":"initialize","params":{"protocolVersion":"2024-11-05","capabilities":{},"clientInfo":{"name":"test-client","version":"1.0"}}}
            """);
        Assert.True(initialize.TryGetProperty("result", out _));

        var beforeNotification = await SendAsync(
            fixture.Host,
            session,
            """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"arcprobe_xref_query","arguments":{"queryId":"42","domain":"battle_command"}}}""");
        AssertError(beforeNotification, 3, JsonRpcErrorCodes.ServerNotInitialized);
        Assert.Equal(0, fixture.XrefQuery.CallCount);
    }

    [Theory]
    [InlineData("{", -32700)]
    [InlineData("[]", -32600)]
    [InlineData("{\"jsonrpc\":\"1.0\",\"id\":7,\"method\":\"tools/list\"}", -32600)]
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":8,\"method\":7}", -32600)]
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":9,\"method\":\"tools/list\",\"params\":true}", -32600)]
    public async Task InvalidJsonAndInvalidRequestsReturnStableErrors(string message, int expectedCode)
    {
        var fixture = TransportFixture.Create();

        var response = await SendAsync(
            fixture.Host,
            fixture.Host.CreateSession(),
            message);

        Assert.Equal(expectedCode, response.GetProperty("error").GetProperty("code").GetInt32());
        if (expectedCode == JsonRpcErrorCodes.ParseError)
        {
            Assert.Equal(JsonValueKind.Null, response.GetProperty("id").ValueKind);
        }
    }

    [Theory]
    [InlineData("{\"jsonrpc\":\"2.0\",\"method\":\"tools/list\",\"params\":true}")]
    [InlineData("{\"jsonrpc\":\"2.0\",\"method\":\"tools/list\",\"method\":\"tools/call\"}")]
    [InlineData("{\"jsonrpc\":\"2.0\",\"method\":7,\"params\":[]}")]
    public async Task InvalidNotificationsProduceNoResponse(string message)
    {
        var fixture = TransportFixture.Create();

        var response = await fixture.Host.HandleAsync(
            message,
            fixture.Host.CreateSession(),
            CancellationToken.None);

        Assert.Null(response);
    }

    [Fact]
    public async Task InvalidRequestWithAnIdStillProducesAJsonRpcError()
    {
        var fixture = TransportFixture.Create();

        var response = await SendAsync(
            fixture.Host,
            fixture.Host.CreateSession(),
            "{\"jsonrpc\":\"2.0\",\"id\":21,\"method\":\"tools/list\",\"params\":true}");

        AssertError(response, 21, JsonRpcErrorCodes.InvalidRequest);
    }

    [Fact]
    public async Task MethodNotFoundAndInvalidParamsUseDistinctJsonRpcErrors()
    {
        var fixture = TransportFixture.Create();
        var session = await fixture.Host.InitializeAsync();

        var unknownMethod = await SendAsync(
            fixture.Host,
            session,
            """{"jsonrpc":"2.0","id":"unknown","method":"tools/unknown"}""");
        AssertError(unknownMethod, "unknown", JsonRpcErrorCodes.MethodNotFound);

        var invalidParams = await SendAsync(
            fixture.Host,
            session,
            """{"jsonrpc":"2.0","id":11,"method":"tools/call","params":{"arguments":{}}}""");
        AssertError(invalidParams, 11, JsonRpcErrorCodes.InvalidParams);

        var invalidInitialize = await SendAsync(
            fixture.Host,
            fixture.Host.CreateSession(),
            """{"jsonrpc":"2.0","id":12,"method":"initialize","params":{}}""");
        AssertError(invalidInitialize, 12, JsonRpcErrorCodes.InvalidParams);
    }

    [Fact]
    public async Task UnknownToolRemainsAStructuredFacadeResult()
    {
        var fixture = TransportFixture.Create();
        var session = await fixture.Host.InitializeAsync();

        var response = await SendAsync(fixture.Host, session, """
            {"jsonrpc":"2.0","id":13,"method":"tools/call","params":{"name":"arcprobe_missing","arguments":{}}}
            """);

        var result = response.GetProperty("result");
        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Equal(
            ArcProbeToolFacade.MethodNotFoundErrorCode,
            result.GetProperty("error").GetProperty("code").GetString());
        Assert.False(response.TryGetProperty("error", out _));
    }

    [Fact]
    public async Task NullRequestIdIsEchoedAsJsonNull()
    {
        var fixture = TransportFixture.Create();
        var response = await SendAsync(
            fixture.Host,
            fixture.Host.CreateSession(),
            """{"jsonrpc":"2.0","id":null,"method":"tools/list"}""");

        Assert.Equal(JsonValueKind.Null, response.GetProperty("id").ValueKind);
        AssertError(response, JsonValueKind.Null, JsonRpcErrorCodes.ServerNotInitialized);
    }

    internal static async Task<JsonElement> SendAsync(
        McpServerHost host,
        McpServerSession session,
        string message)
    {
        var response = await host.HandleAsync(message, session, CancellationToken.None);
        Assert.NotNull(response);
        using var document = JsonDocument.Parse(response.ToJson());
        return document.RootElement.Clone();
    }

    private static void AssertError(JsonElement response, int expectedId, int expectedCode)
    {
        Assert.Equal(expectedId, response.GetProperty("id").GetInt32());
        Assert.Equal(expectedCode, response.GetProperty("error").GetProperty("code").GetInt32());
        Assert.False(response.TryGetProperty("result", out _));
    }

    private static void AssertError(JsonElement response, string expectedId, int expectedCode)
    {
        Assert.Equal(expectedId, response.GetProperty("id").GetString());
        Assert.Equal(expectedCode, response.GetProperty("error").GetProperty("code").GetInt32());
        Assert.False(response.TryGetProperty("result", out _));
    }

    private static void AssertError(JsonElement response, JsonValueKind expectedIdKind, int expectedCode)
    {
        Assert.Equal(expectedIdKind, response.GetProperty("id").ValueKind);
        Assert.Equal(expectedCode, response.GetProperty("error").GetProperty("code").GetInt32());
    }
}

internal sealed class TransportFixture
{
    private TransportFixture(
        ArcProbeToolFacade facade,
        McpServerHost host,
        RecordingXrefQuery xrefQuery)
    {
        Facade = facade;
        Host = host;
        XrefQuery = xrefQuery;
    }

    public ArcProbeToolFacade Facade { get; }

    public McpServerHost Host { get; }

    public RecordingXrefQuery XrefQuery { get; }

    public static TransportFixture Create()
    {
        var workspace = CreateWorkspace();
        var loader = new StubWorkspaceLoader(workspace);
        var inspector = new StubInspector();
        var xrefQuery = new RecordingXrefQuery();
        var xrefDiffQuery = new StubXrefDiffQuery();
        var staticAnalyzer = new StubStaticAnalyzer();
        var dynamicProbe = new StubDynamicProbe();
        var services = new ApplicationServices(
            loader,
            new StubVfs(),
            [inspector],
            xrefQuery,
            _ => staticAnalyzer,
            _ => dynamicProbe,
            xrefDiffQuery: xrefDiffQuery);
        var facade = new ArcProbeToolFacade(services, "synthetic.profile.json");
        var diagnostics = new StringWriter();
        return new TransportFixture(
            facade,
            new McpServerHost(facade, diagnostics),
            xrefQuery);
    }

    private static WorkspaceContext CreateWorkspace()
    {
        var profile = new WorkspaceProfile(
            "synthetic",
            ["0004000000000000"],
            new WorkspacePaths(
                "synthetic/vanilla.fa",
                "synthetic/code.bin",
                "synthetic/code.exheader",
                null,
                null,
                "synthetic/cache",
                "synthetic/schema"),
            new ExternalToolPaths(
                "synthetic-rizin.exe",
                null,
                "synthetic-gdb.exe",
                null),
            new GdbStubSettings("127.0.0.1", 2345, 30));

        return new WorkspaceContext(
            profile,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["profile"] = "synthetic-sha256",
            });
    }

    private sealed class StubWorkspaceLoader(WorkspaceContext workspace) : IWorkspaceLoader
    {
        public Task<WorkspaceContext> LoadAsync(
            string profilePath,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(workspace);
        }
    }

    private sealed class StubInspector : IInspector
    {
        public Task<IReadOnlyList<ArcProbe.Domain.Diagnostics.Diagnostic>> InspectAsync(
            InspectionContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlyList<ArcProbe.Domain.Diagnostics.Diagnostic>>([]);
        }
    }

    internal sealed class RecordingXrefQuery : IXrefQuery
    {
        public int CallCount { get; private set; }

        public Task<XrefQueryResult> QueryAsync(
            XrefQuery query,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CallCount++;
            return Task.FromResult(new XrefQueryResult(
                [],
                [],
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["profile"] = "synthetic-sha256",
                }));
        }
    }

    private sealed class StubXrefDiffQuery : IXrefDiffQuery
    {
        public Task<XrefDiffResult> CompareAsync(
            XrefQuery baseQuery,
            XrefQuery targetQuery,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new XrefDiffResult([], new Dictionary<string, string>()));
        }
    }

    private sealed class StubStaticAnalyzer : IStaticAnalyzer
    {
        public Task<StaticAnalysisResult> AnalyzeAsync(
            StaticFunctionRequest request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new StaticAnalysisResult(
                "nop",
                new XrefQueryResult([], [], new Dictionary<string, string>()),
                [],
                null));
        }
    }

    private sealed class StubDynamicProbe : IDynamicProbe
    {
        public Task<ProbeCaptureResult> CaptureAsync(
            ProbeSpec spec,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new ProbeCaptureResult(
                spec.TargetAddress,
                symbolName: null,
                detachedCleanly: true,
                [],
                []));
        }
    }

    private sealed class StubVfs : IReadOnlyVfs
    {
        public Task<Stream> OpenReadAsync(
            string virtualPath,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Stream stream = new MemoryStream([0x00, 0x08, 0x70, 0x47], writable: false);
            return Task.FromResult(stream);
        }
    }
}

internal static class McpServerHostTestExtensions
{
    public static async Task<McpServerSession> InitializeAsync(this McpServerHost host)
    {
        var session = host.CreateSession();
        var initialize = await McpProtocolContractTests.SendAsync(host, session, """
            {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05","capabilities":{},"clientInfo":{"name":"test-client","version":"1.0"}}}
            """);
        Assert.True(initialize.TryGetProperty("result", out _));

        var notification = await host.HandleAsync(
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
            session,
            CancellationToken.None);
        Assert.Null(notification);
        return session;
    }
}
