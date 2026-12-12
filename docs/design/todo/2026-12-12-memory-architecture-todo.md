# COAX 内存架构整改（2026-12-12）

> 立场：上一轮建议（调水位、延后压缩、按类型设上限）是症状管理，会牺牲用户可见内容与响应性。
> 本文件按根的架构重写。修正一处关键判断：会话历史的唯一源已经存在——Grok 的
> `~/.grok/sessions/<cwd>/<sessionId>/updates.jsonl`，`GrokTranscriptLog` 已在读它。
> 问题不在「没有源」，而在源之上又长了一层 COAX 档案、每次翻页把 24 MB 整段读成托管
> `byte[]`、以及把行物化成每行约 63 KB 的托管对象图。整改围绕这三点，不再新造存储。

## 0. 证据基线（本机，2026-12-12）

| 观测 | 数值 | 来源 |
|---|---|---|
| AOT 实跑实例首小时 | `ws=517 pwsp=482 priv=748 comm=403 heap=376 frag=153 gap=26 faults=21.19M` | `%LOCALAPPDATA%\Coax\logs\memory-20261212.log` 14:30:58 |
| 同一实例第二小时 | `ws=219 pwsp=200 priv=976 comm=568 heap=524 frag=86 gap=43 faults=55.74M` | 同文件 15:30:58 |
| 新实例首小时（16:03 启动） | `ws=661 pwsp=638 priv=1069 comm=597 heap=571 frag=7 gap=26 faults=31.75M` | 同文件 17:03:52 |
| 开发版实例首小时（225 MB 会话） | `ws=8 pwsp=1 priv=488 comm=179 heap=161 frag=1 gap=18 faults=2.16M` | 同文件 13:03:59 |
| 单行对象图 | 约 63 KB | `ViewModels/SessionRuntime.cs` 注释（663 行 ≈ 42 MB 实测） |
| 页面读取 | `WindowBytes = 24 MB` 整段读入 `byte[]`，`WindowLines = 4000` | `Services/GrokTranscriptLog.cs`（`ReadBytes` → `new byte[length]`） |
| 现状已有源 | 载入与「显示更早」都读 `updates.jsonl` | `SessionController.CreateAsync/LoadAsync`、`SessionStreamViewModel` 翻页 |
| 现状仍有第二档案 | `SessionArchive` 把被裁的行再写一份临时 NDJSON，回填分 `RestoredFromTranscript` / `RevealedFromArchive` 两条语义 | `ViewModels/SessionArchive.cs`、`Rows.cs`、`SessionStreamViewModel` |
| 常驻上限 | 400 行 / 120 万字符，超出进 `SessionArchive` | `SessionRuntime.MaxRows`、`MaxRowCharsTotal` |

从证据得出的四条硬事实：

1. 专用字节大头是托管提交（403 / 748）；托管堆 41 % 是碎片（153 / 376），空闲开发实例只有 1 MB。
2. 每次翻页都分配一个最长 24 MB 的 `byte[]`：超过 `LOHThreshold=4 MB`，直接落 LOH；LOH 只能整段归还，
   这是碎片与提交反复抬升的一条具体来源。
3. 行仍被物化成可变 `ObservableObject` 对象图（正文、Markdown 块、画笔、状态），每行约 63 KB；
   400 行上限是这种表示法的必然结果，而非产品约束。
4. 同一行可能同时存在于 `updates.jsonl` 与 `SessionArchive`，并带有两套「复活 / 归还」语义，
   使裁剪、翻页、「显示更早」三条路径各自维护一份状态。
5. 专用字节到 1 GB 已复现：17:03 记录 `priv=1069 MB`，且 `pwsp` 在 84–607 MB 之间以约 20 s 周期锯齿
   （见 §0.1），与 `MemoryGuard` 的 `PageMinInterval=20 s` 一致——换页只挪常驻，提交一分不减。

### 0.1 17:20–17:31 实时观测（用户报告「非常卡」）

