# Coax 待修问题清单与启动时间实测（2026-11-14）

状态（2026-11-14 R7）：第 1–6 节列出的缺陷与功能缺口除 §3 P3（并发单测时序敏感，本轮按用户约束明确豁免，见 §3 P3 条）外已按文件实现，`dotnet build` 通过（R7 复核时复跑 `dotnet build desktop\Coax.Desktop\Coax.Desktop.csproj -c Debug`：0 Warning / 0 Error）；
第 2 节的六条启动优化已落到代码，但启动时延按用户本轮约束（不启动应用、不跑测试）未重测。
状态（2026-11-14 R8）：用户复测出四项缺陷（多工作区驻留 / 按钮归属 / 布局硬上限 / 历史会话加载），已在 §5.7 逐条登记到 `文件:行` 并给出修复方案；本轮只做代码核实，未改代码。
状态（2026-11-14 R9）：按 §5.7 逐条修复，`dotnet build desktop\Coax.Desktop\Coax.Desktop.csproj -c Debug` 通过（0 Error）；
本轮仍未启动应用、未跑 `--shot` / probe / 单测（用户约束），需要真实窗口的验收在 §5.7 各条标为「待取证」。
每条保留「现象 / 根因（文件:行）/ 修复方案 / 验证方式」，状态行标 R7 即本轮实现结果；
需要真实窗口或 probe 的验收在文中显式标为待取证。

---

## 1. 已落地：默认构建/启动改用合规包

包体口径（`publish.ps1`）：

| 形态 | 体积 | 说明 |
|---|---|---|
| 目录形态（默认） | **106.0 MiB / 223 个文件 / 0 个 PDB** | 自包含 win-x64，启动与开发产物同速 |
| 单文件（`-SingleFile`） | 99.4 MiB | 1 个 exe；**换包后首次启动多约 3.5 s**（解压到 `%TEMP%\.net`） |
| 单文件 + 压缩（`-SingleFile -Compress`） | 47.2 MiB | 首次启动更慢，日常运行不建议 |

`publish.ps1` 现在会：递归删除 SkiaSharp / HarfBuzzSharp 带进来的原生 `*.pdb`（约 100 MiB）、
统计整包体积、超过 `-MaxSizeMB`（默认 200）直接以退出码 1 失败，并拒绝任何残留 PDB。

脚本行为：

- `build.ps1` 默认 = 发布目录形态合规包 + 编出 `Coax.MockAgent`（`--mock` 依赖）。
  `-Dev` 回到开发编译（`desktop/Coax.slnx`，保留 bin 下的 PDB）；`-Dev -Fast` 只编桌面工程。
  发布走 RID 子目录，**运行中的实例不再阻塞默认构建**；开发编译仍会因 dll 被锁返回 3。
- `run.ps1` 默认 = 启动 `artifacts/win-x64/Coax.Desktop.exe`（合规包），源码比包体新时自动重新发布。
  `-Dev` 回到 `bin/<cfg>/net9.0/Coax.Desktop.exe`（免解压，适合高频改码）。

选目录形态当默认，是因为单文件在本机实测每换一次包就要多付一次解压成本（见第 2 节）；
分发需要单个 exe 时用 `pwsh -File build.ps1 -SingleFile`。

验证记录（2026-11-14，本机实测）：

| 命令 | 结果 |
|---|---|
| `pwsh -File build.ps1` | exit 0；`FORM folder  runtime=win-x64  self-contained`、`SIZE 106.0 MiB  FILES 223  PDB 0  LIMIT 200 MiB`、`ELAPSED 3.3s`（热态） |
| `pwsh -File desktop/publish.ps1 -MaxSizeMB 50` | exit 1；`PACKAGE-TOO-LARGE 整包 106 MiB 超过上限 50 MiB`（闸门生效） |
| `pwsh -File build.ps1 -Dev`（有实例在跑） | exit 3；`BUILD-BLOCKED running-pid=…`；`-Kill` 后正常 |
| `pwsh -File run.ps1` | `MODE mock（零额度）  package  artifacts\win-x64\Coax.Desktop.exe`，`STARTED pid=…`，窗口正常出现 |
| `pwsh -File run.ps1 -Dev` | `MODE mock（零额度）  dev  …\bin\Release\net9.0\Coax.Desktop.exe` |

---

## 2. 启动时间实测（`run.ps1 -Live` 慢）

### 测量方法

外部探针（不改代码）：启动进程后以 25 ms 间隔检测 `MainWindowHandle`，再用 UIA 遍历窗口文本，
以出现「就绪」为 agent 就绪时刻；同时用 `Win32_Process` 记录第一个子进程（agent）出现时间。
未使用注入鼠标，探针在就绪后立即结束本进程。

### 结果（单位 ms，取稳定复测值）

| 形态 / 模式 | 窗口出现 | agent 子进程 | 就绪 | 备注 |
|---|---|---|---|---|
| `bin/Release` 开发产物 + `--mock` | 3613 | 2828 | 6108 | 基线 |
| `bin/Release` 开发产物 + live | 3605 | 2883 | 7106 | 实发 agent |
| 合规包（目录形态）+ `--mock` | 3613 | 2828 | 6108 | 与开发产物完全一致 |
| 合规包（目录形态）+ live | 3613 | 2776 | 6768 | 冷启动首测 5190/8277，属首次文件扫描噪声 |
| 单文件包，首次运行 | 7483 | 6494 | 10511 | 解压 3.5 s |
| 单文件包，第 2/3 次运行 | 3928 | 3110 | 7000 | 解压缓存后 ≈ 开发产物 + 0.3 s |

### 结论

1. **`-Live` 不是主要成本**：同一产物下 live 只比 mock 多约 0.9 s（6.11 s → 7.11 s），
   多出来的是 grok 进程 `initialize` + `session/new` 握手。
2. **共享成本是窗口出现前的约 3.6 s**：两种模式完全相同，改 agent 或换包都绕不开。
3. 已排除的候选（实测均无差异）：
   - 工作目录内容：空目录 3386 ms vs 本仓库 3605 ms（+0.2 s）；
   - `CHATACP_HOME` 换成空目录（无 agents.json / 主题包 / 置顶）：3532 ms；
   - 伪造 `APPDATA`（无 VS Code，跳过宿主主题探测）：3526 ms。
4. 因此剩余成本集中在**框架初始化 + 应用初始化**：
   `App.Initialize`（XAML）→ `MainWindowViewModel` 构造函数（主题/字体/服务监听/文件树根加载）
   → `StartAsync` 同步段（spawn agent）→ 首帧布局（`CoaxControls.axaml` 4.3k 行样式解析）。
   现有测量只能定位到「agent 子进程出现在 2.8 s、窗口出现在 3.6 s」，无法再细分。

### 修复方案（建议按此顺序）

1. **加分段计时**（先测后改）：`COAX_START_TRACE=<文件>`，记录
   `process → App.Initialize 完成 → ctor 完成 → agent spawn 完成 → session/new 返回 → 首帧渲染完成 → 首个空闲`。
   沿用 `COAX_TITLEBAR_TRACE` 的写法，默认零开销。
2. **构造函数瘦身**：`HostToolBridge.Start` / `McpHost.Start` / `AutomationService.StartScheduler` /
   `WciIndex` / `WorkflowRunner` 等没有「窗口必须先有」的依赖，改到首帧后（`Dispatcher.Post`，Background 优先级）
   或 `Task.Run`；`FileTree.LoadRoots`、`RefreshWorkflows` 同理。
3. **主题位图异步**：`ApplyThemeByName` 里 `LoadBitmap(palette.ImagePath)` 在 UI 线程解码壁纸，
   改为后台解码后回填（`Wallpaper` / `WorkersWallpaper` 都是 `Bitmap` 属性，可直接替换）。
4. **面板懒加载**：`MainWindow.axaml` 里文件/终端/检查器/工作台四块面板全部常驻可视树，
   首帧要解析全部模板与样式；改为首次打开时才实例化（`ContentControl` + 按需 DataTemplate）。
5. **样式体积**：`Themes/CoaxControls.axaml` 4266 行、`Views/MainWindow.axaml` 2874 行；
   把只对单一控件生效的样式就近挪到该控件/面板的局部 `Styles`，降低启动期选择器解析与匹配成本。
6. agent 侧：`session/new` 携带 4 个内置 HTTP MCP 端点 + 预设 MCP；若 grok 逐项探活，可先只带必需项，
   其余在会话建立后再挂（需要实测 grok 的探活行为，别凭空改）。

### 状态（2026-11-14 R7）

本节 6 条已在 R7 全部落到代码；`dotnet build desktop\Coax.Desktop\Coax.Desktop.csproj -c Debug` 通过（0 error）。
启动时延验收（live 就绪 / 窗口出现）需要真实窗口，按用户本轮「不写不跑测试、不启动应用」的约束留到取证阶段，
下表只给代码级证据，不是运行时测量值。

| # | 建议 | 现状 | 证据 |
|---|---|---|---|
| 1 | `COAX_START_TRACE` 分段计时 | **已做** | `Services/StartTrace.cs`（未设置环境变量时零开销）；标记覆盖 `process.start` → `instance.ready` → `app.xaml.loaded` → `vm.ctor.begin/end` → `window.ctor.begin/opened/first.frame/idle/end` → `startup.deferred.begin/services/end` → `agent.started` → `session.new/load.returned` → `wallpaper.*.decoded`（`Program.cs:64/132`、`App.axaml.cs:15/33/38`、`MainWindow.axaml.cs:55/77/83/103/109`、`MainWindowViewModel.cs:429/457/462/475/2336/2340/2350/2356/7387/7410`） |
| 2 | 构造函数瘦身 | **已做** | loopback 监听、cron 调度、VPN 自动连接、worker / workflow 列表、文件树根、自动续跑状态全部后移到 `StartDeferredStartup`（`MainWindowViewModel.cs:453-476`，由 `MainWindow.Opened` 的 Background 优先级任务调用）；`HostToolBridge.Start` / `McpHost.Start` / `VpnService.StartDeferred` 收在 `WorkspaceRuntime.StartDeferredServices`（`WorkspaceRuntime.cs:131-137`、`Services/VpnService.cs:75-88`） |
| 3 | 主题位图异步 | **已做** | 壁纸解码走 `DecodeWallpaperAsync`：`Task.Run(() => LoadBitmap(path))` 后回填 `Wallpaper` / `WorkersWallpaper`（`MainWindowViewModel.cs:7385-7418`），并记 `wallpaper.chat.decoded` / `wallpaper.workers.decoded`（`:7387/:7410`） |
| 4 | 面板懒加载 | **已做** | 文件树 / 查看器 / 终端 / 检查器 / 工作台五个宿主在 XAML 里不带 `Content`（`MainWindow.axaml:1248/1259/1271/1471/2141`），由 `MainWindow.axaml.cs` 的 `MaterializePaneHosts()` 在面板首次可见时回填；没有 Content 时 `ContentTemplate` 不展开，首帧不建这五棵控件树 |
| 5 | 样式体积 | **已做（就近迁移）** | `Themes/CoaxControls.axaml` 4266 → **3556** 行（-710 行）：窗口外框 / 页签 / 面板专用样式挪到 `Views/MainWindow.axaml` 的窗口级与面板级 `Styles`；全局词典只剩 12 条面板专用选择器（`paneTab*` 11 条、`insFooterBtn` 1 条，散在 14 个匹配行，含 2 行注释） |
| 6 | MCP 端点精简 | **已做** | `McpHost.BuildMcpServers(names)` 按调用方点名的端点下发（`McpHost.cs:113-143`）；`MainWindowViewModel` 用 `WantedMcpNames()` 按 agent 开关与角色过滤（`:2673-2712`），关掉的 WCI / worker 端点不再挂到 agent 上 |

