# Super agent 上下文环被工作区会话串写（2026-12-17）

## 结论

中栏显示 Super 全局会话时，输入栏的上下文环、标题与分母只由 Super 自己写。工作区会话在后台
继续收流，它的实时用量、回合结束用量与上下文窗口不再覆盖同一枚环，环不再在两路数据间来回跳。

## 根因

`ChatSurface` 才是中栏正在显示的表面；`_activeSession` 永远是工作区活动会话，进入 Super 表面时
不会被清空。ACP 回调里多处用 `ReferenceEquals(runtime, _activeSession)` 决定「要不要写输入栏」，
于是在 Super 表面上，后台工作区会话的这些事件仍会写同一个 composer：

| 落点 | 症状 |
|---|---|
| `ApplyCore` 实时用量（`tool_call` 等白名单节点的 `_meta.totalTokens`） | 后台会话每 ≥1.5 s 一次的 `totalTokens` 覆盖 Super 环的分子，Super 下一次上报再盖回来 → 数字时大时小 |
| 同一处的 `baseline` 也取 `Composer.TurnUsage` | 后台会话的 `TurnUsage` 被写成「Super 的会话累计 + 自己的 totalTokens」，数据本身被污染 |
| `OnTurnCompleted` | 后台会话回合结束时把它的 `_meta` 用量写进 Super 环 |
| `ApplySessionContextWindow` | 后台会话上报的窗口改写 Super 环的分母，百分比跟着跳 |
| `ApplyNotificationCore` / `TargetIsActive` | 后台会话的 `usage_update`、标题、计划、命令、变更摘要写进 Super 页头与输入栏 |
| `ApplySubagent` | 后台会话的子代理进度触发 Super 会话流的跟随滚动 |

## 修复

- 新增 `MainWindowViewModel.ProjectsToComposer(SessionRuntime)`：`ReferenceEquals(runtime, ChatSurface)`。
  `ChatSurface` 与 `_activeSession` 只在 Super 表面下不同，因此工作区表面的行为逐条不变。
- 实时用量：`onScreen` 决定 baseline 来源与是否 `SetTurnUsage`；后台会话只写自己的 `TurnUsage`。
- 回合结束用量、上下文窗口、通知的「当前视图」判定、子代理跟随改用同一判定。

## 验收证据

| 项 | 结果 |
|---|---|
| 探针修复前（`ProjectsToComposer` 临时改回 `_activeSession`） | `PROBE-FAIL CTXPANEL.super-no-stomp :: ok=False usedApplied=True used=12345 windowApplied=True window=262144` |
| `pwsh -File scripts/agent/probe.ps1 shot context-panel -Full` | 8 / 8；新增 `CTXPANEL.super-no-stomp ok=True used=20000 window=400000`，`CTXPANEL.super-context` 仍为 `used=20000 calls=5 lastPrompt=20000 input=100000` |
| `dotnet test --filter FullyQualifiedName~Superagent` | 168 / 168 通过 |
| `dotnet test --filter FullyQualifiedName~Context\|FullyQualifiedName~ComposerViewModel` | 25 / 25 通过 |
| `pwsh -File build.ps1 -Dev -Fast` | 0 warning / 0 error |

探针新增两个入口：`ProbeApplyWorkspaceLiveUsage`（走生产 `Apply` 路由喂一次白名单实时用量）与
`ProbeApplyWorkspaceContextWindow`（走 `ApplySessionContextWindow`）。二者都作用在工作区活动会话上，
断言 Super 表面下的 `ProbeTurnUsed` / `ProbeContextWindow` 不变。

## 一并解锁

工作树里 `Services/FeishuCard.cs` 的在途改动把 `ResolveChannels` 的 `list` 变成
`ReadConfigured()` 返回的 `IReadOnlyList`，随后仍调用 `list.Add`，编译错误 CS1061。
按原意补 `.ToList()`（复制同一批渠道，行为不变），恢复可编译；该文件属于另一项在途工作。

## 遗留

- 同一类判定还有未收口的写入点：`OnSendBegin` 会清 `InputText`、`ApplyLoadCompletedAsync` /
  `ApplyLoadFailedAsync` 会改 `SessionText` / `ActiveSessionTitle`。它们在 Super 表面下同样只该由
  Super 自己写；本轮只收口用量与页头状态，未动的部分留给后续。
- 真实模型的近距离回归未跑：本轮用 mock 宿主验证判定链路，Super 环的数值本身已在上一轮
  （`2026-12-17-super-context-usage.md`）用生产 `CaptureUsage` 覆盖。
