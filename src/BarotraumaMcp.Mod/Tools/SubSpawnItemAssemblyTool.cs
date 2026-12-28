using System.Text.Json;
using Barotrauma;
using Barotrauma.Items.Components;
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
/// Instantiates a loaded ItemAssemblyPrefab on the active submarine at one or more positions
/// via ItemAssemblyPrefab.CreateInstance, returning all spawned entity IDs with mcp_undo rollback.
/// </summary>
public sealed class SubSpawnItemAssemblyTool : IMcpTool
{
    private const int MaxBatchPositions = 50;
    private const int MaxTotalSpawnedEntities = 1000;

    private static readonly HashSet<string> AllowedArgs = new(StringComparer.Ordinal)
    {
        "assemblyId",
        "position",
        "positions",
        "includeEntities",
        "selectSpawned",
        "dryRun",
        "coordinateSpace"
    };

    private static readonly JsonElement Schema = DelegateMcpTool.ParseSchema(
        """
        {
          "type": "object",
          "properties": {
            "assemblyId": { "type": "string", "description": "ItemAssemblyPrefab ID or name (baro_search_prefabs entityType='assembly')." },
            "position": {
              "type": "object",
              "properties": { "x": { "type": "number" }, "y": { "type": "number" } },
              "required": ["x", "y"],
              "additionalProperties": false
            },
            "positions": {
              "type": "array",
              "minItems": 1,
              "maxItems": 50,
              "items": {
                "type": "object",
                "properties": { "x": { "type": "number" }, "y": { "type": "number" } },
                "required": ["x", "y"],
                "additionalProperties": false
              }
            },
            "includeEntities": { "type": "boolean", "description": "Include per-entity non-wire details (default false)." },
            "selectSpawned": { "type": "boolean" },
            "dryRun": { "type": "boolean" },
            "coordinateSpace": { "type": "string", "enum": ["default", "mapped", "native"] }
          },
          "required": ["assemblyId"],
          "additionalProperties": false
        }
        """);

    private readonly IMainThreadDispatcher _dispatcher;
    private readonly McpUndoManager _undoManager;
    private readonly Func<ModRuntimeConfig> _configProvider;
    private readonly Action<string> _logInfo;

    public string Name => "sub_spawn_item_assembly";
    public string Description => "Instantiate an ItemAssemblyPrefab at one or more positions, returning spawned entity IDs with dryRun and mcp_undo.";
    public JsonElement InputSchema => Schema;

    public SubSpawnItemAssemblyTool(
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
            !JsonArgHelper.ValidateAllowedProperties(argsObj, AllowedArgs, out err) ||
            !JsonArgHelper.TryGetString(argsObj, "assemblyId", out var assemblyId, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "includeEntities", false, out var includeEntities, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "selectSpawned", false, out var selectSpawned, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "dryRun", false, out var dryRun, out err) ||
            !JsonArgHelper.TryGetCoordinateSpace(argsObj, out var coordinateSpace, out err))
        {
            return McpToolCallResult.Error(err ?? "Invalid arguments.");
        }

        if (string.IsNullOrWhiteSpace(assemblyId))
        {
            return McpToolCallResult.Error("Missing required parameter 'assemblyId'.");
        }

        if (!TryParsePositions(argsObj, out var targetPositions, out err) || targetPositions.Count == 0)
        {
            return McpToolCallResult.Error(err ?? "Must provide either 'position' or 'positions'.");
        }

        var (payload, error) = await _dispatcher.InvokeAsync(
            () => ExecuteOnMainThread(assemblyId.Trim(), targetPositions, includeEntities, selectSpawned, dryRun, coordinateSpace),
            cancellationToken).ConfigureAwait(false);

