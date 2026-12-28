using System.Text.Json;
using System.Xml.Linq;
using Barotrauma;
using BarotraumaMcp.Core.Dispatch;
using BarotraumaMcp.Core.Protocol;
using BarotraumaMcp.Core.Tools;
using BarotraumaMcp.Core.Undo;
using BarotraumaMcp.Mod.Editor;
using BarotraumaMcp.Mod.Undo;

namespace BarotraumaMcp.Mod.Tools;

/// <summary>
/// Safely deletes a standalone local ItemAssemblyPrefab package under LocalMods via
/// ItemAssemblyPrefab.Delete(), refusing to delete vanilla Core, Workshop, or multi-file mods,
/// with dryRun preview and mcp_undo XML restoration.
/// </summary>
public sealed class EditorDeleteItemAssemblyTool : IMcpTool
{
    private static readonly HashSet<string> AllowedArgs = new(StringComparer.Ordinal)
    {
        "assemblyId",
        "dryRun"
    };

    private static readonly JsonElement Schema = DelegateMcpTool.ParseSchema(
        """
        {
          "type": "object",
          "properties": {
            "assemblyId": { "type": "string", "description": "Standalone local ItemAssemblyPrefab ID/name under LocalMods." },
            "dryRun": { "type": "boolean", "description": "Validate and preview only (default false)." }
          },
          "required": ["assemblyId"],
          "additionalProperties": false
        }
        """);

    private readonly IMainThreadDispatcher _dispatcher;
    private readonly McpUndoManager _undoManager;
    private readonly Action<string> _logInfo;

    public string Name => "editor_delete_item_assembly";
    public string Description => "Safely delete a standalone local ItemAssemblyPrefab under LocalMods (refuses Core/Workshop/multi-file mods), with dryRun and mcp_undo.";
    public JsonElement InputSchema => Schema;

