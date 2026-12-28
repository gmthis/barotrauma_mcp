using System.Text.Json;
using System.Xml.Linq;
using Barotrauma;
using BarotraumaMcp.Core.Dispatch;
using BarotraumaMcp.Core.Protocol;
using BarotraumaMcp.Core.Submarine;
using BarotraumaMcp.Core.Tools;
using BarotraumaMcp.Mod.Editor;

namespace BarotraumaMcp.Mod.Tools;

/// <summary>
/// Searches Barotrauma's loaded ItemPrefab, StructurePrefab, and ItemAssemblyPrefab catalogs
/// using BaroPrefabCatalogCache (offloading filtering, ranking, pagination, and JSON serialization
/// off the main thread).
/// </summary>
public sealed class BaroSearchPrefabsTool : IMcpTool
{
    private static readonly HashSet<string> AllowedArgs = new(StringComparer.Ordinal)
    {
        "query",
        "entityType",
        "categories",
        "tagsAny",
        "includeHidden",
        "onlyWireable",
        "detailLevel",
        "includeEditableProperties",
        "includeCorners",
        "offset",
        "limit"
    };

    private static readonly HashSet<string> SkipXmlElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "Sprite", "BrokenSprite", "DecorativeSprite", "InventoryIcon",
        "Body", "Price", "Fabricate", "Deconstruct", "PreferredContainer", "Upgrade", "Trigger"
    };

    private static readonly JsonElement Schema = DelegateMcpTool.ParseSchema(
        """
        {
          "type": "object",
          "properties": {
            "query": { "type": "string", "description": "Substring matched against prefabId, name, aliases, and tags." },
            "entityType": { "type": "string", "enum": ["item", "structure", "assembly", "all"], "default": "item" },
            "categories": { "type": "array", "items": { "type": "string" }, "description": "MapEntityCategory names (e.g. Electrical, Machine, Structure)." },
            "tagsAny": { "type": "array", "items": { "type": "string" } },
            "includeHidden": { "type": "boolean", "default": false },
            "onlyWireable": { "type": "boolean", "default": false, "description": "Only items with ConnectionPanel." },
            "detailLevel": { "type": "string", "enum": ["coarse", "standard", "detailed"], "default": "standard" },
            "includeEditableProperties": { "type": "boolean", "default": false, "description": "For detailed items, include configurable component properties." },
            "includeCorners": { "type": "boolean", "default": false },
            "offset": { "type": "integer", "minimum": 0, "maximum": 100000, "default": 0 },
            "limit": { "type": "integer", "minimum": 1, "maximum": 500, "description": "Max results (caps: coarse 500, standard 200, detailed 50)." }
          },
          "additionalProperties": false
        }
        """);

    private readonly IMainThreadDispatcher _dispatcher;

    public string Name => "baro_search_prefabs";
    public string Description => "Search loaded ItemPrefabs, StructurePrefabs, and ItemAssemblyPrefabs by keyword, category, tags, or wireability.";
    public JsonElement InputSchema => Schema;

    public BaroSearchPrefabsTool(IMainThreadDispatcher dispatcher)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
    }

    public async Task<McpToolCallResult> ExecuteAsync(JsonElement? arguments, CancellationToken cancellationToken)
    {
        if (!JsonArgHelper.TryGetObject(arguments, out var argsObj, out var err) ||
            !JsonArgHelper.ValidateAllowedProperties(argsObj, AllowedArgs, out err) ||
            !JsonArgHelper.TryGetString(argsObj, "query", out var query, out err) ||
            !JsonArgHelper.TryGetString(argsObj, "entityType", out var entityTypeRaw, out err) ||
            !JsonArgHelper.TryGetString(argsObj, "detailLevel", out var detailLevelRaw, out err) ||
            !JsonArgHelper.TryGetStringSet(argsObj, "categories", out var categories, out err) ||
            !JsonArgHelper.TryGetStringSet(argsObj, "tagsAny", out var tagsAny, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "includeHidden", false, out var includeHidden, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "onlyWireable", false, out var onlyWireable, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "includeEditableProperties", false, out var includeEditableProperties, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "includeCorners", false, out var includeCorners, out err) ||
            !JsonArgHelper.TryGetInt(argsObj, "offset", 0, 0, 100000, out var offset, out err))
        {
            return McpToolCallResult.Error(err ?? "Invalid arguments.");
        }

        var entityType = string.IsNullOrWhiteSpace(entityTypeRaw) ? "item" : entityTypeRaw.Trim().ToLowerInvariant();
        if (entityType is not ("item" or "structure" or "assembly" or "all"))
        {
            return McpToolCallResult.Error($"Invalid entityType '{entityTypeRaw}'. Allowed values: item, structure, assembly, all.");
        }

        var detailLevel = string.IsNullOrWhiteSpace(detailLevelRaw) ? "standard" : detailLevelRaw.Trim().ToLowerInvariant();
        if (detailLevel is not ("coarse" or "standard" or "detailed"))
        {
            return McpToolCallResult.Error($"Invalid detailLevel '{detailLevelRaw}'. Allowed values: coarse, standard, detailed.");
        }

        var defaultLimit = PrefabSearchFilter.GetDefaultLimitForDetailLevel(detailLevel);
        var maxLimit = PrefabSearchFilter.GetMaxLimitForDetailLevel(detailLevel);
        if (!JsonArgHelper.TryGetInt(argsObj, "limit", defaultLimit, 1, maxLimit, out var limit, out err))
        {
            return McpToolCallResult.Error(err ?? $"Invalid 'limit' for detailLevel '{detailLevel}' (1..{maxLimit}).");
        }

        var criteria = new PrefabSearchFilter.Criteria(
            Query: query,
            Categories: categories,
            TagsAny: tagsAny,
            IncludeHidden: includeHidden,
            OnlyWireable: onlyWireable,
            Offset: offset,
            Limit: limit,
            EntityType: entityType,
            DetailLevel: detailLevel);

        // Main thread: fetch cached snapshot (microseconds on cache hit)
        var catalog = await _dispatcher.InvokeAsync(
            BaroPrefabCatalogCache.GetOrBuildPrefabCatalog,
            cancellationToken).ConfigureAwait(false);

        // Background thread: filter, rank, paginate over immutable cached summaries
        IReadOnlyList<PrefabSearchFilter.PrefabSummary> source = entityType switch
        {
            "item" => catalog.ItemSummaries,
            "structure" => catalog.StructureSummaries,
            "assembly" => catalog.AssemblySummaries,
            _ => CombineAll(catalog)
        };

        var result = PrefabSearchFilter.Execute(source, criteria);

        List<object> formatted;
        if (detailLevel == "detailed" || entityType is "assembly" or "all")
        {
            // Only format the small paginated slice (<=50 detailed items) on main thread if touching game prefab objects
            formatted = await _dispatcher.InvokeAsync(
                () => FormatPage(result.Prefabs, catalog, criteria, includeEditableProperties, includeCorners),
                cancellationToken).ConfigureAwait(false);
        }
        else
        {
            formatted = FormatPageLight(result.Prefabs, criteria, includeCorners);
        }

        var response = new
        {
            entityType = criteria.EntityType,
            detailLevel = criteria.DetailLevel,
            totalCatalogCount = source.Count,
            totalMatched = result.TotalMatched,
            offset = result.Offset,
            limit = result.Limit,
            returned = formatted.Count,
            truncated = result.Truncated,
            cornersNote = includeCorners ? "Local corners centered at (0,0) in Y-up pixels; add target (x,y) for world corners." : null,
            prefabs = formatted
        };

        return McpToolCallResult.Json(response);
    }

    private static List<PrefabSearchFilter.PrefabSummary> CombineAll(BaroPrefabCatalogCache.PrefabCatalogSnapshot catalog)
    {
        var all = new List<PrefabSearchFilter.PrefabSummary>(
            catalog.ItemSummaries.Count + catalog.StructureSummaries.Count + catalog.AssemblySummaries.Count);
        all.AddRange(catalog.ItemSummaries);
        all.AddRange(catalog.StructureSummaries);
        all.AddRange(catalog.AssemblySummaries);
        return all;
    }

    private static List<object> FormatPageLight(
        List<PrefabSearchFilter.PrefabSummary> page,
        PrefabSearchFilter.Criteria criteria,
        bool includeCorners)
    {
        var formatted = new List<object>(page.Count);
        var includeEntityType = criteria.EntityType == "all";
        for (var i = 0; i < page.Count; i++)
        {
            var p = page[i];
            Corners4Dto? corners = includeCorners
                ? (p.CollisionCorners ?? BaroGeometry.ComputeRotatedCorners(0f, 0f, p.Width, p.Height))
                : null;

            formatted.Add(criteria.DetailLevel == "coarse"
                ? BuildCoarsePrefab(p, includeEntityType, corners)
                : BuildStandardPrefab(p, includeEntityType, corners));
        }
        return formatted;
    }

    private static List<object> FormatPage(
        List<PrefabSearchFilter.PrefabSummary> page,
        BaroPrefabCatalogCache.PrefabCatalogSnapshot catalog,
        PrefabSearchFilter.Criteria criteria,
        bool includeEditableProperties,
        bool includeCorners)
    {
        var formatted = new List<object>(page.Count);
        var includeEntityType = criteria.EntityType == "all";

        for (var i = 0; i < page.Count; i++)
        {
            var p = page[i];
            if (p.EntityType == "assembly" && catalog.AssemblyLookup.TryGetValue(p.PrefabId, out var aPrefab))
            {
                formatted.Add(BuildAssemblyPrefab(p, aPrefab, criteria.DetailLevel, includeEntityType));
                continue;
            }

            Corners4Dto? corners = includeCorners
                ? (p.CollisionCorners ?? BaroGeometry.ComputeRotatedCorners(0f, 0f, p.Width, p.Height))
                : null;

            if (criteria.DetailLevel == "coarse")
            {
                formatted.Add(BuildCoarsePrefab(p, includeEntityType, corners));
            }
            else if (criteria.DetailLevel == "detailed")
            {
                if (p.EntityType == "structure" && catalog.StructureLookup.TryGetValue(p.PrefabId, out var sEntry))
                {
                    formatted.Add(BuildDetailedStructurePrefab(p, sEntry.Prefab, sEntry.Collision, includeCorners));
                }
                else if (catalog.ItemLookup.TryGetValue(p.PrefabId, out var iEntry))
                {
                    formatted.Add(BuildDetailedItemPrefab(p, iEntry.Prefab, iEntry.Collision, includeEditableProperties, includeCorners));
                }
                else
                {
                    formatted.Add(BuildStandardPrefab(p, includeEntityType, corners));
                }
            }
            else
            {
                formatted.Add(BuildStandardPrefab(p, includeEntityType, corners));
            }
        }

        return formatted;
    }

    private static object BuildCoarsePrefab(PrefabSearchFilter.PrefabSummary p, bool includeEntityType, Corners4Dto? corners) => new
    {
        prefabId = p.PrefabId,
        entityType = includeEntityType ? p.EntityType : null,
        name = p.Name,
        category = p.Category,
        size = new Size2Dto(p.Width, p.Height),
        hasBody = p.HasBody ? (bool?)true : null,
        corners
    };

    private static object BuildAssemblyPrefab(
        PrefabSearchFilter.PrefabSummary p,
        ItemAssemblyPrefab prefab,
        string detailLevel,
        bool includeEntityType)
    {
        var b = prefab.Bounds;
        var entityCount = prefab.configElement is not null
            ? prefab.configElement.Elements().Count()
            : (prefab.DisplayEntities.IsDefault ? 0 : prefab.DisplayEntities.Length);

        if (detailLevel == "coarse")
        {
            return new
            {
                prefabId = p.PrefabId,
                entityType = includeEntityType ? "assembly" : null,
                name = p.Name,
                size = new Size2Dto(b.Width, b.Height),
                entityCount
            };
        }

        var desc = prefab.Description.Value;
        var bounds = new BoundsDto(b.X, b.X + b.Width, b.Y, b.Y + b.Height);
        return new
        {
            prefabId = p.PrefabId,
            entityType = includeEntityType ? "assembly" : null,
            name = p.Name,
            description = string.IsNullOrWhiteSpace(desc) ? null : desc,
            size = new Size2Dto(b.Width, b.Height),
            bounds,
            entityCount,
            filePath = detailLevel == "detailed" ? prefab.ContentFile?.Path?.Value : null,
            hideInMenus = prefab.HideInMenus ? (bool?)true : null,
            isModded = prefab.IsModded ? (bool?)true : null
        };
    }

    private static object BuildStandardPrefab(PrefabSearchFilter.PrefabSummary p, bool includeEntityType, Corners4Dto? corners) => new
    {
        prefabId = p.PrefabId,
        entityType = includeEntityType ? p.EntityType : null,
        name = p.Name,
        originalName = string.Equals(p.OriginalName, p.Name, StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(p.OriginalName)
            ? null
            : p.OriginalName,
        category = p.Category,
        tags = p.Tags.Length > 0 ? p.Tags : null,
        aliases = p.Aliases.Length > 0 ? p.Aliases : null,
        size = new Size2Dto(p.Width, p.Height),
        scale = MathF.Abs(p.Scale - 1f) > 1e-3f ? (float?)p.Scale : null,
        hasBody = p.HasBody ? (bool?)true : null,
        linkable = p.Linkable ? (bool?)true : null,
        hasConnectionPanel = p.HasConnectionPanel ? (bool?)true : null,
        isModded = p.IsModded ? (bool?)true : null,
        corners
    };

    private static object BuildDetailedItemPrefab(
        PrefabSearchFilter.PrefabSummary p,
        ItemPrefab prefab,
        SubEditorContext.PrefabCollisionInfo col,
        bool includeEditableProperties,
        bool includeCorners)
    {
        var (components, connectionPins) = ParseItemXmlPlacementDetails(prefab.ConfigElement);
        var allowedLinks = SafeIdentifierStrings(prefab.AllowedLinks);
        var desc = prefab.Description.Value;

        return new
        {
            prefabId = p.PrefabId,
            entityType = "item",
            name = p.Name,
            originalName = string.Equals(p.OriginalName, p.Name, StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(p.OriginalName)
                ? null
                : p.OriginalName,
            description = string.IsNullOrWhiteSpace(desc) ? null : desc,
            category = p.Category,
            subcategory = string.IsNullOrWhiteSpace(prefab.Subcategory) ? null : prefab.Subcategory,
            tags = p.Tags.Length > 0 ? p.Tags : null,
            aliases = p.Aliases.Length > 0 ? p.Aliases : null,
            size = col.ScaledSize,
            unscaledSize = MathF.Abs(prefab.Scale - 1f) > 1e-3f ? (Size2Dto?)col.Size : null,
            scale = prefab.Scale,
            collision = new
            {
                source = col.CollisionSource,
                hasBody = col.HasBody,
                shape = col.Shape,
                width = col.BodyWidth,
                height = col.BodyHeight,
                radius = col.BodyRadius > 0f ? (float?)col.BodyRadius : null,
                corners = includeCorners ? (Corners4Dto?)col.CollisionCorners : null
            },
            placement = new
            {
                resizeHorizontal = prefab.ResizeHorizontal,
                resizeVertical = prefab.ResizeVertical,
                canFlipX = prefab.CanFlipX,
                canFlipY = prefab.CanFlipY,
                canSpriteFlipX = prefab.CanSpriteFlipX,
                canSpriteFlipY = prefab.CanSpriteFlipY,
                allowRotatingInEditor = prefab.AllowRotatingInEditor,
                linkable = prefab.Linkable,
                allowedLinks = allowedLinks.Length > 0 ? allowedLinks : null
            },
            hasConnectionPanel = p.HasConnectionPanel ? (bool?)true : null,
            connectionPins = connectionPins.Length > 0 ? connectionPins : null,
            components = components.Length > 0 ? components : null,
            componentProperties = includeEditableProperties
                ? ItemComponentPropertyHelper.ExtractPrefabComponentProperties(prefab.ConfigElement)
                : null,
            isModded = p.IsModded ? (bool?)true : null
        };
    }

    private static object BuildDetailedStructurePrefab(
        PrefabSearchFilter.PrefabSummary p,
        StructurePrefab prefab,
        SubEditorContext.PrefabCollisionInfo col,
        bool includeCorners)
    {
        var allowedLinks = SafeIdentifierStrings(prefab.AllowedLinks);
        var desc = prefab.Description.Value;
        var hasBodyRot = MathF.Abs(col.BodyRotation) > 1e-3f;
        var hasBodyOffset = MathF.Abs(col.BodyOffset.X) > 1e-3f || MathF.Abs(col.BodyOffset.Y) > 1e-3f;

        return new
        {
            prefabId = p.PrefabId,
            entityType = "structure",
            name = p.Name,
            originalName = string.Equals(p.OriginalName, p.Name, StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(p.OriginalName)
                ? null
                : p.OriginalName,
            description = string.IsNullOrWhiteSpace(desc) ? null : desc,
            category = p.Category,
            subcategory = string.IsNullOrWhiteSpace(prefab.Subcategory) ? null : prefab.Subcategory,
            tags = p.Tags.Length > 0 ? p.Tags : null,
            aliases = p.Aliases.Length > 0 ? p.Aliases : null,
            size = col.ScaledSize,
            unscaledSize = MathF.Abs(prefab.Scale - 1f) > 1e-3f ? (Size2Dto?)col.Size : null,
            scale = prefab.Scale,
            collision = new
            {
                source = col.CollisionSource,
                hasBody = col.HasBody,
                shape = col.Shape,
                width = col.BodyWidth,
                height = col.BodyHeight,
                offset = hasBodyOffset ? (Point2Dto?)col.BodyOffset : null,
                rotation = hasBodyRot ? (float?)col.BodyRotation : null,
                corners = includeCorners || hasBodyRot ? (Corners4Dto?)col.CollisionCorners : null
            },
            placement = new
            {
                resizeHorizontal = prefab.ResizeHorizontal,
                resizeVertical = prefab.ResizeVertical,
                canSpriteFlipX = prefab.CanSpriteFlipX,
                canSpriteFlipY = prefab.CanSpriteFlipY,
                allowRotatingInEditor = prefab.AllowRotatingInEditor,
                isPlatform = prefab.Platform,
                allowAttachItems = prefab.AllowAttachItems,
                castShadow = prefab.CastShadow,
                noAiTarget = prefab.NoAITarget ? (bool?)true : null,
                health = prefab.Health,
                stairDirection = prefab.StairDirection != Direction.None ? prefab.StairDirection.ToString() : null,
                stairAngle = prefab.StairDirection != Direction.None ? (float?)prefab.StairAngle : null,
                linkable = prefab.Linkable ? (bool?)true : null,
                allowedLinks = allowedLinks.Length > 0 ? allowedLinks : null
            },
            isModded = p.IsModded ? (bool?)true : null
        };
    }

    private static (string[] Components, object[] ConnectionPins) ParseItemXmlPlacementDetails(XElement? cfg)
    {
        if (cfg is null)
        {
            return (Array.Empty<string>(), Array.Empty<object>());
        }

        var components = new List<string>();
        var pins = new List<object>();

        foreach (var child in cfg.Elements())
        {
            var localName = child.Name.LocalName;
            if (string.Equals(localName, "ConnectionPanel", StringComparison.OrdinalIgnoreCase))
            {
                components.Add("ConnectionPanel");
                foreach (var pinElem in child.Elements())
                {
                    var tag = pinElem.Name.LocalName;
                    if (!string.Equals(tag, "input", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(tag, "output", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string pinName = string.Empty;
                    bool isPower = false;
                    foreach (var attr in pinElem.Attributes())
                    {
                        if (string.Equals(attr.Name.LocalName, "name", StringComparison.OrdinalIgnoreCase))
                        {
                            pinName = attr.Value;
                        }
                        else if (string.Equals(attr.Name.LocalName, "power", StringComparison.OrdinalIgnoreCase) &&
                                 string.Equals(attr.Value, "true", StringComparison.OrdinalIgnoreCase))
                        {
                            isPower = true;
                        }
                    }

                    if (!isPower && pinName.Contains("power", StringComparison.OrdinalIgnoreCase))
                    {
                        isPower = true;
                    }

                    pins.Add(new
                    {
                        name = pinName,
                        direction = tag.ToLowerInvariant(),
                        isPower = isPower ? (bool?)true : null
                    });
                }
            }
            else if (!SkipXmlElements.Contains(localName))
            {
                components.Add(localName);
            }
        }

        return (components.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), pins.ToArray());
    }

    private static string[] SafeIdentifierStrings(IEnumerable<Identifier>? items)
    {
        if (items is null) return Array.Empty<string>();
        List<string>? list = null;
        foreach (var t in items)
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
