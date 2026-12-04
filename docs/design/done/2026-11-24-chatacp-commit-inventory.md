# ChatACP 最近提交清单（取数 2026-12-01）

- 源码仓库：`D:\SDK\ChatACP`
- 取数时 HEAD：`02541bb`（2026-12-01 20:46 +0800）
- 上一轮台账记录的 HEAD：`49ea2a0`（2026-11-23 15:30 +0800）
- 结论：台账之后新增 **2 笔**提交（`9ce8aab`、`02541bb`），HEAD 已从 `49ea2a0` 前进到 `02541bb`
- 安装引用：`C:\Users\Administrator\.vscode\extensions\chatacp.chatacp-0.24.6`，`package.json` 版本 `0.24.6`；`dist/extension.js` 中存在 `orchestratorStatus`、`revisionSeq`、`waitForUserTurn` 字面量，不存在 `replayStatuses`，与 `02541bb` 的改动方向一致
- 本文只做只读分析，未修改 ChatACP 与 COAX 的任何源码

文件名按任务指定为 `2026-11-24`；实际取到 2026-12-01 的 `02541bb`。

口径：提交标题/正文取自 `git show -s --format=%B`，改动面取自 `git show --stat` / `--numstat` / `--name-only`，
功能细节取自 `git show <hash> -- <path>` 的实际 diff 与新增文件正文。提交说明里的测试结论按「提交说明声明」记录，本轮未复跑。
文档末尾附全部关键命令，便于复核。

---

## 一、总览

功能域标签：`leader`（共享实例）、`编排`（任务编排/主任务直发）、`工具与图片`、`记忆与压缩`、
`预算与渲染`、`会话与终端`、`音乐`、`其他`。

| # | hash | 日期 | 功能域 | 标题 | 文件数 | 增删 | 台账覆盖 |
|---|------|------|--------|------|--------|------|----------|
| 1 | `02541bb` | 2026-12-01 | 编排（主任务微调 + 复核） | feat(orchestrator): 编排中用户补充并入主任务；复核 FAIL 锚点丢失仍开启 Goal | 37 | +2111 / −279 | **未覆盖** |
| 2 | `9ce8aab` | 2026-11-26 | 编排（UI 与复核判定） | feat(orchestrator): 取消独立状态气泡，编排状态并入 Goal/Plan 面板 | 18 | +613 / −531 | **未覆盖** |
| 3 | `49ea2a0` | 2026-11-23 | 其他（测试/文档脱敏） | chore: 脱敏 leader 相关测试与设计文档中的本机用户名 | 2 | +8 / −5 | 已覆盖（台账 #1，不适用） |
| 4 | `1ee6baf` | 2026-11-23 | leader + 编排 | feat(leader+orchestrator): Grok 共享 leader 实例 + 编排主任务直发 Primary | 71 | +10510 / −1127 | 已覆盖（F-LDR-* / F-ORC-1~3 / F-WRK-1 / F-TRM-1） |
| 5 | `db35ad9` | 2026-11-20 | 编排 | feat: 任务编排助手 MVP（Ctrl+Shift+Enter 规划 → 工作流 → Goal 核对） | 31 | +5892 / −48 | 已覆盖（F-ORC-4~10） |
| 6 | `f9595c6` | 2026-11-19 | 会话与终端 + 记忆 | fix: 内置 MCP 握手超时自愈 + 终端 PTY 跨会话按 cwd 复用 + 压缩记忆提示词改中文 | 8 | +754 / −40 | 已覆盖（F-MCP-1/2、F-PTY-1、F-MEM-1） |
| 7 | `15ee8df` | 2026-11-17 | 记忆与压缩 | feat: Grok compaction summary card + compaction memory digest | 22 | +2599 / −935 | 已覆盖（F-CMP-1~5） |
| 8 | `22cb200` | 2026-11-14 | 预算与渲染 | feat(exthost): 扩展宿主内存预算治理（P0/P1/P2）+ 回合末 JSON 卡片 | 60 | +5245 / −276 | 已覆盖（F-BUD-*、F-JSON-1、F-TOOL-2/3） |
| 9 | `93fef63` | 2026-11-13 | 工具与图片 + 编排 UI | feat(view_image+review-loop): 图片读取引导 view_image、默认 raw；Goal/Plan 面板开关与灰色取消态 | 21 | +567 / −149 | 已覆盖（F-VI-*、F-GOAL-1） |
| 10 | `959f723` | 2026-11-11 | 音乐 + 日志 | feat(music): 音乐面板 + 中央 mpv daemon；日志改文件镜像并移除崩溃辅助内存记录 | 108 | +32295 / −673 | 已覆盖（F-MUS-1~3、F-LOG-1/2） |

「已覆盖」以 `docs\design\2026-11-20-chatacp-latest-commits-parity.md` 第四节的实际编号条目为判据，不代表该能力已在 COAX 实现。

---

## 二、逐条记录

### 1. `02541bb` 编排中用户补充并入主任务；复核 FAIL 锚点丢失仍开启 Goal

- 提交：`02541bb6f25da6311dc4c448c25792c4fb5a9cae` · 2026-12-01 20:46:56 +0800
- 功能域：编排（主任务微调、复核回路）+ 次要：worker 步骤微调、文件打开/diff
- 规模：37 个文件（测试 17、文档 1、源码/配置 19），+2111 / −279

改动文件（按目录分组）：

| 分组 | 文件 |
|------|------|
| 编排 | `src/acp-module/orchestrator/orchestratorService.ts`（+253/−105）、`sessionContext.ts`（新增 +90）、`planCompiler.ts`、`planner.ts` |
| 会话 | `src/acp-module/chat/sessionController.ts`（+77/−4）、`transcriptMirror.ts`（+11） |
| 编辑守卫 | `src/acp-module/edits/editTracker.ts`、`writeGuard.ts` |
| UI / 文件定位 | `src/acp-module/ui/sidebarProvider.ts`（+234/−63）、`fileRef.ts`（+90/−2）、`diffBaseline.ts`（新增 +54） |
| worker | `workerService.ts`（+137/−14）、`workerPanel.ts`（+140/−25）、`workflowDispatch.ts`、`workflowHost.ts`、`reviewLoopService.ts` |
| 接线/前端 | `src/acp-module/index.ts`、`webview-ui/src/chat/components/Transcript.tsx`、`next.css` |
| 测试 | 17 个，含 `orchestratorService`、`orchestratorSessionContext`、`workerWorkflowRevision`、`workflowHostCancel`、`diffBaseline`、`sidebarOpenDiff`、`fileRef`、`writeGuard`、`editTracker`、`orchestratorPanelReplay` |
| 文档 | `docs/design/2026-11-23-orchestrator-primary-direct.md`（+11/−6） |

