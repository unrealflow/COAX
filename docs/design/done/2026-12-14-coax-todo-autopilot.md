# COAX 工作区 TODO 自动驾驶（Todo Autopilot）设计文档

> 语义更新（2026-12-29）：决策 1 的「不做 reviewer 复核门」已被完成权收口取代——执行会话 `todo_complete` 只提交完成申请
> （状态 `review`），Super agent 的 `todo.complete` 复核后才落 Done。本文中的「完成」表述按新链路理解，详见
> `done/2026-12-29-todo-completion-superagent-gate.md`。

> 状态：**已实现并回归（首版全量落地，2026-12-14）**。本文是实现契约，不是调研笔记；§22 是 acrew 复核后对原稿的修订，冲突处以 §22 为准；§23 是本轮验收记录。
> 日期：2026-12-14　基线：`D:\SDK\COAX` main（由 `D:\SDK\COAX-dev2` HEAD `d2ed620` 移入）
> 关联：`docs/design/done/2026-12-15-coax-superagent-single-session.md`（Super-agent 现行范围：单一全局会话；本文是其 TODO 子集，先落地）。旧的多 Ticket 总纲已归档为 `deprecated/2026-12-14-coax-superagent-implementation.md`。
> 决策已定（用户 2026-12-14 拍板）：
> 1. 完成判定 = **agent 自报 + 宿主证据校验**（不做 reviewer 复核门）
> 2. 让位策略 = **已开始的跑完，不开新任务；电脑 30 分钟无任何用户操作则接管**
> 3. **不做 git worktree 隔离**，同一工作区串行
> 4. 产品问题 D1–D5 **全部按推荐定稿**（自动继续 / 每次接管 20 项 / 阻塞不占队头 / 原文 64 KiB–1 MiB / 不限制工具并发），见 §18

---

## 0. 一句话定义

> 给一个工作区挂一条**持久 TODO 队列**和一个**串行调度器**：人不在时它自动取下一件、开一个专用会话干完、带证据自报完成、再取下一件；人一回来它就只收尾不开新活。

它不是聊天窗口的增强，也不是多开几个 agent。它解决的是三件具体的事：

| 痛点 | 机制 |
|---|---|
| 一个工作区里堆了很多需求 / Bug 单，只能一件一件来 | 持久队列 + FIFO / 手工排序 |
| 几个会话同时跑会互相改坏文件 | **工作区级互斥**：任一时刻只有一个自动回合在写 |
| 想让它自己跑，但不想它跟人抢 | **用户活动闸门**：人活跃时只收尾不开新；30 分钟无人操作才接管 |

---

## 1. 与 Super-agent 的关系（先划清边界，避免又做成半成品）

| 完整 Super-agent（见总纲） | 本文范围 |
|---|---|
| Source = GitHub / IM 事件流 | **Source = 人写进 TODO 列表的条目**（已被人明确授权，因此不需要语义准入） |
| Router 判断该不该接 | **跳过**。这正是文章说的 Fast Path 命中：程序层能判定的不调模型 |
| Ticket / Mandate | `TodoItem`（人写的原文即 mandate） |
| Assignment | 一次回合 |
| Worker 池并行 | **不用**。串行，直接一个专用主会话（理由见 `8.1） |
| Outbox 对外回帖 | 不做（没有外部渠道） |
| Watchdog 独立进程 | 内嵌为调度器 tick 里的**无进展检测**（不独立成会话） |

**结论**：本文做完，Super-agent 的持久、主动、注意力纪律三条腿就有了；以后接 GitHub 只需把 Source 从 TODO 列表换成 issue 流，调度/互斥/恢复/证据校验全部复用。

---
## 2. 精确规则（把三条决策翻译成不变量）

### 2.1 上级不变量

| # | 不变量 | 违反时的表现 |
|---|---|---|
| I1 | **同一工作区同一时刻最多一个自动回合在写盘** | 由 `6 的互斥闸门保证；闸门不通过就等，不抢 |
| I2 | **不打断在途回合**，任何暂停都发生在回合边界 | 需要中断时走既有 CancelActiveTurn 语义，记 cancelled 事件，不算失败 |
| I3 | **人活跃时不开新 TODO**，已开始的跑到终态或上限 | 见 `2.2 |
| I4 | **完成必须有可核对的证据**，没有证据的完成不算完成 | 见 `9 |
| I5 | **同一 TODO 的续跑不换会话**；换 TODO 必换新会话 | 见 `8.3 |
| I6 | **重启不重放已完成的外部动作**，恢复先看现状 | 见 `10.3 |
| I7 | **任何状态变更先落盘再执行副作用**（先提交后干活） | 见 `4.4 |

### 2.2 让位与接管（本文最核心的一张表）

设 `idle` = 现在 − max(最后一次操作系统键鼠输入, 最后一次 COAX 内交互)。阈值 `idleMinutes` 默认 30。

| 场景 | 行为 | UI 状态 |
|---|---|---|
| 无 TODO 在跑，`idle < idleMinutes` | **不开新 TODO** | `等待接管 · 还有 N 分钟` |
| 有 TODO 在跑，用户回来操作电脑 | **不打断当前回合**；该 TODO 继续到终态或 `maxTurnsPerTodo`（决策 2 原文） | `执行中 · 本项完成后暂停` |
| 有 TODO 在跑，另一个会话或 worker 在跑 | 等对方结束再续跑（互斥），**不取消对方** | `让位 · 等待工作区空闲` |
| 无 TODO 在跑，`idle >= idleMinutes` 且工作区空闲 | **接管**：认领下一个 TODO | `已接管 · 执行 #k` |
| TODO 到终态，但用户仍活跃 | 不接下一个，回到等待 | `等待接管` |
| 用户点「暂停自动驾驶」 | 当前回合跑完即停，TODO 置 `Paused` | `已暂停（人工）` |
| 用户点「立即中断」 | 取消在途回合，TODO 置 `Paused`，记 interrupted 事件 | `已暂停（人工中断）` |
| 进程退出 / 崩溃 | 重启后 `Running` 转 `Paused`，等下一次接管 | 恢复横幅 |
| 屏幕锁定 / 休眠 | 锁屏算无操作（`allowWhenLocked` 默认 true）；休眠期间进程不跑，唤醒后继续 | `屏幕已锁定` |

**迟滞（hysteresis）**：接管后若用户又活跃，不做立刻回退，而是**跑完当前项**再回到等待；再次接管需重新满足 `idle >= idleMinutes`。避免用户碰一下鼠标就反复横跳。

**两个手动旁路**：

- `enabled = false`：整个自动驾驶关闭，只保留 TODO 面板。
- 面板上的「立即接管」按钮：一次性接管，**忽略 `idle` 条件但仍遵守互斥与回合上限**；本项完成即失效。

### 2.3 术语对齐

| 本文 | 代码标识 | 说明 |
|---|---|---|
| TODO 项 | `TodoItem` | 一条需求 / Bug 单 |
| 自动驾驶 | `TodoAutopilot` | 每工作区一个调度器实例 |
| 专用会话 | `TodoSession` | 自动驾驶创建，标题带 TODO 前缀，一个 TODO 一个 |
| 回合 | `Turn` | 一次 `SendHostAsync`，内部等 `PromptAsync` 返回 |
| 认领 | `Claim` | Pending 转 Running 的原子转移，带进程内与跨进程互斥 |
| 让位 | `Yield` | 因用户活跃或别的执行体在跑而暂停开新活 |

---

## 3. 领域模型

### 3.1 `TodoItem`

| 字段 | 类型 | 说明 |
|---|---|---|
| `Id` | string | `todo-8位十六进制`，创建时生成，**与排序无关**，永不复用 |
| `Title` | string | 一行摘要；空则取 Body 首行截断 |
| `Body` | string | Markdown 原文（需求 / Bug 单），上限 64 KiB |
| `Acceptance` | string? | 人写的验收条件，自由文本，给 prompt 与 UI 用 |
| `Checks` | TodoCheck 数组 | **机器可核对的验收项**（可选），见 `9.4 |
| `Status` | `TodoStatus` | 见 `3.3 |
| `Order` | int | 手工排序，小在前；同值按 `CreatedAt` 先进先出 |
| `Attempts` | int | 已消耗回合数（含续跑） |
| `VerificationFailures` | int | 证据校验连续失败次数 |
| `SessionId` | string? | 归属 Grok session id，恢复时用 `LoadSessionAsync` |
| `LocalSessionId` | string? | 归属 `SessionRuntime.LocalId`，进程内快速定位 |
| `Handoff` | string? | 交接说明，喂给下一个 TODO |
| `Evidence` | TodoEvidence 数组 | 最后一次自报的证据，只留最近一份 |
| `BlockedReason` | string? | Blocked 或 Failed 的原因 |
| `Origin` | `manual` 或 `agent` | agent 追加的子任务标记为 agent，UI 默认折叠 |
| `CreatedAt` / `UpdatedAt` | DateTimeOffset | 审计 |
| `StartedAt` / `EndedAt` | DateTimeOffset? | 首次认领 / 终态时间 |
| `LastTurnAt` | DateTimeOffset? | 最近回合结束时间，无进展检测用 |
| `DirtyAtStart` | bool | 认领时工作区是否脏，见 `10.2 |

### 3.2 TodoCheck（机器可核对的验收项，人写）

| 字段 | 类型 | 说明 |
|---|---|---|
| `Kind` | `command` 或 `fileContains` | 目前只支持这两种，保持可判定 |
| `Command` | string? | command 用；宿主**会真的重新执行**，默认超时 300 s |
| `ExpectExit` | int? | 期望退出码，默认 0 |
| `Path` | string? | fileContains 用；相对工作区 |
| `Pattern` | string? | fileContains 用；字面量，或 `regex:` 前缀表示正则 |
| `Expect` | `present` 或 `absent` | 默认 present |

### 3.3 状态机

```mermaid
flowchart LR
  P[Pending] --> R[Running]
  R --> D[Done]
  R --> B[Blocked]
  R --> F[Failed]
  R --> U[Paused]
  U --> R
  P --> C[Cancelled]
  U --> C
  D --> P
  B --> P
  F --> P
