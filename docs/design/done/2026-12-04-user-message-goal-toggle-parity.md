# 2026-12-04 用户消息 Goal 开关（对标 ChatACP d250131）

> 状态：已完成（2026-12-07 实现，2026-12-10 归档）。方案与落点见下；验收取证见 §8，未验证项见 §8.3。
> 范围：`desktop/Coax.Desktop` 会话流用户行 / 复核回路 / 编排 Goal，`Services/ReviewLoopService`，宿主 `host_context` 快照。
> 缺口来源：`docs/design/done/2026-11-20-chatacp-latest-commits-parity.md:906`（`F-RL-1`）。
> 参考：ChatACP `D:\SDK\ChatACP_Git` 的
> `webview-ui/src/chat/components/Transcript.tsx:926-1014`、
> `webview-ui/src/next.css:2607-2655`、
> `src/acp-module/workers/reviewLoopService.ts:272-321`。

## 0. 结论摘要

| 需求 | 现状 | 目标 | 优先级 |
|---|---|---|---|
| 用户消息气泡上的 Goal 开关 | 无，只有输入框右侧「送审」盾牌 | 每条用户消息右上角、复制键左侧的 Target 开关 | P0 |
| 指定哪条消息作为验收基准 | 固定取当前会话最后一条 `UserRow.Text` | `messageId + text` 显式绑定，复核只认这一条 | P0 |
| 四态 | 只有 `Idle / Armed / Capturing / Waiting` | `active / paused / done / cancelled` 渲染四态 | P0 |
| 暂停后恢复 | 停止即回到 `Idle`，目标标记丢失 | 灰化保留目标，一键恢复；轮次用尽 / 被接管 / 出错进入 `paused` | P0 |
| 与编排 Goal 的关系 | 编排失败会用 `plan.Goal` 覆盖 `_goal` | 用户消息 Goal 存在时保留用户原话为验收基准 | P1 |
| 宿主可见性 | `host_context` 快照没有复核目标 | 增加 `reviewLoop.goal` 状态 | P1 |
| 旧「送审」盾牌 | 仍在 `MainWindow.axaml:884-893`，配套命令与提示属性在 `MainWindowViewModel.cs:3446-3479` | 与气泡开关同一改动内直接删除：按钮、命令、可用性/提示属性、样式、探针一并移除，不留过渡期 | P0 |

本文覆盖 `F-RL-1`（用户消息 Goal 四态）与 `F-RL-2` 的最小 epoch（切换目标时防止旧裁决落到新目标）。`F-RL-3`（终态自动重试）、`F-RL-10`（armed 超时顺延）不在本文范围。

## 1. 现状取证

### 1.1 COAX 现有的三条 Goal 路径

| 路径 | 入口 | 实现 | 绑定 / 状态 | 缺口 |
|---|---|---|---|---|
| 复核目标 | 输入框右侧盾牌「送审」 | `MainWindow.axaml:885-893`、`MainWindowViewModel.cs:3450-3481`、`Services/ReviewLoopService.cs:134-188` | 点击时固定当前会话；验收基准取最后一条 `UserRow.Text`；只有 armed / running | 不能指定消息；没有 paused / done / cancelled；停止后没有灰色标记 |
| Goal / Plan 胶囊 | 会话区右上角胶囊与浮层 | `MainWindow.axaml:619-666`、`MainWindowViewModel.cs:5280-5283`、`5344-5356` | Goal 从 `PlanEntries[0].Content` 推导；点击只切换计划条目的本地 `cancelled` | 与复核回路不联动，不影响 `_goal` |
| 编排 Goal | `Ctrl+Shift+Enter`、复核 FAIL | `Views/MainWindow.axaml.cs:11993-11999`、`MainWindowViewModel.cs:7606-7639` | `Arm(target, goal)`，`goal` 取 `plan.Goal` | 覆盖已有用户目标；没有「用户原话优先」的锚点 |

### 1.2 数据与状态缺口

