using System.Collections.Concurrent;
using System.Text.Json;
using Barotrauma;
using BarotraumaMcp.Core.Submarine;
using Microsoft.Xna.Framework;

namespace BarotraumaMcp.Mod.Editor;

/// <summary>
/// Converts JSON property inputs into exact Barotrauma / XNA / CLR types for SerializableProperty writes.
/// </summary>
public static class BaroPropertyConverter
{
    private static readonly ConcurrentDictionary<Type, bool> NativeSupportedTypeCache = new();

    public static void ClearCaches() => NativeSupportedTypeCache.Clear();

    public static bool TryConvert(
        JsonElement input,
        Type targetType,
        out object? converted,
        out string? error)
    {
        converted = null;
        error = null;

        var underlying = Nullable.GetUnderlyingType(targetType);
        var isNullable = underlying is not null || !targetType.IsValueType;
        var effectiveType = underlying ?? targetType;

        if (input.ValueKind == JsonValueKind.Null)
        {
            if (isNullable)
            {
                converted = null;
                return true;
            }

            error = $"Null is not valid for non-nullable property type '{effectiveType.Name}'.";
            return false;
        }

        // Hot path: common primitives, strings, and enums first to avoid 10 XNA/Baro type comparisons
        if (effectiveType == typeof(string) ||
            effectiveType == typeof(bool) ||
            effectiveType == typeof(float) ||
            effectiveType == typeof(int) ||
            effectiveType.IsEnum ||
            effectiveType.IsPrimitive ||
            effectiveType == typeof(decimal) ||
            effectiveType == typeof(string[]))
        {
            return PropertyValueConverter.TryConvertScalarOrEnum(input, targetType, out converted, out error);
        }

        if (effectiveType == typeof(Color))
        {
            if (!PropertyValueConverter.TryParseColor(input, out var rgba, out error))
            {
                return false;
            }
            converted = new Color(rgba.R, rgba.G, rgba.B, rgba.A);
            return true;
        }

        if (effectiveType == typeof(Vector2))
        {
            if (!PropertyValueConverter.TryParseVector2(input, out var v2, out error))
            {
                return false;
            }
            converted = new Vector2(v2.X, v2.Y);
            return true;
        }

        if (effectiveType == typeof(Vector3))
        {
            if (!PropertyValueConverter.TryParseVector3(input, out var v3, out error))
            {
                return false;
            }
            converted = new Vector3(v3.X, v3.Y, v3.Z);
            return true;
        }

        if (effectiveType == typeof(Vector4))
        {
            if (!PropertyValueConverter.TryParseVector4(input, out var v4, out error))
            {
                return false;
            }
            converted = new Vector4(v4.X, v4.Y, v4.Z, v4.W);
            return true;
        }

        if (effectiveType == typeof(Point))
        {
            if (!PropertyValueConverter.TryParsePoint(input, out var pt, out error))
            {
                return false;
            }
            converted = new Point(pt.X, pt.Y);
            return true;
        }

        if (effectiveType == typeof(Rectangle))
        {
            if (!PropertyValueConverter.TryParseRect(input, out var rect, out error))
            {
                return false;
            }
            converted = new Rectangle(rect.X, rect.Y, rect.Width, rect.Height);
            return true;
        }

        if (effectiveType == typeof(Identifier))
        {
            if (input.ValueKind != JsonValueKind.String)
            {
                error = $"Expected a string for Identifier property (got {input.ValueKind}).";
                return false;
            }
            var str = input.GetString() ?? string.Empty;
            converted = string.IsNullOrEmpty(str) ? Identifier.Empty : new Identifier(str);
            return true;
        }

        if (effectiveType == typeof(LanguageIdentifier))
        {
            if (input.ValueKind != JsonValueKind.String)
            {
                error = $"Expected a string for LanguageIdentifier property (got {input.ValueKind}).";
                return false;
            }
            var str = input.GetString() ?? string.Empty;
            converted = str.ToLanguageIdentifier();
            return true;
        }

        if (effectiveType == typeof(LocalizedString))
        {
            if (input.ValueKind != JsonValueKind.String)
            {
                error = $"Expected a string for LocalizedString property (got {input.ValueKind}).";
                return false;
            }
            converted = new RawLString(input.GetString() ?? string.Empty);
            return true;
        }

        if (effectiveType == typeof(Identifier[]))
        {
            if (!PropertyValueConverter.TryParseStringArray(input, out var arr, out error))
            {
                return false;
            }
            var ids = new Identifier[arr.Length];
            for (var i = 0; i < arr.Length; i++)
            {
                ids[i] = new Identifier(arr[i]);
            }
            converted = ids;
            return true;
        }

        return PropertyValueConverter.TryConvertScalarOrEnum(input, targetType, out converted, out error);
    }

    public static bool TryApply(
        object target,
        SerializableProperty property,
        object? typedValue,
        out string? error)
    {
        error = null;

        try
        {
            if (typedValue is null)
            {
                property.SetValue(target, null);
                return true;
            }

            var propType = property.PropertyType;
            if (propType == typeof(float) && typedValue is float f)
            {
                if (!property.TrySetValue(target, f))
                {
                    error = $"SerializableProperty.TrySetValue rejected float value {f} for '{property.Name}'.";
                    return false;
                }
                return true;
            }

            if (propType == typeof(bool) && typedValue is bool b)
            {
                if (!property.TrySetValue(target, b))
                {
                    error = $"SerializableProperty.TrySetValue rejected boolean value {b} for '{property.Name}'.";
                    return false;
                }
                return true;
            }

            if (propType == typeof(int) && typedValue is int i)
            {
                if (!property.TrySetValue(target, i))
                {
                    error = $"SerializableProperty.TrySetValue rejected int value {i} for '{property.Name}'.";
                    return false;
                }
                return true;
            }

            if (propType is not null &&
                propType == typedValue.GetType() &&
                NativeSupportedTypeCache.GetOrAdd(propType, static t =>
                    t.IsEnum || SerializableProperty.GetSupportedTypeName(t) is not null))
            {
                if (!property.TrySetValue(target, typedValue))
                {
                    error = $"SerializableProperty.TrySetValue rejected value '{typedValue}' for '{property.Name}'.";
                    return false;
                }
                return true;
            }

            property.SetValue(target, typedValue);
            return true;
        }
        catch (Exception ex)
        {
            var inner = ex.InnerException ?? ex;
            error = $"Failed to set '{property.Name}': {inner.Message}";
            return false;
        }
    }
}
