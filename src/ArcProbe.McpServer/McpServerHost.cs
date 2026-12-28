using System.Text.Json;
using ArcProbe.Application.Mcp;
using ArcProbe.McpServer.Protocol;

namespace ArcProbe.McpServer;

public enum McpTransportKind
{
    Stdio,
    Sse,
}

public sealed record McpServerOptions
{
    private McpServerOptions(
        McpTransportKind transport,
        string profilePath,
        IReadOnlyList<Uri> listenAddresses)
    {
        Transport = transport;
        ProfilePath = profilePath;
        ListenAddresses = Array.AsReadOnly(listenAddresses.ToArray());
    }

    public McpTransportKind Transport { get; }

    public string ProfilePath { get; }

    public IReadOnlyList<Uri> ListenAddresses { get; }

    public static McpServerOptions Parse(IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        string? transportValue = null;
        string? profilePath = null;
        var listenAddresses = new List<Uri>();
        for (var index = 0; index < arguments.Count; index++)
        {
            var argument = arguments[index];
            switch (argument)
            {
                case "--transport":
                    transportValue = SetOnce(
                        transportValue,
                        RequireValue(arguments, ref index, argument),
                        argument);
                    break;
                case "--profile":
                    profilePath = SetOnce(
                        profilePath,
                        RequireValue(arguments, ref index, argument),
                        argument);
                    break;
                case "--url":
                    listenAddresses.Add(ParseListenAddress(
                        RequireValue(arguments, ref index, argument)));
                    break;
                default:
                    throw new ArgumentException(
                        $"Unknown argument '{argument}'. Use --help for usage.",
                        nameof(arguments));
            }
        }

        var transport = ParseTransport(transportValue);
        if (string.IsNullOrWhiteSpace(profilePath))
        {
            throw new ArgumentException("The --profile option is required.", nameof(arguments));
        }

        if (transport == McpTransportKind.Sse && listenAddresses.Count == 0)
        {
            throw new ArgumentException(
                "The SSE transport requires at least one explicit --url option.",
                nameof(arguments));
        }

        if (transport == McpTransportKind.Stdio && listenAddresses.Count != 0)
        {
            throw new ArgumentException(
                "The --url option is valid only with the SSE transport.",
                nameof(arguments));
        }

        return new McpServerOptions(transport, profilePath, listenAddresses);
    }

    private static string RequireValue(
        IReadOnlyList<string> arguments,
        ref int index,
        string option)
    {
        if (index + 1 >= arguments.Count || string.IsNullOrWhiteSpace(arguments[index + 1]))
        {
            throw new ArgumentException($"The {option} option requires a value.", nameof(arguments));
        }

        index++;
        return arguments[index];
    }

    private static string SetOnce(string? current, string value, string option)
    {
        if (current is not null)
        {
            throw new ArgumentException($"The {option} option may be supplied only once.", "arguments");
        }

        return value;
    }

    private static McpTransportKind ParseTransport(string? value) =>
        value?.ToLowerInvariant() switch
        {
            "stdio" => McpTransportKind.Stdio,
            "sse" => McpTransportKind.Sse,
            null => throw new ArgumentException("The --transport option is required.", "arguments"),
            _ => throw new ArgumentException(
                "The --transport option must be either 'stdio' or 'sse'.",
                "arguments"),
        };

    private static Uri ParseListenAddress(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var address) ||
            address.Scheme is not ("http" or "https") ||
            string.IsNullOrWhiteSpace(address.Host) ||
            !string.IsNullOrEmpty(address.UserInfo) ||
            !string.IsNullOrEmpty(address.Query) ||
            !string.IsNullOrEmpty(address.Fragment) ||
            address.AbsolutePath != "/")
        {
            throw new ArgumentException(
                "Each --url value must be an absolute http or https origin without credentials, a path, a query, or a fragment.",
                "arguments");
        }

        return new Uri(address.GetLeftPart(UriPartial.Authority) + "/", UriKind.Absolute);
    }
}

public sealed class McpServerSession
{
    private readonly object _gate = new();
    private SessionState _state;

    internal bool TryBeginInitialize()
    {
        lock (_gate)
        {
            if (_state != SessionState.Uninitialized)
            {
                return false;
            }

            _state = SessionState.Initializing;
            return true;
        }
    }

    internal void MarkInitialized()
    {
        lock (_gate)
        {
            if (_state == SessionState.Initializing)
            {
                _state = SessionState.Ready;
            }
        }
    }

