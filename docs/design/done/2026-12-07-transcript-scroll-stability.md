# 2026-12-07 会话流滚动稳定（折叠点击 / 滚轮 / 拖动不跳）

> 状态：已完成（2026-12-08，mock 真实宿主探针全绿；`-Live` 待用户验收）。
> 落地：局部重整、锚点可信几何、逐行高度缓存面板（`TranscriptVirtualizingPanel`）；见 §8。
> 本文记录用户反馈、取证读数、根因与修复落点。
> 用户原话（2026-12-07）：点击折叠、展开、鼠标滚动、上下拖动时仍有非常严重的体验问题，经常不知道跳转到哪去了。
> 关联：`done/2026-12-07-fold-collapse-chronological-order.md`（折叠行序）；`done/2026-12-07-transcript-scroll-anchor.md`（焦点滚动与三态基线）。
> 范围：`desktop/Coax.Desktop` 会话流 `DisplayRows` 归一、`MainWindow` 布局锚点、`TranscriptAutoScroll`、`TranscriptScroll` 虚拟化参数。不改历史窗口裁剪口径。

## 1. 用户可见现象

| 操作 | 现象 |
|---|---|
| 点击折叠 / 展开（组头、工具行、思考行） | 视口换到别处；有时停在离点击位置几千像素的位置，再点一次也回不来 |
| 鼠标滚轮 | 向上滚一段后内容回弹或突然前跳；流式输出期间更明显 |
| 上下拖动滚动条 | 拖到中途内容整体跳走；松手后位置与拖动意图不符 |

## 2. 本轮取证（真实宿主，`run.ps1 -Shot` + `COAX_PROBE_FOLD=1`）

产物：`.vscode/workers/fold-shot-mine-2124/70-fold.probe.txt`。mock 会话 50 行、截断组 2 个、末段含一条 3195 px 的终端输出行。

| 读数 | 值 | 说明 |
|---|---|---|
| `truncation.singleclick` | `offset=375→186 extent=2151→1537 rowTopΔ=0.0` | 单击表头本身锚得住；extent 一次掉 614 px |
| `talltool.extent` | `before=76289 after=44401 released=True` | 收起一条高工具行后，估计内容高度掉 31888 px |
| `layout 76b-after-tall-collapse` | `extent=44401 offset=1125 viewport=625 rows=6` | 收起前偏移 3750，收起后变成 1125：一次 2625 px 的视口位移（该探针未走锚点） |
| `wheel.up` | `offset=900→750 extent=30878→77832 witnessTop=-501→-351 witnessΔ=150` | 滚轮只走 150 px，同一拍 extent 估计变化 47000 px |
| `card.follow` | `offset=77207→69109 extent=77832→69734 mode=Following` | 内容收缩把跟随态偏移直接拽走 8098 px |
| `anchor.browse` / `anchor.following` | `<no-foldable-row-in-view>` / `onScreen=False` | 既有锚点探针没有覆盖“点击后立刻滚动”的路径 |

## 2b. 本轮落地与验证（2026-12-07 21:45，`coax-scrollfix-214331`）

已改：`TranscriptAutoScroll` 新增 `ScrollIntent`（滚轮 / 导航键 / 指针拖动超过 4 px），向下拖动恢复 following 只在松手时判定；
`MainWindow` 订阅该事件即 `EndTranscriptAnchor()`；`AnchorTick` 改为「被点行精确几何优先、目标超出当前 extent 时等恢复、
行未实现时等到第 12 拍再兜底」，不再把瞬时 extent 的夹取值当稳定。

