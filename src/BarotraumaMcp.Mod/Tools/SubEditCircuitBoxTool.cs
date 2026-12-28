using System.Text.Json;
using Barotrauma;
using Barotrauma.Items.Components;
using BarotraumaMcp.Core.Dispatch;
using BarotraumaMcp.Core.Protocol;
using BarotraumaMcp.Core.Submarine;
using BarotraumaMcp.Core.Tools;
using BarotraumaMcp.Core.Undo;
using BarotraumaMcp.Mod.Editor;
using BarotraumaMcp.Mod.Undo;
using Microsoft.Xna.Framework;

namespace BarotraumaMcp.Mod.Tools;

/// <summary>
/// Batch-edits a CircuitBox's internal components, wires, labels, and IO pin label overrides
/// with full validation, dryRun support, tempId chaining, and McpUndoManager rollback.
/// </summary>
public sealed class SubEditCircuitBoxTool : IMcpTool
{
    private const int MaxOperationsPerCall = 200;
    private const int MaxErrorCandidates = 20;

    private static readonly HashSet<string> AllowedTopLevelArgs = new(StringComparer.Ordinal)
    {
        "itemId",
        "dryRun",
        "stopOnError",
        "operations"
    };

    private static readonly HashSet<string> AllowedOpArgs = new(StringComparer.Ordinal)
    {
        "action",
        "prefabId",
        "position",
        "delta",
        "tempId",
        "componentId",
        "ioNode",
        "from",
        "to",
        "wireId",
        "wirePrefab",
        "allowDuplicate",
        "labelId",
        "header",
        "body",
        "color",
        "pin",
        "label"
    };

    private static readonly HashSet<string> AllowedEndpointArgs = new(StringComparer.Ordinal)
    {
        "nodeType",
        "componentId",
        "tempId",
        "pin"
    };

    private static readonly string[] AllowedActions =
    [
        "add_component",
        "remove_component",
        "move_component",
        "connect",
        "disconnect",
        "add_label",
        "remove_label",
        "rename_io_pin"
    ];

    private static readonly string[] AllowedNodeTypes = ["input", "output", "component"];
    private static readonly string[] AllowedIoNodes = ["input", "output"];

    private static readonly JsonElement Schema = DelegateMcpTool.ParseSchema(
        """
        {
          "type": "object",
          "properties": {
            "itemId": { "type": "integer", "minimum": 0, "maximum": 65535, "description": "CircuitBox Item ID." },
            "dryRun": { "type": "boolean", "description": "Validate only (default false)." },
            "stopOnError": { "type": "boolean", "description": "Stop on first error (default false)." },
            "operations": {
              "type": "array",
              "minItems": 1,
              "maxItems": 200,
              "items": {
                "type": "object",
                "properties": {
                  "action": {
                    "type": "string",
                    "enum": ["add_component", "remove_component", "move_component", "connect", "disconnect", "add_label", "remove_label", "rename_io_pin"]
                  },
                  "prefabId": { "type": "string", "description": "Prefab ID for add_component." },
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
                  "tempId": { "type": "string", "description": "Alias for add_component usable later in this batch." },
                  "componentId": { "type": "integer", "minimum": 0, "maximum": 65535 },
                  "ioNode": { "type": "string", "enum": ["input", "output"] },
                  "from": {
                    "type": "object",
                    "properties": {
                      "nodeType": { "type": "string", "enum": ["input", "output", "component"] },
                      "componentId": { "type": "integer", "minimum": 0, "maximum": 65535 },
                      "tempId": { "type": "string" },
                      "pin": { "type": "string" }
                    },
                    "required": ["nodeType", "pin"],
                    "additionalProperties": false
                  },
                  "to": {
                    "type": "object",
                    "properties": {
                      "nodeType": { "type": "string", "enum": ["input", "output", "component"] },
                      "componentId": { "type": "integer", "minimum": 0, "maximum": 65535 },
                      "tempId": { "type": "string" },
                      "pin": { "type": "string" }
                    },
                    "required": ["nodeType", "pin"],
                    "additionalProperties": false
                  },
                  "wireId": { "type": "integer", "minimum": 0, "maximum": 65535 },
                  "wirePrefab": { "type": "string", "description": "Wire prefab for connect (default bluewire)." },
                  "allowDuplicate": { "type": "boolean" },
                  "labelId": { "type": "integer", "minimum": 0, "maximum": 65535 },
                  "header": { "type": "string" },
                  "body": { "type": "string" },
                  "color": { "type": "string", "description": "RGBA or #HEX color for add_label." },
                  "pin": { "type": "string", "description": "IO pin name for rename_io_pin." },
                  "label": { "type": "string", "description": "Custom IO label (empty clears)." }
                },
                "required": ["action"],
                "additionalProperties": false
              }
            }
          },
          "required": ["itemId", "operations"],
          "additionalProperties": false
        }
        """);

    private readonly IMainThreadDispatcher _dispatcher;
    private readonly McpUndoManager _undoManager;
    private readonly Action<string> _logInfo;

    public string Name => "sub_edit_circuitbox";
    public string Description => "Batch-edit CircuitBox internal components, wires, labels, and IO pin labels with tempId chaining, dryRun, and mcp_undo.";
    public JsonElement InputSchema => Schema;

    public SubEditCircuitBoxTool(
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
            !JsonArgHelper.TryGetInt(argsObj, "itemId", -1, 0, ushort.MaxValue, out var rawItemId, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "dryRun", false, out var dryRun, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "stopOnError", false, out var stopOnError, out err))
        {
            return McpToolCallResult.Error(err ?? "Invalid arguments.");
        }

