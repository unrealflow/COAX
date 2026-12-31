# todo_complete 状态解限 + SSH 模式完成修复（2026-12-31）

> 关联：`done/2026-12-18-todo-complete-status-gate.md`（旧黑名单闸门）、
> `done/2026-12-31-todo-completion-superagent-gate.md`（完成申请语义）、
> `done/2026-12-31-ssh-remote-mode.md`（SSH 模式结构）。

## 1. 需求

1. `todo_complete` 不再受 `TODO_NOT_ACTIVE` 等状态限制。
2. 修复 SSH 模式下 `todo_complete` 无法正常完成任务的问题。

## 2. 根因

- 状态闸门（`TodoAutopilot.CompleteToolAsync`）对 `Pending` / `Cancelled` 直接返回
  `TODO_NOT_ACTIVE`；待做项（如队列重建后落在 Pending 的条目）无法自报完成。
- SSH 模式有两处链路断裂：
  1. **证据 / 检查项验证跑在本机**：`TodoEvidenceVerifier` 直接用 `File.Exists` / `FileInfo` /
     `File.ReadAllText` / `Directory.EnumerateFileSystemEntries` 与本地 `TaskRunner`；
     SSH 模式下工作区在远端（`WorkspaceStore` / `WorkspaceBackends.Current` 才是真实工作区），
     文件类检查报 "File does not exist"，命令类检查在错误机器上执行 → `todo_complete` 永远复核失败。
  2. **远端 agent 够不到本机 loopback 端点**：`BuildSessionMcpServers` 在 SSH 模式直接返回 `[]`
     （不下发 `chatacp-todo`），`OwnerCreateTodoSessionAsync` 注入的 `COAX_TODO_BRIDGE_URL`
     是本机 `127.0.0.1:<port>`，远端主机访问不到；远端会话因此没有可用的 `todo_complete` 通道。

## 3. 改动

| 文件 | 改动 |
|---|---|
| `desktop/Coax.Desktop/Services/Todo/TodoAutopilot.cs` | `CompleteToolAsync` 去掉 Pending / Cancelled 状态闸门；任何未完成状态（含 Pending / Cancelled / Paused / Blocked / Failed）都进入证据复核，通过后按既有分支落 Done（`RequireSuperVerification=false`）或 Review；Done 仍返回 `alreadyDone`。 |
| `desktop/Coax.Desktop/Services/McpBridge.cs` | `todo_complete` 工具描述同步为「不设状态限制」；新增 `Port`；`BuildMcpServers` / `BuildServerEntries` 支持 `baseUrl` 覆盖（SSH 反向转发地址）。 |
| `desktop/Coax.Desktop/Services/HostToolBridge.cs` | 新增 `Port`（给 SSH 反向转发用）。 |
| `desktop/Coax.Desktop/Services/Todo/TodoEvidenceVerifier.cs` | 文件 / grep / 命令全部改走 `IWorkspaceBackend`（默认每次取 `WorkspaceBackends.Current`，可注入）：`TryStat` / `ReadBytes` / `ListDirectory` / `ShellAsync`；SSH 模式下检查和证据在远端主机执行；审批回调仍保留在命令执行前。 |
| `desktop/Coax.Acp/Remote/SshRemote.cs` | 新增 `SshReverseForward` 与 `OpenReverseForward(localPort)`：独立 `ssh -N -o ExitOnForwardFailure=yes -R 127.0.0.1:0:127.0.0.1:<localPort>`，从 OpenSSH 的 `Allocated port N for remote forward` 行解析远端端口，返回远端可达 URL；Dispose 杀进程撤销；`BuildSshArgs` 增加 `logLevel` 参数（反向转发用 INFO 才能拿到分配行）。 |
| `desktop/Coax.Desktop/Services/WorkspaceRuntime.cs` | 新增 `EnsureRemoteBridgeUrl()` / `EnsureRemoteMcpUrl()`：SSH 模式下按需开反向转发并缓存（端口变化或进程死亡时重开），`StopLoopbackServicesAsync` / `DisposeAsync` 释放。 |
| `desktop/Coax.Desktop/ViewModels/MainWindowViewModel.Todo.cs` | `BridgeCredential()` 与 `OwnerCreateTodoSessionAsync` 注入的桥 URL 在 SSH 模式改用反向转发后的远端可达地址。 |
| `desktop/Coax.Desktop/ViewModels/MainWindowViewModel.Agent.cs` | `BuildSessionMcpServers` 在 SSH 模式经反向转发下发 `chatacp-todo`（其余本机 MCP 端点仍不下发）；转发失败时退回不下发。 |
| `desktop/Coax.Desktop/Services/Todo/TodoAutopilot.cs` / `ViewModels/MainWindowViewModel.Todo.cs` | `ITodoAutopilotHost.ApproveExecutionAsync` 默认无审批面返回 `PERMISSION_REQUIRED`；窗口宿主覆写为走 `AgentAutoApprove`（默认开 → 放行）或同一张 Super 审批卡，MCP `todo_complete` 带命令检查项不再恒定卡在 `PERMISSION_REQUIRED`。 |

## 4. 验证

- `pwsh -NoProfile -File build.ps1 -Dev -Fast` → 0 warning / 0 error（退出码 0）。
- 本机模式 `TodoEvidenceVerifier` 走 `LocalWorkspaceBackend`（`IsRemote=false`，行为等同原本地
  System.IO + shell）；`todo-bound` 探针启动无异常、`err.txt` 0 字节。
- **未验证**：本机 SSH 目标端口 2222 当前未监听（本机未运行 sshd），`OpenReverseForward`
  与 SSH 模式端到端 `todo_complete`（远端会话收到 `chatacp-todo`、反向转发回本机桥、远端执行检查项）
  未做真实宿主实测；需在有 sshd 的目标上重跑：SSH 模式 `probe.ps1 shot todo-bound`（或真实 TODO 队列）
  并检查日志 `[ssh] reverse forward ready remote=127.0.0.1:<port> -> local=127.0.0.1:<port>` 与
  `90-mainpanel`/TODO 报告中的 `todo_completed` 事件。
- 未改 SSH 模式下其它本机 MCP 端点（`chatacp-tools` / `chatacp-context` / `chatacp-workers` 仍不下发）。