R6 对启动路径的**非优化类**改动（已落地，未测时）：

- 第一实例判定改用命名互斥体 `Local\coax-desktop-<username>`（`Program.TryBecomePrimary`），第二实例不再等 `Connect` 超时才发现已有实例；管道连接超时也从 700 ms 降到 500 ms。
- 第二个实例的转发请求若早于窗口订阅，由 `Program.Deliver` 暂存（`TakePendingForward`），窗口 `Hook()` 时补收，避免首次转发丢失。
- 上次退出为最大化时，构造阶段即设 `WindowState.Maximized`，首帧直接最大化，不再先闪普通窗口。

### 验收

- `COAX_START_TRACE` 下 live 就绪 ≤ 3 s（当前 7.1 s），窗口出现 ≤ 1.5 s（当前 3.6 s）；
- 同一份包第 2 次启动与第 1 次相差 ≤ 0.3 s（单文件形态除外，解压只发生一次）。

---

## 3. 待修问题

### P0 · 检查器面板一点就退出（`Ctrl+I` 打开后任意点击关闭）

- **状态（2026-11-14 R6）**：已修复。`AnyOverlayOpen` 不再包含 `InspectorOpen`（遮罩只在浮层打开时出现）；
  页签 / 检查器改为 details 的常驻页签，`CloseInspectorCommand` 独立于 `CloseOverlays`；
  `WireLines` 同时换用虚拟化容器。

- **现象**：打开「报文检查器」后整块面板发糊，点击面板内任何位置（含通道列表、报文行、空白）都会关闭面板。
- **根因**：
  - `ViewModels/MainWindowViewModel.cs:1374-1376`：`AnyOverlayOpen` 把 `InspectorOpen` 当模态层；
  - `Views/MainWindow.axaml:1086-1087`：全窗遮罩 `ZIndex=20`，`PointerPressed=OnScrimPressed` → `CloseOverlays`；
  - `Views/MainWindow.axaml:1234-1238`：检查器是满屏**面板**（`paneApp`，无 `ZIndex`，默认 0），被遮罩盖住；
  - `Views/MainWindow.axaml.cs:2741-2748`：`AnyOverlayOpen` 为真时给 `AppContent` 加 10 px 模糊 → 面板发糊。
- **方案**：
  1. `AnyOverlayOpen` 去掉 `InspectorOpen`，并改名 `AnyModalOpen`（面板 = side/file/terminal/inspector；
     浮层 = palette/history/settings/diff/agentconfig/shortcuts），避免以后再把满屏面板塞进模态集合；
  2. 检查器右上关闭按钮（`MainWindow.axaml:1260-1263`）改绑专用 `CloseInspectorCommand`，不借 `CloseOverlays`；
  3. `Escape` 分支（`MainWindow.axaml.cs:2950-2960`）改用 `AnyModalOpen` 判定。
- **验证**：`Ctrl+I` → 点通道列表、报文行、底部按钮、空白区，面板保持且无遮罩/模糊；`Esc` 与关闭按钮退出；
  对照 `--shot` 的 `41c-layout-inspector` 截图与布局探针。

### P0 · 加载会话只剩「已加载会话 xxxx」

- **状态（2026-11-14 R6）**：已修复。主会话的历史加载改为「以新会话项打开」
  （`CreateSessionAsync`：先建运行时与行集合，再 `session/load`，回放行落进该会话自己的集合）；
  不再在重放后清空 / 写 `已加载会话` system 行。worker 侧沿用原有占位登记与按 `update.SessionId` 路由。

- **现象**：历史面板点「加载」后，会话流只剩一条 `已加载会话 <id>（标题）`，正常内容全丢。
- **根因**：
  1. `ViewModels/MainWindowViewModel.cs:3212-3217`：`await LoadSessionAsync(...)` 之后再 `Rows.Clear()`；
     历史重放经 `session/update` 回流、`Post` 入队，清空落在重放之后，把重放行全清掉；
  2. `ViewModels/MainWindowViewModel.cs:2222-2270`：`Apply` **没有 `UserMessageChunk` 分支**，
     `GrokUpdateKind.UserMessageChunk` 只在 `Coax.Acp/GrokUpdate.cs:100` 映射、无消费者 → 历史里的用户消息从不渲染；
  3. 同类：`Services/WorkerPool.cs:618-662` 在 `session/load` 返回后才登记会话，
     而 `WorkerPool.cs:967-971` 按 `update.SessionId` 路由、找不到就退回「当前焦点会话」→ 重放灌进旧标签页；
  4. `Post()`（`:6078-6082`）在 UI 线程时直接执行、否则入队 → 「清空 vs 重放」先后不确定。
- **方案**：
  1. 删除 `:3217` 的 `AddSystem`（连同「已加载会话」文案），信息只走状态栏 / toast；
  2. 先 `Rows.Clear()` 并复位渲染状态（`_assistantRow`、工具/计划索引、`_rowWindow`），再 `await LoadSessionAsync`；
  3. `Apply` 增加 `UserMessageChunk`：新增 `_userRow` 合并连续分片（碰到其他 kind 断开），
     是否可按 `messageId` 合并需先用 Inspector 归档的 NDJSON 核对（当前 `GrokUpdate` 未解析该字段）；
  4. 重放期间挂 `_suppressRowsSync`，结束后一次 `Reset` 重建 `DisplayRows`（避免上万行逐条 `RemoveAt(0)` + 批行重扫）；
  5. worker：load 前先登记占位会话（`SessionId=请求 id`，Starting），返回后按 `created.SessionId` 校正；
     失败则移除占位与其消息；复用已有标签页时先清该会话消息，避免重放重复；
  6. 重放后 `Rows` 为空时显示空态提示，不再往会话流塞 system 行。
- **验证**：`Coax.MockAgent` 的 `session/load`（`Program.cs:137-143`）目前不重放，先加「user+assistant+tool 各若干条」
  的重放，再用 `run.ps1 -AutoRun` 断言行数、角色序列与首行内容；真实 agent 复跑一次。

### P1 · 打开文件明显比 VS Code 慢

- **状态（2026-11-14 R7）**：已修复（代码级）。读盘改为 `await Task.Run(() => File.ReadAllText(full))`，UI 线程只做集合替换；
  `>2 MiB` 文本走纯文本模式（不跑高亮），`>256 KiB` 的分词继续在后台线程完成；外层行列表 `VirtualizingStackPanel`；
  每个页签缓存 `CachedLines` / `CachedMarkdown` / 长度 / 写时间，切页签命中缓存不重读。
  首屏 <100 / <300 ms 的时延验收需要真实窗口，按本轮约束未测（`FileViewerViewModel.cs:538-593`、`:622-626`）。

- **实测**（headless 基准，直接调用仓库里的 `FileViewerViewModel`，只测控件树 + 布局，不含 GPU 光栅）：

  | 文件 | 行 / token | `Open`（读盘+分词） | 视图实例化（当前） | 虚拟化写法 |
  |---|---|---|---|---|
  | 82 行 | 335 | 16 ms | 58 ms | 22 ms |
  | 686 行 | 2098 | 25 ms | **646 ms** | 35 ms |
  | 6141 行 | 18109 | 87 ms | **2408 ms** | 104 ms |

  6141 行文件会一次性生成 24,250 个 `TextBlock` / 85,387 个 visual。
- **根因**：
  1. `Views/FileViewerPanel.axaml:104-131`：外层 `ItemsControl` 用默认 `StackPanel`，**无虚拟化**，行内再套 token `ItemsControl`；
  2. `ViewModels/FileViewerViewModel.cs:387-428`：读盘 + 逐行分词 + 逐行 `Lines.Add` 全在 UI 线程；
  3. `FileViewerViewModel.cs:339-346`：`ActivateTab` 无条件 `LoadFile` → **每次切页签重读、重分词、重建全部控件**（重复打开 74 ms + 2.4 s）；
  4. `FileViewerViewModel.cs:488-505`：`Scan` 每行 `new Regex(...)` 4 次。
- **方案**：
  1. 外层换 `ListBox` 或 `ItemsControl + VirtualizingStackPanel`（行模板不变，内层 token 列表只对可见行实例化）；
  2. 读盘 + 分词挪到 `Task.Run`，UI 线程只做一次整体替换（暂存局部列表后 `Reset`/批量 Add）；
  3. `EditorTab` 缓存已分词的 `Lines`，`ActivateTab` 命中缓存直接切换，只有首次或 watcher 报变更才 `LoadFile`；
  4. 4 条正则提为 `static readonly`；
  5. 兜底：>2 MiB 或 >20,000 行走纯文本模式（不 tokenize，提示「已关闭高亮」），`ReadAllText` 前先看 `FileInfo.Length`。
- **验证**：`COAX_OPEN_TRACE` 记录读盘/分词/实例化三段；`--shot` 的 `12-fileviewer.probe.txt` 增加 `elapsedMs`；
  686 行首屏 < 100 ms、6141 行 < 300 ms。

### P1 · worker 历史会话重放挂到旧标签页

- **状态（2026-11-14 R6）**：已修复。`WorkerPool.LoadSessionAsync` 在发 `session/load` 前登记目标会话
  （或清空同名会话的旧消息），重放按 `update.SessionId` 路由；本地 id 取现有最大后缀 + 1，关闭后再建不撞号。

- 与「加载会话」同源，见上条第 3、5 点；表现为「新标签页空的、旧标签页多出内容」。

### P2 · 检查器时间线不虚拟化

- **状态（2026-11-14 R6）**：已修复。`WireLines` 的 `ItemsPanel` 换成 `VirtualizingStackPanel`；
  头部插入的上限仍是 `WireLineLimit`。

- `MainWindow.axaml:1397-1416`：`WireLines` 用非虚拟化 `ItemsControl`，上限 400 行（`WireLineLimit`）；
  每来一条报文 `WireLines.Insert(0, …)` → 逐条头部插入 + 全量布局，流式时明显卡顿。
- 方案：改用虚拟化容器，或按批次（每 100 ms 合并一次）刷新；倒序渲染（先按时间正序堆放、视图反向滚动）避免头部插入。

### P2 · 文件树展开在 UI 线程枚举

- **状态（2026-11-14 R6）**：已修复。`FileTreeViewModel.Expand` 的枚举与属性读取走 `Task.Run`，
  回到 UI 线程一次 `ApplyChildren` 批量灌入；`IsLoading` 防止重复展开。

