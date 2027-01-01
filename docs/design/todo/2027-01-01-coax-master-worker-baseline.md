# COAX Master-Worker（主从工作区）设计与实现基线（2027-01-01）

> 状态：基线梳理（只读代码与既有设计文档；本轮未改源码、未运行构建或探针）。
> 基线：`dev2` @ `3709a00`（含 `d1bf7e3 feat: 新增 worker_wait 立即返回开关（默认开启）`）。
> 用途：作为后续改进与对比参照。文中标「事实」的内容均来自本轮读码（附文件与行号）；推断、风险与未验证项单独标注。
> 关联文档：`docs/design/done/2027-01-01-git-worktree-task-routing-todo.md`（P0 归档与实施记录）、`docs/design/BACKLOG.md` §2.31。

## 0. 结论先行

1. **P0 闭环已实现（事实）**：工作区右键转换/退出主从模式、`<workspace>/.wci/master-worker.json` 槽位表、`master`（工作区根）+ `devN`（`.wci/worktrees/devN` 空目录）槽位分配、会话目录绑定、Master/Worker 首次消息身份注入、`chatacp-master` 六个 MCP 工具、Worker 回合结束通知落盘并自动注入 Master、应用内 toast + 飞书卡片、侧栏与折叠 rail 主从视觉标记均已在代码中落地（见 §3、§7）。
2. **当前不是完整 git worktree 方案（事实）**：`devN` 目录只由 `EnsureSlotDirectory` 创建空目录（`Directory.CreateDirectory`），不执行 `git worktree add`、不建分支、不检出文件、不跟踪差异或合并状态；根 `.gitignore` 忽略 `.wci/`（见 §3.2）。
3. **槽位规则（事实）**：槽位编号不跨应用进程延续；新建会话前 `ReconcileBindings` 清理失联绑定（失联 Worker 槽位移除、Master 槽位清空），新会话从 Master → 最小空闲 dev0 重新分配；关闭/删除会话只释放绑定，Worker 目录保留；`worker_delete purge=true` 仅能删除空目录。槽位分配按 `master` 空闲优先，否则取配置槽位与磁盘 `dev*` 目录合并后的最小空闲编号（见 §3.2）。
4. **调度面（事实）**：Master 通过 `chatacp-master` 调用 `worker_list / worker_create / worker_send / worker_wait / worker_cancel / worker_delete`；新会话（普通新建、Super `create_session`）走同一 `CreateSessionRuntimeAsync` 自动分配槽位；TODO 自动驾驶仍直连 `SessionController.CreateAsync`，不经过主从槽位与身份注入（见 §3.3）。
5. **通知双通道（事实）**：Worker 回合结束（仅 auto-continue 链尾）生成 `WorkerNotice` 写入 `.wci/master-worker/notifications.jsonl`；宿主注入 Master 使用 `pending/ack` 串行投递，要求 Master 空闲且队列已排空，发送成功才推进 ack，失败/Master 缺失则保留待补投；`worker_wait` 使用独立 `wait.cursor` 游标（不与 pending/ack 互斥），同一通知可被宿主注入后仍被 `worker_wait` 取到一次（见 §3.5）。
6. **`worker_wait` 默认立即返回（事实）**：设置项 `masterWorker.workerWaitImmediate`（`~/.chatacp/agents.json`，缺省 `true`，设置页「Instant worker_wait」可切换，切换即写盘）。开启时有未读通知立即取一条并推进 `wait.cursor`，没有则立即返回 `{ ok:false, timeout:true, immediate:true }`；关闭时恢复原长轮询（默认超时 60 s，上限 600 s）与 `{ ok:false, timeout:true }`（见 §3.3、§3.7）。
7. **权限基线（事实 + 关键缺口）**：`chatacp-master` 只下发给主从模式下的 Master 会话，工具层要求 `caller == master`，非 Master 返回 `MASTER_ONLY`；本地 MCP 使用 primary / worker / master 三种派生 token。但主从工作区的 **Worker 会话在 MCP 角色上仍是 `primary`**（`McpRoleFor` 只区分 master 与其余），因此继承 primary 的工具面与令牌：在对应功能开启时可使用 `chatacp-todo` 写工具、`chatacp-workers`、computer use 等，仅不下发 `chatacp-master`。Master 与 Worker 共用全局审批/写守卫配置，当前无按角色的审批策略，也无路径级沙箱阻止 Worker 写主工作区（见 §3.6、§4）。
8. **验收与合并现状（事实）**：代码层没有自动验收/合并门闩，只在 Master 首条消息注入协作规则「优先调用worker在worktree完成任务，Master验收后合并到主工作区。」；验收与合并由 Master/用户手工完成，Worker 结果无结构化 diff/变更统计（见 §3.9、§4）。
9. **资源与生命周期（事实）**：Master/Worker 都是普通会话，受客户端级会话上限（`sessions.maxSessions` 缺省 6）、空闲回收（`sessions.idleMinutes` 缺省 30 分钟）与进程/内存预算约束；空闲 Worker 可被回收，槽位绑定保留，`worker_send`/投递路径会按需恢复运行时；无 Worker 专属并发上限、任务队列、优先级或孤立目录清理 UI（见 §3.8、§4）。
10. **取证基线（事实）**：`MainWindow.MasterWorkerProbe.cs` 现有 29 个 `Check("MW...")` 断言（含新增 `MW7c` 立即返回开关往返）；既有设计文档与 BACKLOG 记录 2027-01-01 全量 `master-worker` 探针曾 29/29 通过，但本轮按要求未运行探针/构建，`MW7c` 之后的真实宿主结果未在本轮验证（见 §6、§7）。
11. **最值得后续评估的缺口（推断/候选）**：① Worker 继承 primary MCP 权限面（最小权限）；② 无真实 git worktree/分支/差异/合并闭环；③ 无任务队列、批量派发与 TODO 自动驾驶接入；④ 通知存储无轮转/幂等消费语义需明确；⑤ SSH 远端模式下 `chatacp-master` 不可用；⑥ 无路径隔离与按角色审批；⑦ 无 Worker 任务面板/状态面板（见 §4、§5）。

## 1. 证据口径与范围

- **事实**：本轮在 `dev2` 工作树直接读到的代码、配置与文档内容；引用形如 `相对路径:行号` 或 `路径（方法名）`。
- **推断/风险**：基于代码结构对运行时影响、缺失能力或潜在故障的推断，文中显式标注「推断」或放在「缺口/推断」列；本轮未用真实宿主或探针证实。
- **未覆盖**：真实大模型 agent 行为、SSH 远端实测、浅色主题视觉回读、真实鼠标右键菜单操作、AOT 发布、性能与大规模并发；本轮未运行 `build.ps1` 与 `probe.ps1`。
- 既有归档文档中若干数值/历史验收结果仅作为「文档记录」引用，不代表本轮复验。

