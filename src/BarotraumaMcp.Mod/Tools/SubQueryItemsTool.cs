using System.Text.Json;
using Barotrauma;
using Barotrauma.Items.Components;
using BarotraumaMcp.Core.Dispatch;
using BarotraumaMcp.Core.Protocol;
using BarotraumaMcp.Core.Submarine;
using BarotraumaMcp.Core.Tools;
using BarotraumaMcp.Mod.Config;
using BarotraumaMcp.Mod.Editor;

namespace BarotraumaMcp.Mod.Tools;

/// <summary>
/// Paginated item query tool for locating items on the loaded submarine.
/// Applies all cheap predicates BEFORE computing Hull containment, collision boxes, tags, or components
/// so only the final paginated slice is materialized, and serializes JSON off the main thread.
/// </summary>
public sealed class SubQueryItemsTool : IMcpTool
{
    private static readonly HashSet<string> AllowedArgs = new(StringComparer.Ordinal)
    {
        "nameContains",
        "prefabIds",
        "tagsAny",
        "componentTypes",
        "hullIds",
        "bounds",
        "onlySelected",
        "excludeWires",
        "excludeContained",
        "detailLevel",
        "includeCorners",
        "offset",
        "limit",
        "coordinateSpace"
    };

    private static readonly JsonElement Schema = DelegateMcpTool.ParseSchema(
        """
        {
          "type": "object",
          "properties": {
            "nameContains": { "type": "string", "description": "Substring match on Name or PrefabId." },
            "prefabIds": { "type": "array", "items": { "type": "string" } },
            "tagsAny": { "type": "array", "items": { "type": "string" } },
            "componentTypes": { "type": "array", "items": { "type": "string" }, "description": "ItemComponent class names (e.g. Pump, Reactor, Door)." },
            "hullIds": { "type": "array", "items": { "type": "integer", "minimum": 0, "maximum": 65535 } },
            "bounds": {
              "type": "object",
              "properties": { "minX": { "type": "number" }, "maxX": { "type": "number" }, "minY": { "type": "number" }, "maxY": { "type": "number" } },
              "additionalProperties": false
            },
            "onlySelected": { "type": "boolean", "default": false },
            "excludeWires": { "type": "boolean", "default": true },
            "excludeContained": { "type": "boolean", "default": false },
            "detailLevel": { "type": "string", "enum": ["coarse", "standard", "detailed"], "default": "standard" },
            "includeCorners": { "type": "boolean", "default": false, "description": "Include 4-point corners even when rotation == 0." },
            "offset": { "type": "integer", "minimum": 0, "default": 0 },
            "limit": { "type": "integer", "minimum": 1, "maximum": 500, "description": "Page size (caps: coarse 500, standard 300, detailed 50)." },
            "coordinateSpace": { "type": "string", "enum": ["default", "mapped", "native"] }
          },
          "additionalProperties": false
        }
        """);

    private readonly IMainThreadDispatcher _dispatcher;
    private readonly Func<ModRuntimeConfig> _configProvider;

    public string Name => "sub_query_items";
    public string Description => "Search and paginate submarine items by name, prefabId, tags, components, hullIds, bounds, or selection.";
    public JsonElement InputSchema => Schema;

