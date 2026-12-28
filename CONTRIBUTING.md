# Contributing to Barotrauma MCP Server

Thank you for your interest in contributing to **Barotrauma MCP Server**!

## Development Prerequisites

- **Barotrauma 1.15+** (Windows Client)
- **.NET 8.0 SDK**

## Local Setup

1. Clone the repository and copy `LocalPaths.props.example` to `LocalPaths.props`:
   ```powershell
   Copy-Item LocalPaths.props.example LocalPaths.props
   ```
2. Update `BarotraumaInstallDir` in `LocalPaths.props` to point to your local Barotrauma installation (`LocalPaths.props` is gitignored).
3. Build the solution:
   ```powershell
   dotnet build BarotraumaMcp.sln -c Release
   ```
4. Run the offline core & protocol tests (does not require launching the game):
   ```powershell
   dotnet run --project tests/BarotraumaMcp.Core.Tests/BarotraumaMcp.Core.Tests.csproj -c Release
   ```

## Architecture & Engineering Guidelines

1. **Zero Third-Party Runtime Dependencies**:
   Barotrauma runs on `.NET 8.0` (`Microsoft.NETCore.App`, without ASP.NET Core). Both `BarotraumaMcp.Core` and `BarotraumaMcp.Mod` must use only the .NET 8 BCL and Barotrauma's bundled assemblies (`Private="false"`).
2. **Strict Main-Thread Dispatching**:
   Barotrauma game objects (`Submarine`, `MapEntity`, `Hull`, `Wire`, `GUI`, `Camera`, etc.) are not thread-safe. All game-state reads and writes triggered from HTTP worker threads must be marshaled onto the game loop via `IMainThreadDispatcher.InvokeAsync(...)`.
3. **Submarine Editor Guard**:
   Write tools must verify `SubEditorScreen.IsSubEditor()` and `SubEditorScreen.MainSub != null` before mutating submarine state.
4. **Clean Unload & Disposal**:
   Any hooks, console commands, UI overrides, or caches registered during `BarotraumaMcpPlugin.Init()` must be unregistered and released in `Dispose()`.
5. **Keep Pure Logic Testable**:
   Place engine-independent logic (graph filtering, geometry helpers, coordinate mapping, property conversion, diagnostics) in `BarotraumaMcp.Core` and cover it in `tests/BarotraumaMcp.Core.Tests`.

## Adding a New MCP Tool

1. Implement `IMcpTool` under `src/BarotraumaMcp.Mod/Tools/` and register it in `BarotraumaMcpPlugin.RegisterBuiltInTools`.
2. Define a strict JSON Schema (`additionalProperties: false`, explicit ranges/enums, concise descriptions).
3. Read tools returning lists or graphs should support filtering, pagination, or caps (`truncated` / `totalMatched`) to keep payloads compact.
4. Write tools should support `dryRun`, return per-item error details with valid candidate hints when possible, record actions in `McpUndoManager`, and emit a concise `[BarotraumaMCP]` console summary log.
5. Update `docs/tools.md`, `README.md`, and `README.en.md` if adding or renaming tools.

## Pull Requests

- Ensure `dotnet build BarotraumaMcp.sln -c Release` succeeds with zero errors.
- Ensure `BarotraumaMcp.Core.Tests` passes completely.
- Keep pull requests focused and include a clear summary of changes.
