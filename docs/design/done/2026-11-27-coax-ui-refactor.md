# Coax 桌面端界面重构：启动骨架、会话流选择与终端控件（定稿 v1.0 · 2026-11-27）

状态：定稿。全部开放项已由 Owner 拍板（§11），本文是实施与验收的唯一依据，不再逐项征询。
范围：只改桌面端界面壳与用户终端面板；不动 agent 协议、工作区模型、写入链路。
基线：`net9.0` / Avalonia 12.1.4 / 2026-11-27 工作树（`main` @ 5962775 + 在途改动）。行号为本轮核对值，实施时按当时工作树重新对齐。
文档收敛：本文替代并已删除 2 份旧文档（§12）；旧内容可从 git 历史取回（启动 / 选择那份为未提交文件，见 §12 说明）。

实施记录（2026-11-27）：P0 / P1 / P4 的落地与取证见 `docs/evidence/2026-11-27-p0-p1-p4/README.md`；
§9.1 三项在发布包（`run.ps1` 默认消费的 `artifacts\win-x64`，开 R2R 复合）上达标：
窗口可见 406–531 ms、可交互 718–859 ms、非背景像素 37.0%，见该文 §8.3 / §9.1。
开发编译产物没有 R2R，同一份代码的窗口可见 984–1016 ms、可交互 1515–1610 ms，见该文 §8.2。
换包后的第一次启动是例外：first.frame 2.1–2.3 s、可交互 2.8–3.0 s。机制已验证为新写入文件第一次执行时的
扫描 / 校验成本（复制发布树后立即运行仍付 1 s，第二次运行 62 ms），应用代码侧无解，见该文 §10.2。
发布形态（2026-11-27 变更）：`build.ps1` / `run.ps1` 默认改为纯 IL 发布（`PublishReadyToRun=false`），
需要更快的冷启动时加 `-R2R`。上面 §9.1 的达标数字是在 R2R 复合包上测的，纯 IL 包的首帧数字待复测。
P2（会话流选区）与 P5（清理）尚未实施。

复核修订（2026-11-27，review round 1）：按评审意见修正了启动输入队列（FIFO）、区域失败隔离与重试条、
终端设置映射（移除宽度表三项、右键 / bell / 括号粘贴）、隐藏页签渲染暂停与切回刷新、搜索条与命令块跳转入口；
沿控件缓冲收口了搜索、行数、滚动与四页签输出探针，新增 parity `7b/8b/16/17b` 与 metrics 20 万行一趟，
全部 PASS（数据见同一份 README 的 §4 / §6）。绑定错误 9 条与全部块 1.92–1.98 s 达标；
窗口可见与可交互仍超预算，真实 TUI / IME / 链接点击 / 滚轮人工项未验，P2/P3/P5 维持不在本轮范围。

复核第二轮（2026-11-27）：补齐 shell 集成的 `133;C`（缺它时 `ShellState` 停在 `Prompt`，关闭确认判据失效）、
终端字号设置即时生效（控件按自身 `FontSize` 度量，0 = 清除本地值跟随主题）、TUI 探针改读控件视口与缓冲，
并用真实 `grok` 跑通全屏 TUI（备用屏 + 退出还原）；行尾噪声按 LF 归一 + `.gitattributes` 收口。
逐条判定见 `.vscode/workers/review-loop/20261127-130641-woyt/round-01-response-primary.md`。

---

## 0. 结论摘要

| 项 | 结论 |
|---|---|
| 启动 | 去掉 `StartupVeil`。主题色板、字体字号、列宽 / 右栏开关 / 窄窗折叠在窗口创建前写好，首帧直接是三栏骨架；数据块各自到达、各自占位 |
| 会话流选择 | 两级：叶子块换 `SelectableTextBlock`，再加消息级选区层覆盖跨段落；终端选区交给终端控件 |
| 终端 | 用 `Iciclecreek.Avalonia.Terminal 4.1.4` 替换 `VtTerminal` + `TerminalPanel` 的自绘层；保留 `TerminalHost` 的 ConPTY，经 `IPtyConnection` 适配器接入 |
| 基础 | `net9.0` → `net10.0`；Avalonia 保持 12.1.4；新增包固定版本并锁定 |
| 统一交互 | 一份 Ctrl+C / Ctrl+A / 右键优先级表，覆盖输入框、终端、会话流三种焦点 |
| 体验底线 | §1.5 的 E1–E7 是验收基线；成本让位给体验，只有 §1.4 不变量与「不可回滚」能否决 |
| 不做 | 不引 `microsoft/terminal` 原生 DLL、不引 WebView、不拆 `MainWindowViewModel`、不改 agent 终端协议 |

---

## 1. 范围与目标

### 1.1 三个用户可见问题

| 问题 | 现状 | 本文对应 |
|---|---|---|
| 启动慢且先看到整窗遮罩 | 窗口 0.61 s 上屏，界面 2.31 s 才出现；`theme.apply.props` 单段 852 ms | 方案 A |
| 会话流正文不能鼠标拖选 | 正文 / 代码块都是自绘 `TextBlock` + `Inlines`，只能整条复制 | 方案 B |
| 终端功能与体验缺失 | 自写 VT 解析与逐行渲染：无光标、宽字符 / emoji、鼠标上报、完整 SGR/CSI，持续输出卡顿 | 方案 C |

这三项都落在同一个界面壳里：启动骨架决定首帧布局，会话流与终端共用选区、焦点、主题与字体。分三份文档实施会把同一套交互规则改三遍，因此合并为一次界面重构。

### 1.2 本轮做

- 启动：去遮罩、三栏骨架、逐块填充、失败隔离、时间线取证。
- 会话流：叶子块可选、消息级跨段选区、统一复制格式。
- 终端：换 Avalonia 原生终端控件，保留 ConPTY 后端，迁移搜索 / OSC 133 / 快照 / 主题 / 设置。
- 基础：`net10.0` 迁移、包版本锁定、主题与字体前移的公共入口。
- 统一交互：焦点、Ctrl+C / Ctrl+A、右键菜单、选区颜色。

### 1.3 本轮不做

- 不重写 agent 的 `run_terminal` / ACP `terminal_*` 协议，不改 `AgentTerminals` 的注册表与合批策略。
- 不做终端分屏、SSH / 串口、跨窗口迁移、进程级持久化；这些进 §6.12 后续期。
- 不引 WebView（沿用 2026-10-20 R4 决策）。
- 不引 `microsoft/terminal` 的 `TerminalControl` / `HwndTerminal` 原生库（理由见 §6.1）。
- 不拆 `MainWindowViewModel`；启动收益不在拆 VM。
- 不改工作区模型、会话恢复格式、通知与壁纸链路。

### 1.4 不变量

1. 一个窗口一棵树、一个 `MainWindowViewModel`；每个终端页签一个 `TerminalViewModel`。
2. agent 终端（执行记录）与用户终端（右栏页签）继续分离。
3. 主题只从 `Coax*` 资源键与 `coax-*.json` 配置读取，不在控件里写死颜色。
4. 终端后端仍是 PTY，不把管道进程当终端。
5. 所有写入仍走 `EditTracker.trackWrite()` + `guardWrite()`。

### 1.5 体验判据（本文的验收底线）

实现取舍与本文冲突时以本节为准：成本让位给体验。只有「破坏 §1.4 不变量」与「不可回滚」是否决项。

| # | 用户感受 | 判据 |
|---|---|---|
| E1 | 打开就有界面 | 窗口可见即三栏骨架；没有整窗纯色帧，没有「先默认再跳变」 |
| E2 | 界面不闪不跳 | 主题、字号、列宽、右栏开关首帧即终值；骨架与真实内容尺寸同源 |
| E3 | 一进来就能打字 | 首帧后输入卡可输入，回车进队列，就绪后自动发出，输入不丢 |
| E4 | 正文能像网页一样选 | 段落、列表、代码块可拖选并跨块连续；右键有复制 / 复制整条 / 全选 |
| E5 | 终端像 VS Code | 光标、宽字符、emoji、24 位色、鼠标上报、IME、搜索、链接、命令块跳转齐全 |
| E6 | 终端不拖慢界面 | 持续输出不掉帧；切页签不退化成白屏；隐藏页签不抢 CPU |
| E7 | 快捷键不打架 | Ctrl+C / Ctrl+A / 右键在同一套优先级下，三种焦点都符合直觉 |

---

## 2. 现状基线

### 2.1 启动链路

| 阶段 | 位置 | 行为 |
|---|---|---|
| 应用初始化 | `desktop/Coax.Desktop/App.axaml.cs:38-47` | `new MainWindow()` 后挂 `window.Opened`，在 `Background` 构造 `MainWindowViewModel` 并 `AttachViewModel` |
| 首帧只画遮罩 | `Views/MainWindow.axaml.cs:107` | `AppShell.IsVisible = false`，三栏不参与第一轮测量与绘制 |
| 遮罩元素 | `Views/MainWindow.axaml:3842` | `Border#StartupVeil`（品牌 + 「正在载入工作区…」），`ZIndex=50` |
| 接管 | `Views/MainWindow.axaml.cs:5097` `AttachViewModel` | 设 `DataContext` → `AppShell.IsVisible = true` → `InflateOverlays()` → `WarmUpOverlayLayout()` → 投递揭幕 |
| 揭幕 | `Views/MainWindow.axaml.cs:5179` `RevealStartupVeil` | `ContextIdle` 与 2 s 兜底两路触发，160 ms 淡出 |
| 列宽唯一写入点 | `Views/MainWindow.axaml.cs:6719` `ApplyLayoutColumns` | 依赖 `_vm`（当前工作区布局、`DetailsOpen`、`SidebarCollapsed`） |

### 2.2 一次启动的分段耗时

