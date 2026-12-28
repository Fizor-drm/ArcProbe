using System.Collections.Concurrent;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace ArcProbe.McpServer.Transport;

public sealed class SseTransport
{
    public const string EventsPath = "/sse";
    public const string MessagesPath = "/messages";

    private readonly McpServerHost _server;
    private readonly ConcurrentDictionary<string, SessionConnection> _connections =
        new(StringComparer.Ordinal);

    public SseTransport(McpServerHost server)
    {
        _server = server ?? throw new ArgumentNullException(nameof(server));
    }

    public void Map(IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        endpoints.MapGet(EventsPath, OpenEventStreamAsync);
        endpoints.MapPost(MessagesPath, (Delegate)PostMessageAsync);
    }

    public WebApplication BuildApplication(IEnumerable<Uri> listenAddresses)
    {
        ArgumentNullException.ThrowIfNull(listenAddresses);
        var addresses = listenAddresses
            .Select(address => ValidateListenAddress(address))
            .ToArray();
        if (addresses.Length == 0)
        {
            throw new ArgumentException(
                "At least one configured listen address is required.",
                nameof(listenAddresses));
        }

        var builder = WebApplication.CreateSlimBuilder(
            new WebApplicationOptions
            {
                Args = [],
            });
        builder.Logging.ClearProviders();
        builder.Logging.AddConsole(options =>
            options.LogToStandardErrorThreshold = LogLevel.Trace);
        builder.WebHost.UseUrls(addresses
            .Select(address => address.GetLeftPart(UriPartial.Authority))
            .ToArray());

        var application = builder.Build();
        Map(application);
        return application;
    }

    private async Task OpenEventStreamAsync(HttpContext context)
    {
        var cancellationToken = context.RequestAborted;
        var sessionId = Guid.NewGuid().ToString("N");
        var connection = new SessionConnection(_server.CreateSession());
        _connections[sessionId] = connection;

        try
        {
            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentType = "text/event-stream";
            context.Response.Headers.CacheControl = "no-cache";
            context.Response.Headers.Connection = "keep-alive";
            await context.Response.WriteAsync(
                $"event: endpoint\ndata: {MessagesPath}?sessionId={sessionId}\n\n",
                cancellationToken).ConfigureAwait(false);
            await context.Response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);

            await foreach (var message in connection.Responses
                               .ReadAllAsync(cancellationToken)
                               .ConfigureAwait(false))
            {
                await context.Response.WriteAsync(
                    $"event: message\ndata: {message}\n\n",
                    cancellationToken).ConfigureAwait(false);
                await context.Response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (IOException)
        {
        }
        finally
        {
            connection.Complete();
            if (_connections.TryGetValue(sessionId, out var current) &&
                ReferenceEquals(current, connection))
            {
                _connections.TryRemove(sessionId, out _);
            }
        }
    }

    private async Task<IResult> PostMessageAsync(HttpContext context)
    {
        var sessionValues = context.Request.Query["sessionId"];
        if (sessionValues.Count != 1 ||
            string.IsNullOrWhiteSpace(sessionValues[0]) ||
            !_connections.TryGetValue(sessionValues[0]!, out var connection))
        {
            return Results.NotFound();
        }

        string message;
        using (var reader = new StreamReader(
                   context.Request.Body,
                   Encoding.UTF8,
                   detectEncodingFromByteOrderMarks: true,
                   bufferSize: 4096,
                   leaveOpen: true))
        {
            message = await reader.ReadToEndAsync(context.RequestAborted).ConfigureAwait(false);
        }

        var response = await _server.HandleAsync(
            message,
            connection.Session,
            context.RequestAborted).ConfigureAwait(false);
        if (response is not null && !connection.TryEnqueue(response.ToJson()))
        {
            return Results.StatusCode(StatusCodes.Status410Gone);
        }

        return Results.Accepted();
    }

    private static Uri ValidateListenAddress(Uri address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (!address.IsAbsoluteUri ||
            address.Scheme is not ("http" or "https") ||
            string.IsNullOrWhiteSpace(address.Host) ||
            !string.IsNullOrEmpty(address.UserInfo) ||
            !string.IsNullOrEmpty(address.Query) ||
            !string.IsNullOrEmpty(address.Fragment) ||
            address.AbsolutePath != "/")
        {
            throw new ArgumentException(
                "Listen addresses must be absolute http or https origins without credentials, paths, queries, or fragments.",
                nameof(address));
        }

        return new Uri(address.GetLeftPart(UriPartial.Authority) + "/", UriKind.Absolute);
    }

    private sealed class SessionConnection(McpServerSession session)
    {
        private readonly Channel<string> _responses = Channel.CreateUnbounded<string>(
            new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false,
            });

        public McpServerSession Session { get; } = session;

        public ChannelReader<string> Responses => _responses.Reader;

        public bool TryEnqueue(string response) => _responses.Writer.TryWrite(response);

        public void Complete() => _responses.Writer.TryComplete();
    }
}
