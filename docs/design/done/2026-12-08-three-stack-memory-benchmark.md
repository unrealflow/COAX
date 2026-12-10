# 2026-12-08 三栈内存与性能对比基准设计（Avalonia 原生 / Electron / Avalonia + WebView2）

> 状态：已完成（2026-12-10 归档）。三套样例已实现并实测（2026-12-08）；核心六格矩阵完成 3 次交错重复，原生另做 AOT 复测，A 链结果与局限见 §8。COAX 内部 C 链、B 链与 DSH 未复测。
> 范围：Windows 10/11 x64 桌面端。三栈为 Avalonia 12.1.4 原生控件、Electron 41.10.3、Avalonia 12.1.4 + Edge WebView2 158.0.4370.61；已安装的 DeepSeek Harness 0.2.2-rc.3 作为同口径参照。COAX 全量与同布局最小 Avalonia 工作台作为归因桥梁。
> 目标：把「COAX 的内存占用没有优势」拆成两个可判定的问题：同一负载下 Avalonia 原生控件栈本身的成本，与 COAX 自身架构（行模型、样式图、覆盖层、会话运行时、agent/ConPTY 进程模型）的成本。

## 0. 结论摘要（三栈实测，2026-12-08）

- 三套同界面、同逻辑样例已落地并实测：Avalonia 12.1.4 原生控件、Electron 41.10.3、Avalonia 12.1.4 + Edge WebView2 158.0.4370.61。加载同一 240 行 fixture 时，三层导出的布局描述一致（240 行、8 图、面板 336/376/720、逐类行高、13 px Inter、滚动范围 25,596）；5 步交互在每栈 5/5 成功，见 §8.2。
- 空壳地板（T0，pwsp 中位）：原生 57.3 MiB、Electron 89.3 MiB、Avalonia+WebView2 132.9 MiB。Electron 比原生高 32.0 MiB，比阈值 32 MiB 差 0.04 MiB，按规则不计为真实差；Avalonia+WebView2 比原生高 75.5 MiB、比 Electron 高 43.6 MiB，两项都超过 `E = 32 MiB`。
- 全部物化（T1，pwsp 中位）：原生 120.5 MiB、Electron 105.6 MiB、Avalonia+WebView2 154.4 MiB。`A_e = N1f − E1f = +14.9 MiB` 低于 `E`，原生与 Electron 在 240 行规模上不可区分；`A_w = N1f − W1f = −34.0 MiB` 达到 `E`，且 `A_priv_w = −133.8 MiB` 同向、远超 `E_priv`，原生显著轻于 Avalonia+WebView2。
- 内容物化增量（T1 − T0）：原生 +63.1 MiB，Electron +16.3 MiB，Avalonia+WebView2 +21.6 MiB。原生是 Electron 的 3.9 倍、Avalonia+WebView2 的 2.9 倍，把空壳地板优势消耗大半：对 Electron 由 +32.0 MiB 反转为 −14.9 MiB，对 Avalonia+WebView2 由 +75.5 MiB 收窄到 +34.0 MiB。
- 私有提交（T1 中位）：原生 199.6 MiB、Electron 207.5 MiB、Avalonia+WebView2 333.3 MiB。Avalonia+WebView2 的相对开销主要在私有提交，pwsp 只比原生高 34.0 MiB。
- AOT 复测：同一原生样例以 NativeAOT（`TrimMode=full`）重测，T0 pwsp 35.9 MiB、T1 95.6 MiB，比 IL 低 21.4 / 24.8 MiB；WS 低 61.4 / 67.7 MiB。AOT 把整条曲线下移，240 行增量基本不变（59.7 vs 63.1 MiB）。按 32 MiB 阈值，pwsp 差低于阈值、WS 差高于阈值；AOT 数值下 `A_e = −10.0 MiB`（不可判定）、`A_w = −58.8 MiB`（可判定），见 §8.7。
- 判定边界：判定表要求 A 链两侧都达阈值才归「框架」。本轮 `A_e` 未达阈值，B / C 链（COAX 全量与其内部对照）未测，按 §4.3 命中第 4 行「效应低于最小效应量」。因此本文交付的是三栈地板与 A 链事实，不能回答「COAX 的问题归架构还是归 Avalonia」。见 §8.4、§8.5。

## 1. 现状基线与证据

### 1.1 仓库中已有的 COAX 数字

以下数字全部来自本仓库文档，保留原口径；不把不同章节的峰值与稳态混用。

| 事实 | 数值 | 来源 | 口径限制 |
|---|---|---|---|
| 真实大会话回放，收尾稳态（3 轮中位） | pwsp 254 MB、WS 380 MB、private 264 MB；托管已提交 130 MB、原生私有 134 MB；gap 0、frag 5 MB | `docs/design/done/2026-12-03-memory.md` §7.3 | 隐藏桌面 1440×900；当时 Avalonia 走 `D3D10Warp.dll` 软件渲染；mock 与真实会话混合 |
| 同一轮峰值 | pwsp 317 MB、private 323 MB、WS 426 MB；压缩回收 49 MB、暂停 160 ms | 同上 §7.2 / §7.3 | 峰值在回放收尾 0–2 s；不是稳态 |
| 空闲换页后 | pwsp 4 MB、WS 39 MB、private 201 MB | 同上 §7.3 | `SetProcessWorkingSetSize(-1,-1)` 只把页移出工作集，不释放物理内存 |
| 64 张 PNG 灌入 + 灯箱 | 峰值 pwsp 248、private 265.2、WS 359.5 MB | 同上 §7.2 | 图片路径与解码宽度按 COAX 默认；不是三栈同负载 |
| 4 轮长会话 + 连续输入 240 s | 峰值 pwsp 266、private 272.8、WS 395.3 MB | 同上 §7.2 | mock 输入路径；CPU 数字来自隐藏桌面，不作为性能基线 |
| 回放行窗口 12 vs 24 | 峰值 306 → 322 MB；private 321.0 → 329.9 MB | 同上 §7.5 | 同一真实会话；行窗口只影响渲染窗口，不影响 400 行模型预算 |
| `ConserveMemory` 9 vs 5 / 默认 | 峰值 306 vs 331 / 336 MB | 同上 §7.5 | 三组可用内存不同，跨组精确收益不能互比 |
| `LOHThreshold` 4 MB vs 默认 | 峰值 306 vs 306 MB；p95 296 vs 265 MB | 同上 §7.5 | 默认组 LOH 碎片 58/25 MB，压缩回收 41 MB |
| 空闲 CLRMD 堆构成（改造后） | 堆 113.5 MB；`DynamicResourceExpression` 20.3 MB、`StyleInstance` 15.9 MB、属性字典 15.8 MB、`StyleClassActivator` 7.9 MB | 同上 §5.1 | 同代码基线；不是本轮重新 attach 的结果 |
| 真实 117.7 MB 会话回放（24,042 行） | 100 ms 采样：WS 峰值 286.1、private 峰值 542.5、wsp 峰值 182.9 MB；收尾 private 292.8 MB | 同上 §5.4 | 旧口径（300 MB 私有提交硬线时期）；wsp 来自 WMI 1 s 刷新，不能当 100 ms 峰值 |
| 24,042 行回放吞吐 | 10,784 条更新、0 dropped、0 cancelled；行预算裁掉 10,377 行；回放耗时中位 8.27 s（43 轮，范围 6.96–11.44 s） | 同上 §7.6 / §7.8 | `session/load` 的应用条数以 agent 推送为准，文件行数与更新条数不是 1:1 |
| IL vs AOT 四维对比 | 包体 117.08 → 64.99 MiB；启动中位 1,467.6 → 372.9 ms；WorkingSet 均值 391.30 → 345.49 MiB；Spike r1 CPU 中位 218.8 → 31.2 ms | `docs/design/done/2026-11-24-nativeaot-migration-and-comparison.md` §1；`artifacts/bench/compare-il-aot-final3.md` | WS/private 口径，不是 pwsp；`--mock` 启动后稳定 10 s、5 次 1 s 采样；AOT 与 IL 是不同产物，不能与三栈矩阵直接混用 |

### 1.2 当前源码事实

| 事实 | 位置 | 对基准的影响 |
|---|---|---|
| 默认发布形态为纯 IL；AOT 只在 `PublishAot=true` 时生效 | `desktop/Directory.Build.props`；`desktop/publish.ps1` 头注释 | 核心矩阵锁定 IL 默认产物；AOT 只做 COAX 单栈对照 |
| `System.GC.ConserveMemory=9`、`System.GC.LOHThreshold=4194304`、不设 `HeapHardLimit`、`ConcurrentGarbageCollection=true`、`ServerGarbageCollection=false` | `desktop/Coax.Desktop/Coax.Desktop.csproj:23,29,30-35` | 必须逐项写入 `run.json`；任何变更都要重跑受影响 cell |
| 渲染模式请求 `AngleEgl`，失败回退 `Software` | `desktop/Coax.Desktop/Program.cs:487-496` | 实际后端必须用模块枚举 / PresentMon `Runtime` 记录；不能只用源码推断 |
| 主窗口 1440×900、最小 900×540、居中启动 | `desktop/Coax.Desktop/Views/MainWindow.axaml:13-15` | 与 fixture 的客户区尺寸一致；实际客户区用 `GetClientRect` 复核 |
| `MemoryGuard` 每 250 ms 采样；换页只在最小化、失焦 6 s 后、或显式 `RequestPage` 时执行，最小间隔 20 s、迟滞 20 MB；压缩回收最小间隔 30 s、UI 空闲 ≥1 s | `Services/MemoryGuard.cs:62-66,875-891,844-870` | 默认产品会把 pwsp 压低；跨栈公平比较必须用「关闭换页 / 压缩」变体，见 §2.4 |
| 回放行窗口默认 400，`COAX_AB_ROW_WINDOW` 可覆盖 4–400 | `ViewModels/MainWindowViewModel.cs:3969-3976` | 行窗口对照的现成开关；T1 默认 12（产品回放窗口） |
| 艺术层 / 模糊 / 壁纸可分别用 `COAX_AB_NO_ART`、`COAX_AB_NO_BLUR`、`COAX_AB_NO_WALL` 关闭 | `Views/MainWindow.axaml.cs:335-337`；`Controls/BackdropGlass.cs:181-182` | 浮层 / 艺术层对照的现成开关 |
| 启动分段 `COAX_START_TRACE` 写 `相对毫秒\t本地时间\t阶段\t线程`；首帧是 `first.frame` | `Services/StartTrace.cs:1-16`；`Views/MainWindow.axaml.cs:305-309` | 首帧口径可直接复用；t0 用进程创建时间换算 |
| `--mock`、`--no-leader`、`--load-session`、`--cwd`、`--shot` / `--shot-quiet` 等参数 | `Program.cs` 参数表；`run.ps1:4-15` | 隔离 leader、固定 fixture 会话、零额度取证 |
| `desktop/bench/compare-il-aot.ps1` 只测 WS / private / paged，1 s 采样，不测 pwsp，也不按进程树汇总 | 同脚本 §3 内存测量 | 不能原样复用；只复用启动 / 包体 / Spike 效率的框架 |

### 1.3 已发现的口径不一致（必须在执行前处理）

- `docs/design/done/2026-12-03-memory.md` §7.8 写「当前产物在 `Program.cs:488` 固定 `Win32RenderingMode.Software`」；当前源码 `Program.cs:491-495` 请求 `AngleEgl` 后回退 `Software`。这说明渲染口径会随代码变化，不能把旧文档的 WARP 结论直接套到当前产物。执行时以运行时模块枚举和 PresentMon `Runtime` 为准；未启动确认前，本文不声称当前产物走硬件还是软件。
- 旧文档的 `wsp` 来自 WMI，刷新粒度约 1 s；三栈协议不使用 WMI 作为 pwsp 来源，统一用 `GetProcessMemoryInfo` / `PROCESS_MEMORY_COUNTERS_EX2`。
- 旧文档的峰值是「回放收尾 0–2 s」；三栈协议按阶段分别统计，禁止把整场混合 p95 当作峰值。

### 1.4 「DeepSeek Harness 内存很低」是待测前提

