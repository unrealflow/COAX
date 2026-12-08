# 2026-12-08 COAX 复核 P1–P7 与架构级卡顿（对照 dsh 桌面版 / ZCode）

> **2026-12-08 修订（第四次，响应 `round-02` FAIL）**：19:56 用当前源码重建 AOT 产物，
> AOT 离线场景 22/22 通过（`pressure` / `vm` 转 PASS）；真实 grok agent 的 leader 与独立宿主
> 两条进程外通道均实测，并修正了 leader 通道被误判为「回退 stdio」的假告警。逐条响应见 §8。
>
> **2026-12-08 修订（第三次，响应 `round-01` FAIL）**：逐条复核评审意见后更新。要点：
> ① diff 预览缓存的作用域更正为 `ShowsChevron → IsFoldable → HasPreview → PreviewText`
> 这条属性通知路径，界面显示走 `App.axaml:410,543` 的 `PreviewSource → FoldPreviewText`；
> ② K1 的两处真实热点落地：`SetFullOutput` 不再在 UI 线程预折，预览控件在量列宽前先判缓存；
> ③ 压缩闸门从「等待时长上限」改为「私有提交 1024 MB 兜底」，并补 100 s 回合 trace；
> ④ 补齐整改后的同构建量测：滚动延迟 5 次、折叠成本、GC 旋钮单对 A/B；
> ⑤ 「查看全文」已接 `ReadAsync`，发布脚本对 `-SkipMockAgent` 跳宿主给出显式告警；
> ⑥ §4 的状态列逐条对齐代码，K3/K5/K6 等未做项在 §4/§5 明示。所有结论均附本轮工具输出。
> 未完成项见 §4 状态列与 §5；数值口径见 §1。

- 上一轮：`done/2026-12-08-coax-memory-vs-dsh-zcode.md`（7 条内存问题 + 8 条建议）、
  `done/2026-12-08-coax-memory-round2.md`（12 项整改落地）。
- 本轮两件事：① 逐条复核 7 条内存问题在当前代码里是否真的解决了；② 换一个维度看
  **卡顿**——不看「占多少内存」，看「什么操作会把帧堵住」，并对照 dsh / ZCode 的架构。
- 构建标识：`Coax.Desktop.dll`（17:21:25，5,289,984 B）、`Coax.Acp.dll`（16:59:34，311,296 B）
  【实测】。仓库 HEAD `50a607a`；本轮整改在工作区，未提交。`-Dev -Fast` 为 0 warning / 0 error；
  `dotnet test` 结论见 §6。量测所用的 16:59 构建与最终 17:21 构建源码相同（17:04–17:08 的
  GC 旋钮 A/B 改动已还原），仅 csproj 往返导致重编。

## 0 摘要

**复核结果：7 条里 3 条解决、3 条部分解决、1 条「实现已改、结论需改写」。**

| 编号 | 上一轮的结论 | 本轮复核 |
|---|---|---|
| P1 单进程承载一切 | 单进程 | **部分解决**：agent 侧已拆出 `Coax.AcpHost`（实测宿主在 2.7 s 出现）；工具宿主侧（MCP HTTP、WCI 索引、终端 VT、图片解码）仍在 UI 进程 |
| P2 内存即真相 | 磁盘只写不读 | **解决**：`SessionArchive` / `SessionJournal` 双磁盘投影 + 回读路径 |
| P3 缺第三态 | 只有「占内存 / 丢内容」 | **部分解决**：摘要态已落地；发给 agent 的 `x.ai/session/compact` 真实支持未验证 |
| P4 多容器各存一份 | 预算可绕过 | **解决**：预览源有界 + 图片硬预算 + 字节租约；工具预览源三处都裁到首尾 16K+16K（本轮补全），diff 预览缓存只作用在 chevron 的属性通知路径 |
| P5 治理作用在指标上 | 指标→动作 | **结论改写**：`RelieveHeapPressure` / `Poll` 是刻意的空锚点，回收统一由 worker 按分配率决定；不是「空方法漏实现」 |
| P6 大部内存无预算 | 无降级路径 | **部分解决**：托管侧已统一 `SessionMemoryBudget`；渲染表面 / 字体 / JIT 仍无预算。积压队列的软/硬上限是刻意顺序 |
| P7 启动即全量构造 | 缺每会话预算 | **解决**：`ProcessBudget` 字节租约 + 面板懒构造（实测 `startup.deferred` 只花 0 ms） |

**卡顿结论：COAX 有 6 条会把帧堵住的通路，其中 3 条在 dsh / ZCode 里结构上不存在。**

「结构上不存在」专指这三条：

- **K1**：正文折叠直接在 UI 线程上跑。dsh 侧对应位置的数字完全不同——
  `packages/compaction/compaction-tool-result-pruner/src/config.ts:11-13` 是
  `thresholdChars: 8192 / headChars: 4096 / tailChars: 1024`：超过 8192 字符的工具结果
  **在主机侧就被裁成首 4096 + 尾 1024**，根本不会有一个 8 M 字符的正文被送进渲染层，
  也就不存在「在 UI 线程上折 8 M 字符」这一步。**本轮做了三层：折叠本身从「物化全部视觉行」
  改成「单遍扫描、只为首尾预算切字符串」（同一次 `Coax.Spike fold` 里 8 M 字符 60 列行
  `82.78 → 0.01 ms`、单长行 `49.97 → 2.10 ms`，约 8000× / 24×；分配 146,957 → 26–28 KB）；
  首尾裁剪落到模型层——`PreviewSource` 三条读取路径都先裁到首尾 16K+16K；两处 UI 热点收口
  （`SetFullOutput` 不再预折，控件在量列宽前先判缓存）。预览控件测量期看到的正文上限是 32K
  字符，按对拍表约 0.1 ms，不再出现 8 M 字符级折叠。**
- **K2**：手动阻塞 compacting GC——dsh 源码零 `global.gc()`，Electron 也无此能力。
  **本轮加了「回合 / 回放进行中不做阻塞压缩」的闸门**（私有提交超过 1024 MB 才兜底打断），
  把 MemoryGuard 自己制造的单次 550 ms 停顿挪出用户注视窗口；运行时侧的 gen2 底噪做了一次
  同构建单对 A/B（`ConserveMemory` 9 → 0：同长度回合内暂停 676 → 543 ms，回合内私有均值
  378 → 415 MiB），按「内存优先」保留 9，数据与局限见 §4-4。`Busy` 只覆盖当前活动会话的回合与回放，后台会话不在信号里。
- **K6 的换页一半**：`SetProcessWorkingSetSize(-1,-1)` 把工作集清到 7 MiB——两边都没有这一步。

K3 / K4 / K5 是形态差异与实现缺陷，不是「别人做不到」。

三个最硬的数字【实测】：

1. `FoldPreviewContract.For` 折 8,000,000 字符的正文：同一次 `Coax.Spike fold` 运行里，
   整改前实现 **82.78 ms / 146,957 KB 分配**，整改后 **0.01 ms / 27 KB 分配**（60 列分行，
   约 8000×；单长行 49.97 → 2.10 ms，约 24×）。进程级整跑在 13.6–21.6 ms 间波动，
   差异来自首次 JIT / 启动状态，验收看比值与成本表。折叠只需要首尾几行，旧实现把**每一行**
   都物化成 `string`；新实现只保留首尾切片。
2. 8 轮串行回合 170 s 内，`GC.GetTotalPauseDuration()` 累计 **10.77 s（6.3 %）**，单秒峰值 438 ms
   （`dotnet-counters` 的 `dotnet.gc.pause.time` 合计 10.764 s，`memory.tick` 末次 `gcms=10771.701`，
   两个口径对得上）。**其中只有 1.14 s 是 MemoryGuard 自己的 finish/maint/compact 造成的，
   其余约 9.63 s 是运行时自己在别处做的 gen2**——`ConserveMemory=9` 加 49.6 MiB/s 均值分配率
   （峰值 369.2 MiB/s）把 gen2 推到 0.42 次/秒（`gc0/gc1/gc2 = 519/505/73`）。
3. MemoryGuard 自己的阻塞式压缩（`GC.Collect(..., blocking: true, compacting: true)` +
   `LargeObjectHeapCompactionMode=CompactOnce`）在同一个窗口里制造了单次 **550 ms** 的停世界
   （`memory.gc.compact ... ms=719 pause=550`），而且它**在回合进行中**就触发了。本轮闸门
   把这类压缩推迟到当前回合结束；私有提交超过 1024 MB 时仍会兜底打断。运行时自身的 gen2 不受影响。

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

口径说明：这份对比生成于 **2026-11-27**。本轮 18:33 与 19:56 两次用当前源码重跑 AOT 产物
（`artifacts/win-x64-aot`，19:56 的 Desktop 43,026,432 B，整包 73.1 MiB），同场景启动首帧为
AOT 391–422 ms（中位 406）对 IL 1297–1500 ms（中位 1344），比值约 0.30，见
`post-fix-2/aot-summary.txt`；19:57 的 22 个离线 Spike 场景在 AOT 上全部 exit=0
（`post-fix-2/aot-spike-scenarios.txt`）。上表保留作 2026-11-27 的历史量级参考。

⇒ 三条推论，构成 §7 的骨架：
1. AOT 把 JIT 那 4.02 % 墙钟与 K5 的 1.5 s 首帧**吃掉**，所以这两项不必再单独优化，但
   **必须在最终形态上复测**（AOT 只把「有 JIT」变成「没 JIT」，不含任何代码改动）。
2. AOT **吃不掉 GC 那 6.37 %**，也吃不掉 K1 / K4 / K6——那三条是代码问题，最终产物里原样存在。
3. AOT 不是内存方案：Private 只降 2.7 %。想靠它解决 P6 是不成立的。

## 1 复核口径

- **证据分级**：`【实测】` = 本机进程/探针读数；`【读码】` = 关键行已定位、无运行证据；
  `【推断】` = 由前两者推得。
- **本轮取数方式**：以读代码为主，复用 2026-12-08 当天的实测（`docs/evidence/2026-12-08-memory`、
  `-jank`）。整改后用 `Coax.Spike fold` 做了同机对拍与成本对照；在 16:59 构建上用
  `COAX_PROBE_VISUAL=1` `run.ps1 -Dev -Shot` 在隐藏桌面跑了 5 次，截图、布局树与
  `66-visual.probe.txt` 已归档到 `docs/evidence/2026-12-08-jank/post-fix/`。同构建
  `scroll.latency`：56.4 / 63.1 / 72.7 / 91.6 / 93.8 ms（按大小排序，中位 72.7、均值 75.5；
  488 行 / extent 44,902 / viewport 714），整改前基线 102.5 / 107.4。另用两轮 100 s mock 回合
  抓 trace，确认 `memory.gc.compact` 都落在 `busy=0` 之后（见 §3 K2），并对
  `ConserveMemory` 做了一次同构建单对 A/B（§4-4）。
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
`Coax.AcpHost.exe`，`GrokSession.cs:505-521` 优先走宿主、失败才回退同进程 stdio；
默认还会先接共享 leader 守护进程（`GrokSession.cs:487-491`），两条通道都在进程外。
`trace-host.txt` 里 `Coax.AcpHost` 在 2.7 s 出现、`Coax.AcpHost+Coax.MockAgent` 在 3.2 s 出现，
`agent.started` 落在 2563 ms，宿主分支确实生效了。

