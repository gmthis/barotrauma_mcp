using System.Text.Json;
using BarotraumaMcp.Core.Submarine;

namespace BarotraumaMcp.Core.Tools;

/// <summary>
/// Strict JSON argument parsing and validation helpers shared across MCP tools.
/// </summary>
public static class JsonArgHelper
{
    private static readonly HashSet<string> AllowedBoundsProps = new(StringComparer.Ordinal)
    {
        "minX", "maxX", "minY", "maxY"
    };

    private static readonly HashSet<string> AllowedPoint2Props = new(StringComparer.Ordinal)
    {
        "x", "y"
    };
    public static bool TryGetObject(JsonElement? arguments, out JsonElement obj, out string? error)
    {
        if (arguments is null || arguments.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            obj = default;
            error = null;
            return true;
        }

        if (arguments.Value.ValueKind != JsonValueKind.Object)
        {
            obj = default;
            error = "Arguments must be a JSON object.";
            return false;
        }

        obj = arguments.Value;
        error = null;
        return true;
    }

    public static bool ValidateAllowedProperties(
        JsonElement obj,
        IReadOnlySet<string> allowedProperties,
        out string? error)
    {
        if (obj.ValueKind != JsonValueKind.Object)
        {
            error = null;
            return true;
        }

        foreach (var prop in obj.EnumerateObject())
        {
            if (!allowedProperties.Contains(prop.Name))
            {
                error = $"Unknown parameter '{prop.Name}'. Allowed parameters: {string.Join(", ", allowedProperties.OrderBy(p => p, StringComparer.Ordinal))}.";
                return false;
            }
        }

        error = null;
        return true;
    }

    public static bool TryGetBool(
        JsonElement obj,
        string name,
        bool defaultValue,
        out bool value,
        out string? error)
    {
        value = defaultValue;
        error = null;

        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var prop) || prop.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (prop.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            value = prop.GetBoolean();
            return true;
        }

