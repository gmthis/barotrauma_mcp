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
/// Spawns one or more Item entities on the currently loaded submarine in the Submarine Editor:
/// at absolute coordinates, relative to an anchor entity (direction/gap/align/offset/chaining),
/// or directly inside a container (containerItemId), with dryRun and McpUndoManager rollback.
/// </summary>
public sealed class SubSpawnItemTool : IMcpTool
{
    private const int MaxItemsPerCall = 100;

    private static readonly HashSet<string> AllowedTopLevelArgs = new(StringComparer.Ordinal)
    {
        "anchorEntityId",
        "dryRun",
        "stopOnError",
        "selectSpawned",
        "coordinateSpace",
        "items"
    };

    private static readonly HashSet<string> AllowedItemArgs = new(StringComparer.Ordinal)
    {
        "prefabId",
        "position",
        "direction",
        "gap",
        "align",
        "offset",
        "chainFromPrevious",
        "size",
        "width",
        "height",
        "allowNonResizableOverride",
        "scale",
        "rotation",
        "tags",
        "layer",
        "hiddenInGame",
        "nonInteractable",
        "flippedX",
        "flippedY",
        "componentProperties",
        "containerItemId",
        "containerIndex",
        "slotIndex",
        "count",
        "condition",
        "force"
    };

    private static readonly HashSet<string> AllowedSizeArgs = new(StringComparer.Ordinal)
    {
        "width",
        "height"
    };

    private static readonly JsonElement Schema = DelegateMcpTool.ParseSchema(
        """
        {
          "type": "object",
          "properties": {
            "anchorEntityId": { "type": "integer", "minimum": 0, "maximum": 65535, "description": "Optional anchor entity ID for relative placement (direction/gap/align/offset/chainFromPrevious)." },
            "dryRun": { "type": "boolean", "description": "Validate only (default false)." },
            "stopOnError": { "type": "boolean", "description": "Stop on first error (default false)." },
            "selectSpawned": { "type": "boolean", "description": "Select newly spawned items (default false)." },
            "coordinateSpace": { "type": "string", "enum": ["default", "mapped", "native"] },
            "items": {
              "type": "array",
              "minItems": 1,
              "maxItems": 100,
              "items": {
                "type": "object",
                "properties": {
                  "prefabId": { "type": "string", "description": "ItemPrefab ID (discover via baro_search_prefabs)." },
                  "position": {
                    "type": "object",
                    "properties": { "x": { "type": "number" }, "y": { "type": "number" } },
                    "required": ["x", "y"],
                    "additionalProperties": false,
                    "description": "Absolute Y-up center (required unless anchorEntityId or containerItemId is set)."
                  },
                  "direction": {
                    "type": "string",
                    "enum": ["center", "right", "left", "above", "below", "top_left", "top_right", "bottom_left", "bottom_right"],
                    "description": "Relative side of anchorEntityId (default center)."
                  },
                  "gap": { "type": "number", "minimum": -2000, "maximum": 2000, "description": "Pixel margin from anchor edge." },
                  "align": { "type": "string", "enum": ["center", "top", "bottom", "left", "right"] },
                  "offset": {
                    "type": "object",
                    "properties": { "x": { "type": "number" }, "y": { "type": "number" } },
                    "required": ["x", "y"],
                    "additionalProperties": false,
                    "description": "Extra (dx, dy) offset in relative anchor mode."
                  },
                  "chainFromPrevious": { "type": "boolean", "description": "Anchor to previously spawned item in batch." },
                  "size": {
                    "type": "object",
                    "properties": {
                      "width": { "type": "number", "minimum": 1, "maximum": 100000 },
                      "height": { "type": "number", "minimum": 1, "maximum": 100000 }
                    },
                    "additionalProperties": false,
                    "description": "Optional dimensions for resizable items (mutually exclusive with shorthand width/height)."
                  },
                  "width": { "type": "number", "minimum": 1, "maximum": 100000 },
                  "height": { "type": "number", "minimum": 1, "maximum": 100000 },
                  "allowNonResizableOverride": { "type": "boolean" },
                  "scale": { "type": "number", "minimum": 0.05, "maximum": 10.0 },
                  "rotation": { "type": "number", "minimum": -360, "maximum": 360 },
                  "tags": { "type": "string" },
                  "layer": { "type": "string" },
                  "hiddenInGame": { "type": "boolean" },
                  "nonInteractable": { "type": "boolean" },
                  "flippedX": { "type": "boolean" },
                  "flippedY": { "type": "boolean" },
                  "componentProperties": { "type": "object", "description": "Inline component/Item properties keyed by class name (e.g. {\"Pump\":{\"MaxFlow\":500}})." },
                  "containerItemId": { "type": "integer", "minimum": 0, "maximum": 65535, "description": "Spawn directly inside this ItemContainer ID." },
                  "containerIndex": { "type": "integer", "minimum": 0, "maximum": 16 },
                  "slotIndex": { "type": "integer", "minimum": 0, "maximum": 255 },
                  "count": { "type": "integer", "minimum": 1, "maximum": 64, "description": "Copies for containerItemId (default 1)." },
                  "condition": { "type": "number", "minimum": 0, "maximum": 10000 },
                  "force": { "type": "boolean", "description": "Bypass ContainableRestrictions." }
                },
                "required": ["prefabId"],
                "additionalProperties": false
              }
            }
          },
          "required": ["items"],
          "additionalProperties": false
        }
        """);