- 本会话只核实了安装存在、版本 0.2.2-rc.3、Electron 版本文件为 44.7.0、`resources/app.asar` 存在；**没有**启动它测内存，也没有确认它能否载入同一份 fixture。
- 可能的反证：Electron 应用同样有 browser / renderer / GPU / utility 多进程；空闲时的低占用可能来自没有会话、窗口被遮挡触发 Chromium 降频、或工作集被裁剪。只有在同一进程树协议、同一档位、同一内容量下测过，才能把 DSH 当作参照。
- 因此 DSH 在矩阵中标记 `comparability=reference-only`；D1 若无法载入同一 fixture，只报内容指标（行数、字符数、图片数）与实际值，不参与 Δ 计算。

### 1.5 初步归因假设（仅作假设，不是结论）

- H1「Avalonia 框架 / 控件栈占主导」：COAX 稳态的 130 MB 托管提交中约 60 MB 是 Avalonia 样式 / 属性对象；原生 134 MB 中相当部分是渲染表面。若同布局最小 Avalonia 工作台也接近 COAX，而 Electron / WebView2 明显更低，则框架地板是主因。
- H1 的反证：旧数据的原生 134 MB 包含 WARP 软件渲染表面，真机 GPU 可能显著降低；COAX 的 400 行预算和 12 行渲染窗口已经压过行数；同布局最小 Avalonia 若远低于 COAX，则框架假设不成立。
- H2「COAX 架构占主导」：行模型、样式图、覆盖层、每工作区运行时、agent / ConPTY 进程模型都是 COAX 自选结构。若最小 Avalonia 工作台与 Web 栈接近，而 COAX 全量显著更高，并且内部对照能解释差额，则架构是主因。
- H2 的反证：若关闭 MemoryGuard 后 COAX 的 private 仍高，说明不是换页造成的假低；若行窗口 / 艺术层对照只能解释很小一部分，剩余差额才归核心架构；若 app-only 与 tree 的差额主要来自 mock agent，则归因应写成「agent/ConPTY 进程模型」而不是笼统的「COAX 架构」。

## 2. 对比矩阵

### 2.1 核心 cell

所有 authored cell 使用同一份 fixture v1、同一客户区 1440×900、100% 缩放、同一字体与字号、同一 pane 宽度与行高。`N1v` 是验收要求的「同布局最小 Avalonia 工作台」，也是 B 链的基准。

| 代号 | 栈 | 档位 | 内容 / 布局 | 变体 | 用途 |
|---|---|---|---|---|---|
| `N0` | Avalonia 12.1.4 原生 | T0 空壳 | 三栏外壳 + 空内容；无会话、无行 | 默认 | 原生框架地板 |
| `N1f` | Avalonia 12.1.4 原生 | T1 工作台 | 240 行全部物化到视觉树；三栏 + 右侧三页签 | 默认 | 原生「朴素实现」成本；A 链左侧 |
| `N1v` | Avalonia 12.1.4 原生 | T1 工作台 | 240 行模型 + 12 行 `VirtualizingStackPanel CacheLength=0`；其余同 N1f | 虚拟化 | 同布局最小 Avalonia 工作台；B 链基准 |
| `E0` | Electron 41.10.3 | T0 空壳 | 同三栏外壳、空内容 | 默认 | Web 框架地板 |
| `E1f` | Electron 41.10.3 | T1 工作台 | 240 行全部 DOM 节点；同布局 | 默认 | Web「朴素实现」成本；A 链右侧 |
| `W0` | Avalonia 12.1.4 + WebView2 158 | T0 空壳 | Avalonia 外壳 + 空 HTML | 默认 | 混合栈地板 |
| `W1f` | Avalonia 12.1.4 + WebView2 158 | T1 工作台 | 同一 HTML 渲染 240 行全部节点 | 默认 | 混合栈工作台；A 链右侧 |
| `C0` | COAX 全量 | T0 空壳 | 全新工作区，无会话、无消息、无打开文件 | 产品默认 | COAX 空壳 |
| `C1` | COAX 全量 | T1 工作台 | 240 行 fixture 会话；产品行预算 400（fixture 240 行，不触顶）；12 行渲染窗口；右侧 Files / Details / Terminal | 产品默认（MemoryGuard 开） | 用户可见 footprint |
| `C1n` | COAX 全量 | T1 工作台 | 同 C1；换页与压缩都关闭 | `COAX_MEM_NO_PAGE=1` + `COAX_MEM_NO_COMPACT=1` | B 链主 cell；避免换页奖励 |
| `C1a` | COAX 全量 | T1 工作台 | 同 C1；艺术层 + 模糊 + 壁纸关闭 | `COAX_AB_NO_ART=1` + `COAX_AB_NO_BLUR=1` + `COAX_AB_NO_WALL=1` | C 链：艺术层 |
| `C1o` | COAX 全量 | T1 工作台 | 同 C1；启动后依次打开并关闭八个浮层（命令面板 / 设置 / 历史 / 快捷键 / 四个锚定弹层），保留已装载对象 | UI 自动化 / `COAX_AB_PREINFLATE_OVERLAYS=1` | C 链：浮层 |
| `C1r` | COAX 全量 | T1 工作台 | 同 C1；回放行窗口 24 | `COAX_AB_ROW_WINDOW=24` | C 链：行窗口 |
| `D0` | DeepSeek Harness 0.2.2-rc.3 | T0 空壳 | 新窗口 / 空会话 | 默认 | 参照地板 |
| `D1` | DeepSeek Harness 0.2.2-rc.3 | T1 参照 | 优先载入同一 fixture；不能载入则用 ≥240 行的代表性会话，记录实际内容量 | 默认 | 同口径参照；`reference-only` |

- `N1f` / `E1f` / `W1f` 是「同一布局、同一内容、全部物化」的朴素实现，用来测框架地板；`N1v` 是「同一布局、同一内容、12 行窗口」的最小 Avalonia 实现，用来隔离 COAX 的虚拟化策略。
- `C1n` 的 `COAX_MEM_NO_PAGE` / `COAX_MEM_NO_COMPACT` 目前**不存在**，属于执行阶段的前置补丁，见 §5.2；不能把「默认产品」直接当作公平的 pwsp 对手。
- `C1a` 同时关闭艺术层、模糊、壁纸，是为了让 C 链一次给出「背景层总成本」；若要拆分，追加 `C1a-art` / `C1a-blur` 两个可选 cell。
- `D1` 的实际内容量与 `sameFixture` 标志写入 `run.json`；`sameFixture=false` 时 D1 不参与任何 Δ。

### 2.2 fixture v1（同一份负载样本）

`fixtureVersion = three-stack-v1`。生成器在 Phase 0 产出 `fixture/` 目录、`manifest.json` 与逐文件 SHA256；任何内容变化必须升到 v2，旧 cell 作废。

| 项 | 规格 | 说明 |
|---|---|---|
| 会话行 | 240 行：用户文本 60、助手文本 84、代码块 24（C# / TS / Python 各 8）、工具结果 24、图片 8、文件 16、通知 16、错误 8 | 行类型与顺序固定；每行有稳定 `rowId` |
| 文本量 | 目标 240,000 字符（±1%） | 用户 / 助手文本按固定模板填充；代码块每块 40 行；工具输出每块 40 行 |
| 图片 | 8 张 PNG，1200×800，24-bit，每张 ≤1.5 MB；内容确定性生成 | COAX 按 1200 宽解码、显示 480；Web 用同一文件、同一显示宽度 |
| 侧栏 | 30 个会话行（标题 40 字符、时间戳、3 种状态）+ 3 个工作区分组 | 三栏布局左侧 336 px |
| 右栏 | 3 页签：Files（200 项目录树，3 层）、Details（40 行键值）、Terminal（40 行静态 ANSI 文本） | 右侧 720 px；页签顺序固定 |
| 行高 | 由 fixture 的 `layout.rowHeight` 指定：用户 / 助手文本 72、代码 240、工具 160、图片 320、通知 28、文件 56、错误 96 px；`rowGap=4 px` | 三栈都按同一行高渲染；`scrollExtent` 可由行数与行高直接算出 |
| 滚动范围 | `scrollExtent = Σ rowHeight + rowGap × (240 − 1)` | 生成器算出精确值并写入 manifest；三栈用 `ScrollBarMaximum` / `scrollHeight` 复核 |
| 字体 | Inter 13 px / 20 px 行高；标题 13 px / 600 字重；等宽代码 12 px | HTML 侧随 fixture 提供同一 Inter woff2；Avalonia 用 `WithInterFont()`；字体包与文件版本写入 `run.json` |
| 颜色 | 从 `Services/CoaxPalette.cs` + `Themes/CoaxControls.axaml` 导出的暗色 token | 生成 `theme.json`；HTML 用同一 token；不要求像素级一致 |
| 窗口 | 客户区 1440×900、100% 缩放（96 DPI）、无最大化 | authored 栈在代码里固定客户区；DSH 记录实际值 |
| 数据源 | 本地文件；Web 侧用本地静态服务器并设 `Cache-Control: no-store`；禁用网络 | 所有栈使用全新 profile / 缓存目录 |

### 2.3 允许的差异与控制方式

| 差异 | 为什么允许 | 控制方式 | 残差处理 |
|---|---|---|---|
| 原生控件 vs DOM | 文本整形、布局引擎、渲染管线不同，无法逐元素等价 | 同一 fixture、同一 pane 宽度、同一行高、同一字体与字号；HTML 固定行高容器 | 残差列入限制；用 `N1f` 与 `E1f` 的同布局对照吸收一部分 |
| Chromium 引擎版本 | Electron 41.10.3 是 Chromium 146；WebView2 运行时 158 是 Chromium 158 | 锁定精确版本：Electron 由 `package-lock.json` 锁 41.10.3；WebView2 用 `WEBVIEW2_BROWSER_EXECUTABLE_FOLDER` 指向 `158.0.4370.61` | 版本差属于被测栈本身；可选 `E1f@44.7.0`（Chromium 152）做引擎敏感性，不进入主判定 |
| 渲染后端 | Avalonia 可能 AngleEgl → D3D11，也可能回退 Software/WARP；Chromium 可能 D3D11 / D3D12 / DWM 合成 | 记录模块枚举（`libEGL.dll` / `libGLESv2.dll` / `D3D10Warp.dll`）、PresentMon `Runtime`、WebGL `UNMASKED_RENDERER_WEBGL`；按 exe 设置高性能 GPU 偏好 | 适配器 / 后端不同即触发 §3.8 的 `M6` 无效条件；不得把软件渲染与硬件渲染混在一个结论里 |
| 字体光栅化 | Skia 与 Chromium 的 hinting / gamma 不同 | 同一字体文件、同一字号、同一 DPI；关闭浏览器缩放 | 只影响文本像素，不影响行高与滚动范围 |
| 图片解码 | Skia 解码与 Chromium 图像管线不同 | 同一 PNG、同一显示宽度、全新缓存、`no-store` | 记录 COAX 解码计数与 Web 的 `PerformanceResourceTiming`；列为残差 |
| 虚拟化策略 | COAX 产品固定 12 行窗口；朴素 Web / 原生实现可能物化全部 | 核心矩阵同时有 `N1f` / `E1f` / `W1f`（全部物化）与 `N1v`（12 行窗口）；`C1` 产品默认 12 行 | 虚拟化差异由 `N1f − N1v` 单独量化，不混入框架差 |
| 进程模型 | Electron 有 browser/renderer/GPU/utility；WebView2 有 msedgewebview2 多进程；COAX 有 agent/ConPTY | 统一按进程树求和，同时报 app-only 与 tree；每个栈的包含 / 排除规则见 §3.1 | tree 与 app-only 的差额写进报告；不把 agent 进程算到 Avalonia 头上 |
| 标题栏 / 窗口边框 | authored 栈可以做到无边框；DSH 有自身边框 | authored 栈固定客户区 1440×900；DSH 记录实际客户区 | 内容区高度差只影响空白，不影响固定的 240 行模型与 12 行窗口 |
| 内存裁剪 | Chromium 可能在遮挡 / 后台时降频或裁剪；COAX MemoryGuard 会换页 / 压缩 | 所有 cell 保持前台、可见、未最小化；COAX 用 `C1n` 关闭换页 / 压缩；Web 侧记录 `document.visibilityState` | 任何裁剪事件写入 `events.jsonl`；未声明的事件触发无效条件 |

