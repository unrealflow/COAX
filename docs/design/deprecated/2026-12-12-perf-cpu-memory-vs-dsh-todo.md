# COAX 桌面端 CPU / 内存对照 DeepSeek Harness 桌面版（2026-12-12）与优化 TODO

> 状态：已废弃（2026-12-16 归档）。P0-1 / P0-2 / P0-5 / P1-1 已实现；P1-4 诊断导出落地（`scripts/agent/perf-dump.ps1`）；P0-3 / P1-2 / P1-5 并入 `done/2026-12-12-memory-architecture-todo.md`；P0-4 取证缺口与不做的项见 §7。

本轮由 agent 自行编译带 PDB 的开发版并启动取证。所有数值来自本机实时采样，未验证项在文末单列。

## 0. 测量口径

| 项 | COAX | DeepSeek Harness 桌面版 |
|---|---|---|
| 产物 | `build.ps1 -Dev -Fast -OutDir artifacts\perfdbg\bin`（Release、CoreCLR、保留 PDB） | 已安装的 Electron 应用 `C:\Users\Administrator\AppData\Local\Programs\DeepSeek Harness\DeepSeek Harness.exe` |
| 启动 | `run.ps1 -Dev -OutDir artifacts\perfdbg\bin [-Live] [-AutoRun …] [-LoadSession …]` | 用户已运行的实例（84656 + renderer 61216 + gpu 64036 + network 75704 + node-host 102508 + node 61392） |
| 机器 | i9-13900K，32 逻辑核；采样时系统进程数 577 | 同机 |
| 指标 | `GetProcessMemoryInfo(EX2)`：WS / pwsp(`PrivateWorkingSetSize`) / private commit；MemAttrib（先扫工作集后 attach CLRMD）；`dotnet-stack`、`dotnet-counters`、`COAX_START_TRACE`；`Process.GetCurrentProcess()` 单次耗时实测 | 同机同口径；JS 堆与 DOM 走 CDP（9333/9229） |
| 窗口状态 | 默认可见未聚焦；最小化态另测 | 窗口长期隐藏；对照时短暂 `SW_SHOWNOACTIVATE` 显示后恢复隐藏 |

PDB 验证：`dotnet-stack report -p <pid>` 能解析到 `Coax.Desktop.Services.MemoryGuard.WorkerLoop`、`Program.StartPipeServer` 等方法；MemAttrib 能列出托管类型与段数。

## 1. 结论

### 1.1 COAX 稳态空闲不高于 dsh

| 状态 | COAX 单进程 | dsh 全树 |
|---|---:|---:|
| 空闲 CPU（单核百分比） | 0.7–0.9 %（`coax-memory-guard` 占 0.6–0.9） | 0.2 %（隐藏）/ 0.9 %（可见稳态） |
| WS | 3.7–15 MB（换页后）/ 162–312 MB（活动后未换页） | 275–282 MB |
| pwsp | 2.0–5.9 MB（换页后）/ 103–177 MB | 141.7–143.5 MB |
| private commit | 268–485 MB | 794.7–803.3 MB |
| 线程 | 157–178（单进程） | 258（6 进程合计） |
| JS/托管堆 | 托管 65 MB（空/小会话）~238 MB（32 MB 会话） | JS 43.3 MB（renderer）+ 19.5 MB（main） |

COAX 在内存两项上都低于 dsh：换页把常驻压到个位数 MB，commit 也少约 310–527 MB。上一轮用户实例的 22.8 % 空闲 CPU 本轮没有复现（稳态 0.5–0.9 %），推测当时处在回合后的 GC/换页窗口或运行态动画，未验证。

### 1.2 COAX 明显更高的位置

1. **回合结束后 1–2 分钟的尾焰 CPU**：mock 回合结束后 0–30 s 为 13.9 % 单核，其中 `coax-memory-guard` 12.2 %；73 s 时 2.0 %；约 2 min 后回落到 0.9 %。dsh 无对应行为。
2. **后台常驻轮询**：MemoryGuard 250 ms 一跳；空闲 0.7–0.9 %，比 dsh 隐藏态 0.2 % 高 3.5–4.5 倍。开启 `COAX_START_TRACE` 后升至 2.0 %，多出的约 1.4 % 来自每秒一次的 `LogTick`。
3. **大会话回放**：32.56 MB `updates.jsonl` 回放前 10 s 95.1 % 单核、峰值 WS 449 MB / pwsp 365 MB / commit 541 MB；同一轮回放 18–28 s 降到 5.2 %。内存增长阶段从 trace 时间（t≈3 s 起）持续约 44 s。
4. **启动后动画期**：启动后 8–20 s 平均约 26 % 单核（12 s 后收敛到 0.7 %）。
5. **会话托管堆**：32 MB 会话 → gen2 239 MB、托管提交 238–250 MB（空/小会话基线 62–75 MB）。dsh 单个 6.9 KB 会话的 JS 堆 43 MB；两者文本量差 3 个数量级，不能直接当作同规模结论。

