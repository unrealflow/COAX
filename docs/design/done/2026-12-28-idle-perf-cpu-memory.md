# COAX 空闲态 CPU / 内存与流畅度优化（2026-12-28）

> 状态：已完成（三项改动落地；生产长序列「优化后」仍需在真实 7 会话实例上复测，见 §5）。
> 证据：`C:\Users\Administrator\AppData\Local\Coax\logs\memory-20261228.log`（生产）、
> `artifacts/evidence/2026-12-28-perf/`（本机对照运行，含 `trace.log` 与 20 s 内存日志）。

## 1. 生产读数（优化前，pid 77432，00:44:54 → 09:44:56，无业务流量）

| 指标 | 9 h 增量 | 每小时 | 判定 |
|---|---|---|---|
| `cpuSec` | +125.9 | **+13.99 s**（约 0.39 % 单核） | 无效工作 |
| `gc=0/1/2` | 各 +719 | **各 +79.9 次** | 无效应（同一整堆回收各记一次） |
| `gcPause` | +73 505 ms | **+8 167 ms** | 无效工作 |
| `compact` | +719 | **+79.9 次**（约 45 s 一次） | 无效工作 |
| `layouts` | +4 578 | **+508.7 次** | 部分无效（读数文本每 5 s 重写） |
| `faults` | +1 868 500 | **+207 611 次** | 随 GC / 提交 churn |
| `alloc` | +6 419 MB | **+713.2 MB** | 无效工作（空载 0.0 MB/s，见 §4.4） |
| `mdRebuilds` / `rowRealizes` / `rowRealize` | 0 | 0 | 空闲无视图工作 |
| `pending` / `stalls` / `applied` / `enqueued` | 0 | 0 | 无排队 |
| `priv` | 稳定 479–510 MB，`privMax` 498–506 | — | 底座高于 440 MB 触发线 |
| `privPeak` / `wsPeak` | 774 / 717（进程生命周期峰值，含此前交互） | — | 既有口径 |
| `threads` / `handles` | 162–163 / 1 355–1 365 | 无增长 | 正常 |
| `imgCache` / `imgDecode` | 0 | 0 | 空载无图 |

**归因链**：`priv` 稳定在 440 MB 硬上限之上 → `MaybeCompactWhenIdle` 每 250 ms 重新置待办 →
冷却到点做一次阻塞整堆 gen2（`Compact`）→ 专用提交 5 s 内回弹到原水平，但瞬时降幅 ≥2 MB 被算作收益，
`_compactNoGain` 复位、间隔退回 30 s → 每 45 s 重复。`gc=0/1/2`、`gcPause`、`cpuSec`、
`faults` 与 `alloc` 的周期性增长全部由这条回路解释（`compact` 与 `gc0` 每小时同为 719）。

## 2. 字段对账表（`MemoryLog.BuildLine` 全字段）

