# 2026-12-09 会话流上翻被自动滚回（浏览态自动写入冒过上界）

> 状态：已实现并验证。`build.ps1 -Dev -Fast` 0 Warning / 0 Error；快档 `scroll.up.*` 4/4；
> 全量 fold 探针 35/35；真实会话回放对照：修复前 `pullbacks=21 / exit=1`，修复后 `pullbacks=0 / exit=0`。
> 第二轮（2026-12-10）修复了本文遗漏的「还原被自己的留白上界截断」：
> `2026-12-10-transcript-scroll-up-pullback-r2.md`。
> 用户原话（2026-12-09）：`COAX-dev2 · Revise and implement SukiUI theme switch 2026-12-09 20-48-55.mp4`，
> 如视频所示，当前我往上翻时会自动滚下来，始终翻不到上面去。
> 前一轮「折叠当拍不回滚 / 思考结束逐轮上移」见
> `2026-12-09-thought-end-scroll-jank.md`、`2026-12-09-thought-end-scroll-drift.md`。

## 1. 复现（真实会话 A/B）

视频里的会话是 Grok 档案 `01a259a1-38d1-7cd1-9cd3-cc7cd74d59c4`（工作区 `D:\SDK\COAX-dev2`，
标题 `Revise and implement SukiUI theme switch`）。用 `run.ps1 -LoadSession <id>` 走 `session/load`
与 `updates.jsonl` 回放的同一条数据路径载入：

```powershell
$env:COAX_PROBE_FOLD='1'; $env:COAX_PROBE_FOLD_ONLY='scrollup'; $env:COAX_PROBE_FAST='1'
pwsh -File run.ps1 -Dev -NoBuild -OutDir artifacts\probe\bin -Cwd 'D:\SDK\COAX-dev2' `
  -LoadSession 01a259a1-38d1-7cd1-9cd3-cc7cd74d59c4 -Shot <dir> -ShotExit -Quiet -Wait
