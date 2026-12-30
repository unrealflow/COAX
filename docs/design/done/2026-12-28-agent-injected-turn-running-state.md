# Agent 自注入回合不显示运行态、无法取消（2026-12-28）

> 2026-12-30 起改用独立 wake 锁存（不再占用回合槽，终态按 `prompt_id` 匹配），并覆盖注入块与本端回合重叠、
> 停止后 shell 继续起回合的情况。见 `2026-12-30-agent-turn-running-state-wake-hold.md`；本文档保留当轮取证与首次修复记录。

## 1. 症状

后台任务结束后 Grok 自己注入一条 `<system-reminder>` 合成 user prompt，并起一轮**客户端从未发起**的回合。
Coax 侧会话流里工具行照常转圈（「正在执行 N 条命令」），但输入栏右下仍是发送箭头：没有停止键、
左栏标签不显示 Running、`IsBusy` 为 false，用户无法取消该回合。

## 2. 根因

- Coax 的忙碌态唯一来源是 `SessionRuntime` 的回合槽（`TryBeginTurn` / `EndTurn`），只有 Coax 自己发起的
  用户发送与宿主回合会占槽。auto-wake 回合没有 `session/prompt` 请求，槽始终空闲。
- `CancelButton` 绑定 `IsBusy`（`MainWindowViewModel.IsBusy` ← `runtime.Busy`），回调链是
  `CancelCommand` → `GrokSession.CancelAsync()`（`session/cancel` 通知），链路本身完整，缺的只是忙碌态。

### 档案证据（`~/.grok/sessions/…/01a2bb61-e7d4-7390-b257-d2451d85d45d/updates.jsonl`）

```
[542] _x.ai/session/update  turn_completed  stop_reason="cancelled"  _meta.cancellationCategory="MidTurnAbort"
[543] session/update        user_message_chunk  text="<system-reminder>Background task … completed…"
      update._meta = { modelId, promptIndex: 1, hideFromScrollback: true, syntheticPrompt: true }
[546] session/update        agent_thought_chunk  …
[547] session/update        agent_message_chunk  …
```

`turn_completed` 与注入块同秒到达：上一回合刚结束，agent 立刻以注入块开新回合，流里没有客户端 prompt 请求。

## 3. 修复（对齐 ChatACP `docs/AGENT_CONFIG.md:211` 的 wakeTurnId 口径）

| 位置 | 改动 |
|---|---|
| `ViewModels/SessionRuntime.cs` | 新增 `WakeTurnToken`（`_turnGate` 内读写）：auto-wake 占槽的令牌；`Busy = false` 与 `EndTurn()` 强制释放时清零 |
| `ViewModels/MainWindowViewModel.Session.cs` | `UserMessageChunk` 分支在 `IsOwnPromptEcho` 之后调 `AdoptWakeTurn`：非回放、槽空闲、`hideFromScrollback == true` 时 `TryBeginTurn` 占槽并记令牌，状态行置 Working，刷新页头与左栏标签 |
| 同上 | `ApplyCore` 识别 `turn_completed`（`session/update` 通道）→ `ReleaseWakeTurn`；`ApplyNotificationCore` 的 `TurnCompleted` 分支同口径（通知通道）；释放后状态回 Ready 并 `DrainQueueObserved` |
| `Coax.Desktop.Tests/WakeTurnAdoptionTests.cs` | 新增 4 例：占槽与释放、普通回显不占槽、已有回合在飞不重复占槽、回放注入块不占槽 |

已有回合在飞时注入块不占第二个槽；`turn_completed` 只在 `WakeTurnToken` 非 0 时释放，客户端自己占的槽不受影响。
取消仍走 `GrokSession.CancelAsync()`（`session/cancel`），agent 回 `turn_completed` 后自动收回忙碌态。

## 4. 验证

- `build.ps1 -Dev -Fast`：0 warning / 0 error。
- `--filter FullyQualifiedName~WakeTurnAdoptionTests`：4/4 通过。
- 受影响回归（`SessionApplyRoutingTests` / `B2aGrokSessionTests` / `B2cSessionLifecycleTests` /
  `SessionControllerConcurrencyTests` / `SessionControllerDiagTests` / `ComposerViewModelTests` /
  `HibernationTests` 同轮）：70/70 通过。

## 5. 未验证 / 限制

- 真实宿主里未现场复现 auto-wake：需要真实后台任务在本机完成并触发注入。单测覆盖的是
  「注入块 → 占槽 → `IsBusy` / 状态行 → `turn_completed` 释放」这条与 UI 绑定同源的数据链路，
  停止键的可见性沿用每次普通回合已验证的 `IsBusy` 绑定。
- 若 agent 结束 wake 回合时不发 `turn_completed`（协议外的异常路径），忙碌态会保持到下一次强制释放
  （进程退出 / 重连失败 / 关闭会话）。
- wake 回合期间用户发送进入本会话队列，回合结束后由释放路径排空；这与 ChatACP 的排队语义一致。