| 读数 | 值 | 判定 |
|---|---|---|
| `anchor.click.wheel` | `anchorDuring=True anchorAfter=False offset=375→375→225 wheelMoved=150` | 点击后 120 ms 锚点在跑；滚轮 150 px 全部生效，锚点被结束，没有写回 |
| `anchor.click.drag` | `anchorDuring=True anchorAfterDrag=False offset=15000→15293→15293 kept=True` | 拖动超过阈值即结束锚点；拖动落点 500 ms 后保持 |
| `anchor.normalize.churn` | `events=4 added=2 removed=2 reset=0 rows=80` | 截断组点击的增删量已很小；工具行 / 跨组场景仍需按 §6.4 复核 |
| `wheel.up` | `witnessΔ=150`（3 格） | 滚轮位移与输入像素一致 |
| `wheel.down` | `followJump=0.0` | 浏览态下流式追加不拽底 |
| `truncation.singleclick` | `offset=375→181 rowTopΔ=0.0` | 被点组上方的行收缩后，锚点按行顶补偿，点击位置留在原位 |

另：`EndTranscriptAnchor` 在锚点确实移动过视口（`_anchorShifted`）时调用 `TranscriptAutoScroll.DetachFollow`，
把 Following 松成 Browsing；否则流式会话里点开一行后，下一片 token 会按 following 把视口拽回底部。
该路径已编译，`anchor.following` 探针补上目标后需要读数确认。

仍未收口：§3.3 的整窗截断重扫（`NormalizeDisplayRuns()` 仍 `fullScan:true`）、§3.4 的拖动期 extent 漂移、探针 `anchor.browse` / `anchor.following` 取不到目标行。

## 3. 根因

### 3.1 布局锚点会与用户滚动对打（点击后 1.4 s 内）

`MainWindow.axaml.cs:11964 BeginTranscriptAnchor` 在点击折叠时启动 16 ms 锚点定时器；`AnchorTick:12007` 每拍读锚点行相对视口的顶边，`delta = now - top` 后写 `offset += delta`。
该循环没有接滚轮 / 拖动输入：用户滚轮 150 px 后，锚点行顶边同量变化，下一拍把偏移写回落点。`TranscriptAutoScroll.OnWheel:565` 只改三态，不停锚点；`_layoutHold` 只让 `OnScrollChanged:627` 提前返回。
结束条件是 `_anchorTicks >= 90 || _anchorStable >= 6`；`changed` 把 extent 漂移也算作不稳定，估计高度持续抖动时锚点会活满 90 拍（≈1.44 s）。用户“点完就滚”正好落在这个窗口内。

### 3.2 瞬时 extent 收缩把偏移夹走，恢复后不回来

`AnchorTick:12050` 在锚点行未实现（虚拟化未实例化）时退回 `_anchorOffset`，`WriteAnchoredOffset:12066` 用**当前** extent 算 `max` 并 `Math.Clamp`。
折叠让内容真实收缩时，虚拟化面板会先按已实现行给出一个很小的瞬时 extent：偏移被夹到瞬时 `max`；随后 extent 回升到真实值，但锚点可能已经按“稳定 6 拍”结束（瞬时 extent 可以稳定很多拍），偏移停在夹住的位置。
`76b-after-tall-collapse offset=1125`（点击前 3750）即该机制的读数。

### 3.3 每次折叠点击都整窗重建截断组

`MainWindow.axaml.cs:11861 ToggleRowFold` → `MainWindowViewModel.NormalizeDisplayRuns()`（`:11884`）→ `CollapseTruncation(..., fullScan: true)`。
fullScan 先 `DissolveAllTruncations`（把窗口内每个截断组删掉、成员插回）再逐段 `CollapseRun`（重新插入组头）。与本次点击无关的组也被拆建，容器（`ContentPresenter`）大量重建，虚拟化面板重新估高。`NormalizeDisplayRuns` 内部 `MergeToolEntries:4258` 同样先 `RemoveAt` 再 `Insert` 组头。
`talltool` 与 `truncation` 的 extent 跳变与这条路径一致。

### 3.4 滚动条拖动依赖估计高度

`MainWindow.axaml:530` 的 `VirtualizingStackPanel CacheLength="0"` 只实现视口内的行；extent = 已实现行平均高度 × 未实现行数。会话流的行高差异极大（收起行 ~40 px，展开工具 / 思考可到 3195 px），滚过不同区域时平均值变化，extent 在 30k–78k 之间漂移。拖动滚动条时 `offset = 拖动像素 × (extent - viewport)`，extent 中途变化就让内容在指针下跳走；滚轮同理。

