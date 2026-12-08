# 2026-12-08 COAX 复核 P1–P7 与架构级卡顿（对照 dsh 桌面版 / ZCode）

- 上一轮：`done/2026-12-08-coax-memory-vs-dsh-zcode.md`（7 条内存问题 + 8 条建议）、
  `done/2026-12-08-coax-memory-round2.md`（12 项整改落地）。
- 本轮两件事：① 逐条复核 7 条内存问题在当前代码里是否真的解决了；② 换一个维度看
  **卡顿**——不看「占多少内存」，看「什么操作会把帧堵住」，并对照 dsh / ZCode 的架构。
- 构建标识：`Coax.Desktop.dll`（14:09:18）、`Coax.Acp.dll`（14:23:37，309,760 B）【实测】。
  仓库 HEAD `37b2e49`，round-2 整改仍在工作区未提交。

## 0 摘要

**复核结果：7 条里 3 条解决、3 条部分解决、1 条未动。**

| 编号 | 上一轮的结论 | 本轮复核 |
|---|---|---|
| P1 单进程承载一切 | 单进程 | **部分解决**：agent 侧已拆出 `Coax.AcpHost`（实测宿主在 2.7 s 出现）；工具宿主侧（MCP HTTP、WCI 索引、终端 VT、图片解码）仍在 UI 进程 |
| P2 内存即真相 | 磁盘只写不读 | **解决**：`SessionArchive` / `SessionJournal` 双磁盘投影 + 回读路径 |
| P3 缺第三态 | 只有「占内存 / 丢内容」 | **部分解决**：摘要态已落地；发给 agent 的 `x.ai/session/compact` 真实支持未验证 |
| P4 多容器各存一份 | 预算可绕过 | **解决**：预览源有界 + 图片硬预算 + 字节租约；但 diff 正文仍在每次绑定读取时重折（见 K1） |
| P5 治理作用在指标上 | 指标→动作 | **未动**：`RelieveHeapPressure` 仍是**空方法**（`MemoryGuard.cs:419-421`），排空环每片都在调它 |
| P6 大部内存无预算 | 无降级路径 | **部分解决**：托管侧已统一 `SessionMemoryBudget`；渲染表面 / 字体 / JIT / 驱动私有提交仍无预算（round-2 §3.1 自认 out of scope） |
| P7 启动即全量构造 | 缺每会话预算 | **解决**：`ProcessBudget` 字节租约 + 面板懒构造（实测 `startup.deferred` 只花 0 ms） |

**卡顿结论：COAX 有 6 条会把帧堵住的通路，其中 3 条在 dsh / ZCode 里结构上不存在。**

「结构上不存在」专指这三条：

- **K1**：正文折叠直接在 UI 线程上跑。dsh 侧对应位置的数字完全不同——
  `packages/compaction/compaction-tool-result-pruner/src/config.ts:11-13` 是
  `thresholdChars: 8192 / headChars: 4096 / tailChars: 1024`：超过 8192 字符的工具结果
  **在主机侧就被裁成首 4096 + 尾 1024**，根本不会有一个 8 M 字符的正文被送进渲染层，
  也就不存在「在 UI 线程上折 8 M 字符」这一步。
- **K2**：手动阻塞 compacting GC——dsh 源码零 `global.gc()`，Electron 也无此能力。
- **K6 的换页一半**：`SetProcessWorkingSetSize(-1,-1)` 把工作集清到 7 MiB——两边都没有这一步。

K3 / K4 / K5 是形态差异与实现缺陷，不是「别人做不到」。

三个最硬的数字【实测】：

1. `FoldPreviewContract.For` 折 8,000,000 字符的正文 = **57.72 ms / 48,152 KB 分配**，跑在
   调用线程上（生产路径就是 UI 线程）。折叠只需要首尾几行，实现却把**每一行**都物化成
   `string`（`FoldPreviewContract.cs:57-72`）。
2. 8 轮串行回合 170 s 内，`GC.GetTotalPauseDuration()` 累计 **10.77 s（6.3 %）**，单秒峰值 438 ms
   （`dotnet-counters` 的 `dotnet.gc.pause.time` 合计 10.764 s，`memory.tick` 末次 `gcms=10771.701`，
   两个口径对得上）。**其中只有 1.14 s 是 MemoryGuard 自己的 finish/maint/compact 造成的，
   其余约 9.63 s 是运行时自己在别处做的 gen2**——`ConserveMemory=9` 加 49.6 MiB/s 均值分配率
   （峰值 369.2 MiB/s）把 gen2 推到 0.42 次/秒（`gc0/gc1/gc2 = 519/505/73`）。
