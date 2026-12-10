# 2026-12-09 性能场景实测与体验问题清单（perf-scenes triage）

> 状态：已完成（2026-12-10 归档）。测量 + 定级 + 结论 + 复核轮收口；已修的严重体验问题见 §5，部分修 / 未修项逐条给复现路径与理由（§4）。
> 测量对象：`COAX_PROBE_PERF=1` 的 `RunPerfSceneProbeAsync`（`Views/MainWindow.PerfProbe.cs`）。
> 全部读数来自 `--mock` 影子实例，未附着、未重启用户正在运行的 `Coax.Desktop`。

## 0 结论摘要

| 场景 | 本轮读数（`artifacts\probe\bin`） | 对照读数（合并 dev2 后产物） | 定级 | 结论 |
|---|---|---|---|---|
| `settings-scroll` | fmax=436.9ms，gt100=2（216/437） | fmax=553.2ms，gt100=3（137/304/553） | 严重 | 未修，§4.1 |
| `multi-session` | fmax=269.3ms，alloc=465MB，gc0=26 | fmax=293.7ms，alloc=442MB，gc0=25 | 严重 | 部分修：流式落盘合并到 30 Hz；复核轮 fmax=214.6，alloc=469MB，见 §4.2 |
| `code-block` | paintMs=177.5，fmax=180.4 | paintMs=261.5，fmax=277.5 | 中 | 未修，§4.3 |
| `font-switch` | fmax=99.4，gt100=0 | fmax=184.7，gt100=4 | 中 | 未修，§4.4 |
| `stream-append` | fmax=66.8，gt100=0 | fmax=120.8，gt100=4 | 已收敛 | 观察，§4.5 |
| `session-switch` | fmax=61.5，gt100=0 | fmax=102.9，gt100=1 | 通过 | — |
| `overlay-open` | fmax=30.8 | fmax=39.7 | 通过 | — |
| `splitter` | fmax=31.9；单拍分配 5.9–11.8MB | fmax=47.5；单拍分配 5.9–11.6MB | 通过 | 列宽写入本身 0.1–0.4ms |
| `image-attach` | syncMs=2.2，attachMs=113.9，fmax=51.8 | syncMs=2.8，attachMs=205.3，fmax=98.2 | 通过 | 6MB 读盘不在 UI 线程 |

判读口径与 `MainWindow.PerfProbe.cs` 的注释一致：16ms 采样器下看 `>40ms` / `>100ms` 的帧数（`gt40` / `gt100`）与 `fmax`，
不看 `f95` 小数位。两次运行是同一份场景脚本、不同的影子产物与不同的运行时刻：这些场景本身有 100ms 级抖动，
因此单次读数只用于定级，不用来做「改前/改后」的定量结论（折叠与保留的改前/改后证据见 §5）。

## 1 环境与命令

| 项 | 值 |
|---|---|
| 仓库 / 分支 | `D:\SDK\COAX`，`main` @ `8776ad5` + 本轮文档改动 |
| SDK | .NET `10.0.300` |
| 运行形态 | 影子 IL 产物（`artifacts\probe\bin`）；`--mock` 零额度 |
| 夹具 | 4 条会话；场景间共用同一窗口 |

复现（两次产物各自跑一遍，输出目录换新名）：

```powershell
$repo = 'D:\SDK\COAX'
$shot = Join-Path $env:TEMP ('coax-perf-' + [guid]::NewGuid().ToString('N').Substring(0,8))
New-Item -ItemType Directory -Force -Path $shot | Out-Null
Copy-Item (Join-Path $repo 'artifacts\verify\dev2-merge\perf-scenes\home') (Join-Path $shot 'home') -Recurse
$env:CHATACP_HOME = Join-Path $shot 'home'
$env:COAX_PROBE_PERF = '1'; $env:COAX_PROBE_FAST = '0'
Start-Process -FilePath (Join-Path $repo 'artifacts\probe\bin\Coax.Desktop.exe') `
  -ArgumentList '--mock','--cwd',$repo,'--shot',$shot,'--shot-exit','--shot-quiet' -Wait
