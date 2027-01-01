# COAX Master-Worker 统一分析与优化计划（Cursor + OpenBot + 实现基线合并定稿，2027-01-01）

> 状态：**合并分析与优化路线定稿（只改文档，未改源码；本轮未运行构建/探针）**。`dev0` 正在并行实施第一批优化（完成通知证据化与验收提示、`worker_delete/purge` 路径安全），路线表中标注「本轮实施中/待验收」，其余为待办（§5.3）。
> 基线：`dev2` @ `54cf22a`（已执行 `git merge --ff-only main`，包含 `d1bf7e3` worker_wait 立即返回开关、`f2e4597` Master 注入派活约束、`6d42066` 探针写保护、`d0e5860` 基线文档、`25d0a6e` Cursor 对比文档、`2518261` 索引、`f4a9757` 本合并文档基础版、`54cf22a` OpenBot 对比文档）。
> 合并来源：`docs/design/todo/2027-01-01-coax-master-worker-baseline.md`（COAX 基线）、`docs/design/todo/2027-01-01-cursor-multi-agent-vs-coax-master-worker.md`（Cursor 3.37.9 静态分析）、`docs/design/todo/2027-01-01-openbot-multi-bot-collaboration.md`（OpenBot 源码静态分析，仓库 commit `042aaf61ea143cf5bb8299d813d549e659956258`）。
> 标签口径：`CONFIRMED` = 直接读到的仓库源码/设计记录/产物证据；`INFERRED` = 由静态证据或架构对比推导的行为/价值/路线判断，未经运行时验证；`UNKNOWN` = 运行时可达性、后端行为、未覆盖路径或本轮未复验项。定义见 §1.2。

## 0. 结论先行

### 0.1 一句话现状

COAX 主从工作区是**宿主层固定两角色（Master/Worker）的本地协作闭环**：Master 绑定工作区根，Worker 绑定 `.wci/worktrees/devN` 空目录，靠宿主身份注入、`chatacp-master` 六个 MCP 工具、持久化完成通知（`pending/ack` + 独立 `wait.cursor`）与自动注入串起来；`worker_wait` 已默认立即返回，Master 不再需要空等。`CONFIRMED`（§2；`MasterWorker.cs`、`MasterWorkerStore.cs`、`MasterWorkerCoordinator.cs`）。

### 0.2 三方可借鉴机制（合并结论）

- **Cursor 3.37.9（`CONFIRMED` 结构/代码，运行时 `UNKNOWN`）**：worktree 环境元数据（`ownership/worktreeId/sourceRepoRootPath/retentionPolicy/status/carriedChanges`）、工作树清理服务（单清理租约 `activeLease`、`heldWorktrees`、IPC 断开释放、symlink 安全体积统计、路径包含校验）、托管工作树管理 RPC/上限（默认 25 个 / 50 GB，范围 1–500 / 0–1000）、后台任务完成原因（progress/message/needs-attention 等）、`project_proof_requirements` 等 proof/ownership/readonly 概念（Projects/Team/cloud 多为默认关闭且依赖后端，只借概念不移植）。
- **OpenBot（commit `042aaf61ea143cf5bb8299d813d549e659956258`，`CONFIRMED` 源码/契约/文档，运行时 `UNKNOWN`）**：共享频道 + 显式任务实体 `ChannelTask`（`rootTaskId/parentTaskId/ownerAgentId/state/revision/assignmentCount/dependencies/resources/expectedResult/unexpectedStop/failure`）与 SQLite 投影/事件日志幂等；`channel_assign/transfer/reply/result/cancel` 显式委派与来源可信标记（Agent 消息标「不是用户消息」、person-started 工具门控）；共享 canonical transcript + versioned summary + 每 Agent `through_sequence` 游标 + 有界上下文包（总 120,000 字符、transcript 25%、摘要/近期触发、24,000 分页、2,000 重复任务指令、`historyScope` 过滤）；bot 间消息/回复/文件/反应；mailbox/delivery/queue_state 持久 FIFO（`queueOrder → createdAt → id`）与重启恢复（`restoreQueued`/`requeueFailed`/`requeueRefused`）、cancel/edit/reorder/steer；频道任务 Stop/Resume(Continue)/Reassign/Cancel/Archive/Restore 与 revision/幂等 `operationId`；每 Agent 独立 workspace + 频道 lane/线程文件夹/并发上限（`agentTaskLimit=4`、`channelTurnLimit`、`CHANNEL_PARALLEL_LIMIT=2`、`CHANNEL_ASSIGNMENT_LIMIT=8`）/资源锁（`browser`、`workspace:<abs path>`）；通知等待 `openTasks=0` 聚合、`unexpectedStop/failure` 带 revision、15 分钟/4 小时提醒、级别/静音过滤。
- **COAX 保留优势（`CONFIRMED`）**：宿主侧持久化 `notifications.jsonl` + `notifications.ack` + 独立 `wait.cursor`（Master 忙碌/关闭不丢，`Sent` 才 ack）；`worker_wait` 默认立即返回且可切长轮询；身份注入完整可见（D-4）；槽位按存活会话重算并保留目录；探针写保护（`6d42066`）。

### 0.3 统一优化排序（结论先行，按价值/成本/风险）

排序为 `INFERRED`；详细证据与采纳理由见 §5.3：

1. **O1 任务实体/结果证据与验收提示**（高价值/低成本/低风险，**本轮实施中/待验收**）：合并 OpenBot `ChannelTask`（taskId/revision/state/expectedResult/artifacts）、Cursor proof 概念与 COAX 基线 M3；`dev0` 正在实施「完成通知证据化与验收提示」，验收时需补齐 taskId/revision/结果字段对齐。
2. **O2 槽位环境与治理元数据扩展**（高/低/低，待办）：在 `MasterWorkerSlot` 增加可选环境类型、worktree 来源、基线提交、保留策略、所有权、创建/最近访问时间等，兼容旧 JSON。
3. **O3 清理/删除（`worker_delete/purge`）路径安全与清理原语**（高/低/低–中，**本轮实施中/待验收**）：`dev0` 正在实施「`worker_delete/purge` 路径安全」；后续再补清理租约/持有集/symlink 安全体积/上限等完整原语（参考 Cursor）。
4. **O4 来源可信标记 + Worker 最小权限与路径边界**（高/中/中，待办）：吸收 OpenBot 的来源标签/person-started 门控与 Cursor `READONLY/AGENT_ONLY` 概念；修正 COAX 主从 Worker 当前 `McpRoleFor=primary` 导致的权限面继承，并评估 Workspace only/白名单。
5. **O5 任务控制面 Stop/Resume(Continue)/Reassign/Cancel/Archive/Restore**（高/中/中，待办）与 **O6 持久化 FIFO 队列、并发/资源锁、批量派发与 TODO 自动驾驶接入**（高/中–高/中，待办）：OpenBot 的任务不变量与 mailbox 持久队列是主要借鉴源，保留 COAX 现有通知游标与立即返回语义。
6. **其余**：通知聚合/进度/需关注/提醒（O7）、共享任务历史与有界上下文（O8）、显式委派/子任务/防循环预算（O9）、轻量 bot 间消息/文件引用（O10）、可观测性（O11）、验证基线补齐（O12）、托管工作树管理页与上限（O13）、真实 git worktree（O14，需用户确认）、SSH 远端（O15）、克制的新会话环境选择（O16）、接口一致性（O17）、存储并发与通知文件治理（O18）。不采纳项见 §5.4（OpenBot 频道/线程/多端/Team API/云、lead 自动路由、通用队列 pause 控制、频道 reaction；Cursor Projects/Team/cloud 等）。

### 0.4 已实施 / 实施中 / 待办速览

- **已在本轮基线实施（代码中已存在，`CONFIRMED`）**：P0 主从闭环、`worker_wait` 立即返回开关（`d1bf7e3`）、Master 注入派活约束（`f2e4597`）、探针写保护与 `MW0`（`6d42066`）；见 §2.3、§5.2。
- **本轮实施中/待验收（`dev0` 并行实施，尚未验收/未合入本基线）**：O1 完成通知证据化与验收提示、O3 `worker_delete/purge` 路径安全（§5.3）。
- **待办**：§5.3 其余 O2、O4–O18（部分 O3 后续原语、O1 后续 task/revision 扩展亦标待办/随验收确认）。

## 1. 范围、基线版本与证据口径

### 1.1 基线与范围

- COAX 基线：`dev2` 分支 @ `54cf22a`（已 `git merge --ff-only main`，2027-01-01）。相关提交：
  - `d1bf7e3 feat: 新增 worker_wait 立即返回开关（默认开启）`
  - `f2e4597 feat: Master 注入补充派活约束`
  - `6d42066 fix: 探针运行不再改写真实工作区主从状态`
  - `d0e5860 docs: 梳理主从工作区设计与实现基线`
  - `25d0a6e docs: 对比 Cursor 多 agent 模式与 COAX 主从工作区`
  - `2518261 docs: 索引新增 Cursor 对比与主从基线两篇 TODO`
  - `f4a9757 docs: 合并主从工作区分析与优化计划`（本文档基础版）
  - `54cf22a docs: 对比 OpenBot 多 bot 协作与 COAX 主从工作区`（OpenBot 文档合入 main）
- Cursor 目标：本机已安装 `D:\Programs\cursor\resources\app`（Cursor 3.37.9 / VSCode 1.151.1 / build-commit `7dd8d6c50e5b31703f6680c0f888041fe403ee92`），只读静态分析；未启动客户端、未登录、未运行时验证。`CONFIRMED`（`package.json`、`product.json`、`molten/dist/build-commit`）。
- OpenBot 目标：`https://github.com/openbot-hub/openbot` 临时浅克隆只读分析，commit `042aaf61ea143cf5bb8299d813d549e659956258`（提交说明 `build(nix): install OpenBot 0.99.0 (#47077)`）；未安装/运行 OpenBot、未运行其测试，克隆产物已删除且不入库。`CONFIRMED`（提交元数据与源码/文档读取）。
- 设计归档：`docs/design/done/2027-01-01-git-worktree-task-routing-todo.md`（P0 归档 + §9.5 探针隔离修复）；`docs/design/BACKLOG.md` §2.31（P1/P2 登记）。
- 本轮约束：只改本文档；不改源码、不改 `docs/design/README.md`、不 push/rebase/merge main（已按要求先 `merge --ff-only main` 同步 `dev2`）、不运行探针/构建。

### 1.2 证据标签定义

| 标签 | 含义 |
|---|---|
| `CONFIRMED` | 直接读到的代码、字符串、结构、枚举、SQLite schema、设计记录或产物位置（文件/行:列/字节偏移/REA evidence id/OpenBot 仓库路径）；也包括文档中已记录的历史验证结果（标注「文档记录」） |
| `INFERRED` | 由静态证据、架构对比或缺失能力推导出的行为、价值排序与落地建议，未经运行时验证 |
| `UNKNOWN` | 运行时可达性、后端/云端行为、默认开关实际生效、未覆盖文件路径、外部端推送、或本轮未运行的真实宿主/探针结果 |

### 1.3 来源文档与整合关系

- `2027-01-01-coax-master-worker-baseline.md`：COAX 侧实现基线（源码读码）。
- `2027-01-01-cursor-multi-agent-vs-coax-master-worker.md`：Cursor 侧 REA/只读静态分析。
- `2027-01-01-openbot-multi-bot-collaboration.md`：OpenBot 侧源码静态分析（共享频道/任务/队列/隔离/通知）。
- 本文档为统一入口：合并三方机制、对比矩阵与路线；细节位置证据仍保留各来源路径/位置。

## 2. COAX Master-Worker 现状基线（`dev2 @ 54cf22a`）

### 2.1 已确认设计与决策（`CONFIRMED`，文档记录）

| 编号 | 决策 | 出处 |
|---|---|---|
| D-1 | 只创建空目录，不自动 `git worktree add`；Worker 自行决定是否拉取仓库；真实 worktree 模式列为 P1 | 设计文档 §4.2、§7（`done/2027-01-01-git-worktree-task-routing-todo.md`） |
| D-2 | Master 注入数量 `x` = `.wci/worktrees` 下现存 `dev*` 目录数，发送前现算 | 设计文档 §4.3、§7 |
| D-3 | 转换工作区不改写已有会话；转换后首个新会话成为 Master | 设计文档 §4.2、§7 |
| D-4 | 会话流显示 agent 实际收到的完整注入文本，不隐藏 | 设计文档 §4.3、§7 |
| D-5 | 槽位编号不跨应用进程延续；重启后按存活会话从 Master → dev0 重新开始 | 设计文档 §9.3；`MainWindowViewModel.MasterWorker.cs:96-111` |

### 2.2 实现链路（`CONFIRMED`，当前 `dev2` 源码；行号基于 `54cf22a`）

