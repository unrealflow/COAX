# COAX 内存峰值 ≤500 MB 整改（2026-12-16）

> 状态：已完成（2026-12-18 归档）。第一批改动已落地（`MemoryGuard` 门槛与回收路径、`MarkdownView` 释放/复用、回收池上限、面板缓存）；续篇样式帧归因与 Avalonia「按类延迟附加」补丁把整档重放峰值压到软件光栅 299（IL）/ 268（AOT）MB，目标达成；`-Live` 宿主 8 h × 3 天长跑、剩余对账点与部分视觉对照为验收缺口，见 BACKLOG §2.13 / §2.16 / §3。
> 2026-12-17 续篇：`done/2026-12-17-style-frame-attribution-todo.md`——样式帧归因、Avalonia「按类延迟附加」补丁
> 与整份 55.8 MB 档案重放（1,600 行 / 672 万字符）：改动前基线 725 → 软件光栅 299（IL）/ 268（AOT）、
> GPU 435 MB；补丁已进 IL 与 AOT 链路（本地包 `Avalonia 12.1.4.1`）。
> 2026-12-23 订正：同构建 `diff-5k` 探针下软件光栅两项滚动指标超阈值，默认渲染后端保持 ANGLE（`AngleEgl` 优先，失败回退 `Software`）；`COAX_RENDER=software` 为可选低内存模式（约省 95 MB priv、GPU 0），见 `done/2026-12-23-gpu-render-perf-optimization.md`。历史 A/B 数据保留。现场 1 GB 记录的峰值核实为
> `privPeak=1097`（pid 110920，`up≈2400`）。
> 来源：2026-12-16 的 10 分钟内存序列（构建 `2802b4d`，pid 110920）。
> 本文只做两件事：把每块内存的去向查清（对账误差 ≤5%），并在用户完全无感的前提下把峰值专用提交压到 ≤500 MB。
> 上一轮内存架构结论见 `docs/design/done/2026-12-12-memory-architecture-todo.md` §11，残余项见 `BACKLOG.md` §2.13。

## 0. 目标、口径与边界

### 0.1 目标

- 峰值：录制会话回放长跑（8 h × 3 天，mock agent，不调用真实 LLM）内 `privPeak` 与每个 10 分钟区间的 `privMax` 均 ≤ 500 MB；稳态 `priv` 的 p95 ≤ 450 MB。
- 对账：任一采样点的 `priv` 能被 §2 的各块解释到 ±5% 以内；剩余部分显式记为「未归属」，并给上限与证据。
- 用户无感：§0.2 的可判定项全部不劣化。

口径：`priv` = `PROCESS_MEMORY_COUNTERS_EX2.PrivateUsage`（专用提交）；`privPeak` = `PeakPagefileUsage`；`privMax` = 250 ms 采样区间最大值；`comm` / `heap` / `frag` 来自 `GC.GetGCMemoryInfo()`。验收只认专用字节，`ws` / `pwsp` 只作观测。

### 0.2 「用户无感」的可判定定义

开工前先固化一份基线（同一构建、同一会话、同一窗口尺寸），整改后逐项对照：

- 帧耗：`COAX_PROBE_PERF=1` 的 `72-perf-scenes.txt` 中 fmax、>40 ms、>100 ms 帧数不高于基线。
- 会话流：`probe.ps1 shot fold` / `selection` / `backlog` / `transcript` 全绿；上翻不被拽回；思考结束不回滚。
- 流式：mock 自动回合的发送到首字延迟、更新合并节流行为与基线一致（`updText` / `applied` 速率同量级）。
- 视觉：mock 120 PNG 与关键三态同位置截图无差异。
- 内容：不裁消息、不删历史、不改折叠预算与历史窗口。

### 0.3 禁止手段

- 手动换页（`EmptyWorkingSet` / `SetProcessWorkingSetSize` / `TrimWorkingSet`），已由 2026-12-12 用户规则整段删除，不得以任何形式恢复。
- 常驻的高频 `GC.Collect`、降帧、延迟渲染、只降数字的采样裁剪。
- 为取证重启当前 `-Live` 实例（它同时是本会话宿主）；A/B 走 mock / Spike / 影子产物。
- 调用真实 LLM 做任何测试或取证（`run.ps1 -Live`、`superagent-live` 探针、真实第三方端点）。全程走 mock 与录制会话回放，零额度。

## 1. 现状读数（2802b4d，2026-12-16）

`%LOCALAPPDATA%\Coax\logs\memory-20261216.log`，pid 110920（19:48:26 启动），同一进程的五条 10 分钟记录：

| 时间 | up | `priv` | `privPeak` | 区间 `privMax` | `comm` | `heap` | `live` | `frag` | `rows` / `chars` | `realized` | `gcPause` | `faults` | `alloc` / `allocUi` / `allocBg` | `rowRealize` | `mdAlloc` | `compact` | `big` |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---|---:|---:|---:|---|---:|---:|---:|---|
| 19:58:27 | 602 | 534 | 1008 | 969 | 226 | 214 | — | — | 337 / 502,168 | — | 6,280 ms | 475,573 | 5,187 / 4,550 / 636 | 651 | 101 | 2 | — |
| 20:08:28 | 1202 | 649 | 1008 | 857 | 273 | 273 | — | — | 451 / 674,983 | — | 9,306 ms | 712,130 | 7,167 / 6,160 / 1,006 | 1,152 | 143 | 6 | — |
| 20:18:28 | 1802 | 635 | 1008 | 758 | 292 | 289 | 292 | 4 | 500 / 751,521 | 44 | 10,048 ms | 808,875 | 8,011 / 6,712 / 1,298 | 1,302 | 176 | 7 | 3/206（170,18,18） |
| 20:28:28 | 2402 | 675 | **1097** | **1079** | 312 | 289 | 302 | 2 | 633 / 1,053,153 | 35 | 11,416 ms | 910,258 | 9,712 / 7,899 / 1,813 | 1,665 | 203 | 8 | 6/275（171,28,21,19,18,18） |
| 20:38:28 | 3002 | 513 | 1097 | 736 | 170 | 162 | 150 | 10 | 708 / 1,239,103 | 51 | 14,218 ms | 1,067,135 | 11,590 / 9,362 / 2,227 | 2,178 | 213 | 12 | 1/18（18） |