```

| 状态 | 含义 | 会自动再被调度吗 |
|---|---|---|
| `Pending` | 待做 | 会 |
| `Running` | 已认领，进行中 | 会（续跑同一会话） |
| `Paused` | 被让位 / 人工暂停 / 崩溃恢复 | **会**，下次接管时继续 |
| `Done` | 证据校验通过 | 不会 |
| `Blocked` | 需人介入，原因明确 | **不会**，等人点重试 |
| `Failed` | 不可恢复错误 | **不会** |
| `Cancelled` | 人工取消 | 不会 |

**为什么没有单独的 Verifying 态**：证据校验是 `todo_complete` 工具调用的同步返回值（文件检查是毫秒级，命令重跑是一次子进程），不需要持久中间态。校验中途进程崩溃则 TODO 仍是 `Running`，恢复后继续，不会误判为完成。

---

## 4. 持久化

### 4.1 目录布局

```text
<workspace>/.wci/todo/
  queue.json          # 权威快照：TodoItem 数组 + schema 版本 + 统计
  events.jsonl        # 追加式审计事件（只增不改）
  autopilot.lease     # 单实例租约（pid / 心跳 / 状态快照）
  sessions.json       # todoId 到 Grok sessionId 的映射（跨重启恢复用）
  archive.jsonl       # 已完成条目的归档（超过保留数时迁入）
  run/<todoId>/       # 该 TODO 的辅助产物（证据、输出摘要、diff 快照）
```

**为什么不放用户级目录**：TODO 的语义是「这个工作区要做什么」，跨工作区不可共享；放进 `.wci/` 与既有 memory / host 目录同级，天然随工作区备份或删除。

### 4.2 queue.json 字段

顶层四个键：`v`（schema 版本 int）、`updatedAt`（ISO 8601 字符串）、`stats`（各状态计数）、`items`（TodoItem 数组，字段与 `3.1 一一对应，JSON 用小驼峰）。

序列化用 `System.Text.Json` 源生成上下文（`JsonSerializerContext`），与 COAX 现有 AOT 友好做法一致；**禁止反射式序列化**，否则 NativeAOT 下会静默丢字段。

**schema 版本**：读到 `v > 1` 拒绝加载并在 UI 报错（不猜、不降级写）；读到缺失或 `v < 1` 则按 `1` 加载并补字段。将来升级只写单向迁移函数。

### 4.3 events.jsonl 事件

一行一个 JSON，字段 `ts` / `kind` / `todoId` / `actor` / `data`。`actor` 取值 `user` / `autopilot` / `agent`。

| kind | 何时 |
|---|---|
| `todo.created` / `todo.updated` / `todo.deleted` | 人编辑 |
| `todo.claimed` | 认领成功（含 attempt 序号） |
| `todo.turn.started` / `todo.turn.ended` | 每个回合的边界 |
| `todo.evidence.rejected` | 证据校验失败（含失败明细） |
| `todo.completed` | 校验通过转 Done |
| `todo.blocked` / `todo.failed` / `todo.cancelled` | 终态 |
| `todo.paused` / `todo.resumed` | 让位与恢复 |
| `autopilot.takeover` / `autopilot.yield` | 接管 / 让位（含 idle 秒数、忙因） |
| `autopilot.refused` | 因脏工作区等原因拒绝启动 |
| `store.quarantined` | 文件损坏被隔离 |

**容量**：单文件超过 4 MiB 轮转为 `events.1.jsonl`（保留最近 3 份），与 COAX 既有的不无界增长约定一致。

### 4.4 写入协议（先提交后干活）

| 操作 | 步骤 |
|---|---|
| 认领 | 取跨进程锁 → 重读盘 → 校验仍为 Pending → 写 Running/StartedAt → 落 events → 释放锁 → **然后**建会话 |
| 完成 | 校验证据 → 取锁 → 重读 → 写 Done/Evidence/Handoff → 落 events → 释放 → **然后**通知 UI、归档会话 |
| 任何写 | 统一走 `TodoStore.Mutate`：锁内「读-改-写-校验回落」，不做整份覆盖 |

**原子写**：复用 `Services/AtomicFile.cs` 的 `WriteAllText`（临时文件 + 替换）。**跨进程互斥**：复用同文件的 `AtomicFile.Acquire(path, timeout)`（已有 `FileShare.None` 实现），锁粒度是整个 `queue.json`。

### 4.5 损坏隔离与容量

- `queue.json` 解析失败 → 用 `AtomicFile.TryQuarantine` 改名隔离，UI 明确报「已隔离、队列不可用、可手动恢复」，**绝不静默重建空队列**。
- `maxPendingItems` 默认 500：超出时拒绝新增并提示，不丢最旧的。
- `maxDoneRetained` 默认 200：超出按 `EndedAt` 迁入 `archive.jsonl`。
- `maxBodyBytes` 默认 64 KiB：超出截断并标记 `bodyTruncated`，避免单条工单撑爆快照。

### 4.6 单实例租约

`autopilot.lease` 含 `pid` / `instanceId` / `startedAt` / `heartbeatAt` / `state`，每次 tick 在锁内刷新 `heartbeatAt`。

- 启动时若 `now - heartbeatAt < 3 * tickSeconds`，说明另一个进程在跑：本进程只读跟随（不调度、不写）。
- 超过 3 个 tick 无心跳 → 视为陈旧，可抢占并落 `autopilot.takeover` 事件（带 `stalePid`）。
- 退出时删租约（`DisposeAsync` 内 best-effort）。

---

## 5. 用户活动探测

### 5.1 双源取最大值

`UserActivityProbe` 暴露 `LastUserActivityUtc` 与 `Idle`，来源两个，取**更近**的那个：

| 来源 | 实现 | 覆盖范围 |
|---|---|---|
| 操作系统键鼠 | `user32!GetLastInputInfo`（P/Invoke，取 `LASTINPUTINFO.dwTime`，与 `GetTickCount` 同基准） | **全局**：别的程序里敲键盘、动鼠标也算 |
| COAX 内交互 | 窗口侧在发送、点击、滚轮、切页签、输入框键入时调 `Touch()` | 应用内兜底，也在 OS 探测失败时单独工作 |

只查 COAX 内交互是不够的：用户可能正在浏览器查资料、在 IDE 改代码，那时启动自动驾驶就会跟人抢文件。这正是需求 2 的来源。

### 5.2 已知语义与坑（必须在 UI 或文档里承认）

- `GetLastInputInfo` 是**会话级**的：RDP、多用户、服务会话下语义可能与本地不一致，**未验证**。
- 返回值是 32 位 tick，约 49.7 天回绕一次。用 `unchecked(uint)(now - dwTime)` 的无符号差值，不要直接相减。
- 只有键鼠算输入：用户看视频、读文档 30 分钟不动键鼠会被判定为无人。**这符合需求原文**（电脑无任何用户操作），但设置页要写明。
- 锁屏：`GetLastInputInfo` 在锁屏期间是否更新取决于输入是否送到会话。额外读锁屏状态（`OpenInputDesktop` 失败即视为锁定），按 `allowWhenLocked` 决定是否可接管。
- **P/Invoke 在 NativeAOT 下可用**，但需 `[LibraryImport]` 源生成或 `[DllImport]` + 明确 `EntryPoint`；AOT 实测**未验证**，S1 先用 AOT 发一版最小探针确认。
- 非 Windows 平台：S1 只做 Windows，接口抽好，其它平台退回「仅 COAX 内交互」。

### 5.3 注入时钟以便测试

调度逻辑全部走注入的 `ITodoClock`（`UtcNow` / `Delay`），生产实现包 `DateTimeOffset.UtcNow` 与 `Task.Delay`。**不在调度器里直接调静态时间**，否则「30 分钟」这类断言无法自动化。

---

## 6. 互斥闸门

### 6.1 聚合查询 `IsWorkspaceBusy`

新增于 `WorkspaceRuntime`，返回 `(bool busy, string reason)`，逐个口径检查并**短路在第一个非空项**（便于 UI 显示在等什么）：

| # | 口径 | 代码依据 | 现状 |
|---|---|---|---|
| 1 | 任一会话回合在跑 | `WorkspaceState.Sessions` 里 `s.Busy` | 已有 |
| 2 | 任一 worker 回合在跑 | `WorkspaceRuntime.Workers.List()` 的 `Busy` | 已有 |
| 3 | worker 处于细调等待 | `WorkerPool` slot 的 `WorkflowWait` | 需加只读查询 |
| 4 | Rhai workflow 有运行中的 run | `WorkspaceRuntime.Workflows` | 需加只读查询 |
| 5 | 编排 run 在跑 | `WorkspaceState.Orchestrator` 快照 phase | 需确认快照字段 |
| 6 | 复核回路在跑 | `WorkspaceState.ReviewLoop` | 需确认 |

**注意**：自动驾驶自己的会话在 #1 里会命中，因此查询必须带 `exceptLocalSessionId` 参数，由调度器传入自己的会话 id。

### 6.2 为什么必须查全部 6 个口径

只查会话是最容易犯的错：编排的回合发生在主会话（#1 能覆盖），但 workflow（#4）与 worker（#2）是**独立执行体**，它们在跑时工作区同样在变。漏了就会出现「自动驾驶以为空闲，其实 CI 脚本正在写 build 产物」。