## 2. 设计基线（目标形态与已确认决策）

来源：`docs/design/done/2027-01-01-git-worktree-task-routing-todo.md`。

### 2.1 已确认决策（文档记录）

| 编号 | 决策 | 位置 |
|---|---|---|
| D-1 | 只创建空目录；是否拉取仓库由 Worker 会话自行决定，不自动 `git worktree add`；P1 再议真实 worktree 模式 | 设计文档 §4.2、§7（`:156`、`:312`） |
| D-2 | Master 注入中的数量 `x` = `.wci/worktrees` 下现存 `dev*` 目录数，现算 | 设计文档 §4.3、§7 |
| D-3 | 转换时已有会话不改写；转换后首个新会话成为 Master | 设计文档 §4.2、§7 |
| D-4 | 会话流显示 agent 实际收到的完整注入文本，不隐藏 | 设计文档 §4.3、§7 |
| D-5 | 槽位编号不是持久计数器，重启后按当前存活会话从 Master → dev0 重新开始 | 设计文档 §9.3；`MainWindowViewModel.MasterWorker.cs:96-110` |

### 2.2 设计契约摘要

- 目标：普通工作区可转为「主从工作区」；Master 会话绑定工作区根目录，后续会话绑定 `.wci/worktrees/devN`；Master 用 MCP 工具创建/发送/等待/取消/删除 Worker；Worker 每轮结束通知 Master 与用户（设计文档 §1、§4）。
- 设计中的六个 MCP 工具（设计文档 §4.4 `:177-193`）：`worker_list`、`worker_create`（`title?`、`prompt?`、`agent?`）、`worker_send`（`worker`、`message`、`wait?`、`timeoutMs?`）、`worker_wait`（`worker?`、`timeoutMs?`）、`worker_cancel`（`worker`、`force?`）、`worker_delete`（`worker`、`purge?`）。
- 设计中 Worker 不设 designer/developer/reviewer 等职责角色，只有 Master / Worker 两种身份（设计文档 §1、§4.4、§4.7）。
- P1/P2 登记项（设计文档 §5 `:261-291`）：批量/连续派发与 TODO 自动驾驶接入、真实 git worktree 模式、任务/Worker 面板、工作树环境引导与清理、Super/Workbench 关系收口；SSH 远端、槽位池化/回收、队列优先级与冲突串行化、合并队列/PR、端口与构建缓存共享、旧 `worktree` 命名治理。

## 3. 实现基线（按链路）

### 3.1 入口、配置与持久化

**事实**

| 项 | 实现 | 位置 |
|---|---|---|
| 转换入口 | 侧栏工作区右键菜单 `Convert to Master-Worker workspace` / `Leave Master-Worker mode`；`ToggleMasterWorker` 调 `MasterWorkerStore.SetEnabled`，成功后刷新侧栏并记录日志/toast | `desktop/Coax.Desktop/ViewModels/Sidebar/WorkspaceRow.cs:51-60`、`SidebarViewModel.cs:308-322`、`Views/MainWindow.axaml:423-427`、`MainWindowViewModel.cs:1667-1679` |
| 工作区级配置 | `<workspace>/.wci/master-worker.json`：`enabled`、`masterContextCount`、`slots[]`（name/role/directory/sessionLocalId/sessionAgentId/firstPromptInjected/state/lastError/lastSummary/updatedAt）、`masterHistoryIds[]` | `Services/MasterWorker/MasterWorkerStore.cs:35-44,80-176` |
| 配置读写 | `WorkspaceStore`：本机走 `AtomicFile` 写、远程经 `RemoteFs`；追加写用 `FileStream`（本机） | `Services/WorkspaceStore.cs:13-20,67-97` |
| 锁 | `MasterWorkerStore` 用进程内静态 `Gates` 字典按工作区根加锁 | `MasterWorkerStore.cs:54-58` |
| `.wci` 忽略 | 根 `.gitignore` 忽略 `.wci/` | `.gitignore:2` |
| 配置损坏 | `LoadCore` 捕获异常返回未启用空配置，不阻断工作区打开 | `MasterWorkerStore.cs:88-137` |

**推断/风险**：锁为进程内锁，`WorkspaceStore` 明确注释远端没有跨进程锁；多实例/其他进程同时改 `master-worker.json` 或通知文件时没有跨进程互斥（推断，未实测）。

### 3.2 槽位、目录与会话绑定

**事实**

- 槽位定义：`master` 的目录为 `.`（工作区根）；Worker 槽位命名为 `dev<数字>`，目录为 `.wci/worktrees/dev<数字>`（`MasterWorkerStore.cs:6-14,50-51,229-237`）。
- 目录创建：`EnsureSlotDirectory` 只对 Worker 目录在不存在时调用 `WorkspaceStore.CreateDirectory`，不执行 git 命令，不检出文件（`MasterWorkerStore.cs:656-663`；设计文档 D-1 `:156,312`）。
- 新会话分配（普通新建 / Super `create_session` / `worker_create` 共用 `CreateSessionRuntimeAsync`）：
  - 替换/恢复（`replacing`）：沿用原槽位；历史载入按 `FindSlotBySession` → `FindMasterSlotForHistory` → 磁盘 cwd 判断（根目录=普通会话，`devN` 目录=`FindOrCreateWorkerSlotByDirectory` 补回槽位）依次解析（`MainWindowViewModel.MasterWorker.cs:32-94`）。
  - 新会话：若未启用主从模式返回空；先按当前存活会话集合 `ReconcileBindings` 清理失联绑定，再 `ReserveNewSlot`（`MasterWorker.cs:95-111`）。
  - `ReserveNewSlot`：Master 槽位空闲则取 Master（根目录），否则 `ChooseWorkerSlotLocked` 取「配置中未绑定槽位 + 磁盘现存 dev* 目录」中的最小空闲编号并置 `State=starting`；`ReserveWorkerSlot` 强制用于 `worker_create`（`MasterWorkerStore.cs:264-344`）。
  - `ReconcileBindings`：绑定会话不在当前存活集合时，Worker 槽位直接从配置移除（目录保留），Master 清空绑定与状态；槽位编号从下个新会话重新从最小空闲编号分配（`MasterWorkerStore.cs:536-568`）。
