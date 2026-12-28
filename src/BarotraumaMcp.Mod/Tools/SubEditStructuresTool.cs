using System.Text.Json;
using Barotrauma;
using BarotraumaMcp.Core.Dispatch;
using BarotraumaMcp.Core.Protocol;
using BarotraumaMcp.Core.Submarine;
using BarotraumaMcp.Core.Tools;
using BarotraumaMcp.Core.Undo;
using BarotraumaMcp.Mod.Config;
using BarotraumaMcp.Mod.Editor;
using BarotraumaMcp.Mod.Undo;
using Microsoft.Xna.Framework;

namespace BarotraumaMcp.Mod.Tools;

/// <summary>
/// Edits existing Structure entities (resize via bounds/size/rect, rotate, flip, color, shadow,
/// collision, indestructibility, stairs, layer) with dryRun validation and McpUndoManager rollback.
/// </summary>
public sealed class SubEditStructuresTool : IMcpTool
{
    private const int MaxEditsPerCall = 100;

    private static readonly HashSet<string> AllowedTopLevelArgs = new(StringComparer.Ordinal)
    {
        "dryRun",
        "stopOnError",
        "coordinateSpace",
        "edits"
    };

    private static readonly HashSet<string> AllowedEditArgs = new(StringComparer.Ordinal)
    {
        "structureId",
        "position",
        "bounds",
        "size",
        "rect",
        "scale",
        "rotation",
        "flippedX",
        "flippedY",
        "castShadow",
        "indestructible",
        "noAiTarget",
        "disableCollision",
        "spriteColor",
        "textureOffset",
        "textureScale",
        "layer",
        "specialTag",
        "stairDirection",
        "allowNonResizableOverride"
    };

    private static readonly JsonElement Schema = DelegateMcpTool.ParseSchema(
        """
        {
          "type": "object",
          "properties": {
            "dryRun": { "type": "boolean", "description": "Validate only (default false)." },
            "stopOnError": { "type": "boolean", "description": "Stop on first error (default false)." },
            "coordinateSpace": { "type": "string", "enum": ["default", "mapped", "native"] },
            "edits": {
              "type": "array",
              "minItems": 1,
              "maxItems": 100,
              "items": {
                "type": "object",
                "properties": {
                  "structureId": { "type": "integer", "minimum": 0, "maximum": 65535 },
                  "position": {
                    "type": "object",
                    "properties": { "x": { "type": "number" }, "y": { "type": "number" } },
                    "required": ["x", "y"],
                    "additionalProperties": false
                  },
                  "bounds": {
                    "type": "object",
                    "properties": {
                      "minX": { "type": "number" },
                      "maxX": { "type": "number" },
                      "minY": { "type": "number" },
                      "maxY": { "type": "number" }
                    },
                    "required": ["minX", "maxX", "minY", "maxY"],
                    "additionalProperties": false
                  },
                  "size": {
                    "type": "object",
                    "properties": {
                      "width": { "type": "number", "minimum": 1, "maximum": 100000 },
                      "height": { "type": "number", "minimum": 1, "maximum": 100000 }
                    },
                    "required": ["width", "height"],
                    "additionalProperties": false
                  },
                  "rect": {
                    "type": "object",
                    "properties": {
                      "x": { "type": "integer" },
                      "y": { "type": "integer" },
                      "width": { "type": "integer", "minimum": 1, "maximum": 100000 },
                      "height": { "type": "integer", "minimum": 1, "maximum": 100000 }
                    },
                    "required": ["x", "y", "width", "height"],
                    "additionalProperties": false
                  },
                  "scale": { "type": "number", "minimum": 0.05, "maximum": 10.0 },
                  "rotation": { "type": "number", "minimum": -360, "maximum": 360 },
                  "flippedX": { "type": "boolean" },
                  "flippedY": { "type": "boolean" },
                  "castShadow": { "type": "boolean" },
                  "indestructible": { "type": "boolean" },
                  "noAiTarget": { "type": "boolean" },
                  "disableCollision": { "type": "boolean" },
                  "spriteColor": { "type": "string" },
                  "textureOffset": {
                    "type": "object",
                    "properties": { "x": { "type": "number" }, "y": { "type": "number" } },
                    "required": ["x", "y"],
                    "additionalProperties": false
                  },
                  "textureScale": {
                    "type": "object",
                    "properties": { "x": { "type": "number", "minimum": 0.05, "maximum": 20 }, "y": { "type": "number", "minimum": 0.05, "maximum": 20 } },
                    "required": ["x", "y"],
                    "additionalProperties": false
                  },
                  "layer": { "type": "string" },
                  "specialTag": { "type": "string" },
                  "stairDirection": { "type": "string", "enum": ["None", "Left", "Right"] },
                  "allowNonResizableOverride": { "type": "boolean" }
                },
                "required": ["structureId"],
                "additionalProperties": false
              }
            }
          },
          "required": ["edits"],
          "additionalProperties": false
        }
        """);