| 链路 | 现状要点 | 证据 |
|---|---|---|
| 入口与配置 | 侧栏工作区右键 `Convert to Master-Worker workspace` / `Leave Master-Worker mode`；工作区级配置 `<workspace>/.wci/master-worker.json`（`enabled/masterContextCount/slots[]/masterHistoryIds[]`）；槽位字段 `name/role/directory/sessionLocalId/sessionAgentId/firstPromptInjected/state/lastError/lastSummary/updatedAt`；`.wci/` 被 `.gitignore` 忽略；`WorkspaceStore` 本机 `AtomicFile`、远端 `RemoteFs` | `WorkspaceRow.cs:51-60`、`SidebarViewModel.cs:308-322`、`MainWindow.axaml:423-427`、`MasterWorkerStore.cs:7-47,80-187`、`WorkspaceStore.cs:13-20,67-97`、`.gitignore:2` |
| 槽位/目录/绑定 | Master=工作区根（`.`），Worker=`dev<数字>`→`.wci/worktrees/dev<数字>`；`EnsureSlotDirectory` 仅建空目录（探针写保护下不建）；新会话先 `ReconcileBindings` 清理失联绑定再 `ReserveNewSlot`（Master 空闲优先，否则配置槽位+现存目录最小空闲编号）；`worker_create` 用 `ReserveWorkerSlot`；关闭/删除释放绑定保留目录；Worker 历史不挤入 Master 连接，Master 历史按 `masterHistoryIds` 回绑；会话发现 `ExpandCwds` 合并槽位目录 | `MasterWorkerStore.cs:261-376,379-599,684-766`、`MainWindowViewModel.MasterWorker.cs:32-111`、`Agent.cs:731-773,1854-1906`、`LeaderSessions.cs:93-95`、`History.cs:344-348,865,913-918,997-1004`、`SessionDiscovery.cs:181-190`、`SessionRuntime.cs:1641-1652` |
| 身份注入 | 仅 `revisionEligible==true` 的真实用户消息触发 `ApplyMasterWorkerInjection`；Master 每个会话首条必注入，之后 `dev*` 计数变化才重注入；当前 Master 文本为 3 行：身份行 + 「优先调用worker在worktree完成任务，Master验收后合并到主工作区。」 + 「不要过多替Worker设计实现，只交代目标、约束与验收；优先复用空闲Worker并行派活，尽量少新建会话与worktree。」；Worker 首次注入身份行；注入文本原样显示在会话流 | `MainWindowViewModel.Send.cs:87-109`、`MainWindowViewModel.MasterWorker.cs:119-150`（注入文本在 `:137`）、`MasterWorkerStore.cs:655-695`、`SessionController.cs:754-761` |
| 调度与 MCP 工具 | `chatacp-master`（`/mcp/master`）仅下发主从模式下的 Master；非 Master `MASTER_ONLY`；工具六项：`worker_list/create/send/wait/cancel/delete`；`worker_create` 支持 `title?/prompt?`（`agent?` 未实现）；`worker_send wait=true` 等回合链结束，忙碌时等队列清空+新通知；`worker_delete` 默认保留目录，`purge=true` 仅删空目录（非空 `PURGE_NOT_EMPTY`）；`worker_cancel` 的 `force` 参数未读取；`worker_wait` 立即模式默认开启可切长轮询 | `Agent.cs:1916-1971`、`McpToolSurface.cs:163-175,653-690`、`McpPolicy.cs:21-48`、`McpBridge.cs:226-289,683-699`、`MainWindowViewModel.MasterWorker.cs:157-550,551-575`、`LocalMcpTokens.cs:14-30` |
| 普通/Super/TODO 入口 | 普通新建与 Super `create_session` 走 `CreateSessionRuntimeAsync`（自动槽位+注入）；TODO 自动驾驶 `OwnerCreateTodoSessionAsync` 直接调 `SessionController.CreateAsync`（不经过槽位/注入） | `Agent.cs:731-773`、`AgentRuntime.cs:732-812`、`MainWindowViewModel.Todo.cs:207-258` |
| 完成通知与宿主注入 | Worker 回合结束（仅 auto-continue 链尾）在 `OnMasterWorkerTurnEnded` 生成 `WorkerNotice`（`seq/worker/sessionLocalId/sessionAgentId/status/success/summary/finishedAt/error`，摘要 600 字符上限），写 `notifications.jsonl` 并更新槽位 `state/lastSummary/lastError`；宿主 `DeliverPendingNoticesToMasterAsync` 串行投递（Master 必须存在/非回收/非忙碌/队列空），`Sent` 后才 `AckUpTo`；Master 缺失/忙碌保留 pending 待后续触发点重试（Worker 结束、Master 就绪、`OnTurnIdle`、队列排空）；toast + 飞书卡片（有启用渠道时） | `Send.cs:1168-1172,1229-1231,946-948,1343-1345,1381-1384`、`MainWindowViewModel.MasterWorker.cs:579-730`、`MasterWorkerCoordinator.cs:7-60,143-235` |
| 通知文件与游标 | `.wci/master-worker/notifications.jsonl`、`notifications.ack`、`wait.cursor`；`WaitAsync` 按 `_waitCursor` 从 `_history` 取 `seq>cursor` 匹配项并推进游标，否则按 ≤500ms 分片等待到超时/取消；`worker_wait` 默认立即返回（`WaitAsync(match,0)`，无通知返 `{ok:false,timeout:true,immediate:true}`），开关 `masterWorker.workerWaitImmediate`（`agents.json`，缺省 `true`，设置页 `Instant worker_wait`，关闭恢复长轮询） | `MainWindowViewModel.cs:692-693`、`MainWindowViewModel.Settings.cs:636-657`、`MainWindow.axaml:3094-3109`、`SettingsUi.cs:20,95,105,167`、`SettingsText.cs:15-16`、`MasterWorker.cs:551-575`、`MasterWorkerCoordinator.cs:70-139,176-235` |
| 权限基线 | 本地 MCP 角色令牌 primary/worker/master；`McpToolSurface.MasterCoreAsync` 要求 `caller==master`；但 `SessionController.McpRoleFor` 仅对 Master 槽返回 `master`，**主从 Worker 与普通会话都返回 `primary`**，故 Worker 使用 primary token 并继承 primary 工具面（按 `injectMcpToPrimary` 获得 tools/context/workers/todo；若启用 computer use 也会附加），仅不下发 `chatacp-master`；`McpPolicy.CanWrite` 的 worker 写限制不适用于主从 Worker。审批/写守卫为全局设置，无按角色策略；无路径 ACL/沙箱 | `SessionController.cs:191-192,320,599`、`Agent.cs:1916-1971,1950-1951,1989-2046`、`McpToolSurface.cs:653-676`、`McpPolicy.cs:21-48`、`LocalMcpTokens.cs:14-30` |
| 资源/回收/生命周期 | Master/Worker 都是普通会话，受客户端级 `sessions.maxSessions`（缺省 6）、`sessions.idleMinutes`（缺省 30 分钟，按最近使用回收）与 `SessionMemoryBudget`/`ProcessBudget` 约束；空闲 Worker 可被回收，槽位绑定保留，`worker_send`/投递路径按需恢复；应用重启内存态丢失，下次新会话前 `ReconcileBindings` 清理旧绑定；无 Worker 专属并发上限/队列/清理 UI | `Agent.cs:847-946`、`SessionController.cs:199-233`、`ProcessBudget.cs:18`、`MainWindowViewModel.MasterWorker.cs:409-434,647-675`、`MasterWorkerStore.cs:562-599` |
| 界面与可观测 | 侧栏 `sideWsGroup.mw`/`sideMwRail`/`MW` 徽章/`sideWsIcon.mw`、折叠 rail 高亮；会话行 `SlotBadge`=`Master`/`devN`，Worker 空闲 `Listening`；无独立 Worker 面板；日志类别 `masterworker`；主从视觉 token `CoaxMw*` | `MainWindow.axaml:186-194,384-430`、`CoaxPalette.cs:380-387`、`Scoped.Sidebar.axaml:477-540`、`Agent.cs:1767-1826`、`WorkspaceRow.cs:48-81` |

### 2.3 本轮基线已落地变更（`CONFIRMED`）

| 变更 | 说明 | 证据 |
|---|---|---|
| `worker_wait` 默认立即返回 | 新增 `masterWorker.workerWaitImmediate`（缺省 `true`）与设置页 `Instant worker_wait`；开启时取一条未读通知或立即返回 `immediate:true`；关闭恢复长轮询；宿主注入 pending/ack 不受影响；`chatacp-master` 工具描述同步 | 提交 `d1bf7e3`；`MainWindowViewModel.MasterWorker.cs:551-575`、`MainWindowViewModel.Settings.cs:636-657`、`MainWindow.axaml:3094-3109`、`McpBridge.cs:692-695`；设计文档 §4.4/§9.1 |
| Master 注入派活约束 | Master 注入文本追加第 3 行约束：「不要过多替Worker设计实现，只交代目标、约束与验收；优先复用空闲Worker并行派活，尽量少新建会话与worktree。」 | 提交 `f2e4597`；`MainWindowViewModel.MasterWorker.cs:137`；探针期望同步 |
| 探针写保护 + `MW0` | 探针构建运行（`--shot`/`COAX_PROBE_*`）时 `MasterWorkerStore.EnableProbeGuard()`；未登记的受保护工作区不参与槽位解析/注入/通知/落盘/建目录；仅 `master-worker` 探针临时工作区 `AllowProbeWorkspace`；新增 `MW0` 回归断言 | 提交 `6d42066`；`MasterWorkerStore.cs:64-74,169,224,340,357,396,657,670,687`、`MasterWorkerCoordinator.cs:121-137`、`Program.cs` 探针入口、`MainWindow.MasterWorkerProbe.cs:218`、设计文档 §9.5 |
| 探针覆盖现状 | 当前 `MainWindow.MasterWorkerProbe.cs` 含 30 个 `Check("MW...")` 断言（`MW0` + `MW1/MW1b/MW2/MW2b/MW3/MW3b/MW4/MW4b/MW4c/MW5/MW6/MW7/MW7b/MW7c/MW8/MW9/MW10/MW11/MW12/MW12b/MW12c/MW12d/MW12e/MW12f/MW12g/MW13/MW13b/MW90`）；设计文档 §9.5 记录 `master-worker total=31 pass=31`（含 `MW0`），§9.2 记录此前 `29/29`（文档记录，非本轮复跑） | `MainWindow.MasterWorkerProbe.cs`（`rg 'Check\("MW'` 30 处）；设计文档 §9.2、§9.5 |
| dev0 并行实施中（未验收） | 第一批优化：完成通知证据化与验收提示、`worker_delete/purge` 路径安全；本文档基线提交时尚未合入/验证 | 用户/任务同步信息；路线表 §5.3 O1/O3 标「本轮实施中/待验收」；具体代码/探针结果未在本轮检查（`UNKNOWN`） |

### 2.4 能力边界与缺口（事实 + 推断 + 未知）

| 编号 | 维度 | 事实（`CONFIRMED`，证据） | 缺口/影响（`INFERRED`，除非另标） |
|---|---|---|---|
| G1 | 真实 git worktree | 仅 `Directory.CreateDirectory` 建空目录，不执行 git，`.wci/` 被忽略，无分支/基线/差异/合并字段（`MasterWorkerStore.cs:684-691`、D-1） | 无 worktree 生命周期、分支隔离、差异统计、合并/冲突处理；Worker 需自行决定如何获取仓库 |
| G2 | Worker 权限面 | `McpRoleFor` 非 Master 一律 `primary`；Worker 用 primary token，获得 primary 工具面（`SessionController.cs:191-192,320`、`Agent.cs:1916-1971`、`McpToolSurface.cs:653-676`） | 名为 Worker 但具有 TODO 写、Workbench Worker 管理、computer use 等 primary 能力，缺最小权限；影响面未在真实宿主实测（`UNKNOWN`） |
| G3 | 路径/写入隔离 | 无路径 ACL；审批（`ApprovalAskMode`）与写守卫全局（`Agent.cs:1989-2046`） | Worker 可写主工作区或其它目录；审批无法按角色区分（安全风险需产品确认） |
| G4 | 创建参数/配置 | `worker_create` 仅 `title`/`prompt`，无 `agent?`/`model?`；无可指定审批档位（`MasterWorker.cs:258-290`、`McpBridge.cs:683-690`） | 无法按 Worker 选择 agent/模型；与设计文档 §4.4 声明不一致 |
| G5 | 批量派发/队列/TODO | 无批量创建、任务队列、优先级、Worker 并发上限（设计文档 §5 P1-1/P2-3）；TODO 自动驾驶直接走 `SessionController.CreateAsync`，不走槽位/注入（`Todo.cs:207-258`） | 无法一次性派发多任务并排队调度；TODO 自动驾驶在启用主从模式时不自动路由到 Worker，且绕过身份注入（`CONFIRMED` 代码路径，影响属 `INFERRED`） |
| G6 | 验收与合并 | 仅 Master 注入协作规则文本；通知无 diffstat/文件列表/测试结果字段；无自动验收/合并（`MasterWorker.cs:137,579-630`、`MasterWorkerCoordinator.cs:7-60`） | 验收/合并完全手工；缺少结构化证据与合并前确认/回滚保护；`dev0` 正在补 O1 中的通知证据化与验收提示（未验收） |
| G7 | 通知存储/消费语义 | `notifications.jsonl` 追加不轮转；`ack` 与 `wait.cursor` 独立，同一通知可被 `worker_wait` 读到且随后仍注入 Master；加载异常静默降级（`MasterWorkerCoordinator.cs:70-139,176-235`） | 文件无界增长；双游标可能重复处理（设计如此，是否预期需确认）；无送达重试状态/TTL/指标 |
| G8 | 清理/保留/安全原语 | 仅 `worker_delete purge=true` 且空目录才删（有界 4s 重试）；无清理租约、持有集、路径包含校验、symlink 安全体积统计、数量/体积上限（`MasterWorker.cs:465-550`、`MasterWorkerStore.cs:750-756`） | 孤立 `dev*` 目录长期保留并计入注入数量；`dev0` 正在补 `worker_delete/purge` 路径安全（未验收）；完整清理原语仍待办 |
| G9 | 工具/协议一致性 | `worker_cancel.force` 未读取；`worker_wait` 立即模式下 `timeoutMs` 不生效；`worker_send wait=true` 可能长等（`MasterWorker.cs:292-390,439-463,551-575`、`McpBridge.cs:692-699`） | 调用方误用参数/超时；需统一 schema 与语义 |
| G10 | SSH 远端 | `BuildSessionMcpServers` 的 SSH 分支仅下发 `chatacp-todo`，不含 `chatacp-master`（`Agent.cs:1922-1931`）；存储注释称走 `WorkspaceStore`（`MasterWorkerStore.cs`） | SSH 下 Master 无法使用主从工具面；远端路径/通知/发现未实测（`UNKNOWN`，设计文档 §9.4/P2） |
| G11 | 资源/回收 | Master/Worker 共享 `sessions.maxSessions`（缺省 6）与空闲回收；Worker 无独立配额（`Agent.cs:847-946`、`SessionController.cs:199-233`） | Worker 数量挤占普通会话上限；空闲回收后 `worker_list` 状态可能为 `reclaimed`，调用方需了解按需恢复语义 |
| G12 | UI/可观测 | 只有侧栏徽标、会话行状态、toast、飞书、`masterworker` 日志与 `worker_list`；无 Worker/任务面板（设计文档 §4.6、§5 P1-3） | 用户无法查看各槽位目录占用、分支状态、保留策略或批量清理；跨 Worker 汇总缺失 |
| G13 | 持久化并发 | `MasterWorkerStore` 用进程内 `Gates` 锁；`WorkspaceStore` 注释远端无跨进程锁；`AppendText` 本机 `FileStream` 追加非原子（`MasterWorkerStore.cs:76-77`、`WorkspaceStore.cs:13-20,81-97`） | 多实例/崩溃时可能并发写或半行 JSONL；无文件锁/校验修复策略 |
| G14 | 命名/计数口径 | `CountDevDirectories` 统计 `dev*` 前缀任意目录；槽位编号/发现只认 `dev<数字>`（`MasterWorkerStore.cs:261-279,693-712`） | 手工建立 `dev-foo` 等目录会计入注入数量但不成为槽位 |
| G15 | 真实环境验证 | 设计文档 §9.4 列未验证 SSH、浅色主题、真实鼠标右键、真实大模型空目录行为；探针依赖 mock 指令；本轮未跑构建/探针（§6） | 真实模型是否遵循角色/路径约束无自动化证据（`UNKNOWN`） |
| G16 | 任务实体/控制面缺失（OpenBot 对照） | 仅有槽位/会话与通知，无 `ChannelTask` 式 taskId/parentTaskId/rootTaskId/owner/revision/expectedResult/依赖/资源锁/子任务状态；无 Stop/Resume/Reassign/Archive/Restore 控制（`MasterWorker.cs:255-550`、`MasterWorkerCoordinator.cs:7-60`） | 无法表达同一任务的多次派发/转移/暂停/恢复与修订失效；后续控制面与持久队列需要任务实体作为承载（`INFERRED`） |
| G17 | 来源可信标记/受控委派缺失（OpenBot 对照） | Master 注入通知是宿主消息可见，但 `worker_send`/任务指令没有显式来源标签与「非用户消息」标识；没有 person-started/owner 权限门控或受控的 `assign/transfer/reply/result` 工具；协议只有六个工具（`MainWindowViewModel.MasterWorker.cs:157-180`、`McpBridge.cs:683-699`） | Agent 生成文本与用户指令的边界缺少结构化标记；Worker 直接派活/转派没有预算与来源约束（`INFERRED` 风险） |
| G18 | 共享任务历史/有界上下文缺失（OpenBot 对照） | 每个会话独立 ACP transcript；Master/Worker 间仅靠通知与 `worker_send`；无 canonical 任务事件日志、摘要、每 Agent `through_sequence` 上下文游标或 `historyScope` 过滤 | 缺共享任务状态真相与可审计历史；跨会话上下文只靠注入片段，后续多 Worker/长任务可能丢上下文或超预算（`INFERRED`） |

