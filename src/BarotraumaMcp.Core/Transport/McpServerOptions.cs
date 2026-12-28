using BarotraumaMcp.Core.Protocol;

namespace BarotraumaMcp.Core.Transport;

public sealed class McpServerOptions
{
    public string Host { get; init; } = "127.0.0.1";
    public int Port { get; init; } = 27016;
    public string EndpointPath { get; init; } = "/mcp";
    public McpServerInfo ServerInfo { get; init; } = new();
    public string? Instructions { get; init; }
    public Action<string>? LogInfo { get; init; }
    public Action<string>? LogWarning { get; init; }
    public Action<string, Exception?>? LogError { get; init; }

    public string NormalizedEndpointPath
    {
        get
        {
            var path = string.IsNullOrWhiteSpace(EndpointPath) ? "/mcp" : EndpointPath.Trim();
            if (!path.StartsWith('/'))
            {
                path = "/" + path;
            }
            return path.Length > 1 ? path.TrimEnd('/') : path;
        }
    }

    public string ListenerPrefix => $"http://{Host}:{Port}/";
    public string EndpointUrl => $"http://{Host}:{Port}{NormalizedEndpointPath}";
}
