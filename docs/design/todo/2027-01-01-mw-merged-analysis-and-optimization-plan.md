# COAX Master-Worker 统一分析与优化计划（Cursor 对比 + 实现基线合并，2027-01-01）

> 状态：**合并分析与优化计划（只整合文档，未改源码；本轮未运行构建/探针）**。
> 基线：`dev2` @ `2518261`（含 `d1bf7e3` worker_wait 立即返回开关、`f2e4597` Master 注入派活约束、`6d42066` 探针写保护、`25d0a6e` Cursor 对比文档、`d0e5860` 基线文档）。
> 合并来源：`docs/design/todo/2027-01-01-cursor-multi-agent-vs-coax-master-worker.md`（Cursor 3.37.9 产物静态分析，REA + 只读核对）与 `docs/design/todo/2027-01-01-coax-master-worker-baseline.md`（COAX 源码/设计基线）。
> OpenBot 来源：`docs/design/todo/2027-01-01-openbot-multi-bot-collaboration.md` 由 `dev1` 并行产出；**提交时该文件尚未出现**，本文预留 §3.5「OpenBot 机制」章节，待 Master 通知后追加整合。
> 标签口径：`CONFIRMED` = 本轮直接读到的仓库源码/设计记录/产物证据；`INFERRED` = 由静态证据或架构对比得出的行为/价值判断，未经运行时验证；`UNKNOWN` = 运行时可达性/后端行为/未覆盖路径等。详细定义见 §1.2。

## 0. 结论先行

### 0.1 一句话现状

COAX 主从工作区是**宿主层固定两角色（Master/Worker）的本地协作闭环**：Master 绑定工作区根，Worker 绑定 `.wci/worktrees/devN` 空目录，靠宿主身份注入、`chatacp-master` 六个 MCP 工具、持久化完成通知（`pending/ack` + 独立 `wait.cursor`）与自动注入串起来；`worker_wait` 已默认立即返回，Master 不再需要空等。`CONFIRMED`（§2；`MasterWorker.cs`、`MasterWorkerStore.cs`、`MasterWorkerCoordinator.cs`）。

### 0.2 最值得做的统一改进排序（结论先行）

按「价值 / 成本 / 风险」综合排序（`INFERRED`；来源与证据见 §5.3）：

1. **完成通知证据化与验收提示**（高价值 / 低成本 / 低风险，待办）：把改动文件、diffstat、工作树 HEAD/分支、失败原因与验收提示写入通知；Cursor 的 `project_proof_requirements` 概念可借（`CONFIRMED` 存在，具体实现 `UNKNOWN`）。
2. **槽位环境与治理元数据扩展**（高价值 / 低成本 / 低风险，待办）：给 `MasterWorkerSlot` 增加可选的环境类型、worktree 来源、基线提交、保留策略、所有权、创建/最近访问时间等；需兼容旧 `master-worker.json`。
3. **清理/删除安全原语**（高价值 / 低成本 / 低-中风险，待办）：借鉴 Cursor 的清理租约、持有集、路径包含校验、symlink 安全体积统计与上限；COAX 当前只有「`purge=true` 且为空目录才删」。
4. **Worker 最小权限与可选受限能力**（高价值 / 中成本 / 中风险，待办）：COAX 主从 Worker 目前在 MCP 角色上是 `primary`，继承 primary 工具面/令牌；先收口 Worker 默认工具面与令牌，再评估可选 `READONLY`/白名单（不新增固定职责角色）。
5. **Worker 调度语义、队列与进度/需关注通知**（高价值 / 中成本 / 中风险，待办）：补 Worker 级并发/队列/优先级与进度、需关注、排队跟进等通知类型（与批量派发、TODO 自动驾驶接入合流），保留现有 `pending/ack`、`wait.cursor` 与立即返回语义。
6. **其余后续项**：可观测性、验证基线补齐、托管工作树管理页/上限、真实 git worktree 模式（显式切换、需用户确认）、SSH 远端、克制的新会话环境选择、接口/存储健壮性清理；Projects/Team/cloud 只借概念不移植。

### 0.3 已实施 vs 待办（速览）

- **已在本轮基线实施（代码中已存在）**：P0 主从闭环（转换/槽位/空目录/注入/六工具/通知/toast+飞书/视觉/设置）、`worker_wait` 立即返回默认开启且可切换长轮询（`d1bf7e3`）、Master 身份注入补充派活约束（`f2e4597`）、探针写保护与 `MW0`（`6d42066`）；以上均 `CONFIRMED`（§2.3、§5.2）。
- **待办（本轮仅分析规划，未改源码）**：§5.3 路线表中的 O1–O13；其中 O1–O3 为低成本优先项，O4–O6 为安全/调度/观测核心补齐，O7–O13 为依赖项、较大改造或长效治理。
- **OpenBot 机制**：待 `dev1` 文档出现后追加整合（§3.5 为预留占位，不臆测内容）。

## 1. 范围、基线版本与证据口径

### 1.1 基线与范围

- COAX 基线：`dev2` 分支 @ `2518261`（2027-01-01）。相关近期提交：
  - `d1bf7e3 feat: 新增 worker_wait 立即返回开关（默认开启）`
  - `f2e4597 feat: Master 注入补充派活约束`
  - `6d42066 fix: 探针运行不再改写真实工作区主从状态`
  - `d0e5860 docs: 梳理主从工作区设计与实现基线`
  - `25d0a6e docs: 对比 Cursor 多 agent 模式与 COAX 主从工作区`
  - `2518261 docs: 索引新增 Cursor 对比与主从基线两篇 TODO`
- Cursor 目标：本机已安装 `D:\Programs\cursor\resources\app`（Cursor 3.37.9 / VSCode 1.151.1 / build-commit `7dd8d6c50e5b31703f6680c0f888041fe403ee92`），只读静态分析；未启动客户端、未登录账号、未运行时验证。`CONFIRMED`（`package.json`、`product.json`、`molten/dist/build-commit`）。
- 设计归档：`docs/design/done/2027-01-01-git-worktree-task-routing-todo.md`（P0 归档 + §9.5 探针隔离修复）；`docs/design/BACKLOG.md` §2.31（P1/P2 登记）。
- 本轮约束：只新增/提交这份合并文档；不改源码、不改 `docs/design/README.md`、不 push/rebase/merge、不运行探针。

### 1.2 证据标签定义

| 标签 | 含义 |
|---|---|
| `CONFIRMED` | 本轮直接读到的代码、字符串、结构、枚举、设计记录或产物位置（文件/行:列/字节偏移/REA evidence id）；也包括文档中已记录的历史验证结果（标注为「文档记录」） |
| `INFERRED` | 由静态证据、架构对比或缺失能力推断出的行为、价值排序与落地建议，未经运行时验证 |
| `UNKNOWN` | 运行时可达性、后端/云端行为、默认开关实际生效、未覆盖文件路径、本轮未运行的真实宿主/探针结果等 |

### 1.3 合并来源文档

