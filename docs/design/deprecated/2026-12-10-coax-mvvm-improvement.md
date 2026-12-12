# 2026-12-10 COAX MVVM 现状与改进方案

> 状态：废弃（已由 `done/2026-12-10-coax-refactor-plan.md` 合并取代，2026-12-10；正文作为证据底稿保留）。
> 结论：COAX 是「MVVM 骨架 + 越界实现」。View / ViewModel / Model 三分成立，但 ViewModel 直接依赖 Avalonia 类型与窗口级服务、无依赖注入、无 ViewLocator、窗口 VM 是 15,272 行的上帝对象，因此**不满足严格 MVVM**，需要按下文分阶段改进。
> 测量对象：`D:\SDK\COAX`（Avalonia 12.1.4、`CommunityToolkit.Mvvm` 8.4.2、.NET 10、NativeAOT），2026-12-10。行号与计数取自当前工作区（2026-12-10 工作树与 HEAD `00a5e40` 一致）；规模按总行数计，括号内为非空行数（`MainWindowViewModel.cs` 15,272 / 13,582、`MainWindow.axaml.cs` 13,061 / 12,321、`MainWindow.axaml` 4,160 / 3,941）。

## 0. 结论摘要

| 判据 | 结论 | 本轮证据 |
|---|---|---|
| View 只通过绑定读取 VM | 基本成立，部分越界 | `x:DataType` 覆盖 12/16 个 axaml（余 4 个是 `Themes/` 资源字典）；code-behind 仍有 174 处 `FindControl<` 与 46 处 `FindNamed` |
| VM 不引用 View / UI 框架 | 不成立 | `ViewModels/` 内 51 处 `Dispatcher.`、32 处 `Avalonia.`、106 处 `Clipboard|MessageBox|TopLevel|Window` |
| VM 可直接单测 | 不成立 | 无桌面端测试工程；VM 内 `new AutomationService` / `new ReviewLoopService` / `new OrchestratorService` |
| 模型服务由 DI 提供 | 不成立 | `ServiceCollection` / `IServiceProvider` / `AddSingleton` 均为 0 处 |
| VM 组合而非单体型 | 不成立 | `ViewModels/MainWindowViewModel.cs` 15,272 行，同文件 7 个类（6 个 partial）；主类从第 388 行起 |
| 视图逻辑与视图分离 | 部分成立 | `Views/MainWindow.axaml.cs` 13,061 行，含自绘标题栏拖动、滚动锚定、flyout 定位、21 个 `DispatcherTimer` |

已完成的部分：`CommunityToolkit.Mvvm` 源生成器已被大量使用（`[ObservableProperty]` 426 处、`[RelayCommand` 297 处）；`WorkspaceState` 已是按工作区的服务容器与面板 VM 工厂；`SessionController` 已把创建 / 加载 / 发送三段编排从窗口中抽出。

## 1. 判据

按 Avalonia 官方 MVVM 文档的表述，严格 MVVM 至少有两条硬约束：

1. 「the view model has no reference to the view or to Avalonia types, so it can be unit tested like any other code」——VM 不引用 View，也不引用 UI 框架类型。
2. 「Use dependency injection to provide model services to your view models rather than creating tight couplings」——模型服务通过 DI 注入，VM 不自行构造有状态服务。

结合 COAX 现状，本文用 6 条判据（C1–C6）：

- **C1** View 通过声明式绑定消费 VM，code-behind 不承担业务逻辑。
- **C2** VM 不引用 Avalonia / 窗口 / 剪贴板 / 对话框类型。
- **C3** VM 可在无 UI 进程内构造并断言。
- **C4** 模型服务（存储、Git、终端、自动化、Grok 宿主）由组合根注入。
- **C5** 一个 View 对应一个 VM，父 VM 组合子 VM；单文件不承载跨域状态。
- **C6** 跨 VM 通信走消息或共享服务，不靠父 VM 直接互调。

## 2. 逐条证据

### 2.1 View 层（C1）

- `Views/` 下 11 个 `*.axaml.cs`，合计 15,326 行；`MainWindow.axaml.cs` 单文件 13,061 行。
- code-behind 内 174 处 `FindControl<...>`、46 处 `FindNamed(...)`：控件查找与状态写入混在窗口类里。
- 21 个 `DispatcherTimer` 分布在 code-behind，承担滚动、布局、探针等节拍。
- `MainWindow.axaml` 4,160 行；`x:DataType` 已覆盖 12/16 个 axaml，编译绑定基础具备。
- 正向证据：布局列宽已收敛到 `ApplyLayoutColumns` 单点写入，`GridSplitter` 与 `DetailsFrame` 的几何计算有统一入口。

### 2.2 ViewModel 层（C2 / C5）

