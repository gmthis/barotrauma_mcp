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
/// Returns currently selected entities in the Submarine Editor.
/// Skips Hull scanning when selection is empty, omits unrotated corners and null/default fields,
/// filters noisy runtime properties via PropertyInspectionPolicy, and serializes JSON off the main thread.
/// </summary>
public sealed class EditorGetSelectedTool : IMcpTool
{
    private static readonly HashSet<string> AllowedArgs = new(StringComparer.Ordinal)
    {
        "onlyItems",
        "includeDetails",
        "includeConnections",
        "includeCorners",
        "propertyScope",
        "onlyInGameEditable",
        "limit",
        "coordinateSpace"
    };

    private static readonly JsonElement Schema = DelegateMcpTool.ParseSchema(
        """
        {
          "type": "object",
          "properties": {
            "onlyItems": { "type": "boolean", "default": false },
            "includeDetails": { "type": "boolean", "default": false, "description": "Include ItemComponent properties (max 50 items)." },
            "includeConnections": { "type": "boolean", "default": true },
            "includeCorners": { "type": "boolean", "default": false, "description": "Include 4-point corners even when rotation == 0." },
            "propertyScope": { "type": "string", "enum": ["editable", "serializable", "all"], "default": "editable" },
            "limit": { "type": "integer", "minimum": 1, "maximum": 500, "default": 100 },
            "coordinateSpace": { "type": "string", "enum": ["default", "mapped", "native"] }
          },
          "additionalProperties": false
        }
        """);

    private readonly IMainThreadDispatcher _dispatcher;
    private readonly Func<ModRuntimeConfig> _configProvider;

    public string Name => "editor_get_selected";
    public string Description => "Get currently selected entities in the Submarine Editor with bounds, hulls, components, connections, and optional properties.";
    public JsonElement InputSchema => Schema;

