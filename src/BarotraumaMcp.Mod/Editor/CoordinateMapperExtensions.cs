using Barotrauma;
using BarotraumaMcp.Core.Submarine;
using BarotraumaMcp.Mod.Config;
using Microsoft.Xna.Framework;

namespace BarotraumaMcp.Mod.Editor;

/// <summary>
/// XNA / Barotrauma bridge helpers for <see cref="CoordinateMapper"/>.
/// Keeps all MCP tools free of inline coordinate arithmetic.
/// </summary>
public static class CoordinateMapperExtensions
{
    public static CoordinateMapper FromConfig(ModRuntimeConfig config, string? requestedSpace)
    {
        ArgumentNullException.ThrowIfNull(config);
        return CoordinateMapper.Resolve(
            requestedSpace,
            config.MapCoordinatesToOrigin,
            config.CoordinateOriginX,
            config.CoordinateOriginY);
    }

    public static Vector2 ToNativeVector2(this CoordinateMapper mapper, Vector2 point)
    {
        var dto = mapper.ToNativePoint(new Point2Dto(point.X, point.Y));
        return new Vector2(dto.X, dto.Y);
    }

    public static Vector2 FromNativeVector2(this CoordinateMapper mapper, Vector2 point)
    {
        var dto = mapper.FromNativePoint(new Point2Dto(point.X, point.Y));
        return new Vector2(dto.X, dto.Y);
    }

    public static Point2Dto FromNativePoint(this CoordinateMapper mapper, Vector2 point) =>
        mapper.FromNativePoint(new Point2Dto(point.X, point.Y));

    public static Rectangle ToNativeXnaRect(this CoordinateMapper mapper, Rectangle rect)
    {
        var dto = mapper.ToNativeRect(new RectDto(rect.X, rect.Y, rect.Width, rect.Height));
        return new Rectangle(dto.X, dto.Y, dto.Width, dto.Height);
    }

    public static Rectangle FromNativeXnaRect(this CoordinateMapper mapper, Rectangle rect)
    {
        var dto = mapper.FromNativeRect(new RectDto(rect.X, rect.Y, rect.Width, rect.Height));
        return new Rectangle(dto.X, dto.Y, dto.Width, dto.Height);
    }

    public static RectDto FromNativeRect(this CoordinateMapper mapper, Rectangle rect) =>
        mapper.FromNativeRect(new RectDto(rect.X, rect.Y, rect.Width, rect.Height));

    public static BoundsDto FromNativeBounds(this CoordinateMapper mapper, Rectangle rect) =>
        mapper.FromNativeBounds(SubEditorContext.ToBoundsDto(rect));

    public static Point2Dto FromNativeCenter(this CoordinateMapper mapper, Rectangle rect) =>
        mapper.FromNativePoint(SubEditorContext.ToCenterDto(rect));

    /// <summary>
    /// Converts a Barotrauma Item SerializableProperty value if it is an absolute world coordinate
    /// ('Position' or 'Rect' on an Item) into the active output space before formatting.
    /// </summary>
    public static object? FormatItemPropertyValue(
        this CoordinateMapper mapper,
        object owner,
        string propertyName,
        object? rawValue)
    {
        if (owner is Item && rawValue is not null)
        {
            if (rawValue is Rectangle rect && string.Equals(propertyName, "Rect", StringComparison.OrdinalIgnoreCase))
            {
                return SubEditorContext.FormatPropertyValue(mapper.FromNativeXnaRect(rect));
            }
            if (rawValue is Vector2 vec && string.Equals(propertyName, "Position", StringComparison.OrdinalIgnoreCase))
            {
                return SubEditorContext.FormatPropertyValue(mapper.FromNativeVector2(vec));
            }
        }

        return SubEditorContext.FormatPropertyValue(rawValue);
    }
}
