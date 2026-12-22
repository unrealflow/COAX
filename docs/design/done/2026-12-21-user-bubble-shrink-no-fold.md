# 用户消息气泡按内容收缩、去掉自动折叠（2026-12-21）

> 目标：用户发出的消息气泡按内容宽度收缩（两个字不再占满整列），正文完整渲染、不再自动折成 3 行；
> 对齐 ChatACP `UserRow` 的展示形态。

## 1. 问题与根因

1. **短消息占满整列**：`MarkdownView`（2026-12-16 替换旧 `MarkdownBlock`）的 `MeasureOverride` 始终把
   `DesiredSize.Width` 报成可用宽度。用户气泡外层的 `Border.bubble.user` 设为 `HorizontalAlignment=Right`
   + `MaxWidth=520`，子控件报满宽后被顶到 520（列宽不足时为整列宽），两个字的正文也占一大行。
2. **稍长就自动折叠**：`UserRow` 按 Grok Build 的 `COLLAPSED_MAX_LINES=3` + `PromptColumns=48` 折算，
   超过 3 个视觉行时改绑纯文本 `SelectableTextBlock.promptPreview`（`MaxLines=3` + `CharacterEllipsis`），
   并显示「展开全文 / 收起」按钮；全文 Markdown 视图被隐藏。

## 2. ChatACP 参照

`D:\SDK\ChatACP_Git` 的 webview UI（`messages.css` 的 `.msg.user`、`UserRow` 组件）：

- 用户正文走完整 Markdown 渲染，没有行数折叠（只有 >120k 字符的超长截断）。
- 气泡右对齐、宽度随内容收缩，`max-width: 520px`，内边距 `9px 14px`，行高 1.55，`margin-bottom: 6px`。
- 「你」圆点 + 标签与正文两行排版（COAX 原有形态保留）。

## 3. 改动落点

| 文件 | 改动 |
|---|---|
| `desktop/Coax.Desktop/Controls/MarkdownView.cs` | 新增 `ShrinkToContent` 属性：为 true 且所有块都是单行段落时，`MeasureOverride` 返回最宽单行的固有文本宽度（+1px 取整余量，不超过可用宽度）；多行段落、代码块、标题等非段落块退回填满可用宽度；属性变化触发 `InvalidateMeasure`。段落布局记录 `ContentWidth`（单行取 `TextLayout.WidthIncludingTrailingWhitespace`，多行记 -1），经 `HeightEntry` 缓存回传。新增测试缝 `MeasureSizeForTest` |
| `desktop/Coax.Desktop/App.axaml` | `UserRow` 模板只保留 `<ctl:MarkdownView Text="{Binding Text}" ShrinkToContent="True" />`，删除 `promptPreview`、两个 `promptFold` 按钮与显隐切换 |
| `desktop/Coax.Desktop/ViewModels/Rows.cs` | `UserRow` 删除 `CollapsedMaxLines` / `CanFold` / `FoldPreview` / `IsExpanded` / `ShowFullText` / `IsPromptCollapsed` / `IsPromptExpanded` / `ToggleFoldCommand` / `UpdateFold`；`FoldPreview` 静态类只转发 `FoldPreviewContract.For` |
| `desktop/Coax.Acp/FoldPreviewContract.cs` | 删除只服务用户提示折叠的 `PromptColumns`、`HeadVisual`、`TrimToWidth`、`VisualLineCount`、`CountVisualLinesUpTo`；保留工具 / 思考 / 截断预览用的 `DisplayWidth` / `WrapLines` / `For` |
| `desktop/Coax.Desktop/Themes/Scoped.Chat.axaml`、`Scoped.Details.axaml`、`Scoped.AgentRun.axaml`、`CoaxControls.axaml` | 删除 `SelectableTextBlock.promptPreview` 与 `Button.miniBtn.promptFold` 样式 |
| `desktop/Coax.Desktop/ViewModels/SessionStream/SessionStreamViewModel.cs` | `SetAllFolds`（`Ctrl+E` 全折叠 / 全展开）去掉用户行循环 |
| `desktop/Coax.Desktop/Views/MainWindow.LayoutPersistence.cs` | 折叠目标选择、`ToggleFold` / `SetFoldTarget` / `OnTranscriptMenuFoldRow` / `ToggleAllFolds` 去掉 `UserRow` 分支；折叠态持久化只覆盖思考 / 工具 / 批量 / 截断行 |
| `desktop/Coax.Desktop/Views/MainWindow.FoldProbe.cs` | 折叠探针的 `EState` / `DescribeRows` / `FoldOf` 去掉 `UserRow` 分支；`ReportUserPromptAsync` 改为定位 `Border.bubble.user` 与 `MarkdownView`，统计 `Button.promptFold` 数量，输出 `bubble=WxH markdownVisible=... shrink=... foldButtons=... chars=... bytes=...` |
| `desktop/Coax.Spike/FoldScenario.cs` | 参考实现与比较项移除 `HeadVisual` / `CanFold` 相关，只比较 `For` 与 `WrapLines` |
| `server/ChatACP.WorkerServer.Tests/Fold/FoldPreviewContractTests.cs` | 删除两个依赖 `HeadVisual` / `VisualLineCount` 的用户提示折叠用例（`LongPromptEllipsisStaysOnTheLastVisibleLine`、`ShortPromptIsNotFolded`） |

