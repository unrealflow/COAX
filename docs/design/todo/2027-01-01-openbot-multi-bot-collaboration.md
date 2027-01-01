# OpenBot 多 bot 协作机制对比 Cursor 与 COAX 主从工作区 TODO（2027-01-01）

> 状态：**调研与对比 TODO（未实施）**。只读分析临时浅克隆的 OpenBot 源码与文档、既有 Cursor 产物对比记录及 COAX 当前 `dev1` 源码/设计基线；未修改 OpenBot 或 COAX 源码，未运行构建或探针，仅提交本文档。
> 任务来源（用户原话）：「额外分析 OpenBot（github.com/openbot-hub/openbot）的多 bot 协作机制，并与既有 Cursor 对比分析、COAX Master-Worker 基线对照，提炼 COAX 可借鉴/可改进项。建议浅克隆到系统临时目录只读取证（记录 commit SHA；不提交克隆产物）。重点：共享频道与任务所有权、显式委派、共享历史、多 bot 间消息/回复/反应/文件、FIFO 队列与暂停/恢复/取消/重启持久化、Stop/Resume/Reassign/Archive/Restore 等控制、会话/工作区隔离、通知/上下文/权限。交付：docs/design/todo/2027-01-01-openbot-multi-bot-collaboration.md（中文，结论先行，证据注明 OpenBot 仓库路径与位置，区分 CONFIRMED / INFERRED / UNKNOWN，并给出对 COAX MW 的优先级建议）。」
> 关联文档：`docs/design/todo/2027-01-01-cursor-multi-agent-vs-coax-master-worker.md`（Cursor 对比）、`docs/design/todo/2027-01-01-coax-master-worker-baseline.md`（COAX 基线）、`docs/design/done/2027-01-01-git-worktree-task-routing-todo.md`。

## 0. 合同（5 行）

- **目标**：核对 OpenBot 多 bot 协作的真实代码结构，抽取可迁移到 COAX Master-Worker（MW）的机制，给出按价值/成本排序的优先级建议。
- **非目标**：不安装或运行 OpenBot，不做 UI/端到端运行验证，不修改任何源码，不提交克隆产物。
- **验收证据**：每条机制结论带 OpenBot 仓库相对路径与位置（行号/方法）；结论标注 `CONFIRMED` / `INFERRED` / `UNKNOWN`；与 Cursor 分析、COAX 基线逐维对照。
- **允许放宽项**：静态读码可证明结构与分支存在，运行时实际效果标注为推断/未验证；针对通用 FIFO 队列的 pause 语义按实际找到的代码分层说明。
- **时间盒**：一次浅克隆与只读取证，文档完成后删除临时克隆并只提交文档。

## 1. 结论先行

1. **OpenBot 的多 bot 协作核心是「共享频道 + 显式任务实体」**：频道（Channel）是共享聊天/任务空间，每个 Agent 有独立工作区与自己的会话，频道内按 Agent 对建立独立执行线程与上下文游标；任务 `ChannelTask` 带 `rootTaskId/parentTaskId/ownerAgentId/state/revision/assignmentCount/dependencies/resources/expectedResult` 等字段，频道与任务状态由 SQLite 投影/事件日志（`ChannelStore`）持久化。`CONFIRMED`（源码/契约/迁移）；运行时 UI 表现 `UNKNOWN`。
2. **OpenBot 的显式委派与消息来源隔离比 COAX 更细**：`channel_assign`（派生带依赖的子任务，调用方保持父任务所有权）、`channel_transfer`（移交整个任务所有权）、`channel_reply`（对另一成员消息发起受限回复任务）、`channel_result` 与 `channel_cancel`，配合 `send_to_channel`/`send_message` 跨 bot 消息；Agent 发来的任务/回复文本会显式标注「不是用户消息」，工具入口按「人发起的任务」/频道角色门控，回复任务不能继续委派或改频道。`CONFIRMED`（源码）；防注入的运行时效果 `INFERRED`。
3. **OpenBot 的共享历史与上下文投递是可借用的工程范式**：共享频道有 canonical transcript、按版本生成的摘要、每 Agent 的 `through_sequence` 上下文游标与 `channel_history` 分页；每轮上下文包有明确预算（120,000 字符、transcript 25%、摘要/近期触发、24,000 字符分页、2,000 字符重复任务指令），并支持 `historyScope` 在模型看到文本前过滤，与无关会话默认不自动混入。`CONFIRMED`（源码/文档）。
4. **OpenBot 的 FIFO/持久化与任务控制清晰，但通用队列的 pause 需谨慎表述**：消息投递有 `projection_mailbox_messages/projection_deliveries/projection_queue_state` 持久表，FIFO 由 `queueOrder → createdAt → id` 决定，`MailboxStore` 重启从数据库加载并支持 `restoreQueued`/中断恢复，`QueueControls` 有取消、编辑、重排、steer；但「通用队列 pause/resume」只在状态/DB 中存在 `paused` 字段，未找到活跃的队列级 pause/resume 控制 API，`UNKNOWN`。**频道任务层**的 Stop（→ paused）/Continue（resume → queued）/Reassign/Cancel/Archive/Restore 分支明确，`CONFIRMED`。
5. **OpenBot 的隔离与权限模型是「每 Agent 基础隔离 + 频道上下文附加」**：每 Agent 保留自己的 session/conversation/workspace（README）；频道使用独立执行线程与 `channelLane`，Agent 每频道一次只跑一轮、跨频道可并行但受 `channelTurnLimit = max(1, agentTaskLimit - runningTasks)`（默认 `agentTaskLimit=4`）限制；频道文件夹通过 `withThreadFolders/effectiveAgentFolders` 只附加给该频道线程，另有可选 isolated channel memory；但文档也明确某些 provider 进程级写根可能跨线程写入频道文件夹（已记录的产品级边界），且 Agent 默认 Full access 权限由设置选择 Workspace only/Ask first。`CONFIRMED`（源码/文档与 caveat）；实际 OS 沙箱效果 `INFERRED`/`UNKNOWN`。
6. **通知/状态标记/提醒值得借鉴**：频道回复通知要等 `openTasks=0` 后按频道聚合并只通知一次；意外停止/失败带 `unexpectedStop`/`failure` 的 revision 与时间戳，后续 Stop/Continue/Reassign/Cancel 提升 revision 清除标记；`channel-notifications.ts` 按订阅级别/静音过滤；未决请求有 15 分钟与 4 小时提醒、桌面/手机/网页在场判定、脱敏与预览。`CONFIRMED`（源码/文档）；跨端推送与 iOS/Android 行为仅文档，`UNKNOWN`。
7. **对 COAX MW 的优先级建议（价值/成本排序）**：先补「任务实体 + revision/结果证据」与「来源可信标记 + Worker 最小权限/路径边界」（高价值、低到中成本），再做「Stop/Resume/Reassign/Archive/Restore 控制面」（高/中）、「持久化 FIFO 任务队列 + 并发/资源锁」（高/中高），随后是「共享任务历史/有界上下文包」（高/中）；通知聚合/提醒、子任务/依赖与防循环预算、轻量文件/回复/反应能力按中高价值排后；频道线程/多端协作类不建议现在照搬。`INFERRED`（建议排序）。
8. **与 Cursor 对比的定位**：Cursor 侧重会话内 subagent + Projects/Team 协作层 + 本地/worktree/cloud 环境；OpenBot 侧重本地多 Agent 共享聊天室/任务看板 + 显式工作转移 + 持久队列/恢复 + 端侧通知；COAX MW 是宿主层固定 Master/Worker 两角色 + 空目录槽位 + 宿主注入 + 持久化通知收件箱。COAX 应按自身定位吸收 OpenBot 的**任务与控制不变量**，保留已有的通知 pending/ack、独立 `wait.cursor`、`worker_wait` 立即返回与可见注入优势。`INFERRED`。

## 2. 取证口径与 OpenBot 仓库基线

- 仓库：`https://github.com/openbot-hub/openbot`，浅克隆到系统临时目录只读分析；commit **`042aaf61ea143cf5bb8299d813d549e659956258`**（`2027-01-01 12:57:15 +0100`，提交说明 `build(nix): install OpenBot 0.99.0 (#47077)`）。
- 克隆产物未入库，提交前删除；以下路径均相对 OpenBot 仓库根目录。
- 方法：直接读 README、架构文档、TypeScript 契约/后端源码与 SQLite 迁移；不安装、不启动 OpenBot，不访问其账号/云端/移动端；未运行 OpenBot 的测试。
- 证据标签：
  - `CONFIRMED`：本轮直接读到的仓库源码、SQLite schema、契约类型、文档原文或 COAX 基线原文（说明结构/分支/文档规则存在）。
  - `INFERRED`：由代码路径/契约推导出的运行时行为或对 COAX 的价值判断（未运行验证）。
  - `UNKNOWN`：未追踪到实现、运行时未验证、依赖外部端/服务端/UI，或本轮检索未发现活跃写入路径的行为。
