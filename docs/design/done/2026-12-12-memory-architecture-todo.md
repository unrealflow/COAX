# COAX 内存架构整改（2026-12-12）

> 状态：已归档（2026-12-16，验收结束）。P0 全部落地；P1 读取层（稀疏索引 / 分块读 / 删除双档案 / 页级记账）落地，
> 三项性能门槛实测未达；P2 的 M1–M8 与折叠思考切片落地、`RenderRow` 未开始；P3 文本分片快路径落地、全量增量解析与
> `LOHThreshold` 保留；P4 工具正文 >128K 落盘，终端 / 图片 / 合成面未做；P5 真实 3 天长跑未验证。
> 归档结论见 §11，残余优化项跟踪在 `BACKLOG.md` §2.6 / §2.13。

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

> 2026-12-14 合入：row-memory 最终报告（`docs/design/done/2026-12-14-avalonia-row-memory-final-report.md`）与 1.5x 研究（`docs/design/done/2026-12-14-avalonia-row-memory-1.5x-todo.md`）已入库；结论是折叠预览切片单项收益对 1 GB 峰值约 0.3%–0.7%（可动上限 <2%），主赛道仍是 P2/P3/P4。

**2026-12-14 状态摘要**：P2 折叠思考尾部切片、P3 三类文本分片 `Utf8JsonReader` 快路径、P4 工具正文默认落盘已部分落地；P1 三项硬门槛、P2 `RenderRow` 切片化、P3 全量增量解析、P4 终端 / 图片 / 合成面仍未完成。

**2026-12-13 收口**：代码层（稀疏索引 / 分块读 / 删除双档案 / 失败页不推进游标 / 页级记账 / 控制器入口回归）已落地并通过 Reviewer；三项硬门槛仍未达——任意历史位置首帧实测 46–122 ms（≤16 ms 未达）、巨行页源读 5 MB 记账（每页 ≤2 MB 未达）、全进程分配事件级证据缺失（当前只有 LOH 代理口径）。阻塞点在 P2 行模型原语化 / P3 增量解析；P5 需真实 3 天长跑。P1 状态保持未完成。

已落地的是 §3.5 的观测面、§4 的 P0 前置项；**P1 仍为未完成**：读取层已无页级分配，记账与回退边界（第三轮）已整改，
失败页不再推进游标、读尾失败与 agent 回放的分页边界已对齐（第四轮），读尾异常路径不再重抛（第五轮）；
「任意历史位置首帧 ≤16 ms」本轮实测 46.3–122.3 ms 未达，性能门槛留给 P2 行模型 / P3 增量解析；
「每页源读取 ≤2 MB」在含 >2 MB 单行的页上实测 5.0 MB（行边界扩读 + 回退探测），
是否把巨行页列为产品例外需用户裁决；「进程生命周期内 >4 MB 托管分配为 0」目前只有读页相位的 GCAllocationTick 事件级读数。
P2–P5 按阶段推进：

| 项 | 落点 | 证据 |
|---|---|---|
| P0 度量 | `Services/MemoryLog.cs`：每满 1 小时写 `memory-yyyyMMdd.log`，保留 3 天；`COAX_MEM_LOG*` 可换目录 / 间隔 | 文档 `2026-12-12-perf-cpu-memory-vs-dsh-todo.md` §1.5 的触发 / 字段 / 3 天清理验证 |
| P0-1 去掉全系统进程枚举 | `Services/MemoryGuard.cs`：`Sample()` 一次 `GetProcessMemoryInfo(EX2)` 写 `_faults` / `_privateMb` / `_workingSetMb`；`PrivateMb` / `WorkingSetMb` 只读缓存，缓存未初始化时惰性采样一次（休眠测试单独运行不再读到 0） | `git diff Services/MemoryGuard.cs`；`HibernationTests` 独立运行通过；`MemoryGuardCompactTests.CachedCountersSampleLazilyWithoutWorker` |
| P0-2 收口回合后 GC | 同上：`MaintenanceInterval` 3 s → 10 s、`IdleMaintenanceMs=5000`、`AllocRateTriggerMbPerSec` 6 → 8、维护路径移除 `GC.WaitForPendingFinalizers()`、收尾 5 s 内不追加 gen2 | 同上 |
| P0-5 commit 门闩 | 同上：`CompactDue` 增加 `PrivateMb >= CommitCompactMb`（默认 600，`COAX_MEM_COMMIT_COMPACT_MB` 覆盖）；`ServicePending`、`MaybeCompactWhenIdle`、`CompactDue` 共用 `OverCompactThreshold`；空闲时 `MaybeCompactWhenIdle` 在 commit 超线且无待办时自行置待办 | `MemoryGuardCompactTests`：`PrivateMb=CommitCompactMb+1、gap=frag=0` 触发 + 冷却；`git diff Services/MemoryGuard.cs` |
| P0-立即：删除手动换页 | `Services/MemoryGuard.cs`：删除 `SetProcessWorkingSetSize` P/Invoke、`TrimWorkingSet`、`MaybePage`、`MaybeEmergencyPage`、`TrimWorkingSetNow`、`RequestPage`、`PageRecoverAtTicks` 与 `COAX_MEM_*PAGE*` 常量；`WorkerLoop` 不再调用换页；`Trim(force)` 只投递 `RequestFinishCollect`；`_windowMinimized` 只作日志。`HibernationService`、`MainWindow.Lifecycle`、`TranscriptVirtualizingPanel`、`HibernationTests` 同步收口 | 全仓 `rg "TrimWorkingSet\|SetProcessWorkingSetSize\|EmptyWorkingSet\|MaybePage"` 仅历史文档命中；`build.ps1 -Dev -Fast -NoKill -OutDir artifacts/preflight/bin` 0 warning / 0 error；`dotnet test desktop/Coax.Desktop.Tests` 210/210 |
| P1 稀疏索引 + 分块读 | 修复轮已落地，验收未完成：`TranscriptLineIndex` + `updates.idx`（每 64 行锚点，锚点逐一校验落在换行后，源文件截短自动重建）；`TranscriptSlice` 只存每行绝对 `(Offset, Length)` + 复用文件句柄，顺序扫描只用一块 256 KB 租缓冲（无页级 `new byte[]`），`ParseAt` 按行读：≤256 KB 一次租块，大行按 256 KB 分块拼 `ReadOnlySequence` 解析；单页 `WindowBytes=2 MB` / `WindowLines=800`；空窗口向文件头回退找行首，>2 MB 行不再吞掉更早历史；第三轮补齐 `ByteLength/WindowBytes/ExtraBytes` 全量记账与回退耗尽保护；第四轮失败页不再推进游标。298 MB 会话实测 `idxMs=2`、普通页 `extra=0` 且 ≤2 MB、`peakRent=262,144 B`，「任意历史位置首帧 ≤16 ms」实测 46.3–122.3 ms 未达；2.5 MB 单行页源读 5,000,620 B（window 2,500,154 + extra 2,500,466），超「每页 ≤2 MB」口径 | `GrokTranscriptLogTests` 11 例 + `TranscriptRevealTests` 6 例；`Spike transcript` 的 `TRANSCRIPT-GIANT-PAGE / ALLOC-* / EQ-PAGES / LOH / REAL-*`；原始日志见 §7.4 / §7.5 |
| P1 删除 `SessionArchive` | 已落地：`SessionArchive.cs` 与 `ArchiveScenario.cs` 删除；`RestoredFromTranscript/RevealedFromArchive` 合并为 `FromTranscript`；被裁行直接丢弃；休眠从源文件重载，且测试断言目录无新增正文、源文件哈希不变、逐行内容一致 | `rg SessionArchive\|ArchivedRemaining` 无源码命中；`HibernationTests` / 245 单测 |
| P2 行模型原语化 | 部分落地（M1–M8 已完成；RenderRow 切片化未开始）：行仍是 `ObservableObject` 对象图，但正文重复副本、助手分段、工具段与变更台账已收敛 | §7.8；`ViewModels/Rows.cs` |
| P3 增量解析 | 部分落地：三类文本分片 Utf8JsonReader 快路径 + 差分测试；工具/图片/JSON 仍走 DOM；`LOHThreshold=4MB` 未移除（见 §7.12） | `GrokTranscriptLogTests` 快路径差分用例 |
| P4 原生 / 合成归属 | 部分落地：工具正文 >128K 默认落盘、预览即时；终端回滚 / 图片 / 合成面 A/B 未完成 | 见 §7.10；MemAttrib 仍为现有归属手段 |

复测口径：P0-1 / P0-2 / P0-5 的本机带 PDB 开发版读数见 `2026-12-12-perf-cpu-memory-vs-dsh-todo.md` §5。未测边界：可见桌面下的回合后 CPU、真实 agent 长跑峰值 `priv`、AOT 产物。

### 7.1 P1 落地与读数（2026-12-12）

> 本小节是首轮落地时的读数；复审整改后的口径与数字以 §7.2 为准。

