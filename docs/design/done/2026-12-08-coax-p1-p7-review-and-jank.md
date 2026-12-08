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

**要不要再解耦 / 异步的结论见 §7**：异步有必要但只是接线（`ToolOutputStore.ReadAsync` 已存在却
零调用），解耦进程现在没必要——进程只用 0.38 核、线程池队列 max 1，没有并行收益，
而每多一个进程就多一份运行时基线。

**最终形态是 NativeAOT，开发期用 IL/JIT 省编译时间**——这条约束改变了全文的排序。已有实测
（`artifacts/bench/compare-il-aot-final3.md`，同机同源码）：

| 维度 | IL | AOT | 差 |
|---|---:|---:|---:|
| trace 首帧（5 次） | 1,031 / 1,062 / 1,078 / 1,094 / 1,125 ms | 203 / 203 / 219 / 219 / 235 ms | **约 −80 %** |
| 启动中位（`WaitForInputIdle`） | 1,467.6 ms | 372.9 ms | −74.6 % |
| 包体 | 117.08 MiB | 64.99 MiB | −44.5 % |
| WorkingSet 均值 | 391.30 MiB | 345.49 MiB | −11.7 % |
| **Private 均值** | 363.07 MiB | 353.40 MiB | **仅 −2.7 %** |

口径说明：这份对比生成于 **2026-11-27**，而 `artifacts/win-x64-aot` 的产物是 **2026-12-08 15:53**
重建的（提交 `8b56124` 起 AOT 链已补齐 `Coax.AcpHost.exe`，现在它在 AOT 目录里是独立 3.7 MiB）。
所以上表代表「IL → AOT 的量级方向」，**当前构建需要重跑一次**
`desktop/bench/compare-il-aot.ps1` 才能当作验收数字。

⇒ 三条推论，构成 §7 的骨架：
1. AOT 把 JIT 那 4.02 % 墙钟与 K5 的 1.5 s 首帧**吃掉**，所以这两项不必再单独优化，但
   **必须在最终形态上复测**（AOT 只把「有 JIT」变成「没 JIT」，不含任何代码改动）。
2. AOT **吃不掉 GC 那 6.37 %**，也吃不掉 K1 / K4 / K6——那三条是代码问题，最终产物里原样存在。
3. AOT 不是内存方案：Private 只降 2.7 %。想靠它解决 P6 是不成立的。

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
未覆盖的是渲染表面、字体缓存、驱动私有提交——round-2 §3.1 明确划到 scope 外。

**以 AOT 为最终形态后，这一条的范围缩小了**：清单里的「JIT 代码 / ReadyToRun 映像 / 类型加载
元数据」在 AOT 里是编译期确定的静态映像，不随会话增长、不受 `ConserveMemory` 影响，
也不再是「可以降级却没预算」的对象。实测的代价是 Private 只降 2.7 %（363.07 → 353.40 MiB，
`compare-il-aot-final3.md`）——也就是说 **AOT 省下的那部分本来就不是大头**：
大头仍是托管堆与渲染表面。P6 剩余的部分不能指望 AOT 帮上忙。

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

1. **运行时侧**：`System.GC.ConserveMemory=9`、`System.GC.LOHThreshold=4194304`、
   `Concurrent=true`、`Server=false`。**这四个都走 `RuntimeHostConfigurationOption`**
   （`Coax.Desktop.csproj:18-19,23,29` + SDK 自带的 `Concurrent`/`Server` 映射），
   所以它们**编译进 AOT 镜像**，在最终形态里同样生效【实测：AOT `Coax.Desktop.exe` 42,967,040 B
   内四个 switch 名全部命中；AOT 产物目录无 `runtimeconfig.json`】。
   这一点必须强调，否则容易误判成「AOT 不读 runtimeconfig ⇒ 旋钮失效」——不会。
   `ConserveMemory=9` 的语义是「用更多 GC 换更少内存」。实测 173 s 内
   `gc0/gc1/gc2 = 519/505/73`，**每秒 0.42 次 gen2**，累计暂停 10.77 s，其中只有 1.14 s 出自
   MemoryGuard 的显式调用（见 §1 口径）——**这一档的绝大部分暂停是运行时自己产生、MemoryGuard 看不见的**。
   `LOHThreshold` 抬到 4 MiB 让中等大数组（1–4 MiB，正是每行正文和 StringBuilder 的尺寸）
   从 LOH 挪进普通堆 ⇒ gen2 更大更贵，和 `ConserveMemory=9` 互相加重。
   **AOT 不改变这一条**：GC 是同一个 GC，分配是同样的分配 ⇒ 6.37 % 一分不减。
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
  再让 `vm.dc.end`（2594 ms）在窗口内异步补齐。
