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
/// Spawns one or more Gap entities (doorway/hatch/airlock openings connecting two Hulls or a Hull to outside water)
/// in the Submarine Editor, with automatic vanilla isHorizontal detection (width &lt; height), dryRun, and McpUndoManager rollback.
/// </summary>
public sealed class SubSpawnGapTool : IMcpTool
{
    private const int MaxGapsPerCall = 100;

    private static readonly HashSet<string> AllowedTopLevelArgs = new(StringComparer.Ordinal)
    {
        "dryRun",
        "stopOnError",
        "selectSpawned",
        "coordinateSpace",
        "gaps"
    };

    private static readonly HashSet<string> AllowedGapArgs = new(StringComparer.Ordinal)
    {
        "bounds",
        "position",
        "size",
        "rect",
        "isHorizontal",
        "isDiagonal",
        "passAmbientLight",
        "layer"
    };

    private static readonly JsonElement Schema = DelegateMcpTool.ParseSchema(
        """
        {
          "type": "object",
          "properties": {
            "dryRun": { "type": "boolean", "description": "Validate only (default false)." },
            "stopOnError": { "type": "boolean", "description": "Stop on first error (default false)." },
            "selectSpawned": { "type": "boolean", "description": "Select newly created gaps (default false)." },
            "coordinateSpace": { "type": "string", "enum": ["default", "mapped", "native"] },
            "gaps": {
              "type": "array",
              "minItems": 1,
              "maxItems": 100,
              "items": {
                "type": "object",
                "properties": {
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
                  "position": {
                    "type": "object",
                    "properties": { "x": { "type": "number" }, "y": { "type": "number" } },
                    "required": ["x", "y"],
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
                  "isHorizontal": { "type": "boolean", "description": "true=vertical wall doorway (auto: width<height); false=floor hatch." },
                  "isDiagonal": { "type": "boolean" },
                  "passAmbientLight": { "type": "boolean" },
                  "layer": { "type": "string" }
                },
                "additionalProperties": false
              }
            }
          },
          "required": ["gaps"],
          "additionalProperties": false
        }
        """);

    private readonly IMainThreadDispatcher _dispatcher;
    private readonly McpUndoManager _undoManager;
    private readonly Func<ModRuntimeConfig> _configProvider;
    private readonly Action<string> _logInfo;

    public string Name => "sub_spawn_gap";
    public string Description => "Create Gap entities (doorways/hatches/airlocks between Hulls or exterior), auto-detecting linked Hulls and orientation, with dryRun and mcp_undo.";
    public JsonElement InputSchema => Schema;

    public SubSpawnGapTool(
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
            return McpToolCallResult.Error(err ?? "Invalid 'gaps' parameter.");
        }

        var (payload, error) = await _dispatcher.InvokeAsync(
            () => ExecuteOnMainThread(specs, dryRun, stopOnError, selectSpawned, coordinateSpace),
            cancellationToken).ConfigureAwait(false);

