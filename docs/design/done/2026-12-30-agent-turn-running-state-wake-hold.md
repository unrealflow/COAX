# Agent 运行态识别对齐 ChatACP wake 锁存（2026-12-30）

## 现象

用户在 Coax 里发消息后按停止：会话流出现 `session cancelled by user`，界面回到空闲；随后 agent 继续跑工具（Thinking / 终止终端 / 执行命令），页头没有运行态、也没有停止键。

## 档案证据

会话 `01a2c4bf-12d1-7c31-b0d0-af6e2e8eaafc`：

| 行 | 内容 |
|---|---|
| `updates.jsonl:541` | 客户端回合 `7ae4bd0f` `turn_completed` / `cancelled`（第一次停止） |
| `updates.jsonl:542` | 同一秒注入 `hideFromScrollback` + `syntheticPrompt` 的 term-9 完成提示（auto-wake 回合 `task-completed-term-9`） |
| `updates.jsonl:564` | wake 回合 `turn_completed` / `cancelled`，`cancellationCategory=MidTurnAbort` |
| `updates.jsonl:565` | 用户消息「按照.net 11后仅更新文档，不开始任务」开新回合 `89ea62f3` |
| `chat_history.jsonl:311` | 该消息记为 `prior_turn_interrupt: mid_turn_abort`（发送时 shell 仍在上一回合） |
| `signals.json` | `cancellationCount=3`、`consecutiveCancellations=2` |

时序：注入块与本端回合重叠 → 旧实现因 `runtime.Busy` 跳过认领，wake 回合无锁存 → 界面对 wake 回合空闲，用户消息被当作空闲发送并排在 shell 里 → 第二次停止强行释放这条 pending prompt，shell 已接收并继续启动它；Coax 认为回合结束，agent 仍在跑。

## 对齐 ChatACP 的口径

| ChatACP | 本次落地 |
|---|---|
| `wakeTurnId` 与 `promptBusy` 独立，注入块在 prompt 在飞时也认领（`sessionController.ts:2473-2486`） | `SessionRuntime.WakeTurnId` 独立锁存，`Busy = 回合槽 ∨ 锁存`；`AdoptWakeTurn` 去掉 `Busy` 门槛 |
| wake 终态在 prompt 闸门前处理，按 `prompt_id` / 合成前缀匹配（`:1431`、`:2524-2540`） | `ReleaseWakeTurn(promptId)` 读 `session/update` 与 `_x.ai/session/update` 两条通道的 `prompt_id`，与锁存 id 一致或 `task-completed-*` 等合成前缀才释放 |
| 发送在 busy 期间进宿主队列，`flushSendQueue` 只在 `!busy` 时排空（`:1284-1289`） | `TryBeginTurn` 在锁存期间返回 false，`SendCoreAsync` 照常入队；`ReleaseWakeTurn` 清锁存后 `DrainQueueObserved` |
| 停止只在没有客户端 prompt 时发 `session/cancel`（`:3756-3766`） | 无需新增分流：发送闸门保证 wake 期间没有 pending prompt；停止照旧 `session/cancel` + 释放本端 prompt |
| 15 分钟无更新兜底（`:2494-2506`） | `WakeHoldIdleMs = 15 min`；每帧刷新 `WakeTurnSeenTicks`，定时器到期释放并写 agent 日志 |
| `prompt_complete` 与 `turn_completed` 同义（`handleWakeTurnTerminal`） | vendor 通道 `_x.ai/session/prompt_complete` 也调 `ReleaseWakeTurn`（按 `promptId` / `prompt_id`） |
| 回显判定只看客户端 prompt（`promptBusy`） | `IsOwnPromptEcho` 改用 `HasTurnSlot`，wake 期间的 user 块不会被当成自己的回显 |

补充：注入块没有 `promptId` 时用 `injected{n}` 替身；后续帧带真实 `promptId` 时升级，终态才能对上（ChatACP 同样用替身 + 合成前缀放行）。

## 改动文件

| 文件 | 改动 |
|---|---|
| `ViewModels/SessionRuntime.cs` | `WakeTurnToken` → `WakeTurnId` / `WakeTurnSeenTicks` / `NextWakeTurnSeq` / `HasTurnSlot` / `ClearWakeTurn`；`Busy`、`TryBeginTurn`、`EndTurn()` 计入并清理锁存 |
| `ViewModels/MainWindowViewModel.Session.cs` | 注入块与本端回合重叠也认领；终态按 prompt_id；15 分钟兜底定时器（弱引用）；合成前缀；回显判定 |
| `ViewModels/MainWindowViewModel.Send.cs` | `OnTurnBusyChanged` 在仍忙碌时恢复 Working，避免取消 / 失败文案把页头停在非运行态 |
| `ViewModels/MainWindowViewModel.Agent.cs` | 接管 / 进程退出 / 重连失败时解除锁存定时器；vendor `prompt_complete` 作为 wake 终态 |
| `Coax.Desktop.Tests/WakeTurnAdoptionTests.cs` | 9 例：本端在飞时认领、非匹配终态不释放、替身升级、外部用户块认领、回显不认领、回放不认领、通知通道、15 分钟兜底 |

## 验证

- `dotnet test`（用户级 .NET 11 SDK `%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe`，仓库 `global.json` 11.0.101）：
  - `WakeTurnAdoptionTests` 9/9 + `SessionTabBusyRefreshTests` 2/2
  - `FullyQualifiedName~Session` 257–258/259：失败为并行中的 `TodoAutopilotTests.Verified_Completion_Starts_Next_Todo_In_A_New_Session`，以及已知采样 flaky `SessionControllerDiagTests.Diag_Sampling_Enabled…`（`observedApplyAlloc=0`）
  - `Hibernation|Transcript` 97/97；`Composer|StatusBar|SessionTab` 26/26；`Grok|Workbench` 95/95
- `build.ps1 -Dev -Fast` 在迁移前（net10）0 warning / 0 error；net11 由测试构建编译通过。
- 全量套件本环境单条命令 60 s 上限，按类分批执行；`B4bDesignTokenTests` 与 `TodoAutopilotTests` 的失败来自工作区里并行的 UI / TODO 改动。

## 未验证 / 边界

- 真实宿主未现场复现（需要真实后台任务完成触发注入）；本轮证据来自档案与单测。
- Coax 打开时该回合已经开跑、且没有 user 块广播（prompt 早于挂接）：没有认领入口，与 ChatACP 的现有边界一致（迟到 chunk 不重开运行态）。