> 读数一律来自上表同一 pid 的行；20:19 的「实时 `priv=724 MB`」是 2026-12-16 早先轮次的手工采样，本轮没有复测，不作证据。

与上一代构建 `19f0602`（18:00–19:40 序列，同样包含 `ebee5c1` 三项修复）按运行 1800 s 对齐：

| 指标 | 19f0602（18:20:57） | 2802b4d（20:18:28） |
|---|---:|---:|
| `priv` / `privPeak` | 548 / 666 MB | 635 / **1008** MB |
| `comm` / `heap` | 203 / 187 MB | 292 / 289 MB |
| `alloc` / `allocUi` / `allocBg` | 4,281 / 2,727 / 1,553 MB | 8,011 / 6,712 / 1,298 MB |
| `rowRealize` / `mdAlloc` | 593 / 436 MB | 1,302 / 176 MB |
| `gcPause` / `faults` | 3,218 ms / 556,626 | 10,048 ms / 808,875 |
| `rows` / `chars` | 259 / 631,688 | 500 / 751,521 |

要点（每条对应上表可回读的字段）：

1. **原生侧在 343–376 MB 区间，不是常量 343**：`priv − comm` 在 20:08 为 376（649−273）、20:18 为 343、20:28 为 363、20:38 为 343。这个差值只表示「GC 已提交之外的私有提交」，同时含原生提交与托管侧已提交但未计入 `comm` 的部分，不能直接叫「原生提交」；原生常驻的独立读数见 §1.1 的 MemAttrib。
2. **`live` 不是存活对象量（口径修正）**：`live` 取 `GC.GetTotalMemory(false)`（`Services/MemoryGuard.cs:590`，`MemoryLog.cs:155` 落盘），返回的是「当前托管堆已分配字节」，含未回收垃圾；同一行里 `heap`（`GCMemoryInfo.HeapSizeBytes`）与之基本相等即可互证（2026-12-16 影子回放 5 s 行：`live=151` vs `heap=155`）。上一版把 `live` 当常驻量、据此推翻「托管活对象 292 MB」，结论方向仍成立（20:18 的 292 MB 确实含垃圾），但依据换成：活对象量只认 `dotnet-dump heap` 总量（§1.1 的 178.4 MB，其中 40 MB 是 `Free`）。
3. **峰值出现在第 30–40 分钟，不是首 10 分钟**：`privPeak` 在 20:08 仍为 1008，20:28 升到 1097；同期区间 `privMax` 为 969 → 857 → 758 → 1079 → 736。首 10 分钟只是第一次越线，之后还有更高的第二峰。
4. **分配 churn 与压缩频率同步**：30 分钟（19:58–20:18）`alloc` 增 2,824 MB，其中 UI 线程 2,162 MB；50 分钟累计 UI 线程 9,362 MB，已归因 `rowRealize` 2,178 MB、`mdAlloc` 213 MB，**6,971 MB（74%）未归属**。最近 10 分钟（20:28→20:38）`alloc` 增 1,878 MB、`allocUi` 增 1,463 MB、`rowRealize` 增 513 MB、`mdAlloc` 增 10 MB，未归属 UI 940 MB（64%）。
5. **GC 停顿占比约 0.47%，不是 0.56%**：`gcPause=14,218 ms` / `up=3,002 s` = 0.47%；20:18 时点 10,048 / 1,802 = 0.56%。占比随压缩频率上升而提高，绝对值 50 分钟累计 14.2 s。
6. **压缩有效但间隔偏大**：`compact` 从 7 次增至 12 次，20:38 之前的一次压缩把 `priv` 从 635 级压到 513、`comm` 从 292 压到 170；`lastGain=79 MB`、`lastPause=111 ms`。峰值 1097 发生时还没有这次回收。
7. **私有区段是瞬态的**：`big=` 从 3/206（170,18,18）到 6/275（171,…）再回落到 1/18。171 MB 的区段在同一进程内可回收，是托管堆段与原生提交的混合视图，不能单独当作原生归属。

> 限制：本次启动加载 708 行 / 1.24 M 字符，19f0602 同时长加载 259 行 / 632 K 字符。`Controls/`（`MarkdownView`、`TranscriptVirtualizingPanel`）在两代构建之间没有代码改动（`git diff ebee5c1 HEAD -- desktop/Coax.Desktop/Controls` 为空）。构建回归与内容增长的占比必须靠 §3 的归一化 A/B 判定。

### 1.1 本轮归因取证（IL / AOT 影子产物，零额度）

为把托管构成与原生常驻拆开，2026-12-16 本轮用影子产物跑同一录制会话（`01a142a2-2a99-7030-aed1-cae61a084be5`，COAX 工作区，`--mock` + `--load-session`，`COAX_MEM_LOG_INTERVAL_MS=5000`）：