### 6.3 等待策略

闸门不通过时**不阻塞线程**，只记录原因并在下一个 tick 重试（`tickSeconds` 默认 10），同时 UI 显示 `让位 · 等待工作区空闲（原因）`。

不做排队等锁式的阻塞，避免自动驾驶和用户操作互相等待成死锁。

---

## 7. 调度器 `TodoAutopilot`

### 7.1 生命周期

- 由 `WorkspaceRuntime` 构造时创建（惰性：首次打开 TODO 面板或 `enabled=true` 时启动定时器），随 `WorkspaceRuntime.DisposeAsync` 停止。
- 一个工作区一个实例；窗口切走不影响它继续跑（与「后台工作区」既有语义一致）。
- 定时器用 `PeriodicTimer` + `CancellationToken`；tick 内**绝不阻塞 UI 线程**，一切 UI 更新经 `Action<Action> Post` 回投。
- 也订阅三个事件做提前唤醒：`TurnEnded`、`WorkerRemoved`、`UserActivityProbe.Touched`（后者只更新 idle，不触发调度）。

### 7.2 单次 tick 的判定顺序

```text
tick():
  1. if (!policy.Enabled)                     -> 状态 Idle(disabled)，退出
  2. if (!lease.Owned)                        -> 状态 Follow(另一实例在跑)，退出
  3. refresh lease heartbeat
  4. (busy, reason) = runtime.IsWorkspaceBusy(except: ownSessionLocalId)
  5. idle = probe.Idle
  6. running = store.CurrentRunning()          // Running 或 Paused 且属于本自动流程
  7. if (running != null) {
         if (busy)                          -> 状态 Yield(等别的执行体)，退出
         else if (running.Status == Paused) -> Resume(running)
         else if (需要续跑)                 -> ContinueTurn(running)
         else                              -> 等回合结束事件
         if (idle < idleMinutes)            -> 标记 yieldAfterCurrent（状态 FinishingThenYield，但本项仍继续）
         return
     }
  8. if (idle < idleMinutes && !manualTakeover) -> 状态 WaitingForIdle(剩余 N 分钟)，退出
  9. if (busy)                                 -> 状态 WaitingForWorkspace(reason)，退出
 10. next = store.NextRunnable()               // Pending，按 Order 再按 CreatedAt
 11. if (next == null)                         -> 状态 Idle(all done)，退出
 12. if (!gate.DirtyOk(next))                  -> Block(next, 脏工作区)，退出
 13. Claim(next) -> 建会话 -> 发 Kickoff 回合 -> 状态 Running(next)
```

**「需要续跑」的判定**（第 7 步内）：`LastTurnAt` 非空 且 `Status == Running` 且上一回合已结束 且未收到 `todo_complete`，说明 agent 只是停了没说完成 → 发 Continue 回合。

**第 7 步故意不看 `idle`**：这就是决策 2 的「已开始的就跑完」。人回来后本项继续跑到终态或 `maxTurnsPerTodo`，只置 `yieldAfterCurrent` 标记；到第 8 步才因为 `idle` 不足而不再认领新项。

**D1 自动继续**：本项到终态后立刻回到第 8 步判定。只要队列还有 Pending、工作区空闲、`idle` 仍 >= 阈值、且未到 `maxTodosPerShift`，就在**新建会话**里开始下一项（§8.3）。

### 7.3 对外状态快照

调度器对外只暴露一个不可变快照（供面板与 Inspector 探针读取）：

| 字段 | 取值 |
|---|---|
| `Phase` | `Disabled` / `WaitingForIdle` / `WaitingForWorkspace` / `Running` / `FinishingThenYield` / `Paused` / `Idle` / `FollowOtherInstance` |
| `Reason` | 人话原因（含 busy 来源、剩余分钟数） |
| `CurrentTodoId` / `CurrentAttempt` | 当前项与回合序号 |
| `NextCheckAtUtc` | 下次 tick 时间，UI 拿来显示倒计时 |
| `IdleSeconds` | 当前 idle，便于用户理解为什么不接管 |
| `LastError` | 最近一次调度异常（不吞异常） |

状态快照带版本号 + `Changed` 事件，面板按快照重绘，不做细粒度绑定（与 `OrchestratorPanelViewModel` 同一模式）。

---

## 8. 会话与回合

### 8.1 为什么用主会话而不是 `WorkerPool`

| 维度 | 主会话（`SessionRuntime` + `SendHostAsync`） | Worker 池 |
|---|---|---|
| 工作目录 | 可指定（当前实现里 `WorkerPool` 全部共用池级 `Cwd`） | 池级 `Cwd`，**无法按 TODO 区分** |
| 上下文/会话归属 | 一对一会话，标题、历史、导出都齐全 | 按 duty 复用，两个 TODO 会串上下文 |
| 用户可见性 | 在页签里能随时看、随时接管输入 | 面板形态不同，用户不习惯 |
| 打断语义 | `CancelAsync` + 回合边界干净 | 细调队列与 revision 语义更复杂 |
| 适用场景 | 一个任务一个会话、串行 | 并行子代理、职责分工 |

结论：**MVP 用主会话**。这也符合决策 3（不做 worktree、串行）。以后要并行时再引入 worker 池与每 Ticket 目录，属于 Phase 2。

### 8.2 会话创建与命名

- 标题：`[TODO] 登录页 Safari 白屏`（前缀固定，便于用户在页签里一眼认出，也便于让位闸门识别）。
- 走与手动新建完全相同的创建路径（同样的 MCP 服务器集合、同样的 agent preset、同样的 transcript 落盘），**不另开一条私有通道**，否则历史、导出、计费都会缺一块。
- 创建后立刻写 `sessions.json` 映射（`todoId -> grokSessionId`），并回填 `TodoItem.SessionId / LocalSessionId`。
- 并发上限：同时最多 1 个自动会话（串行语义）；手动会话不受限。

### 8.3 续跑不换会话，换 TODO 必换会话

| 时机 | 行为 | 原因 |
|---|---|---|
| 同一 TODO 的第 2..N 回合 | **同会话**发 Continue | 保留已读文件、已跑命令、已达成的中间结论 |
| TODO 转终态 → 下一项 | **新建会话** | 上下文归零，避免上一项的思路污染下一项；也避免上下文无限膨胀 |
| 崩溃恢复 `Paused -> Running` | 优先 `LoadSessionAsync(SessionId)` 续原会话；失败则新建 + Recovery 提示 | 尽量保住已有进展 |
| 用户手动在自动会话里插话 | 允许，但视为对该 TODO 的人工干预（记 `actor=user` 事件）；不影响自动化归属 | 不劫持用户输入 |

### 8.4 三个 prompt 模板

**Kickoff（首回合）**：

```text
你在执行本工作区 TODO 队列中的第 {n}/{total} 项。工作区：{cwd}

【本项任务】
标题：{title}
原文：
{body}

【验收条件】
{acceptance 或「未提供，按原文判断」}

【机器可核对的检查项】（宿主会真的执行，请让它们通过）
{checks 逐条}

【上一项交接】
{handoff 或「这是第一项」}

【流水线规则 —— 必须遵守】
1. 只做这一项，不要顺手改其它 TODO 的东西。
2. 完成后必须调用 todo_complete，evidence 要能被宿主复核：
   - 文件类：path 必须真实存在，且在本项开始后被改动；
   - 命令类：命令必须真的能跑通（宿主会重新执行一次）。
   没有证据的「完成」不算完成，会被驳回并计入一次校验失败。
3. 做不了就调 todo_block，写清卡在哪、需要人做什么；不要硬试第 4 遍。
4. 不要问「要不要继续」——宿主会自动续跑你。
5. 发现的新问题用 todo_note 记下来，不要现在就修。
```

**Continue（续跑回合）**：

```text
继续本项 TODO（第 {attempt}/{maxTurns} 回合）。

上次回合结束时没有收到 todo_complete 或 todo_block。请接着做，不要从头重来：
先看一眼当前工作区状态（git status / 相关文件），再决定下一步。

提醒：本项剩下的回合数是 {remaining}。如果判断做不完，请立刻 todo_block 并说明原因。
```

**Recovery（崩溃重启后续跑）**：

```text
本项 TODO 在上一轮进程退出时没有正常结束（状态已从 Running 转为 Paused）。现在继续。

先做现状核对，禁止重复已完成的外部动作：
1. git status / git diff：看已经改了哪些文件；
2. 读相关文件，确认说到哪一步；
3. 只补没做完的部分。

【上一轮证据】{最后一份 evidence 摘要，可能为空}
【上一轮交接】{handoff 摘要}
```

**证据驳回（校验失败时的注入消息）**：

```text
宿主复核了你提交的证据，未通过：

{failures 逐条，例如：
 - command 退出码 1：dotnet test --filter Login
 - file 不存在：src/Auth/LoginView.axaml}

这次不计为完成（累计校验失败 {k}/{maxVerificationFailures}）。请修正后重新提交 todo_complete，
或者 todo_block 说明为什么做不完。
```

### 8.5 上下文膨胀的处置

一个 TODO 可能跑很多回合，不做特殊处理，**复用既有机制**：

- `SessionRuntime` 的行预算（`MaxRows` / `MaxRowCharsTotal`）与压缩摘要已在内核里生效；
- 每项回合上限本身就是最硬的封顶（默认 6 回合）；
- 若真出现同一项聊了 20 回合，说明任务粒度不对——那是人的问题，UI 应提示「建议拆分这条 TODO」，而不是让 host 自创一套上下文管理。

---

## 9. 完成判定与证据校验（决策 1 的落地）