        return error is not null
            ? McpToolCallResult.Error(error)
            : McpToolCallResult.Json(payload!);
    }

    private (object? Payload, string? Error) ExecuteOnMainThread(
        List<SpawnGapSpec> specs,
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
        var spawned = new List<Gap>();
        var spawnedDefaultLayer = new List<MapEntity>();

        var succeeded = 0;
        var failed = 0;
        var skipped = 0;

        for (var i = 0; i < specs.Count; i++)
        {
            var spec = specs[i];

            var rect = ComputeNativeRect(spec, mapper);
            if (rect.Width < 1 || rect.Height < 1)
            {
                failed++;
                results.Add(new { index = i, ok = false, error = $"Gap dimensions must be positive (got {rect.Width}x{rect.Height})." });
                if (stopOnError) { skipped = specs.Count - (i + 1); break; }
                continue;
            }

            var isHorizontal = spec.IsHorizontal ?? (rect.Width < rect.Height);
            var isDiagonal = spec.IsDiagonal ?? false;

            if (dryRun)
            {
                succeeded++;
                var dryMappedRect = mapper.FromNativeRect(rect);
                results.Add(new
                {
                    index = i,
                    ok = true,
                    isHorizontal,
                    isDiagonal = isDiagonal ? (bool?)true : null,
                    bounds = BaroGeometry.FromBaroRect(dryMappedRect),
                    center = BaroGeometry.CenterFromBaroRect(dryMappedRect)
                });
                continue;
            }

            var gap = new Gap(rect, isHorizontal, sub, isDiagonal);
            if (spec.PassAmbientLight.HasValue) gap.PassAmbientLight = spec.PassAmbientLight.Value;
            if (spec.Layer is not null) gap.Layer = spec.Layer;
            gap.FindHulls();

            spawned.Add(gap);
            if (spec.Layer is null) spawnedDefaultLayer.Add(gap);

            var captured = gap;
            undoActions.Add(DelegateUndoAction.FromBool(
                $"Remove spawned gap #{captured.ID}",
                () =>
                {
                    if (captured.Removed) return false;
                    MapEntity.SelectedList?.Remove(captured);
                    captured.Remove();
                    return true;
                }));

            var linkedHullIds = gap.linkedTo
                .OfType<Hull>()
                .Where(h => !h.Removed)
                .Select(h => h.ID)
                .OrderBy(id => id)
                .ToArray();

            succeeded++;
            var mappedGapRect = mapper.FromNativeRect(gap.Rect);
            results.Add(new
            {
                index = i,
                ok = true,
                gapId = gap.ID,
                isHorizontal = gap.IsHorizontal,
                isDiagonal = gap.IsDiagonal ? (bool?)true : null,
                isRoomToRoom = gap.IsRoomToRoom,
                bounds = BaroGeometry.FromBaroRect(mappedGapRect),
                center = BaroGeometry.CenterFromBaroRect(mappedGapRect),
                linkedHullIds,
                connectedDoorItemId = gap.ConnectedDoor?.Item is { Removed: false } d ? d.ID : (ushort?)null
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
                foreach (var g in spawned) MapEntity.SelectedList.Add(g);
                MapEntity.ClearEditingHUD();
            }
        }

        string? undoToken = null;
        if (!dryRun && undoActions.Count > 0)
        {
            var entry = _undoManager.RecordBatch(sub, Name, $"Spawn {spawned.Count} gap(s)", undoActions);
            undoToken = entry.UndoToken;
            _logInfo($"{Name}: created {succeeded} gap(s), {failed} failed, {skipped} skipped (undo={undoToken}).");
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

    private static Rectangle ComputeNativeRect(SpawnGapSpec spec, CoordinateMapper mapper)
    {
        if (spec.Rect is { } r)
        {
            var nr = mapper.ToNativeRect(r);
            return new Rectangle(nr.X, nr.Y, nr.Width, nr.Height);
        }
        if (spec.Bounds is { } b)
        {
            var nb = mapper.ToNativeBounds(b);
            var dto = BaroGeometry.BaroRectFromBounds(nb.MinX, nb.MaxX, nb.MinY, nb.MaxY);
            return new Rectangle(dto.X, dto.Y, dto.Width, dto.Height);
        }
        var nativePos = mapper.ToNativeVector2(spec.Position!.Value);
        var dtoC = BaroGeometry.BaroRectFromCenterAndSize(nativePos.X, nativePos.Y, spec.Size!.Value.Width, spec.Size.Value.Height);
        return new Rectangle(dtoC.X, dtoC.Y, dtoC.Width, dtoC.Height);
    }

    private static bool TryParseSpecs(JsonElement root, out List<SpawnGapSpec> specs, out string? error)
    {
        specs = new List<SpawnGapSpec>();
        error = null;

        if (!root.TryGetProperty("gaps", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            error = "Missing required array parameter 'gaps'.";
            return false;
        }

        var count = arr.GetArrayLength();
        if (count < 1 || count > MaxGapsPerCall)
        {
            error = $"Parameter 'gaps' must contain between 1 and {MaxGapsPerCall} entries (got {count}).";
            return false;
        }

        specs = new List<SpawnGapSpec>(count);
        var idx = 0;
        foreach (var elem in arr.EnumerateArray())
        {
            if (elem.ValueKind != JsonValueKind.Object)
            {
                error = $"gaps[{idx}] must be a JSON object.";
                return false;
            }

            if (!JsonArgHelper.ValidateAllowedProperties(elem, AllowedGapArgs, out error) ||
                !SubSpawnStructureTool.TryParseOptionalFullBounds(elem, "bounds", out var bounds, out error) ||
                !SubSpawnStructureTool.TryParseOptionalVector2(elem, "position", out var position, out error) ||
                !SubSpawnStructureTool.TryParseOptionalSize(elem, "size", out var size, out error) ||
                !SubSpawnStructureTool.TryParseOptionalRect(elem, "rect", out var rect, out error) ||
                !SubSpawnStructureTool.TryParseOptionalBool(elem, "isHorizontal", out var isHorizontal, out error) ||
                !SubSpawnStructureTool.TryParseOptionalBool(elem, "isDiagonal", out var isDiagonal, out error) ||
                !SubSpawnStructureTool.TryParseOptionalBool(elem, "passAmbientLight", out var passAmbientLight, out error) ||
                !JsonArgHelper.TryGetString(elem, "layer", out var layer, out error))
            {
                error = $"gaps[{idx}]: {error}";
                return false;
            }

            var geomModes = (bounds is not null ? 1 : 0) + (position.HasValue ? 1 : 0) + (rect is not null ? 1 : 0);
            if (geomModes != 1)
            {
                error = $"gaps[{idx}]: specify exactly one geometry mode: 'bounds', 'position'+'size', or 'rect'.";
                return false;
            }
            if (position.HasValue && size is null)
            {
                error = $"gaps[{idx}]: 'position' requires 'size' for Gap creation.";
                return false;
            }
            if (size is not null && !position.HasValue)
            {
                error = $"gaps[{idx}]: 'size' must be paired with 'position'.";
                return false;
            }

            specs.Add(new SpawnGapSpec(bounds, position, size, rect, isHorizontal, isDiagonal, passAmbientLight, layer));
            idx++;
        }

        return true;
    }

    private sealed record SpawnGapSpec(
        BoundsDto? Bounds,
        Vector2? Position,
        Size2Dto? Size,
        RectDto? Rect,
        bool? IsHorizontal,
        bool? IsDiagonal,
        bool? PassAmbientLight,
        string? Layer);
}