- **稀疏行索引**：`Services/GrokTranscriptLog.cs` 新增 `TranscriptLineIndex`（sidecar `updates.idx`，每 64 行一条 `(lineNo, byteOffset, seq)`）。首次后台顺序扫描（可取消），之后按文件增长只追加尾部；块尾残行留到下次扫描；目录不可写时退化为内存索引、不抛错；sidecar 截断 / 格式不符时自动重建。
- **分块随机读**：`ReadTail/ReadBefore` 改为 `RandomAccess.Read` 按 ≤256 KB 分段（一块一个精确长度数组，一页 2 MB 由 8 块拼成）；单页上限 `WindowBytes = 2 MB`、`WindowLines = 800`。索引有锚点时按锚点（真实行首）对齐；没有锚点时按 `SplitLines` 残行规则跳过首行半行，不丢页间内容。每页打 `transcript.page start= bytes= lines= chunks= maxChunk=`。
- **删除复制层**：`ViewModels/SessionArchive.cs`、`Coax.Spike/ArchiveScenario.cs` 删除；`SessionRuntime` 去掉 `_archive`、`MaxArchivedRows/Chars`、`ArchivedRemaining`、`RevealArchivedAsync/ReturnArchived`；被预算裁掉的行直接丢弃。`RestoredFromTranscript/RevealedFromArchive` 合并为 `TranscriptRow.FromTranscript`；`SessionMemoryBudget` 删除 `ArchiveRows/ArchiveChars/ArchiveSegment*`；`Program.cs` 去掉 `SweepStale`；Spike 场景表与 `AGENT.md` 同步。
- **横幅 / 翻页口径**：「显示更早」一律走 `RevealTranscriptPage`（源文件字节游标）；`HiddenEarlierCount = clamp(RowWindowStart) + GrokTranscriptLog.LinesBefore(TranscriptCursor)`，只看源文件，不再受裁剪次数影响。索引未覆盖游标时先报下界，后台建好后 `SessionStreamViewModel` 刷新一次。
- **休眠**：`ReleaseTranscriptForHibernation` 清空行（不再落第二份正文），并把 `TranscriptCursor` 放到当前文件尾；唤醒由 `RestoreAfterHibernationAsync` 走 `LoadEarlierCommand`，从源文件重读该页。`Stream.ForgetDisplaySnapshot` 释放归一快照里的行引用（否则正文被快照拖住、托管堆不降）。
- **取证**：
  - `build.ps1 -Dev -Fast -NoKill -OutDir artifacts/preflight/bin` → exit 0，`0 Warning(s) / 0 Error(s)`。
  - `dotnet test desktop/Coax.Desktop.Tests/Coax.Desktop.Tests.csproj --nologo` → `Failed: 0, Passed: 240, Total: 240`。新增 `GrokTranscriptLogTests` 5 例（锚点=真实行首、单页 ≤2 MB / 800 行、追加只补尾部、残行、不可写目录退化）；`HibernationTests` 改为「释放后 Rows 为空 + 托管堆下降」与「从源文件重载 400 行 + 草稿」。
  - `Coax.Spike transcript`（`COAX_TRANSCRIPT_REAL=01a2559e-d8d3-7940-99b5-0353a1d0e882`，`updates.jsonl` 298,601,832 B）→ `RESULT: PASS`：`TRANSCRIPT-REAL-TAIL lines=199 updates=181 pageBytes=1,033,251 idxMs=751 anchors=449 ms=11`；`TRANSCRIPT-REAL-PAGES pages=20 maxPageBytes=2,097,152`，游标回退约 34 MB。
  - 285 MB 会话 `run.ps1 -LoadSession … -Shot … -ShotExit`（`COAX_START_TRACE`）：`transcript.replay applied=211 rows=247 chars=720,585 heapMb=104 privMb=302`；读页 `transcript.page bytes=2,097,152 / 2,053,902 / 1,846,881 / 1,902,528 / 1,982,894`，全部 ≤ 2 MB；载入后 `memory.tick pwsp=393 ws=547 priv=476 comm=253 frag=94 loh=4/0`。
  - 探针：`shot fold`（快档）`35/35`、`shot md-cards`（快档）`5/5`。
- **未验证**（2026-12-12 复审后状态，读数见 §7.2）：
  - 任意历史位置首帧 ≤ 16 ms：已量真实宿主，`transcript.reveal` 31.8–134.4 ms，**未达**；需要 P3 增量解析 / 解析移出 UI 线程才能收口。
  - 「进程生命周期内 > 4 MB 托管分配为 0」：读页路径已无 >256 KB 单块；全进程只有 LOH 采样代理口径（Spike 强制压缩后 393,328 B，真实宿主流转态 `loh=4/0`），未做分配事件级取证。
  - `LiveRows` / `LiveChars` 仍作为渲染预算保留（P2 行模型原语化后再按 §5 删除）；当前 400 行对象图仍是首屏堆大头。
  - 真实 agent 长跑峰值 `priv`、AOT 产物未测。


### 7.2 P1 复审整改（2026-12-12，修复轮）

复审结论 `VERDICT:FAIL`（无 P0）。本轮只改 P1 与必须闭环的 P2，未触碰 P2/P3 行模型、流式解析与 P4。

- **P1-1 偏移基准**：`TranscriptSlice` 改存分段块与绝对行区间，`OffsetOf(i)` 直接返回 `_lines[i].Start`（源文件绝对偏移），不再用「页首偏移 + 缓冲内偏移」重复加首行。新增 `OffsetOf_MatchesWholeFileReference_OnAnchoredAndUnalignedPages`：锚点页与非锚点页逐行对照整段切行结果。
- **P1-2 预算裁剪与游标**：`TranscriptRow.SourceOffset` 在回放 / 翻页时记录事件绝对偏移；`TrimToCore` 丢弃头行后把 `TranscriptCursor` 推进到最早保留行（整页裁空时推到尾页 `TranscriptPageEnd`）。`ReplayTranscriptAsync` 先设尾页游标再回放，回放中裁剪不再被末尾赋值覆盖。新增 `TrimAdvancesSourceCursorToEarliestKeptRow`（超过 1600 受保护前缀后裁 400 行，横幅计数与游标一致）与 `TwentyPages_AreContiguousAndContentMatchesSource`（9000 行源文件连续 20 页 × 400 行：偏移递增、无重复、正文逐行一致、游标为真实行首）。
- **P1-3 单块分配**：`ReadBytes`（`new byte[2 MB]`）删除，改为 `ReadChunks` 分段（每块 ≤256 KB，块数 = ⌈页字节/256 KB⌉）。`TranscriptSlice` 暴露 `ChunkCount` / `MaxChunkBytes`；单测断言 `MaxChunkBytes ≤ 256 KB` 且块数吻合。行解析：单块内零拷贝 `JsonNode.Parse(ReadOnlySpan<byte>)`，跨块才租一条行长的临时缓冲（避免 `JsonDocument` 生命周期被延迟消费的事件持有，曾导致 crash）。
- **P1-4 生命周期取消**：`GrokTranscriptLog` 持有 `CancellationTokenSource`，首扫与 `WakeIndex` 共用；`Cancel()` 由 `SessionRuntime.Transcript` setter / `ResetTranscript` 在换源、清空时调用；`EnsureBuilt` 吞掉 `OperationCanceledException` 并落盘已完成部分。新增 `Cancellation_StopsScan_AndReopenRecoversFromSidecar`（12000 行取消后重开补全索引）。
- **P1-5 截短与 sidecar 校验**：扫描前发现 `_scanCursor > 源长度` 即清空索引、截断 sidecar 并从头重建；sidecar 加载校验每条锚点行号 / 偏移 / 序号严格递增、偏移不越过 header、且锚点前一字节为换行（等长源替换也会失效重建）；修正了此前把隐式 `(0,0)` 当首条导致 sidecar 永不复用的错误。新增 `Truncation_RebuildsIndexAndSurvivesReopen`（截到 100 行、重追加到 150 行、写坏锚点后自动重建）。
- **P1-6 取证口径**：
  - Spike 新增 `TRANSCRIPT-EQ-PAGES`：合成 30,000 行（约 6 MB）档案，新读取器连续 20 页与「整段 `ReadAllBytes` + 切行」逐行 / 逐游标比对，全部相等。
  - 新增 `TRANSCRIPT-LOH`（代理口径）：强制 LOH 压缩后存活 `393,328 B`（< 4 MB）。真实宿主载入后的流转态采样 `loh=4/0`。
  - 真实宿主「任意历史位置首帧」：`transcript.reveal` 六次分别为 `96.7 / 38.5 / 65.0 / 134.4 / 131.9 / 31.8 ms`（含回填与用户翻页），**未达 ≤16 ms**；`first.frame` 启动 2.9 s 与历史位置无关。该项按原验收保持未完成，留给 P3 增量解析 / 解析离开 UI 线程。
- **P2-1 死代码**：删除无调用方的 `ToolRow.SnapshotForArchive()`；`RowSnapshot` / `RowSnapshotJson` / `SessionRuntime` / `MainWindow.FoldProbe` 中「归档 / 档案预算 / 裁进档案」措辞改为快照 / 行预算 / 预算裁剪。`Snapshot()` 与 `AdoptSpilledOutput` 保留（压缩检查点恢复与持久日志仍用）。
- **P2-2 休眠取证**：`HibernationTests` 增加会话目录「相对路径 + SHA256」快照、源 `updates.jsonl` 哈希、释放前 / 唤醒后逐行（身份 + 正文）对照；断言释放与唤醒均无新增正文文件、源文件字节不变。

**原始日志**（`artifacts/` 被 `.gitignore` 忽略，保留在本机）：

| 证据 | 路径 |
|---|---|
| 构建 | `artifacts/p1/2026-12-12/build.log` |
| 全量单测 | `artifacts/p1/2026-12-12/test.log` |
| Spike transcript（含真实 298 MB 会话） | `artifacts/p1/2026-12-12/spike-transcript.log` |
| 真实宿主载入 + 翻页 trace | `artifacts/p1/2026-12-12/shot-load-trace.log`、`shot-load-run.log`、`shot-load/` |
| md-cards 快档 | `artifacts/p1/2026-12-12/probe-md-cards.log` |
| fold 快档 | `artifacts/p1/2026-12-12/probe-fold.log` |

**本轮读数**：

- 构建：`build.ps1 -Dev -Fast -NoKill -OutDir artifacts/preflight/bin` → exit 0，`Build succeeded / 0 Warning(s) / 0 Error(s)`（`build.log`）。
- 单测：`Passed: 245, Failed: 0, Total: 245`（24 s）；净增 5 例（偏移对照、预算裁剪游标、20 页连续性、取消恢复、截断重建）。
- Spike：`RESULT: PASS`；`TRANSCRIPT-REAL-TAIL idxMs=9 anchors=449 lines=199 pageBytes=1,033,251`；`TRANSCRIPT-REAL-PAGES pages=20 maxPageBytes=2,097,152 maxChunk=262144`；`TRANSCRIPT-EQ-PAGES pages=20 equal=True`；`TRANSCRIPT-LOH lohBytes=393328`。
- 真实宿主 298.6 MB 会话：`transcript.page ... chunks=4-8 maxChunk=262144`；`transcript.replay applied=181 rows=374 chars=916,844 start=297,568,581 cursor=293,886,023 heapMb=107 privMb=313`；载入后稳定 `memory.tick pwsp=443 ws=597 mb=532 comm=307 frag=17 loh=4/0`（`mb` 为专用提交）；翻页页字节 `1,795,378 / 1,887,180 / 1,846,881 / 1,902,528 / 1,982,894 / 1,356,596`，均 ≤2 MB。
- 探针：`md-cards` 快档 5/5；`fold` 快档 35/35。

**未验证 / 未达**：

- 任意历史位置首帧 ≤16 ms：实测 31.8–134.4 ms，未达；属 P3 增量解析范围，P1 状态保持未完成。
- 「全进程 >4 MB 托管分配为 0」只有 LOH 存活采样（<4 MB）与单块上限断言，未做分配事件级（ETW / `GCAllocationTick`）取证。
- `LiveRows` / `LiveChars` 仍作为渲染预算保留（P2 范围）；真实 agent 长跑峰值 `priv`、AOT 产物未测。



### 7.3 P1 复审第二轮整改（2026-12-12，读取层去页级分配）