Get-Content (Join-Path $shot '72-perf-scenes.txt')
```

要点：`home` 必须是已初始化的目录（`coax-layout.json` / `coax-workspaces.json` 等）。空 `home` 时视图模型建不起来，
探针只写 `[P] vm=<null>` 并在 2s 内退出；该现象与性能无关。

CPU 剖析（可选，用于排除「UI 线程算力占满」）：

```powershell
dotnet-trace collect -p <pid> --profile dotnet-sampled-thread-time --duration 00:02:00 -o cpu.nettrace
dotnet-trace report cpu.nettrace topN -n 45 --inclusive
```

本轮结果：主线程（`Program.Main` → `Dispatcher.MainLoop`）在 22s 采样里占 3.81%，
`LayoutManager.ExecuteLayoutPass` 包含式 0.85%（约 190ms），进程 CPU 大头是 mock agent 管道读取（`ReadFile` 29.7%）。
说明这些长帧**不是**某个 UI 线程热点函数把 CPU 吃满，更可能与分配爆发 / GC 和布局峰值相关；
这是推测，需要分配栈（`gc-verbose` 或 `dotnet-gcdump`）才能坐实。

## 2 本轮读数原文（`artifacts\probe\bin`）

```text
scene=session-switch actMs=594.1 paintMs=0.8 inpMs=13.8 frames=45 f50=19.7 f95=47.0 fmax=61.5 gt40=4 gt100=0 gc0=5 gc2=1 allocMB=67.0
scene=stream-append actMs=50.7 paintMs=54.3 inpMs=4.0 frames=44 f50=17.0 f95=54.3 fmax=66.8 gt40=5 gt100=0 gc0=1 gc2=0 allocMB=33.1
scene=settings-scroll actMs=1510.7 paintMs=0.0 inpMs=2.2 frames=69 f50=17.3 f95=50.6 fmax=436.9 gt40=12 gt100=2 gc0=11 gc2=2 allocMB=159.2 long=2 settings-scroll:216,settings-scroll:437
scene=overlay-open actMs=1451.2 frames=110 fmax=30.8 gt100=0
scene=splitter actMs=404.8 frames=49 fmax=31.9 gt40=0 gt100=0 allocMB=82.2
splitter.diag 0:apply=0.2ms,alloc=11795KB ... 9:apply=0.2ms,alloc=5950KB
scene=image-attach actMs=314.6 frames=49 fmax=51.8 gt100=0
image-attach.extra attachMs=113.9 syncMs=2.2 pending=3
scene=font-switch actMs=455.4 frames=39 f50=29.8 f95=96.4 fmax=99.4 gt40=4 gt100=0 allocMB=49.0
scene=code-block actMs=2.9 paintMs=177.5 frames=42 fmax=180.4 gt100=1 allocMB=198.1 gc0=12
scene=multi-session actMs=2163.9 frames=213 f95=35.6 fmax=269.3 gt40=5 gt100=1 gc0=26 gc2=3 allocMB=465.4 long=1 multi-session:269
multi-session.extra rowsA=17 rowsB=17 tabs=4
```

对照产物 `artifacts\verify\dev2-merge\perf-scenes\72-perf-scenes.txt`（18:59 构建的另一份影子产物，同一份场景脚本）：

```text
scene=settings-scroll fmax=553.2 gt100=3 allocMB=152.7 long=3 settings-scroll:304,settings-scroll:553,settings-scroll:137
scene=font-switch  fmax=184.7 gt100=4 allocMB=47.5  long=4 font-switch:185,font-switch:170,font-switch:161,font-switch:167
scene=code-block   paintMs=261.5 fmax=277.5 allocMB=184.2
scene=multi-session fmax=293.7 gt100=2 allocMB=442.1 gc0=25
```

## 3 已核实的事实

- `settings-scroll` 与 `multi-session` 两次运行都超过 250ms 长帧；`code-block` 两次都在 177–278ms。
- `splitter` 每次写列宽（`ApplyLayoutColumns`）只花 0.1–0.4ms，但同一拍分配 5.9–11.8MB。
  这是「整窗布局/装饰重建的分配量」，不是列宽写入本身的开销。
- `image-attach` 的同步段 2.2–2.8ms：6MB 读盘与 Base64 已下沉，未压 UI 线程。
- `settings-scroll` 场景的滚动脚本是 17 次直接写 `ScrollViewer.Offset`（0→max→0），每次间隔 40ms；
  `gt100` 只出现在其中 2–3 次，且与 `gc2=2–3` 同窗。

## 4 未修项与不修理由

### 4.1 `settings-scroll`：设置页滚动出现 216–553ms 长帧

- **复现**：§1 命令；看 `scene=settings-scroll` 的 `long=` 与 `fmax`。
- **观测**：`actMs=1510.7` 里两次 >200ms 停顿；`allocMB≈153–159`、`gc0=11–12`、`gc2=2–3`。
- **已知边界**：整窗模糊早已去掉（`MainWindow.axaml:51` 注释：`overlayCard` 的遮罩改纯色），
  所以不是「每帧重算 BlurEffect」这类旧根因。
- **推测（未坐实）**：滚动触发整窗 layout / 装饰重建（`splitter.diag` 的单拍 6–12MB 分配为旁证），
  叠加 gen2 GC。要证实需要 `gc-verbose` 的分配栈或逐拍打点。
- **不修理由**：改动点会落在布局宿主（把设置卡移出主布局或固定其测量上下文），会改变卡片的布局与合成层，
  属于「外观 byte 级」风险；按项目纪律必须先有真机目视验收，不能在只有 mock 探针的轮次里改。

### 4.2 `multi-session`：两路并发流式时 269–294ms 长帧、442–465MB 分配

- **复现**：§1 命令；看 `scene=multi-session` 与 `multi-session.extra`。
- **观测**：`gc0=25–26`，`settle` 阶段出现 294ms 长帧，`rowsA=17 rowsB=17`。
- **复核轮读数**（同一场景脚本，当前工作树开发产物）：`fmax=214.6`、`gt100=3`、`allocMB=469.0`、
  `gc0=28`、`gc2=4`、`gcpauseMs=341.4`；步骤分配 `startA=32MB switch=11MB sendB+stream=157MB`。
- **已落地**：`SessionController.FlushStreamingRowsThrottled` 把流式文本写回合并到约 30 Hz
  （`COAX_STREAM_FLUSH_MS` 可覆盖）；新增 `multi-session.diag` 把「更新应用」与「流式落盘」分开计量：
  `A=apply=54/0.5MB/44ms flush=53/0.0MB/0ms`、`B=apply=50/0.5MB/11ms flush=49/1.3MB/7ms`。
  结论：flush 调用本身约 27 KB/次，不是 442–465 MB 大头；大头在文本变更后的整屏布局 / 装饰重建
  （`splitter.diag` 单拍 6–12 MB 为旁证）与随之而来的 gen2。
- **未修理由**：继续降流式频率（<30 Hz）会直接改变用户看到的文字节奏，与「体验优先」冲突；
  要根治需要把流式行的文本布局改成增量 / 缓存，或把会话流从整窗布局里隔离出来，属于布局宿主级改动，
  按项目纪律必须先有真机目视验收，不能在只有 mock 探针的轮次里改。mock 的增量速率也高于真实 agent。

### 4.3 `code-block`：300 行围栏一次性入场 177–278ms

- **复现**：§1 命令；看 `scene=code-block` 的 `paintMs` / `fmax`。
- **观测**：`actMs` 只有 2.9–4.3ms（添加行本身），重活在下一帧的 `paintMs=177.5–261.5`。
- **不修理由**：改成异步建块会改变行的出现顺序与占位，进而影响滚动锚定与「贴底跟随」，
  属于可感知的回退；一次性入场成本可接受。若后续要做，先在 `Controls/MarkdownBlock.cs` 的
  围栏解析上做分段/缓存，并保留首帧占位。

### 4.4 `font-switch`：改字号出现 4 个 100–185ms 长帧

- **复现**：§1 命令；看 `scene=font-switch` 的 `long=`（`font-switch:161…185`）。
- **现状**：五个字号属性已合并到下一拍只应用一次（`MainWindowViewModel.QueueApplyFonts`，注释见 `:11782`），
  所以不是「写六遍资源」的问题；剩余成本来自应用级 `DynamicResource` 的整树重新解析。
- **不修理由**：把 `Application.Resources` 的 20 个键改成 `MergedDictionaries` 换字典批写是可行方向，
  但 Avalonia 12 的通知粒度与查找顺序（本地字典优先）未在本轮验证，写错会表现为「字号不生效 / 闪回旧值」；
  改动收益（约 100ms，单次操作）与风险不成比例。

### 4.5 `stream-append`：已收敛，列观察项

- 本轮 `gt100=0`、`fmax=66.8`（对照产物 120.8 / gt100=4）。折叠与预算改动后 200 条快速追加不再超阈值。
- 结论：不改代码；后续若回归到 `gt100>0`，按 §1 命令复测。

## 5 已修：严重影响体验的问题（含前后证据）

| 问题 | 根因 | 修复 | 前后证据 |
|---|---|---|---|
| 载入历史会话后首次发送被挂起 | 探针在 `_vm` 就绪前执行；载入入口在忙碌回合里静默不执行 | `MainWindowViewModel.CanLoadSession()` 允许历史 worker；`RunLoadSessionProbeAsync` 等 `_vm` 与 `SessionText` 落地；`SessionController.SettleLoadedTurnAsync` 收尾载入回合 | 修前 `artifacts\verify\fold-parity\load-session-probe-autorun\51-load-session.probe.txt`：`loadedMatches=False`、`send.accepted=False`、`send.queued=1`；修后 `artifacts\verify\dev2-merge\load-session-probe-3\51-load-session.probe.txt`：`loadedMatches=True`、`sessionText=01a25a54-…`、`send.accepted=True`、`send.queued=0`、`send.awaitingUser=True`（mock 回合以提问卡收尾，故 `turnEnded=False`） |
| 思考结束时会话流来回滚 | 行高骤减后 `ScrollViewer` 夹回底部，下一片流式内容再追底 | `TranscriptAutoScroll` 收缩吸收：夹回量转成底部留白并还原 offset，增长时回吐 | `done/2026-12-09-thought-end-scroll-jank.md`：`thought.end.before/after` 的 `offset=7227→7227`、`rowTop=453→453`；`follow.smooth` 采样单调、`rebound=0.0` |
| 已展开的「显示更早」被预算裁回 | 裁剪下限只按行数，不看折叠底与已展开页 | `SessionRuntime.ProtectedStart`：已展开（`RevealedRows`）或窗口头钉住（`RowWindowPinned`）时冻结行级裁剪；会话档案与 Grok 档案翻页都钉住窗口头 | `Coax.Spike transcript` `FOLD-FLOOR-REVEAL-KEEP revealed=400 rows=1200 trimmed=0 headKept=True`、`FOLD-FLOOR-PIN rows=2000 trimmed=0 headKept=True`；折叠探针 31/31、`err.txt` 0 字节 |
| 长会话无上界增长 | 行数 / 字符 / 估算字节三套口径不一致 | `FoldFloor` + `ProtectedRowCeiling=1600` + 按已实现渲染行估算；最近 3 个回合合计超 1600 行时整段保留 | `FOLD-FLOOR-MEMORY perRow=480 bytes total=960448 rows=2000`；`FOLD-FLOOR-CEILING rows=3001 trimmed=0`、`FOLD-FLOOR-LAST-TURNS rows=1800 trimmed=4200` |

## 6 回归清单

- [x] `build.ps1 -Dev -Fast` → 0 Warning / 0 Error。
- [x] `dotnet test server\ChatACP.WorkerServer.Tests -c Release --filter "FullyQualifiedName~Fold"` → 137 passed / 0 failed。
- [x] 折叠探针全量 → EXIT 0、27 PNG、`err.txt` 0 字节、31/31。
- [x] `Coax.Spike transcript` → 15 项全绿（复核轮补 `LAST-TURNS` / `PIN`）。
- [x] 复核轮 perf 场景：同一份脚本，开发产物 `multi-session fmax=214.6 / allocMB=469.0 / gcpauseMs=341.4`；`settings-scroll 395.2`、`code-block 170.8`、`font-switch 129.2`（单次读数只用于定级）。
- [ ] 真机 `-Live` 下的字号切换、设置页滚动、并发多会话观感（本轮无额度，未验证）。

## 7 未验证 / 下一步

- §4.1 / §4.2 的根因仍是推断：`multi-session.diag` 已排除 flush 调用本身（约 27 KB/次），
  剩余大头指向文本变更后的「布局 / 装饰重建」；要坐实仍需分配栈或逐拍打点。
- 真机 `-Live` 的输入延迟与滚动观感未测；本轮 `inpMs` 全在 1.8–13.8ms。
- `PerfSceneAsync` 的 `allocMB` 是 `GC.GetTotalAllocatedBytes()` 的区间差，包含后台线程；
  用它对内排序可以，不能当成单场景的堆增量。