    private readonly IMainThreadDispatcher _dispatcher;
    private readonly McpUndoManager _undoManager;
    private readonly Func<ModRuntimeConfig> _configProvider;
    private readonly Action<string> _logInfo;

    public string Name => "sub_spawn_item";
    public string Description => "Spawn Item entities at absolute coordinates, relative to an anchorEntityId (direction/gap/align/offset/chaining), or directly inside a container (containerItemId), with resizable width/height, inline componentProperties, dryRun, and mcp_undo.";
    public JsonElement InputSchema => Schema;

    public SubSpawnItemTool(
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
            !JsonArgHelper.TryGetOptionalUShort(argsObj, "anchorEntityId", out var anchorEntityId, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "dryRun", false, out var dryRun, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "stopOnError", false, out var stopOnError, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "selectSpawned", false, out var selectSpawned, out err) ||
            !JsonArgHelper.TryGetCoordinateSpace(argsObj, out var coordinateSpace, out err))
        {
            return McpToolCallResult.Error(err ?? "Invalid arguments.");
        }

        if (!TryParseItems(argsObj, anchorEntityId.HasValue, out var specs, out err))
        {
            return McpToolCallResult.Error(err ?? "Invalid 'items' parameter.");
        }

        var (payload, error) = await _dispatcher.InvokeAsync(
            () => ExecuteOnMainThread(anchorEntityId, specs, dryRun, stopOnError, selectSpawned, coordinateSpace),
            cancellationToken).ConfigureAwait(false);