工具宿主侧本轮已拆：`Services/McpHost.cs` 删除，`HttpListener`、每请求 `Task.Run`、SSE 与鉴权
搬到 `Coax.AcpHost/McpRelay.cs:20-25`；桌面进程只保留 `Services/McpBridge.cs` 的命名管道服务。
仍在 UI 进程线程池上的是工具执行体（`McpToolSurface` 的 `terminal_snapshot`、WCI 检索、目录列举），
以及 `WciIndex` 的正文缓存（`:383`），它们依赖桌面侧状态。

⇒ 结论：**agent 与 MCP HTTP 监听都已拆出桌面进程；工具执行体仍在桌面进程。**
对卡顿的影响见 K3：线程池被 MCP 请求占住时，UI 线程拿不到 CPU。

另外一个操作性事实（`【读码】`+`【实测】`）：`desktop/publish.ps1:116-147` 确实会 publish 宿主并
合并进主包根目录（失败即 `ACPHOST-PUBLISH-FAILED` / `ACPHOST-MISSING` 退出），发布形态没问题。
但两处会静默退回同进程：

- **开发构建不复制宿主**：`desktop/Coax.Desktop/bin/Release/net10.0` 下查不到 `Coax.AcpHost.exe`
  （那里只有 `Coax.Acp.dll`），`ResolveHostPath`（`AcpHostTransport.cs:147-165`）靠
  `../../../Coax.AcpHost/bin/{Release,Debug}/net10.0/Coax.AcpHost.exe` 这个开发路径候选命中。
  `build.ps1 -Dev` 编的是 `Coax.slnx`，会连带编宿主（本机 15:50 有产物）；只有 `-Dev -Fast`
  不编宿主。若宿主从未编过，开发/取证环境就会走
  「host transport unavailable, fallback to in-process stdio」（`GrokSession.cs:527`）；
  现在会同时弹 `agent.host.fallback` toast 并写 trace，不再静默。
- **合并段有独立开关**：宿主合并由 `-SkipAcpHost` 控制（`publish.ps1:114-151`），
  `-SkipMockAgent` 只影响 mock（`:81`）。跳过宿主时写控制台 `WARNING` 与包内
  `ACPHOST-MERGE-SKIPPED.txt`，回退不再静默。

⇒ P1 的收益在发布形态成立。开发 `-Fast` 且宿主未编过时，若共享 leader 也不可用，
会话回退同进程 stdio，同时弹 `agent.host.fallback` toast 并写 trace（`SessionController.cs:171-179`）。

### P2 内存即真相 → 解决

`ViewModels/SessionArchive.cs`（磁盘 NDJSON，按段）+ `ViewModels/SessionJournal.cs`（跨重启投影）
+ `SessionRuntime.RevealArchivedAsync` 构成「裁剪 → 落盘 → 按需回读」闭环，`SessionJournal` 还有
`ReadTailAsync` / `ReadBeforeAsync`（`:120-160`）两条回读路径【读码】。

两个残留成本，都不影响「已解决」的判定，但影响卡顿：

- `SessionJournal.Load()`（`:239-255`）与 `RebuildIndexLocked()`（`:285-309`）用
  `File.ReadLines` **全量扫段**而不是读 footer；manifest 缺失或损坏时退化成全扫。
- `SessionJournal.cs:184` 是 `tail.GetAwaiter().GetResult()`——同步阻塞等写链。

### P3 缺第三态 → 部分解决

摘要态已落地（`SessionRuntime.NoteCompacted` / `BuildSummary`，`SummaryChars=1_000`，
`SessionMemoryBudget.cs:66`），并有 `x.ai/session/compact` 的投递（30 s 节流）【读码】。
真实 grok 是否支持该扩展方法**没有验证过**（round-2 §3 已自认），所以「第三态对 agent 侧生效」
仍是未验证项；本地摘要态本身是成立的。

### P4 多容器各存一份 → 解决

证据：`Rows.cs:1212-1226` 预览源一律只留首尾 16K（`ToolOutputStore.BuildPreviewSource`，落盘与否一致），
`ImageDecoder` 改成硬预算 + 淘汰（`ImageCacheBytes=16 MiB`，`SessionMemoryBudget.cs:102`），
`ProcessBudget` / `Lease.ReportBytes` 让字节占用可降级【读码】。

初稿的「diff 正文每次绑定读取都重折」在复核时被更正了作用域：`PreviewText` 没有直接绑定，
它的读方是 `HasPreview`（`Rows.cs:1280`），再往上 `IsFoldable`（`:1478`）→ `ShowsChevron`
（`:1494`）→ `App.axaml:406,539` 的 `IsVisible`。所以 diff 缓存（`Rows.cs:1250-1253`）只在
每次属性变更通知后读一次，按 `DiffSection.Body` 的 string 引用失效；**工具预览真正的显示路径是
`PreviewSource` → `FoldPreviewText`，本轮把它的三条来源都裁到首尾 16K+16K**，见 §3 K1。
`DiffSection.Body` 由 `MainWindowViewModel.DiffBodyOf` 生成，上限 200,000 字符；按
`Coax.Spike fold` 的插值，200 K 字符约 0.5 ms（同构建 64 K / 256 K 实测 0.14–0.59 ms）、
分配约 27 KB，且只在 diff 正文变化后的第一次读取发生。

可见变化（round-02 点名）：预览源被夹到首尾 16K+16K 后，正文里带 `PreviewMarker` 表示中间行数
不可知，因此 32 K–8 M 字符的工具输出，省略行由「`… +N lines`」变为裸「`…`」。≤32 K 的正文与
≤200 K 的 diff 仍保留精确条数，显示不变。分支与断言见 §4-1 与
`PreviewMarkerProducesBareEllipsisForEveryKind`。

### P5 治理作用在指标上 → 实现已改，结论需要改写

当前 `MemoryGuard.RelieveHeapPressure(bool)`（`:437-444`）与 `Poll()`（`:433-435`）都是
**有注释的空锚点**：回收触发统一由 250 ms worker 按 `allocRate` / 保留增长决定，UI 路径只在
收尾 / 切换 / 换页时投递请求。初稿把它们读成「漏实现的空方法」是错的；真正的问题是调用点
`SessionController.cs:569` 的注释还写着「到压力线当片就回收」，与实现相反——本轮已改成
「后台 worker 决定，这里保留调用点」。

P5 的原始判断仍然成立：`CompactDue`（`:855-860`）看的是 `GapBytes` / `FragBytes` 两个**派生指标**，
`MaybePage`（`:899-919`）看的是 `pwsp` 差值与最小间隔，都不是「驻留超线就降级」。
区别是：这是当前策略，不是漏实现。

### P6 大部内存没有预算 → 部分解决

托管侧已经统一（`SessionMemoryBudget.cs` 全量常量：行 400/120 万字符、工具正文 8 M 字符 ×2、
终端 5000 行/24 MiB、图片 10 条/16 MiB、会话预留 32 MiB、进程 256 MiB）【读码】。
未覆盖的是渲染表面、字体缓存、驱动私有提交——round-2 §3.1 明确划到 scope 外。

**以 AOT 为最终形态后，这一条的范围缩小了**：清单里的「JIT 代码 / ReadyToRun 映像 / 类型加载
元数据」在 AOT 里是编译期确定的静态映像，不随会话增长、不受 `ConserveMemory` 影响，
也不再是「可以降级却没预算」的对象。实测的代价是 Private 只降 2.7 %（363.07 → 353.40 MiB，
`compare-il-aot-final3.md`）——也就是说 **AOT 省下的那部分本来就不是大头**：
大头仍是托管堆与渲染表面。P6 剩余的部分不能指望 AOT 帮上忙。

补一条初稿误判、复核后确认是**刻意设计**的常量顺序（`【读码】`）：

```
PendingUpdateSoftBytes = 8 MiB   // 达到它才把积压落盘
PendingUpdateHardBytes = 6 MiB   // 达到它就让生产者等
```

初稿把它写成「常量倒挂 ⇒ 溢出不可达」。当前代码的注释明写顺序是「先背压、后溢出」：
正常流式靠背压把生产方停在 6 MiB，避免每条更新都做一次「克隆 + 序列化 + UTF-8 编码」的
落盘开销；只有背压等待超时（`BackpressureWait = 5 s`）后积压继续涨到 8 MiB 才启动磁盘溢出。
这个权衡是有意的——它把成本从「常态落盘」换成「UI 长期不排空时每条更新最多等 5 s」
（`PendingUpdateQueue.cs:229-241` 每次入队单独计时，不是整轮合计 5 s）。

代价仍然是真实的：阻塞的是 ACP 读线程，它一停，agent 的 stdout 管道反压，整轮输出就顿住
（记作 K6）。本轮不改这个顺序；要改需要先证明「常态落盘」比「偶发 5 s 背压」更划算，
并把溢出的 5 s 长等改成可观测的告警。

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

链路分两段：

1. **流式落地**：`Rows.SetFullOutput`（`:1212-1226`）把正文裁到首尾 16K+16K 存成预览源并
   通知属性变更，UI 线程不再折正文。复审前这里会整段折一遍，而且结果没有直接绑定读方。
2. **显示与判可折叠**：`App.axaml:410,543` 把 `PreviewSource` 绑到 `FoldPreviewText`，控件在
   `MeasureOverride` 里按实际宽度折预览源；`ShowsChevron` 走
   `IsFoldable`（`:1478`）→ `HasPreview`（`:1280`）→ `PreviewText`（`:1242`），diff 分支按
   string 引用缓存。

整改前的实现在 `Coax.Acp/FoldPreviewContract.cs`：`WrapLines` 先把**全部视觉行**物化成
`List<string>`，再取前 N 行；成本 O(全文)，分配 O(行数)。

**本轮整改**（`FoldPreviewContract.cs:43-240`）：

- `VisualLineWalker` 单遍扫描，只在内存里保留首 / 尾预算的切片，不再为每一行切 `substring`。
- `HeadTailVisual` 只物化 `first + last` 个片段；省略计数仍在同一遍扫描里得到，输出逐字符不变。
- `HeadVisual` 最多物化 `lines + 1` 行；`CountVisualLinesUpTo` 让「是否超过 3 行」的提示折叠
  在数到第 4 行就停，不再扫完整段正文。
- ASCII 走不经过 `Rune.DecodeFromUtf16` 的快路径（正文绝大多数是 ASCII）。
- `FoldPreviewText.UpdateText`（`Controls/FoldPreviewText.cs:73-100`）：宽度、正文、类型都没变
  时直接返回，不再每次测量先建两个 `FormattedText` 量列宽。复审指出的「先量列宽再判缓存」
  已消除。
- `SetFullOutput`（`Rows.cs:1212-1226`）：只记预览源并通知，折叠推迟到首次读取；8 M 字符正文
  不再在流式路径上进入 UI 线程。