- 绑定/释放：会话创建成功后经 `onSessionIdentitySet` 调 `BindSlotSession`（写 sessionLocalId/sessionAgentId、`FirstPromptInjected=false`、`State=listening`，Master 记录 `MasterHistoryIds`）；创建失败释放起始占用（`Agent.cs:731-773`、`MasterWorkerStore.cs:480-529`）。
- 释放点：关闭标签（`Agent.cs:1874-1875`）、后台工作区 leader 关闭（`MainWindowViewModel.LeaderSessions.cs:93-95`）、历史删除（`History.cs:865`）；`ReleaseSession` 清空绑定与状态但保留槽位条目与目录（`MasterWorkerStore.cs:572-595`）。
- 历史重开：Worker 历史走新建绑定运行时并载入（不挤进当前 Master 连接）（`History.cs:344-348,913-918,997-1002`）；Master 历史重开在槽位空闲时回绑 Master（`MasterWorkerStore.cs:405-413`）。
- 会话发现：`SessionDiscovery.ExpandCwds` 合并工作区根与 `MasterWorkerStore.SlotDirectories`（配置 Worker 槽位中存在的目录 + `.wci/worktrees` 下所有 `dev<数字>` 目录）（`Services/SessionDiscovery.cs:181-190`、`MasterWorkerStore.cs:687-720`）。
- 会话运行时：`SessionRuntime.SlotRole/SlotName/BoundDirectory/ExecutionCwd`；agent 启动 cwd、转录与工具根使用绑定目录（`SessionRuntime.cs:1641-1652`、`SessionController.cs:199-233`）。

**边界（事实）**：`CountDevDirectories` 统计所有以 `dev` 开头的目录（不要求后缀为数字），而槽位编号/发现使用 `dev<数字>` 规则（`MasterWorkerStore.cs:229-237,665-684`）；命名不规范目录会计入 Master 注入数量但不一定被当作槽位目录。

### 3.3 会话调度与 MCP 工具行为

**MCP 端点与下发（事实）**

- 内置端点含 `/mcp/master`（服务名 `chatacp-master`），仅当 `role == "master"` 且工作区主从模式启用时加入 `WantedMcpNames`（`Agent.cs:1959-1971`；端点定义 `McpBridge.cs:265-285`）。
- 角色令牌：primary 使用主 token，worker 使用 `SHA256(token+":worker")`，master 使用 `SHA256(token+":master")`（`server/ChatACP.WorkerServer.Core/Local/LocalMcpTokens.cs:14-30`；`McpBridge.cs:226-288`）。
- `MasterWorkerMcpAsync` 入口要求调用来源为 `master`，工作区主从模式启用；工具异常转 `MASTER_WORKER_FAILED`；非 Master 由 `McpToolSurface.MasterCoreAsync` 返回 `MASTER_ONLY`（`MainWindowViewModel.MasterWorker.cs:154-180`、`Services/McpToolSurface.cs:163-175`）。
- `McpPolicy.RequiresWrite` 把 `chatacp-master` 的 `worker_list` / `worker_wait` 视为只读，其余四个写工具需写能力（`Services/McpPolicy.cs:26-31`；`McpPolicy.CanWrite` 在 `:46-47`）。

**各工具行为（事实）**

| 工具 | 当前实现要点 | 位置 |
|---|---|---|
| `worker_list` | 返回工作区名、`count=CountDevDirectories` 与槽位数组（name/role/directory/sessionLocalId/sessionId/title/state/busy/queueDepth/lastSummary/lastError）；state 由运行时与槽位状态推导 `stopped/error/listening/running/reclaimed` | `MainWindowViewModel.MasterWorker.cs:213-252` |
| `worker_create` | 先 `ReserveWorkerSlot`（未启用返回 `MASTER_WORKER_DISABLED`），`EnsureSlotDirectory`，后台 `CreateSessionRuntimeAsync(... activate:false)` 建会话（不抢焦点）；`title` 缺省为 `Worker devN`；带 `prompt` 时置 `running` 并异步发送（`ObserveWorkerSendAsync`，不等待）；返回 `worker/sessionLocalId/sessionId/directory/state`；无 `agent` / `model` 入参 | `MasterWorker.cs:255-287`；`McpBridge.cs:686-689` |
| `worker_send` | 解析 Worker，确保运行时（已回收可恢复）；先置槽位 `running`，记录 `beforeSeq=LatestSeqFor(worker)`；`wait=false` 直接异步发送并返回 `delivered/queued/state`；`wait=true` 时 `SendTextWithResultAsync` 会等到该会话回合链结束才返回；忙碌时 `Queued` 走 `WaitForWorkerQueuedDoneAsync`（等目标不再忙碌、队列清空且新通知出现）；非忙碌分支等通知落盘最多 `min(timeoutMs,5000)`；返回 `timedOut = !noticeSeen || LatestSeq <= beforeSeq`、`state/summary/lastError` | `MasterWorker.cs:289-387` |
| `worker_wait` | 可用 `worker` 过滤（按槽位名）；`timeoutMs` clamp 0..600000，缺省 60000。**立即模式（默认 `WorkerWaitImmediate=true`）**：调 `coordinator.WaitAsync(match, 0, ct)`，命中返回通知 JSON，否则返回 `{ok:false,timeout:true,immediate:true}`；**关闭后**：长轮询 `WaitAsync(match,timeoutMs,ct)`，命中返回通知 JSON，超时/取消返回 `{ok:false,timeout:true}` | `MasterWorker.cs:548-573` |
| `worker_cancel` | 找到 Worker 槽位与运行时后调用 `session.CancelAsync()`；若原来忙碌则槽位置 `listening`；目标未打开/不存在返回 `WORKER_NOT_FOUND`；schema 中 `force` 参数当前未读取 | `MasterWorker.cs:436-460`；`McpBridge.cs:696-699` |
| `worker_delete` | `purge=true` 且目录存在非空 → `PURGE_NOT_EMPTY`；关闭标签（含取消运行中回合并抑制删除通知）、`ReleaseSession`、`RemoveWorkerSlot`；删除磁盘会话（`RemoteSessions.Delete`）；`purge=true` 时对空目录做有界重试（约 4 s）删除；默认保留目录 | `MasterWorker.cs:462-546` |

**其它调度入口（事实）**

- 普通新建会话走 `CreateSessionRuntimeAsync`，主从工作区自动分配槽位并应用首次身份注入（`Agent.cs:720-773`、`MainWindowViewModel.Send.cs:87-109`）。
- Super `create_session` 已改走 `CreateSessionRuntimeAsync` + `SendTextWithResultAsync`，受每轮 1 次上限限制（`MainWindowViewModel.AgentRuntime.cs:732-812`）。
- TODO 自动驾驶 `OwnerCreateTodoSessionAsync` 直接调用 `SessionController.CreateAsync`，不经过主从槽位分配与身份注入（`MainWindowViewModel.Todo.cs:207-258`；设计文档 §9.3 也登记为 P1 未接入）。

**推断/风险**：`worker_send wait=true` 会一直等到回合链结束（long wait），受调用方/HTTP 超时影响；`worker_create` 带 `prompt` 后不返回完成结果，Master 只能靠完成通知；`worker_cancel` 的 `force` 字段与文档/工具声明不一致（属接口清理项）。

### 3.4 身份注入

**事实**

