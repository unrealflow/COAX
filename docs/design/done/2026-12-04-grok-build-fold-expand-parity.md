# 2026-12-04 Grok Build 折叠 / 展开策略对标（思考 · 工具 · 输出 · 视觉）

> 范围：Grok Build（Rust TUI，`D:\SDK\grok-build`）与 COAX 桌面端（`D:\SDK\COAX\desktop\Coax.Desktop`）。
> 目标：把 Grok Build 的折叠状态机、思考块、工具条目、输出截断与相关视觉处理逐项落到 COAX 可实施的改动上。
> 取证方式：本会话只读源码（`read_file` / `findstr` / `grep`）。COAX 正在 `.\run.ps1 -Live` 的 Debug 实例中运行，
> 本次未启动、未重启、未截图，因此涉及「视觉效果是否达成」的条目一律标为未验证；文中 COAX 现状均来自源码。
>
> 第二轮复核（2026-12-04）：针对「似乎只显示最新正在进行的思考」重新核对 `blocks/thinking.rs`、
> `state/{mod,verb_group,groups,selection}.rs`、`acp/tracker.rs` 与 COAX 当前实现。结论见 §3.0，
> 实现后的状态与剩余差异见 §3.5。本轮只读源码，未改代码、未运行 GUI。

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

补充（第二轮）：Grok 保留所有思考块。用户看到的「只剩最新一条」由三层效果叠加：同一时刻只有一个运行中的
思考块；结束后按粘性 `Collapsed` 收成一行 `Thought` / `Thought for Xs`；相邻动词组再把已折叠思考按
`ThoughtMember` 折到高度 0。没有工具成员的纯思考串不成组，较早的思考仍以一行头保留。逐条证据见 §3.0。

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
COAX 已按同样口径实现：工具 `completed` / `failed` 时 `FoldContract.AfterFinish` 保留用户手动切换过的状态
（`Rows.cs:1246-1251`）；思考结束时叠加会话粘性态（`Rows.cs:720-728`）。尚缺的是 per-row 的「手动固定」
与 `respect_manual_folds` 全局开关，二者在 Grok 默认关闭，当前不实现。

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

> 上表 COAX 列记录首轮状态。实现后 `e` 单条循环、`Shift+E` 全部、`Ctrl+E` 思考、`l`/Right 展开、
> `h`/Left 收起、`r` 原始 markdown、双击表头均已可用；落点见 §11。

COAX 的交互面与桌面习惯更接近鼠标优先，不必照搬全部短键；但 `e`/`E`/`Ctrl+E` 三档属于低成本高收益，
且 `Ctrl+E` 正好补上「全局收起思考」这个 COAX 目前没有的能力。

## 3. 思考内容

### 3.0 可见性复核：为什么看起来只剩最新一条

结论：Grok 保留较早的思考块；「只剩最新一条」是三类显隐规则叠加的结果。

**a. 同一时刻只有一个运行中的思考块。** `AcpUpdateTracker` 用单个 `current_thinking: Option<EntryId>`
接 `AgentThoughtChunk`，后续分片复用同一条目。收到 agent 正文、任何工具调用、回合结束、新流段起始时，
先 `finish_thinking` 再开新块（`tracker.rs:1067-1082、1115-1122、1191-1198`）。运行时只有一块在流式增长，
较早的思考在下一个阶段开始时就转入「已结束」。

**b. 结束后的默认态是粘性 `Collapsed`。** `ScrollbackState.thinking_display_mode` 默认 `Collapsed`，
`finish_running_with_time` 对未处于 `Expanded` 的思考套用该态（`state/mod.rs:168-170、1144-1168`）。
Collapsed 只渲染一行头：`Thinking…`（运行中）或 `Thought for Xs`（结束后），可选的 dim
`(ctrl+e to expand)` 只在 minimal 模式启用（`thinking.rs:283-291`）。
`Ctrl+E`（`expand_all_thinking`）同时改写这个粘性态：展开后，后续结束的思考自动保持 `Expanded`；
再按一次恢复 `Collapsed`（`selection.rs:493-538`）。

**c. 已结束、已折叠、无 prompt chrome 的思考会被相邻动词组吞并。** `run_step` 返回 `ThoughtMember`，
`project_verb_run` 在组折叠时把成员高度置 0，标签只统计工具，思考不出现（`verb_group.rs:39-69、189-204`、
`groups.rs:280-324`）。吞并成立的前提是同一 run 里至少有一个工具成员：`RunScan::folds()` 要求
`members >= 1`，纯思考串不折成组头，较早的思考仍保留一行头（`verb_group.rs:92-98`）。

**d. 截断组单独统计。** 折叠且可分组的条目超过 `group_max_visible + 1` 时保留前 10 条，
其余高度置 0（`groups.rs:186-240`）。思考可以占截断名额；`show_thinking_blocks=false` 时整块高度为 0，
不参与截断、不消耗名额（`groups.rs:178-225`、`entry_renderer.rs:329-333`、`layout.rs:1359-1376`）。

**e. 空思考块直接删除。** 预创建但没收到 token 的思考在 `finish_thinking` 里 `remove_entry`，
避免出现 `Thought for 0.0s`（`tracker.rs:1067-1077`）。

据此复核用户观察：

| 观察 | 结论 | 依据 |
|---|---|---|
| 只看到最新正在进行的思考 | 运行中的思考只有一块；它在 `Truncated` 态显示表头 + `…` + 最后 3 行 | `tracker.rs` 单活跃块；`thinking.rs:340-416` |
| 旧思考完全消失 | 与工具相邻的旧思考被动词组折到高度 0；没有工具相邻时仍显示一行 `Thought for Xs` | `verb_group.rs`、`groups.rs` |
| 全部思考都不见了 | `show_thinking_blocks` 关闭时所有思考高度 0 | `settings/defs.rs:921-938`、`entry.rs:487-489` |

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

> 本节记录首轮实现前的快照；当前三态、预览版面与粘性结束态见 §3.5 与 §11.2。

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

### 3.5 第二轮复核与实现（2026-12-04）

§3.4 是实施前的差距快照。实现后的 COAX 已具备：运行中默认 `Preview`（表头 + `…` + 尾部 3 行）、
结束后未手动切换则 `Collapsed`、`Ctrl+E` 切换思考、正文 `MarkdownBlock`、双击表头
（`Rows.cs:601-741`、`MainWindow.axaml.cs:11779-11788`、`App.axaml:291-318`）。
与 Grok 的逐项对照如下：