    internal bool IsInitialized
    {
        get
        {
            lock (_gate)
            {
                return _state == SessionState.Ready;
            }
        }
    }

    private enum SessionState
    {
        Uninitialized,
        Initializing,
        Ready,
    }
}

public sealed class McpServerHost
{
    public const string SupportedProtocolVersion = "2024-11-05";
    public const string ServerName = "ArcProbe";
    public const string ServerVersion = "0.1.0";

    private readonly ArcProbeToolFacade _facade;
    private readonly TextWriter _diagnostics;

    public McpServerHost(ArcProbeToolFacade facade, TextWriter? diagnostics = null)
    {
        _facade = facade ?? throw new ArgumentNullException(nameof(facade));
        _diagnostics = diagnostics ?? Console.Error;
    }

    public McpServerSession CreateSession() => new();

    public async Task<JsonRpcResponse?> HandleAsync(
        string message,
        McpServerSession session,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(session);

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(
                message,
                new JsonDocumentOptions
                {
                    AllowTrailingCommas = false,
                    CommentHandling = JsonCommentHandling.Disallow,
                    MaxDepth = 64,
                });
        }
        catch (JsonException)
        {
            return JsonRpcResponse.Failure(
                id: null,
                JsonRpcErrorCodes.ParseError,
                "Invalid JSON.");
        }