改动要点：

1. 执行/复核阶段的普通用户发送从「接管」改为「微调」。`OrchestratorService.onUserSend` 只在 `planning` 仍走
   `cancelPlan(..., 'USER_TOOK_OVER')`；`running` / `reviewing` 时累计 `plan.revisionSeq`、把逐字文本压入
   `plan.revisionTexts`（单条 4000 字符、最多保留 8 条），取消在途 Primary 回合或 reviewer lease，不取消计划、不改 `plan.goal`。
2. 采纳回路：`adoptPrimaryRevisions()` 调 `primary.waitForUserTurn(afterTurnId)` 等下一真实用户回合，成功后用
   `mergePrimaryText()` 把文本并入主任务结果（合计上限 `PRIMARY_TEXT_MAX_CHARS = 24000`，保留最新段），最多 4 次
   （`MAX_PLAN_REVISIONS`）；复核前再走 `adoptBeforeReview()`，复核回合被用户取消时最多重新送审 2 轮（`MAX_REVIEW_REVISIONS`）。
3. `SessionController` 新增 `currentTurnId()`、`waitForUserTurn()`、`lastUserTurn` 与 `userTurnWaiters`，只把
   `promptKind === 'user'` 的回合结束快照分发给等待者；`runPrimaryTask()` 返回值增加 `turnId`，供编排记录基线。
4. 复核 FAIL 顺序固定为「先 arm Goal，再注入修复要求」：`armAssistantGoal()` 返回 boolean，`plan.detail` 按实际结果写成
   「已开启本计划 Goal 并注入修复要求」/「已注入修复要求（Goal 未开启，见日志）」。`setAssistantGoal` 的锚点不再作为门：
   `PrimaryTranscriptMirror.findUserRecord()` 先查真实用户 sidecar 再查环形窗口，两处都没有就丢弃锚点、照常开启 Goal。
5. 新增 `orchestrator/sessionContext.ts`：`buildSessionContext()` 把 transcript 镜像尾部压成确定性摘要
   （总预算 `SESSION_CONTEXT_MAX_CHARS = 6000`、单条 900 字符，跳过触发锚点），`sessionContextBlock()` 输出统一
   「## 当前会话上下文」块，供 planner、Rhai 编译与 `review-input.md` 使用；`OrchestrateRequest` 增加可选 `sessionContext`。
6. worker 步骤同构支持微调：`sendAndWait()` 增加 `workflowTurn`，`sendFromUi` 在 `workflowWait` 时把文本压入
   `revisionQueue` 并在忙时 `cancelActive({ silent: true })`（最多 4 次续回合）；`workflowHost` 把「显式取消且无替换回合」
   记为步骤 `error`（`cancelled by user`），不再当作「done 但无输出」。
7. 文件点击与 diff 补齐：新增 `ui/diffBaseline.ts` 的 `resolveDiffBefore()`（顺序：EditTracker 精确 before → 宿主交给
   agent 的 snapshot 基线 → 空），sidebar 与 Workers 面板的 `openDiff` 一律打开 `Before ↔ Current` diff；
   `fileRef.ts` 增加 `fileUrlToFsPath()` 与 `matchRecordedFsPath()`（用 fs bridge 真实读/写过的绝对路径直接命中）；
   `EditTracker.get()` 在 Windows 下大小写折叠；`SnapshotStore` 增加可选 `keys()` 保留原始路径；worker 新增
   `writeBaselines` / `getWriteBaseline()` / `listBridgeFsPaths()`。
8. 面板回放改为只回放当前活动计划：删除 `replayStatuses()`（不再从历史 `plan.json` 重建），改 `currentStatus()`，
   `loadSession` 后旧会话的计划卡片不会回到 Goal/Plan 面板。

协议 / 数据结构：`OrchestrateRequest.sessionContext`、`OrchestratorPrimaryPort.setAssistantGoal → boolean`、
`currentTurnId` / `waitForUserTurn`、worker `sendAndWait({ workflowTurn })`、`WorkerSlot.writeBaselines`、
`SnapshotStore.keys()`；`ActivePlan` 增加 `sessionContext` / `turnBaseline` / `revisionSeq` / `revisionApplied` /
`revisionTexts` / `lastUserTurnId`（仅内存状态，`PlanFile` 未新增这些字段）。

台账对应：**无**（见第三节）。

---

### 2. `9ce8aab` 取消独立状态气泡，编排状态并入 Goal/Plan 面板

- 提交：`9ce8aab816f33a580afc23dcc00cd8c4a81bd34d` · 2026-11-26 10:44:29 +0800
- 功能域：编排（状态呈现与复核判定）
- 规模：18 个文件（测试 4、文档 3、源码 11），+613 / −531

改动文件：

| 分组 | 文件 |
|------|------|
| 宿主 | `src/acp-module/orchestrator/orchestratorService.ts`（+68/−59）、`planCompiler.ts`、`planner.ts` |
| 协议/接线 | `src/acp-module/ui/protocol.ts`、`ui/sidebarProvider.ts`、`chat/sessionController.ts`、`index.ts` |
| 复核 | `src/acp-module/workers/reviewLoopService.ts`（+50/−9） |
| 前端 | `webview-ui/src/chat/chatStore.ts`（+27/−73）、`chat/components/Transcript.tsx`（+119/−103）、`next.css` |
| 测试/文档 | `orchestratorService.test.ts`、`reviewLoopService.test.ts`、`chatStore.test.ts`、`orchestratorPanel.test.tsx`（由 `orchestratorCard.test.tsx` 更名）；3 份设计文档 |

改动要点：

1. 宿主→webview 消息 `orchestratorCard` 改为 `orchestratorStatus` 单一快照：`OrchestratorCardState` 更名
   `OrchestratorStatusState`，从 `TRANSCRIPT_MUTATING_TYPES` 移除，不再 bump `messagesRevision`，也不再产生 transcript 行；
   `chatStore` 用独立字段 `orchestrator` 每次整条替换，`clearChat` / `historyReplay.active` 清空。