### 1.3 定位到的具体成本

- `Process.GetCurrentProcess().WorkingSet64` / `PrivateMemorySize64` 单次 **7.0 ms**（577 个进程的机器上），MemoryGuard 的 `LogTick`、`ReadSnapshot`、`TrimWorkingSet`、slope 采样都在调用它。`GetProcessMemoryInfo` 单次 0.002 ms，`GC.GetGCMemoryInfo` / `GetTotalAllocatedBytes` 约 0 ms。即：贵的是 BCL 的全系统进程枚举，内核计数器本身很便宜。
- 回合后 trace（约 90 s）：`memory.gc.finish` 2 次、`memory.gc.compact` 2 次（含一次 138 ms 压缩）、`memory.gc.maint` 3 次，另有 `memory.page.recover` 2 次。
- 换页强度：`memory.page reason=release pwsp=182->1 ws=317->5 faults=+4187`，一次把 317 MB 工作集压到 5 MB；随后的首个滚动事件在 7.9 s 后回填到 `ws=312`。`docs/design/2026-12-03-memory.md` 记录的恢复是「首次输入到布局 15–31 ms、渲染 46–47 ms」，说明换页换来的低常驻会在回填时一次性付费。
- 原生线程池：上一轮 AOT 实例 159 线程中 103 个 `nvwgf2umx.dll`、32 个 `av_libGLESv2.dll`（闲置等待），应用自有约 7 个。本轮 160+ 线程结构一致。这些线程由 NVIDIA UMD / ANGLE 创建，进程不可回收。
- CPI 采样（8 s，`dotnet-trace` SampleProfiler）：主线程热点在 `UNMANAGED_CODE_TIME`（8 ms 窗口内 672 次）与 Win32 `WndProc` / `Dispatcher.OnOSTimer`；MemoryGuard 线程热点落在 `System.Diagnostics.ProcessManager.GetProcessInfo`（21 次）、`get_PrivateMb`（14 次）、`Sample`（8 次），与 7 ms/次的 BCL 调用吻合。

### 1.4 专用字节（private commit）与常驻内存脱钩

口径：`GetProcessMemoryInfo(PROCESS_MEMORY_COUNTERS_EX2).PrivateUsage`，即任务管理器「内存(专用字节)」。它统计进程的私有已提交页，包含已被修剪 / 换出、但仍在提交记账里的页；WS 与 pwsp 只算常驻页。`SetProcessWorkingSetSize`（`TrimWorkingSet`）只能把常驻挪走，专用字节不会因此下降。1.1 表中的 private commit 一行就是这一列。

本轮实测（带 PDB 开发版，`artifacts\perfdbg\bin`，`--load-session 01a142a2-2a99-7030-aed1-cae61a084be5`，该会话目录 225.2 MB）：

| 时刻 | trace / 采样 | 专用字节 |
|---|---|---:|
| t≈10 s（首屏刚起） | `Get-Process` ws=428.0 MB threads=176 | 543.4 MB |
| t≈42 s | `memory.page reason=unfocused pwsp=267->0 ws=389->7 faults=+910 mb=491 comm=166 heap=165 frag=2 big=6/120 23,20,20,19` | 491 MB |
| 换页后 20 s | `Get-Process` ws=9.4 MB priv=490.1 MB | 490.1 MB |
| 后三次空闲换页（每 20 s） | `pwsp 8->0 / 10->0 / 6->0` | 491 → 492 → 494 → 496 MB |

- 常驻被压到个位数 MB 时，专用字节仍在 490 MB 以上；`pwsp=0` 的同一秒内 `mb=` 只涨不跌。
- 归属（同一实例）：托管提交 `comm=166` MB，其中 heap 165、frag 2、`gap=0`；≥16 MB 的原生私有提交区段 6 个共 120 MB（23,20,20,19 MB 等）；其余约 200 MB 分布在 <16 MB 的小区段（GC 4 MB 段不落进大区段桶）。MemAttrib 在换页态给出 ws=177 / pwsp=154 / managed_committed=166 / managed_resident=141 / native_private_resident=11 / segments=45，即托管提交基本有效（压缩收益有限），大头是已提交但非常驻的原生记账。
- 对照 dsh：全树专用字节 794.7–803.3 MB，而其 WS 只有 275–282 MB —— Electron 同样是提交记账远高于常驻，两者口径可比，COAX 该项仍低于 dsh（约 300–310 MB）。
- 用户观察的「长时间实际 agent 运行后专用字节升至 1 GB」本会话未复现。已有证据上界：历史 real 117.7 MB 会话回放 private 峰值 426–501 MB（修复前旧链路 721.6 MB，见 `docs/evidence/2026-12-02-soak/README.md`）；mock 长跑 6 轮 700 s 为 253–257 MB。1 GB 比这些上界高 2–4 倍，说明长跑另有一条持续增长通路，候选是逐会话运行时 / 终端滚动缓冲 / 工具输出缓冲未释放、GC 懒提交段不归还、原生大区段随回合累积；本会话未定位到具体一条，列为 P1-5 复现项。
- 口径规则（2026-12-12）：验收唯一标准是 **agent 运行时峰值专用字节**；`ws` / `pwsp` 只作观测，
  禁止用换页（`TrimWorkingSet`）压低常驻来改善数字。后续实测把 1 GB 复现为 976 → 1069 MB
  （`memory-20261212.log` 15:30 / 17:03），见 `2026-12-12-memory-architecture-todo.md` §0。