### 2.4 变体与可选 cell

| 变体 | 作用 | 是否进入主判定 |
|---|---|---|
| `C1n`（换页 + 压缩关闭） | 公平 pwsp；避免 `SetProcessWorkingSetSize` 把 COAX 的 pwsp 压到 4 MB | 是，B 链主 cell |
| `C1`（产品默认） | 用户可见 footprint；与 C1n 的差给出 MemoryGuard 影响 | 是，C 链 |
| `C1a`（艺术层 / 模糊 / 壁纸关闭） | C 链：背景层成本 | 是，C 链 |
| `C1o`（浮层预装载后关闭） | C 链：浮层对象常驻成本 | 是，C 链 |
| `C1r`（行窗口 24） | C 链：行窗口成本 | 是，C 链 |
| `C1na`（换页 / 压缩 + 艺术层关闭） | 拆分重叠效应 | 可选 |
| `C1nAot`（COAX AOT 产物，换页 / 压缩关闭） | IL/AOT 形态敏感性 | 可选；不进入主判定 |
| `E1f@44.7.0`（Electron 44.7.0，Chromium 152） | 引擎版本敏感性 | 可选；不进入主判定 |
| `W1f@备用运行时`（若 158 不可用） | 运行时不可用时的降级 | 仅在 158 缺失时启用，并记录 |

### 2.5 非目标

- 不在本文执行 benchmark、不产出实测数字、不做最终选型或迁移建议。
- 不编写三套样例应用、采样脚本或修改 COAX 运行时代码（`COAX_MEM_NO_PAGE` / `COAX_MEM_NO_COMPACT` 属于执行阶段的前置补丁，见 §5.2）。
- 不比较 macOS / Linux / Tauri / VS Code / ChatACP 宿主 / 移动端。
- 不做像素级 UI 对等评分；只要求同内容量、同布局几何、同交互面。
- 不继续调优 `ConserveMemory` / `LOHThreshold` / 行窗口等现有旋钮；这些只作为 C 链对照。

## 3. 测量协议

### 3.1 进程树与归属规则

主指标按**进程树**求和；同时报 app-only（根进程）与 tree（根 + 子进程），避免把 agent/ConPTY 或 Chromium 辅助进程混进框架结论。

| 栈 | 根进程 | 必含 | 排除 / 单独记录 |
|---|---|---|---|
| Avalonia 最小 | `Coax.Bench.Native.exe`（示例） | 根 + 所有后代 | 采样器自身；系统进程 |
| Electron | `electron.exe`（或打包后的 `Coax.Bench.Electron.exe`） | 根 + `--type=renderer/gpu-process/utility/crashpad-handler` 后代；命令含 `--user-data-dir=<runProfile>` 的进程 | 其它 Electron 应用；已有 `electron.exe` 实例（启动前断言为 0） |
| WebView2 | `Coax.Bench.WebView2.exe` | 根 + `msedgewebview2.exe` 后代；命令含 `--user-data-dir=<runProfile>` 或 `--webview-exe-name` 的进程 | 其它应用的 `msedgewebview2.exe`（启动前断言为 0）；`WEBVIEW2_BROWSER_EXECUTABLE_FOLDER` 指向固定版本 |
| COAX | `Coax.Desktop.exe` | 根 + `Coax.MockAgent.exe` + `OpenConsole.exe` / `conhost.exe` + 会话 agent 后代 | `--no-leader` 排除共享 leader；若 leader 仍存在，单独记 `external`，不计入主和；`WerFault.exe` 出现即判该 cell 无效 |
| DSH | `DeepSeek Harness.exe` | 根 + 所有后代（含其 bundled runtime / node） | 其它 Electron 应用；OS 进程 |

实现规则：

1. 启动前记录根 PID 与 `Process.Start` 返回时间；每次采样用 `CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS)` 枚举 `Process32First/Next`，按 `th32ParentProcessId` 递归构造树。
2. 对 Chromium 类进程做并集：树 + 命令行包含本次 `--user-data-dir=<runProfile>` 的 PID；按 PID 去重。这样覆盖 crashpad / GPU 进程被重新挂载的情况。
3. 每个 PID 只计一次；PID 的启动时间必须 ≥ 根启动时间 − 2 s，防止 PID 复用。
4. 采样器自身不进入求和；采样器 CPU 开销单独记录（目标 <1% 单核，超过则把间隔从 100 ms 调到 200 ms 并记录）。
5. 角色映射：`root` = 根进程；`renderer` = `--type=renderer`；`gpu` = `--type=gpu-process`；`utility` = `--type=utility` 或 crashpad-handler；`agent` = `Coax.MockAgent.exe` / 会话 agent；`pty` = `OpenConsole.exe` / `conhost.exe`；其余记 `other`。命令行按参数名精确匹配，匹配失败记 `other` 并写事件。
5. 进程退出后从下一采样点移除；退出事件写入 `events.jsonl`，相位边界内的异常退出判该 cell 无效。

### 3.2 指标定义与公式

`T(t)` 为 t 时刻的进程树；`p` 为树内进程。

| 指标 | 定义 | 单位 / 备注 |
|---|---|---|
| `S_pwsp(t)` | `Σ_{p∈T(t)} PrivateWorkingSetSize_p(t)` | 主指标；单位 MiB（字节 / 1048576）；`PROCESS_MEMORY_COUNTERS_EX2`，单进程读取失败或为 0 记 `NA` |
| `S_priv(t)` | `Σ PrivateUsage_p(t)` | 单位 MiB；私有提交；用于确认 pwsp 结论 |
| `S_ws(t)` | `Σ WorkingSetSize_p(t)` | 单位 MiB；含共享页；诊断 |
| `N_proc(t)` | `|T(t)|` | 进程数；同时报 app-only 进程数 |
| `CPU_core%` | `(Σ_p Δ(user+kernel)_p / Δt) × 100 / 10^7` | 100% = 一个逻辑核；用 `GetProcessTimes` 的 100 ns 计数 |
| `CPU_machine%` | `CPU_core% / ProcessorCount` | 同时报，避免核数口径歧义 |
| `PF_delta` | `Σ_p Δ PageFaultCount_p` | 单位：页次数；总缺页（硬 + 软）；只作旁证 |
| `hardFaults` | WPR ETW `Microsoft-Windows-Kernel-Memory` 硬缺页事件，或性能计数器 `Memory\Pages Input/sec` 的积分 | 单位：页次数；未接入时写 `NA`；不用总缺页推断磁盘抖动 |
| `available` | `GlobalMemoryStatusEx().ullAvailPhys` | 单位 MiB；每次采样记录 |
| `startup_ms` | `t_first_frame − t_process_start` | `t0` 用 QPC + `GetSystemTimePreciseAsFileTime`；首帧用各栈 trace |
| `input_ms` | `t_next_frame − t_input_inject` | 同一台机器的 QPC 跨进程可比；输入注入时间由 harness 记录 |
| `replay_ms` | `t_load_done − t_load_start` | 240 行全部应用 + 一帧提交；同时报 rows/s |
| `frame_ms.p95` | 交互相位内 `MsBetweenPresents` 的最近秩 95% 分位 | 需 PresentMon 有效；无有效 presents 记 `NA` |
| `frame_ms.p99` | 交互相位内 `MsBetweenPresents` 的最近秩 99% 分位 | 同上；与 p95 分开报，避免尾部被中位数掩盖 |
| `frame_ms.p50` | 交互相位内 `MsBetweenPresents` 的中位数 | 用来交叉检查 p95/p99 |
| `fps_med` | `1000 / p50(interval)` | 只作可读摘要 |

补充定义：`window_visible_ms = t_window_visible − t0`（首个顶层窗口可见）；`content_visible_ms = t_content_visible − t0`（首行内容可见）；`rows/s = 已应用行数 / replay_ms × 1000`；动作完成率 = 成功完成动作数 / 20（5 步 × 4 轮）；恢复时间 = `t_restored_frame − t_restore_call`。这些辅助指标不进入 A/B/C 判定。

聚合规则：相位内「峰值」取该 repeat 全部样本的最大值；cell 峰值取 5 次 repeat 的中位数；相位稳态取该 repeat 的样本中位数，再取 5 次 repeat 的中位数。

帧数据的进程归属：Electron 取 browser 根进程，WebView2 取 `msedgewebview2.exe` 中 presents 数最多的 browser 进程，COAX 取根进程；`frames.csv` 的 `pid` 必须与所取进程一致；相位边界用 `events.jsonl` 的 `scroll_start/scroll_end`、`input_dispatch/input_paint` 切分。

百分位定义：对长度 n 的升序数组，`p` 分位取第 `ceil(n×p)` 个（1-based），不插值。相位开始时丢弃前 3 帧；`MsBetweenPresents <= 0` 或 `> 2000` 的行丢弃并记录丢弃数。

示例格（**合成值，不是实测**，单个 repeat 的 P1 相位，用于验证公式可算；cell 结果取 5 次重复的中位数）：

```
cell = N1f / repeat 3 / phase P1
样本 n = 240（250 ms 间隔，60 s）
样本中位：S_pwsp = 412.4 MiB；S_priv = 438.1 MiB；S_ws = 612.0 MiB；N_proc = 1
CPU_core% = 3.2；PF_delta = 12,340；available 中位 = 52,100 MiB
则该 cell 的 P1 结果 = {412.4, 438.1, 612.0, 1, 3.2, 12340, 52100}
```

### 3.3 相位与时间线

| 相位 | 开始 | 结束 | 采样 | 记录 |
|---|---|---|---|---|
| `P0 launch` | 进程创建（t0） | 首帧提交 | 事件 | `startup_ms`、`window_visible_ms`、`content_visible_ms`、首帧来源 |
| `P1 idle` | 首帧后 5 s | 首帧后 65 s（60 s 窗口） | 250 ms | 稳态 pwsp / private / WS、进程数、CPU、可用内存 |
| `P2 load` | fixture 第一行开始应用 | 最后一行应用 + 一帧提交 | 100 ms | `replay_ms`、rows/s、峰值 pwsp / private、GC / 换页事件 |
| `P3 scroll` | 脚本滚动开始 | 10 s 后 | 100 ms | 帧 p50/p95/p99、滚动范围、行容器数（COAX 探针） |
| `P4 input` | 第一次输入注入 | 20 个动作完成（5 步 × 4 轮，每动作 ≤1.5 s、动作间 0.5 s，上限 90 s） | 事件 + 100 ms | 首次输入 / 每次输入延迟、帧 p95、动作完成率 |
| `P5 settle` | 最后动作后 1 s | 30 s 后 | 250 ms | 稳态 pwsp / private、结束后 2 s / 30 s 值、进程数 |
| `P6 minimize`（辅助） | 最小化 | 还原后 10 s | 250 ms | 恢复时间、恢复后 pwsp；只在能自动化的栈上做，单独报 |

T0 只跑 `P0`、`P1`、`P5`；T1 跑 `P0`–`P5`，`P6` 可选。

交互脚本（三栈同一顺序）：

1. 点击右栏 `Files` → `Details` 页签，再切回 `Files`。
2. 滚轮向上 20 格、向下 20 格（每次 60 ms）。
3. 点击第一个代码块的折叠开关，再展开。
4. 点击第一张图片打开灯箱，按 `Esc` 关闭。
5. 在输入框输入 40 个 ASCII 字符，不发送。
6. 重复第 1–5 步 4 轮；每轮记录 `input_ms` 与帧数据。

每个 authored 栈在启动时导出 `targets.json`（控件客户区坐标：右栏页签、第一个代码块折叠按钮、第一张图片、灯箱关闭按钮、输入框），harness 用它注入输入；坐标不硬编码，避免布局差异导致点空。COAX 的坐标从布局树读取；Web 栈从 DOM `getBoundingClientRect()` 读取。字段：`stack`、`window{clientW,clientH,dpi}`、`targets{tabFiles{x,y},tabDetails{x,y},codeToggle{x,y},image{x,y},litboxClose{x,y},input{x,y},scroll{x,y}}`、`generatedAt`。DSH 无该产物时用 UIA 坐标并记 `targetsSource=uia`；定位失败则 `P3` / `P4` 记 `NA`。COAX 额外导出 `targets.json`：`sessionItem{x,y}`（会话列表 `three-stack-v1` 行，从布局树读取）、右栏页签、输入框；列表需滚动时记录 `scroll{x,y}` 与行序，重试 ≤3 次后失败则 `P2` / `P3` / `P4` 记 `NA`。滚动注入用 `targets.scroll{x,y}`，每次 60 ms、共 20 格。

