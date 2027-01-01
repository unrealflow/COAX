# 缺少 Grok CLI 时本地与 SSH 远端自动官方安装（2027-01-01）

## 目标

执行机器（本机与 SSH 远端 Windows 主机）没有 Grok CLI 时，默认 Grok 会话启动前自动调用 xAI 官方安装脚本，
安装成功后重新解析可执行文件并继续启动；其他 agent（`CommandOverride`，如 kimi / codex）与显式
`ExecutablePath` 不受影响，绝不触发安装。

官方安装方式：

- Windows：`%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -Command "irm https://x.ai/cli/install.ps1 | iex"`（回退 `pwsh.exe` / `powershell.exe`），安装到 `%USERPROFILE%\.grok\bin\grok.exe`。
- Unix：`curl -fsSL https://x.ai/cli/install.sh | bash`。

## 设计

### 本地

- `desktop/Coax.Acp/GrokLocation.cs`
  - 新增 `TryResolveExecutable()`：`~/.grok/bin/grok(.exe)` → `PATH`，找不到返回 `null`；`ResolveExecutable()` 改为调用它并保留原有 `FileNotFoundException` 语义与消息。
  - 新增 `EnsureExecutableAsync(Action<string>? log, CancellationToken ct)`：初始解析失败后经静态 `SemaphoreSlim(1,1)` 单飞并二次检查；异步拉起安装器，异步读取 stdout/stderr（避免管道写满死锁），15 分钟超时，超时或取消时 `Kill(entireProcessTree: true)`；失败抛出含 exit code / 超时与安装器输出尾部（最多 1200 字符）的 `InvalidOperationException`；安装成功后重新解析并返回新路径。
  - 安装过程全部 `await` + `ConfigureAwait(false)`，不阻塞 UI 线程。
- `desktop/Coax.Acp/Grok/GrokConnection.cs`
  - `StartAsync` 开头调用 `EnsureGrokExecutableAsync`，位于 leader 接入与 `GrokLaunchProfile.Create` 之前；因此本地 leader（`LeaderExecutable`）与本地 stdio（`GrokLaunchProfile.Create`）都会重新解析到新路径。
  - 仅当 `CommandOverride` 与 `ExecutablePath` 均为空时触发；`CommandOverride` 非空时 `ResolveLaunchExecutable()` 返回 null，不要求远端/本地 grok 存在。
  - 远端模式下当 `Profile.GrokExecutable` 为空时经 `Task.Run` 调 `SshRemote.EnsureGrokExecutable`，不占用 UI 线程。
- `desktop/Coax.Acp/Leader/GrokLeaderControl.cs`
  - `OpenAsync` 本地分支未指定 `ExecutablePath` 时改用 `GrokLocation.EnsureExecutableAsync`，对无活跃会话的控制连接同样生效。

### SSH 远端

- `desktop/Coax.Acp/Remote/RemoteHostSource.cs`（Windows PowerShell `Add-Type` 现场编译，保持 C# 5 语法）
  - 新增 `grok.install` op：走既有 token 校验；静态锁 `GrokInstallGate` 串行化安装。
  - 先查 `%USERPROFILE%\.grok\bin\grok.exe` 与 `PATH`，命中直接回 `ok\t<base64 路径>`，不运行安装器。
  - 缺失时以完整路径 Windows PowerShell（回退 PATH 中的 `powershell.exe` / `pwsh.exe`）运行官方脚本；stdout/stderr 用后台任务异步拷贝，15 分钟超时，超时调用 `KillTree` 杀进程树。
  - 结束后重新解析路径：成功回 `ok\t<base64 路径>`；失败、超时或安装后仍缺失回 `err\t<base64 诊断>`，诊断含 exit code 与输出尾部。
- `desktop/Coax.Acp/Remote/SshRemote.cs`
  - 新增同步阻塞方法 `EnsureGrokExecutable(Action<string>? log)`：经静态 `SemaphoreSlim(1,1)` 并发门 + 二次检查，`CallWithTimeout(16 分钟, "grok.install", token)` 调用远端 op；成功后重建 `SshHostProfile`（保留 `Home` / `LocalAppData` / `ShellExe`）更新 `Profile.GrokExecutable`；失败抛 `SshRemoteException`。
  - 远端 leader（`RemoteLeaderExecutable` → `SshRemoteLeader.EnsureStarted`）与远端 stdio（`LaunchProfile.Create` → `SshAgentDuplex.Open`）都读取同一份更新后的 `Profile.GrokExecutable`。

### 日志

简洁英文，经现有会话日志回调输出：

- `[grok] not found; installing Grok CLI via official installer...`
- `[grok] installed at <path>`
- `[grok] installer failed (exit=<code>): <output tail>`
- `[remote] grok not found; installing on host...`
- `[remote] grok installed at <path>`

## 失败语义

