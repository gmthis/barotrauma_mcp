using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using BarotraumaMcp.Core.Dispatch;
using BarotraumaMcp.Core.Protocol;
using BarotraumaMcp.Core.Submarine;
using BarotraumaMcp.Core.Tools;
using BarotraumaMcp.Core.Transport;
using BarotraumaMcp.Core.Undo;

var failures = 0;

async Task RunTestAsync(string name, Func<Task> test)
{
    try
    {
        await test();
        Console.WriteLine($"[PASS] {name}");
    }
    catch (Exception ex)
    {
        failures++;
        Console.Error.WriteLine($"[FAIL] {name}: {ex}");
    }
}

void Assert(bool condition, string message)
{
    if (!condition)
    {
        throw new Exception($"Assertion failed: {message}");
    }
}

int GetFreePort()
{
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    return ((IPEndPoint)listener.LocalEndpoint).Port;
}

await RunTestAsync("MainThreadDispatcher marshals cross-thread calls onto main thread", async () =>
{
    using var dispatcher = new MainThreadDispatcher(TimeSpan.FromSeconds(2));
    var simulatedMainThreadId = 0;
    using var pumpCts = new CancellationTokenSource();

    var mainThread = new Thread(() =>
    {
        simulatedMainThreadId = Environment.CurrentManagedThreadId;
        dispatcher.BindCurrentThreadAsMain();
        while (!pumpCts.IsCancellationRequested)
        {
            dispatcher.DrainPending();
            Thread.Sleep(5);
        }
    }) { IsBackground = true };
    mainThread.Start();

    while (Volatile.Read(ref simulatedMainThreadId) == 0)
    {
        await Task.Delay(5);
    }

    var executedOnThreadId = await Task.Run(() => dispatcher.InvokeAsync(() => Environment.CurrentManagedThreadId));
    Assert(executedOnThreadId == simulatedMainThreadId,
        $"Expected execution on main thread {simulatedMainThreadId}, got {executedOnThreadId}.");

    pumpCts.Cancel();
    mainThread.Join(1000);
});

await RunTestAsync("MainThreadDispatcher times out when pump stops", async () =>
{
    using var dispatcher = new MainThreadDispatcher(TimeSpan.FromMilliseconds(120));
    var timedOut = false;
    try
    {
        await dispatcher.InvokeAsync(() => 42);
    }
    catch (TimeoutException)
    {
        timedOut = true;
    }

    Assert(timedOut, "Expected TimeoutException when main thread never drains queue.");
});

await RunTestAsync("McpHttpServer Streamable HTTP end-to-end flow", async () =>
{
    var port = GetFreePort();
    using var dispatcher = new MainThreadDispatcher(TimeSpan.FromSeconds(2));
    var pumpThreadId = 0;
    using var pumpCts = new CancellationTokenSource();

    var pumpThread = new Thread(() =>
    {
        pumpThreadId = Environment.CurrentManagedThreadId;
        dispatcher.BindCurrentThreadAsMain();
        while (!pumpCts.IsCancellationRequested)
        {
            dispatcher.DrainPending();
            Thread.Sleep(5);
        }
    }) { IsBackground = true };
    pumpThread.Start();

    var registry = new McpToolRegistry();
    registry.Register(new DelegateMcpTool(
        name: "echo_main_thread",
        description: "Echoes text from the simulated main thread.",
        inputSchemaJson: """{"type":"object","properties":{"text":{"type":"string"}},"required":["text"]}""",
        handler: async (args, ct) =>
        {
            var text = args?.GetProperty("text").GetString() ?? "";
            var tid = await dispatcher.InvokeAsync(() => Environment.CurrentManagedThreadId, ct);
            return McpToolCallResult.Json(new { echoed = text, threadId = tid });
        }));

    registry.Register(new DelegateMcpTool(
        name: "always_fail",
        description: "Throws an exception to verify error wrapping.",
        handler: (_, _) => throw new InvalidOperationException("boom")));

    using var server = new McpHttpServer(registry, new McpServerOptions
    {
        Host = "127.0.0.1",
        Port = port,
        EndpointPath = "/mcp",
        ServerInfo = new McpServerInfo { Name = "test-baro-mcp", Version = "0.1.0" }
    });
    server.Start();

    try
    {
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

        // 1. Health check
        var healthRes = await http.GetAsync("/health");
        Assert(healthRes.StatusCode == HttpStatusCode.OK, "GET /health should return 200");
        var healthJson = JsonDocument.Parse(await healthRes.Content.ReadAsStringAsync());
        Assert(healthJson.RootElement.GetProperty("toolsCount").GetInt32() == 2, "Expected 2 tools");

        // 2. GET /mcp with Accept: text/event-stream -> 405 per Streamable HTTP spec
        using (var sseReq = new HttpRequestMessage(HttpMethod.Get, "/mcp"))
        {
            sseReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            var sseRes = await http.SendAsync(sseReq);
            Assert(sseRes.StatusCode == HttpStatusCode.MethodNotAllowed, "GET /mcp with SSE accept should return 405");
        }

        // 3. initialize
        var initPayload = """
        {
          "jsonrpc": "2.0",
          "id": 1,
          "method": "initialize",
          "params": {
            "protocolVersion": "2025-03-26",
            "capabilities": {},
            "clientInfo": { "name": "test-client", "version": "1.0.0" }
          }
        }
        """;
        var initRes = await http.PostAsync("/mcp", new StringContent(initPayload, Encoding.UTF8, "application/json"));
        Assert(initRes.StatusCode == HttpStatusCode.OK, "initialize should return 200");
        Assert(initRes.Headers.TryGetValues("Mcp-Session-Id", out var sessionValues), "initialize should return Mcp-Session-Id");
        var sessionId = sessionValues!.First();
        var initDoc = JsonDocument.Parse(await initRes.Content.ReadAsStringAsync());
        Assert(initDoc.RootElement.GetProperty("result").GetProperty("protocolVersion").GetString() == "2025-03-26",
            "protocolVersion should match");

        // 4. notifications/initialized -> 202 Accepted
        using (var notifReq = new HttpRequestMessage(HttpMethod.Post, "/mcp"))
        {
            notifReq.Headers.Add("Mcp-Session-Id", sessionId);
            notifReq.Content = new StringContent("""{"jsonrpc":"2.0","method":"notifications/initialized"}""", Encoding.UTF8, "application/json");
            var notifRes = await http.SendAsync(notifReq);
            Assert(notifRes.StatusCode == HttpStatusCode.Accepted, "notification should return 202 Accepted");
        }

        // 5. tools/list
        var listRes = await http.PostAsync("/mcp",
            new StringContent("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""", Encoding.UTF8, "application/json"));
        var listDoc = JsonDocument.Parse(await listRes.Content.ReadAsStringAsync());
        var tools = listDoc.RootElement.GetProperty("result").GetProperty("tools");
        Assert(tools.GetArrayLength() == 2, "tools/list should return 2 tools");

        // 6. tools/call on simulated main thread
        var callRes = await http.PostAsync("/mcp",
            new StringContent("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"echo_main_thread","arguments":{"text":"subeditor"}}}""",
                Encoding.UTF8, "application/json"));
        var callDoc = JsonDocument.Parse(await callRes.Content.ReadAsStringAsync());
        var callResult = callDoc.RootElement.GetProperty("result");
        Assert(!callResult.GetProperty("isError").GetBoolean(), "echo_main_thread should succeed");
        var textContent = callResult.GetProperty("content")[0].GetProperty("text").GetString()!;
        var innerDoc = JsonDocument.Parse(textContent);
        Assert(innerDoc.RootElement.GetProperty("echoed").GetString() == "subeditor", "echoed text mismatch");
        Assert(innerDoc.RootElement.GetProperty("threadId").GetInt32() == pumpThreadId, "tool did not run on main thread");

        // 7. Failing tool returns isError=true without crashing server
        var failRes = await http.PostAsync("/mcp",
            new StringContent("""{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"always_fail"}}""",
                Encoding.UTF8, "application/json"));
        var failDoc = JsonDocument.Parse(await failRes.Content.ReadAsStringAsync());
        Assert(failDoc.RootElement.GetProperty("result").GetProperty("isError").GetBoolean(), "failing tool should set isError=true");

        // 8. DELETE /mcp terminates session -> 204
        using (var delReq = new HttpRequestMessage(HttpMethod.Delete, "/mcp"))
        {
            delReq.Headers.Add("Mcp-Session-Id", sessionId);
            var delRes = await http.SendAsync(delReq);
            Assert(delRes.StatusCode == HttpStatusCode.NoContent, "DELETE /mcp should return 204");
        }
    }
    finally
    {
        server.Stop();
        pumpCts.Cancel();
        pumpThread.Join(1000);
    }
});

await RunTestAsync("BaroGeometry computes Y-up bounds, center, containment, and merged bounds", () =>
{
    var bounds = BaroGeometry.FromBaroRect(-120, -200, 320, 180);
    Assert(bounds.MinX == -120 && bounds.MaxX == 200 && bounds.MinY == -380 && bounds.MaxY == -200,
        $"Unexpected bounds: {bounds}");

    var center = BaroGeometry.CenterFromBaroRect(-120, -200, 320, 180);
    Assert(center.X == 40f && center.Y == -290f, $"Unexpected center: {center}");

    Assert(BaroGeometry.ContainsPoint(-120, -200, 320, 180, 40f, -290f), "Center should be inside hull");
    Assert(BaroGeometry.ContainsPoint(-120, -200, 320, 180, -120f, -200f), "Top-left corner should be inside hull");
    Assert(BaroGeometry.ContainsPoint(-120, -200, 320, 180, 200f, -380f), "Bottom-right corner should be inside hull");
    Assert(!BaroGeometry.ContainsPoint(-120, -200, 320, 180, 40f, -199f), "Point above top edge (Y-up) must be outside");
    Assert(!BaroGeometry.ContainsPoint(-120, -200, 320, 180, 40f, -381f), "Point below bottom edge (Y-up) must be outside");

    // Overlapping hulls: prefer smallest area hull
    var hulls = new List<HullBoundsEntry>
    {
        new(HullId: 10, RectX: 0, RectY: 200, RectWidth: 400, RectHeight: 200),
        new(HullId: 20, RectX: 50, RectY: 150, RectWidth: 100, RectHeight: 100)
    };
    Assert(BaroGeometry.FindContainingHullId(100, 100, hulls) == 20, "Should choose smallest overlapping hull");
    Assert(BaroGeometry.FindContainingHullId(300, 100, hulls) == 10, "Should choose outer hull outside inner rect");
    Assert(BaroGeometry.FindContainingHullId(999, 999, hulls, fallbackHullId: 10) == 10, "Should fall back when outside all rects");
    Assert(BaroGeometry.FindContainingHullId(999, 999, hulls) is null, "Should return null when outside with no fallback");

    var merged = BaroGeometry.MergeBounds([
        BaroGeometry.FromBaroRect(-120, -200, 320, 180),
        BaroGeometry.FromBaroRect(200, -200, 320, 180)
    ]);
    Assert(merged.MinX == -120 && merged.MaxX == 520 && merged.MinY == -380 && merged.MaxY == -200,
        $"Unexpected merged bounds: {merged}");

    return Task.CompletedTask;
});

await RunTestAsync("HullLayoutAnalyzer infers functions and merges LinkedTo logical rooms", () =>
{
    var ballast = HullLayoutAnalyzer.InferFunctionsAndEquipment(
        roomName: "roomname.ballast",
        isWetRoom: true,
        isAirlock: false,
        hasExternalDoorGap: false,
        items:
        [
            new HullEquipmentInput(301, "Pump", "pump", ["pump"], ["Pump", "ConnectionPanel"], IsBallastPump: true),
            new HullEquipmentInput(302, "Lamp", "lamp", ["light"], ["LightComponent"], IsBallastPump: false)
        ]);
    Assert(ballast.InferredFunctions.Contains("ballast"), "Should infer ballast");
    Assert(ballast.KeyEquipment.Count == 1 && ballast.KeyEquipment[0].Id == 301, "Only pump should be key equipment");

    var multi = HullLayoutAnalyzer.InferFunctionsAndEquipment(
        roomName: "roomname.command",
        isWetRoom: false,
        isAirlock: false,
        hasExternalDoorGap: true,
        items:
        [
            new HullEquipmentInput(101, "Nav Terminal", "navterminal", [], ["Steering", "Sonar"], false),
            new HullEquipmentInput(102, "Periscope", "periscope", ["periscope"], ["Controller"], false),
            new HullEquipmentInput(103, "Medical Fabricator", "medicalfabricator", [], ["Fabricator"], false),
            new HullEquipmentInput(104, "Junction Box", "junctionbox", [], ["PowerTransfer", "ConnectionPanel"], false)
        ]);
    Assert(multi.InferredFunctions.Contains("command"), "Should infer command");
    Assert(multi.InferredFunctions.Contains("airlock"), "Should infer airlock from external door gap");
    Assert(multi.InferredFunctions.Contains("gunnery"), "Should infer gunnery from periscope");
    Assert(multi.InferredFunctions.Contains("medical"), "Should infer medical from medical fabricator");
    Assert(multi.InferredFunctions.Contains("electrical"), "Should infer electrical from PowerTransfer");

    var logicalRooms = HullLayoutAnalyzer.BuildLogicalRooms(
    [
        new LogicalRoomInput(14, "roomname.ballast", "Ballast", 50000, BaroGeometry.FromBaroRect(-120, -200, 320, 180), [15], ["ballast"]),
        new LogicalRoomInput(15, "", "", 65000, BaroGeometry.FromBaroRect(200, -200, 320, 180), [16], ["ballast"]),
        new LogicalRoomInput(16, "", "", 10000, BaroGeometry.FromBaroRect(520, -200, 100, 180), [], ["electrical"]),
        new LogicalRoomInput(20, "roomname.reactor", "Reactor", 80000, BaroGeometry.FromBaroRect(0, 200, 200, 200), [], ["reactor"])
    ]);
    Assert(logicalRooms.Count == 2, $"Expected 2 logical rooms, got {logicalRooms.Count}");
    Assert(logicalRooms[0].PrimaryHullId == 14, "Expected primary hull 14");
    Assert(logicalRooms[0].HullIds.SequenceEqual(new ushort[] { 14, 15, 16 }), "Expected transitive LinkedTo merge");
    Assert(logicalRooms[0].TotalVolume == 125000f, "Expected summed volume 125000");
    Assert(logicalRooms[0].MergedBounds.MaxX == 620f, "Expected merged maxX 620");
    Assert(logicalRooms[0].InferredFunctions.Contains("ballast") && logicalRooms[0].InferredFunctions.Contains("electrical"),
        "Expected union of inferred functions");

    return Task.CompletedTask;
});