- **P1-2 单块 ≤256 KB**：`TranscriptSlice` 不再持有 2 MB 字节块，只存每行绝对 `(Offset, Length)` 与页尾；`ReadSlice` / `ScanLines` 复用**一块** ≤256 KB 的 `ArrayPool` 租缓冲顺序扫行（不再 `new byte[want]`，也不拼页级数组）；`ParseAt` 按行读：行 ≤256 KB 租一块一次 `RandomAccess.Read` 后 `JsonNode.Parse`；行 >256 KB 按固定 256 KB 租块分次读、拼 `ReadOnlySequence<byte>` 交给 `JsonDocument.Parse`，`RootElement.Clone()` 后再归一（存活于事件 → 不重演 document 生命周期崩溃）。`GrokTranscriptLog.PeakRentBytes` 记录全路径单块租用峰值。
- **P1-3 跨页大行 / 空页游标**：`ReadSlice` 发现窗口空且未到文件头时，`FindLineStartBefore` 向文件头回退找到包含该位置的行首再扫，可跨多个窗口；`SessionStreamViewModel` 空页分支改为 `TranscriptCursor = slice.StartOffset`（读取器只在真实文件头返回空页），不再无条件清 0。新增 >256 KB 跨块解析、2.5 MB 巨行连续翻页、巨行经 `LoadEarlierCommand` 不中断三个回归。
- **P2 注释**：`Rows.cs`「裁剪归档时随快照保留」→「预算裁剪时随快照保留」；`HibernationTests`「释放不再等归档写链」→「释放不再等待额外写入」。
- **P2 状态**：未开始（本轮只处理 P1 与措辞）。

**原始日志**（`artifacts/` 被忽略，保留本机）：

| 证据 | 路径 |
|---|---|
| 构建 | `artifacts/p1/2026-12-12/build.log` |
| 全量单测 | `artifacts/p1/2026-12-12/test.log` |
| Spike transcript（真实 298 MB 会话 + 6 MB 等价 + 2.5 MB 巨行） | `artifacts/p1/2026-12-12/spike-transcript.log` |
| 真实宿主载入 / 翻页 trace | `artifacts/p1/2026-12-12/shot-load-trace.log`、`shot-load/` |
| md-cards / fold 快档 | `artifacts/p1/2026-12-12/probe-md-cards.log`、`probe-fold.log` |

**本轮读数**：

- 构建：`Build succeeded / 0 Warning(s) / 0 Error(s)`；单测 `Passed: 248, Failed: 0`（24 s，净增 3）。
- Spike：`RESULT: PASS`；`TRANSCRIPT-REAL-TAIL idxMs=2 anchors=449 lines=199 pageBytes=1,033,251`；`TRANSCRIPT-REAL-PAGES pages=20 maxPageBytes=2,097,152 maxChunk=262144 peakRent=262144`；`TRANSCRIPT-EQ-PAGES pages=20 equal=True`；`TRANSCRIPT-LOH lohBytes=655,528`（先于巨行夹具采样）；`TRANSCRIPT-GIANT-PAGES pages=3 lines=5 giant=1 peakRent=262144 cursor=0`；`TRANSCRIPT-GIANT-PARSE parsed=2,500,000`。
- 真实宿主 298.6 MB：`transcript.replay applied=181 rows=374 chars=916,844 start=297,568,581 cursor=293,886,023 heapMb=101 privMb=308`；页字节 1,033,251 / 1,795,378 / 1,887,180 / 1,846,881 / 1,902,528 / 1,982,894 / 1,356,596，`peakRent=262,144`；稳定 `memory.tick pwsp=455 ws=609 mb=541 comm=313 frag=31 loh=4/0`（`mb`=专用提交）。
- 真实宿主首帧：`transcript.reveal` 100.5 / 41.9 / 95.6 / 110.1 / 109.5 / 15.0 ms，**未达 ≤16 ms**；阻塞点是单条事件 JSON 解析与行物化（P2 行模型 + P3 增量解析），不是读页分配。
- 探针：`md-cards` 快档 5/5；`fold` 快档 35/35。
- `git diff --check` 退出码 0。

**未达 / 未验证**：

- 「任意历史位置首帧 ≤16 ms」仍未达（本轮如实读数），P1 保持未完成；下一档需 P2 行模型原语化 / P3 增量解析。
- 「>4 MB 托管分配为 0」仍只有 LOH 存活代理口径（655 KB 与流转态 `loh=4/0`）与单块租用 ≤256 KB 断言，未做分配事件级取证。
- 真实 agent 长跑峰值专用字节、AOT 产物未测；`LiveRows` / `LiveChars` 仍作为渲染预算（P2 范围）。

### 7.4 P1 复审第三轮整改（2026-12-12，记账与回退边界）

- **P1-1 读页记账**：新增 `ReadMeter`，前向扫描、`FindLineStartBefore` 回退探测、扩窗后的重复扫描全部累计。
  `TranscriptSlice.ByteLength` = 本次读页真实源读取总量；新增 `WindowBytes`（扫描终点 − 最终扫描起点）与
  `ExtraBytes`（= ByteLength − WindowBytes，回退探测 / 重复扫描）。`transcript.page` 日志改为
  `start= end= bytes= window= extra= lines= chunks= maxChunk= peakRent= failed=`。
  普通页（无超长行）`extra=0`；2.5 MB 单行页实测 `window=2,500,154 extra=2,500,466 bytes=5,000,620 chunks=20`，
  日志不再低报 I/O。是否允许巨行页超过「每页源读取 ≤2 MB」属验收口径，留给用户裁决；本轮不改门槛、不标 P1 完成。
- **P1-2 回退上限**：`guard < 4096` 改为按文件大小推导（`⌈fileLen/256 KB⌉+2`），每次回退至少推进一块；
  耗尽时 `TranscriptSlice.Failed=true` 且 `StartOffset` 保留非零扫描起点，不再构造假文件头 0。
  `SessionStreamViewModel` 空页分支按 `slice.StartOffset` 回写并记录失败日志，游标不会被误清。
  新增 `ReadSliceWithBackoff(end, limit)` 内部重载与 `BackoffExhaustion_DoesNotReportFakeFileHead`
  （3 MB 单行 + 注入 0 步回退：断言 `Failed`、非零 `StartOffset`、记账与块数；随后正常路径仍可翻到真实 0）。
- **P1-4 分配事件**：`Coax.Spike/AllocationMonitor.cs` 订阅 `Microsoft-Windows-DotNETRuntime` 的 GC 关键字，
  读 `GCAllocationTick_V4` 的 `AllocationAmount64`，按相位统计最大单次分配事件。
  - 真实 298.6 MB 会话读页 + 解析相位：`maxEvent=154,008 B events=29`（另一次运行 141,592 / 44）。
  - 6 MB 等价档案 20 页相位：`maxEvent=262,168 B events=950`。
  - 巨行解析相位：本次 `events=0`（GCAllocationTick 是预算采样，短相位可能不触发）；Spike 生命周期最大事件
    16,860,024 B 全部来自测试夹具（`StringBuilder` / 编码 / 夹具字符串），不是读取路径。
  - 真实宿主进程级（含 UI）事件未取证 → 该项仍未验证；P1 保持未完成。
- **P1-3 首帧**：本轮未改解析 / 行物化路径，门槛不变。真实宿主 298.6 MB 会话
  `transcript.reveal` = 104.2 / 52.9 / 46.3 / 122.3 / 97.4 ms（5 次），仍 **未达 ≤16 ms**；
  阻塞点仍是单条事件 JSON 解析与行物化（P2 / P3）。
- **P2 状态**：未开始（本轮只处理 P1 记账与边界）。

**原始日志**（`artifacts/` 被忽略，保留本机）：

| 证据 | 路径 |
|---|---|
| 构建 | `artifacts/p1/2026-12-12/build-r2.log` |
| 全量单测 | `artifacts/p1/2026-12-12/test-r2.log` |
| Spike 构建 / transcript（真实 298 MB + 6 MB 等价 + 2.5 MB 巨行 + 分配事件） | `artifacts/p1/2026-12-12/spike-build-r2b.log`、`spike-transcript-r2b.log` |
| 分配事件原始 payload（含类型 / 大小，临时诊断） | `artifacts/p1/2026-12-12/spike-alloc-dump.log` |
| 真实宿主载入 / 翻页 trace | `artifacts/p1/2026-12-12/shot-load-r2-trace.log`、`shot-load-r2-run.log`、`shot-load-r2/` |
| md-cards / fold 快档 | `artifacts/p1/2026-12-12/probe-md-cards-r2.log`、`probe-fold-r2.log` |

**本轮读数**：

- 构建：`Build succeeded / 0 Warning(s) / 0 Error(s)`；Spike Release 构建同样 0/0。
- 单测：`Passed: 249, Failed: 0`（24 s，净增 1：`BackoffExhaustion_DoesNotReportFakeFileHead`）。
- Spike：`RESULT: PASS`；`TRANSCRIPT-REAL-TAIL window=1,033,251 extra=0`；`TRANSCRIPT-REAL-PAGES pages=20 maxPageBytes=2,097,152 maxExtra=0 peakRent=262,144`；
  `TRANSCRIPT-ALLOC-READ maxEvent=154,008 events=29`；`TRANSCRIPT-ALLOC-EQ maxEvent=262,168 events=950`；
  `TRANSCRIPT-EQ-PAGES pages=20 equal=True`；`TRANSCRIPT-GIANT-PAGES pages=3 lines=5 giant=1 giantPages=1 maxWindow=2,500,154 maxExtra=2,500,466`；
  `TRANSCRIPT-GIANT-PARSE parsed=2,500,000`；`TRANSCRIPT-ALLOC-GIANT events=0 sampling=budget`；`TRANSCRIPT-ALLOC-LIFETIME maxEvent=16,860,024`（夹具）。
- 真实宿主 298.6 MB：`transcript.replay applied=211 rows=247 chars=720,585 start=296,805,421 cursor=294,751,519 heapMb=109 privMb=308`；
  页字节 2,097,152 / 2,053,902 / 865,496 / 1,846,881 / 1,902,528 / 1,982,894，全部 `extra=0`、`peakRent=262,144`；
  稳定 `memory.tick pwsp=473 ws=628 mb=556 comm=328 frag=113 loh=4/0`（`mb`=专用提交）。
- 首帧：`transcript.reveal` 104.2 / 52.9 / 46.3 / 122.3 / 97.4 ms，未达。
- 探针：`md-cards` 快档 5/5；`fold` 快档 33/33、`failed=0`、`incomplete=false`（`thought.end.chase` 轮数按界面稳定度自适应，总数在 33–35 间浮动）。
- `git diff --check` 退出码 0。

**未达 / 未验证**：

- 「任意历史位置首帧 ≤16 ms」未达，P1 保持未完成；需 P2 行模型 / P3 增量解析。
- 「每页源读取 ≤2 MB」在含 >2 MB 单行的页上为 5,000,620 B（window 2.5 MB + 回退 2.5 MB）；等待用户确认是否列为巨行例外。
- 「进程生命周期内 >4 MB 托管分配为 0」：读页相位事件级最大 154–262 KB；Spike 生命周期最大 16.8 MB 来自夹具；
  真实宿主进程级 ETW 未取证，GCAllocationTick 为预算采样，不能证明「所有分配事件」。
- 真实 agent 长跑峰值专用字节、AOT 产物未测；`LiveRows` / `LiveChars` 仍作为渲染预算（P2 范围）。