- **但这条在最终形态里已经基本被 AOT 解决**：IL 的 trace 首帧 1,031 / 1,062 / 1,078 /
  1,094 / 1,125 ms，AOT 是 203 / 203 / 219 / 219 / 235 ms（`compare-il-aot-final3.md`）。
  也就是说 1.5 s 里约 0.86 s 是 JIT + 类型加载，与 dsh 的差距从「4 倍」缩到「同量级」。
  ⇒ K5 不必再单独做两段式改造；先拿到 AOT 产物在同场景（8 轮串行）下的首帧再决定。
  这也说明上面那条「骨架先挂」的改造优先级可以降到最后（AOT 之后收益变薄）。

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
| 代码形态 | 最终 NativeAOT（已实测首帧 219 ms 中位）；开发 IL/JIT | V8 + Node 进程（JIT，无 AOT 选项） | Electron（JIT，无 AOT 选项） |
| 运行时 GC 压力 | `ConserveMemory=9` + `LOHThreshold=4 MiB`，实测 0.42 gen2/s（AOT 下同样生效） | V8 默认 | Chromium 默认 |
| 正文折叠成本 | O(全文) 物化视觉行，8 M 字符 57.72 ms | 主机侧先裁：>8192 字符 → 首 4096 + 尾 1024，渲染层不见大正文 | 有 `compaction` 一等 part，逐层截断 |
| 历史到达方式 | 整段 `session/load` 重放 → 窗口裁剪 | 数据层分页：一页 ≤500 条消息、翻页追加 | `session/resume` 返回整段数组 |
| 视图层虚拟化 | 有（`TranscriptVirtualizingPanel`，未测量行按 96 px 估） | chat 流无（数据层开窗）；表格/回合列表用 `react-virtual`，行高预先算进结构 | 未断言（混淆产物） |
| 内存回收手段 | 压缩 + `SetProcessWorkingSetSize` 清工作集 | V8 GC + 进程可重启 | OS 页面回收 + 进程可重启 |
| 进程隔离粒度 | 2（UI + AcpHost），工具宿主仍在 UI | 6（main/host/renderer×2/GPU/utility） | main + host + scheduler + app-server |

（dsh 进程数为本机一次采样 `dsh-processes.csv`；ZCode 进程形态为读码，本机无可运行实例，
`D:\Program Files\ZCode` 为空目录、PATH 无 `zcode`。）

## 4 建议（设计层，按收益/风险排序；本轮不改代码）

**排序基准是 AOT 最终产物**，不是 IL 开发构建。凡是 AOT 已经替我们解决的（JIT、启动、包体）
不进这张表；凡是 AOT 无法解决的（GC 停顿、K1 / K4 / K6）排在前面。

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
   **两个旋钮在 AOT 下仍然生效**（走 `RuntimeHostConfigurationOption`，已实测编译进 AOT 镜像），
   但判定要在 AOT 产物上复核一次——GC 停顿时长是 AOT 唯一不改的那一项。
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
    建议排在 1–9 之后；且要先拿到「工具宿主占多少分配量」的拆分数据再决定，见 §7.3。
11. **双轨定稿：IL 管开发，AOT 管发布**（§7.5）。本地命令不变（`build.ps1` / `run.ps1`），
    发布固定走 `desktop/build-aot.ps1` 或 `publish-aot.ps1`；**不引入 R2R 中间态**。
    这是唯一与 AOT 强耦合的前置项，也是本轮唯一「必须现在做」的一条。
12. **加一道 CI AOT 闸门**。`build-aot.ps1` + `Coax.Spike` 全场景，每次合并跑一次。
    理由不是「验证 AOT 能不能编译」（能），而是「验证今天这行代码没引入 AOT 专有失败」——
    IL 构建里 `EnableAotAnalyzer` / `EnableTrimAnalyzer` 是关的，
    `JsonSerializerIsReflectionEnabledByDefault` 还是 `true`，本地 build 全绿说明不了任何事。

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