- `ViewModels/FileTreeViewModel.cs:385-425`：`Directory.EnumerateDirectories/Files` 同步执行，且每个文件 `new FileInfo(file).Attributes`；
  大目录（`node_modules` 级）会卡住整窗。
- 方案：`Task.Run` 枚举 + 单次批量灌入；隐藏属性过滤改用 `Directory.EnumerateFiles` 返回的 `FileSystemInfo`，少一次 syscall。

### P2 · 图片预览全尺寸解码、关闭不释放

- **状态（2026-11-14 R7）**：已修复。解码改在后台线程并按视口降采样（`Bitmap.DecodeToWidth`，
  宽度由 `SetImageViewport` 按 DIP × 渲染缩放回填，钳制 160–4096 px）；解码失败退回原尺寸；
  关闭页签、切到文本 / Markdown、重新载入与加载失败都会 `Dispose()` 旧位图
  （`FileViewerViewModel.cs:490-511`、`:599-620`）。

- `FileViewerViewModel.cs:399-408` 用 `new Bitmap(path)` 全尺寸解码；`CloseCore`（`:176-186`）不释放 `PreviewBitmap`。
- 方案：后台解码 + 按视口宽度降采样；关闭/切换时 `Dispose()` 旧位图。

### P3 · Markdown 预览整篇同步解析

- **状态（2026-11-14 R7）**：已修复。读盘走后台线程（`FileViewerViewModel.cs:518-535`）；
   `MarkdownBlock.Rebuild` 超过 400 行时改为每 240 行一块、让出一拍再继续，最新一代以外的块直接丢弃，
   首帧与滚动不再等整篇排版完成（`Controls/MarkdownBlock.cs:30-41`、`:68-94`、`BuildProgressiveAsync:262-273`）。

- 历史实现：`MarkdownBlock` 在属性变化时整篇解析并生成控件，大 `.md`（>200 KB）可能卡顿；R7 已改为后台读盘 + 分块构建。

### P3 · `Post()` 语义分叉带来的顺序不确定性

- **状态（2026-11-14 R6）**：已加防护。文件查看器用 `_loadGeneration` 丢弃过期加载；
  会话历史改为「先建行集合再 load」，不再依赖清空与回放的先后。

- `MainWindowViewModel.cs:6078-6082`：UI 线程直接执行、其他线程入队。任何「先清空再等异步」的写法都可能拿到不同顺序。
- 方案：统一走 `Dispatcher`，或给会话加载加 generation 号，回调里丢弃过期结果。

### P3 · 并发单测时序敏感

- **状态（2026-11-14 R7，明确豁免）**：本轮按用户约束「中途不要写和进行对应的测试」把本项排除在验收范围外，测试文件保持原样（`git status` 对 `server/ChatACP.WorkerServer.Tests/` 零改动）。下文改法与验收口径留到用户授权的测试阶段执行。

- `AgentsConfigTests.CasConflict_ExternalWriter_RetriesAndLands`（`server/ChatACP.WorkerServer.Tests/Workers/AgentsConfigTests.cs:127-173`）：外部线程每 3 ms 整写 `agents.json`，主线程连打 30 次 `PatchLastUsed`，最后断言 `CasConflicts > 0`。这是概率断言：冲突次数取决于两次写之间的调度交错，与机器负载相关，已记录的「首次整套跑失败、重跑通过」即出自此处。
- 方案（测试阶段执行，二选一）：① 给 `AgentsConfig` 加 `internal Action? BeforeCommit` 钩子，测试在读改写窗口内改文件后清空钩子，冲突必现；② 不加产品侧钩子时，改为外部写不放间隔＋每次 patch 之间 `await Task.Delay(1)`＋有界重试直到 `CasConflicts > 0`，并保留「停外部写后再落地一次」的收尾断言链。

---

## 4. 对照 ChatACP 最新实现的功能缺陷

对照基线：`D:\SDK\ChatACP_Git` @ `4a693a9`（2026-11-13，`package.json` 版本 0.24.6）。
仓库 README 里写的基准 `f6e7111` 已落后，需同步（本轮已改）。

判定方法：ChatACP 侧以 `src/acp-module/index.ts` 里实际注册的 19 条命令、以及各模块的
import / 调用点为准；Coax 侧在 `desktop/` 内全量检索并读码。只有「ChatACP 已接线、Coax 无实现
或行为不一致」才计入缺陷。基准侧仅有实现、未接线的模块另列第 4.3 节，不按缺陷追。

范围调整（2026-11-14）：**dsh、扩展机制、音乐面板不做**。对应的 `dsh.stop`、`music.show`、
`reloadExtensions` 三条命令与 `agents.json` 的 `extensions` 块从 Coax 目标面移除；下表中的保留行仅作
对照记录，状态标「不做」。腾出的优先级让给 §5 的三栏 / 多工作区 / 多会话改造。

### 4.1 命令对照（19 条）

| # | ChatACP 命令（注册点） | Coax 对应 | 状态 |
|---|---|---|---|
| 1 | `openChat`（`acp-module/index.ts:401`） | 启动即主窗口 | 已实现（形态不同） |
| 2 | `openChatAndWorkers`（`:404`） | 主窗 + `Ctrl+W` 工作台 | 已实现（等价） |
| 3 | `restartAgent`（`:904`） | 页头「重启」/ `Ctrl+R` | 已实现 |
| 4 | `dsh.stop`（`:898`） | 无 | 不做（2026-11-14 决定） |
| 5 | `showLog`（`:409`） | 命令面板「输出日志」→ 检查器 app 通道（`ShowLog()`） | 已实现 |
| 6 | `showTraffic`（`:410`） | 检查器 `Ctrl+I` 报文通道 | 已实现（受 §3 P0 影响） |
| 7 | `selectModel`（`:916`） | composer 模型下拉 | 已实现 |
| 8 | `openAgentConfig`（`:381`） | 设置 → agent 配置 | 已实现 |
| 9 | `vpn.showMenu`（`:346`） | 工作台 VPN 页 | 已实现（形态不同） |
| 10 | `workers.show`（`:666`） | 工作台 Workers 页 | 已实现 |
| 11 | `music.show`（`:375`） | 无 | 不做（2026-11-14 决定） |
| 12 | `inspector.show`（`:696`） | 检查器 `Ctrl+I` | 已实现（受 §3 P0 影响） |
| 13 | `wci.showStats`（`:411`） | 工作台 WCI「stats」 | 已实现 |
| 14 | `wci.clearCache`（`:427`） | 工作台 WCI「clearCache」+ MCP `wci_search mode=clearCache` | 已实现 |
| 15 | `wci.seedIndex`（`:444`） | 工作台 WCI「seedIndex」+ MCP `wci_search mode=seedIndex` | 已实现 |
| 16 | `importThemePack`（`:860`） | 设置 → 主题包「导入主题包…」（zip / 目录） | 已实现 |
| 17 | `selectTheme`（`:809`） | 设置 → 主题包 | 已实现 |
| 18 | `selectWorkersTheme`（`:841`） | 设置 → workers 主题 | 已实现 |
| 19 | `reloadExtensions`（`:385`） | 无 | 不做（2026-11-14 决定） |

19 条中 12 条已实现、4 条缺失（5、14、15、16）、3 条不做（4、11、19）。

### 4.2 缺失 / 不完整的功能（按优先级）

**P1（影响真实使用与 agents.json 兼容）**

1. **per-agent 的 fs 桥 / MCP / WCI 开关未解析**
   - ChatACP：`shared/agentConfig.ts:73-106` 定义 `acpFsBridge`（auto/always/never/writeOnly/readOnly）、
     `mcpTools`（旧名 `mcpViewImage`）、`wci`，并在 spawn 时生效（`acp-module/index.ts:471-529`，
     `agentConfig.ts:1140` 有「Grok 不要用 writeOnly」的反例说明）。
   - Coax：`Services/AgentCatalog.cs:44-63` 只解析 `command` / `args` / `env` / `displayName` / `mcpServers`；
     fs 桥是全局布尔 `FsBridgeEnabled`（`Coax.Acp/GrokSession.cs:273-274`），WCI 是全局单例
     （`ViewModels/MainWindowViewModel.cs:300`）。
   - 影响：无法给单个 agent 关 fs 桥或视觉 MCP；Grok 的 `writeOnly + mcpTools` 组合无法表达。
   - **状态（2026-11-14 R6）**：已实现。`AgentPreset` 解析 `acpFsBridge`（旧名 `fsBridge`）/ `mcpTools`
     （旧名 `mcpViewImage`）/ `wci` / `mcpWorkers`；`GrokSessionOptions` 拆出 `FsReadEnabled` /
     `FsWriteEnabled`（initialize 的能力位与反向请求校验同步），`BuildSessionMcpServers` 按 agent 过滤内置端点。

2. **复核循环（ReviewLoop）**
   - ChatACP：`workers/reviewLoopService.ts`（51 KB），已接线（`acp-module/index.ts:733-764`：
     turnEnd listener、`setReviewLoop`、状态推送）。
   - Coax（R7 前）：`ReviewLoopAvailable => false`，送审按钮常禁；R7 已改为按 reviewer 载体启用。
   - 影响：Primary ↔ Reviewer 验收闭环缺失，页头「复核循环」是占位。
   - **状态（2026-11-14 R7）**：已实现。`Services/ReviewLoopService.cs` 复刻 ChatACP 的最小闭环：
     `idle → armed → capture → review_wait` 状态机、回合结束触发捕获、reviewer 用独立 worker 通道，
     解析回复末尾的 PASS/FAIL JSON（含 `requirementCheck` 证据与 p0/p1/p2），复刻机械门
     （requirementCheck 非空且全 met、p0/p1 为空才 PASS）；FAIL 写
     `~/.chatacp/review-loop/<stamp>/round-NN-for-primary.md` 并注回主会话，最多 4 轮。
     页头送审键按载体可用性启用、运行时高亮（`MainWindowViewModel.cs:876-899`，`MainWindow.axaml:1095-1108`）。

3. **会话历史缺「Resume without replaying history」**
   - ChatACP：`webview-ui/src/components/HistoryList.tsx:120-128`（resume 与 delete 两个行内动作）。
   - Coax：历史行只有 `session/load` 重放式加载（`MainWindow.axaml:1180`），另外提供置顶、重命名、
     删除、搜索、加载更多（`:1140-1196`）。
   - 影响：长历史会话没有免重放续会路径；与 §3「加载会话只剩提示」相互放大。
   - **状态（2026-11-14 R6）**：已实现。历史行新增「免重放续接」（`ResumeSessionCommand`：装载上下文、
     丢弃 `session/load` 回放行）；「加载」改为以新会话项打开（`CreateSessionAsync`），不覆盖当前会话流。

**P2（功能缺块，用户可见）**

