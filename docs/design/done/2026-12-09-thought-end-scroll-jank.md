# 2026-12-09 思考结束导致会话流回滚（贴底抖动）

> 状态：已实现，mock 真实宿主探针全绿；`-Live` 待用户验收。
> 用户原话（2026-12-09）：COAX 会话进行时，若 Chat 面板内部已填满，当思考内容出现时已有内容会向上滚，
> 而当思考结束时思考行数占用消失又会导致已有条目向下滚，所以会话进行时会频繁出现这种来回滚动。
> 范围：只改 `TranscriptAutoScroll` 的滚动几何。思考 / 工具的折叠三态与外观保持原样，不做任何折叠判定修改。

## 1. 根因

- 实时思考运行中为 `FoldMode.Preview`：表头 + 尾部 3 行预览；`CloseThought` 走
  `ThoughtRow.MarkDone(runtime.ThinkingFoldMode)` 收成 15px 单行表头。这套语义本身正确（见 §2），
  问题出在滚动几何。
- 会话流填满并停在底部（`Following`）时，行高骤减让内容高度变小，`ScrollViewer` 把 `Offset`
  夹到新的最大值，已读内容整体下移；下一片流式内容又追底上移，形成用户看到的来回滚动。
- 虚拟化面板的 `Extent` 还会在滚动时按已实现行均值重估未实现行，漂移可达数千像素；
  `ScrollIntoView` / 窗口重建也会各自改动 offset 与 extent。这些都表现为「内容高度变化 + 偏移变化」，
  不能与折叠造成的夹回混为一谈。

## 2. 为什么 Grok Build 没有这个问题（对照依据）

- Grok Build TUI 的滚动以块为锚：`[scrollback.scroll] anchor_on_fold = true`（默认值）——
  折叠时保持块表头在屏幕上的位置，不让视口跟着内容末尾重算。
- 它的思考块显示逻辑与 COAX 现状同构：运行中显示 `[scrollback.blocks.thinking] truncated_lines = 3`
  的截断预览 + `Thinking...` 表头，结束后自动折成表头行；`Ctrl+E` 展开 / 收起全部思考块，
  `e` / `Left` / `Right` 折叠选中块，`ui.show_thinking_blocks` 控制显隐。
- 因此要对齐的是「折叠时锚定视口」，不是折叠三态。这轮不改 `FoldMode`、`MarkDone`、
  `NormalizeDisplayRuns`、`DisplayKindOf` / `MergeToolEntries`，折叠逻辑也不再以 ChatACP 为对照。

## 3. 落地

| 文件 | 改动 |
|---|---|
| `Controls/TranscriptAutoScroll.cs` | 新增「收缩吸收」：偏移被夹到新底部时，把夹回量补成底部 `Padding` 留白，并把 `Offset` 还原到夹回前 |
| `Views/MainWindow.FoldProbe.cs` | 新增 `thought.end.*` 与 `follow.smooth` 两个末尾阶段（会向真实会话流插入合成行，放在既有断言之后） |

- 留白在内容恢复增长时按增长量等价回吐；切会话 / 显式跳转 / 用户滚动意图（`Rehydrate`、`Follow`、`RestoreBrowsing`、`RaiseIntent`）直接归还全部留白。
- 上限 1500px，单次吸收量取自真实夹回量，不做估算。
- 折叠三态、`MarkDone`、归一合并全部保持工作区原样；本轮早期「默认改 Preview」的尝试已整体回退。

### 3.1 第二轮修正（round-01 复核）

- **还原必须等留白真正进 `Extent`。** 改 `Padding` 后要再走布局才会抬高 `Extent`。旧实现只等一拍，第二拍拿到的还是夹回值就按「可达偏移」兑现并撤销待办；留白随后生效却没人还原，
  折叠的 −101px 就成了净位移（探针 `thought.end.after offsetΔ=-101`，夹回量与内容缩量完全相等，说明不是误判而是没还原）。
  现在按尝试次数等待（12 次，含每帧 `DispatcherPriority.Render` 兜底，浏览态没有追帧 Tick 也能兑现），撑到夹回前的底部再写 `Offset`。
