using System.Text.Json.Serialization;

namespace BarotraumaMcp.Core.Submarine;

/// <summary>
/// Pure, engine-independent submarine diagnostic analyzer for offline testing and
/// consistent severity/summary reporting in sub_run_diagnostics.
/// </summary>
public static class SubDiagnosticsAnalyzer
{
    public const int DefaultMaxShadowLights = 25;
    public const int DefaultMaxTotalLights = 100;
    public const double DefaultMinBallastRatio = 0.07;
    public const double DefaultMaxBallastRatio = 0.30;

    public sealed record PowerNodeInfo(
        ushort ItemId,
        string Name,
        string PrefabId,
        ushort? HullId,
        bool IsPowerSource,
        bool ConsumesPower,
        float PowerConsumption,
        bool HasPowerPin,
        int PowerWireCount);

    public sealed record PowerEdgeInfo(ushort FromItemId, ushort ToItemId);

    public sealed record WireIssueInfo(
        ushort WireItemId,
        string PrefabId,
        int ConnectedEndpoints,
        ushort? ConnectedItemId,
        string? ConnectedPin);

    public sealed record HullDiagInfo(
        ushort HullId,
        string RoomName,
        float Volume,
        int ConnectedGapCount,
        bool IsBallast,
        bool HasPump,
        IReadOnlyList<ushort>? LinkedHullIds = null);

    public sealed record GapDiagInfo(
        ushort GapId,
        int LinkedHullCount,
        bool HasConnectedDoor);

    public sealed record DoorDiagInfo(
        ushort ItemId,
        string Name,
        bool HasLinkedGap);

    public sealed record LightDiagInfo(
        ushort ItemId,
        string Name,
        ushort? HullId,
        bool CountsTowardsLightLimit,
        bool CountsTowardsShadowLimit,
        bool CastShadows,
        bool IsOn);

    public sealed record Snapshot(
        string SubmarineName,
        IReadOnlyList<PowerNodeInfo> PowerNodes,
        IReadOnlyList<PowerEdgeInfo> PowerEdges,
        IReadOnlyList<WireIssueInfo> WireIssues,
        IReadOnlyList<HullDiagInfo> Hulls,
        IReadOnlyList<GapDiagInfo> Gaps,
        IReadOnlyList<DoorDiagInfo> Doors,
        IReadOnlyList<LightDiagInfo> Lights);

    public sealed record Options(
        IReadOnlySet<string>? EnabledChecks = null,
        int MaxIssuesPerCategory = 50,
        int MaxShadowLights = DefaultMaxShadowLights,
        int MaxTotalLights = DefaultMaxTotalLights,
        double MinBallastRatio = DefaultMinBallastRatio,
        double MaxBallastRatio = DefaultMaxBallastRatio);

    public sealed record DiagnosticIssue(
        [property: JsonIgnore] string Category,
        string Severity,
        string Code,
        string Message,
        ushort? EntityId = null,
        ushort? HullId = null,
        object? Details = null);

    public sealed record CategorySummary(
        string Category,
        int ErrorCount,
        int WarningCount,
        int InfoCount,
        int TotalIssues,
        bool Truncated,
        List<DiagnosticIssue> Issues);

    public sealed record Report(
        string SubmarineName,
        int TotalErrors,
        int TotalWarnings,
        int TotalInfo,
        object Metrics,
        List<CategorySummary> Categories);

