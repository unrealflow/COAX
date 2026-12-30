# Automation：进入页面与 `automation.refresh` 时重读 `cron.json`

## 需求

用户原话：Coax 只在启动时读一次 `cron.json`；另外，每次点击进入 Automation 时，
以及 Coax 的 CLI / MCP 工具面执行 `automation.refresh` 命令时，也要读 `cron.json`。

## 现状（改前，`95df173`）

- `AutomationCronHost.Start()` 与各 `AutomationService` 构造只调一次
  `EnsureCronLoadedLocked()`；此后 `Host.Loaded=true` 使该函数变成空操作。
- 外部进程 / 编辑器 / CLI 改了 `~/.chatacp/cron.json` 后，运行中的界面不重读，直到重启。
- `EnsureAutomationPage()`（`MainWindowViewModel.Overlays.cs`）每次进入 Automation 页只
  建一次 `AutomationPageViewModel` 并执行 `RefreshCommand`（读内存 `AutomationService.AllJobs`）。
- `automation.refresh` 命令实现 `ISuperagentCommandHost.AutomationRefresh()`
  （`MainWindowViewModel.SuperagentCommands.cs`）只刷新页面与回作业数，不重读盘。
- CLI 侧 `--cli automations`（`CoaxCli.cs` + `HostToolBridge.Automations`）支持
  `list` / `skips`，没有 `refresh`；MCP 工具面（`SuperagentCapabilityServer`）没有
  `automation.refresh` 的独立别名，但 `coax_do` 可执行注册表里的任意命令，包括 `automation.refresh`。

## 改动

1. `AutomationService` 新增 `public static void ReloadFromDisk()`：锁 `Host.Gate` 内重读
   `cron.json` 更新 `Host.Jobs` / `Host.Rev`，`Host.Loaded = true`；不写盘、不改 `DeletedKeys`；
   重读后调用 `NotifyShared()`（广播 `ChangedShared`，让已绑定的页面 / 角标刷新）。
2. `EnsureAutomationPage()`：在 `AutomationPage.RefreshCommand.Execute(null)` 之前调用
   `AutomationService.ReloadFromDisk()`，保证每次点击进入 Automation 都先读盘。
3. `ISuperagentCommandHost.AutomationRefresh()`：先调用 `AutomationService.ReloadFromDisk()`，
   再刷新已挂载的页面并回作业数，保证 `automation.refresh`（MCP `coax_do` 与任何调用该命令的表面）读盘。

## 边界（如实说明）

- CLI `--cli automations` / `--cli cron` 仍只有 `list` / `skips`；本次未新增 CLI `refresh` 动词。
- MCP 侧没有新增 `automation_refresh` 别名；经 `coax_do("automation.refresh")` 可触发重读。
- `AutomationService` 既有 `ChangedShared` 订阅链会在 `ReloadFromDisk()` 后触发
  `MainWindowViewModel.SyncAutomationShared()`（其中也 `RefreshCommand.Execute(null)`），
  进入页面路径因此可能出现一次额外刷新；无递归（不再次调用 `ReloadFromDisk()`）。

## 测试

- `desktop/Coax.Desktop.Tests/AutomationCronPersistenceTests.cs` 新增用例（临时 `CHATACP_HOME`，
  `AutomationService.ResetForTest()` 隔离）：外部改写 `cron.json` 后 `AutomationService.ReloadFromDisk()`
  可见新条目 / 删除项。
- 本机无 `dotnet`，未运行 `dotnet test`（未验证）。

## 未验证项

- 真实宿主中点击 Automation 入口后的界面刷新与文件变更可见性未目视验证（本机无法构建 / 运行 Coax）。