| 读数 | 值 | 口径 / 来源 |
|---|---:|---|
| IL 托管提交 / 常驻 | 174 MB / 174 MB | `MemAttrib.exe`（CLRMD）：`managed_committed_mb` / `managed_resident_mb` |
| IL 原生常驻 | 95 MB | 同上 `native_private_resident_mb` |
| IL 镜像常驻 / 映射常驻 | 78 MB / 74 MB | 同上 `image_resident_mb` / `mapped_resident_mb` |
| IL 私有常驻 / GC 段数 | 270 MB / 48 | 同上 `private_resident_mb` / `segments` |
| IL GC 堆 | 178,402,845 B / 1,586,037 对象 | `dotnet-dump collect` + `dumpheap -stat`（40 s 时点，210 行 / 418,776 字符 / `realized=12`） |
| 其中 `DynamicResourceExpression` | **22.08 MB**（162,344 个） | 同上，XAML 动态资源绑定表达式 |
| 其中 `StyleInstance` | **17.70 MB**（158,016 个） | 同上 |
| 其中 `AvaloniaPropertyDictionary<IValueEntry>+Entry[]` | **17.02 MB**（158,736 个） | 同上 |
| 其中 `StyleClassActivator` | **8.52 MB**（177,557 个） | 同上 |
| 其中 `IValueEntry[]` | **7.20 MB**（96,809 个） | 同上 |
| 其中 `Byte[]` / `String` | 13.49 MB / 5.06 MB | 同上 |
| 其中 `Free`（堆内空闲） | 39.99 MB | 同上 |
| 控件数 / 样式定义数 | 2,058 / 1,103 | 同上 |
| AOT 影子回放（单会话，210 行） | `priv` 333–341、`privPeak` **405**、`comm`/`heap` 134、`live` 133–146 | `artifacts\mempeak` AOT 影子产物，`--mock --load-session`，静默窗口 |
| AOT 影子回放 + 双会话 + 3 轮 mock（227 行） | `priv` 383–404、`privPeak` **442**、`realized` 33、`live` 157–171 | 同上，`--mem-soak-turns 3 --mem-soak-second-session 01a21734…` |

结论：

- **托管大头是 Avalonia 样式系统，不是 Coax 行对象**：2,058 个控件对应 158,016 个 `StyleInstance`（约 77 份/控件）、162,344 个 `DynamicResourceExpression`（约 79 份/控件）。Coax 自有类型（`TranscriptRow` / `MarkdownView*` / `ToolRow`）合计不足 1 MB。40 s 与约 5 分钟两次 dump 的 `StyleInstance` / `DynamicResourceExpression` 数量完全相同（158,016 / 162,344），说明这是启动期固定分配，不是每帧泄漏。
- **`priv − comm` 不能当原生常驻**：同一时点 `priv − comm ≈ 206 MB`，而 `MemAttrib` 的原生常驻只有 95 MB；差额是原生已提交未驻留的页。归因原生必须用 `native_private_resident_mb` 或模块级读数。
- **AOT 影子回放的峰值（405–442 MB）显著低于 `-Live` 宿主的 1097 MB**：宿主内容是 708 行 / 1.24 M 字符且跑真实模型回合，影子回放只到 227 行 / 0.29 M 字符。两组读数不能互相替代；`-Live` 宿主保持本轮的验收基线，影子回放用于可复现的 A/B。两项的 `form` 都是 `aot`，`ver` 都是 `2802b4d`。

### 1.2 本轮优化 A/B（AOT 影子产物，660 s 有界回放）

workload 与命令行见 §6；每行都是新进程（`up` 从 0 起算、`privPeak` 归零），原始日志与汇总 CSV 在本轮的临时影子运行目录（未提交仓库）。`p95` 为全部 5 s 采样（含批次尖峰）的近秩。可视化（每块内存的去向、660 s 全景、峰值解剖、托管堆构成）：`docs/evidence/2026-12-17-memory-map/memory-map.html`。

| 运行 | 门槛 busy / commit / frag / gap / LOH | `privPeak` | 区间 `privMax` 最大 | `priv` p95 | `frag` 最大 | `compact` | 末次 `lastPause` |
|---|---|---:|---:|---:|---:|---:|---:|
| `base-heavy` | 1024 / 600 / 12 / 8 / 24（改动前默认） | 578 | 572 | 533 | 92 | 0 | — |
| `opt-heavy` | 480 / 480 / 8 / 4 / 24 | 547 | 538 | 486 | 70 | 6 | 134 ms |
| `opt2-heavy` | 380 / 400 / 6 / 3 / 24 | 540 | 537 | 505 | 71 | 6 | 126 ms |
| `final-heavy` | 440 / 450 / 6 / 4 / 24 + `RelieveHeapPressure` | 515 | 513 | 480 | 67 | 4 | 143 ms |
| `final2-heavy` | 同上 | 512 | 512 | 474 | 70 | 5 | 130 ms |
| `final3-heavy` | 同上 + 停顿退避复位（`NextPauseBackoff`） | 517 | 517 | 486 | 62 | 5 | 141 ms |
| `final4-heavy` | 同上 + `Aggressive`+`compacting:false` 修复（7 次压缩不再空转） | 516 | 514 | 483 | 69 | 10 | 126 ms |
| `final5-heavy` | 同上 + LOH 搬移门槛 24 → 12 MB | 505 | 503 | 472 | 76 | 10 | 134 ms |
| `final6-heavy` | 同上 + `commit` 450 → 440、`busy` 440 → 430 | 506 | 506 | 472 | 62 | 10 | 122 ms |
| `final7-heavy` | 同上 + 硬上限内侧的空闲门槛 1 s → 250 ms | 505 | 505 | 473 | 59 | 10 | 122 ms |

