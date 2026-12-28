using System.Globalization;

namespace BarotraumaMcp.Core.Submarine;

/// <summary>
/// Pure-logic geometry, scale, centering, and ResizeHorizontal/ResizeVertical validation helpers
/// for Barotrauma Structure spawning and editing. Mirrors Barotrauma 1.15's Structure constructor
/// and Structure.Scale setter semantics so dryRun previews and offline tests match runtime behavior.
/// </summary>
public static class StructureGeometryHelper
{
    public const float MinNativeScale = 0.1f;
    public const float MaxNativeScale = 10.0f;
    public const int NonResizableAxisTolerancePx = 2;

    /// <summary>
    /// Snapshot of a StructurePrefab's sizing and resizability capabilities.
    /// </summary>
    public readonly record struct PrefabMetrics(
        string PrefabId,
        float SizeX,
        float SizeY,
        float ScaledSizeX,
        float ScaledSizeY,
        float DefaultScale,
        bool ResizeHorizontal,
        bool ResizeVertical)
    {
        public float EffectiveDefaultScale => DefaultScale > 0f ? DefaultScale : 1f;

        /// <summary>
        /// Integer default dimensions matching Barotrauma's StructurePrefab.UpdatePlacing / Submarine.AbsRect
        /// (which truncates ScaledSize to int when initializing Structure.defaultRect).
        /// </summary>
        public (int Width, int Height) GetDefaultRectSize()
        {
            var scale = EffectiveDefaultScale;
            var scaledW = ScaledSizeX > 0f ? ScaledSizeX : (SizeX > 0f ? SizeX * scale : 16f);
            var scaledH = ScaledSizeY > 0f ? ScaledSizeY : (SizeY > 0f ? SizeY * scale : 16f);
            return (Math.Max(1, (int)scaledW), Math.Max(1, (int)scaledH));
        }
    }

    public sealed record SpawnPlan(
        RectDto InitialRect,
        RectDto ExpectedFinalRect,
        Point2Dto TargetCenter,
        float EffectiveScale,
        bool NeedsScaleAssignment,
        bool ForceFinalRectAfterScale);

    public sealed record EditPlan(
        RectDto NormalizedDefaultRect,
        bool NeedsDefaultRectRepair,
        RectDto ExpectedFinalRect,
        Point2Dto TargetCenter,
        float EffectiveScale,
        bool NeedsScaleAssignment,
        bool ForceNonResizableRectSync,
        bool HasExplicitSize,
        int? RequestedWidth,
        int? RequestedHeight);

    public static float ClampNativeScale(float scale) =>
        Math.Clamp(scale, MinNativeScale, MaxNativeScale);

    /// <summary>
    /// Computes the exact integer width/height Barotrauma's Structure.Scale setter produces for a non-resizable axis:
    /// Math.Max((int)(defaultAxisLength * (clampedScale / prefabDefaultScale)), 1).
    /// </summary>
    public static int ComputeNativeScaledAxis(int defaultAxisLength, float targetScale, float prefabDefaultScale)
    {
        var baseScale = prefabDefaultScale > 0f ? prefabDefaultScale : 1f;
        var clamped = ClampNativeScale(targetScale);
        if (MathF.Abs(clamped - baseScale) <= 1e-6f)
        {
            return Math.Max(1, defaultAxisLength);
        }

        var scaleFactor = clamped / baseScale;
        return Math.Max(1, (int)(defaultAxisLength * scaleFactor));
    }

    /// <summary>
    /// Computes the centered Barotrauma Y-up rectangle for a given center and exact integer dimensions.
    /// </summary>
    public static RectDto CenterRectAt(Point2Dto center, int width, int height)
    {
        var w = Math.Max(1, width);
        var h = Math.Max(1, height);
        var x = (int)MathF.Round(center.X - w * 0.5f);
        var y = (int)MathF.Round(center.Y + h * 0.5f);
        return new RectDto(x, y, w, h);
    }

    /// <summary>
    /// Computes the integer translation delta (dx, dy) required to recenter <paramref name="currentRect"/>
    /// onto <paramref name="targetCenter"/> without changing its width or height.
    /// </summary>
    public static (int Dx, int Dy) ComputeRecenterDelta(RectDto currentRect, Point2Dto targetCenter)
    {
        var centered = CenterRectAt(targetCenter, currentRect.Width, currentRect.Height);
        return (centered.X - currentRect.X, centered.Y - currentRect.Y);
    }

