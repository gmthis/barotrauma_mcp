using System.Globalization;

namespace BarotraumaMcp.Core.Submarine;

/// <summary>
/// Safe CLR value formatting for JSON serialization (avoids non-finite float exceptions and cyclic object graphs).
/// </summary>
public static class PropertyValueFormatter
{
    public static object? FormatPrimitiveOrFallback(object? value)
    {
        return value switch
        {
            null => null,
            bool b => b,
            byte or sbyte or short or ushort or int or uint or long or ulong => value,
            float f => float.IsNaN(f) || float.IsInfinity(f) ? f.ToString(CultureInfo.InvariantCulture) : f,
            double d => double.IsNaN(d) || double.IsInfinity(d) ? d.ToString(CultureInfo.InvariantCulture) : d,
            decimal dec => dec,
            string s => s,
            Enum e => e.ToString(),
            string[] arr => arr,
            _ => value.ToString()
        };
    }

    public static string FormatTypeName(Type? type)
    {
        if (type is null)
        {
            return "Unknown";
        }

        var nullableUnderlying = Nullable.GetUnderlyingType(type);
        if (nullableUnderlying is not null)
        {
            return $"{nullableUnderlying.Name}?";
        }

        return type.Name;
    }
}
