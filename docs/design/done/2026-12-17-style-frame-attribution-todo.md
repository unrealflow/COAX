# Avalonia 样式帧归因与「按类延迟附加」框架优化（2026-12-17）

> 状态：已完成（2026-12-18 归档）。补丁与样式作用域化已接入 IL / AOT 链路；整档重放软件光栅 299（IL）/ 268（AOT）MB，GPU 435 MB；剩余探针问题与上游跟进项见 BACKLOG §2.16 / §3。
> 2026-12-23 订正：同构建 `diff-5k` 探针下软件光栅两项滚动指标超阈值，默认渲染后端保持 ANGLE（`AngleEgl` 优先，失败按顺序回退 `Software`）；`COAX_RENDER=software` 保留为可选低内存模式（同构建约省 95 MB 专用提交、GPU 0）。决策与实测见 `done/2026-12-23-gpu-render-perf-optimization.md`；下文旧 A/B 数值按原样保留。
> 承接 `done/2026-12-16-memory-peak-500mb-todo.md`。上一轮把峰值从 1 GB 压到 505 MB 后停在门槛调参，
> 本轮改为逐分配点归因：先证明托管大头来自 Avalonia 的「每个控件 × 每条同类型类样式」建帧，
> 再对框架本身做定向优化，最后用渲染后端 A/B 拆开原生提交。

## 1. 本轮口径

- 全部为 `--mock` 录制回放，零额度；`priv` = `PrivateUsage`，`privPeak` = `PeakPagefileUsage`。
- 对照运行一律 `--shot-wait 99999`（不在测量期截图），否则 600 s 后的 120 张 PNG 取证会自己制造一次
  1.5 GB 级分配风暴，峰值不可比。
- 归因工具：`heapattrib`（ClrMD，按 ValueStore 所有者 / 宿主 / 类型 / 类普查）、
  `vmregions.ps1`（`VirtualQueryEx` 走私有提交区段 + `GetMappedFileName`）。

## 2. 分配点归因：谁在分配常驻内存

### 2.1 调用链

一个控件从挂到样式宿主开始，会为**每一条「类型能匹配」的样式**建帧，而不只是「类匹配」的那些：

```
StyledElement.ApplyStyles → Style.TryAttach
  → Selector.Match(target, parent, subscribe: true)
      → TypeNameAndClassSelector.Evaluate
          → new StyleClassActivator(control.Classes, _classes)     // 每条类样式一份
  → StyleBase.Attach → new StyleInstance(this, activator, type)    // 每条类样式一份
      → Setter.Instance → DynamicResourceExtension → new DynamicResourceExpression  // 每个 setter 一份
```

`TypeNameAndClassSelector.Evaluate` 在 `subscribe: true` 时**无条件**返回「匹配」（带激活器），
所以类不存在也会建帧、也会挂监听。实测一个 `TextBlock` 命中 **238 条**不同样式，
而运行时类普查显示 1,233 个 TextBlock 里 236 个没有任何类、绝大多数只有 1 个类（`fieldDesc` 173、
`ftName` 97、`gitBadgeText` 97、`codeLineNo` 71…）。

### 2.2 常驻构成（同一 replay，`heapattrib types`）

| 类型 | 优化前（up≈1030，堆 420 MB） | 优化后（up≈185，堆 ~100 MB） |
|---|---:|---:|
| `StyleInstance` | 563,375 / 63.0 MB | 20,338 / 2.3 MB |
| `DynamicResourceExpression` | 575,280 / 78.2 MB | 20,269 / 2.8 MB |
| `AvaloniaPropertyDictionary<IValueEntry>+Entry[]` | 568,750 / 60.2 MB | 21,350 / 2.1 MB |
| `StyleClassActivator` | 644,952 / 31.0 MB | 21,462 / 1.0 MB |
| `IValueEntry[]` + `List<IValueEntry>` | 358,545 + 356,501 / 36.5 MB | — |
| 样式系统合计 | **≈320 MB（占堆 76%）** | **≈9 MB（<10%）** |

同一 `hosts` 视图：41,909 个 ValueStore 里 2,490 个持有 ≥100 条帧（496,747 条，88%）；
按宿主集中在文件树 115,891 帧、会话流 66,450、会话面板 46,066、输入区 40,989、覆盖层 34,632、
检查器 32,548、文件查看器行 29,512。

### 2.3 补丁后的残余堆（`patched-mid` 快照，`heap ≈ 75 MB`）