    public EditorGetSelectedTool(IMainThreadDispatcher dispatcher, Func<ModRuntimeConfig> configProvider)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _configProvider = configProvider ?? throw new ArgumentNullException(nameof(configProvider));
    }

    public async Task<McpToolCallResult> ExecuteAsync(JsonElement? arguments, CancellationToken cancellationToken)
    {
        if (!JsonArgHelper.TryGetObject(arguments, out var argsObj, out var err) ||
            !JsonArgHelper.ValidateAllowedProperties(argsObj, AllowedArgs, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "onlyItems", false, out var onlyItems, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "includeDetails", false, out var includeDetails, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "includeConnections", true, out var includeConnections, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "includeCorners", false, out var includeCorners, out err) ||
            !JsonArgHelper.TryGetString(argsObj, "propertyScope", out var rawScope, out err) ||
            !JsonArgHelper.TryGetOptionalBool(argsObj, "onlyInGameEditable", out var onlyInGameEditable, out err) ||
            !JsonArgHelper.TryGetInt(argsObj, "limit", 100, 1, 500, out var limit, out err) ||
            !JsonArgHelper.TryGetCoordinateSpace(argsObj, out var coordinateSpace, out err))
        {
            return McpToolCallResult.Error(err ?? "Invalid arguments.");
        }

        var propertyScope = PropertyInspectionPolicy.ResolvePropertyScope(rawScope, onlyInGameEditable);

        var (payload, error) = await _dispatcher.InvokeAsync(
            () => CaptureSelectedOnMainThread(onlyItems, includeDetails, includeConnections, includeCorners, propertyScope, limit, coordinateSpace),
            cancellationToken).ConfigureAwait(false);

        return error is not null ? McpToolCallResult.Error(error) : McpToolCallResult.Json(payload!);
    }

    private (object? Payload, string? Error) CaptureSelectedOnMainThread(
        bool onlyItems,
        bool includeDetails,
        bool includeConnections,
        bool includeCorners,
        string propertyScope,
        int limit,
        string coordinateSpace)
    {
        var mapper = CoordinateMapperExtensions.FromConfig(_configProvider(), coordinateSpace);
        if (!SubEditorContext.TryGetActiveSubmarine(out var sub, out _, out var error, requireSubEditor: true) || sub is null)
        {
            return (null, error ?? "Submarine Editor is not active.");
        }

        var rawSelected = MapEntity.SelectedList;
        var matched = new List<MapEntity>(rawSelected?.Count ?? 0);
        if (rawSelected is not null)
        {
            foreach (var entity in rawSelected)
            {
                if (!SubEditorContext.BelongsToSubmarine(entity, sub)) continue;
                if (onlyItems && entity is not Item) continue;
                matched.Add(entity);
            }
        }

        var cam = Screen.Selected?.Cam;
        if (matched.Count == 0)
        {
            return (new
            {
                coordinateSpace = mapper.EffectiveSpace,
                totalSelected = 0,
                returned = 0,
                camera = cam is not null ? new { position = mapper.FromNativePoint(cam.Position), zoom = cam.Zoom } : null,
                entities = Array.Empty<object>()
            }, null);
        }

        matched.Sort(static (a, b) => a.ID.CompareTo(b.ID));

        var hulls = SubEditorContext.GetHullsUnsorted(sub);
        var (hullEntries, validHullIds) = SubEditorContext.BuildHullLookup(hulls);

        var selectedItemCount = 0;
        var boundsList = new List<BoundsDto>(matched.Count);
        for (var i = 0; i < matched.Count; i++)
        {
            var e = matched[i];
            if (e is Item) selectedItemCount++;
            boundsList.Add(SubEditorContext.ToBoundsDto(e.Rect));
        }

        var mergedBounds = mapper.FromNativeBounds(BaroGeometry.MergeBounds(boundsList));
        var truncated = matched.Count > limit;
        var returnCount = Math.Min(matched.Count, limit);
        var entitiesOut = new List<object>(returnCount);
        const int MaxDetailedItems = 50;
        var detailedCount = 0;

        for (var i = 0; i < returnCount; i++)
        {
            var entity = matched[i];
            if (entity is Item item)
            {
                var hullId = SubEditorContext.ResolveItemHullId(item, hullEntries, validHullIds);
                var isRotated = MathF.Abs(item.Rotation) > 1e-3f;
                Corners4Dto? corners = includeCorners || isRotated
                    ? mapper.FromNativeCorners(SubEditorContext.GetItemCollisionInfo(item).CollisionCorners)
                    : null;
                object? connections = includeConnections ? ExtractConnectionsSummary(item) : null;
                object? details = null;
                if (includeDetails && detailedCount < MaxDetailedItems)
                {
                    details = ExtractItemDetails(item, propertyScope, mapper);
                    detailedCount++;
                }

                var tags = SubEditorContext.GetItemTags(item);
                var comps = SubEditorContext.GetComponentTypeNames(item);
                var isWire = SubEditorContext.IsWireItem(item);

                entitiesOut.Add(new
                {
                    entityId = item.ID,
                    entityType = "Item",
                    name = item.Name,
                    prefabId = item.Prefab?.Identifier.Value ?? string.Empty,
                    isModded = item.Prefab?.IsModded == true ? (bool?)true : null,
                    position = mapper.FromNativePoint(item.Position),
                    bounds = mapper.FromNativeBounds(item.Rect),
                    corners,
                    scale = MathF.Abs(item.Scale - 1f) > 1e-3f ? (float?)item.Scale : null,
                    rotation = isRotated ? (float?)item.Rotation : null,
                    layer = string.IsNullOrEmpty(item.Layer) ? null : item.Layer,
                    hullId,
                    tags = tags.Length > 0 ? tags : null,
                    components = comps.Length > 0 ? comps : null,
                    isWire = isWire ? (bool?)true : null,
                    isContained = item.IsContained ? (bool?)true : null,
                    containerItemId = item.ParentInventory?.Owner is Item owner ? (ushort?)owner.ID : null,
                    connections,
                    details
                });
            }
            else
            {
                ushort? hullId = entity is Hull h
                    ? h.ID
                    : BaroGeometry.FindContainingHullId(entity.Position.X, entity.Position.Y, hullEntries, null);
                var st = entity as Structure;
                var isRotated = st is not null && (MathF.Abs(st.Rotation) > 1e-3f || MathF.Abs(st.BodyRotation) > 1e-3f);
                Corners4Dto? corners = st is not null && (includeCorners || isRotated)
                    ? mapper.FromNativeCorners(SubEditorContext.GetStructureCollisionInfo(st).CollisionCorners)
                    : null;

                entitiesOut.Add(new
                {
                    entityId = entity.ID,
                    entityType = entity.GetType().Name,
                    name = entity.Name,
                    prefabId = entity.Prefab?.Identifier.Value,
                    isModded = entity.Prefab?.IsModded == true ? (bool?)true : null,
                    position = mapper.FromNativePoint(entity.Position),
                    bounds = mapper.FromNativeBounds(entity.Rect),
                    corners,
                    layer = string.IsNullOrEmpty(entity.Layer) ? null : entity.Layer,
                    hullId,
                    roomName = entity is Hull hull && !string.IsNullOrEmpty(hull.RoomName) ? hull.RoomName : null
                });
            }
        }

        return (new
        {
            coordinateSpace = mapper.EffectiveSpace,
            totalSelected = matched.Count,
            selectedItemCount,
            returned = entitiesOut.Count,
            truncated = truncated ? (bool?)true : null,
            detailsTruncated = includeDetails && selectedItemCount > MaxDetailedItems ? (bool?)true : null,
            mergedBounds,
            camera = cam is not null
                ? new { position = mapper.FromNativePoint(cam.Position), zoom = cam.Zoom }
                : null,
            entities = entitiesOut
        }, null);
    }

    private static object? ExtractConnectionsSummary(Item item)
    {
        var panel = item.GetComponent<ConnectionPanel>();
        if (panel is null) return null;

        var pins = new List<object>(panel.Connections.Count);
        foreach (var conn in panel.Connections)
        {
            List<object>? wireList = null;
            if (conn.Wires is { Count: > 0 })
            {
                wireList = new List<object>(conn.Wires.Count);
                foreach (var wire in conn.Wires)
                {
                    if (wire?.Item is not { Removed: false }) continue;
                    var other = wire.OtherConnection(conn);
                    wireList.Add(new
                    {
                        wireItemId = wire.Item.ID,
                        otherItemId = other?.Item?.ID,
                        otherItemName = other?.Item?.Name,
                        otherPin = other?.Name
                    });
                }
                if (wireList.Count == 0) wireList = null;
            }

            pins.Add(new
            {
                name = conn.Name,
                isPower = conn.IsPower ? (bool?)true : null,
                isOutput = conn.IsOutput ? (bool?)true : null,
                wireCount = wireList?.Count ?? 0,
                maxWires = conn.MaxWires,
                wires = wireList
            });
        }

        return new { locked = panel.Locked ? (bool?)true : null, pins };
    }

    private static object ExtractItemDetails(Item item, string propertyScope, CoordinateMapper mapper)
    {
        var itemProps = ExtractSerializableProps(item, item.SerializableProperties, propertyScope, mapper);
        var compProps = new List<object>();

        for (var i = 0; i < item.Components.Count; i++)
        {
            var comp = item.Components[i];
            var props = ExtractSerializableProps(comp, comp.SerializableProperties, propertyScope, mapper);
            if (props.Count > 0)
            {
                compProps.Add(new
                {
                    component = comp.GetType().Name,
                    componentIndex = i,
                    properties = props
                });
            }
        }

        return new
        {
            itemProperties = itemProps.Count > 0 ? itemProps : null,
            componentProperties = compProps
        };
    }

    private static Dictionary<string, object?> ExtractSerializableProps(
        object target,
        Dictionary<Identifier, SerializableProperty>? properties,
        string propertyScope,
        CoordinateMapper mapper)
    {
        var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (properties is null || properties.Count == 0) return dict;

        foreach (var sp in properties.Values)
        {
            if (sp is null || string.IsNullOrEmpty(sp.Name)) continue;
            var flags = ItemComponentPropertyHelper.GetPropertyFlags(sp);
            if (!PropertyInspectionPolicy.ShouldIncludeProperty(
                    propertyScope,
                    sp.Name,
                    sp.PropertyType,
                    flags.IsEditable,
                    flags.IsSaveable,
                    flags.HasSerialize))
            {
                continue;
            }

            if (SubEditorContext.TryGetSerializablePropertyValue(sp, target, out var rawValue))
            {
                dict[sp.Name] = mapper.FormatItemPropertyValue(target, sp.Name, rawValue);
            }
        }

        return dict;
    }
}
