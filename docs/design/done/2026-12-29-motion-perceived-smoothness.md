# 体感动效落地：按压反馈与滚轮插值（2026-12-29）

> 状态：已完成（本轮改动 + 其余项目的现状/取舍逐项对账）。
> 演示页：`docs/design/todo/2026-12-29-motion-demos.html`（单文件，CDN 引 GSAP / Flip / anime.js / Lenis）。

## 1. 本轮实现

| 项 | 落点 | 参数 | 旁路 / 退化 |
|---|---|---|---|
| 按压反馈 ≤100 ms | `Themes/CoaxControls.axaml` 末尾 8 个 `Button.*:pressed` | `Opacity 0.82` + `translateY(1px)`，松开立即回弹 | 与既有 `Button.iconBtn:pressed` 的 `scale(.94)` 同语义，不改动它 |
| 滚轮分格插值 | `Controls/TranscriptAutoScroll.cs` `OnWheel` / `TrySmoothWheel` / `WheelTick` | 一格 48 px，时间常数 55 ms，Render 优先级 16 ms 一帧 | 精度滚动（`|Δ|<0.9`）、`|Δ|>3`、带修饰键、指针在内层 `ScrollViewer`、`MotionPolicy` 关闭时全部走原生 |

实现要点：

- 先按原有语义收口模式（上滚 → Browsing，下滚到真底 → Following），再做插值；首屏 `Hydrating` 保持原生，避免与贴底保护窗打架。
- 浏览态插值时同步把 `_browseCeiling` 抬到目标偏移，否则 `WriteOffset` 会把每一帧夹回起点。
- 指针按下即 `StopWheelSmoothing()`：拖动滚动条 / 选中文本保持 1:1；`Hydrate()` 也会停止旧插值。
- `WheelTargetFor` / `IsNotchWheel` 抽成纯函数，单测覆盖方向、两端夹紧与触控板旁路。

## 2. 其余项目对账（演示页编号）

| 项 | COAX 现状 | 结论 |
|---|---|---|
| 2 乐观更新 | 发送即时回声（`MainWindow.Probes2` `CK6 liveEcho`）、TODO 页 1 s 节流的差量刷新 | 已具备，未重复实现 |
| 3 弹簧跟随 | `TranscriptAutoScroll.Tick`：`FollowK=0.25` 按 `dt` 归一化，临界阻尼手感 | 已具备；改物理模型会动探针的追帧断言，不做 |
| 5 虚拟列表缓冲 | `CacheLength=0.25`（主会话流）/ `1`（工作台列表） | 已具备；无空白帧读数支撑更大缓冲，不动（内存口径优先） |
| 6 追加行入场 | 现有面板不区分“新到达/回收复用”，未做（`BACKLOG.md` §14） | 未做 |`r`n| 7 共享元素过渡 | Avalonia 无 Flip；会话流是虚拟化列表，源元素常被回收 | 不适用，不做伪实现 |
| 8 面板进入/退出 | 浮层 / 模态进入 140–200 ms 已有；关闭多数直接 `IsVisible=false` | 进入已具备；退出动画需要改每个浮层的关闭路径，记 `BACKLOG.md` §14 |
| 9 新内容高亮脉冲 | 未聚焦窗口的 attention flash + 未读点 + TODO 倒数修复 | 已覆盖“新内容到达”的提示，不叠加行内闪光（避免噪声） |
| 10 边缘渐隐 | `TranscriptVeil`（WallpaperFade，20 px，底部）+ `RowHeightCache` 估算稳定 | 已具备 |
| 4 演示页 | 10 项（去掉流式 caret / 骨架 / 减少动效后），`?selftest=1` 8/8 | 已完成 |

## 3. 验证

- `pwsh -File build.ps1 -Dev -Fast -NoKill -NoElevate -OutDir artifacts\perf-ui\bin`：`Build succeeded`，0 Warning / 0 Error。
- `dotnet test … --filter "FullyQualifiedName~TranscriptAutoScrollTests"`：**6 passed / 0 failed**（含新增
  `WheelTarget_UsesStepAndClampsAtBothEnds`、`NotchGate_LetsOnlyDiscreteMouseNotchesThrough`）。
- 演示页：无头 Edge `?selftest=1` → **8/8**（press / optimistic ×2 / stagger / vk / flip / modal ×2）；截图见
  `artifacts/evidence/2026-12-29-motion/`。
- `probe.ps1 shot fold -NoBuild -Full`：**36/37**。`anchor.hydrating.wheel` 通过（该探针在滚轮后等 200 ms
  落定，避免把插值尾帧记成“流式追加跳动”）；唯一红项 `thought.end.chase round=1` 与此前基线一致
  （`已渲染帧=0px / landed=True reclaimed=False`），与本轮改动无交集。

## 4. 风险与手感校准

- 一格 48 px 是按 Windows 三行滚动的常见步长取的；若实机觉得“变慢/变快”，只改 `WheelStepPx` 一处。
- 插值总延迟约 120 ms；拖动滚动条与选中文本已旁路，不会出现“追不上手”。
- 内层滚动容器（代码块）按视觉父链识别，只对宿主之外的 `ScrollViewer` 生效。
