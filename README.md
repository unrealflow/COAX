<p align="center">
  <img src="docs/assets/logo.png" width="112" height="112" alt="COAX logo">
</p>

<h1 align="center">COAX</h1>

<p align="center">
  <strong>原生 Windows 桌面 AI 编码工作台</strong><br>
  ACP Agent 会话 · 主从工作区 · 自动化 · TODO 队列 · 邮箱 · MCP 工具桥
</p>

<p align="center">
  <a href="https://github.com/unrealflow/COAX/actions/workflows/aot-gate.yml"><img src="https://github.com/unrealflow/COAX/actions/workflows/aot-gate.yml/badge.svg?branch=main" alt="aot-gate CI"></a>
  <img src="https://img.shields.io/badge/platform-Windows%2010%2F11%20x64-0078D4?logo=windows11&logoColor=white&style=flat-square" alt="Platform">
  <img src="https://img.shields.io/badge/.NET-11-512BD4?logo=dotnet&logoColor=white&style=flat-square" alt=".NET 11">
  <img src="https://img.shields.io/badge/Avalonia-12-8B5CF6?style=flat-square" alt="Avalonia 12">
  <img src="https://img.shields.io/badge/publish-NativeAOT-success?style=flat-square" alt="NativeAOT">
  <img src="https://img.shields.io/badge/protocol-ACP-informational?style=flat-square" alt="ACP">
  <img src="https://img.shields.io/github/license/unrealflow/COAX?color=blue&style=flat-square" alt="License">
</p>

<p align="center">
  <a href="README.en.md">English</a> · <strong>简体中文</strong>
</p>

<p align="center">
  <img src="docs/assets/screenshots/main-dark.png" alt="COAX 深色主界面" width="920">
</p>

**COAX** 是一个面向 ACP（Agent Client Protocol）Agent 的原生 Windows 桌面工作台：把多工作区会话、文件与终端、Git 变更、主从协作、定时自动化、TODO 队列、邮箱与通知收进同一个低开销的桌面应用。

它不依赖 VS Code，也不依赖 Node.js；界面用 Avalonia 12 与 .NET 11 编写，发布为自包含目录包（约 106 MiB），并提供 NativeAOT 发布轨道。**开箱即是一个完整的编码 Agent 工作站。**

## ✨ 核心亮点

- **🤖 为 ACP Agent 而生**：内置 ACP 会话内核，支持 Grok CLI（`grok agent … stdio`）与 Super Agent（`Coax.AgentHost` 独立进程）；执行机（含 SSH 远端）缺少 Grok CLI 时自动按官方脚本安装；提供工具调用折叠、轨迹视图、子代理时间线、上下文用量与压缩摘要。
- **🧭 主从工作区（Master-Worker）**：把一个工作区转换为 Master-Worker 组，首个会话自动成为 Master，后续会话依次绑定 `.vscode/.wci/worktrees/devN` 作为 Worker。Master 通过专属 `chatacp-master` MCP 端点（`worker_list / create / send / wait / cancel / delete`）派活、等待、取消与回收，Worker 完成后自动回报并推送通知。
- **📦 开发日常一站式**：多工作区会话、文件树与文件预览、Quick Open、源码管理（Git 变更/差异/丢弃）、多标签终端（ConPTY）、Markdown 渲染、`@` 文件引用与斜杠命令。
- **⏰ 自动化（Automation）**：按 cron 在工作区里定时触发 Agent 回合，任务定义落在 `.vscode/.wci/automation/jobs.json`；支持暂停、启用与搜索。
- **✅ TODO 队列与 Autopilot**：待办按 `Pending / Running / Awaiting verification / Needs You / Done` 流转，Autopilot 自动推进，证据校验器核验完成依据。
- **📬 通知与邮箱**：飞书通知渠道（Webhook / OpenAPI / lark-cli）与应用内 toast；内置 IMAP 邮箱面板，支持账户、匹配规则、审批队列与邮件转 TODO，凭据经 DPAPI 加密保存。
- **🔌 MCP 工具桥**：桌面内置多套本机 MCP 端点（`context / master / todo / tools / workers`），外部 MCP 服务器与工具可接入会话；Super Agent 与工作流共享同一工具桥。
- **🌐 SSH 远程工作区**：文件读写、终端、MCP 中继与反向端口转发经由 SSH 守护进程在远端工作区完成。
- **🎨 主题与细节**：内置深色/浅色主题与壁纸主题包、自有动效开关、文字缩放；圆角、间距、时长全部走统一令牌。
- **🧠 零 token 记忆**：上下文压缩摘要写入 `.vscode/.wci/memory/compactions.md`，超过阈值后在本地合并进 `store.md`（不调用模型），并可通过 `memory_search` 检索。
- **⚡ 原生性能**：自包含发布、无 PDB、约 106 MiB；渲染默认 ANGLE，支持 Vulkan / WGL / 软件光栅回退与 RenderDoc 抓帧。