- `2027-01-01-coax-master-worker-baseline.md`：COAX 侧完整基线（源码读码，事实+推断）。
- `2027-01-01-cursor-multi-agent-vs-coax-master-worker.md`：Cursor 侧 REA/只读静态分析、对比矩阵与建议排序。
- 合并后以本文档为统一入口；两份来源文档保留原始细节与证据偏移（尤其 Cursor `@行:列` 与 REA evidence id），本文保留其关键证据引用与标签。

## 2. COAX Master-Worker 现状基线（dev2 @ 2518261）

### 2.1 已确认设计与决策（`CONFIRMED`，文档记录）

| 编号 | 决策 | 出处 |
|---|---|---|
| D-1 | 只创建空目录，不自动 `git worktree add`；Worker 自行决定是否拉取仓库；真实 worktree 模式列为 P1 | 设计文档 §4.2、§7（`done/2027-01-01-git-worktree-task-routing-todo.md`） |
| D-2 | Master 注入数量 `x` = `.wci/worktrees` 下现存 `dev*` 目录数，发送前现算 | 设计文档 §4.3、§7 |
| D-3 | 转换工作区不改写已有会话；转换后首个新会话成为 Master | 设计文档 §4.2、§7 |
| D-4 | 会话流显示 agent 实际收到的完整注入文本，不隐藏 | 设计文档 §4.3、§7 |
| D-5 | 槽位编号不跨应用进程延续；重启后按存活会话从 Master → dev0 重新开始 | 设计文档 §9.3；`MainWindowViewModel.MasterWorker.cs:96-111` |

### 2.2 实现链路（`CONFIRMED`，当前 `dev2` 源码）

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

### 2.4 能力边界与缺口（事实 + 推断 + 未知）

| 编号 | 维度 | 事实（`CONFIRMED`，证据） | 缺口/影响（`INFERRED`，除非另标） |
|---|---|---|---|
| G1 | 真实 git worktree | 仅 `Directory.CreateDirectory` 建空目录，不执行 git，`.wci/` 被忽略，无分支/基线/差异/合并字段（`MasterWorkerStore.cs:684-691`、D-1） | 无 worktree 生命周期、分支隔离、差异统计、合并/冲突处理；Worker 需自行决定如何获取仓库 |
| G2 | Worker 权限面 | `McpRoleFor` 非 Master 一律 `primary`；Worker 用 primary token，获得 primary 工具面（`SessionController.cs:191-192,320`、`Agent.cs:1916-1971`、`McpToolSurface.cs:653-676`） | 名为 Worker 但具有 TODO 写、Workbench Worker 管理、computer use 等 primary 能力，缺最小权限；影响面未在真实宿主实测（`UNKNOWN`） |
| G3 | 路径/写入隔离 | 无路径 ACL；审批（`ApprovalAskMode`）与写守卫全局（`Agent.cs:1989-2046`） | Worker 可写主工作区或其它目录；审批无法按角色区分（安全风险需产品确认） |
| G4 | 创建参数/配置 | `worker_create` 仅 `title`/`prompt`，无 `agent?`/`model?`；无可指定审批档位（`MasterWorker.cs:258-290`、`McpBridge.cs:683-690`） | 无法按 Worker 选择 agent/模型；与设计文档 §4.4 声明不一致 |
| G5 | 批量派发/队列/TODO | 无批量创建、任务队列、优先级、Worker 并发上限（设计文档 §5 P1-1/P2-3）；TODO 自动驾驶直接走 `SessionController.CreateAsync`，不走槽位/注入（`Todo.cs:207-258`） | 无法一次性派发多任务并排队调度；TODO 自动驾驶在启用主从模式时不自动路由到 Worker，且绕过身份注入（`CONFIRMED` 代码路径，影响属 `INFERRED`） |
| G6 | 验收与合并 | 仅 Master 注入协作规则文本；通知无 diffstat/文件列表/测试结果字段；无自动验收/合并（`MasterWorker.cs:137,579-630`、`MasterWorkerCoordinator.cs:7-60`） | 验收/合并完全手工；缺少结构化证据与合并前确认/回滚保护 |
| G7 | 通知存储/消费语义 | `notifications.jsonl` 追加不轮转；`ack` 与 `wait.cursor` 独立，同一通知可被 `worker_wait` 读到且随后仍注入 Master；加载异常静默降级（`MasterWorkerCoordinator.cs:70-139,176-235`） | 文件无界增长；双游标可能重复处理（设计如此，是否预期需确认）；无送达重试状态/TTL/指标 |
| G8 | 清理/保留/安全原语 | 仅 `worker_delete purge=true` 且空目录才删（有界 4s 重试）；无清理租约、持有集、路径包含校验、symlink 安全体积统计、数量/体积上限（`MasterWorker.cs:465-550`、`MasterWorkerStore.cs:750-756`） | 孤立 `dev*` 目录长期保留并计入注入数量；真实 worktree/清理上线前缺安全基础（`CONFIRMED` 缺口，价值/风险 `INFERRED`） |
| G9 | 工具/协议一致性 | `worker_cancel.force` 未读取；`worker_wait` 立即模式下 `timeoutMs` 不生效；`worker_send wait=true` 可能长等（`MasterWorker.cs:292-390,439-463,551-575`、`McpBridge.cs:692-699`） | 调用方误用参数/超时；需统一 schema 与语义 |
| G10 | SSH 远端 | `BuildSessionMcpServers` 的 SSH 分支仅下发 `chatacp-todo`，不含 `chatacp-master`（`Agent.cs:1922-1931`）；存储注释称走 `WorkspaceStore`（`MasterWorkerStore.cs`） | SSH 下 Master 无法使用主从工具面；远端路径/通知/发现未实测（`UNKNOWN`，设计文档 §9.4/P2） |
| G11 | 资源/回收 | Master/Worker 共享 `sessions.maxSessions`（缺省 6）与空闲回收；Worker 无独立配额（`Agent.cs:847-946`、`SessionController.cs:199-233`） | Worker 数量挤占普通会话上限；空闲回收后 `worker_list` 状态可能为 `reclaimed`，调用方需了解按需恢复语义 |
| G12 | UI/可观测 | 只有侧栏徽标、会话行状态、toast、飞书、`masterworker` 日志与 `worker_list`；无 Worker/任务面板（设计文档 §4.6、§5 P1-3） | 用户无法查看各槽位目录占用、分支状态、保留策略或批量清理；跨 Worker 汇总缺失 |
| G13 | 持久化并发 | `MasterWorkerStore` 用进程内 `Gates` 锁；`WorkspaceStore` 注释远端无跨进程锁；`AppendText` 本机 `FileStream` 追加非原子（`MasterWorkerStore.cs:76-77`、`WorkspaceStore.cs:13-20,81-97`） | 多实例/崩溃时可能并发写或半行 JSONL；无文件锁/校验修复策略 |
| G14 | 命名/计数口径 | `CountDevDirectories` 统计 `dev*` 前缀任意目录；槽位编号/发现只认 `dev<数字>`（`MasterWorkerStore.cs:261-279,693-712`） | 手工建立 `dev-foo` 等目录会计入注入数量但不成为槽位 |
| G15 | 真实环境验证 | 设计文档 §9.4 列未验证 SSH、浅色主题、真实鼠标右键、真实大模型空目录行为；探针依赖 mock 指令；本轮未跑构建/探针（§6） | 真实模型是否遵循角色/路径约束无自动化证据（`UNKNOWN`） |

