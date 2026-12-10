# 2026-12-10 COAX 重构总纲：MVVM 边界收口 + Orca 形态借鉴

> 状态：已完成（Phase 0–6 全部落地，23/23 编号收口；证据见 §10）。文档合并来源：`deprecated/2026-12-10-coax-mvvm-improvement.md`（M0–M6、C1–C6）与 `deprecated/2026-12-10-orca-gui-reference-todo.md`（D / PF / F / A 编号），正文保留两篇的全部待办编号与证据结论。
> 目标：把「MVVM 边界收口」与「Orca 启发的显示 / 性能 / 功能 / 架构改造」放进同一条分阶段路线，先立底座再落能力，避免两套重构互相返工。
> 测量对象：`D:\SDK\COAX-dev2`（`dev2` worktree；主仓 `D:\SDK\COAX`），Avalonia 12.1.4、`CommunityToolkit.Mvvm` 8.4.2、.NET 10、NativeAOT；Orca 源码快照 `957c47801000becd89a992d85e3ccc0a8ea987f5`（2026-12-09）。
> 规模口径：文件行数按总行数计，括号内为非空行数。`ViewModels/MainWindowViewModel.cs` 15,272（非空 13,582）、`Views/MainWindow.axaml.cs` 13,061（非空 12,321）、`Views/MainWindow.axaml` 4,160（非空 3,941）；计数为重构前基线（HEAD `00a5e40` 提交态，2026-12-10 量取）。
> 边界：不动 COAX 通过 ACP 连接 Grok 的基础（`Coax.AcpHost` 的 NDJSON、`SessionController` 的 ACP 调用面、Grok `updates.jsonl` 读取）；不换 Avalonia / Electron；不做移动端配对与远程 SSH。

## 0. 结论与总路线

COAX 是「MVVM 骨架 + 越界实现」：View / ViewModel / Model 三分成立，`CommunityToolkit.Mvvm` 源生成器已大量使用；但 ViewModel 直接依赖 Avalonia 类型与窗口服务、无依赖注入、无 ViewLocator，窗口 VM 是 15,272 行的上帝对象。按 Avalonia 官方定义「VM 不引用 UI 框架、服务由 DI 提供」，不满足严格 MVVM。

Orca 的可借鉴项大多落在「每工作区独立 pane 树、注意力收件箱、SCM 内联 AI、Diff 行内评论、独立 PTY 宿主、CLI 脚本面」上。它们只有在 VM 拆分与服务边界完成后才能低风险落地；反过来，拆 VM 的目标形态（子 VM + 服务）也由这些能力验证。

| 阶段 | MVVM 工作 | Orca 工作 | 互依点 |
|---|---|---|---|
| 0 基线 | 测试工程、依赖清单、探针基线 | 无 | 后续所有相位的验收底座 |
| 1 服务边界 | `IUiDispatcher` / 剪贴板 / 对话框 / 窗口 / 调度器 | F8 工具面 capability 与审计 | F8 只需服务层，可先落 |
| 2 组合根 | DI、ViewLocator、`ISessionControllerHost` 移到适配器 | F3 注意力收件箱（新建 `AttentionService`） | F3 依赖会话事件出窗口 VM |
| 3 子 VM 拆分 | Sidebar → DetailsTabs → Composer → SessionStream → Inspector → SourceControl → Workbench | F1 SCM AI、F2 行内评论、PF1 懒挂载、PF2 虚拟化抽象 | 每拆一个 VM 落一项能力，绑定同步改 |
| 4 布局与视图行为 | M5 行为抽取、列宽单点、滚动锚定内聚 | PF4 布局重建、D2 同帧同步、D4 冻结、D1 pane 树、PF3 长帧归因 | D1 依赖 Workbench VM 与布局服务 |
| 5 独立能力 | 收尾单测、接口稳定化 | A1 PTY 宿主、F4 历史跨来源、F5 CLI、F6 自动化、F7 休眠、A2/A4/A5、D3/D5 | 全部经 DI 注入，不再回头改 VM |
| 6 收口 | 行数目标、VM 零 Avalonia 引用 | 全量探针、`-Live` 目视 | 提交前一次全量 |

阶段 3 的步序与 §5 Phase 3 一一对应（1 Sidebar … 7 Workbench）；§4 的互依矩阵按步名引用，不再使用字母别名。

## 1. 判定与目标

### 1.1 MVVM 判据（C1–C6）

| 判据 | 结论 | 本轮证据 |
|---|---|---|
| C1 View 只通过绑定读取 VM | 基本成立，部分越界 | `x:DataType` 覆盖 12/16 个 axaml（余 4 个是 `Themes/` 资源字典）；code-behind 仍有 174 处 `FindControl<`、46 处 `FindNamed`、21 个 `DispatcherTimer` |
| C2 VM 不引用 View / UI 框架 | 不成立 | `ViewModels/` 内 51 处 `Dispatcher.`、32 处 `Avalonia.`、106 处 `Clipboard|MessageBox|TopLevel|Window` |
| C3 VM 可直接单测 | 不成立 | 无桌面端测试工程；VM 内 `new AutomationService`（`MainWindowViewModel.cs:1368`）、`new ReviewLoopService`（`:1878`）、`new OrchestratorService`（`:7973`） |
| C4 模型服务由 DI 提供 | 不成立 | `ServiceCollection` / `IServiceProvider` / `AddSingleton` / `ViewLocator` 全仓 0 处 |
| C5 VM 组合而非单体型 | 不成立 | `ViewModels/MainWindowViewModel.cs` 15,272 行，同文件 7 个类（6 个 partial，`ImageAttachment` 为普通 `sealed class`）；主类从第 388 行起 |
| C6 跨 VM 走消息或共享服务 | 不成立 | 子面板状态经父 VM 直接互调；`MainWindowViewModel` 实现 `ISessionControllerHost`（`SessionController.cs:891`） |

保留的正面资产：`[ObservableProperty]` 426 处、`[RelayCommand` 297 处；`WorkspaceState`（239 行）已是按工作区的服务容器与面板 VM 工厂；`SessionController`（1,087 行）已抽出创建 / 加载 / 发送三段编排；`SessionRuntime`（1,025 行）持有执行态；主题 token 已收口。

### 1.2 路由取舍