## 📸 界面预览

| 深色主界面 | 浅色主界面 |
| --- | --- |
| ![深色主界面](docs/assets/screenshots/main-dark.png) | ![浅色主界面](docs/assets/screenshots/main-light.png) |
| **壁纸主题包** | **TODO 队列与 Autopilot** |
| ![壁纸主题](docs/assets/screenshots/theme-wallpaper.png) | ![TODO 队列](docs/assets/screenshots/todo-queue.png) |

<p align="center">
  <img src="docs/assets/screenshots/master-worker.png" alt="主从工作区" width="560"><br>
  <sub><strong>主从工作区（Master-Worker）</strong>：Master 会话通过 <code>chatacp-master</code> MCP 驱动 dev0… 槽位，Worker 完成后自动回报</sub>
</p>

## 🚀 快速开始

**环境要求**

| 依赖 | 说明 |
| --- | --- |
| Windows 10 / 11 x64 | 发布包自包含 .NET 运行时，无需单独安装 |
| PowerShell 7 | 运行仓库根目录的 `build.ps1` / `run.ps1` |
| .NET SDK 11.0.101+ | 仅从源码构建时需要（见 `global.json`） |
| Git | 构建与源码管理面板需要 |
| Grok CLI（可选） | 实发 Agent 时需要；本机或 SSH 执行机缺失时自动按官方安装脚本安装（仍需完成 CLI 认证） |

**零额度跑起来（Mock 模式，不消耗模型额度）**

```powershell
git clone https://github.com/unrealflow/COAX.git
cd COAX
pwsh -File build.ps1      # 发布合规包（Release / win-x64 / 自包含 / 无 PDB）到 artifacts\win-x64-stage
pwsh -File run.ps1        # 启动应用，默认 --mock，零额度体验完整界面
```

**接入真实 Agent**

```powershell
pwsh -File run.ps1 -Live  # 使用本机 Grok CLI 实发
```

**开发迭代**

```powershell
pwsh -File build.ps1 -Dev -Fast   # 只编 Coax.Desktop，快速验证改动
pwsh -File run.ps1 -Dev           # 用开发产物启动
```

更多参数（`-Force`、`-NoKill`、`-Shot`、`-OutDir` 等）见脚本头部注释与下方「构建与验证」。

## 🧱 架构一览

```mermaid
flowchart TB
    UI["Coax.Desktop<br/>Avalonia 12 · MVVM"]
    ACP["Coax.Acp<br/>ACP 会话内核 · 子代理时间线"]
    GROK["Grok CLI<br/>ACP over stdio"]
    AH["Coax.AgentHost<br/>Super Agent 进程"]
    MCP["Coax.AcpHost<br/>本机 MCP 中继"]
    CORE["ChatACP.WorkerServer.Core<br/>Workers · Workflow(Rhai) · MCP"]
    MAIL["Coax.MailService<br/>IMAP · 邮件 MCP"]

    UI --> ACP --> GROK
    UI --> AH
    UI --> MCP --> CORE
    UI --> MAIL
```

