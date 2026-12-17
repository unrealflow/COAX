# Super agent 上下文用量口径修复（2026-12-17）

## 结论

- 输入栏 Context 环、悬停标题、面板标题的分子，从「本回合所有 API 调用的 prompt 累加 + 输出」
  改为「**最后一次** API 调用的 prompt（含缓存读写，不含输出）」。
- 成本展示保持按调用累加：回合输入 / 输出 / Cache、会话累计、按模型拆分、调用次数与 API 耗时。
- 后台压缩触发门槛改用上下文口径（最后一次 prompt），与发送前的 `EstimateTokens` 判定同源。

## 根因

`SuperagentSession.CaptureUsage` 在工具循环的一个回合里被调用多次（MAF 连续请求）：

- `_turnInput += prompt` 累加；
- `ContextUsage.TotalTokens = _turnInput + _turnOutput`。

`ComposerViewModel.ContextDonutPercent` / `ContextDonutTitle` / `ContextUsagePanel.Build` 的 used
都取 `ContextBudget.TurnUsed` = `TotalTokens ?? InputTokens`，于是环随工具调用次数线性膨胀。
单次调用（prompt 20k / output 1k）显示 21k，看起来正常；5 次调用显示 105k，真实上下文仍约 20k。
`ScheduleBackgroundCompaction` 也拿 `_turnInput` 与 70% 预算比较，导致压缩提前击穿。

## 修复

| 落点 | 变化 |
|---|---|
| `SuperagentSession` | 新增 `_lastPromptTokens`（只覆盖、不累加，回合开始清零）；`_turnUsage` / `_turnPersistUsage` 的 `TotalTokens` 写它 |
| `SuperagentSession.ScheduleBackgroundCompaction` | 用 `_lastPromptTokens`；判定抽成 `ShouldScheduleCompaction(contextTokens, inputBudget, turnCount)` |
| `SuperagentSession.LoadPersisted` | 新格式随落盘恢复上下文口径；旧格式（`Total > Input`，即成本累加和）按「上下文未知」恢复，环 0% |
| `ContextBudget.ContextTokens` | 新增纯函数（`TotalTokens ?? InputTokens`），环 / 标题的分子唯一入口 |
| `ComposerViewModel` | `ContextDonutPercent`、`_turnTokens`（WorkspaceState 标量）、`ProbeTurnUsed` 改用 `ContextTokens` |
| `ContextUsagePanel.Build` | 标题改用 `ContextTokens`；回合输入 / 输出行与会话累计不动 |

`ContextBudget.TurnUsed` 与 `Display` 保留原义，服务成本展示与 ACP webview；ACP 的
`_meta.totalTokens` 本来就是上下文口径，这一路未改。

### 待确认项（§七）的裁决

面板没有任何一行读**回合** `ContextUsage.TotalTokens`：回合行读 `InputTokens` / `OutputTokens`，
会话累计读 `Session.TotalTokens`。因此复用 `TotalTokens` 载上下文口径，不新增字段、不改落盘 schema。

### 口径边界（§2.5）

- 环的分母仍是完整窗口（`ResolveWindow(null, _contextCeilingTokens)`）；
- 压缩预算仍是 `窗口 − MaxOutputTokens`。
两者有意不统一，本轮未改。

## 验收证据

| 项 | 结果 |
|---|---|
| `dotnet test --filter FullyQualifiedName~Superagent` | 166 / 166 通过（新增 3 例：工具循环上下文、压缩门槛、旧落盘恢复） |
| `dotnet test --filter FullyQualifiedName~Context\|~ComposerViewModel` | 25 / 25 通过（新增 2 例：`ContextTokens` 纯函数、面板标题与成本行分离） |
| `pwsh -File build.ps1 -Dev -Fast` | 0 warning / 0 error |
| `pwsh -File scripts/agent/probe.ps1 shot context-panel -Full` | 7 / 7，`CTXPANEL.super-context ok=True used=20000 window=400000 calls=5 lastPrompt=20000 input=100000 context=20000 pct=5` |
| 探针修复前读数 | 旧落盘恢复的 Super 回合标题为 `7,150,416 / 400,000 (100%)`；修复后同一处为 `0 / 400,000 (0%)`（上下文未知），喂入 5 次工具调用后为 `20,000` |

探针的 5 次调用走生产 `CaptureUsage` 路径（`ProbeFeedToolLoop`），与真实 MAF 工具循环同源；
`used ≈ calls × lastPrompt`（100,000）不再出现。

## 遗留

- 未跑真实模型的近距离回归（本轮零额度 mock）；探针覆盖的是用量采集链路本身。
- 旧落盘回合的最后一次 prompt 不可还原：重启后到下一回合前，环显示 0%（上下文未知），
  不显示成本累加和；下一回合覆盖后回到真实值。