条件：`bin/Release/net9.0`（非 R2R）、`--mock --cwd .tmp\perf-fixture`、真实 `~/.chatacp`、窗口 1339×900、`COAX_START_TRACE`。

| 相对进程启动 | 阶段 |
|---|---|
| 0 ms | `process.start` |
| 344 → 594 | `window.ctor.begin` → `window.xaml.loaded`（MainWindow 实例化 250 ms） |
| 610 | `first.frame`（只有品牌遮罩） |
| 750 | `window.opened`（窗口可见） |
| 875 → 1031 | `vm.ctor.begin` → `vm.ctor.done`（156 ms，其中主题解析 60 ms） |
| 1063 | `vm.attached` / `window.content.visible`（三栏接回布局） |
| 1125 | `overlays.loaded`（76 ms） |
| 1250 | `overlay.warm.settings`（114 ms） |
| 1398 → 2250 | `theme.apply.props`（**852 ms**） |
| 2313 / ~2470 | `startup.veil.hidden` / `faded` |

结论：窗口 0.61 s 上屏，界面 2.31 s 才出现。`theme.apply.props` 是 `ShellTheme.Adopt` 里的
`CoaxPalette.Apply(Application.Current.Resources)`（约 60 个 `Coax*` 键）：此时窗口树已建好、
`DynamicResource` 消费者全部在位，每写一个键触发一轮重新解析。

### 2.3 会话流正文

| 位置 | 现状 |
|---|---|
| `App.axaml:219` | 用户正文：`ctl:MarkdownBlock Text="{Binding Text}"` |
| `App.axaml:254 / 258` | 助手正文（已封口块 + 流式尾块）：`MarkdownBlock`；超出上限的尾块退回 `TextBlock`（`:260`） |
| `App.axaml:237 / 267` | 每条消息只有一枚 `msgCopy` 按钮 → `CopyMessageCommand`（整条复制） |
| `Controls/MarkdownBlock.cs:25,60` | `ContentControl`，内容是一列 `TextBlock` + `Inlines`；文件引用按 `TextLayout.HitTestPoint` 命中 |
| `Controls/CodeText.cs:24,215` | 代码块同样是 `TextBlock` + Run/Token |

`TextBlock` 没有选区。Avalonia 12.1.4 的 `SelectableTextBlock` 已确认提供
`SelectionStart` / `SelectionEnd` / `SelectedText` / `Copy` / `SelectAll` / `ClearSelection` / `HasSelection`
（`~/.nuget/packages/avalonia/12.1.4/lib/net8.0/Avalonia.Controls.xml`）。
它对 `Inlines`（多 Run、自定义前景色）的支持未验证，见 §5.7。

### 2.4 终端面板

| 层 | 现状 | 文件 |
|---|---|---|
| PTY | `CreatePseudoConsole` + 随包 `conpty.dll` / `OpenConsole.exe`（winconpty 1.23.2510.08001） | `Services/TerminalHost.cs`、`Services/ConPtyApi.cs` |
| VT 解析与屏幕 | 自写 `VtScreen` / `VtTerminal` | `Services/VtTerminal.cs`（63 KB） |
| 行模型 | `TerminalSegment` / `TerminalLine` / `TerminalLines` / `TerminalRow`，逐行增量渲染 | `ViewModels/TerminalViewModel.cs` |
| 面板 | 自绘行集合 + 选择 / 搜索 / 链接 / 右键 / 粘贴确认 / 滚动条 | `Views/TerminalPanel.axaml`、`TerminalPanel.axaml.cs`（41 KB） |
| 输入 | 键位直通、Ctrl 组合、鼠标上报编码 | `Services/TerminalInputRouter.cs`、`TerminalKeys.cs` |
| 快照 | `TerminalViewModel.SnapshotText` → `TerminalSnapshots` | `Services/TerminalSnapshots.cs` |
| 命令历史 | 自写 OSC 133 解析器 | `Services/Osc133.cs` |
| 标题 | OSC 0/2 → `TerminalTitleFormatter` | `Services/TerminalTitleFormatter.cs` |
| 恢复 | 页签 / cwd / profile 恢复 | `Services/TerminalRestoreStore.cs` |
| agent | 注册表、执行记录、读取用户终端 | `Services/AgentTerminals.cs`、`HostToolBridge.cs` |

与 VS Code 终端对比，缺口集中在：光标、宽字符 / emoji、SGR/CSI 完整度、鼠标上报、链接、搜索形态、多页签性能。逐项补齐是数周级工作，每一项都要自己维护渲染与输入编码；这是 §6 直接换控件的理由。

### 2.5 版本与依赖

| 项 | 当前值 |
|---|---|
| 目标框架 | `desktop/Directory.Build.props:3` → `net9.0` |
| Avalonia | `Coax.Desktop.csproj:31` → `12.1.4` |
| ConPTY | `conpty/win-x64/conpty.dll` `1.23.2510.08001` |
| 新增终端包 | `Iciclecreek.Avalonia.Terminal 4.1.4`（仅 `net10.0`） |

---

## 3. 总方案

```
MainWindow
├─ 左栏  Workspace / Session
├─ 中栏  Transcript
│        └─ MarkdownBlock
│            ├─ SelectableTextBlock（叶子块）
│            └─ MessageSelectionLayer（跨段选区）
├─ 右栏  Details
│        ├─ 工作台 / 文件 / 检查器
│        └─ TerminalPane（每个页签一个）
│            └─ Iciclecreek TerminalControl
│                ├─ XTerm.NET Terminal（解析 / 缓冲 / 搜索 / marks）
│                └─ IPtyConnection 适配器
│                    └─ TerminalHost（ConPTY）
└─ Overlays（设置 / 命令面板 / 历史）
```

三条主线共享一个基础层：

| 主线 | 内容 | 依赖 |
|---|---|---|
| A 启动骨架 | 主题 / 字体 / 布局前移，逐块填充 | `ShellTheme`、`LayoutStore`、`CoaxFonts` |
| B 会话流选择 | 叶子块 + 消息级选区 | Avalonia 12.1.4 |
| C 终端控件 | 换渲染与交互层，保留 PTY | `net10.0`、Iciclecreek 4.1.4 |
| 基础 | `net10.0` 迁移、包锁定、公共主题入口 | .NET 10 SDK |

终端控件只在首次打开页签时实例化，不进入首帧预算；启动骨架与终端替换可以并行开发，合并点只有主题 / 字体入口。

---

## 4. 方案 A：启动骨架与逐块填充

### 4.1 目标形态（可判定）

1. 窗口首帧即三栏骨架：左栏宽度 = 记录值、中栏页头 + 输入卡、右栏（若上次是开）页签条 + 面板占位。全程没有整窗纯色帧。
2. 不出现「先默认再跳变」：列宽、右栏开关、主题配色、字体字号在首帧就已是最终值。
3. 每个数据块独立就绪，并有独立占位 / 空态 / 失败态；任一块失败只影响该块。
4. 感知指标：窗口可见 ≈ 首帧（0.7–0.9 s）；可交互（会话列表与输入卡可用）≤ 1.2 s；其余块 ≤ 2 s。

### 4.2 三阶段

#### S0 骨架（无 VM，`new MainWindow()` → 首帧）

- 删除 `StartupVeil`（`MainWindow.axaml:3842`）与 `deferredShell.IsVisible = false`（`MainWindow.axaml.cs:107`），`AppShell` 常开；`window.content.deferred` 标记随之删除。
- **布局前移**：`ApplyLayoutColumns` 现在依赖 `_vm`。抽出不依赖 VM 的重载（入参：`LayoutState`、窗口尺寸、`detailsOpen`、`sidebarCollapsed`、`narrowExpanded`），在 `MainWindow` 构造器里、`Show` 之前调用一次；VM 接管后仍走原路径，入参来自同一份 `LayoutStore`，两次写入同值、不产生跳变。
- **右栏可见性前移**：`DetailsFrame.IsVisible="{Binding DetailsOpen}"`（`MainWindow.axaml:959`）在无 VM 时求值为 false，右栏首帧会塌成 0 宽。构造器里先按 `LayoutStore.Load().WorkspaceFor(cwd).DetailsOpen` 设本地值；VM 接管后绑定写入同值。
- **主题与字体前移**：
  - 主题：`ShellTheme.PrimeBeforeWindow()`，在 `App.OnFrameworkInitializationCompleted` 的 `CoaxPalette.Fallback.Apply(this)` 之后调用；此时树不存在，写资源只是字典赋值。VM 构造时 `ApplyThemeByName` 命中同一份缓存（`_frame.Adopted`），不再重复写。
  - 字体：把 `MainWindowViewModel.ApplyFonts`（`ViewModels/MainWindowViewModel.cs:8947`）里写 `Application.Resources` 的部分抽成静态 `CoaxFonts.Apply(Application)`，同样在窗口创建前调用；`LoadFonts`（`:8935`）改为读取配置后调用它。避免首帧默认字号 → 接管后整屏重排。
- **静态占位**（无 VM 也要有形状）：
  - 页头标题：工作区名可由 `Program.StartupCwd` / `LayoutStore.ActiveWorkspace` 直接算出，不需要 VM。
  - 左栏：工作区 / 会话列表区显示 2–3 条骨架行（固定宽高、无文本）。
  - 中栏：会话流空态写「正在准备工作区…」；输入卡可见且可输入，回车进本地队列（§11-8），S1 就绪后自动发出。
  - 右栏：页签条用与真实页签同尺寸的 4 个占位 chip（工作台 / 文件 / 终端 / 检查器），宽度吃同一套尺寸常量，真实页签到达后不改变列宽。

#### S1 VM 接管（实测 ~156 ms）

