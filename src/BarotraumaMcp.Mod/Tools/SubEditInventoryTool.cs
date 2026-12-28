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
/// Batch inventory editor for ItemContainer items in the Submarine Editor:
/// supports spawn_into (with count, slotIndex, condition, componentProperties, and recursive containedItems),
/// move_into, remove_from, and clear, with dryRun validation and mcp_undo rollback.
/// </summary>
public sealed class SubEditInventoryTool : IMcpTool
{
    private const int MaxOperations = 100;
    private const int MaxCountPerOp = 64;
    private const int MaxTotalSpawnedItems = 512;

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
        "containerItemId",
        "containerIndex",
        "itemId",
        "prefabId",
        "count",
        "slotIndex",
        "condition",
        "tags",
        "componentProperties",
        "containedItems",
        "force",
        "delete",
        "position",
        "prefabIds",
        "tagsAny"
    };

    private static readonly HashSet<string> AllowedNestedArgs = new(StringComparer.Ordinal)
    {
        "prefabId",
        "count",
        "slotIndex",
        "containerIndex",
        "condition",
        "tags",
        "componentProperties",
        "force",
        "containedItems"
    };

    private static readonly string[] AllowedActions = ["spawn_into", "move_into", "remove_from", "clear"];

    private static readonly JsonElement Schema = DelegateMcpTool.ParseSchema(
        """
        {
          "type": "object",
          "properties": {
            "dryRun": { "type": "boolean", "description": "Validate only (default false)." },
            "stopOnError": { "type": "boolean", "description": "Stop on first error (default false)." },
            "coordinateSpace": { "type": "string", "enum": ["default", "mapped", "native"] },
            "operations": {
              "type": "array",
              "minItems": 1,
              "maxItems": 100,
              "items": {
                "type": "object",
                "properties": {
                  "action": { "type": "string", "enum": ["spawn_into", "move_into", "remove_from", "clear"] },
                  "containerItemId": { "type": "integer", "minimum": 0, "maximum": 65535 },
                  "containerIndex": { "type": "integer", "minimum": 0, "maximum": 16, "description": "ItemContainer index (default 0)." },
                  "itemId": { "type": "integer", "minimum": 0, "maximum": 65535, "description": "Target item ID (move_into/remove_from)." },
                  "prefabId": { "type": "string", "description": "Prefab ID for spawn_into." },
                  "count": { "type": "integer", "minimum": 1, "maximum": 64, "description": "Spawn count (default 1)." },
                  "slotIndex": { "type": "integer", "minimum": 0, "maximum": 255 },
                  "condition": { "type": "number", "minimum": 0, "maximum": 10000 },
                  "tags": { "type": "string" },
                  "componentProperties": { "type": "object" },
                  "containedItems": { "type": "array", "description": "Recursive nested items to spawn inside each spawned item." },
                  "force": { "type": "boolean", "description": "Bypass ContainableRestrictions (default false)." },
                  "delete": { "type": "boolean", "description": "Delete instead of drop (remove_from default false; clear default true)." },
                  "position": {
                    "type": "object",
                    "properties": { "x": { "type": "number" }, "y": { "type": "number" } },
                    "required": ["x", "y"],
                    "additionalProperties": false
                  },
                  "prefabIds": { "type": "array", "items": { "type": "string" }, "description": "Filter for clear." },
                  "tagsAny": { "type": "array", "items": { "type": "string" }, "description": "Filter for clear." }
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

    public string Name => "sub_edit_inventory";
    public string Description => "Batch-edit ItemContainer inventories: spawn_into (with recursive containedItems), move_into, remove_from, and clear, with dryRun and mcp_undo.";
    public JsonElement InputSchema => Schema;

    public SubEditInventoryTool(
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

        if (!TryParseOperations(argsObj, out var ops, out err))
        {
            return McpToolCallResult.Error(err ?? "Invalid 'operations' parameter.");
        }

        var (payload, error) = await _dispatcher.InvokeAsync(
            () => ExecuteOnMainThread(ops, dryRun, stopOnError, coordinateSpace),
            cancellationToken).ConfigureAwait(false);

        return error is not null
            ? McpToolCallResult.Error(error)
            : McpToolCallResult.Json(payload!);
    }

    private (object? Payload, string? Error) ExecuteOnMainThread(
        List<InventoryOp> ops,
        bool dryRun,
        bool stopOnError,
        string coordinateSpace)
    {
        if (!SubEditorContext.TryGetEditableSubmarine(out var sub, out var guardError) || sub is null)
        {
            return (null, guardError ?? "Submarine Editor is not active.");
        }

        var mapper = CoordinateMapperExtensions.FromConfig(_configProvider(), coordinateSpace);

        var results = new List<object>(ops.Count);
        var undoActions = new List<IMcpUndoAction>();
        var modifiedContainerItems = new HashSet<MapEntity>();
        var containersNeedingPositionSync = new HashSet<ItemContainer>();
        var totalSpawned = 0;

        var succeeded = 0;
        var failed = 0;
        var skipped = 0;

        for (var i = 0; i < ops.Count; i++)
        {
            var op = ops[i];
            var (ok, resObj) = op.Action switch
            {
                "spawn_into" => HandleSpawnInto(i, op, sub, mapper, dryRun, undoActions, modifiedContainerItems, containersNeedingPositionSync, ref totalSpawned),
                "move_into" => HandleMoveInto(i, op, sub, dryRun, undoActions, modifiedContainerItems, containersNeedingPositionSync),
                "remove_from" => HandleRemoveFrom(i, op, sub, mapper, dryRun, undoActions, modifiedContainerItems),
                "clear" => HandleClear(i, op, sub, mapper, dryRun, undoActions, modifiedContainerItems),
                _ => (false, (object)new { index = i, action = op.Action, ok = false, error = $"Unknown action '{op.Action}'." })
            };

            results.Add(resObj);
            if (ok)
            {
                succeeded++;
            }
            else
            {
                failed++;
                if (stopOnError)
                {
                    skipped = ops.Count - (i + 1);
                    break;
                }
            }
        }

        if (!dryRun && containersNeedingPositionSync.Count > 0)
        {
            foreach (var c in containersNeedingPositionSync)
            {
                if (c.Item is { Removed: false })
                {
                    c.SetContainedItemPositions();
                }
            }
        }

        string? undoToken = null;
        if (!dryRun && undoActions.Count > 0)
        {
            var modifiedSnapshot = modifiedContainerItems.ToArray();
            SubEditorContext.RefreshEditorHudIfSelected(modifiedSnapshot);
            var entry = _undoManager.RecordBatch(
                sub,
                Name,
                $"Edit inventory ({succeeded}/{ops.Count} op(s))",
                undoActions,
                onBatchUndone: () => SubEditorContext.RefreshEditorHudIfSelected(modifiedSnapshot));
            undoToken = entry.UndoToken;
            _logInfo($"{Name}: {succeeded}/{ops.Count} op(s) succeeded, {failed} failed (undo={undoToken}).");
        }

        return (new
        {
            coordinateSpace = mapper.EffectiveSpace,
            dryRun,
            summary = new
            {
                requested = ops.Count,
                succeeded,
                failed,
                skipped = skipped > 0 ? (int?)skipped : null
            },
            undoToken,
            results
        }, null);
    }

    private static (bool Ok, object Result) HandleSpawnInto(
        int index,
        InventoryOp op,
        Submarine sub,
        CoordinateMapper mapper,
        bool dryRun,
        List<IMcpUndoAction> undoActions,
        HashSet<MapEntity> modifiedContainerItems,
        HashSet<ItemContainer> containersNeedingPositionSync,
        ref int totalSpawned)
    {
        if (!op.ContainerItemId.HasValue)
        {
            return (false, new { index, action = op.Action, ok = false, error = "spawn_into requires 'containerItemId'." });
        }

        if (string.IsNullOrWhiteSpace(op.PrefabId))
        {
            return (false, new { index, action = op.Action, ok = false, error = "spawn_into requires 'prefabId'." });
        }

        var containerItem = SubEditorContext.FindItemById(sub, op.ContainerItemId.Value);
        if (containerItem is null || containerItem.Removed)
        {
            return (false, new { index, action = op.Action, ok = false, error = $"Container item {op.ContainerItemId.Value} not found." });
        }

        if (!InventoryEditHelper.TryResolveContainer(containerItem, op.ContainerIndex, out var container, out var contErr) || container is null)
        {
            return (false, new { index, action = op.Action, ok = false, error = contErr });
        }

        if (!ItemPrefab.Prefabs.TryGet(op.PrefabId.ToIdentifier(), out var prefab) || prefab is null)
        {
            return (false, new { index, action = op.Action, ok = false, error = $"ItemPrefab '{op.PrefabId}' not found." });
        }

        if (!InventoryEditHelper.ValidatePutPrefabForDryRun(prefab, container, op.SlotIndex, op.Count, op.Condition, op.Force, out var valErr))
        {
            return (false, new { index, action = op.Action, ok = false, error = valErr });
        }

        if (dryRun)
        {
            var dryPropResults = op.ComponentProperties is { Count: > 0 }
                ? ItemComponentPropertyHelper.ValidateForDryRun(prefab, op.ComponentProperties)
                : null;
            if (dryPropResults is not null && dryPropResults.Any(r => !r.Ok))
            {
                return (false, new { index, action = op.Action, ok = false, error = "componentProperties validation failed.", propertyResults = dryPropResults });
            }

            if (op.ContainedItems is { Count: > 0 } && !ValidateNestedPrefabsDryRun(op.ContainedItems, out var nestedErr))
            {
                return (false, new { index, action = op.Action, ok = false, error = nestedErr });
            }

            return (true, new
            {
                index,
                action = op.Action,
                ok = true,
                containerItemId = containerItem.ID,
                prefabId = prefab.Identifier.Value,
                count = op.Count,
                slotIndex = op.SlotIndex
            });
        }

        var spawnedList = new List<object>(op.Count);
        var createdItems = new List<Item>(op.Count);

        for (var n = 0; n < op.Count; n++)
        {
            if (totalSpawned >= MaxTotalSpawnedItems)
            {
                RecordSpawnUndo(createdItems, undoActions);
                if (createdItems.Count > 0)
                {
                    modifiedContainerItems.Add(containerItem);
                    containersNeedingPositionSync.Add(container);
                }
                return (false, new
                {
                    index,
                    action = op.Action,
                    ok = false,
                    error = $"Exceeded max spawned items per call ({MaxTotalSpawnedItems}).",
                    containerItemId = containerItem.ID,
                    spawned = spawnedList
                });
            }

            var item = new Item(prefab, containerItem.Position, sub);
            if (op.Condition.HasValue) item.Condition = op.Condition.Value;
            if (op.Tags is not null) item.Tags = op.Tags;

            List<ItemComponentPropertyHelper.SpawnPropertyResultDto>? propResults = null;
            if (op.ComponentProperties is { Count: > 0 })
            {
                propResults = ItemComponentPropertyHelper.ApplyToSpawnedItem(item, op.ComponentProperties, mapper);
            }

            List<object>? nestedResults = null;
            if (op.ContainedItems is { Count: > 0 })
            {
                nestedResults = SpawnNestedItems(
                    item, op.ContainedItems, sub, mapper, createdItems, containersNeedingPositionSync, ref totalSpawned, depth: 1);
            }

            if (!InventoryEditHelper.TryPutItem(item, container, op.SlotIndex, op.Force, out var assignedSlot, out var putErr, deferPositionUpdate: true))
            {
                foreach (var child in item.ContainedItems.ToList())
                {
                    if (child is { Removed: false }) child.Remove();
                }
                item.Remove();

                if (createdItems.Count == 0)
                {
                    return (false, new { index, action = op.Action, ok = false, error = putErr });
                }

                RecordSpawnUndo(createdItems, undoActions);
                modifiedContainerItems.Add(containerItem);
                containersNeedingPositionSync.Add(container);
                return (false, new
                {
                    index,
                    action = op.Action,
                    ok = false,
                    error = $"Inserted {spawnedList.Count}/{op.Count}; failed on #{n + 1}: {putErr}",
                    containerItemId = containerItem.ID,
                    spawned = spawnedList
                });
            }

            createdItems.Add(item);
            totalSpawned++;

            spawnedList.Add(new
            {
                itemId = item.ID,
                slotIndex = assignedSlot,
                propertyResults = propResults is { Count: > 0 } ? propResults : null,
                containedItems = nestedResults is { Count: > 0 } ? nestedResults : null
            });
        }

        RecordSpawnUndo(createdItems, undoActions);
        modifiedContainerItems.Add(containerItem);
        containersNeedingPositionSync.Add(container);

        return (true, new
        {
            index,
            action = op.Action,
            ok = true,
            containerItemId = containerItem.ID,
            prefabId = prefab.Identifier.Value,
            spawnedCount = spawnedList.Count,
            spawned = spawnedList
        });
    }

    private static List<object> SpawnNestedItems(
        Item parentItem,
        List<NestedSpawnSpec> nestedSpecs,
        Submarine sub,
        CoordinateMapper mapper,
        List<Item> createdItems,
        HashSet<ItemContainer> containersNeedingPositionSync,
        ref int totalSpawned,
        int depth)
    {
        var results = new List<object>();
        if (depth > InventoryEditHelper.MaxNestedDepth)
        {
            results.Add(new { ok = false, error = $"Exceeded max nested depth ({InventoryEditHelper.MaxNestedDepth})." });
            return results;
        }

        foreach (var spec in nestedSpecs)
        {
            if (!InventoryEditHelper.TryResolveContainer(parentItem, spec.ContainerIndex, out var parentContainer, out var contErr) || parentContainer is null)
            {
                results.Add(new { prefabId = spec.PrefabId, ok = false, error = contErr });
                continue;
            }

            if (!ItemPrefab.Prefabs.TryGet(spec.PrefabId.ToIdentifier(), out var childPrefab) || childPrefab is null)
            {
                results.Add(new { prefabId = spec.PrefabId, ok = false, error = $"Nested ItemPrefab '{spec.PrefabId}' not found." });
                continue;
            }

            for (var c = 0; c < spec.Count; c++)
            {
                if (totalSpawned >= MaxTotalSpawnedItems)
                {
                    results.Add(new { prefabId = childPrefab.Identifier.Value, ok = false, error = $"Exceeded max spawned items ({MaxTotalSpawnedItems})." });
                    break;
                }

                var child = new Item(childPrefab, parentItem.Position, sub);
                if (spec.Condition.HasValue) child.Condition = spec.Condition.Value;
                if (spec.Tags is not null) child.Tags = spec.Tags;

                if (spec.ComponentProperties is { Count: > 0 })
                {
                    ItemComponentPropertyHelper.ApplyToSpawnedItem(child, spec.ComponentProperties, mapper);
                }

                List<object>? grandChildren = null;
                if (spec.ContainedItems is { Count: > 0 })
                {
                    grandChildren = SpawnNestedItems(
                        child, spec.ContainedItems, sub, mapper, createdItems, containersNeedingPositionSync, ref totalSpawned, depth + 1);
                }

                if (!InventoryEditHelper.TryPutItem(child, parentContainer, spec.SlotIndex, spec.Force, out var childSlot, out var putErr, deferPositionUpdate: true))
                {
                    foreach (var gc in child.ContainedItems.ToList())
                    {
                        if (gc is { Removed: false }) gc.Remove();
                    }
                    child.Remove();
                    results.Add(new { prefabId = childPrefab.Identifier.Value, ok = false, error = putErr });
                    break;
                }

                containersNeedingPositionSync.Add(parentContainer);
                createdItems.Add(child);
                totalSpawned++;

                results.Add(new
                {
                    itemId = child.ID,
                    prefabId = childPrefab.Identifier.Value,
                    slotIndex = childSlot,
                    containedItems = grandChildren is { Count: > 0 } ? grandChildren : null
                });
            }
        }

        return results;
    }

    private static void RecordSpawnUndo(List<Item> createdItems, List<IMcpUndoAction> undoActions)
    {
        for (var i = 0; i < createdItems.Count; i++)
        {
            var it = createdItems[i];
            undoActions.Add(InventoryEditHelper.CreateCascadeSafeRemoveUndo(
                it,
                $"Remove spawned inventory item #{it.ID} ({it.Prefab?.Identifier.Value ?? it.Name})"));
        }
    }

    private static bool ValidateNestedPrefabsDryRun(List<NestedSpawnSpec> specs, out string? error, int depth = 1)
    {
        error = null;
        if (depth > InventoryEditHelper.MaxNestedDepth)
        {
            error = $"Nested containedItems exceeds max depth {InventoryEditHelper.MaxNestedDepth}.";
            return false;
        }

        foreach (var s in specs)
        {
            if (!ItemPrefab.Prefabs.TryGet(s.PrefabId.ToIdentifier(), out var prefab) || prefab is null)
            {
                error = $"Nested ItemPrefab '{s.PrefabId}' not found.";
                return false;
            }
            if (s.ContainedItems is { Count: > 0 } && !ValidateNestedPrefabsDryRun(s.ContainedItems, out error, depth + 1))
            {
                return false;
            }
        }
        return true;
    }

    private static (bool Ok, object Result) HandleMoveInto(
        int index,
        InventoryOp op,
        Submarine sub,
        bool dryRun,
        List<IMcpUndoAction> undoActions,
        HashSet<MapEntity> modifiedContainerItems,
        HashSet<ItemContainer> containersNeedingPositionSync)
    {
        if (!op.ItemId.HasValue || !op.ContainerItemId.HasValue)
        {
            return (false, new { index, action = op.Action, ok = false, error = "move_into requires 'itemId' and 'containerItemId'." });
        }

        var item = SubEditorContext.FindItemById(sub, op.ItemId.Value);
        if (item is null || item.Removed)
        {
            return (false, new { index, action = op.Action, ok = false, error = $"Item {op.ItemId.Value} not found." });
        }

        var containerItem = SubEditorContext.FindItemById(sub, op.ContainerItemId.Value);
        if (containerItem is null || containerItem.Removed)
        {
            return (false, new { index, action = op.Action, ok = false, error = $"Container item {op.ContainerItemId.Value} not found." });
        }

        if (!InventoryEditHelper.TryResolveContainer(containerItem, op.ContainerIndex, out var targetContainer, out var contErr) || targetContainer is null)
        {
            return (false, new { index, action = op.Action, ok = false, error = contErr });
        }

        if (dryRun)
        {
            if (!op.Force)
            {
                if (op.SlotIndex.HasValue && !targetContainer.CanBeContained(item, op.SlotIndex.Value))
                {
                    return (false, new { index, action = op.Action, ok = false, error = $"Item {item.ID} cannot be placed in slot {op.SlotIndex.Value} of container {containerItem.ID}." });
                }
                if (!op.SlotIndex.HasValue && !targetContainer.CanBeContained(item))
                {
                    return (false, new { index, action = op.Action, ok = false, error = $"Item {item.ID} cannot be contained in container {containerItem.ID}." });
                }
            }
            return (true, new { index, action = op.Action, ok = true, itemId = item.ID, containerItemId = containerItem.ID });
        }

        var prevParentContainer = (item.ParentInventory as ItemInventory)?.Container;
        var prevSlot = prevParentContainer?.Inventory?.FindIndex(item) ?? -1;
        var prevWorldPos = item.Position;

        InventoryEditHelper.DetachFromParentInventory(item);

        if (!InventoryEditHelper.TryPutItem(item, targetContainer, op.SlotIndex, op.Force, out var assignedSlot, out var putErr, deferPositionUpdate: true))
        {
            if (prevParentContainer is not null)
            {
                InventoryEditHelper.TryPutItem(item, prevParentContainer, prevSlot >= 0 ? prevSlot : null, force: true, out _, out _);
            }
            else
            {
                InventoryEditHelper.PlaceInWorld(item, prevWorldPos);
            }
            return (false, new { index, action = op.Action, ok = false, error = putErr });
        }

        modifiedContainerItems.Add(containerItem);
        containersNeedingPositionSync.Add(targetContainer);
        if (prevParentContainer?.Item is not null) modifiedContainerItems.Add(prevParentContainer.Item);

        var capturedItem = item;
        undoActions.Add(new DelegateUndoAction(
            $"Restore moved item #{capturedItem.ID}",
            () =>
            {
                if (capturedItem.Removed)
                {
                    return new UndoActionOutcome(false, string.Empty, $"Item #{capturedItem.ID} was removed.");
                }
                InventoryEditHelper.DetachFromParentInventory(capturedItem);
                if (prevParentContainer is { Item.Removed: false })
                {
                    InventoryEditHelper.TryPutItem(capturedItem, prevParentContainer, prevSlot >= 0 ? prevSlot : null, force: true, out _, out _);
                    return new UndoActionOutcome(true, $"Restored item #{capturedItem.ID} into #{prevParentContainer.Item.ID}.");
                }
                InventoryEditHelper.PlaceInWorld(capturedItem, prevWorldPos);
                return new UndoActionOutcome(true, $"Restored item #{capturedItem.ID} to world.");
            }));

        return (true, new
        {
            index,
            action = op.Action,
            ok = true,
            itemId = item.ID,
            containerItemId = containerItem.ID,
            slotIndex = assignedSlot
        });
    }

    private static (bool Ok, object Result) HandleRemoveFrom(
        int index,
        InventoryOp op,
        Submarine sub,
        CoordinateMapper mapper,
        bool dryRun,
        List<IMcpUndoAction> undoActions,
        HashSet<MapEntity> modifiedContainerItems)
    {
        if (!op.ItemId.HasValue)
        {
            return (false, new { index, action = op.Action, ok = false, error = "remove_from requires 'itemId'." });
        }

        var item = SubEditorContext.FindItemById(sub, op.ItemId.Value);
        if (item is null || item.Removed)
        {
            return (false, new { index, action = op.Action, ok = false, error = $"Item {op.ItemId.Value} not found." });
        }

        var parentContainer = (item.ParentInventory as ItemInventory)?.Container;
        if (parentContainer is null)
        {
            return (false, new { index, action = op.Action, ok = false, error = $"Item {item.ID} ({item.Name}) is not inside any ItemContainer." });
        }

        var deleteItem = op.Delete ?? false;
        var dropNativePos = op.Position.HasValue
            ? mapper.ToNativeVector2(op.Position.Value)
            : parentContainer.Item.Position;

        if (dryRun)
        {
            return (true, new
            {
                index,
                action = op.Action,
                ok = true,
                itemId = item.ID,
                fromContainerItemId = parentContainer.Item.ID,
                deleted = deleteItem,
                position = deleteItem ? (Point2Dto?)null : mapper.FromNativePoint(dropNativePos)
            });
        }

        var prevSlot = parentContainer.Inventory?.FindIndex(item) ?? -1;
        modifiedContainerItems.Add(parentContainer.Item);

        if (!deleteItem)
        {
            InventoryEditHelper.PlaceInWorld(item, dropNativePos);

            var capturedItem = item;
            var capturedContainer = parentContainer;
            undoActions.Add(new DelegateUndoAction(
                $"Return extracted item #{capturedItem.ID} to #{capturedContainer.Item.ID}",
                () =>
                {
                    if (capturedItem.Removed || capturedContainer.Item.Removed)
                    {
                        return new UndoActionOutcome(false, string.Empty, "Item or container was removed.");
                    }
                    InventoryEditHelper.DetachFromParentInventory(capturedItem);
                    InventoryEditHelper.TryPutItem(capturedItem, capturedContainer, prevSlot >= 0 ? prevSlot : null, force: true, out _, out _);
                    return new UndoActionOutcome(true, $"Returned item #{capturedItem.ID}.");
                }));

            return (true, new
            {
                index,
                action = op.Action,
                ok = true,
                itemId = item.ID,
                fromContainerItemId = parentContainer.Item.ID,
                deleted = false,
                position = mapper.FromNativePoint(item.Position)
            });
        }

        var snapshot = CaptureDeletedContainedItem(item, parentContainer, prevSlot);
        InventoryEditHelper.DetachFromParentInventory(item);
        MapEntity.SelectedList?.Remove(item);
        item.Remove();

        undoActions.Add(CreateRecreateContainedItemUndo(sub, snapshot));

        return (true, new
        {
            index,
            action = op.Action,
            ok = true,
            itemId = snapshot.OriginalItemId,
            fromContainerItemId = parentContainer.Item.ID,
            deleted = true
        });
    }

    private static (bool Ok, object Result) HandleClear(
        int index,
        InventoryOp op,
        Submarine sub,
        CoordinateMapper mapper,
        bool dryRun,
        List<IMcpUndoAction> undoActions,
        HashSet<MapEntity> modifiedContainerItems)
    {
        if (!op.ContainerItemId.HasValue)
        {
            return (false, new { index, action = op.Action, ok = false, error = "clear requires 'containerItemId'." });
        }

        var containerItem = SubEditorContext.FindItemById(sub, op.ContainerItemId.Value);
        if (containerItem is null || containerItem.Removed)
        {
            return (false, new { index, action = op.Action, ok = false, error = $"Container item {op.ContainerItemId.Value} not found." });
        }

        if (!InventoryEditHelper.TryResolveContainer(containerItem, op.ContainerIndex, out var container, out var contErr) || container is null)
        {
            return (false, new { index, action = op.Action, ok = false, error = contErr });
        }

        var matched = new List<Item>();
        if (container.Inventory?.AllItems is { } allItems)
        {
            foreach (var ci in allItems)
            {
                if (ci is null || ci.Removed) continue;
                if (op.PrefabIds is { Count: > 0 } && !op.PrefabIds.Contains(ci.Prefab?.Identifier.Value ?? string.Empty))
                {
                    continue;
                }
                if (op.TagsAny is { Count: > 0 } && !SubEditorContext.ItemHasAnyTag(ci, op.TagsAny))
                {
                    continue;
                }
                matched.Add(ci);
            }
        }

        var deleteItems = op.Delete ?? true;
        var dropNativePos = op.Position.HasValue
            ? mapper.ToNativeVector2(op.Position.Value)
            : containerItem.Position;

        if (dryRun)
        {
            return (true, new
            {
                index,
                action = op.Action,
                ok = true,
                containerItemId = containerItem.ID,
                matchedCount = matched.Count,
                matchedItemIds = matched.Select(m => m.ID).ToArray(),
                deleted = deleteItems
            });
        }

        var affectedIds = new List<ushort>(matched.Count);
        for (var m = 0; m < matched.Count; m++)
        {
            var ci = matched[m];
            var prevSlot = container.Inventory?.FindIndex(ci) ?? -1;
            affectedIds.Add(ci.ID);

            if (deleteItems)
            {
                var snapshot = CaptureDeletedContainedItem(ci, container, prevSlot);
                InventoryEditHelper.DetachFromParentInventory(ci);
                MapEntity.SelectedList?.Remove(ci);
                ci.Remove();
                undoActions.Add(CreateRecreateContainedItemUndo(sub, snapshot));
            }
            else
            {
                InventoryEditHelper.PlaceInWorld(ci, dropNativePos);
                var capturedCi = ci;
                var capturedContainer = container;
                undoActions.Add(new DelegateUndoAction(
                    $"Return cleared item #{capturedCi.ID} to #{capturedContainer.Item.ID}",
                    () =>
                    {
                        if (capturedCi.Removed || capturedContainer.Item.Removed)
                        {
                            return new UndoActionOutcome(false, string.Empty, "Item or container was removed.");
                        }
                        InventoryEditHelper.DetachFromParentInventory(capturedCi);
                        InventoryEditHelper.TryPutItem(capturedCi, capturedContainer, prevSlot >= 0 ? prevSlot : null, force: true, out _, out _);
                        return new UndoActionOutcome(true, $"Returned item #{capturedCi.ID}.");
                    }));
            }
        }

        if (matched.Count > 0)
        {
            modifiedContainerItems.Add(containerItem);
        }

        return (true, new
        {
            index,
            action = op.Action,
            ok = true,
            containerItemId = containerItem.ID,
            clearedCount = affectedIds.Count,
            clearedItemIds = affectedIds,
            deleted = deleteItems
        });
    }

    private static DeletedContainedItemSnapshot CaptureDeletedContainedItem(Item item, ItemContainer parentContainer, int slot)
    {
        return new DeletedContainedItemSnapshot(
            OriginalItemId: item.ID,
            Prefab: item.Prefab,
            Condition: item.Condition,
            Tags: item.Tags,
            ParentContainer: parentContainer,
            SlotIndex: slot);
    }

    private static IMcpUndoAction CreateRecreateContainedItemUndo(Submarine sub, DeletedContainedItemSnapshot snap)
    {
        return new DelegateUndoAction(
            $"Recreate '{snap.Prefab?.Identifier.Value}' in container #{snap.ParentContainer.Item.ID}",
            () =>
            {
                if (snap.ParentContainer.Item.Removed || snap.Prefab is null)
                {
                    return new UndoActionOutcome(false, string.Empty, "Parent container was removed or prefab unavailable.");
                }
                var recreated = new Item(snap.Prefab, snap.ParentContainer.Item.Position, sub)
                {
                    Condition = snap.Condition
                };
                if (!string.IsNullOrEmpty(snap.Tags)) recreated.Tags = snap.Tags;
                InventoryEditHelper.TryPutItem(recreated, snap.ParentContainer, snap.SlotIndex >= 0 ? snap.SlotIndex : null, force: true, out _, out _);
                return new UndoActionOutcome(true, $"Recreated '{snap.Prefab.Identifier.Value}' (#{recreated.ID}).");
            });
    }

    private static bool TryParseOperations(JsonElement root, out List<InventoryOp> ops, out string? error)
    {
        ops = [];
        error = null;

        if (!root.TryGetProperty("operations", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            error = "Missing required array parameter 'operations'.";
            return false;
        }

        var count = arr.GetArrayLength();
        if (count < 1 || count > MaxOperations)
        {
            error = $"Parameter 'operations' must contain between 1 and {MaxOperations} entries (got {count}).";
            return false;
        }

        ops = new List<InventoryOp>(count);
        var estimatedSpawns = 0;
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
                !JsonArgHelper.TryGetOptionalUShort(elem, "containerItemId", out var containerItemId, out error) ||
                !JsonArgHelper.TryGetInt(elem, "containerIndex", 0, 0, 16, out var containerIndex, out error) ||
                !JsonArgHelper.TryGetOptionalUShort(elem, "itemId", out var itemId, out error) ||
                !JsonArgHelper.TryGetString(elem, "prefabId", out var prefabId, out error) ||
                !JsonArgHelper.TryGetInt(elem, "count", 1, 1, MaxCountPerOp, out var itemCount, out error) ||
                !TryGetOptionalInt(elem, "slotIndex", 0, 255, out var slotIndex, out error) ||
                !JsonArgHelper.TryGetOptionalFloatInRange(elem, "condition", 0f, 10000f, out var condition, out error) ||
                !JsonArgHelper.TryGetString(elem, "tags", out var tags, out error) ||
                !ItemComponentPropertyHelper.TryParseComponentProperties(elem, out var compProps, out error) ||
                !TryParseNestedList(elem, out var containedItems, out error, depth: 1) ||
                !JsonArgHelper.TryGetBool(elem, "force", false, out var force, out error) ||
                !JsonArgHelper.TryGetOptionalBool(elem, "delete", out var deleteOpt, out error) ||
                !TryGetOptionalPosition(elem, "position", out var posOpt, out error) ||
                !JsonArgHelper.TryGetStringSet(elem, "prefabIds", out var prefabIds, out error) ||
                !JsonArgHelper.TryGetStringSet(elem, "tagsAny", out var tagsAny, out error))
            {
                error = $"operations[{idx}]: {error}";
                return false;
            }

            if (string.IsNullOrEmpty(action))
            {
                error = $"operations[{idx}]: missing required parameter 'action'.";
                return false;
            }

            if (string.Equals(action, "spawn_into", StringComparison.Ordinal))
            {
                estimatedSpawns += EstimateSpawnCount(itemCount, containedItems);
                if (estimatedSpawns > MaxTotalSpawnedItems)
                {
                    error = $"Total planned spawned items ({estimatedSpawns}) exceeds limit ({MaxTotalSpawnedItems}). Split into smaller batches.";
                    return false;
                }
            }

            ops.Add(new InventoryOp(
                Action: action,
                ContainerItemId: containerItemId,
                ContainerIndex: containerIndex,
                ItemId: itemId,
                PrefabId: string.IsNullOrWhiteSpace(prefabId) ? null : prefabId.Trim(),
                Count: itemCount,
                SlotIndex: slotIndex,
                Condition: condition,
                Tags: tags,
                ComponentProperties: compProps,
                ContainedItems: containedItems,
                Force: force,
                Delete: deleteOpt,
                Position: posOpt,
                PrefabIds: prefabIds,
                TagsAny: tagsAny));
            idx++;
        }

        return true;
    }

    private static int EstimateSpawnCount(int count, List<NestedSpawnSpec>? nested)
    {
        if (nested is null || nested.Count == 0) return count;
        var childrenPerItem = 0;
        for (var i = 0; i < nested.Count; i++)
        {
            childrenPerItem += EstimateSpawnCount(nested[i].Count, nested[i].ContainedItems);
            if (childrenPerItem > MaxTotalSpawnedItems) return MaxTotalSpawnedItems + 1;
        }
        return (int)Math.Min((long)count * (1L + childrenPerItem), MaxTotalSpawnedItems + 1);
    }

    private static bool TryParseNestedList(
        JsonElement obj,
        out List<NestedSpawnSpec>? nested,
        out string? error,
        int depth)
    {
        nested = null;
        error = null;

        if (!obj.TryGetProperty("containedItems", out var prop) || prop.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (depth > InventoryEditHelper.MaxNestedDepth)
        {
            error = $"containedItems nesting exceeds maximum depth of {InventoryEditHelper.MaxNestedDepth}.";
            return false;
        }

        if (prop.ValueKind != JsonValueKind.Array)
        {
            error = "'containedItems' must be an array of item specifications.";
            return false;
        }

        var list = new List<NestedSpawnSpec>();
        var idx = 0;
        foreach (var elem in prop.EnumerateArray())
        {
            if (elem.ValueKind != JsonValueKind.Object)
            {
                error = $"containedItems[{idx}] must be a JSON object.";
                return false;
            }

            if (!JsonArgHelper.ValidateAllowedProperties(elem, AllowedNestedArgs, out error) ||
                !JsonArgHelper.TryGetString(elem, "prefabId", out var prefabId, out error) ||
                !JsonArgHelper.TryGetInt(elem, "count", 1, 1, MaxCountPerOp, out var count, out error) ||
                !TryGetOptionalInt(elem, "slotIndex", 0, 255, out var slotIndex, out error) ||
                !JsonArgHelper.TryGetInt(elem, "containerIndex", 0, 0, 16, out var containerIndex, out error) ||
                !JsonArgHelper.TryGetOptionalFloatInRange(elem, "condition", 0f, 10000f, out var condition, out error) ||
                !JsonArgHelper.TryGetString(elem, "tags", out var tags, out error) ||
                !ItemComponentPropertyHelper.TryParseComponentProperties(elem, out var compProps, out error) ||
                !JsonArgHelper.TryGetBool(elem, "force", false, out var force, out error) ||
                !TryParseNestedList(elem, out var children, out error, depth + 1))
            {
                error = $"containedItems[{idx}]: {error}";
                return false;
            }

            if (string.IsNullOrWhiteSpace(prefabId))
            {
                error = $"containedItems[{idx}]: missing required 'prefabId'.";
                return false;
            }

            list.Add(new NestedSpawnSpec(
                prefabId.Trim(),
                count,
                slotIndex,
                containerIndex,
                condition,
                tags,
                compProps,
                force,
                children));
            idx++;
        }

        nested = list.Count > 0 ? list : null;
        return true;
    }

    private static bool TryGetOptionalInt(JsonElement obj, string name, int min, int max, out int? value, out string? error)
    {
        value = null;
        error = null;
        if (!obj.TryGetProperty(name, out var prop) || prop.ValueKind == JsonValueKind.Null) return true;
        if (prop.ValueKind != JsonValueKind.Number || !prop.TryGetInt32(out var v) || v < min || v > max)
        {
            error = $"Parameter '{name}' must be an integer between {min} and {max}.";
            return false;
        }
        value = v;
        return true;
    }

    private static bool TryGetOptionalPosition(JsonElement obj, string name, out Vector2? value, out string? error)
    {
        value = null;
        error = null;
        if (!obj.TryGetProperty(name, out var prop) || prop.ValueKind == JsonValueKind.Null) return true;
        if (prop.ValueKind != JsonValueKind.Object ||
            !prop.TryGetProperty("x", out var xp) || xp.ValueKind != JsonValueKind.Number || !xp.TryGetSingle(out var x) || float.IsNaN(x) || float.IsInfinity(x) ||
            !prop.TryGetProperty("y", out var yp) || yp.ValueKind != JsonValueKind.Number || !yp.TryGetSingle(out var y) || float.IsNaN(y) || float.IsInfinity(y))
        {
            error = $"Parameter '{name}' must be an object with finite numeric 'x' and 'y'.";
            return false;
        }
        value = new Vector2(x, y);
        return true;
    }

    private sealed record NestedSpawnSpec(
        string PrefabId,
        int Count,
        int? SlotIndex,
        int ContainerIndex,
        float? Condition,
        string? Tags,
        List<ItemComponentPropertyHelper.ComponentPropertySpec>? ComponentProperties,
        bool Force,
        List<NestedSpawnSpec>? ContainedItems);

    private sealed record InventoryOp(
        string Action,
        ushort? ContainerItemId,
        int ContainerIndex,
        ushort? ItemId,
        string? PrefabId,
        int Count,
        int? SlotIndex,
        float? Condition,
        string? Tags,
        List<ItemComponentPropertyHelper.ComponentPropertySpec>? ComponentProperties,
        List<NestedSpawnSpec>? ContainedItems,
        bool Force,
        bool? Delete,
        Vector2? Position,
        HashSet<string>? PrefabIds,
        HashSet<string>? TagsAny);

    private sealed record DeletedContainedItemSnapshot(
        ushort OriginalItemId,
        ItemPrefab? Prefab,
        float Condition,
        string? Tags,
        ItemContainer ParentContainer,
        int SlotIndex);
}