样式系统降下去以后，剩余托管内存按「直接引用它的字段」归因（`heapattrib owners` /
`owners2`，ClrMD 4.2）：

| 块 | 字节 | 归属 |
|---|---:|---|
| `System.Byte[]` | 18.5 MB | 见下 |
| `System.String` | 12.1 MB | 见下 |
| `DynamicResourceExpression` | 2.8 MB | 20,269 条，每条 1 个 `_resourceKey`（字符串另计 1.06 MB） |
| `StyleInstance` / `Entry[]` / `StyleClassActivator` | 2.3 / 2.1 / 1.0 MB | 20k / 21k / 21k 条 |
| 组合渲染（`ServerCompositionDrawListVisual`、`CompositionDrawListVisual`、`ReadbackData`、`DrawingContextImpl`、`RenderDataStream`） | ≈3.5 MB | 1,779 个视觉、1,276 个 draw list |
| `ValueStore` + `List<ValueFrame>` | 0.85 MB | 7,629 个控件 |

`Byte[]` 的持有者：

| 字节 | 持有者 | 说明 |
|---:|---|---|
| 12.7 MB | `SharedArrayPoolThreadLocalArray[]`（45） | `ArrayPool<byte>.Shared` 的线程本地桶；GPU 后端 153 线程的副作用，软件光栅只有 14 线程 |
| 1.0 MB | `Name.NameRecord[]`（427 个数组） | 字体名表（内置 LXGWWenKai 等字体各解析一份） |
| 1.0 + 0.9 + 0.4 MB | `CmapFormat12Or13Table._table/_groups`、`HorizontalMetricsTable._data`、`VerticalMetricsTable._data` | 字体表 |
| 0.79 MB | `System.Array[]`（24） | 字体表的外层数组 |
| 0.52 MB | `GrokTranscriptLog+Segment.<Memory>`（2） | 会话窗口日志（`WindowBytes = 2 MB` 切成 2 段） |
| 0.45 MB | `Win32Icon._bytes`（4） | 窗口 / 任务栏图标 |
| 0.37 MB | `JsonDocument._utf8Json`（21） | 会话 update 解析缓冲 |
| 0.37 MB | `RenderDataStream._writer`（1,276） | 组合 draw list 写入流 |

`String` 的持有者：

| 字节 | 持有者 | 说明 |
|---:|---|---|
| 3.0 MB | `SuperagentSession._agentSessionJson`（1 条） | Super-agent 会话 JSON 整串 |
| 2.6 MB | `SuperagentSegment.Text`（200） | Super-agent 回放段正文 |
| 2.4 MB | `ToolSection._bodySource`（111） | 工具输出正文（会话内容，保留策略不变） |
| 2.3 MB | `SuperagentStoredTool.Output`（107） | Super-agent 工具输出存档 |
| 1.06 MB | `DynamicResourceExpression._resourceKey`（20,269） | 每条样式实例一个资源键字符串 |
| 1.02 MB | `List<string>._items`（2,421 条列表） | 工具输出按行切分 / 类名列表等 |

结论：补丁后托管侧的大头是**用户内容**（Super-agent 会话 JSON + 段正文 + 工具输出 ≈10.3 MB 字符串）
与运行时/字体/组合渲染，样式系统本身已不是瓶颈。

### 2.4 原生侧分解：私有提交按模块 / 页统计

托管堆之外的部分用两个自建工具在运行中采样（脚本在 `%TEMP%\coax-mem2`，口径写在脚本头）：

- `vmregions.ps1`：`VirtualQueryEx` 遍历已提交区段，按 image / mapped / private 分组，并列出最大的映射文件。
- `private-by-module.ps1`：对每个已提交区段用 `QueryWorkingSetEx` 按 4 KB 页统计「非共享」页
  （即私有页），按映射文件名归组；只覆盖当前驻留页（调用前必须为每页写入 VirtualAddress，否则结果无效）。

AOT 产物（`artifacts\win-x64-aot-test`，默认 GPU，2560×1400，maximized 布局）两组采样：

