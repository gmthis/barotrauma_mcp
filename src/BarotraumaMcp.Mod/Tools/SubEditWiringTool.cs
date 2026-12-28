using System.Text.Json;
using System.Text.Json.Serialization;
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
/// Batch wiring editor for the Submarine Editor supporting connect, disconnect, and update_wire
/// operations with full pre-write validation, batch slot accounting, dryRun, stopOnError atomicity,
/// direct/manhattan/custom routing, orphan cleanup, and undo history.
/// </summary>
public sealed class SubEditWiringTool : IMcpTool
{
    private const int MinOps = 1;
    private const int MaxOps = 200;
    private const int MaxPinsInErrorHint = 20;

    private static readonly HashSet<string> AllowedTopArgs = new(StringComparer.Ordinal)
    {
        "dryRun",
        "stopOnError",
        "coordinateSpace",
        "operations"
    };

    private static readonly HashSet<string> AllowedOpArgs = new(StringComparer.Ordinal)
    {
        "action",
        "fromItemId",
        "fromPin",
        "toItemId",
        "toPin",
        "wireItemId",
        "wirePrefab",
        "hiddenInGame",
        "routing",
        "nodes",
        "nodeSpace",
        "allowDuplicate",
        "allowPowerSignalMismatch",
        "removeOrphanWire"
    };

    private static readonly string[] AllowedActions = ["connect", "disconnect", "update_wire"];
    private static readonly string[] AllowedRoutings = ["direct", "manhattan", "custom"];
    private static readonly string[] AllowedNodeSpaces = ["auto", "wire_local", "item"];