await RunTestAsync("WiringGraphFilter deduplicates, normalizes direction, runs BFS N-hop, and truncates", () =>
{
    var nodes = new List<WiringNodeInput>
    {
        new(100, "Reactor", "reactor1", 1, new(0, 0), ["reactor"], false, null, false,
            [new("power_out", null, true, true, 1, 5), new("temperature_out", null, false, true, 1, 5), new("shutdown", null, false, false, 0, 5)],
            null),
        new(110, "JB1", "junctionbox", 1, new(100, 0), [], false, null, false,
            [new("power", null, true, false, 2, 5)], null),
        new(120, "JB2", "junctionbox", 2, new(200, 0), [], false, null, false,
            [new("power", null, true, false, 2, 5)], null),
        new(130, "Pump", "pump", 3, new(300, 0), [], false, null, false,
            [new("power_in", null, true, false, 1, 5)], null),
        new(140, "Mem", "memorycomponent", 1, new(50, 50), [], false, null, false,
            [new("signal_in", null, false, false, 1, 5), new("signal_out", null, false, true, 0, 5)], "value=\"1\""),
        new(150, "Unwired", "relaycomponent", 2, new(250, 50), [], false, null, false,
            [new("signal_in_1", null, false, false, 0, 5)], "isOn=true")
    };

    var edges = new List<WiringEdgeInput>
    {
        // Reverse input order: EndB is output -> should normalize to 100 -> 110 and reverse wire nodes
        new(800, "redwire", true, true, 110, "power", false, 100, "power_out", true, [new(100, 0), new(0, 0)]),
        // Duplicate of wire 800 -> must be deduplicated
        new(800, "redwire", true, true, 100, "power_out", true, 110, "power", false, [new(0, 0), new(100, 0)]),
        // Same IsOutput on both ends -> lower ID (110) must be From
        new(801, "redwire", false, true, 120, "power", false, 110, "power", false, null),
        // 3rd hop power edge
        new(802, "redwire", false, true, 120, "power", true, 130, "power_in", false, null),
        // Signal edge
        new(803, "bluewire", false, false, 100, "temperature_out", true, 140, "signal_in", false, null)
    };

    var dangling = new List<DanglingWireInput>
    {
        new(900, "greenwire", 110, "power", true, "only_one_end_connected"),
        new(900, "greenwire", 110, "power", true, "only_one_end_connected") // duplicate
    };

    var wifi = new List<WifiItemInput>
    {
        new(10, 401, "WiFi A", 1, "Team1", 20000, false, true, false),
        new(10, 402, "WiFi B", 3, "Team1", 20000, false, false, true)
    };

    // 1. Full graph with wire nodes
    var full = WiringGraphFilter.Build(nodes, edges, dangling, wifi, new WiringGraphQuery(IncludeWireNodes: true));
    Assert(full.Stats.ReturnedEdges == 4, $"Expected 4 deduped edges, got {full.Stats.ReturnedEdges}");
    Assert(full.Stats.PowerEdges == 3 && full.Stats.SignalEdges == 1, "Unexpected power/signal split");
    Assert(full.Stats.DanglingWires == 1, "Expected 1 deduped dangling wire");
    var e800 = full.Edges.Single(e => e.WireItemId == 800);
    Assert(e800.FromItemId == 100 && e800.ToItemId == 110, "Output end must be normalized to From");
    Assert(e800.Nodes is { Count: 2 } && e800.Nodes[0].X == 0 && e800.Nodes[1].X == 100, "WireNodes should reverse when flipped");
    var e801 = full.Edges.Single(e => e.WireItemId == 801);
    Assert(e801.FromItemId == 110 && e801.ToItemId == 120, "Tie-break must put lower ItemId first");
    Assert(full.Nodes.All(n => n.ItemId != 150), "Unwired panel should be excluded by default");
    Assert(full.Nodes.Single(n => n.ItemId == 100).Pins.Count == 2, "Unwired pin 'shutdown' excluded when includeAllPins=false");

    // 2. Power-only + 1-hop BFS from Reactor (100) + includeAllPins=true
    var bfs1 = WiringGraphFilter.Build(nodes, edges, dangling, wifi, new WiringGraphQuery(
        NetworkType: "power",
        SeedItemIds: new HashSet<ushort> { 100 },
        Depth: 1,
        IncludeAllPins: true));
    Assert(bfs1.Edges.Count == 1 && bfs1.Edges[0].WireItemId == 800, "1-hop power BFS from 100 should return only edge 800");
    Assert(bfs1.Nodes.Select(n => n.ItemId).SequenceEqual(new ushort[] { 100, 110 }), "Expected nodes 100 and 110");
    Assert(bfs1.WifiChannels is { Count: 0 }, "Power network should not include WiFi channels");

    // 3. 2-hop BFS from Reactor (100) with maxEdges=1 -> should truncate and keep 1-hop edge (800) first
    var bfsTrunc = WiringGraphFilter.Build(nodes, edges, dangling, wifi, new WiringGraphQuery(
        NetworkType: "power",
        SeedItemIds: new HashSet<ushort> { 100 },
        Depth: 2,
        MaxEdges: 1));
    Assert(bfsTrunc.Truncated && bfsTrunc.Stats.TotalMatchedEdges == 2, "Expected truncation from 2 matched edges to 1");
    Assert(bfsTrunc.Edges[0].WireItemId == 800, "Truncation must preserve closest hop edge first");

    // 4. Include unwired panels filtered by hullIds=[2]
    var hull2 = WiringGraphFilter.Build(nodes, edges, dangling, wifi, new WiringGraphQuery(
        HullIds: new HashSet<ushort> { 2 },
        IncludeUnwiredPanels: true));
    Assert(hull2.Nodes.Any(n => n.ItemId == 150), "Unwired panel in hull 2 should be included");
    Assert(hull2.Edges.Select(e => e.WireItemId).SequenceEqual(new ushort[] { 801, 802 }), "Hull 2 edges should include 801 and 802");

    return Task.CompletedTask;
});

await RunTestAsync("ItemQueryFilter applies multi-condition filters and pagination", () =>
{
    var items = new List<ItemSummaryRecord>
    {
        new(10, "Pump", "pump", 1, new(50, -50), null, ["pump", "ballast"], ["Pump", "ConnectionPanel"], true, false, false),
        new(20, "Small Pump", "smallpump", 2, new(250, -50), null, ["pump"], ["Pump", "ConnectionPanel"], false, false, false),
        new(30, "Red Wire", "redwire", 1, new(50, -50), null, ["wire"], ["Wire"], false, true, false),
        new(40, "Wrench", "wrench", 1, new(60, -50), 99, ["tool"], ["Holdable"], false, false, true),
        new(50, "Reactor", "reactor1", 3, new(500, 100), null, ["reactor"], ["Reactor", "ConnectionPanel"], false, false, false)
    };

    // Default excludes wires, includes contained
    var def = ItemQueryFilter.Execute(items, new ItemQueryCriteria());
    Assert(def.TotalMatched == 4 && def.Items.All(i => i.Id != 30), "Default should exclude wires");

    // Exclude contained + component filter + bounds
    var pumpsInBox = ItemQueryFilter.Execute(items, new ItemQueryCriteria(
        ComponentTypes: new HashSet<string> { "pump" },
        Bounds: new BoundsFilter(0, 100, -100, 0),
        ExcludeContained: true));
    Assert(pumpsInBox.TotalMatched == 1 && pumpsInBox.Items[0].Id == 10, "Expected only Pump 10 in bounds");

    // Pagination
    var page1 = ItemQueryFilter.Execute(items, new ItemQueryCriteria(ExcludeWires: false, Offset: 0, Limit: 2));
    Assert(page1.TotalMatched == 5 && page1.Items.Count == 2 && page1.Truncated, "Page 1 should have 2 items and truncated=true");
    Assert(page1.Items[0].Id == 10 && page1.Items[1].Id == 20, "Page 1 should be ID sorted");

    var page3 = ItemQueryFilter.Execute(items, new ItemQueryCriteria(ExcludeWires: false, Offset: 4, Limit: 2));
    Assert(page3.TotalMatched == 5 && page3.Items.Count == 1 && !page3.Truncated && page3.Items[0].Id == 50,
        "Last page should have 1 item and truncated=false");

    var pastEnd = ItemQueryFilter.Execute(items, new ItemQueryCriteria(ExcludeWires: false, Offset: 10, Limit: 2));
    Assert(pastEnd.TotalMatched == 5 && pastEnd.Items.Count == 0 && !pastEnd.Truncated,
        "Offset past end should return empty items with truncated=false");

    return Task.CompletedTask;
});

await RunTestAsync("JsonArgHelper validates schema constraints and PropertyValueFormatter handles non-finite floats", () =>
{
    using var unknownDoc = JsonDocument.Parse("""{"bogusParam": true}""");
    Assert(!JsonArgHelper.ValidateAllowedProperties(unknownDoc.RootElement, new HashSet<string> { "limit" }, out var unknownErr) &&
           unknownErr!.Contains("bogusParam"), "Should reject unknown parameter");

    using var badBoundsDoc = JsonDocument.Parse("""{"bounds": {"minX": 100, "maxX": 50}}""");
    Assert(!JsonArgHelper.TryGetBounds(badBoundsDoc.RootElement, "bounds", out _, out var boundsErr) &&
           boundsErr!.Contains("minX"), "Should reject inverted bounds");

    using var idsDoc = JsonDocument.Parse("""{"itemIds": [1, 2, 3]}""");
    Assert(JsonArgHelper.TryGetUShortList(idsDoc.RootElement, "itemIds", true, 1, 50, out var ids, out _) &&
           ids!.SequenceEqual(new ushort[] { 1, 2, 3 }), "Should parse valid ushort list");

    Assert(PropertyValueFormatter.FormatPrimitiveOrFallback(float.NaN) is "NaN", "NaN float should format safely as string");
    Assert(PropertyValueFormatter.FormatPrimitiveOrFallback(double.PositiveInfinity) is "Infinity", "Infinity double should format safely");
    Assert(PropertyValueFormatter.FormatTypeName(typeof(float?)) == "Single?", "Nullable type name formatting mismatch");

    using var zoomOkDoc = JsonDocument.Parse("""{"zoom": 1.5}""");
    Assert(JsonArgHelper.TryGetOptionalFloatInRange(zoomOkDoc.RootElement, "zoom", 0.1f, 4.0f, out var zoomVal, out _) && zoomVal == 1.5f,
        "Valid zoom should parse");
    using var zoomBadDoc = JsonDocument.Parse("""{"zoom": 9.0}""");
    Assert(!JsonArgHelper.TryGetOptionalFloatInRange(zoomBadDoc.RootElement, "zoom", 0.1f, 4.0f, out _, out _),
        "Out-of-range zoom should fail");
    using var nodesDoc = JsonDocument.Parse("""{"nodes": [{"x": 1, "y": 2}, {"x": 3, "y": 4}]}""");
    Assert(JsonArgHelper.TryGetPoint2List(nodesDoc.RootElement, "nodes", out var pts, out _) && pts!.Count == 2 && pts[1].Y == 4f,
        "Valid nodes array should parse");

    return Task.CompletedTask;
});

await RunTestAsync("PropertyValueConverter parses colors, vectors, points, rects, enums, and scalars", () =>
{
    static JsonElement Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    // Colors: RGBA string, RGB string, HEX 6/8, object
    Assert(PropertyValueConverter.TryParseColor(Parse("\"255,200,100,128\""), out var c1, out _) &&
           c1 == new RgbaColor(255, 200, 100, 128), "RGBA string mismatch");
    Assert(PropertyValueConverter.TryParseColor(Parse("\"10,20,30\""), out var c2, out _) &&
           c2 == new RgbaColor(10, 20, 30, 255), "RGB string should default alpha to 255");
    Assert(PropertyValueConverter.TryParseColor(Parse("\"#FF8800\""), out var c3, out _) &&
           c3 == new RgbaColor(255, 136, 0, 255), "HEX6 color mismatch");
    Assert(PropertyValueConverter.TryParseColor(Parse("\"#FF880080\""), out var c4, out _) &&
           c4 == new RgbaColor(255, 136, 0, 128), "HEX8 color mismatch");
    Assert(PropertyValueConverter.TryParseColor(Parse("""{"r": 12, "G": 34, "b": 56}"""), out var c5, out _) &&
           c5 == new RgbaColor(12, 34, 56, 255), "Color object mismatch");
    Assert(!PropertyValueConverter.TryParseColor(Parse("\"300,0,0\""), out _, out _), "Out-of-byte color must fail");
    Assert(!PropertyValueConverter.TryParseColor(Parse("\"#123\""), out _, out _), "Short hex color must fail");

    // Vector2, Point, Rect
    Assert(PropertyValueConverter.TryParseVector2(Parse("\"12.5, -4.25\""), out var v1, out _) &&
           v1 == new Point2Dto(12.5f, -4.25f), "Vector2 string mismatch");
    Assert(PropertyValueConverter.TryParseVector2(Parse("""{"x": 3, "y": 4}"""), out var v2, out _) &&
           v2 == new Point2Dto(3f, 4f), "Vector2 object mismatch");
    Assert(PropertyValueConverter.TryParsePoint(Parse("""{"x": -10, "y": 20}"""), out var p1, out _) &&
           p1 == new IntPoint2(-10, 20), "Point object mismatch");
    Assert(PropertyValueConverter.TryParseRect(Parse("\"1,2,30,40\""), out var r1, out _) &&
           r1 == new RectDto(1, 2, 30, 40), "Rect string mismatch");

    // Enums (valid + invalid candidate hints)
    Assert(PropertyValueConverter.TryConvertScalarOrEnum(Parse("\"friday\""), typeof(DayOfWeek), out var e1, out _) &&
           e1 is DayOfWeek.Friday, "Case-insensitive enum parse failed");
    Assert(PropertyValueConverter.TryConvertScalarOrEnum(Parse("1"), typeof(DayOfWeek), out var e2, out _) &&
           e2 is DayOfWeek.Monday, "Numeric enum parse failed");
    Assert(!PropertyValueConverter.TryConvertScalarOrEnum(Parse("\"NotADay\""), typeof(DayOfWeek), out _, out var enumErr) &&
           enumErr!.Contains("Monday"), "Invalid enum error should list valid values");

    // Scalars, nullables, and string arrays
    Assert(PropertyValueConverter.TryConvertScalarOrEnum(Parse("true"), typeof(bool), out var b1, out _) && b1 is true, "Bool failed");
    Assert(PropertyValueConverter.TryConvertScalarOrEnum(Parse("\"0\""), typeof(bool), out var b2, out _) && b2 is false, "String 0 bool failed");
    Assert(PropertyValueConverter.TryConvertScalarOrEnum(Parse("42.5"), typeof(float), out var f1, out _) && f1 is 42.5f, "Float failed");
    Assert(PropertyValueConverter.TryConvertScalarOrEnum(Parse("null"), typeof(float?), out var nf, out _) && nf is null, "Nullable float null failed");
    Assert(!PropertyValueConverter.TryConvertScalarOrEnum(Parse("null"), typeof(int), out _, out _), "Non-nullable int must reject null");
    Assert(!PropertyValueConverter.TryConvertScalarOrEnum(Parse("70000"), typeof(ushort), out _, out _), "Overflow ushort must fail");
    Assert(PropertyValueConverter.TryConvertScalarOrEnum(Parse("""["a", "b"]"""), typeof(string[]), out var sa, out _) &&
           sa is string[] { Length: 2 } arr && arr[1] == "b", "String array failed");

    return Task.CompletedTask;
});