- `ViewModels/` 共 24 个 `.cs` 文件；`MainWindowViewModel` 主类从 `MainWindowViewModel.cs:388` 开始，文件到 15,272 行结束。
- 同文件还定义 `InsChannelRow`(47)、`MentionHit`(104)、`WorkspaceRow`(167)、`ImageAttachment`(278)、`CommandItem`(370)、`QueuedMessage`(15223)：行模型与窗口 VM 混放。
- `ViewModels/` 内 51 处 `Dispatcher.`（UI 线程调度）、32 处 `Avalonia.`（控件 / 几何 / 媒体类型）、106 处 `Clipboard|MessageBox|TopLevel|Window`（宿主交互）。
- `MainWindowViewModel` 实现 `ISessionControllerHost`（接口定义在 `SessionController.cs:891`），窗口 VM 承担会话控制器回调面。

### 2.3 模型与服务层（C4）

- `ServiceCollection` 0 处、`IServiceProvider` 0 处、`AddSingleton` 0 处、`ViewLocator` 0 处。
- VM 直接构造服务：`MainWindowViewModel.cs:1368` `new AutomationService(...)`、`:1878` `new ReviewLoopService(...)`、`:7973` `new OrchestratorService(...)`；`DispatcherTimer` 亦在 VM 内直接 `new`。
- `WorkspaceState.cs`（239 行）已声明 `required AutomationService Automation`、`required VpnService Vpn` 与 `AutomationPanelFactory` 等工厂，具备「按工作区注入 + 懒构造」的中间层形态，但实例仍由窗口 VM 手工拼装。
- `SessionController.cs`（1,087 行）已拆出 `ResetDiag` / `WaitForUserTurnAsync` / `ReplayTranscriptAsync` / `LoadAsync` / `SendAsync` / `Enqueue` / `DrainAsync` / `FinishReplay` / `DrainQueueAsync`，是编排层可继续下沉的起点。

### 2.4 测试与工程化（C3）

- 解决方案内 `.csproj`：`Coax.Acp`、`Coax.AcpHost`、`Coax.Desktop`、`Coax.MockAgent`、`Coax.Spike`、`server/ChatACP.WorkerServer.Core`、`server/ChatACP.WorkerServer.Tests`。
- 桌面端没有 xUnit / NUnit 测试工程；`Coax.Spike` 是场景运行器，`scripts/agent/probe.ps1` 是 UI 探针，两者都不能替代 VM 单测。
- `build.ps1 -Tests` 当前只覆盖 server 工程。

### 2.5 已有良好接缝

- `[ObservableProperty]` 426 处、`[RelayCommand` 297 处：INPC 与命令基础设施成熟，拆分时不需要更换 MVVM 库。
- `SessionRuntime.cs`（1,025 行）持有会话执行态，`SessionController` 持有编排，二者已与窗口解耦一部分。
- `Services/` 下 `WorkerPool`、`UiWorkScheduler`、`MemoryGuard`、`SourceControlService` 等已按服务形态存在，适合直接注册进容器。
- `Themes/CoaxControls.axaml` + `Services/CoaxPalette.cs` 已把视觉 token 收口，拆分不涉及样式重写。

## 3. MVVM 变体调研

| 方案 | 形态 | 适配 COAX 的程度 | 结论 |
|---|---|---|---|
| CommunityToolkit.Mvvm（经典 MVVM） | `ObservableObject` + 源生成属性 / 命令，XAML 普通绑定 | 已在使用，改动是「补 DI、补组合、去 UI 依赖」 | **采用** |
| ReactiveUI | `ReactiveObject`、`WhenAnyValue`、`ReactiveCommand`、`Avalonia.ReactiveUI` 集成 | 适合派生状态与流式搜索；COAX 的流式会话已有自己的队列与节拍，切过去会重写大量绑定 | 不采用；局部可用 `IObservable` 思路 |
| Avalonia.FuncUI / Elmish（MVU） | F# / DSL 函数式 UI，`init`–`update`–`view`，消息驱动 | 需要更换视图层写法，与现有 4,160 行 AXAML 不兼容 | 不采用 |
| MVP / MVU（非 Elm） | Presenter 或单一状态树 + reducer | 与 COAX 的 observable 属性风格冲突，迁移成本高于收益 | 不采用 |
| Redux 式单向数据流（Orca 的 zustand slice） | 单一 store + 细粒度 selector | 概念可借鉴到「子 VM 树 + 消息」，但不引入 JS 式 store | 借鉴结构，不照搬 |

选型理由：COAX 已深度使用 `CommunityToolkit.Mvvm` 源生成器，NativeAOT 友好；缺的是**边界**而不是框架。切换 ReactiveUI / FuncUI 会同时改动视图与 VM，风险远大于收益。

