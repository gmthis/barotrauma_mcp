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
/// Modifies existing Hull entities (resize via bounds/size/rect, rename roomName, toggle isWetRoom/isAirlock/avoidStaying,
/// update ambientLight/waterVolume/layer) with automatic Gap.UpdateHulls() refresh, dryRun, and McpUndoManager rollback.
/// </summary>
public sealed class SubEditHullsTool : IMcpTool
{
    private const int MaxEditsPerCall = 100;

    private static readonly HashSet<string> AllowedTopLevelArgs = new(StringComparer.Ordinal)
    {
        "dryRun",
        "stopOnError",
        "refreshGaps",
        "coordinateSpace",
        "edits"
    };

    private static readonly HashSet<string> AllowedEditArgs = new(StringComparer.Ordinal)
    {
        "hullId",
        "bounds",
        "size",
        "rect",
        "roomName",
        "isWetRoom",
        "isAirlock",
        "avoidStaying",
        "ambientLight",
        "waterVolume",
        "layer"
    };

    private static readonly JsonElement Schema = DelegateMcpTool.ParseSchema(
        """
        {
          "type": "object",
          "properties": {
            "dryRun": { "type": "boolean", "description": "Validate only (default false)." },
            "stopOnError": { "type": "boolean", "description": "Stop on first error (default false)." },
            "refreshGaps": { "type": "boolean", "description": "Run Gap.UpdateHulls() after resizing (default true)." },
            "coordinateSpace": { "type": "string", "enum": ["default", "mapped", "native"] },
            "edits": {
              "type": "array",
              "minItems": 1,
              "maxItems": 100,
              "items": {
                "type": "object",
                "properties": {
                  "hullId": { "type": "integer", "minimum": 0, "maximum": 65535 },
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
                  "roomName": { "type": "string" },
                  "isWetRoom": { "type": "boolean" },
                  "isAirlock": { "type": "boolean" },
                  "avoidStaying": { "type": "boolean" },
                  "ambientLight": { "type": "string" },
                  "waterVolume": { "type": "number", "minimum": 0, "maximum": 100000000 },
                  "layer": { "type": "string" }
                },
                "required": ["hullId"],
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

    public string Name => "sub_edit_hulls";
    public string Description => "Modify existing Hull entities (bounds/size/rect, roomName, wet/airlock/avoidStaying, ambientLight, waterVolume, layer) with Gap refresh, dryRun, and mcp_undo.";
    public JsonElement InputSchema => Schema;

    public SubEditHullsTool(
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
            !JsonArgHelper.TryGetBool(argsObj, "refreshGaps", true, out var refreshGaps, out err) ||
            !JsonArgHelper.TryGetCoordinateSpace(argsObj, out var coordinateSpace, out err))
        {
            return McpToolCallResult.Error(err ?? "Invalid arguments.");
        }

        if (!TryParseEdits(argsObj, out var edits, out err))
        {
            return McpToolCallResult.Error(err ?? "Invalid 'edits' parameter.");
        }

        var (payload, error) = await _dispatcher.InvokeAsync(
            () => ExecuteOnMainThread(edits, dryRun, stopOnError, refreshGaps, coordinateSpace),
            cancellationToken).ConfigureAwait(false);

        return error is not null
            ? McpToolCallResult.Error(error)
            : McpToolCallResult.Json(payload!);
    }

    private (object? Payload, string? Error) ExecuteOnMainThread(
        List<EditSpec> edits,
        bool dryRun,
        bool stopOnError,
        bool refreshGaps,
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
        var anyResized = false;

        for (var i = 0; i < edits.Count; i++)
        {
            var edit = edits[i];

            var hull = SubEditorContext.FindHullById(sub, edit.HullId);
            if (hull is null || hull.Removed)
            {
                failed++;
                results.Add(new { index = i, hullId = edit.HullId, ok = false, error = $"Hull {edit.HullId} not found." });
                if (stopOnError) { skipped = edits.Count - (i + 1); break; }
                continue;
            }

            Color? ambientColor = null;
            if (!string.IsNullOrWhiteSpace(edit.AmbientLight))
            {
                if (!SubSpawnStructureTool.TryParseColor(edit.AmbientLight, out var c, out var colorErr))
                {
                    failed++;
                    results.Add(new { index = i, hullId = edit.HullId, ok = false, error = colorErr });
                    if (stopOnError) { skipped = edits.Count - (i + 1); break; }
                    continue;
                }
                ambientColor = c;
            }

            Rectangle? newRect = null;
            if (edit.Rect is { } r)
            {
                var nr = mapper.ToNativeRect(r);
                newRect = new Rectangle(nr.X, nr.Y, nr.Width, nr.Height);
            }
            else if (edit.Bounds is { } b)
            {
                var nb = mapper.ToNativeBounds(b);
                var dto = BaroGeometry.BaroRectFromBounds(nb.MinX, nb.MaxX, nb.MinY, nb.MaxY);
                newRect = new Rectangle(dto.X, dto.Y, dto.Width, dto.Height);
            }
            else if (edit.Size is { } sz)
            {
                var dto = BaroGeometry.BaroRectFromCenterAndSize(hull.Position.X, hull.Position.Y, sz.Width, sz.Height);
                newRect = new Rectangle(dto.X, dto.Y, dto.Width, dto.Height);
            }

            if (dryRun)
            {
                var previewRect = newRect ?? hull.Rect;
                var mappedPreview = mapper.FromNativeRect(previewRect);
                succeeded++;
                results.Add(new
                {
                    index = i,
                    hullId = hull.ID,
                    ok = true,
                    roomName = edit.RoomName ?? hull.RoomName,
                    bounds = BaroGeometry.FromBaroRect(mappedPreview),
                    center = BaroGeometry.CenterFromBaroRect(mappedPreview),
                    volume = MathF.Round((float)previewRect.Width * previewRect.Height)
                });
                continue;
            }

            var snap = new HullSnap(
                hull.Rect,
                hull.RoomName,
                hull.IsWetRoom,
                hull.IsAirlock,
                hull.AvoidStaying,
                hull.AmbientLight,
                hull.WaterVolume,
                hull.Layer);

            if (newRect.HasValue)
            {
                hull.Rect = newRect.Value;
                anyResized = true;
            }
            if (edit.RoomName is not null) hull.RoomName = edit.RoomName;
            if (edit.IsWetRoom.HasValue) hull.IsWetRoom = edit.IsWetRoom.Value;
            if (edit.IsAirlock.HasValue) hull.IsAirlock = edit.IsAirlock.Value;
            if (edit.AvoidStaying.HasValue) hull.AvoidStaying = edit.AvoidStaying.Value;
            if (ambientColor.HasValue) hull.AmbientLight = ambientColor.Value;
            if (edit.WaterVolume.HasValue) hull.WaterVolume = edit.WaterVolume.Value;
            if (edit.Layer is not null) hull.Layer = edit.Layer;

            modified.Add(hull);

            var captured = hull;
            undoActions.Add(DelegateUndoAction.FromBool(
                $"Restore hull #{captured.ID}",
                () =>
                {
                    if (captured.Removed) return false;
                    captured.Rect = snap.Rect;
                    captured.RoomName = snap.RoomName;
                    captured.IsWetRoom = snap.IsWetRoom;
                    captured.IsAirlock = snap.IsAirlock;
                    captured.AvoidStaying = snap.AvoidStaying;
                    captured.AmbientLight = snap.AmbientLight;
                    captured.WaterVolume = snap.WaterVolume;
                    captured.Layer = snap.Layer;
                    return true;
                }));

            succeeded++;
            var mappedHullRect = mapper.FromNativeRect(hull.Rect);
            results.Add(new
            {
                index = i,
                hullId = hull.ID,
                ok = true,
                roomName = hull.RoomName,
                bounds = BaroGeometry.FromBaroRect(mappedHullRect),
                center = BaroGeometry.CenterFromBaroRect(mappedHullRect),
                volume = MathF.Round(hull.Volume),
                isWetRoom = hull.IsWetRoom ? (bool?)true : null,
                isAirlock = hull.IsAirlock ? (bool?)true : null
            });
        }

        string? undoToken = null;
        if (!dryRun && modified.Count > 0)
        {
            var needGapRefresh = refreshGaps && anyResized;
            if (needGapRefresh)
            {
                Gap.UpdateHulls();
            }
            var modifiedSnapshot = modified.ToArray();
            SubEditorContext.RefreshEditorHudIfSelected(modifiedSnapshot);

            if (undoActions.Count > 0)
            {
                var entry = _undoManager.RecordBatch(
                    sub,
                    Name,
                    $"Edit {modifiedSnapshot.Length} hull(s)",
                    undoActions,
                    onBatchUndone: () =>
                    {
                        if (needGapRefresh) Gap.UpdateHulls();
                        SubEditorContext.RefreshEditorHudIfSelected(modifiedSnapshot);
                    });
                undoToken = entry.UndoToken;
                _logInfo($"{Name}: updated {succeeded} hull(s), {failed} failed (undo={undoToken}).");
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
                !JsonArgHelper.TryGetOptionalUShort(elem, "hullId", out var hullId, out error) ||
                !SubSpawnStructureTool.TryParseOptionalFullBounds(elem, "bounds", out var bounds, out error) ||
                !SubSpawnStructureTool.TryParseOptionalSize(elem, "size", out var size, out error) ||
                !SubSpawnStructureTool.TryParseOptionalRect(elem, "rect", out var rect, out error) ||
                !JsonArgHelper.TryGetString(elem, "roomName", out var roomName, out error) ||
                !SubSpawnStructureTool.TryParseOptionalBool(elem, "isWetRoom", out var isWetRoom, out error) ||
                !SubSpawnStructureTool.TryParseOptionalBool(elem, "isAirlock", out var isAirlock, out error) ||
                !SubSpawnStructureTool.TryParseOptionalBool(elem, "avoidStaying", out var avoidStaying, out error) ||
                !JsonArgHelper.TryGetString(elem, "ambientLight", out var ambientLight, out error) ||
                !JsonArgHelper.TryGetOptionalFloatInRange(elem, "waterVolume", 0f, 100000000f, out var waterVolume, out error) ||
                !JsonArgHelper.TryGetString(elem, "layer", out var layer, out error))
            {
                error = $"edits[{idx}]: {error}";
                return false;
            }

            if (hullId is null)
            {
                error = $"edits[{idx}]: missing required parameter 'hullId'.";
                return false;
            }

            var geomCount = (bounds is not null ? 1 : 0) + (size is not null ? 1 : 0) + (rect is not null ? 1 : 0);
            if (geomCount > 1)
            {
                error = $"edits[{idx}]: specify at most one of 'bounds', 'size', or 'rect'.";
                return false;
            }

            edits.Add(new EditSpec(hullId.Value, bounds, size, rect, roomName, isWetRoom, isAirlock, avoidStaying, ambientLight, waterVolume, layer));
            idx++;
        }

        return true;
    }

    private sealed record EditSpec(
        ushort HullId,
        BoundsDto? Bounds,
        Size2Dto? Size,
        RectDto? Rect,
        string? RoomName,
        bool? IsWetRoom,
        bool? IsAirlock,
        bool? AvoidStaying,
        string? AmbientLight,
        float? WaterVolume,
        string? Layer);

    private sealed record HullSnap(
        Rectangle Rect,
        string? RoomName,
        bool IsWetRoom,
        bool IsAirlock,
        bool AvoidStaying,
        Color AmbientLight,
        float WaterVolume,
        string? Layer);
}