await RunTestAsync("WireRouting generates direct, manhattan, collinear-degenerate, and custom routes", () =>
{
    var a = new Point2Dto(0, 0);
    var b = new Point2Dto(100, -50);

    Assert(WireRouting.DefaultWirePrefabForConnection(true) == "redwire", "Power default wire should be redwire");
    Assert(WireRouting.DefaultWirePrefabForConnection(false) == "bluewire", "Signal default wire should be bluewire");

    Assert(WireRouting.TryComputeRoute("direct", a, b, null, out var direct, out _) &&
           direct.Count == 2 && direct[0] == a && direct[1] == b, "Direct route mismatch");

    Assert(WireRouting.TryComputeRoute("manhattan", a, b, null, out var manh, out _) &&
           manh.Count == 3 && manh[0] == a && manh[1] == new Point2Dto(100, 0) && manh[2] == b,
        "Manhattan L-route mismatch");

    // Collinear horizontal should degenerate to 2 points
    var c = new Point2Dto(100, 0);
    Assert(WireRouting.TryComputeRoute("manhattan", a, c, null, out var flat, out _) &&
           flat.Count == 2 && flat[0] == a && flat[1] == c, "Collinear manhattan should degenerate to 2 points");

    // Custom validation
    var customInput = new[] { new Point2Dto(0, 0), new Point2Dto(50, 25), new Point2Dto(100, -50) };
    Assert(WireRouting.TryComputeRoute("custom", a, b, customInput, out var custom, out _) &&
           custom.Count == 3 && custom[1].X == 50, "Custom route mismatch");
    Assert(!WireRouting.TryComputeRoute("custom", a, b, [a], out _, out _), "Custom route with < 2 nodes must fail");
    Assert(!WireRouting.TryComputeRoute("custom", a, b, [a, new Point2Dto(float.NaN, 0)], out _, out _),
        "Custom route with NaN must fail");

    return Task.CompletedTask;
});

await RunTestAsync("McpUndoStack enforces bounds, LIFO order, submarine scoping, and exception isolation", () =>
{
    var stack = new McpUndoStack(maxEntries: 3);
    var executionOrder = new List<string>();

    // Push 4 entries on subA -> entry 1 should be evicted
    var e1 = stack.Push("tool", "op1", "SubA#1", [new DelegateUndoAction("a1", () => { executionOrder.Add("a1"); return new(true, "ok"); })]);
    var e2 = stack.Push("tool", "op2", "SubA#1", [
        new DelegateUndoAction("b1", () => { executionOrder.Add("b1"); return new(true, "ok"); }),
        new DelegateUndoAction("b2", () => { executionOrder.Add("b2"); return new(true, "ok"); })
    ]);
    var e3 = stack.Push("tool", "op3", "SubA#1", [
        new DelegateUndoAction("c1", () => { executionOrder.Add("c1"); return new(true, "ok"); }),
        new DelegateUndoAction("c2-throws", () => throw new InvalidOperationException("simulated failure"))
    ]);
    var e4 = stack.Push("tool", "op4", "SubB#2", [new DelegateUndoAction("d1", () => { executionOrder.Add("d1"); return new(true, "ok"); })]);

    Assert(e1.UndoToken == "op_0001" && e4.UndoToken == "op_0004", "Undo tokens must be monotonic");
    Assert(stack.Count == 3, $"Expected bounded stack count 3, got {stack.Count}");

    // Newest-first listing & MatchesCurrentSubmarine flag
    var listForB = stack.ListEntries("SubB#2");
    Assert(listForB.Count == 3 && listForB[0].UndoToken == "op_0004" && listForB[0].MatchesCurrentSubmarine && !listForB[1].MatchesCurrentSubmarine,
        "History listing order or submarine matching flag mismatch");

    // Trying to undo while on SubA must fail because top entry belongs to SubB
    Assert(!stack.TryUndo(1, "SubA#1", out _, out var mismatchErr) && mismatchErr!.Contains("different submarine"),
        "Undo must abort when top entry belongs to another submarine");
    Assert(stack.Count == 3, "Failed cross-submarine undo must not pop entries");

    // Multi-step undo on SubB should only revert SubB's entry (stopping before SubA entries)
    Assert(stack.TryUndo(5, "SubB#2", out var resB, out _) && resB.Count == 1 && resB[0].UndoToken == "op_0004",
        "Undo on SubB should stop before SubA entries");

    // Undo 2 steps on SubA: e3 (with throwing action isolated) then e2 (actions in LIFO order b2 -> b1)
    Assert(stack.TryUndo(2, "SubA#1", out var resA, out _) && resA.Count == 2, "Should undo 2 SubA entries");
    Assert(resA[0].UndoToken == "op_0003" && resA[0].Succeeded == 1 && resA[0].Failed == 1,
        "Exception in one undo action must not abort remaining actions in batch");
    Assert(executionOrder.SequenceEqual(["d1", "c1", "b2", "b1"]),
        $"Expected LIFO undo execution order [d1, c1, b2, b1], got [{string.Join(", ", executionOrder)}]");

    Assert(stack.Count == 0, "Stack should now be empty");
    stack.Push("tool", "cleanup", "SubA#1", [new DelegateUndoAction("x", () => new(true, "ok"))]);
    stack.Clear();
    Assert(stack.Count == 0, "Clear must empty undo stack");

    return Task.CompletedTask;
});

