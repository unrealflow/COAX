# COAX 性能排查历史案例（2026-11 至 2026-12）

按时间排列。会话编号取 Grok 会话目录前缀，可在 `C:\Users\Administrator\.grok\sessions\D%3A%5CSDK%5CCOAX\` 与 `...\D%3A%5CSDK%5CCOAX-dev2\` 下定位全文。

## 2026-11-18 启动与关闭慢（`01a1e85a`）

- 问题：窗口出现 3.6 s、就绪 6.1–7 s；点关闭后窗口迟迟不消失。
- 过程：先拆启动链路（首帧前的同步段、两本大 XAML 词典、VM 构造、历史/服务前置），再拆关闭链路（`Close()` 被 `e.Cancel` 保留，直到 agent、终端、MCP 全部释放）。
- 结论：两个问题不同源；关闭慢是设计上的「先收尾、后关窗」。本轮只读取证，数字是代码边界与旧实测，标注未实测。
- 教训：启动与退出要分开打点；`TickCount64` 有约 15.6 ms 量化，帧耗时改用 QPC。

## 2026-12-03 300 MB 口径与三列判定（`01a235a6`）

- 问题：用户要求运行内存始终低于 300 MB。
- 过程：同时报 `WS` / `private` / `wsp` 三列；回放峰值 415.2 / 365.8 / 290.7，P1 优化后 375.0 / 332.0 / 252.1；补 `ConserveMemory` A/B（9 档 235 MB、7 档 294、5 档 301、不设 327）。
- 结论：只有任务管理器「内存」列（wsp）稳定低于 300；私有提交在回合中仍到 332–366 MB。报告把达标口径写成三列同时低于 300，并明确 private 列未达成。
- 教训：口径先写清再报数；`--shot` 的 118 次整窗取证自身会把峰值抬到 490/510 MB。

## 2026-12-03 专用工作集、GC 与换页复核（`01a239e5`）

- 问题：复核一份把「换页」当专用工作集主闸门的设计。
- 过程：逐条核对 `private − pwsp` 的含义、后台 GC 与 UI 阻塞、第二次 GC 是否重复、`heap/live/committed gap` 是否混用、`InactiveRows=1200` 是否真能驻留 3 倍正文。
- 结论：standby 页仍占物理 RAM，换页只改指标不释放内存；后台化压缩不能消除 full blocking GC 的 UI 暂停；`committed − live` 不能拿现有 `heap` 字段替代。
- 教训：删除高频峰值追逐，保留对象预算与按需装载；换页降为辅助策略。

## 2026-12-08 三栈内存基准（`01a252d6`）

- 问题：内存问题是 Avalonia 框架、COAX 架构，还是测量口径。
- 过程：Avalonia 原生、Avalonia + WebView2、Electron 三套同界面同逻辑样例，同口径测 pwsp / private；先写判定表（四个结论一一映射），再实测；修正了采样缺陷后才下结论。
- 结论：Avalonia 原生空壳地板最低，但 240 行内容物化后增量最大；最终原生与 Electron 在 pwsp 上不可区分，Avalonia + WebView2 明显最重。AOT 与 IL 分两批，Electron / WebView2 仍是 IL 批次。
- 教训：跨栈比较先统一口径；「框架重」要在同负载下才能成立。

## 2026-12-12 专用字节上涨与换页回路（`01a26502`）

- 问题：长时间跑 agent 后专用字节到 1 GB，Chat 页同时卡顿。
- 过程：发现 `pwsp` 以约 20 s 周期在 84–607 MB 锯齿，`priv` 748 → 976 → 1069 MB 不降；按线程 CPU 113% 单核、缺页 6k–16k/s；确认每 20 s 的 `TrimWorkingSet` 与重绘互相喂养。
- 结论：换页只挪常驻页，专用提交不减；旧「调水位、加退避、延后压缩」都是症状管理。改为删除手动换页、以峰值专用字节验收。
- 顺带量到：`Process.WorkingSet64` 单次 7.0 ms，`GetProcessMemoryInfo` 0.002 ms，`MemoryGuard.Sample()` 约 28 ms/次。

## 2026-12-14 Avalonia 行内存研究（`01a273a0`）

- 问题：Avalonia 每行内存能否压到 Electron 的 1.3–1.5 倍。
- 过程：`TestSpace/rowmem` 做 window / full / canvas 变体，按 pwsp、private、托管堆三口径对 Electron；统一 5 次重复与视口条件。
- 结论：pwsp / private 达标（约 Electron 增量的 0.2–0.3 倍）；托管堆门槛未过，且「.NET 堆 vs V8 heapUsed」不对等（Electron 行正文在 Blink DOM）。Markdown 用「每行一个富文本控件 + run 级样式」，拆成每块一个控件代价 10 倍以上。
- 教训：实验室 63 MiB 对应 240 行同时物化，COAX 只器物化视口行，不能直接换算到产品。

## 2026-12-14 行模型 P2/P3/P4 切片（`01a273ee`）

- 问题：把行内存研究转成产品可落地的切片。
- 过程：拆行模型、工具输出落盘、JSON 快路径三块，先做只读复审再落地。
- 结论：形成 `2026-12-14-avalonia-row-memory-1.5x-todo.md` 与后续 `2026-12-17-style-frame-attribution-todo.md` 的输入。

## 2026-12-16 小时记录对账（`01a27ca9`）

- 问题：每小时代码记录能否证明 500 MB 门槛。
- 过程：对 `memory-20261216.log` 13 条记录逐字段对账；发现旧实例 625–684 MB 稳态、峰值 712，新实例首个活跃小时直接 `privPeak=1097`、`frag=110`。
- 结论：小时粒度漏掉小时内峰值（09:57 `ws` +315 MB 而 `priv` 只 +6 MB）；补 `privPeak`、`privMax`、`big=` 字段后，峰值不再靠猜。
- 教训：峰值必须由 EX2 自带峰值或秒级采样给出。

## 2026-12-17/18 1 GB 攻坚与 Avalonia 补丁（`01a27ed4`）

- 问题：现场 1 GB，目标压到 500 MB，允许深入框架甚至换渲染后端。
- 过程：
  1. 先用影子 AOT 回放复现 1.2 GB（`privPeak=1213`，单个 721 MB 私有段）。
  2. 抓堆发现 14,610 个控件、955,669 个 `StyleInstance`（约 528 MB），实际只显示 42 行；持有链是折叠批次里的 `ItemsControl`。
  3. 按「样式作用域化 + 折叠行不物化 + Avalonia 本地补丁」落地，逐项 A/B。
  4. 写 `private-by-module.ps1`，用 `QueryWorkingSetEx` 逐页做原生账本；校准 `priv = B1 + B2 + B4` 后对账误差 0.1%。
- 结论：同负载 AOT 峰值 414 / 405 MB，软件光栅 268 MB，基线 725 MB；现场 1 GB 来源是活跃流式 churn，非长期泄漏。GPU 栈约 137 MB 是地板的一部分。
- 教训：先复现再改；样式对象也能成为最大内存项；框架级修复要配可回退的补丁与脚本化分发。

## 2026-12-22 卡顿定位与 GPU 默认化（`01a29da9`）

- 问题：CPU / 内存 / GPU 占用都不高，但用着卡。
- 过程：`perf-dump.ps1` 抓热线程栈，定位 `SurfaceRenderTarget.Blit ← ServerCompositionTarget.Render`；发现运行态无限旋转动画让软件光栅每帧整窗重绘；任务管理器整机百分比掩盖单核 100%。
- 结论：P0 改共享低频定时器 + 有限轮次脉冲；P1 把默认后端改为 `AngleEgl` 优先、`Software` 回退；RenderDoc 抓 ANGLE→D3D11 需由 `renderdoccmd` 启动，D3D11 不支持 attach。
- 教训：卡顿看线程与帧，不看整机百分比；先用 P0 打断动画链路，再单独 A/B 后端。

## 2026-12-22/23 GPU 渲染路径审视（`01a29dd5`）

- 问题：GPU 侧到底在画什么、值不值得优化。
- 过程：把 Unreal Insights 的 GPU 维度映射到 Skia/ANGLE（帧预算、RT/pass、draw、资源、离屏层、掉帧）；离线转换 `coax-gpu-frame6.rdc` 统计命令流。
- 结论：首帧 72 draw 中 36 个落在 11 张离屏小 RT，65 次 `OMSetRenderTargets`、115 次 Map/Unmap；RT 命名指向 `ConvolveGaussian` 与 `MakeSurfaceDrawContextWithFallback`，对应 `BlurEffect`、`BoxShadow`、`BackdropGlass`、`WallpaperFade`。抓帧时间跨度 313.9 ms 含序列化放大，只能作结构参考。
- 教训：显存/GPU 分析先看离屏层与 RT 切换，再看 draw 总数。

## 2026-12-23 GPU 优化收尾（`01a29dd5` 后续会话）

- 过程：资源批量提交、离屏层收敛、阴影合层、字体/调色板批量通知、`stream-append` 批处理、`MarkdownView` 合并 token、设置延迟挂载。
- 结论：首帧 draw 100→22，纹理 88.15→86.21 MB；`font-switch` 1389.5→374.6 ms、长帧 4→0；`stream-append` 108.6→6.4 ms；收尾 `priv 410.4 MB`、GPU 3D 峰值 3–6%、专用显存峰值 60–74 MB；软件模式省约 95 MB 但 `diff-5k` 2 项门禁失败，默认保持 ANGLE。
- 未验证：RenderDoc 空内容触发的真实注入回归、部分 MarkdownView 视觉截图。

## 2026-12-17 Impeller 可行性（`01a281d5`）

- 问题：Avalonia 能否把 Skia 换成 Impeller。
- 过程：核对 `Avalonia.NImpeller` 仓库结构、NuGet 描述、Avalonia 主线依赖，确认它只有 InteropGen 与绑定，没有 Avalonia 集成项目与 `AppBuilder` 扩展。
- 结论：当前不能切换；接入等于重写 `IPlatformRenderInterface` 与文本栈，数人月到人年，且 Impeller 在 Windows 桌面仍非 Flutter 生产默认。建议观察上游集成与 Vulkan 路径 A/B。

## 2026-12-28/29 空闲性能与压缩自激（`01a2bd02`）

- 问题：空闲时 CPU 与分配仍在涨。
- 过程：按 `memory-20261228.log` 空闲 9 小时全字段对账：`cpuSec +13.99 s`、`gc +79.9`、`compact +79.9`、`alloc +713 MB`、`faults +207k`；`priv` 479–510 MB 高于 440 MB 硬上限，每 250 ms 重置压缩待办，形成约 45 s 自激回路。另定位 `LeaderSessionClaim` 每秒读盘与同值日志写盘。
- 结论：三项优化（压缩「压得住」判据、降轮询、去同值写盘），提交 `b670d11`、`c01d867`；探针 36/37，唯一失败是负载下帧采样抖动，与本轮改动无关。
- 教训：空闲消耗要按小时增量对账，不能只看瞬时值。

## 2026-12-29 内存持续增长静态复审（`01a2bfb8`）

- 问题：当天提交后内存持续上涨，要求只读定位。
- 过程：按 4 项清单逐批查今日提交与未提交 diff，覆盖 Mail、Superagent 独立进程与 IPC、历史分批加载、MarkdownView、SmoothWheel、SCM/Todo/FileViewer、SessionDiscovery。
- 结论：没有单点大对象泄漏，是几条「定时/后台循环 + 每次整表刷新 + 历史无界」叠加：邮箱 6 s 定时器与订阅不解绑、`MailThrottle._seen` 只增不减、Superagent 并发首启孤儿 `Host`、每轮全历史 IPC、Super `Rows` 无预算、`SuperagentStore` 全量解析、`SmoothWheel` 定时器随控件泄漏。
- 教训：静态复审按「时间驱动 / 事件驱动 / 无界容器」三类扫，比逐个猜对象快。

## 2026-12-29 上下滚动导致内存持续上涨（`01a2bd02`）

- 问题：消息数不增，只反复上下滚动，私有提交从数百 MB 涨到 1.7 GB，向下翻还来回跳、到不了底。
- 过程：
  1. 隔离实例加载 463 行真实会话 + `--mem-soak-input` 持续滚动，前后抓 dump。
  2. 滚动前 heap 166 MB、`MarkdownView` 32；滚约 40 s heap 605 MB、`MarkdownView` 184；滚到 128 s `priv` 1,194 MB、`MarkdownView` 552、`ContentPresenter` 7,107、`StyleInstance` 231K，行数始终 463。
  3. 面板 `Children._size=35`、`_recyclePool._count=1`，排除面板子级与回收池堆积；`gcroot` 路径不可读，改数对象规模。
  4. 定位到 `ContentPresenter` 回收路径：先设 `Content` 再挂树会 `ClearChild` + `ApplyTemplate`，旧子树被丢弃；`ItemsControl.NeedsContainer` 对所有行返回同一个 `DefaultRecycleKey`，面板池深有限（修复前 12），于是每次实现都重建约 15 个控件 + 1 个 `MarkdownView` + 整套样式对象（单棵约 326 KB），退役树还被样式图钉住。
- 修复：新增 `Controls/TranscriptRowHost.cs`（容器自缓存子树，`DataContext` 变化按行类型复用，丢弃时 `Release()`）、`TranscriptItemsControl.cs`；面板池深 2→24，入池失败即 `Release()`；锚点、折叠探针、持久化的 `ContentPresenter` 判定改为 `TranscriptRowHost`。
- 结果：一次扫描行树重建 677→272，池命中 1,618、未命中 272；存活 `MarkdownView` 1,603→22、`StyleInstance` 359K→92K（末 77K）；live heap 1,710→326 MB（8 分钟末 252）；8 分钟 `priv` 482→455–461；定向单测 79/79，`build.ps1 -Dev -Fast` 0 warning / 0 error。
- 后续取证：`--mem-soak-earlier-pages 10` 证明滚动真实发生（`travel` 237,628 px、翻 10 页），把滚动与加载分开；`--mem-soak-scroll-stop 150` 停手后对象总数 1.67M→1.62M、`StyleInstance` / `StyleClassActivator` / `DynamicResourceExpression` 回落，说明剩余增长是活动期 churn，不是无界托管泄漏；`CompositionDrawListVisual` 停手后仍小幅增加，列为遗留。
- 文档：`docs/design/done/2026-12-29-transcript-row-host-recycle.md`、`docs/design/done/2026-12-29-transcript-scroll-soak-evidence.md`。

## 2026-12-09 SukiUI 主题切换的空闲 CPU 采样（`01a259a1`）

- 过程：切换主题后多次在 mock 空态测空闲 CPU，得到 0.62% / 0.70% / 0.63% 单核，最小化与显示两态一致。
- 教训：后台取证启动器会留下多条延迟通知与临时目录，采样前先清点进程与 `%TEMP%`，避免把遗留实例的读数当成当前构建。

## 反复出现的经验

1. **口径先行**：每次争论几乎都源于 `ws/pwsp/priv/heap/live` 混用；先写口径再报数。
2. **一次只动一类变量**：动画、后端、行物化、压缩策略分开 A/B，否则收益无法归因。
3. **真实负载**：mock 静态装载复现不到流式 churn；用录制会话回放，长跑看小时增量。
4. **先证明动作发生**：滚动浸泡报告「没涨」前，先看 `travel` / `pages` / `realized`；`--load-session` 只恢复尾部窗口，不翻页往往只有几屏可滚。
5. **区分 churn 与泄漏**：停手前后两份 dump 对比对象数；滚动中的斜率只能说明分配速率，不能给泄漏定性。
6. **工具也有成本**：截图取证、`WorkingSet64`、250 ms EX2 都会改变读数，测之前先量工具本身。
7. **框架问题要落到证据**：样式对象、离屏 RT、full GC 暂停都曾被认为是「框架正常开销」，直到逐项计数。
8. **用户无感是硬约束**：不裁内容、不降帧、不频繁换页、不设硬上限；峰值专用字节是唯一验收。