    public EditorDeleteItemAssemblyTool(
        IMainThreadDispatcher dispatcher,
        McpUndoManager undoManager,
        Action<string> logInfo)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _undoManager = undoManager ?? throw new ArgumentNullException(nameof(undoManager));
        _logInfo = logInfo ?? throw new ArgumentNullException(nameof(logInfo));
    }

    public async Task<McpToolCallResult> ExecuteAsync(JsonElement? arguments, CancellationToken cancellationToken)
    {
        if (!JsonArgHelper.TryGetObject(arguments, out var argsObj, out var err) ||
            !JsonArgHelper.ValidateAllowedProperties(argsObj, AllowedArgs, out err) ||
            !JsonArgHelper.TryGetString(argsObj, "assemblyId", out var assemblyId, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "dryRun", false, out var dryRun, out err))
        {
            return McpToolCallResult.Error(err ?? "Invalid arguments.");
        }

        if (string.IsNullOrWhiteSpace(assemblyId))
        {
            return McpToolCallResult.Error("Missing required parameter 'assemblyId'.");
        }

        var (payload, error) = await _dispatcher.InvokeAsync(
            () => DeleteOnMainThread(assemblyId.Trim(), dryRun),
            cancellationToken).ConfigureAwait(false);

        return error is not null
            ? McpToolCallResult.Error(error)
            : McpToolCallResult.Json(payload!);
    }

    private (object? Payload, string? Error) DeleteOnMainThread(string assemblyId, bool dryRun)
    {
        if (!SubEditorContext.TryGetEditableSubmarine(out var sub, out var guardError) || sub is null)
        {
            return (null, guardError ?? "Submarine Editor is not active.");
        }

        var prefab = EditorSaveItemAssemblyTool.ResolveAssemblyPrefab(assemblyId);
        if (prefab is null)
        {
            return (null, $"ItemAssemblyPrefab '{assemblyId}' not found.");
        }

        if (prefab.ContentPackage is not RegularPackage regPkg ||
            !ContentPackageManager.LocalPackages.Contains(regPkg))
        {
            return (null, $"Refused to delete '{prefab.Identifier.Value}': belongs to non-local package '{prefab.ContentPackage?.Name ?? "Core/Workshop"}'.");
        }

        var fileCount = regPkg.AllFiles.Count();
        if (fileCount != 1)
        {
            return (null, $"Refused to delete '{prefab.Identifier.Value}': package '{regPkg.Name}' contains {fileCount} files.");
        }

        var resolvedId = prefab.Identifier.Value;
        var resolvedName = prefab.Name.Value ?? prefab.OriginalName ?? resolvedId;
        var packageName = regPkg.Name ?? resolvedName;
        var filePath = prefab.ContentFile?.Path?.Value ?? string.Empty;

        if (dryRun)
        {
            return (new
            {
                dryRun = true,
                assemblyId = resolvedId,
                name = resolvedName,
                filePath,
                deletable = true
            }, null);
        }

        string? backupXml = null;
        if (!string.IsNullOrWhiteSpace(filePath) && Barotrauma.IO.File.Exists(filePath))
        {
            try { backupXml = Barotrauma.IO.File.ReadAllText(filePath); }
            catch { backupXml = prefab.configElement?.ToString(); }
        }
        else if (prefab.configElement is not null)
        {
            backupXml = prefab.configElement.ToString();
        }

        try
        {
            prefab.Delete();
            GameSettings.SaveCurrentConfig();
            BaroPrefabCatalogCache.InvalidateAssemblies();
        }
        catch (Exception ex)
        {
            return (null, $"Failed to delete item assembly '{resolvedId}': {ex.Message}");
        }

        var stillPresent = EditorSaveItemAssemblyTool.ResolveAssemblyPrefab(resolvedId) is not null;

        string? undoToken = null;
        if (!string.IsNullOrWhiteSpace(backupXml) && !string.IsNullOrWhiteSpace(filePath))
        {
            var capturedXml = backupXml;
            var capturedFilePath = filePath;
            var capturedPkgName = packageName;
            var capturedFileName = Barotrauma.IO.Path.GetFileName(filePath);

            var entry = _undoManager.RecordBatch(
                sub,
                Name,
                $"Restore deleted assembly '{resolvedName}'",
                [
                    new DelegateUndoAction(
                        $"Recreate deleted assembly '{resolvedName}'",
                        () =>
                        {
                            try
                            {
                                var modProject = new ModProject { Name = capturedPkgName };
                                var relFile = ModProject.File.FromPath<ItemAssemblyFile>(
                                    Barotrauma.IO.Path.Combine("%ModDir%", capturedFileName));
                                modProject.AddFile(relFile);
                                var savedPkgPath = ContentPackageManager.LocalPackages.SaveRegularMod(modProject);
                                var restoredPkg = ContentPackageManager.LocalPackages.GetRegularModByPath(savedPkgPath);
                                if (restoredPkg is null)
                                {
                                    return new UndoActionOutcome(false, string.Empty, "Failed to recreate local assembly package.");
                                }

                                var doc = XDocument.Parse(capturedXml);
                                Barotrauma.IO.SafeXML.SaveSafe(doc, capturedFilePath, throwExceptions: true);
                                EditorSaveItemAssemblyTool.ReloadLocalPackage(restoredPkg, out _);
                                BaroPrefabCatalogCache.InvalidateAssemblies();
                                return new UndoActionOutcome(true, $"Restored assembly '{resolvedName}'.");
                            }
                            catch (Exception ex)
                            {
                                return new UndoActionOutcome(false, string.Empty, $"Failed to restore assembly: {ex.Message}");
                            }
                        })
                ]);
            undoToken = entry.UndoToken;
        }

        _logInfo($"{Name}: deleted '{resolvedName}' (id='{resolvedId}', undo={undoToken}).");

        return (new
        {
            dryRun = false,
            deleted = !stillPresent,
            assemblyId = resolvedId,
            name = resolvedName,
            filePath,
            undoToken
        }, null);
    }
}