### 1.5 每小时内存记录（2026-12-12 已实现）

- 落点：`desktop/Coax.Desktop/Services/MemoryLog.cs`，由 `MemoryGuard` 的 250 ms 心跳每拍调用一次；未到期时只是一次 `Environment.TickCount64` 比较。
- 时机：进程启动只排期、不写首条；之后每满 1 小时写一行（不取整点）。系统休眠跨过多个间隔时从上次落盘重新排期，不补写。
- 落盘：`%LOCALAPPDATA%\Coax\logs\memory-yyyyMMdd.log`，一天一个文件，UTF-8 追加。
- 字段（制表符分隔，单位 MB）：`时间 ws= pwsp= priv= comm= heap= frag= gap= avail= faults=`；`priv` 是专用字节，`pwsp=NA` 表示系统取不到专用工作集。
- 口径：`priv` 的峰值是验收指标；`ws` / `pwsp` 只作观测，不参与验收。
- 保留：启动时与每次跨天扫一遍目录，删掉日期早于「今天 − 2 天」的 `memory-yyyyMMdd.log`，即保留今天、昨天、前天。
- 开关：默认常开；`COAX_MEM_LOG=0` 关闭，`COAX_MEM_LOG_DIR=<目录>` 换目录，`COAX_MEM_LOG_INTERVAL_MS=<毫秒>` 换间隔（取证用，钳在 1 s – 24 h）。
- 验证（`COAX_MEM_LOG_INTERVAL_MS=2000`、`COAX_MEM_LOG_DIR=%TEMP%\coax-memlog-check`，开发版 PID 71628）：
  - 启动 8 s 内写出 3 行，首行时间戳为启动 + 2 s，启动瞬间没有记录；
  - 目录里预置的 `memory-20261209.log` 被删，`memory-20261210.log`（前天）保留；
  - 默认配置（无环境覆盖）启动 10 s 后 `%LOCALAPPDATA%\Coax\logs` 尚未创建，符合「首条在启动满 1 小时」。
  - 样例行：`2026-12-12 12:03:37	ws=329	pwsp=248	priv=475	comm=198	heap=155	frag=2	gap=43	avail=22164	faults=306360`
- 用途：专用字节 / 常驻的小时级长期趋势；P1-5 的定点复现直接以它为数据源。

## 2. 优化 TODO

按收益/成本排序。每项都给验收口径；数值以本机同口径复测为准。

### 2.0 本轮落地索引

| 项 | 落点 | 状态 |
|---|---|---|
| P0-1 | `MemoryGuard.cs`：`_privateMb` / `_workingSetMb`、`Sample()` 缓存 EX2、`PrivateMb` / `WorkingSetMb` 只读缓存 | 已实现；`dotnet-stack` / CPU 待复测 |
| P0-2 | `MemoryGuard.cs`：`MaintenanceInterval` 10 s、`IdleMaintenanceMs=5000`、`AllocRateTriggerMbPerSec=8`、维护路径移除 `GC.WaitForPendingFinalizers()`、收尾 5 s 内不追加 gen2 | 已实现；回合后 CPU 待复测 |
| P0-5 | 并入 P0-1：`CommitCompactMb`（`COAX_MEM_COMMIT_COMPACT_MB`，默认 600）进入 `CompactDue`，`memory.tick` 增 `comm=` | 已实现；compact 收益待复测 |
| P0-3 | 先取证：`ViewModels/SessionArchive.cs`、`ViewModels/Rows.cs`、`Controls/TranscriptVirtualizingPanel.cs` | 待取证，未改消息模型 |
| P0-4 | 先取证：`Themes/CoaxControls.axaml`、`Views/MainWindow.axaml`、`Services/MotionPolicy.cs` | 代码层取证完成（2026-12-13）：骨架静态无动画、装饰循环已限 3 / 1 轮、无限循环只随运行态；启动 26 % 的归属待真实桌面埋点复测，未改节奏 |
| P1-1 | 删除手动换页：`MemoryGuard.cs` 去掉 `SetProcessWorkingSetSize` / `TrimWorkingSet*` / `MaybePage` / `MaybeEmergencyPage` / `RequestPage` / `PageRecoverAtTicks` 与 `COAX_MEM_*PAGE*`；`Trim(force)` 只投递 `RequestFinishCollect` | 已实现；全仓 `rg` 零调用，210/210 全绿 |