        error = $"Parameter '{name}' must be a boolean.";
        return false;
    }

    public static bool TryGetOptionalBool(
        JsonElement obj,
        string name,
        out bool? value,
        out string? error)
    {
        value = null;
        error = null;

        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var prop) || prop.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (prop.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            value = prop.GetBoolean();
            return true;
        }

        error = $"Parameter '{name}' must be a boolean.";
        return false;
    }

    public static bool TryGetInt(
        JsonElement obj,
        string name,
        int defaultValue,
        int min,
        int max,
        out int value,
        out string? error)
    {
        value = defaultValue;
        error = null;

        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var prop) || prop.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (prop.ValueKind != JsonValueKind.Number || !prop.TryGetInt32(out var parsed))
        {
            error = $"Parameter '{name}' must be an integer.";
            return false;
        }

        if (parsed < min || parsed > max)
        {
            error = $"Parameter '{name}' must be between {min} and {max} (got {parsed}).";
            return false;
        }

        value = parsed;
        return true;
    }

    public static bool TryGetString(
        JsonElement obj,
        string name,
        out string? value,
        out string? error)
    {
        value = null;
        error = null;

        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var prop) || prop.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (prop.ValueKind != JsonValueKind.String)
        {
            error = $"Parameter '{name}' must be a string.";
            return false;
        }

        value = prop.GetString();
        return true;
    }

    public static bool TryGetEnumString(
        JsonElement obj,
        string name,
        string defaultValue,
        IReadOnlyCollection<string> allowedValues,
        out string value,
        out string? error)
    {
        value = defaultValue;
        error = null;

        if (!TryGetString(obj, name, out var raw, out error))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        foreach (var candidate in allowedValues)
        {
            if (string.Equals(raw, candidate, StringComparison.OrdinalIgnoreCase))
            {
                value = candidate;
                return true;
            }
        }

        error = $"Parameter '{name}' must be one of: {string.Join(", ", allowedValues)} (got '{raw}').";
        return false;
    }

    public static bool TryGetCoordinateSpace(
        JsonElement obj,
        out string coordinateSpace,
        out string? error)
    {
        return TryGetEnumString(
            obj,
            "coordinateSpace",
            CoordinateMapper.SpaceDefault,
            CoordinateMapper.AllowedSpaces,
            out coordinateSpace,
            out error);
    }

    public static bool TryGetStringSet(
        JsonElement obj,
        string name,
        out HashSet<string>? values,
        out string? error)
    {
        values = null;
        error = null;

        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var prop) || prop.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (prop.ValueKind != JsonValueKind.Array)
        {
            error = $"Parameter '{name}' must be an array of strings.";
            return false;
        }

        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var elem in prop.EnumerateArray())
        {
            if (elem.ValueKind != JsonValueKind.String)
            {
                error = $"All elements in '{name}' must be strings.";
                return false;
            }

            var s = elem.GetString();
            if (!string.IsNullOrWhiteSpace(s))
            {
                set.Add(s.Trim());
            }
        }

        values = set.Count > 0 ? set : null;
        return true;
    }

    public static bool TryGetUShortList(
        JsonElement obj,
        string name,
        bool required,
        int minItems,
        int maxItems,
        out List<ushort>? values,
        out string? error)
    {
        values = null;
        error = null;

        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var prop) || prop.ValueKind == JsonValueKind.Null)
        {
            if (required)
            {
                error = $"Missing required parameter '{name}'.";
                return false;
            }
            return true;
        }

        if (prop.ValueKind != JsonValueKind.Array)
        {
            error = $"Parameter '{name}' must be an array of entity IDs (integers 0..65535).";
            return false;
        }

        var list = new List<ushort>(prop.GetArrayLength());
        foreach (var elem in prop.EnumerateArray())
        {
            if (elem.ValueKind != JsonValueKind.Number || !elem.TryGetInt32(out var parsed) || parsed < 0 || parsed > ushort.MaxValue)
            {
                error = $"All elements in '{name}' must be integers between 0 and {ushort.MaxValue}.";
                return false;
            }

            list.Add((ushort)parsed);
        }

        if (list.Count < minItems)
        {
            error = $"Parameter '{name}' must contain at least {minItems} item(s).";
            return false;
        }

        if (list.Count > maxItems)
        {
            error = $"Parameter '{name}' must contain at most {maxItems} item(s) (got {list.Count}).";
            return false;
        }

        values = list;
        return true;
    }

    public static bool TryGetBounds(
        JsonElement obj,
        string name,
        out BoundsFilter? bounds,
        out string? error)
    {
        bounds = null;
        error = null;

        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var prop) || prop.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (prop.ValueKind != JsonValueKind.Object)
        {
            error = $"Parameter '{name}' must be an object with optional minX, maxX, minY, maxY numbers.";
            return false;
        }

        if (!ValidateAllowedProperties(prop, AllowedBoundsProps, out error))
        {
            error = $"Invalid '{name}': {error}";
            return false;
        }

        if (!TryGetOptionalFloat(prop, "minX", out var minX, out error) ||
            !TryGetOptionalFloat(prop, "maxX", out var maxX, out error) ||
            !TryGetOptionalFloat(prop, "minY", out var minY, out error) ||
            !TryGetOptionalFloat(prop, "maxY", out var maxY, out error))
        {
            return false;
        }

        if (minX.HasValue && maxX.HasValue && minX.Value > maxX.Value)
        {
            error = $"Invalid '{name}': minX ({minX.Value}) cannot be greater than maxX ({maxX.Value}).";
            return false;
        }

        if (minY.HasValue && maxY.HasValue && minY.Value > maxY.Value)
        {
            error = $"Invalid '{name}': minY ({minY.Value}) cannot be greater than maxY ({maxY.Value}).";
            return false;
        }

        bounds = new BoundsFilter(minX, maxX, minY, maxY);
        return true;
    }

    public static bool TryGetOptionalFloatInRange(
        JsonElement obj,
        string name,
        float min,
        float max,
        out float? value,
        out string? error)
    {
        value = null;
        error = null;

        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var prop) || prop.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (prop.ValueKind != JsonValueKind.Number || !prop.TryGetSingle(out var parsed) || float.IsNaN(parsed) || float.IsInfinity(parsed))
        {
            error = $"Parameter '{name}' must be a finite number.";
            return false;
        }

        if (parsed < min || parsed > max)
        {
            error = $"Parameter '{name}' must be between {min} and {max} (got {parsed}).";
            return false;
        }

        value = parsed;
        return true;
    }

    public static bool TryGetOptionalUShort(
        JsonElement obj,
        string name,
        out ushort? value,
        out string? error)
    {
        value = null;
        error = null;

        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var prop) || prop.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (prop.ValueKind != JsonValueKind.Number || !prop.TryGetInt32(out var parsed) || parsed < 0 || parsed > ushort.MaxValue)
        {
            error = $"Parameter '{name}' must be an integer between 0 and {ushort.MaxValue}.";
            return false;
        }

        value = (ushort)parsed;
        return true;
    }

    public static bool TryGetPoint2List(
        JsonElement obj,
        string name,
        out List<Point2Dto>? points,
        out string? error)
    {
        points = null;
        error = null;

        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var prop) || prop.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (prop.ValueKind != JsonValueKind.Array)
        {
            error = $"Parameter '{name}' must be an array of {{ x, y }} point objects.";
            return false;
        }

        var list = new List<Point2Dto>(prop.GetArrayLength());
        var idx = 0;

        foreach (var elem in prop.EnumerateArray())
        {
            if (elem.ValueKind != JsonValueKind.Object || !ValidateAllowedProperties(elem, AllowedPoint2Props, out error))
            {
                error = $"Invalid point at '{name}[{idx}]': {error ?? "expected object { x, y }."}";
                return false;
            }

            if (!elem.TryGetProperty("x", out var xp) || xp.ValueKind != JsonValueKind.Number || !xp.TryGetSingle(out var x) || float.IsNaN(x) || float.IsInfinity(x) ||
                !elem.TryGetProperty("y", out var yp) || yp.ValueKind != JsonValueKind.Number || !yp.TryGetSingle(out var y) || float.IsNaN(y) || float.IsInfinity(y))
            {
                error = $"Point at '{name}[{idx}]' must contain finite numbers 'x' and 'y'.";
                return false;
            }

            list.Add(new Point2Dto(x, y));
            idx++;
        }

        points = list;
        return true;
    }

    private static bool TryGetOptionalFloat(JsonElement obj, string name, out float? value, out string? error)
    {
        value = null;
        error = null;

        if (!obj.TryGetProperty(name, out var prop) || prop.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (prop.ValueKind != JsonValueKind.Number || !prop.TryGetSingle(out var parsed) || float.IsNaN(parsed) || float.IsInfinity(parsed))
        {
            error = $"Bounds property '{name}' must be a finite number.";
            return false;
        }

        value = parsed;
        return true;
    }
}