| 指标 | 空载（无重放，up≈95） | 整档重放峰值（up≈75） |
|---|---:|---:|
| `priv` | 243 | 402 |
| 已提交区段合计 | 708.2 MB | 848.0 MB |
| image（映射映像，含共享页） | 366.7 MB / 662 段 | 368.5 MB / 689 段 |
| mapped（共享 section） | 142.2 MB / 51 段 | 143.9 MB / 52 段 |
| private（匿名 + 私有页） | 199.3 MB / 743 段 | 335.6 MB / 809 段 |
| 私有驻留页合计 | 135.2 MB | 264.7 MB |
| 其中 anonymous | 130.6 MB | 260.0 MB |
| 其中 `nvgpucomp64.dll` / `nvwgf2umx.dll` | 1.0 / 0.6 MB | 1.0 / 0.6 MB |

`image` 里最大的是 NVIDIA 驱动：`nvgpucomp64.dll` 69.9 MB RX + 30.1 MB R、`nvwgf2umx.dll`
38.7 MB R + 21.5 MB RX + 15.4 MB WC；另有 `LXGWWenKai-Light/Regular/Medium.ttf` 各 24.7–27.3 MB、
`icudtl.dat` 26.0 MB、`Coax.Desktop.exe` 24.7 + 23.4 MB。这些是文件映射，页共享，不计入 `priv`，
所以驱动内存的大头落在匿名私有堆与线程上，而不是映像的 COW 页。

后端 A/B 把「GPU 结构性开销」从原生里单独称出来（同一 AOT 产物、同一整档重放、同一布局）：

| 后端 | `privMax` | `privPeak` | 线程数（峰值采样） | `cpuSec` | `heap` |
|---|---:|---:|---:|---:|---:|
| 默认 GPU（ANGLE→D3D11 + NVIDIA） | 395 | 405 | 153 | 40.7 | 92 |
| 软件光栅 | 265 | 268 | 11 | 81.9 | 103 |
| 空载 + GPU | 244 | 261 | 145 | 2.7 | 48 |

分解（峰值 405）：

- 托管提交 130 MB（其中 heap 92）；
- GPU 栈（ANGLE GLES 前端 + D3D11 运行时 + NVIDIA 驱动 + 其 130 余条工作线程）约 **137 MB**，
  与负载无关：空载 261 MB 已经是它的地板，软件光栅没有这部分；
- 空载非 GPU 原生约 58 MB（.NET 运行时、字体/文本栈、线程栈）；
- 负载驱动的原生增长约 80 MB（Skia 光栅缓存、draw list、DirectWrite 字形缓存）。

405 ≈ 130 + 137 + 58 + 80。驱动内部块是匿名区段，细分到「哪个调用分配」需要
ETW `VirtualAllocation` 栈，`wpr -start VirtualAllocation` 要求管理员权限；本会话 shell 非管理员，
未做，**标为未验证**。已做的替代证据是后端 A/B（137 MB）与 `COAX_GPU_CACHE_MB` / `COAX_COMPOSE` 三组
对照（405 / 409 / 406，说明 28 MB 的 Skia GPU 资源缓存与合成模式都不是峰值来源）。


## 3. 框架优化：按类延迟附加（`defer class-only styles`）

补丁（Avalonia 12.1.4 源码，三个文件）：

- 新增 `src/Avalonia.Base/Styling/StyleSettings.cs`：`DeferClassOnlyStyles` 开关，**默认 `false`**；
  Coax 在 `App.Initialize` 里显式开启。默认关闭时 Avalonia 自己的 `Avalonia.Base.UnitTests`
  全绿（3,108 个用例 / 0 失败），补丁对默认语义无影响。
- `src/Avalonia.Base/Styling/TypeNameAndClassSelector.cs`
  - 开关开启时，对「单段 + 具体类型或 `:is(...)` + 无 `#Name` + 无伪类」的选择器，在 `subscribe: true` 时：
    - 类当前不匹配 → 返回 `NeverThisInstance`（**不建 StyleInstance、不建激活器**），并给控件打标记；
    - 类当前匹配 → 返回 `AlwaysThisType`（同样不建激活器）。
  - 伪类（`:pointerover`/`:pressed`/`:disabled`/`:focus-visible`）保持原有激活器语义。
- `src/Avalonia.Base/StyledElement.cs`
  - `Classes` 首次访问时挂一次 `CollectionChanged`；只有**普通类**（非 `:` 前缀）变化且控件已样式化时，
    才 `InvalidateStyles(false)` + `ApplyStyling()` 重跑一次。
  - 这样「去类」也能撤销已应用的 setter（原先靠 `StyleClassActivator` 的反激活）。

