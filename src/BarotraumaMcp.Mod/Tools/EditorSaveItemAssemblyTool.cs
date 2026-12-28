using System.Text.Json;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using BarotraumaMcp.Core.Dispatch;
using BarotraumaMcp.Core.Protocol;
using BarotraumaMcp.Core.Submarine;
using BarotraumaMcp.Core.Tools;
using BarotraumaMcp.Core.Undo;
using BarotraumaMcp.Mod.Editor;
using BarotraumaMcp.Mod.Undo;

namespace BarotraumaMcp.Mod.Tools;

/// <summary>
/// Creates or updates a reusable local Barotrauma ItemAssembly XML package under LocalMods
/// (from specified entityIds, editor selection, or metadata-only updates on an existing assemblyId)
/// and immediately reloads ItemAssemblyPrefab.Prefabs with mcp_undo rollback.
/// </summary>
public sealed class EditorSaveItemAssemblyTool : IMcpTool
{
    private const int MaxNotFoundHint = 20;

    private static readonly HashSet<string> AllowedArgs = new(StringComparer.Ordinal)
    {
        "assemblyId",
        "name",
        "description",
        "entityIds",
        "updateEntities",
        "hideInMenus",
        "includeInternalWires",
        "overwrite",
        "dryRun"
    };

    private static readonly JsonElement Schema = DelegateMcpTool.ParseSchema(
        """
        {
          "type": "object",
          "properties": {
            "assemblyId": { "type": "string", "description": "Existing local assembly ID/name to update in place." },
            "name": { "type": "string", "description": "Assembly name (required on create; LocalMods/<name>/<name>.xml)." },
            "description": { "type": "string" },
            "entityIds": {
              "type": "array",
              "items": { "type": "integer", "minimum": 0, "maximum": 65535 },
              "minItems": 1,
              "maxItems": 1000,
              "description": "Entity IDs to save (omit to use current editor selection)."
            },
            "updateEntities": { "type": "boolean", "description": "Set false with assemblyId for metadata-only update (default true)." },
            "hideInMenus": { "type": "boolean" },
            "includeInternalWires": { "type": "boolean", "description": "Auto-include internal wires (default true)." },
            "overwrite": { "type": "boolean", "description": "Allow overwriting existing XML by name (default true)." },
            "dryRun": { "type": "boolean" }
          },
          "additionalProperties": false
        }
        """);

    private readonly IMainThreadDispatcher _dispatcher;
    private readonly McpUndoManager _undoManager;
    private readonly Action<string> _logInfo;

    public string Name => "editor_save_item_assembly";
    public string Description => "Create or update a reusable local ItemAssembly XML under LocalMods (from entityIds, editor selection, or metadata-only), reloading ItemAssemblyPrefab.Prefabs with mcp_undo.";
    public JsonElement InputSchema => Schema;

    public EditorSaveItemAssemblyTool(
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
            !JsonArgHelper.TryGetString(argsObj, "name", out var rawName, out err) ||
            !JsonArgHelper.TryGetString(argsObj, "description", out var description, out err) ||
            !JsonArgHelper.TryGetUShortList(argsObj, "entityIds", false, 1, 1000, out var entityIds, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "updateEntities", true, out var updateEntities, out err) ||
            !JsonArgHelper.TryGetOptionalBool(argsObj, "hideInMenus", out var hideInMenusOpt, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "includeInternalWires", true, out var includeInternalWires, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "overwrite", true, out var overwrite, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "dryRun", false, out var dryRun, out err))
        {
            return McpToolCallResult.Error(err ?? "Invalid arguments.");
        }

        var hasAssemblyId = !string.IsNullOrWhiteSpace(assemblyId);
        if (!hasAssemblyId && string.IsNullOrWhiteSpace(rawName))
        {
            return McpToolCallResult.Error("Must provide 'name' (to create/overwrite) or 'assemblyId' (to update).");
        }

        if (!updateEntities && !hasAssemblyId)
        {
            return McpToolCallResult.Error("updateEntities=false requires 'assemblyId'.");
        }