| 字段 | 递增趋势（空闲） | 代码路径 | 结论 |
|---|---|---|---|
| `ws` / `pwsp` / `priv` / `comm` / `heap` / `frag` / `gap` | `priv` 479–510 抖动，`gap` 0–28，`frag` 2–23 | `MemoryGuard.Sample` → EX2 + `GC.GetGCMemoryInfo` | 有效读数；`priv` 底座高于自定义硬上限是问题来源 |
| `avail` | 系统内存，随机器波动 | `GlobalMemoryStatusEx` | 有效读数 |
| `faults` | +207 k/h | EX2 `PageFaultCount` | 随 GC / 提交 churn；修复压缩回路后随动下降 |
| `sessions/rows/chars/toolChars/ledgerBytes/realized/toolRows/thoughtRows/batchRows/otherRows/bgSessions/bgRows` | 恒定 | `MainWindowViewModel.CaptureRowModelStats`（UI 线程每分钟） | 有效读数；空闲无行模型工作 |
| `terms/termLines/termChars` | 0 | 终端运行统计 | 空闲无终端 |
| `pending/pendingBytes/spillBytes/spilling/stalls/pendingAge` | 0 | `PendingUpdates` 队列 | 空闲无排队，流畅度无积压 |
| `applied/enqueued/appliedBytes` | 恒定 | 补丁队列累计 | 有效读数 |
| `updText/updTool/updMeta/updCompact` | 恒定 | 补丁队列分类累计 | 有效读数 |
| `diffChars` | 恒定 | diff 面板缓存 | 有效读数 |
| `privPeak/privMax/wsPeak` | `privMax` 498–506 | EX2 `PeakPagefileUsage` / 区间峰值 | 有效读数；见 §4.5 残余 |
| `threads/handles` | 无增长 | `Process` | 正常（闲置线程 / 句柄平稳） |
| `cpuSec` | +13.99 s/h | `Process.TotalProcessorTime` | 无效工作，主因压缩回路 |
| `gc=0/1/2` | 各 +79.9/h | 运行时计数器 | 无效工作（压缩按整堆收集计三代各一次） |
| `gcPause` | +8 167 ms/h | `GC.GetTotalPauseDuration` | 无效工作 |
| `layouts` | +508.7/h | `MemoryGuard.NoteLayout`（`LayoutUpdated`） | 部分无效：读数文本每 5 s 无条件重写 |
| `live` | 101–118 抖动 | GC 存活字节 | 有效读数 |
| `alloc` | +713.2 MB/h | `GC.GetTotalAllocatedBytes` | 空载实例 0.0 MB/s（§4.4），与真实 7 会话上下文绑定，需二次归因 |
| `allocUi/allocBg` | 与 `alloc` 同向 | `GC.GetAllocatedBytesForCurrentThread` 采样 | 有效读数 |
| `mdRebuilds/mdAlloc` | 0（本段） | `MarkdownView.Rebuild` → `UiAllocStats.NoteMarkdown` | 已按可视性门控，空闲无工作 |
| `rowRealizes/rowRealize` | 0（本段） | `TranscriptVirtualizingPanel` 实体化 | 空闲无工作 |
| `compact` | +79.9/h | `MemoryGuard.Compact` | **无效工作，已修** |
| `lastGain/lastPause/lastAge` | 18–19 MB / ~80 ms / 0–221 s | 同上 | 瞬时降幅被误当持久收益，已改为 5 s 后判定 |
| `imgCache` / `imgDecode` | 0 | 图片解码缓存 | 空载无图，有效 |
| `big` / `logfmt` / `ver` / `form` / `up` / `pid` | — | 形态与版本标记 | 有效读数 |

## 3. 改动

| 文件 | 落点 | 改动 |
|---|---|---|
| `desktop/Coax.Desktop/Services/MemoryGuard.cs` | `OverCompactThreshold` / `Sample` / `Compact` / `ResetStateForTest` | 提交超线触发改为 `max(硬上限, 压缩后底座 + 10 MB)`；压缩结束 5 s 后判定收益：保留 ≥4 MB 才把底座落到当前水平，立刻回弹则底座停在压缩前水平 |
| `desktop/Coax.Desktop/Services/LeaderSessionClaim.cs` | `Watch` | 1 s 轮询先比较 claim 文件戳（存在性 + 最后写入时间 + 长度），未变时不再读盘 / 解析 / 序列化 |
| `desktop/Coax.Desktop/Views/MainWindow.axaml.cs` | `UpdateMemoryReadout` | 读数 MB 未变化时不重写 `TextBlock.Text`，不再每 5 s 制造一次无意义的布局失效 |

功能等价：压缩仍由同一套 `gap / frag / 提交` 三条口径触发，只是提交口径有了“压得住”的判据；
claim 变化仍在同一拍（1 s）送达；读数内容与刷新频率不变。

## 4. 验证

### 4.1 构建与单测

- `pwsh -File build.ps1 -Dev -Fast -NoKill -NoElevate -OutDir artifacts\evidence\2026-12-28-perf\bin-after`：`Build succeeded`，**0 Warning / 0 Error**。
- `dotnet test … --filter "MemoryGuardCompactTests|LeaderSessionCloseTests"`：**32 passed / 0 failed**（含新增
  `CommitTriggerRisesAboveThePostCompactBase` 与 `Watch_PollsTheFileStamp_AndFiresOnlyOnChange`）。
- `pwsh -File scripts/agent/probe.ps1 shot fold -NoBuild -Full`：**36/37**（两次独立运行一致）。
  唯一红项 `thought.end.chase round=1`（`已渲染帧=0px / frames=23 landed=True reclaimed=False`），
  round=2 / 3 通过；该断言是会话流「思考结束追帧」的滚动采样，与本轮改动的
  `MemoryGuard` / claim 轮询 / 内存读数无交集。本机未保留改动前的同场景基线，**未验证**它是否本来就在红；
  已作为独立现象记录，不据此声称探针全绿。

### 4.2 压缩回路 A/B（同场景、同 102 s）