## 3. 可借鉴机制（Cursor 与 OpenBot）

> Cursor 证据来自 `2027-01-01-cursor-multi-agent-vs-coax-master-worker.md` 的只读静态核对与 REA 分析（位置格式 `文件 @行:列（offset 字节偏移）`，REA evidence id 见 §7.1）。OpenBot 证据来自 `2027-01-01-openbot-multi-bot-collaboration.md`（仓库 commit `042aaf61ea143cf5bb8299d813d549e659956258`，路径相对 OpenBot 仓库根）。REA 对巨型 `engine.cjs`/`chat-engine.cjs` 未完成全量分析，六文件结构图仍有 1776 个未选中文件——未命中不等于不存在（`UNKNOWN`）。

### 3.1 Cursor：会话内 subagent / Task 体系（`CONFIRMED` 结构/字段；运行时 `UNKNOWN`）

- `TaskMode = UNSPECIFIED / AGENT / PLAN`；`CustomSubagent` 字段含 `full_path,name,description,tools*,model,prompt,permission_mode,is_background,plugin?,marketplace?,plugin_id?,marketplace_id?,force_default_model,source?`（`molten/dist/engine/engine.cjs` @69:128467 / offset 552653）。`CONFIRMED`
- 权限 `SubagentPermissionMode = UNSPECIFIED / DEFAULT / READONLY / AGENT_ONLY`；环境 `SubagentExecutionEnvironment = UNSPECIFIED / LOCAL / CLOUD`；后台原因 `SubagentBackgroundReason = UNSPECIFIED / AGENT_REQUEST / USER_REQUEST / QUEUED_FOLLOW_UP`（`engine.cjs` @69:128065 / offset 552251 附近）。`CONFIRMED`
- 后台任务完成原因：`TASK_FINISHED / TASK_PROGRESS / WORKER_REPARENTED / WORKER_MESSAGE / WORKER_NEEDS_ATTENTION / PROJECT_SESSION_MESSAGE`；`out/main.js` @91:165876（offset 1135904）同样存在。`CONFIRMED`
- 会话状态含 `subagentStates / subagentThreads / subagentRunsByParentToolCallId / communicateUpdateStatesByParentToolCallId / subagentStateRefs / usesSendMessage`（`engine.cjs` @52:208/372/532、@69:341840）。`CONFIRMED`
- 可借鉴：`READONLY`/工具白名单/前后台与完成原因分类；不移植完整 subagent 体系与云端执行路径（`INFERRED`）。

### 3.2 Cursor：Projects / Team 协作层（`CONFIRMED` 开关/文案；可用性 `UNKNOWN`）

- 多个 Projects/团队特性开关默认 false：`project_agent_team_store`、`project_coordinator_side_chats`、`project_coordinator_worker_rows`、`project_local_worker_improvements`、`project_proof_requirements`、`project_reply_threads`、`project_worker_side_chats`、`projects_external_task_board` 等（`workbench.glass.main.js` @62:182062 / offset 638176 起）。`CONFIRMED`
- 存在 `isProject`、`ownedByTeammate`、`isReadOnlyForViewer`、`isInSharedProject`、`sharedProjectRootId`、`subagentParentId`、`subagentTypeName`、`isSideChat` 等判断；`agent.v1.ThreadReply { message_id, root_id }` 等线程结构（`workbench.glass.main.js` @601:13322、@20285/20287、@66:519581 等）。`CONFIRMED`
- 判断：Projects/Team/cloud 多为默认关闭且依赖账号/后端，与 COAX 本地/SSH 单机多槽位定位偏离；只吸收 proof（验收证据）、ownership、readonly、reply/thread 等数据模型概念，不整体移植（`INFERRED`）。运行时放量与后端行为 `UNKNOWN`。

### 3.3 Cursor：执行环境与工作树治理（`CONFIRMED` 结构/代码；运行时强制 `UNKNOWN`）

| 机制 | 证据 | 可借鉴点 |
|---|---|---|
| 会话环境三态 `local / worktree / cloud` 与已有 worktree 选择 | `new-agent-pane-DWDO5n3I.js` @11:6475、@11:18921–20228、@11:21336、@11:25895、@11:34850、@11:36099、@11:37271 `CONFIRMED` | 可选环境覆盖（COAX 保持自动路由为主，克制引入） |
| 托管 worktree 环境字段：`type:"worktree"`、`worktreePath`、`ownership`（缺省 `"unknown"`）、可选 `worktreeId`、`sourceRepoRootPath`、`sourceEnvironment`、`retentionPolicy`、`status`、`carriedChanges:{baseCommit, tree}` | `out/main.js` @591:517742–518050（offset 3460133 起）`CONFIRMED` | 槽位治理元数据（O2）与真实 worktree 元数据基础 |
| 管理设置页：按 `sourceRepoRoot` 分组、关联活跃 agent、创建/最近访问时间、`Grove isn't serving this worktree`/`Unavailable` 状态、移除/删除、空态 | `managed-worktrees-settings-CdI4N6Sf.js` @2:1872、@2:2256 `CONFIRMED`（UI 代码/字符串） | 托管管理页（O13）与状态展示 |
| 管理 RPC：`managedWorktrees` 的 `list/remove/limits/setLimits`；默认 `{maxCount:25, maxTotalSizeGb:50}`，校验范围 `1–500` / `0–1000` | `managed-worktrees-rpc-CWCUejyn.js` @2:172–258（offset 556）`CONFIRMED` | 数量/体积上限参考（COAX 需结合 `maxSessions` 缺省 6 调整） |
| 清理服务：单 `activeLease`（`leaseId/owner/reason/startTime`）、`heldWorktrees`（按 owner 的 `worktreePaths/pending`）、`reportHeldWorktrees/getHeldWorktrees`、IPC 断开 `releaseCleanupLeasesForOwner`；`worktreeSizeWalk` 区分符号链接/目录、跳过 `.git`；路径包含校验 `worktreePathContainment` | `out/main.js` @674:30113 起至约 offset 4097555 `CONFIRMED`（主进程服务代码） | 清理安全原语（O3）；是否实际强制 `UNKNOWN` |
| Grove 客户端 `GROVE_RECLAIM_VERSION` / `GROVE_WORKTREE_CAPABILITIES`；排除 `.cursor/worktrees`、`.cursor/agents` 扫描并保护 `.cursor/retention-policy.json` 等；`worktree-limits.json`、`engine.unfinished-worktree-creates` | `grove-client.cjs` @2:5046（offset 5443）、@61:6802–7855；`host.cjs` @28:13076、@72:58376 `CONFIRMED` | 回收/回退/保留策略与活性任务思路（具体行为 `UNKNOWN`） |
| 埋点：`worktree.create_ms / create_failed / send_wait_ms / remove_attempt / grove_fallback_ms / grove_reclaim / grove_reattach` | `out/main.js` 字符串 `CONFIRMED` | 结构化观测指标（O11） |

### 3.4 Cursor：调度、通知与默认偏好（`CONFIRMED` 字符串/默认值；运行时策略 `UNKNOWN`）

- 主进程默认偏好：`newAgentDefaultEnvironment:"last-used"`、`projectCoordinatorEffort:"low"`、`projectAgentPlacement:"takeover"`；环境候选 `["last-used","cloud","local","new-worktree","shared-pool","remote-control"]`；存在 queue/steer/stop-and-send 发送模式字符串（`host.cjs` @12:40422 附近 offset 168227/173382）。`CONFIRMED`
- 默认上限 `maxCount=25`、`maxTotalSizeGb=50`；`worktree-limits.json` 由主进程管理。`CONFIRMED`
- `BackgroundTaskCompletionReason` 含 `TASK_PROGRESS`、`WORKER_MESSAGE`、`WORKER_NEEDS_ATTENTION`、`WORKER_REPARENTED`、`PROJECT_SESSION_MESSAGE`；`SubagentBackgroundReason` 含 `QUEUED_FOLLOW_UP`（`engine.cjs` @69:128065、`out/main.js` @91:165876）。`CONFIRMED`（枚举存在）
- 可借鉴：进度/需关注/排队跟进通知类型与 Worker 并发/队列语义（O6/O7）；具体交互与调度策略 `UNKNOWN`；不照搬云端/Project 后端。

### 3.5 OpenBot：多 bot 协作机制（源码静态证据，未运行）

> OpenBot 仓库 commit `042aaf61ea143cf5bb8299d813d549e659956258`（`2027-01-01 12:57:15 +0100`，提交说明 `build(nix): install OpenBot 0.99.0 (#47077)`）。只读浅克隆已删除，未入库；下称 `channels.md` = `docs/architecture/channels-and-messaging.md`。`README.md:36-53` 给出共享频道、单任务 owner、显式委派、共享历史、Stop/Resume/Reassign/Archive/Restore、FIFO 队列带暂停/恢复/取消/崩溃安全持久化、agent 间消息/回复/反应/受管文件传输等产品宣称；以下用源码/契约/schema 逐项核对。

#### 3.5.1 共享频道与显式任务模型（`CONFIRMED` 代码/契约/schema；UI 表现 `UNKNOWN`）

| 观察 | 证据 | 级别 |
|---|---|---|
| 频道是独立共享空间（单一 host、purpose、成员 Agent、lead、关联 Agent 会话）；成员资格决定谁可接工作；频道管理走侧栏菜单 | `channels.md:414-421`；`src/backend/channel-service.ts` | `CONFIRMED`（文档/源码）；权限运行时 `INFERRED` |
| 频道状态由 `ChannelStore` 存 SQLite：`projection_channels`、`projection_channel_messages`、`projection_channel_tasks`、`projection_channel_assignments`、`projection_channel_contexts`、`projection_channel_summaries`、`projection_channel_reads`；事件经 `commit/update` 写 `database.dispatch`，`operationId` 命令结果幂等 | `src/backend/migrations/0018-channels.ts:7-50`；`src/backend/channel-store.ts:1912-1970`（`commit`）、`:2280-2285`（`update`）；`channels.md:424-434` | `CONFIRMED` |
| 任务实体 `ChannelTask`：`id/channelId/parentTaskId/rootTaskId/ownerAgentId/requestMessageId/instruction/attachmentDraftIds/expectedResult/sourceMessageIds/dependencies/resources/state/revision/assignmentCount/error`，可选 `seenDependencies/historyScope/unexpectedStop/failure`；状态 `queued / running / waiting / paused / completed / failed / cancelled` | `packages/contracts/src/ipc-chat-channels.ts:172-196`；`channels.md:446-453` | `CONFIRMED` |
| 所有权：每条任务至多一个 `ownerAgentId`（或 null）；`channel_assign` 建子任务但调用方保持 root/parent 所有权，只有 `channel_transfer` 改 owner；根任务 `assignmentCount` 统计自动分配次数 | `channels.md:543-570`；`src/backend/channel-service.ts:4930-5018` | `CONFIRMED` |
| owner 路由：显式 recipient/mention、引用来源、唯一开放任务、单成员频道等确定性优先；其余用 lead 轻量路由会话按成员角色/领域选 `agentIds`；设置/任务变化标 stale 重跑；`@everyone`/typed `@Name` 直接分派 | `channels.md:470-541`；`src/backend/channel-service.ts:1130-1355,1980-2045` 附近 | `CONFIRMED`（源码/文档）；路由模型质量 `UNKNOWN` |
| 并发预算：频道默认 `CHANNEL_PARALLEL_LIMIT=2`（可配 1..8，`parallelLimit`）；根请求自动分配默认 `CHANNEL_ASSIGNMENT_LIMIT=8`（可配 1..64，`assignmentLimit`）；达上限会暂停活动任务并给用户 Continue/Reassign 选择，防无限交接 | `packages/contracts/src/ipc-chat-channels.ts:22-45`；`src/backend/channel-service.ts:4854-4875`；`channels.md:543-570` | `CONFIRMED`（常量/拒绝分支） |

#### 3.5.2 委派 / 转移 / 回复 / 结果与来源可信标记（`CONFIRMED` 源码/文档；防注入实效 `INFERRED`）

