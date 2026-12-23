# COAX 桌面端 Vulkan 渲染后端评估（2026-12-23）

> 状态：已完成（2026-12-23 归档）。同一构建以 `COAX_RENDER=vulkan` 运行 PerfProbe、功能探针与进程采样，
> 对比默认 ANGLE 后端；结论：**不建议切换默认后端，保持 ANGLE 默认，Vulkan 保留为实验开关**。

## 1. 结论摘要

- **功能与视觉：Vulkan 路径可用。** 确认实际加载 `Avalonia.Vulkan.dll` + `vulkan-1.dll`（未回退 Software）；9 个探针场景共 75 项断言全过；主界面布局树与样式转储 SHA256 与 ANGLE 完全一致，截图差异极小（MAE 0.0029–0.0314）。未发现 Vulkan 专属功能故障。
- **CPU：与 ANGLE 同量级。** 采样均值 / 峰值都在单核 80–95% / 192–216% 区间；线程数 48–49，对比 ANGLE 173–175（少约 125 个线程）；`session-switch` 动作耗时略低（约 672 vs 774 ms），其余场景基本持平或略低。
- **GPU：两侧都不是瓶颈。** GPU 3D 占用均值 0.3–0.4%，峰值 Vulkan 7% / ANGLE 2–3%；Vulkan 专用显存峰值 113.5 MB（ANGLE 64.9 MB）、共享显存 67.2 MB（ANGLE 5.4 MB）、总提交 179.3 MB（ANGLE 71.3 MB）。
- **内存：Vulkan 显著更高。** 私有提交峰值 542–564 MB、WS 峰值 595–609 MB（ANGLE 428–433 MB / 489–501 MB）；托管堆基本持平（约 90–101 MB），增量全部来自原生 / 驱动 / WDDM 分配。私有提交峰值超出 COAX ≤500 MB 的目标。
- **回归风险：** 3/3 次 Vulkan 运行在 `image-attach` 收尾段出现 143–396 ms 阻断式 GC 暂停（长帧 147–292 ms），ANGLE 本轮 2 次 + 早先 2 次运行该段仅 3–9 ms（长帧 29–35 ms）；根因未核实。
- 因此保持默认 `AngleEgl → Software`；`Program.cs` 默认值不改。

## 2. 环境与口径

- 构建：当前 HEAD（未改任何代码），`artifacts\probe\bin\Coax.Desktop.exe`（`--mock --cwd D:\SDK\COAX`），`COAX_PROBE_PERF=1 COAX_PROBE_FAST=0`，窗口 1440×900。
- 机器：Windows，RTX 4070 12 GB（驱动 617.42），64 GB RAM；机器非独占，后台另有若干进程（VS Code 等）。
- 采样：`sample-proc.ps1 -Id <pid>` 按 PID 精确采样（约 500 ms 一档，GPU 计数每 1 s），指标来自 `Win32_PerfFormattedData_GPUPerformanceCounters_GPUEngine`（`engtype_3D` 与全引擎合计）和 `GPUProcessMemory`（Dedicated / Shared / TotalCommitted）。
- 轮次：Vulkan r1/r2/r3（r1 无采样 CSV），ANGLE v2/v3（同机同日），另取早先 ANGLE r11 / final 用于 `image-attach` 对照。

## 3. 后端确认与功能验证

- **模块确认**：Vulkan 启动 8 s 后进程加载 `Avalonia.Vulkan.dll, vulkan-1.dll, dxgi.dll, d3d11.dll, opengl32.dll`，没有 `libEGL.dll` / `libGLESv2.dll`。结合专用显存 70–114 MB 与 3D 引擎占用，确认 Vulkan 后端生效；未回退 Software（software 为 37 线程、GPU 占用 0）。stderr / err.txt 均为 0 字节。
- **探针**（`COAX_RENDER=vulkan`，`probe.ps1 shot <scene> -NoBuild -Full`）：

