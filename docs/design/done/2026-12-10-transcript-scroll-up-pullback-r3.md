# 2026-12-10 会话流上翻被拽回（第三轮：慢滚判据重做 + 布局锚定补偿）

> 状态：已修复并验证（Mock）。触发来自审查 `round-01-for-primary.md`（verdict FAIL）：
> 旧慢滚产物第 6→7 格 `offset` 不变、见证行 `top=353→-200`（逆向 553 px），旧探针仍标 `ok=True`。
> 上一轮见 `2026-12-10-transcript-scroll-up-pullback-r2.md`，最早一轮见 `2026-12-09-transcript-scroll-up-pullback.md`。

## 1. 审查意见复核

P1 成立。旧探针 `MeasureReplaySlowScrollUpAsync` 用 `Math.Max(worstDrift, drift)` 只保留正向累计漂移，
且只跟踪点击时的起始见证行；旧产物从第 23 格起 `top=` 为空，探针失去读数后仍返回成功。

用新判据重放审查引用的旧产物（脚本与产物都在 `docs/evidence/2026-12-10-semi/`）：

```text
legacy artifact: …\legacy-slow-scroll.70-fold.probe.txt  steps=60  witnessSteps=22  gaps=37
  step 6->7: off 119377->119377 top 353->-200 reverse=553
verdict: worstReverse=553 at 6->7  (new rule threshold 4) => ok=False
```

P1 之外，真实逆向位移还有三处布局侧根因（本轮定位并修复）：

| 根因 | 现象 | 修复 |
|---|---|---|
| 面板锚点走「已实现行 `StartU` + `DesiredSize`」快路径，与行高模型分叉 | 实测高度回填后，视口上沿换算不到同一行，每次重排内容整体跳 300–660 px | `GetOrEstimateAnchorElementForViewport` 只用行高模型；`MeasureOverride` 取上一拍 `ArrangeOverride` 的真实行位求 `shift`，统一走 `CompensateViewportShift` |
| 隐藏桌面首帧 `_viewport` 为空仍按空视口重排 | 整棵树被放回原点（慢滚 reverseWorst 663 px 的放大器） | `OnEffectiveViewportChanged` 空视口早退并保留旧 `_viewport`，trace 计数 `panel.viewport.ignore` |
| 折叠行按全文长度估算（上限 4000 px），实测 27 px | 回填时整行收缩，把视口上方内容一次性抬走 | `EstimateHeight` 对折叠行直接给 `FoldedItemHeight=27`；trace 里 `panel.compensate shift=-3973` 级联归零 |

## 2. 探针改动（`Views/MainWindow.FoldProbe.cs`）

- **慢滚（本轮重点）**：每格前后各采样最多 32 条可见顶层行，按行身份匹配相邻两拍；
  `expected = wheel.Before - wheel.Applied` 是事件内滚轮意图，`residual = (after.Top - before.Top) - expected`，
  逆向位移 `= -residual`。任一拍没有共同可见行记 `gaps`。判据
  `ok = jumpAt<0 && worstReverse<=4 && gaps==0 && shortfall<=2`。4 px 是一次滚轮 50 px 的 8%，
  对应行内容在采样窗口内重测一次造成的布局取整；旧产物的 553 px 会远超阈值。
- `tool.click.collapse`：点击前离底部几十像素、收缩把偏移夹到新底部时，`clamp` 同时接受
  「点击后贴底」（`atBottomBefore || atBottom`），表头仍在视口内即不算失锚。
- `anchor.thumb.drag`：前序整体折叠后的锚定补偿会把 `ScrollToAsync` 落点按内容坐标重映射到 0；
  按当拍可达上限重新落点，读回不足 800 px 就重试（最多 4 次）。
- `scroll.up.top`：未实现行估值 720 px、实测 3860 px，上滚途中每实现一行，锚定补偿按差额把偏移下移
  （视口内容不动），到顶格数由真实内容长度决定。40 条合成长行真实合计约 154k px，
  上限从 160 拍提到 420 拍、每拍 12 格 15 ms。

## 3. 取证（最终产物 `artifacts\probe\bin`，Mock）

真实 Grok 档案 `01a259a1-38d1-7cd1-9cd3-cc7cd74d59c4`（`D:\SDK\COAX-dev2`，337 行）：

| 档位 | 结果 | 产物 |
|---|---|---|
| 慢速上滚（90 ms/格） | `scroll.up.slow rows=337 notches=87 jumpAt=-1 jumpDelta=0 reverseWorst=4.0 reverseAt=8 reverseSteps=3 gaps=0 matched=620 shortfall=0.0 final=0 mode=Browsing ok=True`；`worstPairs=[ToolBatchRow#1537:-17->29Δ4]` | `fixed-slow-scroll.70-fold.probe.txt` |
| 快速上滚 · persist | `offset=4361→4211 scrolled=150 increase=0.0 browsing=True pullbacks=0 pullbackPx=0 restore=0 jumpDown=150.0 ok=True` | `fixed-fast-scroll.70-fold.probe.txt` |
| 快速上滚 · climb | `bursts=7 reachedTop=True increases=0 pullbacks=0 pullbackPx=0 restore=0 from=4211 to=0 ok=True`，`progression=[4211,3611,3011,2411,1811,1211,611,11,0]` | 同上 |
| 快速上滚 · top | `offset=0.0 mode=Browsing held=True ok=True` | 同上 |
| 折叠全量探针 | `probe.ps1 shot fold -Full`：`total=35 pass=35 fail=0`、exit 0、27 PNG、`err.txt` 0 字节、206.4 s | 连续 3 次全量（2 次快档 + 1 次 `-Full`）均 35/35；`fold-full.probe.json` |
| 构建 | `build.ps1 -Dev -Fast`：0 Warning / 0 Error | — |

证据文件在 `docs/evidence/2026-12-10-semi/`；该目录被 `.gitignore` 的 `docs/evidence/*` 忽略，提交时需 `git add -f`。

全量回归里与本次改动相关的三行（修复后）：

```text
tool.click.collapse … offset=7649→7545→7545 extent=8274→8170→8170 rowTopΔ=104.0 atBottom=True atBottomBefore=True clamp=True headerOnScreen=True ok=True
anchor.thumb.drag ok=True want=800 via=pointer moved=1361 monotonic=True rebound=0.0 settled=0.0 bar=PART_VerticalScrollBar barMax=3677 offset=1900→539→539 tries=2 ok=True
scroll.up.top offset=0 bursts=270 samplesMax=0.0 mode=Browsing max=163327 held=True ok=True
```

## 4. 边界

- 慢滚的 4 px 残差只出现在折叠工具行/批次表头（`ToolBatchRow#1537:-17->29Δ4` 等三处）；
  同一位置的事件 `ext=0`，窗口内没有补偿写入，属于行内容重测一次的取整。
- 锚定补偿让偏移按内容坐标移动、视口内容不动；真实内容比估值长时，到顶需要的滚轮格数会变多。
  这是虚拟化列表的固有代价，不是「被拽下去」。
- 本轮按用户约束只做编译检查，未跑单测、未改单测。