- 频道工具：`channel_history`（分页读历史）、`channel_assign`（委派子任务，调用方保持 owner，结束回合等待）、`channel_transfer`（移交整个任务并结束回合）、`channel_result`（仅在共享频道发一次最终结果并结束回合）、`channel_reply`（对另一成员消息做短回复，每次请求最多 2 条、单条 ≤2000 字符）、`channel_cancel`（仅人要求时取消自己拥有的运行）、`channel_remember/forget_memory`、成员/指令/routine 管理（多标 `PERSON_ONLY`）。`src/backend/channel-tools.ts:24-160`、`src/backend/channel-replies.ts:4-9`。`CONFIRMED`
- `channel_assign/channel_transfer` 必须提供 `recipientAgentId`、`task`、`expectedResult`、`sourceMessageIds`，可带 `resources`（`browser` / `workspace:<abs path>` 锁）与 `dependencies`；拒绝给自己、非成员、已有同请求活跃/已完成任务（除非显式依赖已完成任务作后续步骤）、依赖成环、失败子任务未用 `replacesTaskIds` 处理。`src/backend/channel-service.ts:4800-4965`、`channel-tools.ts:13-23,47-57`。`CONFIRMED`
- 语义：`assign` 生成新任务 `parentTaskId=当前任务`、`rootTaskId` 沿用根、新任务加入父任务 `dependencies`、根任务 `assignmentCount+1`；`transfer` 复用当前任务、改 `ownerAgentId`、指令/预期结果/来源/依赖、`state=queued`、`revision+1`；两者在任务事务里写 handoff 消息（`agent` 作者、引用首个 source message 作为 replyTo）并 `wake` 调度。`src/backend/channel-service.ts:4930-5018`。`CONFIRMED`
- `channel_reply` 构造 reply task（`requestMessageId` 前缀 `channel-reply-`，作为子任务加入调用方任务依赖，调用方 `waiting`）；拒绝 ack-only、流式消息、回复自己/用户消息、超每请求 2 条限制；reply task prompt 明确「不是用户消息、不是 assignment、只能回答」，且不能再调用 `channel_reply/channel_assign/channel_transfer/channel_cancel/channel memory/channel management`。`channel-replies.ts:9-82`、`channels.md:699-732`。`CONFIRMED`
- 来源可信标记：`send_to_channel` 由 Agent 发起时以 `agent:<agentId>` 为作者，任务指令前缀 `Request from OpenBot teammate <name> (<agentId>)`；handoff/回复任务明确标注不是用户消息；频道任务内 `send_to_channel` 被拒，改用 `channel_assign/channel_transfer`；外部会话发往频道的请求在完成/失败/取消/暂停时经 `ChannelRequestReturns` 向发起 Agent 回流结果或阻塞说明。`channels.md:583-657`、`src/backend/channel-request-returns.ts:37,123,186,256`、`channel-service.ts:1502-1556`。`CONFIRMED`；防 prompt injection 实效 `INFERRED`。
- 权限门控：频道管理工具要求任务请求原始作者是人类或调用者拥有 owner/admin 权限；routine/Agent handoff 发起的请求默认无权修改频道或取消其他 run。`channels.md:666-697,739-758`、`channel-tools.ts:90-160`、`agent/channel-agent-tools.ts`。`CONFIRMED`（分支）。

#### 3.5.3 共享历史与有界上下文（`CONFIRMED` 源码/文档）

- 共享 canonical transcript：`projection_channel_messages(channel_id, message_id, sequence, message_json)`，消息稳定 id + per-channel sequence；`ChannelMessage` 含 `author{kind:member/agent/coordinator,id,name}`、`taskId`、`superseded`、`message`；任务结果/回复/附件引用进入同一历史；旧消息改/删时摘要与上下文可回退旧版重建。`migrations/0018-channels.ts:13-22`、`ipc-chat-channels.ts:198-206`、`channel-store.ts:2247-2277`。`CONFIRMED`
- 每轮上下文包由 `ChannelHistory.prepare` 组装限长：`CONTEXT_CHARACTERS=120_000`，transcript 25%（`TRANSCRIPT_SHARE=0.25`），重复任务指令 ≤2,000 字符，摘要目标 12,000/8,000 字符；近期消息超 75%（`AHEAD_SHARE=0.75`）后台生成摘要保留近半；`channel_history` 页 ≤24,000 字符、单消息 ≥16,000 截断并提示 `messageId+offset` 续读；摘要仅参考、请求消息始终进 `Referenced messages`；每 Agent 在 `projection_channel_contexts` 记录 `session_id/through_sequence/summary_version` 投递游标。`src/backend/channel-history.ts:51-83,274-320,511-553`、`migrations/0018-channels.ts:39-48`、`channels.md:850-860,910-970`。`CONFIRMED`
- `historyScope`：`send_to_channel` 支持 `after/before/taskIds/excludeTaskIds`（最多 `CHANNEL_HISTORY_SCOPE_RUN_LIMIT=50`），解析到 root task id 写入任务 `historyScope`；`channel-history-scope.ts` 在文本进入模型前过滤（扫描上限 2,000 条，超限给 `olderCursor`）；scope 不影响其他任务正常上下文；限制：继续同一 provider 会话时上下文仍可能保留更早请求文本，文档建议完全隔离审计用新成员/新会话。`channel-history-scope.ts:13,35-167`、`ipc-chat-channels.ts:163-170`、`channels.md:612-629,948-960`。`CONFIRMED`
- side threads：同一 `projection_channels` 行通过 `channel_json.parentChannelId` 关联父频道，独立消息/任务/游标/摘要/已读；父频道设置读取时合并、线程不能改设置；归档/恢复随父传播，删除先停工作再擦除。`channels.md:864-907`。`CONFIRMED`（文档/结构）；UI `UNKNOWN`。
- 摘要/上下文后台模型生成；provider compaction 80% 上下文窗口触发或轮次前预估超 80% 先压缩；连续压缩无效/失败则停并在频道提示。`channels.md:910-934`、`channel-history.ts:511-553`。`CONFIRMED`。

#### 3.5.4 bot 间消息、回复、反应、文件（`CONFIRMED` 结构/分支；部分 `UNKNOWN`）

- `openbot.send_message`：`recipientAgentIds` 1..32、`text` ≤100,000、可选 `paths`（≤10 本地路径）、`replyToMessageId`、`newThreadTitle`（单收件人新线程）、`expectsReply`（默认 true，false 为单向更新）；channel 任务内会被路由规则限制，改用频道工具。`src/backend/openbot-tools.ts:1041-1052`、`agent/openbot-tool-router.ts:3481-3482`、`docs/openbot-mcp.md:69`。`CONFIRMED`
- `QueueDelivery`：`messageId/recipientAgentId/sender{user|agent|routine}/text/attachments/replyToMessageId/status/position/turnId/error/createdAt/expectsReply/steerFallback`；`isTeammateRequest` 与 `isQueuedAgentReply` 区分「需回复的 Agent 请求」与 `expectsReply=false` 回复；`QueueDeliveryStatus` 含 `queued/starting/running/completed/failed/interrupted/cancelled`。`packages/contracts/src/ipc-queue.ts:8-16,35-77,131-167`、`mailbox-store.ts:191-221`。`CONFIRMED`
- 频道消息支持 `replyToMessageId`、`attachmentDraftIds`、`voiceRecordingDraftId`；`ChannelMessage.message` 为 `ConversationMessage` 保存附件；`send_to_channel` 带 `paths` 由 `MailboxStore.commitChannelAttachments` 提交并在失败时回滚草稿；handoff/task 可复制源消息附件，`channel_history` 可按 `attachmentId` 取文件路径/内容。`ipc-chat-channels.ts:289-306`、`channel-service.ts:1101-1125,1258-1262,1520-1544,2520-2525`、`mailbox-store.ts:1400-1480`、`channels.md:583-591,850-860`。`CONFIRMED`；跨主机文件/大文件限制 `UNKNOWN`。
- 回复/反应：`ConversationMessage` 含 `replyToMessageId`、`reaction`、`reactions`；`projection_reactions(agent_id,message_id,emoji,actor_kind,actor,updated_at)`；`AgentService.setMessageReaction` 可在 AI 已完成消息上设置；Agent 工具 `react_to_user_message` 仅允许对当前用户消息加一个 Unicode emoji；频道服务/store/history 未搜到 reaction 分支 → **频道消息 reaction 完整接线为 `UNKNOWN`**。`ipc-conversation-messages.ts:256,357,365-366`、`migrations/0008-baseline.ts:176-218`、`database/mailbox-projection.ts:303-335`、`agent-service.ts:13789-13830`、`openbot-tools.ts:1022-1028`。`CONFIRMED`（通用消息反应/工具存在）；频道 reaction `UNKNOWN`。
- README 宣称 agent 间消息/回复/反应/图片/受管文件传输；存在 `attachment-gateway.ts`、`attachment-files.ts` 等受管附件/路径/符号链接保护文件；完整协议细节未逐行追踪 `UNKNOWN`。`README.md:45`。`CONFIRMED`（文件存在）。

#### 3.5.5 FIFO 持久队列与暂停/恢复/取消/重启恢复（`CONFIRMED` 数据/恢复分支；通用队列 pause `UNKNOWN`）

- 数据模型：`projection_mailbox_messages`、`projection_deliveries(delivery_id, message_id, recipient_agent_id, status, turn_id, error, created_at, delivery_json)`、`projection_queue_state(agent_id, paused, metadata_json, last_event_sequence)`；`pausedAgentIds` 对应 `paused=1`。`migrations/0008-baseline.ts:176-218`、`database/mailbox-projection.ts:220-335`、`mailbox-store.ts:463,564,7361,7525-7616`。`CONFIRMED`
- 启动/重启恢复：`MailboxStore.initialize` 从 DB `readMailboxState()` 读 legacy/当前状态并规范化、保留 queued edit 草稿并清理过期草稿；`restoreQueued` 将 `starting` 投递改回 `queued`（清 `turnId/error`）；`requeueFailed`/`requeueRefused` 将失败/拒绝改回 `queued`；`DrainScheduler` 有 `#recoverIdleLane`/`orphanedDeliveryRecovery` 恢复中断 lane；`restartedResult`/`interrupted` 标记重启时未完成工作并生成重启说明。`mailbox-store.ts:691-747,5976-6080,6703-6746`、`agent/drain-scheduler.ts:568-581,1179-1217,2380-2440`、`channels.md:135-152`。`CONFIRMED`
- FIFO 排序：`compareQueueOrder` 依次按 `queueOrder`、`createdAt`（localeCompare）、`id` 升序；`#queuedFor(agentId)` 只取 `queued` 按序排序；`nextQueued(agentId, taskId)` 在 lane 内取首个允许启动的投递；`reorderQueue` 按传入 id 重写 `queueOrder`，持久化失败回滚；`QueueControls.reorder` 对 channel 投递不可用普通队列重排。`mailbox-store.ts:7349-7355,3756-3760,3540-3557,5825-5870`、`agent/queue-controls.ts:226-258`。`CONFIRMED`
- 控制：`QueueControls.cancel` 对 channel assignment 拒绝（要求频道任务控制），否则 `MailboxStore.cancel`（queued 投递置 terminated/interrupted）并唤醒 drain；`update/edit` 支持编辑排队消息与附件草稿（10 分钟编辑 hold），`steer` 将排队消息注入运行中 turn 或回退队列；无直接反应关联。`agent/queue-controls.ts:85-98,114-197,199-224,261-360`、`ipc-queue.ts:8-16,170-200`。`CONFIRMED`（分支）；运行时并发一致性 `INFERRED`/未实测。
- **暂停/恢复边界**：README 宣称 FIFO 队列有 pause/resume；数据层有 `projection_queue_state.paused`/`pausedAgentIds`，但本轮在 `QueueControls` 仅找到 cancel/edit/update/reorder/steer，在 `mailbox-store` 中 `pausedAgentIds` 只见初始化/删除/序列化与写入投影，未找到活跃的 `pause`/`resume` 队列控制调用。**频道任务**的 Stop→`paused` 与 Resume→`queued` 控制明确（§3.5.6）。`README.md:44`、`queue-controls.ts:85-360`、`mailbox-store.ts:463,4219,7361,7525-7616`、`mailbox-projection.ts:303-335`。队列字段/文档 `CONFIRMED`；**通用队列 pause/resume 运行时入口与行为 `UNKNOWN`**；频道任务 pause/resume `CONFIRMED`。
- 等待原因：`QueueSnapshot` 带 `hold` 与 `channelRequests`；`QueueHold` 含 `channel-task/provider-restart/sign-in/turn-limit/agent-busy/one-turn/server-busy`；`ChannelTaskWait` 含 `agent-busy/channel-full/resource/agent-working/queue-held/service-silent`；`ANALYTICS.md:188` 有 `queue_wait_ms` 等指标。`ipc-queue.ts:170-250`、`ipc-chat-channels.ts:247-260`。`CONFIRMED`（契约/字段）；调度策略部分 `INFERRED`。

#### 3.5.6 Stop / Resume / Reassign / Archive / Restore 控制（`CONFIRMED` 源码/契约）