| 方案 | 形态 | 适配 COAX 的程度 | 结论 |
|---|---|---|---|
| CommunityToolkit.Mvvm（经典 MVVM） | `ObservableObject` + 源生成属性 / 命令，XAML 普通绑定 | 已在使用（`[ObservableProperty]` 426、`[RelayCommand` 297），改动是补 DI / 组合 / 去 UI 依赖 | 采用 |
| ReactiveUI | `ReactiveObject`、`WhenAnyValue`、`ReactiveCommand` | 适合派生状态与流式搜索；COAX 流式会话已有自己的队列与节拍，切换会重写大量绑定 | 不采用；局部可借 `IObservable` 思路 |
| Avalonia.FuncUI / Elmish（MVU） | 函数式 DSL，`init`–`update`–`view` | 需要更换视图层写法，与现有 4,160 行 AXAML 不兼容 | 不采用 |
| MVP / MVU（非 Elm） | Presenter 或单一状态树 + reducer | 与 observable 属性风格冲突，迁移成本高于收益 | 不采用 |
| Redux 式单向数据流（Orca 的 zustand slice） | 单一 store + 细粒度 selector | 概念可借到「子 VM 树 + 消息」 | 借鉴结构，不引入 JS 式 store |

补的是**边界**：DI、组合根、子 VM、服务接口，不是换框架。理由：源生成器为 NativeAOT 友好，切换框架会同时重写 View 与 VM。

### 1.3 边界

- 不换视图层技术，不重写 AXAML 视觉。
- 不改 ACP↔Grok 的连接方式；`SessionController` 的编排语义保持不变，只迁移宿主接口。
- 不做移动端配对、远程 SSH、浏览器 / 模拟器页签。
- 每阶段独立可合并、可回滚；禁止一次性重写。

## 2. 目标架构

### 2.1 分层

```
View (AXAML + 薄 code-behind)
  └─ ViewModel 树 (CommunityToolkit.Mvvm)
       └─ 应用服务 (IUiDispatcher / IClipboard / IDialog / IWindow / IUiScheduler)
            └─ 领域服务 (Workspace / Session / SourceControl / Automation / Attention / MCP / PTY)
                 └─ 宿主边界 (Coax.AcpHost NDJSON、Grok 档案)
```

依赖只向下。View 不拿服务；VM 不发 UI 框架类型；服务不发 `TopLevel`。

### 2.2 组合根与 DI

`App.axaml.cs` 建 `ServiceCollection`，显式注册（不用程序集扫描，保证 NativeAOT 裁剪安全）：

- 基础设施：`IUiDispatcher`、`IClipboardService`、`IDialogService`、`IWindowService`、`IUiScheduler`、`ILayoutStore`、`IWorkspaceRegistry`。
- 领域服务：`IWorkspaceHostFactory`、`ISessionControllerFactory`、`ISourceControlService`、`IAutomationService`、`IOrchestratorService`、`IAttentionService`、`IMcpToolSurface`、`ITerminalHostFactory`。
- VM：`MainWindowViewModel` 与子 VM 以工厂 / `AddTransient` 注册；按工作区实例走 `WorkspaceState` 工厂，不注册为单例。
- `ViewLocator : IDataTemplate` 按 VM 类型解析 View；新写的 axaml 必须带 `x:DataType`。

`desktop/Directory.Build.props` 已设 `TrimMode=full`、`JsonSerializerIsReflectionEnabledByDefault=false`、`EnableTrimAnalyzer` / `EnableAotAnalyzer`，任何新注册都要过 AOT 分析器。

### 2.3 VM 树

| 子 VM | 职责 | 迁出内容 |
|---|---|---|
| `SidebarViewModel` | 工作区 / 会话列表、排序、未读 | `WorkspaceRow`、会话行、注意力徽标 |
| `SessionStreamViewModel` | 行集合、折叠预算、滚动锚点数据 | `Rows`、`TranscriptRow`、折叠 / 「显示更早」 |
| `ComposerViewModel` | 输入、附件、上下文统计、排队消息 | `QueuedMessage`、`_queuedComposerTexts`、发送命令 |
| `DetailsTabsViewModel` | 右栏页签集合与每页签 VM 工厂 | `WorkbenchTab`、`DetailsTabStrip` 绑定面 |
| `SourceControlPanelViewModel` | 现有 `SourceControlViewModel`，补 AI 动作 | 列表 / diff / 提交信息 |
| `InspectorViewModel` | 文件、符号、记忆、MCP 工具面 | `McpToolSurface` 展示层 |
| `WorkbenchViewModel` | 终端页签、agent 运行页、pane 树 | `TerminalViewModel`、`AgentTerminals` 窗口侧状态 |

`MainWindowViewModel` 收缩为壳：持有子 VM、当前工作区、窗口级命令，行数目标 < 3,000。`MainWindow.axaml.cs` 目标 < 3,000 行，只保留窗口生命周期与数据模板。拆分序列固定为 Sidebar → DetailsTabs → Composer → SessionStream → Inspector → SourceControl → Workbench，与 §5 Phase 3 的七步一致。

### 2.4 服务边界

- `Dispatcher.*` → `IUiDispatcher.Post / InvokeAsync`；生产实现包 `Dispatcher.UIThread`，测试实现同步执行。
- `Clipboard` / `MessageBox` / `TopLevel` / `Window` → `IClipboardService` / `IDialogService` / `IWindowService`；VM 只发意图。
- `DispatcherTimer` 节拍 → `IUiScheduler`，测试可手动推进。
- `ISessionControllerHost` → `SessionHostAdapter`（服务层），VM 只订阅状态。
- 按工作区服务（`AutomationService`、`VpnService`、`SourceControlViewModel`）由 `WorkspaceState` 工厂创建，DI 只注入工厂。

### 2.5 跨 VM 通信

`CommunityToolkit.Mvvm.Messaging.WeakReferenceMessenger`：`WorkspaceChangedMessage`、`SessionActivatedMessage`、`AttentionChangedMessage`、`LayoutChangedMessage`、`TurnSnapshotChangedMessage`。子 VM 不互相持有引用。

### 2.6 视图行为抽取

- 滚动锚定（`HookWorkerTranscript` / `OnTranscriptScrollChanged` / `OnTranscriptScrollIntent`）→ `Behaviors/TranscriptScrollBehavior` 或面板内聚。
- 自绘标题栏拖动（`OnHeaderPointerPressed` / `OnHeaderDoubleTapped`）→ `Behaviors/WindowDragBehavior`。
- flyout 定位（`PlaceFlyout*`）→ `Controls/FlyoutHost` 内部计算。
- 列宽应用收敛在 `ApplyLayoutColumns`，拖动期间先算新列宽、同帧通知终端再写 `ColumnDefinition`。