    private readonly IMainThreadDispatcher _dispatcher;
    private readonly McpUndoManager _undoManager;
    private readonly Func<ModRuntimeConfig> _configProvider;
    private readonly Action<string> _logInfo;

    public string Name => "sub_edit_structures";
    public string Description => "Modify existing Structure entities (position/bounds/size/rect, scale, rotate, flip, color, shadow/collision/indestructible/stairs), with dryRun and mcp_undo.";
    public JsonElement InputSchema => Schema;

    public SubEditStructuresTool(
        IMainThreadDispatcher dispatcher,
        McpUndoManager undoManager,
        Func<ModRuntimeConfig> configProvider,
        Action<string> logInfo)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _undoManager = undoManager ?? throw new ArgumentNullException(nameof(undoManager));
        _configProvider = configProvider ?? throw new ArgumentNullException(nameof(configProvider));
        _logInfo = logInfo ?? throw new ArgumentNullException(nameof(logInfo));
    }

    public async Task<McpToolCallResult> ExecuteAsync(JsonElement? arguments, CancellationToken cancellationToken)
    {
        if (!JsonArgHelper.TryGetObject(arguments, out var argsObj, out var err) ||
            !JsonArgHelper.ValidateAllowedProperties(argsObj, AllowedTopLevelArgs, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "dryRun", false, out var dryRun, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "stopOnError", false, out var stopOnError, out err) ||
            !JsonArgHelper.TryGetCoordinateSpace(argsObj, out var coordinateSpace, out err))
        {
            return McpToolCallResult.Error(err ?? "Invalid arguments.");
        }

        if (!TryParseEdits(argsObj, out var edits, out err))
        {
            return McpToolCallResult.Error(err ?? "Invalid 'edits' parameter.");
        }

        var (payload, error) = await _dispatcher.InvokeAsync(
            () => ExecuteOnMainThread(edits, dryRun, stopOnError, coordinateSpace),
            cancellationToken).ConfigureAwait(false);

        return error is not null
            ? McpToolCallResult.Error(error)
            : McpToolCallResult.Json(payload!);
    }

    private (object? Payload, string? Error) ExecuteOnMainThread(
        List<EditSpec> edits,
        bool dryRun,
        bool stopOnError,
        string coordinateSpace)
    {
        if (!SubEditorContext.TryGetEditableSubmarine(out var sub, out var guardError) || sub is null)
        {
            return (null, guardError ?? "Submarine Editor is not active.");
        }

        var mapper = CoordinateMapperExtensions.FromConfig(_configProvider(), coordinateSpace);

        var results = new List<object>(edits.Count);
        var undoActions = new List<IMcpUndoAction>();
        var modified = new List<MapEntity>();

        var succeeded = 0;
        var failed = 0;
        var skipped = 0;

        for (var i = 0; i < edits.Count; i++)
        {
            var edit = edits[i];

            var s = SubEditorContext.FindStructureById(sub, edit.StructureId);
            if (s is null || s.Removed)
            {
                failed++;
                results.Add(new
                {
                    index = i,
                    structureId = edit.StructureId,
                    ok = false,
                    error = $"Structure {edit.StructureId} not found."
                });
                if (stopOnError) { skipped = edits.Count - (i + 1); break; }
                continue;
            }

            Color? parsedColor = null;
            if (!string.IsNullOrWhiteSpace(edit.SpriteColor))
            {
                if (!SubSpawnStructureTool.TryParseColor(edit.SpriteColor, out var c, out var colorErr))
                {
                    failed++;
                    results.Add(new { index = i, structureId = edit.StructureId, ok = false, error = colorErr });
                    if (stopOnError) { skipped = edits.Count - (i + 1); break; }
                    continue;
                }
                parsedColor = c;
            }

            StructureGeometryHelper.PrefabMetrics? prefabMetrics = s.Prefab is { } prefab
                ? SubSpawnStructureTool.ToPrefabMetrics(prefab)
                : null;
            Point2Dto? nativePosDto = edit.Position.HasValue
                ? mapper.ToNativePoint(new Point2Dto(edit.Position.Value.X, edit.Position.Value.Y))
                : null;
            BoundsDto? nativeBounds = edit.Bounds.HasValue ? mapper.ToNativeBounds(edit.Bounds.Value) : null;
            RectDto? nativeRect = edit.Rect.HasValue ? mapper.ToNativeRect(edit.Rect.Value) : null;

            if (!StructureGeometryHelper.TryPlanEdit(
                    prefabMetrics,
                    SubEditorContext.ToRectDto(s.Rect),
                    SubEditorContext.ToRectDto(s.DefaultRect),
                    s.Scale,
                    nativePosDto,
                    edit.Size,
                    nativeBounds,
                    nativeRect,
                    edit.Scale,
                    edit.AllowNonResizableOverride,
                    out var plan,
                    out var planErr) || plan is null)
            {
                failed++;
                results.Add(new
                {
                    index = i,
                    structureId = edit.StructureId,
                    ok = false,
                    error = planErr ?? "Invalid structure edit parameters."
                });
                if (stopOnError) { skipped = edits.Count - (i + 1); break; }
                continue;
            }

            if (dryRun)
            {
                var previewNativeRect = plan.ExpectedFinalRect;
                var previewNativeCenter = BaroGeometry.CenterFromBaroRect(previewNativeRect);
                var previewRot = edit.Rotation ?? s.Rotation;
                Corners4Dto? previewCorners = null;
                BoundsDto previewBounds;
                if (MathF.Abs(previewRot) > 0.01f)
                {
                    var previewFlip = (edit.FlippedX ?? s.FlippedX) != (edit.FlippedY ?? s.FlippedY);
                    var mappedCorners = mapper.FromNativeCorners(BaroGeometry.ComputeRotatedCorners(
                        previewNativeCenter.X, previewNativeCenter.Y, previewNativeRect.Width, previewNativeRect.Height, previewRot, previewFlip));
                    previewCorners = mappedCorners;
                    previewBounds = BaroGeometry.BoundsFromCorners(mappedCorners);
                }
                else
                {
                    previewBounds = mapper.FromNativeBounds(SubSpawnStructureTool.ToXnaRect(previewNativeRect));
                }

                succeeded++;
                results.Add(new
                {
                    index = i,
                    structureId = s.ID,
                    ok = true,
                    position = mapper.FromNativePoint(previewNativeCenter),
                    bounds = previewBounds,
                    scale = MathF.Abs(plan.EffectiveScale - 1f) > 0.001f ? (float?)plan.EffectiveScale : null,
                    collisionCorners = previewCorners
                });
                continue;
            }

            var oldSnap = new StructureStateSnapshot(
                s.Rect,
                s.DefaultRect,
                s.Scale,
                s.Rotation,
                s.FlippedX,
                s.FlippedY,
                s.CastShadow,
                s.Indestructible,
                s.NoAITarget,
                s.DisableCollision,
                s.SpriteColor,
                s.TextureOffset,
                s.TextureScale,
                s.Layer,
                s.SpecialTag,
                s.StairDirection);

            var physicsOrLightsDirty =
                edit.Position.HasValue ||
                edit.Bounds.HasValue ||
                edit.Size.HasValue ||
                edit.Rect.HasValue ||
                edit.Scale.HasValue ||
                edit.Rotation.HasValue ||
                edit.FlippedX.HasValue ||
                edit.FlippedY.HasValue ||
                edit.StairDirection.HasValue ||
                edit.DisableCollision.HasValue ||
                (edit.TextureScale.HasValue && s.Lights is { Count: > 0 });

            if (plan.NeedsDefaultRectRepair)
            {
                s.DefaultRect = SubSpawnStructureTool.ToXnaRect(plan.NormalizedDefaultRect);
            }
            if (plan.NeedsScaleAssignment)
            {
                s.Scale = plan.EffectiveScale;
            }

            var actualRect = s.Rect;
            var resizeH = s.Prefab?.ResizeHorizontal ?? true;
            var resizeV = s.Prefab?.ResizeVertical ?? true;
            var finalW = plan.HasExplicitSize && (resizeH || edit.AllowNonResizableOverride)
                ? plan.RequestedWidth!.Value
                : (plan.ForceNonResizableRectSync && !resizeH ? plan.ExpectedFinalRect.Width : actualRect.Width);
            var finalH = plan.HasExplicitSize && (resizeV || edit.AllowNonResizableOverride)
                ? plan.RequestedHeight!.Value
                : (plan.ForceNonResizableRectSync && !resizeV ? plan.ExpectedFinalRect.Height : actualRect.Height);

            Rectangle finalRect;
            if (nativeRect is { } er && er.Width == finalW && er.Height == finalH)
            {
                finalRect = new Rectangle(er.X, er.Y, er.Width, er.Height);
            }
            else
            {
                var centeredDto = StructureGeometryHelper.CenterRectAt(plan.TargetCenter, finalW, finalH);
                finalRect = SubSpawnStructureTool.ToXnaRect(centeredDto);
            }

            if (finalRect.Width == actualRect.Width && finalRect.Height == actualRect.Height)
            {
                var dx = finalRect.X - actualRect.X;
                var dy = finalRect.Y - actualRect.Y;
                if (dx != 0 || dy != 0)
                {
                    s.Move(new Vector2(dx, dy), ignoreContacts: true);
                }
            }
            else
            {
                s.Rect = finalRect;
            }

            if (edit.Rotation.HasValue) s.Rotation = edit.Rotation.Value;
            if (edit.FlippedX.HasValue && edit.FlippedX.Value != s.FlippedX) s.FlipX(relativeToSub: false, force: true);
            if (edit.FlippedY.HasValue && edit.FlippedY.Value != s.FlippedY) s.FlipY(relativeToSub: false, force: true);
            if (edit.StairDirection.HasValue) s.StairDirection = edit.StairDirection.Value;
            if (edit.CastShadow.HasValue) s.CastShadow = edit.CastShadow.Value;
            if (edit.Indestructible.HasValue) s.Indestructible = edit.Indestructible.Value;
            if (edit.NoAiTarget.HasValue) s.NoAITarget = edit.NoAiTarget.Value;
            if (edit.DisableCollision.HasValue) s.DisableCollision = edit.DisableCollision.Value;
            if (parsedColor.HasValue) s.SpriteColor = parsedColor.Value;
            if (edit.TextureScale.HasValue) s.TextureScale = edit.TextureScale.Value;
            if (edit.TextureOffset.HasValue) s.TextureOffset = edit.TextureOffset.Value;
            if (edit.Layer is not null) s.Layer = edit.Layer;
            if (edit.SpecialTag is not null) s.SpecialTag = edit.SpecialTag;

            if (physicsOrLightsDirty)
            {
                SubSpawnStructureTool.SyncStructurePhysicsAndLights(s);
            }

            modified.Add(s);

            var captured = s;
            var needSyncOnUndo = physicsOrLightsDirty;
            undoActions.Add(DelegateUndoAction.FromBool(
                $"Restore structure #{captured.ID}",
                () =>
                {
                    if (captured.Removed) return false;
                    captured.DefaultRect = oldSnap.DefaultRect;
                    captured.Scale = oldSnap.Scale;
                    captured.Rect = oldSnap.Rect;
                    captured.Rotation = oldSnap.Rotation;
                    if (captured.FlippedX != oldSnap.FlippedX) captured.FlipX(relativeToSub: false, force: true);
                    if (captured.FlippedY != oldSnap.FlippedY) captured.FlipY(relativeToSub: false, force: true);
                    captured.StairDirection = oldSnap.StairDirection;
                    captured.CastShadow = oldSnap.CastShadow;
                    captured.Indestructible = oldSnap.Indestructible;
                    captured.NoAITarget = oldSnap.NoAITarget;
                    captured.DisableCollision = oldSnap.DisableCollision;
                    captured.SpriteColor = oldSnap.SpriteColor;
                    captured.TextureScale = oldSnap.TextureScale;
                    captured.TextureOffset = oldSnap.TextureOffset;
                    captured.Layer = oldSnap.Layer;
                    captured.SpecialTag = oldSnap.SpecialTag;
                    if (needSyncOnUndo)
                    {
                        SubSpawnStructureTool.SyncStructurePhysicsAndLights(captured);
                    }
                    return true;
                }));

            var isRotated = MathF.Abs(s.Rotation) > 0.01f;
            BoundsDto boundsOut;
            Corners4Dto? rotCorners = null;
            if (isRotated)
            {
                var col = SubEditorContext.GetStructureCollisionInfo(s);
                boundsOut = BaroGeometry.BoundsFromCorners(mapper.FromNativeCorners(col.RectCorners));
                rotCorners = mapper.FromNativeCorners(col.CollisionCorners);
            }
            else
            {
                boundsOut = mapper.FromNativeBounds(s.Rect);
            }

            succeeded++;
            results.Add(new
            {
                index = i,
                structureId = s.ID,
                ok = true,
                position = mapper.FromNativePoint(s.Position),
                bounds = boundsOut,
                scale = MathF.Abs(s.Scale - 1f) > 0.001f ? (float?)s.Scale : null,
                collisionCorners = rotCorners
            });
        }

        string? undoToken = null;
        if (!dryRun && modified.Count > 0)
        {
            var modifiedSnapshot = modified.ToArray();
            SubEditorContext.RefreshEditorHudIfSelected(modifiedSnapshot);
            if (undoActions.Count > 0)
            {
                var entry = _undoManager.RecordBatch(
                    sub,
                    Name,
                    $"Edit {modifiedSnapshot.Length} structure(s)",
                    undoActions,
                    onBatchUndone: () => SubEditorContext.RefreshEditorHudIfSelected(modifiedSnapshot));
                undoToken = entry.UndoToken;
                _logInfo($"{Name}: updated {succeeded} structure(s), {failed} failed (undo={undoToken}).");
            }
        }

        return (new
        {
            coordinateSpace = mapper.EffectiveSpace,
            dryRun,
            totalRequested = edits.Count,
            succeeded,
            failed,
            skipped = skipped > 0 ? (int?)skipped : null,
            undoToken,
            results
        }, null);
    }

    private static bool TryParseEdits(JsonElement root, out List<EditSpec> edits, out string? error)
    {
        edits = new List<EditSpec>();
        error = null;

        if (!root.TryGetProperty("edits", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            error = "Missing required array parameter 'edits'.";
            return false;
        }

        var count = arr.GetArrayLength();
        if (count < 1 || count > MaxEditsPerCall)
        {
            error = $"Parameter 'edits' must contain between 1 and {MaxEditsPerCall} entries (got {count}).";
            return false;
        }

        edits = new List<EditSpec>(count);
        var idx = 0;
        foreach (var elem in arr.EnumerateArray())
        {
            if (elem.ValueKind != JsonValueKind.Object)
            {
                error = $"edits[{idx}] must be a JSON object.";
                return false;
            }

            if (!JsonArgHelper.ValidateAllowedProperties(elem, AllowedEditArgs, out error) ||
                !JsonArgHelper.TryGetOptionalUShort(elem, "structureId", out var structureId, out error) ||
                !JsonArgHelper.TryGetOptionalFloatInRange(elem, "scale", 0.05f, 10.0f, out var scale, out error) ||
                !JsonArgHelper.TryGetOptionalFloatInRange(elem, "rotation", -360f, 360f, out var rotation, out error) ||
                !JsonArgHelper.TryGetString(elem, "spriteColor", out var spriteColor, out error) ||
                !JsonArgHelper.TryGetString(elem, "layer", out var layer, out error) ||
                !JsonArgHelper.TryGetString(elem, "specialTag", out var specialTag, out error) ||
                !JsonArgHelper.TryGetString(elem, "stairDirection", out var stairDirStr, out error) ||
                !SubSpawnStructureTool.TryParseOptionalVector2(elem, "position", out var position, out error) ||
                !SubSpawnStructureTool.TryParseOptionalSize(elem, "size", out var size, out error) ||
                !SubSpawnStructureTool.TryParseOptionalFullBounds(elem, "bounds", out var bounds, out error) ||
                !SubSpawnStructureTool.TryParseOptionalRect(elem, "rect", out var rect, out error) ||
                !SubSpawnStructureTool.TryParseOptionalVector2(elem, "textureOffset", out var textureOffset, out error) ||
                !SubSpawnStructureTool.TryParseOptionalVector2(elem, "textureScale", out var textureScale, out error) ||
                !SubSpawnStructureTool.TryParseOptionalBool(elem, "flippedX", out var flippedX, out error) ||
                !SubSpawnStructureTool.TryParseOptionalBool(elem, "flippedY", out var flippedY, out error) ||
                !SubSpawnStructureTool.TryParseOptionalBool(elem, "castShadow", out var castShadow, out error) ||
                !SubSpawnStructureTool.TryParseOptionalBool(elem, "indestructible", out var indestructible, out error) ||
                !SubSpawnStructureTool.TryParseOptionalBool(elem, "noAiTarget", out var noAiTarget, out error) ||
                !SubSpawnStructureTool.TryParseOptionalBool(elem, "disableCollision", out var disableCollision, out error) ||
                !SubSpawnStructureTool.TryParseOptionalBool(elem, "allowNonResizableOverride", out var allowNonResizableOverride, out error))
            {
                error = $"edits[{idx}]: {error}";
                return false;
            }

            if (structureId is null)
            {
                error = $"edits[{idx}]: missing required parameter 'structureId'.";
                return false;
            }

            var posOrSizeUsed = position.HasValue || size is not null;
            var geomModes = (bounds is not null ? 1 : 0) + (rect is not null ? 1 : 0) + (posOrSizeUsed ? 1 : 0);
            if (geomModes > 1)
            {
                error = $"edits[{idx}]: 'bounds', 'rect', and 'position'/'size' are mutually exclusive.";
                return false;
            }

            Direction? stairDir = null;
            if (!string.IsNullOrWhiteSpace(stairDirStr))
            {
                if (!Enum.TryParse<Direction>(stairDirStr.Trim(), ignoreCase: true, out var parsedDir))
                {
                    error = $"edits[{idx}]: invalid stairDirection '{stairDirStr}'. Allowed: None, Left, Right.";
                    return false;
                }
                stairDir = parsedDir;
            }

            edits.Add(new EditSpec(
                structureId.Value,
                position,
                bounds,
                size,
                rect,
                scale,
                rotation,
                flippedX,
                flippedY,
                castShadow,
                indestructible,
                noAiTarget,
                disableCollision,
                spriteColor,
                textureOffset,
                textureScale,
                layer,
                specialTag,
                stairDir,
                allowNonResizableOverride == true));
            idx++;
        }

        return true;
    }

    private sealed record EditSpec(
        ushort StructureId,
        Vector2? Position,
        BoundsDto? Bounds,
        Size2Dto? Size,
        RectDto? Rect,
        float? Scale,
        float? Rotation,
        bool? FlippedX,
        bool? FlippedY,
        bool? CastShadow,
        bool? Indestructible,
        bool? NoAiTarget,
        bool? DisableCollision,
        string? SpriteColor,
        Vector2? TextureOffset,
        Vector2? TextureScale,
        string? Layer,
        string? SpecialTag,
        Direction? StairDirection,
        bool AllowNonResizableOverride);

    private sealed record StructureStateSnapshot(
        Rectangle Rect,
        Rectangle DefaultRect,
        float Scale,
        float Rotation,
        bool FlippedX,
        bool FlippedY,
        bool CastShadow,
        bool Indestructible,
        bool NoAITarget,
        bool DisableCollision,
        Color SpriteColor,
        Vector2 TextureOffset,
        Vector2 TextureScale,
        string? Layer,
        string? SpecialTag,
        Direction StairDirection);
}
