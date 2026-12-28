using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;

namespace BarotraumaMcp.Core.Submarine;

public readonly record struct RgbaColor(byte R, byte G, byte B, byte A);
public readonly record struct IntPoint2(int X, int Y);
public readonly record struct FloatVector3(float X, float Y, float Z);
public readonly record struct FloatVector4(float X, float Y, float Z, float W);

/// <summary>
/// Game-independent JSON-to-value conversion helpers for Barotrauma SerializableProperty editing.
/// Supports scalars, enums (with valid candidate hints), colors (RGBA/HEX/object),
/// Vector2/3/4, Point, Rectangle, and string arrays.
/// </summary>
public static class PropertyValueConverter
{
    private static readonly ConcurrentDictionary<Type, EnumTypeMetadata> EnumMetadataCache = new();

    private sealed record EnumTypeMetadata(bool IsFlags, string ValidHint);

    private static EnumTypeMetadata GetEnumMetadata(Type enumType) =>
        EnumMetadataCache.GetOrAdd(enumType, static t =>
        {
            var isFlags = t.IsDefined(typeof(FlagsAttribute), inherit: false);
            var names = Enum.GetNames(t);
            const int maxHint = PropertyInspectionPolicy.MaxInlineEnumValues;
            var hint = names.Length <= maxHint
                ? string.Join(", ", names)
                : $"{string.Join(", ", names.AsSpan(0, maxHint).ToArray())} ... (+{names.Length - maxHint} more)";
            return new EnumTypeMetadata(isFlags, hint);
        });
    public static bool TryConvertScalarOrEnum(
        JsonElement input,
        Type targetType,
        out object? result,
        out string? error)
    {
        result = null;
        error = null;

        var underlying = Nullable.GetUnderlyingType(targetType);
        var isNullable = underlying is not null || !targetType.IsValueType;
        var effectiveType = underlying ?? targetType;

        if (input.ValueKind == JsonValueKind.Null)
        {
            if (isNullable)
            {
                result = null;
                return true;
            }

            error = $"Null is not valid for non-nullable type '{effectiveType.Name}'.";
            return false;
        }

        if (effectiveType == typeof(string))
        {
            result = input.ValueKind == JsonValueKind.String
                ? input.GetString()
                : input.GetRawText();
            return true;
        }

        if (effectiveType == typeof(bool))
        {
            if (TryParseBool(input, out var b))
            {
                result = b;
                return true;
            }
            error = $"Cannot convert '{input}' to Boolean (expected true/false).";
            return false;
        }

        if (effectiveType == typeof(int))
        {
            if (TryParseInt64(input, out var l) && l >= int.MinValue && l <= int.MaxValue)
            {
                result = (int)l;
                return true;
            }
            error = $"Cannot convert '{input}' to Int32.";
            return false;
        }

        if (effectiveType == typeof(uint))
        {
            if (TryParseInt64(input, out var l) && l >= uint.MinValue && l <= uint.MaxValue)
            {
                result = (uint)l;
                return true;
            }
            error = $"Cannot convert '{input}' to UInt32.";
            return false;
        }

        if (effectiveType == typeof(ushort))
        {
            if (TryParseInt64(input, out var l) && l >= ushort.MinValue && l <= ushort.MaxValue)
            {
                result = (ushort)l;
                return true;
            }
            error = $"Cannot convert '{input}' to UInt16 (0..65535).";
            return false;
        }

        if (effectiveType == typeof(short))
        {
            if (TryParseInt64(input, out var l) && l >= short.MinValue && l <= short.MaxValue)
            {
                result = (short)l;
                return true;
            }
            error = $"Cannot convert '{input}' to Int16.";
            return false;
        }

        if (effectiveType == typeof(byte))
        {
            if (TryParseInt64(input, out var l) && l >= byte.MinValue && l <= byte.MaxValue)
            {
                result = (byte)l;
                return true;
            }
            error = $"Cannot convert '{input}' to Byte (0..255).";
            return false;
        }

        if (effectiveType == typeof(sbyte))
        {
            if (TryParseInt64(input, out var l) && l >= sbyte.MinValue && l <= sbyte.MaxValue)
            {
                result = (sbyte)l;
                return true;
            }
            error = $"Cannot convert '{input}' to SByte.";
            return false;
        }

        if (effectiveType == typeof(long))
        {
            if (TryParseInt64(input, out var l))
            {
                result = l;
                return true;
            }
            error = $"Cannot convert '{input}' to Int64.";
            return false;
        }

        if (effectiveType == typeof(float))
        {
            if (TryParseDouble(input, out var d) && !double.IsNaN(d) && !double.IsInfinity(d) &&
                d >= float.MinValue && d <= float.MaxValue)
            {
                result = (float)d;
                return true;
            }
            error = $"Cannot convert '{input}' to Single (finite float).";
            return false;
        }

        if (effectiveType == typeof(double))
        {
            if (TryParseDouble(input, out var d) && !double.IsNaN(d) && !double.IsInfinity(d))
            {
                result = d;
                return true;
            }
            error = $"Cannot convert '{input}' to Double (finite number).";
            return false;
        }

        if (effectiveType == typeof(decimal))
        {
            if (input.ValueKind == JsonValueKind.Number && input.TryGetDecimal(out var dec))
            {
                result = dec;
                return true;
            }
            if (input.ValueKind == JsonValueKind.String &&
                decimal.TryParse(input.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedDec))
            {
                result = parsedDec;
                return true;
            }
            error = $"Cannot convert '{input}' to Decimal.";
            return false;
        }

        if (effectiveType.IsEnum)
        {
            return TryParseEnum(input, effectiveType, out result, out error);
        }

        if (effectiveType == typeof(string[]))
        {
            if (TryParseStringArray(input, out var arr, out error))
            {
                result = arr;
                return true;
            }
            return false;
        }

        error = $"Unsupported scalar/enum target type '{effectiveType.Name}'.";
        return false;
    }

