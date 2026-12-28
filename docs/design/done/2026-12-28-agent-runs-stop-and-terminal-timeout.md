# Agent Runs 的 Stop 与终端超时收口（2026-12-28）

## 1. 现象

用户在 Agent Runs 面板看到一条 ACP 终端 `Run: 用 Playwright 打开页面并截图`（workspace `COAX-dev2`）：

- 已运行 `48m06s`，状态 `Stopping`，点 Stop 后没有任何变化。
- 同一回合的工具调用（`run_terminal_command`，`block_until_ms: 120000`）从 15:05:44 一直挂到 15:39:23，
  直到回合被取消（`stop_reason: "cancelled"`）才释放。
- 进程表现场：Coax 起的 shell（含中间的 cmd / node 客户端）都已退出；Playwright CLI daemon（pid 131148）
  和它的 Chrome 子进程仍活着，父链已断。

## 2. 根因

1. **收尾被管道 EOF 卡住**：`GrokTerminalBridge.Terminal` 的 `Exited` 回调里用了无参
   `Process.WaitForExit()`。Playwright CLI 把 daemon 以 `detached` 方式拉起并继承 stdout/stderr 句柄，
   根进程退出后管道 EOF 永不到来 → 回调不返回 → `Complete` 不送达、`_exited` 不完成。
   面板计时器因此一直走，`terminal/wait_for_exit` 也永远拿不到退出码。
   最小复现：`hasExited=True / exitedEventFired=True / waitForExitReturned=False`。
2. **停止杀不到脱离子进程**：`Kill()` 只有 `Process.Kill(entireProcessTree: true)`，按父 PID 链找子孙；
   daemon 脱离父链后找不到。根进程已退出时树杀还会抛 `InvalidOperationException`，旧代码把
   “根已退出”当成功，注册表就停在 `Stopping`。
3. **等待可被无限挂住**：`terminal/wait_for_exit` 对 `timeoutMs <= 0` 直接 `await _exited.Task`，
   `_exited` 又不完成，反向请求永不回包，Agent 侧没有任何超时兜底。

## 3. 修复

- 新增 `desktop/Coax.Acp/ProcessJob.cs`：Windows 作业对象，按进程创建继承，daemon 脱离父链也留在组里。
  **不设 kill-on-close**：关句柄只解除分组，命令正常退出后仍活着的 daemon 留给后续命令复用。
- `GrokTerminalBridge.Terminal`
  - 启动后把进程放进作业。
  - `Exited` 改为 `Settle()`：`WaitForExit(2000)` 有界排空后一定 `Complete` 并放 `_exited`。
  - 新增 `SettleIfExited()`：等待方 / 停止方发现根进程已退出时当场补结算。
  - `Kill()` → `KillCore()`：先 `TerminateJobObject`（连带脱离子孙），再补树杀；根已退出但作业终止成功时
    也算停止成功并收尾。`Dispose()` 先置 `_disposed` 再调 `KillCore()`，避免入口守卫拦住释放时的终止。
  - `WaitAsync`：`timeoutMs` 夹到 `MaxWaitMs`（新选项，默认 10 分钟）；`timeoutMs <= 0` 同样截断。
    到点只回 `exited:false` 把控制权交还 Agent，**不杀进程**（转后台语义）。
- `HostToolBridge.RunTerminalAsync`：同一作业对象；超时 / 用户停止先 `TerminateJobObject` 再补树杀。
  `TerminateJobObject` 的退出码用 `-1`，与 `Process.Kill` 口径一致（agent 读到的 `exitCode=-1`）。
- `Coax.Spike` 的 `agent-terminal` 契约点新增三条：detached 孙进程占管道时条目必须收尾、
  小超时必须准时回包且不杀、`timeoutMs=0` 必须被 `MaxWaitMs` 截断。
- 新增 `Coax.Desktop.Tests/ProcessJobTests.cs`：launcher 退出后孙进程成为孤儿，只有作业终止能带走它。

## 4. 验证

- `build.ps1 -Dev -Fast -NoKill`：0 warning / 0 error。
- `Coax.Spike agent-terminal`：`RESULT: PASS`。
  - `AT-ACP-DETACHED-COMPLETE` PASS（`exit=0 ms≈190 state=Exited`）
  - `AT-ACP-WAIT-TIMEOUT` PASS（`ms≈700`，无 exitCode，命令仍在跑；随后 kill 成功、状态 Killed）
  - `AT-ACP-WAIT-CAP` PASS（`timeoutMs=0` 在 `MaxWaitMs=800` 内返回 `ms≈1006`）
  - `AT-RUN-STOP` PASS（`killed=true exit=-1 state=Killed`）
- `dotnet test` 定向（`Terminal|AgentRun|ProcessJob|HostToolBridge`）：109/109 通过。
  `GrokSessionSecurityTests`：14/14；`ProcessJobTests`：1/1。
- 顺带修正：桌面文案改英文后遗留的 4 条中文状态断言（`已退出 0` / `运行中` / `失败` / `退出码非零`）。

## 5. 边界与未做

- 不做定时强杀：超时只交还控制权；只有用户 Stop 才终止进程组。
- 命令正常退出后，其 daemon 仍会保留（Playwright CLI 跨命令复用会话），不会被作业带走。
- Coax 崩溃时作业不设 kill-on-close，daemon 与改造前一样存活。
- `run_terminal` 的超时语义不变（到点杀并返回 `timedOut:true`）；它没有可轮询的句柄，未改成纯后台。
- 真实宿主未手工复测：修复在 `Coax.Acp`，需要重启桌面端加载新产物后才会生效。