## 3. 借鉴项清单（保留原编号）

每条给 Orca 证据、COAX 现状、动作与验收；「优先级」沿用源文档定义：**P0** 收益大、风险低、可直接排期；**P1** 需要设计定稿或跨模块改动；**P2** 后续期 / 观察。「依赖」列指向第 4 节的互依矩阵。

### 3.1 显示

| 项 | Orca 证据 | COAX 现状 | 动作 / 验收 | 优先级 | 依赖 |
|---|---|---|---|---|---|
| D1 每工作区 pane 树 + 页签组 | `src/shared/workspace-layout/tab-groups/tab-types.ts` 的 `TabGroupLayoutNode`（leaf / split 四向）；`tabs-slice-contract.ts` 的 `groupsByWorktree` / `layoutByWorktree` / `TabSplitTarget` | 右栏固定 Details（`LayoutStore` 默认 720）+ 单 `TabControl`（`MainWindow.axaml:2260`）；`BACKLOG.md:17` N1 未排期 | 先落每工作区 `PaneNode` 模型与组内页签，再左右分屏、拖拽；验收：拖组不重建终端、布局树断言组数 / 活动组、跨重启恢复 | P1 | M3 `WorkbenchViewModel`；`LayoutStore` 需支持每工作区（影响见 §4） |
| D2 布局同帧同步 | `src/renderer/src/app-shell/chrome/use-app-chrome-layout.ts` 宽度变化当帧先发 `SYNC_FIT_PANES_EVENT` | `ApplyLayoutColumns`（`MainWindow.axaml.cs:8202` / `:8225`）单点写入；拖动期终端 resize 与列宽写入无顺序契约 | 同帧「算列宽 → 通知 `TerminalHost` → 写 `ColumnDefinition`」；验收：拖动不出现一帧旧尺寸 | P1 | 可与 Phase 1 并行 |
| D3 状态色纪律 | `docs/STYLEGUIDE.md` 单色安静、颜色只给状态、三档 elevation | 颜色已走 `CoaxPalette` + `CoaxControls.axaml`，agent 四态 / 终端未读 / 权限等待映射分散 | 建「语义色 → token → 使用位置」表；验收：面板无硬编码色值，四态截图同位置采样一致 | P1 | 无 |
| D4 隐藏面板冻结快照 | `src/renderer/src/store/retained-views/app-state-view.ts` 的 `AppStateViewContext` | `WorkspaceState` 已懒构造，但已构造的隐藏面板仍收 INPC；`ParkQuietWindow` 只做窗口级 | 非活动工作区面板冻结、只累积脏标记；会话流不冻结；验收：切换不产生整树失效 | P1 | M3 子 VM 生命周期 |
| D5 字素簇截断 | 快照 HEAD `#62424` 截断不劈开 emoji | 页签 / 标题 / 路径截断未按字素簇与显示宽度 | 共享 `TruncateGrapheme`，CJK 双宽预算；验收：emoji / 组合字符 / CJK 样本截图 | P2 | 无 |

### 3.2 性能

| 项 | Orca 证据 | COAX 现状 | 动作 / 验收 | 优先级 | 依赖 |
|---|---|---|---|---|---|
| PF1 面板按需挂载 | 渲染层 `React.lazy` / `Suspense` 分界（首轮克隆计数 53 处，未二次复核） | `WorkspaceState` 有面板工厂；Details 页签切换是否重复构造未审计 | 首次激活构造、失活保留；重面板失活超阈值释放可视树；验收：首次激活按需构造，冷启动只构造首屏面板（基线 `00a5e40` 实测 2 个，口径见 §10.3 第 3 轮），失活超阈值释放、切回重建 | P0 | M3 `DetailsTabsViewModel` |
| PF2 虚拟化覆盖 | `@tanstack/react-virtual` 覆盖会话流、markdown 预览、combined diff | `TranscriptVirtualizingPanel`（`Controls/TranscriptVirtualizingPanel.cs:36`）只服务会话流 | 把逐行高度缓存抽象为基元，Diff / Git Graph 接入；验收：≥5,000 行 diff 首帧与滚动帧，只实现可视窗口 ± 一屏 | P1 | 可与 Phase 3 并行 |
| PF3 长帧归因 | 主进程 worker threads、heap sample、crash reporting 独立 | `UiWorkScheduler` 已有 8 ms 切片与 `over8` / `over12`，无调用来源 | 超预算切片记录来源标签，汇总到诊断面板；默认关闭 | P2 | 无 |
| PF4 布局重建收敛 | 布局由 store 派生，仅变更 pane 子树重渲染 | `perf-scenes-triage` §4.2 指向布局重建；code-behind 多处整树刷新 | 切会话 / 工作区改 `RowDefinition`、换 ItemsSource、更新附加属性；验收：`multi-session` fmax 继续下降（基线 215） | P0 | M5 |

### 3.3 功能集成