- 注入发生在 `MainWindowViewModel.SendTextWithResultAsync`，仅 `revisionEligible == true`（真实用户消息）时调用 `ApplyMasterWorkerInjection`；宿主注入（`revisionEligible=false`）不触发（`MainWindowViewModel.Send.cs:87-109`）。
- Master：每个 Master 会话首条用户消息通过 `TryMarkFirstPromptInjected` 判定必注入；之后 `CountDevDirectories` 与 `MasterContextCount` 不同则再次注入并更新计数；文本为
  `你作为Master管理.wci/worktrees下共{count}个工作区\n优先调用worker在worktree完成任务，Master验收后合并到主工作区。\n\n{text}`（`MainWindowViewModel.MasterWorker.cs:117-146`、`MasterWorkerStore.cs:633-652,665-684`）。
- Worker：每个 Worker 槽位绑定会话只有首次用户消息注入 `你是Worker在项目{项目显示名}的{slotName}工作区工作\n\n{text}`（`MasterWorker.cs:137-146`）；`BindSlotSession` 检测到会话变更时重置 `FirstPromptInjected`（`MasterWorkerStore.cs:486-495`）。
- 注入后完整文本同时作为 `ProbeLastAgentText`（探针）和 `OnSendBegin` 用户行显示，不隐藏（`Send.cs:100-107`、`SessionController.cs:754-761`）。
- 主从模式关闭（`enabled=false`）时 `IsEnabled` 检查阻止注入；已有的槽位/目录仍可回绑历史会话（`MasterWorker.cs:124-127,137-139`、`MasterWorkerStore.cs:197-210`）。

### 3.5 完成通知、宿主注入与用户通知

**事实：收件箱与游标**

- 文件位于 `<workspace>/.wci/master-worker/`：`notifications.jsonl`、`notifications.ack`、`wait.cursor`（`Services/MasterWorker/MasterWorkerCoordinator.cs:75-85`）。
- `WorkerNotice` 字段：`seq/worker/sessionLocalId/sessionAgentId/status/success/summary/finishedAt/error`（`MasterWorkerCoordinator.cs:6-53`）。
- `Enqueue`：分配单调递增 seq，追加 jsonl、加入 `_pending` 与 `_history`，释放信号量唤醒等待者（`:139-153`）。
- `PeekPending`：返回 `_pending` 中 `seq > ack` 的通知并按 seq 升序（不推进 ack）；`AckUpTo`：移除 `seq <= ack` 的 pending 并持久化 ack（仅当 seq > `_lastAck`）（`:173-193`）。
- `WaitAsync`：在锁内从 `_history` 找 `seq > _waitCursor` 且匹配的结果，命中即推进 `_waitCursor` 并写 `wait.cursor`；未命中按 <=500 ms 分片等待信号量直到 deadline/取消（取消返回 null）（`:198-232`）。
- 加载时恢复 ack、cursor、history 与 `seq > ack` 的 pending；文件读取/解析异常静默降级为空（`:92-118`）。
- 宿主注入与 `worker_wait` 互不影响：宿主注入只改 ack/pending；`worker_wait` 只改 `_waitCursor`/`wait.cursor`；同一通知可以既被注入 Master，也被 `worker_wait` 读取一次（`MasterWorkerCoordinator.cs:173-232`；设计文档 §4.5 说明）。

**事实：Worker 回合结束链路**

- `SessionController.SendCoreAsync` 在每段回合结束统一触发 `OnTurnEnded`，传入 `ChainContinues`（auto-continue 是否继续）；链尾返回 `Sent`（`SessionController.cs:825-884`）。
- `OnTurnEnded` 中仅当 `runtime.SlotRole == "worker" && !info.ChainContinues` 才调用 `OnMasterWorkerTurnEnded`；Worker 的 `OnPrimaryTurnCompleted` 直接返回，不触发主回合 turn 作业（`MainWindowViewModel.Send.cs:1168-1172,1229-1231`）。
- `OnMasterWorkerTurnEnded`：仅 Worker 且工作区启用、槽位仍为 worker、非 `_deletingWorkers` 时执行；状态 `completed/failed/cancelled`；摘要取 `AssistantRow` / `TurnFinalText` / `TurnAssistantText` / `TurnAssistant`，空时 `(无文本输出)`，截断到 600 字符；更新槽位状态（failed → `error`，其余 `listening`）与 `LastSummary/LastError`；入队通知；刷新标签；弹 toast；记日志；触发 `DeliverPendingNoticesToMasterAsync` 与 `NotifyWorkerCompletionToUserAsync`（`MasterWorker.cs:576-618`）。
- 通知文本格式：`[Worker {worker} {status}]\n状态: {status}\n摘要: {summary}\n错误: {error}`（省略空字段）（`MasterWorker.cs:626-638`）。
- 用户侧：toast 固定 `Worker devN status: <摘要前 80 字>`；飞书仅在存在启用渠道时发送，走 `FeishuCard.SendAsync`，标题 `Coax Worker · {worker} · {status}`，发送至 `AllChannels`，失败记日志（`MasterWorker.cs:706-727`）。

**事实：宿主注入 Master 投递（`DeliverPendingNoticesToMasterAsync`）**

- 每工作区一个 `_masterNoticeDeliveryGates` 信号量串行投递（`MasterWorker.cs:22-25,644-655`）。
- 循环取 `PeekPending()[0]`：找不到 Master 运行时则返回（保留 pending）；Master 已回收则尝试按槽位 `SessionAgentId` 用 `CreateSessionRuntimeAsync(... activate:false)` 恢复；否则在 UI 线程检查 Master 仍在会话集合、非忙碌、队列为空、非 `IsRecovering`，再以 `revisionEligible:false` 发送通知；发送返回 `Queued` 或未就绪直接返回（不 ack）；`Rejected/RejectedConsumed` 记日志返回；`Sent` 后才 `AckUpTo(seq)` 并继续下一条（`MasterWorker.cs:644-704`）。
- 触发点：Worker 回合结束（`:616-617`）、Master 会话就绪（`Send.cs:946-948`）、Master `OnTurnIdle`（`Send.cs:1343-1345`）、Master 队列排空回调（`Send.cs:1381-1384`）。

**推断/风险**：`notifications.jsonl` 只追加不轮转，长期运行会增长；`wait.cursor` 与 `ack` 双游标语义对使用者可能造成「通知已被 `worker_wait` 读过但随后仍被注入 Master」的重复处理（设计如此，是否为预期需产品确认）；如果 Master 长期忙碌/永久不可用，pending 会一直等待，没有超时/告警指标（推断）。

### 3.6 权限与工具面边界

**事实**