### P0-1 去掉 MemoryGuard 里的全系统进程枚举（含 P0-5 门闩）

- 现状：`Process.GetCurrentProcess().WorkingSet64` / `PrivateMemorySize64` 7.0 ms/次（577 进程），分布在 `LogTick`、`ReadSnapshot`、`TrimWorkingSet`、slope 采样。
- 做法：只读 `GetProcessMemoryInfo(EX2)` 已填的 `_pwspMb` 与新增缓存的 `WorkingSetSize` / `PrivateUsage` 字段；`Process` 仅保留一次启动期句柄（或彻底删除）。
- 落地（2026-12-12）：`Sample()` 同一次 EX2 调用写入 `_faults`、`_privateMb`、`_workingSetMb`；`PrivateMb` / `WorkingSetMb` 改为 `Volatile.Read`，全仓不再有 `Process.GetCurrentProcess().WorkingSet64` / `PrivateMemorySize64`。P0-5 的 commit 门闩合并到 `CompactDue`。
- 验收：空闲 `COAX_START_TRACE` 开启时 CPU ≤ 0.5 %（当前 2.0 %），关闭时 ≤ 0.3 %（当前 0.7–0.9 %）；`dotnet-stack` 采样中 `ProcessManager.GetProcessInfo` 归零。

### P0-2 回合后合并 GC / 终结器等待

- 现状：mock 回合结束后 0–30 s 13.9 % 单核，`coax-memory-guard` 12.2 %；73 s 仍 2.0 %；持续约 1–2 min。
- 做法：`MaybeMaintenanceCollect` 的触发条件收紧为真实分配速率（如 rate ≥ 8 MB/s）且空闲 ≥ 5 s；`GC.WaitForPendingFinalizers()` 移出守护线程（改在收尾/空闲窗口一次性执行）；`maybeMaintenance` 最小间隔 10–15 s，禁止连续 gen2。
- 落地（2026-12-12）：`MaintenanceInterval` 3 s → 10 s；新增 `IdleMaintenanceMs=5000`，维护回收要求 UI 空闲 ≥ 5 s；收尾 GC 后 5 s 内跳过维护回收；`AllocRateTriggerMbPerSec` 6 → 8；`MaybeMaintenanceCollect` 不再调用 `GC.WaitForPendingFinalizers()`，终结器等待只保留在 `ServicePending` 的收尾窗口。
- 验收：回合结束 10 s 内 CPU < 2 % 单核、30 s 内 < 1 %；`memory.gc.maint` 90 s 内 ≤ 1 次。

### P0-3 收敛会话托管堆（先取证后设计）

- 现状：32.56 MB `updates.jsonl` → gen2 239 MB、托管提交 238–250 MB；小会话 65 MB；基线（空态样式机制）约 60 MB。
- 落点文件：`ViewModels/SessionArchive.cs`（原始 JSON 与回放游标）、`ViewModels/Rows.cs`（行模型与文本持有）、`Controls/TranscriptVirtualizingPanel.cs`（可视窗口与回收）、`Views/MainWindow.Transcript*.cs`（逐行渲染）。
- 分片契约（设计前先定）：`SessionWindow { startIndex, endIndex, token }` 只覆盖可视区 ±2 屏；离屏行退化为 `(sessionPath, rowIndex)` 引用，按需重读 `updates.jsonl`；同一条文本在同一窗口内只保留一份字符串，行模型与渲染缓存共享引用。
- 先取证再改模型：同一 32 MB 会话回放，记录 gen2 `HeapSizeBytes` 峰值、`TotalCommittedBytes`、可视区行数与同屏文本重复份数；确认大头在「整段常驻」还是「字符串重复」后再拆消息模型。
- 验收：同一 32 MB 会话回放后 gen2 ≤ 120 MB、`dotnet-counters` `heap.size` 峰值 ≤ 150 MB；滚动回看时按需重建，不出现 >200 ms 卡顿。

### P0-4 启动动画按焦点/可见性降载（先取证后设计）

