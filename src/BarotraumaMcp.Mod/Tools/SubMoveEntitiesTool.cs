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
/// Moves one or more MapEntities (Item, Structure, Hull, Gap, WayPoint) in the Submarine Editor
/// either via explicit per-entity delta/position ('moves') or relative to a reference anchor entity
/// ('anchorEntityId' + 'entityIds' with direction/gap/align/offset/rigid group or chaining),
/// with dryRun and McpUndoManager rollback.
/// </summary>
public sealed class SubMoveEntitiesTool : IMcpTool
{
    private const int MaxMovesPerCall = 200;

    private static readonly HashSet<string> AllowedTopLevelArgs = new(StringComparer.Ordinal)
    {
        "dryRun",
        "refreshHulls",
        "coordinateSpace",
        "moves",
        "anchorEntityId",
        "entityIds",
        "direction",
        "gap",
        "align",
        "offset",
        "preserveRelativeLayout",
        "chainSpacing"
    };

    private static readonly HashSet<string> AllowedMoveArgs = new(StringComparer.Ordinal)
    {
        "entityId",
        "delta",
        "position"
    };

    private static readonly JsonElement Schema = DelegateMcpTool.ParseSchema(
        """
        {
          "type": "object",
          "properties": {
            "dryRun": { "type": "boolean", "description": "Validate only (default false)." },
            "refreshHulls": { "type": "boolean", "description": "Call FindHull() on moved Items (default true)." },
            "coordinateSpace": { "type": "string", "enum": ["default", "mapped", "native"] },
            "moves": {
              "type": "array",
              "minItems": 1,
              "maxItems": 200,
              "description": "Explicit per-entity moves (mutually exclusive with anchorEntityId/entityIds).",
              "items": {
                "type": "object",
                "properties": {
                  "entityId": { "type": "integer", "minimum": 0, "maximum": 65535 },
                  "delta": {
                    "type": "object",
                    "properties": { "x": { "type": "number" }, "y": { "type": "number" } },
                    "required": ["x", "y"],
                    "additionalProperties": false
                  },
                  "position": {
                    "type": "object",
                    "properties": { "x": { "type": "number" }, "y": { "type": "number" } },
                    "required": ["x", "y"],
                    "additionalProperties": false
                  }
                },
                "required": ["entityId"],
                "additionalProperties": false
              }
            },
            "anchorEntityId": { "type": "integer", "minimum": 0, "maximum": 65535, "description": "Reference anchor entity ID for relative move mode (use with entityIds)." },
            "entityIds": {
              "type": "array",
              "minItems": 1,
              "maxItems": 200,
              "items": { "type": "integer", "minimum": 0, "maximum": 65535 },
              "description": "Entity IDs to move relative to anchorEntityId."
            },
            "direction": {
              "type": "string",
              "enum": ["center", "right", "left", "above", "below", "top_left", "top_right", "bottom_left", "bottom_right"],
              "description": "Side of anchorEntityId (default center)."
            },
            "gap": { "type": "number", "minimum": -2000, "maximum": 2000 },
            "align": { "type": "string", "enum": ["center", "top", "bottom", "left", "right"] },
            "offset": {
              "type": "object",
              "properties": { "x": { "type": "number" }, "y": { "type": "number" } },
              "required": ["x", "y"],
              "additionalProperties": false
            },
            "preserveRelativeLayout": { "type": "boolean", "description": "Move entityIds as a rigid group (default true)." },
            "chainSpacing": { "type": "number", "minimum": -2000, "maximum": 2000, "description": "Sequential spacing when preserveRelativeLayout=false." }
          },
          "additionalProperties": false
        }
        """);

    private readonly IMainThreadDispatcher _dispatcher;
    private readonly McpUndoManager _undoManager;
    private readonly Func<ModRuntimeConfig> _configProvider;
    private readonly Action<string> _logInfo;

    public string Name => "sub_move_entities";
    public string Description => "Move entities (Item/Structure/Hull/Gap/WayPoint) by explicit delta/position ('moves') OR relative to an anchorEntityId ('anchorEntityId'+'entityIds', rigid group or chained), with dryRun and mcp_undo.";
    public JsonElement InputSchema => Schema;