- 端点下发：`BuildSessionMcpServers(workspace, role, agent)` 按角色调用 `WantedMcpNames` + `McpBridge.BuildMcpServers` + `McpToolSurface.FilterServers`；`chatacp-master` 只在 `role == "master"` 且工作区启用主从模式时加入（`Agent.cs:1916-1971`）。
- 角色映射：`SessionController.McpRoleFor(runtime)` 仅对 `SlotRole == "master"` 返回 `"master"`，**其余（含主从 Worker 与普通会话）一律返回 `"primary"`**（`SessionController.cs:191-192`）。Worker 会话因此：
  - 使用 primary token 构建 MCP server（`McpBridge.cs:226-289`）；
  - 按 `FilterServers` 的 `"primary"` 分支获得 `chatacp-tools/chatacp-context/chatacp-workers/chatacp-todo`（按 `injectMcpToPrimary` 开关，`McpToolSurface.cs:653-676`）；
  - 满足 `role is "primary" or "master"` 时获得 computer use MCP（若启用），`Agent.cs:1950-1951`；
  - 不下发 `chatacp-master`（因 `WantedMcpNames` 要求 `role == "master"`）。
- 工具面门控：`McpToolSurface.MasterCoreAsync` 要求 `caller == "master"`，否则 `MASTER_ONLY`；`McpPolicy.RequiresWrite` 定义各端点写工具；`McpPolicy.CanWrite` 仅对 `worker` 调用方限制写能力（主从 Worker 实际是 primary token，不走这条限制）（`McpToolSurface.cs:163-175,653-690`、`McpPolicy.cs:21-48`）。
- 模式关闭：`MasterWorkerMcpAsync` 与 `WantedMcpNames` 都会检查 `MasterWorkerStore.IsEnabled`；但 `MasterWorkerMcpAsync` 的 `MASTER_WORKER_DISABLED` 与 `McpToolSurface.MasterCoreAsync` 的 `_options.MasterWorker is null` 两道门均存在（`MainWindowViewModel.MasterWorker.cs:154-163`、`McpToolSurface.cs:169-174`）。
- 审批与写守卫：会话启动 profile 使用全局 `ApprovalAskMode`（`AlwaysApprove = !ApprovalAskMode`）与 `WriteGuardEnabled`，没有按槽位/角色区分（`Agent.cs:1989-2046`；`MainWindowViewModel.Settings.cs` 统一开关）。
- 路径边界：Worker 的 `ExecutionCwd` 是绑定目录，但代码中没有禁止写工作区根或其它路径的沙箱；`WriteGuardEnabled` 是过期写入守卫，不是路径 ACL（`Agent.cs:2029-2031`）。

**推断/风险**：主从 Worker 名为「Worker」但在 MCP 权限上等同 primary，可获得 TODO 写、Workbench Worker 管理、computer use 等能力；若产品预期 Worker 只读/受限，这是当前最明显的权限缺口（推断，未运行验证）。

### 3.7 界面、设置与可观测

**事实**

- 主从视觉：侧栏工作区组 `sideWsGroup.mw`、`sideMwRail`、`MW` 徽章、`sideWsIcon.mw`、折叠 rail `wsRailBtn.mw` / `wsRailGlyph.mw`（`Views/MainWindow.axaml:186-194,384-430`）；主题 token `CoaxMw*` 定义在 `Services/CoaxPalette.cs:380-387`，样式选择器在 `Themes/Scoped.Sidebar.axaml:477-540` 一带。
- 工作区行：`IsMasterWorker`、菜单文案、`MetaText` 追加 `· Master-Worker`（`WorkspaceRow.cs:48-81`）。
- 会话行：`SlotBadge` 为 `Master` 或槽位名（`devN`）；Worker 空闲状态显示 `Listening`，忙碌 `Running`，回收 `Reclaimed`，错误 `Error`（`Agent.cs:1767-1826`）。
- 设置页：`Instant worker_wait` 行（标签/说明/CheckBox）绑定 `WorkerWaitImmediate` 与 `ToggleWorkerWaitImmediateCommand`，说明含 `masterWorker.workerWaitImmediate · agents.json`（`MainWindow.axaml:3094-3109`）；可见性过滤键与文案辅助（`SettingsUi.cs:20,95,105,167`、`SettingsText.cs:15-16`）；默认值读取（`MainWindowViewModel.cs:692-693`）；切换写盘与日志/动作记录（`MainWindowViewModel.Settings.cs:636-657`）。
- 无独立 Worker 面板/状态条：Worker 状态目前靠侧栏会话行徽标、toast、飞书卡片与 `worker_list` 工具输出（设计文档 §4.6、§5 P1-3）。
- 日志：主从日志类别为 `masterworker`（`MainWindowViewModel.MasterWorker.cs` 多处 `AddLog(..., "masterworker")`）；`OnMasterWorkerChanged` 记录开启/关闭 toast 与日志。

### 3.8 生命周期、资源与回收

**事实**

- 会话创建前检查客户端级会话上限与内存预留：`sessions.maxSessions`（缺省 6）、`sessions.idleMinutes`（缺省 30 分钟）与 `SessionMemoryBudget.PerSessionReservedBytes`，不足则先尝试回收空闲/最近最少使用的非忙碌会话（排除当前窗口活动会话），仍失败拒绝起进程（`Agent.cs:847-946`、`SessionController.cs:199-233`）。
- 进程/内存预算由 `ProcessBudget.Shared` 管理（`Services/ProcessBudget.cs:18` 起）。
- Master/Worker 都是普通会话：空闲时可能被回收（运行时 `Reclaimed`，会话项与槽位绑定保留）；`EnsureWorkerRuntimeAsync` 在 `worker_send`/恢复时按 `SessionAgentId` 或槽位重建运行时；`DeliverPendingNoticesToMasterAsync` 在 Master 被回收时先恢复 Master（`MasterWorker.cs:409-434,644-675`）。
- 应用重启后：内存态丢失，下次新会话前 `ReconcileBindings` 清理旧绑定；通知通过 jsonl/ack 重新加载补投；`masterHistoryIds` 保留 Master 历史重开能力（`MasterWorkerStore.cs:536-568`、`MasterWorkerCoordinator.cs:92-118`）。

**推断/风险**：Worker 没有独立并发/内存配额上限，可能挤占普通会话的会话上限；被回收的 Worker 若被 `worker_wait`/状态查询只看 `worker_list`，状态显示 `reclaimed` 而非 `listening`（代码如此，对调用方语义需说明）；长时间运行没有缓存/文件大小监控。

### 3.9 验收与合并现状

**事实**