已知边界：开关开启后，依赖原始激活器语义的调用方（例如直接 `Style.TryAttach` 再改 `Classes`、
或断言 `Selector.Match(..., subscribe: true).Activator != null` 的测试）行为会变；
Avalonia 自己的 31 个这类用例在开关开启时会失败，属于预期差异。

重建（补丁源码 + 本地 NuGet 包；完整打包步骤见 `desktop/third_party/avalonia/README.md`）：

```
git clone --depth 1 --branch 12.1.4 https://github.com/AvaloniaUI/Avalonia.git D:\SDK\Avalonia-12.1.4
git -C D:\SDK\Avalonia-12.1.4 submodule update --init --recursive --depth 1
# 应用 desktop/third_party/avalonia/2026-12-17-defer-class-styles.patch
dotnet build src/Avalonia.Base/Avalonia.Base.csproj -c Release -f net10.0 \
  -p:AvsSkipBuildingLegacyTargetFrameworks=True
# 产物 Avalonia.Base.dll 同时替换官方 nupkg 的 lib/net10.0 与 ref/net10.0，重打包为本地源包
```

## 4. 实测 A/B

### 4.1 补丁（同一份 XAML 与主题，只差 `Avalonia.Base.dll`；GPU；1200 s；无截图）

| 指标 | 未打补丁 | 打补丁 | 差值 |
|---|---:|---:|---:|
| `priv`（up≈1200） | 426 | 335 | **−91 MB** |
| `privPeak` | 447 | **362** | **−85 MB** |
| `heap` | 159 | 77 | −82 MB |
| `comm` | 186 | 99 | −87 MB |
| `cpuSec` | 125.1 | 69.4 | **−45%** |

上表是「补丁始终生效」版本的 A/B。改成 `StyleSettings.DeferClassOnlyStyles` 开关后，
用同一 replay 复测开关开启（up=150）：`priv=346 / privPeak=352 / heap=64`，与 always-on 版本一致。

### 4.2 样式作用域化（第一轮，2026-12-17 上午）

| 指标 | 未作用域化 | 作用域化 | 差值 |
|---|---:|---:|---:|
| `StyleInstance` | 225,522 | 132,661 | −41% |
| `privPeak`（1500 s、含截图风暴） | 893 | 787 | −106 MB |
| `rowRealize`（同 up） | 443 MB | 379 MB | −15% |

### 4.3 渲染后端（`COAX_RENDER` / `COAX_COMPOSE`，up≈700，同一 workload）

| 配置 | `priv` | `privPeak` | 私有提交区段（`vmregions`） |
|---|---:|---:|---|
| **Software（Skia CPU）** | **299** | **320** | 216 MB 私有 / 152 MB image |
| Software + Redirection 合成 | 301 | 329 | — |
| ANGLE + Redirection | 445 | 467 | — |
| ANGLE + DXGI 低延迟 | 424 | 452 | 367 MB 私有 / 368 MB image |
| Vulkan | 557 | 558 | — |
| WGL | 卡死（不可用） | — | — |

结论：GPU 栈（ANGLE→D3D11 + NVIDIA 驱动）稳定占 **约 145 MB 私有提交**，
另加约 215 MB 共享 image/mapped；软件光栅没有这部分。

帧耗代价（`probe.ps1 shot diff-5k -Full`，5,051 行 diff，同构建补丁版）：

| 后端 | 首帧 | 滚动 30 帧 p50 | p95 | >16 ms |
|---|---:|---:|---:|---:|
| GPU（默认 ANGLE） | 950.9 ms | 126.98 ms | 179.63 ms | 30/30 |
| Software | 973.6 ms | 175.74 ms | 219.27 ms | 30/30 |

软件光栅省 137–153 MB，但 5k 行 diff 的滚动帧耗高 22–38%。**2026-12-17 起默认渲染后端改为软件光栅（2026-12-23 起默认已改回 ANGLE，软件光栅改为 `COAX_RENDER=software` 低内存模式，见 `done/2026-12-23-gpu-render-perf-optimization.md`）**
（内存优先：接入主干后同一整档重放 `privMax=282 / privPeak=299`），GPU 用
`COAX_RENDER=angle|gpu|vulkan|wgl` 切回（同负载 `427 / 435`）。两者都低于 500 MB。

同一 AOT 产物、`COAX_PROBE_PERF=1` 的 9 个真实场景（4 会话 / 4 页签、2560×1400，帧耗时 ms）：