    /// <summary>
    /// Validates whether requested explicit width/height violate a prefab's ResizeHorizontal / ResizeVertical constraints.
    /// Allows up to <see cref="NonResizableAxisTolerancePx"/> (2px) of rounding tolerance.
    /// </summary>
    public static bool ValidateResizableAxes(
        PrefabMetrics prefab,
        int requestedWidth,
        int requestedHeight,
        int expectedNonResizableWidth,
        int expectedNonResizableHeight,
        float effectiveScale,
        bool allowNonResizableOverride,
        out string? error)
    {
        error = null;
        if (allowNonResizableOverride)
        {
            return true;
        }

        var widthViolation = !prefab.ResizeHorizontal &&
                             Math.Abs(requestedWidth - expectedNonResizableWidth) > NonResizableAxisTolerancePx;
        var heightViolation = !prefab.ResizeVertical &&
                              Math.Abs(requestedHeight - expectedNonResizableHeight) > NonResizableAxisTolerancePx;

        if (!widthViolation && !heightViolation)
        {
            return true;
        }

        var scaleText = effectiveScale.ToString("0.###", CultureInfo.InvariantCulture);
        if (widthViolation && heightViolation)
        {
            error =
                $"StructurePrefab '{prefab.PrefabId}' does not support independent horizontal or vertical resizing " +
                $"(resizeHorizontal=false, resizeVertical=false; expected ~{expectedNonResizableWidth}x{expectedNonResizableHeight} at scale {scaleText}, got {requestedWidth}x{requestedHeight}). " +
                "Use the 'scale' parameter for uniform scaling, or set allowNonResizableOverride=true to force.";
        }
        else if (widthViolation)
        {
            error =
                $"StructurePrefab '{prefab.PrefabId}' does not support independent horizontal resizing " +
                $"(resizeHorizontal=false; expected width ~{expectedNonResizableWidth} at scale {scaleText}, got {requestedWidth}). " +
                "Use the 'scale' parameter for uniform scaling, or set allowNonResizableOverride=true to force.";
        }
        else
        {
            error =
                $"StructurePrefab '{prefab.PrefabId}' does not support independent vertical resizing " +
                $"(resizeVertical=false; expected height ~{expectedNonResizableHeight} at scale {scaleText}, got {requestedHeight}). " +
                "Use the 'scale' parameter for uniform scaling, or set allowNonResizableOverride=true to force.";
        }

        return false;
    }