验证：`Coax.Spike fold` 对固定边界 + 400 组随机输入与整改前实现逐字符对拍 **PASS**；
成本对照（同机、单次进程内采样；绝对值受首次 JIT / 进程状态影响，复跑区间 13.6–21.6 ms 属进程级读数）【实测】：

| 正文字符 | 形状 | 整改前 | 整改后 | 分配（前 → 后） |
|---|---|---|---|---|
| 64,000 | 60 列分行 | 0.51 ms | 0.33 ms | 1,177 → 28 KB |
| 1,000,000 | 60 列分行 | 8.78 ms | <0.01 ms | 18,378 → 28 KB |
| 4,000,000 | 60 列分行 | 50.53 ms | <0.01 ms | 73,489 → 27 KB |
| 8,000,000 | 60 列分行 | 82.78 ms | **0.01 ms** | 146,957 → **28 KB** |
| 8,000,000 | 单行超长 | 49.97 ms | 2.10 ms | 73,728 → 27 KB |

8 M 字符是 `ToolOutputMemoryChars`（`SessionMemoryBudget.cs:30`），即**不落盘的上限**。
1 M 以上正文超过 `MaxExactCountChars=256 K`，只扫「首尾预算 + 1 行」并写裸 `…`，成本封顶；
64 K 段仍保留精确条数，所以是 0.33 ms。整改前后 8 M 60 列行的比值约 8000×，单长行约 24×。

**一处可见变化**：`SetFullOutput` 现在把「不落盘」正文也夹到首尾 16 K + 16 K
（`Rows.cs:1212-1226`，`ToolOutputStore.BuildPreviewSource`），32 K–8 M 字符工具输出的省略行
因此从「… +N lines」变成裸「…」——中间行数已经不可知，不能再展示伪精确计数。
产品路径里 ≤32 K 的正文不受影响。AOT 真实渲染截图 `post-fix-2/66-tool-row.png`：
read 8 万行显示首 5 行 + 裸 `…` + 尾 3 行（`previewLines=9 ellipsis=True counted=False`），
execute 4 万行同为裸省略号。

剩余成本：`withCount` 的省略计数在正文 ≤256K 字符时仍要扫一遍传入正文（产品路径通常 ≤32K），
所以下限是「单遍扫描」；`read` / `list` 与超过上限的外部正文已改成「首尾预算 + 1 行」即停，
成本与正文长度无关。

### K2 手动阻塞压缩 + ConserveMemory=9（自伤型）

两个独立机制叠在一起：

1. **运行时侧**：`System.GC.ConserveMemory=9`、`System.GC.LOHThreshold=4194304`、
   `Concurrent=true`、`Server=false`。**这四个都走 `RuntimeHostConfigurationOption`**
   （`Coax.Desktop.csproj:18-19,23,29` + SDK 自带的 `Concurrent`/`Server` 映射），
   所以它们**编译进 AOT 镜像**，在最终形态里同样生效（本轮对 18:33 产物的
   `Coax.Desktop.exe` 逐个 `findstr`，`System.GC.ConserveMemory` / `LOHThreshold` /
   `RetainVM` / `Concurrent` 四个名字全部命中）。
   这一点必须强调，否则容易误判成「AOT 不读 runtimeconfig ⇒ 旋钮失效」——不会。
   `ConserveMemory=9` 的语义是「用更多 GC 换更少内存」。实测 173 s 内
   `gc0/gc1/gc2 = 519/505/73`，**每秒 0.42 次 gen2**，累计暂停 10.77 s，其中只有 1.14 s 出自
   MemoryGuard 的显式调用（见 §1 口径）——**这一档的绝大部分暂停是运行时自己产生、MemoryGuard 看不见的**。
   `LOHThreshold` 抬到 4 MiB 让中等大数组（1–4 MiB，正是每行正文和 StringBuilder 的尺寸）
   从 LOH 挪进普通堆 ⇒ gen2 更大更贵，和 `ConserveMemory=9` 互相加重。
   **AOT 不改变这一条**：GC 是同一个 GC，分配是同样的分配 ⇒ 6.37 % 一分不减。
2. **MemoryGuard 侧**：`Compact`（`:885-908`）显式
   `GCSettings.LargeObjectHeapCompactionMode = CompactOnce` +
   `GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true)`
   + `WaitForPendingFinalizers()`。

它的「安全」前提是 `IdleFor(IdleCompactMs=1000)`（`:50`；定义在 `:524-526`），而 `IdleFor` 只看
**最近一次输入/布局**（`:524-526`）。回合进行中 agent 思考的 1 s 空档就满足条件。
实测证据：8 轮忙碌窗口（`busy=1` 全程）里仍然发生了

```
t=140.8s  memory.gc.finish  ms=195 pause=178 frag 195->13
t=165.2s  memory.gc.compact ms=719 pause=550 gain=140
```

单次 550 ms 的停世界，`gcc2=1`。空闲窗口里也一样：38 s 空闲里 4 次带暂停的 GC 合计 314 ms
（39 + 50 + 139 + 86），峰值 139 ms。

**本轮整改**：`ServicePending`（`:677-727`，闸门 `:724`）与 `MaybeCompactWhenIdle`
（`:829-866`，闸门 `:844`）在真正执行阻塞压缩前加 `Busy?.Invoke() == true` 闸门——`Busy` 是
「当前活动会话回合进行中或回放中」。压缩待办仍留在 `_compactWanted`，回合结束后由
`MaybeCompactWhenIdle` 补做；`ServicePending` 的非压缩 gen2 + 终结器等待不拦。闸门另加
驻留量兜底：私有提交 ≥ `BusyCompactPrivateMb=1024`（`:67`，判定 `:869`）时允许打断回合。
局限：mock 回合私有峰值 402 / 432 / 476 MiB，1024 MB 分支本轮未被真实数据触发，只有代码路径。

**同构建验证**（16:59 构建，100 s mock 回合，证据 `post-fix/turn-busy-summary.txt`）：

```
17:00:47.651  busy=1
17:01:54.082  busy=1  gcms=870.160   （回合内三次 memory.gc.maint，pause 均为 0；无 compact）
17:01:55.214  busy=0  gcms=947.303
17:01:57.457  memory.gc.compact claim=380->334 gap=28->0 frag=6->1 gain=34 ms=122 pause=109
```

同一代码第二轮 100 s 运行：`busy=1` 16:54:10 → 16:55:20，`memory.gc.compact` 落在
16:55:21.532（`busy=0` 之后），`pause=158`。两轮都没有在回合内出现压缩停顿。
运行时自身 gen2 的旋钮 A/B 见 §4-4。

对照：**dsh 源码里没有任何 `global.gc()`**（`apps` / `packages` 全树只有测试与 benchmark 用
`--expose-gc`）【读码】；V8 自己决定何时回收，主进程不被 JS 代码停顿。ZCode 是 Electron，
同样没有手动 GC 的能力。COAX 是三方里唯一**主动制造**停世界的。

换页在回合中默认让路：`busy=1` 时 `MaybePage` 不按「空闲 / 失焦」规则换页；但私有提交越过高水位
`BusyPageHighWaterMb(900)` 且距上次换页 ≥20 s 时，受控换一次（`MemoryGuard.cs:912-940`），
避免长回合收尾后一次性回填。16:59 构建的两轮 100 s trace 里，`memory.page.request` 都发生在
`busy=1`，实际 `memory.page reason=release` 落在 `busy=0` 之后（17:01:54.276 request →
17:01:56.767 release）；受控阈值实跑下 `busy=1` 期间已能触发 `busy-highwater`
（`post-fix-2/busy-gate-forced.tsv`：3.0 s，ws 381→27，31 ms 后 recover）。
历史 170 s 运行里 `private` 从 312 MiB 涨到 861 MiB（152 个 tick 中 149 个 `busy=1`），紧急档
默认关闭（`COAX_MEM_EMERGENCY_PWSP`）。1024 MB 兜底只作用于压缩，不作用于换页；
长回合的内存上界靠回合内高水位换页与收尾压缩共同约束（§4-13）。

### K3 单 UI 线程 + 工具执行体留在本进程

dsh 的形状：Electron main 只管窗口，agent 在独立 Node host（业务走 HTTP/WS，不走 Electron IPC），
渲染在 renderer 进程，GPU 单独进程——我机上一次采样是 6 个进程（main 114.2 / host 123.4 /
renderer 201.5 / renderer 138.6 / GPU 124.6 / utility 51.1，WS MiB）。任一进程卡住，其余照跑。

ZCode 的形状：Electron main + `utilityProcess.fork` 的 host 与 scheduler + `zcode.cjs app-server --stdio`
的 NDJSON JSON-RPC 子进程【读码】。

COAX 的形状：**一个 CLR 进程、一个 UI 线程**，其上同时是
排版引擎（Avalonia）、视图模型（14957 行的 `MainWindowViewModel`）、会话投影（`SessionController.Flush`）、
正文折叠（K1）、以及工具执行体（`McpToolSurface` + `WciIndex` + 终端 VT + 图片解码）。
MCP 的 `HttpListener` 与每请求调度已移到 `Coax.AcpHost`；执行体仍在同一进程的线程池。
`UiWorkScheduler` 的 8 ms 时间片（`SliceBudgetMs=8`，`UiWorkScheduler.cs:192-231`）是对的，
但它只能在**同一根线程**上切分自己的活；线程被 MCP 请求的 `Task.Run` 抢走 CPU 时它无能为力。

⇒ 这一条是「修其他五条都绕不开」的地基问题：agent 与 MCP 监听已出进程，执行体仍在进程内。

### K4 滚动路径上的 O(n²) 与每帧分配

`MainWindow.axaml.cs:7361-7412`，每次 `ScrollChanged` 都跑 `UpdateStickyPrompt`。整改后的形状：

```csharp
// MainWindow.axaml.cs:7372-7387（节选）
_stickyRowIndex.Clear();
for (var i = 0; i < rows.Count; i++)
    if (rows[i] is TranscriptRow row) _stickyRowIndex[row] = i;
foreach (var presenter in TranscriptList.GetVisualDescendants().OfType<ContentPresenter>())
{
    if (presenter.DataContext is not TranscriptRow row) continue;
    if (!_stickyRowIndex.TryGetValue(row, out var index)) continue;
    var point = presenter.TranslatePoint(default, _scroll);   // 每次仍做一次坐标变换
    if (point is null || point.Value.Y + presenter.Bounds.Height <= 1) continue;
    if (index < firstIndex) { firstIndex = index; firstY = point.Value.Y; }
}
// 反向扫描找上一个 UserRow：MainWindow.axaml.cs:7394-7400
for (var i = Math.Min(firstIndex, rows.Count - 1); i >= 0; i--)
{
    if (rows[i] is not UserRow) continue;
    stickyIndex = i; break;
}
```

整改前这里是 `rows.IndexOf(row)` 逐 presenter 线性查找（`IList`），`GetVisualDescendants()` 每次
分配一个 `IEnumerable` 链；`TranslatePoint` 还要沿视觉树做一次坐标换算。已实现约 30 个
presenter × 400–488 行 ⇒ 单次滚动事件约 1.2–1.5 万次比较 + 30 次坐标变换 + 一次遍历分配，
滚动事件按帧率来 ⇒ 每秒几十万次比较，全部在 UI 线程。

