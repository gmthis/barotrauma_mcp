# Barotrauma MCP Server

**简体中文** | [English](README.en.md)

[![License: GPL v3](https://img.shields.io/badge/License-GPLv3-blue.svg)](LICENSE)
[![.NET 8](https://img.shields.io/badge/.NET-8.0-512BD4.svg)](https://dotnet.microsoft.com/)
[![Barotrauma](https://img.shields.io/badge/Barotrauma-1.15%2B%20Native%20Plugin-1F6FEB.svg)](https://barotraumagame.com/)
[![MCP](https://img.shields.io/badge/Protocol-MCP%20Streamable%20HTTP-0E8A16.svg)](https://modelcontextprotocol.io/)

面向《潜渊症（Barotrauma）》**潜艇编辑器（Submarine Editor）**的客户端原生 C# 插件，内置基于纯 .NET 8 BCL 实现的 **MCP（Model Context Protocol）Streamable HTTP** 服务器，让外部 AI 客户端能够实时感知、诊断并安全编辑编辑器中的潜艇结构、舱室、电路、物品属性与路径点。

## 核心特性

- **官方原生插件形态**：基于 Barotrauma 1.15 原生 `IBarotraumaPlugin` 与 `PluginInfo.xml` 加载，无需第三方插件宿主，零运行时第三方依赖。
- **内置 MCP Streamable HTTP 服务**：纯 .NET 8 `TcpListener` + `System.Text.Json` 实现，原生支持主流 MCP 客户端直连。
- **34 个潜艇编辑器专用工具**：覆盖潜艇总览、舱室拓扑、电路/电路盒读写、物品与结构建造、容器背包编辑、实体链接与克隆、路径点/出生点管理、物品组件包（ItemAssembly）、自动体检与编辑器截图。
- **安全护栏与人机协同**：
  - 所有游戏内存读写严格封送至主线程执行，仅在潜艇编辑器中放行写入操作；
  - 写入类工具统一支持 `dryRun` 预演校验与逐条错误提示；
  - 内置有界撤销栈（`mcp_undo` 工具与控制台命令），支持一键回滚 MCP 批量改动；
  - 支持将编辑器世界坐标映射为以 `(0, 0)` 为原点的紧凑坐标系，减少长坐标误差；
  - 直接集成于游戏 **设置 -> 模组设置（Mod Settings）** 面板，支持运行时查看状态、修改端口/坐标系配置与启停服务。

## 运行要求

- **游戏版本**：Barotrauma `1.15+`（Windows 客户端）
- **源码构建环境**：[.NET 8.0 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)

## 快速开始

### 方式一：使用预编译包安装

1. 从 Releases 下载预编译压缩包并解压至 Barotrauma 游戏目录下的 `LocalMods/BarotraumaMcp/`。
2. 启动 Barotrauma，在主菜单 **模组（Mods）** 中启用 **Barotrauma MCP Server** 并应用。

### 方式二：从源码构建

1. 克隆仓库并复制本地路径配置模板：

```powershell
Copy-Item LocalPaths.props.example LocalPaths.props
```

2. 编辑 `LocalPaths.props`，将 `BarotraumaInstallDir` 修改为你的 Barotrauma 安装目录（该文件已被 `.gitignore` 忽略，不会提交到版本库）。
3. 编译解决方案：

```powershell
dotnet build BarotraumaMcp.sln -c Release
```

构建过程会自动完成：
- 按需从本地 `Barotrauma.dll` / `BarotraumaCore.dll` 生成编译期 Publicized 引用（位于 `src/BarotraumaMcp.Mod/obj/Publicized/`，不修改任何游戏原文件）；
- 将可分发的原生插件包输出至 `artifacts/BarotraumaMcp/`；
- 当 `AutoDeployMod=true` 时自动部署至 `$(BarotraumaInstallDir)\LocalMods\BarotraumaMcp`（已存在的 `mcp_config.json` 不会被覆盖）。

4. 运行离线核心与协议测试（无需启动游戏）：

```powershell
dotnet run --project tests/BarotraumaMcp.Core.Tests/BarotraumaMcp.Core.Tests.csproj -c Release
```

## 使用与配置

### 1. 游戏内启用与设置面板

- 启用 Mod 后服务默认随主菜单启动，可在 **设置（Settings） -> 模组设置（Mod Settings） -> Barotrauma MCP Server** 中实时查看状态、调整监听地址/端口、默认导线可见性及坐标原点映射，并支持即时保存重启。
- 默认端点：
  - **MCP Streamable HTTP**：`http://127.0.0.1:27016/mcp`
  - **健康检查**：`http://127.0.0.1:27016/health`

### 2. 连接 MCP 客户端

任何支持 Streamable HTTP 传输的 MCP 客户端均可直接配置：

```json
{
  "mcpServers": {
    "barotrauma-subeditor": {
      "url": "http://127.0.0.1:27016/mcp"
    }
  }
}
```

> **安全提示**：默认监听 `127.0.0.1` 仅允许本机访问。若将 `host` 修改为非回环地址，局域网或外部网络中的客户端将可调用编辑器写入工具，请务必谨慎配置。

### 3. 配置文件说明（`mcp_config.json`）

| 配置项 | 默认值 | 说明 |
| :--- | :--- | :--- |
| `host` | `"127.0.0.1"` | HTTP 监听地址（建议保持回环地址） |
| `port` | `27016` | HTTP 监听端口（`1`–`65535`） |
| `endpointPath` | `"/mcp"` | MCP Streamable HTTP 路径 |
| `autoStart` | `true` | 插件加载后是否自动启动服务 |
| `mainThreadTimeoutMs` | `5000` | 主线程调度超时时间（毫秒） |
| `defaultHiddenInGame` | `false` | `sub_edit_wiring` 未指定 `hiddenInGame` 时的默认导线隐藏状态 |
| `undoHistoryLimit` | `50` | MCP 撤销栈最大保留步数（`1`–`500`） |
| `mapCoordinatesToOrigin` | `true` | 是否默认将游戏世界坐标映射至以 `(0, 0)` 为原点 |
| `coordinateOriginX` | `50000` | 映射到 `(0, 0)` 的 Barotrauma 原生 X 坐标 |
| `coordinateOriginY` | `15000` | 映射到 `(0, 0)` 的 Barotrauma 原生 Y 坐标 |

### 4. 游戏内控制台命令

- `mcp_status`：查看服务运行状态、监听端点、工具数量、撤销栈深度与当前界面
- `mcp_start` / `mcp_stop`：手动启动或停止 MCP 服务
- `mcp_restart`：重新读取 `mcp_config.json` 并重启服务
- `mcp_undo [steps|list]`：查看历史或回滚最近 1–10 步 MCP 写入操作

## 内置 MCP 工具（共 34 个）

完整工具说明请参阅 [docs/tools.md](docs/tools.md)。

| 类别 | 工具列表 |
| :--- | :--- |
| **状态、总览与诊断** | `baro_get_status`、`sub_get_summary`、`sub_run_diagnostics` |
| **舱室、电路与实体查询** | `sub_get_hulls`、`sub_get_wiring_graph`、`sub_get_circuitbox_graph`、`sub_query_items`、`sub_get_items_detail`、`sub_query_structures`、`sub_get_waypoints` |
| **目录与 Prefab 检索** | `baro_search_prefabs`、`baro_get_editor_catalog` |
| **属性、电路与容器编辑** | `sub_set_item_properties`、`sub_edit_wiring`、`sub_edit_circuitbox`、`sub_edit_inventory` |
| **潜艇建造与实体管理** | `sub_spawn_item`、`sub_spawn_structure`、`sub_edit_structures`、`sub_spawn_hull`、`sub_edit_hulls`、`sub_spawn_gap`、`sub_link_entities`、`sub_edit_waypoints`、`sub_move_entities`、`sub_delete_entities`、`sub_clone_entities` |
| **物品组件包（ItemAssembly）** | `sub_spawn_item_assembly`、`editor_save_item_assembly`、`editor_delete_item_assembly` |
| **编辑器交互与安全回滚** | `editor_get_selected`、`editor_select_entities`、`editor_take_screenshot`、`mcp_undo` |

## 项目结构

```text
barotrauma_mcp/
├── BarotraumaMcp.sln
├── Directory.Build.props
├── LocalPaths.props.example        # 本地游戏路径配置模板
├── ModPackage/                     # 原生插件清单与默认配置
│   ├── filelist.xml                # Barotrauma ContentPackage 清单
│   ├── PluginInfo.xml              # Barotrauma 1.15 原生插件入口声明
│   └── mcp_config.json             # 默认运行时配置
├── src/
│   ├── BarotraumaMcp.Core/         # 纯 .NET 8 MCP 服务端核心与纯逻辑模块（无游戏依赖）
│   └── BarotraumaMcp.Mod/          # Barotrauma 原生插件入口、UI 集成与 34 个 MCP 工具
├── tests/
│   └── BarotraumaMcp.Core.Tests/   # 离线协议、调度、几何与过滤逻辑测试
├── tools/
│   └── BarotraumaPublicizer/       # 编译期 Publicizer（复用游戏自带 Mono.Cecil.dll）
└── docs/
    ├── architecture.md             # 架构与线程模型说明
    └── tools.md                    # 34 个 MCP 工具完整参考
```

## 相关文档

- [架构设计说明](docs/architecture.md)
- [MCP 工具参考手册](docs/tools.md)
- [贡献指南](CONTRIBUTING.md)

## 开源协议

本项目采用 [GNU General Public License v3.0 (GPL-3.0)](LICENSE) 协议开源。