### 7.5 P1 关闭缺口整改（2026-12-12，失败分支与计量入口）

- **P1-1 失败页不推进游标**：`TranscriptSlice.Failed=true` 时 `SessionStreamViewModel.RevealTranscriptPage`
  记录错误日志后立即返回，`TranscriptCursor` / `TranscriptPageEnd` 保持进入本页前的值（`StartOffset` 是
  `end−2 MB` 的扫描起点，写回会跳过中间内容）。
- **P1-1 读尾失败与 agent 回放的分页边界**：`ReplayTranscriptAsync` 改为返回 `TranscriptReplayResult`
  （`NoArchive` / `Restored` / `ReadFailed`），调用方不再把 0 当唯一判据；`CreateAsync` 与
  `LoadAsync(replay: true)` 明确传 `agentReplaysBody: true`，`LoadAsync(replay: false)` 与探针传 false。
  读尾失败时控制器先把游标放到尾页作磁盘重试点，再由 `SessionRuntime.OnTranscriptTailReadFailed` 决定：
  采信 agent 全量回放时游标归 0（正文由 agent 推送，磁盘分页不得再从文件尾重复读）；不采信时保留尾页重试。
  新增 `TranscriptRevealTests.TailFailureWithAgentReplay_DoesNotReinsertTail`：读尾失败 → 边界归 0 →
  agent 回放三条正文 → 「显示更早」不增行、巨行只一次。
  另有 `FailedPageKeepsCursor_RetryRevealsEachRowOnce` 覆盖不采信 agent 正文、直接重试磁盘的路径。
- **P2-2 计量入口**：`GrokTranscriptLog.RentBlock(int minimum)` 统一入口；`TranscriptLineIndex` 通过
  构造参数注入 `rent`，`LinesBefore` / `ScanChunk` 不再直接 `ArrayPool.Rent`，
  `PeakRentBytes` 覆盖读页、行解析与索引扫描（单测断言 ≤ `ChunkBytes`）。
- **P2-2 注释**：`Failed` 注释改为「失败页的 StartOffset 是扫描起点，不得回写；边界由控制器按 agent 回放策略决定」；
  `ChunkCount` / `MaxChunkBytes` 改为「本次读页累计逻辑块（含回退探测与重复扫描）」；
  `TranscriptScenario` 的「裁剪只有内存档案」改为「新会话无磁盘 Transcript，预算裁剪只处理内存行」；
  `Rows.cs` / `HibernationTests` 的「裁剪归档 / 归档写链」已在第二轮清除，本轮 `rg 归档` 无命中。
- **P2 状态**：未开始（本轮只处理上述缺口）。

**本轮读数**（`artifacts/p1/2026-12-12/build-r4.log`、`test-r4.log`）：

- 构建：`build.ps1 -Dev -Fast -NoKill -OutDir artifacts/preflight/bin` → exit 0，`0 Warning(s) / 0 Error(s)`。
- 单测：`Passed: 251, Failed: 0`（24 s；净增 1 例完整链路回归；两条游标回归按名过滤 2/2 通过）。
- 本轮未跑探针与 Spike（任务自测要求为构建 + 单测）；P1 性能门槛仍由 §7.4 读数记录，留给 P2/P3。
- `git diff --check` 退出码 0；未做 git 写操作。

### 7.6 P1 收尾整改（2026-12-12，ReadTail 异常路径）

- **P1 ReadTail 异常不再重抛**：`GrokTranscriptLog` 新增 `ReadTail(long length)`；`ReplayTranscriptAsync`
  在 `try` 内先取 `log.Length` 再读尾，`catch` 只使用已取得的 `tailLength`（读失败时为 0），
  不再二次访问可能抛错的 `Length`。异常与 `Failed` 两条失败路径都走
  `OnTranscriptTailReadFailed(agentReplaysBody)` 并返回 `TranscriptReplayStatus.ReadFailed`：
  采信 agent 正文 → 游标 / 页尾归 0；不采信 → 保留已取得的尾页重试点。
- **P2 注释**：`ChunkCount` / `MaxChunkBytes` 已改为「本次读页累计逻辑块（含回退探测与重复扫描）」，
  `Failed` 注释已写明扫描起点不得回写（上轮落地，本轮核对无残留「顺序扫描」措辞）。
- **新增控制器入口回归**：`TranscriptRevealTests.ReplayTranscriptAsync_DeletedFile_ReturnsReadFailed`
  通过 `runtime.Controller.ReplayTranscriptAsync(...)` 驱动（`DispatchProxy` 测试宿主），
  Open 后删除 `updates.jsonl`，分别对 `agentReplaysBody=true/false` 断言：
  不抛异常、返回 `ReadFailed`、`Applied=0`、游标 / 页尾为 0、再次重试仍 `ReadFailed` 且不应用行、
  之后「显示更早」不重复插入正文。原有手工流程测试保留为补充。
- **P2 状态**：未开始。

**本轮读数**（`artifacts/p1/2026-12-12/build-r5.log`、`test-r5.log`）：

- 构建：`build.ps1 -Dev -Fast -NoKill -OutDir artifacts/preflight/bin` → exit 0，`0 Warning(s) / 0 Error(s)`。
- 单测：`Passed: 252, Failed: 0`（24 s；新增控制器入口回归按名过滤 1/1 通过）。
- 未跑探针与 Spike（本轮自测要求为构建 + 单测）。
- `git diff --check` 退出码 0；未做 git 写操作。

### 7.7 「显示更早」预取与 reveal 分相（2026-12-13）

- **分相埋点**：`transcript.reveal events= rows= bytes= ms= fetch= ui= read= parse= apply= build=`。
  `read` 为源文件读取，`parse` 为逐条事件 JSON 解析（两者在后台线程完成并计入 `fetch`）；
  `ui` 为 UI 线程物化 `apply`、取行与记源偏移 `build` 的总耗时；`ms = fetch + ui`。
  命中预取时 `fetch≈0`，`ms` 即 UI 侧耗时。
- **预取**：`SessionStreamViewModel.NotifyEarlierChanged` 后按当前游标后台读一页
  （`ReadEarlierPage` = `ReadBefore` + `ParseAt`），失败页 / 空页不缓存（回退上限等策略可能随后改变）；
  点击「显示更早」命中预取时只执行 `ApplyEarlierPage`（物化 + 插入）。后台读取期间会话切换或
  预算裁剪推进了游标时丢弃该页，从新游标重读；回放 / 载入期间不预取。
- **证据**（本机，真实 117.8 MB 会话 `01a142a2-2a99-7030-aed1-cae61a084be5`）：
  `transcript.replay applied=426 rows=210 chars=418,776 cursor=121,605,059` 之后 11 ms 出现
  `transcript.page start=119,666,595 end=121,605,059 bytes=1,938,464 window=1,938,464 extra=0 lines=387`，
  即预取读页在后台发生；同一轮 `earlier.changed has=True hidden=23,555 cursor=121,605,059`（临时埋点，已移除）。
- **回归**：`TranscriptRevealTests` / `GrokTranscriptLogTests` / `HibernationTests` 20/20 通过
  （含失败页不推进游标、逐行偏移对照、截断重建、取消恢复）。
- **未验证**：隐藏桌面的窗口截图不重绘（`rendered_ok:true` 但两张图像素完全相同），无法用截图定位
  「显示更早」按钮；命中预取后 UI 侧耗时（`ms=` 是否 ≤16 ms）需在真实桌面复测。P1 保持未完成。
- **巨行页口径**（用户裁决 2026-12-13，按推荐执行）：含单条 > 2 MB 事件的页按事件实际大小读取，
  登记为**产品例外**；「每页源读取 ≤ 2 MB」只约束普通页，`window=` / `extra=` 记账保留。

### 7.8 P2 前半落地（M1–M8，2026-12-14）

来源与证据：`docs/design/done/2026-12-14-memory-growth-vs-dsh-todo.md` §9。M1–M8 已全部落地，P2 由「未落地」变为「部分落地」；
`RenderRow` 切片化（`readonly struct` + 映射段切片）**尚未开始**，行仍是可变 `ObservableObject` 对象图。

| 项 | 落点 | 已完成事实 |
|---|---|---|
| M1 文本行收尾单份正文 | `Rows.cs` 的 `UserRow` / `ThoughtRow` / `AssistantRow` | 收尾把正文交给 `Text` 后释放流缓冲引用；续写时从 `Text` 懒重建缓冲，不再保留双份 |
| M2 助手分段区间引用 | `AssistantRow` | 头段 / 续段只存 `(start, length, kind)`，绑定读取时从 `Text` 切片；流式分块行为不变 |
| M3 工具正文单一持有 | `ToolRow` / `ToolSection` / `ToolOutputStore` | 全文只在 store 一份；输出段存相对全文的区间，预览按首尾预算现切；落盘后输出段改挂 ≤64K 独立内联前缀，不再钉住全文 |
| M4 读基线单一所有者 | `ToolRow.ResultBaseline` / `ChangeTracker.NoteRead` | 行与快照表共享同一 string 实例（`Assert.Same` 钉住） |
| M5 行对象瘦身 | `ToolRow.Sources` / `UserRow.Images` / `AssistantRow._scanner` / `UserRow.FoldPreview` | 懒创建；`_scanner` 收尾释放并转存围栏布尔；`FoldPreview` 只在 `CanFold` 时计算 |
| M6 变更台账紧凑化 | `ChangeTracker.ChangeEntry` / `DiffPayload` / `DiffLine` | 条目不再常驻 `After`，按 hunk 从 `Before` 重建；无行级差异的 `DiffLines` 按条目缓存一份（§9.4.2 回调）；新增 `EstimatedChars` / `DiffLine.OwnedChars` |
| M7 派生解析不常驻 | `ToolSection.IsJson` / `JsonCard` / `RowSnapshot` | JSON 只留布尔；`JsonTree` 随控件物化 / 回收；快照与行共享正文引用 |
| M8 度量 | `RowModelStats` / `MemoryLog` / `MainWindowViewModel` | 每小时日志追加 `sessions= rows= chars= toolChars= ledgerBytes= realized=`（§9.4 已去掉每分钟 `rowmodel` trace）；UI 线程写缓存，后台只读 |

工装读数（`RowMemoryTests`，`GC.GetTotalMemory(true)` 前后差，64 条平均，摘自 §9.1）：

- 用户 2K 8,704 → 4,439 B（−49%）；思考 2K 8,389 → 4,120 B（−51%）；助手 2K 单段 / 双段均为 4,120 B。
- 工具 64K 194,280 → 130,032 B（−33%）；工具 200K 594,441 → 402,368 B（−32%）。
- 大 JSON 工具行 109K 1,976 B；编辑 200K 局部改动 7,248 B，全量重写 1,476,152 B。

验证（§9.2 读数，时点为 Round 2/4 整改之前；后续 §9.4 / §9.4.1 / §9.4.2 调整了实现与测试上限，本节未重跑）：