| 场景 | GPU f50 / f95 | 软件 f50 / f95 |
|---|---|---|
| session-switch | 17.7 / 30.8 | 20.2 / 30.8 |
| stream-append | 17.5 / 29.9 | 21.6 / 32.1 |
| settings-scroll | 18.8 / 27.8 | 19.8 / 30.8 |
| overlay-open | 19.0 / 31.0 | 21.3 / 31.9 |
| splitter | 18.6 / 31.4 | 19.9 / 31.7 |
| image-attach | 19.2 / 29.0 | 21.1 / 31.6 |
| font-switch | 20.7 / 151.5 | 26.1 / **234.8** |
| code-block | 22.6 / 32.3 | 21.1 / 31.3 |
| multi-session | 19.1 / 30.6 | 19.8 / 31.4 |

常规场景软件光栅 p50 慢 0.9–5.4 ms、p95 基本持平；代价集中在换字体（p95 151 → 235 ms）
与超长 diff 滚动。两者都没有 40 ms 以上的长帧（`gt40` GPU 1 / 软件 1，都来自 font-switch）。


### 4.4 组合（1800 s，up≈1800，无截图）

| 构建 | `priv` | `privPeak` | `heap` |
|---|---:|---:|---:|
| 基线（作用域化前，GPU，含截图风暴） | 775 | 893 | 457 |
| 作用域化 r1（GPU，含截图风暴） | 689 | 787 | 377 |
| 未打补丁 + 作用域化 r2（GPU，跑到 up=826） | 423 | 438 | 161 |
| 补丁 + 作用域化 r2（GPU） | 343 | 365 | 79 |
| 补丁 + 作用域化 r2 + GPU（**AOT，当前产物**，up=1895） | 312 | **325** | 63 |
| **补丁 + 作用域化 r2 + 软件光栅** | **215** | **253** | 80 |

注：未打补丁那条只跑到 up=826（`plain-long` 在 831 s 提前退出，exit 0、stderr 0 字节，
原因未查；峰值已稳定在 438 三轮以上），`privPeak` 已到 438；补丁版 `priv` 末值 343 与它相近是
GC 在 800 s 后压缩回收的结果，峰值差（438 vs 365）才是常驻量的差异。
改动前基线在同一 replay 的 600 s 截图点之前是 `priv=455 / peak=459`（无重放时更低），
之后被 120 张 PNG 的截图风暴推到 1,176；干净协议（`--shot-wait 99999`）下的稳态基线没有超过 500。

### 4.5 大会话 A/B（同一 replay `01a1f8b5`，`-GapMs 600`，1200 s，无截图）

该 replay 的尾部包含 71 万字符工具输出（`toolChars=709,924`，`chars=38,731`），
是本轮能构造出的最重会话：

| 构建 | 采样 up | `priv` | `privPeak` | `heap` | `cpuSec` |
|---|---:|---:|---:|---:|---:|
| 未打补丁 + GPU | 1,198 | 416 | 440 | 150 | 54.3 |
| **补丁 + 软件光栅** | 1,197 | 216 | **231** | 80 | 112.4 |

同会话下补丁把峰值压到 231 MB（−47%）。`cpuSec` 翻倍来自软件光栅（GPU 版的补丁对照见 §4.1：
同一 GPU workload 下补丁反而把 `cpuSec` 从 125.1 降到 69.4）。

### 4.6 整份档案重放（`--mem-replay-all`，2026-12-17 新增）

`--mem-replay` 原先只读档案尾部窗口（2 MB / 800 行）；本轮加 `--mem-replay-all`：
从文件尾用 `ReadTail(end)` 逐页回翻到文件头，按时间正序把**整份** `updates.jsonl` 走同一
`Apply` 路径重放一遍（只保留行偏移，不缓存正文）。用于复现 1 GB 级长会话：

| 档案 | 事件 | 行数 | 字符 | 构建 | `priv` 末值 | `privMax` | `privPeak` | `heap` |
|---|---:|---:|---:|---|---:|---:|---:|---:|
| `01a2787a`（55.8 MB） | 5,766 | 1,600 | 6,719,913 | **改动前基线 2802b4d（未作用域化、开关关闭、GPU、IL）** | 618 | 722 | **725** | 326 |
| 同上 | 同上 | 同上 | 同上 | 未打补丁 + 作用域化 r2 + GPU（IL） | 431 | 508 | 515 | 146 |
| 同上 | 同上 | 同上 | 同上 | 补丁 + 作用域化 r2 + GPU（IL） | 354 | 414 | 419 | 75 |
| 同上 | 同上 | 同上 | 同上 | 补丁 + 作用域化 r2 + GPU（**AOT**） | 368 | 395 | **405** | 94 |
| 同上 | 同上 | 同上 | 同上 | 补丁 + 作用域化 r2 + 软件光栅（IL） | 240 | 256 | 274 | 78 |
| 同上 | 同上 | 同上 | 同上 | **补丁 + 作用域化 r2 + 软件光栅（AOT）** | **252** | **265** | **268** | 104 |