3. MemoryGuard 自己的阻塞式压缩（`GC.Collect(..., blocking: true, compacting: true)` +
   `LargeObjectHeapCompactionMode=CompactOnce`）在同一个窗口里制造了单次 **550 ms** 的停世界
   （`memory.gc.compact ... ms=719 pause=550`），而且它**在回合进行中**就触发了。

## 1 复核口径

- **证据分级**：`【实测】` = 本机进程/探针读数；`【读码】` = 关键行已定位、无运行证据；
  `【推断】` = 由前两者推得。
- **本轮取数方式**：以读代码为主，复用 2026-12-08 当天的实测（`docs/evidence/2026-12-08-memory`、
  `-jank`）。工作区当前有另一个 agent 在跑，本轮**不再启动 COAX 进程**，因此下面没有新的
  整机内存曲线，只有已归档的读数与新做的离线微基准。
- **暂停口径已对上**：`dotnet-counters` 的 `dotnet.gc.pause.time`（10.764 s）与 `memory.tick` 的
  `gcms=GC.GetTotalPauseDuration()`（末次 10,771.701 ms）是同一个指标、两种采样，可以互相校验。
  而 `memory.gc.*` 行上的 `pause=` 是**单次操作前后**的差分，把 10 次加起来只有 1139 ms——
  两者的差额（约 9.63 s）正是「运行时自己做的、MemoryGuard 看不见的 gen2」。
- **不跨构建横比**：`latency.probe` 的输入/滚动延迟取自隐藏桌面的 WARP 软件光栅，只能同构建前后比。
- **不比较绝对值**：COAX 的私有提交不含 agent 子进程，dsh 的合计含约 250 MiB 的 agent 运行时
  与一个 GPU 进程。本文只比**成本归属**与**可回收性**。

## 2 P1–P7 逐条复核

### P1 单进程承载一切 → 部分解决

已做（`【读码】`+`【实测】`）：`Coax.Acp/Host/AcpHostTransport.cs:38-93` 走命名管道连
`Coax.AcpHost.exe`，`GrokSession.cs:505-521` 优先走宿主、失败才回退同进程 stdio。
`trace-host.txt` 里 `Coax.AcpHost` 在 2.7 s 出现、`Coax.AcpHost+Coax.MockAgent` 在 3.2 s 出现，
`agent.started` 落在 2563 ms，宿主分支确实生效了。

未做：`Services/McpHost.cs:75-77` 仍是进程内 `HttpListener`，`:184-188` 每个请求挂一个
`Task.Run`；`McpToolSurface` 的 `terminal_snapshot`（最多 2000 行）、WCI 检索、目录列举都在
UI 进程的线程池上跑。`WciIndex` 的正文缓存（`:383`）也在同一个堆。

⇒ 结论要从「已拆进程」改成「**agent 拆了，工具宿主没拆**」。对卡顿的影响见 K3：线程池
被 MCP 请求占住时，UI 线程拿不到 CPU。

另外一个操作性事实（`【读码】`+`【实测】`）：`desktop/publish.ps1:116-147` 确实会 publish 宿主并
合并进主包根目录（失败即 `ACPHOST-PUBLISH-FAILED` / `ACPHOST-MISSING` 退出），发布形态没问题。
但两处会静默退回同进程：

- **开发构建不复制宿主**：`desktop/Coax.Desktop/bin/Release/net10.0` 下查不到 `Coax.AcpHost.exe`
  （那里只有 `Coax.Acp.dll`），`ResolveHostPath`（`AcpHostTransport.cs:147-165`）靠
  `../../../Coax.AcpHost/bin/{Release,Debug}/net10.0/Coax.AcpHost.exe` 这个开发路径候选命中。
  宿主项目没单独 build 过，开发/取证环境就会走「host transport unavailable, fallback to in-process stdio」
  （`GrokSession.cs:520`）——而且只在那条 trace 里留一行，界面上看不出来。
- **合并段被 `-SkipMockAgent` 一起跳过**：`:118` 的门是 `if (-not $SkipMockAgent)`，
  用该开关打包时宿主不会进包，回退同样静默。

⇒ P1 的收益在发布形态成立，在「开发构建 + 宿主未单独 build」或「`-SkipMockAgent` 发布」两种
情形下会消失，且失败是静默的。

### P2 内存即真相 → 解决

