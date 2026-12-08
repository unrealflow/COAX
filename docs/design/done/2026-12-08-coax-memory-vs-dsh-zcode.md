# 2026-12-08 COAX 内存架构对照（DSH 桌面版 / ZCode）

- 对象：COAX 桌面端内存相关架构，对照 dsh 桌面版（Electron，`%LOCALAPPDATA%\Programs\DeepSeek Harness`，源码 `D:\SDK\deepseek-harness`）与 ZCode（Electron + app-server，本机 `zcode-re-archive` 解包 3.10.1）。
- 定位：架构对照报告，不是实施验收。
- 证据：本轮 COAX 全部数字来自同一次构建 + 落盘 trace，见 §6。**上一版报告的 mock 数字取自 10:49 构建之前的产物，已作废并以本轮为准。**
- 标注约定：**【实测】**本机本轮采样；**【读码】**源码 / 文档；**【推断】**无直接证据的推理。ZCode 的进程模型与缓冲策略全部是【读码】或产物解析，本轮**没有任何 ZCode 运行时采样**。

## 0 结论摘要

1. **总量不可直接横比。** COAX 300–400 MiB 私有提交是「宿主 + 会话物化」的全部；dsh 的 866 MiB 里 250 MiB 是 agent runtime，而 COAX 的等价物在 `grok` 子进程、不在本进程统计内。能比的是**成本归属、可回收性、可恢复性**，不是 GB 数。
2. **COAX 是三方里唯一把会话正文的物化结果留在 UI 进程里的。** dsh 的会话状态在独立 Node host，ZCode 的在 app-server 进程；COAX 的 `Rows` / `ArchivedRows` / `TranscriptRecorder` 都住渲染进程的 CLR 堆。
3. **内存是 COAX 的真相，磁盘只是日志。** `TranscriptRecorder` / `WireLogRecorder` 只写不读，历史只能靠 agent 的 `session/load` 重放。dsh / ZCode 都是「落盘日志为真相、UI 是投影」，所以它们敢把内存压到窗口大小。
4. **托管堆约占四成**：单回合场景私有提交 394.6 MiB、托管 committed 154.7 MiB，约 240 MiB 在 GC 视野之外（ANGLE/D3D11 表面、位图、字体、JIT、线程栈）。现有治理全部作用在托管侧。
5. **治理手段是「GC 旋钮 + 换页」，不是「少分配」。** 本轮拿到了同进程换页前后的对照：soak2 里 WS 掉 82 MiB、pwsp 掉 40 MiB，**私有提交只掉 2 MiB**。WS / pwsp 度量的是换页策略，不是占用。
6. **两家的共同点是「进程边界 + 有界缓冲 + 压缩在 agent 层」；COAX 的对应物是「单进程 + 常量预算 + GC 回收」。**

## 1 口径与实测

### 1.1 测量条件

| 项 | 值 |
|---|---|
| 产物 | `desktop\Coax.Desktop\bin\Release\net10.0\Coax.Desktop.exe` |
| SHA-256 | `76AC3A57C89C1EAB6198B62980E09A805196CC0E3270F90B920A408694D140E7` |
| 构建时间 | 2026-12-08 10:49:08 |
| 源码 | `37b2e49` + 24 个未提交改动文件 |
| 渲染后端 | **ANGLE → D3D11**（加载 `av_libGLESv2.dll` + `d3d11.DLL`，无 `d3d10warp`） |
| 通道 | `--mock`，`--shot` 无头截图模式，每 2 s 采样 |

单位统一 **MiB**（÷1048576）；`pwsp` 是 `PROCESS_MEMORY_COUNTERS_EX2.PrivateWorkingSetSize`，由 COAX 自己的 `COAX_START_TRACE` 打点吐出。

### 1.2 COAX 三场景【实测】

| 场景 | WS 峰值 → 末值 | 私有提交 峰值 → 末值 | pwsp | 线程 |
|---|---|---|---|---|
| idle（无会话） | 382.4 → 79.8 | 360.6 → 295.6 | 27–35（换页后才开始打点） | 167–172 |
| turn1（一回合 mock） | 472.4 → 460.0 | 437.6 → 397.7 | 301–315 | 178 |
| soak2（两会话） | 378.5 → 27.1 | 358.9 → 297.0 | 2–42 | 167 |

**两次换页事件（同进程前后对照，本轮最重要的证据）**：