- `ChannelCommand`：`stop | resume | reassign | cancel`（带 `taskId`、`recipientAgentId`）以及 `archive`/`restore`、`set-retry`、`set-parallel-limit`、`set-assignment-limit`、`retry-now/pause-retry`、`send`、`request`、`read` 等；每条带 `operationId`，`ChannelStore.commit` 以 `channels:<operationId>` 做幂等命令结果。`ipc-chat-channels.ts:275-315`、`channel-store.ts:1912-1970`。`CONFIRMED`
- `stop`：对选中任务及后代未停者置 `state=paused`、`revision+1`、`error=channelTaskStopped`、保留 `assignmentCount`、清 `retry`、`interruptTasks` 中断运行回合、`#stopSelfStartedWork` 停本人自启工作并 `wake`；`resume`（UI Continue）：分支可恢复任务置 `state=queued`、`error=null`、`revision+1`、`assignmentCount=0`、保留 owner，中断/清理旧运行后 `wake`。`channel-service.ts:1371-1410`、`packages/i18n/src/messages/en/channel.ts:21-33`、`channels.md:1052-1058`。`CONFIRMED`；并发边界 `INFERRED`。
- `reassign`：目标须为频道成员；只改选中任务 `ownerAgentId=recipient`，分支中 `paused/failed` 回 `queued`（`branchWithoutReplacedWork` 不替换已由人替换的分支）；`revision+1`、`assignmentCount=0`、清 `retry/error`、中断旧任务并 `wake`。`channel-service.ts:1371-1410`、`channels.md:566-570`。`CONFIRMED`
- `cancel`：只接受 `paused`/`failed` 选中任务，取消其 root 下全部后代（`descendants`）、清理未确认启动的 assignment、停自启工作；运行中任务不能直接 cancel（需先 stop/失败或工具 `channel_cancel`，后者仅人要求且拥有该 run 时取消整个 run 未完成任务，拒绝他人 run/自身 task/已结束/被其他开放 run 依赖）。`channel-service.ts:1371-1379`、`channel-tools.ts:70-74`、`channels.md:684-697`。`CONFIRMED`
- `archive/restore`：归档前若频道或子线程有 `running` 任务则拒绝（`channelArchiveRunning`）；归档将频道/线程所有未完成任务置 `paused`、清 `retry`、`revision+1`、保留/中断工作；恢复取消归档；两者不改成员/关联会话；恢复时给无错误暂停任务补 stop 原因；永久删除先停工作再擦除，删除被拒则什么都不删。`channel-service.ts:1019-1057`、`ipc-chat-channels.ts:289-292,150-152`、`channels.md:454-456,864-890,1052-1056`。`CONFIRMED`；UI 是否完整暴露 `UNKNOWN`。
- 重试/门控：`retry-now`/`pause-retry` 仅对 `waiting` 且 `retry.at` 非空、revision 匹配任务生效；`parallelLimit`/`assignmentLimit` 可调，降低并发只让运行中任务自然完成、不杀任务；`set-retry` 切换 wait/backup/lead 规则。`channel-service.ts:1061-1100,1360-1370`、`ipc-chat-channels.ts:280-283`、`channels.md:543-570`。`CONFIRMED`
- 人工/Agent 控制分离：`channel_cancel` 要求 person-started 与所有权检查；停止/继续写 `channel-change` 注记或事件，但模型上下文用 `stoppedTasks` 列表告知成员已停止/取消任务，避免 lead 误等。`channels.md:688-740`、`channel-service.ts:4507-4600` 附近。`CONFIRMED`

#### 3.5.7 隔离 / 并发 / 通知 / 权限（`CONFIRMED` 代码/文档；OS 强隔离 `UNKNOWN`）

- 每 Agent 独立 session/conversation/local workspace；频道为每个 `(channel, agent)` 对创建独立执行线程：`projection_channel_contexts(channel_id,agent_id,thread_id,session_id,through_sequence,summary_version)` 是 `ConversationRuntime` side thread，不替换 Agent 主会话、不增导航条目。`README.md:36-38`、`migrations/0018-channels.ts:39-48`、`channels.md:460-470`。`CONFIRMED`
- Lane 隔离：频道投递按 `channelLane(channelId)` 分 lane（前缀 `\u0001channel:`），与主聊天/其他频道分离；同一 Agent 同一频道只跑一轮，可跨频道并行；`channelTurnLimit(agentId)=max(1, agentTaskLimit - runningTasks(agentId))`，默认 `agentTaskLimit=4`（`AGENT_TASK_LIMIT_DEFAULT`）；provider `concurrentTurns=false` 全串行，主 lane 在频道活动时被 hold。`mailbox-store.ts:581-583,1769-1811`、`drain-scheduler.ts:562-585,632,770-783`、`packages/contracts/src/ipc-agent-tasks.ts:16`、`channels.md:760-783`。`CONFIRMED`；吞吐 `INFERRED`/未实测。
- 资源锁：任务可声明 `resources: ["browser" | "workspace:<abs path>"]`（≤64 项，workspace 规范化）；调度仅对声明的 browser 或包含关系工作区路径串行，未声明/`none`/`host` 不保留；等待原因给出 `resource` 及持有者/文件夹名；跨频道也检查资源冲突。`channel-service.ts:4880-4889`、`ipc-chat-channels.ts:247-260,186-187`、`channels.md:777-807`。`CONFIRMED`；真实锁效果 `INFERRED`。
- 频道文件夹/隔离记忆/浏览器限制：频道最多 8 个 host 文件夹，经 `withFoldersOfChannel` + `effectiveAgentFolders` / `ThreadLifecycle.withThreadFolders` 只附加给频道线程；**文档 caveat**：某些 provider 进程服务 Agent 全部线程且进程 key 带可写根，Workspace only 进程可能跨线程写入频道文件夹（不称完全隔离）；频道 `isolated` 默认关，开启后 Agent 在频道用 `channel_remember` 写频道记忆且拒绝带 `memoryId` 修改私有记忆；频道 `browser` 规则（全员/无/指定 Agent）限制其他成员调用浏览器。`workspace-sandbox.ts:35-50`、`thread-lifecycle.ts:1554-1566`、`channels.md:979-984,985-1000`、`channel-memory-store.ts`、`channel-agent-tools.ts`、`channel-history.ts:51-69`。`CONFIRMED`（逻辑/文档/caveat）；OS 强隔离 `UNKNOWN`。
- 通知：`newChannelReplies` 只在 `openTasks=0`、最新消息是 Agent 且 streaming 结束、频道有未读时生成一条回复通知（多 Agent/多消息不重复）；`newChannelStops` 从 `stoppedWork`/`failedWork` 按 agent 最新时间比较生成停止/失败通知；`channelReplyNotifications` 受全局 level（`all` 才通知频道）、Agent 通知开关与 per-agent level、`allows` 过滤；归档频道不通知。`packages/team-client/src/channel-notifications.ts:30-118`、`channels.md:123-180`。`CONFIRMED`（客户端逻辑/文档）；推送端到端 `UNKNOWN`。
- 停止/失败标记带 revision：非用户 Stop 的 provider 退出/重启写 `unexpectedStop{revision,at}`，后续改动 revision 的 Stop/Continue/Reassign/Cancel 使其失效；失败写 `failure{revision,at}`，Resume/Reassign/Cancel 使其失效；summary 暴露 `stoppedWork/failedWork`。`channels.md:135-180`、`channel-service.ts:3305`、`channels.md:1052-1056`。`CONFIRMED`
- 提醒/去重/在场：Pending request（问题/审批/浏览器接管/sign-in）15 分钟提醒一次、4 小时再提醒一次（最多两次）；同一服务器 10 分钟内到期请求合并；应用焦点/静音/其他设备 30 秒内操作/手机 Live Activity 可见等抑制推送；桌面/web 去重；频道侧线程通知可选 `push-notification-threads-v1`。`channels.md:94-120,284-318`、`request-reminder-service.ts`、`packages/team-client/src/request-reminders.ts`。`CONFIRMED`（文档/路径）；实际推送时序/平台行为 `UNKNOWN`。
- 权限层级：Agent 默认 Full access（可改文件/跑命令/用网络），可设 Workspace only 或 Ask first（取决于 provider/OS）；频道内屏幕捕获即使 Full access 也总询问并说明原因；成员/lead/owner/admin 规则、person-started 工具限制、reply task 禁改频道、`send_to_channel` 仅外部会话可用、Agent 消息来源前缀（§3.5.2/3.5.7）；MCP/远程访问按账号/服务器角色与 key 开关。`README.md:20-23`、`channels.md:825-827,739-758,416-418`、`docs/openbot-mcp.md:69-86`。`CONFIRMED`（文档/分支）；实际 provider 强制与平台差异 `UNKNOWN`/`INFERRED`。
- 脱敏/旧端协商：模型文本经 `redactModelText`（频道 Agent 消息/回复/note 统一 mask）；通知预览提取首句/标题、隐藏代码块/表格/标题/邮件头并脱敏；不同权限成员可见字段不同；频道功能按 Team API capability（`channel-attention-v1`、`channel-stopped-work-v1`、`channel-threads-v1`、`channel-parallel-limit-v1` 等）向旧客户端隐藏/降级。`channels.md:90-94,123-180,559-563,608-609,739-758,889-900`、`ipc-chat-channels.ts:9-32`、`ANALYTICS.md:133`。`CONFIRMED`（文档/调用点/契约）；脱敏完整性/跨端运行时 `UNKNOWN`。

### 3.6 三方定位差异与保留的 COAX 优势

| 机制族 | 定位 | 对 COAX 的处理 |
|---|---|---|
| OpenBot | 本地优先的完整多 Agent 聊天/团队协作产品：共享频道、side threads、多端、Team API、插件/市场、持久 mailbox、移动推送；体量大 | 只吸收**任务与控制不变量**（显式任务/所有权/修订、可信来源、有界共享历史、持久 FIFO/恢复、任务控制、隔离/资源/通知）到本地单用户/SSH 的 COAX MW；不复制共享频道 UI/多端/团队后端 |
| Cursor | 商用 IDE：会话内 subagent、Projects/Team（多开关默认关闭）、worktree 环境与托管治理；云端/账号依赖 | 吸收 worktree 生命周期/清理安全/上限/README 概念与 proof/readonly 概念；不移植 Projects/Team/cloud/subagent 全体系 |
| COAX 保留优势 | 原始用户要求：无感知自动槽位路由、固定 Master/Worker 两角色（无 duty/workflow）、身份注入可见、宿主自动注入完成通知、`worker_wait` 立即返回默认开启、持久 `pending/ack` + 独立 `wait.cursor`、槽位按存活会话重算、探针写保护 | 后续优化不得破坏这些决策与既有语义（D-1..D-5、`workerWaitImmediate`、pending/ack、身份注入可见、无 designer/developer/reviewer 固定职责） |

## 4. 三方统一对比矩阵

| 维度 | OpenBot（commit `042aaf61…`） | Cursor（3.37.9 产物静态） | COAX MW（dev2 @ 54cf22a） | 合并判断/差距（`INFERRED` 除注明外） |
|---|---|---|---|---|
| 多 agent 组织 | 共享频道/任务看板 + 显式 owner/子任务/依赖；Agent 长期成员、人类可参与；`ChannelTask` 状态机与 SQLite 投影/幂等。`CONFIRMED`（源码/契约） | 会话内 Task/subagent + Projects/Team（多开关默认 false）+ local/worktree/cloud 环境。`CONFIRMED`（结构/开关）；运行时 `UNKNOWN` | 固定 Master/Worker 两角色、每工作区 1 Master + `.wci/worktrees/devN` 槽位；身份注入 + MCP 工具；无独立任务实体。`CONFIRMED` | COAX 缺任务实体/所有权/revision；采纳 OpenBot `ChannelTask` 的最小裁剪（O1/O5/O9），不采纳共享频道/多角色体系 |
| 委派/转移/回复/来源 | `channel_assign/transfer/reply/result/cancel`、person-started/owner 门控、Agent 消息来源前缀与「不是用户消息」、reply task 受限、`ChannelRequestReturns`。`CONFIRMED`（源码/文档）；防注入实效 `INFERRED` | 子代理权限 `READONLY/AGENT_ONLY` 与工具白名单；Projects 只读/owner/thread 字段。`CONFIRMED`（字段）；运行时拦截 `UNKNOWN` | Master 经 `worker_create/send` 派单，`worker_send` 无来源标签；Worker 无受控 assign/transfer/reply；无 person-started 门控；Worker MCP 角色=primary。`CONFIRMED` | 采纳显式「来源标签 + 权限门控 + 受限委派/回流」（O4/O9）；先做低成本来源标记与 Worker 最小权限（O4） |
| 任务状态/修订 | `state=queued/running/waiting/paused/completed/failed/cancelled`、`revision`、`assignmentCount`、`unexpectedStop/failure`、`retry`、依赖/资源、命令幂等 `operationId`。`CONFIRMED` | 后台任务完成原因 progress/message/needs-attention；无等价 revision 文件证据；运行时 `UNKNOWN` | 槽位状态仅 `state` 字符串 + lastSummary/lastError，通知仅 completed/failed/cancelled；无 revision/expectedResult/taskId。`CONFIRMED`（`MasterWorkerCoordinator.cs:7-60`） | 合并为 O1（结果证据）+ O5（控制/修订）+ O9（依赖预算）；fail/paused 标记按 revision 失效可借 |
| 共享历史/上下文 | canonical transcript + version summary + 每 Agent `through_sequence` + `channel_history` 分页/`historyScope` + 120k 有界包（25% transcript、24k 页、16k 截断、2k 指令、75% 触发摘要）。`CONFIRMED` | 无完整共享频道；有会话内上下文/压缩与 Projects 共享上下文概念（gated）。`CONFIRMED` 概念 | 每会话独立 ACP transcript；Master 注入通知；无共享任务日志/全局上下文包/scope；D-4 注入文本可见。`CONFIRMED` | 采纳有界事件日志/摘要/scope/分页作为 O8；保持注入可见，不默认塞入其他 Worker 全文 |
| 消息/回复/文件/反应 | `send_message` 1..32 收件人/10 路径/回复/expectsReply；频道 `channel_reply` 2 次/请求；附件提交/回滚/带路径；通用消息反应存在、频道反应 `UNKNOWN`。`CONFIRMED`（结构/分支） | subagent 消息/项目线程概念；文件/工作区由工具处理。`CONFIRMED`（结构）/运行时 `UNKNOWN` | Master/Worker 间仅宿主注入通知与 `worker_send`；Worker 间无直接消息/回复/文件传递接口（共享文件靠目录）。`CONFIRMED` | 优先把 diff/文件引用并入 O1/O8（O10）；短消息/回复作为可选后续并限权；emoji 反应不采纳（非阻塞且频道层 `UNKNOWN`） |
| FIFO/持久化/恢复 | mailbox/deliveries/queue_state 持久表；`queueOrder→createdAt→id`；`restoreQueued`/`requeueFailed`/`requeueRefused`、lane 恢复；cancel/edit/reorder/steer；通用队列 pause 入口 `UNKNOWN`；频道任务 Stop/Resume 明确。`CONFIRMED`（数据/分支）+`UNKNOWN`（queue pause） | queue/steer/stop-and-send 字符串、后台原因；运行时 `UNKNOWN` | `worker_send` 忙碌入队/`wait=true`；无独立任务队列/恢复/重排/暂停；通知 JSONL+ack+wait.cursor 可重启补投；`worker_wait` 立即返回（`d1bf7e3`）。`CONFIRMED` | 采纳持久 FIFO/恢复不变量到 O6（与 P1-1 合并）；不照搬 OpenBot 通用队列 pause 控制（`UNKNOWN`），Stop/Resume 用任务控制面 O5 |
| 任务控制 | Stop→paused / Continue(resume)→queued / Reassign / Cancel（仅 paused/failed 递归）/ Archive(拒绝 running)/ Restore；revision/assignmentCount/error 更新；人工与 Agent 分离。`CONFIRMED`（分支） | 无直接对应控制面（worktree/环境管理另有 RPC）；受管 worktree remove/limits。`CONFIRMED` | 仅 `worker_cancel`（取消当前回合）与 `worker_delete`（删会话/槽位，purge 空目录）；无任务暂停/恢复/重派/归档。`CONFIRMED` | 采纳裁剪版控制面 O5（本地单用户/SSH，不做多频道）；`worker_delete` 保留既有语义，新增任务状态需 revision 防旧操作 |
| 隔离/权限/资源 | 每 Agent 独立 workspace；频道独立线程/lane/文件夹/隔离记忆/浏览器限制；`agentTaskLimit=4`/`channelTurnLimit`/`CHANNEL_PARALLEL_LIMIT=2`/`ASSIGNMENT_LIMIT=8`；资源锁 browser/workspace 路径；provider 写根 caveat；权限 Full/Workspace only/Ask first。`CONFIRMED`（文档/代码）+caveat | local/worktree/cloud 环境、worktree 元数据/清理租约/上限；subagent READONLY/AGENT_ONLY；Projects 只读/owner。`CONFIRMED`（结构）+`UNKNOWN` 运行时 | Master 根目录/Worker 空目录；Worker MCP=primary、无路径 ACL、审批全局；全局 `maxSessions` 6/`idleMinutes` 30；无资源锁/文件夹作用域。`CONFIRMED` | O4 补来源/角色/路径边界与可选 Workspace only；O6 引并发/资源锁；O14 真实 worktree 时再强化；不对外宣称完全沙箱 |
| 通知/提醒 | 回复等 `openTasks=0` 聚合；stopped/failedWork 带 revision；pending 15m/4h 提醒；级别/静音过滤、在场抑制、去重、脱敏。`CONFIRMED`（客户端逻辑/文档）；推送端到端 `UNKNOWN` | 后台完成原因（progress/message/needs-attention 等）；`project_proof_requirements` 概念；运行时 `UNKNOWN` | 回合结束通知（completed/failed/cancelled，600 字摘要）+ pending/ack 串行注入 Master + toast + 飞书；无进度/需关注/挂起提醒/聚合；无结构化验收/diffstat。`CONFIRMED` | O7 补聚合/进度/需关注/revision 标记/提醒/去重；保留 pending/ack、wait.cursor、立即返回不回归；O1 补结果证据 |
| 定位/复杂度 | 本地优先的完整多 Agent 聊天/团队产品（频道、线程、多端、Team API、插件/市场等），体量大。`CONFIRMED`（文档/代码） | 商用 IDE，多特性 gating/云端依赖。`CONFIRMED`（代码/开关）；可用性 `UNKNOWN` | 轻量本地/SSH 工作区工具，强调无感槽位路由与代码合并。`CONFIRMED` | COAX 按自身定位吸收任务/控制/持久化/安全不变量，裁剪产品层；不追随云端/多端/团队协作 |

