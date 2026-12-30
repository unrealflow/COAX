---
name: perf
description: COAX 桌面端性能排查与取证：专用提交内存峰值、空闲 CPU、显存与 GPU 绘制、滚动内存增长、RenderDoc 抓帧、帧耗时。用户提到卡顿、上下滚动后内存上涨、内存峰值、CPU 或 GPU 占用高、显存、RenderDoc、GC/压缩/换页时使用。
when-to-use: 卡顿、上下滚动、滚动内存上涨、内存峰值、专用字节、专用提交、CPU 占用、显存、GPU 绘制、RenderDoc、帧耗时、GC、压缩、换页、内存上涨
---

# COAX 性能排查（内存 / CPU / 显存 / GPU）

## 0. 先定口径

- 内存唯一验收：agent 运行时**峰值专用字节**。`priv` = EX2 `PrivateUsage`；`privPeak` = `PeakPagefileUsage`（进程启动以来峰值）；`privMax` = 相邻两条日志之间 250 ms 采样的最大值。`ws` / `pwsp` 只作观测，不设门槛。
- 口径固定这几种名字：`ws`（WorkingSet64，含共享页）、`pwsp`（WorkingSetPrivate，约等于任务管理器「内存」列）、`priv`（私有提交）、`comm`（GC 已提交）、`heap`、`frag`、`gap`、`live`。
- `live` 取 `GC.GetTotalMemory(false)`，含未回收垃圾，**不是活对象量**；活对象量要用 `dotnet-dump` 口径。
- 归因恒等式：`priv = 托管提交 + 原生私有`，原生私有 = `priv − comm`。对账误差目标 ≤5%，超过先查口径混用。
- 跨产品对比只用同口径：Electron 的 V8 `heapUsed` 与 .NET 托管堆统计对象不同，不能直接做倍数比较。

## 1. 采集入口

| 目的 | 入口 |
|---|---|
| 小时内存记录 | `%LOCALAPPDATA%\Coax\logs\memory-yyyyMMdd.log`；`COAX_MEM_LOG=0` 关闭，`COAX_MEM_LOG_DIR` 换目录，`COAX_MEM_LOG_INTERVAL_MS` 改间隔（默认 3600000，取证用 30000），`COAX_MEM_DIAG=1` 才扫描 `big=` 私有区段 |
| 单次进程快照 | `pwsh -File scripts/agent/perf-dump.ps1 -ProcessId <pid>`：EX2 计数、逐线程 CPU、可选 MemAttrib / dotnet-stack，约 10 s |
| 场景帧耗时 | `COAX_PROBE_PERF=1` + `pwsh -File scripts/agent/probe.ps1 shot <场景> -Full`，产物 `72-perf-scenes.txt`（`actMs/paintMs/f50/f95/fmax/gt100/allocMB`） |
| GPU 抓帧与离线解析 | `scripts/renderdoc/run-capture.ps1`、`run-perf.ps1`、`sample-proc.ps1`；解析用 `rdc_passes.py` / `rdc_counters.py` / `rdc_summarize.py`，像素对照用 `pngdiff.py` |
| 滚动浸泡取证 | `--mem-soak-input` + `--mem-soak-earlier-pages <n>` + `--mem-soak-scroll-stop <秒>`；日志 `scroll-soak-yyyyMMdd.log`（`req/from/max/ext/vp/mode/items/pages/kids/realized/travel/stuck`） |
| 探针影子产物 | `artifacts\probe\bin`，不与运行中的 `Coax.Desktop` 争 `bin` 句柄 |

- `privPeak` / `privMax` 在 EX2 里自带或由采样累积，小时记录也能拿到启动以来的真实峰值；不要用小时末值代替峰值。
- 需要秒级峰值时把 `COAX_MEM_LOG_INTERVAL_MS` 调到 30000，并在报告里写明间隔。
- 隐藏桌面走 WARP 软件渲染，`ws` 偏高、GPU/显存数据无效；GPU 结论必须在真实桌面、ANGLE 构建上取。
- 滚动浸泡先看 `scroll-soak` 日志的 `travel` 与 `max`：`--load-session` 只恢复尾部窗口，不翻页时往往只有几屏可滚，旧结论里的「滚动没涨」可能只是没滚起来。

## 2. 排查顺序

