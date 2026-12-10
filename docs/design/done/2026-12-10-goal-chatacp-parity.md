# 2026-12-10 Goal 开关与 Goal 浮层对齐 ChatACP

> 状态：已实现并取证（Mock 全量探针）。需求来自用户截图反馈：
> 1) Goal 开关看不出开 / 关，也不确定点击是否生效；2) Goal/Plan 浮层里始终看不到 goal；
> 3) 鼠标悬停的按钮说明（工具提示）几乎读不出字。用户口径：开始实现、不运行测试，
> 且不得关闭正在运行的 `desktop/run-aot.ps1 -Live` 实例。
> 已按用户后续要求「往 ChatACP 对标，例如气泡框变紫」落地，未采用「Goal 键常显」方案。

## 1. 根因

| # | 现象 | 根因（本轮读码 + 探针证据） |
|---|---|---|
| 1 | Goal 开关状态不可见 | `Button.msgGoal` 常驻 `Opacity=0`，只有气泡 hover 时到 0.55；四态仅靠 20×20 图标的色相区分；人类可读的状态只存在于同样不可读的工具提示里。ChatACP 的做法是给整条用户气泡加 `.is-goal`（紫底 22% / 紫边 46%），取消态转灰，键本身在设上目标后常亮。 |
| 2 | 浮层永远不显示 goal | `ChatGoalPanel` 只渲染 `PlanEntries`；胶囊与浮层的 `GoalText` 被定义为 `PlanEntries[0].Content`（计划首条冒充 goal），`HasPlan` 也只算计划条目与编排卡。用户气泡上设的复核目标虽然写进了 `ReviewLoop`，面板从头到尾没有读过它。 |
| 3 | 工具提示不可读 | Semi 12.1.0.2 的 ToolTip 默认 `ToolTipBackground = SemiColorTertiaryActive`（本仓把 `SemiColorTertiary` 映射为 `Muted`，Active 档再混白 28%，得到浅灰底），`CoaxControls.axaml` 的全局 `TextBlock` 又把弹层文字刷成 `CoaxFg`：浅底浅字，几乎同亮度。全仓没有任何 `ToolTip` 样式或 `ToolTip*` 资源覆盖。 |

同类问题排查：全仓只有 ToolTip 消费 `SemiColorTertiaryActive`（`git grep SemiColorTertiary`
仅命中 `CoaxPalette.Apply` 的映射），其他弹层（ComboBox popup / Flyout / ContextMenu）
走已映射的 `SemiColorBackground*` + `SemiColorText*`，未发现第二处同类浅底浅字。

## 2. 落地

| 位置 | 改动 |
|---|---|
| `Services/CoaxPalette.cs` | 新增 `CoaxGoalBubbleBg/Border`（purple 22% / 46%）、`CoaxGoalBubbleCancelledBg/Border`（fg 7% / 24%）、`CoaxGoalState*Bg`、`CoaxGoalBox*`、`CoaxToolTipBg/Border`；同时覆盖 Semi 的 `ToolTipBackground/Foreground/BorderBrush` 资源。 |
| `Themes/CoaxControls.axaml` | 新增 `Style Selector="ToolTip"`（主题浮层底 + `CoaxFg` + radius 6 / padding 10,6 / max 320）；新增 `Border.bubble.user.is-goal` / `.is-goal-cancelled` 与标签、圆点的同态样式；新增 `Button.goalRow`、`Border.goalState`、`TextBlock.goalHead/goalStateText/goalRowText/goalEmpty`、`Border.goalBox` 四态。 |
| `App.axaml` | 用户气泡根 `Border` 绑定 `Classes.is-goal` / `Classes.is-goal-cancelled`；标签圆点加 `userMark` 类并同态绑定。 |
| `ViewModels/WorkspaceState.cs` | 新增 `ReviewLoopSnapshot`：工作区自己的回路快照，切工作区直接读它恢复投影，不按需建服务。 |
| `ViewModels/MainWindowViewModel.cs` | Goal 派生属性改读真实目标：`ReviewGoal / HasGoal / GoalText / GoalStatus / GoalState* / GoalStateLabel / ShowGoalOrigin / GoalPanelTitle / GoalPanelHint / GoalTip`；`HasPlan` 计入目标；`ToggleDisplayedGoalCommand` 与气泡 Goal 键共用 `ReviewLoop.SetGoal` 四态矩阵；`ProjectReviewGoal` 保存快照并对当前工作区发通知。 |
| `ViewModels/Rows.cs` + `Services/ReviewGoal.cs` | 状态文案收进 `ReviewGoalText`（`StateLabel / Tip / PausedHint`），气泡键与浮层共用一套。 |
| `Views/MainWindow.axaml` | 胶囊在 Goal 存在时换 Target 图标并显示真实目标；浮层标题后新增 Goal 分区（Target + `GOAL` + 来源徽标 + 状态丸 + 可点目标行 + 提示行），计划列表在其下；会话流在有 Goal/Plan 时让出 40px 顶部留白，避免胶囊压住第一条气泡。 |
| `Views/MainWindow.GoalProbe.cs` | 探针回读气泡 class / 填充与描边、浮层尺寸与目标行、胶囊可见性、工具提示配色对比度；新增 `70-goal-panel` 截图。 |

## 3. 取证（Mock，`artifacts/probe/last`）

- 构建：`pwsh -File build.ps1 -Dev -Fast` 0 Warning / 0 Error（27.9 s）；
  `probe.ps1 shot goal -Full` 每次先在影子目录重建，0/0。
