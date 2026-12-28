using System.Text.Json;
using Barotrauma;
using BarotraumaMcp.Core.Dispatch;
using BarotraumaMcp.Core.Protocol;
using BarotraumaMcp.Core.Submarine;
using BarotraumaMcp.Core.Tools;
using BarotraumaMcp.Mod.Config;
using BarotraumaMcp.Mod.Editor;

namespace BarotraumaMcp.Mod.Tools;

/// <summary>
/// Inspects the currently loaded submarine in the Submarine Editor, including entity counts
/// and optional selected entities. Serializes JSON off the main thread.
/// </summary>
public sealed class SubmarineSummaryTool : IMcpTool
{
    private static readonly HashSet<string> AllowedArgs = new(StringComparer.Ordinal)
    {
        "includeSelected",
        "maxSelected",
        "coordinateSpace"
    };

    private static readonly JsonElement Schema = DelegateMcpTool.ParseSchema(
        """
        {
          "type": "object",
          "properties": {
            "includeSelected": { "type": "boolean", "default": false, "description": "Include brief details of selected entities (use editor_get_selected for full details)." },
            "maxSelected": { "type": "integer", "minimum": 1, "maximum": 200, "default": 50 },
            "coordinateSpace": { "type": "string", "enum": ["default", "mapped", "native"] }
          },
          "additionalProperties": false
        }
        """);

    private readonly IMainThreadDispatcher _dispatcher;
    private readonly Func<ModRuntimeConfig> _configProvider;

    public string Name => "sub_get_summary";
    public string Description => "Get a summary of the loaded submarine (metadata, coordinate system, entity counts, and optional selection).";
    public JsonElement InputSchema => Schema;

    public SubmarineSummaryTool(IMainThreadDispatcher dispatcher, Func<ModRuntimeConfig> configProvider)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _configProvider = configProvider ?? throw new ArgumentNullException(nameof(configProvider));
    }

    public async Task<McpToolCallResult> ExecuteAsync(JsonElement? arguments, CancellationToken cancellationToken)
    {
        if (!JsonArgHelper.TryGetObject(arguments, out var argsObj, out var err) ||
            !JsonArgHelper.ValidateAllowedProperties(argsObj, AllowedArgs, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "includeSelected", false, out var includeSelected, out err) ||
            !JsonArgHelper.TryGetInt(argsObj, "maxSelected", 50, 1, 200, out var maxSelected, out err) ||
            !JsonArgHelper.TryGetCoordinateSpace(argsObj, out var coordinateSpace, out err))
        {
            return McpToolCallResult.Error(err ?? "Invalid arguments.");
        }

        var (payload, error) = await _dispatcher.InvokeAsync(
            () => CaptureSummaryOnMainThread(includeSelected, maxSelected, coordinateSpace),
            cancellationToken).ConfigureAwait(false);

        return error is not null ? McpToolCallResult.Error(error) : McpToolCallResult.Json(payload!);
    }

    private (object? Payload, string? Error) CaptureSummaryOnMainThread(bool includeSelected, int maxSelected, string coordinateSpace)
    {
        var mapper = CoordinateMapperExtensions.FromConfig(_configProvider(), coordinateSpace);
        var isSubEditor = SubEditorScreen.IsSubEditor();
        var sub = isSubEditor ? (SubEditorScreen.MainSub ?? Submarine.MainSub) : Submarine.MainSub;

        if (sub is null)
        {
            return (null, isSubEditor
                ? "Submarine Editor is active, but no submarine is currently loaded."
                : "No submarine is currently loaded. Please open a submarine in the Submarine Editor first.");
        }

        var allEntities = MapEntity.MapEntityList ?? [];
        var hullCount = 0;
        var structureCount = 0;
        var itemCount = 0;
        var gapCount = 0;
        var waypointCount = 0;

        for (var i = 0; i < allEntities.Count; i++)
        {
            var entity = allEntities[i];
            if (!SubEditorContext.BelongsToSubmarine(entity, sub)) continue;

            switch (entity)
            {
                case Item: itemCount++; break;
                case Structure: structureCount++; break;
                case Hull: hullCount++; break;
                case Gap: gapCount++; break;
                case WayPoint: waypointCount++; break;
            }
        }

        object? selectedEntities = null;
        var selectedList = MapEntity.SelectedList;
        if (includeSelected && selectedList is { Count: > 0 })
        {
            var list = new List<object>(Math.Min(selectedList.Count, maxSelected));
            foreach (var e in selectedList)
            {
                if (!SubEditorContext.BelongsToSubmarine(e, sub)) continue;
                list.Add(new
                {
                    id = e.ID,
                    name = e.Name,
                    type = e.GetType().Name,
                    prefabId = e.Prefab?.Identifier.Value,
                    position = mapper.FromNativePoint(e.Position),
                    bounds = mapper.FromNativeBounds(e.Rect)
                });
                if (list.Count >= maxSelected) break;
            }
            if (list.Count > 0) selectedEntities = list;
        }

        var info = sub.Info;
        var desc = info?.Description?.Value;
        if (desc is not null && desc.Length > 300)
        {
            desc = desc.Substring(0, 297) + "...";
        }

        var hiddenSubPos = SubEditorContext.ToPoint2Dto(sub.HiddenSubPosition);
        return (new
        {
            isSubEditor,
            isWiringMode = isSubEditor && SubEditorScreen.IsWiringMode(),
            coordinateSystem = mapper.CreateMetadata(hiddenSubPos),
            info = info is null
                ? null
                : new
                {
                    name = info.Name,
                    description = string.IsNullOrWhiteSpace(desc) ? null : desc,
                    filePath = info.FilePath,
                    submarineClass = info.SubmarineClass.ToString(),
                    submarineType = info.Type.ToString(),
                    tier = info.Tier,
                    price = info.Price,
                    cargoCapacity = info.CargoCapacity,
                    recommendedCrewSizeMin = info.RecommendedCrewSizeMin,
                    recommendedCrewSizeMax = info.RecommendedCrewSizeMax,
                    gameVersion = info.GameVersion?.ToString(),
                    dimensions = new Size2Dto(info.Dimensions.X, info.Dimensions.Y)
                },
            counts = new
            {
                hulls = hullCount,
                structures = structureCount,
                items = itemCount,
                gaps = gapCount,
                waypoints = waypointCount,
                totalMapEntities = allEntities.Count,
                selected = selectedList?.Count ?? 0
            },
            selectedEntities
        }, null);
    }
}
