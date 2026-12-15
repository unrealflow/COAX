# COAX 实现 Super-agent 的方案分析（2026-12-14）

> 状态：已废弃。2026-12-15 被 `todo/2026-12-15-coax-superagent-single-session.md` 取代：
> 范围收缩为**单一全局 Super agent 会话**，只负责识别意图并派发创建普通会话，派发出的会话走原有 Grok ACP。
> 本文的 Router / Worker / Ticket / Mandate / Watchdog / 常驻 host 方案不实施；§10.2 / §10.5 的 MAF 与模型层实测证据继续有效。

> 状态：方案分析，未改代码。目标是把「Super-agent」作为 COAX 工作区级的新控制面实现，而不是在现有聊天窗口上再加一个多会话列表。
>
> 2026-12-14 底座决策：Router / Worker 的 agent 运行时改用 **Microsoft Agent Framework（MAF）**，不再使用 Grok ACP 会话。
> 依据与本轮实测见 §10；§3–§6 中涉及 ACP 的选型段落以 §10 为准，普通 Chat / Orchestrator 的 Grok ACP 会话保持不变。

## 0. 参考与证据基线

| 项 | 值 |
|---|---|
| 知乎文章 | 《Super-agent 设计探索：迈向更自主的 Agent 系统》，`https://zhuanlan.zhihu.com/p/2099987320443237060`；本次通过 JOTO AI 镜像读取全文（`https://ai.jotoai.com/blog/archive/2026111986019`） |
| 原型仓库 | `deepseek-ai/dsh-superagent-prototype`，本次克隆的 HEAD 为 `8c32a9d`（2026-10-31） |
| COAX 基线 | `D:\SDK\COAX-dev2` HEAD `d2ed620`（2026-12-13） |
| 重要边界 | 原型 README 明确说它是 research prototype，且「文章里的部分设计是未来方向、原型未实现」。本文以文章的分层设计为目标架构，以原型仓库的 `src/core`、`src/executor`、`src/app` 为已验证的可落地形态，不把原型当产品规格。 |

文章核心判断：单 Session 的 Coding Agent 已证明模型能使用工具解决复杂问题，但多任务的上限不再是模型能力，而是人的注意力。Super-agent 的四个基础特征是 **连续、高效、主动、持久**；五个支撑模块是 **双层架构（Router + Worker）、事件驱动、面向人的交互、计算/状态/环境分离、Watchdog**。很多问题是传统计算机系统问题的重述：批处理、Fast/Slow Path、Inline/Spill、投机执行、存算分离、外部 Control Loop。

## 1. 先明确：在 COAX 中实现什么

Super-agent 不是更强的单轮 Agent，也不是把 Worker 面板做得更花。它至少要求下面闭环成立：

```text
外部/本地事件
  -> 程序层准入（Fast Path）
  -> Router 语义判断（Slow Path）
  -> 授权（Mandate）与工单（Ticket）
  -> 隔离的 Worker Session 执行
  -> Worker 向 Router 报告
  -> Router 统一对人回复/请求决策
  -> 事件继续沿 Thread 直通 Worker，或被交回 Router
```

如果只实现 Router + Worker 两个会话，那只是 Agent Team；没有 Source/Trigger/Thread/Subscription 就没有主动；没有持久 Store、恢复与 Watchdog 就没有持久；Worker 直接对用户刷屏就没有连续。

因此建议把 Super-agent 做成 **`Coax.Superagent` 领域层 + `Coax.Desktop` 适配层**，而不是继续扩展 `MainWindowViewModel` 里的编排逻辑。
## 2. COAX 现状：已经有什么，缺什么

### 2.1 可复用的资产

| 能力 | COAX 现有实现 | 对 Super-agent 的价值 |
|---|---|---|
| ACP 会话 | `desktop/Coax.Acp/GrokSession.cs`：`StartAsync`、`NewSessionAsync`、`LoadSessionAsync`、`PromptAsync`、`CancelAsync`、`UpdateMcpServersAsync`，以及 `Update` / `SessionNotification` / `FileWritten` 事件 | Router 与 Worker 的统一执行底座；支持 leader 共享后端、会话载入、工具事件、子代理通知 |
| Worker 池 | `desktop/Coax.Desktop/Services/WorkerPool.cs`：每槽一个 ACP 会话，`CreateAsync` / `SendAsync` / `WaitAsync` / `Remove`，进程额度、终端、写前基线、transcript、完成通知 | 可直接作为 Ticket Executor 的进程/会话管理；但需要补每 Ticket 一个工作目录和输入队列 |
| 双通道编排 | `desktop/Coax.Desktop/Services/Orchestrator/*`：计划校验、拓扑波次、主任务 + Rhai workflow、reviewer 复核门 | 证明 COAX 已有主/从执行 + 复核的局部形态；可复用 reviewer 与状态面板，但它是**用户触发的一次性 run**，不是常驻 Super-agent |
| 工具面 | `McpToolSurface.cs` + `McpBridge.cs`：`chatacp-tools` / `chatacp-context` / `chatacp-wci` / `chatacp-workers`，带调用来源 capability 与审计 | Router/Worker 的领域工具应作为新的 `chatacp-superagent` MCP 端点接入；沿用 `McpPolicy` 的按 caller 限权 + 审计 |
| 持久化原语 | `AtomicFile.cs`、`MemoryStore.cs`、`GrokTranscriptLog`、`TurnHistoryService` | 可复用原子写、损坏隔离、JSONL 追加、工作区路径约定；不需要引入数据库依赖 |
| 调度与后台 | `AutomationService.cs`（cron）、`TaskRunner.cs`、`PtyHostClient/Server`、`AcpHostTransport` | cron 可复用为 Watchdog 的定时驱动；PTY host / ACP host 是执行环境与 Agent Loop 分离的现成 seam |
| 进程边界（已存在） | `desktop/Coax.AcpHost`：独立 exe，作为 agent 的直接父进程 spawn，客户端经命名管道收发 NDJSON 行（open / 控制行），并带 MCP relay；随父进程退出、空闲 10 分钟自退 | 证明 Agent Loop 与执行环境已经能分进程；Superagent 要做的是让 Engine 成为常驻主体，而不是再新建一套 host |
| UI 基元 | `WorkspaceState`、`WorkspaceRuntime`、`OrchestratorPanelViewModel`、`AgentTerminals`、`AttentionService` | 新页面应挂在 `WorkspaceRuntime` 下，状态以快照投影到 VM；注意力只通过既有 `IAttentionService` 提醒 |

