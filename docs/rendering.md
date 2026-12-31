# COAX 与 Avalonia 渲染说明（2026-12-23）

> 范围：当前工作区 `Coax.Desktop`（Avalonia 12.1.4，本地补丁包 `12.1.4.1`，.NET 10）。
> 依据：`desktop/Coax.Desktop/Program.cs`、`App.axaml(.cs)`、`Views/MainWindow.axaml`、`Controls/*`、`Services/*`，
> 以及本机 `D:\SDK\Avalonia-12.1.4` 源码（`Win32Platform` / `Win32GlManager` / `WindowImpl` / `WinUiCompositorConnection` /
> `Avalonia.Win32.OpenGl.Angle` / `Avalonia.Base.Rendering.Composition` / `Avalonia.Skia`）。
> 性能实测、渲染后端决策与遗留项另见 `docs/design/done/2026-12-23-gpu-render-perf-optimization.md`。

## 1. 一句话结论

COAX 的界面是 **Avalonia 的视觉树 + 合成树**，2D 绘制由 **Skia** 完成。默认路径下：

- **绘制**：Skia GPU 渲染 → OpenGL ES 指令 → **ANGLE（EGL）翻译到 Direct3D 11** → 显卡；
- **呈现**：Avalonia 的 Win32 合成层使用 **Windows.UI.Composition（WinUIComposition，经 DWM 合成）**；
- **备用**：`COAX_RENDER=software` 时 Skia 改为 **CPU 软件光栅**，走经典 Win32 窗口重定向表面，不占用 GPU。

Avalonia 负责窗口、样式/模板、布局、动画、合成与调度；COAX 自己的代码主要决定“画什么”（自绘控件、壁纸/玻璃/阴影等离屏层、文本布局缓存）和“用什么后端”（`Program.cs` 的 `Win32PlatformOptions`）。

## 2. 端到端分层

```
UI 线程（Win32 消息 / Avalonia Dispatcher）
  XAML + ViewModel + 绑定（AvaloniaUseCompiledBindingsByDefault=true）
        │ 属性变化 → Layout（Measure / Arrange）→ 视觉树更新
        ▼
Avalonia Compositor（Avalonia.Base/Rendering/Composition）
  UI 线程更新合成树/动画 → 序列化命令给渲染线程（ServerCompositor）
        │
        ▼
渲染/合成线程（IRenderLoop 驱动，见 §4）
  ServerCompositor.Render → Avalonia.Skia（DrawingContextImpl / TextLayout / GlyphRun）
        │
        ├─ GPU：GlSkiaGpu → OpenGL ES 3.0/2.0（AngleOptions 默认配置）
        │        → ANGLE EGL（D3D11AngleWin32PlatformGraphics）
        │        → 呈现表面：WinUiCompositedWindowSurface（WinUIComposition）
        │                    或 EglGlPlatformSurface（RedirectionSurface 回退）
        │
        └─ 软件：Skia CPU 光栅 → FramebufferRenderTarget / 窗口帧缓冲（GDI 重定向）
        ▼
DWM / 显示
```

## 3. 渲染后端与合成模式

### 3.1 入口

`desktop/Coax.Desktop/Program.cs` 的 `BuildAvaloniaApp()`：

```csharp
.With(new Win32PlatformOptions
{
    RenderingMode = RenderModes(),      // COAX_RENDER 解析
    CompositionMode = CompositionModes(), // COAX_COMPOSE 解析
})
.With(new SkiaOptions { MaxGpuResourceSizeBytes = GpuResourceBytes() /* COAX_GPU_CACHE_MB */ })
.WithInterFont()
```

`RenderModesFor` / `CompositionModesFor` 是 `internal static` 纯函数（有 `ProgramRenderModeTests` 单测），对输入做 `Trim().ToLowerInvariant()` 归一：

| 环境变量 | 取值 | 结果（按优先级回退） |
|---|---|---|
| `COAX_RENDER` | 未设置 / 未知 / `angle` / `gpu` | `AngleEgl` → `Software`（默认） |
| | `vulkan` | `Vulkan` → `Software` |
| | `wgl` | `Wgl` → `Software` |
| | `software` | 仅 `Software` |
| `COAX_COMPOSE` | 未设置 / 未知 | `WinUIComposition` → `RedirectionSurface`（默认） |
| | `redirection` | `RedirectionSurface` |
| | `dxgi` | `LowLatencyDxgiSwapChain` |
| | `direct` | `DirectComposition` |

> 默认的合成回退链比 Avalonia 内置默认少了 `DirectComposition` 一档（`Win32PlatformOptions` 的默认是 WinUIComposition → DirectComposition → RedirectionSurface）。

