using System.Text.Json;
using System.Text.Json.Serialization;

namespace ArcProbe.McpServer.Protocol;

public static class JsonRpcErrorCodes
{
    public const int ParseError = -32700;
    public const int InvalidRequest = -32600;
    public const int MethodNotFound = -32601;
    public const int InvalidParams = -32602;
    public const int InternalError = -32603;
    public const int ServerNotInitialized = -32002;
}

public sealed record JsonRpcResponse
{
    private JsonRpcResponse(
        JsonElement id,
        JsonElement? result,
        JsonRpcError? error)
    {
        Id = id;
        Result = result?.Clone();
        Error = error;
    }

    [JsonPropertyName("jsonrpc")]
    public string JsonRpcVersion => "2.0";

    [JsonPropertyName("id")]
    public JsonElement Id { get; }

    [JsonPropertyName("result")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Result { get; }

    [JsonPropertyName("error")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonRpcError? Error { get; }

    public static JsonRpcResponse Success(JsonElement id, JsonElement result)
    {
        if (result.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            throw new ArgumentException("A JSON-RPC result cannot be null or undefined.", nameof(result));
        }

        return new JsonRpcResponse(JsonRpcJson.NormalizeId(id), result, error: null);
    }

    public static JsonRpcResponse Failure(
        JsonElement? id,
        int code,
        string message,
        JsonElement? data = null) =>
        new(
            JsonRpcJson.NormalizeId(id),
            result: null,
            new JsonRpcError(code, message, data));

    public string ToJson() => JsonSerializer.Serialize(this, JsonRpcJson.Options);
}

public sealed record JsonRpcError
{
    public JsonRpcError(int code, string message, JsonElement? data = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);

        Code = code;
        Message = message;
        Data = data?.Clone();
    }

    [JsonPropertyName("code")]
    public int Code { get; }

    [JsonPropertyName("message")]
    public string Message { get; }

    [JsonPropertyName("data")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Data { get; }
}

internal static class JsonRpcJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static JsonElement NormalizeId(JsonElement? id)
    {
        if (id is null || id.Value.ValueKind == JsonValueKind.Undefined)
        {
            return CreateNullElement();
        }

        return id.Value.Clone();
    }

    public static JsonElement SerializeToElement<T>(T value) =>
        JsonSerializer.SerializeToElement(value, Options);

    private static JsonElement CreateNullElement()
    {
        using var document = JsonDocument.Parse("null");
        return document.RootElement.Clone();
    }
}