| 项 | Grok Build | COAX 落地 | 结论 |
|---|---|---|---|
| 单活跃思考块 | `current_thinking` 单槽；正文 / 工具 / 回合结束先收尾 | 同一槽 `_thoughtRow`；正文、工具、用户消息、新思考分片都走 `CloseThought()`（`MainWindowViewModel.cs:8441、8459-8476`） | 对齐 |
| 结束收起 | 粘性 `thinking_display_mode`，默认 `Collapsed` | `FoldContract.AfterThoughtDone(current, userToggled, sticky)`；`ThinkingFoldMode` 默认 `Collapsed`（`Rows.cs:720-728`、`SessionRuntime.cs:179-183`） | 对齐 |
| 全局切换思考 | `Ctrl+E` 改写粘性态，并展开 / 收起截断组 | `ToggleAllThinkingCommand` 遍历会话 `Rows` 里的全部 `ThoughtRow`，写 `runtime.ThinkingFoldMode`，同步 `TruncationRow.IsOpen`；收起时重新吞并（`MainWindowViewModel.cs:11362-11376`） | 对齐：新思考按粘性态结束，窗口外的旧行同样参与切换 |
| 预览版面 | 表头一行，下一行 `…`，再下 3 行（`thinking.rs:340-416`） | 纵向三段：`Button.thoughtToggle` → `TextBlock.thoughtPreviewBlock`（`MaxLines=4`）→ `Border.thoughtBody`；`FoldPreview.Tail` 超行时前置 `…\n`（`App.axaml:302-315`、`Rows.cs:503-510`） | 对齐 |
| 相邻吞并 | 结束、折叠的思考归入相邻 run（ThoughtMember）；展开 / 流式思考透明 | `AbsorbCollapsedThoughts` 只挂到最近的组成员（read / list / search / fetch）；遇到 execute / edit / 正文即停；用户展开的思考不挂（`MainWindowViewModel.cs:4110-4144`） | 对齐 Grok 的 `ThoughtMember` / `Transparent`；纯思考组不折叠 |
| 工具 run 合并 | 组成员 ≥ 1 即折叠成组头；思考透明；execute / edit / MCP 与正文断行（`verb_group.rs`、`blocks/tool/mod.rs`） | `ToolRunContract.MergeSpans` + `NormalizeDisplayRuns` 把相邻 `read / list / search / fetch` 收进首个组头；用户展开的工具与思考作为透明条目留在原位；`execute / edit / write / other` 与正文等断行（`ToolRunContract.cs`、`MainWindowViewModel.cs:4146-4219`） | 对齐 Grok 的 `RunStep` 成员集合与断行规则 |
| 截断组 | 思考计名额；隐藏思考不计 | `IsTruncationMember` 计入未吞并的折叠思考；`ShowThinking=false` 时 `AppendDisplayRow` / `GroupToolRows` 直接跳过思考行（`MainWindowViewModel.cs:4080、4215-4217、4271-4276`） | 对齐 |
| 全局隐藏思考 | `show_thinking_blocks=false` 时高度 0 | `Ctrl+Shift+H` 与命令面板切换 `ShowThinking`，持久化 `ui.showThinking`；隐藏只重建渲染窗口，行数据保留（`MainWindowViewModel.cs:604、11385-11397`） | 对齐（仅隐藏展示） |
| 回合结束收尾 | `finish_turn` 调 `finish_thinking`（`tracker.rs:1034-1036`） | `OnTurnEnded` / `OnTurnFailed` 先 `CloseThought(runtime)`，再收尾正文 / 落错误行（`MainWindowViewModel.cs:7984-8002`） | 对齐 |
| 回放态 | 回放思考同样在结束时转 `Collapsed` | `FinishReplay` 先调 `FinishReplayThought`（即 `CloseThought(runtime)`），随后 `RebuildDisplay` 统一吞并（`SessionController.cs:645-647`、`MainWindowViewModel.cs:4290`） | 对齐；回放末条思考不再停留在 `Preview` |

十项差异已全部落地，代码落点见上表与 §11.2。剩余差异只在宿主行为层：真实键盘 / 双击、粘性态在长会话里的
观感，尚未做 GUI 操作取证（见 §9）。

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
  （`Rows.cs:863-868`、`MainWindowViewModel.cs:4060-4085`）。当前规则已按 Grok 的 `RunStep` 改为成员 ≥1
  即折成组头，见 §11.3。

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

- 成员（当前 checkout）：`verb_group_kind` 只接收 Read / Skill / Search / ListDir / WebFetch / WebSearch /
  IntegrationSearch / MemorySearch；Subagent 由 `run_step` 单独归类。Execute / Edit / UseTool / SentMessage /
  Other 返回 `None`，会切断 run（`blocks/tool/mod.rs:557-580`）。命令 / 编辑只出现在截断组标签
  （`label_kind`，`blocks/tool/mod.rs:584-600`），不进入动词组。
- 阈值：`RunScan::folds()` 只要求 `members >= 1`，单个工具也折叠成组头；单成员组头保留与后一行的边界间距
  （`verb_group.rs:93-97`、`groups.rs:311-316`）。
- 折叠状态：首个成员变成组头，其余成员高度 0；组内条目之间的 `gap_after=0`。
- 展开状态：组头保留聚合标签（例如 `Read 2 files`，前面仍是 `◈`），并在其下按各自折叠态恢复成员行。
- 手动展开的成员是 `Transparent`：保留自己的行，不打断组（`verb_group.rs:43-52`）。

> COAX 按同一套 `RunStep` 语义实现：`read / list / search / fetch` 为组成员，用户展开的工具与思考为
> 透明条目，`execute / edit / write / other` 与正文等断行；单成员同样折成组头。落点与验证见 §11.3。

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

> 实施后 COAX 已有同族批、通用截断组与折叠思考吞并；当前 `NormalizeDisplayRuns` 按 Grok 的 `RunStep`
> 把相邻组成员（`read / list / search / fetch`）收进同一 `ToolBatchRow`，单成员也折成组头；
> `execute / edit / write / other` 与正文断行。「不吞并思考」「族粒度太粗」两行记录的是首轮状态。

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

第二轮复核补充：

- 本轮只读源码，未重新构建、未跑 mock 探针、未启动 GUI；§11 的实现验证记录来自上一轮。
- Grok 的「旧思考被动词组折到高度 0」只在源码层核实，未运行 TUI 做逐帧对照。
- COAX 回合以思考结束时是否残留「思考中」、回放最后一条思考的预览态，均按代码路径推断，未在宿主复现。
- `Ctrl+E` 后新思考仍收起，属于源码可见的行为差异，未做真实键盘操作验证。

第三轮实现（2026-12-04）补充：

- 上述「回合结束残留」「回放末条思考停在 `Preview`」「`Ctrl+E` 无粘性态」已按 §11.2 落地；回放收尾新增
  `FinishReplayThought` 钩子，代码路径可追。
- 仍未在真实宿主做键盘 / 双击取证；无头布局树只能证明预览版面与折叠类存在。
- 全局隐藏思考的持久化只验证了读路径（`ui.showThinking` 初始化），写路径未重启宿主复核。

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
| 思考粘性结束态 | `Collapsed`；`Ctrl+E` 后为 `Expanded` | `state/mod.rs:168-170、1144-1168`、`selection.rs:493-538` |
| 思考隐藏开关 | `show_thinking_blocks` 默认开；关闭时高度 0 | `settings/defs.rs:921-938`、`entry.rs:487-489` |
| 空思考块 | 结束时删除 | `tracker.rs:1067-1077` |

## 11. 实现状态（2026-12-04）

> 状态：已实现（代码落地并进入回归）；标「未验证」的条目只有编译 / 单测 / 无头布局树证据。

