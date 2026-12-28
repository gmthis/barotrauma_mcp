using System.Text.Json;
using System.Text.Json.Serialization;
using BarotraumaMcp.Core.Dispatch;
using BarotraumaMcp.Core.Protocol;
using BarotraumaMcp.Core.Tools;
using BarotraumaMcp.Core.Undo;
using BarotraumaMcp.Mod.Editor;
using BarotraumaMcp.Mod.Undo;

namespace BarotraumaMcp.Mod.Tools;

/// <summary>
/// Reverts recent MCP write batches across all Submarine Editor editing tools, or lists undo history.
/// </summary>
public sealed class McpUndoTool : IMcpTool
{
    private static readonly HashSet<string> AllowedArgs = new(StringComparer.Ordinal)
    {
        "steps",
        "listOnly",
        "limit"
    };

    private static readonly JsonElement Schema = DelegateMcpTool.ParseSchema(
        """
        {
          "type": "object",
          "properties": {
            "steps": { "type": "integer", "minimum": 1, "maximum": 10, "description": "Recent MCP write batches to revert (default 1)." },
            "listOnly": { "type": "boolean", "description": "List undo history without reverting (default false)." },
            "limit": { "type": "integer", "minimum": 1, "maximum": 200, "description": "Max history entries when listOnly=true (default 50)." }
          },
          "additionalProperties": false
        }
        """);

    private readonly IMainThreadDispatcher _dispatcher;
    private readonly McpUndoManager _undoManager;
    private readonly Action<string> _logInfo;

    public string Name => "mcp_undo";
    public string Description => "Revert recent MCP write batches in the Submarine Editor (wiring, properties, items, structures, hulls, gaps, waypoints, circuitbox, inventory, assemblies), or list undo history.";
    public JsonElement InputSchema => Schema;

    public McpUndoTool(IMainThreadDispatcher dispatcher, McpUndoManager undoManager, Action<string> logInfo)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _undoManager = undoManager ?? throw new ArgumentNullException(nameof(undoManager));
        _logInfo = logInfo ?? throw new ArgumentNullException(nameof(logInfo));
    }

    public async Task<McpToolCallResult> ExecuteAsync(JsonElement? arguments, CancellationToken cancellationToken)
    {
        if (!JsonArgHelper.TryGetObject(arguments, out var argsObj, out var err) ||
            !JsonArgHelper.ValidateAllowedProperties(argsObj, AllowedArgs, out err) ||
            !JsonArgHelper.TryGetInt(argsObj, "steps", 1, 1, 10, out var steps, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "listOnly", false, out var listOnly, out err) ||
            !JsonArgHelper.TryGetInt(argsObj, "limit", 50, 1, 200, out var limit, out err))
        {
            return McpToolCallResult.Error(err ?? "Invalid arguments.");
        }

        var (payload, error) = await _dispatcher.InvokeAsync(
            () => ExecuteOnMainThread(steps, listOnly, limit),
            cancellationToken).ConfigureAwait(false);

        return error is not null
            ? McpToolCallResult.Error(error)
            : McpToolCallResult.Json(payload!);
    }

    private (object? Payload, string? Error) ExecuteOnMainThread(int steps, bool listOnly, int limit)
    {
        if (listOnly)
        {
            SubEditorContext.TryGetActiveSubmarine(out var activeSub, out _, out _);
            var entries = _undoManager.ListHistory(activeSub);
            var truncated = entries.Count > limit;
            var shown = truncated ? entries.Take(limit).ToArray() : (IReadOnlyList<McpUndoEntrySummaryDto>)entries;
            return (new McpUndoListResponse(
                ListOnly: true,
                TotalEntries: entries.Count,
                Truncated: truncated ? true : null,
                MaxEntries: _undoManager.MaxEntries,
                CurrentSubmarineKey: activeSub is not null ? SubEditorContext.GetSubmarineKey(activeSub) : null,
                History: shown), null);
        }

        if (!SubEditorContext.TryGetEditableSubmarine(out var sub, out var guardError) || sub is null)
        {
            return (null, guardError ?? "Submarine Editor is not active.");
        }

        if (!_undoManager.TryUndo(sub, steps, out var undoneSteps, out var undoError))
        {
            return (null, undoError ?? "Undo failed.");
        }

        var tokens = string.Join(", ", undoneSteps.Select(s => s.UndoToken));
        var totalSucceeded = undoneSteps.Sum(s => s.Succeeded);
        var totalFailed = undoneSteps.Sum(s => s.Failed);
        _logInfo($"mcp_undo: reverted {undoneSteps.Count} batch(es) [{tokens}] ({totalSucceeded} ok, {totalFailed} failed).");

        return (new McpUndoExecuteResponse(
            ListOnly: false,
            RequestedSteps: steps,
            RevertedSteps: undoneSteps.Count,
            RemainingHistoryCount: _undoManager.Count,
            Results: undoneSteps), null);
    }

    private sealed record McpUndoListResponse(
        [property: JsonPropertyName("listOnly")] bool ListOnly,
        [property: JsonPropertyName("totalEntries")] int TotalEntries,
        [property: JsonPropertyName("truncated")] bool? Truncated,
        [property: JsonPropertyName("maxEntries")] int MaxEntries,
        [property: JsonPropertyName("currentSubmarineKey")] string? CurrentSubmarineKey,
        [property: JsonPropertyName("history")] IReadOnlyList<McpUndoEntrySummaryDto> History);

    private sealed record McpUndoExecuteResponse(
        [property: JsonPropertyName("listOnly")] bool ListOnly,
        [property: JsonPropertyName("requestedSteps")] int RequestedSteps,
        [property: JsonPropertyName("revertedSteps")] int RevertedSteps,
        [property: JsonPropertyName("remainingHistoryCount")] int RemainingHistoryCount,
        [property: JsonPropertyName("results")] IReadOnlyList<McpUndoStepResultDto> Results);
}