**本轮整改**（`MainWindow.axaml.cs:7372-7387`）：每次滚动先建一次 `_stickyRowIndex`
（复用同一张 `Dictionary<TranscriptRow,int>`，行数上限 400+），presenter 循环里只做 O(1) 查找。
单次滚动从「约 30 × 488 次线性比较」降到「1 × 488 次建表 + 30 次查找」，并保留同一次
`TranslatePoint`。

紧接着（`:7394-7400`）还有一次**反向线性扫描**找上一个 `UserRow`，最坏走满 400+ 行。
这段仍在 UI 线程，但它只做引用判断、没有坐标换算；本轮没有改。

再叠 K1 的 diff 分支：初稿说「diff 行每帧重折 200 K 字符」。本轮给 diff 预览加了按 string
引用的缓存（`Rows.cs:1250-1253`，见 P4），它消除的是 `ShowsChevron` 通知路径上的重复折叠；
界面显示由 `FoldPreviewText` 自己的列宽缓存负责，正文不变时同样不重排。正文变化后的第一次读取
按对拍表插值约 0.35–0.5 ms / 27 KB（64K 实测 0.14–0.35 ms、256K 实测 0.52–0.59 ms）。

口径：`scroll.latency` 是探针在 UI 线程同步改 `scroll.Offset` 后，到下一个
`DispatcherPriority.Render` 回调的耗时（`MainWindow.axaml.cs:10857-10865`），包含虚拟化面板的
实现、布局与 sticky 更新，不是 GPU 帧时间；所以它只能作同构建相对比较。
实测滚动延迟（隐藏桌面 WARP，488 行 / extent 44,902 / viewport 714）【实测，只可同构建前后比】：

- 整改前基线：102.5 / 107.4 ms（6.1 / 6.4 帧）。
- 整改后同构建 5 次（16:59 构建）：**56.4 / 63.1 / 72.7 / 91.6 / 93.8 ms**，中位 72.7、
  均值 75.5（3.4–5.6 帧）。
- 另两轮源码近似、构建略早的样本为 74.0 与 124.0 ms，说明 WARP 运行间波动不小。

中位下降约 30 %，方向与下标表的预期一致；但最坏值 93.8 ms 仍接近基线，样本只有 5 次，
**不能当作稳定验收值**，真机 GPU / ANGLE 下也未测（见 §5）。首次输入 `input.first.latency ms=27.1`
仍是整改前读数，本轮未复测。

**剩余成本已拆分**：`[V2.8b]` 同一次滚动里同步处理器 0.1–0.7 ms、布局 33–80 ms（AOT
15.6–38.4 ms）、提交回调与布局同刻、帧间隔峰值与布局同量级。也就是说 100 ms 级读数里
下标表与绑定处理器已不是大头，剩余几乎全在虚拟化面板测量与 Avalonia 布局；`GetVisualDescendants`
与 `TranslatePoint` 仍在这段窗口内，但没有单独计时。真机 GPU 下未测（§5）。

虚拟化面板本身（`Controls/TranscriptVirtualizingPanel.cs`，62 KB）实现是完整的
（`MeasureOverride:147-201` 校验 StartU、视口不连续时全回收、measure/realized 双缓冲）。
高度模型已改成「**先算再估**」：已测量行走实测高度，未测量行走 `EstimateHeight` 按
`EstimatedChars` 折算视觉行，`DefaultItemHeight=96 px` 只作兜底；缓存仍按对象引用键、
上限 4096、`Reset` 时裁剪（`:809`）。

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
- **但这条在最终形态里已经基本被 AOT 解决**：2026-11-27 的对比是 IL 的 trace 首帧 1,031–1,125 ms
  对 AOT 203–235 ms（`compare-il-aot-final3.md`）。本轮同场景复测（`--mock` + 20 条 mock 历史，
  各 5 次）：AOT 391 / 406 / 422 / 406 / 391 ms（中位 406），IL 1,297 / 1,328 / 1,500 / 1,359 /
  1,344 ms（中位 1,344），比值约 0.30。差距从「4 倍」缩到「同量级」。
  ⇒ K5 不必再单独做两段式改造；8 轮串行长回放的首帧仍未测，但启动阶段已不是大头。
  这也说明上面那条「骨架先挂」的改造优先级可以降到最后（AOT 之后收益变薄）。

### K6 背压阻塞与换页后的恢复

- 背压：见 §2 P6。软上限 8 MiB 高于硬上限 6 MiB 是刻意的「先背压、后溢出」；**每条更新**
  最多等 5 s（`BackpressureWait`；`PendingUpdateQueue.cs:229-241` 每次入队单独计时，不是整轮合计），
  等的是 UI 线程推进队列。本轮不改这个顺序。
- 换页恢复：`trace-idle.txt` 里 `memory.page reason=release` 把 ws 从 339 压到 20 MiB 之后，
  **下一次布局**的 `memory.page.recover first=layout ms=28313`——**28.3 秒**才走到第一次重新布局。
  也就是说「释放内存」换来了一个近半分钟的「窗口什么都画不出来」的窗口期。
  同一 trace 里 `pwsp=238->7 ws=339->20 faults=+7974`：7974 次缺页，全部要重新从磁盘取回。

这条是「用驻留换流畅」策略的反面证据，也是 dsh / ZCode 不需要面对的问题：
它们的页面回收由 OS 与 V8 / Blink 自己做，不存在「主动把工作集清到 7 MiB」这一步。
整改已落地（§4-13）：活动期驻留越过 900 MiB 高水位时受控换一次页；换页后按可用视口
35 % → 60 % → 85 % → 100 % 分四帧回填，不再让首帧一次吃下近八千次缺页。

### 3.7 三方卡顿对照

| 维度 | COAX | dsh 桌面版 | ZCode |
|---|---|---|---|
| UI 线程归属 | 排版 + 视图模型 + 会话投影 + 折叠 + 工具宿主 | main 只做窗口/菜单；业务在 Node host | main + host/scheduler 两个 utility 进程 |
| 手动 GC | 有：阻塞 compacting full GC + LOH 压缩（本轮加「回合中不做阻塞压缩」闸门） | **无**（源码零 `global.gc()`） | 无（Electron，无此能力） |
| 代码形态 | 最终 NativeAOT（已实测首帧 219 ms 中位）；开发 IL/JIT | V8 + Node 进程（JIT，无 AOT 选项） | Electron（JIT，无 AOT 选项） |
| 运行时 GC 压力 | `ConserveMemory=9` + `LOHThreshold=4 MiB`，实测 0.42 gen2/s（AOT 下同样生效） | V8 默认 | Chromium 默认 |
| 正文折叠成本 | 已整改：单遍扫描 + 只切首尾切片，8 M 字符 60 列 `82.78 → 0.01 ms`（单长行 `49.97 → 2.10 ms`），分配 `146,957 → 27 KB`；预览源上限 32K | 主机侧先裁：>8192 字符 → 首 4096 + 尾 1024，渲染层不见大正文 | 有 `compaction` 一等 part，逐层截断 |
| 历史到达方式 | 整段 `session/load` 重放 → 窗口裁剪 | 数据层分页：一页 ≤500 条消息、翻页追加 | `session/resume` 返回整段数组 |
| 视图层虚拟化 | 有（`TranscriptVirtualizingPanel`，未测量行按正文长度估上界，96 px 只作兜底） | chat 流无（数据层开窗）；表格/回合列表用 `react-virtual`，行高预先算进结构 | 未断言（混淆产物） |
| 内存回收手段 | 压缩 + `SetProcessWorkingSetSize` 清工作集 | V8 GC + 进程可重启 | OS 页面回收 + 进程可重启 |
| 进程隔离粒度 | 2（UI + AcpHost），工具宿主仍在 UI | 6（main/host/renderer×2/GPU/utility） | main + host + scheduler + app-server |

（dsh 进程数为本机一次采样 `dsh-processes.csv`；ZCode 进程形态为读码，本机无可运行实例，
`D:\Program Files\ZCode` 为空目录、PATH 无 `zcode`。）

## 4 建议（设计层，按收益/风险排序）

**排序基准是 AOT 最终产物**，不是 IL 开发构建。凡是 AOT 已经替我们解决的（JIT、启动、包体）
不进这张表；凡是 AOT 无法解决的（GC 停顿、K1 / K4 / K6）排在前面。状态列的「本轮」指
2026-12-08 这轮复核；未做项在 §5 有对应的未验证说明。

1. **折叠改成「只扫到头尾够用就停」，并收口两处 UI 热点**。状态：**本轮已完成**。
   `VisualLineWalker` 不再物化全部视觉行。单文本成本随正文形状变化：8 M 字符 60 列行
   0.01 ms（旧 82.78 ms，约 8000×），8 M 字符单长行 2.10 ms（旧 49.97 ms，约 24×），
   分配 26–28 KB（旧 42–146,957 KB）；进程级复跑 13.6–21.6 ms 的差异来自首次 JIT / 启动状态，
   验收看比值与成本表。逐字符对拍一致。`SetFullOutput` 不再在 UI 线程预折（`Rows.cs:1212-1226`）；预览控件在量列宽
   前先判缓存（`FoldPreviewText.cs:73-100`）。「只扫到头尾够用就停」分两档落地：
   `read` / `list` 不计数，扫到「首尾预算 + 1 行」即停，成本与正文长度无关；
   `execute` / 默认工具需要精确条数，正文 ≤256 K 字符（`MaxExactCountChars`）时扫全文，
   超过上限改扫首尾片段并写裸 `…`，成本同样封顶。产品路径里预览源 ≤32 K、diff 正文 ≤200 K，
   都保留精确条数，显示不变。代码落点：`HasPreviewMarker` 只查前缀
   `PreviewSliceChars + 16`（`FoldPreviewContract.cs:77-81`）；`HeadVisual` 最多物化
   `lines + 1` 行（`:147-158`）；`HeadTailVisual` 在 `withCount=false` 时用
   `scanCap = first + last + 1` 即停（`:162-179`）。round-02 引用的 `:50` / `:151-166`
   「仍扫全文」是 18:20 前版本的读数，当前源码已按上述三处收口。
   省略标记分支另有单测 `PreviewMarkerProducesBareEllipsisForEveryKind`：给
   `read` / `execute` / `list` / `other` 四个桶都注入 `ToolOutputStore.PreviewMarker`，
   断言输出含裸 `…`、不含 `" lines"`；read 桶断言第 6 行是 `…`、第 7 行是 `line-12`。
   `dotnet test --filter FoldPreviewContractTests` 本轮为 **Passed 11 / Failed 0**。
2. **`PreviewText` 的 diff 分支加缓存**（`Rows.cs:1250-1253`）。状态：**本轮已完成，作用域仅限
   chevron 通知路径**。按 `DiffSection.Body` 的 string 引用失效；界面正文由 `FoldPreviewText`
   自己的 (宽度, 正文, 类型) 缓存负责。复审指出「该属性没有直接绑定读方」属实：缓存收益是
   每次属性变更通知少折一次，不能替代控件的缓存，也不能单独当作 K1 的整改。
