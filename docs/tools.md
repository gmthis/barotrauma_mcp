# MCP Tool Reference

Barotrauma MCP Server exposes **34 tools** tailored for the Barotrauma Submarine Editor. All write tools require the Submarine Editor to be active, support `dryRun: true`, and integrate with `mcp_undo`.

## Status, Summary & Diagnostics

| Tool | Mode | Description |
| :--- | :--- | :--- |
| `baro_get_status` | Read | Get Barotrauma client status, active screen, Submarine Editor mode, camera state, runtime config, and loaded submarine basics. |
| `sub_get_summary` | Read | Get an overview of the currently loaded submarine (metadata, coordinate system, entity counts, and optional selection). |
| `sub_run_diagnostics` | Read | Run automated health checks on the submarine: power grid, wires, doors/gaps, ballast ratio/pumps, light counts, and unnamed hulls. |

## Hulls, Wiring & Entity Queries

| Tool | Mode | Description |
| :--- | :--- | :--- |
| `sub_get_hulls` | Read | Inspect hulls: bounds/center, volume, ballast ratio, multi-hull logical rooms (`linkedTo`), gap adjacency, and inferred room functions. |
| `sub_get_wiring_graph` | Read | Inspect power/signal wiring topology (nodes, pins, logic hints, edges, dangling wires, WiFi channels, CircuitBox markers) with hull and N-hop BFS filtering. |
| `sub_get_circuitbox_graph` | Read | Inspect a CircuitBox's internal topology: IO pins, internal components (backing item IDs & editable properties), wires, and labels. |
| `sub_query_items` | Read | Search and paginate submarine items by name, `prefabId`, tags, components, `hullIds`, bounds, or editor selection. |
| `sub_get_items_detail` | Read | Inspect up to 50 items by ID: compact flat component property key-values, pins/wires, linked entities, and inventory contents. |
| `sub_query_structures` | Read | Search and paginate placed `Structure` entities (walls, shells, floors, platforms, stairs, backgrounds) on the submarine. |
| `sub_get_waypoints` | Read | Query navigation path waypoints and crew/cargo/enemy spawnpoints (links, hulls, doors/gaps/ladders, job & ID card settings). |

## Catalog & Prefab Search

| Tool | Mode | Description |
| :--- | :--- | :--- |
| `baro_search_prefabs` | Read | Search loaded `ItemPrefab`, `StructurePrefab`, and `ItemAssemblyPrefab` definitions by keyword, category, tags, or wireability. |
| `baro_get_editor_catalog` | Read | Query cached Barotrauma & mod editor catalogs: container autofill tags, ID card access tags, room names (`roomname.*`), and jobs (`JobPrefab`). |

## Property, Wiring & Inventory Editing

| Tool | Mode | Description |
| :--- | :--- | :--- |
| `sub_set_item_properties` | Write | Batch-set `SerializableProperty` values on Items and ItemComponents with type conversion, clamp warnings, post-write diagnostics, and optional read-back. |
| `sub_edit_wiring` | Write | Batch connect, disconnect, or update submarine wires with pin/capacity validation, direct/manhattan/custom routing, hidden wire support, and atomic `stopOnError`. |
| `sub_edit_circuitbox` | Write | Batch-edit CircuitBox internal components, wires, labels, and IO pin labels with `tempId` chaining. |
| `sub_edit_inventory` | Write | Batch-edit `ItemContainer` inventories: `spawn_into` (including recursive nested containers), `move_into`, `remove_from`, and `clear`. |

## Submarine Construction & Entity Management

| Tool | Mode | Description |
| :--- | :--- | :--- |
| `sub_spawn_item` | Write | Spawn `Item` entities at absolute coordinates, relative to an `anchorEntityId` (direction/gap/align/offset/chaining), or directly inside a container (`containerItemId`), with inline component properties. |
| `sub_spawn_structure` | Write | Place `Structure` entities (walls, shells, floors, platforms, stairs, backgrounds) by `bounds`, `position`+`size`, or `rect`. |
| `sub_edit_structures` | Write | Modify existing `Structure` entities (position/bounds/size/rect, scale, rotation, flip, color, shadow/collision/indestructible/stairs flags). |
| `sub_spawn_hull` | Write | Create `Hull` (room volume) entities by `bounds`, `position`+`size`, or `rect`, with room name, wet/airlock flags, ambient light, and logical room linking. |
| `sub_edit_hulls` | Write | Modify existing `Hull` entities (geometry, `roomName`, wet/airlock/avoidStaying, ambient light, water volume, layer) with automatic `Gap` refresh. |
| `sub_spawn_gap` | Write | Create `Gap` entities (doorways/hatches/airlocks between hulls or exterior), automatically detecting linked hulls and orientation. |
| `sub_link_entities` | Write | Link or unlink `MapEntity` instances via `linkedTo` (e.g., `Hull<->Hull`, `Turret<->Loader`, `Fabricator<->Cabinet`, `OxygenGenerator<->Vent`). |
| `sub_edit_waypoints` | Write | Add, move, update, connect, disconnect, delete, or auto-generate navigation waypoints and crew/cargo/enemy spawnpoints. |
| `sub_move_entities` | Write | Move entities (`Item`/`Structure`/`Hull`/`Gap`/`WayPoint`) by explicit delta/position (`moves`) or relative to an `anchorEntityId` (rigid group or chained). |
| `sub_delete_entities` | Write | Delete submarine entities with clean wire disconnection, orphan wire cleanup, and undo restoration for deleted items. |
| `sub_clone_entities` | Write | Clone a group of entities by offset(s) with optional `mirrorX`, preserving component properties, `linkedTo` links, and internal wires with ID remapping. |

## Item Assemblies

| Tool | Mode | Description |
| :--- | :--- | :--- |
| `sub_spawn_item_assembly` | Write | Instantiate an `ItemAssemblyPrefab` at one or more positions, returning spawned entity IDs. |
| `editor_save_item_assembly` | Write | Create or update a reusable local `ItemAssembly` XML under `LocalMods` (from `entityIds`, editor selection, or metadata-only) and reload `ItemAssemblyPrefab.Prefabs`. |
| `editor_delete_item_assembly` | Write | Safely delete a standalone local `ItemAssemblyPrefab` under `LocalMods` (refuses Core, Workshop, and multi-file mods). |

## Editor Interaction & Safety

| Tool | Mode | Description |
| :--- | :--- | :--- |
| `editor_get_selected` | Read | Retrieve currently selected entities in the Submarine Editor with bounds, hulls, components, connections, and optional properties. |
| `editor_select_entities` | UI | Select, add, remove, or clear highlighted entities in the Submarine Editor and optionally focus/zoom the camera. |
| `editor_take_screenshot` | Read / IO | Capture a full-submarine or cropped local-region JPEG/PNG screenshot in the Submarine Editor, save to disk, and optionally return the inline image. |
| `mcp_undo` | Write | Revert recent MCP write batches in the Submarine Editor, or list undo history. |