### 2.2 关键缺口

| 文章模块 | COAX 现状 | 缺口 |
|---|---|---|
| Router / Worker 双层 | 主会话 + `WorkerPool`，但主会话同时承担聊天、执行、编排、Goal，且 Worker 是职责槽（designer/developer/reviewer）而非 Ticket 会话 | 没有常驻 Router；没有 Ticket 到固定 Worker Session 的绑定；Worker 的工作目录是工作区而非 Ticket 目录 |
| 事件驱动 | `AutomationService` 只有用户配置的 cron / turn 触发；没有内部 Source/Trigger/Thread | 没有事件模型、来源游标、幂等、订阅、直通、Eval |
| 两级过滤 | 有 `McpPolicy` 和 WorkerDuty 写门闩，但那是工具权限，不是事件准入 | 没有 allowed list / admission table / accept mode / 规则匹配 |
| 授权 | 有 Goal / reviewer / 用户确认，但没有 Mandate | 需要版本化 Policy、Mandate、resume revalidation、stop 语义 |
| 上下文组织 | 有 transcript、工具结果、文件引用、折叠；但没有领域对象的引用图 | 需要 Trigger/Thread/Ticket/Assignment 的 ID、Inline/Spill、链式召回 |
| 全双工 | `WorkerPool` 用 cancel + 重发实现细调，不是真正的异步工具循环 | 需要输入队列/steering；至少不能让一条长命令阻塞 Router |
| 多信道 | 只有桌面聊天/终端 | 需要 Channel 抽象；GitHub / IM 的回复不能由 Worker 直接发 |
| 持久 / 恢复 | 会话记录在 Grok 磁盘；应用退出即停止 | 需要 Store、effect/outbox、assignment 恢复、Watchdog、可选 headless host |
| 注意力纪律 | 有 toast / taskbar flash，但聊天流仍可能被 Worker 进度淹没 | 需要沉默工作、只在需要人时说话的产品规则与 UI |

### 2.3 一个容易走错的方向

不要把现有 `OrchestratorService` 直接改造成 Super-agent。`OrchestratorService` 的输入是用户一次输入 + 计划 JSON，输出是一次 run 的 PASS/FAIL；它的主任务是**主会话里的一个真实回合**，没有 Source、Thread、Mandate、Subscription，也没有跨重启状态。它可以作为 Ticket 内部的复杂任务执行器/复核门，但不能作为 Super-agent 的领域核心。

## 3. 目标架构

### 3.1 分层

```mermaid
flowchart TB
  subgraph Sources[Source adapters]
    DS[Desktop chat]
    GH[GitHub issues/PR/CI]
    FS[Feishu/IM optional]
  end

  subgraph Core[Coax.Superagent core]
    IN[Intake]
    EV[Evals / gate]
    TK[Tickets / Mandates]
    AS[Assignments]
    RP[Replies / Outbox]
    ST[(Store: JSONL + snapshots)]
  end

  subgraph Runtime[Coax.Desktop adapters]
    RS[Router session]
    EX[Ticket executor]
    WP[WorkerPool sessions]
    UI[Superagent panel]
    WD[Watchdog]
  end

  DS --> IN
  GH --> IN
  FS --> IN
  RS --> Core
  IN --> EV
  EV --> TK
  TK --> AS
  AS --> EX
  EX --> WP
  WP --> AS
  TK --> RP
  RP --> DS
  RP --> GH
  RP --> FS
  Core --> ST
  UI --> Core
  WD --> Core
```

逻辑上分两层：

- **Router 层**：常驻、全局连续、只做交互/路由/跨任务协调，不执行具体任务。默认不挂 shell。
- **Worker 层**：每个 Ticket 一个上下文隔离的 Worker Session，挂完整执行工具，只向 Router 报告。

物理上前两步都在 COAX 桌面进程内；§10 决策后 Router/Worker 由 MAF 在进程内驱动，`Coax.AcpHost` 只服务于普通 Chat / Orchestrator 的 Grok 会话。Phase 4 把 `Coax.Superagent` core 与 MAF 运行时放进一个 headless host 进程（支持无父进程常驻），桌面退化为客户端。

### 3.2 领域模型（照搬文章/prototype 的最小集合）

