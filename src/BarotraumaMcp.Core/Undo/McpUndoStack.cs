using System.Text.Json.Serialization;

namespace BarotraumaMcp.Core.Undo;

public sealed record UndoActionOutcome(
    bool Ok,
    string Detail,
    string? Error = null);

public interface IMcpUndoAction
{
    string Summary { get; }
    UndoActionOutcome Undo();
}

public sealed class DelegateUndoAction : IMcpUndoAction
{
    private readonly Func<UndoActionOutcome> _undoFunc;

    public string Summary { get; }

    public DelegateUndoAction(string summary, Func<UndoActionOutcome> undoFunc)
    {
        Summary = summary ?? throw new ArgumentNullException(nameof(summary));
        _undoFunc = undoFunc ?? throw new ArgumentNullException(nameof(undoFunc));
    }

    public static DelegateUndoAction FromBool(string summary, Func<bool> undoBoolFunc)
    {
        if (undoBoolFunc is null) throw new ArgumentNullException(nameof(undoBoolFunc));
        return new DelegateUndoAction(summary, () =>
        {
            var ok = undoBoolFunc();
            return ok
                ? new UndoActionOutcome(true, summary)
                : new UndoActionOutcome(false, string.Empty, $"{summary} could not be applied.");
        });
    }

    public UndoActionOutcome Undo() => _undoFunc();
}

public sealed record McpUndoEntry(
    string UndoToken,
    DateTimeOffset TimestampUtc,
    string ToolName,
    string Description,
    string SubmarineKey,
    IReadOnlyList<IMcpUndoAction> Actions,
    Action? OnBatchUndone = null);

public sealed record McpUndoEntrySummaryDto(
    [property: JsonPropertyName("undoToken")] string UndoToken,
    [property: JsonPropertyName("timestamp")] string Timestamp,
    [property: JsonPropertyName("toolName")] string ToolName,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("actionCount")] int ActionCount,
    [property: JsonPropertyName("submarineKey")] string SubmarineKey,
    [property: JsonPropertyName("matchesCurrentSubmarine")] bool MatchesCurrentSubmarine);

