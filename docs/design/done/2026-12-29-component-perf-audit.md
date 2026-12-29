# 组件级性能复核与浮层退场（2026-12-29）

## 0. 契约

- 目标：按组件逐个复核「可优化但没优化」的热点，落地不改变视觉呈现的改动；补上 BACKLOG §14 里可落地的浮层退场动效。
- 非目标：减少任何既有动效；改动虚拟化行的实体化策略（回收复用无法区分「新到达」，见 §5）。
- 验收证据：`build.ps1 -Dev -Fast`（0 warning / 0 error）、按命名空间跑的单测、`probe.ps1 shot ui-surface -Full` 的 30 项断言。
- 允许放宽：探针里的历史中文字面量随 12-25 英文化同步（§6）。

## 1. Files · 文件内容查看（`FileViewerViewModel`）

代码读取、后台分词、行虚拟化、图片按视口解码原本已就绪；本轮改查找路径：

| 项 | 改前 | 改后 |
|---|---|---|
| 查找输入 | 每个键在 UI 线程全量遍历 `Lines` 并逐行赋值 `IsMatch` | 140 ms 防抖（`System.Threading.Timer` + `_ui.Post`）；清空立即刷新 |
| `FindNext` | 每次调用重建 `List<int>` 并重扫全表 | 复用 `RefreshFind` 留下的 `_findHits`，O(1) |
| 旧命中复位 | 全表逐行赋值 | 只复位上一轮命中下标；行集合被换掉（切页签/重载）时整表复位 |
| 防抖未落定时按 Next/Enter | 读到上一轮结果 | `_findQuery != FindText` 时同步扫一次再跳转 |

行集合替换本来就是一次属性通知；`ViewerLine.IsMatch` 走 `ObservableProperty` 的等值判断，赋值不变不会发通知。

## 2. Files · 文件树（`FileTreeViewModel`）

- 展开/折叠/筛选/定位的整表重排由「`Rows.Clear()` + 逐行 `Add`」改成 `FileTreeRows.ReplaceAll`：一次 `Reset`；同引用同顺序时完全跳过。
- `ApplyFilter` 的 300 条命中同样一次落表。
- 展开仍是懒加载 + 后台枚举，未改动。

## 3. 源代码管理（`SourceControlViewModel`）

`Changes` / `FlatItems` / `TreeRows` 换成通用 `BulkObservableCollection<T>`：刷新、排序、分组重建各发一次 `Reset`，替代最多数千次逐行 `Add`。git 调用原本就在 `Task.Run`，未动。

## 4. 会话历史过滤（`MainWindowViewModel.History.ApplySessionFilter`）

过滤在每次按键上跑：`SessionList` 改为 `BulkObservableCollection<SessionListItem>`，一次 `ReplaceAll`。分批读取的增量追加路径（`AppendHistoryRow`）保持逐行追加。

## 5. 浮层 / 模态退场（BACKLOG §14 第 1 项）

- 新增 `Services/OverlayExit.cs` 附加行为：`IsOpen` 置真 → 显示 + 加 `shown`；置假 → 撤 `shown`（200 ms 过渡真正开始播放）、关闭命中、200 ms 后隐藏；期间重开会取消隐藏；`MotionPolicy` 关闭时立即隐藏。
- `Border.scrim` 加 200 ms Opacity 过渡（与卡片同档），由同一行为推 `shown`；遮罩不再与卡片同拍硬切。
- 接入 9 处：全局遮罩、命令面板、快捷键、设置、agent 配置、Diff（外层 Grid）、工具输出、回合快照、历史 / Super 历史、Leader 会话面板。

## 6. 探针同步（12-25 英文化遗留）

`ui-surface` 场景仍按中文文案寻址与断言，12-25 英文化后该场景一直红：

- 菜单目标 `复制路径` → `Copy Path`、`删除到回收站` → `Move to Recycle Bin`；失败 toast 前缀改 `Failed to copy path`。
- 设置卡：过滤框 placeholder、`Auto-approve`、`Approval mode`、`Computer use`、`No matching settings`。
- 快捷键分组标题、命令面板查询 `new session`、删除确认里的 `cannot be undone`、左栏空态 `No matching workspace or session`。

同时修了一个真实缺陷：`UiActionContract.DangerousWords` 只有中文/部分英文，英文化后的 `Move to Recycle Bin` 不含任何危险词，自动化点击不再要求 `CONFIRM_REQUIRED`。补 `recycle` / `trash` 与契约用例。

## 7. 验证

