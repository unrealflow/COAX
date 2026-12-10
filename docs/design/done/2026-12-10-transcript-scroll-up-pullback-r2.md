# 2026-12-10 会话流上翻被拽回（第二轮：夹回还原被自己的留白改写上界）

> 状态：已修复并验证（Mock）。用户原话（2026-12-10）：
> 「如视频所示，当前我往上翻时会自动滚下来，始终翻不到上面去，这个问题已有过修复提交，但还是没有修好，再次排查并修复」。
> 视频：`D:\Video\Captures\COAX-dev2 · Revise and implement SukiUI theme switch 2026-12-09 20-48-55.mp4`。
> 上一轮（提交 `5b2a6c0`）见 `2026-12-09-transcript-scroll-up-pullback.md`。
>
> 注：本文的慢滚断言只保留正向累计漂移、且只跟踪一条起始见证行。审查 `round-01-for-primary.md`
> 用该产物证明它放过了 553 px 的逆向位移（第 6→7 格 `top=353→-200`，`offset` 不变）。
> 判据重做、三处布局根因与最终取证见 `2026-12-10-transcript-scroll-up-pullback-r3.md`。

## 1. 上一轮为什么没修好

`5b2a6c0` 的核心是 `_browseCeiling`：浏览态所有自动 `WriteOffset` 不得越过读者最后的位置。
这条约束挡住了「主动把视口拽下去」，但也把「夹回后的还原」一起挡死了：

- 内容收缩时 `ScrollViewer` 先把偏移夹到新底部（例如 −553 px），这是夹回，不是用户移动；
- `AbsorbShrink` 补等量底部留白并登记 `_pendingRestoreOffset`，`TryRestoreOffset` 要把偏移写回夹回前的位置；
- 但 `AbsorbShrink` 写留白的那一拍本身会产生一次 `ScrollChanged`（`d=0 / ext=+留白`）。
  `OnScrollChanged` 只看「偏移变了」，把这次留白变化误判成用户位移，把 `_browseCeiling` 改写成夹回后的位置；
- 还原被上界截住：偏移停在夹回处，`RestoreShortfallPx` 记录被截掉的像素。
  读者看到的是一次「莫名往下掉一截」，下一次收缩再掉一截——就是视频里的自动滚下来。

## 2. 本轮修复（`Controls/TranscriptAutoScroll.cs`）

| 改动 | 作用 |
|---|---|
| `AbsorbShrink`：浏览态把 `_browseCeiling` 抬到夹回前的位置 | 还原回到原位不再被自己的上界截住 |
| `OnScrollChanged` 上界更新加 `Math.Abs(reserveDelta) < 0.5` | 本拍追加留白产生的 `ScrollChanged` 不再被当成用户移动 |
| `RestoreAppliedPx` / `RestoreShortfallPx` | 还原实际写回 / 被截掉的像素，探针据此区分「还原」与「被拽下去」 |
| `scroll.*` trace 标记（`COAX_START_TRACE` 时） | 记录 `SetMode` / `AbsorbShrink` / `WriteOffset` / `ScrollChanged` / `panel.extent` / `follow.queue` 的完整写入链 |

`Following` / `Hydrating` 行为未动；夹回语义本身未改，改的是夹回之后的自动写入。

## 3. 自动化断言（`Views/MainWindow.FoldProbe.cs`）

- 新增定向档 `COAX_PROBE_FOLD_ONLY=scrollup-slow`：单格滚轮间隔 90 ms，逐格记录
  `(offset, extent, max, mode, 见证行顶)`；判据 `jumpAt<0 && worstDrift<=2 && shortfall<=2`。
- `scroll.up.replay.*` 的 `pullbacks` 判据改为扣除还原量：
  `pullbackPx = 浏览态正向 OffsetDelta 总和 − RestoreAppliedPx 增量`，要求 `<= 2`。
  夹回后等量还原不再算「被拽下去」。
- `anchor.following` 的目标行改为「视口内最贴近下沿、且表头上沿在视口内的可折叠工具行」：
  Semi 的行高变化后，原来取第一条会把点击落在上沿已出视口的行，属于选择偏差。

## 4. 取证

真实 Grok 档案 `01a259a1-38d1-7cd1-9cd3-cc7cd74d59c4`（`D:\SDK\COAX-dev2`，337 行，`Extent=120441`）：

| 档位 | 结果 |
|---|---|
| 慢速上滚（90 ms/格，240 格） | `notches=240 jumpAt=-1 drift=-10128 worst=0.0 shortfall=0.0 final=98593 mode=Browsing ok=True` |
| 快速上滚 · persist | `pullbacks=0 pullbackPx=0 restore=0 ok=True` |
| 快速上滚 · climb | `bursts=132 reachedTop=True increases=0 pullbacks=22 pullbackPx=0 restore=39557 ok=True` |
| 快速上滚 · top | `offset=0 held=True mode=Browsing ok=True` |
| 折叠全量探针 | `probe.ps1 shot fold -Full`：35/35、exit 0、27 PNG、`err.txt` 0 字节 |
| IL 构建 | `build.ps1 -Dev -Fast`：0 Warning / 0 Error |

慢速档同一位置的事件序列（`coax-semi-replay1`）：

```text
d=-203/ext=-553@119174B   内容收缩 553 px，偏移被夹到新底部
d=0/ext=203@119174B       吸收：补 203 px 底部留白
d=203/ext=0@119377B       还原：偏移写回夹回前的位置（不再是净下移）
d=-203/ext=-203@119174B   下一次收缩再次夹回
```

`pullbacks=22` 全部由 `restore=39557` 抵消，`pullbackPx=0`，说明快速上滚途中没有一笔自动写入越过读者位置。

## 5. 边界

- 夹回本身仍会让内容瞬间下移；本轮保证随后还原在同一拍内完成，读者最终位置不变（`worst=0`）。
- `scroll.up.slow` 用「见证行漂移」判定，比单纯 Offset 回增更贴近目视；`shortfall` 守住还原截断。
- 临时 trace 标记只在 `COAX_START_TRACE` 指向文件时写盘，常态零开销。