- 没有任何代码自动检查 Worker 产物、对比 git diff 或执行合并；仅在 Master 首条/数量变化注入中包含协作规则文本「优先调用worker在worktree完成任务，Master验收后合并到主工作区。」（`MainWindowViewModel.MasterWorker.cs:134-135`）。
- Worker 目录仅空目录，无分支与仓库元信息；`worker_delete` 的 `purge=true` 因目录非空会拒绝删除（`MasterWorker.cs:467-473`）。
- Worker 结果以文本摘要（截断 600 字符）+ 状态通知；无结构化 diffstat、改动文件列表或测试结果字段（`WorkerNotice` 字段见 `MasterWorkerCoordinator.cs:6-53`；`MainWindowViewModel.MasterWorker.cs:576-614`）。
- 探针基线：`Views/MainWindow.MasterWorkerProbe.cs` 共 29 个 `Check("MW...")` 断言，覆盖转换与持久化（MW1）、槽位与 MCP 鉴权/HTTP 中继（MW1b/MW2/MW2b）、身份注入（MW3/MW3b/MW5/MW12e）、Worker 创建（MW4/MW12g）、视觉（MW4c/MW13b）、发送/等待/排队（MW6/MW7/MW7b/MW7c）、取消/失败（MW8/MW9）、计数与清理（MW10/MW12/MW12b/MW12d）、历史重开（MW11/MW12c）、Master 忙碌通知保留（MW12f）、退出模式（MW13）、清理还原（MW90）（`MainWindow.MasterWorkerProbe.cs`，`rg 'Check\("MW'` 29 处）。
- 既有记录：`docs/design/BACKLOG.md:344` 与设计文档 §9.2 记录 2027-01-01 全量 `master-worker` 探针 `29/29` 通过；其中 `MW7c` 是随后追加的开关往返断言，本轮未运行验证。

## 4. 能力边界与缺口清单

| 编号 | 维度 | 事实基线（证据） | 缺口 / 推断（标注） |
|---|---|---|---|
| G1 | git worktree / 分支 | `EnsureSlotDirectory` 只建空目录，不跑 git；`.wci/` 被忽略；无 base branch/diff/merge 记录（`MasterWorkerStore.cs:656-663`、设计文档 D-1） | 没有真实 worktree 生命周期、分支隔离、差异统计、合并或冲突处理；Worker 需自行在空目录中决定如何获取仓库（事实+设计决定） |
| G2 | Worker 权限面 | `McpRoleFor` 非 Master 一律 `primary`；Worker 使用 primary token 并获得 primary 工具面（`SessionController.cs:191-192,320`、`Agent.cs:1950-1951`、`McpToolSurface.cs:653-676`） | **推断**：名为 Worker 但拥有 TODO 写、Workbench Worker 管理、computer use 等 primary 能力，未实现最小权限；建议评估独立 worker 角色或按能力过滤 |
| G3 | 路径与写入隔离 | Worker cwd 绑定 `devN`，但无路径 ACL；审批与写守卫全局（`Agent.cs:1989-2046,2029-2031`） | **推断**：Worker 仍可写主工作区或其它目录；审批模式无法按角色区分（安全风险需产品确认） |
| G4 | 配置/创建参数 | `worker_create` 仅 `title`/`prompt`；`agent?` 未实现；无可指定 model/agent/审批档位（`MasterWorker.cs:255-287`、`McpBridge.cs:686-689`、设计文档 §9.3） | 无法按 Worker 选择不同 agent/模型；与设计表格中的 `agent?` 不一致（站内文档不一致） |
| G5 | 批量派发与队列 | 无批量创建/任务队列/优先级/并发上限（设计文档 §5 P1-1、P2-3）；TODO 自动驾驶直接走 `SessionController.CreateAsync` 不走槽位（`MainWindowViewModel.Todo.cs:209-248`） | **推断**：无法一次性派发多任务并按队列/并发调度；TODO 自动驾驶在启用主从模式时不会自动路由到 Worker 槽位，且绕过身份注入 |
| G6 | 验收与合并 | 仅注入提示文本；通知只有文本摘要与状态；无自动验收/合并（`MainWindowViewModel.MasterWorker.cs:134-135,576-618`） | **推断**：验收和合并完全靠 Master/用户手工；缺少结构化产物（diffstat、文件列表、测试结果）与合并前确认/回滚机制 |
| G7 | 通知语义/存储 | `notifications.jsonl` 追加不轮转；`ack` 与 `wait.cursor` 独立；`worker_wait` 可读到宿主已注入的通知（`MasterWorkerCoordinator.cs:75-85,173-232`） | **推断**：长期运行文件增长；调用方可能重复处理同一通知；无送达重试状态/TTL/指标；jsonl 损坏时静默降级（代码有 catch） |
| G8 | 槽位/目录生命周期 | 目录保留策略；`ReconcileBindings` 移槽不删目录；`worker_delete purge` 仅空目录；无批量清理或回收 UI（`MasterWorkerStore.cs:536-568`、`MasterWorker.cs:462-517`） | **推断**：孤立 `devN` 目录长期残留并持续计入 Master 注入数量；无空闲槽位池/回收策略（设计文档 P2-2） |
| G9 | 工具接口细节 | `worker_cancel` 的 `force` 参数未使用；`worker_wait` 立即模式下 `timeoutMs` 被忽略但仍可传；`worker_send wait=true` 可能长时间等待（`MasterWorker.cs:289-387,436-460,548-573`、`McpBridge.cs:692-699`） | **推断**：接口声明与实际行为存在偏差，调用方可能误用 `force`/`timeoutMs`；需要文档/协议清理或实现 |
| G10 | SSH 远端 | `BuildSessionMcpServers` 在 SSH 分支仅下发 `chatacp-todo`，不含 `chatacp-master`（`Agent.cs:1922-1931`）；`MasterWorkerStore` 注释称走 `WorkspaceStore`（`MasterWorkerStore.cs:50`） | **推断/未验证**：SSH 模式下主从工具面不可用（Master 无法调用 `chatacp-master`）；远端路径与通知/会话发现未实测（设计文档 §9.4 登记为 P2） |
| G11 | 资源/回收 | Master/Worker 共享 `sessions.maxSessions`（缺省 6）与空闲回收；Worker 无独立配额（`Agent.cs:847-946`、`SessionController.cs:199-233`） | **推断**：Worker 数量受全局会话上限挤占；空闲回收后 `worker_list` 状态可能显示 `reclaimed`，调用方需要知道按需恢复语义 |
| G12 | UI/可观测 | 只有侧栏徽标、会话行状态、toast、飞书与日志；无任务/Worker 面板（设计文档 §4.6、§5 P1-3） | **推断**：Master 需要靠 `worker_list` 才能看多 Worker 状态；无跨 Worker 汇总视图或运行中统计（工作区行仅显示运行数） |
| G13 | 持久化并发 | `MasterWorkerStore` 进程内锁；`WorkspaceStore` 远端无跨进程锁；`AppendText` 本机用 `FileStream` 追加不原子（`MasterWorkerStore.cs:54-58`、`WorkspaceStore.cs:13-20,81-97`） | **推断**：多实例/崩溃时可能有并发写或半行 JSONL 风险；无文件锁/校验修复策略（未验证） |
| G14 | 命名与计数口径 | `CountDevDirectories` 统计 `dev*` 前缀任意目录；槽位编号/发现只认 `dev<数字>`（`MasterWorkerStore.cs:229-237,665-684`） | **推断**：手工创建的 `dev-foo` 等目录会进入 Master 注入数量但不被识别为槽位，可能造成计数与槽位不一致 |
| G15 | 文档/工具面一致性 | 设计文档 §4.4 声明 `worker_create` 有 `agent?`、`worker_cancel` 有 `force?`；实现只有前者部分、后者未生效（见 G4/G9） | **推断**：后续调用方/测试若按设计文档断言会失败；需同步文档或补实现 |
| G16 | 真实环境验证 | 设计文档 §9.4 明确未验证 SSH、浅色主题、真实鼠标右键、真实大模型 agent 在空目录中的行为；探针依赖 mock agent 指令（`MainWindow.MasterWorkerProbe.cs`） | **推断**：真实模型是否遵循「只做自己 worktree、不碰主工作区」等约束无自动化证据；本轮仍未运行探针 |

