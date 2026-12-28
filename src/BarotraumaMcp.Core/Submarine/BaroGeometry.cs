using System.Text.Json.Serialization;

namespace BarotraumaMcp.Core.Submarine;

public readonly record struct Point2Dto(
    [property: JsonPropertyName("x")] float X,
    [property: JsonPropertyName("y")] float Y);

public readonly record struct Size2Dto(
    [property: JsonPropertyName("width")] float Width,
    [property: JsonPropertyName("height")] float Height);

/// <summary>
/// Four corner points of an entity or collision box in Barotrauma Y-up coordinates,
/// ordered clockwise from top-left (matching Barotrauma.Quad2D.A/B/C/D).
/// </summary>
public readonly record struct Corners4Dto(
    [property: JsonPropertyName("topLeft")] Point2Dto TopLeft,
    [property: JsonPropertyName("topRight")] Point2Dto TopRight,
    [property: JsonPropertyName("bottomRight")] Point2Dto BottomRight,
    [property: JsonPropertyName("bottomLeft")] Point2Dto BottomLeft);

public readonly record struct RectDto(
    [property: JsonPropertyName("x")] int X,
    [property: JsonPropertyName("y")] int Y,
    [property: JsonPropertyName("width")] int Width,
    [property: JsonPropertyName("height")] int Height);

public readonly record struct BoundsDto(
    [property: JsonPropertyName("minX")] float MinX,
    [property: JsonPropertyName("maxX")] float MaxX,
    [property: JsonPropertyName("minY")] float MinY,
    [property: JsonPropertyName("maxY")] float MaxY);

public sealed record BoundsFilter(
    float? MinX,
    float? MaxX,
    float? MinY,
    float? MaxY)
{
    public bool Contains(float x, float y)
    {
        if (MinX.HasValue && x < MinX.Value) return false;
        if (MaxX.HasValue && x > MaxX.Value) return false;
        if (MinY.HasValue && y < MinY.Value) return false;
        if (MaxY.HasValue && y > MaxY.Value) return false;
        return true;
    }
}

public readonly record struct HullBoundsEntry
{
    public ushort HullId { get; }
    public int RectX { get; }
    public int RectY { get; }
    public int RectWidth { get; }
    public int RectHeight { get; }
    public int MinX { get; }
    public int MaxX { get; }
    public int MinY { get; }
    public int MaxY { get; }
    public long Area { get; }

    public HullBoundsEntry(ushort HullId, int RectX, int RectY, int RectWidth, int RectHeight)
    {
        this.HullId = HullId;
        this.RectX = RectX;
        this.RectY = RectY;
        this.RectWidth = RectWidth;
        this.RectHeight = RectHeight;
        MinX = Math.Min(RectX, RectX + RectWidth);
        MaxX = Math.Max(RectX, RectX + RectWidth);
        MinY = Math.Min(RectY, RectY - RectHeight);
        MaxY = Math.Max(RectY, RectY - RectHeight);
        Area = (long)Math.Max(0, RectWidth) * Math.Max(0, RectHeight);
    }

    public bool Contains(float px, float py) =>
        px >= MinX && px <= MaxX && py >= MinY && py <= MaxY;
}

/// <summary>
/// Pure geometry helpers for Barotrauma's world coordinate system (X right, Y up; Rectangle.Y is the top edge).
/// </summary>
public static class BaroGeometry
{
    public const string CoordinateSystemDescription =
        "Barotrauma world coordinates (X right, Y up; rect.y is top edge)";

    public static BoundsDto FromBaroRect(int x, int y, int width, int height)
    {
        var minX = Math.Min(x, x + width);
        var maxX = Math.Max(x, x + width);
        var minY = Math.Min(y, y - height);
        var maxY = Math.Max(y, y - height);
        return new BoundsDto(minX, maxX, minY, maxY);
    }

    public static BoundsDto FromBaroRect(RectDto rect) =>
        FromBaroRect(rect.X, rect.Y, rect.Width, rect.Height);