| 概念 | COAX 中的定义 | 必须保持的不变量 |
|---|---|---|
| `Source` | 事件流适配器：桌面聊天、GitHub、飞书；每个实例有开关、监听范围、游标、bot 身份 | 重启不重放；先丢掉 bot 自己的消息和范围外事件 |
| `Trigger` | 一条不可变环境事件，带 Source 原生 id、actor、Thread keys、正文/附件引用 | 同一 Trigger 二次接收只产生一个结果；正文是不可信输入 |
| `Thread` | 同一 Issue/PR/IM 话题/桌面会话下的 Trigger 序列 | 同一 Thread 同时最多一个 Eval；Eval 期间到达的 Trigger 合并到下一批 |
| `Eval` | 对一批 Trigger 的判断：程序 gate + 语义 assessment | 不持有跨批状态；Policy 版本变化时丢弃重来 |
| `Policy` | 版本化的规则、allowed list、bot list、admission table、accept mode | 模型输出不能修改 Policy；Mandate 记录接受时的版本 |
| `Mandate` | 一次 accept 授予的范围、强度、命中规则、发送者身份、来源依据 | 不可变；扩大范围必须新 Ticket；只有人工 stop 或 revalidation 失败能撤销 |
| `Ticket` | 一个授权工作单元 | 只有 Eval 能创建；状态独立于 Agent Session；可有多次 Assignment |
| `Subscription` | Ticket 与 Thread 多对多 | 订阅只提供上下文/路由，不授予新权限；人发的消息可 resume 未被人 stop 的 Ticket |
| `Assignment` | Ticket 与某次 Executor 实例的绑定 | pending -> running -> ended；只有最终 Report 能结束 Ticket |
| `Report` | Worker 的结构化汇报：progress / waiting / ready / blocked / failed / dropped | blocked/failed 后无人消息则不再自动输入；ready 才能进入 review |
| `Decision` | accept / stop / ignore / unavailable + reason + 命中的规则 | 与 Trigger 一起构成审计链 |
| `Receipt / Outbox` | 对外回复的幂等记录 | 同一请求只发一次；按 kind 保序重试 |

### 3.3 事件生命周期

```mermaid
sequenceDiagram
  participant S as Source
  participant I as Intake
  participant E as Eval
  participant T as Tickets
  participant X as Executor
  participant R as Router

  S->>I: Trigger(idempotent)
  I->>I: 程序层过滤 + fan-out 到订阅
  I->>E: 未被 Ticket 占有 -> 入 Eval
  E->>R: candidate card(批量)
  R->>E: accept / ignore / attach / stop
  E->>T: accept -> Ticket + Mandate + Assignment + Ack
  T->>X: launch assignment
  X->>R: report(progress/waiting/ready/blocked/failed)
  R->>S: 统一回复/提问/结果
```

关键规则：

- 人发到已有 Ticket 的 Thread 上的消息，**绕过 Eval 直通 Worker**；Worker 决定处理 / 交回 Router / mark unrelated。这是连续和节省 Router token 的关键。
- 订阅允许多对多：一个 Ticket 可以订阅多个 Thread，一个 Thread 也可以被多个 Ticket 订阅；同一 PR 上的并行 Ticket 会同时收到评论，从而自行发现冲突。Worker 之间不直接 RPC。
- Router 仍然能看到所有事件，但只判断尚未被订阅/尚未归属的事件；它不转发已归属事件。
- 所有跨任务决策在 Router；Worker 的推理与工具调用不外泄到聊天。

## 4. 在 COAX 中怎么落地

### 4.1 项目结构

建议新增一个独立工程，避免领域逻辑继续长在 Avalonia VM 里：

```text
desktop/Coax.Superagent/                 # 纯 C# 领域层，不依赖 Avalonia
  Domain/
    Source.cs Trigger.cs Thread.cs Eval.cs Policy.cs Mandate.cs
    Ticket.cs Subscription.cs Assignment.cs Report.cs Decision.cs
  Engine/
    SuperagentEngine.cs Intake.cs Evals.cs Tickets.cs Assignments.cs Replies.cs
  Ports/
    ISource.cs ISourceHost.cs IExecutor.cs IOutbox.cs ISuperagentStore.cs IClock.cs
  Store/
    JsonlStore.cs Snapshot.cs
  Runtime/
    SuperagentRuntime.cs PassScheduler.cs Watchdog.cs
  Prompts/
    router.md worker.md admission.md replies.md
desktop/Coax.Desktop/Services/Superagent/
  DesktopSource.cs GitHubSource.cs DesktopChannel.cs GitHubChannel.cs
  AcpTicketExecutor.cs SuperagentMcpTools.cs SuperagentService.cs
desktop/Coax.Desktop/ViewModels/Superagent/
  SuperagentOverviewViewModel.cs SuperagentTicketsViewModel.cs
  SuperagentTicketViewModel.cs SuperagentThreadViewModel.cs
  SuperagentSettingsViewModel.cs
desktop/Coax.Desktop/Views/
  SuperagentPage.axaml
```

`Coax.Superagent` 不引用 `Coax.Desktop`；`Coax.Desktop` 通过 ports 注入执行器、工具实现、终端与 `IAttentionService`（§10 后执行器是 MAF `MafTicketExecutor`，不再注入 `GrokSession`）。这样同一套 core 以后可以给 `Coax.SuperagentHost`（headless）复用。

### 4.2 Store：先 JSONL，不引入数据库

COAX 已有 `AtomicFile`、损坏隔离和 JSONL 经验。建议：

- `<workspace>/.wci/superagent/state.json`：最新快照（Source 游标、Policy、Ticket 索引、Assignment 索引、Prompt 版本）。
- `<workspace>/.wci/superagent/events.jsonl`：追加式领域事件（trigger.received、decision.recorded、ticket.created、assignment.reported 等），用于审计与崩溃恢复。
- `<workspace>/.wci/superagent/outbox.jsonl`：待发回复 + receipt；发送成功后写 receipt，重启后只补未完成项。
- `<workspace>/.wci/superagent/work/<short-name>/`：Ticket 工作目录（默认，可配置 execution root）。
- 用户级设置放在 `SharedConfig`（`agents.json` 旁边的 superagent 块）或 `%LOCALAPPDATA%\Coax\superagent.json`；**每个工作区的运行状态不写用户级全局文件**。

事务边界：