## 4. 目标

1. **用户输入优先**：点击折叠后，任何滚轮 / 滚动条拖动 / 翻页键输入立即结束布局锚定，锚点不得回写用户刚滚到的位置。
2. **锚点只在可信几何上写**：锚点行未实现、或行顶边位移超过一屏时，不写偏移；锚点行重新实现后再精修，恢复期间按点击前偏移逐步回位。
3. **结束条件看真实几何**：只有“锚点行已实现且位移为 0、extent 连续多拍不变”才提前结束；未实现时保持到上限，并在上限那一拍再写一次点击前偏移。
4. **局部重整**：折叠点击只重排受影响的 run / 截断段，不动窗口里其余组；`DisplayRows` 的增删量与点击范围成正比。
5. **拖动稳定**：滚轮与拖动期间 extent 不再大幅漂移；同一次输入的内容位移与输入像素一致（±2 px），松手后不回弹。
6. **不回归**：贴底跟随、未读浮标、历史窗口、粘性提示头、`Ctrl+E` / `E` 批量折叠保持现状。

## 5. 实现落点

| 文件 | 位置 | 改动 |
|---|---|---|
| `Controls/TranscriptAutoScroll.cs` | `OnWheel:590` / `OnPointerMoved` / `OnKeyDown:650` | 新增静态事件 `ScrollIntent(ScrollViewer, IntentKind)`：滚轮与导航键在改三态前发；指针按住后移动超过 4 px 发 `PointerDrag`，单击不发。向下拖到底恢复 following 移到 `OnPointerReleased` |
| `Views/MainWindow.axaml.cs` | `StateChanged` 订阅处 `6171-6174`、退订处 `5662` / `5980` | 同址订阅 / 退订 `ScrollIntent`，回调 `EndTranscriptAnchor()`；三态切换仍由 `TranscriptAutoScroll` 自己完成 |
| `Views/MainWindow.axaml.cs` | `BeginTranscriptAnchor:11964` | 记录点击行、点击行所在顶层宿主（批行 / 截断组）与点击前偏移；`prepend` 分支不变 |
| `Views/MainWindow.axaml.cs` | `AnchorTick:12007` | 1) `|delta| > max(Viewport.Height, 200)` 视为测量噪声，不写；2) 锚点行未实现时不算 stable，保持到 90 拍并在最后一拍写 `_anchorOffset`；3) 锚点行被吞并时改用其顶层宿主行；4) `_anchorStable` 只看锚点行位移，extent 漂移只阻止提前结束 |
| `Views/MainWindow.axaml.cs` | `WriteAnchoredOffset:12066` / 新增 `TryApplyAnchorTarget` | 目标落在 `[0, max]` 内才写；被瞬时 extent 夹住时保留 `_anchorTarget` 并标记 pending，extent 恢复后补写，收尾再写一次 |
| `Controls/TranscriptAutoScroll.cs` | 新增 `DetachFollow` | 锚点移动过视口时把 Following 松成 Browsing，保留当前偏移；避免下一片流式内容拽底 |
| `ViewModels/MainWindowViewModel.cs` | `NormalizeDisplayRuns()` 公共入口 `:11884` | 新增 `NormalizeDisplayRuns(TranscriptRow changed)`：只重排受影响 run；截断段只就地重排与 `changed` 同一段（用 `TruncationRunContract` 找所在 run，边界遇到其它组即停） |
| `ViewModels/MainWindowViewModel.cs` | `CollapseTruncation:4306` | 增加 `start/end` 范围重扫重载；`fullScan` 仅保留给批量折叠（`E` / `Ctrl+E`）与历史重建 |
| `ViewModels/MainWindowViewModel.cs` | `MergeToolEntries:4258` | 组头已存在且条目集合不变时复用原宿主，不 `RemoveAt` / `Insert`；顺序变化用 `Move` |
| `Views/MainWindow.axaml` | `TranscriptList` 面板 `:530` | `CacheLength` 从 `0` 调到 `0.5` 做 A/B；若内存超预算则回退并记录 |
| `Views/MainWindow.FoldProbe.cs` | 新增阶段 | 见 §6 |

