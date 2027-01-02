# 基线后功能变动 SSH 链路复核与修复（2027-01-02）

## 范围

复核 `a91342e`（上次 SSH 修复基线）之后、含路径迁移 `4086054` 在内的产品提交在 SSH 模式下的行为。
三路并行复核：

- 工作区级存储、后台服务与工具链路：`d8964da`、`4086054`、`e7ac5f8`、`cd9d968`、`812faa0`（TODO 完成链、
  证据校验、Automation、TodoAutopilot）、`AgentAutomationLogs`、`SessionExportService`、`WorkflowEngine`。
- 主从工作区与 MCP：`8a9b7ac`、`d1bf7e3`、`f2e4597`、`6d42066`、`d838866`、`40315f4`、`a2327c8`、
  `990bb5c`、`e7ac5f8`（斜杠/注入部分）、`2781428`（master MCP 展示部分）、`4086054`（主从路径）。
- 会话、运行时、UI 与 CLI 安装：`b57f35f` / `ac0d33b`（Grok CLI 自动安装与裸命令解析）、`812faa0`（审批策略、
  命令注册、TODO 完成链运行时与 UI 部分）、`8633adb`（New Session 原地替换）、`f7d724e`（排队消息出队）、
  `990bb5c`（Master 草稿保留）、`2c5e37d`（Files JSON 查看器）、`2781428`（MCP 工具结构化展示）、
  `0ac7711` / `53a5a0f`（Light 主题）。

## 确认并修复的 SSH 缺陷

### 1. 工作区级验证日志、会话导出、自动化与工作流文件未走远端（`e9b0551`）

- `AgentAutomationLogs` 读验证日志写死本机 `.chatacp/validation`，与 `TaskRunner` 新落点不一致：改读
  `<workspace>/.vscode/.wci/validation`，列举 / 读取经 `WorkspaceStore`。
- `AutomationService`：git 快照在 SSH 走 `SourceControlService.RunResult` 远端进程；文件建议走
  `RemoteFs.WalkFilesCached`；`.git` 判断走 `WorkspaceStore`。
- `SessionExportService`：`sessions-export` 目录创建与写盘改走 `WorkspaceStore`，SSH 模式落远端。
- `WorkflowEngine`：工作流库目录枚举、打开文件轮询、scratch 读写、内置导出、运行报告与清理改走 `HostIo`；
  `ShowInExplorer` 在远端直接返回未展示；本机模式行为不变。

### 2. 主从工作区与 MCP 在 SSH 远端模式下的缺陷（`2978406`）

- SSH 模式 MCP 下发：主从工作区启用且会话为 master 时，经反向转发同时下发 `chatacp-master`，远端 Master
  可获得 `worker_list / create / send / wait / cancel / delete` 工具面。
- 远端会话发现与历史重开：`RemoteSessions` 扫描 / 重命名 / 删除的候选目录纳入主从槽位
  （`.vscode/.wci/worktrees/dev*`）并按全部候选过滤；`SessionDiscovery.FindSession` 在 SSH 走
  `RemoteSessions` 查远端会话；`FindSessionDirectory` 远端返回 null（保持既有回放限制：依赖远端 leader
  `session/load`）。
- 远端路径安全：`RemoteHostSource` 的 `fs.stat` 增加重解析点标记，`SshStatInfo` 增加 `IsReparsePoint`；
  `MasterWorkerStore.IsSafeWorkerDirectory` 在 SSH 下逐段经 `RemoteFs.Stat` 校验重解析点与目录，不再跳过
  junction / 重解析点检查。
- `WorktreeLinks`：SSH 下明确返回 `WORKTREE_LINKS_UNSUPPORTED` 及配置不生效提示。
- `SshRemote.OpenReverseForward` 异常路径补杀 / 释放已启动的 ssh 进程。

### 3. ssh -R 反向转发到 TODO 桥 / MCP 中继被 Host 校验拒绝（403）（`e7dabc3`）

- 根因：`WorkspaceRuntime.EnsureRemoteForward` 用 `ssh -R 127.0.0.1:0:127.0.0.1:<localPort>` 打开反向转发，
  远端会话拿到的 URL 是 `http://127.0.0.1:<remotePort>`，HTTP `Host` 头因此是 `127.0.0.1:<remotePort>`；
  而 `HostToolBridge.HandleAsync` 与 `Coax.AcpHost/McpRelay.HandleAsync` 都只用本机监听端口调用
  `LocalEndpointPolicy.HeadersAllowed(host, origin, port)`，`remotePort != localPort` 时固定回 403。
  这会让 SSH 模式下发 `chatacp-todo` / `chatacp-master` 与 `COAX_TODO_BRIDGE_URL` 的链路全部不可用。