    public SubMoveEntitiesTool(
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
            !JsonArgHelper.TryGetBool(argsObj, "refreshHulls", true, out var refreshHulls, out err) ||
            !JsonArgHelper.TryGetCoordinateSpace(argsObj, out var coordinateSpace, out err) ||
            !JsonArgHelper.TryGetOptionalUShort(argsObj, "anchorEntityId", out var anchorEntityId, out err))
        {
            return McpToolCallResult.Error(err ?? "Invalid arguments.");
        }

        var hasMoves = argsObj.TryGetProperty("moves", out var movesProp) && movesProp.ValueKind != JsonValueKind.Null;
        var hasNear = anchorEntityId.HasValue || (argsObj.TryGetProperty("entityIds", out var idsProp) && idsProp.ValueKind != JsonValueKind.Null);

        if (hasMoves && hasNear)
        {
            return McpToolCallResult.Error("Specify either 'moves' OR ('anchorEntityId' + 'entityIds'), not both.");
        }
        if (!hasMoves && !hasNear)
        {
            return McpToolCallResult.Error("Must provide either 'moves' or ('anchorEntityId' + 'entityIds').");
        }

        if (hasMoves)
        {
            if (!TryParseMoves(argsObj, out var moves, out err))
            {
                return McpToolCallResult.Error(err ?? "Invalid 'moves' parameter.");
            }

            var (payload, error) = await _dispatcher.InvokeAsync(
                () => ExecuteMovesOnMainThread(moves, dryRun, refreshHulls, coordinateSpace),
                cancellationToken).ConfigureAwait(false);

            return error is not null ? McpToolCallResult.Error(error) : McpToolCallResult.Json(payload!);
        }

        if (!anchorEntityId.HasValue)
        {
            return McpToolCallResult.Error("Missing required 'anchorEntityId' when using 'entityIds'.");
        }

        if (!JsonArgHelper.TryGetUShortList(argsObj, "entityIds", true, 1, MaxMovesPerCall, out var entityIds, out err) ||
            !JsonArgHelper.TryGetEnumString(argsObj, "direction", "center", RelativePlacement.AllowedDirections, out var direction, out err) ||
            !JsonArgHelper.TryGetOptionalFloatInRange(argsObj, "gap", -2000f, 2000f, out var gapOpt, out err) ||
            !JsonArgHelper.TryGetEnumString(argsObj, "align", "center", RelativePlacement.AllowedAlignments, out var align, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "preserveRelativeLayout", true, out var preserveRelativeLayout, out err) ||
            !JsonArgHelper.TryGetOptionalFloatInRange(argsObj, "chainSpacing", -2000f, 2000f, out var chainSpacing, out err))
        {
            return McpToolCallResult.Error(err ?? "Invalid relative move arguments.");
        }

        var offset = Vector2.Zero;
        if (argsObj.TryGetProperty("offset", out var offProp) && offProp.ValueKind != JsonValueKind.Null)
        {
            if (offProp.ValueKind != JsonValueKind.Object ||
                !offProp.TryGetProperty("x", out var ox) || ox.ValueKind != JsonValueKind.Number ||
                !offProp.TryGetProperty("y", out var oy) || oy.ValueKind != JsonValueKind.Number)
            {
                return McpToolCallResult.Error("Parameter 'offset' must be an object with numeric 'x' and 'y'.");
            }
            offset = new Vector2((float)ox.GetDouble(), (float)oy.GetDouble());
        }

        var distinctIds = new List<ushort>(entityIds!.Count);
        var seen = new HashSet<ushort>();
        foreach (var id in entityIds)
        {
            if (seen.Add(id)) distinctIds.Add(id);
        }

        var (nearPayload, nearError) = await _dispatcher.InvokeAsync(
            () => ExecuteNearOnMainThread(
                anchorEntityId.Value, distinctIds, direction, gapOpt ?? 0f, align, offset,
                preserveRelativeLayout, chainSpacing, refreshHulls, dryRun, coordinateSpace),
            cancellationToken).ConfigureAwait(false);