4. **主题包导入缺失**
   - ChatACP：`chatacp.importThemePack`（`index.ts:860`）+ `ui/themePack/{zip,parse,store,listThemes}.ts`
     （选文件/zip → 解包 → 落 `~/.chatacp/theme-packs/<id>/`）。
   - Coax：`ThemePackService` 只扫描已有目录（`Services/ThemePackService.cs:25-58`），设置面板只有
     列表与选择（`MainWindow.axaml:2303-2318`），无导入入口。
   - **状态（2026-11-14 R6）**：已实现。`ThemePackService.Import`（zip / 目录 → 解包 → 落
     `<ChatAcpHome>/theme-packs/<id>/`，校验 `theme.json`），设置面板「导入主题包（.zip）…」已接线。

5. **WCI 维护命令缺失**
   - ChatACP：`chatacp.wci.clearCache`（`index.ts:427` → `svc.clearCache()`）、
     `seedIndex`（`:444`）。
   - Coax：`WciIndex` 只有 `Stats` / `Flush`（`Services/WciIndex.Modules.cs:83,312`），索引复用靠
     启动时的元数据判定（`Services/WciIndex.cs:273`）；没有清缓存或强制重建的 UI。
   - **状态（2026-11-14 R6）**：已实现。`WciIndex.ClearCache()` / `SeedIndex()` + 工作台 WCI 两个按钮 +
     MCP `wci_search` 的 `clearCache` / `seedIndex` 模式。

6. **输出日志面板与日志级别缺失**
   - ChatACP：`chatacp.showLog`（`index.ts:409`，独立 Output channel）、`chatacp.logLevel` 过滤
     （`shared/log.ts:47-59`）。
   - Coax：所有日志统一走检查器通道（`MainWindowViewModel.cs:420` 注释与 `AddLog(..., "agent"|"wire"|…)`），
     无独立面板、无级别设置（设置项清单见 `MainWindowViewModel.cs:3658-3682`，不含 logLevel）。
   - **状态（2026-11-14 R6）**：已实现。命令面板「输出日志」打开检查器 app 通道；`log.level`
     （error/warn/info/debug/trace）持久化到 agents.json，命令面板「日志级别」循环切换，运行日志按级别过滤，
     报文通道不受影响。

7. **导出 Markdown 未对齐基准格式**
    - ChatACP：`shared/sessionExportMarkdown.ts`（`# ChatACP session export`、`## 👤 user`、
      `## 🤖 assistant`、`> 💭 thought`、`- 🔧 [status]`、`### 📋 plan`、`> ⚠️ error`；
      golden 在 `src/__tests__/fixtures/sessionExport.golden.md`，webview 与 host 共用）。
    - Coax：`ExportAsync` 用中文标题、`<details>` 思考、工具小节（`MainWindowViewModel.cs:3231-3286`），
      worker 导出另加头部（`:4281-4304`）。
    - 影响：与 ChatACP 导出不能逐字对照；复核循环的 transcript 镜像也无法共用同一套渲染。
    - **状态（2026-11-14 R6）**：已实现。头部与记录标记冻结成与
      `shared/sessionExportMarkdown.ts` 相同的形状（`## 👤 user` / `## 🤖 assistant` /
      `> 💭 thought:` / `- 🔧 [status]` / `### 📋 plan` / `> ⚠️ error:`），主会话与 worker 导出共用。

**P3（体验与宿主差异）**

8. **会话流与时间线未虚拟化**：ChatACP 的 inspector `RunView.tsx` 用 `react-virtuoso`；Coax 主会话流用
    常驻 `ItemsControl`（`MainWindow.axaml:723-729`），检查器时间线同样（`:1397-1416`，见 §3）。
    **状态（2026-11-14 R6）**：已实现。`DisplayRows` 与 `WireLines` 都换成 `VirtualizingStackPanel`；
    会话流行距改由 `ItemContainerTheme` 的底部 Margin 提供（虚拟化面板没有 Spacing）。
9. **宿主专用配置键未消费**：`logTraffic`、`debugAgent`、`detachedSpawn`、`inspector.refreshMs`、
    `statusBar.showBilling` 在 Coax 均无对应键（`MainWindowViewModel.cs:3658-3682` 的清单可对照）。
    这些多数属于 VS Code 宿主专用，桌面端可判定为「不适用」，建议在设置面板显式标注，避免被当成漏读。
    **状态（2026-11-14 R6）**：已实现。设置面板新增「宿主专用键」一行，显式列出这些键并标注桌面端不适用。

### 4.3 基准侧有实现但未接线（不计入 Coax 缺陷）

本轮检索确认以下模块在 ChatACP 主流程中没有调用点（只有定义、类型、schema 或单测）：

| 模块 | 证据 |
|---|---|
| `preStartScript` | 只有 `shared/agentConfigSchema.ts:90-99` 与 `acp/preStart.ts`，`src` 内无调用 |
| `hostPromptLedger` | 只有定义与 `recordHostPrompt`，无 import |
| `sessionRecovery` | 只加载配置（`acp-module/index.ts:19,315`），无恢复流程调用 |
| `systemProxy` | `detectSystemProxyEnv` 无调用点 |
| `systemNotify` | 无调用点 |
| `pruneToolResultThreshold` | 配置项存在，无消费点 |
| `createFromImage`（主题包） | 无调用点 |

结论：这些不作为「Coax 缺功能」追；若 ChatACP 后续接线，再按 4.2 的优先级同步。

### 4.4 与 §3 的交集

- §3 的「加载会话只剩提示」「worker 重放挂错标签页」与 4.2 第 3 条（resume / 重放路径）同源，
  改动时一并处理（先清行再重放、load 前登记占位会话、重放后再重建显示行）。
- 检查器 P0（打开后一点就退）直接决定 `showTraffic` / `showLog` 类能力的可用性，先修 P0 再补日志面板。

### 4.5 验收方式

- 命令对照：19 条命令在 Coax 的命令面板、快捷键或按钮上各有一条可执行路径。
- per-agent 开关：用一份含 `acpFsBridge:"never"`、`mcpTools:false` 的 `agents.json` 起会话，用 `--wire`
  归档的 NDJSON 检查 initialize 的 `fs` 能力与 `session/new` 的 `mcpServers` 是否随 agent 变化。
- 复核循环：按 `docs/design/2026-09-18-review-loop-extension-native.md` §5.2 的最小闭环跑一轮
  Primary → Reviewer → 修正，检查按钮启用、状态机推送、验收基线不被 reviewer 自证。
- 主题导入：按 ChatACP `importThemePack` 的产物比对（`~/.chatacp/theme-packs/<id>/` 下的
  `theme.json` / `theme.css` / 图片资源）。

---

## 5. 多工作区 · 多会话 · 三侧栏（2026-11-14 范围变更）

用户决定（2026-11-14）：dsh / 扩展机制 / 音乐面板不做；Coax 调整为「全局一个客户端、多工作区、多会话」，
UI 对标 Cindy / Zcode / dsh 桌面版的三侧栏。逐条可判定验收项见 `parity-gap-backlog.md` 第六节
（L / W / S / E 组）。

### 5.1 目标形态（可判定规范）

参照物：

- dsh：`packages/client/ui-layout/src/client/columns.ts`（三列契约数值与收缩链）、`AppFrame.tsx`
  （sidebar | center | details；pointer capture + rAF 拖拽；details 关闭=宽度 0 但保持挂载；
  <1024 自动收 rail）、`ui-sidebar/SidebarRoot.tsx`（左栏 = 新会话 + 工作区/会话浏览区 + 设置）。
- cindy：`apps/desktop/src/renderer/components/layout/MainLayout.tsx`、`RightSidebar.tsx`
  （左 Sidebar / 中 chat / 右 RightSidebar；右栏 TabBar + plugin TabBody，可 detach 成独立窗口、可最大化；
  拖宽 + 双击复位 + 250 ms 折叠动画；`main/layout/LayoutStore.ts`：全局一份布局，第一帧即用户布局）。
- zcode：产物 `zcode-re-archive/.tmp-zcode-re/extract/out/renderer`（三栏 Electron 壳，左会话、中 chat、
  右详情；只作形态参照，具体数值不可读）。

规范（数值取 dsh 的契约，交互取 cindy 的右栏）：

| 列 | 内容 | 宽度 | 收缩行为 |
|---|---|---|---|
| 左 sidebar | 工作区列表（分组）+ 会话列表（搜索 / 置顶 / 未读）+ 新建会话 + 设置 | 264–420，默认 280；收起为 56 rail | 永不因宽度不足收缩；<1024 自动收 rail，手动展开覆盖中栏 |
| 中 center | 当前会话（primary chat）：页头、会话流、composer | ≥640 | 最后兜底，仅在 details 已关时吸收剩余宽度 |
| 右 details | Tab 组：文件树 / 文件预览 / 终端 / 检查器 / 工作台 | 300–520，默认 360；关闭=0 | 先缩到 300 → 自动关闭（偏好保留，变宽恢复） |

交互与状态：

- 两个手柄（左栏右缘、右栏左缘）：pointer capture + rAF 节流；双击复位默认宽度。
- 右栏关闭后宽度 0、子树保持挂载（dsh 契约）；切 tab 不重建内容。
- 布局全局一份、按窗口持久化（列宽、折叠、右栏活动 tab、选中工作区/会话、窗口 bounds）；
  启动第一帧即恢复，禁止先默认后跳变（cindy `LayoutStore` 的规则）。
- 单实例：第二个实例激活/聚焦已有窗口；工作区切换在进程内完成，不再新开进程。

多工作区 / 多会话：

- 工作区 = 目录 + 显示名 + 最近使用 + 可选的 agent/模型覆盖；清单落在 `~/.chatacp/coax-workspaces.json`
  （扩展现有 `WorkspaceLauncher` 的 `recent`）。
- 每个工作区一份运行时：会话池、文件树根、终端初始 cwd、历史索引、WCI、变更追踪、记忆、worker 池、
  自动化/VPN 绑定。
- 多工作区同时驻留：切工作区只换视图，其它工作区的会话 / 终端 / 后台回合继续运行；关窗才收尾全部运行时。
- 全局只有一份：`agents.json`、设置、主题包、MCP host、快捷键、布局默认值；切工作区不重读、不重置。
- 同一工作区可并行多个会话（各自 ACP 进程/连接）；左栏列出全部会话及状态（运行中 / 未读 / 错误）。
- 切换会话只切视图，后台会话继续收流；切回不丢行、不重放。
- 退出时先收拢全部会话（终止 ACP 进程并落盘未完成状态），崩溃后不残留孤儿 agent 进程。

### 5.2 现状（本次排查证据）

### 5.2 现状（R6 落地后的代码状态）

