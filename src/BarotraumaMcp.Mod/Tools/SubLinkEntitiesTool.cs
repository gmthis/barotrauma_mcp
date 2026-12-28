using System.Text.Json;
using Barotrauma;
using BarotraumaMcp.Core.Dispatch;
using BarotraumaMcp.Core.Protocol;
using BarotraumaMcp.Core.Tools;
using BarotraumaMcp.Core.Undo;
using BarotraumaMcp.Mod.Editor;
using BarotraumaMcp.Mod.Undo;

namespace BarotraumaMcp.Mod.Tools;

/// <summary>
/// Links or unlinks MapEntities via MapEntity.linkedTo (equivalent to Space+Click linking in Submarine Editor):
/// e.g. Hull &lt;-&gt; Hull (merge logical room), Turret &lt;-&gt; Loader, Fabricator &lt;-&gt; Cabinet,
/// OxygenGenerator &lt;-&gt; Vent, Periscope &lt;-&gt; Turret.
/// </summary>
public sealed class SubLinkEntitiesTool : IMcpTool
{
    private const int MaxOpsPerCall = 100;
    private const int MaxAllowedLinksHint = 20;

    private static readonly HashSet<string> AllowedTopLevelArgs = new(StringComparer.Ordinal)
    {
        "dryRun",
        "stopOnError",
        "operations"
    };

    private static readonly HashSet<string> AllowedOpArgs = new(StringComparer.Ordinal)
    {
        "op",
        "fromEntityId",
        "toEntityId",
        "force"
    };

    private static readonly JsonElement Schema = DelegateMcpTool.ParseSchema(
        """
        {
          "type": "object",
          "properties": {
            "dryRun": { "type": "boolean", "description": "Validate only (default false)." },
            "stopOnError": { "type": "boolean", "description": "Stop on first error (default false)." },
            "operations": {
              "type": "array",
              "minItems": 1,
              "maxItems": 100,
              "items": {
                "type": "object",
                "properties": {
                  "op": { "type": "string", "enum": ["link", "unlink"] },
                  "fromEntityId": { "type": "integer", "minimum": 0, "maximum": 65535 },
                  "toEntityId": { "type": "integer", "minimum": 0, "maximum": 65535 },
                  "force": { "type": "boolean", "description": "Bypass AllowedLinks check (default false)." }
                },
                "required": ["op", "fromEntityId", "toEntityId"],
                "additionalProperties": false
              }
            }
          },
          "required": ["operations"],
          "additionalProperties": false
        }
        """);

    private readonly IMainThreadDispatcher _dispatcher;
    private readonly McpUndoManager _undoManager;
    private readonly Action<string> _logInfo;

    public string Name => "sub_link_entities";
    public string Description => "Link or unlink MapEntities via MapEntity.linkedTo (Hull<->Hull, Turret<->Loader, Fabricator<->Cabinet, OxygenGenerator<->Vent), with dryRun and mcp_undo.";
    public JsonElement InputSchema => Schema;

