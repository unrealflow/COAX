# SSH 远端开发模式（2026-12-31）

对标 VS Code Remote-SSH 的首版实现：通过启动参数启用 SSH 模式，agent 会话与远端工作区操作全部运行在远端主机，
Super Agent / Mail / Automation / TODO / 通知 / 设置等与远端环境无关的功能留在本机。

## 启用

- 桌面参数：`--ssh <[user@]host 或 ssh config Host 别名>`，可选 `--ssh-port <n>`、`--ssh-identity <path>`。
- 脚本透传：`run.ps1 -Ssh <target> [-SshPort <n>] [-SshIdentity <path>]`；`probe.ps1 shot <场景>` 同样支持这三个参数。
- 未显式给 `--cwd` 时工作区 = 远端用户主目录；给了则按远端路径解释。
- 远端 Windows 默认终端（OpenSSH `HKLM:\SOFTWARE\OpenSSH\DefaultShell`）必须是 `pwsh`：
  连接时自动检查并尝试设置；失败则弹出提示（含管理员修复命令）并以 `SSH-CONNECT-FAILED` 退出 2，不继续启动。

## 结构

- 远端主机守护进程 `Coax.Acp/Remote/RemoteHostSource.cs`：由桌面经 SSH 上传 gzip 源码，在远端用
  PowerShell 5.1 `Add-Type` 编译到 `%LOCALAPPDATA%\Coax\bin\coax-remote-<hash>.exe`，经 WMI `Win32_Process.Create`
  脱离 SSH 会话启动；只监听 127.0.0.1，请求必须携带随机 token。
- 传输 `Coax.Acp/Remote/SshRemote.cs`：本机 `ssh -N -L` 端口转发到远端守护进程；一次性引导命令经 cmd 批处理
  + 本地临时文件重定向（Windows OpenSSH 的管道 stdin/stdout 不可靠）。启动脚本较短，避免 cmd 8191 字符上限。
- 会话：`SshRemoteLeader` 在远端拉起 `grok agent leader`（按 SSH 目标固定 socket 路径）并经 TCP 隧道 + 远端
  `relay`（命名管道中继）接入；leader 不可用时回退远端 stdio（`SshAgentDuplex`）。`GrokConnection` 的接入、
  回退、宿主恢复、leader 重连均已分流到远端，主会话与 worker 共用同一远端模式。
- 反向 fs / 终端桥：`HostIo` 适配点把 `WritePipeline` / `TextCodec` / `WorkspacePolicy` / `HostFileService`
  的文件访问分流到远端主机（守卫、EOL/BOM、回读校验语义不变）；`GrokTerminalBridge` 在远端模式改用守护进程
  的 `term.start/read/kill/free` 执行并轮询输出。
- 桌面工作区：文件树、文件查看/缓存、Quick Open、git/SCM、会话历史列表与重命名/删除、终端分别经
  `RemoteFs` / `RemoteSessions` / `TerminalViewModel` 走远端；图片解码改为取远端字节后内存解码。
- 本机 MCP 工具桥在远端会话暂不下发（远端访问不到本机 127.0.0.1 端点）。
- 实例隔离：SSH 实例的单实例互斥体与转发管道按目标单独分组，可与常规 COAX 及其他目标并存。

## 验证（本机目标 `13021@127.0.0.1:2222`，身份文件 `uu_vscode_ed25519`）

- `build.ps1 -Dev -Fast`：0 warning / 0 error。
- 临时控制台探针（未入库）：连接、`hello`、列目录、文件读/写、`SshRemote.RunProcess`、`HostIo` 远程读写、
  远端终端、远端 leader `ensure + relay 握手（client_id=1, binary=1.0.122）` 全部通过；
  `GrokFsBridge` 读写经 `WritePipeline` 通过；`GrokTerminalBridge` 远端命令输出与 `exitCode=0` 通过。
- 探针构建以 `--ssh ... --mock --autorun ... --shot ... --shot-exit --shot-quiet` 运行：远端主机拉起远端
  MockAgent，`PROBE-STAGE evidence.start` → `fold.ready` → 多张截图阶段正常推进（`70-fold-start` 等），
  默认工作区为远端主目录。
- 失败路径：`--ssh-port 1` 时退出码 2、stderr 输出 `SSH-CONNECT-FAILED ...`。
- 本机 `HKLM:\SOFTWARE\OpenSSH\DefaultShell` 原为空（远端命令走 cmd）；验证时经提权设置为
  `C:\Program Files\PowerShell\7\pwsh.exe`，之后连接日志为 `remote default shell OK`，SSH 远端命令仍正常。

## 未验证 / 限制

- fold 探针在 SSH 模式下只观察到多个截图阶段推进，未等待整轮 `probe.json` 收尾断言。
- 远端默认终端自动修改失败分支（非管理员 SSH 会话 → 提示并中止）仅实现并做了同类权限拒绝验证，
  未在真实非管理员且默认终端非 pwsh 的机器上完整走一遍弹窗中止流程。
- 会话历史列表/重命名/删除、文件树/查看器/QuickOpen/SCM/终端的远端 UI 路径未逐一做场景级验证。
- 远端 MCP 端点注入未实现；逐字命令行预设（kimi/codex 等）在远端按原样命令执行，未专门验证远端安装。