### 3.4 采样、重复与交错

- 每 cell 5 次重复；每次都是全新进程、全新 profile、全新 `CHATACP_HOME`；Electron / WebView2 用全新 `--user-data-dir`；DSH 支持独立 profile 时同样隔离，否则在 `run.json` 标 `isolated=false`。
- 交错顺序：按 cell 列表做 5 轮轮转，奇数轮正序、偶数轮逆序；每轮每个 cell 只出现一次。示例（全局次序）：`N0,E0,W0,N1f,N1v,E1f,W1f,C0,C1,C1n,C1a,C1o,C1r,D0,D1`，下一轮逆序；各阶段只跑自己的子集（Phase 1：`N0,E0,W0`；Phase 2：T1 主矩阵；Phase 3：`C1a,C1o,C1r` 与 `C1` 配对），子集内保持该相对次序。
- 每个 cell 前：杀掉所有目标进程；断言本次 run 之外的 `electron.exe` / `msedgewebview2.exe` / `Coax.Desktop.exe` 计数为 0（全机按映像名枚举；无法关闭的同类进程记入 `environment.json`，并用 `--user-data-dir` 过滤）；可用内存 ≥16 GB；CPU 空闲 <5%；无残留 PresentMon / WPR 会话；冷却 60 s。
- 每个 cell 后：保存原始 CSV / JSON；杀进程；确认没有子进程残留；记录 `available` 与异常事件。
- 无效样本：进程在相位内退出、`pwsp=NA` 的进程占比 >5%、出现 `WerFault.exe`、窗口被遮挡 / 最小化未声明、PresentMon 在帧相位无有效 presents。无效 cell 整轮重跑一次；两次都无效则记 `NA`，并从判定中排除，报告里列出原因。
- 统计：每 cell 取 5 次的中位数、范围、MAD；配对差按重复序号配对（交错保证同一轮环境接近）；bootstrap 10,000 次重采样（固定种子 `0x5EED2026`）给中位数的 95% CI；不丢弃离群点，不做事后截尾。

### 3.5 环境与版本锁定

| 项 | 锁定值 / 做法 | 本会话核实状态 |
|---|---|---|
| OS | Windows 10 专业版 19045（Windows 10 22H2） | 已核实（`Win32_OperatingSystem`） |
| 显示 | 2×2560×1440，约 59 Hz；`AppliedDPI=96`（100%） | 已核实 |
| 电源 | 跑测时切到「高性能」；当前为「平衡」 | 当前值已核实；跑测前需切换 |
| CPU / RAM | i9-13900K；`ProcessorCount=16`；63.64 GB | 已核实 |
| GPU | RTX 4070 驱动 32.0.16.1742；Intel UHD 770 驱动 32.0.101.6129；另有 GameViewer / ToDesk 虚拟显示适配器 | 已核实；虚拟适配器是风险，见 §5.3 |
| .NET | SDK 10.0.300；运行时 10.0.8 | 已核实 |
| Avalonia | 12.1.4 | 已核实（csproj） |
| Avalonia.Controls.WebView | 12.1.2（net10.0，Windows 后端 WebView2） | 已编译并运行（WebView2/Blink 158.0.4370.61），见 §8 |
| WebView2 Runtime | 158.0.4370.61 | 已核实（注册表 + `msedgewebview2.exe` 文件版本） |
| Electron | 41.10.3（Chromium 146.0.7680.216、Node 24.18.0、V8 14.6.202.34） | 版本来自 Cindy `apps/desktop/package.json` 与 Electron releases 元数据；本机已安装 41.10.3 并实测 |
| DSH | 0.2.2-rc.3；Electron 44.7.0（Chromium 152.0.7977.130） | 安装与版本文件已核实；Electron / Chromium 为元数据推断，未运行时核实 |
| Node / npm | v24.14.0 / 11.9.0 | 已核实 |
| PresentMon | `C:\Program Files\NVIDIA Corporation\FrameViewSDK\bin\PresentMon_x64.exe` | 文件存在；非提权运行 `--timed 1` 返回 exit 1，CSV 未生成；需要提权 ETW，见 §5.2 |
| WPR / WPA | `C:\Windows\System32\wpr.exe`；WPA 已安装 | 已核实路径；未运行 |
| COAX 版本 | git commit + `artifacts/.build-stamp-*` + `Coax.Desktop.dll` SHA256 + `runtimeconfig.json` | 每次 run 记录 |

版本记录规则：`run.json` 必须包含每个栈的实际版本（不是计划值）；Electron 用 `process.versions` 自报；WebView2 用 `CoreWebView2Environment.GetAvailableBrowserVersionString()` 或固定文件夹的 exe 版本；COAX 用 `FileVersionInfo` + git commit；DSH 用 exe 版本 + `resources/version`。

### 3.6 原始产物与 schema

目录：`docs/evidence/2026-12-08-three-stack/<runId>/`（`docs/evidence/` 已被 `.gitignore` 忽略；原始产物不入库，分析脚本与最终摘要入库）。`runId = YYYYMMDD-HHmmss-<cell>-r<repeat>`（例 `20261208-100000-E1f-r3`）。

| 文件 | 内容 | 必填字段 |
|---|---|---|
| `run.json` | 一次 cell 的元数据 | `runId,cell,stack,tier,variant,repeat,startWallClock,endWallClock,gitCommit,fixtureVersion,fixtureHash,versions{os,dotnet,avalonia,webview2,electron,chromium,node,dsh},host{cpu,ram,gpu,adapter,dpi,refresh,powerPlan},window{clientW,clientH,dpi,scale},commands,env,sameFixture,validity` |
| `environment.json` | 启动前环境快照 | 进程列表、可用内存、GPU 适配器、显示拓扑、目标进程计数 |
| `tree-samples.csv` | 按采样时刻聚合的树 | `run_id,phase,t_ms,pwsp_sum,private_sum,ws_sum,proc_count,app_pwsp,child_pwsp,cpu_core_pct,cpu_machine_pct,pf_delta,available_mb` |
| `proc-samples.csv` | 逐进程明细 | `run_id,phase,t_ms,pid,name,role,parent_pid,pwsp,private,ws,page_faults,cpu_user_100ns,cpu_kernel_100ns,cmdline_hash,start_time` |
| `events.jsonl` | 相位与事件 | `t_ms,wall,kind,detail`；`kind` ∈ `launch,window_visible,first_frame,load_start,row_applied,load_done,input_dispatch,input_paint,scroll_start,scroll_end,minimize,restore,page_trim,gc_compact,process_exit,invalid` |
| `frames.csv` | PresentMon 原始或抽取帧 | 保留原始列；抽取列 `run_id,pid,process_name,runtime,ms_between_presents,ms_until_render_complete,qpc_time`；缺失可选列写 `NA` |
| `presentmon.log` | PresentMon 控制台输出 / 错误 | 原始文本 |
| `commands.txt` | 实际命令行 | 逐条记录，含环境变量 |
| `results.json` | 分析脚本输出 | 每 cell 的 median / range / MAD / CI、validity、NA 原因、Δ 与判定输入 |
| `hashes.sha256` | 原始文件校验 | 每个原始文件一行 |

`schemaVersion=1`；任何字段变更升版本，旧 run 不参与新分析。

### 3.7 一轮完整运行（独立读者可复述）

以 `E1f` 为例：

1. 生成 / 校验 fixture：`pwsh scripts/bench/new-fixture.ps1 -Version three-stack-v1 -Out docs/evidence/2026-12-08-three-stack/fixture`；核对 `manifest.json` 与 `theme.json` 的 SHA256。
2. 准备环境：切高性能电源；关闭其它 Electron / WebView2 / Coax 实例；确认可用内存 ≥16 GB；按 exe 设置 RTX 4070 高性能偏好。
3. 启动 Electron 并记录 t0：`node_modules\.bin\electron.cmd . --fixture "$fixture" --window 1440x900 --tier T1 --bench-port 17654 --targets "$run\targets.json" --user-data-dir="$run\profile" --disable-extensions --no-first-run --disable-sync --disable-background-networking`；启动包装脚本记录 t0，随后取根 PID。
4. 准备采样命令（暂不启动）：`pwsh scripts/bench/sample-stack.ps1 -RootPid <pid> -Out <run>\tree-samples.csv -ProcOut <run>\proc-samples.csv -IntervalMs 250 -Phase P1`；后续 `P2`、`P3`、`P4` 分别以 `-IntervalMs 100 -Phase P2` / `P3` / `P4` 重启，`P5` 以 `-IntervalMs 250 -Phase P5` 重启。每次重启沿用同一 run 目录，按相位追加。
5. 等待 `events.jsonl` 的 `first_frame` 事件（authored 栈统一在首帧提交时写入；DSH 用窗口首绘时间并记 `frame_source=uia`）；事件后 5 s 启动第 4 步的 `P1` 采样，窗口 60 s。
6. 触发 fixture 载入：authored 栈以 `--bench-port 17654` 启动内置本地服务，`Invoke-RestMethod http://127.0.0.1:17654/load`；COAX 用 UI 自动化在首帧后打开会话列表，点击 `targets.sessionItem` 选择 `three-stack-v1`（不依赖 `--bench-port`；`--load-session` 仅作快速复现，主流程不用）；以 `load_start` 事件为 `P2` 起点，采集 `P2`。
7. `P3` 开始前以提权会话启动 PresentMon（命令见附录 C，`--process_name` 取当前栈根进程）；读取 `targets.json`，按 §3.3 的顺序注入点击 / 滚轮 / 文本；采集 `P3`、`P4`。
8. 进入 `P5` 静置 30 s；停止采样器与 PresentMon（未提权启动时帧指标记 `NA`）。
9. 保存 `run.json`、`environment.json`、`commands.txt`、`targets.json`、`events.jsonl`；生成 `hashes.sha256`；杀进程；确认无残留。
10. 重复 5 次；把 5 次 `results.json` 交给 `scripts/bench/analyze-three-stack.ps1` 汇总。

### 3.8 有效性门槛与 `NA` 规则

| 代码 | 条件 | 处理 |
|---|---|---|
| `V1` | 客户区不是 1440×900（authored 栈）或缩放不是 100% | cell 无效；修正 app / 显示设置后重跑 |
| `V2` | 目标进程树包含非本次 run 的 `electron.exe` / `msedgewebview2.exe` / `Coax.Desktop.exe` | cell 无效；清理后重跑 |
| `V3` | `pwsp` 单进程失败或为 0 的进程占比 >5%，或任一根 / 主要子进程 `NA` | cell 无效；检查权限 / 计数器 |
| `V4` | 相位内出现 `WerFault.exe`、根进程退出、窗口最小化 / 遮挡未声明 | cell 无效；记录事件 |
| `V5` | PresentMon 在帧相位无有效 presents，或 `Runtime` 不是 DXGI / D3D9 | 帧指标 `NA`；不用帧数据做结论 |
| `V6` | 适配器 / 渲染后端与同组其它 cell 不同 | 触发 `M6`；修正 GPU 偏好后重跑 |
| `V7` | 采样器 CPU >1% 单核 | 把间隔调到 200 ms 并记录；仍超则把采样器放到单独进程 / 核 |
| `M1` | 同一 cell 的 pwsp 与 private 方向相反且都超过最小效应量 | 判定进入「测量口径伪差」，见 §4 |

## 4. 归因判定（预注册）

### 4.1 三条证据链

所有 Δ 定义为「左 − 右」，正值表示左边更重 / 更慢。单位：MiB（内存）或 ms / %（性能）。