### 3.2 Avalonia Win32 的选择逻辑（`src/Windows/Avalonia.Win32/Win32GlManager.cs`）

1. 按 `RenderingMode` 顺序遍历：
   - `Software`：直接返回 `null`（没有 `IPlatformGraphics`，即软件光栅）；**不会**再尝试后面的合成模式；
   - `AngleEgl`：`AngleWin32PlatformGraphicsFactory.TryCreate` 创建 `D3D11AngleWin32PlatformGraphics`（失败返回 null，继续下一档）；成功后才执行 `TryRegisterComposition(opts)`；
   - `Wgl` / `Vulkan`：对应 OpenGL / Vulkan 后端（COAX 默认不用；这两条路径不注册 WinUI/Direct 合成）。
2. 按 `CompositionMode` 顺序遍历（仅 D3D11 ANGLE 路径）：
   - `WinUIComposition`：`WinUiCompositorConnection.IsSupported() && TryCreateAndRegister()` 成功即用；
   - `DirectComposition` / `LowLatencyDxgiSwapChain`：COAX 默认列表里没有；
   - `RedirectionSurface`：什么都不注册，返回，走经典窗口表面。
3. ANGLE 细节（`src/Windows/Avalonia.Win32/AngleOptions.cs`，命名空间 `Avalonia.Win32`）：默认 `GlProfiles` 为 OpenGL ES 3.0、2.0；`AllowedPlatformApis` 默认 `null`，此时 `AngleWin32PlatformGraphicsFactory.TryCreate` 只尝试 **DirectX 11**（`new[] { AngleOptions.PlatformApi.DirectX11 }`），因此 COAX 的 GPU 路径是“GLES → ANGLE → D3D11”。ANGLE 是翻译层：GPU 实际执行的是 D3D11 命令（RenderDoc 抓到的 API 也是 D3D11）。

### 3.3 两条路径的窗口表面（`WindowImpl.cs`）

- **WinUIComposition（默认，AngleEgl + 支持的系统）**：`WinUiCompositorConnection` 同时注册 `IWindowsSurfaceFactory`（`RequiresNoRedirectionBitmap = true`）；`WindowImpl` 通过它创建 `WinUiCompositedWindowSurface`，把 Avalonia 画面作为 Windows.UI.Composition 的 surface 交给 DWM 合成。窗口不需要 Win32 重定向位图。
- **RedirectionSurface（AngleEgl 回退）**：没有 `IWindowsSurfaceFactory`，`WindowImpl` 对 ANGLE 走 `EglGlPlatformSurface`；窗口带标准重定向位图。**它仍是 GPU 路径，不是软件光栅。**
- **Software（`COAX_RENDER=software`，或 AngleEgl 创建失败后的回退）**：`IPlatformGraphics == null`，`_glSurface == null`，由 `FramebufferManager` + `FramebufferRenderTarget` 在内存位图上绘制，再通过 Win32 重定向表面贴到窗口。

## 4. 帧节拍（帧什么时候来）

- **WinUIComposition 路径**：`WinUiCompositorConnection` 在独立 STA 线程（`DwmRenderTimerLoop`）上创建 `Windows.UI.Composition.Compositor`，并把自己注册为 Avalonia 的 `IRenderLoop` 渲染定时器；每次 DWM 提交完成（`OnCommitCompleted`）触发 `_tick`，然后 `ScheduleNextCommit()` 排队下一帧。即刷新节奏跟随 Windows 合成器提交（支持高刷新率显示器）。
- **非 WinUI 路径（RedirectionSurface / Software）**：`Win32Platform.Initialize` 使用 `SleepLoopRenderTimer(60)`（`DefaultFramesPerSecond = 60`），由后台线程按 `DesiredFps` 休眠循环触发；`UpdateTimerFps()` 在初始化与 `WM_DISPLAYCHANGE` 时把 `DesiredFps` 设为 `max(60, 显示器最大刷新率)`（高刷屏会跟随）。`Win32PlatformOptions.ShouldRenderOnUIThread` 未启用（渲染在独立线程）。
- 渲染线程 `ServerCompositor` 是 `IRenderLoopTask`：每拍先消费 UI 线程提交的合成命令，再让各渲染目标出帧；“脏”的视觉变化才会产出新帧（没有变化时不解码/绘制新内容）。

## 5. COAX 的 Avalonia 配置