### 9.1 证据条目 `TodoEvidence`

```text
{ kind: file,     path, line?, expectChangedSinceStart=true, contains?, minBytes? }
{ kind: command,  command, expectExit=0, timeoutMs=300000, outputDigest? }
{ kind: grep,     pattern, paths[], expect=present|absent }
{ kind: note,     text }            // 不计分，供人读
```

### 9.2 校验器（宿主真的去做，不信任文本）

| 证据 | 校验动作 | 强度 |
|---|---|---|
| `file` | 文件存在、字节数 ≥ `minBytes`、`mtime > StartedAt`、可选 `contains` 字面量 | 中 |
| `command` | 在**任务工作目录**用 `TaskRunner.RunCommandAsync` 重新执行，比对退出码；超时即失败 | 强 |
| `grep` | 按 `paths` 递归扫描，判断模式存在 / 不存在 | 中 |
| `note` | 只记录，不参与判定 | 无 |

**命令重跑的安全边界**：只允许执行 TODO 原文 / Checks 里**已经声明过的命令**，或 agent 提交的命令在 UI 上高亮显示「宿主将重新执行」；默认 `allowHostRerunCommands = true`，可关掉（关掉后 command 证据降级为弱证据，需人确认）。

### 9.3 判定与失败处理

| 校验结果 | 处理 |
|---|---|
| 全部强/中证据通过 | 转 `Done`，写 `Evidence` 与 `Handoff`（agent 在 `todo_complete` 里一并给出） |
| 只有弱证据（note / 未校验成功但无害） | 转 `Done`，但标 `weakEvidence = true`，列表里显示黄色标记「待人工抽查」 |
| 有任一证据失败 | **不转 Done**。`VerificationFailures++`，落 `todo.evidence.rejected`，把失败明细作为新消息注入同一会话，允许重提 |
| `VerificationFailures >= maxVerificationFailures`（默认 2） | 转 `Blocked`，原因「证据连续校验失败」 |

### 9.4 `Checks` 优先于自由证据

人写 TODO 时如果给了 `Checks`（`command` / `fileContains` 两种），调度器**在 `todo_complete` 时无条件执行一遍**：

- 全部通过 → 即使 agent 没给 evidence 也算完成（机器可判定优先于人/模型自评）；
- 有失败 → 无论 agent 自报什么，都不算完成，并把失败项直接注入会话。

这条是本文最重要的反自欺设计：**能机器判定的就别让模型自评**。

### 9.5 一回合内多次调用 `todo_complete`

- 第一次通过即转 `Done` 并结束该会话的自动化归属；
- 通过后再调用返回 `already completed`，不产生副作用；
- 失败后可以立刻重提，不必等下一回合（计入 `VerificationFailures`）。

---

## 10. 失败、阻塞与恢复

### 10.1 三道停机闸

| 闸 | 触发条件 | 落到 |
|---|---|---|
| 回合上限 | `Attempts >= maxTurnsPerTodo`（默认 6） | `Blocked`，原因「超过回合上限」 |
| 连续无进展 | 连续 2 回合结束时 `git HEAD` 与 `git status` 指纹都没变，且没有新的文件证据 | `Blocked`，原因「连续两回合无进展」 |
| 证据连续失败 | `VerificationFailures >= 2` | `Blocked`，原因「证据连续校验失败」 |

`Blocked` **停止自动输入**，只在面板顶部出一条「需要你处理」，绝不自己重试第 4 遍。

**D3 不占队头**：`Blocked / Failed` 不阻塞后续项。`NextRunnable` 只在 `Pending` 里按 `Order` 再按 `CreatedAt` 取下一项；阻塞项沉到面板的「需你处理」分区，人点重试后才按 `Order` 重新入队。

### 10.2 脏工作区闸门

无 worktree 隔离，所以开工前必须看清地面：

- 认领前用 `AutomationService.CaptureGitSnapshotAsync` 取一次快照（`Head` / `Branch` / `ChangedFiles` / `Porcelain`）。
- `ChangedFiles > 0` 且 `allowDirtyStart = false`（默认）→ **拒绝认领**，转 `Blocked`，原因「工作区有未提交改动，请先提交或暂存」，并落 `autopilot.refused`。
- `allowDirtyStart = true` 时仍认领，但记 `DirtyAtStart = true`，完成时在 UI 上提示「本项开始前已有未提交改动，diff 可能混入他人工作」。
- 非 git 仓库：跳过该闸门（`Available=false`），只在 UI 提示「无 git，无法核对改动」。

### 10.3 崩溃恢复

启动时 `TodoStore.Load` 里执行一次迁移：

| 读到 | 改为 | 附带 |
|---|---|---|
| `Running` | `Paused` | 落 `todo.paused`（`actor=system`，reason=crash） |
| `Pending` 带残留 `SessionId` | 保留 `Pending`，但记一条 `sessions.json` 孤儿记录，UI 提示 | — |

下一次接管时，`Paused` 项走 **Recovery prompt**（`8.4），并优先尝试 `LoadSessionAsync` 接回原会话。

**绝不重放**：恢复提示里明确禁止重复已完成的外部动作；宿主不自动重发 kickoff。

### 10.4 撤销 / 查看改动的路径

不新做一套撤销。直接复用既有：

- 每个回合的 `TurnHistoryService` 快照（`CaptureBaselineAsync` / `EndTurnAsync`）本来就在记录；
- 面板的「本项改动」按钮 → `TurnHistory.GetChanges` / `DiffAsync` 展示；
- 「撤销本项改动」按钮 → 既有 `UndoFileAsync` / `RestoreAsync`，并先把 TODO 置 `Paused`，避免撤销时它还在写。

---

## 11. 工具面（MCP `chatacp-todo`）

### 11.1 为什么需要给 agent 工具

不给工具，agent 只能靠自然语言说「我完成了」，宿主无法结构化判定，也没法把队列状态告诉它（它是第几项、后面还有什么）。工具是这条流水线的协议层。

### 11.2 工具清单

| 工具 | 作用 | 关键参数 |
|---|---|---|
| `todo_list` | 看队友 / 看自己 | `status?`、`limit?`、`offset?` |
| `todo_get` | 读单项详情（含 `Acceptance` / `Checks` / `Handoff`） | `id` |
| `todo_note` | 追加进展 / 决策 / 发现的子问题（`origin=agent`） | `id`、`text`、`addAsTodo?` |
| `todo_complete` | 自报完成 | `id`、`summary`、`handoff?`、`evidence[]` |
| `todo_block` | 自报阻塞 | `id`、`reason`、`need`（需要人做什么） |
| `todo_append_check` | 建议把某条验收写成机器可核对项（需人确认后生效） | `id`、`check` |

**不做** `todo_add`（直接建 TODO）：让人保留创建权，避免 agent 自己灌队列；agent 只能 `todo_note(addAsTodo=true)` 提建议，UI 上以「建议」徽标出现，人点一下才入队。

### 11.3 权限矩阵

| 调用方 | list/get | note | complete | block | append_check | 读别人的 TODO |
|---|---|---|---|---|---|---|
| 自动驾驶会话（本项） | 是 | 是 | 是 | 是 | 是 | 否 |
| 自动驾驶会话（其它项） | 是 | 否 | 否 | 否 | 否 | 否 |
| 普通会话 | 是 | 否 | 否 | 否 | 否 | 否 |

按 `McpPolicy` 既有模式：caller 身份由 `McpBridge` 的 Bearer token 决定，写操作走 `AuditedAsync` 落审计；正文不入审计，只记 `todoId` 与动作。

### 11.4 2026-12-15 补记：默认上报通道改为宿主工具桥（纯 HTTP）

MCP 端点整体依赖 `Coax.AcpHost.exe` 承载 HTTP 监听；AOT 发布包漏掉宿主时 agent 侧注入全部握手失败。
现在 `todo_complete` / `todo_block` / `todo_note` 同时挂在宿主工具桥（进程内 loopback `POST /call`），
自动驾驶提示词默认走这条通道；`chatacp-todo` 的工具实现、注入与权限矩阵保持不变。
详见 `2026-12-15-todo-complete-http-default.md`。

---

## 12. 配置

写进 `agents.json` 的 `todoAutopilot` 块，用与 `OrchestratorPolicy.Read(SharedConfig)` 相同的读法（每次读都重读，改配置不要求重启），并夹取范围：

| 键 | 默认 | 范围 | 说明 |
|---|---|---|---|
| `enabled` | false | — | 总开关。默认关，避免升级后突然自己开工 |
| `idleMinutes` | 30 | 1–240 | 无用户操作多久后接管（决策 2 的 30 分钟） |
| `tickSeconds` | 10 | 5–300 | 调度检查间隔 |
| `maxTurnsPerTodo` | 6 | 1–20 | 单项回合上限 |
| `maxVerificationFailures` | 2 | 1–5 | 证据连续失败上限 |
| `maxTodosPerShift` | 20 | 1–200 | 一次接管最多连着做几项，防通宵失控 |
| `allowWhenLocked` | true | — | 锁屏是否算可接管 |
| `allowDirtyStart` | false | — | 工作区脏时是否仍开工 |
| `allowHostRerunCommands` | true | — | 是否允许宿主重跑 evidence 里的命令 |
| `sessionModel` | null | — | 自动会话用哪个模型；null = 跟随工作区默认 |
| `agentPreset` | null | — | 自动会话的 agent preset；null = 跟随默认 |
| `maxPendingItems` | 500 | 10–5000 | 队列上限，超出拒绝新增 |
| `maxDoneRetained` | 200 | 20–2000 | 已完成保留条数，超出迁入归档 |
| `maxBodyBytes` | 65536 | 8192–1048576 | 单条原文上限（D4）；超限截断并标 `bodyTruncated` |
| `quietHours` | null | — | 形如 `22:00-07:00`，此区间内不接管（可选） |

**配置与 TODO 数据分家**：配置是「用户偏好」，放用户级 `agents.json`；TODO 是「工作区状态」，放工作区 `.wci/todo/`。两者不要混写。

---

## 13. UI / 交互

### 13.1 TODO 面板（工作区级顶层页，与自动化页同级）

```text
┌ TODO · 工作区 web ────────────────────────────────────────────┐
│ 自动驾驶：等待接管 · 还有 21 分钟   [立即接管] [暂停] [设置]   │
│ 队列：3 待做 · 1 进行 · 12 完成 · 1 阻塞                       │
├───────────────────────────────────────────────────────────────┤
│ 需你处理 (1)                                                  │
│  ● #3 test_upload 不稳定     证据连续校验失败  [查看] [重试]   │
├───────────────────────────────────────────────────────────────┤
│ 进行中 (1)                                                    │
│  ● #2 给 /api/orders 加限流   回合 2/6 · 已 4 分钟   [会话][中断]│
├───────────────────────────────────────────────────────────────┤
│ 待做 (3)  ≡ 拖拽排序                                          │
│  ● #1 登录页 Safari 白屏       验收：有 checks                │
│  ● #4 补齐 README 部署章节                                    │
│  ● #5 升级 Avalonia 12.2                                      │
├───────────────────────────────────────────────────────────────┤
│ 已完成 (12)  [展开]                                           │
└───────────────────────────────────────────────────────────────┘
```

顶部状态条**一行说清四件事**：现在什么状态、为什么、还剩多久、下一个是谁。这就是注意力纪律的落点。

### 13.2 单项详情

- 原文 / 验收 / Checks（可编辑）
- 归属会话链接（点击跳到该页签）
- 回合时间线：每次起止、是否收到 evidence、被驳回原因
- 证据列表：通过 / 失败 / 未校验三态，命令类显示退出码与输出摘要
- Handoff 编辑框（人可改，给下一项用）
- 按钮：重试 / 取消 / 复制为新 TODO / 撤销本项改动 / 打开会话

### 13.3 通知纪律

只有下面四件事会触发 `IAttentionService` 的 toast 或任务栏闪烁：

1. `Blocked` / `Failed`（需要人）；
2. 一次接管结束（做了 N 项，X 完成 Y 阻塞）；
3. 配置或存储异常（脏工作区拒绝、文件损坏、租约冲突）；
4. 用户点「立即接管」但闸门不通过。

**普通进度不进通知、不进聊天流**，只在 TODO 面板里更新。这与文章「只在需要人时说话」一致，也避免自动驾驶把主聊天刷屏。

### 13.4 探针钩子

新增 `Coax.Spike todo` 场景，输出机器可读快照：

- `todo list`：队列摘要（id/status/order/attempts）
- `todo state`：调度器快照（phase/reason/idleSeconds/nextCheckAt）
- `todo probe-idle`：直接伪造 `UserActivityProbe` 的 idle 值，用于自动化测试
- `todo events`：最近 N 条事件

---

## 14. 与现有子系统的关系（避免重复造轮子）

| 子系统 | 定位 | 与 TODO 自动驾驶的关系 |
|---|---|---|
| `AutomationService`（cron） | 用户配置的定时任务，无状态、无互斥 | **不复用其语义**。可借鉴 Timer 写法；TODO 自动驾驶有自己的调度器 |
| `OrchestratorService` | 用户一次输入触发的计划编排 | 可被某个 TODO 内部调用（例如此项需要拆成子任务），但**不作为调度入口** |
| `ReviewLoopService` | 目标 / 复核回路 | 本文默认不用 reviewer 复核（决策 1）。若某 TODO 勾选 `needsReview`，可调它做二次判定，属可选项 |
| `WorkerPool` | 并行 worker | MVP 不用（`8.1）；Phase 2 并行时再接 |
| `TurnHistoryService` | 每回合影子 git 快照 | **直接复用**：查看 / 撤销本项改动 |
| `AgentTerminals` | agent 的终端可见性 | 自动会话里的命令本来就会进终端页，无需额外接线 |
| `MemoryStore` | 工作区记忆 | 不做特殊集成；TODO 的 Handoff 是更便宜的交接方式 |
| `IAttentionService` | 通知与任务栏 | 只在上文四种情况触发 |

