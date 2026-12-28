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
/// Queries WayPoints (navigation path nodes and SpawnPoints) on the loaded submarine.
/// Uses single-pass bucketing, pre-filters before Hull containment checks, omits null/default fields,
/// and serializes JSON off the main thread.
/// </summary>
public sealed class SubGetWayPointsTool : IMcpTool
{
    private static readonly HashSet<string> AllowedArgs = new(StringComparer.Ordinal)
    {
        "spawnTypes",
        "hullIds",
        "bounds",
        "onlySpawnPoints",
        "onlyPathWaypoints",
        "onlyDisconnected",
        "onlySelected",
        "offset",
        "limit",
        "coordinateSpace"
    };

    private static readonly JsonElement Schema = DelegateMcpTool.ParseSchema(
        """
        {
          "type": "object",
          "properties": {
            "spawnTypes": {
              "type": "array",
              "items": { "type": "string", "enum": ["Path", "Human", "Enemy", "Cargo", "Corpse", "Submarine", "ExitPoint", "Disabled"] }
            },
            "hullIds": { "type": "array", "items": { "type": "integer", "minimum": 0, "maximum": 65535 } },
            "bounds": {
              "type": "object",
              "properties": { "minX": { "type": "number" }, "maxX": { "type": "number" }, "minY": { "type": "number" }, "maxY": { "type": "number" } },
              "additionalProperties": false
            },
            "onlySpawnPoints": { "type": "boolean", "default": false },
            "onlyPathWaypoints": { "type": "boolean", "default": false },
            "onlyDisconnected": { "type": "boolean", "default": false },
            "onlySelected": { "type": "boolean", "default": false },
            "offset": { "type": "integer", "minimum": 0, "default": 0 },
            "limit": { "type": "integer", "minimum": 1, "maximum": 500, "default": 200 },
            "coordinateSpace": { "type": "string", "enum": ["default", "mapped", "native"] }
          },
          "additionalProperties": false
        }
        """);

    private readonly IMainThreadDispatcher _dispatcher;
    private readonly Func<ModRuntimeConfig> _configProvider;

    public string Name => "sub_get_waypoints";
    public string Description => "Query navigation path waypoints and spawnpoints (links, hull, doors/gaps/ladders, job/ID card configs) on the submarine.";
    public JsonElement InputSchema => Schema;