        return nearError is not null ? McpToolCallResult.Error(nearError) : McpToolCallResult.Json(nearPayload!);
    }

    private (object? Payload, string? Error) ExecuteMovesOnMainThread(
        List<MoveSpec> moves,
        bool dryRun,
        bool refreshHulls,
        string coordinateSpace)
    {
        if (!SubEditorContext.TryGetEditableSubmarine(out var sub, out var guardError) || sub is null)
        {
            return (null, guardError ?? "Submarine Editor is not active.");
        }

        var mapper = CoordinateMapperExtensions.FromConfig(_configProvider(), coordinateSpace);

        var results = new List<object>(moves.Count);
        var undoActions = new List<IMcpUndoAction>(moves.Count);
        var modifiedEntities = new List<MapEntity>(moves.Count);
        var succeeded = 0;
        var failed = 0;

        for (var i = 0; i < moves.Count; i++)
        {
            var move = moves[i];
            var entity = SubEditorContext.FindEntityById(sub, move.EntityId);
            if (entity is null || entity.Removed)
            {
                failed++;
                results.Add(new
                {
                    index = i,
                    entityId = move.EntityId,
                    ok = false,
                    error = $"Entity {move.EntityId} not found."
                });
                continue;
            }

            var delta = move.Delta ?? (mapper.ToNativeVector2(move.Position!.Value) - entity.Position);
            ApplySingleMove(i, entity, delta, refreshHulls, dryRun, mapper, results, undoActions, modifiedEntities);
            succeeded++;
        }

        string? undoToken = null;
        if (!dryRun && modifiedEntities.Count > 0)
        {
            var snapshot = modifiedEntities.ToArray();
            SubEditorContext.RefreshEditorHudIfSelected(snapshot);
            if (undoActions.Count > 0)
            {
                var entry = _undoManager.RecordBatch(
                    sub,
                    Name,
                    $"Move {snapshot.Length} entity/entities",
                    undoActions,
                    onBatchUndone: () => SubEditorContext.RefreshEditorHudIfSelected(snapshot));
                undoToken = entry.UndoToken;
                _logInfo($"{Name}: moved {succeeded}, failed {failed} (undo={undoToken}).");
            }
        }

        return (new
        {
            coordinateSpace = mapper.EffectiveSpace,
            dryRun,
            totalRequested = moves.Count,
            succeeded,
            failed,
            undoToken,
            results
        }, null);
    }

    private (object? Payload, string? Error) ExecuteNearOnMainThread(
        ushort anchorEntityId,
        IReadOnlyList<ushort> requestedIds,
        string direction,
        float gap,
        string align,
        Vector2 offset,
        bool preserveRelativeLayout,
        float? chainSpacing,
        bool refreshHulls,
        bool dryRun,
        string coordinateSpace)
    {
        if (!SubEditorContext.TryGetEditableSubmarine(out var sub, out var guardError) || sub is null)
        {
            return (null, guardError ?? "Submarine Editor is not active.");
        }

        var mapper = CoordinateMapperExtensions.FromConfig(_configProvider(), coordinateSpace);

        var anchor = SubEditorContext.FindEntityById(sub, anchorEntityId);
        if (anchor is null || anchor.Removed)
        {
            return (null, $"Anchor entity {anchorEntityId} not found.");
        }

        var anchorBounds = SubEditorContext.ToBoundsDto(anchor.Rect);
        var targets = new List<MapEntity>(requestedIds.Count);
        var notFoundIds = new List<ushort>();
        for (var i = 0; i < requestedIds.Count; i++)
        {
            var id = requestedIds[i];
            if (id == anchorEntityId)
            {
                return (null, $"Cannot move anchorEntityId ({anchorEntityId}) relative to itself.");
            }
            var e = SubEditorContext.FindEntityById(sub, id);
            if (e is not null && !e.Removed) targets.Add(e);
            else notFoundIds.Add(id);
        }

        if (targets.Count == 0)
        {
            return (null, "None of the requested entityIds were found on current submarine.");
        }

        var results = new List<object>(targets.Count);
        var undoActions = new List<IMcpUndoAction>(targets.Count);
        var modifiedEntities = new List<MapEntity>(targets.Count);

        if (preserveRelativeLayout && targets.Count > 1)
        {
            var groupBoundsArr = new BoundsDto[targets.Count];
            for (var i = 0; i < targets.Count; i++)
            {
                groupBoundsArr[i] = SubEditorContext.ToBoundsDto(targets[i].Rect);
            }
            var groupBounds = BaroGeometry.MergeBounds(groupBoundsArr);
            var groupCenter = new Vector2((groupBounds.MinX + groupBounds.MaxX) * 0.5f, (groupBounds.MinY + groupBounds.MaxY) * 0.5f);
            var targetCenter = RelativePlacement.ComputeTargetCenter(
                anchorBounds, groupBounds.MaxX - groupBounds.MinX, groupBounds.MaxY - groupBounds.MinY,
                direction, gap, align, offset.X, offset.Y);
            var delta = new Vector2(targetCenter.X, targetCenter.Y) - groupCenter;

            for (var i = 0; i < targets.Count; i++)
            {
                ApplySingleMove(i, targets[i], delta, refreshHulls, dryRun, mapper, results, undoActions, modifiedEntities);
            }
        }
        else
        {
            var refBounds = anchorBounds;
            for (var i = 0; i < targets.Count; i++)
            {
                var entity = targets[i];
                var eBounds = SubEditorContext.ToBoundsDto(entity.Rect);
                var eWidth = eBounds.MaxX - eBounds.MinX;
                var eHeight = eBounds.MaxY - eBounds.MinY;

                var stepGap = (i > 0 && chainSpacing.HasValue) ? chainSpacing.Value : gap;
                var stepOffset = (i > 0 && chainSpacing.HasValue) ? Vector2.Zero : offset;

                var targetCenter = RelativePlacement.ComputeTargetCenter(
                    refBounds, eWidth, eHeight, direction, stepGap, align, stepOffset.X, stepOffset.Y);
                var delta = new Vector2(targetCenter.X, targetCenter.Y) - entity.Position;

                ApplySingleMove(i, entity, delta, refreshHulls, dryRun, mapper, results, undoActions, modifiedEntities);

                if (chainSpacing.HasValue)
                {
                    refBounds = dryRun
                        ? new BoundsDto(
                            targetCenter.X - eWidth * 0.5f,
                            targetCenter.X + eWidth * 0.5f,
                            targetCenter.Y - eHeight * 0.5f,
                            targetCenter.Y + eHeight * 0.5f)
                        : SubEditorContext.ToBoundsDto(entity.Rect);
                }
            }
        }

        string? undoToken = null;
        if (!dryRun && modifiedEntities.Count > 0)
        {
            var snapshot = modifiedEntities.ToArray();
            SubEditorContext.RefreshEditorHudIfSelected(snapshot);
            if (undoActions.Count > 0)
            {
                var entry = _undoManager.RecordBatch(
                    sub,
                    Name,
                    $"Move {snapshot.Length} entity/entities near #{anchorEntityId}",
                    undoActions,
                    onBatchUndone: () => SubEditorContext.RefreshEditorHudIfSelected(snapshot));
                undoToken = entry.UndoToken;
                _logInfo($"{Name}: moved {snapshot.Length} entity/entities near #{anchorEntityId} (undo={undoToken}).");
            }
        }

        return (new
        {
            coordinateSpace = mapper.EffectiveSpace,
            anchor = new
            {
                entityId = anchor.ID,
                position = mapper.FromNativePoint(anchor.Position),
                bounds = mapper.FromNativeBounds(anchorBounds)
            },
            dryRun,
            movedCount = targets.Count,
            notFoundIds = notFoundIds.Count > 0 ? notFoundIds : null,
            undoToken,
            results
        }, null);
    }

    private static void ApplySingleMove(
        int index,
        MapEntity entity,
        Vector2 delta,
        bool refreshHulls,
        bool dryRun,
        CoordinateMapper mapper,
        List<object> results,
        List<IMcpUndoAction> undoActions,
        List<MapEntity> modifiedEntities)
    {
        var oldPos = entity.Position;
        var predictedPos = oldPos + delta;

        if (dryRun)
        {
            results.Add(new
            {
                index,
                entityId = entity.ID,
                ok = true,
                from = mapper.FromNativePoint(oldPos),
                to = mapper.FromNativePoint(predictedPos)
            });
            return;
        }

        entity.Move(delta, ignoreContacts: true);
        if (refreshHulls && entity is Item movedItem)
        {
            movedItem.FindHull();
        }

        var actualPos = entity.Position;
        var actualDelta = actualPos - oldPos;
        modifiedEntities.Add(entity);

        var capturedEntity = entity;
        var revertDelta = -actualDelta;
        undoActions.Add(DelegateUndoAction.FromBool(
            $"Move #{capturedEntity.ID} back",
            () =>
            {
                if (capturedEntity.Removed) return false;
                capturedEntity.Move(revertDelta, ignoreContacts: true);
                if (refreshHulls && capturedEntity is Item it) it.FindHull();
                return true;
            }));

        results.Add(new
        {
            index,
            entityId = entity.ID,
            ok = true,
            from = mapper.FromNativePoint(oldPos),
            to = mapper.FromNativePoint(actualPos)
        });
    }

    private static bool TryParseMoves(JsonElement root, out List<MoveSpec> moves, out string? error)
    {
        moves = new List<MoveSpec>();
        error = null;

        if (!root.TryGetProperty("moves", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            error = "Missing required array parameter 'moves'.";
            return false;
        }

        var count = arr.GetArrayLength();
        if (count < 1 || count > MaxMovesPerCall)
        {
            error = $"Parameter 'moves' must contain between 1 and {MaxMovesPerCall} items (got {count}).";
            return false;
        }

        moves = new List<MoveSpec>(count);
        var idx = 0;
        foreach (var elem in arr.EnumerateArray())
        {
            if (elem.ValueKind != JsonValueKind.Object)
            {
                error = $"moves[{idx}] must be a JSON object.";
                return false;
            }

            if (!JsonArgHelper.ValidateAllowedProperties(elem, AllowedMoveArgs, out error) ||
                !JsonArgHelper.TryGetOptionalUShort(elem, "entityId", out var entityId, out error))
            {
                error = $"moves[{idx}]: {error}";
                return false;
            }

            if (entityId is null)
            {
                error = $"moves[{idx}]: missing required parameter 'entityId'.";
                return false;
            }

            Vector2? delta = null;
            if (elem.TryGetProperty("delta", out var dProp) && dProp.ValueKind != JsonValueKind.Null)
            {
                if (dProp.ValueKind != JsonValueKind.Object ||
                    !dProp.TryGetProperty("x", out var dx) || dx.ValueKind != JsonValueKind.Number ||
                    !dProp.TryGetProperty("y", out var dy) || dy.ValueKind != JsonValueKind.Number)
                {
                    error = $"moves[{idx}]: 'delta' must be an object with numeric 'x' and 'y'.";
                    return false;
                }
                delta = new Vector2((float)dx.GetDouble(), (float)dy.GetDouble());
            }

            Vector2? position = null;
            if (elem.TryGetProperty("position", out var pProp) && pProp.ValueKind != JsonValueKind.Null)
            {
                if (pProp.ValueKind != JsonValueKind.Object ||
                    !pProp.TryGetProperty("x", out var px) || px.ValueKind != JsonValueKind.Number ||
                    !pProp.TryGetProperty("y", out var py) || py.ValueKind != JsonValueKind.Number)
                {
                    error = $"moves[{idx}]: 'position' must be an object with numeric 'x' and 'y'.";
                    return false;
                }
                position = new Vector2((float)px.GetDouble(), (float)py.GetDouble());
            }

            if (delta is null && position is null)
            {
                error = $"moves[{idx}]: specify either 'delta' or 'position'.";
                return false;
            }
            if (delta is not null && position is not null)
            {
                error = $"moves[{idx}]: specify only one of 'delta' or 'position', not both.";
                return false;
            }

            moves.Add(new MoveSpec(entityId.Value, delta, position));
            idx++;
        }

        return true;
    }

    private sealed record MoveSpec(ushort EntityId, Vector2? Delta, Vector2? Position);
}
