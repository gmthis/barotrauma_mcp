using System.Text.Json;
using System.Text.Json.Serialization;
using Barotrauma;
using Barotrauma.Items.Components;
using BarotraumaMcp.Core.Dispatch;
using BarotraumaMcp.Core.Protocol;
using BarotraumaMcp.Core.Submarine;
using BarotraumaMcp.Core.Tools;
using BarotraumaMcp.Mod.Config;
using BarotraumaMcp.Mod.Editor;

namespace BarotraumaMcp.Mod.Tools;

/// <summary>
/// Reads hull geometry, volume/ballast metrics, LinkedTo multi-hull logical rooms, ConnectedGaps adjacency,
/// and inferred room functions. Collects a lightweight snapshot on the main thread in a single pass
/// and runs all layout analysis and JSON serialization off the main thread.
/// </summary>
public sealed class SubGetHullsTool : IMcpTool
{
    private static readonly HashSet<string> AllowedArgs = new(StringComparer.Ordinal)
    {
        "includeEquipmentSummary",
        "includeAdjacency",
        "includeLogicalRooms",
        "roomNameFilter",
        "coordinateSpace"
    };

    private static readonly JsonElement Schema = DelegateMcpTool.ParseSchema(
        """
        {
          "type": "object",
          "properties": {
            "includeEquipmentSummary": { "type": "boolean", "default": true, "description": "Infer room functions and key equipment per hull." },
            "includeAdjacency": { "type": "boolean", "default": true, "description": "Compute adjacent hulls and door/hatch info via ConnectedGaps." },
            "includeLogicalRooms": { "type": "boolean", "default": true, "description": "Include composite rooms merged via LinkedTo (>1 hull)." },
            "roomNameFilter": { "type": "string", "description": "Substring filter on roomName or displayName." },
            "coordinateSpace": { "type": "string", "enum": ["default", "mapped", "native"] }
          },
          "additionalProperties": false
        }
        """);

    private readonly IMainThreadDispatcher _dispatcher;
    private readonly Func<ModRuntimeConfig> _configProvider;

    public string Name => "sub_get_hulls";
    public string Description => "Inspect submarine hulls: bounds/center, volume, ballast ratio, multi-hull logical rooms, gap adjacency, and inferred room functions.";
    public JsonElement InputSchema => Schema;