- `AttachViewModel` 只做 `DataContext = vm`、`ApplyLayoutColumns()`、`SyncNarrowChrome()`、`InflateOverlays()`；不再切换 `AppShell` 可见性，也不再等待 `ContextIdle` 才揭幕。
- `WarmUpOverlayLayout`（114 ms）保留，但排在首帧之后的 `Background`：它是设置页首开长帧的预热，骨架已经可见，这 114 ms 落在用户还在读界面的时段，而不是挡住首帧。
- `StartDeferredStartup`（`MainWindowViewModel.cs:1440`：cron、worker / workflow 列表、文件树根、自动续跑）已在 `Background`，保持。

#### S2 后台块（首帧后）

| 块 | 到达方式 | 占位 → 内容 |
|---|---|---|
| 会话列表 / 标题 | VM 接管 | 骨架行 → 真实行 |
| 输入卡命令 | VM 接管 | 已可输入；队列里的回车在接管后自动发出 |
| 文件树根 | `StartDeferredStartup` | 树空态 → 根节点 |
| worker / workflow 列表 | `StartDeferredStartup` | `navEmpty` → 行 |
| 覆盖层（设置 / 命令面板 / 历史） | 首帧后 `Background` | 不可见，用户点开前装好 |
| 壁纸 | 已异步解码（`ShellTheme` 线程池） | 底色 → 淡入 |
| 终端 / 检查器 / 工作台面板 | 懒加载模板 | 首次打开时实例化；终端页签预创建（§11-9），无 spinner |

每块状态用一个小枚举表达（`Skeleton / Loading / Ready / Empty / Failed`），`Skeleton` 与 `Empty` 在视觉上分开（骨架条 vs 「暂无 Worker」文案）：现有 `navEmpty` / `wfLogEmpty` / `viewerEmptyHint` 只在「确实为空」时出现，需要新增 `Loading*` 标志避免「还没加载」被读成「没有数据」。

### 4.3 防跳变清单

| 项 | 现状 | 处理 |
|---|---|---|
| 窗口 bounds / 最大化 | 已在构造器前置（`MainWindow.axaml.cs:110-126`） | 保持 |
| 列宽 / 中缝 | `ApplyLayoutColumns` 依赖 VM | 抽不依赖 VM 的重载，构造器先写一次 |
| 右栏开关与活动页签 | 绑 VM 的 `DetailsOpen` / `DetailsTab` | 构造器按 `LayoutStore` 设本地值；VM 接管写同值 |
| 主题配色 | VM 构造时写，852 ms | 窗口创建前写（§4.2 S0） |
| 字体 / 字号 | VM 构造时写 | 窗口创建前写（新增 `CoaxFonts.Apply`） |
| 壁纸 | 已异步 | 保持；骨架阶段用底色 + 洗色 |
| 页签条 | 空集合 → 无内容 | 占位 chip，尺寸与真实页签一致 |
| 窄窗折叠（<1024） | `SyncNarrowChrome` 依赖 VM | 构造器用窗口宽 + `LayoutStore` 先算一次 |

### 4.4 失败隔离

- 每一块的就绪路径包 `try/catch`，失败写该块错误条（不是整窗遮罩），其它块继续。
- 现有「2 s 兜底揭幕」的职责转移：不再兜底揭幕，改为兜底把骨架状态标成 `Failed` 并给出重试入口。

### 4.5 验收与取证

1. `COAX_START_TRACE` 新增标记：`frame.skeleton`（首帧三栏）、`layout.preapply`（构造器写入列宽）、`region.ready:<sidebar|chat|details|files|workbench|overlays>`、`region.failed:<name>`。
2. `--shot` 新增 `--shot-timeline <秒列表>`（例如 `0.2,0.6,1.2,2.0`）：按时刻各抓一张 `NN-t<秒>.png` + `.tree.txt` + `.style.txt`。判据：
   - t=0.2 / 0.6：`AppShell` 存在且无 `StartupVeil`；列宽与 `LayoutStore` 一致；右栏开时宽度 = 记录值。
   - t=1.2：左栏出现真实会话行（或 `region.ready:sidebar`），页头标题不是占位。
   - t=2.0：`region.ready:files` / `region.ready:workbench`。
   - 任一帧的非背景像素占比 > 35%（防整窗纯色，取样用现有 PNG 剖面脚本）。
3. `COAX_LOG_TRACE=<file>`：整场绑定错误条数不高于基线（2026-11-24 复核记录为 58 条，均为无 VM 时的瞬时 null）。去掉遮罩后首帧无 VM，这一类错误会提前出现，数量允许持平但不允许增长到百条级。
4. 人工验收（真实窗口）：冷启动连续三次，肉眼确认无纯色帧、无列宽跳动、无跳色；首帧即可点左栏、在输入卡里打字，回车后在就绪时自动发出（§11-8）。

### 4.6 风险

| 风险 | 说明 | 缓解 |
|---|---|---|
| 首帧变重 | R14 记录「只画遮罩」把 `ctor.end → first.frame` 从 328 ms 压到 78 ms；三栏参与首帧后这一段会回到 200–300 ms | 窗口可见时间约 +150 ms，但首帧即完整界面；验收单列这一项，不与旧数字互比 |
| 骨架与真实内容形态不一致 | 占位 chip / 骨架行宽度不同会跳 | 尺寸走同一套常量；`--shot` 对比 t=0.6 与 t=2.0 的控件 bounds |
| 绑定错误 | 无 VM 时 `$parent[Window].DataContext.XxxCommand` 全部为 null | 只影响日志；如出现可见异常（命令报错弹窗）再加 `DataContext is null` 的守卫 |
| VM 构造期间输入无响应 | 156 ms 一帧 | 输入写本地队列，不依赖 VM；就绪后一次性发出，用户看不到丢字 |
| 预热后移带来的设置首开长帧 | `WarmUpOverlayLayout` 移到首帧后，用户若在 200 ms 内点设置，仍会吃 110–140 ms | 保持「首帧后立即 Background 预热」；`--shot` 的 `settings-scroll` 场景继续按 fmax 记录 |

---

## 5. 方案 B：会话流正文鼠标选择与复制

### 5.1 现象与根因

- 助手正文 / 用户正文 / 代码块都是自绘 `TextBlock` + `Inlines`（§2.3），拖动只会命中文件引用或链接，没有文本选区；唯一复制入口是每条消息右上角的 `msgCopy`（整条复制）。
- 用户诉求：鼠标拖选任意片段（一段话、一段代码、跨段落）后 Ctrl+C。

### 5.2 选型

| 方案 | 覆盖范围 | 成本 | 判定 |
|---|---|---|---|
| 1. 叶子块换 `SelectableTextBlock` | 单个段落 / 单个代码块内可选，Ctrl+C、双击选词、右键菜单走框架 | 小（改渲染器建块处） | 先做 |
| 2. 消息级选区（自建） | 跨段落 / 列表 / 代码块，一个气泡内的连续选区 | 中（选区模型 + 高亮层 + 复制拼装） | 随后做 |
| 3. 只加「复制整条」按钮 | 无选区 | 零 | 已有，保留作为兜底 |

方案 1 与 2 不互斥：方案 1 是方案 2 的每块落点，方案 2 只在其上加跨块逻辑。全部落在一个渲染器里，用户行 / 助手行 / 工具输出行 / 思考行（都用 `MarkdownBlock`）自动获得。

### 5.3 方案 1：叶子块可选

- `MarkdownBlock` 建段落 / 标题 / 列表项 / 引用 / 表格单元处，把 `TextBlock` 换成 `SelectableTextBlock`；`CodeText.NewBlock`（`Controls/CodeText.cs:215`）同样替换。
- 组合子（`Run` 上的前景色、文件引用弱表、行内 code 背景）保持不变；文件引用点击（`OnFileRefPressed`）先判命中，命中就打开文件，未命中交给 `SelectableTextBlock` 选择。
- 复制路径：`SelectableTextBlock` 自带 Ctrl+C 与右键菜单；全局 Ctrl+C 在窗口层不拦截（除非有选区，见 §5.4）。
- 视觉：`SelectableTextBlock.SelectionBrush` 统一取新增资源键 `CoaxSelectionBg`（accent 28–35% 叠底色，与用户气泡同源配方），`SelectionForegroundBrush` 留空沿用正文色。

### 5.4 方案 2：消息级选区

数据结构：

```
BlockRef   { SelectableTextBlock Block; int GlobalStart; int Length; }
SelectionModel {
    int AnchorBlock, AnchorOffset;      // 按下点
    int FocusBlock,  FocusOffset;       // 拖动点
    bool Active; string MessageKey;     // 一条气泡 = 一个 key（Row 的 id）
}
```

- `MarkdownBlock` 在构建 / 增量追加时维护有序 `BlockRef` 表；整篇重建时清空。
- 指针：
  - `PointerPressed`：先走文件引用命中；未命中且按在文本上 → 记 anchor（块号 + `TextLayout.HitTestPoint` 字符偏移），`e.Pointer.Capture(this)`。
  - `PointerMoved`（捕获中）：命中当前块或相邻块 → 更新 focus；超出 `MarkdownBlock` 上下边 → 请求窗口按一行滚动（复用 `TranscriptAutoScroll` 的滚动通道，滚动期间持续按指针位置重算 focus）。
  - `PointerReleased`：释放捕获，保留选区。