    /// <summary>
    /// Plans a Structure spawn so that:
    /// 1) Non-resizable axes are initialized with the prefab's default ScaledSize so Structure.defaultRect is clean
    ///    and Structure.Scale does not double-scale;
    /// 2) Non-resizable axis resize attempts (> 2px delta) are rejected unless allowNonResizableOverride is true;
    /// 3) Final Rect is accurately centered on the requested position/bounds/rect.
    /// </summary>
    public static bool TryPlanSpawn(
        PrefabMetrics prefab,
        Point2Dto? position,
        Size2Dto? size,
        BoundsDto? bounds,
        RectDto? rect,
        float? requestedScale,
        bool allowNonResizableOverride,
        out SpawnPlan? plan,
        out string? error)
    {
        plan = null;
        error = null;

        var (defaultW, defaultH) = prefab.GetDefaultRectSize();
        var prefabScale = prefab.EffectiveDefaultScale;
        var effectiveScale = requestedScale.HasValue ? ClampNativeScale(requestedScale.Value) : prefabScale;
        var needsScaleAssignment = requestedScale.HasValue && MathF.Abs(effectiveScale - prefabScale) > 1e-6f;

        var expectedNonResizableW = needsScaleAssignment
            ? ComputeNativeScaledAxis(defaultW, effectiveScale, prefabScale)
            : defaultW;
        var expectedNonResizableH = needsScaleAssignment
            ? ComputeNativeScaledAxis(defaultH, effectiveScale, prefabScale)
            : defaultH;

        Point2Dto targetCenter;
        bool hasExplicitSize;
        int requestedW;
        int requestedH;
        RectDto? explicitExactRect = null;

        if (rect is { } r)
        {
            hasExplicitSize = true;
            requestedW = r.Width;
            requestedH = r.Height;
            targetCenter = BaroGeometry.CenterFromBaroRect(r);
            explicitExactRect = r;
        }
        else if (bounds is { } b)
        {
            var dto = BaroGeometry.BaroRectFromBounds(b.MinX, b.MaxX, b.MinY, b.MaxY);
            hasExplicitSize = true;
            requestedW = dto.Width;
            requestedH = dto.Height;
            targetCenter = BaroGeometry.CenterFromBaroRect(dto);
        }
        else if (position is { } pos)
        {
            targetCenter = pos;
            if (size is { } sz)
            {
                hasExplicitSize = true;
                requestedW = Math.Max(1, (int)MathF.Round(MathF.Abs(sz.Width)));
                requestedH = Math.Max(1, (int)MathF.Round(MathF.Abs(sz.Height)));
            }
            else
            {
                hasExplicitSize = false;
                requestedW = expectedNonResizableW;
                requestedH = expectedNonResizableH;
            }
        }
        else
        {
            error = "Missing placement geometry: specify 'position', 'bounds', or 'rect'.";
            return false;
        }

        if (requestedW < 1 || requestedH < 1)
        {
            error = $"Computed structure dimensions must be positive (got {requestedW}x{requestedH}).";
            return false;
        }

        if (hasExplicitSize && !ValidateResizableAxes(
                prefab,
                requestedW,
                requestedH,
                expectedNonResizableW,
                expectedNonResizableH,
                effectiveScale,
                allowNonResizableOverride,
                out error))
        {
            return false;
        }

        // Initial rect passed to `new Structure(initialRect, prefab, sub)` sets Structure.defaultRect.
        // Non-resizable axes MUST start at prefab default size (ScaledSize) so native Structure.Scale
        // scales from defaultRect cleanly (and Save/Load round-trips without distortion).
        var initialW = hasExplicitSize && prefab.ResizeHorizontal ? requestedW : defaultW;
        var initialH = hasExplicitSize && prefab.ResizeVertical ? requestedH : defaultH;

        var finalW = hasExplicitSize && (prefab.ResizeHorizontal || allowNonResizableOverride)
            ? requestedW
            : (prefab.ResizeHorizontal ? initialW : expectedNonResizableW);
        var finalH = hasExplicitSize && (prefab.ResizeVertical || allowNonResizableOverride)
            ? requestedH
            : (prefab.ResizeVertical ? initialH : expectedNonResizableH);

        var initialRect = explicitExactRect is { } er && er.Width == initialW && er.Height == initialH
            ? er
            : CenterRectAt(targetCenter, initialW, initialH);

        var expectedFinalRect = explicitExactRect is { } er2 && er2.Width == finalW && er2.Height == finalH
            ? er2
            : CenterRectAt(targetCenter, finalW, finalH);

        var forceFinalRectAfterScale =
            allowNonResizableOverride && hasExplicitSize &&
            ((!prefab.ResizeHorizontal && finalW != expectedNonResizableW) ||
             (!prefab.ResizeVertical && finalH != expectedNonResizableH));

        plan = new SpawnPlan(
            InitialRect: initialRect,
            ExpectedFinalRect: expectedFinalRect,
            TargetCenter: targetCenter,
            EffectiveScale: effectiveScale,
            NeedsScaleAssignment: needsScaleAssignment,
            ForceFinalRectAfterScale: forceFinalRectAfterScale);
        return true;
    }