1. **复述现象 + 定场景**：空闲、启动、装载大会话、流式追加、滚动、设置页、字体切换、关窗，每次只测一个。
2. **量化**：跑 `perf-dump.ps1`，同时读内存日志。CPU 必须按线程看；GPU 必须确认进程内加载了 `av_libglesv2.dll` + `d3d11.dll`。
3. **分层**：`priv` 高 → 拆托管 / 原生；`ws` 高而 `pwsp` 低 → 只是常驻与共享页；CPU 高 → 区分 UI 线程、渲染定时器、后台轮询。
4. **归因**：
   - 托管：IL 构建用 `dotnet-gcdump` / `dotnet-dump`（AOT 没有诊断 IPC），确认后在 AOT 产物复测。
   - 原生：`QueryWorkingSetEx` 逐页统计非共享页（12-17 文档里的 `private-by-module.ps1`），或 `MemAttrib.exe` 先扫工作集再 attach CLRMD。
   - 视觉树：数控件与 `StyleInstance`，核对折叠行是否仍物化全部成员。
   - 滚动：`dotnet-dump collect --type Full` + `dumpheap -stat -ignoreGCState`，把 `MarkdownView` / `ContentPresenter` / `StyleInstance` 数量与总行数对比；行数不变而三者随滚动增长，就是行容器回收问题。
5. **同负载 A/B**：同一录制会话、同一构建配置、影子产物 `-OutDir artifacts\...`；默认 GPU 与软件光栅各跑一次，避免混入其他改动。
6. **滚动增长判定**：先证明滚动真的发生（`travel`、`pages`、`realized`），再用 `--mem-soak-scroll-stop` 停手，比较停手前后两份 dump。停手后对象回落 = 活动期 churn；停手后仍线性增长 = 泄漏或容器被钉住。
7. **验收**：峰值 `priv`、缺页率、帧 p50/p95/max、截图/像素对照；未达标的项写「未达标」，未跑的项写「未验证」。

## 3. 已确认根因速查

| 现象 | 根因 | 处置 | 证据 |
|---|---|---|---|
| 1 GB 峰值（725 MB 基线） | 折叠的 `ToolBatchRow` 仍通过 `ItemsSource="{Binding Entries}"` 物化全部工具行：14,610 个控件、955,669 个 `StyleInstance`（约 528 MB 样式对象），实际只显示 42 行 | 样式作用域化 + 折叠行不物化 + Avalonia 补丁；同负载 AOT 峰值 414/405 MB，软件光栅 268 MB | `docs/design/done/2026-12-17-style-frame-attribution-todo.md` |
| 只上下滚动、不加消息，内存线性上涨 | `ContentPresenter` 回收路径在「先设 Content、再挂树」时 `ContentChanged → ClearChild → ApplyTemplate` 丢弃旧子树；`DefaultRecycleKey` 对全部行共用一个键、池深有限（修复前 12），滚动时几乎每次实现都重建约 15 个控件 + 1 个 `MarkdownView` + 整套样式对象（单棵约 326 KB），退役树又被样式图钉住。463 行会话滚 128 s：`priv` 380→1194 MB、`MarkdownView` 32→552、`ContentPresenter` 7,107 | `TranscriptRowHost` 在容器内缓存子树 + 按行类型分池（池深 24）+ 入池失败 `Release()`；一次扫描重建 677→272、存活 `MarkdownView` 1,603→22、live heap 1,710→326 MB（末 252）、8 分钟 `priv` 482→455–461 | `docs/design/done/2026-12-29-transcript-row-host-recycle.md`、`...-scroll-soak-evidence.md` |
| 大会话回放 OOM | `TurnAssistant` 的 StringBuilder 不结算也不清理，3000 轮 × 8 KB 长到 2400 万字符，每个分片 `ToString()` 产生 9.6 MB 死字符串，撞 240 MB 堆上限 | 分片结算 / 清理，回收预算 | `docs/design/done/2026-12-03-memory.md` |
| 空闲 CPU 34%（零页签） | 6 处 `IterationCount="Infinite"` 空态氛围动画每帧驱动整窗重绘；CPU 合成器下没有脏区 | 改有限轮次 + `FillMode="Forward"`，静止后停；零页签降到 0.00% | 记忆 `coax-idle-cpu-ambient-animation` |
| 空闲每小时 CPU +14 s、alloc +713 MB | `priv` 479–510 MB 高于 440 MB 硬上限 → 每 250 ms 重置压缩待办 → 约 45 s 一次自激压缩；另有每秒读盘的 `LeaderSessionClaim` 轮询与同值日志 | 给压缩加「压得住」判据、降轮询频率、去同值写盘 | `docs/design/done/2026-12-28-idle-perf-cpu-memory.md` |
| 专用工作集 84–607 MB 锯齿 + 页面卡顿 | 可见但失焦时每 20 s `TrimWorkingSet`；`priv` 稳定在约 1 GB 不降，缺页 6k–16k/s | 删除 `MaybePage` / `TrimWorkingSet` 整段，不引入替代性换页 | 记忆 `coax-memory-peak-private-commit-rule` |
| 常驻只增不减 | 邮箱页 6 s 定时器与 `Changed` 订阅不解绑、`MailThrottle._seen` 无界、Superagent 并发首启孤儿 `Host`、每轮全历史 IPC、Super `Rows` 无预算、`SuperagentStore` 全量解析、`SmoothWheel` 每个 ScrollViewer 一个定时器 | 生命周期解绑、集合上限、行预算、归档索引、定时器随控件卸载 | `01a2bfb8`（12-29 静态复审） |
| 帧内离屏层过多 | 5 处 `BackdropGlass`、14+11+4+2 处 `BoxShadow`、`WallpaperFade` 的 opacity mask；首帧 72 draw 中 36 个落在 11 张离屏 RT，65 次 RT 切换 | blur 门控、阴影合层、资源批量通知、流式合并；首帧 draw 100→22，GPU 3D 峰值 3–6%，专用显存 60–74 MB | `docs/design/done/2026-12-23-gpu-render-perf-optimization.md` |
| 默认渲染后端 | ANGLE 优先（`AngleEgl` → `Software` 回退）；常规场景 p50 比软件低 0.9–5.4 ms，代价是 private 299→435 MB；软件模式省约 95 MB 专用提交，但 `diff-5k` 2 项滚动门禁失败 | 保持默认 ANGLE，`COAX_RENDER=software` 作为低内存模式 | 同上 |
| 换 Impeller | `Avalonia.NImpeller` 只是 Impeller 的 .NET 绑定，不是 Avalonia 渲染后端；接入等于重写 `IPlatformRenderInterface` | 加入观察名单，不作为优化路径 | `01a281d5`（12-17） |

