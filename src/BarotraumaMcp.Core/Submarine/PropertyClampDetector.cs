using System.Globalization;

namespace BarotraumaMcp.Core.Submarine;

/// <summary>
/// Compares requested vs actual formatted property values after a Barotrauma setter runs
/// to detect engine clamping, truncation, or silent coercion without false positives from
/// float precision or line-ending normalization.
/// </summary>
public static class PropertyClampDetector
{
    public readonly record struct ClampCheckResult(bool IsClamped, string? Warning);

    public static ClampCheckResult Check(
        object? requestedFormatted,
        object? actualFormatted,
        bool ignoreCase = false,
        bool unorderedCommaSet = false)
    {
        if (AreEquivalent(requestedFormatted, actualFormatted, ignoreCase, unorderedCommaSet))
        {
            return new ClampCheckResult(false, null);
        }

        var fromStr = DescribeValue(requestedFormatted);
        var toStr = DescribeValue(actualFormatted);
        return new ClampCheckResult(
            IsClamped: true,
            Warning: $"Value was clamped by Barotrauma from {fromStr} to {toStr}.");
    }

    public static bool AreEquivalent(
        object? requested,
        object? actual,
        bool ignoreCase = false,
        bool unorderedCommaSet = false)
    {
        if (ReferenceEquals(requested, actual))
        {
            return true;
        }

        if (requested is null || actual is null)
        {
            // Treat null and empty string as different only if one is non-empty
            if (requested is string rs && actual is null && rs.Length == 0) return true;
            if (actual is string as2 && requested is null && as2.Length == 0) return true;
            return false;
        }

        if (requested is bool rb && actual is bool ab)
        {
            return rb == ab;
        }

        if (TryAsDouble(requested, out var rd) && TryAsDouble(actual, out var ad))
        {
            return AreFloatsClose(rd, ad);
        }

        var strCmp = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        if (requested is string[] ra && actual is string[] aa)
        {
            if (ra.Length != aa.Length) return false;
            for (var i = 0; i < ra.Length; i++)
            {
                if (!string.Equals(NormalizeLineEndings(ra[i]), NormalizeLineEndings(aa[i]), strCmp))
                {
                    return false;
                }
            }
            return true;
        }

        if (requested is string rStr && actual is string aStr)
        {
            var nr = NormalizeLineEndings(rStr);
            var na = NormalizeLineEndings(aStr);
            if (string.Equals(nr, na, strCmp))
            {
                return true;
            }

            if (unorderedCommaSet)
            {
                var setR = ParseCommaTokenSet(nr, ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                var setA = ParseCommaTokenSet(na, ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                if (setR.SetEquals(setA))
                {
                    return true;
                }
            }

            // Compare comma-separated numeric tuples (Vector2/3/4, Point, Rectangle, Color) with float tolerance
            if (TryCompareNumericTupleStrings(nr, na, out var tupleEqual))
            {
                return tupleEqual;
            }

            return false;
        }

        return Equals(requested, actual);
    }

    private static HashSet<string> ParseCommaTokenSet(string raw, StringComparer comparer)
    {
        var set = new HashSet<string>(comparer);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return set;
        }

        var parts = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i].Length > 0)
            {
                set.Add(parts[i]);
            }
        }
        return set;
    }

    private static bool TryAsDouble(object value, out double number)
    {
        switch (value)
        {
            case byte v: number = v; return true;
            case sbyte v: number = v; return true;
            case short v: number = v; return true;
            case ushort v: number = v; return true;
            case int v: number = v; return true;
            case uint v: number = v; return true;
            case long v: number = v; return true;
            case ulong v: number = v; return true;
            case float v: number = v; return true;
            case double v: number = v; return true;
            case decimal v: number = (double)v; return true;
            default:
                number = 0;
                return false;
        }
    }

    private static bool AreFloatsClose(double a, double b)
    {
        if (double.IsNaN(a) && double.IsNaN(b)) return true;
        if (double.IsInfinity(a) || double.IsInfinity(b)) return a == b;
        var diff = Math.Abs(a - b);
        var scale = Math.Max(1.0, Math.Max(Math.Abs(a), Math.Abs(b)));
        return diff <= Math.Max(1e-3, scale * 1e-4);
    }

    private static bool TryCompareNumericTupleStrings(string a, string b, out bool equal)
    {
        equal = false;
        if (!a.Contains(',', StringComparison.Ordinal) || !b.Contains(',', StringComparison.Ordinal))
        {
            return false;
        }

        var pa = a.Split(',', StringSplitOptions.TrimEntries);
        var pb = b.Split(',', StringSplitOptions.TrimEntries);
        if (pa.Length != pb.Length || pa.Length is < 2 or > 4)
        {
            return false;
        }

        for (var i = 0; i < pa.Length; i++)
        {
            if (!double.TryParse(pa[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var da) ||
                !double.TryParse(pb[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var db))
            {
                return false;
            }

            if (!AreFloatsClose(da, db))
            {
                equal = false;
                return true;
            }
        }

        equal = true;
        return true;
    }

    private static string NormalizeLineEndings(string s)
    {
        if (string.IsNullOrEmpty(s))
        {
            return string.Empty;
        }

        return s.Replace("\r\n", "\n", StringComparison.Ordinal)
                .Replace("\r", "\n", StringComparison.Ordinal);
    }

    private static string DescribeValue(object? value)
    {
        if (value is null)
        {
            return "null";
        }

        if (value is string s)
        {
            if (s.Length > 80)
            {
                return $"\"{s.Substring(0, 77)}...\" (len={s.Length})";
            }
            return $"\"{s}\"";
        }

        if (value is string[] arr)
        {
            return "[" + string.Join(", ", arr) + "]";
        }

        if (value is IFormattable fmt)
        {
            return fmt.ToString(null, CultureInfo.InvariantCulture);
        }

        return value.ToString() ?? string.Empty;
    }
}
