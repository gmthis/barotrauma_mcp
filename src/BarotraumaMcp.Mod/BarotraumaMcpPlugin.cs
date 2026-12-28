using System.Reflection;
using Barotrauma;
using Barotrauma.Plugins;
using BarotraumaMcp.Core.Dispatch;
using BarotraumaMcp.Core.Protocol;
using BarotraumaMcp.Core.Tools;
using BarotraumaMcp.Core.Transport;
using BarotraumaMcp.Mod.Config;
using BarotraumaMcp.Mod.Editor;
using BarotraumaMcp.Mod.Tools;
using BarotraumaMcp.Mod.UI;
using BarotraumaMcp.Mod.Undo;
using Microsoft.Xna.Framework;

namespace BarotraumaMcp.Mod;

/// <summary>
/// Native Barotrauma 1.15 client plugin entry point hosting the embedded MCP Streamable HTTP server.
/// Requires zero third-party runtime dependencies.
/// </summary>
public sealed class BarotraumaMcpPlugin : IBarotraumaPlugin
{
    private const string LogPrefix = "[BarotraumaMCP]";

    private ISimpleHookService? _hookService;
    private IDebugConsole? _debugConsole;
    private ISettingsService? _settingsService;
    private IContentPackageRetrievalService? _contentPackageService;

    private MainThreadDispatcher? _dispatcher;
    private McpToolRegistry? _toolRegistry;
    private McpUndoManager? _undoManager;
    private McpHttpServer? _server;
    private McpSettingsMenuIntegration? _settingsMenu;
    private ModRuntimeConfig _config = new();
    private string? _lastServerError;
    private PluginOnPostUpdateDelegate? _postUpdateDelegate;
    private Screen? _lastObservedScreen;
    private WeakReference<Submarine>? _lastObservedSubRef;
    private readonly List<string> _registeredCommandNames = new();
    private readonly List<DebugConsole.Command> _fallbackCommands = new();
    private bool _disposed;

    public BarotraumaMcpPlugin()
    {
    }

    public void Init()
    {
        _debugConsole = TryGetNativeService<IDebugConsole>();
        _hookService = TryGetNativeService<ISimpleHookService>();
        _settingsService = TryGetNativeService<ISettingsService>();
        _contentPackageService = TryGetNativeService<IContentPackageRetrievalService>();

        var modDir = ResolveModDirectory();
        _config = ModRuntimeConfig.LoadFromDirectory(modDir, LogWarning);

        _dispatcher = new MainThreadDispatcher(TimeSpan.FromMilliseconds(_config.MainThreadTimeoutMs));
        _dispatcher.BindCurrentThreadAsMain();

        _undoManager = new McpUndoManager(_config.UndoHistoryLimit);

        _toolRegistry = new McpToolRegistry();
        RegisterBuiltInTools(_toolRegistry, _dispatcher, _undoManager);

        _server = CreateServer(_toolRegistry, _config);

        // Hook Barotrauma's native post-update loop so the dispatcher drains on EVERY screen
        // (MainMenuScreen, SubEditorScreen, TestScreen, GameScreen).
        _postUpdateDelegate = OnGamePostUpdate;
        if (_hookService is not null)
        {
            try
            {
                _hookService.RegisterHook(_postUpdateDelegate);
            }
            catch (Exception ex)
            {
                LogWarning($"Could not register PluginOnPostUpdateDelegate: {ex.Message}");
                _postUpdateDelegate = null;
            }
        }
        else
        {
            LogWarning("ISimpleHookService was not available; main-thread MCP dispatch will not run.");
            _postUpdateDelegate = null;
        }

        RegisterConsoleCommands();

        if (_config.AutoStart)
        {
            TryStartServer();
        }
        else
        {
            LogInfo("Initialized with autoStart=false. Run 'mcp_start' in console to start the MCP server.");
        }

        _settingsMenu = new McpSettingsMenuIntegration(
            getStatus: GetServerStatusSnapshot,
            saveAndRestart: SaveConfigAndRestart,
            startServer: StartServerWithResult,
            stopServer: StopServerWithResult,
            restartServer: RestartServerFromDiskWithResult,
            logInfo: LogInfo,
            logWarning: LogWarning);
        _settingsMenu.TryRegister(_settingsService);
    }