- **内容变化量不能拿 `Extent − Padding` 反推。** 留白写进 `Padding` 到进 `Extent` 之间有一拍延迟：那一拍被读成「收缩」，留白生效又被读成「增长」，
  刚补的留白会被自己的增长分支当场收回。改为 `contentDelta = e.ExtentDelta.Y − 留白变化量`。
- **夹回判定里的「新底部」用真实 `MaxOffset`（含既有留白）。** 之前用「内容高度 − 视口」，已有留白时永远判不中，第二次折叠不会吸收。
- **追帧中途结束同样覆盖。** 判定条件是「偏移恰好落在新底部、且位移前在它下方」：完全贴底与追帧未收敛走同一条路径，
  夹回量取实际位移差（追帧中途可能小于内容缩量），还原到夹回前的偏移即可。
- **探针换成动画帧采样。** `TopLevel.RequestAnimationFrame` 每帧绘制前回调一次，读到的就是交付合成器的状态；
  一帧内「夹回 → 换留白 → 还原」的多趟布局中间态不会上屏，单独统计为 `committedFrames`。

## 4. 取证（mock 真实宿主，`run.ps1 -Dev -Shot` + `COAX_PROBE_FOLD=1`）

`coax-review-7`（本轮最终产物）：

```text
thought.end.before  fold=Preview   rowH=116 rowTop=402 offset=7372 extent=7913 viewport=541 mode=Following
thought.end.after   fold=Collapsed rowH=NaN rowTop=NaN offset=7372 extent=7913 viewport=541 mode=Following reserve=101
thought.end.frames samples=19 minOffset=7372 maxStep=0 layoutSamples=3 committedFrames=1 layoutMaxStep=n/a
thought.end.assert.fold pass / offset pass / step pass / layout pass / settled pass / extent pass
thought.end.reserve-grown offset=7990.4 extent=8533 reserve=0
```

- 116px → 15px 折叠前后 `offset`、`extent` 完全不变，19 个动画帧的 `offset` 全部是 `7372`：屏幕上没有任何一行位移。
- 6 条断言各自独立（折叠发生 / 逐帧偏移不下移 / 逐帧无单步下移 / 每帧布局拍不下移 / 落定偏移不变 / 留白全额吸收缩量），任一不满足都会单独打印 `fail`。
- 追帧中途结束（`thought.end.chase`，三轮）：`remainingAtMark` 分别 35.6 / 25.3 / 37.7px，即折叠发生在距底 20–40px 的追帧途中；
  三轮 `frames maxIncrease=0`、`layoutCrossFrameIncrease=-36 / 0 / -23`（负值 = 行顶只上移），落定 `remaining=0`、`reserve=0`。
- 对照组（吸收之前）：`rowH 116→15 extent −101 offset −101 rowTop +101`，正是用户看到的向下滚。

### 4.1 回归

- Fold 探针报告 0 个 `ok=False`；`tool.click.collapse ok=True`、`tool.click.expand ok=True`、`scrollIntoView.open ok=True`、
  `follow.smooth ok=True`（9 个不同中间值、单调、`remaining=0`、`chase=12`）；`EXIT 0`、27 张 PNG、`err.txt` 0 字节。
- `Coax.Spike fold`：`RESULT: PASS`（预览裁剪逐字符对拍与成本表）。
- `dotnet test server\ChatACP.WorkerServer.Tests -c Release --filter "FullyQualifiedName~Fold"`：137/137 通过。
- 构建：`build.ps1 -Dev -Fast`，0 Warning / 0 Error。

## 5. 代价与边界

- 贴底折叠后底部会暂时多出一段与折叠量等高的空白（上限 1500px）；后续内容增长优先填这段空白，
  用户滚动 / 切会话即归还。这段留白位于会话流内容末尾，不改变任何行的外观。
- 只吸收「偏移被夹回」的收缩；用户改布局（`HoldForLayout`）、首屏（`Hydrating`）与虚拟化重估沿用既有锚定能力，
  由 `anchor.*` / `tool.click.*` 阶段的既有断言守护。
- 历史 / 回放、worker transcript 的结束态未改。
- `-Live` 实发验收未做；本轮结论来自 mock 真实宿主探针。
- 第二轮回归（思考消失后内容逐轮上移：跟随落点含留白）见 `2026-12-09-thought-end-scroll-drift.md`。