2. Goal/Plan 浮层新增「编排状态」分区（`Transcript.tsx` 的 `OrchestratorPanelSection`）：状态标签、`done/total` 进度、
   主任务与 worker 步骤、detail，以及规划期「直接交给 Primary / 取消编排」与运行期「停止编排」；
   `paused` 等用户决策态不显示 spinner（`ORCH_SPIN` 只含 planning/running/reviewing）；无 Goal/Plan 时面板标题回落为「任务编排」。
3. Primary 结算（成功或失败）立即 `writePlan()` + `postStatusFor()`，主任务行即时变为完成/失败，不等 workflow 通道结束；
   后台 worker 终态与复核 `reviewing` / `review_failed` 由订阅推送刷新。
4. `webview ready` 与 `historyReplay` 结束都推送 `replayStatuses()` 恢复面板；`replayStatuses()` 从 `plan.json` 重建主任务行与
   `review.state`，按 planId 升序推送。
5. 复核结论解析放宽：`requirementCheck` 每项接受 `requirement` 作为 `item` 别名；`p0/p1/p2` 的对象条目
   （`file` / `lines|line` / `issue|problem|summary` / `fix`）归一为一行字符串，避免结构化 P0 被丢弃；
   首轮复核提示词钉住 `{"item","met","evidence"}` 与「P0–P2 为字符串数组」。
6. 样式与测试同步：`orchestratorPanel.test.tsx` 覆盖后台完成刷新、`paused` 静止、回放清理、verdict 归一。

协议 / 数据结构：`HostToWebview` 成员 `orchestratorStatus`；`OrchestratorStatusState`
（`type/id/planId/status/goal/steps/detail/planPath/reportPath`）；webview `OrchestratorStatus` 类型。

台账对应：**无**（台账有 `F-ORC-10`「里程碑卡 + 快捷键」，但本条是「取消卡片、改面板分区」，属不同形态）。

---

### 3. `49ea2a0` 脱敏 leader 相关测试与设计文档中的本机用户名

- 提交：`49ea2a0` · 2026-11-23 15:30:40 +0800
- 功能域：其他（测试夹具与文档）
- 规模：2 个文件，+8 / −5

改动文件：`src/__tests__/leaderPipe.test.ts`、`docs/design/2026-11-20-grok-leader-shared-instance.md`。

改动要点：

1. `leaderPipe.test.ts` 的 golden 用例把本机用户名换成 `dev`，并据此重新推导 SipHash 管道名。
2. 设计文档里的 Rust 示例路径同步改为 `dev`。
3. 没有运行期代码改动，用户可见行为不变。

台账对应：台账 #1，标注「不适用」。

---

### 4. `1ee6baf` Grok 共享 leader 实例 + 编排主任务直发 Primary

- 提交：`1ee6baf` · 2026-11-23 15:27:01 +0800
- 功能域：leader（主域）+ 编排（主任务直发）
- 规模：71 个文件（测试 27、文档/配置 9、源码 35），+10510 / −1127

改动文件（关键项）：

| 分组 | 文件 |
|------|------|
| leader 新增 | `src/acp-module/acp/leaderPipe.ts`、`leaderDiscovery.ts`、`leaderTransport.ts`、`chat/leaderSessionClaim.ts` |
| ACP 改造 | `src/acp-module/acp/agent.ts`（+896）、`client.ts`（`attachDuplex`）、`types.ts` |
| 交互卡 | `chat/askHandler.ts`、`elicitationHandler.ts`、`permissionHandler.ts`、`grokAskUser.ts`、`grokExitPlanMode.ts` |
| 编排 | `orchestrator/orchestratorService.ts`、`planCompiler.ts`、`planner.ts`、`chat/sessionController.ts`、`index.ts` |
| worker/终端 | `workers/workerDuty.ts`、`workerService.ts`、`workflowDispatch.ts`、`workflowHost.ts`、`workflowService.ts`、`bridge/terminal.ts` |
| 配置/前端 | `src/shared/agentConfig.ts`、`agentConfigSchema.ts`、`ui/protocol.ts`、`webview-ui/src/chat/*`、`components/HistoryList.tsx` |
| 文档 | 新增 `docs/design/2026-11-20-grok-leader-shared-instance.md`、`2026-11-23-orchestrator-primary-direct.md`、`docs/AGENT_CONFIG.md`；`AGENTS.md` 精简 |

改动要点：

1. leader 管道发现与名称推导：`leaderPipe.ts` 按 Rust `Path::hash` + SipHash-1-3 推导 Windows pipe 名
   （`rustPathHashInput` / `rustPathHash64` / `leaderPipeName` / `leaderEndpointCandidates`），`leaderDiscovery.ts`
   负责 `leader list --json`（`parseLeaderList`）、detached 拉起（`leaderSpawnArgs`）与沙箱 profile 判定/回退
   （`resolveSandboxRequest` / `resolveSandboxProfile`）。
2. leader 传输：`leaderTransport.ts` 的 `LeaderTransport extends Duplex`、`encodeFrame` / `LeaderFrameDecoder`
   实现长度前缀帧，带连接/注册/ready 超时（`LEADER_PROTOCOL_VERSION = 1`、`DEFAULT_READY_TIMEOUT_MS = 120000`）；
   `AcpClient.attachDuplex()` 把双工流接入现有 JSON-RPC，且不进入 `globalAlive` / `taskkill` 的进程管理路径。
3. 跨窗口会话归属与重连：`LeaderSessionClaimStore` + `leaderClaimKey` / `compareTakeovers` / `makeWindowId`
   做接管仲裁（`TAKEOVER_WAIT_TIMEOUT_MS = 3000`），关窗 release；断线重连按 backoff + `initialize` + `session/load`
   重放，重放帧不触发 auto-wake。
4. 共享交互卡：permission / ask / exit_plan_mode 按 `toolCallId` 去重，`interaction_resolved` 本地关闭且不回第二次 JSON-RPC。
5. 编排主任务直发：主任务由 Primary 在主会话执行（`PromptKind 'orchestrator_task'`），次要任务 + 宿主合成 `design`
   步编译为 Rhai；双通道并行、独立失败，复核门复用 `WorkflowDispatch`，编排 run 支持 `runTimeoutMs` 覆盖（0 = 本次不限时）。
