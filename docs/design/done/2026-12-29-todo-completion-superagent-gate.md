# TODO 完成权收口到 Super Agent（2026-12-29）

> 状态：已完成（实现 + 单测）；真实宿主里的「执行会话提交申请 → Super 在线确认」全链路未现场走过。

## 1. 目标与结论

执行会话（TODO 专用会话 / worker agent，走宿主桥 TODO token 或 MCP `chatacp-todo`）调用 `todo_complete`
只提交**完成申请**，状态落到新的 `review`（待 Super 验证），不会直接变成 `Done`。
只有 Super agent 的 `todo.complete` 复核通过后，条目才转 `Done` 并记录验证者 / 时间 / 依据。
没有 Super agent 在线时，条目停在 `review`，面板显示「Awaiting Super verification」，不重试、不自报完成。

## 2. 权限划分

| 入口 | 调用方 | 落点 |
|---|---|---|
| MCP `todo_complete` / 宿主桥 `POST /call {name:todo_complete}` / `TodoAutopilot.CompleteToolAsync` | 执行会话（TODO token 仍只允许 `todo_complete` / `todo_block` / `todo_note`） | 先复核证据；通过 → `review` + 申请记录（申请人 sessionId、时间、summary、evidence、handoff）；不通过 → 按原口径累计 `VerificationFailures`，到上限 `Blocked` |
| `todo.complete`（`CoaxCommandRegistry` → `ISuperagentCommandHost.TodoCompleteAsync` → `SuperagentTodoDetail.CompleteAsync(actor: "superagent")`） | Super agent | 复核通过 → `Done` + `Review.State=approved` + `DecidedBy/DecidedAt/Note`；不通过 → `Review.State=rejected`、退回 `Pending` 并带原因，累计失败到上限转 `Blocked` |
| `TodoStore.Complete` | 存储层唯一 Done 写入点 | 只由 Super 确认路径与既有测试的底层夹具调用；执行会话没有到这里的入口 |

`BlockTool` 对 `review` 条目返回 `TODO_AWAITING_VERIFICATION`：申请提交后执行会话不能再把条目改成阻塞。
重复 `todo_complete`（条目已在 `review`）只返回 `{ok:true, status:"review"}`，不覆盖申请内容与证据，避免申请后换证据。

## 3. 状态机与数据

- `TodoStatus` 新增 `Review`（序列化为 `"review"`）。`IsTerminal` 不含它；`NextRunnable` / `CurrentRunning` 不认它，
  调度器不会为待验证条目再发回合；`TodoAutopilot` 结算把 `Review` 当成「本项本班次已收尾」，与 `Done` 同一分支。
- `TodoItem.Review`（可空）新增：`state`（requested / approved / rejected）、`summary`、`requestedAt`、
  `requestedBy`、`decidedAt`、`decidedBy`、`note`。旧 `queue.json` 没有该字段 → 读取为 null，按旧语义处理；
  旧状态枚举值（含历史 Done / Running / Paused）不受影响。
- `TodoQueueStats` 增加 `Review` 计数，`stats.review` 写入 `queue.json` 与 `todo_list`；
  `Summary` 增加 `N awaiting verification`。
- `Requeue`（人点重试 / 直接启动）清空 `Review`，重新走「执行 → 申请 → 验证」；`StartTodoAsync` 对待验证条目先回队。

## 4. 验证口径（简单验证）

复用 `TodoEvidenceVerifier.VerifyAsync`，不给 Super 加新活：

1. 条目有 `Checks`（人写 `command` / `fileContains`）→ 重跑检查项，全部通过才可确认；
2. 没有 `Checks` → 复核执行会话提交的 `Evidence`（文件存在且开始后被改动、命令重跑、grep 等）；
   只有 note 时按弱证据通过并保留 `WeakEvidence` 标记（面板显示待人工抽查）；
3. 仅当条目是 `Review` 时才允许走证据复核；其他状态且没有 `Checks` 仍返回 `TODO_NO_EVIDENCE`，
   Super 不能凭自述把待做条目标完成。

结论写入条目：`Review.DecidedBy = "superagent"`、`DecidedAt`、`Note = "<n> checks passed: <targets>"`；
失败写 `Note = 具体失败项`，并落 `todo.review.rejected` 事件。`todo.review.requested` / `todo.completed`
沿用 `TodoStore.AppendEvent`，actor 分别为 `agent` / `superagent`。

## 5. 通知与可观测

- `SuperagentTodoWatcher` 的扫描范围从「Blocked / Failed」扩到「Blocked / Failed / Review」；
  `SuperagentTodoNotice.StatusText = "Awaiting Super verification"`，消息写「执行会话已提交完成申请」。
  去重键仍含 `(workspace, todoId, status, updatedAt)`，申请后只提示一次。