实例：`PID 113860`，AOT `artifacts\win-x64-aot\Coax.Desktop.exe`，16:03:50 启动；主窗口可见、未最小化，前台是 VS Code。

| t (s) | pwsp MB | priv MB | 缺页/2s |
|---:|---:|---:|---:|
| 0 | 549.2 | 967.0 | — |
| 2 | 590.3 | 1004.9 | 12,957 |
| 4 | 605.7 | 1018.8 | 7,487 |
| 6 | 601.7 | 1013.8 | 828 |
| 8 | 606.8 | 1020.2 | 4,108 |
| 10 | 89.4 | 1012.7 | 24,621 |
| 12 | 92.4 | 1010.6 | 1,752 |
| 14 | 96.9 | 1010.5 | 2,318 |
| 16 | 105.2 | 1010.5 | 3,328 |
| 18 | 119.2 | 1010.5 | 5,069 |
| 20 | 120.7 | 1010.5 | 1,154 |
| 22 | 121.0 | 1010.5 | 901 |
| 24 | 121.3 | 1010.5 | 978 |
| 26 | 122.4 | 1010.5 | 1,090 |
| 28 | 123.6 | 1010.5 | 1,500 |
| 30 | 84.3 | 1010.5 | 22,906 |

- `pwsp` 振幅 522.5 MB，周期约 20–24 s，每个周期末尾被一次 trim 打回 84–89 MB；专用字节全程 1010 MB 左右，trim 前后不变。
- 同一时刻 `GetProcessMemoryInfo`：`ws=582 pwsp=559 priv=971.8 shared=47.5 threads=159 handles=1102`；
  10 s 采样 CPU = 113.5 %（单核百分比），缺页 16,277/s。
- 线程焦点：`TID 113708`（非 UI 线程，17:04:02 创建，已耗 CPU 414 s）持续 67.5–89.1 %；
  UI 线程 `71776` 仅 12.4 %。进程累计 CPU 3,647.6 s / 墙钟约 4,600 s ≈ 79 % 单核均值。
- 热点线程在 `17:04:02` 创建（此前 16:03 启动的 145 个线程都在启动瞬间创建），时间上与 Chat 页刷新/载入相邻——归属属推断，尚未取栈。
- 此后每个 20 s 窗口都重复「trim → 全窗重取页 → 再 trim」；用户可见症状与采样一致：Chat 页持续重绘、滚动卡顿。

## 1. 根因分层

| 症状 | 根因 | 属于 |
|---|---|---|
| 400 行 / 120 万字符上限 | 行是可变对象图，不裁就无界 | 数据模型 |
| 碎片 153 MB、压缩让路 | 大对象（24 MB 窗口、大正文）与小对象混居；LOH 只能整段归还 | 数据模型 + 分配策略 |
| 每次翻页重复解析 | 无随机访问索引，只能从文件尾按 24 MB 窗口向前一段段读 | I/O 设施 |
| 双档案状态 | `SessionArchive` 与 Grok 源并存，裁剪后另存副本 | 数据所有权 |
| 专用字节 748→1010 MB | 托管 403→597 + 原生 345→412（WARP/Skia 合成面、字体、解码位图） | 所有权 |
| pwsp 84–607 MB 锯齿、Chat 页卡顿 | `MaybePage` 以 `PageMinInterval=20 s` 对「可见但失焦」窗口 trim；`PrivateMb≥900` 的 busy-highwater 分支在 1 GB 档每拍命中，trim 后重取页 6k–12k 缺页/s。**处置：整段删除，不调参** | 换页策略（作废） |
| 非 UI 线程 67–89 % CPU | `TID 113708` 自 Chat 页刷新后持续占用；疑似重绘/流式解析循环，AOT 无托管栈，归属未定 | 渲染与流式管道 |
| 缺页 5.9k→16k/s | `ConserveMemory=9` 激进 decommit + 换页回路 + 软件后端整窗合成 | 基础设施配置 |
| 回放 95 % CPU / 首屏 450 MB | 整行 JSONL → 托管 string → JSON 树后再转行 | 解析与流式管道 |

