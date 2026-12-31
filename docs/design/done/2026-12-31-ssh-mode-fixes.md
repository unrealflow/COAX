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

## 验证与限制

- `pwsh -File build.ps1 -Dev -NoKill`：0 warning / 0 error（含 Coax.AcpHost）。
- 临时探针：代理注入、会话列表/分批读取、粘贴图片远端落盘、远端图片白名单、远端 `fs.head` 均通过。
- 仍存限制：`GrokTranscriptLog` 仍按本机路径读取 `~/.grok/sessions/.../updates.jsonl`；SSH 模式下回放历史依赖
  远端 leader 的 `session/load` 重放，若需磁盘快速回放需再实现远端按范围读取。