## 5. 可落地的改进候选

按建议优先级排列；落点均为当前仓库已存在文件/接口（不是本轮改动）：

| 优先级 | 候选 | 目标与范围 | 参考落点 | 验证方式 / 风险 |
|---|---|---|---|---|
| P0 | M1：Worker 最小权限角色 | 为主从 Worker 定义独立 MCP 角色/令牌（或按 `SlotRole == "worker"` 选择 `McpPolicy.WorkerCaller` 类似过滤），默认不下发 TODO 写、chatacp-workers 变更、computer use；可选按工作区配置放开 | `SessionController.cs:191-192`（`McpRoleFor`）、`Agent.cs:1916-1971`、`McpToolSurface.cs:653-676`、`McpPolicy.cs:26-47` | 探针新增/扩展 MW2 类断言：Worker 会话 `/mcp/*` 工具清单与写调用被拒；风险：部分 Worker 任务需要写 TODO 或 computer use，需产品确认矩阵 |
| P0 | M2：真实 git worktree 模式 | 在保留空目录兼容模式的前提下，为 `devN` 提供 `git worktree add -b <branch> <dir> <base>`/既有 worktree 复用；记录分支与 base；删除/purge 有改动时拒绝并提供差异；提供 `git worktree list/prune` 对账 | `MasterWorkerStore.cs`（槽位/目录）、`MainWindowViewModel.MasterWorker.cs:255-287,462-546`、`SessionDiscovery.cs:181-190` | 无单测约束下用 mock/真实本地 git 仓库探针（`git worktree list`、主工作区 `git status` 干净、分支/目录映射）；风险：Windows 路径/long path、非 git 工作区、合并冲突与清理安全 |
| P0 | M3：验收/合并闭环与结构化结果 | 在 Worker 完成通知中增加结构化产物（changed files、diffstat、测试/验收命令结果、提交 hash 若有）；提供 Master 的验收/合并 MCP 或显式 UI 动作，默认不自动合并，要求确认/可回滚 | `MasterWorkerCoordinator.cs:6-53`（notice schema）、`MasterWorker.cs:576-618,706-727`、`McpBridge.cs:683-700` | 探针验证通知字段、验收拒绝/通过分支、合并前保护；风险：自动合并/删除数据的不可逆操作必须交用户确认 |
| P1 | M4：任务队列与批量派发 | 引入每工作区/全局 Worker 并发上限、排队/优先级、同文件冲突串行化；`worker_create` 支持 `agent?`/`model?`；TODO 自动驾驶与 Super `create_session` 统一接入槽位与注入；考虑批量创建与任务状态查询 | `MainWindowViewModel.Todo.cs:207-258`、`MainWindowViewModel.AgentRuntime.cs:732-812`、`MainWindowViewModel.MasterWorker.cs:255-387`、`MasterWorkerStore.cs:315-344` | 探针覆盖并发上限、排队顺序、TODO 自动驾驶路由（现有 todo-bound/master-worker 场景扩展）；风险：与 Workbench 旧 WorkerPool/TODO 状态机耦合 |
| P1 | M5：通知可靠性与语义治理 | 明确 ack 与 wait.cursor 的消费语义（是否允许同一通知双读、是否提供单一消费模式）；jsonl 轮转/压缩与损坏恢复；投递重试状态、退避与可观测指标（待投数量/最老待投时间）；通知 schema 版本 | `MasterWorkerCoordinator.cs:57-232`、`MainWindowViewModel.MasterWorker.cs:644-704` | 探针模拟损坏行、重启补投、Master 长期忙碌/恢复、双游标读取；风险：改变消费语义可能破坏现有 Master/Worker 调用方 |
| P1 | M6：Worker 隔离与审批策略 | 评估 Worker 写入范围限制（例如仅允许 worktree 目录/通过 Host/WriteGuard 拦截主工作区路径）；按槽位角色提供审批档位或只读写守卫策略 | `Agent.cs:1989-2046`、`Services/WriteGuard*`（如存在）、`SessionController.cs:199-233` | 探针验证 Worker 对主工作区写被拒/提示；风险：真实 agent 在 worktree 内仍需读写依赖、git 操作，需明确策略 |
| P1 | M7：槽位与目录生命周期 | 提供孤立 `dev*` 目录清单与清理动作（区分空目录/有改动）；空闲 Worker 池化/回收策略；统一 `dev*` 计数与槽位识别口径（G14） | `MasterWorkerStore.cs:229-237,665-720`、侧栏/设置页、`MainWindowViewModel.MasterWorker.cs:462-546` | 探针覆盖孤立目录识别、清理确认、计数与槽位一致；风险：误删有改动目录（必须仅空目录或显式确认） |
| P1 | M8：Worker 状态面板/工作台 | 在侧栏或主面板增加 Worker 状态视图（槽位、状态、最近摘要、queueDepth、最近完成时间），与 `worker_list` 同源；保留现有徽标 | 设计文档 §5 P1-3；`MainWindow.axaml` 侧栏/工作台页、`MainWindowViewModel.MasterWorker.cs:213-252` | 截屏 + 布局树 + 样式回读（遵守 AGENTS.md 视觉纪律）；风险：页面/布局复杂度与性能 |
| P1 | M9：SSH 远端支持 | 在 SSH 分支将 `chatacp-master` 经反向转发暴露给远端 Master；校验远端路径、通知文件追加与原子写、会话发现；或明确禁用并提示 | `Agent.cs:1922-1931`、`WorkspaceStore.cs:13-20,81-97`、`MasterWorkerStore.cs` | SSH 测试环境探针；风险：远端文件锁/路径差异、反向转发复杂度 |
| P2 | M10：协议/参数一致性清理 | 实现或移除 `worker_cancel.force`、`worker_create.agent?`；明确立即模式下 `timeoutMs` 语义与返回字段；设置项作用域（全局 vs 工作区）与文档同步 | `McpBridge.cs:683-699`、`MainWindowViewModel.MasterWorker.cs:255-287,436-460,548-573`、`Settings*.cs` | 工具 schema/探针断言一致性；风险：破坏既有调用方兼容性需评估 |
| P2 | M11：存储并发与持久化健壮性 | 评估 `master-worker.json` / `notifications.jsonl` 的跨进程锁、追加原子性、损坏行跳过与压缩；加强通知文件校验 | `MasterWorkerStore.cs:54-58`、`MasterWorkerCoordinator.cs:92-153`、`WorkspaceStore.cs:67-97` | 并发/崩溃注入探针（双进程写、半行 JSONL、重启恢复）；风险：引入文件锁复杂度与 SSH 兼容 |
| P2 | M12：验证基线补齐 | 运行并固化新增 `MW7c` 后的全量 `master-worker` 探针；覆盖真实鼠标右键、浅色主题、SSH、真实 agent 空目录行为；评估 AOT 产物回归 | `MainWindow.MasterWorkerProbe.cs`、`scripts/agent/probe.ps1`、设计文档 §9.4 | `probe.ps1 shot master-worker -NoBuild -Full` 与截图/树证据；风险：真实 agent 额度与耗时，需分批 |

