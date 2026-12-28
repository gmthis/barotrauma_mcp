using System.Text.Json;
using System.Text.Json.Serialization;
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
/// Fetches full details for up to 50 items by ID using O(1) FindItemById lookups,
/// cached SerializableProperty attribute flags, and off-main-thread JSON serialization.
/// </summary>
public sealed class SubGetItemsDetailTool : IMcpTool
{
    private const int MinItems = 1;
    private const int MaxItems = 50;

    private static readonly HashSet<string> AllowedArgs = new(StringComparer.Ordinal)
    {
        "itemIds",
        "propertyScope",
        "includePropertyMetadata",
        "onlyInGameEditable",
        "componentTypes",
        "propertyNames",
        "onlyNonDefault",
        "includeItemProperties",
        "includeEnumValues",
        "includeConnections",
        "includeInventory",
        "coordinateSpace"
    };

    private static readonly JsonElement Schema = DelegateMcpTool.ParseSchema(
        """
        {
          "type": "object",
          "properties": {
            "itemIds": { "type": "array", "items": { "type": "integer", "minimum": 0, "maximum": 65535 }, "minItems": 1, "maxItems": 50 },
            "propertyScope": { "type": "string", "enum": ["editable", "serializable", "all"], "default": "editable", "description": "'editable' (default), 'serializable' (+saveable [Serialize]), or 'all' (scalar/struct diagnostic props)." },
            "includePropertyMetadata": { "type": "boolean", "default": false, "description": "Wrap props as { value, type, editable, serializable, enumValues? }." },
            "componentTypes": { "type": "array", "items": { "type": "string" } },
            "propertyNames": { "type": "array", "items": { "type": "string" }, "description": "Exact property whitelist (bypasses propertyScope)." },
            "onlyNonDefault": { "type": "boolean", "default": false },
            "includeItemProperties": { "type": "boolean", "default": false, "description": "Include top-level Item properties and full transform/bounds." },
            "includeEnumValues": { "type": "boolean", "default": true },
            "includeConnections": { "type": "boolean", "default": true },
            "includeInventory": { "type": "boolean", "default": true },
            "coordinateSpace": { "type": "string", "enum": ["default", "mapped", "native"] }
          },
          "required": ["itemIds"],
          "additionalProperties": false
        }
        """);

    private readonly IMainThreadDispatcher _dispatcher;
    private readonly Func<ModRuntimeConfig> _configProvider;

    public string Name => "sub_get_items_detail";
    public string Description => "Inspect up to 50 items by ID: compact flat component property key-values, pins/wires, and inventory.";
    public JsonElement InputSchema => Schema;