- 高亮：每个 `MarkdownBlock` 内部叠一个 `SelectionHighlight : Control`（自定义 `Render`），内容 = 本块与选区相交的区间，用 `TextLayout.HitTestTextRange(start, len)` 取矩形并填 `CoaxSelectionBg`。Avalonia 的 `TextBlock` 没有选区画刷，这是唯一稳定做法。
- 复制：窗口层 Ctrl+C 优先判 `SelectionModel.Active` → 按 `BlockRef` 顺序拼接 `GetTextRange(start, len)`，块之间插 `\n`；代码块被完整覆盖时补带语言标识的三反引号围栏（§11-7）。右键菜单：复制、复制整条消息、全选此消息。
- 与现有行为的边界：
  - 流式追加（`AppendedParses` 路径）会让块偏移变化 → 选区活动时新内容到达即清空选区。
  - 虚拟化回收 / 切会话 → 清空选区。
  - 拖选期间暂停「跟随到底部」（现有 `TranscriptAutoScroll` 的追帧请求置为暂停，松手恢复）。
  - 双击选词由 `SelectableTextBlock` 提供（块内）。
  - 图片点击放大、链接点击、`msgCopy`、`EditMessage` 不受影响（这些控件的命中优先于选区）。

### 5.5 验收

1. 探针（`Coax.Spike` 或 `--shot` 内联，零额度）：
   - 构造一条含 3 个段落 + 1 个代码块的助手消息；
   - 合成 `PointerPressed → PointerMoved ×N → PointerReleased`（跨 2 块）；
   - 断言 `SelectionModel` 覆盖的块数与字符区间、Ctrl+C 后剪贴板文本等于拼接结果。
2. 视觉：截图取样选区矩形颜色 = `CoaxSelectionBg`；代码块内选区与正文连续，无断层。
3. 回归：单块拖动、双击选词、文件引用点击（仍打开文件）、链接点击、图片点击、整条复制按钮、重发按钮。
4. 性能：1000 行消息内拖选，`SelectionHighlight` 仅重绘相交块；`72-perf-scenes` 的 `gt100` 不增加。

### 5.6 未验证项（实施第一步先做 spike）

- `SelectableTextBlock` 对 `Inlines`（多 `Run`、`Run.Foreground`、行内 code 背景、`InlineUIContainer`）的选择与渲染行为。若 `Inlines` 不可用，退路是：段落层用一个 `SelectableTextBlock` 承载纯文本（放弃段内混排），代码块单独可选 —— 需要重新评估视觉损失。
- `SelectionStart` / `SelectionEnd` 的类型（字符索引 vs `TextPosition`）与 `GetTextRange` 的等价 API，以 12.1.4 的反射结果为准。
- 系统级 Ctrl+C 与输入框（composer）的优先级：composer 有焦点时复制的应是输入框内容。

---

## 6. 方案 C：终端面板换用 Iciclecreek 控件

### 6.1 选型结论

PowerShell 仓库本身没有图形界面：`src` 下只有 `Microsoft.PowerShell.ConsoleHost`、`System.Management.Automation`、`Microsoft.PowerShell.SDK` 和平台入口，没有 WPF / WinForms / Avalonia 项目；PowerShell 7 的 `pwsh` 是控制台应用，界面由宿主终端提供。Windows PowerShell ISE 只支持 5.1 且停止功能开发。Coax 继续把 `pwsh` 当 PTY 子进程，界面由终端控件负责。

| 方案 | 跨平台 | 嵌入形态 | 功能 | 代价 | 结论 |
|---|---|---|---|---|---|
| `microsoft/terminal` 的 `TerminalCore` / `HwndTerminal` 源码 | Windows | 原生 HWND + 平铺 C ABI | 高（AtlasEngine、ControlCore） | 需要 VS 2026 + WinUI 工作负载；官方工程带 XAML 激活工厂，运行时可能要求 Windows App SDK；HWND 子窗口有 airspace；标题 / 搜索 / 链接 / 右键 / 剪贴板要自己补导出；上游 API 不承诺兼容 | 不选 |
| `Iciclecreek.Avalonia.Terminal 4.1.4` | Windows / Linux / macOS | Avalonia 原生控件 | 高（XTerm.NET + Porta.Pty） | 仅 `net10.0`；4.x API 仍在演进 | 选 |
| `RoyalTerminal 0.7.2` | Windows / Linux / macOS | Avalonia 控件 + Skia | 很高（可选 `libghostty-vt` 原生 VT、SSH / Telnet / 串口、capture/replay） | 0.x；依赖面大（SSH.NET、System.IO.Ports 等） | 备选 |
| xterm.js + WebView | 全平台 | WebView | 最高（VS Code 同款） | 需要 WebView2 / WebKitGTK / WKWebView 与 JS 桥 | 不选（沿用 2026-10-20 R4 决策） |
| 继续自绘 `VtTerminal` | Windows | Avalonia 自绘 | 低（见 §2.4 差距） | 逐项补齐周期长，且要自己维护渲染与输入编码 | 不选 |

选择 Iciclecreek 的理由：

1. 它已经是 Avalonia 控件，直接进现有视觉树，没有 HWND / airspace，也没有原生 DLL 打包与 WinUI 运行时依赖。
2. 纯托管、MIT，可读可改；`XTerm.NET` 与 `Porta.Pty` 由同一作者维护，版本配套。
3. 它把 Coax 缺的功能一次性补齐：宽字符 / emoji / 组合字、truecolor、鼠标上报、Kitty 键盘协议、Sixel / Kitty 图形、搜索、OSC 133、链接、剪贴板、滚动条。
4. 提供 `AttachConnection(IPtyConnection)`，可以继续用 Coax 现有的 ConPTY 后端，迁移风险集中在适配层。

`RoyalTerminal` 留作备选：如果后续要做 SSH / 串口 / capture-replay，或者需要原生 `libghostty-vt` 的 VT 保真度，再评估升级。

### 6.2 目标架构与数据流

```
pwsh (ConPTY)
   │  TerminalHost.Output (read end)  /  Input (write end)
   ▼
TerminalHostPtyConnection : IPtyConnection
   │  ReaderStream / WriterStream / Resize / Kill / ProcessExited
   ▼
Iciclecreek TerminalControl
   ├─ XTerm.NET Terminal：VT 解析、TextBuffer、scrollback、selection、search、marks
   └─ Avalonia 渲染：DrawingContext + Skia 图片层
```

关键决定：

- 控件拥有 VT 解析、屏幕缓冲、选区、搜索、链接、鼠标编码、光标绘制。
- Coax 拥有进程生命周期、页签、profile / 信任、恢复、agent 快照、命令历史、quick fix、主题来源。
- 命令块显示（gutter 颜色、跳到上 / 下一个提示符、选命令输出）以控件的 `VisibleMarks` / `ShellState` 为准；`Osc133Parser` 继续从 PTY 字节流取文本，只供 `ForegroundCommand` / quick fix / `terminal_history` / agent 上下文（§11-3）。一个面向像素，一个面向文本，数据源不同但用途不重叠。
- `TerminalHost` 的 `PumpOutputAsync` 与控件的读循环互斥：`AttachConnection` 前必须停止泵线程并把 `Output` / `Input` 直接交给适配器，避免两个读者分走字节。

### 6.3 包与版本

| 包 | 版本 | 许可 | 目标框架 | 说明 |
|---|---|---|---|---|
| `Iciclecreek.Avalonia.Terminal` | 4.1.4 | MIT | `net10.0` | 控件、搜索、marks、选区、链接、图形 |
| `XTerm.NET` | 3.0.3 | MIT | `net10.0` | headless VT 引擎、`TextBuffer`、`SelectionManager` |
| `Porta.Pty` | 2.2.4 | MIT | `net10.0` | Windows ConPTY / Unix forkpty，`IPtyConnection` |

传递依赖：Avalonia 12.0.4、Avalonia.Skia 12.0.4、SkiaSharp.HarfBuzz 3.119.4、Unicode.net 2.0.0、Wcwidth 4.0.1。Coax 的 Avalonia 12.1.4 满足下限。

包只有 `net10.0`，因此 `desktop/Directory.Build.props` 的 `net9.0` 必须升到 `net10.0`；本机已装 .NET SDK 10.0.300。

### 6.4 API 映射（已核对 4.1.4 / 3.0.3 的公开成员）

| Coax 需求 | 控件 API | 状态 |
|---|---|---|
| 接入自己的 PTY | `AttachConnection(IPtyConnection)` / `DetachConnection()` | 已验证 |
| 搜索 | `FindInBuffer` / `FindInBufferAsync` / `FindNext` / `FindPrevious` / `ClearSearch`；`SearchHitCount` / `SearchCurrentIndex` / `SearchTruncated` | 已验证 |
| OSC 133 命令块 | `VisibleMarks`、`ShellState`、`ScrollToPreviousPrompt` / `ScrollToNextPrompt`、`SelectCommandOutput`、gutter 颜色 | 已验证 |
| 屏幕快照 | `Terminal` 属性（`XTerm.Terminal`）→ `Buffer` / `GetLine` / `TranslateToString` | 已验证 |
| 选区 | `Terminal.Selection`（`GetSelectionText` / `HasSelection`）、`CopyAsync` / `CutAsync` / `PasteAsync` | 已验证 |
| 链接 | `HoveredLink`、`UrlClicked`、`DetectUrls`、`LinkClickModifiers` | 已验证 |
| 标题 / 目录 | `TitleChanged`、`CurrentDirectory`、`CurrentLineText` | 已验证 |
| 通知 / bell | `AttentionRequested`、`NotificationRequested` | 已验证 |
| 粘贴确认 | `PasteRequested`（可取消 / deferral） | 已验证 |
| 输入回传 | `InputSent`、`Terminal.DataReceived` | 已验证 |
| 字体 / 字号 / 行高 / 对比度 | `TerminalOptions.FontFamily` / `FontSize` / `LineHeight` / `MinimumContrastRatio` / `LetterSpacing` | 已验证 |
| 16 色主题 / 前景 / 背景 / 选区 / 光标 | `TerminalOptions.Theme`（`ThemeOptions` 全 16 色 + `Foreground` / `Background` / `Cursor` / `CursorAccent` / `Selection`） | 已验证 |
| 光标样式 / 闪烁 / 频率 | `TerminalOptions.CursorStyle` / `CursorBlink` / `CursorBlinkRate` | 已验证 |
| 右键选词 | `TerminalOptions.RightClickSelectsWord` | 已验证 |
| 滚动 | `ViewportY` / `MaxScrollback` / `ScrollPageUp` / `ScrollToTop` / `ScrollToBottom` / `FollowTail` | 已验证 |
| 多行粘贴 / bracketed paste | 控件内部处理；Coax 通过 `PasteRequested` 做确认 | 已验证 |
| Sixel / Kitty 图形 | README 声明支持 | 需 spike |
| 宽字符 / emoji / 组合字 | XTerm.NET README 声明支持 | 需 spike |
| 多页签 | 每个页签一个 `TerminalControl` + `TerminalViewModel` | 设计 |

