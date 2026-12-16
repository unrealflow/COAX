# 2026-12-10 Orca GUI 架构参考 TODO

> 状态：废弃（已由 `done/2026-12-10-coax-refactor-plan.md` 合并取代，2026-12-10；正文作为证据底稿保留）。
> 测量对象：Orca 源码快照 `957c47801000becd89a992d85e3ccc0a8ea987f5`（2026-12-09T16:33:40-08:00）对照 COAX `desktop/Coax.Desktop`（Avalonia 12.1.4 / .NET 10，2026-12-10）；COAX 行号与计数取自当前工作区（含未提交的 Semi.Avalonia 迁移），HEAD 行数更低
> 边界：不动 COAX 通过 ACP 连接 Grok 的基础——`Coax.AcpHost` 的命名管道 NDJSON、`SessionController` 的 ACP 调用面、Grok `updates.jsonl` 档案读取。以下条目全部落在桌面壳层、面板、服务与构建链内。

## 0. 结论摘要

| 类别 | 最值得借鉴的 3 点 | COAX 现状 |
|---|---|---|
| 显示 | 每工作区独立 pane 树（leaf / split 递归）、页签组、统一截断与状态色纪律 | 右栏单 `TabControl`，分屏未排期（`BACKLOG.md:17` N1） |
| 性能 | 面板按需挂载（`React.lazy` / `Suspense`）、列表虚拟化覆盖 diff 与预览、布局由状态派生且宽度同帧同步终端 | `TranscriptVirtualizingPanel` 只覆盖会话流；`UiWorkScheduler` 已有 8 ms 切片 |
| 功能集成 | SCM 内联 AI 动作（生成提交信息 / Fix with AI / 行内评论批量发 agent）、统一注意力收件箱、CLI 可脚本化面 | SCM 只有列表 + diff + 提交信息字段；注意力分散在会话与终端 |
| 底层架构 | 独立 daemon 持 PTY、正常退出保留 daemon 供 warm reattach、`layout-owner` 双路径 | `AcpHost` 随父进程退出；`TerminalRestoreStore` 只恢复文本 |

## 1. 范围与方法

- Orca 侧只读源码与文档，取设计意图与契约形态；不照搬 Electron / React 实现。
- COAX 侧以本仓库现有实现为准，每条给「现状证据（文件 / 行号 / 计数）」。
- 优先级定义：**P0** 收益大、风险低、可直接排期；**P1** 需要设计定稿或跨模块改动；**P2** 后续期 / 观察，可并入 `BACKLOG.md` 的 N 编号。
- 所有「验收」默认复用仓库入口：`build.ps1 -Dev -Fast`、`scripts/agent/probe.ps1 shot <场景>`、`Coax.Spike`（仅契约点）。新增断言须先补场景，再改实现。

## 2. 显示

### D1 每工作区独立 pane 树与页签组

- **Orca 证据**：`src/shared/workspace-layout/tab-groups/tab-types.ts` 定义 `TabContentType`（terminal / editor / diff / conflict-review / check-details / git-graph / agent-session / browser / simulator / room）与 `TabGroupLayoutNode`（`leaf` 或 `split(direction, first, second, ratio)` 递归）；`src/renderer/src/store/slices/tabs/tabs-slice-contract.ts` 以 `groupsByWorktree` / `layoutByWorktree` / `activeGroupIdByWorktree` 三维索引，并提供 `TabSplitTarget = left | right | up | down`。
- **COAX 现状**：右栏是固定宽度 Details（`LayoutStore.cs` 默认 720）加单一 `TabControl Classes="paneTabs"`（`Views/MainWindow.axaml:2260`，`SelectedIndex="{Binding WorkbenchTab}"`）；`BACKLOG.md:17` 的 N1「分屏（水平 / 垂直）、页签组、主区终端编辑器、固定尺寸」标「未排期」。
- **建议动作**：先落数据模型——每工作区一棵 `PaneNode`（`Leaf(tabIds)` 或 `Split(direction, ratio, first, second)`），页签组内保存 `pinned` 与 `recentTabIds`；UI 首期只渲染叶节点与组内页签，分屏做左右两向；拖拽跨组与上下分屏后置。
- **验收**：页签可在两组间拖入且终端句柄不重建（`TerminalPaneHosts` 复用）；`probe.ps1` 新增 `tab-group` 场景，布局树断言组数量、活动组、当前页签 id；`LayoutStore` 落盘并跨重启恢复树形。
- **优先级**：P1