基线那行为 `D:\SDK\COAX-base`（提交 2802b4d，官方 `Avalonia.Base.dll`、无 `Scoped.*.axaml`），
只把本轮的 `MainWindowViewModel.MemReplay.cs` 与 `--mem-replay-all` 参数搬过去，用同一
`run.ps1` 配方（`-GapMs 1 -Minutes 10 --mem-replay-all --shot-wait 99999`）跑 260 s。
其余「未打补丁」行用的是本地补丁包 + 开关关闭，语义与原版一致（见 §3），差别仅是
`StyledElement.Classes` 上多挂一个空转的事件处理器。

当前源码重新发布 AOT 后（§6）复测同一配方：`privMax=412 @up=93 / privPeak=414 / heap=115 / comm=139`。
与首版 AOT 的 395/405 属同负载的 GC 节奏波动（两版只差 `Program.cs` 的一行参数表），
验收按较保守的 **414** 记。

接入主干后（Avalonia 本地包 `12.1.4.1`；当时默认软件光栅，2026-12-23 起默认改回 ANGLE）重测同一配方（IL）：

| 配置 | `privMax` | `privPeak` | `heap` |
|---|---:|---:|---:|
| 软件光栅（当时默认） | **282** | **299** | 115 |
| `COAX_RENDER=angle`（GPU） | 427 | 435 | 93 |

默认值比上表软件光栅行（265/268）高约 15–30 MB，来自本轮合并后的托管堆节奏（heap 115 vs 104），
仍远低于 500 MB。AOT 软件光栅为 `privMax=256 / privPeak=268 / heap=93`。
GPU 与软件光栅的差值（145–153 MB）与旧构建一致，说明后端切换按预期生效。

这份档案比 2026-12-16 记录的 1 GB 现场（708 行 / 1.24 M 字符）还重 2.4 倍。同一份
1,600 行 / 672 万字符的重放上：

- 基线 725 MB（heap 396）→ 补丁 AOT GPU 405 MB（heap 92）→ 软件光栅 268 MB（heap 104）；
- 作用域化单独贡献 725 → 515；框架补丁再贡献 515 → 419（IL）／405（AOT）；
- 相对 725 基线：默认 GPU **−44%**，软件光栅 **−63%**。

### 4.7 口径校准：本机能否复现 1 GB，目标怎么折算

三条独立证据：

1. 现场记录（用户环境，live，2026-12-16，pid 110920）：`memory-20261216.log` 里 `privPeak=1008`（前 20 分钟），
   同一实例到 `up≈2400` 时为 **1,097**，稳态 635–675 MB。
2. 本机同一基线构建在 replay `01a25e19` 上跑 30 分钟：前 10 分钟 `priv=455 / peak=459`；
   到 600 s 探针截图点后，120 张 PNG 的分配风暴把峰值推到 `privPeak=1176 / privMax=1158`。
   另两次更早的改动前构建（`artifacts\mempeak\bin` 25 分钟、`cur-30m` 30 分钟）同样在 600 s 前
   `452/474` 与 `453/466`，风暴后分别到 **`privMax=1196 / privPeak=1213 / heap=689`** 与
   **`privMax=1127 / privPeak=1146`**。三次独立运行的 600 s 前读数都在 452–455，
   说明重放本身在干净协议下不制造 1 GB，峰值来自截图取证。
   这段峰值是取证伪影，不计入产品峰值。
3. 本机整档重放（1,600 行 / 672 万字符，不截图）：基线 725 MB。

所以 1 GB 在本环境可复现（第 1、2 条），而「干净协议下的最重可构造负载」峰值是 725 MB。
用户给的降级条件（无法复现 1 GB 才按比例下调）不成立，验收线保持 **500 MB**。
为方便对照，另列两种折算作为敏感度参考：

