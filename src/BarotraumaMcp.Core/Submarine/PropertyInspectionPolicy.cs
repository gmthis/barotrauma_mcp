using System.Collections;
using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;

namespace BarotraumaMcp.Core.Submarine;

/// <summary>
/// Pure, engine-independent rules for property inspection scopes, enum truncation,
/// runtime-noise filtering, and write authorization across MCP item tools.
/// </summary>
public static class PropertyInspectionPolicy
{
    public const string ScopeEditable = "editable";
    public const string ScopeSerializable = "serializable";
    public const string ScopeAll = "all";

    public const int MaxInlineEnumValues = 15;

    public static readonly string[] AllowedScopes =
    [
        ScopeEditable,
        ScopeSerializable,
        ScopeAll
    ];

    private static readonly HashSet<string> NoisyPropertyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "SerializableProperties",
        "AllPropertyObjects",
        "ActiveHUDs",
        "ContainedItems",
        "ContainedItemsRecursive",
        "GuiFrame",
        "GUIFrame",
        "HUDOverlay",
        "Item",
        "Parent",
        "Submarine",
        "CurrentHull",
        "Container",
        "RootContainer",
        "ParentInventory",
        "OwnInventory",
        "Prefab",
        "Sprite",
        "BrokenSprite",
        "OriginalElement",
        "Body",
        "AiTarget",
        "Components",
        "Connections",
        "LinkedTo",
        "DefaultLayout",
        "AlternativeLayout",
        "DrawInLightMap",
        "StatusEffects",
        "RequiredItems",
        "DisabledRequiredItems",
        "RequiredSkills",
        "ActiveRoutes"
    };

    private static readonly HashSet<string> KnownInspectableStructOrValueTypeNames = new(StringComparer.Ordinal)
    {
        "Vector2",
        "Vector3",
        "Vector4",
        "Point",
        "Rectangle",
        "Color",
        "Identifier",
        "LanguageIdentifier",
        "LocalizedString"
    };

    /// <summary>
    /// Resolves effective propertyScope while staying backward-compatible with legacy onlyInGameEditable.
    /// Precedence: explicit propertyScope > explicit onlyInGameEditable > default "editable".
    /// </summary>
    public static string ResolvePropertyScope(string? explicitScope, bool? explicitOnlyInGameEditable)
    {
        if (!string.IsNullOrWhiteSpace(explicitScope))
        {
            var normalized = explicitScope.Trim().ToLowerInvariant();
            if (normalized is ScopeEditable or ScopeSerializable or ScopeAll)
            {
                return normalized;
            }
        }

        if (explicitOnlyInGameEditable.HasValue)
        {
            return explicitOnlyInGameEditable.Value ? ScopeEditable : ScopeAll;
        }

        return ScopeEditable;
    }

    /// <summary>
    /// Determines whether a property should be included under the requested scope.
    /// </summary>
    public static bool ShouldIncludeProperty(
        string scope,
        string propertyName,
        Type? propertyType,
        bool isEditable,
        bool isSaveableSerializable,
        bool hasAnySerializeAttribute)
    {
        if (string.IsNullOrEmpty(propertyName))
        {
            return false;
        }

        return scope switch
        {
            ScopeEditable => isEditable,
            ScopeSerializable => isEditable || isSaveableSerializable,
            ScopeAll => !IsNoisyRuntimeProperty(propertyName, propertyType, isEditable || hasAnySerializeAttribute),
            _ => isEditable
        };
    }

    /// <summary>
    /// Filters out C# runtime handles, GUI objects, entity graphs, and arbitrary collections
    /// when inspecting properties in "all" scope, while keeping scalar/vector/enum/string
    /// diagnostic properties and any explicitly [Editable] or [Serialize] properties.
    /// </summary>
    public static bool IsNoisyRuntimeProperty(
        string propertyName,
        Type? propertyType,
        bool hasExplicitAttribute)
    {
        if (NoisyPropertyNames.Contains(propertyName))
        {
            return true;
        }

        if (propertyType is null)
        {
            return !hasExplicitAttribute;
        }

        if (propertyType.IsByRef || propertyType.IsByRefLike || propertyType.IsPointer || propertyType.ContainsGenericParameters)
        {
            return true;
        }

        if (hasExplicitAttribute)
        {
            return false;
        }

        return !IsInspectableValueType(propertyType);
    }

    /// <summary>
    /// Returns true if a CLR type represents a clean JSON-serializable scalar, enum,
    /// Barotrauma/XNA value struct, or string/Identifier array.
    /// </summary>
    public static bool IsInspectableValueType(Type? type)
    {
        if (type is null)
        {
            return false;
        }

        var effective = Nullable.GetUnderlyingType(type) ?? type;

        if (effective.IsPrimitive ||
            effective.IsEnum ||
            effective == typeof(string) ||
            effective == typeof(decimal))
        {
            return true;
        }

        if (effective == typeof(string[]))
        {
            return true;
        }

        if (effective.IsArray)
        {
            var elem = effective.GetElementType();
            return elem is not null && KnownInspectableStructOrValueTypeNames.Contains(elem.Name);
        }

        if (KnownInspectableStructOrValueTypeNames.Contains(effective.Name))
        {
            return true;
        }

        // Explicitly reject delegates, collections, GUI/entity handles, and other reference objects
        if (typeof(Delegate).IsAssignableFrom(effective) ||
            typeof(IEnumerable).IsAssignableFrom(effective))
        {
            return false;
        }

        return false;
    }

    /// <summary>
    /// Formats enum options for metadata, suppressing inline lists when includeEnumValues is false
    /// or when the enum has more than <see cref="MaxInlineEnumValues"/> entries (e.g. InputType).
    /// </summary>
    public static (string[]? Values, string? Note) FormatEnumMetadata(
        Type? propertyType,
        bool includeEnumValues,
        int maxInlineValues = MaxInlineEnumValues)
    {
        if (propertyType is null)
        {
            return (null, null);
        }

        var enumType = Nullable.GetUnderlyingType(propertyType) ?? propertyType;
        if (!enumType.IsEnum)
        {
            return (null, null);
        }

        if (!includeEnumValues)
        {
            return (null, null);
        }

        var names = Enum.GetNames(enumType);
        if (names.Length <= maxInlineValues)
        {
            return (names, null);
        }

        return (null, $"Omitted {names.Length} values for {enumType.Name} (exceeds inline limit of {maxInlineValues}).");
    }

    /// <summary>
    /// Determines whether writing a property is authorized under allowSerializable / allowNonEditable rules.
    /// Properties explicitly marked [Editable(ReadOnly = true)] still require allowNonEditable=true.
    /// </summary>
    public static bool CanWriteProperty(
        bool isEditable,
        bool isExplicitlyReadOnlyEditable,
        bool hasSerializeAttribute,
        bool allowSerializable,
        bool allowNonEditable,
        out string? denialReason)
    {
        if (allowNonEditable)
        {
            denialReason = null;
            return true;
        }

        if (isExplicitlyReadOnlyEditable)
        {
            denialReason = "marked [Editable(ReadOnly = true)]. Pass allowNonEditable=true if you intend to override it.";
            return false;
        }

        if (isEditable)
        {
            denialReason = null;
            return true;
        }

        if (hasSerializeAttribute && allowSerializable)
        {
            denialReason = null;
            return true;
        }

        if (hasSerializeAttribute)
        {
            denialReason = "marked [Serialize] (not [Editable]), and allowSerializable=false was specified. Pass allowSerializable=true (default) or allowNonEditable=true.";
            return false;
        }

        denialReason = "not marked [Editable] or [Serialize] (runtime/internal property). Pass allowNonEditable=true if you intend to modify internal properties.";
        return false;
    }

    /// <summary>
    /// Builds a compact reflection-based logicHint for BaroPLC's ProgrammableLogicComponent
    /// without requiring any compile-time dependency on BaroPLC.
    /// </summary>
    private static readonly ConcurrentDictionary<Type, PlcReflectionProps> PlcPropsCache = new();

    private sealed record PlcReflectionProps(
        PropertyInfo? IsCompiledOk,
        PropertyInfo? LastCompileErrorText,
        PropertyInfo? CompileSummary,
        PropertyInfo? AlwaysTick,
        PropertyInfo? ScriptSource,
        PropertyInfo? InstructionCount,
        PropertyInfo? InputPinCount,
        PropertyInfo? OutputPinCount);

    private static PlcReflectionProps GetPlcProps(Type type) =>
        PlcPropsCache.GetOrAdd(type, static t => new PlcReflectionProps(
            GetReadableProp(t, "IsCompiledOk"),
            GetReadableProp(t, "LastCompileErrorText"),
            GetReadableProp(t, "CompileSummary"),
            GetReadableProp(t, "AlwaysTick"),
            GetReadableProp(t, "ScriptSource"),
            GetReadableProp(t, "InstructionCount"),
            GetReadableProp(t, "InputPinCount"),
            GetReadableProp(t, "OutputPinCount")));

    private static PropertyInfo? GetReadableProp(Type type, string name)
    {
        var prop = type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
        return prop is { CanRead: true } && prop.GetIndexParameters().Length == 0 ? prop : null;
    }

    public static string? TryBuildPlcLogicHint(object? component)
    {
        if (component is null)
        {
            return null;
        }

        var type = component.GetType();
        if (!string.Equals(type.Name, "ProgrammableLogicComponent", StringComparison.Ordinal))
        {
            return null;
        }

        var props = GetPlcProps(type);
        var isCompiledOk = TryReadCachedProperty<bool>(props.IsCompiledOk, component, out var okVal) ? okVal : (bool?)null;
        TryReadCachedProperty<string>(props.LastCompileErrorText, component, out var errText);
        var hasAlwaysTick = TryReadCachedProperty<bool>(props.AlwaysTick, component, out var alwaysTick);
        TryReadCachedProperty<string>(props.ScriptSource, component, out var scriptSource);
        var hasInstCount = TryReadCachedProperty<int>(props.InstructionCount, component, out var instCount);
        var hasInPins = TryReadCachedProperty<int>(props.InputPinCount, component, out var inPins);
        var hasOutPins = TryReadCachedProperty<int>(props.OutputPinCount, component, out var outPins);

        var lineCount = CountLines(scriptSource);

        if (isCompiledOk == false || !string.IsNullOrWhiteSpace(errText))
        {
            var compactErr = CompactSingleLine(errText ?? "compile error", 120);
            return string.Format(
                CultureInfo.InvariantCulture,
                "plc: compiled=error (\"{0}\"), lines={1}",
                compactErr,
                lineCount);
        }

        if (lineCount == 0)
        {
            if (hasInPins && hasOutPins)
            {
                return string.Format(
                    CultureInfo.InvariantCulture,
                    "plc: empty, pins={0}in/{1}out",
                    inPins,
                    outPins);
            }
            return "plc: empty";
        }

        var parts = new List<string>(4)
        {
            "compiled=ok"
        };
        if (hasAlwaysTick)
        {
            parts.Add(alwaysTick ? "alwaysTick=true" : "alwaysTick=false");
        }
        parts.Add($"lines={lineCount.ToString(CultureInfo.InvariantCulture)}");
        if (hasInstCount && instCount > 0)
        {
            parts.Add($"inst={instCount.ToString(CultureInfo.InvariantCulture)}");
        }

        return "plc: " + string.Join(", ", parts);
    }

    public sealed record PlcDiagnosticSummary(
        bool? IsCompiledOk,
        string? CompileSummary,
        string? LastCompileErrorText,
        string LogicHint);

    /// <summary>
    /// Extracts structured compile diagnostics from BaroPLC's ProgrammableLogicComponent via reflection,
    /// returning null for non-PLC components.
    /// </summary>
    public static PlcDiagnosticSummary? TryBuildPlcDiagnostic(object? component)
    {
        var hint = TryBuildPlcLogicHint(component);
        if (hint is null || component is null)
        {
            return null;
        }

        var type = component.GetType();
        var props = GetPlcProps(type);
        var isCompiledOk = TryReadCachedProperty<bool>(props.IsCompiledOk, component, out var okVal) ? okVal : (bool?)null;
        TryReadCachedProperty<string>(props.CompileSummary, component, out var summary);
        TryReadCachedProperty<string>(props.LastCompileErrorText, component, out var errText);

        return new PlcDiagnosticSummary(
            IsCompiledOk: isCompiledOk,
            CompileSummary: string.IsNullOrWhiteSpace(summary) ? null : summary,
            LastCompileErrorText: string.IsNullOrWhiteSpace(errText) ? null : errText,
            LogicHint: hint);
    }

    private static bool TryReadCachedProperty<T>(PropertyInfo? prop, object instance, out T? value)
    {
        value = default;
        if (prop is null)
        {
            return false;
        }

        try
        {
            var raw = prop.GetValue(instance, null);
            if (raw is T typed)
            {
                value = typed;
                return true;
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    private static int CountLines(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\r", "\n", StringComparison.Ordinal);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return 0;
        }

        var count = 1;
        for (var i = 0; i < normalized.Length; i++)
        {
            if (normalized[i] == '\n')
            {
                count++;
            }
        }
        return count;
    }

    private static string CompactSingleLine(string text, int maxLength)
    {
        var single = text
            .Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Trim();
        if (single.Length <= maxLength)
        {
            return single;
        }
        return single.Substring(0, Math.Max(0, maxLength - 3)) + "...";
    }
}