    /// <summary>
    /// Converts a raw Barotrauma XML attribute default value string (e.g. "true", "100", "Human", "0,-100")
    /// into a properly typed JSON-friendly primitive (bool, int, float, enum name, or string) matching targetType.
    /// </summary>
    public static object? ParseXmlDefaultValue(string? rawXmlValue, Type? targetType)
    {
        if (rawXmlValue is null)
        {
            return null;
        }

        if (targetType is null)
        {
            return rawXmlValue;
        }

        var effectiveType = Nullable.GetUnderlyingType(targetType) ?? targetType;
        var trimmed = rawXmlValue.Trim();

        if (effectiveType == typeof(string))
        {
            return rawXmlValue;
        }

        if (effectiveType == typeof(bool))
        {
            if (bool.TryParse(trimmed, out var b)) return b;
            if (trimmed == "1") return true;
            if (trimmed == "0") return false;
            return rawXmlValue;
        }

        if (effectiveType == typeof(int) &&
            int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i32))
        {
            return i32;
        }

        if (effectiveType == typeof(uint) &&
            uint.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var u32))
        {
            return u32;
        }

        if (effectiveType == typeof(ushort) &&
            ushort.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var u16))
        {
            return u16;
        }

        if (effectiveType == typeof(short) &&
            short.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i16))
        {
            return i16;
        }

        if (effectiveType == typeof(byte) &&
            byte.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var b8))
        {
            return b8;
        }

        if (effectiveType == typeof(sbyte) &&
            sbyte.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var sb8))
        {
            return sb8;
        }

        if (effectiveType == typeof(long) &&
            long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i64))
        {
            return i64;
        }

        if (effectiveType == typeof(float) &&
            float.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) &&
            !float.IsNaN(f) && !float.IsInfinity(f))
        {
            return f;
        }

        if (effectiveType == typeof(double) &&
            double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) &&
            !double.IsNaN(d) && !double.IsInfinity(d))
        {
            return d;
        }

        if (effectiveType == typeof(decimal) &&
            decimal.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var dec))
        {
            return dec;
        }

        if (effectiveType.IsEnum && !string.IsNullOrEmpty(trimmed) &&
            Enum.TryParse(effectiveType, trimmed, ignoreCase: true, out var enumVal) && enumVal is not null)
        {
            return enumVal.ToString();
        }

        return rawXmlValue;
    }

    public static bool TryParseColorString(string? rawInput, out RgbaColor color, out string? error)
    {
        color = default;
        error = null;

        var raw = rawInput?.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            error = "Color string cannot be empty. Expected 'R,G,B[,A]' or '#RRGGBB[AA]'.";
            return false;
        }

        if (raw[0] == '#')
        {
            return TryParseHexColor(raw, out color, out error);
        }

        var span = raw.AsSpan();
        var pos = 0;
        if (!TryNextCommaToken(span, ref pos, out var p0) ||
            !TryNextCommaToken(span, ref pos, out var p1) ||
            !TryNextCommaToken(span, ref pos, out var p2))
        {
            error = $"Invalid color string '{raw}'. Expected 'R,G,B' or 'R,G,B,A' (0..255) or '#RRGGBB[AA]'.";
            return false;
        }

        ReadOnlySpan<char> p3 = default;
        var hasAlpha = false;
        if (pos <= span.Length)
        {
            if (!TryNextCommaToken(span, ref pos, out p3) || pos <= span.Length)
            {
                error = $"Invalid color string '{raw}'. Expected 'R,G,B' or 'R,G,B,A' (0..255) or '#RRGGBB[AA]'.";
                return false;
            }
            hasAlpha = true;
        }

        if (!byte.TryParse(p0, NumberStyles.Integer, CultureInfo.InvariantCulture, out var r) ||
            !byte.TryParse(p1, NumberStyles.Integer, CultureInfo.InvariantCulture, out var g) ||
            !byte.TryParse(p2, NumberStyles.Integer, CultureInfo.InvariantCulture, out var b))
        {
            error = $"Invalid RGB byte components in color '{raw}' (expected integers 0..255).";
            return false;
        }

        byte a = 255;
        if (hasAlpha && !byte.TryParse(p3, NumberStyles.Integer, CultureInfo.InvariantCulture, out a))
        {
            error = $"Invalid alpha byte component in color '{raw}' (expected integer 0..255).";
            return false;
        }

        color = new RgbaColor(r, g, b, a);
        return true;
    }

    public static bool TryParseColor(JsonElement input, out RgbaColor color, out string? error)
    {
        color = default;
        error = null;

        if (input.ValueKind == JsonValueKind.String)
        {
            return TryParseColorString(input.GetString(), out color, out error);
        }

        if (input.ValueKind == JsonValueKind.Object)
        {
            if (!TryGetCaseInsensitiveByte(input, "r", required: true, 0, out var r, out error) ||
                !TryGetCaseInsensitiveByte(input, "g", required: true, 0, out var g, out error) ||
                !TryGetCaseInsensitiveByte(input, "b", required: true, 0, out var b, out error) ||
                !TryGetCaseInsensitiveByte(input, "a", required: false, 255, out var a, out error))
            {
                return false;
            }

            color = new RgbaColor(r, g, b, a);
            return true;
        }

        error = "Color must be a string ('R,G,B[,A]' or '#RRGGBB[AA]') or an object { r, g, b, a? }.";
        return false;
    }

    public static bool TryParseVector2(JsonElement input, out Point2Dto vec, out string? error)
    {
        vec = default;
        error = null;

        if (input.ValueKind == JsonValueKind.String)
        {
            var raw = input.GetString() ?? string.Empty;
            var span = raw.AsSpan().Trim();
            var pos = 0;
            if (TryNextCommaToken(span, ref pos, out var p0) &&
                TryNextCommaToken(span, ref pos, out var p1) &&
                pos > span.Length &&
                TryParseFiniteFloat(p0, out var x) &&
                TryParseFiniteFloat(p1, out var y))
            {
                vec = new Point2Dto(x, y);
                return true;
            }

            error = $"Invalid Vector2 string '{raw.Trim()}'. Expected 'X,Y'.";
            return false;
        }

        if (input.ValueKind == JsonValueKind.Object)
        {
            if (!TryGetCaseInsensitiveFloat(input, "x", out var x, out error) ||
                !TryGetCaseInsensitiveFloat(input, "y", out var y, out error))
            {
                return false;
            }

            vec = new Point2Dto(x, y);
            return true;
        }

        if (input.ValueKind == JsonValueKind.Array && input.GetArrayLength() == 2)
        {
            if (TryParseDouble(input[0], out var dx) && !double.IsNaN(dx) && !double.IsInfinity(dx) &&
                TryParseDouble(input[1], out var dy) && !double.IsNaN(dy) && !double.IsInfinity(dy))
            {
                vec = new Point2Dto((float)dx, (float)dy);
                return true;
            }

            error = "Vector2 array elements must be finite numbers.";
            return false;
        }

        error = "Vector2 must be a string 'X,Y', an object { x, y }, or a 2-element number array.";
        return false;
    }

    public static bool TryParsePoint(JsonElement input, out IntPoint2 point, out string? error)
    {
        point = default;
        error = null;

        if (input.ValueKind == JsonValueKind.String)
        {
            var raw = input.GetString() ?? string.Empty;
            var span = raw.AsSpan().Trim();
            var pos = 0;
            if (TryNextCommaToken(span, ref pos, out var p0) &&
                TryNextCommaToken(span, ref pos, out var p1) &&
                pos > span.Length &&
                int.TryParse(p0, NumberStyles.Integer, CultureInfo.InvariantCulture, out var x) &&
                int.TryParse(p1, NumberStyles.Integer, CultureInfo.InvariantCulture, out var y))
            {
                point = new IntPoint2(x, y);
                return true;
            }

            error = $"Invalid Point string '{raw.Trim()}'. Expected 'X,Y' integers.";
            return false;
        }

        if (input.ValueKind == JsonValueKind.Object)
        {
            if (!TryGetCaseInsensitiveInt(input, "x", out var x, out error) ||
                !TryGetCaseInsensitiveInt(input, "y", out var y, out error))
            {
                return false;
            }

            point = new IntPoint2(x, y);
            return true;
        }

        if (input.ValueKind == JsonValueKind.Array && input.GetArrayLength() == 2)
        {
            if (TryParseInt64(input[0], out var lx) && lx >= int.MinValue && lx <= int.MaxValue &&
                TryParseInt64(input[1], out var ly) && ly >= int.MinValue && ly <= int.MaxValue)
            {
                point = new IntPoint2((int)lx, (int)ly);
                return true;
            }

            error = "Point array elements must be integers.";
            return false;
        }

        error = "Point must be a string 'X,Y', an object { x, y }, or a 2-element integer array.";
        return false;
    }

    public static bool TryParseVector3(JsonElement input, out FloatVector3 vec, out string? error)
    {
        vec = default;
        error = null;

        if (input.ValueKind == JsonValueKind.String)
        {
            var raw = input.GetString() ?? string.Empty;
            var span = raw.AsSpan().Trim();
            var pos = 0;
            if (TryNextCommaToken(span, ref pos, out var p0) &&
                TryNextCommaToken(span, ref pos, out var p1) &&
                TryNextCommaToken(span, ref pos, out var p2) &&
                pos > span.Length &&
                TryParseFiniteFloat(p0, out var x) &&
                TryParseFiniteFloat(p1, out var y) &&
                TryParseFiniteFloat(p2, out var z))
            {
                vec = new FloatVector3(x, y, z);
                return true;
            }

            error = $"Invalid Vector3 string '{raw.Trim()}'. Expected 'X,Y,Z'.";
            return false;
        }

        if (input.ValueKind == JsonValueKind.Object)
        {
            if (!TryGetCaseInsensitiveFloat(input, "x", out var x, out error) ||
                !TryGetCaseInsensitiveFloat(input, "y", out var y, out error) ||
                !TryGetCaseInsensitiveFloat(input, "z", out var z, out error))
            {
                return false;
            }
            vec = new FloatVector3(x, y, z);
            return true;
        }

        error = "Vector3 must be a string 'X,Y,Z' or an object { x, y, z }.";
        return false;
    }

    public static bool TryParseVector4(JsonElement input, out FloatVector4 vec, out string? error)
    {
        vec = default;
        error = null;

        if (input.ValueKind == JsonValueKind.String)
        {
            var raw = input.GetString() ?? string.Empty;
            var span = raw.AsSpan().Trim();
            var pos = 0;
            if (TryNextCommaToken(span, ref pos, out var p0) &&
                TryNextCommaToken(span, ref pos, out var p1) &&
                TryNextCommaToken(span, ref pos, out var p2) &&
                TryNextCommaToken(span, ref pos, out var p3) &&
                pos > span.Length &&
                TryParseFiniteFloat(p0, out var x) &&
                TryParseFiniteFloat(p1, out var y) &&
                TryParseFiniteFloat(p2, out var z) &&
                TryParseFiniteFloat(p3, out var w))
            {
                vec = new FloatVector4(x, y, z, w);
                return true;
            }

            error = $"Invalid Vector4 string '{raw.Trim()}'. Expected 'X,Y,Z,W'.";
            return false;
        }

        if (input.ValueKind == JsonValueKind.Object)
        {
            if (!TryGetCaseInsensitiveFloat(input, "x", out var x, out error) ||
                !TryGetCaseInsensitiveFloat(input, "y", out var y, out error) ||
                !TryGetCaseInsensitiveFloat(input, "z", out var z, out error) ||
                !TryGetCaseInsensitiveFloat(input, "w", out var w, out error))
            {
                return false;
            }
            vec = new FloatVector4(x, y, z, w);
            return true;
        }

        error = "Vector4 must be a string 'X,Y,Z,W' or an object { x, y, z, w }.";
        return false;
    }

    public static bool TryParseRect(JsonElement input, out RectDto rect, out string? error)
    {
        rect = default;
        error = null;

        if (input.ValueKind == JsonValueKind.String)
        {
            var raw = input.GetString() ?? string.Empty;
            var span = raw.AsSpan().Trim();
            var pos = 0;
            if (TryNextCommaToken(span, ref pos, out var p0) &&
                TryNextCommaToken(span, ref pos, out var p1) &&
                TryNextCommaToken(span, ref pos, out var p2) &&
                TryNextCommaToken(span, ref pos, out var p3) &&
                pos > span.Length &&
                int.TryParse(p0, NumberStyles.Integer, CultureInfo.InvariantCulture, out var x) &&
                int.TryParse(p1, NumberStyles.Integer, CultureInfo.InvariantCulture, out var y) &&
                int.TryParse(p2, NumberStyles.Integer, CultureInfo.InvariantCulture, out var w) &&
                int.TryParse(p3, NumberStyles.Integer, CultureInfo.InvariantCulture, out var h))
            {
                rect = new RectDto(x, y, w, h);
                return true;
            }

            error = $"Invalid Rectangle string '{raw.Trim()}'. Expected 'X,Y,Width,Height'.";
            return false;
        }

        if (input.ValueKind == JsonValueKind.Object)
        {
            if (!TryGetCaseInsensitiveInt(input, "x", out var x, out error) ||
                !TryGetCaseInsensitiveInt(input, "y", out var y, out error) ||
                !TryGetCaseInsensitiveInt(input, "width", out var w, out error) ||
                !TryGetCaseInsensitiveInt(input, "height", out var h, out error))
            {
                return false;
            }

            rect = new RectDto(x, y, w, h);
            return true;
        }

        error = "Rectangle must be a string 'X,Y,Width,Height' or an object { x, y, width, height }.";
        return false;
    }

    public static bool TryParseStringArray(JsonElement input, out string[] result, out string? error)
    {
        result = Array.Empty<string>();
        error = null;

        if (input.ValueKind == JsonValueKind.Array)
        {
            var list = new List<string>(input.GetArrayLength());
            foreach (var elem in input.EnumerateArray())
            {
                if (elem.ValueKind != JsonValueKind.String)
                {
                    error = "All elements in string array must be strings.";
                    return false;
                }
                list.Add(elem.GetString() ?? string.Empty);
            }
            result = list.ToArray();
            return true;
        }

        if (input.ValueKind == JsonValueKind.String)
        {
            var raw = input.GetString() ?? string.Empty;
            result = string.IsNullOrWhiteSpace(raw)
                ? Array.Empty<string>()
                : raw.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            return true;
        }

        error = "Expected a string array or comma-separated string.";
        return false;
    }

    private static bool TryParseEnum(JsonElement input, Type enumType, out object? result, out string? error)
    {
        result = null;
        error = null;

        var meta = GetEnumMetadata(enumType);

        if (input.ValueKind == JsonValueKind.String)
        {
            var raw = input.GetString()?.Trim();
            if (!string.IsNullOrEmpty(raw) && Enum.TryParse(enumType, raw, ignoreCase: true, out var parsed) && parsed is not null)
            {
                if (meta.IsFlags || Enum.IsDefined(enumType, parsed))
                {
                    result = parsed;
                    return true;
                }
            }

            error = $"Invalid value '{raw}' for enum '{enumType.Name}'. Valid values: {meta.ValidHint}.";
            return false;
        }

        if (input.ValueKind == JsonValueKind.Number && input.TryGetInt64(out var num))
        {
            try
            {
                var underlyingType = Enum.GetUnderlyingType(enumType);
                var convertedUnderlying = Convert.ChangeType(num, underlyingType, CultureInfo.InvariantCulture);
                var boxed = Enum.ToObject(enumType, convertedUnderlying);
                if (meta.IsFlags || Enum.IsDefined(enumType, boxed))
                {
                    result = boxed;
                    return true;
                }
            }
            catch
            {
                // Fall through to detailed error message below.
            }

            error = $"Invalid integer value {num} for enum '{enumType.Name}'. Valid values: {meta.ValidHint}.";
            return false;
        }

        error = $"Enum '{enumType.Name}' must be a string name or integer. Valid values: {meta.ValidHint}.";
        return false;
    }

    private static bool TryNextCommaToken(ReadOnlySpan<char> source, scoped ref int pos, out ReadOnlySpan<char> token)
    {
        if (pos > source.Length)
        {
            token = default;
            return false;
        }

        if (source.IsEmpty)
        {
            pos = 1;
            token = default;
            return false;
        }

        var slice = source.Slice(pos);
        var idx = slice.IndexOf(',');
        if (idx < 0)
        {
            token = slice.Trim();
            pos = source.Length + 1;
            return true;
        }

        token = slice.Slice(0, idx).Trim();
        pos += idx + 1;
        return true;
    }

    private static bool TryParseHexColor(string raw, out RgbaColor color, out string? error)
    {
        color = default;
        error = null;

        var hex = raw.AsSpan(1);
        if (hex.Length is 6 or 8)
        {
            if (byte.TryParse(hex.Slice(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r) &&
                byte.TryParse(hex.Slice(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g) &&
                byte.TryParse(hex.Slice(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
            {
                byte a = 255;
                if (hex.Length == 8 && !byte.TryParse(hex.Slice(6, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out a))
                {
                    error = $"Invalid hex alpha in color '{raw}'.";
                    return false;
                }

                color = new RgbaColor(r, g, b, a);
                return true;
            }
        }

        error = $"Invalid hex color '{raw}'. Expected '#RRGGBB' or '#RRGGBBAA'.";
        return false;
    }

    private static bool TryParseBool(JsonElement input, out bool value)
    {
        if (input.ValueKind == JsonValueKind.True) { value = true; return true; }
        if (input.ValueKind == JsonValueKind.False) { value = false; return true; }
        if (input.ValueKind == JsonValueKind.String)
        {
            var s = input.GetString()?.Trim();
            if (bool.TryParse(s, out value)) return true;
            if (s == "1") { value = true; return true; }
            if (s == "0") { value = false; return true; }
        }
        value = false;
        return false;
    }

    private static bool TryParseInt64(JsonElement input, out long value)
    {
        if (input.ValueKind == JsonValueKind.Number)
        {
            if (input.TryGetInt64(out value)) return true;
            if (input.TryGetDouble(out var d) && Math.Abs(d % 1) < 1e-9 && d >= long.MinValue && d <= long.MaxValue)
            {
                value = (long)d;
                return true;
            }
        }
        else if (input.ValueKind == JsonValueKind.String)
        {
            if (long.TryParse(input.GetString()?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
            {
                return true;
            }
        }

        value = 0;
        return false;
    }

    private static bool TryParseDouble(JsonElement input, out double value)
    {
        if (input.ValueKind == JsonValueKind.Number && input.TryGetDouble(out value))
        {
            return true;
        }
        if (input.ValueKind == JsonValueKind.String &&
            double.TryParse(input.GetString()?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value))
        {
            return true;
        }
        value = 0;
        return false;
    }

    private static bool TryParseFiniteFloat(ReadOnlySpan<char> s, out float value)
    {
        return float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
               !float.IsNaN(value) && !float.IsInfinity(value);
    }

    private static bool TryFindPropertyIgnoreCase(JsonElement obj, string name, out JsonElement prop)
    {
        if (obj.TryGetProperty(name, out prop))
        {
            return true;
        }

        foreach (var p in obj.EnumerateObject())
        {
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                prop = p.Value;
                return true;
            }
        }
        prop = default;
        return false;
    }

    private static bool TryGetCaseInsensitiveByte(
        JsonElement obj, string name, bool required, byte defaultValue, out byte value, out string? error)
    {
        value = defaultValue;
        error = null;

        if (!TryFindPropertyIgnoreCase(obj, name, out var prop) || prop.ValueKind == JsonValueKind.Null)
        {
            if (required)
            {
                error = $"Color object is missing required field '{name}'.";
                return false;
            }
            return true;
        }

        if (TryParseInt64(prop, out var l) && l >= 0 && l <= 255)
        {
            value = (byte)l;
            return true;
        }

        error = $"Color field '{name}' must be an integer between 0 and 255.";
        return false;
    }

    private static bool TryGetCaseInsensitiveFloat(JsonElement obj, string name, out float value, out string? error)
    {
        value = 0;
        error = null;

        if (!TryFindPropertyIgnoreCase(obj, name, out var prop))
        {
            error = $"Missing required numeric field '{name}'.";
            return false;
        }

        if (TryParseDouble(prop, out var d) && !double.IsNaN(d) && !double.IsInfinity(d) &&
            d >= float.MinValue && d <= float.MaxValue)
        {
            value = (float)d;
            return true;
        }

        error = $"Field '{name}' must be a finite number.";
        return false;
    }

    private static bool TryGetCaseInsensitiveInt(JsonElement obj, string name, out int value, out string? error)
    {
        value = 0;
        error = null;

        if (!TryFindPropertyIgnoreCase(obj, name, out var prop))
        {
            error = $"Missing required integer field '{name}'.";
            return false;
        }

        if (TryParseInt64(prop, out var l) && l >= int.MinValue && l <= int.MaxValue)
        {
            value = (int)l;
            return true;
        }

        error = $"Field '{name}' must be an integer.";
        return false;
    }
}
