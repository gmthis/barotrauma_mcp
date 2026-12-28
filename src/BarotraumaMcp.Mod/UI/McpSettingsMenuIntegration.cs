using Barotrauma;
using Barotrauma.Plugins;
using Microsoft.Xna.Framework;

namespace BarotraumaMcp.Mod.UI;

/// <summary>
/// Integrates a live MCP Server configuration & status panel into Barotrauma's native
/// Settings -> Mod Settings menu using the official Barotrauma.Plugins.ISettingsService.OverrideUI.
/// Zero Harmony patches or third-party host dependencies required.
/// </summary>
public sealed class McpSettingsMenuIntegration : IDisposable
{
    public sealed record ServerStatusSnapshot(
        bool IsRunning,
        string EndpointUrl,
        int ToolCount,
        int UndoCount,
        string ScreenName,
        string Host,
        int Port,
        string EndpointPath,
        bool AutoStart,
        bool DefaultHiddenInGame,
        bool MapCoordinatesToOrigin,
        float CoordinateOriginX,
        float CoordinateOriginY,
        string? LastError);

    public sealed record ConfigSaveRequest(
        string Host,
        int Port,
        bool AutoStart,
        bool DefaultHiddenInGame,
        bool MapCoordinatesToOrigin,
        float CoordinateOriginX,
        float CoordinateOriginY);

    public sealed record ApplyResult(bool Ok, string Message);

    private readonly Func<ServerStatusSnapshot> _getStatus;
    private readonly Func<ConfigSaveRequest, ApplyResult> _saveAndRestart;
    private readonly Func<ApplyResult> _startServer;
    private readonly Func<ApplyResult> _stopServer;
    private readonly Func<ApplyResult> _restartServer;
    private readonly Action<string> _logInfo;
    private readonly Action<string> _logWarning;

    private ISettingsService? _settingsService;
    private bool _disposed;

    public McpSettingsMenuIntegration(
        Func<ServerStatusSnapshot> getStatus,
        Func<ConfigSaveRequest, ApplyResult> saveAndRestart,
        Func<ApplyResult> startServer,
        Func<ApplyResult> stopServer,
        Func<ApplyResult> restartServer,
        Action<string> logInfo,
        Action<string> logWarning)
    {
        _getStatus = getStatus ?? throw new ArgumentNullException(nameof(getStatus));
        _saveAndRestart = saveAndRestart ?? throw new ArgumentNullException(nameof(saveAndRestart));
        _startServer = startServer ?? throw new ArgumentNullException(nameof(startServer));
        _stopServer = stopServer ?? throw new ArgumentNullException(nameof(stopServer));
        _restartServer = restartServer ?? throw new ArgumentNullException(nameof(restartServer));
        _logInfo = logInfo ?? throw new ArgumentNullException(nameof(logInfo));
        _logWarning = logWarning ?? throw new ArgumentNullException(nameof(logWarning));
    }

    public bool TryRegister(ISettingsService? settingsService)
    {
        if (_disposed || _settingsService is not null)
        {
            return false;
        }

        if (settingsService is null)
        {
            _logWarning("Native ISettingsService was not available; skipping in-game Settings Menu registration.");
            return false;
        }

        try
        {
            settingsService.OverrideUI = BuildSettingsUI;
            _settingsService = settingsService;
            TryRefreshOpenSettingsMenu();
            var pkgName = settingsService.ContentPackage?.Name ?? "Barotrauma MCP Server";
            _logInfo($"Registered in-game Mod Settings panel under '{pkgName}'.");
            return true;
        }
        catch (Exception ex)
        {
            _logWarning($"Failed to register in-game Settings Menu panel: {ex.Message}");
            CleanupInternal();
            return false;
        }
    }

    private void BuildSettingsUI(GUIFrame content)
    {
        if (_disposed || content is null)
        {
            return;
        }

        try
        {
            BuildSettingsUIInternal(content);
        }
        catch (Exception ex)
        {
            _logWarning($"Error building in-game MCP Settings UI: {ex.Message}");
        }
    }