AOT 相关（本轮全部未验证，按重要性排序）：

- **`compare-il-aot-final3.md` 是 2026-11-27 的旧产物采样**，而 `artifacts/win-x64-aot` 已于
  2026-12-08 15:53 重建（且从提交 `8b56124` 起 AOT 链补齐了 `Coax.AcpHost.exe`）。
  所以首帧 −80 % / 启动 −74.6 % / Private −2.7 % 这几组数字是**上一版产物的**，
  当前构建必须重跑 `desktop/bench/compare-il-aot.ps1`。本文引用它们只作量级方向。
- **AOT 产物上没有 170 s 级别的 GC 曲线**。现有 AOT 对比数据是 `--mock` 启动 5 次 +
  稳定 10 s 后的 5 次内存采样，与本文 §0 的 8 轮串行 170 s 窗口**不是同一场景**，
  两组数字不能相减。所以「AOT 下 GC 仍占 6.37 %」是**推断**：
  AOT 不改变 GC 算法，但没有在同一场景下复测过。
- **AOT 下 `memory.gc.compact` 的单次停顿时长**（IL 实测 550 ms）未测。AOT 去掉了 JIT 代码堆，
  gen2 结构可能略小，但这是推断。
- **`dotnet-counters` / EventPipe 对 NativeAOT 的支持**：本轮没有在 AOT 产物上跑过
  `dotnet-counters`，所以 §7.5 才建议改用产品内 `gcms=` 口径。
- **工具宿主的分配量占比**：§7.3 判断「拆进程收益上界未知」正是因为缺这个数据；
  `dotnet-counters` 只有进程级计数器，要拿到它得给 `McpHost` 单独加分配计数或临时拆进程量。
- **DATAS（Server GC + `DynamicAdaptationMode=1`）**：§7.6 只是候选，未实测。
- **AOT 产物上的 pwsp / 工作集长期曲线**：现有对比只到 10 s 稳态，没覆盖回合期与收尾。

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

AOT 轨道的既有证据（本轮复用，未新增）：

| 文件 | 内容 |
|---|---|
| `artifacts/bench/compare-il-aot-final3.md` | 同机同源码 IL / AOT 四维对比原始样本：包体、启动 5 次、trace 首帧、内存 5 次、`r1` 效率 3 次 |
| `docs/design/done/2026-11-24-nativeaot-migration-and-comparison.md` | AOT 迁移与验收记录：0 error / 0 IL2026 / 0 IL3050、384/384 单测、32 个 Spike 场景双形态通过、两处 AOT 与 IL 行为差异的具体案例 |
| `docs/design/done/2026-11-24-nativeaot-compat-audit.md` | AOT 兼容性静态审计（P0=4 / P1=12 / P2=9；XAML 编译绑定已具备条件） |
| `desktop/build-aot.ps1` / `publish-aot.ps1` / `run-aot.ps1` | AOT 构建、发布、运行三条脚本（与 IL 的 `build.ps1` / `publish.ps1` / `run.ps1` 平行） |
| AOT `Coax.Desktop.exe`（42,967,040 B） | 本轮实测：内嵌 `System.GC.ConserveMemory` / `LOHThreshold` / `Server` / `Concurrent` 四个 switch 名；产物目录无 `runtimeconfig.json` |

上一轮证据仍适用：`docs/evidence/2026-12-08-memory/`（env、gcdump、counters、A/B）
与 `.../round2/`（archive / host / journal spike、latency.probe）。

## 7 解耦与异步：必要性与边界

问题不是「要不要更解耦」，而是「哪几条通路值得付出解耦的代价」。先把同一份 169 s
`dotnet-counters` 采样（`counters-turns.csv`）里的几组前提数字摆出来。

### 7.1 前提：算力没饱和，但停顿不是算力问题

下表是 **IL 构建**上那 169 s 采样。左列是读数，右列是「换成 AOT 后这一项会怎样」——
因为最终形态是 AOT，不区分的话整节结论都会错。