### 6.5 PTY 适配层

`Porta.Pty.IPtyConnection`（2.2.4，反射核对）包含：

```
Stream ReaderStream
Stream WriterStream
int Pid
int ExitCode
int ExitSignal
bool HasExited
bool SupportsCancellableRead
event EventHandler<...> ProcessExited
void Resize(int cols, int rows)
void Kill()
Task KillAsync(bool entireProcessTree, TimeSpan? grace)
bool WaitForExit(int milliseconds)
```

`TerminalHostPtyConnection` 的映射：

| `IPtyConnection` | `TerminalHost` |
|---|---|
| `ReaderStream` | `Session.Output`（conpty 输出读端） |
| `WriterStream` | `Session.Input`（conpty 输入写端） |
| `Resize(cols, rows)` | `TerminalHost.Resize(cols, rows)` |
| `Kill()` | `TerminalHost.Stop()` |
| `Pid` | `ChildPid` |
| `ExitCode` | `Exited` 事件里的退出码 |
| `ProcessExited` | 转发 `Exited` |
| `WaitForExit(ms)` | `WaitForSingleObject` + `GetExitCodeProcess` |
| `SupportsCancellableRead` | `false`（当前 `FileStream` 是同步构造；读循环放线程池） |

实施约束：

1. **单一读者**：`AttachConnection` 前停掉 `PumpOutputAsync`，把 `Output` 从事件泵转为流读取。两处同时读会把字节流拆散。
2. **重启**：`TerminalHost` 每次重启换一代 `Session`。适配器在旧代 `Exited` 后 `DetachConnection`、释放旧流、等新代启动后重新 `AttachConnection`；若控件不支持同一实例重复 attach，则重建 `TerminalControl`。实施第一步用 spike 验证。
3. **线程**：`Resize` / `Kill` 从 UI 线程调用；`ReaderStream` 的读由控件自己的读循环负责，回调到 UI 线程用 Avalonia dispatcher。
4. **诊断**：`ShellName`、`HostDiagnostics`、`PtyBackend` 保留在 `TerminalViewModel`，设置页继续显示。
5. **旧接口清理**：`AttachWindow` / `SetVisible` 只服务于旧的自绘方案（把 conhost 窗口重定向到主窗口），控件接管后不再需要；先保留 API，确认无调用后删除。`ClearScreen` 改用控件的 `ClearScreen()`。

未来跨平台：控件侧已经支持 Linux / macOS；Coax 的宿主仍是 Windows-first。等应用要真正跨平台时，把 `TerminalHost` 换成 `Porta.Pty` 的 `PtyProvider` 即可，控件与交互层不用动。

### 6.6 终端设置映射

| Coax 设置 | 映射 | 状态 |
|---|---|---|
| 字体族 / 字号 | `TerminalOptions.FontFamily` / `FontSize` | 直接 |
| 行高 | `TerminalOptions.LineHeight` | 直接 |
| 最小对比度 | `TerminalOptions.MinimumContrastRatio` | 直接 |
| 光标样式 / 闪烁 | `TerminalOptions.CursorStyle` / `CursorBlink` / `CursorBlinkRate` | 直接 |
| 16 色 / 前景 / 背景 / 选区 / 光标色 | `TerminalOptions.Theme` | 直接（`Coax*` 颜色转 hex 字符串） |
| 铃声音量 / 时长 | `TerminalOptions.BellStyle` / `BellSound` / `BellVolume` + `AttentionRequested` | 需接线 |
| 右键行为 | `RightClickSelectsWord` + 宿主菜单 | 部分 |
| 粘贴警告 / 多行确认 | `PasteRequested` + 现有确认条 | 部分 |
| 滚动回看行数 | `TerminalOptions.Scrollback` / `BufferSize` / `MaxScrollback` | 直接 |
| Unicode 版本 / 歧义宽 / 重叠字形重缩放 | 未找到对应 API；XTerm.NET 自带 wcwidth 表 | 从设置页移除（§11-4）；CJK 宽度与 emoji 进 §9.3 必测 |
| 关闭确认 / 工作区信任 / profile / 快照开关 | Coax 侧 | 不变 |

设置页 `MainWindow.axaml:3276-3341` 的控件保留；Unicode 三项按 §11-4 从界面移除（配置值仍读入，不丢用户设置）；其余项逐一对照，做到可见即生效，不在页面上留「写了没用」的开关。

### 6.7 保留 / 删除 / 改造

| 文件 / 类型 | 处理 |
|---|---|
| `Services/TerminalHost.cs`、`ConPtyApi.cs` | 保留；新增 `ReaderStream` / `WriterStream` 访问与泵线程交接 |
| `Services/TerminalSettings.cs`、`TerminalTrustGate.cs`、`TerminalRestoreStore.cs` | 保留 |
| `Services/TerminalTitleFormatter.cs` | 保留；标题来源改为控件的 `TitleChanged`，保留现有兜底规则 |
| `Services/TerminalSnapshots.cs` | 改造：从 `XTerm.Terminal.Buffer` 生成文本，保留 20 000 字符 / 行数 / truncated 语义 |
| `Services/Osc133.cs` | 保留为文本源（非影子对照）：继续从 PTY 字节流喂入，供 `ForegroundCommand` / quick fix / `terminal_history` / agent 上下文；命令块显示改用控件 marks |
| `Services/AgentTerminals.cs`、`HostToolBridge.cs`、`Coax.Acp/GrokTerminalBridge.cs` | 保留，不改协议 |
| `Services/VtTerminal.cs` | 退出渲染路径；先保留作对照 / 影子解析，确认无差异后删除 |
| `ViewModels/TerminalViewModel.cs` 的行模型 | 删除 `TerminalSegment` / `TerminalLine` / `TerminalLines` / `TerminalRow` 及渲染相关逻辑；保留页签状态、host、profile、标题、快照入口 |
| `Views/TerminalPanel.axaml` / `.axaml.cs` | 改造：正文换 `TerminalControl`；保留顶栏、搜索条、quick fix、粘贴确认、关闭确认；删除逐行渲染、选择、鼠标编码、滚动映射 |
| `Services/TerminalInputRouter.cs`、`TerminalKeys.cs` | 大部分删除；窗口级快捷键（新建页签、搜索、关闭）留在 `MainWindow` |
| `Views/TerminalRowView` 等逐行控件 | 删除 |

### 6.8 多页签、恢复与隐藏

- `MainWindow.axaml:23-24` 的 `TerminalPaneTemplate` 保持：每个 `TerminalViewModel` 仍对应一个面板。
- `TerminalPaneHosts`（`MainWindow.axaml:1122-1123`）继续承载多个页签；每个页签的 `TerminalControl` 独立。
- 隐藏页签：`IsVisible=false` 的控件保留缓冲与进程；需要实测隐藏页签的 CPU / GPU / 内存开销。若开销高，隐藏时暂停渲染（`SuppressCursor` / 不刷新）并在切回时 `Refresh()`。
- 恢复：`TerminalRestoreStore` 的格式不变；控件加载后再 `AttachConnection`，避免在模板未应用前 attach。
- 关闭确认：用 `ShellState == Running` 判断命令是否在跑；`TerminalViewModel` 现有 `ConfirmCloseTerminal` 逻辑保留。
- 新页签首开：控件 + XTerm 初始化有一次性成本。采用预创建（§11-9）：`TerminalViewModel` 建立时在后台构造控件与 `XTerm.Terminal`，模板应用后立即 `AttachConnection`，用户第一次看到页签时提示符已就绪；确因冷启动抢资源而未就绪时，显示与终端同底色的空行骨架，不出现 spinner。

### 6.9 主题、字体与选区

- 主题：`Coax*` 键 → `ThemeOptions` 的 16 色 + `Foreground` / `Background` / `Cursor` / `CursorAccent` / `Selection`；`CoaxSelectionBg` 同时用于会话流选区与终端选区，保证两处观感一致。
- 字体：继续由 `CoaxFonts.Apply(Application)` 在窗口创建前写好；终端控件的 `FontFamily` / `FontSize` 从 `TerminalSettings` 读取，行高从设置读。
- 背景 / 玻璃：终端面板的底色由控件 `Background` 提供；壁纸 / 亚克力按现有 `theme` 配置决定是否透出，控件不参与窗口合成。
- gutter：OSC 133 成功 / 失败 / prompt 颜色映射到 `GutterSuccessBrush` / `GutterFailureBrush` / `GutterPromptBrush`。

### 6.10 跨平台边界

- 终端层（控件 + 渲染 + 输入 + VT）在 Windows / Linux / macOS 可用。
- Coax 宿主仍依赖 Windows：ConPTY、`conpty.dll`、壁纸 / 亚克力、部分 Win32 互操作。本文只让终端层具备跨平台能力，不承诺整应用跨平台。
- 后续要跨平台时，把 PTY 后端换 `Porta.Pty`，`IPtyConnection` 适配层与控件不变。
- 本期验收平台只有 Windows（§11-10）：Linux / macOS 不做真机验收，也不为它们改布局、快捷键与字体回退。