    public SubGetItemsDetailTool(IMainThreadDispatcher dispatcher, Func<ModRuntimeConfig> configProvider)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _configProvider = configProvider ?? throw new ArgumentNullException(nameof(configProvider));
    }

    public async Task<McpToolCallResult> ExecuteAsync(JsonElement? arguments, CancellationToken cancellationToken)
    {
        if (!JsonArgHelper.TryGetObject(arguments, out var argsObj, out var err) ||
            !JsonArgHelper.ValidateAllowedProperties(argsObj, AllowedArgs, out err) ||
            !JsonArgHelper.TryGetUShortList(argsObj, "itemIds", true, MinItems, MaxItems, out var itemIds, out err) ||
            !JsonArgHelper.TryGetString(argsObj, "propertyScope", out var rawPropertyScope, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "includePropertyMetadata", false, out var includePropertyMetadata, out err) ||
            !JsonArgHelper.TryGetOptionalBool(argsObj, "onlyInGameEditable", out var onlyInGameEditable, out err) ||
            !JsonArgHelper.TryGetStringSet(argsObj, "componentTypes", out var componentTypes, out err) ||
            !JsonArgHelper.TryGetStringSet(argsObj, "propertyNames", out var propertyNames, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "onlyNonDefault", false, out var onlyNonDefault, out err) ||
            !JsonArgHelper.TryGetOptionalBool(argsObj, "includeItemProperties", out var explicitIncludeItemProperties, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "includeEnumValues", true, out var includeEnumValues, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "includeConnections", true, out var includeConnections, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "includeInventory", true, out var includeInventory, out err) ||
            !JsonArgHelper.TryGetCoordinateSpace(argsObj, out var coordinateSpace, out err))
        {
            return McpToolCallResult.Error(err ?? "Invalid arguments.");
        }

        var includeItemProperties = explicitIncludeItemProperties ?? false;
        var scanItemPropertiesForWhitelist = explicitIncludeItemProperties != false && propertyNames is { Count: > 0 };

        if (!string.IsNullOrWhiteSpace(rawPropertyScope))
        {
            var normalizedScope = rawPropertyScope.Trim().ToLowerInvariant();
            if (!PropertyInspectionPolicy.AllowedScopes.Contains(normalizedScope))
            {
                return McpToolCallResult.Error(
                    $"Parameter 'propertyScope' must be one of: {string.Join(", ", PropertyInspectionPolicy.AllowedScopes)} (got '{rawPropertyScope}').");
            }
        }

        var propertyScope = PropertyInspectionPolicy.ResolvePropertyScope(rawPropertyScope, onlyInGameEditable);

        var distinctIds = new List<ushort>(itemIds!.Count);
        var seen = new HashSet<ushort>(itemIds.Count);
        foreach (var id in itemIds)
        {
            if (seen.Add(id)) distinctIds.Add(id);
        }

        var (response, error) = await _dispatcher.InvokeAsync(
            () => CaptureDetailsOnMainThread(
                distinctIds,
                propertyScope,
                includePropertyMetadata,
                componentTypes,
                propertyNames,
                onlyNonDefault,
                includeItemProperties,
                scanItemPropertiesForWhitelist,
                includeEnumValues,
                includeConnections,
                includeInventory,
                coordinateSpace),
            cancellationToken).ConfigureAwait(false);

        return error is not null ? McpToolCallResult.Error(error) : McpToolCallResult.Json(response!);
    }

    private (SubGetItemsDetailResponse? Response, string? Error) CaptureDetailsOnMainThread(
        IReadOnlyList<ushort> requestedIds,
        string propertyScope,
        bool includePropertyMetadata,
        HashSet<string>? componentTypes,
        HashSet<string>? propertyNames,
        bool onlyNonDefault,
        bool includeItemProperties,
        bool scanItemPropertiesForWhitelist,
        bool includeEnumValues,
        bool includeConnections,
        bool includeInventory,
        string coordinateSpace)
    {
        if (!SubEditorContext.TryGetActiveSubmarine(out var sub, out _, out var error) || sub is null)
        {
            return (null, error ?? "No submarine is loaded.");
        }

        var mapper = CoordinateMapperExtensions.FromConfig(_configProvider(), coordinateSpace);
        var selectedSet = MapEntity.SelectedList;

        // Resolve target items in O(K) via Entity.FindEntityByID instead of scanning & sorting the whole submarine
        var matchedItems = new List<Item>(requestedIds.Count);
        List<ushort>? notFoundIds = null;
        for (var i = 0; i < requestedIds.Count; i++)
        {
            var id = requestedIds[i];
            var item = SubEditorContext.FindItemById(sub, id);
            if (item is null)
            {
                notFoundIds ??= [];
                notFoundIds.Add(id);
            }
            else
            {
                matchedItems.Add(item);
            }
        }

        List<HullBoundsEntry> hullEntries = [];
        HashSet<ushort> validHullIds = [];
        if (matchedItems.Count > 0)
        {
            var hulls = SubEditorContext.GetHullsUnsorted(sub);
            (hullEntries, validHullIds) = SubEditorContext.BuildHullLookup(hulls);
        }

        var foundItems = new List<ItemDetailDto>(matchedItems.Count);
        for (var i = 0; i < matchedItems.Count; i++)
        {
            var item = matchedItems[i];
            var bounds = includeItemProperties ? (BoundsDto?)mapper.FromNativeBounds(item.Rect) : null;
            var linkedToIds = ExtractLinkedToIds(item, sub);
            ushort? containerItemId = item.Container is { Removed: false } container ? container.ID : null;

            Dictionary<string, object?>? itemProperties = null;
            if (includeItemProperties || scanItemPropertiesForWhitelist)
            {
                var extractedItemProps = ExtractProperties(
                    item,
                    item.SerializableProperties ?? SerializableProperty.GetProperties(item),
                    propertyScope,
                    includePropertyMetadata,
                    includeEnumValues,
                    propertyNames,
                    onlyNonDefault,
                    mapper);
                if (includeItemProperties || extractedItemProps.Count > 0)
                {
                    itemProperties = extractedItemProps;
                }
            }

            var components = ExtractComponents(
                item,
                propertyScope,
                includePropertyMetadata,
                includeEnumValues,
                componentTypes,
                propertyNames,
                onlyNonDefault,
                mapper);

            var connections = includeConnections ? ExtractConnections(item, sub) : null;
            var inventory = includeInventory ? ExtractInventory(item) : null;
            var tags = SubEditorContext.GetItemTags(item);

            foundItems.Add(new ItemDetailDto(
                Id: item.ID,
                Name: item.Name ?? string.Empty,
                PrefabId: item.Prefab?.Identifier.Value ?? string.Empty,
                HullId: SubEditorContext.ResolveItemHullId(item, hullEntries, validHullIds),
                Position: mapper.FromNativePoint(item.Position),
                Bounds: bounds,
                Scale: includeItemProperties ? item.Scale : null,
                Rotation: includeItemProperties && MathF.Abs(item.Rotation) > 1e-3f ? item.Rotation : null,
                FlippedX: includeItemProperties && item.FlippedX ? true : null,
                FlippedY: includeItemProperties && item.FlippedY ? true : null,
                HiddenInGame: includeItemProperties && item.HiddenInGame ? true : null,
                IsSelected: (selectedSet is not null && selectedSet.Contains(item)) ? true : null,
                Tags: tags.Length > 0 ? tags : null,
                LinkedToIds: linkedToIds.Length > 0 ? linkedToIds : null,
                ContainerItemId: containerItemId,
                ItemProperties: itemProperties,
                Components: components,
                Connections: connections,
                Inventory: inventory));
        }

        return (new SubGetItemsDetailResponse(
            CoordinateSpace: mapper.EffectiveSpace,
            PropertyScope: propertyScope,
            Items: foundItems,
            NotFoundIds: notFoundIds), null);
    }

    private static ushort[] ExtractLinkedToIds(Item item, Submarine sub)
    {
        if (item.linkedTo is null || item.linkedTo.Count == 0) return Array.Empty<ushort>();

        var ids = new List<ushort>(item.linkedTo.Count);
        foreach (var target in item.linkedTo)
        {
            if (target is not null && SubEditorContext.BelongsToSubmarine(target, sub))
            {
                ids.Add(target.ID);
            }
        }
        if (ids.Count == 0) return Array.Empty<ushort>();
        ids.Sort();
        return ids.ToArray();
    }

    private static Dictionary<string, object?> ExtractProperties(
        object owner,
        Dictionary<Identifier, SerializableProperty>? properties,
        string propertyScope,
        bool includeMetadata,
        bool includeEnumValues,
        HashSet<string>? propertyNames,
        bool onlyNonDefault,
        CoordinateMapper mapper)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (properties is null || properties.Count == 0) return result;

        Dictionary<string, string>? xmlAttrs = onlyNonDefault
            ? ItemComponentPropertyHelper.GetOwnerPrefabXmlAttributes(owner)
            : null;
        var ownerType = owner.GetType();
        var hasWhitelist = propertyNames is { Count: > 0 };

        var list = new List<SerializableProperty>(properties.Count);
        foreach (var sp in properties.Values)
        {
            if (sp is null || string.IsNullOrEmpty(sp.Name)) continue;
            if (hasWhitelist && !propertyNames!.Contains(sp.Name)) continue;
            list.Add(sp);
        }
        list.Sort(static (a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));

        for (var i = 0; i < list.Count; i++)
        {
            var sp = list[i];
            var flags = ItemComponentPropertyHelper.GetPropertyFlags(sp);

            if (!hasWhitelist && !PropertyInspectionPolicy.ShouldIncludeProperty(
                    propertyScope,
                    sp.Name,
                    sp.PropertyType,
                    flags.IsEditable,
                    flags.IsSaveable,
                    flags.HasSerialize))
            {
                continue;
            }

            if (!SubEditorContext.TryGetSerializablePropertyValue(sp, owner, out var rawValue))
            {
                continue;
            }

            var formattedValue = mapper.FormatItemPropertyValue(owner, sp.Name, rawValue);

            if (onlyNonDefault && (flags.SerializeAttribute is not null || (xmlAttrs is not null && xmlAttrs.ContainsKey(sp.Name))))
            {
                var defaultVal = ItemComponentPropertyHelper.ResolvePropertyDefaultValue(
                    ownerType,
                    sp.Name,
                    sp.PropertyType,
                    flags.SerializeAttribute,
                    xmlAttrs);
                var effType = sp.PropertyType is not null
                    ? (Nullable.GetUnderlyingType(sp.PropertyType) ?? sp.PropertyType)
                    : null;
                var ignoreCase = effType == typeof(Identifier) ||
                                 effType == typeof(LanguageIdentifier) ||
                                 effType == typeof(Identifier[]);
                if (PropertyClampDetector.AreEquivalent(defaultVal, formattedValue, ignoreCase))
                {
                    continue;
                }
            }

            if (includeMetadata)
            {
                var propType = sp.PropertyType;
                var (enumValues, enumValuesNote) = PropertyInspectionPolicy.FormatEnumMetadata(
                    propType,
                    includeEnumValues);

                result[sp.Name] = new PropertyDetailDto(
                    Value: formattedValue,
                    Type: PropertyValueFormatter.FormatTypeName(propType),
                    Editable: flags.IsEditable,
                    Serializable: flags.HasSerialize,
                    EnumValues: enumValues,
                    EnumValuesNote: enumValuesNote);
            }
            else
            {
                result[sp.Name] = formattedValue;
            }
        }

        return result;
    }

    private static List<ComponentDetailDto> ExtractComponents(
        Item item,
        string propertyScope,
        bool includeMetadata,
        bool includeEnumValues,
        HashSet<string>? componentTypes,
        HashSet<string>? propertyNames,
        bool onlyNonDefault,
        CoordinateMapper mapper)
    {
        var comps = item.Components;
        if (comps is null || comps.Count == 0) return [];

        var result = new List<ComponentDetailDto>(comps.Count);
        for (var i = 0; i < comps.Count; i++)
        {
            var comp = comps[i];
            var typeName = comp.GetType().Name;
            if (componentTypes is { Count: > 0 } && !componentTypes.Contains(typeName))
            {
                continue;
            }

            var props = ExtractProperties(
                comp,
                comp.SerializableProperties ?? SerializableProperty.GetProperties(comp),
                propertyScope,
                includeMetadata,
                includeEnumValues,
                propertyNames,
                onlyNonDefault,
                mapper);

            if ((propertyNames is { Count: > 0 } || onlyNonDefault) &&
                (componentTypes is null || componentTypes.Count == 0) &&
                props.Count == 0)
            {
                continue;
            }

            result.Add(new ComponentDetailDto(
                Index: i,
                TypeName: typeName,
                Properties: props.Count > 0 ? props : null));
        }

        return result;
    }

    private static ConnectionPanelDetailDto? ExtractConnections(Item item, Submarine sub)
    {
        var panel = item.GetComponent<ConnectionPanel>();
        if (panel is null) return null;

        var pins = new List<DetailedPinDto>(panel.Connections?.Count ?? 0);
        if (panel.Connections is not null)
        {
            foreach (var conn in panel.Connections)
            {
                if (conn is null) continue;

                List<PinWireDetailDto>? wireList = null;
                if (conn.Wires is { Count: > 0 })
                {
                    wireList = new List<PinWireDetailDto>(conn.Wires.Count);
                    foreach (var wire in conn.Wires)
                    {
                        if (wire?.Item is not { Removed: false } wireItem) continue;

                        var other = wire.OtherConnection(conn);
                        ushort? targetItemId = null;
                        string? targetItemName = null;
                        string? targetPin = null;

                        if (other?.Item is { Removed: false } otherItem && SubEditorContext.BelongsToSubmarine(otherItem, sub))
                        {
                            targetItemId = otherItem.ID;
                            targetItemName = otherItem.Name;
                            targetPin = other.Name;
                        }

                        var hidden = wire.HiddenInGame || wireItem.HiddenInGame;
                        wireList.Add(new PinWireDetailDto(
                            WireItemId: wireItem.ID,
                            WirePrefabId: wireItem.Prefab?.Identifier.Value ?? "wire",
                            HiddenInGame: hidden ? true : null,
                            TargetItemId: targetItemId,
                            TargetItemName: targetItemName,
                            TargetPin: targetPin));
                    }
                    if (wireList.Count > 1) wireList.Sort(static (a, b) => a.WireItemId.CompareTo(b.WireItemId));
                    if (wireList.Count == 0) wireList = null;
                }

                var displayName = conn.DisplayName?.Value;
                if (string.Equals(displayName, conn.Name, StringComparison.Ordinal))
                {
                    displayName = null;
                }

                pins.Add(new DetailedPinDto(
                    Name: conn.Name ?? string.Empty,
                    DisplayName: string.IsNullOrWhiteSpace(displayName) ? null : displayName,
                    IsPower: conn.IsPower ? true : null,
                    IsOutput: conn.IsOutput ? true : null,
                    WireCount: wireList?.Count ?? 0,
                    MaxWires: conn.MaxWires,
                    Wires: wireList));
            }
        }

        return new ConnectionPanelDetailDto(
            PanelLocked: panel.Locked ? true : null,
            Pins: pins);
    }

    private static List<ContainerInventoryDetailDto>? ExtractInventory(Item item)
    {
        var comps = item.Components;
        if (comps is null || comps.Count == 0) return null;

        List<ContainerInventoryDetailDto>? containers = null;
        for (var i = 0; i < comps.Count; i++)
        {
            if (comps[i] is not ItemContainer container) continue;

            containers ??= [];
            var contained = new List<ContainedItemSummaryDto>();
            var allItems = container.Inventory?.AllItems;
            if (allItems is not null)
            {
                foreach (var ci in allItems)
                {
                    if (ci is null || ci.Removed) continue;
                    var tags = SubEditorContext.GetItemTags(ci);
                    contained.Add(new ContainedItemSummaryDto(
                        Id: ci.ID,
                        Name: ci.Name ?? string.Empty,
                        PrefabId: ci.Prefab?.Identifier.Value ?? string.Empty,
                        Condition: MathF.Abs(ci.Condition - ci.MaxCondition) > 0.01f ? ci.Condition : null,
                        MaxCondition: MathF.Abs(ci.Condition - ci.MaxCondition) > 0.01f ? ci.MaxCondition : null,
                        Tags: tags.Length > 0 ? tags : null));
                }
            }

            contained.Sort(static (a, b) => a.Id.CompareTo(b.Id));

            containers.Add(new ContainerInventoryDetailDto(
                ComponentIndex: i,
                Capacity: container.Capacity,
                ContainedItemCount: contained.Count,
                Locked: container.Locked ? true : null,
                Items: contained.Count > 0 ? contained : null));
        }

        return containers;
    }

    private sealed record SubGetItemsDetailResponse(
        [property: JsonPropertyName("coordinateSpace")] string CoordinateSpace,
        [property: JsonPropertyName("propertyScope")] string PropertyScope,
        [property: JsonPropertyName("items")] IReadOnlyList<ItemDetailDto> Items,
        [property: JsonPropertyName("notFoundIds")] IReadOnlyList<ushort>? NotFoundIds);

    private sealed record PropertyDetailDto(
        [property: JsonPropertyName("value")] object? Value,
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("editable")] bool Editable,
        [property: JsonPropertyName("serializable")] bool Serializable,
        [property: JsonPropertyName("enumValues")] IReadOnlyList<string>? EnumValues,
        [property: JsonPropertyName("enumValuesNote")] string? EnumValuesNote);

    private sealed record ComponentDetailDto(
        [property: JsonPropertyName("index")] int Index,
        [property: JsonPropertyName("typeName")] string TypeName,
        [property: JsonPropertyName("properties")] IReadOnlyDictionary<string, object?>? Properties);

    private sealed record PinWireDetailDto(
        [property: JsonPropertyName("wireItemId")] ushort WireItemId,
        [property: JsonPropertyName("wirePrefabId")] string WirePrefabId,
        [property: JsonPropertyName("hiddenInGame")] bool? HiddenInGame,
        [property: JsonPropertyName("targetItemId")] ushort? TargetItemId,
        [property: JsonPropertyName("targetItemName")] string? TargetItemName,
        [property: JsonPropertyName("targetPin")] string? TargetPin);

    private sealed record DetailedPinDto(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("displayName")] string? DisplayName,
        [property: JsonPropertyName("isPower")] bool? IsPower,
        [property: JsonPropertyName("isOutput")] bool? IsOutput,
        [property: JsonPropertyName("wireCount")] int WireCount,
        [property: JsonPropertyName("maxWires")] int MaxWires,
        [property: JsonPropertyName("wires")] IReadOnlyList<PinWireDetailDto>? Wires);

    private sealed record ConnectionPanelDetailDto(
        [property: JsonPropertyName("panelLocked")] bool? PanelLocked,
        [property: JsonPropertyName("pins")] IReadOnlyList<DetailedPinDto> Pins);

    private sealed record ContainedItemSummaryDto(
        [property: JsonPropertyName("id")] ushort Id,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("prefabId")] string PrefabId,
        [property: JsonPropertyName("condition")] float? Condition,
        [property: JsonPropertyName("maxCondition")] float? MaxCondition,
        [property: JsonPropertyName("tags")] IReadOnlyList<string>? Tags);

    private sealed record ContainerInventoryDetailDto(
        [property: JsonPropertyName("componentIndex")] int ComponentIndex,
        [property: JsonPropertyName("capacity")] int Capacity,
        [property: JsonPropertyName("containedItemCount")] int ContainedItemCount,
        [property: JsonPropertyName("locked")] bool? Locked,
        [property: JsonPropertyName("items")] IReadOnlyList<ContainedItemSummaryDto>? Items);

    private sealed record ItemDetailDto(
        [property: JsonPropertyName("id")] ushort Id,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("prefabId")] string PrefabId,
        [property: JsonPropertyName("hullId")] ushort? HullId,
        [property: JsonPropertyName("position")] Point2Dto Position,
        [property: JsonPropertyName("bounds")] BoundsDto? Bounds,
        [property: JsonPropertyName("scale")] float? Scale,
        [property: JsonPropertyName("rotation")] float? Rotation,
        [property: JsonPropertyName("flippedX")] bool? FlippedX,
        [property: JsonPropertyName("flippedY")] bool? FlippedY,
        [property: JsonPropertyName("hiddenInGame")] bool? HiddenInGame,
        [property: JsonPropertyName("isSelected")] bool? IsSelected,
        [property: JsonPropertyName("tags")] IReadOnlyList<string>? Tags,
        [property: JsonPropertyName("linkedToIds")] IReadOnlyList<ushort>? LinkedToIds,
        [property: JsonPropertyName("containerItemId")] ushort? ContainerItemId,
        [property: JsonPropertyName("itemProperties")] IReadOnlyDictionary<string, object?>? ItemProperties,
        [property: JsonPropertyName("components")] IReadOnlyList<ComponentDetailDto> Components,
        [property: JsonPropertyName("connections")] ConnectionPanelDetailDto? Connections,
        [property: JsonPropertyName("inventory")] IReadOnlyList<ContainerInventoryDetailDto>? Inventory);
}