- **窗口**（`Views/MainWindow.axaml`）：默认 1440×900（最小 900×540）；`ExtendClientAreaToDecorationsHint=True`、`WindowDecorations=None`、`ExtendClientAreaTitleBarHeightHint=42`，即无系统标题栏、标题栏区域由 COAX 自绘（42 px）。未启用 Acrylic/Mica/`TransparencyLevelHint`，窗口底色、壁纸与玻璃效果均由应用自己绘制。
- **主题与样式**：`Semi.Avalonia 12.1.0.2` 控件主题 + `Themes/CoaxControls.axaml` + `Scoped.*.axaml` 作用域样式；颜色/圆角/字号/时长走 `Services/CoaxPalette.cs` 资源键。
- **字体**：`WithInterFont()` 注册 Inter；`App.axaml` 资源里 `CoaxFontUi`（默认 `LXGW WenKai, Cascadia Mono`）与 `CoaxFontMono`，启动时由 `CoaxFonts.Apply` 按 `agents.json` 覆盖全部字号/字体键；文本整形由 Skia 侧的 HarfBuzz 完成。
- **文本渲染**：`Controls/CoaxTextRender.cs` 提供 `Mode` / `Hinting` 两个附加属性（经 `TextOptions.SetTextRenderingMode` / `SetTextHintingMode` 写到 `Visual`；Avalonia 12 的 `TextOptions` 是 internal 结构属性，XAML 里设不到），`Themes/CoaxControls.axaml` 在 `Window` / `TextBlock` / `TextPresenter` / `SelectableTextBlock` / `TextBox` / `PopupRoot` 六类样式上统一声明 `Mode=Antialias`、`Hinting=None`（对应设计稿的 antialiased，并关闭字形网格拟合），避免 Skia 默认 ClearType 在界面小字上挂彩边。
- **样式性能补丁**：`App.Initialize` 设置 `Avalonia.Styling.StyleSettings.DeferClassOnlyStyles = true`（本地 `12.1.4.1` 补丁包，按类延迟附加“类型 + 普通类”选择器，降低每控件的样式实例开销；详见 `docs/design/done/2026-12-17-style-frame-attribution-todo.md`）。
- **Skia GPU 缓存**：`SkiaOptions.MaxGpuResourceSizeBytes` 默认沿用 Avalonia 默认 28 MB；`COAX_GPU_CACHE_MB=<MB>` 可覆盖（取证用）。
- **编译绑定**：`AvaloniaUseCompiledBindingsByDefault=true`。

## 6. COAX 自己的绘制与离屏层

Avalonia 的 Skia 渲染器负责把视觉树画进当前渲染目标；**带模糊的 `BoxShadow`、`BlurEffect`、`OpacityMask`** 会让 Skia 额外创建离屏层（`SaveLayer` 风格：先画进离屏 RT，再模糊/合成回主目标），这些层是 GPU 与 CPU 的主要额外成本。COAX 里现有来源：

- **自绘控件**（`override Render`）：`Controls/MarkdownView.cs`（整块 Markdown 用 `TextLayout` 自绘，代码块只在视口内绘制可见行）、`Controls/MathView.cs`、`Controls/MermaidView.cs`、`Controls/TerminalRowView.cs`、`Controls/WallpaperFade.cs`。终端的交互控件使用 `Iciclecreek.Avalonia.Terminal 4.1.4`（同样在 Avalonia 视觉树内绘制）。
- **阴影**（`Services/CoaxPalette.cs` 的 `CoaxShadow*` / `CoaxComposerFocusShadow`）：Skia 的 BoxShadow 在 `Blur > 0` 时按层走离屏模糊。`CoaxShadowComposer` 已把 4 层外投影收敛为 2 个模糊层（外加 1 px 描边与 inset 高光）；`CoaxComposerFocusShadow` 同样是 2 个模糊层（外加 3 px 焦点环与 1 px 描边，均为非模糊层）；其余卡片/弹层阴影为 1–2 个模糊层。
- **`Controls/BackdropGlass.cs`**：`nx backdrop-filter: blur()` 的等价物——不模糊兄弟节点，而是取窗口壁纸层对应子矩形重画“底 + 模糊壁纸 + 洗色”。仅当 `IsEffectivelyVisible`、`BlurRadius > 0.01` 且壁纸图层/画刷/边界有效时才挂 `BlurEffect`（`Clear()`/不可见时置空），默认无壁纸主题下不产生模糊离屏层。使用点（`MainWindow.axaml` 共 5 处）：`ChangesGlass`、`ComposerGlass`、主区导航与工作台导航（两处未命名玻璃，绑定 `MainWallpaperLayer`）以及 `WorkerComposerGlass`；另有顶层四页各 1 处 `BackdropGlass.glassLayer`（`TodoPageView` / `AutomationPageView` / `NotificationChannelsPageView` / `MailPageView`，互斥路由同屏最多 1 个可见，`LayerName=PageWallpaperLayer`，底层由 `Controls/PageBackdrop.cs` 铺 workersUiTheme 的「纯色底 + 壁纸 + 洗色」，玻璃上再叠 `CoaxGlassTint = Alpha(Panel, chromeOpacity)`）。
- **`Controls/WallpaperFade.cs`**：对话流底部 20 px 的渐隐（唯一使用点：`MainWindow.axaml` 的 `TranscriptVeil`，Height=20、底部对齐、`LayerName=ChatWallpaperLayer`）。有壁纸位图时用 `PushOpacityMask` 离屏层（按 `ArtKey` 缓存 `ImageBrush`/`SourceRect`，尺寸变化才重排重绘）；无壁纸且底色是纯色时改用纵向 `LinearGradientBrush` 直接填充，不建离屏层。
- **合成时保留的图层**：壁纸层 `ChatWallpaperLayer` / `MainWallpaperLayer`（`ShellTheme` 的壁纸 `Bitmap` + cover/focus 定位的 `ImageBrush`；壁纸缓存上限 2 项，淘汰时延后 `Dispose`）。设置/弹层整块内容位于 `OverlayHost`，`InflateOverlays()` 在首次打开任一浮层时才设置其 `Content`；设置卡剩余 6 张延迟挂载（`SettingsDeferredPolicy.CardSpecs` 共 7 张，`run` 立即挂载）。