- 现状：启动后 8–20 s 约 26 % 单核；窗口不可见时同样跑完有限轮次。
- 落点文件：`Themes/CoaxControls.axaml`（入场 / 骨架 / 空态动画定义）、`Views/MainWindow.axaml`（`SidebarSkeleton`、`DetailsBodySkeleton`、空态块）、`Services/MotionPolicy.cs`（动画开关与时长）。
- 先取证：`COAX_START_TRACE=…` 启动后 8–20 s 记录 `ui.motion.*` / `render` 拍点，按 `Animation` 名称统计触发次数，确认 26 % 来自骨架循环、入场过渡还是壁纸重绘；未定位到具体动画名之前不改节奏。
- 设计方向：`MotionPolicy` 暴露 `WindowVisible` / `Focused`，隐藏态停在首帧、不推进有限轮次；可见态首屏 3 s 60 fps，其后 30 fps。
- 验收：后台启动（窗口最小化/隐藏）CPU ≤ 1 %；可见启动 8–20 s ≤ 8 %。
- 取证记录（2026-12-13，代码层）：
  - `Views/MainWindow.axaml` 的 `SidebarSkeleton` / `ChatSkeleton` / `DetailsBodySkeleton` / `DetailsTabSkeleton`
    都是静态占位（固定高度 / 宽度 + 主题底色），没有 `Style.Animations`。
  - `Themes/CoaxControls.axaml` 的装饰性循环已限定轮次：空态辉光 / 品牌标记 3 轮（2.4 s / 3.2 s），
    虚线环 1 轮（12 s），`statusPill.running` 光晕 3 轮（1.4 s）；全仓只剩两处无限循环——
    `Border.bead.running ctl|CoaxIcon`（1.4 s，工具运行态）与 `ctl|CoaxIcon.spin`（0.9 s，运行态图标），
    都只在回合 / 工具运行期间挂类，空闲启动不应命中。
  - 因此「启动 8–20 s 约 26 % 单核」不能归因到 XAML 动画；待查加载任务（`updates.idx` 首扫、壁纸 / 字体、
    QuickOpen 索引）。真实桌面复测前不改节奏，也不新增 `ui.motion` 埋点。

### P0-5（已并入 P0-1）把专用字节纳入预算与门闩

> 2026-12-12 合并：缓存与门闩都在 P0-1 落地，本节保留验收口径，不再单独排期。

- 现状：`MaybePage` / `MaybeMaintenanceCollect` 的忙碌门闩按 pwsp 判定（`COAX_MEM_BUSY_PAGE_MB=900`、`COAX_MEM_BUSY_COMPACT_MB=1024`），专用字节 490–543 MB 时门闩全开；换页把 pwsp 压到 0 也不会让专用字节回落。`PrivateMb` 每次仍走 `Process.GetCurrentProcess()`（7 ms），EX2 已经拿到的 `PrivateUsage` 没有缓存。
- 做法：`Sample()` 里缓存 `counters.PrivateUsage` / `counters.WorkingSetSize`，`PrivateMb` / `WorkingSetMb` 直接读缓存（与 P0-1 合并）；新增 commit 门闩（例如专用字节 > 600 MB 或净增 > 150 MB 才触发 compact/段归还），并把 `memory.tick` 的 `mb=`/`comm=` 纳入日常观察。
- 落地（2026-12-12）：`CompactDue` 增加 `snapshot.PrivateMb >= CommitCompactMb`（默认 600，`COAX_MEM_COMMIT_COMPACT_MB` 可覆盖）；`memory.tick` 增 `comm=`。
- 验收：compact 前后专用字节有可测下降（GC 段归还可 ≥ 50 MB），或明确记录「commit 不随换页下降」为设计决定并写进文档；空闲 `mb=` 不再单调上涨（当前约 0.1 MB/min）。

### P1-1 删除手动换页（规则变更，2026-12-12，已实现）

- 规则：禁止任何 `TrimWorkingSet` / `SetProcessWorkingSetSize` / `EmptyWorkingSet`，包括最小化、失焦、
  busy-highwater 与 release 分支；`MaybePage` 整段删除，`COAX_MEM_BUSY_PAGE_MB` /
  `COAX_MEM_EMERGENCY_*` 等换页开关一并移除。
- 依据：trim 后专用字节 491 → 496 MB 不降（§1.4）；可见窗口每 20 s 掉约 500 MB 常驻再回填，
  缺页 6k–16k/s，表现为 Chat 页卡顿（`2026-12-12-memory-architecture-todo.md` §0.1）。
- 落地（2026-12-12）：`Services/MemoryGuard.cs` 删除 `SetProcessWorkingSetSize` P/Invoke、`TrimWorkingSet`、
  `MaybePage`、`MaybeEmergencyPage`、`TrimWorkingSetNow`、`RequestPage`、`PageRecoverAtTicks` 与全部
  `COAX_MEM_*PAGE*` 常量；`WorkerLoop` 不再调用换页；`Trim(force)` 只投递 `RequestFinishCollect`；
  `_windowMinimized` 只作日志。`HibernationService` / `MainWindow.Lifecycle` / `TranscriptVirtualizingPanel`
  与 `HibernationTests` 同步删除工作集归还与分帧回填。