| 场景 | 结果 |
|---|---|
| 本地安装器非零退出 / 启动失败 | 抛 `InvalidOperationException`，含退出码或启动错误与输出尾部 |
| 本地安装器 15 分钟超时 | 杀进程树，抛 `InvalidOperationException`，含超时与输出尾部 |
| 本地安装完成但仍找不到 grok | 抛 `InvalidOperationException`，含查找路径与输出尾部 |
| 取消令牌触发 | 杀进程树并抛出 `OperationCanceledException` |
| 远端 op 失败 / 超时 / 找不到 | daemon 回 `err\t<base64 诊断>`；`SshRemote` 抛 `SshRemoteException`（含 exit code 与输出尾部） |
| 多会话并发启动 | 本地与远端各由静态单飞门串行，第二个调用在二次检查命中已安装路径，只安装一次 |
| `CommandOverride` / 显式 `ExecutablePath` | 完全不触发自动安装与路径解析 |

## 补充修复：`preset.Command = "grok"` 解析与缓存

验收发现默认 `~/.chatacp/agents.json` 的 grok 预设为
`{ id: "grok", command: "grok", args: ["agent","--always-approve","stdio"] }`，
`MainWindowViewModel.Agent.cs` 的 `BuildProfile` 与 `WorkerPool.LaunchAsync` 会把 `preset.Command`（裸命令
`"grok"`）填进 `GrokSessionOptions.ExecutablePath`。上一版 `EnsureGrokExecutableAsync` 看到非空
`ExecutablePath` 即跳过安装，且 leader / stdio 仍直接使用 `"grok"`；Windows 官方安装器不刷新 `PATH`，
新装的 `~/.grok/bin/grok.exe` 不会被裸命令找到。

修复（`GrokConnection` 内统一解析并缓存 `_resolvedExecutable`）：

- `CommandOverride` 非空（kimi / codex 等）保持完全不解析、不安装、不改行为。
- **本机**：`ExecutablePath` 为空，或 `Trim` 后是不带目录的裸命令 `grok` / `grok.exe`（不区分大小写）时，
  先 `GrokLocation.TryResolveExecutable()`（`~/.grok/bin` → `PATH`），仍缺失则
  `GrokLocation.EnsureExecutableAsync` 官方安装并缓存绝对路径；显式路径位于 `~/.grok/bin` 且文件不存在
  （失效旧路径）也走解析/安装；其它显式路径（`Coax.MockAgent.exe`、自定义路径、任意不存在路径）保持原行为、不安装 grok。
- **SSH 远端**：`ExecutablePath` 为空或裸命令 `grok` / `grok.exe` 时，使用 `remote.Profile.GrokExecutable`，
  为空则经 `Task.Run` 调 `remote.EnsureGrokExecutable` 安装后缓存并返回远端 Profile 绝对路径；
  `ExecutablePath` 已是远端 Profile 路径时直接使用；其它显式路径保持原行为。
- `LeaderExecutable`、`ResolveLaunchExecutable`、`RemoteLeaderExecutable` 优先使用缓存/解析后的绝对路径，
  本地 stdio、本地 leader、远端 stdio、远端 leader 均不再依赖裸命令与 PATH；mock 模式（显式存在的 `Coax.MockAgent.exe`）不受影响。
- `GrokLeaderControl.OpenAsync` 的 SSH 分支：`options.ExecutablePath` 为空且 `remote.Profile.GrokExecutable` 为空时，
  先经 `Task.Run` 调 `remote.EnsureGrokExecutable` 再连接 leader。

## 已验证

- `pwsh -File build.ps1 -Dev -Fast`：所有项目 0 warnings / 0 errors（补充修复后复跑）。
- 从 `RemoteHostSource.cs` 抽取守护进程源码，用 Windows PowerShell 5.1 `Add-Type`（C# 5 编译器）单独编译通过。
- `https://x.ai/cli/install.ps1` HEAD 请求返回 HTTP 200（仅验证可达，未执行安装）。
- 本机已存在 `%USERPROFILE%\.grok\bin\grok.exe`，未改写本机安装。

## 未验证项

- 真实缺 Grok 的本机上从安装到 `local leader` / `local stdio` 启动的端到端流程（为不覆盖本机现有 `~/.grok` 未执行安装器）。
- 真实 SSH 远端 Windows 主机缺 Grok 时的 `grok.install` 端到端安装与随后 leader / stdio 启动。
- 裸命令 `"grok"` / 失效 `~/.grok/bin` 路径在真实默认预设下的安装与启动时序（本轮为代码审查 + 构建验证）。
- 真实运行中的 15 分钟超时杀进程树、非零退出诊断与并发单飞时序（仅代码层面核对）。
- 安装脚本执行后当前进程 `PATH` 是否刷新不影响结果：解析优先直查 `~/.grok/bin/grok.exe`（官方安装落点）。
