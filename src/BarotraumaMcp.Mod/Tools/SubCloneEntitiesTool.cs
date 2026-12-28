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
/// Clones a group of entities (Items, Structures, Hulls, Gaps, WayPoints) with a pixel offset
/// (or batch of offsets) and optional horizontal mirroring (mirrorX), automatically preserving
/// properties (including BaroPLC scripts), linkedTo relations, and internal wires with ID remapping
/// and mcp_undo rollback.
/// </summary>
public sealed class SubCloneEntitiesTool : IMcpTool
{
    private const int MaxSourceEntities = 500;
    private const int MaxBatchOffsets = 20;
    private const int MaxTotalClonedEntities = 1000;
    private const int MaxNotFoundHint = 20;

    private static readonly HashSet<string> AllowedArgs = new(StringComparer.Ordinal)
    {
        "entityIds",
        "offset",
        "offsets",
        "mirrorX",
        "includeInternalWires",
        "includeEntities",
        "selectCloned",
        "dryRun",
        "coordinateSpace"
    };

    private static readonly JsonElement Schema = DelegateMcpTool.ParseSchema(
        """
        {
          "type": "object",
          "properties": {
            "entityIds": {
              "type": "array",
              "items": { "type": "integer", "minimum": 0, "maximum": 65535 },
              "minItems": 1,
              "maxItems": 500
            },
            "offset": {
              "type": "object",
              "properties": { "x": { "type": "number" }, "y": { "type": "number" } },
              "required": ["x", "y"],
              "additionalProperties": false,
              "description": "Single translation delta (mutually exclusive with offsets)."
            },
            "offsets": {
              "type": "array",
              "minItems": 1,
              "maxItems": 20,
              "items": {
                "type": "object",
                "properties": { "x": { "type": "number" }, "y": { "type": "number" } },
                "required": ["x", "y"],
                "additionalProperties": false
              }
            },
            "mirrorX": { "type": "boolean", "description": "Mirror horizontally around group center X (default false)." },
            "includeInternalWires": { "type": "boolean", "description": "Auto-include & remap internal wires (default true)." },
            "includeEntities": { "type": "boolean", "description": "Include per-entity details in addition to idMap (default false)." },
            "selectCloned": { "type": "boolean" },
            "dryRun": { "type": "boolean" },
            "coordinateSpace": { "type": "string", "enum": ["default", "mapped", "native"] }
          },
          "required": ["entityIds"],
          "additionalProperties": false
        }
        """);

    private readonly IMainThreadDispatcher _dispatcher;
    private readonly McpUndoManager _undoManager;
    private readonly Func<ModRuntimeConfig> _configProvider;
    private readonly Action<string> _logInfo;

    public string Name => "sub_clone_entities";
    public string Description => "Clone a group of entities by offset/offsets with optional mirrorX, preserving component properties, linkedTo, and internal wires with idMap and mcp_undo.";
    public JsonElement InputSchema => Schema;

    public SubCloneEntitiesTool(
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
            !JsonArgHelper.TryGetUShortList(argsObj, "entityIds", true, 1, MaxSourceEntities, out var entityIds, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "mirrorX", false, out var mirrorX, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "includeInternalWires", true, out var includeInternalWires, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "includeEntities", false, out var includeEntities, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "selectCloned", false, out var selectCloned, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "dryRun", false, out var dryRun, out err) ||
            !JsonArgHelper.TryGetCoordinateSpace(argsObj, out var coordinateSpace, out err))
        {
            return McpToolCallResult.Error(err ?? "Invalid arguments.");
        }

        if (!TryParseOffsets(argsObj, out var offsets, out err) || offsets.Count == 0)
        {
            return McpToolCallResult.Error(err ?? "Must provide either 'offset' or 'offsets'.");
        }

        var distinctIds = entityIds!.Distinct().ToList();
        var (payload, error) = await _dispatcher.InvokeAsync(
            () => ExecuteOnMainThread(distinctIds, offsets, mirrorX, includeInternalWires, includeEntities, selectCloned, dryRun, coordinateSpace),
            cancellationToken).ConfigureAwait(false);

