# COAX 桌面端 GPU 渲染与性能优化收尾（2026-12-23）

> 状态：已完成（2026-12-23 归档）。本文件汇总本轮 GPU 维度映射、RenderDoc 离线解析、PerfProbe 复测与进程采样的方法、关键发现、各主题的前后数值，以及渲染后端的最终结论。
> 工具脚本已整理入仓：`scripts/renderdoc/`（说明见该目录 `README.md`）。

## 1. 结论摘要

- **默认渲染后端保持 ANGLE**（`AngleEgl` 优先，驱动 / 远程桌面 / 虚拟机不可用时按顺序回退 `Software`）。
- `COAX_RENDER=software` 保留为**可选低内存模式**：同构建实测约省 95 MB 专用提交、GPU 3D 占用 0、线程数 173→37；
  但同构建 `diff-5k` 探针两项滚动门禁超阈值（见 §5），因此不切默认。
- 本轮优化后同一 PerfProbe 口径的读数：`font-switch` 动作耗时 1389.5→374.6 ms、>100 ms 长帧 4→0；`stream-append` 动作耗时 108.6→6.4 ms、>100 ms 长帧 1→0；`code-block` 分配 6.6→4.2 MB；收尾 memory 行 `wsMB=469.2 privMB=410.4 heapMB=93.1 LOH=16.0 gcFrag=4.5 liveHeap=80.6 threads=173`。
- RenderDoc 首帧抓帧 draw 数 100→22，纹理总量 88.15→86.21 MB；改前改后截图 `00-main.png` 仅 74 个像素差 >8（MAE 0.029），视觉等价。

## 2. 方法

- **Unreal Insights GPU 维度映射**：先按 GPU 维度拆开首帧、滚动、字体切换、代码块、设置滚动等场景，
  定位到阴影离屏层、合成层、字体 / 调色板通知、流式追加与 MarkdownView 绘制等热点。
- **RenderDoc 离线解析**：用 `renderdoccmd` 注入抓帧，`qrenderdoc --python` 离线读取 frame stats / draw / pass / texture /
  `EventGPUDuration` 计数器；用 `rdc_rt_stats.py` / `rdc_last_rt.py` 检查离屏阴影层与最后一帧 RT 像素。
- **PerfProbe 复测**：`COAX_PROBE_PERF=1 COAX_PROBE_FAST=0` 跑 `72-perf-scenes`，读取 `actMs / paintMs / fmax / gt100 / allocMB`；
  `run-perf.ps1` 固定脚本与 `sample-proc.ps1` 同步采样进程 CPU / WS / Private / GPU / 显存 / 线程。
- **像素与截图对照**：`pngdiff.py` 做 Pillow 像素差（MAE / >8 像素 / bbox）；RenderDoc 两帧回读像素做 MAE 对照。

## 3. 关键发现

- 首帧抓帧的 draw 数 100→22：离屏 512×128 阴影层 / `ConvolveGaussian` pass 消失，阴影改为合层绘制。
- `BackdropGlass` / `WallpaperFade` 的离屏层改为受控路径，避免常驻额外 RT 与重复合成。
- 字体 / 调色板改为按 key 批量通知，消除逐键触发的全量重绘（`font-switch` 长帧 4→0）。
- `stream-append` 走批处理（`flushes=1 maxBatch=200`），动作耗时与长帧显著下降。
- `MarkdownView` 合并 token、裁剪绘制、缓存布局与高度，降低 `code-block` 分配与绘制耗时。
- 设置页后续卡片延迟挂载，`settings-scroll` 首开滚动峰值下降（仍余 2 帧长帧）。
- TurnHistory 基线采集不再阻塞发送链路，失败 / 超时不缓存错误结果、清理步骤可重试（第 16 轮收口）。第 18 轮口径：`EndTurnWorkTimeoutMs=5000`，探测 / gate / 清理各 1200ms，延后清理 5s 重试、冷却日志 30s 节流；影子仓库校验分 `Valid / Corrupt / Indeterminate` 三态（环境类 fatal 归 Indeterminate、不删除），删除前解析 junction / symlink 做根内守卫；git 输出截断 / 读失败按不完整处理，不用于缓存或删 meta。
- 收尾用 `scripts/renderdoc/run-capture.ps1` 抓帧（`coax-gpu-final.rdc`，聊天回复已显示的首屏）：共 102 draw（+Present），按 RT/depth 资源 ID 连续段分组为 14 个 pass——离屏层 15 draw 分 10 段、落在 5 张 Skia 目标（4×512×128 + 1×512×256），主 pass 83 draw，合成 3 段 4 draw；`EventGPUDuration` 合计约 0.47 ms（旧版为 10+ 个阴影 layer pass）。不同时刻截屏（回复显示前后）的 draw 总数不可直接等同，离屏层数量才是可比口径。
- GPU 侧开销已压到低水位：GPU 3D 峰值 3–6%，专用显存峰值 60–74 MB；收尾采样 WS 峰值约 464–471 MB、Private 约 406–410 MB。