**明确不做**：不新造第二个会话/回合抽象，不新造第二套工具桥，不新造终端。

---

## 15. 分阶段实施

### S0：本文（已完成）

设计定稿，无代码改动。

### S1：存储与面板（约 2 天）

**目标**：能当持久 TODO 面板用，不自动跑。

新增文件：

```text
desktop/Coax.Desktop/Services/Todo/TodoStatus.cs
desktop/Coax.Desktop/Services/Todo/TodoItem.cs          // 含 TodoCheck / TodoEvidence
desktop/Coax.Desktop/Services/Todo/TodoStore.cs         // 读写 / 锁 / 隔离 / 容量 / 事件
desktop/Coax.Desktop/Services/Todo/TodoPolicy.cs        // 读 agents.json + 夹取
desktop/Coax.Desktop/ViewModels/Todo/TodoPanelViewModel.cs
desktop/Coax.Desktop/ViewModels/Todo/TodoRowViewModel.cs
desktop/Coax.Desktop/Views/TodoPanel.axaml
desktop/Coax.Desktop.Tests/Todo/TodoStoreTests.cs
```

改动：

```text
WorkspaceRuntime.cs        + public TodoStore Todo
WorkspaceState.cs          + Todo 面板懒加载字段
AppServices.cs / 组合根    + TodoStore 注册（如走工厂）
```

**验收**：加 5 条 → 重启还在；并发写不丢；损坏文件被隔离且 UI 报错；超过 maxPending 拒绝新增。

### S2：闸门与调度器（约 3 天）

**目标**：`enabled=true` 时能真的自己跑起来，但证据校验先只支持 `file`。

新增文件：

```text
desktop/Coax.Desktop/Services/Todo/ITodoClock.cs
desktop/Coax.Desktop/Services/Todo/UserActivityProbe.cs     // GetLastInputInfo + Touch()
desktop/Coax.Desktop/Services/Todo/TodoAutopilot.cs         // tick / 闸门 / 会话 / 回合
desktop/Coax.Desktop.Tests/Todo/TodoAutopilotTests.cs       // 假时钟 + 假闸门
```

改动：

```text
WorkspaceRuntime.cs   + IsWorkspaceBusy(exceptLocalSessionId)
                      + public TodoAutopilot Autopilot（DisposeAsync 里停）
McpBridge.cs          + chatacp-todo 端点
McpToolSurface.cs     + todo_list / todo_get / todo_note / todo_complete / todo_block
TodoPolicy.cs         + allowHostRerunCommands 等
```

**验收**（全用假时钟与 mock agent，不碰真机）：

1. idle 不足 → `WaitingForIdle`，不建会话；
2. 空闲但别的会话在跑 → `WaitingForWorkspace`，不建会话；
3. 空闲且无人在跑 → 认领第 1 项、建 1 个会话、发 kickoff；
4. 回合结束未报完成 → 同会话发 continue，`Attempts` 加 1；
5. `Attempts` 到上限 → `Blocked`，不再发消息；
6. 报完成但证据无效（文件不存在）→ 不转 Done，注入驳回消息；
7. 报完成且证据有效 → `Done`，开始下一个新会话；
8. 用户中途回来（idle 归零）→ 当前项继续，但完成后不接下一项。

### S3：完整证据校验与恢复（约 2 天）

**目标**：把决策 1 做完整；崩溃能接上。

新增文件：

```text
desktop/Coax.Desktop/Services/Todo/TodoEvidenceVerifier.cs   // file / command / grep
desktop/Coax.Desktop.Tests/Todo/TodoEvidenceVerifierTests.cs
```

改动：

```text
TodoAutopilot.cs   + 无进展检测、脏工作区闸门、Recovery prompt、LoadSessionAsync 续接
TodoStore.cs       + 租约、启动迁移（Running 转 Paused）、归档
TodoPanelViewModel + 证据明细、`weakEvidence` 徽标、撤销本项
```

**验收**：

1. `Checks` 全通过但 agent 没给 evidence → 仍算完成；
2. `Checks` 失败但 agent 自称完成 → 不算完成，注入失败明细；
3. 杀掉进程再启动 → `Running` 变 `Paused`，下一次接管续跑，不重发 kickoff；
4. 脏工作区（有未提交改动）→ 拒绝认领并 `Blocked`；
5. 两个实例同时开 → 只有一个拿到租约，另一个 `FollowOtherInstance`。

### S4：打磨（约 1–2 天）

- `quietHours`、`maxTodosPerShift`、接管结束汇总通知；
- 拖拽排序、批量导入（粘贴 Markdown checkbox 列表）；
- Inspector / 诊断面板加 TODO 区块；
- 文档 `docs/design/done` 归档 + README 索引更新。

---

## 16. 风险与未验证项