- 验收：`memory.page` 不再出现；`pwsp` 只作观测；**agent 运行时峰值专用字节是唯一门槛**，
  不得以换页或压低常驻的方式改善该数字。

### P1-2 回放/流式渲染分片

- 现状：32 MB 会话回放前 10 s 95.1 % 单核，整段 44 s；一次性整屏布局提交 59–66 MB 原生内存（历史结论）。
- 做法：按批（如 50 条/帧预算 8 ms）注入并用 `DispatcherTimer` 让出；文本塑形缓存按段落复用；回放对象直接构建可视切片。
- 验收：回放 CPU 峰值 ≤ 60 % 单核，UI 线程单帧 ≤ 100 ms，回放总时长不明显变长（±20 %）。

### P1-3 字体与映射内存

- 现状：映射 `LXGWWenKai-Light.ttf` 27.3 MB、`LXGWWenKai-Regular.ttf` 24.7 MB、`~FontCache-FontFace.dat` 16 MB、`icudtl.dat` 26 MB（均非常驻，但计入 commit / 映射）。
- 做法：默认 UI 字体改系统字体或子集化；只按需映射一个字重；评估 `icudtl.dat` 是否必要。
- 验收：进程映射总量下降 ≥ 50 MB，首屏文本渲染不变。

### P1-4 保留可诊断性

- 现状：AOT 发布剥离符号，上一轮只能看到 `Coax_Desktop+offset`；开发产物 PDB 完整。
- 做法：CI 留一份带 PDB 的构建；补一个 `--perf-dump`（线程名 + 逐线程 CPU + MemAttrib 摘要）入口；文档记录 `dotnet-stack` / `MemAttrib` 用法。
- 验收：任意运行实例 10 s 内能导出线程与内存归属。

### P1-5 定点复现长跑 commit 增长

- 现状：1 GB 只来自用户观察；本会话的 fresh 实例在 225 MB 会话上是 490–543 MB，且空闲仍缓慢上涨。
- 做法：用 `--mem-soak-turns` 叠加 `--mem-soak-second-session 01a21734-6a8a-7890-bff5-5fcc2d336652`（222.2 MB）并发载入两条大会话，跑 ≥ 15 min，逐秒记 EX2 `PrivateUsage` 与 trace `mb= comm= big=`；再叠 `probe.ps1 shot terminal-soak` 的终端滚动缓冲。
- 验收：给出专用字节随轮次 / 会话数的斜率（MB/min）和增长落点（`comm` 托管、`big` 大区段、小区段三者之一）；斜率 > 1 MB/min 时定位到具体持有者并加释放。

### P2-1 渲染后端与线程池

- 现状：`Win32PlatformOptions.RenderingMode = [AngleEgl, Software]`；NVIDIA UMD 自建 103 线程、ANGLE 32 线程。
- 做法：对比 `Software` / WGL / Vulkan 后端在空闲与回放下的 CPU/内存；确认 Avalonia 12 与驱动组合下的线程池是否可缩。此项收益不确定，先测后改。

### P2-2 同规模 A/B

- 现状：dsh 当前会话只有 6,897 字符 / 4,015 DOM 节点；COAX 用 32 MB 会话对照，量级不可比。
- 做法：在 dsh 中打开同规模长会话，复测 JS 堆、DOM 节点、pwsp 与回合后 CPU；再决定「会话驻留」是否真是 COAX 的差距点。

## 3. 复现命令

```powershell
# 带 PDB 的 COAX 影子产物
pwsh -File build.ps1 -Dev -Fast -OutDir artifacts\perfdbg\bin
pwsh -File run.ps1 -Dev -OutDir artifacts\perfdbg\bin -Cwd D:\SDK\COAX -AutoRun "perf"

# 线程 / 托管栈
dotnet-stack report -p <pid>
dotnet-counters collect -p <pid> --counters System.Runtime --duration 00:00:08 --format csv -o out

# 内存归属（先扫工作集后 attach CLRMD）
docs\evidence\2026-12-03-pwsp\mem-attrib\bin\Release\net10.0\MemAttrib.exe <pid> <label>

# 逐秒 CPU / WS / pwsp 轨迹
#   采样脚本本轮放在 %TEMP%\coax-perf\（已清理），口径为 GetProcessMemoryInfo(EX2) 每 250 ms 一次

# 启动/回收 trace
$env:COAX_START_TRACE = "$env:TEMP\coax-trace.txt"

# 每小时内存记录（默认开）：%LOCALAPPDATA%\Coax\logs\memory-yyyyMMdd.log，保留 3 天
#   关闭 / 换目录 / 换间隔（取证）
$env:COAX_MEM_LOG = '0'
$env:COAX_MEM_LOG_DIR = "$env:TEMP\coax-memlog"
$env:COAX_MEM_LOG_INTERVAL_MS = '2000'
```