| 链 | 公式 | 回答 | 备注 |
|---|---|---|---|
| A（框架） | `A_e = N1f − E1f`；`A_w = N1f − W1f`；`A_priv_e = N1f_priv − E1f_priv`；`A_priv_w = N1f_priv − W1f_priv` | 同一布局、同一内容、全部物化时，Avalonia 原生是否比 Web 栈更重 | 用 `P1` 稳态中位数；A 为正表示原生更重 |
| B（架构） | `B = C1n − N1v`；`B_priv = C1n_priv − N1v_priv`；另报 `B_f = C1n − N1f`、`B_tree vs app-only` | COAX 产品（关闭换页 / 压缩）是否比同布局最小 Avalonia 工作台更重 | `C1n` 与 `N1v` 都是 12 行窗口，排除虚拟化差异 |
| C（COAX 内部） | `C_guard = C1n − C1`；`C_art = C1a − C1`；`C_overlay = C1o − C1`；`C_rows = C1r − C1`；各自同时算 pwsp / private | 差额中有多少来自 MemoryGuard、艺术层 / 浮层、行窗口 | `C_guard` 为正表示 MemoryGuard 把 pwsp 压低；`C_art` / `C_overlay` / `C_rows` 为正表示关闭 / 预装载 / 增加后更重 |
| 残差 | `B_res = B − (C_guard + C_art + C_overlay + C_rows)` | 扣掉四个可配置项后的核心架构成本 | 若 `B_res` 仍 ≥ 阈值，归核心架构；否则归具体旋钮 |

- 所有链都用 `P1`（空闲稳态）与 `P5`（settle）两个相位的中位数各算一次；两相位结论必须一致。若不一致，以 `P5` 为主（更接近用户停留态），并把差异写进报告。
- `B_tree` 与 `B_app`：主指标是 tree；同时报 app-only。若 `B_tree ≥ E` 而 `B_app < E`，结论仍归「COAX 架构」，子归因写「agent / ConPTY 进程模型」；若 `B_app ≥ E`，子归因写「UI / 会话运行时」。
- A 链的 `N1f` / `E1f` / `W1f` 都是全部物化；`N1v` 只用于 B 链和虚拟化差 `N1f − N1v`。

### 4.2 噪声带与最小效应量（数值预注册）

- 每个 cell 的重复内离散度：`MAD_cell = median(|x_i − median(x)|)`，`i=1..5`。
- 汇总噪声：`MAD_pooled = median(所有参与判定的 cell 的 MAD_cell)`；`N = max(16 MiB, 2 × MAD_pooled)`。
- 主效应阈值：`E = max(32 MiB, 2 × N)`；确认指标阈值 `E_priv = max(32 MiB, 2 × MAD_priv_pooled)`，其中 `MAD_priv_pooled = median(所有参与判定的 cell 的 private MAD_cell)`。
- 性能阈值的 baseline 统一取 `N1f` 同相位的 5 次中位数：启动取 `startup_ms`，首次输入取 `input_ms`，回放取 `replay_ms`，帧取 `frame_ms.p95`，CPU 取 `CPU_core%`。
- 性能阈值：
  - 启动：`E_start = max(150 ms, 10% × baseline)`。
  - 首次输入：`E_input = max(10 ms, 20% × baseline)`。
  - 回放：`E_replay = max(0.5 s, 10% × baseline)`。
  - 帧 p95/p99：`E_frame = max(2.0 ms, 20% × baseline)`。
  - CPU：`E_cpu = max(3 个百分点单核, 15% × baseline)`。
- 一个 Δ 只有同时满足以下三条才算「真实」：
  1. `|Δ| ≥ E`（性能用各自的 E）。
  2. `|Δ| ≥ 2 × N`（性能用重复间 MAD）。
  3. 配对 bootstrap 95% CI 不跨 0，且 5 次重复中至少 4 次方向一致。
- 噪声带冻结：Phase 1 的 T0 试点（N0 / E0 / W0）+ `N1f` 先跑 5 次，算出 `N` 与 `E`，写入 `ab-plan.md` 并锁定；全矩阵若观测到更大的 MAD，只允许把 `E` 调高（更保守），不允许调低。若 `MAD_pooled > 32 MiB` 或 `N > 64 MiB`，跨栈排序视为不稳定，直接进入「测量口径伪差」分支，除非效应 >2N 且可重复。

### 4.3 判定表（唯一映射）

判定按以下顺序执行，命中即停；这保证四个人工构造的差值模式各得到唯一结论。表中的 Δ 都指已通过 §4.2 三条真实性判定（`|Δ| ≥ E`、`|Δ| ≥ 2 × N`、配对 CI 不跨 0 且 5 次中至少 4 次同向）的值；未通过的按 0 处理。每个条件先按 `P1` 计算；`P1` 与 `P5` 不一致时按 §4.1 用 `P5` 复算，复算仍不满足即视为不满足。

| 顺序 | 条件（全部满足） | 结论 | 说明 |
|---|---|---|---|
| 0 | 任一 `M` 条件成立（§4.4） | **测量口径伪差** | 先排除口径问题；不再看 A/B/C |
| 1 | `A_e ≥ E` 且 `A_w ≥ E` 且 `B ≥ E`（pwsp 与 private 都确认） | **两者兼有** | 框架与架构都超过阈值 |
| 2 | `A_e ≥ E` 且 `A_w ≥ E` 且 `B < E` 且 `|C_guard|,|C_art|,|C_overlay|,|C_rows| < E` | **Avalonia 框架 / 控件栈** | 最小原生工作台已经接近 COAX；原生对 Web 的差是主因 |
| 3 | `B ≥ E` 且（`A_e < E` 或 `A_w < E`） | **COAX 架构** | 原生与 Web 接近，COAX 比最小原生更重；按 `C_*` 给出子归因 |
| 4 | 以上都不满足 | **测量口径伪差**（含「效应低于最小效应量，前提不成立」） | 没有可判定的差异；不能声称任何一方 |

补充约束：

- 第 2 / 3 条要求 `A_priv` / `B_priv` 与 pwsp 同向且 ≥ `E_priv`；否则降级为「测量口径伪差（未确认）」。`C_guard` 用 Phase 2 的 `C1n` 与 `C1` 配对；`C_art` / `C_overlay` / `C_rows` 用 Phase 3 同批的 `C1` 作右值。
- 第 1 条要求 A 与 B 各自独立成立；若 A 与 B 指向同一底层原因（例如都由虚拟化差解释），报告写成「单一原因、两条链重复」，不写成「两者兼有」。
- 第 3 条的子归因优先级：`C_rows` → `C_art` → `C_overlay` → `C_guard` → `B_res`（核心架构）。每一档只有当 `|C| ≥ E` 才写入结论；否则写「未检出该旋钮贡献」。
- `C_guard` 只影响 pwsp 时（private 不变），报告写「MemoryGuard 换页压缩了 pwsp，未降低私有提交」；这不是架构收益，也不是框架收益。

### 4.4 `M` 条件（测量口径伪差）

| 代码 | 观测 | 含义 |
|---|---|---|
| `M1` | 同一对 cell 的 pwsp Δ 与 private Δ 方向相反，且两者都 ≥ 各自 E | 两个主指标互相矛盾；不能判定 |
| `M2` | 逆序重复（偶数轮）把关键 Δ（`A_e`、`A_w`、`B`、`C_rows`）的符号翻转 | 顺序 / 热机 / 缓存导致 |
| `M3` | 同 cell 重复内 `MAD > E/2` | 噪声大于效应 |
| `M4` | 进程树归属变化（tree vs app-only）把 B 的符号翻转，且差额不是已声明的 agent/ConPTY 子归因 | 归属规则不稳定 |
| `M5` | 除 `C1n`/`C1` 外的任一 cell 对，pwsp 差 ≥ E 而 private 差 < E/2，且 `events.jsonl` 未记录对应的 `page_trim` / `gc_compact` | 未声明的换页 / 工作集裁剪伪装成收益；`C1n`/`C1` 的同类差按 §4.7 记为 `C_guard`，不触发 M5 |
| `M6` | 适配器 / 渲染后端 / Chromium runtime 与同组其它 cell 不同 | 渲染口径混杂 |
| `M7` | 首帧 / 输入 / 帧指标只有单次 repeat 有效，其余 `NA` | 事件探针不稳定 |

### 4.5 四个人工构造模式的判定演练（合成数字）

设 `E = 32`、`E_priv = 32`、`N = 16`；所有数字均为 MiB，标注「合成」，用于验证判定表。

| 模式 | A_e | A_w | A_priv_e | A_priv_w | B | B_priv | C_guard | C_art | C_overlay | C_rows | 命中顺序 | 结论 |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|---|
| F：仅框架差 | +58 | +61 | +45 | +48 | +9 | +6 | +4 | +2 | 0 | +7 | 0 否 → 1 否（B<32）→ 2 是 | **Avalonia 框架 / 控件栈** |
| A：仅架构差 | +7 | −3 | +5 | −4 | +74 | +69 | +6 | +5 | 0 | +38 | 0 否 → 1 否（A<32）→ 2 否（B≥32）→ 3 是 | **COAX 架构**（行窗口贡献 38，核心残差 25） |
| FA：两者兼有 | +49 | +53 | +41 | +44 | +71 | +66 | +19 | +21 | 0 | +33 | 0 否 → 1 是 | **两者兼有** |
| M：口径伪差 | +55 | +52 | −38 | −41 | +8 | +4 | +3 | +1 | 0 | +5 | 0 是（M1：pwsp 与 private 反向） | **测量口径伪差** |

演练结论：

- F：A 两栈一致（|61−58|=3 < N=16），B 在噪声内，C 都低于 E；框架结论唯一。
- A：A 两栈都低于 E（|7|、|−3|），B 高；C_rows 单独 ≥ E，说明架构差主要来自行窗口；核心残差 74−38−6−0−5=25 < E，子归因写「行窗口」，不写「核心架构」。
- FA：A 与 B 都 ≥ E，且 C 也各自 ≥ E；两个结论都成立，按顺序 1 取「两者兼有」。
- M：pwsp 显示原生更重，private 显示原生更轻，方向相反且都超过 E；按 M1 先判口径伪差，不能得出框架结论。

### 4.6 每个分支的可推翻观测

| 结论 | 支持观测 | 可推翻它的观测 |
|---|---|---|
| Avalonia 框架 / 控件栈 | A_e、A_w 都 ≥ E 且互相在 N 内一致；A_priv 同向；B < E；C 四项都 < E；`|N1v − C1n| < E` | `A_priv` 低于 E 或方向相反（M1）；A_e 与 A_w 差 > N（引擎 / 宿主差异）；`N1f − N1v` 解释大部分 A（说明是「全部物化」而非框架地板）；`N1v` 远低于 COAX（说明 COAX 架构另有成本） |
| COAX 架构 | B ≥ E；B_priv 同向；A 至少一栈 < E；C 中至少一项 ≥ E 或 B_res ≥ E；tree 与 app-only 的差额可解释 | B 在 private 上消失（B ≥ E 而 B_priv < E_priv）；B_app 与 B_tree 符号翻转（M4）；`C_rows + C_art + C_overlay + C_guard` 已解释全部 B 且 B_res < E（子归因到旋钮，不是核心架构）；`N1v` 比 COAX 更重（COAX 架构反而更省） |
| 两者兼有 | A 与 B 都 ≥ E；各自 private 确认；A 与 B 的底层原因可区分（如 A 由样式图、B 由行模型解释） | 任一链的 private 不确认；A 与 B 指向同一原因（写「单一原因」）；A 或 B 只在 pwsp 上成立 |
| 测量口径伪差 | 任一 M1–M7；或所有 Δ < E；或噪声 > 效应 | 所有 M 条件都不成立，且 A/B 在 pwsp 与 private 上同向、跨重复稳定；此时不得再用「伪差」兜底 |

### 4.7 COAX 内部对照如何进入判定