    private void BuildSettingsUIInternal(GUIFrame content)
    {
        var initial = _getStatus();

        // Title
        _ = new GUITextBlock(
            new RectTransform(new Vector2(1.0f, 0.06f), content.RectTransform),
            "Barotrauma MCP Server",
            textColor: Color.Cyan,
            font: GUIStyle.SubHeadingFont,
            textAlignment: Alignment.CenterLeft);

        // Live status rows
        var statusValueText = CreateKeyValueRow(content, "Status", string.Empty, 0.055f);
        var endpointValueText = CreateKeyValueRow(content, "Endpoint", string.Empty, 0.055f);
        var detailsValueText = CreateKeyValueRow(content, "Runtime Info", string.Empty, 0.055f);

        // Spacer + Configuration Heading
        _ = new GUIFrame(new RectTransform(new Vector2(1.0f, 0.015f), content.RectTransform), style: null);
        _ = new GUITextBlock(
            new RectTransform(new Vector2(1.0f, 0.055f), content.RectTransform),
            "Server Configuration (mcp_config.json)",
            font: GUIStyle.SubHeadingFont,
            textAlignment: Alignment.CenterLeft);

        // Port input
        var portRow = CreateRowLayout(content, 0.065f);
        _ = new GUITextBlock(
            new RectTransform(new Vector2(0.35f, 1.0f), portRow.RectTransform),
            "Port (1 - 65535):",
            textAlignment: Alignment.CenterLeft);
        var portInput = new GUINumberInput(
            new RectTransform(new Vector2(0.45f, 0.85f), portRow.RectTransform),
            NumberType.Int,
            relativeButtonAreaWidth: 0.2f)
        {
            MinValueInt = 1,
            MaxValueInt = 65535,
            IntValue = initial.Port,
            ToolTip = "TCP port for the embedded MCP Streamable HTTP server (default 27016)."
        };

        // Host input
        var hostRow = CreateRowLayout(content, 0.065f);
        _ = new GUITextBlock(
            new RectTransform(new Vector2(0.35f, 1.0f), hostRow.RectTransform),
            "Host:",
            textAlignment: Alignment.CenterLeft);
        var hostInput = new GUITextBox(
            new RectTransform(new Vector2(0.45f, 0.85f), hostRow.RectTransform),
            text: initial.Host)
        {
            ToolTip = "Bind address (recommended: 127.0.0.1 for local-only access)."
        };

        // AutoStart tickbox (wrapped in GUIFrame matching official Barotrauma.Plugins.BooleanSetting.CreateUI)
        var autoStartFrame = new GUIFrame(
            new RectTransform(new Vector2(1.0f, 0.055f), content.RectTransform),
            style: null);
        var autoStartTick = new GUITickBox(
            new RectTransform(Vector2.One, autoStartFrame.RectTransform),
            "Auto-start MCP server when plugin loads")
        {
            Selected = initial.AutoStart
        };

        // Default wire visibility tickbox (Selected = show in game by default => defaultHiddenInGame = false)
        var showWiresFrame = new GUIFrame(
            new RectTransform(new Vector2(1.0f, 0.055f), content.RectTransform),
            style: null);
        var showWiresByDefaultTick = new GUITickBox(
            new RectTransform(Vector2.One, showWiresFrame.RectTransform),
            "Show newly wired cables in game by default (uncheck to hide by default)")
        {
            Selected = !initial.DefaultHiddenInGame,
            ToolTip = "Controls defaultHiddenInGame in mcp_config.json when sub_edit_wiring omits hiddenInGame."
        };

        // Coordinate origin mapping tickbox
        var mapCoordsFrame = new GUIFrame(
            new RectTransform(new Vector2(1.0f, 0.055f), content.RectTransform),
            style: null);
        var mapCoordsTick = new GUITickBox(
            new RectTransform(Vector2.One, mapCoordsFrame.RectTransform),
            "Map MCP coordinates to origin (0, 0) by default (mapCoordinatesToOrigin)")
        {
            Selected = initial.MapCoordinatesToOrigin,
            ToolTip = "When enabled, MCP (0,0) maps to (coordinateOriginX, coordinateOriginY) in Barotrauma world space (default 50000, 15000)."
        };

        // Coordinate origin X / Y inputs
        var originRow = CreateRowLayout(content, 0.065f);
        _ = new GUITextBlock(
            new RectTransform(new Vector2(0.22f, 1.0f), originRow.RectTransform),
            "Origin X / Y:",
            textAlignment: Alignment.CenterLeft);
        var originXInput = new GUINumberInput(
            new RectTransform(new Vector2(0.32f, 0.85f), originRow.RectTransform),
            NumberType.Float,
            relativeButtonAreaWidth: 0.2f)
        {
            MinValueFloat = -1000000f,
            MaxValueFloat = 1000000f,
            DecimalsToDisplay = 1,
            FloatValue = initial.CoordinateOriginX,
            ToolTip = "Native Barotrauma world X coordinate mapped to (0, 0) (default 50000)."
        };
        var originYInput = new GUINumberInput(
            new RectTransform(new Vector2(0.32f, 0.85f), originRow.RectTransform),
            NumberType.Float,
            relativeButtonAreaWidth: 0.2f)
        {
            MinValueFloat = -1000000f,
            MaxValueFloat = 1000000f,
            DecimalsToDisplay = 1,
            FloatValue = initial.CoordinateOriginY,
            ToolTip = "Native Barotrauma world Y coordinate mapped to (0, 0) (default 15000)."
        };

        // Spacer + Control Buttons
        _ = new GUIFrame(new RectTransform(new Vector2(1.0f, 0.015f), content.RectTransform), style: null);
        var buttonRow = CreateRowLayout(content, 0.075f);

        var saveRestartBtn = new GUIButton(
            new RectTransform(new Vector2(0.32f, 0.85f), buttonRow.RectTransform),
            "Save & Restart",
            style: "GUIButtonSmall");

        var toggleBtn = new GUIButton(
            new RectTransform(new Vector2(0.24f, 0.85f), buttonRow.RectTransform),
            initial.IsRunning ? "Stop" : "Start",
            style: "GUIButtonSmall");

        var restartBtn = new GUIButton(
            new RectTransform(new Vector2(0.20f, 0.85f), buttonRow.RectTransform),
            "Restart",
            style: "GUIButtonSmall");

        var refreshBtn = new GUIButton(
            new RectTransform(new Vector2(0.18f, 0.85f), buttonRow.RectTransform),
            "Refresh",
            style: "GUIButtonSmall");

        // Feedback banner
        var feedbackText = new GUITextBlock(
            new RectTransform(new Vector2(1.0f, 0.08f), content.RectTransform),
            string.Empty,
            textColor: Color.LightGray,
            textAlignment: Alignment.CenterLeft,
            wrap: true);

        void UpdateStatusDisplay(string? feedbackMessage = null, bool feedbackIsError = false)
        {
            var snap = _getStatus();
            statusValueText.Text = snap.IsRunning ? "RUNNING" : "STOPPED";
            statusValueText.TextColor = snap.IsRunning ? GUIStyle.Green : GUIStyle.Red;
            endpointValueText.Text = snap.EndpointUrl;
            detailsValueText.Text = $"Tools: {snap.ToolCount}  |  Undo: {snap.UndoCount}  |  Screen: {snap.ScreenName}";
            toggleBtn.Text = snap.IsRunning ? "Stop" : "Start";

            if (!string.IsNullOrWhiteSpace(feedbackMessage))
            {
                feedbackText.Text = feedbackMessage;
                feedbackText.TextColor = feedbackIsError ? GUIStyle.Red : GUIStyle.Green;
            }
            else if (!string.IsNullOrWhiteSpace(snap.LastError))
            {
                feedbackText.Text = $"Last error: {snap.LastError}";
                feedbackText.TextColor = GUIStyle.Red;
            }
        }

        saveRestartBtn.OnClicked = (_, _) =>
        {
            var host = hostInput.Text?.Trim() ?? string.Empty;
            var port = portInput.IntValue;
            var autoStart = autoStartTick.Selected;
            var defaultHiddenInGame = !showWiresByDefaultTick.Selected;
            var mapCoordinatesToOrigin = mapCoordsTick.Selected;
            var originX = originXInput.FloatValue;
            var originY = originYInput.FloatValue;

            if (string.IsNullOrWhiteSpace(host))
            {
                UpdateStatusDisplay("Host cannot be empty (e.g. 127.0.0.1).", feedbackIsError: true);
                return true;
            }

            if (port is < 1 or > 65535)
            {
                UpdateStatusDisplay($"Port must be between 1 and 65535 (got {port}).", feedbackIsError: true);
                return true;
            }

            if (!float.IsFinite(originX) || !float.IsFinite(originY))
            {
                UpdateStatusDisplay("Coordinate Origin X and Y must be finite numbers.", feedbackIsError: true);
                return true;
            }

            var res = _saveAndRestart(new ConfigSaveRequest(
                host,
                port,
                autoStart,
                defaultHiddenInGame,
                mapCoordinatesToOrigin,
                originX,
                originY));
            UpdateStatusDisplay(res.Message, feedbackIsError: !res.Ok);
            return true;
        };

        toggleBtn.OnClicked = (_, _) =>
        {
            var snap = _getStatus();
            var res = snap.IsRunning ? _stopServer() : _startServer();
            UpdateStatusDisplay(res.Message, feedbackIsError: !res.Ok);
            return true;
        };

        restartBtn.OnClicked = (_, _) =>
        {
            var res = _restartServer();
            var snap = _getStatus();
            portInput.IntValue = snap.Port;
            hostInput.Text = snap.Host;
            autoStartTick.Selected = snap.AutoStart;
            showWiresByDefaultTick.Selected = !snap.DefaultHiddenInGame;
            mapCoordsTick.Selected = snap.MapCoordinatesToOrigin;
            originXInput.FloatValue = snap.CoordinateOriginX;
            originYInput.FloatValue = snap.CoordinateOriginY;
            UpdateStatusDisplay(res.Message, feedbackIsError: !res.Ok);
            return true;
        };

        refreshBtn.OnClicked = (_, _) =>
        {
            var snap = _getStatus();
            portInput.IntValue = snap.Port;
            hostInput.Text = snap.Host;
            autoStartTick.Selected = snap.AutoStart;
            showWiresByDefaultTick.Selected = !snap.DefaultHiddenInGame;
            mapCoordsTick.Selected = snap.MapCoordinatesToOrigin;
            originXInput.FloatValue = snap.CoordinateOriginX;
            originYInput.FloatValue = snap.CoordinateOriginY;
            UpdateStatusDisplay("Status refreshed.", feedbackIsError: false);
            return true;
        };

        UpdateStatusDisplay();
    }