- `dotnet test`（`RowMemoryTests` / `RowRangeSemanticsTests` / `ChangeEntryCompactTests` / `RowModelStatsTests`）37/37；
  完整 `Coax.Desktop.Tests` 289/289。
- `probe.ps1 shot`（`fold` 快档）33/33，exit 0；探针 `Coax.Desktop` Release 构建 0 warning / 0 error。

仍未验证（§9.3）：真实宿主里逐行的常驻字节没有 CLRMD 归属；小时日志新字段尚未等到真实实例整点采样；
`JsonTree` 回收依赖虚拟化面板释放已实现行，大 JSON 未单独计时。

### 7.9 P1 三项门槛复测方法（未复测前不得写成达标）

**P1 仍为未完成。** 本节只定义复测口径；按此口径产出新读数前，三项门槛不得写成「已达标」。

- **会话与探针**：同一条 225 MB 级会话、同一探针（`probe.ps1 shot <场景> -Full` 或本文约定的真实宿主 trace 入口）。
- **采样**：5 次重复取中位数 + MAD，同时保留原始序列；不用平均值掩盖单次抖动。
- **门槛 1「任意历史位置首帧 ≤16 ms」**：同一会话至少覆盖前 / 中 / 后三段历史位置，首帧耗时取 5 次中位数；
  MAD 需能分辨 16 ms 目标，否则该次判定写「噪声不足」。
- **门槛 2「普通页源读取 ≤2 MB」**：按 `transcript.page` 的 `window=` / `extra=` / `bytes=` 记账；
  巨行页（单条事件 >2 MB）按 2026-12-13 用户裁决列为**产品例外**，不计入普通页门槛，记账保留。
- **门槛 3「>4 MB 托管分配为 0」**：需事件级证据（ETW / `GCAllocationTick` 的分配事件）覆盖真实宿主进程；
  仅有 LOH 存活采样或单块租用上限不够。
- **结论格式**：三项分别写「实测值 / 中位 / MAD / 判定」；未取得事件级证据的一项写「未验证」。

### 7.10 P4 前置：工具正文默认落盘（128K，2026-12-14）

- **改动**：`SessionMemoryBudget.ToolOutputMemoryChars` 从 8M 降到 `128 * 1024`；`ToolOutputSessionChars` 仍 8M，
  `ToolBodyChars` 64K、`ToolOutputPreviewChars` 16K 不变。`ToolOutputStore` 逻辑未改：上轮已保证落盘预览排队时立即可读、
  `Read` 失败不拿预览冒充全文。
- **阈值依据**：落盘后单行稳态约 ≤64K 内联展示段 + 2×16K 首尾预览 ≈96K 字符；128K 高于该盈亏平衡点。
  若降到 64K，64–96K 的正文会在落盘后仍多付一份 ≤64K 内联段。
- **测试证据**（2026-12-14，`GC.GetTotalMemory(true)` 64 条平均，实测）：
  - tool 64K 130,000 B（留内存）；tool 128K 264,159 B（留内存）；tool 128K+1 205,044 B（落盘）。
  - tool 200K 208,423 B（落盘）；tool 200K + baseline 602,279 B（落盘）；tool JSON 109K 2,040 B（留内存）。
  - `RowRangeSemanticsTests` 的手动落盘用例从约 200 KB 改为约 100 KB，仍高于 64K 内联上限、低于 128K 自动落盘阈值。
  - `RowMemoryTests` + `RowRangeSemanticsTests` 28/28；`ToolOutputStoreTests` 18/18；
    `probe.ps1 shot fold` 35/35（exit 0，fast 档，286.1 s）。此后 fold 断言增至 36（见 §7.11 / §7.13），35/35 是该轮历史读数。
- **P4 状态：未完成。** 本轮只落工具正文所有权；终端回滚、图片、合成面归因与后端 A/B 仍待做。

### 7.11 折叠态思考只整形尾部切片（2026-12-14）

- **改动**：`ThoughtRow` 新增 `DisplayMarkdown`（Preview 时取 `PreviewMarkdown`，其余取完整 `Text`）与懒构建缓存的
  `PreviewMarkdown`；`OnTextChanged` / `OnFoldModeChanged` 通知绑定。`App.axaml` 两处 `ThoughtRow` 模板的
  `MarkdownBlock` 改绑 `DisplayMarkdown`，仍共用同一个 `MarkdownBlock + TailClipHost`。展开态、复制、导出、快照继续读 `Text`。
  切片模块删除无引用的 `IsFenceLine`（围栏判定统一走 `FenceChar` / `IsInsideFence`）。
- **切片预算（当前真实常量）**：`PreviewSliceChars` = 16,384；`PreviewSliceMaxFallbackChars` = 32,768；
  `PreviewStructuralLookbackChars` = 4,096（列表 / 引用同类行首、空行段落的回退预算）；
  `PreviewFenceLookbackChars` = 8,192；`PreviewTableHeaderLookbackChars` = 8,192。短于 `PreviewSliceChars` 的正文不切片。
- **回落规则**：起点取 `Text.Length - PreviewSliceChars`，只对齐 4,096 内的空行段落边界，超出预算就落到下一行行首。
  落在未闭合 ``` / ~~~ 内时：开栏距起点 ≤ 8,192 回退到开栏，否则回落完整 `Text`。
  列表（无序 / 有序）与引用块：只回退到 4,096 内最近的同类行（列表项 / `>` 行）行首，找不到就保留当前行首，不拉回整块。
  表格：必须回到表头，表头距起点 > 8,192 时回落完整 `Text`（不渲染半张表）。
  最终仍回落完整 `Text` 的条件：回退后切片 > 32,768、或切片内换行 < 4。Markdown 标记原样保留，不换纯文本。
- **单测**：`ThoughtPreviewTests` 9/9——40K 正文预览短于全文且包含末 1,024 字符、展开等于全文、<4K 不切片、
  ``` / ~~~ 围栏回退、松散列表从条目行起且缩到 ≤85%、开栏超 8K 回落全文、表格尾部从表头起、表头超 8K 回落全文、`Text` 更新后缓存失效。
- **宿主证据**：mock 长思考含 38 条、每条约 630 字符的列表（>4K 字符）加尾部围栏与锚点。
  `ReportThoughtPreviewAsync` 断言 `MarkdownBlock.Text == DisplayMarkdown`、最后可见文本等于完整 `Text` 尾部、`sliced=true`
  且 `previewChars <= textChars * 0.85`，并输出 textChars / previewChars / ratio。本次
  `72b-thought-truncated.thought.preview.tail ok=True textChars=26202 previewChars=16244 ratio=0.62 sliced=True`，
  节省 9,958 字符（约 38.0%）。上一版同一用例为 textChars=19,892 / previewChars=19,381（2.6%），收益接近零。
- **验证**：`build.ps1 -Dev -Fast -NoKill -OutDir artifacts/preflight/bin` exit 0（0 warning / 0 error）；
  `dotnet test desktop/Coax.Desktop.Tests --filter ThoughtPreviewTests` 9/9；
  `pwsh -File scripts/agent/probe.ps1 shot fold -Full` 36/36，exit 0，292.1 s（PROBE-WALL）。
- **收益口径**：引用 `docs/design/done/2026-12-14-avalonia-row-memory-final-report.md` §7.4 的 3–7 MiB（0.3%–0.7% 峰值），
  **未在本机 1 GB 真实会话实测**。3–7 MiB 与 final-report 的 19.49 MiB 实验室口径无关（后者是实验室全量物化，COAX 已行级虚拟化）。
- **仍未验证**：真实思考正文中列表 / 引用 / 表格 / 围栏形态占比与回落全文的频率；流式期间每次 `Text` 变化都会重建切片，
  `IsInsideFence` 从文首到起点的 O(n) 扫描未单独计量；1 GB 会话下的实际内存节省。
- **状态：P2/P3 主体未完成。** 本轮只处理折叠思考预览的切片收益与结构安全；`RenderRow` 切片化、增量解析等仍未开始。

### 7.12 P3-lite 文本分片快路径（2026-12-14）

- **范围与入口**：`Services/GrokTranscriptLog.cs` 新增 `TryParseTextChunkFast(ReadOnlySpan<byte>)` 与
  `TryParseTextChunkFast(ReadOnlySequence<byte>)`。`ParseLine` 读单块（≤256 KB）行时先喂 span；大行按 256 KB 租块拼成序列后先喂 sequence。
  命中即返回 `GrokUpdate`，未命中再走原有 `JsonNode` / `JsonDocument` DOM 路径。快路径只覆盖
  `sessionUpdate` 为 `agent_message_chunk` / `agent_thought_chunk` / `user_message_chunk`、正文为字符串的三类文本分片。
- **白名单条件**（任一层不符或类型不对即返回 null）：
  - 根对象只允许 `method`（字符串，且以 `session/update` 结尾）、`timestamp` / `timestamp_us`（数字）、`params`（对象）；
    未知键直接回落。
  - `params` 只允许 `sessionId`（字符串）、`update`（对象）、`_meta`（对象）。`_meta` 键限 `ParamsMetaKeys`：
    `totalTokens` / `requestTrimmedTokens` / `eventId` / `agentTimestampMs` / `promptId` / `streamStartMs` /
    `turnStartMs` / `updateType` / `chunkId` / `hideFromScrollback`；值必须是字符串 / 数字 / 布尔 / null，出现对象或数组即回落。
  - `update` 只允许 `sessionUpdate` / `content` / `text` / `_meta`；`content` 只允许 `type` / `text` 且都必须是字符串。
    update `_meta` 键限 `UpdateMetaKeys`：`hideFromScrollback` / `modelId` / `promptIndex` / `syntheticPrompt`。
  - `Utf8JsonReader` 抛异常时同样返回 null，交回 DOM 路径，整行不丢。
- **等价性保证**：命中后构造与 DOM 路径同形的 `GrokUpdate`（`Kind` / `RawKind` / `SessionId` / `Text` / `Payload` / `Meta`），
  payload 保留 `sessionUpdate`、`content`、`text`、`_meta` 的原值。
- **差分测试**：`GrokTranscriptLogTests` 的 `FastPath_MatchesDom_ForContentObjectAndMetas`、
  `FastPath_MatchesDom_ForContentTextAndUpdateText`、`FastPath_RejectsUnknownKeysAndNonTextKinds`、
  `FastPath_LargeLineAcrossChunkBoundary_MatchesDom`、`ParseLine_FallsBackToDom_OnFastPathMisses`
  逐字段 `DeepEquals` 对照 DOM 结果，覆盖 content 对象 / 文本两种形态、两处 `_meta`、400 KB 大行跨块、未知键与缺字段回退。
- **未做全量替换的原因**：工具调用 / 计划 / 图片 / JSON 正文等分片的载荷形状多且带嵌套对象；本轮白名单只覆盖文本分片，
  其他类型与未知键继续走 DOM，优先保证解析结果与旧路径逐字段一致。`LOHThreshold=4MB` 补丁仍未移除。