- **用户行没有消息标识**：`UserRow` 只有 `Text`（`ViewModels/Rows.cs:112-215`），没有 `MessageId`、来源、Goal 状态。`LastUserText` 直接取 `runtime.Rows.OfType<UserRow>().LastOrDefault()?.Text`（`MainWindowViewModel.cs:1801-1802`）。
- **宿主注入的消息也是 `UserRow`**：复核返工与恢复通知通过 `SendTextAsync(..., revisionEligible: false)`（`MainWindowViewModel.cs:1799`、`7589`、`13871`）进入 `OnSendBegin`，同样 `Rows.Add(new UserRow(...))`（`MainWindowViewModel.cs:8069`）。当前 `LastUserText` 会把复核意见当成用户原话，与 ChatACP 的 `hostPromptLedger` / `hostAuthored` 排除逻辑不一致。
- **状态机只有运行期阶段**：`ReviewLoopPhase` 只有 `Idle / Armed / Capturing / Waiting`（`ReviewLoopService.cs:8-16`）。PASS 直接置 `Idle`（`ReviewLoopService.cs:322-329`），轮次用尽置 `Idle`（`:333-343`），发送失败与异常走 `Stop`（`:229-240`、`:355-372`）。界面只剩页头按钮，用户看不到「哪条消息是目标」。
- **没有逐消息标记**：`ReviewLoopState` 只有 `Goal` 文本（`ReviewLoopService.cs:18-30`），没有 `MessageId` 与目标状态。
- **没有 epoch**：切换目标靠取消 CTS；迟到的 reviewer 回执没有代号校验，存在落到新目标的窗口。
- **编排覆盖基线**：`SetOrchestratorGoal` 调 `loop.Arm(target, goal)`（`MainWindowViewModel.cs:7620-7624`），`Arm` 用传入的 `goal` 覆盖 `_goal`（`ReviewLoopService.cs:179`），用户原话被计划 Goal 替换。

### 1.3 ChatACP 的基线语义

**位置与视觉**（`next.css:2607-2655`）：

| 项 | 值 |
|---|---|
| 位置 | 用户气泡右上角，`right: 30px`；复制键 `right: 6px`，因此 Goal 在复制左侧 |
| 尺寸 | 20×20，圆角 6，图标 12 |
| 静止 | `opacity: 0`；气泡 hover 时为 `0.55`，按钮自身 hover 为 `1` |
| `active` | 常亮：紫色前景 + 16% 紫底 |
| `done` | 绿色前景 + 12% 绿底，图标换成 Check |
| `paused` | 琥珀色前景 + 14% 琥珀底，图标 Target，线宽 2.6 |
| `cancelled` | 灰色前景 + 8% 前景底，常亮 |
| 过渡 | 0.12s，只过渡 opacity / background / color |

**点击矩阵**（`reviewLoopService.ts:272-321`）：

| 当前目标 | 点击同一条消息 | 结果 |
|---|---|---|
| 无目标 | 设为目标 | `active`，记录 `messageId + text`，武装回路 |
| `active` | 再点 | `cancelled`，停止捕获，灰色保留 |
| `done` | 再点 | `cancelled`，停止 |
| `paused` | 再点 | `active`，重新武装，轮次从 0 开始 |
| `cancelled` | 再点 | `active`，重新武装 |
| 任意 | 点另一条消息 | 停旧目标，新目标 `active`；旧标记消失 |

**状态产生条件**：

- `done`：reviewer PASS。
- `paused`：轮次用尽、被接管、停止 / 出错；气泡下方提示「目标已暂停（轮次用尽 / 已被接管 / 出错停止）：点击目标开关继续」。
- 无载体时仍允许 `active`；提示「无可用 Reviewer：先在 Workers 面板创建 reviewer 或 designer+reviewer，目标会在下次正常回合结束时重试」。

**可设目标的资格**（`Transcript.tsx:978-1000`、`reviewLoopService.ts:281-300`）：

- 只接受真实用户回合（`USER_TURN_ID`）。
- mirror 里标记为 `host` / 注入 / `hostAuthored` 的记录不可设目标。
- 只有附件、没有要求文本的气泡不可设目标。
- worker 视图没有开关（worker 通道没有 ReviewLoop）。

**协议**：webview 调 `chat.reviewLoopGoal(messageId, text)`；宿主把这条消息作为 reviewer 的验收基准并武装回路。COAX 没有 webview，对应入口是 VM 命令 + `ReviewLoopService.SetGoal`，宿主快照需要同步暴露目标状态。