| 口径 | 公式 | 目标 | 软件光栅低内存模式（299） | ANGLE（GPU，435） |
|---|---|---:|---:|---:|
| 原目标（1 GB → 500 MB，本环境已复现 1 GB） | 固定 500 | 500 | **达标（−40%）** | 达标（−13%） |
| 参考：按干净基线等比（分母用 1,097） | 500 × 725 / 1097 | ≈ 330 | 达标（−9%） | 差 105（+32%） |
| 参考：按用户示例（2/3） | 725 × 2/3 | ≈ 483 | 达标（−38%） | 达标（−10%） |

软件光栅低内存模式满足全部三种口径，但 2026-12-23 同构建 `diff-5k` 两项滚动指标超阈值，默认渲染后端保持 ANGLE（GPU，435 MB 达标）。
软件光栅的帧耗代价见 §4.3（9 个真实场景 p50 慢 0.9–5.4 ms，`font-switch` p95
151 → 235 ms，5k 行 diff 滚动 p50 127 → 176 ms），需要低内存时用 `COAX_RENDER=software` 切换；默认 ANGLE 下需要换后端用 `COAX_RENDER=angle|gpu|vulkan|wgl`。





## 5. 视觉与交互验证

- `probe.ps1 shot fold -NoBuild -Full` → 36/36（补丁版 `Avalonia.Base`）。
- 最终源码重发后再跑快档 `probe.ps1 shot fold -NoBuild`：36/36、退出码 0（`PROBE-WALL 313.1s`，
  含已知的收尾不退出：`probe.json` 落盘后应用进程仍需手工结束，未打补丁构建同样复现）。
- `md-cards`：`run.ps1` 直接驱动同构建 5/5；`probe.ps1 shot md-cards -Full` 在最终构建上仍为 4/5
  （`[MD] viewer tables=2 filled=1 tablesOk=False [host=366/table=366;host=126/table=168]`），
  未打补丁构建同参数复跑也出现过 4/5，判为既有探针/渲染竞态，差异待查，未归因到本轮改动。
- `diff-5k` → 3/3（`rows=5051`、`realized=36`、首帧 950.9 ms、滚动 30 帧 p50 126.98 / p95 179.63 ms）。
- `selection` → 2/2（文本选区按下、滚动条拖动）。
- `source-control`：本轮在 `D:\SDK\COAX-dev2` 工作区跑完整流程并产出 8 张截图与 `61-scm.probe.txt`，
  但第一阶段 `ready=False listMs=30052 rows=0`——该工作区 `git status` 超过 30 s 等待窗口，
  首屏变更列表为空，`probe.json` 记为 `incomplete`（`total=0`）。后半程切到临时仓库后
  `changes=1 / diffReady=True`、切回 `changes=40`，功能链路正常；该场景不作为本轮绿色证据。
- `panes` 在未打补丁的同一构建上同样卡死（>13 min 不出 `PROBE-WALL`），判定为既有探针问题，
  与本轮改动无关。
- 探针收尾阶段应用进程偶发不退出（断言与 `probe.json` 已落盘后才出现），本轮按「读到 `probe.json`
  即结束进程」处理；同样在未打补丁构建上复现，记为既有探针问题。

## 6. 接入正式链路

补丁版 `Avalonia.Base.dll` 必须进入真实构建，否则 `build.ps1` 出来的应用仍是官方包：

- 本地源：`desktop/third_party/avalonia/Avalonia.12.1.4.1.nupkg`（官方包的 `lib/net10.0` 与
  `ref/net10.0` 两份 `Avalonia.Base.dll` 都换成补丁版，包版本写作 `12.1.4.1`；nupkg SHA256
  `1945A5ED918BCC93CDFFE319142F27EC0D887D02E9B1CE144DE58654EBF76C9E`，DLL SHA256
  `737C105FCF4225C2D2847093F7B98FE393CEFA0841FD321E267BAA1D0CC47469`，构建步骤与来源见同目录
  `README.md`）。只换 `lib` 不换 `ref` 会编译失败（`StyleSettings` 在引用程序集里不存在）。
  包版本加 `.1` 是为了不和官方 `12.1.4` 在全局 NuGet 缓存里互相覆盖：否则换一台装过官方包的机器
  restore 会因 contentHash 不一致报 `NU1403`。`Avalonia.Desktop` / `Avalonia.Fonts.Inter` 仍是
  `12.1.4`，生态包的依赖是 `>= 12.1.4` 区间约束，干净包目录 restore 实测零警告。
  补丁原文与包同放：`desktop/third_party/avalonia/2026-12-17-defer-class-styles.patch`。