    public void OnContentLoaded()
    {
        if (_server?.IsRunning == true)
        {
            LogInfo($"Ready for Submarine Editor MCP clients at {_server.Options.EndpointUrl} ({_toolRegistry?.Count ?? 0} tools registered).");
        }
    }

    private void OnGamePostUpdate(float deltaTime)
    {
        _dispatcher?.DrainPending();

        var currentScreen = Screen.Selected;
        if (!ReferenceEquals(currentScreen, _lastObservedScreen))
        {
            var wasSubEditor = _lastObservedScreen is SubEditorScreen;
            _lastObservedScreen = currentScreen;
            if (currentScreen is SubEditorScreen)
            {
                LogInfo($"Entered Submarine Editor. MCP endpoint: {_server?.Options.EndpointUrl ?? "stopped"}");
            }
            else if (wasSubEditor && _undoManager is { Count: > 0 })
            {
                // Release strong references to edited entities when leaving the Submarine Editor
                _undoManager.Clear();
                _lastObservedSubRef = null;
            }
        }

        // Clear undo stack when the loaded submarine instance changes so old Submarine graphs can be GC'd
        var activeSub = currentScreen is SubEditorScreen ? SubEditorScreen.MainSub : null;
        if (activeSub is not null)
        {
            if (_lastObservedSubRef is null ||
                !_lastObservedSubRef.TryGetTarget(out var prevSub) ||
                !ReferenceEquals(prevSub, activeSub))
            {
                if (_undoManager is { Count: > 0 })
                {
                    _undoManager.Clear();
                }
                _lastObservedSubRef = new WeakReference<Submarine>(activeSub);
            }
        }
        else if (_lastObservedSubRef is not null)
        {
            if (_undoManager is { Count: > 0 })
            {
                _undoManager.Clear();
            }
            _lastObservedSubRef = null;
        }
    }

    private TService? TryGetNativeService<TService>() where TService : class, IPluginService
    {
        try
        {
            return PluginServiceProvider.GetService<TService>();
        }
        catch (Exception ex)
        {
            DebugConsole.ThrowError($"{LogPrefix} Failed to acquire native plugin service {typeof(TService).Name}: {ex.Message}", ex);
            return null;
        }
    }

