using System.Text.Json.Serialization;

namespace BarotraumaMcp.Core.Submarine;

public sealed record HullEquipmentInput(
    ushort Id,
    string Name,
    string PrefabId,
    IReadOnlyList<string> Tags,
    IReadOnlyList<string> Components,
    bool IsBallastPump);

public sealed record KeyEquipmentDto(
    [property: JsonPropertyName("id")] ushort Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("prefabId")] string PrefabId,
    [property: JsonPropertyName("components")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<string>? Components = null);

public sealed record HullFunctionInferenceResult(
    IReadOnlyList<string> InferredFunctions,
    IReadOnlyList<KeyEquipmentDto> KeyEquipment);

public sealed record LogicalRoomInput(
    ushort Id,
    string RoomName,
    string DisplayName,
    float Volume,
    BoundsDto Bounds,
    IReadOnlyList<ushort> LinkedHullIds,
    IReadOnlyList<string> InferredFunctions);

public sealed record LogicalRoomDto(
    [property: JsonPropertyName("primaryHullId")] ushort PrimaryHullId,
    [property: JsonPropertyName("hullIds")] IReadOnlyList<ushort> HullIds,
    [property: JsonPropertyName("roomName")] string RoomName,
    [property: JsonPropertyName("displayName")] string DisplayName,
    [property: JsonPropertyName("totalVolume")] float TotalVolume,
    [property: JsonPropertyName("mergedBounds")] BoundsDto MergedBounds,
    [property: JsonPropertyName("inferredFunctions")] IReadOnlyList<string> InferredFunctions);

