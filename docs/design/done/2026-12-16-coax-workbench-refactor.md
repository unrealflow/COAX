# COAX 工作台重构：移除 WCI 与多余页签（2026-12-16）

> 状态：已实现（2026-12-16 落地；W1–W7 全部完成，`build.ps1 -Dev -Fast` 0 warning / 0 error，按用户确认不跑单测）。
> 用户已确认：WCI 视图彻底移除，相关 MCP 工具一并移除；工作台最终只保留 Workers / Workflow 内容，并去掉「Workers / Workflow」标题；其余页签按本文 §3 推荐项实现。
> 范围：`desktop/Coax.Desktop` 右栏工作台、工作台内页签、`chatacp-wci` MCP 端点与 WCI 索引服务。

## 落地摘要（2026-12-16）

- WCI：`Services/WciIndex*.cs`、`server/thirdparty/mcp/wci-mcp.mjs`、`/mcp/wci` 端点与 `wci_search / wci_extract / wci_related` 全部删除；MCP 只剩 `tools / context / workers / todo` 四端点。
- 工作台：`TabControl#WorkbenchTabs` 拆除，`Grid#WorkbenchContent` 直接挂在 `WorkbenchHost` 模板下；`WorkspaceState.WorkbenchTab`（int）与 `ShowAutomationTab` / `AutomationTabIndex` 清零，只剩 `WorkbenchTabOpen`（页签条开关）。
- 自动化：旧 `AutomationPanel.axaml` 删除，能力迁移为顶层自动化页的「提醒与验证」抽屉（`Views/AutomationToolsPanel.axaml` + `AutomationPageViewModel.ToolsPanel/ToolsOpen`）；`AutomationPanelViewModel` 保留为非 UI 面板，`WorkspaceState.AutomationPanel` 未删，运行时提醒投递链路不变。
- 旁观：嵌入工作台空态（`!WorkerHeadVisible` 时显示「旁观」卡片），`Spectators` / `SpectatorRow` 不变。
- VPN：`DetailsTabKind.Vpn = 6`，窗口级单例 `MainWindowViewModel.VpnPanel`（懒建），`MainWindow.axaml` 的 `VpnPane` / `VpnHost` 懒挂载，空态与 `+ ▾` 面板各有入口，`LayoutStore.MaxDetailsKind = 6`，`WorkspaceState.VpnTabOpen` 持久化。

## 0. 一句话

删除 WCI 页面、WCI 索引服务与 `chatacp-wci` MCP 端点；工作台去掉内层页签条，只留 Workers / Workflow；轨迹、自动化、旁观、VPN 按「已有上位入口 / 并入 worker 视图 / 提为右栏页签」分别处理。

## 1. 现状（2026-12-16 读码）

### 1.1 工作台里的六个页签

`Views/MainWindow.axaml:2516-3427` 是一条 `TabControl#WorkbenchTabs`：

| # | 页签 | 位置 | 内容 |
|---|---|---|---|
| 0 | Workers / Workflow | `:2518` | 左导航（worker / workflow 列表）+ 右栏 worker 会话 / workflow 编辑器 |
| 1 | WCI 视图 | `:3286-3346` | `wci_search` 的 discover / outline / symbols / keywords / stats / flush / seedIndex / clearCache + 结果 JSON |
| 2 | 旁观 | `:3349-3378` | `SpectatorRow` 只读镜像列表 |
| 3 | 轨迹 | `:3381-3416` | 会话工具调用时间线（`Trajectory`） |
| 4 | VPN | `:3419-3421` | `VpnPanel` |
| 5 | 自动化 | `:3424-3426` | `AutomationPanel` |

选中项由 `WorkbenchTab`（int）绑定；该值只存在内存里的 `WorkspaceState.WorkbenchTab`（`WorkspaceState.cs:304`），不进布局文件。

### 1.2 已有上位入口