## 2. 设计原则（同时也是禁止清单）

- **唯一源**：历史正文只认 Grok 的 `updates.jsonl`；COAX 侧不保存第二份会话正文。
- **随机访问**：任何历史位置都要能按字节/行号直接定位，不再从尾部线性重读。
- **内容不丢**：冷数据留在源文件，内存只放视口热窗；不新增常量上限截断用户可见内容。
- GC 堆只放短命对象与句柄；正文、像素、终端回滚走映射段或池化缓冲。
- 不用 `TrimWorkingSet` 换页、延后压缩、退避系数掩盖增长；这些只改观感，不改记账。
- **禁止手动换页**（2026-12-12 用户规则）：不允许调用 `TrimWorkingSet` /
  `SetProcessWorkingSetSize` / `EmptyWorkingSet`，删除 `MaybePage` 全部分支
  （最小化、失焦、busy-highwater、release）。即使目标是压低专用工作集，也不允许用频繁换页换数字。
- **验收唯一标准是 agent 运行时峰值专用字节**（`PrivateUsage`，小时日志 `priv=`）。
  `pwsp` / `ws` 只作观测，不设门槛、不作为优化目标。
- 不通过提高 `LOHThreshold` / `ConserveMemory` 来"优化"；先让堆小到不需要激进归还。

## 3. 目标架构

### 3.1 历史读取：Grok `updates.jsonl` + 稀疏行索引 + 映射窗口

保留 `GrokTranscriptLog` 作为唯一 I/O 层，补齐它缺的三件基础设施：

1. **稀疏行索引**（sidecar `updates.idx`，与源文件同目录、只读缓存）：
   每 64 行记一条 `(lineNo, byteOffset, seq)`；首次打开对已有文件做一次顺序扫描建索引（后台、可取消），
   之后按文件增长只追加尾部。索引只存偏移，不存正文。
2. **映射窗口读取**：按索引跳到最近锚点，只读命中区间并做行对齐；用 `MemoryMappedFile`
   或 `RandomAccess.Read` + 复用池化缓冲（单块 ≤ 256 KB），替代当前 `new byte[24 MB]`。
   文件被 Grok 追加时按当前长度扩视图，尾部半行留到下次读（沿用 `SplitLines` 的残行行为）。
3. **行寻址**：`TranscriptCursor` 改为 `(rowIndex, byteOffset)` 双地址；「显示更早」与滚动条
   都按视口请求行区间，一页只覆盖视口 ± 1 屏。

同时删除复制层：

- 删除 `SessionArchive` 及其 `Revive/Restore/ReturnArchived` 分支：被裁的行不再另存，
  任何翻页直接读源文件。`RestoredFromTranscript` / `RevealedFromArchive` 两套语义合并为「源行」。
- `SessionRuntime` 的 `MaxArchivedRows` / `MaxArchivedChars` / `ArchiveRows` 常量随之删除。

验收：连续向前翻 20 页，每页源读取 ≤ 2 MB、后台读次数 ≤ 20；滚动到任意历史位置首帧 ≤ 16 ms；
进程生命周期内 > 4 MB 的托管分配为 0（LOH 采样）。

### 3.2 行模型：渲染原语化，消灭 per-row ObservableObject

- 历史行只读：`readonly struct RenderRow`（列布局、样式 id、UTF-8 文本切片、资源句柄），
  切片直接指向 3.1 的映射段，渲染时解码，不在托管堆建 string。
- 只有「当前流式尾部」保留可变对象（一行或一个小队列）。
- Markdown 解析结果缓存为「块描述符数组」，按源字节偏移保存；滚动不重解析。

验收：225 MB 会话首屏 `heap` ≤ 120 MB、`frag` ≤ 10 MB；滚动 1000 行 `alloc` 增量 < 30 MB。