## 3. 可借鉴机制（Cursor 静态证据为主，OpenBot 预留）

> Cursor 证据来自 `2027-01-01-cursor-multi-agent-vs-coax-master-worker.md` 的只读静态核对与 REA 分析；位置格式 `文件 @行:列（offset 字节偏移）`；REA evidence id 见 §7.1。REA 对巨型 `engine.cjs`/`chat-engine.cjs` 未完成全量分析，六文件结构图仍有 1776 个未选中文件——未命中不等于不存在（`UNKNOWN`）。

### 3.1 会话内 subagent / Task 体系（`CONFIRMED` 结构/字段；运行时 `UNKNOWN`）

- `TaskMode = UNSPECIFIED / AGENT / PLAN`；`CustomSubagent` 字段含 `full_path,name,description,tools*,model,prompt,permission_mode,is_background,plugin?,marketplace?,plugin_id?,marketplace_id?,force_default_model,source?`（`molten/dist/engine/engine.cjs` @69:128467 / offset 552653）。`CONFIRMED`（字段存在）
- 子代理权限 `SubagentPermissionMode = UNSPECIFIED / DEFAULT / READONLY / AGENT_ONLY`；执行环境 `SubagentExecutionEnvironment = UNSPECIFIED / LOCAL / CLOUD`；后台原因 `SubagentBackgroundReason = UNSPECIFIED / AGENT_REQUEST / USER_REQUEST / QUEUED_FOLLOW_UP`（`engine.cjs` @69:128065 / offset 552251 附近）。`CONFIRMED`
- 后台任务完成原因枚举：`TASK_FINISHED / TASK_PROGRESS / WORKER_REPARENTED / WORKER_MESSAGE / WORKER_NEEDS_ATTENTION / PROJECT_SESSION_MESSAGE`；`out/main.js` @91:165876（offset 1135904）同样存在。`CONFIRMED`
- 会话状态持久化含 `subagentStates / subagentThreads / subagentRunsByParentToolCallId / communicateUpdateStatesByParentToolCallId / subagentStateRefs / usesSendMessage`（`engine.cjs` @52:208/372/532、@69:341840）。`CONFIRMED`
- **可借鉴**：`READONLY`/工具白名单/前后台与完成原因分类；**不移植**完整 subagent 体系与云端执行路径（`INFERRED`）。运行时拦截效果与调度行为 `UNKNOWN`。

### 3.2 Projects / Team 协作层（`CONFIRMED` 开关/文案；可用性 `UNKNOWN`）

- 多个 Projects/团队特性开关**默认 false**：`project_agent_team_store`、`project_coordinator_side_chats`、`project_coordinator_worker_rows`、`project_local_worker_improvements`、`project_proof_requirements`、`project_reply_threads`、`project_worker_side_chats`、`projects_external_task_board` 等（`workbench.glass.main.js` @62:182062 / offset 638176 起）。`CONFIRMED`
- 界面/协议文案强调并行 agent、团队共享与证明要求；存在 `isProject`、`ownedByTeammate`、`isReadOnlyForViewer`、`isInSharedProject`、`sharedProjectRootId`、`subagentParentId`、`subagentTypeName`、`isSideChat` 等判断；`agent.v1.ThreadReply { message_id, root_id }` 等线程结构（`workbench.glass.main.js` @601:13322、@20285/20287、@66:519581 等）。`CONFIRMED`
- **判断**：Projects/Team/cloud 多为默认关闭且依赖账号/后端，与 COAX 本地/SSH 单机多槽位定位偏离；只吸收 proof（验收证据）、ownership、readonly、reply/thread 等数据模型概念，不整体移植（`INFERRED`）。运行时放量与后端行为 `UNKNOWN`。

### 3.3 执行环境与工作树治理（`CONFIRMED` 结构/代码；运行时强制 `UNKNOWN`）

| 机制 | 证据 | 可借鉴点 |
|---|---|---|
| 会话环境三态 `local / worktree / cloud` 与已有 worktree 选择 | `new-agent-pane-DWDO5n3I.js` @11:6475、@11:18921–20228、@11:21336、@11:25895、@11:34850、@11:36099、@11:37271 `CONFIRMED` | 可选环境覆盖（COAX 保持自动路由为主，克制引入） |
| 托管 worktree 环境字段：`type:"worktree"`、`worktreePath`、`ownership`（缺省 `"unknown"`）、可选 `worktreeId`、`sourceRepoRootPath`、`sourceEnvironment`、`retentionPolicy`、`status`、`carriedChanges:{baseCommit, tree}` | `out/main.js` @591:517742–518050（offset 3460133 起）`CONFIRMED` | 槽位治理元数据（O2）与真实 worktree 元数据基础 |
| 管理设置页：按 `sourceRepoRoot` 分组、关联活跃 agent、创建/最近访问时间、`Grove isn't serving this worktree`/`Unavailable` 状态、移除/删除、空态 | `managed-worktrees-settings-CdI4N6Sf.js` @2:1872、@2:2256 `CONFIRMED`（UI 代码/字符串） | 托管管理页（O8）与状态展示 |
| 管理 RPC：`managedWorktrees` 的 `list/remove/limits/setLimits`；默认 `{maxCount:25, maxTotalSizeGb:50}`，校验范围 `1–500` / `0–1000` | `managed-worktrees-rpc-CWCUejyn.js` @2:172–258（offset 556）`CONFIRMED`（前端 schema/默认值/范围） | 数量/体积上限参考（COAX 需结合 `maxSessions` 缺省 6 调整） |
| 清理服务：单 `activeLease`（`leaseId/owner/reason/startTime`）、`heldWorktrees`（按 owner 的 `worktreePaths/pending`）、`reportHeldWorktrees/getHeldWorktrees`、IPC 断开 `releaseCleanupLeasesForOwner`；`worktreeSizeWalk` 区分符号链接/目录、跳过 `.git`；路径包含校验 `worktreePathContainment` | `out/main.js` @674:30113 起至约 offset 4097555 `CONFIRMED`（主进程服务代码） | 清理安全原语（O3）；是否实际强制 `UNKNOWN` |
| Grove 客户端 `GROVE_RECLAIM_VERSION` / `GROVE_WORKTREE_CAPABILITIES`；排除 `.cursor/worktrees`、`.cursor/agents` 扫描并保护 `.cursor/retention-policy.json` 等；`worktree-limits.json`、`engine.unfinished-worktree-creates` | `grove-client.cjs` @2:5046（offset 5443）、@61:6802–7855；`host.cjs` @28:13076、@72:58376 `CONFIRMED` | 回收/回退/保留策略与活性任务思路（具体行为 `UNKNOWN`） |
| 埋点：`worktree.create_ms / create_failed / send_wait_ms / remove_attempt / grove_fallback_ms / grove_reclaim / grove_reattach` | `out/main.js` 字符串 `CONFIRMED` | 结构化观测指标（O6） |

