using System.Text.Json;
using System.Text.Json.Serialization;

namespace ArcProbe.Application.Mcp;

public sealed record McpToolResponse
{
    private McpToolResponse(bool isError, JsonElement? result, McpToolError? error)
    {
        IsError = isError;
        Result = result;
        Error = error;
    }

    [JsonPropertyName("isError")]
    public bool IsError { get; }

    [JsonPropertyName("result")]
    public JsonElement? Result { get; }

    [JsonPropertyName("error")]
    public McpToolError? Error { get; }

    public static McpToolResponse Success(JsonElement result)
    {
        if (result.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            throw new ArgumentException("A successful tool response requires a result.", nameof(result));
        }

        return new McpToolResponse(isError: false, result.Clone(), error: null);
    }

    public static McpToolResponse Failure(McpToolError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new McpToolResponse(isError: true, result: null, error);
    }
}

public sealed record McpToolError
{
    public McpToolError(
        string code,
        string message,
        string? field = null,
        string? diagnosticCode = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        ArgumentException.ThrowIfNullOrWhiteSpace(message);

        Code = code;
        Message = message;
        Field = field;
        DiagnosticCode = diagnosticCode;
    }

    [JsonPropertyName("code")]
    public string Code { get; }

    [JsonPropertyName("message")]
    public string Message { get; }

    [JsonPropertyName("field")]
    public string? Field { get; }

    [JsonPropertyName("diagnosticCode")]
    public string? DiagnosticCode { get; }
}
