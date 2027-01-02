<p align="center">
  <img src="docs/assets/logo.png" width="112" height="112" alt="COAX logo">
</p>

<h1 align="center">COAX</h1>

<p align="center">
  <strong>A native Windows desktop workbench for ACP coding agents</strong><br>
  ACP agent sessions · Master-Worker workspaces · Automation · TODO queue · Mailbox · MCP tool bridge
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
  <strong>English</strong> · <a href="README.md">简体中文</a>
</p>

<p align="center">
  <img src="docs/assets/screenshots/main-dark.png" alt="COAX dark main window" width="920">
</p>

**COAX** is a native Windows desktop workbench for ACP (Agent Client Protocol) agents. It brings multi-workspace sessions, files and terminal, Git changes, Master-Worker orchestration, scheduled automation, a TODO queue, a mailbox and notifications into one low-overhead desktop app.

It depends on neither VS Code nor Node.js. The UI is built with Avalonia 12 and .NET 11, ships as a self-contained folder package (~106 MiB), and has a NativeAOT release track. **Out of the box, it is a complete coding-agent workstation.**

## ✨ Highlights

- **🤖 Built for ACP agents**: an ACP session kernel with Grok CLI (`grok agent … stdio`) and Super Agent (`Coax.AgentHost` standalone process); the CLI is installed automatically via the official script when missing on local or SSH execution machines; collapsible tool calls, trajectory view, subagent timeline, context usage and compaction summaries.
- **🧭 Master-Worker workspaces**: convert a workspace into a Master-Worker group. The first session becomes Master, later sessions bind to `.vscode/.wci/worktrees/devN` as Workers. Master drives them through the dedicated `chatacp-master` MCP endpoint (`worker_list / create / send / wait / cancel / delete`), and is notified when Workers finish.
- **📦 Everyday developer essentials**: multi-workspace sessions, file tree and preview, Quick Open, source control (Git changes / diffs / discard), multi-tab terminal (ConPTY), Markdown rendering, `@` file mentions and slash commands.
- **⏰ Automation**: cron-scheduled agent turns inside a workspace, stored in `.vscode/.wci/automation/jobs.json`, with pause / enable / search.
- **✅ TODO queue and Autopilot**: `Pending / Running / Awaiting verification / Needs You / Done` workflow with Autopilot progression and an evidence verifier.
- **📬 Notifications and mailbox**: Feishu channels (Webhook / OpenAPI / lark-cli) plus in-app toasts; a built-in IMAP mailbox with accounts, matching rules, an approval queue and mail-to-TODO planning; credentials encrypted with DPAPI.
- **🔌 MCP tool bridge**: built-in local MCP endpoints (`context / master / todo / tools / workers`); external MCP servers and tools plug into sessions; Super Agent and workflows share the same bridge.
- **🌐 SSH remote workspaces**: file access, terminal, MCP relay and reverse port forwarding run against a remote workspace daemon over SSH.
- **🎨 Themes and polish**: built-in dark/light themes and wallpaper theme packs, an in-app motion toggle and text scaling; radii, spacing and durations all come from shared tokens.
- **🧠 Zero-token memory**: compaction summaries are appended to `.vscode/.wci/memory/compactions.md` and merged locally into `store.md` past a threshold (no model call), searchable via `memory_search`.
- **⚡ Native performance**: self-contained publish, no PDBs, ~106 MiB; ANGLE by default with Vulkan / WGL / software rasterizer fallbacks and RenderDoc frame capture.

## 📸 Screenshots

| Dark main window | Light main window |
| --- | --- |
| ![Dark main window](docs/assets/screenshots/main-dark.png) | ![Light main window](docs/assets/screenshots/main-light.png) |
| **Wallpaper theme pack** | **TODO queue and Autopilot** |
| ![Wallpaper theme](docs/assets/screenshots/theme-wallpaper.png) | ![TODO queue](docs/assets/screenshots/todo-queue.png) |

<p align="center">
  <img src="docs/assets/screenshots/master-worker.png" alt="Master-Worker workspaces" width="560"><br>
  <sub><strong>Master-Worker</strong>: the Master session drives dev0… slots through the <code>chatacp-master</code> MCP endpoint and is notified when Workers finish</sub>
</p>

## 🚀 Quick Start

**Requirements**

| Dependency | Notes |
| --- | --- |
| Windows 10 / 11 x64 | The package is self-contained; no separate .NET runtime install needed |
| PowerShell 7 | Runs `build.ps1` / `run.ps1` at the repo root |
| .NET SDK 11.0.101+ | Needed for building from source only (see `global.json`) |
| Git | Needed for builds and the source control panel |
| Grok CLI (optional) | Needed for live agent turns; installed automatically via the official script when missing on the local or SSH execution machine (CLI authentication still required) |

**Run with zero quota (Mock mode)**

```powershell
git clone https://github.com/unrealflow/COAX.git
cd COAX
pwsh -File build.ps1      # publish the compliant package (Release / win-x64 / self-contained / no PDB) to artifacts\win-x64-stage
pwsh -File run.ps1        # launch with --mock by default; no model quota is consumed
```

**Use a real agent**

```powershell
pwsh -File run.ps1 -Live  # send turns through the local Grok CLI
```

**Inner loop**