1. 收到 Trigger：`triggers` 去重 + `threads` 追加 + `subscriptions` fan-out 入队，一次原子提交。
2. 决策：写 Decision + Ticket/Mandate/Subscription/Assignment + 待发 ack，一次提交。
3. Worker Report：写 Assignment/Report/Ticket 状态 + 待发结果，一次提交。
4. 外部副作用（发回复、启动进程）在提交后由 `Effect` 执行；失败按 2s -> 4s -> ... -> 1min 退避重试。

恢复：

- `Assignment.state == pending/running` 重启后标记 interrupted，按新 Assignment 启动，并在首条消息里给先检查工作目录、git 历史、PR 状态、禁止重复外部动作的 recovery note。
- 未读 Input 重新投递；已读但未处理的按 dsh 的 `inputsRead` 语义区分，避免重复。
- Source 游标最后提交；宁可少收一轮，不可重放。

### 4.3 Router 的实现

推荐 **每个工作区一个常驻 Superagent Router Session**，而不是把用户的每个聊天 Session 都当 Router：

- 会话 cwd：工作区根（Router 不需要 Ticket 目录）。
- 模型：单独的 `superagent.routerAgent` / model，默认可用较轻量的模型；Worker 用最强模型。
- 工具：只挂 `chatacp-superagent` 的读/路由/评估/回复工具 + 结构化 `ask_user`；**不挂 shell / write / terminal**。
- 提示词：`router.md` 约束只做任务之间的高层关联与分派、不制定实现计划、不直接执行、一次只问一个具体问题、进度保持沉默、结果才说话。
- 消息 batching：`PassScheduler` 每 2 秒检查一次；Router 忙时，新 candidate 继续入队，下一轮合并成一张批量卡片。不要 per-trigger 调模型。
- 用户入口：Superagent 页面里的聊天框就是 Router 会话；用户消息作为 `DesktopSource` 的 Trigger 进入 gate。普通 Chat 会话不自动进入 Superagent，避免用户开了 5 个会话、Router 记忆被切碎。

### 4.4 Worker / Executor 的实现

`AcpTicketExecutor` 实现 `IExecutor`：

1. **准备**：accept 后为 Ticket 生成短名（kebab-case，不超过 32 字符）和目录；如配置了 `prepare` 命令（例如 `git worktree add`），执行一次并验证目录。
2. **启动**：从 `WorkerPool` 创建/复用一个 worker，要求：
   - `cwd = ticket.execution.directory`
   - `label = worker-<ticket-id>`
   - 不按 duty 复用（必须 `forceNew` 或按 ticket 绑定），否则两个 Ticket 会共享上下文。
3. **派发**：首条 Assignment 消息包含 Ticket id、标题、Mandate 范围、Assignment 文本、来源 Trigger card、相关 Thread id、可用读资源。后续 Input 只发增量。
4. **输入队列**：
   - Worker idle 时立刻发一条合并后的 Input prompt。
   - Worker running 时入队；`SendAsync` 返回后发下一条。
   - 人发来的消息可以走取消当前回合并重发的细调路径（复用 `WorkerPool` 的 revision 语义），但必须保留已交付的 Input 和恢复说明；默认只对 `person` 来源启用。
5. **报告**：Worker 通过 `superagent_report` 工具上报；host 不解析自然语言。兜底：若回合结束没有 Report，host 记录 `waiting` 并把最后一段助手文本作为 summary，提醒 Router 可用 `superagent_ticket_request_status`。
6. **结束**：Ticket 结束或 stop 时取消在途 turn、停止该 Ticket 的后台 jobs/subagents、释放 worker slot；保留 transcript 与工作目录，供恢复/审计。
7. **并发**：新增 `superagent.maxActiveAssignments`（默认 3）与 `superagent.maxPreparing`，不要复用 `workers.maxWorkers` 作为语义上限；`ProcessBudget` 仍是硬上限。

Worker 工具面：

- 读：`superagent_read`（只允许自己的 ticket/threads/inputs/reports）。
- 写：`superagent_report`、`superagent_ack`。
- 订阅：`superagent_thread_follow`、`superagent_thread_unrelated`、`superagent_trigger_handback`。
- 不给 Worker `ask_user`；需要人时用 `blocked` Report + 一个结构化问题，由 Router 转述。
- 不给 Worker `chatacp-workers`（除非显式允许嵌套 subagent），否则 Worker 会绕过 Router 自建 Worker。

需要新增一个 `superagent-worker` duty/preset（可写，仅 Ticket 目录），不要直接复用 `developer`：`developer` 的全局最多 1 个语义会卡住并行 Ticket，且其写门闩按工作区而不是 Ticket 目录。

### 4.5 MCP 工具面

新增 `chatacp-superagent` endpoint（`McpBridge` 第 5 个 endpoint；`McpToolSurface.WantedServers` 按 role 下发）：

| 角色 | 工具 |
|---|---|
| Router | `superagent_read`、`superagent_route`、`superagent_eval`、`superagent_eval_read`、`superagent_eval_decide`、`superagent_ticket_retry`、`superagent_ticket_request_status`、`superagent_ticket_note`、`superagent_trigger_requeue`、`superagent_reply`、`superagent_thread_unsubscribe` |
| Worker | `superagent_read`、`superagent_ack`、`superagent_report`、`superagent_thread_follow`、`superagent_thread_unrelated`、`superagent_trigger_handback` |

审计沿用 `McpPolicy`：

- 未知 caller 拒绝；
- Worker 只能读自己的 ticket；
- `superagent_route` / `superagent_settings_save` 只给 Router/UI，不给 Worker；
- 所有调用写 `.wci/host/mcp-audit.jsonl`，正文不落审计。

`superagent_route` 接受 1-20 个决策，逐项独立执行；一个非法项不能阻止其他项。`superagent_read` 的资源：`tickets`、`triggers`、`threads`、`decisions`、`ticket/<id>`、`thread/<key>`、`trigger/<id>`、`settings`、`prompts`；所有列表带 `next_offset`，所有对象只内联下一跳 ID，形成链式召回。