### D2 布局单一数据源与「宽度变化同帧先同步终端」

- **Orca 证据**：`src/renderer/src/app-shell/chrome/use-app-chrome-layout.ts` 由 store 派生布局，宽度变化当帧先发 `SYNC_FIT_PANES_EVENT`，避免终端先按旧尺寸重排再纠正。
- **COAX 现状**：列宽单点写入在 `Views/MainWindow.axaml.cs` 的 `ApplyLayoutColumns`（约 8202 / 8225），`SyncResizeHandles` 负责手柄跟随；`GridSplitter` 拖动期间终端 resize 与列宽写入的先后顺序没有契约化断言。
- **建议动作**：在 `ApplyLayoutColumns` 之前显式同步 `TerminalHost` 尺寸，或在同一帧内「先算新列宽 → 通知终端 → 写 `ColumnDefinition`」，用现有 `UiWorkScheduler` 保证同帧执行；把顺序写成注释级契约。
- **验收**：拖动 `SidebarSplitter` / `ChatSplitter` 时终端不出现一帧旧尺寸；`probe.ps1` 的 resize 场景记录 `TerminalHost` 行列数与面板实际尺寸一致。
- **优先级**：P1

### D3 单一安静配色 + 状态色纪律

- **Orca 证据**：`docs/STYLEGUIDE.md` 规定单色安静基底、颜色只用于状态、三档 elevation、primitive 选择表；token 不硬编码。
- **COAX 现状**：颜色与圆角已走 `Services/CoaxPalette.cs` + `Themes/CoaxControls.axaml`（`AGENT.md` §2 的硬性规则），但 agent 运行态（working / blocked / waiting / done）与终端未读的视觉映射分散在多个面板。
- **建议动作**：做一张「语义色 → token → 使用位置」对照表，把 agent 四态、终端未读、权限等待、错误态收敛到同一组 token；新增面板不得引入独立色值。
- **验收**：`grep` 面板内不再出现硬编码 `#RRGGBB`；Mock `--shot` 截图按四态各出一张，同位置像素采样与 token 值一致。
- **优先级**：P1

### D4 隐藏 / 后台面板冻结快照

- **Orca 证据**：`src/renderer/src/store/retained-views/app-state-view.ts` 为保留态 surface 冻结 store 快照（`AppStateViewContext`），后台面板不跟随高频写入重渲染。
- **COAX 现状**：`WorkspaceState` 已懒构造面板 VM（`WorkspaceState.cs:93` 等 factory），但已构造的隐藏面板仍接收 INPC 通知；`ParkQuietWindow` 只处理窗口级降噪。
- **建议动作**：给非活动工作区的面板 VM 加「冻结」开关，冻结期间只累积脏标记，重新激活时一次性重建或补差；会话流不得冻结（流式写入必须持续）。
- **验收**：切到工作区 B 时工作区 A 的面板 VM 不再产生可视树失效；`probe.ps1` 的 workspace-switch 场景记录切换耗时与失效计数。
- **优先级**：P1

### D5 文本截断细节

- **Orca 证据**：快照 HEAD 提交 `#62424`「keep a truncated label from splitting an emoji」，截断按字素簇处理。
- **COAX 现状**：页签、会话标题、文件路径均有截断，未核对是否按字素簇；CJK 与 emoji 混排时的省略号宽度也未核对。
- **建议动作**：抽一个共享的 `TruncateGrapheme` 工具，页签与列表统一使用；按显示宽度（CJK 双宽）而非码点计算预算。
- **验收**：构造含 emoji / 组合字符 / CJK 的标题样本，Mock 截图检查不出现半个字素或悬空省略号。
- **优先级**：P2