- **验证**：本轮定向单测 25/25、ToolOutput 18/18；收尾全量桌面 304/304、server 634/634（见 §7.13）。
  定向命令：`dotnet test desktop/Coax.Desktop.Tests --filter "FullyQualifiedName~GrokTranscriptLogTests|FullyQualifiedName~ThoughtPreviewTests"`
  → 25/25；`dotnet test server/ChatACP.WorkerServer.Tests --filter "FullyQualifiedName~ToolOutputStoreTests"` → 18/18。
- **未验证**：真实会话中的快路径命中率；快路径对回放 CPU / 首帧的收益（未做同会话 A/B）；LOH 分配是否下降。

### 7.13 本轮独立验收（2026-12-14）

- **独立主测读数**：
  - 全量 build / 单测（2026-12-14 20:33 之后）：`pwsh -File build.ps1 -Dev -Fast -NoKill` → exit 0，0 Warning / 0 Error。
  - 全量单测（2026-12-14 20:33 之后）：`dotnet test desktop/Coax.Desktop.Tests` 全量 → Passed 304 / Failed 0。
  - 全量单测（2026-12-14 20:33 之后）：`dotnet test server/ChatACP.WorkerServer.Tests` 全量 → Passed 634 / Failed 0。
  - `probe.ps1 shot fold -Full` → 36/36；产物时间 2026-12-14 20:29:02；长思考切片 `textChars=26202 / previewChars=16244 / ratio=0.62`。
  - `git diff --check` → 0。
- **本轮四刀**：
  - P4 前置：`ToolOutputStore` 落盘时立即构建预览，`TryReadPreviewSource` 不再等文件（§7.10）。
  - P3-lite：三类文本分片 `Utf8JsonReader` 白名单快路径 + DOM 差分测试（§7.12）。
  - P4 工具正文：`ToolOutputMemoryChars` 8M → 128K，>128K 默认落盘，内存保留 ≤64K 内联段 + 32K 预览（§7.10）。
  - P2 折叠思考：`ThoughtRow.DisplayMarkdown` 折叠态只渲染尾部切片，fold 探针 26,202 → 16,244（§7.11）。
- **仍未完成**：P1 三项硬门槛（首帧 ≤16 ms、每页源读 ≤2 MB、>4 MB 托管分配为 0）；P2 `RenderRow` 行模型原语化；
  P3 全量增量解析与 `LOHThreshold` 移除；P4 终端回滚 / 图片 / 合成面与后端 A/B；P5 真实 3 天长跑。
- **未验证**：真实 1 GB 会话 `priv` 前后对照未做——工作区已有 2 个用户 AOT 实例持有单实例互斥体，
  按安全规则未结束用户会话；回放期临时文件数量、AOT 产物、真机 GPU / 合成面未验证。
- **收益口径**：折叠切片与工具正文均为结构性节省；折叠切片对 1 GB 峰值仍引用 final-report §7.4 的 3–7 MiB（0.3%–0.7%），
  **未在本机 1 GB 真实会话实测**，与 final-report 的 19.49 MiB 实验室全量物化口径无关。


## 8. 2026-12-12 复核整改

- 改动：P0-立即（删除手动换页）落地。`Services/MemoryGuard.cs` 删除 `SetProcessWorkingSetSize` P/Invoke、`TrimWorkingSet`、`MaybePage`、`MaybeEmergencyPage`、`TrimWorkingSetNow`、`RequestPage`、`PageRecoverAtTicks` 与 `COAX_MEM_*PAGE*` 常量；`WorkerLoop` 去掉换页调用；`Trim(force)` 只投递 `RequestFinishCollect`；`_windowMinimized` 只作日志。`HibernationService`、`MainWindow.Lifecycle`、`TranscriptVirtualizingPanel`、`HibernationTests`、`MemoryGuardCompactTests` 同步收口。
- 取证：
  - `rg "TrimWorkingSet|SetProcessWorkingSetSize|EmptyWorkingSet|MaybePage" desktop server scripts` → 无源码命中。
  - `build.ps1 -Dev -Fast -NoKill -OutDir artifacts/preflight/bin` → exit 0，0 warning / 0 error。
  - `dotnet test desktop/Coax.Desktop.Tests` → 210/210；`HibernationTests` 不再断言工作集下降，保留托管堆下降 ≥6 MB、行释放与唤醒重载。
  - 探针：`a11y -Full` 2/2、`md-cards -Full` 5/5、`ui-surface -Full` 20/20；`fold -Full` 35/35（含 `tool.click.collapse`，`rowTopΔ=0.0`；此前 34/35 的 +120 是探针在视口外点击引起的补偿位移，已改为表头精确落位后点击）。
- 未验证：连续 10 分钟「无人为压低常驻」的缺页 / `pwsp` 曲线；真实 agent 长跑峰值 `priv`。

## 9. 2026-12-16 复核：按收益排序的优化项

> 口径：`%LOCALAPPDATA%\Coax\logs\memory-20261215.log`（21:57 起）与 `memory-20261216.log`（至 09:57），
> 同一进程约 12-15 20:57 启动、12-16 10:26 换新实例。`priv` 为唯一验收口径，`ws` / `pwsp` 只作观测。
> 本节收益均为预估，落地后按同一口径复测；未复测前 P5 保持「未完成」。

### 9.1 复核读数

| 项 | 数值 | 备注 |
|---|---|---|
| `priv` 峰值 / 稳态 | 712 / 625–684 MB | 峰值在 12-15 23:57 载入会话时，全部高于 P5 的 600 MB 门槛 |
| `comm` = `heap` | 300–305 MB | 稳态；`gap=0` |
| 原生部分（`priv − comm`） | 308–379 MB（稳态 325–379） | 占稳态 `priv` 的 52–55 % |
| 行模型 | 8 会话 / 1899 行 / 4.92 M 字符 | 行壳预算 4 KB/行（合计约 7.6 MB）；`heap` 构成见 §9.4 |
| `frag` | 0–3 MB，载入时 30 MB | P5 门槛 60 MB |
| 缺页 | 60–116 /s | P0 / P4 门槛 1.5–2k/s |
| 空闲增长 | 00:57→09:57 `priv` 684→631，行 / 字符计数不变 | 本窗口未复现 1 GB，未发现持续增长 |

载入成本：21:57→00:57 字符 0.55 M→4.92 M，`priv` +214 MB、`comm` +143 MB；
其中 22:57→23:57 单小时 `priv` +230 MB、`comm` +175 MB、`frag` 9→30 MB，随后收尾回收 `comm` 44 MB、`frag` 归零。

### 9.2 优化项（按预估收益排序）

**① 原生常驻归因与收口（P4）——预估收益最大**

- 证据：`priv − comm` 稳态 325–379 MB，是 600 MB 门槛剩余 31–112 MB 空间的主要对手；P4 的终端回滚、图片纹理、合成面与后端 A/B 均未落地。
- 动作：真实宿主读 `big=` 只能看「大块提交分布」，混合托管与原生的结论；原生总量用 `priv − comm`，逐子系统归因靠图片缓存、终端缓冲等计数器（见 §9.4），合成面与字体需要另加计数。
- 预估收益：未归因前不给目标值；每回收 100 MB 直接体现在峰值 `priv`。
- 验收：同一会话改动前后 `priv` 峰值与 p95、`big=` 区段对照。

**② 行模型原语化（P2）——量级待取证（原「180 MB」预估作废）**

- 证据：行壳预算 `SessionMemoryBudget.RowObjectBytes = 4 KB/行`，1899 行合计约 7.6 MB；已实现渲染行才按 `RowRenderBytes = 63 KB` 计（`realized=17`）。因此稳态 `heap=300 MB` 的主体不在行壳，存活对象构成未知。
- 已排除的口径：`heap` 是 GC 上一次回收后的堆大小，只能证明「托管侧有 300 MB」，不能证明 300 MB 都是行模型；按 4.92 M 字符折算的 64 B/字符只能当上界。
- 动作：先用 IL 开发实例 + `dotnet-gcdump` 取存活对象构成（AOT 进程无诊断 IPC，2026-12-16 实测 `dotnet-gcdump collect` 30 s 超时），按类型排名决定是否仍需行模型原语化；未取得构成前不改数据模型。
- 预估收益：待取证，不再写死数字。
- 验收：`RowMemoryTests` + 首屏 `heap` 探针读数、滚动 16 ms。

**③ 会话驻留策略——量级待取证**

- 证据：`RowModelStats` 汇总所有工作区驻留实例的行（`ViewModels/MainWindowViewModel.cs` 377–395），启动即载入 8 个会话；22:57→23:57 单小时载入 4 个会话带来 `priv` +230 MB。
- 口径修正：行壳只有 4 KB/行，单纯释放后台会话的行最多回收几 MB；主要是每行还持有工具正文（≤64 K 内联 + 128 K 存储阈值）、diff（≤200 K）与终端缓冲，收益按这些正文计。
- 动作：只让活跃工作区持有行模型；非活跃工作区休眠时释放行、保留索引与游标，切回时按视口重建。
- 预估收益：待取证；以行壳口径的「100 MB」预估作废。
- 验收：冷启动首小时 `sessions/rows/chars` 与 `priv` 对照；切工作区后 rows 下降、切回首帧 ≤16 ms。

**④ LOH 与缺页（收益未定，先做 A/B）**

- 证据：载入小时 `frag` 9→30 MB、`comm` +175 MB；09:57 出现 `ws` +315 MB、`pwsp` +215 MB 而 `priv` 仅 +6 MB 的换入尖峰，归因未验证。
- 动作：`System.GC.ConserveMemory` 9 与 7 的真实会话 A/B（它只控制 GC 归还空闲托管页的积极性，与已禁止的 `TrimWorkingSet` / `EmptyWorkingSet` 无关；降档仅作缺页归因，若 `priv` 上升则不采用）；移除 `LOHThreshold` 补丁后 `frag` / `comm` 对照；归因 09:57 的映射页换入。
- 预估收益：主要改善 `frag`、缺页与 CPU，`priv` 收益小，排在①②③之后。

### 9.3 验收口径补充

- 小时记录本身证明不了「采样瞬间之外的峰值」，但 `privPeak` / `wsPeak` 是进程自带的启动以来峰值，可直接当 P5 的峰值口径；区间内分布仍需 `COAX_MEM_LOG_INTERVAL_MS=30000` 的秒级采样。
- 上述 ①②③ 均为结构性收益预估，须用同一条真实会话产出改动前后对照表，写入 `docs/design/` 后再改 P5 状态。

### 9.4 执行状态（2026-12-16）

