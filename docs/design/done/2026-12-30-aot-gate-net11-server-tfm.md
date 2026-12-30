# aot-gate 失败 `95df173`（server 单测 NU1201：net10.0 对 net11.0）根因与修复

## 失败定位

- 通知 run：`52687090705`（2026-12-30，`95df173`），job `163054746721`，结论 failure。
- 唯一失败步骤是第一个步骤 `server 单测`（`dotnet test server/ChatACP.WorkerServer.Tests -c Release`）；
  `desktop 单测`、`NativeAOT publish`、`离线 Spike 场景` 均未执行（skipped）。
- 失败日志原文：

```
error NU1201: Project Coax.Acp is not compatible with net10.0 (.NETCoreApp,Version=v10.0).
Project Coax.Acp supports: net11.0 (.NETCoreApp,Version=v11.0)
Failed to restore ...\server\ChatACP.WorkerServer.Tests\ChatACP.WorkerServer.Tests.csproj
```

## 根因：server 侧 TFM 与 CI SDK 未随 `95df173` 升到 .NET 11

- `95df173` 把 desktop 全仓升到 `net11.0`、`global.json` 升到 `11.0.101`（见
  `docs/design/todo/2026-12-30-superagent-codealta-migration-todo.md` §7.1），
  但 `server/Directory.Build.props` 仍是 `<TargetFramework>net10.0</TargetFramework>`。
- `ChatACP.WorkerServer.Tests.csproj` 同时 `ProjectReference` 了 `..\ChatACP.WorkerServer.Core`
  （继承 server 的 `net10.0`）与 `..\..\desktop\Coax.Acp\Coax.Acp.csproj`（`net11.0`），
  restore 直接报 NU1201。
- 即使把 server 升到 `net11.0`，`.github/workflows/aot-gate.yml` 的
  `actions/setup-dotnet@v4` 仍固定 `dotnet-version: '10.0.x'`，与 `global.json` 的 `11.0.101` 不一致。
- `desktop/publish-aot.ps1` 仍固定 `$runtimeFrameworkVersion = '10.0.16'`（旧 GHSA-p3jp-9v83-76w9
  修复说明），net11.0 工程配 10.0.16 运行时包不兼容；NuGet flatcontainer 已确认
  `microsoft.netcore.app.runtime.win-x64` 与 `runtime.win-x64.microsoft.dotnet.ilcompiler` 均发布
  `11.0.0`、`11.0.1`（最新 `11.0.1`，与迁移文档记录的 `latest-release=11.0.1` 一致）。

## 修复

| 文件 | 改前 | 改后 |
|---|---|---|
| `server/Directory.Build.props` | `<TargetFramework>net10.0</TargetFramework>`，注释写「net10.0 参考程序集闭包」 | `<TargetFramework>net11.0</TargetFramework>`，注释对齐 `desktop/Directory.Build.props` |
| `.github/workflows/aot-gate.yml` | `dotnet-version: '10.0.x'` | `dotnet-version: '11.0.x'` |
| `desktop/publish-aot.ps1` | `$runtimeFrameworkVersion = '10.0.16'` | `$runtimeFrameworkVersion = '11.0.1'`，注释改记 .NET 11 运行时包 |

- 未改 `desktop/Directory.Build.props`（已是 `net11.0`）、`global.json`（已是 `11.0.101`）。
- 未改 `server/` 其它工程或测试代码；`ChatACP.WorkerServer.Tests.csproj` 的引用关系不变。

## 修复后的 run 链

- `52687090705`（`95df173`，本条）：`server 单测` NU1201。
- 修复提交推送后由 `push: branches: [main]` 触发的新 run 待观察，成功与否记入提交后的复核。

## 本地复核

- 本机无 `dotnet` / `pwsh`，未能运行 `dotnet test server/ChatACP.WorkerServer.Tests -c Release`、
  `dotnet test desktop/Coax.Desktop.Tests -c Release` 或 `desktop/publish-aot.ps1 -MaxSizeMB 160`；
  以上命令需在 Windows 本机或 GitHub Actions 复核。

## 未验证项

- `actions/setup-dotnet@v4` 在 `dotnet-version: '11.0.x'` 与 `global.json` `11.0.101` 并存时的解析行为未实测。
- `publish-aot.ps1` 用 `11.0.1` 运行时包做 NativeAOT publish 未实测（本机无 .NET SDK / PowerShell）。
- `.NET 11` 下 server / desktop 单测是否全绿未实测。
