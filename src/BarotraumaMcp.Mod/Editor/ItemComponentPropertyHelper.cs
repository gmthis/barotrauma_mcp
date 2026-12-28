using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using BarotraumaMcp.Core.Submarine;
using Microsoft.Xna.Framework;

namespace BarotraumaMcp.Mod.Editor;

/// <summary>
/// Shared helper for resolving Barotrauma ItemComponent CLR types (vanilla + native plugins),
/// inspecting prefab editable/serializable component properties without spawning entities,
/// and parsing/validating/applying inline componentProperties during sub_spawn_item.
/// </summary>
public static class ItemComponentPropertyHelper
{
    public readonly record struct SerializablePropertyFlags(
        bool IsEditable,
        bool IsReadOnlyEditable,
        bool HasSerialize,
        bool IsSaveable,
        Serialize? SerializeAttribute);

    private sealed record CachedConfigurableProp(
        string Name,
        Type PropertyType,
        string FormattedTypeName,
        bool IsEditable,
        Serialize? SerializeAttr,
        object? Min,
        object? Max,
        int? MaxLength,
        string[]? EnumValues,
        string? EnumValuesNote);

    private sealed record CachedDryRunProp(
        PropertyInfo PropInfo,
        bool IsEditable,
        bool IsReadOnlyEditable,
        bool HasSerialize);

    private static readonly ConcurrentDictionary<Type, CachedConfigurableProp[]> ConfigurablePropsCache = new();
    private static readonly ConcurrentDictionary<Type, Dictionary<string, CachedDryRunProp>> DryRunPropsCache = new();
    private static readonly ConcurrentDictionary<SerializableProperty, SerializablePropertyFlags> SpFlagsCache = new(ReferenceEqualityComparer.Instance);
    private static readonly ConcurrentDictionary<XElement, Dictionary<string, string>> XmlAttrDictCache = new(ReferenceEqualityComparer.Instance);

    public static void ClearCaches()
    {
        ConfigurablePropsCache.Clear();
        DryRunPropsCache.Clear();
        SpFlagsCache.Clear();
        XmlAttrDictCache.Clear();
        _cachedComponentTypes = null;
        _cachedPluginCount = -1;
    }