| 维度 | 现状 | 证据 |
|---|---|---|
| 根栅格 | 四列 `sidebar / center / splitter / details`，`RootShell` / `AppShell` / `HeaderGrid` 三套同步；收缩链按 dsh 数值 | `Views/MainWindow.axaml:427`；`MainWindow.axaml.cs::ApplyLayoutColumns` |
| 左栏 | 56 rail + 工作区列表 + 打开的会话（未读点 / 运行态 / 关闭）+ 历史列表（搜索 / 置顶 / 重命名 / 删除） | `MainWindow.axaml:673-800` |
| 中栏 | 每个会话一个 `SessionRuntime`（独立 `GrokSession` / 会话流 / 计划 / 未读）；切会话只换视图 | `ViewModels/SessionRuntime.cs`；`MainWindowViewModel.CreateSessionAsync` |
| 右栏 | 工作台 / 文件 / 终端 / 检查器作为 details 页签，关闭=隐藏不卸载；新增右栏最大化 | `MainWindow.axaml:1216-1600` |
| 工作区 | 注册表 `coax-workspaces.json`（旧 `recent` 自动升级、首次写入留 `.bak`、坏文件不覆盖）；进程内切换 = 换视图，**多个工作区同时驻留**（`WorkspaceHost`，见 §5.7.1） | `Services/WorkspaceLauncher.cs`；`MainWindow.axaml.cs:2902-2917` |
| 会话 | 并行会话池、`Ctrl+1..9`、后台收流与未读、关闭释放进程、免重放续接、历史加载为新会话 | `SessionRuntime.cs`；`MainWindowViewModel` |
| 持久化 | `coax-layout.json`（列宽 / 折叠 / 页签 / 工作区 / 窗口 bounds），坏文件回退默认且不覆盖 | `Services/LayoutStore.cs` |
| 多实例 | 命名管道转发 `--cwd` / 文件路径给已有窗口，第二实例退出 | `Program.cs` 单实例转发 |
| 快捷键 | `Ctrl+B` 左栏、`Ctrl+Alt+B` 右栏、`Ctrl+Shift+E` 文件、`Ctrl+1..9` 会话、`Ctrl+Shift+[ / ]` 工作区 | `MainWindow.axaml.cs` 隧道段；`ShortcutList` |

R5 排查时的基线（保留作对照）：

| 维度 | 现状 | 证据 |
|---|---|---|
| 根栅格 | 四列 `56,568,4,*`：左 rail 56、聊天栏 568、4 px 分隔、右栏自适应 | `Views/MainWindow.axaml:427` |
| 左栏 | 56 px rail 只有 6 个入口（命令面板 / 文件 / 终端 / 工作台 / 主题包 / 设置）；无工作区、无会话列表 | `MainWindow.axaml:676-697`；会话列表是页头浮层 `:1122-1196` |
| 中栏 | 单会话 `_session`；历史加载替换当前会话流 | `ViewModels/MainWindowViewModel.cs:213`、`LoadSessionAsync` |
| 右栏 | 四选一互斥：文件树（SidePane）/ 终端 / 检查器 / 工作台；打开任一个先 `CloseMainPanels()` | `MainWindowViewModel.cs:466-472`、`:502-508`、`:2763-2792`、`:3767-3769` |
| 右栏多面板 | 无 tab 组、无分屏；文件 / 终端 / 检查器不能并存 | 同上 |
| 工作区 | `Cwd` 只读（构造时固定）；文件树单根；终端 cwd 同一来源；worker 池固定 `coax-primary` | `MainWindowViewModel.cs:384`、`:279`；`FileTreeViewModel.cs:176`；`WorkerPool.cs:14` |
| 工作区切换 | 文件菜单「打开工作区 / 最近工作区」→ 以 `--cwd` 新开进程 | `Services/WorkspaceLauncher.cs:83-141`；`MainWindow.axaml.cs:271-346` |
| 会话 | 无会话标签、无并行会话；只有 worker 侧有 `WorkerSessionTabs` | `MainWindowViewModel.cs:2985` |
| 持久化 | 无列宽 / 折叠 / 右栏 tab / 选中会话 / 窗口 bounds 存储 | 全库检索无 layout 存储 |
| 多实例 | 无单实例锁；每个窗口独立进程、独立配置写 | 无 Mutex / 单实例代码 |
| 快捷键 | 无 Ctrl+1..9 切会话、无工作区切换键 | `MainWindow.axaml.cs:2907-2950` 隧道段仅 13 条 |

### 5.3 差距清单（P0 / P1 / P2）

**P0（架构前置，后面都依赖它）**

1. **WorkspaceRuntime 容器化**：把构造函数里按 `Cwd` 创建的服务（`MemoryStore` / `ChangeTracker` /
   `HostToolBridge` / `WciIndex` / `WorkerPool` / `WorkflowRunner` / `TerminalHost` / `FileTree` /
   `AutomationService` / `VpnService`）收进 `WorkspaceRuntime`，`MainWindowViewModel` 只持有当前工作区引用
   （清单见 `MainWindowViewModel.cs:269-380`）。
   **状态（R7）**：已抽出 `Services/WorkspaceRuntime.cs`：文件树 / 预览 / 终端、记忆与变更台账、宿主工具桥、WCI、
   worker 池、workflow、MCP 宿主、自动化与 VPN 全部按 `Cwd` 在容器内构造，VM 只保留 `_runtime` 引用；
   切工作区 = 新建一份 Runtime + 旧 `DisposeAsync`，`StartDeferredServices` 统一首帧后启动监听。
2. **会话模型**：`_session` 单例改为 `SessionRuntime` 列表（每项 = `GrokSession` + Rows + 队列 + 用量 +
   未读），新增 `ActiveSession` 切换；`LoadSessionAsync` 从「覆盖当前」改为「打开为新会话」。
   **状态（R7）**：已实现（`ViewModels/SessionRuntime.cs`）。输入队列挂在每个 `SessionRuntime.Queue` 上，
   发送 / 排队 / 出队都按 `runtime.Queue` 走（`MainWindowViewModel.cs:2054/2522/2937/3039-3041`），
   后台会话完成时排空自己的队列。
3. **三列栅格重写**：`RootShell` 改为 sidebar / center / details + 两个 splitter + rail 折叠；右栏改为
   Tab 容器（现有四个面板各自成为一个 tab），功能先不缩水。
   **状态（R7）**：已实现；details 另加「最大化」与 detach 独立窗口（`Views/DetachedPaneWindow.axaml`，
   `MainWindow.axaml.cs` 的 `OnDetachPaneClick` / `ReattachPane`：同一控件实例搬到新窗口，关窗按原栅格位置归位）。

**P1（用户可见的主体）**

4. **左栏常驻**：工作区分组 + 会话列表 + 搜索 / 置顶 / 重命名 / 删除 / 未读（复用现有 `SessionListItem`
   与历史面板逻辑，`MainWindowViewModel.cs:2897-3200`）。
   **状态（R6）**：已实现。工作区分组 + 打开的会话（未读 / 运行态 / 关闭）+ 历史列表（搜索 / 置顶 / 重命名 /
   删除 / 加载更多）。
5. **右栏 tab 组**：文件树 / 文件预览 / 终端 / 检查器 / 工作台；关闭保挂载、tab 记忆、右键关闭其他。
   **状态（R7）**：已实现页签切换、关闭保挂载与记忆；页签右键菜单「关闭 / 关闭其他 / 全部关闭」已接线
   （`MainWindow.axaml.cs:3482-3510`；`MainWindowViewModel` 的 `ClosePaneTabAt` / `CloseOtherPaneTabs` / `CloseAllPaneTabs`），
   页签开关会重新求值 `Show*Panel`，关闭当前页签自动切到剩余的第一个。
6. **布局持久化**：`~/.chatacp/coax-layout.json`（列宽、折叠、右栏 tab、选中工作区/会话、窗口 bounds），
   启动第一帧恢复。
   **状态（R7）**：已实现列宽 / 折叠 / 右栏 tab / 选中工作区 / 选中会话（`LayoutState.ActiveSessionId`）/
   窗口 bounds 与坏文件保护；启动时先校验磁盘上仍有该会话，再按它 `session/load` 恢复，退出时写回
   （`MainWindowViewModel.cs:421-447`，`MainWindow.axaml.cs` 的 `SaveLayout`）。
7. **进程内工作区切换 + 单实例**：注册表加载；切换时挂起/恢复对应 runtime；第二实例转发激活。
   **状态（R6）**：已实现切换（同窗口换 VM，旧 VM `ShutdownAsync`；第二实例经命名管道转发 `--cwd` / 文件）。
   **状态（R8 复核）**：只到「切换」，未达「同时驻留」——旧 runtime 与全部会话进程被 `ShutdownAsync` 销毁
   （`MainWindow.axaml.cs:2902-2917`、`MainWindowViewModel.cs:7278-7291`）；多工作区并行见 §5.7.1。
   **状态（R9）**：已改为多工作区驻留，切工作区不再销毁旧 VM / 会话进程；详见 §5.7.1。

**P2（体验）**

8. 窄窗 auto-collapse（<1024 收 rail，手动展开覆盖 center）。
   **状态（R6）**：已实现（`ApplyLayoutColumns` 的 narrow 分支 + `_narrowExpanded`）。
9. 快捷键：Ctrl+1..9 切会话、Ctrl+Shift+[ / ] 切工作区、Ctrl+B 左栏折叠、Ctrl+Alt+B 右栏折叠、
   Ctrl+Shift+E 文件树 tab。现状 Ctrl+B 是文件树（`MainWindow.axaml.cs:2932`）、Ctrl+W 是工作台
   （`:2928`）、Ctrl+N 是新建会话（`:2930`）、反引号键是终端（`:2933`）、Ctrl+I 是检查器（`:2927`），
   要按上表重排，并同步更新快捷键浮层的 13 条说明。
   **状态（R6）**：已实现 `Ctrl+B` 左栏、`Ctrl+Alt+B` 右栏、`Ctrl+Shift+E` 文件、`Ctrl+1..9` 会话、
   `Ctrl+Shift+[ / ]` 工作区；快捷键浮层同步到 17 条。
10. 多会话后台通知/未读、会话拖动排序、跨工作区搜索。
    **状态（R7）**：未读点随后台会话更新；任务栏闪烁已接线（`SessionAttention` → `FlashWindowEx`，
    `MainWindow.axaml.cs:2954-2982`）；会话标签拖动排序越过 6 px 才触发（`:3508-3536`，`MainWindowViewModel.MoveSessionTab`）；
    跨工作区搜索扫其它注册工作区的磁盘摘要，命中后经 `CrossWorkspaceSessionRequested` 先切工作区再按
    `sessionId` 载回（`MainWindowViewModel.cs:3946-4051`，`MainWindow.axaml.cs` 的 `OnCrossWorkspaceSessionRequested`）。

### 5.4 复用与改写边界

- 可直接复用：`GrokSession`（每会话一个实例）、`WorkerPool`（加 workspace 维度）、`WorkflowRunner`、
  `FileTreeViewModel`（按根实例化）、`TerminalHost`、`ThemePackService`、`SharedConfig`。
- 需改写：`MainWindowViewModel` 构造函数（服务创建下沉）、`Cwd` 只读属性、`CloseMainPanels` 互斥语义、
  `LoadSessionAsync` 语义、`WorkspaceLauncher`（从「新开窗口」改为「注册/切换」）。
- 需新增：`WorkspaceRegistry`、`WorkspaceRuntime`、`SessionRuntime`、`LayoutStore`、`SessionListViewModel`、
  单实例转发。

### 5.5 迁移分期与验收