`ViewModels/SessionArchive.cs`（磁盘 NDJSON，按段）+ `ViewModels/SessionJournal.cs`（跨重启投影）
+ `SessionRuntime.RevealArchivedAsync` 构成「裁剪 → 落盘 → 按需回读」闭环，`SessionJournal` 还有
`ReadTailAsync` / `ReadBeforeAsync`（`:124-160`）两条回读路径【读码】。

两个残留成本，都不影响「已解决」的判定，但影响卡顿：

- `SessionJournal.Load()`（`:243-255`）与 `RebuildIndexLocked()`（`:289-309`）用
  `File.ReadLines` **全量扫段**而不是读 footer；manifest 缺失或损坏时退化成全扫。
- `SessionJournal.cs:188` 是 `tail.GetAwaiter().GetResult()`——同步阻塞等写链。

### P3 缺第三态 → 部分解决

摘要态已落地（`SessionRuntime.NoteCompacted` / `BuildSummary`，`SummaryChars=1_000`，
`SessionMemoryBudget.cs:66`），并有 `x.ai/session/compact` 的投递（30 s 节流）【读码】。
真实 grok 是否支持该扩展方法**没有验证过**（round-2 §3 已自认），所以「第三态对 agent 侧生效」
仍是未验证项；本地摘要态本身是成立的。

### P4 多容器各存一份 → 解决，但新增一处每帧开销

证据：`Rows.cs:1109-1115` 落盘后预览源只留首尾 16K（`ToolOutputStore.BuildPreviewSource`），
`ImageDecoder` 改成硬预算 + 淘汰（`ImageCacheBytes=16 MiB`，`SessionMemoryBudget.cs:102`），
`ProcessBudget` / `Lease.ReportBytes` 让字节占用可降级【读码】。

新发现（`【读码】`）：`Rows.cs:1134`

```csharp
if (DiffSection?.Body is { } diff) return FoldPreview.For(KindKey, diff);
```

这一支**没有缓存**，每次读属性都重新折一遍。`DiffSection.Body` 由
`MainWindowViewModel.DiffBodyOf`（`:9513-9526`）生成，上限 200,000 字符。按离线基准插值，
200 K 字符 ≈ **0.9 ms / 1.2 MB 分配，每次绑定读取**。绑定在布局/滚动时会被反复读，
这是 K1 的一部分。

### P5 治理作用在指标上 → 未动

`MemoryGuard.RelieveHeapPressure(bool)`（`:414-421`）是**空方法**，注释写着「保留调用点」。
而唯一的调用点 `SessionController.cs:561` 在每一片排空里都调它，注释说「到压力线当片就回收」。
⇒ 注释与实现相反，回放期「按片回收」这条路实际不存在。

同类问题：`MemoryGuard.Poll()`（`:410-412`）也是空方法。

P5 的原始判断仍然成立：`CompactDue`（`:838-843`）看的是 `GapBytes` / `FragBytes` 两个**派生指标**，
`MaybePage`（`:873-892`）看的是 `pwsp` 差值与最小间隔，都不是「驻留超线就降级」。

### P6 大部内存没有预算 → 部分解决

托管侧已经统一（`SessionMemoryBudget.cs` 全量常量：行 400/120 万字符、工具正文 8 M 字符 ×2、
终端 5000 行/24 MiB、图片 10 条/16 MiB、会话预留 32 MiB、进程 256 MiB）【读码】。
未覆盖的是渲染表面、字体缓存、JIT 代码、驱动私有提交——round-2 §3.1 明确划到 scope 外。

补一条本轮抓到的**常量倒挂**（`【读码】`）：

```
PendingUpdateSoftBytes = 8 MiB   // PendingUpdateQueue.cs:225 达到它就 StartSpillLocked()
PendingUpdateHardBytes = 6 MiB   // PendingUpdateQueue.cs:232 达到它就让生产者等
```

`Enqueue` 第一步（`:197`）先 `WaitForRoomLocked`，闸门是**硬上限 6 MiB**；而溢出只在内存
积压到 **8 MiB** 才启动。生产者永远到不了 8 MiB ⇒ **磁盘溢出这条路径在正常流式下不可达**，
实际行为是「生产者阻塞最多 5 s（`BackpressureWait`）」。阻塞的是 ACP 读线程，
它一停，agent 的 stdout 管道反压，整轮输出就顿住。这既是内存问题也是卡顿问题（记作 K6）。

——除非单条更新本身就 ≥ 8 MiB（一次性大工具结果），才可能越过硬闸门触发溢出。

### P7 启动即全量构造 → 解决