### 3.4 调度、通知与默认偏好（`CONFIRMED` 字符串/默认值；运行时策略 `UNKNOWN`）

- 主进程默认偏好：`newAgentDefaultEnvironment:"last-used"`、`projectCoordinatorEffort:"low"`、`projectAgentPlacement:"takeover"`；环境候选 `["last-used","cloud","local","new-worktree","shared-pool","remote-control"]`；存在 queue/steer/stop-and-send 发送模式字符串（`host.cjs` @12:40422 附近 offset 168227/173382）。`CONFIRMED`
- 默认上限 `maxCount=25`、`maxTotalSizeGb=50`；`worktree-limits.json` 由主进程管理（见 §3.3）。`CONFIRMED`
- `BackgroundTaskCompletionReason` 含 `TASK_PROGRESS`、`WORKER_MESSAGE`、`WORKER_NEEDS_ATTENTION`、`WORKER_REPARENTED`、`PROJECT_SESSION_MESSAGE`；`SubagentBackgroundReason` 含 `QUEUED_FOLLOW_UP`（`engine.cjs` @69:128065、`out/main.js` @91:165876）。`CONFIRMED`（枚举存在）
- **可借鉴**：进度/需关注/排队跟进等通知类型与 Worker 级并发/队列语义（O5）；具体交互差异与调度策略 `UNKNOWN`；不照搬云端/Project 相关后端。

### 3.5 OpenBot 机制（预留，待整合）

- **当前状态**：`docs/design/todo/2027-01-01-openbot-multi-bot-collaboration.md` 由 `dev1` 并行产出；截至本合并文档提交时尚未出现在 `dev2` 工作树中（`Test-Path` 为 false）。`CONFIRMED`（提交前检查）
- **本节处理**：预留章节；不臆测 OpenBot 内容。待 Master 通知后，将依据 `dev1` 文档补充 OpenBot 的协作原语、证据标签（`CONFIRMED/INFERRED/UNKNOWN`）并将可借鉴项合入 §4 对比矩阵与 §5 路线表。
- **未验证/未知**：OpenBot 侧所有机制、运行时行为、与 COAX/OpenBot 接口对接方式均为 `UNKNOWN`，待后续整合。

### 3.6 保留的 COAX 既有优势（`CONFIRMED`，不建议为对齐 Cursor 而削弱）

- 宿主侧持久化通知与注入：`notifications.jsonl` + `notifications.ack` + 独立 `wait.cursor`；Master 忙碌/关闭/缺失期间通知不丢，成功发送才 ack（`MasterWorkerCoordinator.cs`、`MasterWorker.cs:647-707`）。Cursor 静态产物未见等价本地通知投递证明（`UNKNOWN`）。
- `worker_wait` 默认立即返回且可切长轮询：宿主自动注入不依赖轮询，Master 无需空等（`d1bf7e3`；`MasterWorker.cs:551-575`）。
- 身份注入可见（D-4）：会话流显示发给 agent 的完整文本，可审计且可探针核对。
- 槽位按存活会话重算、失联槽位回收且目录保留（D-5），探针写保护避免 `--shot` 改写真实工作区状态（`6d42066`）。

## 4. 对比矩阵

| 维度 | Cursor（已安装 3.37.9 产物，静态证据） | COAX Master-Worker（dev2 @ 2518261） | 判断/差距（`INFERRED` 除备注外） |
|---|---|---|---|
| 工作单元与隔离 | 会话内 subagent（TaskV2；自定义工具/模型/权限/前后台）+ 会话级环境（local/worktree/cloud）；worktree 是带元数据的托管环境。`CONFIRMED`（结构）；运行时 `UNKNOWN` | Master/Worker 都是普通会话；Worker 绑定 `.wci/worktrees/devN` 空目录（D-1）不是真实 git worktree。`CONFIRMED` | COAX 缺真实 git 隔离/分支/合并；「两角色+宿主注入」贴合无感知路由；但空目录不等于仓库隔离 |
| 协作层与角色 | Projects/Team/teammates 多开关默认 false；coordinator、ownership、sharedProjectRootId、只读查看、线程回复等概念；云端依赖后端。`CONFIRMED`（代码/文案）；可用性 `UNKNOWN` | 固定 Master/Worker，无 duty/账号团队层；Master 通过 `chatacp-master` 工具管理 Worker；无只读角色。`CONFIRMED` | 不搬 Projects/Team；可借 ownership、只读/白名单、proof/thread 概念 |
| 权限与可见性 | CustomSubagent `READONLY/AGENT_ONLY` 与工具集；Projects `isReadOnlyForViewer`/`ownedByTeammate` 等判断。`CONFIRMED`（字段/分支）；运行时拦截 `UNKNOWN` | 仅 `chatacp-master` 按 Master 角色门控；但主从 Worker MCP 角色=`primary`、用 primary token（继承 TODO 写/workers/computer use），审批/写守卫全局，无路径 ACL。`CONFIRMED`（源码路径） | **COAX 最大权限缺口**：Worker 名义与权限面不一致；`McpPolicy.CanWrite` 的 worker 限制不覆盖主从 Worker（`INFERRED` 影响） |
| 调度与任务生命周期 | queue/steer/stop-and-send 模式字符串、`projectCoordinatorEffort/placement`；后台完成原因区分 progress/message/needs-attention/reparent；`QUEUED_FOLLOW_UP`。`CONFIRMED`（枚举/字符串）；实际调度 `UNKNOWN` | `worker_send` 忙碌入队、`wait=true` 等待；通知仅 completed/failed/cancelled；无 Worker 级并发/队列/优先级；TODO 自动驾驶未接入槽位。`CONFIRMED` | COAX 应补进度/需关注通知与 Worker 队列，同时保留现有可靠投递/游标优势 |
| 环境元数据与保留策略 | worktree 环境含 ownership/worktreeId/sourceRepoRootPath/sourceEnvironment/retentionPolicy/status/carriedChanges；host 默认 `last-used`。`CONFIRMED` | 槽位只有名称/角色/目录/会话绑定/状态/摘要/更新时间。`CONFIRMED` | 低成本先扩元数据（O2），为真实 worktree/清理/统计铺路 |
| 工作树管理与上限 | `managedWorktrees` RPC（list/remove/limits/setLimits）、管理页按源仓库分组；默认 25 个/50 GB，范围 1–500/0–1000。`CONFIRMED`（前端/文案/服务代码）；服务端是否强制 `UNKNOWN` | 无上限设置/管理页/占用可见性/关联会话分组；侧栏仅槽位徽标。`CONFIRMED` | 中价值，依赖安全原语与元数据；适合与 Worker 状态面板合并做（O8） |
| 清理与安全 | 单清理租约、持有集、IPC 断开释放、symlink 安全体积遍历、路径包含校验、扫描排除 `.cursor/worktrees` 等。`CONFIRMED`（代码）；实际效果 `UNKNOWN` | 仅 `purge=true` 且空目录删除（有界重试）；无租约/持有集/上限/路径包含/链接安全统计/自动清理。`CONFIRMED` | 高价值低成本：任何真实 worktree/自动清理前应先落安全原语（O3） |
| 通知与验收证据 | `project_proof_requirements` 等概念（默认 false）；后台原因枚举含 progress/needs-attention；`project_proof_requirements_seen` 字段。`CONFIRMED`（概念存在，实现 `UNKNOWN`） | `WorkerNotice` 仅回合结束摘要/错误；无 diffstat/文件列表/分支/验收结果；Master 注入协作规则但无结构化证据。`CONFIRMED` | 低成本优先做通知证据化 + 验收提示（O1），不照搬 Projects 后端 |
| 可观测性/恢复 | worktree 创建/清理/回退/回收埋点、`engine.unfinished-worktree-creates`、管理页不可用状态。`CONFIRMED`（字符串/字段） | 日志 `[masterworker] ...`；通知/游标落盘可重启补投；槽位按存活重算；无结构化计数/健康面板。`CONFIRMED` | 低成本补结构化计数与槽位健康状态（O6） |
| OpenBot | 待 `dev1` 产出文档后整合（`2027-01-01-openbot-multi-bot-collaboration.md`） | 无已知改动/证据 | `UNKNOWN`（预留） |