## 2. 目标形态

用户气泡右上角动作条从「编辑 / 重发 / 复制」扩展为「编辑 / 重发 / Goal / 复制」：

```
┌──────────────────────────────────────────────┐
│ You                                          │
│  这条消息里的任务原话……                     │  [◎] [✎] [↻] [⧉]
│                                              │   ↑ Goal  复制
│  目标已暂停（轮次用尽 / 已被接管 / 出错停止）：点击目标开关继续
└──────────────────────────────────────────────┘
```

- Goal 键在复制键左侧；静止透明，气泡 hover 时浮出，成为目标后常亮。
- 只有 `CanBeGoal` 为 true 的用户行渲染按钮；附件-only、宿主注入、worker transcript 行不渲染。
- 提示行只在 `paused` 与「active 但无载体」两种情况下出现，沿用 11px 辅文与状态色。
- 键盘可达：按钮可获得焦点，`AutomationProperties.Name` 与 tooltip 覆盖四态。

## 3. 数据模型与状态机

### 3.1 `UserRow` 扩展

```csharp
public enum UserRowSource { User, Host, Injected }

// Rows.cs:112
public string? MessageId { get; init; }        // u12 / h7
public UserRowSource Source { get; init; }     // User / Host / Injected
public bool CanBeGoal => Source == UserRowSource.User && HasText;
public ReviewGoalStatus GoalStatus { get; internal set; } // None/Active/Paused/Done/Cancelled
public bool IsGoal => GoalStatus != ReviewGoalStatus.None;
```

- `MessageId` 在发送开始时分配：`u{UserTurnSeq}`（`SessionController.cs:351`）；宿主注入用 `h{递增}`，并置 `Source = Host`。
- `CanBeGoal` 只取决于来源与文本；不要求当前有 reviewer 载体（对齐 ChatACP 的「创建后重试」）。
- 行上的 `GoalStatus` 由 `MainWindowViewModel` 在 `ReviewLoopState.Changed` 时统一投影，只改目标行与上一目标行，不整表刷新。
- worker transcript 的 `UserRow` 保持 `Source = Host` 或新增 `Worker`，`CanBeGoal = false`。

### 3.2 `ReviewGoal` 与状态机

```csharp
public enum ReviewGoalStatus { None, Active, Paused, Done, Cancelled }

public sealed record ReviewGoal(
    string? MessageId, string Text, ReviewGoalStatus Status, int Round, string? Reason);
```

`ReviewLoopService` 新增：

| 方法 | 语义 |
|---|---|
| `SetGoal(string messageId, string text)` | 唯一 UI 入口。按 1.3 的点击矩阵切换；换目标前停旧回路并递增 epoch |
| `ResumeGoal()` | `paused` / `cancelled` → `active`，轮次归 0，重新武装 |
| `CancelGoal()` | `active` / `done` → `cancelled`，停止捕获，保留标记 |
| `ClearGoal(string reason)` | 会话关闭 / 切换 agent 时移除目标与标记 |
| `MarkDone()` | PASS 后置 `done`，停止回路 |
| `PauseGoal(string reason)` | 轮次用尽 / 被接管 / 发送失败 / 异常，置 `paused` 并保留标记 |

状态迁移：

| 当前 | 触发 | 下一状态 | 副作用 |
|---|---|---|---|
| 无 | 点击可设目标的消息 | Active | 记录 `messageId + text`，武装；无载体时保留 Active |
| Active | PASS | Done | 停止，reason=`PASS` |
| Active | 轮次用尽 | Paused | reason=`MAX_ROUNDS`，保留最后意见文件 |
| Active | 被接管 / 外部停止 | Paused | reason=`TAKEN_OVER` / `STOPPED` |
| Active | 发送失败 / 异常 | Paused | reason=`SEND_FAILED` / `ERROR` |
| Active / Done | 点击同一消息 | Cancelled | 停止，标记灰化 |
| Paused / Cancelled | 点击同一消息 | Active | 轮次归 0，重新武装 |
| 任意 | 点击另一条消息 | Active（新） | 旧目标停止并清除标记 |
| 任意 | 会话关闭 / 切换 agent | 无 | `ClearGoal`，行随会话销毁或重新加载 |