    public static Point2Dto CenterFromBaroRect(int x, int y, int width, int height) =>
        new(x + width * 0.5f, y - height * 0.5f);

    public static Point2Dto CenterFromBaroRect(RectDto rect) =>
        CenterFromBaroRect(rect.X, rect.Y, rect.Width, rect.Height);

    /// <summary>
    /// Converts a Barotrauma Y-up rectangle (X = left, Y = top) into 4 axis-aligned corner points.
    /// </summary>
    public static Corners4Dto CornersFromBaroRect(int x, int y, int width, int height)
    {
        var b = FromBaroRect(x, y, width, height);
        return new Corners4Dto(
            TopLeft: new Point2Dto(b.MinX, b.MaxY),
            TopRight: new Point2Dto(b.MaxX, b.MaxY),
            BottomRight: new Point2Dto(b.MaxX, b.MinY),
            BottomLeft: new Point2Dto(b.MinX, b.MinY));
    }

    /// <summary>
    /// Computes 4 corner points for a box centered at (centerX, centerY) with given width, height,
    /// and clockwise Barotrauma rotation in degrees (matching Quad2D.FromSubmarineRectangle.Rotated(-rotRad)).
    /// </summary>
    public static Corners4Dto ComputeRotatedCorners(
        float centerX,
        float centerY,
        float width,
        float height,
        float rotationDegrees = 0f,
        bool invertRotationSign = false)
    {
        var halfW = Math.Abs(width) * 0.5f;
        var halfH = Math.Abs(height) * 0.5f;

        if (MathF.Abs(rotationDegrees) < 1e-5f)
        {
            return new Corners4Dto(
                TopLeft: new Point2Dto(centerX - halfW, centerY + halfH),
                TopRight: new Point2Dto(centerX + halfW, centerY + halfH),
                BottomRight: new Point2Dto(centerX + halfW, centerY - halfH),
                BottomLeft: new Point2Dto(centerX - halfW, centerY - halfH));
        }

        var rad = rotationDegrees * (MathF.PI / 180f);
        var mathAngle = invertRotationSign ? rad : -rad;
        var cos = MathF.Cos(mathAngle);
        var sin = MathF.Sin(mathAngle);

        Point2Dto Rotate(float lx, float ly) => new(
            RoundZero(centerX + lx * cos - ly * sin),
            RoundZero(centerY + lx * sin + ly * cos));

        return new Corners4Dto(
            TopLeft: Rotate(-halfW, halfH),
            TopRight: Rotate(halfW, halfH),
            BottomRight: Rotate(halfW, -halfH),
            BottomLeft: Rotate(-halfW, -halfH));
    }

    /// <summary>
    /// Converts a center position + width/height into a Barotrauma Y-up Rectangle (X = left, Y = top).
    /// </summary>
    public static RectDto BaroRectFromCenterAndSize(float centerX, float centerY, float width, float height)
    {
        var w = Math.Max(1, (int)MathF.Round(MathF.Abs(width)));
        var h = Math.Max(1, (int)MathF.Round(MathF.Abs(height)));
        var x = (int)MathF.Round(centerX - w * 0.5f);
        var y = (int)MathF.Round(centerY + h * 0.5f);
        return new RectDto(x, y, w, h);
    }

    /// <summary>
    /// Converts world bounds (minX, maxX, minY, maxY) in Y-up space into a Barotrauma Rectangle (X = left, Y = top).
    /// </summary>
    public static RectDto BaroRectFromBounds(float minX, float maxX, float minY, float maxY)
    {
        var left = MathF.Min(minX, maxX);
        var right = MathF.Max(minX, maxX);
        var bottom = MathF.Min(minY, maxY);
        var top = MathF.Max(minY, maxY);

        var x = (int)MathF.Round(left);
        var y = (int)MathF.Round(top);
        var w = Math.Max(1, (int)MathF.Round(right - left));
        var h = Math.Max(1, (int)MathF.Round(top - bottom));
        return new RectDto(x, y, w, h);
    }