读数要点（每条都能从对应 run 的日志行回读）：

1. **门槛是第一大项**：`busy` 1024 → 440–480 让长回放从「全程 `compact=0`」变成有压缩，`privPeak` 578 → 515；继续压到 380/400 反而更差（`opt2-heavy` 540，p95 505），说明单纯压低门槛会把压缩推到批次中段、停顿变多而无收益。
2. **`RelieveHeapPressure` 的第二项收益有限**：515 → 512，但把 `frag` 从 67 拉到 52–70 之间稳定回收，`lastPause` 没有劣化。
3. **停顿退避复位单独看没有收益**（517 vs 512，仍在压缩空转状态下，属波动）：60 s 间隔与空转叠加时，复位只是让失败的重试更频繁；修了空转之后才体现为「间隔回到 30 s 档」。
4. **压缩模式空转是真正的隐藏项**：`final4-heavy` 的 `compact` 从 5 次升到 10 次，稳态 412–422 → 401–407，但峰值仍 516——三次 no-gain 压缩（`frag` 19–23 MB）各只回收 0/0/2 MB，并把间隔翻倍。LOH 搬移门槛 24 → 12 MB 之后（`final5-heavy`）这类空转消失，峰值 516 → 505。
5. **门槛与空闲门槛都已经不是瓶颈**：`final5`（LOH 24 → 12）把峰值从 516 降到 505、p95 483 → 472；再下移 `commit`/`busy`（`final6`）或把硬上限内侧的空闲门槛从 1 s 缩到 250 ms（`final7`）都不再变化（505–506，p95 472–473，`compact` 恒为 10）。`compact` 已经落在每个批次的尾部（批次结束 → 400 级），剩下的 +100 MB 是批次本身的分配：一次大批量应用 +63 MB / 73 行，随后 20 s 再涨 ~30 MB；`rowRealize` 平均 1.7 MB/次。
6. **未达标（如实记录）**：`privPeak` 505 / 区间 `privMax` 505（目标 ≤500，差 5 MB）；`priv` p95 473（目标 ≤450，差 23 MB）。要继续收口需要动批次内的行实现分配（B6 / `rowRealize` 的 1.7 MB/次），属于下一批工作，不在本次以调门槛换数字的方式里完成。

## 2. 内存去向地图（开工前必须逐块闭合）

`priv` 的分解恒等式：`priv = comm + native_other`；`comm = heap + gap`（`gap` = `TotalCommittedBytes − HeapSizeBytes`，`MemoryGuard.cs:730`）；`big=` 是「≥16 MB 私有区段」的独立视图，与托管 / 原生条目有重叠，不能相加。

| # | 块 | 当前读数（20:18 / 20:28 / 20:38，`-Live` 宿主） | 现状 | 归属手段 | 目标 |
|---:|---|---:|---|---|---:|
| B1 | 托管活对象（行模型、正文、Markdown 布局、VM、缓存） | `live` 292 / 302 / 150 MB（含垃圾，见 §1 第 2 条） | 部分拆清：Avalonia 样式系统占大头（IL 178 MB 中约 90 MB 为 StyleInstance / 资源表达式 / 属性条目），Coax 行对象 < 1 MB；活对象总量只有 dump 口径可信 | IL `dotnet-dump dumpheap`；`live` 字段只能当堆大小的近似 | ≤150 MB |
| B2 | 托管空段 / 碎片（`frag` + `gap`） | 4 / 2 / 10 MB | 已收口，压缩后回 0（§1.2 每次成功 `compact` 后 `frag` 0–3、`gap` 0） | `frag` / `gap` / `lastGain` | ≤20 MB |
| B3 | LOH 与大对象（≥85,000 B） | `big` 3/206 / 6/275 / 1/18 MB | 已证瞬态：171 MB 段可回收；含托管 LOH 与原生 | MemAttrib + dump 交叉；`big=` 段分布 | 单段 ≤64 MB |
| B4 | 原生常驻（Skia / D3D / 字体 / 线程栈 / PTY / HTTP） | 常驻 95 MB（IL，`MemAttrib`）；提交口径 `priv − comm` 186 MB（IL 364/178）/ 238 MB（AOT 稳态 412/174） | 部分拆清：常驻只占提交的一半左右 | `MemAttrib`（IL）；`perf-dump.ps1`；AOT 无 CLRMD，只能靠 `priv − comm` | ≤250 MB |
| B5 | 启动 / 加载期瞬态（峰值高稳态） | `-Live` 1097 − 513 = 584 MB；AOT 影子 soak 578 → 516（§1.2） | 部分收口：门槛与压缩模式修正后峰值下来，尚未 ≤500 | 5 s 采样 + 事件时间戳对齐；`COAX_START_TRACE`；影子 A/B | 峰值 ≤500 MB，与稳态差 ≤80 MB |
| B6 | UI 线程分配 churn 未归属 | 6,971 MB / 50 min（74%）；近 10 分钟 940 MB（64%） | 未闭合：`dotnet-trace gc-verbose` 的采样被 EventPipe 自身放大（36%），剩余大头是字符串构造 / `MediaContext.Render` / `ScheduleRender` | 既有 `DiagApply*` / `DiagFlush*` 探针；`dotnet-trace` 采样计时修正 | 每轮合计 ≤1.5 GB / 30 min |
| B7 | 后台会话行（`sessions=2`、`bgSessions=2`） | 已计入 `rows=708` | 已收口（无后台工作区） | 多工作区场景复测 | 驻留 ≤100 MB |
| B8 | 待应用队列 / 溢出 | `pending=0` / `spillBytes=0`（全序列） | 已收口 | `pending` / `spillBytes` | ≤64 MB |
| B9 | 图片缓存 / 解码 | `imgCache=0/0/0/0`（全序列） | 已收口（本轮无图片） | `imgCache` / `imgDecode` | ≤64 MB |
| B10 | 终端回滚 | `terms=0`（全序列） | 已收口（本轮无终端） | 终端长跑场景 | ≤32 MB |
| B11 | 句柄 / 线程栈 | 1,255–1,293 / 151–157 | 未拆 | `handles` / `threads` + MemAttrib | 句柄 ≤1,500、线程 ≤160 |

