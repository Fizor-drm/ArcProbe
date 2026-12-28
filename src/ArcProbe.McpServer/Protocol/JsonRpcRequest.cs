using System.Text.Json;
using System.Text.Json.Serialization;

namespace ArcProbe.McpServer.Protocol;

public sealed record JsonRpcRequest
{
    public JsonRpcRequest(
        string method,
        JsonElement id,
        bool hasId,
        JsonElement parameters)
    {
        Method = method;
        Id = id.ValueKind == JsonValueKind.Undefined ? default : id.Clone();
        HasId = hasId;
        Parameters = parameters.ValueKind == JsonValueKind.Undefined
            ? default
            : parameters.Clone();
    }

    [JsonPropertyName("jsonrpc")]
    public string JsonRpcVersion => "2.0";

    [JsonPropertyName("method")]
    public string Method { get; }

    [JsonPropertyName("id")]
    public JsonElement Id { get; }

    [JsonIgnore]
    public bool HasId { get; }

    [JsonPropertyName("params")]
    public JsonElement Parameters { get; }
}