- 仓库根 `NuGet.config`：`packageSourceMapping` 把包 id `Avalonia` 只映射到 `coax-local`，
  本地包缺失时 restore 直接报 NU1101，不会静默回退官方包。
- `desktop/Coax.Desktop/packages.lock.json` 的 `contentHash` 已更新为补丁包；
  `dotnet build` 产物 `bin/Release/net10.0/Avalonia.Base.dll` 与探针影子产物都已核对为补丁版 SHA。
- AOT：`desktop/publish-aot.ps1` 用 `artifacts\aot-lock` 下的独立锁文件，restore 同样走
  `NuGet.config` 的本地源，因此 ILC 编译的是补丁版 `Avalonia.Base`。
  接入主干后重新发布：`publish-aot.ps1 -OutputDir artifacts\win-x64-aot-test -SkipMockAgent
  -SkipAcpHost -SkipSpike` 通过（**77.2 MiB / 14 文件 / 0 PDB**，在 `-MaxSizeMB 160` 以内）；
  `bin\Release\net10.0\win-x64\Avalonia.Base.dll` 为补丁版 SHA。
  AOT 软件光栅整档重放：`privMax=256 @up=74 / privPeak=268 / heap=93 / comm=118`。
  1,200 s 长跑（replay `01a1f8b5`，`-GapMs 600`，当时默认还是 GPU）：
  `privMax=319 @up=1038 / privPeak=325（启动期 up=5）/ heap=70 / cpuSec=34.6`。
  注意：AOT 锁文件若来自官方包时代，第一次发布会报 NU1403；删掉
  `artifacts\aot-lock\Coax.Desktop.lock.json` 后重跑即可（该目录是产物，不入库）。
- 复核：`dotnet test desktop\Coax.Desktop.Tests` 691 用例全绿（38 s，rebase 到 2026-12-18 主干后）；
  `probe.ps1 shot fold -Full` 36/36（软件光栅低内存模式）。

## 7. 结论与下一步

1. 「每块内存是哪次调用分配的」已经闭合到调用点：`Style.TryAttach` / `StyleBase.Attach` /
   `Setter.Instance` / `StyleClassActivator` 四处，按控件数 × 命中样式数放大；
   补丁后剩余大头是用户内容、字体、组合渲染与线程本地 ArrayPool，不再是样式系统。
2. 框架层面**可以优化且收益最大**：延迟附加让一个控件只为它真正拥有的类付帧，
   样式系统从 320 MB 降到 <10 MB，GPU 同 workload 下 CPU 下降 45%。
3. 峰值实测（按工作负载从轻到重）：
   - 95 事件 / 47 行 replay：未打补丁 GPU 440 → 补丁 + GPU（AOT）341 → 补丁 + 软件光栅 231；
   - AOT 1,200 s 长跑（同一 95 事件 replay）：`privMax=319 / privPeak=325`；
   - 30 分钟现场口径（replay `01a25e19`，AOT）：`privMax=323 / privPeak=325 / heap=75`
     （改动前基线在 600 s 截图点前为 455 / 459，之后被截图风暴推到 1,176）；
   - 整份档案 5,766 事件 / 1,600 行 / 672 万字符（同一协议、无截图）：
     **改动前基线 725（heap 396）→ 补丁 GPU 405（heap 92）→ 补丁 + 软件光栅 268（heap 104）**；
   - 2026-12-16 的 1 GB 现场（708 行 / 124 万字符）在本机可复现：现场 `privPeak=1008 → 1097`，
     同一基线构建 30 分钟 + 探针截图风暴 1,176（伪影）。降级条件不成立，验收线保持 500 MB：
     软件光栅低内存模式 299 达标（−40%），默认 ANGLE（GPU）435 达标（−13%）。折算与敏感度参考见 §4.7。
4. 剩余待办：`panes` 与探针退出卡死定位；`md-cards` 在探针里的 `viewer tables=2` 竞态；
   `plain-long`（未打补丁）在 831 s 提前退出（exit 0 / stderr 0，原因未定位，峰值已稳定）；
   `privMax`/p95 统计已补（见各表）；把补丁上游提交到 Avalonia，后续版本可去掉本地包；
   `--mem-replay-all` 只用于取证，不进正常启动路径。