    private static GUILayoutGroup CreateRowLayout(GUIFrame content, float relativeHeight)
    {
        var rowFrame = new GUIFrame(
            new RectTransform(new Vector2(1.0f, relativeHeight), content.RectTransform),
            style: null);
        return new GUILayoutGroup(
            new RectTransform(Vector2.One, rowFrame.RectTransform),
            isHorizontal: true,
            childAnchor: Anchor.CenterLeft)
        {
            RelativeSpacing = 0.02f
        };
    }

    private static GUITextBlock CreateKeyValueRow(GUIFrame content, string label, string initialValue, float relativeHeight = 0.06f)
    {
        var row = CreateRowLayout(content, relativeHeight);
        _ = new GUITextBlock(
            new RectTransform(new Vector2(0.28f, 1.0f), row.RectTransform),
            label + ":",
            textColor: Color.LightGray,
            textAlignment: Alignment.CenterLeft);
        return new GUITextBlock(
            new RectTransform(new Vector2(0.70f, 1.0f), row.RectTransform),
            initialValue,
            textAlignment: Alignment.CenterLeft);
    }

    private static void TryRefreshOpenSettingsMenu()
    {
        try
        {
            SettingsMenu.Instance?.RecreateModSettingsTab(dontAddSettings: false, shouldNotifySettings: false);
        }
        catch
        {
            // Ignore if SettingsMenu is not currently open or mid-transition
        }
    }

    private void CleanupInternal()
    {
        if (_settingsService is not null)
        {
            var svc = _settingsService;
            _settingsService = null;

            try
            {
                svc.OverrideUI = null;
            }
            catch
            {
                // Ignore during shutdown / plugin unload
            }

            TryRefreshOpenSettingsMenu();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CleanupInternal();
    }
}
