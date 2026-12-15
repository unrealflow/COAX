# TODO 上报默认走宿主工具桥（纯 HTTP）与 MCP 端点失效修复（2026-12-15）

## 1. 现象与根因

会话内可用工具里没有 `todo_complete`：注入的 `chatacp-todo` / `chatacp-context` / `chatacp-tools` /
`chatacp-workers` 四个 MCP server 全部握手失败（`streamable_http_client` transport）。

排查链路与证据：

1. 运行实例是 `D:\SDK\COAX\artifacts\win-x64-aot\Coax.Desktop.exe`（pid 64428），该目录**只有**
   `Coax.Desktop.exe`，没有 `Coax.AcpHost.exe`、也没有 `Coax.MockAgent.exe`。
2. `McpBridge.Start()` → `AcpHostTransport.StartMcpRelay()` 依赖 `ResolveHostPath()`；
   包内缺宿主时返回 null，于是只起了桌面侧命名管道，没有 HTTP 监听。
3. `~/.chatacp/mcp.coax.json` 写到 `url=http://127.0.0.1:62542`、`listenerPid` 为空；
   `Get-NetTCPConnection` 实测 62542 不在监听。注入给 agent 的端点因此连不上。
4. 包由 `desktop\publish-aot.ps1 -SkipMockAgent` 产出，而该脚本把 ACP 宿主的发布挂在
   `if (-not $SkipMockAgent)` 上（`:143`）。`publish.ps1` 早已拆成独立的 `-SkipAcpHost`，
   并在注释里写明「顺带跳过宿主是静默降级」；AOT 脚本没跟上。

结论：**不是 MCP 协议或注入配置的问题，是发布包缺宿主可执行文件**。

## 2. 改动

| 文件 | 改动 |
|---|---|
| `desktop/publish-aot.ps1` | 新增 `-SkipAcpHost`；宿主发布只受它控制；跳过时写 `ACPHOST-MERGE-SKIPPED.txt` 并告警 |
| `desktop/build-aot.ps1` | `Coax.AcpHost.exe` 恒列入「产物齐备」检查；`-SkipMockAgent` 只决定 mock |
| `Services/McpBridge.cs` | 新增 `HttpListening`；监听从可用时 `BuildMcpServers` 返回空并记日志，不再向 agent 注入死端点；清单新增 `listening` 字段 |
| `Services/HostToolBridge.cs` | 白名单新增 `todo_complete` / `todo_block` / `todo_note`，转发到本工作区 `TodoAutopilot.McpAsync`（与 MCP 同一实现与证据复核）；无调度器时不广告 |
| `Services/WorkspaceRuntime.cs` | 构造 `HostToolBridge` 时注入 `Autopilot.McpAsync` 委托 |
| `Services/Contracts/CoaxIpcContract.cs` | 登记三个新工具名（契约单测按白名单对账） |
| `Services/Todo/TodoAutopilot.cs` | 首回合提示词默认给宿主工具桥 HTTP 通道（清单文件 / `POST /call` / 可照抄的 body）；去掉「MCP 工具」措辞；续跑与驳回提示指向首回合说明 |

MCP 侧完全保留：`chatacp-todo` 端点、六个 `todo_*` 工具定义、primary 注入、
`McpPolicy` 写工具判定均未改动；Super-agent 提示词原本只写工具名，未新增 MCP 相关措辞。

## 3. 验证（2026-12-15）

编译：

- `pwsh -File build.ps1 -Dev -Fast`：0 warning / 0 error。
- `dotnet build desktop\Coax.Desktop.Tests\...`：0 warning / 0 error（按用户要求未运行测试）。

HTTP 入口（dev 产物 + 隐藏桌面 + `CHATACP_HOME` 重定向，mock agent）：

- `/health` 的 tools 含 `todo_complete,todo_block,todo_note`。
- `POST /call {"name":"todo_note",...}` → `{"ok":true,"noted":true}`。
- `POST /call {"name":"todo_complete",...}` → `{"ok":true,"weakEvidence":true,...}`；
  `queue.json` 的 `status` 变 `done`，`events.jsonl` 写入 `todo.note` / `todo.completed`。
- 同一实例 `mcp.coax.json` 出现 `listenerPid=86412`、`listening=true`；`POST /mcp/todo`
  的 `tools/call` 与 HTTP 返回同一业务错误 `TODO_UNKNOWN_ID`（证明端点已活）。

打包：

- `desktop\publish-aot.ps1 -SkipMockAgent -SkipSpike -OutputDir artifacts\aothost-check`
  → `ACPHOST-MERGE added=1`；产物里 `Coax.AcpHost.exe` 存在、`Coax.MockAgent.exe` 不存在；
  79.9 MiB / 14 files。旁路目录已删除。

## 4. 未验证与风险

- 当前运行中的实例仍是旧包：`artifacts\win-x64-aot` 需要重建并重启 Coax 才会带上宿主；
  本会话无法在运行中自我替换。重建前 MCP 端点依旧不可用（HTTP 入口不受影响）。
- 真实 agent 回合里模型按新提示词自行读清单并发 HTTP 请求未跑（本次用 curl 等价请求验证）。
- 提示词默认读 `~/.chatacp/host-bridge.json`，被其他存活进程占用时 Coax 写
  `host-bridge.coax.json`（提示词已同时覆盖两个路径）。
- 目前只开放 `todo_complete` / `todo_block` / `todo_note`；`todo_list` / `todo_get` /
  `todo_append_check` 仍只走 MCP 端点。
