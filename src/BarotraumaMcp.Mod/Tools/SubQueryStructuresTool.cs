using System.Text.Json;
using Barotrauma;
using BarotraumaMcp.Core.Dispatch;
using BarotraumaMcp.Core.Protocol;
using BarotraumaMcp.Core.Submarine;
using BarotraumaMcp.Core.Tools;
using BarotraumaMcp.Mod.Config;
using BarotraumaMcp.Mod.Editor;

namespace BarotraumaMcp.Mod.Tools;

/// <summary>
/// Paginated query tool for placed Structure entities (walls, hulls, floors, backgrounds, platforms, stairs).
/// Applies cheap filters before computing collision quads/tags, materializes only the returned page,
/// and serializes JSON off the main thread.
/// </summary>
public sealed class SubQueryStructuresTool : IMcpTool
{
    private static readonly HashSet<string> AllowedArgs = new(StringComparer.Ordinal)
    {
        "nameContains",
        "prefabIds",
        "tagsAny",
        "bounds",
        "hasBody",
        "isPlatform",
        "isHorizontal",
        "onlySelected",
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
            "bounds": {
              "type": "object",
              "properties": { "minX": { "type": "number" }, "maxX": { "type": "number" }, "minY": { "type": "number" }, "maxY": { "type": "number" } },
              "additionalProperties": false
            },
            "hasBody": { "type": "boolean" },
            "isPlatform": { "type": "boolean" },
            "isHorizontal": { "type": "boolean" },
            "onlySelected": { "type": "boolean", "default": false },
            "detailLevel": { "type": "string", "enum": ["coarse", "standard", "detailed"], "default": "standard" },
            "includeCorners": { "type": "boolean", "default": false },
            "offset": { "type": "integer", "minimum": 0, "default": 0 },
            "limit": { "type": "integer", "minimum": 1, "maximum": 500, "description": "Page size (caps: coarse 500, standard 200, detailed 50)." },
            "coordinateSpace": { "type": "string", "enum": ["default", "mapped", "native"] }
          },
          "additionalProperties": false
        }
        """);

    private readonly IMainThreadDispatcher _dispatcher;
    private readonly Func<ModRuntimeConfig> _configProvider;

    public string Name => "sub_query_structures";
    public string Description => "Search and paginate placed Structure entities (walls, shells, floors, platforms, stairs, backgrounds) on the submarine.";
    public JsonElement InputSchema => Schema;

    public SubQueryStructuresTool(IMainThreadDispatcher dispatcher, Func<ModRuntimeConfig> configProvider)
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
            !JsonArgHelper.TryGetBounds(argsObj, "bounds", out var bounds, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "onlySelected", false, out var onlySelected, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "includeCorners", false, out var includeCorners, out err) ||
            !JsonArgHelper.TryGetInt(argsObj, "offset", 0, 0, int.MaxValue, out var offset, out err) ||
            !JsonArgHelper.TryGetCoordinateSpace(argsObj, out var coordinateSpace, out err) ||
            !JsonArgHelper.TryGetOptionalBool(argsObj, "hasBody", out var hasBody, out err) ||
            !JsonArgHelper.TryGetOptionalBool(argsObj, "isPlatform", out var isPlatform, out err) ||
            !JsonArgHelper.TryGetOptionalBool(argsObj, "isHorizontal", out var isHorizontal, out err))
        {
            return McpToolCallResult.Error(err ?? "Invalid arguments.");
        }

        var detailLevel = string.IsNullOrWhiteSpace(detailLevelRaw) ? "standard" : detailLevelRaw.Trim().ToLowerInvariant();
        if (detailLevel is not ("coarse" or "standard" or "detailed"))
        {
            return McpToolCallResult.Error($"Invalid detailLevel '{detailLevelRaw}'. Allowed values: coarse, standard, detailed.");
        }

        var defaultLimit = StructureQueryFilter.GetDefaultLimitForDetailLevel(detailLevel);
        var maxLimit = StructureQueryFilter.GetMaxLimitForDetailLevel(detailLevel);
        if (!JsonArgHelper.TryGetInt(argsObj, "limit", defaultLimit, StructureQueryFilter.MinLimit, maxLimit, out var limit, out err))
        {
            return McpToolCallResult.Error(err ?? $"Invalid 'limit' for detailLevel '{detailLevel}' (1..{maxLimit}).");
        }

        var criteria = new StructureQueryFilter.Criteria(
            NameContains: string.IsNullOrWhiteSpace(nameContains) ? null : nameContains.Trim(),
            PrefabIds: prefabIds,
            TagsAny: tagsAny,
            Bounds: bounds,
            HasBody: hasBody,
            IsPlatform: isPlatform,
            IsHorizontal: isHorizontal,
            OnlySelected: onlySelected,
            Offset: offset,
            Limit: limit,
            DetailLevel: detailLevel);

        var (payload, error) = await _dispatcher.InvokeAsync(
            () => CapturePageOnMainThread(criteria, includeCorners, coordinateSpace),
            cancellationToken).ConfigureAwait(false);

        return error is not null ? McpToolCallResult.Error(error) : McpToolCallResult.Json(payload!);
    }

    private (object? Payload, string? Error) CapturePageOnMainThread(
        StructureQueryFilter.Criteria criteria,
        bool includeCorners,
        string coordinateSpace)
    {
        if (!SubEditorContext.TryGetActiveSubmarine(out var sub, out _, out var error) || sub is null)
        {
            return (null, error ?? "No submarine is loaded.");
        }

        var mapper = CoordinateMapperExtensions.FromConfig(_configProvider(), coordinateSpace);
        var nativeBounds = mapper.ToNativeBoundsFilter(criteria.Bounds);

        var buckets = SubEditorContext.CollectSubmarineBuckets(sub, collectStructures: true);
        var selectedSet = MapEntity.SelectedList;
        var prefabSet = criteria.PrefabIds as HashSet<string>;
        var tagsSet = criteria.TagsAny as HashSet<string>;
        var nameFilter = criteria.NameContains;

        var matched = new List<(Structure Structure, bool IsSelected)>(64);
        for (var i = 0; i < buckets.Structures.Count; i++)
        {
            var s = buckets.Structures[i];

            var isSelected = selectedSet is not null && selectedSet.Contains(s);
            if (criteria.OnlySelected && !isSelected) continue;
            if (criteria.HasBody.HasValue && s.HasBody != criteria.HasBody.Value) continue;
            if (criteria.IsPlatform.HasValue && s.IsPlatform != criteria.IsPlatform.Value) continue;
            if (criteria.IsHorizontal.HasValue && s.IsHorizontal != criteria.IsHorizontal.Value) continue;

            var prefabId = s.Prefab?.Identifier.Value ?? string.Empty;
            if (prefabSet is not null && !prefabSet.Contains(prefabId)) continue;

            if (nameFilter is not null &&
                !(s.Name ?? string.Empty).Contains(nameFilter, StringComparison.OrdinalIgnoreCase) &&
                !prefabId.Contains(nameFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (nativeBounds is not null && !nativeBounds.Contains(s.Position.X, s.Position.Y))
            {
                continue;
            }

            if (tagsSet is not null && !HasAnyStructureTag(s, tagsSet))
            {
                continue;
            }

            matched.Add((s, isSelected));
        }

        matched.Sort(static (a, b) => a.Structure.ID.CompareTo(b.Structure.ID));

        var totalMatched = matched.Count;
        var offset = Math.Max(0, criteria.Offset);
        var limit = Math.Clamp(criteria.Limit, StructureQueryFilter.MinLimit, StructureQueryFilter.GetMaxLimitForDetailLevel(criteria.DetailLevel));
        var end = Math.Min(totalMatched, offset + limit);
        var truncated = end < totalMatched;

        var items = new List<object>(Math.Max(0, end - offset));
        for (var i = offset; i < end; i++)
        {
            var (s, isSelected) = matched[i];
            var prefabId = s.Prefab?.Identifier.Value ?? string.Empty;
            var mappedPos = mapper.FromNativePoint(s.Position);
            var isRotated = MathF.Abs(s.Rotation) > 1e-3f || MathF.Abs(s.BodyRotation) > 1e-3f;
            var emitCorners = includeCorners || isRotated;

            SubEditorContext.EntityCollisionInfo? col = null;
            BoundsDto mappedBounds;
            if (emitCorners || criteria.DetailLevel == "detailed")
            {
                col = SubEditorContext.GetStructureCollisionInfo(s);
                mappedBounds = mapper.FromNativeBounds(BaroGeometry.BoundsFromCorners(col.RectCorners));
            }
            else
            {
                mappedBounds = mapper.FromNativeBounds(s.Rect);
            }

            if (criteria.DetailLevel == "coarse")
            {
                items.Add(new
                {
                    id = s.ID,
                    name = s.Name ?? string.Empty,
                    prefabId,
                    position = mappedPos,
                    bounds = mappedBounds,
                    hasBody = s.HasBody ? (bool?)true : null,
                    isPlatform = s.IsPlatform ? (bool?)true : null,
                    isSelected = isSelected ? (bool?)true : null,
                    corners = emitCorners ? (Corners4Dto?)mapper.FromNativeCorners(col!.CollisionCorners) : null
                });
            }
            else if (criteria.DetailLevel == "detailed")
            {
                var tags = ExtractStructureTags(s);
                var c = col!;
                var hasBodyOffset = MathF.Abs(s.BodyOffset.X) > 1e-3f || MathF.Abs(s.BodyOffset.Y) > 1e-3f;
                var hasBodyRot = MathF.Abs(s.BodyRotation) > 1e-3f;

                items.Add(new
                {
                    id = s.ID,
                    name = s.Name ?? string.Empty,
                    prefabId,
                    position = mappedPos,
                    bounds = mappedBounds,
                    collision = new
                    {
                        source = c.CollisionSource,
                        hasBody = s.HasBody,
                        disableCollision = s.DisableCollision ? (bool?)true : null,
                        width = c.CollisionWidth,
                        height = c.CollisionHeight,
                        bodyOffset = hasBodyOffset ? (Point2Dto?)SubEditorContext.ToPoint2Dto(s.BodyOffset) : null,
                        bodyRotation = hasBodyRot ? (float?)s.BodyRotation : null
                    },
                    transform = new
                    {
                        rotation = MathF.Abs(s.Rotation) > 1e-3f ? (float?)s.Rotation : null,
                        scale = s.Scale,
                        flippedX = s.FlippedX ? (bool?)true : null,
                        flippedY = s.FlippedY ? (bool?)true : null,
                        textureOffset = s.TextureOffset != Microsoft.Xna.Framework.Vector2.Zero ? (Point2Dto?)SubEditorContext.ToPoint2Dto(s.TextureOffset) : null,
                        textureScale = s.TextureScale != Microsoft.Xna.Framework.Vector2.One ? (Point2Dto?)SubEditorContext.ToPoint2Dto(s.TextureScale) : null,
                        spriteColor = s.SpriteColor != Microsoft.Xna.Framework.Color.White ? SubEditorContext.FormatPropertyValue(s.SpriteColor) : null
                    },
                    properties = new
                    {
                        isPlatform = s.IsPlatform ? (bool?)true : null,
                        isHorizontal = s.IsHorizontal,
                        castShadow = s.CastShadow,
                        indestructible = s.Indestructible ? (bool?)true : null,
                        noAiTarget = s.NoAITarget ? (bool?)true : null,
                        maxHealth = s.MaxHealth,
                        crushDepth = s.CrushDepth,
                        stairDirection = s.StairDirection != Direction.None ? s.StairDirection.ToString() : null,
                        sectionCount = s.SectionCount,
                        layer = string.IsNullOrEmpty(s.Layer) ? null : s.Layer,
                        specialTag = string.IsNullOrEmpty(s.SpecialTag) ? null : s.SpecialTag
                    },
                    placementCapabilities = s.Prefab is { } prefab ? new
                    {
                        resizeHorizontal = prefab.ResizeHorizontal,
                        resizeVertical = prefab.ResizeVertical,
                        canSpriteFlipX = prefab.CanSpriteFlipX,
                        canSpriteFlipY = prefab.CanSpriteFlipY,
                        allowRotatingInEditor = prefab.AllowRotatingInEditor,
                        allowAttachItems = prefab.AllowAttachItems
                    } : null,
                    tags = tags.Length > 0 ? tags : null,
                    isSelected = isSelected ? (bool?)true : null,
                    corners = emitCorners ? (Corners4Dto?)mapper.FromNativeCorners(c.CollisionCorners) : null
                });
            }
            else
            {
                var tags = ExtractStructureTags(s);
                items.Add(new
                {
                    id = s.ID,
                    name = s.Name ?? string.Empty,
                    prefabId,
                    position = mappedPos,
                    bounds = mappedBounds,
                    hasBody = s.HasBody ? (bool?)true : null,
                    isPlatform = s.IsPlatform ? (bool?)true : null,
                    isHorizontal = s.IsHorizontal,
                    tags = tags.Length > 0 ? tags : null,
                    isSelected = isSelected ? (bool?)true : null,
                    corners = emitCorners ? (Corners4Dto?)mapper.FromNativeCorners(col!.CollisionCorners) : null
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
            returned = items.Count,
            truncated,
            structures = items
        }, null);
    }

    private static bool HasAnyStructureTag(Structure s, HashSet<string> targetTags)
    {
        foreach (var t in s.Tags)
        {
            var v = t.Value;
            if (!string.IsNullOrWhiteSpace(v) && targetTags.Contains(v))
            {
                return true;
            }
        }
        return false;
    }

    private static string[] ExtractStructureTags(Structure s)
    {
        List<string>? list = null;
        foreach (var t in s.Tags)
        {
            var v = t.Value;
            if (!string.IsNullOrWhiteSpace(v))
            {
                list ??= [];
                list.Add(v);
            }
        }
        if (list is null || list.Count == 0) return Array.Empty<string>();
        list.Sort(StringComparer.OrdinalIgnoreCase);
        return list.ToArray();
    }
}