### 6.11 风险与缓解

| 风险 | 说明 | 缓解 |
|---|---|---|
| `net10.0` 迁移 | 全仓项目、CI、发布脚本、分析器都可能受影响 | 单独提交；先跑 `build.ps1` + `Coax.Spike` 全场景；保留回滚分支 |
| 包成熟度 | 4.x、单一主维护者，API 可能变动 | 固定 4.1.4 + `packages.lock.json`；保留 fork 能力（MIT） |
| 渲染性能 | 纯托管 / Skia 文本路径，持续输出与多页签下可能不如现在的逐行缓存 | 用 `seq 1 200000`、`htop`、多页签压测；必要时调 `TerminalRenderThrottle.TargetFrameRate`、隐藏页签暂停刷新 |
| PTY 交接 | 泵线程与控件读循环抢同一流 | attach 前停泵；spike 验证重启 / detach / re-attach |
| 功能回退 | Unicode 版本、歧义宽、重叠字形没有一一对应 | Unicode 三项从界面移除（§11-4）；宽度 / emoji 进 §9.3 必测，出问题在控件外补 |
| 内存 | 每个页签一个 Terminal + 缓冲 + 图片缓存 | 隐藏页签测内存；必要时限制图片缓存 / scrollback |
| 主题映射 | `Coax*` 颜色与 `ThemeOptions` 字符串格式不一致 | 统一转换函数 + 截图比对 |
| 输入法 / 焦点 | Avalonia 文本框、终端控件、会话流三处焦点切换 | §7 的优先级表 + 真实窗口验收 |

### 6.12 后续期（原终端补齐计划未完成项）

本期只做体验门槛内的替换。以下事项沿用原计划的验收口径，替换稳定后再排期；不进本期验收，也不在本期实现。

| 期 | 内容 | 体验收益 |
|---|---|---|
| N1 | 分屏（水平 / 垂直）、页签组、主区终端编辑器、固定尺寸 | 多命令并排对照 |
| N2 | profile 检测与配置（pwsh / cmd / Git Bash / WSL / NuShell）、默认 profile、`TERM_PROGRAM` | 开箱即用，少配环境 |
| N3 | 布局 / 进程持久化、崩溃恢复、关窗确认 | 重启不丢现场 |
| N4 | agent 深度：`terminal_selection` / `terminal_last_command` / `terminal_send`（审批）、失败 quick fix 联动 | agent 与终端协作 |
| N5 | 性能规模化：独立 pty host、XON/XOFF、30 分钟长跑、终端诊断面板 | 极端输出与长时间使用不变慢 |
| N6 | 可访问性与国际化：屏幕阅读器文本提供者、命令态播报、高对比度、RTL | 辅助技术与多语言 |

流畅度阈值沿用被删除的终端补齐计划（`git show 5962775:docs/design/2026-11-26-coax-terminal-vscode-parity-plan.md`）：键入回显 P95 ≤ 80 ms、持续输出帧 P95 ≤ 33 ms、1 MB 文本 ≤ 1.5 s、Ctrl+C ≤ 100 ms、新页签冷启 ≤ 800 ms。换控件后先重测一次基线，之后按「不劣化超过 10%」回归。

---

## 7. 统一交互规则

### 7.1 Ctrl+C / Ctrl+A / 右键

| 焦点 / 状态 | Ctrl+C | Ctrl+A | 右键 |
|---|---|---|---|
| 输入框（composer / 搜索 / 重命名）有选区 | 复制输入框选区 | 全选输入框 | 输入框默认菜单 |
| 终端有选区 | 复制终端选区（保留现有「有选区复制、无选区 SIGINT」语义） | 全选终端缓冲 | 控件菜单（复制 / 粘贴 / 全选 / 选词） |
| 终端无选区 | 发送 `\x03`（中断） | 不拦截 | 控件菜单 |
| 会话流消息选区激活 | 复制拼接后的选区 | 全选当前气泡 | Coax 菜单（复制 / 复制整条 / 全选此消息） |
| 会话流无选区 | 不拦截 | 不拦截 | 默认 |
| 其它 | 默认 | 默认 | 默认 |

实现落点：窗口层 `KeyDown` 只做「谁有焦点 + 谁有选区」的分发；终端的 Ctrl+C / Ctrl+A 由控件的 `ShortcutMode` 与 `Terminal.Selection` 决定，Coax 在窗口层补「有选区时优先复制」这一条。

### 7.2 焦点与 IME

- 终端控件是普通 Avalonia 控件，焦点、IME、Tab 顺序沿用框架；不再需要旧的 1×1 隐藏输入框与 IME 浮层。
- 页签切换时把焦点交给新页签的 `TerminalControl`；从终端切到 composer 时，终端的选区保留，Ctrl+C 仍按 §7.1 判定。
- 搜索条打开时焦点在搜索框，`FindNext` / `FindPrevious` 不抢终端焦点。

### 7.3 选区颜色与复制格式

- 会话流与终端共用 `CoaxSelectionBg`；终端同时设置 `ThemeOptions.Selection` 与 `SelectionBrush`，失焦色用 `SelectionInactive`。
- 会话流复制：块间 `\n`，代码块完整覆盖时补围栏；终端复制：控件原生 `GetSelectionText`，保留换行。
- 复制整条消息仍走 `CopyMessageCommand`，格式不变。

### 7.4 搜索与链接

- 终端搜索条映射到 `FindInBuffer` / `FindNext` / `FindPrevious` / `ClearSearch`；`SearchHitCount` / `SearchCurrentIndex` 驱动「3/17」计数；`SearchHighlightBrush` / `SearchCurrentBrush` 取 Coax 主题色。
- 会话流搜索沿用现有逻辑；两个搜索框互不共享状态。
- 终端链接用控件 `HoveredLink` / `UrlClicked`；文件引用仍走 Coax 的 `TerminalLinks` / 文件打开逻辑。链接点击修饰键按平台默认（Windows/Linux Ctrl，macOS Cmd）。

---

## 8. 实施顺序与工作量（估）

| 阶段 | 内容 | 估 | 合并边界 |
|---|---|---|---|
| P0 基础 | `net9.0` → `net10.0`；加 Iciclecreek / XTerm.NET / Porta.Pty 并锁版本；`packages.lock.json`；跑通 `build.ps1` 与 `Coax.Spike` | 1–2 d | 单独提交，先于所有 UI 改动 |
| P1 启动骨架 | 主题 / 字体前移；`ApplyLayoutColumns` 去 VM 依赖；删 `StartupVeil`；三栏骨架与占位；块状态；`--shot-timeline` | 4–5 d | 可独立合并（先拿到「无遮罩 + 早显示」） |
| P2 会话流选择 | `SelectableTextBlock` spike → 叶子块替换（含 `CodeText`）；消息级选区 / 高亮 / 复制 / 右键 | 3–4 d | 可独立合并 |
| P3 终端控件 spike | 独立探针窗口：`AttachConnection` + pwsh；vim/htop、CJK/emoji、鼠标、resize、IME、重启 attach | 1–2 d | 决策门：通过才进 P4 |
| P4 终端替换 | `TerminalHostPtyConnection`；`TerminalPanel` 换控件；搜索 / OSC 133 / 快照 / 标题 / 链接 / 主题 / 设置迁移；删除旧渲染 | 5–8 d | 单独提交，带 `COAX_TERMINAL_LEGACY=1` 回退开关 |
| P5 清理与验收 | 删 `VtTerminal` 渲染路径与旧控件；性能 / 回归 / 证据；文档更新 | 2–3 d | 与 P4 同一发布窗口 |

总计约 3 周（单人，估算，未含并行评审与返工）。P1 与 P2 可在 P0 之后并行；P3 只依赖 P0。

### 8.1 回退开关

- `COAX_TERMINAL_LEGACY=1`：继续用旧 `TerminalPanel` / `VtTerminal`，用于 P4 期间对照与线上回退；保留 2 个发布周期（§11-5），随后按 §11-14 删除。
- `COAX_UI_SKELETON=0`：临时恢复旧遮罩路径，用于启动问题定位；默认开启骨架。
- 包版本回退：`net10.0` 迁移单独提交，必要时整支回滚。

---

## 9. 验收与取证

### 9.1 启动

- `COAX_START_TRACE` 标记齐全：`frame.skeleton`、`layout.preapply`、`region.ready:*`、`region.failed:*`。
- `--shot-timeline 0.2,0.6,1.2,2.0` 四帧满足 §4.5；非背景像素占比 > 35%。
- 冷启动三次：无纯色帧、无列宽跳动、无跳色；首帧可点左栏与输入卡。
- 绑定错误条数不高于基线，且不出现百条级增长。

### 9.2 会话流

- 探针：跨 2 块拖选 + Ctrl+C，剪贴板文本等于拼接结果。
- 视觉：选区颜色 = `CoaxSelectionBg`；代码块与正文连续。
- 回归：文件引用点击、链接、图片、整条复制、重发、虚拟化滚动。
- 性能：1000 行消息拖选，仅相交块重绘；`72-perf-scenes` 的 `gt100` 不增加。

### 9.3 终端

`Coax.Spike` 新增 `terminal-control-parity` 场景，逐项断言：

