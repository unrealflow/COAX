# 2026-12-29 MarkdownView 渲染期失效延迟：运行期集成用例

## 0. 结论

- 新增 `desktop/Coax.Desktop.Tests/MarkdownViewRenderPhaseTests.cs`：在真实离屏渲染回合里观测
  「渲染期补建排版 → 高度变化 → InvalidateMeasure 排到下一拍」，替代被删的 B3_8
  `Markdown_RenderPhase_InvalidateMeasure_IsDeferredUntilAfterRender`（源码字符串位置断言）。
- 生产行为未变：`MarkdownView.cs` 的延迟分支仍走
  `Dispatcher.UIThread.Post(() => InvalidateMeasure(), DispatcherPriority.Background)`；
  只新增内部计数缝 `DeferredMeasurePostsForTest`（与本文件既有 `...ForTest` 钩子同口径）。
- `desktop/Coax.Desktop/Views/MailPageView.axaml:255` 的 `FontSize="12.5"` 属他人未提交邮件批次，未代改；
  `B4bDesignTokenTests.X11` 在清理后仍红，原因就是这一处（详见 §4）。

## 1. 用例与触发路径

1. `Measure(new Size(600, ∞))` 按 600 宽度写满高度缓存；`SetViewportForTest` 把视口固定在顶部。
2. `Measure(new Size(400, ∞))`：宽度变化只重建视口内块，视口外块保留 600 宽度的高度占位，
   `StaleHeightPlaceholdersForTest` 增长。
3. 视口滚到第 80 块（`ProbeBlocks[80]`）后调用 `Render`：`GetLayout` 按 400 宽度补建该块，
   高度变化命中 `_tops` / `_blockHeights` 同步条件，进入 `_rendering` 分支。
4. 断言：
   - 渲染期内 `LayoutMissesForTest` 增长（占位块确实在渲染回合被补建）；
   - `DeferredMeasurePostsForTest` 增长（走了延迟分支，`MarkdownView.cs` 内新增的内部计数缝）；
   - 渲染结束后 `IsMeasureValid` 仍为 true（没有同步失效）。

## 2. 变异验证

- 变异一：分支改为同步 `InvalidateMeasure()`（计数保留）→ 失败于
  「渲染期内已同步失效 Measure，没有排到下一拍」（`MarkdownViewRenderPhaseTests.cs:64`）。
- 变异二：整段失效删除（同步分支也不调）→ 失败于「渲染期补建没有走延迟失效分支」。
- 还原后通过：`dotnet test desktop/Coax.Desktop.Tests/Coax.Desktop.Tests.csproj -c Release
  --filter "FullyQualifiedName~MarkdownViewRenderPhaseTests"`，1/1 通过，约 157 ms。
- 还原核对：`git diff` 只剩计数缝与分支换行，原 `Dispatcher.UIThread.Post(...)` 行为不变。

## 3. 口径与边界

- 用例走公开 `Measure()` 而不是 `MeasureForTest()`：`Layoutable.IsMeasureValid` 只在 `Measure` 里置 true，
  `InvalidateMeasure` 的守卫才可观测；`MeasureForTest` 直接调 `MeasureMarkdown`，两条分支都不可见。
- 不用 `Dispatcher.UIThread.RunJobs()` 驱动排队的失效：全套件里 `Dispatcher.UIThread` 先被其他用例
  在别的线程创建，`RunJobs` 执行作业时 `AvaloniaSynchronizationContext.Ensure` 会因线程归属抛
  `InvalidOperationException`（实测：全量 1706 例里该用例失败于此处）。改为断言分支计数 + 未同步失效，
  与线程无关。
- 测试进程没有 Avalonia 平台：生产代码的 `Dispatcher.UIThread.Post` 退回 `ManagedDispatcherImpl` 队列，
  组合器渲染循环里抛出的「Visual was invalidated during the render pass」本身不在单测覆盖范围。

## 4. 未处理项（范围外）

- `desktop/Coax.Desktop/Views/MailPageView.axaml:255`：工作树唯一的 `FontSize="[0-9]` 字面量，
  `git grep` HEAD 无该字样，属他人未提交邮件批次；`B4bDesignTokenTests.X11` 因此仍红（5 例中 1 红）。
- `docs/design/README.md` 索引未追加本文：该文件同时携带并发文档批次的未提交行，本项不夹带。

## 5. 全套件回归

`dotnet test desktop/Coax.Desktop.Tests/Coax.Desktop.Tests.csproj -c Release`：
1706 例，1705 通过，1 失败（仅 `B4bDesignTokenTests.X11`，见 §4），耗时 2 m 43 s。
较清理后的 1705 例 +1，即本项新增用例；它在全套件与单跑下都通过。