```powershell
pwsh -File build.ps1 -Dev -Fast   # compile only Coax.Desktop for fast iteration
pwsh -File run.ps1 -Dev           # launch the dev build
```

More switches (`-Force`, `-NoKill`, `-Shot`, `-OutDir`, …) are documented in the script headers.

## 🧱 Architecture

```mermaid
flowchart TB
    UI["Coax.Desktop<br/>Avalonia 12 · MVVM"]
    ACP["Coax.Acp<br/>ACP session kernel · subagent timeline"]
    GROK["Grok CLI<br/>ACP over stdio"]
    AH["Coax.AgentHost<br/>Super Agent process"]
    MCP["Coax.AcpHost<br/>local MCP relay"]
    CORE["ChatACP.WorkerServer.Core<br/>Workers · Workflow (Rhai) · MCP"]
    MAIL["Coax.MailService<br/>IMAP · mail MCP"]

    UI --> ACP --> GROK
    UI --> AH
    UI --> MCP --> CORE
    UI --> MAIL
```

| Directory / project | Responsibility |
| --- | --- |
| `desktop/Coax.Desktop` | Desktop shell, views and view models, themes, probes |
| `desktop/Coax.Acp` | ACP session kernel, Grok launch and protocol adaptation, transcript recorder |
| `desktop/Coax.AcpHost` | Local MCP relay and ACP host transport with per-role token isolation |
| `desktop/Coax.AgentHost` | Super Agent standalone process: model catalog, tool bridge, session projection |
| `desktop/Coax.AgentProtocol` / `Coax.SuperAgent` | Agent protocol, model catalog, context and reasoning presets |
| `desktop/Coax.MailService` | IMAP mailbox and mail MCP service |
| `desktop/Coax.MockAgent` | Zero-quota mock agent for development and probes |
| `desktop/Coax.Spike` | Offline scenario and AOT validator |
| `server/ChatACP.WorkerServer.Core` | Reused core assets: AcpClient, Workers, Workflow/Rhai, MCP, text diff and write pipeline |
| `docs/design` | 180+ design and acceptance records (index in `README.md`); `docs/rendering.md` covers the render pipeline |

## 🛠 Build & Verification

| Script / tool | Purpose |
| --- | --- |
| `build.ps1` | Publishes the compliant package to `artifacts\win-x64-stage`; `-Dev` for a dev build (keeps PDBs); `-Dev -Fast` compiles the desktop project only; `-Force` clean rebuild; `-NoKill` exits with code 3 when files are locked |
| `run.ps1` | Verifies the manifest then launches; Mock + packaged build by default, `-Live` for real turns, `-Dev` for dev outputs, `-Cwd`, `-AutoRun` |
| `desktop/publish-aot.ps1` | NativeAOT publish (folder layout, self-contained, analyzer / trim / size gate) |
| `desktop/run-aot.ps1 -Live` | Launch the AOT stage build |
| `scripts/agent/probe.ps1 shot <scene>` | Real-host probe: screenshots + layout tree + style dump + assertions (`-Full` for full evidence, `-NoBuild` to reuse probe binaries) |
| `desktop/Coax.Spike` | Offline scenario validator (CI runs 20 offline scenarios) |
| `desktop/Coax.Desktop/Controls` + `Themes` | Theme tokens, control templates and motion conventions |

```powershell
# Full publish (self-contained, no PDB, ~106 MiB)
pwsh -File build.ps1

# Real-host probe: Master-Worker scene (29 assertions + screenshot/tree/style readback)
pwsh -File scripts/agent/probe.ps1 shot master-worker -Full

# NativeAOT offline gate (same entry as CI aot-gate)
pwsh -File desktop/publish-aot.ps1 -MaxSizeMB 160
```

CI (`.github/workflows/aot-gate.yml`) runs the NativeAOT publish and offline Spike scenarios on every PR and push to `main`. Before pushing, run `build.ps1 -Dev -Fast` and the probe scenes affected by your change locally.

## 🗺 Roadmap & Status

COAX is under active development. Master-Worker P0 has shipped and passed real-host probe acceptance; follow-up work (task panel, finer Worker roles, cleanup policies, …) is tracked in [`docs/design/BACKLOG.md`](docs/design/BACKLOG.md). The current release target is Windows x64; SSH remote workspaces, wallpaper themes and the AOT release track are being polished continuously.

## 🤝 Contributing

Issues and pull requests are welcome:

- File bugs with the [Bug Report template](.github/ISSUE_TEMPLATE/bug_report.yml); include reproduction steps, OS version and screenshots/logs.
- Request features with the [Feature Request template](.github/ISSUE_TEMPLATE/feature_request.yml); describe the use case and expected behavior.
- Before sending a PR, read [`CONTRIBUTING.md`](CONTRIBUTING.md) and `agent.md`: keep `main` history linear (rebase, no merge commits), write Chinese commit messages, and attach real-host or probe evidence for behavior changes.

## 📄 License

Released under the [MIT License](LICENSE). Third-party components and reference projects are listed in [`THIRD-PARTY-NOTICES`](THIRD-PARTY-NOTICES) (including CodeAlta BSD-2-Clause).

<p align="center"><sub>If COAX is useful to you, consider leaving a ⭐ Star so more developers can find it.</sub></p>
