# TODO 页「next tick in N s」归零整页闪烁修复（2026-12-28）

> 目标：TODO 顶层页状态条倒数到 0 的那一下不再整页闪动；列表刷新改为按 id 复用行、差量同步。
> 非目标：不改分区顺序、筛选、行内编辑恢复、行操作命令、统计文案与调度器语义。

## 1. 触发链（实测）

1. 状态条 `IdleText`（`Views/TodoPageView.axaml`）由 `TodoPageViewModel.RefreshHeader()` 每 500 ms 重算，
   含 `next tick in {(int)Math.Ceiling(wait.TotalSeconds)} s`（`TodoPageViewModel.cs` 约 538 行）。
2. 调度器主循环每拍结束都写 `_nextCheckAt` 并 `Raise()`（`Services/Todo/TodoAutopilot.cs` 约 403–404 行）。
3. `Raise` → `OnAutopilotChanged` → `TodoPageViewModel.MarkDirty()` → `FlushDirty` / `OnTick`（1 s 节流）→ `Refresh()`。
4. 旧 `Refresh()` 先 `NeedsYou.Clear(); Running.Clear(); Pending.Clear(); Done.Clear();` 再逐条 `Add`，
   且每行都 `new TodoRowViewModel`。`ItemsControl` 收到 `Reset` 后拆掉全部子容器再重建，
   重建窗口里出现一帧空列表，滚动位置与行内展开态也被重置——倒数归零正好是下一拍 tick 的 `Raise()`，
   所以看起来就是「倒数到 0 整页闪一下」。

## 2. 修复前读数

`desktop/Coax.Desktop.Tests/Todo/TodoPageRefreshStabilityTests.cs`（本项新增）在修复前 4/4 失败：

- 连续两次 `RefreshCommand`：`CollectionChanged` 序列为 `[Reset, Reset, Reset, Reset, Add, …]`，
  即每次刷新四个分区各清空一次（两次刷新共 8 次 `Reset`）。
- 刷新前后行对象引用不同（`Assert.Same` 失败）。
- `MarkDirty()` + 500 ms 计时器兜底的那次刷新同样换了行对象。

原始输出见 `docs/evidence/2026-12-28-todo-countdown-flash.md`。

## 3. 改动

| 文件 | 落点 | 改动 |
|---|---|---|
| `desktop/Coax.Desktop/ViewModels/Todo/TodoRowViewModel.cs` | `Apply`（约 37 行） | 投影字段改为带 `SetProperty` 的私有字段；新增 `Apply(item, autopilot, isCurrentWorkspace)` 原地更新，值未变不发通知；`Id` / `ShortId` / `Source` 构造期固定 |
| `desktop/Coax.Desktop/ViewModels/Todo/TodoPageViewModel.cs` | `Refresh`（约 282 行） | 刷新前按 `(规范化工作区路径, id)` 收集现有行；同 id 直接 `Apply` 复用，仅新条目才 `new` |
| 同上 | `SyncSection` / `RowKey` / `AllRows`（约 387–430 行） | 四个分区改差量同步：相同位置保留、挪位 `Move`、新增 `Insert`、多余尾部 `Remove`；不再 `Clear` |
| `desktop/Coax.Desktop/Views/TodoPageView.axaml` | `IdleText`（69 行） | 显式 `MaxLines="1"`；`meta` 样式已含 `CharacterEllipsis`，倒数文本变长变短都固定单行行盒，不会带着下方列表重排 |
| `desktop/Coax.Desktop/Views/MainWindow.TodoDeleteProbe.cs` | TD1 / TD2 / TD3 断言 + 新增 TD2b | 旧断言仍用中文 UI 文案（`已完成 (n)` / `重试` / `不可恢复`），与 HEAD 的英文 UI 不一致（他人 UI 英文化后遗留）；对齐为 `Done (n)` / `Retry` / `cannot be undone`，条件未放宽。新增 TD2b：真实宿主里整表刷新断言 `Reset == 0` 且行引用不变 |

`RestoreEditingRow` 保留：行对象通常已复用、引用不变；条目被删除或被筛掉时仍按原语义收口编辑态。

## 4. 验证

- `pwsh -File build.ps1 -Dev -Fast -NoKill -OutDir artifacts\preflight\todofix` → `Build succeeded`，0 Warning / 0 Error。
- `dotnet test desktop/Coax.Desktop.Tests/Coax.Desktop.Tests.csproj -c Release --filter "FullyQualifiedName~Coax.Desktop.Tests.Todo"`
  → **66 passed / 0 failed**（含本项新增 4 条稳定性用例）。
- `pwsh -File scripts/agent/probe.ps1 shot todo -Full` → **8/8**，其中
  `[TD2b/stable] pass resets=0 same=True done=2`；删除链路 TD3/TD4 照常通过，说明差量刷新没有把功能修死。
- 真实渲染的肉眼截图对照未做：TD2b 从可视树宿主侧的页面 VM 断言结构与引用；
  `MaxLines="1"` 只由样式与 XAML 推导单行行盒。

## 5. 风险与残余

- 整表 `Refresh` 仍按 1 s 节流读盘（调度器每 10 s 一拍），只是不再重建行；读盘本身不在 UI 线程。
- 行对象按 `(工作区路径, id)` 复用，路径比较用大小写不敏感的规范化键；同一工作区内 id 唯一。
- 复用还要求来源 `TodoStore` 实例一致：工作区运行时重建后旧行重造，行操作不会写回已废弃的队列。
- 行被筛选隐藏时仍会从集合移除（既有语义），重新显示时会新建行对象。
