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
/// Reports the current Barotrauma client screen, Submarine Editor state, camera state, and loaded submarine overview.
/// </summary>
public sealed class EditorStatusTool : IMcpTool
{
    private static readonly HashSet<string> AllowedArgs = new(StringComparer.Ordinal)
    {
        "coordinateSpace"
    };

    private static readonly JsonElement Schema = DelegateMcpTool.ParseSchema(
        """
        {
          "type": "object",
          "properties": {
            "coordinateSpace": { "type": "string", "enum": ["default", "mapped", "native"] }
          },
          "additionalProperties": false
        }
        """);

    private readonly IMainThreadDispatcher _dispatcher;
    private readonly Func<ModRuntimeConfig> _configProvider;

    public string Name => "baro_get_status";
    public string Description => "Get Barotrauma client status, active screen, Submarine Editor mode, camera, coordinate settings, and loaded submarine basics.";
    public JsonElement InputSchema => Schema;

    public EditorStatusTool(IMainThreadDispatcher dispatcher, Func<ModRuntimeConfig> configProvider)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _configProvider = configProvider ?? throw new ArgumentNullException(nameof(configProvider));
    }

    public async Task<McpToolCallResult> ExecuteAsync(JsonElement? arguments, CancellationToken cancellationToken)
    {
        if (!JsonArgHelper.TryGetObject(arguments, out var argsObj, out var err) ||
            !JsonArgHelper.ValidateAllowedProperties(argsObj, AllowedArgs, out err) ||
            !JsonArgHelper.TryGetCoordinateSpace(argsObj, out var coordinateSpace, out err))
        {
            return McpToolCallResult.Error(err ?? "Invalid arguments.");
        }

        var snapshot = await _dispatcher.InvokeAsync(
            () => CaptureSnapshot(coordinateSpace),
            cancellationToken).ConfigureAwait(false);
        return McpToolCallResult.Json(snapshot);
    }

    private object CaptureSnapshot(string coordinateSpace)
    {
        var config = _configProvider();
        var mapper = CoordinateMapperExtensions.FromConfig(config, coordinateSpace);
        var selectedScreen = Screen.Selected;
        var isSubEditor = SubEditorScreen.IsSubEditor();
        var mainSub = isSubEditor ? (SubEditorScreen.MainSub ?? Submarine.MainSub) : Submarine.MainSub;
        var cam = selectedScreen?.Cam;
        Point2Dto? hiddenSubPos = mainSub is not null ? SubEditorContext.ToPoint2Dto(mainSub.HiddenSubPosition) : null;

        return new
        {
            gameVersion = GameMain.Version?.ToString() ?? "unknown",
            activeScreen = selectedScreen?.GetType().Name ?? "None",
            isSubEditor,
            isWiringMode = isSubEditor && SubEditorScreen.IsWiringMode(),
            coordinateSystem = mapper.CreateMetadata(hiddenSubPos),
            runtimeConfig = new
            {
                defaultWireHiddenInGame = config.DefaultHiddenInGame,
                undoHistoryLimit = config.UndoHistoryLimit
            },
            camera = cam is null
                ? null
                : new
                {
                    position = mapper.FromNativePoint(cam.Position),
                    zoom = cam.Zoom
                },
            submarine = mainSub?.Info is null
                ? null
                : new
                {
                    name = mainSub.Info.Name,
                    filePath = mainSub.Info.FilePath,
                    submarineClass = mainSub.Info.SubmarineClass.ToString(),
                    tier = mainSub.Info.Tier,
                    price = mainSub.Info.Price,
                    dimensions = new Size2Dto(mainSub.Info.Dimensions.X, mainSub.Info.Dimensions.Y)
                },
            mapEntityCount = MapEntity.MapEntityList?.Count ?? 0,
            selectedEntityCount = MapEntity.SelectedList?.Count ?? 0
        };
    }
}
