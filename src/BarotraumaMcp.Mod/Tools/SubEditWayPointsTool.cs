using System.Text.Json;
using Barotrauma;
using Barotrauma.Items.Components;
using BarotraumaMcp.Core.Dispatch;
using BarotraumaMcp.Core.Protocol;
using BarotraumaMcp.Core.Submarine;
using BarotraumaMcp.Core.Tools;
using BarotraumaMcp.Core.Undo;
using BarotraumaMcp.Mod.Config;
using BarotraumaMcp.Mod.Editor;
using BarotraumaMcp.Mod.Undo;
using Microsoft.Xna.Framework;

namespace BarotraumaMcp.Mod.Tools;

/// <summary>
/// Batch waypoint and spawnpoint editor for the Submarine Editor.
/// Supports add, move, update, connect, disconnect, delete, and generate_auto operations,
/// with optional selectSpawned, dryRun validation, and McpUndoManager rollback.
/// </summary>
public sealed class SubEditWayPointsTool : IMcpTool
{
    private const int MaxOpsPerCall = 200;
    private const int MaxJobHintCount = 20;

    private static readonly HashSet<string> AllowedTopLevelArgs = new(StringComparer.Ordinal)
    {
        "dryRun",
        "stopOnError",
        "selectSpawned",
        "coordinateSpace",
        "operations"
    };

    private static readonly HashSet<string> AllowedOpArgs = new(StringComparer.Ordinal)
    {
        "op",
        "waypointId",
        "fromId",
        "toId",
        "position",
        "delta",
        "spawnType",
        "connectToIds",
        "connectedGapId",
        "ladderItemId",
        "assignedJob",
        "idCardDesc",
        "idCardTags",
        "tags"
    };

