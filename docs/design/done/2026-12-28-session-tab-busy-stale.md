# 回合已结束、左栏会话行仍显示 Running（2026-12-28）

## 1. 症状

回合正文已流完、输入栏也恢复发送键（`IsBusy=false`），左栏「工作区 → agent」树里的会话行仍显示
`Running`，直到下一次无关的整表刷新（切会话 / 改标题等）才恢复。复现截图：mock 回合收尾后
`80c-ask-done.png` 与真实会话截图（16:30 的本次对话）都停在 Running。

## 2. 根因

会话行的 `Status` 是 `RefreshSessionTabsFor` 按 `runtime.Busy` 做的快照
（`MainWindowViewModel.Agent.cs` 的 `row.Status = runtime.Busy ? "Running" : …`），快照时机不对：

1. `SessionController` 在 `session/prompt` 返回后、**仍持回合槽**时调用 `OnTurnCompleted`（`SessionController.cs:772`）。
2. `OnTurnCompleted` 立即 `RefreshSessionTabs()`；`Post` 在当前线程同步执行（`MainWindowViewModel.Inspector.cs:793`），
   读到 `Busy=true` → 行被写成 `Running`（`StatusState` 同时被写成 ready）。
3. 回合槽在 `finally` 才释放（`SessionController.cs:856`），随后只有 `OnTurnBusyChanged`；
   它当时只更新输入栏的 `IsBusy`（`Send.cs`），不碰会话行；`OnTurnIdle` 同样不刷行。
4. 结果：页头/输入栏是对的，会话行停留在此前的 Running 快照。

## 3. 修复

`MainWindowViewModel.OnTurnBusyChanged`（回合槽释放后的统一收口，用户回合、宿主回合、异常提前退出都会走）
在更新页头 `IsBusy` 之后补一次 `UpdateSessionTab(runtime)`，按释放后的真实 `Busy` 重写该会话行
（`IsBusy` / `Status`，后台工作区的会话走 owner 的 `RefreshSessionTabsFor`）。

## 4. 验证

- `build.ps1 -Dev -Fast` 与探针产物构建：0 warning / 0 error。
- 新增 `SessionTabBusyRefreshTests`（2 例）：
  - 持槽期间 `OnTurnCompleted` 把行快照成 Running → `EndTurn` + `OnTurnBusyChanged` 后行回 Idle 且 `IsBusy=false`；
  - 失败回合释放后行显示 Error。
- 相关回归（会话控制器并发、会话路由、wake/ask/elicitation）：43/43 通过。
- `probe.ps1 shot ask-user -Full` 复跑 **8/8**，新增断言 `askUser.tab.idle ok=True status='Idle'`；
  同位置截图 `artifacts/probe/last/80c-ask-done.png` 左栏已显示 **Idle**（修复前同一场景显示 Running）。

## 5. 未验证 / 限制

- 运行中的旧实例需要重新构建/启动后才带上该修复；本轮只在影子产物与单测里验证。
- 该收口只重刷一条会话行；整表刷新仍由既有的会话切换 / 标题变化路径负责。
