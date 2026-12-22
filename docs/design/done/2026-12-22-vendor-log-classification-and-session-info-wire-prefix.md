# vendor 日志分类与 ACP 扩展方法线名（2026-12-22）

> 状态：已完成（代码 + 单测 + mock 探针 + 真实 grok 1.0.116 线缆探测）。

## 1. 结论

- `vendor` 分类的运行日志是 grok agent 发来的 `_x.ai/*` 协议通知（queue/changed、announcements/update、mcp/server_status、session/setup 等），不是错误。此前 Inspector 按类别把 `vendor` / `permission` 一律标红，并把 `vendor` 设为 `warn` 级别，导致默认 info 下满屏红色噪声。
- `x.ai/session/info unavailable: ... Method not found (permanent=True)` 是真故障：ACP 扩展方法在线上的名字带前导下划线，客户端发的 `x.ai/session/info` 少了下划线。实测 grok 1.0.116 对 `x.ai/session/info` 回 `-32601 Method not found`，对 `_x.ai/session/info` 正常返回 `{context:{used:3014,total:400000}}`。
- 同类方法 `x.ai/session/update_mcp_servers` 同样少下划线；实测 `_x.ai/session/update_mcp_servers` 返回 `{ok:true}`。

## 2. 根因与证据

### 2.1 vendor 行标红

- `InspectorViewModel.AppendDiagnostic` 原写 `IsError = category is "vendor" or "permission"`；`Scoped.Inspector.axaml` 的 `.insEventRow.error` 把徽标和正文染成错误色。
- `MainWindowViewModel.Settings.LevelOfCategory` 原来把 `vendor` / `permission` / `error` 都映射为 `warn`，而 `error` 反而只落到缺省 `info`。
- `vendor` 类别同时被用于真实失败日志（`MainWindowViewModel.Overlays.cs` 的「新建 worker 会话失败」「清空当前对话失败」），正常协议通知与失败混在同一分类。

### 2.2 扩展方法线名

- 参考实现 ChatACP 的 `callExtension`（`src/acp-module/acp/agent.ts:2856`）统一发送 `` `_${method}` ``，注释写明 wire method 是 ACP-spec 下划线形式。
- COAX 的 `GrokProtocol.Billing` 已是 `_x.ai/billing`；`Vendor.SessionInfo` / `McpServersUpdateMethod` / `SessionCompact` 原为 `x.ai/...`，少了前导下划线。
- `Coax.MockAgent` 只实现 `x.ai/session/info`，`B2aGrokSessionTests` 也按同名断言，所以 mock 探针一直绿，真实 agent 一直失败。

真实 grok 1.0.116 原始线缆探测（`grok agent --always-approve --no-leader stdio`，临时 cwd，无 prompt、零额度）：

| 请求方法 | 响应 |
|---|---|
| `x.ai/session/info` | `{"error":{"code":-32601,"message":"Method not found"}}` |
| `_x.ai/session/info` | `{"result":{"result":{... "context":{"used":3014,"total":400000,...}}}}` |
| `x.ai/session/update_mcp_servers` | `-32601 Method not found` |
| `_x.ai/session/update_mcp_servers` | `{"result":{"result":{"ok":true}}}` |

## 3. 改动面

| 层 | 落点 | 做了什么 |
|---|---|---|
| ACP 协议常量 | `desktop/Coax.Acp/GrokProtocol.cs` | `SessionInfo` → `_x.ai/session/info`；`McpServersUpdateMethod` → `_x.ai/session/update_mcp_servers`；`SessionCompact` → `_x.ai/session/compact`（compact 是否受支持未验证） |
| ACP 日志 | `GrokSessionState.cs`、`GrokSession.cs`、若干注释 | 日志与注释随线名更新 |
| Mock | `desktop/Coax.MockAgent/Program.cs` | 改 `case "_x.ai/session/info"`；补 `_x.ai/session/update_mcp_servers` 回 ok |
| 日志级别 | `MainWindowViewModel.Settings.cs` | `LevelOfCategory` 改 `internal`：`error → error`，`vendor → debug`，`permission` 落 `info`，其余不变 |
| 校验器 | `InspectorViewModel.cs` | `IsError = category is "error"` |
| 失败日志 | `MainWindowViewModel.Overlays.cs` | 新建 worker 会话失败、清空当前对话失败的类别 `vendor → error` |
| 单测 | `B2aGrokSessionTests.cs`、`InspectorViewModelTests.cs` | 线名断言改为 `_x.ai/...` + 新增常量测试；Inspector 改测 error 标红、vendor / permission 不标红 + 新增级别表 Theory |

## 4. 证据

- `pwsh -File build.ps1 -Dev -Fast`：0 Warning / 0 Error（`Coax.Acp`、`Coax.Desktop`、`Coax.MockAgent` 均成功）。
- `dotnet test desktop/Coax.Desktop.Tests/Coax.Desktop.Tests.csproj -c Release --filter "FullyQualifiedName~InspectorViewModelTests|FullyQualifiedName~B2aGrokSessionTests"`：23 / 23 通过；新增用例明细 9 / 9 通过。
- mock 上下文窗口探针（`COAX_PROBE_CTXWINDOW=1`，留证 `artifacts/probe/ctxwin-20261222`）：`[CW1] modelWindow=2,000,000 reported=635,000 effective=635,000`、`[CW4] ok=True`、err 0。mock 只认 `_x.ai/session/info`，若客户端仍发无下划线方法则 reported 回落模型窗口、探针会失败。
- 真实 grok 1.0.116 线缆探测见 §2.2（两条 `_x.ai/...` 成功，两条无下划线 -32601）。

## 5. 已知边界

- `_x.ai/session/compact` 只按 ACP 扩展形式统一加了下划线；grok 1.0.116 二进制里未搜到该方法名，实际支持与否未验证。
- 真实宿主全链路（桌面端 `-Live` 会话日志出现 `_x.ai/session/info -> context.total=...`）未跑，避免消耗额度；线名已由原始 ACP 探测与 mock 探针双向验证。
- 真实宿主的 Inspector 截图目视未单独复测；IsError 与级别映射由单测钉住。