| 指标（IL 实测） | 值 | AOT 下 |
|---|---|---|
| `dotnet.thread_pool.queue.length` | **max = 1**（169 个采样） | 不变（同样的调度器） |
| `dotnet.process.cpu.time[user]` | 合计 63.6 s / 169 s = **0.38 核** | 略降（无 JIT 线程），量级不变 |
| `dotnet.gc.pause.time` | 合计 **10.764 s = 6.37 %** 墙钟 | **不变**——AOT 不换 GC 算法 |
| `dotnet.jit.compilation.time` | 合计 **6.796 s = 4.02 %** | **归零**——AOT 没有 JIT |
| `dotnet.gc.heap.total_allocated` | 合计 8.18 GB = **49.6 MB/s** | 不变（分配是代码行为） |

结论要分三层，这是全文最关键的一次区分：

- **吞吐不是问题**（0.38 核、队列 max 1）⇒「多开线程 / 多拆进程去并行干活」没有收益。
- **JIT 那 4.02 % 已经是历史**：它不是靠改代码省掉的，是靠换构建形态省掉的，
  而且**已经付过账**（`compare-il-aot-final3.md`）。所以不要为它做任何设计改动。
- **剩下的只有 GC 那 6.37 %**。它不随构建形态变化，只能靠「调 GC 旋钮 / 降分配率 / 降压
  压力线」这一类改动解决。异步化对它**零作用**（GC 停世界时后台线程一起停），
  拆进程只是把开销搬到别的进程。这就是 §7.3 的起点。

所以「能改善的」其实只有三类，而且边界都很硬：**降当期开销**（K1 / K4 那类代码问题）、
**降分配率**（少造临时字符串 / 少复制正文）、**调 GC 策略**（§4 建议 4 + §7.6 的 DATAS）。

### 7.2 异步：有必要，而且不是重构——是接线

关键事实：**异步 API 早就写好了，只是 UI 路径没接**。

| 位置 | 现状 | 已有但未用的异步版本 |
|---|---|---|
| 「查看全文 / 复制全文」 | `MainWindowViewModel.cs:4917` 走 `Row.ReadFullOutput()` → `ToolOutputStore.Read()`：`Wait(pending)` + `File.ReadAllText`，**在 UI 线程上同步读最多 8 M 字符** | `ToolOutputStore.ReadAsync()`（`:221-241`）**全仓 0 调用点** |
| 归档一行 | `SessionArchive.AdoptOutput`（`:118-133`）在调用线程上 `File.Move`；写链积压时 `Append` 还会 `wait.GetAwaiter().GetResult()`（`:105`） | 无（需要新增，但只是把 move 放进写链） |
| 裁剪一批 | `TrimToCore`（`SessionRuntime.cs:644-676`）**每次裁一行**就 `Archive(row)` 一次 ⇒ 切会话 / 大回放 = N 次同步 `File.Move`，而 `EnforceRowBudget` 的注释明写「必须在 UI 线程执行」（`:511`） | 无 |
| 退出 | `SessionJournal.Dispose`（`:184`）阻塞等写链收尾 | 可接受（退出路径） |

「查看全文」这一条最典型：它不是架构问题，是**一行代码选错了重载**。8 M 字符的文件同步读
在本地盘上是几十毫秒到几百毫秒量级（未单独实测，标未验证），但它是**用户点一下就必须等**的
交互，而且异步版本就在隔壁。

异步的边界要说清楚：**只对「结果晚一帧到达用户不介意」的工作成立**。
- 成立：预览源回填、全文回填、档案落盘、日志写盘、摘要发送。
- 不成立：折叠后的预览文本（用户看到的就是它）、sticky prompt、滚动窗口定位——
  这些必须在当期算出，异步只会让界面先空一帧再跳，体验更差。所以 K1 的正解是**降复杂度**
  （O(全文) → O(需要)) 而不是异步化。同理 K4 的正解是把 `rows.IndexOf` 换成字典。

### 7.3 解耦进程：以 AOT 为最终形态后，这条路的动机被削掉一半

先说明为什么**异步和多线程解决不了** K2：

- GC 停顿是 stop-the-world，进程内**所有**托管线程一起停。开多少后台线程都躲不过。
- JIT 是「方法首次执行前必须编译」，编译发生在触发它的那个线程上。2.89 s 的稳态 JIT
  意味着**运行中**仍不断有方法第一次被调用——把工作搬到线程池只是换了受害者线程。