| 页签 | 上位入口 | 证据 |
|---|---|---|
| 轨迹 | 会话头 Chat / Trajectory 页签，读同一份 `Trajectory` | `MainWindow.axaml:665-672`、`:933-970`、`:3387-3411` |
| 自动化 | 顶层「自动化任务」主面板 + 左栏入口 + 页头 Automation 键 | `OpenAutomation()` → `ShowMainPanel(MainPanel.Automation)`（`MainWindowViewModel.Overlays.cs:1358-1362`）；左栏 `MainWindow.axaml:329-346`；页头 `:627-630` |
| VPN | 仅工作台页签 | `MainWindow.axaml:3419` |
| 旁观 | 仅工作台页签；worker 会话右栏本身显示选中 worker 的 transcript | `MainWindow.axaml:2755` 起；`Overlays.cs:435` |
| WCI | 仅工作台页签；MCP 端点保留 HTTP 手动入口 | `McpBridge.cs:515-534`、`McpToolSurface.cs:77` |

### 1.3 页签下标已经与实现脱节

- `AutomationTabIndex = 4`（`MainWindowViewModel.cs:1999-2000`）当前指向 VPN（第 5 个 `TabItem`）；`ShowAutomationTab` 因此在 VPN 页签上点亮页头 Automation 按钮（`:2045`）。
- 取证脚本同样按旧顺序写：`Evidence.cs:966-971` 用 3 刷 VPN、4 刷自动化，实际已错位；`:2394` 自述「工作台自动化页签」却设成 4。
- 页头 Automation 按钮的提示仍写「打开右栏工作台的『自动化』视图」（`MainWindow.axaml:628`），命令已经打开主面板。

这三处说明页签条与硬编码下标需要一起清理。

### 1.4 WCI 的全部触点

WCI 的触点如下（按层归纳）：

| 层 | 位置 | 说明 |
|---|---|---|
| 索引服务 | `Services/WciIndex.cs`、`Services/WciIndex.Modules.cs` | 工作区扫描、落盘 `<ws>/.vscode/.wci/index.json` 与 `cooccur.json`、discover / outline / symbols / keywords / extract / related / stats / flush / seedIndex / clearCache |
| 服务装配 | `Services/WorkspaceRuntime.cs:154,202-207,232,252` | 每工作区建 `WciIndex`；作为 `McpToolSurfaceOptions.Wci` 和 `McpBridge` 的 wci 处理器 |
| 工具面 | `Services/McpToolSurface.cs:14,142-156,503-600`；`host_context` 的 workspace 段 `:455-460` | `wci_search` / `wci_extract` / `wci_related`；host_context 回报索引 root / files / segments |
| 工具清单 | `Services/McpBridge.cs:515-534` | `"chatacp-wci" => Defs(...)` |
| 端点 | `McpBridge.cs:15,30,47,56,70,212,314-318` | 五个端点之一 `/mcp/wci`，端点下标 2 |
| 宿主中继 | `Coax.AcpHost/McpRelay.cs:57` | `/health` 的端点清单包含 `/mcp/wci` |
| 写策略 | `Services/McpPolicy.cs:29,54` | `wci_search` 的 flush / seedIndex / clearCache 视为写操作 |
| UI | `Views/MainWindow.axaml:3285-3346` | WCI 页签 |
| VM | `MainWindowViewModel.Overlays.cs:305,391-397`；`MainWindowViewModel.Inspector.cs:70,358-463`；`MainWindowViewModel.cs:496` | `WciHits`、`WciQuery`、`WciStatusText`、`WciExtractText`、九个命令、`_wci` |
| 行模型 | `ViewModels/WorkbenchRows.cs:379-396` | `WciHitRow` |
| 工作区状态 | `ViewModels/WorkspaceState.cs:359-366` | 查询词 / 状态 / JSON / 命中列表按工作区保存 |
| 状态转移 | `ViewModels/MainWindowViewModel.Probes.cs:1106-1108,1173-1175,1228-1230,1303-1306` | `SaveTo` / `ApplyWorkspaceState` / 命中恢复 |
| 状态栏 / 日志 | `MainWindowViewModel.cs:2147-2156` | MCP 服务名映射（顺带修掉 todo 显示成 `mcp` 的旧问题） |
| Mock | `Coax.MockAgent/Program.cs:732` | mock 状态把 `chatacp-wci` 当作在线服务 |
| 测试 | `Coax.Desktop.Tests/McpSurfaceParityTests.cs:31-39`；`McpPolicyTests.cs:36-40` | WCI 工具清单与写策略断言 |
| 探针 | `Views/MainWindow.SessionLeakProbe.cs:17,172-192`；`Evidence.cs:525,960-962`；`Probes.cs:277`；`Probes2.cs:2605` | 按工作区切换 WCI 查询词 / 命中、运行时打印、注释 |
| 第三方脚本 | `server/thirdparty/mcp/wci-mcp.mjs` | 未被 csproj / 脚本引用；server 侧 2026-12-08 起不再注入 |

