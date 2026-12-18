# dsh-cua 改走 AcpHost 按需中转：可被 dsh 更新器直接关闭，下次调用自动重启（2026-12-18）

> 状态：已完成（AcpHost / COAX 侧代码、单测、真实中转链路探针；桌面 GUI 端到端目视未做）。

## 1. 需求与结论

- 需求：承载 `dsh-cua`（`DeepSeek Harness.exe --profile cua-mcp`）的进程必须能被
  `.\update-dsh-desktop.cmd` 直接关掉（更新器按安装目录路径前缀快照并结束进程），
  COAX 下次使用计算机操作时检测到未启动再自动重启。
- 根因（此前）：`dsh-cua` 作为 ACP 会话的 stdio MCP server 由 agent / Grok leader 派生，
  挂在长期存活的进程树里，更新器按安装目录快照会看到 `DeepSeek Harness (PID …)` 并因杀不掉而
  轮询 45 秒后失败。
- 结论：COAX 的会话 MCP 条目改为指向 `Coax.AcpHost.exe` 托管的 HTTP 端点 `/mcp/cua`；
  AcpHost 在首次 `tools/call` 时才派生 `dsh-cua` 子进程（运行安装目录的 exe），
  子进程是 AcpHost 的普通子进程、不挂在 agent / leader 树里：
  - 更新器可以直接结束它（路径前缀命中）；AcpHost 本身在 COAX 安装目录外，不受影响；
  - 子进程退出后不自动重启，下一次 `tools/call` 发现无存活子进程再按当前配置派生；
  - AcpHost 退出时（含 JobObject kill-on-close）一并清理子进程。

## 2. 链路

```
COAX (McpBridge)  ── 启动 ──>  Coax.AcpHost.exe  (HTTP 127.0.0.1:<port>, Bearer=primary token)
   │  session/new mcpServers: dsh-cua = { type: http, url: .../mcp/cua, Authorization: Bearer ... }
   │
   ▼
agent ── POST /mcp/cua ──> McpRelay ──> CuaSession
  initialize / tools/list / ping / resources/list / prompts/list / notifications：缓存 JSON 直接应答，不派生子进程
  tools/call（及其他未知方法）：
     1. 命名管道向桌面端发 {"coax":"cua.config"}，桌面端回 {launcher,args,cwd,env} 或 {ok:false,error}
     2. 已有子进程存活且签名（launcher+args+cwd+env）一致 → 复用
     3. 否则经 AgentSpawn.Spawn 派生安装目录下的 "DeepSeek Harness.exe"（JobObject KILL_ON_CLOSE）
        并向子进程发 initialize + notifications/initialized
     4. 转发 tools/call，按 id 路由回响应
  tools/list 的 schema 与 initialize 应答按本机 dsh 0.3.0-rc.3 实测原样固化
```

- `tools/call` 串行化（`SemaphoreSlim CallGate`），调用超时 12 分钟，`initialize` 45 秒，配置请求 5 秒。
- 配置实时取自桌面端当前状态：关闭计算机操作 / 未检测到 dsh 桌面版 / 切换 consent 后，
  下一次调用即按新配置处理；设置切换时桌面端还会重启中转宿主释放旧子进程。
- COAX 侧条目构建（`Services/DshComputerUse.cs`）：
  `BuildRelayServerEntry(url, token)` 生成 HTTP 条目；`BuildSpawnConfig(install, workspace, consent)`
  生成并序列化 `{launcher,args,cwd,env}`（env 含 `ELECTRON_RUN_AS_NODE=1`、`DSH_HOME`、
  `DSH_CUA_WORKSPACE`、`DSH_CUA_CONSENT`、`DSH_PERMISSION_MODE=read-only`）。
- `Services/McpBridge.cs`：新增 `/mcp/cua` 地址、`CuaConfig` 委托、`EnsureHttpListening()`、
  `RestartRelay()`（杀旧宿主树 → 同端口/管道/token 重启并重写 `~/.chatacp/mcp.coax.json`）、
  管道分支处理 `cua.config`。
- `ViewModels/MainWindowViewModel.ComputerUse.cs`：维护 `CuaRelaySnapshot`（enabled / install / consent），
  `ResolveCuaRelayConfig` 产出 `DshCuaConfigResult`，`RestartCuaRelays()` 在开关或 consent 变更时调用；
  `AppendComputerUseServer` 仅在 primary 会话追加 HTTP 条目。
- 设置页帮助文本改为说明「HTTP 中转、按需启动」；探针 `43-computer-use.probe.txt` 记录实际
  `entry` 与 `spawn` 配置。

## 3. 文件清单

