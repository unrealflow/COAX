# Edit 默认收起 · Run 并入 run · 工具行 3px 行距（2026-12-07）

> 状态：已实现并在真实宿主（隐藏桌面、mock 会话）取证；构建 0 警告，Fold 单测 121/121。
> 用户原话：1、Edit结果现在似乎默认展开了，默认应该还是要折叠状态；2、Grok Build内也会像这样有思考条目吗？Run条目是否应该折叠进去？3、当前「读取xxx」与下面「Run：」有一个空行，这个似乎不对吧。

## 1. Edit 默认收起

- 旧实现：`ToolRow` 构造时按 Grok 的 `expanded_by_default` 语义把 Edit 强制成 `FoldMode.Expanded`，成功的编辑一落地就是展开态。
- 现实现：`Rows.cs:929` 默认 `FoldMode.Collapsed`；`FoldContract.AfterToolDone` 只在 Edit 失败时收回到 Collapsed，成功时保持当前态（用户手动展开不被覆盖）。
- 依据：Grok 默认密度 `compact-all-grouped` 下编辑走单行块（`docs/user-guide/04-slash-commands.md:183`，Edits 列 One-line row）。
- 证据：`70-fold.probe.txt:10` `05 tool name=write_file kind=edit verb=Edit fold=Collapsed maxLines=4 preview=50`；同轮重复扫描的 04–06 行一致。

## 2. 思考条目与 Run 并入 run

- Grok Build 有思考块：`ui.show_thinking_blocks` 默认 true（`26-config-reference.md:796`、`05-configuration.md:79`）；`Ctrl+E` 展开 / 收起全部思考（`03-keyboard-shortcuts.md:66`）。Coax 的 `ThoughtRow` 与 `Ctrl+E` 已按同一语义实现。
- 默认密度 `compact-all-grouped`：每段连续工具调用折成一行摘要（`04-slash-commands.md:183`），示例 `Edited 2 files, ran 1 command +12 -4`（同文件 :187）。运行类（Run）属于这段 run。
- 落点：`ToolClassContract.JoinsRun` 纳入 `ToolVerb.Execute`（`ToolClassContract.cs:87-89`）；`ToolBatchRow.IsVerbGroupMember` 改名 `IsRunMember`（`Rows.cs:1317`）；Edit / MCP / other 继续断行。
- 证据：`70-fold.probe.txt:11` `06 tool-batch label="读取 4 个文件，执行 1 条命令" items=5 open=False`；`:16` `11 tool-batch label="执行 2 条命令" items=2 open=False`；`:55` `50 tool-batch label="执行 1 条命令" items=1 open=False`。
- 说明：Grok 源码 checkout（`D:\SDK\grok-build`）早于当前密度设置（源码中搜不到 `tool_call_density`），其 `verb_group_kind` 把 Execute 归为 None；本轮以随版本发布的用户手册为准。

## 3. 工具行 3px 行距

- 会话流容器仍为 12px（`MainWindow.axaml:535` `ContentPresenter Margin="0,0,0,12"`）；工具 / 批 / 截断三种行模板的根 `Grid.spineRow` 加 `Margin="0,0,0,-9"`（`App.axaml:340`、`:465`、`:547`），有效行距 3px。思考行随后在 `2026-12-07-transcript-spacing-click-model.md` 一并改为 3px（`App.axaml:299`）。
- 对齐 ChatACP `webview-ui/src/next.css:1026-1028`：`.virtuoso-row--tool, .virtuoso-row--batch { padding-bottom: 3px }`。消息行保持 12px。
- 证据（几何）：`70-fold-start.tree.txt` 的 16 个 `ContentPresenter` 中，内容行 y=878、905、…、1260，步长 27；子 `Grid.spineRow` 高 24 → 相邻行视觉间隙 3px。
- 证据（渲染）：OCR `00-main.png`，「读取1个文件」bbox y=384–401，「Write mock-notes.md」y=412–429（同一行距，无空行）；OCR `70-fold-start.png`，「执行1条命令」y=629–649，「Tail」y=658–676。
- 未验证：改动前 12px 的截图未留存，未做同位置前后像素对照；3px 以当前几何与渲染文本间距为准。

## 4. 回归

- `build.ps1 -Dev -Fast`：0 警告 0 错误，Release 产物 13:23:31。
- `dotnet test … --filter FullyQualifiedName~Fold`：Passed 121 / Failed 0。
- 锚定与折叠保持：`tool.singleclick expand … rowTopΔ=0.0`、`anchor.browse expand/restore … rowTopΔ=0.0`、`wheel.up/down/edge followJump=0.0`、`ctrlE.window handled=True after=Collapsed`、`thinking.visible before=1 after=0`。
- 已知边界：贴底时收起大输出行按底部重排（`tool.singleclick collapse … offset=3372→811 rowTopΔ=104.0 atBottom=True`），本轮未改。