## 7. 一帧在 GPU 上长什么样（RenderDoc 实测）

抓帧方式：`COAX_RENDERDOC_DIR=<dir>` 启动进程，向 `<dir>\trigger` 写内容（协议见 `scripts/renderdoc/README.md`），
用 `scripts/renderdoc/run-capture.ps1` 注入 `renderdoccmd` 并把 `.rdc` 拷回 `artifacts/renderdoc/`；
离线解析用 `qrenderdoc --python scripts/renderdoc/rdc_summarize.py` / `rdc_passes.py` / `rdc_rt_stats.py`。

本机 RTX 4070 / D3D11 / 1440×900 抓帧（`artifacts/renderdoc/coax-gpu-final.rdc`，聊天回复已显示的首屏）显示：

- **帧结构（`rdc_passes.py` 按 RT 资源 ID（`draw_rts`）+ depth 资源 ID（`depth_id`）做连续段分组，共 14 个 pass，按用途归为三类）**：
  1. 离屏层共 10 段、15 draw（全部先于主 pass 绘制）——分布在 5 张 `Skia_ResourceAllocatorRegister` 目标上：`ResourceId::229` / `232` / `440` / `444` 为 `512×128`，`ResourceId::220` 为 `512×256`；阴影/玻璃类的模糊图层（优化前同一位置有 10+ 个 512×128 / 256×64 图层与 `ConvolveGaussian` 模糊 pass）；
  2. 1 个主 `1440×900` pass（`ResourceId::281`，depth `ResourceId::54`；83 draw，约 4.7k 三角形，82/83 draw 开启混合）——Skia 主渲染目标 `R8G8B8A8_UNORM`（`ANGLE_TexStorage2D`，mips=11），画全部 UI 几何、圆角、文本图集；
  3. 3 个 `1440×900` 合成 pass（共 4 draw：2 + 1 + 1；`OffscreenBackBufferTexture` `ResourceId::48`，首段带 depth `ResourceId::51` → `BackBuffer` `ResourceId::36`）——WinUI 合成表面完成最终呈现。
- **主要纹理**：主渲染目标 `ANGLE_TexStorage2D`（1440×900，描述里 `mips=11`，即带完整 mip 链的 Skia surface；`scripts/renderdoc` 的 `approx_bytes` 按 mip 数线性粗估会偏大，显存以专用显存采样为准）、`BackBufferTexture` / `OffscreenBackBufferTexture`（B8G8R8A8）、两张 `D24S8` 深度/模板、`TextAtlas` 与 `SmallPathAtlas`（各 2048×2048 `R8_UNORM`，约 4 MB）、若干 `Skia_ResourceAllocatorRegister` 离屏层（512×256、512×128 等）。
- **负载量级**：采样进程 GPU 3D 引擎占用峰值 3–6%，专用显存峰值 60–74 MB；抓帧中 102 个 draw 的 `EventGPUDuration` 合计约 0.47 ms（`rdc_counters.py`，103 条计时含 1 条 `Present`；注意 `CounterValue` 要读 `.d`，读 `.u64`/`.f` 是位重解释的错误数值）。**GPU 不是瓶颈**：卡顿主要来自 CPU 侧（文本整形/布局、离屏层录制、通知风暴、流式行刷新、GC）。