- 已落地：内存日志的行尾诊断段（`MemoryLog`，`run-aot.ps1` 默认 10 分钟一条，见 §9.7）：
  - 行模型拆分：`toolRows / thoughtRows / batchRows / otherRows`、`bgSessions / bgRows`、`terms / termLines / termChars`、`diffChars`。
  - 积压队列：`pending / pendingBytes / spillBytes / spilling / stalls / pendingAge`（`PendingUpdateQueue` 现有计数）、`applied / enqueued / appliedBytes`、`updText / updTool / updMeta / updCompact`（累计应用条数与估算字节，按类拆分）。
  - 进程：`privPeak / privMax / wsPeak`（进程峰值与区间采样峰值）、`threads / handles / cpuSec`、`gc=0/1/2`、`gcPause`、`layouts`（累计布局次数）、`live`（`GC.GetTotalMemory(false)`）、`alloc / allocUi / allocBg`（进程总 / UI 线程 / 其余线程累计分配）。
  - 压缩：`compact`（次数）、`lastGain / lastPause / lastAge`（最近一次收益 MB / 停顿 ms / 距今秒）。
  - 图片：`imgCache=entries/MB/hits/misses`、`imgDecode=decodes/offscreen/evictions/holds/blocked`（`ImageDecoder` 既有计数）。
  - 区段分布：`big=个数/合计MB 各段`（≥16 MB 私有提交区段，按大小降序，最多 32 段）。**含托管 LOH**，不能单独当原生归因（2026-12-16 实测：256 MB `byte[]` 计为 `1/256 256`）。
- 验证：`build.ps1 -Dev -Fast -NoKill` exit 0（0 warning / 0 error）；`RowModelStatsTests` 3/3；mock 实例以 `COAX_MEM_LOG_INTERVAL_MS=1000` 写临时目录，13 行字段完整（例：`priv=341 ... big=3/161 129,16,16`），`err.txt` 0 字节。
- 取证限制：当前运行实例正是本会话宿主，不能为取证结束它；AOT 进程无诊断 IPC，`dotnet-gcdump collect` 实测 30 s 超时。新字段与真实会话读数要等下次重启后才有；② 的存活对象排名仍需 IL 开发实例取一次。
- 诊断导出（2026-12-16）：`pwsh -File scripts/agent/perf-dump.ps1 [-ProcessId <pid>]` 在 10 s 预算内落盘 EX2 内存、逐线程 CPU / 名称、`MemAttrib` JSON 与 `dotnet-stack`（IL 档）；AOT 实例缺失项如实标注。
- 执行顺序：④（GC 参数 A/B，便宜）→ ①（`big=` 定向原生）→ ②（存活对象构成，决定是否重构）→ ③（后台驻留）。每步只保留经同一会话对照证实为正的改动；未取证前不改数据模型、不改产品档位。

### 9.5 新构建首小时读数（2026-12-16 12:21，新实例 11:21 启动）

| 字段 | 读数 |
|---|---|
| `priv` / `privPeak` / `wsPeak` | 937 / **1097** / 865 MB |
| `comm` / `heap` / `frag` / `gap` | 586 / 547 / 110 / 39 MB |
| 会话 / 行 / 字符 | 1 / 986 / 2.87 M（`toolChars` 1.35 M，`realized` 48） |
| 行类型 | `toolRows=589`、`thoughtRows=371`、`batchRows=0`、`otherRows=26` |
| 终端 / 图片 | `terms=0`、`imgCache=0/0/0/0` |
| 分配 / GC / CPU | `alloc=50,733 MB`、`gc=3156/2517/341`、`cpuSec=511`（60 分钟） |
| 大区段 | `big=11/453`（107,83,51,47,34,27,26,23,19,18,18） |

- 结论：1 GB 在首小时即复现（峰值 1097 MB），`frag=110 MB` 超过 P5 的 60 MB 门槛；本会话没有终端与图片缓存，图片 / 终端不是这次的大头。
- 托管侧：`heap=547 MB` 对应 2.87 M 字符（正文约 5.7 MB UTF-16），说明大头不在正文字符串；`alloc≈14 MB/s`、gen0 3156 次/小时指向高频短命分配（解析 / 绑定 / 回放管线），需下一个空闲小时看 `frag` 是否被收尾压缩回收。
- 原生估计：`priv − comm = 351 MB`；`big=453 MB` 含托管大对象（实测 256 MB 数组计入），不能当原生拆分证据。
- 口径提醒：该小时处于活跃回合（本会话），读数包含回放与流式峰值；空闲小时的对照才用于排名。

### 9.6 排查字段索引（2026-12-16 追加）

| 要回答的问题 | 看这些字段 |
|---|---|
| 是不是回放 / 流式积压把内存顶起来 | `pending` `pendingBytes` `spillBytes` `spilling` `stalls` `pendingAge`；`applied` 与 `alloc` 的比值看每条更新分摊多少分配 |
| 分配 churn 来自 UI 还是后端 | `allocUi`（UI 线程累计）与 `allocBg = alloc − allocUi`，两行相减得区间分配 |
| 流式处理是否放大分配 | `appliedBytes`（应用更新的估算正文字节）与 `allocBg` 的比值；`updText / updTool / updMeta / updCompact` 看哪类事件多 |
| 是不是 UI 布局在空转 | `layouts`（与 `allocUi` / `cpuSec` 同区间对照） |
| 托管堆是不是活的还是没回收 | `live`（`GC.GetTotalMemory(false)`）与 `heap`；两者接近说明 `heap` 基本是存活量 |
| 压缩有没有跑、回收了多少、停顿多久 | `compact` `lastGain` `lastPause` `lastAge`（-1 = 本进程还没压缩过）、`gcPause`（累计） |
| 分配churn 与 CPU 成本 | `alloc`（累计分配 MB）、`gc=0/1/2`、`cpuSec` |
| 行模型哪类占得多 | `toolRows` `thoughtRows` `batchRows` `otherRows`、`chars` `toolChars` `diffChars` |
| 图片位图是否常驻 | `imgCache=entries/MB/hits/misses`、`imgDecode` |
| 终端滚回是否占内存 | `terms` `termLines` `termChars` |
| 后台工作区驻留 | `bgSessions` `bgRows` |
| 峰值（P5 口径） | `privPeak`（进程启动以来）、`privMax`（本区间采样最大值）、`wsPeak` |
| 原生总量 | `priv − comm`（`big=` 含托管 LOH，不能单独当原生） |

所有读数按 `COAX_MEM_LOG_INTERVAL_MS` 定期写一行（`run-aot.ps1` 默认 600000，即 10 分钟；显式设置时以调用方为准），跑在 memory guard 后台线程；`alloc` / `gcPause` / `cpuSec` / `layouts` 是累计值，相邻两行相减即得该区间量。`allocUi` 从首次 UI 汇总开始累计（启动后约 1 分钟内），与 `alloc` 存在分钟级错位。

### 9.7 第二组读数：14:14 新实例首小时（13:14 启动）

| 字段 | 12:21 实例 | 14:14 实例 |
|---|---:|---:|
| `priv` / `privPeak` / `privMax` | 937 / 1097 / — | 564 / 825 / 824 |
| `comm` / `heap` / `frag` / `gap` | 586 / 547 / 110 / 39 | 248 / 226 / 33 / 22 |
| 会话 / 行 / 字符 | 1 / 986 / 2.87 M | 2 / 601 / 1.75 M |
| `pending` / `pendingBytes` / `spills` | — | 0 / 0 / 0 |
| `live` | — | 203 MB |
| `alloc`（小时累计） | 50.7 GB | **107.5 GB** |
| `gc=0/1/2` | 3156/2517/341 | 6088/732/107 |
| `gcPause` | — | 15.4 s |
| 压缩 | — | `compact=14`、`lastGain=162 MB`、`lastPause=174 ms`、`lastAge=30 s` |
| `diffChars` / `termChars` / 图片 | — / — / 0 | 21,288 / 0 / 0 |
| `big` | 11/453（107,83,51,47,…） | 2/228（210,18） |
| 行类型 | 589 / 371 / 0 / 26 | 342 / 246 / 0 / 13 |

- **规模下来了，churn 翻倍**：行数减半、`heap` 547→226 MB，但小时分配 50.7→107.5 GB、gen0 3156→6088。剩余峰值 825 MB 由分配压力与碎片推动，常住内容不是主因。
- **积压为 0**：`pending=0`、`spillBytes=0`，回放 / 流式积压不是这小时的大头。
- **存活量 203 MB 与正文无关**：正文约 3.5 MB UTF-16、`diffChars` 21 K 字符，`live=203 MB` 说明大头在行壳之外（渲染树、绑定、缓存或未回收垃圾）；需要一次 IL 实例的存活对象排名来定位。
- **压缩有效但超时**：`compact=14`、最近一次回收 162 MB，停顿 174 ms，超过 P5 的 ≤150 ms 门槛；压缩频率由碎片阈值驱动。
- **大块原生区段消失**：`big` 从 453 MB / 11 段降到 228 MB / 2 段（且含托管 LOH）；`priv − comm = 316 MB` 的原生占用现在散落在 <16 MB 区段，逐段归因要靠子系统计数器。
- 终端 0、图片 0 再次确认这两项不是当前大头。
- 运行脚本：`desktop\run-aot.ps1` 启动时默认 `COAX_MEM_LOG_INTERVAL_MS=600000`（10 分钟一条）；调用方显式设置时以调用方为准。

### 9.8 版本与格式标记（2026-12-16）

- 每行尾部固定追加：`logfmt=4`（字段集合版本）、`ver=<ProductVersion>`（含 git 提交，如 `1.0.0+31f3391…`）、`form=aot|il`、`up=<进程启动秒数>`、`pid=<进程>`。
- 判读规则：
  - 缺 `logfmt` 的行是 2026-12-16 之前的旧格式，只有基础与行模型字段；对比前先确认字段是否存在。
  - 只在 `ver` 与 `form` 相同的行之间做 A/B；跨版本只比较基础字段（`priv / comm / heap / frag / rows / chars`）。
  - `up` 变小即进程已重启；同一 `pid` 且 `up` 递增才是同一实例的连续数据。
  - 字段只追加不删，`logfmt` 递增表示可用字段变多；解析器按 `key=value` 取，不依赖列序。
- 每个新 `ver` 视为新基线：旧版本的问题可能已消失，新版本也可能引入新问题。切换版本后按下面清单重验一遍，不沿用上一版的结论：
  1. P5 峰值：`privPeak` / `privMax` < 600 MB。
  2. 碎片：`frag` 峰值 < 60 MB；`compact` 的 `lastPause` ≤ 150 ms。
  3. 分配 churn：`alloc` 区间增量与 `allocBg / appliedBytes` 比值；`gc=2` 的区间增量。
  4. 积压：`pendingBytes` / `stalls` / `spilling` 是否出现非零。
  5. 归属：`terms/termChars`、`imgCache`、`diffChars`、`bgRows` 是否变大；原生量 `priv − comm`。
  6. 内容基线同时记录：`sessions / rows / chars`，避免把「会话更重」误判成「版本变差」。