### 4.6 程序层过滤与语义层判断

程序层（Fast Path，确定性，不调模型）：

1. Source 是否启用、事件是否在监听范围；
2. 是否 bot 自己的消息；
3. actor 是否在 allowed list / bot list；
4. 是否 @/direct；
5. admission table：`explicit | inferred | ignore`；
6. `acceptMode`：`off | observe | auto`；
7. 是否已在订阅 Thread 上（是则直通，不再 Eval）；
8. Trigger 幂等去重；
9. 是否被人工 stop 的 Ticket；
10. 额度、并发、静默时段。

语义层（Slow Path，Router）：

- 只对通过程序层的 candidate 调模型；
- 输入包含候选卡片、Thread 窗口、相关 Ticket、Policy 版本；
- 输出严格 JSON：`decision: accept|ignore|unavailable`、`rule_assessments`、`direction`、`title`、`worktree_name`、`scope`、`reason`、`acknowledgement`；
- `observe` 模式下 accept 只记录 would accept，不创建 Ticket；
- 模型输出不能改变 allowed list / accept mode / 规则文本；这些只在 UI 保存，产生新的 Policy version。

### 4.7 面向人的交互

- **Superagent 页面**是产品主体，不是更多 Session 标签：
  - Overview：只显示需要人的事项（待回答、待复核、blocked/failed、投递失败）和健康状态；
  - Tickets：按阶段分组，详情含 Mandate、规则、Inputs、Assignments、PR 链接、Worker transcript；
  - Threads / Decisions：审计与链式召回；
  - Sources：连接状态、最近错误、过滤计数；
  - Settings：Policy、规则、allowed list、accept mode、并发、模型、prepare 命令；
  - Prompts：Router/Worker/Admission/Replies 的可编辑版本，保存即新版本。
- **Router 聊天**只显示：确认、结果、需要决策的问题。Worker 的推理与工具调用留在 Ticket 详情，不进入聊天流。
- 复用 `IAttentionService`：只有 `person/*` 阶段或健康告警才 flash/taskbar；普通进度不产生通知。
- 一次只问一个结构化问题；`ask_user` 的结果直接成为 Trigger/Input，不靠长报告里夹问题。

### 4.8 Watchdog

Watchdog 必须是**主系统之外**的独立循环，不能只挂在 `PassScheduler` 里：

- 独立 `Task` / `PeriodicTimer`，每 30-60 秒：
  - 进程/心跳：PassScheduler 是否在跑、Store 是否可写、ACP leader 是否可达；
  - Source：上次成功 poll 时间、连续失败次数、游标是否停滞；
  - Effect/Outbox：最老 pending 项的年龄、连续失败次数；
  - Assignment：running 但超过 N 分钟无 Report/无 turn end；同一 Ticket 连续失败；
  - 成本：Router/Worker 的 token/请求异常突增。
- 确定性检查先跑；只有异常才唤起独立的 Watchdog Session（轻量模型、只读 + `ticket_note`/`ticket_retry`/`request_status`）。
- Watchdog 不允许 merge、close issue、改代码、改 Policy；只能在 UI 上给出建议或执行低风险 retry/note。
- 记录 `.wci/superagent/watchdog.jsonl`：观察、判断、动作、结果；Overview 显示最近一条健康结论。
- 真正的 7x24 需要 `Coax.SuperagentHost`（headless）或系统服务；桌面应用关闭时 Watchdog 也随之停止，这一点必须在 UI 明确写出。

## 5. 分阶段实施

### Phase 0：领域内核（2-3 天，可先不接 UI）

- 建 `Coax.Superagent`，实现 Trigger/Thread/Eval/Ticket/Mandate/Subscription/Assignment/Decision 的内存模型。
- 实现 Intake、Evals、Tickets、Assignments、Replies 五个 part 的事务边界。
- 用内存 Store 写单测，覆盖：去重、批量、gate、accept、fan-out、resume、stop、revalidation、report、outbox 幂等。
- 验收：`dotnet test` 中 `Coax.Superagent.Tests` 全绿；不依赖 Avalonia、不启动 agent。

### Phase 1：桌面 MVP（1-2 周）

- `DesktopSource`：Superagent 聊天消息、`ask_user` 回答、用户 stop/retry 等。
- 常驻 Router Session + `chatacp-superagent` MCP endpoint。
- `AcpTicketExecutor`：基于 `WorkerPool`，每 Ticket 一个目录/会话；`superagent_report`。
- Store 快照 + events.jsonl；重启恢复 interrupted assignment。
- Superagent 页面：Overview / Tickets / Ticket 详情；Retry / Stop / Note。
- 验收（`Coax.Spike superagent` + mock agent）：
  1. 同一 Trigger 二次接收只创建一个 Ticket；
  2. Router accept 后 Worker 收到 assignment；
  3. Worker `ready` 后 Router 统一回复一次；
  4. 用户在同 Thread 追问直通 Worker，不经过 Router；
  5. stop 后不再投递；
  6. 重启后 running assignment 进入 recovery，不重复外部动作。

### Phase 2：GitHub Source / Channel（1 周）

- `GitHubSource`：`gh api` 轮询 notifications、订阅的 Issue/PR 评论、CI 状态；游标 + ETag/updated_at。
- `GitHubChannel`：评论、review thread 回复；`gh` 失败按 HTTP 状态分类重试。
- PR 订阅：Ticket 打开的 PR 自动 follow；PR close/merge 结束 Ticket；人评论 resume。
- 验收：只读 fixture + 本地 mock GitHub API；不直接对真实仓库写入，除非显式开启 `auto` 且用户确认。

### Phase 3：Watchdog / 持久化加固（1 周）

