namespace BarotraumaMcp.Core.Submarine;

/// <summary>
/// Pure-logic wire routing path generation (direct, manhattan, custom) and default wire prefab helpers.
/// </summary>
public static class WireRouting
{
    public const int MaxCustomNodes = 64;
    private const float CollinearEpsilon = 0.01f;

    public static string DefaultWirePrefabForConnection(bool isPower) =>
        isPower ? "redwire" : "bluewire";

    /// <summary>
    /// Converts a Barotrauma entity Position (which includes Submarine.HiddenSubPosition)
    /// into Wire node local coordinates (relative to Submarine.HiddenSubPosition), matching Wire.AddNode.
    /// </summary>
    public static Point2Dto ToWireLocal(Point2Dto entityPos, Point2Dto hiddenSubPosition) =>
        new(entityPos.X - hiddenSubPosition.X, entityPos.Y - hiddenSubPosition.Y);

    /// <summary>
    /// Normalizes custom wire nodes into Wire-local coordinates according to nodeSpace:
    /// - "wire_local": already relative to HiddenSubPosition (unchanged)
    /// - "item": in Item.Position space (subtracts HiddenSubPosition)
    /// - "auto" (default): compares nodes[0] against referenceItemPos vs (referenceItemPos - HiddenSubPosition)
    ///   to accept either coordinate space transparently.
    /// </summary>
    public static IReadOnlyList<Point2Dto> NormalizeCustomNodesToWireLocal(
        IReadOnlyList<Point2Dto> nodes,
        Point2Dto hiddenSubPosition,
        string? nodeSpace,
        Point2Dto? referenceItemPos)
    {
        if (nodes.Count == 0)
        {
            return nodes;
        }

        var offsetSq = hiddenSubPosition.X * hiddenSubPosition.X + hiddenSubPosition.Y * hiddenSubPosition.Y;
        if (offsetSq < 1e-4f)
        {
            return nodes;
        }

        var modeSpan = nodeSpace.AsSpan().Trim();
        var convertFromItemSpace = modeSpan.Equals("item", StringComparison.OrdinalIgnoreCase)
            ? true
            : modeSpan.Equals("wire_local", StringComparison.OrdinalIgnoreCase)
                ? false
                : referenceItemPos.HasValue && IsCloserToItemSpace(nodes[0], referenceItemPos.Value, hiddenSubPosition);

        if (!convertFromItemSpace)
        {
            return nodes;
        }

        var converted = new Point2Dto[nodes.Count];
        for (var i = 0; i < nodes.Count; i++)
        {
            converted[i] = ToWireLocal(nodes[i], hiddenSubPosition);
        }
        return converted;
    }

    private static bool IsCloserToItemSpace(Point2Dto sampleNode, Point2Dto refItemPos, Point2Dto hiddenSubPosition)
    {
        var refLocal = ToWireLocal(refItemPos, hiddenSubPosition);
        var distItemSq = DistSq(sampleNode, refItemPos);
        var distLocalSq = DistSq(sampleNode, refLocal);
        return distItemSq < distLocalSq;
    }

    private static float DistSq(Point2Dto a, Point2Dto b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return dx * dx + dy * dy;
    }

    public static bool TryComputeRoute(
        string? routingMode,
        Point2Dto fromPos,
        Point2Dto toPos,
        IReadOnlyList<Point2Dto>? customNodes,
        out IReadOnlyList<Point2Dto> route,
        out string? error)
    {
        var modeSpan = routingMode.AsSpan().Trim();
        if (modeSpan.IsEmpty || modeSpan.Equals("manhattan", StringComparison.OrdinalIgnoreCase))
        {
            if (MathF.Abs(fromPos.X - toPos.X) <= CollinearEpsilon ||
                MathF.Abs(fromPos.Y - toPos.Y) <= CollinearEpsilon)
            {
                route = [fromPos, toPos];
            }
            else
            {
                route = [fromPos, new Point2Dto(toPos.X, fromPos.Y), toPos];
            }
            error = null;
            return true;
        }

        if (modeSpan.Equals("direct", StringComparison.OrdinalIgnoreCase))
        {
            route = [fromPos, toPos];
            error = null;
            return true;
        }

        if (modeSpan.Equals("custom", StringComparison.OrdinalIgnoreCase))
        {
            if (customNodes is null || customNodes.Count < 2)
            {
                route = Array.Empty<Point2Dto>();
                error = "Routing mode 'custom' requires a 'nodes' array with at least 2 points.";
                return false;
            }

            if (customNodes.Count > MaxCustomNodes)
            {
                route = Array.Empty<Point2Dto>();
                error = $"Custom wire 'nodes' cannot exceed {MaxCustomNodes} points (got {customNodes.Count}).";
                return false;
            }

            for (var i = 0; i < customNodes.Count; i++)
            {
                var p = customNodes[i];
                if (float.IsNaN(p.X) || float.IsInfinity(p.X) || float.IsNaN(p.Y) || float.IsInfinity(p.Y))
                {
                    route = Array.Empty<Point2Dto>();
                    error = $"Custom wire node at index {i} contains non-finite coordinates.";
                    return false;
                }
            }

            route = customNodes.ToArray();
            error = null;
            return true;
        }

        route = Array.Empty<Point2Dto>();
        error = $"Invalid routing mode '{routingMode}'. Allowed values: direct, manhattan, custom.";
        return false;
    }
}
