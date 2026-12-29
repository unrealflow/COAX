# COAX — ChatACP 独立桌面版（Avalonia）

不依赖 VS Code、不依赖原版 ChatACP 扩展包的独立桌面实现。目标基准为
ChatACP 扩展（参照 `D:\SDK\ChatACP_Git` @ `4a693a9`，0.24.6），
各功能逻辑以 ChatACP 为唯一基准，通过「差异台账 + ACP 流量回放 + 磁盘产物对照」维持一致性。

## 结构

| 目录 | 内容 |
|---|---|
| `desktop/` | 全新 Avalonia 桌面端（`Coax.Desktop` 壳 + `Coax.Acp` 会话内核 + `Coax.Spike` 验证器 + `Coax.MockAgent` 零额度模拟 agent） |
| `server/ChatACP.WorkerServer.Core/` | 复用的 C# 核心资产（AcpClient、Workers、Workflow/Rhai、TextDiff、写管线等），桌面端 ProjectReference 引用 |
| `server/ChatACP.WorkerServer.Tests/` | Core 的单元测试 |
| `server/thirdparty/` | MCP 脚本（`*mcp.mjs`），由 Core 的 `AgentManager` 运行时加载 |
| `server/tests/TestAgent/` | Core 测试用的 echo-agent 假 agent |
| `docs/design/` | 设计文档（按待实现 / 已完成 / 废弃分类；索引见 `docs/design/README.md`） |
| `docs/rendering.md` | COAX 与 Avalonia 当前渲染管线的解释文档（渲染后端、合成模式、离屏层与抓帧） |

旧版遗留（Vue 3 SPA 浏览器面板、ASP.NET 宿主 `/api/*` RPC + SSE、WorkerCli 通知通道）已随
「彻底重构，不保留任何历史包袱」移除。

## 一键脚本（仓库根目录直接运行）

| 脚本 | 作用 | 常用调用 |
|---|---|---|
| `build.ps1` | 默认把**合规包**（`Release`、win-x64 自包含、无 PDB、≤200 MiB）发布到中间目录 `artifacts\win-x64-stage` + 编出 `Coax.MockAgent`；源码与参数未变且发布清单/文件哈希/编译 XAML 校验通过时直接跳过；stage 损坏时自动清理 Desktop RID 缓存重编 | `pwsh -File build.ps1`；`-SingleFile` 单文件形态；`-SingleFile -Compress` 压缩单文件（约 47 MiB）；`-Dev` 只做开发编译（保留 PDB）；`-Dev -Fast` 只编 `Coax.Desktop.csproj`；`-Force` 强制干净重编；`-Kill` 无条件结束运行中的实例；`-NoKill` 遇到占用直接退出码 3；`-Tests` 追跑 server 单测；`-Detailed` 详细日志 |
| `run.ps1` | 启动，默认用合规包 `artifacts\win-x64\Coax.Desktop.exe` + `--mock`（零额度）+ 工作目录=仓库根；启动前按发布清单校验 stage 与最终目录（文件哈希、编译 XAML、当前源码指纹），随后才复制/启动 | `pwsh -File run.ps1`；`-Dev` 改用开发产物 `bin\<cfg>\net10.0`；`-Live` 实发 agent；`-Cwd <dir>`；`-AutoRun "<文本>"`；`-Shot <dir> -ShotWait 30 -ShotExit -Wait`；`-NoBuild` |

`desktop/publish.ps1` 是发布实现：目录形态默认，发布后递归删除 `*.pdb`（SkiaSharp/HarfBuzzSharp 会带入
约 100 MiB 原生 PDB），并统计整包体积，残留 PDB 或超过 `-MaxSizeMB`（默认 200）即 `exit 1`。
实测默认产物：`FORM folder  runtime=win-x64  self-contained`、`SIZE 106.0 MiB  FILES 223  PDB 0`、`ELAPSED 7.0s`。

