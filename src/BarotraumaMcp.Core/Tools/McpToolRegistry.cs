using System.Collections.Concurrent;
using BarotraumaMcp.Core.Protocol;

namespace BarotraumaMcp.Core.Tools;

public sealed class McpToolRegistry
{
    private readonly ConcurrentDictionary<string, IMcpTool> _tools = new(StringComparer.Ordinal);
    private volatile McpToolDefinition[]? _cachedDefinitions;

    public int Count => _tools.Count;

    public void Register(IMcpTool tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        _tools[tool.Name] = tool;
        _cachedDefinitions = null;
    }

    public bool Unregister(string name)
    {
        var removed = _tools.TryRemove(name, out _);
        if (removed)
        {
            _cachedDefinitions = null;
        }
        return removed;
    }

    public bool TryGet(string name, out IMcpTool tool) => _tools.TryGetValue(name, out tool!);

    public IReadOnlyList<McpToolDefinition> ListDefinitions()
    {
        var cached = _cachedDefinitions;
        if (cached is not null)
        {
            return cached;
        }

        var built = _tools.Values
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .Select(t => new McpToolDefinition
            {
                Name = t.Name,
                Description = t.Description,
                InputSchema = t.InputSchema
            })
            .ToArray();

        _cachedDefinitions = built;
        return built;
    }
}