### 1.5 `.wci/` 目录是共享约定，不属于 WCI 索引

以下路径继续使用，本方案不动：

- `.vscode/.wci/memory/`：压缩记忆日志与 `store.md`（`CompactionMemoryLog.cs:14`、`CompactionDigest.cs:203`）
- `.wci/todo/`：TODO 队列（`TodoStore.cs:43`）
- `.wci/superagent/reports/`：Super Agent 回报文档（`SuperagentReportWriter.cs:26`）
- `.wci/host/`：宿主快照、worker 通知、MCP 审计（`McpPolicy.cs:108`、`NotifyInbox.cs:243`）
- `.wci/workflows/`：workspace 级 workflow 脚本（`WorkflowLibrary.cs:49`）

`.wci/` 已在 `.gitignore:2`。`<ws>/.vscode/.wci/index.json`、`cooccur.json` 只保留在用户磁盘上，不做删除迁移。

### 1.6 配置项里还有 WCI 的名字

- `agents.json` 的 `wci.enabled` / `wci.maxFileBytes` / `wci.ignore` 只被 `WciConfig` 读取，随索引服务删除。
- `wci.enabled` 与 `wci.llm.*` 仍被压缩记忆合并读取：`CompactionDigest.cs:159-169`（`enabled`、`baseUrl`、`apiKey`、`modelId`、`timeoutMs`、`contextTokens`）。
- `orchestrator.planner.*` 未配置时回退 `wci.llm.*`：`OrchestratorPlanner.cs:117-121`。
- `entry.wci`（`AgentCatalog.cs:19,91`；server `Interfaces.cs:25`、`AgentManager.cs:659-665`）现在只决定是否自动带上 `host_context`。
- 设置页仍显示 `wci.llm` 一行：`MainWindowViewModel.Settings.cs:592-593`。

结论：本轮只删除索引与工具面；`wci.llm` / `wci.enabled` 的配置读取保留，避免压缩记忆与编排规划失效。后续可另起一批把键名迁到 `memory.llm` / `orchestrator.planner`，并让 `entry.wci` 退出历史。

## 2. 目标形态

```
右栏页签：工作台（Workers / Workflow）│ 文件 │ 源代码管理 │ 检查器 │ Agent 运行 │ VPN │ 终端 × N

工作台 = 左导航 248px（品牌 / 新建 / 搜索 / Workers / Workflows）
       + 右栏（worker 会话 / workflow 编辑器 / 旁观入口）
```

- 工作台内不再有 `TabControl`，也不再显示「Workers / Workflow」标题。
- WCI 页面、索引服务、`chatacp-wci` 端点与三个工具全部消失。
- 轨迹、自动化从工作台移除；旁观并入 worker 视图；VPN 成为右栏同级页签。

## 3. 决策表

| # | 决策 | 状态 |
|---|---|---|
| D1 | WCI 视图、索引服务、`chatacp-wci` MCP 端点与 `wci_search/extract/related` 全部删除 | 已确认（2026-12-16 用户） |
| D2 | 工作台只保留 Workers / Workflow，删除内层 `TabControl` 与标题 | 已确认（2026-12-16 用户） |
| D3 | 轨迹页签删除，保留会话头 Trajectory 页签 | 已实现 |
| D4 | 自动化页签删除；cron 提醒 / Validation / git 快照迁进顶层自动化页 | 已实现（抽屉形态） |
| D5 | 旁观并入 Workers / Workflow（worker 视图的空态或头部抽屉） | 已实现（形态 A：未选 worker 时空态显示旁观卡片） |
| D6 | VPN 提为右栏同级页签（窗口级面板，因为 `VpnService` 是进程单例） | 已实现 |