```

回放后 337 行、`Extent=120441`、停在底部 `Offset=119727`（Following）。上滚 3 格后 Browsing、
`Offset=119577`；随后每拍 12 格连续上滚到顶。两次运行的差别只在 `TranscriptAutoScroll.cs`：

| 版本 | 到顶拍数 | `pullbacks`（浏览态正向 `OffsetDelta`） | 结果 |
|---|---|---|---|
| 修复前（HEAD） | 132 | 21 | `ok=False`，探针退出码 1 |
| 修复后 | 136 | 0 | `ok=True`，探针退出码 0 |

修复前同位置的滚动事件（`t` 为距最后一次滚轮的毫秒数）：

```text
d=-203/-553@off=119174Bt=578   内容收缩 553 px，偏移被夹到新底部
d=0/203@off=119174Bt=594       收缩吸收补 203 px 底部留白
d=203/0@off=119377Bt=594       还原待办把偏移写回夹回前的位置（浏览态自动回增 203 px）
d=-203/-203@off=119174Bt=625   下一次收缩又夹回
```

修复后同一位置只有 `d=-203/-553` 与 `d=0/203`，不再出现 `d=203/0` 的自动回增。
修复前的 21 次 `pullbacks` 分布在整段上翻途中，正是视频里「往上翻又被滚下来」。

## 2. 根因与写入路径

浏览（Browsing）态下，内容收缩会让 `ScrollViewer` 把偏移夹到新的 `MaxOffset`；
`OnScrollChanged` 识别出夹回后由 `AbsorbShrink` 补底部留白并登记 `_pendingRestoreOffset`，
再经 `LayoutUpdated` / `DispatcherPriority.Render` 重试还原。问题是这条「还原」路径
在浏览态不受用户位置约束：

| 位置 | 修复前行为 |
|---|---|
| `TryRestoreOffset` | 12 次重试后仍够不到目标：`CancelPendingRestore(); WriteOffset(max);`——浏览态里 `max` 就是新的底部 |
| `ReserveBottom` / `SetShrinkReserve` | 留白上限固定 1500 px；大收缩的还原被截断，随后落到上面那条「按可达偏移兑现」 |
| `WriteOffset` | 没有「自动写入不得越过用户最后位置」的约束，追帧残留 / 延迟回调都能把视口拽回下方 |
| `OnScrollChanged` | 驱动方（滚轮 / 拖动）位移与夹回位移没有区分，无法维护上界 |

`Following` / `Hydrating` 需要这些写入（思考结束折叠、追帧收敛），所以不能在入口一刀切关闭；
需要按三态区分。

## 3. 落地（`Controls/TranscriptAutoScroll.cs`）

| 改动 | 作用 |
|---|---|
| `ShrinkReserveLimit`：浏览态 `double.MaxValue`，其余仍是 1500 | 大收缩的还原不再被截断 |
| `TryRestoreOffset` 超限兑现：仅非浏览态 `WriteOffset(FollowTarget)` | 浏览态绝不以「新底部」兑现失败还原 |
| 新增 `_browseCeiling`（进入浏览态 / 用户位移时更新） | 浏览态自动写入的上界 |
| `WriteOffset`：浏览态 `Math.Min(clamped, _browseCeiling)` | 追帧残留、延迟还原、异步重定位都被上界挡住 |
| 新增 `_lastSelfOffset` + `OnScrollChanged` 驱动方判定 | 区分滚轮 / 拖动（更新上界）与夹回（不更新上界） |
| `BrowseTo` 显式导航同步上界 | 切会话 / 恢复阅读位置的目标不受上一次浏览约束 |

浏览态的效果是：收缩仍由 `ScrollViewer` 夹到新底部（不可避免），但不再有后续自动写入把偏移
再拽回去；用户滚轮向上时上界随之下移，视口不会被旧位置拉回。

## 4. 自动化断言（`Views/MainWindow.FoldProbe.cs`）

- `scroll.up.persist`：长会话底部上滚 3 格，30 × 40 ms 采样 `Offset` 不回增（±2 px）、三态 Browsing。
- `scroll.up.witness`：上滚 150 px 后见证行只下移 150 px，空闲期不再继续下移。
- `scroll.up.append`：浏览态追加 12 行 + `NotifyStreaming` / `NotifyNewTail` 不拽视口。
- `scroll.up.top`：连续上滚到 `Offset=0` 并保持 1 s。
- `scroll.up.replay.*`（`--load-session` 档）：真实长会话（337 行 / 120k px）上滚，
  `pullbacks=0`（浏览态不允许正向 `OffsetDelta`）、连续上滚每拍不回增、到顶且保持 1 s。
- `TranscriptVirtualizingPanel.DescribeLayoutSnapshot` 增加 `before=`（已实现区间之前行高之和），
  便于读「视口上方内容高度」而不是推断。

## 5. 取证

- `build.ps1 -Dev -Fast`：0 Warning / 0 Error。
- `probe.ps1 shot fold`（快档，`COAX_PROBE_FOLD_ONLY=scrollup`）：4/4 通过，exit 0。
- `probe.ps1 shot fold -Full`：35/35 通过，exit 0；`wheel.up` / `wheel.down` / `card.follow` /
  `thought.end.*` 全绿（底部跟随未回归）。
- 真实会话回放：修复前 `replay-before2`（pullbacks=21, exit 1）与修复后 `replay-after2`
  （pullbacks=0, exit 0）；`scroll.up.replay.persist` 与 `.top` 两版都通过。
- 证据目录（会话临时区）：`{SCRATCH}/iter9`、`{SCRATCH}/full2`、`{SCRATCH}/replay-before2`、
  `{SCRATCH}/replay-after2`。

## 6. 边界

- 夹回本身仍会把视口相对内容下移；本轮去掉的是夹回之后的自动回写，不改 `ScrollViewer` 的夹回语义。
- `Following` / `Hydrating` 的还原与追帧行为不变，`thought.end.*` 逐帧断言用于守住这条边界。
- 未做 `-Live` 实发会话的目视验收；结论来自真实档案回放 + mock 探针。