        if (rawItemId < 0)
        {
            return McpToolCallResult.Error("Missing required parameter 'itemId'.");
        }

        if (!TryParseOperations(argsObj, out var ops, out err))
        {
            return McpToolCallResult.Error(err ?? "Invalid 'operations' parameter.");
        }

        var itemId = (ushort)rawItemId;
        var (payload, error) = await _dispatcher.InvokeAsync(
            () => ExecuteOnMainThread(itemId, ops, dryRun, stopOnError),
            cancellationToken).ConfigureAwait(false);

        return error is not null
            ? McpToolCallResult.Error(error)
            : McpToolCallResult.Json(payload!);
    }

    private (object? Payload, string? Error) ExecuteOnMainThread(
        ushort itemId,
        List<ParsedOp> ops,
        bool dryRun,
        bool stopOnError)
    {
        if (!SubEditorContext.TryGetEditableSubmarine(out var sub, out var guardError) || sub is null)
        {
            return (null, guardError ?? "Submarine Editor is not active.");
        }

        var targetItem = SubEditorContext.FindItemById(sub, itemId);
        if (targetItem is null || targetItem.Removed)
        {
            return (null, $"Item {itemId} was not found on submarine '{sub.Info?.Name ?? "Unnamed"}'.");
        }

        var box = targetItem.GetComponent<CircuitBox>();
        if (box is null)
        {
            return (null, $"Item {itemId} ('{targetItem.Name}') does not have a CircuitBox component.");
        }

        if (box.Locked)
        {
            return (null, $"CircuitBox item {itemId} is locked. Unlock it first using sub_set_item_properties (Locked=false).");
        }

        var state = new CircuitBoxBatchState(box);
        var results = new List<object>(ops.Count);
        var undoActions = new List<IMcpUndoAction>();
        var reportedPinPrefabs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var succeeded = 0;
        var failed = 0;
        var skipped = 0;

        for (var i = 0; i < ops.Count; i++)
        {
            var op = ops[i];
            var (ok, detail, error) = ExecuteSingleOp(
                box,
                state,
                op,
                dryRun,
                reportedPinPrefabs,
                undoActions);

            if (ok)
            {
                succeeded++;
                results.Add(new
                {
                    index = i,
                    action = op.Action,
                    ok = true,
                    detail
                });
            }
            else
            {
                failed++;
                results.Add(new
                {
                    index = i,
                    action = op.Action,
                    ok = false,
                    error
                });

                if (stopOnError)
                {
                    skipped = ops.Count - (i + 1);
                    break;
                }
            }
        }

        string? undoToken = null;
        if (!dryRun && undoActions.Count > 0)
        {
            var entry = _undoManager.RecordBatch(
                sub,
                Name,
                $"Edit CircuitBox #{itemId} ({succeeded} op(s))",
                undoActions);
            undoToken = entry.UndoToken;
            _logInfo($"sub_edit_circuitbox: box #{itemId} applied {succeeded} op(s), {failed} failed, {skipped} skipped (undo={undoToken}).");
        }

        return (new
        {
            itemId,
            dryRun,
            totalOperations = ops.Count,
            succeeded,
            failed,
            skipped = skipped > 0 ? (int?)skipped : null,
            undoToken,
            results
        }, null);
    }

    private static (bool Ok, object? Detail, string? Error) ExecuteSingleOp(
        CircuitBox box,
        CircuitBoxBatchState state,
        ParsedOp op,
        bool dryRun,
        HashSet<string> reportedPinPrefabs,
        List<IMcpUndoAction> undoActions)
    {
        return op.Action switch
        {
            "add_component" => ExecAddComponent(box, state, op, dryRun, reportedPinPrefabs, undoActions),
            "remove_component" => ExecRemoveComponent(box, state, op, dryRun, undoActions),
            "move_component" => ExecMoveComponent(box, state, op, dryRun, undoActions),
            "connect" => ExecConnect(box, state, op, dryRun, undoActions),
            "disconnect" => ExecDisconnect(box, state, op, dryRun, undoActions),
            "add_label" => ExecAddLabel(box, state, op, dryRun, undoActions),
            "remove_label" => ExecRemoveLabel(box, state, op, dryRun, undoActions),
            "rename_io_pin" => ExecRenameIoPin(box, op, dryRun, undoActions),
            _ => (false, null, $"Unsupported action '{op.Action}'.")
        };
    }

    private static (bool Ok, object? Detail, string? Error) ExecAddComponent(
        CircuitBox box,
        CircuitBoxBatchState state,
        ParsedOp op,
        bool dryRun,
        HashSet<string> reportedPinPrefabs,
        List<IMcpUndoAction> undoActions)
    {
        if (string.IsNullOrWhiteSpace(op.PrefabId))
        {
            return (false, null, "add_component requires 'prefabId'.");
        }

        if (!ItemPrefab.Prefabs.TryGet(op.PrefabId.ToIdentifier(), out var prefab) || prefab is null)
        {
            return (false, null, $"ItemPrefab '{op.PrefabId}' was not found.");
        }

        if (box.IsFull)
        {
            return (false, null, "CircuitBox component inventory is full.");
        }

        var pos = op.Position ?? Vector2.Zero;

        if (dryRun)
        {
            if (!string.IsNullOrWhiteSpace(op.TempId))
            {
                state.DryRunTempPrefabs[op.TempId] = prefab;
            }

            return (true, new
            {
                prefabId = prefab.Identifier.Value,
                tempId = op.TempId,
                position = SubEditorContext.ToPoint2Dto(pos)
            }, null);
        }

        var freeId = ICircuitBoxIdentifiable.FindFreeID(box.Components);
        if (freeId == ICircuitBoxIdentifiable.NullComponentID)
        {
            return (false, null, "No free CircuitBox component IDs available.");
        }

        if (!ItemPrefab.Prefabs.TryGet(Tags.FPGACircuit, out var usedResource) || usedResource is null)
        {
            usedResource = prefab;
        }

        Item? spawnedBacking = null;
        var added = box.AddComponentInternal(
            freeId,
            prefab,
            usedResource,
            pos,
            null,
            item => spawnedBacking = item);

        if (!added)
        {
            return (false, null, $"CircuitBox.AddComponentInternal failed for '{prefab.Identifier.Value}'.");
        }

        CircuitBoxComponent? created = null;
        for (var i = box.Components.Count - 1; i >= 0; i--)
        {
            if (box.Components[i].ID == freeId)
            {
                created = box.Components[i];
                break;
            }
        }

        if (created is null)
        {
            return (false, null, $"Component '{prefab.Identifier.Value}' did not appear after creation.");
        }

        state.RegisterComponent(created);
        if (!string.IsNullOrWhiteSpace(op.TempId))
        {
            state.TempIdToComponentId[op.TempId] = created.ID;
        }

        var createdId = created.ID;
        undoActions.Add(DelegateUndoAction.FromBool(
            $"Remove CircuitBox component #{createdId} ({prefab.Identifier.Value})",
            () =>
            {
                if (box.Item is { Removed: false } && box.Components.Any(c => c.ID == createdId))
                {
                    box.RemoveComponentInternal([createdId]);
                    return true;
                }
                return false;
            }));

        object[]? pins = null;
        if (reportedPinPrefabs.Add(prefab.Identifier.Value))
        {
            pins = created.Connectors.Select(c => (object)new { name = c.Name, isOutput = c.IsOutput ? (bool?)true : null }).ToArray();
        }

        return (true, new
        {
            componentId = created.ID,
            backingItemId = spawnedBacking is { Removed: false } ? (ushort?)spawnedBacking.ID : created.Item?.ID,
            prefabId = prefab.Identifier.Value,
            tempId = op.TempId,
            position = SubEditorContext.ToPoint2Dto(created.Position),
            pins
        }, null);
    }

    private static (bool Ok, object? Detail, string? Error) ExecRemoveComponent(
        CircuitBox box,
        CircuitBoxBatchState state,
        ParsedOp op,
        bool dryRun,
        List<IMcpUndoAction> undoActions)
    {
        if (op.ComponentId is null)
        {
            return (false, null, "remove_component requires 'componentId'.");
        }

        if (!state.ComponentsById.TryGetValue(op.ComponentId.Value, out var comp))
        {
            return (false, null, $"Component #{op.ComponentId.Value} not found. Available: [{FormatCappedIds(state.ComponentsById.Keys)}].");
        }

        if (dryRun)
        {
            return (true, new
            {
                componentId = comp.ID,
                prefabId = comp.Item?.Prefab?.Identifier.Value ?? string.Empty
            }, null);
        }

        var snapId = comp.ID;
        var snapPrefab = comp.Item?.Prefab;
        var snapUsedResource = comp.UsedResource ?? snapPrefab;
        var snapPos = comp.Position;
        var attachedWires = new List<WireSnapshot>();
        var attachedWireIds = new List<ushort>();
        for (var i = 0; i < box.Wires.Count; i++)
        {
            var w = box.Wires[i];
            if ((w.From is CircuitBoxNodeConnection fnc && fnc.Component.ID == snapId) ||
                (w.To is CircuitBoxNodeConnection tnc && tnc.Component.ID == snapId))
            {
                attachedWires.Add(new WireSnapshot(
                    CircuitBoxConnectorIdentifier.FromConnection(w.From),
                    CircuitBoxConnectorIdentifier.FromConnection(w.To),
                    w.UsedItemPrefab ?? CircuitBoxWire.DefaultWirePrefab));
                attachedWireIds.Add(w.ID);
            }
        }

        box.RemoveComponentInternal([snapId]);
        state.UnregisterComponent(snapId, attachedWireIds);

        if (snapPrefab is not null && snapUsedResource is not null)
        {
            undoActions.Add(DelegateUndoAction.FromBool(
                $"Restore CircuitBox component #{snapId} ({snapPrefab.Identifier.Value})",
                () =>
                {
                    if (box.Item is { Removed: true }) return false;
                    if (!box.AddComponentInternal(snapId, snapPrefab, snapUsedResource, snapPos, null, null))
                    {
                        return false;
                    }

                    foreach (var ws in attachedWires)
                    {
                        if (ws.From.FindConnection(box).TryUnwrap(out var fromConn) &&
                            ws.To.FindConnection(box).TryUnwrap(out var toConn))
                        {
                            box.Connect(fromConn, toConn, _ => { }, ws.WirePrefab);
                        }
                    }

                    return true;
                }));
        }

        return (true, new
        {
            removedComponentId = snapId,
            removedAttachedWires = attachedWires.Count
        }, null);
    }

    private static (bool Ok, object? Detail, string? Error) ExecMoveComponent(
        CircuitBox box,
        CircuitBoxBatchState state,
        ParsedOp op,
        bool dryRun,
        List<IMcpUndoAction> undoActions)
    {
        if (op.Delta is null && op.Position is null)
        {
            return (false, null, "move_component requires 'delta' or 'position'.");
        }

        if (!string.IsNullOrWhiteSpace(op.IoNode))
        {
            var ioType = string.Equals(op.IoNode, "input", StringComparison.OrdinalIgnoreCase)
                ? CircuitBoxInputOutputNode.Type.Input
                : CircuitBoxInputOutputNode.Type.Output;
            var ioNode = box.InputOutputNodes.FirstOrDefault(n => n.NodeType == ioType);
            if (ioNode is null)
            {
                return (false, null, $"IO node '{op.IoNode}' not found.");
            }

            var oldPos = ioNode.Position;
            var moveDelta = op.Delta ?? (op.Position!.Value - oldPos);
            var newPos = oldPos + moveDelta;

            if (dryRun)
            {
                return (true, new
                {
                    ioNode = op.IoNode,
                    from = SubEditorContext.ToPoint2Dto(oldPos),
                    to = SubEditorContext.ToPoint2Dto(newPos)
                }, null);
            }

            box.MoveNodesInternal(Array.Empty<ushort>(), [ioType], Array.Empty<ushort>(), moveDelta);
            undoActions.Add(DelegateUndoAction.FromBool(
                $"Move CircuitBox {op.IoNode} node back",
                () =>
                {
                    if (box.Item is { Removed: true }) return false;
                    box.MoveNodesInternal(Array.Empty<ushort>(), [ioType], Array.Empty<ushort>(), -moveDelta);
                    return true;
                }));

            return (true, new
            {
                ioNode = op.IoNode,
                to = SubEditorContext.ToPoint2Dto(ioNode.Position)
            }, null);
        }

        ushort? resolvedId = op.ComponentId;
        if (resolvedId is null && !string.IsNullOrWhiteSpace(op.TempId))
        {
            if (state.TempIdToComponentId.TryGetValue(op.TempId, out var mapped))
            {
                resolvedId = mapped;
            }
            else if (dryRun && state.DryRunTempPrefabs.ContainsKey(op.TempId))
            {
                return (true, new { tempId = op.TempId }, null);
            }
            else
            {
                return (false, null, $"Unknown tempId '{op.TempId}'.");
            }
        }

        if (resolvedId is null)
        {
            return (false, null, "move_component requires 'componentId', 'tempId', or 'ioNode'.");
        }

        if (!state.ComponentsById.TryGetValue(resolvedId.Value, out var comp))
        {
            return (false, null, $"Component #{resolvedId.Value} not found.");
        }

        var origPos = comp.Position;
        var delta = op.Delta ?? (op.Position!.Value - origPos);
        var targetPos = origPos + delta;

        if (dryRun)
        {
            return (true, new
            {
                componentId = comp.ID,
                from = SubEditorContext.ToPoint2Dto(origPos),
                to = SubEditorContext.ToPoint2Dto(targetPos)
            }, null);
        }

        var compId = comp.ID;
        box.MoveNodesInternal([compId], Array.Empty<CircuitBoxInputOutputNode.Type>(), Array.Empty<ushort>(), delta);

        undoActions.Add(DelegateUndoAction.FromBool(
            $"Move CircuitBox component #{compId} back",
            () =>
            {
                if (box.Item is { Removed: true } || !box.Components.Any(c => c.ID == compId)) return false;
                box.MoveNodesInternal([compId], Array.Empty<CircuitBoxInputOutputNode.Type>(), Array.Empty<ushort>(), -delta);
                return true;
            }));

        return (true, new
        {
            componentId = comp.ID,
            to = SubEditorContext.ToPoint2Dto(comp.Position)
        }, null);
    }

    private static (bool Ok, object? Detail, string? Error) ExecConnect(
        CircuitBox box,
        CircuitBoxBatchState state,
        ParsedOp op,
        bool dryRun,
        List<IMcpUndoAction> undoActions)
    {
        if (op.From is null || op.To is null)
        {
            return (false, null, "connect requires both 'from' and 'to'.");
        }

        ItemPrefab wirePrefab;
        if (!string.IsNullOrWhiteSpace(op.WirePrefab))
        {
            if (!ItemPrefab.Prefabs.TryGet(op.WirePrefab.ToIdentifier(), out var resolved) || resolved is null)
            {
                return (false, null, $"Wire prefab '{op.WirePrefab}' not found.");
            }
            wirePrefab = resolved;
        }
        else
        {
            wirePrefab = CircuitBoxWire.DefaultWirePrefab;
        }

        if (dryRun &&
            ((!string.IsNullOrWhiteSpace(op.From.TempId) && state.DryRunTempPrefabs.ContainsKey(op.From.TempId)) ||
             (!string.IsNullOrWhiteSpace(op.To.TempId) && state.DryRunTempPrefabs.ContainsKey(op.To.TempId))))
        {
            return (true, new { wirePrefab = wirePrefab.Identifier.Value }, null);
        }

        if (!TryResolveConnection(box, state, op.From, out var fromConn, out var err) || fromConn is null)
        {
            return (false, null, $"Invalid 'from': {err}");
        }

        if (!TryResolveConnection(box, state, op.To, out var toConn, out err) || toConn is null)
        {
            return (false, null, $"Invalid 'to': {err}");
        }

        if (!CircuitBox.VerifyConnection(fromConn, toConn))
        {
            if (fromConn == toConn)
            {
                return (false, null, "Cannot connect a pin to itself.");
            }
            if (fromConn.IsOutput == toConn.IsOutput)
            {
                var side = fromConn.IsOutput ? "outputs" : "inputs";
                return (false, null, $"Cannot connect two {side} ('{fromConn.Name}' and '{toConn.Name}'). Note: input node pins act as outputs inside box; output node pins act as inputs.");
            }
            if (fromConn is CircuitBoxNodeConnection fnc && toConn is CircuitBoxNodeConnection tnc && fnc.Component == tnc.Component)
            {
                return (false, null, $"Cannot self-connect component #{fnc.Component.ID}.");
            }
            return (false, null, $"VerifyConnection rejected '{fromConn.Name}' -> '{toConn.Name}' (possible slot limit).");
        }

        if (!op.AllowDuplicate && state.HasWireBetween(fromConn, toConn))
        {
            return (false, null, $"Wire already exists between '{fromConn.Name}' and '{toConn.Name}'. Set allowDuplicate=true to override.");
        }

        if (dryRun)
        {
            return (true, new { wirePrefab = wirePrefab.Identifier.Value }, null);
        }

        ushort? createdWireId = null;
        var ok = box.Connect(
            fromConn,
            toConn,
            created =>
            {
                var (_, _, _, id) = created;
                createdWireId = id;
            },
            wirePrefab);

        if (!ok || createdWireId is null)
        {
            return (false, null, $"CircuitBox.Connect failed between '{fromConn.Name}' and '{toConn.Name}'.");
        }

        var wid = createdWireId.Value;
        for (var i = box.Wires.Count - 1; i >= 0; i--)
        {
            if (box.Wires[i].ID == wid)
            {
                state.RegisterWire(box.Wires[i]);
                break;
            }
        }

        undoActions.Add(DelegateUndoAction.FromBool(
            $"Remove CircuitBox wire #{wid}",
            () =>
            {
                if (box.Item is { Removed: false } && box.Wires.Any(w => w.ID == wid))
                {
                    box.RemoveWireInternal([wid]);
                    return true;
                }
                return false;
            }));

        return (true, new { wireId = wid }, null);
    }

    private static (bool Ok, object? Detail, string? Error) ExecDisconnect(
        CircuitBox box,
        CircuitBoxBatchState state,
        ParsedOp op,
        bool dryRun,
        List<IMcpUndoAction> undoActions)
    {
        CircuitBoxWire? targetWire = null;
        if (op.WireId is not null)
        {
            if (!state.WiresById.TryGetValue(op.WireId.Value, out targetWire))
            {
                return (false, null, $"CircuitBox wire #{op.WireId.Value} not found. Available: [{FormatCappedIds(state.WiresById.Keys)}].");
            }
        }
        else if (op.From is not null && op.To is not null)
        {
            if (!TryResolveConnection(box, state, op.From, out var fromConn, out var err) || fromConn is null)
            {
                return (false, null, $"Invalid 'from': {err}");
            }
            if (!TryResolveConnection(box, state, op.To, out var toConn, out err) || toConn is null)
            {
                return (false, null, $"Invalid 'to': {err}");
            }

            targetWire = state.FindWireBetween(fromConn, toConn);
            if (targetWire is null)
            {
                return (false, null, $"No CircuitBox wire between '{fromConn.Name}' and '{toConn.Name}'.");
            }
        }
        else
        {
            return (false, null, "disconnect requires 'wireId' or both 'from' and 'to'.");
        }

        if (dryRun)
        {
            return (true, new { wireId = targetWire.ID }, null);
        }

        var snapFrom = CircuitBoxConnectorIdentifier.FromConnection(targetWire.From);
        var snapTo = CircuitBoxConnectorIdentifier.FromConnection(targetWire.To);
        var snapPrefab = targetWire.UsedItemPrefab ?? CircuitBoxWire.DefaultWirePrefab;
        var wid = targetWire.ID;

        box.RemoveWireInternal([wid]);
        state.UnregisterWire(targetWire);

        undoActions.Add(DelegateUndoAction.FromBool(
            $"Reconnect CircuitBox wire #{wid}",
            () =>
            {
                if (box.Item is { Removed: true }) return false;
                if (snapFrom.FindConnection(box).TryUnwrap(out var fc) &&
                    snapTo.FindConnection(box).TryUnwrap(out var tc))
                {
                    return box.Connect(fc, tc, _ => { }, snapPrefab);
                }
                return false;
            }));

        return (true, new { removedWireId = wid }, null);
    }

    private static (bool Ok, object? Detail, string? Error) ExecAddLabel(
        CircuitBox box,
        CircuitBoxBatchState state,
        ParsedOp op,
        bool dryRun,
        List<IMcpUndoAction> undoActions)
    {
        var header = op.Header ?? string.Empty;
        var body = op.Body ?? string.Empty;
        var pos = op.Position ?? Vector2.Zero;
        var color = Color.White;

        if (!string.IsNullOrWhiteSpace(op.Color))
        {
            if (!PropertyValueConverter.TryParseColorString(op.Color, out var rgba, out var colorErr))
            {
                return (false, null, $"Invalid 'color': {colorErr}");
            }
            color = new Color(rgba.R, rgba.G, rgba.B, rgba.A);
        }

        if (dryRun)
        {
            return (true, new
            {
                header,
                position = SubEditorContext.ToPoint2Dto(pos)
            }, null);
        }

        var freeId = ICircuitBoxIdentifiable.FindFreeID(box.Labels);
        if (freeId == ICircuitBoxIdentifiable.NullComponentID)
        {
            return (false, null, "No free CircuitBox label IDs available.");
        }

        box.AddLabelInternal(freeId, color, pos, new NetLimitedString(header), new NetLimitedString(body));
        for (var i = box.Labels.Count - 1; i >= 0; i--)
        {
            if (box.Labels[i].ID == freeId)
            {
                state.LabelsById[freeId] = box.Labels[i];
                break;
            }
        }

        var lid = freeId;
        undoActions.Add(DelegateUndoAction.FromBool(
            $"Remove CircuitBox label #{lid}",
            () =>
            {
                if (box.Item is { Removed: false } && box.Labels.Any(l => l.ID == lid))
                {
                    box.RemoveLabelInternal([lid]);
                    return true;
                }
                return false;
            }));

        return (true, new
        {
            labelId = lid,
            position = SubEditorContext.ToPoint2Dto(pos)
        }, null);
    }

    private static (bool Ok, object? Detail, string? Error) ExecRemoveLabel(
        CircuitBox box,
        CircuitBoxBatchState state,
        ParsedOp op,
        bool dryRun,
        List<IMcpUndoAction> undoActions)
    {
        if (op.LabelId is null)
        {
            return (false, null, "remove_label requires 'labelId'.");
        }

        if (!state.LabelsById.TryGetValue(op.LabelId.Value, out var label))
        {
            return (false, null, $"CircuitBox label #{op.LabelId.Value} not found. Available: [{FormatCappedIds(state.LabelsById.Keys)}].");
        }

        if (dryRun)
        {
            return (true, new { labelId = label.ID }, null);
        }

        var snapId = label.ID;
        var snapColor = label.Color;
        var snapPos = label.Position;
        var snapHeader = label.HeaderText;
        var snapBody = label.BodyText;

        box.RemoveLabelInternal([snapId]);
        state.LabelsById.Remove(snapId);

        undoActions.Add(DelegateUndoAction.FromBool(
            $"Restore CircuitBox label #{snapId}",
            () =>
            {
                if (box.Item is { Removed: true }) return false;
                box.AddLabelInternal(snapId, snapColor, snapPos, snapHeader, snapBody);
                return true;
            }));

        return (true, new { removedLabelId = snapId }, null);
    }

    private static (bool Ok, object? Detail, string? Error) ExecRenameIoPin(
        CircuitBox box,
        ParsedOp op,
        bool dryRun,
        List<IMcpUndoAction> undoActions)
    {
        if (string.IsNullOrWhiteSpace(op.IoNode))
        {
            return (false, null, "rename_io_pin requires 'ioNode' ('input' or 'output').");
        }
        if (string.IsNullOrWhiteSpace(op.Pin))
        {
            return (false, null, "rename_io_pin requires 'pin'.");
        }

        var ioType = string.Equals(op.IoNode, "input", StringComparison.OrdinalIgnoreCase)
            ? CircuitBoxInputOutputNode.Type.Input
            : CircuitBoxInputOutputNode.Type.Output;

        var ioNode = box.InputOutputNodes.FirstOrDefault(n => n.NodeType == ioType);
        if (ioNode is null)
        {
            return (false, null, $"IO node '{op.IoNode}' not found.");
        }

        var matchPin = ioNode.Connectors.FirstOrDefault(c => string.Equals(c.Name, op.Pin, StringComparison.OrdinalIgnoreCase));
        if (matchPin is null)
        {
            var validPins = string.Join(", ", ioNode.Connectors.Select(c => c.Name).Take(MaxErrorCandidates));
            return (false, null, $"Pin '{op.Pin}' not found on {op.IoNode} node. Valid: [{validPins}].");
        }

        var oldOverrides = new Dictionary<string, string>(ioNode.ConnectionLabelOverrides.Count);
        foreach (var kv in ioNode.ConnectionLabelOverrides)
        {
            oldOverrides[kv.Key] = kv.Value;
        }

        var newOverrides = new Dictionary<string, string>(oldOverrides);
        if (string.IsNullOrWhiteSpace(op.Label))
        {
            newOverrides.Remove(matchPin.Name);
        }
        else
        {
            newOverrides[matchPin.Name] = op.Label.Trim();
        }

        var finalLabel = string.IsNullOrWhiteSpace(op.Label) ? null : op.Label.Trim();
        if (dryRun)
        {
            return (true, new { ioNode = op.IoNode, pin = matchPin.Name, newLabel = finalLabel }, null);
        }

        box.RenameConnectionLabelsInternal(ioType, newOverrides);

        undoActions.Add(DelegateUndoAction.FromBool(
            $"Restore CircuitBox {op.IoNode} pin '{matchPin.Name}' label",
            () =>
            {
                if (box.Item is { Removed: true }) return false;
                box.RenameConnectionLabelsInternal(ioType, oldOverrides);
                return true;
            }));

        return (true, new { ioNode = op.IoNode, pin = matchPin.Name, newLabel = finalLabel }, null);
    }

    private static bool TryResolveConnection(
        CircuitBox box,
        CircuitBoxBatchState state,
        EndpointSpec spec,
        out CircuitBoxConnection? connection,
        out string? error)
    {
        connection = null;
        error = null;

        if (string.Equals(spec.NodeType, "input", StringComparison.OrdinalIgnoreCase))
        {
            connection = box.Inputs.FirstOrDefault(c => string.Equals(c.Name, spec.Pin, StringComparison.OrdinalIgnoreCase));
            if (connection is null)
            {
                var valid = string.Join(", ", box.Inputs.Select(c => c.Name).Take(MaxErrorCandidates));
                error = $"Input pin '{spec.Pin}' not found. Valid: [{valid}].";
                return false;
            }
            return true;
        }

        if (string.Equals(spec.NodeType, "output", StringComparison.OrdinalIgnoreCase))
        {
            connection = box.Outputs.FirstOrDefault(c => string.Equals(c.Name, spec.Pin, StringComparison.OrdinalIgnoreCase));
            if (connection is null)
            {
                var valid = string.Join(", ", box.Outputs.Select(c => c.Name).Take(MaxErrorCandidates));
                error = $"Output pin '{spec.Pin}' not found. Valid: [{valid}].";
                return false;
            }
            return true;
        }

        ushort? compId = spec.ComponentId;
        if (compId is null && !string.IsNullOrWhiteSpace(spec.TempId))
        {
            if (state.TempIdToComponentId.TryGetValue(spec.TempId, out var mapped))
            {
                compId = mapped;
            }
            else
            {
                error = $"Unknown tempId '{spec.TempId}'.";
                return false;
            }
        }

        if (compId is null)
        {
            error = "Component endpoint requires 'componentId' or 'tempId'.";
            return false;
        }

        if (!state.ComponentsById.TryGetValue(compId.Value, out var comp))
        {
            error = $"Component #{compId.Value} not found. Available: [{FormatCappedIds(state.ComponentsById.Keys)}].";
            return false;
        }

        connection = comp.Connectors.FirstOrDefault(c => string.Equals(c.Name, spec.Pin, StringComparison.OrdinalIgnoreCase));
        if (connection is null)
        {
            var valid = string.Join(", ", comp.Connectors.Select(c => $"{c.Name}({(c.IsOutput ? "out" : "in")})").Take(MaxErrorCandidates));
            error = $"Pin '{spec.Pin}' not found on component #{comp.ID}. Valid: [{valid}].";
            return false;
        }

        return true;
    }

    private static string FormatCappedIds(IEnumerable<ushort> ids)
    {
        var sorted = ids.OrderBy(id => id).ToArray();
        if (sorted.Length <= MaxErrorCandidates)
        {
            return string.Join(", ", sorted);
        }
        return $"{string.Join(", ", sorted.Take(MaxErrorCandidates))}, ... (+{sorted.Length - MaxErrorCandidates} more)";
    }

    private static bool TryParseOperations(JsonElement root, out List<ParsedOp> ops, out string? error)
    {
        ops = new List<ParsedOp>();
        error = null;

        if (!root.TryGetProperty("operations", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            error = "Missing required array parameter 'operations'.";
            return false;
        }

        var count = arr.GetArrayLength();
        if (count < 1 || count > MaxOperationsPerCall)
        {
            error = $"Parameter 'operations' must contain between 1 and {MaxOperationsPerCall} items (got {count}).";
            return false;
        }

        ops = new List<ParsedOp>(count);
        var idx = 0;
        foreach (var elem in arr.EnumerateArray())
        {
            if (elem.ValueKind != JsonValueKind.Object)
            {
                error = $"operations[{idx}] must be a JSON object.";
                return false;
            }

            if (!JsonArgHelper.ValidateAllowedProperties(elem, AllowedOpArgs, out error) ||
                !JsonArgHelper.TryGetEnumString(elem, "action", string.Empty, AllowedActions, out var action, out error) ||
                !JsonArgHelper.TryGetString(elem, "prefabId", out var prefabId, out error) ||
                !JsonArgHelper.TryGetString(elem, "tempId", out var tempId, out error) ||
                !JsonArgHelper.TryGetOptionalUShort(elem, "componentId", out var componentId, out error) ||
                !JsonArgHelper.TryGetOptionalUShort(elem, "wireId", out var wireId, out error) ||
                !JsonArgHelper.TryGetOptionalUShort(elem, "labelId", out var labelId, out error) ||
                !JsonArgHelper.TryGetString(elem, "wirePrefab", out var wirePrefab, out error) ||
                !JsonArgHelper.TryGetBool(elem, "allowDuplicate", false, out var allowDuplicate, out error) ||
                !JsonArgHelper.TryGetString(elem, "header", out var header, out error) ||
                !JsonArgHelper.TryGetString(elem, "body", out var body, out error) ||
                !JsonArgHelper.TryGetString(elem, "color", out var color, out error) ||
                !JsonArgHelper.TryGetString(elem, "pin", out var pin, out error) ||
                !JsonArgHelper.TryGetString(elem, "label", out var label, out error))
            {
                error = $"operations[{idx}]: {error}";
                return false;
            }

            if (string.IsNullOrEmpty(action))
            {
                error = $"operations[{idx}]: missing required parameter 'action'.";
                return false;
            }

            string? ioNode = null;
            if (elem.TryGetProperty("ioNode", out var ioProp) && ioProp.ValueKind != JsonValueKind.Null)
            {
                if (!JsonArgHelper.TryGetEnumString(elem, "ioNode", string.Empty, AllowedIoNodes, out ioNode, out error))
                {
                    error = $"operations[{idx}]: {error}";
                    return false;
                }
            }

            if (!TryParseVector2(elem, "position", out var position, out error) ||
                !TryParseVector2(elem, "delta", out var delta, out error) ||
                !TryParseEndpoint(elem, "from", out var from, out error) ||
                !TryParseEndpoint(elem, "to", out var to, out error))
            {
                error = $"operations[{idx}]: {error}";
                return false;
            }

            ops.Add(new ParsedOp(
                action, prefabId, position, delta, tempId, componentId, ioNode,
                from, to, wireId, wirePrefab, allowDuplicate, labelId, header, body, color, pin, label));
            idx++;
        }

        return true;
    }

    private static bool TryParseVector2(JsonElement obj, string name, out Vector2? value, out string? error)
    {
        value = null;
        error = null;
        if (!obj.TryGetProperty(name, out var prop) || prop.ValueKind == JsonValueKind.Null)
        {
            return true;
        }
        if (prop.ValueKind != JsonValueKind.Object)
        {
            error = $"Parameter '{name}' must be an object with numeric 'x' and 'y'.";
            return false;
        }
        if (!prop.TryGetProperty("x", out var xProp) || xProp.ValueKind != JsonValueKind.Number ||
            !prop.TryGetProperty("y", out var yProp) || yProp.ValueKind != JsonValueKind.Number)
        {
            error = $"Parameter '{name}' must contain numeric 'x' and 'y'.";
            return false;
        }
        value = new Vector2((float)xProp.GetDouble(), (float)yProp.GetDouble());
        return true;
    }

    private static bool TryParseEndpoint(JsonElement obj, string name, out EndpointSpec? spec, out string? error)
    {
        spec = null;
        error = null;
        if (!obj.TryGetProperty(name, out var prop) || prop.ValueKind == JsonValueKind.Null)
        {
            return true;
        }
        if (prop.ValueKind != JsonValueKind.Object)
        {
            error = $"Parameter '{name}' must be an object.";
            return false;
        }
        if (!JsonArgHelper.ValidateAllowedProperties(prop, AllowedEndpointArgs, out error) ||
            !JsonArgHelper.TryGetEnumString(prop, "nodeType", string.Empty, AllowedNodeTypes, out var nodeType, out error) ||
            !JsonArgHelper.TryGetOptionalUShort(prop, "componentId", out var compId, out error) ||
            !JsonArgHelper.TryGetString(prop, "tempId", out var tempId, out error) ||
            !JsonArgHelper.TryGetString(prop, "pin", out var pin, out error))
        {
            error = $"{name}: {error}";
            return false;
        }
        if (string.IsNullOrEmpty(nodeType) || string.IsNullOrWhiteSpace(pin))
        {
            error = $"{name}: requires 'nodeType' and 'pin'.";
            return false;
        }

        spec = new EndpointSpec(nodeType, compId, tempId, pin.Trim());
        return true;
    }

    private sealed class CircuitBoxBatchState
    {
        public Dictionary<ushort, CircuitBoxComponent> ComponentsById { get; }
        public Dictionary<ushort, CircuitBoxWire> WiresById { get; }
        public Dictionary<ushort, CircuitBoxLabelNode> LabelsById { get; }
        public Dictionary<string, ushort> TempIdToComponentId { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, ItemPrefab> DryRunTempPrefabs { get; } = new(StringComparer.OrdinalIgnoreCase);

        private readonly Dictionary<(CircuitBoxConnection, CircuitBoxConnection), List<CircuitBoxWire>> _wiresByPair = new();

        public CircuitBoxBatchState(CircuitBox box)
        {
            ComponentsById = new Dictionary<ushort, CircuitBoxComponent>(box.Components.Count);
            for (var i = 0; i < box.Components.Count; i++)
            {
                var c = box.Components[i];
                ComponentsById[c.ID] = c;
            }

            WiresById = new Dictionary<ushort, CircuitBoxWire>(box.Wires.Count);
            for (var i = 0; i < box.Wires.Count; i++)
            {
                RegisterWire(box.Wires[i]);
            }

            LabelsById = new Dictionary<ushort, CircuitBoxLabelNode>(box.Labels.Count);
            for (var i = 0; i < box.Labels.Count; i++)
            {
                var l = box.Labels[i];
                LabelsById[l.ID] = l;
            }
        }

        public void RegisterComponent(CircuitBoxComponent comp) => ComponentsById[comp.ID] = comp;

        public void UnregisterComponent(ushort compId, List<ushort> attachedWireIds)
        {
            ComponentsById.Remove(compId);
            for (var i = 0; i < attachedWireIds.Count; i++)
            {
                if (WiresById.TryGetValue(attachedWireIds[i], out var w))
                {
                    UnregisterWire(w);
                }
            }
        }

        public void RegisterWire(CircuitBoxWire w)
        {
            WiresById[w.ID] = w;
            AddPairEntry((w.From, w.To), w);
            AddPairEntry((w.To, w.From), w);
        }

        public void UnregisterWire(CircuitBoxWire w)
        {
            WiresById.Remove(w.ID);
            RemovePairEntry((w.From, w.To), w);
            RemovePairEntry((w.To, w.From), w);
        }

        public bool HasWireBetween(CircuitBoxConnection a, CircuitBoxConnection b) =>
            _wiresByPair.TryGetValue((a, b), out var list) && list.Count > 0;

        public CircuitBoxWire? FindWireBetween(CircuitBoxConnection a, CircuitBoxConnection b) =>
            _wiresByPair.TryGetValue((a, b), out var list) && list.Count > 0 ? list[0] : null;

        private void AddPairEntry((CircuitBoxConnection, CircuitBoxConnection) key, CircuitBoxWire w)
        {
            if (!_wiresByPair.TryGetValue(key, out var list))
            {
                list = new List<CircuitBoxWire>(1);
                _wiresByPair[key] = list;
            }
            list.Add(w);
        }

        private void RemovePairEntry((CircuitBoxConnection, CircuitBoxConnection) key, CircuitBoxWire w)
        {
            if (_wiresByPair.TryGetValue(key, out var list))
            {
                list.Remove(w);
            }
        }
    }

    private sealed record EndpointSpec(string NodeType, ushort? ComponentId, string? TempId, string Pin);

    private sealed record WireSnapshot(
        CircuitBoxConnectorIdentifier From,
        CircuitBoxConnectorIdentifier To,
        ItemPrefab WirePrefab);

    private sealed record ParsedOp(
        string Action,
        string? PrefabId,
        Vector2? Position,
        Vector2? Delta,
        string? TempId,
        ushort? ComponentId,
        string? IoNode,
        EndpointSpec? From,
        EndpointSpec? To,
        ushort? WireId,
        string? WirePrefab,
        bool AllowDuplicate,
        ushort? LabelId,
        string? Header,
        string? Body,
        string? Color,
        string? Pin,
        string? Label);
}
