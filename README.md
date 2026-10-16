# COAX — ChatACP 独立桌面版（Avalonia）

不依赖 VS Code、不依赖原版 ChatACP 扩展包的独立桌面实现。目标基准为
ChatACP 扩展（参照 `D:\SDK\ChatACP_Git` @ `f6e7111`，0.24.6），
各功能逻辑以 ChatACP 为唯一基准，通过「差异台账 + ACP 流量回放 + 磁盘产物对照」维持一致性。

## 结构

| 目录 | 内容 |
|---|---|
| `desktop/` | 全新 Avalonia 桌面端（`Coax.Desktop` 壳 + `Coax.Acp` 会话内核 + `Coax.Spike` 验证器 + `Coax.MockAgent` 零额度模拟 agent） |
| `server/ChatACP.WorkerServer.Core/` | 复用的 C# 核心资产（AcpClient、Workers、Workflow/Rhai、TextDiff、写管线等），桌面端 ProjectReference 引用 |
| `server/ChatACP.WorkerServer.Tests/` | Core 的单元测试 |
| `server/thirdparty/` | MCP 脚本（`*mcp.mjs`），由 Core 的 `AgentManager` 运行时加载 |
| `server/tests/TestAgent/` | Core 测试用的 echo-agent 假 agent |
| `docs/design/` | 设计文档（桌面端重构方案、nx→coax UI 映射表等） |

旧版遗留（Vue 3 SPA 浏览器面板、ASP.NET 宿主 `/api/*` RPC + SSE、WorkerCli 通知通道）已随
「彻底重构，不保留任何历史包袱」移除。

## 构建与验证

```powershell
cd D:\SDK\COAX\desktop
dotnet build Coax.slnx -c Debug
dotnet run --project Coax.Spike -c Debug -- all      # 三个场景，末行输出 RESULT: PASS/FAIL
dotnet run --project Coax.Spike -c Debug -- basic D:\path\to\workdir
```

`RESULT: PASS` 判据：basic 需 `stopReason=end_turn` 且助手文本含 `COAX-BASIC-OK`；bridge 需反向计数
（`fs/read_text_file`、`fs/write_text_file`、`terminal/create`）非零且写读一致；billing 需
`_x.ai/billing` 返回额度。

Core 单测：

```powershell
cd server
dotnet build ChatACP.WorkerServer.slnx
dotnet test
```

## 运行

发布单包：`pwsh -File desktop/publish.ps1` → `artifacts/win-x64/Coax.Desktop.exe`（约 98 MB，自包含，
不含 VS Code / node 依赖）。

零额度开发通道（最终阶段才实发 agent）：`Coax.Desktop.exe --mock --cwd <dir> --autorun "<文本>" --wire <outdir>`
——`--mock` 下 worker 也用 `Coax.MockAgent`，建 worker / 跑 workflow 均不消耗额度。
UI 取证：`Coax.Desktop.exe --mock --shot <dir> --shot-wait <秒> [--shot-exit]`。