为让回路在空载实例上稳定复现，运行时把提交触发线 `COAX_MEM_COMMIT_COMPACT_MB=128`、冷却
`COAX_MEM_COMPACT_INTERVAL_MS=5000`；其余条件一致（mock、同工作区、同一份布局副本、20 s 内存日志）。

| 指标（102 s） | 改动前（`ab-before`） | 改动后（`ab-after`） |
|---|---|---|
| `compact` | 14 | **3**（启动期增长 1 次 + 收敛 2 次，之后停） |
| `gc=0/1/2` | 19/18/16 | **8/7/5** |
| `gcPause` | 704 ms | **222 ms** |
| `cpuSec` | 12.3 | 11.1 |
| `privPeak` | 282 MB | **281 MB** |
| 新增 trace | — | `memory.commit.base base=262/254 kept=18/8 from=280/262` |

改动后两次压缩的 `kept=18 / 8 MB` 都被保留，底座落到 254 MB，触发线 264 MB；专用提交停在 255–261 MB，
不再每 5 s 重压。

### 4.3 claim 轮询

`LeaderSessionClaimStore.Watch` 的 1 s 轮询在文件未变时只剩一次 `FileInfo.Refresh`（stat）；
生产日志里 7 个会话意味着原来每秒 7 次 `File.ReadAllText` + `JsonNode.Parse` + `ToJsonString`。
单测断言了「文件未变不回调、变更下一拍送达」。真实 7 会话实例上的读数未取（见 §5）。

### 4.4 空载基线（隔离 `CHATACP_HOME`，同二进制）

`before` / `after` 产物各跑 180 s（`--mock`、20 s 内存日志、`--exit-after`）：

| 指标（约 121 s 采样） | before | after |
|---|---|---|
| `alloc` | 104 → 112 MB（0.0 MB/s，速率字段全程 0.0） | 106 MB（0.0 MB/s） |
| `layouts` | 16 → 29 | 18 |
| `gc` / `gcPause` | 8/7/4，0 ms | 8/7/5，+21 ms（启动期） |
| `compact` | 1（启动收尾，no-gain） | 1（启动收尾，gain=9） |

结论：空载窗口本身不产生 713 MB/h 的分配，这段 churn 与真实 7 会话的恢复上下文绑定；
本次改掉的 claim 轮询是其中一串（每会话每秒一次 JSON 往返），其余归因未完成，记入 §5。

### 4.5 峰值口径

改动不提高硬上限（`MemoryGuardCompactTests.DefaultGatesStayInsideThe500MbPeakBudget` 仍通过），
A/B 中 `privPeak` 281 vs 282 MB，未劣化。生产 9 h 段 `privPeak` 774 MB 来自更早的交互实例，
不在本段增量内；修压缩回路只减少重复回收，不改变峰值采样口径。

## 5. 残余与下一步（未验证项）

1. `alloc` 713 MB/h 里除 claim 轮询外的部分未归因。空载实例为 0.0 MB/s，说明与「恢复的会话上下文」绑定；
   需要在真实 7 会话实例上跑一次 `COAX_START_TRACE`，看 `memory.tick` 的 `md / measure / render / realize`
   拆分（1 s 一档）。登记在 `BACKLOG.md` §13。
2. `layouts` +508/h 的余量：读数去重后应下降；真实实例的 `layouts / 小时` 读数未取。
3. 生产长序列复测：下一次构建在该机器上连续空闲 ≥1 h，核对 `gc / gcPause / compact / cpuSec / alloc`
   的小时增量，并观察 `memory.commit.base` 是否只在真实增长时抬线。
4. `mdRebuilds` 在交互小时可达 1.2–2.1 万次（`rows≈250–2000`），属流式正文的真实重建；
   本轮未改 Markdown 增量路径，避免影响渲染结果。

## 6. 复现

```
# 构建影子产物
pwsh -File build.ps1 -Dev -Fast -NoKill -NoElevate -OutDir artifacts\evidence\2026-12-28-perf\bin-after

# A/B：压低提交触发线与冷却，让回路在空载实例上可复现
$env:COAX_MEM_COMMIT_COMPACT_MB='128'; $env:COAX_MEM_COMPACT_INTERVAL_MS='5000'
$env:COAX_MEM_LOG_DIR=<dir>\logs; $env:COAX_MEM_LOG_INTERVAL_MS='20000'
$env:COAX_START_TRACE=<dir>\trace.log
<bin>\Coax.Desktop.exe --mock --cwd D:\SDK\COAX --exit-after 105

# 计数
(Get-Content <dir>\trace.log).Where({ $_ -match 'memory\.gc\.compact' }).Count
```