| 阶段 | 内容 | 验收 |
|---|---|---|
| Phase 1 | 布局壳：三列 + splitter + 收缩链 + rail 折叠 + 布局持久化；右栏改 tab 组（仍装现有四个面板） | 1440 / 1200 / 1024 / 900 四档宽度的 bounds 断言；拖拽与双击复位；重启第一帧恢复 |
| Phase 2 | 工作区：`WorkspaceRegistry` + `WorkspaceRuntime` + 左栏工作区列表 + 进程内切换 | 两个工作区的文件树根 / 历史 / WCI 各自独立；切换后 `Cwd` 与页头一致；不新开进程 |
| Phase 3 | 会话：`SessionRuntime` 池 + 左栏会话列表 + 切换/关闭/未读；`LoadSession` 改为打开会话 | 两会话并行，后台继续产出，切回行数与内容连续；关闭会话释放进程；重启恢复选中会话 |
| Phase 4 | 体验：单实例、快捷键、窄窗折叠、跨工作区搜索 | 第二实例不新开进程；Ctrl+1..9 命中；<1024 自动收 rail |

### 5.6 风险与取舍

- 单进程多工作区会放大 agent 进程数（每工作区每会话一个），需要空闲回收（参考 `WorkerPool` 的 LRU 与
  `maxAgentProcesses`）。
- 退出与崩溃：全部会话要逐个释放（ACP 连接 / 子进程 / PTY），Phase 3 验收加一条「退出后无残留
  Coax / agent 子进程」；崩溃残留由下次启动清理。
- 文件监听 / WCI 等按目录建立的资源在切换工作区时要挂起，否则后台工作区仍在消耗 CPU 与句柄。
- 现有取证脚本按「主区四选一」写死（`--shot` 的 41 系列与 `41-layout.probe.txt`），Phase 1 后判据要改成
  「右栏 tab + 三列 bounds」。
- 布局持久化采用「全局默认 + 按窗口覆盖」：主窗口与 detach 出的右栏窗口各记自己的 bounds，
  避免多显示器下互相污染；单实例仍只有一个主窗口。
- 迁移期保留 `--cwd` 语义（首个工作区），`run.ps1` 不需改。

---

### 5.7 用户复测缺陷与同类排查（2026-11-14 R8，代码级）

> R8 只做代码核实与缺陷登记，未改代码、未启动应用、未跑 `--shot` / probe（用户约束「中途不写不跑测试」）。
> 5.7.4 的两条证据来自**独立只读探针**（不启动 UI、不向模型发提示、不碰真实会话）：直接调用
> `ChatACP.WorkerServer.Core.Acp.GrokSessionDisk` 读会话目录；用 `Coax.Acp.GrokSession` 对一份复制到
> 临时工作区的会话执行 `initialize → session/new → session/load`。
> R9 按下面的方案逐条改代码；每条的「状态（R9）」写实现落点与仍未取证的部分。

#### 5.7.1 P0 · 单工作区切换模型，不是「多工作区同时驻留」

- **现象**：左栏工作区列表只做切换。点另一个工作区，整个窗口换到那一份运行时，原工作区的会话、
  终端、后台回合全部销毁；一个窗口不能同时保持两个工作区的会话，与 Cindy / Zcode / dsh 的
  「一个客户端、多工作区」形态不符。
- **证据**：
  - `ViewModels/MainWindowViewModel.cs:271` 只有单个 `_runtime`；`:326-329` 在构造时按 `Cwd` 建一份
    `WorkspaceRuntime`，`Cwd` 构造后固定（`:318`）。
  - `Views/MainWindow.axaml.cs:2902-2917` `OpenWorkspaceInProcess`：`SaveLayout()` → `new MainWindowViewModel(full)`
    → `DataContext = next` → `old.ShutdownAsync()`。
  - `ViewModels/MainWindowViewModel.cs:7278-7291` `ShutdownAsync` 逐个 `StopAsync` / `DisposeAsync` 所有
    `SessionRuntime`，agent 子进程随之退出。
  - `Services/WorkspaceRuntime.cs:35-40` 注释自述「切工作区 = 新建一份 Runtime + 旧的 DisposeAsync」。
  - `ViewModels/SessionRuntime.cs:11` 起没有工作区字段，会话无法归属到多个工作区；
    `Services/LayoutStore.cs:32-35` 只有单个 `ActiveWorkspace` / `ActiveSessionId`。
  - 跨工作区搜索命中也是「先切工作区再载会话」（`MainWindowViewModel.cs:3964-3968`、
    `MainWindow.axaml.cs:2888-2904`）。
- **根因**：目标（§5.1「每个工作区一份运行时」）被实现成「窗口只装当前这一份」；左栏的
  `Workspaces` 是「最近打开」清单（`MainWindowViewModel.cs:144-146`、`:662-673`），不是驻留运行时注册表。
- **方案**：
  1. 壳层引入 `WorkspaceHost`：`Dictionary<规范化路径, WorkspaceRuntime>`；`OpenWorkspace` 改为
     `EnsureRuntime(path) + SetActive(path)`，不销毁旧运行时；只对「无会话 + 空闲超时」的工作区释放
     （复用 E1 的 LRU 口径）。
  2. 会话池上移：`SessionRuntime` 加 `WorkspacePath`，左栏会话标签跨工作区分组（或加工作区徽标），
     `Ctrl+1..9` 与拖动排序在全局序列上工作。
  3. 布局按工作区记录 `detailsWidth` / `detailsTab` / `activeSessionId`，窗口 bounds 与 sidebar 仍全局；
     `coax-layout.json` 增加 `workspaces` 映射，旧文件按当前 `ActiveWorkspace` 迁移。
  4. 关窗才统一收尾所有工作区；VPN / MCP 宿主 / 自动化调度这类全局面不要按工作区复制（见 5.6）。
- **验证**：工作区 A 的会话跑长回合 → 切 B 开会话 → 切回 A：A 的行数与状态连续、agent pid 不变；
  `--shot` 的 `43-multisession` 增加「跨工作区两会话」用例；退出后无残留 `grok` 子进程。
- **状态（R9）**：已实现驻留。新增 `Services/WorkspaceHost.cs`，按规范化 cwd 缓存每个工作区的
  `MainWindowViewModel`；`MainWindow.OpenWorkspaceInProcess` 改为 `Ensure + DataContext 切换`，
  不再 `ShutdownAsync` 旧 VM；关窗走 `WorkspaceHost.ShutdownAllAsync` 统一收尾。
  `LayoutState.Workspaces` 按工作区记 `DetailsWidth / DetailsOpen / DetailsTab / ActiveSessionId`
  （旧文件按 `ActiveWorkspace` 迁移），窗口 bounds、sidebar 宽度与折叠仍是全局。
  VPN 改为进程级共享实例（`VpnService.Shared`），不随工作区复制。
  **未做**：左栏会话列表仍是每个工作区自己的，切回时只显示该工作区的会话池；
  跨工作区合并列表 / 工作区徽标留作后续。验证（A 后台回合 → 切 B → 切回 A、pid 不变）需真实窗口。

#### 5.7.2 P1 · 面板归属错位：左栏按钮控制右栏、页头按钮控制中栏

- **现象**：
  1. 最左 56 px rail 的「文件 / 终端 / 工作台」三颗键切换的是最右 details 的页签，active 高亮也取自
     右栏状态（`ShowFilesPanel` / `ShowTerminalPanel` / `ShowWorkbenchPanel`）；右栏自己还有一套页签条，
     同一目标出现两个入口，且一个在最远的一侧。
  2. 页头最右五颗会话级动作（Automation / 历史 / 导出 / 新会话 / 重启）写在 `HeaderGrid` 的第 4 列，
     而该栅格只有 4 列（0..3）；Avalonia 把越界列夹到最后一列（`Grid.cs` 的 `Math.Min(GetColumn(child), DefinitionsU.Count - 1)`），
     于是它们与额度胶囊、窗口钮同处 details 列（360 px）右对齐、被窗口钮覆盖或互相挤压；这几颗键控制的
     却是中间 primary 的会话，其中 Automation 打开的还是右栏工作台的「自动化」视图。
- **证据**：
  - rail：`Views/MainWindow.axaml:699-710`（`ToggleSidePaneCommand` / `ToggleTerminalCommand` /
    `ToggleWorkbenchCommand` + `Classes.active` 绑右栏状态）；命令语义见
    `MainWindowViewModel.cs:3699-3712`、`:3729-3741`、`:6052`。
  - 右栏页签条：`Views/MainWindow.axaml:616-649`（四个面板 + 最大化 + detach）。
  - 页头动作行：`Views/MainWindow.axaml:587-610`（`Grid.Column="4"`），`HeaderGrid` 只有 4 列
    （`:497`）；Avalonia 越界列夹到最后一列（`src/Avalonia.Controls/Grid.cs` 的 `cell.ColumnIndex = Math.Min(...)`）；
    同文件注释 `:582-586`、`:667-670` 写的是「聊天栏右缘 / 第 1 列簇末列」。
  - Automation 目标：`MainWindowViewModel.cs:916` `ShowAutomationTab => ShowWorkbenchPanel && ...`。
  - 窗口钮位置：`Views/MainWindow.axaml:657-683`（第 3 列右对齐）→ 第 4 列的动作行成为最右元素。
- **根因**：三列壳改造时，右栏面板入口仍按旧的「右栏四选一」结构钉在 rail 上；页头动作行沿用了
  旧四列栅格并写成第 4 列，越界后被夹回 details 列，与窗口钮重叠。
- **方案**：
  1. rail 只保留应用 / 工作区级入口（命令面板、工作区、主题、设置、折叠）；删掉文件 / 终端 / 工作台，
     或改为「展开右栏并切到该页签」的显式动作，位置仍在右栏内。
  2. 右栏页签条作为唯一入口，固定在 details 列左缘；Automation 作为工作台内的视图或第五个页签归入该条。
  3. 页头会话动作（历史 / 导出 / 新会话 / 重启）移到 `HeaderGrid` 第 1 列（中栏）右缘，紧跟会话标题；
     `HeaderGrid` 列定义与 `RootShell` 保持一致。
  4. 窗口钮回到页头最右端（最后一列），不再被动作行隔开。
- **验证**：`--shot` 增加页头控件坐标断言：动作行 x 落在中栏范围内、窗口钮落在最右 144 px 内；
  肉眼核对 rail 不再有点亮右栏的键；右栏 360 px 宽时页签条与额度胶囊不重叠。
- **状态（R9）**：已修。rail 删掉文件 / 终端 / 工作台三颗键，只留一颗「右栏」开关
  （`ToggleDetailsCommand`，active 跟 `DetailsOpen`）；页签选择归页头右栏页签条。
  `HeaderGrid` 第 1 列新增「额度胶囊 + 五颗会话动作」簇（贴中栏右缘），第 3 列改为
  「页签条（吃剩余宽，超宽裁切）+ 窗口钮（144 px）」两列；detach 从页签条移入页签右键菜单。

#### 5.7.3 P1 · 布局硬上限：两侧拖不动、全屏中栏过大

- **现象**：左栏右缘拖到 420 就停；右栏左缘往左（即加宽右栏）最多到 520；全屏下中栏被两侧上限
  撑到 1000 px 以上；窗口变窄时右栏会直接消失但按钮仍高亮。
