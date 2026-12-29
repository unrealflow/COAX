# todo_complete 状态闸门改为黑名单（2026-12-18）

> 语义更新（2026-12-29）：`todo_complete` 不再直接落 Done，只提交完成申请（状态转 `review`），
> 由 Super agent 的 `todo.complete` 复核后确认；本文的「放行 / Done」表述按新链路理解为「放行 / 转待验证」。
> 详见 `done/2026-12-29-todo-completion-superagent-gate.md`。

> 目标：让 `todo_complete` 能对「活已经做完、只是没走完上报」的条目直接自报完成，
> 不再要求目标恰好是队列里唯一进行中的那条。

## 1. 问题

改动前 `TodoAutopilot.CompleteToolAsync` 是白名单式判定：

- 先 `ActiveIdMismatch(id)`：要求队列里有 `Running` 条目且 id 相同；
- 再要求 `item.Status == Running`，其余状态一律 `TODO_NOT_ACTIVE`。

后果：`Paused`（会话结束未提交完成 / 人工暂停 / 崩溃恢复）、`Blocked`（证据连续校验失败或 agent 自报阻塞）、
`Failed` 的条目即使工作已经做完，agent 也没法上报，只能等调度器重新认领或人点「重试」。

## 2. 判定（现状）

`TodoStatus` 共 7 个（`Services/Todo/TodoModels.cs`）：`Pending` / `Running` / `Paused` / `Done` / `Blocked` / `Failed` / `Cancelled`；
终态集合 `IsTerminal` = `Done / Blocked / Failed / Cancelled`。

| 状态 | 改动前 | 改动后 |
|---|---|---|
| `Running` | 放行 | 放行 |
| `Paused` | `TODO_NOT_ACTIVE` | 放行 |
| `Blocked` | `TODO_NOT_ACTIVE` | 放行 |
| `Failed` | `TODO_NOT_ACTIVE` | 放行 |
| `Pending` | `TODO_NOT_ACTIVE` | `TODO_NOT_ACTIVE`（保持） |
| `Cancelled` | `TODO_NOT_ACTIVE` | `TODO_NOT_ACTIVE`（保持） |
| `Done` | `alreadyDone` | `alreadyDone`（保持） |

保持拒绝 `Pending` 的理由：条目还没认领、`StartedAt` 为空，证据基准退化为 `CreatedAt`
（`TodoEvidenceVerifier` 的 `changedSince = item.StartedAt ?? item.CreatedAt`），"开始之后有改动" 判定不可靠。

## 3. 落点

| 文件 | 位置 | 改动 |
|---|---|---|
| `desktop/Coax.Desktop/Services/Todo/TodoAutopilot.cs` | `CompleteToolAsync`（约 1306–1320） | 去掉 `ActiveIdMismatch` 与 `Status == Running` 要求，改黑名单 `Pending / Cancelled` 拒绝；错误码仍为 `TODO_NOT_ACTIVE`，文案带实际状态 |
| `desktop/Coax.Desktop/Services/Todo/TodoAutopilot.cs` | `McpAsync` 的 XML 注释（约 1406–1409） | 写明 `todo_complete` 是写工具的例外 |
| `desktop/Coax.Desktop/Services/McpBridge.cs` | `chatacp-todo` 的 `todo_complete` 描述（约 534） | 「仅当前进行中的项」→「进行中 / 已暂停 / 已阻塞 / 失败的项都可以上报；待做与已取消的项不接受」 |

保持不变：

- `todo_note` / `todo_block` / `todo_append_check` 仍走 `ActiveIdMismatch`，写工具的「当前进行中」约束只对 `todo_complete` 放开。
- `TodoStore.Complete` 不做状态校验，会清 `BlockedReason`、把 `VerificationFailures` 归零，正好承接解阻塞 / 失败项。
- 证据复核不变：`Blocked / Failed / Paused` 目标同样要过 `Checks` 与 `evidence`，未通过按现有逻辑累计失败，超 `MaxVerificationFailures` 转 `Blocked`。

## 4. 验收

- `pwsh -File build.ps1 -Dev -Fast`：`Build succeeded`，0 Warning / 0 Error（2026-12-18）。
- 按用户要求本次只编译、不跑测试，`Coax.Desktop.Tests` 未执行。

待补单测（`desktop/Coax.Desktop.Tests/Todo/TodoAutopilotTests.cs`）：

1. `Paused` 条目 `todo_complete`（证据通过）→ `Done`。
2. `Blocked` 与 `Failed` 条目同上 → `Done`，`BlockedReason` 清空。
3. `Pending` 与 `Cancelled` 条目 → `TODO_NOT_ACTIVE`，状态不变。
4. 队列里另有一条 `Running` 时，完成 `Paused` 条目仍成功。

## 5. 风险

- `Blocked / Failed` 被 agent 完成后，「需你处理」提示自然消失（`TodoNeedsYou` 只认这两个状态），这是预期语义。
- 单 token 模型的兜底（§22.1：写操作只对当前条目）在 `todo_complete` 上只剩 id 精确定位 + 证据复核，没有会话归属校验。