- 独立 Watchdog loop + 健康面板。
- Effect/Outbox 的退避、重启补偿、最大 age 告警。
- Session resume：Store 的 Assignment 状态 + 首条 recovery note（§10：MAF 无 ACP 会话可载入，进程内 `AgentSession` 不跨重启）。
- 验收：模拟 leader 断连、Source 连续失败、Worker 卡死、Outbox 卡住；Watchdog 能记录/恢复或明确报告。

### Phase 4：多信道 / 存算分离（后续）

- Feishu/IM Source + Channel（`lark-cli` 或 webhook）。
- 独立常驻 host：复用 `Coax.Superagent` + `Coax.Acp` + 现有 `Coax.AcpHost` 的 spawn/管道经验，但去掉「随父进程退出 + 空闲自退」两条桌面语义，改为计划任务/Windows 服务；桌面经管道或 MCP 连接。
- 远程执行环境：复用 `PtyHostServer` / `AcpHostTransport` 的进程边界，把执行环境留在地面，Agent Loop 在云端/服务端；先做本地 daemon，不做跨公网 A2A。

## 6. 风险与必须先验证的前提

> 2026-12-14：本节的 ACP 相关风险（全双工、leader、每 Ticket 一个 ACP 进程、ACP 恢复）在 §10 的 MAF 底座下作废，保留作历史记录；MAF 底座的新风险见 §10.6。

| 风险 | 说明 | 验证方式 |
|---|---|---|
| ACP 全双工能力 | `GrokSession.PromptAsync` 是发一轮等结果；`WorkerPool` 的 revision 靠 cancel 实现。文章要求的后台工具运行期间仍能接收消息不一定在 COAX 的 ACP 层可用 | 写一个 spike：长命令运行中发送第二条 prompt / `session/steer`（若 Grok wire 支持）；记录 cancel 后的上下文损失 |
| Worker 写权限与目录隔离 | 现有 `WorkerDuty` 的 developer 语义是工作区级、全局最多 1；Super-agent 需要每 Ticket 一个可写目录 | 新增 duty；用真实 Grok 会话验证 `fs/write_text_file` 只能写 Ticket 目录、越界返回明确错误 |
| 进程/会话规模 | 每 Ticket 一个 ACP 会话会推高进程与内存；`ProcessBudget` 是硬上限 | 压测 1/4/8 个 ticket；记录 WS、私有提交、启动时间；必要时改为一个 ACP 进程多 Session |
| Router token 成本 | 常驻 Router 会持续读事件；不 batch 会放大成本 | 在 Spike 中统计 batch=1/4/8 的输入 token、决策延迟；实现按忙闲合并 |
| 提示词注入 | Source 正文、Issue 评论、PR 描述都不可信 | Policy 与 Mandate 只在宿主层判定；prompt 中明确标记 untrusted；模型不能通过文本修改 Policy |
| 外部凭据 | GitHub/Feishu CLI 凭据不能进模型上下文 | 只通过 `gh`/`lark-cli` 子进程使用；MCP 工具不返回 token；对日志/transcript 做 redaction |
| 桌面关闭 | 应用退出后 Router/Worker/Watchdog 全停；`Coax.AcpHost` 现有语义就是随父退出 + 空闲自退 | MVP 明确仅运行时在线；Phase 4 用一个去掉父进程/空闲约束的常驻 host 解决 |
| 与现有 Chat/Orchestrator 的关系 | 用户可能同时开普通 Chat、Orchestrator、Superagent，三套状态会互相干扰 | 一个工作区只允许一个 Superagent 实例；Orchestrator 作为 Ticket 内部执行器，不作为第二套入口 |

## 7. 建议先定的产品决策

1. **一个工作区一个 Superagent，还是全应用一个？** 建议先一个工作区一个，因为工具、终端、记忆、Git 都是工作区作用域；全局版以后通过 A2A/共享 Store 做。
2. **Router 是否可见？** 建议可见：Superagent 页面里固定一个 Router 聊天框；Worker 不显示为可切换 Session。这样既保留连续，又不让用户管理 Session。
3. **第一个外部 Source 选哪个？** 建议 GitHub：与原型一致，`gh` 可验证，PR/Issue/CI 的 Thread 语义最清楚；飞书/IM 放后。
4. **默认 accept mode？** 建议 `observe`：先记录本来会做什么，人工看一段时间后再开 `auto`。
5. **是否允许自动写外部系统？** 建议 MVP 只允许 Ticket 目录 + 本地命令；GitHub 评论/PR 先人工确认，或在 `auto` + 明确规则下开放。
6. **Worker 失败后的策略？** 建议 `blocked`/`failed` 后停止自动输入，等人工消息或 retry；不要无限重试。

## 8. 非目标（避免范围膨胀）

- 不在 MVP 做跨组织 A2A、跨实例身份映射、公网多租户。
- 不在 MVP 做向量数据库/长程语义记忆；先用 ID + 引用图 + 按需读取。
- 不把 Superagent 做成自动提交大量 PR 的工具；先以 `observe` 和人审为主。
- 不复制 DSH 的 Web 面板；COAX 用 Avalonia 原生页面，只借鉴信息结构。
- 不重构现有 Chat/Orchestrator 为 Superagent；两者先并存，边界写清楚。

## 9. 结论

COAX 已经具备实现 Super-agent 的关键底座：ACP 会话、Worker 池、MCP 工具面、编排/复核、原子存储、终端与注意力服务。缺的不是再做一个多 Agent 编排器，而是**领域层**：Source/Trigger/Thread/Eval/Mandate/Ticket/Subscription/Assignment 的事务与恢复语义，以及一个**只路由不执行**的常驻 Router。

最短路径是：