- 内置保留期是 3 天；跨版本对比只看最近 3 天内出现过的 `ver`，更早的版本已无法复查。

### 9.9 10 分钟序列（2026-12-16 15:33–16:53，`ver=31f3391`，`form=aot`，pid 111596）

| 时间 | up | priv | privPeak | comm | frag | rows | realized | alloc | allocUi | allocBg | layouts | compact | lastPause |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 15:33 | 602 | 509 | 550 | 198 | 11 | 85 | 14 | 2845 | 2466 | 378 | 390 | 3 | 130 |
| 15:43 | 1202 | 663 | 680 | 330 | 8 | 180 | 40 | 24443 | 23645 | 798 | 2556 | 10 | 226 |
| 15:53 | 1802 | 576 | 719 | 244 | 6 | 432 | 57 | 36030 | 34427 | 1603 | 5607 | 16 | 166 |
| 16:03 | 2402 | 648 | 738 | 324 | 45 | 593 | 87 | 37847 | 35613 | 2234 | 7395 | 30 | 188 |
| 16:13 | 3002 | 715 | 755 | 386 | 19 | 765 | 108 | 40144 | 37243 | 2901 | 10558 | 34 | 234 |
| 16:23 | 3602 | 739 | 785 | 406 | 32 | 835 | 126 | 42293 | 38983 | 3310 | 11830 | 34 | 234 |
| 16:33 | 4202 | 625 | 786 | 247 | 5 | 890 | 123 | 43042 | 39405 | 3637 | 12195 | 46 | 167 |
| 16:43 | 4802 | 611 | 786 | 249 | 7 | 921 | 123 | 43221 | 39468 | 3753 | 12245 | 65 | 157 |
| 16:53 | 5403 | 737 | 786 | 400 | 31 | 942 | 128 | 44006 | 39937 | 4068 | 12392 | 71 | 165 |

- **锯齿是真实形态**：`priv` 739→625→611→737、`comm` 406→247→249→400、`frag` 32→5→7→31。小时粒度会把不同相位混在一起，10 分钟才能看清「涨—压—涨」。
- **churn 集中在启动 / 回放段**：前 50 分钟分配 2.8→42.3 GB，UI 线程占 92 %（`allocUi 38.98 GB` vs `allocBg 3.31 GB`）；稳态 30 分钟只再分配 1.7 GB（约 0.95 MB/s）。
- **UI 每次布局的分配**：回放段约 9.8 MB/次（15:33→15:43）、随后 3.5→0.66→0.52 MB/次，稳态 1.2–1.3 MB/次，交互峰值 3.2 MB/次。分配大头在 UI 布局/渲染链路，不在 ACP 解析。
- **压缩过频**：30 分钟内 `compact` 34→71（1.2 次/分），后期 `lastGain` 仅 2–18 MB，停顿 157–234 ms，超过 P5 的 ≤150 ms；同期 `gc=2` 180 次。
- **峰值与碎片口径**：本进程 `privPeak=786`（>600 门槛），`frag` 峰值 45 MB（<60 门槛）；原生 `priv−comm` 311–378 MB，稳定。
- **无积压、无终端、无图片**：`pending=0` 全程；`terms=0`、`imgCache=0`。流式事件量 `updText/updTool/updMeta` 累计 20,760 / 1,618 / 503（16:53）。
- 二级结论：14:14 那条的 107 GB/h 属于活跃小时；本序列显示稳态 churn 约 0.95 MB/s，优化目标应放在启动/回放段的 UI 分配与过度压缩，而不是稳态解析。

## 10. 2026-12-16 三项修复（dev2）

> 依据 15:33–16:53 的 10 分钟序列（同一 pid / `ver`）：压缩 1.2 次/分、停顿 157–234 ms 超标；UI 线程占分配 91–97 %，每次布局 1.2–3.2 MB；`realized` 常驻 123–128 行（视口 × 3）。

### 10.1 ④ 压缩策略

- LOH 搬移条件化：`frag ≥ COAX_MEM_LOH_COMPACT_MB`（默认 24 MB）才 `compacting:true` + LOH `CompactOnce`；否则用非压缩 blocking gen2。低于该量时碎片不值得搬移，只回收空段。
- 停顿守卫：单次停顿 > `COAX_MEM_COMPACT_PAUSE_BUDGET_MS`（默认 150）→ 下次间隔指数退避（最多 ×4）；回到预算一半以内复位。
- 阈值/间隔可 A/B：`COAX_MEM_GAP_COMPACT_MB`、`COAX_MEM_FRAG_COMPACT_MB`、`COAX_MEM_COMPACT_INTERVAL_MS`、`COAX_MEM_COMMIT_COMPACT_MB`、`COAX_MEM_LOH_COMPACT_MB`、`COAX_MEM_COMPACT_PAUSE_BUDGET_MS`。
- 验收：同一会话前后对照 `lastPause` ≤150 ms、`frag` 峰值 ≤60 MB、`privPeak` 不高于 786+20 MB；`memory.gc.compact` trace 新增 `loh=` 与 `backoff=a+b`。

### 10.2 ② realized 行窗口

- `MainWindow.axaml` 主会话流 `TranscriptVirtualizingPanel` 的 `CacheLength` 1 → 0.5：视口上下各留半屏，常驻 realize 由约 3 屏降到 2 屏（预估 -33 % 布局树）。
- 依据：面板按逐行高度缓存计算 extent，并复用与新窗口重叠的容器；`CacheLength` 只影响预取，不改变视口内容与滚动位置。
- 验收：`realized` 从 123–128 降到 ~80–90；滚动探针无 16 ms 以上长帧、无露白；`mdAlloc / mdRebuilds` 下降。

### 10.3 ③ UI 分配细分

- 新增 `UiAllocStats`：在 `MarkdownView.Rebuild`（整段重建）与虚拟化面板 `RealizeElements`（创建/度量行容器）前后读 `GC.GetAllocatedBytesForCurrentThread`，累计次数与字节。
- 日志字段（`logfmt=5`）：`mdRebuilds / mdAlloc / rowRealizes / rowRealize`；两项都是累计值，相邻行相减得到区间量。
- 用途：区分「每次布局 1.2 MB」来自 Markdown 重建还是行容器创建；若 `mdAlloc` 占大头，下一步做增量排版，若 `rowRealize` 占大头，下一步做容器复用。

### 10.4 验证

- `build.ps1 -Dev -Fast -NoKill`：exit 0，0 warning / 0 error。
- `dotnet test --filter "RowModelStatsTests|MemoryGuardCompactTests"`：8/8。
- 滚动与折叠行为用 `probe.ps1 shot fold` 复验：`probe.json` 显示 `total=36 / passed=36 / failed=0 / incomplete=false`（含折叠、行内锚点、拖动滚动条、思考结束回滚、滚动入视口）。
- 三项均只改默认路径，无新 UI、无新增用户开关；失败可回退单个提交。

## 11. 归档裁决（2026-12-16）

> 结论：本文件三条主目标（删掉第二份会话档案、历史读取改为按字节随机访问、工具正文所有权收到落盘）已落地并被
> 仪表读数覆盖。三项 P1 性能门槛与 P5 长跑门槛未达，按 §7.9 的口径如实记为未达，不用它们继续挂住本文件。
> 剩余优化项依赖「先取证再改模型」（§9.2 ②），转入 `BACKLOG.md` §2.13 跟踪。

### 11.1 分阶段终态

| 阶段 | 终态 | 依据 |
|---|---|---|
| P0-立即 / P0 / P0-1 / P0-2 / P0-5 | 已落地：手动换页路径整段删除、小时日志与逐字段诊断、回合后 GC 收口、commit 门闩 | §7 表、§8、§9.4 |
| P1 | 读取层已落地；门槛未达：首帧 15.0–134.4 ms（≤16 ms）、巨行页按 2026-12-13 用户裁决列产品例外、>4 MB 分配只有事件级抽样（读页相位 `maxEvent=154,008 B`，真实宿主进程未取证） | §7.1–§7.9 |
| P2 | M1–M8、折叠思考尾部切片、`realized` 窗口降半屏已落地；`RenderRow` 切片化未开始——`RowObjectBytes` 4 KB/行 × 1899 行 ≈ 7.6 MB，稳态 `heap` 主体不在行壳（§9.2 ②） | §7.8 / §7.11 / §9.2 / §10.2 |
| P3 | 三类文本分片 `Utf8JsonReader` 快路径 + DOM 差分测试落地；工具 / 计划 / 图片 / JSON 仍走 DOM；`LOHThreshold=4 MB` 保留（两次 A/B 均为「回默认收益不成立」） | §7.12；`done/2026-12-03-memory.md` §7.5.2 |
| P4 | 工具正文 >128K 默认落盘、预览即时；终端回滚环形文件、图片纹理直通、合成面与后端 A/B 未做 | §7.10 / §9.2 ① |
| P5 | 未验证：没有 8 h × 3 天真实 agent 长跑。整点读数峰值 `priv` 786–1097 MB，高于 600 MB 门槛 | §9.5 / §9.7 / §9.9 |

### 11.2 归档本轮复核（2026-12-16）

- 构建：`pwsh -File build.ps1 -Dev -Fast -NoKill -Force -OutDir artifacts/preflight/bin` → exit 0，0 Warning / 0 Error（24.7 s）。
- 定向单测：`dotnet test desktop/Coax.Desktop.Tests --filter "FullyQualifiedName~RowModelStatsTests|FullyQualifiedName~MemoryGuardCompactTests|FullyQualifiedName~ThoughtPreviewTests|FullyQualifiedName~GrokTranscriptLogTests|FullyQualifiedName~TranscriptRevealTests|FullyQualifiedName~HibernationTests"` → Passed 42 / Failed 0（6 s）。覆盖读取层、双档案删除后的休眠重载、折叠切片、压缩分级与 `logfmt=5` 字段。
- 探针：§10.4 记录的 `probe.ps1 shot fold` 全量 36/36（2026-12-16，三项修复合入后）；本轮未重跑探针。
- 未验证：真实 agent 长跑峰值 `priv`、`ConserveMemory` 9 / 7 的真实会话 A/B、IL 实例 `dotnet-gcdump` 存活对象排名、AOT 产物、真机 GPU 与合成面。

### 11.3 阻塞理由与下一步

- 首帧门槛与 P2 `RenderRow`、P3 全量增量解析属同一条改造：`transcript.reveal` 的耗时集中在单条事件 JSON 解析与行物化，读页分配已不在关键路径（§7.3 / §7.4）。未取得存活对象构成前改数据模型属于盲改，所以本文件停在「读取层已收口」。
- P5 需要真实 3 天长跑与实发额度；本机取证实例同时是会话宿主，不能为采样重启。
- P4 的终端 / 图片 / 合成面要先有子系统计数器：`big=` 含托管 LOH（2026-12-16 实测 256 MB `byte[]` 计为一段），`priv − comm` 只能给原生总量，拆不到具体归属。