`ReviewLoopState` 增加 `ReviewGoal? Goal`，`Title` 与页头状态从 `Goal.Status` 派生；`Active` 保持「回路正在跑」的含义，`paused` / `done` / `cancelled` 均为非运行态。

### 3.3 epoch

- `_goalEpoch` 在每次 `SetGoal` / `ResumeGoal` / `ClearGoal` 时递增。
- 捕获任务创建时带 `epoch`；reviewer 回执、FAIL 注入、PASS 落状态前校验 `epoch == _goalEpoch`，不等则丢弃。
- 旧 CTS 继续取消；epoch 负责兜住「取消晚到、回执已生成」的窗口。

### 3.4 无载体与回合归属

- `SetGoal` 时 `HasCarrier() == false`：仍置 Active，`Reason = NO_CARRIER`，不进入捕获。
- 每个用户回合结束时：若目标 Active 且无载体，只更新 `Reason`，不消费回合；下一次正常回合再试。
- 只有可复核的回合参与捕获：真实用户回合（`revisionEligible`）与回路自己注入的返工回合（`reviewChain`）在链首置位；auto-continue 的中间续跑沿用该标记（对齐 ChatACP `autoContinueArmed` 的 stand aside），捕获在链尾、不再续跑的那一回合由 `OnTurnIdle` 结算。普通宿主注入不触发。
- `WantsTurnEnd` 增加 `Goal.Status == Active` 条件，避免 `paused` 后继续捕获。

### 3.5 生命周期

- 目标跟随所属会话：切换会话标签不清除（COAX 支持后台复核，这是与 ChatACP 单会话 `clearGoal` 的有意差异）。
- 会话关闭 / 回收 / 切换 agent：`ClearGoal`。
- `session/load` 或应用重启：不恢复目标（首版与 ChatACP 一致，不持久化）。

### 3.6 与编排 Goal 的关系

- `SetOrchestratorGoal` 先看 `loop.Goal`：
  - 已有用户目标：保留 `Text` 作为验收基准，只把状态置回 Active 并 `Arm`；计划 Goal 只更新胶囊显示。
  - 没有用户目标：沿用当前 `plan.Goal` 作为基准。
- `ClearOrchestratorGoal` 只清计划条目与编排 Goal，不清用户消息 Goal。
- `Goal / Plan` 浮层的条目点击仍只控制计划状态；复核目标的唯一入口是用户消息开关（与 ChatACP 一致）。

## 4. 实现落点

| 文件 | 位置 | 改动 |
|---|---|---|
| `ViewModels/Rows.cs` | `112` `UserRow` | 增加 `MessageId`、`Source`、`CanBeGoal`、`GoalStatus`、`IsGoal`；`GoalStatus` 变更通知 |
| `ViewModels/SessionController.cs` | `320-360` `SendAsync` | 把 `turnSeq` / `revisionEligible` / `reviewChain` 传给宿主；链级 `ReviewChainPending` 在链尾结算 |
| `ViewModels/MainWindowViewModel.cs` | `8045-8071` `OnSendBegin` | 生成 `u:{LocalId}:{seq}` / `h:{LocalId}:{seq}`（带会话标识，跨会话唯一），设置 `Source` |
| `ViewModels/MainWindowViewModel.cs` | `1801-1802` `LastUserText` | 只取 `Source == User` 的最后一条；显式目标存在时不走这条回退 |
| `ViewModels/MainWindowViewModel.cs` | `1791-1801` `CreateReviewTarget` | 目标附带 `MessageId` 与显式 `GoalText` |
| `ViewModels/MainWindowViewModel.cs` | `3446-3479` | 新增 `ToggleMessageGoalCommand`，投影 `GoalStatus` 到行；同一范围删除 `ToggleReviewLoopCommand`、`ReviewLoopAvailable`、`ReviewLoopTip` 与盾牌状态字段 |
| `ViewModels/MainWindowViewModel.cs` | `7606-7639` `SetOrchestratorGoal` | 用户目标优先，保留原话基准 |
| `Services/ReviewLoopService.cs` | `8-30` | 新增 `ReviewGoalStatus`、`ReviewGoal`、`ReviewLoopState.Goal` |
| `Services/ReviewLoopService.cs` | `134-240` | `SetGoal / ResumeGoal / CancelGoal / ClearGoal / MarkDone / PauseGoal`、epoch 校验、无载体等待 |
| `Services/ReviewLoopService.cs` | `314-360` | PASS → Done；上限 / 失败 / 异常 → Paused；FAIL 注入保留 epoch |
| `App.axaml` | `236-252` 用户行动作条 | 在复制键左侧插入 Goal 按钮，按 `CanBeGoal` / `GoalStatus` 绑定 class 与 tooltip |
| `Themes/CoaxControls.axaml` | `2654-2688` `msgCopy` 样式旁 | 新增 `Button.msgGoal` 五态样式，复用 20×20 / 6 圆角 / 0.12s 口径 |
| `Themes/CoaxIcons.axaml` | 图标资源 | 新增 `IconTarget`（Lucide Target 三环）；`done` 复用 `IconCheck` |
| `Views/MainWindow.axaml` | `619-666` | Goal/Plan 胶囊保持计划显示；不接管复核目标状态 |
| `Views/MainWindow.axaml` | `884-893` | 删除盾牌按钮与四个绑定；`Themes/CoaxControls.axaml:3011-3020` 的 `reviewBtn` 样式、`MainWindow.axaml.cs:5332` 的 `reviewBtn` 探针名同步删除 |
| `ViewModels/MainWindowViewModel.cs` | `13874-13960` 快照 | 增加 `reviewLoop` 对象 |

