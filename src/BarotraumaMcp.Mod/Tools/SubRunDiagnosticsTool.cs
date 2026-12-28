using System.Text.Json;
using Barotrauma;
using Barotrauma.Items.Components;
using BarotraumaMcp.Core.Dispatch;
using BarotraumaMcp.Core.Protocol;
using BarotraumaMcp.Core.Submarine;
using BarotraumaMcp.Core.Tools;
using BarotraumaMcp.Mod.Editor;

namespace BarotraumaMcp.Mod.Tools;

/// <summary>
/// Submarine health diagnostics. Collects only the entities required by requested 'checks'
/// in a single pass on the main thread (with a single switch over each Item's components),
/// then runs SubDiagnosticsAnalyzer and JSON serialization off the main thread.
/// </summary>
public sealed class SubRunDiagnosticsTool : IMcpTool
{
    private static readonly Identifier BallastTagId = "ballast".ToIdentifier();

    private static readonly HashSet<string> AllowedArgs = new(StringComparer.Ordinal)
    {
        "checks",
        "maxIssuesPerCategory",
        "maxShadowLights",
        "maxTotalLights"
    };

    private static readonly HashSet<string> ValidChecks = new(StringComparer.OrdinalIgnoreCase)
    {
        "power",
        "wires",
        "gaps",
        "ballast",
        "lights",
        "hulls"
    };

    private static readonly JsonElement Schema = DelegateMcpTool.ParseSchema(
        """
        {
          "type": "object",
          "properties": {
            "checks": {
              "type": "array",
              "items": { "type": "string", "enum": ["power", "wires", "gaps", "ballast", "lights", "hulls"] },
              "description": "Subset of categories to run (default: all)."
            },
            "maxIssuesPerCategory": { "type": "integer", "minimum": 1, "maximum": 200, "default": 50 },
            "maxShadowLights": { "type": "integer", "minimum": 1, "maximum": 500, "default": 25 },
            "maxTotalLights": { "type": "integer", "minimum": 1, "maximum": 1000, "default": 100 }
          },
          "additionalProperties": false
        }
        """);

    private readonly IMainThreadDispatcher _dispatcher;

    public string Name => "sub_run_diagnostics";
    public string Description => "Run health checks on the submarine: power grid, wires, doors/gaps, ballast ratio/pumps, light limits, and unnamed hulls.";
    public JsonElement InputSchema => Schema;