await RunTestAsync("PrefabSearchFilter ranks exact matches, filters categories/tags/wireable, and paginates", () =>
{
    var catalog = new List<PrefabSearchFilter.PrefabSummary>
    {
        new("junctionbox", "Junction Box", "Junction Box", "Electrical", ["junctionbox", "power"], ["jb"], 64, 64, 0.5f, false, false, false, false, true),
        new("junctionbox_mini", "Mini Junction Box", "Mini Junction Box", "Electrical", ["junctionbox"], [], 32, 32, 0.5f, false, false, false, true, true),
        new("lamp", "Lamp", "Lamp", "Electrical, Decorative", ["light"], [], 32, 32, 0.5f, false, false, false, false, true),
        new("hidden_test", "Hidden Item", "Hidden Item", "Electrical", ["test"], [], 32, 32, 0.5f, false, true, false, false, true),
        new("divingmask", "Diving Mask", "Diving Mask", "Equipment", ["diving"], [], 32, 32, 0.5f, false, false, false, false, false)
    };

    // Exact match ranks ahead of prefix match; hidden excluded by default
    var r1 = PrefabSearchFilter.Execute(catalog, new PrefabSearchFilter.Criteria(Query: "junctionbox"));
    Assert(r1.TotalMatched == 2 && r1.Prefabs[0].PrefabId == "junctionbox" && r1.Prefabs[1].PrefabId == "junctionbox_mini",
        "Exact prefabId match must rank before prefix match");

    // Category flag filtering
    var r2 = PrefabSearchFilter.Execute(catalog, new PrefabSearchFilter.Criteria(
        Categories: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Decorative" }));
    Assert(r2.TotalMatched == 1 && r2.Prefabs[0].PrefabId == "lamp", "Should match multi-flag category 'Decorative'");

    // onlyWireable excludes divingmask; includeHidden includes hidden_test
    var r3 = PrefabSearchFilter.Execute(catalog, new PrefabSearchFilter.Criteria(OnlyWireable: true, IncludeHidden: true));
    Assert(r3.TotalMatched == 4 && !r3.Prefabs.Any(p => p.PrefabId == "divingmask"), "onlyWireable + includeHidden mismatch");

    // Pagination
    var r4 = PrefabSearchFilter.Execute(catalog, new PrefabSearchFilter.Criteria(Offset: 1, Limit: 2));
    Assert(r4.TotalMatched == 4 && r4.Prefabs.Count == 2 && r4.Truncated, "Pagination truncated/count mismatch");

    return Task.CompletedTask;
});

await RunTestAsync("SubDiagnosticsAnalyzer detects power, wire, gap, ballast, light, and hull issues", () =>
{
    var snapshot = new SubDiagnosticsAnalyzer.Snapshot(
        SubmarineName: "TestSub",
        PowerNodes:
        [
            new(1, "Reactor", "reactor1", 10, IsPowerSource: true, ConsumesPower: false, 0, true, 1),
            new(2, "Junction Box", "junctionbox", 10, IsPowerSource: false, ConsumesPower: false, 0, true, 2),
            new(3, "Powered Pump", "pump", 11, IsPowerSource: false, ConsumesPower: true, 300, true, 1),
            new(4, "Unwired Lamp", "lamp", 10, IsPowerSource: false, ConsumesPower: true, 10, true, 0),
            new(5, "Isolated Fabricator", "fabricator", 10, IsPowerSource: false, ConsumesPower: true, 500, true, 1),
            new(6, "Dead JB", "junctionbox", 10, IsPowerSource: false, ConsumesPower: false, 0, true, 1)
        ],
        PowerEdges:
        [
            new(1, 2),
            new(2, 3),
            new(5, 6) // disconnected from reactor
        ],
        WireIssues:
        [
            new(100, "redwire", 0, null, null),
            new(101, "bluewire", 1, 2, "power")
        ],
        Hulls:
        [
            new(10, "Command", 100000, 1, IsBallast: false, HasPump: false),
            new(11, "Ballast A", 4000, 0, IsBallast: true, HasPump: false), // low ballast ratio + missing pump + isolated hull
            new(12, "", 50000, 1, IsBallast: false, HasPump: false) // unnamed hull
        ],
        Gaps:
        [
            new(200, LinkedHullCount: 0, HasConnectedDoor: false) // floating gap
        ],
        Doors:
        [
            new(300, "Broken Door", HasLinkedGap: false)
        ],
        Lights:
        [
            new(400, "L1", 10, true, true, true, true),
            new(401, "L2", 10, true, true, true, true),
            new(402, "L3", 10, true, true, true, true)
        ]);

    var report = SubDiagnosticsAnalyzer.Analyze(snapshot, new SubDiagnosticsAnalyzer.Options(MaxShadowLights: 2));
    var allCodes = report.Categories.SelectMany(c => c.Issues).Select(i => i.Code).ToHashSet();

    Assert(allCodes.Contains("UNWIRED_POWER_CONSUMER"), "Should detect unwired power consumer");
    Assert(allCodes.Contains("ISOLATED_POWER_GRID"), "Should detect isolated power grid");
    Assert(allCodes.Contains("ORPHAN_WIRE"), "Should detect orphan wire");
    Assert(allCodes.Contains("DANGLING_WIRE"), "Should detect dangling wire");
    Assert(allCodes.Contains("DOOR_MISSING_GAP"), "Should detect door missing gap");
    Assert(allCodes.Contains("FLOATING_GAP"), "Should detect floating gap");
    Assert(allCodes.Contains("ISOLATED_HULL"), "Should detect isolated hull");
    Assert(allCodes.Contains("LOW_BALLAST_RATIO"), "Should detect low ballast ratio");
    Assert(allCodes.Contains("BALLAST_MISSING_PUMP"), "Should detect ballast missing pump");
    Assert(allCodes.Contains("SHADOW_LIGHT_LIMIT_EXCEEDED"), "Should detect shadow light limit exceeded");
    Assert(allCodes.Contains("UNNAMED_HULL"), "Should detect unnamed hull");
    Assert(report.TotalErrors == 2, $"Expected 2 errors (DOOR_MISSING_GAP + BALLAST_MISSING_PUMP), got {report.TotalErrors}");

    return Task.CompletedTask;
});

await RunTestAsync("McpToolCallResult.JsonWithImage serializes text and base64 image blocks cleanly", () =>
{
    var samplePng = new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 };
    var result = McpToolCallResult.JsonWithImage(new { width = 1280, height = 720 }, samplePng);
    var json = JsonSerializer.Serialize(result);
    using var doc = JsonDocument.Parse(json);
    var content = doc.RootElement.GetProperty("content");
    Assert(content.GetArrayLength() == 2, "Expected 2 content blocks (text + image)");
    Assert(content[0].GetProperty("type").GetString() == "text" && !content[0].TryGetProperty("data", out _),
        "Text block must omit null data/mimeType");
    Assert(content[1].GetProperty("type").GetString() == "image" &&
           content[1].GetProperty("mimeType").GetString() == "image/png" &&
           content[1].GetProperty("data").GetString() == Convert.ToBase64String(samplePng),
        "Image block must contain valid base64 PNG data and mimeType");
    return Task.CompletedTask;
});

await RunTestAsync("RelativePlacement computes Y-up directional, aligned, and offset target centers", () =>
{
    // Anchor centered at (100, 200) with width=100, height=60 -> MinX=50, MaxX=150, MinY=170, MaxY=230
    var anchor = new BoundsDto(50, 150, 170, 230);

    // Right with gap=10, target 40x20, align=center -> cx = 150 + 10 + 20 = 180, cy = 200
    var rightCenter = RelativePlacement.ComputeTargetCenter(anchor, 40, 20, direction: "right", gap: 10);
    Assert(rightCenter.X == 180f && rightCenter.Y == 200f, $"Expected (180, 200), got ({rightCenter.X}, {rightCenter.Y})");

    // Left with gap=5, align=top -> cx = 50 - 5 - 20 = 25, cy = 230 - 10 = 220
    var leftTop = RelativePlacement.ComputeTargetCenter(anchor, 40, 20, direction: "left", gap: 5, align: "top");
    Assert(leftTop.X == 25f && leftTop.Y == 220f, $"Expected (25, 220), got ({leftTop.X}, {leftTop.Y})");

    // Above with gap=8, align=left (Y is up!) -> cx = 50 + 20 = 70, cy = 230 + 8 + 10 = 248
    var aboveLeft = RelativePlacement.ComputeTargetCenter(anchor, 40, 20, direction: "above", gap: 8, align: "left");
    Assert(aboveLeft.X == 70f && aboveLeft.Y == 248f, $"Expected (70, 248), got ({aboveLeft.X}, {aboveLeft.Y})");

    // Below with gap=12, align=right, plus offset (3, -4) -> cx = 150 - 20 + 3 = 133, cy = 170 - 12 - 10 - 4 = 144
    var belowRight = RelativePlacement.ComputeTargetCenter(anchor, 40, 20, direction: "below", gap: 12, align: "right", offsetX: 3, offsetY: -4);
    Assert(belowRight.X == 133f && belowRight.Y == 144f, $"Expected (133, 144), got ({belowRight.X}, {belowRight.Y})");

    // Center with offset only -> (100 + 25, 200 - 15) = (125, 185)
    var offsetOnly = RelativePlacement.ComputeTargetCenter(anchor, 40, 20, direction: "center", offsetX: 25, offsetY: -15);
    Assert(offsetOnly.X == 125f && offsetOnly.Y == 185f, $"Expected (125, 185), got ({offsetOnly.X}, {offsetOnly.Y})");

    return Task.CompletedTask;
});

await RunTestAsync("WireRouting converts Item.Position to wire-local coordinates and normalizes custom nodes", () =>
{
    var hiddenSubPos = new Point2Dto(50000f, 15000f);
    var fromItemPos = new Point2Dto(49760f, 15227f);
    var toItemPos = new Point2Dto(50088f, 15000f);

    var fromLocal = WireRouting.ToWireLocal(fromItemPos, hiddenSubPos);
    var toLocal = WireRouting.ToWireLocal(toItemPos, hiddenSubPos);
    Assert(fromLocal == new Point2Dto(-240f, 227f) && toLocal == new Point2Dto(88f, 0f),
        $"Expected local (-240, 227) and (88, 0), got {fromLocal} and {toLocal}");

    Assert(WireRouting.TryComputeRoute("manhattan", fromLocal, toLocal, null, out var route, out _) &&
           route.Count == 3 &&
           route[0] == new Point2Dto(-240f, 227f) &&
           route[1] == new Point2Dto(88f, 227f) &&
           route[2] == new Point2Dto(88f, 0f),
        "Manhattan wire route must be in wire-local space relative to HiddenSubPosition");

    // Auto-detect custom nodes already in wire-local space
    var localNodes = new[] { new Point2Dto(-240f, 227f), new Point2Dto(88f, 0f) };
    var autoLocal = WireRouting.NormalizeCustomNodesToWireLocal(localNodes, hiddenSubPos, "auto", fromItemPos);
    Assert(autoLocal[0] == new Point2Dto(-240f, 227f) && autoLocal[1] == new Point2Dto(88f, 0f),
        "Auto mode must preserve nodes already in wire-local coordinates");

    // Auto-detect custom nodes passed in item.Position space
    var itemSpaceNodes = new[] { fromItemPos, new Point2Dto(50088f, 15227f), toItemPos };
    var autoFromItem = WireRouting.NormalizeCustomNodesToWireLocal(itemSpaceNodes, hiddenSubPos, "auto", fromItemPos);
    Assert(autoFromItem[0] == new Point2Dto(-240f, 227f) &&
           autoFromItem[1] == new Point2Dto(88f, 227f) &&
           autoFromItem[2] == new Point2Dto(88f, 0f),
        "Auto mode must convert item.Position custom nodes to wire-local coordinates");

    // Explicit wire_local and item overrides
    var explicitLocal = WireRouting.NormalizeCustomNodesToWireLocal(itemSpaceNodes, hiddenSubPos, "wire_local", fromItemPos);
    Assert(explicitLocal[0] == fromItemPos, "Explicit wire_local must not subtract HiddenSubPosition");
    var explicitItem = WireRouting.NormalizeCustomNodesToWireLocal(localNodes, hiddenSubPos, "item", fromItemPos);
    Assert(explicitItem[0] == new Point2Dto(-50240f, -14773f), "Explicit item must subtract HiddenSubPosition");

    return Task.CompletedTask;
});

await RunTestAsync("BaroGeometry computes 4-corner collision volumes, rotation, and Y-up rect conversions", () =>
{
    // Axis-aligned 100x40 centered at (200, 300)
    var c0 = BaroGeometry.ComputeRotatedCorners(200f, 300f, 100f, 40f, 0f);
    Assert(c0.TopLeft == new Point2Dto(150f, 320f) &&
           c0.TopRight == new Point2Dto(250f, 320f) &&
           c0.BottomRight == new Point2Dto(250f, 280f) &&
           c0.BottomLeft == new Point2Dto(150f, 280f),
        $"Axis-aligned corners mismatch: {c0}");

    // 90-degree clockwise rotation around origin (100x40 -> 40x100)
    var c90 = BaroGeometry.ComputeRotatedCorners(0f, 0f, 100f, 40f, 90f);
    Assert(MathF.Abs(c90.TopLeft.X - 20f) < 0.01f && MathF.Abs(c90.TopLeft.Y - 50f) < 0.01f &&
           MathF.Abs(c90.BottomRight.X - (-20f)) < 0.01f && MathF.Abs(c90.BottomRight.Y - (-50f)) < 0.01f,
        $"Rotated 90deg corners mismatch: {c90}");

    // Bounds & center+size to Barotrauma Y-up Rectangle (Y is top edge)
    var rBounds = BaroGeometry.BaroRectFromBounds(100f, 300f, -50f, 150f);
    Assert(rBounds == new RectDto(100, 150, 200, 200), $"Expected (100,150,200,200), got {rBounds}");

    var rCenter = BaroGeometry.BaroRectFromCenterAndSize(200f, 50f, 100f, 40f);
    Assert(rCenter == new RectDto(150, 70, 100, 40), $"Expected (150,70,100,40), got {rCenter}");

    return Task.CompletedTask;
});

await RunTestAsync("PrefabSearchFilter filters items/structures and enforces coarse vs detailed limits", () =>
{
    var catalog = new List<PrefabSearchFilter.PrefabSummary>
    {
        new("junctionbox", "Junction Box", "Junction Box", "Electrical", ["electrical"], [], 64, 96, 1f, false, false, false, false, true, "item", false),
        new("wallhorizontal", "Horizontal Wall", "Horizontal Wall", "Structure", ["wall"], [], 256, 32, 1f, false, false, false, false, false, "structure", true),
        new("shellhorizontal", "Outer Shell", "Outer Shell", "Structure", ["shell"], [], 256, 48, 1f, false, false, false, false, false, "structure", true)
    };

    // Add 80 filler items to verify coarse allows > 50 while detailed caps at 50
    for (var i = 0; i < 80; i++)
    {
        catalog.Add(new($"filler_{i:D3}", $"Filler {i}", $"Filler {i}", "Decorative", [], [], 32, 32, 1f, false, false, false, false, false, "item", false));
    }

    var structOnly = PrefabSearchFilter.Execute(catalog, new PrefabSearchFilter.Criteria(EntityType: "structure", Limit: 50));
    Assert(structOnly.TotalMatched == 2 && structOnly.Prefabs.All(p => p.EntityType == "structure"),
        "Structure filter should return only structure prefabs");

    var allTypes = PrefabSearchFilter.Execute(catalog, new PrefabSearchFilter.Criteria(Query: "horizontal", EntityType: "all"));
    Assert(allTypes.TotalMatched == 2, $"Expected 2 matching 'horizontal', got {allTypes.TotalMatched}");

    var coarse = PrefabSearchFilter.Execute(catalog, new PrefabSearchFilter.Criteria(EntityType: "all", DetailLevel: "coarse", Limit: 500));
    Assert(coarse.Prefabs.Count == 83 && !coarse.Truncated, $"Coarse mode should return all 83 prefabs, got {coarse.Prefabs.Count}");

    var detailed = PrefabSearchFilter.Execute(catalog, new PrefabSearchFilter.Criteria(EntityType: "all", DetailLevel: "detailed", Limit: 200));
    Assert(detailed.Limit == PrefabSearchFilter.MaxDetailedLimit && detailed.Prefabs.Count == 50 && detailed.Truncated,
        $"Detailed mode must cap limit at {PrefabSearchFilter.MaxDetailedLimit}");

    return Task.CompletedTask;
});

await RunTestAsync("StructureQueryFilter and WayPointQueryFilter filter and paginate cleanly", () =>
{
    var corners = BaroGeometry.ComputeRotatedCorners(0, 0, 200, 32);
    var structs = new List<StructureQueryFilter.StructureRecord>
    {
        new(1, "Horizontal Wall", "wallhorizontal", new(0, 0), new(200, 32), new(-100, 100, -16, 16), corners, HasBody: true, IsPlatform: false, IsHorizontal: true, IsSelected: false, ["wall"]),
        new(2, "Background Panel", "bgpanel", new(0, 100), new(200, 200), new(-100, 100, 0, 200), corners, HasBody: false, IsPlatform: false, IsHorizontal: true, IsSelected: true, ["bg"]),
        new(3, "Walk Platform", "platform", new(50, 50), new(128, 16), new(-14, 114, 42, 58), corners, HasBody: true, IsPlatform: true, IsHorizontal: true, IsSelected: false, ["platform"])
    };

    var solidWalls = StructureQueryFilter.Execute(structs, new StructureQueryFilter.Criteria(HasBody: true, IsPlatform: false));
    Assert(solidWalls.TotalMatched == 1 && solidWalls.Structures[0].Id == 1, "Should filter solid non-platform walls");

    var platforms = StructureQueryFilter.Execute(structs, new StructureQueryFilter.Criteria(IsPlatform: true));
    Assert(platforms.TotalMatched == 1 && platforms.Structures[0].Id == 3, "Should filter platforms");

    var wps = new List<WayPointQueryFilter.WayPointRecord>
    {
        new(10, "Path", false, new(0, 0), 1, [11], null, null, null, null, null, null, [], [], true, false),
        new(11, "Path", false, new(100, 0), 1, [10], 50, null, null, null, null, null, [], [], true, false),
        new(12, "Path", false, new(300, 0), 2, [], null, null, null, null, null, null, [], [], true, false),
        new(20, "Human", true, new(50, 0), 1, [], null, null, null, null, "captain", "Captain ID", ["id_captain"], [], true, true),
        new(21, "Cargo", true, new(250, 0), 2, [], null, null, null, null, null, null, [], [], true, false)
    };

    var spawns = WayPointQueryFilter.Execute(wps, new WayPointQueryFilter.Criteria(OnlySpawnPoints: true));
    Assert(spawns.TotalMatched == 2 && spawns.WayPoints[0].AssignedJob == "captain", "Should filter spawnpoints only");

    var disconnectedPaths = WayPointQueryFilter.Execute(wps, new WayPointQueryFilter.Criteria(OnlyPathWaypoints: true, OnlyDisconnected: true));
    Assert(disconnectedPaths.TotalMatched == 1 && disconnectedPaths.WayPoints[0].Id == 12, "Should find disconnected path waypoint #12");

    var humanOnly = WayPointQueryFilter.Execute(wps, new WayPointQueryFilter.Criteria(SpawnTypes: new HashSet<string> { "Human" }));
    Assert(humanOnly.TotalMatched == 1 && humanOnly.WayPoints[0].Id == 20, "Should filter by SpawnTypes");

    return Task.CompletedTask;
});

await RunTestAsync("ItemQueryFilter supports coarse high-volume limit and returns size + 4-point collisionCorners", () =>
{
    var records = new List<ItemSummaryRecord>();
    for (ushort i = 1; i <= 400; i++)
    {
        var pos = new Point2Dto(i * 10f, 0f);
        var size = new Size2Dto(64f, 32f);
        var corners = BaroGeometry.ComputeRotatedCorners(pos.X, pos.Y, size.Width, size.Height);
        records.Add(new ItemSummaryRecord(i, $"Lamp {i}", "lamp", 1, pos, null, ["light"], ["LightComponent"], false, false, false, size, corners, "rect"));
    }

    var coarsePage = ItemQueryFilter.ExecuteRecords(records, new ItemQueryCriteria(DetailLevel: "coarse", Limit: 500));
    Assert(coarsePage.Items.Count == 400 && !coarsePage.Truncated, "Coarse query must allow up to 500 items");
    Assert(coarsePage.Items[0].Size == new Size2Dto(64f, 32f) && coarsePage.Items[0].CollisionCorners.HasValue,
        "Item query records must preserve size and 4-point collisionCorners");

    var detailedPage = ItemQueryFilter.ExecuteRecords(records, new ItemQueryCriteria(DetailLevel: "detailed", Limit: 200));
    Assert(detailedPage.Limit == ItemQueryFilter.MaxDetailedLimit && detailedPage.Items.Count == 50 && detailedPage.Truncated,
        "Detailed item query must cap at 50");

    return Task.CompletedTask;
});

await RunTestAsync("StructureGeometryHelper prevents double-scaling on spawn and keeps center aligned (Bug 1)", () =>
{
    var extAFront = new StructureGeometryHelper.PrefabMetrics(
        PrefabId: "extA_Front",
        SizeX: 306f,
        SizeY: 500f,
        ScaledSizeX: 336.6f,
        ScaledSizeY: 550f,
        DefaultScale: 1.1f,
        ResizeHorizontal: false,
        ResizeVertical: false);

    // Repro 1: extA_Front at (2665, 0) with scale=1.52
    Assert(StructureGeometryHelper.TryPlanSpawn(
            extAFront,
            position: new Point2Dto(2665f, 0f),
            size: null,
            bounds: null,
            rect: null,
            requestedScale: 1.52f,
            allowNonResizableOverride: false,
            out var frontPlan,
            out var frontErr) && frontPlan is not null,
        $"extA_Front spawn plan failed: {frontErr}");

    // InitialRect passed to Structure ctor must use prefab default ScaledSize (336x550), NOT pre-scaled 465x760
    Assert(frontPlan!.InitialRect.Width == 336 && frontPlan.InitialRect.Height == 550,
        $"Expected InitialRect 336x550, got {frontPlan.InitialRect.Width}x{frontPlan.InitialRect.Height}");
    Assert(frontPlan.NeedsScaleAssignment && MathF.Abs(frontPlan.EffectiveScale - 1.52f) < 1e-5f,
        $"Expected EffectiveScale=1.52, got {frontPlan.EffectiveScale}");

    // Simulate Barotrauma's native Structure.Scale setter (top-left anchored scaling from defaultRect)
    var nativeW = StructureGeometryHelper.ComputeNativeScaledAxis(frontPlan.InitialRect.Width, frontPlan.EffectiveScale, extAFront.DefaultScale);
    var nativeH = StructureGeometryHelper.ComputeNativeScaledAxis(frontPlan.InitialRect.Height, frontPlan.EffectiveScale, extAFront.DefaultScale);
    Assert(nativeW == 464 && nativeH == 760, $"Expected single-scaled 464x760, got {nativeW}x{nativeH}");

    var afterNativeScale = new RectDto(frontPlan.InitialRect.X, frontPlan.InitialRect.Y, nativeW, nativeH);
    var (dx, dy) = StructureGeometryHelper.ComputeRecenterDelta(afterNativeScale, frontPlan.TargetCenter);
    var recentered = new RectDto(afterNativeScale.X + dx, afterNativeScale.Y + dy, afterNativeScale.Width, afterNativeScale.Height);
    var recenteredCenter = BaroGeometry.CenterFromBaroRect(recentered);
    Assert(recentered == frontPlan.ExpectedFinalRect, $"Recentered rect {recentered} must match ExpectedFinalRect {frontPlan.ExpectedFinalRect}");
    Assert(MathF.Abs(recenteredCenter.X - 2665f) <= 0.5f && MathF.Abs(recenteredCenter.Y - 0f) <= 0.5f,
        $"Center drifted after scale: expected (2665, 0), got ({recenteredCenter.X}, {recenteredCenter.Y})");

    // Repro 2: extA_Tail at (-2805, 0) with scale=0.72
    var extATail = new StructureGeometryHelper.PrefabMetrics(
        PrefabId: "extA_Tail",
        SizeX: 282f,
        SizeY: 745f,
        ScaledSizeX: 141f,
        ScaledSizeY: 372.5f,
        DefaultScale: 0.5f,
        ResizeHorizontal: false,
        ResizeVertical: false);

    Assert(StructureGeometryHelper.TryPlanSpawn(
            extATail,
            position: new Point2Dto(-2805f, 0f),
            size: null,
            bounds: null,
            rect: null,
            requestedScale: 0.72f,
            allowNonResizableOverride: false,
            out var tailPlan,
            out var tailErr) && tailPlan is not null,
        $"extA_Tail spawn plan failed: {tailErr}");

    Assert(tailPlan!.InitialRect.Width == 141 && tailPlan.InitialRect.Height == 372,
        $"Expected extA_Tail InitialRect 141x372, got {tailPlan.InitialRect.Width}x{tailPlan.InitialRect.Height}");
    Assert(tailPlan.ExpectedFinalRect.Width == 203 && tailPlan.ExpectedFinalRect.Height == 535,
        $"Expected extA_Tail single-scaled 203x535, got {tailPlan.ExpectedFinalRect.Width}x{tailPlan.ExpectedFinalRect.Height}");
    var tailCenter = BaroGeometry.CenterFromBaroRect(tailPlan.ExpectedFinalRect);
    Assert(MathF.Abs(tailCenter.X - (-2805f)) <= 0.5f && MathF.Abs(tailCenter.Y - 0f) <= 0.5f,
        $"extA_Tail center drifted: expected (-2805, 0), got ({tailCenter.X}, {tailCenter.Y})");

    return Task.CompletedTask;
});

await RunTestAsync("StructureGeometryHelper preserves center on edit scale and repairs corrupted DefaultRect (Bug 2)", () =>
{
    var extAFront = new StructureGeometryHelper.PrefabMetrics(
        PrefabId: "extA_Front",
        SizeX: 306f,
        SizeY: 500f,
        ScaledSizeX: 336.6f,
        ScaledSizeY: 550f,
        DefaultScale: 1.1f,
        ResizeHorizontal: false,
        ResizeVertical: false);

    // 1. Normal structure at default scale 1.1, centered at (2665, 0), edited to scale=1.52
    var startRect = StructureGeometryHelper.CenterRectAt(new Point2Dto(2665f, 0f), 336, 550);
    Assert(StructureGeometryHelper.TryPlanEdit(
            extAFront,
            currentRect: startRect,
            currentDefaultRect: startRect,
            currentScale: 1.1f,
            position: null,
            size: null,
            bounds: null,
            rect: null,
            requestedScale: 1.52f,
            allowNonResizableOverride: false,
            out var editPlan,
            out var editErr) && editPlan is not null,
        $"Edit plan failed: {editErr}");

    Assert(!editPlan!.NeedsDefaultRectRepair, "Clean DefaultRect should not require repair");
    Assert(editPlan.ExpectedFinalRect.Width == 464 && editPlan.ExpectedFinalRect.Height == 760,
        $"Expected 464x760, got {editPlan.ExpectedFinalRect.Width}x{editPlan.ExpectedFinalRect.Height}");
    var editedCenter = BaroGeometry.CenterFromBaroRect(editPlan.ExpectedFinalRect);
    Assert(MathF.Abs(editedCenter.X - 2665f) <= 0.5f && MathF.Abs(editedCenter.Y - 0f) <= 0.5f,
        $"Center must remain (2665, 0), got ({editedCenter.X}, {editedCenter.Y})");

    // 2. Previously corrupted structure (DefaultRect=472x770 at Scale=1.1) edited to scale=1.54 must NOT balloon to 659x1078
    var corruptedRect = StructureGeometryHelper.CenterRectAt(new Point2Dto(2665f, 0f), 472, 770);
    Assert(StructureGeometryHelper.TryPlanEdit(
            extAFront,
            currentRect: corruptedRect,
            currentDefaultRect: corruptedRect,
            currentScale: 1.1f,
            position: null,
            size: null,
            bounds: null,
            rect: null,
            requestedScale: 1.54f,
            allowNonResizableOverride: false,
            out var repairPlan,
            out var repairErr) && repairPlan is not null,
        $"Repair edit plan failed: {repairErr}");

    Assert(repairPlan!.NeedsDefaultRectRepair, "Corrupted DefaultRect must be flagged for repair");
    Assert(repairPlan.NormalizedDefaultRect.Width == 336 && repairPlan.NormalizedDefaultRect.Height == 550,
        $"Expected NormalizedDefaultRect 336x550, got {repairPlan.NormalizedDefaultRect.Width}x{repairPlan.NormalizedDefaultRect.Height}");
    Assert(repairPlan.ExpectedFinalRect.Width == 470 && repairPlan.ExpectedFinalRect.Height == 770,
        $"Expected healed 470x770 (not 659x1078), got {repairPlan.ExpectedFinalRect.Width}x{repairPlan.ExpectedFinalRect.Height}");

    // 3. Previously double-scaled structure already at Scale=1.52 (Rect=642x1050, DefaultRect=465x760) healed by passing scale=1.52
    var doubleScaledRect = new RectDto(2432, 380, 642, 1050);
    var doubleScaledDefault = new RectDto(2432, 380, 465, 760);
    Assert(StructureGeometryHelper.TryPlanEdit(
            extAFront,
            currentRect: doubleScaledRect,
            currentDefaultRect: doubleScaledDefault,
            currentScale: 1.52f,
            position: null,
            size: null,
            bounds: null,
            rect: null,
            requestedScale: 1.52f,
            allowNonResizableOverride: false,
            out var sameScaleHealPlan,
            out var healErr) && sameScaleHealPlan is not null,
        $"Same-scale heal plan failed: {healErr}");

    Assert(sameScaleHealPlan!.NeedsDefaultRectRepair && sameScaleHealPlan.ForceNonResizableRectSync,
        "Same-scale heal must trigger DefaultRect repair and explicit Rect sync");
    Assert(sameScaleHealPlan.ExpectedFinalRect.Width == 464 && sameScaleHealPlan.ExpectedFinalRect.Height == 760,
        $"Expected healed 464x760, got {sameScaleHealPlan.ExpectedFinalRect.Width}x{sameScaleHealPlan.ExpectedFinalRect.Height}");

    return Task.CompletedTask;
});

await RunTestAsync("StructureGeometryHelper enforces ResizeHorizontal/ResizeVertical while allowing translation and overrides (Bug 3)", () =>
{
    var extAFront = new StructureGeometryHelper.PrefabMetrics(
        PrefabId: "extA_Front",
        SizeX: 306f,
        SizeY: 500f,
        ScaledSizeX: 336.6f,
        ScaledSizeY: 550f,
        DefaultScale: 1.1f,
        ResizeHorizontal: false,
        ResizeVertical: false);

    // 1. Spawning non-resizable prefab with stretched bounds must fail by default
    var okStretched = StructureGeometryHelper.TryPlanSpawn(
        extAFront,
        position: null,
        size: null,
        bounds: new BoundsDto(2429f, 2901f, -385f, 385f), // 472 x 770 at default scale 1.1
        rect: null,
        requestedScale: null,
        allowNonResizableOverride: false,
        out _,
        out var stretchErr);
    Assert(!okStretched && stretchErr is not null && stretchErr.Contains("Use the 'scale' parameter for uniform scaling"),
        $"Expected non-resizable rejection with guidance message, got ok={okStretched}, err={stretchErr}");

    // 2. Spawning with bounds matching scaled dimensions (within 2px tolerance) + scale=1.52 must succeed without double-scaling
    Assert(StructureGeometryHelper.TryPlanSpawn(
            extAFront,
            position: null,
            size: null,
            bounds: new BoundsDto(2432f, 2897f, -380f, 380f), // 465 x 760 vs expected 464 x 760 (1px diff <= 2px)
            rect: null,
            requestedScale: 1.52f,
            allowNonResizableOverride: false,
            out var scaledBoundsPlan,
            out var scaledBoundsErr) && scaledBoundsPlan is not null,
        $"Scaled bounds within tolerance should succeed: {scaledBoundsErr}");
    Assert(scaledBoundsPlan!.InitialRect.Width == 336 && scaledBoundsPlan.InitialRect.Height == 550,
        "InitialRect must remain prefab default 336x550");
    Assert(scaledBoundsPlan.ExpectedFinalRect.Width == 464 && scaledBoundsPlan.ExpectedFinalRect.Height == 760,
        "ExpectedFinalRect must use native scaled size 464x760");

    // 3. Explicit allowNonResizableOverride=true permits forced size
    Assert(StructureGeometryHelper.TryPlanSpawn(
            extAFront,
            position: null,
            size: null,
            bounds: new BoundsDto(2429f, 2901f, -385f, 385f), // 472 x 770
            rect: null,
            requestedScale: null,
            allowNonResizableOverride: true,
            out var overridePlan,
            out var overrideErr) && overridePlan is not null,
        $"allowNonResizableOverride=true should succeed: {overrideErr}");
    Assert(overridePlan!.ForceFinalRectAfterScale && overridePlan.ExpectedFinalRect.Width == 472 && overridePlan.ExpectedFinalRect.Height == 770,
        "Override plan must force requested 472x770 rect");

    // 4. Translation-only bounds edit on non-resizable structure must succeed
    var currentRect = new RectDto(2433, 380, 464, 760);
    var defaultRect = new RectDto(2497, 275, 336, 550);
    Assert(StructureGeometryHelper.TryPlanEdit(
            extAFront,
            currentRect: currentRect,
            currentDefaultRect: defaultRect,
            currentScale: 1.52f,
            position: null,
            size: null,
            bounds: new BoundsDto(2468f, 2932f, -330f, 430f), // exact 464x760 shifted by (+35, +50)
            rect: null,
            requestedScale: null,
            allowNonResizableOverride: false,
            out var movePlan,
            out var moveErr) && movePlan is not null,
        $"Translation-only bounds edit must succeed: {moveErr}");
    Assert(movePlan!.ExpectedFinalRect == new RectDto(2468, 430, 464, 760),
        $"Expected translated rect (2468, 430, 464, 760), got {movePlan.ExpectedFinalRect}");

    // 5. Stretching width via bounds on non-resizable structure edit must fail
    var okEditStretch = StructureGeometryHelper.TryPlanEdit(
        extAFront,
        currentRect: currentRect,
        currentDefaultRect: defaultRect,
        currentScale: 1.52f,
        position: null,
        size: null,
        bounds: new BoundsDto(2400f, 3000f, -380f, 380f), // 600 x 760
        rect: null,
        requestedScale: null,
        allowNonResizableOverride: false,
        out _,
        out var editStretchErr);
    Assert(!okEditStretch && editStretchErr is not null && editStretchErr.Contains("Use the 'scale' parameter for uniform scaling"),
        $"Expected edit stretch rejection, got ok={okEditStretch}, err={editStretchErr}");

    // 6. Partially resizable horizontal shell (resizeH=true, resizeV=false)
    var shellH = new StructureGeometryHelper.PrefabMetrics(
        PrefabId: "shellhorizontal",
        SizeX: 256f,
        SizeY: 64f,
        ScaledSizeX: 128f,
        ScaledSizeY: 32f,
        DefaultScale: 0.5f,
        ResizeHorizontal: true,
        ResizeVertical: false);

    // Stretching width=1000 while keeping scaled height=48 (at scale=0.75) succeeds
    Assert(StructureGeometryHelper.TryPlanSpawn(
            shellH,
            position: null,
            size: null,
            bounds: new BoundsDto(-500f, 500f, 200f, 248f), // 1000 x 48
            rect: null,
            requestedScale: 0.75f,
            allowNonResizableOverride: false,
            out var shellPlan,
            out var shellErr) && shellPlan is not null,
        $"Horizontal shell with width=1000, height=48 at scale=0.75 should succeed: {shellErr}");
    Assert(shellPlan!.InitialRect.Width == 1000 && shellPlan.InitialRect.Height == 32,
        $"Expected InitialRect 1000x32 so vertical scales cleanly to 48, got {shellPlan.InitialRect.Width}x{shellPlan.InitialRect.Height}");
    Assert(shellPlan.ExpectedFinalRect.Width == 1000 && shellPlan.ExpectedFinalRect.Height == 48,
        $"Expected FinalRect 1000x48, got {shellPlan.ExpectedFinalRect.Width}x{shellPlan.ExpectedFinalRect.Height}");

    // Stretching vertical height=64 without changing scale fails on shellhorizontal
    var okShellVert = StructureGeometryHelper.TryPlanSpawn(
        shellH,
        position: null,
        size: null,
        bounds: new BoundsDto(-500f, 500f, 200f, 264f), // 1000 x 64 at default scale 0.5 (expected height 32)
        rect: null,
        requestedScale: null,
        allowNonResizableOverride: false,
        out _,
        out var shellVertErr);
    Assert(!okShellVert && shellVertErr is not null && shellVertErr.Contains("resizeVertical=false"),
        $"Expected vertical resize rejection on shellhorizontal, got ok={okShellVert}, err={shellVertErr}");

    // 7. Fully resizable backgroundwall (resizeH=true, resizeV=true) allows any bounds + scale
    var bgWall = new StructureGeometryHelper.PrefabMetrics(
        PrefabId: "backgroundwall",
        SizeX: 128f,
        SizeY: 128f,
        ScaledSizeX: 128f,
        ScaledSizeY: 128f,
        DefaultScale: 1.0f,
        ResizeHorizontal: true,
        ResizeVertical: true);

    Assert(StructureGeometryHelper.TryPlanSpawn(
            bgWall,
            position: null,
            size: null,
            bounds: new BoundsDto(-400f, 400f, -200f, 200f), // 800 x 400
            rect: null,
            requestedScale: 2.0f,
            allowNonResizableOverride: false,
            out var bgPlan,
            out var bgErr) && bgPlan is not null,
        $"Fully resizable backgroundwall should allow arbitrary bounds + scale: {bgErr}");
    Assert(bgPlan!.InitialRect.Width == 800 && bgPlan.InitialRect.Height == 400 &&
           bgPlan.ExpectedFinalRect.Width == 800 && bgPlan.ExpectedFinalRect.Height == 400,
        $"Expected 800x400 unchanged by scale, got {bgPlan.ExpectedFinalRect}");

    return Task.CompletedTask;
});

await RunTestAsync("CoordinateMapper resolves default/mapped/native modes and converts points, bounds, rects, and corners", () =>
{
    var defaultOn = CoordinateMapper.Resolve("default", configMapCoordinatesToOrigin: true, 50000f, 15000f);
    Assert(defaultOn.IsMapped && defaultOn.EffectiveSpace == "mapped", "default with config=true must be mapped");

    var defaultOff = CoordinateMapper.Resolve(null, configMapCoordinatesToOrigin: false, 50000f, 15000f);
    Assert(!defaultOff.IsMapped && defaultOff.EffectiveSpace == "native", "default with config=false must be native");

    var forcedMapped = CoordinateMapper.Resolve("mapped", configMapCoordinatesToOrigin: false, 50000f, 15000f);
    Assert(forcedMapped.IsMapped && forcedMapped.EffectiveSpace == "mapped", "explicit 'mapped' must override config=false");

    var forcedNative = CoordinateMapper.Resolve("native", configMapCoordinatesToOrigin: true, 50000f, 15000f);
    Assert(!forcedNative.IsMapped && forcedNative.EffectiveSpace == "native", "explicit 'native' must override config=true");

    // Round-trip point
    var nativePt = defaultOn.ToNativePoint(new Point2Dto(0f, 0f));
    Assert(nativePt == new Point2Dto(50000f, 15000f), $"Expected (50000,15000), got {nativePt}");
    Assert(defaultOn.FromNativePoint(nativePt) == new Point2Dto(0f, 0f), "Round-trip point must return (0,0)");
    Assert(forcedNative.ToNativePoint(new Point2Dto(123f, -45f)) == new Point2Dto(123f, -45f), "Native mode must be identity");

    // Bounds & partial BoundsFilter
    var nativeBounds = defaultOn.ToNativeBounds(new BoundsDto(-100f, 200f, -50f, 150f));
    Assert(nativeBounds == new BoundsDto(49900f, 50200f, 14950f, 15150f), $"Unexpected native bounds: {nativeBounds}");
    Assert(defaultOn.FromNativeBounds(nativeBounds) == new BoundsDto(-100f, 200f, -50f, 150f), "Bounds round-trip mismatch");

    var nativeFilter = defaultOn.ToNativeBoundsFilter(new BoundsFilter(-100f, null, null, 250f));
    Assert(nativeFilter is { MinX: 49900f, MaxX: null, MinY: null, MaxY: 15250f }, $"Unexpected filter: {nativeFilter}");

    // Rect preserves Width/Height and Y-up top edge
    var mappedRect = new RectDto(-160, 120, 320, 240);
    var nativeRect = defaultOn.ToNativeRect(mappedRect);
    Assert(nativeRect == new RectDto(49840, 15120, 320, 240), $"Unexpected native rect: {nativeRect}");
    Assert(defaultOn.FromNativeRect(nativeRect) == mappedRect, "Rect round-trip mismatch");

    // 4-point corners
    var nativeCorners = BaroGeometry.ComputeRotatedCorners(50000f, 15000f, 100f, 40f);
    var mappedCorners = defaultOn.FromNativeCorners(nativeCorners);
    Assert(mappedCorners.TopLeft == new Point2Dto(-50f, 20f) && mappedCorners.BottomRight == new Point2Dto(50f, -20f),
        $"Unexpected mapped corners: {mappedCorners}");

    // JsonArgHelper.TryGetCoordinateSpace validation
    using var okDoc = JsonDocument.Parse("""{"coordinateSpace":"native"}""");
    Assert(JsonArgHelper.TryGetCoordinateSpace(okDoc.RootElement, out var parsedSpace, out _) && parsedSpace == "native",
        "TryGetCoordinateSpace should parse 'native'");
    using var badDoc = JsonDocument.Parse("""{"coordinateSpace":"world"}""");
    Assert(!JsonArgHelper.TryGetCoordinateSpace(badDoc.RootElement, out _, out _),
        "TryGetCoordinateSpace must reject unknown values");

    return Task.CompletedTask;
});

await RunTestAsync("CoordinateMapper handles Wire.Nodes across default origin, custom origin, and native space", () =>
{
    var hiddenSubPos = new Point2Dto(50000f, 15000f);
    var itemNativePos = new Point2Dto(50100f, 15200f);
    var wireLocalPos = new Point2Dto(100f, 200f); // native - hiddenSubPos

    // Case 1: mapped with origin == HiddenSubPosition (50000, 15000)
    var defaultMapped = CoordinateMapper.Resolve("mapped", true, 50000f, 15000f);
    Assert(defaultMapped.FromWireLocal(wireLocalPos, hiddenSubPos) == new Point2Dto(100f, 200f),
        "When origin==HiddenSubPosition, mapped wire node equals wire_local");

    // Case 2: mapped with CUSTOM origin (48000, 14000) != HiddenSubPosition (50000, 15000)
    var customMapped = CoordinateMapper.Resolve("mapped", true, 48000f, 14000f);
    var expectedMappedItemPos = customMapped.FromNativePoint(itemNativePos); // (2100, 1200)
    Assert(expectedMappedItemPos == new Point2Dto(2100f, 1200f), $"Expected (2100,1200), got {expectedMappedItemPos}");

    // Output wire node must match mapped item.position (2100, 1200), NOT raw wire_local (100, 200)
    var outCustomWireNode = customMapped.FromWireLocal(wireLocalPos, hiddenSubPos);
    Assert(outCustomWireNode == new Point2Dto(2100f, 1200f),
        $"Custom origin FromWireLocal expected (2100,1200), got {outCustomWireNode}");

    // Input nodeSpace="item" in custom mapped space converts (2100, 1200) -> wire_local (100, 200)
    var fromItemSpace = customMapped.NormalizeCustomWireNodesToWireLocal(
        [new Point2Dto(2100f, 1200f), new Point2Dto(2300f, 1200f)],
        hiddenSubPos,
        "item",
        itemNativePos);
    Assert(fromItemSpace[0] == new Point2Dto(100f, 200f) && fromItemSpace[1] == new Point2Dto(300f, 200f),
        $"Custom origin nodeSpace='item' expected (100,200)-(300,200), got {fromItemSpace[0]}-{fromItemSpace[1]}");

    // Input nodeSpace="wire_local" stays raw wire_local even under custom origin
    var fromWireLocalSpace = customMapped.NormalizeCustomWireNodesToWireLocal(
        [new Point2Dto(100f, 200f), new Point2Dto(300f, 200f)],
        hiddenSubPos,
        "wire_local",
        itemNativePos);
    Assert(fromWireLocalSpace[0] == new Point2Dto(100f, 200f) && fromWireLocalSpace[1] == new Point2Dto(300f, 200f),
        "nodeSpace='wire_local' must remain unchanged");

    // Input nodeSpace="auto" under custom origin distinguishes mapped (2100, 1200) vs raw wire_local (100, 200)
    var autoFromMapped = customMapped.NormalizeCustomWireNodesToWireLocal(
        [new Point2Dto(2100f, 1200f), new Point2Dto(2300f, 1200f)],
        hiddenSubPos,
        "auto",
        itemNativePos);
    Assert(autoFromMapped[0] == new Point2Dto(100f, 200f) && autoFromMapped[1] == new Point2Dto(300f, 200f),
        $"Custom origin nodeSpace='auto' misclassified mapped input: got {autoFromMapped[0]}");

    var autoFromWireLocal = customMapped.NormalizeCustomWireNodesToWireLocal(
        [new Point2Dto(100f, 200f), new Point2Dto(300f, 200f)],
        hiddenSubPos,
        "auto",
        itemNativePos);
    Assert(autoFromWireLocal[0] == new Point2Dto(100f, 200f) && autoFromWireLocal[1] == new Point2Dto(300f, 200f),
        $"Custom origin nodeSpace='auto' misclassified wire_local input: got {autoFromWireLocal[0]}");

    // Case 3: native space
    var nativeMapper = CoordinateMapper.Resolve("native", true, 50000f, 15000f);
    Assert(nativeMapper.FromWireLocal(wireLocalPos, hiddenSubPos) == itemNativePos,
        "Native FromWireLocal must return native world coords");
    var nativeItemInput = nativeMapper.NormalizeCustomWireNodesToWireLocal(
        [itemNativePos, new Point2Dto(50300f, 15200f)],
        hiddenSubPos,
        "item",
        itemNativePos);
    Assert(nativeItemInput[0] == wireLocalPos && nativeItemInput[1] == new Point2Dto(300f, 200f),
        $"Native nodeSpace='item' expected wire_local (100,200)-(300,200), got {nativeItemInput[0]}");

    return Task.CompletedTask;
});

await RunTestAsync("ItemSpawnGeometryHelper plans resizable item size/height and enforces axis constraints", () =>
{
    var ladder = new ItemSpawnGeometryHelper.ItemPrefabMetrics(
        PrefabId: "ladder",
        SizeX: 48f,
        SizeY: 120f,
        DefaultScale: 1.0f,
        MinScale: 0.5f,
        MaxScale: 2.0f,
        ResizeHorizontal: false,
        ResizeVertical: true);

    var targetPos = new Point2Dto(100f, 200f);

    // 1. Stretching ladder vertically with height=320 succeeds and centers at targetPos
    Assert(ItemSpawnGeometryHelper.TryPlanSpawn(
        ladder, targetPos, requestedWidth: null, requestedHeight: 320f, requestedScale: null,
        allowNonResizableOverride: false, out var plan1, out var err1), $"Unexpected error: {err1}");
    Assert(plan1 is not null && plan1.UseRectConstructor, "Expected rect constructor when height is specified");
    Assert(plan1!.InitialRect.Width == 48 && plan1.InitialRect.Height == 320,
        $"Expected initial 48x320, got {plan1.InitialRect.Width}x{plan1.InitialRect.Height}");
    Assert(plan1.ExpectedFinalRect == new RectDto(76, 360, 48, 320),
        $"Expected centered rect (76,360,48,320), got {plan1.ExpectedFinalRect}");
    Assert(!plan1.NeedsScaleAssignment && !plan1.ForceFinalRectAfterScale, "No scale or force override expected");

    // 2. Passing default width alongside height=320 passes within 2px tolerance
    Assert(ItemSpawnGeometryHelper.TryPlanSpawn(
        ladder, targetPos, requestedWidth: 49f, requestedHeight: 320f, requestedScale: null,
        allowNonResizableOverride: false, out var plan2, out var err2), $"Unexpected error: {err2}");
    Assert(plan2!.ExpectedFinalRect.Width == 48 && plan2.ExpectedFinalRect.Height == 320,
        $"Non-resizable width should stay at 48, got {plan2.ExpectedFinalRect.Width}");

    // 3. Attempting to stretch ladder horizontally without override is rejected
    var rejected = !ItemSpawnGeometryHelper.TryPlanSpawn(
        ladder, targetPos, requestedWidth: 120f, requestedHeight: 320f, requestedScale: null,
        allowNonResizableOverride: false, out _, out var err3);
    Assert(rejected && err3 is not null && err3.Contains("resizeHorizontal=false", StringComparison.Ordinal),
        $"Expected resizeHorizontal rejection error, got: {err3}");

    // 4. allowNonResizableOverride=true forces final width while keeping defaultRect clean
    Assert(ItemSpawnGeometryHelper.TryPlanSpawn(
        ladder, targetPos, requestedWidth: 120f, requestedHeight: 320f, requestedScale: null,
        allowNonResizableOverride: true, out var plan4, out var err4), $"Unexpected error: {err4}");
    Assert(plan4!.InitialRect.Width == 48 && plan4.ExpectedFinalRect.Width == 120 && plan4.ForceFinalRectAfterScale,
        $"Expected clean initial width 48 with forced final width 120, got {plan4}");

    // 5. Combining height=320 + scale=1.5 scales width cleanly without double-scaling height
    Assert(ItemSpawnGeometryHelper.TryPlanSpawn(
        ladder, targetPos, requestedWidth: null, requestedHeight: 320f, requestedScale: 1.5f,
        allowNonResizableOverride: false, out var plan5, out var err5), $"Unexpected error: {err5}");
    Assert(plan5!.InitialRect.Width == 48 && plan5.InitialRect.Height == 320,
        $"Expected initial 48x320 before scale, got {plan5.InitialRect}");
    Assert(plan5.ExpectedFinalRect.Width == 72 && plan5.ExpectedFinalRect.Height == 320 && plan5.NeedsScaleAssignment,
        $"Expected final 72x320 after scale=1.5, got {plan5.ExpectedFinalRect}");
    var finalCenter = BaroGeometry.CenterFromBaroRect(plan5.ExpectedFinalRect);
    Assert(MathF.Abs(finalCenter.X - targetPos.X) <= 0.5f && MathF.Abs(finalCenter.Y - targetPos.Y) <= 0.5f,
        $"Expected recentered at {targetPos}, got {finalCenter}");

    // 6. Non-resizable item rejects explicit height change, but accepts scale-only
    var junctionBox = new ItemSpawnGeometryHelper.ItemPrefabMetrics(
        PrefabId: "junctionbox",
        SizeX: 100f,
        SizeY: 120f,
        DefaultScale: 1.0f,
        MinScale: 0.5f,
        MaxScale: 2.0f,
        ResizeHorizontal: false,
        ResizeVertical: false);
    Assert(!ItemSpawnGeometryHelper.TryPlanSpawn(
        junctionBox, targetPos, requestedWidth: null, requestedHeight: 200f, requestedScale: null,
        allowNonResizableOverride: false, out _, out var err6) &&
        err6 is not null && err6.Contains("resizeVertical=false", StringComparison.Ordinal),
        $"Expected resizeVertical rejection for junctionbox, got: {err6}");

    Assert(ItemSpawnGeometryHelper.TryPlanSpawn(
        junctionBox, targetPos, requestedWidth: null, requestedHeight: null, requestedScale: 1.2f,
        allowNonResizableOverride: false, out var plan7, out var err7), $"Unexpected error: {err7}");
    Assert(!plan7!.UseRectConstructor && plan7.NeedsScaleAssignment &&
           plan7.ExpectedFinalRect.Width == 120 && plan7.ExpectedFinalRect.Height == 144,
        $"Expected scale-only junctionbox 120x144, got {plan7}");

    return Task.CompletedTask;
});

await RunTestAsync("SubDiagnosticsAnalyzer checks BALLAST_MISSING_PUMP per linkedTo logical room", () =>
{
    var snapshot = new SubDiagnosticsAnalyzer.Snapshot(
        SubmarineName: "SteppedBallastSub",
        PowerNodes: [],
        PowerEdges: [],
        WireIssues: [],
        Hulls:
        [
            // Main dry cabin
            new SubDiagnosticsAnalyzer.HullDiagInfo(10, "Command", 8000f, 1, IsBallast: false, HasPump: false),
            // Stepped ballast room A: #83 (has pump) linked to #84 (no pump, even asymmetric link & IsBallast=false on #84)
            new SubDiagnosticsAnalyzer.HullDiagInfo(83, "roomname.ballast", 600f, 1, IsBallast: true, HasPump: true, LinkedHullIds: [84]),
            new SubDiagnosticsAnalyzer.HullDiagInfo(84, "roomname.ballast", 400f, 1, IsBallast: false, HasPump: false),
            // Stepped ballast room B: #88 + #89 linked, NEITHER has a pump -> should emit 1 logical-room error
            new SubDiagnosticsAnalyzer.HullDiagInfo(88, "roomname.ballast", 500f, 1, IsBallast: true, HasPump: false, LinkedHullIds: [89]),
            new SubDiagnosticsAnalyzer.HullDiagInfo(89, "roomname.ballast", 500f, 1, IsBallast: true, HasPump: false, LinkedHullIds: [88]),
            // Standalone unlinked ballast hull #95 without pump -> should emit 1 hull error
            new SubDiagnosticsAnalyzer.HullDiagInfo(95, "roomname.ballast", 200f, 1, IsBallast: true, HasPump: false)
        ],
        Gaps: [],
        Doors: [],
        Lights: []);

    var report = SubDiagnosticsAnalyzer.Analyze(snapshot, new SubDiagnosticsAnalyzer.Options(
        EnabledChecks: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ballast" }));

    var ballastCat = report.Categories.Single(c => c.Category == "ballast");
    var missingPumpIssues = ballastCat.Issues.Where(i => i.Code == "BALLAST_MISSING_PUMP").ToList();

    Assert(missingPumpIssues.Count == 2,
        $"Expected exactly 2 BALLAST_MISSING_PUMP issues (#88+#89 logical room and #95), got {missingPumpIssues.Count}: " +
        string.Join(" | ", missingPumpIssues.Select(i => i.Message)));

    // #83+#84 must NOT trigger BALLAST_MISSING_PUMP
    Assert(missingPumpIssues.All(i => i.HullId != 83 && i.HullId != 84),
        "Linked ballast room #83+#84 has a pump in #83 and must not report BALLAST_MISSING_PUMP.");

    // #88+#89 must report once mentioning both #88 and #89
    var roomBIssue = missingPumpIssues.Single(i => i.HullId == 88);
    Assert(roomBIssue.Message.Contains("#88", StringComparison.Ordinal) &&
           roomBIssue.Message.Contains("#89", StringComparison.Ordinal),
        $"Expected logical room message listing #88 and #89, got: {roomBIssue.Message}");

    // #95 reports as single hull
    var hull95Issue = missingPumpIssues.Single(i => i.HullId == 95);
    Assert(hull95Issue.Message.Contains("#95", StringComparison.Ordinal),
        $"Expected single hull message for #95, got: {hull95Issue.Message}");

    // Verify combined ballastVolume includes #84 (600 + 400 + 500 + 500 + 200 = 2200)
    var metricsJson = JsonSerializer.SerializeToElement(report.Metrics);
    var ballastVol = metricsJson.GetProperty("ballastVolume").GetDouble();
    Assert(Math.Abs(ballastVol - 2200.0) < 0.01,
        $"Expected ballastVolume=2200 (including linked #84), got {ballastVol}");

    return Task.CompletedTask;
});

await RunTestAsync("PropertyInspectionPolicy scopes, noise filtering, enum truncation, and write authorization", () =>
{
    // Scope resolution precedence
    Assert(PropertyInspectionPolicy.ResolvePropertyScope(null, null) == "editable", "Default scope should be editable.");
    Assert(PropertyInspectionPolicy.ResolvePropertyScope(null, true) == "editable", "onlyInGameEditable=true -> editable.");
    Assert(PropertyInspectionPolicy.ResolvePropertyScope(null, false) == "all", "onlyInGameEditable=false -> all.");
    Assert(PropertyInspectionPolicy.ResolvePropertyScope("serializable", true) == "serializable", "Explicit propertyScope overrides onlyInGameEditable.");
    Assert(PropertyInspectionPolicy.ResolvePropertyScope("SERIALIZABLE", false) == "serializable", "propertyScope is case-insensitive.");

    // Scope inclusion rules
    Assert(!PropertyInspectionPolicy.ShouldIncludeProperty("editable", "ScriptSource", typeof(string), isEditable: false, isSaveableSerializable: true, hasAnySerializeAttribute: true),
        "editable scope must exclude [Serialize]-only ScriptSource.");
    Assert(PropertyInspectionPolicy.ShouldIncludeProperty("serializable", "ScriptSource", typeof(string), isEditable: false, isSaveableSerializable: true, hasAnySerializeAttribute: true),
        "serializable scope must include saveable [Serialize] ScriptSource.");
    Assert(!PropertyInspectionPolicy.ShouldIncludeProperty("serializable", "AllowUIOverlap", typeof(bool), isEditable: false, isSaveableSerializable: false, hasAnySerializeAttribute: true),
        "serializable scope must exclude IsPropertySaveable.No prefab boilerplate.");
    Assert(PropertyInspectionPolicy.ShouldIncludeProperty("all", "IsCompiledOk", typeof(bool), isEditable: false, isSaveableSerializable: false, hasAnySerializeAttribute: false),
        "all scope must keep scalar diagnostic properties like IsCompiledOk.");
    Assert(!PropertyInspectionPolicy.ShouldIncludeProperty("all", "GuiFrame", typeof(object), isEditable: false, isSaveableSerializable: false, hasAnySerializeAttribute: false),
        "all scope must filter out GuiFrame.");
    Assert(!PropertyInspectionPolicy.ShouldIncludeProperty("all", "ActiveHUDs", typeof(List<object>), isEditable: false, isSaveableSerializable: false, hasAnySerializeAttribute: false),
        "all scope must filter out ActiveHUDs collection.");
    Assert(!PropertyInspectionPolicy.ShouldIncludeProperty("all", "SomeList", typeof(List<string>), isEditable: false, isSaveableSerializable: false, hasAnySerializeAttribute: false),
        "all scope must filter out arbitrary unannotated collection properties.");

    // Enum metadata truncation
    var (smallVals, smallNote) = PropertyInspectionPolicy.FormatEnumMetadata(typeof(DayOfWeek), includeEnumValues: true);
    Assert(smallVals is { Length: 7 } && smallNote is null, "Small enum (<=15) should include all values without note.");

    var (largeVals, largeNote) = PropertyInspectionPolicy.FormatEnumMetadata(typeof(ConsoleKey), includeEnumValues: true);
    Assert(largeVals is null && largeNote is not null && largeNote.Contains("ConsoleKey", StringComparison.Ordinal),
        $"Large enum (>15) should omit values and include note, got note={largeNote}");

    var (disabledVals, disabledNote) = PropertyInspectionPolicy.FormatEnumMetadata(typeof(DayOfWeek), includeEnumValues: false);
    Assert(disabledVals is null && disabledNote is null, "includeEnumValues=false should suppress enum values and note.");

    // Write authorization
    Assert(PropertyInspectionPolicy.CanWriteProperty(isEditable: false, isExplicitlyReadOnlyEditable: false, hasSerializeAttribute: true, allowSerializable: true, allowNonEditable: false, out _),
        "[Serialize] property should be writable by default when allowSerializable=true.");
    Assert(!PropertyInspectionPolicy.CanWriteProperty(isEditable: false, isExplicitlyReadOnlyEditable: false, hasSerializeAttribute: true, allowSerializable: false, allowNonEditable: false, out var serReason) &&
           serReason is not null && serReason.Contains("allowSerializable", StringComparison.Ordinal),
        "[Serialize] property should be blocked when allowSerializable=false.");
    Assert(!PropertyInspectionPolicy.CanWriteProperty(isEditable: false, isExplicitlyReadOnlyEditable: true, hasSerializeAttribute: true, allowSerializable: true, allowNonEditable: false, out var roReason) &&
           roReason is not null && roReason.Contains("ReadOnly", StringComparison.Ordinal),
        "[Editable(ReadOnly=true)] must still require allowNonEditable=true.");
    Assert(!PropertyInspectionPolicy.CanWriteProperty(isEditable: false, isExplicitlyReadOnlyEditable: false, hasSerializeAttribute: false, allowSerializable: true, allowNonEditable: false, out _),
        "Unannotated internal property must be blocked unless allowNonEditable=true.");
    Assert(PropertyInspectionPolicy.CanWriteProperty(isEditable: false, isExplicitlyReadOnlyEditable: false, hasSerializeAttribute: false, allowSerializable: true, allowNonEditable: true, out _),
        "allowNonEditable=true should permit internal writable properties.");

    return Task.CompletedTask;
});

await RunTestAsync("PropertyClampDetector detects engine clamps without false positives", () =>
{
    var vecClamp = PropertyClampDetector.Check("0,-120", "0,-100");
    Assert(vecClamp.IsClamped && vecClamp.Warning is not null &&
           vecClamp.Warning.Contains("0,-120", StringComparison.Ordinal) &&
           vecClamp.Warning.Contains("0,-100", StringComparison.Ordinal),
        $"Expected clamp warning for DetectOffset, got: {vecClamp}");

    var vecClose = PropertyClampDetector.Check("0,-100", "0,-100.0001");
    Assert(!vecClose.IsClamped, "Tiny float delta in Vector2 should not trigger clamp warning.");

    var numClamp = PropertyClampDetector.Check(500f, 100f);
    Assert(numClamp.IsClamped && numClamp.Warning is not null, "Float clamping 500 -> 100 should trigger warning.");

    var numClose = PropertyClampDetector.Check(0.3f, 0.30000001f);
    Assert(!numClose.IsClamped, "Float precision noise should not trigger clamp warning.");

    var crlf = PropertyClampDetector.Check("line1\r\nline2", "line1\nline2");
    Assert(!crlf.IsClamped, "CRLF -> LF normalization must not falsely flag as clamped.");

    var strTrunc = PropertyClampDetector.Check("very_long_output", "very_long");
    Assert(strTrunc.IsClamped, "String truncation must be flagged as clamped.");

    var idCase = PropertyClampDetector.Check("HullTag", "hulltag", ignoreCase: true);
    Assert(!idCase.IsClamped, "Case-insensitive Identifier must not falsely flag as clamped.");

    var tagsReordered = PropertyClampDetector.Check("med, oxygen, diving", "diving,med,OXYGEN", ignoreCase: true, unorderedCommaSet: true);
    Assert(!tagsReordered.IsClamped, "Reordered comma-separated Tags set must not falsely flag as clamped.");

    var tagsDropped = PropertyClampDetector.Check("med,oxygen", "med", ignoreCase: true, unorderedCommaSet: true);
    Assert(tagsDropped.IsClamped, "Dropped tag in comma-separated Tags set must flag as clamped.");

    return Task.CompletedTask;
});

await RunTestAsync("PropertyInspectionPolicy.TryBuildPlcLogicHint reflects ProgrammableLogicComponent state", () =>
{
    var okPlc = new ProgrammableLogicComponent
    {
        IsCompiledOk = true,
        LastCompileErrorText = "",
        AlwaysTick = true,
        ScriptSource = "let a = in1;\nout1 = a;\nout2 = !a;",
        InstructionCount = 42,
        InputPinCount = 12,
        OutputPinCount = 12
    };
    var okHint = PropertyInspectionPolicy.TryBuildPlcLogicHint(okPlc);
    Assert(okHint == "plc: compiled=ok, alwaysTick=true, lines=3, inst=42", $"Unexpected ok PLC hint: {okHint}");

    var errPlc = new ProgrammableLogicComponent
    {
        IsCompiledOk = false,
        LastCompileErrorText = "(2,5): unexpected token\nnear EOF",
        ScriptSource = "line1\nline2"
    };
    var errHint = PropertyInspectionPolicy.TryBuildPlcLogicHint(errPlc);
    Assert(errHint is not null && errHint.Contains("compiled=error", StringComparison.Ordinal) &&
           errHint.Contains("(2,5): unexpected token", StringComparison.Ordinal) &&
           errHint.Contains("lines=2", StringComparison.Ordinal),
        $"Unexpected error PLC hint: {errHint}");

    var emptyPlc = new ProgrammableLogicComponent
    {
        IsCompiledOk = true,
        ScriptSource = "",
        InputPinCount = 12,
        OutputPinCount = 12
    };
    var emptyHint = PropertyInspectionPolicy.TryBuildPlcLogicHint(emptyPlc);
    Assert(emptyHint == "plc: empty, pins=12in/12out", $"Unexpected empty PLC hint: {emptyHint}");

    var diag = PropertyInspectionPolicy.TryBuildPlcDiagnostic(okPlc);
    Assert(diag is not null && diag.IsCompiledOk == true && diag.CompileSummary == "OK | Regs 4/256 | Inst 42/1024 | 60Hz Active",
        $"Unexpected PLC diagnostic summary: {diag}");

    Assert(PropertyInspectionPolicy.TryBuildPlcLogicHint(new object()) is null, "Non-PLC component should return null.");

    return Task.CompletedTask;
});

await RunTestAsync("McpToolCallResult.Json uses compact UTF-8 without Chinese unicode escaping", () =>
{
    var res = McpToolCallResult.Json(new { name = "按键门", count = 3 });
    var text = res.Content[0].Text!;
    Assert(text == "{\"name\":\"按键门\",\"count\":3}", $"Expected compact unescaped UTF-8 JSON, got: {text}");
    Assert(!text.Contains("\\u", StringComparison.Ordinal), "Chinese characters must not be \\uXXXX escaped.");
    Assert(!text.Contains('\n'), "JSON output must not contain pretty-print newlines.");
    return Task.CompletedTask;
});

await RunTestAsync("PropertyValueConverter.ParseXmlDefaultValue parses typed XML defaults", () =>
{
    Assert(PropertyValueConverter.ParseXmlDefaultValue("true", typeof(bool)) is true, "Expected bool true.");
    Assert(PropertyValueConverter.ParseXmlDefaultValue("false", typeof(bool)) is false, "Expected bool false.");
    Assert(PropertyValueConverter.ParseXmlDefaultValue("100", typeof(float)) is float f && MathF.Abs(f - 100f) < 1e-5f,
        "Expected float 100.");
    Assert(PropertyValueConverter.ParseXmlDefaultValue("42", typeof(int)) is 42, "Expected int 42.");
    Assert(PropertyValueConverter.ParseXmlDefaultValue("friday", typeof(DayOfWeek)) is "Friday",
        "Expected canonical enum string 'Friday'.");
    Assert(PropertyValueConverter.ParseXmlDefaultValue("0,-100", typeof(string)) is "0,-100",
        "Expected string preserved.");
    return Task.CompletedTask;
});

await RunTestAsync("PrefabSearchFilter supports entityType='assembly'", () =>
{
    var catalog = new List<PrefabSearchFilter.PrefabSummary>
    {
        new("door", "Door", "Door", "Structure", [], [], 32, 128, 1f, false, false, false, false, true, EntityType: "item"),
        new("autodoor_plc", "Auto Door PLC", "Auto Door PLC", "Misc", [], [], 180, 160, 1f, false, false, false, true, false, EntityType: "assembly")
    };
    var res = PrefabSearchFilter.Execute(catalog, new PrefabSearchFilter.Criteria(Query: "autodoor", EntityType: "assembly"));
    Assert(res.TotalMatched == 1 && res.Prefabs[0].PrefabId == "autodoor_plc" && res.Prefabs[0].EntityType == "assembly",
        $"Expected assembly match, got {res.TotalMatched}");
    return Task.CompletedTask;
});

await RunTestAsync("CompactFloatJsonConverter and global WhenWritingNull shrink JSON while preserving precision", () =>
{
    var res = McpToolCallResult.Json(new
    {
        px = 123.456789f,
        exactInt = 100.00001f,
        spriteDepth = 0.805f,
        smallScale = 0.025f,
        tinyNoise = 1e-8f,
        negZero = -0.0f,
        nanVal = float.NaN,
        infVal = float.PositiveInfinity,
        omitted = (string?)null
    });
    var text = res.Content[0].Text!;
    Assert(!text.Contains("\"omitted\"", StringComparison.Ordinal), $"Null property must be omitted: {text}");
    Assert(text.Contains("\"px\":123.46", StringComparison.Ordinal), $"Pixel float should round to 2 decimals: {text}");
    Assert(text.Contains("\"exactInt\":100,", StringComparison.Ordinal), $"Whole float should omit decimal point: {text}");
    Assert(text.Contains("\"spriteDepth\":0.805", StringComparison.Ordinal), $"Sub-unit spriteDepth precision must be preserved: {text}");
    Assert(text.Contains("\"smallScale\":0.025", StringComparison.Ordinal), $"Small sub-unit float must preserve 4 decimals: {text}");
    Assert(text.Contains("\"tinyNoise\":0,", StringComparison.Ordinal), $"Sub-1e-6 noise should snap to 0: {text}");
    Assert(text.Contains("\"negZero\":0,", StringComparison.Ordinal), $"Negative zero should serialize as 0: {text}");
    Assert(text.Contains("\"nanVal\":\"NaN\"", StringComparison.Ordinal), $"NaN float should stringify safely: {text}");
    Assert(text.Contains("\"infVal\":\"Infinity\"", StringComparison.Ordinal), $"Infinity float should stringify safely: {text}");
    return Task.CompletedTask;
});

await RunTestAsync("McpHttpServer supports HTTP/1.1 Keep-Alive and chunked transfer on a single TCP connection", async () =>
{
    var port = GetFreePort();
    var registry = new McpToolRegistry();
    registry.Register(new DelegateMcpTool(
        name: "ping_tool",
        description: "Returns pong.",
        handler: (_, _) => Task.FromResult(McpToolCallResult.Json(new { pong = true }))));

    using var server = new McpHttpServer(registry, new McpServerOptions
    {
        Host = "127.0.0.1",
        Port = port,
        EndpointPath = "/mcp",
        ServerInfo = new McpServerInfo { Name = "ka-test", Version = "0.1.0" }
    });
    server.Start();

    static async Task<(int Status, string Body, string RawHeaders)> ReadHttpResponseAsync(NetworkStream stream)
    {
        var buf = new MemoryStream();
        var tmp = new byte[4096];
        var headerEnd = -1;
        while (headerEnd < 0)
        {
            var n = await stream.ReadAsync(tmp);
            if (n == 0) throw new EndOfStreamException("Unexpected EOF while reading headers.");
            buf.Write(tmp, 0, n);
            var arr = buf.GetBuffer();
            var len = (int)buf.Length;
            for (var i = 0; i <= len - 4; i++)
            {
                if (arr[i] == '\r' && arr[i + 1] == '\n' && arr[i + 2] == '\r' && arr[i + 3] == '\n')
                {
                    headerEnd = i;
                    break;
                }
            }
        }

        var headerStr = Encoding.ASCII.GetString(buf.GetBuffer(), 0, headerEnd);
        var statusLine = headerStr.Split("\r\n")[0];
        var statusCode = int.Parse(statusLine.Split(' ')[1]);
        var contentLength = 0;
        foreach (var line in headerStr.Split("\r\n").Skip(1))
        {
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
            {
                contentLength = int.Parse(line["Content-Length:".Length..].Trim());
            }
        }

        var bodyStart = headerEnd + 4;
        while ((int)buf.Length - bodyStart < contentLength)
        {
            var n = await stream.ReadAsync(tmp);
            if (n == 0) throw new EndOfStreamException("Unexpected EOF while reading body.");
            buf.Write(tmp, 0, n);
        }

        var body = Encoding.UTF8.GetString(buf.GetBuffer(), bodyStart, contentLength);
        return (statusCode, body, headerStr);
    }

    try
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        using var stream = tcp.GetStream();

        // Request 1: GET /health (keep-alive default in HTTP/1.1)
        var req1 = Encoding.ASCII.GetBytes("GET /health HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n");
        await stream.WriteAsync(req1);
        var (s1, b1, h1) = await ReadHttpResponseAsync(stream);
        Assert(s1 == 200 && b1.Contains("\"toolsCount\":1", StringComparison.Ordinal), $"Req 1 failed: {s1} {b1}");
        Assert(h1.Contains("Connection: keep-alive", StringComparison.OrdinalIgnoreCase), $"Expected keep-alive header: {h1}");

        // Request 2 on SAME socket: POST /mcp tools/list
        var body2 = """{"jsonrpc":"2.0","id":10,"method":"tools/list"}""";
        var req2 = Encoding.UTF8.GetBytes(
            $"POST /mcp HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(body2)}\r\n\r\n{body2}");
        await stream.WriteAsync(req2);
        var (s2, b2, _) = await ReadHttpResponseAsync(stream);
        Assert(s2 == 200 && b2.Contains("ping_tool", StringComparison.Ordinal), $"Req 2 on kept-alive socket failed: {s2} {b2}");

        // Request 3 on SAME socket: chunked POST /mcp tools/call with Connection: close
        var body3 = """{"jsonrpc":"2.0","id":11,"method":"tools/call","params":{"name":"ping_tool"}}""";
        var body3Bytes = Encoding.UTF8.GetBytes(body3);
        var chunkedReq = $"POST /mcp HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Type: application/json\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n{body3Bytes.Length:X}\r\n{body3}\r\n0\r\n\r\n";
        await stream.WriteAsync(Encoding.UTF8.GetBytes(chunkedReq));
        var (s3, b3, h3) = await ReadHttpResponseAsync(stream);
        Assert(s3 == 200 && b3.Contains("pong", StringComparison.Ordinal), $"Req 3 chunked failed: {s3} {b3}");
        Assert(h3.Contains("Connection: close", StringComparison.OrdinalIgnoreCase), $"Expected Connection: close on Req 3: {h3}");
    }
    finally
    {
        server.Stop();
    }
});

await RunTestAsync("McpUndoStack invokes onBatchUndone once and caps returned Details/Errors", () =>
{
    var stack = new McpUndoStack(maxEntries: 10);
    var batchHookCalls = 0;
    var actions = new List<IMcpUndoAction>();
    for (var i = 0; i < 35; i++)
    {
        var idx = i;
        actions.Add(new DelegateUndoAction($"act_{idx}", () => new UndoActionOutcome(true, $"done_{idx}")));
    }

    stack.Push("test_tool", "35 actions", "Sub#1", actions, onBatchUndone: () => batchHookCalls++);
    Assert(stack.TryUndo(1, "Sub#1", out var undone, out _), "Undo should succeed.");
    Assert(batchHookCalls == 1, $"Expected onBatchUndone called once, got {batchHookCalls}.");
    Assert(undone[0].Succeeded == 35, $"Expected 35 succeeded, got {undone[0].Succeeded}.");
    Assert(undone[0].Details is { Count: 20 } && undone[0].DetailsTruncated == true,
        $"Expected Details capped at 20 with DetailsTruncated=true, got count={undone[0].Details?.Count}, trunc={undone[0].DetailsTruncated}.");
    Assert(undone[0].Errors is null, "Empty Errors list should be null for compact JSON.");
    return Task.CompletedTask;
});

await RunTestAsync("PropertyValueConverter.TryParseColorString and truncated enum error hints work cleanly", () =>
{
    Assert(PropertyValueConverter.TryParseColorString("#11223344", out var hex, out _) &&
           hex == new RgbaColor(0x11, 0x22, 0x33, 0x44), "TryParseColorString hex8 mismatch.");
    Assert(PropertyValueConverter.TryParseColorString("10, 20, 30", out var rgb, out _) &&
           rgb == new RgbaColor(10, 20, 30, 255), "TryParseColorString rgb mismatch.");

    using var badEnumDoc = JsonDocument.Parse("\"NotAKey\"");
    Assert(!PropertyValueConverter.TryConvertScalarOrEnum(badEnumDoc.RootElement, typeof(ConsoleKey), out _, out var err) &&
           err is not null && err.Contains("more)", StringComparison.Ordinal),
        $"Large enum error hint should be truncated with '(+N more)', got: {err}");
    return Task.CompletedTask;
});

await RunTestAsync("HullLayoutAnalyzer supports onlyMultiHull and includeEquipmentComponents=false", () =>
{
    var rooms = HullLayoutAnalyzer.BuildLogicalRooms(
    [
        new LogicalRoomInput(1, "roomname.command", "Command", 50000, BaroGeometry.FromBaroRect(0, 100, 100, 100), [], ["command"]),
        new LogicalRoomInput(2, "roomname.ballast", "Ballast", 30000, BaroGeometry.FromBaroRect(0, 0, 100, 100), [3], ["ballast"]),
        new LogicalRoomInput(3, "", "", 20000, BaroGeometry.FromBaroRect(100, 0, 100, 100), [2], ["ballast"])
    ], onlyMultiHull: true);
    Assert(rooms.Count == 1 && rooms[0].PrimaryHullId == 2 && rooms[0].HullIds.Count == 2,
        $"Expected only 1 multi-hull room, got {rooms.Count}");

    var inferred = HullLayoutAnalyzer.InferFunctionsAndEquipment(
        roomName: "roomname.command",
        isWetRoom: false,
        isAirlock: false,
        hasExternalDoorGap: false,
        items: [new HullEquipmentInput(101, "Nav Terminal", "navterminal", [], ["Steering", "Sonar"], false)],
        includeEquipmentComponents: false);
    Assert(inferred.KeyEquipment.Count == 1 && inferred.KeyEquipment[0].Components is null,
        "Expected keyEquipment.Components to be null when includeEquipmentComponents=false.");
    return Task.CompletedTask;
});

await RunTestAsync("MainThreadDispatcher.DrainPending respects frame time budget and drains remaining next tick", async () =>
{
    using var dispatcher = new MainThreadDispatcher(TimeSpan.FromSeconds(5));
    var executed = 0;
    var t1 = dispatcher.InvokeAsync(() => { Thread.Sleep(15); Interlocked.Increment(ref executed); return 1; });
    var t2 = dispatcher.InvokeAsync(() => { Interlocked.Increment(ref executed); return 2; });
    var t3 = dispatcher.InvokeAsync(() => { Interlocked.Increment(ref executed); return 3; });

    // Budget 2ms: must execute at least t1, then defer t2 & t3 to subsequent ticks
    var drained1 = dispatcher.DrainPending(maxActionsPerTick: 64, maxBudgetMs: 2.0);
    Assert(drained1 == 1, $"Expected 1 action drained within 2ms budget, got {drained1}.");
    Assert(Volatile.Read(ref executed) == 1 && !t2.IsCompleted, "t1 should execute while t2 stays queued for next tick.");

    var drained2 = dispatcher.DrainPending(maxActionsPerTick: 64, maxBudgetMs: 100.0);
    Assert(drained2 == 2, $"Expected remaining 2 actions drained on next tick, got {drained2}.");
    Assert(await t1 == 1 && await t2 == 2 && await t3 == 3, "All dispatched tasks must return expected values.");
});

await RunTestAsync("McpToolRegistry caches sorted tool definitions and invalidates on mutation", () =>
{
    var reg = new McpToolRegistry();
    reg.Register(new DelegateMcpTool("z_tool", "Z", (_, _) => Task.FromResult(McpToolCallResult.Text("z"))));
    reg.Register(new DelegateMcpTool("a_tool", "A", (_, _) => Task.FromResult(McpToolCallResult.Text("a"))));

    var list1 = reg.ListDefinitions();
    var list2 = reg.ListDefinitions();
    Assert(ReferenceEquals(list1, list2), "Consecutive ListDefinitions calls must reuse cached array.");
    Assert(list1.Count == 2 && list1[0].Name == "a_tool" && list1[1].Name == "z_tool", "Cached list must be sorted.");

    reg.Register(new DelegateMcpTool("m_tool", "M", (_, _) => Task.FromResult(McpToolCallResult.Text("m"))));
    var list3 = reg.ListDefinitions();
    Assert(!ReferenceEquals(list1, list3) && list3.Count == 3 && list3[1].Name == "m_tool", "Register must invalidate cache.");

    reg.Unregister("m_tool");
    var list4 = reg.ListDefinitions();
    Assert(list4.Count == 2, "Unregister must invalidate cache.");
    return Task.CompletedTask;
});

Console.WriteLine(failures == 0 ? "ALL TESTS PASSED." : $"{failures} TEST(S) FAILED.");
return failures == 0 ? 0 : 1;

internal sealed class ProgrammableLogicComponent
{
    public bool IsCompiledOk { get; init; }
    public string LastCompileErrorText { get; init; } = string.Empty;
    public string CompileSummary { get; init; } = "OK | Regs 4/256 | Inst 42/1024 | 60Hz Active";
    public bool AlwaysTick { get; init; }
    public string ScriptSource { get; init; } = string.Empty;
    public int InstructionCount { get; init; }
    public int InputPinCount { get; init; }
    public int OutputPinCount { get; init; }
}