`build.ps1` 在编译/发布前只检查本次写入产物的占用：`artifacts\win-x64-stage` 里的 `*.exe` / `*.dll`、
`desktop\Coax.MockAgent\bin\<cfg>\net10.0\Coax.MockAgent.exe`，以及 `-Dev` 时的 `bin` 产物。
被实例锁住时自动结束对应实例（打印 `STOPPED pid=…`），再等到文件可写才开始（打印 `UNLOCKED waited=…s`），
20 s 内未解锁则打印 `BUILD-BLOCKED locked=…` 并以退出码 3 结束。`-NoKill` 关闭自动结束，
`-NoElevate` 关闭「普通权限结束不掉时提权 taskkill」这一兜底，`-Kill` 无条件结束 `Coax.Desktop` / `Coax.MockAgent`。
最终目录 `artifacts\win-x64` 不由 `build.ps1` 解锁：`run.ps1` 在复制 stage 之前解锁它并结束占用实例。

发布结束后 `publish.ps1` 在包目录根写 `.coax-package.json`：记录 runtime、源码指纹与参数、逐文件大小和 SHA256。
写清单前会检查必需文件（Desktop、AcpHost、SuperAgent、MockAgent 及运行时文件）和 `Coax.Desktop.dll` 里
的已编译 XAML 标记（`XamlClosure_*` 嵌套类型；单文件形态只查载体文件）；失败打印 `PACKAGE-INVALID` 并退出 1，
不会写形态标记或构建 stamp。校验助手在 `scripts/build/package-integrity.ps1`，被 build / publish / run 共用。

`build.ps1` 还带增量跳过：把 `desktop/`、`server/ChatACP.WorkerServer.Core/` 下的源文件内容（排除 `bin` / `obj`）、
`NuGet.config`、`build.ps1`、`scripts/build/*.ps1`、以及影响产物的参数（`-Configuration`、`-Dev`、`-Fast`、
`-SingleFile`、`-Compress`）算成指纹，成功后写到 `artifacts\.build-stamp-<变体>`。跳过还要求 stage 的清单和逐文件哈希通过；
若清单缺失、文件哈希不符或 DLL 缺编译 XAML，打印 `CLEAN-REBUILD reason=stage-invalid`，删除
`desktop\Coax.Desktop\bin|obj\<cfg>\net10.0\win-x64` 后重编（`-Force` 也走同样清理），避免死机留下的半成品被
MSBuild 增量缓存继续当成最新。下一次指纹一致且产物齐备就打印 `SKIP unchanged variant=…` 直接返回 0。

`run.ps1` 包模式启动前用清单校验 stage 和最终目录：逐文件 size/SHA256 一致、无清单外文件、必需的宿主/运行时文件齐全、
`Coax.Desktop.dll` 的编译 XAML 标记存在，并按清单里的参数对当前源码重新计算指纹确认不是旧版本。stage 无效、源码已变
或缺 MockAgent 时调用 `build.ps1`（只发 stage）；最终目录无效或清单哈希与 stage 不一致时才解锁最终目录
（结束占用实例，打印 `STOPPED` / `UNLOCKED`）并复制（打印 `STAGE-COPY`），复制后再校验一次。`-NoBuild` 仍执行最终目录
校验，失败打印 `LAUNCH-INVALID` 并以退出码 2 拒绝启动；`-NoStage` 直发最终目录时同样传入源码指纹。默认后台启动并打印 `STARTED pid=…`，
加 `-Wait` 前台等待且退出码即应用退出码。
`run.ps1 -Shot <dir> -ShotExit -Wait` 末行给出取证读数 `SHOT <dir>  png=…  err-bytes=…`（判据为 `exit=0` 与 `err-bytes=0`，png 张数仅打印；探针构建 2026-12-20 实测 `png=115`）。`-Shot` 会自动以探针构建（`-Probe`，未显式给 `-OutDir` 时产物落 `artifacts\probe\bin`）运行取证链路；`-NoBuild` 或显式 `-OutDir` 时所用产物须已是探针构建，否则以 `SHOT-NEEDS-PROBE` 退出码 2 快速失败（生产构建收到 `--shot*` 同样快速失败）。

## 环境变量（渲染与取证）