- **soak2 t=28 s → t=30 s（干净对照）**：WS 96 → 14.1 MiB、pwsp 42 → 2，**私有提交 298 → 296 MiB，只掉 2 MiB**。指标掉了 82 / 40 MiB，驻留几乎没动。
- **idle t=6 s → t=8 s**：WS 382.4 → 67.7 MiB（−315），私有提交同期 361 → 332 → 296。这一次私有确实降了，但换页与 `MemoryGuard` 的合并 gen2 + 压缩回收是同一动作，**不能把 65 MiB 单独归给换页**；能确定的是 WS 的 315 MiB 降幅远超私有的 65 MiB。
- turn1：`busy=1`（回放 / 回合在跑）时 `MemoryGuard` 不换页，于是 pwsp 稳定在 301–315、WS 稳定在 460。

即同一份代码、同一个窗口，**WS 与 pwsp 的大幅摆动主要来自换页策略**；私有提交稳定停在 296–398 MiB 的窄区间，差异来自会话内容。

### 1.3 CLR 侧【实测，`dotnet-counters` + `dotnet-gcdump`，turn1】

| 计数器 | 值 |
|---|---:|
| `gc.last_collection.memory.committed_size` | 154.7 MiB |
| `heap.size gen2` | 120.3 MiB |
| `heap.size loh` | 8.0 MiB |
| `heap.size gen0` | 0.12 MiB |
| `process.memory.working_set` | 472.3 MiB |
| 分配速率 | 平均 36.0 MiB/s，峰值 207.0 MiB/s |
| GC 暂停 | 13 个采样合计 0.307 s（约 2.4%） |
| GC heap（gcdump） | 118.3 MiB / 1,304,149 对象 |

最大单类 `Byte[] >1 MiB` 只有 2.0 MiB —— **堆里没有巨型对象，全是海量小对象**，与 `SessionRuntime` 注释「663 行 ≈ 42 MiB 托管堆、每行约 63 KiB 对象图」一致。

分配速率这一项值得单独看：mock 单回合就有 36 MiB/s 均值、207 MiB/s 峰值，对应每次 `session/update` 都新解一份 JSON。`Coax.Desktop.csproj:14-37` 把 `LOHThreshold` 抬到 4 MiB 的注释写的就是这件事。

### 1.4 dsh 桌面版【实测，两次采样】

| 进程 | 10:30:54（子代理采样）WS / 私有 | 11:28:07（本轮采样）WS / 私有 | 11:28 线程 |
|---|---:|---:|---:|
| main | 178.6 / 137.5 | 114.2 / 140.5 | 51 |
| host（agent runtime） | 332.5 / 302.6 | 123.4 / 250.2 | 15 |
| renderer 50240 | 201.3 / 137.8 | 201.5 / 199.8 | 41 |
| renderer 96756 | — | 138.6 / 64.7 | 13 |
| GPU | 144.9 / 236.2 | 124.6 / 197.9 | 120 |
| network utility | 56.3 / 13.8 | 51.1 / 13.8 | 16 |
| 合计 | 913.6 / 827.9 | 753.4 / 866.9 | — |

两次采样相隔 57 分钟，进程数不同（11:28 多一个 renderer），**host 的 WS 在 123.4–332.5 之间摆动而同一 renderer 稳定在 201.3/201.5**。本轮另做了 1 分钟自身 A/B：十余次工具调用（数 MiB 输出）后 host WS 123.4 → 124.4、30 s 后 120.5，**没有复现「工具输出抬 +68 MiB」**——子代理那次 +68 MiB 的观测不成立为普遍结论，本报告不再引用。

上一版草稿里「15 线程」这一条现在有据：11:28 采样 host 确为 15 线程；但它只说明 host 起步轻，不构成内存结论。

### 1.5 ZCode【读码 / 产物解析，无运行时采样】

- 本机 `D:\Program Files\ZCode` 为空目录，PATH 无 `zcode`，解包目录内无 `zcode.cjs` 可执行副本——**本机未找到可运行实例，因此没有任何 WorkingSet / 私有提交采样**。上一版写的「全盘搜索零命中」应改为「本机未找到可运行实例」，全盘扫描没有留证。
- 可核事实：解包 asar 27,295 文件；`transcript.jsonl` 单文件 182,411,615 B（174.0 MiB）；`db.sqlite` 167,366,656 B（159.6 MiB）；探针抓到的 `session/resume` 响应 `messageCount:178`。
- 进程模型（`utilityProcess.fork` 起 host 与 scheduler、agent 为 `zcode.cjs app-server --stdio`）来自解包代码阅读，**属【读码】**。