    private static readonly JsonElement Schema = DelegateMcpTool.ParseSchema(
        """
        {
          "type": "object",
          "properties": {
            "dryRun": { "type": "boolean", "description": "Validate only (default false)." },
            "stopOnError": { "type": "boolean", "description": "Atomic precheck: abort whole batch on first error (default false)." },
            "coordinateSpace": { "type": "string", "enum": ["default", "mapped", "native"] },
            "operations": {
              "type": "array",
              "minItems": 1,
              "maxItems": 200,
              "items": {
                "type": "object",
                "properties": {
                  "action": { "type": "string", "enum": ["connect", "disconnect", "update_wire"] },
                  "fromItemId": { "type": "integer", "minimum": 0, "maximum": 65535 },
                  "fromPin": { "type": "string" },
                  "toItemId": { "type": "integer", "minimum": 0, "maximum": 65535 },
                  "toPin": { "type": "string" },
                  "wireItemId": { "type": "integer", "minimum": 0, "maximum": 65535, "description": "Target wire ID (disconnect/update_wire)." },
                  "wirePrefab": { "type": "string", "description": "Default: redwire (power) / bluewire (signal)." },
                  "hiddenInGame": { "type": "boolean" },
                  "routing": { "type": "string", "enum": ["direct", "manhattan", "custom"], "description": "Default: manhattan." },
                  "nodes": {
                    "type": "array",
                    "items": {
                      "type": "object",
                      "properties": { "x": { "type": "number" }, "y": { "type": "number" } },
                      "required": ["x", "y"],
                      "additionalProperties": false
                    },
                    "description": "Custom waypoints when routing='custom'."
                  },
                  "nodeSpace": { "type": "string", "enum": ["auto", "wire_local", "item"], "description": "Custom node space (default auto)." },
                  "allowDuplicate": { "type": "boolean" },
                  "allowPowerSignalMismatch": { "type": "boolean" },
                  "removeOrphanWire": { "type": "boolean", "description": "Remove wire if no endpoints remain (default true)." }
                },
                "required": ["action"],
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

    public string Name => "sub_edit_wiring";
    public string Description => "Batch connect/disconnect/update submarine wires with validation, routing, dryRun, atomic stopOnError, and mcp_undo.";
    public JsonElement InputSchema => Schema;

    public SubEditWiringTool(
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
            !JsonArgHelper.ValidateAllowedProperties(argsObj, AllowedTopArgs, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "dryRun", false, out var dryRun, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "stopOnError", false, out var stopOnError, out err) ||
            !JsonArgHelper.TryGetCoordinateSpace(argsObj, out var coordinateSpace, out err))
        {
            return McpToolCallResult.Error(err ?? "Invalid arguments.");
        }

        if (!TryParseOperations(argsObj, out var operations, out err))
        {
            return McpToolCallResult.Error(err ?? "Invalid 'operations' parameter.");
        }

        var (response, error) = await _dispatcher.InvokeAsync(
            () => ExecuteOnMainThread(dryRun, stopOnError, operations, coordinateSpace),
            cancellationToken).ConfigureAwait(false);

        return error is not null
            ? McpToolCallResult.Error(error)
            : McpToolCallResult.Json(response!);
    }

    private (SubEditWiringResponse? Response, string? Error) ExecuteOnMainThread(
        bool dryRun,
        bool stopOnError,
        List<ParsedWireOp> operations,
        string coordinateSpace)
    {
        if (!SubEditorContext.TryGetEditableSubmarine(out var sub, out var guardError) || sub is null)
        {
            return (null, guardError ?? "Submarine Editor is not active.");
        }

        var config = _configProvider();
        var defaultHidden = config.DefaultHiddenInGame;
        var mapper = CoordinateMapperExtensions.FromConfig(config, coordinateSpace);

        // Single submarine scan; if stopOnError=true on a real run, simulate on a lightweight shallow clone first.
        var baseState = BuildVirtualState(sub);
        if (!dryRun && stopOnError)
        {
            var simState = baseState.CloneForSimulation();
            var precheckResults = RunPass(
                sub, operations, defaultHidden, mapper,
                simulateOnly: true, stopOnError: true, simState, undoActions: null,
                out var preSucceeded, out var preFailed, out _, out _, out _);

            if (preFailed > 0)
            {
                // Return only the failing operation(s) instead of echoing up to 199 dryRun-ok entries.
                var failedOnly = new List<WireOpResultDto>(preFailed);
                for (var i = 0; i < precheckResults.Count; i++)
                {
                    if (!precheckResults[i].Ok)
                    {
                        failedOnly.Add(precheckResults[i]);
                    }
                }

                return (new SubEditWiringResponse(
                    CoordinateSpace: mapper.EffectiveSpace,
                    DryRun: false,
                    AbortedDueToStopOnError: true,
                    UndoToken: null,
                    Summary: new WiringBatchSummaryDto(
                        operations.Count,
                        0,
                        preFailed,
                        Skipped: operations.Count - precheckResults.Count,
                        ValidatedBeforeAbort: preSucceeded),
                    Results: failedOnly), null);
            }
        }

        var undoActions = dryRun ? null : new List<IMcpUndoAction>(operations.Count);
        var results = RunPass(
            sub,
            operations,
            defaultHidden,
            mapper,
            simulateOnly: dryRun,
            stopOnError: stopOnError,
            baseState,
            undoActions,
            out var succeeded,
            out var failed,
            out var connectedCount,
            out var disconnectedCount,
            out var updatedCount);

        string? undoToken = null;
        if (!dryRun && undoActions is { Count: > 0 })
        {
            var descParts = new List<string>(3);
            if (connectedCount > 0) descParts.Add($"+{connectedCount} wire(s)");
            if (disconnectedCount > 0) descParts.Add($"-{disconnectedCount} wire(s)");
            if (updatedCount > 0) descParts.Add($"~{updatedCount} wire(s)");
            var desc = string.Join(", ", descParts);

            var entry = _undoManager.RecordBatch(sub, Name, desc, undoActions);
            undoToken = entry.UndoToken;
            _logInfo($"{Name}: {desc} (undo={undoToken}).");
        }

        var skipped = operations.Count - results.Count;
        return (new SubEditWiringResponse(
            CoordinateSpace: mapper.EffectiveSpace,
            DryRun: dryRun,
            AbortedDueToStopOnError: null,
            UndoToken: undoToken,
            Summary: new WiringBatchSummaryDto(
                operations.Count,
                succeeded,
                failed,
                Skipped: skipped > 0 ? skipped : null,
                ValidatedBeforeAbort: null),
            Results: results), null);
    }

    private static List<WireOpResultDto> RunPass(
        Submarine sub,
        List<ParsedWireOp> operations,
        bool defaultHiddenInGame,
        CoordinateMapper mapper,
        bool simulateOnly,
        bool stopOnError,
        WiringVirtualState state,
        List<IMcpUndoAction>? undoActions,
        out int succeeded,
        out int failed,
        out int connectedCount,
        out int disconnectedCount,
        out int updatedCount)
    {
        var results = new List<WireOpResultDto>(operations.Count);
        succeeded = 0;
        failed = 0;
        connectedCount = 0;
        disconnectedCount = 0;
        updatedCount = 0;

        for (var i = 0; i < operations.Count; i++)
        {
            var op = operations[i];
            WireOpResultDto result = op.Action switch
            {
                "connect" => HandleConnect(i, op, sub, defaultHiddenInGame, mapper, simulateOnly, state, undoActions, ref connectedCount),
                "disconnect" => HandleDisconnect(i, op, sub, simulateOnly, state, undoActions, ref disconnectedCount),
                "update_wire" => HandleUpdateWire(i, op, sub, mapper, simulateOnly, state, undoActions, ref updatedCount),
                _ => Fail(i, op.Action, $"Unsupported action '{op.Action}'.")
            };

            results.Add(result);
            if (result.Ok)
            {
                succeeded++;
            }
            else
            {
                failed++;
                if (stopOnError)
                {
                    break;
                }
            }
        }

        return results;
    }

    private static WireOpResultDto HandleConnect(
        int index,
        ParsedWireOp op,
        Submarine sub,
        bool defaultHiddenInGame,
        CoordinateMapper mapper,
        bool simulateOnly,
        WiringVirtualState state,
        List<IMcpUndoAction>? undoActions,
        ref int connectedCount)
    {
        if (!op.FromItemId.HasValue || string.IsNullOrWhiteSpace(op.FromPin) ||
            !op.ToItemId.HasValue || string.IsNullOrWhiteSpace(op.ToPin))
        {
            return Fail(index, op.Action, "Action 'connect' requires fromItemId, fromPin, toItemId, and toPin.");
        }

        if (!TryResolveConnection(state.ItemsById, op.FromItemId.Value, op.FromPin, out var fromItem, out var fromConn, out var err) ||
            fromItem is null || fromConn is null)
        {
            return Fail(index, op.Action, err!);
        }

        if (!TryResolveConnection(state.ItemsById, op.ToItemId.Value, op.ToPin, out var toItem, out var toConn, out err) ||
            toItem is null || toConn is null)
        {
            return Fail(index, op.Action, err!);
        }

        if (ReferenceEquals(fromConn, toConn))
        {
            return Fail(index, op.Action, $"Self-loop forbidden: cannot connect item {fromItem.ID} pin '{fromConn.Name}' to itself.");
        }

        if (!op.AllowPowerSignalMismatch && fromConn.IsPower != toConn.IsPower)
        {
            var fromKind = fromConn.IsPower ? "power" : "signal";
            var toKind = toConn.IsPower ? "power" : "signal";
            return Fail(index, op.Action,
                $"Power/signal mismatch: {fromItem.ID}.{fromConn.Name} ({fromKind}) vs {toItem.ID}.{toConn.Name} ({toKind}). Set allowPowerSignalMismatch=true to override.");
        }

        var fromSlotCount = state.GetSlotCount(fromConn);
        if (fromSlotCount >= fromConn.MaxWires)
        {
            return Fail(index, op.Action,
                $"Pin '{fromConn.Name}' on item {fromItem.ID} ({fromItem.Name}) is full ({fromSlotCount}/{fromConn.MaxWires}).");
        }

        var toSlotCount = state.GetSlotCount(toConn);
        if (toSlotCount >= toConn.MaxWires)
        {
            return Fail(index, op.Action,
                $"Pin '{toConn.Name}' on item {toItem.ID} ({toItem.Name}) is full ({toSlotCount}/{toConn.MaxWires}).");
        }

        var pairKey = MakePairKey(fromConn, toConn);
        if (!op.AllowDuplicate && state.GetPairCount(pairKey) > 0)
        {
            return Fail(index, op.Action,
                $"Wire already connects {fromItem.ID}.{fromConn.Name} and {toItem.ID}.{toConn.Name}. Set allowDuplicate=true to override.");
        }

        var wirePrefabId = string.IsNullOrWhiteSpace(op.WirePrefab)
            ? WireRouting.DefaultWirePrefabForConnection(fromConn.IsPower || toConn.IsPower)
            : op.WirePrefab.Trim();

        if (!TryResolveWirePrefab(wirePrefabId, out var wirePrefab, out err) || wirePrefab is null)
        {
            return Fail(index, op.Action, err!);
        }

        var wireSub = fromItem.Submarine ?? toItem.Submarine ?? sub;
        var hiddenSubPos = SubEditorContext.ToPoint2Dto(wireSub?.HiddenSubPosition ?? Vector2.Zero);
        var fromNodePos = WireRouting.ToWireLocal(
            SubEditorContext.ToPoint2Dto(Wire.RoundNode(fromItem.Position)),
            hiddenSubPos);
        var toNodePos = WireRouting.ToWireLocal(
            SubEditorContext.ToPoint2Dto(Wire.RoundNode(toItem.Position)),
            hiddenSubPos);

        IReadOnlyList<Point2Dto>? normalizedCustomNodes = op.Nodes;
        if (string.Equals(op.Routing, "custom", StringComparison.OrdinalIgnoreCase) && op.Nodes is not null)
        {
            normalizedCustomNodes = mapper.NormalizeCustomWireNodesToWireLocal(
                op.Nodes,
                hiddenSubPos,
                op.NodeSpace,
                SubEditorContext.ToPoint2Dto(fromItem.Position));
        }

        if (!WireRouting.TryComputeRoute(op.Routing, fromNodePos, toNodePos, normalizedCustomNodes, out var route, out err))
        {
            return Fail(index, op.Action, err!);
        }

        var hiddenInGame = op.HiddenInGame ?? defaultHiddenInGame;

        if (simulateOnly)
        {
            state.AddVirtualConnection(fromConn, toConn, pairKey);
            return new WireOpResultDto(
                Index: index,
                Action: op.Action,
                Ok: true,
                WireItemId: null,
                Detail: $"{fromItem.ID}.{fromConn.Name}->{toItem.ID}.{toConn.Name} ({wirePrefab.Identifier.Value}, {route.Count}n)",
                Error: null);
        }

        var createdWire = CreateAndConnectWire(sub, wirePrefab, fromConn, toConn, hiddenInGame, route, fromItem.Layer, out var createErr);
        if (createdWire is null)
        {
            return Fail(index, op.Action, createErr ?? "Failed to create and connect wire.");
        }

        state.RegisterLiveWire(createdWire, fromConn, toConn);
        connectedCount++;

        var createdWireItem = createdWire.Item;
        var createdWireId = createdWireItem.ID;
        var summary = $"Remove wire {createdWireId} ({fromItem.ID}.{fromConn.Name}->{toItem.ID}.{toConn.Name})";

        undoActions?.Add(new DelegateUndoAction(summary, () =>
        {
            if (createdWireItem.Removed)
            {
                return new UndoActionOutcome(true, $"Wire {createdWireId} already removed.");
            }
            var w = createdWireItem.GetComponent<Wire>();
            if (w is not null)
            {
                DisconnectWireInternal(w, removeOrphanWire: true);
            }
            else
            {
                createdWireItem.Remove();
            }
            return new UndoActionOutcome(true, $"Removed wire {createdWireId}.");
        }));

        return new WireOpResultDto(
            Index: index,
            Action: op.Action,
            Ok: true,
            WireItemId: createdWireId,
            Detail: null,
            Error: null);
    }

    private static WireOpResultDto HandleDisconnect(
        int index,
        ParsedWireOp op,
        Submarine sub,
        bool simulateOnly,
        WiringVirtualState state,
        List<IMcpUndoAction>? undoActions,
        ref int disconnectedCount)
    {
        VirtualWireEntry? targetEntry = null;

        if (op.WireItemId.HasValue)
        {
            if (!state.TryGetActiveWire(op.WireItemId.Value, out targetEntry) || targetEntry is null)
            {
                return Fail(index, op.Action, $"Wire item {op.WireItemId.Value} not found (or already disconnected in this batch).");
            }
        }
        else if (op.FromItemId.HasValue && !string.IsNullOrWhiteSpace(op.FromPin) &&
                 op.ToItemId.HasValue && !string.IsNullOrWhiteSpace(op.ToPin))
        {
            if (!TryResolveConnection(state.ItemsById, op.FromItemId.Value, op.FromPin, out _, out var fromConn, out var err) || fromConn is null)
            {
                return Fail(index, op.Action, err!);
            }
            if (!TryResolveConnection(state.ItemsById, op.ToItemId.Value, op.ToPin, out _, out var toConn, out err) || toConn is null)
            {
                return Fail(index, op.Action, err!);
            }

            if (!state.TryFindWireBetween(fromConn, toConn, out targetEntry) || targetEntry is null)
            {
                return Fail(index, op.Action,
                    $"No active wire connecting {fromConn.Item.ID}.{fromConn.Name} and {toConn.Item.ID}.{toConn.Name}.");
            }
        }
        else
        {
            return Fail(index, op.Action,
                "Action 'disconnect' requires wireItemId or (fromItemId, fromPin, toItemId, toPin).");
        }

        var wire = targetEntry.Wire;
        var wireId = wire.Item.ID;
        var removeOrphan = op.RemoveOrphanWire;

        if (simulateOnly)
        {
            state.MarkWireDisconnected(targetEntry, removeOrphan);
            return new WireOpResultDto(
                Index: index,
                Action: op.Action,
                Ok: true,
                WireItemId: wireId,
                Detail: null,
                Error: null);
        }

        var snapshot = CaptureWireSnapshot(wire);
        DisconnectWireInternal(wire, removeOrphan);
        state.MarkWireDisconnected(targetEntry, removeOrphan);
        disconnectedCount++;

        var capturedSub = sub;
        var capturedWire = wire;
        undoActions?.Add(new DelegateUndoAction(
            $"Restore disconnected wire {wireId} ({snapshot.WirePrefabId})",
            () => RestoreDisconnectedWire(capturedSub, capturedWire, snapshot, removeOrphan)));

        return new WireOpResultDto(
            Index: index,
            Action: op.Action,
            Ok: true,
            WireItemId: wireId,
            Detail: null,
            Error: null);
    }

    private static WireOpResultDto HandleUpdateWire(
        int index,
        ParsedWireOp op,
        Submarine sub,
        CoordinateMapper mapper,
        bool simulateOnly,
        WiringVirtualState state,
        List<IMcpUndoAction>? undoActions,
        ref int updatedCount)
    {
        if (!op.WireItemId.HasValue)
        {
            return Fail(index, op.Action, "Action 'update_wire' requires wireItemId.");
        }

        var hasHiddenChange = op.HiddenInGame.HasValue;
        var hasRouteChange = !string.IsNullOrWhiteSpace(op.Routing) || op.Nodes is not null;
        var hasPrefabChange = !string.IsNullOrWhiteSpace(op.WirePrefab);

        if (!hasHiddenChange && !hasRouteChange && !hasPrefabChange)
        {
            return Fail(index, op.Action,
                "Action 'update_wire' requires at least one of: hiddenInGame, routing, nodes, or wirePrefab.");
        }

        if (!state.TryGetActiveWire(op.WireItemId.Value, out var entry) || entry is null)
        {
            return Fail(index, op.Action, $"Wire item {op.WireItemId.Value} not found (or removed in this batch).");
        }

        var wire = entry.Wire;
        var wireId = wire.Item.ID;
        var currentPrefabId = wire.Item.Prefab?.Identifier.Value ?? "wire";

        ItemPrefab? targetPrefab = null;
        var prefabActuallyChanges = false;
        if (hasPrefabChange)
        {
            if (!TryResolveWirePrefab(op.WirePrefab!.Trim(), out targetPrefab, out var prefabErr) || targetPrefab is null)
            {
                return Fail(index, op.Action, prefabErr!);
            }

            prefabActuallyChanges = !string.Equals(targetPrefab.Identifier.Value, currentPrefabId, StringComparison.OrdinalIgnoreCase);
        }

        IReadOnlyList<Point2Dto>? newRoute = null;
        if (hasRouteChange)
        {
            var effectiveRouting = !string.IsNullOrWhiteSpace(op.Routing) ? op.Routing : "custom";
            Point2Dto fromPos;
            Point2Dto toPos;

            var wireSub = wire.Item.Submarine ?? entry.ConnA?.Item.Submarine ?? entry.ConnB?.Item.Submarine ?? sub;
            var hiddenSubPos = SubEditorContext.ToPoint2Dto(wireSub?.HiddenSubPosition ?? Vector2.Zero);
            IReadOnlyList<Point2Dto>? normalizedCustomNodes = op.Nodes;

            if (string.Equals(effectiveRouting, "custom", StringComparison.OrdinalIgnoreCase))
            {
                fromPos = default;
                toPos = default;
                if (op.Nodes is not null)
                {
                    var refItem = entry.ConnA?.Item ?? entry.ConnB?.Item;
                    Point2Dto? refPos = refItem is not null ? SubEditorContext.ToPoint2Dto(refItem.Position) : null;
                    normalizedCustomNodes = mapper.NormalizeCustomWireNodesToWireLocal(
                        op.Nodes,
                        hiddenSubPos,
                        op.NodeSpace,
                        refPos);
                }
            }
            else
            {
                if (entry.ConnA is null || entry.ConnB is null)
                {
                    return Fail(index, op.Action,
                        $"Cannot compute '{effectiveRouting}' route for wire {wireId} without two connected endpoints. Use routing='custom'.");
                }
                fromPos = WireRouting.ToWireLocal(
                    SubEditorContext.ToPoint2Dto(Wire.RoundNode(entry.ConnA.Item.Position)),
                    hiddenSubPos);
                toPos = WireRouting.ToWireLocal(
                    SubEditorContext.ToPoint2Dto(Wire.RoundNode(entry.ConnB.Item.Position)),
                    hiddenSubPos);
            }

            if (!WireRouting.TryComputeRoute(effectiveRouting, fromPos, toPos, normalizedCustomNodes, out newRoute, out var routeErr))
            {
                return Fail(index, op.Action, routeErr!);
            }
        }

        var newHidden = op.HiddenInGame ?? wire.HiddenInGame;

        if (simulateOnly)
        {
            return new WireOpResultDto(
                Index: index,
                Action: op.Action,
                Ok: true,
                WireItemId: wireId,
                Detail: null,
                Error: null);
        }

        // Case 1: Wire color/prefab changed -> recreate wire with new prefab preserving endpoints
        if (prefabActuallyChanges && targetPrefab is not null)
        {
            if (entry.ConnA is null || entry.ConnB is null)
            {
                return Fail(index, op.Action,
                    $"Cannot change wirePrefab of dangling wire {wireId} without two connected endpoints.");
            }

            var oldSnapshot = CaptureWireSnapshot(wire);
            var routeToApply = newRoute ?? oldSnapshot.Nodes;
            var connA = entry.ConnA;
            var connB = entry.ConnB;

            DisconnectWireInternal(wire, removeOrphanWire: true);
            state.MarkWireDisconnected(entry, removed: true);

            var replacement = CreateAndConnectWire(sub, targetPrefab, connA, connB, newHidden, routeToApply, oldSnapshot.Layer, out var replaceErr);
            if (replacement is null)
            {
                RestoreDisconnectedWire(sub, wire, oldSnapshot, wasRemoved: true);
                return Fail(index, op.Action, replaceErr ?? $"Failed to replace wire {wireId} with '{targetPrefab.Identifier.Value}'.");
            }

            state.RegisterLiveWire(replacement, connA, connB);
            updatedCount++;

            var newWireItem = replacement.Item;
            var newWireId = newWireItem.ID;
            var capturedSub = sub;
            undoActions?.Add(new DelegateUndoAction(
                $"Revert wire replacement {newWireId} -> {oldSnapshot.WirePrefabId}",
                () =>
                {
                    if (!newWireItem.Removed)
                    {
                        var w = newWireItem.GetComponent<Wire>();
                        if (w is not null) DisconnectWireInternal(w, removeOrphanWire: true);
                        else newWireItem.Remove();
                    }
                    return RestoreDisconnectedWire(capturedSub, wire, oldSnapshot, wasRemoved: true);
                }));

            return new WireOpResultDto(
                Index: index,
                Action: op.Action,
                Ok: true,
                WireItemId: newWireId,
                Detail: $"replaced:{wireId}",
                Error: null);
        }

        // Case 2: In-place update (hiddenInGame and/or nodes)
        var prevHidden = wire.HiddenInGame || wire.Item.HiddenInGame;
        var prevNodes = hasRouteChange ? SnapshotNodes(wire) : Array.Empty<Point2Dto>();

        if (hasHiddenChange)
        {
            wire.HiddenInGame = newHidden;
            wire.Item.HiddenInGame = newHidden;
        }
        if (newRoute is not null)
        {
            ApplyWireNodesAndEnableDrawing(wire, newRoute);
        }

        updatedCount++;
        var capturedWireItem = wire.Item;
        undoActions?.Add(new DelegateUndoAction(
            $"Restore wire {wireId} properties",
            () =>
            {
                if (capturedWireItem.Removed)
                {
                    return new UndoActionOutcome(false, string.Empty, $"Wire {wireId} was removed; cannot restore.");
                }
                var w = capturedWireItem.GetComponent<Wire>();
                if (w is null)
                {
                    return new UndoActionOutcome(false, string.Empty, $"Wire component missing on item {wireId}.");
                }
                w.HiddenInGame = prevHidden;
                capturedWireItem.HiddenInGame = prevHidden;
                if (newRoute is not null)
                {
                    ApplyWireNodesAndEnableDrawing(w, prevNodes);
                }
                return new UndoActionOutcome(true, $"Restored wire {wireId}.");
            }));

        return new WireOpResultDto(
            Index: index,
            Action: op.Action,
            Ok: true,
            WireItemId: wireId,
            Detail: null,
            Error: null);
    }

    private static Wire? CreateAndConnectWire(
        Submarine sub,
        ItemPrefab wirePrefab,
        Connection fromConn,
        Connection toConn,
        bool hiddenInGame,
        IReadOnlyList<Point2Dto> route,
        string? layer,
        out string? error)
    {
        error = null;
        var targetSub = fromConn.Item.Submarine ?? toConn.Item.Submarine ?? sub;
        var wireItem = new Item(wirePrefab, fromConn.Item.Position, targetSub);
        wireItem.Submarine = targetSub;
        if (!string.IsNullOrWhiteSpace(layer))
        {
            wireItem.Layer = layer;
        }

        var wire = wireItem.GetComponent<Wire>();
        if (wire is null)
        {
            wireItem.Remove();
            error = $"Prefab '{wirePrefab.Identifier.Value}' did not produce a Wire component.";
            return null;
        }

        var ok0 = wire.Connect(fromConn, 0, addNode: false, sendNetworkEvent: false);
        var ok1 = ok0 && wire.Connect(toConn, 1, addNode: false, sendNetworkEvent: false);

        if (!ok0 || !ok1)
        {
            DisconnectWireInternal(wire, removeOrphanWire: true);
            error = $"Barotrauma Wire.Connect failed between {fromConn.Item.ID}.{fromConn.Name} and {toConn.Item.ID}.{toConn.Name}.";
            return null;
        }

        fromConn.ConnectWire(wire);
        toConn.ConnectWire(wire);

        if (!fromConn.Wires.Contains(wire) || !toConn.Wires.Contains(wire))
        {
            DisconnectWireInternal(wire, removeOrphanWire: true);
            error = $"Connection.ConnectWire failed to attach wire {wireItem.ID}.";
            return null;
        }

        wire.HiddenInGame = hiddenInGame;
        wireItem.HiddenInGame = hiddenInGame;
        ApplyWireNodesAndEnableDrawing(wire, route);
        if (wireItem.body is not null)
        {
            wireItem.body.Enabled = false;
        }

        return wire;
    }

    private static void ApplyWireNodesAndEnableDrawing(Wire wire, IReadOnlyList<Point2Dto> nodes)
    {
        var vecs = new Vector2[nodes.Count];
        for (var i = 0; i < nodes.Count; i++)
        {
            vecs[i] = new Vector2(nodes[i].X, nodes[i].Y);
        }
        wire.SetNodes(vecs);
        wire.FixNodeEnds();
        wire.Hidden = false;
        wire.Drawable = nodes.Count > 0;
    }

    private static void DisconnectWireInternal(Wire wire, bool removeOrphanWire)
    {
        if (wire.Connections is not null)
        {
            Connection? c0 = wire.Connections.Length > 0 ? wire.Connections[0] : null;
            Connection? c1 = wire.Connections.Length > 1 ? wire.Connections[1] : null;
            if (c0 is not null)
            {
                c0.DisconnectWire(wire);
                wire.RemoveConnection(c0);
            }
            if (c1 is not null && !ReferenceEquals(c1, c0))
            {
                c1.DisconnectWire(wire);
                wire.RemoveConnection(c1);
            }
            for (var i = 2; i < wire.Connections.Length; i++)
            {
                if (wire.Connections[i] is { } extra)
                {
                    extra.DisconnectWire(wire);
                    wire.RemoveConnection(extra);
                }
            }
        }

        if (removeOrphanWire)
        {
            wire.ClearConnections(null);
            if (wire.Item is { Removed: false })
            {
                wire.Item.Remove();
            }
        }
    }

    private static UndoActionOutcome RestoreDisconnectedWire(
        Submarine sub,
        Wire originalWire,
        WireSnapshot snapshot,
        bool wasRemoved)
    {
        Connection? conn0 = null;
        Connection? conn1 = null;

        if (snapshot.End0 is { } e0 &&
            (!TryResolveConnectionDirect(sub, e0.ItemId, e0.PinName, out _, out conn0, out var err0) || conn0 is null))
        {
            return new UndoActionOutcome(false, string.Empty, $"Cannot restore wire endpoint 0: {err0}");
        }

        if (snapshot.End1 is { } e1 &&
            (!TryResolveConnectionDirect(sub, e1.ItemId, e1.PinName, out _, out conn1, out var err1) || conn1 is null))
        {
            return new UndoActionOutcome(false, string.Empty, $"Cannot restore wire endpoint 1: {err1}");
        }

        if (!wasRemoved && originalWire.Item is { Removed: false })
        {
            if (conn0 is not null)
            {
                originalWire.Connect(conn0, 0, addNode: false, sendNetworkEvent: false);
                conn0.ConnectWire(originalWire);
            }
            if (conn1 is not null)
            {
                originalWire.Connect(conn1, 1, addNode: false, sendNetworkEvent: false);
                conn1.ConnectWire(originalWire);
            }
            originalWire.HiddenInGame = snapshot.HiddenInGame;
            originalWire.Item.HiddenInGame = snapshot.HiddenInGame;
            originalWire.Locked = snapshot.Locked;
            if (snapshot.Nodes.Length > 0)
            {
                ApplyWireNodesAndEnableDrawing(originalWire, snapshot.Nodes);
            }
            return new UndoActionOutcome(true, $"Reconnected wire {originalWire.Item.ID}.");
        }

        if (!TryResolveWirePrefab(snapshot.WirePrefabId, out var prefab, out var prefabErr) || prefab is null)
        {
            return new UndoActionOutcome(false, string.Empty, prefabErr ?? $"Wire prefab '{snapshot.WirePrefabId}' not found.");
        }

        if (conn0 is not null && conn1 is not null)
        {
            var wireSub = conn0.Item.Submarine ?? conn1.Item.Submarine ?? sub;
            var hiddenSubPos = SubEditorContext.ToPoint2Dto(wireSub?.HiddenSubPosition ?? Vector2.Zero);
            var route = snapshot.Nodes.Length >= 2
                ? snapshot.Nodes
                : [
                    WireRouting.ToWireLocal(SubEditorContext.ToPoint2Dto(Wire.RoundNode(conn0.Item.Position)), hiddenSubPos),
                    WireRouting.ToWireLocal(SubEditorContext.ToPoint2Dto(Wire.RoundNode(conn1.Item.Position)), hiddenSubPos)
                ];

            var recreated = CreateAndConnectWire(sub, prefab, conn0, conn1, snapshot.HiddenInGame, route, snapshot.Layer, out var err);
            if (recreated is null)
            {
                return new UndoActionOutcome(false, string.Empty, err ?? "Failed to recreate wire.");
            }
            recreated.Locked = snapshot.Locked;
            return new UndoActionOutcome(true, $"Recreated wire {recreated.Item.ID} ({snapshot.WirePrefabId}).");
        }

        var anchorConn = conn0 ?? conn1;
        var spawnPos = anchorConn is not null
            ? anchorConn.Item.Position
            : (snapshot.Nodes.Length > 0 ? new Vector2(snapshot.Nodes[0].X, snapshot.Nodes[0].Y) : Vector2.Zero);

        var targetSub = anchorConn?.Item.Submarine ?? sub;
        var wireItem = new Item(prefab, spawnPos, targetSub);
        wireItem.Submarine = targetSub;
        if (!string.IsNullOrWhiteSpace(snapshot.Layer))
        {
            wireItem.Layer = snapshot.Layer;
        }

        var w = wireItem.GetComponent<Wire>();
        if (w is null)
        {
            wireItem.Remove();
            return new UndoActionOutcome(false, string.Empty, "Recreated item lacked a Wire component.");
        }

        if (anchorConn is not null)
        {
            w.Connect(anchorConn, 0, addNode: false, sendNetworkEvent: false);
            anchorConn.ConnectWire(w);
        }

        w.HiddenInGame = snapshot.HiddenInGame;
        wireItem.HiddenInGame = snapshot.HiddenInGame;
        w.Locked = snapshot.Locked;
        if (snapshot.Nodes.Length > 0)
        {
            ApplyWireNodesAndEnableDrawing(w, snapshot.Nodes);
        }
        return new UndoActionOutcome(true, $"Recreated wire {wireItem.ID}.");
    }

    private static WireSnapshot CaptureWireSnapshot(Wire wire)
    {
        WireEndpointSnapshot? end0 = null;
        WireEndpointSnapshot? end1 = null;

        if (wire.Connections is not null)
        {
            if (wire.Connections.Length > 0 && wire.Connections[0] is { Item: { Removed: false } i0 } c0)
            {
                end0 = new WireEndpointSnapshot(i0.ID, c0.Name ?? string.Empty);
            }
            if (wire.Connections.Length > 1 && wire.Connections[1] is { Item: { Removed: false } i1 } c1)
            {
                end1 = new WireEndpointSnapshot(i1.ID, c1.Name ?? string.Empty);
            }
        }

        return new WireSnapshot(
            WirePrefabId: wire.Item.Prefab?.Identifier.Value ?? "redwire",
            End0: end0,
            End1: end1,
            HiddenInGame: wire.HiddenInGame || wire.Item.HiddenInGame,
            Locked: wire.Locked,
            Layer: wire.Item.Layer,
            Nodes: SnapshotNodes(wire));
    }

    private static Point2Dto[] SnapshotNodes(Wire wire)
    {
        var nodes = wire.GetNodes();
        if (nodes is null || nodes.Count == 0)
        {
            return Array.Empty<Point2Dto>();
        }

        var arr = new Point2Dto[nodes.Count];
        for (var i = 0; i < nodes.Count; i++)
        {
            arr[i] = SubEditorContext.ToPoint2Dto(nodes[i]);
        }
        return arr;
    }

    private static bool TryResolveConnectionDirect(
        Submarine sub,
        ushort itemId,
        string pinName,
        out Item? item,
        out Connection? connection,
        out string? error)
    {
        item = SubEditorContext.FindItemById(sub, itemId);
        if (item is null || item.Removed)
        {
            connection = null;
            error = $"Item {itemId} not found on current submarine.";
            return false;
        }
        return TryResolvePinOnItem(item, pinName, out connection, out error);
    }

    private static bool TryResolveConnection(
        Dictionary<ushort, Item> itemsById,
        ushort itemId,
        string pinName,
        out Item? item,
        out Connection? connection,
        out string? error)
    {
        connection = null;
        if (!itemsById.TryGetValue(itemId, out item) || item.Removed)
        {
            error = $"Item {itemId} not found on current submarine.";
            return false;
        }
        return TryResolvePinOnItem(item, pinName, out connection, out error);
    }

    private static bool TryResolvePinOnItem(
        Item item,
        string pinName,
        out Connection? connection,
        out string? error)
    {
        connection = null;
        error = null;

        var panel = item.GetComponent<ConnectionPanel>();
        if (panel?.Connections is null)
        {
            error = $"Item {item.ID} ({item.Name}) has no ConnectionPanel.";
            return false;
        }

        Connection? ciMatch = null;
        for (var i = 0; i < panel.Connections.Count; i++)
        {
            var c = panel.Connections[i];
            if (c is null) continue;
            if (string.Equals(c.Name, pinName, StringComparison.Ordinal))
            {
                connection = c;
                return true;
            }
            if (ciMatch is null && string.Equals(c.Name, pinName, StringComparison.OrdinalIgnoreCase))
            {
                ciMatch = c;
            }
        }

        if (ciMatch is not null)
        {
            connection = ciMatch;
            return true;
        }

        var available = new List<string>(Math.Min(panel.Connections.Count, MaxPinsInErrorHint));
        var totalPins = 0;
        for (var i = 0; i < panel.Connections.Count; i++)
        {
            var c = panel.Connections[i];
            if (c is null || string.IsNullOrEmpty(c.Name)) continue;
            totalPins++;
            if (available.Count < MaxPinsInErrorHint)
            {
                available.Add(c.Name);
            }
        }

        var suffix = totalPins > MaxPinsInErrorHint ? $" (+{totalPins - MaxPinsInErrorHint} more)" : string.Empty;
        error = $"Pin '{pinName}' not found on item {item.ID} ({item.Name}). Available pins: {string.Join(", ", available)}{suffix}.";
        return false;
    }

    private static bool TryResolveWirePrefab(string prefabId, out ItemPrefab? prefab, out string? error)
    {
        error = null;
        if (!ItemPrefab.Prefabs.TryGet(prefabId, out prefab) || prefab is null)
        {
            prefab = ItemPrefab.Prefabs.Find(p =>
                string.Equals(p.Identifier.Value, prefabId, StringComparison.OrdinalIgnoreCase));
        }

        if (prefab is null)
        {
            error = $"Wire prefab '{prefabId}' not found. Common: redwire, bluewire, greenwire, orangewire, blackwire, brownwire.";
            return false;
        }

        if (!BaroPrefabCatalogCache.IsWirePrefab(prefab))
        {
            error = $"ItemPrefab '{prefab.Identifier.Value}' is not a wire.";
            prefab = null;
            return false;
        }

        return true;
    }

    private static WiringVirtualState BuildVirtualState(Submarine sub)
    {
        var entities = MapEntity.MapEntityList;
        var itemsById = new Dictionary<ushort, Item>(entities is not null ? entities.Count / 2 : 0);
        var state = new WiringVirtualState(itemsById);
        if (entities is null) return state;

        var seenWires = new HashSet<ushort>();
        for (var i = 0; i < entities.Count; i++)
        {
            if (entities[i] is not Item item || !SubEditorContext.BelongsToSubmarine(item, sub))
            {
                continue;
            }

            itemsById[item.ID] = item;
            var comps = item.Components;
            if (comps is null) continue;

            for (var c = 0; c < comps.Count; c++)
            {
                var comp = comps[c];
                if (comp is Wire wire)
                {
                    if (seenWires.Add(item.ID))
                    {
                        RegisterExistingWire(state, wire, sub);
                    }
                }
                else if (comp is ConnectionPanel { Connections: not null } panel)
                {
                    for (var p = 0; p < panel.Connections.Count; p++)
                    {
                        var conn = panel.Connections[p];
                        if (conn?.Wires is null) continue;
                        foreach (var w in conn.Wires)
                        {
                            if (w?.Item is { Removed: false } wi && seenWires.Add(wi.ID))
                            {
                                RegisterExistingWire(state, w, sub);
                            }
                        }
                    }
                }
            }
        }

        return state;
    }

    private static void RegisterExistingWire(WiringVirtualState state, Wire wire, Submarine sub)
    {
        Connection? connA = null;
        Connection? connB = null;

        if (wire.Connections is not null)
        {
            for (var i = 0; i < wire.Connections.Length; i++)
            {
                var c = wire.Connections[i];
                if (c?.Item is { Removed: false } ci && SubEditorContext.BelongsToSubmarine(ci, sub))
                {
                    if (connA is null) connA = c;
                    else if (connB is null) connB = c;
                }
            }
        }

        state.RegisterLiveWire(wire, connA, connB);
    }

    private static ConnectionPairKey MakePairKey(Connection a, Connection b)
    {
        var idCmp = a.Item.ID.CompareTo(b.Item.ID);
        if (idCmp < 0 || (idCmp == 0 && string.CompareOrdinal(a.Name, b.Name) <= 0))
        {
            return new ConnectionPairKey(a.Item.ID, a.Name ?? string.Empty, b.Item.ID, b.Name ?? string.Empty);
        }
        return new ConnectionPairKey(b.Item.ID, b.Name ?? string.Empty, a.Item.ID, a.Name ?? string.Empty);
    }

    private static WireOpResultDto Fail(int index, string action, string error) =>
        new(index, action, false, null, null, error);

    private static bool TryParseOperations(JsonElement argsObj, out List<ParsedWireOp> ops, out string? error)
    {
        ops = [];
        error = null;

        if (argsObj.ValueKind != JsonValueKind.Object || !argsObj.TryGetProperty("operations", out var opsProp) ||
            opsProp.ValueKind != JsonValueKind.Array)
        {
            error = "Missing required parameter 'operations' (must be a non-empty array).";
            return false;
        }

        var count = opsProp.GetArrayLength();
        if (count < MinOps || count > MaxOps)
        {
            error = $"Parameter 'operations' must contain between {MinOps} and {MaxOps} operation(s) (got {count}).";
            return false;
        }

        ops = new List<ParsedWireOp>(count);
        var idx = 0;
        foreach (var elem in opsProp.EnumerateArray())
        {
            if (elem.ValueKind != JsonValueKind.Object)
            {
                error = $"operations[{idx}] must be a JSON object.";
                return false;
            }

            if (!JsonArgHelper.ValidateAllowedProperties(elem, AllowedOpArgs, out error))
            {
                error = $"operations[{idx}]: {error}";
                return false;
            }

            if (!elem.TryGetProperty("action", out var actionProp) || actionProp.ValueKind != JsonValueKind.String)
            {
                error = $"operations[{idx}]: missing required string 'action' (connect, disconnect, update_wire).";
                return false;
            }

            if (!JsonArgHelper.TryGetEnumString(elem, "action", string.Empty, AllowedActions, out var action, out error))
            {
                error = $"operations[{idx}]: {error}";
                return false;
            }

            if (!JsonArgHelper.TryGetOptionalUShort(elem, "fromItemId", out var fromItemId, out error) ||
                !JsonArgHelper.TryGetString(elem, "fromPin", out var fromPin, out error) ||
                !JsonArgHelper.TryGetOptionalUShort(elem, "toItemId", out var toItemId, out error) ||
                !JsonArgHelper.TryGetString(elem, "toPin", out var toPin, out error) ||
                !JsonArgHelper.TryGetOptionalUShort(elem, "wireItemId", out var wireItemId, out error) ||
                !JsonArgHelper.TryGetString(elem, "wirePrefab", out var wirePrefab, out error) ||
                !JsonArgHelper.TryGetPoint2List(elem, "nodes", out var nodes, out error) ||
                !JsonArgHelper.TryGetBool(elem, "allowDuplicate", false, out var allowDuplicate, out error) ||
                !JsonArgHelper.TryGetBool(elem, "allowPowerSignalMismatch", false, out var allowMismatch, out error) ||
                !JsonArgHelper.TryGetBool(elem, "removeOrphanWire", true, out var removeOrphanWire, out error) ||
                !JsonArgHelper.TryGetOptionalBool(elem, "hiddenInGame", out var hiddenInGame, out error))
            {
                error = $"operations[{idx}]: {error}";
                return false;
            }

            string? routing = null;
            if (elem.TryGetProperty("routing", out var routingProp) && routingProp.ValueKind != JsonValueKind.Null)
            {
                if (!JsonArgHelper.TryGetEnumString(elem, "routing", string.Empty, AllowedRoutings, out var parsedRouting, out error))
                {
                    error = $"operations[{idx}]: {error}";
                    return false;
                }
                routing = parsedRouting;
            }

            string? nodeSpace = null;
            if (elem.TryGetProperty("nodeSpace", out var nodeSpaceProp) && nodeSpaceProp.ValueKind != JsonValueKind.Null)
            {
                if (!JsonArgHelper.TryGetEnumString(elem, "nodeSpace", string.Empty, AllowedNodeSpaces, out var parsedNodeSpace, out error))
                {
                    error = $"operations[{idx}]: {error}";
                    return false;
                }
                nodeSpace = parsedNodeSpace;
            }

            ops.Add(new ParsedWireOp(
                Action: action,
                FromItemId: fromItemId,
                FromPin: fromPin,
                ToItemId: toItemId,
                ToPin: toPin,
                WireItemId: wireItemId,
                WirePrefab: wirePrefab,
                HiddenInGame: hiddenInGame,
                Routing: routing,
                Nodes: nodes,
                NodeSpace: nodeSpace,
                AllowDuplicate: allowDuplicate,
                AllowPowerSignalMismatch: allowMismatch,
                RemoveOrphanWire: removeOrphanWire));

            idx++;
        }

        return true;
    }

    private readonly record struct ConnectionPairKey(ushort ItemA, string PinA, ushort ItemB, string PinB);

    private sealed class VirtualWireEntry
    {
        public Wire Wire { get; }
        public Connection? ConnA { get; set; }
        public Connection? ConnB { get; set; }
        public ConnectionPairKey? PairKey { get; set; }
        public bool Disconnected { get; set; }

        public VirtualWireEntry(Wire wire, Connection? connA, Connection? connB, ConnectionPairKey? pairKey)
        {
            Wire = wire;
            ConnA = connA;
            ConnB = connB;
            PairKey = pairKey;
        }
    }

    private sealed class WiringVirtualState
    {
        public Dictionary<ushort, Item> ItemsById { get; }
        private readonly Dictionary<Connection, int> _slotCounts;
        private readonly Dictionary<ConnectionPairKey, int> _pairCounts;
        private readonly Dictionary<ushort, VirtualWireEntry> _wiresById;
        private readonly Dictionary<ConnectionPairKey, List<VirtualWireEntry>> _wiresByPair;

        public WiringVirtualState(Dictionary<ushort, Item> itemsById)
        {
            ItemsById = itemsById;
            _slotCounts = new Dictionary<Connection, int>(ReferenceEqualityComparer.Instance);
            _pairCounts = new Dictionary<ConnectionPairKey, int>();
            _wiresById = new Dictionary<ushort, VirtualWireEntry>();
            _wiresByPair = new Dictionary<ConnectionPairKey, List<VirtualWireEntry>>();
        }

        private WiringVirtualState(
            Dictionary<ushort, Item> itemsById,
            Dictionary<Connection, int> slotCounts,
            Dictionary<ConnectionPairKey, int> pairCounts,
            Dictionary<ushort, VirtualWireEntry> wiresById,
            Dictionary<ConnectionPairKey, List<VirtualWireEntry>> wiresByPair)
        {
            ItemsById = itemsById;
            _slotCounts = slotCounts;
            _pairCounts = pairCounts;
            _wiresById = wiresById;
            _wiresByPair = wiresByPair;
        }

        public WiringVirtualState CloneForSimulation()
        {
            var itemsCopy = new Dictionary<ushort, Item>(ItemsById);
            var slotsCopy = new Dictionary<Connection, int>(_slotCounts, ReferenceEqualityComparer.Instance);
            var pairCountsCopy = new Dictionary<ConnectionPairKey, int>(_pairCounts);
            var wiresByIdCopy = new Dictionary<ushort, VirtualWireEntry>(_wiresById.Count);
            var wiresByPairCopy = new Dictionary<ConnectionPairKey, List<VirtualWireEntry>>(_wiresByPair.Count);

            foreach (var kv in _wiresById)
            {
                var orig = kv.Value;
                var entryCopy = new VirtualWireEntry(orig.Wire, orig.ConnA, orig.ConnB, orig.PairKey)
                {
                    Disconnected = orig.Disconnected
                };
                wiresByIdCopy[kv.Key] = entryCopy;
                if (!entryCopy.Disconnected && entryCopy.PairKey is { } pk)
                {
                    if (!wiresByPairCopy.TryGetValue(pk, out var bucket))
                    {
                        bucket = new List<VirtualWireEntry>(2);
                        wiresByPairCopy[pk] = bucket;
                    }
                    bucket.Add(entryCopy);
                }
            }

            return new WiringVirtualState(itemsCopy, slotsCopy, pairCountsCopy, wiresByIdCopy, wiresByPairCopy);
        }

        public int GetSlotCount(Connection conn) =>
            _slotCounts.TryGetValue(conn, out var c) ? c : 0;

        public int GetPairCount(ConnectionPairKey key) =>
            _pairCounts.TryGetValue(key, out var c) ? c : 0;

        public void RegisterLiveWire(Wire wire, Connection? connA, Connection? connB)
        {
            ConnectionPairKey? pairKey = connA is not null && connB is not null ? MakePairKey(connA, connB) : null;
            var entry = new VirtualWireEntry(wire, connA, connB, pairKey);
            _wiresById[wire.Item.ID] = entry;
            ItemsById[wire.Item.ID] = wire.Item;

            if (connA is not null) IncrementSlot(connA);
            if (connB is not null) IncrementSlot(connB);
            if (pairKey is { } pk)
            {
                IncrementPair(pk);
                if (!_wiresByPair.TryGetValue(pk, out var bucket))
                {
                    bucket = new List<VirtualWireEntry>(2);
                    _wiresByPair[pk] = bucket;
                }
                bucket.Add(entry);
            }
        }

        public void AddVirtualConnection(Connection connA, Connection connB, ConnectionPairKey pairKey)
        {
            IncrementSlot(connA);
            IncrementSlot(connB);
            IncrementPair(pairKey);
        }

        public bool TryGetActiveWire(ushort wireItemId, out VirtualWireEntry? entry)
        {
            if (_wiresById.TryGetValue(wireItemId, out entry) && !entry.Disconnected)
            {
                return true;
            }
            entry = null;
            return false;
        }

        public bool TryFindWireBetween(Connection connA, Connection connB, out VirtualWireEntry? match)
        {
            var targetKey = MakePairKey(connA, connB);
            match = null;
            if (!_wiresByPair.TryGetValue(targetKey, out var bucket) || bucket.Count == 0)
            {
                return false;
            }

            VirtualWireEntry? best = null;
            for (var i = 0; i < bucket.Count; i++)
            {
                var entry = bucket[i];
                if (entry.Disconnected) continue;
                if (best is null || entry.Wire.Item.ID < best.Wire.Item.ID)
                {
                    best = entry;
                }
            }

            match = best;
            return match is not null;
        }

        public void MarkWireDisconnected(VirtualWireEntry entry, bool removed)
        {
            if (entry.ConnA is not null) DecrementSlot(entry.ConnA);
            if (entry.ConnB is not null) DecrementSlot(entry.ConnB);
            if (entry.PairKey is { } pk)
            {
                DecrementPair(pk);
                if (_wiresByPair.TryGetValue(pk, out var bucket))
                {
                    bucket.Remove(entry);
                }
            }

            entry.ConnA = null;
            entry.ConnB = null;
            entry.PairKey = null;
            entry.Disconnected = true;
            if (removed)
            {
                ItemsById.Remove(entry.Wire.Item.ID);
            }
        }

        private void IncrementSlot(Connection c) => _slotCounts[c] = GetSlotCount(c) + 1;
        private void DecrementSlot(Connection c) => _slotCounts[c] = Math.Max(0, GetSlotCount(c) - 1);
        private void IncrementPair(ConnectionPairKey k) => _pairCounts[k] = GetPairCount(k) + 1;
        private void DecrementPair(ConnectionPairKey k) => _pairCounts[k] = Math.Max(0, GetPairCount(k) - 1);
    }

    private readonly record struct WireEndpointSnapshot(ushort ItemId, string PinName);

    private sealed record WireSnapshot(
        string WirePrefabId,
        WireEndpointSnapshot? End0,
        WireEndpointSnapshot? End1,
        bool HiddenInGame,
        bool Locked,
        string? Layer,
        Point2Dto[] Nodes);

    private sealed record ParsedWireOp(
        string Action,
        ushort? FromItemId,
        string? FromPin,
        ushort? ToItemId,
        string? ToPin,
        ushort? WireItemId,
        string? WirePrefab,
        bool? HiddenInGame,
        string? Routing,
        List<Point2Dto>? Nodes,
        string? NodeSpace,
        bool AllowDuplicate,
        bool AllowPowerSignalMismatch,
        bool RemoveOrphanWire);

    private sealed record WiringBatchSummaryDto(
        [property: JsonPropertyName("requested")] int Requested,
        [property: JsonPropertyName("succeeded")] int Succeeded,
        [property: JsonPropertyName("failed")] int Failed,
        [property: JsonPropertyName("skipped")] int? Skipped,
        [property: JsonPropertyName("validatedBeforeAbort")] int? ValidatedBeforeAbort);

    private sealed record WireOpResultDto(
        [property: JsonPropertyName("index")] int Index,
        [property: JsonPropertyName("action")] string Action,
        [property: JsonPropertyName("ok")] bool Ok,
        [property: JsonPropertyName("wireItemId")] ushort? WireItemId,
        [property: JsonPropertyName("detail")] string? Detail,
        [property: JsonPropertyName("error")] string? Error);

    private sealed record SubEditWiringResponse(
        [property: JsonPropertyName("coordinateSpace")] string CoordinateSpace,
        [property: JsonPropertyName("dryRun")] bool DryRun,
        [property: JsonPropertyName("abortedDueToStopOnError")] bool? AbortedDueToStopOnError,
        [property: JsonPropertyName("undoToken")] string? UndoToken,
        [property: JsonPropertyName("summary")] WiringBatchSummaryDto Summary,
        [property: JsonPropertyName("results")] IReadOnlyList<WireOpResultDto> Results);
}