## 5. 优化路线（按价值 / 成本 / 风险排序）

### 5.1 状态与排序口径

- **已实施（本轮基线）**：在 `dev2 @ 2518261` 代码/文档中已经存在并可由源码或提交记录核对；不是本文档本轮修改的产物。
- **待办**：尚未实现的候选；本文档只规划，不改源码。
- 排序维度：价值（对用户目标/安全/可靠性的提升）、成本（改动面与实现复杂度）、风险（兼容性/数据安全/运行时不确定性）；排序为基于现有证据的 `INFERRED`。

### 5.2 已在本轮基线实施（当前代码已具备，无需重复立项）

| 编号 | 已实施项 | 关键内容 | 证据 | 状态 |
|---|---|---|---|---|
| I1 | 主从工作区 P0 闭环 | 右键转换/退出；`master-worker.json` 槽位表；Master 根目录/Worker `.wci/worktrees/devN` 空目录；身份注入与数量重注入；六个 MCP 工具；完成通知落盘/自动注入/toast+飞书；侧栏与 rail 视觉、槽位徽章；设置页；探针 MW 系列 | 设计文档 `done/2027-01-01-git-worktree-task-routing-todo.md` §4、§9；源码见 §2.2 | 已实施（`CONFIRMED`） |
| I2 | `worker_wait` 默认立即返回开关 | `masterWorker.workerWaitImmediate` 缺省 `true`；有未读立即取一条并推进 `wait.cursor`，否则 `{ok:false,timeout:true,immediate:true}`；关闭恢复长轮询；宿主注入独立 | 提交 `d1bf7e3`；`MainWindowViewModel.cs:692-693`、`Settings.cs:636-657`、`MasterWorker.cs:551-575`、`McpBridge.cs:692-695`、`McpCoordinator.cs:204-235` | 已实施（`CONFIRMED`） |
| I3 | Master 注入补充派活约束 | Master 注入追加「不要过多替Worker设计实现，只交代目标、约束与验收；优先复用空闲Worker并行派活，尽量少新建会话与worktree。」 | 提交 `f2e4597`；`MainWorker.cs:137`；探针 expected 同步 | 已实施（`CONFIRMED`） |
| I4 | 探针写保护与 `MW0` | 探针构建运行（`--shot`/`COAX_PROBE_*`）默认保护未登记工作区：不受槽位解析/注入/落盘/建目录影响；仅 `master-worker` 探针临时工作区放行；`MW0` 断言配置逐字节不变 | 提交 `6d42066`；`MasterWorkerStore.cs:64-74,169,224,340,357,396,657,670,687`、`Coordinator.cs:121-137`、`MainWindow.MasterWorkerProbe.cs:218`、设计文档 §9.5；文档记录 `master-worker total=31 pass=31` | 已实施（`CONFIRMED`） |
| I5 | 探针覆盖扩展 | 当前源码 `Check("MW...")` 30 处（新增 `MW0`、`MW7c`）；`MW7c` 覆盖开关 OFF 长轮询/ON 立即返回与写盘往返 | `MainWindow.MasterWorkerProbe.cs:218,789` 等；设计文档 §9.2/§9.5 | 已实施（`CONFIRMED`） |

### 5.3 待办路线表（按价值/成本/风险排序）