| # | 风险 | 影响 | 处置 |
|---|---|---|---|
| R1 | `GetLastInputInfo` 在 RDP / 多会话 / 锁屏下语义不同 | 可能一直判定为无人，夜间抢跑；或一直判定有人，永不接管 | S2 先在真机上测三种场景并记录；探测失败退回「仅 COAX 内交互」 |
| R2 | P/Invoke 在 NativeAOT 下的可用性 | AOT 版自动驾驶直接失效 | S2 先发一版 AOT 最小探针；不过则改 `LibraryImport` 源生成 |
| R3 | 无 worktree：上一项的改动会影响下一项 | 后一项在污染的地面上开工 | 脏工作区闸门 + Handoff 明确说明已改了什么；UI 显示上项 diff 摘要 |
| R4 | agent 伪造 / 糊弄证据（文件存在但内容是错的） | 假完成 | `Checks` 优先；`file` 证据要求 `mtime > StartedAt` 且非空；弱证据打标 |
| R5 | 长任务跑过夜烧额度 | 费用 | `maxTurnsPerTodo` + `maxTodosPerShift` 双重封顶 |
| R6 | 用户看视频 30 分钟无键鼠 → 被判定无人 | 抢跑 | 文档与设置页写明；提供「暂不接管」按钮与 `quietHours` |
| R7 | 与手动会话并发的竞态（用户正好在自动驾驶开始时发消息） | 双写 | 认领与建会话都在闸门内一次完成；建会话后再查一次闸门，不通过则立刻 `Paused` |
| R8 | 事件文件无限增长 | 磁盘 | 4 MiB 轮转 + 保留 3 份 |
| R9 | 会话标题前缀被用户改掉 | 识别失败 | 以 `sessions.json` 映射为准，标题只作视觉提示 |
| R10 | 应用关闭后自动驾驶停止 | 与「持久」的落差 | 本文明确：MVP 只在应用运行时工作；常驻需求走总纲 Phase 4 的 headless host |

**未验证**：全部 N/A（本文尚无代码）。上面 R1 / R2 在 S2 前必须先验证，否则 S3 的设计（依赖 idle 判定）不成立。

---

## 17. 明确不做（本版范围外）

| 不做 | 原因 | 什么时候再做 |
|---|---|---|
| git worktree / 每 TODO 独立目录 | 决策 3 明确不做；串行即可避免写冲突 | 要并行时（Phase 2） |
| 多 TODO 并行 | 同上 | 同上 |
| Reviewer 复核门 | 决策 1 选了「自报 + 证据」 | 某类 TODO 可勾 `needsReview`，按需接 `ReviewLoopService` |
| 外部 Source（GitHub / 飞书） | 本版 Source 就是人的 TODO 列表 | 总纲 Phase 2 |
| Router / Mandate / Subscription | 人的 TODO 原文即授权，不需要语义准入 | 接外部 Source 时 |
| 向量记忆 / 长程检索 | Handoff + 会话历史已够 | 有真实失败案例再说 |
| 自动提交 / 自动 push / 自动 merge | 风险太高，不是本次目标 | 永久不做，或仅在明确规则 + 人审下 |
| 常驻进程（关了应用还跑） | 需要 headless host | 总纲 Phase 4 |
| 跨工作区全局队列 | 工作区语义不同，混在一起会乱 | 以后若有明确的「全局收件箱」需求 |

---

## 18. 已定的产品决策（2026-12-14 用户拍板：全部按推荐）

| # | 问题 | 决定 | 落到哪里 |
|---|---|---|---|
| D1 | 一项做完是否自动开下一个 | **自动继续**：本项到终态后立刻回到判定；只要队列还有 Pending、工作区空闲、idle 仍 >= 阈值，就在**新会话**里开下一项 | §7.2 第 10–13 步、§8.3 |
| D2 | 一次接管最多连做几项 | **20 项**（`maxTodosPerShift`，1–200 可调），到顶后进入「等待接管」并出一次汇总通知 | §12、§13.3 |
| D3 | 阻塞项是否占队头 | **不占队头**：`Blocked / Failed` 沉到「需你处理」分区，后续项照常继续；人点重试后按 `Order` 重新入队 | §10.1、§13.1 |
| D4 | TODO 原文长度上限 | **默认 64 KiB，可配到 1 MiB**；超限截断并标 `bodyTruncated`，UI 提示「建议改为链接或附件」 | §4.5、§12 |
| D5 | 夜间是否限制工具并发 | **不加额外限制**，沿用 agent 自身配置；防止失控只靠 `maxTurnsPerTodo` 与 `maxTodosPerShift` 两道封顶 | §12 |

**这五条不再作为开放问题**。若后续要改，按新决策覆盖本表并更新 §21 变更记录，不静默改行为。

---

## 19. 验收口径（整体）

**MVP 通过条件**（S1+S2+S3 全绿）：

1. 队列跨重启存活，损坏可隔离，双实例只有一个在调度；
2. `enabled=false` 时零自动行为；
3. 空闲闸门覆盖 6 个口径（会话 / worker / 细调 / workflow / 编排 / 复核）；
4. 30 分钟无人接管、人回来后收尾不开新活，两个方向都有断言；
5. 同一 TODO 续跑同会话、换 TODO 换会话，有断言；
6. 证据校验失败会驳回、不计完成；`Checks` 优先于自报；
7. 三道停机闸各自能触发；
8. 崩溃重启后 `Running` 变 `Paused`，续跑不重放已完成动作。
9. `Blocked` 项不阻塞后续：构造「第 1 项阻塞、第 2 项可做」，断言第 2 项仍被认领（D3）；
10. 连续消费：队列 3 项 + 持续 idle，断言依次起了 3 个**不同**会话，且第 4 次不再启动（队列空 / D1+D2）；

**明确不把下面当验收证据**：快档探针、只有 mock 的截图、单次手工试跑。真机验证需要：真 Grok 会话 + 真实 git 工作区 + 实际操作键鼠制造 idle。

---

## 20. 开工前置（按 agent.md）

实现前必须确认：

1. 改完是否自动编译检查？（推荐：是，`build.ps1 -Dev -Fast`）
2. 是否自动跑测试？（推荐：是，只跑受影响工程）
3. 是否允许新增/修改测试？（推荐：是，新增必须带单测）

三项确认后才进入 S1。

---

## 21. 变更记录

| 日期 | 变更 |
|---|---|
| 2026-12-14 | 首版。决策：自报 + 证据校验；已开始的跑完、30 分钟无人接管；不做 worktree |
| 2026-12-14 | 产品决策 D1–D5 全部定稿（自动继续 / 每次接管 20 项 / 阻塞不占队头 / 原文 64 KiB–1 MiB / 不限制工具并发），§18 由「待定」改为「已定」 |
| 2026-12-14 | acrew（designer+reviewer）只读复核后追加 §22：按当前仓库事实修订集成契约，并记录落地偏差；实施按 §22 执行 |

---

## 22. 实现契约修订（acrew 复核，2026-12-14）

> 复核方式：designer+reviewer 只读核对仓库代码（20 余个文件、grep 30 余次），本节把每条修订落到「可直接实现」的形态。
> 与 §3–§15 冲突时以本节为准；§19 验收按本节补足后的清单执行。

### 22.1 MCP 调用方与权限（修订 §11.3）

- **不加第三种 token**。自动驾驶会话与普通会话同为 `primary` 身份（`McpBridge` 只有主 / worker 两种 token，见 `Services/McpBridge.cs` 的 `CallerOf`）。权限矩阵落成：
  - `primary`：`todo_list` / `todo_get` 只读；`todo_note` / `todo_complete` / `todo_block` / `todo_append_check` 仅当 `id` **等于当前进行中的 TODO** 时生效，否则返回 `TODO_NOT_ACTIVE`。普通 primary 会话理论上也能对自己正在跑的项上报，这是单 token 模型的已知代价，由「必须是当前项」+ 证据复核兜底。
  - `worker`：仅 `todo_list` / `todo_get`（`chatacp-todo` 只下发给 primary；若 worker 显式调用，`McpPolicy` 按写工具拒绝）。
- `McpPolicy.RequiresWrite` 为 `chatacp-todo` 加显式分支：`todo_list` / `todo_get` 为读，其余为写。

### 22.2 第 5 个 MCP 端点（修订 §11 / §15）

逐处改动（全部落地）：

| 位置 | 改动 |
|---|---|
| `Services/McpBridge.cs` 构造函数 | 第 5 个委托 `_todo` + `TodoAsync` 入口 |
| `Endpoints` | 追加 `"/mcp/todo"` |
| `BuildMcpServers` 名字映射 | `0 chatacp-tools / 1 chatacp-context / 2 chatacp-wci / 3 chatacp-workers / 4 chatacp-todo` |
| `HandleRequestAsync` handler / serverName | 追加第 5 项 |
| `ToolDefinitions` | 新增 `"chatacp-todo"` 分支；`chatacp-workers` 显式 case，未知服务器名返回空清单 |
| `McpToolSurface` | 新增 `TodoAsync` + `TodoCoreAsync` 与 `ToolEnabled` 分支 |
| `FilterServers` / `WantedServers` | primary 追加 `chatacp-todo`（受 `injectMcpToPrimary` 控制）；worker 不下发 |
| `WorkspaceRuntime` | `new McpBridge(..., Surface.TodoAsync, ...)` |
| `AppServices` | 工厂注册不变（工具面仍是同一个 `McpToolSurface`，加依赖注入字段） |
| 测试 | `McpSurfaceParityTests` 增补第 5 端点 |

### 22.3 会话与回合（修订 §2.3 / §7.2 / §8）