- Super 确认后命令面调 `TodoAutopilot.NotifyExternalChange()` + `TodoPage.MarkDirty()`，面板与监视器即时刷新。
- 面板：新增「Awaiting Super verification (n)」分区与状态筛选；行文案 `Awaiting verification`，
  详情列出申请人与申请时间 / 拒绝原因 / 验证依据。

## 6. 工具与提示词语义

- `TodoAutopilot.BuildPrompt`：首回合、续跑、恢复、驳回提示全部改为「提交完成申请，Super agent 验证后才算完成」；
  `"ok":true` 明确为「申请受理（状态为待验证）」，不再暗示完成。
- MCP `todo_complete` 描述、`todo_list` 的 status 枚举、宿主桥注释、`todo.complete` 命令描述、
  `create_session(todoId)` 与 `list_todos` 的 Super 工具文案同步更新。
- TODO 专用 token 仍只允许 `todo_complete` / `todo_block` / `todo_note`，安全边界不退化；
  申请不等于许可：证据在 Super 复核时重跑，伪造文件 / 命令会在确认时失败。

## 7. 落点

| 文件 | 改动 |
|---|---|
| `Services/Todo/TodoModels.cs` | `TodoStatus.Review`、`TodoReviewState` / `TodoReviewRequest`、`TodoItem.Review`、统计加 `Review` |
| `Services/Todo/TodoStore.cs` | `RequestReview` / `RejectReview`、`Complete(actor, reviewNote)`、序列化与 `ParseStatus("review")`、`Requeue` 清申请 |
| `Services/Todo/TodoAutopilot.cs` | `CompleteToolAsync` 只提交申请、`BlockTool` 拒绝 review、结算把 review 当收尾、提示词、`NotifyExternalChange` |
| `Services/Superagent/SuperagentTodoDetail.cs` | 确认路径按 review 证据复核，批准 / 驳回 / 上限阻塞 |
| `Services/Superagent/SuperagentTodoWatcher.cs` | review 进入 Super 提示范围 |
| `Views/MainWindow.TodoBoundProbe.cs` | TB9 改为「申请 → review → Super 确认 → done」 |
| `ViewModels/Todo/*`、`Views/TodoPageView.axaml`、`Themes/PagePanels.axaml` | 待验证分区、筛选、徽标与行文案 |

## 8. 验收证据

- `pwsh -File build.ps1 -Dev -Fast -NoKill -OutDir artifacts/preflight/bin`：Build succeeded，0 Warning / 0 Error。
- `dotnet test desktop/Coax.Desktop.Tests --filter "Todo|Superagent|Mcp|B1bHostBridge"`：377/377 通过。
- 新增 / 改写用例：
  - `TodoAutopilotTests.Executor_Completion_Request_Stops_At_Review_Without_Super`：证据齐全也只到 `review`，
    无 `todo.completed` 事件，重复提交不覆盖申请。
  - `TodoAutopilotTests.Super_Rejection_Returns_Review_Item_To_Pending_With_Reason_And_Blocks_At_Limit`：
    验证前证据失效 → 退回 `Pending` + 原因 + 计数；再次失败达到上限 → `Blocked`。
  - `TodoAutopilotTests.Verified_Completion_Starts_Next_Todo_In_A_New_Session`：三项目执行会话全部停在 `review`，
    Super 逐条确认后才 `Done`。
  - `SuperagentCapabilityTests.TodoComplete_Verifies_Submitted_Evidence_For_A_Review_Item` /
    `TodoComplete_Rejects_Review_Item_When_Evidence_Is_Gone`。
  - `TodoAggregationTests.StatusFilter_StacksWithWorkspaceFilter` 按新筛选下标改写，并新增 review 筛选断言。
- 全量 `dotnet test`：1,691 例，1,686 通过 / 5 失败。失败项均为本次改动之外的在途工作：
  `B3_8UiRefactorTests.X01/X02/X05`（导航条目拆分、`MainWindow.axaml` 的 AGENT 标签、通知渠道页文案）、
  `X07` 剩余断言（自动化页 `More actions`）、`ViewModelDependencyTests`（`FileViewerViewModel` / `MainWindowViewModel.Runtime`
  的剪贴板 token）。其中 `X07` 的 TODO 页计数按新增「待验证」分区从 4 改为 5、`Close drawer` 按行内编辑器落地后的
  实际数量从 3 改为 2；其余失败与 TODO 无关，未改。
- 未验证：`probe.ps1 shot todo-bound -Full` 与真实 Super agent 在线确认；真实宿主里的面板目视。

## 9. 兼容与迁移

- 旧 `queue.json` 直接可读；`review` 字段、`stats.review` 都是新增项。
- 旧版本读到新队列时 `review` 会回退为 `pending`（未知状态按 pending 解析），属于单向回退，不影响当前版本。
- 迁移不需要脚本：历史条目 `Review=null`，面板与统计按旧语义显示。
