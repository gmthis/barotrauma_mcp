using System.Collections.Concurrent;
using System.Text.Json;
using BarotraumaMcp.Core.Protocol;
using BarotraumaMcp.Core.Tools;

namespace BarotraumaMcp.Core.Transport;

public sealed record McpProcessOutcome(JsonRpcResponse? Response, string? AssignedSessionId = null);

public sealed class McpRequestProcessor
{
    private readonly McpToolRegistry _toolRegistry;
    private readonly McpServerOptions _options;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _sessions = new(StringComparer.Ordinal);

    public McpRequestProcessor(McpToolRegistry toolRegistry, McpServerOptions options)
    {
        _toolRegistry = toolRegistry ?? throw new ArgumentNullException(nameof(toolRegistry));
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    public bool HasSession(string sessionId) => _sessions.ContainsKey(sessionId);

    public bool RemoveSession(string sessionId) => _sessions.TryRemove(sessionId, out _);

    public async Task<McpProcessOutcome> ProcessAsync(JsonRpcRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Method))
        {
            return new McpProcessOutcome(
                request.IsNotification
                    ? null
                    : JsonRpcResponse.Failure(request.Id, JsonRpcErrorCodes.InvalidRequest, "Missing JSON-RPC method."));
        }

        switch (request.Method)
        {
            case "initialize":
                return HandleInitialize(request);

            case "notifications/initialized":
            case "notifications/cancelled":
            case "notifications/roots/list_changed":
                return new McpProcessOutcome(null);

            case "ping":
                return new McpProcessOutcome(
                    request.IsNotification ? null : JsonRpcResponse.Success(request.Id, new { }));

            case "tools/list":
                return new McpProcessOutcome(
                    request.IsNotification
                        ? null
                        : JsonRpcResponse.Success(request.Id, new
                        {
                            tools = _toolRegistry.ListDefinitions()
                        }));

            case "tools/call":
                return await HandleToolCallAsync(request, cancellationToken).ConfigureAwait(false);

            case "resources/list":
                return new McpProcessOutcome(
                    request.IsNotification
                        ? null
                        : JsonRpcResponse.Success(request.Id, new { resources = Array.Empty<object>() }));

            case "prompts/list":
                return new McpProcessOutcome(
                    request.IsNotification
                        ? null
                        : JsonRpcResponse.Success(request.Id, new { prompts = Array.Empty<object>() }));

            default:
                return new McpProcessOutcome(
                    request.IsNotification
                        ? null
                        : JsonRpcResponse.Failure(
                            request.Id,
                            JsonRpcErrorCodes.MethodNotFound,
                            $"Method not found: {request.Method}"));
        }
    }

    private McpProcessOutcome HandleInitialize(JsonRpcRequest request)
    {
        string? requestedVersion = null;
        if (request.Params is { ValueKind: JsonValueKind.Object } p &&
            p.TryGetProperty("protocolVersion", out var versionProp) &&
            versionProp.ValueKind == JsonValueKind.String)
        {
            requestedVersion = versionProp.GetString();
        }

        var sessionId = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        _sessions[sessionId] = now;
        if (_sessions.Count > 128)
        {
            var cutoff = now - TimeSpan.FromHours(24);
            foreach (var kv in _sessions)
            {
                if (kv.Value < cutoff)
                {
                    _sessions.TryRemove(kv.Key, out _);
                }
            }
        }

        var result = new McpInitializeResult
        {
            ProtocolVersion = McpProtocolVersions.Negotiate(requestedVersion),
            Capabilities = new McpServerCapabilities
            {
                Tools = new McpToolsCapability { ListChanged = false }
            },
            ServerInfo = _options.ServerInfo,
            Instructions = _options.Instructions
        };

        return new McpProcessOutcome(
            request.IsNotification ? null : JsonRpcResponse.Success(request.Id, result),
            AssignedSessionId: sessionId);
    }

    private async Task<McpProcessOutcome> HandleToolCallAsync(JsonRpcRequest request, CancellationToken cancellationToken)
    {
        if (request.Params is not { ValueKind: JsonValueKind.Object } p ||
            !p.TryGetProperty("name", out var nameProp) ||
            nameProp.ValueKind != JsonValueKind.String)
        {
            return new McpProcessOutcome(
                JsonRpcResponse.Failure(request.Id, JsonRpcErrorCodes.InvalidParams, "Missing required parameter 'name'."));
        }

        var toolName = nameProp.GetString()!;
        if (!_toolRegistry.TryGet(toolName, out var tool))
        {
            return new McpProcessOutcome(
                JsonRpcResponse.Failure(request.Id, JsonRpcErrorCodes.InvalidParams, $"Unknown tool: {toolName}"));
        }

        JsonElement? arguments = null;
        if (p.TryGetProperty("arguments", out var argsProp) && argsProp.ValueKind != JsonValueKind.Null)
        {
            arguments = argsProp.Clone();
        }

        try
        {
            var callResult = await tool.ExecuteAsync(arguments, cancellationToken).ConfigureAwait(false);
            return new McpProcessOutcome(
                request.IsNotification ? null : JsonRpcResponse.Success(request.Id, callResult));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new McpProcessOutcome(
                request.IsNotification
                    ? null
                    : JsonRpcResponse.Failure(request.Id, JsonRpcErrorCodes.InternalError, "Tool call cancelled."));
        }
        catch (Exception ex)
        {
            _options.LogError?.Invoke($"MCP tool '{toolName}' failed: {ex.Message}", ex);
            return new McpProcessOutcome(
                request.IsNotification
                    ? null
                    : JsonRpcResponse.Success(request.Id, McpToolCallResult.Error($"Tool execution error: {ex.Message}")));
        }
    }
}
