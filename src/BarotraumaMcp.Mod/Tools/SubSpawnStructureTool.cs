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
/// Spawns one or more Structure entities (walls, hulls, floors, backgrounds, platforms, stairs)
/// on the loaded submarine in the Submarine Editor, with dryRun validation and McpUndoManager rollback.
/// </summary>
public sealed class SubSpawnStructureTool : IMcpTool
{
    private const int MaxStructuresPerCall = 100;

    private static readonly HashSet<string> AllowedTopLevelArgs = new(StringComparer.Ordinal)
    {
        "dryRun",
        "stopOnError",
        "selectSpawned",
        "coordinateSpace",
        "structures"
    };

    private static readonly HashSet<string> AllowedStructArgs = new(StringComparer.Ordinal)
    {
        "prefabId",
        "position",
        "size",
        "bounds",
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
            "selectSpawned": { "type": "boolean", "description": "Select newly placed structures (default false)." },
            "coordinateSpace": { "type": "string", "enum": ["default", "mapped", "native"] },
            "structures": {
              "type": "array",
              "minItems": 1,
              "maxItems": 100,
              "items": {
                "type": "object",
                "properties": {
                  "prefabId": { "type": "string", "description": "StructurePrefab ID (discover via baro_search_prefabs entityType='structure')." },
                  "position": {
                    "type": "object",
                    "properties": { "x": { "type": "number" }, "y": { "type": "number" } },
                    "required": ["x", "y"],
                    "additionalProperties": false,
                    "description": "Center Y-up coords (optional 'size')."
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
                  "spriteColor": { "type": "string", "description": "'R,G,B[,A]' or '#RRGGBB[AA]'." },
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
                "required": ["prefabId"],
                "additionalProperties": false
              }
            }
          },
          "required": ["structures"],
          "additionalProperties": false
        }
        """);

    private readonly IMainThreadDispatcher _dispatcher;
    private readonly McpUndoManager _undoManager;
    private readonly Func<ModRuntimeConfig> _configProvider;
    private readonly Action<string> _logInfo;

    public string Name => "sub_spawn_structure";
    public string Description => "Place Structure entities (walls, shells, floors, platforms, stairs, backgrounds) by bounds, position+size, or rect, with dryRun and mcp_undo.";
    public JsonElement InputSchema => Schema;

    public SubSpawnStructureTool(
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
            !JsonArgHelper.TryGetBool(argsObj, "selectSpawned", false, out var selectSpawned, out err) ||
            !JsonArgHelper.TryGetCoordinateSpace(argsObj, out var coordinateSpace, out err))
        {
            return McpToolCallResult.Error(err ?? "Invalid arguments.");
        }

        if (!TryParseSpecs(argsObj, out var specs, out err))
        {
            return McpToolCallResult.Error(err ?? "Invalid 'structures' parameter.");
        }

        var (payload, error) = await _dispatcher.InvokeAsync(
            () => ExecuteOnMainThread(specs, dryRun, stopOnError, selectSpawned, coordinateSpace),
            cancellationToken).ConfigureAwait(false);

        return error is not null
            ? McpToolCallResult.Error(error)
            : McpToolCallResult.Json(payload!);
    }

    private (object? Payload, string? Error) ExecuteOnMainThread(
        List<SpawnStructureSpec> specs,
        bool dryRun,
        bool stopOnError,
        bool selectSpawned,
        string coordinateSpace)
    {
        if (!SubEditorContext.TryGetEditableSubmarine(out var sub, out var guardError) || sub is null)
        {
            return (null, guardError ?? "Submarine Editor is not active.");
        }

        var mapper = CoordinateMapperExtensions.FromConfig(_configProvider(), coordinateSpace);

        var results = new List<object>(specs.Count);
        var undoActions = new List<IMcpUndoAction>();
        var spawned = new List<Structure>();
        var spawnedDefaultLayer = new List<MapEntity>();

        var succeeded = 0;
        var failed = 0;
        var skipped = 0;

        for (var i = 0; i < specs.Count; i++)
        {
            var spec = specs[i];

            if (!StructurePrefab.Prefabs.TryGet(spec.PrefabId.ToIdentifier(), out var prefab) || prefab is null)
            {
                failed++;
                var suggestions = StructurePrefab.Prefabs
                    .Where(p => p is not null && (p.Identifier.Value.Contains(spec.PrefabId, StringComparison.OrdinalIgnoreCase) ||
                                                  (p.Name.Value?.Contains(spec.PrefabId, StringComparison.OrdinalIgnoreCase) ?? false)))
                    .Select(p => p.Identifier.Value)
                    .Take(8)
                    .ToArray();
                var hint = suggestions.Length > 0
                    ? $" Similar: {string.Join(", ", suggestions)}."
                    : " Use baro_search_prefabs(entityType='structure').";
                results.Add(new
                {
                    index = i,
                    prefabId = spec.PrefabId,
                    ok = false,
                    error = $"StructurePrefab '{spec.PrefabId}' not found.{hint}"
                });
                if (stopOnError) { skipped = specs.Count - (i + 1); break; }
                continue;
            }

            Color? parsedColor = null;
            if (!string.IsNullOrWhiteSpace(spec.SpriteColor))
            {
                if (!TryParseColor(spec.SpriteColor, out var c, out var colorErr))
                {
                    failed++;
                    results.Add(new { index = i, prefabId = spec.PrefabId, ok = false, error = colorErr });
                    if (stopOnError) { skipped = specs.Count - (i + 1); break; }
                    continue;
                }
                parsedColor = c;
            }

            var prefabMetrics = ToPrefabMetrics(prefab);
            Point2Dto? nativePosDto = spec.Position.HasValue
                ? mapper.ToNativePoint(new Point2Dto(spec.Position.Value.X, spec.Position.Value.Y))
                : null;
            BoundsDto? nativeBounds = spec.Bounds.HasValue ? mapper.ToNativeBounds(spec.Bounds.Value) : null;
            RectDto? nativeRect = spec.Rect.HasValue ? mapper.ToNativeRect(spec.Rect.Value) : null;

            if (!StructureGeometryHelper.TryPlanSpawn(
                    prefabMetrics,
                    nativePosDto,
                    spec.Size,
                    nativeBounds,
                    nativeRect,
                    spec.Scale,
                    spec.AllowNonResizableOverride,
                    out var plan,
                    out var planErr) || plan is null)
            {
                failed++;
                results.Add(new
                {
                    index = i,
                    prefabId = spec.PrefabId,
                    ok = false,
                    error = planErr ?? "Invalid structure placement or dimensions."
                });
                if (stopOnError) { skipped = specs.Count - (i + 1); break; }
                continue;
            }

            if (dryRun)
            {
                succeeded++;
                var dryNativeRect = plan.ExpectedFinalRect;
                var dryNativeCenter = BaroGeometry.CenterFromBaroRect(dryNativeRect);
                var dryRot = spec.Rotation ?? 0f;
                Corners4Dto? dryCorners = null;
                BoundsDto dryBounds;
                if (MathF.Abs(dryRot) > 0.01f)
                {
                    var dryFlipSign = (spec.FlippedX == true) != (spec.FlippedY == true);
                    var mappedCorners = mapper.FromNativeCorners(BaroGeometry.ComputeRotatedCorners(
                        dryNativeCenter.X, dryNativeCenter.Y, dryNativeRect.Width, dryNativeRect.Height, dryRot, dryFlipSign));
                    dryCorners = mappedCorners;
                    dryBounds = BaroGeometry.BoundsFromCorners(mappedCorners);
                }
                else
                {
                    dryBounds = mapper.FromNativeBounds(ToXnaRect(dryNativeRect));
                }

                results.Add(new
                {
                    index = i,
                    ok = true,
                    prefabId = prefab.Identifier.Value,
                    position = mapper.FromNativePoint(dryNativeCenter),
                    bounds = dryBounds,
                    scale = MathF.Abs(plan.EffectiveScale - 1f) > 0.001f ? (float?)plan.EffectiveScale : null,
                    collisionCorners = dryCorners
                });
                continue;
            }

            var initialRect = ToXnaRect(plan.InitialRect);
            var structure = new Structure(initialRect, prefab, sub);

            if (plan.NeedsScaleAssignment)
            {
                structure.Scale = plan.EffectiveScale;
            }

            if (plan.ForceFinalRectAfterScale)
            {
                structure.Rect = ToXnaRect(plan.ExpectedFinalRect);
            }
            else
            {
                var (dx, dy) = StructureGeometryHelper.ComputeRecenterDelta(
                    SubEditorContext.ToRectDto(structure.Rect),
                    plan.TargetCenter);
                if (dx != 0 || dy != 0)
                {
                    structure.Move(new Vector2(dx, dy), ignoreContacts: true);
                }
            }

            if (spec.Rotation.HasValue) structure.Rotation = spec.Rotation.Value;
            if (spec.FlippedX == true && !structure.FlippedX) structure.FlipX(relativeToSub: false, force: true);
            if (spec.FlippedY == true && !structure.FlippedY) structure.FlipY(relativeToSub: false, force: true);
            if (spec.StairDirection.HasValue) structure.StairDirection = spec.StairDirection.Value;
            if (spec.CastShadow.HasValue) structure.CastShadow = spec.CastShadow.Value;
            if (spec.Indestructible.HasValue) structure.Indestructible = spec.Indestructible.Value;
            if (spec.NoAiTarget.HasValue) structure.NoAITarget = spec.NoAiTarget.Value;
            if (spec.DisableCollision.HasValue) structure.DisableCollision = spec.DisableCollision.Value;
            if (parsedColor.HasValue) structure.SpriteColor = parsedColor.Value;
            if (spec.TextureScale.HasValue) structure.TextureScale = spec.TextureScale.Value;
            if (spec.TextureOffset.HasValue) structure.TextureOffset = spec.TextureOffset.Value;
            if (spec.Layer is not null) structure.Layer = spec.Layer;
            if (spec.SpecialTag is not null) structure.SpecialTag = spec.SpecialTag;

            SyncStructurePhysicsAndLights(structure);

            spawned.Add(structure);
            if (spec.Layer is null)
            {
                spawnedDefaultLayer.Add(structure);
            }

            var captured = structure;
            undoActions.Add(DelegateUndoAction.FromBool(
                $"Remove spawned structure #{captured.ID} ({prefab.Identifier.Value})",
                () =>
                {
                    if (captured.Removed) return false;
                    MapEntity.SelectedList?.Remove(captured);
                    captured.Remove();
                    return true;
                }));

            var isRotated = MathF.Abs(structure.Rotation) > 0.01f;
            BoundsDto boundsOut;
            Corners4Dto? rotCorners = null;
            if (isRotated)
            {
                var col = SubEditorContext.GetStructureCollisionInfo(structure);
                boundsOut = BaroGeometry.BoundsFromCorners(mapper.FromNativeCorners(col.RectCorners));
                rotCorners = mapper.FromNativeCorners(col.CollisionCorners);
            }
            else
            {
                boundsOut = mapper.FromNativeBounds(structure.Rect);
            }

            succeeded++;
            results.Add(new
            {
                index = i,
                ok = true,
                structureId = structure.ID,
                prefabId = prefab.Identifier.Value,
                position = mapper.FromNativePoint(structure.Position),
                bounds = boundsOut,
                scale = MathF.Abs(structure.Scale - 1f) > 0.001f ? (float?)structure.Scale : null,
                collisionCorners = rotCorners,
                hasBody = structure.HasBody ? (bool?)true : null,
                isPlatform = structure.IsPlatform ? (bool?)true : null
            });
        }

        if (!dryRun && spawned.Count > 0)
        {
            if (Screen.Selected is SubEditorScreen editorScreen && spawnedDefaultLayer.Count > 0)
            {
                try { editorScreen.EntityAddedOrDeleted(spawnedDefaultLayer); } catch { /* ignore */ }
            }

            if (selectSpawned)
            {
                MapEntity.SelectedList.Clear();
                foreach (var s in spawned) MapEntity.SelectedList.Add(s);
                MapEntity.ClearEditingHUD();
            }
        }

        string? undoToken = null;
        if (!dryRun && undoActions.Count > 0)
        {
            var entry = _undoManager.RecordBatch(sub, Name, $"Spawn {spawned.Count} structure(s)", undoActions);
            undoToken = entry.UndoToken;
            _logInfo($"{Name}: spawned {succeeded} structure(s), {failed} failed, {skipped} skipped (undo={undoToken}).");
        }

        return (new
        {
            coordinateSpace = mapper.EffectiveSpace,
            dryRun,
            totalRequested = specs.Count,
            succeeded,
            failed,
            skipped = skipped > 0 ? (int?)skipped : null,
            undoToken,
            results
        }, null);
    }

    internal static StructureGeometryHelper.PrefabMetrics ToPrefabMetrics(StructurePrefab prefab) =>
        new(
            PrefabId: prefab.Identifier.Value,
            SizeX: prefab.Size.X,
            SizeY: prefab.Size.Y,
            ScaledSizeX: prefab.ScaledSize.X,
            ScaledSizeY: prefab.ScaledSize.Y,
            DefaultScale: prefab.Scale,
            ResizeHorizontal: prefab.ResizeHorizontal,
            ResizeVertical: prefab.ResizeVertical);

    internal static Rectangle ToXnaRect(RectDto r) => new(r.X, r.Y, r.Width, r.Height);

    internal static void SyncStructurePhysicsAndLights(Structure structure)
    {
        if (structure.StairDirection != Direction.None && !structure.IsDisabled)
        {
            if (structure.Bodies is not null && GameMain.World is not null)
            {
                foreach (var body in structure.Bodies)
                {
                    GameMain.World.Remove(body);
                }
                structure.Bodies.Clear();
            }
            structure.bodyDimensions?.Clear();
            structure.CreateStairBodies();
        }
        else if (structure.HasBody)
        {
            structure.CreateSections();
            structure.UpdateSections();
        }

        if (structure.Lights is { Count: > 0 })
        {
            var sizeVec = structure.Rect.Size.ToVector2();
            var locVec = structure.Rect.Location.ToVector2();
            var combinedScale = structure.TextureScale * structure.Scale;
            foreach (var light in structure.Lights)
            {
                light.LightTextureTargetSize = sizeVec;
                light.Position = locVec;
                light.SpriteScale = combinedScale;
                light.LightTextureScale = combinedScale;
            }
        }
    }

    internal static bool TryParseColor(string text, out Color color, out string? error)
    {
        if (PropertyValueConverter.TryParseColorString(text, out var rgba, out error))
        {
            color = new Color(rgba.R, rgba.G, rgba.B, rgba.A);
            return true;
        }
        color = Color.White;
        return false;
    }

    private static bool TryParseSpecs(JsonElement root, out List<SpawnStructureSpec> specs, out string? error)
    {
        specs = new List<SpawnStructureSpec>();
        error = null;

        if (!root.TryGetProperty("structures", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            error = "Missing required array parameter 'structures'.";
            return false;
        }

        var count = arr.GetArrayLength();
        if (count < 1 || count > MaxStructuresPerCall)
        {
            error = $"Parameter 'structures' must contain between 1 and {MaxStructuresPerCall} entries (got {count}).";
            return false;
        }

        specs = new List<SpawnStructureSpec>(count);
        var idx = 0;
        foreach (var elem in arr.EnumerateArray())
        {
            if (elem.ValueKind != JsonValueKind.Object)
            {
                error = $"structures[{idx}] must be a JSON object.";
                return false;
            }

            if (!JsonArgHelper.ValidateAllowedProperties(elem, AllowedStructArgs, out error) ||
                !JsonArgHelper.TryGetString(elem, "prefabId", out var prefabId, out error) ||
                !JsonArgHelper.TryGetOptionalFloatInRange(elem, "scale", 0.05f, 10.0f, out var scale, out error) ||
                !JsonArgHelper.TryGetOptionalFloatInRange(elem, "rotation", -360f, 360f, out var rotation, out error) ||
                !JsonArgHelper.TryGetString(elem, "spriteColor", out var spriteColor, out error) ||
                !JsonArgHelper.TryGetString(elem, "layer", out var layer, out error) ||
                !JsonArgHelper.TryGetString(elem, "specialTag", out var specialTag, out error) ||
                !JsonArgHelper.TryGetString(elem, "stairDirection", out var stairDirStr, out error))
            {
                error = $"structures[{idx}]: {error}";
                return false;
            }

            if (string.IsNullOrWhiteSpace(prefabId))
            {
                error = $"structures[{idx}]: missing required parameter 'prefabId'.";
                return false;
            }

            if (!TryParseOptionalVector2(elem, "position", out var position, out error) ||
                !TryParseOptionalSize(elem, "size", out var size, out error) ||
                !TryParseOptionalFullBounds(elem, "bounds", out var bounds, out error) ||
                !TryParseOptionalRect(elem, "rect", out var rect, out error) ||
                !TryParseOptionalVector2(elem, "textureOffset", out var textureOffset, out error) ||
                !TryParseOptionalVector2(elem, "textureScale", out var textureScale, out error) ||
                !TryParseOptionalBool(elem, "flippedX", out var flippedX, out error) ||
                !TryParseOptionalBool(elem, "flippedY", out var flippedY, out error) ||
                !TryParseOptionalBool(elem, "castShadow", out var castShadow, out error) ||
                !TryParseOptionalBool(elem, "indestructible", out var indestructible, out error) ||
                !TryParseOptionalBool(elem, "noAiTarget", out var noAiTarget, out error) ||
                !TryParseOptionalBool(elem, "disableCollision", out var disableCollision, out error) ||
                !TryParseOptionalBool(elem, "allowNonResizableOverride", out var allowNonResizableOverride, out error))
            {
                error = $"structures[{idx}]: {error}";
                return false;
            }

            var geomModes = (position.HasValue ? 1 : 0) + (bounds is not null ? 1 : 0) + (rect is not null ? 1 : 0);
            if (geomModes == 0)
            {
                error = $"structures[{idx}]: specify one placement geometry: 'position' (with optional 'size'), 'bounds', or 'rect'.";
                return false;
            }
            if (geomModes > 1)
            {
                error = $"structures[{idx}]: specify only one of 'position', 'bounds', or 'rect'.";
                return false;
            }
            if (size is not null && !position.HasValue)
            {
                error = $"structures[{idx}]: 'size' can only be used together with 'position'.";
                return false;
            }

            Direction? stairDir = null;
            if (!string.IsNullOrWhiteSpace(stairDirStr))
            {
                if (!Enum.TryParse<Direction>(stairDirStr.Trim(), ignoreCase: true, out var parsedDir))
                {
                    error = $"structures[{idx}]: invalid stairDirection '{stairDirStr}'. Allowed: None, Left, Right.";
                    return false;
                }
                stairDir = parsedDir;
            }

            specs.Add(new SpawnStructureSpec(
                prefabId.Trim(),
                position,
                size,
                bounds,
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

    internal static bool TryParseOptionalVector2(JsonElement obj, string propName, out Vector2? value, out string? error)
    {
        value = null;
        error = null;
        if (!obj.TryGetProperty(propName, out var prop) || prop.ValueKind == JsonValueKind.Null) return true;
        if (prop.ValueKind != JsonValueKind.Object ||
            !prop.TryGetProperty("x", out var xProp) || xProp.ValueKind != JsonValueKind.Number ||
            !prop.TryGetProperty("y", out var yProp) || yProp.ValueKind != JsonValueKind.Number)
        {
            error = $"'{propName}' must be an object with numeric 'x' and 'y'.";
            return false;
        }
        value = new Vector2((float)xProp.GetDouble(), (float)yProp.GetDouble());
        return true;
    }

    internal static bool TryParseOptionalSize(JsonElement obj, string propName, out Size2Dto? value, out string? error)
    {
        value = null;
        error = null;
        if (!obj.TryGetProperty(propName, out var prop) || prop.ValueKind == JsonValueKind.Null) return true;
        if (prop.ValueKind != JsonValueKind.Object ||
            !prop.TryGetProperty("width", out var wProp) || wProp.ValueKind != JsonValueKind.Number ||
            !prop.TryGetProperty("height", out var hProp) || hProp.ValueKind != JsonValueKind.Number)
        {
            error = $"'{propName}' must be an object with numeric 'width' and 'height'.";
            return false;
        }
        var w = (float)wProp.GetDouble();
        var h = (float)hProp.GetDouble();
        if (w < 1f || h < 1f || w > 100000f || h > 100000f)
        {
            error = $"'{propName}' width and height must be between 1 and 100000.";
            return false;
        }
        value = new Size2Dto(w, h);
        return true;
    }

    internal static bool TryParseOptionalFullBounds(JsonElement obj, string propName, out BoundsDto? value, out string? error)
    {
        value = null;
        error = null;
        if (!obj.TryGetProperty(propName, out var prop) || prop.ValueKind == JsonValueKind.Null) return true;
        if (prop.ValueKind != JsonValueKind.Object ||
            !prop.TryGetProperty("minX", out var minX) || minX.ValueKind != JsonValueKind.Number ||
            !prop.TryGetProperty("maxX", out var maxX) || maxX.ValueKind != JsonValueKind.Number ||
            !prop.TryGetProperty("minY", out var minY) || minY.ValueKind != JsonValueKind.Number ||
            !prop.TryGetProperty("maxY", out var maxY) || maxY.ValueKind != JsonValueKind.Number)
        {
            error = $"'{propName}' must be an object with numeric minX, maxX, minY, maxY.";
            return false;
        }
        value = new BoundsDto((float)minX.GetDouble(), (float)maxX.GetDouble(), (float)minY.GetDouble(), (float)maxY.GetDouble());
        return true;
    }

    internal static bool TryParseOptionalRect(JsonElement obj, string propName, out RectDto? value, out string? error)
    {
        value = null;
        error = null;
        if (!obj.TryGetProperty(propName, out var prop) || prop.ValueKind == JsonValueKind.Null) return true;
        if (prop.ValueKind != JsonValueKind.Object ||
            !prop.TryGetProperty("x", out var xProp) || !xProp.TryGetInt32(out var x) ||
            !prop.TryGetProperty("y", out var yProp) || !yProp.TryGetInt32(out var y) ||
            !prop.TryGetProperty("width", out var wProp) || !wProp.TryGetInt32(out var w) ||
            !prop.TryGetProperty("height", out var hProp) || !hProp.TryGetInt32(out var h))
        {
            error = $"'{propName}' must be an object with integer x, y, width, height.";
            return false;
        }
        if (w < 1 || h < 1 || w > 100000 || h > 100000)
        {
            error = $"'{propName}' width and height must be between 1 and 100000.";
            return false;
        }
        value = new RectDto(x, y, w, h);
        return true;
    }

    internal static bool TryParseOptionalBool(JsonElement obj, string propName, out bool? value, out string? error)
    {
        value = null;
        error = null;
        if (!obj.TryGetProperty(propName, out var prop) || prop.ValueKind == JsonValueKind.Null) return true;
        if (prop.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            error = $"'{propName}' must be a boolean.";
            return false;
        }
        value = prop.GetBoolean();
        return true;
    }

    private sealed record SpawnStructureSpec(
        string PrefabId,
        Vector2? Position,
        Size2Dto? Size,
        BoundsDto? Bounds,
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
}