| 优先级 | 项 | 落点 | 结果 |
|---|---|---|---|
| P0 | 工具三态 | `Rows.cs`、`App.axaml`、`CoaxControls.axaml` | `FoldMode` 三态；execute 2+3、read/list 5+3、web/MCP 3 行预览；`… +N lines`；完成时未手动切换才收起；400 ms finish flash 受 `MotionPolicy` 约束 |
| P0 | 思考三态 | `Rows.cs`、`App.axaml` | 运行中默认尾部 3 行；正文 `MarkdownBlock`；结束未手动展开则收起；`Ctrl+E` 全局切换 |
| P0 | 折叠键与双击 | `MainWindow.axaml.cs`、`App.axaml.cs` | `e` 单条循环、`Shift+E` 全部、`Ctrl+E` 思考、`l`/`Right` 展开、`h`/`Left` 收起；双击表头在展开 / 收起间切换；输入框焦点时让路 |
| P1 | 全文查看 | `ToolRow.FullOutput`、`ShowToolOutput` 浮层 | 正文全量保留；详情卡只内联前 N 行，底部「查看全文」+ 复制完整输出 |
| P1 | 批行动词分桶 | `ToolBatchRow`、`Coax.Acp/ToolLabelContract.cs` | 动词桶按首次出现顺序、运行中现在时、失败 `· N 个失败`；WebSearch 按引用域名去重，WebFetch 按调用次数，Subagent 区分运行中 / 已完成 |
| P1 | 长串截断组 | `MainWindowViewModel.CollapseTruncation`、`TruncationRow`、`App.axaml` | 通用混合组：连续工具行 / 批行 / 已折叠思考超过 10 条时保留前 10 条，其余收进 `TruncationRow`；组尾继续增长并入同一组，展开后按原行模板恢复成员行 |
| P1 | 折叠降权 / 选中 / flash | `CoaxControls.axaml`、`Rows.cs` | `spineRow.collapsed` opacity 0.88；`spineRow.selected` 恢复亮度并加行底色；`spineRow.finished` 用 accent 底；flash 400 ms 且 `noMotion` 时不挂常驻装饰 |
| P2 | 长提示折叠 / `r` raw | `Rows.cs`、`App.axaml`、`MainWindow.axaml.cs` | `UserRow` 视觉行超过 3 行折成 3 行 + `…`（按 Unicode 显示宽度折算），可展开 / 收起；指针命中的助手行按 `r` 在 Markdown 与原始源文本间切换 |
| P2 | 粘性提示头 | `MainWindow.axaml`、`MainWindow.axaml.cs` | 视口上方最近一条 `UserRow` 固定在图顶（2 行摘要）；滚到该提示本身时隐藏；切会话先隐藏 |
| P2 | 去重 / 思考吞并 / 组头复制 | `ToolBatchRow`、`MainWindowViewModel.CopyToolBatch` | 折叠的思考被相邻组成员静默吞并（不进标签）；execute / edit 旁的思考保持独立；组头复制「标签 + 成员标题与状态」 |
| P2 | Markdown H4–H6 | `MarkdownBlock.cs`、`CoaxControls.axaml` | H1–H6 各自样式类与字号阶梯 |

验证：

- `build.ps1 -Dev` 成功（仅既有 CS8602 告警）。
- `run.ps1 -Dev -Shot` mock：exit 0、119 张 PNG、`err.txt` 0 字节；`00-main.tree.txt` 与 `00m-worker-transcript.tree.txt` 确认 `stickyPrompt` 已实例化且折叠态为 `spineRow.collapsed op=0.88`、`toolPreviewCard` 模板存在。
- `server/ChatACP.WorkerServer.Tests` 全量 431 项通过（第三轮复跑 436 项，见 §11.2）；`FoldContractTests` 覆盖单击三态循环、无预览跳过、双击按按下前状态、完成时尊重手动展开与思考默认态。

未验证 / 未做：

- 预览态、展开态、双击表头、`e` / `E` / `Ctrl+E` / `r` 在真实宿主的键盘与鼠标行为（本轮未跑键盘 / 双击探针，状态机由 `FoldContractTests` 覆盖）。
- 粘性提示头在长会话里的实际显示与淡出（mock 会话未滚到可触发的位置，只有隐藏态布局树）。
- 完成 flash、选中反白与长提示折叠的像素采样；布局树已确认 `spineRow.collapsed` / `.finished` 类与降权值，选中态与折叠按钮只在代码与样式层验证。

### 11.1 第二轮复核（2026-12-04）

- 核实结论：Grok 保留所有思考块；「只剩最新一条」来自单活跃块 + 结束折叠成一行 + 动词组吞并（§3.0）。
- 文档修订：新增 §3.0（Grok 证据）、§3.5（COAX 实现对照与剩余差异）、§2.3 / §6.3 的状态注记，补齐 §9 / §10。
- 已确认的剩余差异：`Ctrl+E` 无粘性态、预览与表头同排、吞并范围偏窄、无全局隐藏思考、回合结束未收尾思考。
- 本轮未改代码；构建与 431 项测试的结论来自上一轮实现验证，未在本轮重跑。

### 11.2 第三轮实现与验证（2026-12-04）

按 §3.5 前九项差异逐条落地（工具 run 合并见 §11.3）：

| 项 | 落点 | 关键行为 |
|---|---|---|
| 粘性思考态 | `SessionRuntime.ThinkingFoldMode`、`Rows.MarkDone(sticky)`、`FoldContract.AfterThoughtDone` | 默认 `Collapsed`；`Ctrl+E` 改写会话级选择；手动切换或已展开的行保持 |
| 全局切换 | `MainWindowViewModel.ToggleAllThinking`、`MainWindow.axaml.cs` | 遍历会话全部思考，不限于当前渲染窗口；同步截断组开合；收起后重新吞并 |
| 回合结束 | `OnTurnEnded`、`OnTurnFailed` | 先 `CloseThought(runtime)`，再收尾正文 / 追加错误行 |
| 回放收尾 | `SessionController.FinishReplay` 调 `ISessionControllerHost.FinishReplayThought` | 回放末段思考按粘性态收尾；吞并交给随后的 `RebuildDisplay` |
| 相邻吞并 | `AbsorbCollapsedThoughts`、`HostAt` | 只挂到最近的组成员（read / list / search / fetch）；遇到 execute / edit / 正文即停；折叠后由 UI 回调再扫一次 |
| 预览版面 | `App.axaml` 思考模板 | 表头 / 预览 / 正文改为纵向三段，预览 `MaxLines=4`，超行由 `FoldPreview.Tail` 前置 `…` |
| 全局隐藏 | `ShowThinking`、`Ctrl+Shift+H`、`ui.showThinking` | 隐藏只重建渲染窗口，行数据保留；命令面板同步 |
| 截断组 | `IsTruncationMember`、`GroupToolRows`、`AppendDisplayRow` | 隐藏思考不占名额；未吞并的折叠思考计入 |
| 生命周期 | `ReleaseHost` 于移除、裁剪、重建、截断组释放 | 旧宿主不残留事件订阅 |

验证：

- `build.ps1 -Dev`：0 错误，仅基线 `MainWindow.axaml.cs(1620,71) CS8602`。
- `server/ChatACP.WorkerServer.Tests -c Release`：436 项通过（新增 `ThoughtFinishUsesStickyModeUnlessPinnedOrExpanded` 覆盖粘性态矩阵）。
- `run.ps1 -Dev -Shot` mock（加入回放收尾钩子后重跑）：exit 0、119 张 PNG、`err.txt` 0 字节；`00m-worker-transcript.tree.txt`
  显示思考行纵向布局（`Button.thoughtToggle [0,0 342x20]` → `TextBlock.thoughtPreview.thoughtPreviewBlock [0,21 342x63]`
  → `Border.thoughtBody [0,0 0x0] hidden`），另有 7 处 `spineRow.collapsed` 与 2 处 `spineRow.collapsed.finished`（`op=0.88`）。
- `git diff --check` 干净；文档与代码均无 U+FFFD 替换字符。

未验证：真实宿主的 `Ctrl+E` / `Ctrl+Shift+H` 键盘操作、双击表头、回放末条思考的肉眼效果；本节结论来自代码路径、
单测与无头布局树。

### 11.3 工具 run 合并（2026-12-04 第四轮）