| 场景 | 结果 | 说明 |
|---|---:|---|
| `ui-surface` | 30/30 | 通过 |
| `a11y` | 11/11 | 通过 |
| `md-cards` | 5/5 | 通过 |
| `wallpaper` | 2/2 | 通过 |
| `visual` | 1/1 | 通过 |
| `selection` | 2/2 | 通过 |
| `diff-5k` | 14/14 | 通过 |
| `panes` | 6/6 | 通过 |
| `keys` | 4/4 | 通过 |
| `chat-column` | exit=2，无断言 | 与 ANGLE 同为 exit=2：探针报告不含 `ok=` 行（脚本既有形态）；两侧报告数值一致（`pane=436 column=396 columnMid=498 paneMid=498 ...`） |
| `agent-terminals` | exit=2，无断言 | 与 ANGLE 同为 exit=2：`[AT0] vm=<null>`，非 Vulkan 回归 |
| `source-control` | exit=2，无断言 | 与 ANGLE 同为 exit=2：`ready=False listMs=30030 branch= summary=没有变更 rows=0`，夹具 / 工作区问题，非 Vulkan 回归 |

- **布局与样式对照**：PerfProbe 产出的 `00-main.tree.txt`（66 KB）与 `00-main.style.txt`（15 KB）SHA256 在 Vulkan 与 ANGLE 间完全一致。
- **截图对照**（`pngdiff.py`，1440×900）：

| 截图 | MAE | 差值 >8 的像素 | 备注 |
|---|---:|---:|---|
| PerfProbe `00-main.png` | 0.0029–0.0043 | 76–102（0.006–0.008%） | 差异集中在底部 [105,885,117,893] 小字区域 |
| `72-perf-scenes.png` | 0.0049 | 154（0.012%） | — |
| `ui-surface` 5 张 | 0.0032–0.0120 | 77–535（0.006–0.041%） | 文本抗锯齿差异 |
| `chat-column-wide.png` | 0.0314 | 1409（0.109%） | 文本抗锯齿差异 |

  已目视查看 Vulkan 下的主界面、设置面板、diff-5k、keys 截图：画面完整，无黑块、撕裂、错位或字形异常；与 ANGLE 同位置截图视觉一致。

## 4. 性能与资源对比

### 4.1 PerfProbe 场景（3 次 Vulkan vs 2 次 ANGLE）

| 场景 | Vulkan（r1/r2/r3） | ANGLE（v2/v3） | 说明 |
|---|---|---|---|
| `session-switch` actMs | 624.2 / 670.1 / 672.3 | 775.1 / 773.6 | Vulkan 低约 100 ms；fmax 46.6–63.2 vs 54.6–62.3 |
| `stream-append` actMs / paintMs | 6.2–6.4 / 81.3–84.0 | 7.0–7.4 / 71.8–77.6 | fmax 81.4–84.0 vs 71.8–77.6，gt100 均 0 |
| `settings-scroll` actMs / fmax | 1261.6–1305.1 / 211.9–252.4 | 1352.6–1355.6 / 225.3–238.8 | 两侧均 long=2（gt100） |
| `overlay-open` actMs / fmax | 1452.4–1457.2 / 30.1–31.7 | 1482.2–1490.2 / 29.6–32.0 | — |
| `splitter` actMs / fmax | 459.7–479.7 / 30.4–54.5 | 486.1–510.1 / 30.8–31.9 | — |
| `image-attach` fmax / gcpauseMs | 291.5 / 147.3 / 156.3；395.7 / 143.2 / 156.5 | 29.1 / 35.0；7.0 / 5.9 | Vulkan 3/3 次长帧 gt100=1–2；早先 ANGLE r11/final 为 31.0 / 31.2，gcpause 3.1 / 9.1 |
| `font-switch` actMs / fmax | 366.1–386.2 / 43.5–52.3 | 371.6–398.7 / 38.0–45.4 | — |
| `code-block` paintMs / fmax | 85.6–93.4 / 91.2–93.5 | 88.1–93.6 / 93.6–102.6 | — |
| `multi-session` fmax / gcpauseMs | 108.1–109.3 / 125.6–126.4 | 141.4 / 157.1；149.2 / 138.2 | 两侧 `rowsA=11 rowsB=10` |
| 启动 `appMs` | 3498 / 4064 / 6375 | 2928 / 3443 | Vulkan 首轮冷启动更慢，后两轮接近；样本少，仅记录 |

### 4.2 进程采样：CPU 与线程数

| 轮次 | CPU 均值（单核%） | CPU 峰值 | 线程峰值 | 采样行数 |
|---|---:|---:|---:|---:|
| Vulkan r2 | 90.1 | 207.8 | 49 | 46 |
| Vulkan r3 | 80.4 | 192.0 | 49 | 37 |
| ANGLE v2 | 95.2 | 209.1 | 175 | 45 |
| ANGLE v3 | 88.4 | 215.7 | 175 | 45 |

