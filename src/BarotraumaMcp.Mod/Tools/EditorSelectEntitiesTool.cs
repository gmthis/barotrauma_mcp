using System.Text.Json;
using System.Text.Json.Serialization;
using Barotrauma;
using BarotraumaMcp.Core.Dispatch;
using BarotraumaMcp.Core.Protocol;
using BarotraumaMcp.Core.Submarine;
using BarotraumaMcp.Core.Tools;
using BarotraumaMcp.Mod.Config;
using BarotraumaMcp.Mod.Editor;
using Microsoft.Xna.Framework;

namespace BarotraumaMcp.Mod.Tools;

/// <summary>
/// Selects or deselects entities in the Submarine Editor and optionally focuses/zooms the editor camera
/// onto the selected entities for seamless human-in-the-loop review.
/// </summary>
public sealed class EditorSelectEntitiesTool : IMcpTool
{
    private const int MaxReturnedSelectedIds = 200;

    private static readonly HashSet<string> AllowedArgs = new(StringComparer.Ordinal)
    {
        "entityIds",
        "mode",
        "focusCamera",
        "zoom",
        "coordinateSpace"
    };

    private static readonly string[] AllowedModes = ["replace", "add", "remove"];

    private static readonly JsonElement Schema = DelegateMcpTool.ParseSchema(
        """
        {
          "type": "object",
          "properties": {
            "entityIds": {
              "type": "array",
              "items": { "type": "integer", "minimum": 0, "maximum": 65535 },
              "maxItems": 500,
              "description": "Entity IDs ([] with mode='replace' clears selection)."
            },
            "mode": { "type": "string", "enum": ["replace", "add", "remove"], "description": "Default: replace." },
            "focusCamera": { "type": "boolean", "description": "Center camera on selected entities (default false)." },
            "zoom": { "type": "number", "minimum": 0.1, "maximum": 4.0 },
            "coordinateSpace": { "type": "string", "enum": ["default", "mapped", "native"] }
          },
          "required": ["entityIds"],
          "additionalProperties": false
        }
        """);

    private readonly IMainThreadDispatcher _dispatcher;
    private readonly Func<ModRuntimeConfig> _configProvider;
    private readonly Action<string> _logInfo;

    public string Name => "editor_select_entities";
    public string Description => "Select, add, remove, or clear highlighted entities in the Submarine Editor and optionally focus/zoom the camera.";
    public JsonElement InputSchema => Schema;