3. **把 `RelieveHeapPressure` 的注释与实现对齐**（`MemoryGuard.cs:437-444` +
   `SessionController.cs:571-573`）。状态：**本轮已完成**。方法本身是刻意的空锚点，不改语义；
   调用点注释改成「后台 worker 按分配率决定，这里保留调用点」，不再暗示当片回收。
4. **`ConserveMemory` 做 A/B 再定（`LOHThreshold` 保持 4 MiB）**。状态：**本轮做了单对 A/B，
   保留 `ConserveMemory=9`**。同构建、同 100 s mock 回合场景、只把 `System.GC.ConserveMemory`
   从 9 改为 0：回合窗口内 `GC.GetTotalPauseDuration()` 增量 **676 → 543 ms（约 −20 %）**，
   回合内 `private` 均值 **378 → 415 MiB**（最低 352 → 351 MiB）。按「内存优先」保留 9。
   `LOHThreshold` 没做「回默认」A/B：`2026-12-03` 实测显示 85 KB 默认门槛会让回放缓冲落进
   LOH，收尾多提交 25–30 MB（见 `Coax.Desktop.csproj:24-29`），与内存目标相反。
   局限：两次运行相隔数分钟、系统可用内存不同（28.3 GB vs 14–19 GB），各只有 1 个样本，
   结论只作方向；AOT 上的同一对 A/B 仍未做，本轮只复测了 AOT 的 `gcms` 量级（1.9 % 墙钟）。
5. **压缩前加「无进行中回合」这道闸**。状态：**本轮已完成，并有 trace 证据**。
   `ServicePending`（`:677-727`）与 `MaybeCompactWhenIdle`（`:829-866`）在阻塞压缩前检查
   `MemoryGuard.Busy`；待办保留到回合结束后补做，私有提交 ≥1024 MB 时兜底打断。
   非压缩 gen2 + 终结器等待不受影响。两轮 100 s mock 回合的 compact 均落在 `busy=0` 之后
   （§3 K2）。
6. **重新评估积压队列的软 / 硬上限顺序**。状态：**保留现状，待数据**。当前是刻意的
   「先背压、后溢出」（硬 6 MiB → 每条更新最多等 5 s；软 8 MiB → 溢出）。它避免常态落盘，
   代价是 UI 长期不排空时 ACP 读线程被挂住。要改需要同构建 A/B「常态落盘」与「偶发 5 s 背压」，
   并把长等做成可观测告警；本轮没有证据支持改序。
7. **`UpdateStickyPrompt` 去掉 `rows.IndexOf`**。状态：**本轮已完成，效果只算方向**。
   `MainWindow.axaml.cs:7372-7387` 每次滚动建一次 `_stickyRowIndex`，presenter 循环 O(1) 查找。
   同构建 5 次滚动延迟 56.4 / 63.1 / 72.7 / 91.6 / 93.8 ms（中位 72.7），基线 102.5 / 107.4；
   AOT 同探针 5 次布局为 38.4 / 17.8 / 32.5 / 15.6 / 25.8 ms（`post-fix-2/66-visual.probe.txt`）。
   最坏值仍接近基线，WARP 波动大，不能当稳定验收值（§5）。
8. **高度模型改成「先算再估」**（借 dsh 的做法）。状态：**本轮已完成，滚动延迟已拆分**。
   `TranscriptVirtualizingPanel.HeightOf` 先取实测高度，未测量行走 `EstimateHeight`：
   工具 / 用户行按 `EstimatedChars` 折算视觉行（约 60 字符宽、13 px 正文行高 20 px、行内边距合计
   40 px），96 px 降级成兜底值；长正文行在实现瞬间不再把滚动条突然撑开。
   滚动延迟拆分（隐藏桌面 WARP，5 个样本，`66-visual.probe.txt` 的 `[V2.8b]`）：
   同步处理器 **0.1–0.7 ms**、布局 **33–80 ms**、提交回调比布局晚 **0.1–0.3 ms**、帧间隔峰值
   与布局同量级。AOT 同探针（`post-fix-2/66-visual.probe.txt`）：同步 **≤0.1 ms**、
   布局 **15.6–38.4 ms**、提交 **15.6–38.5 ms**，布局成本约为 IL 的一半。也就是说剩余的
   几十毫秒**几乎全在布局（虚拟化面板测量）**，sticky 下标表与绑定处理器已不是大头；
   渲染提交只占亚毫秒。局限：WARP 下布局成本波动大，真机 GPU 未测。
9. **修两处静默回退**（见 §2 P1）。状态：**本轮已完成**。`-Dev` 编的是 `Coax.slnx`，
   会连带编 `Coax.AcpHost`；只有 `-Dev -Fast` 只编 Desktop，依赖宿主 bin 里已有产物。
   `publish.ps1` 的宿主合并由独立开关 `-SkipAcpHost` 控制，`-SkipMockAgent` 不再顺带跳过宿主；
   跳过时同时写控制台 `WARNING` 与包内 `ACPHOST-MERGE-SKIPPED.txt`。
   开发路径上 `GrokSession.cs:527,531` 只写 trace 的两条回退，由
   `SessionController.cs:173-174` 转成 `ISessionControllerHost.OnHostTransportFallback`，
   `MainWindowViewModel.cs:8210` 同时写 agent 日志、`agent.host.fallback` trace 并弹 toast。
   `-SkipAcpHost` 已实跑验证（控制台 WARNING + 包内 `ACPHOST-MERGE-SKIPPED.txt`）；
   回退 toast 已用真实构造失败触发：`COAX_ACP_HOST=C:\Windows\System32\cmd.exe` 启动后
   16.0 s 同时出现 `agent.started` 与
   `agent.host.fallback reason='ACP 宿主不可用，agent 已回退到同进程 stdio（功能可用，隔离性降低）'`
   （同一毫秒），`ToastHost` 布局树里两条 toast 同时在列（`Border.toastItem` 45 px + 31 px）。
   原始 trace 与布局树见 `post-fix-2/host-fallback.tsv` / `host-fallback.tree.txt`，
   截图 `post-fix-2/66-host-fallback-toast.png`。
   round-02 复核又暴露一处同类静默语义：真实 grok 默认走共享 leader 通道（同样是进程外），
   但 `HostTransportActive` 只认宿主管道，于是正常会话会被误报成「回退同进程 stdio」。
   已改为 `AgentIsolated = HostTransportActive || LeaderAttached`（`GrokSession.cs:550-554`），
   控制器用该判定决定是否告警，并输出 `agent.transport isolated/host/leader` 运行期标记
   （`SessionController.cs:171-179`）。19:50 两轮真实 agent 已分别验证 leader 与宿主两条通道。
10. **把 MCP 工具宿主移出 UI 进程**（P1 的另一半）。状态：**本轮已完成 HTTP 监听与请求调度的搬迁**。
    `HttpListener`、每请求 `Task.Run`、SSE 编解码、鉴权全部移到 `Coax.AcpHost/McpRelay.cs`；
    桌面进程只保留 `Services/McpBridge.cs` 的命名管道服务与 JSON-RPC 分发。宿主由
    `AcpHostTransport.StartMcpRelay` 拉起，清单里新增 `listenerPid` / `pipe`，端口归属可复核。
    `McpRelay.RunAsync` 的 `HttpListener` 在 `Coax.AcpHost/McpRelay.cs:20-25`；桌面进程里
    `McpHost.cs` 已删除。剩下唯一的 `HttpListener` 是 `Services/HostToolBridge.cs:46,132`
    的 ChatACP host-bridge（`POST /call`，终端 / 目录 / 检索，契约来自 `host-bridge.json`），
    与 MCP HTTP 监听不是同一条链路。
    边界说清楚：工具实现（`McpToolSurface`）仍在桌面进程里执行，因为 `WorkerPool` /
    `WorkflowRunner` / 终端读取都依赖桌面侧状态；它们已经在管道线程池上运行，不再占用 UI 线程。
    把执行体整体搬出桌面进程需要先拆这些服务的状态同步，收益上界仍是 §7.3 的未量化项。
11. **双轨定稿：IL 管开发，AOT 管发布**（§7.5）。本地命令不变（`build.ps1` / `run.ps1`），
    发布固定走 `desktop/build-aot.ps1` 或 `publish-aot.ps1`；**不引入 R2R 中间态**。
    状态：**本轮已完成书面约束与脚本收口**。`publish.ps1` 只保留
    `-p:PublishReadyToRun=false` 的显式关闭，没有任何 `-R2R` 开关；脚本头注明固定 IL 形态。
    复核用 `Select-String` 复查：全文只有 `:13` / `:56` 两处「无 R2R 中间态」注释与
    `:64` / `:164` 两处 `PublishReadyToRun=false`，没有 `[switch]$R2R` 参数。
12. **加一道 CI AOT 闸门**。`build-aot.ps1` + `Coax.Spike` 全场景，每次合并跑一次。
    理由不是「验证 AOT 能不能编译」（能），而是「验证今天这行代码没引入 AOT 专有失败」——
    IL 构建里 `EnableAotAnalyzer` / `EnableTrimAnalyzer` 是关的，
    `JsonSerializerIsReflectionEnabledByDefault` 还是 `true`，本地 build 全绿说明不了任何事。
    状态：**本轮已完成**。新增 `.github/workflows/aot-gate.yml`：AOT 发布（含 trim / 体积闸门）→
    22 个离线 Spike 场景 → server 单测；`publish.ps1` 无 `-R2R` 残留（§4-11）。
13. **换页高水位与恢复期渐进回填**（K6）。状态：**本轮已完成**。`MemoryGuard.MaybePage`
    在 `Busy` 活动期默认不换页，但 `PrivateMb ≥ BusyPageHighWaterMb(900)` 且距上次换页超过
    `PageMinInterval` 时受控换一次（`TrimWorkingSet("busy-highwater")`）；`PageRecoverAtTicks`
    暴露最近换页时刻，`TranscriptVirtualizingPanel` 把可用视口按 35 % → 60 % → 85 % → 100 %
    分帧放大，缺页摊到多帧。高水位分支已用受控阈值实跑：`COAX_MEM_BUSY_PAGE_MB=300` 的 mock 回合里
    `memory.page reason=busy-highwater` 在 busy=1 期间触发（3.0 s，ws 381→27，faults +10309），
    31 ms 后出现 `memory.page.recover first=layout ms=31`，随后每 ≥20 s 再换一次
    （23.0 / 43.2 / 63.4 s）；原始行见 `post-fix-2/busy-gate-forced.tsv`。两个阈值旋钮
    （`COAX_MEM_BUSY_PAGE_MB` / `COAX_MEM_BUSY_COMPACT_MB`）只作取证覆盖，默认仍是 900 / 1024 MB。
    局限：mock 回合私有峰值只有 402 / 432 MiB，**默认阈值**未被真实数据触发；生产阈值的效果
    仍只能由「同一代码路径 + 受控阈值」外推。