## 4. 分批

### W0 文档与索引

- 新增本文；更新 `docs/design/README.md` 的「待实现」表与计数；在 `BACKLOG.md` 加 §2.11。
- 验收：索引与正文链接一致。

### W1 删除 WCI UI / VM / 状态 / 索引服务

1. `MainWindow.axaml:3285-3346` 删 WCI `TabItem`；`:2237-2239` 注释同步。
2. `Overlays.cs` 删 `WciHits` 与三个 `[ObservableProperty]`；`Inspector.cs` 删 `WciSearch/Outline/Symbols/Keywords/Stats/Flush/ClearCache/SeedIndex/Related`；`MainWindowViewModel.cs` 删 `_wci`。
3. `WorkspaceState.cs` 删 `WciQuery/WciStatusText/WciExtractText/WciHits`；`Probes.cs` 删对应保存 / 恢复 / 通知；`ClearWorkspaceRuntimeProjection` 删 `WciHits.Clear()`。
4. `WorkbenchRows.cs` 删 `WciHitRow`。
5. 删 `Services/WciIndex.cs`、`Services/WciIndex.Modules.cs`；`WorkspaceRuntime.cs` 删 `Wci` 属性、构造与工具面参数。
6. `McpToolSurface.cs` 删 `McpToolSurfaceOptions.Wci` 与 `host_context` 里的 `workspace.root/files/segments` 段（保留 `cwd`）。
- 验收：`rg -i "WciHitRow|WciQuery|WciHits|WciIndex" desktop` 只剩本文与历史文档。

### W2 删除 WCI MCP 端点与工具

1. `McpBridge`：删 `_wci` 字段与构造参数、`Endpoints` 中的 `/mcp/wci`、端点名映射、`index switch`、`ToolDefinitions("chatacp-wci")`。
2. `McpToolSurface`：删 `WciAsync` / `WciCoreAsync` / `WciSearch` / `WciExtractAsync` / `WciRelated` 及辅助函数；类注释改为四个端点。
3. `McpPolicy`：删 `chatacp-wci` 分支与 `IsMutatingWciMode`。
4. `Coax.AcpHost/McpRelay.cs:57`：`/health` 的 endpoints 改为 `tools / context / workers / todo`（顺带补上此前漏掉的 todo）。
5. `Coax.MockAgent/Program.cs:732`：mock 状态删 `chatacp-wci`。
6. `MainWindowViewModel.cs:2147-2156`：状态悬停的服务名映射改为四个端点，`todo` 不再落到 `mcp`。
7. 删 `server/thirdparty/mcp/wci-mcp.mjs`（全仓无 csproj / 脚本引用）。
- 验收：MCP 端点计数 4；四个端点的 `initialize` / `tools/list` 正常；`/mcp/wci` 返回 404。

### W3 工作台去页签条

1. `MainWindow.axaml`：`TabControl#WorkbenchTabs` 与六个 `TabItem` 拆除；Workers / Workflow 的 `Grid` 直接挂在 `WorkbenchHost` 的模板下；`wf*` 样式保留。
2. 代码引用改名：`MainWindow.axaml.cs:82`、`Lifecycle.cs:611`、`FlyoutLayout.cs:767`、`Probes.cs:654` 的 `WorkbenchTabs` 改指向新的内容根（如 `WorkbenchContent`）。
3. VM 删 `WorkbenchTab`、`OnWorkbenchTabChanged`、`AutomationTabIndex`、`ShowAutomationTab`；`WorkspaceState.WorkbenchTab` 与 `Probes.cs:1073,1153` 的保存 / 恢复一起删。
4. 页头 Automation 按钮 `isActive` 改绑 `AutomationPageOpen`，提示文案改为「自动化任务（顶层页）」。
5. `TrajectoryOnScreen` 去掉「工作台可见」这一支（`MainWindowViewModel.Session.cs:1153-1154`）。
- 验收：工作台可见时不出现内层页签条；`WorkbenchTab` 相关引用清零；页头 Automation 只在自动化页亮。