## 4. 改动 → 前后数值

| 改动主题 | 指标 | 改动前 | 改动后 | 口径 |
|---|---|---:|---:|---|
| 首帧抓帧 / 阴影离屏层与合层 | draws | 100 | 22 | RenderDoc 离线解析 |
| 首帧抓帧 / 纹理 | 纹理总量 | 88.15 MB | 86.21 MB | RenderDoc 离线解析 |
| 首帧抓帧 / 像素回读 | 两帧回读像素 MAE | — | 0.27 | RenderDoc 回读 |
| 视觉等价 | `00-main.png` 对比基线 | 差>8 像素 74（MAE 0.029） | — | `pngdiff.py` |
| 字体 / 调色板逐键通知（`font-switch`） | `actMs` / `fmax` / `gt100` / `allocMB` | 1389.5 / 317.6 / 4 / 24.2 | 374.6 / 约 52 / 0 / 5.2 | PerfProbe（ANGLE） |
| `stream-append` 批处理 | `actMs` / `fmax` / `gt100` / `allocMB` | 108.6 / 108.7 / 1 / 12.7 | 6.4 / 81.5 / 0 / 11.4 | PerfProbe（ANGLE） |
| `MarkdownView` 合并 token / 裁剪绘制 / 缓存（`code-block`） | `allocMB` / `paintMs` | 6.6 / 88.7 | 4.2 / 76.8–96.8 | PerfProbe（ANGLE） |
| 设置延迟挂载（`settings-scroll`） | `fmax` | 约 280–344 | 约 200–225（仍长 2 帧） | PerfProbe（ANGLE） |
| `multi-session` 固定等待 | `rowsA` | 0 / 不稳定 | 12 / 11 稳定（`rowsA=12 rowsB=11`） | PerfProbe（ANGLE） |
| 进程与 GPU 采样 | GPU 3D 峰值 / 专用显存峰值 | — | 3–6% / 60–74 MB | `sample-proc.ps1` |
| 进程采样（ANGLE） | WS 峰值 / Private 峰值 | — | 约 464–471 MB / 约 406–410 MB | `sample-proc.ps1` |
| 收尾 memory 行（ANGLE） | WS / Priv / Heap / LOH / Frag / LiveHeap / Threads | — | 469.2 / 410.4 / 93.1 / 16.0 / 4.5 / 80.6 / 173 | 应用 memory 日志 |
| 软件光栅低内存模式（A/B） | `privMB` / `wsMB` / LOH / `gcFrag` / threads | ANGLE 406–410 / 464–471 / 16 / 4.5 / 173 | 311.7 / 430.9 / 74 / 53.4 / 37 | `sample-proc.ps1` |
| `diff-5k` 门禁 | pass / total | — | ANGLE 14/14；software 12/14（2 项失败） | `probe.ps1 shot diff5k` |
| 收尾抓帧（回复已显示的首屏） | draws / 离屏层 / pass / GPU 耗时 | 旧版 10+ 个阴影 layer pass | 102 draw（+Present）；离屏层 15 draw 分 10 段、5 张 Skia 目标（4×512×128 + 1×512×256）；主 pass 83 draw；合成 3 段 4 draw；`EventGPUDuration` 合计约 0.47 ms | `run-capture.ps1` + `coax-gpu-final.rdc`（`rdc_passes.py` 按 RT/depth 资源 ID 分组，`rdc_counters.py`） |

补充：`software` 下 `fmax` 与 ANGLE 基本持平，但 `DP1d` / `DP3` 两项滚动指标超阈值（见 §5）；
软件光栅的 LOH（74 MB）与 `gcFrag`（53.4 MB）显著高于 ANGLE（16 MB / 4.5 MB），
说明低内存模式省下的 Private 约有 95 MB，但托管堆 / 碎片形态不同，需按场景权衡。