- 规则对齐 Grok 的 `RunStep`：`read / list / search / fetch` 为组成员，成员 ≥1 即折成组头；思考与用户展开的
  工具是透明条目（保留自己的行、不计数、不切断 run）；`execute / edit / write / other`、正文、用户消息、错误断行。
- 落点：`Coax.Acp/ToolRunContract.cs` 计算合并区间；`MainWindowViewModel.NormalizeDisplayRuns` 在追加、重建、
  `Ctrl+E` 收起、指针折叠后统一重整；`AbsorbCollapsedThoughts` 只把折叠思考挂到最近的组成员。
- 测试：`ToolRunContractTests` 覆盖单成员折叠、透明条目不计数 / 不能做起点、尾随透明留在区间外、断行。
- 验证：`build.ps1 -Dev` 0 错误；443 项测试通过；`run.ps1 -Dev -Shot -AutoRun` mock exit 0、123 张 PNG、
  `err.txt` 0 字节。`45-turn.rows.txt` 为
  `thought → plan → agent → tool-batch → tool → tool-batch → tool → tool-batch → agent → permission → 4×tool`；
  `00-main.tree.txt` 里两个单行工具的珠子分别是 `bead.write` 与 `bead.execute`，批行使用组头珠子，
  与「write / execute 断行、read 组合并」一致。
- 未验证：真实 Grok TUI 的逐帧对照；mock 样本只覆盖 read / execute / write，未覆盖 WebFetch / MemorySearch / MCP。

### 11.4 Review round-01 复核整改（2026-12-04）

按 `.vscode/workers/review-loop/20261204-180730-ajsa/round-01-for-primary.md` 逐条核对后修正：

| Review 项 | 修正 | 证据 |
|---|---|---|
| P0 超 8 MiB 工具结果不可逆截断 | 新增 `Coax.Acp/ToolOutputStore.cs`：内存上限内保留原文，超过上限落临时文件，`ReadFullOutput()` 按需回填；`ShowToolOutput` 用它。内联段仍只裁显示 | `ToolOutputStoreTests`（内存 / 落盘 / 回填 / 释放） |
| P1 预览末尾换行多出省略号 | `FoldPreviewContract` 按 Grok `str::lines` 口径计数：去掉末尾空段后再判预算 | `ExactFitWithTrailingNewlineHasNoEllipsis`、`WrapLinesDropsTrailingEmptySegment` |
| P1 软换行未计入视觉预算 | `For(kind, text)` 先折成视觉行，再套 read 5+3 / execute 2+3 / 默认前 3 的预算；`Rows.cs` 的 `FoldPreview` 委托同一实现。§11.5 起折行改按 Unicode 显示宽度（CJK=2 列） | `SoftWrapCountsTowardTheVisualBudget`、`ReadKeepsFiveHeadAndThreeTailVisualLines`、`CjkCharactersCountAsTwoColumns` |
| P1 大输出预览尾行取内联前缀 | 预览在结果落地时按全文算一次并缓存；不再用 64000 字符前缀 | `LargeOutputTakesTheRealTail` |
| P1 单击即折叠 | 表头 `Click` 单击只选中（选中由 tunnel PointerPressed 完成），双击窗口内第二下才走一次 `next_fold_mode` | 隐藏桌面像素 `coax-fold7-83061194/`：`before.png`→`single.png` 仅行内高亮变化（y 329-369、9,500 px），`single.png`→`double.png` 展开详情（82,525 px 变化） |
| P1 `Ctrl+E` 抢 TextBox | 与其它折叠键一致：`e.Source is not TextBox`、`ComposerOf(e.Source) is null`、非终端焦点才处理 | 代码路径；真实键盘未验收 |
| P1 重建 / 加载更早 / `Ctrl+E` 收起只折尾段 | `GroupToolRows`、`LoadEarlier` 合入后、`ToggleAllThinking` 收起分支都改整窗 `CollapseTruncation(..., fullScan: true)`；追加路径仍只扫尾段 | 代码路径；截断组重建未做单测 |
| P1 WebSearch 未按域名去重 | 新增 `Coax.Acp/WebSources.cs`；成功结果的引用域名进 `ToolRow.Sources`，动词组按去重后的网站数计数，无来源时退回调用次数 | `WebSourcesTests` |
| P1 失败搜索不可折 | `ToolClassContract.IsFoldable`：普通 `Search` 无条件可折；`IntegrationSearch` / `MemorySearch` 才要求 `!failed && hasPreview`（Grok `search.rs:521-525` / `search_tool.rs` / `memory_search.rs`） | `PlainSearchStaysFoldableWhenFailedOrEmpty`、`SearchToolAndMemorySearchRequireSuccessAndPreview` |
| P1 Subagent 无独立计数 | `ToolLabelContract` 增加 `subagent` 桶：`正在运行 N 个子任务，已完成 M 个`；`JoinsVerbGroup` / `Family` 接受 `subagent` | `SubagentMixedStatesReportRunningAndDone`；mock 两条 subagent 工具行的组头为 `运行 2 个子任务`。ACP 仍未产出真实 subagent 通知 |
| P2 长提示省略号另起一行 | 折叠预览直接绑定完整正文，由控件按真实气泡宽度连续换行，再用 `MaxLines=3` + `CharacterEllipsis` 收到 3 个视觉行；`UserRow.CanFold` 改按 Unicode 显示宽度折算（`PromptColumns=48`） | `LongPromptEllipsisStaysOnTheLastVisibleLine`、`ShortPromptIsNotFolded`；`70b-user-prompt`：`canFold=True layoutLines=3 maxLines=3 chars=79 bytes=237`，OCR 三行且第三行以 `..` 截断 |

验证：

- `build.ps1 -Dev`：0 警告 0 错误（含 `MaxLines` / `TextTrimming` 的 XAML 编译）。
- `server/ChatACP.WorkerServer.Tests -c Release`：全量复跑 490/490；中间一次 `AgentsConfigTests.CasConflict_ExternalWriter_RetriesAndLands` 出现时序抖动（3 次单跑 1 次通过），与本轮改动无关。
- 长提示折叠的真实宿主像素：隔离 `CHATACP_HOME` 在隐藏桌面启动 mock 实例（1440×900），`--autorun` 发送 5 句英文提示；修复前 `shot1.png` 的 OCR 读到 6 行；绑定完整正文 + `MaxLines=3` 后 `shot3.png` 的 OCR 只读到 3 行，连续换行，第三行以 `...` 截断（`shot2.png` 是中间态：3 行但 60 列估算造成断行）。
- 单击 / 双击的真实宿主像素：同一隐藏桌面实例里先单击工具表头，`before.png`→`single.png` 的差异只在行内（y 329-369，9,500 px，选中高亮）；随后双击同一落点，`single.png`→`double.png` 有 82,525 px 变化，展开终端输出详情。
- 隐藏桌面前台窗口句柄在截图前后保持不变（未抢焦点）。

未验证（以下三项已由 §11.5 补齐或修订）：

- 思考行 / 批行 / 截断组的双击折叠、`Ctrl+E` 在输入框内让路、截断组重建后的肉眼结果。
- 工具预览卡的最终像素（单测覆盖文本形态，XAML 绑定为 `ToolRow.PreviewText`）；完成 flash、选中反白、sticky prompt 与 H4-H6 的像素采样同样未做。
- `subagent` 桶的宿主样本；`WebSources` 只覆盖正文字符串里的 http(s) 链接。

### 11.5 Review round-02 复核整改（2026-12-04）

