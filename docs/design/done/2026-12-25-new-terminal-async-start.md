# 右侧面板新建终端：把 PTY 启动移出 UI 线程（2026-12-25）

## 1. 结论

- 卡点：点「+」时 `NewTerminalTabCommand` → `TerminalViewModel.EnsureStarted()` →
  `StartControlSession()` → `TerminalSessionRegistry.Attach()` → `PtyHostClient.EnsureStarted()`，
  整段在 UI 线程同步跑；宿主握手失败时它先 `Thread.Sleep(120)` 轮询到 8 s 超时，再退回进程内宿主。
  本机实测每次新建终端把主线程占住 **8.0–8.1 s**，右侧面板连同窗口一起冻结。
- 改造：控件模式的启动改为 `EnsureStartedAsync()`——`BuildStartOptions` 之后整段「拉宿主 / 附着 PTY」放后台线程，
  主线程只翻 `StatusText = "Starting terminal…"`（终端面板顶栏已绑定该字段，作为占位反馈）；
  连接就绪后在 UI 线程落状态并经 `ControlConnectionReady` 交给面板 attach。
- 结果：点击命令的主线程耗时 **中位 12.5 ms / 最大 13.5 ms**（改造前中位 8051 ms），
  新建窗口内无 ≥100 ms 帧；首屏与键入回显照旧可用。

## 2. 取证（同一份探针，改造前后各跑一次）

探针：`desktop/Coax.Desktop/Views/MainWindow.NewTerminalProbe.cs`，入口 `COAX_PROBE_NEW_TERMINAL=1`，
报告 `67-new-terminal.probe.txt`。它在 UI 线程同步调 `NewTerminalTabCommand`，用 `Stopwatch` 量到的主线程
耗时即用户感受到的命令阻塞；帧间隔复用窗口 16 ms Render 采样器（`_frameGaps`）。
每次运行先关掉布局恢复出来的终端、量一次宿主可达性、再预热一轮新建 + 关闭，之后量 3 轮。

| 读数 | 改造前 | 改造后 |
|---|---|---|
| 点击命令主线程耗时 `blockMs` | `[8136.7, 8031.1, 8051.0]` ms | `[12.5, 13.5, 9.4]` ms |
| 新建窗口帧间隔 `frameMax` | `[8138.2, 8047.6, 8051.9]` ms | `[34.4, 52.0, 53.6]` ms |
| `gt100`（≥100 ms 帧数） | `3` | `0` |
| 首屏输出 `firstOutputMs` | `[8826.4, 8745.0, 8754.8]` | `[8094.5, 8211.9, 8189.7]` |
| 可输入（写入标记 → 回显） | 三轮全 True | 三轮全 True |
| 分段 `createTabMs` / `startSessionMs` | `2.0` / `8108.0` | `2.1` / `8100.6` |

分段归因（两个版本代码相同）：建视图模型 ~2 ms，`StartControlSession()` 8.1 s。
后者就是卡住 UI 的具体调用点；改造后它仍在，只是移到了后台线程。

产物：`artifacts/probe/newterm-before2/`（改造前，断言 2 项红）、`artifacts/probe/newterm-final2/`（改造后，10/10 绿，exit 0）。

## 3. 改动

- `ViewModels/TerminalViewModel.cs`：新增 `EnsureStartedAsync()` / `CompleteControlStart()` / `TryTakeControlConnection()` /
  `ControlStartPending` / `ControlConnectionReady` 事件与 `ControlStartMs` 读数；把 `StartControlSession()` 拆成
  「后台附着 `AttachControlSession`」+「UI 线程落状态 `ApplyControlAttachment`」；`Park` / `Shutdown` / `Restart`
  递增 `_startEpoch`，在途结果作废并释放连接。同步 `EnsureStarted()` 保留给探针 / 旧自绘路径，异步在途时不再起第二条连接。
- `Views/TerminalPanel.axaml.cs`：`EnsureAttached()` 先取已就绪连接，否则订阅 `ControlConnectionReady` 并请求后台启动，
  2 s 内没落地最多补试两拍；DataContext 变化 / 脱离可视树时解绑。
- `ViewModels/Workbench/WorkbenchViewModel.cs`、`ViewModels/MainWindowViewModel.cs`、`Views/MainWindow.FlyoutLayout.cs`：
  UI 入口（新建 / 按 profile 新建 / 重开已关闭 / 关页签后接位 / 页签激活 / 副组挂载）改走 `EnsureStartedAsync()`。
- `Services/TerminalHostPtyConnection.cs`：暴露 `Session`，让 UI 线程的落状态不再依赖后台线程写字段。
- `Views/MainWindow.Evidence.cs`：登记 `COAX_PROBE_NEW_TERMINAL` 探针分支。
- `ViewModels/MainWindowViewModel.CardProbes.cs`：两处 `UpdateWorkerRow` 调用补 `cwd` / `call` 参数——探针构建在本项开始前
  就编译失败（`error CS7036`），不修则无法产出任何探针证据。
- 测试：`Coax.Desktop.Tests/TerminalViewModelAsyncStartTests.cs`（4 例）——异步启动不阻塞调用方、在途时只附着一次、
  同步路径仍可附着、关闭后在途结果作废。

## 4. 验证

- `pwsh -File scripts/agent/probe.ps1 build`：0 warning / 0 error。
- `dotnet test --filter "FullyQualifiedName~Terminal|FullyQualifiedName~Workbench|FullyQualifiedName~DetailsTabs|FullyQualifiedName~PaneTree"`：
  110/110 通过。
- `pwsh -File build.ps1 -Dev -Fast`：0 warning / 0 error。
- 探针（mock，`--shot-exit`）：改造后 10/10 断言绿、exit 0；改造前同一探针 2 项红（`ui-thread-block` / `frame-stall`）。

## 5. 未解决 / 移交

- **独立 PTY 宿主在本机不可达**：探针里 `PtyHostClient.Shared.EnsureStarted()` 直接返回 `False`（~8.65 s 后超时），
  每次附着都退回进程内宿主（`HostDiagnostics` 为 `local pid=…`），于是首屏固定约 8 s。这与本次改动无关（改造前同样 8 s），
  但决定了「新建终端多久能看到 shell」。已作为独立问题记录，需要单独查宿主进程的管道握手。
  后续（2026-12-25）：根因是宿主控制应答缺 `.` 终止行，见 `done/2026-12-25-pty-host-handshake.md`；修好后同一探针
  `hostEnsure=True`、`HostDiagnostics` 全为 `remote pid=…`、首屏 8086–8190 ms → 643–751 ms。
- 新页签仍有一次 ~35–55 ms 的控件实体化（`TerminalPanel` + XTerm 控件首帧），改造前被 8 s 冻结掩盖；
  要再压到一帧内需要面板预热或控件复用，另立事项。