1. 先跑 `C1`（产品默认）与 `C1n`（换页 + 压缩关闭）。`C_guard` 的 pwsp 差若 ≥ E 而 private 差 < E，写「换页 / 压缩只改变工作集，不改变私有提交」；B 链用 `C1n`，避免把换页当成架构收益。
2. 跑 `C1a`（艺术层 / 模糊 / 壁纸关闭）。`C_art` ≥ E 时，架构结论必须把该差额单列；否则写「背景层未检出贡献」。
3. 跑 `C1o`（启动后依次打开并关闭命令面板 / 设置 / 历史 / 快捷键 / 四个锚定弹层）。`C_overlay` ≥ E 时，架构结论必须写「浮层按需装载 / 常驻」；若关闭后对象仍常驻并显著抬高占用，这一项是架构成本的直接证据。
4. 跑 `C1r`（行窗口 24）。`C_rows` ≥ E 时，架构结论必须写「行窗口 / 虚拟化策略」；若 `C_rows` 解释 B 的绝大部分，核心架构残差 `B_res` 可能低于阈值，结论应写成「行窗口策略」而不是「核心架构」。
5. 四项都没有 ≥ E 的贡献，且 B_res ≥ E，才写「核心架构（会话运行时 / 样式图 / 进程模型）」。

### 4.8 预注册与冻结

- Phase 1 结束前写 `docs/evidence/2026-12-08-three-stack/ab-plan.md`：fixture hash、版本表、cell 列表、重复数、交错顺序、`N` / `E` 数值、分析脚本 SHA256、判定表。写入后不再改阈值；任何变更追加到 `deviations.md`，并说明对结论的影响。
- 分析脚本只读原始 CSV / JSON，不手工改数；输出 `results.json` 与 `summary.md`；脚本 hash 写入 `run.json`。
- 结果文档必须逐条引用原始文件与行号；没有原始文件的数字不进入结论。

## 5. 可行性与前置

### 5.1 已核实可用

| 项 | 证据 | 结论 |
|---|---|---|
| Node / npm | `node v24.14.0`、`npm 11.9.0` | Electron 样例可构建；需联网下载 Electron 41.10.3 |
| .NET SDK / 运行时 | SDK 10.0.300；运行时 10.0.8 | Avalonia 12.1.4 / net10.0 可用 |
| Avalonia 12.1.4 | `Coax.Desktop.csproj` | 当前产品已在用 |
| Avalonia.Controls.WebView 12.1.2 | NuGet 元数据：net10.0、依赖 Avalonia 12.0.0；Windows 后端为 WebView2 | NuGet 元数据已核实；运行未验证（见 §5.2），Phase 1 必须做加载冒烟 |
| WebView2 Runtime 158.0.4370.61 | 注册表 `pv` + `msedgewebview2.exe` 文件版本 | 可用；用 `WEBVIEW2_BROWSER_EXECUTABLE_FOLDER` 锁定 |
| DSH 0.2.2-rc.3 | `%LOCALAPPDATA%\Programs\DeepSeek Harness`；exe 版本；`resources/version=44.7.0` | 可作参照；未测内存 |
| PresentMon 二进制 | NVIDIA FrameViewSDK 路径存在 | 非提权运行失败；需要提权会话 |
| WPR / WPA | `wpr.exe` 与 WPA 路径存在 | ETW 备用方案存在；需要提权 |

### 5.2 缺失 / 未核实的前置

| 项 | 现状 | 影响 | 处理 |
|---|---|---|---|
| `COAX_MEM_NO_PAGE` / `COAX_MEM_NO_COMPACT` | 源码中不存在；当前只有 `COAX_MEM_EMERGENCY_PAGE` 等 | 无法做公平的 `C1n` | Phase 0 加两个诊断开关：`Start()` 时读取，分别让 `MaybePage` / `MaybeCompactWhenIdle` 直接返回；默认值不变；加单测 |
| `COAX_AB_PREINFLATE_OVERLAYS` / 浮层预装载 | 源码中不存在 | `C1o` 无法在不点 UI 的情况下复现 | Phase 0 加诊断开关：启动后预装载八个浮层，关闭后保留对象；默认关闭。若不实现，则用 UI 自动化逐个打开关闭并记录坐标与次数 |
| Electron 41.10.3 | 已安装并锁定版本（`package-lock.json`） | 无 | `E0` / `E1f` 已实测，见 §8 |
| WebView2 控件在 Avalonia 12 上的运行 | 已加载并实测（WebView2/Blink 158.0.4370.61） | 无；必须显式设置 `UserDataFolder` | 已实现，见 §8.1、§8.5 |
| DSH 是否能载入 fixture | 未核实 | D1 可能只能作 reference-only | Phase 1 试导入；不能则记录实际内容量，`sameFixture=false` |
| PresentMon 非提权 | `--timed 1` exit 1，无 CSV | 帧 p95/p99 可能缺失 | Phase 1 用提权会话试一次；失败则用 app 内 `bench.frame` 探针，指标改名 `frame.composition`，并声明不与 DXGI presents 直接比较 |
| 可见桌面 GPU 跑测许可 | 本会话未获许可 | 只能得到隐藏桌面 / 软件渲染结论 | Phase 1 先跑隐藏桌面；GPU / 帧结论需要用户明确批准后在可见桌面补测，否则标「未验证」 |
| GPU 适配器统一 | 本机有 RTX 4070、UHD 770 和两个虚拟显示适配器 | 跨栈适配器不同会污染结论 | 按 exe 设置高性能 GPU 偏好；每次 run 记录适配器；不同即 `M6` |
| 电源计划 | 当前「平衡」 | CPU / 帧波动 | 跑测前切「高性能」，写入 `run.json` |

### 5.3 风险与缓解

| 风险 | 影响 | 缓解 |
|---|---|---|
| 隐藏桌面下 Avalonia 落 WARP，Chromium 可能改走软件合成 | 跨栈差异与渲染后端混淆 | 先做「软件渲染同口径」结论；GPU 结论另开可见桌面会话；记录模块 / runtime |
| 多 GPU + 虚拟显示适配器 | 同一 cell 在不同 repeat 落到不同适配器 | 设置 per-exe GPU 偏好；每次采样记录 adapter；`M6` 无效 |
| 原生控件与 DOM 无法逐元素等价 | 残差可能接近被测效应 | 两档负载（T0/T1）+ 固定行高 + 同字体；把残差列入限制；用 `N1f/N1v` 拆虚拟化 |
| Electron / WebView2 引擎版本不同 | 版本差被误算到 Avalonia | 锁定版本；可选 Electron 44.7.0 敏感性；版本差单列 |
| COAX 换页把 pwsp 压到 4 MB | 反向结论 | 主 B 链用 `C1n`；同时报 private；`C_guard` 单列 |
| 进程树归属不稳定 | tree 与 app-only 翻转 | 统一树枚举 + user-data-dir 并集；记录包含 / 排除；`M4` |
| DSH 内容不可控 | 参照不等价 | `sameFixture` 标志；不等价时只作订单级参照，不参与 Δ |
| 采样器开销 | 污染被测进程 | 200 ms 回退；采样器单独进程；记录开销 |
| 网络 / 额度 | Electron 下载、DSH 登录 | 只用本地 fixture；Electron 离线安装包可提前缓存；DSH 不登录也能测 T0 |

### 5.4 工作量与机器时间

| 阶段 | 工作 | 人日 | 机器时间 |
|---|---|---:|---:|
| Phase 0 | 诊断开关、fixture 生成器 / 校验、采样器、分析脚本、runbook、阈值预注册 | 1.0 | 0.5 h |
| Phase 1 | 三套样例（Avalonia 最小 / Electron / WebView2）+ T0/T1 冒烟；WebView2 加载验证；Electron 安装；进程树验证；T0 试点 + 一个 T1 cell 各 5 次并冻结 N/E | 1.0–1.5 | 2 h |
| Phase 2 | T1 主矩阵 + T0 参照（N1f / N1v / E1f / W1f / C0 / C1 / C1n / D0 / D1）5 次交错 | 0.5 | 4–5 h |
| Phase 3 | C 链变体（C1 与 C1a / C1o / C1r 同批）、DSH D1 补测、分析、结果文档 | 0.5 | 1.5 h |
| 合计 | | **3.0–3.5 人日** | **8–10 h** |

机器时间按 15 个 core cell（`C1` 在 Phase 2 与 Phase 3 各 5 次，共 16 个批次）× 5 次 × ~140 s ≈ 3.1 h，加变体 / DSH / 冷却 / 重跑，落在 8–10 h。

### 5.5 完成判据

- `ab-plan.md` 在 T1 前落盘，包含 fixture hash、版本表、cell 列表、重复数、交错顺序、`N` / `E`、分析脚本 hash。
- 每个 core cell 至少有 5 次原始产物，有效次数 ≥4；记 `NA` 的 cell 不超过 1 个，且报告写明它对结论的影响；`results.json` 可由脚本从原始文件重建；`hashes.sha256` 校验通过。
- 判定表四个人工模式各得到唯一结论（§4.5），且实际数据的判定路径能复现。
- A/B/C 三条链都给出数值、置信区间、有效性和 NA 原因；每个结论都列出可推翻观测。
- 结果文档明确区分「已核实」「未验证」「受环境限制」，不把软件渲染结论写成真机 GPU 结论。
- 若 WebView2 或 Electron 样例无法运行，报告必须写明缺失的一栈及其对结论的影响，不能用两栈冒充三栈。

2026-12-08 更新：Electron 与 WebView2 两行已更新为实测状态；实现与数字见 §8。

## 6. 分阶段执行计划

| 阶段 | 交付物 | 退出条件 | 依赖 |
|---|---|---|---|
| Phase 0：仪表与冻结 | `COAX_MEM_NO_PAGE` / `COAX_MEM_NO_COMPACT` 补丁 + 单测；`scripts/bench/new-fixture.ps1`；`export-theme.ps1`；`sample-stack.ps1`；`run-presentmon.ps1`；`analyze-three-stack.ps1`；`runbook.md`；`ab-plan.md`（字段与判定表预填，N/E 待 Phase 1 冻结） | fixture hash 稳定；采样器能同时读 pwsp / private / WS / CPU / PF；分析脚本能从合成 CSV 产出 `results.json` | 无 |
| Phase 1：空壳试点 | N0 / E0 / W0 三套空壳；三栈启动 / 首帧 / 空壳 5 次 | 三套都能在 1440×900、100% 缩放下启动；进程树归属正确；WebView2 控件加载成功（或回退方案确定）；Electron 安装完成；T0 试点 + 一个 T1 cell 各 5 次完成，N/E 算出并写入 `ab-plan.md` | Phase 0 |
| Phase 2：T1 主矩阵 + T0 参照 | N1f / N1v / E1f / W1f / C0 / C1 / C1n / D0 / D1 各 5 次（C0 / D0 仍只跑 P0 / P1 / P5） | 每个 cell 至少 4 次有效；NA cell ≤1 并记录影响；N/E 按 Phase 1 冻结值执行；交错顺序执行；原始产物齐全 | Phase 1；用户批准可见桌面（仅 GPU / 帧部分） |
| Phase 3：C 链与判定 | C1 与 C1a / C1o / C1r 各 5 次（同批配对）；`results.json`、`summary.md`、判定表、可推翻观测、未验证清单 | §5.5 全部满足；判定唯一；结论与原始数据可追溯 | Phase 2 |

执行状态（2026-12-08）：Phase 0、Phase 1 完成；Phase 2 只执行 `N0` / `N1f` / `E0` / `E1f` / `W0` / `W1f` 六格各 3 次，`N1v` 与 `C` / `D` 系列未执行；Phase 3 未执行。偏差见 §8.5。

## 7. 未验证项与环境限制

- 本轮只产出 `P1` 稳态的 pwsp / private / WS / CPU 与进程数；`P2`–`P6` 性能相位未测，见 §8.5。
- WebView2 控件已在 Avalonia 12.1.4 / net10.0 上加载并实测（WebView2/Blink 158.0.4370.61）；必须显式设置 `UserDataFolder`，否则默认落在 `dotnet.exe` 目录并触发 `E_ACCESSDENIED`。
- Electron 41.10.3 已安装并实测；每次 run 的 `events.jsonl` 记录 Chromium 146.0.7680.216。
- DSH 的 Electron 44.7.0 / Chromium 152.0.7977.130 来自 `resources/version` 与 Electron releases 元数据，未运行时核实；DSH 能否载入 fixture 未验证。
- 可见桌面 GPU 跑测未获许可；隐藏桌面下 Avalonia 可能落 WARP，Chromium 可能走软件合成；GPU 结论只能标「未验证」。
- PresentMon 非提权运行失败（exit 1，无 CSV）；帧 p95/p99 需要提权 ETW，是否可用未验证。
- 本机有 RTX 4070、Intel UHD 770 和两个虚拟显示适配器；适配器选择未统一验证。
- 硬缺页无可靠数据源，`hardFaults=NA`；总缺页只作旁证。
- `docs/evidence/` 不入库；原始产物会随 scratch / 证据目录清理，最终只保留可重建脚本与摘要。
- 旧文档 `2026-12-03-memory.md` 的 `Program.cs:488` 固定 Software 与当前源码不一致；当前实际后端未启动确认。
- 24,042 行真实会话的回放条数与文件行数不是 1:1；fixture 的 240 行是设计值，不是历史会话的复刻。