        return error is not null
            ? McpToolCallResult.Error(error)
            : McpToolCallResult.Json(payload!);
    }

    private (object? Payload, string? Error) ExecuteOnMainThread(
        List<ushort> requestedIds,
        List<Vector2> offsets,
        bool mirrorX,
        bool includeInternalWires,
        bool includeEntities,
        bool selectCloned,
        bool dryRun,
        string coordinateSpace)
    {
        if (!SubEditorContext.TryGetEditableSubmarine(out var sub, out var guardError) || sub is null)
        {
            return (null, guardError ?? "Submarine Editor is not active.");
        }

        var mapper = CoordinateMapperExtensions.FromConfig(_configProvider(), coordinateSpace);

        var sourceEntities = new List<MapEntity>(requestedIds.Count);
        var sourceSet = new HashSet<MapEntity>();
        var notFoundIds = new List<ushort>();

        for (var i = 0; i < requestedIds.Count; i++)
        {
            var id = requestedIds[i];
            var e = SubEditorContext.FindEntityById(sub, id);
            if (e is not null && !e.Removed)
            {
                if (sourceSet.Add(e)) sourceEntities.Add(e);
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

        var internalWireCount = 0;
        if (includeInternalWires)
        {
            var internalWires = EditorSaveItemAssemblyTool.CollectInternalWires(sub, sourceSet);
            for (var i = 0; i < internalWires.Count; i++)
            {
                if (sourceSet.Add(internalWires[i]))
                {
                    sourceEntities.Add(internalWires[i]);
                    internalWireCount++;
                }
            }
        }

        if ((long)sourceEntities.Count * offsets.Count > MaxTotalClonedEntities)
        {
            return (null, $"Total cloned entities ({sourceEntities.Count} x {offsets.Count} = {sourceEntities.Count * offsets.Count}) exceeds limit ({MaxTotalClonedEntities}). Split into smaller batches.");
        }

        // Precompute wire flags and horizontal mirror pivot once
        var isSourceWire = new bool[sourceEntities.Count];
        var minX = float.MaxValue;
        var maxX = float.MinValue;
        var hasBounds = false;
        for (var i = 0; i < sourceEntities.Count; i++)
        {
            var e = sourceEntities[i];
            if (e is Item it && SubEditorContext.IsWireItem(it))
            {
                isSourceWire[i] = true;
                continue;
            }
            var b = SubEditorContext.ToBoundsDto(e.Rect);
            if (b.MinX < minX) minX = b.MinX;
            if (b.MaxX > maxX) maxX = b.MaxX;
            hasBounds = true;
        }
        var pivotX = hasBounds ? (minX + maxX) * 0.5f : 0f;
        var hiddenSubPos = sub.HiddenSubPosition;
        var localPivotX = pivotX - hiddenSubPos.X;

        if (dryRun)
        {
            var previews = new List<object>(offsets.Count);
            for (var copyIdx = 0; copyIdx < offsets.Count; copyIdx++)
            {
                var off = offsets[copyIdx];
                List<object>? entityPreviews = null;
                if (includeEntities)
                {
                    entityPreviews = new List<object>();
                    for (var i = 0; i < sourceEntities.Count; i++)
                    {
                        if (isSourceWire[i]) continue;
                        var src = sourceEntities[i];
                        var targetPos = new Vector2(
                            mirrorX ? (2f * pivotX - src.Position.X + off.X) : (src.Position.X + off.X),
                            src.Position.Y + off.Y);
                        entityPreviews.Add(new
                        {
                            sourceId = src.ID,
                            entityType = src.GetType().Name,
                            targetPosition = mapper.FromNativePoint(targetPos)
                        });
                    }
                }

                previews.Add(new
                {
                    copyIndex = copyIdx,
                    offset = SubEditorContext.ToPoint2Dto(off),
                    entityCount = sourceEntities.Count,
                    internalWireCount,
                    entities = entityPreviews
                });
            }

            return (new
            {
                coordinateSpace = mapper.EffectiveSpace,
                dryRun = true,
                mirrorX = mirrorX ? (bool?)true : null,
                copies = previews
            }, null);
        }

        var originalWireNodes = new Dictionary<int, List<Vector2>>();
        for (var i = 0; i < sourceEntities.Count; i++)
        {
            if (isSourceWire[i] && sourceEntities[i] is Item wireItem && wireItem.GetComponent<Wire>() is { } origWire)
            {
                var nodes = origWire.GetNodes();
                if (nodes is { Count: > 0 })
                {
                    originalWireNodes[i] = new List<Vector2>(nodes);
                }
            }
        }

        var allCloned = new List<MapEntity>(sourceEntities.Count * offsets.Count);
        var copyResults = new List<object>(offsets.Count);

        for (var copyIdx = 0; copyIdx < offsets.Count; copyIdx++)
        {
            var off = offsets[copyIdx];
            var cloned = MapEntity.Clone(sourceEntities);
            if (cloned is null || cloned.Count == 0)
            {
                return (null, $"MapEntity.Clone failed for copy #{copyIdx}.");
            }

            var idMap = new Dictionary<string, ushort>(cloned.Count);
            var wireClonePairs = new List<(int SourceIndex, Wire ClonedWire)>(internalWireCount);

            for (var i = 0; i < cloned.Count && i < sourceEntities.Count; i++)
            {
                var src = sourceEntities[i];
                var dst = cloned[i];
                if (dst is null || dst.Removed) continue;

                idMap[src.ID.ToString()] = dst.ID;
                allCloned.Add(dst);

                if (isSourceWire[i] && dst is Item dstItem && dstItem.GetComponent<Wire>() is { } clonedWire)
                {
                    wireClonePairs.Add((i, clonedWire));
                    continue;
                }

                var targetX = mirrorX ? (2f * pivotX - dst.Position.X + off.X) : (dst.Position.X + off.X);
                var delta = new Vector2(targetX - dst.Position.X, off.Y);
                if (delta.LengthSquared() > 1e-6f)
                {
                    dst.Move(delta, ignoreContacts: true);
                }

                if (mirrorX)
                {
                    if (dst is Item item)
                    {
                        if (item.Prefab?.CanSpriteFlipX == true || item.Prefab?.CanFlipX == true)
                        {
                            item.FlipX(relativeToSub: false);
                        }
                        if (MathF.Abs(item.Rotation) > 1e-3f)
                        {
                            item.Rotation = -item.Rotation;
                        }
                    }
                    else if (dst is Structure st)
                    {
                        if (st.Prefab?.CanSpriteFlipX == true)
                        {
                            st.FlipX(relativeToSub: false);
                        }
                        if (MathF.Abs(st.Rotation) > 1e-3f)
                        {
                            st.Rotation = -st.Rotation;
                        }
                    }
                }

                if (dst is Item movedItem)
                {
                    movedItem.FindHull();
                }
            }

            for (var w = 0; w < wireClonePairs.Count; w++)
            {
                var (srcIdx, clonedWire) = wireClonePairs[w];
                if (sourceEntities[srcIdx] is Item srcWireItem && srcWireItem.GetComponent<Wire>() is { } srcWire)
                {
                    var isHidden = srcWire.HiddenInGame || srcWireItem.HiddenInGame;
                    clonedWire.HiddenInGame = isHidden;
                    clonedWire.Item.HiddenInGame = isHidden;
                }

                if (originalWireNodes.TryGetValue(srcIdx, out var origNodes) && origNodes.Count > 0)
                {
                    var newNodes = new Vector2[origNodes.Count];
                    for (var n = 0; n < origNodes.Count; n++)
                    {
                        var pt = origNodes[n];
                        var nx = mirrorX ? (2f * localPivotX - pt.X + off.X) : (pt.X + off.X);
                        newNodes[n] = new Vector2(nx, pt.Y + off.Y);
                    }
                    clonedWire.SetNodes(newNodes);
                    clonedWire.FixNodeEnds();
                    clonedWire.Hidden = false;
                    clonedWire.Drawable = newNodes.Length > 0;
                }
                else
                {
                    clonedWire.FixNodeEnds();
                }
            }

            List<object>? entitiesOut = null;
            if (includeEntities)
            {
                entitiesOut = new List<object>();
                for (var i = 0; i < cloned.Count && i < sourceEntities.Count; i++)
                {
                    if (isSourceWire[i]) continue;
                    var dst = cloned[i];
                    if (dst is null || dst.Removed) continue;
                    entitiesOut.Add(new
                    {
                        sourceId = sourceEntities[i].ID,
                        id = dst.ID,
                        entityType = dst.GetType().Name,
                        prefabId = dst.Prefab?.Identifier.Value ?? string.Empty,
                        position = mapper.FromNativePoint(dst.Position)
                    });
                }
            }

            copyResults.Add(new
            {
                copyIndex = copyIdx,
                offset = SubEditorContext.ToPoint2Dto(off),
                clonedCount = cloned.Count,
                internalWiresCloned = wireClonePairs.Count,
                idMap,
                entities = entitiesOut
            });
        }

        if (Screen.Selected is SubEditorScreen editorScreen && allCloned.Count > 0)
        {
            try { editorScreen.EntityAddedOrDeleted(allCloned); } catch { /* ignore */ }
        }

        if (selectCloned && allCloned.Count > 0)
        {
            MapEntity.SelectedList.Clear();
            for (var i = 0; i < allCloned.Count; i++)
            {
                if (!allCloned[i].Removed) MapEntity.SelectedList.Add(allCloned[i]);
            }
            MapEntity.ClearEditingHUD();
        }

        string? undoToken = null;
        if (allCloned.Count > 0)
        {
            // Single batch-remove undo action (wires -> gaps -> parents) avoids allocating hundreds of closures.
            var orderedForRemoval = allCloned
                .OrderByDescending(e => e is Item it && SubEditorContext.IsWireItem(it) ? 2 : e is Gap ? 1 : 0)
                .ToArray();

            var batchUndo = new DelegateUndoAction(
                $"Remove {orderedForRemoval.Length} cloned entity(ies)",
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
                    return new UndoActionOutcome(true, $"Removed {removedCount} cloned entity(ies).");
                });

            var entry = _undoManager.RecordBatch(
                sub,
                Name,
                $"Clone {sourceEntities.Count} entity(ies) x{offsets.Count}" + (mirrorX ? " (mirrorX)" : string.Empty),
                [batchUndo],
                onBatchUndone: static () => MapEntity.ClearEditingHUD());
            undoToken = entry.UndoToken;
            _logInfo($"{Name}: cloned {sourceEntities.Count} x{offsets.Count} (total {allCloned.Count}, mirrorX={mirrorX}, undo={undoToken}).");
        }

        return (new
        {
            coordinateSpace = mapper.EffectiveSpace,
            dryRun = false,
            mirrorX = mirrorX ? (bool?)true : null,
            totalClonedEntities = allCloned.Count,
            undoToken,
            copies = copyResults
        }, null);
    }

    private static bool TryParseOffsets(JsonElement root, out List<Vector2> offsets, out string? error)
    {
        offsets = [];
        error = null;

        var hasSingle = root.TryGetProperty("offset", out var singleProp) && singleProp.ValueKind != JsonValueKind.Null;
        var hasBatch = root.TryGetProperty("offsets", out var batchProp) && batchProp.ValueKind != JsonValueKind.Null;

        if (hasSingle && hasBatch)
        {
            error = "Specify either 'offset' or 'offsets', not both.";
            return false;
        }
        if (!hasSingle && !hasBatch)
        {
            error = "Missing required parameter 'offset' (or 'offsets').";
            return false;
        }

        if (hasSingle)
        {
            if (!TryParseOffsetObject(singleProp, "offset", out var v, out error)) return false;
            offsets.Add(v);
            return true;
        }

        if (batchProp.ValueKind != JsonValueKind.Array)
        {
            error = "Parameter 'offsets' must be an array of { x, y } objects.";
            return false;
        }

        var count = batchProp.GetArrayLength();
        if (count < 1 || count > MaxBatchOffsets)
        {
            error = $"Parameter 'offsets' must contain between 1 and {MaxBatchOffsets} entries (got {count}).";
            return false;
        }

        offsets = new List<Vector2>(count);
        var idx = 0;
        foreach (var elem in batchProp.EnumerateArray())
        {
            if (!TryParseOffsetObject(elem, $"offsets[{idx}]", out var v, out error)) return false;
            offsets.Add(v);
            idx++;
        }

        return true;
    }

    private static bool TryParseOffsetObject(JsonElement elem, string label, out Vector2 vec, out string? error)
    {
        vec = Vector2.Zero;
        error = null;

        if (elem.ValueKind != JsonValueKind.Object ||
            !elem.TryGetProperty("x", out var xp) || xp.ValueKind != JsonValueKind.Number || !xp.TryGetSingle(out var x) || float.IsNaN(x) || float.IsInfinity(x) ||
            !elem.TryGetProperty("y", out var yp) || yp.ValueKind != JsonValueKind.Number || !yp.TryGetSingle(out var y) || float.IsNaN(y) || float.IsInfinity(y))
        {
            error = $"'{label}' must be an object with finite numeric 'x' and 'y'.";
            return false;
        }

        vec = new Vector2(x, y);
        return true;
    }
}