    private void RegisterBuiltInTools(McpToolRegistry registry, IMainThreadDispatcher dispatcher, McpUndoManager undoManager)
    {
        Func<ModRuntimeConfig> configProvider = () => _config;

        // Status, summary & diagnostics
        registry.Register(new EditorStatusTool(dispatcher, configProvider));
        registry.Register(new SubmarineSummaryTool(dispatcher, configProvider));
        registry.Register(new SubRunDiagnosticsTool(dispatcher));

        // Hulls, wiring, circuit box & catalog queries
        registry.Register(new SubGetHullsTool(dispatcher, configProvider));
        registry.Register(new SubGetWiringGraphTool(dispatcher, configProvider));
        registry.Register(new SubGetCircuitBoxGraphTool(dispatcher));
        registry.Register(new SubQueryItemsTool(dispatcher, configProvider));
        registry.Register(new SubGetItemsDetailTool(dispatcher, configProvider));
        registry.Register(new SubQueryStructuresTool(dispatcher, configProvider));
        registry.Register(new SubGetWayPointsTool(dispatcher, configProvider));
        registry.Register(new BaroSearchPrefabsTool(dispatcher));
        registry.Register(new BaroGetEditorCatalogTool(dispatcher));

        // Property, wiring, circuit box & inventory editing
        registry.Register(new SubSetItemPropertiesTool(dispatcher, undoManager, configProvider, LogInfo));
        registry.Register(new SubEditWiringTool(dispatcher, undoManager, configProvider, LogInfo));
        registry.Register(new SubEditCircuitBoxTool(dispatcher, undoManager, LogInfo));
        registry.Register(new SubEditInventoryTool(dispatcher, undoManager, configProvider, LogInfo));

        // Entity, structure, hull, gap & waypoint construction
        registry.Register(new SubSpawnItemTool(dispatcher, undoManager, configProvider, LogInfo));
        registry.Register(new SubSpawnStructureTool(dispatcher, undoManager, configProvider, LogInfo));
        registry.Register(new SubEditStructuresTool(dispatcher, undoManager, configProvider, LogInfo));
        registry.Register(new SubSpawnHullTool(dispatcher, undoManager, configProvider, LogInfo));
        registry.Register(new SubEditHullsTool(dispatcher, undoManager, configProvider, LogInfo));
        registry.Register(new SubSpawnGapTool(dispatcher, undoManager, configProvider, LogInfo));
        registry.Register(new SubLinkEntitiesTool(dispatcher, undoManager, LogInfo));
        registry.Register(new SubEditWayPointsTool(dispatcher, undoManager, configProvider, LogInfo));
        registry.Register(new SubMoveEntitiesTool(dispatcher, undoManager, configProvider, LogInfo));
        registry.Register(new SubDeleteEntitiesTool(dispatcher, undoManager, LogInfo));
        registry.Register(new SubCloneEntitiesTool(dispatcher, undoManager, configProvider, LogInfo));

        // Item assemblies, editor interaction & undo
        registry.Register(new SubSpawnItemAssemblyTool(dispatcher, undoManager, configProvider, LogInfo));
        registry.Register(new EditorSaveItemAssemblyTool(dispatcher, undoManager, LogInfo));
        registry.Register(new EditorDeleteItemAssemblyTool(dispatcher, undoManager, LogInfo));
        registry.Register(new EditorSelectEntitiesTool(dispatcher, configProvider, LogInfo));
        registry.Register(new EditorGetSelectedTool(dispatcher, configProvider));
        registry.Register(new EditorTakeScreenshotTool(dispatcher, ResolveModDirectory, configProvider, LogInfo));
        registry.Register(new McpUndoTool(dispatcher, undoManager, LogInfo));
    }

    private McpHttpServer CreateServer(McpToolRegistry registry, ModRuntimeConfig config)
    {
        var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.2.0";
        var options = new McpServerOptions
        {
            Host = config.Host,
            Port = config.Port,
            EndpointPath = config.EndpointPath,
            ServerInfo = new McpServerInfo
            {
                Name = "barotrauma-subeditor-mcp",
                Version = version
            },
            Instructions =
                "Barotrauma Submarine Editor MCP server (Y-up pixels: X right, Y up; Rect.Y is top). " +
                "coordinateSpace='default'|'mapped'|'native' ('default' is " +
                $"{(config.MapCoordinatesToOrigin ? $"mapped origin ({config.CoordinateOriginX},{config.CoordinateOriginY})->(0,0)" : "native")}). " +
                "Use baro_get_status for runtimeConfig; sub_spawn_item supports absolute position, anchorEntityId relative placement, or containerItemId; " +
                "sub_move_entities supports explicit moves or anchorEntityId+entityIds; sub_edit_waypoints handles both path waypoints and spawnpoints.",
            LogInfo = LogInfo,
            LogWarning = LogWarning,
            LogError = LogError
        };

        return new McpHttpServer(registry, options);
    }