- **全部回合走 `SessionController.SendHostAsync(label, text, hideOutput:false, ct, promptVisible:true)`**：kickoff 是宿主回合（不占用户回合号、不触发 auto-continue），但提示词经 `OnSendBegin` 落一条与手动发送同形的可见用户行（2026-12-17 修订；原先只加 `SystemRow(label)`，提示词不进会话流）；被驳回的完成也用同一入口注入。
- **必须在 UI 线程发起**：`SessionController.CreateAsync`（静态）与 `SendHostAsync` 的注释都要求 UI 线程。调度器在后台线程，**发起方向同样封送**：`ITodoAutopilotHost.CreateSessionAsync` / `SendTurnAsync` 由窗口侧经 `IUiDispatcher.InvokeAsync` / `Post` 完成，调度器只 await 结果。
- **`PRIMARY_BUSY`**：`SendHostAsync` 遇自身会话忙时直接返回 `PRIMARY_BUSY`（不入队）。调度器把这一回合当作「让位」处理：置 `WaitingForWorkspace(自身会话忙)`，不追加失败、不触发停机闸。
- **自己是否在跑**：调度器用 `SessionRuntime.Busy` 直读（不依赖不存在的 `TurnEnded` 事件）；「上一回合已结束」= 本次 `await SendTurnAsync` 已返回。
- **会话上限**：`CreateAsync` 会为腾位置按 `LastUsedAt` 回收任意驻留空闲会话。自动驾驶不得替用户回收：host 在创建前检查 `LiveAgentCount() >= sessions.maxSessions`，满额直接返回失败，调度器置 `WaitingForWorkspace(进程额度已满)` 并退避 1 分钟，**不触发回收**。
- **回合计数**：`TodoItem.Attempts` 在**每个回合开始前** +1（认领本身不计数）；`Attempts >= maxTurnsPerTodo` 后不再发新回合并转 `Blocked`。

### 22.4 六个忙口径（修订 §6.1）

| # | 口径 | 代码事实 | 判定 |
|---|---|---|---|
| 1 | 会话回合 | `WorkspaceState.Sessions` + `SessionRuntime.Busy` | `Busy` 且不是自己的会话 |
| 2 | worker 回合 | `WorkerPool.List()` → `WorkerListItem.Busy` | 任一 `Busy` |
| 3 | worker 细调等待 | `WorkerPool.AnyWorkflowWait()`（本轮新增只读查询） | true 即忙 |
| 4 | workflow | `WorkflowRunner.AnyRunning()`（本轮新增：`WorkflowEventSink` 中 `RunStatus == "running"`） | `paused` 是等用户/恢复，不算写盘 |
| 5 | 编排 | `WorkspaceState.Orchestrator?.Active == true` **或** `OrchestratorPlanning != null`（规划期服务尚未建） | true 即忙 |
| 6 | 复核回路 | `ReviewLoopService.Active` 且 `Snapshot().Phase is Capturing or Waiting`；`Armed` 只是等下一回合交付，不算写盘 | 见左 |

- 会话集合由 UI 线程增删：窗口侧实现 `WorkspaceBusy` 时经 `IUiDispatcher.InvokeAsync` 取快照，避免后台枚举 `List` 的竞态。
- 不订阅 `TurnEnded` / `WorkerRemoved`（仓库不存在这两个事件）；调度器按 `tickSeconds` 轮询，`SendTurnAsync` 本身 await 到回合结束。

### 22.5 配置与模型（修订 §12）

- `agentPreset`：按 `AgentPreset.Id` 从 `AgentCatalog.Parse(SharedConfig.Agents.Root, out _)` 取；给 `SessionController.CreateAsync` 增可选 `AgentPreset? agentPreset` 参数（不改 `workspace.SelectedAgent`，不污染页头）。
- `sessionModel`：会话就绪后调 `GrokSession.SetModelAsync(modelId)`（与 `ComposerViewModel.ApplyModelAsync` 同一路径），不做启动参数改写。

### 22.6 脏工作区（修订 §7.2 第 12 步 / §10.2）

- 工作区脏且 `allowDirtyStart=false`：**不改任何 TODO 状态**，只落 `autopilot.refused` 事件，阶段置 `WaitingForWorkspace(工作区有未提交改动)`，下一拍重试。
- `Blocked` 只来自：agent 自报阻塞、证据连续失败、回合上限、连续无进展、连续 5 次会话启动失败（§23.6）。
- `allowDirtyStart=true` 时照常认领，`DirtyAtStart=true`，kickoff prompt 提示 diff 可能混入他人改动。

### 22.7 字段与 JSON（修订 §3.1 / §4.2）

- `TodoItem` 增 `WeakEvidence`（bool，弱证据完成）与 `NeedsReview`（bool?，预留；本轮 reviewer 门不启用，按决策 1）。
- `queue.json` 是权威快照；`sessions.json` 只是 `TodoItem.SessionId` 的冗余恢复索引，二者不一致时以 queue.json 为准、sessions.json 用于崩溃后找不到 LocalId 时 `session/load`。
- `actor` 取 `user` / `autopilot` / `agent` / `system`；`todo.paused` 的 `data` 写 `reason=crash|yield|manual|interrupt|session-failed`。
- `Paused` 统一表示「可恢复」；人工暂停 / 中断额外置 autopilot 级 `_pausedByUser`，需要人点「继续」才会再调度（崩溃恢复的 Paused 自动恢复）。UI 用阶段而非条目状态区分两种语义。

### 22.8 页面形态与文件（修订 §13 / §15）

- 采用**工作区级顶层页**（覆盖会话栏 + 右栏，左栏保留），结构对齐 `AutomationPage`：`ContentControl` + `IsVisible` 开关 + `DataTemplate`，但内容按当前工作区绑定。
- 文件：`ViewModels/Todo/TodoPageViewModel.cs`、`ViewModels/Todo/TodoRowViewModel.cs`、`Views/TodoPageView.axaml`；`ViewLocator` 登记。

#### 22.8.1 与自动化任务页共用外壳（2026-12-15）

- 新增 `Themes/PagePanels.axaml`：`pageTitle` / `pageSub` / `meta` / `sectionHeader` / `itemTitle` / `itemDesc` /
  `listCard` / `itemIcon` / `tool` / `statusPill` / `statusChip` / `field` / `fieldLabel` / `pageDrawer` /
  `drawerFooter` 等类只维护一份，`AutomationPageView` 与 `TodoPageView` 通过 `UserControl.Styles` 的
  `StyleInclude` 共用。
- TODO 页几何对齐自动化任务：页头 `28,22,28,0`，列表 `28,16,28,0` + 右侧抽屉 16 间距；卡片 `Padding 14,11`、
  `Margin 0,0,0,8`、30×30 图标槽、标题行右侧状态胶囊与短 id；抽屉统一 380 宽、`CoaxPanelAlt` 底、顶部标题 +
  关闭按钮、底部分隔线与「取消 / 保存」；空态加入主操作按钮；状态文案移到列表底部。
- 真实宿主截图（隐藏桌面，1440×900）：TODO 页头、四类卡片、新建抽屉均与自动化任务页同壳；见本轮会话截图。
- `TodoPageViewModel` 实现 `IPaneFreezable`，并同步 `WorkspaceState` 的五处硬编码集合（`ConstructedPanelCount` / `ConstructedPanels` / `SetPanelsFrozen` / `FreezeStates` / `ReleaseHeavyPanels`）。

### 22.9 生命周期（修订 §7.1）

- `TodoStore` 挂在 `WorkspaceState`（懒加载，无会话也能当持久面板用）。
- `TodoAutopilot` 挂在 `WorkspaceRuntime`（需要 worker / workflow / 编排 / 复核与会话宿主）。`WorkspaceRuntime` 惰性构造：打开 TODO 页、起 agent、发服务请求时都会建；`enabled=true` 但工作区从未建运行时则不调度（文档与 UI 都写明）。
- 收尾顺序：`WorkspaceRuntime.DisposeAsync` 先取消调度器在途回合、释放租约，再停其它服务；会话被窗口侧停止时，在途回合按取消结算，条目转 `Paused`（`reason=interrupt`）。

### 22.10 持久化细节（建议项 C1–C4 落地）

- `AtomicFile.Acquire(path, timeout)` 是阻塞轮询、锁文件 `path + ".lock"` 不删除；**同一线程禁止嵌套 Acquire 同一路径**，`Mutate` 内不再取锁，UI 线程不取锁。调度器写盘都在后台线程。
- 隔离失败（`TryQuarantine` 返回 null）：进程内标记 `LoadError`，停止一切写入并在面板报错。
- 事件轮转：`events.jsonl` ≥ 4 MiB 时滚到 `events.1..3.jsonl`，保留 3 份；这是本轮新实现（仓库此前没有 jsonl 轮转）。
- 目录理由更正：`.wci/todo/` 与 `.wci/host/` 同级；`.wci/` 已在 `.gitignore`，因此队列文件不会进入脏工作区闸门。

### 22.11 诊断与证据（建议项 C5–C13 落地）

- P/Invoke：仓库全部用 `[DllImport]`，AOT 目标下已有大量先例；`GetLastInputInfo` / `OpenInputDesktop` 为**新引入**，AOT 行为标「待真机验证」；锁屏判定失败一律按「未锁定」处理。
- 命令重跑：`TaskRunner.RunCommandAsync(command, new TaskRunOptions(TimeoutMs: 300_000), cwd, ct)`，以 `ExitCode == expect && Ok` 判定；工作目录 = 工作区根。
- Git 指纹：用 `AutomationService.CaptureGitSnapshotAsync(ct)` 的 `Head + Porcelain`；无进展检测连续 2 回合。
- 通知：`AttentionService.Raise` 的 `Source = "todo:" + todoId`，`Kind` 复用 `Error`（需人处理）与 `Done`（结果）；同一来源只保留最新一条。
- 测试：`desktop/Coax.Desktop.Tests/Todo/`（xunit 平铺工程，SDK 默认 glob）；`ViewModels/Todo/*.cs` 仍受「禁止 Avalonia / Window 字面量」门禁，`Services/Todo/**` 不受。
- 验收探针：`probe.ps1` 不加场景（Spike / 探针默认不跑）；改为 `MainWindowViewModel.TodoProbe` 内部入口 + 单测覆盖 §19 的 10 条。`Coax.Spike` 不新增场景。