1. 启动 `pwsh`，提示符可见；键入回显正确。
2. `vim` / `htop` / `lazygit` 全屏重绘；alternate screen 正常。
3. `printf` CJK / emoji / 组合字；列宽对齐。
4. 256 色与 truecolor；粗体 / 斜体 / 下划线 / 删除线 / 反显。
5. 鼠标上报（vim `set mouse=a`）、滚轮、Shift+Click 绕过鼠标模式。
6. 选择、双击选词、三击选行、Ctrl+C 复制、右键菜单、粘贴（含多行确认）。
7. 搜索：`FindInBuffer` 命中数 / 当前索引 / 高亮；`F3` / `Shift+F3` 跳转。
8. OSC 133：注入 shell integration 后，`VisibleMarks` / `ShellState` / 命令块跳转正确；`Osc133Parser` 的 `ForegroundCommand` 与退出码指向同一条命令。
9. 标题 / 目录：`TitleChanged`、`CurrentDirectory` 与现有页签标题规则一致。
10. 快照：`terminal_snapshot` 输出与旧实现同语义（列 / 行 / 截断 / 20 000 字符）。
11. 关闭确认：`ShellState == Running` 时弹确认；命令结束后不弹。
12. 多页签：4 个页签同时输出；隐藏页签可切回；内存与 CPU 记录。
13. 重启：`TerminalHost` 重启后重新 attach，输出与输入正常。
14. IME：中文输入、候选窗、组合字提交。
15. 链接：OSC 8 与自动检测；点击按修饰键打开。
16. 隐藏页签：切走后渲染暂停（GPU / CPU 回落），切回立即显示最新内容，无白屏。
17. 预创建：新建页签到提示符可见 ≤ 800 ms（热启 ≤ 400 ms），其间不出现 spinner。

### 9.4 性能预算

| 项 | 预算 |
|---|---|
| 启动窗口可见 | ≤ 0.9 s（首帧即骨架） |
| 可交互 | ≤ 1.2 s |
| 全部块就绪 | ≤ 2 s |
| 终端持续输出 | 200 000 行不卡顿；帧时间不高于基线 + 10% |
| 终端输入延迟 | 按键到回显 ≤ 1 帧（30–60 FPS 下） |
| 多页签内存 | 4 页签增量记录；不得高于旧实现 2 倍 |
| 会话流拖选 | 1000 行内不触发全量重绘 |

### 9.5 回归清单

- 工作区切换、会话恢复、会话列表排序。
- 输入卡发送、命令补全、附件、图片。
- 右栏四个页签（工作台 / 文件 / 终端 / 检查器）开关与宽度。
- 设置页全部终端项写入 / 读回。
- agent 执行记录、`run_terminal`、`terminal_snapshot`、`terminal_history`。
- 通知、bell、壁纸、主题切换。
- 高 DPI、窄窗（<1024）、窗口最大化 / 还原。

---

## 10. 风险与回滚

| 风险 | 影响 | 回滚 |
|---|---|---|
| `net10.0` 迁移引入构建 / 运行时问题 | 全应用 | 单独提交；整支回滚；保留 `net9.0` 分支 |
| Iciclecreek 4.x 行为不符合预期 | 终端不可用 | `COAX_TERMINAL_LEGACY=1`；回到旧面板 |
| 终端性能不如旧实现 | 持续输出卡顿 | 调帧率 / 隐藏页签暂停 / 限制 scrollback；仍不达标则回退 |
| 设置项无映射 | 用户设置不生效 | 可见项逐键对照，做到写即生效；Unicode 三项从界面移除，不留无效开关 |
| PTY attach / 重启竞态 | 输出丢失 / 重复 | spike 覆盖 detach、re-attach、exit；加锁与单读者断言 |
| 会话流选区破坏现有交互 | 文件引用 / 链接点击失效 | 命中优先级单测；`COAX_UI_SELECTION=0` 关闭消息级选区 |
| 骨架与真实布局不一致 | 视觉跳变 | 尺寸常量统一；时间线截图对比 |

---

## 11. 已定决策（Owner，2026-11-27）

下面每条都已写进上文对应章节，实施与验收按此执行，不再逐项征询。体验与成本冲突时选体验更好的一侧；只有 §1.4 不变量与「不可回滚」能否决。

| # | 决策 | 依据（体验优先） | 落点 |
|---|---|---|---|
| 1 | `net10.0` 迁移先独立合并，随后再加终端包 | 迁移出问题可整支回滚，不牵连终端；两件事不再互相阻塞 | §8 P0 |
| 2 | 保留 `TerminalHost` 的 ConPTY，本期不切 `Porta.Pty` | ConPTY 的 VT、resize、Ctrl+C、WSL 行为已在真机验证；换后端只有风险，没有可见收益 | §6.5、P3 |
| 3 | 命令块显示用控件 `VisibleMarks` / `ShellState`；`Osc133Parser` 留作文本源 | marks 直接驱动 gutter 与提示符跳转，界面刷新无延迟；文本源继续供 agent、历史、quick fix | §6.2、§6.7 |
| 4 | Unicode 三项设置从界面移除 | 无效开关比没有开关更伤体验；控件的 wcwidth 覆盖 CJK / emoji，宽度进必测 | §6.6、§9.3 |
| 5 | `COAX_TERMINAL_LEGACY=1` 保留 2 个发布周期 | 终端是高频面，多留一版可回退；开关成本只存在于代码 | §8.1 |
| 6 | 选区包含思考行与工具输出展开区，折叠内容不复制 | 选区应当等于屏幕上看到的文字 | §5.4 |
| 7 | 代码块被完整覆盖时补带语言标识的围栏 | 粘到聊天或文档里可直接渲染，与「复制整条」格式一致 | §5.4、§7.3 |
| 8 | 输入卡首帧即可输入，回车进本地队列，就绪后自动发出 | 禁用态让首屏像卡住；丢用户输入更不可接受 | §4.2、§4.5 |
| 9 | 终端页签预创建，不用 spinner | spinner 是把等待显式化；预创建把等待挪到用户看不见的后台 | §6.8 |
| 10 | 本期只验收 Windows | 跨平台不是当前体验瓶颈；为未验收平台改布局会伤 Windows 体验 | §6.10 |

补充决策（不在原开放项内，按同一原则定）：

| # | 决策 | 依据 |
|---|---|---|
| 11 | 终端搜索、链接、命令块跳转默认全开 | 控件已具备，缺省关闭等于砍功能 |
| 12 | 隐藏页签暂停渲染刷新，切回立即刷新 | 多页签后台不抢 GPU、不掉前台帧 |
| 13 | 终端选区与会话流选区共用 `CoaxSelectionBg` | 两处选区长一样，减少认知负担 |
| 14 | P5 把旧逐行渲染移出主路径、封在 `COAX_TERMINAL_LEGACY` 后；周期结束随 §11-5 一并删除 | 长期双轨会让主题与输入修两遍 |

实施中如要偏离任何一条，先改本文再改代码，避免代码与文档分叉。

---

## 12. 文档收敛与替代关系

### 12.1 已删除（内容已并入本文）