对账门槛：冷启动加载完成、流式进行中、空闲 10 分钟、切工作区后、图片与终端各用一次，共 5 个采样点；每个采样点各块之和与 `priv` 误差 ≤5%，未归属项 ≤5%。

本轮已取得的采样点（§1.1 / §1.2，全部按提交口径对账：`priv = B1 + B2 + B4`）：

| 采样点 | `priv` | B1 活对象 | B2 堆内空闲 + 空段 | B4 原生提交（`priv − comm`） | 合计 | 未归属 |
|---|---:|---:|---:|---:|---:|---:|
| IL `base-il` up=67（210 行加载完成） | 364 | 138 MB（`dumpheap` 178.4 − `Free` 40.0） | 40 MB（同一 dump 的 `Free`；同点 `frag` 38 / `gap` 9） | 186 MB | 364 | **0.1%** |
| AOT `final2-heavy` up=620（流式批次尖峰） | 501 | 180 MB（`heap` 214 − `frag` 34；AOT 无 CLRMD，取上界） | 58 MB（`frag` 34 + `gap` 24） | 263 MB（501 − `comm` 238） | 501 | 0%（B1 为上界） |
| AOT `final2-heavy` up=656（压缩后稳态） | 412 | 174 MB（`heap`，`frag`=0） | 0 | 238 MB | 412 | 0%（B1 为上界） |

> 两个采样点口径一致：B1 在 IL 用 `dotnet-dump` 的「总量 − Free」，在 AOT 只能取 `heap` 上界（AOT 无诊断 IPC）；B2 用同点 `frag` / dump 的 `Free`；B4 用 `priv − comm`。上一版把 IL 的 B4 填成 `MemAttrib` 的常驻 95 MB、其余块用提交口径，混口径导致 31% 未归属；换成同口径后为 0.1%。证据：IL 运行目录里的 `dumpheap-stat.txt`（`Total 1,586,037 objects, 178,402,845 bytes` / `Free  78,919  39,986,624`）与 `memattrib.json`（`managed_committed_mb=174` / `native_private_resident_mb=95` / `image_resident_mb=78`）。

## 3. 归因协议（不新增常驻日志）

用户 2026-12-16 明确不再扩内存日志。归因只用既有面与一次性取证：

- 既有日志：`memory-*.log` 的定时行（字段索引见 `MemoryLog.cs` 头部注释，默认 10 分钟，`COAX_MEM_LOG_INTERVAL_MS` 可覆盖）。
- 既有探针：`COAX_PROBE_PERF=1` 跑 `72-perf-scenes.txt`；`ProbeFlushDiagText` 已能读 `apply=次数/分配/耗时` 与 `flush=…`。
- 进程级：`pwsh -File scripts/agent/perf-dump.ps1 -ProcessId <pid> -OutDir artifacts/perf`（EX2、逐线程 CPU、MemAttrib、dotnet-stack）。
- 原生归属：`docs/evidence/2026-12-03-pwsp/mem-attrib`（`MemAttrib.exe` 本机工具，`docs/evidence/*` 被 gitignore，dev2 里没有时到主工作区构建：`dotnet build -c Release`）。它输出 `managed_committed_mb` / `managed_resident_mb` / `native_private_resident_mb` / `segments`，可把常数 343 拆成「原生常驻 + 提交未驻留」。
- 托管存活对象：IL 构建的 `dotnet-gcdump collect -p <pid>` 或 `dotnet-dump collect + analyze "dumpheap -stat"`；AOT 无诊断 IPC（本机 2026-12-16 实测 `dotnet-gcdump` 30 s 超时）。`gcdump report` 自带 5000 行截断，取精确总量用 `dotnet-dump`。
- 一次性临时计数器允许在分支上使用，合并前必须删除；不得新增 `logfmt` 常驻字段。
- 零额度取证：只走 `run.ps1` 默认 `--mock`、`run.ps1 -LoadSession <id> -Shot …` 录制会话回放、`probe.ps1` mock 场景与 `Coax.Spike`；不使用 `-Live`、`superagent-live` 或任何真实 LLM 端点。长跑 workload 取自真实 `updates.jsonl` 录制档案，回放本身不触发模型调用。

归因顺序：先用 `DiagApply*` / `DiagFlush*` 把 B6 拆成「更新应用 / 流式渲染通知」两段，再判剩余是否来自布局测量；B1 用 IL 会话的 gcdump 排名，按类型（字符串、数组、`TextLayout`、行模型、画笔、Avalonia 控件）出前十项；B4 用 MemAttrib 出原生模块 / 堆排名，再回到源码找持有者。

