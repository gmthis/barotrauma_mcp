namespace BarotraumaMcp.Core.Submarine;

/// <summary>
/// Pure Barotrauma Y-up relative placement geometry calculator shared by
/// sub_spawn_item_near and sub_move_entities_near (unit-tested offline).
/// </summary>
public static class RelativePlacement
{
    public static readonly string[] AllowedDirections =
    [
        "center",
        "right",
        "left",
        "above",
        "below",
        "top_left",
        "top_right",
        "bottom_left",
        "bottom_right"
    ];

    public static readonly string[] AllowedAlignments =
    [
        "center",
        "top",
        "bottom",
        "left",
        "right"
    ];

    /// <summary>
    /// Computes the target center point (in Barotrauma Y-up coordinates) for placing a box of
    /// size (targetWidth, targetHeight) relative to anchorBounds.
    /// </summary>
    public static Point2Dto ComputeTargetCenter(
        BoundsDto anchorBounds,
        float targetWidth,
        float targetHeight,
        string direction = "center",
        float gap = 0f,
        string align = "center",
        float offsetX = 0f,
        float offsetY = 0f)
    {
        var anchorCenterX = (anchorBounds.MinX + anchorBounds.MaxX) * 0.5f;
        var anchorCenterY = (anchorBounds.MinY + anchorBounds.MaxY) * 0.5f;
        var halfW = Math.Max(0f, targetWidth) * 0.5f;
        var halfH = Math.Max(0f, targetHeight) * 0.5f;

        var dir = direction.AsSpan().Trim();
        var al = align.AsSpan().Trim();

        float cx = anchorCenterX;
        float cy = anchorCenterY;

        if (dir.Equals("right", StringComparison.OrdinalIgnoreCase))
        {
            cx = anchorBounds.MaxX + gap + halfW;
            cy = ResolveVerticalAlign(anchorBounds, anchorCenterY, halfH, al);
        }
        else if (dir.Equals("left", StringComparison.OrdinalIgnoreCase))
        {
            cx = anchorBounds.MinX - gap - halfW;
            cy = ResolveVerticalAlign(anchorBounds, anchorCenterY, halfH, al);
        }
        else if (dir.Equals("above", StringComparison.OrdinalIgnoreCase))
        {
            cx = ResolveHorizontalAlign(anchorBounds, anchorCenterX, halfW, al);
            cy = anchorBounds.MaxY + gap + halfH;
        }
        else if (dir.Equals("below", StringComparison.OrdinalIgnoreCase))
        {
            cx = ResolveHorizontalAlign(anchorBounds, anchorCenterX, halfW, al);
            cy = anchorBounds.MinY - gap - halfH;
        }
        else if (dir.Equals("top_right", StringComparison.OrdinalIgnoreCase))
        {
            cx = anchorBounds.MaxX + gap + halfW;
            cy = anchorBounds.MaxY + gap + halfH;
        }
        else if (dir.Equals("top_left", StringComparison.OrdinalIgnoreCase))
        {
            cx = anchorBounds.MinX - gap - halfW;
            cy = anchorBounds.MaxY + gap + halfH;
        }
        else if (dir.Equals("bottom_right", StringComparison.OrdinalIgnoreCase))
        {
            cx = anchorBounds.MaxX + gap + halfW;
            cy = anchorBounds.MinY - gap - halfH;
        }
        else if (dir.Equals("bottom_left", StringComparison.OrdinalIgnoreCase))
        {
            cx = anchorBounds.MinX - gap - halfW;
            cy = anchorBounds.MinY - gap - halfH;
        }

        return new Point2Dto(cx + offsetX, cy + offsetY);
    }

    private static float ResolveVerticalAlign(BoundsDto anchor, float anchorCenterY, float halfH, ReadOnlySpan<char> align)
    {
        if (align.Equals("top", StringComparison.OrdinalIgnoreCase)) return anchor.MaxY - halfH;
        if (align.Equals("bottom", StringComparison.OrdinalIgnoreCase)) return anchor.MinY + halfH;
        return anchorCenterY;
    }

    private static float ResolveHorizontalAlign(BoundsDto anchor, float anchorCenterX, float halfW, ReadOnlySpan<char> align)
    {
        if (align.Equals("left", StringComparison.OrdinalIgnoreCase)) return anchor.MinX + halfW;
        if (align.Equals("right", StringComparison.OrdinalIgnoreCase)) return anchor.MaxX - halfW;
        return anchorCenterX;
    }
}