1. 先移植 dsh-superagent 的 `core` 不变量与状态机（纯 C#、内存测试）；
2. 用 MAF `HarnessAgent` 做 `MafTicketExecutor`（每个 Assignment 一个 agent），补每 Ticket 目录、输入队列与 `MafTranscriptAdapter`（§10 替换原 `AcpTicketExecutor` 方案）；
3. 把 `SuperagentTools` 作为 MAF 的 `AIFunction` 工具集给 Router/Worker（`chatacp-superagent` MCP 端点共用同一实现，供普通 Chat 与外部调用）；
4. 用 Superagent 页面承载需要人的信息，而不是把 Worker 进度倒进聊天；
5. 最后加 GitHub Source/Channel 与独立 Watchdog，再考虑 headless host 和存算分离。

这样做的 MVP 能在 2-3 周内交付可验证的闭环；完整形态（GitHub + Watchdog + 恢复 + headless）大约 5-7 周。最重要的验收标准不是能自动干活，而是文章反复强调的那条：**只消耗必要的人类注意力，并且在需要人时把问题准确送到人面前。**

## 10. 底座决策：改用 Microsoft Agent Framework（2026-12-14）

### 10.1 决策

- 用户指令：Super-agent 使用 MAF，不使用 Grok ACP。
- 结论：可行。Router / Worker 的 agent 循环、工具调用与回合内状态由 MAF 在 `Coax.Desktop` 进程内驱动；
  Store、领域模型、Watchdog、页面结构沿用 §3–§4 的设计。普通 Chat / Orchestrator / Worker 的 Grok ACP 会话不受影响。
- 外部前置：MAF 不读取 Grok CLI 的登录态，Super-agent 使用自己的模型凭据；默认从 Grok / dsh 配置的自定义模型目录里选 Anthropic Messages 端点（§10.5）。

### 10.2 本轮实测证据（2026-12-14）

探针工程为临时 net10.0 console（`%TEMP%\maf-harness-probe`，测完已删除），包版本 1.29.0。

| 验证项 | 配置 | 结果 |
|---|---|---|
| 核心 agent + typed tool | `Microsoft.Agents.AI`，`ChatClientAgent` + `AIFunctionFactory.Create` | NativeAOT 原生 exe 完成 FunctionCall → 本地工具 → FunctionResult 闭环 |
| Harness | `Microsoft.Agents.AI.Harness`，`chatClient.AsHarnessAgent(...)` | `HarnessAgent` 创建与 `RunAsync` 在 AOT 下通过 |
| OpenAI 兼容 provider | `Microsoft.Agents.AI.OpenAI`，`OpenAIClientOptions.Endpoint` 指向本地假端点 | AOT 下完成 chat/completions 请求与 JSON 解析 |
| 工具回合 | 假端点返回 `tool_calls`，本地工具执行后第二次请求返回文本 | 输出 `RESULT: tool-ok` / `TOOLRESULTS: echo:hi`，AOT 下通过 |
| Coax AOT 口径 | `PublishAot=true`、`PublishTrimmed=true`、`TrimMode=full`、`EnableTrimAnalyzer=true`、`EnableAotAnalyzer=true`、`JsonSerializerIsReflectionEnabledByDefault=false` | 发布成功，0 条 IL2026 / IL3050 / IL2104 警告 |

- 上游已知缺口：`Microsoft.Agents.AI.Workflows.Declarative` 在 NativeAOT 下 `DeclarativeWorkflowBuilder.Build` 崩
  （issue #9430，1.25.0 复现，仍 open）。Super-agent 不使用 declarative workflows，也不引入 `Workflows`、`Hosting`、`AG-UI` 包。
- 未测：Anthropic / Foundry / Gemini provider 包；真实 xAI 端点（本机无 `XAI_API_KEY`）；`RunStreamingAsync` 的 AOT 表现。

### 10.3 运行时映射

| 原方案（ACP） | MAF 方案 |
|---|---|
| Router = 常驻 `GrokSession` | Router = 每工作区一个常驻 `HarnessAgent` |
| Worker = `WorkerPool` 中的 ACP 会话 | Worker = 每个 Assignment 一个 `HarnessAgent`，并发由 `superagent.maxActiveAssignments` 控制 |
| 工具 = `chatacp-superagent` MCP 端点 | 工具 = 进程内 `AIFunctionFactory.Create` 包装的服务方法；MCP 端点与 MAF 共用同一实现类 `SuperagentTools` |
| Worker 文件 / 终端 = Grok 内置工具 + ACP 事件 | Worker 工具由 Coax 实现：读写编辑走 `AtomicFile` + 差异事件，命令走 `TaskRunner` / `PtyHostClient`，Ticket 目录外拒绝 |
| 会话流 = ACP `session/update` | 新增 `MafTranscriptAdapter`：把 `AgentResponseUpdate`（TextContent / FunctionCallContent / FunctionResultContent）投影成 Coax 现有消息模型 |
| 恢复 = `GrokSession.LoadSessionAsync` | Store 的 Assignment 状态 + 首条 recovery note；MAF `AgentSession` 只保留进程内历史，不跨重启 |

### 10.4 与 ACP 方案相比要新建的东西

1. `IChatClient` 工厂：`superagent.model` 选择 `SuperagentModelCatalog` 条目；默认 Anthropic Messages，目录只收 Grok / dsh 配置里的自定义端点（§10.5）。
2. `SuperagentTools`：`superagent_read` / `route` / `eval` / `eval_decide` / `ticket_*` / `reply` 等作为 C# 方法；
   MCP 的 `chatacp-superagent` 端点与 MAF 工具共用实现，审计仍走 `McpPolicy` 口径。