| 文档 | 内容去处 |
|---|---|
| `2026-11-26-coax-progressive-startup-and-transcript-selection.md` | 启动链路与分段耗时证据、会话流渲染现状、方案 A / B、验收口径全部进 §2 / §4 / §5。该文件从未提交 git，删除后无 git 历史；工作副本已备份到 `%TEMP%\coax-doc-backup-8386c9cc\`（临时目录，确认无用后可删） |
| `2026-11-26-coax-terminal-vscode-parity-plan.md` | 渲染 / VT / 搜索 / 选择 / 链接路线由 §6 取代；未完成的 R4–R9 收进 §6.12；流畅度阈值搬进 §6.12。原文可从 git 取回：`git show 5962775:docs/design/2026-11-26-coax-terminal-vscode-parity-plan.md` |

`docs/evidence/2026-11-26-terminal-parity/` 下的证据目录保留：它是旧计划评审的取证记录，其中对旧文档的引用按历史文献处理，不回改。

### 12.2 保留的文档与本文关系

- `2026-11-26-coax-defect-audit-r26.md`：缺陷清单仍然有效；终端相关项在控件替换后按 §9.3 重跑判定。
- `2026-11-20-coax-agent-terminal-visibility.md`：agent 终端可见性设计不变；`terminal_snapshot` 的文本来源从 `VtTerminal` 换到 `XTerm.Terminal.Buffer`，语义与 20 000 字符上限保持。
- `2026-10-20-coax-desktop-round2-plan.md`：保留为历史计划；其 R4「Avalonia 自绘 ConPTY 终端」的路线决策由本文 §6 更新，其余需求已交付。不引 WebView 的约束继续有效。
- `2026-10-20-chat-acp-parity.md`：对照表不变；它对 Round-2 计划 S3 批次 1 的引用仍然有效（该计划作为历史保留）。

---

## 附录 A：终端调研证据

### A.1 Iciclecreek / XTerm.NET / Porta.Pty

- NuGet：`Iciclecreek.Avalonia.Terminal 4.1.4`，MIT，`net10.0`；依赖 `Avalonia 12.0.4`、`Avalonia.Skia 12.0.4`、`Porta.Pty 2.2.4`、`XTerm.NET 3.0.3`、`SkiaSharp.HarfBuzz 3.119.4`、`Unicode.net 2.0.0`、`Wcwidth 4.0.1`。
- 公开 API 由 4.1.4 / 3.0.3 / 2.2.4 的 nuget 包反射核对：`AttachConnection`、`FindInBuffer`、`VisibleMarks`、`ShellState`、`Terminal`、`Selection`、`ThemeOptions`、`TerminalOptions.LineHeight` 等均存在。
- 仓库：`tomlm/Iciclecreek.Avalonia.Terminal`，2026-11-09 仍有提交；`XTerm.NET` README 声明 VT100/ANSI、宽字符 / emoji、Sixel / Kitty、OSC 133 / 8 / 52、Kitty 键盘协议。

### A.2 RoyalTerminal（备选）

- NuGet：`RoyalApps.RoyalTerminal.Avalonia 0.7.2`，MIT，`net10.0`；依赖 Avalonia 12.1.3、SkiaSharp 3.119.4、HarfBuzz、SSH.NET、System.IO.Ports。
- 可选原生包：`RoyalApps.RoyalTerminal.GhosttySharp.Native.Win64` / `OSX` / `Linux64`，提供 `ghostty-vt.dll` / `libghostty-vt.so` / `libghostty-renderer-capi`。
- 适合后续做 SSH / 串口 / capture-replay 或需要 `libghostty-vt` 保真度的场景。

### A.3 `microsoft/terminal` 源码路线

- `TerminalCore/lib/terminalcore-lib.vcxproj` 是静态库；`TerminalControl/HwndTerminal` 提供平铺 C ABI（`CreateTerminal` / `TerminalSendOutput` / `TerminalRegisterWriteCallback` 等），`WpfTerminalControl` 是它的 WPF 宿主。
- 构建要求：Windows 11 SDK 10.0.26100.8249+、VS 2026 18.6+、Desktop C++ 与 WinUI 工作负载；没有现成 NuGet 包。
- 官方工程把 `TermControl` / `SearchBoxControl` 的 XAML 与激活工厂一并编入，运行时可能要求 Windows App SDK；`HwndTerminal` 是 HWND 子窗口，存在 airspace；标题 / 搜索 / 链接 / 右键 / 剪贴板导出需要自行补充。
- 结论：适合 Windows-only、追求 AtlasEngine 渲染保真度的场景；与 Coax 的跨平台目标、无原生依赖目标不一致。

### A.4 PowerShell

- 仓库 `src` 只有 `Microsoft.PowerShell.ConsoleHost`、`System.Management.Automation`、`Microsoft.PowerShell.SDK`、`powershell-win-core` / `powershell-unix` 等，没有 GUI 项目。
- PowerShell 7 的 `pwsh` 是控制台宿主；ISE 仅 5.1 且停止功能开发；官方推荐 VS Code + PowerShell 扩展。
- Coax 不需要嵌入 PowerShell 的 UI；继续把 `pwsh` 作为 PTY 子进程即可。

---

## 13. 2026-11-27 实施记录（选区 / MCP 工具面 / 源代码管理）

### 13.1 会话流选区（P2，实际实现与 §5.4 的差异）

§5.4 原计划给每个 `MarkdownBlock` 叠一个自绘 `SelectionHighlight`，实测不需要：
Avalonia 12.1.4 的 `SelectableTextBlock` 自己就画整块高亮（与参考截图的逐行色带一致），
缺的只有「一次拖拽跨多个块」。因此实现改为两层：

| 层 | 落点 | 职责 |
|---|---|---|
| 叶子块 | `MarkdownBlock` / `CodeText` / `App.axaml` 的正文与思考块换 `SelectableTextBlock`（`Focusable=false`） | 单块拖选、双击选词、三击选段 |
| 流级控制器 | `Controls/TranscriptSelection.cs`，挂到 `TranscriptScroll` 与 worker 会话流 | 把一次拖拽换算成多块区间，统一 Ctrl+C / Ctrl+A / 右键复制·全选、边缘自动滚动 |

- 挂载用 `ConditionalWeakTable`，同一 `ScrollViewer` 重复挂载返回同一实例。
- 指针走 `RoutingStrategies.Tunnel` 并在按下时把指针捕获到 `ScrollViewer`，抢在叶子块自己的选中逻辑之前接管；
  命中统一走 `TextLayout.HitTestPoint`，拖出视口时按块间最近距离夹到首/尾。
- 链接段落（`mdLinkBlock`）整块点击优先；`PointerSelecting` 期间文件引用点击被抑制。
- 叶子样式失效的根因：Avalonia 的类型选择器按具体类型匹配，`TextBlock.mdText` 命中不了
  `SelectableTextBlock`；13 处选择器改成 `:is(TextBlock).X`，基类补 `Foreground` 与抗锯齿。

高亮口径（对齐 ChatACP `next.css`）：正文 `editor.selectionBackground` 80%（保留源色 alpha），
输入框用全局 `::selection` 的 accent 30%；两者都是半透明画刷，落在气泡 / 代码块 / 页面底上各自合成。
本机主题 `editor.selectionBackground = #67769660`，80% 后等效 alpha 0x4D。

取证（`docs/evidence/2026-11-27-p0-p1-p4/round10/selection2/`）：`60-selection.probe.txt` 记录
`blocks=4 applied=True selectedChars=52`；像素比对 `00-main.png` → `60-selection.png`，
选中行底色由 `(34,38,45)` 变为 `(55,62,76)`（+21/+24/+31），参考截图 `(39,42,53) → (60,66,83)`
（+21/+24/+30），相对提亮一致。剪贴板在隐藏取证宿主上 `OpenClipboard` 被占用
（`CLIPBRD_E_CANT_OPEN`），`CopyAsync` 已按失败返回 false；系统剪贴板 round-trip 未在本轮验证。

### 13.2 MCP 工具面对标（chatacp-tools）

| 工具 | ChatACP | Coax 本轮前 | Coax 现在 |
|---|---|---|---|
| `view_image` | ✓ | ✓ | ✓ |
| `browser` | ✓ | ✓ | ✓ |
| `search` | ✓（DeepSeek Search API） | — | ✓ |
| `change_snapshot` | — | ✓（Coax 的 Keep/Undo 台账） | ✓ |
| `terminal_snapshot` | —（无此工具；宿主桥另有 terminal/*） | 仅宿主工具桥 | ✓ MCP 也注入 |
| `terminal_history` / `terminal_selection` / `terminal_last_command` / `terminal_cwd` | — | 仅宿主工具桥 | ✓（按开关过滤） |

- `search` 契约与 `src/acp-module/bridge/search.ts` 对齐：`query`（≤128）、`count`（1–50，默认 10）、
  `needContent`、`oriQuestion`、`localization`；端点 `<base>/v1/tools/search`，Bearer key 取
  `agents.json` 顶层 `search.apiKey`（`baseUrl` / `count` / `needContent` / `localization` / `timeoutMs` 可配）。
- terminal 类是「让 agent 看到用户终端输入输出」的只读工具：与宿主工具桥同一条
  `TerminalSnapshots` 读取链（`tabId` 缺省 = 当前页签，`maxLines` 1–2000，`includeScrollback` 默认 true）。
- 清单与分发同口径：`McpHost.ToolFilter = Surface.ToolEnabled`，未装配的 search、设置里关闭的
  `terminal_snapshot`、未开 shell 集成的 `terminal_history` 不出现在 `tools/list`，调用也拒绝。
- 取证（`round10/mcp/mcp-tools.probe.txt`）：真实 MCP 端点 `tools/list` 返回
  `view_image, browser, change_snapshot, search, terminal_snapshot, terminal_selection, terminal_last_command, terminal_cwd`；
  `terminal_snapshot {}` 返回 `tabId=term-1 / cwd=D:\SDK\COAX / state=running` 与终端文本；
  `terminal_history` 返回 `tool-not-allowed`（shell 集成未启用）；`search` 返回 `search-config`
  （取证 HOME 没有 apiKey，分发已到真实配置读取）。

### 13.3 源代码管理面板

组件调研（NuGet，2026-11-27）：没有成熟的 Avalonia「源代码管理面板」可整体接入 ——
`DiffPlex.Avalonia 0.9.0.1`（740 次下载）、`Banned.CodeDiff.Avalonia 0.1.0`（139）、
`XamlVisualEditor.SourceControl.UI 0.4.0`（237）都过早期；`Novolis.Avalonia.Git 2026.1.6.263`（2729）
与本项目已有的文件树 / 页签 / Diff 视觉不一致。可用的成熟基元是 `DiffPlex 1.9.0`（4990 万次下载，纯算法）、
`LibGit2Sharp 0.32.0`（3580 万次下载）与 `AvaloniaEdit 12.0.0`。
结论：面板结构自建，diff 复用仓库内已有的 `TextDiff` + `HunkRow` + Diff 覆盖层（`AvaloniaEdit` 只读查看器
可作为后续替代，`LibGit2Sharp` 会带 ~30 MB 原生二进制，本轮不动依赖）。

实现：

| 件 | 落点 | 说明 |
|---|---|---|
| 数据源 | `Services/SourceControlService.cs` | `git status --porcelain -z --no-renames` 列 HEAD → 工作树；`before = git show HEAD:path`，`after` 读磁盘；二进制 / >2 MB 给说明行，最多 120 条 |
| 视图模型 | `ViewModels/SourceControlViewModel.cs` | 每工作区一份；`RefreshAsync` 在线程池跑 git，代次号丢弃过期结果 |
| 页面 | `Views/SourceControlPanel.axaml` | 分支 + 计数 + 刷新；行 = 状态字母（U/A 绿、D 红、M 琥珀）+ 文件名 + 相对目录 + ±行数 |
| 页签 | `DetailsTabKind.SourceControl = 5` | 入口页与 `+ ▾` 面板新增一颗按钮；页签条位置在「文件」之后 |
| Diff 复用 | `MainWindowViewModel.DiffFiles` | 从本页打开时左栏切到 git 变更集，hunk 的接受/还原按钮隐藏（git 条目没有可写的基线） |

取证（`round10/scm2/`）：`61-scm.probe.txt` 记录 `branch=main summary=94 个变更 rows=94`，
前 10 行含 `M M +2 -2 ./README.md`；点第一行后 `title=README.md +2 -2 diffLines=15 hunks=1 hunkActions=False`。
`61-scm.png` / `62-scm-diff.png` 为面板与 Diff 覆盖层截图。