按 `.vscode/workers/review-loop/20261204-180730-ajsa/round-02-for-primary.md` 逐条核对。代码侧有三处需要修正
（普通 Search 可折规则、WebFetch 混入 WebSearch 来源、预览按字符而非显示宽度），其余是真实宿主取证缺失。
本轮把可折叠判定与动词组词表抽成 `Coax.Acp` 的纯函数，新增回归测试，并用 `COAX_PROBE_FOLD` 在 mock 宿主逐项取证。

| Review 项 | 修正 | 证据 |
|---|---|---|
| 普通 Search 被并进 SearchTool 的失败 / 空结果规则 | `ToolClassContract.IsFoldable`：`Search => true`；`IntegrationSearch` / `MemorySearch` 才要求成功且有结果。`ToolRow.IsFoldable` 委托同一函数 | `PlainSearchStaysFoldableWhenFailedOrEmpty`、`SearchToolAndMemorySearchRequireSuccessAndPreview` |
| WebFetch 被当作 WebSearch 提取并去重来源 | `CollectsWebSources => Verb == ToolVerb.WebSearch`；`ToolLabelContract` 只合并 WebSearch 的 `Sources` | `WebSearchCountsDistinctDomains`、`WebFetchKeepsCallCountAndIgnoresSources` |
| 预览预算仍按 60 列 / UTF-16 字符硬断 | `FoldPreviewContract` 全程按 Unicode 显示宽度折行（CJK / emoji=2 列，`PreviewColumns=48`）；工具预览 `NoWrap` + `MaxLines`，思考尾部取 3 个视觉行 + `MaxLines=4` | `72b-thought-truncated`：`layoutLines=4 maxLines=4 chars=72`；`76b-read-preview`：卡 `303x171`、文本 `285x157`、`layoutLines=9 maxLines=9 chars=197`，OCR 读到 5 行首部与 3 行尾部 |
| 用户提示 `CanFold` 按固定 60 字符估算 | `UserRow.UpdateFold` 改用 `VisualLineCount(text, PromptColumns=48)`；XAML 仍喂完整正文 + `MaxLines=3` + `CharacterEllipsis` | `70b-user-prompt`：`canFold=True visible=True layoutLines=3 maxLines=3 chars=79 bytes=237`；OCR 三行中文，第三行以 `..` 截断 |
| Subagent 只有标签分支，无混合完成态样本 | 词表抽到 `ToolLabelContract`，`subagent` 桶区分运行中 / 已完成；MockAgent 加两条 subagent 工具行 | `SubagentMixedStatesReportRunningAndDone`、`SubagentAllRunningUsesPresentTense`；mock 组头 `搜索 2 个网站，抓取 1 个网站，运行 2 个子任务，搜索 1 条记忆` |
| 思考 / 批行 / 截断组双击未验收 | 双击仍由表头 `Button.RaiseEvent(ClickEvent)` 走 `App.OnFoldHeaderClick` 与 `NormalizeAfterFold` | `71` Expanded → `72` Collapsed（112,935 px）；`73` Expanded → `74` Collapsed（103,341 px）；`76` 批行 `open=True`；`76b` 批内 read `fold=Preview`；`81` 合成截断组 `before=False → after=True`，`81b` 展开 `count=3 displayItems=2` |
| `Ctrl+E` 在 TextBox 内让路未验收 | 直接调窗口 `OnKeyDown`，分别用 composer `TextBox` 与窗口作 `Source` | `ctrlE.textbox handled=False`（折叠态不变）；`ctrlE.window handled=True after=Collapsed` |
| 隐藏思考重启持久化未验证 | 同一 `CHATACP_HOME` 连跑两进程：第一次 `ToggleThinkingVisibility` 后 `KEEP_HIDDEN` 退出，第二次 `=restart` 只读 | `agents.json` 落 `"showThinking": false`；重启 `showThinking=False thoughtRows=0 rows=6` |
| 工具预览 / flash / 选中反白 / sticky / H4–H6 缺像素证据 | 每阶段整窗 PNG + 布局树 + 样式读数 | 选中 `74`→`75`：9,558 px，bbox `(292,369,699,400)`；flash `74`→`75b`：9,385 px，行底 `(33,37,43)`→`(37,40,48)`，最大通道差 5；sticky `77/78`：`visible=True offset=420/1488`，贴顶 `offset=0` 时 `visible=False`；Markdown：`mdH4=13px mdH5=12.5px mdH6=12px`，OCR 三档标题同框 |
| 真实 Grok TUI 逐帧对照 | 未做 | 见「未验证」 |

验证：