3. Worker 执行工具：文件读写编辑（原子写 + 审计 + 差异事件）、grep、命令执行、终端读写；只允许 Ticket 目录。
4. `MafTranscriptAdapter` 与 Ticket 详情数据源：Worker 的工具调用与文本进入详情页，不进入聊天流。
5. 取消与 steering：MAF 用 `CancellationToken` 取消在途回合；同 Thread 追问在 Worker 忙碌时入队，替代 ACP 的 cancel + 重发语义。
6. Harness 收敛：关闭 OpenTelemetry、托管 web search、Agent Skills、内置 todo provider（Coax 已有 TODO 体系）；compaction 仅在配置预算时开启。
7. `chatacp-superagent` MCP 端点保留给普通 Chat 与外部调用，不再充当 Router / Worker 的唯一工具通道。

### 10.5 模型来源、协议与凭据（2026-12-15 修订）

- **默认协议：Anthropic Messages**（`POST {base}/v1/messages`，`x-api-key` + `anthropic-version`）。Super-agent 的模型目录只收录自定义的 Anthropic 协议端点；OpenAI 协议的自定义模型暂不进入默认目录（后续可扩展第二适配器）。
- **来源一：Grok 配置** `%USERPROFILE%\.grok\config.toml`
  - `[model.<key>]` 表；只有同时设置了 `base_url` 且 `api_backend = "messages"` 的条目算自定义模型。仅覆盖内置模型字段（例如只写 `api_key`）的表直接忽略，`grok-4.7` 等内置/预取模型不进入目录。
  - 凭据：`api_key`，或 `env_key`（字符串/数组，取第一个非空环境变量）。
  - 其余字段：`name` / `context_window` / `reasoning_effort` / `extra_headers`。
- **来源二：dsh 配置** `%USERPROFILE%\.dsh\settings.yaml`
  - 结构 `llm-pi-ai.providers.<id>`：`api: 'anthropic-messages'`、`baseURL`、`apiKey` / `apiKeyEnv`、`models[]`（`id` / `name` / `contextWindow` / `reasoningEfforts`）。
  - 活跃文件可能是 `settings.yaml.imported` 或最新的 `settings.yaml.*.bak`（本机 2026-12-15 只有备份）：读取顺序 `settings.yaml` → `settings.yaml.imported` → 含 `llm-pi-ai:` 的最新 `.bak`。
  - 凭据：`apiKey` 优先；否则按 `apiKeyEnv` 从 `%USERPROFILE%\.dsh\.credentials.yaml` 的 `refs` 解析，再退回同名环境变量。
- **去重**：按 `(协议, 规范化 baseURL, 模型 id)` 合并两条来源；`baseURL` 规范化（小写 host、去尾斜杠、保留路径，`/v1` 不重复拼接），模型 id 精确匹配（两类配置里都是 `CLAUDE-MYFLICKER-*` 大写形式）。显示名、contextWindow、reasoningEfforts 取有值的一方并标注来源。
- **选择与持久化**：`~/.chatacp/agents.json` 的 `superagent.model`（模型 key）指定默认；缺省取目录第一项（按来源优先级 Grok → dsh，再按显示名）。目录只读，不回写 Grok/dsh 配置。
- **协议适配器**：不使用 `Microsoft.Agents.AI.Anthropic`。2026-12-15 实测该包在 Coax 口径（`PublishAot=true` + `TrimMode=full` + `JsonSerializerIsReflectionEnabledByDefault=false`）下：
  - 发布产生 `IL2104` / `IL3053`（`Anthropic.dll` 自带 trim/AOT 警告）；
  - 原生 exe 运行到 `AnthropicChatClient.CreateMessageParams` 直接抛 `InvalidOperationException: Reflection-based serialization has been disabled for this application`。
  - 因此改为自实现 `AnthropicMessagesChatClient : IChatClient`：`HttpClient` + `JsonNode`/`JsonDocument` 手工读写 Messages 请求/响应（含 `tool_use` / `tool_result` / `thinking` 块），不依赖任何反射序列化。
- 环境变量 key 照旧支持；Grok CLI 的 OAuth 登录态与 MAF 不互通，不把 CLI token 当 API key 使用。

### 10.6 新风险

| 风险 | 说明 | 缓解 |
|---|---|---|
| 无凭据 | 目录里没有可用 Anthropic Messages 模型（或全部缺 key）时 Super-agent 不能启动 | 设置页与健康面板显示「模型未配置」；诊断列出读取的配置文件与被跳过的条目 |
| 进程内崩溃隔离 | ACP 方案每个 agent 是独立进程，MAF 在同一进程 | 工具内部捕获异常并返回结构化错误；Watchdog 监控长任务；后续可把 Super-agent 移入 headless host |
| 依赖体积与内存 | Harness 默认自带 OTel、skills、todo、web search、compaction | 逐项 `Disable*`，按角色开启；压测 1/4/8 并发并记录私有提交 |
| 审批与权限 | Coax 的权限 UI 面向 ACP `request_permission` | Super-agent 用 Mandate 授权；写工具在函数内校验执行目录；需要人的动作走 `superagent_report(blocked)` + Router 提问 |
| 上游 AOT 回归 | MAF 迭代快，declarative workflows 已出现 AOT 缺陷 | 锁定 1.29.0；CI 增加 MAF 的 `PublishAot` 冒烟；升级前重跑 §10.2 探针 |

### 10.7 实施顺序（替换 §5 的 Phase 1）

1. Phase 0 不变：领域内核与 Store 与运行时无关。
2. Phase 1a：`IChatClient` 工厂 + `SuperagentTools` + `MafTicketExecutor` 最小闭环（accept → Worker 执行 → report）。
3. Phase 1b：`MafTranscriptAdapter` + Superagent 页面（Overview / Tickets / Ticket 详情）。
4. Phase 1c：Worker 执行工具（文件、grep、命令）与 Ticket 目录隔离验收。
5. Phase 2 起不变：GitHub Source / Channel 继续走 `gh` / `lark-cli` 子进程。