    /// <summary>
    /// Plans an edit to an existing Structure so that:
    /// 1) Non-resizable axis resize attempts (> 2px delta) are rejected unless allowNonResizableOverride is true,
    ///    while translation-only bounds/rect edits are allowed;
    /// 2) Scaling without explicit position/bounds/rect preserves the structure's pre-edit center point;
    /// 3) Corrupted DefaultRect values on non-resizable axes are normalized before scaling to avoid double-scaling.
    /// </summary>
    public static bool TryPlanEdit(
        PrefabMetrics? prefab,
        RectDto currentRect,
        RectDto currentDefaultRect,
        float currentScale,
        Point2Dto? position,
        Size2Dto? size,
        BoundsDto? bounds,
        RectDto? rect,
        float? requestedScale,
        bool allowNonResizableOverride,
        out EditPlan? plan,
        out string? error)
    {
        plan = null;
        error = null;

        var currentCenter = BaroGeometry.CenterFromBaroRect(currentRect);
        var resizeH = prefab?.ResizeHorizontal ?? true;
        var resizeV = prefab?.ResizeVertical ?? true;
        var prefabScale = prefab?.EffectiveDefaultScale ?? 1f;
        var effectiveScale = requestedScale.HasValue ? ClampNativeScale(requestedScale.Value) : currentScale;

        // Normalize DefaultRect on non-resizable axes when scaling (unless overriding) so previously
        // corrupted structures do not compound-scale.
        var normalizedDefaultW = currentDefaultRect.Width;
        var normalizedDefaultH = currentDefaultRect.Height;
        if (prefab is { } pm && requestedScale.HasValue && !allowNonResizableOverride)
        {
            var (defW, defH) = pm.GetDefaultRectSize();
            if (!pm.ResizeHorizontal) normalizedDefaultW = defW;
            if (!pm.ResizeVertical) normalizedDefaultH = defH;
        }
        var normalizedDefaultRect = new RectDto(
            currentDefaultRect.X,
            currentDefaultRect.Y,
            Math.Max(1, normalizedDefaultW),
            Math.Max(1, normalizedDefaultH));
        var needsDefaultRectRepair =
            normalizedDefaultRect.Width != currentDefaultRect.Width ||
            normalizedDefaultRect.Height != currentDefaultRect.Height;

        var scaleChanged = requestedScale.HasValue && MathF.Abs(effectiveScale - currentScale) > 1e-6f;

        // Expected dimensions on non-resizable axes after applying scale (if requested) or keeping current scale.
        int expectedNonResizableW;
        int expectedNonResizableH;
        if (requestedScale.HasValue && prefab is not null)
        {
            expectedNonResizableW = ComputeNativeScaledAxis(normalizedDefaultRect.Width, effectiveScale, prefabScale);
            expectedNonResizableH = ComputeNativeScaledAxis(normalizedDefaultRect.Height, effectiveScale, prefabScale);
        }
        else
        {
            expectedNonResizableW = currentRect.Width;
            expectedNonResizableH = currentRect.Height;
        }

        Point2Dto targetCenter;
        bool hasExplicitSize;
        int? requestedW = null;
        int? requestedH = null;
        RectDto? explicitExactRect = null;

        if (rect is { } r)
        {
            hasExplicitSize = true;
            requestedW = r.Width;
            requestedH = r.Height;
            targetCenter = BaroGeometry.CenterFromBaroRect(r);
            explicitExactRect = r;
        }
        else if (bounds is { } b)
        {
            var dto = BaroGeometry.BaroRectFromBounds(b.MinX, b.MaxX, b.MinY, b.MaxY);
            hasExplicitSize = true;
            requestedW = dto.Width;
            requestedH = dto.Height;
            targetCenter = BaroGeometry.CenterFromBaroRect(dto);
        }
        else
        {
            targetCenter = position ?? currentCenter;
            if (size is { } sz)
            {
                hasExplicitSize = true;
                requestedW = Math.Max(1, (int)MathF.Round(MathF.Abs(sz.Width)));
                requestedH = Math.Max(1, (int)MathF.Round(MathF.Abs(sz.Height)));
            }
            else
            {
                hasExplicitSize = false;
            }
        }

        if (hasExplicitSize && (requestedW < 1 || requestedH < 1))
        {
            error = $"Computed structure dimensions must be positive (got {requestedW}x{requestedH}).";
            return false;
        }

        if (hasExplicitSize && prefab is { } pmValidate && !ValidateResizableAxes(
                pmValidate,
                requestedW!.Value,
                requestedH!.Value,
                expectedNonResizableW,
                expectedNonResizableH,
                effectiveScale,
                allowNonResizableOverride,
                out error))
        {
            return false;
        }

        // Compute final width & height after applying scale + explicit size (respecting resizability)
        var syncNonResizableToScale = requestedScale.HasValue && (scaleChanged || !allowNonResizableOverride);
        var afterScaleW = (!resizeH && syncNonResizableToScale)
            ? expectedNonResizableW
            : currentRect.Width;
        var afterScaleH = (!resizeV && syncNonResizableToScale)
            ? expectedNonResizableH
            : currentRect.Height;

        var finalW = hasExplicitSize && (resizeH || allowNonResizableOverride)
            ? requestedW!.Value
            : afterScaleW;
        var finalH = hasExplicitSize && (resizeV || allowNonResizableOverride)
            ? requestedH!.Value
            : afterScaleH;

        var expectedFinalRect = explicitExactRect is { } er && er.Width == finalW && er.Height == finalH
            ? er
            : CenterRectAt(targetCenter, finalW, finalH);

        // If Structure.Scale already equals effectiveScale, Barotrauma's set_Scale early-returns without
        // recomputing Rect from DefaultRect, so we must sync Rect explicitly when out of sync.
        var forceNonResizableRectSync =
            requestedScale.HasValue && !scaleChanged && !allowNonResizableOverride &&
            ((!resizeH && currentRect.Width != expectedNonResizableW) ||
             (!resizeV && currentRect.Height != expectedNonResizableH));

        plan = new EditPlan(
            NormalizedDefaultRect: normalizedDefaultRect,
            NeedsDefaultRectRepair: needsDefaultRectRepair,
            ExpectedFinalRect: expectedFinalRect,
            TargetCenter: targetCenter,
            EffectiveScale: effectiveScale,
            NeedsScaleAssignment: scaleChanged,
            ForceNonResizableRectSync: forceNonResizableRectSync,
            HasExplicitSize: hasExplicitSize,
            RequestedWidth: requestedW,
            RequestedHeight: requestedH);
        return true;
    }
}
