using System.Text.Json.Serialization;

namespace BarotraumaMcp.Core.Submarine;

public sealed record WiringPinDto(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("displayName")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? DisplayName,
    [property: JsonPropertyName("isPower")] bool IsPower,
    [property: JsonPropertyName("isOutput")] bool IsOutput,
    [property: JsonPropertyName("wireCount")] int WireCount,
    [property: JsonPropertyName("maxWires")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? MaxWires);

public sealed record CircuitBoxSummaryDto(
    [property: JsonPropertyName("componentCount")] int ComponentCount,
    [property: JsonPropertyName("wireCount")] int WireCount);

public sealed record WiringNodeInput(
    ushort ItemId,
    string Name,
    string PrefabId,
    ushort? HullId,
    Point2Dto Position,
    IReadOnlyList<string> Tags,
    bool IsCircuitBox,
    CircuitBoxSummaryDto? CircuitBoxSummary,
    bool PanelLocked,
    IReadOnlyList<WiringPinDto> Pins,
    string? LogicHint);

public sealed record WiringNodeDto(
    [property: JsonPropertyName("itemId")] ushort ItemId,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("prefabId")] string PrefabId,
    [property: JsonPropertyName("hullId")] ushort? HullId,
    [property: JsonPropertyName("position")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    Point2Dto? Position,
    [property: JsonPropertyName("tags")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<string>? Tags,
    [property: JsonPropertyName("isCircuitBox")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    bool? IsCircuitBox,
    [property: JsonPropertyName("circuitBoxSummary")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    CircuitBoxSummaryDto? CircuitBoxSummary,
    [property: JsonPropertyName("panelLocked")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    bool? PanelLocked,
    [property: JsonPropertyName("logicHint")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? LogicHint,
    [property: JsonPropertyName("pins")] IReadOnlyList<WiringPinDto> Pins);

public sealed record WiringEdgeInput(
    ushort WireItemId,
    string WirePrefabId,
    bool HiddenInGame,
    bool IsPower,
    ushort EndAItemId,
    string EndAPin,
    bool EndAIsOutput,
    ushort EndBItemId,
    string EndBPin,
    bool EndBIsOutput,
    IReadOnlyList<Point2Dto>? WireNodes);

public sealed record WiringEdgeDto(
    [property: JsonPropertyName("wireItemId")] ushort WireItemId,
    [property: JsonPropertyName("wirePrefabId")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? WirePrefabId,
    [property: JsonPropertyName("hiddenInGame")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    bool? HiddenInGame,
    [property: JsonPropertyName("isPower")] bool IsPower,
    [property: JsonPropertyName("fromItemId")] ushort FromItemId,
    [property: JsonPropertyName("fromPin")] string FromPin,
    [property: JsonPropertyName("toItemId")] ushort ToItemId,
    [property: JsonPropertyName("toPin")] string ToPin,
    [property: JsonPropertyName("nodes")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<Point2Dto>? Nodes);

public sealed record DanglingWireInput(
    ushort WireItemId,
    string WirePrefabId,
    ushort? ConnectedItemId,
    string? ConnectedPin,
    bool? ConnectedPinIsPower,
    string Reason);

public sealed record DanglingWireDto(
    [property: JsonPropertyName("wireItemId")] ushort WireItemId,
    [property: JsonPropertyName("wirePrefabId")] string WirePrefabId,
    [property: JsonPropertyName("connectedItemId")] ushort? ConnectedItemId,
    [property: JsonPropertyName("connectedPin")] string? ConnectedPin,
    [property: JsonPropertyName("reason")] string Reason);

public sealed record WifiItemInput(
    int Channel,
    ushort ItemId,
    string Name,
    ushort? HullId,
    string TeamId,
    float Range,
    bool LinkToChat,
    bool HasSignalIn,
    bool HasSignalOut);

public sealed record WifiChannelItemDto(
    [property: JsonPropertyName("itemId")] ushort ItemId,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("hullId")] ushort? HullId,
    [property: JsonPropertyName("teamId")] string TeamId,
    [property: JsonPropertyName("range")] float Range,
    [property: JsonPropertyName("linkToChat")] bool LinkToChat,
    [property: JsonPropertyName("hasSignalIn")] bool HasSignalIn,
    [property: JsonPropertyName("hasSignalOut")] bool HasSignalOut);

public sealed record WifiChannelGroupDto(
    [property: JsonPropertyName("channel")] int Channel,
    [property: JsonPropertyName("items")] IReadOnlyList<WifiChannelItemDto> Items);

public sealed record WiringGraphStatsDto(
    [property: JsonPropertyName("totalPanelsOnSub")] int TotalPanelsOnSub,
    [property: JsonPropertyName("totalMatchedEdges")] int TotalMatchedEdges,
    [property: JsonPropertyName("returnedNodes")] int ReturnedNodes,
    [property: JsonPropertyName("returnedEdges")] int ReturnedEdges,
    [property: JsonPropertyName("powerEdges")] int PowerEdges,
    [property: JsonPropertyName("signalEdges")] int SignalEdges,
    [property: JsonPropertyName("danglingWires")] int DanglingWires);

public sealed record WiringGraphQuery(
    string NetworkType = "all",
    IReadOnlySet<ushort>? HullIds = null,
    IReadOnlySet<ushort>? SeedItemIds = null,
    int Depth = 2,
    bool IncludeUnwiredPanels = false,
    bool IncludeAllPins = false,
    bool IncludeWifiChannels = true,
    bool IncludeWireNodes = false,
    int MaxEdges = 250,
    bool Compact = false);

public sealed record WiringGraphResult(
    [property: JsonPropertyName("networkType")] string NetworkType,
    [property: JsonPropertyName("truncated")] bool Truncated,
    [property: JsonPropertyName("stats")] WiringGraphStatsDto Stats,
    [property: JsonPropertyName("nodes")] IReadOnlyList<WiringNodeDto> Nodes,
    [property: JsonPropertyName("edges")] IReadOnlyList<WiringEdgeDto> Edges,
    [property: JsonPropertyName("danglingWires")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<DanglingWireDto>? DanglingWires,
    [property: JsonPropertyName("wifiChannels")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<WifiChannelGroupDto>? WifiChannels,
    [property: JsonPropertyName("coordinateSpace")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? CoordinateSpace = null);

/// <summary>
/// Pure-logic wiring topology filter: edge deduplication, direction normalization,
/// network/hull/BFS N-hop subgraph extraction, truncation, and WiFi channel grouping.
/// </summary>
public static class WiringGraphFilter
{
    public static WiringGraphResult Build(
        IReadOnlyList<WiringNodeInput> allNodes,
        IReadOnlyList<WiringEdgeInput> rawEdges,
        IReadOnlyList<DanglingWireInput> rawDanglingWires,
        IReadOnlyList<WifiItemInput> rawWifiItems,
        WiringGraphQuery query)
    {
        var networkType = NormalizeNetworkType(query.NetworkType);
        var depth = Math.Clamp(query.Depth, 1, 10);
        var maxEdges = Math.Clamp(query.MaxEdges, 1, 2000);

        var nodesById = new Dictionary<ushort, WiringNodeInput>(allNodes.Count);
        foreach (var node in allNodes)
        {
            nodesById[node.ItemId] = node;
        }

        // 1. Deduplicate wires by WireItemId and normalize direction
        var uniqueEdges = new Dictionary<ushort, WiringEdgeDto>();
        foreach (var raw in rawEdges)
        {
            if (uniqueEdges.ContainsKey(raw.WireItemId))
            {
                continue;
            }

            if (networkType == "power" && !raw.IsPower) continue;
            if (networkType == "signal" && raw.IsPower) continue;

            var normalized = NormalizeEdge(raw, query.IncludeWireNodes, query.Compact);

            // 2. Hull filter: keep edges with at least one end inside requested hullIds
            if (query.HullIds is { Count: > 0 })
            {
                var fromInHull = nodesById.TryGetValue(normalized.FromItemId, out var fromNode) &&
                                 fromNode.HullId.HasValue &&
                                 query.HullIds.Contains(fromNode.HullId.Value);
                var toInHull = nodesById.TryGetValue(normalized.ToItemId, out var toNode) &&
                               toNode.HullId.HasValue &&
                               query.HullIds.Contains(toNode.HullId.Value);

                if (!fromInHull && !toInHull)
                {
                    continue;
                }
            }

            uniqueEdges[raw.WireItemId] = normalized;
        }

        List<WiringEdgeDto> candidateEdges;
        HashSet<ushort>? bfsNodeSet = null;
        Dictionary<ushort, int>? bfsDistances = null;

        // 3. Optional BFS N-hop subgraph extraction from seedItemIds
        if (query.SeedItemIds is { Count: > 0 })
        {
            var adjacency = new Dictionary<ushort, List<WiringEdgeDto>>();
            foreach (var edge in uniqueEdges.Values)
            {
                AddAdjacency(adjacency, edge.FromItemId, edge);
                if (edge.ToItemId != edge.FromItemId)
                {
                    AddAdjacency(adjacency, edge.ToItemId, edge);
                }
            }

            bfsDistances = new Dictionary<ushort, int>();
            var queue = new Queue<ushort>();

            foreach (var seedId in query.SeedItemIds.OrderBy(id => id))
            {
                if (nodesById.ContainsKey(seedId) || adjacency.ContainsKey(seedId))
                {
                    if (bfsDistances.TryAdd(seedId, 0))
                    {
                        queue.Enqueue(seedId);
                    }
                }
            }

            var keptEdgeIds = new HashSet<ushort>();
            candidateEdges = [];

            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                var currentDist = bfsDistances[current];
                if (currentDist >= depth)
                {
                    continue;
                }

                if (!adjacency.TryGetValue(current, out var incident))
                {
                    continue;
                }

                foreach (var edge in incident)
                {
                    if (keptEdgeIds.Add(edge.WireItemId))
                    {
                        candidateEdges.Add(edge);
                    }

                    var neighbor = edge.FromItemId == current ? edge.ToItemId : edge.FromItemId;
                    if (bfsDistances.TryAdd(neighbor, currentDist + 1))
                    {
                        queue.Enqueue(neighbor);
                    }
                }
            }

            bfsNodeSet = new HashSet<ushort>(bfsDistances.Keys);

            // Order by closest hop distance first, then WireItemId ascending so truncation keeps inner hops
            candidateEdges.Sort((a, b) =>
            {
                var distA = Math.Min(
                    bfsDistances.GetValueOrDefault(a.FromItemId, int.MaxValue),
                    bfsDistances.GetValueOrDefault(a.ToItemId, int.MaxValue));
                var distB = Math.Min(
                    bfsDistances.GetValueOrDefault(b.FromItemId, int.MaxValue),
                    bfsDistances.GetValueOrDefault(b.ToItemId, int.MaxValue));

                var cmp = distA.CompareTo(distB);
                return cmp != 0 ? cmp : a.WireItemId.CompareTo(b.WireItemId);
            });
        }
        else
        {
            candidateEdges = uniqueEdges.Values.OrderBy(e => e.WireItemId).ToList();
        }

        // 4. Truncation by maxEdges
        var totalMatchedEdges = candidateEdges.Count;
        var truncated = totalMatchedEdges > maxEdges;
        var returnedEdges = truncated ? candidateEdges.Take(maxEdges).ToList() : candidateEdges;

        // 5. Determine returned nodes
        var includedNodeIds = new HashSet<ushort>();
        foreach (var edge in returnedEdges)
        {
            includedNodeIds.Add(edge.FromItemId);
            includedNodeIds.Add(edge.ToItemId);
        }

        if (query.SeedItemIds is { Count: > 0 } && bfsNodeSet is not null)
        {
            // Always keep valid requested seed items even if they have zero edges
            foreach (var seedId in query.SeedItemIds)
            {
                if (nodesById.ContainsKey(seedId))
                {
                    includedNodeIds.Add(seedId);
                }
            }
        }
        else if (query.IncludeUnwiredPanels)
        {
            foreach (var node in allNodes)
            {
                if (query.HullIds is { Count: > 0 } &&
                    (!node.HullId.HasValue || !query.HullIds.Contains(node.HullId.Value)))
                {
                    continue;
                }

                if (networkType == "power" && !node.Pins.Any(p => p.IsPower)) continue;
                if (networkType == "signal" && !node.Pins.Any(p => !p.IsPower)) continue;

                includedNodeIds.Add(node.ItemId);
            }
        }

        var returnedNodes = new List<WiringNodeDto>(includedNodeIds.Count);
        foreach (var nodeId in includedNodeIds.OrderBy(id => id))
        {
            if (!nodesById.TryGetValue(nodeId, out var node))
            {
                continue;
            }

            var filteredPins = FilterPins(node.Pins, networkType, query.IncludeAllPins, query.Compact);
            returnedNodes.Add(new WiringNodeDto(
                ItemId: node.ItemId,
                Name: node.Name,
                PrefabId: node.PrefabId,
                HullId: node.HullId,
                Position: query.Compact ? null : node.Position,
                Tags: !query.Compact && node.Tags.Count > 0 ? node.Tags : null,
                IsCircuitBox: node.IsCircuitBox ? true : null,
                CircuitBoxSummary: node.CircuitBoxSummary,
                PanelLocked: node.PanelLocked ? true : null,
                LogicHint: node.LogicHint,
                Pins: filteredPins));
        }

        // 6. Filter dangling wires
        var seenDangling = new HashSet<ushort>();
        var danglingWires = new List<DanglingWireDto>();
        foreach (var dw in rawDanglingWires.OrderBy(d => d.WireItemId))
        {
            if (!seenDangling.Add(dw.WireItemId))
            {
                continue;
            }

            if (networkType == "power" && dw.ConnectedPinIsPower == false) continue;
            if (networkType == "signal" && dw.ConnectedPinIsPower == true) continue;

            if (query.SeedItemIds is { Count: > 0 })
            {
                if (!dw.ConnectedItemId.HasValue || !includedNodeIds.Contains(dw.ConnectedItemId.Value))
                {
                    continue;
                }
            }
            else if (query.HullIds is { Count: > 0 })
            {
                if (!dw.ConnectedItemId.HasValue ||
                    !nodesById.TryGetValue(dw.ConnectedItemId.Value, out var connectedNode) ||
                    !connectedNode.HullId.HasValue ||
                    !query.HullIds.Contains(connectedNode.HullId.Value))
                {
                    continue;
                }
            }

            danglingWires.Add(new DanglingWireDto(
                dw.WireItemId,
                dw.WirePrefabId,
                dw.ConnectedItemId,
                dw.ConnectedPin,
                dw.Reason));
        }

        // 7. Build WiFi channels
        IReadOnlyList<WifiChannelGroupDto>? wifiChannels = null;
        if (query.IncludeWifiChannels)
        {
            if (networkType == "power")
            {
                wifiChannels = Array.Empty<WifiChannelGroupDto>();
            }
            else
            {
                wifiChannels = BuildWifiChannels(rawWifiItems, query.HullIds, query.SeedItemIds, includedNodeIds);
            }
        }

        var powerEdgeCount = 0;
        var signalEdgeCount = 0;
        foreach (var edge in returnedEdges)
        {
            if (edge.IsPower) powerEdgeCount++;
            else signalEdgeCount++;
        }

        var stats = new WiringGraphStatsDto(
            TotalPanelsOnSub: allNodes.Count,
            TotalMatchedEdges: totalMatchedEdges,
            ReturnedNodes: returnedNodes.Count,
            ReturnedEdges: returnedEdges.Count,
            PowerEdges: powerEdgeCount,
            SignalEdges: signalEdgeCount,
            DanglingWires: danglingWires.Count);

        return new WiringGraphResult(
            NetworkType: networkType,
            Truncated: truncated,
            Stats: stats,
            Nodes: returnedNodes,
            Edges: returnedEdges,
            DanglingWires: danglingWires.Count > 0 ? danglingWires : null,
            WifiChannels: wifiChannels);
    }

    public static WiringEdgeDto NormalizeEdge(WiringEdgeInput raw, bool includeWireNodes, bool compact = false)
    {
        bool aFirst;
        if (raw.EndAIsOutput && !raw.EndBIsOutput)
        {
            aFirst = true;
        }
        else if (!raw.EndAIsOutput && raw.EndBIsOutput)
        {
            aFirst = false;
        }
        else
        {
            var idCmp = raw.EndAItemId.CompareTo(raw.EndBItemId);
            if (idCmp != 0)
            {
                aFirst = idCmp < 0;
            }
            else
            {
                aFirst = string.CompareOrdinal(raw.EndAPin, raw.EndBPin) <= 0;
            }
        }

        var fromItemId = aFirst ? raw.EndAItemId : raw.EndBItemId;
        var fromPin = aFirst ? raw.EndAPin : raw.EndBPin;
        var toItemId = aFirst ? raw.EndBItemId : raw.EndAItemId;
        var toPin = aFirst ? raw.EndBPin : raw.EndAPin;

        IReadOnlyList<Point2Dto>? nodes = null;
        if (includeWireNodes && raw.WireNodes is not null)
        {
            nodes = aFirst ? raw.WireNodes : raw.WireNodes.Reverse().ToArray();
        }

        return new WiringEdgeDto(
            WireItemId: raw.WireItemId,
            WirePrefabId: compact ? null : raw.WirePrefabId,
            HiddenInGame: raw.HiddenInGame ? true : null,
            IsPower: raw.IsPower,
            FromItemId: fromItemId,
            FromPin: fromPin,
            ToItemId: toItemId,
            ToPin: toPin,
            Nodes: nodes);
    }

    private static IReadOnlyList<WiringPinDto> FilterPins(
        IReadOnlyList<WiringPinDto> pins,
        string networkType,
        bool includeAllPins,
        bool compact)
    {
        var result = new List<WiringPinDto>(pins.Count);
        foreach (var pin in pins)
        {
            if (networkType == "power" && !pin.IsPower) continue;
            if (networkType == "signal" && pin.IsPower) continue;
            if (!includeAllPins && pin.WireCount <= 0) continue;
            result.Add(compact && pin.MaxWires == 5 ? pin with { MaxWires = null } : pin);
        }
        return result;
    }

    private static IReadOnlyList<WifiChannelGroupDto> BuildWifiChannels(
        IReadOnlyList<WifiItemInput> rawWifiItems,
        IReadOnlySet<ushort>? hullIds,
        IReadOnlySet<ushort>? seedItemIds,
        HashSet<ushort> includedNodeIds)
    {
        if (rawWifiItems.Count == 0)
        {
            return Array.Empty<WifiChannelGroupDto>();
        }

        var groups = rawWifiItems
            .GroupBy(w => w.Channel)
            .OrderBy(g => g.Key);

        var result = new List<WifiChannelGroupDto>();
        foreach (var group in groups)
        {
            var members = group.OrderBy(w => w.ItemId).ToList();

            if (seedItemIds is { Count: > 0 })
            {
                if (!members.Any(m => includedNodeIds.Contains(m.ItemId)))
                {
                    continue;
                }
            }
            else if (hullIds is { Count: > 0 })
            {
                if (!members.Any(m => m.HullId.HasValue && hullIds.Contains(m.HullId.Value)))
                {
                    continue;
                }
            }

            result.Add(new WifiChannelGroupDto(
                Channel: group.Key,
                Items: members.Select(m => new WifiChannelItemDto(
                    ItemId: m.ItemId,
                    Name: m.Name,
                    HullId: m.HullId,
                    TeamId: m.TeamId,
                    Range: m.Range,
                    LinkToChat: m.LinkToChat,
                    HasSignalIn: m.HasSignalIn,
                    HasSignalOut: m.HasSignalOut)).ToArray()));
        }

        return result;
    }

    private static void AddAdjacency(Dictionary<ushort, List<WiringEdgeDto>> adjacency, ushort itemId, WiringEdgeDto edge)
    {
        if (!adjacency.TryGetValue(itemId, out var list))
        {
            list = [];
            adjacency[itemId] = list;
        }
        list.Add(edge);
    }

    private static string NormalizeNetworkType(string? networkType) =>
        networkType?.ToLowerInvariant() switch
        {
            "power" => "power",
            "signal" => "signal",
            _ => "all"
        };
}
