using System.Text.Json;
using Barotrauma;
using Barotrauma.Items.Components;
using BarotraumaMcp.Core.Dispatch;
using BarotraumaMcp.Core.Protocol;
using BarotraumaMcp.Core.Tools;
using BarotraumaMcp.Core.Undo;
using BarotraumaMcp.Mod.Editor;
using BarotraumaMcp.Mod.Undo;
using Microsoft.Xna.Framework;

namespace BarotraumaMcp.Mod.Tools;

/// <summary>
/// Deletes one or more MapEntities from the submarine in the Submarine Editor,
/// optionally disconnecting attached wires, cleaning up orphan wires, and recording
/// Item snapshots in McpUndoManager for rollback.
/// </summary>
public sealed class SubDeleteEntitiesTool : IMcpTool
{
    private const int MaxEntitiesPerCall = 200;

    private static readonly HashSet<string> AllowedArgs = new(StringComparer.Ordinal)
    {
        "entityIds",
        "dryRun",
        "disconnectWires",
        "removeOrphanWires"
    };

    private static readonly JsonElement Schema = DelegateMcpTool.ParseSchema(
        """
        {
          "type": "object",
          "properties": {
            "entityIds": {
              "type": "array",
              "minItems": 1,
              "maxItems": 200,
              "items": { "type": "integer", "minimum": 0, "maximum": 65535 }
            },
            "dryRun": { "type": "boolean", "description": "Preview only (default false)." },
            "disconnectWires": { "type": "boolean", "description": "Disconnect attached wires first (default true)." },
            "removeOrphanWires": { "type": "boolean", "description": "Remove wires orphaned by deletion (default true)." }
          },
          "required": ["entityIds"],
          "additionalProperties": false
        }
        """);

    private readonly IMainThreadDispatcher _dispatcher;
    private readonly McpUndoManager _undoManager;
    private readonly Action<string> _logInfo;

    public string Name => "sub_delete_entities";
    public string Description => "Delete submarine entities with clean wire disconnection, orphan wire cleanup, dryRun, and mcp_undo restoration for deleted Items.";
    public JsonElement InputSchema => Schema;

    public SubDeleteEntitiesTool(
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
            !JsonArgHelper.ValidateAllowedProperties(argsObj, AllowedArgs, out err) ||
            !JsonArgHelper.TryGetUShortList(argsObj, "entityIds", true, 1, MaxEntitiesPerCall, out var entityIds, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "dryRun", false, out var dryRun, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "disconnectWires", true, out var disconnectWires, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "removeOrphanWires", true, out var removeOrphanWires, out err))
        {
            return McpToolCallResult.Error(err ?? "Invalid arguments.");
        }

        var distinctIds = new List<ushort>(entityIds!.Count);
        var seen = new HashSet<ushort>();
        foreach (var id in entityIds)
        {
            if (seen.Add(id)) distinctIds.Add(id);
        }

        var (payload, error) = await _dispatcher.InvokeAsync(
            () => ExecuteOnMainThread(distinctIds, dryRun, disconnectWires, removeOrphanWires),
            cancellationToken).ConfigureAwait(false);