## 3. 性能

### PF1 面板挂载策略：按需构造与按需渲染

- **Orca 证据**：渲染层有 `React.lazy` / `Suspense` 分界（首轮克隆 `grep` 计数 53 处；克隆已删除，未二次复核），重面板（diff、markdown 预览、模拟器）不在首帧挂载。
- **COAX 现状**：`WorkspaceState` 提供 `AutomationPanelFactory` 等懒构造；`App.axaml.cs` 在 `Opened` 后 `Dispatcher.UIThread.Post` 构造 VM，但右栏页签切换时是否存在重复构造 / 常驻渲染需要审计。
- **建议动作**：把 Details 页签的 VM 与可视树统一成「首次激活构造 + 失活保留实例」；对 diff、Git Graph、Agent 运行页这类重面板，失活超过阈值后释放可视树但保留 VM 状态。
- **验收**：冷启动到首帧的 VM 构造数下降；`probe.ps1` startup 场景记录构造耗时与首帧时间，不劣化。
- **优先级**：P0

### PF2 列表虚拟化覆盖面

- **Orca 证据**：`@tanstack/react-virtual` 用于原生会话流、markdown 预览、combined diff 等多个视口，每类列表各自做窗口化。
- **COAX 现状**：`Controls/TranscriptVirtualizingPanel.cs:36` 实现逐行高度缓存与折叠行 27 px 预算，只服务会话流；Diff 左栏、文件列表、Git Graph、Agent 运行列表均未虚拟化。
- **建议动作**：把 `TranscriptVirtualizingPanel` 的「行高缓存 + 可视窗口」抽象成可复用基元；Diff 与 Git Graph 先接入（行数可达数千）；文件列表沿用现有增量检索。
- **验收**：`probe.ps1` 的大 diff 场景（≥ 5,000 行）记录首帧与滚动帧时间；布局树断言只实现可视窗口 ± 一屏的行。
- **优先级**：P1

### PF3 长帧归因与主线程阻塞采样

- **Orca 证据**：主进程 `src/main/worker-threads/*` 承担重活、`heap sample` 与 crash reporting 独立；渲染层避免同步大计算。
- **COAX 现状**：`UiWorkScheduler.cs` 已有 8 ms 切片与 `over8` / `over12` 统计（`SliceBudgetMs = 8`），但没有「哪段代码造成长帧」的归因产物。
- **建议动作**：在 `UiWorkScheduler` 切片超预算时记录调用来源标签，汇总到既有诊断面板；不引入常驻 profiler。
- **验收**：`perf-scenes-triage` 的 `multi-session` 场景输出超预算切片 Top N 来源；默认关闭，`--shot` 或诊断面板开启。
- **优先级**：P2

### PF4 布局重建收敛（已知根因）

- **Orca 证据**：布局由 store 派生、selector 粒度细，仅变更的 pane 子树重渲染；`SYNC_FIT_PANES_EVENT` 避免终端二次布局。
- **COAX 现状**：`docs/design/done/2026-12-09-perf-scenes-triage.md` §4.2 把 `multi-session` 的剩余卡顿指向布局重建；`MainWindow.axaml.cs` 13,061 行内存在多处整树刷新路径。
- **建议动作**：把「切会话 / 切工作区」的刷新从重建可视树收敛为改 `RowDefinition`、换 ItemsSource、更新附加属性；对稳定子树使用 `IsVisible` 切换而非重新模板化。
- **验收**：`multi-session` 场景 fmax 继续下降（当前基线 215）；布局树 diff 显示切换时节点数量稳定。
- **优先级**：P0

## 4. 功能集成

### F1 SCM 内联 AI 动作与安全动作显式化

