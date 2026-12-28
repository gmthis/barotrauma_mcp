using System.Globalization;
using System.Text.Json;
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
/// Reads the power and signal wiring topology graph of the loaded submarine.
/// Captures a single-pass snapshot on the main thread and offloads BFS subgraph extraction,
/// edge normalization, WiFi channel grouping, and JSON serialization to background threads.
/// </summary>
public sealed class SubGetWiringGraphTool : IMcpTool
{
    private static readonly HashSet<string> AllowedArgs = new(StringComparer.Ordinal)
    {
        "networkType",
        "hullIds",
        "seedItemIds",
        "depth",
        "includeUnwiredPanels",
        "includeAllPins",
        "includeWifiChannels",
        "includeWireNodes",
        "maxEdges",
        "compact",
        "coordinateSpace"
    };

    private static readonly string[] AllowedNetworkTypes = ["all", "power", "signal"];

    private static readonly JsonElement Schema = DelegateMcpTool.ParseSchema(
        """
        {
          "type": "object",
          "properties": {
            "networkType": { "type": "string", "enum": ["all", "power", "signal"], "default": "all" },
            "hullIds": { "type": "array", "items": { "type": "integer", "minimum": 0, "maximum": 65535 }, "description": "Edges touching these hulls." },
            "seedItemIds": { "type": "array", "items": { "type": "integer", "minimum": 0, "maximum": 65535 }, "description": "N-hop BFS seed item IDs." },
            "depth": { "type": "integer", "minimum": 1, "maximum": 10, "default": 2 },
            "includeUnwiredPanels": { "type": "boolean", "default": false },
            "includeAllPins": { "type": "boolean", "default": false },
            "includeWifiChannels": { "type": "boolean", "default": true },
            "includeWireNodes": { "type": "boolean", "default": false },
            "maxEdges": { "type": "integer", "minimum": 1, "maximum": 2000, "default": 250 },
            "compact": { "type": "boolean", "default": false, "description": "Omit node position/tags, wirePrefabId, and default maxWires=5." },
            "coordinateSpace": { "type": "string", "enum": ["default", "mapped", "native"] }
          },
          "additionalProperties": false
        }
        """);

    private readonly IMainThreadDispatcher _dispatcher;
    private readonly Func<ModRuntimeConfig> _configProvider;

    public string Name => "sub_get_wiring_graph";
    public string Description => "Inspect power/signal wiring topology (nodes, pins, logic hints, edges, dangling wires, WiFi channels, CircuitBox markers) with hull and N-hop BFS filtering.";
    public JsonElement InputSchema => Schema;