6. worker 角色抽象与终端：`workerDuty.ts` 定义 `designer / developer / reviewer` 角色与 `dutyCanServe` /
   `nextWorkerDutyHop`，合并 duty 服务双角色；`bridge/terminal.ts` 让 pwsh 透传原生退出码并修正 `wait_for_exit`。

协议 / 数据结构：leader 帧协议（长度前缀 + NDJSON）、claim 文件（`~/.chatacp/grok-leader/sessions`）、
`attachDuplex(duplex, { ownedProcess })`、`WorkerRole` / `WorkerDutyId`、`OrchestratorCardState`（`type: 'orchestratorCard'`）。

台账对应：`F-LDR-1`~`F-LDR-7`、`F-ORC-1`~`F-ORC-3`、`F-WRK-1`、`F-TRM-1`。

---

### 5. `db35ad9` 任务编排助手 MVP（Ctrl+Shift+Enter 规划 → 工作流 → Goal 核对）

- 提交：`db35ad9` · 2026-11-20 12:42:46 +0800
- 功能域：编排
- 规模：31 个文件（测试 9、文档/配置 3、源码 19），+5892 / −48

改动文件（关键项）：

| 分组 | 文件 |
|------|------|
| 新增编排模块 | `src/acp-module/orchestrator/orchestratorService.ts`（+793）、`planner.ts`（+744）、`planCompiler.ts`（+471）、`storeExcerpt.ts`（+143） |
| 接入 | `chat/sessionController.ts`（+248）、`chat/transcriptMirror.ts`、`index.ts`、`ui/protocol.ts`、`ui/sidebarProvider.ts`、`workers/reviewLoopService.ts`、`workers/workflowService.ts` |
| 配置 | `src/shared/agentConfig.ts`（`workers.orchestrator`）、`intelligence/validation/*` |
| 前端 | `webview-ui/src/chat/chatStore.ts`、`components/Composer.tsx`、`components/Transcript.tsx`、`lib/nextApi.ts`、`next.css` |
| 测试/文档 | 9 个测试（`orchestratorPlan/Planner/Service/Entry`、`workflowDetached`、`reviewLoopService`、`orchestratorCard`）；`docs/design/2026-11-19-task-orchestrator-mvp.md` |

改动要点：

1. 新增 `workers.orchestrator` 策略块：`enabled / llm / goalFromPlan / maxSteps / maxStoreChars / planTimeoutMs /
   requestTimeoutMs / keepPlans`，`llm` 缺省复用 `wci.llm`，不进 Agent Configuration 表单。