### 3.3 流式解析：增量解码，大缓冲不进 gen2

- 删除「整行 JSONL → 托管 string → JSON 树」路径：`Utf8JsonReader` 直接读管道缓冲，
  边解析边写行索引与热窗。
- 解析缓冲用固定大小池（`ArrayPool<byte>` / 预分配 SPSC 环），单块 ≤ 64 KB；
  管道读取与 UI 布局解耦。
- 移除 `LOHThreshold=4 MB` 这个为「400 KB–2 MB 解析缓冲」打的补丁；让解析缓冲根本不成为大对象。

验收：回放 225 MB 会话期间 `loh` 峰值 < 10 MB；`comm` 峰值 ≤ 当前 179 MB 的 60 %。

### 3.4 工具正文 / 终端 / 图片：同一套所有权规则

- 工具正文默认落页文件，内存只留首尾预览切片（现有 `ToolOutputStore` 能力改成默认路径）。
- 终端回滚写环形文件 + 映射窗口；`VtTerminal` 不再持有 24 MB 托管缓冲。
- 图片解码直达 GPU 纹理，托管侧只留 `IRef` 生命周期与弱引用缓存；查看器关闭即释放纹理。

验收：终端 1 万行输出后托管增量 < 5 MB；连续滚动 200 张截图 `priv` 增量 < 80 MB。

### 3.5 原生与合成

- 用 `MemAttrib` 把 345 MB 原生非常驻拆成「合成面 / 字体映射 / 解码位图 / 堆段」并落 `docs/evidence`。
- 可见窗口固定一套合成面；流式期间关闭整窗模糊 / 背景玻璃；软件后端只做脏矩形。
- `ConserveMemory` 从 9 降到默认或 5，用缺页率与 `priv` 两个指标做 A/B；目标空闲可见缺页 < 1.5k/s。

## 4. 分阶段实施

| 阶段 | 内容 | 验收（同一条 225 MB 会话、同一探针） | 风险 |
|---|---|---|---|
| P0-立即 | 删除 `MaybePage` / `TrimWorkingSet` 全部调用与 `COAX_MEM_*PAGE*` 开关；不引入任何替代性换页 | 连续 10 分钟 `pwsp` 只作观测、无人为压低；缺页 < 2k/s（残余归因热点线程与合成）；峰值 `priv` 不高于当前基线 | 常驻长期停在 500 MB 级，接受 |
| P0 | 度量基础设施：`memory-*.log` 加 `sessions=` / `busy=`；`GCAllocationTick` 采样；`MemAttrib` 归位 `scripts/agent` | 任一小时记录能回答「几个会话、是否在回合中」 | 无，纯观测 |
| P1 | `GrokTranscriptLog` 加稀疏索引 + 映射窗口；删除 `SessionArchive` 与两套复活语义 | 任意历史位置首帧 ≤ 16 ms；每页源读 ≤ 2 MB；>4 MB 托管分配为 0 | 追加写下的索引一致性 |
| P2 | `RenderRow` 切片化，历史行不再建对象图 | 首屏 `heap` ≤ 120 MB、`frag` ≤ 10 MB；滚动 16 ms | 渲染管线改造面大 |
| P3 | 增量解析替换整行物化；移除 `LOHThreshold` 补丁 | 回放峰值 `comm` ≤ 110 MB、`loh` < 10 MB；CPU 不再 95 % | 解析兼容性（图片/大正文） |
| P4 | 工具正文 / 终端 / 图片所有权收口；合成面与后端 A/B | 终端托管 < 5 MB；图片 `priv` 增量 < 80 MB；缺页 < 1.5k/s | 视觉回归 |
| P5 | 三日滚动：真实 agent 连续 8 h × 3 天，每小时日志 | **唯一门槛：agent 运行峰值 `priv` < 600 MB**；`frag` < 60 MB；压缩停顿 ≤ 150 ms；`pwsp` 仅记录 | 实发额度 |