    public static Report Analyze(Snapshot snapshot, Options? options = null)
    {
        options ??= new Options();
        var maxPerCat = Math.Clamp(options.MaxIssuesPerCategory, 1, 200);
        var categories = new List<CategorySummary>();

        bool IsEnabled(string cat) =>
            options.EnabledChecks is null || options.EnabledChecks.Count == 0 || options.EnabledChecks.Contains(cat);

        // 1. Power network & unpowered devices
        int unpoweredCount = 0;
        int isolatedGridCount = 0;
        if (IsEnabled("power"))
        {
            var issues = new List<DiagnosticIssue>();
            var adj = new Dictionary<ushort, List<ushort>>();
            foreach (var edge in snapshot.PowerEdges)
            {
                if (!adj.TryGetValue(edge.FromItemId, out var a)) { a = new List<ushort>(); adj[edge.FromItemId] = a; }
                if (!adj.TryGetValue(edge.ToItemId, out var b)) { b = new List<ushort>(); adj[edge.ToItemId] = b; }
                a.Add(edge.ToItemId);
                b.Add(edge.FromItemId);
            }

            var poweredSet = new HashSet<ushort>();
            var queue = new Queue<ushort>();
            foreach (var node in snapshot.PowerNodes)
            {
                if (node.IsPowerSource && poweredSet.Add(node.ItemId))
                {
                    queue.Enqueue(node.ItemId);
                }
            }

            while (queue.Count > 0)
            {
                var curr = queue.Dequeue();
                if (adj.TryGetValue(curr, out var neighbors))
                {
                    for (var i = 0; i < neighbors.Count; i++)
                    {
                        if (poweredSet.Add(neighbors[i]))
                        {
                            queue.Enqueue(neighbors[i]);
                        }
                    }
                }
            }

            var hasAnyPowerSource = snapshot.PowerNodes.Any(n => n.IsPowerSource);
            if (!hasAnyPowerSource && snapshot.PowerNodes.Any(n => n.ConsumesPower))
            {
                issues.Add(new DiagnosticIssue(
                    "power", "error", "NO_POWER_SOURCE",
                    "No power source (Reactor or PowerContainer) found on the submarine."));
            }

            foreach (var node in snapshot.PowerNodes)
            {
                if (!node.ConsumesPower || node.IsPowerSource)
                {
                    continue;
                }

                if (node.HasPowerPin && node.PowerWireCount == 0)
                {
                    unpoweredCount++;
                    issues.Add(new DiagnosticIssue(
                        "power", "warning", "UNWIRED_POWER_CONSUMER",
                        $"'{node.Name}' (#{node.ItemId}, {node.PowerConsumption:F0} kW) has no power wire connected.",
                        node.ItemId, node.HullId,
                        new { prefabId = node.PrefabId, powerConsumption = Math.Round(node.PowerConsumption, 1) }));
                }
                else if (hasAnyPowerSource && node.PowerWireCount > 0 && !poweredSet.Contains(node.ItemId))
                {
                    isolatedGridCount++;
                    issues.Add(new DiagnosticIssue(
                        "power", "warning", "ISOLATED_POWER_GRID",
                        $"'{node.Name}' (#{node.ItemId}) is wired to power but not reachable from any Reactor or PowerContainer.",
                        node.ItemId, node.HullId,
                        new { prefabId = node.PrefabId, powerConsumption = Math.Round(node.PowerConsumption, 1) }));
                }
            }

            categories.Add(BuildCategorySummary("power", issues, maxPerCat));
        }

        // 2. Orphan / dangling wires
        int orphanWireCount = 0;
        int danglingWireCount = 0;
        if (IsEnabled("wires"))
        {
            var issues = new List<DiagnosticIssue>();
            foreach (var w in snapshot.WireIssues)
            {
                if (w.ConnectedEndpoints == 0)
                {
                    orphanWireCount++;
                    issues.Add(new DiagnosticIssue(
                        "wires", "warning", "ORPHAN_WIRE",
                        $"Wire #{w.WireItemId} ({w.PrefabId}) is completely disconnected (0 endpoints).",
                        w.WireItemId));
                }
                else if (w.ConnectedEndpoints == 1)
                {
                    danglingWireCount++;
                    issues.Add(new DiagnosticIssue(
                        "wires", "warning", "DANGLING_WIRE",
                        $"Wire #{w.WireItemId} ({w.PrefabId}) is only connected on one end (item #{w.ConnectedItemId}, pin '{w.ConnectedPin}').",
                        w.WireItemId, null,
                        new { connectedItemId = w.ConnectedItemId, connectedPin = w.ConnectedPin }));
                }
            }
            categories.Add(BuildCategorySummary("wires", issues, maxPerCat));
        }

        // 3. Gaps & Doors
        if (IsEnabled("gaps"))
        {
            var issues = new List<DiagnosticIssue>();
            foreach (var d in snapshot.Doors)
            {
                if (!d.HasLinkedGap)
                {
                    issues.Add(new DiagnosticIssue(
                        "gaps", "error", "DOOR_MISSING_GAP",
                        $"Door '{d.Name}' (#{d.ItemId}) has no linked Gap.",
                        d.ItemId));
                }
            }

            foreach (var g in snapshot.Gaps)
            {
                if (g.LinkedHullCount == 0)
                {
                    issues.Add(new DiagnosticIssue(
                        "gaps", "warning", "FLOATING_GAP",
                        $"Gap #{g.GapId} is not linked to any Hull.",
                        g.GapId));
                }
            }

            foreach (var h in snapshot.Hulls)
            {
                if (h.ConnectedGapCount == 0 && snapshot.Hulls.Count > 1)
                {
                    issues.Add(new DiagnosticIssue(
                        "gaps", "warning", "ISOLATED_HULL",
                        $"Hull #{h.HullId} ('{(string.IsNullOrWhiteSpace(h.RoomName) ? "Unnamed" : h.RoomName)}') has 0 connected gaps (completely sealed).",
                        h.HullId, h.HullId));
                }
            }

            categories.Add(BuildCategorySummary("gaps", issues, maxPerCat));
        }

        // 4. Ballast ratio & pump check (evaluated at linkedTo logical-room granularity)
        var logicalRooms = GroupHullsIntoLogicalRooms(snapshot.Hulls);
        var ballastRooms = logicalRooms.Where(room => room.Any(h => h.IsBallast)).ToList();
        double totalVolume = snapshot.Hulls.Sum(h => (double)h.Volume);
        double ballastVolume = ballastRooms.Sum(room => room.Sum(h => (double)h.Volume));
        double ballastRatio = totalVolume > 0 ? ballastVolume / totalVolume : 0.0;
        if (IsEnabled("ballast"))
        {
            var issues = new List<DiagnosticIssue>();
            if (snapshot.Hulls.Count > 0 && ballastRooms.Count == 0)
            {
                issues.Add(new DiagnosticIssue(
                    "ballast", "warning", "NO_BALLAST_HULL",
                    "No ballast hull detected (no hull named 'ballast' or containing a ballast pump)."));
            }
            else if (totalVolume > 0)
            {
                if (ballastRatio < options.MinBallastRatio)
                {
                    issues.Add(new DiagnosticIssue(
                        "ballast", "warning", "LOW_BALLAST_RATIO",
                        $"Ballast volume ratio is {ballastRatio * 100:F1}% (below recommended {options.MinBallastRatio * 100:F0}%). Submarine may dive slowly or fail to submerge.",
                        Details: new { ballastRatio = Math.Round(ballastRatio, 4), ballastVolume = Math.Round(ballastVolume, 1), totalVolume = Math.Round(totalVolume, 1) }));
                }
                else if (ballastRatio > options.MaxBallastRatio)
                {
                    issues.Add(new DiagnosticIssue(
                        "ballast", "info", "HIGH_BALLAST_RATIO",
                        $"Ballast volume ratio is {ballastRatio * 100:F1}% (above typical {options.MaxBallastRatio * 100:F0}%). Check neutral ballast level.",
                        Details: new { ballastRatio = Math.Round(ballastRatio, 4), ballastVolume = Math.Round(ballastVolume, 1), totalVolume = Math.Round(totalVolume, 1) }));
                }
            }

            foreach (var room in ballastRooms)
            {
                if (room.Any(h => h.HasPump))
                {
                    continue;
                }

                var primary = room[0];
                var roomName = room.Select(h => h.RoomName).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)) ?? string.Empty;
                if (room.Count == 1)
                {
                    issues.Add(new DiagnosticIssue(
                        "ballast", "error", "BALLAST_MISSING_PUMP",
                        $"Ballast hull #{primary.HullId} ('{roomName}') has no Pump inside it.",
                        primary.HullId, primary.HullId));
                }
                else
                {
                    var hullIds = room.Select(h => h.HullId).ToArray();
                    var idList = string.Join(", ", hullIds.Select(id => $"#{id}"));
                    issues.Add(new DiagnosticIssue(
                        "ballast", "error", "BALLAST_MISSING_PUMP",
                        $"Ballast logical room '{roomName}' (linked hulls {idList}) has no Pump in any of its linked hulls.",
                        primary.HullId, primary.HullId,
                        new { hullIds, roomName }));
                }
            }

