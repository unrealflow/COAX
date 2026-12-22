# 上下文用量分母：采信 agent 上报的会话窗口（2026-12-15）

> 状态：已完成（代码 + `ContextWindowTests` 4 例 + 探针 `58-context-window.probe.txt` ok=True）。

## 1. 结论先说

COAX 的上下文环一直是「已用 token ÷ 250,000」——分母写死在缺省值上。模型换到 512k / 2M 档之后，
同一个用量会算出 4 倍 / 8 倍的百分比，环的颜色与「是否该压缩」的判断跟着失真。

现在分母按 ChatACP 的三级口径取值（`acp-module/chat/agent.ts` §getContextWindowTokens 的等价实现）：

1. **agent 上报的本会话窗口**：`x.ai/session/info` 的 `context.total`（会反映模型 override）；
2. **模型元数据**：`availableModels[]._meta` 的 `contextWindows` 最大值，其次 `totalContextTokens`；
3. **配置缺省**：`chatacp.contextWindow` 等价缺省 `250,000`（只在 1、2 都没有时兜底）。

ChatACP 的 `config.ts` 注释这一轮也改成了同一口径（「仅作为 agent 未上报时的回落」），COAX 与之一致。

## 2. 改动面

| 层 | 落点 | 做了什么 |
|---|---|---|
| ACP | `Coax.Acp/GrokProtocol.cs` | 新增 `Vendor.SessionInfo = "x.ai/session/info"`，并登记进 `CoaxIpcContract` 的 `acp.vendor` 表（契约测试按反射比对方法全集，漏登记会直接红） |
| ACP | `Grok.Acp/GrokSession.cs` | `_sessionContextWindow` / `_sessionInfoUnavailable` / `_contextWindowRefresh`；`ContextWindowChanged` 事件；`ModelContextWindow(modelId)`；`ContextWindowTokens`（上报值 ?? 模型值）；`SetSessionContextWindow`；`RefreshContextWindowAsync`（解 `{result:…}` 信封、`method_not_found` 后永久跳过、并发共享同一请求、`finally` 清 inflight） |
| ACP | 重置点 | `session/new` / `session/load` / `SetModelAsync` / `SetConfigOptionAsync`（configId 含 `model`）/ `PromptAsync` 末尾：先清上报值再异步问一次（模型可能变了，旧的 override 不能留） |
| 服务 | `Services/ContextBudget.cs` | `ResolveWindow(configured, reported)` 与 `ModelWindow(contextWindows, totalContextTokens)`，纯函数可单测 |
| VM | `SessionRuntime.ContextWindowTokens` | 会话级缓存，面板 / worker 环都读它 |
| VM | `ComposerViewModel` | `SetContextWindow(int?)` + `ContextWindowTokens()` 改实例方法（分母跟着会话走） |
| VM | `MainWindowViewModel.Agent.cs` | `Hook` 订阅 `ContextWindowChanged` 并立即 `ApplySessionContextWindow`；`ActivateSession` 切换时同步 |
| VM | `MainWindowViewModel.Session.cs` | `model_changed` 事件：带 `context_window_selection` 就直写，否则重新问一次 |
| VM | `MainWindowViewModel.Overlays.cs` | worker 环按该 worker 焦点会话的模型窗口算分母，刷新时通知 |

## 3. 为什么不直接用 `_meta.contextWindows`

模型元数据描述的是**这个模型的物理上限**，不是**这个会话的有效窗口**：Grok 允许按会话 / 组织
下发 override（企业配额、灰度、临时收紧），真实生效值只有 agent 自己知道。反过来只看模型元数据，
用户看到的分母会长期偏高、环永远显得很空。所以顺序必须是「会话上报值 → 模型值 → 缺省」。

## 4. 证据

**单测**（`desktop/Coax.Desktop.Tests/ContextWindowTests.cs`，4 例）：