        return error is not null
            ? McpToolCallResult.Error(error)
            : McpToolCallResult.Json(payload!);
    }

    private (object? Payload, string? Error) ExecuteOnMainThread(
        string assemblyId,
        List<Vector2> targetPositions,
        bool includeEntities,
        bool selectSpawned,
        bool dryRun,
        string coordinateSpace)
    {
        if (!SubEditorContext.TryGetEditableSubmarine(out var sub, out var guardError) || sub is null)
        {
            return (null, guardError ?? "Submarine Editor is not active.");
        }

        var prefab = EditorSaveItemAssemblyTool.ResolveAssemblyPrefab(assemblyId);
        if (prefab is null)
        {
            var candidates = ItemAssemblyPrefab.Prefabs
                .Where(p => p is not null)
                .Select(p => p.Identifier.Value)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .Take(20)
                .ToArray();
            var hint = candidates.Length > 0
                ? $" Available (first {candidates.Length}): {string.Join(", ", candidates)}."
                : " No ItemAssemblyPrefabs loaded.";
            return (null, $"ItemAssemblyPrefab '{assemblyId}' not found.{hint}");
        }

        var mapper = CoordinateMapperExtensions.FromConfig(_configProvider(), coordinateSpace);
        var assemblyBounds = prefab.Bounds;
        var entityTemplateCount = prefab.configElement?.Elements().Count()
            ?? (prefab.DisplayEntities.IsDefault ? 0 : prefab.DisplayEntities.Length);

        if (entityTemplateCount > 0 && (long)entityTemplateCount * targetPositions.Count > MaxTotalSpawnedEntities)
        {
            return (null, $"Planned spawn count ({entityTemplateCount} x {targetPositions.Count}) exceeds limit ({MaxTotalSpawnedEntities}). Spawn fewer copies per call.");
        }

        if (dryRun)
        {
            var previews = new List<object>(targetPositions.Count);
            for (var i = 0; i < targetPositions.Count; i++)
            {
                var nativePos = mapper.ToNativeVector2(targetPositions[i]);
                var estNativeBounds = new BoundsDto(
                    nativePos.X + assemblyBounds.X,
                    nativePos.X + assemblyBounds.X + assemblyBounds.Width,
                    nativePos.Y + assemblyBounds.Y,
                    nativePos.Y + assemblyBounds.Y + assemblyBounds.Height);
                previews.Add(new
                {
                    index = i,
                    position = mapper.FromNativePoint(nativePos),
                    estimatedBounds = mapper.FromNativeBounds(estNativeBounds),
                    estimatedEntityCount = entityTemplateCount
                });
            }

            return (new
            {
                coordinateSpace = mapper.EffectiveSpace,
                dryRun = true,
                assemblyId = prefab.Identifier.Value,
                instances = previews
            }, null);
        }

        var allSpawned = new List<MapEntity>();
        var instances = new List<object>(targetPositions.Count);

        for (var i = 0; i < targetPositions.Count; i++)
        {
            var nativePos = mapper.ToNativeVector2(targetPositions[i]);
            var created = prefab.CreateInstance(nativePos, sub, selectInstance: false) ?? new List<MapEntity>();
            var entityIds = new List<ushort>(created.Count);
            List<object>? entitySummaries = includeEntities ? new List<object>(created.Count) : null;

            for (var c = 0; c < created.Count; c++)
            {
                var entity = created[c];
                if (entity is null || entity.Removed) continue;

                var isWire = false;
                if (entity is Item item)
                {
                    if (SubEditorContext.IsWireItem(item))
                    {
                        isWire = true;
                        if (item.GetComponent<Wire>() is { } spawnedWire && (spawnedWire.HiddenInGame || item.HiddenInGame))
                        {
                            spawnedWire.HiddenInGame = true;
                            item.HiddenInGame = true;
                        }
                    }
                    else
                    {
                        item.FindHull();
                    }
                }

                allSpawned.Add(entity);
                entityIds.Add(entity.ID);
                if (entitySummaries is not null && !isWire)
                {
                    entitySummaries.Add(new
                    {
                        id = entity.ID,
                        entityType = entity.GetType().Name,
                        prefabId = entity.Prefab?.Identifier.Value ?? string.Empty,
                        position = mapper.FromNativePoint(entity.Position)
                    });
                }
            }

            instances.Add(new
            {
                index = i,
                position = mapper.FromNativePoint(nativePos),
                spawnedCount = entityIds.Count,
                entityIds,
                entities = entitySummaries
            });
        }

        if (selectSpawned && allSpawned.Count > 0)
        {
            MapEntity.SelectedList.Clear();
            for (var i = 0; i < allSpawned.Count; i++)
            {
                if (!allSpawned[i].Removed) MapEntity.SelectedList.Add(allSpawned[i]);
            }
            MapEntity.ClearEditingHUD();
        }

        string? undoToken = null;
        if (allSpawned.Count > 0)
        {
            var orderedForRemoval = allSpawned
                .OrderByDescending(e => e is Item it && SubEditorContext.IsWireItem(it) ? 2 : e is Gap ? 1 : 0)
                .ToArray();

            var batchUndo = new DelegateUndoAction(
                $"Remove {orderedForRemoval.Length} assembly entity(ies)",
                () =>
                {
                    var removedCount = 0;
                    for (var i = 0; i < orderedForRemoval.Length; i++)
                    {
                        var e = orderedForRemoval[i];
                        if (e.Removed) continue;
                        MapEntity.SelectedList?.Remove(e);
                        e.Remove();
                        removedCount++;
                    }
                    return new UndoActionOutcome(true, $"Removed {removedCount} assembly entity(ies).");
                });

            var entry = _undoManager.RecordBatch(
                sub,
                Name,
                $"Spawn assembly '{prefab.Identifier.Value}' x{targetPositions.Count} ({allSpawned.Count} entities)",
                [batchUndo],
                onBatchUndone: static () => MapEntity.ClearEditingHUD());
            undoToken = entry.UndoToken;
            _logInfo($"{Name}: spawned '{prefab.Identifier.Value}' x{targetPositions.Count} ({allSpawned.Count} entities, undo={undoToken}).");
        }

        return (new
        {
            coordinateSpace = mapper.EffectiveSpace,
            dryRun = false,
            assemblyId = prefab.Identifier.Value,
            totalSpawnedEntities = allSpawned.Count,
            undoToken,
            instances
        }, null);
    }

    private static bool TryParsePositions(JsonElement root, out List<Vector2> positions, out string? error)
    {
        positions = [];
        error = null;

        var hasSingle = root.TryGetProperty("position", out var singleProp) && singleProp.ValueKind != JsonValueKind.Null;
        var hasBatch = root.TryGetProperty("positions", out var batchProp) && batchProp.ValueKind != JsonValueKind.Null;

        if (hasSingle && hasBatch)
        {
            error = "Specify either 'position' or 'positions', not both.";
            return false;
        }
        if (!hasSingle && !hasBatch)
        {
            error = "Missing required parameter 'position' (or 'positions').";
            return false;
        }

        if (hasSingle)
        {
            if (!TryParsePointObject(singleProp, "position", out var pt, out error)) return false;
            positions.Add(pt);
            return true;
        }

        if (batchProp.ValueKind != JsonValueKind.Array)
        {
            error = "Parameter 'positions' must be an array of { x, y } objects.";
            return false;
        }

        var count = batchProp.GetArrayLength();
        if (count < 1 || count > MaxBatchPositions)
        {
            error = $"Parameter 'positions' must contain between 1 and {MaxBatchPositions} entries (got {count}).";
            return false;
        }

        positions = new List<Vector2>(count);
        var idx = 0;
        foreach (var elem in batchProp.EnumerateArray())
        {
            if (!TryParsePointObject(elem, $"positions[{idx}]", out var pt, out error)) return false;
            positions.Add(pt);
            idx++;
        }

        return true;
    }

    private static bool TryParsePointObject(JsonElement elem, string label, out Vector2 pt, out string? error)
    {
        pt = Vector2.Zero;
        error = null;

        if (elem.ValueKind != JsonValueKind.Object ||
            !elem.TryGetProperty("x", out var xp) || xp.ValueKind != JsonValueKind.Number || !xp.TryGetSingle(out var x) || float.IsNaN(x) || float.IsInfinity(x) ||
            !elem.TryGetProperty("y", out var yp) || yp.ValueKind != JsonValueKind.Number || !yp.TryGetSingle(out var y) || float.IsNaN(y) || float.IsInfinity(y))
        {
            error = $"'{label}' must be an object with finite numeric 'x' and 'y'.";
            return false;
        }

        pt = new Vector2(x, y);
        return true;
    }
}