- **证据**：
  - XAML：`Views/MainWindow.axaml:430`（`MaxWidth="420"`）、`:435`、`:482`（`MaxWidth="520"`）。
  - code：`Views/MainWindow.axaml.cs:3260-3265`（`SidebarMax=420` / `DetailsMin=300` / `DetailsMax=520` /
    `CenterMin=640`）；`ApplyLayoutColumns` 的 clamp（`:3281`）、列 Max 写回（`:3351`）、sidebar clamp
    （`:3287`、`:3343`）。
  - 拖动：sidebar `hardMax = available - CenterMin - details - SplitterWidth` 再与 `SidebarMax` 取小
    （`:3448-3451`）；details 拖拽受列 Min/Max 约束，释放后再次 clamp（`:3403-3410`）。
  - 现场布局 `~/.chatacp/coax-layout.json` 为 `SidebarWidth: 420`（正好等于上限），说明用户已经拖到天花板。
  - 窄窗：`overflow` 链把 details 直接置 0（`:3312-3322`），但 `DetailsOpen` / `ShowFilesPanel` 仍为真
    → 面板在 0 宽列里不可见。
  - 文件面板同类：树列 `MaxWidth="560"`、查看器保底 240（`Views/MainWindow.axaml:1240-1243`），
    拖拽宽度不写盘。
- **根因**：§5.1 的 264–420 / 300–520 是照 1440 屏抄的 dsh 契约，2K/4K 全屏下把中栏固定在 1000 px 以上；
  列宽真相还分散在 XAML、code 常量与 `HeaderGrid` 三处。
- **方案**：
  1. 上限按窗口宽度求值：`sidebarMax = clamp(width * 0.4, 420, 720)`，
     `detailsMax = max(360, width - sidebar - CenterMin - SplitterWidth)`；XAML 去掉 `MinWidth/MaxWidth`，
     由 `ApplyLayoutColumns` 单点写列。
  2. 支持「拖过阈值即折叠」：sidebar < 120 → 收 rail；details < 240 → 关闭（保持挂载），
     不再卡在 300。
  3. `DetailsMin` 降到 240（内容下限）或 0（折叠），由内容最小宽驱动。
  4. 窄窗放不下 `DetailsOpen` 时给出状态提示（「宽度不足，右栏已收起」）或临时覆盖并让中栏可滚动，
     避免「按钮亮着但面板不见」。
  5. 文件面板树列宽纳入 `LayoutStore`（`fileTreeWidth`），与右栏共享同一套夹取逻辑。
- **验证**：2560 / 3440 档下 sidebar 可拖到 700、details 可拖到 1100；1440 档按 `CenterMin` 求值
  （右栏开时 sidebar 上限 436，关掉右栏后可到 720）；1024 档右栏让位并显示提示，收起 sidebar 后
  details 可用约 324 px。拖到阈值时面板折叠而不是卡住；重启按记录恢复；
  `--shot` 的 `42-layout-*` 增加大宽度档。
- **状态（R9）**：已修。`SidebarMaxFor` / `DetailsMaxFor` 按窗口宽度求值
  （sidebar 420–720；details ≥360 且 `width - sidebar - CenterMin - 4`）；
  XAML 里 `RootShell / AppShell` 与文件面板的 `MinWidth / MaxWidth` 全部移除，宽度只由
  `ApplyLayoutColumns` 写。拖 sidebar < 140 收 rail，拖 details < 240 整列折叠；
  `DetailsMin = 300` 作为「页签条 + 窗口钮」的内容下限。窄窗被迫收起时在中栏底部显示提示条；
  文件面板树列宽记入 `LayoutState.FileTreeWidth`。1440 + 右栏打开时 sidebar 拖拽上限是
  436 px（保住 CenterMin），关掉右栏后可到 720。1024 档在 sidebar 展开（280）时放不下右栏，
  右栏让位并给提示；收起 sidebar（56）后右栏可用约 324 px。

#### 5.7.4 P0 · 历史会话加载不能正常工作

- **现象**：历史面板点一条会话后，新标签页没有内容或直接「启动失败」；有时列表本身为空且没有提示。
- **证据（只读探针 + 代码）**：
  - 磁盘列表正常：`GrokSessionDisk.ListSessions(@"D:\SDK\COAX", null)` 返回 **59** 条（含本次会话），
    标题与 `cwd` 正确。
  - 协议加载正常：对一份复制到临时工作区的会话副本执行 `initialize → session/load`，**LOAD OK**；
    5 秒内收到 **131** 条 `session/update`（user_message_chunk=3、agent_thought_chunk=30、tool_call=77、
    agent_message_chunk=19、available_commands_update=2）。响应顶层**没有** `sessionId`，真实 id 在
    `_meta.sessionId` 与 `_meta["x.ai/sessionDetail"].sessionId`；`models` 28 个、`modes` 0 个。
  - 桌面侧缺口：
    1. `desktop/Coax.Acp/GrokSession.cs:364-386`：直接用 `_options.Cwd`、硬编码 `"mcpServers": []`，
       不查 `InitializeResult.AgentCapabilities["loadSession"]`，失败后也不回退 `session/new`
       （ChatACP 基线 `src/acp-module/acp/agent.ts:1911-2000` 三项都有）。
    2. Grok 要求 `session/load` 的 `cwd` 与 `summary.json` 记录的形态一致（正斜杠会 `FS_NOT_FOUND`；
       基线 `resolveGrokLoadCwd`）。Core 已有 `GrokSessionDisk.ResolveLoadCwd`（`GrokSessionDisk.cs:319-325`），
       worker 侧在用（`AgentManager.cs:418-442`），**主会话侧没用**。
    3. `Coax.Acp/GrokModels.cs:263-274` 的 `GrokSessionCreated.Parse` 只读顶层 `sessionId`，实测该字段为空
       → `loaded.SessionId == ""`；`MainWindowViewModel.cs:2365-2368` 也没有在 load 后回填
       `runtime.SessionId = runtime.Session.SessionId`，`SessionText` / `LayoutStore.ActiveSessionId` 可能与
       真实 id 不一致。
    4. `session/load` 用空 `mcpServers` 建会话，而 `session/new` 传的是 `BuildSessionMcpServers("primary")`
       （`:2356-2361`）→ 载入的会话没有 Coax 宿主 MCP 工具。
    5. `GrokSessionDisk.cs:281-292` 组装分页结果时漏拷 `LoadCwd`（实测列表项 `loadCwd=` 为空）。
    6. 历史分页把异常吞掉（`MainWindowViewModel.cs:4104-4107`），磁盘不可读时列表为空且无提示；
       `_sessionsLoading` 只在 `Post` 内复位（`:4111`），没有 `finally`。
    7. 载入后的回放只渲染最近 60 行（`RowsPageSize=60`，`:1198`、`:1278`），更早内容要点「加载更早」；
       对 143 条消息的会话，首屏看起来像「没加载全」。
    8. 实测回放里**没有** `tool_call_update`（131 条中 0 条），工具行会停在「运行中」。
- **根因**：桌面端另写了一份 `GrokSession`，只实现了 `session/load` 的最小请求，没有把基线的能力位、
  cwd 解析、id 解析与兜底搬过来；历史列表与 UI 状态也没有错误出口。
- **方案**：
  1. `GrokSession.LoadSessionAsync`：能力位门控；`cwd = GrokSessionDisk.ResolveLoadCwd(...)`；`mcpServers`
     由调用方传入（与 `session/new` 同一份）；解析 `_meta.sessionId`；失败回退 `session/new` 并提示。
  2. `CreateSessionAsync`：load 成功后回填 `runtime.SessionId`，同步 `SessionText` / 布局记录；失败时给出
     「载入失败 + 原因 + 已新建会话」的可操作状态，不止写一行 `ErrorRow`。
  3. `GrokSessionDisk`：分页投影补 `LoadCwd`。
  4. 历史面板：`try/finally` 复位 `_sessionsLoading`；读取失败写日志并在列表上方提示；新建 / 载入会话后
     不再全量重扫，改为面板打开或 `LiveSessionsChanged` 时刷新。
  5. 回放：载入完成时把 `RowWindow` 提到「全部回放行」或提示「已载入 N 行，可加载更早」；没有
     `tool_call_update` 的工具行在载入结束时收尾（或标注「历史回放，状态未知」）。
- **验证**：`Ctrl+H` → 点一条 100+ 条消息的历史会话：新标签页出现、状态「就绪」、行数与磁盘
  `num_chat_messages` 同量级、`SessionText` 与磁盘目录名一致；用临时副本重跑 5.7.4 的两条探针；
  1440 / 1024 / 2560 三档重复。
- **状态（R9）**：已修（代码级）。
  1. `GrokSession.LoadSessionAsync(sessionId, mcpServers)`：能力位门控；`cwd` 走
     `GrokSessionDisk.ResolveLoadCwd`；`mcpServers` 与 `session/new` 同一份（DeepClone）；
     失败回退 `NewSessionAsync` 并置 `LastLoadFellBack` / `LastLoadError`。
  2. `GrokSessionCreated.Parse` 依次读顶层 `sessionId` / `_meta.sessionId` /
     `_meta["x.ai/sessionDetail"].sessionId`；`CreateSessionAsync` 与 `ResumeSessionAsync`
     都回填 `runtime.SessionId`，页头 `SessionText` 与布局记录同源。
  3. `GrokSessionDisk.ListSessions` 的分页投影补 `LoadCwd`。
  4. `LoadSessionPageAsync` 用 `try/finally` 复位 `_sessionsLoading`；读取失败写 `SessionLoadError`，
     两处历史列表上方显示提示卡片。
  5. `FinishReplay` 把 `RowWindow` 提到 `ReplayRowWindow`（2000），首屏即全部回放，
     并把仍 `in_progress` 的工具行标成「历史回放」（Grok 回放里 `tool_call_update = 0`）。
  6. 建会话后不再全量重扫磁盘，`HistoryOpen` 时才刷新（面板打开 / 刷新键 / `LiveSessionsChanged` 已有入口）。
  仍待取证：真实窗口里点开一条 100+ 条消息的历史会话（本轮不许启动应用）。

#### 5.7.5 同类排查（本轮顺带发现）

1. **右栏 360 px 时页头互相挤压**：details 页签条（`MainWindow.axaml:616-649`，六颗约 28 px）、五颗会话动作
   （`:587-610`，越界列被夹到此处）、额度胶囊 / 窗口钮（`:657-683`，约 100 + 126 px）全部落在 `HeaderGrid` 第 3 列
   （360 px），合计远超列宽 → 互相覆盖、截断。方案：动作行移回中栏、页签条改竖排或移入右栏内容区。
   **状态（R9）**：已修。动作行移到 `HeaderGrid` 第 1 列（中栏右缘）；额度胶囊随它进第 1 列；
   页签条与窗口钮分成 `*,Auto` 两列，页签超宽裁切；detach 进右键菜单，页签条从 6 颗降到 5 颗。
