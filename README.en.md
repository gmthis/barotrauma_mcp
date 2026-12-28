# Barotrauma MCP Server

[简体中文](README.md) | **English**

[![License: GPL v3](https://img.shields.io/badge/License-GPLv3-blue.svg)](LICENSE)
[![.NET 8](https://img.shields.io/badge/.NET-8.0-512BD4.svg)](https://dotnet.microsoft.com/)
[![Barotrauma](https://img.shields.io/badge/Barotrauma-1.15%2B%20Native%20Plugin-1F6FEB.svg)](https://barotraumagame.com/)
[![MCP](https://img.shields.io/badge/Protocol-MCP%20Streamable%20HTTP-0E8A16.svg)](https://modelcontextprotocol.io/)

A native C# client plugin for the **Barotrauma Submarine Editor** hosting an embedded **MCP (Model Context Protocol) Streamable HTTP** server built purely on the .NET 8 BCL. It enables external AI clients to inspect, diagnose, and safely edit submarine hulls, structures, wiring, circuit boxes, item properties, inventories, waypoints, and assemblies in real time.

## Features

- **Native Barotrauma 1.15 Plugin**: Uses Barotrauma's official `IBarotraumaPlugin` and `PluginInfo.xml` loader with zero third-party runtime dependencies and no external plugin host required.
- **Embedded MCP Streamable HTTP Server**: Implemented directly on .NET 8 `TcpListener` and `System.Text.Json`, ready for any Streamable HTTP MCP client.
- **34 Submarine Editor Tools**: Covers submarine summaries, hull/room topology, power & signal wiring graphs, CircuitBox editing, item & structure construction, container inventories, entity linking & cloning, waypoints/spawnpoints, ItemAssemblies, automated diagnostics, and editor screenshots.
- **Safety & Editor Integration**:
  - All game object reads/writes are marshaled onto Barotrauma's main update thread, and write tools strictly require an active Submarine Editor session;
  - Write tools support `dryRun` validation with per-item error hints;
  - Built-in bounded undo stack (`mcp_undo` tool and console command) for reverting MCP write batches;
  - Optional coordinate origin mapping (`(50000, 15000) -> (0, 0)`) for cleaner, more reliable spatial reasoning;
  - Native **Settings -> Mod Settings** UI panel for live status monitoring, configuration editing, and server start/stop/restart.

## Requirements

- **Game**: Barotrauma `1.15+` (Windows Client)
- **Building from Source**: [.NET 8.0 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)

## Quick Start

### Option 1: Prebuilt Release

1. Download the release archive from Releases and extract it into `<Barotrauma>/LocalMods/BarotraumaMcp/`.
2. Launch Barotrauma, open **Mods** from the main menu, enable **Barotrauma MCP Server**, and apply.

### Option 2: Build from Source

1. Clone the repository and copy the local path template:

```powershell
Copy-Item LocalPaths.props.example LocalPaths.props
```

2. Edit `LocalPaths.props` and set `BarotraumaInstallDir` to your local Barotrauma installation (`LocalPaths.props` is gitignored).
3. Build the solution:

```powershell
dotnet build BarotraumaMcp.sln -c Release
```

Building automatically:
- Generates compile-time publicized references of `Barotrauma.dll` and `BarotraumaCore.dll` under `src/BarotraumaMcp.Mod/obj/Publicized/` without modifying any game files;
- Stages a distributable native plugin package under `artifacts/BarotraumaMcp/`;
- Deploys to `$(BarotraumaInstallDir)\LocalMods\BarotraumaMcp` when `AutoDeployMod=true` (preserving any existing `mcp_config.json`).

4. Run the offline core & protocol test suite (no game launch required):

```powershell
dotnet run --project tests/BarotraumaMcp.Core.Tests/BarotraumaMcp.Core.Tests.csproj -c Release
```

## Usage & Configuration

### 1. In-Game Settings & Endpoints

- Once enabled, the server starts automatically on the main menu (configurable). Open **Settings -> Mod Settings -> Barotrauma MCP Server** to view live status, edit host/port, toggle default wire visibility or coordinate mapping, and start/stop/restart the server.
- Default endpoints:
  - **MCP Streamable HTTP**: `http://127.0.0.1:27016/mcp`
  - **Health Check**: `http://127.0.0.1:27016/health`

### 2. Connecting an MCP Client

Configure any MCP client that supports Streamable HTTP:

```json
{
  "mcpServers": {
    "barotrauma-subeditor": {
      "url": "http://127.0.0.1:27016/mcp"
    }
  }
}
```

> **Security Note**: The server binds to `127.0.0.1` by default for local-only access. Binding to a non-loopback interface allows remote callers on the network to invoke Submarine Editor write tools; only expose it on trusted networks.

### 3. Configuration Reference (`mcp_config.json`)

| Key | Default | Description |
| :--- | :--- | :--- |
| `host` | `"127.0.0.1"` | HTTP bind address (loopback recommended) |
| `port` | `27016` | HTTP port (`1`–`65535`) |
| `endpointPath` | `"/mcp"` | MCP Streamable HTTP endpoint path |
| `autoStart` | `true` | Automatically start the server when the plugin loads |
| `mainThreadTimeoutMs` | `5000` | Timeout in milliseconds for main-thread dispatch |
| `defaultHiddenInGame` | `false` | Default wire visibility when `sub_edit_wiring` omits `hiddenInGame` |
| `undoHistoryLimit` | `50` | Maximum MCP write batches kept in undo history (`1`–`500`) |
| `mapCoordinatesToOrigin` | `true` | Map Barotrauma world coordinates to a `(0, 0)` origin by default |
| `coordinateOriginX` | `50000` | Native Barotrauma world X mapped to `0` |
| `coordinateOriginY` | `15000` | Native Barotrauma world Y mapped to `0` |

### 4. In-Game Console Commands

- `mcp_status` — Show server state, endpoint URL, registered tool count, undo stack depth, and active screen
- `mcp_start` / `mcp_stop` — Manually start or stop the MCP server
- `mcp_restart` — Reload `mcp_config.json` and restart the server
- `mcp_undo [steps|list]` — List history or revert the latest 1–10 MCP write batches

## Built-In MCP Tools (34 Total)

See [docs/tools.md](docs/tools.md) for the complete reference.

| Category | Tools |
| :--- | :--- |
| **Status, Summary & Diagnostics** | `baro_get_status`, `sub_get_summary`, `sub_run_diagnostics` |
| **Hulls, Wiring & Entity Queries** | `sub_get_hulls`, `sub_get_wiring_graph`, `sub_get_circuitbox_graph`, `sub_query_items`, `sub_get_items_detail`, `sub_query_structures`, `sub_get_waypoints` |
| **Catalog & Prefab Search** | `baro_search_prefabs`, `baro_get_editor_catalog` |
| **Property, Wiring & Inventory Editing** | `sub_set_item_properties`, `sub_edit_wiring`, `sub_edit_circuitbox`, `sub_edit_inventory` |
| **Submarine Construction & Management** | `sub_spawn_item`, `sub_spawn_structure`, `sub_edit_structures`, `sub_spawn_hull`, `sub_edit_hulls`, `sub_spawn_gap`, `sub_link_entities`, `sub_edit_waypoints`, `sub_move_entities`, `sub_delete_entities`, `sub_clone_entities` |
| **Item Assemblies** | `sub_spawn_item_assembly`, `editor_save_item_assembly`, `editor_delete_item_assembly` |
| **Editor Interaction & Safety** | `editor_get_selected`, `editor_select_entities`, `editor_take_screenshot`, `mcp_undo` |

## Project Structure

```text
barotrauma_mcp/
├── BarotraumaMcp.sln
├── Directory.Build.props
├── LocalPaths.props.example        # Local Barotrauma install path template
├── ModPackage/                     # Native plugin manifest and default config
│   ├── filelist.xml                # Barotrauma ContentPackage manifest
│   ├── PluginInfo.xml              # Barotrauma 1.15 native plugin declaration
│   └── mcp_config.json             # Default runtime configuration
├── src/
│   ├── BarotraumaMcp.Core/         # Pure .NET 8 MCP server core & game-free logic
│   └── BarotraumaMcp.Mod/          # Barotrauma native plugin, UI & 34 MCP tools
├── tests/
│   └── BarotraumaMcp.Core.Tests/   # Offline protocol, dispatch & domain tests
├── tools/
│   └── BarotraumaPublicizer/       # Compile-time publicizer using game's Mono.Cecil
└── docs/
    ├── architecture.md             # Architecture & threading model
    └── tools.md                    # Complete 34-tool reference
```

## Documentation

- [Architecture Guide](docs/architecture.md)
- [MCP Tool Reference](docs/tools.md)
- [Contributing Guide](CONTRIBUTING.md)

## License

This project is licensed under the [GNU General Public License v3.0 (GPL-3.0)](LICENSE).
