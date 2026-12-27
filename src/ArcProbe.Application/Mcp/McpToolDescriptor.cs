using System.Text.Json;
using System.Text.Json.Serialization;

namespace ArcProbe.Application.Mcp;

public sealed record McpToolDescriptor
{
    public McpToolDescriptor(
        string name,
        string description,
        JsonElement inputSchema,
        bool readOnly = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(description);
        if (inputSchema.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("A tool input schema must be a JSON object.", nameof(inputSchema));
        }

        Name = name;
        Description = description;
        InputSchema = inputSchema.Clone();
        ReadOnly = readOnly;
    }

    [JsonPropertyName("name")]
    public string Name { get; }

    [JsonPropertyName("description")]
    public string Description { get; }

    [JsonPropertyName("inputSchema")]
    public JsonElement InputSchema { get; }

    [JsonPropertyName("readOnly")]
    public bool ReadOnly { get; }
}