    private void RegisterConsoleCommands()
    {
        RegisterCommand(
            "mcp_status",
            "Show Barotrauma MCP server status, endpoint, and registered tools.",
            _ =>
            {
                var running = _server?.IsRunning == true;
                var url = _server?.Options.EndpointUrl ?? $"http://{_config.Host}:{_config.Port}{_config.EndpointPath}";
                var toolCount = _toolRegistry?.Count ?? 0;
                var screen = Screen.Selected?.GetType().Name ?? "None";
                var undoCount = _undoManager?.Count ?? 0;
                LogInfo($"Status: {(running ? "RUNNING" : "STOPPED")} | Endpoint: {url} | Tools: {toolCount} | Undo: {undoCount} | Screen: {screen}");
            });

        RegisterCommand(
            "mcp_undo",
            "Undo recent MCP Submarine Editor write operations. Usage: mcp_undo [steps|list]",
            args =>
            {
                if (_undoManager is null)
                {
                    LogWarning("Undo manager is not initialized.");
                    return;
                }

                if (args is { Length: > 0 } &&
                    string.Equals(args[0], "list", StringComparison.OrdinalIgnoreCase))
                {
                    SubEditorContext.TryGetActiveSubmarine(out var activeSub, out _, out _);
                    var history = _undoManager.ListHistory(activeSub);
                    if (history.Count == 0)
                    {
                        LogInfo("MCP undo history is empty.");
                        return;
                    }

                    LogInfo($"MCP undo history ({history.Count}/{_undoManager.MaxEntries}):");
                    foreach (var entry in history.Take(15))
                    {
                        var matchTag = entry.MatchesCurrentSubmarine ? "" : " [other sub]";
                        LogInfo($"  {entry.UndoToken} | {entry.ToolName} | {entry.Description}{matchTag}");
                    }
                    return;
                }

                var steps = 1;
                if (args is { Length: > 0 })
                {
                    if (!int.TryParse(args[0], out steps) || steps < 1 || steps > 10)
                    {
                        LogWarning("Usage: mcp_undo [1..10 | list]");
                        return;
                    }
                }

                if (!SubEditorContext.TryGetEditableSubmarine(out var sub, out var guardError) || sub is null)
                {
                    LogWarning(guardError ?? "Submarine Editor is not active.");
                    return;
                }

                if (!_undoManager.TryUndo(sub, steps, out var undone, out var undoError))
                {
                    LogWarning(undoError ?? "Undo failed.");
                    return;
                }

                var tokens = string.Join(", ", undone.Select(u => u.UndoToken));
                var okCount = undone.Sum(u => u.Succeeded);
                var failCount = undone.Sum(u => u.Failed);
                LogInfo($"mcp_undo: reverted {undone.Count} batch(es) [{tokens}] ({okCount} ok, {failCount} failed).");
            });

        RegisterCommand(
            "mcp_start",
            "Start the embedded Barotrauma MCP HTTP server.",
            _ => TryStartServer());

        RegisterCommand(
            "mcp_stop",
            "Stop the embedded Barotrauma MCP HTTP server.",
            _ => _server?.Stop());

        RegisterCommand(
            "mcp_restart",
            "Reload mcp_config.json and restart the embedded Barotrauma MCP HTTP server.",
            _ => RestartServerFromDiskWithResult());
    }

    private void RegisterCommand(string name, string help, Action<string[]> onExecute)
    {
        if (_debugConsole is not null)
        {
            _debugConsole.RegisterCommand(
                name,
                help,
                CommandFlags.DoNotRelayToServer,
                args => onExecute(args),
                getValidArgs: null);
            _registeredCommandNames.Add(name);
            return;
        }

        var cmd = new DebugConsole.Command(name, help, onExecute);
        _fallbackCommands.Add(cmd);
        DebugConsole.Commands.Add(cmd);
    }