- 关键入口文档：`README.md:36-53` 宣称每 Agent 独立 session/workspace、FIFO 队列带暂停/恢复/取消/崩溃安全持久化、agent 间消息/回复/反应/图片/受管文件传输、共享桌面频道（单任务 owner、显式委派、共享历史、Stop/Resume/Reassign/Archive/Restore）；`docs/architecture/channels-and-messaging.md:414-1000` 给出频道模型、任务控制、历史预算、隔离与通知的详细说明（下称 `channels.md`）。

## 3. OpenBot 多 bot 协作机制（按主题）

### 3.1 共享频道与任务所有权

| 观察 | 证据（OpenBot 相对路径:位置） | 级别 |
|---|---|---|
| 频道是独立于侧栏分组的共享空间，有单一 host、purpose、成员 Agent、选定 lead 与关联 Agent 会话；Agent 成员资格决定谁可接收工作，不限制已认证服务器成员读写频道；频道无 Pause/Resume 控制，管理走侧栏菜单。 | `channels.md:414-421`；`src/backend/channel-service.ts`（频道创建/路由/服务入口） | `CONFIRMED`（文档/源码）；运行时权限表现 `INFERRED` |
| 频道核心状态由 `ChannelStore` 存 SQLite：频道配置、标准 transcript、任务、分配、摘要、执行线程、人类已读位置；迁移 18 创建 `projection_channels`、`projection_channel_messages`、`projection_channel_tasks`、`projection_channel_assignments`、`projection_channel_contexts`、`projection_channel_summaries`、`projection_channel_reads`；频道事件通过 `commit/update` 经 `database.dispatch` 写入，带 `operationId` 命令结果幂等。 | `src/backend/migrations/0018-channels.ts:7-50`；`src/backend/channel-store.ts:1912-1970`（`commit`）、`:2280-2285`（`update`）；`channels.md:424-434` | `CONFIRMED` |
| 任务实体 `ChannelTask`：`id/channelId/parentTaskId/rootTaskId/ownerAgentId/requestMessageId/instruction/attachmentDraftIds/expectedResult/sourceMessageIds/dependencies/resources/state/revision/assignmentCount/error`，可选 `seenDependencies/historyScope/unexpectedStop/failure`；状态机 `queued / running / waiting / paused / completed / failed / cancelled`。 | `packages/contracts/src/ipc-chat-channels.ts:172-196`；`channels.md:446-453` | `CONFIRMED` |
| 任务所有权：每条任务最多一个 `ownerAgentId`（或 null 待路由）；子任务保留父任务 owner 关系（`channel_assign` 创建子任务但调用方保持 root/parent 所有权），转移才改 owner；`channel_assign`/`channel_transfer` 是显式所有权工具，只有分配与等待结果会起新回合；根任务 `assignmentCount` 统计自动分配次数。 | `channels.md:543-570`；`src/backend/channel-service.ts:4930-5018`（assign/transfer 分支） | `CONFIRMED`（代码/文档） |
| 频道内选择任务 owner 有确定性与模型路由两路径：显式 recipient/mention、引用来源、唯一开放任务、单成员频道等确定性优先；其余用 lead 的轻量路由会话（无工作工具）按成员角色/领域选择 `agentIds`，路由返回 `taskIds` 或 idle；路由对频道设置/任务变化会标 stale 重跑；`@everyone`/typed `@Name` 直接分派。 | `channels.md:470-541`；`src/backend/channel-service.ts:1130-1355`、`:1980-2045` 附近（路由说明/调用） | `CONFIRMED`（源码/文档）；路由模型运行时质量 `UNKNOWN` |
| 并发预算：频道默认 `CHANNEL_PARALLEL_LIMIT=2`（可配 1..8，存储 `parallelLimit`），根请求自动分配默认 `CHANNEL_ASSIGNMENT_LIMIT=8`（可配 1..64，存储 `assignmentLimit`）；达到分配上限会把活动任务暂停并给用户 Continue/Reassign 选择，防无限交接。 | `packages/contracts/src/ipc-chat-channels.ts:22-45`；`src/backend/channel-service.ts:4854-4875`；`channels.md:543-570` | `CONFIRMED`（常量/拒绝分支） |

### 3.2 显式委派、回复与结果回流

| 观察 | 证据 | 级别 |
|---|---|---|
| 频道工具定义：`channel_history`（分页读历史）、`channel_assign`（委派子任务，调用方保持 owner，结束回合等待）、`channel_transfer`（移交整个任务并结束回合）、`channel_result`（只在共享频道发一次最终结果并结束回合）、`channel_reply`（对另一成员消息做短回复，每次请求最多 2 条、单条 ≤2000 字符）、`channel_cancel`（仅当人要求时取消自己拥有的运行）、`channel_remember`/`channel_forget_memory`、成员/指令/routine 管理（多标 `PERSON_ONLY`）。 | `src/backend/channel-tools.ts:24-160`；`src/backend/channel-replies.ts:4-9` | `CONFIRMED` |
| `channel_assign` / `channel_transfer` 必须提供 `recipientAgentId`、`task`、`expectedResult`、`sourceMessageIds`（共享消息 id），可带 `resources`（`browser`/`workspace:<abs path>` 锁）与 `dependencies`；拒绝给自己、非成员、已有同请求活跃/已完成任务（除非显式依赖已完成任务作为后续步骤）、依赖成环、失败子任务未用 `replacesTaskIds` 处理的重复调用。 | `src/backend/channel-service.ts:4800-4965`；`channel-tools.ts:13-23,47-57` | `CONFIRMED`（代码分支）；实际误用率/模型行为 `UNKNOWN` |
| 子任务/转移语义：`assign` 生成新任务 `parentTaskId=当前任务`、`rootTaskId` 沿用根、把新任务加入父任务 `dependencies`，根任务 `assignmentCount+1`；`transfer` 复用当前任务、改 `ownerAgentId`、指令/预期结果/来源/依赖、`state=queued`、`revision+1`；两者在任务事务里写入 handoff 消息（以 `agent` 作者身份、引用首个 source message 作为 replyTo），并 `wake` 频道调度。 | `src/backend/channel-service.ts:4930-5018` | `CONFIRMED` |
| `channel_reply` 构造一个 reply task：`requestMessageId` 以 `channel-reply-` 开头、作为子任务并加入调用方任务依赖，调用方 `waiting` 等结果；防止 ack-only、流式消息、回复自己/用户消息、超过每请求 2 条限制。reply task 的 prompt 明确「不是用户消息、不是 assignment、只能回答」，且 **不能**再调用 `channel_reply/channel_assign/channel_transfer/channel_cancel/channel memory/channel management`。 | `src/backend/channel-replies.ts:9-82`；`channels.md:699-732` | `CONFIRMED` |
| Agent 之间的工作交付文本带来源标签：`send_to_channel` 由 Agent 发起时以 `agent:<agentId>` 为作者，任务指令前缀 `Request from OpenBot teammate <name> (<agentId>)`；handoff/回复任务明确标注不是用户消息；`send_to_channel` 在频道任务内被拒，改用 `channel_assign`/`channel_transfer`，从外部会话发往频道的请求在完成/失败/取消/暂停时会经 `ChannelRequestReturns` 向发起 Agent 回流结果或阻塞说明。 | `channels.md:583-657`；`src/backend/channel-request-returns.ts:37,123,186,256`；`src/backend/channel-service.ts:1502-1556` | `CONFIRMED`（源码/文档）；防 prompt injection 实效 `INFERRED` |
| 频道管理工具（成员/指令/routine/创建更新频道）要求任务请求的原始作者是人类或调用者拥有 owner/admin 权限；routine/Agent handoff 发起的请求默认无权修改频道或取消其他 run。 | `channels.md:666-697,739-758`；`src/backend/channel-tools.ts:90-160`；`src/backend/agent/channel-agent-tools.ts` | `CONFIRMED`（权限分支） |

### 3.3 共享历史与上下文包

