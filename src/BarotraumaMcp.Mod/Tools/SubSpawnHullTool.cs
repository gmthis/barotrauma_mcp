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
/// Spawns one or more Hull (room volume) entities on the loaded submarine in the Submarine Editor,
/// automatically refreshing Gap/Hull associations and supporting dryRun + McpUndoManager rollback.
/// </summary>
public sealed class SubSpawnHullTool : IMcpTool
{
    private const int MaxHullsPerCall = 100;

    private static readonly HashSet<string> AllowedTopLevelArgs = new(StringComparer.Ordinal)
    {
        "dryRun",
        "stopOnError",
        "selectSpawned",
        "refreshGaps",
        "coordinateSpace",
        "hulls"
    };

    private static readonly HashSet<string> AllowedHullArgs = new(StringComparer.Ordinal)
    {
        "bounds",
        "position",
        "size",
        "rect",
        "roomName",
        "isWetRoom",
        "isAirlock",
        "avoidStaying",
        "ambientLight",
        "layer",
        "linkToHullIds"
    };

    private static readonly JsonElement Schema = DelegateMcpTool.ParseSchema(
        """
        {
          "type": "object",
          "properties": {
            "dryRun": { "type": "boolean", "description": "Validate only (default false)." },
            "stopOnError": { "type": "boolean", "description": "Stop on first error (default false)." },
            "selectSpawned": { "type": "boolean", "description": "Select newly created hulls (default false)." },
            "refreshGaps": { "type": "boolean", "description": "Run Gap.UpdateHulls() after spawn (default true)." },
            "coordinateSpace": { "type": "string", "enum": ["default", "mapped", "native"] },
            "hulls": {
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
                  "roomName": { "type": "string", "description": "Room name or key (e.g. 'roomname.command')." },
                  "isWetRoom": { "type": "boolean" },
                  "isAirlock": { "type": "boolean" },
                  "avoidStaying": { "type": "boolean" },
                  "ambientLight": { "type": "string", "description": "'R,G,B[,A]' or '#RRGGBB[AA]'." },
                  "layer": { "type": "string" },
                  "linkToHullIds": {
                    "type": "array",
                    "items": { "type": "integer", "minimum": 0, "maximum": 65535 },
                    "description": "Existing hull IDs to link into one logical room."
                  }
                },
                "additionalProperties": false
              }
            }
          },
          "required": ["hulls"],
          "additionalProperties": false
        }
        """);

    private readonly IMainThreadDispatcher _dispatcher;
    private readonly McpUndoManager _undoManager;
    private readonly Func<ModRuntimeConfig> _configProvider;
    private readonly Action<string> _logInfo;

    public string Name => "sub_spawn_hull";
    public string Description => "Create Hull (room volume) entities by bounds, position+size, or rect, with roomName, wet/airlock/ambientLight, logical room linking, dryRun, and mcp_undo.";
    public JsonElement InputSchema => Schema;

    public SubSpawnHullTool(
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
            !JsonArgHelper.TryGetBool(argsObj, "refreshGaps", true, out var refreshGaps, out err) ||
            !JsonArgHelper.TryGetCoordinateSpace(argsObj, out var coordinateSpace, out err))
        {
            return McpToolCallResult.Error(err ?? "Invalid arguments.");
        }

        if (!TryParseSpecs(argsObj, out var specs, out err))
        {
            return McpToolCallResult.Error(err ?? "Invalid 'hulls' parameter.");
        }

        var (payload, error) = await _dispatcher.InvokeAsync(
            () => ExecuteOnMainThread(specs, dryRun, stopOnError, selectSpawned, refreshGaps, coordinateSpace),
            cancellationToken).ConfigureAwait(false);