2. **三处列宽真相不一致**：`RootShell` 中列 `MinWidth="520"`（`:432`）、`AppShell` 中列 `MinWidth="360"`
   （`:480`）、code `CenterMin=640`（`MainWindow.axaml.cs:3261`）；窗口最小宽 900（`:13`）还小于各列最小和
   （56 + 640 + 300 + 4 = 1000）。方案：常量只留 code 一处，XAML 去掉 Min/Max。
   **状态（R9）**：已修。XAML 三处 `MinWidth / MaxWidth` 全部删除，三栅格由 `ApplyLayoutColumns`
   同源写列；窗口最小宽保留 900，收缩链可把 details 归 0（56 + 640 + 4 = 700）。
3. **窄窗右栏隐形但状态为开**：见 5.7.3；表现为快捷键 / rail 键 / 页签条「点了没反应」。
   **状态（R9）**：已修。`DetailsOpen` 为真但收缩链把列压到 0 时，中栏底部显示
   「宽度不足，右栏已收起」提示条，加宽窗口即恢复。
4. **文件面板树列宽不持久化**：`MainWindow.axaml:1240-1250` 的 `GridSplitter` 无 code-behind 记录，
   切页签或重启回 280。
   **状态（R9）**：已修。`FilesPaneGrid` 的中缝在 `PointerReleased` 写回
   `LayoutState.FileTreeWidth`，双击复位 280；上限按右栏宽收紧（查看器保底 240）。
5. **布局与工作区未绑定**：`LayoutStore.cs:32-35` 只有一份 `ActiveWorkspace` / `ActiveSessionId`；
   切工作区会覆盖上一个工作区的选中会话；重启按全局 `ActiveSessionId` 恢复，`DiskSessionExists(Cwd, id)` 会挡掉
   其它工作区的 id，于是该工作区的选中会话丢失、退回新会话。`ActiveWorkspace` 只写不读（`LayoutStore.cs:32`、
   `MainWindow.axaml.cs:3369` / `:3396`），启动也不会回到上次工作区。方案与 5.7.1 合并做。
   **状态（R9）**：已修。`LayoutState.Workspaces` 按工作区记右栏与选中会话，`WorkspaceFor` 首次访问
   按旧字段迁移；`App.axaml.cs:28-31` 在没有 `--cwd` 时读 `ActiveWorkspace`（R7 已有），
   本轮补上「选中会话按工作区取」（`MainWindowViewModel.cs:421`）。
6. **缺失工作区点击无反馈**：`OpenWorkspace` 只挡 `IsCurrent`（`MainWindowViewModel.cs:584-590`），
   `IsMissing` 的行点击后 `Normalize` 返回 null 静默返回。
   **状态（R9）**：已修。`OpenWorkspace` 先判 `IsMissing` 并 `ReportWorkspaceProblem`
   （Inspector 留痕 + toast）；宿主侧路径无效同样提示。
7. **全局服务被按工作区复制**：`WorkspaceRuntime.cs:110-125` 把 MCP 宿主、自动化、VPN 都挂在工作区运行时里；
   多工作区驻留后会各起端口与定时器。方案：上移为全局单例。
   **状态（R9）**：部分修。VPN 改进程级共享实例（`VpnService.Shared`），不再每个工作区起一份 mihomo；
   工作区收尾不再释放它，关窗时由 `WorkspaceHost` 调 `VpnService.DisposeSharedAsync()` 统一停进程。
   MCP 宿主与自动化保留每工作区一份：MCP 端口随机分配，且工具语义绑定该工作区的文件树 / WCI / worker，
   上移需要按会话 cwd 分派（未做）；自动化任务按工作区目录扫描与执行，共享实例会丢工作区作用域。

## 6. 已知取舍

- 单文件包首启 +3.5 s 是 .NET 单文件解压的固定成本，只有换包后的第一次启动付；分发可用它，日常开发用目录形态或 `-Dev`。
- `PublishTrimmed` 能再瘦身，但 Avalonia/XAML 与 JSON 反射会被裁掉，必须先在真实宿主跑完 36 张取证截图再评估。
- `InvariantGlobalization=true` 可省约 30 MiB ICU，但会改变中文排序/日期格式，默认不开。

## 7. 启动 / 关窗时延专项（2026-11-17 R14）

目标（用户原话）：「优化启动速度至小于 1s，关闭速度小于 0.5s」。

### 7.1 结论

| 口径 | 实测 | 目标 | 判定 |
|---|---|---|---|
| 启动：进程创建 → 窗口可见（`IsWindowVisible` 首次为真） | 597–795 ms（27 次取样，中位 ~625 ms） | < 1000 ms | 达成 |
| 启动：进程创建 → 全部绑定就位（品牌遮罩收起） | 1.09–1.3 s | 同上（感知口径为窗口可见） | 达成 |
| 关闭：点击 X → 窗口消失 | 0–15 ms | < 500 ms | 达成 |
| 关闭：点击 X → 进程完全退出 | 230–315 ms | 同上（窗口消失为准） | 达成 |
| 关闭：agent 对 stdin EOF 拖 10 s（最坏） | 窗口消失 0–2 ms；进程退出 1.2 s | 窗口消失 < 500 ms | 达成 |
| 关闭：连点两下 X | 第二次请求记 `close.repeat` 并被 Cancel；收尾完整、无孤儿进程 | 无孤儿 | 达成 |

### 7.2 本轮改动

1. **发布形态换成复合 R2R**（`desktop/publish.ps1`）：目录形态加 `-p:PublishReadyToRunComposite=true`
   （单文件形态不支持，保持原参数）。整包 156.7 MiB、无 PDB、低于 200 MiB 闸门。
   程序集共享同一张预编译映像，省掉逐程序集装配与首轮 JIT：窗口可见 906–927 ms → 597–652 ms。
2. **首帧只画品牌遮罩**（`MainWindow.axaml.cs` 构造器）：`AppShell` 在 `InitializeComponent` 之后
   `IsVisible=false`，三栏内容不参与第一轮测量/绘制，`window.ctor.end → first.frame` 从 328 ms 降到 78 ms。
3. **遮罩后面重建布局再揭幕**（`MainWindow.axaml.cs` `AttachViewModel` / `RevealStartupVeil`）：
   VM 接管后先恢复 `AppShell` 可见并重算列宽，下一轮 `LayoutUpdated` 才收起遮罩；2 s 兜底定时器
   同时恢复内容，避免「VM 构造失败 → 空白窗」。延后装载与覆盖层装载压到 `DispatcherPriority.ContextIdle`，
   遮罩只等一轮布局（`_veilFrames = 1`）。
4. **关窗链路复测**（本轮未改实现）：`OnClosing` 取消关闭、`Hide()` 后再跑并行收尾，收尾完成后程序化
   `Close()`；重复关闭一律 Cancel，只有 `_closeApproved` 之后的 `Close()` 放行。
   收尾本身已并行：工作区 `Task.WhenAll`、会话 `Task.WhenAll`、worker 池 `Task.WhenAll`；
   每会话先发 `session/cancel`，`StopGraceMs` 默认 800 ms，之后 `KillTree`。
5. **取证夹具**（`desktop/Coax.MockAgent/Program.cs`）：exe 旁放 `mock-stubborn-ms.txt` 时，EOF 后按
   该毫秒数延迟退出，用来复现真实 agent 对流式回合 EOF 的慢反应，验证「宽限 → 强杀」。

### 7.3 一次典型启动的分段（发布包，进程启动为原点，ms）

```
 0  process.start
16  instance.ready            （单实例互斥体）
125 app.init.begin            （CoreCLR 起来进入 Main）
203 app.xaml.loaded
266 window.ctor.begin
438 window.xaml.loaded        （257 KB XAML 实例化）
438 window.content.deferred   （三栏内容不参与首帧布局）
531 first.frame               （只排版遮罩）
610 window.opened             ← 窗口可见
703 window.idle
906 vm.ctor.done              （会话池 / 主题 / 面板状态）
938 window.content.visible    （三栏接回布局）
1094 startup.veil.hidden      ← 全部绑定就位
```

启动耗时里没有阻塞式 I/O：`LayoutStore.Load` 是毫秒级 JSON，agent / MCP / 服务预热都在
`window.opened` 之后的 `ContextIdle` 任务里。

### 7.4 测量方法

- 探针以 1 ms 粒度 `EnumWindows` + `IsWindowVisible` 轮询。旧版用 `Process.MainWindowHandle`，
  每次 `Refresh()` 都要枚举窗口，单轮约 130 ms，会把可见时间多算一截；本轮换掉后数字与
  `COAX_START_TRACE` 的分段对得上（外部可见 ≈ 进程创建 150 ms + 应用内 `window.opened`）。
- 关闭用 `PostMessage(hwnd, WM_CLOSE)`，分别记录 `IsWindowVisible` 变假（窗口消失）与进程退出。
- 启动分段：`COAX_START_TRACE=<file>`；退出分段：`COAX_EXIT_TRACE=<file>`；均为
  `相对毫秒\t本地时间\t阶段名\t线程号`。

### 7.5 证据

`docs/evidence/2026-11-17-r14/`：

- `latency-probe.txt`：5 次连续启动 + 关闭的表与分段轨迹。
- `latency-stubborn.txt`：agent EOF 后拖 10 s 的最坏关闭（窗口消失 0–2 ms，进程退出 ~1.2 s）。
- `latency-double-close.txt`：两次 WM_CLOSE 间隔 60 ms，第二次记 `close.repeat`，收尾不中断。
- `uia-verify.txt`：发布包启动后 UIA 树 153 个元素、68 个按钮，无「正在载入工作区」文本，
  证明遮罩已收起且三栏内容真实挂载。
- `after-reveal-main.png`：同一发布包揭幕后的主界面截图（`--shot` 全量取证产物之一）。
- `latency-probe.ps1`：本轮探针（1 ms 轮询 + 可选 `PROBE_DOUBLE` 双击关闭）。

复现：

```powershell
$env:PROBE_EXE='D:\SDK\COAX\artifacts\win-x64\Coax.Desktop.exe'
$env:PROBE_ARGS='--mock|--cwd|D:\SDK\COAX|--autorun|ping'
$env:PROBE_RUNS='5'; $env:PROBE_SETTLE='6'
pwsh -NoProfile -File docs\evidence\2026-11-17-r14\latency-probe.ps1
```

### 7.6 余量与风险

- 发布后**第一次**启动付 Defender 扫描新二进制的成本，实测 2.7 s；紧接着的一次也可能到 1.05 s，
  之后稳定回到 0.6 s。这是新二进制首次落盘的固定成本，代码侧无可压缩项。
- 关窗的 0.5 s 是「窗口消失」口径；进程完全退出受 agent 宽限支配（800 ms + 强杀），
  与窗口感知解耦。真实 grok 若在 EOF 后还要优雅 flush，最多多等这一次宽限。
- 复合 R2R 加了一个 88 MB 的 `Coax.Desktop.r2r.dll`，整包从 127.4 MiB 涨到 156.7 MiB，
  仍在 200 MiB 闸门内；单文件形态不启用复合 R2R。