| 排序 | 编号 | 候选优化项 | 价值 / 成本 / 风险 | 现状与目标 | 证据/来源（保留标签） | 状态 |
|---|---|---|---|---|---|---|
| 1 | O1 | **完成通知证据化与验收提示** | 高 / 低 / 低 | 现有 `WorkerNotice` 仅有状态+摘要（600 字）；新增字段：改动文件列表、diffstat、工作树 HEAD/分支/最后提交、测试或验收证据摘要、可选建议状态（待验收/可合并/需关注）；Master 协作规则可要求先核对证据再合并；可选显式验收/合并动作（默认不自动合并） | COAX `MasterWorkerCoordinator.cs:7-60`、`MasterWorker.cs:579-630,674`；Cursor `project_proof_requirements` 开关默认 false（`workbench.glass.main.js` @62:182062）、`project_proof_requirements_seen`（@66:519581）`CONFIRMED` 概念、实现 `UNKNOWN`；来源：Cursor 排名 1 / 基线 M3 | 待办（`INFERRED` 方案） |
| 2 | O2 | **槽位环境与治理元数据扩展** | 高 / 低 / 低 | 给 `MasterWorkerSlot` 增加可选、向后兼容字段：`EnvironmentType`（如 empty-dir/local-worktree）、`WorktreeId`、`Ownership`、`SourceRepoRootPath`、`BaseCommit`/`BaseTree`、`RetentionPolicy`、`Status`、`CreatedAt`/`LastAccessedAt` 等；读写/迁移/探针同步；保留旧 JSON 兼容 | Cursor worktree 环境字段 `out/main.js` @591:517742–518050 `CONFIRMED`；COAX `MasterWorkerStore.cs:7-47,90-130`；来源：Cursor 排名 2 / 基线 G1/G8 | 待办（`INFERRED` 落地） |
| 3 | O3 | **清理/删除安全原语** | 高 / 低 / 低–中 | 在 `worker_delete`/purge 与未来 worktree 清理前加入：单活动清理租约（owner/reason/leaseId/startTime）、按 owner 持有集报告与释放、归一化路径前缀包含校验（分隔符安全）、symlink 不跟随的体积统计（跳过 `.git`）、删前空目录/占用/会话绑定检查；保留现有「purge 只删空目录」承诺直到显式清理路径 | Cursor `out/main.js` @674:30113 起（`WorktreeCleanupMainService`、`worktreeSizeWalk`、`worktreePathContainment`、`releaseCleanupLeasesForOwner`）`CONFIRMED`；COAX `MasterWorker.cs:465-550`、`MasterWorkerStore.cs:750-756`；来源：Cursor 排名 3 / 基线 M7 | 待办（基础已有：空目录 purge 与有界重试） |
| 4 | O4 | **Worker 最小权限与可选受限能力** | 高 / 中 / 中 | 第一阶段：为主从 Worker 提供独立 MCP 角色/令牌（或让 `McpRoleFor` 对 Worker 槽返回受限角色），默认不下发 TODO 写、chatacp-workers 变更、computer use；第二阶段（可选）：`READONLY`/工具白名单能力并记录在槽位元数据；避免恢复 designer/developer/reviewer 固定 duty/workflow | COAX `SessionController.cs:191-192,320`、`Agent.cs:1916-1971,1950-1951`、`McpToolSurface.cs:653-690`、`McpPolicy.cs:21-48`、`LocalMcpTokens.cs:14-30` `CONFIRMED`；Cursor `SubagentPermissionMode READONLY/AGENT_ONLY`、`CustomSubagent.tools*`（`engine.cjs` @69:128065/128467）、`isReadOnlyForViewer`（`workbench.glass.main.js` @601:13322）`CONFIRMED` 字段，运行时拦截 `UNKNOWN`；来源：基线 M1/G2 + Cursor 排名 8 | 待办（安全缺口 `CONFIRMED` 代码路径；影响 `INFERRED`） |
| 5 | O5 | **Worker 调度语义、队列、批量派发与进度/需关注通知** | 高 / 中 / 中 | 增加 Worker 级并发上限/等待队列/优先级（可复用现有会话队列与 `ProcessBudget` 思路）；批量/连续派发接入槽位；TODO 自动驾驶与 Super 统一槽位/注入；`worker_create` 支持 `agent?`/`model?`；通知类型从回合结束扩展为进度、需要关注/阻塞、排队跟进/消息到达（过滤/列表可查）；保留现有 `pending/ack` + `wait.cursor` + 立即返回语义，不破坏既有调用方 | Cursor 完成原因枚举（`engine.cjs` @69:128065、`out/main.js` @91:165876）、`QUEUED_FOLLOW_UP`、host 发送模式（`host.cjs` @12:40422）`CONFIRMED`；COAX `Agent.cs:847-946`、`Todo.cs:207-258`、`AgentRuntime.cs:732-812`、`MasterWorker.cs:258-390`；来源：Cursor 排名 4 / 基线 M4、G4/G5 | 待办（已有：会话忙入队、`wait=true`、通知双游标） |
| 6 | O6 | **可观测性与故障诊断** | 中 / 低 / 低 | 为工作树/槽位创建失败、清理尝试/失败、槽位状态迁移、通知投递重试/失败/补投、等待积压记录结构化计数与原因；`worker_list`/日志/管理页暴露健康状态；保留现有 `[masterworker]` 日志 | Cursor 埋点字符串 `worktree.create_ms / create_failed / remove_attempt / grove_fallback_ms / grove_reclaim / grove_reattach` 与 `engine.unfinished-worktree-creates`（`out/main.js`、`host.cjs`）`CONFIRMED`；COAX `MasterWorker.cs` 日志、`Coordinator.cs`；来源：Cursor 排名 9 / 基线 M5 | 待办 |
| 7 | O7 | **验证基线补齐与探针加固** | 中 / 低 / 低 | 固化 `MW0/MW7c` 后的全量 `master-worker` 探针；补真实鼠标右键、浅色主题、SSH、真实 agent 空目录行为、权限收口后的 Worker 工具清单；评估 AOT 回归；按 `AGENTS.md` 用真实宿主证据而非单测 | 设计文档 §9.4/§9.5；`MainWindow.MasterWorkerProbe.cs`（30 Check）；来源：两份来源文档未验证项 | 待办（已有：30 个 `MW` Check；文档记录 §9.5 `total=31 pass=31`，本轮未复跑） |
| 8 | O8 | **托管工作树管理页与上限** | 中高 / 中 / 中 | 按源仓库分组展示槽位/关联会话（运行/空闲/失联/回收）、创建/最近访问时间、目录体积、分支/基线、健康状态；提供删除/清理（带确认与安全校验）与可配置数量/总体积上限（校验范围参考 Cursor，但结合 COAX `maxSessions` 缺省 6 调整）；可与 Worker 状态面板合并 | Cursor `managed-worktrees-rpc-CWCUejyn.js` @2:172–258（`maxCount:25`/`maxTotalSizeGb:50`、范围 1–500/0–1000）、`managed-worktrees-settings-CdI4N6Sf.js` @2:1872/@2:2256 `CONFIRMED`（前端/文案/服务代码）；COAX 设计文档 §5 P1-3/P1-4、§4.6；来源：Cursor 排名 6 / 基线 M8 | 待办（依赖 O2/O3 的元数据与安全原语；服务端强制在 Cursor 中 `UNKNOWN`） |
| 9 | O9 | **真实 git worktree 模式（P1-2）** | 高 / 中高 / 高 | 用户显式启用模式下：`devN` 缺失时执行 `git worktree add -b <branch> <dir> <base>` 或复用既有 worktree，记录基线/分支/保留策略/携带改动；提供差异/合并/清理动作与删除保护；缺目录/手工删除时给出可操作错误或重建策略；保留空目录模式作为兼容默认/可选模式，切换需用户确认并记录在槽位元数据 | COAX 设计文档 §5 P1-2、§7 D-1；Cursor worktree 字段 `out/main.js` @591、Grove 回收/回退/capabilities（`grove-client.cjs` @2:5046、@61:6802–7855）`CONFIRMED` 字段/符号，运行时行为 `UNKNOWN`；来源：Cursor 排名 5 / 基线 M2/G1 | 待办（需用户确认模式切换；依赖 O2/O3） |
| 10 | O10 | **SSH 远端主从模式** | 中 / 中高 / 高 | 在 SSH 分支经反向转发向远端 Master 暴露 `chatacp-master`；校验远端路径/通知追加与原子写/会话发现；或若暂不支持则在 UI/文档中明确禁用与提示 | COAX `Agent.cs:1922-1931`（SSH 仅 `chatacp-todo`）、`WorkspaceStore.cs:13-20,81-97`、设计文档 §9.4/P2-1 `CONFIRMED` 代码路径；远端行为 `UNKNOWN`；来源：基线 M9/G10 | 待办/未验证（P2） |
| 11 | O11 | **新会话环境选择与默认策略（克制引入）** | 中 / 中 / 中 | 保留 COAX 自动槽位路由（用户无感知路由要求），仅在创建入口提供可选覆盖（根目录/自动分配/指定已有槽位）与「最近使用环境」类默认偏好；不引入云端环境 | Cursor `new-agent-pane` 环境三态与 worktree 选择（@11:21336、@11:25895、@11:34850、@11:36099、@11:37271）、`newAgentDefaultEnvironment:"last-used"`（`host.cjs` @12:40422）`CONFIRMED`；COAX 设计文档 §4.2；来源：Cursor 排名 7 | 待办（低优先；须保持不破坏自动路由） |
| 12 | O12 | **接口/协议与文档一致性清理** | 中低 / 低 / 低 | 实现或移除 `worker_cancel.force`、`worker_create.agent?`；明确 `worker_wait` 立即模式下 `timeoutMs` 语义（忽略/文档化）；明确 `worker_send wait=true` 长等风险与超时；同步 `McpBridge` schema、工具描述、设计文档与探针期望；明确设置项作用域（全局 `agents.json` vs 工作区） | COAX `McpBridge.cs:683-699`、`MasterWorker.cs:258-290,439-463,551-575`、`Settings*.cs`；基线 G4/G9/G15 `CONFIRMED` 缺口；来源：基线 M10 | 待办（已有部分参数声明） |
| 13 | O13 | **存储并发与通知文件治理** | 中 / 中 / 中 | 评估 `master-worker.json` / `notifications.jsonl` 跨进程锁、追加原子性、半行/损坏恢复、轮转/压缩与 schema 版本；明确 `ack` 与 `wait.cursor` 双游标语义（是否允许双读、是否提供单一消费模式）；加强通知文件校验与可观测统计 | COAX `MasterWorkerStore.cs:76-77,167-187`、`MasterWorkerCoordinator.cs:70-163`、`WorkspaceStore.cs:13-20,81-97`、基线 G7/G13 `CONFIRMED` 代码结构，并发风险 `INFERRED`/未验证；来源：基线 M5/M11 | 待办（已有：本机 `AtomicFile` 写配置、进程内锁、jsonl 追加） |
| — | O14 | **Projects/Team/云端协作层（只借概念不移植）** | 低–中价值 / 高成本 / 高风险 | 只吸收 proof（验收证据）、ownership、readonly、reply/thread、side chat 等数据模型概念（合入 O1/O2/O4）；不实现 teammates/共享项目/云端并行 agent/外部任务板 | Cursor 特性开关默认 `false`（`workbench.glass.main.js` @62:182062）、Projects 文案（`nls.messages.json`）、线程/团队判断（@601/@20285 等）`CONFIRMED`；可用性 `UNKNOWN`；来源：Cursor 排名 10 / §6.1 | 不移植（`INFERRED` 建议） |