    public SubRunDiagnosticsTool(IMainThreadDispatcher dispatcher)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
    }

    public async Task<McpToolCallResult> ExecuteAsync(JsonElement? arguments, CancellationToken cancellationToken)
    {
        if (!JsonArgHelper.TryGetObject(arguments, out var argsObj, out var err) ||
            !JsonArgHelper.ValidateAllowedProperties(argsObj, AllowedArgs, out err) ||
            !JsonArgHelper.TryGetStringSet(argsObj, "checks", out var checks, out err) ||
            !JsonArgHelper.TryGetInt(argsObj, "maxIssuesPerCategory", 50, 1, 200, out var maxPerCat, out err) ||
            !JsonArgHelper.TryGetInt(argsObj, "maxShadowLights", SubDiagnosticsAnalyzer.DefaultMaxShadowLights, 1, 500, out var maxShadowLights, out err) ||
            !JsonArgHelper.TryGetInt(argsObj, "maxTotalLights", SubDiagnosticsAnalyzer.DefaultMaxTotalLights, 1, 1000, out var maxTotalLights, out err))
        {
            return McpToolCallResult.Error(err ?? "Invalid arguments.");
        }

        if (checks is not null)
        {
            foreach (var c in checks)
            {
                if (!ValidChecks.Contains(c))
                {
                    return McpToolCallResult.Error($"Unknown check category '{c}'. Valid categories: {string.Join(", ", ValidChecks.OrderBy(x => x))}.");
                }
            }
        }

        var options = new SubDiagnosticsAnalyzer.Options(
            EnabledChecks: checks,
            MaxIssuesPerCategory: maxPerCat,
            MaxShadowLights: maxShadowLights,
            MaxTotalLights: maxTotalLights);

        var (snapshot, isSubEditor, error) = await _dispatcher.InvokeAsync(
            () => CaptureSnapshotOnMainThread(checks),
            cancellationToken).ConfigureAwait(false);

        if (error is not null || snapshot is null)
        {
            return McpToolCallResult.Error(error ?? "No submarine is loaded.");
        }

        // Background thread: run all BFS, logical-room grouping, threshold checks, and JSON serialization
        var report = SubDiagnosticsAnalyzer.Analyze(snapshot, options);

        return McpToolCallResult.Json(new
        {
            submarineName = report.SubmarineName,
            isSubEditor,
            totalErrors = report.TotalErrors,
            totalWarnings = report.TotalWarnings,
            totalInfo = report.TotalInfo,
            metrics = report.Metrics,
            categories = report.Categories
        });
    }

    private static (SubDiagnosticsAnalyzer.Snapshot? Snapshot, bool IsSubEditor, string? Error) CaptureSnapshotOnMainThread(
        HashSet<string>? checks)
    {
        if (!SubEditorContext.TryGetActiveSubmarine(out var sub, out var isSubEditor, out var error) || sub is null)
        {
            return (null, isSubEditor, error ?? "No submarine is loaded.");
        }

        bool IsEnabled(string cat) => checks is null || checks.Count == 0 || checks.Contains(cat);

        var checkPower = IsEnabled("power");
        var checkWires = IsEnabled("wires");
        var checkGaps = IsEnabled("gaps");
        var checkBallast = IsEnabled("ballast");
        var checkLights = IsEnabled("lights");
        var checkHulls = IsEnabled("hulls");

        var needItems = checkPower || checkWires || checkGaps || checkBallast || checkLights;
        var needHulls = checkPower || checkGaps || checkBallast || checkLights || checkHulls;
        var needHullResolution = checkPower || checkBallast || checkLights;

        // Single pass over MapEntityList collecting only required entity types
        var buckets = SubEditorContext.CollectSubmarineBuckets(
            sub,
            collectHulls: needHulls,
            collectGaps: checkGaps,
            collectItems: needItems);

        List<HullBoundsEntry> hullEntries = [];
        HashSet<ushort> validHullIds = [];
        if (needHulls)
        {
            (hullEntries, validHullIds) = SubEditorContext.BuildHullLookup(buckets.Hulls);
        }

        var powerNodes = new List<SubDiagnosticsAnalyzer.PowerNodeInfo>();
        var powerEdges = new List<SubDiagnosticsAnalyzer.PowerEdgeInfo>();
        var seenPowerEdges = checkPower ? new HashSet<(ushort, ushort)>() : null;
        var wireIssues = new List<SubDiagnosticsAnalyzer.WireIssueInfo>();
        var doors = new List<SubDiagnosticsAnalyzer.DoorDiagInfo>();
        var lights = new List<SubDiagnosticsAnalyzer.LightDiagInfo>();
        var hullsWithPumps = checkBallast ? new HashSet<ushort>() : null;
        var ballastHullIdsByPumpTag = checkBallast ? new HashSet<ushort>() : null;

        for (var i = 0; i < buckets.Items.Count; i++)
        {
            var item = buckets.Items[i];
            if (item.IsContained) continue;

            var comps = item.Components;
            if (comps is null || comps.Count == 0) continue;

            // Single pass over item.Components instead of 8 separate scans
            Wire? wire = null;
            Door? door = null;
            bool hasPump = false;
            ConnectionPanel? panel = null;
            bool isPowerSource = false;
            float maxConsumption = 0f;
            bool consumesPower = false;
            List<LightComponent>? itemLights = null;

            for (var c = 0; c < comps.Count; c++)
            {
                var comp = comps[c];
                switch (comp)
                {
                    case Wire w:
                        wire = w;
                        break;
                    case Door d when checkGaps:
                        door = d;
                        break;
                    case Pump when checkBallast:
                        hasPump = true;
                        break;
                    case ConnectionPanel p when checkPower:
                        panel = p;
                        break;
                    case LightComponent light when checkLights:
                        itemLights ??= new List<LightComponent>(2);
                        itemLights.Add(light);
                        break;
                }

                if (checkPower)
                {
                    if (comp is Reactor or PowerContainer)
                    {
                        isPowerSource = true;
                    }
                    else if (comp is Powered powered && comp is not PowerTransfer && powered.PowerConsumption > 0f)
                    {
                        consumesPower = true;
                        if (powered.PowerConsumption > maxConsumption)
                        {
                            maxConsumption = powered.PowerConsumption;
                        }
                    }
                }
            }

            if (wire is not null)
            {
                if (checkWires || checkPower)
                {
                    var c0 = wire.Connections[0];
                    var c1 = wire.Connections[1];
                    var connectedCount = (c0 is not null ? 1 : 0) + (c1 is not null ? 1 : 0);
                    if (connectedCount < 2)
                    {
                        if (checkWires)
                        {
                            var onlyConn = c0 ?? c1;
                            wireIssues.Add(new SubDiagnosticsAnalyzer.WireIssueInfo(
                                item.ID,
                                item.Prefab?.Identifier.Value ?? string.Empty,
                                connectedCount,
                                onlyConn?.Item?.ID,
                                onlyConn?.Name));
                        }
                    }
                    else if (checkPower && c0 is not null && c1 is not null && (c0.IsPower || c1.IsPower))
                    {
                        var idA = c0.Item?.ID ?? 0;
                        var idB = c1.Item?.ID ?? 0;
                        if (idA != 0 && idB != 0 && idA != idB)
                        {
                            var pair = idA < idB ? (idA, idB) : (idB, idA);
                            if (seenPowerEdges!.Add(pair))
                            {
                                powerEdges.Add(new SubDiagnosticsAnalyzer.PowerEdgeInfo(pair.Item1, pair.Item2));
                            }
                        }
                    }
                }
                continue;
            }

            if (door is not null)
            {
                doors.Add(new SubDiagnosticsAnalyzer.DoorDiagInfo(
                    item.ID,
                    item.Name,
                    door.LinkedGap is { Removed: false }));
            }

            var hasPowerPin = false;
            var powerWireCount = 0;
            if (panel is not null)
            {
                foreach (var conn in panel.Connections)
                {
                    if (conn.IsPower)
                    {
                        hasPowerPin = true;
                        powerWireCount += conn.Wires.Count;
                    }
                }
            }

            var needItemPowerNode = checkPower && (isPowerSource || consumesPower || hasPowerPin);
            ushort? hullId = null;
            if (needHullResolution && (hasPump || itemLights is not null || needItemPowerNode))
            {
                hullId = SubEditorContext.ResolveItemHullId(item, hullEntries, validHullIds);
            }

            if (hasPump && hullId.HasValue)
            {
                hullsWithPumps!.Add(hullId.Value);
                if (item.HasTag(BallastTagId))
                {
                    ballastHullIdsByPumpTag!.Add(hullId.Value);
                }
            }

            if (itemLights is not null)
            {
                for (var li = 0; li < itemLights.Count; li++)
                {
                    var light = itemLights[li];
                    lights.Add(new SubDiagnosticsAnalyzer.LightDiagInfo(
                        item.ID,
                        item.Name,
                        hullId,
                        light.CountsTowardsLightLimit,
                        light.CountsTowardsShadowCastingLightLimit,
                        light.CastShadows,
                        light.IsOn));
                }
            }

            if (needItemPowerNode)
            {
                powerNodes.Add(new SubDiagnosticsAnalyzer.PowerNodeInfo(
                    item.ID,
                    item.Name,
                    item.Prefab?.Identifier.Value ?? string.Empty,
                    hullId,
                    isPowerSource,
                    consumesPower,
                    maxConsumption,
                    hasPowerPin,
                    powerWireCount));
            }
        }

        var hullDiags = new List<SubDiagnosticsAnalyzer.HullDiagInfo>(buckets.Hulls.Count);
        if (needHulls)
        {
            var linkedHullMap = checkBallast ? new Dictionary<ushort, SortedSet<ushort>>(buckets.Hulls.Count) : null;
            if (linkedHullMap is not null)
            {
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
            }

            foreach (var hull in buckets.Hulls)
            {
                var roomName = hull.RoomName ?? string.Empty;
                var isBallast = checkBallast && (
                    roomName.Contains("ballast", StringComparison.OrdinalIgnoreCase) ||
                    ballastHullIdsByPumpTag!.Contains(hull.ID));
                var linkedIds = linkedHullMap is not null ? linkedHullMap[hull.ID] : null;
                hullDiags.Add(new SubDiagnosticsAnalyzer.HullDiagInfo(
                    hull.ID,
                    roomName,
                    hull.Volume,
                    hull.ConnectedGaps?.Count ?? 0,
                    isBallast,
                    checkBallast && hullsWithPumps!.Contains(hull.ID),
                    linkedIds is { Count: > 0 } ? linkedIds.ToArray() : null));
            }
        }

        var gapDiags = new List<SubDiagnosticsAnalyzer.GapDiagInfo>(buckets.Gaps.Count);
        if (checkGaps)
        {
            foreach (var gap in buckets.Gaps)
            {
                var linkedHullCount = 0;
                if (gap.linkedTo is not null)
                {
                    foreach (var linked in gap.linkedTo)
                    {
                        if (linked is Hull { Removed: false }) linkedHullCount++;
                    }
                }
                gapDiags.Add(new SubDiagnosticsAnalyzer.GapDiagInfo(
                    gap.ID,
                    linkedHullCount,
                    gap.ConnectedDoor is not null));
            }
        }

        var snapshot = new SubDiagnosticsAnalyzer.Snapshot(
            sub.Info?.Name ?? "Unnamed",
            powerNodes,
            powerEdges,
            wireIssues,
            hullDiags,
            gapDiags,
            doors,
            lights);

        return (snapshot, isSubEditor, null);
    }
}