## 5. 优化路线（按价值 / 成本 / 风险排序）

### 5.1 状态口径

- **已实施（本轮基线）**：在 `dev2 @ 54cf22a` 代码/文档中已经存在并可由源码或提交记录核对（§5.2）。
- **本轮实施中/待验收**：`dev0` 正在并行实施的第一批优化（完成通知证据化与验收提示、`worker_delete/purge` 路径安全）；本文档提交时尚未合入/未验收。
- **待办**：其他所有候选；本文档只规划，不改源码。
- **不采纳/仅借概念**：见 §5.4，明确写出理由。
- 排序为基于静态证据的 `INFERRED`，实际排期权衡需结合 `BACKLOG.md` §2.31 与用户确认。

### 5.2 已在本轮基线实施（当前代码具备，无需重复立项）

| 编号 | 已实施项 | 关键内容 | 证据 | 状态 |
|---|---|---|---|---|
| I1 | 主从工作区 P0 闭环 | 右键转换/退出；`master-worker.json` 槽位表；Master 根目录/Worker `.wci/worktrees/devN` 空目录；身份注入与数量重注入；六个 MCP 工具；完成通知落盘/自动注入/toast+飞书；侧栏与 rail 视觉、槽位徽章；设置页；探针 MW 系列 | 设计文档 `done/2027-01-01-git-worktree-task-routing-todo.md` §4、§9；源码见 §2.2 | 已实施（`CONFIRMED`） |
| I2 | `worker_wait` 默认立即返回开关 | `masterWorker.workerWaitImmediate` 缺省 `true`；有未读立即取一条并推进 `wait.cursor`，否则 `{ok:false,timeout:true,immediate:true}`；关闭恢复长轮询；宿主注入独立 | 提交 `d1bf7e3`；`MainWindowViewModel.cs:692-693`、`Settings.cs:636-657`、`MasterWorker.cs:551-575`、`McpBridge.cs:692-695`、`MasterWorkerCoordinator.cs:204-235` | 已实施（`CONFIRMED`） |
| I3 | Master 注入补充派活约束 | Master 注入追加「不要过多替Worker设计实现，只交代目标、约束与验收；优先复用空闲Worker并行派活，尽量少新建会话与worktree。」 | 提交 `f2e4597`；`MasterWorker.cs:137`；探针期望同步 | 已实施（`CONFIRMED`） |
| I4 | 探针写保护与 `MW0` | 探针构建运行（`--shot`/`COAX_PROBE_*`）默认保护未登记工作区：不受槽位解析/注入/落盘/建目录影响；仅 `master-worker` 探针临时工作区放行；`MW0` 断言配置逐字节不变 | 提交 `6d42066`；`MasterWorkerStore.cs:64-74,169,224,340,357,396,657,670,687`、`MasterWorkerCoordinator.cs:121-137`、`MainWindow.MasterWorkerProbe.cs:218`、设计文档 §9.5；文档记录 `master-worker total=31 pass=31` | 已实施（`CONFIRMED`） |
| I5 | 探针覆盖扩展 | 当前源码 `Check("MW...")` 30 个（含 `MW0`、`MW7c`）；`MW7c` 覆盖开关 OFF 长轮询/ON 立即返回与写盘往返 | `MainWindow.MasterWorkerProbe.cs:218,789` 等；设计文档 §9.2/§9.5 | 已实施（`CONFIRMED`） |

### 5.3 优化路线表（合并 Cursor / OpenBot / COAX 基线）

> 所有非「已实施」项的状态：O1/O3 为「本轮实施中/待验收」（`dev0` 并行实施），其余全部「待办」。采纳决定与理由均标注；来源证据保留主体标签。

| 排序 | 编号 | 优化项 | 价值/成本/风险 | 采纳决定与理由 | 来源与证据（保留标签） | 状态 |
|---|---|---|---|---|---|---|
| 1 | O1 | **任务实体/结果证据与验收提示**（完成通知证据化 + taskId/revision/expectedResult/artifacts） | 高 / 低 / 低 | 采纳：解决 G6 手工验收与 G16 任务实体缺失；合并 OpenBot `ChannelTask` 字段/state/revision/expectedResult 与 Cursor proof 概念；保持 Master 不自动合并、需显式验收 | COAX `MasterWorkerCoordinator.cs:7-60`、`MasterWorker.cs:579-630,674`；OpenBot `ChannelTask` `ipc-chat-channels.ts:172-196`、`ChannelStore` 幂等 `channel-store.ts:1912-1970`、`unexpectedStop/failure` `channels.md:135-180` `CONFIRMED`；Cursor `project_proof_requirements`（`workbench.glass.main.js` @62:182062）、`project_proof_requirements_seen`（@66:519581）`CONFIRMED` 概念，实现 `UNKNOWN` | **本轮实施中/待验收**（`dev0` 实施完成通知证据化与验收提示；验收对齐 taskId/revision/字段与探针） |
| 2 | O2 | **槽位环境与治理元数据扩展** | 高 / 低 / 低 | 采纳：低成本打基础（环境类型/worktree 来源/基线提交/保留策略/所有权/创建与访问时间），兼容旧 `master-worker.json` | Cursor worktree 环境字段 `out/main.js` @591:517742–518050 `CONFIRMED`；COAX `MasterWorkerStore.cs:7-47,90-130`；OpenBot `ChannelTask` 元数据与状态 `ipc-chat-channels.ts:172-196` 可参考字段命名；来源：Cursor 排名 2 / 基线 M 候选 | 待办 |
| 3 | O3 | **清理/删除（`worker_delete/purge`）路径安全与清理原语** | 高 / 低 / 低–中 | 采纳：解决 G8；`dev0` 先落 `worker_delete/purge` 路径安全（路径归一化/包含校验/防误删）；后续补租约、持有集、symlink 安全体积、清理上限（OpenBot/Cursor 共同安全不变量；OpenBot 文档 caveat 不冒称完全沙箱） | COAX `MasterWorker.cs:465-550`、`MasterWorkerStore.cs:750-756`；Cursor `WorktreeCleanupMainService`/`worktreeSizeWalk`/`worktreePathContainment`/`releaseCleanupLeasesForOwner`（`out/main.js` @674:30113 起）`CONFIRMED`；OpenBot workspace 文件夹/资源锁 `workspace-sandbox.ts:35-50`、`channel-service.ts:4880-4889`、`channels.md:995-1000` caveat `CONFIRMED` | **本轮实施中/待验收**（`dev0` 实施 `worker_delete/purge` 路径安全；其余原语为后续待办） |
| 4 | O4 | **来源可信标记 + Worker 最小权限与路径边界** | 高 / 中 / 中 | 采纳（分阶段）：解决 G2/G3/G17；先做低成本来源标签（宿主/Master/Worker/Agent 文本区分、明确非用户消息）与 Worker MCP 角色/令牌收口（不继承 primary 写面）；再做可选 Workspace only/路径白名单/只读能力（借 OpenBot Full/Workspace only/Ask first 与 Cursor READONLY/AGENT_ONLY，不新增固定 duty） | COAX `SessionController.cs:191-192,320`、`Agent.cs:1916-1971,1950-1951`、`McpToolSurface.cs:653-690`、`McpPolicy.cs:21-48`、`LocalMcpTokens.cs:14-30` `CONFIRMED`；OpenBot 来源前缀/非用户消息 `channels.md:583-657,699-732`、person-started/管理门控 `channels.md:666-697,739-758`、`channel-tools.ts:24-160`、权限档位 `README.md:20-23`、文件夹/浏览器/记忆 `channels.md:979-1000` `CONFIRMED`；Cursor `SubagentPermissionMode`/`tools*`（`engine.cjs` @69:128065/128467）`CONFIRMED`；运行时拦截 `UNKNOWN` | 待办（来源标记/角色收口可先行；路径沙箱效果 `UNKNOWN`） |
| 5 | O5 | **任务控制面 Stop / Resume(Continue) / Reassign / Cancel / Archive / Restore** | 高 / 中 / 中 | 采纳（裁剪到本地单用户/SSH）：用任务实体承载 Stop→paused、Continue→queued(重置计数/清错)、Reassign 改 owner、Cancel 仅 paused/failed 递归取消、Archive/Restore 保留记录并禁投递；命令幂等/修订号防旧操作；用户/宿主控制与 Agent 控制分离；不复制频道/多端 UI | OpenBot 命令契约 `ipc-chat-channels.ts:275-315`、控制分支 `channel-service.ts:1019-1057,1371-1410`、幂等 `channel-store.ts:1912-1970`、`channel_cancel` person-only `channel-tools.ts:70-74`、语义 `channels.md:454-456,1052-1058` `CONFIRMED`；COAX `McpBridge.cs:683-699`、`MasterWorker.cs:258-550` | 待办（依赖 O1 任务实体） |
| 6 | O6 | **持久化 FIFO 任务队列、并发/资源锁、批量派发与 TODO 自动驾驶接入** | 高 / 中–高 / 中 | 采纳（不照搬通用队列 pause 控制）：把 Master 派发做成持久任务队列（排序/恢复/取消/重排/steer 按需裁剪），加 Worker 级并发上限与 `browser`/规范化工作区路径资源锁；`worker_create` 支持 `agent?/model?`；TODO 自动驾驶与 Super 统一槽位/注入；保留 `worker_wait` 立即返回与独立游标；通用队列 pause 入口在 OpenBot 为 `UNKNOWN`，本项只按任务层控制（O5）实现暂停/恢复 | OpenBot 持久表/恢复 `migrations/0008-baseline.ts:176-218`、`mailbox-store.ts:691-747,3540-3557,3756-3760,5976-6080,7349-7355`、`queue-controls.ts:85-98,226-360`、`drain-scheduler.ts:562-585,770-783,1179-1217`、`channel-service.ts:4854-4889`、`ipc-agent-tasks.ts:16` `CONFIRMED`；COAX `Agent.cs:847-946`、`Todo.cs:207-258`、`AgentRuntime.cs:732-812`、`MasterWorker.cs:258-390`；来源：OpenBot 排名 4 / Cursor 排名 4 / 基线 M4 | 待办（与 BACKLOG P1-1 合流；`worker_wait` 语义不回归） |
| 7 | O7 | **通知聚合、进度/需关注、提醒与去重** | 中高 / 低–中 / 中 | 采纳：在现有 completed/failed/cancelled 通知上增加 progress/needs-attention/queued-follow-up 类型、任务/Worker 聚合、失败/停止 revision 标记（后续操作清标记）、可选等待/失败提醒与级别/静音去重；保留 pending/ack、wait.cursor、立即返回；提醒间隔可参考 15m/4h 但不照搬多端 | OpenBot `channel-notifications.ts:30-118`、`channels.md:94-180,284-318`、`channel-service.ts:3305`、`QueueDeliveryStatus/QueueHold` `ipc-queue.ts:8-16,170-250` `CONFIRMED`（客户端逻辑/文档；推送端到端 `UNKNOWN`）；Cursor 完成原因枚举 `engine.cjs` @69:128065、`out/main.js` @91:165876、host 发送模式 `host.cjs` @12:40422 `CONFIRMED`；COAX `MasterWorkerCoordinator.cs:7-60,70-139`、`MasterWorker.cs:579-730` | 待办（保留 COAX 既有通知优势） |
| 8 | O8 | **共享任务历史与有界上下文包** | 中高 / 中 / 中 | 采纳：新增 `.wci/master-worker/` 追加式任务/事件日志（创建、派发、工具活动摘要、状态变更、结果、验收/合并事件）与按任务/时间/来源的 scope 过滤；Master→Worker 上下文有界预算、分页/摘要；保留 D-4 可见注入；不默认塞其他 Worker 全文，不做多频道 UI | OpenBot canonical transcript `migrations/0018-channels.ts:13-22`、上下文预算/摘要/游标 `channel-history.ts:51-83,274-320,511-553`、`historyScope` `channel-history-scope.ts:13,35-167`、`channels.md:612-629,850-860,910-970` `CONFIRMED`；COAX `MasterWorkerCoordinator.cs`、`MasterWorker.cs:119-150`；来源：OpenBot 排名 5 / 基线候选 | 待办（依赖 O1 任务模型；先事件日志+scope，再做摘要模型） |
| 9 | O9 | **显式委派/子任务/依赖与防循环预算、结果回流** | 中高 / 中 / 中 | 采纳（先单层/预算）：借 `channel_assign/transfer/reply/result` 的结构化派活与结果回流；限制子任务层级/次数/依赖防环、重复请求拒绝、结果回到调用者；不做自由聊天平台 | OpenBot `channel-tools.ts:47-69`、assign/transfer `channel-service.ts:4800-5018`、reply 限制 `channel-replies.ts:9-82`、分配/并发上限 `ipc-chat-channels.ts:22-45`、`ChannelRequestReturns` `channel-request-returns.ts:37-256` `CONFIRMED`；COAX 新工具/任务模型（与 O1/O5 协同） | 待办 |
| 10 | O10 | **轻量 bot 间消息/回复/文件引用/反应** | 中 / 中 / 中 | 部分采纳：结果/文件/diff 引用并入 O1/O8；短消息/受控回复（限收件人/字数/次数/权限）可选后续；emoji 反应不采纳（非协作阻塞且 OpenBot 频道层 `UNKNOWN`）；不复制社交聊天 | OpenBot `send_message` `openbot-tools.ts:1041-1052`、reply 限制 `channel-replies.ts:9-82`、附件提交/回滚 `channel-service.ts:1520-1544`、`mailbox-store.ts:1400-1480`、反应结构 `ipc-conversation-messages.ts:357-366` `CONFIRMED`；频道 reaction `UNKNOWN`；来源：OpenBot 排名 8 | 待办（文件/diff 引用随 O1；消息/回复评估后再做） |
| 11 | O11 | **可观测性与故障诊断** | 中 / 低 / 低 | 采纳：为创建工作树/槽位失败、清理尝试/失败、槽位状态迁移、通知投递重试/失败/补投、队列等待记录结构化计数与原因；`worker_list`/日志/管理页展示健康状态 | OpenBot `queue_wait_ms`（`ANALYTICS.md:188`）、`QueueHold/ChannelTaskWait`（`ipc-queue.ts:170-250`、`ipc-chat-channels.ts:247-260`）、`channel-service.ts:3305` `CONFIRMED`；Cursor 埋点 `worktree.create_ms/create_failed/remove_attempt/grove_*` `out/main.js`、`engine.unfinished-worktree-creates` `host.cjs` `CONFIRMED`；COAX `MasterWorker.cs` 日志、`Coordinator.cs` | 待办 |
| 12 | O12 | **验证基线补齐与探针加固** | 中 / 低 / 低 | 采纳：固化 `dev0` 新功能与 `MW7c/MW0` 后全量 `master-worker` 探针；补首次执行确认的真实鼠标右键、浅色主题、SSH、真实 agent 空目录行为；新权限/任务/队列/上下文候选各自加断言；遵守无单测纪律 | 设计文档 §9.4/§9.5；`MainWindow.MasterWorkerProbe.cs`（30 个 `MW` Check）；来源文档未验证项 | 待办（本轮未跑探针；§9.5 文档记录 `total=31 pass=31`，`dev0` 新功能未验收） |
| 13 | O13 | **托管工作树管理页与上限** | 中高 / 中 / 中 | 采纳：按源仓库分组展示槽位/关联会话（运行/空闲/失联/回收）、时间、体积、分支/基线、健康状态与删除/清理；可配置数量/总体积上限（参考 Cursor 25/50 与范围 1–500/0–1000，但结合 COAX `maxSessions` 缺省 6 调整）；依赖 O2/O3 元数据与安全原语 | Cursor `managed-worktrees-rpc-CWCUejyn.js` @2:172–258、`managed-worktrees-settings-CdI4N6Sf.js` @2:1872/@2:2256 `CONFIRMED`；COAX 设计文档 §5 P1-3/P1-4、§4.6、`MasterWorker.cs:216-252`；OpenBot 频道文件夹/资源锁的限额思路可参考（`channel-service.ts:4854-4889`）`CONFIRMED` | 待办（依赖 O2/O3；可在 O8/O10 之后并行状态面板） |
| 14 | O14 | **真实 git worktree 模式（P1-2）** | 高 / 中高 / 高 | 条件采纳（需用户显式确认）：在显式模式下 `git worktree add -b` 创建真实工作树并记录分支/基线/保留策略/携带改动，支持 diff/合并/清理；保留空目录为兼容默认或可选模式；缺目录/手工删除给可操作错误；任何清理/合并遵循 O3 安全原语与 O5 控制面 | COAX 设计文档 §5 P1-2、§7 D-1；Cursor worktree 字段 `out/main.js` @591、Grove 回收/回退/capabilities（`grove-client.cjs` @2:5046、@61:6802–7855）`CONFIRMED` 字段/符号，运行时 `UNKNOWN`；OpenBot workspace 文件夹隔离 caveat 参考 `channels.md:985-1000` `CONFIRMED` | 待办（需用户确认模式切换；依赖 O2/O3） |
| 15 | O15 | **SSH 远端主从模式** | 中 / 中高 / 高 | 条件采纳/后续（先在 UI/文档明确限制）：在 SSH 分支经反向转发向远端 Master 暴露 `chatacp-master`；验证远端路径/通知原子写/会话发现；否则明确禁用并提示 | COAX `Agent.cs:1922-1931`（SSH 仅 `chatacp-todo`）、`WorkspaceStore.cs:13-20,81-97`、设计文档 §9.4/P2-1 `CONFIRMED` 路径；远端运行时 `UNKNOWN`；来源：基线 G10/M9 | 待办 |
| 16 | O16 | **新会话环境选择与默认策略（克制引入）** | 中 / 中 / 中 | 条件采纳（低优先）：保留 COAX 自动槽位路由默认（用户无感知），仅增加可选覆盖（根目录/自动/指定已有槽位）与「最近使用环境」偏好；不做云端环境 | Cursor 环境三态与 worktree 选择 `new-agent-pane` @11:21336/@11:25895/@11:34850/@11:36099/@11:37271、`newAgentDefaultEnvironment:"last-used"` `host.cjs` @12:40422 `CONFIRMED`；OpenBot 频道/Agent 独立 workspace 仅作为隔离思路参考；COAX 设计文档 §4.2 | 待办 |
| 17 | O17 | **接口/协议与文档一致性清理** | 中低 / 低 / 低 | 采纳：实现或移除 `worker_cancel.force`、`worker_create.agent?`；明确立即模式下 `timeoutMs` 语义、`worker_send wait=true` 长等风险与超时；同步 `McpBridge` schema/工具描述/设计文档/探针期望；明确全局设置作用域 | COAX `McpBridge.cs:683-699`、`MasterWorker.cs:258-290,439-463,551-575`、`Settings*.cs`；基线 G4/G9/G15 `CONFIRMED` 缺口 | 待办 |
| 18 | O18 | **存储并发与通知文件治理** | 中 / 中 / 中 | 采纳：评估 `master-worker.json`/`notifications.jsonl` 跨进程锁、追加原子性、损坏/半行恢复、轮转/压缩、schema 版本；明确 `ack` 与 `wait.cursor` 双游标语义（是否双读、是否提供单一消费模式）；借 OpenBot SQLite 幂等/事件投影思想但不强迁到 SQLite；与 O1/O6/O7 字段扩展一起设计 | COAX `MasterWorkerStore.cs:76-77,167-187`、`MasterWorkerCoordinator.cs:70-163`、`WorkspaceStore.cs:13-20,81-97`、基线 G7/G13（并发风险 `INFERRED`/未验证）；OpenBot `mailbox-store.ts:691-747,5976-6080`、`channel-store.ts:1912-1970` `CONFIRMED`；来源：基线 M5/M11 + OpenBot 持久化不变量 | 待办（已有本机 AtomicFile/进程内锁/jsonl） |