    public EditorSelectEntitiesTool(
        IMainThreadDispatcher dispatcher,
        Func<ModRuntimeConfig> configProvider,
        Action<string> logInfo)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _configProvider = configProvider ?? throw new ArgumentNullException(nameof(configProvider));
        _logInfo = logInfo ?? throw new ArgumentNullException(nameof(logInfo));
    }

    public async Task<McpToolCallResult> ExecuteAsync(JsonElement? arguments, CancellationToken cancellationToken)
    {
        if (!JsonArgHelper.TryGetObject(arguments, out var argsObj, out var err) ||
            !JsonArgHelper.ValidateAllowedProperties(argsObj, AllowedArgs, out err) ||
            !JsonArgHelper.TryGetUShortList(argsObj, "entityIds", true, 0, 500, out var entityIds, out err) ||
            !JsonArgHelper.TryGetEnumString(argsObj, "mode", "replace", AllowedModes, out var mode, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "focusCamera", false, out var focusCamera, out err) ||
            !JsonArgHelper.TryGetOptionalFloatInRange(argsObj, "zoom", 0.1f, 4.0f, out var zoom, out err) ||
            !JsonArgHelper.TryGetCoordinateSpace(argsObj, out var coordinateSpace, out err))
        {
            return McpToolCallResult.Error(err ?? "Invalid arguments.");
        }

        var distinctIds = new List<ushort>(entityIds!.Count);
        var seen = new HashSet<ushort>();
        foreach (var id in entityIds)
        {
            if (seen.Add(id)) distinctIds.Add(id);
        }

        var (response, error) = await _dispatcher.InvokeAsync(
            () => ExecuteOnMainThread(distinctIds, mode, focusCamera, zoom, coordinateSpace),
            cancellationToken).ConfigureAwait(false);

        return error is not null
            ? McpToolCallResult.Error(error)
            : McpToolCallResult.Json(response!);
    }

    private (EditorSelectEntitiesResponse? Response, string? Error) ExecuteOnMainThread(
        IReadOnlyList<ushort> requestedIds,
        string mode,
        bool focusCamera,
        float? zoom,
        string coordinateSpace)
    {
        var mapper = CoordinateMapperExtensions.FromConfig(_configProvider(), coordinateSpace);
        if (!SubEditorContext.TryGetEditableSubmarine(out var sub, out var guardError) || sub is null)
        {
            return (null, guardError ?? "Submarine Editor is not active.");
        }

        var found = new List<MapEntity>(requestedIds.Count);
        List<ushort>? notFoundIds = null;
        for (var i = 0; i < requestedIds.Count; i++)
        {
            var id = requestedIds[i];
            var entity = SubEditorContext.FindEntityById(sub, id);
            if (entity is not null && !entity.Removed)
            {
                found.Add(entity);
            }
            else
            {
                notFoundIds ??= new List<ushort>();
                notFoundIds.Add(id);
            }
        }

        switch (mode)
        {
            case "replace":
                MapEntity.DeselectAll();
                for (var i = 0; i < found.Count; i++) MapEntity.AddSelection(found[i]);
                break;

            case "add":
                for (var i = 0; i < found.Count; i++) MapEntity.AddSelection(found[i]);
                break;

            case "remove":
                for (var i = 0; i < found.Count; i++) MapEntity.RemoveSelection(found[i]);
                break;
        }

        MapEntity.ClearEditingHUD();

        var cam = GameMain.SubEditorScreen?.Cam ?? Screen.Selected?.Cam;
        var cameraFocused = false;

        if (cam is not null)
        {
            if (focusCamera)
            {
                var minX = float.PositiveInfinity;
                var maxX = float.NegativeInfinity;
                var minY = float.PositiveInfinity;
                var maxY = float.NegativeInfinity;
                var focusCount = 0;

                if (found.Count > 0 && mode != "remove")
                {
                    for (var i = 0; i < found.Count; i++)
                    {
                        var p = found[i].WorldPosition;
                        if (p.X < minX) minX = p.X;
                        if (p.X > maxX) maxX = p.X;
                        if (p.Y < minY) minY = p.Y;
                        if (p.Y > maxY) maxY = p.Y;
                        focusCount++;
                    }
                }
                else if (MapEntity.SelectedList is not null)
                {
                    foreach (var e in MapEntity.SelectedList)
                    {
                        if (!SubEditorContext.BelongsToSubmarine(e, sub)) continue;
                        var p = e.WorldPosition;
                        if (p.X < minX) minX = p.X;
                        if (p.X > maxX) maxX = p.X;
                        if (p.Y < minY) minY = p.Y;
                        if (p.Y > maxY) maxY = p.Y;
                        focusCount++;
                    }
                }

                if (focusCount > 0)
                {
                    var center = new Vector2((minX + maxX) * 0.5f, (minY + maxY) * 0.5f);
                    cam.Position = center;
                    cam.TargetPos = center;
                    cameraFocused = true;
                }
            }

            if (zoom.HasValue)
            {
                var clampedZoom = Math.Clamp(zoom.Value, cam.MinZoom, cam.MaxZoom);
                cam.Zoom = clampedZoom;
                cam.targetZoom = clampedZoom;
            }
        }

        var allSelectedIds = new List<ushort>();
        if (MapEntity.SelectedList is not null)
        {
            foreach (var e in MapEntity.SelectedList)
            {
                if (e is { Removed: false }) allSelectedIds.Add(e.ID);
            }
        }
        allSelectedIds.Sort();

        var totalSelected = allSelectedIds.Count;
        var truncated = totalSelected > MaxReturnedSelectedIds;
        var returnedIds = truncated ? allSelectedIds.GetRange(0, MaxReturnedSelectedIds) : allSelectedIds;

        _logInfo($"{Name}: mode={mode}, matched={found.Count}, totalSelected={totalSelected}{(cameraFocused ? ", focused" : "")}.");

        return (new EditorSelectEntitiesResponse(
            CoordinateSpace: mapper.EffectiveSpace,
            Mode: mode,
            SelectedCount: totalSelected,
            SelectedEntityIds: returnedIds,
            SelectedIdsTruncated: truncated ? true : null,
            NotFoundIds: notFoundIds,
            CameraFocused: cameraFocused ? true : null,
            Camera: cam is null
                ? null
                : new CameraStateDto(mapper.FromNativePoint(cam.Position), cam.Zoom)), null);
    }

    private sealed record CameraStateDto(
        [property: JsonPropertyName("position")] Point2Dto Position,
        [property: JsonPropertyName("zoom")] float Zoom);

    private sealed record EditorSelectEntitiesResponse(
        [property: JsonPropertyName("coordinateSpace")] string CoordinateSpace,
        [property: JsonPropertyName("mode")] string Mode,
        [property: JsonPropertyName("selectedCount")] int SelectedCount,
        [property: JsonPropertyName("selectedEntityIds")] IReadOnlyList<ushort> SelectedEntityIds,
        [property: JsonPropertyName("selectedIdsTruncated")] bool? SelectedIdsTruncated,
        [property: JsonPropertyName("notFoundIds")] IReadOnlyList<ushort>? NotFoundIds,
        [property: JsonPropertyName("cameraFocused")] bool? CameraFocused,
        [property: JsonPropertyName("camera")] CameraStateDto? Camera);
}