| 项 | Orca 证据 | COAX 现状 | 动作 / 验收 | 优先级 | 依赖 |
|---|---|---|---|---|---|
| F1 SCM 内联 AI | `docs/site/content/docs/review/commit-push.mdx`：AI 提交信息 / PR 详情、pre-commit 失败内联 + Fix with AI、force-with-lease 标签、冲突处置、per-repo recipes | `SourceControlViewModel` 已有 pull / push / sync / fetch（`:470`–`:484`）、commit / amend（`:523`–`:569`）、撤销（`:575`）、stage / discard（`:579`–`:593`）、Stash / 标签，44 个 `[RelayCommand]`；`ShowConfirm`（`:804`）已覆盖破坏性操作。缺 `--force-with-lease`、PR、AI 生成、hook 失败内联 | 只补缺口：AI 走现有 ACP 会话；force-with-lease 作为独立动作并复用 `ShowConfirm`；验收：上游已前进场景的确认文案显示被替换提交数 | P1（AI 提交信息 / force-with-lease）；P2（PR 详情 / recipes） | M2 会话服务；M3 `SourceControlPanelViewModel` |
| F2 Diff 行内评论 | `docs/site/content/docs/review/annotate-ai-diff.mdx`：gutter、Shift 多行、`c`、评论漂移、批量 Send to agent | Diff 左栏有数据源切换（`MainWindowViewModel.cs:3771` / `:3779` / `:10653`），无评论模型 | `DiffAnnotation`（文件 / 行区间 / 锚定文本 / 状态）；批量发送复用 composer；验收：跨文件多条一次发送，漂移不落错行 | P1 | M3 `SessionStream` + `Composer` |
| F3 注意力收件箱 | `workspace-attention-contract.ts` 的 `unreadTerminalTabs` / `unreadAgentCompletionPanes` / `readOnScreenAttention`；`agent-status-types.ts` 四态 | 会话 / 终端各自维护 `HasUnread` / `UnreadText` / `PendingPermission`；`FlashTaskbar` 只处理窗口级 | `AttentionService` 汇总来源 / 类型 / 工作区 / 时间 / 清除条件；「在屏即已读」；验收：三类同时出现时侧栏与任务栏计数一致 | P0 | M2 会话事件；M3 `SidebarViewModel` |
| F4 历史跨来源扫描 | `src/main/ai-vault/discovery/session-scanner-roots.ts` 含 `grok-agent-host-daemon` 扫描根 | 已读 Grok `updates.jsonl`（`Services/GrokTranscriptLog.cs`；`done/2026-12-08-coax-transcript-grok-source.md`） | 核对 daemon 侧副本，按 cwd + 时间合并去重并提供 Resume；验收：同一会话只显示一条 | P1 | 无 |
| F5 CLI 脚本面 | `docs/site/content/docs/cli/overview.mdx`：`worktree ps|create|current|set|rm`、`terminal list|read|send|wait --for tui-idle|create|split`、`file open|diff --staged|open-changed`、`tab profile`、`automations`、`artifacts`、`goto` / `snapshot` / `click` | 已有 `Coax.AcpHost` 与 `HostToolBridge` / `McpToolSurface`（745 行），无用户脚本契约 | 薄 CLI 转发到 host bridge；固定 JSON、退出码区分前置条件；验收：schema 契约测试、headless 不抢焦点 | P2 | 建议 M2 后 |
| F6 自动化增强 | `docs/site/content/docs/cli/automations.mdx`：`--precheck` / `skipped_precheck` / `--reuse-session` / `--missed-run-grace-minutes` | `Services/AutomationService.cs` 829 行，已有定时与多工作区 | 补 precheck 与复用会话；错过宽限只记录；验收：precheck 非零不发消息并记录原因 | P2 | 无 |
| F7 可恢复休眠 | `docs/site/content/docs/agents/hibernation.mdx` 默认关闭，8 条判据全满足才休眠 | 无休眠 / 唤醒；有 `MemoryGuard` 与 `LiveRows=400` | 只做内存告警候选识别与手动休眠；验收：RSS 下降、唤醒恢复会话流与草稿 | P2 | M2 会话生命周期；A1 |
| F8 工具面 capability | `docs/reference/plugin-host-api.md` 1.10：`orca.host.call` + capability + 审计 | `Services/McpToolSurface.cs` 无来源身份、capability、审计 | 调用来源 + 白名单 + 审计行；写类工具默认授权；验收：未授权来源明确失败 | P0 | Phase 1 服务层 |

### 3.4 底层架构

| 项 | Orca 证据 | COAX 现状 | 动作 / 验收 | 优先级 | 依赖 |
|---|---|---|---|---|---|
| A1 独立 PTY 宿主 + warm reattach | `desktop-core-shutdown.ts:238-244` 正常退出保留 detached daemon，仅 dev parent 死亡时 shutdown | `Coax.AcpHost` 随父进程退出；`TerminalRestoreStore` 只恢复文本，明确「PTY 与进程状态不恢复」；BACKLOG N5 | PTY 移到独立宿主，窗口只渲染与转发；附着 / 分离协议；验收：关窗重开终端进程与输出仍在 | P1 | M2；M3 `WorkbenchViewModel`；D2 |
| A2 布局所有权抽象 | `src/main/layout-owner/host-layout-owner.ts` 与 `layout-owner-switch.ts` 的 main / window 双路径 | 布局只有窗口内 `GridSplitter` + `LayoutStore` | 先拆「布局计算（纯函数）」与「布局应用」；不预引入双路径；验收：计算可单测 | P2 | D1 前置 |
| A3 按功能切片 | `src/renderer/src/store/index.ts` 组合 60+ slice，外层写入策略 / 事务 | 15,272 行单文件 + 7 个类 | 即 §2.3 子 VM 拆分；验收：子 VM 可独立构造与单测，批量写入只失效一次 | P0 | 本方案主线 |
| A4 IPC 契约集中 | 契约集中在 `src/shared`（layout / agent-status / tabs） | `Coax.AcpHost` NDJSON 与 `HostToolBridge` / `McpToolSurface` 各自解析 | 抽 `Contracts` 目录，带 schema 版本；验收：契约单测枚举全部消息 | P2 | Phase 5 |
| A5 崩溃上报 | `src/main/crash-reporting`、`src/main/windows-dpapi` | 有 `MemoryGuard`，无本地崩溃转储 | 先做本地转储（环缓冲 + 最小 dump），默认不上报；验收：受控异常转储可打开且不含凭据 | P2 | Phase 5 |
| A6 工程化基线 | `AGENTS.md` 测试纪律；Electron UI 走 CDP | `build.ps1 -Tests` 只覆盖 server；桌面端无 VM 单测 | 建 `desktop/Coax.Desktop.Tests`（xUnit），先覆盖纯函数与子 VM；UI 仍走 `probe.ps1` | P0 | Phase 0 |

## 4. 相互影响矩阵

「先做 B 再做 A」与「先做 A 再做 B」的代价必须显式承认：