## 4. 目标架构

### 4.1 组合根与 DI

- 在 `App.axaml.cs` 建 `ServiceCollection`，显式注册（不使用程序集扫描，保证 NativeAOT 裁剪安全）：
  - 基础设施：`IUiDispatcher`、`IClipboardService`、`IDialogService`、`IWindowService`、`ILayoutStore`、`IWorkspaceRegistry`。
  - 领域服务：`IWorkspaceHostFactory`、`ISessionControllerFactory`、`ISourceControlService`、`IAutomationService`、`IOrchestratorService`、`IMcpToolSurface`。
  - VM：`MainWindowViewModel` 与子 VM 以工厂 / `AddTransient` 注册；按工作区创建的实例走 `WorkspaceState` 工厂。
- `ViewLocator : IDataTemplate` 按 VM 类型解析 View；`MainWindow` 只负责窗口级行为（拖动、最大化、托盘）。
- 新写的 axaml 必须带 `x:DataType`（编译绑定），旧文件逐步补齐。

### 4.2 VM 树（目标形态）

| 子 VM | 职责 | 主要迁出内容 |
|---|---|---|
| `SidebarViewModel` | 工作区列表、会话列表、排序、未读 | `WorkspaceRow`、`SessionRow` 相关属性与命令 |
| `SessionStreamViewModel` | 会话流行集合、折叠预算、滚动锚点数据 | `Rows`、`TranscriptRow`、折叠 / 「显示更早」状态 |
| `ComposerViewModel` | 输入、附件、上下文统计、排队消息 | `QueuedMessage`、`_queuedComposerTexts`、发送命令 |
| `DetailsTabsViewModel` | 右栏页签集合、每页签 VM 工厂 | `WorkbenchTab`、`DetailsTabStrip` 绑定面 |
| `SourceControlPanelViewModel` | 已有 `SourceControlViewModel`，补 push / PR 动作 | 保持独立 |
| `InspectorViewModel` | 文件、符号、记忆、MCP 工具面 | `McpToolSurface` 的展示层 |
| `WorkbenchViewModel` | 终端页签与 agent 运行页 | `TerminalViewModel`、`AgentTerminals` 的窗口侧状态 |

`MainWindowViewModel` 收缩为**壳**：持有上述子 VM、当前工作区、窗口级命令，行数目标 < 3,000（现状 15,272）。

### 4.3 服务边界

- `Dispatcher.*` → `IUiDispatcher.Post/InvokeAsync` 接口；生产实现包 `Dispatcher.UIThread`，测试实现同步执行。
- `Clipboard` / `MessageBox` / `TopLevel` / `Window` → `IClipboardService` / `IDialogService` / `IWindowService`；VM 只发意图，不拿 `TopLevel`。
- `DispatcherTimer` 节拍统一由 `IUiScheduler` 提供，便于在测试里手动推进。
- `ISessionControllerHost` 从窗口 VM 移到 `SessionHostAdapter`（服务层），VM 仅订阅状态。

### 4.4 跨 VM 通信

- 使用 `CommunityToolkit.Mvvm.Messaging.WeakReferenceMessenger`：
  - `WorkspaceChangedMessage`、`SessionActivatedMessage`、`AttentionChangedMessage`、`LayoutChangedMessage`。
- 禁止子 VM 互相持有引用；父 VM 只做组合与生命周期管理。

### 4.5 视图行为抽取

- 滚动锚定（`HookWorkerTranscript` / `OnTranscriptScrollChanged` / `OnTranscriptScrollIntent`）→ `Behaviors/TranscriptScrollBehavior` 或自绘面板内聚。
- 自绘标题栏拖动（`OnHeaderPointerPressed` / `OnHeaderDoubleTapped`）→ `Behaviors/WindowDragBehavior`。
- flyout 定位（`PlaceFlyout` / `PlaceFlyoutBeside`）→ `Controls/FlyoutHost` 内部计算。
- 目标：`MainWindow.axaml.cs` 从 13,061 行降到 < 3,000，code-behind 只保留窗口生命周期与数据模板。

## 5. 分阶段迁移