- `build.ps1 -Dev -Fast`：0 warning / 0 error。
- 单测：`FileViewerActionsTests` / `FileTreeRowsTests` / `FileTreeGitDecorationTests` / `PaneFreezeTests` / `SourceControlF1Tests` / `SourceControlSectionsTests` / `SessionBatchedLoadTests` / `SessionApplyRoutingTests` / `SessionRoutingTests` 共 53 项；`UiContractTests` 12 项。
- 探针：`probe.ps1 shot ui-surface -Full`（`artifacts/probe/overlay-exit4`）30/30 断言通过、exit 0、124.8 s；覆盖设置卡开合 / 过滤 / 诊断折叠、快捷键浮层、文件树右键菜单与复制路径、危险动作确认、删除确认条。
- 退场淡出是 200 ms 过渡，静态截图无法定帧；本轮只证明开合后的可见性、焦点归还与内容断言，未逐帧目视退场曲线。

## 8. 首轮遗留项（已在第三轮收口，见 §13）

- 文件查看器页签右键的复制族：已改走宿主的带重试 / 失败提示路径（§13）。
- 工具输出浮层全文排版：已改 16K 字符分块 + 虚拟化；全文仍可由标题栏 Copy 复制（§13）。
- `Scoped.Sidebar.axaml` 的 9.5 / 10 / 10.5px 字号 Setter：已换 `CoaxFsBadge` 令牌，`X11` 转绿（§13）。

## 9. 平滑滚动铺开（第二轮）

- 新增 `Controls/SmoothWheel.cs`：普通 `ScrollViewer` 的分格滚轮插值，与会话流同口径
  （48 px/格、55 ms 时间常数、16 ms Render 帧、单帧 dt ≤100 ms）；精度滚动 / 修饰键 /
  内层可滚动内容 / 关动效全部旁路。常量改为 `internal` 复用，`MarkdownView` 新增
  `ConsumesWheelAt`，指针落在会自滚的 JSON / 代码块上时让给块内滚动。
- 接入：文件查看器（代码区 / Markdown / 图片）、文件树、设置、快捷键、命令面板、
  agent 配置、Diff 文件列与正文、工具输出、回合快照、历史 / Super 历史、Leader 会话、
  消息轨迹、工作区与工作流列表、workflow 日志、Todo / Automation / Mail / 通知渠道、
  SCM 变更列 / 树 / 提交图、Agent 运行页。终端与已有会话流保持原样（延迟敏感 / 已平滑）。
- 取证：`ui-surface` 的 `viewer-wheel` 断言，一次滚轮读数
  `0 → 12.1 → 27.8 → 36.6 → 41.7 → 44.4 → 46.0 → 46.5 → 47.3 → 48.0`（8 个中间帧，ok）。

## 10. 逐键扫描与列表批量（第二轮）

- 文件树过滤加 140 ms 防抖（每次按键会枚举最多 60 000 文件）；跨工作区搜索加 200 ms 防抖。
- 整表替换：命令面板命中、快速打开结果、Automation 任务列表、Mail（账户 / 规则 / 队列 / 日志）、
  通知渠道、SCM 仓库列表与提交图、Automation 面板的 cron / 任务、跨工作区命中。
- 会话流追加沿用逐项 Add（增量语义正确），未改。

## 11. 追加行入场（BACKLOG §14 第 2 项）

- `TranscriptRow.IsEntering` 标记 + 10 个会话行模板根挂 `.rowEnter`；`SessionStreamViewModel`
  只在贴底跟随、动效开启时给本批最多 4 行打标，180 ms 后统一清除；滚动复用容器不会再重播。
- Avalonia 12 的 `RenderTransform` 没有 KeyFrame 动画器（见 `overlayCard` 注释），只做
  160 ms 透明度渐入，没有 8 px 上移。`.noMotion .rowEnter` 直接落 `Opacity=1`。

## 12. 第二轮验证

- `build.ps1 -Dev -Fast`：0 warning / 0 error。
- 单测：`SessionStream` / `QuickOpen` / `Automation` / `Mail` / `SourceControl` / `FileTree` /
  `FileViewer` / `UiContract` / `PaneFreeze` / `B4bDesignTokenTests` 共 183 项，182 通过；
  唯一红是 `Scoped.Sidebar.axaml` 的 9.5px 字号守卫，该值在 HEAD 上就存在，与本轮改动无关。
- 探针：`ui-surface` 31/31、exit 0（`artifacts/probe/ui-smooth2`）；`fold` 见提交说明。

## 13. 第三轮：文档与全界面复查（同日）

### 13.1 平滑滚轮补完