### 5.4 明确不采纳 / 仅借概念及理由

| 对象 | 决定 | 理由 |
|---|---|---|
| OpenBot 共享频道 UI、side threads、多端（iOS/Android/Web/Watch）、Team API、多服务器桥接、云服务、插件/市场 | **不采纳**（仅将共享 canonical 事件日志/scope 概念吸收到 O8） | 与 COAX 本地/SSH 桌面单用户多槽位定位偏离，体量大、需要后端/账号/多端协议；`channels.md:864-907`、`docs/openbot-mcp.md:74-105`、`channels.md:70-120` 仅作证据 |
| OpenBot lead 模型自动路由/自动 owner 分配（`channel-service.ts:1130-1355`） | **不采纳为默认** | COAX 保持 Master 显式派单更可控；后续 O9 只做显式结构化委派，不默认启用模型路由 |
| OpenBot `ChannelTask` 完整复杂度（reply task 计数、多级 `historyScope`、多频道资源锁、Team API capability 协商、跨 host/多端） | **不整体移植**（按本地场景裁剪） | 当前 COAX 是单工作区/本地/SSH + 固定双角色；采纳任务状态/修订/结果证据/控制/持久队列等不变量即可（O1/O5/O6/O8/O9） |
| OpenBot 通用 FIFO 队列 pause/resume 控制面 | **不照搬** | 数据有 `paused` 字段但 `QueueControls` 未找到活跃 pause/resume 控制 API（`UNKNOWN`）；暂停/恢复采用任务层 Stop/Resume（O5），队列只为持久化/排序/恢复/取消/steer |
| OpenBot 频道消息 emoji reaction | **低优先/不采纳** | 通用消息反应存在但频道服务层未接线（`UNKNOWN`），不阻塞协作；只保留必要的数据引用（O10） |
| OpenBot 多角色团队权限模型（lead/member/owner/admin） | **不采纳角色体系** | COAX 用户明确只有 Master/Worker 两种身份，不设 designer/developer/reviewer；只借来源标记/只读/所有权字段到 O4/O9 |
| OpenBot 多端推送与 Live Activity / APNs/FCM 细节 | **不采纳** | 保留本地 toast + 飞书现有链路；提醒可本地/飞书实现（O7），不引入移动端协议 |
| Cursor Projects/Team/teammates/共享项目/云端 agent | **只借概念**（proof/ownership/readonly/thread） | 多特性默认 false 且依赖账号/后端（`workbench.glass.main.js` @62:182062）；与 COAX 单机/SSH 定位偏离 |
| Cursor 完整 subagent 体系（TaskV2/自定义类型/CLOUD） | **不移植** | COAX 只需借用 `READONLY/AGENT_ONLY`/tools 白名单概念到 O4；不引入会话内多级子代理与云端执行 |
| Cursor 细粒度权限/OS 强隔离假设 | **不作为既有保证** | Cursor/OpenBot 文档均显示 provider 级写根可能绕过细粒度作用域（`channels.md:995-1000`）；COAX 需显式标注边界，先做来源/角色/路径白名单（O4）再说强沙箱 |

### 5.5 分阶段执行建议（`INFERRED`）

1. **本轮实施中（`dev0`，待验收）**：O1 完成通知证据化与验收提示；O3 `worker_delete/purge` 路径安全。验收需覆盖：新通知/任务字段结构与兼容、路径归一化/越界拒绝/空目录保护、探针断言（含新字段/失败路径）、`build.ps1 -Dev -Fast` 0/0（按仓库纪律由实施方执行）。
2. **第一批（小步、低风险、可独立探针）**：O2、O4（先来源标记 + Worker 角色/令牌收口 + 基础路径白名单）、O7（通知类型/聚合/revision 标记，保留 pending/ack 与立即返回）、O11、O12。
3. **第二批（核心编排）**：O5（任务控制面）、O6（持久 FIFO/并发/资源锁/批量与 TODO 接入）、O8（共享事件日志/有界上下文）、O9（显式委派/子任务/预算）——与 `BACKLOG.md` §2.31 P1-1 合流。
4. **第三批（工作树治理/真实模式）**：O13（管理页与上限）→ O14（真实 git worktree，显式用户确认）；O10 文件/diff 引用随 O1/O8，短消息/回复视 O4/O9 落地后评估。
5. **后续/条件项**：O15 SSH、O16 环境选择、O17 接口清理、O18 存储并发治理贯穿实施。
6. **文档与索引**：OpenBot 文档已合入 `54cf22a`；后续若实施路线变化，更新 `BACKLOG.md` 与本计划，不改 `docs/design/README.md`（由维护流程管理）。

## 6. 本轮未验证项与风险

- **本轮未运行构建/AOT/探针**：只整合文档。COAX 当前探针源码含 30 个 `MW` 断言；设计文档 §9.2 记录 `29/29`、§9.5 记录 `total=31 pass=31`（文档记录，非本轮复跑）；`dev0` 正在实施的 O1/O3 尚未验收，其代码/探针结果在本轮为 `UNKNOWN`。
- **OpenBot 仅静态读码**：未安装/启动 OpenBot，未执行其测试或真实多 Agent 会话；模型路由质量、并发调度、真实中断/恢复、频道 UI 操作、通知推送/移动端、Team API 均为 `INFERRED`/`UNKNOWN`。
- **OpenBot 通用队列 pause/resume**：README 宣称支持，数据模型有 `projection_queue_state.paused`/`pausedAgentIds`，但本轮未找到活跃队列级 pause/resume 控制 API；不能把频道任务 Stop/Resume 与通用队列 pause 混为一谈（`UNKNOWN`）。
- **OpenBot 频道消息 reaction**：通用消息反应/工具存在，频道服务/store/history 未搜到 reaction 分支，频道 UI 是否支持 `UNKNOWN`。
- **OpenBot 权限/沙箱与 provider caveat**：Full access / Workspace only / Ask first 取决于 provider/OS；文档承认某些 provider 进程级写根可能跨线程写频道文件夹（`channels.md:995-1000`）；未在真实 provider 验证路径隔离/工具拒绝/审批。
- **OpenBot 通知跨端细节**：Live Activity/iPhone/Android 推送、APNs/FCM、去重时序仅读文档/客户端逻辑，未运行/抓包（`UNKNOWN`）。
- **Cursor 运行时未验证**：未启动 Cursor、未登录、未做 UI/网络抓包；后台任务调度、子代理权限拦截、Projects/Team 放量、Grove 回收/回退、管理上限强制与 UI 交互均为 `INFERRED`/`UNKNOWN`；REA 对 `engine.cjs`/`chat-engine.cjs` 未全量覆盖，六文件结构图仍 1776 未选中文件，未命中不等于不存在。
- **COAX 权限/隔离影响推断**：G2/G3 的“Worker 继承 primary 工具面”“可写主工作区”来自源码路径与配置事实 + 推断，未在真实宿主抓取 Worker MCP 工具清单或验证写入拦截；`dev0` 路径安全实现细节未在本轮检查。
- **SSH/浅色主题/真实鼠标右键/真实模型空目录行为**：沿用设计文档 §9.4 未验证项；SSH 下 `chatacp-master` 不下发为读码结论，未在远端会话验证。
- **存储并发与资源指标**：多实例写 `master-worker.json`、半行 JSONL、崩溃恢复未做故障注入；Worker 并发数量、会话上限挤占、通知文件增长、`worker_list`/投递延迟未测量。
- **行号漂移**：本文档 COAX 源码行号基于 `dev2 @ 54cf22a`；后续提交（含 `dev0` 实施）可能移动行号，引用方法名/提交 hash 辅助定位。