`ProcessBudget.TryAcquire(out lease, PerSessionReservedBytes)` 在进程槽之前先占字节、
任一失败整笔回滚（`SessionController.cs:113`）【读码】；面板懒构造落地。
实测 `trace-turns.txt`：`startup.deferred.begin` 3375 → `startup.deferred.end` 3375（**0 ms**），
`region.ready:sidebar/chat/details/files` 全在 2594 ms 一次到齐，`workbench` 拖到 101719 ms
（首次可见才构造，符合设计）。`vm.ctor.end` 212.4 ms。

## 3 架构级卡顿：六条通路

先把「卡顿」定义清楚，避免和「慢」混：**帧预算 16.7 ms 被谁吃掉，以及用户可感的停顿有多长**。
按这个口径，COAX 的卡顿来源是六条，而不是一条。

### K1 UI 线程上折正文（结构性、可复现）

链路：`MainWindowViewModel.SetFullOutput` → `Rows.SetFullOutput`（`:1104-1118`）→
`FoldPreview.For(KindKey, source)`，同步、在调用线程执行。

折叠的实现在 `Coax.Acp/FoldPreviewContract.cs:57-72`：

```csharp
for (var i = 0; i < text.Length; i++) {
    if (text[i] != '\n') continue;
    AppendWrapped(result, text[start..i], columns);   // 每一行都切一个 substring
    start = i + 1;
}
```

结果只要首尾几行（read 5+3、execute 2+3、其余 3），但代码先把**全部视觉行**物化进
`List<string>`，再取前 N 行。成本因此是 O(全文)，分配是 O(行数)。

注意这不是「大输出才有」的问题：`SetFullOutput` 是**每次工具结果落地都会走**的路径，
所以 64 K 字符的普通结果也要 0.38 ms / 385 KB——在 8 ms 时间片（`UiWorkScheduler.SliceBudgetMs`）
里，一次落地就吃掉 5 % 的片预算，还没算后面的布局与绑定。

离线基准（真实 `Coax.Acp.dll`，`docs/evidence/2026-12-08-jank/fold-bench.txt`）【实测】：

| 正文字符 | 形状 | 单次耗时 | 单次分配 |
|---|---|---|---|
| 4,000 | 60 列分行 | 0.12 ms | 25 KB |
| 256,000 | 60 列分行 | 1.13 ms | 1,536 KB |
| 1,000,000 | 60 列分行 | 5.11 ms | 6,020 KB |
| 4,000,000 | 60 列分行 | 27.15 ms | 24,077 KB |
| 8,000,000 | 60 列分行 | **57.72 ms** | **48,152 KB** |
| 8,000,000 | 单行超长 | 35.85 ms | 23,542 KB |

8 M 字符是 `ToolOutputMemoryChars`（`SessionMemoryBudget.cs:30`），即**不落盘的上限**。
所以「一次工具输出接近上限」这一件事，就能在 UI 线程上花掉 3.5 个帧预算、并往 gen0 推 48 MB。
后面接 K2：48 MB 的 gen0 冲击在 `ConserveMemory=9` 下很快变成一次 gen2。

### K2 手动阻塞压缩 + ConserveMemory=9（自伤型）

两个独立机制叠在一起：

1. **运行时侧**：`Coax.Desktop.runtimeconfig.json` 里 `System.GC.ConserveMemory=9`、
   `System.GC.LOHThreshold=4194304`、`Concurrent=true`、`Server=false`【实测读文件】。
   `ConserveMemory=9` 的语义是「用更多 GC 换更少内存」。实测 173 s 内
   `gc0/gc1/gc2 = 519/505/73`，**每秒 0.42 次 gen2**，累计暂停 10.77 s，其中只有 1.14 s 出自
   MemoryGuard 的显式调用（见 §1 口径）——**这一档的绝大部分暂停是运行时自己产生、MemoryGuard 看不见的**。
   `LOHThreshold` 抬到 4 MiB 让中等大数组（1–4 MiB，正是每行正文和 StringBuilder 的尺寸）
   从 LOH 挪进普通堆 ⇒ gen2 更大更贵，和 `ConserveMemory=9` 互相加重。
2. **MemoryGuard 侧**：`Compact`（`:846-870`）显式
   `GCSettings.LargeObjectHeapCompactionMode = CompactOnce` +
   `GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true)`
   + `WaitForPendingFinalizers()`。

它的「安全」前提是 `IdleFor(IdleCompactMs=1000)`（`:50`、`:814`），而 `IdleFor` 只看
**最近一次输入/布局**（`:501-503`）。回合进行中 agent 思考的 1 s 空档就满足条件。
实测证据：8 轮忙碌窗口（`busy=1` 全程）里仍然发生了