    private McpSettingsMenuIntegration.ServerStatusSnapshot GetServerStatusSnapshot()
    {
        var running = _server?.IsRunning == true;
        var url = _server?.Options.EndpointUrl ?? $"http://{_config.Host}:{_config.Port}{_config.EndpointPath}";
        var screen = Screen.Selected?.GetType().Name ?? "None";
        return new McpSettingsMenuIntegration.ServerStatusSnapshot(
            IsRunning: running,
            EndpointUrl: url,
            ToolCount: _toolRegistry?.Count ?? 0,
            UndoCount: _undoManager?.Count ?? 0,
            ScreenName: screen,
            Host: _config.Host,
            Port: _config.Port,
            EndpointPath: _config.EndpointPath,
            AutoStart: _config.AutoStart,
            DefaultHiddenInGame: _config.DefaultHiddenInGame,
            MapCoordinatesToOrigin: _config.MapCoordinatesToOrigin,
            CoordinateOriginX: _config.CoordinateOriginX,
            CoordinateOriginY: _config.CoordinateOriginY,
            LastError: _lastServerError);
    }

    private McpSettingsMenuIntegration.ApplyResult StartServerWithResult()
    {
        if (_server is null)
        {
            return new(false, "MCP server instance is not initialized.");
        }

        if (_server.IsRunning)
        {
            return new(true, $"MCP server is already running at {_server.Options.EndpointUrl}.");
        }

        try
        {
            _server.Start();
            _lastServerError = null;
            return new(true, $"MCP server started at {_server.Options.EndpointUrl}.");
        }
        catch (Exception ex)
        {
            _lastServerError = ex.Message;
            LogError($"Failed to start MCP server at {_server.Options.EndpointUrl}: {ex.Message}", ex);
            return new(false, $"Start failed: {ex.Message}");
        }
    }

    private McpSettingsMenuIntegration.ApplyResult StopServerWithResult()
    {
        if (_server is null)
        {
            return new(false, "MCP server instance is not initialized.");
        }

        try
        {
            _server.Stop();
            _lastServerError = null;
            return new(true, "MCP server stopped.");
        }
        catch (Exception ex)
        {
            _lastServerError = ex.Message;
            LogError($"Failed to stop MCP server: {ex.Message}", ex);
            return new(false, $"Stop failed: {ex.Message}");
        }
    }

    private McpSettingsMenuIntegration.ApplyResult RestartServerFromDiskWithResult()
    {
        try
        {
            _server?.Dispose();
            _server = null;
            _config = ModRuntimeConfig.LoadFromDirectory(ResolveModDirectory(), LogWarning);
            if (_toolRegistry is null)
            {
                return new(false, "Tool registry is not initialized.");
            }

            _server = CreateServer(_toolRegistry, _config);
            var startRes = StartServerWithResult();
            return startRes.Ok
                ? new(true, $"Restarted MCP server at {_server.Options.EndpointUrl}.")
                : startRes;
        }
        catch (Exception ex)
        {
            _lastServerError = ex.Message;
            LogError($"Failed to restart MCP server: {ex.Message}", ex);
            return new(false, $"Restart failed: {ex.Message}");
        }
    }

    private McpSettingsMenuIntegration.ApplyResult SaveConfigAndRestart(
        McpSettingsMenuIntegration.ConfigSaveRequest request)
    {
        _config.Host = request.Host.Trim();
        _config.Port = request.Port;
        _config.AutoStart = request.AutoStart;
        _config.DefaultHiddenInGame = request.DefaultHiddenInGame;
        _config.MapCoordinatesToOrigin = request.MapCoordinatesToOrigin;
        _config.CoordinateOriginX = request.CoordinateOriginX;
        _config.CoordinateOriginY = request.CoordinateOriginY;

        if (!ModRuntimeConfig.IsLoopbackHost(_config.Host))
        {
            LogWarning(
                $"Security warning: MCP server host is configured as non-loopback '{_config.Host}'. " +
                "Anyone on the network can invoke Submarine Editor write tools.");
        }

        if (!_config.SaveToDirectory(ResolveModDirectory(), out var saveError))
        {
            _lastServerError = saveError;
            LogWarning(saveError ?? "Failed to save mcp_config.json.");
            return new(false, saveError ?? "Failed to save mcp_config.json.");
        }

        LogInfo(
            $"Saved mcp_config.json (host={_config.Host}, port={_config.Port}, autoStart={_config.AutoStart}, " +
            $"defaultHiddenInGame={_config.DefaultHiddenInGame}, mapCoordinatesToOrigin={_config.MapCoordinatesToOrigin}, " +
            $"origin=({_config.CoordinateOriginX}, {_config.CoordinateOriginY})).");
        var restartRes = RestartServerFromDiskWithResult();
        return restartRes.Ok
            ? new(true, $"Saved config & restarted at {_server?.Options.EndpointUrl}.")
            : new(false, $"Config saved, but restart failed: {restartRes.Message}");
    }

