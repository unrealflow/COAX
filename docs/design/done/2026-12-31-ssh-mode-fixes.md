# SSH 模式功能修复（2026-12-31）

## 1. Grok 启动统一使用所在机器系统代理（SSH / 非 SSH）

- 根因：`EnvSanitize.DefaultRegQuery` 调 `reg query` 时未给含空格的键路径加引号，导致本机系统代理探测始终为空；
  远端主机自带的 WMI 守护进程也不注入系统代理，远端 `grok agent leader` 无外网访问能力（`_x.ai/billing` 鉴权失败）。
- 修复：
  - `EnvSanitize` 修正 `reg query` 参数引号，并新增 `ApplyMachineSystemProxy(env)`：系统代理启用时强制写入
    `HTTP_PROXY/HTTPS_PROXY/NO_PROXY`（大小写成对）；本机与远端启动路径共用同一口径。
  - 本机：`GrokConnection.BuildLeaderEnv`（私有 leader）、`GrokLeaderDiscovery.SpawnLeaderAsync`（共享 leader）、
    `Coax.AcpHost.Program`（stdio agent）在拉起 Grok 前注入本机系统代理。
  - 远端：`RemoteHostSource` 直接读取远端注册表 `HKCU\...\Internet Settings`，`NewPsi` 与 `ReadEnv` 后
    强制写入远端系统代理，覆盖调用方 env 中的代理键（leader / stdio agent / 终端 / run 子进程全部生效）。
- 验证：目标机系统代理为 `127.0.0.1:18780`；本机 `ApplyMachineSystemProxy` 得到 6 个 key；远端 `cmd /c echo %HTTP_PROXY%`
  输出 `http://127.0.0.1:18780/`，即使调用方传入 bogus `HTTP_PROXY` 也被系统代理覆盖。

## 2. Session history 为空

- 根因：`RemoteSessions.List` 解析远端脚本输出 `S|sid|title|cwd|created|updated|model|numMessages`（8 列）时，
  过滤条件写成了 `f.Length < 9`，所有行都被跳过。
- 修复：门槛改为 8 列；列映射与本地 `GrokSessionDisk.ParseSummary` 对齐。
- 验证：远端探针 `RemoteSessions.List(C:\Users\13021)` 返回 4 条，`SessionDiscovery.ReadBatches` 汇总 4 条。

## 3. 粘贴图片 / 文件路径仍为本机

- 根因：粘贴位图落本机 `%TEMP%\coax-paste-*.png` 后把本机绝对路径写入 `@` 提及；剪贴板文件、附件选择器同样
  直接插入本机路径，远端 agent 读不到。
- 修复：新增 `RemoteStaging`：SSH 模式下
  - 粘贴位图写入远端 `%LOCALAPPDATA%\Temp\coax-paste-*.png` 再插入远端路径（上传失败提示并保留本地路径）；
  - 剪贴板文件 / 附件选择器文件先上传到远端 temp 再引用；
  - 本机模式不改行为。
- 同类修复（远端图片读写）：
  - `RemoteFs` 新增 `TryFileInfo / TryReadBytes / TryReadHead`（远端优先，回退本机），远端主机新增 `fs.head`；
  - `ImageDecoder`、`AgentContentPolicy`、`MarkdownView` 像素探测、`Rows` 工具图片、`ComposerViewModel`
    附件/路径预览全部支持远端图片路径与远端白名单（远端用户目录/临时目录）；
  - 粘贴图片前预览、灯箱、Markdown 内联图与工具缩略图在 SSH 模式下走远端字节解码。

## 4. SSH 模式无法打开终端

- 现象：终端页签显示 `术语 'C:\Program' 不会被识别为 cmdlet……`，随后 `Connection to 127.0.0.1 closed.`。
- 根因：`TerminalViewModel.BuildRemoteStartOptions` 用双引号包裹远端 shell 路径拼出
  `"C:\Program Files\PowerShell\7\pwsh.exe" -NoLogo ...`；本地 `ssh.exe` 按 Windows 参数规则解析命令行时
  剥掉双引号，远端默认终端 pwsh（`-Command`）收到未加引号的 `C:\Program` 并把它当命令名。
- 修复：远端命令改用 PowerShell 调用运算符加单引号（路径内单引号双写）：
  `& 'C:\Program Files\PowerShell\7\pwsh.exe' -NoLogo -NoProfile -NoExit [-EncodedCommand <b64>]`。
- 验证：
  - 本机 `13021@127.0.0.1:2222` 直连复现：双引号写法返回 `术语 'C:\Program' 不会被识别`（exit=1）；
    `& '...'` 写法输出 `PROBE-OK`（exit=0），按 `TerminalHost` 原样命令行带 `-EncodedCommand`
    定位工作区后输出 `CWD=D:\SDK\COAX`。
  - `pwsh -File build.ps1 -Dev -Fast -NoKill`：0 warning / 0 error。
  - `pwsh -File scripts/agent/probe.ps1 shot terminal-pages -Ssh 13021@127.0.0.1 -SshPort 2222 -SshIdentity ...`
    快探针：exit=0，截图终端显示远端 PowerShell 提示符 `PS C:\Users\13021>` 且回显探针发送的
    `Write-Output COAX-TP-3`。

## 5. SSH 模式终端输入 grok 后版面错乱

- 现象：SSH 模式终端里输入 `grok` 启动全屏 TUI 后，欢迎页文字在 68 列面板里按 120 列排版并被折行叠印，
  菜单与边框错位（与历史 ConPTY 尺寸失配问题同源）。
- 根因：控件模式首个终端页签没有网格提示，`BuildStartOptions` 回退到 `120x30` 创建 PTY；面板挂载并测量出实际
  `68x40` 后，`TerminalViewModel.SyncHostGrid` 只调用未运行的 `_host.Resize`。独立 PTY 宿主 / SSH 会话下
  `_ptySession` 才是真实会话，其尺寸一直停在 `120x30`，远端 `ssh -tt` 与 grok 因此按 120 列布局。
- 修复：
  - `SyncHostGrid` 优先对 `_ptySession` 做尺寸比较与 `Resize`，仅在没有会话时回退 `_host.Resize`。
  - `TerminalPanel.AttachConnection` 成功后立即调用 `SyncControlGrid()`，让首次排版在 attach 之前完成的网格也能推给会话。
- 验证：
  - `pwsh -File scripts/agent/probe.ps1 build -Force`：0 warning / 0 error。
  - SSH 模式下 `probe.ps1 shot terminal-pages`：修复前 `term-1` 为 `size=120x30`（`term-2/3` 为 `68x40`）；
    修复后 `term-1/2/3` 均为 `size=68x40`，探针 exit=0。
  - SSH 模式终端运行真实 `grok` TUI（`COAX_PROBE_TERM_TUI=1`）：`68-term-tui.probe.txt` 的屏幕文本按 68 列
    正常居中排版（`Resume session ctrl+r`、`Grok Build  1.0.122`、输入框边框完整），`host=remote ... size=68x40`。
    该探针本身不带断言，`probe.json` 为 `incomplete`（退出码 2），仅作布局取证。

## 验证与限制

- `pwsh -File build.ps1 -Dev -NoKill`：0 warning / 0 error（含 Coax.AcpHost）。
- 临时探针：代理注入、会话列表/分批读取、粘贴图片远端落盘、远端图片白名单、远端 `fs.head` 均通过。
- 仍存限制：`GrokTranscriptLog` 仍按本机路径读取 `~/.grok/sessions/.../updates.jsonl`；SSH 模式下回放历史依赖
  远端 leader 的 `session/load` 重放，若需磁盘快速回放需再实现远端按范围读取。