## 8. 实测结果（2026-12-08）

### 8.1 环境与版本

| 项 | 值 | 来源 |
|---|---|---|
| 宿主 | Windows x64，客户区 1440×900，96 DPI（100%）；隐藏桌面，软件渲染 | `run.json` `renderMode` |
| Avalonia | 12.1.4；.NET SDK 10.0.300 | `run.json` |
| Electron | 41.10.3（Chromium 146.0.7680.216） | `run.json` `electron`；`events.jsonl` `launch.detail` |
| WebView2 | 158.0.4370.61（`EmbeddedBrowserWebView.dll`） | `run.json` `webview2Runtime` |
| fixture | `three-stack-v1`，`manifest.json` SHA256 `3e731c9135575afb7b7927260a21c7fb13bc1e9df74d889c88c09272774d7084` | `run.json` `fixtureManifestSha256` |
| 采样 | 每次 30 s、250 ms 间隔、预热 10 s；3 次重复按 `((repeat−1)×2) mod 6` 旋转顺序，重复间冷却 30 s；采样器排除自身 pwsh 及其祖先进程 | `run.json`、`run-matrix.ps1`、`sample-stack.ps1` |

实现位置：`desktop/bench/Coax.Bench.Native`（原生）、`desktop/bench/coax-bench-electron`（Electron）、`desktop/bench/Coax.Bench.WebView2`（Avalonia + WebView2）；Electron 与 WebView2 共用 `desktop/bench/web` 的同一份 HTML/CSS/JS；fixture 由 `desktop/bench/new-fixture.ps1` 以固定种子 `20261208` 生成。Electron 版本取 exe 文件版本，因为 GUI 子系统的 `--version` 不回传 stdout。AOT 变体由同一 csproj 以 `-p:PublishAot=true` 发布（`TrimMode=full`，win-x64），JSON 走源生成上下文、事件用 `Utf8JsonWriter` 手写；IL 与 AOT 共用同一份代码。报告完成后三套样例的源码已按收口清理删除（见 §8.6），此处路径仅作记录。

### 8.2 界面与逻辑一致性验收

`desktop/bench/run-parity.ps1` 对每栈 × T0/T1 各启动两次，比较归一化布局描述（同栈两次允许 0.5 px，native 与 DOM 栈之间允许 2.0 px）：

| 指标 | T0 | T1（三栈一致） |
|---|---|---|
| 行数 | 0 | 240 |
| 图片数 | 0 | 8 |
| 面板宽 | 336 / 376 / 720 | 336 / 376 / 720 |
| 滚动范围 | 836 | 25,596 |
| 字号 | 13 | 13 |
| 窗口 / DPI | 1440×900 / 96 | 1440×900 / 96 |

T1 的逐类行高在三栈一致：user / assistant 72、code 240、tool 160、image 320、notice 28、file 56、error 96。5 步交互（切 Files / Details 页签、滚动会话区、折叠 / 展开首个代码块、开 / 关图片灯箱、输入 40 个 ASCII 字符）在每栈 5/5 成功，终态同为 `Tab=Files, CodeCollapsed=false, LightboxOpen=false, InputLength=40, ScrollTop=0`。脚本结论：`PASS: layout descriptors stable and consistent; interaction outcomes agree.`

### 8.3 六格结果（P1 稳态）

| cell | 栈 | tier | pwsp 中位 | MAD | private 中位 | WS 中位 | CPU 单核 % | 进程数 | 样本 |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|
| N0 | Avalonia 原生 | T0 | 60,125,184（57.3 MiB） | 0.19 MiB | 137,142,272（130.8 MiB） | 155,000,832（147.8 MiB） | 0.000 | 2 | 236 |
| N1f | Avalonia 原生 | T1 | 126,308,352（120.5 MiB） | 0.37 MiB | 209,285,120（199.6 MiB） | 224,796,672（214.4 MiB） | 0.000 | 2 | 232 |
| E0 | Electron | T0 | 93,634,560（89.3 MiB） | 1.48 MiB | 192,589,824（183.7 MiB） | 320,294,912（305.5 MiB） | 0.000 | 4 | 227 |
| E1f | Electron | T1 | 110,698,496（105.6 MiB） | 1.11 MiB | 217,534,464（207.5 MiB） | 341,225,472（325.4 MiB） | 0.000 | 4 | 230 |
| W0 | Avalonia+WebView2 | T0 | 139,325,440（132.9 MiB） | 1.66 MiB | 322,461,696（307.5 MiB） | 479,068,160（456.9 MiB） | 0.000 | 8 | 230 |
| W1f | Avalonia+WebView2 | T1 | 161,923,072（154.4 MiB） | 1.12 MiB | 349,532,160（333.3 MiB） | 515,129,344（491.3 MiB） | 0.000 | 8 | 228 |

口径：中位是 3 次 run 中位数的中位数；MAD 是 3 个 run 中位数相对其中位数的中位绝对偏差；CPU 为树内全部进程合计的单核百分比；进程数为采样期内树的最大进程数。原值见 `results.json`。

P1 是预热 10 s 后的空闲稳态，六格 CPU 中位都是 0.000 单核，偶发尖峰最大 42.9%（E1f）；CPU 数据不作跨栈性能结论。

### 8.4 A 链判定

噪声带按 §4.2 计算（参与判定的六格 `MAD_cell` 的池化中位）：`MAD_pooled = 1.11 MiB`，`N = max(16 MiB, 2 × 1.11) = 16 MiB`，`E = max(32 MiB, 2 × 16) = 32 MiB`；`MAD_priv_pooled = 1.01 MiB`，`E_priv = 32 MiB`。

| 链 | 值 | 阈值 | 判定 |
|---|---:|---:|---|
| `A_e = N1f − E1f`（pwsp） | +14.9 MiB | 32 MiB | 未达阈值；3/3 次重复方向一致（原生更重） |
| `A_w = N1f − W1f`（pwsp） | −34.0 MiB | 32 MiB | 达阈值；3/3 次重复方向一致（原生更轻） |
| `A_priv_e` | −7.9 MiB | 32 MiB | 未达阈值 |
| `A_priv_w` | −133.8 MiB | 32 MiB | 达阈值，与 `A_w` 同向 |

按 §4.3 的顺序判定：第 1 / 2 行要求 `A_e` 与 `A_w` 都 ≥ `E`，本轮 `A_e` 未达；第 3 行要求 `B ≥ E`，B 链本轮未测；命中第 4 行（第 1–3 行的条件组合都不成立）。能写的事实分两层：Avalonia 原生与 Electron 在 240 行规模上不可区分（差 14.9 MiB < 32 MiB）；Avalonia 原生比 Avalonia+WebView2 轻 34.0 MiB pwsp / 133.8 MiB private，这一对超过阈值并在 3/3 次重复中同向。

可分辨的差在框架地板与内容物化两端：

| 对比 | Δ pwsp | 是否 ≥ E |
|---|---:|---|
| `E0 − N0` | +32.0 MiB | 否（32.0 MiB，低于阈值 0.04 MiB） |
| `W0 − N0` | +75.5 MiB | 是 |
| `W0 − E0` | +43.6 MiB | 是 |
| `N1f − N0`（同栈增量） | +63.1 MiB | 是 |
| `E1f − E0`（同栈增量） | +16.3 MiB | 否 |
| `W1f − W0`（同栈增量） | +21.6 MiB | 否 |

Avalonia 原生空壳地板最低；把 240 行内容全部物化后，原生增加 63.1 MiB，是 Electron 的 3.9 倍、Avalonia+WebView2 的 2.9 倍。到 T1，原生比 Electron 重 14.9 MiB（不可判定），比 Avalonia+WebView2 轻 34.0 MiB。三栈数据支持的具体说法是「空壳地板原生最低、内容物化的每行成本原生最高、240 行时原生与 Electron 无法区分、Avalonia+WebView2 最重」；笼统的「Avalonia 本身更省 / 更费内存」不在本轮证据范围内。

### 8.5 局限

- 重复数 3（预注册 5）；只跑 `P1` 稳态，未跑 `P5` settle，也未跑 `P2` 启动 / `P3` 首次输入 / `P4` 回放 / `P6` 帧相位。
- 隐藏桌面软件渲染：Avalonia 走 WARP，Chromium 走软件合成；无 GPU 与帧指标，不能外推到可见桌面 GPU 路径。
- 噪声带 `N` / `E` 在跑测后计算，未按 §4.8 在 Phase 1 冻结。结论不依赖冻结时点：`E` 的下限 32 MiB 由规则给定，与观测 MAD 无关。
- 首轮矩阵把采样 pwsh 计入每格（约 +93 MiB、+1 进程），`sample-stack.ps1` 已排除采样器自身及其祖先；§8 所有数字来自修正后的重跑。首轮还暴露了 MAD 辅助函数的变量名错误（`$deviation` / `$deviations`），已在重跑前修复。
- COAX 全量 `C0` / `C1`、内部对照 `C1n` / `C1a` / `C1o` / `C1r`、DSH `D0` / `D1` 未运行；B / C 链缺失，本文不能给出「架构 vs 框架」的最终比例。
- Avalonia+WebView2 的窗口截图取不到：`RenderTargetBitmap` 与 `PrintWindow` 都拿不到子 HWND 的合成表面，输出为空白。原生与 Electron 的 T1 截图可读；W 栈的位置与交互状态由 DOM 描述符和 `InvokeScript` 结果取证。
- AOT 复测与 IL 主批次分开执行（相隔约 1 小时）；AOT 二进制为单进程、无 `dotnet` 主机，pwsp / private 的差低于 32 MiB 阈值，WS 的差高于阈值。未测启动时间。
- 三栈字体栅格化路径不同（Skia vs Blink），字形缓存与亚像素开销计入各自 pwsp，本轮无法分离。
- 图片按 `object-fit: fill` / `Stretch.Fill` 统一到 344×280，原生与 DOM 的缩放插值实现不同，属声明的渲染差异，不计入布局不一致。

### 8.6 复现与证据

- 证据根 `docs/evidence/2026-12-08-three-stack/`（`.gitignore` 第 36 行排除 `docs/evidence/`，不入库）。每格 `<cell>/<repeat>/` 含 `tree-samples.csv`、`proc-samples.csv`、`run.json`、`events.jsonl`；汇总为 `results.json` 与 `matrix-summary.csv`。
- 完整性：分析器逐行核对 1,383 条 tree 样本的 `pwsp_sum` / `private_sum` / `ws_sum` / `proc_count` 与进程明细之和，`violations=0`。独立脚本用同一估计量从原始 CSV 复算六格中位，六格与 `results.json` 的偏差都是 0 字节。
- AOT 证据：`docs/evidence/2026-12-08-three-stack-aot/`（`N0`、`N1f` 各 3 次 + `results.json` + `matrix-summary.csv`）。构建 `dotnet publish desktop/bench/Coax.Bench.Native -c Release -r win-x64 -p:PublishAot=true`；运行 `run-matrix.ps1 -OnlyCells N0,N1f -NativeExe <publish>\Coax.Bench.Native.exe`。
- 收口清理：两个证据目录、三套样例的源码与构建产物（`bin`、`obj`、`node_modules`）已在报告完成后删除（2026-12-08）；上列路径指取证时的位置，复现需按 §6 的描述重建样例后执行本节命令。
- 复现命令：