    /// <summary>
    /// Cached lookup of [Editable] / [Serialize] flags on a Barotrauma SerializableProperty,
    /// avoiding repeated LINQ OfType/FirstOrDefault allocations on hot paths.
    /// </summary>
    public static SerializablePropertyFlags GetPropertyFlags(SerializableProperty sp)
    {
        return SpFlagsCache.GetOrAdd(sp, static prop =>
        {
            Editable? editableAttr = null;
            Serialize? serializeAttr = null;
            var attrs = prop.Attributes;
            if (attrs is not null)
            {
                for (var i = 0; i < attrs.Length; i++)
                {
                    if (editableAttr is null && attrs[i] is Editable e)
                    {
                        editableAttr = e;
                    }
                    else if (serializeAttr is null && attrs[i] is Serialize s)
                    {
                        serializeAttr = s;
                    }
                }
            }

            return new SerializablePropertyFlags(
                IsEditable: editableAttr is not null && !editableAttr.ReadOnly,
                IsReadOnlyEditable: editableAttr is not null && editableAttr.ReadOnly,
                HasSerialize: serializeAttr is not null,
                IsSaveable: serializeAttr is not null && serializeAttr.IsSaveable == IsPropertySaveable.Yes,
                SerializeAttribute: serializeAttr);
        });
    }
    private static readonly HashSet<string> NonComponentXmlElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "Sprite", "BrokenSprite", "DecorativeSprite", "InventoryIcon",
        "Body", "Price", "Fabricate", "Deconstruct", "PreferredContainer",
        "Upgrade", "Trigger", "UpgradePreviewSprite", "ContainedSprite", "WearableSprite"
    };

    private static Dictionary<string, Type>? _cachedComponentTypes;
    private static int _cachedPluginCount = -1;

    /// <summary>
    /// Resolves an ItemComponent CLR Type by XML element / class name across both vanilla
    /// Barotrauma components and native plugins (such as BaroPLC's ProgrammableLogicComponent).
    /// </summary>
    public static Type? ResolveComponentType(string componentName)
    {
        if (string.IsNullOrWhiteSpace(componentName))
        {
            return null;
        }

        var map = GetComponentTypeMap();
        return map.TryGetValue(componentName.Trim(), out var type) ? type : null;
    }

    private static Dictionary<string, Type> GetComponentTypeMap()
    {
        var pluginCount = PluginData.LoadedPluginData.IsDefault ? 0 : PluginData.LoadedPluginData.Length;
        if (_cachedComponentTypes is not null && _cachedPluginCount == pluginCount)
        {
            return _cachedComponentTypes;
        }

        var map = new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (var type in ReflectionUtils.GetDerivedNonAbstract<ItemComponent>())
            {
                if (type is not null)
                {
                    map.TryAdd(type.Name, type);
                }
            }
        }
        catch
        {
            // Fall back to assembly scan below if ReflectionUtils fails
        }

        if (!PluginData.LoadedPluginData.IsDefault)
        {
            foreach (var pd in PluginData.LoadedPluginData)
            {
                if (pd?.ItemComponents is null) continue;
                foreach (var type in pd.ItemComponents)
                {
                    if (type is not null && !type.IsAbstract)
                    {
                        map[type.Name] = type;
                    }
                }
            }
        }

        map.TryAdd(nameof(ItemComponent), typeof(ItemComponent));

        _cachedComponentTypes = map;
        _cachedPluginCount = pluginCount;
        return map;
    }

    /// <summary>
    /// Extracts key editable and saveable-serializable properties for each component declared
    /// in an ItemPrefab's XML without instantiating a live Item.
    /// </summary>
    public static Dictionary<string, Dictionary<string, PrefabComponentPropertyDto>> ExtractPrefabComponentProperties(XElement? cfg)
    {
        var result = new Dictionary<string, Dictionary<string, PrefabComponentPropertyDto>>(StringComparer.Ordinal);
        if (cfg is null)
        {
            return result;
        }

        var seenCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var child in cfg.Elements())
        {
            var localName = child.Name.LocalName;
            if (NonComponentXmlElements.Contains(localName))
            {
                continue;
            }

            var compType = ResolveComponentType(localName);
            if (compType is null)
            {
                continue;
            }

            var canonicalName = compType.Name;
            seenCounts.TryGetValue(canonicalName, out var occurrence);
            seenCounts[canonicalName] = occurrence + 1;

            var key = occurrence == 0 ? canonicalName : $"{canonicalName}[{occurrence}]";
            var props = ExtractTypeConfigurableProperties(compType, child);
            if (props.Count > 0)
            {
                result[key] = props;
            }
        }

        return result;
    }

    private static Dictionary<string, PrefabComponentPropertyDto> ExtractTypeConfigurableProperties(
        Type compType,
        XElement? componentXml)
    {
        var cachedProps = ConfigurablePropsCache.GetOrAdd(compType, static t => BuildCachedConfigurableProps(t));
        var props = new Dictionary<string, PrefabComponentPropertyDto>(cachedProps.Length, StringComparer.Ordinal);
        if (cachedProps.Length == 0)
        {
            return props;
        }

        var xmlAttrs = BuildXmlAttrDict(componentXml);
        for (var i = 0; i < cachedProps.Length; i++)
        {
            var cp = cachedProps[i];
            var defaultValue = ResolvePropertyDefaultValue(compType, cp.Name, cp.PropertyType, cp.SerializeAttr, xmlAttrs);

            props[cp.Name] = new PrefabComponentPropertyDto(
                Type: cp.FormattedTypeName,
                DefaultValue: defaultValue,
                Editable: cp.IsEditable,
                Serializable: cp.SerializeAttr is not null,
                Min: cp.Min,
                Max: cp.Max,
                MaxLength: cp.MaxLength,
                EnumValues: cp.EnumValues,
                EnumValuesNote: cp.EnumValuesNote);
        }

        return props;
    }

    private static CachedConfigurableProp[] BuildCachedConfigurableProps(Type compType)
    {
        var isBaseItemComponent = compType == typeof(ItemComponent);
        var clrProps = compType.GetProperties(BindingFlags.Public | BindingFlags.Instance);
        Array.Sort(clrProps, static (a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));

        var list = new List<CachedConfigurableProp>(clrProps.Length);
        for (var i = 0; i < clrProps.Length; i++)
        {
            var prop = clrProps[i];
            if (!prop.CanRead || !prop.CanWrite || prop.GetIndexParameters().Length > 0)
            {
                continue;
            }

            if (!isBaseItemComponent && prop.DeclaringType == typeof(ItemComponent))
            {
                continue;
            }

            var editableAttr = prop.GetCustomAttribute<Editable>(inherit: true);
            var isEditable = editableAttr is not null && !editableAttr.ReadOnly;
            var serializeAttr = prop.GetCustomAttribute<Serialize>(inherit: true);
            var isSaveable = serializeAttr is not null && serializeAttr.IsSaveable == IsPropertySaveable.Yes;

            if (!isEditable && !isSaveable)
            {
                continue;
            }

            var (enumValues, enumValuesNote) = PropertyInspectionPolicy.FormatEnumMetadata(
                prop.PropertyType,
                includeEnumValues: true);

            object? minVal = null;
            object? maxVal = null;
            int? maxLen = null;
            if (editableAttr is not null)
            {
                var effType = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
                if (effType == typeof(float) || effType == typeof(double))
                {
                    if (editableAttr.MinValueFloat > float.MinValue * 0.5f) minVal = editableAttr.MinValueFloat;
                    if (editableAttr.MaxValueFloat < float.MaxValue * 0.5f) maxVal = editableAttr.MaxValueFloat;
                }
                else if (effType == typeof(int) || effType == typeof(short) || effType == typeof(ushort) || effType == typeof(byte))
                {
                    if (editableAttr.MinValueInt > int.MinValue) minVal = editableAttr.MinValueInt;
                    if (editableAttr.MaxValueInt < int.MaxValue) maxVal = editableAttr.MaxValueInt;
                }
                else if (effType == typeof(string) && editableAttr.MaxLength > 0)
                {
                    maxLen = editableAttr.MaxLength;
                }
            }

            list.Add(new CachedConfigurableProp(
                Name: prop.Name,
                PropertyType: prop.PropertyType,
                FormattedTypeName: PropertyValueFormatter.FormatTypeName(prop.PropertyType),
                IsEditable: isEditable,
                SerializeAttr: serializeAttr,
                Min: minVal,
                Max: maxVal,
                MaxLength: maxLen,
                EnumValues: enumValues,
                EnumValuesNote: enumValuesNote));
        }

        return list.ToArray();
    }

    private static Dictionary<string, CachedDryRunProp> GetDryRunPropsMap(Type targetType)
    {
        return DryRunPropsCache.GetOrAdd(targetType, static t =>
        {
            var props = t.GetProperties(BindingFlags.Public | BindingFlags.Instance);
            var map = new Dictionary<string, CachedDryRunProp>(props.Length, StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < props.Length; i++)
            {
                var p = props[i];
                if (map.ContainsKey(p.Name)) continue;
                var editableAttr = p.GetCustomAttribute<Editable>(inherit: true);
                var hasSerialize = p.GetCustomAttribute<Serialize>(inherit: true) is not null;
                map[p.Name] = new CachedDryRunProp(
                    PropInfo: p,
                    IsEditable: editableAttr is not null && !editableAttr.ReadOnly,
                    IsReadOnlyEditable: editableAttr is not null && editableAttr.ReadOnly,
                    HasSerialize: hasSerialize);
            }
            return map;
        });
    }

    /// <summary>
    /// Resolves the typed default value for a property on an Item or ItemComponent by checking
    /// prefab XML attributes first (including known component shorthands such as MotionSensor.range),
    /// then falling back to [Serialize].DefaultValue formatted with proper JSON types.
    /// </summary>
    public static object? ResolvePropertyDefaultValue(
        Type ownerType,
        string propertyName,
        Type? propertyType,
        Serialize? serializeAttr,
        IReadOnlyDictionary<string, string>? xmlAttrs)
    {
        if (xmlAttrs is not null && TryGetXmlAttributeOverride(ownerType, propertyName, xmlAttrs, out var xmlOverride))
        {
            return PropertyValueConverter.ParseXmlDefaultValue(xmlOverride, propertyType);
        }

        if (serializeAttr is null)
        {
            return null;
        }

        var rawDefault = serializeAttr.DefaultValue;
        if (rawDefault is string rawStr && propertyType is not null && propertyType != typeof(string))
        {
            return PropertyValueConverter.ParseXmlDefaultValue(rawStr, propertyType);
        }

        return SubEditorContext.FormatPropertyValue(rawDefault);
    }

    /// <summary>
    /// Extracts the XML attribute dictionary for a live Item or ItemComponent instance
    /// from its ItemPrefab.ConfigElement (used for accurate onlyNonDefault comparisons).
    /// </summary>
    public static Dictionary<string, string>? GetOwnerPrefabXmlAttributes(object owner)
    {
        if (owner is Item item)
        {
            return BuildXmlAttrDict(item.Prefab?.ConfigElement);
        }

        if (owner is ItemComponent comp && comp.Item?.Prefab?.ConfigElement is { } cfg)
        {
            var typeName = comp.GetType().Name;
            // Find the Nth matching XML element corresponding to this component instance's occurrence index
            var occurrenceIndex = 0;
            var comps = comp.Item.Components;
            if (comps is not null)
            {
                for (var i = 0; i < comps.Count; i++)
                {
                    if (ReferenceEquals(comps[i], comp))
                    {
                        break;
                    }
                    if (string.Equals(comps[i].GetType().Name, typeName, StringComparison.OrdinalIgnoreCase))
                    {
                        occurrenceIndex++;
                    }
                }
            }

            var matchIdx = 0;
            foreach (var child in cfg.Elements())
            {
                if (string.Equals(child.Name.LocalName, typeName, StringComparison.OrdinalIgnoreCase))
                {
                    if (matchIdx == occurrenceIndex)
                    {
                        return BuildXmlAttrDict(child);
                    }
                    matchIdx++;
                }
            }
        }

        return null;
    }

    private static Dictionary<string, string>? BuildXmlAttrDict(XElement? elem)
    {
        if (elem is null)
        {
            return null;
        }

        return XmlAttrDictCache.GetOrAdd(elem, static e =>
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var attr in e.Attributes())
            {
                dict[attr.Name.LocalName] = attr.Value;
            }
            return dict;
        });
    }

    private static bool TryGetXmlAttributeOverride(
        Type ownerType,
        string propertyName,
        IReadOnlyDictionary<string, string> xmlAttrs,
        out string value)
    {
        if (xmlAttrs.TryGetValue(propertyName, out value!))
        {
            return true;
        }

        // MotionSensor constructor initializes both RangeX and RangeY from XML shorthand attribute "range"
        if (typeof(MotionSensor).IsAssignableFrom(ownerType) &&
            (string.Equals(propertyName, nameof(MotionSensor.RangeX), StringComparison.OrdinalIgnoreCase) ||
             string.Equals(propertyName, nameof(MotionSensor.RangeY), StringComparison.OrdinalIgnoreCase)) &&
            xmlAttrs.TryGetValue("range", out value!))
        {
            return true;
        }

        value = string.Empty;
        return false;
    }

    /// <summary>
    /// Parses the optional "componentProperties" object on a spawn item spec:
    /// { "MotionSensor": { "Target": "Human", "IgnoreDead": true }, "LightComponent[1]": { "IsOn": false } }
    /// </summary>
    public static bool TryParseComponentProperties(
        JsonElement itemElem,
        out List<ComponentPropertySpec>? parsed,
        out string? error)
    {
        parsed = null;
        error = null;

        if (!itemElem.TryGetProperty("componentProperties", out var cpProp) || cpProp.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (cpProp.ValueKind != JsonValueKind.Object)
        {
            error = "'componentProperties' must be a JSON object mapping component class names (e.g. 'MotionSensor') to property maps.";
            return false;
        }

        var list = new List<ComponentPropertySpec>();
        foreach (var compEntry in cpProp.EnumerateObject())
        {
            if (string.IsNullOrWhiteSpace(compEntry.Name))
            {
                error = "'componentProperties' contains an empty component name.";
                return false;
            }

            if (compEntry.Value.ValueKind != JsonValueKind.Object)
            {
                error = $"'componentProperties.{compEntry.Name}' must be a JSON object of property -> value pairs.";
                return false;
            }

            if (!TryParseComponentSelector(compEntry.Name.Trim(), out var compName, out var compIndex, out error))
            {
                return false;
            }

            var props = new List<(string Name, JsonElement Value)>();
            foreach (var p in compEntry.Value.EnumerateObject())
            {
                if (string.IsNullOrWhiteSpace(p.Name))
                {
                    error = $"'componentProperties.{compEntry.Name}' contains an empty property name.";
                    return false;
                }
                props.Add((p.Name, p.Value.Clone()));
            }

            if (props.Count == 0)
            {
                error = $"'componentProperties.{compEntry.Name}' must contain at least one property.";
                return false;
            }

            list.Add(new ComponentPropertySpec(compEntry.Name.Trim(), compName, compIndex, props));
        }

        parsed = list.Count > 0 ? list : null;
        return true;
    }

    private static bool TryParseComponentSelector(
        string raw,
        out string name,
        out int index,
        out string? error)
    {
        name = raw;
        index = 0;
        error = null;

        var openBracket = raw.IndexOf('[');
        if (openBracket < 0)
        {
            return true;
        }

        if (!raw.EndsWith(']') || openBracket == 0)
        {
            error = $"Invalid component selector '{raw}'. Expected 'ComponentName' or 'ComponentName[index]'.";
            return false;
        }

        name = raw.Substring(0, openBracket).Trim();
        var idxText = raw.Substring(openBracket + 1, raw.Length - openBracket - 2).Trim();
        if (!int.TryParse(idxText, out index) || index < 0 || index > 100)
        {
            error = $"Invalid component index in '{raw}' (expected integer 0..100).";
            return false;
        }

        return true;
    }

    /// <summary>
    /// Validates componentProperties during dryRun using the ItemPrefab XML and CLR reflection
    /// without instantiating an Item.
    /// </summary>
    public static List<SpawnPropertyResultDto> ValidateForDryRun(
        ItemPrefab prefab,
        IReadOnlyList<ComponentPropertySpec> specs)
    {
        var results = new List<SpawnPropertyResultDto>();
        var prefabCompCounts = CountPrefabComponents(prefab.ConfigElement);

        foreach (var group in specs)
        {
            var isItemTarget = string.Equals(group.ComponentName, "Item", StringComparison.OrdinalIgnoreCase);
            Type? targetType;

            if (isItemTarget)
            {
                targetType = typeof(Item);
            }
            else
            {
                if (!prefabCompCounts.TryGetValue(group.ComponentName, out var count) || count == 0)
                {
                    var available = prefabCompCounts.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase);
                    foreach (var (propName, _) in group.Properties)
                    {
                        results.Add(new SpawnPropertyResultDto(
                            Component: group.DisplayTarget,
                            Property: propName,
                            Ok: false,
                            Error: $"Prefab '{prefab.Identifier.Value}' does not declare component '{group.ComponentName}'. Declared components: {string.Join(", ", available)}."));
                    }
                    continue;
                }

                if (group.ComponentIndex >= count)
                {
                    foreach (var (propName, _) in group.Properties)
                    {
                        results.Add(new SpawnPropertyResultDto(
                            Component: group.DisplayTarget,
                            Property: propName,
                            Ok: false,
                            Error: $"Component index {group.ComponentIndex} out of range for '{group.ComponentName}' on prefab '{prefab.Identifier.Value}' (declared {count})."));
                    }
                    continue;
                }

                targetType = ResolveComponentType(group.ComponentName);
                if (targetType is null)
                {
                    foreach (var (propName, _) in group.Properties)
                    {
                        results.Add(new SpawnPropertyResultDto(
                            Component: group.DisplayTarget,
                            Property: propName,
                            Ok: false,
                            Error: $"Could not resolve CLR type for component '{group.ComponentName}'."));
                    }
                    continue;
                }
            }

            var propMap = GetDryRunPropsMap(targetType);
            foreach (var (propName, rawJson) in group.Properties)
            {
                if (!propMap.TryGetValue(propName, out var cached))
                {
                    results.Add(new SpawnPropertyResultDto(
                        Component: group.DisplayTarget,
                        Property: propName,
                        Ok: false,
                        Error: $"Property '{propName}' not found on {group.DisplayTarget}."));
                    continue;
                }

                var propInfo = cached.PropInfo;
                if (!PropertyInspectionPolicy.CanWriteProperty(
                        cached.IsEditable,
                        cached.IsReadOnlyEditable,
                        cached.HasSerialize,
                        allowSerializable: true,
                        allowNonEditable: false,
                        out var denialReason))
                {
                    results.Add(new SpawnPropertyResultDto(
                        Component: group.DisplayTarget,
                        Property: propInfo.Name,
                        Ok: false,
                        Error: $"Property '{propInfo.Name}' on {group.DisplayTarget} is {denialReason}"));
                    continue;
                }

                if (!propInfo.CanWrite)
                {
                    results.Add(new SpawnPropertyResultDto(
                        Component: group.DisplayTarget,
                        Property: propInfo.Name,
                        Ok: false,
                        Error: $"Property '{propInfo.Name}' on {group.DisplayTarget} is read-only."));
                    continue;
                }

                if (!BaroPropertyConverter.TryConvert(rawJson, propInfo.PropertyType, out var converted, out var convErr))
                {
                    results.Add(new SpawnPropertyResultDto(
                        Component: group.DisplayTarget,
                        Property: propInfo.Name,
                        Ok: false,
                        Error: $"Invalid value for '{propInfo.Name}' ({PropertyValueFormatter.FormatTypeName(propInfo.PropertyType)}): {convErr}"));
                    continue;
                }

                results.Add(new SpawnPropertyResultDto(
                    Component: group.DisplayTarget,
                    Property: propInfo.Name,
                    Ok: true,
                    NewValue: SubEditorContext.FormatPropertyValue(converted)));
            }
        }

        return results;
    }

    /// <summary>
    /// Applies inline componentProperties to a newly spawned Item, enforcing [Editable]/[Serialize]
    /// write policy and reporting any engine clamping.
    /// </summary>
    public static List<SpawnPropertyResultDto> ApplyToSpawnedItem(
        Item item,
        IReadOnlyList<ComponentPropertySpec> specs,
        CoordinateMapper mapper)
    {
        var results = new List<SpawnPropertyResultDto>();

        foreach (var group in specs)
        {
            object targetObj;
            Dictionary<Identifier, SerializableProperty>? propMap;

            if (string.Equals(group.ComponentName, "Item", StringComparison.OrdinalIgnoreCase))
            {
                targetObj = item;
                propMap = item.SerializableProperties ?? SerializableProperty.GetProperties(item);
            }
            else
            {
                if (!TryResolveComponentInstance(item, group.ComponentName, group.ComponentIndex, out var comp, out var compErr) || comp is null)
                {
                    foreach (var (propName, _) in group.Properties)
                    {
                        results.Add(new SpawnPropertyResultDto(
                            Component: group.DisplayTarget,
                            Property: propName,
                            Ok: false,
                            Error: compErr));
                    }
                    continue;
                }

                targetObj = comp;
                propMap = comp.SerializableProperties ?? SerializableProperty.GetProperties(comp);
            }

            foreach (var (propName, rawJson) in group.Properties)
            {
                if (!TryFindSerializableProperty(propMap, propName, out var sp) || sp is null)
                {
                    results.Add(new SpawnPropertyResultDto(
                        Component: group.DisplayTarget,
                        Property: propName,
                        Ok: false,
                        Error: $"Property '{propName}' not found on {group.DisplayTarget} (item {item.ID})."));
                    continue;
                }

                var flags = GetPropertyFlags(sp);

                if (!PropertyInspectionPolicy.CanWriteProperty(
                        flags.IsEditable,
                        flags.IsReadOnlyEditable,
                        flags.HasSerialize,
                        allowSerializable: true,
                        allowNonEditable: false,
                        out var denialReason))
                {
                    results.Add(new SpawnPropertyResultDto(
                        Component: group.DisplayTarget,
                        Property: sp.Name,
                        Ok: false,
                        Error: $"Property '{sp.Name}' on {group.DisplayTarget} is {denialReason}"));
                    continue;
                }

                if (sp.PropertyInfo is null || !sp.PropertyInfo.CanWrite)
                {
                    results.Add(new SpawnPropertyResultDto(
                        Component: group.DisplayTarget,
                        Property: sp.Name,
                        Ok: false,
                        Error: $"Property '{sp.Name}' on {group.DisplayTarget} is read-only."));
                    continue;
                }

                if (!BaroPropertyConverter.TryConvert(rawJson, sp.PropertyType, out var converted, out var convErr))
                {
                    results.Add(new SpawnPropertyResultDto(
                        Component: group.DisplayTarget,
                        Property: sp.Name,
                        Ok: false,
                        Error: $"Invalid value for '{sp.Name}' ({PropertyValueFormatter.FormatTypeName(sp.PropertyType)}): {convErr}"));
                    continue;
                }

                var isItemRect = ReferenceEquals(targetObj, item) &&
                                 string.Equals(sp.Name, "Rect", StringComparison.OrdinalIgnoreCase) &&
                                 converted is Rectangle;
                var valueToApply = isItemRect
                    ? (object)mapper.ToNativeXnaRect((Rectangle)converted!)
                    : converted;

                var plannedFormatted = mapper.FormatItemPropertyValue(targetObj, sp.Name, valueToApply);
                if (!BaroPropertyConverter.TryApply(targetObj, sp, valueToApply, out var applyErr))
                {
                    results.Add(new SpawnPropertyResultDto(
                        Component: group.DisplayTarget,
                        Property: sp.Name,
                        Ok: false,
                        Error: applyErr));
                    continue;
                }

                var actualRaw = SubEditorContext.TryGetSerializablePropertyValue(sp, targetObj, out var readBack)
                    ? readBack
                    : valueToApply;
                var actualFormatted = mapper.FormatItemPropertyValue(targetObj, sp.Name, actualRaw);

                var effType = sp.PropertyType is not null
                    ? (Nullable.GetUnderlyingType(sp.PropertyType) ?? sp.PropertyType)
                    : null;
                var isTagsProp = ReferenceEquals(targetObj, item) &&
                                 string.Equals(sp.Name, "Tags", StringComparison.OrdinalIgnoreCase);
                var ignoreCase = isTagsProp ||
                                 effType == typeof(Identifier) ||
                                 effType == typeof(LanguageIdentifier) ||
                                 effType == typeof(Identifier[]);
                var clampCheck = PropertyClampDetector.Check(plannedFormatted, actualFormatted, ignoreCase, unorderedCommaSet: isTagsProp);

                results.Add(new SpawnPropertyResultDto(
                    Component: group.DisplayTarget,
                    Property: sp.Name,
                    Ok: true,
                    NewValue: actualFormatted,
                    Clamped: clampCheck.IsClamped ? true : null,
                    Warning: clampCheck.Warning));
            }
        }

        return results;
    }

    private static Dictionary<string, int> CountPrefabComponents(XElement? cfg)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (cfg is null)
        {
            return counts;
        }

        foreach (var child in cfg.Elements())
        {
            var localName = child.Name.LocalName;
            if (NonComponentXmlElements.Contains(localName))
            {
                continue;
            }

            counts.TryGetValue(localName, out var c);
            counts[localName] = c + 1;
        }

        return counts;
    }

    private static bool TryResolveComponentInstance(
        Item item,
        string componentName,
        int componentIndex,
        out ItemComponent? component,
        out string? error)
    {
        component = null;
        error = null;

        var comps = item.Components;
        if (comps is null || comps.Count == 0)
        {
            error = $"Item {item.ID} ({item.Name}) has no ItemComponents.";
            return false;
        }

        var matchCount = 0;
        for (var i = 0; i < comps.Count; i++)
        {
            if (string.Equals(comps[i].GetType().Name, componentName, StringComparison.OrdinalIgnoreCase))
            {
                if (matchCount == componentIndex)
                {
                    component = comps[i];
                    return true;
                }
                matchCount++;
            }
        }

        if (matchCount == 0)
        {
            var available = comps.Select(c => c.GetType().Name).Distinct(StringComparer.Ordinal).OrderBy(n => n).Take(20);
            error = $"Component '{componentName}' not found on item {item.ID} ({item.Name}). Available: {string.Join(", ", available)}.";
            return false;
        }

        error = $"Component index {componentIndex} out of range for '{componentName}' on item {item.ID} (found {matchCount}).";
        return false;
    }

    private static bool TryFindSerializableProperty(
        Dictionary<Identifier, SerializableProperty>? propMap,
        string propName,
        out SerializableProperty? property)
    {
        property = null;
        if (propMap is null || propMap.Count == 0)
        {
            return false;
        }

        if (propMap.TryGetValue(new Identifier(propName), out var direct) && direct is not null)
        {
            property = direct;
            return true;
        }

        foreach (var sp in propMap.Values)
        {
            if (sp is not null && string.Equals(sp.Name, propName, StringComparison.OrdinalIgnoreCase))
            {
                property = sp;
                return true;
            }
        }

        return false;
    }

    public sealed record ComponentPropertySpec(
        string DisplayTarget,
        string ComponentName,
        int ComponentIndex,
        List<(string Name, JsonElement Value)> Properties);

    public sealed record PrefabComponentPropertyDto(
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("defaultValue")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        object? DefaultValue,
        [property: JsonPropertyName("editable")] bool Editable,
        [property: JsonPropertyName("serializable")] bool Serializable,
        [property: JsonPropertyName("min")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        object? Min = null,
        [property: JsonPropertyName("max")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        object? Max = null,
        [property: JsonPropertyName("maxLength")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        int? MaxLength = null,
        [property: JsonPropertyName("enumValues")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<string>? EnumValues = null,
        [property: JsonPropertyName("enumValuesNote")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? EnumValuesNote = null);

    public sealed record SpawnPropertyResultDto(
        [property: JsonPropertyName("component")] string Component,
        [property: JsonPropertyName("property")] string Property,
        [property: JsonPropertyName("ok")] bool Ok,
        [property: JsonPropertyName("newValue")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        object? NewValue = null,
        [property: JsonPropertyName("clamped")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        bool? Clamped = null,
        [property: JsonPropertyName("warning")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? Warning = null,
        [property: JsonPropertyName("error")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? Error = null);
}