- **Orca 证据**：`docs/site/content/docs/review/commit-push.mdx` 提供 AI 生成提交信息 / PR 详情、pre-commit hook 失败内联输出 + Fix with AI、Force push with lease（标签显示被替换提交数与上游分支）、Amend 已推送需确认、SCM 面板底部主按钮随状态切换（Stage Files → Commit → Push/Pull/Sync）、冲突时 Resolve with AI / Review conflicts / Continue / Retry / Abort，以及 per-repo AI action recipes（`{basePrompt}` / `{branch}` / `{stagedFiles}` / `{stagedPatch}`）。
- **COAX 现状**：`ViewModels/SourceControlViewModel.cs` 已实现 Pull / Push / Sync / Fetch（`:470`–`:484`）、Commit / CommitStaged / CommitAll / CommitAmend（`:523`–`:569`）、撤销上次提交（`:575`）、StageAll / UnstageAll / DiscardAll（`:579`–`:593`）、Stash 系列与标签管理，共 44 个 `[RelayCommand]`；UI 绑定见 `Views/SourceControlPanel.axaml:43`–`:67` 与 `:51`–`:57`。破坏性操作已有 `ShowConfirm` 二次确认（`:804`）。真实缺口：`--force-with-lease`（两处 push 均为裸 `["push"]`）、PR 创建 / 详情、AI 生成提交信息与 PR 描述、pre-commit hook 失败后的内联输出与 Fix with AI。
- **建议动作**：只补真实缺口，不重复实现 pull / push / sync / fetch / amend——① AI 生成提交信息 / PR 描述走现有 ACP 会话（不新增 Grok 连接方式）；② `--force-with-lease` 作为独立动作，标签显示被替换提交数与上游分支，复用现有 `ShowConfirm`。
- **验收**：Mock 仓库构造「上游已前进」场景，force-with-lease 的确认文案显示被替换提交数；AI 动作只在用户显式点击后发生，并留审计行。
- **优先级**：P1（生成提交信息、force-with-lease 语义）/ P2（PR 详情、recipes）

### F2 Diff 行内评论 → 批量发 agent

- **Orca 证据**：`docs/site/content/docs/review/annotate-ai-diff.mdx`：gutter 点击加评论、Shift 拖多行、按 `c` 快捷评论、评论随行漂移、Resolve、未解决评论进入下一批；明确「逐条发送会让 agent 来回摆动」，因此提供批量 Send to agent。
- **COAX 现状**：Diff 左栏已有数据源切换（`ViewModels/MainWindowViewModel.cs` 约 3771 / 3779 / 10653），但无行内评论模型与发送回路。
- **建议动作**：先建 `DiffAnnotation` 模型（文件、行区间、锚定文本、状态 unresolved / resolved），再做 gutter 交互与「批量发送」；发送复用当前会话的 composer 注入，不新建连接。
- **验收**：跨文件多条评论一次发送为单条消息；文件变更后评论按锚定文本漂移，断言不落到错误行。
- **优先级**：P1

### F3 统一注意力收件箱

- **Orca 证据**：`src/renderer/src/store/slices/workspace-attention/workspace-attention-contract.ts` 维护 `unreadTerminalTabs` / `unreadAgentCompletionPanes`，提供 `markTerminalBell` / `markAgentAttentionUnread` / `readOnScreenAttention`（在屏读完即清）；`src/shared/agent-status/contracts/agent-status-types.ts` 固定四态 `['working', 'blocked', 'waiting', 'done']`。
- **COAX 现状**：会话与终端各自维护 `HasUnread` / `UnreadText` / `PendingPermission` 状态（`ViewModels/` 内按 `HasUnread|UnreadText|PendingPermission` 约 26 行匹配），`FlashTaskbar` 只处理窗口级提醒；无跨工作区汇总入口。
- **建议动作**：建一个 `AttentionService` 汇总（来源、类型、工作区、时间、清除条件），侧栏与标题栏读同一份；沿用「在屏可见即已读」语义，避免切回后仍红点。
- **验收**：工作区 A 的 agent 完成、工作区 B 的终端 bell、权限等待三类同时出现时，侧栏与任务栏计数一致；切到来源并停留后计数归零。
- **优先级**：P0