/// <summary>
/// Pure-logic hull function inference and LinkedTo logical room aggregation.
/// </summary>
public static class HullLayoutAnalyzer
{
    public static HullFunctionInferenceResult InferFunctionsAndEquipment(
        string? roomName,
        bool isWetRoom,
        bool isAirlock,
        bool hasExternalDoorGap,
        IReadOnlyList<HullEquipmentInput> items,
        bool includeEquipmentComponents = true)
    {
        var functions = new SortedSet<string>(StringComparer.Ordinal);
        var keyEquipment = new List<KeyEquipmentDto>();

        var rn = roomName ?? string.Empty;

        if (isWetRoom || rn.Contains("ballast", StringComparison.OrdinalIgnoreCase))
        {
            functions.Add("ballast");
        }

        if (isAirlock || hasExternalDoorGap)
        {
            functions.Add("airlock");
        }

        if (rn.Contains("medbay", StringComparison.OrdinalIgnoreCase) ||
            rn.Contains("medical", StringComparison.OrdinalIgnoreCase))
        {
            functions.Add("medical");
        }

        if (rn.Contains("cargo", StringComparison.OrdinalIgnoreCase))
        {
            functions.Add("cargo");
        }

        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var isKey = false;
            var prefabId = item.PrefabId;
            var name = item.Name;

            if (HasAnyComponent(item.Components, "Reactor", "ReactorBase"))
            {
                functions.Add("reactor");
                isKey = true;
            }

            if (HasAnyComponent(item.Components, "Steering", "Sonar"))
            {
                functions.Add("command");
                isKey = true;
            }

            if (HasAnyComponent(item.Components, "Pump"))
            {
                if (item.IsBallastPump ||
                    HasTagContaining(item.Tags, "ballast") ||
                    prefabId.Contains("ballast", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("ballast", StringComparison.OrdinalIgnoreCase))
                {
                    functions.Add("ballast");
                }
                isKey = true;
            }

            if (HasAnyComponent(item.Components, "Engine"))
            {
                functions.Add("engine");
                isKey = true;
            }

            if (HasAnyComponent(item.Components, "Turret") ||
                prefabId.Contains("periscope", StringComparison.OrdinalIgnoreCase) ||
                HasTagContaining(item.Tags, "periscope") ||
                prefabId.EndsWith("loader", StringComparison.OrdinalIgnoreCase) ||
                HasTagContaining(item.Tags, "turretammosource"))
            {
                functions.Add("gunnery");
                isKey = true;
            }

            if (HasAnyComponent(item.Components, "PowerTransfer", "PowerContainer", "PowerDistributor"))
            {
                functions.Add("electrical");
                isKey = true;
            }

            if (HasAnyComponent(item.Components, "OxygenGenerator"))
            {
                functions.Add("oxygen");
                isKey = true;
            }

            if (HasAnyComponent(item.Components, "Fabricator", "Deconstructor"))
            {
                if (prefabId.Contains("med", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("medical", StringComparison.OrdinalIgnoreCase))
                {
                    functions.Add("medical");
                }
                else
                {
                    functions.Add("fabrication");
                }
                isKey = true;
            }

            if (HasTagContaining(item.Tags, "medcab") ||
                (HasTagContaining(item.Tags, "medical") && HasAnyComponent(item.Components, "ItemContainer")))
            {
                functions.Add("medical");
                isKey = true;
            }

            if (HasAnyComponent(item.Components, "DockingPort"))
            {
                functions.Add("docking");
                isKey = true;
            }

            if (prefabId.Contains("cargo", StringComparison.OrdinalIgnoreCase) ||
                prefabId.Contains("crateshelf", StringComparison.OrdinalIgnoreCase) ||
                prefabId.Contains("unitloaddevice", StringComparison.OrdinalIgnoreCase) ||
                HasTagContaining(item.Tags, "cargo") ||
                HasTagContaining(item.Tags, "crateshelf"))
            {
                functions.Add("cargo");
                isKey = true;
            }

            // Additional notable equipment useful for submarine comprehension
            if (!isKey && (
                HasAnyComponent(item.Components, "MiniMap", "ElectricalDischarger", "CircuitBox") ||
                prefabId.Contains("divingsuitlocker", StringComparison.OrdinalIgnoreCase) ||
                prefabId.Contains("oxygentankshelf", StringComparison.OrdinalIgnoreCase) ||
                prefabId.Contains("depthchargeloader", StringComparison.OrdinalIgnoreCase) ||
                prefabId.Contains("depthchargetube", StringComparison.OrdinalIgnoreCase)))
            {
                isKey = true;
            }

            if (isKey)
            {
                keyEquipment.Add(new KeyEquipmentDto(
                    item.Id,
                    item.Name,
                    item.PrefabId,
                    includeEquipmentComponents ? item.Components : null));
            }
        }

        keyEquipment.Sort((a, b) => a.Id.CompareTo(b.Id));
        return new HullFunctionInferenceResult(functions.ToArray(), keyEquipment);
    }

    /// <summary>
    /// Aggregates hulls connected via LinkedTo (undirected connected components) into logical rooms.
    /// </summary>
    public static IReadOnlyList<LogicalRoomDto> BuildLogicalRooms(
        IReadOnlyList<LogicalRoomInput> hulls,
        bool onlyMultiHull = false)
    {
        if (hulls.Count == 0)
        {
            return Array.Empty<LogicalRoomDto>();
        }

        var byId = new Dictionary<ushort, LogicalRoomInput>(hulls.Count);
        var adjacency = new Dictionary<ushort, HashSet<ushort>>(hulls.Count);

        foreach (var hull in hulls)
        {
            byId[hull.Id] = hull;
            adjacency[hull.Id] = [];
        }

        foreach (var hull in hulls)
        {
            foreach (var linkedId in hull.LinkedHullIds)
            {
                if (linkedId != hull.Id && byId.ContainsKey(linkedId))
                {
                    adjacency[hull.Id].Add(linkedId);
                    adjacency[linkedId].Add(hull.Id);
                }
            }
        }

        var visited = new HashSet<ushort>();
        var rooms = new List<LogicalRoomDto>();
        var sortedIds = byId.Keys.OrderBy(id => id).ToArray();

        foreach (var startId in sortedIds)
        {
            if (!visited.Add(startId))
            {
                continue;
            }

            var componentIds = new List<ushort>();
            var queue = new Queue<ushort>();
            queue.Enqueue(startId);

            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                componentIds.Add(current);
                foreach (var next in adjacency[current])
                {
                    if (visited.Add(next))
                    {
                        queue.Enqueue(next);
                    }
                }
            }

            componentIds.Sort();

            if (onlyMultiHull && componentIds.Count <= 1)
            {
                continue;
            }

            var boundsList = new List<BoundsDto>(componentIds.Count);
            LogicalRoomInput? primary = null;
            var totalVolume = 0f;
            var mergedFunctions = new SortedSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < componentIds.Count; i++)
            {
                var m = byId[componentIds[i]];
                if (primary is null && (!string.IsNullOrWhiteSpace(m.RoomName) || !string.IsNullOrWhiteSpace(m.DisplayName)))
                {
                    primary = m;
                }
                totalVolume += m.Volume;
                boundsList.Add(m.Bounds);
                for (var f = 0; f < m.InferredFunctions.Count; f++)
                {
                    mergedFunctions.Add(m.InferredFunctions[f]);
                }
            }
            primary ??= byId[componentIds[0]];

            var mergedBounds = BaroGeometry.MergeBounds(boundsList);
            var displayName = !string.IsNullOrWhiteSpace(primary.DisplayName)
                ? primary.DisplayName
                : (!string.IsNullOrWhiteSpace(primary.RoomName) ? primary.RoomName : $"Hull {primary.Id}");

            rooms.Add(new LogicalRoomDto(
                PrimaryHullId: primary.Id,
                HullIds: componentIds,
                RoomName: primary.RoomName,
                DisplayName: displayName,
                TotalVolume: totalVolume,
                MergedBounds: mergedBounds,
                InferredFunctions: mergedFunctions.ToArray()));
        }

        rooms.Sort((a, b) => a.PrimaryHullId.CompareTo(b.PrimaryHullId));
        return rooms;
    }

    private static bool HasAnyComponent(IReadOnlyList<string> components, string n0)
    {
        for (var i = 0; i < components.Count; i++)
        {
            if (string.Equals(components[i], n0, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasAnyComponent(IReadOnlyList<string> components, string n0, string n1)
    {
        for (var i = 0; i < components.Count; i++)
        {
            var c = components[i];
            if (string.Equals(c, n0, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(c, n1, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasAnyComponent(IReadOnlyList<string> components, string n0, string n1, string n2)
    {
        for (var i = 0; i < components.Count; i++)
        {
            var c = components[i];
            if (string.Equals(c, n0, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(c, n1, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(c, n2, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasTagContaining(IReadOnlyList<string> tags, string fragment)
    {
        for (var i = 0; i < tags.Count; i++)
        {
            if (tags[i].Contains(fragment, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }
}