| 观察 | 证据 | 级别 |
|---|---|---|
| 共享标准 transcript 存在 `projection_channel_messages(channel_id, message_id, sequence, message_json)`，消息具有稳定 id 与 per-channel sequence；消息结构 `ChannelMessage` 含 `author{kind: member/agent/coordinator,id,name}`、`taskId`、`superseded` 与 `message: ConversationMessage`；任务结果/回复/附件引用都在同一频道历史中，旧消息被改/删时摘要与上下文可回退到变更前版本重建。 | `migrations/0018-channels.ts:13-22`；`packages/contracts/src/ipc-chat-channels.ts:198-206`；`channels.md:424-430`；`src/backend/channel-store.ts:2247-2277`（summary reset） | `CONFIRMED` |
| 每轮上下文包由 `ChannelHistory.prepare` 组装并限长：总预算 `CONTEXT_CHARACTERS=120_000`，transcript 取 25%（`TRANSCRIPT_SHARE=0.25`），可重复任务指令最多 2,000 字符，摘要目标 12,000/8,000 字符；近期消息超过 75%（`AHEAD_SHARE=0.75`）时后台生成摘要，保留近半；`channel_history` 页 ≤24,000 字符、单消息 ≥16,000 截断并提示按 `messageId+offset` 续读；摘要只是参考、请求消息始终进入「Referenced messages」；每 Agent 在 `projection_channel_contexts` 记录 `session_id/through_sequence/summary_version` 投递游标。 | `src/backend/channel-history.ts:51-83,274-320,511-553`；`migrations/0018-channels.ts:39-48`；`channels.md:850-860,910-970` | `CONFIRMED` |
| History scope：`send_to_channel` 支持 `after/before/taskIds/excludeTaskIds`（最多 `CHANNEL_HISTORY_SCOPE_RUN_LIMIT=50`），解析到 root task id 后写入任务 `historyScope`；`channel-history-scope.ts` 在文本进入模型前过滤，扫描上限 2,000 条，超限给 `olderCursor`；scope 不影响其他任务的正常上下文。限制：继续同一 provider 会话时上下文仍可能保留更早请求文本，文档建议要完全隔离审计就用未在该频道工作过的新成员/新会话。 | `src/backend/channel-history-scope.ts:13,35-167`；`packages/contracts/src/ipc-chat-channels.ts:163-170`；`channels.md:612-629,948-960` | `CONFIRMED` |
| 频道可启用 side threads（同一 `projection_channels` 行通过 `channel_json.parentChannelId` 关联父频道），每个线程拥有自己的消息、任务、游标、摘要、已读位置；父频道设置（成员/lead/指令/文件夹等）由读取时合并，线程不能改设置；线程的归档/恢复随父频道传播，删除先停工作再擦除。 | `channels.md:864-907`；`migrations/0018-channels.ts`（channel_json/同表结构） | `CONFIRMED`（文档/结构）；运行时 UI `UNKNOWN` |
| 频道摘要/上下文由后台模型生成，lead 模型不可用时用其他可见成员；provider compaction 在 80% 上下文窗口触发或轮次前预估超 80% 时先压缩；连续压缩无效或失败会停并在频道给出提示。 | `channels.md:910-934`；`src/backend/channel-history.ts:511-553` | `CONFIRMED`（文档/代码路径） |

### 3.4 多 bot 间消息、回复、反应、文件

| 观察 | 证据 | 级别 |
|---|---|---|
| Agent 直接消息工具 `openbot.send_message`：`recipientAgentIds` 1..32、`text` ≤100,000、可选 `paths`（最多 10 个本地路径）、`replyToMessageId`、`newThreadTitle`（单收件人新线程）、`expectsReply`（默认 true，false 为单向更新）；router 中 `send_message` 在 channel 任务内会被路由规则限制（频道内改用频道工具）。 | `src/backend/openbot-tools.ts:1041-1052`；`src/backend/agent/openbot-tool-router.ts:3481-3482`；`docs/openbot-mcp.md:69` | `CONFIRMED`（schema/路由分支） |
| 消息契约与邮件队列：`QueueDelivery` 带 `messageId/recipientAgentId/sender{user|agent|routine}/text/attachments/replyToMessageId/status/position/turnId/error/createdAt/expectsReply/steerFallback`；`isTeammateRequest` 与 `isQueuedAgentReply` 区分「需要回复的 Agent 请求」与「expectsReply=false 的回复」；`QueueDeliveryStatus` 包含 `queued/starting/running/completed/failed/interrupted/cancelled`。 | `packages/contracts/src/ipc-queue.ts:8-16,35-77,131-167`；`src/backend/mailbox-store.ts:191-221`（`StoredMessage` 含 sender/attachments/replyToMessageId/expectsReply） | `CONFIRMED` |
| 频道消息支持回复引用与附件/语音：`send` 命令有 `replyToMessageId`、`attachmentDraftIds`、`voiceRecordingDraftId`；`ChannelMessage.message` 为 `ConversationMessage`，保存附件；`send_to_channel` 有 `paths` 时由 `MailboxStore.commitChannelAttachments` 提交频道附件并在失败时回滚草稿；handoff/task 分配可复制源消息附件，`channel_history` 可按 `attachmentId` 取文件路径/内容。 | `packages/contracts/src/ipc-chat-channels.ts:289-306`；`src/backend/channel-service.ts:1101-1125,1258-1262,1520-1544,2520-2525`；`src/backend/mailbox-store.ts:1400-1480`；`channels.md:583-591,850-860` | `CONFIRMED`（代码/契约）；跨主机文件传输/大文件限制 `UNKNOWN` |
| 回复/反应：`ConversationMessage` 结构含 `replyToMessageId`、`reaction`、`reactions`；`projection_reactions` 表保存 `(agent_id,message_id,emoji,actor_kind,actor,updated_at)`；`AgentService.setMessageReaction` 可设置消息反应并在 AI 已完成消息上处理；Agent 工具 `react_to_user_message` 只允许对当前用户消息加一个 Unicode emoji（情感场景）；`react_to_user_message` 在 router 有专门处理。 | `packages/contracts/src/ipc-conversation-messages.ts:256,357,365-366`；`src/backend/migrations/0008-baseline.ts:176-218`（含 `projection_reactions`）；`src/backend/database/mailbox-projection.ts:303-335`；`src/backend/agent-service.ts:13789-13830`；`src/backend/openbot-tools.ts:1022-1028` | `CONFIRMED`（通用消息反应/工具存在）；**频道消息上的反应是否在频道 UI/服务层完整接线为 `UNKNOWN`**（本轮未在 `channel-service.ts`/`channel-store.ts`/`channel-history.ts` 搜到 reaction 分支） |
| README 宣称「Agent-to-agent messages, replies, reactions, images, and managed file transfers」；文档另有受管附件/图片、频道图标图片版本文件、Agent 附件网关、路径/符号链接保护等实现（`attachment-gateway.ts`、`attachment-files.ts`）。 | `README.md:45`；`src/backend/agent/attachment-gateway.ts`；`src/backend/attachment-files.ts` | `CONFIRMED`（文档/文件存在）；完整协议细节未逐行追踪 `UNKNOWN` |

### 3.5 FIFO 队列与暂停/恢复/取消/重启持久化