    private static readonly JsonElement Schema = DelegateMcpTool.ParseSchema(
        """
        {
          "type": "object",
          "properties": {
            "dryRun": { "type": "boolean", "description": "Validate only (default false)." },
            "stopOnError": { "type": "boolean", "description": "Stop on first error (default false)." },
            "selectSpawned": { "type": "boolean", "description": "Select newly added waypoints/spawnpoints (default false)." },
            "coordinateSpace": { "type": "string", "enum": ["default", "mapped", "native"] },
            "operations": {
              "type": "array",
              "minItems": 1,
              "maxItems": 200,
              "items": {
                "type": "object",
                "properties": {
                  "op": {
                    "type": "string",
                    "enum": ["add", "move", "update", "connect", "disconnect", "delete", "generate_auto"]
                  },
                  "waypointId": { "type": "integer", "minimum": 0, "maximum": 65535 },
                  "fromId": { "type": "integer", "minimum": 0, "maximum": 65535 },
                  "toId": { "type": "integer", "minimum": 0, "maximum": 65535 },
                  "position": {
                    "type": "object",
                    "properties": { "x": { "type": "number" }, "y": { "type": "number" } },
                    "required": ["x", "y"],
                    "additionalProperties": false
                  },
                  "delta": {
                    "type": "object",
                    "properties": { "x": { "type": "number" }, "y": { "type": "number" } },
                    "required": ["x", "y"],
                    "additionalProperties": false
                  },
                  "spawnType": {
                    "type": "string",
                    "enum": ["Path", "Human", "Enemy", "Cargo", "Corpse", "Submarine", "ExitPoint", "Disabled"],
                    "description": "Default: Path on add."
                  },
                  "connectToIds": {
                    "type": "array",
                    "items": { "type": "integer", "minimum": 0, "maximum": 65535 }
                  },
                  "connectedGapId": { "type": "integer", "minimum": 0, "maximum": 65535, "description": "0 clears on update." },
                  "ladderItemId": { "type": "integer", "minimum": 0, "maximum": 65535, "description": "0 clears on update." },
                  "assignedJob": { "type": "string", "description": "JobPrefab ID (e.g. captain/engineer; '' clears)." },
                  "idCardDesc": { "type": "string" },
                  "idCardTags": { "type": "array", "items": { "type": "string" } },
                  "tags": { "type": "array", "items": { "type": "string" } }
                },
                "required": ["op"],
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
    private readonly Func<ModRuntimeConfig> _configProvider;
    private readonly Action<string> _logInfo;

    public string Name => "sub_edit_waypoints";
    public string Description => "Add, move, update, connect, disconnect, delete, or auto-generate navigation waypoints and crew/cargo/enemy spawnpoints (with assignedJob/idCardTags/selectSpawned), dryRun, and mcp_undo.";
    public JsonElement InputSchema => Schema;

    public SubEditWayPointsTool(
        IMainThreadDispatcher dispatcher,
        McpUndoManager undoManager,
        Func<ModRuntimeConfig> configProvider,
        Action<string> logInfo)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _undoManager = undoManager ?? throw new ArgumentNullException(nameof(undoManager));
        _configProvider = configProvider ?? throw new ArgumentNullException(nameof(configProvider));
        _logInfo = logInfo ?? throw new ArgumentNullException(nameof(logInfo));
    }

    public async Task<McpToolCallResult> ExecuteAsync(JsonElement? arguments, CancellationToken cancellationToken)
    {
        if (!JsonArgHelper.TryGetObject(arguments, out var argsObj, out var err) ||
            !JsonArgHelper.ValidateAllowedProperties(argsObj, AllowedTopLevelArgs, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "dryRun", false, out var dryRun, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "stopOnError", false, out var stopOnError, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "selectSpawned", false, out var selectSpawned, out err) ||
            !JsonArgHelper.TryGetCoordinateSpace(argsObj, out var coordinateSpace, out err))
        {
            return McpToolCallResult.Error(err ?? "Invalid arguments.");
        }

        if (!TryParseOperations(argsObj, out var ops, out err))
        {
            return McpToolCallResult.Error(err ?? "Invalid 'operations' parameter.");
        }

        var (payload, error) = await _dispatcher.InvokeAsync(
            () => ExecuteOnMainThread(ops, dryRun, stopOnError, selectSpawned, coordinateSpace),
            cancellationToken).ConfigureAwait(false);

        return error is not null
            ? McpToolCallResult.Error(error)
            : McpToolCallResult.Json(payload!);
    }

    private (object? Payload, string? Error) ExecuteOnMainThread(
        List<OpSpec> ops,
        bool dryRun,
        bool stopOnError,
        bool selectSpawned,
        string coordinateSpace)
    {
        if (!SubEditorContext.TryGetEditableSubmarine(out var sub, out var guardError) || sub is null)
        {
            return (null, guardError ?? "Submarine Editor is not active.");
        }

        var mapper = CoordinateMapperExtensions.FromConfig(_configProvider(), coordinateSpace);

        // Lazily load hulls only if any op needs hull resolution (add or move).
        var needsHulls = false;
        for (var i = 0; i < ops.Count; i++)
        {
            if (ops[i].Op is "add" or "move")
            {
                needsHulls = true;
                break;
            }
        }

        List<HullBoundsEntry> hullEntries = [];
        HashSet<ushort> validHullIds = [];
        if (needsHulls)
        {
            var hulls = SubEditorContext.GetHullsUnsorted(sub);
            (hullEntries, validHullIds) = SubEditorContext.BuildHullLookup(hulls);
        }

        var results = new List<object>(ops.Count);
        var undoActions = new List<IMcpUndoAction>();
        var modified = new List<MapEntity>();
        var spawned = new List<WayPoint>();

        var succeeded = 0;
        var failed = 0;
        var skipped = 0;
        var stopped = false;

        for (var i = 0; i < ops.Count; i++)
        {
            var spec = ops[i];
            switch (spec.Op)
            {
                case "add":
                    HandleAdd(i, spec, sub, mapper, hullEntries, validHullIds, dryRun, results, undoActions, modified, spawned, ref succeeded, ref failed, ref stopped, stopOnError);
                    break;
                case "move":
                    HandleMove(i, spec, sub, mapper, hullEntries, validHullIds, dryRun, results, undoActions, modified, ref succeeded, ref failed, ref stopped, stopOnError);
                    break;
                case "update":
                    HandleUpdate(i, spec, sub, dryRun, results, undoActions, modified, ref succeeded, ref failed, ref stopped, stopOnError);
                    break;
                case "connect":
                    HandleLinkChange(i, spec, sub, connect: true, dryRun, results, undoActions, ref succeeded, ref failed, ref stopped, stopOnError);
                    break;
                case "disconnect":
                    HandleLinkChange(i, spec, sub, connect: false, dryRun, results, undoActions, ref succeeded, ref failed, ref stopped, stopOnError);
                    break;
                case "delete":
                    HandleDelete(i, spec, sub, dryRun, results, undoActions, ref succeeded, ref failed, ref stopped, stopOnError);
                    break;
                case "generate_auto":
                    HandleGenerateAuto(i, sub, dryRun, results, ref succeeded, ref failed, ref stopped, stopOnError);
                    break;
            }

            if (stopped)
            {
                skipped = ops.Count - (i + 1);
                break;
            }
        }

        if (!dryRun)
        {
            if (selectSpawned && spawned.Count > 0)
            {
                MapEntity.SelectedList.Clear();
                for (var s = 0; s < spawned.Count; s++)
                {
                    if (!spawned[s].Removed) MapEntity.SelectedList.Add(spawned[s]);
                }
                MapEntity.ClearEditingHUD();
            }
            else if (modified.Count > 0)
            {
                SubEditorContext.RefreshEditorHudIfSelected(modified);
            }
        }

        string? undoToken = null;
        if (!dryRun && undoActions.Count > 0)
        {
            var modifiedSnapshot = modified.Count > 0 ? modified.ToArray() : null;
            var entry = _undoManager.RecordBatch(
                sub,
                Name,
                $"Edit waypoints ({succeeded} op(s))",
                undoActions,
                onBatchUndone: modifiedSnapshot is not null
                    ? () => SubEditorContext.RefreshEditorHudIfSelected(modifiedSnapshot)
                    : null);
            undoToken = entry.UndoToken;
            _logInfo($"{Name}: {succeeded} op(s) applied, {failed} failed, {skipped} skipped (undo={undoToken}).");
        }
        else if (!dryRun && succeeded > 0)
        {
            _logInfo($"{Name}: {succeeded} op(s) applied, {failed} failed, {skipped} skipped.");
        }

        return (new
        {
            coordinateSpace = mapper.EffectiveSpace,
            dryRun,
            totalRequested = ops.Count,
            succeeded,
            failed,
            skipped = skipped > 0 ? (int?)skipped : null,
            undoToken,
            results
        }, null);
    }

    private static void HandleAdd(
        int index,
        OpSpec spec,
        Submarine sub,
        CoordinateMapper mapper,
        List<HullBoundsEntry> hullEntries,
        HashSet<ushort> validHullIds,
        bool dryRun,
        List<object> results,
        List<IMcpUndoAction> undoActions,
        List<MapEntity> modified,
        List<WayPoint> spawned,
        ref int succeeded,
        ref int failed,
        ref bool stopped,
        bool stopOnError)
    {
        if (!spec.Position.HasValue)
        {
            failed++;
            results.Add(new { index, op = "add", ok = false, error = "'add' requires 'position'." });
            if (stopOnError) stopped = true;
            return;
        }

        var spawnType = spec.SpawnType ?? SpawnType.Path;

        if (!TryResolveJob(spec.AssignedJob, out var jobPrefab, out var jobErr))
        {
            failed++;
            results.Add(new { index, op = "add", ok = false, error = jobErr });
            if (stopOnError) stopped = true;
            return;
        }

        Gap? gap = null;
        if (spec.ConnectedGapId.HasValue && spec.ConnectedGapId.Value != 0)
        {
            gap = SubEditorContext.FindGapById(sub, spec.ConnectedGapId.Value);
            if (gap is null || gap.Removed)
            {
                failed++;
                results.Add(new { index, op = "add", ok = false, error = $"Gap {spec.ConnectedGapId.Value} not found." });
                if (stopOnError) stopped = true;
                return;
            }
        }

        Ladder? ladder = null;
        if (spec.LadderItemId.HasValue && spec.LadderItemId.Value != 0)
        {
            var ladderItem = SubEditorContext.FindItemById(sub, spec.LadderItemId.Value);
            if (ladderItem is null || ladderItem.Removed)
            {
                failed++;
                results.Add(new { index, op = "add", ok = false, error = $"Ladder item {spec.LadderItemId.Value} not found." });
                if (stopOnError) stopped = true;
                return;
            }
            ladder = ladderItem.GetComponent<Ladder>();
            if (ladder is null)
            {
                failed++;
                results.Add(new { index, op = "add", ok = false, error = $"Item {spec.LadderItemId.Value} has no Ladder component." });
                if (stopOnError) stopped = true;
                return;
            }
        }

        var connectTargets = new List<WayPoint>();
        if (spec.ConnectToIds is { Count: > 0 })
        {
            for (var c = 0; c < spec.ConnectToIds.Count; c++)
            {
                var tid = spec.ConnectToIds[c];
                var target = SubEditorContext.FindWayPointById(sub, tid);
                if (target is null || target.Removed)
                {
                    failed++;
                    results.Add(new { index, op = "add", ok = false, error = $"connectToIds waypoint {tid} not found." });
                    if (stopOnError) stopped = true;
                    return;
                }
                connectTargets.Add(target);
            }
        }

        var nativePos = mapper.ToNativeVector2(spec.Position.Value);

        if (dryRun)
        {
            succeeded++;
            var dryHull = BaroGeometry.FindContainingHullId(nativePos.X, nativePos.Y, hullEntries, null);
            results.Add(new
            {
                index,
                op = "add",
                ok = true,
                spawnType = spawnType.ToString(),
                position = mapper.FromNativePoint(nativePos),
                hullId = dryHull,
                assignedJob = jobPrefab?.Identifier.Value
            });
            return;
        }

        var wp = CreateWayPoint(nativePos, spawnType, sub, gap);
        if (ladder is not null) wp.Ladders = ladder;
        if (jobPrefab is not null) wp.AssignedJob = jobPrefab;
        if (spec.IdCardDesc is not null) wp.IdCardDesc = spec.IdCardDesc;
        if (spec.IdCardTags is not null) wp.IdCardTags = spec.IdCardTags;
        if (spec.Tags is not null) SetWayPointTags(wp, spec.Tags);
        wp.Stairs = wp.FindStairs();
        wp.FindHull();

        for (var c = 0; c < connectTargets.Count; c++)
        {
            wp.ConnectTo(connectTargets[c]);
        }

        modified.Add(wp);
        spawned.Add(wp);

        var capturedWp = wp;
        undoActions.Add(DelegateUndoAction.FromBool(
            $"Remove added waypoint #{capturedWp.ID} ({spawnType})",
            () =>
            {
                if (capturedWp.Removed) return false;
                MapEntity.SelectedList?.Remove(capturedWp);
                capturedWp.Remove();
                return true;
            }));

        ushort? fallbackHull = wp.CurrentHull is { Removed: false } ch && validHullIds.Contains(ch.ID) ? ch.ID : null;
        var hullId = BaroGeometry.FindContainingHullId(wp.Position.X, wp.Position.Y, hullEntries, fallbackHull);
        succeeded++;
        results.Add(new
        {
            index,
            op = "add",
            ok = true,
            waypointId = wp.ID,
            spawnType = wp.SpawnType.ToString(),
            position = mapper.FromNativePoint(wp.Position),
            hullId,
            linkedWaypointIds = connectTargets.Count > 0 ? connectTargets.Select(t => t.ID).OrderBy(x => x).ToArray() : null,
            assignedJob = wp.AssignedJob?.Identifier.Value
        });
    }

    private static void HandleMove(
        int index,
        OpSpec spec,
        Submarine sub,
        CoordinateMapper mapper,
        List<HullBoundsEntry> hullEntries,
        HashSet<ushort> validHullIds,
        bool dryRun,
        List<object> results,
        List<IMcpUndoAction> undoActions,
        List<MapEntity> modified,
        ref int succeeded,
        ref int failed,
        ref bool stopped,
        bool stopOnError)
    {
        var wp = spec.WaypointId.HasValue ? SubEditorContext.FindWayPointById(sub, spec.WaypointId.Value) : null;
        if (wp is null || wp.Removed)
        {
            failed++;
            results.Add(new { index, op = "move", waypointId = spec.WaypointId, ok = false, error = $"Waypoint {spec.WaypointId} not found." });
            if (stopOnError) stopped = true;
            return;
        }

        if (spec.Position.HasValue == spec.Delta.HasValue)
        {
            failed++;
            results.Add(new { index, op = "move", waypointId = wp.ID, ok = false, error = "'move' requires exactly one of 'position' or 'delta'." });
            if (stopOnError) stopped = true;
            return;
        }

        var oldPos = wp.Position;
        var delta = spec.Delta ?? (mapper.ToNativeVector2(spec.Position!.Value) - oldPos);
        var targetPos = oldPos + delta;

        if (dryRun)
        {
            succeeded++;
            results.Add(new
            {
                index,
                op = "move",
                waypointId = wp.ID,
                ok = true,
                from = mapper.FromNativePoint(oldPos),
                to = mapper.FromNativePoint(targetPos)
            });
            return;
        }

        wp.Move(delta, ignoreContacts: true);
        wp.FindHull();
        wp.Stairs = wp.FindStairs();
        var actualDelta = wp.Position - oldPos;
        modified.Add(wp);

        var capturedWp = wp;
        var revert = -actualDelta;
        undoActions.Add(DelegateUndoAction.FromBool(
            $"Move waypoint #{capturedWp.ID} back",
            () =>
            {
                if (capturedWp.Removed) return false;
                capturedWp.Move(revert, ignoreContacts: true);
                capturedWp.FindHull();
                capturedWp.Stairs = capturedWp.FindStairs();
                return true;
            }));

        ushort? fallbackHull = wp.CurrentHull is { Removed: false } ch && validHullIds.Contains(ch.ID) ? ch.ID : null;
        var hullId = BaroGeometry.FindContainingHullId(wp.Position.X, wp.Position.Y, hullEntries, fallbackHull);
        succeeded++;
        results.Add(new
        {
            index,
            op = "move",
            waypointId = wp.ID,
            ok = true,
            from = mapper.FromNativePoint(oldPos),
            to = mapper.FromNativePoint(wp.Position),
            hullId
        });
    }

    private static void HandleUpdate(
        int index,
        OpSpec spec,
        Submarine sub,
        bool dryRun,
        List<object> results,
        List<IMcpUndoAction> undoActions,
        List<MapEntity> modified,
        ref int succeeded,
        ref int failed,
        ref bool stopped,
        bool stopOnError)
    {
        var wp = spec.WaypointId.HasValue ? SubEditorContext.FindWayPointById(sub, spec.WaypointId.Value) : null;
        if (wp is null || wp.Removed)
        {
            failed++;
            results.Add(new { index, op = "update", waypointId = spec.WaypointId, ok = false, error = $"Waypoint {spec.WaypointId} not found." });
            if (stopOnError) stopped = true;
            return;
        }

        JobPrefab? newJob = null;
        var hasJobChange = spec.AssignedJob is not null;
        if (hasJobChange && !TryResolveJob(spec.AssignedJob, out newJob, out var jobErr))
        {
            failed++;
            results.Add(new { index, op = "update", waypointId = wp.ID, ok = false, error = jobErr });
            if (stopOnError) stopped = true;
            return;
        }

        Gap? newGap = null;
        var hasGapChange = spec.ConnectedGapId.HasValue;
        if (hasGapChange && spec.ConnectedGapId!.Value != 0)
        {
            newGap = SubEditorContext.FindGapById(sub, spec.ConnectedGapId.Value);
            if (newGap is null || newGap.Removed)
            {
                failed++;
                results.Add(new { index, op = "update", waypointId = wp.ID, ok = false, error = $"Gap {spec.ConnectedGapId.Value} not found." });
                if (stopOnError) stopped = true;
                return;
            }
        }

        Ladder? newLadder = null;
        var hasLadderChange = spec.LadderItemId.HasValue;
        if (hasLadderChange && spec.LadderItemId!.Value != 0)
        {
            var lItem = SubEditorContext.FindItemById(sub, spec.LadderItemId.Value);
            if (lItem is null || lItem.Removed)
            {
                failed++;
                results.Add(new { index, op = "update", waypointId = wp.ID, ok = false, error = $"Ladder item {spec.LadderItemId.Value} not found." });
                if (stopOnError) stopped = true;
                return;
            }
            newLadder = lItem.GetComponent<Ladder>();
            if (newLadder is null)
            {
                failed++;
                results.Add(new { index, op = "update", waypointId = wp.ID, ok = false, error = $"Item {spec.LadderItemId.Value} has no Ladder component." });
                if (stopOnError) stopped = true;
                return;
            }
        }

        if (dryRun)
        {
            succeeded++;
            results.Add(new
            {
                index,
                op = "update",
                waypointId = wp.ID,
                ok = true,
                spawnType = (spec.SpawnType ?? wp.SpawnType).ToString(),
                assignedJob = hasJobChange ? newJob?.Identifier.Value : wp.AssignedJob?.Identifier.Value
            });
            return;
        }

        var oldSpawnType = wp.SpawnType;
        var oldJob = wp.AssignedJob;
        var oldIdCardDesc = wp.IdCardDesc;
        var oldIdCardTags = wp.IdCardTags?.ToArray();
        var oldTags = wp.Tags?.Select(t => t.Value).ToArray() ?? Array.Empty<string>();
        var oldGap = wp.ConnectedGap;
        var oldLadder = wp.Ladders;

        if (spec.SpawnType.HasValue) wp.SpawnType = spec.SpawnType.Value;
        if (hasJobChange) wp.AssignedJob = newJob;
        if (spec.IdCardDesc is not null) wp.IdCardDesc = spec.IdCardDesc;
        if (spec.IdCardTags is not null) wp.IdCardTags = spec.IdCardTags;
        if (spec.Tags is not null) SetWayPointTags(wp, spec.Tags);
        if (hasGapChange) wp.ConnectedGap = newGap;
        if (hasLadderChange) wp.Ladders = newLadder;

        modified.Add(wp);

        var capturedWp = wp;
        undoActions.Add(DelegateUndoAction.FromBool(
            $"Restore waypoint #{capturedWp.ID}",
            () =>
            {
                if (capturedWp.Removed) return false;
                capturedWp.SpawnType = oldSpawnType;
                capturedWp.AssignedJob = oldJob;
                capturedWp.IdCardDesc = oldIdCardDesc;
                capturedWp.IdCardTags = oldIdCardTags;
                SetWayPointTags(capturedWp, oldTags);
                capturedWp.ConnectedGap = oldGap;
                capturedWp.Ladders = oldLadder;
                return true;
            }));

        succeeded++;
        results.Add(new
        {
            index,
            op = "update",
            waypointId = wp.ID,
            ok = true,
            spawnType = wp.SpawnType.ToString(),
            assignedJob = wp.AssignedJob?.Identifier.Value,
            connectedGapId = wp.ConnectedGap?.ID,
            ladderItemId = wp.Ladders?.Item?.ID
        });
    }

    private static void HandleLinkChange(
        int index,
        OpSpec spec,
        Submarine sub,
        bool connect,
        bool dryRun,
        List<object> results,
        List<IMcpUndoAction> undoActions,
        ref int succeeded,
        ref int failed,
        ref bool stopped,
        bool stopOnError)
    {
        var opName = connect ? "connect" : "disconnect";
        if (!spec.FromId.HasValue || !spec.ToId.HasValue)
        {
            failed++;
            results.Add(new { index, op = opName, ok = false, error = $"'{opName}' requires 'fromId' and 'toId'." });
            if (stopOnError) stopped = true;
            return;
        }
        if (spec.FromId.Value == spec.ToId.Value)
        {
            failed++;
            results.Add(new { index, op = opName, ok = false, error = "Cannot connect/disconnect a waypoint to itself." });
            if (stopOnError) stopped = true;
            return;
        }

        var wpA = SubEditorContext.FindWayPointById(sub, spec.FromId.Value);
        if (wpA is null || wpA.Removed)
        {
            failed++;
            results.Add(new { index, op = opName, ok = false, error = $"Waypoint fromId={spec.FromId.Value} not found." });
            if (stopOnError) stopped = true;
            return;
        }

        var wpB = SubEditorContext.FindWayPointById(sub, spec.ToId.Value);
        if (wpB is null || wpB.Removed)
        {
            failed++;
            results.Add(new { index, op = opName, ok = false, error = $"Waypoint toId={spec.ToId.Value} not found." });
            if (stopOnError) stopped = true;
            return;
        }

        var alreadyLinked = wpA.linkedTo is not null && wpA.linkedTo.Contains(wpB);
        if (dryRun)
        {
            succeeded++;
            results.Add(new { index, op = opName, fromId = wpA.ID, toId = wpB.ID, alreadyLinked, ok = true });
            return;
        }

        if (connect)
        {
            wpA.ConnectTo(wpB);
            if (!alreadyLinked)
            {
                undoActions.Add(DelegateUndoAction.FromBool(
                    $"Disconnect waypoints #{wpA.ID} <-> #{wpB.ID}",
                    () =>
                    {
                        if (wpA.Removed || wpB.Removed) return false;
                        wpA.RemoveConnectionTo(wpB);
                        return true;
                    }));
            }
        }
        else
        {
            wpA.RemoveConnectionTo(wpB);
            if (alreadyLinked)
            {
                undoActions.Add(DelegateUndoAction.FromBool(
                    $"Reconnect waypoints #{wpA.ID} <-> #{wpB.ID}",
                    () =>
                    {
                        if (wpA.Removed || wpB.Removed) return false;
                        wpA.ConnectTo(wpB);
                        return true;
                    }));
            }
        }

        succeeded++;
        results.Add(new
        {
            index,
            op = opName,
            fromId = wpA.ID,
            toId = wpB.ID,
            changed = connect ? !alreadyLinked : alreadyLinked,
            ok = true
        });
    }

    private static void HandleDelete(
        int index,
        OpSpec spec,
        Submarine sub,
        bool dryRun,
        List<object> results,
        List<IMcpUndoAction> undoActions,
        ref int succeeded,
        ref int failed,
        ref bool stopped,
        bool stopOnError)
    {
        var wp = spec.WaypointId.HasValue ? SubEditorContext.FindWayPointById(sub, spec.WaypointId.Value) : null;
        if (wp is null || wp.Removed)
        {
            failed++;
            results.Add(new { index, op = "delete", waypointId = spec.WaypointId, ok = false, error = $"Waypoint {spec.WaypointId} not found." });
            if (stopOnError) stopped = true;
            return;
        }

        var neighbors = wp.linkedTo?.OfType<WayPoint>().Where(n => !n.Removed).ToList() ?? new List<WayPoint>();

        if (dryRun)
        {
            succeeded++;
            results.Add(new
            {
                index,
                op = "delete",
                waypointId = wp.ID,
                spawnType = wp.SpawnType.ToString(),
                ok = true
            });
            return;
        }

        var pos = wp.Position;
        var spawnType = wp.SpawnType;
        var job = wp.AssignedJob;
        var idCardDesc = wp.IdCardDesc;
        var idCardTags = wp.IdCardTags?.ToArray();
        var tags = wp.Tags?.Select(t => t.Value).ToArray() ?? Array.Empty<string>();
        var gap = wp.ConnectedGap;
        var ladder = wp.Ladders;
        var origId = wp.ID;

        for (var n = 0; n < neighbors.Count; n++)
        {
            wp.RemoveConnectionTo(neighbors[n]);
        }

        MapEntity.SelectedList?.Remove(wp);
        wp.Remove();

        undoActions.Add(DelegateUndoAction.FromBool(
            $"Restore deleted waypoint #{origId} ({spawnType})",
            () =>
            {
                var restored = CreateWayPoint(pos, spawnType, sub, gap is { Removed: false } ? gap : null);
                if (ladder is { Item.Removed: false }) restored.Ladders = ladder;
                restored.AssignedJob = job;
                restored.IdCardDesc = idCardDesc;
                restored.IdCardTags = idCardTags;
                SetWayPointTags(restored, tags);
                restored.Stairs = restored.FindStairs();
                restored.FindHull();
                for (var n = 0; n < neighbors.Count; n++)
                {
                    if (!neighbors[n].Removed) restored.ConnectTo(neighbors[n]);
                }
                return true;
            }));

        succeeded++;
        results.Add(new
        {
            index,
            op = "delete",
            waypointId = origId,
            unlinkedCount = neighbors.Count,
            ok = true
        });
    }

    private static void HandleGenerateAuto(
        int index,
        Submarine sub,
        bool dryRun,
        List<object> results,
        ref int succeeded,
        ref int failed,
        ref bool stopped,
        bool stopOnError)
    {
        if (dryRun)
        {
            succeeded++;
            results.Add(new { index, op = "generate_auto", ok = true });
            return;
        }

        try
        {
            var ok = WayPoint.GenerateSubWaypoints(sub);
            var total = 0;
            var entities = MapEntity.MapEntityList;
            if (entities is not null)
            {
                for (var i = 0; i < entities.Count; i++)
                {
                    if (entities[i] is WayPoint w && SubEditorContext.BelongsToSubmarine(w, sub)) total++;
                }
            }

            succeeded++;
            results.Add(new
            {
                index,
                op = "generate_auto",
                ok = true,
                generated = ok,
                totalWaypointsNow = total,
                undoSupported = false
            });
        }
        catch (Exception ex)
        {
            failed++;
            results.Add(new { index, op = "generate_auto", ok = false, error = $"GenerateSubWaypoints failed: {ex.Message}" });
            if (stopOnError) stopped = true;
        }
    }

    internal static WayPoint CreateWayPoint(Vector2 position, SpawnType spawnType, Submarine sub, Gap? gap = null)
    {
        if (spawnType == SpawnType.Path)
        {
            return new WayPoint(position, SpawnType.Path, sub, gap);
        }

        const int size = WayPoint.SpawnPointSize;
        const int half = size / 2;
        var rect = new Rectangle((int)MathF.Round(position.X - half), (int)MathF.Round(position.Y + half), size, size);
        return new WayPoint(rect, sub)
        {
            SpawnType = spawnType,
            ConnectedGap = gap
        };
    }

    internal static bool TryResolveJob(string? jobId, out JobPrefab? prefab, out string? error)
    {
        prefab = null;
        error = null;
        if (string.IsNullOrWhiteSpace(jobId))
        {
            return true;
        }

        var trimmed = jobId.Trim();
        if (JobPrefab.Prefabs.TryGet(trimmed.ToIdentifier(), out prefab) && prefab is not null)
        {
            return true;
        }

        var validJobs = JobPrefab.Prefabs
            .Where(j => j is not null)
            .Select(j => j.Identifier.Value)
            .OrderBy(v => v, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var shown = validJobs.Length > MaxJobHintCount
            ? $"{string.Join(", ", validJobs.Take(MaxJobHintCount))}, ... (+{validJobs.Length - MaxJobHintCount} more)"
            : string.Join(", ", validJobs);
        error = $"Unknown JobPrefab '{trimmed}'. Valid jobs: {shown}.";
        return false;
    }

    internal static void SetWayPointTags(WayPoint wp, IEnumerable<string> tags)
    {
        wp.tags.Clear();
        foreach (var t in tags)
        {
            if (!string.IsNullOrWhiteSpace(t))
            {
                wp.tags.Add(t.Trim().ToIdentifier());
            }
        }
    }

    private static bool TryParseOperations(JsonElement root, out List<OpSpec> ops, out string? error)
    {
        ops = new List<OpSpec>();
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

        ops = new List<OpSpec>(count);
        var generateAutoCount = 0;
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
                !JsonArgHelper.TryGetOptionalUShort(elem, "waypointId", out var waypointId, out error) ||
                !JsonArgHelper.TryGetOptionalUShort(elem, "fromId", out var fromId, out error) ||
                !JsonArgHelper.TryGetOptionalUShort(elem, "toId", out var toId, out error) ||
                !JsonArgHelper.TryGetOptionalUShort(elem, "connectedGapId", out var connectedGapId, out error) ||
                !JsonArgHelper.TryGetOptionalUShort(elem, "ladderItemId", out var ladderItemId, out error) ||
                !JsonArgHelper.TryGetUShortList(elem, "connectToIds", false, 0, 50, out var connectToIds, out error) ||
                !JsonArgHelper.TryGetString(elem, "spawnType", out var spawnTypeStr, out error) ||
                !JsonArgHelper.TryGetString(elem, "assignedJob", out var assignedJob, out error) ||
                !JsonArgHelper.TryGetString(elem, "idCardDesc", out var idCardDesc, out error) ||
                !TryParseOptionalStringArray(elem, "idCardTags", out var idCardTags, out error) ||
                !TryParseOptionalStringArray(elem, "tags", out var tags, out error) ||
                !SubSpawnStructureTool.TryParseOptionalVector2(elem, "position", out var position, out error) ||
                !SubSpawnStructureTool.TryParseOptionalVector2(elem, "delta", out var delta, out error))
            {
                error = $"operations[{idx}]: {error}";
                return false;
            }

            var op = opRaw?.Trim().ToLowerInvariant();
            if (op is not ("add" or "move" or "update" or "connect" or "disconnect" or "delete" or "generate_auto"))
            {
                error = $"operations[{idx}]: invalid op '{opRaw}'. Allowed: add, move, update, connect, disconnect, delete, generate_auto.";
                return false;
            }

            if (op == "generate_auto" && ++generateAutoCount > 1)
            {
                error = "Only one 'generate_auto' operation is allowed per call.";
                return false;
            }

            SpawnType? spawnType = null;
            if (!string.IsNullOrWhiteSpace(spawnTypeStr))
            {
                if (!Enum.TryParse<SpawnType>(spawnTypeStr.Trim(), ignoreCase: true, out var parsedSt))
                {
                    error = $"operations[{idx}]: invalid spawnType '{spawnTypeStr}'.";
                    return false;
                }
                spawnType = parsedSt;
            }

            ops.Add(new OpSpec(
                op,
                waypointId,
                fromId,
                toId,
                position,
                delta,
                spawnType,
                connectToIds,
                connectedGapId,
                ladderItemId,
                assignedJob,
                idCardDesc,
                idCardTags,
                tags));
            idx++;
        }

        return true;
    }

    internal static bool TryParseOptionalStringArray(JsonElement obj, string propName, out string[]? values, out string? error)
    {
        values = null;
        error = null;
        if (!obj.TryGetProperty(propName, out var prop) || prop.ValueKind == JsonValueKind.Null) return true;
        if (prop.ValueKind != JsonValueKind.Array)
        {
            error = $"'{propName}' must be an array of strings.";
            return false;
        }

        var list = new List<string>(prop.GetArrayLength());
        foreach (var el in prop.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.String)
            {
                error = $"Every element in '{propName}' must be a string.";
                return false;
            }
            list.Add(el.GetString() ?? string.Empty);
        }
        values = list.ToArray();
        return true;
    }

    private sealed record OpSpec(
        string Op,
        ushort? WaypointId,
        ushort? FromId,
        ushort? ToId,
        Vector2? Position,
        Vector2? Delta,
        SpawnType? SpawnType,
        List<ushort>? ConnectToIds,
        ushort? ConnectedGapId,
        ushort? LadderItemId,
        string? AssignedJob,
        string? IdCardDesc,
        string[]? IdCardTags,
        string[]? Tags);
}