### F4 会话历史跨来源扫描与 Resume

- **Orca 证据**：`src/main/ai-vault/discovery/session-scanner-roots.ts` 把 `grok-agent-host-daemon` 的 `projects` 目录纳入扫描根；支持从历史会话恢复。
- **COAX 现状**：已读 Grok `updates.jsonl` 作为会话流来源（`Services/GrokTranscriptLog.cs`；落地记录见 `done/2026-12-08-coax-transcript-grok-source.md`），历史窗口对齐 ChatACP；是否扫描 daemon 侧项目目录未验证。
- **建议动作**：核对 daemon 侧是否存在 COAX 尚未读取的会话副本；若存在，做「按 cwd + 时间」合并去重，再提供 Resume 入口。
- **验收**：同一会话在两个来源下只显示一条，恢复后可继续发送；`probe.ps1` 历史场景断言条目数与来源标记。
- **优先级**：P1

### F5 CLI 可脚本化面

- **Orca 证据**：`docs/site/content/docs/cli/overview.mdx` 提供 `orca worktree ps|create|current|set|rm`、`orca terminal list|read|send|wait --for tui-idle|create|split`、`orca file open|diff --staged|open-changed`、`orca tab profile`、`orca automations`、`orca artifacts share|update|list|delete`，以及浏览器自动化 `orca goto` → `snapshot` → `click` / `fill` / `screenshot` 循环。
- **COAX 现状**：已有 `Coax.AcpHost`（每连接一 agent）与 `Services/HostToolBridge.cs` / `McpToolSurface.cs`（745 行，含 `snapshot` / `memory_search` / `outline` / `wci_*` 等）；尚无面向用户脚本的稳定 CLI 契约。
- **建议动作**：定义薄 CLI（`coax terminal list|read|send`、`coax file open|diff`、`coax session list|resume`），全部转发到既有 host bridge；输出固定 JSON，退出码区分成功 / 前置条件不满足。
- **验收**：契约测试覆盖每条命令的 JSON schema；CLI 不抢焦点，可在 headless 桌面运行。
- **优先级**：P2

### F6 Automation 的 precheck / 复用会话 / 错过运行宽限

- **Orca 证据**：`docs/site/content/docs/cli/automations.mdx`：cron 预设与 RRULE、`--repo` vs `--workspace`、`--precheck`（exit 0 才跑，记为 `skipped_precheck`）、`--project-host-setup`、`--reuse-session`、`--missed-run-grace-minutes`。
- **COAX 现状**：`Services/AutomationService.cs` 829 行，已有定时与多工作区概念；上面三项需逐项核对（未验证）。
- **建议动作**：补 precheck 与「复用会话」两个开关，错过运行宽限只做记录不补跑；全部进入自动化面板可见。
- **验收**：precheck 非零时不给 agent 发消息且记录跳过原因；复用会话命中时不新建会话。
- **优先级**：P2

### F7 可恢复会话休眠

- **Orca 证据**：`docs/site/content/docs/agents/hibernation.mdx` 默认关闭；8 条判据全部满足才休眠（done 态、页签不可见、无按键、可 resume 的 agent、空闲窗口、无移动端会话、无未决 Dispatch、无存活 subagent），切回时按 resume 自动拉起。
- **COAX 现状**：无休眠 / 唤醒模型；有 `MemoryGuard` 与 `SessionMemoryBudget.LiveRows = 400` 的行预算。
- **建议动作**：只做「内存告警下的候选识别」与手动休眠，自动休眠先不开启；休眠前落盘会话流与草稿，唤醒恢复可视树。
- **验收**：休眠后 RSS 下降、唤醒后会话流与滚动位置恢复；不丢未发送草稿。
- **优先级**：P2