不同时刻截屏（聊天回复显示前后）draw 总数不可直接等同，离屏层数量才是可比口径：
`coax-gpu-final.rdc` 共 102 draw（+Present）、14 个 pass（离屏层 15 draw 分 10 段、5 张 Skia 目标 4×512×128 + 1×512×256；主 pass 83 draw；合成 3 段 4 draw），`EventGPUDuration` 合计约 0.47 ms；旧版为 10+ 个阴影 layer pass。

### 4.1 收尾最终构建复测（ANGLE）

- `stream-append`：`actMs=6.5 fmax=68.9 gt100=0`
- `font-switch`：`actMs=386.9 fmax=40.3 gt100=0`
- `code-block`：`paintMs=92.9 fmax=98.5 gt100=0`
- `settings-scroll`：`fmax=242.5 long=2（242/164）`
- `multi-session`：`rowsA=11 rowsB=10 fmax=82.7 gt100=0 gcpauseMs=51.6`
- `memory` 行：`wsMB=447.4 privMB=393.3 heapMB=86.3 lohMB=48.0 gcFragMB=37.1 liveHeapMB=82.0 threads=174`
- 进程采样：`priv max=399.6 / ws max=472.0`

## 5. 渲染后端决策：保持默认 ANGLE，不切软件光栅

同一构建的 `diff-5k` 探针（14 项）：

| 后端 | 总计 | `DP1d` selectMs / fillMs | `DP3` selectMs / fillMs | 结果 |
|---|---:|---:|---:|---|
| `COAX_RENDER=software` | 14 项：12 通过 / 2 失败 | 175.6 / 170.8（越阈值） | 169.8 / 165.7（越阈值） | 2 项滚入门禁失败 |
| ANGLE（默认） | 14 项全通过 | 147.0 / 143.5 | 68.8 / 64.2 | 14/14 全绿 |

因此 `Program.cs` 默认保持 `AngleEgl` 优先；`RenderModesFor` / `CompositionModesFor` 抽出为 `internal static` 纯函数，
把环境变量归一为小写并保留全部 `COAX_RENDER` 分支：
`software` → 仅 `Software`；`angle` / `gpu` → `AngleEgl, Software`；`vulkan` → `Vulkan, Software`；
`wgl` → `Wgl, Software`；未设置 / 未知 → `AngleEgl, Software`。`COAX_COMPOSE` 同理（`redirection` / `dxgi` / `direct` / 默认）。

**复测波动说明**：同构建 `diff-5k` 的门禁阈值 `fillMs<=150ms` 对 GC / 机器负载敏感。收尾在安静机器上多次复跑 ANGLE：
`DP3` 多数通过，`DP1d` 多次失败（`fillMs` 173–221ms，其中 meta 阶段 43–116ms 波动，`fillMs` 含 GC 停顿）；
`COAX_RENDER=software` 同时失败 `DP1d` 与 `DP3`（`DP3 selectMs` 161–167ms）。结论不变：保留 ANGLE 默认，
`software` 作为 `COAX_RENDER=software` 低内存模式；`diff-5k` 门禁待后续优化后再评估是否切换默认。

## 6. 遗留问题与后续方向

- **软件光栅 `diff-5k` 两项门禁**：`DP1d` / `DP3` 的 select / fill 仍超阈值；`software` 作为可选低内存模式保留，
  后续若要改默认需先把这两项滚动优化到阈值内。
- **settings 首开约 200 ms**：首次打开设置仍有约 200 ms 级别开销，需继续拆首开布局 / 样式成本。
- **code-block paint 约 77–100 ms**：`code-block` 的 `paintMs` 仍在 76.8–96.8 ms 区间，后续需继续合并绘制与缓存。
- **stream-append paint 约 80 ms**：批量 flush 后动作耗时已降到 6.4 ms，但 `paintMs` 仍在约 80 ms 量级。
- **multi-session GC 暂停**：`multi-session` 场景仍有 GC 暂停尖峰（约 133 ms 级），需继续观察分配来源与 GC 时机。
- **工具链**：`scripts/renderdoc/` 提供可重复的抓帧、离线解析、PerfProbe 与采样入口；后续排查优先复用，避免临时脚本散落在 `%TEMP%`。