保持不变：思考行 / 工具行 / 批量行 / 截断行的折叠、`Ctrl+E`、双击、右键菜单与持久化均按原逻辑工作；
`MarkdownView` 默认（`ShrinkToContent=false`）仍填满可用宽度，助手正文与思考正文排版不受影响。

## 4. 单测

新增 `desktop/Coax.Desktop.Tests/MarkdownViewShrinkTests.cs`（7 例，`dotnet test -c Release --filter FullyQualifiedName~MarkdownViewShrinkTests` 7/7 通过）：

- `DefaultMeasure_FillsAvailableWidth`：不收缩时宽度等于可用宽度 490。
- `ShortPrompt_ShrinkToContent_UsesIntrinsicWidth`：`确认` 收缩到 1–120px，重复测量稳定。
- `WiderText_ShrinkToContent_GrowsWidth`：更长文本宽度随之增大。
- `WrappedParagraph_ShrinkToContent_FillsAvailableWidth`：200 个 `汉` 折行后退回 490。
- `NonParagraphBlock_ShrinkToContent_FillsAvailableWidth`：代码围栏与标题退回 490。
- `MultipleShortParagraphs_ShrinkToContent_TakesWidestLine`：取最宽段（1–300px）。
- `EmptyText_ShrinkToContent_HasZeroWidth`：0×0。

回归：

- `Coax.Desktop.Tests`（Release，按测试名前缀分批运行）共 1358 例通过；1 例失败为既有无关项
  `B2cLifecycleAuditTests.Production_Sync_Waits_Are_Only_Whitelisted_Process_Entries`
  （指向 `desktop/Coax.Desktop/Views/MainWindow.Evidence.cs:2773` 的未登记同步等待，本次未触及该路径）。
  未加筛选的全量 `dotnet test` 在本机会挂起退出（此前已存在），故采用分批过滤。
- `ChatACP.WorkerServer.Tests`（Release）：全量 649/649 通过（含 `Fold` 命名空间 135 例）。
- `Coax.Spike` 编译通过。

## 5. 真实宿主探针证据

命令（折叠探针，mock 实例，隐藏桌面不抢焦点）：

```
$env:COAX_PROBE_FOLD='1'; $env:COAX_PROBE_FAST='0';
pwsh -File run.ps1 -Dev -NoBuild -OutDir artifacts\probe\bin -Shot artifacts\probe\user-bubble-20261221 -ShotExit -Quiet -AutoRun '列出当前目录文件'
```

产物：`artifacts\probe\user-bubble-20261221\probe.json`（generatedAt 2026-12-21 17:30:15，elapsedMs 279617）。

- 总计 `total=36 passed=36 failed=0 incomplete=false`。
- `70-fold.probe.txt` 的 `70b-user-prompt`：`bubble=161x67 markdownVisible=True shrink=True foldButtons=0 chars=8 bytes=24`。
- `70b-user-prompt.tree.txt`：`Border.bubble.user [235,0 161x67]`，内部 `MarkdownView [0,21 131x26]`
  （改动前气泡被顶到 520 宽）。
- `70b-user-prompt.png` 目视：短消息气泡收缩为内容宽，无折叠按钮；同场景思考 / 工具行仍正常折叠。
- `e.target before=Closed after=Open restored=Closed` 等工具行折叠断言保持通过。

## 6. 未验证 / 风险

- `Coax.Desktop.Tests` 未做无筛选一次性全量（既有挂起问题），以分批运行覆盖；上述生命周期审计失败为既有问题。
- `MarkdownView` 收缩宽度只在 mock 探针与单测里覆盖短中文单行；超长单行（不折行、超过 520 时由外层
  `MaxWidth=520` 约束）与英文长句在真实窗口的观感未单独目视。
- `ShrinkToContent` 只对「全部块为单行段落」生效，短代码块 / 列表等仍按列宽显示，属于有意取舍。
- 未运行 `Coax.Spike` 全量场景与 AOT 校验；本地迭代按 AGENT.md §7 默认止于 `build.ps1 -Dev -Fast`、单测与 `fold` 探针。