    public static BoundsDto BoundsFromCorners(Corners4Dto corners)
    {
        var minX = MathF.Min(MathF.Min(corners.TopLeft.X, corners.TopRight.X), MathF.Min(corners.BottomRight.X, corners.BottomLeft.X));
        var maxX = MathF.Max(MathF.Max(corners.TopLeft.X, corners.TopRight.X), MathF.Max(corners.BottomRight.X, corners.BottomLeft.X));
        var minY = MathF.Min(MathF.Min(corners.TopLeft.Y, corners.TopRight.Y), MathF.Min(corners.BottomRight.Y, corners.BottomLeft.Y));
        var maxY = MathF.Max(MathF.Max(corners.TopLeft.Y, corners.TopRight.Y), MathF.Max(corners.BottomRight.Y, corners.BottomLeft.Y));
        return new BoundsDto(minX, maxX, minY, maxY);
    }

    public static bool ContainsPoint(int rectX, int rectY, int rectWidth, int rectHeight, float px, float py)
    {
        var minX = Math.Min(rectX, rectX + rectWidth);
        var maxX = Math.Max(rectX, rectX + rectWidth);
        var minY = Math.Min(rectY, rectY - rectHeight);
        var maxY = Math.Max(rectY, rectY - rectHeight);
        return px >= minX && px <= maxX && py >= minY && py <= maxY;
    }

    public static BoundsDto MergeBounds(IReadOnlyList<BoundsDto> boundsList)
    {
        if (boundsList.Count == 0)
        {
            return new BoundsDto(0, 0, 0, 0);
        }

        var first = boundsList[0];
        var minX = first.MinX;
        var maxX = first.MaxX;
        var minY = first.MinY;
        var maxY = first.MaxY;

        for (var i = 1; i < boundsList.Count; i++)
        {
            var b = boundsList[i];
            if (b.MinX < minX) minX = b.MinX;
            if (b.MaxX > maxX) maxX = b.MaxX;
            if (b.MinY < minY) minY = b.MinY;
            if (b.MaxY > maxY) maxY = b.MaxY;
        }

        return new BoundsDto(minX, maxX, minY, maxY);
    }

    public static BoundsDto MergeBounds(IEnumerable<BoundsDto> boundsList)
    {
        if (boundsList is IReadOnlyList<BoundsDto> list)
        {
            return MergeBounds(list);
        }

        var any = false;
        var minX = float.PositiveInfinity;
        var maxX = float.NegativeInfinity;
        var minY = float.PositiveInfinity;
        var maxY = float.NegativeInfinity;

        foreach (var b in boundsList)
        {
            any = true;
            if (b.MinX < minX) minX = b.MinX;
            if (b.MaxX > maxX) maxX = b.MaxX;
            if (b.MinY < minY) minY = b.MinY;
            if (b.MaxY > maxY) maxY = b.MaxY;
        }

        return any ? new BoundsDto(minX, maxX, minY, maxY) : new BoundsDto(0, 0, 0, 0);
    }

    /// <summary>
    /// Determines which hull contains the given world position.
    /// Prefers geometric containment (smallest area hull on overlap, lowest ID on tie),
    /// and falls back to <paramref name="fallbackHullId"/> if no hull rectangle contains the point.
    /// </summary>
    public static ushort? FindContainingHullId(
        float px,
        float py,
        IReadOnlyList<HullBoundsEntry> hulls,
        ushort? fallbackHullId = null)
    {
        HullBoundsEntry? best = null;

        for (var i = 0; i < hulls.Count; i++)
        {
            var h = hulls[i];
            if (!h.Contains(px, py))
            {
                continue;
            }

            if (best is null ||
                h.Area < best.Value.Area ||
                (h.Area == best.Value.Area && h.HullId < best.Value.HullId))
            {
                best = h;
            }
        }

        return best?.HullId ?? fallbackHullId;
    }

    private static float RoundZero(float v) => MathF.Abs(v) < 1e-4f ? 0f : v;
}