    public SubLinkEntitiesTool(
        IMainThreadDispatcher dispatcher,
        McpUndoManager undoManager,
        Action<string> logInfo)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _undoManager = undoManager ?? throw new ArgumentNullException(nameof(undoManager));
        _logInfo = logInfo ?? throw new ArgumentNullException(nameof(logInfo));
    }

    public async Task<McpToolCallResult> ExecuteAsync(JsonElement? arguments, CancellationToken cancellationToken)
    {
        if (!JsonArgHelper.TryGetObject(arguments, out var argsObj, out var err) ||
            !JsonArgHelper.ValidateAllowedProperties(argsObj, AllowedTopLevelArgs, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "dryRun", false, out var dryRun, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "stopOnError", false, out var stopOnError, out err))
        {
            return McpToolCallResult.Error(err ?? "Invalid arguments.");
        }

        if (!TryParseOps(argsObj, out var ops, out err))
        {
            return McpToolCallResult.Error(err ?? "Invalid 'operations' parameter.");
        }

        var (payload, error) = await _dispatcher.InvokeAsync(
            () => ExecuteOnMainThread(ops, dryRun, stopOnError),
            cancellationToken).ConfigureAwait(false);

        return error is not null
            ? McpToolCallResult.Error(error)
            : McpToolCallResult.Json(payload!);
    }

    private (object? Payload, string? Error) ExecuteOnMainThread(List<LinkOp> ops, bool dryRun, bool stopOnError)
    {
        if (!SubEditorContext.TryGetEditableSubmarine(out var sub, out var guardError) || sub is null)
        {
            return (null, guardError ?? "Submarine Editor is not active.");
        }

        var results = new List<object>(ops.Count);
        var undoActions = new List<IMcpUndoAction>();
        var succeeded = 0;
        var failed = 0;
        var skipped = 0;

        for (var i = 0; i < ops.Count; i++)
        {
            var op = ops[i];

            if (op.FromId == op.ToId)
            {
                failed++;
                results.Add(new { index = i, op = op.Op, ok = false, error = "Cannot link/unlink an entity to itself." });
                if (stopOnError) { skipped = ops.Count - (i + 1); break; }
                continue;
            }

            var from = SubEditorContext.FindEntityById(sub, op.FromId);
            if (from is null || from.Removed)
            {
                failed++;
                results.Add(new { index = i, op = op.Op, ok = false, error = $"fromEntityId={op.FromId} not found." });
                if (stopOnError) { skipped = ops.Count - (i + 1); break; }
                continue;
            }

            var to = SubEditorContext.FindEntityById(sub, op.ToId);
            if (to is null || to.Removed)
            {
                failed++;
                results.Add(new { index = i, op = op.Op, ok = false, error = $"toEntityId={op.ToId} not found." });
                if (stopOnError) { skipped = ops.Count - (i + 1); break; }
                continue;
            }

            if (op.Op == "link" && !op.Force && !IsLinkPermitted(from, to, out var reason))
            {
                failed++;
                results.Add(new { index = i, op = op.Op, fromEntityId = from.ID, toEntityId = to.ID, ok = false, error = reason });
                if (stopOnError) { skipped = ops.Count - (i + 1); break; }
                continue;
            }

            var wasFromTo = from.linkedTo.Contains(to);
            var wasToFrom = to.linkedTo.Contains(from);

            if (dryRun)
            {
                succeeded++;
                results.Add(new
                {
                    index = i,
                    op = op.Op,
                    fromEntityId = from.ID,
                    toEntityId = to.ID,
                    alreadyLinked = wasFromTo,
                    ok = true
                });
                continue;
            }

            if (op.Op == "link")
            {
                if (!wasFromTo) from.linkedTo.Add(to);
                var addReverse = (to.Linkable || (from is Hull && to is Hull)) && !wasToFrom;
                if (addReverse) to.linkedTo.Add(from);

                if (!wasFromTo || addReverse)
                {
                    var capFrom = from;
                    var capTo = to;
                    var hadF = wasFromTo;
                    var hadT = wasToFrom;
                    undoActions.Add(DelegateUndoAction.FromBool(
                        $"Revert link #{capFrom.ID} -> #{capTo.ID}",
                        () =>
                        {
                            if (!hadF) capFrom.linkedTo.Remove(capTo);
                            if (!hadT) capTo.linkedTo.Remove(capFrom);
                            return true;
                        }));
                }
            }
            else
            {
                from.linkedTo.Remove(to);
                to.linkedTo.Remove(from);

                if (wasFromTo || wasToFrom)
                {
                    var capFrom = from;
                    var capTo = to;
                    var hadF = wasFromTo;
                    var hadT = wasToFrom;
                    undoActions.Add(DelegateUndoAction.FromBool(
                        $"Restore link #{capFrom.ID} <-> #{capTo.ID}",
                        () =>
                        {
                            if (capFrom.Removed || capTo.Removed) return false;
                            if (hadF && !capFrom.linkedTo.Contains(capTo)) capFrom.linkedTo.Add(capTo);
                            if (hadT && !capTo.linkedTo.Contains(capFrom)) capTo.linkedTo.Add(capFrom);
                            return true;
                        }));
                }
            }

            succeeded++;
            results.Add(new
            {
                index = i,
                op = op.Op,
                fromEntityId = from.ID,
                toEntityId = to.ID,
                ok = true
            });
        }

        string? undoToken = null;
        if (!dryRun && undoActions.Count > 0)
        {
            var entry = _undoManager.RecordBatch(sub, Name, $"Link/unlink entities ({succeeded} op(s))", undoActions);
            undoToken = entry.UndoToken;
            _logInfo($"{Name}: {succeeded} op(s) applied, {failed} failed (undo={undoToken}).");
        }

        return (new
        {
            dryRun,
            totalRequested = ops.Count,
            succeeded,
            failed,
            skipped = skipped > 0 ? (int?)skipped : null,
            undoToken,
            results
        }, null);
    }

    private static bool IsLinkPermitted(MapEntity from, MapEntity to, out string reason)
    {
        reason = string.Empty;
        if (from is Hull && to is Hull) return true;
        if (from is WayPoint && to is WayPoint) return true;
        if (!from.Linkable)
        {
            reason = $"Entity #{from.ID} ({from.Name}) is not Linkable (pass force=true to override).";
            return false;
        }
        if (from is Item fromItem && to is Item toItem && fromItem.Prefab is not null && toItem.Prefab is not null)
        {
            if (fromItem.Prefab.AllowedLinks.Count > 0 && !fromItem.Prefab.IsLinkAllowed(toItem.Prefab))
            {
                var allowed = fromItem.Prefab.AllowedLinks.Select(a => a.Value).Take(MaxAllowedLinksHint);
                var more = fromItem.Prefab.AllowedLinks.Count > MaxAllowedLinksHint
                    ? $", ... (+{fromItem.Prefab.AllowedLinks.Count - MaxAllowedLinksHint} more)"
                    : string.Empty;
                reason = $"Item #{from.ID} ({fromItem.Prefab.Identifier}) disallows linking to '{toItem.Prefab.Identifier}'. AllowedLinks: [{string.Join(", ", allowed)}{more}] (or force=true).";
                return false;
            }
        }
        return true;
    }

    private static bool TryParseOps(JsonElement root, out List<LinkOp> ops, out string? error)
    {
        ops = new List<LinkOp>();
        error = null;

        if (!root.TryGetProperty("operations", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            error = "Missing required array parameter 'operations'.";
            return false;
        }

        var count = arr.GetArrayLength();
        if (count < 1 || count > MaxOpsPerCall)
        {
            error = $"Parameter 'operations' must contain between 1 and {MaxOpsPerCall} entries (got {count}).";
            return false;
        }

        ops = new List<LinkOp>(count);
        var idx = 0;
        foreach (var elem in arr.EnumerateArray())
        {
            if (elem.ValueKind != JsonValueKind.Object)
            {
                error = $"operations[{idx}] must be a JSON object.";
                return false;
            }

            if (!JsonArgHelper.ValidateAllowedProperties(elem, AllowedOpArgs, out error) ||
                !JsonArgHelper.TryGetString(elem, "op", out var opRaw, out error) ||
                !JsonArgHelper.TryGetOptionalUShort(elem, "fromEntityId", out var fromId, out error) ||
                !JsonArgHelper.TryGetOptionalUShort(elem, "toEntityId", out var toId, out error) ||
                !JsonArgHelper.TryGetBool(elem, "force", false, out var force, out error))
            {
                error = $"operations[{idx}]: {error}";
                return false;
            }

            var op = opRaw?.Trim().ToLowerInvariant();
            if (op is not ("link" or "unlink"))
            {
                error = $"operations[{idx}]: invalid op '{opRaw}'. Allowed: link, unlink.";
                return false;
            }
            if (fromId is null || toId is null)
            {
                error = $"operations[{idx}]: missing required 'fromEntityId' or 'toEntityId'.";
                return false;
            }

            ops.Add(new LinkOp(op, fromId.Value, toId.Value, force));
            idx++;
        }

        return true;
    }

    private sealed record LinkOp(string Op, ushort FromId, ushort ToId, bool Force);
}