### 4.1 旧盾牌删除清单（与 Goal 开关同一次改动）

| 文件 | 位置 | 删除内容 |
|---|---|---|
| `Views/MainWindow.axaml` | `884-893` | `Button Classes="iconBtn reviewBtn"` 整块：`IsEnabled` / `Classes.active` / `Command` / `ToolTip.Tip` 四个绑定与 `IconShieldCheck` |
| `ViewModels/MainWindowViewModel.cs` | `3446-3479` | `ReviewLoopAvailable`、`_reviewLoopActive` / `ReviewLoopActive`、`_reviewLoopStatus` / `ReviewLoopStatus`、`DefaultReviewLoopStatus`、`ReviewLoopTip`、`ToggleReviewLoop`（生成 `ToggleReviewLoopCommand`）、`ApplyReviewLoopState` |
| `ViewModels/MainWindowViewModel.cs` | `1579-1586` | 工作区切换时的 `ReviewLoopAvailable` / `ReviewLoopTip` 通知，以及 `ReviewLoopActive` / `ReviewLoopStatus` 写入与通知 |
| `ViewModels/MainWindowViewModel.cs` | `1784-1787` | 空的 `loop.Changed` 订阅（`ApplyReviewLoopState` 删除后没有接收方） |
| `ViewModels/MainWindowViewModel.cs` | `13113-13115` | worker 变化后的 `ReviewLoopAvailable` / `ReviewLoopTip` 通知与注释 |
| `ViewModels/MainWindowViewModel.cs` | `920` | `ProbeReviewLoopCapsule`（只读盾牌状态） |
| `Views/MainWindow.axaml.cs` | `5332` | `ProbedClasses` 里的 `"reviewBtn"` |
| `Themes/CoaxControls.axaml` | `3011-3020` | `Button.reviewBtn:disabled` 与 `Button.reviewBtn.active` 两条样式 |
| `Services/ReviewLoopService.cs` | `130-160` | `Toggle()`（删掉命令后没有调用方）；`Snapshot()` 保留给 §4 的 `reviewLoop` 宿主快照 |

删除后 `ReviewLoopService` 只保留复核本体接口，界面层不再有「送审」入口，也不留映射到最后一条用户消息的兼容代码。

宿主快照形态：

```json
{
  "reviewLoop": {
    "hasCarrier": true,
    "active": true,
    "phase": "armed",
    "round": 2,
    "goal": {
      "messageId": "u12",
      "text": "用户原话……",
      "status": "active",
      "reason": null
    }
  }
}
```

内部命令形状与 ChatACP 保持同名语义：

```text
reviewLoopGoal { messageId, text }
  → MainWindowViewModel.ToggleMessageGoal(UserRow row)
  → ReviewLoopService.SetGoal(row.MessageId!, row.Text)
```