## 6. 验收（探针读数必须给出数值）

新增并跑通以下读数，全部写进 `70-fold.probe.txt`：

1. `anchor.click.wheel`：点击视口内的折叠表头，120 ms 内向上滚 3 格，500 ms 后 `offset` 必须比点击前小 ~150×3（±20），且不得回到点击前偏移；`mode=Browsing`。
2. `anchor.click.drag`：点击表头后在滚动条上按下、上拖 200 px、松手；逐拍采样 `offset`，不得出现方向反转；最终位移与拖动像素同向且 ≥100 px。
3. `anchor.collapse.tall`：展开 3195 px 行，再点表头收起；点击行上方 1 屏内的 witness 行 `rowTopΔ` 必须 ≤2 px；最终 `offset` 不等于瞬时夹取值（记录 `offsetPre/offsetTransient/offsetFinal`）。
4. `anchor.normalize.churn`：一次折叠点击的 `DisplayRows.CollectionChanged` 计数、`extent` 逐拍序列；与点击无关的截断组必须不重建（组对象引用不变）。
5. `wheel.up` / `wheel.down`：沿用现有口径，`witnessΔ` 与滚轮像素一致（±2），流式追加期间 `followJump=0.0`。
6. 回归：`card.browse`、`card.follow`、`end.tall`、`estimate.edge`、`focus.straddle` 保持既有判据；Fold / 全会话流单测全绿。

## 7. 边界

- 探针不得注入 OS 级鼠标；沿用 `ClickHeaderPointerAsync` 的指针链与 `WheelAsync`。
- 真实宿主验收用 `.\run.ps1 -Live`，探针零额度用 mock；两者结论分别记录。
- 虚拟化参数改动要记录内存读数（`coax-desktop-memory-300mb-2026-12-02.md` 口径），超预算就回退。

## 8. 落地与 A/B 取证（2026-12-08，fold-scroll-fix）

### 8.1 局部重整（§3.3 / §5）

- `CollapseTruncation(rows, start, end)` 范围重载返回实际重扫区间；`NormalizeDisplayRuns()` 用
  `DiffDisplaySnapshot` 得出的 `(lo, hi)` 调它，`fullScan: true` 只留在 `ToggleAllThinking`（E）、
  `SetAllFolds`（Shift+E）与历史重建路径。
- `MergeToolEntries` 复用已有组头：条目集合按引用一致时只 `Move` 调序，集合变化才 `SetEntries`；
  非宿主组头仍走 `RemoveAt` + `Dispose`。
- 一次工具行折叠点击（最终探针 A27，`CacheLength=0`）：

```text
anchor.normalize.churn click=True target=ToolRow@4 inDisplay=False events=2 added=1 removed=1 reset=0
  rows=50 groups=2/2/2 unrelated=2/2 affected=False dirty=4..5 span=4..6 extentSeq=3510x30
```

  `unrelated=2/2`：与点击无关的两个截断组对象引用不变；`events=2`（1 加 1 删）即宿主从批行就地换成组头，
  `dirty=4..5` 是变化区间，`span=4..6` 是扩到相邻 run 边界的实际重扫区间。

### 8.2 探针缺口

- `anchor.browse`：旧位置（talltool 之后的中段）取不到带表头容器的行；改为会话流刚落地、只有视口内行被实现时，
  按 `fromBottom:false` 实现候选并校验 `FindHeaderButton` 非空再点击。A19–A27 稳定读数：

```text
anchor.browse expand pointer=True anchors=5 seen=30/30 headSame=True offset=314→214→214
  extent=1790→1703→1703 rowTopΔ=0.0 earlyΔ=0.0
anchor.browse restore pointer=True anchors=5 seen=30/30 headSame=True offset=314→164→164
  extent=2331→1376→1376 rowTopΔ=0.0 earlyΔ=0.0
```