### F8 插件 / 工具面的 capability 审批与审计

- **Orca 证据**：`docs/reference/plugin-host-api.md`（1.10）的插件宿主 `orca.host.call`，带 capability 声明、严格参数校验与调用审计。
- **COAX 现状**：`Services/McpToolSurface.cs` 直接暴露 `snapshot` / `memory_search` / `wci_*` 等工具面，无调用方身份、capability 或审计记录。
- **建议动作**：给工具面加「调用来源 + capability 白名单 + 审计行」，写操作类工具（写记忆、清缓存）默认需显式授权；只记录不拦截读类工具。
- **验收**：未授权来源调用写类工具返回明确错误；审计行含时间、来源、工具名、参数摘要。
- **优先级**：P0（安全边界）

## 5. 底层架构

### A1 独立 PTY 宿主与 warm reattach

- **Orca 证据**：`src/main/core-desktop/desktop-core-shutdown.ts:238-244`：正常退出**保留** detached daemon 以便 warm reattach（注释原文「Normal quits preserve the detached daemon for warm reattach」），仅 dev parent 死亡时 `shutdownDaemon()`，否则 `disconnectDaemon()`；PTY 由 daemon 持有。
- **COAX 现状**：`Coax.AcpHost` 为子进程，父进程退出即结束（空闲 10 分钟退出）；`Services/TerminalRestoreStore.cs` 只恢复每页签最近 200 行 / 64 KB 文本，明确「PTY 与进程状态不恢复」；`BACKLOG.md:21` N5 已列「独立 pty host」。
- **建议动作**：把终端 PTY 移到独立宿主进程，窗口进程只做渲染与输入转发；引入「附着 / 分离」协议（类似 daemon 的 attach），正常退出保留宿主、显式退出或超时才回收。
- **验收**：关窗后重新打开，终端进程与输出仍在；宿主崩溃不影响窗口主进程；`probe.ps1` 终端恢复场景断言进程存活。
- **优先级**：P1

### A2 布局所有权抽象

- **Orca 证据**：`src/main/layout-owner/host-layout-owner.ts` 与 `src/shared/workspace-layout/layout-owner-switch.ts` 提供 `ORCA_LAYOUT_OWNER` 的 main / window 双路径，切换时不改面板实现。
- **COAX 现状**：布局是窗口内单一实现（`GridSplitter` + `LayoutStore` 持久化），无所有权概念。
- **建议动作**：先把「布局计算」与「布局应用」拆开（`LayoutStore` 已持久化，可作为数据源），再决定是否需要多窗口 / 分离布局所有者；不预先引入双路径。
- **验收**：布局计算可单测（纯函数）；应用层只消费计算结果。
- **优先级**：P2

### A3 状态容器按功能切片（衔接 MVVM 文档）

- **Orca 证据**：`src/renderer/src/store/index.ts` 由 60+ slice creator 组合单一 store，外层再包 `withStatusTransaction` / `withAppStoreWritePolicies` 等写入策略；`withReactCommitCascadeWriteProbe` 用于观测提交级联。
- **COAX 现状**：`ViewModels/MainWindowViewModel.cs` 15,272 行、同文件 7 个类（6 个 partial）；`SessionController`（1,087 行）已抽出三段编排，`WorkspaceState`（239 行）已是按工作区的服务容器。
- **建议动作**：按 Orca 的 slice 思路把窗口 VM 拆成 `SessionStream` / `Composer` / `DetailsTabs` / `Workbench` / `Inspector` / `Sidebar` 等子 VM；引入写入事务（批量 INPC 抑制）对应 `withStatusTransaction`。详细路线见 `2026-12-10-coax-mvvm-improvement.md`。
- **验收**：拆出的子 VM 可独立构造与单测；批量写入只触发一次布局失效。
- **优先级**：P0

### A4 IPC 契约集中与版本化