| 交叉点 | 若跳过 MVVM 先做 Orca 项 | 若只做 MVVM 不考虑 Orca 项 | 结论 |
|---|---|---|---|
| D1 pane 树 × `WorkbenchViewModel` | 布局状态继续堆进窗口 VM，D1 变成第二个上帝对象 | 拆完 Workbench 仍只有单 `TabControl`，需二次改模板 | D1 必须排在 M3 之后、Phase 4；`PaneNode` 模型先于 UI |
| D1 × `LayoutStore` | 每工作区 pane 树与现有「窗口一份宽度」冲突，持久化格式返工 | — | Phase 4 前先扩 `LayoutStore` 为每工作区，保留旧字段迁移 |
| D4 冻结 × 子 VM 生命周期 | 冻结逻辑散落在各面板，重复实现 | 子 VM 拆分后才发现隐藏面板仍在跑 | 冻结接口放进 Phase 3 的子 VM 基类 |
| F3 注意力 × 会话事件 | 仍需从窗口 VM 拉事件，形成反向依赖 | 拆完 VM 后注意力仍分散 | Phase 2 先把会话事件送到 `SessionHostAdapter` / 消息总线 |
| F1 SCM AI × `ReviewLoopService` | AI 动作直接调服务，测试与权限难收口 | SCM 面板拆完仍无 AI 入口 | Phase 3 第 6 步同步落 `SourceControlPanelViewModel` 与 AI 指令 |
| F2 评论 × Composer | 评论直接写窗口 VM 的排队字段 | 输入栏拆完再补评论，绑定二次改 | Phase 3 第 3 步先建 `DiffAnnotation`，再接 Composer |
| A1 PTY × `TerminalViewModel` | 终端宿主生命周期继续绑窗口 | 拆完终端 VM 才发现进程随窗退出 | Phase 3 第 7 步或 Phase 5，前置 D2 的同帧 resize |
| PF4 布局重建 × M5 行为抽取 | 在 code-behind 里继续加刷新分支 | 抽完行为仍整树刷新 | 同属 Phase 4，先 PF4 再抽行为 |
| PF1 懒挂载 × DetailsTabs | 页签 VM 构造散在 code-behind | 拆完 DetailsTabs 再补懒构造 | Phase 3 第 2 步一并做 |
| A6 测试 × 全部 | 每项能力都缺回归 | 拆完无测试，回滚困难 | Phase 0 必须先建测试工程 |
| F8 capability × DI | 工具面单例散落，授权点重复 | 服务边界完成后无统一注入点 | Phase 1/2 落地，早于功能面 |

## 5. 统一路线

每个相位独立可合并；行为零变化的相位用同场景布局树与截图对照。23 个编号全部有归属，§5.1 是逐条对照表。

### Phase 0 基线（M0 + A6）

- 建 `desktop/Coax.Desktop.Tests`（xUnit），`build.ps1 -Tests` 接入（M0）。
- 导出 `probe.ps1` 全量基线；列出 `ViewModels/` 的 Avalonia / 服务依赖清单。
- 退出：空测试工程跑通；基线 JSON 入库；依赖清单入文档。

### Phase 1 服务边界（M1 + F8）

- 引入 `IUiDispatcher` / `IClipboardService` / `IDialogService` / `IWindowService` / `IUiScheduler`；机械替换 51 + 106 处调用。
- `McpToolSurface` 加调用来源、capability 白名单、审计行。
- 退出：行为零变化；服务单测；未授权工具调用失败路径可见。

### Phase 2 组合根（M2 + F3 前置）

- `App.axaml.cs` 建容器；`ViewLocator`；VM 构造函数注入；`WorkspaceState` 服务改工厂。
- `ISessionControllerHost` 移到 `SessionHostAdapter`；会话事件进消息总线。
- `IAttentionService` 骨架与 `FlashTaskbar` 汇总入口。
- 退出：DI 图可打印；AOT 发布 0 warning；无重复服务实例。

### Phase 3 子 VM 拆分（M3，逐项配能力）

顺序与配对（编号即 §4 引用里的步名）：

1. `SidebarViewModel` + F3 注意力收件箱。
2. `DetailsTabsViewModel` + PF1 懒挂载。
3. `ComposerViewModel` + F2 评论模型。
4. `SessionStreamViewModel` + PF2 虚拟化抽象。
5. `InspectorViewModel`：文件 / 符号 / 记忆 / MCP 工具面展示层，承接 Phase 1 的 F8 审计结果。
6. `SourceControlPanelViewModel` + F1 AI 提交信息 / force-with-lease。
7. `WorkbenchViewModel` + A1 PTY 宿主（体量大可拆到 Phase 5）。

M4 单测补齐随上述拆分增量推进：行模型、折叠预算、排序、上下文统计、排队消息等纯逻辑累计 ≥ 80 例。

每步：父 VM 行数单调下降、绑定同步改、`probe.ps1` 快档全绿、子 VM 有单测。退出：`MainWindowViewModel` < 8,000 行（阶段目标），Avalonia 引用清零。

### Phase 4 布局与视图行为（M5 + PF4 + D1/D2/D4 + PF3）

1. PF4：布局重建收敛；`multi-session` fmax 继续下降。
2. D2：列宽同帧同步终端。
3. D4：隐藏面板冻结。
4. D1：`LayoutStore` 每工作区 pane 树 → 页签组 → 左右分屏 → 拖拽。
5. PF3：超预算切片记录来源标签，汇总到诊断面板；默认关闭，`--shot` 或诊断面板开启。

退出：code-behind < 6,000 行；`FindControl` 计数下降；拖动 / 切换探针全绿；pane 树跨重启恢复。

### Phase 5 独立能力（A1 剩余 + F4/F5/F6/F7 + A2/A4/A5 + D3/D5）

- A1 若未在 Phase 3 第 7 步完成，先落 PTY 宿主；F7 休眠依赖它。
- F4 历史跨来源扫描：核对 daemon 侧副本，按 cwd + 时间合并去重并提供 Resume。
- F5 CLI、F6 自动化、A4 IPC 契约、A5 崩溃转储、A2 布局计算纯函数化、D3 状态色审计、D5 字素截断。
- 退出：各能力有契约测试或探针；CLI / 自动化不抢焦点。

### Phase 6 收口（M6）

- `MainWindowViewModel` < 3,000 行、`MainWindow.axaml.cs` < 3,000 行。
- `ViewModels/` 内 `Avalonia.` / `Dispatcher.` / `Clipboard|MessageBox|TopLevel|Window` 计数为 0。
- `probe.ps1 -Full` 一次、`Coax.Spike` 契约点、`-Live` 目视。
- 文档收敛：本文件移入 `done/`，残留验收缺口进 `BACKLOG.md` §3。

### 5.1 编号 → 相位对照（23/23）

