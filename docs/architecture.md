# Architecture Overview

This document outlines the internal architecture, threading model, coordinate conventions, and build pipeline of **Barotrauma MCP Server**.

## High-Level Design

```text
MCP Client (Claude / Cursor / VS Code / Custom)
        │  HTTP POST /mcp (JSON-RPC 2.0, Streamable HTTP)
        ▼
┌───────────────────────────────────────────────────────────┐
│ BarotraumaMcp.Core (Pure .NET 8 BCL, zero game refs)      │
│  ├─ McpHttpServer (TcpListener, keep-alive, CORS)         │
│  ├─ McpRequestProcessor (initialize, tools/list, call)    │
│  ├─ McpToolRegistry                                       │
│  ├─ MainThreadDispatcher (lock-free work queue)           │
│  └─ Pure domain helpers (geometry, filters, routing, undo)│
└──────────────────────────┬────────────────────────────────┘
                           │ InvokeAsync(...)
                           ▼
┌───────────────────────────────────────────────────────────┐
│ BarotraumaMcp.Mod (Native Barotrauma 1.15 Client Plugin)  │
│  ├─ BarotraumaMcpPlugin (IBarotraumaPlugin)               │
│  ├─ ISimpleHookService -> DrainPending() on game loop     │
│  ├─ ISettingsService.OverrideUI -> Mod Settings panel     │
│  ├─ IDebugConsole -> mcp_* console commands               │
│  ├─ McpUndoManager -> bounded per-submarine undo stack    │
│  └─ 34 Submarine Editor IMcpTool implementations          │
└───────────────────────────────────────────────────────────┘
```

## Key Design Decisions

### 1. Zero Third-Party Runtime Dependencies
Barotrauma ships with `.NET 8.0` (`Microsoft.NETCore.App`, without ASP.NET Core). To guarantee clean loading inside Barotrauma's `PluginLoadContext` without assembly conflicts, `BarotraumaMcp.Core` implements the Streamable HTTP transport directly over `System.Net.Sockets.TcpListener` and `System.Text.Json`.

### 2. Strict Main-Thread Marshaling
Barotrauma's game objects (`Submarine`, `MapEntity`, `Hull`, `Wire`, `ConnectionPanel`, `Camera`, `GUI`) are not thread-safe. HTTP requests are parsed on worker threads and dispatched via `IMainThreadDispatcher.InvokeAsync(...)`, which is drained every frame on Barotrauma's main thread via `ISimpleHookService` (`PluginOnPostUpdateDelegate`).

Heavy non-engine work—such as screenshot disk I/O, Base64 encoding, and JSON response serialization—runs off the main thread to avoid editor frame stalls.

### 3. Compile-Time Publicization Without Modifying Game Files
Some Submarine Editor internals are `internal` or `private` in `Barotrauma.dll` and `BarotraumaCore.dll`. During build, `tools/BarotraumaPublicizer` reads the local game assemblies using Barotrauma's own `Mono.Cecil.dll` and writes compile-time-only publicized copies into `src/BarotraumaMcp.Mod/obj/Publicized/` (`Private="false"`). At runtime, `[assembly: IgnoresAccessChecksTo("Barotrauma")]` and `"BarotraumaCore"` allow CoreCLR to access those members directly against the unmodified game binaries.

### 4. Coordinate System & Origin Mapping
Barotrauma uses a **Y-up** pixel coordinate system:
- `+X` points right, `+Y` points up;
- `MapEntity.Rect.Y` is the **top** edge of the rectangle (bottom edge is `Rect.Y - Rect.Height`).

To improve readability and reduce coordinate precision mistakes, `mcp_config.json` enables `mapCoordinatesToOrigin: true` by default, mapping native `(50000, 15000)` to `(0, 0)`. Every spatial tool accepts an explicit `coordinateSpace` parameter (`"default"`, `"mapped"`, or `"native"`) and reports `bounds: { minX, maxX, minY, maxY }` alongside `center`.

### 5. Safety Guardrails & Undo
- **Editor Guard**: Every write tool checks `SubEditorScreen.IsSubEditor()` and `SubEditorScreen.MainSub != null` before modifying state.
- **Dry-Run Validation**: Write tools accept `dryRun: true` to validate arguments, entity IDs, prefab IDs, pin capacities, and geometry constraints without mutating the submarine.
- **Bounded Undo Stack**: `McpUndoManager` records reversible actions per batch (default 50 batches), scoped to the active `Submarine` instance, and automatically clears when leaving the Submarine Editor, switching submarines, or unloading the plugin.