public sealed record McpUndoStepResultDto(
    [property: JsonPropertyName("undoToken")] string UndoToken,
    [property: JsonPropertyName("toolName")] string ToolName,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("succeeded")] int Succeeded,
    [property: JsonPropertyName("failed")] int Failed,
    [property: JsonPropertyName("details")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<string>? Details,
    [property: JsonPropertyName("errors")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<string>? Errors,
    [property: JsonPropertyName("detailsTruncated")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    bool? DetailsTruncated = null,
    [property: JsonPropertyName("errorsTruncated")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    bool? ErrorsTruncated = null);

/// <summary>
/// Bounded LIFO undo stack for MCP write batches, scoped by submarine instance key
/// so switching submarines prevents accidental cross-submarine undo.
/// </summary>
public sealed class McpUndoStack
{
    public const int DefaultMaxEntries = 50;
    public const int MaxReturnedDetailsPerBatch = 20;
    public const int MaxReturnedErrorsPerBatch = 20;

    private readonly object _gate = new();
    private readonly LinkedList<McpUndoEntry> _entries = new();
    private readonly int _maxEntries;
    private long _nextSequence;

    public int MaxEntries => _maxEntries;

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    public McpUndoStack(int maxEntries = DefaultMaxEntries)
    {
        _maxEntries = Math.Clamp(maxEntries, 1, 500);
    }

    public McpUndoEntry Push(
        string toolName,
        string description,
        string submarineKey,
        IReadOnlyList<IMcpUndoAction> actions,
        Action? onBatchUndone = null)
    {
        if (string.IsNullOrWhiteSpace(toolName))
        {
            throw new ArgumentException("Tool name cannot be empty.", nameof(toolName));
        }
        if (actions is null || actions.Count == 0)
        {
            throw new ArgumentException("Undo entry must contain at least one action.", nameof(actions));
        }

        lock (_gate)
        {
            _nextSequence++;
            var token = $"op_{_nextSequence:D4}";
            var entry = new McpUndoEntry(
                UndoToken: token,
                TimestampUtc: DateTimeOffset.UtcNow,
                ToolName: toolName,
                Description: description,
                SubmarineKey: submarineKey,
                Actions: actions.ToArray(),
                OnBatchUndone: onBatchUndone);

            _entries.AddLast(entry);
            while (_entries.Count > _maxEntries)
            {
                _entries.RemoveFirst();
            }

            return entry;
        }
    }

    public IReadOnlyList<McpUndoEntrySummaryDto> ListEntries(string? currentSubmarineKey = null)
    {
        lock (_gate)
        {
            var list = new List<McpUndoEntrySummaryDto>(_entries.Count);
            for (var node = _entries.Last; node is not null; node = node.Previous)
            {
                var e = node.Value;
                list.Add(new McpUndoEntrySummaryDto(
                    UndoToken: e.UndoToken,
                    Timestamp: e.TimestampUtc.ToString("O"),
                    ToolName: e.ToolName,
                    Description: e.Description,
                    ActionCount: e.Actions.Count,
                    SubmarineKey: e.SubmarineKey,
                    MatchesCurrentSubmarine: currentSubmarineKey is null ||
                                             string.Equals(e.SubmarineKey, currentSubmarineKey, StringComparison.Ordinal)));
            }
            return list;
        }
    }

    /// <summary>
    /// Reverts up to <paramref name="steps"/> most recent entries matching <paramref name="currentSubmarineKey"/>.
    /// Actions inside each entry are executed in reverse order (LIFO).
    /// </summary>
    public bool TryUndo(
        int steps,
        string currentSubmarineKey,
        out List<McpUndoStepResultDto> results,
        out string? error)
    {
        results = [];
        error = null;

        var requestedSteps = Math.Clamp(steps, 1, 10);
        var entriesToUndo = new List<McpUndoEntry>(requestedSteps);

        lock (_gate)
        {
            if (_entries.Count == 0)
            {
                error = "No MCP write operations are available to undo.";
                return false;
            }

            var top = _entries.Last!.Value;
            if (!string.Equals(top.SubmarineKey, currentSubmarineKey, StringComparison.Ordinal))
            {
                error = $"Latest undo entry ({top.UndoToken}, '{top.SubmarineKey}') belongs to a different submarine instance than the currently loaded submarine ('{currentSubmarineKey}'). Undo aborted for safety.";
                return false;
            }

            for (var i = 0; i < requestedSteps && _entries.Count > 0; i++)
            {
                var candidate = _entries.Last!.Value;
                if (!string.Equals(candidate.SubmarineKey, currentSubmarineKey, StringComparison.Ordinal))
                {
                    break;
                }

                entriesToUndo.Add(candidate);
                _entries.RemoveLast();
            }
        }

        foreach (var entry in entriesToUndo)
        {
            var succeeded = 0;
            var failed = 0;
            var details = new List<string>(Math.Min(entry.Actions.Count, MaxReturnedDetailsPerBatch));
            var errors = new List<string>();
            var detailsTruncated = false;
            var errorsTruncated = false;

            for (var i = entry.Actions.Count - 1; i >= 0; i--)
            {
                var action = entry.Actions[i];
                try
                {
                    var outcome = action.Undo();
                    if (outcome.Ok)
                    {
                        succeeded++;
                        if (details.Count < MaxReturnedDetailsPerBatch)
                        {
                            details.Add(outcome.Detail);
                        }
                        else
                        {
                            detailsTruncated = true;
                        }
                    }
                    else
                    {
                        failed++;
                        if (errors.Count < MaxReturnedErrorsPerBatch)
                        {
                            errors.Add(outcome.Error ?? outcome.Detail);
                        }
                        else
                        {
                            errorsTruncated = true;
                        }
                    }
                }
                catch (Exception ex)
                {
                    failed++;
                    if (errors.Count < MaxReturnedErrorsPerBatch)
                    {
                        errors.Add($"{action.Summary}: {ex.Message}");
                    }
                    else
                    {
                        errorsTruncated = true;
                    }
                }
            }

            if (entry.OnBatchUndone is not null)
            {
                try
                {
                    entry.OnBatchUndone();
                }
                catch (Exception ex)
                {
                    if (errors.Count < MaxReturnedErrorsPerBatch)
                    {
                        errors.Add($"post-undo hook: {ex.Message}");
                    }
                    else
                    {
                        errorsTruncated = true;
                    }
                }
            }

            results.Add(new McpUndoStepResultDto(
                UndoToken: entry.UndoToken,
                ToolName: entry.ToolName,
                Description: entry.Description,
                Succeeded: succeeded,
                Failed: failed,
                Details: details.Count > 0 ? details : null,
                Errors: errors.Count > 0 ? errors : null,
                DetailsTruncated: detailsTruncated ? true : null,
                ErrorsTruncated: errorsTruncated ? true : null));
        }

        return true;
    }

    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
        }
    }
}