    public SubQueryItemsTool(IMainThreadDispatcher dispatcher, Func<ModRuntimeConfig> configProvider)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _configProvider = configProvider ?? throw new ArgumentNullException(nameof(configProvider));
    }

    public async Task<McpToolCallResult> ExecuteAsync(JsonElement? arguments, CancellationToken cancellationToken)
    {
        if (!JsonArgHelper.TryGetObject(arguments, out var argsObj, out var err) ||
            !JsonArgHelper.ValidateAllowedProperties(argsObj, AllowedArgs, out err) ||
            !JsonArgHelper.TryGetString(argsObj, "nameContains", out var nameContains, out err) ||
            !JsonArgHelper.TryGetString(argsObj, "detailLevel", out var detailLevelRaw, out err) ||
            !JsonArgHelper.TryGetStringSet(argsObj, "prefabIds", out var prefabIds, out err) ||
            !JsonArgHelper.TryGetStringSet(argsObj, "tagsAny", out var tagsAny, out err) ||
            !JsonArgHelper.TryGetStringSet(argsObj, "componentTypes", out var componentTypes, out err) ||
            !JsonArgHelper.TryGetUShortList(argsObj, "hullIds", false, 0, 500, out var hullIdList, out err) ||
            !JsonArgHelper.TryGetBounds(argsObj, "bounds", out var bounds, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "onlySelected", false, out var onlySelected, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "excludeWires", true, out var excludeWires, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "excludeContained", false, out var excludeContained, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "includeCorners", false, out var includeCorners, out err) ||
            !JsonArgHelper.TryGetInt(argsObj, "offset", 0, 0, int.MaxValue, out var offset, out err) ||
            !JsonArgHelper.TryGetCoordinateSpace(argsObj, out var coordinateSpace, out err))
        {
            return McpToolCallResult.Error(err ?? "Invalid arguments.");
        }

        var detailLevel = string.IsNullOrWhiteSpace(detailLevelRaw) ? "standard" : detailLevelRaw.Trim().ToLowerInvariant();
        if (detailLevel is not ("coarse" or "standard" or "detailed"))
        {
            return McpToolCallResult.Error($"Invalid detailLevel '{detailLevelRaw}'. Allowed values: coarse, standard, detailed.");
        }

        var defaultLimit = ItemQueryFilter.GetDefaultLimitForDetailLevel(detailLevel);
        var maxLimit = ItemQueryFilter.GetMaxLimitForDetailLevel(detailLevel);
        if (!JsonArgHelper.TryGetInt(argsObj, "limit", defaultLimit, ItemQueryFilter.MinLimit, maxLimit, out var limit, out err))
        {
            return McpToolCallResult.Error(err ?? $"Invalid 'limit' for detailLevel '{detailLevel}' (1..{maxLimit}).");
        }

        var criteria = new ItemQueryCriteria(
            NameContains: string.IsNullOrWhiteSpace(nameContains) ? null : nameContains.Trim(),
            PrefabIds: prefabIds,
            TagsAny: tagsAny,
            ComponentTypes: componentTypes,
            HullIds: hullIdList is { Count: > 0 } ? new HashSet<ushort>(hullIdList) : null,
            Bounds: bounds,
            OnlySelected: onlySelected,
            ExcludeWires: excludeWires,
            ExcludeContained: excludeContained,
            Offset: offset,
            Limit: limit,
            DetailLevel: detailLevel);

        var (payload, error) = await _dispatcher.InvokeAsync(
            () => CapturePageOnMainThread(criteria, includeCorners, coordinateSpace),
            cancellationToken).ConfigureAwait(false);

        return error is not null ? McpToolCallResult.Error(error) : McpToolCallResult.Json(payload!);
    }

    private (object? Payload, string? Error) CapturePageOnMainThread(
        ItemQueryCriteria criteria,
        bool includeCorners,
        string coordinateSpace)
    {
        if (!SubEditorContext.TryGetActiveSubmarine(out var sub, out _, out var error) || sub is null)
        {
            return (null, error ?? "No submarine is loaded.");
        }

        var mapper = CoordinateMapperExtensions.FromConfig(_configProvider(), coordinateSpace);
        var nativeBounds = mapper.ToNativeBoundsFilter(criteria.Bounds);

        // Single pass over MapEntityList to collect hulls + items without sorting all items upfront
        var buckets = SubEditorContext.CollectSubmarineBuckets(sub, collectHulls: true, collectItems: true);
        var (hullEntries, validHullIds) = SubEditorContext.BuildHullLookup(buckets.Hulls);
        var selectedSet = MapEntity.SelectedList;

        var prefabSet = criteria.PrefabIds as HashSet<string>;
        var tagsSet = criteria.TagsAny as HashSet<string>;
        var compSet = criteria.ComponentTypes as HashSet<string>;
        var hullFilter = criteria.HullIds;
        var nameFilter = criteria.NameContains;

        var matched = new List<(Item Item, ushort? HullId, bool IsSelected)>(64);

        // Filter FIRST using zero-allocation predicates before computing collision/tags/components
        for (var i = 0; i < buckets.Items.Count; i++)
        {
            var item = buckets.Items[i];
            if (criteria.ExcludeContained && item.IsContained) continue;

            var isSelected = selectedSet is not null && selectedSet.Contains(item);
            if (criteria.OnlySelected && !isSelected) continue;

            if (criteria.ExcludeWires && SubEditorContext.IsWireItem(item)) continue;

            var prefabId = item.Prefab?.Identifier.Value ?? string.Empty;
            if (prefabSet is not null && !prefabSet.Contains(prefabId)) continue;

            if (nameFilter is not null &&
                !(item.Name ?? string.Empty).Contains(nameFilter, StringComparison.OrdinalIgnoreCase) &&
                !prefabId.Contains(nameFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (nativeBounds is not null && !nativeBounds.Contains(item.Position.X, item.Position.Y))
            {
                continue;
            }

            if (tagsSet is not null && !SubEditorContext.ItemHasAnyTag(item, tagsSet)) continue;
            if (compSet is not null && !SubEditorContext.ItemHasAnyComponent(item, compSet)) continue;

            ushort? hullId = null;
            if (hullFilter is not null)
            {
                hullId = SubEditorContext.ResolveItemHullId(item, hullEntries, validHullIds);
                if (!hullId.HasValue || !hullFilter.Contains(hullId.Value))
                {
                    continue;
                }
            }

            matched.Add((item, hullId, isSelected));
        }

        matched.Sort(static (a, b) => a.Item.ID.CompareTo(b.Item.ID));

        var totalMatched = matched.Count;
        var offset = Math.Max(0, criteria.Offset);
        var limit = Math.Clamp(criteria.Limit, ItemQueryFilter.MinLimit, ItemQueryFilter.GetMaxLimitForDetailLevel(criteria.DetailLevel));
        var end = Math.Min(totalMatched, offset + limit);
        var pageCount = Math.Max(0, end - offset);
        var truncated = end < totalMatched;

        // Materialize ONLY the final page slice
        var outputItems = new List<object>(pageCount);
        for (var i = offset; i < end; i++)
        {
            var (item, resolvedHull, isSelected) = matched[i];
            var hullId = hullFilter is not null
                ? resolvedHull
                : SubEditorContext.ResolveItemHullId(item, hullEntries, validHullIds);

            var prefabId = item.Prefab?.Identifier.Value ?? string.Empty;
            var mappedPos = mapper.FromNativePoint(item.Position);
            var mappedBounds = mapper.FromNativeBounds(item.Rect);
            var isRotated = MathF.Abs(item.Rotation) > 1e-3f;
            var emitCorners = includeCorners || isRotated;

            if (criteria.DetailLevel == "coarse")
            {
                Corners4Dto? corners = emitCorners
                    ? mapper.FromNativeCorners(SubEditorContext.GetItemCollisionInfo(item).CollisionCorners)
                    : null;

                outputItems.Add(new
                {
                    id = item.ID,
                    name = item.Name ?? string.Empty,
                    prefabId,
                    hullId,
                    position = mappedPos,
                    bounds = mappedBounds,
                    isSelected = isSelected ? (bool?)true : null,
                    corners
                });
            }
            else if (criteria.DetailLevel == "detailed")
            {
                outputItems.Add(BuildDetailedItem(item, prefabId, hullId, isSelected, mapper, emitCorners));
            }
            else
            {
                var tags = SubEditorContext.GetItemTags(item);
                var comps = SubEditorContext.GetComponentTypeNames(item);
                ushort? containerItemId = item.Container is { Removed: false } c ? c.ID : null;
                Corners4Dto? corners = emitCorners
                    ? mapper.FromNativeCorners(SubEditorContext.GetItemCollisionInfo(item).CollisionCorners)
                    : null;

                outputItems.Add(new
                {
                    id = item.ID,
                    name = item.Name ?? string.Empty,
                    prefabId,
                    hullId,
                    position = mappedPos,
                    bounds = mappedBounds,
                    containerItemId,
                    tags = tags.Length > 0 ? tags : null,
                    components = comps.Length > 0 ? comps : null,
                    isSelected = isSelected ? (bool?)true : null,
                    corners
                });
            }
        }

        return (new
        {
            coordinateSpace = mapper.EffectiveSpace,
            detailLevel = criteria.DetailLevel,
            totalMatched,
            offset,
            limit,
            returned = outputItems.Count,
            truncated,
            items = outputItems
        }, null);
    }

    private static object BuildDetailedItem(
        Item item,
        string prefabId,
        ushort? hullId,
        bool isSelected,
        CoordinateMapper mapper,
        bool emitCorners)
    {
        var col = SubEditorContext.GetItemCollisionInfo(item);
        var tags = SubEditorContext.GetItemTags(item);
        var comps = SubEditorContext.GetComponentTypeNames(item);
        ushort? containerItemId = item.Container is { Removed: false } c ? c.ID : null;

        ushort[]? linkedToIds = null;
        if (item.linkedTo is { Count: > 0 })
        {
            var list = new List<ushort>(item.linkedTo.Count);
            foreach (var e in item.linkedTo)
            {
                if (e is { Removed: false }) list.Add(e.ID);
            }
            if (list.Count > 0)
            {
                list.Sort();
                linkedToIds = list.ToArray();
            }
        }

        object[]? connectionPins = null;
        if (item.GetComponent<ConnectionPanel>() is { } panel)
        {
            connectionPins = panel.Connections.Select(conn => (object)new
            {
                name = conn.Name,
                isPower = conn.IsPower ? (bool?)true : null,
                isOutput = conn.IsOutput ? (bool?)true : null,
                wireCount = conn.Wires.Count,
                maxWires = conn.MaxWires
            }).ToArray();
        }

        var mappedRect = mapper.FromNativeRect(item.Rect);
        var mappedInteractionRect = mapper.FromNativeRect(item.InteractionRect);

        return new
        {
            id = item.ID,
            name = item.Name ?? string.Empty,
            prefabId,
            hullId,
            position = mapper.FromNativePoint(item.Position),
            bounds = mapper.FromNativeBounds(item.Rect),
            collision = new
            {
                source = col.CollisionSource,
                shape = col.Shape,
                width = col.CollisionWidth,
                height = col.CollisionHeight,
                radius = col.CollisionRadius > 0f ? (float?)col.CollisionRadius : null
            },
            transform = new
            {
                rotation = MathF.Abs(item.Rotation) > 1e-3f ? (float?)item.Rotation : null,
                scale = item.Scale,
                flippedX = item.FlippedX ? (bool?)true : null,
                flippedY = item.FlippedY ? (bool?)true : null,
                spriteDepth = item.SpriteDepth
            },
            placementCapabilities = item.Prefab is { } prefab ? new
            {
                resizeHorizontal = prefab.ResizeHorizontal,
                resizeVertical = prefab.ResizeVertical,
                canFlipX = prefab.CanFlipX,
                canFlipY = prefab.CanFlipY,
                canSpriteFlipX = prefab.CanSpriteFlipX,
                canSpriteFlipY = prefab.CanSpriteFlipY,
                allowRotatingInEditor = prefab.AllowRotatingInEditor,
                linkable = prefab.Linkable
            } : null,
            layer = string.IsNullOrEmpty(item.Layer) ? null : item.Layer,
            hiddenInGame = item.HiddenInGame ? (bool?)true : null,
            nonInteractable = item.NonInteractable ? (bool?)true : null,
            containerItemId,
            linkedToIds,
            tags = tags.Length > 0 ? tags : null,
            components = comps.Length > 0 ? comps : null,
            connectionPins,
            isSelected = isSelected ? (bool?)true : null,
            interactionRect = mappedInteractionRect != mappedRect ? (RectDto?)mappedInteractionRect : null,
            corners = emitCorners ? (Corners4Dto?)mapper.FromNativeCorners(col.CollisionCorners) : null
        };
    }
}