```
t=140.8s  memory.gc.finish  ms=195 pause=178 frag 195->13
t=165.2s  memory.gc.compact ms=719 pause=550 gain=140
```

单次 550 ms 的停世界，`gcc2=1`。空闲窗口里也一样：38 s 空闲里 4 次带暂停的 GC 合计 314 ms
（39 + 50 + 139 + 86），峰值 139 ms。

对照：**dsh 源码里没有任何 `global.gc()`**（`apps` / `packages` 全树只有测试与 benchmark 用
`--expose-gc`）【读码】；V8 自己决定何时回收，主进程不被 JS 代码停顿。ZCode 是 Electron，
同样没有手动 GC 的能力。COAX 是三方里唯一**主动制造**停世界的。

再叠加一个副作用：`busy=1` 时 `MaybePage` 直接返回（`:881`），所以整轮期间**不换页**——
trace 里 3 次 `memory.page.request`（1969 / 71641 / 140125 ms）全部没有对应的
`memory.page reason=` 执行行。`private` 因此从 312 MiB 一路涨到 **861 MiB**
（末次 tick `ws=898 mb=861 gap=14 frag=73 busy=1`，`memory.tick` 152 个采样里 149 个 `busy=1`），
而紧急档默认关闭（`COAX_MEM_EMERGENCY_PWSP`）。即：忙的时候既不放内存也不许换页，只能靠压缩——
压缩本身又是那个 550 ms 的停顿。

### K3 单 UI 线程 + 工具宿主留在本进程

dsh 的形状：Electron main 只管窗口，agent 在独立 Node host（业务走 HTTP/WS，不走 Electron IPC），
渲染在 renderer 进程，GPU 单独进程——我机上一次采样是 6 个进程（main 114.2 / host 123.4 /
renderer 201.5 / renderer 138.6 / GPU 124.6 / utility 51.1，WS MiB）。任一进程卡住，其余照跑。

ZCode 的形状：Electron main + `utilityProcess.fork` 的 host 与 scheduler + `zcode.cjs app-server --stdio`
的 NDJSON JSON-RPC 子进程【读码】。

COAX 的形状：**一个 CLR 进程、一个 UI 线程**，其上同时是
排版引擎（Avalonia）、视图模型（14957 行的 `MainWindowViewModel`）、会话投影（`SessionController.Flush`）、
正文折叠（K1）、以及工具宿主（`McpHost` 的 `HttpListener` + `WciIndex` + 终端 VT + 图片解码）。
`UiWorkScheduler` 的 8 ms 时间片（`SliceBudgetMs=8`，`UiWorkScheduler.cs:192-231`）是对的，
但它只能在**同一根线程**上切分自己的活；线程被 MCP 请求的 `Task.Run` 抢走 CPU 时它无能为力。

⇒ 这一条是「修其他五条都绕不开」的地基问题，也是 P1 只做了一半的代价。

### K4 滚动路径上的 O(n²) 与每帧分配

`MainWindow.axaml.cs:7326-7373`，每次 `ScrollChanged` 都跑 `UpdateStickyPrompt`：

```csharp
// MainWindow.axaml.cs:7361-7373（节选，保留全部逐 presenter 的工作）
foreach (var presenter in TranscriptList.GetVisualDescendants().OfType<ContentPresenter>())
{
    if (presenter.DataContext is not TranscriptRow row) continue;
    var index = rows.IndexOf(row);              // O(rows)，每个 presenter 各做一次
    if (index < 0) continue;
    var point = presenter.TranslatePoint(default, _scroll);   // 每次也做一次坐标变换
    if (point is null || point.Value.Y + presenter.Bounds.Height <= 1) continue;
    if (index < firstIndex) { firstIndex = index; firstY = point.Value.Y; }
}
```

`GetVisualDescendants()` 每次分配一个 `IEnumerable` 链；`rows.IndexOf(row)` 在 `IList` 上是线性查找；
`TranslatePoint` 还要沿视觉树做一次坐标换算。已实现约 30 个 presenter × 400–488 行
⇒ 单次滚动事件约 1.2–1.5 万次比较 + 30 次坐标变换 + 一次遍历分配，
滚动事件按帧率来 ⇒ 每秒几十万次比较，全部在 UI 线程。这是「内容不多但滚动仍发涩」的典型形状。

紧接着（`:7381-7386`）还有一次**反向线性扫描**找上一个 `UserRow`，同样在最坏情况下走满 400+ 行。

再叠 K1 的 diff 分支：滚动时信号重读 `PreviewText`，diff 行每帧重折 200 K 字符（≈0.9 ms / 1.2 MB）。