所以想消掉这 GC+JIT 合计 10.4 %，本来有三条路：换运行时开销的种类（AOT）、换承载进程（解耦）、
改代码。**AOT 这条已经建成并实测**（见 §0 表），于是：

- **JIT 这条动机彻底消失**。最终产物里没有 JIT，不需要为了躲 JIT 去拆进程。
  所以 `PublishReadyToRun` 这个中间态**不该引入**——它只是「半个 AOT」，会让构建链路
  多出一条无人验证的分支（IL / R2R / AOT 三条并存）。
- **GC 这条动机仍在，但解耦并不解决它**：GC 是进程内的回收器，把工具宿主搬出去只是让
  **别的进程**付它的 GC 开销。真正的作用是降低 UI 进程的分配率（49.6 MiB/s）从而降低
  UI 进程的 gen2 频率，而这个收益上界由「工具宿主占多少分配量」决定——本轮**没有这个拆分数据**
  （`dotnet-counters` 只有进程级），收益未验证，见 §5。

解耦的代价则是确定的、可量的：

- 每个 .NET 进程都有一份自己的运行时基线（堆预留、类型加载、线程池、GC 结构）。
  `Coax.AcpHost` 已经在付这一份；AOT 产物里它是单独的 3.7 MiB exe + 独立堆。
- dsh 桌面版本机一次采样是 **6 个进程合计 866.9 MiB 私有**（main 140.5 / host 250.2 /
  renderer 199.8 / renderer 64.7 / GPU 197.9 / utility 13.8）。这份「总计」很大程度上就是
  **进程数 × 运行时基线**。COAX 为了 GC 再拆两个进程，就是把刚压下去的内存又买回来。

⇒ **以 AOT 为最终形态的排序**：

1. **双轨定稿 + CI 闸门**（§7.5）。这是唯一与 AOT 强耦合的前置项：开发用 IL 图快，
   而 IL 构建**看不见** AOT 专有的失败。没有闸门，双轨的代价会在某个发版日一次性付清。
2. **GC 旋钮 A/B，且必须在 AOT 产物上复核**（§4 建议 4）。先说个好消息：
   AOT 不读 `runtimeconfig.json`（实测 AOT 产物目录**没有** `Coax.Desktop.runtimeconfig.json`，
   IL 产物有三个），但这两个旋钮走的是 `RuntimeHostConfigurationOption`，会被编译进镜像——
   在 42,967,040 B 的 AOT `Coax.Desktop.exe` 里 `System.GC.ConserveMemory` /
   `System.GC.LOHThreshold` / `System.GC.Server` / `System.GC.Concurrent` 四个 switch 名全部命中。
   所以 IL 上的 A/B 结论**可以**迁移到 AOT，但停顿量级仍要复测一次。
3. **代码级四条**（§4 建议 1 / 2 / 3 / 7）。AOT 对它们零帮助——这是本文最该强调的一点。
4. 只有 1–3 做完、AOT 上 GC 仍 > 3 % 时，才考虑拆进程；而且**只拆 MCP 工具宿主**
   （`Services/McpHost.cs` 的 `HttpListener` + `WciIndex` + 终端 VT）——
   它对 UI 只回传 JSON，**接口天然就是进程边界**，不需要新增状态同步协议。
   绝不拆「行 / 渲染 / 视图模型」：那条边界上每次交互都要回传整段会话状态，
   IPC 序列化成本会超过它省下的那点 GC。

### 7.4 结论