| 例 | 断言 |
|---|---|
| `ResolveWindow_PrefersReportedThenConfiguredThenDefault` | 上报值优先；其次显式配置；都没才用缺省 250,000 |
| `ModelWindow_TakesMaxContextWindowsThenTotalTokens` | 模型元数据取 `contextWindows` 最大值，其次 `totalContextTokens` |
| `Percent_UsesReportedWindowForDonut` | 环的百分比用上报分母算（不是缺省值） |
| `Title_ShowsReportedCeiling` | 环的 tooltip / 标题显示上报分母 |

**探针** `COAX_PROBE_CTXWINDOW=1`（mock agent）：mock 的 `x.ai/session/info` 恒定报 635,000，
模型元数据里当前模型（grok-4.7）是 2,000,000：

```
[CW1] modelWindow=2,000,000 reported=635,000 effective=635,000
[CW2] afterSwitch(grok-4.6)=635,000 afterBack(grok-4.7-build-fast)=635,000
[CW3] preferReported=True notModelWindow=True notDefault=True survivesModelSwitch=True
[CW4] ok=True · 分母采信 agent 上报值，且与模型元数据无关
```

探针同时验证了「切模型后 agent 重新答的 session 值仍然优先」这条路（`survivesModelSwitch`）。

## 5. 已知边界

- 非 Grok agent（kimi / codex-acp）不实现 `x.ai/session/info`：调用报 `method_not_found`（-32601）后
  该会话**永久跳过**（`_sessionInfoUnavailable`），不再每回合打一次注定失败的 RPC。分母落到模型元数据。
  超时 / 通道重建这类瞬态失败不置位（2026-12-17 修订），下一回合 / 切模型时照常重试。
- `x.ai/session/info` 只用来读分母，**不用**它的 `used`：`used` 与回合末 `_meta.totalTokens` 口径不同，
  混用会让环在回合中途跳变。`used` 只进日志。
- 分母变了，**不重算历史回合的百分比**：环只反映当前回合，历史卡片上的注释保持写入时的值。

## 6. 2026-12-17 补丁：不答 / 答得慢时的分母兜底

- 症状：agent 不答 `x.ai/session/info` 时分母停在 250,000。旧证据（`artifacts/probe/ctxwin2`，mock 回 -32601）：
  `[CW1] modelWindow=2,000,000 reported=2,000,000 effective=250,000` —— 会话级缓存已拿到模型窗口，
  输入栏没拿到：`SetSessionContextWindow(null)` 值没变不广播，模型元数据到达时也没有投影点。
- 修复：`ApplySessionReadyAsync` 与 `Hook` 的 `ModelsChanged` 各补一次
  `ApplySessionContextWindow(runtime, Session.ContextWindowTokens)`；`_sessionInfoUnavailable` 只对
  `-32601 / method not found` 置位。
- 证据：旧 mock（12/04，早于该扩展）经 `-AgentPath` + `-NoLeader` 直连：
  `[CW1] modelWindow=2,000,000 reported=2,000,000 effective=2,000,000`、`[CW4] ok=True`（兜底分支）；
  新 mock 正常路径 `reported=635,000 effective=635,000` 仍 `ok=True`；`probe.ps1 shot context-panel -Full` 8/8；
  `ContextWindow|ContextUsagePanel` 单测 9/9；`build.ps1 -Dev -Fast` 0 warning / 0 error。

## 7. 2026-12-22 补丁：线名补下划线

- 症状：真实 grok 1.0.116 每个新会话都打 `x.ai/session/info unavailable: x.ai/session/info: Method not found (permanent=True)`，随后 `_sessionInfoUnavailable` 永久置位，分母落到模型元数据。
- 根因：ACP 扩展方法线上名带前导下划线（`_x.ai/session/info`）；`GrokProtocol.Vendor.SessionInfo` 少了 `_`，mock 也只实现了无下划线版本，所以探针未暴露。
- 修复与证据：`SessionInfo` / `McpServersUpdateMethod` / `SessionCompact` 改下划线形式；真实 grok 1.0.116 线缆探测 `x.ai/session/info` 回 -32601、`_x.ai/session/info` 返回 `{context:{used:3014,total:400000}}`；mock `context-window` 探针 ok=True。详情见 `2026-12-22-vendor-log-classification-and-session-info-wire-prefix.md`。