实测滚动延迟（隐藏桌面 WARP，488 行 / extent 44,849 / viewport 714）：
`scroll.latency ms=102.5`、`ms=107.4`【实测，只可同构建前后比】；首次输入
`input.first.latency ms=27.1`。按 16.7 ms 一帧算，滚动那两次约等于 **6.1 / 6.4 帧**，
首次输入约 1.6 帧。

虚拟化面板本身（`Controls/TranscriptVirtualizingPanel.cs`，62 KB）实现是完整的
（`MeasureOverride:147-201` 校验 StartU、视口不连续时全回收、measure/realized 双缓冲），
但高度模型是「**未测量行一律 96 px**」（`DefaultItemHeight:82`），缓存按**对象引用**键、
上限 4096、`Reset` 时裁剪（`:809`）。一行 tool output 实际高几百像素时，滚动条位置会在
实现到它的一瞬间跳一大截——代码注释自己承认了这个风险（`:952-954`「会让其他行移动几十万像素」）。

对照要说准，分两层：

**dsh 的 chat 流没有做视图层虚拟化。** `packages/client/ui-chat/src/client/chat/ChatFlow.tsx`
（100 行，整份读过）就是 `entries.map(...)` 把每条都渲染成 `<ChatNodeSeat>` / `<ChatGroupSeat>`，
没有任何窗口裁剪。它靠的是**数据层开窗**：`session.ts:55` 的
`HISTORY_PAGE_OPTIONS = { maxMessages: 500, turnWindow: { minMessages: 50, minTurns: 2 } }`，
一页最多 500 条消息，向前翻是往 `pages` 数组里追加一页（跳转翻页另一套 `maxMessages: 200`）。

**但 dsh 仓库里确实有视图层虚拟化**，用在别处：`@tanstack/react-virtual` 3.14.10 出现在
`ui-chat` / `ui-trajectory` / `client/web` / `apps/web` 四个 package。`ui-chat` 只把它用在
`TurnNavigator.tsx:110`（回合跳转列表，`overscan: 3`）；`ui-trajectory` 用它虚拟化
`TrajectoryTable.tsx:2227` 的表格（`VIRTUAL_OVERSCAN_ROWS = 12`），而且行高来自**预先算好的结构**
——`estimateSize: index => virtualRowStructure[index]?.height ?? 30`（`:2218-2221`），
不是「未测量就一律默认值」。

这条差别正是 K4 的要害：COAX 的 `TranscriptVirtualizingPanel` 是「没量过就当 96 px」，
dsh 的表格虚拟化是「先把高度算进结构里再估」。前者在混合高度（一段 300 px 的 tool output
夹在短行之间）必然漂移，后者不会。

ZCode 的 renderer 是混淆打包产物，**本轮不对其渲染层下断言**。

### K5 启动与回放

- 启动：`process.start` → `first.frame` = **1578 ms**（另一轮 1641 ms）【实测】。
  `vm.ctor.end` 212.4 ms、`vm.dc.end` 2594 ms。没有 dsh 那种两段式：
  `apps/desktop/src/client/welcome.tsx:17-18` 先 `createRoot(container)` +
  `flushSync(() => root.render(<Welcome .../>))`（文件首行注释就写着「Mount the local React renderer
  before Electron reveals the welcome window」），后端由 `apps/desktop/src/backend-controller.ts`
  独立启动。也就是**窗口先出、后端后起**，用户在 200 ms 级看到界面。
  COAX 是「后端与视图模型都就绪才出第一帧」，所以 1.5 s 起步。
- 回放：`--load-session` 一轮 `session.load.begin` 3562 → `session.load.returned` 16703 = **13.1 s**
  【实测，mock 每 20 ms 一块的节流，不代表真实 agent】。期间夹了一次
  `memory.gc.compact ms=80 pause=65`。回放排空本身是健康的：
  `replay.drain.end slices=6 steps=6 over8=0 over12=0 last=0.4ms max=3.9ms`。
- 但这条路径的**目标形态**和 dsh 不同：dsh 的 `follow()` 只取 header + tail page + cursor，
  更早的历史由 `page()` 按需补；COAX 是「整段 `session/load` 重放 → 按窗口裁剪」。
  窗口 `HistoryWindowKeep=400`（`SessionRuntime.cs:773`）与 dsh 一页 500 条量级相当，
  差别在**到达方式**：一次性 vs 分页。
- 启动形态的差距是可修的且成本不高：先把窗口与骨架挂上（`vm.ctor.end` 只要 212 ms），
  再让 `vm.dc.end`（2594 ms）在窗口内异步补齐。这条不在 §4 里排前面，
  是因为它影响的是「冷启动一次」，不是「一直发涩」。