## 4. 未验证 / 限制

- COAX 实发回合未测（会消耗额度）；回合 CPU 数据来自 mock 流式回合。
- 本轮 COAX 全部为开发版（CoreCLR JIT、带 PDB）的绝对值，AOT 发布版可能不同；AOT 只复用了上一轮的线程结构。
- dsh 的生成中/长会话、启动期未测；对照仅覆盖空闲隐藏/可见两种状态。
- 上一轮 AOT 实发实例 22.8 % 空闲 CPU 未复现，根因未验证。
- 隐藏桌面走 WARP 的数值不适用于本机真实 GPU 路径；本轮全部在真实桌面采样。
- 执行 `SW_SHOWNOACTIVATE` 短暂显示过 dsh 窗口，随后已恢复隐藏；未点击、未输入。
- 每小时内存记录的默认 1 小时间隔没有实跑满 1 小时：触发、字段与 3 天清理用 `COAX_MEM_LOG_INTERVAL_MS=2000` 验证；跨天删除只预置了「前天 / 更早」两个文件，未跨真实日期边界。

## 5. 复测记录（2026-12-12 晚，P0-1 / P0-2 / P0-5）

口径：`artifacts\probe\bin\Coax.Desktop.exe`（Release、JIT、带 PDB），在隐藏桌面（lowlevel-computer-use
`create_headless_desktop`）以独立 `--shot` 目录启动，窗口可见但无前台焦点；CPU 取
`Process.TotalProcessorTime` 差值 / 墙钟，按单核百分比计。

| 场景 | 窗口 | CPU（单核） | WS | 线程 |
|---|---:|---:|---:|---:|
| 空闲、`COAX_START_TRACE` 关 | 启动后 15–35 s，20 s 窗口 | 0.00 % | 204 MB | 160 |
| 空闲、`COAX_START_TRACE` 开 | 启动后 13–33 s，20 s 窗口 | 0.39 % | 234 MB | 164 |
| mock 回合（`--autorun perf`） | 5 s 一格，5–45 s | 14.06 / 18.12 / 16.56 / 12.19 / 13.44 / 18.44 / 13.75 / 13.75 / 68.75 % | 440 → 328 MB | — |
| 回合结束、静置 | 后一段 20 s 窗口 | 0.00 % | 423 MB | — |

- 0.00 % 与旧样本 0.7–0.9 % 的差异主要来自窗口所在桌面：隐藏桌面没有真实呈现循环，绝对值不能与可见桌面直接对照；
  trace 开 / 关的 0.00 % vs 0.39 % 是同口径 A/B，说明 trace 钩子本身的代价在 0.4 个百分点内。
- 回合期的 68.75 % 出现在第 45 s 一格，随后静置归零：形态与「回合收尾整堆回收 + 压缩」一致；
  单格 5 s 内的峰值不作为持续 CPU 结论。
- trace（125 条 `memory.tick`）里：`memory.gc.finish=1`、`memory.gc.compact=1`（启动后 5 s，181 ms，回收 29 MB）、
  `memory.gc.maint=0`——静置期没有维护回收，符合「尾焰 5 s 内不追加 gen2」。
- P0-5：`MemoryGuardCompactTests` 覆盖 `PrivateMb=CommitCompactMb+1、gap=frag=0` 触发与冷却；
  `MaybeCompactWhenIdle` 在 `_compactWanted=0` 且 commit 超线时自行置待办，空闲高 commit 不再依赖回合收尾事件。
- `ServicePending` 的非压缩 gen2 用 `blocking:false` 发起，随后 `WaitHeapSettled`（≤120 ms）等堆停止收缩再读
  `after`，`_heapAfterCollect` / 保留增长不再记到回收前的读数；`memory.gc.finish` 的 `claim=before->after`
  是两次采样：`before` 为回收前缓存读数，`after` 为 GC 后显式 `RefreshProcessCounters` 的新读数（EX2 读取成功才递增版本号）。
- 仍未测：真实 agent 回合（消耗额度）、AOT 发布版、夜间跨小时内存日志、可见桌面下的完整回合曲线。

## 6. 2026-12-12 复核整改