| 目录 / 项目 | 职责 |
| --- | --- |
| `desktop/Coax.Desktop` | 桌面壳、全部视图与视图模型、主题与探针 |
| `desktop/Coax.Acp` | ACP 会话内核、Grok 启动与协议适配、转录记录 |
| `desktop/Coax.AcpHost` | 本机 MCP 中继与 ACP 宿主传输，多权限令牌隔离 |
| `desktop/Coax.AgentHost` | Super Agent 独立进程：模型目录、工具桥、会话投影 |
| `desktop/Coax.AgentProtocol` / `Coax.SuperAgent` | Agent 协议、模型目录、上下文与推理预设 |
| `desktop/Coax.MailService` | IMAP 邮箱与邮件 MCP 服务 |
| `desktop/Coax.MockAgent` | 零额度 mock agent，支撑开发与探针取证 |
| `desktop/Coax.Spike` | 离线场景与 AOT 校验器 |
| `server/ChatACP.WorkerServer.Core` | 复用的核心资产：AcpClient、Workers、Workflow/Rhai、MCP、文本差异与写管线 |
| `docs/design` | 180+ 篇设计与验收记录（`README.md` 为索引），`docs/rendering.md` 讲渲染管线 |

## 🛠 构建与验证

| 脚本 / 工具 | 作用 |
| --- | --- |
| `build.ps1` | 默认发布合规包到 `artifacts\win-x64-stage`；`-Dev` 开发编译（保留 PDB）；`-Dev -Fast` 只编桌面工程；`-Force` 干净重编；`-NoKill` 遇到占用退出码 3 |
| `run.ps1` | 校验清单后启动；默认 Mock + 合规包，`-Live` 实发，`-Dev` 用开发产物，`-Cwd` 指定工作区，`-AutoRun` 自动发一轮 |
| `desktop/publish-aot.ps1` | NativeAOT 发布（目录形态、自包含，含 analyzer / trim / 体积闸门） |
| `desktop/run-aot.ps1 -Live` | 运行 AOT stage 产物 |
| `scripts/agent/probe.ps1 shot <场景>` | 真实宿主探针：截图 + 布局树 + 样式旁证 + 断言（`-Full` 全量取证，`-NoBuild` 复用探针产物） |
| `desktop/Coax.Spike` | 离线场景校验器（CI 中跑 20 个离线场景） |
| `desktop/Coax.Desktop/Controls` + `Themes` | 主题令牌、控件模板与动效约定 |

```powershell
# 全量发布（自包含、无 PDB，约 106 MiB）
pwsh -File build.ps1

# 真实宿主探针：主从工作区场景（29 项断言 + 截图/布局树/样式回读）
pwsh -File scripts/agent/probe.ps1 shot master-worker -Full

# NativeAOT 离线校验（CI aot-gate 同款入口）
pwsh -File desktop/publish-aot.ps1 -MaxSizeMB 160
```

CI（`.github/workflows/aot-gate.yml`）在每次 PR 与 push 到 `main` 时执行 NativeAOT 发布与离线 Spike 场景；推送前请在本地跑通 `build.ps1 -Dev -Fast` 与受影响的探针场景。

## 🗺 路线图与状态

COAX 正在活跃开发中，主从工作区 P0 已落地并通过真实宿主探针验收，后续能力（任务面板、更细粒度的 Worker 职责、cleanup 策略等）记录在 [`docs/design/BACKLOG.md`](docs/design/BACKLOG.md)。当前发布目标为 Windows x64；SSH 远程工作区、壁纸主题与 AOT 发布轨道持续打磨中。

## 🤝 参与贡献

欢迎提交 Issue 与 Pull Request：

- 提 Bug 请使用 [Bug Report 模板](.github/ISSUE_TEMPLATE/bug_report.yml)，附上复现步骤、系统版本与相关截图/日志。
- 提需求请使用 [Feature Request 模板](.github/ISSUE_TEMPLATE/feature_request.yml)，说明使用场景与期望效果。
- 提交 PR 前请阅读 [`CONTRIBUTING.md`](CONTRIBUTING.md) 与 `agent.md`：主线保持线性历史（rebase，禁 merge 提交）、提交说明用中文、涉及的行为改动附带真实宿主或探针证据。

## 📄 许可证

本项目以 [MIT License](LICENSE) 开源。第三方组件与参考项目许可见 [`THIRD-PARTY-NOTICES`](THIRD-PARTY-NOTICES)（含 CodeAlta BSD-2-Clause 等）。

<p align="center"><sub>如果 COAX 对你有帮助，欢迎点一个 ⭐ Star，让更多人看到这个原生桌面 Agent 工作台。</sub></p>