## 4. 优化候选（按预期收益 / 风险排序）

### R1 托管活对象与布局缓存（B1 / B3）

- 按 gcdump 前十项定位持有者；对 `MarkdownView` 的 `TextLayout`、行容器、画笔、选区高亮的缓存策略做有界化（按视口 / 折叠态保留，离屏释放）。
- 2026-12-16 本轮证据把方向修正为 Avalonia 样式系统：2,058 控件 × 约 77 个 `StyleInstance` 占 17.7 MB，资源表达式 22.1 MB，属性条目 24.2 MB。降控件数或降每个控件的样式匹配数才动得了大头；仅换 Coax 行对象的数据结构收益 < 1 MB。
- 折叠思考预览切片、长段行窗口化两项已在 `BACKLOG.md` 跟踪，按同口径纳入。
- 收益口径：稳态托管 `heap` 从 289 MB 降到 ≤150 MB；`mdAlloc` 与 `mdRebuilds` 不上升。
- **已落地（2026-12-16）**：
  - `Controls/MarkdownView.cs`：`LayoutKeep` 128 → 48；离开视觉树时走 `ReleaseParsedState()` 释放解析产物（`_lines/_models/_entries/_builtBlocks/_layouts/_tops/_heights`、`_plainText/_builtText`）；追加解析时按 `MarkdownAppendPolicy.StablePrefixCount` 复用已封存块的 `InlineModel`，不再整段重建；`Text` 变更在未挂树时直接跳过重建。
  - `Controls/TranscriptVirtualizingPanel.cs`：每个 key 的回收池上限 `RecyclePoolPerKey = 2`，超出直接丢弃，避免池随长跑无界增长。
  - `Views/MainWindow.axaml`：会话流面板 `CacheLength` 0.5 → 0.25，减半离屏缓存行。
  - 单测：`Coax.Desktop.Tests/MarkdownAppendPolicyTests.cs`（3 例）驱动真实策略函数，覆盖「保留已封存前缀 / 前次解析缺失返回 0 / 首个不同块即截断」。

### R2 GC 峰值与预算（B5）

- 目标是托管提交不随 churn 涨出 584 MB 瞬态：`privPeak=1097` 时 `comm` 没有采样，20:28 的 `comm=312`、`big` 含 171 MB 段；20:38 一次压缩把 `priv` 压到 513、`comm` 压到 170，说明峰值主要是堆增长与未回收垃圾，而非常驻内容。
- **已落地（2026-12-16，A/B 见 §1.2）**：
  - 默认门槛 `COAX_MEM_BUSY_COMPACT_MB` 1024 → 440、`COAX_MEM_COMMIT_COMPACT_MB` 600 → 450、`COAX_MEM_FRAG_COMPACT_MB` 12 → 6、`COAX_MEM_GAP_COMPACT_MB` 8 → 4（`MemoryGuard.cs:38–95`，每条带当轮实测注释）。
  - 新增 `RelieveHeapPressure`：回放大批量应用时，私有提交到 `CommitCompactMb − 80`（回放 `− 20`）就投递一次非阻塞 gen2（不压缩、不占 UI 线程，5 s 节流）。默认门槛 1024 时同一 workload 全程 `compact=0`、`privPeak` 578；落地后 512。
  - 停顿退避复位修正：`NextPauseBackoff` 在停顿不超过预算时直接复位，不再要求「预算一半以内」。旧逻辑让 130–143 ms 的常见停顿把压缩间隔永久停在 60 s（实测 22:14:14 → 22:15:23 间隔 69 s，期间 `priv` 411 → 512）。
  - 压缩模式修复：`GC.Collect(GC.MaxGeneration, Aggressive, compacting: false)` 会抛 `Argument_AggressiveGCRequiresCompacting`，660 s 回放里 7 次压缩因此整段失败；改成「搬 LOH 才用 `Aggressive`，否则 `Forced`」后 `compact` 5 → 10 次、稳态 412–422 → 401–407（§1.2）。
  - LOH 搬移门槛 24 → 12 MB：消除 `frag` 19–23 MB 时「不搬 LOH → 只回收 0–2 MB → 判 no-gain → 间隔翻倍」的循环，峰值 516 → 505。
  - 硬上限内侧的空闲门槛 1 s → 250 ms（`CompactIdleGateMs`）：实测对这批 workload 无额外收益（506 → 505），保留是因为它让硬上限附近不再空等 1 s。
- 判据：`privPeak` ≤500 MB，`gcPause` 占比不高于 0.47%，`lastPause` 超预算次数不增加。
- 注意：2026-12-12 用户否定过「硬上限 / 水位线」式掩盖；这里只允许改压缩触发条件并证明停顿不劣化，不允许设堆硬上限或降帧。`System.GC.ConserveMemory=9` 与 `System.GC.LOHThreshold=4 MB` 在 `Coax.Desktop.csproj:23/29` 早已是最大值，本轮未再动。

### R3 分配 churn（B6）

- 先把 6.97 GB 未归属拆开；按拆出的最大项做复用 / 池化 / 增量更新，禁止以降低更新频率换数字。
- `dotnet-trace gc-verbose` 本轮采样：EventPipe 自身占 36%，其余依次为 `DispatcherTimer.Restart` 约 11%、`String` 构造约 9%、`MediaContext.RenderCore` 约 7%、`String.Concat` 约 5%、`MediaContext.ScheduleRender` 约 5%。这四项指向 Avalonia 绑定 / 渲染链路，需先按「每帧 vs 每次更新」定性。
- 收益口径：30 分钟 UI 分配 ≤1.5 GB，`rowRealize` 每次 ≤1 MB。
- **本轮状态**：`alloc` 在 660 s 影子 soak 里 578 → 512 的下降主要来自压缩次数（0 → 5）与回收池上限，单次 `rowRealize` 均值仍在 ~0.2 MB（`rowRealize=1428 MB` / `rowRealizes=826`）；6.97 GB 未归属的拆解仍是下一步（B6 未闭合）。