    public SubGetWiringGraphTool(IMainThreadDispatcher dispatcher, Func<ModRuntimeConfig> configProvider)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _configProvider = configProvider ?? throw new ArgumentNullException(nameof(configProvider));
    }

    public async Task<McpToolCallResult> ExecuteAsync(JsonElement? arguments, CancellationToken cancellationToken)
    {
        if (!JsonArgHelper.TryGetObject(arguments, out var argsObj, out var err) ||
            !JsonArgHelper.ValidateAllowedProperties(argsObj, AllowedArgs, out err) ||
            !JsonArgHelper.TryGetEnumString(argsObj, "networkType", "all", AllowedNetworkTypes, out var networkType, out err) ||
            !JsonArgHelper.TryGetUShortList(argsObj, "hullIds", false, 0, 500, out var hullIdList, out err) ||
            !JsonArgHelper.TryGetUShortList(argsObj, "seedItemIds", false, 0, 200, out var seedIdList, out err) ||
            !JsonArgHelper.TryGetInt(argsObj, "depth", 2, 1, 10, out var depth, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "includeUnwiredPanels", false, out var includeUnwiredPanels, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "includeAllPins", false, out var includeAllPins, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "includeWifiChannels", true, out var includeWifiChannels, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "includeWireNodes", false, out var includeWireNodes, out err) ||
            !JsonArgHelper.TryGetInt(argsObj, "maxEdges", 250, 1, 2000, out var maxEdges, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "compact", false, out var compact, out err) ||
            !JsonArgHelper.TryGetCoordinateSpace(argsObj, out var coordinateSpace, out err))
        {
            return McpToolCallResult.Error(err ?? "Invalid arguments.");
        }

        var query = new WiringGraphQuery(
            NetworkType: networkType,
            HullIds: hullIdList is { Count: > 0 } ? new HashSet<ushort>(hullIdList) : null,
            SeedItemIds: seedIdList is { Count: > 0 } ? new HashSet<ushort>(seedIdList) : null,
            Depth: depth,
            IncludeUnwiredPanels: includeUnwiredPanels,
            IncludeAllPins: includeAllPins,
            IncludeWifiChannels: includeWifiChannels,
            IncludeWireNodes: includeWireNodes,
            MaxEdges: maxEdges,
            Compact: compact);

        // Main thread: single-pass snapshot capture only
        var (snapshot, error) = await _dispatcher.InvokeAsync(
            () => CaptureSnapshotOnMainThread(query, coordinateSpace),
            cancellationToken).ConfigureAwait(false);

        if (error is not null || snapshot is null)
        {
            return McpToolCallResult.Error(error ?? "No submarine is loaded.");
        }

        // Background thread: BFS, dedup, filtering, sorting, WiFi grouping, and JSON serialization
        var result = WiringGraphFilter.Build(
                snapshot.AllNodes,
                snapshot.RawEdges,
                snapshot.RawDangling,
                snapshot.WifiItems,
                query)
            with { CoordinateSpace = snapshot.EffectiveSpace };

        return McpToolCallResult.Json(result);
    }

    private (WiringSnapshot? Snapshot, string? Error) CaptureSnapshotOnMainThread(WiringGraphQuery query, string coordinateSpace)
    {
        if (!SubEditorContext.TryGetActiveSubmarine(out var sub, out _, out var error) || sub is null)
        {
            return (null, error ?? "No submarine is loaded.");
        }

        var mapper = CoordinateMapperExtensions.FromConfig(_configProvider(), coordinateSpace);

        // Single pass over MapEntityList (no upfront sorting)
        var buckets = SubEditorContext.CollectSubmarineBuckets(sub, collectHulls: true, collectItems: true);
        var (hullEntries, validHullIds) = SubEditorContext.BuildHullLookup(buckets.Hulls);

        var allNodes = new List<WiringNodeInput>(buckets.Items.Count / 3);
        var wiresById = new Dictionary<ushort, Wire>(buckets.Items.Count / 3);
        var wifiItems = new List<WifiItemInput>();
        var collectWifi = query.IncludeWifiChannels && query.NetworkType != "power";

        for (var idx = 0; idx < buckets.Items.Count; idx++)
        {
            var item = buckets.Items[idx];
            var comps = item.Components;
            if (comps is null || comps.Count == 0) continue;

            // Single pass over item.Components instead of 4 separate GetComponent<T>() scans
            Wire? wire = null;
            ConnectionPanel? panel = null;
            CircuitBox? circuitBox = null;
            WifiComponent? wifi = null;

            for (var c = 0; c < comps.Count; c++)
            {
                switch (comps[c])
                {
                    case Wire w: wire = w; break;
                    case ConnectionPanel p: panel = p; break;
                    case CircuitBox cb: circuitBox = cb; break;
                    case WifiComponent wf: wifi = wf; break;
                }
            }

            if (wire is not null)
            {
                wiresById.TryAdd(item.ID, wire);
            }

            if (panel is null && (!collectWifi || wifi is null))
            {
                continue;
            }

            ushort? cachedHullId = null;
            var hullResolved = false;

            ushort? GetHullId()
            {
                if (!hullResolved)
                {
                    cachedHullId = SubEditorContext.ResolveItemHullId(item, hullEntries, validHullIds);
                    hullResolved = true;
                }
                return cachedHullId;
            }

            if (panel is not null)
            {
                var conns = panel.Connections;
                var pins = new List<WiringPinDto>(conns?.Count ?? 0);
                if (conns is not null)
                {
                    for (var c = 0; c < conns.Count; c++)
                    {
                        var conn = conns[c];
                        if (conn is null) continue;

                        var activeWireCount = 0;
                        if (conn.Wires is not null)
                        {
                            foreach (var w in conn.Wires)
                            {
                                if (w?.Item is { Removed: false } wireItem)
                                {
                                    activeWireCount++;
                                    wiresById.TryAdd(wireItem.ID, w);
                                }
                            }
                        }

                        var displayName = conn.DisplayName?.Value;
                        if (string.Equals(displayName, conn.Name, StringComparison.Ordinal))
                        {
                            displayName = null;
                        }

                        pins.Add(new WiringPinDto(
                            Name: conn.Name ?? string.Empty,
                            DisplayName: string.IsNullOrWhiteSpace(displayName) ? null : displayName,
                            IsPower: conn.IsPower,
                            IsOutput: conn.IsOutput,
                            WireCount: activeWireCount,
                            MaxWires: conn.MaxWires));
                    }
                }

                CircuitBoxSummaryDto? circuitBoxSummary = circuitBox is null
                    ? null
                    : new CircuitBoxSummaryDto(
                        ComponentCount: circuitBox.Components?.Count ?? 0,
                        WireCount: circuitBox.Wires?.Count ?? 0);

                allNodes.Add(new WiringNodeInput(
                    ItemId: item.ID,
                    Name: item.Name ?? string.Empty,
                    PrefabId: item.Prefab?.Identifier.Value ?? string.Empty,
                    HullId: GetHullId(),
                    Position: mapper.FromNativePoint(item.Position),
                    Tags: query.Compact ? Array.Empty<string>() : SubEditorContext.GetItemTags(item),
                    IsCircuitBox: circuitBox is not null,
                    CircuitBoxSummary: circuitBoxSummary,
                    PanelLocked: panel.Locked,
                    Pins: pins,
                    LogicHint: BuildLogicHint(item)));
            }

            if (collectWifi && wifi is not null)
            {
                var hasSignalIn = HasActiveWires(wifi.signalInConnection) || HasActivePinWires(panel, "signal_in");
                var hasSignalOut = HasActiveWires(wifi.signalOutConnection) || HasActivePinWires(panel, "signal_out");

                wifiItems.Add(new WifiItemInput(
                    Channel: wifi.Channel,
                    ItemId: item.ID,
                    Name: item.Name ?? string.Empty,
                    HullId: GetHullId(),
                    TeamId: wifi.TeamID.ToString(),
                    Range: wifi.Range,
                    LinkToChat: wifi.LinkToChat,
                    HasSignalIn: hasSignalIn,
                    HasSignalOut: hasSignalOut));
            }
        }

        var rawEdges = new List<WiringEdgeInput>(wiresById.Count);
        var rawDangling = new List<DanglingWireInput>();

        foreach (var wire in wiresById.Values)
        {
            var wireItem = wire.Item;
            if (wireItem is null || wireItem.Removed) continue;

            var wirePrefabId = wireItem.Prefab?.Identifier.Value ?? "wire";
            Connection? endA = null;
            Connection? endB = null;

            if (wire.Connections is not null)
            {
                for (var i = 0; i < wire.Connections.Length; i++)
                {
                    var conn = wire.Connections[i];
                    if (conn?.Item is { Removed: false } endItem && SubEditorContext.BelongsToSubmarine(endItem, sub))
                    {
                        if (endA is null) endA = conn;
                        else if (endB is null) { endB = conn; break; }
                    }
                }
            }

            if (endA is not null && endB is not null)
            {
                var isPower = endA.IsPower || endB.IsPower;
                if (query.NetworkType == "power" && !isPower) continue;
                if (query.NetworkType == "signal" && isPower) continue;

                IReadOnlyList<Point2Dto>? nodePoints = null;
                if (query.IncludeWireNodes)
                {
                    var nodes = wire.GetNodes();
                    if (nodes is { Count: > 0 })
                    {
                        var wireSub = wireItem.Submarine ?? endA.Item.Submarine ?? endB.Item.Submarine ?? sub;
                        var hiddenSubPos = SubEditorContext.ToPoint2Dto(wireSub?.HiddenSubPosition ?? Microsoft.Xna.Framework.Vector2.Zero);
                        var pts = new Point2Dto[nodes.Count];
                        for (var i = 0; i < nodes.Count; i++)
                        {
                            pts[i] = mapper.FromWireLocal(SubEditorContext.ToPoint2Dto(nodes[i]), hiddenSubPos);
                        }
                        nodePoints = pts;
                    }
                    else
                    {
                        nodePoints = Array.Empty<Point2Dto>();
                    }
                }

                rawEdges.Add(new WiringEdgeInput(
                    WireItemId: wireItem.ID,
                    WirePrefabId: wirePrefabId,
                    HiddenInGame: wire.HiddenInGame || wireItem.HiddenInGame,
                    IsPower: isPower,
                    EndAItemId: endA.Item.ID,
                    EndAPin: endA.Name ?? string.Empty,
                    EndAIsOutput: endA.IsOutput,
                    EndBItemId: endB.Item.ID,
                    EndBPin: endB.Name ?? string.Empty,
                    EndBIsOutput: endB.IsOutput,
                    WireNodes: nodePoints));
            }
            else if (endA is not null)
            {
                rawDangling.Add(new DanglingWireInput(
                    WireItemId: wireItem.ID,
                    WirePrefabId: wirePrefabId,
                    ConnectedItemId: endA.Item.ID,
                    ConnectedPin: endA.Name,
                    ConnectedPinIsPower: endA.IsPower,
                    Reason: "only_one_end_connected"));
            }
            else
            {
                var hasPlacedNodes = wire.GetNodes() is { Count: > 0 };
                if (!wireItem.IsContained && (hasPlacedNodes || wire.HiddenInGame || wire.Locked))
                {
                    rawDangling.Add(new DanglingWireInput(
                        WireItemId: wireItem.ID,
                        WirePrefabId: wirePrefabId,
                        ConnectedItemId: null,
                        ConnectedPin: null,
                        ConnectedPinIsPower: null,
                        Reason: "neither_end_connected"));
                }
            }
        }

        return (new WiringSnapshot(mapper.EffectiveSpace, allNodes, rawEdges, rawDangling, wifiItems), null);
    }

    private sealed record WiringSnapshot(
        string EffectiveSpace,
        List<WiringNodeInput> AllNodes,
        List<WiringEdgeInput> RawEdges,
        List<DanglingWireInput> RawDangling,
        List<WifiItemInput> WifiItems);

    private static bool HasActiveWires(Connection? conn)
    {
        if (conn?.Wires is null) return false;
        foreach (var w in conn.Wires)
        {
            if (w?.Item is { Removed: false }) return true;
        }
        return false;
    }

    private static bool HasActivePinWires(ConnectionPanel? panel, string pinName)
    {
        if (panel?.Connections is null) return false;
        for (var i = 0; i < panel.Connections.Count; i++)
        {
            var conn = panel.Connections[i];
            if (string.Equals(conn.Name, pinName, StringComparison.OrdinalIgnoreCase))
            {
                return HasActiveWires(conn);
            }
        }
        return false;
    }

    internal static string? BuildLogicHint(Item item)
    {
        var comps = item.Components;
        if (comps is null || comps.Count == 0) return null;

        List<string>? parts = null;
        var inv = CultureInfo.InvariantCulture;

        bool hasSteeringOrTurret = false;
        for (var i = 0; i < comps.Count; i++)
        {
            if (comps[i] is Steering or Turret)
            {
                hasSteeringOrTurret = true;
                break;
            }
        }

        for (var i = 0; i < comps.Count; i++)
        {
            var comp = comps[i];
            string? hint = comp switch
            {
                MemoryComponent mem => $"value=\"{TruncateHintValue(mem.Value)}\", writeable={BoolStr(mem.Writeable)}",
                SignalCheckComponent sc => $"target=\"{TruncateHintValue(sc.TargetSignal)}\", out=\"{TruncateHintValue(sc.Output)}\", falseOut=\"{TruncateHintValue(sc.FalseOutput)}\"",
                RegExFindComponent rx => $"expr=\"{TruncateHintValue(rx.Expression)}\", out=\"{TruncateHintValue(rx.Output)}\", falseOut=\"{TruncateHintValue(rx.FalseOutput)}\", capture={BoolStr(rx.UseCaptureGroup)}",
                RelayComponent relay => $"isOn={BoolStr(relay.IsOn)}, maxPower={relay.MaxPower.ToString("0.##", inv)}",
                DelayComponent delay => $"delay={delay.Delay.ToString("0.##", inv)}s, resetOnSignal={BoolStr(delay.ResetWhenSignalReceived)}",
                OscillatorComponent osc => $"wave={osc.OutputType}, freq={osc.Frequency.ToString("0.###", inv)}",
                GreaterComponent gt => FormatCompareHint("greater", gt),
                EqualsComponent eq => FormatCompareHint("equals", eq),
                BooleanOperatorComponent boolOp => $"{boolOp.GetType().Name}: out=\"{boolOp.Output}\", falseOut=\"{boolOp.FalseOutput}\", timeFrame={boolOp.TimeFrame.ToString("0.##", inv)}",
                NotComponent notComp => $"continuous={BoolStr(notComp.ContinuousOutput)}",
                ArithmeticComponent arith => $"{arith.GetType().Name}: clamp=[{arith.ClampMin.ToString("0.##", inv)},{arith.ClampMax.ToString("0.##", inv)}], timeFrame={arith.TimeFrame.ToString("0.##", inv)}",
                ExponentiationComponent exp => $"exponent={exp.Exponent.ToString("0.##", inv)}",
                ModuloComponent mod => $"modulus={mod.Modulus.ToString("0.##", inv)}",
                FunctionComponent fn => $"fn={fn.Function}",
                TrigonometricFunctionComponent trig => $"trig={trig.Function}, radians={BoolStr(trig.UseRadians)}",
                ConcatComponent concat => $"sep=\"{concat.Separator}\"",
                ColorComponent color => $"useHSV={BoolStr(color.UseHSV)}",
                WifiComponent wifi => $"channel={wifi.Channel}, range={wifi.Range.ToString("0.##", inv)}, linkToChat={BoolStr(wifi.LinkToChat)}",
                WaterDetector wd => $"out=\"{wd.Output}\", falseOut=\"{wd.FalseOutput}\"",
                SmokeDetector sd => $"out=\"{sd.Output}\", falseOut=\"{sd.FalseOutput}\"",
                MotionSensor ms => $"target={ms.Target}, range=({ms.RangeX.ToString("0.##", inv)},{ms.RangeY.ToString("0.##", inv)}), out=\"{ms.Output}\"",
                CustomInterface ci when !string.IsNullOrWhiteSpace(ci.Labels) || !string.IsNullOrWhiteSpace(ci.Signals)
                    => $"labels=\"{TruncateHintValue(ci.Labels)}\", signals=\"{TruncateHintValue(ci.Signals)}\"",
                Controller ctrl when !hasSteeringOrTurret => ctrl.IsToggle
                    ? $"toggle, state={BoolStr(ctrl.State)}, out=\"{ctrl.Output}\", falseOut=\"{ctrl.FalseOutput}\""
                    : (!string.IsNullOrEmpty(ctrl.Output) ? $"out=\"{ctrl.Output}\"" : null),
                _ => PropertyInspectionPolicy.TryBuildPlcLogicHint(comp)
            };

            if (!string.IsNullOrEmpty(hint))
            {
                parts ??= new List<string>(2);
                parts.Add(hint);
            }
        }

        return parts is null ? null : (parts.Count == 1 ? parts[0] : string.Join("; ", parts));
    }

    private static string TruncateHintValue(string? val, int maxLen = 80)
    {
        if (string.IsNullOrEmpty(val)) return string.Empty;
        return val.Length <= maxLen ? val : val.Substring(0, maxLen - 3) + "...";
    }

    private static string FormatCompareHint(string kind, EqualsComponent comp)
    {
        var inv = CultureInfo.InvariantCulture;
        var segs = new List<string>(5);
        if (!string.IsNullOrEmpty(comp.Value1)) segs.Add($"v1=\"{TruncateHintValue(comp.Value1)}\"");
        if (!string.IsNullOrEmpty(comp.Value2)) segs.Add($"v2=\"{TruncateHintValue(comp.Value2)}\"");
        segs.Add($"out=\"{comp.Output}\"");
        segs.Add($"falseOut=\"{comp.FalseOutput}\"");
        segs.Add($"timeFrame={comp.TimeFrame.ToString("0.##", inv)}");
        return $"{kind}: {string.Join(", ", segs)}";
    }

    private static string BoolStr(bool value) => value ? "true" : "false";
}