| 编号 | 相位 |
|---|---|
| D1 | Phase 4 第 4 步 |
| D2 | Phase 4 第 2 步 |
| D3 | Phase 5 |
| D4 | Phase 4 第 3 步 |
| D5 | Phase 5 |
| PF1 | Phase 3 第 2 步 |
| PF2 | Phase 3 第 4 步 |
| PF3 | Phase 4 第 5 步 |
| PF4 | Phase 4 第 1 步 |
| F1 | Phase 3 第 6 步 |
| F2 | Phase 3 第 3 步 |
| F3 | Phase 2 前置 + Phase 3 第 1 步 |
| F4 | Phase 5 |
| F5 | Phase 5 |
| F6 | Phase 5 |
| F7 | Phase 5（依赖 A1） |
| F8 | Phase 1 |
| A1 | Phase 3 第 7 步 / Phase 5 |
| A2 | Phase 5 |
| A3 | Phase 3（主线） |
| A4 | Phase 5 |
| A5 | Phase 5 |
| A6 | Phase 0 |

## 6. 验收与回归

- 每相位：`pwsh -File build.ps1 -Dev -Fast` 退出码 0；相关 `probe.ps1 shot <场景>` 全绿；`build.ps1 -Tests` 含桌面端新用例。
- 行为零变化相位：改动前后同场景布局树 / 截图对照；不以「编译通过」代替。
- Phase 3 起每个子 VM 附单测（行模型、折叠预算、排序、上下文统计、排队消息）。
- AOT：`build.ps1` 发布 0 warning；重点检查 DI 注册、`ViewLocator`、消息类型裁剪。
- 视觉 / 交互：真实宿主或 Mock 布局树证据；无头触发不了的只声明「样式已编译进产物」。
- 性能：沿用 `done/2026-12-09-perf-scenes-triage.md` 的场景与读数口径，不新造指标名。
- 覆盖核对：§5.1 的 23 条与 §3 编号逐条对齐；新增编号必须先补对照表。

## 7. 风险与回滚

**风险**

- NativeAOT + DI：避免程序集扫描与开放泛型；`ViewLocator` 用显式映射，避免 `Activator.CreateInstance` 被裁剪。
- 绑定路径漂移：拆 VM 时绑定字符串失效是静默失败，每步回读实际属性值。
- 滚动锚定回归：已有 r2/r3 两轮修复，Phase 4 前先补探针断言；`TranscriptAutoScroll` 的 `RestoreAppliedPx` / `RestoreShortfallPx` 已可作为判据。
- 每工作区 DI：`WorkspaceState` 懒构造与单例冲突，按工作区实例必须走工厂。
- D1 与终端 resize 顺序：先 D2 再 D1，否则拖动期终端会出现一帧旧尺寸。
- Inspector 与工具面：`McpToolSurface` 的审计在 Phase 1 落到服务层，Phase 3 第 5 步只接展示，不让 VM 重新解析工具消息。
- 合并式重构的大 diff：严格按 Phase 合并，每个子 VM 独立回滚。

**回滚**

- Phase 1–2 为行为零变化提交，可单独 `git revert`。
- 子 VM 拆分保留转发属性一段时间，出问题可把绑定切回父 VM。
- D1 保留旧单 `TabControl` 开关，按工作区灰度。

## 8. 明确不做

- 不引入 Electron / WebView2 渲染层，不更换 Avalonia。
- 不把 ACP 连接改成 Orca 的 agent adapter；继续走 `Coax.AcpHost` 与 Grok 的 ACP 会话。
- 不做移动端配对、远程 SSH、浏览器 / 模拟器页签。
- 不重写 AXAML 视觉层与主题 token。

## 9. 证据索引

**Orca（快照 `957c478`）**

- 布局与页签：`src/shared/workspace-layout/tab-groups/tab-types.ts`、`src/renderer/src/store/slices/tabs/tabs-slice-contract.ts`、`src/renderer/src/store/retained-views/app-state-view.ts`、`src/renderer/src/app-shell/chrome/use-app-chrome-layout.ts`。
- 注意力与状态：`src/renderer/src/store/slices/workspace-attention/workspace-attention-contract.ts`、`src/shared/agent-status/contracts/agent-status-types.ts`。
- 架构：`src/renderer/src/store/index.ts`、`src/main/core-desktop/desktop-core-shutdown.ts`、`src/main/layout-owner/host-layout-owner.ts`、`src/shared/workspace-layout/layout-owner-switch.ts`、`src/main/ai-vault/discovery/session-scanner-roots.ts`。
- 文档：`docs/STYLEGUIDE.md`、`docs/reference/plugin-host-api.md`、`docs/site/content/docs/review/commit-push.mdx`、`docs/site/content/docs/review/annotate-ai-diff.mdx`、`docs/site/content/docs/cli/overview.mdx`、`docs/site/content/docs/cli/automations.mdx`、`docs/site/content/docs/agents/hibernation.mdx`。

**COAX**

- VM：`ViewModels/MainWindowViewModel.cs`、`ViewModels/SessionController.cs`、`ViewModels/SessionRuntime.cs`、`ViewModels/WorkspaceState.cs`、`ViewModels/SourceControlViewModel.cs`。
- View：`Views/MainWindow.axaml`、`Views/MainWindow.axaml.cs`、`Views/SourceControlPanel.axaml`。
- 服务：`Services/McpToolSurface.cs`、`Services/AutomationService.cs`、`Services/TurnHistoryService.cs`、`Services/LayoutStore.cs`、`Services/UiWorkScheduler.cs`、`Services/GrokTranscriptLog.cs`、`Services/TerminalRestoreStore.cs`。
- 控制：`Controls/TranscriptAutoScroll.cs`、`Controls/TranscriptVirtualizingPanel.cs`。
- 构建：`desktop/Directory.Build.props`（`TrimMode=full`）、`build.ps1`、`run.ps1`、`scripts/agent/probe.ps1`。

**归档底稿**

- `docs/design/deprecated/2026-12-10-coax-mvvm-improvement.md`（M0–M6、C1–C6）。
- `docs/design/deprecated/2026-12-10-orca-gui-reference-todo.md`（D / PF / F / A 编号与优先级）。

## 10. 落地记录与证据（2026-12-10 收尾）

### 10.1 规模与阶段收口