        using (document)
        {
            if (!TryReadRequest(
                    document.RootElement,
                    out var request,
                    out var invalidRequest,
                    out var shouldRespondToInvalidRequest))
            {
                return shouldRespondToInvalidRequest ? invalidRequest : null;
            }

            try
            {
                var response = await DispatchAsync(
                    request!,
                    session,
                    cancellationToken).ConfigureAwait(false);
                return request!.HasId ? response : null;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                WriteDiagnostic(exception);
                return request!.HasId
                    ? JsonRpcResponse.Failure(
                        request.Id,
                        JsonRpcErrorCodes.InternalError,
                        "Internal JSON-RPC server error.")
                    : null;
            }
        }
    }

    private static bool TryReadRequest(
        JsonElement root,
        out JsonRpcRequest? request,
        out JsonRpcResponse invalidRequest,
        out bool shouldRespondToInvalidRequest)
    {
        request = null;
        invalidRequest = null!;
        shouldRespondToInvalidRequest = false;
        if (root.ValueKind != JsonValueKind.Object)
        {
            shouldRespondToInvalidRequest = true;
            invalidRequest = InvalidRequest(id: null, "A JSON-RPC request must be an object.");
            return false;
        }

        var hasId = root.TryGetProperty("id", out var rawId);
        shouldRespondToInvalidRequest = hasId;

        var propertyNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in root.EnumerateObject())
        {
            if (!propertyNames.Add(property.Name))
            {
                invalidRequest = InvalidRequest(id: null, "A JSON-RPC request cannot repeat a property.");
                return false;
            }
        }

        JsonElement? responseId = null;
        if (hasId && IsValidId(rawId.ValueKind))
        {
            responseId = rawId;
        }

        if (!root.TryGetProperty("jsonrpc", out var jsonRpc) ||
            jsonRpc.ValueKind != JsonValueKind.String ||
            !string.Equals(jsonRpc.GetString(), "2.0", StringComparison.Ordinal))
        {
            invalidRequest = InvalidRequest(responseId, "The jsonrpc field must be exactly '2.0'.");
            return false;
        }

        if (!root.TryGetProperty("method", out var methodValue) ||
            methodValue.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(methodValue.GetString()))
        {
            invalidRequest = InvalidRequest(responseId, "The method field must be a non-empty string.");
            return false;
        }

        if (hasId && !IsValidId(rawId.ValueKind))
        {
            invalidRequest = InvalidRequest(
                id: null,
                "The id field must be a string, number, or null when present.");
            return false;
        }

        var parameters = default(JsonElement);
        if (root.TryGetProperty("params", out var parametersValue))
        {
            if (parametersValue.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
            {
                invalidRequest = InvalidRequest(
                    responseId,
                    "The params field must be an object or array when present.");
                return false;
            }

            parameters = parametersValue;
        }

        request = new JsonRpcRequest(
            methodValue.GetString()!,
            rawId,
            hasId,
            parameters);
        return true;
    }

    private async Task<JsonRpcResponse?> DispatchAsync(
        JsonRpcRequest request,
        McpServerSession session,
        CancellationToken cancellationToken)
    {
        return request.Method switch
        {
            "initialize" => HandleInitialize(request, session),
            "notifications/initialized" => HandleInitialized(request, session),
            "tools/list" => HandleToolsList(request, session),
            "tools/call" => await HandleToolsCallAsync(
                request,
                session,
                cancellationToken).ConfigureAwait(false),
            _ => JsonRpcResponse.Failure(
                request.Id,
                JsonRpcErrorCodes.MethodNotFound,
                $"Method '{request.Method}' was not found."),
        };
    }

    private static JsonRpcResponse HandleInitialize(
        JsonRpcRequest request,
        McpServerSession session)
    {
        if (!request.HasId)
        {
            return InvalidRequest(id: null, "The initialize method requires a request id.");
        }

        if (!TryGetObjectParameters(request, allowMissing: false, out var parameters, out var error) ||
            !TryRequireNonEmptyString(parameters, "protocolVersion", out _, out error) ||
            !TryRequireObject(parameters, "capabilities", out _, out error) ||
            !TryRequireObject(parameters, "clientInfo", out var clientInfo, out error) ||
            !TryRequireNonEmptyString(clientInfo, "name", out _, out error) ||
            !TryRequireNonEmptyString(clientInfo, "version", out _, out error))
        {
            return InvalidParams(request.Id, error!);
        }

        if (!session.TryBeginInitialize())
        {
            return InvalidRequest(
                request.Id,
                "The initialize method may be called only once per session.");
        }

        var result = JsonRpcJson.SerializeToElement(new
        {
            protocolVersion = SupportedProtocolVersion,
            capabilities = new
            {
                tools = new
                {
                    listChanged = false,
                },
            },
            serverInfo = new
            {
                name = ServerName,
                version = ServerVersion,
            },
        });
        return JsonRpcResponse.Success(request.Id, result);
    }

    private static JsonRpcResponse? HandleInitialized(
        JsonRpcRequest request,
        McpServerSession session)
    {
        if (request.HasId)
        {
            return InvalidRequest(
                request.Id,
                "notifications/initialized must be sent as a notification.");
        }

        if (request.Parameters.ValueKind != JsonValueKind.Undefined &&
            (request.Parameters.ValueKind != JsonValueKind.Object ||
             request.Parameters.EnumerateObject().Any()))
        {
            return null;
        }

        session.MarkInitialized();
        return null;
    }

    private JsonRpcResponse HandleToolsList(
        JsonRpcRequest request,
        McpServerSession session)
    {
        if (!session.IsInitialized)
        {
            return NotInitialized(request.Id);
        }

        if (!TryGetObjectParameters(request, allowMissing: true, out var parameters, out var error))
        {
            return InvalidParams(request.Id, error!);
        }

        if (parameters.ValueKind == JsonValueKind.Object)
        {
            if (!HasOnlyProperties(parameters, "cursor", "_meta", out var unexpectedProperty))
            {
                return InvalidParams(
                    request.Id,
                    $"The tools/list parameter '{unexpectedProperty}' is not supported.");
            }

            if (parameters.TryGetProperty("cursor", out var cursor))
            {
                if (cursor.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(cursor.GetString()))
                {
                    return InvalidParams(request.Id, "The cursor parameter must be a non-empty string.");
                }

                return InvalidParams(request.Id, "Pagination cursors are not supported.");
            }

            if (!TryValidateMeta(parameters, request.Id, out var metaError))
            {
                return metaError!;
            }
        }

        var result = JsonRpcJson.SerializeToElement(new
        {
            tools = _facade.Tools,
        });
        return JsonRpcResponse.Success(request.Id, result);
    }

    private async Task<JsonRpcResponse> HandleToolsCallAsync(
        JsonRpcRequest request,
        McpServerSession session,
        CancellationToken cancellationToken)
    {
        if (!session.IsInitialized)
        {
            return NotInitialized(request.Id);
        }

        if (!TryGetObjectParameters(request, allowMissing: false, out var parameters, out var error))
        {
            return InvalidParams(request.Id, error!);
        }

        if (!HasOnlyProperties(
                parameters,
                "name",
                "arguments",
                "_meta",
                out var unexpectedProperty))
        {
            return InvalidParams(
                request.Id,
                $"The tools/call parameter '{unexpectedProperty}' is not supported.");
        }

        if (!TryRequireNonEmptyString(parameters, "name", out var name, out error))
        {
            return InvalidParams(request.Id, error!);
        }

        var arguments = default(JsonElement);
        if (parameters.TryGetProperty("arguments", out var argumentsValue))
        {
            if (argumentsValue.ValueKind != JsonValueKind.Object)
            {
                return InvalidParams(request.Id, "The arguments parameter must be an object.");
            }

            arguments = argumentsValue;
        }

        if (!TryValidateMeta(parameters, request.Id, out var metaError))
        {
            return metaError!;
        }

        var toolResponse = await _facade.InvokeAsync(
            new McpToolRequest(name!, arguments),
            cancellationToken).ConfigureAwait(false);
        var result = JsonRpcJson.SerializeToElement(toolResponse);
        return JsonRpcResponse.Success(request.Id, result);
    }

    private static bool TryGetObjectParameters(
        JsonRpcRequest request,
        bool allowMissing,
        out JsonElement parameters,
        out string? error)
    {
        parameters = request.Parameters;
        error = null;
        if (parameters.ValueKind == JsonValueKind.Undefined)
        {
            if (allowMissing)
            {
                return true;
            }

            error = "This method requires an object params value.";
            return false;
        }

        if (parameters.ValueKind != JsonValueKind.Object)
        {
            error = "The params value must be an object for this method.";
            return false;
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in parameters.EnumerateObject())
        {
            if (!names.Add(property.Name))
            {
                error = $"The parameter '{property.Name}' cannot be repeated.";
                return false;
            }
        }

        return true;
    }

    private static bool TryRequireObject(
        JsonElement parent,
        string name,
        out JsonElement value,
        out string? error)
    {
        if (!parent.TryGetProperty(name, out value) || value.ValueKind != JsonValueKind.Object)
        {
            error = $"The '{name}' parameter must be an object.";
            return false;
        }

        error = null;
        return true;
    }

    private static bool TryRequireNonEmptyString(
        JsonElement parent,
        string name,
        out string? value,
        out string? error)
    {
        value = null;
        if (!parent.TryGetProperty(name, out var element) ||
            element.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(element.GetString()))
        {
            error = $"The '{name}' parameter must be a non-empty string.";
            return false;
        }

        value = element.GetString();
        error = null;
        return true;
    }

    private static bool HasOnlyProperties(
        JsonElement value,
        string first,
        string second,
        string third,
        out string? unexpectedProperty) =>
        HasOnlyProperties(
            value,
            new HashSet<string>([first, second, third], StringComparer.Ordinal),
            out unexpectedProperty);

    private static bool HasOnlyProperties(
        JsonElement value,
        string first,
        string second,
        out string? unexpectedProperty) =>
        HasOnlyProperties(
            value,
            new HashSet<string>([first, second], StringComparer.Ordinal),
            out unexpectedProperty);

    private static bool HasOnlyProperties(
        JsonElement value,
        IReadOnlySet<string> allowed,
        out string? unexpectedProperty)
    {
        foreach (var property in value.EnumerateObject())
        {
            if (!allowed.Contains(property.Name))
            {
                unexpectedProperty = property.Name;
                return false;
            }
        }

        unexpectedProperty = null;
        return true;
    }

    private static bool TryValidateMeta(
        JsonElement parameters,
        JsonElement id,
        out JsonRpcResponse? error)
    {
        if (parameters.TryGetProperty("_meta", out var meta) &&
            meta.ValueKind != JsonValueKind.Object)
        {
            error = InvalidParams(id, "The '_meta' parameter must be an object.");
            return false;
        }

        error = null;
        return true;
    }

    private static JsonRpcResponse NotInitialized(JsonElement id) =>
        JsonRpcResponse.Failure(
            id,
            JsonRpcErrorCodes.ServerNotInitialized,
            "The MCP session has not completed initialization.");

    private static JsonRpcResponse InvalidRequest(JsonElement? id, string message) =>
        JsonRpcResponse.Failure(id, JsonRpcErrorCodes.InvalidRequest, message);

    private static JsonRpcResponse InvalidParams(JsonElement id, string message) =>
        JsonRpcResponse.Failure(id, JsonRpcErrorCodes.InvalidParams, message);

    private static bool IsValidId(JsonValueKind valueKind) =>
        valueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.Null;

    private void WriteDiagnostic(Exception exception)
    {
        try
        {
            _diagnostics.WriteLine(
                $"ArcProbe MCP internal error at {DateTimeOffset.UtcNow:O}: {exception}");
        }
        catch (ObjectDisposedException)
        {
        }
    }
}