    public SubGetHullsTool(IMainThreadDispatcher dispatcher, Func<ModRuntimeConfig> configProvider)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _configProvider = configProvider ?? throw new ArgumentNullException(nameof(configProvider));
    }

    public async Task<McpToolCallResult> ExecuteAsync(JsonElement? arguments, CancellationToken cancellationToken)
    {
        if (!JsonArgHelper.TryGetObject(arguments, out var argsObj, out var err) ||
            !JsonArgHelper.ValidateAllowedProperties(argsObj, AllowedArgs, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "includeEquipmentSummary", true, out var includeEquipmentSummary, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "includeAdjacency", true, out var includeAdjacency, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "includeLogicalRooms", true, out var includeLogicalRooms, out err) ||
            !JsonArgHelper.TryGetString(argsObj, "roomNameFilter", out var roomNameFilter, out err) ||
            !JsonArgHelper.TryGetCoordinateSpace(argsObj, out var coordinateSpace, out err))
        {
            return McpToolCallResult.Error(err ?? "Invalid arguments.");
        }

        var normalizedFilter = string.IsNullOrWhiteSpace(roomNameFilter) ? null : roomNameFilter.Trim();

        // Main thread: single-pass snapshot capture respecting requested feature flags
        var (snapshot, error) = await _dispatcher.InvokeAsync(
            () => CaptureSnapshotOnMainThread(includeEquipmentSummary, includeAdjacency, coordinateSpace),
            cancellationToken).ConfigureAwait(false);

        if (error is not null || snapshot is null)
        {
            return McpToolCallResult.Error(error ?? "No submarine is loaded.");
        }

        // Background thread: function inference, logical rooms, filtering, and JSON serialization
        var response = BuildResponseOffThread(snapshot, includeEquipmentSummary, includeAdjacency, includeLogicalRooms, normalizedFilter);
        return McpToolCallResult.Json(response);
    }

    private (HullCaptureSnapshot? Snapshot, string? Error) CaptureSnapshotOnMainThread(
        bool includeEquipmentSummary,
        bool includeAdjacency,
        string coordinateSpace)
    {
        var mapper = CoordinateMapperExtensions.FromConfig(_configProvider(), coordinateSpace);
        if (!SubEditorContext.TryGetActiveSubmarine(out var sub, out _, out var error) || sub is null)
        {
            return (null, error ?? "No submarine is loaded.");
        }

        var needGaps = includeAdjacency || includeEquipmentSummary;
        var buckets = SubEditorContext.CollectSubmarineBuckets(
            sub,
            collectHulls: true,
            collectGaps: needGaps,
            collectItems: includeEquipmentSummary,
            sortById: false);

        buckets.Hulls.Sort(static (a, b) => a.ID.CompareTo(b.ID));
        var (hullEntries, validHullIds) = SubEditorContext.BuildHullLookup(buckets.Hulls);

        // 1. Symmetric LinkedTo hull adjacency
        var linkedHullMap = new Dictionary<ushort, SortedSet<ushort>>(buckets.Hulls.Count);
        foreach (var hull in buckets.Hulls) linkedHullMap[hull.ID] = [];

        foreach (var hull in buckets.Hulls)
        {
            if (hull.linkedTo is null) continue;
            foreach (var target in hull.linkedTo)
            {
                if (target is Hull other && !other.Removed && other.ID != hull.ID && validHullIds.Contains(other.ID))
                {
                    linkedHullMap[hull.ID].Add(other.ID);
                    linkedHullMap[other.ID].Add(hull.ID);
                }
            }
        }

        // 2. Gap -> Hull connectivity (only when adjacency or equipment/airlock inference is enabled)
        var adjacencyByHull = new Dictionary<ushort, List<AdjacentHullDto>>(buckets.Hulls.Count);
        var hasExternalGapByHull = new HashSet<ushort>();
        var hasExternalDoorGapByHull = new HashSet<ushort>();

        if (needGaps)
        {
            foreach (var hull in buckets.Hulls) adjacencyByHull[hull.ID] = [];

            var gapsById = new Dictionary<ushort, Gap>(buckets.Gaps.Count);
            var gapToHulls = new Dictionary<ushort, HashSet<ushort>>(buckets.Gaps.Count);

            foreach (var gap in buckets.Gaps)
            {
                gapsById[gap.ID] = gap;
                var connected = new HashSet<ushort>();
                if (gap.linkedTo is not null)
                {
                    foreach (var linked in gap.linkedTo)
                    {
                        if (linked is Hull h && !h.Removed && validHullIds.Contains(h.ID))
                        {
                            connected.Add(h.ID);
                        }
                    }
                }
                gapToHulls[gap.ID] = connected;
            }

            foreach (var hull in buckets.Hulls)
            {
                if (hull.ConnectedGaps is null) continue;
                foreach (var gap in hull.ConnectedGaps)
                {
                    if (gap is null || gap.Removed) continue;
                    gapsById.TryAdd(gap.ID, gap);
                    if (!gapToHulls.TryGetValue(gap.ID, out var set))
                    {
                        set = [];
                        gapToHulls[gap.ID] = set;
                    }
                    set.Add(hull.ID);
                }
            }

            foreach (var (gapId, connectedHullIds) in gapToHulls)
            {
                if (!gapsById.TryGetValue(gapId, out var gap)) continue;
                var hasDoor = gap.ConnectedDoor is not null;
                ushort? doorItemId = gap.ConnectedDoor?.Item is { Removed: false } doorItem ? doorItem.ID : null;

                if (connectedHullIds.Count == 1 && !gap.IsRoomToRoom)
                {
                    var singleHullId = connectedHullIds.First();
                    hasExternalGapByHull.Add(singleHullId);
                    if (hasDoor) hasExternalDoorGapByHull.Add(singleHullId);
                }
                else if (includeAdjacency && connectedHullIds.Count >= 2)
                {
                    var ordered = connectedHullIds.ToArray();
                    Array.Sort(ordered);
                    for (var i = 0; i < ordered.Length; i++)
                    {
                        for (var j = i + 1; j < ordered.Length; j++)
                        {
                            var h1 = ordered[i];
                            var h2 = ordered[j];
                            adjacencyByHull[h1].Add(new AdjacentHullDto(h2, gap.ID, gap.IsHorizontal, hasDoor ? true : null, doorItemId));
                            adjacencyByHull[h2].Add(new AdjacentHullDto(h1, gap.ID, gap.IsHorizontal, hasDoor ? true : null, doorItemId));
                        }
                    }
                }
            }
        }

        // 3. Assign non-wire items to hulls (only when includeEquipmentSummary is true)
        var itemCountByHull = new Dictionary<ushort, int>(buckets.Hulls.Count);
        var equipmentByHull = new Dictionary<ushort, List<HullEquipmentInput>>(buckets.Hulls.Count);
        if (includeEquipmentSummary)
        {
            foreach (var hull in buckets.Hulls)
            {
                itemCountByHull[hull.ID] = 0;
                equipmentByHull[hull.ID] = [];
            }

            for (var i = 0; i < buckets.Items.Count; i++)
            {
                var item = buckets.Items[i];
                if (SubEditorContext.IsWireItem(item)) continue;

                var hullId = SubEditorContext.ResolveItemHullId(item, hullEntries, validHullIds);
                if (!hullId.HasValue || !itemCountByHull.ContainsKey(hullId.Value)) continue;

                itemCountByHull[hullId.Value]++;
                if (item.IsContained) continue;

                equipmentByHull[hullId.Value].Add(new HullEquipmentInput(
                    Id: item.ID,
                    Name: item.Name ?? string.Empty,
                    PrefabId: item.Prefab?.Identifier.Value ?? string.Empty,
                    Tags: SubEditorContext.GetItemTags(item),
                    Components: SubEditorContext.GetComponentTypeNames(item),
                    IsBallastPump: IsBallastConfiguredPump(item)));
            }
        }

        var rawHulls = new List<RawHullData>(buckets.Hulls.Count);
        foreach (var hull in buckets.Hulls)
        {
            var roomName = hull.RoomName ?? string.Empty;
            var displayName = !string.IsNullOrWhiteSpace(hull.DisplayName?.Value)
                ? hull.DisplayName!.Value
                : (!string.IsNullOrWhiteSpace(roomName) ? roomName : $"Hull {hull.ID}");
            var rect = mapper.FromNativeRect(hull.Rect);
            var bounds = BaroGeometry.FromBaroRect(rect);
            var center = BaroGeometry.CenterFromBaroRect(rect);

            rawHulls.Add(new RawHullData(
                Id: hull.ID,
                RoomName: roomName,
                DisplayName: displayName,
                Bounds: bounds,
                Center: center,
                Volume: hull.Volume,
                IsWetRoom: hull.IsWetRoom,
                IsAirlock: hull.IsAirlock,
                AvoidStaying: hull.AvoidStaying,
                LinkedHullIds: linkedHullMap[hull.ID].Count > 0 ? linkedHullMap[hull.ID].ToArray() : Array.Empty<ushort>(),
                AdjacentHulls: includeAdjacency ? adjacencyByHull[hull.ID] : null,
                HasExternalGap: hasExternalGapByHull.Contains(hull.ID),
                HasExternalDoorGap: hasExternalDoorGapByHull.Contains(hull.ID),
                ItemCount: includeEquipmentSummary ? itemCountByHull[hull.ID] : (int?)null,
                EquipmentInputs: includeEquipmentSummary ? equipmentByHull[hull.ID] : Array.Empty<HullEquipmentInput>()));
        }

        return (new HullCaptureSnapshot(
            EffectiveSpace: mapper.EffectiveSpace,
            SubmarineName: sub.Info?.Name ?? string.Empty,
            Hulls: rawHulls), null);
    }

    private static SubGetHullsResponse BuildResponseOffThread(
        HullCaptureSnapshot snapshot,
        bool includeEquipmentSummary,
        bool includeAdjacency,
        bool includeLogicalRooms,
        string? roomNameFilter)
    {
        var totalVolume = 0f;
        var ballastVolume = 0f;
        var allHullRecords = new List<(HullDto Dto, LogicalRoomInput RoomInput)>(snapshot.Hulls.Count);

        foreach (var h in snapshot.Hulls)
        {
            if (includeAdjacency && h.AdjacentHulls is { Count: > 1 })
            {
                h.AdjacentHulls.Sort(static (a, b) =>
                {
                    var cmp = a.HullId.CompareTo(b.HullId);
                    return cmp != 0 ? cmp : a.GapId.CompareTo(b.GapId);
                });
            }

            HullFunctionInferenceResult? inference = null;
            bool isBallast;
            if (includeEquipmentSummary)
            {
                inference = HullLayoutAnalyzer.InferFunctionsAndEquipment(
                    h.RoomName,
                    h.IsWetRoom,
                    h.IsAirlock,
                    h.HasExternalDoorGap,
                    h.EquipmentInputs,
                    includeEquipmentComponents: false);
                isBallast = inference.InferredFunctions.Contains("ballast", StringComparer.Ordinal);
            }
            else
            {
                isBallast = h.IsWetRoom || h.RoomName.Contains("ballast", StringComparison.OrdinalIgnoreCase);
            }

            totalVolume += h.Volume;
            if (isBallast) ballastVolume += h.Volume;

            var dto = new HullDto(
                Id: h.Id,
                RoomName: string.IsNullOrEmpty(h.RoomName) ? null : h.RoomName,
                DisplayName: string.Equals(h.DisplayName, h.RoomName, StringComparison.Ordinal) ? null : h.DisplayName,
                Bounds: h.Bounds,
                Center: h.Center,
                Volume: h.Volume,
                IsWetRoom: h.IsWetRoom ? true : null,
                IsAirlock: h.IsAirlock ? true : null,
                AvoidStaying: h.AvoidStaying ? true : null,
                LinkedHullIds: h.LinkedHullIds.Length > 0 ? h.LinkedHullIds : null,
                AdjacentHulls: includeAdjacency && h.AdjacentHulls is { Count: > 0 } ? h.AdjacentHulls : null,
                HasExternalGap: h.HasExternalGap ? true : null,
                InferredFunctions: includeEquipmentSummary && inference!.InferredFunctions.Count > 0 ? inference.InferredFunctions : null,
                ItemCount: h.ItemCount,
                KeyEquipment: includeEquipmentSummary && inference!.KeyEquipment.Count > 0 ? inference.KeyEquipment : null);

            var roomInput = new LogicalRoomInput(
                Id: h.Id,
                RoomName: h.RoomName,
                DisplayName: h.DisplayName,
                Volume: h.Volume,
                Bounds: h.Bounds,
                LinkedHullIds: h.LinkedHullIds,
                InferredFunctions: inference?.InferredFunctions ?? Array.Empty<string>());

            allHullRecords.Add((dto, roomInput));
        }

        List<HullDto> returnedHulls;
        HashSet<ushort>? matchedHullIdSet = null;
        if (roomNameFilter is not null)
        {
            returnedHulls = [];
            matchedHullIdSet = [];
            foreach (var (dto, ri) in allHullRecords)
            {
                if (ri.RoomName.Contains(roomNameFilter, StringComparison.OrdinalIgnoreCase) ||
                    ri.DisplayName.Contains(roomNameFilter, StringComparison.OrdinalIgnoreCase))
                {
                    returnedHulls.Add(dto);
                    matchedHullIdSet.Add(dto.Id);
                }
            }
        }
        else
        {
            returnedHulls = allHullRecords.Select(r => r.Dto).ToList();
        }

        IReadOnlyList<LogicalRoomDto>? logicalRooms = null;
        if (includeLogicalRooms)
        {
            // Only emit composite (>1 hull) logical rooms to eliminate 1-to-1 duplication of standalone hulls
            var compositeRooms = HullLayoutAnalyzer.BuildLogicalRooms(
                allHullRecords.Select(r => r.RoomInput).ToList(),
                onlyMultiHull: true);
            if (matchedHullIdSet is not null)
            {
                compositeRooms = compositeRooms
                    .Where(r => r.HullIds.Any(id => matchedHullIdSet.Contains(id)))
                    .ToArray();
            }
            if (compositeRooms.Count > 0)
            {
                logicalRooms = compositeRooms;
            }
        }

        var ballastRatio = totalVolume > 0f ? Math.Round(ballastVolume / totalVolume, 4) : 0.0;

        return new SubGetHullsResponse(
            CoordinateSpace: snapshot.EffectiveSpace,
            SubmarineName: snapshot.SubmarineName,
            TotalHullCount: snapshot.Hulls.Count,
            MatchedHullCount: returnedHulls.Count,
            TotalVolume: totalVolume,
            BallastVolume: ballastVolume,
            BallastVolumeRatio: ballastRatio,
            Hulls: returnedHulls,
            LogicalRooms: logicalRooms);
    }

    private static bool IsBallastConfiguredPump(Item item)
    {
        var comps = item.Components;
        if (comps is null) return false;

        bool hasPump = false;
        ConnectionPanel? panel = null;
        for (var i = 0; i < comps.Count; i++)
        {
            if (comps[i] is Pump) hasPump = true;
            else if (comps[i] is ConnectionPanel p) panel = p;
        }

        if (!hasPump || panel?.Connections is null) return false;

        foreach (var conn in panel.Connections)
        {
            if (string.Equals(conn.Name, "set_targetlevel", StringComparison.OrdinalIgnoreCase) &&
                conn.Wires is not null)
            {
                foreach (var w in conn.Wires)
                {
                    if (w?.Item is { Removed: false }) return true;
                }
            }
        }

        return false;
    }

    private sealed record RawHullData(
        ushort Id,
        string RoomName,
        string DisplayName,
        BoundsDto Bounds,
        Point2Dto Center,
        float Volume,
        bool IsWetRoom,
        bool IsAirlock,
        bool AvoidStaying,
        ushort[] LinkedHullIds,
        List<AdjacentHullDto>? AdjacentHulls,
        bool HasExternalGap,
        bool HasExternalDoorGap,
        int? ItemCount,
        IReadOnlyList<HullEquipmentInput> EquipmentInputs);

    private sealed record HullCaptureSnapshot(
        string EffectiveSpace,
        string SubmarineName,
        List<RawHullData> Hulls);

    private sealed record SubGetHullsResponse(
        [property: JsonPropertyName("coordinateSpace")] string CoordinateSpace,
        [property: JsonPropertyName("submarineName")] string SubmarineName,
        [property: JsonPropertyName("totalHullCount")] int TotalHullCount,
        [property: JsonPropertyName("matchedHullCount")] int MatchedHullCount,
        [property: JsonPropertyName("totalVolume")] float TotalVolume,
        [property: JsonPropertyName("ballastVolume")] float BallastVolume,
        [property: JsonPropertyName("ballastVolumeRatio")] double BallastVolumeRatio,
        [property: JsonPropertyName("hulls")] IReadOnlyList<HullDto> Hulls,
        [property: JsonPropertyName("logicalRooms")] IReadOnlyList<LogicalRoomDto>? LogicalRooms);

    private sealed record AdjacentHullDto(
        [property: JsonPropertyName("hullId")] ushort HullId,
        [property: JsonPropertyName("gapId")] ushort GapId,
        [property: JsonPropertyName("isHorizontal")] bool IsHorizontal,
        [property: JsonPropertyName("hasDoor")] bool? HasDoor,
        [property: JsonPropertyName("doorItemId")] ushort? DoorItemId);

    private sealed record HullDto(
        [property: JsonPropertyName("id")] ushort Id,
        [property: JsonPropertyName("roomName")] string? RoomName,
        [property: JsonPropertyName("displayName")] string? DisplayName,
        [property: JsonPropertyName("bounds")] BoundsDto Bounds,
        [property: JsonPropertyName("center")] Point2Dto Center,
        [property: JsonPropertyName("volume")] float Volume,
        [property: JsonPropertyName("isWetRoom")] bool? IsWetRoom,
        [property: JsonPropertyName("isAirlock")] bool? IsAirlock,
        [property: JsonPropertyName("avoidStaying")] bool? AvoidStaying,
        [property: JsonPropertyName("linkedHullIds")] IReadOnlyList<ushort>? LinkedHullIds,
        [property: JsonPropertyName("adjacentHulls")] IReadOnlyList<AdjacentHullDto>? AdjacentHulls,
        [property: JsonPropertyName("hasExternalGap")] bool? HasExternalGap,
        [property: JsonPropertyName("inferredFunctions")] IReadOnlyList<string>? InferredFunctions,
        [property: JsonPropertyName("itemCount")] int? ItemCount,
        [property: JsonPropertyName("keyEquipment")] IReadOnlyList<KeyEquipmentDto>? KeyEquipment);
}