| 文件 | 变更 |
|---|---|
| `desktop/Coax.AcpHost/CuaSession.cs`（新增） | `/mcp/cua` 会话核心：缓存应答、`tools/call` 配置拉取、按需派生/复用/杀掉子进程、JSON-RPC id 路由、退出清理 |
| `desktop/Coax.AcpHost/McpRelay.cs` | `/health` 列出 `/mcp/cua`；`/mcp/cua` 分支 + SSE 判定 `WantsSse` |
| `desktop/Coax.AcpHost/Program.cs` | 退出前调用 `CuaSession.Shutdown()` |
| `desktop/Coax.Desktop/Services/DshComputerUse.cs` | `BuildRelayServerEntry` / `BuildSpawnConfig` / `NormalizeConsent`、`DshCuaSpawnConfig`、`DshCuaConfigResult` |
| `desktop/Coax.Desktop/Services/McpBridge.cs` | `CuaUrl` / `CuaConfig` / `EnsureHttpListening` / `RestartRelay` / `cua.config` 管道应答 |
| `desktop/Coax.Desktop/Services/WorkspaceRuntime.cs` | 选项 `CuaConfig` 透传 |
| `desktop/Coax.Desktop/ViewModels/MainWindowViewModel.ComputerUse.cs` | 配置快照、中转配置解析、设置切换重启中转、按需检测安装 |
| `desktop/Coax.Desktop/ViewModels/MainWindowViewModel.Agent.cs` / `Probes.cs` | 注入 `services.Mcp` 与 `CuaConfig` |
| `desktop/Coax.Desktop/Views/MainWindow.Evidence.cs` / `MainWindow.axaml` | 探针记录 `entry` / `spawn`；设置页说明 |
| `desktop/Coax.Desktop.Tests/DshComputerUseTests.cs` | HTTP 条目形状、配置生成与 consent 兜底测试 |

## 4. 验证证据（2026-12-18，本机）

### 4.1 编译与单测

- `dotnet build desktop/Coax.AcpHost/Coax.AcpHost.csproj -c Release -p:UseSharedCompilation=false -v m`：
  **0 warning / 0 error**。
- `pwsh -File build.ps1 -Dev -Fast`：**0 Warning / 0 Error**。
- `dotnet test --filter "FullyQualifiedName~DshComputerUseTests|FullyQualifiedName~McpPolicyTests"`：
  **21 passed / 0 failed**。

### 4.2 真实中转链路探针（Node + 真实 `Coax.AcpHost.exe` + 本机 dsh 桌面版）

脚本临时放在 `%TEMP%\coax_cua_relay_probe.js`（已清理），用临时管道模拟桌面端应答 `cua.config`，
临时隔离 `DSH_HOME` / 工作区，安装目录为 `D:\Programs\DeepSeek Harness`：

```
health: {"ok":true,"endpoints":["/mcp/tools","/mcp/context","/mcp/workers","/mcp/todo","/mcp/cua"]}
[PASS] initialize -> serverInfo={"name":"dsh_cua","version":"0.3.0-rc.3"}
[PASS] tools/list (cached) -> cua_get_api_reference,cua_run_code,cua_reset
[PASS] initialize/tools/list did not spawn dsh-cua (procs=0, configRequests=0)
[spawn] started pid=107480 job=yes
[PASS] tools/call #1 -> ok len=16564 elapsed=1303ms newProcs=[{"pid":107480,"name":"DeepSeek Harness.exe"}] configRequests=1
updater snapshot: [{"pid":107480,"name":"DeepSeek Harness.exe"}]
[PASS] updater-style kill left 0 dsh-cua processes (no spontaneous respawn)
[spawn] started pid=118948 job=yes
[PASS] tools/call #2 after kill -> restarted dsh-cua [{"pid":118948,"name":"DeepSeek Harness.exe"}] elapsed=1183ms configRequests=2
[spawn] started pid=46768 job=yes
[PASS] host shutdown cleaned dsh-cua child
ALL-PASS
```

- 更新器模拟：按安装目录路径前缀快照（`Win32_Process.ExecutablePath.StartsWith`）→ `taskkill /F` →
  轮询 8 秒确认存活数为 0 → 再等 2.5 秒确认没有自发重启。
- 变体探针（结束 AcpHost 时不加 `/T`，仅 `host.kill()`）同样 `ALL-PASS`：
  子进程靠 JobObject kill-on-close 被清理，不依赖进程树击杀。
- 日志里的 `[spawn] spawn.exe D:\Programs\...` 是 `AgentSpawn` 记录「直连 exe 派生」的日志标签，
  不是额外包装进程；子进程由 AcpHost 直接 `CreateProcess` 并以挂起方式加入 JobObject 后恢复。

## 5. 未验证 / 限制

- 桌面 GUI 完整链路（设置页切换开关 → `RestartCuaRelays()` → `EnsureHttpListening()` /
  `RestartRelay()` → mock 会话调用）未在本轮做真机自动化；已编译并覆盖配置生成 / 条目形状单测。
- 真实 `cua_run_code` 鼠标操作未跑（会真的动鼠标）；重启会丢失 dsh-cua 进程内 REPL 状态
  （已打开的 application / window 对象），符合「进程被杀后重新启动」的语义。
- AcpHost 重启中转沿用同一端口，在真实桌面进程中尚未实测端口回收时序。