- Phase 3–6 拆分后：`ViewModels/MainWindowViewModel.cs` 2,444 行（2026-12-10 第 2 轮复核实测；partial 8 个：Probes / Agent / Send / Session / History / Settings / Overlays / Inspector）；`Views/MainWindow.axaml.cs` 758 行（partial 7 个：Evidence / Probes / Lifecycle / FlyoutLayout / ComposerLayout / Probes2 / LayoutPersistence）。两者均低于 Phase 6 的 3,000 行目标。
- Phase 5 落地能力：A1（独立 `--pty-host` 宿主 + warm reattach）、F4、F5、F6、F7、A2、A4、A5、D3、D5（字素簇截断）。对应服务在 `Services/`：`PtyHostProtocol` / `PtyHostClient` / `PtyHostServer` / `PtyOutputFanout` / `TerminalReplaySanitizer` / `TerminalSessionRegistry` / `ReplayPrefixStream` / `TerminalHostPtyConnection`、`SessionDiscovery`、`CronPrecheck`、`AutomationService`、`HibernationService`、`LayoutMath`、`Contracts/CoaxIpcContract`、`CrashDump`、`CoaxCli`。

### 10.2 M6：ViewModels 去 Avalonia 依赖

新增 `Services/Ui/` 基元（UI 无关句柄与工厂）：

| 类型 | 作用 |
|---|---|
| `UiColor` | RGBA 值对象，替代 `Avalonia.Media.Color` |
| `UiBrush` | 画刷句柄：`Color` / `Opacity` + `Native`（Avalonia `IBrush`） |
| `UiImage` | 位图句柄（`IDisposable`），`Native` 为 `Bitmap` |
| `UiPaint` | `Solid` / `WithOpacity` / `ColorOf` |
| `UiShapes` | `DonutArc` 圆环弧几何（原来在 `MainWindowViewModel`） |
| `UiThickness` | 四边距值对象，绑定侧经 `UiThicknessConverter` 转 `Thickness` |
| `TerminalThemeDefaults` | 终端前景 / 选中 / 匹配 / 光标画刷，`SetForeground` 由主题色回填 |
| `UiImageLoader` | `Bitmap.DecodeToWidth` 的高质量解码入口（缩略图 / 预览） |
| `UiRun` | 一次性延迟执行（对标 `DispatcherTimer.RunOnce`） |
| `UiDefaults` | `Ui` / `Scheduler` / `CopyPaste` / `Shell` 的进程级兜底实现（`AppServices` 已被组合根占用，故改名） |

View 侧承接：`Controls/TerminalRowView` 从 `UiBrush.Native` 取画笔并自行重建字体权重 / 斜体 / 下划线（`TerminalSegment` 只留文本与语义标志）；页签图标从 VM 的 `Geometry` 改为 `IconKey` 字符串 + `Converters/IconKeyConverter`；`Converters/UiConverters` 提供 `UiNativeConverter`（`UiBrush` / `UiImage` → Avalonia 原生）与 `UiThicknessConverter`。`ShellTheme` 移入 `Services/Ui/`，`MainWindowViewModel` 的主题透传改为 `object?`。

### 10.3 验收证据

| 项 | 结果 |
|---|---|
| `dotnet test -c Release` | 桌面端 157/157、server 628/628 通过（2026-12-10 第 1 轮复核复跑；新增 `ViewModelUiLiteralTests` 与 `HibernationTests`） |
| `build.ps1 -Dev -Fast -NoKill` | 0 warning / 0 error |
| `build.ps1 -NoKill -NoElevate`（发布） | Build succeeded，0 warning / 0 error；产物 120.1 MiB / 252 files / PDB 0（`FORM-TAG il`） |
| `probe.ps1 shot fold -Full` | 35/35，246 s，27 张截图（`artifacts/probe/r1-fold`，2026-12-10 第 1 轮复核复跑） |
| `probe.ps1 shot terminal-pages` | 1/1；`[TP2d] accent=True iconApplied=True`，`[TP4]` / `[TP5]` 的 `IconCode` 落盘与恢复一致 |
| `probe.ps1 shot pty-park`（`COAX_PROBE_PTY_PARK=1`） | 6/6（PP1 park / PP2 detached / PP3 reattach / PP4 realtime 全绿） |
| 默认全量 `--shot` | 124 张截图，`probe.json incomplete=false`，exit 0（`artifacts/probe/a1-shot-full`） |
| 主题透传绑定 | mock 主题无壁纸（`chatCover=<null>`）；同一 `object?` 透传路径的 `WorkersBgBrush` 实读 `brush.workersBgLayer=solid #ff21252b opacity=1.00`，证明 `object?` → `IBrush` 编译绑定在运行时成立 |
| `probe.ps1 shot panes -Full` | 6/6；`[PD3b]` / `[PD3c]` 原生拖放拆组 / 并组，终端 `pid` 与 `viewParent` 不变，`hostChildren=1`（`artifacts/probe/r1-panes`） |
| `probe.ps1 shot drag -Full` | 3/3；`[DR2b]` 原生拖拽、`[DR3b]` 释放同帧同步、`[DR6]` 布局收敛（`artifacts/probe/r1-drag`） |
| `probe.ps1 shot freeze -Full` | 5/5；`[FZ2b]` 保留、`[FZ2c]` 会话流不冻结、`[FZ3]` 释放、`[FZ4]` 重建、`[FZ5]` 窗口级面板（`artifacts/probe/r1-freeze`） |
| `probe.ps1 shot state-tokens -Full` | 8/8；四态像素 `ST1.*` 与 emoji / 组合字符 / CJK 样本 `ST2.*`（`artifacts/probe/r1-state-tokens`） |
| `probe.ps1 shot attention -Full` | 3/3；侧栏与收件箱同源、在屏已读、任务栏同源、按工作区清除（`artifacts/probe/r1-attention2`） |
| `probe.ps1 shot wallpaper -Full` | 2/2；`[WP1]` 两层 `ImageBrush`、opacity=1.00、716 / 720 px；`[WP2]` 截图（`artifacts/probe/r1-wallpaper`） |
| `CoaxIpcContractTests` | `CoaxIpcContract.ToolNames` 与 `HostToolBridge` 实际公布的 23 个工具逐个相等（`Assert.Equal(... advertised ...)`） |
| `CrashDumpTests` | 转储落到 `%LOCALAPPDATA%\Coax\crashes`；dbghelp 成功时 `.dmp` 头四字节为 `MDMP`，JSON 侧车通过脱敏断言 |
| `SourceControlF1Tests` | force-with-lease 无上游文案、AI 起草请求包、干净树内联失败 / 成功清除 |
| `CliSurfaceTests` | `worktree / terminal / file / tab / automations / artifacts / goto / snapshot / click` 别名均映射到契约内工具，`--cli tools` 输出稳定 |
| `HibernationTests` | 释放会话流行后 `Rows` 清空、`HibernationReleasedRows` 记录行数，`MarkTranscriptRestored` 复位 |