> 抓帧时刻不同（例如回复显示前后）draw 总数不可直接比较；比较优化效果时以“离屏层 pass 数/类型”与同状态抓帧为准，§6 的离屏层收敛即按此口径验证。

## 8. 环境变量与工具速查

| 变量 | 作用 |
|---|---|
| `COAX_RENDER` | 渲染后端：`angle`（默认）/`gpu`/`vulkan`/`wgl`/`software`（§3.1） |
| `COAX_COMPOSE` | 合成模式：未设置默认 `WinUIComposition → RedirectionSurface`；可设 `redirection`/`dxgi`/`direct`（仅 ANGLE 路径有效） |
| `COAX_GPU_CACHE_MB` | Skia GPU 资源缓存上限（MB），默认 28 |
| `COAX_RENDERDOC_DIR` | 启用应用内 RenderDoc 抓帧触发器（`Services/RenderDocCapture.cs`） |
| `COAX_PROBE_PERF=1`（配合 `COAX_PROBE_FAST=0`） | 跑 `72-perf-scenes` 性能场景并输出帧时/分配/GC/内存诊断 |
| `COAX_NO_APP_STYLES=1` | 取证：去掉应用级样式只留 Semi 控件主题 |
| `COAX_START_TRACE=<file>` | 启动分段计时 |

`scripts/renderdoc/`：`run-capture.ps1`（注入 + trigger + 拷回 `.rdc`）、`rdc_summarize.py` / `rdc_passes.py` / `rdc_rt_stats.py` / `rdc_counters.py` / `rdc_last_rt.py` / `show_*.py`（离线解析）、`pngdiff.py`（截图逐像素差）、`sample-proc.ps1`（进程 CPU/内存/GPU 采样）、`run-perf.ps1`（PerfProbe 复测）、`summarize_perf.py`（跨轮场景对比表）。说明见 `scripts/renderdoc/README.md`。

## 9. 常见疑问

- **Vulkan 后端（`COAX_RENDER=vulkan`）**：走 `Avalonia.Vulkan`（`vulkan-1.dll`）的 Skia Vulkan 渲染，未注册 WinUIComposition，使用传统 swapchain / HWND 表面（见 §3.2）。同构建评估：功能探针全过、界面截图与 ANGLE 视觉一致、CPU 占用持平、线程数 48 vs 173；但私有提交峰值高约 110–139 MB（542–564 vs 428–433 MB）、共享显存 67 vs 5 MB，且 `image-attach` 出现 143–396 ms GC 暂停长帧。结论为保持 ANGLE 默认，Vulkan 保留为实验开关（详见 `docs/design/done/2026-12-23-vulkan-render-backend-evaluation.md`）。
- **“ANGLE” 是什么？** 不是独立渲染器：它是把 OpenGL ES 调用翻译为 Direct3D 11 的层；COAX 默认让 Avalonia 的 GL 渲染走 ANGLE，从而落在 D3D11 与 NVIDIA 驱动上，抓帧看到的 API 是 D3D11。
- **`RedirectionSurface` 等于软件渲染吗？** 不等。它只决定“窗口表面如何呈现”（经典 HWND 重定向位图 vs WinUI 合成表面）；ANGLE + RedirectionSurface 仍然用 GPU 绘制。
- **软件光栅模式**：`COAX_RENDER=software` 时 Skia 在 CPU 上光栅化并走 `FramebufferManager`；GPU 占用为 0、线程数明显更少、同构建实测约省 95 MB 私有提交，但 `diff-5k` 滚动两项指标超阈值，因此保持为可选低内存模式，默认仍是 ANGLE（详见 `docs/design/done/2026-12-23-gpu-render-perf-optimization.md`）。
- **为什么抓帧有 11 mips 的主纹理/54 MB 的 approx？** 1440×900 的 Skia surface 描述带完整 mip 链；`rdc_summarize.py` 的近似公式按“每级同尺寸”粗估，仅供参考，真实占用看 `GPUProcessMemory`/专用显存采样。
- **改渲染设置后怎么取证？** `COAX_PROBE_PERF=1` 跑 PerfProbe；`run-capture.ps1` 抓帧后 `rdc_summarize.py`/`rdc_passes.py` 对比离屏 pass；`sample-proc.ps1` 看 GPU/内存峰值；改动前先确认不需要 CI AOT 门禁时也保持 `build.ps1 -Dev -Fast` 0 warning/0 error。