- `anchor.following`：目标改为从当前视口已实现的行里取（全局扫末行会落在末尾高估区），A28–A34 读数：

```text
anchor.following expand pointer=True anchors=4 seen=30/30 headSame=True offset=11003→11164→11164
  extent=12635→12693→12693 rowTopΔ=0.0 earlyΔ=0.0
anchor.following restore pointer=True anchors=3 seen=30/30 ... rowTopΔ=0.0
```

  个别轮次收尾再点（restore）时容器被回收，报 `seen=0/30`；目标与展开读数不再缺失。
- `anchor.collapse.tall`：3195 px 行插在末尾、补 6 条填充行留出滚程；表头与高度在同一次 Dispatcher
  调用里读取并就地摆到视口 35%（`PresenterTopAny` 不过滤 `IsEffectivelyVisible`，高于视口的行也能定位），
  失败时同一测量重试最多 3 次并记 `attempt=`。A33/A34 读数：

```text
anchor.collapse.tall rowHeight=3195 click=True fold=Expanded→Collapsed witness=AssistantRow
  witnessΔ=0.0 witnessSeen=30/30 offsetPre=6573 offsetTransient=6573 offsetFinal=6573 settled=False attempt=1
anchor.collapse.tall ... offsetPre=5012 offsetTransient=5012 offsetFinal=5012 ... attempt=1
```

  失败轮次（A26/A27/A29/A31）的容器在两次读之间被回收，表现为 `rowHeight=-1` 或 `witnessSeen=0/30`，
  是末尾高估区（extent 26 万–34 万）下的容器回收，属 §3.4 的 extent 漂移，尚未修。

### 8.3 拖动期 extent 漂移 A/B（`TranscriptList` `CacheLength`）

同一探针、同一读数口径，A=`0`（最终保留），B=`0.5`：

| 读数 | A（CacheLength=0） | B（CacheLength=0.5） |
|---|---|---|
| `wheel.up` extent 逐拍 | `2124x15`（A12）、`2090x15`（A19）、`2221x15`（A22） | `2414x15`（B3）、`4591x15`（B2） |
| `wheel.down` extent 逐拍 | `2017x15`、`1989x15`、`2114x15` | `2414x15`（B3）、`4591x15`（B2） |
| `anchor.normalize.churn` | `events=2 dirty=4..5 span=4..6 unrelated=2/2` | 同左（B1–B3） |
| pwsp p50 / p95 / 峰值 | 285.7–324.1 / 342.0–503.2 / 343.6–519.1 | 311.7 / 369.7–378.6 / 369.7–383.7 |
| private 峰值 | 456.0–620.0 | 456.4–485.3 |

- 逐拍序列两侧都是平的（无逐拍漂移）；差异只在首次滚动的一拍内向真实高度收敛（1.6 万→2 千）。
- 内存没有收益：B 的 p95 落在 A 的区间内，A 多轮更低；B3 还出现 `anchor.click.drag` 收尾 `mode=Following`
  与 `anchor.collapse.tall realized=False` 两处回归。按「超预算就回退」回退到 `CacheLength=0`。

### 8.4 primary 读数

最终产物与读数：`.vscode/workers/fold-scroll-a36/70-fold.probe.txt`（`CacheLength=0`，构建 0 warning / 0 error）：
`anchor.browse expand/restore rowTopΔ=0.0`、`anchor.following expand/restore rowTopΔ=0.0`、
`anchor.collapse.tall witnessΔ=0.0 witnessSeen=30/30 offsetPre=5012 offsetTransient=5012 offsetFinal=5012 attempt=1`。

最终 A27：`anchor.click.wheel wheelMoved=150 anchorAfter=False`；
`anchor.click.drag kept=True anchorAfterDrag=False offset=15000→9923`。两阶段在 A9–A27、B1–B3 全部为绿。

### 8.5 逐行高度缓存面板（2026-12-08，`coax-panel-verify-3`）