    private void TryStartServer()
    {
        _ = StartServerWithResult();
    }

    private string? ResolveModDirectory()
    {
        try
        {
            var pkgDir = _contentPackageService?.ContentPackage?.Dir;
            if (!string.IsNullOrWhiteSpace(pkgDir))
            {
                return pkgDir;
            }
        }
        catch
        {
            // Fall back to assembly location traversal below.
        }

        var asmLocation = Assembly.GetExecutingAssembly().Location;
        if (string.IsNullOrWhiteSpace(asmLocation))
        {
            return null;
        }

        // Assembly lives in <ModDir>/Windows/Client/BarotraumaMcp.Mod.dll
        var dir = Path.GetDirectoryName(asmLocation);
        for (var i = 0; i < 4 && dir is not null; i++)
        {
            if (File.Exists(Path.Combine(dir, "PluginInfo.xml")) ||
                File.Exists(Path.Combine(dir, "filelist.xml")))
            {
                return dir;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }

        return Path.GetDirectoryName(asmLocation);
    }

    private void LogInfo(string message)
    {
        var formatted = $"{LogPrefix} {message}";
        if (_debugConsole is not null)
        {
            _debugConsole.NewMessage(formatted, Color.Cyan);
        }
        else
        {
            DebugConsole.NewMessage(formatted, Color.Cyan);
        }
    }

    private void LogWarning(string message)
    {
        var formatted = $"{LogPrefix} {message}";
        if (_debugConsole is not null)
        {
            _debugConsole.AddWarning(formatted);
        }
        else
        {
            DebugConsole.AddWarning(formatted);
        }
    }

    private void LogError(string message, Exception? ex = null)
    {
        var formatted = $"{LogPrefix} {message}";
        if (_debugConsole is not null)
        {
            _debugConsole.ThrowError(formatted, ex);
        }
        else
        {
            DebugConsole.ThrowError(formatted, ex);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        try
        {
            if (_postUpdateDelegate is not null && _hookService is not null)
            {
                _hookService.DeregisterHook(_postUpdateDelegate);
                _postUpdateDelegate = null;
            }
        }
        catch
        {
            // Ignore errors during game shutdown / plugin unload.
        }

        try
        {
            if (_debugConsole is not null)
            {
                foreach (var name in _registeredCommandNames)
                {
                    _debugConsole.DeregisterCommand(name);
                }
            }
            _registeredCommandNames.Clear();
        }
        catch
        {
            // ignore
        }

        try
        {
            foreach (var cmd in _fallbackCommands)
            {
                DebugConsole.Commands.Remove(cmd);
            }
            _fallbackCommands.Clear();
        }
        catch
        {
            // ignore
        }

        _settingsMenu?.Dispose();
        _settingsMenu = null;

        _server?.Dispose();
        _server = null;

        _undoManager?.Clear();
        _undoManager = null;
        _lastObservedSubRef = null;

        BaroPrefabCatalogCache.Clear();
        SubEditorContext.ClearCaches();
        ItemComponentPropertyHelper.ClearCaches();
        BaroPropertyConverter.ClearCaches();

        _dispatcher?.Dispose();
        _dispatcher = null;

        LogInfo("Unloaded cleanly.");
    }
}