```powershell
dotnet build desktop/bench/Coax.Bench.Native -c Release
dotnet build desktop/bench/Coax.Bench.WebView2 -c Release
Push-Location desktop/bench/coax-bench-electron; npm ci; Pop-Location
pwsh desktop/bench/new-fixture.ps1 -Out desktop/bench/fixture/three-stack-v1
pwsh desktop/bench/run-parity.ps1
pwsh desktop/bench/run-matrix.ps1 -Out docs/evidence/2026-12-08-three-stack -Repeats 3 -SampleSeconds 30 -CooldownSeconds 30
pwsh desktop/bench/analyze-three-stack.ps1 -Root docs/evidence/2026-12-08-three-stack -Out docs/evidence/2026-12-08-three-stack/results.json
```

### 8.7 AOT 复测（Avalonia 原生）

§8.3 的 `N0` / `N1f` 是 IL + JIT，由 `dotnet` 主机启动。把同一份 `Coax.Bench.Native` 以 NativeAOT 发布（`-p:PublishAot=true`，`TrimMode=full`，win-x64）后重测 `N0` / `N1f`，各 3 次，采样与冷却同 §8.1。为在裁剪下保留 JSON 能力，落盘 DTO 改用源生成上下文 `BenchJsonContext`，事件用 `Utf8JsonWriter` 手写；IL 与 AOT 共用同一份代码。

| 指标 | IL N0 | AOT N0 | IL N1f | AOT N1f |
|---|---:|---:|---:|---:|
| pwsp 中位 | 60,125,184（57.3 MiB） | 37,650,432（35.9 MiB） | 126,308,352（120.5 MiB） | 100,265,984（95.6 MiB） |
| private 中位 | 137,142,272（130.8 MiB） | 114,118,656（108.8 MiB） | 209,285,120（199.6 MiB） | 187,871,232（179.2 MiB） |
| WS 中位 | 155,000,832（147.8 MiB） | 90,603,520（86.4 MiB） | 224,796,672（214.4 MiB） | 153,808,896（146.7 MiB） |
| 进程数 | 2（dotnet + conhost） | 1 | 2（dotnet + conhost） | 1 |
| MAD（pwsp） | 0.2 MiB | 0.01 MiB | 0.4 MiB | 0.07 MiB |

AOT 相对 IL 的差（IL − AOT）：T0 pwsp 21.4 MiB、private 22.0 MiB、WS 61.4 MiB；T1 pwsp 24.8 MiB、private 20.4 MiB、WS 67.7 MiB。六次 run 的方向一致。

判定口径：这组对比是同代码、同栈的编译形态对比，不套用 §4.3 的跨栈判定表。按 §4.2 的 `E = 32 MiB` 衡量，pwsp 与 private 的差（20–25 MiB）低于阈值，WS 的 61–68 MiB 高于阈值。能写的结论是「AOT 主要压低常驻工作集；pwsp 的下降方向稳定，幅度低于跨栈阈值」。

用 AOT 数值重算 A 链（Electron / WebView2 仍取 §8.3 同批中位）：`A_e = 95.6 − 105.6 = −10.0 MiB`，原生更轻但低于阈值，不可判定；`A_w = 95.6 − 154.4 = −58.8 MiB`，原生更轻且超过阈值；`A_priv_w = 179.2 − 333.3 = −154.2 MiB`。T0 地板：`E0 − N0 = +53.4 MiB`、`W0 − N0 = +97.0 MiB`，都超过阈值。

AOT 的收益是固定基线，不是每行成本：T0→T1 的增量 IL 为 63.1 MiB、AOT 为 59.7 MiB，差 3.4 MiB；AOT 把整条曲线下移约 21–25 MiB pwsp。IL 的两个进程是 `dotnet` 主机与 `conhost`；AOT 是单个原生 exe，差值包含不再启动 CLR 主机与 JIT 的部分。

边界：AOT 与 IL 分属两个批次（相隔约 1 小时），同一 fixture、同一采样协议、同一宿主；Electron / WebView2 数值来自 IL 批次。AOT 变体是 240 行最小工作台，COAX 产品代码量更大；AOT 对 COAX 全量的收益需要按产品构建单独测。

## 附录 A：fixture v1 结构示例

```json
{
  "fixtureVersion": "three-stack-v1",
  "window": { "clientWidth": 1440, "clientHeight": 900, "dpi": 96, "scale": 1.0 },
  "panes": { "sidebar": 336, "splitter": 4, "center": 376, "details": 720 },
  "session": { "id": "three-stack-v1", "file": "session.jsonl" },
  "workspace": "workspace/",
  "font": { "family": "Inter", "file": "font/Inter-subset.woff2" },
  "layout": { "fontFamily": "Inter", "fontSize": 13, "lineHeight": 20, "rowGap": 4,
              "visibleRows": 12, "rowWindow": 12 },
  "rows": [
    { "id": "r001", "kind": "user", "height": 72, "text": "…" },
    { "id": "r002", "kind": "assistant", "height": 72, "text": "…" },
    { "id": "r003", "kind": "code", "height": 240, "language": "csharp", "lines": 40 },
    { "id": "r004", "kind": "tool", "height": 160, "command": "…", "outputLines": 40 },
    { "id": "r005", "kind": "image", "height": 320, "file": "images/01.png", "displayWidth": 480 },
    { "id": "r006", "kind": "notice", "height": 28, "text": "…" }
  ],
  "sidebar": { "sessions": 30, "workspaces": 3, "rowHeight": 36 },
  "details": { "tabs": ["Files", "Details", "Terminal"], "fileTree": 200, "detailsRows": 40, "terminalLines": 40 },
  "images": { "count": 8, "width": 1200, "height": 800 },
  "text": { "targetChars": 240000, "tolerance": 0.01 },
  "scrollExtent": "sum(row.height) + rowGap * (rows.length - 1)"
}
```

字体与主题：fixture 提供 Inter woff2 子集（由 `Avalonia.Fonts.Inter` 包内同一字体文件生成，包版本写入 `run.json`）；`theme.json` 由 `Services/CoaxPalette.cs` + `Themes/CoaxControls.axaml` 导出，Phase 0 生成并校验 SHA256。

## 附录 B：原始 CSV 字段

`tree-samples.csv`：

```text
run_id,phase,t_ms,pwsp_sum,private_sum,ws_sum,proc_count,app_pwsp,child_pwsp,cpu_core_pct,cpu_machine_pct,pf_delta,available_mb
```

`proc-samples.csv`：

```text
run_id,phase,t_ms,pid,name,role,parent_pid,pwsp,private,ws,page_faults,cpu_user_100ns,cpu_kernel_100ns,cmdline_hash,start_time
```

`events.jsonl`：

```json
{"t_ms":0,"wall":"2026-12-08T10:00:00.000+08:00","kind":"launch","detail":{"pid":1234,"exe":"Coax.Desktop.exe"}}
{"t_ms":812,"wall":"2026-12-08T10:00:00.812+08:00","kind":"first_frame","detail":{"source":"COAX_START_TRACE"}}
{"t_ms":1500,"wall":"2026-12-08T10:00:01.500+08:00","kind":"load_start","detail":{"fixture":"three-stack-v1"}}
{"t_ms":9200,"wall":"2026-12-08T10:00:09.200+08:00","kind":"load_done","detail":{"rows":240}}
```

字段取值字典：

| 字段 | 取值 / 计算 |
|---|---|
| `phase` | `P0`–`P6`；见 §3.3 |
| `tier` | `T0` / `T1` |
| `cell` | §2.1 的代号（`N0`…`D1`） |
| `variant` | `default` / `guard-off` / `art-off` / `overlay` / `row24` / `aot` / `engine-44.7.0` |
| `repeat` | `1`–`5` |
| `role` | `root` / `renderer` / `gpu` / `utility` / `agent` / `pty` / `other` |
| `validity` | `valid` / `invalid(V1..V7)` / `NA` |
| `sameFixture` | `true` / `false`；DSH 无法载入 fixture 时为 `false`，D1 不参与 Δ |
| `t_ms` | 相对 t0（进程创建）的毫秒 |
| `cmdline_hash` | 规范化命令行（去空白、去引号差异）的 SHA256 |
| `app_pwsp` / `child_pwsp` | 根进程 / 其余进程的 pwsp 之和；两者相加等于 `pwsp_sum` |

## 附录 C：命令模板

```powershell
# COAX（T0 / T1；隔离 home 与 leader）
$env:CHATACP_HOME = "$run\home"
$env:COAX_START_TRACE = "$run\coax-start.tsv"
$env:COAX_MEM_NO_PAGE = "1"        # C1n
$env:COAX_MEM_NO_COMPACT = "1"     # C1n
Coax.Desktop.exe --mock --no-leader --cwd "$fixture\workspace"
# T1 主流程用 UI 自动化在首帧后载入 three-stack-v1；--load-session <manifest.session.id> 仅作快速复现

# Electron（固定版本与 profile）
node_modules\.bin\electron.cmd . --fixture "$fixture" --window 1440x900 --tier T0 --bench-port 17654 --targets "$run\targets.json" --user-data-dir="$run\profile" --disable-extensions --no-first-run --disable-sync --disable-background-networking
# T1：--tier T1（240 行全部 DOM）

# Avalonia + WebView2（固定运行时）
$env:WEBVIEW2_BROWSER_EXECUTABLE_FOLDER = "C:\Program Files (x86)\Microsoft\EdgeWebView\Application\158.0.4370.61"
Coax.Bench.WebView2.exe --fixture "$fixture" --window 1440x900 --tier T0 --bench-port 17654 --targets "$run\targets.json" --user-data-dir="$run\profile"
# T1：--tier T1（同一 HTML 渲染 240 行）

# Avalonia 原生样例（N0 / N1f / N1v）
Coax.Bench.Native.exe --fixture "$fixture" --window 1440x900 --tier T0 --row-window all --bench-port 17654 --targets "$run\targets.json"
# T1：--tier T1 --row-window all（N1f）或 --row-window 12（N1v）

# DeepSeek Harness（参照；隔离能力待 Phase 1 用 --help 探测）
& "$env:LOCALAPPDATA\Programs\DeepSeek Harness\DeepSeek Harness.exe"
# 若支持 profile 参数则加 --user-data-dir="$run\profile"；否则 run.json 标 isolated=false

# 进程树采样
pwsh scripts/bench/sample-stack.ps1 -RootPid <pid> -Out "$run\tree-samples.csv" -ProcOut "$run\proc-samples.csv" -IntervalMs 100

# PresentMon（需要提权；否则标 NA）
# 必须在管理员会话运行；失败则帧指标 NA
# <root-exe> 按栈取 Coax.Desktop.exe / Coax.Bench.Native.exe / electron.exe / Coax.Bench.WebView2.exe；--timed 100 覆盖 P3 + P4
PresentMon_x64.exe --process_name <root-exe> --timed 100 --output_file "$run\frames.csv" --terminate_after_timed
```

## 附录 D：来源索引

- `docs/design/done/2026-12-03-memory.md` §1–§8：COAX pwsp / private / WS、分阶段、A/B、换页、图片、未验证项。
- `docs/design/done/2026-11-24-nativeaot-migration-and-comparison.md` §1–§3：IL / AOT 包体、启动、WorkingSet、依赖。
- `docs/design/done/2026-12-07-history-window-chatacp-parity.md`、`2026-12-07-transcript-hidden-row-blank.md`：行窗口、行高、滚动口径。
- `desktop/Coax.Desktop/Coax.Desktop.csproj`：GC 旋钮与注释。
- `desktop/Coax.Desktop/Program.cs`：渲染模式、命令行参数、窗口入口。
- `desktop/Coax.Desktop/Services/MemoryGuard.cs`：采样、换页、压缩、阈值。
- `desktop/Coax.Desktop/Services/StartTrace.cs`：启动 / 首帧 trace 格式。
- `desktop/Coax.Desktop/Views/MainWindow.axaml`：默认 1440×900。
- `desktop/bench/compare-il-aot.ps1`：现有包体 / 启动 / 内存 / 效率四维脚本。
- `run.ps1`、`build.ps1`、`publish.ps1`：构建、运行、取证入口。
- NuGet：`Avalonia.Controls.WebView` 12.1.2 元数据；`Microsoft.Web.WebView2` 版本列表。
- Electron releases 元数据：41.10.3 / 44.7.0 的 Chromium、Node、V8 版本。
- 本会话环境探测：Node / npm / .NET / WebView2 / DSH / GPU / 显示 / 电源 / PresentMon。