### K6 背压阻塞与换页后的恢复

- 背压：见 §2 P6 的常量倒挂。生产者等最多 5 s，等的是 UI 线程推进队列。
- 换页恢复：`trace-idle.txt` 里 `memory.page reason=release` 把 ws 从 339 压到 20 MiB 之后，
  **下一次布局**的 `memory.page.recover first=layout ms=28313`——**28.3 秒**才走到第一次重新布局。
  也就是说「释放内存」换来了一个近半分钟的「窗口什么都画不出来」的窗口期。
  同一 trace 里 `pwsp=238->7 ws=339->20 faults=+7974`：7974 次缺页，全部要重新从磁盘取回。

这条是「用驻留换流畅」策略的反面证据，也是 dsh / ZCode 不需要面对的问题：
它们的页面回收由 OS 与 V8 / Blink 自己做，不存在「主动把工作集清到 7 MiB」这一步。

### 3.7 三方卡顿对照

| 维度 | COAX | dsh 桌面版 | ZCode |
|---|---|---|---|
| UI 线程归属 | 排版 + 视图模型 + 会话投影 + 折叠 + 工具宿主 | main 只做窗口/菜单；业务在 Node host | main + host/scheduler 两个 utility 进程 |
| 手动 GC | 有：阻塞 compacting full GC + LOH 压缩 | **无**（源码零 `global.gc()`） | 无（Electron，无此能力） |
| 运行时 GC 压力 | `ConserveMemory=9` + `LOHThreshold=4 MiB`，实测 0.42 gen2/s | V8 默认 | Chromium 默认 |
| 正文折叠成本 | O(全文) 物化视觉行，8 M 字符 57.72 ms | 主机侧先裁：>8192 字符 → 首 4096 + 尾 1024，渲染层不见大正文 | 有 `compaction` 一等 part，逐层截断 |
| 历史到达方式 | 整段 `session/load` 重放 → 窗口裁剪 | 数据层分页：一页 ≤500 条消息、翻页追加 | `session/resume` 返回整段数组 |
| 视图层虚拟化 | 有（`TranscriptVirtualizingPanel`，未测量行按 96 px 估） | chat 流无（数据层开窗）；表格/回合列表用 `react-virtual`，行高预先算进结构 | 未断言（混淆产物） |
| 内存回收手段 | 压缩 + `SetProcessWorkingSetSize` 清工作集 | V8 GC + 进程可重启 | OS 页面回收 + 进程可重启 |
| 进程隔离粒度 | 2（UI + AcpHost），工具宿主仍在 UI | 6（main/host/renderer×2/GPU/utility） | main + host + scheduler + app-server |

（dsh 进程数为本机一次采样 `dsh-processes.csv`；ZCode 进程形态为读码，本机无可运行实例，
`D:\Program Files\ZCode` 为空目录、PATH 无 `zcode`。）

## 4 建议（设计层，按收益/风险排序；本轮不改代码）

1. **折叠改成「只扫到头尾够用就停」**。`FoldPreviewContract` 目前为了取前 5/后 3 行遍历全文。
   按行首尾双向扫描，命中 head+tail 预算即终止，成本从 O(全文) 降到 O(需要的行)。
   收益：K1 的 57.72 ms → 常数级；风险：几乎为零（纯函数、可对拍）。
2. **`PreviewText` 的 diff 分支加缓存**（`Rows.cs:1134`）。一行 `_diffPreview` + 失效标记即可。
   收益：去掉滚动时每帧 0.9 ms / 1.2 MB；风险：零。
3. **把 `RelieveHeapPressure` 做成真的，或者删掉调用点**（`MemoryGuard.cs:419-421` +
   `SessionController.cs:561`）。现在注释与实现相反，是「读代码的人会被骗」的那类负债。
4. **`ConserveMemory=9` 与 `LOHThreshold=4194304` 做 A/B 再定**。这两个旋钮是当前 gen2 频率
   的主要来源（0.42/s），而 gen2 频率直接决定 K2 的底噪。建议保留 `Concurrent=true`，
   把 `ConserveMemory` 降到中档、`LOHThreshold` 回到默认，用「压缩兜底」代替「运行时常态回收」。
   注意：这是**口径变更**，必须同构建 A/B，不能和历史数字混着读。
5. **压缩前加「无进行中回合」这道闸**。`IdleFor(1000)` 只看输入/布局，挡不住 agent 思考空档。
   补一条「所有会话 `IsBusy==false` 且队列为空」的条件，就能把 550 ms 的停顿挪到真正没人看屏幕的时候。