- 探针四态（`70-goal.probe.txt`）：

| 阶段 | 气泡 classes | 填充 | 描边 | Goal 键 | 浮层 |
|---|---|---|---|---|---|
| none | `bubble,user` | `#ff292e36` | `#ff426754` | opacity 0.00 | 当前 Plan / TODO |
| active | `bubble,user,is-goal` | `#38b180d7`（α 56 ≈ 22%） | `#75b180d7`（α 117 ≈ 46%） | opacity 1.00 | 当前 Goal / Plan · 进行中 |
| paused | 同上 | 同上 | 同上 | 1.00 | 已暂停 |
| done | 同上 | 同上 | 同上 | 1.00 | 已完成 |
| cancelled | `bubble,user,is-goal,is-goal-cancelled` | `#12cccccc`（α 18 ≈ 7%） | `#3dcccccc`（α 61 ≈ 24%） | 1.00 | 已取消 |

- 浮层：`open=True visible=True size=299x201 goalRow=277x23 text='列出当前目录文件' state='进行中' pillVisible=True`。
- 工具提示：`bg=#FF21252B fg=#FFCCCCCC contrast=9.59:1`（修复前为 Semi 浅灰底 + `CoaxFg`）。
- 标签与圆点（`70-goal.probe.txt` 的 `labelFg` / `dot`，及样式转储）：
  none `#FFCCCCCC` / `#FFCCCCCC`；active / paused / done `#FFB68ED5`；cancelled `#FFABB2BF`。
  样式转储 `Ellipse.userMark.is-goal fill=#FFB68ED5`、`...is-goal-cancelled fill=#FFABB2BF`、
  `TextBlock.bubbleLabel fg=` 同值。
- 顶部留白：气泡纵坐标 `y=93 → 133`，`70-goal-active.png` 中胶囊与气泡不再重叠。
- 气泡内部像素采样（同一坐标 `(615,145)`）：none `#292E36`、active `#413A51`（紫调）、
  cancelled `#2E3238`（灰调），与样式计算的 22% / 7% 叠加结果一致。
- 截图：`70-goal-{none,active,panel,paused,done,cancelled}.png`（32–34 张 PNG / 轮，`err.txt` 0 字节）。

## 4. 未做与边界

- 工具提示的悬浮态没有目视确认：`ToolTip.SetIsOpen` 打开的弹层是独立 PopupRoot，
  `--shot` 的整窗截图与布局树都抓不到（探针里尝试后树中无 `ToolTip` 节点）。
  目前只声明「样式已编译进产物」+ 资源对比度 9.59:1；真实悬浮目视待一次 `-Live`。
- 浮层展开时会盖住位于右上角的那条用户气泡（与 ChatACP popover 同形），
  目标是浮层里可见的，不依赖被盖住的气泡。
- 未跑单测与 `Coax.Spike`（用户口径：不运行测试）；未动运行中的
  `desktop/run-aot.ps1 -Live`（探针走 `artifacts/probe/bin` 影子产物）。

## 5. 复核整改（round-01，2026-12-10）

首轮实现后的独立审查（`review-loop` 本地模式，13 个文件）指出 2 个 bug、2 个建议、3 个小问题，
本轮逐条处理：

| 审查项 | 结论 | 整改 |
|---|---|---|
| 气泡标签「你」四态都不变色（bug） | 成立。`Border.bubble.user TextBlock.bubbleLabel`（常规前景）声明在目标态样式之后，同优先级后写者生效；转储里 `fg` 恒为 `#FFCCCCCC`。 | 目标态两条标签样式移到常规前景之后；探针新增 `labelFg` 回读。 |
| 标签圆点不变色（bug） | 成立。圆点上的本地 `Fill="{DynamicResource CoaxUserLabel}"` 是 `LocalValue` 优先级，压过 `Ellipse.userMark.is-goal` 样式。 | 删掉本地 `Fill`，新增 `Ellipse.userMark` 默认样式，再由 `.is-goal` / `.is-goal-cancelled` 覆盖；`userMark` 加入样式转储白名单，探针新增 `dot` 回读。 |
| `ClearOrchestratorGoal` 清空计划后不再发通知（建议） | 成立。`PlanEntries` 同一实例时 `OnPlanEntriesChanged` 不触发，`HasPlanEntries` / `GoalPanelTitle` 停在旧值。 | 清空后显式 `NotifyGoalChanged()`；`NotifyOrchestratorPanel` 补发 `GoalPanelTitle`。 |
| 40px 留白随 `HasPlan` 中途翻转，浏览中的可见行整体位移（建议） | 成立，路径不经过既有行锚定。 | 翻转时按差值走 `TranscriptAutoScroll.CompensateContentShift`（只在浏览态生效），并跳过同帧换会话的滚动恢复路径。本轮未做中途翻转的运行时实测。 |
| 工具提示注释 radius 6 与实际 `CoaxRadiusSm=8` 不符（小问题） | 成立。 | 注释改为「内边距 10,6 / 最大宽 320 对齐 Semi，圆角取本仓 `CoaxRadiusSm`」。 |
| `BACKLOG.md`「已编译器样式」不成词（小问题） | 成立。 | 改为「样式已编译进产物」。 |
| 探针诊断代码是否随改动提交（小问题） | 待用户决定。 | 本轮不提交；代码均在 `COAX_PROBE_GOAL=1` 路径，产品路径无新增开关或噪声日志。 |

整改后构建 0/0，`probe.ps1 shot goal -Full` 0/0（74.1 s），标签与圆点四态读数见 §3。
