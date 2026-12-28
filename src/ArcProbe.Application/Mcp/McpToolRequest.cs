using System.Text.Json;
using System.Text.Json.Serialization;

namespace ArcProbe.Application.Mcp;

public sealed record McpToolRequest
{
    public McpToolRequest(string name, JsonElement arguments)
    {
        Name = name ?? string.Empty;
        Arguments = arguments.ValueKind == JsonValueKind.Undefined
            ? default
            : arguments.Clone();
    }

    [JsonPropertyName("name")]
    public string Name { get; }

    [JsonPropertyName("arguments")]
    public JsonElement Arguments { get; }
}
