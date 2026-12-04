# 2026-12-04 Grok Build 折叠 / 展开策略对标（思考 · 工具 · 输出 · 视觉）

> 范围：Grok Build（Rust TUI，`D:\SDK\grok-build`）与 COAX 桌面端（`D:\SDK\COAX\desktop\Coax.Desktop`）。
> 目标：把 Grok Build 的折叠状态机、思考块、工具条目、输出截断与相关视觉处理逐项落到 COAX 可实施的改动上。
> 取证方式：本会话只读源码（`read_file` / `findstr` / `grep`）。COAX 正在 `.\run.ps1 -Live` 的 Debug 实例中运行，
> 本次未启动、未重启、未截图，因此涉及「视觉效果是否达成」的条目一律标为未验证；文中 COAX 现状均来自源码。

## 0. 取证文件

Grok Build（下文路径省略 `D:\SDK\grok-build\crates\codegen\`）：

| 功能面 | 文件 |
|---|---|
| 折叠契约与默认值 | `xai-grok-pager/src/scrollback/block.rs` |
| 单条折叠切换 | `xai-grok-pager/src/scrollback/entry.rs` |
| 结束时模式、手动折叠固定 | `xai-grok-pager/src/scrollback/state/mod.rs` |
| 思考块 | `xai-grok-pager/src/scrollback/blocks/thinking.rs` |
| 工具块（分派、表头、错误） | `xai-grok-pager/src/scrollback/blocks/tool/mod.rs` |
| 执行 / 读取 / 搜索 / 编辑 / 列目录 | `.../tool/{execute,read,search,edit,list_dir}.rs` |
| 抓取 / 检索 / MCP / 记忆 / 通用 | `.../tool/{web_fetch,web_search,use_tool,search_tool,memory_search,other}.rs` |
| 分组扫描与投影 | `xai-grok-pager/src/scrollback/state/groups.rs` |
| 动词分组标签 | `xai-grok-pager/src/scrollback/state/verb_group.rs` |
| 行渲染、分组头、行高估算 | `xai-grok-pager/src/scrollback/wrappers/entry_renderer.rs` |
| 粘性提示头 | `xai-grok-pager/src/scrollback/sticky.rs` |
| 展开指示符 | `xai-grok-pager/src/scrollback/scrollback_pane.rs` |
| 鼠标多击 | `xai-grok-pager/src/app/agent_view/selection.rs` |
| 短键 | `xai-grok-pager/src/actions/defaults.rs` |
| 设置默认值 | `xai-grok-pager/src/settings/defs.rs` |
| 外观 / 布局默认值 | `xai-grok-pager-render/src/appearance/config.rs` |
| Markdown 样式 | `xai-grok-pager-render/src/theme/md_style.rs`、`xai-grok-markdown/src/*` |
| 用户提示折叠 | `xai-grok-pager/src/scrollback/blocks/user.rs` |
| 助手消息 / mermaid | `xai-grok-pager/src/scrollback/blocks/agent.rs` |

COAX：

| 功能面 | 文件 |
|---|---|
| 行模型 | `desktop/Coax.Desktop/ViewModels/Rows.cs` |
| 数据模板 | `desktop/Coax.Desktop/App.axaml` |
| 样式与 token | `desktop/Coax.Desktop/Themes/CoaxControls.axaml` |
| 思考 / 工具更新路径 | `desktop/Coax.Desktop/ViewModels/MainWindowViewModel.cs` |
| 短键 | `desktop/Coax.Desktop/Views/MainWindow.axaml.cs` |
| Markdown 轻量渲染 | `desktop/Coax.Desktop/Controls/MarkdownBlock.cs` |
| 工具正文上限 | `desktop/Coax.Desktop/ViewModels/SessionRuntime.cs` |

## 1. 结论摘要

Grok Build 的折叠设计由三部分组成：**三态显示机**（Collapsed / Truncated / Expanded）、**按 block 类型定制的行预算**、
**视图层分组折叠**（verb run 与 truncation run）。折叠是纯视图状态，正文数据不删；块自身决定「默认态、结束时态、循环顺序」，
状态层只在结束时套用一次，并尊重用户手动折叠。

COAX 当前是**两态**（`IsExpanded` 布尔）、**单一详情卡**（输入 / 输出 / 图片三个 `ToolSection`，JSON 树或代码文本）、
**同族批合并**（view / exec 两族）。它的密度已经接近 Grok Build 的折叠树，缺少的是：

1. 工具与思考的**中间态**（一行头 → 几行预览 → 全文），以及「预览只保留首尾、正文进查看器」的输出预算。
2. **结束时自动收起**且不覆盖用户手动展开的规则；COAX 目前只在工具 `completed` 时无条件 `IsExpanded = false`。
3. **折叠交互面**：短键、双击、折叠后滚动锚定、展开指示符；COAX 只有点击表头。
4. **聚合语义**：动词分组标签、失败后缀、检索去重来源、长串 `N more`、展开组头。
5. **弱化层级**：折叠态整体降权、详情降权、选中反白、完成瞬间的短高亮。

## 2. 折叠模型

### 2.1 三态与 per-block 契约

`DisplayMode` 取 `Collapsed | Truncated | Expanded`（`scrollback/types.rs`）。`BlockContent` 暴露以下钩子，且都有默认实现
（`block.rs:82-145`）：

| 钩子 | 默认 | 作用 |
|---|---|---|
| `is_foldable` | `true` | 是否允许折叠 |
| `next_fold_mode(current, is_running)` | Collapsed→Expanded；Truncated/Expanded→Collapsed | 用户按一次折叠键后的下一态 |
| `collapse_mode(is_running)` | `Collapsed` | 主动收起时的最低态 |
| `default_display_mode` | `Expanded` | 块首次出现时的态 |
| `finished_display_mode` | `None` | 运行结束时套用的态；`None` 表示保持现状 |
| `has_bullet` | `false` | 是否画珠点 / 图标 |
| `is_groupable` | `false` | 是否参与密集分组（影响行间距与组折叠） |
| `has_vpad` | `true` | 上下是否留 1 行垂直内边距 |

`ScrollbackEntry::toggle_fold()` 只做一件事：把 `block.next_fold_mode(当前态, is_running)` 写回并失效缓存（`entry.rs:216-224`）。
单条块的循环差异全部由 block 自己定义，典型三态：

- 思考：运行中 Collapsed/Truncated→Expanded，Expanded→Truncated；结束后 Collapsed↔Expanded（`thinking.rs:532-544`）。
- 读取：Collapsed→Truncated→Collapsed（`read.rs:435-440`）。
- 其余工具：Collapsed↔Expanded（两态）。

### 2.2 生命周期规则

`finish_running_with_time()`（`state/mod.rs:1108-1174`）按以下顺序处理结束：

1. 结束各块的流式渲染（`finish()`）。
2. 思考块：只要当前不是 Expanded，就回到**全局思考态** `thinking_display_mode`（`Ctrl+E` 的持久选择）；
   已 Expanded 的思考保持展开。
3. 其他块：套用 `finished_display_mode()`，但**当前已是 Collapsed 时不动**，注释写明
   “Collapsed stays folded; finish must not snap-open”（`state/mod.rs:1163-1168`）。
4. `respect_manual_folds=true` 时，`display_mode_pinned` 的条目完全跳过上述覆盖（`state/mod.rs:1148-1160`）。
   该设置默认 `false`（`settings/defs.rs:972-984`、`ScrollConfig`）。
5. 结束条目进入 400 ms 的 finish-flash 列表，强调色短暂保持高亮（`state/types.rs:75`、`state/mod.rs:1112`）。

这套规则解决两个冲突：**自动收起**（思考、编辑错误、用户 bash）与**用户意图**（手动展开、手动折叠）。
COAX 目前只有第 3 条的一个弱化版本：工具 `completed` 时 `row.IsExpanded = false`（`MainWindowViewModel.cs:8217`），
没有「已展开则保留」的分支，也没有 per-row 的手动固定标记。

### 2.3 折叠交互

| 交互 | Grok Build | COAX |
|---|---|---|
| 单条折叠键 | `e`（`ToggleFold`，`actions/defaults.rs:290-303`） | 无 |
| 全部折叠/展开 | `E`（`ToggleExpandAll`） | 无 |
| 全部思考折叠/展开 | `Ctrl+E`（`ExpandAllThinking`） | 无（`Ctrl+Shift+E` 是侧栏开关，`MainWindow.axaml.cs:11834-11838`） |
| 展开 / 收起 | `l`/Right、`h`/Left | 无 |
| 原始 markdown | `r`（`ToggleRaw`） | 无 |
| 复制块内容 | `y`（`CopyBlockContent`） | 行内复制按钮（助手气泡、JSON 段） |
| 双击条目 | 折叠 / 展开；提示行双击会同时滚到条目顶部（`selection.rs:1180-1215`） | 表头点击 |
| 双击分组头 | 展开 / 收起组 | 批行点击 |
| 三击 | 折叠并滚到条目顶部 | 无 |
| 折叠后滚动锚定 | `anchor_on_fold=true` 默认（`ScrollConfig`） | 无（Avalonia ScrollViewer 默认行为） |
| 折叠指示符 | 珠点位置在折叠态显示 `›`，展开态 `⌄`（`scrollback_pane.rs:1140-1191`） | 表头尾部 chevron |

COAX 的交互面与桌面习惯更接近鼠标优先，不必照搬全部短键；但 `e`/`E`/`Ctrl+E` 三档属于低成本高收益，
且 `Ctrl+E` 正好补上「全局收起思考」这个 COAX 目前没有的能力。

## 3. 思考内容

### 3.1 Grok Build 的渲染结构

思考正文走 `MarkdownContent`（增量 markdown、按宽度缓存换行、支持 raw 模式），渲染时：

- 表头：运行中 `Thinking…`；结束且有本地计时 `Thought for 1.2s`（超过 60 s 变 `2m5s`）；无计时 `Thought`
  （`thinking.rs:246-272`）。
- 表头启用时，Expanded/Truncated 额外插入一行空行（`thinking.rs:327-343`）；`has_vpad=false`，所以块间距更紧。
- 正文以 `bg_blend=0.7` 与底色混合，整体压暗；可选 `body_dim_italic` 再加 dim + italic（`config.rs:460-496`）。
- 运行中左侧 accent 轨道做行波动画；Collapsed 不画轨道（`thinking.rs:512-526`）。
- 珠点：运行中与轨道同色，结束后回到默认灰。
- 内容宽度扣除珠点缩进，保证换行与高度估算一致（`BlockContext::content_width`）。

### 3.2 三态内容

| 态 | 渲染 |
|---|---|
| Collapsed | 仅一行表头；`collapsed_expand_hint` 开启且放得下时追加 dim `(ctrl+e to expand)`，不额外占行 |
| Truncated（默认） | 表头 + `…` + **最后 3 行**（`truncated_lines=3`），正文保持 markdown 样式与压暗 |
| Expanded | 表头 + 空行 + 全文 markdown |

运行中按 `e` 在 Truncated 与 Expanded 间来回；结束后第一次 `e` 从 Collapsed 展开到 Expanded，再按回到 Collapsed。
`show_thinking_blocks` 关闭时整块高度为 0（`settings/defs.rs:921-937`、`entry_renderer.rs:330-333`）。

### 3.3 分组中的思考

结束、折叠、非用户占用的思考会被动词分组「静默吞并」：它不占标签、不计入阈值，展开组时也不单独出现
（`RunStep::ThoughtMember`，`verb_group.rs:26-28、57-66`）。流式中、被用户展开、带 prompt chrome 的思考保持透明，
既不加入也不打断分组（`RunStep::Transparent`）。

### 3.4 COAX 现状与差距

COAX `ThoughtRow`（`Rows.cs:423-512`）：

- 表头 `思考中` / `思考 {n}s` / `思考过程`，与 Grok 同构。
- 折叠态一行：表头 + **72 字符单行预览**（运行中取尾部，结束后取开头），尾部 chevron。
- 正文是 `SelectableTextBlock` 纯文本（`App.axaml:294-296`），支持选区，不渲染 markdown。
- 两态 `IsExpanded`，点击表头切换；流式复用同一行，正文出现 / 工具调用 / 新一轮思考时 `MarkDone()`。
- 没有「最后 N 行」中间态，没有结束时自动收起（`MarkDone` 只置 `IsRunning=false`），没有全局思考开关。
- 样式：`thoughtHead` mono、`CoaxFsThoughtMeta`、500；`thoughtPreview` 400 / `CoaxMuted65`；
  `thoughtBody` 使用 `CoaxFg0535` 底 + 1 px `CoaxLine45` 描边 + `9,7` 内边距（`CoaxControls.axaml:522-575`）。

| 差距 | 影响 | 建议 |
|---|---|---|
| 无 Truncated 中间态 | 折叠只剩一行 72 字，长推理的过程信息几乎不可扫 | 新增 `PreviewLines`（默认 3）：表头 + `…` + 最后 3 行；点击顺序 Collapsed→Truncated→Expanded |
| 正文纯文本 | 推理里的列表、代码、公式变成平铺文本 | 正文改用 `ctl:MarkdownBlock`（`IsExpanded` 时才创建），保留 `SelectableTextBlock` 作为 raw 备选 |
| 结束不收起 | 多条思考把会话拉长，滚动手感变差 | `MarkDone()` 时若未手动展开则 `IsExpanded=false`；记录 `UserToggled` 以尊重手动展开 |
| 72 字硬截断 | 中英混排时截断点可能落在词中；尾部预览与正文重复 | 预览行交给 `TextTrimming=CharacterEllipsis`，不在 ViewModel 里切串；或改为“表头一行 + 预览 3 行” |
| 没有全局开关 | 长会话无法一键只看结论 | 增加 `Ctrl+E` 切换所有思考的 `IsExpanded`（运行中的行保持现状） |
| 无轨道动效 | 运行态只靠珠点配色与文字 | 复用 `Border.bead.thinkRun` 的配色即可；行波动画属于可选增强（注意空闲 CPU 预算） |

## 4. 工具条目

### 4.1 共享表头

所有工具块共用一条折叠头：珠点 `◆`（`ToolConfig.bullet=Diamond`），**动词加粗**、细节 dim；
折叠态整体可再降权（`muted_collapsed=true`），选中时恢复亮度（`config.rs:506-522`、`block.rs:200-230`）。
表头只让「路径 / 命令 / 查询词」等主对象可选中，前缀与细节不可选（`Selectable::Spans`），复制得到干净的值。
COAX 的 `toolLabel` 同样走 mono 11.5 / Medium / `CharacterEllipsis`，但整行 `Title` 都显示为正常色，
没有「动词加粗 + 细节 dim」的两级结构（`CoaxControls.axaml:514-520`、`App.axaml:418-423`）。

### 4.2 各类型的折叠策略

| 类型 | 折叠头 | 展开内容 / 中间态 | 默认 → 结束 | 循环 |
|---|---|---|---|---|
| Execute（agent） | `$ cmd`（Shell）或 `Run cmd`（Label，默认）；有描述时折叠态隐藏命令 | Truncated：前 2 行 + `… +N lines` + 后 3 行，`bg_dark` 面板；错误红色内联 | Collapsed → 保持 | Collapsed↔Expanded |
| Execute（用户 `!` bash） | 同上 | 运行中 Truncated 持续显示新输出 | Truncated → Expanded | Collapsed↔Expanded |
| Read / Skill | `Read path (start-end)`、`(range of total)`、`(empty)`、`(image)`、`(N pages)`；`SKILL.md` 显示 `Skill name` | Truncated：前 5 + `…` + 后 3，带行号 gutter 与语法高亮 | Collapsed → Collapsed | Collapsed→Truncated→Collapsed |
| Search | `Search "pattern" in path (N matches in M files)`；`"."` 时把 glob 当搜索词；窄宽度按 fish 风格缩短路径 | Expanded：元数据行 `mode: / type: / case-insensitive: / multiline:` + 按文件分组，4 宽行号 + `bg_dark`；count 模式 `path:N` | Collapsed → 保持 | Collapsed↔Expanded |
| Edit / Write | `Edit path (+N/-M)`（或 `Creating path`）；可选 diffstat | Expanded：hunk diff、双行号（可配）、hunk 间 `…` + “N unchanged lines”；渐进高亮（HunkOnly→Pending→FileScoped，上限 2 MiB / 5 万行） | block 默认值是 Collapsed；state 在 push/replace 时按 `expanded_by_default`（语义 true）覆盖为 Expanded，`collapsed_edit_blocks=true` 时折叠；错误结束 → Collapsed | Collapsed↔Expanded |
| ListDir | `List path (N entries)` / `(1 entry)`；空或失败时省略计数 | Expanded：`terminal_bg` 面板逐条列出 | Collapsed → 保持 | Collapsed↔Expanded；失败不可折 |
| WebFetch | `Fetch url`；展开时附 `status: / content_type: / size:` | 内联最多 10 行；Truncated 3 行；超出显示 `... (N more lines, press Enter to view)`，全文进查看器 | Collapsed → 保持 | Collapsed↔Expanded |
| WebSearch | `Web Search query (N sites)`；N 是去重后的域名数 | 内联最多 10 行 / Truncated 3 行；末尾 `Sources: d1, d2, d3 (+N more)`；X 搜索不显示正文 | Collapsed → 保持 | Collapsed↔Expanded；失败可折出原因 |
| UseTool（MCP） | `Server Action`（按 `__` 拆分并 title-case）；未限定名只显示动作 | 输入参数逐行 + 输出 10 / 3 行 + `(N more lines…)` | Collapsed → 保持 | Collapsed↔Expanded |
| SearchTool | `Search Tools query (N results)` | 结果列表（名称、摘要） | Collapsed → 保持 | Collapsed↔Expanded；失败不可折 |
| MemorySearch | `Memory Search query (N results)` | `  1. path:10-25  (score: 0.72, global)`，路径按 memory 根缩短 | Collapsed → 保持 | Collapsed↔Expanded |
| SentMessage | `Message sending to <target>` / `Message sent to <target>` 等；失败或未确认不标投递态 | 正文；运行中 Truncated | Collapsed；运行中 Truncated | 运行中 Truncated↔Expanded，结束后 Collapsed↔Expanded |
| Other | `Name summary` | 文本输出；内联媒体块额外显示路径行 + `[Open]`；AskUserQuestion 解析为 `  1. Q` / `     → A` 或 `(no answer)` | Collapsed；运行中 Truncated | 运行中 Truncated↔Expanded，结束后 Collapsed↔Expanded |

补充规则：

- 错误不会藏起来：可折的失败块在折叠头带错误信息，或直接展开显示红色文本；ListDir / SearchTool / MemorySearch
  在失败时直接不可折（`list_dir.rs:216-222`、`search_tool.rs:295-301`、`memory_search.rs:280-286`）。
- 内联预览有硬上限，超出的正文交给全屏查看器；预览行数按类型分档，避免「一条 fetch 吃掉半屏」。
- 行号、语法高亮、diff 配色只在展开 / 中间态出现，折叠头始终保持一行。

### 4.3 COAX 现状与差距

COAX `ToolRow`（`Rows.cs:675-850`）+ 模板（`App.axaml:404-466`）：

- 折叠头：珠点 + `Title` + 尾部 chevron；右侧 40 px 状态列显示完成 / 失败 / 取消 / 运行中图标。
- 展开：一张 `Border.toolDetail`，内部 `ItemsControl` 遍历 `Sections`（输入 / 输出 / 图片），
  JSON 走 `JsonTree`，其他走 `CodeText`，图片缩略图最大 360×220。
- 路径行（`Path` 非空且未失败）整行是按钮，点击打开文件 / Diff，没有展开态；`ShowsChevron=false`。
- 输出正文在 `MainWindowViewModel.CapToolBody` 截到 64 000 字符（`SessionRuntime.cs:269`、`MainWindowViewModel.cs:8231-8235`）。
- 工具完成时 `IsExpanded=false`（无条件）。
- 批合并：`read|list|search|fetch` → `view`，`execute` → `exec`，其余不合并；连续同族至少两条才成批
  （`Rows.cs:863-868`、`MainWindowViewModel.cs:4060-4085`）。

| 差距 | 影响 | 建议 |
|---|---|---|
| 没有中间态 | 折叠态只有标题，输出完全不透出；展开后又是整张详情卡 | `ToolRow` 增加 `DisplayMode`（Collapsed / Preview / Expanded）；Preview 按类型给 3–5 行 |
| 无「首尾预览」 | 长日志只能整段展开或完全看不到 | Execute：前 2 + `… +N` + 后 3；Read：前 5 + `…` + 后 3；其余 3 行 |
| 输出上限 64 000 字符直接截断 | 大输出丢中段且没有入口看全文 | 改为「内联 10 行 + 查看器」：正文全量保留在模型，详情卡只渲染前 N 行，其余走现有全屏查看器 |
| 完成即收起，无视用户展开 | 用户正在看输出时被强制折叠 | 记录 `UserToggled`；完成时仅在未手动展开时收起 |
| 折叠头无动词 / 细节层级 | 扫读时只能看标题，区分度低 | 拆 `Verb` + `Detail` 两个 `Run`：动词 Medium、细节 `CoaxMuted65`；路径段可点击 |
| 失败信息可能在折叠态不可见 | 用户要逐条展开找错误 | 失败时折叠头追加错误首行（dim 红），或强制 Preview |
| 没有全文查看入口 | 64 000 字符以外不可达 | 复用 `OverlayHost` / 全屏查看器；详情卡底部给「查看全文」 |
| 无行号 / diff | Read、Edit 的可读性弱于 Grok | Read Preview 自带行号；Edit 复用现有 Diff 面（若已存在，接入工具行） |

## 5. 输出内容与截断形态

### 5.1 行预算

| 场景 | Grok Build | 出处 |
|---|---|---|
| 思考 Truncated | 最后 3 行（`truncated_lines=3`） | `config.rs:489-490` |
| Read Truncated | 前 5 + 后 3 | `read.rs:16-17` |
| Execute Truncated | 前 2 + 后 3（`first_lines=2, last_lines=3`） | `config.rs:608-609` |
| Web / MCP 内联 | 展开 10 行，Truncated 3 行 | `web_fetch.rs:13-14` 等 |
| 密集分组 | 可见 10 行（`group_max_visible=10`） | `config.rs:148-157` |
| 用户提示折叠 | 超过 3 个视觉行折成 3 行 | `user.rs:15、488-506` |

### 5.2 截断文案

Grok Build 用不同文案区分「哪一段被省略」：

- 思考：单独一行 `…`，只保留尾部。
- Read：单独一行 `…`，首尾都保留。
- Execute：`… +N lines`，明确省略条数。
- Web / MCP：`... (N more lines, press Enter to view)`，给出下一步动作。
- 编辑 hunk 间：`…` + “N unchanged lines”（`hunk_separator` 默认 `…`）。
- 检索：`Sources: d1, d2, d3 (+N more)`。
- 分组：`◈ N more` / `◈ N tool calls & thoughts`（源码注释仍写作 `╶╶` / `▾`，实际 chrome 是 dotted diamond）。

这套「省略 + 数量 + 下一步」的文案比单一「已截断」更有信息量。COAX 目前只有
`…（已截断：工具正文超过字符上限）`，没有数量，也没有查看入口（`MainWindowViewModel.cs:8235`）。

### 5.3 输出呈现

- 面板底色：Read / Search / Execute 的正文用 `bg_dark` 面板，与折叠头分离；ListDir 用 `terminal_bg`。
- 行号：Read 使用 `digit_count` 计算的 gutter + 绝对行号；Search 固定 4 宽 + 2 空格；Edit 支持单 / 双行号。
- 语法高亮：Read / Edit 走 syntect；Edit 的渐进高亮避免大文件阻塞。
- 空白与换行：软换行携带 `joiner`，复制时保留硬换行、词间空格、无空格断词；
  `row_soft_wraps` 只为真正的软换行写 WRAPLINE（`entry_renderer.rs:450-495`）。
- 表格：超出 `max_table_width` 时压缩列宽；表格外框隐藏。

COAX 的 `CodeText` / `JsonTree` 已解决「大正文可读」，但缺少行号、首尾截断与「查看全文」的出口；
`CapToolBody` 在数据层直接截断，属于不可逆的信息损失。

### 5.4 助手正文与用户提示

助手正文在 Grok Build 中**不参与折叠**（`is_foldable=false`，`agent.rs:192-194`），始终完整渲染；它提供 `r` 切换 raw
markdown，流式增量渲染，mermaid 图在构造 / 结束时检测并插入 affordance 行（`◇ mermaid [Open Image] [Copy Image Path] [Copy Source]`），
`estimate_extra_rows` 为这张图预留行高（`agent.rs:17-33、111-177`）。

用户提示按内容长度决定是否可折：估算视觉行数超过 `COLLAPSED_MAX_LINES=3`（保守按 60 列折算）时默认为 Collapsed，
展示 `❯` 前缀 + 前 3 行 + `…`，续行用 2 空格缩进；展开后显示全文（`user.rs:15、270-352、488-522`）。

COAX 的 `UserRow` 是纯文本 + 附图，没有折叠态（`Rows.cs:84-132`）；`AssistantRow` 也不折叠，但已经做了流式分段：
已封口段落进 `BodyText`，尾部 markdown 最多 4096 字符进 `TailMarkdown`，其余降级为 `TailPlainRest`（围栏内走 mono），
收尾时不再整体回写（`Rows.cs:135-320`）。这套分段比 Grok 的整块重渲染更省内存，建议保留。

| 差距 | 建议 |
|---|---|
| 长用户提示没有折叠 | 超过 6 个视觉行时默认折到 3 行 + `…`，点击展开；展开状态记在 row 上，切换会话不丢 |
| 助手正文没有 raw 模式 | 增加 `r` 切换 `BodyText` 的原始 markdown（只影响当前选中行），便于复制精确语法 |
| 助手行没有 mermaid / 图片 affordance | 若已支持图片附件，保持现状；mermaid 可作为 P2，检测到围栏时追加一行操作条 |

## 6. 分组折叠

### 6.1 两类分组与优先级

`groups::scan` 一次扫描，先处理动词组，再对剩余条目做截断组；两组互不重叠（`groups.rs:85-108`）。
`project_to_layout` 是唯一写行高 / 间距 / 组头标记的地方（`groups.rs:247-268`）。

**动词组（VerbRun）**：

- 成员：连续、折叠、可参与动词分组的工具（Read / Search / ListDir / WebFetch / WebSearch / MemorySearch /
  Execute / Edit / SentMessage / Subagent 等），中间可夹结束且折叠的思考（静默吞并）。
- 阈值：`RunScan::folds()` 只要求 `members >= 1`，单个工具也折叠成组头；单成员组头保留与后一行的边界间距
  （`verb_group.rs:93-97`、`groups.rs:311-316`）。
- 折叠状态：首个成员变成组头，其余成员高度 0；组内条目之间的 `gap_after=0`。
- 展开状态：组头保留聚合标签（例如 `Read 2 files`，前面仍是 `◈`），并在其下按各自折叠态恢复成员行。
- 手动展开的成员是 `Transparent`：保留自己的行，不打断组（`verb_group.rs:43-52`）。

**截断组（Truncation）**：

- 只统计「折叠、可分组」的条目；隐藏的思考不参与、不消耗名额（`groups.rs:172-184`）。
- 连续条目超过 `group_max_visible + 1`（默认 11）才折叠；保留前 10 行，其余变 `◈ N more`
  （`groups.rs:225-240`、`entry_renderer.rs:263-285`）。
- 展开后组头为 `◈ N tool calls & thoughts`，计数是除组头外的参与者数（`groups.rs:338-343`、`entry_renderer.rs:263-285`）。

### 6.2 组头标签

`BucketAccumulator` 按首次出现顺序聚合，动词随运行态变现在时（`Reading` / `Running`），失败追加 ` · N failed`
（`verb_group.rs:314-368`）。已核实的行为样本：

| 场景 | 标签 |
|---|---|
| 混合工具 | `Read 2 files, Searched 1 pattern, Listed 1 dir` |
| 运行中 | `Reading 1 file, Searching 1 pattern` |
| 失败 | `Read 3 files · 2 failed` / `Ran 2 commands · 1 failed` |
| 子代理 | `Ran 2 subagents`；混合 `Running 2 subagents, 3 completed`；失败 `Ran 2 subagents · 1 failed` |
| 检索去重 | 三个不同域名跨两次搜索计 3；重复域名只计 1（`verb_group.rs:504-527`） |
| 技能读取 | `Read 2 files, Read 1 skill`（技能单独成桶） |

组头 chrome 统一是 `◈ `（dotted diamond），运行中 diamond 走行波、失败转错误色、结束保持灰
（`entry_renderer.rs:229-290`）。标签只统计工具与子代理；思考不进入文案（`verb_group.rs:179-207`）。

### 6.3 COAX 现状与差距

COAX `ToolBatchRow`（`Rows.cs:858-1020`）：

- 只合并同族连续行：`view`（read/list/search/fetch）与 `exec`（execute），至少两条才成批。
- 折叠态一行：`查看 N 个文件`（优先取 read 条数）/ `执行 N 条命令` / `kind × N`。
- 展开后逐条列出子行，子行本身仍可展开详情卡。
- 状态聚合：任一失败即失败，否则任一运行中即运行中，全部完成才完成。
- 没有动词分桶、失败后缀、去重来源、子代理、思考吞并、`N more` 截断组、展开组头。

| 差距 | 影响 | 建议 |
|---|---|---|
| 族粒度太粗 | `查看 8 个文件` 看不出读 / 搜 / 列的构成 | 引入 `VerbGroupKind` 等价表，标签按首次出现顺序分桶：`读取 2 个文件，搜索 1 个模式，列出 1 个目录` |
| 无失败后缀 | 批内失败只能靠状态列 | 标签追加 ` · N 个失败`，组头珠点转错误色 |
| 无运行态时态 | 运行中与完成态文案相同 | 运行中用现在时（`正在读取 2 个文件`），完成用过去时 |
| 无检索去重 | WebSearch 多条结果按条数计 | 按域名去重计数，或显示 `搜索 2 个网站` |
| 不吞并思考 | 思考行打断批，视觉上碎片化 | 折叠的思考可并入相邻批（静默、不计入标签） |
| 无长串截断 | 几十条连续工具仍逐行占位 | 超过 10 条时保留前 10 条 + `N 条更多` 组头；展开后恢复 |
| 批行不可作为整体复制 | 只能逐条复制 | 组头提供「复制本组摘要」或「复制全部输出」 |

## 7. 其他视觉处理

### 7.1 Markdown

Grok Build 的 `md_style`（`md_style.rs:89-146`）把语法标记当作“排版脚手架”隐藏，只留语义：

- 标题 H1–H6 各有颜色与修饰；`#`、`*` 等外层标记 `dimmed().hidden()`，不占视觉宽度。
- 粗体 / 斜体 / 删除线的外层标记同样隐藏。
- 行内代码使用 `md_code` 加粗，反引号隐藏；代码块围栏与语言标记隐藏，块底色 `md_code_bg` 应用到每一行（含未闭合围栏）。
- 链接文字下划线，URL 用弱化色；引用块整体 dim。
- 表格隐藏外框，按 `max_table_width` 压列宽；表格复制带元数据。

COAX 的 `MarkdownBlock` 已经做到代码块头部条（语言 + 复制）与表格样式类（`mdTable` / `mdTableHead` /
`mdTableCellBox`），但：

- 标题只有 `mdH1` / `mdH2` / `mdH3` 三档，H4–H6 全部落到 `mdH3`（`MarkdownBlock.cs:359`）。
- 代码块保留语言头部条（`mdCodeLang`），与 Grok 的“隐藏语言、只留底色”是两种取向；桌面上头部条更利于复制，建议保留。
- 行内代码、链接、表格已有类名，视觉是否达成未验证（需要真实宿主截图）。

建议：补 H4–H6 的层级差异（字号或颜色阶梯），其余保持 COAX 现有取向。

### 7.2 弱化层级与选中

- 折叠态工具 / 思考整体降权（`muted_collapsed`），选中时恢复亮度（`mute_when_collapsed`）。
- 细节文本 dim（`dim_details`），主对象用正常色；路径用 `theme.path`。
- 折叠组内条目无 gap（`gap_after=0`），组外 1 行；折叠块自身的 vpad 也参与高度估算。
- 完成瞬间 400 ms 高亮，之后回到静态色（`FINISH_FLASH_DURATION_MS`）。

COAX 已有 `CoaxMuted` / `CoaxMuted65` / `CoaxMuted70` 三级弱化与 40 px 状态列，缺的是「折叠态整体降权、
选中反白」的成组规则；建议把 `toolSummary` / `thoughtToggle` 的 `Foreground` 从固定 `CoaxMuted` 改为
`Classes.collapsed` 条件样式，选中行统一走 `CoaxRowHoverBg` 或更高的前景色。

### 7.3 粘性提示头

Grok Build 把用户提示钉在视口顶部（iOS 风格），并随滚动逐行收缩、被下一条提示推走
（`sticky.rs`，`MIN_PINNED_HEIGHT=4`）。这解决长会话里「我现在看的是哪一轮」的问题。

COAX 的会话流没有粘性提示头；终端面板有 VS Code 风格的 sticky prompt（`LegacyTerminalPanel.axaml.cs:345-435`），
两者可以共享思路。建议在会话流滚动容器顶部加一层 `Border`，按当前可见行倒查最近的 `UserRow`，
显示其 1–3 行摘要；滚动到该提示本身时隐藏，避免重复。

### 7.4 展开指示符、动画与行高估算

- 折叠态在珠点位置画 `›`，展开态 `⌄`；“可展开但已处于最低态”才画，运行中的 bash 在 Truncated 时也画
  （`scrollback_pane.rs:1140-1191`）。
- 运行中的 accent / diamond 用行波；结束 flash 400 ms；其余动画只过渡实际变化的属性。
- 高度估算：折叠 / 中间态的可折条目按 1 行源文本估算，避免为隐藏正文付出换行成本；
  测量窗口前后各 8 条（`MEASURE_MARGIN_ENTRIES=8`），缓存保留 128 条（`EVICT_KEEP_MARGIN_ENTRIES=128`），
  恢复时预热 3 页（`RESUME_WARM_PAGES=3`）（`state/types.rs:75-88`、`entry_renderer.rs:390-414`）。

COAX 的行高由 Avalonia 布局自然测量，不需要复刻这套缓存；但「折叠态按 1 行估算」的思路可以直接用于
`ToolRow.EstimatedChars` / 虚拟化窗口，避免为折叠的大正文计算字符数。

### 7.5 间距与布局 token

Grok Build 的布局默认值（`config.rs:166-184`）：`outer_vpad=1`、`outer_hpad=2`、`block_pad=2`。
密集分组内 `gap_after=0`，组外 1 行；折叠头与详情之间不再额外加空行。
COAX 的 `Grid` 使用 `MinHeight=24`、`ColumnDefinitions="26,*,40"`、`ColumnSpacing=CoaxSpaceMd`，
与 nx 的脊柱行一致（`App.axaml:405-407`）；保持这套网格，不必改成终端字符网格。

## 8. 落地建议与优先级

| 优先级 | 改动 | 落点 | 验收方式 |
|---|---|---|---|
| P0 | `ToolRow` 三态（Collapsed / Preview / Expanded）+ 按类型行预算 | `Rows.cs`、`App.axaml`、`CoaxControls.axaml` | 单测覆盖模式切换与完成收起；真实宿主截图对照折叠 / 预览 / 展开 |
| P0 | 思考块三态 + 正文 Markdown + 结束时自动收起（尊重手动展开） | `Rows.cs`、`App.axaml` | 同上；用长推理样本检查尾部 3 行与滚动位置 |
| P0 | 折叠短键 `e` / `E` / `Ctrl+E`；双击表头切换 | `MainWindow.axaml.cs`、`MainWindowViewModel.cs` | 键盘探针 + 双击探针；确认不抢占输入框 |
| P1 | 输出「内联 N 行 + 查看全文」替代 64 000 字符硬截断 | `ToolSection`、详情模板、查看器 | 大输出样本：内联行数、查看器全文、复制一致性 |
| P1 | 批行动词分桶 + 失败后缀 + 运行态时态 | `ToolBatchRow`、`App.axaml` | 固定样本断言标签文案 |
| P1 | 长串 `N more` 截断组（阈值 10） | 会话流分组逻辑 | 12 / 30 条连续工具样本 |
| P1 | 折叠态降权 + 选中反白 + 完成 flash | `CoaxControls.axaml` | 像素采样比较折叠 / hover / 选中；尊重 `noMotion` |
| P2 | 会话流粘性提示头 | 会话流 ScrollViewer | 长会话滚动截图；与终端面板的 sticky 行为对齐 |
| P2 | 检索来源去重、思考吞并、组头复制 | `ToolBatchRow`、复制命令 | 标签断言 + 剪贴板内容检查 |
| P2 | Markdown H4–H6 层级 | `MarkdownBlock.cs`、样式 | 标题样本截图 |

实施顺序建议先做 P0 的状态机与预算，再做 P1 的聚合与文案；视觉 token 最后统一调整，
避免在状态机未定时反复改样式。

## 9. 未验证项

- COAX 真实宿主中的折叠 / 展开视觉效果、滚动锚定、双击命中、焦点环表现：本次未启动 GUI，全部未验证。
- Grok Build 的 TUI 实际渲染（颜色、动画帧率、不同终端的 glyph 降级）：本次只读源码，未运行 TUI。
- COAX 现有 `MarkdownBlock` 对 H4–H6、表格宽度、代码围栏的实际排版：只读代码，未截图。
- COAX `ToolRow` 路径行点击打开文件 / Diff 的宿主行为：只读代码，未验证。
- Grok Build `AskUserQuestion` 的问答解析在真实输出格式上的覆盖率：只读 `other.rs` 的解析与测试，未跑真实样本。
- 行号引用以当前 checkout 为准；后续源码变动可能漂移。

## 10. 附：Grok Build 折叠相关默认值速查

| 项 | 值 | 出处 |
|---|---|---|
| 思考默认态 | Truncated | `thinking.rs:554-556` |
| 思考结束态 | Collapsed | `thinking.rs:558-560` |
| 思考截断行数 | 3 | `config.rs:489-490` |
| 思考底色混合 | 0.7 | `config.rs:489` |
| 读取首 / 尾行 | 5 / 3 | `read.rs:16-17` |
| 执行首 / 尾行 | 2 / 3 | `config.rs:608-609` |
| Web / MCP 内联行 | 10 / 3 | `web_fetch.rs:13-14` 等 |
| 分组可见上限 | 10 | `config.rs:148-157` |
| 粘性头最小高度 | 4 | `sticky.rs:45` |
| finish flash | 400 ms | `state/types.rs:75` |
| 测量 / 缓存 / 预热 | 8 / 128 / 3 | `state/types.rs:79-88` |
| 布局 padding | 1 / 2 / 2 | `config.rs:180-184` |
| 折叠键 | `e` / `E` / `Ctrl+E` / `l` / `h` | `actions/defaults.rs:290-336` |
| 手动折叠固定 | 默认关闭 | `settings/defs.rs:972-984` |
| 工具动词分组 | 默认开启 | `settings/defs.rs:987-1000` |
| 编辑默认展开 | `expanded_by_default` 语义 true；`collapsed_edit_blocks` false | `config.rs:410-420` |
