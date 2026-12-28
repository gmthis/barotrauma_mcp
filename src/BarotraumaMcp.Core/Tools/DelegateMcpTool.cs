using System.Text.Json;
using BarotraumaMcp.Core.Protocol;

namespace BarotraumaMcp.Core.Tools;

public sealed class DelegateMcpTool : IMcpTool
{
    private static readonly JsonElement EmptyObjectSchema = ParseSchema(
        """{"type":"object","properties":{},"additionalProperties":false}""");

    private readonly Func<JsonElement?, CancellationToken, Task<McpToolCallResult>> _handler;

    public string Name { get; }
    public string Description { get; }
    public JsonElement InputSchema { get; }

    public DelegateMcpTool(
        string name,
        string description,
        Func<JsonElement?, CancellationToken, Task<McpToolCallResult>> handler,
        string? inputSchemaJson = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(description);
        ArgumentNullException.ThrowIfNull(handler);

        Name = name;
        Description = description;
        InputSchema = string.IsNullOrWhiteSpace(inputSchemaJson)
            ? EmptyObjectSchema
            : ParseSchema(inputSchemaJson);
        _handler = handler;
    }

    public Task<McpToolCallResult> ExecuteAsync(JsonElement? arguments, CancellationToken cancellationToken) =>
        _handler(arguments, cancellationToken);

    public static JsonElement ParseSchema(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }
}