CPU 占用在轮次波动范围内持平；Vulkan 线程数约为 ANGLE 的 28%。

### 4.3 内存与 GPU 显存

PerfProbe 结束时的内存行：

| 轮次 | WS (MB) | 私有提交 (MB) | heap (MB) | 线程 |
|---|---:|---:|---:|---:|
| Vulkan r1 | 581.0 | 530.2 | 92.9 | 48 |
| Vulkan r2 | 584.0 | 543.8 | 90.8 | 48 |
| Vulkan r3 | 597.4 | 560.6 | 98.8 | 48 |
| ANGLE v2 | 489.4 | 424.9 | 101.0 | 173 |
| ANGLE v3 | 481.2 | 421.9 | 100.2 | 173 |

采样峰值 / 均值（t ≥ 1 s）：

| 轮次 | 私有提交峰值 / 均值 | WS 峰值 / 均值 | 专用显存峰值 / 均值 | 共享显存峰值 / 均值 | GPU 总提交峰值 / 均值 |
|---|---|---|---|---|---|
| Vulkan r2 | 542.3 / 447.4 | 594.8 / 493.2 | 113.5 / 92.6 | 67.2 / 66.3 | 179.3 / 158.9 |
| Vulkan r3 | 564.1 / 488.7 | 609.1 / 521.4 | 113.5 / 96.1 | 67.2 / 66.6 | 179.3 / 162.7 |
| ANGLE v2 | 433.0 / 343.4 | 500.8 / 396.5 | 64.9 / 55.3 | 5.4 / 4.1 | 71.3 / 61.5 |
| ANGLE v3 | 428.5 / 340.2 | 489.3 / 379.7 | 63.7 / 52.9 | 5.3 / 3.9 | 69.9 / 58.7 |

- **GPU 利用率**：3D 引擎均值 Vulkan 0.35% / ANGLE 0.33%，峰值 Vulkan 7%（初始化 / 场景突发）、ANGLE 2–3%。
- **差值归因**：托管堆两侧持平（90–101 MB），Vulkan 的私有提交增量（+110–139 MB）与 GPU 共享显存（+62 MB）+ 专用显存（+49 MB）增量同量级；共享显存位于系统内存并计入进程私有提交。未用 ETW / RenderDoc 逐分配项拆解，属相关性判断。

## 5. 是否切换的结论

**不建议把默认渲染后端切换到 Vulkan**，保持 ANGLE 默认（`AngleEgl → Software`），`COAX_RENDER=vulkan` 保留为实验 / 诊断开关。

1. **内存代价与本项目目标冲突**：私有提交峰值 542–564 MB，超出 ≤500 MB 目标（ANGLE 428–433 MB）；WS +95–120 MB；GPU 总提交 +108 MB。
2. **存在未解释的回归**：`image-attach` 收尾 3/3 次出现 143–396 ms GC 暂停（Vulkan）vs 3–9 ms（ANGLE），直接影响交互流畅度。
3. **性能没有净收益**：CPU 占用持平、GPU 利用率两侧都极低、帧分布 f50/f95 一致；Vulkan 仅在 `session-switch` 动作耗时低约 100 ms（非渲染帧时，与原生内存 / 时序相关，未定位）。
4. **架构取舍**：Avalonia 的 Vulkan 路径不注册 WinUIComposition，只能走传统 swapchain / HWND 表面，失去 DWM 合成提交节拍；线程数从 173 降到 48 是其唯一明确优势。

复议条件：Avalonia 为 Vulkan 路径接入 WinUI 合成且共享显存回落；或内存预算放宽同时 `image-attach` GC 暂停定位并解决；或高刷 / 多显示器场景下 ANGLE 帧节拍出现问题。

## 6. 未验证与局限

- 未做真实模型回合（`-Live`）长跑，仅 mock PerfProbe 与探针。
- 采样 500 ms 粒度且机器非独占，小差值不构成结论。
- `image-attach` GC 暂停根因未定位（需 ETW / GC 事件对比 Vulkan 下的内存压力与 GC 触发时机）。
- `chat-column` / `source-control` / `agent-terminals` 在 ANGLE 与 Vulkan 下同为 exit=2（探针脚本或夹具问题），未作回归处理。
- 未对 Vulkan 抓 RenderDoc 帧；GPU 内部分配逐资源明细未核对。