| 观察 | 证据 | 级别 |
|---|---|---|
| 队列持久化数据模型：基础 schema 有 `projection_mailbox_messages`、`projection_deliveries(delivery_id, message_id, recipient_agent_id, status, turn_id, error, created_at, delivery_json)`、`projection_queue_state(agent_id, paused, metadata_json, last_event_sequence)`；消息/投递状态由 `mailbox-projection.ts` 写入/读回，`pausedAgentIds` 对应 `paused=1`。 | `src/backend/migrations/0008-baseline.ts:176-218`；`src/backend/database/mailbox-projection.ts:220-335`；`src/backend/mailbox-store.ts:463,564,7361,7525-7616` | `CONFIRMED` |
| 启动与重启恢复：`MailboxStore.initialize` 从数据库 `readMailboxState()` 读取 legacy/当前状态并规范化；保留 queued edit 草稿、清理过期草稿；`restoreQueued` 将 `starting` 投递改回 `queued`（清 `turnId/error`），`requeueFailed`/`requeueRefused` 将失败/拒绝改回 `queued`；`DrainScheduler` 有 `#recoverIdleLane`/`orphanedDeliveryRecovery` 恢复中断的 lane；`restartedResult`/`interrupted` 标记重启时未完成的工作并生成重启说明。 | `src/backend/mailbox-store.ts:691-747,5976-6080,6703-6746`；`src/backend/agent/drain-scheduler.ts:568-581,1179-1217,2380-2440`；`channels.md:135-152` | `CONFIRMED`（加载/恢复分支） |
| FIFO 排序：`compareQueueOrder` 依次按 `queueOrder`、`createdAt`（localeCompare）、`id` 升序；`#queuedFor(agentId)` 只取 `queued` 并按该序排序；`nextQueued(agentId, taskId)` 在指定 lane 内取第一个允许启动的投递；`reorderQueue` 根据传入 id 重写 `queueOrder`、持久化失败回滚；`QueueControls.reorder` 限制 channel 投递不可用普通队列重排。 | `src/backend/mailbox-store.ts:7349-7355,3756-3760,3540-3557,5825-5870`；`src/backend/agent/queue-controls.ts:226-258` | `CONFIRMED` |
| 取消/编辑/steer：`QueueControls.cancel` 对 channel assignment 拒绝并要求用频道任务控制，否则调 `MailboxStore.cancel`（将 queued 投递置 terminated/interrupted）并唤醒 drain；`update`/`edit` 支持编辑排队消息与附件草稿（10 分钟编辑 hold），`steer` 将排队消息注入运行中的 turn 或回退到队列；`setMessageReaction` 与队列无直接关系。 | `src/backend/agent/queue-controls.ts:85-98,114-197,199-224,261-360`；`packages/contracts/src/ipc-queue.ts:8-16,170-200` | `CONFIRMED`（分支）；运行时并发一致性 `INFERRED`/未实测 |
| **暂停/恢复的边界**：README 宣称 FIFO 队列有 pause/resume；数据层有 `projection_queue_state.paused`/`pausedAgentIds`，但本轮在 `QueueControls` 只找到 cancel/edit/update/reorder/steer，在 mailbox-store 中 `pausedAgentIds` 只见初始化/删除/序列化与写入投影，未找到活跃的 `pause`/`resume` 队列控制调用。**频道任务**的 Stop→`paused` 与 Resume→`queued` 控制明确（§3.6）。 | `README.md:44`；`src/backend/agent/queue-controls.ts:85-360`；`src/backend/mailbox-store.ts:463,4219,7361,7525-7616`；`src/backend/database/mailbox-projection.ts:303-335` | 队列字段/文档 `CONFIRMED`；**通用队列 pause/resume 运行时入口与行为 `UNKNOWN`**；频道任务 pause/resume `CONFIRMED` |
| 队列 hold/等待原因：`QueueSnapshot` 带 `hold` 与 `channelRequests`；`QueueHold` 原因含 `channel-task/provider-restart/sign-in/turn-limit/agent-busy/one-turn/server-busy`；频道等待原因 `ChannelTaskWait` 含 `agent-busy/channel-full/resource/agent-working/queue-held/service-silent`；`queue_wait_ms` 等指标见分析文档。 | `packages/contracts/src/ipc-queue.ts:170-250`；`packages/contracts/src/ipc-chat-channels.ts:247-260`；`ANALYTICS.md:188` | `CONFIRMED`（契约/字段）；具体调度策略部分 `INFERRED` |

### 3.6 Stop / Resume / Reassign / Archive / Restore 控制

| 观察 | 证据 | 级别 |
|---|---|---|
| 控制命令契约：`ChannelCommand` 包含 `stop | resume | reassign | cancel`（带 `taskId`、`recipientAgentId`）以及 `archive`/`restore`、`set-retry`、`set-parallel-limit`、`set-assignment-limit`、`retry-now/pause-retry`、`send`、`request`、`read` 等；每条带 `operationId`，`ChannelStore.commit` 以 `channels:<operationId>` 做幂等命令结果。 | `packages/contracts/src/ipc-chat-channels.ts:275-315`；`src/backend/channel-store.ts:1912-1970` | `CONFIRMED` |
| `stop`：对选中任务及其后代中尚未停止者置 `state=paused`、`revision+1`、`error=channelTaskStopped`、`assignmentCount` 保留；清除 `retry`；调用 `interruptTasks` 中断运行中回合并 `#stopSelfStartedWork` 停止本人自启工作，然后 `wake`。`resume`（UI 文案 Continue）：对分支中可恢复任务置 `state=queued`、`error=null`、`revision+1`、`assignmentCount=0`、保留 owner；中断/清理旧运行后 `wake`。 | `src/backend/channel-service.ts:1371-1410`；`packages/i18n/src/messages/en/channel.ts:21-33`；`channels.md:1052-1058` | `CONFIRMED`（控制分支）；运行时并发边界 `INFERRED` |
| `reassign`：要求目标为频道成员；只对选中任务改 `ownerAgentId=recipient`，分支中 `paused/failed` 任务回到 `queued`（不替换已由人替换的分支，`branchWithoutReplacedWork`）；`revision+1`、`assignmentCount=0`、清 `retry/error`，中断旧任务并 `wake`。 | `src/backend/channel-service.ts:1371-1410`；`channels.md:566-570` | `CONFIRMED` |
| `cancel`：只接受处于 `paused` 或 `failed` 的选中任务，取消其 root 下所有后代（`descendants`），清理未确认启动的 assignment，停止自启工作；运行中的任务不能直接 cancel，必须先 stop/失败或使用工具 `channel_cancel`（只在人要求且拥有该 run 时，取消整个 run 的未完成任务；拒绝他人 run/自身 task/已结束/被其他开放 run 依赖）。 | `src/backend/channel-service.ts:1371-1379`；`channel-tools.ts:70-74`；`channels.md:684-697` | `CONFIRMED`（源码/文档） |
| `archive`/`restore`：归档前若频道或子线程存在 `running` 任务则拒绝（`channelArchiveRunning`）；归档将频道/线程所有未完成任务置 `paused`、清 `retry`、`revision+1`，保留/中断工作；恢复取消归档；两者不改频道成员/关联会话；恢复时给无错误暂停任务补 stop 原因，清理旧版本无原因暂停。删除（永久）会先停止频道与线程工作再擦除，删除被拒则什么都不删。 | `src/backend/channel-service.ts:1019-1057`；`packages/contracts/src/ipc-chat-channels.ts:289-292,150-152`；`channels.md:454-456,864-890,1052-1056` | `CONFIRMED`（分支/契约）；UI 是否完整暴露 `UNKNOWN` |
| 频道任务还有重试/退避/配额门控：`retry-now`/`pause-retry` 仅对 `waiting` 且 `retry.at` 非空、revision 匹配的任务生效；`parallelLimit` 与 `assignmentLimit` 可在频道设置/命令中调整，降低并发只让运行中任务自然完成、不杀任务；`set-retry` 切换 wait/backup/lead 规则会影响等待任务。 | `src/backend/channel-service.ts:1061-1100,1360-1370`；`packages/contracts/src/ipc-chat-channels.ts:280-283`；`channels.md:543-570` | `CONFIRMED` |
| Agent 侧控制工具 `channel_cancel` 要求 person-started 任务与所有权检查；人工控制（Stop/Continue/Reassign/Cancel）与 Agent 控制分离；停止/继续等动作写入 `channel-change` 注记或事件，但对模型上下文「不可见控制」用 `stoppedTasks` 列表告知成员已停止/取消的任务，避免 lead 以为还在等待。 | `channels.md:688-740`；`src/backend/channel-service.ts:4507-4600` 附近（工具校验） | `CONFIRMED`（文档/源码分支） |

### 3.7 会话/工作区隔离、并发与资源