- 改动：P1-1 手动换页整段删除（`MemoryGuard`、`HibernationService`、`MainWindow.Lifecycle`、`TranscriptVirtualizingPanel`、`HibernationTests`）；`Trim(force)` 只保留 `RequestFinishCollect`，`_windowMinimized` 只作日志；P2 另修 compact 收益口径（gap+frag 与 private 下降取大者，日志 `priv=`）、`ProbeSummary` 识别 `RESULT:`、`WaitHeapSettled` 连续稳定采样、斜率环加锁、`TerminalMetricsProbe` 三处工作集改读 `MemoryGuard.WorkingSetMb`、转录选区探针改 10 ms / 300 ms 轮询并在 `finally` 恢复 `_scroll.Offset`。
- 取证：
  - 全仓 `rg "TrimWorkingSet|SetProcessWorkingSetSize|EmptyWorkingSet|MaybePage" desktop server scripts` 无源码命中（仅历史文档保留说明）。
  - `build.ps1 -Dev -Fast -NoKill -OutDir artifacts/preflight/bin`：exit 0，0 warning / 0 error，20.6 s。
  - `dotnet test desktop/Coax.Desktop.Tests`：210/210 通过，含新增 `RESULT:` / `.assert.` / 重复 id / GC 后刷新用例。
  - `probe.ps1 shot a11y -Full`：2/2（产物 `artifacts\probe\a11y`）；`md-cards -Full`：5/5（`artifacts\probe\md-cards`）；`ui-surface -Full`：20/20（`artifacts\probe\ui-surface`）。
  - `fold`：`probe.ps1 shot fold -Full` 全量 35/35（`artifacts\probe\fold-r3`，342 s，PNG 27 张）。`tool.click.collapse` 已转绿：`offset=12100→12100 extent=13791→13671 rowTopΔ=0.0 clamp=False ok=True`。失败根因不是折叠逻辑，而是探针落点：`RealizeRowAsync` 只要求表头已实现、不要求落在视口内，在视口外点击后内容补偿（`panel.compensate shift=-120`）会把视口上方的行推移，量到的 +120 是补偿位移。改为按表头几何精确落位（presenter top 对齐 24 px）后再点击。
  - 更早的 34/35 与 33/33 读数因 mock 行集随计时变化，阶段集不同；以本次全量 35/35 为验收证据。
- 未验证：删除换页后的连续 10 分钟缺页 / `pwsp` 对照（规则接受常驻停在 500 MB 级）；可见桌面下的回合后 CPU、compact 收益与 1 GB 长跑复现均未重测。
- 复审整改（同日）：休眠入口去掉重复的 `Trim(force: true)`，只保留 `RequestFinishCollect`；删除无调用点的 `ScrollAfterPageAsync` 与 `_scrollProbeLoadEarlierTries`；定时 GC 入口按语义改名 `--mem-soak-gc-at`（原 `--mem-soak-page-at`），遗留开关 `--mem-soak-scroll-probe` 注明无触发点，Lifecycle 日志改 `memory.probe.gc.*`，回合收尾注释同步；`fold` 探针落点改为表头精确落位。


## 7. 归档裁决（2026-12-16）

| 项 | 裁决 | 依据 |
|---|---|---|
| P0-4 启动 8–20 s 约 26 % 单核 | 证据缺口转 `BACKLOG.md` §3 | 代码层已排除 XAML 动画；剩余归因需要真实桌面 `COAX_START_TRACE` 埋点，本轮不抢前台窗口 |
| P1-3 字体子集化 | 不做 | 映射页不计入唯一验收口径 `priv`；LXGW 字重是产品视觉选择 |
| P2-1 渲染后端 / 驱动线程池 | 不做 | NVIDIA UMD / ANGLE 线程由驱动创建、进程不可回收；收益不确定 |
| P2-2 dsh 同规模 A/B | 不做 | 本机 dsh 无同规模长会话，量级不可比 |
| P0-3 / P1-2 / P1-5 | 并入内存架构文档 | 会话托管堆、回放分片、长跑 commit 增长已由该文档 §9 接管 |

### 7.1 P1-4 诊断导出

- 落点：`scripts/agent/perf-dump.ps1`。`-ProcessId` 缺省取最新 `Coax.Desktop`，`-OutDir` 缺省 `%TEMP%`，`-BudgetSeconds` 默认 10。
- 报告内容：EX2 `ws / pwsp / private commit / pagefile / faults`；逐线程 `id / cpu ms / state / wait reason / GetThreadDescription`；
  `MemAttrib.exe` 的 JSON 归属摘要；`dotnet-stack report` 托管栈（仅 IL；AOT 无诊断 IPC）。
- 冒烟（2026-12-16，pwsh 进程）：一次运行落盘 10 s 内 19.5 KB 报告，线程名与 CPU、MemAttrib、托管栈齐全。
- 限制：AOT 实例的 MemAttrib / dotnet-stack 会失败或为空，报告如实写 `missing` / 空；需要完整托管归属时先起开发版实例。