6. **修 `PendingUpdateSoftBytes` / `PendingUpdateHardBytes` 的倒挂**（8 MiB / 6 MiB）。
   让溢出先于背压发生，生产者就不会被卡 5 s。同时 review 所有 `SessionMemoryBudget` 常量之间的序关系。
7. **`UpdateStickyPrompt` 去掉 `rows.IndexOf`**。presenter 的 `DataContext` 已经是 row，
   用 `Dictionary<object,int>` 或让行自带 index 即可，把 O(rows) 降成 O(1)。
8. **高度模型改成「先算再估」**（借 dsh 的做法）。行高来源已存在
   （`TranscriptVirtualizingPanel.GetOrEstimateElementU`），问题是未测量行直接退到 96 px 常量。
   让行进入虚拟化窗口前先声明一个上界（按正文长度 × 列宽折算的视觉行数，`FoldPreviewContract`
   已有 `VisualLineCount`），把「96 px」从兜底值降级成「上界」，滚动条就不会在实现瞬间跳变。
9. **修两处静默回退**（见 §2 P1）。开发构建把 `Coax.AcpHost.exe` 也复制进 Desktop 输出；
   `publish.ps1:118` 的合并段不该跟 `-SkipMockAgent` 绑在一起，或者至少在跳过时打一条显式告警。
10. **把 MCP 工具宿主移出 UI 进程**（P1 的另一半）。这是 K3 的根治项，代价最大，
    建议排在 1–9 之后。

## 5 未验证

- `x.ai/session/compact` 在真实 grok 上是否被接受（round-2 遗留）。
- 发布形态的**实际产物**是否含宿主：`publish.ps1:116-147` 的代码路径是完整的（缺失即报错退出），
  但本轮没有真的跑一次 `publish.ps1` 去验 `ACPHOST-MERGE` 的输出。
- 真实 agent（非 mock）的长会话驻留曲线与卡顿曲线；本文所有回合数据来自 mock。
- 默认渲染模式（真机 GPU / ANGLE）下的 `input.first.latency` / `scroll.latency`；
  本文数值只来自隐藏桌面 WARP。
- diff 行每次绑定读取的实际次数（本文按「每帧至少一次」估，未计数）。
- 8 轮窗口里 `private` 从 312→861 MiB 的增长由哪个容器贡献——本轮没有取堆样本
  （`gcdump` 只在 round-1 的 idle/turn1 场景取过）。
- ZCode 的渲染层实现（进程形态与 `session/resume` 返回整段数组是读码确认的，
  但 renderer 是混淆打包，DOM / 虚拟化策略本轮没有结论）。
- **热日志恢复路径未量测**：`SessionRuntime.RestoreJournalAsync`（`:103-125`）与
  `SessionJournal.RebuildIndexLocked` 的开销没有实测读数。此前那次 `--load-session` 运行
  实际创建了一份**新的空日志**，没有回填到工作区里已有的那份 3,993,256 B 旧日志，
  所以「重启后的历史回填」这条路径的耗时与卡顿仍是空白。
- `ConserveMemory` / `LOHThreshold` 的调整只有源码与运行时计数支撑，**没有做同构建 A/B**；
  §4 建议 4 的收益是推断值。

## 6 证据文件

`docs/evidence/2026-12-08-jank/`：

| 文件 | 内容 |
|---|---|
| `trace-idle.txt` | 空闲 38 s：启动时间线、GC 事件、换页与 28.3 s 恢复 |
| `trace-turns.txt` | 8 轮串行回合 170 s：内存曲线 + 10 次 GC 事件（含 550 ms 停顿） |
| `trace-turns2.txt` | 同场景第二次运行（进程提前结束，到 35.3 s；`memory.gc.compact pause=94` @7.3 s） |
| `trace-replay.txt` | `--load-session` 回放：13.1 s 载入与排空统计 |
| `trace-host.txt` | `--autorun`：宿主进程出现时刻与 `agent.started` |
| `counters-turns.csv` | 同轮的 `dotnet-counters` 原始采样（170 s） |
| `gc-busy-summary.txt` | 上面几份 trace 的 GC/内存汇总与口径说明 |
| `fold-bench.txt` | `FoldPreviewContract.For` 离线基准（12 组数据 + 复现源码） |

上一轮证据仍适用：`docs/evidence/2026-12-08-memory/`（env、gcdump、counters、A/B）
与 `.../round2/`（archive / host / journal spike、latency.probe）。