| 观察 | 证据 | 级别 |
|---|---|---|
| 每个 Agent 有独立 session、conversation、本地 workspace；频道不是替换 Agent 主会话，而是为每个 `(channel, agent)` 对创建独立执行线程：`projection_channel_contexts` 保存 `channel_id/agent_id/thread_id/session_id/through_sequence/summary_version`，频道线程是 `ConversationRuntime` 的 side thread，普通 Agent 线程不被替换；频道内部执行记录不增加导航条目。 | `README.md:36-38`；`migrations/0018-channels.ts:39-48`；`channels.md:460-470` | `CONFIRMED`（结构/文档）；UI 表现 `UNKNOWN` |
| 队列 lane 隔离：每条频道投递按 `channelLane(channelId)` 分 lane（前缀 `\u0001channel:`），与 Agent 主聊天/其他频道分开；Agent 在同一频道同一时间只跑一轮，但可在不同频道并行；`channelTurnLimit(agentId) = max(1, agentTaskLimit - runningTasks(agentId))`，默认 `agentTaskLimit=4`（`AGENT_TASK_LIMIT_DEFAULT`）；provider `concurrentTurns=false` 时全部串行，且主 lane 在频道活动时被 hold。 | `src/backend/mailbox-store.ts:581-583,1769-1811`；`src/backend/agent/drain-scheduler.ts:562-585,632,770-783`；`packages/contracts/src/ipc-agent-tasks.ts:16`；`channels.md:760-783` | `CONFIRMED`（代码/常量）；实际吞吐 `INFERRED`/未实测 |
| 资源锁：任务可声明 `resources: ["browser" | "workspace:<abs path>"]`（≤64 项，workspace 路径规范化）；调度/唤醒只对声明的 browser 或包含关系的工作区路径串行，不声明/`none`/`host` 不保留资源；任务等待原因会给出 `resource` 及持有者/文件夹名（不暴露完整路径），不同频道也会检查资源冲突。 | `src/backend/channel-service.ts:4880-4889`；`packages/contracts/src/ipc-chat-channels.ts:247-260,186-187`；`channels.md:777-807` | `CONFIRMED`（代码/契约）；跨进程/真实锁效果 `INFERRED` |
| 频道文件夹隔离：频道可配置最多 8 个 host 路径（`Channel.folders`），`withFoldersOfChannel` + `effectiveAgentFolders` 把频道文件夹附加到该频道线程的 Agent 视图，`ThreadLifecycle.withThreadFolders` 在会话启动/恢复/工具指纹/指令/turn sandbox 中使用；Agent 主聊天/其他频道/普通线程拿不到该频道文件夹。**产品文档明确边界**：某些 provider 进程服务 Agent 全部线程且进程 key 带可写根，Workspace only 的 provider 进程可能从其他聊天写入频道文件夹（文档已记录，未称完全隔离）。 | `src/backend/agent/workspace-sandbox.ts:35-50`；`src/backend/agent/thread-lifecycle.ts:1554-1566`；`channels.md:985-1000` | 逻辑附加/线程作用域 `CONFIRMED`；OS 级强隔离 `UNKNOWN`；文档 caveat `CONFIRMED`（文档原文） |
| 频道隔离记忆：`Channel.isolated` 默认关闭，开启后 Agent 在该频道用 `openbot.remember` 保存的进入频道记忆（`channel_remember`），且拒绝带 `memoryId` 修改 Agent 私有记忆；Agent 私有记忆仍可进入频道；关闭后恢复写 Agent 记忆；导入归档不含 `isolated` 字段故默认关闭。 | `channels.md:979-984`；`src/backend/channel-memory-store.ts`；`src/backend/agent/channel-agent-tools.ts` | `CONFIRMED`（文档/源码文件存在） |
| 浏览器按频道限制：频道 `browser` 可设为全员/无/指定 Agent；`channelBrowserRule` 会告诉模型只能用浏览器者或改走 `channel_assign`；其他成员调用浏览器工具受限。 | `src/backend/channel-history.ts:51-69`；`packages/contracts/src/ipc-chat-channels.ts:84-100`；`channels.md`（频道设置相关段） | `CONFIRMED`（规则字符串/契约）；运行时拦截 `INFERRED` |

### 3.8 通知、上下文与权限

| 观察 | 证据 | 级别 |
|---|---|---|
| 频道通知聚合：`newChannelReplies` 只在 `openTasks=0`、最新消息是 Agent 且已 streaming 结束、频道有未读时生成一条回复通知（多个 Agent/多消息不重复骚扰）；`newChannelStops` 从 `stoppedWork`/`failedWork` 按 agent 最新时间比较，生成停止/失败通知；`channelReplyNotifications` 同时受全局 level（`all` 才通知频道）、Agent 通知开关与 per-agent level、`allows` 过滤；归档频道不通知。 | `packages/team-client/src/channel-notifications.ts:30-118`；`channels.md:123-180` | `CONFIRMED`（客户端逻辑/文档）；推送端到端 `UNKNOWN` |
| 停止/失败标记带 revision：非用户 Stop 导致的 provider 退出/重启会写 `unexpectedStop{revision, at}`，后续任何改动 revision 的 Stop/Continue/Reassign/Cancel 使其失效；任务失败写 `failure{revision, at}`，Resume/Reassign/Cancel 使其失效；频道 summary 暴露 `stoppedWork`/`failedWork`；`channelWorkFailed` 等事件传给推送/客户端。 | `channels.md:135-180`；`src/backend/channel-service.ts:3305`（写 `unexpectedStop`）；`channels.md:1052-1056`（启动清理无原因暂停） | `CONFIRMED`（源码/文档） |
| 提醒/去重/在场：Pending request（问题、审批、浏览器接管、provider sign-in）15 分钟提醒一次、4 小时再提醒一次（最多两次）；同一服务器 10 分钟内到期请求合并；应用焦点/静音/其他设备最近 30 秒操作/手机 Live Activity 可见等会抑制推送；桌面/web 对同一事件去重；频道侧线程通知支持 `push-notification-threads-v1` 可选开启。 | `channels.md:94-120,284-318`；`src/main/request-reminder-service.ts`（文档引用）；`packages/team-client/src/request-reminders.ts`（文档引用） | `CONFIRMED`（文档/路径）；实际推送时序与平台行为 `UNKNOWN` |
| 权限层级：README 说明 Agent 默认 Full access（可改文件、跑命令、用网络），可在设置中选 **Workspace only** 或 **Ask first**（取决于 provider/OS）；频道内屏幕捕获即使 Full access 也总是询问并在原因里说明频道；频道成员/lead/owner/admin 规则、person-started 工具限制、reply task 禁改频道、send_to_channel 仅外部会话可用、agent 消息来源前缀均见 §3.2/§3.7；MCP/远程访问按账户/服务器角色与 key 开关。 | `README.md:20-23`；`channels.md:825-827,739-758,416-418`；`docs/openbot-mcp.md:69-86` | `CONFIRMED`（文档/分支）；实际 provider 权限强制与跨平台差异 `UNKNOWN`/`INFERRED` |
| 上下文安全与脱敏：模型文本会经过 `redactModelText`（频道 Agent 消息/回复/note 有统一 mask）；通知预览提取首句/标题、隐藏代码块/表格/标题/邮件头并脱敏；不同权限成员看不同字段（仅 owner/admin 能删频道等）。 | `channels.md:90-94,608-609,739-758`；`ANALYTICS.md:133`（local IDs 不上报等） | `CONFIRMED`（文档/调用点）；脱敏规则完整性 `UNKNOWN`（未逐一审计） |
| 旧版本/远端能力协商：频道功能按 Team API capability（如 `channel-attention-v1`、`channel-stopped-work-v1`、`channel-threads-v1`、`channel-parallel-limit-v1` 等）向旧客户端隐藏/降级；本轮仅本地代码，远端/多 host 实际协商未验证。 | `channels.md:123-180,559-563,889-900`；`packages/contracts/src/ipc-chat-channels.ts:9-32` | `CONFIRMED`（契约/文档）；跨端运行时 `UNKNOWN` |

## 4. 与 Cursor 分析、COAX Master-Worker 基线对照