        return error is not null
            ? McpToolCallResult.Error(error)
            : McpToolCallResult.Json(payload!);
    }

    private (object? Payload, string? Error) ExecuteOnMainThread(
        ushort? anchorEntityId,
        List<SpawnSpec> specs,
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

        MapEntity? anchor = null;
        BoundsDto baseAnchorBounds = default;
        BoundsDto currentChainBounds = default;
        if (anchorEntityId.HasValue)
        {
            anchor = SubEditorContext.FindEntityById(sub, anchorEntityId.Value);
            if (anchor is null || anchor.Removed)
            {
                return (null, $"Anchor entity {anchorEntityId.Value} was not found on submarine '{sub.Info?.Name ?? "Unnamed"}'.");
            }
            baseAnchorBounds = SubEditorContext.ToBoundsDto(anchor.Rect);
            currentChainBounds = baseAnchorBounds;
        }

        var needsWorldHulls = false;
        for (var i = 0; i < specs.Count; i++)
        {
            if (!specs[i].ContainerItemId.HasValue)
            {
                needsWorldHulls = true;
                break;
            }
        }

        List<HullBoundsEntry> hullEntries = [];
        HashSet<ushort> validHullIds = [];
        if (needsWorldHulls)
        {
            var hulls = SubEditorContext.GetHullsUnsorted(sub);
            (hullEntries, validHullIds) = SubEditorContext.BuildHullLookup(hulls);
        }

        var modifiedContainers = new HashSet<MapEntity>();
        var containersNeedingPositionSync = new HashSet<ItemContainer>();
        var results = new List<object>(specs.Count);
        var undoActions = new List<IMcpUndoAction>();
        var spawnedItems = new List<Item>();
        var defaultLayerItems = new List<Item>();

        var succeeded = 0;
        var failed = 0;
        var skipped = 0;

        for (var i = 0; i < specs.Count; i++)
        {
            var spec = specs[i];

            if (!ItemPrefab.Prefabs.TryGet(spec.PrefabId.ToIdentifier(), out var prefab) || prefab is null)
            {
                failed++;
                results.Add(new
                {
                    index = i,
                    prefabId = spec.PrefabId,
                    ok = false,
                    error = $"ItemPrefab '{spec.PrefabId}' was not found. Use baro_search_prefabs."
                });
                if (stopOnError)
                {
                    skipped = specs.Count - (i + 1);
                    break;
                }
                continue;
            }

            // Branch A: Spawn directly into a container
            if (spec.ContainerItemId.HasValue)
            {
                var containerItem = SubEditorContext.FindItemById(sub, spec.ContainerItemId.Value);
                if (containerItem is null || containerItem.Removed)
                {
                    failed++;
                    results.Add(new
                    {
                        index = i,
                        prefabId = prefab.Identifier.Value,
                        ok = false,
                        error = $"Container item {spec.ContainerItemId.Value} was not found."
                    });
                    if (stopOnError) { skipped = specs.Count - (i + 1); break; }
                    continue;
                }

                if (!InventoryEditHelper.TryResolveContainer(containerItem, spec.ContainerIndex, out var container, out var contErr) || container is null)
                {
                    failed++;
                    results.Add(new { index = i, prefabId = prefab.Identifier.Value, ok = false, error = contErr });
                    if (stopOnError) { skipped = specs.Count - (i + 1); break; }
                    continue;
                }

                if (!InventoryEditHelper.ValidatePutPrefabForDryRun(prefab, container, spec.SlotIndex, spec.Count, spec.Condition, spec.Force, out var capErr))
                {
                    failed++;
                    results.Add(new { index = i, prefabId = prefab.Identifier.Value, ok = false, error = capErr });
                    if (stopOnError) { skipped = specs.Count - (i + 1); break; }
                    continue;
                }

                if (dryRun)
                {
                    var dryPropResults = spec.ComponentProperties is { Count: > 0 }
                        ? ItemComponentPropertyHelper.ValidateForDryRun(prefab, spec.ComponentProperties)
                        : null;
                    if (dryPropResults is not null && dryPropResults.Any(r => !r.Ok))
                    {
                        failed++;
                        results.Add(new
                        {
                            index = i,
                            ok = false,
                            prefabId = prefab.Identifier.Value,
                            error = "componentProperties validation failed.",
                            propertyResults = dryPropResults
                        });
                        if (stopOnError) { skipped = specs.Count - (i + 1); break; }
                        continue;
                    }

                    succeeded++;
                    results.Add(new
                    {
                        index = i,
                        ok = true,
                        prefabId = prefab.Identifier.Value,
                        containerItemId = containerItem.ID,
                        slotIndex = spec.SlotIndex,
                        count = spec.Count
                    });
                    continue;
                }

                var insertedEntries = new List<object>(spec.Count);
                string? insertFailure = null;
                for (var c = 0; c < spec.Count; c++)
                {
                    var cItem = new Item(prefab, containerItem.Position, sub);
                    if (spec.Condition.HasValue) cItem.Condition = spec.Condition.Value;
                    if (spec.Tags is not null) cItem.Tags = spec.Tags;
                    if (spec.Layer is not null) cItem.Layer = spec.Layer;
                    if (spec.HiddenInGame.HasValue) cItem.HiddenInGame = spec.HiddenInGame.Value;
                    if (spec.NonInteractable.HasValue) cItem.NonInteractable = spec.NonInteractable.Value;

                    List<ItemComponentPropertyHelper.SpawnPropertyResultDto>? cProps = null;
                    if (spec.ComponentProperties is { Count: > 0 })
                    {
                        cProps = ItemComponentPropertyHelper.ApplyToSpawnedItem(cItem, spec.ComponentProperties, mapper);
                    }

                    if (!InventoryEditHelper.TryPutItem(cItem, container, spec.SlotIndex, spec.Force, out var assignedSlot, out var putErr, deferPositionUpdate: true))
                    {
                        cItem.Remove();
                        insertFailure = putErr;
                        break;
                    }

                    spawnedItems.Add(cItem);
                    undoActions.Add(InventoryEditHelper.CreateCascadeSafeRemoveUndo(
                        cItem,
                        $"Remove spawned container item #{cItem.ID} ({prefab.Identifier.Value})"));

                    insertedEntries.Add(new
                    {
                        itemId = cItem.ID,
                        slotIndex = assignedSlot,
                        propertyResults = cProps is { Count: > 0 } ? cProps : null
                    });
                }

                if (insertedEntries.Count > 0)
                {
                    modifiedContainers.Add(containerItem);
                    containersNeedingPositionSync.Add(container);
                }

                if (insertFailure is not null)
                {
                    failed++;
                    results.Add(new
                    {
                        index = i,
                        ok = false,
                        prefabId = prefab.Identifier.Value,
                        containerItemId = containerItem.ID,
                        insertedCount = insertedEntries.Count,
                        inserted = insertedEntries,
                        error = insertFailure
                    });
                    if (stopOnError) { skipped = specs.Count - (i + 1); break; }
                    continue;
                }

                succeeded++;
                results.Add(new
                {
                    index = i,
                    ok = true,
                    prefabId = prefab.Identifier.Value,
                    containerItemId = containerItem.ID,
                    spawnedCount = insertedEntries.Count,
                    inserted = insertedEntries
                });
                continue;
            }

            // Branch B: World coordinate or Anchor-relative spawn
            var spriteSize = prefab.Sprite?.size ?? Vector2.Zero;
            var metrics = new ItemSpawnGeometryHelper.ItemPrefabMetrics(
                PrefabId: prefab.Identifier.Value,
                SizeX: spriteSize.X > 0f ? spriteSize.X : prefab.Size.X,
                SizeY: spriteSize.Y > 0f ? spriteSize.Y : prefab.Size.Y,
                DefaultScale: prefab.Scale,
                MinScale: prefab.MinScale,
                MaxScale: prefab.MaxScale,
                ResizeHorizontal: prefab.ResizeHorizontal,
                ResizeVertical: prefab.ResizeVertical);

            var useRelativeAnchor = !spec.Position.HasValue && anchor is not null;
            var refBounds = spec.ChainFromPrevious ? currentChainBounds : baseAnchorBounds;
            Vector2 nativePos;
            if (useRelativeAnchor)
            {
                var effScale = spec.Scale ?? prefab.Scale;
                var estW = spec.Width ?? (metrics.SizeX * effScale);
                var estH = spec.Height ?? (metrics.SizeY * effScale);
                var targetCenter = RelativePlacement.ComputeTargetCenter(
                    refBounds, estW, estH, spec.Direction, spec.Gap, spec.Align, spec.Offset.X, spec.Offset.Y);
                nativePos = new Vector2(targetCenter.X, targetCenter.Y);
            }
            else
            {
                nativePos = mapper.ToNativeVector2(spec.Position!.Value);
            }

            if (!ItemSpawnGeometryHelper.TryPlanSpawn(
                    metrics,
                    new Point2Dto(nativePos.X, nativePos.Y),
                    spec.Width,
                    spec.Height,
                    spec.Scale,
                    spec.AllowNonResizableOverride,
                    out var plan,
                    out var planError) || plan is null)
            {
                failed++;
                results.Add(new
                {
                    index = i,
                    prefabId = prefab.Identifier.Value,
                    ok = false,
                    error = planError ?? "Invalid item size/scale specification."
                });
                if (stopOnError) { skipped = specs.Count - (i + 1); break; }
                continue;
            }

            if (dryRun)
            {
                var dryPropResults = spec.ComponentProperties is { Count: > 0 }
                    ? ItemComponentPropertyHelper.ValidateForDryRun(prefab, spec.ComponentProperties)
                    : null;
                var dryPropFailed = dryPropResults?.Count(r => !r.Ok) ?? 0;

                if (dryPropFailed > 0)
                {
                    failed++;
                    results.Add(new
                    {
                        index = i,
                        ok = false,
                        prefabId = prefab.Identifier.Value,
                        error = $"{dryPropFailed} componentProperties validation error(s).",
                        propertyResults = dryPropResults
                    });
                    if (stopOnError) { skipped = specs.Count - (i + 1); break; }
                    continue;
                }

                var dryNativeBounds = SubEditorContext.ToBoundsDto(ToXnaRectangle(plan.ExpectedFinalRect));
                if (useRelativeAnchor) currentChainBounds = dryNativeBounds;
                var dryHullId = BaroGeometry.FindContainingHullId(nativePos.X, nativePos.Y, hullEntries, null);
                succeeded++;
                results.Add(new
                {
                    index = i,
                    ok = true,
                    prefabId = prefab.Identifier.Value,
                    position = mapper.FromNativePoint(nativePos),
                    bounds = mapper.FromNativeBounds(dryNativeBounds),
                    hullId = dryHullId,
                    propertyResults = dryPropResults is { Count: > 0 } ? dryPropResults : null
                });
                continue;
            }

            var item = plan.UseRectConstructor
                ? new Item(ToXnaRectangle(plan.InitialRect), prefab, sub)
                : new Item(prefab, nativePos, sub);

            if (plan.NeedsScaleAssignment)
            {
                item.Scale = plan.EffectiveScale;
            }

            if (plan.ForceFinalRectAfterScale)
            {
                item.Rect = ToXnaRectangle(plan.ExpectedFinalRect);
                if (item.body is not null)
                {
                    item.UpdateTransform();
                }
            }
            else if (plan.NeedsScaleAssignment)
            {
                var (dx, dy) = StructureGeometryHelper.ComputeRecenterDelta(ToRectDto(item.Rect), plan.TargetCenter);
                if (dx != 0 || dy != 0)
                {
                    item.Move(new Vector2(dx, dy), ignoreContacts: true);
                }
            }

            if (spec.Condition.HasValue) item.Condition = spec.Condition.Value;
            if (spec.Rotation.HasValue) item.Rotation = spec.Rotation.Value;
            if (spec.Tags is not null) item.Tags = spec.Tags;
            if (spec.Layer is not null) item.Layer = spec.Layer;
            if (spec.HiddenInGame.HasValue) item.HiddenInGame = spec.HiddenInGame.Value;
            if (spec.NonInteractable.HasValue) item.NonInteractable = spec.NonInteractable.Value;
            if (spec.FlippedX == true && prefab.CanSpriteFlipX) item.FlipX(relativeToSub: false);
            if (spec.FlippedY == true && prefab.CanSpriteFlipY) item.FlipY(relativeToSub: false);

            if (useRelativeAnchor)
            {
                var actualCenter = RelativePlacement.ComputeTargetCenter(
                    refBounds, item.Rect.Width, item.Rect.Height, spec.Direction, spec.Gap, spec.Align, spec.Offset.X, spec.Offset.Y);
                var correction = new Vector2(actualCenter.X, actualCenter.Y) - item.Position;
                if (correction.LengthSquared() > 0.01f)
                {
                    item.Move(correction, ignoreContacts: true);
                }
            }

            List<ItemComponentPropertyHelper.SpawnPropertyResultDto>? propResults = null;
            if (spec.ComponentProperties is { Count: > 0 })
            {
                propResults = ItemComponentPropertyHelper.ApplyToSpawnedItem(item, spec.ComponentProperties, mapper);
            }

            item.FindHull();
            spawnedItems.Add(item);
            if (spec.Layer is null)
            {
                defaultLayerItems.Add(item);
            }

            var itemNativeBounds = SubEditorContext.ToBoundsDto(item.Rect);
            if (useRelativeAnchor) currentChainBounds = itemNativeBounds;

            undoActions.Add(InventoryEditHelper.CreateCascadeSafeRemoveUndo(
                item,
                $"Remove spawned item #{item.ID} ({prefab.Identifier.Value})"));

            var hullId = SubEditorContext.ResolveItemHullId(item, hullEntries, validHullIds);
            Corners4Dto? rotCorners = null;
            if (MathF.Abs(item.Rotation) > 0.01f)
            {
                var col = SubEditorContext.GetItemCollisionInfo(item);
                rotCorners = mapper.FromNativeCorners(col.CollisionCorners);
            }

            succeeded++;
            results.Add(new
            {
                index = i,
                ok = true,
                itemId = item.ID,
                prefabId = prefab.Identifier.Value,
                position = mapper.FromNativePoint(item.Position),
                bounds = mapper.FromNativeBounds(itemNativeBounds),
                scale = MathF.Abs(item.Scale - 1f) > 0.001f ? (float?)item.Scale : null,
                collisionCorners = rotCorners,
                hullId,
                propertyResults = propResults is { Count: > 0 } ? propResults : null
            });
        }

        if (!dryRun)
        {
            if (containersNeedingPositionSync.Count > 0)
            {
                foreach (var c in containersNeedingPositionSync)
                {
                    if (c.Item is { Removed: false }) c.SetContainedItemPositions();
                }
            }

            if (spawnedItems.Count > 0)
            {
                if (Screen.Selected is SubEditorScreen editorScreen && defaultLayerItems.Count > 0)
                {
                    try { editorScreen.EntityAddedOrDeleted(defaultLayerItems); } catch { /* ignore */ }
                }

                if (selectSpawned)
                {
                    MapEntity.SelectedList.Clear();
                    foreach (var it in spawnedItems)
                    {
                        MapEntity.SelectedList.Add(it);
                    }
                    MapEntity.ClearEditingHUD();
                }
            }

            if (modifiedContainers.Count > 0)
            {
                SubEditorContext.RefreshEditorHudIfSelected(modifiedContainers);
            }
        }

        string? undoToken = null;
        if (!dryRun && undoActions.Count > 0)
        {
            var modifiedContainerSnapshot = modifiedContainers.Count > 0 ? modifiedContainers.ToArray() : null;
            var desc = anchorEntityId.HasValue
                ? $"Spawn {spawnedItems.Count} item(s) near #{anchorEntityId.Value}"
                : $"Spawn {spawnedItems.Count} item(s)";
            var entry = _undoManager.RecordBatch(
                sub,
                Name,
                desc,
                undoActions,
                onBatchUndone: modifiedContainerSnapshot is not null
                    ? () => SubEditorContext.RefreshEditorHudIfSelected(modifiedContainerSnapshot)
                    : null);
            undoToken = entry.UndoToken;
            _logInfo($"{Name}: spawned {succeeded} item(s), {failed} failed, {skipped} skipped (undo={undoToken}).");
        }

        return (new
        {
            coordinateSpace = mapper.EffectiveSpace,
            anchor = anchor is not null
                ? new
                {
                    entityId = anchor.ID,
                    position = mapper.FromNativePoint(anchor.Position),
                    bounds = mapper.FromNativeBounds(baseAnchorBounds)
                }
                : null,
            dryRun,
            totalRequested = specs.Count,
            succeeded,
            failed,
            skipped = skipped > 0 ? (int?)skipped : null,
            undoToken,
            results
        }, null);
    }

    private static bool TryParseItems(JsonElement root, bool hasAnchor, out List<SpawnSpec> specs, out string? error)
    {
        specs = new List<SpawnSpec>();
        error = null;

        if (!root.TryGetProperty("items", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            error = "Missing required array parameter 'items'.";
            return false;
        }

        var count = arr.GetArrayLength();
        if (count < 1 || count > MaxItemsPerCall)
        {
            error = $"Parameter 'items' must contain between 1 and {MaxItemsPerCall} entries (got {count}).";
            return false;
        }

        specs = new List<SpawnSpec>(count);
        var idx = 0;
        foreach (var elem in arr.EnumerateArray())
        {
            if (elem.ValueKind != JsonValueKind.Object)
            {
                error = $"items[{idx}] must be a JSON object.";
                return false;
            }

            if (!JsonArgHelper.ValidateAllowedProperties(elem, AllowedItemArgs, out error) ||
                !JsonArgHelper.TryGetString(elem, "prefabId", out var prefabId, out error) ||
                !JsonArgHelper.TryGetEnumString(elem, "direction", "center", RelativePlacement.AllowedDirections, out var direction, out error) ||
                !JsonArgHelper.TryGetOptionalFloatInRange(elem, "gap", -2000f, 2000f, out var gapOpt, out error) ||
                !JsonArgHelper.TryGetEnumString(elem, "align", "center", RelativePlacement.AllowedAlignments, out var align, out error) ||
                !JsonArgHelper.TryGetBool(elem, "chainFromPrevious", false, out var chainFromPrevious, out error) ||
                !JsonArgHelper.TryGetOptionalFloatInRange(elem, "width", 1f, 100000f, out var shorthandWidth, out error) ||
                !JsonArgHelper.TryGetOptionalFloatInRange(elem, "height", 1f, 100000f, out var shorthandHeight, out error) ||
                !JsonArgHelper.TryGetBool(elem, "allowNonResizableOverride", false, out var allowNonResizableOverride, out error) ||
                !JsonArgHelper.TryGetOptionalFloatInRange(elem, "scale", 0.05f, 10.0f, out var scale, out error) ||
                !JsonArgHelper.TryGetOptionalFloatInRange(elem, "rotation", -360f, 360f, out var rotation, out error) ||
                !JsonArgHelper.TryGetString(elem, "tags", out var tags, out error) ||
                !JsonArgHelper.TryGetString(elem, "layer", out var layer, out error) ||
                !JsonArgHelper.TryGetOptionalBool(elem, "hiddenInGame", out var hiddenInGame, out error) ||
                !JsonArgHelper.TryGetOptionalBool(elem, "nonInteractable", out var nonInteractable, out error) ||
                !JsonArgHelper.TryGetOptionalBool(elem, "flippedX", out var flippedX, out error) ||
                !JsonArgHelper.TryGetOptionalBool(elem, "flippedY", out var flippedY, out error) ||
                !JsonArgHelper.TryGetOptionalUShort(elem, "containerItemId", out var containerItemId, out error) ||
                !JsonArgHelper.TryGetInt(elem, "containerIndex", 0, 0, 16, out var containerIndex, out error) ||
                !JsonArgHelper.TryGetInt(elem, "count", 1, 1, 64, out var spawnCount, out error) ||
                !JsonArgHelper.TryGetOptionalFloatInRange(elem, "condition", 0f, 10000f, out var condition, out error) ||
                !JsonArgHelper.TryGetBool(elem, "force", false, out var force, out error))
            {
                error = $"items[{idx}]: {error}";
                return false;
            }

            int? slotIndex = null;
            if (elem.TryGetProperty("slotIndex", out var slotProp) && slotProp.ValueKind != JsonValueKind.Null)
            {
                if (slotProp.ValueKind != JsonValueKind.Number || !slotProp.TryGetInt32(out var sv) || sv < 0 || sv > 255)
                {
                    error = $"items[{idx}]: 'slotIndex' must be an integer between 0 and 255.";
                    return false;
                }
                slotIndex = sv;
            }

            if (string.IsNullOrWhiteSpace(prefabId))
            {
                error = $"items[{idx}]: missing required parameter 'prefabId'.";
                return false;
            }

            var offset = Vector2.Zero;
            if (elem.TryGetProperty("offset", out var offProp) && offProp.ValueKind != JsonValueKind.Null)
            {
                if (offProp.ValueKind != JsonValueKind.Object ||
                    !offProp.TryGetProperty("x", out var ox) || ox.ValueKind != JsonValueKind.Number ||
                    !offProp.TryGetProperty("y", out var oy) || oy.ValueKind != JsonValueKind.Number)
                {
                    error = $"items[{idx}]: 'offset' must be an object with numeric 'x' and 'y'.";
                    return false;
                }
                offset = new Vector2((float)ox.GetDouble(), (float)oy.GetDouble());
            }

            Vector2? position = null;
            if (elem.TryGetProperty("position", out var posProp) && posProp.ValueKind != JsonValueKind.Null)
            {
                if (posProp.ValueKind != JsonValueKind.Object ||
                    !posProp.TryGetProperty("x", out var xProp) || xProp.ValueKind != JsonValueKind.Number ||
                    !posProp.TryGetProperty("y", out var yProp) || yProp.ValueKind != JsonValueKind.Number)
                {
                    error = $"items[{idx}]: 'position' must be an object with numeric 'x' and 'y'.";
                    return false;
                }
                position = new Vector2((float)xProp.GetDouble(), (float)yProp.GetDouble());
            }
            else if (!containerItemId.HasValue && !hasAnchor)
            {
                error = $"items[{idx}]: missing 'position' (or provide 'containerItemId' or top-level 'anchorEntityId').";
                return false;
            }

            float? requestedWidth = shorthandWidth;
            float? requestedHeight = shorthandHeight;
            if (elem.TryGetProperty("size", out var sizeProp) && sizeProp.ValueKind != JsonValueKind.Null)
            {
                if (shorthandWidth.HasValue || shorthandHeight.HasValue)
                {
                    error = $"items[{idx}]: specify either 'size' or shorthand 'width'/'height', not both.";
                    return false;
                }
                if (sizeProp.ValueKind != JsonValueKind.Object)
                {
                    error = $"items[{idx}]: 'size' must be an object with optional 'width' and/or 'height'.";
                    return false;
                }
                if (!JsonArgHelper.ValidateAllowedProperties(sizeProp, AllowedSizeArgs, out error) ||
                    !JsonArgHelper.TryGetOptionalFloatInRange(sizeProp, "width", 1f, 100000f, out requestedWidth, out error) ||
                    !JsonArgHelper.TryGetOptionalFloatInRange(sizeProp, "height", 1f, 100000f, out requestedHeight, out error))
                {
                    error = $"items[{idx}].size: {error}";
                    return false;
                }
                if (!requestedWidth.HasValue && !requestedHeight.HasValue)
                {
                    error = $"items[{idx}].size: must specify at least one of 'width' or 'height'.";
                    return false;
                }
            }

            if (!ItemComponentPropertyHelper.TryParseComponentProperties(elem, out var componentProperties, out error))
            {
                error = $"items[{idx}]: {error}";
                return false;
            }

            specs.Add(new SpawnSpec(
                prefabId.Trim(),
                position,
                direction,
                gapOpt ?? 0f,
                align,
                offset,
                chainFromPrevious,
                requestedWidth,
                requestedHeight,
                allowNonResizableOverride,
                scale,
                rotation,
                tags,
                layer,
                hiddenInGame,
                nonInteractable,
                flippedX,
                flippedY,
                componentProperties,
                containerItemId,
                containerIndex,
                slotIndex,
                spawnCount,
                condition,
                force));
            idx++;
        }

        return true;
    }

    private static Rectangle ToXnaRectangle(RectDto r) =>
        new(r.X, r.Y, Math.Max(1, r.Width), Math.Max(1, r.Height));

    private static RectDto ToRectDto(Rectangle r) =>
        new(r.X, r.Y, r.Width, r.Height);

    private sealed record SpawnSpec(
        string PrefabId,
        Vector2? Position,
        string Direction,
        float Gap,
        string Align,
        Vector2 Offset,
        bool ChainFromPrevious,
        float? Width,
        float? Height,
        bool AllowNonResizableOverride,
        float? Scale,
        float? Rotation,
        string? Tags,
        string? Layer,
        bool? HiddenInGame,
        bool? NonInteractable,
        bool? FlippedX,
        bool? FlippedY,
        List<ItemComponentPropertyHelper.ComponentPropertySpec>? ComponentProperties,
        ushort? ContainerItemId,
        int ContainerIndex,
        int? SlotIndex,
        int Count,
        float? Condition,
        bool Force);
}