    public SubGetWayPointsTool(IMainThreadDispatcher dispatcher, Func<ModRuntimeConfig> configProvider)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _configProvider = configProvider ?? throw new ArgumentNullException(nameof(configProvider));
    }

    public async Task<McpToolCallResult> ExecuteAsync(JsonElement? arguments, CancellationToken cancellationToken)
    {
        if (!JsonArgHelper.TryGetObject(arguments, out var argsObj, out var err) ||
            !JsonArgHelper.ValidateAllowedProperties(argsObj, AllowedArgs, out err) ||
            !JsonArgHelper.TryGetStringSet(argsObj, "spawnTypes", out var spawnTypes, out err) ||
            !JsonArgHelper.TryGetUShortList(argsObj, "hullIds", false, 0, 500, out var hullIdList, out err) ||
            !JsonArgHelper.TryGetBounds(argsObj, "bounds", out var bounds, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "onlySpawnPoints", false, out var onlySpawnPoints, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "onlyPathWaypoints", false, out var onlyPathWaypoints, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "onlyDisconnected", false, out var onlyDisconnected, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "onlySelected", false, out var onlySelected, out err) ||
            !JsonArgHelper.TryGetInt(argsObj, "offset", 0, 0, int.MaxValue, out var offset, out err) ||
            !JsonArgHelper.TryGetInt(argsObj, "limit", 200, WayPointQueryFilter.MinLimit, WayPointQueryFilter.MaxLimit, out var limit, out err) ||
            !JsonArgHelper.TryGetCoordinateSpace(argsObj, out var coordinateSpace, out err))
        {
            return McpToolCallResult.Error(err ?? "Invalid arguments.");
        }

        var criteria = new WayPointQueryFilter.Criteria(
            SpawnTypes: spawnTypes,
            HullIds: hullIdList is { Count: > 0 } ? new HashSet<ushort>(hullIdList) : null,
            Bounds: bounds,
            OnlySpawnPoints: onlySpawnPoints,
            OnlyPathWaypoints: onlyPathWaypoints,
            OnlyDisconnected: onlyDisconnected,
            OnlySelected: onlySelected,
            Offset: offset,
            Limit: limit);

        var (payload, error) = await _dispatcher.InvokeAsync(
            () => CaptureOnMainThread(criteria, coordinateSpace),
            cancellationToken).ConfigureAwait(false);

        return error is not null ? McpToolCallResult.Error(error) : McpToolCallResult.Json(payload!);
    }

    private (object? Payload, string? Error) CaptureOnMainThread(WayPointQueryFilter.Criteria criteria, string coordinateSpace)
    {
        if (!SubEditorContext.TryGetActiveSubmarine(out var sub, out _, out var error) || sub is null)
        {
            return (null, error ?? "No submarine is loaded.");
        }

        var mapper = CoordinateMapperExtensions.FromConfig(_configProvider(), coordinateSpace);
        var nativeBounds = mapper.ToNativeBoundsFilter(criteria.Bounds);

        var buckets = SubEditorContext.CollectSubmarineBuckets(sub, collectHulls: true, collectWayPoints: true);
        var (hullEntries, validHullIds) = SubEditorContext.BuildHullLookup(buckets.Hulls);
        var selectedSet = MapEntity.SelectedList;
        var typeSet = criteria.SpawnTypes as HashSet<string>;
        var hullFilter = criteria.HullIds;

        var pathCount = 0;
        var spawnPointCount = 0;
        var edgeCount = 0;
        var matched = new List<(WayPoint Wp, ushort? HullId, bool IsSelected)>(64);

        for (var i = 0; i < buckets.WayPoints.Count; i++)
        {
            var wp = buckets.WayPoints[i];
            var isSpawn = wp.SpawnType != SpawnType.Path;
            if (isSpawn) spawnPointCount++; else pathCount++;

            var hasLinkedNeighbor = false;
            if (wp.linkedTo is not null)
            {
                foreach (var linked in wp.linkedTo)
                {
                    if (linked is WayPoint other && !other.Removed)
                    {
                        hasLinkedNeighbor = true;
                        if (wp.ID < other.ID) edgeCount++;
                    }
                }
            }

            var isSelected = selectedSet is not null && selectedSet.Contains(wp);
            if (criteria.OnlySelected && !isSelected) continue;
            if (criteria.OnlySpawnPoints && !isSpawn) continue;
            if (criteria.OnlyPathWaypoints && isSpawn) continue;
            if (criteria.OnlyDisconnected && hasLinkedNeighbor) continue;
            if (typeSet is not null && !typeSet.Contains(wp.SpawnType.ToString())) continue;
            if (nativeBounds is not null && !nativeBounds.Contains(wp.Position.X, wp.Position.Y)) continue;

            ushort? hullId = null;
            if (hullFilter is not null)
            {
                ushort? fb = wp.CurrentHull is { Removed: false } ch && validHullIds.Contains(ch.ID) ? ch.ID : null;
                hullId = BaroGeometry.FindContainingHullId(wp.Position.X, wp.Position.Y, hullEntries, fb);
                if (!hullId.HasValue || !hullFilter.Contains(hullId.Value)) continue;
            }

            matched.Add((wp, hullId, isSelected));
        }

        matched.Sort(static (a, b) => a.Wp.ID.CompareTo(b.Wp.ID));

        var totalMatched = matched.Count;
        var offset = Math.Max(0, criteria.Offset);
        var limit = Math.Clamp(criteria.Limit, WayPointQueryFilter.MinLimit, WayPointQueryFilter.MaxLimit);
        var end = Math.Min(totalMatched, offset + limit);
        var truncated = end < totalMatched;

        var page = new List<object>(Math.Max(0, end - offset));
        for (var i = offset; i < end; i++)
        {
            var (wp, resolvedHull, isSelected) = matched[i];
            var hullId = hullFilter is not null
                ? resolvedHull
                : BaroGeometry.FindContainingHullId(
                    wp.Position.X,
                    wp.Position.Y,
                    hullEntries,
                    wp.CurrentHull is { Removed: false } ch && validHullIds.Contains(ch.ID) ? ch.ID : null);

            ushort[]? linkedIds = null;
            if (wp.linkedTo is { Count: > 0 })
            {
                var ids = new List<ushort>(wp.linkedTo.Count);
                foreach (var linked in wp.linkedTo)
                {
                    if (linked is WayPoint other && !other.Removed) ids.Add(other.ID);
                }
                if (ids.Count > 0)
                {
                    ids.Sort();
                    linkedIds = ids.ToArray();
                }
            }

            string[]? tags = null;
            if (wp.Tags is not null)
            {
                List<string>? tList = null;
                foreach (var t in wp.Tags)
                {
                    if (!string.IsNullOrWhiteSpace(t.Value))
                    {
                        tList ??= new List<string>(4);
                        tList.Add(t.Value);
                    }
                }
                if (tList is { Count: > 0 })
                {
                    tList.Sort(StringComparer.OrdinalIgnoreCase);
                    tags = tList.ToArray();
                }
            }

            string[]? idCardTags = null;
            if (wp.IdCardTags is { Length: > 0 })
            {
                var icList = new List<string>(wp.IdCardTags.Length);
                foreach (var t in wp.IdCardTags)
                {
                    if (!string.IsNullOrWhiteSpace(t)) icList.Add(t);
                }
                if (icList.Count > 0) idCardTags = icList.ToArray();
            }

            page.Add(new
            {
                id = wp.ID,
                spawnType = wp.SpawnType.ToString(),
                position = mapper.FromNativePoint(wp.Position),
                hullId,
                linkedWaypointIds = linkedIds,
                connectedGapId = wp.ConnectedGap is { Removed: false } g ? (ushort?)g.ID : null,
                connectedDoorItemId = wp.ConnectedDoor?.Item is { Removed: false } d ? (ushort?)d.ID : null,
                ladderItemId = wp.Ladders?.Item is { Removed: false } l ? (ushort?)l.ID : null,
                stairStructureId = wp.Stairs is { Removed: false } st ? (ushort?)st.ID : null,
                assignedJob = wp.AssignedJob?.Identifier.Value,
                idCardDesc = string.IsNullOrWhiteSpace(wp.IdCardDesc) ? null : wp.IdCardDesc,
                idCardTags,
                tags,
                isTraversable = wp.IsTraversable ? null : (bool?)false,
                isSelected = isSelected ? (bool?)true : null
            });
        }

        return (new
        {
            submarineName = sub.Info?.Name ?? "Unnamed",
            coordinateSpace = mapper.EffectiveSpace,
            summary = new
            {
                totalWaypoints = buckets.WayPoints.Count,
                pathCount,
                spawnPointCount,
                uniqueLinkEdgeCount = edgeCount
            },
            totalMatched,
            offset,
            limit,
            returned = page.Count,
            truncated,
            waypoints = page
        }, null);
    }
}