## 2 问题清单

### P1 单进程承载一切，内存不可分账、不可单独回收

**现状【读码】**：窗口、会话行对象图、ACP 解析与更新队列、MCP HTTP 宿主（`Services/McpHost.cs:64` 起，进程内 `HttpListener`）、全仓索引（`Services/WciIndex.cs:39`）、终端 VT 缓冲、图片解码全在一个 CLR 进程。

**对照**：dsh 把 agent runtime 放在独立 Node host（`apps/desktop/src/host-process.ts:227-240`，业务数据走 HTTP/WS 而非 Electron IPC），MCP / shell / PTY 都是 host 的子进程【读码】；ZCode 用 `utilityProcess.fork` 起 host 与 scheduler【读码】。

**后果**：
- 无法回答「这 398 MiB 里 UI 占多少、会话占多少」，只能靠 CLRMD 逐页归属这类重手段。
- 会话峰值直接变成 UI 进程的 GC 压力和暂停。dsh 侧能看到相反的形状：**host WS 摆动 123–333 MiB 期间 renderer 稳定在 201.3/201.5**（§1.4）。
- 一次 OOM / 原生泄漏带走全部窗口与会话，没有「renderer 重启」这种恢复面。

### P2 内存即真相：磁盘只写不读，压缩只能用「丢内容」换

**现状【读码】**：`TranscriptRecorder`（`Coax.Acp/TranscriptRecorder.cs:32-35`，2000 条 / 100 万字符）与 `WireLogRecorder` 只把 JSONL 写出去；全仓没有任何读回 transcript JSONL 的路径（`ReadAllLines` / `StreamReader` 只出现在 HostToolBridge、McpHost、CDP 等处）。历史只能由 agent 通过 `session/load` 整段重放（`GrokSession.cs:955` 起）。

**对照**：dsh 的 `session.v4.jsonl.zstd` 是唯一真相，模型历史由它派生（`docs/subsystems/session.md:5`），UI 用 `follow()` 拿 header + tail page + cursor，`page()` 按需补更早历史（`docs/subsystems/web-client.md:50`），页预算 500 消息 / 2 轮（`packages/api/session-controller/src/client/sessions/session.ts:53-63`）【读码】。ZCode transcript 落 `~/.zcode/.../transcript.jsonl`【读码+产物】。

**后果**：行裁剪先进档案（`SessionRuntime.cs:56-66`），档案本身另有 4000 行 / 150 万字符上限（`:63`、`:66`），**只有超出档案预算的部分才永久丢失**；「显示更早」只能翻本进程内的 `ArchivedRows`。所以预算不敢再压——这就是「低成本项已用尽」的结构原因。

### P3 缺「按需回读 + 摘要」的第二层

**现状【读码】**：单行正文上限 40,000 字符（`SessionRuntime.cs:474` `MaxRowChars`），工具内联段 64,000 字符（`:476` `MaxToolBodyChars`），会话正文总量 120 万字符（`:205`）。工具全文超过 800 万**字符**（约 16 MiB UTF-16）才落盘（`Coax.Acp/ToolOutputStore.cs:11`），`Read()` 是整段回填（同文件 `:63-74`）。会话层没有 compaction / 摘要 / 分段换出。

**对照**：dsh 三层递进——工具结果 >8192 码点先裁成 4096+1024（`compaction-tool-result-pruner/README.md:48`）、spill 落盘换 locator（`spill/README.md:12`）、compaction-basic 摘要并保留最近 16%（`compaction-basic/README.md:64`）【读码】。ZCode 有 `type:"compaction"` 一等 part + `compactSession`，并逐层截断【读码】。

**后果**：**工具正文层**已有落盘，缺的是分页与「不落盘也能分段读」；**行 / 历史层**没有第三态——面对大输出只有「占内存」或「丢内容」两个选择。

### P4 同一段正文在多个容器里各存一份，且预算可被绕过

**每条会话的常量预算【读码】**：