| 变量 | 取值 / 默认 | 含义 |
|---|---|---|
| `COAX_RENDER` | `angle`（默认，未设置 / 未知同此）、`gpu`、`vulkan`、`wgl`、`software` | 渲染后端。`angle` / `gpu` 用 ANGLE（`AngleEgl`）优先、失败按顺序回退 `Software`；`vulkan` / `wgl` 同理；`software` 仅用 Skia CPU 软件光栅（可选低内存模式：同构建实测约省 95 MB 专用提交、GPU 占用 0、线程数 173→37，但 `diff-5k` 探针两项滚动指标超阈值，不作为默认） |
| `COAX_COMPOSE` | `redirection`、`dxgi`、`direct`，未设置 / 未知用 `WinUIComposition` 优先并回退 `RedirectionSurface` | 合成模式 |
| `COAX_RENDERDOC_DIR` | 目录路径（默认未设置） | 设置后启用 RenderDoc 抓帧轮询：向该目录写 `trigger` 文件（空 / `1` / `trigger`、`multi N`、`start` / `end`、`discard`），协议与脚本见 `scripts/renderdoc/README.md` |
| `COAX_PROBE_PERF` | `1` 开启（配合 `COAX_PROBE_FAST=0`） | 跑 `72-perf-scenes` PerfProbe 场景并输出耗时 / 分配 / GC 读数 |
| `COAX_PROBE_FAST` | `1` 快探针档 | 跳过截图 / 布局树 / 样式转储，只跑采样与断言 |

默认渲染后端的实测与决策记录见 `docs/design/done/2026-12-23-gpu-render-perf-optimization.md`。

## 构建与验证

```powershell
cd D:\SDK\COAX
pwsh -File build.ps1 -Dev                            # 等价于下面的 desktop 手工命令（开发编译，保留 PDB）
cd desktop
dotnet build Coax.slnx -c Debug
dotnet run --project Coax.Spike -c Debug -- all      # 三个场景，末行输出 RESULT: PASS/FAIL
dotnet run --project Coax.Spike -c Debug -- basic D:\path\to\workdir
```

`RESULT: PASS` 判据：basic 需 `stopReason=end_turn` 且助手文本含 `COAX-BASIC-OK`；bridge 需反向计数
（`fs/read_text_file`、`fs/write_text_file`、`terminal/create`）非零且写读一致；billing 需
`_x.ai/billing` 返回额度。

Core 单测：

```powershell
cd server
dotnet build ChatACP.WorkerServer.slnx
dotnet test
```

## 运行

零额度启动（默认，走合规包）：`pwsh -File run.ps1`；开发改动后免发布：`pwsh -File run.ps1 -Dev`；
指定工作目录并自动发一轮：`pwsh -File run.ps1 -Cwd <dir> -AutoRun "<文本>"`；
实发 agent（消耗额度）：`pwsh -File run.ps1 -Live`。

发布合规包：`pwsh -File build.ps1` 发到中间目录 `artifacts/win-x64-stage`，`pwsh -File run.ps1` 解锁最终目录
并复制到 `artifacts/win-x64/Coax.Desktop.exe`（目录形态，win-x64 自包含、纯 IL、无 PDB、106 MiB，不含 VS Code / node 依赖）。加 `-R2R` 改发预编译形态
（包更大、冷启动更快）；单文件形态加 `-SingleFile`
（换包后首次启动约多 3.5 s 解压），再加 `-Compress` 约 47 MiB。

包体口径、启动耗实测与待修问题清单见 `docs/design/done/2026-11-14-coax-open-issues-and-startup.md`。

零额度开发通道（最终阶段才实发 agent）：`Coax.Desktop.exe --mock --cwd <dir> --autorun "<文本>" --wire <outdir>`
——`--mock` 下 worker 也用 `Coax.MockAgent`，建 worker / 跑 workflow 均不消耗额度。
UI 取证：`Coax.Desktop.exe --mock --shot <dir> --shot-wait <秒> [--shot-exit]`（需探针构建：`build.ps1 -Probe` 或 `run.ps1 -Shot`；生产构建收到 `--shot*` 以 `SHOT-NEEDS-PROBE` 退出码 2 快速失败）。