## 4. 坑

- **小时日志漏峰**：首条记录约在启动 1 小时后；09:57 的 `ws` 尖峰（`priv` 仅 +6 MB）就是小时粒度盲区。峰值用 `privPeak` / `privMax`，或 30 s 间隔重跑。
- **取证工具自己制造峰值**：`--shot` 的 118 次整窗 `RenderTargetBitmap` + PNG 编码会把峰值抬到 490/510 MB，这不是产品峰值；报告里单独标注。
- **任务管理器掩盖瓶颈**：32 核机器上整机 CPU/GPU% 很平稳，单核 100% 的渲染线程看不出来；按线程 CPU 与帧间隔判断。
- **计时精度**：`TickCount64` 约 15.6 ms 量化，帧耗时用 `Stopwatch` 的 QPC 时基。
- **AOT 与 IL 混用**：AOT 没有诊断 IPC，gcdump 只能跑 IL 构建；IL 的结论必须在同代码的 AOT 产物复测后再归档。
- **构建会杀实例**：`build.ps1` 默认结束占用产物的运行实例；A/B 用 `-OutDir` 影子产物与 `-NoKill`，探针走 `artifacts\probe\bin`。
- **RenderDoc 限制**：D3D11 不支持运行中 attach，必须由 `renderdoccmd capture` 或 `qrenderdoc` 启动；抓帧与序列化会放大时间跨度，`EventGPUDuration` 只作结构参考；draw 数在不同截屏时刻不可直接比，离屏层数量才可比。
- **mock 与真实流式差距**：1 GB 峰值来自真实大会话的活跃装载与流式 churn，mock 静态装载复现不到时按目标比例下调并写明；验收用真实 `updates.jsonl` 录制档案回放，零额度。
- **滚动期间增长不等于泄漏**：修复后滚动仍会产生容器挂树 / 离树的样式与组合对象 churn（`StyleInstance`、`CompositionDrawListVisual` 停手后仍小幅增加），停手即回落。判定用停手前后两份 dump 的对象数，不看滚动中的斜率。
- **soak 会挡住压缩**：`--mem-soak-input` 每 250 ms 的 `NoteActivity` 一直挡住空闲压缩，连续滚动时 `compact` 只在收尾出现，`frag` 可到 50 MB；这部分不计入滚动泄漏。
- **GC 旋钮是症状管理**：`System.GC.ConserveMemory=9` 能把私有提交从 327 降到 235 MB（同 mock 回合），但硬上限、水位线、推迟压缩、退避、换页都被用户否定为掩盖症状。按根因改架构，不靠调数字。
- **不要把 live 当活对象**：`GC.GetTotalMemory(false)` 含未回收垃圾，`heap` / `committed` / `live` / `gap` 混用会算出不可能的账；12-18 的对账错误就是把 `frag` 重复计进 `heap` 上界。

## 5. 交付

- 文档写进 `docs/design/`：构建号、pid、启动时间、环境变量、采样点数量、改动前后 p50/p95/max、峰值构成（基线 / 行模型 / 原生）、未达标项。
- 一个结论一个口径；旧口径作废时在文首显式标注，不留并列数字。
- 视觉/交互类性能结论在真实宿主验证；无头只能声明「样式已编译进产物」。
- 历史案例与逐会话结论见 `references/cases.md`。