### 5.4 分阶段执行建议（`INFERRED`）

1. **第一批（小步、低风险、可独立探针）**：O1、O2、O3、O6。均为只增强数据与安全基础，不改变既有自动路由/通知消费语义；需同步更新 `MasterWorkerSlot` 读写兼容与探针回归。
2. **第二批（安全与核心调度合流）**：O4、O5、O7。先收口 Worker 权限面并扩展探针覆盖，再做 Worker 队列/批量派发/进度通知（与 `BACKLOG.md` §2.31 的 P1-1 合流）；O4 与 O5 需产品确认 Worker 能力矩阵（是否需要 TODO 写/computer use）后落地。
3. **第三批（工作树治理与真实模式）**：O8、O9。建立在 O2/O3 的元数据与安全原语之上；真实 git worktree 模式与当前空目录模式的行为差异必须由用户显式确认并记录在设置/槽位元数据中。
4. **并行/后续**：O10（SSH）、O11（克制环境选择）、O12（接口清理）、O13（存储健壮性）；O14 明确不移植。
5. **文档同步**：OpenBot 文档出现后，在 §3.5 追加整合并更新 §4/§5；保持 `docs/design/README.md` 由其他流程维护（本合并任务不改）。

## 6. 本轮未验证项与风险

- **本轮未运行构建、AOT 与任何探针**：只整合分析文档。当前 `dev2` 探针源码含 30 个 `MW` 断言；设计文档 §9.5 记录过 `master-worker total=31 pass=31`、§9.2 记录此前 `29/29`，均属文档记录，本轮未复跑。
- **Cursor 运行时未验证**：未启动 Cursor 客户端、未登录、未做 UI/网络抓包；所有 Cursor 运行时行为（后台任务调度、子代理权限拦截、Projects/Team 放量、Grove 回收/回退、管理上限是否服务端强制、环境选择交互）为 `INFERRED` 或 `UNKNOWN`。
- **REA 覆盖限制**：`engine.cjs`、`chat-engine.cjs` 全量分析因 V8 heap/别名状态上限失败；六文件结构图仍有 1776 个未选中文件，trace 只覆盖部分节点（§3/§7.1 保留 evidence id），未命中不能断言能力不存在。
- **COAX 权限/隔离影响推断**：G2/G3 的“Worker 继承 primary 工具面”“可写主工作区”来自源码路径与配置事实 + 推断，未在真实宿主抓取 Worker 会话 MCP 工具清单或验证写入拦截。
- **SSH/浅色主题/真实鼠标右键/真实模型空目录行为**：沿用设计文档 §9.4 未验证项；SSH 下 `chatacp-master` 不下发为读码结论，未在远端会话验证。
- **存储并发与资源指标**：多实例写 `master-worker.json`、半行 JSONL、崩溃恢复未做故障注入；Worker 并发数量、会话上限挤占、通知文件增长、`worker_list`/投递延迟未测量。
- **OpenBot**：`docs/design/todo/2027-01-01-openbot-multi-bot-collaboration.md` 在提交前不存在（`Test-Path` false）；本文 §3.5 为空占位，OpenBot 相关机制全部为 `UNKNOWN`。
- **基线行号漂移**：COAX 源码行号基于 `dev2 @ 2518261`；后续提交可能移动行号，引用方法名/提交 hash 作为辅助定位。

## 7. 参考证据索引

### 7.1 Cursor 产物与 REA 证据（只读，`D:\Programs\cursor\resources\app\`）