每阶段结束用同一份探针产出对照表，写进 `docs/design/`；不达标不进入下一阶段。
所有阶段的验收口径统一为「agent 运行时峰值专用字节（`priv`）」：探针记录峰值与 p95，
`pwsp` / `ws` 只作旁证。任何人不得用换页、`TrimWorkingSet` 或压低常驻的方式改善这个数字。

## 5. 与旧建议的关系

- 「压缩水位 / 碎片逃逸 / 让路策略调整」移到 P4 之后按结果决定，不再作为主路径。
- P1 完成后删除 `LiveRows` / `LiveChars` / `ArchiveRows` / `ArchiveChars` 常量；
  `WindowBytes` / `WindowLines` 只保留为 I/O 页大小，不再是内容上限。
- 「每小时内存记录」保留为 P0 的观测面，不扩展为第二套监控体系。

## 6. 未验证 / 前提

- 225 MB 文件建稀疏索引的一次性耗时未测；以「首屏前完成或后台可取消」为原型要求。
- Windows 上对同时被 Grok 追加的文件做 `MemoryMappedFile` 视图扩长需要复测（当前 `ReadBytes` 用共享读写打开）。
- 原生 345 MB 的构成来自历史 `MemAttrib` 与本次小时记录推算，需 P0 复测确认。
- 热点线程 `TID 113708` 的归属未定位：AOT 进程没有托管栈，需用带 PDB 的开发版复现并以
  `dotnet-trace` / `dotnet-stack` 取栈，确认它是重绘循环、流式解析还是渲染线程。
- 「20 s 锯齿由 `MaybePage` 造成」已按 2026-12-12 规则整段删除换页处置；全仓 grep 已无换页调用，
  本轮未跑连续 10 分钟的缺页 / `pwsp` 对照（未验证）。
- `ConserveMemory` 与缺页率的因果关系未做 A/B，仅在 P4 验证。
- 本文件不包含代码改动；工作区当前有并行改动（`MemoryGuard`、`Services/Ui/*` 等），落地前先对账。

## 7. 本轮落地状态（2026-12-12）

已落地的是 §3.5 的观测面与 §4 的 P0 前置项，P1–P5 的主体重构仍按阶段推进：

