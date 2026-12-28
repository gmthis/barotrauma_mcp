using System.Globalization;
using System.Text.Json.Serialization;

namespace BarotraumaMcp.Core.Submarine;

public sealed record CoordinateSystemInfoDto(
    [property: JsonPropertyName("effectiveSpace")] string EffectiveSpace,
    [property: JsonPropertyName("defaultMapped")] bool DefaultMapped,
    [property: JsonPropertyName("origin")] Point2Dto Origin,
    [property: JsonPropertyName("hiddenSubPosition")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    Point2Dto? HiddenSubPosition);

/// <summary>
/// Centralized bidirectional coordinate-space mapper between Barotrauma's native world coordinates
/// (where Submarine Editor entities live around Submarine.HiddenSubPosition, default (50000, 15000))
/// and origin-mapped coordinates (where (0, 0) corresponds to the configured origin).
/// All MCP tools must delegate coordinate transformations to this class rather than offsetting inline.
/// </summary>
public sealed class CoordinateMapper
{
    public const float DefaultOriginX = 50000f;
    public const float DefaultOriginY = 15000f;

    public const string SpaceDefault = "default";
    public const string SpaceMapped = "mapped";
    public const string SpaceNative = "native";

    public static readonly string[] AllowedSpaces = [SpaceDefault, SpaceMapped, SpaceNative];

    public bool IsMapped { get; }
    public bool DefaultMapped { get; }
    public Point2Dto ConfiguredOrigin { get; }
    public string EffectiveSpace => IsMapped ? SpaceMapped : SpaceNative;

    private readonly float _offsetX;
    private readonly float _offsetY;
    private readonly int _intOffsetX;
    private readonly int _intOffsetY;

    private CoordinateMapper(bool isMapped, bool defaultMapped, float originX, float originY)
    {
        var safeX = float.IsFinite(originX) ? originX : DefaultOriginX;
        var safeY = float.IsFinite(originY) ? originY : DefaultOriginY;

        IsMapped = isMapped;
        DefaultMapped = defaultMapped;
        ConfiguredOrigin = new Point2Dto(safeX, safeY);
        _offsetX = isMapped ? safeX : 0f;
        _offsetY = isMapped ? safeY : 0f;
        _intOffsetX = isMapped ? (int)MathF.Round(safeX) : 0;
        _intOffsetY = isMapped ? (int)MathF.Round(safeY) : 0;
    }

    public static CoordinateMapper Resolve(
        string? requestedSpace,
        bool configMapCoordinatesToOrigin,
        float configOriginX,
        float configOriginY)
    {
        var span = requestedSpace.AsSpan().Trim();
        var isMapped = span.Equals(SpaceMapped, StringComparison.OrdinalIgnoreCase)
            ? true
            : span.Equals(SpaceNative, StringComparison.OrdinalIgnoreCase)
                ? false
                : configMapCoordinatesToOrigin;

        return new CoordinateMapper(isMapped, configMapCoordinatesToOrigin, configOriginX, configOriginY);
    }

    public Point2Dto ToNativePoint(Point2Dto point) =>
        IsMapped ? new Point2Dto(point.X + _offsetX, point.Y + _offsetY) : point;

    public Point2Dto FromNativePoint(Point2Dto point) =>
        IsMapped ? new Point2Dto(point.X - _offsetX, point.Y - _offsetY) : point;

    public BoundsDto ToNativeBounds(BoundsDto bounds) =>
        IsMapped
            ? new BoundsDto(
                bounds.MinX + _offsetX,
                bounds.MaxX + _offsetX,
                bounds.MinY + _offsetY,
                bounds.MaxY + _offsetY)
            : bounds;

    public BoundsDto FromNativeBounds(BoundsDto bounds) =>
        IsMapped
            ? new BoundsDto(
                bounds.MinX - _offsetX,
                bounds.MaxX - _offsetX,
                bounds.MinY - _offsetY,
                bounds.MaxY - _offsetY)
            : bounds;

    public BoundsFilter? ToNativeBoundsFilter(BoundsFilter? filter)
    {
        if (filter is null || !IsMapped)
        {
            return filter;
        }

        return new BoundsFilter(
            MinX: filter.MinX.HasValue ? filter.MinX.Value + _offsetX : null,
            MaxX: filter.MaxX.HasValue ? filter.MaxX.Value + _offsetX : null,
            MinY: filter.MinY.HasValue ? filter.MinY.Value + _offsetY : null,
            MaxY: filter.MaxY.HasValue ? filter.MaxY.Value + _offsetY : null);
    }

    /// <summary>
    /// Converts a Barotrauma Y-up rectangle (X = left, Y = top) to native world space.
    /// Width and Height are never modified.
    /// </summary>
    public RectDto ToNativeRect(RectDto rect) =>
        IsMapped
            ? new RectDto(rect.X + _intOffsetX, rect.Y + _intOffsetY, rect.Width, rect.Height)
            : rect;

    /// <summary>
    /// Converts a native Barotrauma Y-up rectangle (X = left, Y = top) to the active output space.
    /// Width and Height are never modified.
    /// </summary>
    public RectDto FromNativeRect(RectDto rect) =>
        IsMapped
            ? new RectDto(rect.X - _intOffsetX, rect.Y - _intOffsetY, rect.Width, rect.Height)
            : rect;

    public Corners4Dto FromNativeCorners(Corners4Dto corners) =>
        IsMapped
            ? new Corners4Dto(
                TopLeft: FromNativePoint(corners.TopLeft),
                TopRight: FromNativePoint(corners.TopRight),
                BottomRight: FromNativePoint(corners.BottomRight),
                BottomLeft: FromNativePoint(corners.BottomLeft))
            : corners;

    /// <summary>
    /// Converts a Barotrauma Wire.Nodes point (stored relative to Submarine.HiddenSubPosition)
    /// into the active output coordinate space using native world space as the bridge:
    ///   native = wireLocal + hiddenSubPosition
    ///   output = FromNativePoint(native)
    /// </summary>
    public Point2Dto FromWireLocal(Point2Dto wireLocal, Point2Dto hiddenSubPosition)
    {
        var native = new Point2Dto(wireLocal.X + hiddenSubPosition.X, wireLocal.Y + hiddenSubPosition.Y);
        return FromNativePoint(native);
    }

    public IReadOnlyList<Point2Dto> FromWireLocalList(IReadOnlyList<Point2Dto> wireLocalNodes, Point2Dto hiddenSubPosition)
    {
        if (wireLocalNodes.Count == 0)
        {
            return Array.Empty<Point2Dto>();
        }

        var result = new Point2Dto[wireLocalNodes.Count];
        for (var i = 0; i < wireLocalNodes.Count; i++)
        {
            result[i] = FromWireLocal(wireLocalNodes[i], hiddenSubPosition);
        }
        return result;
    }

    /// <summary>
    /// Converts a point in the active input coordinate space (mapped or native) into Barotrauma's
    /// wire-local space (relative to Submarine.HiddenSubPosition):
    ///   native = ToNativePoint(point)
    ///   wireLocal = native - hiddenSubPosition
    /// </summary>
    public Point2Dto ToWireLocalFromInputSpace(Point2Dto inputPoint, Point2Dto hiddenSubPosition)
    {
        var native = ToNativePoint(inputPoint);
        return WireRouting.ToWireLocal(native, hiddenSubPosition);
    }

    /// <summary>
    /// Normalizes custom wire nodes into Barotrauma wire-local coordinates (relative to HiddenSubPosition):
    /// - "wire_local": always raw Barotrauma wire-local (relative to HiddenSubPosition), unchanged.
    /// - "item": interpreted in the active coordinateSpace (consistent with sub_query_items / sub_get_wiring_graph
    ///   item.position) and bridged via native world coordinates into wire-local.
    /// - "auto": compares nodes[0] against the reference item's position in the active coordinateSpace vs
    ///   its wire-local position so custom origins are never misclassified as wire_local.
    /// </summary>
    public IReadOnlyList<Point2Dto> NormalizeCustomWireNodesToWireLocal(
        IReadOnlyList<Point2Dto> nodes,
        Point2Dto hiddenSubPosition,
        string? nodeSpace,
        Point2Dto? referenceItemNativePos)
    {
        if (nodes.Count == 0)
        {
            return nodes;
        }

        var modeSpan = nodeSpace.AsSpan().Trim();
        if (modeSpan.Equals("wire_local", StringComparison.OrdinalIgnoreCase))
        {
            return nodes;
        }

        bool treatAsCurrentCoordinateSpace;
        if (modeSpan.Equals("item", StringComparison.OrdinalIgnoreCase))
        {
            treatAsCurrentCoordinateSpace = true;
        }
        else
        {
            // mode == "auto"
            if (referenceItemNativePos.HasValue)
            {
                var refInCurrentSpace = FromNativePoint(referenceItemNativePos.Value);
                var refInWireLocal = WireRouting.ToWireLocal(referenceItemNativePos.Value, hiddenSubPosition);
                var distCurrentSq = DistSq(nodes[0], refInCurrentSpace);
                var distWireLocalSq = DistSq(nodes[0], refInWireLocal);
                treatAsCurrentCoordinateSpace = distCurrentSq <= distWireLocalSq;
            }
            else
            {
                // No connected reference endpoint (e.g. dangling wire): in mapped mode default to current space;
                // in native mode preserve historical wire_local fallback.
                treatAsCurrentCoordinateSpace = IsMapped;
            }
        }

        if (!treatAsCurrentCoordinateSpace)
        {
            return nodes;
        }

        // Convert from active coordinateSpace -> native -> wire_local in one addition
        var deltaX = _offsetX - hiddenSubPosition.X;
        var deltaY = _offsetY - hiddenSubPosition.Y;
        if (MathF.Abs(deltaX) < 1e-4f && MathF.Abs(deltaY) < 1e-4f)
        {
            return nodes;
        }

        var converted = new Point2Dto[nodes.Count];
        for (var i = 0; i < nodes.Count; i++)
        {
            var pt = nodes[i];
            converted[i] = new Point2Dto(pt.X + deltaX, pt.Y + deltaY);
        }
        return converted;
    }

    public CoordinateSystemInfoDto CreateMetadata(Point2Dto? hiddenSubPosition = null) =>
        new(
            EffectiveSpace: EffectiveSpace,
            DefaultMapped: DefaultMapped,
            Origin: ConfiguredOrigin,
            HiddenSubPosition: hiddenSubPosition);

    public string DescribeCoordinateSystem()
    {
        if (!IsMapped)
        {
            return "Barotrauma native world coordinates (X right, Y up; rect.y is top edge)";
        }

        var ox = ConfiguredOrigin.X.ToString("0.##", CultureInfo.InvariantCulture);
        var oy = ConfiguredOrigin.Y.ToString("0.##", CultureInfo.InvariantCulture);
        return $"Origin-mapped coordinates (X right, Y up; rect.y is top edge; (0,0) maps to native ({ox}, {oy}))";
    }

    private static float DistSq(Point2Dto a, Point2Dto b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return dx * dx + dy * dy;
    }
}