### 22.12 落地偏差登记（实施时按此核对）

| 项 | 决策 |
|---|---|
| kickoff 形态 | 宿主回合（`SendHostAsync` + `promptVisible:true`）：保留 `[TODO] … 回合 n/m` 来源行，提示词经 `OnSendBegin` 落成可见用户行（2026-12-17 修订） |
| `todo_append_check` | 直接生效（只能让完成更难，fail-closed），不设人工确认中间态 |
| `needsReview` | 字段预留，本轮不接 `ReviewLoopService` |
| 拖拽排序 / 批量导入 | 本轮实现「顺序字段 + 面板上/下移 + Markdown checkbox 粘贴导入」；不做自由拖拽 |
| `Coax.Spike todo` | 不新增；改用桌面内部探针与单测 |
| 常驻进程 | 不在本轮（应用关闭即停，UI 明示） |


---

## 23. 验收记录（2026-12-14 首版落地）

### 23.1 落地文件

| 层 | 文件 |
|---|---|
| 服务 | `Services/Todo/TodoModels.cs`、`TodoPolicy.cs`、`TodoStore.cs`、`TodoEvidenceVerifier.cs`、`TodoAutopilot.cs`、`UserActivityProbe.cs` |
| 窗口接线 | `ViewModels/MainWindowViewModel.Todo.cs`（`TodoWorkspaceHost` + 六个忙口径 + 宿主回合封送）、`WorkspaceRuntime.cs`（`Todo` / `Autopilot` 生命周期）、`WorkspaceState.cs`（懒加载 store / 页面） |
| 工具面 | `McpBridge.cs` 第 5 端点 `chatacp-todo`、`McpToolSurface.TodoAsync`、`McpPolicy` 读写分支、`McpSurfaceParityTests` |
| UI | `ViewModels/Todo/TodoPageViewModel.cs`、`TodoRowViewModel.cs`、`Views/TodoPageView.axaml`、`ViewLocator`、左栏 rail + 入口行 |
| 测试 | `Coax.Desktop.Tests/Todo/TodoStoreTests.cs`、`TodoAutopilotTests.cs`、`TodoEvidenceVerifierTests.cs` |

### 23.2 门禁结果

| 项 | 结果 |
|---|---|
| 编译 | `pwsh -File build.ps1 -Dev -Fast -NoKill -OutDir artifacts/preflight/bin` → 0 warning / 0 error |
| 单测 | `dotnet test desktop/Coax.Desktop.Tests` → 341 passed / 0 failed |
| 视觉 | mock 真实宿主（`run.ps1 --mock --shot`）种三条不同状态的 TODO 后打开顶层页：截图见本轮 `artifacts/probe/todo3/todo-page.png`，可读快照 `todo-page.probe.txt`（pageOpen=true、1 需你处理 / 2 待做、行数与状态一致）；临时探针代码已在提交前移除 |
| acrew 复核 | 第一轮：designer+reviewer 只读核对仓库后追加 §22，按 §22 全部落地；第二轮实现复核 FAIL（P0 1 / P1 6），整改见 §23.5；第二轮复审 FAIL（P0 0 / P1 1），整改见 §23.6 |

### 23.3 顺带修复

- `TaskRunner.ExecuteAsync`：`StandardInputEncoding` 只在 stdin 被重定向时可设置，原实现无条件赋值导致所有不带 input 的命令 `Process.Start` 直接抛异常。已加条件赋值（TODO 的命令类证据与 Checks 依赖这条链路）。

### 23.4 未验证 / 风险

- `GetLastInputInfo` / `OpenInputDesktop` 在 NativeAOT 与 RDP / 锁屏下的行为未在真机验证（代码路径已按 P/Invoke + 失败退回应用内交互处理）。
- 真 Grok 会话的端到端回合（真实 agent 调 `todo_complete`）未跑：单测使用假宿主覆盖判定链路，mock agent 不产生工具调用。
- 真机键鼠制造 30 分钟 idle 的场景未实测；阈值逻辑由注入时钟单测覆盖。
- 页面在 1440×900 mock 下目视通过；窄窗 / 主题切换未逐一截图。

### 23.5 第二轮复核整改（acrew designer+reviewer，2026-12-14）

复核结论：FAIL（P0 1 / P1 6）。已逐项修复；整改后 `build.ps1 -Dev -Fast` 0 warning / 0 error，340 单测全绿。

| 编号 | 问题 | 整改 |
|---|---|---|
| P0-1 | `TodoPageViewModel` 把调度线程的 `Changed` 直接接到 UI 刷新，跨线程写绑定属性 | 事件只置脏标记并 `_ui.Post(FlushDirty)`；500 ms UI 计时器合并刷新；订阅实例记字段，`ClosePage` / 冻结时按同一实例退订 |
| P1-1 | 后台工作区的 TODO 宿主用「当前」工作区会话表查会话 | `OwnerSendTodoTurnAsync` / `OwnerCancelTodoTurnAsync` / `OwnerSetTodoModelAsync` 增加 `WorkspaceState` 形参，宿主传自己的 `_state` |
| P1-2 | 非 git 工作区指纹只扫 `.wci/todo`，调度器自己的写盘被当成进展，第三道停机闸恒不触发 | 指纹改为工作区最新 mtime，跳过 `.wci` / `.git` / `bin` / `obj` / `node_modules` / `.vs` / `artifacts`，上限 2 万条目；新增 `Turn_Without_Progress_Blocks_After_Two_Rounds_Without_Git` |
| P1-3 | `BeginTurn` / `NoteVerificationFailure` 写盘失败被当成成功 | `BeginTurn == 0` 不发回合、退避并让位；证据计数落盘失败返回 `TODO_WRITE_FAILED`；`NoteTurnEnded` / `BindSession` 失败写日志 |
| P1-4 | 打开 TODO 页不建运行时，文案与实现相反 | `OpenTodoPage` 按需 `BuildRuntime(_state)`；`WorkspaceRuntime` 始终创建调度器，仅 `enabled=true` 时自动 `Start`（设置里开启后立即可用） |
| P1-5 | 额度满把条目 `Pause` 成 `system` 状态并弹注意力 | 只置 `WaitingForWorkspace` + 1 分钟退避，不改条目状态；新增 `Quota_Full_Yield_Does_Not_Pause_Or_Notify` |
| P1-6 | 队列不跟随自动驾驶 / MCP 变化 | 调度器 `Changed`（含 `todo_note` 新增的 `Raise()`）驱动脏标记，UI 计时器合并整表刷新 |
| 覆盖补强 | §19 第 2、7（第三道闸）无断言 | 新增 `Disabled_Autopilot_Does_Not_Touch_The_Queue`、`Quota_Full_Yield_Does_Not_Pause_Or_Notify`、`Turn_Without_Progress_Blocks_After_Two_Rounds_Without_Git`、`Repeated_Session_Start_Failures_Block_The_Item`；§19 第 3 条（六个忙口径）与第 4 条（人回来后不认领新项）仍无逐项断言 |

未处理（保留 P2 建议）：损坏隔离在 UI 线程取锁、事件尾读全量文件、`regex:` 无超时、`todo.paused` data 自由文本、「宿主将重新执行」UI 标记。

### 23.6 第二轮复审整改（acrew designer+reviewer，2026-12-14）

复审结论：FAIL（P0 0 / P1 1），其余为 P2 建议。已整改；build 0 warning / 0 error，341 单测全绿。

| 编号 | 问题 | 整改 |
|---|---|---|
| P1-1 | 额度满 / 建会话失败后条目保持 `Running` 且 `ContinueRunningAsync` 不认退避：每拍重试、队头被永久堵住、无升级路径 | `ContinueRunningAsync` 先查 `InBackoff`；连续 5 次启动失败把条目转 `Blocked`（原因写明次数与原始错误）、通知一次并清活动项；新增 `Repeated_Session_Start_Failures_Block_The_Item` |
| P2-1 | 非 git 指纹遍历到 2 万条目截断后仍当「未变」，会误判 `Blocked`；`Stop` 文案写死「git」 | 截断 / 读盘失败返回 `null`，`ProgressedAsync` 按未知 fail-open；停机文案改为「工作区指纹未变」 |
| P2-2 | 每次 `Changed` 都在 UI 线程做整表读盘解析 | 整表刷新节流到 ≥1 s，500 ms 计时器兜底；`Open()` 立即刷一次 |
| P2-3 | `OpenTodoPage` 建运行时后两处注释仍写「首个 agent / 终端」 | 同步 `WorkspaceRuntime` 与 `BuildRuntime` 注释（含 TODO 页与 §22.9） |
| P2-4 | `enabled=false` 时 `LoopAsync` 仍先 `LoadAndMigrate` 写盘 | 迁移挪到 `settings.Enabled` 之后，关闭状态零写盘 |
| P2-5 | §23.5 覆盖声明与实际不符 | 更正为 disabled / 额度满 / 连续启动失败 / 非 git 无进展；六个忙口径与第 4 条明确标为未覆盖 |

复审结论：PASS（P0 0 / P1 0）。PASS 后顺手处理三条 P2：`BlockAfterSessionFailures` 先复核条目状态并检查 `Block` 返回值（避免覆盖用户取消 / agent 阻塞）；升级时一并清 `_noProgressStreak` / `_pendingRejection`；删除只写字段 `_progressFingerprint` 及其每回合白跑的一次全工作区指纹遍历。§22.6 的 `Blocked` 来源同步补上「连续 5 次会话启动失败」。收尾提交 `c6d6386` 的 delta 复审同样 PASS；唯一残留是两条 bail-out 分支沿用调用方通用文案，状态条最多 10 s 后自动纠正（纯显示层）。