14. **AOT 产物同场景复测启动 / 回放 / GC**（K5）。状态：**本轮已完成 AOT 复测，并用当前源码重建后跑完全部离线场景**。
    `artifacts/win-x64-aot` 由 `publish-aot.ps1` 先后于 18:33、19:37、19:56 产出
    （19:56 产物 Desktop 43,026,432 B，整包 73.1 MiB / 15 files，SIZE 闸门退出码 0）；
    同场景数据：
    启动 first.frame AOT 391–422 ms（中位 406）对 IL 1297–1500 ms（中位 1344）；
    回放 `session.load` 10.88 s（IL 上一轮 13.1 s）；100 s mock 回合 `gcms` 增量 1903.7 ms（1.9 %
    墙钟），回合内无 compacting collect。
    19:57 的 AOT `Coax.Spike` 全量复跑 **22 / 22 场景 exit=0**（`fold` / `archive` / `pressure` /
    `vm` / `palette` / `journal` / `r1` / `r2` / `r3` / `ctx` / `culture` / 8 个 `terminal-*` /
    `termtitle` / `agent-terminal` / `worker-baseline`），其中 `pressure` 与 `vm` 曾在 18:34
    旧产物上因断言落后于实现而 FAIL，19:37 与 19:56 重建后转 PASS（`R6-PRESSURE-SPILL-CLEAN`、
    `VM-TAIL-FINAL` 原始行见证据文件）。
    明细与原始 trace：`docs/evidence/2026-12-08-jank/post-fix-2/aot-summary.txt` 与
    `aot-spike-scenarios.txt`；产物 15 个文件 / 73.05 MiB 的逐项尺寸见同目录
    `aot-artifacts.txt`（round-02 的 17:56 空目录读数早于 18:33 的发布完成）。

## 5 未验证

- `x.ai/session/compact` 在真实 grok 上是否被接受（round-2 遗留）。
- 发布形态的**实际产物**：本轮已跑一次 `publish.ps1 -SkipAcpHost`（输出到 `%TEMP%`），
  验证控制台 `WARNING`、包内 `ACPHOST-MERGE-SKIPPED.txt` 与「无 AcpHost.exe」；
  正常合并路径（不带 `-SkipAcpHost`）本轮没有跑，该路径缺失宿主会直接报错退出。
  证据 `post-fix-2/publish-skiphost.txt`。
- 真实 agent（非 mock）的**短回合与两条进程外通道都已实测**：早先两轮（19:15、19:17）
  在 6.75 s / 4.86 s 内返回 `assistant.finalize len=2`，但同时出现了 `agent.host.fallback`——
  那是 `HostTransportActive` 只认宿主管道、把共享 leader 误判成「回退同进程 stdio」造成的假告警。
  19:41 构建把判定改为 `AgentIsolated = HostTransportActive || LeaderAttached`，并加
  `agent.transport` 运行期标记。19:50 两轮真实 agent 验证：
  默认通道 `isolated=1 host=0 leader=1`，`--no-leader` 通道 `isolated=1 host=1 leader=0`；
  两轮都无 `agent.host.fallback`、无回退 toast，`assistant.finalize len=46 / 84`，
  `memory.turn rows=3 / 2`。原始行见 `post-fix-2/live-agent-transport.txt`，
  `--no-leader` 主窗口截图 `post-fix-2/66-real-agent-host.png`。
  长会话驻留曲线仍是空白，本文其余回合数据来自 mock。
- 默认渲染模式（真机 GPU / ANGLE）下的 `input.first.latency` / `scroll.latency`；
  本文数值只来自隐藏桌面 WARP。
- **滚动延迟的样本量不足**：同构建 5 次（56.4–93.8 ms，中位 72.7），AOT 同探针 5 次布局
  15.6–38.4 ms，但两者都来自隐藏桌面 WARP。真机 GPU / ANGLE 下未测；`input.first.latency`
  本轮未复测。不能把「中位 −30 %」当作稳定验收值。
- **回合中压缩闸门只验证了当前活动会话**：IL / AOT 各一轮 100 s mock 回合的 compact 都在
  `busy=0` 之后（19:21 的 IL 全量 trace 已归档为 `post-fix-2/turn-clean.tsv`：busy 19:21:14.222
  → 19:22:20.854，request 19:22:21.787，release 19:22:23.033，compact 19:22:23.815 pause=184）。
  后台会话流式期间 `Busy=false`，仍可能触发阻塞压缩；这条没有实测。
  `BusyCompactPrivateMb=1024` 兜底在默认阈值下未触发（mock 峰值 476 MiB），
  已用 `COAX_MEM_BUSY_COMPACT_MB=100` 受控触发同一路径：busy=1 的 12.0 s 处
  `memory.gc.compact pause=138`，前后 tick 均为 busy=1（`post-fix-2/busy-gate-forced.tsv`）。
  这只证明兜底分支可达，不证明 1024 MB 在真实长回合里的打断时机是否合适。
- 8 轮窗口里 `private` 从 312→861 MiB 的增长由哪个容器贡献——本轮没有取堆样本
  （`gcdump` 只在 round-1 的 idle/turn1 场景取过）。
- ZCode 的渲染层实现（进程形态与 `session/resume` 返回整段数组是读码确认的，
  但 renderer 是混淆打包，DOM / 虚拟化策略本轮没有结论）。
- **热日志恢复路径未量测**：`SessionRuntime.RestoreJournalAsync`（`:103-125`）与
  `SessionJournal.RebuildIndexLocked` 的开销没有实测读数。此前那次 `--load-session` 运行
  实际创建了一份**新的空日志**，没有回填到工作区里已有的那份 3,993,256 B 旧日志，
  所以「重启后的历史回填」这条路径的耗时与卡顿仍是空白。
- `ConserveMemory` 的 A/B 只做了 9 → 0 一对，各 1 个 100 s mock 样本，且两次运行的系统可用
  内存不同（28.3 GB vs 14–19 GB）；`LOHThreshold` 没有做回默认 A/B（理由见 §4-4）。
  AOT 上的 `ConserveMemory` 9 → 0 A/B 仍未做；AOT 的 GC 量级已复测：100 s 回合 `gcms`
  增量 1.9 % 墙钟（`post-fix-2/aot-summary.txt`），与 IL 的 6.37 % 不同场景，不作直接相减。
- **K1 的折叠成本已在 AOT 复跑**：`Coax.Spike fold`（AOT）8 M 字符 60 列行 0.01 ms / 27 KB、
  单长行 1.67 ms / 27 KB，旧路径 123.29 ms / 146,957 KB；`PreviewMarker` 裸省略号断言 PASS。
  AOT 工具行预览的真实渲染截图与探针读数见 `post-fix-2/66-tool-row.png` / `66-visual.probe.txt`。
  截图 OCR 文本含 `read probe 80000 lines`（`line 000000` … `Line 079999`）与
  `execute probe 400e0 Lines`（`Line 000000` … `Line 039999`），同一会话的 `00-main.tree.txt`
  有 `TextBlock.toolKind` 节点——工具行确实在真实宿主里渲染，round-02 只按四张气泡截图判断
  「没有工具行」是因为漏看了这张 `66-tool-row.png`。
- **「查看全文」异步接线已验证编译与归档链路**：`ShowToolOutputAsync` → `ToolRow.ReadFullOutputAsync`
  已接通；`SessionArchive.AppendAsync` / `ApplyBatch`（含归还页）的同步阻塞已消除，
  `Coax.Spike archive` 复跑 PASS（含慢盘回压、归还顺序、读失败不消费）。真实宿主里点击
  8 M 字符文件的打开耗时仍未单独计时。
- **`publish.ps1` 的宿主告警已实际跑过一次**：`-SkipAcpHost` 同时输出控制台 `WARNING` 与
  包内 `ACPHOST-MERGE-SKIPPED.txt`（见 §6）。
- **宿主回退 toast 已实际触发并归档**：把 `COAX_ACP_HOST` 指向
  `C:\Windows\System32\cmd.exe`，启动后 16.0 s 同时出现 `agent.started` 与
  `agent.host.fallback reason='ACP 宿主不可用，agent 已回退到同进程 stdio（功能可用，隔离性降低）'`，
  ToastHost 布局树里两条 toast 同时在列（`Border.toastItem` 45 px + 31 px）。
  原始 trace `/` 布局树 `/` 截图见 `post-fix-2/host-fallback.tsv` / `host-fallback.tree.txt` /
  `66-host-fallback-toast.png`。早先两次实验没有进入 agent 启动阶段，是实验构造问题，已不再相关。

AOT 相关（本轮已复测启动 / 回放 / 单回合 GC，未覆盖的按重要性排序）：

- **`compare-il-aot-final3.md` 是 2026-11-27 的历史采样**；本轮 18:33 已重建当前产物并复测启动 /
  回放 / 回合 GC（`post-fix-2/aot-summary.txt`），旧表只作量级方向。
  包体 / WorkingSet / Private 三项本轮没有重新对比。
- **AOT 产物上没有 170 s 级别的 GC 曲线**。本轮补了一轮 100 s mock 回合（66 s busy，
  `gcms` 增量 1.9 % 墙钟，两次 compact 都在 busy 之外，pause 60 / 88 ms），
  但它与 §0 的 8 轮串行 170 s 窗口不是同一场景，两组数字不能相减。
- **AOT 下 `memory.gc.compact` 的单次停顿时长**已量到 60 / 88 ms（IL 实测 550 ms），
  样本只有两次，且都在回合外。
- **`dotnet-counters` / EventPipe 对 NativeAOT 的支持**：本轮没有在 AOT 产物上跑过
  `dotnet-counters`，所以 §7.5 才建议改用产品内 `gcms=` 口径。
- **工具宿主的分配量占比**：§7.3 判断「拆进程收益上界未知」正是因为缺这个数据；
  `dotnet-counters` 只有进程级计数器，要拿到它得给 `McpToolSurface` 单独加分配计数或临时拆进程量。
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
| `fold-bench.txt` | 整改前 `FoldPreviewContract.For` 离线基准（12 组数据 + 复现源码） |

本轮整改后的证据（`docs/evidence/2026-12-08-jank/post-fix/`；probe 与回合 trace 来自 16:59 构建，
GC A/B 来自 17:05 的对照构建）：

| 文件 | 内容 |
|---|---|
| `00-main.png` / `00-main.tree.txt` / `00-main.style.txt` | 启动后主窗口截图、布局树与样式旁证（隐藏桌面，1440×900） |
| `66-long-history.png` / `66-scroll-unread.png` / `66-worker-transcript.png` | 长历史、滚动三态与未读浮标截图 |
| `66-visual.probe.txt` | V2.5 / V2.8 / V4.1 / G4 探针读数（400/800/488 行、滚动三态） |
| `scroll-latency-samples.txt` | 5 次同构建 `scroll.latency` 与整改前基线、口径与局限 |
| `probe-trace-excerpt.txt` / `trace-excerpt.txt` | 单次 probe 的换页、GC、滚动延迟原始行 |
| `turn-gc-excerpt.txt` / `turn-busy-summary.txt` | 100 s mock 回合：`busy` 区间、回合内无 compact、收尾 compact 的 pause 与收益（回合内 maint 由「四次」更正为三次） |