## 6. 本轮未验证项

- **未运行构建与探针**：本轮只读代码与文档；`build.ps1 -Dev -Fast`、`probe.ps1 shot master-worker`、AOT 均未运行。既有 29/29 结果仅为历史文档记录；`MW7c` 及本基线所列 `worker_wait` 开关行为未在本轮真实宿主复验。
- **未实测权限后果**：G2（Worker 继承 primary 工具面）来自代码路径推断，未在真实宿主抓取 Worker 会话的 MCP 工具清单或写调用结果。
- **未实测 SSH / 浅色主题 / 真实鼠标右键 / 真实模型行为**：与设计文档 §9.4 一致；SSH 下 `chatacp-master` 不下发为读码结论，未在远端会话验证。
- **未验证持久化并发**：多实例写 `master-worker.json`、半行 JSONL、崩溃恢复未做故障注入；G13 为代码结构推断。
- **未验证资源/性能指标**：Worker 并发数量、会话上限挤占、通知文件增长与大量通知下 `worker_list`/投递延迟未测量。
- **本轮未改任何源码**；仅新增本基线文档并提交到 `dev2`。

## 7. 参考证据索引

**核心服务**

- `desktop/Coax.Desktop/Services/MasterWorker/MasterWorkerStore.cs`：`MasterWorkerSlot`、`MasterWorkerConfig`、配置读写（`:35-176`）、开关（`:197-210`）、槽位分配（`:264-344`）、历史/会话查找（`:345-469`）、绑定/释放与对账（`:480-610`）、状态与注入标记（`:613-652`）、目录/计数/发现（`:656-720`）。
- `desktop/Coax.Desktop/Services/MasterWorker/MasterWorkerCoordinator.cs`：`WorkerNotice`（`:6-53`）、通知文件与游标（`:55-135`）、`Enqueue`（`:139-153`）、`LatestSeqFor`（`:156-170`）、`PeekPending`/`AckUpTo`（`:173-193`）、`WaitAsync`（`:198-232`）。
- `desktop/Coax.Desktop/ViewModels/MainWindowViewModel.MasterWorker.cs`：槽位解析（`:32-113`）、注入（`:117-148`）、MCP 入口（`:154-180`）、工具实现（`:189-517`）、`worker_wait`（`:548-573`）、回合结束与通知（`:576-727`）。

**会话、注入与通知链路**

- `desktop/Coax.Desktop/ViewModels/MainWindowViewModel.Agent.cs`：会话创建与槽位绑定（`:731-773`）、关闭释放（`:1854-1906`）、MCP 下发（`:1916-1971`）、profile/审批（`:1989-2046`）、会话上限/回收（`:847-946`）、会话行徽标（`:1767-1826`）。
- `desktop/Coax.Desktop/ViewModels/SessionController.cs`：`McpRoleFor`（`:191-192`）、`CreateAsync`（`:199-233`）、MCP 传入（`:320,599`）、`SendCoreAsync` 回合链（`:662-884`）、`OnTurnEnded` 链尾标记（`:830-884`）。
- `desktop/Coax.Desktop/ViewModels/MainWindowViewModel.Send.cs`：发送入口与注入调用（`:87-109`）、`OnPrimaryTurnCompleted`/`OnTurnEnded`（`:1168-1233`）、Master 通知补投触发（`:946-948,1321-1346,1364-1386`）。
- `desktop/Coax.Desktop/ViewModels/MainWindowViewModel.History.cs`：Worker 历史不挤进主连接（`:330-350`）、释放与历史载入（`:865,913-920,997-1004`）；`MainWindowViewModel.LeaderSessions.cs:93-95`。
- `desktop/Coax.Desktop/ViewModels/MainWindowViewModel.Todo.cs:207-258`（TODO 自动驾驶建会话不经过槽位）；`MainWindowViewModel.AgentRuntime.cs:732-812`（Super `create_session`）。
- `desktop/Coax.Desktop/Services/McpBridge.cs:226-289,683-699`（令牌/端点/工具描述）；`Services/McpToolSurface.cs:163-175,653-690`；`Services/McpPolicy.cs:21-48`；`server/ChatACP.WorkerServer.Core/Local/LocalMcpTokens.cs:14-30`。
- `desktop/Coax.Desktop/Services/SessionDiscovery.cs:181-190`；`desktop/Coax.Desktop/Services/WorkspaceStore.cs:13-20,67-97`；`.gitignore:2`。

**界面、设置与探针**

- `desktop/Coax.Desktop/Views/MainWindow.axaml:186-194,384-430,3094-3109`；`ViewModels/Sidebar/WorkspaceRow.cs:48-81`；`ViewModels/Sidebar/SidebarViewModel.cs:299-321`。
- `desktop/Coax.Desktop/ViewModels/MainWindowViewModel.cs:692-693`；`ViewModels/MainWindowViewModel.Settings.cs:636-657`；`ViewModels/SettingsUi.cs:20,95,105,167`；`Services/SettingsText.cs:15-16`。
- `desktop/Coax.Desktop/Views/MainWindow.MasterWorkerProbe.cs`（29 个 `Check("MW...")`；MW7/MW7c 在 `:670-770` 附近）。
- 历史记录：`docs/design/done/2027-01-01-git-worktree-task-routing-todo.md` §4.4–§4.7、§5、§7、§9；`docs/design/BACKLOG.md` §2.31（`:340-352`）。
