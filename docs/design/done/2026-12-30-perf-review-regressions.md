# 按 perf skill 复核历史性能修复是否复发（HEAD `95df173`）

## 范围与方法

- 按 `.agents/skills/perf/SKILL.md` §3 根因速查表与 `docs/design/done/` 下的性能归档，逐项 `grep` 当前
  HEAD 源码，核对历史修复点是否仍在；本机无 `dotnet` / `pwsh`，无法构建、跑测试或采集性能数据，
  所以结论只到「代码实现存在 / 缺失」，性能数值层面为未验证。

## 逐项复核

| 历史修复 | 来源提交 / 文档 | HEAD 复核结果 | 证据 |
|---|---|---|---|
| 浮层 200 ms 退场 + 遮罩同档淡出 | `25f7663`；`done/2026-12-29-component-perf-audit.md` §5 | 实现仍在；但同次引入的 `OverlayExit` 首开延迟隐藏导致 2 秒长帧回归，**本次已修**（见 `2026-12-30-overlay-first-open-long-frame.md`） | `Services/OverlayExit.cs`；`Themes/CoaxControls.axaml` `Border.scrim` / `.shown` |
| `SmoothWheel` 48 px/格、55 ms | `done/2026-12-29-component-perf-audit.md` §9 | 仍在，12 个 axaml 共 48 处 `SmoothWheel.IsEnabled` | `grep -rn "SmoothWheel.IsEnabled" desktop/Coax.Desktop` |
| 长工具输出 / 回合快照 16K 字符分块 | `done/2026-12-29-component-perf-audit.md` §13.2 | 仍在，`TextChunk.ChunkChars = 16_384` | `desktop/Coax.Desktop/Services/TextChunk.cs:11` |
| 会话流行容器回收（`TranscriptRowHost` 缓存子树 + 分类回收池 24） | `25f7663`；`done/2026-12-29-transcript-row-host-recycle.md` | 仍在，`RecyclePoolPerKey = 24`，`PushToRecyclePool` 池满返回 false 并 `host.Release()` | `Controls/TranscriptVirtualizingPanel.cs:62/1511/1537/1563/1575`；`TranscriptItemsControl.cs:15` |
| 手动换页移除（`TrimWorkingSet` / `SetProcessWorkingSetSize` / `EmptyWorkingSet` / `MaybePage`） | 2026-12-12 用户规则；`done/2026-12-28-idle-perf-cpu-memory.md` | 已删净，全仓 `grep` 无命中；`MemoryGuard.SetWindowMinimized` 注释写「不再触发换页」 | `grep -rn "TrimWorkingSet\|SetProcessWorkingSetSize\|EmptyWorkingSet\|MaybePage" desktop server` 无结果；`MemoryGuard.cs:406` |
| 压缩回路（提交触发线 + 5 s 收益判定 + 5 s 节流 `RelieveHeapPressure`） | `done/2026-12-28-idle-perf-cpu-memory.md` | 仍在：`CommitCompactMb - (replayCeiling ? 20 : 80)`、`GC.Collect(..., blocking:false, compacting:false)`、5 s 节流、收益判定留 5 s 后、尾焰期不回收（空闲 ≥5 s） | `MemoryGuard.cs:432/440/424/738/947/1261` |
| `WallpaperFade` 画刷缓存 | 2026-12-22 排查 | 仍在，`_cachedArt` / `_cachedArtKey` / `_solidFadeBrush` | `Controls/WallpaperFade.cs:58-61` |
| 终端画刷缓存 | `TerminalBrushes.cs` | 仍在（`BrushCache`） | — |
| 其他项（侧栏字号令牌、文件树防抖、终端搜索空命中表复用、`GrokTranscriptLog.LinesBefore` 不 UI 线程读盘） | `done/2026-12-29-component-perf-audit.md` §13.4 | 前轮已 grep 确认仍在；本轮未逐项重读 | — |

## 结论

- 历史性能修复在 HEAD 都有对应实现；**未发现除浮层首开长帧外的新复发项**（浮层长帧是 `25f7663`
  自身的回归，已单独修复）。
- 本机无法运行 `probe.ps1` / `MemoryGuard` 运行态，数值层面的复核（`privPeak`、`fmax`、`alloc`）未验证。