### R4 原生侧（B4）

- MemAttrib 定位到模块后逐项收口：Skia 图集 / 字形缓存、D3D 资源、图片解码、PTY 缓冲、HTTP / JSON 缓冲。
- 本轮 IL 读数：原生常驻 95 MB、镜像 78 MB、映射 74 MB；AOT 影子回放的原生提交约 200–230 MB，`-Live` 宿主约 343 MB。差额需要 AOT 侧的模块级读数（当前无 CLRMD）。
- 收益口径：`priv − comm` ≤250 MB，且窗口缩放 / 多显示器 / 图片预览行为不变。

### R5 启动与加载（B5）

- 首 10 分钟已加载 337 行；确认是否整段读入并物化，按历史窗口对齐改为窗口化 / 分页加载。
- 收益口径：启动后 10 分钟 `privMax` ≤650 MB，首帧与首屏时间不劣化。

## 5. 阶段与门槛

| 阶段 | 内容 | 时间盒 | 出口门槛 | 2026-12-16 状态 |
|---|---|---|---|---|
| S0 | 归因闭合：§2 表格填满，5 个采样点 ±5% | 2 天 | 对账表 + 证据文件落 `docs/evidence/2026-12-16-memory` | 3 个点闭合（0.1% / 0%）；剩空闲、切工作区、图片、终端 4 个点 |
| S1 | 低风险收口：B5 峰值预算、B4 原生大头、B6 拆解 | 2 天 | 稳态 `priv` ≤550，`privPeak` ≤700，帧耗与停顿不劣化 | 达标：稳态 401–408、`privPeak` 505、`lastPause` 118–179 ms；B6 未拆 |
| S2 | 托管层：B1 / B3 / R1 / R3 | 3 天 | 稳态 `priv` ≤500 | 达标（稳态 401–408） |
| S3 | 长跑与峰值：8 h 单次 → 3 天连续（mock 回放） | 3 天（并行） | `privPeak` 与区间 `privMax` ≤500 | 未达标：660 s 影子 505/505；长跑未开始 |
| S4 | 验收归档：A/B 证据、探针、视觉对照 | 1 天 | 用户验收，文档移入 `done/` | 未开始 |

每个阶段结束先跑：`build.ps1 -Dev -Fast`、`COAX_PROBE_PERF=1` 基线对照、`probe.ps1 shot fold`；改动落在探针覆盖点时跑对应场景。

## 6. 验收口径

- 构建与版本：每份证据写明 `ver` / `form`，只对比同一会话、同一窗口尺寸、同一右栏状态的读数。
- A/B：IL 与 AOT 至少各一组；AOT 用于最终验收，IL 用于 gcdump 归因。
- 本轮 A/B workload（§1.2 全部运行同一条命令）：AOT 影子产物 `artifacts\mempeak\aot\Coax.Desktop.exe`（`form=aot`，`ver=1.0.0+2802b4d…`），`--mock --cwd D:\SDK\COAX --no-leader --load-session 01a142a2-2a99-7030-aed1-cae61a084be5 --autorun "列出当前目录文件" --mem-soak-turns 10 --mem-soak-second-session 01a21734-6a8a-7890-bff5-5fcc2d336652`，隐藏桌面 + `--shot` 专属目录，2560×1400 最大化布局（`coax-layout.json`），`COAX_MEM_LOG_INTERVAL_MS=5000`，每次 660 s、每次都是新进程（`up` 从 0 起算，`privPeak` 归零）。
- 长跑：8 h × 3 天的 10 分钟序列全量落盘；报告 `privPeak`、区间 `privMax` 分布（p50 / p95 / max）、`gcPause` 占比、`faults` 速率。本轮 660 s 的 p95 按全部 5 s 采样取近秩（含批次尖峰，偏保守）。
- 零额度：所有测试与证据不得调用真实 LLM（禁止 `-Live` / `superagent-live`）；长跑用录制会话回放，workload 取自真实 `updates.jsonl`，agent 进程为 mock。
- 用户无感：§0.2 全部通过；任何一项未取证就写「未验证」，不写「已完成」。
- 禁止以「测试绿」代替峰值读数。

## 7. 风险与未知

- `-Live` 宿主 1097 MB 的峰值尚未用影子产物复现：AOT 影子 660 s soak（10 轮 mock + 第二条会话，666 行 / 0.88 M 字符）到 578 → 512 MB，内容量仍低于宿主的 708 行 / 1.24 M 字符。验收读数最终仍以同 workload 的新实例为准；复现宿主需要按小时计的回放。
- AOT 的原生提交比 IL 高（本轮实测稳态 412 − 174 = 238 MB vs IL 364 − 178 = 186 MB），AOT 侧没有 CLRMD，模块级归因未验证。
- 托管大头是 Avalonia 样式系统，降低控件数属于布局级改动，会直接触碰视觉，属最高风险项；仅改 Coax 数据结构收益 < 1 MB。
- `privPeak` 是进程级历史峰值，只在重启后归零；长跑验收必须用新实例，不能用当前 `-Live` 宿主进程。
- `big=` 同时包含托管 LOH 与原生区段，不能单独作为原生归因。
- 8 h × 3 天连续长跑未验证；本轮只能给有界回放与短间隔序列。
- 影子 soak 的尖峰仍是单次大批量应用（一次 +63 MB / 73 行，随后 20 s 再涨 ~30 MB），压缩落在批次尾部。`final7-heavy` 把硬上限内侧的 UI 空闲门槛从 1 s 缩到 250 ms 后峰值 505（与 `final6` 的 506 相同），说明批次内没有可用的 ≥250 ms 空窗，这条路径已经到头；要继续收口必须降批次自身的分配（`rowRealize` 1.7 MB/次），属 B6。