- 版本：`package.json`（`3.37.9`）、`product.json`（VSCode `1.151.1`）、`molten/dist/build-commit`（`7dd8d6c50e5b31703f6680c0f888041fe403ee92`）。`CONFIRMED`
- REA 分析记录：分析父 `ev_b4eabd0c3da143e9bf0857f4a324617d959663fd3fbbc6fb5a4946e291719623` / 摘要 `ev_4cb69dc290450171ce3840b4a8c92884dcb0f2e140d10232a911289092aae662`（`molten/dist` 六文件结构模式，670,410 AST 节点、993 finding、1776 未选中）；`trace_application_feature` seed `"subagent"` 父 `ev_ebb16335138c38d7b197aae8900eae11cf994bda80b579ab607cfce0b8a6a1ae` / 摘要 `ev_63c690c6a2119f0df0a5a5c4e74fe3afe9319863ebff759449884676fd47e72d`；seed `"worktree"` 父 `ev_a9fa8e903ff6172f9f67f130184f12f0742a0882a95a63c7fb24ee29a0c7e104` / 摘要 `ev_ab016b87aaf9c29309fdf4ed8116d6f1dbd6c45e94f2efa05295d3fcc8a4aa33`。`CONFIRMED`（工具返回；覆盖有限）
- `molten/dist/engine/engine.cjs` @52:208/372/532、@69:128065（offset 552251，子代理权限/环境/后台原因/完成原因枚举）、@69:128467（offset 552653，TaskMode/SubagentType/CustomSubagent 字段）、@69:341840。`CONFIRMED`
- `molten/dist/engine/grove-client.cjs` @2:5046（offset 5443，`GROVE_RECLAIM_VERSION`/`GROVE_WORKTREE_CAPABILITIES`）、@61:6802–7855（排除 `.cursor/worktrees`/`.cursor/agents`、保护 retention policy 文件）。`CONFIRMED`
- `molten/dist/engine/storage-cleanup-loader.cjs`、`molten/dist/engine/chat-engine.cjs`（未全量分析，`UNKNOWN` 覆盖）。
- `out/main.js` @91:165876（offset 1135904，后台任务完成原因/发送模式）、@591:517742–518050（offset 3460133 起 worktree 环境字段）、@674:30113–32000（offset 4094938 起 `WorktreeCleanupMainService`/`worktreeSizeWalk`/`worktreePathContainment`/`releaseCleanupLeasesForOwner`）、`worktree.*` 埋点字符串。`CONFIRMED`
- `molten/dist/electron-main/host.cjs` @12:40422（offset 168227/173382 附近，`newAgentDefaultEnvironment:"last-used"`、`projectCoordinatorEffort:"low"`、`projectAgentPlacement:"takeover"`、环境候选与发送模式）、@28:13076、@72:58376（`engine.unfinished-worktree-creates`、`worktree-limits.json`）。`CONFIRMED`
- `molten/dist/renderer/assets/new-agent-pane-DWDO5n3I.js` @11:6475、@11:18921–20228、@11:21336、@11:25895、@11:34850、@11:36099、@11:37271（环境三态与 worktree 选择）。`CONFIRMED`
- `molten/dist/renderer/assets/managed-worktrees-settings-CdI4N6Sf.js` @2:1872、@2:2256（管理页分组/关联会话/状态/删除）；`managed-worktrees-rpc-CWCUejyn.js` @2:172–258（offset 556；RPC、默认 25/50、范围 1–500/0–1000）。`CONFIRMED`
- `out/vs/workbench/workbench.glass.main.js` @62:182062（offset 638176，Projects 开关默认 false）、@601:13322、@17101、@21723/21725、@20285/20287/20471、@66:519581；`out/nls.messages.json`。`CONFIRMED`

### 7.2 COAX 源码、文档与提交（`dev2 @ 2518261`）

- 核心服务：`desktop/Coax.Desktop/Services/MasterWorker/MasterWorkerStore.cs`（槽位/配置字段 `:7-47`，探针写保护 `:61-74`，`SaveCore :167-187`，`ReserveNewSlot :338`、`ReserveWorkerSlot :355`，`ReconcileBindings :562`，`EnsureSlotDirectory :684`、`CountDevDirectories :693`、`SlotDirectories :714`、`DirectoryIsEmpty :750`）；`MasterWorkerCoordinator.cs`（`WorkerNotice :7-60`、探针保护写入 `:121-137`、`Enqueue :143`、`LatestSeqFor :160`、`PeekPending :176`、`AckUpTo :186`、`WaitAsync :204-235`）。
- 视图模型：`MainWindowViewModel.MasterWorker.cs`（槽位解析 `:32-114`、注入 `:119-150`（文本 `:137`）、MCP 入口 `:157-179`、工具实现 `:216-550`、`WorkerWaitAsync :551-575`、回合结束/通知 `:579-630`、投递 `:647-707`、用户通知 `:709-730`）；`MainWindowViewModel.Agent.cs`（创建/槽位 `:731-773`、关闭释放 `:1854-1906`、MCP 下发 `:1916-1971`、profile/审批 `:1989-2046`、会话上限/回收 `:847-946`、徽标 `:1767-1826`）；`SessionController.cs`（`McpRoleFor :191-192`、`CreateAsync :199-233`、`SendCoreAsync :662-884`）；`MainWindowViewModel.Send.cs`（注入与发送 `:87-109`、回合结束 `:1168-1233`、通知补投触发 `:946-948,1323-1346,1364-1386`）；`MainWindowViewModel.History.cs`、`MainWindowViewModel.Todo.cs:207-258`、`MainWindowViewModel.AgentRuntime.cs:732-812`、`MainWindowViewModel.Settings.cs:636-657`、`MainWindowViewModel.cs:692-693`、`SettingsUi.cs:20,95,105,167`、`SettingsText.cs:15-16`。
- MCP/权限：`Services/McpBridge.cs:226-289,683-699`；`Services/McpToolSurface.cs:163-175,653-690`；`Services/McpPolicy.cs:21-48`；`server/ChatACP.WorkerServer.Core/Local/LocalMcpTokens.cs:14-30`。
- 存储/发现/终端：`WorkspaceStore.cs:13-20,67-97`；`SessionDiscovery.cs:181-190`；`ProcessBudget.cs:18`；`.gitignore:2`。
- 界面/设置：`Views/MainWindow.axaml:186-194,384-430,3094-3109`；`ViewModels/Sidebar/WorkspaceRow.cs:48-81`、`SidebarViewModel.cs:299-321`；`Services/CoaxPalette.cs:380-387`；`Themes/Scoped.Sidebar.axaml:477-540`。
- 探针：`Views/MainWindow.MasterWorkerProbe.cs`（30 个 `Check("MW...")`，MW0 `:218`、MW7/MW7c `:724,789` 等）。
- 提交：`d1bf7e3`（worker_wait 开关）、`f2e4597`（注入派活约束）、`6d42066`（探针写保护/`MW0`）、`d0e5860`（基线文档）、`25d0a6e`（Cursor 对比）、`2518261`（索引）。
- 设计文档：`docs/design/done/2027-01-01-git-worktree-task-routing-todo.md`（§4–§9、§9.5 探针隔离）；`docs/design/BACKLOG.md` §2.31（`:340-352`）。

### 7.3 合并来源与待整合文档

- `docs/design/todo/2027-01-01-cursor-multi-agent-vs-coax-master-worker.md`
- `docs/design/todo/2027-01-01-coax-master-worker-baseline.md`
- `docs/design/todo/2027-01-01-openbot-multi-bot-collaboration.md`（待整合；提交时未出现）