| 层 | 上限 | 位置 |
|---|---|---|
| 更新队列 | 8 MiB 软 / 6 MiB 硬（溢出落 NDJSON） | `Services/PendingUpdateQueue.cs:29/32` |
| 工具正文 | 每行 800 万字符（≈16 MiB），超出落盘 | `Coax.Acp/ToolOutputStore.cs:11`、`ViewModels/Rows.cs:1055` |
| 行对象图 | 400 行 / 120 万字符 | `SessionRuntime.cs:45`、`:205` |
| 档案 | 4000 行 / 150 万字符 | `SessionRuntime.cs:63`、`:66` |
| 回放记录 | 2000 条 / 100 万字符 | `Coax.Acp/TranscriptRecorder.cs:32-35` |
| 终端回滚 | 5000 行 / 24 MiB（每个终端） | `Services/VtTerminal.cs:107`、`:109` |

**进程级（不计入每会话乘法）**：图片共享缓存 16 MiB（`Services/ImageDecoder.cs:229`，`static` 于 `:273`）。

**两处结构性缺口**：

1. **落盘上限被预览源绕过**：`Rows.cs:1071` 在 `SetFullOutput` 里把**整段** `text` 存进 `_previewSource`，而 `_fullOutput` 只在 >800 万字符时才写盘并把 `_memory` 清空（`ToolOutputStore.cs:36-59`）。也就是说超过阈值时，落盘并没有省下内存——完整字符串仍由 `_previewSource` 持有，且无上限；`:1114` 还会用 `ReadFullOutput()` 从磁盘重新整段读回。`MainWindowViewModel.cs:9281` 传的是未裁剪的 `result.Text`。
2. **图片缓存是软预算**：`EvictLocked`（`ImageDecoder.cs:398-409`）只淘汰 `Leases == 0` 的条目，全部有租约时直接返回，缓存可以超 16 MiB。这个策略本身是上轮竞态修复的正确产物，但「16 MiB 上限」不能当硬约束用。

**对照**：dsh 的正文只在 host 日志里有一份，UI 是投影；ZCode 的正文在 app-server 与落盘 jsonl。两者都不在 UI 侧再复制一份「行对象图」【读码】。

**后果**：预算不是 120 万字符，而是「行 + 档案 + 回放记录 + 队列 + 每行工具正文」的叠加再乘会话数；各层淘汰互不协调，峰值出现在「回放同时重建窗口」的瞬间（`2026-12-03-memory.md` 记录过 4M 字符时活堆 184 MiB + 收尾再涨 50 MiB 撞 240 MiB 硬线）。

### P5 治理手段作用在「指标」而不是「驻留」

**现状【读码】**：`Coax.Desktop.csproj:23` `ConserveMemory=9`、`:29` `LOHThreshold=4 MiB`；`Services/MemoryGuard.cs:28` 250 ms 采样、`:47` 空闲门槛、`:923` `SetProcessWorkingSetSize(-1,-1)`，以及 `COAX_MEM_EMERGENCY_PAGE` 紧急换页档。

**实测反证**：§1.2 的 soak2 换页事件里，WS 掉 82 MiB、pwsp 掉 40 MiB，**私有提交只掉 2 MiB**（298 → 296）。换页只把页挪到 standby / pagefile，指标降了、驻留没降。idle 那次私有也降了 65 MiB，但那是换页与合并 gen2 + 压缩回收的同一动作，不能算作换页的功劳。旧文档 §2 自己也写明「不等于释放了等量物理内存」，但验收主列仍是 pwsp。

**对照**：dsh 完全不手动 GC（`node-environment.ts` 只设 `ELECTRON_RUN_AS_NODE`，无 `--max-old-space-size` / `--expose-gc`），有界性体现在缓冲区与 spill；ZCode 把大对象挡在提示词之前，靠 compaction 控上下文【读码】。

**后果**：优化方向被指标带偏——壁纸 / 模糊 marshal 到 A/B 后 0 收益、行窗口 12→24 反而 +16 MiB、`ConserveMemory` 9→5 反而 +25 MiB（`2026-12-03-memory.md` §7.5.1 与 §7.7 汇总）。

### P6 大部内存没有预算，也没有降级路径

**实测**：单回合场景（§1.3 采集时点）私有提交 394.6 MiB、托管 committed 154.7 MiB → 约 240 MiB 在 GC 之外，占私有提交约六成。构成是 ANGLE/D3D11 渲染表面、位图、字体、JIT 代码、线程栈。

