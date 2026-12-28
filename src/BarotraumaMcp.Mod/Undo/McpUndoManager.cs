using Barotrauma;
using BarotraumaMcp.Core.Undo;
using BarotraumaMcp.Mod.Editor;

namespace BarotraumaMcp.Mod.Undo;

/// <summary>
/// Manages bounded undo history for MCP Submarine Editor write operations.
/// Cleared automatically when the plugin disposes or leaves the Submarine Editor.
/// </summary>
public sealed class McpUndoManager
{
    private readonly McpUndoStack _stack;

    public int MaxEntries => _stack.MaxEntries;
    public int Count => _stack.Count;

    public McpUndoManager(int maxEntries = McpUndoStack.DefaultMaxEntries)
    {
        _stack = new McpUndoStack(maxEntries);
    }

    public McpUndoEntry RecordBatch(
        Submarine submarine,
        string toolName,
        string description,
        IReadOnlyList<IMcpUndoAction> actions,
        Action? onBatchUndone = null)
    {
        var subKey = SubEditorContext.GetSubmarineKey(submarine);
        return _stack.Push(toolName, description, subKey, actions, onBatchUndone);
    }

    public IReadOnlyList<McpUndoEntrySummaryDto> ListHistory(Submarine? currentSubmarine)
    {
        var key = currentSubmarine is not null ? SubEditorContext.GetSubmarineKey(currentSubmarine) : null;
        return _stack.ListEntries(key);
    }

    public bool TryUndo(
        Submarine currentSubmarine,
        int steps,
        out List<McpUndoStepResultDto> results,
        out string? error)
    {
        var key = SubEditorContext.GetSubmarineKey(currentSubmarine);
        return _stack.TryUndo(steps, key, out results, out error);
    }

    public void Clear() => _stack.Clear();
}