        return error is not null
            ? McpToolCallResult.Error(error)
            : McpToolCallResult.Json(payload!);
    }

    private (object? Payload, string? Error) ExecuteOnMainThread(
        IReadOnlyList<ushort> requestedIds,
        bool dryRun,
        bool disconnectWires,
        bool removeOrphanWires)
    {
        if (!SubEditorContext.TryGetEditableSubmarine(out var sub, out var guardError) || sub is null)
        {
            return (null, guardError ?? "Submarine Editor is not active.");
        }

        var results = new List<object>(requestedIds.Count);
        var undoActions = new List<IMcpUndoAction>();
        var orphanWiresRemoved = new List<ushort>();
        var tempWireBuffer = new List<Wire>(8);
        var deletedCount = 0;
        var notFoundCount = 0;
        var nonItemDeletedCount = 0;

        for (var i = 0; i < requestedIds.Count; i++)
        {
            var id = requestedIds[i];
            var entity = SubEditorContext.FindEntityById(sub, id);
            if (entity is null || entity.Removed)
            {
                notFoundCount++;
                results.Add(new
                {
                    entityId = id,
                    ok = false,
                    error = $"Entity {id} not found."
                });
                continue;
            }

            ConnectionPanel? panel = entity is Item it ? it.GetComponent<ConnectionPanel>() : null;
            List<ushort>? attachedWireIds = null;
            if (panel?.Connections is not null)
            {
                HashSet<ushort>? wireSet = null;
                for (var c = 0; c < panel.Connections.Count; c++)
                {
                    var wires = panel.Connections[c]?.Wires;
                    if (wires is null) continue;
                    foreach (var w in wires)
                    {
                        if (w?.Item is { Removed: false })
                        {
                            wireSet ??= new HashSet<ushort>();
                            if (wireSet.Add(w.Item.ID))
                            {
                                attachedWireIds ??= new List<ushort>(4);
                                attachedWireIds.Add(w.Item.ID);
                            }
                        }
                    }
                }
            }

            if (dryRun)
            {
                deletedCount++;
                results.Add(new
                {
                    entityId = entity.ID,
                    entityType = entity.GetType().Name,
                    prefabId = entity is Item dit ? dit.Prefab?.Identifier.Value : null,
                    ok = true,
                    attachedWireIds,
                    undoSupported = entity is Item
                });
                continue;
            }

            if (entity is Item targetItem)
            {
                var snapshot = CaptureItemSnapshot(targetItem);

                if (disconnectWires && panel?.Connections is not null)
                {
                    HashSet<Wire>? wiresToCheck = removeOrphanWires ? new HashSet<Wire>() : null;
                    for (var c = 0; c < panel.Connections.Count; c++)
                    {
                        var conn = panel.Connections[c];
                        if (conn?.Wires is null || conn.Wires.Count == 0) continue;
                        tempWireBuffer.Clear();
                        foreach (var wire in conn.Wires)
                        {
                            if (wire is not null) tempWireBuffer.Add(wire);
                        }
                        for (var wIdx = 0; wIdx < tempWireBuffer.Count; wIdx++)
                        {
                            var wire = tempWireBuffer[wIdx];
                            conn.DisconnectWire(wire);
                            wire.RemoveConnection(targetItem);
                            wiresToCheck?.Add(wire);
                        }
                    }

                    if (wiresToCheck is { Count: > 0 })
                    {
                        foreach (var wire in wiresToCheck)
                        {
                            if (wire.Item is { Removed: false } &&
                                wire.Connections[0] is null &&
                                wire.Connections[1] is null)
                            {
                                orphanWiresRemoved.Add(wire.Item.ID);
                                MapEntity.SelectedList?.Remove(wire.Item);
                                wire.Item.Remove();
                            }
                        }
                    }
                }

                MapEntity.SelectedList?.Remove(targetItem);
                targetItem.Remove();
                deletedCount++;

                if (snapshot is not null)
                {
                    var capturedSub = sub;
                    undoActions.Add(DelegateUndoAction.FromBool(
                        $"Restore deleted item #{snapshot.OriginalId} ({snapshot.Prefab.Identifier.Value})",
                        () => RestoreItemFromSnapshot(capturedSub, snapshot)));
                }

                results.Add(new
                {
                    entityId = id,
                    entityType = "Item",
                    prefabId = snapshot?.Prefab.Identifier.Value,
                    ok = true,
                    disconnectedWireIds = attachedWireIds
                });
            }
            else
            {
                var entityType = entity.GetType().Name;
                MapEntity.SelectedList?.Remove(entity);
                entity.Remove();
                deletedCount++;
                nonItemDeletedCount++;

                results.Add(new
                {
                    entityId = id,
                    entityType,
                    ok = true,
                    undoSupported = false
                });
            }
        }

        if (!dryRun && deletedCount > 0)
        {
            MapEntity.ClearEditingHUD();
        }

        string? undoToken = null;
        if (!dryRun && undoActions.Count > 0)
        {
            var entry = _undoManager.RecordBatch(
                sub,
                Name,
                $"Delete {deletedCount} entity/entities",
                undoActions,
                onBatchUndone: static () => MapEntity.ClearEditingHUD());
            undoToken = entry.UndoToken;
            _logInfo($"{Name}: deleted {deletedCount} ({orphanWiresRemoved.Count} orphan wire(s)), {notFoundCount} not found (undo={undoToken}).");
        }
        else if (!dryRun && deletedCount > 0)
        {
            _logInfo($"{Name}: deleted {deletedCount} non-Item entity/entities, {notFoundCount} not found.");
        }

        return (new
        {
            dryRun,
            totalRequested = requestedIds.Count,
            deletedCount,
            notFoundCount = notFoundCount > 0 ? (int?)notFoundCount : null,
            nonItemDeletedCount = nonItemDeletedCount > 0 ? (int?)nonItemDeletedCount : null,
            note = nonItemDeletedCount > 0 ? "Non-Item MapEntity deletions cannot be automatically restored by mcp_undo." : null,
            orphanWiresRemoved = orphanWiresRemoved.Count > 0 ? orphanWiresRemoved : null,
            undoToken,
            results
        }, null);
    }

    private static ItemDeleteSnapshot? CaptureItemSnapshot(Item item)
    {
        if (item.Prefab is null) return null;

        var itemProps = new List<(string Name, object? Value)>();
        if (item.SerializableProperties is not null)
        {
            foreach (var kv in item.SerializableProperties)
            {
                var sp = kv.Value;
                if (!ItemComponentPropertyHelper.GetPropertyFlags(sp).IsEditable) continue;
                if (SubEditorContext.TryGetSerializablePropertyValue(sp, item, out var rawVal))
                {
                    itemProps.Add((sp.Name, rawVal));
                }
            }
        }

        var compProps = new List<(int ComponentIndex, string ComponentType, List<(string Name, object? Value)> Values)>();
        for (var i = 0; i < item.Components.Count; i++)
        {
            var comp = item.Components[i];
            if (comp.SerializableProperties is null) continue;
            var list = new List<(string, object?)>();
            foreach (var kv in comp.SerializableProperties)
            {
                var sp = kv.Value;
                if (!ItemComponentPropertyHelper.GetPropertyFlags(sp).IsEditable) continue;
                if (SubEditorContext.TryGetSerializablePropertyValue(sp, comp, out var rawVal))
                {
                    list.Add((sp.Name, rawVal));
                }
            }
            if (list.Count > 0)
            {
                compProps.Add((i, comp.GetType().Name, list));
            }
        }

        return new ItemDeleteSnapshot(
            item.ID,
            item.Name,
            item.Prefab,
            item.Position,
            item.Scale,
            item.Rotation,
            item.Tags,
            item.Layer,
            item.HiddenInGame,
            item.NonInteractable,
            item.FlippedX,
            item.FlippedY,
            itemProps,
            compProps);
    }

    private static bool RestoreItemFromSnapshot(Submarine sub, ItemDeleteSnapshot snap)
    {
        var restored = new Item(snap.Prefab, snap.Position, sub)
        {
            Scale = snap.Scale,
            Rotation = snap.Rotation,
            Tags = snap.Tags,
            Layer = snap.Layer,
            HiddenInGame = snap.HiddenInGame,
            NonInteractable = snap.NonInteractable
        };

        if (snap.FlippedX && snap.Prefab.CanSpriteFlipX && !restored.FlippedX)
        {
            restored.FlipX(relativeToSub: false);
        }
        if (snap.FlippedY && snap.Prefab.CanSpriteFlipY && !restored.FlippedY)
        {
            restored.FlipY(relativeToSub: false);
        }

        if (restored.SerializableProperties is not null)
        {
            foreach (var (name, value) in snap.ItemProperties)
            {
                if (restored.SerializableProperties.TryGetValue(name.ToIdentifier(), out var sp) && value is not null)
                {
                    try { sp.TrySetValue(restored, value); } catch { /* best effort */ }
                }
            }
        }

        foreach (var (compIdx, compType, values) in snap.ComponentProperties)
        {
            if (compIdx >= restored.Components.Count) continue;
            var comp = restored.Components[compIdx];
            if (!string.Equals(comp.GetType().Name, compType, StringComparison.Ordinal)) continue;
            if (comp.SerializableProperties is null) continue;

            foreach (var (name, value) in values)
            {
                if (comp.SerializableProperties.TryGetValue(name.ToIdentifier(), out var sp) && value is not null)
                {
                    try { sp.TrySetValue(comp, value); } catch { /* best effort */ }
                }
            }
        }

        restored.FindHull();
        return true;
    }

    private sealed record ItemDeleteSnapshot(
        ushort OriginalId,
        string Name,
        ItemPrefab Prefab,
        Vector2 Position,
        float Scale,
        float Rotation,
        string Tags,
        string Layer,
        bool HiddenInGame,
        bool NonInteractable,
        bool FlippedX,
        bool FlippedY,
        List<(string Name, object? Value)> ItemProperties,
        List<(int ComponentIndex, string ComponentType, List<(string Name, object? Value)> Values)> ComponentProperties);
}