| 项 | 落点 | 证据 |
|---|---|---|
| P0 度量 | `Services/MemoryLog.cs`：每满 1 小时写 `memory-yyyyMMdd.log`，保留 3 天；`COAX_MEM_LOG*` 可换目录 / 间隔 | 文档 `2026-12-12-perf-cpu-memory-vs-dsh-todo.md` §1.5 的触发 / 字段 / 3 天清理验证 |
| P0-1 去掉全系统进程枚举 | `Services/MemoryGuard.cs`：`Sample()` 一次 `GetProcessMemoryInfo(EX2)` 写 `_faults` / `_privateMb` / `_workingSetMb`；`PrivateMb` / `WorkingSetMb` 只读缓存，缓存未初始化时惰性采样一次（休眠测试单独运行不再读到 0） | `git diff Services/MemoryGuard.cs`；`HibernationTests` 独立运行通过；`MemoryGuardCompactTests.CachedCountersSampleLazilyWithoutWorker` |
| P0-2 收口回合后 GC | 同上：`MaintenanceInterval` 3 s → 10 s、`IdleMaintenanceMs=5000`、`AllocRateTriggerMbPerSec` 6 → 8、维护路径移除 `GC.WaitForPendingFinalizers()`、收尾 5 s 内不追加 gen2 | 同上 |
| P0-5 commit 门闩 | 同上：`CompactDue` 增加 `PrivateMb >= CommitCompactMb`（默认 600，`COAX_MEM_COMMIT_COMPACT_MB` 覆盖）；`ServicePending`、`MaybeCompactWhenIdle`、`CompactDue` 共用 `OverCompactThreshold`；空闲时 `MaybeCompactWhenIdle` 在 commit 超线且无待办时自行置待办 | `MemoryGuardCompactTests`：`PrivateMb=CommitCompactMb+1、gap=frag=0` 触发 + 冷却；`git diff Services/MemoryGuard.cs` |
| P0-立即：删除手动换页 | `Services/MemoryGuard.cs`：删除 `SetProcessWorkingSetSize` P/Invoke、`TrimWorkingSet`、`MaybePage`、`MaybeEmergencyPage`、`TrimWorkingSetNow`、`RequestPage`、`PageRecoverAtTicks` 与 `COAX_MEM_*PAGE*` 常量；`WorkerLoop` 不再调用换页；`Trim(force)` 只投递 `RequestFinishCollect`；`_windowMinimized` 只作日志。`HibernationService`、`MainWindow.Lifecycle`、`TranscriptVirtualizingPanel`、`HibernationTests` 同步收口 | 全仓 `rg "TrimWorkingSet\|SetProcessWorkingSetSize\|EmptyWorkingSet\|MaybePage"` 仅历史文档命中；`build.ps1 -Dev -Fast -NoKill -OutDir artifacts/preflight/bin` 0 warning / 0 error；`dotnet test desktop/Coax.Desktop.Tests` 210/210 |
| P1 稀疏索引 + 映射窗口 | 未落地：`GrokTranscriptLog.WindowBytes` 仍为 24 MB 整段读；无 `updates.idx` | `Services/GrokTranscriptLog.cs:15` |
| P1 删除 `SessionArchive` | 未落地：`ViewModels/SessionArchive.cs` 仍在，两套复活语义未合并 | 文件存在 + `Rows.cs` 引用 |
| P2 行模型原语化 | 未落地：行仍是 `ObservableObject` 对象图 | `ViewModels/Rows.cs` |
| P3 增量解析 | 未落地 | — |
| P4 原生 / 合成归属 | 未落地：仅 `MemAttrib` 人工取证记录 | — |

复测口径：P0-1 / P0-2 / P0-5 的本机带 PDB 开发版读数见 `2026-12-12-perf-cpu-memory-vs-dsh-todo.md` §5。未测边界：可见桌面下的回合后 CPU、真实 agent 长跑峰值 `priv`、AOT 产物。

## 8. 2026-12-12 复核整改

- 改动：P0-立即（删除手动换页）落地。`Services/MemoryGuard.cs` 删除 `SetProcessWorkingSetSize` P/Invoke、`TrimWorkingSet`、`MaybePage`、`MaybeEmergencyPage`、`TrimWorkingSetNow`、`RequestPage`、`PageRecoverAtTicks` 与 `COAX_MEM_*PAGE*` 常量；`WorkerLoop` 去掉换页调用；`Trim(force)` 只投递 `RequestFinishCollect`；`_windowMinimized` 只作日志。`HibernationService`、`MainWindow.Lifecycle`、`TranscriptVirtualizingPanel`、`HibernationTests`、`MemoryGuardCompactTests` 同步收口。
- 取证：
  - `rg "TrimWorkingSet|SetProcessWorkingSetSize|EmptyWorkingSet|MaybePage" desktop server scripts` → 无源码命中。
  - `build.ps1 -Dev -Fast -NoKill -OutDir artifacts/preflight/bin` → exit 0，0 warning / 0 error。
  - `dotnet test desktop/Coax.Desktop.Tests` → 210/210；`HibernationTests` 不再断言工作集下降，保留托管堆下降 ≥6 MB、行释放与唤醒重载。
  - 探针：`a11y -Full` 2/2、`md-cards -Full` 5/5、`ui-surface -Full` 20/20；`fold -Full` 35/35（含 `tool.click.collapse`，`rowTopΔ=0.0`；此前 34/35 的 +120 是探针在视口外点击引起的补偿位移，已改为表头精确落位后点击）。
- 未验证：连续 10 分钟「无人为压低常驻」的缺页 / `pwsp` 曲线；真实 agent 长跑峰值 `priv`。