线程：`SetGoal` 在 UI 线程调用；`Arm` / `Changed` 仍走 `_post` 封送；行状态投影只改目标行。

## 5. 验收

视觉（真实宿主，`run.ps1 -Shot` 截图 + 布局树旁证）：

- 普通用户气泡静止时看不到 Goal 键；hover 气泡出现 0.55 透明度的 Target。
- 点击后常亮紫色；再点变灰色 `cancelled`；`paused` 为琥珀色；PASS 后为绿色 Check。
- `paused` 与无载体两种提示行只在对应状态出现，文案与 1.3 一致。
- 复制键仍在最右，Goal 键在其左侧；编辑 / 重发顺序不变。
- 四态切换只改目标行，滚动位置与会话流不跳。

行为：

- 在消息 A 设置目标，再发送消息 B；reviewer 的验收基准是 A 的文本，B 不替换目标。
- 目标为 A 时点 B：旧标记消失，B 变 Active，旧回路停止，迟到的 A 裁决不落到 B（epoch）。
- 点击 `active` 目标 → 灰色 `cancelled`，磁盘无写入；再点恢复 Active，轮次从 0 开始。
- 轮次用尽 → `paused(MAX_ROUNDS)`；点击恢复后重新跑满 4 轮。
- PASS → `done`；点击 `done` → `cancelled`。
- 无 reviewer 时设目标保持 Active 并显示提示；创建 reviewer 后下一次正常回合结束自动送审。
- 宿主注入的复核意见 / 恢复通知行没有 Goal 键，也不进 `LastUserText` 回退。
- 编排 FAIL 时，已有用户目标保持原话基准；没有用户目标时仍用 `plan.Goal`。
- 切换会话标签目标保留；关闭会话或切换 agent 后目标清除。
- worker transcript 行没有 Goal 键。

宿主：

- `host_context` 快照的 `reviewLoop.goal` 与界面四态一致；`paused` 带 cause。
- 盾牌按 §4.1 清单在同一改动内删除，没有兼容层；复核入口只剩用户消息气泡上的 Goal 开关。

回归：

- 复核 PASS / FAIL / MAX_ROUNDS / SEND_FAILED / STOPPED 的原路径不回归。
- 会话切换、后台工作区复核、编排复核门不受影响。
- 附件-only 消息不出现 Goal 键。

## 6. 未验证与待确认

- ChatACP 的 `paused` 在「被接管」与「agent / session 切换」上的精确触发点；本文按 `paused + TAKEN_OVER` 与 `clearGoal` 两档设计，需要对照宿主实现确认。
- 盾牌已定直接删除；需要确认「当前没有任何用户消息」时是否给输入框留一条只读提示，还是完全静默。
- 目标是否需要在应用重启 / `session/load` 后恢复；ChatACP 不恢复，本文首版不持久化。
- auto-continue 与复核捕获：已按 ChatACP `autoContinueArmed` 的口径落地——链首用户回合决定是否复核，中间续跑 stand aside，捕获发生在链尾；见 §8.1。
- `paused` 的提示行与 ChatACP 完全同文案还是按 COAX 的「送审」术语调整。
- 旧 `F-RL-3`（终态自动重试）与 `F-RL-10`（armed 超时顺延）是否在本轮一起做；本文只留接口位。
- 消息 id 在重发 / 编辑并重发后的语义：本文按「每次发送生成新 id」处理，旧目标仍绑旧消息；需要确认是否应把目标迁到新消息。
- 线程约束：`GoalStatus` 投影必须只在该会话所属工作区的 UI 线程执行；后台回路完成状态经 `Post` 回来后再改行。

## 7. 实施顺序

| 顺序 | 内容 | 依赖 | 预计改动面 |
|---|---|---|---|
| 1 | `UserRow` 增加 `MessageId` / `Source` / `CanBeGoal`；发送路径分配 id；`LastUserText` 过滤宿主行 | 无 | `Rows.cs`、`SessionController.cs`、`MainWindowViewModel.cs` |
| 2 | `ReviewGoal` / 四态状态机 / epoch / 无载体等待 | 1 | `ReviewLoopService.cs` + 单测 |
| 3 | 气泡 Goal 键、五态样式、Target 图标、提示行 | 1、2 | `App.axaml`、`CoaxControls.axaml`、`CoaxIcons.axaml` |
| 4 | VM 命令与状态投影；按 §4.1 删除盾牌按钮、命令、可用性/提示属性、样式与探针 | 2、3 | `MainWindowViewModel.cs`、`MainWindow.axaml`、`MainWindow.axaml.cs`、`CoaxControls.axaml`、`ReviewLoopService.cs` |
| 5 | 编排 Goal 保留用户原话基准；宿主快照增加 `reviewLoop` | 2 | `MainWindowViewModel.cs` |
| 6 | 真机截图与行为验收；更新 `F-RL-1` 台账 | 3–5 | `docs/design/done/*` |