2. 规划 LLM：`planner.ts` 走 OpenAI 兼容 `/chat/completions`，附 `store.md` 限量摘录与 workers 快照；回包支持原样、
   ```json 代码块与平衡花括号，并确定性修复智能引号、单引号、未加引号键、尾随逗号、注释、`True/False/None`。
3. 有界重试与修复闭环：`MAX_PLAN_ATTEMPTS = 3`、`MAX_TRANSPORT_RETRIES = 2`，408/429/5xx 与网络错误指数退避
   （尊重 `Retry-After`），400/401/403/404/413/422 立即失败；语义校验 issues 回送模型修正；请求默认 10 分钟超时。
4. `planCompiler.ts` 校验计划契约并生成 Rhai，经 `WorkflowService.createDetached` 跑独立 run
   （`notifyPrimary:false` / `autoFocus:false`），终态只注入一次 Primary 汇总。
5. 入口 `SessionController.beginOrchestration`：记真实用户锚点 `u<turn>`（`opensTurn:false` 镜像不开回合），busy 时拒绝并
   恢复 Composer；运行期普通发送当时按接管处理。
6. ReviewLoop 助手 Goal：`ReviewTarget` 增加 `source / originText / planId / anchorMessageId`，`setAssistantGoal` 以真实锚点 arm，
   暂停/取消/重新启用语义与用户 Goal 一致；webview 增加里程碑卡片（步骤状态、取消、交接、停止）、Goal/Plan 合并列表与
   `Ctrl+Shift+Enter` 一次性触发。

协议 / 数据结构：`OrchestratorCardState`（`type: 'orchestratorCard'`、`steps[]`、`status`）、
`WebviewToHost { type: 'orchestratorAction', planId, action: 'cancel'|'handoff'|'stop' }`、`plan.json` 与 `workers.orchestrator` 配置。

台账对应：`F-ORC-4`~`F-ORC-10`（`F-ORC-9` 为助手 Goal）。

---

### 6. `f9595c6` 内置 MCP 握手超时自愈 + 终端 PTY 跨会话按 cwd 复用 + 压缩记忆提示词改中文

- 提交：`f9595c6` · 2026-11-19 11:04:41 +0800
- 功能域：会话与终端 + 记忆（提示词）
- 规模：8 个文件（测试 3、文档 1、源码/技能文档 4），+754 / −40

改动文件：`src/acp-module/acp/agent.ts`（+241）、`src/acp-module/bridge/terminal.ts`（+161）、
`src/acp-module/chat/compactionDigest.ts`、`src/__tests__/agentBuiltinMcpRecovery.test.ts`（新增）、
`src/__tests__/terminal.test.ts`、`src/__tests__/compactionDigest.test.ts`、
`.agents/skills/chatacp-host-context/SKILL.md`、`docs/design/2026-08-14-dsh-core-acp.md`。

改动要点：

1. 内置 `chatacp-*` HTTP MCP 在 `session/new` / `session/load` 的 `_meta.mcpConfig` 中带
   `startupTimeoutMs: 90000`，吸收宿主启动期卡顿。
2. 握手下失败记入 `server_status`；`/health` 恢复后经 `x.ai/session/update_mcp_servers` 只重发开户时失败的 server，
   并加 `X-ChatACP-Retry` 击穿配置 diff；探测 20 次与重注册 2 次分开计数，避免无限重试。
3. `TerminalBridge` 池化键由 sessionId 改为规范化 cwd（`poolKey` / `normalizeCwdKey`），退出/取消/释放立即
   `freeSlot`（幂等）；空闲壳 30 分钟 TTL、每 cwd 1 个、全局 6 个，5 分钟清扫 + 会话关闭 `trimIdle`；tab 名带子目录后缀。
4. `compactionDigest` 的摘要提示词与超长重写改中文，明确沉淀「Agent 在本仓库的工作流」。
5. 提交说明声明 `agentBuiltinMcpRecovery(8) + terminal(51) + compactionDigest(13)` 共 72 通过（未复跑）。

协议 / 数据结构：`_meta.mcpConfig.<server>.startupTimeoutMs`、`x.ai/session/update_mcp_servers` 重注册请求、
终端池键（规范化 cwd）与 `ManagedTerminal` 空闲槽元数据。

台账对应：`F-MCP-1`、`F-MCP-2`、`F-PTY-1`、`F-MEM-1`。

---

### 7. `15ee8df` Grok compaction summary card + compaction memory digest

- 提交：`15ee8df` · 2026-11-17 20:35:37 +0800
- 功能域：记忆与压缩（+ 会话磁盘）
- 规模：22 个文件（测试 6、源码/技能文档 16），+2599 / −935

改动文件（关键项）：

| 分组 | 文件 |
|------|------|
| 新增 | `src/acp-module/chat/compactionCard.ts`（+399）、`chat/compactionDigest.ts`（+565）、`chat/fileLock.ts`（+60） |
| 会话/协议 | `chat/sessionController.ts`（+182）、`acp/grokSessionDisk.ts`、`acp/mcpServers.ts`、`ui/protocol.ts`、`mcp/toolSchemas.ts` |
| 退役 | `src/acp-module/wci/memory.ts`（−273）、`workers/hostContextHttp.ts` 收窄（−235）、`media/mcp/context-mcp.mjs`（−247）、`acp-extensions/extensions/dsh/plugins/host-tools.mjs` |
| 前端 | `webview-ui/src/chat/chatStore.ts`、`chat/components/Transcript.tsx`、`next.css`、`compactionCard.test.tsx` |

改动要点：

1. transcript 新增 `compactionCard`：监听 `auto_compact_completed`，卡头显示 token 增减与耗时，卡片正文从会话磁盘
   checkpoint 读取（grok 1.0.62 不经 ACP 发摘要）；先 post pending 占住流顺序，同 id upsert，带 stale-session 守卫。
2. 每次压缩向 `.vscode/.wci/memory/compactions.md` 追加一条记录（WCI 关闭也可用）；超过 10 条时经共享 `wci.llm`
   把日志合并进 `store.md`，用 advisory 文件锁（`LOG_LOCK_WAIT_MS = 2000`、`LOG_LOCK_STALE_MS = 30000`），
   模型失败或合并后仍超上限则不写。
3. 退役 `.vscode/.wci/memory/store.json`：删除 `wci/memory.ts`，`host_context` 收窄为 snapshot-only，
   去掉 `memory_search` / `memory_checkpoint`，同步 tool schema、context-mcp、dsh host-tools 与 HTTP `/call` 路径。
4. `grokSessionDisk` 新增 `findGrokSessionDir` 等 checkpoint 定位函数，复用 cwd 编码探测。
5. 提交说明声明新增/更新 compaction 卡、digest、file lock、host intelligence、worker MCP ask 与 webview 渲染用例（未复跑）。

协议 / 数据结构：`compactionCard` transcript 记录、`compactions.md` 条目格式、`store.md` 合并上限
（`COMPACTION_STORE_TARGET_CHARS = 100000`、`COMPACTION_STORE_MAX_CHARS = 200000`）、`findGrokSessionDir` 的 cwd 编码。

台账对应：`F-CMP-1`~`F-CMP-5`（台账把 `F-CMP-5` 定义为「退役 `store.json` / 收窄 `host_context`」，与本条一致）。

---

### 8. `22cb200` 扩展宿主内存预算治理（P0/P1/P2）+ 回合末 JSON 卡片

- 提交：`22cb200` · 2026-11-14 18:29:16 +0800
- 功能域：预算与渲染
- 规模：60 个文件（测试 23、文档/配置 3、源码 34），+5245 / −276

改动文件（关键项）：

| 分组 | 文件 |
|------|------|
| 新增共享模块 | `src/shared/httpBody.ts`、`src/shared/imageLimits.ts`、`src/shared/streamText.ts` |
| 宿主 | `src/acp-module/acp/client.ts`（+249）、`acp/agent.ts`、`acp/promptBuilder.ts`、`chat/sessionController.ts`（+348）、`chat/toolUi.ts`、`edits/editTracker.ts`、`edits/writeGuard.ts`、`bridge/terminal.ts`、`bridge/browser.ts`、`bridge/fs.ts`、`mcp/streamableHttp.ts`、`workers/workerMcpBridge.ts`、`workers/workerService.ts` |
| 前端 | `webview-ui/src/chat/chatStore.ts`、`components/Cards.tsx`、`components/Composer.tsx`、`components/Transcript.tsx`、`lib/imageThumb.ts`、`jsonCard.ts`、`next.css` |
| 文档 | 新增 `docs/design/2026-11-14-exthost-memory-budget.md`（607 行） |

改动要点：

1. P0 预算：附图合计 16 MiB 闸门（`MAX_TOTAL_IMAGE_BYTES`）与回显瘦身（宿主只回 thumb/bytes，被拒时按
   `restoreComposer` 回填草稿与图片）；ACP stdout 加 32 Mi 字符单行硬顶并按顶层 id 归属；MCP / worker bridge / browser
   守护进程的请求与响应体统一经 `httpBody.ts` 有界（默认请求体 8 MiB）。
2. P1 预算：`snapshotStore` 改字符 LRU（超大单条不存但保留旧基线）、`EditTracker` 加折叠预算（folded 行仍列出、Undo 不可用）、
   `lastPlanTextByAgent` 按回合清空、terminal tombstone 64 条 + LRU + 头尾裁剪、镜像 ceiling 收紧并告警一次。
3. P2 预算：流式正文改 `StreamText` 分片累积（回合/子代理/worker，超界可见标记，
   `STREAM_TEXT_MAX_CHARS = 8 MiB`、worker 消息 2 MiB）；工具明细只发 `detailSections`、源头按槽位截断、
   update 未变化不再重发；三个 O(1) 计数挂进 `[acp] -> session/prompt` 行。
4. 附带回合末 JSON 卡片（YAML 形状树 + 单图标复制）、webview 附件缩略图、`dshSessionDisk` 测试的 `DSH_HOME` 隔离。
5. 设计文档给出上界总表与复核阶段缺陷清单。

协议 / 数据结构：`httpBody.readRequestBody/readResponseBody`、`imageLimits.imagesTotalRawBytes`、`StreamText`、
`toolLine.detailSections`、terminal tombstone 记录、`jsonCard` 前端记录。

台账对应：`F-BUD-1`~`F-BUD-9`、`F-JSON-1`、`F-TOOL-2`、`F-TOOL-3`、`F-TRM-2`（tombstone 与 `F-BUD-6` 同源）。

---

### 9. `93fef63` 图片读取引导 view_image、默认 raw；Goal/Plan 面板开关与灰色取消态

- 提交：`93fef63` · 2026-11-13 17:28:46 +0800
- 功能域：工具与图片 + 编排 UI
- 规模：21 个文件（测试 4、文档/配置 2、源码 15），+567 / −149

改动文件（关键项）：`src/acp-module/bridge/viewImage.ts`、`bridge/fs.ts`、`bridge/imageFs.ts`（新增）、
`mcp/toolSchemas.ts`、`acp/agent.ts`、`workers/reviewLoopService.ts`、`workers/workerMcpBridge.ts`、
`ui/protocol.ts`、`src/shared/agentConfig.ts`、`agentConfigSchema.ts`、
`webview-ui/src/chat/components/Transcript.tsx`、`next.css`、`media/mcp/tools-mcp.mjs`、dsh host-tools 与文档。

改动要点：

1. `view_image` 默认模式改为 `raw`：`viewImageContent()` 在 `mode` 省略或未知时返回 MCP image content block，
   调用模型须为多模态；PDF 输入仍默认 `ocr`；显式 `ocr` / `llm` 行为不变；`llm` 未配置或调用失败回退 `raw` 并附说明。
2. `read_file` 先按扩展名拒绝图片，ACP 图片读取改回引导文案指向 `view_image`；`limit=0` 的存在性探测不再返回像素。
3. Goal/Plan 悬浮面板统一 section header + checklist 行；Goal 行可点击开关：`active/done → cancelled`（灰色），
   `paused/cancelled → 重新启用`，去掉行尾动作字。
4. Goal 取消后保留灰色状态而非消失，消息气泡同步灰化；仅会话/agent 切换时才真正清除目标。
5. `toolSchemas`、`media/mcp`、dsh overlay、`AGENTS.md` / `REPO_RULES.md` / skill 文档同步默认模式说明。

协议 / 数据结构：`view_image` 的 `mode: 'ocr'|'llm'|'raw'` 语义与默认值、`ReviewLoopUiState` 的
Goal 状态（active/paused/done/cancelled）、`toolSchemas` 描述文本。

台账对应：`F-VI-1`~`F-VI-5`、`F-GOAL-1`。

---

### 10. `959f723` 音乐面板 + 中央 mpv daemon；日志改文件镜像并移除崩溃辅助内存记录

- 提交：`959f723` · 2026-11-11 15:15:38 +0800
- 功能域：音乐（+ 日志）
- 规模：108 个文件（测试 36、文档/配置 8、源码/资源 64），+32295 / −673

改动文件（关键项）：

| 分组 | 文件 |
|------|------|
| 音乐模块 | `src/acp-module/music/` 新增 40 个文件：`musicPanel.ts`、`playbackService.ts`、`searchHistory.ts`、`playQueue.ts`、`playlistStore.ts`、`localLibrary.ts`、`downloadManager.ts`、`lyricParser.ts` / `lyricLink.ts`、`streamServer.ts`、`browserLogin.ts`、`ytdlp.ts`、`platforms/bilibili.ts` / `youtube.ts` / `lyrics.ts`、`plugins/*`、`daemon/*`（`musicDaemon.ts`、`mpvHost.ts`、`mpvEnsure.ts`）、`daemonClient.ts` |
| webview/资源 | `media/acp-music/music-panel.{html,js,css}`、`music-engine.{html,js}`、`esbuild.config.js`、`package.json` / `package.nls*.json` |
| 日志 | `src/shared/log.ts`（`addLogFileMirror`）、移除 `src/shared/memoryLog.ts` 及其接线（`inspectorSnapshot.ts`、`inspectorPanel.ts`、webview 心跳） |
| 测试/文档 | `src/__tests__/music/*` 30+ 套件、`logFileMirror.test.ts`；`docs/design/2026-11-07-music-central-daemon.md`、`2026-11-09-music-mfd-gap-alignment.md` |

改动要点：

1. 新增完整音乐子系统：Bilibili / YouTube（innertube + yt-dlp）搜索与取流、系统浏览器登录态（CDP / cookies.txt）、
   yt-dlp 自动下载、loopback 流服务、播放编排。
2. 中央 mpv daemon：`daemonClient.ts` + `daemon/*`，单实例跨窗口同步 display / pause / seek / volume；另有歌词解析/匹配/
   手动关联与偏移、队列/歌单/历史/本地库/下载队列、MusicFree 插件宿主（独立 `dist/music-plugin-host.js`）与状态栏歌词。
3. 新增 webview 面板 `media/acp-music/`（搜索/正在播放/歌单/历史/下载/本地/设置/账号），esbuild 增加 `music-daemon` 与
   `music-plugin-host` 入口，`package.json` 增加 `chatacp.music.show` 命令与激活事件，`agents.json` 增加顶层 `music` 块。
4. 插件宿主依赖只进 devDependencies，主扩展运行时不新增依赖；vsce 打包快照补 7 个新产物。
5. 日志：`addLogFileMirror` 按行过滤把面板行镜像到文件，music 把含 `[music` 的行写入 `~/.chatacp/music/chatacp-music.log`。
6. 移除崩溃辅助内存记录：删除 `memoryLog.ts` 与宿主三处 `memorySample` 接线、webview 心跳与协议类型；
   另修 `inspectorSnapshot` 两处 brand cast。提交说明声明 tsc 0 错、主仓 2305 用例与 webview 422 用例全绿（未复跑）。

协议 / 数据结构：`agents.json` 顶层 `music` 块（`enabled/cacheDir/defaultQuality/statusBar/maxCacheBytes/
fetchTimeoutMs/youtubeBackend/ytdlpPath/ytdlpCookiesFile`）、daemon IPC 命令、music 面板消息协议、
`addLogFileMirror(path, filter)`。

台账对应：`F-MUS-1`~`F-MUS-3`、`F-LOG-1`、`F-LOG-2`。

---

## 三、台账未覆盖的提交（本轮重点）

判据：`docs\design\2026-11-20-chatacp-latest-commits-parity.md` 的提交清单覆盖 `c794d6d` 到 `49ea2a0` 共 20 笔
（#1 即 `49ea2a0`），第四节编号从 `F-LDR-*` 到 `F-LOG-*`。与之比对，**`9ce8aab` 与 `02541bb` 没有对应条目**。

| hash | 台账状态 | 为什么没覆盖 | 新增能力（摘要） |
|------|----------|--------------|------------------|
| `9ce8aab` | 无条目 | 提交时间晚于台账取数（台账最后覆盖 `49ea2a0`） | 编排状态从 transcript 卡片改为 Goal/Plan 面板单快照；Primary 结算即时刷新；复核 verdict 归一化 |
| `02541bb` | 无条目 | 同上，且是取数时 HEAD | 编排中用户补充按 fine-tuning 并入主任务；复核 FAIL 锚点丢失仍开 Goal；会话上下文摘要；worker 步骤续回合；点击 diff 的基线回退；历史计划不再回放 |

### 3.1 `9ce8aab` 的新增点（逐项）

1. 消息契约改名与语义变化：`orchestratorCard` → `orchestratorStatus`；后者不进 `TRANSCRIPT_MUTATING_TYPES`、
   不 bump `messagesRevision`、不产生 transcript 行（`protocol.ts` / `sessionController.ts` / `chatStore.ts`）。
2. Goal/Plan 面板新增「编排状态」分区与折叠 pill 进度/spinner（`Transcript.tsx` 的 `OrchestratorPanelSection`、
   `next.css`），覆盖空 transcript 与 `paused` 静止态。
3. Primary 结算（成功/失败）立即 `writePlan` + `postStatusFor`，主任务行即时完成/失败（`orchestratorService.ts`）。
4. 回放改为 `replayStatuses()` + `pushOrchestratorStatus()`，并在 `webview ready` 与 `historyReplay` 结束两处推送；
   `historyReplay.active` 清空旧快照。
5. 复核判定容错：`parseVerdict` 接受 `requirement` 别名；`asAdviceList` 把 `p0/p1/p2` 的对象条目压成一行；
   `buildReviewerPrompt` 钉住 `item/met/evidence` 与字符串数组。

### 3.2 `02541bb` 的新增点（逐项）

1. 编排微调语义：规划期仍是接管；`running` / `reviewing` 的用户发送登记 `revisionSeq` / `revisionTexts`，
   只取消在途回合（`orchestratorService.onUserSend`）。
2. 主任务结果采纳：`adoptPrimaryRevisions()` + `waitForUserTurn()` + `mergePrimaryText()`，上限 4 次、24000 字符；
   `SessionController.lastUserTurn` / `userTurnWaiters` / `currentTurnId()`。
3. 复核微调：取消 reviewer 回合后 `adoptBeforeReview()` 重建材料并重新送审，最多 2 轮（`MAX_REVIEW_REVISIONS`）。
4. FAIL 顺序与锚点：`armAssistantGoal()` 先 arm 再注入；`setAssistantGoal` 返回 boolean；
   `findUserRecord()` 先 sidecar 再环形；锚点丢失仍开启 Goal（`reviewLoopService.ts` / `transcriptMirror.ts`）。
5. 会话上下文摘要：`orchestrator/sessionContext.ts`（`buildSessionContext` / `sessionContextBlock`，6000 字符预算、
   单条 900），进入 planner、Rhai 编译与 `review-input.md`。
6. worker 步骤续回合：`workflowTurn` / `revisionQueue` / `MAX_WORKER_REVISIONS = 4` / `cancelActive({ silent: true })`；
   `workflowHost` 把无替换回合的取消记为步骤 `error`。
7. 点击 diff 基线：`ui/diffBaseline.ts` 的 `resolveDiffBefore()`；sidebar 与 Workers 面板 `openDiff` 不再退化成普通打开。
8. 文件路径命中：`fileUrlToFsPath()`（`file://` / UNC）、`matchRecordedFsPath()`（fs bridge 真实路径优先）、
   Windows 大小写折叠（`EditTracker.get`）、`SnapshotStore.keys()` 原始路径。
9. worker 写基线与路径枚举：`WorkerSlot.writeBaselines`、`getWriteBaseline()`、`listBridgeFsPaths()`（最多 16 条/槽、
   单条 4 MiB）。
10. 回放策略反转：删除 `replayStatuses()`，改 `currentStatus()`；`loadSession` 后不回放历史 `plan.json`。

### 3.3 建议新增的台账编号（待台账维护者确认）

| 建议编号 | 能力 | 主要落点 |
|----------|------|----------|
| `F-ORC-11` | 编排状态并入 Goal/Plan 面板（单快照，不进 transcript） | `protocol.ts` `orchestratorStatus`、`Transcript.tsx` `OrchestratorPanelSection`、`chatStore.orchestrator` |
| `F-ORC-12` | Primary 结算即时刷新 + 后台 worker/复核状态推送 | `orchestratorService.postStatusFor`、`subscribeProgress` |
| `F-ORC-13` | 复核 verdict 容错（`requirement` 别名、P0–P2 对象归一、提示词钉 key） | `reviewLoopService.parseVerdict` / `asAdviceList` / `buildReviewerPrompt` |
| `F-ORC-14` | 编排中用户补充按微调并入主任务（4 次 / 24000 字符） | `orchestratorService.onUserSend` / `adoptPrimaryRevisions` / `mergePrimaryText`、`SessionController.waitForUserTurn` |
| `F-ORC-15` | 复核回合被用户取消后的重新送审（≤2 轮） | `orchestratorService` `MAX_REVIEW_REVISIONS` / `adoptBeforeReview` |
| `F-ORC-16` | 会话上下文摘要进入 planner / worker / 复核材料 | `orchestrator/sessionContext.ts` |
| `F-RL-12` | 复核 FAIL 先 arm Goal 再注入；锚点丢失仍开启 Goal | `orchestratorService.armAssistantGoal`、`reviewLoopService.setAssistantGoal`、`PrimaryTranscriptMirror.findUserRecord` |
| `F-WRK-2` | worker 步骤在工作流回合中接受面板微调（≤4 次）；无替换回合的取消记步骤 error | `workerService.sendAndWait` / `sendFromUi`、`workflowHost` |
| `F-DIFF-2` | 工具行点击一律打开 Before ↔ Current diff；基线回退（tracked → agent → empty） | `ui/diffBaseline.ts`、`sidebarProvider.openDiff`、`workerPanel.openDiff` |
| `F-FS-1` | 文件引用解析增强（`file://` / UNC / fs bridge 真实路径 / Windows 大小写） | `ui/fileRef.ts`、`edits/editTracker.ts`、`edits/writeGuard.ts` |
| `F-ORC-17` | 面板只回放当前活动计划（`currentStatus`），历史 `plan.json` 不回放 | `orchestratorService.currentStatus`、`sidebarProvider.pushOrchestratorStatus` |

### 3.4 需要 COAX 对照的问题（仅列出，不预设结论）

以下问题来自这两笔提交的语义变化，供主任务逐条取证：

1. COAX 的编排状态是否已放进 Goal/Plan 面板，而不是 transcript 行？落点疑似 `Rows.OrchestratorRow` /
   `MainWindowViewModel` 的编排分支，需读源码确认。
2. COAX 在编排 `running` / `reviewing` 期间收到用户发送时，是取消整个计划，还是只取消在途回合并并入主任务结果？
3. COAX 的复核 FAIL 是否「先 arm Goal 再注入修复」？锚点被环形窗口挤出后是否仍开启 Goal？
4. COAX 是否把当前会话上下文摘要交给 planner / worker / 复核材料？
5. COAX 的 worker 步骤中，面板输入是否会作为同一步骤的下一回合继续？
6. COAX 的工具行点击在缺少精确 before 副本时，是否仍打开 diff（空左栏），而不是普通编辑器？
7. COAX 的 `file://` URI / UNC / Windows 大小写路径是否能直接命中？

一条可复用的现场证据：ChatACP 在 `02541bb` 的设计文档中写明「2026-11-30 实测 COAX 100 分钟编排在 FAIL 时
`u24` 已被挤出，旧逻辑静默不开 Goal」。该句是 ChatACP 作者对 COAX 的观察，本轮未在 COAX 复现，按「未验证」处理；
但它说明第 3 问在 COAX 侧值得优先核查。

---

## 四、核对命令（原文）

```powershell
# 1. 提交清单（hash / 日期 / 标题）
cd D:\SDK\ChatACP
git log --oneline -n 30
git log -n 12 --date=iso --pretty=format:"%h|%ad|%s"

# 2. 改动面
git show --stat --oneline 02541bb
git show 02541bb --numstat --format=''
git show 02541bb --name-only --format=''

# 3. 提交正文（功能声明的第一手来源）
git show -s --format='%B' 02541bb
git show -s --format='%B' 9ce8aab

# 4. 关键 diff（编排 / 会话 / worker / 文件定位）
git show 9ce8aab --no-color -- 'src/acp-module/orchestrator/orchestratorService.ts' `
  'src/acp-module/ui/protocol.ts' 'src/acp-module/workers/reviewLoopService.ts' `
  'webview-ui/src/chat/chatStore.ts' 'webview-ui/src/chat/components/Transcript.tsx'
git show 02541bb --no-color -- 'src/acp-module/orchestrator/orchestratorService.ts' `
  'src/acp-module/chat/sessionController.ts' 'src/acp-module/chat/transcriptMirror.ts'
git show 02541bb --no-color -- 'src/acp-module/workers/workerService.ts' `
  'src/acp-module/workers/workerPanel.ts' 'src/acp-module/workers/workflowHost.ts'
git show 02541bb --no-color -- 'src/acp-module/ui/fileRef.ts' 'src/acp-module/ui/diffBaseline.ts' `
  'src/acp-module/edits/writeGuard.ts' 'src/acp-module/edits/editTracker.ts'
git show 02541bb:src/acp-module/orchestrator/sessionContext.ts

# 5. 新增符号核对
git grep -n "^export function\|^export class\|^export const" 02541bb -- `
  src/acp-module/orchestrator/sessionContext.ts src/acp-module/ui/diffBaseline.ts
git grep -n "orchestratorStatus\|OrchestratorStatusState" 9ce8aab -- src/acp-module/ui/protocol.ts
git grep -n "attachDuplex" 1ee6baf -- src/acp-module/acp/client.ts
git grep -n "startupTimeoutMs\|poolKey\|freeSlot" f9595c6 -- `
  src/acp-module/acp/agent.ts src/acp-module/bridge/terminal.ts
git grep -n "^export function\|^export class" 15ee8df -- `
  src/acp-module/chat/compactionCard.ts src/acp-module/chat/compactionDigest.ts
git grep -n "^export function\|^export class" 22cb200 -- `
  src/shared/httpBody.ts src/shared/imageLimits.ts src/shared/streamText.ts

# 6. 台账覆盖比对
cd D:\SDK\COAX
Select-String -Path docs\design\2026-11-20-chatacp-latest-commits-parity.md -Pattern '^#{1,4} '
Select-String -Path docs\design\2026-11-20-chatacp-latest-commits-parity.md -Pattern '^\| *[0-9]+ \|'

# 7. 安装引用（0.24.6）产物标记
$d='C:\Users\Administrator\.vscode\extensions\chatacp.chatacp-0.24.6'
(Get-Content "$d\package.json" -Raw | ConvertFrom-Json) | Select-Object name,version
foreach($k in @('orchestratorStatus','revisionSeq','waitForUserTurn','replayStatuses')){
  if(Select-String -Path "$d\dist\extension.js" -Pattern $k -SimpleMatch -List){"HIT $k"}else{"MISS $k"}
}
```

---

## 五、未验证项与边界

1. 安装引用的 `0.24.6` 只核对了 `dist/extension.js` 的字面量与 `package.json` 版本；未反解 webview bundle，
   因此「面板分区 / 文案」是否与源码一致**未验证**。
2. `buildSessionContext` / `sessionContextBlock` 在 `dist/extension.js` 中未命中为独立符号，可能是打包内联；
   未读 sourcemap 验证，**不作结论**。
3. 各提交说明里的测试通过数（72 / 2305 / 422 等）均为**提交说明声明**，本轮未运行 ChatACP 测试。
4. 本文不判定 COAX 的实现状态；第三节 3.4 只列对照问题。COAX 侧结论与修复证据写入
   `docs\design\2026-11-24-chatacp-latest-commits-parity-round2.md`（主任务产出）。