| 维度 | OpenBot（本仓库） | Cursor（既有静态分析） | COAX MW（dev1 基线） |
|---|---|---|---|
| 多 agent 组织 | 共享频道/任务看板 + 显式 owner/子任务/依赖；Agent 是长期成员，人类可参与 | 会话内 Task/subagent + Projects/Team 协作层（多开关默认关闭）+ 本地/worktree/cloud 环境 | 固定 Master/Worker 两角色、每工作区一个 Master + `.wci/worktrees/devN` 槽位；身份注入 + MCP 工具 |
| 任务所有权/委派 | `ChannelTask.ownerAgentId`、`root/parentTaskId`、`assignmentCount`、`dependencies`、`channel_assign/transfer/reply/result`；无 owner 时 lead 路由；防重复/依赖环/交接上限 | TaskV2 子代理类型/权限/前后台/队列原因；Projects coordinator/proof 等概念（默认关） | 以会话槽位承载工作，无独立任务实体；`worker_create` 建 Worker、`worker_send` 派发、`worker_cancel/delete`；注入提示要求 Master 验收合并；无子任务依赖/交接预算 |
| 共享历史/上下文 | 频道 canonical transcript + versioned summary + 每 Agent `through_sequence` + `channel_history` 分页/scope；每轮 120k 字符有界包 | 未见完整共享频道；有会话内上下文/压缩与 Projects 共享上下文概念（gated） | 每会话独立 ACP transcript；通知通过宿主注入 Master；无共享任务日志/全局上下文包；注入文本可见（D-4） |
| 消息/回复/文件/反应 | `send_message`（32 收件人/10 路径/回复/expectsReply）、频道 `channel_reply`（2 次/任务）、附件提交/回滚、文件引用；通用消息反应存在（频道反应 `UNKNOWN`） | subagent 消息与项目线程/回复概念（结构/flag） | Master/Worker 间只有宿主注入通知与 MCP `worker_send`；Worker 间无直接消息/回复/反应/文件传递接口；共享文件靠相同工作区/槽位目录 |
| FIFO/持久化/控制 | mailbox/queue 持久化 + `queueOrder` FIFO + cancel/edit/reorder/steer + 重启加载/恢复；频道 Stop/Resume(Continue)/Reassign/Cancel/Archive/Restore 分支明确；通用队列 pause `UNKNOWN` | 有 queue/steer/stop-and-send 模式字符串与后台原因枚举；运行时 `UNKNOWN` | `worker_send` 忙碌入队/`wait=true`；`worker_cancel` 取消回合；无独立任务队列/暂停/恢复/重派/归档；`worker_wait` 立即返回默认开启（已实现）；通知 `.wci/master-worker/notifications.jsonl` + ack + wait.cursor |
| 隔离/权限 | 每 Agent 独立 workspace + 频道独立线程/lane/文件夹/内存/浏览器限制；Agent Full/Workspace only/Ask first；频道工具 person-started 与 owner/admin 门控；provider 级写根边界有文档 caveat | 本地/worktree/cloud 环境、worktree 元数据/清理租约/上限；subagent READONLY/AGENT_ONLY；Projects 只读查看/owner 字段 | Master 根目录、Worker `devN` 空目录（D-1，未跑 git worktree）；Worker MCP 角色仍是 primary（基线 G2）；无路径 ACL，审批全局（G3）；全局 `maxSessions` 6 / `idleMinutes` 30（G5/G11） |
| 通知/提醒 | 频道回复等待 openTasks=0 聚合并按级别/静音筛选；stopped/failedWork 带 revision；pending request 15m/4h 提醒；跨端推送/去重 | 后台任务完成原因（progress/message/needs-attention 等）、project_proof_requirements 概念；运行时未知 | Worker 回合结束通知（completed/failed/cancelled，摘要 600 字）+ pending/ack 串行注入 Master + toast + 飞书；无进度/需关注/挂起提醒类型，无结构化验收/diffstat |
| 定位/复杂度 | 本地优先的完整多 Agent 聊天/团队协作产品（频道、线程、多端、多服务、Team API、插件/市场等），体量大 | 商用 IDE 桌面产品，很多能力特性门控/云端依赖 | 轻量本地/SSH 工作区工具，强调无感槽位路由与代码合并；应吸收不变量而非复制产品层 |

## 5. 对 COAX Master-Worker 的可借鉴/可改进项（按价值/成本排序）

> 排序为基于源码与 COAX 基线的 `INFERRED` 建议；价值/成本按相对量级「高/中/低」标注，实际排期需结合 `BACKLOG.md` §2.31 与产品确认。

| 排名 | 建议 | 价值 | 成本 | OpenBot 参考证据 | COAX 落点与验收建议 |
|---|---|---|---|---|---|
| 1 | **引入轻量任务实体与修订/结果证据**：给每次 Master 派发/Worker 回合建立 `taskId`（可沿用槽位/消息 id），记录 `root/parent`（先支持单层即可）、`state=queued/running/waiting/paused/completed/failed/cancelled`、`revision`、`owner(workerSlot)`、`expectedResult`、结果摘要/diffstat/改动文件/提交与错误；WorkerNotice 携带 `taskId/revision/kind/artifacts`，Master 注入与 `worker_list` 展示同一任务视图；后续 Stop/Continue/Reassign/Cancel 以 revision 做乐观并发/失效旧标记。 | 高 | 低–中 | `ChannelTask` 字段与状态 `packages/contracts/src/ipc-chat-channels.ts:172-196`；`ChannelStore` 事件投影与幂等 `src/backend/channel-store.ts:1912-1970`；`unexpectedStop/failure` revision `channels.md:135-180` | `Services/MasterWorker/MasterWorkerCoordinator.cs`（`WorkerNotice`）、`ViewModels/MainWindowViewModel.MasterWorker.cs`（`OnMasterWorkerTurnEnded`/`WorkerListJson`/`DeliverPendingNoticesToMasterAsync`）、`MasterWorkerStore.cs`（槽位/任务状态）；探针断言 Master 收到带 taskId/revision/diffstat 的通知、旧 revision 操作被拒 |
| 2 | **来源可信标记 + Worker 最小权限/路径边界**：宿主通知、MCP `worker_send` 的 Master 指令与真实用户消息带显式来源标识（user/master/worker/host），Agent 生成文本标明「不是用户消息」；Worker 角色不再继承 primary 写工具面（补齐独立 worker 角色/工具白名单）；给 Worker 可选 Workspace only/路径白名单/只读能力，写操作限制在其槽位目录和显式共享目录；严格限制可在注入文本触发管理动作的工具（类似 person-started 限制）。 | 高 | 中（部分如角色/来源标记可先做，成本低） | 来源前缀/「not a message from the user」`channels.md:583-657,699-732`；person-started/owner/admin 门控 `channels.md:666-697,739-758`；channel folders/浏览器限制/隔离记忆 `channels.md:985-1000,979-984`；`workspace-sandbox.ts:35-50`；`channel-history.ts:51-69`；README 权限档位 `README.md:20-23` | `SessionController.cs:191-192`（`McpRoleFor` 当前 Worker 为 primary，基线 G2）、`MainWindowViewModel.Agent.cs:1916-1971`、`BuildProfile`/审批设置（G3）、`McpPolicy.cs`/`McpToolSurface.cs`；探针验证 Worker 无法调用 primary 写面、Master 注入通知带来源、跨槽位写入被拒（若引入沙箱） |
| 3 | **补全任务控制面：Stop/Resume(Continue)/Reassign/Cancel/Archive/Restore**：在现有 `worker_cancel/worker_delete` 上抽象任务控制工具（如 `worker_task` 或分工具）：Stop 暂停（保留摘要/进度/assignmentCount，中断回合），Continue 重新入队（清错误、revision+1、重置次数），Reassign 把任务交给另一空闲 Worker（改 owner，旧回合中断/迁移上下文），Cancel 仅允许暂停/失败任务并递归取消子树，Archive/Restore 保留记录但禁止新消息/投递；明确错误码与幂等 `operationId`；对用户/宿主开放与对 Agent 开放分离。 | 高 | 中 | 命令契约 `ipc-chat-channels.ts:275-315`；控制分支 `src/backend/channel-service.ts:1019-1057,1371-1410`；`channel_cancel` person-only `channel-tools.ts:70-74`；归档/恢复语义 `channels.md:454-456,1052-1058` | `McpBridge.cs:683-698`、`McpPolicy.cs:30`、`MainWindowViewModel.MasterWorker.cs`（`WorkerSendAsync`/`WorkerCancelAsync`/`WorkerDeleteAsync`/`WorkerWaitAsync`）、`MasterWorkerStore.cs`、`MainWindow.MasterWorkerProbe.cs`；探针覆盖暂停后 `worker_list` 状态/不自动投递、Continue 恢复、Reassign 新 owner、Cancel 递归、Archive 后保留数据且拒发送、Restore 可用 |
| 4 | **持久化 FIFO 任务队列 + 并发/资源锁**：把 Master 的派发等待队列做成持久化实体（排序 `createdAt+seq/id`、状态 queued/running/waiting/paused/…），重启后恢复 queued/中断处理；增加 Worker 级并发上限（类似 `channelTurnLimit`/`agentTaskLimit`）与频道式资源锁（`browser`、规范化工作区路径包含关系）；队列可取消/编辑/重排/steer（或至少取消 + 重排）；`worker_wait` 仍走现有独立 cursor/立即返回，不回归。 | 高 | 中–高 | 持久表 `migrations/0008-baseline.ts:176-218`；FIFO 比较 `mailbox-store.ts:7349-7355,3540-3557,3756-3760`；重排/恢复 `:5825-5870,5976-6080`；取消/steer `queue-controls.ts:85-98,226-360`；并发/资源锁 `drain-scheduler.ts:770-783`、`channel-service.ts:4880-4889`、`agent-task-limit` 16 | `MasterWorkerCoordinator.cs`/`MasterWorkerStore.cs`（持久队列文件或工作区 SQLite）、`MainWindowViewModel.MasterWorker.cs`（入队/调度/取消）、`Services/ProcessBudget.cs`/`MainWindowViewModel.Agent.cs:848-863`（全局会话上限）；探针覆盖重启后队列恢复、单 Worker 并发上限、资源锁冲突等待、取消未启动项、立即 `worker_wait` 保持 |
| 5 | **共享任务历史 + 有界上下文包**：在 `.wci/master-worker/` 增加 append-only 任务/事件日志（任务创建、派发、工具活动摘要、状态变更、结果、验收/合并事件），Master 注入给 Worker 的上下文改为有界「当前任务 + 最近共享决策/来源引用 + 历史分页引用」，支持 scope（只带相关任务/时间窗/来源消息），不要默认把其他 Worker 会话全文塞入；保留当前可见身份注入与 ACP 原文显示。 | 高 | 中 | 共享 transcript/序列 `migrations/0018-channels.ts:13-22`；上下文预算/摘要/游标 `channel-history.ts:51-83,511-553`；historyScope `channel-history-scope.ts:13-167`；`channels.md:612-629,910-970` | `MasterWorkerCoordinator.cs`（事件日志/分页）、`MainWindowViewModel.MasterWorker.cs`（注入/任务摘要）、`MasterWorkerStore.cs`（任务历史索引）；探针断言注入包不超预算、scope 过滤在发给 agent 前生效、历史可分页读取、其他 Worker 私有对话不出现在包中（若设计为共享文件/工作区则明确规则） |
| 6 | **通知聚合/挂起工作标记/提醒/去重**：通知按任务/Worker 聚合（完成/失败/停止/需关注/进度），停止/失败标记绑定 revision，后续操作清标记；Master 忙碌时沿用现有 pending/ack 不丢消息；增加长时间等待/审批/失败重试提醒（可配置间隔，参考 15m/4h 但不必照搬），用户侧通知去重与按工作区/Worker 静音/级别（先做简单级别即可），通知文本脱敏/摘要化。 | 中高 | 低–中 | `channel-notifications.ts:30-118`；`channels.md:94-180,284-318`；`channel-service.ts:3305`（unexpectedStop 写入）；request reminder 机制 `channels.md:98-120` | `MasterWorkerCoordinator.cs`（`WorkerNotice` 类型/标记/seq）、`MainWindowViewModel.MasterWorker.cs`（`OnMasterWorkerTurnEnded`/`NotifyWorkerCompletionToUserAsync`/`DeliverPendingNoticesToMasterAsync`）、通知存储需考虑轮转（基线 G7）；探针覆盖一次结果只通知一次、失败/停止标记在 Continue/Reassign/Cancel 后失效、Master 忙碌不丢、提醒去重 |
| 7 | **显式委派/子任务/防循环预算**：为 Worker 增加受控的委派/转派语义（例如 Master 或获授权 Worker 可把一个子目标派给其他空闲 Worker，保留父子关系与依赖，结果回到调用者；默认单层/限次数；禁止 Agent 文本冒充用户授权管理动作；引用来源消息 id 与期望结果）。先不必实现自由聊天，只做结构化「子任务 + 结果回流」。 | 中高 | 中 | `channel-tools.ts:47-69`；assign/transfer 实现 `channel-service.ts:4800-5018`；reply 限制 `channel-replies.ts:9-82`；分配/并发上限 `ipc-chat-channels.ts:22-45`、`channel-service.ts:4854-4875`；`ChannelRequestReturns` `channel-request-returns.ts:37-256` | 新 `chatacp-master` 工具/任务模型扩展、`MasterWorkerCoordinator`（父子任务与结果、超时/循环预算）；探针覆盖子任务依赖等待、父取消/子暂停、转派后 owner 变更、超出预算拒绝、重复处理拒绝 |
| 8 | **轻量 bot 间消息/回复/文件引用/反应**：优先做结构化文件/差异引用（任务结果附 changedFiles/diffstat/commit，Master 可在通知/任务详情查看），其次允许 Worker 之间通过受控工具发送短消息/回复（限制收件人、字符、每请求次数，reply 不能继续委派/改管理设置），最后评估 emoji 反应（仅消息 UX，不阻塞协作）。不复制社交聊天平台。 | 中 | 中 | `send_message` schema `openbot-tools.ts:1041-1052`；`ChannelMessage`/附件/语音 `ipc-chat-channels.ts:198-206,289-306`；`channel-reply` 限制 `channel-replies.ts:4-82`；通用反应 `ipc-conversation-messages.ts:357-366`、`agent-service.ts:13789-13830`、`openbot-tools.ts:1022-1028`；频道附件提交/回滚 `channel-service.ts:1520-1544`、`mailbox-store.ts:1400-1480` | MasterWorker 通知/任务详情、`McpBridge.cs` 工具（若加）；探针覆盖附件/差异引用可见、回复次数上限、回复任务权限受限、消息内容脱敏；频道级 reaction 若要做需另确认（OpenBot 频道反应 `UNKNOWN`） |
| 9 | **会话/工作区隔离增强：每任务上下文隔离与可选文件夹作用域**：Worker 保持独立槽位目录与转录；若引入共享工作区/多频道式并行，考虑按任务/工作区路径白名单与包含关系串行化、可选隔离记忆/浏览器占用声明；明确 provider 进程级写根可能绕过细粒度作用域的 caveat，避免误称完全沙箱。 | 中 | 中–高 | `projection_channel_contexts`/`channelLane` `migrations/0018-channels.ts:39-48`、`mailbox-store.ts:581-583`；`workspace-sandbox.ts:35-50`、`thread-lifecycle.ts:1554-1566`；caveat `channels.md:995-1000`；资源锁 `channel-service.ts:4880-4889` | COAX 槽位目录/`ExecutionCwd`/`SessionController`；建议与排名 2 合并为权限/隔离主题分阶段实施（先角色与路径白名单，再做资源锁） |
| 10 | **频道线程/多端团队协作/云端 CI 等**：OpenBot 的 side threads、多端（iOS/Android/Web/Watch）、Team API、多服务器桥接、云服务、插件市场等与 COAX 本地/SSH 桌面定位差异大；仅保留为未来多用户/多端扩展参考，不进入近期 MW 路线。 | 低–中 | 高 | `channels.md:864-907`；`docs/openbot-mcp.md:74-105`（跨服务器委派/链接）；`channels.md:70-120`（移动端推送/Live Activity） | 不落地；在设计文档登记为非目标，避免范围膨胀 |