根因（§3.4 的估算侧）：Avalonia 12.1.4 的 `VirtualizingStackPanel` 用已实现行高度的**运行均值**
外推未实现区的 extent。本会话行高从 ~20 px 到 437,956 px（3195 px 的展开行已属常规），
均值被少数超高行拉爆，extent 能膨胀到 26 万–34 万 px；容器回收后均值继续沿用，拖动与折叠
期间就表现为「跳到别处」。

落地：

- 新增 `desktop/Coax.Desktop/Controls/TranscriptVirtualizingPanel.cs` 与
  `TranscriptRealizedStackElements.cs`：Avalonia 12.1.4 `VirtualizingStackPanel` 的本地 fork
  （MIT，文件头保留出处），改动三处——按行对象缓存实测高度；`DesiredSize` 与锚点/目标位置
  用缓存求和替代均值外推；测量回写并按 4096 条上限剪枝。
- `Views/MainWindow.axaml`：主会话流 `ItemsControl#TranscriptList`、主 Trajectory 页、
  `WorkerTranscriptScroll` 的 worker 流、C13 轨迹页签四处都换用新面板，`CacheLength` 保持 0；
  探针 `panels.worker-view` 回读 `TrajectoryRow/items=68/panel=TranscriptVirtualizingPanel`、
  `WorkerTranscriptScroll/TranscriptRow/panel=TranscriptVirtualizingPanel`。

读数（`C:\Users\ADMINI~1\AppData\Local\Temp\coax-panel-verify-3\70-fold.probe.txt`，
构建 0 warning / 0 error，25 张 PNG，`err.txt` 0 字节）：

```text
layout 76b-after-tall-collapse extent=8833 offset=1125 viewport=625 rows=6 roles=tool
  panel items=81 realized=4..6 startU=385 model=8801 cached=57 bounds=8801 viewport=1111..1736
wheel.up   offset=900→750 extent=3375→3375 witnessΔ=150.0 extentSeq=3375x15
wheel.down offset=900→1050 extent=3375→3306 followJump=0.0 extentSeq=3306x15
anchor.following expand pointer=True anchors=4 seen=30/30 headSame=True mode=Browsing→Browsing
  offset=47078→47078→47078 extent=48652→48548→48548 rowTopΔ=0.0 earlyΔ=0.0
anchor.following restore pointer=True anchors=3 seen=30/30 headSame=True rowTopΔ=0.0
anchor.collapse.tall rowHeight=3195 witnessΔ=0.0 witnessSeen=30/30
  offsetPre=5518 offsetTransient=5518 offsetFinal=5518 attempt=1
anchor.click.wheel click=True anchorDuring=True anchorAfter=False wheelMoved=150
anchor.click.drag click=True anchorAfterDrag=False offset=15000→15389 kept=True
anchor.normalize.churn click=True target=ToolRow@4 events=2 added=1 removed=1 reset=0
  groups=2/2/2 unrelated=2/2 affected=False dirty=4..5 span=4..6 extentSeq=6151x30
truncation.singleclick seen=30/30 rowTopΔ=0.0
focus.straddle.on    focused=True offset=1732→1740 rowTopΔ=-8.0
focus.straddle.off   focused=True offset=1732→1732 rowTopΔ=0.0
focus.straddle.click seen=30/30 rowTopΔ=0.0
focus.straddle.pointer seen=30/30 rowTopΔ=0.0
```

- 面板模型高度与内容实际高度一致（`model=8801 bounds=8801`）；上一轮 `anchor.following expand`
  的 `seen=0/30 / extent=47797→12531` 消失，改为 `seen=30/30 / extent=48652→48548`。
- 内存（同一探针、500 ms 采样、pwsp 口径）：p50 303.7 / p95 317.3 / 峰值 334.3 MB，落在
  `CacheLength` A/B 的 A 组基线（p50 285.7–324.1 / p95 342.0–503.2 / 峰值 343.6–519.1）内；
  高度缓存按已实现行计费并封顶 4096 条，没有可测增量。