- `build.ps1 -Dev`：0 警告 0 错误；`git diff --check` 干净；改动文件 U+FFFD 计数为 0。
- `server/ChatACP.WorkerServer.Tests -c Release`：513/513 通过。新增 13 项：`ToolLabelContractTests`（9）、`ToolClassContractTests` 的 `IsFoldable` 4 项。首轮全量曾复现 `AgentsConfigTests.CasConflict_ExternalWriter_RetriesAndLands` 时序抖动（单跑通过），最终全量 0 失败。
- 探针 `%TEMP%\coax-fold20\shot`：`COAX_PROBE_FOLD=1` + `--mock --autorun --shot --shot-exit`，exit 0，19 张 PNG；重启档 `restart\`，exit 0，2 张 PNG。探针读数在 `70-fold.probe.txt`。
- 展开 / 收起后 extent：`talltool.extent before=2223 after=2223 released=False`，`layout.invalidate` 同样不变。该读数只说明当前窗口没留下陈旧高度，未证明也不会证明存在 extent 缺陷。

未验证：

- 真实 Grok TUI 的逐帧对照（本轮仍只读源码）。
- `Ctrl+E` 的修饰键传播：`win_send_keys` 用 `PostMessage` 发组合键，Avalonia 看到 `mods=None`；
  OS 级的 `e/E/l/h/r` 与本轮新增的输入框让路已用真实 `WM_KEYDOWN` 取证，`Ctrl+E` 分支仍以合成事件为准。
- 完成 flash 的观感：像素差只有 4/3/5 个色阶（`CoaxAccent16` 预混底色），能测到但很弱；如需要更强提示，属于设计调整。

### 11.6 Review round-03 复核整改（2026-12-04）

按 `.vscode/workers/review-loop/20261204-180730-ajsa/round-03-for-primary.md` 逐条核对。
`fold20` 的 read 预览行内省略号是真实缺陷，其余是取证口径与未接入的通知面。

| Review 项 | 根因 / 修正 | 证据 |
|---|---|---|
| read 5+3 按视觉行完整呈现，行内被省略号裁切 | 预览改为 `FoldPreviewText`（按控件实测像素宽度重排），样式选择器用 `:is(TextBlock).toolPreviewText` 落到该控件；此前固定 48 列预折行 + `NoWrap/CharacterEllipsis` 在 285px 卡宽下把行尾裁掉 | `coax-fold26`：`76b-read-preview preview=197`、`card=True/303x171 text=285x157 layoutLines=9 maxLines=9`；样式读数 `fs=15 font=Cascadia Mono`；OCR 读到完整的 `public sealed partial class TranscriptRow`、`public bool IsSelected { get; set;}`、`public string Name { get;`、`public string Body { get;` |
| 12 / 30 条连续工具要经生产扫描路径收组并保留前 10 | 扫描逻辑抽成 `Coax.Acp/TruncationRunContract`（`VisibleLimit=10`、`>11` 才收组）；mock 回合追加 12 / 30 两条 run（中间用正文断开），走 `AppendDisplayRow → CollapseTruncation` | `TruncationRunContractTests` 6 项；`coax-fold26`：`truncation.0 participants=12 hidden=2 kept=10`、`truncation.1 participants=30 hidden=20 kept=10`、`doubleclick ok=True` |
| Subagent 需要真实 ACP 分派与混合完成态 | 新增 `SubagentLifecycle`：解析 `_x.ai/session_notification` 的 `subagent_spawned / subagent_progress / subagent_finished`；`MainWindowViewModel.ApplySubagent` 用 `ToolRow` 建行并推进活动词；mock 改为真实三条通知（A 完成、B 保持运行） | `coax-fold26`：`subagent.rows count=2 mixed=True`，A `status=completed title="子代理完成（42.3s）：…"`，B `status=in_progress title="子代理运行中：… · read_file"`；组头 `正在搜索 2 个网站，正在抓取 1 个网站，正在运行 1 个子任务，已完成 1 个，正在搜索 1 条记忆`；`SubagentLifecycleTests` 7 项 |
| `e/E/Ctrl+E/l/h/r` 的真实键盘路由 | 新增 `COAX_PROBE_KEYS`：探针等待回合收尾后写 `keys.ready.txt`（表头 / 输入框客户区坐标），外部用 `lowlevel-computer-use` 在隐藏桌面点击并发 `WM_KEYDOWN` | `coax-keys1`：真实按键序列 `E → L → H → Shift+E → Ctrl+E → R` 均到达 `OnKeyDown`；状态 `Collapsed → Expanded → (L 保持) → Collapsed → Expanded`；点输入框后 `type_text e` 只改 `composer="e"`，折叠态不变 |
| 回放末条思考在真实宿主按粘性态收起 | 新增 `--load-session` 探针分支；mock 的 `session/load` 历史末尾补一条 `agent_thought_chunk`，让 `FinishReplayThought` 有对象 | `coax-replay1`：`rows=4 thoughts=2 lastFold=Collapsed lastRunning=False collapsed=True` |
| 真实 Grok TUI 逐帧对照 | 未做：需要交互式 TTY 与真实额度，本轮不启动 | 见「未验证」 |

验证：

- `build.ps1 -Dev`：0 警告 0 错误。
- `server/ChatACP.WorkerServer.Tests -c Release`：529/529 通过（新增 `TruncationRunContractTests` 6 项、
  `SubagentLifecycleTests` 7 项）；`AgentsConfigTests.CasConflict_ExternalWriter_RetriesAndLands`
  仍偶发时序抖动（单跑 3 次 1 失败），与折叠改动无关。
- `coax-fold26`：exit 0，17 张 PNG，`err.txt` 0 字节。
- `coax-keys1`：隐藏桌面启动，窗口句柄 `171058994`；点击 / 按键前后前台窗口未被抢（`focus_stealing:false`）。

### 11.7 Review round-04 复核整改（2026-12-04）

按 `.vscode/workers/review-loop/20261204-180730-ajsa/round-04-for-primary.md` 逐条核对。
11.6 里「E / L / H / Shift+E / Ctrl+E 均到达 OnKeyDown」只能证明按键消息到达，
**不能证明修饰键**：Avalonia 的 `KeyModifiers` 取 OS 物理键态，`win_send_keys` 投递的
`WM_KEYDOWN(VK_CONTROL/VK_SHIFT)` 在 `OnKeyDown` 里读出来仍是 `mods=None`。本轮更正这条口径。

| Review 项 | 结论 / 修正 | 证据 |
|---|---|---|
| 思考尾部预览按实际宽度保留 3 个视觉行 | 模板已改为 `FoldPreviewText FullText="{Binding Text}" PreviewKind="thought"`，不再绑定 48 列 `PreviewText`。本轮又修两处：`TextBlock.thoughtPreview` 选择器对 `FoldPreviewText`（TextBlock 子类）不命中，改为 `:is(TextBlock).thoughtPreview`，字号 / 行高显式对齐 Markdown 正文（`CoaxFsChat` / `CoaxFsChatLine`）；单格宽取 `min("M", "中"/2)`，避免比例字体下中文行只填一半宽度 | `coax-fold38`：`72b-thought-truncated bounds=326x104 layoutLines=4 maxLines=4 columns=40 measureWidth=326 cell=8.1 fontSize=16.2 chars=49 first=…`；4 行 = `…` + 尾 3 视觉行；列数由 326px 实测宽度算出（48 列固定值已不参与 UI） |
| Ctrl+E / Shift+E 的真实修饰键链路 | **未验证**：`win_send_keys` 的 `LeftCtrl` / `LeftShift` 各自作为独立 `WM_KEYDOWN` 到达，`mods` 均为 `None`；AHK 未安装（`ahk_status installed=false`）；隐藏桌面 `GetForegroundWindow()=0`，`SetForegroundWindow` / `SwitchToThisWindow` / `keybd_event` 无法建立前台，修饰键注入没有落到应用输入队列 | `coax-keys1`：`key=E mods=None`、`key=LeftCtrl mods=None`、`key=LeftShift mods=None`；`coax-keys4/sendinput3.log`：`helper-fg=0 set=False fg=0 after-switch=0`；合成 `KeyEventArgs` 路径仍可复现：`ctrlE.window handled=True after=Collapsed` |
| `r` 切换 Markdown / 原文 | 已用真实 `WM_KEYDOWN r` 验证：探针先把最后一条助手行设为 raw 目标，外部发 `r` 后时间线从 `raw=md` 变为 `raw=md/raw` | `coax-keys3/71-keys.probe.txt`：`keys.rawTarget=8 rawModeBefore=False`；`key=R mods=None`；`23:12... raw=md` → `... raw=md/raw`；截图 `os-02-raw.png` |
| 工具行 500ms 双击展开 / 收起 | 探针目标改为回合末尾的独立工具 `probe_tail`，收起前重新 `RealizeRowAsync`；本轮展开、收起都命中同一行的表头 | `coax-fold38`：`tool.doubleclick expand=True`、`collapse.realized=True onScreen=True`、`collapse=True`、`74-tool-collapsed fold=Collapsed`；`73 vs 74` 像素差 `(292,76,714,686)` |
| verb run 后剩余折叠工具参与 truncation | 与 Grok 一致：verb-run 成员被 claim 后**不再参与** truncation（`groups.rs:87-105` 的 claimed 掩码、`:199-205` 的 `is_claimed` 跳过）；COAX 的 `ToolBatchRow → Claimed` 正是这条投影。可参与的是非 verb 族的折叠 Other 工具，12 / 30 两条 run 均按生产扫描路径收组 | `groups.rs:84-108`（先 `scan_verb_runs` 再 `scan_truncations`）、`:178-186`（`participates_in_truncation`）；`coax-fold38`：`truncation.0 participants=12 hidden=2 kept=10`、`truncation.1 participants=30 hidden=20 kept=10`、组头标签 `运行 2 / 20 个工具` |
| Subagent `(subagent_id, attempt_id)` + 事件顺序 | 新增 `SubagentAttemptTracker`（PendingFinish / Running / Finished、`eventId` 序号去重、每子代理 8 个 attempt、旧 attempt 只记账）；`ApplySubagent` 先归并再落行 | `SubagentLifecycleTests` 覆盖迟到完成、旧 attempt 完成、无序号回退；`coax-fold38`：`sub_parity_c:current=att-c2 c1=Finished c2=Running`，行 `#att-c1 completed`、`#att-c2 in_progress` |
| Subagent 时长格式 | `FormatDuration` 改为 Grok 形态（`<10s` 一位小数、`<60s` 整秒、`2m5s`、`1h2m`） | `coax-fold38`：`子代理完成（42s）`、`（8.6s）`；单测 `InlineData(500,"0.5s")` / `125000,"2m5s"` |
| 「查看全文」浮层 + 全文复制 | 浮层在真实宿主打开并量到卡片与正文；复制命令执行到剪贴板写入，但本会话无交互桌面，`SetTextAsync` 抛 `CLIPBRD_E_CANT_OPEN`，读回为空 | `coax-fold38`：`output.overlay open=True title="Run Run: mock" chars=92999 card=1100x640 textChars=92999`；`output.copy expected=92999 clipboard=0 clipErr="COMException: OpenClipboard Failed (0x800401D0)"`；同一会话 PowerShell `Set-Clipboard` 后 `Get-Clipboard` 仍为空 |
| truncation 组摘要复制 | 命令与 `CopyText` 负载可取（expected=190），OS 剪贴板同样不可用 | `batch.copy label="读取 3 个文件" expected=190 clipboard=0` |
| 选中反白 / 400ms finish flash | 目标行先滚回视口再截图，像素差集中在行带内 | `coax-fold38`：`tool.selected.inView=True onScreen=True`、`flash justFinished=True row=probe_tail onScreen=True`；`75 vs 75c` 差 `(292,639,700,679)`，`75b vs 75c` 差 `(292,647,700,671)` |
| 真实 Grok TUI 逐帧对照 | **未验证**：本机没有可运行的 `grok` / `xai-grok-pager` 二进制（`Get-Command grok` 无结果，`grok-build/target/release` 无产物），需要交互式 TTY 与真实额度 | 本会话 `Get-Command grok`、`Test-Path target/release/xai-grok-pager.exe` 均无输出 |

验证：

- `build.ps1 -Dev`：0 警告 0 错误。
- `server/ChatACP.WorkerServer.Tests -c Release`：545/545 通过。
- `coax-fold38`：exit 0，18 张 PNG，`err.txt` 0 字节。
- `coax-keys3`：隐藏桌面启动，真实 `WM_KEYDOWN e/h/l/r`；`coax-keys2/3/4` 的 Ctrl+E 注入尝试均未建立前台。

### 11.8 Review round-05 复核整改（2026-12-05）

按 `.vscode/workers/review-loop/20261204-180730-ajsa/round-05-for-primary.md` 逐条核对。
两项实现偏差（思考预览排版、旧 attempt 退休）已修；修饰键、OS 剪贴板、真实 Grok TUI 仍是环境限制。

| Review 项 | 结论 / 修正 | 证据 |
|---|---|---|
| 思考 Truncated 按实际排版保留尾部 3 个视觉行并维持 Markdown 样式 | 模板不再把原始 `Text` 绑到 `FoldPreviewText`；改为 `MarkdownBlock` + `TailClipHost`：按正文行高 × 3 从底部裁切，`…` 由控件在窗口上方绘制。`TailClipHost` 把正文底边贴住窗口底边，并对正文设局部裁剪，顶部不会露出半行；`Border.thoughtBody.tail` 在基础样式之后覆盖卡片底色 / 边框 / 内边距。`FoldPreviewContract` 删除 `"thought"` 分支与等宽字符 `Tail`，预览不再按单格宽度估算折行 | `coax-fold43`：`72b-thought-truncated tailClip clip=True ellipsis=True bounds=326x104 tailHeight=77.8 lines=3 contentHeight=569 markdownChars=495 visibleText="1. | 比例字体折行由文本布局决定 | 2. | 尾部窗口只保留最后三个正文行 | 最后一行作为尾部锚点：markdown tail anchor 与 tail-code。"`（前两项是窗口上沿不足 1px 的上一行残余，截图中不可见）；`tailHeight=77.8 = CoaxFsChatLine(25.9) × 3`（系统文字缩放 125%）；4× 放大截图确认省略号下 3 行完整、无半行残影，`tail-code` 为等宽 / 底色的行内代码，`markdown tail anchor` 为 SemiBold；同一截图 OCR：`2.尾部窗口只保留最后三个正文行` / `最后一行作为尾部锚点：markdowntail` / `anchor 与 tail-code。` |
| 展开 / 收起仍共用同一正文控件 | 展开态 `ClipTail=false`：`Border.thoughtBody [326x637]`、`TailClipHost [306x621]`、`…` 隐藏；收起态整块 `Border.thoughtBody ... hidden`（`72-thought-preview.tree.txt`）。Markdown 只解析一次，预览与展开复用同一 `MarkdownBlock` | `coax-fold43/71-thought-expanded.tree.txt`、`72-thought-preview.tree.txt`；`thought.doubleclick expand=True` / `collapse=True` |
| 新 Subagent attempt 接管时退休旧运行行 | `SubagentDecision` 增加 `RetiredAttempt`：`ReduceSpawn` 在 `ApplyNewAttempt` / `ApplyWithPendingFinish` 返回被接管的旧 attempt 键（legacy 行为空串）。`MainWindowViewModel.RetireSubagentRow` 只把仍在运行的旧行置 `Status="superseded"`；`ToolRow.IsRetired` 不计运行态、不出状态图标、摘要不追加状态（`StatusText=""`），`OnStatusChanged` 仍触发 400ms flash、不改折叠态（对齐 Grok `finish_running_with_time`）。旧 attempt 的迟到完成继续走 `RecordOnly`，不写任何行（Grok `reduce_finish` 非当前 attempt 同样不渲染） | mock 新增 `sub_parity_d`（d1 running → d2 spawn → d1 迟到 failed）；`coax-fold43`：`subagent.rows ... id=subagent:sub_parity_d#att-d1 status=superseded running=False title="子代理运行中："旧 attempt 仍在运行时被接管" · read_file" | id=...att-d2 status=in_progress`；`subagent.retired sub_parity_d:current=att-d2 d1=Finished d2=Running` |
| 旧 attempt 不得抬高批头运行计数 | 动词组摘要按 `SubagentId`（Grok 的 `child_session_id`）去重并合并 running / failed（`verb_group.rs` 的 `sources` / `running_sources`）：同一子代理重试的多个 attempt 只计一次，running 取任一 attempt 在跑 | `coax-fold43`：`subagent.batch label="正在搜索 2 个网站，正在抓取 1 个网站，正在运行 3 个子任务，已完成 1 个，正在搜索 1 条记忆" items=9`——6 条子代理行（a、b、c1、c2、d1、d2）按 4 个 child 计，running = b、c、d 共 3 个 |
| `SubagentAttemptTracker` 的退休键有单测 | 新增 `NewAttemptReportsRetiredRunningAttempt`、`RetiredAttemptIsReportedEvenWhenItAlreadyFinished`、`TypedAttemptRetiresLegacyRow`；原 `LateFinishForSupersededAttemptIsRecordOnly` 保留 | `server/ChatACP.WorkerServer.Tests/Fold/SubagentLifecycleTests.cs`；`FoldPreviewContractTests` 移除 3 项已删除的 `Tail` / `"thought"` 用例，测试总数保持 545 |
| Ctrl+E / Shift+E 的真实 OS 修饰键链路 | **未验证**（同 §11.7）：`win_send_keys` 的修饰键不进入 Avalonia 的物理键态；隐藏桌面无法建立前台输入。本轮键路由代码未改，未重跑键盘探针 | `coax-keys4/sendinput3.log`：`helper-fg=0 set=False fg=0 after-switch=0` |
| 全文复制 / 组摘要复制的 OS 剪贴板往返 | **未验证**：仍是 `clipboard=0`、`CLIPBRD_E_CANT_OPEN`。本轮额外在 `lowlevel-computer-use` 新建的隐藏桌面（`WinSta0\coax-clip`）里独立复测：`Set-Clipboard` 成功、`Get-Clipboard` 仍为空——同一窗口站没有可用的交互式剪贴板所有者，属环境限制 | `coax-fold43`：`output.copy expected=92999 clipboard=0 match=False clipErr="COMException: OpenClipboard Failed (0x800401D0 (CLIPBRD_E_CANT_OPEN))"`、`batch.copy label="读取 3 个文件" expected=190 clipboard=0`；隐藏桌面脚本结果 `set=ok read=[]` |
| 与真实 Grok TUI 逐帧对照 | **未验证**：本机没有可运行的 `grok` / `xai-grok-pager` 二进制，需要交互式 TTY 与真实额度 | 同 §11.7 |

验证：

- `build.ps1 -Dev`：0 警告 0 错误。
- `server/ChatACP.WorkerServer.Tests -c Release`：545/545 通过。首次复跑时 `AgentsConfigTests.CasConflict_ExternalWriter_RetriesAndLands` 出现一次既有时序抖动（§11.6 已记录），随后整批复跑 545/545。
- `coax-fold43`：exit 0，18 张 PNG，`err.txt` 0 字节；思考尾部、子代理退休、双击、truncation、sticky 读数与截图齐全。
- 隐藏桌面剪贴板复测：`coax-clip`（`WinSta0\coax-clip`）内 `Set-Clipboard` 成功、`Get-Clipboard` 为空，测试后已 `close_headless_desktop` 并删除脚本。



### 11.9 单击折叠与视口锚定（2026-12-07）

用户反馈「单击消息条目无法展开，且展开后不知道跳转到哪去了」。§11.4 的「单击只选中、500 ms 内第二下才折叠」
按此作废：ChatACP 的每个表头都是普通 `onClick` 切换，Coax 跟同一条语义。

**单击即折叠**

- `App.axaml.cs`：`OnFoldHeaderClick` 只发一次 `window.ToggleRowFold(context)`。删除 `_lastFoldClickTarget`、
  `_lastFoldClickAt`、`_foldPressStart`、`FoldDoubleClickWindowMs` 与「第二下按起点折叠」的分支。
- `Rows.cs` / `FoldContract.cs` / `FoldContractTests.cs`：删除 `OnHeaderPressed`、`ApplyDoubleClick`、
  `DoubleClickTarget` 与对应测试；思考、工具、批行、截断组、长用户提示统一走 `ToggleRowFold` 的一次切换。
- 选中仍由 tunnel `PointerPressed` 完成；表头 Click 同时把该行设为 `e` / `E` / `l` / `h` 的目标。

**展开后不跳**

根因有两段：展开长高后 `TranscriptAutoScroll` 在跟随态按 `ExtentDelta > 0.5` 追底；折叠后的重整
（`NormalizeDisplayRuns` + `CollapseTruncation(fullScan:true)`）会 Remove/Insert 大量行，
期间 extent 瞬时收缩会把 `ScrollViewer.Offset` 夹到很前面。

- `MainWindow.axaml.cs` 新增视口锚定：点击前记下被点行（以及视口内位于它上方的备选行）的顶边与当前偏移；
  `DispatcherTimer` 每帧读真实几何，行顶边偏移多少就把 Offset 同量修回。锚定最多 90 帧，几何连续稳定 6 帧后结束。
- 重整期间行容器被虚拟化回收时，退回点击前的偏移；行重新实现后再按行顶边精修。这样「瞬时夹到很前面」也能拉回。
- `TranscriptAutoScroll.HoldForLayout` / `ReleaseLayoutHold`：锚定期间挂起追底与 extent 触发的 re-follow；
  结束时按最终几何恢复 Following / Browsing。用户在底部单击展开时会离开追底态，新输出不会再把正在读的内容拽走。
- 「显示更早」在指针按下时先按 prepend 模式锚定：偏移随头部插入的 extent 增量同量右移。
- `MainWindowViewModel.SetAllFolds`（`E` / `Ctrl+E`）不再 `RebuildDisplay`（Reset 让 extent 归零、跳到顶部），
  改为原地 `NormalizeDisplayRuns` + `CollapseTruncation(fullScan:true)`；批量切换前同样先锚定。

**取证（mock，真实宿主，隐藏桌面）**

- `build.ps1 -Dev -Fast`：0 警告 0 错误。
- `server/ChatACP.WorkerServer.Tests -c Release --filter "FullyQualifiedName~Fold"`：121/121 通过。
- `COAX_PROBE_FOLD=1` + `--mock --autorun --shot --shot-exit`，证据目录 `%TEMP%\coax-fold-final\shot`：
  exit 0，20 张 PNG，`err.txt` 0 字节；读数在 `70-fold.probe.txt`。

| 场景 | 读数 |
|---|---|
| 思考表头一次 Click | `thought.singleclick expand click=True ... rowTopΔ=0.0`，`fold=Expanded`；再一次 `fold=Collapsed`，`rowTopΔ=0.0` |
| 工具表头一次 Click（底部、Following） | `tool.singleclick expand click=True mode=Following→Browsing ... rowTopΔ=0.0` |
| 批行一次 Click（中段、Browsing） | `batch.singleclick click=True ... rowTopΔ=0.0`，`batch.open=True` |
| 批内 read 一次 Click | `read.singleclick click=True ... rowTopΔ=0.0`，`fold=Preview` |
| 截断组一次 Click | `truncation.singleclick click=True offset=1500→1500 rowTopΔ=0.0`，`truncation.open=True`（组行会被重整替换，位置读数取组头上方见证行） |
| 浏览态中段批行展开 / 收回 | `anchor.browse expand ... offset=420→420 rowTopΔ=0.0`；`restore ... rowTopΔ=0.0` |
| 追底态展开大输出工具 | `anchor.following onScreen=True top=535.0`；`expand click=True mode=Following→Following ... rowTopΔ=0.0`；`restore ... rowTopΔ=0.0` |
| `e` 键路径 | `e.target before=Collapsed after=Expanded restored=Collapsed` |

已知边界：

- 在内容最末尾收起最后一行时，新的 extent 小于旧偏移，ScrollViewer 必须夹底：`tool.singleclick collapse`
  的 `rowTopΔ=104`、`atBottom=True`。这是夹底几何，不是锚定失效。
- 截断组的行实例在 `CollapseTruncation(fullScan:true)` 里会被替换，探针改用组头上方一行做位置见证；
  组行自身无法跨重建保持引用。
- 本轮读数来自真实布局（`TranslatePoint` / `ScrollViewer.Offset/Extent`）与 20 张整窗截图；
  OCR 引擎在本机安装超时，未对截图做文字识别。

### 11.6 后续变更（2026-12-21）：用户消息取消折叠并改为 Markdown + 按内容收缩

本节 §5.4、P2 表格与 11.4 中关于「用户提示 `UserRow` 3 行折叠 / `PromptColumns=48` / `promptPreview` / `promptFold` 按钮」的记载已被后续决定取代：
对标 ChatACP `UserRow` 后，用户消息改为完整 Markdown 渲染、不折叠，短消息气泡按内容收缩（`MarkdownView.ShrinkToContent`）。
`PromptColumns` / `HeadVisual` / `TrimToWidth` / `VisualLineCount` 及相关样式与测试已删除。详见 `2026-12-21-user-bubble-shrink-no-fold.md`。