            categories.Add(BuildCategorySummary("ballast", issues, maxPerCat));
        }

        // 5. Lights & shadow-casting lights
        int totalLights = snapshot.Lights.Count(l => l.CountsTowardsLightLimit);
        int shadowLights = snapshot.Lights.Count(l => l.CountsTowardsShadowLimit);
        if (IsEnabled("lights"))
        {
            var issues = new List<DiagnosticIssue>();
            if (shadowLights > options.MaxShadowLights)
            {
                issues.Add(new DiagnosticIssue(
                    "lights", "warning", "SHADOW_LIGHT_LIMIT_EXCEEDED",
                    $"Shadow-casting light count is {shadowLights} (recommended max: {options.MaxShadowLights}). Disable CastShadows on decorative/secondary lights to improve FPS.",
                    Details: new
                    {
                        shadowLightCount = shadowLights,
                        threshold = options.MaxShadowLights,
                        sampleShadowLightIds = snapshot.Lights.Where(l => l.CountsTowardsShadowLimit).Take(20).Select(l => l.ItemId).ToArray()
                    }));
            }

            if (totalLights > options.MaxTotalLights)
            {
                issues.Add(new DiagnosticIssue(
                    "lights", "warning", "TOTAL_LIGHT_LIMIT_EXCEEDED",
                    $"Total light count is {totalLights} (recommended max: {options.MaxTotalLights}).",
                    Details: new { totalLightCount = totalLights, threshold = options.MaxTotalLights }));
            }

            categories.Add(BuildCategorySummary("lights", issues, maxPerCat));
        }

        // 6. Hulls naming
        if (IsEnabled("hulls"))
        {
            var issues = new List<DiagnosticIssue>();
            foreach (var h in snapshot.Hulls)
            {
                if (string.IsNullOrWhiteSpace(h.RoomName))
                {
                    issues.Add(new DiagnosticIssue(
                        "hulls", "info", "UNNAMED_HULL",
                        $"Hull #{h.HullId} has an empty RoomName.",
                        h.HullId, h.HullId));
                }
            }
            categories.Add(BuildCategorySummary("hulls", issues, maxPerCat));
        }

        var totalErrors = categories.Sum(c => c.ErrorCount);
        var totalWarnings = categories.Sum(c => c.WarningCount);
        var totalInfo = categories.Sum(c => c.InfoCount);

        var metrics = new
        {
            hullCount = snapshot.Hulls.Count,
            totalVolume = Math.Round(totalVolume, 1),
            ballastVolume = Math.Round(ballastVolume, 1),
            ballastRatio = Math.Round(ballastRatio, 4),
            powerNodeCount = snapshot.PowerNodes.Count,
            unpoweredDeviceCount = unpoweredCount,
            isolatedPowerGridDeviceCount = isolatedGridCount,
            orphanWireCount,
            danglingWireCount,
            totalLightCount = totalLights,
            shadowCastingLightCount = shadowLights
        };

        return new Report(snapshot.SubmarineName, totalErrors, totalWarnings, totalInfo, metrics, categories);
    }

    private static List<List<HullDiagInfo>> GroupHullsIntoLogicalRooms(IReadOnlyList<HullDiagInfo> hulls)
    {
        var rooms = new List<List<HullDiagInfo>>();
        if (hulls.Count == 0)
        {
            return rooms;
        }

        var byId = new Dictionary<ushort, HullDiagInfo>(hulls.Count);
        var adj = new Dictionary<ushort, SortedSet<ushort>>(hulls.Count);
        foreach (var h in hulls)
        {
            byId[h.HullId] = h;
            if (!adj.ContainsKey(h.HullId))
            {
                adj[h.HullId] = [];
            }
        }

        foreach (var h in hulls)
        {
            if (h.LinkedHullIds is null || h.LinkedHullIds.Count == 0)
            {
                continue;
            }

            foreach (var linkedId in h.LinkedHullIds)
            {
                if (linkedId != h.HullId && byId.ContainsKey(linkedId))
                {
                    adj[h.HullId].Add(linkedId);
                    adj[linkedId].Add(h.HullId);
                }
            }
        }

        var visited = new HashSet<ushort>();
        var queue = new Queue<ushort>();

        foreach (var start in hulls.OrderBy(h => h.HullId))
        {
            if (!visited.Add(start.HullId))
            {
                continue;
            }

            var component = new List<HullDiagInfo>();
            queue.Enqueue(start.HullId);

            while (queue.Count > 0)
            {
                var currId = queue.Dequeue();
                component.Add(byId[currId]);

                if (adj.TryGetValue(currId, out var neighbors))
                {
                    foreach (var nextId in neighbors)
                    {
                        if (visited.Add(nextId))
                        {
                            queue.Enqueue(nextId);
                        }
                    }
                }
            }

            component.Sort((a, b) => a.HullId.CompareTo(b.HullId));
            rooms.Add(component);
        }

        return rooms;
    }

    private static CategorySummary BuildCategorySummary(
        string category,
        List<DiagnosticIssue> issues,
        int maxPerCat)
    {
        var errors = issues.Count(i => i.Severity == "error");
        var warnings = issues.Count(i => i.Severity == "warning");
        var infos = issues.Count(i => i.Severity == "info");
        var truncated = issues.Count > maxPerCat;
        var sliced = truncated ? issues.GetRange(0, maxPerCat) : issues;
        return new CategorySummary(category, errors, warnings, infos, issues.Count, truncated, sliced);
    }
}
