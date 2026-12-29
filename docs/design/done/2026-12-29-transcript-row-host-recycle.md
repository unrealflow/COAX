状态：已完成（2026-12-29 归档）

# 会话流行容器复用：TranscriptRowHost + 分类型回收池

## 1. 问题

长会话往回滚时托管堆线性上涨，`MarkdownView` 实例随滚动次数增长，私有提交在 8 分钟扫描里从数百 MB 涨到 1.7 GB 级别。

## 2. 根因

`ItemsControl` 的 `ContentPresenter` 回收路径在「先设 `Content`、再挂树」时丢弃旧子树
（`ContentChanged` → `ClearChild` → 重新 `ApplyTemplate`）。虚拟化面板每次实现行都要重建十几个控件，
旧的行控件树又被样式图（`StyleInstance` / `StyleClassActivator` / 组合视觉）继续钉住：

- 仪表化构建实测一次扫描内 **677 次行树重建**、存活 `MarkdownView` **1,603** 个；
- 单棵退役树约 **326 KB** 托管内存经样式图常驻。

## 3. 改动

- 新增 `Controls/TranscriptRowHost.cs`：行容器自己缓存子树，`DataContext` 变化时按行类型复用；
  池满被丢弃时 `Release()` 释放子树，容器本身即使仍被组合视觉短暂牵引也不带着整棵树常驻。
- 新增 `Controls/TranscriptItemsControl.cs`：`CreateContainerForItemOverride` 返回 `TranscriptRowHost`。
  其余 `ItemsControl` 行为不变，行模板仍由 `App.axaml` 的类型化 `DataTemplates` 决定。
- `Controls/TranscriptVirtualizingPanel.cs`：`PushToRecyclePool` 返回是否入池；调用方入池失败时
  `ClearItemContainer` 后 `Release()` 子树。池深 12 → **24**（覆盖一屏以上的反向回滚）。
- 锚点 / 折叠探针 / 持久化里 `ContentPresenter` 判定同步改成 `TranscriptRowHost`
  （`MainWindow.LayoutPersistence.cs`、`MainWindow.FoldProbe.cs`、`MainWindow.axaml.cs`、
  `MainWindow.Probes.cs`，以及 `MainWindowAnchorCacheTests.cs` 的 13 处）。

## 4. 取证

都在真实进程 + 隔离 `CHATACP_HOME` / `LOCALAPPDATA` / `COAX_MEM_LOG_DIR` 下完成。

| 指标 | 修复前 | 修复后 |
|---|---|---|
| 一次扫描的行树重建 | 677 | 272 |
| 池命中 / 未命中 / 入池 | — | 1,618 / 272 / 1,639 |
| 存活 `MarkdownView` | 1,603 | 22 |
| 存活 `StyleInstance` | 359 K | 92 K（8 分钟扫描末 77 K） |
| 托管 live heap | 1,710 MB | 326 MB（8 分钟扫描末 252 MB） |
| 8 分钟扫描末 `priv` | 482 MB | 455–461 MB |

- 8 分钟扫掠日志：`realized=41`、`rowRealize=4287`，同一时点旧构建 `priv=482` / `heap=263`。
- 末次 dump：`TranscriptRowHost` 271、`MarkdownView` 22、`StyleInstance` 77,257、heap 252 MB、priv 455 MB。
- `dotnet test ... --filter "FullyQualifiedName~RowHeight|~Anchor|~MarkdownView|~MarkdownSelection|~TranscriptVirtualizingPanel|~TranscriptPanelAutomationPeer"`：**79/79**（容器类型替换前后各跑一次）。
- `build.ps1 -Dev -Fast`：0 warning / 0 error。

## 5. 遗留

- 滚动本身仍会带来样式 / 组合对象的创建（回收容器反复挂树 / 离树），停手后回落；
  见 `done/2026-12-29-transcript-scroll-soak-evidence.md` 与 `BACKLOG.md`。
- 锚点缓存的 `RealizedRowSnapshot` 路径未单独压测。
