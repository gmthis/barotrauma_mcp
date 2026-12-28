using System.Globalization;

namespace BarotraumaMcp.Core.Submarine;

/// <summary>
/// Pure-logic sizing, scale clamping, centering, and ResizeHorizontal/ResizeVertical validation
/// for Item spawning (e.g., resizable items such as ladders or ducts).
/// Mirrors Barotrauma 1.15's Item(Rectangle, ItemPrefab, Submarine) constructor and Item.Scale setter.
/// </summary>
public static class ItemSpawnGeometryHelper
{
    public const int NonResizableAxisTolerancePx = StructureGeometryHelper.NonResizableAxisTolerancePx;

    public readonly record struct ItemPrefabMetrics(
        string PrefabId,
        float SizeX,
        float SizeY,
        float DefaultScale,
        float MinScale,
        float MaxScale,
        bool ResizeHorizontal,
        bool ResizeVertical)
    {
        public float EffectiveDefaultScale => DefaultScale > 0f ? DefaultScale : 1f;

        public float ClampScale(float scale)
        {
            var min = MinScale > 0f ? MinScale : 0.05f;
            var max = MaxScale >= min ? MaxScale : MathF.Max(min, 10.0f);
            return Math.Clamp(scale, min, max);
        }

        public (int Width, int Height) GetDefaultRectSize()
        {
            var scale = EffectiveDefaultScale;
            var scaledW = SizeX > 0f ? SizeX * scale : 16f;
            var scaledH = SizeY > 0f ? SizeY * scale : 16f;
            return (Math.Max(1, (int)scaledW), Math.Max(1, (int)scaledH));
        }
    }

    public sealed record ItemSpawnPlan(
        bool UseRectConstructor,
        RectDto InitialRect,
        RectDto ExpectedFinalRect,
        Point2Dto TargetCenter,
        float EffectiveScale,
        bool NeedsScaleAssignment,
        bool ForceFinalRectAfterScale);

    /// <summary>
    /// Plans an Item spawn with optional width/height and scale, validating against
    /// ResizeHorizontal / ResizeVertical unless <paramref name="allowNonResizableOverride"/> is true.
    /// </summary>
    public static bool TryPlanSpawn(
        ItemPrefabMetrics prefab,
        Point2Dto position,
        float? requestedWidth,
        float? requestedHeight,
        float? requestedScale,
        bool allowNonResizableOverride,
        out ItemSpawnPlan? plan,
        out string? error)
    {
        plan = null;
        error = null;

        var (defaultW, defaultH) = prefab.GetDefaultRectSize();
        var prefabScale = prefab.EffectiveDefaultScale;
        var effectiveScale = requestedScale.HasValue ? prefab.ClampScale(requestedScale.Value) : prefabScale;
        var needsScaleAssignment = requestedScale.HasValue && MathF.Abs(effectiveScale - prefabScale) > 1e-6f;

        var scaleFactor = effectiveScale / prefabScale;
        var expectedNonResizableW = needsScaleAssignment
            ? Math.Max(1, (int)(defaultW * scaleFactor))
            : defaultW;
        var expectedNonResizableH = needsScaleAssignment
            ? Math.Max(1, (int)(defaultH * scaleFactor))
            : defaultH;

        int? reqW = null;
        if (requestedWidth.HasValue)
        {
            var w = (int)MathF.Round(requestedWidth.Value);
            if (w < 1)
            {
                error = $"Requested width must be at least 1 pixel (got {requestedWidth.Value}).";
                return false;
            }
            reqW = w;
        }

        int? reqH = null;
        if (requestedHeight.HasValue)
        {
            var h = (int)MathF.Round(requestedHeight.Value);
            if (h < 1)
            {
                error = $"Requested height must be at least 1 pixel (got {requestedHeight.Value}).";
                return false;
            }
            reqH = h;
        }

        if (!allowNonResizableOverride)
        {
            var widthViolation = reqW.HasValue &&
                                 !prefab.ResizeHorizontal &&
                                 Math.Abs(reqW.Value - expectedNonResizableW) > NonResizableAxisTolerancePx;
            var heightViolation = reqH.HasValue &&
                                  !prefab.ResizeVertical &&
                                  Math.Abs(reqH.Value - expectedNonResizableH) > NonResizableAxisTolerancePx;

            if (widthViolation || heightViolation)
            {
                var scaleText = effectiveScale.ToString("0.###", CultureInfo.InvariantCulture);
                if (widthViolation && heightViolation)
                {
                    error =
                        $"ItemPrefab '{prefab.PrefabId}' does not support independent horizontal or vertical resizing " +
                        $"(resizeHorizontal=false, resizeVertical=false; expected ~{expectedNonResizableW}x{expectedNonResizableH} at scale {scaleText}, got {reqW!.Value}x{reqH!.Value}). " +
                        "Use the 'scale' parameter for uniform scaling, or set allowNonResizableOverride=true to force.";
                }
                else if (widthViolation)
                {
                    error =
                        $"ItemPrefab '{prefab.PrefabId}' does not support independent horizontal resizing " +
                        $"(resizeHorizontal=false, resizeVertical={prefab.ResizeVertical.ToString().ToLowerInvariant()}; expected width ~{expectedNonResizableW} at scale {scaleText}, got {reqW!.Value}). " +
                        "Use the 'scale' parameter or resize only along allowed axes, or set allowNonResizableOverride=true to force.";
                }
                else
                {
                    error =
                        $"ItemPrefab '{prefab.PrefabId}' does not support independent vertical resizing " +
                        $"(resizeHorizontal={prefab.ResizeHorizontal.ToString().ToLowerInvariant()}, resizeVertical=false; expected height ~{expectedNonResizableH} at scale {scaleText}, got {reqH!.Value}). " +
                        "Use the 'scale' parameter or resize only along allowed axes, or set allowNonResizableOverride=true to force.";
                }

                return false;
            }
        }

        var useRectConstructor = reqW.HasValue || reqH.HasValue;

        // Initial rect passed to `new Item(initialRect, prefab, sub)` sets Item.defaultRect.
        // Non-resizable axes MUST keep prefab default size so Item.Scale scales cleanly without compounding.
        var initialW = reqW.HasValue && prefab.ResizeHorizontal ? reqW.Value : defaultW;
        var initialH = reqH.HasValue && prefab.ResizeVertical ? reqH.Value : defaultH;

        var finalW = reqW.HasValue && (prefab.ResizeHorizontal || allowNonResizableOverride)
            ? reqW.Value
            : expectedNonResizableW;
        var finalH = reqH.HasValue && (prefab.ResizeVertical || allowNonResizableOverride)
            ? reqH.Value
            : expectedNonResizableH;

        var initialRect = StructureGeometryHelper.CenterRectAt(position, initialW, initialH);
        var expectedFinalRect = StructureGeometryHelper.CenterRectAt(position, finalW, finalH);

        var forceFinalRectAfterScale =
            allowNonResizableOverride &&
            ((reqW.HasValue && !prefab.ResizeHorizontal && finalW != expectedNonResizableW) ||
             (reqH.HasValue && !prefab.ResizeVertical && finalH != expectedNonResizableH));

        plan = new ItemSpawnPlan(
            UseRectConstructor: useRectConstructor,
            InitialRect: initialRect,
            ExpectedFinalRect: expectedFinalRect,
            TargetCenter: position,
            EffectiveScale: effectiveScale,
            NeedsScaleAssignment: needsScaleAssignment,
            ForceFinalRectAfterScale: forceFinalRectAfterScale);
        return true;
    }
}