### W4 删除轨迹与自动化页签，迁移自动化遗留 UI

1. 删 `MainWindow.axaml:3381-3416`（轨迹）与 `:3424-3426`（自动化）。
2. 迁移旧 `AutomationPanel` 独有的三块能力到顶层 `AutomationPageView`：
   - cron 提醒列表（`AutomationPanel.axaml:191-211`）：运行时仍依赖 `AutomationPanelViewModel.Reminders`（`Probes.cs:1047`、`Inspector.cs:479`），页面上要能看到并「填入输入框 / 清空」。
   - Validation 设置与「运行验证」（`:221-225`；配置在 `ValidationSettings`）。
   - git 快照（`:285`；`AutomationService.CaptureGitSnapshotAsync`）。
3. 迁移完成后删除 `AutomationPanel.axaml` / `AutomationPanelViewModel` 以及 `WorkspaceState.AutomationPanel`；若保留面板 VM 作为纯调度载体，则把它降为非 UI 服务，并从设置 / 自动化页调用。
- 验收：顶层自动化页能完成提醒处理、验证配置与 git 快照；工作台无自动化页签；`rg "AutomationPanel"` 结果与保留方案一致。

### W5 旁观并入 Workers / Workflow

推荐形态（二选一，开工前定）：

- A：未选中 worker 时，右栏空态直接显示旁观列表（`Spectators` 已是跨 worker + workflow 的聚合）。
- B：worker 头部加一枚「旁观 N」按钮，打开右栏抽屉或浮层。

`Workers` 段头的 ToolTip 已显示旁观计数（`Overlays.cs:435`）。删除 `MainWindow.axaml:3349-3378` 的页签。

### W6 VPN 提为右栏同级页签

1. `DetailsTabKind` 追加 `Vpn = 6`（枚举只到 5；追加避免改动既有编号）。
2. `DetailsTabsViewModel`：`VpnTabOpen` 标志、`ShowVpnPanel`、`HasAnyDetailsTab`、`IsPaneTabOpen`、`SetPaneTabOpen`、`RefreshDetailsTabs` 标题 / 图标、`OpenDetailsTab` 与 `ApplyLayoutSelection` 的 0–5 边界、`NormalizeDetailsSelection`、`IsDetailsTabActive`、`BuildPaneTree` / `RestorePaneTree`、`SaveTo`。
3. `LayoutStore.MaxDetailsKind = 5` → 6；`NormalizeKinds` 的去重规则同步。
4. `MainWindow.axaml`：新增 VPN 宿主（`VpnPanel`），空态按钮组与 `+ ▾` 面板各加一枚入口；页签条顺序建议放在「Agent 运行」之后。
5. VPN 面板 VM 改为窗口级单例（`VpnService.Shared` 已是进程单例），不再由每个 `WorkspaceState` 各建一份；`WorkspaceState.VpnPanel` 相应删除或改为共享引用。
6. 快捷键 / 探针里 0–5 的边界检查同步。
- 验收：右栏页签条出现 VPN；打开 / 关闭 / 重启恢复；切工作区不重建 mihomo 客户端；旧布局文件（无 6）正常回退。

### W7 测试、探针与取证

1. 单测：
   - 删 `McpSurfaceParityTests.Wci_Manual_Entry_Still_Defines_Tools`；保留或改写 `Wanted_Servers_Exclude_Retired_Wci_Server`。
   - 删 `McpPolicyTests` 的两条 WCI 断言。
   - `DetailsTabsViewModelTests` 的 key 顺序断言随 VPN 页签更新；新增 VPN 页签显隐 / 恢复用例。