- 修复（只放行实际反向转发端口，`LocalEndpointPolicy` 保持严格接口）：
  - `HostToolBridge.SetForwardHostPort(int)` 记录反向转发远端端口，`HandleAsync` 同时接受本机端口或该转发端口的
    `Host` / `Origin`（仍拒绝其它主机 / 端口）。
  - `McpBridge.SetForwardHostPort(int)` 记录远端端口并在中继运行时重启中继进程，经
    `AcpHostTransport.StartMcpRelay` / `BuildMcpRelayStartInfo` 透传 `--mcp-forward-port`；
    `Coax.AcpHost` 解析该参数并传给 `McpRelay.RunAsync` / `HandleAsync`，同样只放行该转发端口。
  - `WorkspaceRuntime.EnsureRemoteForward` 在打开 / 重建转发后登记 `opened.RemotePort`，失败或
    `DisposeRemoteForwards` 时清零。

## 未改动 / 确认符合预期的项

- 工作区状态文件（`automation/jobs.json`、`todo/*`、`memory/compactions.md` 与 `store.json`、`orchestrator`、
  `quick-open.json`、`session-flags.json`、`workflows`、`validation/last.log`、`agent/reports` 等）在 SSH
  模式均经 `WorkspaceStore` / `RemoteFs` / `IWorkspaceBackend` / `HostIo` 落到远端；`WorkspaceMemory`
  常量与 4086054 路径迁移一致；TODO 证据校验走 `SshWorkspaceBackend` 执行文件检查与命令。
- SSH 缺 Grok CLI：`EnsureGrokExecutableAsync` 按裸命令 / 空路径触发远端安装并缓存绝对路径，
  `CommandOverride` 与其它显式路径不触发；`SshRemote.EnsureGrokExecutable` 单飞 + 二次检查，重建
  `SshHostProfile` 保留 `Home` / `LocalAppData` / `ShellExe`；`RemoteHostSource` 的 `grok.install` 源码用
  Windows PowerShell 5.1 `Add-Type`（C# 5）编译通过；`GrokLeaderControl` SSH 分支空路径缺 Grok 时先安装再连。
- SSH 审批 / 命令注册在桌面本地执行；TODO 证据校验经 `WorkspaceBackends.Current` 走远端，执行点授权回调
  在本地宿主审批。
- New Session 原地替换 / 排队出队 / 草稿保留不新增本机路径依赖：新会话沿用远端 cwd / boundDirectory / 槽位，
  旧会话经远端 leader 连接关闭；SSH 下 Worker 槽位明确返回不支持，历史档案仍按文档声明的限制由远端 leader
  `session/load` 重放（`GrokTranscriptLog` 只读本机磁盘）。
- Files 查看器读文本经 `TextCodec.ReadOrNull` → `HostIo`（SSH 已安装远端适配），JSON 行模型与复制均基于
  已加载文本 / `RemoteFs`；MCP 工具展示为纯字符串解析，工具图片路径经 `RemoteFs`；Light 主题只改资源与样式。
- 主从状态读写均经 `WorkspaceStore` / `RemoteFs`；SSH 下 worktree 链接拒绝且不泄漏槽位；Master 注入、槽位编号、
  dev 目录计数与 worker_delete / purge 路径安全在远端路径下按现有口径工作。

## 验证

- `pwsh -NoProfile -File scripts/agent/probe.ps1 build -Force`：最终合并树影子构建全部项目 0 warnings / 0 errors。
- Windows PowerShell 5.1 `Add-Type` 单独编译 `RemoteHostSource.Source`：`COMPILE-OK`（并行复核阶段）。
- 真实 OpenSSH 反向转发（临时便携 sshd，本机 `13021@127.0.0.1:2222`）：`ssh -R 127.0.0.1:0:127.0.0.1:46222`
  分配到远端端口 5670；`Coax.AcpHost.exe --mcp-port 46222 --mcp-forward-port 5670` 经远端端口请求 `/health`
  返回 HTTP 200，伪造 `Host: evil.test:5670` 返回 403，本机端口 Host 返回 200；未带 `--mcp-forward-port`
  的实例以远端端口 Host 请求返回 403。
- SSH 桌面冒烟（临时便携 sshd 端口 22222、隔离远端临时工作区、影子探针构建）：连接成功并拉起远端守护进程 /
  会话，输出 `PROBE-STAGE evidence.start appMs=12219`、`fold.ready appMs=23575` 及至
  `70c-fold-chronology-open appMs=47354` 的截图阶段；远端工作区实际写出 `.vscode/.wci/quick-open.json`。
  该次探针未产出完整 `probe.json`，按未完成记录，不作为全绿验收依据。
- 未验证：完整桌面 GUI + SSH 下 `todo_complete` 经 `HostToolBridge` 的宿主级实测、SSH 模式 master-worker
  探针、跨主机远端路径与真实缺 Grok 的远端安装链路；`HostToolBridge` 与 `McpRelay` 共用同一精确端口校验
  逻辑，但 `HostToolBridge` 仅做代码与编译核对。