首轮接入 32 处后仍缺 13 处垂直滚动面，本轮全部补上：左栏工作区树、自动化任务列、Goal 浮层、
composer 变更列、@ 提及与斜杠命令浮层、检查器通道列、工作台 rail、workflow 列表、主题菜单、
跨工作区命中、压缩摘要卡、elicitation 卡、VPN 两处（`VpnPanel.axaml` 补 `xmlns:ctl`）。
水平页签条（只有横向滚动）与终端回滚维持原生：终端延迟敏感，按既定口径不接管。

`MarkdownView` 内层滚动此前是另一处缺口：JSON 块纵向、代码块横向每格直接跳 48 px。现按会话流同口径
插值（48 px/格、55 ms 时间常数、16 ms Render 帧、单帧 dt ≤100 ms）；精度滚动 / 修饰键 / 关动效
直接落位。指针按下、布局缓存重建（`ResetLayoutCache`）或离树都会停表。

### 13.2 大文本浮层虚拟化

工具输出全文（上限 8 M 字符）与回合快照 diff 原先是「单个 `SelectableTextBlock`」：首次打开付一次
整段 `TextLayout`。现改为 `ViewModels/TextChunk.cs` 的 16K 字符行对齐分块 + `VirtualizingStackPanel`，
只为可见块排版；完整正文仍留在 `ToolOutputText` / `TurnHistoryDiff` 上，标题栏 Copy 与探针读数口径不变。
取舍：跨块连续选中不再可用（整段复制走 Copy）。

### 13.3 复制族统一

文件查看器页签右键的「复制路径 / 相对路径 / 文件名 / 正文」原先是静默 fire-and-forget
`_clipboard.SetTextAsync`；现经 `FileViewerViewModel.ClipboardTextRequested` 交给宿主
`CopyTextFeedbackAsync`（按拍重试、失败 toast、动作记录），与文件树同一条路径。文件树的失败前缀
仍是 `Failed to copy path`，`ui-surface` 的失败提示断言不受影响。

### 13.4 热路径

- 会话流横幅：`GrokTranscriptLog.LinesBefore` 在索引尚未覆盖游标时按注释契约直接返回下界，
  不再在 UI 线程 `File.OpenHandle` + `RandomAccess.Read` 补算（五维审计 C1 的同步读盘）。
  `exact` 分支仍按锚点后 ≤64 行读取，保持精确计数。实时尾部游标落在扫描位置之后时，横幅计数在
  索引追上之前取下界（可能略少于实际），索引就绪后自动补正；`HasEarlier` 仍由 `HasTranscriptEarlier` 兜底。
- 终端搜索：空查询 / 正则错误时所有行共用同一份空命中表，5000 行回滚下每次按键少 5000 次空 List 分配。
- 文件树过滤防抖：上一轮的 `UiRun.Once`（`DispatcherTimer`）在没有 UI 循环的宿主（单测）里不会触发，
  `FileTreeGitDecorationTests` 会等到超时；现改为 `IUiDispatcher` + `System.Threading.Timer`
  （与 `FileViewerViewModel` 的查找防抖同口径），测试侧注入 `SynchronousUiDispatcher`。
- 字号守卫：`Scoped.Sidebar.axaml` 的 `brandSubtitle`（9.5）/ `sideSectionTitle`（10.5）/
  `sideFooterText`（10）换成 `CoaxFsBadge`（默认 10 px，随字号缩放），`B4bDesignTokenTests.X11` 转绿。

### 13.5 验证

- `build.ps1 -Dev -Fast`：0 warning / 0 error。
- 单测（`B4bDesignTokenTests` / `TranscriptRevealTests` / `SessionStream*` / `FileViewer*` /
  `UiContractTests` / `Terminal*` / `FileTree*` / `PaneFreeze*` / `QuickOpen*` / `SourceControl*` /
  `Automation*` / `Mail*` / `TranscriptAutoScroll*`）：298/298。
- `probe.ps1 shot ui-surface -Full`：31/31、exit 0（`artifacts/probe/r3-ui-surface`，126.7 s）。
- `probe.ps1 shot fold -Full`：36/37、exit 1（`artifacts/probe/r4-fold`，234.7 s）；唯一红项
  `thought.end.chase round=1`（`reclaimed=False`）与 12-24 / 12-28 / 12-29 记录一致，属既有偶发。
  同日第一次 fold 跑（`r3-fold`）红的是同段的 `thought.end.reserve`，复跑即通过，佐证该段时序抖动。
  工具输出浮层读数：`output.overlay chars=92999 textChars=16368`，`output.copy match=True`。