2. 探针：
   - `Evidence.cs:943-978` 的「遍历工作台页签」改为直接取证工作台内容根；删 `:960-962` 的 WCI 准备。
   - `:2018`（轨迹）与 `:2394`（自动化）改走会话头 Trajectory / 顶层自动化页。
   - `SessionLeakProbe.cs:172-192` 的 C 段删除，替换为别的按工作区隔离状态（如文件树 / 终端）。
   - `Probes.cs:277` 的运行时段删除 `wci=...`。
3. 验收命令（开工时按 AGENT.md §0 确认执行范围）：
   - `pwsh -File build.ps1 -Dev -Fast`
   - `dotnet test desktop/Coax.Desktop.Tests --filter "FullyQualifiedName~McpSurfaceParityTests|FullyQualifiedName~McpPolicyTests|FullyQualifiedName~DetailsTabsViewModelTests"`
   - `pwsh -File scripts/agent/probe.ps1 shot <工作台场景> -Full`（真实宿主截图 + 布局树）
   - 发布前跑一次 AOT gate。

## 5. 验收清单（整体）

| 项 | 判据 |
|---|---|
| WCI 页面 | 工作台无「WCI 视图」；`WciQuery/WciHits/WciStatusText` 绑定不存在 |
| WCI 工具 | 四个端点 `tools/list` 均无 `wci_*`；`/mcp/wci` 404；`chatacp-wci` 不再出现在 `Endpoints`、状态悬停、mock |
| WCI 索引 | `WciIndex` 文件与构造调用删除；不再读写 `index.json` / `cooccur.json` |
| 共享目录 | `memory_search`、TODO、Super Agent 报告、host 审计、workflow 库仍读写 `.wci/*` |
| 工作台 | 只有 Workers / Workflow，无内层页签条与标题 |
| 轨迹 / 自动化 | 会话头 Trajectory 与顶层自动化页功能完整；工作台无对应页签 |
| 旁观 | 仍可看到子代理流；入口在 worker 视图内 |
| VPN | 右栏同级页签可开合、可恢复；mihomo 不重复启动 |
| 构建 | 0 warning / 0 error；相关单测通过；探针全绿 |

## 6. 风险与对策

| 风险 | 对策 |
|---|---|
| 端点从 5 个变 4 个，`McpBridge` 里有三套硬编码映射（`Endpoints` / `BuildServerEntries` / `HandleRequestAsync`），漏一处会让端点错位 | W2 一次性改完，加一条端点名与 URL 对应的单测 |
| `wci.llm` / `wci.enabled` 仍被压缩记忆与编排规划读取 | 本轮保留读取；只删 `WciConfig` 与索引服务；设置页标签暂不改名，另立一批迁移 |
| `entry.wci` 仍控制 `host_context` 自动注入 | 保留；若后续重命名，默认值保持「开」以维持现状 |
| 自动化旧面板的提醒 / 验证 UI 被删后没有入口 | W4 先迁移再删除；`AutomationPanelViewModel.Reminders` 的运行时投递不能断 |
| 右栏页签新增 kind 6 超出旧边界常量 | 同步 `LayoutStore.MaxDetailsKind`、`ApplyLayoutSelection`、`OpenDetailsTab`、`NormalizeDetailsSelection`、`NormalizeKinds` |
| 探针按页签下标取证，删页签后静默取错内容 | W7 把页签遍历改为按内容根 / 按 key 定位，跑一次 `-Full` 对照截图 |
| `.wci` 目录容易被误解为 WCI 索引一并删除 | 文档与提交说明写明：只删索引文件与工具，保留记忆 / TODO / 报告 / host / workflow 目录；用户磁盘上的索引文件不主动删 |

## 7. 开工前置

1. 按 AGENT.md §0 确认三项：自动编译检查、自动运行测试、允许新增 / 修改测试代码。
2. 确认 §3 的 D3–D6（轨迹、自动化、旁观、VPN）与 W5 的 A/B 形态。
3. 确认 VPN 是否就放右栏页签；若改为设置页，W6 整体替换。