- **Orca 证据**：IPC 契约集中在 `src/shared`（`workspace-layout`、`agent-status`、`tabs` 等），主进程与渲染层只依赖该目录。
- **COAX 现状**：`Coax.AcpHost` 用命名管道 NDJSON，`HostToolBridge` / `McpToolSurface` 各自解析消息；契约分散在服务实现里。
- **建议动作**：把消息类型抽到一个 `Contracts` 项目 / 目录，带 schema 版本与兼容策略；host 与 desktop 都引用同一份定义。
- **验收**：契约单元测试枚举全部消息类型；版本不匹配时给出可读错误。
- **优先级**：P2

### A5 崩溃上报与敏感数据边界

- **Orca 证据**：`src/main/crash-reporting`、`src/main/windows-dpapi` 独立模块；凭据走系统加密存储。
- **COAX 现状**：`Services/MemoryGuard.cs`（994 行）覆盖内存压力；无崩溃 dump / 上报路径（未验证是否有 Windows Error Reporting 集成）。
- **建议动作**：先做本地崩溃转储（环缓冲区 + 最小 dump），默认不上报；凭据类数据在转储前剔除。
- **验收**：注入一次受控异常，转储可在本地打开并含最近 200 条日志；转储不含 `apiKey` / token 字段。
- **优先级**：P2

### A6 工程化基线（测试 / 门禁）

- **Orca 证据**：`AGENTS.md` 要求测试纪律与 StyleGuide 强制，Electron UI 验证走 CDP。
- **COAX 现状**：`build.ps1 -Tests` 只覆盖 `server/ChatACP.WorkerServer.Tests`；桌面端无 VM 单测工程，只有 `Coax.Spike` 场景与 `probe.ps1`。
- **建议动作**：随 MVVM 拆分同步建 `desktop/Coax.Desktop.Tests`（xUnit），先覆盖纯函数与子 VM；UI 仍走 `probe.ps1`。此项与 MVVM 文档的 M4 绑定。
- **验收**：CI 跑 VM 单测；本地 `build.ps1 -Tests` 覆盖新增工程。
- **优先级**：P0（与 A3 同批）

## 6. 落地顺序建议

| 批次 | 条目 | 说明 |
|---|---|---|
| 第一批（1–2 周） | PF4、A3、A6、F8、F3 | 先收敛布局重建与窗口 VM 拆分前置；工具面授权与注意力汇总风险低、收益直观 |
| 第二批 | F1（提交信息 + 安全动作）、D2、D4、PF2 | SCM 安全动作需要设计定稿；虚拟化抽象先接 diff |
| 第三批 | D1、F2、F4、A1 | 页签组 / 行内评论 / 历史合并 / PTY 宿主都是跨模块改动 |
| 后续期 | D5、PF3、F5、F6、F7、A2、A4、A5 | 并入 `BACKLOG.md` 的 N 编号跟踪 |

## 7. 明确不做

- 不引入 Electron / WebView2 渲染层，不更换 Avalonia。
- 不把 ACP 连接方式改成 Orca 的 agent adapter 架构；COAX 继续走 `Coax.AcpHost` 与 Grok 的 ACP 会话。
- 不做移动端配对、远程 SSH、浏览器 / 模拟器页签——与当前产品形态无关。
- 不在本轮实现任何条目；本文只作排期与验收依据。

## 8. 验收口径

- 每条落地时必须附本轮工具输出：`build.ps1 -Dev -Fast` 退出码、相关 `probe.ps1` 场景 JSON / 布局树、必要时 Mock `--shot` 截图。
- 性能条目沿用 `docs/design/done/2026-12-09-perf-scenes-triage.md` 的场景与读数口径，不新造指标名。
- 安全类条目（F1 / F8）必须给出「未授权 / 前置不满足」的失败路径演示。
- 只声明「样式已编译进产物」的条目不等于验收通过；视觉与交互以真实宿主或 Mock 布局树证据为准。