本轮 AOT 最终形态证据（`docs/evidence/2026-12-08-jank/post-fix-2/`，18:33 与 19:56 两次 AOT 产物）。
`.gitignore` 的 `docs/evidence/*` 之后已有 `!docs/evidence/2026-12-08-jank/` 放行本目录，
`git check-ignore` 对 `post-fix/` 与 `post-fix-2/` 内的文件返回 1（未忽略）。

| 文件 | 内容 |
|---|---|
| `aot-summary.txt` | AOT 启动 / 回放 / 100 s 回合 / 折叠 / 归档 汇总与口径 |
| `aot-artifacts.txt` | AOT 产物 15 个文件 / 73.05 MiB 的逐项尺寸（`artifacts/` 被忽略，这里保留可复核清单） |
| `aot-spike-scenarios.txt` | 19:57 最终产物上的 22 场景全量结果：22/22 exit=0；`pressure` / `vm` 的断言原始行；18:34 / 19:38 的历史对照 |
| `live-agent-transport.txt` | 19:50 真实 grok agent 两条通道：`isolated=1 host=0 leader=1` 与 `isolated=1 host=1 leader=0`，均无 fallback |
| `66-real-agent-host.png` | `--no-leader` 真实 agent 走独立 `Coax.AcpHost` 进程的主窗口截图（无回退 toast） |
| `busy-gate-forced.tsv` | 受控阈值回合：busy=1 期间 `busy-highwater` 换页（ws 381→27，faults +10309，31 ms 后 recover）与 1024 MB 压缩兜底路径（12.0 s，pause=138） |
| `host-fallback.tsv` / `host-fallback.tree.txt` / `66-host-fallback-toast.png` | `COAX_ACP_HOST` 构造失败后的 `agent.host.fallback` trace、ToastHost 两条 toast 的布局树与截图 |
| `turn-paging-excerpt.txt` | 回合内 `memory.page.request` 与回合后 `release` / `compact` 的原始行（AOT 全量 trace）与 IL 摘要；补上 round-02 指出的归档缺口 |
| `turn-clean.tsv` | 19:21 默认阈值 mock 回合的完整 trace（33 KB）：busy 区间、回合内 maint、收尾 `release` / `compact` 原始行 |
| `live-agent-turn.txt` | 两轮真实 grok agent 的 `first.frame` / `agent.started` / `finalize` 原始行与当时误报的回退说明（判定已在 `live-agent-transport.txt` 更正） |
| `publish-skiphost.txt` | `publish.ps1 -SkipAcpHost` 实跑：控制台 WARNING + 包内 `ACPHOST-MERGE-SKIPPED.txt` |
| `66-tool-row.png` / `66-visual.probe.txt` | **工具行真实渲染路径**：read 8 万行显示「首 5 + 裸 `…` + 尾 3」（`previewLines=9 ellipsis=True counted=False previewChars=190`），execute 4 万行同样裸省略号且无条数 |
| `66-long-history.png` / `66-scroll-unread.png` / `66-worker-transcript.png` / `00-main.png` | AOT 隐藏桌面主窗口、长历史、滚动三态与 worker 转录截图 |
| `start-aot-clean-1..5.tsv` / `start-il-clean-1..5.tsv` | 同场景启动 first.frame：AOT 391/406/422/406/391 ms，IL 1297/1328/1500/1359/1344 ms |
| `start-aot-replay2.tsv` | AOT `--load-session` 回放：`session.load` 10.88 s、`replay.finish.build.end` 7.7 ms |
| `start-aot-turn2.tsv` | AOT 100 s 回合全量 trace：92 个 tick、`gcms` +1903.7 ms（1.9 % 墙钟）、两次 compact 都在 busy 之外 |
| `publish-skiphost.txt` | `publish.ps1 -SkipAcpHost` 实跑输出与包内容：WARNING、`ACPHOST-MERGE-SKIPPED.txt`、无 AcpHost.exe |

本轮新增的验证入口（源码内，可复跑）：

| 入口 | 内容 |
|---|---|
| `desktop/Coax.Spike/FoldScenario.cs`（`Coax.Spike fold`） | 与整改前实现逐字符对拍（固定边界 + 400 组随机输入）并输出成本对照；RESULT: PASS |
| `pwsh -File build.ps1 -Dev -Fast` | 0 warning / 0 error（16:59 与 17:21 两次构建） |
| `dotnet test server\ChatACP.WorkerServer.Tests -c Release` | 本轮末次 **627 / 628 通过**（19:5x，Duration 19 s）；唯一失败是 `CasConflict_ExternalWriter_RetriesAndLands`（并发写冲突计时断言，隔离复跑 1 通过 / 2 失败），与本文改动无交集；`FoldPreviewContractTests` 过滤运行为 11 / 11 |
| `run.ps1 -Dev -Shot ...` + `COAX_PROBE_VISUAL=1` | 隐藏桌面 visual probe：长历史 400/800/488 行、滚动三态、未读浮标正常；**产出 `scroll.latency`（V2.8）**，本轮 5 次样本见 `post-fix/scroll-latency-samples.txt` |
| `pwsh -File run.ps1 -Dev -AutoRun "..." -ExitAfter 100 -Shot ... -ShotExit -Quiet -Wait -NoBuild` | 100 s mock 回合：`Busy` 区间、回合内 GC 事件、收尾 compact；两轮均用于 K2 验收 |
| `ConserveMemory` A/B（临时改 csproj 后还原） | 9 → 0：回合窗口暂停 676 → 543 ms、回合内私有均值 378 → 415 MiB；结论与局限见 §4-4，原始摘录 `post-fix/gc-ab.txt` |

AOT 轨道的既有证据（本轮复用，并已用当前产物重测启动 / 回放 / 回合）：

| 文件 | 内容 |
|---|---|
| `artifacts/bench/compare-il-aot-final3.md` | 同机同源码 IL / AOT 四维对比原始样本：包体、启动 5 次、trace 首帧、内存 5 次、`r1` 效率 3 次 |
| `docs/design/done/2026-11-24-nativeaot-migration-and-comparison.md` | AOT 迁移与验收记录：0 error / 0 IL2026 / 0 IL3050、384/384 单测、32 个 Spike 场景双形态通过、两处 AOT 与 IL 行为差异的具体案例 |
| `docs/design/done/2026-11-24-nativeaot-compat-audit.md` | AOT 兼容性静态审计（P0=4 / P1=12 / P2=9；XAML 编译绑定已具备条件） |
| `desktop/build-aot.ps1` / `publish-aot.ps1` / `run-aot.ps1` | AOT 构建、发布、运行三条脚本（与 IL 的 `build.ps1` / `publish.ps1` / `run.ps1` 平行） |
| AOT 产物目录（本轮已重建） | 19:56 产物：Desktop 43,026,432 B、AcpHost 4,640,768 B、MockAgent 5,320,704 B、Spike 44,045,824 B；整包 73.1 MiB / 15 files / trim=full |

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

关键事实：**异步 API 早就写好了，只是 UI 路径没接**。本轮接通了第一条。

| 位置 | 现状 | 异步版本 |
|---|---|---|
| 「查看全文 / 复制全文」 | **已接通**：`ShowToolOutputAsync`（`MainWindowViewModel.cs:4949-4960`）→ `ToolRow.ReadFullOutputAsync`（`Rows.cs:1232-1233`）→ `ToolOutputStore.ReadAsync`（`:221-241`）。读盘在后台，回 UI 线程再开浮层 | 已用 |
| 归档一行 | **已接线**：`SessionArchive.AppendAsync`（`:87-107`）在后台批任务里 `await` 回压，不再 `wait.GetAwaiter().GetResult()`；`AdoptOutput` 的 `File.Move`（`:156-171`）也在批任务线程 | 已用 |
| 裁剪一批 | **已接线**：`TrimToCore`（`SessionRuntime.cs:400-453`）把整轮裁剪收进 `ArchiveBatchItem` 一次 `ApplyBatch`（`SessionArchive.cs:123-141`）→ `ApplyBatchCoreAsync`（`:143-149`）；`ReturnArchived`（`SessionRuntime.cs:326-340`）同样走批任务，UI 线程不碰 `File.Move` | 已用 |
| 退出 | `SessionJournal.Dispose`（`:173`）阻塞等写链收尾 | 可接受（退出路径） |

round-02 引用的 `SessionArchive.cs:105`（`wait.GetAwaiter().GetResult()`）与 `:118 AdoptOutput`
是整改前版本；当前源码里 `GetAwaiter().GetResult()` 已零命中，`AppendAsync` / `ApplyBatchCoreAsync`
是唯一写入入口。`Coax.Spike archive`（AOT）PASS：32 段 3903 行读回无重复 / 顺序正确、
restore 往返 first/second 各 100、慢盘 1464 行无丢失、100000 字符落盘与恢复通过。

「查看全文」这一条最典型：它不是架构问题，是**一行代码选错了重载**。8 M 字符的文件同步读
在本地盘上是几十毫秒到几百毫秒量级（未单独实测，标未验证），而它是**用户点一下就必须等**的
交互。本轮把命令改成 `AsyncRelayCommand`（`ShowToolOutputCommand` 保持同名，XAML 无需改），
读盘回到 UI 线程后才打开浮层；打开耗时没有在真实宿主里量过（§5）。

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
2. **GC 旋钮 A/B，且必须在 AOT 产物上复核**（§4 建议 4 的 AOT 部分；IL 上的单对 A/B
   本轮已做）。IL 上 `ConserveMemory` 9 → 0：回合窗口暂停约 −20 %、回合内私有均值 +37 MiB，
   按内存优先保留 9。AOT 不读
   `runtimeconfig.json`，但这些旋钮走 `RuntimeHostConfigurationOption`，会被编译进镜像
   （本轮 18:33 的 AOT exe `findstr` 命中 `System.GC.ConserveMemory` / `LOHThreshold` /
   `RetainVM` / `Concurrent` 四个名字）。
   IL 上的停顿结论只能作方向；AOT 上的单回合 `gcms` 已复测为 1.9 % 墙钟，同一对 A/B 仍未做。
3. **代码级四条**（§4 建议 1 / 2 / 3 / 7）。AOT 对它们零帮助——这是本文最该强调的一点。
4. 只有 1–3 做完、AOT 上 GC 仍 > 3 % 时，才考虑拆进程；而且**只拆 MCP 工具宿主**
   （`Coax.AcpHost/McpRelay.cs` 的 `HttpListener` + 终端 VT）——
   它对 UI 只回传 JSON，**接口天然就是进程边界**，不需要新增状态同步协议。
   绝不拆「行 / 渲染 / 视图模型」：那条边界上每次交互都要回传整段会话状态，
   IPC 序列化成本会超过它省下的那点 GC。

### 7.4 结论