## 7. 参考证据索引

### 7.1 Cursor 产物与 REA 证据（只读，`D:\Programs\cursor\resources\app\`）

- 版本：`package.json`（`3.37.9`）、`product.json`（VSCode `1.151.1`）、`molten/dist/build-commit`（`7dd8d6c50e5b31703f6680c0f888041fe403ee92`）。`CONFIRMED`
- REA 分析记录：分析父 `ev_b4eabd0c3da143e9bf0857f4a324617d959663fd3fbbc6fb5a4946e291719623` / 摘要 `ev_4cb69dc290450171ce3840b4a8c92884dcb0f2e140d10232a911289092aae662`（`molten/dist` 六文件结构模式，670,410 AST 节点、993 finding、1776 未选中）；seed `"subagent"` 父 `ev_ebb16335138c38d7b197aae8900eae11cf994bda80b579ab607cfce0b8a6a1ae` / 摘要 `ev_63c690c6a2119f0df0a5a5c4e74fe3afe9319863ebff759449884676fd47e72d`；seed `"worktree"` 父 `ev_a9fa8e903ff6172f9f67f130184f12f0742a0882a95a63c7fb24ee29a0c7e104` / 摘要 `ev_ab016b87aaf9c29309fdf4ed8116d6f1dbd6c45e94f2efa05295d3fcc8a4aa33`。`CONFIRMED`（工具返回；覆盖有限）
- `molten/dist/engine/engine.cjs` @52:208/372/532、@69:128065（offset 552251，子代理权限/环境/后台原因/完成原因枚举）、@69:128467（offset 552653，TaskMode/SubagentType/CustomSubagent 字段）、@69:341840。`CONFIRMED`
- `molten/dist/engine/grove-client.cjs` @2:5046（offset 5443，`GROVE_RECLAIM_VERSION`/`GROVE_WORKTREE_CAPABILITIES`）、@61:6802–7855（排除 `.cursor/worktrees`/`.cursor/agents`、保护 retention policy 文件）。`CONFIRMED`
- `out/main.js` @91:165876（offset 1135904，后台任务完成原因/发送模式）、@591:517742–518050（offset 3460133 起 worktree 环境字段）、@674:30113–32000（offset 4094938 起 `WorktreeCleanupMainService`/`worktreeSizeWalk`/`worktreePathContainment`/`releaseCleanupLeasesForOwner`）、`worktree.*` 埋点字符串。`CONFIRMED`
- `molten/dist/electron-main/host.cjs` @12:40422（offset 168227/173382 附近，`newAgentDefaultEnvironment:"last-used"`、`projectCoordinatorEffort:"low"`、`projectAgentPlacement:"takeover"`、环境候选与发送模式）、@28:13076、@72:58376（`engine.unfinished-worktree-creates`、`worktree-limits.json`）。`CONFIRMED`
- `molten/dist/renderer/assets/new-agent-pane-DWDO5n3I.js` @11:6475、@11:18921–20228、@11:21336、@11:25895、@11:34850、@11:36099、@11:37271；`managed-worktrees-settings-CdI4N6Sf.js` @2:1872、@2:2256；`managed-worktrees-rpc-CWCUejyn.js` @2:172–258（offset 556）。`CONFIRMED`
- `out/vs/workbench/workbench.glass.main.js` @62:182062（offset 638176，Projects 开关默认 false）、@601:13322、@17101、@21723/21725、@20285/20287/20471、@66:519581；`out/nls.messages.json`。`CONFIRMED`
- `molten/dist/engine/chat-engine.cjs`、`storage-cleanup-loader.cjs` 等未全量分析（`UNKNOWN` 覆盖）。

### 7.2 OpenBot（commit `042aaf61ea143cf5bb8299d813d549e659956258`，路径相对仓库根）

- `README.md:20-23,36-53`（权限档位、独立会话/工作区、FIFO 队列、agent 间消息/回复/反应/文件、共享频道控制）
- `docs/architecture/channels-and-messaging.md:70-180`（通知/挂起请求提醒/频道回复聚合/stopped/failedWork）、`:414-570`（共享频道、配置/任务/所有权/显式委派/并发与分配上限）、`:583-697`（`send_to_channel`/note/historyScope/结果回流、管理权限与 `channel_cancel`）、`:699-758`（`channel_reply`/person-started 管理限制）、`:760-830`（频道 lane/turn 限制/资源锁/等待原因/屏幕捕获权限）、`:864-907`（side threads）、`:910-1000`（上下文预算/摘要/分页/isolated memory/频道文件夹与 provider caveat）
- `docs/openbot-mcp.md:69-86`（MCP Channels/跨服务器委托与限制）
- `packages/contracts/src/ipc-chat-channels.ts:9-45,150-315,461-506,785-823`（频道/任务/命令/控制/资产/历史 scope/许可校验）；`ipc-queue.ts:8-16,35-77,131-250`（队列状态/消息投递/工作 hold/等待原因）；`ipc-conversation-messages.ts:256,357,365-366`（回复引用/reaction）；`ipc-agent-tasks.ts:16`（`AGENT_TASK_LIMIT_DEFAULT=4`）
- `src/backend/migrations/0018-channels.ts:7-50`（频道/消息/任务/分配/上下文/摘要/已读 SQLite 表）；`migrations/0008-baseline.ts:176-218`（mailbox 消息/投递/队列状态/反应/附件投影表）
- `src/backend/channel-store.ts:1912-1970`（`commit` 事务/幂等/投影）、`:2280-2285`（`update`）、`:2247-2277`（摘要重置）
- `src/backend/channel-service.ts:969-1100`（save/archive/restore/retry/limits）、`:1101-1355`（send/request/路由续接）、`:1371-1410`（stop/resume/reassign/cancel）、`:1502-1556`（handoff/附件提交）、`:2914-2916,3305`（unexpectedStop）、`:4780-5018`（channel tool 校验/assign/transfer）、`:5725-5930`（任务状态/依赖/取消辅助）
- `src/backend/channel-tools.ts:13-160`、`channel-replies.ts:4-82`、`channel-request-returns.ts:37,123,186,256`
- `src/backend/channel-history.ts:51-83,274-320,511-553`、`channel-history-scope.ts:13,35-167`
- `src/backend/mailbox-store.ts:581-583,691-747,1400-1480,3540-3557,3756-3760,5825-5870,5976-6080,7349-7355,7525-7616`；`database/mailbox-projection.ts:220-335,455-460`；`agent/queue-controls.ts:85-98,114-258,261-360`；`agent/drain-scheduler.ts:562-585,632,770-783,1179-1217,2380-2440`
- `src/backend/agent/workspace-sandbox.ts:35-50`、`thread-lifecycle.ts:1554-1566`、`agent/channel-agent-tools.ts`、`agent/channel-management.ts`；`src/backend/agent-service.ts:13789-13830`、`openbot-tools.ts:1022-1052`、`agent/openbot-tool-router.ts:3481-3482`
- `packages/team-client/src/channel-notifications.ts:30-118`、`request-reminders.ts`；`docs/architecture/agents.md`（背景交叉参考）；`ANALYTICS.md:133,188`

### 7.3 COAX 源码、文档与提交（`dev2 @ 54cf22a`）

- 核心服务：`desktop/Coax.Desktop/Services/MasterWorker/MasterWorkerStore.cs`（槽位/配置字段 `:7-47`，探针写保护 `:61-74`，`SaveCore :167-187`，`ReserveNewSlot :338`、`ReserveWorkerSlot :355`，`ReconcileBindings :562`，`EnsureSlotDirectory :684`、`CountDevDirectories :693`、`SlotDirectories :714`、`DirectoryIsEmpty :750`）；`MasterWorkerCoordinator.cs`（`WorkerNotice :7-60`、探针保护写入 `:121-137`、`Enqueue :143`、`LatestSeqFor :160`、`PeekPending :176`、`AckUpTo :186`、`WaitAsync :204-235`）。
- 视图模型：`MainWindowViewModel.MasterWorker.cs`（槽位解析 `:32-114`、注入 `:119-150`（文本 `:137`）、MCP 入口 `:157-179`、工具实现 `:216-550`、`WorkerWaitAsync :551-575`、回合结束/通知 `:579-630`、投递 `:647-707`、用户通知 `:709-730`）；`MainWindowViewModel.Agent.cs`（创建/槽位 `:731-773`、关闭释放 `:1854-1906`、MCP 下发 `:1916-1971`、profile/审批 `:1989-2046`、会话上限/回收 `:847-946`、徽标 `:1767-1826`）；`SessionController.cs`（`McpRoleFor :191-192`、`CreateAsync :199-233`、`SendCoreAsync :662-884`）；`MainWindowViewModel.Send.cs`（注入与发送 `:87-109`、回合结束 `:1168-1233`、通知补投触发 `:946-948,1323-1346,1364-1386`）；`MainWindowViewModel.History.cs`、`MainWindowViewModel.Todo.cs:207-258`、`MainWindowViewModel.AgentRuntime.cs:732-812`、`MainWindowViewModel.Settings.cs:636-657`、`MainWindowViewModel.cs:692-693`、`SettingsUi.cs:20,95,105,167`、`SettingsText.cs:15-16`。
- MCP/权限：`Services/McpBridge.cs:226-289,683-699`；`Services/McpToolSurface.cs:163-175,653-690`；`Services/McpPolicy.cs:21-48`；`server/ChatACP.WorkerServer.Core/Local/LocalMcpTokens.cs:14-30`。
- 存储/发现/终端：`WorkspaceStore.cs:13-20,67-97`；`SessionDiscovery.cs:181-190`；`ProcessBudget.cs:18`；`.gitignore:2`。
- 界面/设置：`Views/MainWindow.axaml:186-194,384-430,3094-3109`；`ViewModels/Sidebar/WorkspaceRow.cs:48-81`、`SidebarViewModel.cs:299-321`；`Services/CoaxPalette.cs:380-387`；`Themes/Scoped.Sidebar.axaml:477-540`。
- 探针：`Views/MainWindow.MasterWorkerProbe.cs`（30 个 `Check("MW...")`，MW0 `:218`、MW7/MW7c `:724,789` 等）。
- 提交：`d1bf7e3`（worker_wait 开关）、`f2e4597`（注入派活约束）、`6d42066`（探针写保护/`MW0`）、`d0e5860`（基线文档）、`25d0a6e`（Cursor 对比）、`2518261`（索引）、`f4a9757`（合并文档基础版）、`54cf22a`（OpenBot 对比文档）。
- 设计文档：`docs/design/done/2027-01-01-git-worktree-task-routing-todo.md`（§4–§9、§9.5 探针隔离）；`docs/design/BACKLOG.md` §2.31（`:340-352`）。

### 7.4 来源与合并文档

- `docs/design/todo/2027-01-01-coax-master-worker-baseline.md`
- `docs/design/todo/2027-01-01-cursor-multi-agent-vs-coax-master-worker.md`
- `docs/design/todo/2027-01-01-openbot-multi-bot-collaboration.md`（已合入 main `54cf22a`；依据 OpenBot commit `042aaf61ea143cf5bb8299d813d549e659956258`）
- 本文档（合并定稿）：`docs/design/todo/2027-01-01-mw-merged-analysis-and-optimization-plan.md`

## 8. 验收补记（2027-01-01，第一批优化落地）

- **状态更新**：正文中标注「本轮实施中/待验收」的 O1、O3 基础版已经由 dev0 实现、Master 验收并线性合入 `main`（`d838866 feat: 主从完成通知补充变更证据并加固删除路径安全`）。正文保留提交时的规划口径，实施状态以本节为准。
- **O1 已实施基础版**：新增 `Services/MasterWorker/WorkerEvidence.cs`，Worker 回合结束后后台只读采集其目录自身的 git 证据（分支 / HEAD / 最近提交 / 工作树变更文件与 numstat / diffstat / 最近提交变更；1.5 s 总预算，非 git、目录缺失、远端工作区快速降级为 `available=false` 并带原因）；`WorkerNotice` 新增可选 `evidence` 与 `acceptanceHint`，JSON 向后兼容旧通知；自动注入 Master 的文本追加「变更证据」与「验收提示」；现有 pending/ack、wait.cursor、自动注入、worker_wait 立即返回语义不变。taskId/revision/expectedResult 结构化任务字段仍为后续待办。
- **O3 已实施基础版**：`MasterWorkerStore.TryResolveSafeWorkerDirectory` / `IsSafeWorkerDirectory` 对 `worker_delete` 与 `purge` 做路径归一化、`.wci/worktrees` 严格包含校验、拒绝 `..` 与符号链接/重解析点；保留「仅删空目录」承诺与 Worker 槽位释放语义。清理租约/持有集/symlink 安全体积/上限等完整原语仍为后续待办。
- **验收证据**：`build.ps1 -Dev -Fast -NoKill` 0 警告 / 0 错误；`probe.ps1 shot master-worker -NoBuild -Full` `total=33 passed=33 failed=0`（90.8 s，含新增 `MW6b/evidence-and-legacy`、`MW12h/delete-path-safety` 与 `MW0`）；探针前后真实 `.wci/master-worker.json` SHA256 一致（`2679E117…`）。未验证项：真实鼠标右键转换、浅色主题、SSH 远端、真实 agent 空目录行为仍待补；本轮未跑 `fold` 探针。