| 阶段 | 动作 | 涉及文件 | 验收 | 风险 |
|---|---|---|---|---|
| M0 基线 | 建 `desktop/Coax.Desktop.Tests`（xUnit）；导出当前 `probe.ps1` 全量基线；列出 `ViewModels/` 全部 Avalonia 依赖清单 | 新 csproj、`build.ps1`、`scripts/agent/probe.ps1` | `build.ps1 -Tests` 跑通空测试工程；基线 JSON 入库 | 低 |
| M1 服务边界 | 引入 `IUiDispatcher` / `IClipboardService` / `IDialogService` / `IWindowService` / `IUiScheduler`；机械替换 51 + 106 处调用 | `ViewModels/*`、新 `Services/Ui/*` | 行为零变化：Mock 截图与布局树与 M0 一致；新增服务单测 | 中：替换量大，需按文件分批 |
| M2 组合根 | `App.axaml.cs` 建容器；`ViewLocator`；VM 构造函数注入；去掉 VM 内 `new AutomationService` 等 | `App.axaml.cs`、`MainWindowViewModel.cs`、`WorkspaceState.cs` | DI 图可打印；AOT 发布 0 warning；无服务重复实例 | 高：AOT 裁剪与生命周期 |
| M3 子 VM 拆分 | 按 `Sidebar → DetailsTabs → Composer → SessionStream → Inspector → Workbench` 顺序拆；每步保留转发属性以缩小 diff | `MainWindowViewModel.cs`、新 `ViewModels/*ViewModel.cs` | 每步 `probe.ps1` 快档全绿；子 VM 有单测；父 VM 行数单调下降 | 高：绑定路径需同步改 axaml |
| M4 单测补齐 | 覆盖行模型、折叠预算、排序、上下文统计、排队消息等纯逻辑 | `Coax.Desktop.Tests` | 新增用例 ≥ 80 条且稳定 | 低 |
| M5 视图行为 | 抽取滚动锚定、标题栏拖动、flyout 定位、列宽应用 | `Views/MainWindow.axaml.cs`、`Controls/`、`Behaviors/` | code-behind 行数与 `FindControl` 计数下降；交互探针全绿 | 中：滚动锚定有过三轮回归史 |
| M6 收口 | 父 VM 与 code-behind 达到行数目标；删除转发属性；文档与索引更新 | 全量 | `probe.ps1 -Full`、`Coax.Spike` 契约点、`-Live` 目视 | 中 |

阶段规则：

- 每个阶段独立可合并、可回滚；禁止一次性重写。
- M1 / M2 要求「行为零变化」，用同一场景的布局树与截图做前后对照。
- M3 每拆一个子 VM 就同步改绑定并跑探针，不积压到最后。
- M0 开始时按 `AGENT.md` §0 的确认门禁，先向用户确认编译 / 测试 / 测试代码三项。

## 6. 验收与回归

- 每阶段：`pwsh -File build.ps1 -Dev -Fast` 退出码 0；相关 `probe.ps1 shot <场景>` 全绿。
- 收尾：`probe.ps1 -Full` 一次全量；`Coax.Spike` 只跑契约点（`fold` / `pressure` / `vm` / `archive`）。
- AOT：`build.ps1` 发布链路必须保持 0 warning，重点检查 DI 注册、`ViewLocator` 的反射 / 模板解析、消息类型裁剪。
- 单测：`build.ps1 -Tests` 覆盖新增 `Coax.Desktop.Tests`；CI 同步。
- 视觉：M1 / M2 用改动前后同场景截图与布局树对照；M3 起用交互探针。
- 不以「编译通过」代替验收；VM 无 Avalonia 引用这一条用 `grep` 计数在每阶段结束时复核（目标：`ViewModels/` 内 `Avalonia.` 与 `Dispatcher.` 均为 0）。

## 7. 风险、回滚与非目标

**风险**

- NativeAOT 与 DI：避免程序集扫描与开放泛型注册；优先显式工厂。`ViewLocator` 用源生成或显式映射表，避免 `Activator.CreateInstance` 被裁剪。`desktop/Directory.Build.props` 已设 `TrimMode=full`、`JsonSerializerIsReflectionEnabledByDefault=false` 与 `EnableTrimAnalyzer` / `EnableAotAnalyzer`，新增注册必须过 AOT 分析器。
- 绑定路径漂移：拆 VM 时绑定字符串失效是静默失败；每步必须回读实际属性值，不能只看编译通过。
- 滚动锚定回归：该区域已有三轮修复记录（`done/2026-12-10-transcript-scroll-up-pullback-r2/r3.md`），M5 抽取前先补探针断言。
- 生命周期：`WorkspaceState` 的懒构造与 DI 单例可能冲突；按工作区实例必须走工厂，不能注册为单例。

**回滚**

- 按阶段提交，M1–M2 为行为零变化提交，可单独 `git revert`。
- 子 VM 拆分保留一段时间的转发属性，出问题时可把绑定切回父 VM。

**非目标**

- 不更换 `CommunityToolkit.Mvvm`、不引入 ReactiveUI / FuncUI。
- 不重写 AXAML 视觉层，不调整主题 token。
- 不改 ACP 与 Grok 的连接方式；`SessionController` 的编排语义保持不变，只迁移宿主接口。
- 不追求教科书式「零 code-behind」；窗口级行为（拖动、托盘、DPI）留在 View 层。