**与旧口径的关系**：`2026-12-03-memory.md` 的稳态口径是「私有 264 = 托管 130 + 原生 134」，那是**隐藏桌面 + WARP 软件光栅**下的数据；本轮是**交互桌面 + ANGLE→D3D11**（§1.1 模块实测）。两个数不能相减，也不能互相印证——只能说「原生占比在两套后端下都很大」。

**对照**：dsh 把 GPU 单独拆成 GPU 进程（11:28 采样 WS 124.6 / 私有 197.9 MiB，120 线程），坏了可以重启；ZCode 同样有独立 GPU 进程【读码】。COAX 的渲染表面与 UI 堆共享同一份提交额度。

**后果**：`Program.cs:489-495` 的 `AngleEgl → Software` 回退一旦落到 WARP，整窗帧缓冲直接进私有提交。真机 GPU 与 WARP 的口径差至今没有同一场景下的对照（旧文档 §7.8 列为未验证）。

### P7 启动即全量构造；进程额度已落地，缺的是每会话预算

**实测**：进程起来 4–6 s 就到 382 MiB WS、361 MiB 私有、171 线程；`MainWindow.axaml` 4,162 行，终端 / 文件树 / SCM / 自动化 / VPN / agents / orchestrator 面板都在同一棵树里构造。

**进程额度：已落地，上一版引用的是旧结论。** `ProcessBudget`（`Services/ProcessBudget.cs:3-11`）是客户端级租约，所有驻留工作区的 primary 与所有 Worker 共用一份计数；`MainWindowViewModel.cs:6353-6355` 写入 `Limit` / `WorkerLimit`，`:6384-6392` 的 `LiveSessions()` 跨 `_host.Residents.Values` 与 `_state` 统计，`SessionController.cs:106/112` 在启动入口先 `EnforceSessionCapAsync` 再 `TryAcquire`。架构审查 R4 的「非客户端级硬上限」已经修掉。

**剩余缺口**：租约数的是**进程**，不是**字节**。每个驻留会话仍按常量叠加（400 行 + 150 万字符档案 + 24 MiB 终端 + 工具正文），多会话的真实驻留曲线仍然没有测量（旧文档 §7.8 同项未验证）。

## 3 三方对照

| 维度 | COAX | dsh 桌面版 | ZCode | 依据 |
|---|---|---|---|---|
| 进程模型 | 单进程（+ agent / worker 子进程） | main + Node host + renderer×N + GPU + utility | main + host + scheduler + renderer + app-server | 实测 / 读码 |
| agent 会话状态所在 | **UI 进程** | Node host | app-server 进程 | 读码 |
| 会话真相 | 内存对象图（磁盘只写） | 追加式 zstd JSONL | jsonl + sqlite | 读码 |
| UI 内存形态 | 400 行对象图 + 150 万字符档案 | 500 消息投影窗口 | 恢复窗口 | 读码 |
| 大输出 | 行内截断 + 每行 16 MiB 后落盘（可被预览源绕过） | prune → spill locator → 摘要 | 逐层截断 + compaction | 读码 |
| GC 策略 | 手动旋钮 + 主动换页 | 不干预（V8 默认） | 不干预 | 读码 |
| 宿主开销 | 私有 296（idle）– 398（一回合）MiB | 私有 250（host）/ 867（全进程）MiB | 未采样 | 实测 / — |

**公平性**：COAX 的私有提交是宿主 + 会话物化的总和；dsh 的 867 MiB 里含 agent runtime 与 GPU 进程，COAX 的 agent 在 `grok` 子进程、不在统计内。**不要用这张表比大小**，它只说明成本归属与可分账程度。

## 4 建议（按收益 / 代价排序）