        var (payload, error) = await _dispatcher.InvokeAsync(
            () => SaveOnMainThread(
                hasAssemblyId ? assemblyId!.Trim() : null,
                rawName,
                description,
                entityIds,
                updateEntities,
                hideInMenusOpt,
                includeInternalWires,
                overwrite,
                dryRun),
            cancellationToken).ConfigureAwait(false);

        return error is not null
            ? McpToolCallResult.Error(error)
            : McpToolCallResult.Json(payload!);
    }

    private (object? Payload, string? Error) SaveOnMainThread(
        string? targetAssemblyId,
        string? rawName,
        string? requestedDescription,
        List<ushort>? entityIds,
        bool updateEntities,
        bool? hideInMenusOpt,
        bool includeInternalWires,
        bool overwrite,
        bool dryRun)
    {
        if (!SubEditorContext.TryGetEditableSubmarine(out var sub, out var guardError) || sub is null)
        {
            return (null, guardError ?? "Submarine Editor is not active.");
        }

        ItemAssemblyPrefab? existingPrefab = null;
        RegularPackage? existingLocalPkg = null;
        string? existingFilePath = null;

        if (targetAssemblyId is not null)
        {
            existingPrefab = ResolveAssemblyPrefab(targetAssemblyId);
            if (existingPrefab is null)
            {
                return (null, $"ItemAssemblyPrefab '{targetAssemblyId}' not found.");
            }

            if (existingPrefab.ContentPackage is not RegularPackage regPkg ||
                !ContentPackageManager.LocalPackages.Contains(regPkg))
            {
                return (null, $"Assembly '{existingPrefab.Identifier.Value}' belongs to non-local package '{existingPrefab.ContentPackage?.Name ?? "unknown"}'. Save a new copy using 'name' without 'assemblyId'.");
            }

            existingLocalPkg = regPkg;
            existingFilePath = existingPrefab.ContentFile?.Path?.Value;
            if (string.IsNullOrWhiteSpace(existingFilePath))
            {
                return (null, $"Assembly '{existingPrefab.Identifier.Value}' has no resolvable file path.");
            }
        }

        var effectiveRawName = !string.IsNullOrWhiteSpace(rawName)
            ? rawName!
            : (existingPrefab?.OriginalName is { Length: > 0 } orig ? orig : existingPrefab?.Name.Value ?? string.Empty);

        var cleanName = effectiveRawName.Trim().TrimEnd('.', ' ');
        if (string.IsNullOrEmpty(cleanName))
        {
            return (null, "Assembly 'name' cannot be empty after trimming.");
        }

        foreach (var illegal in Barotrauma.IO.Path.GetInvalidFileNameCharsCrossPlatform())
        {
            if (cleanName.Contains(illegal))
            {
                return (null, $"Assembly name '{cleanName}' contains illegal filename character '{illegal}'.");
            }
        }

        var effectiveDescription = requestedDescription ?? (existingPrefab?.Description.Value ?? string.Empty);
        var effectiveHideInMenus = hideInMenusOpt ?? (existingPrefab?.HideInMenus ?? false);

        var filePath = existingFilePath ?? ToolBox.CleanUpPathCrossPlatform(
            Barotrauma.IO.Path.Combine(Barotrauma.IO.Path.Combine("LocalMods", cleanName), cleanName + ".xml"),
            correctFilenameCase: true);

        var fileAlreadyExists = Barotrauma.IO.File.Exists(filePath);
        var isUpdate = existingPrefab is not null || fileAlreadyExists;

        if (targetAssemblyId is null && !overwrite && fileAlreadyExists)
        {
            return (null, $"Assembly file '{filePath}' already exists and overwrite=false.");
        }

        var entities = new List<MapEntity>();
        var addedInternalWires = 0;

        if (updateEntities)
        {
            var entitySet = new HashSet<MapEntity>();
            var notFoundIds = new List<ushort>();

            if (entityIds is { Count: > 0 })
            {
                var seenIds = new HashSet<ushort>();
                for (var i = 0; i < entityIds.Count; i++)
                {
                    var id = entityIds[i];
                    if (!seenIds.Add(id)) continue;
                    var e = SubEditorContext.FindEntityById(sub, id);
                    if (e is not null && !e.Removed)
                    {
                        if (entitySet.Add(e)) entities.Add(e);
                    }
                    else
                    {
                        notFoundIds.Add(id);
                    }
                }

                if (notFoundIds.Count > 0)
                {
                    var shown = notFoundIds.Count > MaxNotFoundHint
                        ? $"{string.Join(", ", notFoundIds.Take(MaxNotFoundHint))}, ... (+{notFoundIds.Count - MaxNotFoundHint} more)"
                        : string.Join(", ", notFoundIds);
                    return (null, $"Entity ID(s) not found on current submarine: {shown}.");
                }
            }
            else
            {
                if (MapEntity.SelectedList is not null)
                {
                    foreach (var e in MapEntity.SelectedList)
                    {
                        if (e is { Removed: false } && SubEditorContext.BelongsToSubmarine(e, sub) && entitySet.Add(e))
                        {
                            entities.Add(e);
                        }
                    }
                }

                if (entities.Count == 0)
                {
                    return (null, "No entities specified and selection is empty. Pass 'entityIds', select entities, or pass updateEntities=false with 'assemblyId'.");
                }
            }

            if (includeInternalWires)
            {
                var internalWires = CollectInternalWires(sub, entitySet);
                for (var i = 0; i < internalWires.Count; i++)
                {
                    if (entitySet.Add(internalWires[i]))
                    {
                        entities.Add(internalWires[i]);
                        addedInternalWires++;
                    }
                }
            }
        }
        else if (existingPrefab?.configElement is null)
        {
            return (null, $"Assembly '{existingPrefab?.Identifier.Value}' has no loaded XML configElement.");
        }

        if (dryRun)
        {
            var previewEntityCount = updateEntities
                ? entities.Count
                : (existingPrefab?.configElement?.Elements().Count() ?? 0);
            return (new
            {
                dryRun = true,
                mode = isUpdate ? "update" : "create",
                name = cleanName,
                filePath,
                updateEntities,
                entityCount = previewEntityCount,
                includedInternalWireCount = addedInternalWires
            }, null);
        }

        string? previousXmlText = null;
        if (fileAlreadyExists)
        {
            try { previousXmlText = Barotrauma.IO.File.ReadAllText(filePath); }
            catch { previousXmlText = null; }
        }

        RegularPackage? pkg = existingLocalPkg ?? ContentPackageManager.LocalPackages.Regular
            .FirstOrDefault(p => p.AllFiles.Any(f => f.Path == filePath));

        var createdNewPackage = false;
        if (pkg is null)
        {
            var modProject = new ModProject { Name = cleanName };
            var relFile = ModProject.File.FromPath<ItemAssemblyFile>(
                Barotrauma.IO.Path.Combine("%ModDir%", cleanName + ".xml"));
            modProject.AddFile(relFile);
            var savedPkgPath = ContentPackageManager.LocalPackages.SaveRegularMod(modProject);
            pkg = ContentPackageManager.LocalPackages.GetRegularModByPath(savedPkgPath);
            createdNewPackage = true;
        }

        if (pkg is null)
        {
            return (null, $"Failed to create or locate local mod package for assembly '{cleanName}'.");
        }

        XElement assemblyElement;
        try
        {
            if (updateEntities)
            {
                for (var i = 0; i < entities.Count; i++)
                {
                    if (entities[i] is Item wireItem && SubEditorContext.IsWireItem(wireItem) &&
                        wireItem.GetComponent<Wire>() is { } wire && (wire.HiddenInGame || wireItem.HiddenInGame))
                    {
                        wire.HiddenInGame = true;
                        wireItem.HiddenInGame = true;
                    }
                }

                assemblyElement = ItemAssemblyPrefab.Save(entities, cleanName, effectiveDescription, effectiveHideInMenus);
                EnsureHiddenWireAttributesInXml(assemblyElement);
            }
            else
            {
                assemblyElement = new XElement(existingPrefab!.configElement!);
                assemblyElement.SetAttributeValue("name", cleanName);
                assemblyElement.SetAttributeValue("description", effectiveDescription);
                assemblyElement.SetAttributeValue("hideinmenus", effectiveHideInMenus);
            }

            var doc = new XDocument(assemblyElement);
            Barotrauma.IO.SafeXML.SaveSafe(doc, filePath, throwExceptions: true);
        }
        catch (Exception ex)
        {
            return (null, $"Failed to save item assembly XML to '{filePath}': {ex.Message}");
        }

        var reloaded = ReloadLocalPackage(pkg, out var reloadWarning);
        BaroPrefabCatalogCache.InvalidateAssemblies();

        var loadedPrefab = FindAssemblyByPathOrName(filePath, cleanName);
        var assemblyId = loadedPrefab?.Identifier.Value ?? cleanName.ToLowerInvariant().Replace(' ', '_');
        BoundsDto? bounds = loadedPrefab is not null
            ? new BoundsDto(
                loadedPrefab.Bounds.X,
                loadedPrefab.Bounds.X + loadedPrefab.Bounds.Width,
                loadedPrefab.Bounds.Y,
                loadedPrefab.Bounds.Y + loadedPrefab.Bounds.Height)
            : null;

        string? undoToken = null;
        if (previousXmlText is not null)
        {
            var capturedXml = previousXmlText;
            var capturedPath = filePath;
            var capturedPkg = pkg;
            var entry = _undoManager.RecordBatch(
                sub,
                Name,
                $"Restore previous XML of assembly '{cleanName}'",
                [
                    new DelegateUndoAction(
                        $"Restore assembly XML '{capturedPath}'",
                        () =>
                        {
                            try
                            {
                                var prevDoc = XDocument.Parse(capturedXml);
                                Barotrauma.IO.SafeXML.SaveSafe(prevDoc, capturedPath, throwExceptions: true);
                                ReloadLocalPackage(capturedPkg, out _);
                                BaroPrefabCatalogCache.InvalidateAssemblies();
                                return new UndoActionOutcome(true, $"Restored previous XML for '{cleanName}'.");
                            }
                            catch (Exception ex)
                            {
                                return new UndoActionOutcome(false, string.Empty, $"Failed to restore XML: {ex.Message}");
                            }
                        })
                ]);
            undoToken = entry.UndoToken;
        }
        else if (createdNewPackage)
        {
            var capturedPath = filePath;
            var capturedName = cleanName;
            var entry = _undoManager.RecordBatch(
                sub,
                Name,
                $"Delete newly created assembly '{cleanName}'",
                [
                    new DelegateUndoAction(
                        $"Delete created assembly '{capturedName}'",
                        () =>
                        {
                            var p = FindAssemblyByPathOrName(capturedPath, capturedName);
                            if (p is null)
                            {
                                return new UndoActionOutcome(true, $"Assembly '{capturedName}' already removed.");
                            }
                            p.Delete();
                            GameSettings.SaveCurrentConfig();
                            BaroPrefabCatalogCache.InvalidateAssemblies();
                            return new UndoActionOutcome(true, $"Deleted newly created assembly '{capturedName}'.");
                        })
                ]);
            undoToken = entry.UndoToken;
        }

        var entityCount = updateEntities ? entities.Count : assemblyElement.Elements().Count();
        var mode = isUpdate ? "updated" : "created";
        _logInfo($"{Name}: {mode} '{cleanName}' (id='{assemblyId}', {entityCount} entities, +{addedInternalWires} wires).");

        return (new
        {
            mode,
            assemblyId,
            name = cleanName,
            filePath,
            entityCount,
            includedInternalWireCount = addedInternalWires > 0 ? (int?)addedInternalWires : null,
            reloaded,
            availableInCatalog = loadedPrefab is not null,
            bounds,
            warning = reloadWarning,
            undoToken
        }, null);
    }

    internal static ItemAssemblyPrefab? ResolveAssemblyPrefab(string assemblyId)
    {
        if (ItemAssemblyPrefab.Prefabs.TryGet(assemblyId.ToIdentifier(), out var direct) && direct is not null)
        {
            return direct;
        }

        foreach (var p in ItemAssemblyPrefab.Prefabs)
        {
            if (p is null) continue;
            if (string.Equals(p.Identifier.Value, assemblyId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p.Name.Value, assemblyId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p.OriginalName, assemblyId, StringComparison.OrdinalIgnoreCase))
            {
                return p;
            }
        }

        return null;
    }

    internal static ItemAssemblyPrefab? FindAssemblyByPathOrName(string filePath, string cleanName)
    {
        return ItemAssemblyPrefab.Prefabs
            .FirstOrDefault(p => p is not null && p.ContentFile?.Path is { } cfPath && cfPath == filePath)
            ?? (ItemAssemblyPrefab.Prefabs.TryGet(cleanName.ToIdentifier(), out var byIdPrefab) ? byIdPrefab : null)
            ?? ItemAssemblyPrefab.Prefabs.FirstOrDefault(p =>
                p is not null &&
                (string.Equals(p.Name.Value, cleanName, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(p.OriginalName, cleanName, StringComparison.OrdinalIgnoreCase)));
    }

    internal static bool ReloadLocalPackage(RegularPackage pkg, out string? warning)
    {
        warning = null;
        try
        {
            var reloadResult = ContentPackageManager.ReloadContentPackage(pkg);
            if (reloadResult.TryUnwrapSuccess(out var reloadedPkg))
            {
                if (reloadedPkg is RegularPackage regPkg &&
                    !ContentPackageManager.EnabledPackages.Regular.Contains(regPkg))
                {
                    ContentPackageManager.EnabledPackages.EnableRegular(regPkg);
                    GameSettings.SaveCurrentConfig();
                }
                return true;
            }

            if (reloadResult.TryUnwrapFailure(out var reloadEx))
            {
                warning = $"Saved XML, but reloading package failed: {reloadEx?.Message}";
            }
        }
        catch (Exception ex)
        {
            warning = $"Saved XML, but reloading package threw: {ex.Message}";
        }
        return false;
    }

    internal static List<Item> CollectInternalWires(Submarine sub, HashSet<MapEntity> entitySet)
    {
        var result = new List<Item>();
        var entities = MapEntity.MapEntityList;
        if (entities is null) return result;

        for (var i = 0; i < entities.Count; i++)
        {
            if (entities[i] is not Item item || !SubEditorContext.BelongsToSubmarine(item, sub))
            {
                continue;
            }
            if (entitySet.Contains(item) || !SubEditorContext.IsWireItem(item))
            {
                continue;
            }

            var wire = item.GetComponent<Wire>();
            if (wire?.Connections is null) continue;

            var endCount = 0;
            var allInside = true;
            for (var c = 0; c < wire.Connections.Length; c++)
            {
                var conn = wire.Connections[c];
                if (conn?.Item is not { Removed: false } endItem) continue;
                endCount++;
                if (!entitySet.Contains(endItem))
                {
                    allInside = false;
                    break;
                }
            }

            if (endCount >= 2 && allInside)
            {
                result.Add(item);
            }
        }
        return result;
    }

    private static void EnsureHiddenWireAttributesInXml(XElement assemblyElement)
    {
        foreach (var itemElem in assemblyElement.Elements())
        {
            if (!string.Equals(itemElem.Name.LocalName, "Item", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var itemHiddenAttr = itemElem.Attributes()
                .FirstOrDefault(a => string.Equals(a.Name.LocalName, "hiddeningame", StringComparison.OrdinalIgnoreCase));
            var wireElem = itemElem.Elements()
                .FirstOrDefault(c => string.Equals(c.Name.LocalName, "Wire", StringComparison.OrdinalIgnoreCase));
            if (wireElem is null)
            {
                continue;
            }

            var wireHiddenAttr = wireElem.Attributes()
                .FirstOrDefault(a => string.Equals(a.Name.LocalName, "hiddeningame", StringComparison.OrdinalIgnoreCase));
            var isHidden =
                string.Equals(itemHiddenAttr?.Value, "true", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(wireHiddenAttr?.Value, "true", StringComparison.OrdinalIgnoreCase);

            if (isHidden)
            {
                if (itemHiddenAttr is null) itemElem.SetAttributeValue("hiddeningame", "true");
                if (wireHiddenAttr is null) wireElem.SetAttributeValue("hiddeningame", "true");
            }
        }
    }
}