### 5.1 建议的阶段性路线（对应 COAX 现有 P1/P2）

- **P0 快速收益（优先于新增 UI/真实 worktree）**：排名 1（任务实体/修订/结果证据）+ 排名 2 的低成本部分（来源标记、Worker 最小权限/工具面修正）+ 排名 6（通知去重/停止失败标记/聚合）。不改现有 `worker_wait` 立即返回与 pending/ack 语义；探针覆盖通知/role 门控/任务 revision 即可。
- **P1 核心编排**：排名 3（控制面）+ 排名 4（持久化队列/并发/资源锁，合并既有 P1-1）+ 排名 5（共享任务历史与有界注入）按任务模型分批落地；排名 7 可作为 Master 多 Worker 协作增强，先限单层/预算；排名 8 先做结果文件/diff 引用，再评估短消息/回复。
- **P2 或非目标**：排名 9 的细粒度沙箱与资源锁随真实 git worktree/多任务并行再评估；排名 10 不纳入 MW 近期范围。任何涉及真实 `git worktree` 的隔离/清理/上限继续沿用既有 Cursor 对比文档中排名 3/5/6 的安全原语（清理租约、路径包含、symlink 安全体积统计、上限）一起设计。

## 6. 保留 COAX 既有优势与不照搬边界

- **保留**：
  - 持久化通知收件箱 `notifications.jsonl` + `notifications.ack` + 独立 `wait.cursor`，Master 忙碌/关闭时 pending 保留、发送成功才 ack（COAX 基线 §3.5）比 OpenBot 频道通知的客户端拉取更直接适用于本地单机 MW。
  - `worker_wait` 默认立即返回 + 宿主自动注入完成通知，避免 Master 空等（COAX 基线 §3.7/MW7c）；OpenBot 有更细的等待原因/重试，但 COAX 的立即返回开关是已交付的用户决策。
  - 身份注入与完整文本可见（D-4）；OpenBot 的共享频道/上下文包可用于扩展，但不应隐藏 COAX 现有注入显示。
  - 固定 Master/Worker 两角色、无 duty/workflow 链，符合用户对 COAX 的简化定位；OpenBot 的 lead/member/owner/admin/多角色是团队产品模型，不应照搬角色体系。
- **不照搬**：
  - 共享频道/线程/多端/Team API/云服务与插件市场（范围与成本大）。
  - OpenBot 的频道级自动路由/lead 模型路由（COAX 当前 Master 直接派单更可控；若未来引入多 Worker 子任务，先做显式工具与预算，不默认启用模型路由）。
  - 把 `ChannelTask` 的完整复杂度（reply task 计数、historyScope 多级、多频道资源锁、Team API capability 协商）一次性移植；按 COAX 本地单用户/SSH 场景裁剪到「任务状态机 + 版本 + 结果证据 + 控制命令 + 持久队列」。

## 7. 风险、边界与未验证项