        return error is not null
            ? McpToolCallResult.Error(error)
            : McpToolCallResult.Json(payload!);
    }

    private (object? Payload, string? Error) ExecuteOnMainThread(
        List<SpawnHullSpec> specs,
        bool dryRun,
        bool stopOnError,
        bool selectSpawned,
        bool refreshGaps,
        string coordinateSpace)
    {
        if (!SubEditorContext.TryGetEditableSubmarine(out var sub, out var guardError) || sub is null)
        {
            return (null, guardError ?? "Submarine Editor is not active.");
        }

        var mapper = CoordinateMapperExtensions.FromConfig(_configProvider(), coordinateSpace);

        var results = new List<object>(specs.Count);
        var undoActions = new List<IMcpUndoAction>();
        var spawned = new List<Hull>();
        var spawnedDefaultLayer = new List<MapEntity>();

        var succeeded = 0;
        var failed = 0;
        var skipped = 0;

        for (var i = 0; i < specs.Count; i++)
        {
            var spec = specs[i];

            Color? ambientColor = null;
            if (!string.IsNullOrWhiteSpace(spec.AmbientLight))
            {
                if (!SubSpawnStructureTool.TryParseColor(spec.AmbientLight, out var c, out var colorErr))
                {
                    failed++;
                    results.Add(new { index = i, ok = false, error = colorErr });
                    if (stopOnError) { skipped = specs.Count - (i + 1); break; }
                    continue;
                }
                ambientColor = c;
            }

            var linkTargets = new List<Hull>();
            if (spec.LinkToHullIds is { Count: > 0 })
            {
                var missingTarget = false;
                for (var t = 0; t < spec.LinkToHullIds.Count; t++)
                {
                    var tid = spec.LinkToHullIds[t];
                    var th = SubEditorContext.FindHullById(sub, tid);
                    if (th is null || th.Removed)
                    {
                        failed++;
                        results.Add(new { index = i, ok = false, error = $"linkToHullIds target hull {tid} not found." });
                        if (stopOnError) { skipped = specs.Count - (i + 1); missingTarget = true; break; }
                        missingTarget = true;
                        break;
                    }
                    linkTargets.Add(th);
                }
                if (missingTarget)
                {
                    if (stopOnError) break;
                    continue;
                }
            }

            var rect = ComputeNativeRect(spec, mapper);
            if (rect.Width < 1 || rect.Height < 1)
            {
                failed++;
                results.Add(new { index = i, ok = false, error = $"Hull dimensions must be positive (got {rect.Width}x{rect.Height})." });
                if (stopOnError) { skipped = specs.Count - (i + 1); break; }
                continue;
            }

            if (dryRun)
            {
                succeeded++;
                var dryMappedRect = mapper.FromNativeRect(rect);
                results.Add(new
                {
                    index = i,
                    ok = true,
                    roomName = spec.RoomName,
                    bounds = BaroGeometry.FromBaroRect(dryMappedRect),
                    center = BaroGeometry.CenterFromBaroRect(dryMappedRect),
                    volume = MathF.Round((float)rect.Width * rect.Height),
                    linkToHullIds = linkTargets.Count > 0 ? linkTargets.Select(t => t.ID).ToArray() : null
                });
                continue;
            }

            var hull = new Hull(rect, sub);
            if (spec.RoomName is not null) hull.RoomName = spec.RoomName;
            if (spec.IsWetRoom.HasValue) hull.IsWetRoom = spec.IsWetRoom.Value;
            if (spec.IsAirlock.HasValue) hull.IsAirlock = spec.IsAirlock.Value;
            if (spec.AvoidStaying.HasValue) hull.AvoidStaying = spec.AvoidStaying.Value;
            if (ambientColor.HasValue) hull.AmbientLight = ambientColor.Value;
            if (spec.Layer is not null) hull.Layer = spec.Layer;

            for (var t = 0; t < linkTargets.Count; t++)
            {
                var target = linkTargets[t];
                if (!hull.linkedTo.Contains(target)) hull.linkedTo.Add(target);
                if (!target.linkedTo.Contains(hull)) target.linkedTo.Add(hull);
            }

            spawned.Add(hull);
            if (spec.Layer is null) spawnedDefaultLayer.Add(hull);

            var captured = hull;
            var capturedTargets = linkTargets.Count > 0 ? linkTargets.ToArray() : null;
            undoActions.Add(DelegateUndoAction.FromBool(
                $"Remove spawned hull #{captured.ID} ({captured.RoomName})",
                () =>
                {
                    if (captured.Removed) return false;
                    if (capturedTargets is not null)
                    {
                        for (var k = 0; k < capturedTargets.Length; k++)
                        {
                            capturedTargets[k].RemoveLinked(captured);
                        }
                    }
                    MapEntity.SelectedList?.Remove(captured);
                    captured.Remove();
                    return true;
                }));

            succeeded++;
            var mappedHullRect = mapper.FromNativeRect(hull.Rect);
            var linkedIds = hull.linkedTo.Count > 0
                ? hull.linkedTo.Where(e => e is { Removed: false }).Select(e => e.ID).OrderBy(x => x).ToArray()
                : null;
            results.Add(new
            {
                index = i,
                ok = true,
                hullId = hull.ID,
                roomName = hull.RoomName,
                bounds = BaroGeometry.FromBaroRect(mappedHullRect),
                center = BaroGeometry.CenterFromBaroRect(mappedHullRect),
                volume = MathF.Round(hull.Volume),
                isWetRoom = hull.IsWetRoom ? (bool?)true : null,
                isAirlock = hull.IsAirlock ? (bool?)true : null,
                linkedToIds = linkedIds is { Length: > 0 } ? linkedIds : null
            });
        }

        if (!dryRun && spawned.Count > 0)
        {
            if (refreshGaps)
            {
                Gap.UpdateHulls();
            }

            if (Screen.Selected is SubEditorScreen editorScreen && spawnedDefaultLayer.Count > 0)
            {
                try { editorScreen.EntityAddedOrDeleted(spawnedDefaultLayer); } catch { /* ignore */ }
            }

            if (selectSpawned)
            {
                MapEntity.SelectedList.Clear();
                foreach (var h in spawned) MapEntity.SelectedList.Add(h);
                MapEntity.ClearEditingHUD();
            }
        }

        string? undoToken = null;
        if (!dryRun && undoActions.Count > 0)
        {
            var entry = _undoManager.RecordBatch(
                sub,
                Name,
                $"Spawn {spawned.Count} hull(s)",
                undoActions,
                onBatchUndone: refreshGaps ? static () => Gap.UpdateHulls() : null);
            undoToken = entry.UndoToken;
            _logInfo($"{Name}: created {succeeded} hull(s), {failed} failed, {skipped} skipped (undo={undoToken}).");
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

    private static Rectangle ComputeNativeRect(SpawnHullSpec spec, CoordinateMapper mapper)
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

    private static bool TryParseSpecs(JsonElement root, out List<SpawnHullSpec> specs, out string? error)
    {
        specs = new List<SpawnHullSpec>();
        error = null;

        if (!root.TryGetProperty("hulls", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            error = "Missing required array parameter 'hulls'.";
            return false;
        }

        var count = arr.GetArrayLength();
        if (count < 1 || count > MaxHullsPerCall)
        {
            error = $"Parameter 'hulls' must contain between 1 and {MaxHullsPerCall} entries (got {count}).";
            return false;
        }

        specs = new List<SpawnHullSpec>(count);
        var idx = 0;
        foreach (var elem in arr.EnumerateArray())
        {
            if (elem.ValueKind != JsonValueKind.Object)
            {
                error = $"hulls[{idx}] must be a JSON object.";
                return false;
            }

            if (!JsonArgHelper.ValidateAllowedProperties(elem, AllowedHullArgs, out error) ||
                !SubSpawnStructureTool.TryParseOptionalFullBounds(elem, "bounds", out var bounds, out error) ||
                !SubSpawnStructureTool.TryParseOptionalVector2(elem, "position", out var position, out error) ||
                !SubSpawnStructureTool.TryParseOptionalSize(elem, "size", out var size, out error) ||
                !SubSpawnStructureTool.TryParseOptionalRect(elem, "rect", out var rect, out error) ||
                !JsonArgHelper.TryGetString(elem, "roomName", out var roomName, out error) ||
                !SubSpawnStructureTool.TryParseOptionalBool(elem, "isWetRoom", out var isWetRoom, out error) ||
                !SubSpawnStructureTool.TryParseOptionalBool(elem, "isAirlock", out var isAirlock, out error) ||
                !SubSpawnStructureTool.TryParseOptionalBool(elem, "avoidStaying", out var avoidStaying, out error) ||
                !JsonArgHelper.TryGetString(elem, "ambientLight", out var ambientLight, out error) ||
                !JsonArgHelper.TryGetString(elem, "layer", out var layer, out error) ||
                !JsonArgHelper.TryGetUShortList(elem, "linkToHullIds", false, 0, 50, out var linkToHullIds, out error))
            {
                error = $"hulls[{idx}]: {error}";
                return false;
            }

            var geomModes = (bounds is not null ? 1 : 0) + (position.HasValue ? 1 : 0) + (rect is not null ? 1 : 0);
            if (geomModes != 1)
            {
                error = $"hulls[{idx}]: specify exactly one geometry mode: 'bounds', 'position'+'size', or 'rect'.";
                return false;
            }
            if (position.HasValue && size is null)
            {
                error = $"hulls[{idx}]: 'position' requires 'size' for Hull creation.";
                return false;
            }
            if (size is not null && !position.HasValue)
            {
                error = $"hulls[{idx}]: 'size' must be paired with 'position'.";
                return false;
            }

            specs.Add(new SpawnHullSpec(
                bounds, position, size, rect, roomName, isWetRoom, isAirlock, avoidStaying, ambientLight, layer, linkToHullIds));
            idx++;
        }

        return true;
    }

    private sealed record SpawnHullSpec(
        BoundsDto? Bounds,
        Vector2? Position,
        Size2Dto? Size,
        RectDto? Rect,
        string? RoomName,
        bool? IsWetRoom,
        bool? IsAirlock,
        bool? AvoidStaying,
        string? AmbientLight,
        string? Layer,
        List<ushort>? LinkToHullIds);
}