| 判断 | 内容 |
|---|---|
| **异步：有必要** | `ReadAsync` 已接通「查看全文」；归档追加 / 批量裁剪 / 归还页三处都已进后台批任务，UI 线程不再同步等 `File.Move` 或写链回压 |
| **异步：不该扩大化** | 折叠 / sticky / 滚动必须当期完成，异步化只会更差；这几条要靠降复杂度 |
| **AOT：是最终形态，且已建成** | 本轮 18:33 重跑产物；同场景首帧 AOT 406 ms 中位对 IL 1344 ms（0.30×），回放 10.88 s，100 s 回合 `gcms` 1.9 % 墙钟 |
| **AOT：不是内存方案** | Private 只降 2.7 %（363.07 → 353.40 MiB，2026-11-27 采样）；AOT 单回合 `gcms` 1.9 % 属不同场景，不作直接相减 |
| **AOT：不要中间态** | 不引入 R2R；双轨只有 IL（开发）与 AOT（发布）两条，CI 闸门已落地 |
| **解耦进程：现在没必要** | JIT 动机已被 AOT 消灭；GC 动机的收益上界未量化（无子系统分配拆分）；每多一进程多一份运行时基线 |
| **解耦进程：MCP 监听已拆** | HTTP 监听与每请求调度在 `Coax.AcpHost`；工具执行体仍在桌面进程（依赖 `WorkerPool` / 终端状态），收益上界未量化 |
| **最该先做的（本轮已做）** | §4 建议 1（折叠降复杂度：8 M 字符 60 列行 0.01 ms、单长行 2.10 ms，旧 82.78 / 49.97 ms，分配 146,957 → 28 KB；预览源夹紧 32K；两处 UI 热点收口）、2（diff 缓存，仅 chevron 路径）、7（`IndexOf`→字典，滚动中位 102.5→72.7 ms，样本少）、3（注释对齐）、5（回合中不做阻塞压缩，IL / AOT 各一轮 trace）、8（先算再估 + 延迟拆分）、9（两处告警）、11/12（CI 闸门）、13（高水位换页 + 渐进回填）、14（AOT 启动 / 回放 / GC 复测）——**AOT 完全不改善 1/2/3/7/8/13** |
| **下一步（需数据）** | 建议 6（积压顺序 A/B）、工具执行体整体出进程的收益上界；真机 GPU 下的滚动延迟与布局成本 |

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

## 8 round-02 评审响应（2026-12-08 19:5x）

评审原文：`.vscode/workers/review-loop/20261208-162256-owso/round-02-for-primary.md`（verdict FAIL）。
下面按 `requirementCheck` 与 P2 清单逐条回应。评审给出的行号多数对应 18:20 之前的版本；
「本轮现状」以当前工作区源码与本轮工具输出为准。

### 8.1 requirementCheck（met=false 的 10 项）

| 评审项 | round-02 结论 | 本轮复核结果与证据 |
|---|---|---|
| §4-1「只扫到头尾够用就停」 | `:50` / `:151-166` 仍扫全文 | **已按两档收口**：`HasPreviewMarker` 只查前缀 `PreviewSliceChars+16`（`FoldPreviewContract.cs:77-81`）；`read` / `list` 在 `first+last+1` 行即停（`:162-179`）；`execute` / 默认工具在 ≤256 K 字符内精确计数，超过上限改扫首尾并写裸 `…`（`:165-169`）。省略分支单测 11/11。AOT `Coax.Spike fold` PASS |
| §4-8 高度模型与滚动延迟拆分 | 状态待做、约 70 ms 未拆分 | **已完成**：`HeightOf` 先取实测，`EstimateHeight` 兜底（`TranscriptVirtualizingPanel.cs:768-800`）；拆分数据同步 `0.1–0.7 ms` / 布局 `33–80 ms` / 提交晚 `0.1–0.3 ms`，AOT 同探针同步 `≤0.1` / 布局 `15.6–38.4 ms`（`66-visual.probe.txt`） |
| §4-10 MCP 工具宿主在桌面进程 | `McpHost.cs:75-77` 的 `HttpListener` 在进程内 | **已搬迁**：桌面 `Services/McpHost.cs` 已删除；`HttpListener`、每请求调度、SSE、鉴权在 `Coax.AcpHost/McpRelay.cs:20-25`，桌面只留 `McpBridge.cs` 命名管道；`HostToolBridge.cs:46,132` 是另一条 ChatACP host-bridge |
| §4-14 AOT 产物复测 | 目录为空、状态待做 | **已重建并全量复跑**：`publish-aot.ps1` 18:33、19:37、19:56 三次 exit=0，19:56 产物 15 files / 73.1 MiB；19:57 的 AOT `Coax.Spike` **22/22 场景 exit=0**（`aot-spike-scenarios.txt`） |
| §4-13 回合内高水位换页 | `MemoryGuard.cs:909` 回合中直接返回 | **已实现**：`MaybePage` 在 `busy=1` 且 `PrivateMb ≥ BusyPageHighWaterMb(900)`、距上次换页 ≥20 s 时 `TrimWorkingSet("busy-highwater")`（`MemoryGuard.cs:912-940`）；受控阈值实跑并归档（`busy-gate-forced.tsv`）。默认阈值未被 mock 峰值触发，已在 §5 明示 |
| §4-9 两处静默回退 | `publish.ps1:148-151` 只有控制台、开发路径只写 trace | **已完成并实跑**：`publish.ps1` 同时写控制台 `WARNING` 与包内 `ACPHOST-MERGE-SKIPPED.txt`（`publish-skiphost.txt`）；开发路径 `OnHostTransportFallback` 已出 toast 与 `agent.host.fallback`（`host-fallback.*`）。本轮又修正 leader 通道被误判为回退：`AgentIsolated = HostTransportActive \|\| LeaderAttached`，真实 agent 两通道均 `isolated=1` 且无 fallback（`live-agent-transport.txt`） |
| §4-11 / §4-12 R2R 残留、无 CI | `publish.ps1:20,64,77` 保留 `-R2R`、仓库无 CI | **已完成**：`publish.ps1` 无 `-R2R` 开关，只有两处 `PublishReadyToRun=false` 显式关闭（`:64` / `:164`）；新增 `.github/workflows/aot-gate.yml`（AOT publish + 22 场景 + server 单测） |
| §7.2 `SessionArchive` 未异步 | `:105 wait.GetAwaiter().GetResult()`、`:118 AdoptOutput` | **已接线**：`AppendAsync` 改写链回压 `await`（`SessionArchive.cs:87-107`），`ApplyBatch` / `ApplyBatchCoreAsync` 在后台批任务（`:123-149`），`AdoptOutput` 的 `File.Move` 在批任务线程（`:156-171`）；全文 `GetAwaiter().GetResult()` 零命中，AOT `Coax.Spike archive` PASS |
| 最终形态验收（AOT / 真机 GPU / 真实 agent） | 全部数据来自 IL + mock + WARP | **AOT 与真实 agent 已补齐**：AOT 22/22 场景、启动/回放/GC 数据；真实 grok agent 默认 leader 与 `--no-leader` 宿主两条通道均验证。**真机 GPU / ANGLE 下仍未测**，§5 保留未验证 |
| 工具行真实宿主留证 | 四张截图内容都是气泡 | **已留证**：`66-tool-row.png` 的 OCR 文本含 `read probe 80000 lines`（`line 000000` … `Line 079999`）与 `execute probe 400e0 Lines`，同会话布局树有 `TextBlock.toolKind`；探针 `[V2.9] read-seed previewLines=9 ellipsis=True counted=False`。32 K–8 M 字符输出改为裸 `…` 的可见变化已写入 §2 P4 与 §4-1 |

### 8.2 P2 清单

| P2 | 处理 |
|---|---|
| 文档 :789 下一步仍列建议 4；diff 首读 0.6 vs 0.35 ms | §7.4 的「下一步（需数据）」现列建议 6 / 工具执行体出进程 / 真机 GPU；diff 首读统一为 `0.35–0.5 ms`（64K/256K 实测区间） |
| 行号漂移（IdleFor `:501-503`） | 已按当前源码校正：`IdleFor` `:524-526`、`Compact` `:885-908`、`ServicePending` `:677-727`、`MaybeCompactWhenIdle` `:829-866`、`RelieveHeapPressure` `:437-444`、`ShowToolOutputAsync` `:4949-4960`、`TrimToCore` `:400-453`、`ReturnArchived` `SessionRuntime.cs:326-340`、`SessionJournal.Dispose` `:173` |
| 回合内 maint「四次」只有 3 条；换页/第二轮 compact 缺原始行 | `turn-gc-excerpt.txt` 更正为三次并注明；新增 `turn-paging-excerpt.txt`（回合内 `page.request`、回合后 `release` / `compact`）与 `turn-clean.tsv`（19:21 完整回合 33 KB） |
| `post-fix/` 被 `.gitignore:36` 忽略 | `.gitignore` 已改为逐个目录放行：`docs/evidence/*` 后加 `!docs/evidence/2026-12-08-jank/`，`git check-ignore` 对两个 post-fix 目录返回 1 |
| 省略标记分支无单测 | 新增 `PreviewMarkerProducesBareEllipsisForEveryKind`：四个工具桶都断言裸 `…`、无 `" lines"`；`dotnet test --filter FoldPreviewContractTests` 为 **Passed 11 / Failed 0** |
| 1024 MB 兜底与后台会话压缩未实测 | 已用 `COAX_MEM_BUSY_COMPACT_MB=100` 受控触发同一路径（`busy=1` 的 12.0 s，`pause=138`）；默认 1024 MB 与后台会话仍未实测，§5 明示 |
| 并行任务改动混在工作区 | 本轮不提交；提交时按 AGENT.md 将 `GrokSession` / `WorkerPool` / `WorkspaceRuntime` / Spike 场景 / backlog 文档等并行改动拆成独立提交 |
| 折叠成本是单次采样 | §0 与 §4-1 改为同一次 Spike 运行的比值（60 列 `8000×`、单长行 `24×`）与进程级 `13.6–21.6 ms` 波动说明，不再用单点数当验收 |

### 8.3 本轮复跑命令与结果

- `pwsh -File build.ps1 -Dev -Fast`：**0 Warning / 0 Error**（19:41，含 `AgentIsolated` 改动）。
- `dotnet test server\ChatACP.WorkerServer.Tests -c Release --filter FoldPreviewContractTests`：
  **Passed 11 / Failed 0**。
- 全套 `dotnet test ... -c Release`：**627 / 628**，唯一失败为 `CasConflict_ExternalWriter_RetriesAndLands`
  （并发计时断言，隔离复跑 1 通过 / 2 失败；与本轮改动无交集，作为已知 flaky 记录）。
- `pwsh -File desktop\publish-aot.ps1`：退出码 0，`FORM aot / SIZE 73.1 MiB FILES 15 PDB 0 LIMIT 160 MiB`。
- AOT `Coax.Spike` 22 场景：19:57 最终产物上 **22/22 exit=0**（`pressure` / `vm` 转 PASS）。
- 真实 agent `run.ps1 -Dev -Live`：默认通道与 `-NoLeader` 通道各一轮，exit=0、`err.txt` 0 字节、
  `agent.transport isolated=1`，无 `agent.host.fallback`。
- 真机 GPU / ANGLE 的滚动与首输入延迟**仍未验证**，需要可见桌面会话，不能用隐藏桌面替代。