- **仅静态读码，未安装/运行 OpenBot**：未启动桌面/主机进程，未执行其测试或真实多 Agent 会话；所有运行时行为（模型路由质量、并发调度、真实中断/恢复、频道 UI 操作、移动推送、远程 Team API）均为 `INFERRED`/`UNKNOWN`。
- **通用 FIFO queue pause/resume 语义未确证**：README 宣称支持 pause/resume，数据模型有 `projection_queue_state.paused`/`pausedAgentIds`，但当前 `QueueControls`/`MailboxStore` 活跃代码未找到对应 setter/控制 API（仅加载/投影/删除等）；不能把频道任务的 Stop/Resume 与通用队列 pause 混为一谈。`UNKNOWN`（需运行 OpenBot 或继续追踪其他入口/历史兼容路径确认）。
- **频道消息 reaction 未确证**：通用消息反应存储与 `react_to_user_message` 工具已确认存在；频道服务/store/history 未搜到 reaction 处理，频道 UI 是否展示/支持 reaction 为 `UNKNOWN`。
- **权限/沙箱实际效果未验证**：README 的 Full access / Workspace only / Ask first 取决于 provider/OS；文档自己承认某些 provider 进程级写根可能跨线程写频道文件夹（`channels.md:995-1000`）；未在真实 provider（Codex/Claude 等）上验证路径隔离、工具拒绝、审批流。
- **通知跨端细节未验证**：Live Activity/iPhone/Android 推送、APNs/FCM 封签、去重时序仅从文档与团队客户端逻辑读取，未运行或抓包。
- **上下文/摘要模型质量与边界**：摘要/路由依赖模型调用，文档给出阈值但未实测摘要漂移、scope 继续会话残留、压缩失败提示等运行时效果。
- **COAX 侧未运行验证**：本轮只读当前 `dev1` 源码与既有基线/设计文档，未运行 `build.ps1`/`run.ps1`/`probe.ps1`；COAX MW 现有功能的运行时证据沿用既有探针记录（如 `worker_wait` 立即返回、通知 pending/ack），本轮未复验。
- **临时克隆**：浅克隆仅用于只读取证，未提交任何 OpenBot 代码/文件；提交前已删除临时目录。

## 8. 参考证据清单

### OpenBot（commit `042aaf61ea143cf5bb8299d813d549e659956258`，路径相对仓库根）

- `README.md:20-23,36-53`（权限说明、每 Agent 独立会话/工作区、FIFO 队列、agent 间消息/回复/反应/文件、共享频道控制）。
- `docs/architecture/channels-and-messaging.md:70-180`（通知/挂起请求提醒/频道回复聚合/stopped/failedWork）、`:414-570`（共享频道、配置/任务/所有权/显式委派/并发与分配上限）、`:583-697`（`send_to_channel`/note/historyScope/结果回流、管理权限与 `channel_cancel`）、`:699-758`（`channel_reply` 与 person-started 管理限制）、`:760-830`（频道 lane/turn 限制/资源锁/等待原因/屏幕捕获权限）、`:864-907`（频道 side threads）、`:910-1000`（上下文预算/摘要/分页/isolated memory/频道文件夹与 provider 边界）。
- `docs/openbot-mcp.md:69-86`（MCP Channels/跨服务器委托与限制）。
- `packages/contracts/src/ipc-chat-channels.ts:9-45,150-315,461-506,785-823`（频道/任务/命令/控制/资产/历史 scope/许可校验）。
- `packages/contracts/src/ipc-queue.ts:8-16,35-77,131-250`（队列状态、消息/投递字段、工作 hold/频道任务等待原因）。
- `packages/contracts/src/ipc-conversation-messages.ts:256,357,365-366`（回复引用、reaction/reactions）。
- `packages/contracts/src/ipc-agent-tasks.ts:16`（`AGENT_TASK_LIMIT_DEFAULT=4`）。
- `src/backend/migrations/0018-channels.ts:7-50`（频道/消息/任务/分配/上下文/摘要/已读 SQLite 表）。
- `src/backend/migrations/0008-baseline.ts:176-218`（mailbox 消息/投递/队列状态/反应/附件投影表）。
- `src/backend/channel-store.ts:1912-1970`（`commit` 事务/幂等/投影）、`:2280-2285`（`update`）、`:2247-2277`（摘要重置）、`:565-1160` 内查询/汇总（任务、摘要、频道读）。
- `src/backend/channel-service.ts:969-1100`（save/archive/restore/retry/limits）、`:1101-1355`（send/request、路由/续接）、`:1371-1410`（stop/resume/reassign/cancel）、`:1502-1556`（handoff/附件提交）、`:2914-2916,3305`（unexpectedStop 写入/上报）、`:4780-5018`（channel tool 校验/assign/transfer）、`:5725-5930`（任务状态/依赖/取消/终止辅助）。
- `src/backend/channel-tools.ts:13-160`（频道工具 schema 与 person-only 描述）。
- `src/backend/channel-replies.ts:4-82`（reply task 限制/回复 prompt）。
- `src/backend/channel-request-returns.ts:37,123,186,256`（向发起 Agent 回流任务结果）。
- `src/backend/channel-history.ts:51-83,274-320,511-553`（上下文/摘要/分页预算与 `ChannelHistory`）。
- `src/backend/channel-history-scope.ts:13,35-167`（`CHANNEL_HISTORY_SCAN_LIMIT`、scope 解析/过滤）。
- `src/backend/mailbox-store.ts:581-583`（`channelLane`）、`:1400-1480`（频道附件提交/回退）、`:3540-3557,3756-3760,7349-7355`（FIFO 顺序/选择）、`:5825-5870`（reorder + 回滚）、`:5976-6080`（restoreQueued/requeue）、`:691-747`（初始化/加载/清理）、`:463,564,7361,7525-7616`（`pausedAgentIds` 状态）。
- `src/backend/database/mailbox-projection.ts:220-335,455-460`（队列/消息/反应投影读写与 `paused` 行）。
- `src/backend/agent/queue-controls.ts:85-98,114-258,261-360`（cancel/edit/update/reorder/steer）。
- `src/backend/agent/drain-scheduler.ts:562-585,632,770-783,1179-1217,2380-2440`（lane 恢复、频道 turn 限制、重启/interrupted）。
- `src/backend/agent/workspace-sandbox.ts:35-50`（`withFoldersOfChannel`/`effectiveAgentFolders`）。
- `src/backend/agent/thread-lifecycle.ts:1554-1566`（`withThreadFolders`）。
- `src/backend/agent-service.ts:13789-13830`（`setMessageReaction`）。
- `src/backend/openbot-tools.ts:1022-1052`（`react_to_user_message`、`send_message` schema）。
- `src/backend/agent/openbot-tool-router.ts:3481-3482`（频道任务内 `send_message` 路由限制）。
- `src/backend/agent/channel-agent-tools.ts`、`src/backend/agent/channel-management.ts`（频道管理工具/权限相关）。
- `packages/team-client/src/channel-notifications.ts:30-118`（频道回复/停止失败通知）。
- `docs/architecture/agents.md`（队列/恢复/定时任务等背景；本轮仅作交叉参考）。
- `ANALYTICS.md:188`（`queue_wait_ms` 等队列等待指标说明）。

### COAX（当前 `dev1`）

- `docs/design/todo/2027-01-01-coax-master-worker-baseline.md`（§0 结论、§3 实现基线、§4 缺口 G1–G15、§3.5 通知 pending/ack、§3.6 权限缺口、§3.8 生命周期）。
- `docs/design/done/2027-01-01-git-worktree-task-routing-todo.md`（D-1 只建空目录、P0/P1/P2 设计）。
- `desktop/Coax.Desktop/Services/MasterWorker/MasterWorkerStore.cs:5-44,67,315,537,642,657-683,722-731`。
- `desktop/Coax.Desktop/Services/MasterWorker/MasterWorkerCoordinator.cs:62-249`（`WorkerNotice`、`Enqueue`、`PeekPending`、`AckUpTo`、`WaitAsync`）。
- `desktop/Coax.Desktop/ViewModels/MainWindowViewModel.MasterWorker.cs:117,255,289,436,462,548,576,644-704,706-725`。
- `desktop/Coax.Desktop/Services/McpBridge.cs:683-698`；`Services/McpPolicy.cs:30`；`ViewModels/SessionController.cs:191-192`；`ViewModels/MainWindowViewModel.Agent.cs:848-863,1916-1971`；`Services/ProcessBudget.cs:30`。
- `docs/design/todo/2027-01-01-cursor-multi-agent-vs-coax-master-worker.md`（Cursor 对比结论与优先级基线）。
