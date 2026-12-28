using System.Text.Json;
using BarotraumaMcp.Core.Protocol;

namespace BarotraumaMcp.Core.Tools;

public interface IMcpTool
{
    string Name { get; }
    string Description { get; }
    JsonElement InputSchema { get; }
    Task<McpToolCallResult> ExecuteAsync(JsonElement? arguments, CancellationToken cancellationToken);
}
