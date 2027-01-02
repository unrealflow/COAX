# 基线后功能变动 SSH 链路复核与反向转发 Host 校验修复（2027-01-02）

## 范围

复核 `a91342e`（上次 SSH 修复基线）之后的会话 / 运行时 / UI / CLI 安装链路变动在 SSH 模式下的行为：
`b57f35f` / `ac0d33b`（Grok CLI 自动安装与裸命令解析）、`812faa0`（审批策略、命令注册、TODO 完成链、
注入 MCP 展示基础）、`8633adb`（New Session 原地替换）、`f7d724e`（排队消息出队）、`990bb5c`（Master 草稿保留）、
`2c5e37d`（Files JSON 查看器）、`2781428`（MCP 工具结构化展示）、`0ac7711` / `53a5a0f`（Light 主题）。

## 确认并修复的 SSH 缺陷

### 1. ssh -R 反向转发到本机 TODO 桥 / MCP 中继被 Host 校验拒绝（403）

- 根因：`WorkspaceRuntime.EnsureRemoteForward` 用 `ssh -R 127.0.0.1:0:127.0.0.1:<localPort>` 打开反向转发，
  远端会话拿到的 URL 是 `http://127.0.0.1:<remotePort>`，HTTP `Host` 头因此是 `127.0.0.1:<remotePort>`；
  而 `HostToolBridge.HandleAsync` 与 `Coax.AcpHost/McpRelay.HandleAsync` 都只用本机监听端口调用
  `LocalEndpointPolicy.HeadersAllowed(host, origin, port)`，`remotePort != localPort` 时固定回 403。
  这会让 `812faa0` 在 SSH 模式下发 `chatacp-todo` 与 `COAX_TODO_BRIDGE_URL` 的链路全部不可用。
- 修复：
  - `HostToolBridge.SetForwardHostPort(int)` 记录反向转发远端端口，`HandleAsync` 同时接受本机端口或该转发端口的
    `Host` / `Origin`（仍拒绝其它主机 / 端口，未改共享 `LocalEndpointPolicy`）。
  - `McpBridge.SetForwardHostPort(int)` 记录远端端口并在中继运行时重启中继进程，经
    `AcpHostTransport.StartMcpRelay` / `BuildMcpRelayStartInfo` 透传 `--mcp-forward-port`；
    `Coax.AcpHost` 解析该参数并传给 `McpRelay.RunAsync` / `HandleAsync`，同样放行该转发端口。
  - `WorkspaceRuntime.EnsureRemoteForward` 在打开 / 重建转发后登记 `opened.RemotePort`，失败或
    `DisposeRemoteForwards` 时清零。
  - `SshRemote.OpenReverseForward` 异常路径补杀 / 释放已启动的 ssh 进程，避免异常时遗留转发进程。

## 未改动 / 确认符合预期的项

- SSH 缺 Grok CLI：`EnsureGrokExecutableAsync`（`GrokConnection`）按裸命令 / 空路径触发远端安装并缓存绝对路径，
  `CommandOverride` 与其它显式路径不触发；`SshRemote.EnsureGrokExecutable` 单飞 + 二次检查，重建
  `SshHostProfile` 保留 `Home` / `LocalAppData` / `ShellExe`；`RemoteHostSource` 的 `grok.install` 源码用
  Windows PowerShell 5.1 `Add-Type`（C# 5）编译通过；`GrokLeaderControl` SSH 分支空路径缺 Grok 时先安装再连。
- SSH 审批 / 命令注册在桌面本地执行；TODO 证据校验经 `WorkspaceBackends.Current` 走
  `SshWorkspaceBackend`（远端文件与 shell），执行点授权回调在本地宿主审批。
- New Session 原地替换 / 排队出队 / 草稿保留不新增本机路径依赖：新会话沿用远端 cwd / boundDirectory / 槽位，
  旧会话经远端 leader 连接关闭；SSH 下 Worker 槽位仍按既有 `WorktreeLinks` 明确返回不支持，
  历史档案仍按文档声明的限制由远端 leader `session/load` 重放（`GrokTranscriptLog` 只读本机磁盘）。
- Files 查看器读文本经 `TextCodec.ReadOrNull` → `HostIo`（SSH 已安装远端适配），JSON 行模型与复制均基于
  已加载文本 / `RemoteFs`；MCP 工具展示为纯字符串解析，工具图片路径经 `RemoteFs`；Light 主题只改资源与样式。

## 验证

- `pwsh -NoProfile -File build.ps1 -Dev -Fast -NoKill`：全部项目 0 warnings / 0 errors。
- Windows PowerShell 5.1 `Add-Type` 单独编译 `RemoteHostSource.Source`：`COMPILE-OK`。
- 真实 OpenSSH 反向转发（本机 `13021@127.0.0.1:2222`）输出 `Allocated port N for remote forward to 127.0.0.1:<local>`；
  启动 `Coax.AcpHost.exe --mcp-port <local> --mcp-forward-port <N>` 后经远端端口请求 `/health` 返回
  `HTTP/1.1 200 OK {"ok":true}`；未带 `--mcp-forward-port` 时同请求 403，错误 Host 端口仍 403。
- 未验证：本机未运行完整桌面 GUI + SSH 场景端到端（避免探针改写工作区状态），未来在有隔离 SSH 环境时补
  `TODO` 反向转发真实 `todo_complete` 与 `HostToolBridge` 调用链的宿主级验证。