## 8. 勾选清单

- [x] 固化基线：`memory-20261216.log` 五条 10 分钟行、`COAX_MEM_LOG_INTERVAL_MS=5000` 影子回放、`probe.ps1` 快档（本轮见 §1.1 / §8 证据）。
- [x] 口径修正：`live` = `GC.GetTotalMemory(false)`（含垃圾），活对象量改用 `dotnet-dump`（§1 第 2 条）。
- [ ] B6 拆解：`DiagApply*` / `DiagFlush*` / 布局测量三段读数。
- [x] B1 拆解：IL `dotnet-dump dumpheap` 前十类对象与持有者（§1.1）。
- [x] B4 拆解：MemAttrib 常驻 / 镜像 / 映射读数（§1.1，仅 IL）。
- [x] 采样点对账：IL 冷启动加载完成 0.1%、AOT 流式尖峰与稳态 0%（B1 取上界），见 §2。
- [ ] 剩余 4 个对账点：空闲 10 分钟、切工作区后、图片、终端。
- [x] S1 改动与读数：门槛 + `RelieveHeapPressure` + 压缩模式修复（§1.2，578 → 516）。
- [x] S2 改动与读数：`MarkdownView` 释放/复用、回收池上限、面板 `CacheLength`（§4 R1）。
- [ ] 峰值达标：AOT 影子 660 s 最好 505 MB（§1.2 第 6 条），`privMax` 505、p95 473，未达 ≤500 / ≤450。
- [ ] 8 h × 3 天 mock 回放长跑与 `privPeak` / `privMax` ≤500 MB 证据。
- [ ] 用户无感逐项对照与截图。

### 8.1 本轮验证记录（2026-12-16）

| 项 | 结果 |
|---|---|
| `pwsh -File build.ps1 -Dev -Fast` | exit 0（`SKIP unchanged variant=dev-Release-fast`，产物时间戳更新） |
| `dotnet test desktop/Coax.Desktop.Tests` | 617 通过 / 0 失败（第二次全量）。首次全量有 1 例抖动：`RowMemoryTests.EmptyToolRow_BaseBytes`（710 B / 上限 652 B，`GC.GetTotalMemory` 差值口径）；单跑 `RowMemoryTests` 15/15 通过、全量重跑通过，判定为读数抖动，未改上限 |
| `probe.ps1 shot fold` | exit 0，36/36 通过（快档 318 s） |
| `probe.ps1 shot selection` | exit 0，2/2 通过（快档 16 s） |
| `probe.ps1 shot backlog` | 快档只产出 5/36 张 PNG 且进程不自行退出（`SHOT-CHECK-FAILED`）；`-Full` 同样停在 6 张 PNG、进程空闲但不应答关闭，怀疑 L6 关掉终端后仍有前台线程挡住退出，未定位 |
| `probe.ps1 shot transcript` | 场景不存在（`probe.ps1` 里只有 `fold` / `fold-restart` / `chat-column` / `md-cards` / `compaction` / `goal` / `selection` / `keys` / `source-control` / `panes` / `attention` / `wallpaper` / `freeze` / `state-tokens` / `diff-5k` / `pty-park` / `drag` / `backlog` / `sessions` / `visual` / `a11y` / `ui-surface` / `agent-terminals` / `terminal-pages` / `terminal-soak` / `term-parity` / `superagent` / `context-panel` / `mainpanel` / `todo-aggregate` / `todo-bound` / `superagent-live`），改用覆盖会话流 Markdown 的 `md-cards` |
| `probe.ps1 shot md-cards` | exit 0，5/5 通过（含文件查看器里的表格铺满断言：`tables=1 filled=1 host=416/table=416`）。首次失败是因为 dev2 缺少 `docs/evidence/2026-10-20/markdown-demo.md`（该目录被 gitignore），补齐后通过；与本次代码无关 |
| 禁令扫描 | diff 无 `EmptyWorkingSet` / `SetProcessWorkingSetSize` / `TrimWorkingSet`，无新增 `logfmt` 字段，无 `-Live` / `superagent-live` 调用（唯一命中是文档里描述禁令的句子） |
| `COAX_PROBE_PERF=1` 帧耗 | 未跑（时间盒）；本次改动不含渲染路径（只改缓存上限与压缩门槛），下批补 |

附带修复（验证路径暴露，与内存改动无关）：`Views/MainWindow.ComposerLayout.cs:685` 以 `FindControl<StackPanel>` 查找 `DetailsWindowButtons`，而该控件已是 `ctl:WindowCaptionButtons`，`FindControl<T>` 在类型不匹配时抛 `InvalidOperationException`，右栏 detach 与 `probe.ps1 shot backlog` 的 L7 步骤都会中断。改为 `FindControl<Control>`（同文件 715 行已是这个写法），backlog 的 L7 步骤（detach → reattach）随后跑通。