| 判断 | 内容 |
|---|---|
| **异步：有必要** | 3 处待接线（`ReadAsync` 接通、`File.Move` 进写链、批量裁剪）；第 4 条「退出阻塞」可接受，不是架构重构，收益是「点击不再等盘」 |
| **异步：不该扩大化** | 折叠 / sticky / 滚动必须当期完成，异步化只会更差；这几条要靠降复杂度 |
| **AOT：是最终形态，且已建成** | 实测首帧 −80 %（约 1,078 → 219 ms）、启动 −74.6 %、包体 −44.5 %；JIT 那 4.02 % 墙钟归零 |
| **AOT：不是内存方案** | Private 只降 2.7 %（363.07 → 353.40 MiB）；GC 那 6.37 % 一分不减 |
| **AOT：不要中间态** | 不引入 R2R；双轨只有 IL（开发）与 AOT（发布）两条 |
| **解耦进程：现在没必要** | JIT 动机已被 AOT 消灭；GC 动机的收益上界未量化（无子系统分配拆分）；每多一进程多一份运行时基线 |
| **解耦进程：有条件再做** | AOT 上 GC 仍 > 3 % 且能证明工具宿主占大头时，只拆 MCP 工具宿主这一条边界 |
| **最该先做的是** | §4 建议 1（折叠降复杂度）、2（diff 预览缓存）、7（`IndexOf`→字典）、3（空方法）——四条都是删代码量级的改动，**且 AOT 完全不改善它们** |

### 7.5 双轨（IL 开发 / AOT 最终）的唯一真实风险：parity gap

`desktop/Directory.Build.props` 的 AOT 属性组带 `Condition="'$(PublishAot)' == 'true'"`，
于是**开发构建（IL）里这些设置全部不生效**：

| 设置 | IL 开发构建 | AOT 发布构建 | 后果 |
|---|---|---|---|
| `JsonSerializerIsReflectionEnabledByDefault` | 默认 `true` | **`false`** | 开发时写反射式 `JsonSerializer.Serialize<T>` 能跑通；AOT 下抛异常 |
| `EnableAotAnalyzer` / `EnableTrimAnalyzer` | **关闭** | 打开 | IL2026 / IL3050 / trim 警告只在发布时出现，本地 `dotnet build` 干净 |
| `PublishTrimmed` / `TrimMode=full` | 不裁剪 | 裁剪 | 反射、动态程序集加载类问题只在发布时暴露 |
| `SelfContained` | `false` | `true` | 运行时文件集合不同 |

这不是假想风险，**上一轮迁移已经踩过**：`GrokTerminalBridge` 的 `wait_for_exit` 时序
（AOT 下会在最后一批输出合批前返回，稳定丢 18 行）、`AgentTerminals.ApplyPending` 的批处理窗口，
两处都是「AOT 与 IL 行为不同」才暴露出来的（`2026-11-24-nativeaot-migration-and-comparison.md` §1.1）。

缓解只有两条，且都不该塞进本地开发循环（ILC 慢，正是双轨存在的理由）：

1. **CI / 每次合并跑一次 AOT publish 闸门**：`desktop/build-aot.ps1` + `Coax.Spike` 场景。
   上一轮的验收方式就是「32 个场景 AOT / IL 双形态各跑一遍」，这是成本最低的回归面。
2. **把「AOT 专用 API」写进 review 清单**：反射式 STJ、`Assembly.Location`、
   动态程序集加载、`Type.GetType(string)`——这几类在 IL 下静默通过，只会在发布日炸。

顺带一条**度量口径**建议：AOT 下不要依赖 `dotnet-counters`（对 NativeAOT 的支持本轮未验证），
把产品内的 `memory.tick ... gcms=GC.GetTotalPauseDuration()` 作为唯一口径——它已经和
`dotnet-counters` 在本轮 IL 窗口里对上过（10,771.701 ms vs 10.764 s）。AOT 产物里也照样能用：
`GC.GetTotalPauseDuration()` 是 GC API，不依赖诊断管道。

### 7.6 一个 AOT 下才值得试的新旋钮：DATAS

.NET 9 起有 `GarbageCollectionAdaptationMode=1`（Dynamic Adaptation To Application Sizes，
DATAS），由 GC 自己按负载调整堆大小——正是「内存优先」想要的东西，而且它同样走
`RuntimeHostConfigurationOption`（`Microsoft.NET.Sdk.targets:580-582`），AOT 下生效。

**但**：DATAS 只对 Server GC 有效，而当前是 `ServerGarbageCollection=false`（工作站点 GC）。
所以这不是「打开一个开关」，而是「换一套 GC 配置」：`Server=true` + `DynamicAdaptationMode=1`
对照当前 `Server=false` + `ConserveMemory=9`。本轮**没有实测**，列为候选，
与 §4 建议 4 合并成一次 A/B（同构建、同场景、以私有提交为准，因为 `ws` 会被换页带偏）。
