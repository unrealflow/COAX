# 样式按区作用域化的视觉回归与修复（2026-12-18）

承接 `done/2026-12-17-style-frame-attribution-todo.md` 的作用域化改造（提交 `5941148`）。
用户反馈两处「和原来不一样」：Context 用量面板变纯文字、工具行尾部完成图标变黑白。
本文记录根因、同源问题清单与修复后的取证。

## 1. 现象

| 现象 | 位置 |
|---|---|
| 输入栏 Context 用量 hover 面板只剩文字：无卡片底色 / 边 / 圆角 / 行距，标题与键值同色 | `Views/MainWindow.axaml` 的 `ContextUsagePopover`（窗口级 `Canvas` 内） |
| 工具行尾部 completed 图标为中性灰，不再是绿色对勾 | `App.axaml` 工具行模板（会话流 / 右栏 / Agent 运行页共用） |

## 2. 根因

### 2.1 样式搬到了实例不在的作用域

`Border.contextPopover` 与 `TextBlock.contextTitle / contextBlock / contextSep / Grid.contextRow /
TextBlock.contextKey / contextValue(.strong)` 在作用域化时被拆进 `Scoped.Details.axaml`；
但弹层实例挂在窗口根部的 `Canvas#ContextPanelLayer`，不是 `DetailsFrame` 的子树，
`StyleInclude` 按容器生效，所以这些规则永不命中。只有 `Border.contextPopover.shown`
留在应用级 `CoaxControls.axaml`，于是「能显示、但没有任何外观」。

### 2.2 变体样式被基样式覆盖（级联顺序）

Avalonia 的普通样式 setter 统一走 `BindingPriority.Style`。`ValueStore` 从帧列表末尾
向前取值，而同优先级新帧插在已有帧之后（`BinarySearchFrame`：`order <= 0` 时插到后面），
即**后附加的样式胜出**，不存在 CSS 式特异性加权。

作用域化把 `ctl|CoaxIcon.status.ok` / `.err` 提到各 `Scoped.*.axaml` 顶部，
而基样式 `ctl|CoaxIcon.status`（`Foreground=CoaxMuted`）仍在文件中部 → 基样式覆盖变体，
图标变灰。同源问题不止这两条：拆分没有保留重构前（`0d0e5d4`）的全局级联顺序，
按重构前首次出现序号统计的逆序对为
`Scoped.Chat` 14,315、`Scoped.Details` 30,108、`Scoped.AgentRun` 3,875、`Scoped.Sidebar` 40、
`Scoped.Todo` 64；应用级 `CoaxControls` 535、`MainWindowStyles` 13。

由此还产生了另一类覆盖：状态变体留在应用级、基样式下沉到作用域文件，而容器级样式
永远晚于应用级样式附加。受影响的选择器（全部按「变体输给基样式」确认）：

- `Button.sessionTab.active`（含 `:pointerover`、`TextBlock.sessionTabLabel`）
- `Button.panePick.create`（含 `ctl|CoaxIcon`、`:pointerover`）
- `Button.paneTab.active`（含 `ctl|CoaxIcon`、`TextBlock`、`:pointerover`）
- `Button.chatTab.active`、`Border.detailsTabItem.active`、`Button.detailsTab.active`
- `Border.editorTab.active`、`Button.ftRow.selected`、`Border.termRow.match.selected`
- `Button.railWorker.selected`、`Button.railBtn.active`（含 `:pointerover`、`ctl|CoaxIcon`）
- `Border.goalBox.active`、`Button.msgGoal.active`

### 2.3 窗口级元素使用了作用域内的类

`Border#LayoutHint` 的 `TextBlock` 用 `Classes="statusText"`，该类只定义在三个 Scoped 文件里，
窗口级实例拿不到 12px / SemiBold / 14.4 行高。

## 3. 修复

- `Border.contextPopover` 与全部 `context*` 内容样式搬回应用级 `CoaxControls.axaml`
  （基态在前，`.shown` 在后），并在 `Scoped.Details.axaml` 删除重复项。
- 以 `0d0e5d4` 的选择器顺序为基准，对 `CoaxControls`、`MainWindowStyles`、
  `Scoped.{Chat,Details,Sidebar,AgentRun,Todo,Automation}` 的顶层样式块做稳定重排：
  注释与空行随所属样式块一起移动；同选择器的多次出现按出现次序排。
  重排后逆序对全部为 0。
- 应用级的状态变体下沉到拥有对应基样式的作用域文件，紧随基样式（含 `:pointerover` 之后）。
- `LayoutHintText` 改用专用类 `layoutHintText`，样式落在窗口级 `MainWindowStyles.axaml`。

未改动：`CoaxControls` 中重构前就存在的同文件逆序对（`optionBtn.primary:pointerover`、
`rowBtn.navRow`、`miniBtn.keep/undo/create:pointerover` 等）在 `0d0e5d4` 已是同样顺序，
属于历史遗留，本次保持原样。

## 4. 验证

| 项 | 结果 |
|---|---|
| `build.ps1 -Dev -Fast` | 0 warning / 0 error，28.4 s |
| `Coax.Desktop.Tests` | 691 / 691（36 s） |
| `probe.ps1 shot context-panel -Full` | 8 / 8；`59-context-panel.png` 显示卡片底色 / 边 / 圆角与右对齐键值 |
| `probe.ps1 shot fold -Full` | 36 / 36；`73-tool-expanded.png` 放大采样为绿色对勾 |
| `probe.ps1 shot panes` | `80-panes-split.png` 显示 Tick 2–11 全部绿色对勾；场景在终端步骤长时间不结束，24 min 后手工终止 |
| 级联顺序审计 | 8 个文件的逆序对 = 0；同文件变体早于基样式、跨文件变体被基样式覆盖两类检查仅剩上述历史遗留 |

未验证：`.status.err`（红色叉）没有 mock 场景产出失败工具行，按同一级联机制推断，
未做像素采样；未与重构前构建做整屏 A/B；未跑全量探针场景。

## 5. 内存影响（同机同日 A/B）

同一整档重放配方（`01a2787a`，1,600 行 / 6,719,913 字符，`--mem-replay-all -GapMs 1 -Minutes 10`，
260 s，IL + 软件光栅）：

| 构建 | `privMax` | `privPeak` | `heap`（最大值） | 末值 `priv` |
|---|---:|---:|---:|---:|
| 修复前 `35354ff`（临时工作树构建） | 272 @up=100 | 277 | 99 | 257 |
| 修复后 `9e2e986` | 260 @up=87 | 274 | 101 | 259 |

差值（修复后 − 修复前）：`privMax` −12、`privPeak` −3、`heap` +2 MB，落在该配方 20–30 MB 的
GC 节奏波动内，结论为无可测回归。原因：重排不改样式数量；状态变体从应用级下沉到作用域文件，
不增加实际命中数；回迁的 8 条 Context 弹层样式只在面板元素拥有对应类时建帧（补丁的
`DeferClassOnlyStyles`），增量是十来个小对象的样式帧。