| 序 | 动作 | 预期 | 代价 |
|---|---|---|---|
| 1 | 修 `_previewSource` 绕过落盘（`Rows.cs:1071/1114`）：预览改成按需从 `ToolOutputStore` 分段取 | 工具正文真正有界；这是当前最便宜的一处真收益 | 低 |
| 2 | 补「行 → 磁盘可回读投影」：档案写 NDJSON，「显示更早」从磁盘读而不是从内存 `ArchivedRows` 读 | 档案 150 万字符/会话可降到 ~0，预算第一次能压到 100 行而不丢历史 | 中 |
| 3 | 把 7 个互不相干的常量收敛成「每会话字节配额 + 统一降级顺序」（先丢行对象 → 再落盘 → 再摘要） | 峰值可预期；多会话线性增长变成可配置上界 | 低–中 |
| 4 | 验收主列从 pwsp 换成私有提交 + 首次输入 / 滚动延迟（**这是对现行口径的修改建议，不是既有结论**）；pwsp 降为诊断列 | 停止奖励换页；§1.2 的 soak2 对照可直接搬进验收脚本 | 低 |
| 5 | 把每会话内存预算接进 `ProcessBudget` 租约（进程数已有硬上限） | 多工作区从「进程有界、字节无界」变成两者都有界 | 中 |
| 6 | ~~给原生侧建预算：渲染表面 / 位图 / 字体分别计数，超限降级~~（2026-12-08 决定不做：COAX 只预算自身可控层） | 240 MiB 里可动的部分第一次被看见 | 中 |
| 7 | 评估把 ACP 会话内核移出 UI 进程（与 dsh host 同构） | 崩溃隔离 + 可分账 + UI 堆不再随会话涨 | 高（**2026-12-08 已实施**：`Coax.AcpHost` + 命名管道 + 宿主崩溃恢复） |
| 8 | 启动期面板延迟构造（`ContentControl` + 首次可见时建） | 空载提交可降（未测） | 低–中（**2026-12-08 已实施**：文件树 / 查看器 / 源代码管理 / VPN / 自动化面板均首访构造） |

落点：1–3、5、7、8 已实施，4 已补同场景基线，6 决定不做；逐项证据与基线数字见
`done/2026-12-08-coax-memory-round2.md`。2 的「档案」在 round2 分成两层：会话内磁盘档案
（读走即删）+ 跨重启持久日志（读不消费）。

**不建议**：继续在 `ConserveMemory` / 行窗口 / 壁纸 / 模糊上做 A/B——`2026-12-03-memory.md` 已用三轮实测否掉这些方向。

## 5 未验证

- **真机 GPU 与 WARP 的口径差**：本轮只在交互桌面（ANGLE→D3D11）测过；无 GPU / 远程桌面下的 `Software` 回退没有同场景对照。
- **多会话真实 agent 驻留曲线**：本轮 soak 走 mock，行数远少于真实会话；真实 agent 下的线性系数未测。
- **agent 子进程内存**：`grok` / `Coax.MockAgent` 不计入 COAX 进程，也不在本报告的合计里；整机口径未合并。
- **dsh renderer 的 JS heap**：未开 `--remote-debugging-port`，无 CDP，只有进程级 WS / 私有。
- **ZCode 运行时**：无可运行实例，全部结论来自解包代码与既有探针输出。
- 本轮所有 COAX 数字来自 `--shot` 无头截图模式；该模式是否影响窗口尺寸 / 渲染路径（进而影响原生占用）未验证。
- **idle 场景换页前的 pwsp 没有取到**：`memory.tick` 每秒才打一行，idle 的换页发生在第一条 tick 之前，因此该场景只能给「换页后 27–35」；turn1 / soak2 有完整的换页前后 pwsp。

## 6 证据文件

目录：[docs/evidence/2026-12-08-memory](D:\SDK\COAX\docs\evidence\2026-12-08-memory)

| 文件 | 内容 |
|---|---|
| `env.txt` | 构建哈希、时间戳、git 头、后端模块、子进程 |
| `mem-idle.csv` / `mem-turn1.csv` / `mem-soak2.csv` | 每 2 s 的 WS / 私有 / 线程 / 句柄 / pwsp |
| `trace-idle.txt` / `trace-turn1.txt` / `trace-soak2.txt` | `COAX_START_TRACE` 全量打点（含 `memory.tick` 的 pwsp、gap、frag、alloc、gc） |
| `counters-turn1.csv` | `dotnet-counters` System.Runtime 全量 |
| `heap-turn1.gcdump` | `dotnet-gcdump` 堆快照（30,706,587 B ≈ 29.3 MiB） |
| `dsh-processes.csv` | dsh 六进程 11:28:07 采样 |
| `measure.ps1` | 采样脚本（可重跑） |

## 7 整改落地（round 2，2026-12-08）

按 §4 建议 1 / 2 / 3 / 5 与图片缓存硬上限实施，含「显示更早」磁盘档案与字节租约。
实现、验证读数与未实施项见 [2026-12-08-coax-memory-round2.md](2026-12-08-coax-memory-round2.md)。
证据在 [docs/evidence/2026-12-08-memory/round2](../evidence/2026-12-08-memory/round2)。