## 8. 实现与验收记录（2026-12-07，dev2）

### 8.1 复核整改

| 级别 | 问题 | 修法 | 落点 |
|---|---|---|---|
| P0 | 编排 FAIL 后的修复回合不再触发送审，回路停在第一次返工 | 修复注入显式传 `reviewChain: true` | `MainWindowViewModel.InjectOrchestratorRepairAsync` |
| P1 | auto-continue 链尾以 `revisionEligible: false` 收尾，链首用户回合的捕获被吞 | 会话级 `ReviewChainPending`：链首置位、中间沿用、链尾 `OnTurnIdle` 结算；判定收进 `ReviewChainPolicy` | `SessionRuntime`、`SessionController`、`ReviewGoal.cs` |
| P1 | 用户回合计号按会话自增，`u{n}` 跨会话撞 id，目标会亮到别的会话的气泡 | 消息 id 带会话标识：`u:{LocalId}:{turn}` / `h:{LocalId}:{seq}`；新增 `ReviewMessageIds` | `ReviewGoal.cs`、`OnSendBegin`、`Coax.Spike` |
| P2 | `NO_SESSION` 时 `_goalKey=null`，会话关闭 / 载入清不掉目标 | 无活动会话时按消息 id 反解会话键（`ReviewMessageIds.SessionOf`） | `ReviewLoopService.StartGoal` |
| P2 | `StopCapture` 无人调用 | 删除；新增 `WorkerPool.ToReviewOps()` 收敛生产侧接缝 | `ReviewLoopService.cs`、`WorkerPool.cs` |
| P2 | 上述接线缺测试 | 新增 `ReviewMessageIdTests`（id 唯一 / 反解 / 捕获判定矩阵）与 `GoalWithoutSessionKeepsItsSessionKey` | `server/.../ReviewGoal/` |

### 8.2 验收取证

- 编译：`pwsh -File build.ps1 -Dev` → `Build succeeded. 0 Warning(s) 0 Error(s)`（Coax.Desktop / Coax.Spike / Coax.Acp / WorkerServer.Core / MockAgent）。
- 单测：`dotnet test server\ChatACP.WorkerServer.Tests\... -c Release` → `Passed: 590, Failed: 0`（原 575 + 新增 15）。
- 四态真机取证（`COAX_PROBE_GOAL=1` + `--shot`，mock autorun，dev2 最终产物，`EXIT 0`、`err.txt` 0 字节）：
  - 动作条顺序（同一行）：`msgCopy(编辑)@608 → msgCopy(重放)@630 → msgGoal@652 → msgCopy(复制)@674`；Goal 键 `20×20`，静止 `opacity=0.00`。
  - `active`：`opacity=1.00`，hint「无可用 Reviewer：先在 Workers 面板创建 reviewer 或 designer+reviewer，目标会在下次正常回合结束时重试」。
  - `paused(MAX_ROUNDS)`：hint「目标已暂停（轮次用尽）：点击目标开关继续」。
  - `done` / `cancelled`：无 hint 行，只有 tooltip 文案变化。
  - 产物：`70-goal-{none,active,paused,done,cancelled}.{png,tree.txt,style.txt}` + `70-goal.probe.txt`。

### 8.3 本轮未验证

- hover 态：无头桌面触发不了，只声明样式已编译进产物。
- `InjectOrchestratorRepairAsync` 的端到端再送审没有自动化用例（宿主在 Avalonia VM 里）；判定由 `ReviewChainPolicy` 单测覆盖，回路侧由 `FailReworksThenReviewsAgainUntilMaxRounds` 覆盖，两段之间的接线靠代码复核。