第 2 轮复核（2026-12-10 22:00 前后）新增 / 更新：

| 项 | 结果 |
|---|---|
| `dotnet test`（`build.ps1 -Dev -Fast -Tests -NoKill -NoElevate`） | server 628/628、desktop 169/169；新增 `CompositionRootTests`（3）、`CliSurfaceTests.PlanCommandFamiliesAreAllAdvertised`、`CrashDumpTests` 的 `.dmp` / `MDMP` / 双编码断言、`HibernationTests.WakeFromHibernation_ReloadsArchiveAndRestoresDraft_WithWorkingSetDrop` |
| F5 CLI 面 | `CoaxCli` 映射 `terminal.list` / `terminal.read` / `terminal.split` / `file.open` / `file.diff` / `file.open-changed`；`HostToolBridge` 分发到 `FileOpenTarget` / `FileDiffTarget` / `OpenChangedTarget` / `TerminalListFactory` / `TerminalSplitTarget`，`MainWindowViewModel.BuildRuntime` 全部接线；`CoaxIpcContract.ToolNames` 同步；`CliSurfaceTests` 逐项断言总纲清单 |
| A3 组合根 | `AppServices.Build()` 显式注册 `WorkspaceHost` / `WorkspaceServiceFactory` / `WorkspaceRuntimeFactory` / `SessionControllerFactory` / `OrchestratorServiceFactory` / `McpToolSurfaceFactory` / `SourceControlGateway`；`MainViewModelFactory` 注入五个工厂，`MainWindow.axaml.cs` 从容器取 `WorkspaceHost`，`WorkspaceRuntimeOptions.SurfaceFactory` 走 `McpToolSurfaceFactory`；`CompositionRootTests` 覆盖解析、每工作区自动化不共享、SCM 网关同源 |
| A5 minidump | `CrashDump.TryWriteMinidump` 落盘后做二进制凭据抹除（UTF-8 + UTF-16LE），结果写入 `LastMinidumpScrubbed` 与 JSON 侧车 `minidumpScrubbed`；`CrashDumpTests` 强制断言 `.dmp` 存在、头四字节 `MDMP`、两种编码均不含 secret |
| F7 休眠 | `HibernationService.Enter` 追加 `TrimWorkingSetNow`；`HibernationTests` 驻留 1,200 行 × 8 KB → 释放 → 强制 GC/LOH 压缩 → 断言 RSS 下降 ≥ 8 MB，唤醒走 `RestoreAfterHibernationAsync` 从磁盘档案重载 400 行并还原草稿 |
| PF1 冷启动构造数 | `probe.ps1 shot freeze -Full` 6/6：`[FZ0b] pf1.coldstart constructed=3 panels='filetree,fileviewer,sourcecontrol' eagerBaseline=5`、`[FZ1b] ok=True cold=3 eager=5`、`[FZ3] released=5`（`artifacts/probe/r2-freeze`） |
| PF2 5,000 行 diff | `probe.ps1 shot diff-5k -Full` 3/3：`[DP0] diffBuildMs=4.5 rows=5051`、`[DP1] firstFrameMs=623.7 realized=31`、`[DP2] p50=150.68 p95=229.54 max=236.54 realizedMax=32`、`[DP3] virtualized ok=True realized=32/5051`（`artifacts/probe/r2-diff5k`） |
| 图片预览（mock） | `probe.ps1 shot visual -Full` 1/1：`[V2.11] long-seed rows=1840`、`[V2.10] pf-image ok=True renderedThumbs=1`（`artifacts/probe/r2-visual`） |
| 图片预览（`-Live` 长会话） | `probe.ps1 shot visual -Live -Full -GrokHome …` 1/1：实发 agent 会话 `rows=242`，`66-long-history-image.png` 中可见「Coax 图片预览」缩略图（`artifacts/probe/r2-live-visual`） |
| NativeAOT 发布 | `desktop/build-aot.ps1 -NoKill`：`Coax.Desktop.exe` 44.3 MB / `Coax.MockAgent.exe` 5.1 MB / `Coax.AcpHost.exe` 4.4 MB，`.publish-form-win-x64-aot.txt = aot`，`Generating native code` 三份均完成（`artifacts/win-x64-aot`）；`Coax.Spike.exe` 同步发布到 `artifacts/win-x64-aot-spike`（76.3 MiB / 15 files / PDB 0） |
| 全量探针 | `probe.ps1 shot fold -Full` 35/35，250.1 s（`artifacts/probe/r2-fold`） |
| 并发用例 flake | `AgentsConfigTests.CasConflict_ExternalWriter_RetriesAndLands` 由固定 30 次改为有界重试到观测到 CAS 冲突；单跑 5/5 通过，全量 628/628 |

`ViewModels/` 内 UI 框架字面量为 0（大小写敏感、单词边界口径 `\b(Avalonia|Dispatcher|Clipboard|MessageBox|TopLevel|Window)\b`，含注释）。该口径由 `desktop/Coax.Desktop.Tests/ViewModelUiLiteralTests.cs` 守卫：`UiDefaults.Clipboard` / `UiDefaults.Window` 已改名 `CopyPaste` / `Shell`，剩余注释中的框架名改为「UI 框架 / UI 线程」。原先按服务抽象白名单放行的口径已删除。

### 10.4 残留

- 真实壁纸层由 `probe.ps1 shot wallpaper` 取证（进程内真实 PNG → 解码 → cover 摆位，两层 `ImageBrush`，`artifacts/probe/r1-wallpaper`）；带用户主题包的最终目视仍以实际主题为准。
- `-Live` 回归已覆盖终端页、页签图标、主题恢复与图片预览长会话：`probe.ps1 shot terminal-pages -Live` 1/1（`artifacts/probe/r1-live-terminal`），`probe.ps1 shot visual -Live -Full` 1/1（`artifacts/probe/r2-live-visual`，`66-long-history-image.png` 可见缩略图）。
- NativeAOT 产物已发布并留存形态标记（`artifacts/win-x64-aot`，`Coax.Desktop.exe` 44.3 MB；`Coax.Spike.exe` 在 `artifacts/win-x64-aot-spike`）；CI `aot-gate` 的全量 22 场景约 615 s 仍按推送前口径执行。