未覆盖：

- `focus.straddle` 已改为先选可折叠行再实现（同轮补测）：`.on` 复现 8 px 焦点跳（`rowTopΔ=-8.0`），
  `.off` 与点击 / 指针链均为 `rowTopΔ=0.0`；`.on` 是探针主动打开
  `BringIntoViewOnFocusChange` 的对照项，生产配置保持关闭，探针取景缺口已关闭。
- 真实 `-Live` 会话待用户验收。

## 8.6 复审 round-01 整改（2026-12-08）

复审引用的行号对应旧快照，以下逐条按当前工作树复核并补读数。探针：
`C:\Users\Administrator\AppData\Local\Temp\coax-review-fix-9`（`70-fold.probe.txt`，25 张 PNG，
`err.txt` 0 字节）与 `coax-review-history-fix-4`（`82-replay-tail.probe.txt`，`err.txt` 0 字节）。

- 高行收起释放高度：`talltool.collapse fold=Expanded→Collapsed height=3195→-1
  extent=13261→10081 dropped=3180 offset=8754→8754 released=True`；起始态已是 `Expanded`，
  能形成真实的「展开 → 收起」释放证据。
- 真实滚动条 Thumb 拖动：`DragThumbAsync` 取宿主自己的 `PART_VerticalScrollBar`（祖先链归属筛选），
  按 `Max-Min` 与 Track 行程折算 Thumb 位移，逐拍回读偏移。`anchor.thumb.drag ok=True
  want=800 moved=687 monotonic=True rebound=0.0 settled=0.0`，
  `anchor.hydrating.drag` 的同一路径 `ok=True`。
- Hydrating 输入竞争：滚轮、Thumb 拖动、键盘都会 `CancelHydration` 并转 `Browsing`；
  新增「按下宿主滚动条即结束保护窗」，覆盖按下到 4 px 阈值之间的窗口。
  `anchor.hydrating.wheel ... jump=0.0 ok=True`、`anchor.hydrating.drag ... jump=0.0 ok=True`。
- 显示更早：`OnHistoryRevealed` 不再替换面板、不再 `RestoreBrowsing(...,0)`，只补建 prepend 锚点。
  回放读数 `history.realClick ... offset=0→4382 extent=714→5096 panel=cache-panel→cache-panel
  bottom=AssistantRow#61→AssistantRow#61 sameBottom=True`：翻页前只有 6 行、整表短于视口，
  翻页后底部夹取把同一段尾部留在视口里，尾行见证不变。`top` 由 `UserRow#56` 变成
  `AssistantRow#51` 是视口变高后多显示了几行更早的内容；`pageAfter` 里出现的 `top=UserRow#2`
  是探针随后主动 `RestoreBrowsing(scroll, 0)` 滚到顶截图的阶段，不是翻页落点。
  翻页后 extent 在首次测量时由 `5096` 收敛到 `4980` 并保持（`extentProbe.settled extent=4980`）。
- fork 的 `ScrollIntoView`：`scrollIntoView.open beforeRealized=False realized=True
  onScreen=True afterRealized=True pending=False ok=True`，未实现行入口与延后回收都走通。
- worker 流与轨迹面板：四处 `ItemsControl` 均回读 `TranscriptVirtualizingPanel`（见 §8.5 落地）；
  mock 场景下 `WorkerTranscriptScroll` 无行（`items=0`），面板类型已确认。
- 贴底夹取：`tool.click.collapse ... clamp=True expect=headerOnScreen(clamped-at-bottom)
  headerOnScreen=True ok=True`；阶段名与 fold 方向一致（`Expanded→Collapsed`）。
- `anchor.click.wheel`：`rowTopΔ=150.0 expectedΔ=150.0`，被点行几何见证已恢复。
- `anchor.following.batch close`：点击前先 `HeaderOnScreenAsync` 判定并 `CenterRowAsync` 取景，
  `rowTopΔ=0.0 headerOnScreen=True ok=True`。
