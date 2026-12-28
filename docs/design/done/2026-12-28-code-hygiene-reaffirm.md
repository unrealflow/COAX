# 2026-12-28 代码卫生规则重申与清理（50-code-hygiene）

依据 `C:\Users\Administrator\.grok\rules\50-code-hygiene.md` 的 7 条规则，对 COAX（`D:\SDK\COAX`，main）做逐条重申，并删除一批零引用成员。行为零改动：只删无人使用的声明，未改任何执行路径。

工作区同时有 4 个自动会话在跑：本项开始时 `git status` 已有 29 个未提交路径（17 修改 + 12 新增）。本轮只改这些路径之外的文件，未触碰他人改动。

## 1. 逐条重申

| 条款原文 | COAX 现状 | 判定 | 本轮动作 |
|---|---|---|---|
| 1. **先找现有实现**：新增前先 grep 相邻目录，重复实现按无用代码处理 | 2026-11-27 起已把会话流行投影、工具调用合帧、会话路由、内存阈值收敛到共用契约（`TranscriptProjection` / `GrokToolCallMerge` / `SessionRouting` / `MemoryPolicy`）。本轮抽查 `Services/`、`Services/Todo/`、`Controls/`：只剩 1 处重复能力——`TranscriptVirtualizingPanel.SetTotalItemsForTest` 与 `SetRealizedForTest(firstIndex, elements, totalCount)` 写同一字段 `_testTotalCount` | 基本满足，1 处违反 | 删除 `SetTotalItemsForTest` |
| 2. **校验与兜底对应真实失败**：永不触发的 try/except、空 catch、fallback 直接删掉 | 全库 `catch { }` 40+ 处，逐个抽查均为 Dispose 句柄 / 关闭流 / 临时目录清理，且都带中文注释说明原因（`GrokConnection`、`GrokTerminalBridge`、测试的 `Directory.Delete`）。发现一处「写了但从不执行」的兜底：`MemoryGuard` 的 `GetProcessHeap` + `HeapCompact` 两个 P/Invoke 声明全库零调用（2026-12-03 内存文档把堆合并列为「保留」，但代码里没有接上调用点） | 基本满足，1 处违反 | 删除两个 extern 声明 |
| 3. **开关默认不加**：确需开关时说明真实场景与删除条件，只保留一种生效路径 | 全库约有 180 个 `COAX_*` 开关名（`git grep -o -E 'COAX_[A-Z0-9_]+'` 去重），绝大多数是探针 / 取证 / 故障注入（`COAX_PROBE_*` 占一半以上），场景写在 `scripts/agent/probe.ps1` 与 `AGENT.md §5.1`；生产行为开关（`COAX_RENDER`、`COAX_MEM_*`、`COAX_ASK_TIMEOUT_MS`）各自有文档 | 存量违反（数量大、清理需逐项确认） | 本轮新增 0 个、删除 0 个；整批清理列入 §6 后续 |
| 4. **测试只留真实路径**：重复用例、恒真断言、只测 mock 自身的用例不写 | desktop 单测 1500+；本轮扫出 5 个零引用的测试缝（删完后对应断言仍由真实路径覆盖） | 部分违反 | 删除 `SameEntrySetForTest`、`SetTotalItemsForTest`、`RefreshElapsedForTest`、`ResetEnterDiagnostics`；`GateEnteredForTest` 有 `B2cPendingQueueTests` 引用，保留 |
| 5. **定期删除存量**：按子目录小 PR 删死代码、静默吞错、重复工具函数，功能零增减 | 本轮即按这个口径做第一批：24 个成员、16 个文件、净 -143 行 | 满足（本轮执行） | 见 §2 |
| 6. **目录即约束**：按功能拆清目录与模块归属，新代码有唯一落点 | `desktop/Coax.Desktop` 已按 `Controls/`、`Services/{Ui,Todo,Superagent,…}/`、`ViewModels/<功能>/` 分部；`Coax.Acp` 按 `Grok/`、`Leader/`、`Host/` 分目录 | 满足 | 本轮新增 0 个文件、删除 0 个文件 |
| 7. **第三方代码走插件**：核心仓只留稳定接口与默认实现 | 终端控件（Iciclecreek）与 SukiUI 主题实验留在 core 的 `Themes/`、`Controls/`；RenderDoc / perf 脚本已在 `scripts/renderdoc/`，dsh 等参考实现只在外部目录 | 基本满足，1 项存量待决：SukiUI 7.0.1 实验引用的去留 | 本轮不改（删依赖属功能变更，需用户确认） |

## 2. 删除清单（24 个成员 / 16 个文件 / 净 -143 行）

判定口径：`git grep` 全仓（.cs / .axaml / .ps1 / .md）零引用，且不在 XAML 绑定、DI 注册、JSON 序列化、反射 / AOT 裁剪保留名单内。每一项都有 `grep` 命中数，`1` 表示只有声明本身。

| 文件 | 成员 | 命中 | 说明 |
|---|---|---|---|
| `Coax.Acp/TranscriptRecorder.cs` | `ToMarkdown()` | 1 | Markdown 导出实现被 2026-12 的会话档案导出取代 |
| `Coax.Acp/Leader/GrokLeaderDiscovery.cs` | `SandboxProfileFromConfig(string?)` | 1 | TOML 读取从未接线；沙箱判定统一走 `RequestedSandboxProfile`（3 处调用） |
| `Coax.Acp/Leader/GrokLeaderDiscovery.cs` | `DiscoverAsync(...)` | 1 | 「单端点」包装；全部调用方走 `DiscoverEndpointsAsync` |
| `Coax.Desktop/Services/Ui/UiPaint.cs` | `WithOpacity(UiColor, double)` | 1 | 半透明色现在由 `UiBrush` 构造参数直接给 |
| `Coax.Desktop/Services/MemoryGuard.cs` | `GetProcessHeap`（extern） | 1 | 无调用点 |
| `Coax.Desktop/Services/MemoryGuard.cs` | `HeapCompact`（extern） | 1 | 无调用点 |
| `Coax.Desktop/Services/MihomoApi.cs` | `PatchConfigsAsync` | 1 | PATCH /configs 未接线 |
| `Coax.Desktop/Services/MihomoApi.cs` | `GetProxyDelayAsync` | 1 | 延迟探测未接线 |
| `Coax.Desktop/Services/MihomoApi.cs` | `PatchAsync`（private） | 2 | 仅被 `PatchConfigsAsync` 调用，级联删除 |
| `Coax.Desktop/Services/MihomoApi.cs` | `DefaultTestUrl`（const） | 2 | 仅被 `GetProxyDelayAsync` 使用，级联删除 |
| `Coax.Desktop/Services/PaneTree.cs` | `EmptyLeaf()` | 1 | 读坏布局的兜底实际在 `Builder` 里另写 |
| `Coax.Desktop/Services/PendingUpdateQueue.cs` | `RetractSpillEntryLocked`（private） | 1 | 写盘失败走 `BreakSpillInjectedLocked` / 尾部队列，回退分支从未调用 |
| `Coax.Desktop/Services/SourceControlService.cs` | `ReadStatus(root, timeoutMs)` | 1 | 被 `ReadAllStatus` 取代（文件树徽标不带条数上限） |
| `Coax.Desktop/Services/Todo/TodoStore.cs` | `NoteTurnStarted(string)` | 1 | 回合推进只记 `BeginTurn` / `RevertTurn` / `NoteTurnEnded` |
| `Coax.Desktop/Services/Todo/TodoStore.cs` | `QueueBytes()` | 1 | 队列字节数改由诊断行直接读文件 |
| `Coax.Desktop/Services/FocusTrap.cs` | `ResetEnterDiagnostics()` | 1 | 诊断三个静态字段仍由 `Trap` 写入并打进 trace，只有重置入口没人用 |
| `Coax.Desktop/Services/AgentTerminals.cs` | `RefreshElapsedForTest()` | 1 | 1 s 计时器驱动的耗时刷新已有真实用例 |
| `Coax.Desktop/Services/AutomationService.cs` | `StopScheduler()` | 1 | 启停由 `AutomationCronHost` 负责；`StartScheduler` 仍被 `MainWindowViewModel.Runtime.cs:922` 调用，保留 |
| `Coax.Desktop/Controls/TranscriptAutoScroll.cs` | `SetPinThreshold` | 1 | 三个 attached property 只保留 getter；XAML 无 `PinThreshold=` 写法 |
| `Coax.Desktop/Controls/TranscriptAutoScroll.cs` | `SetSmoothDurationMs` | 1 | 同上 |
| `Coax.Desktop/Controls/TranscriptAutoScroll.cs` | `SetRespectMotionOff` | 1 | 同上 |
| `Coax.Desktop/Controls/TranscriptVirtualizingPanel.cs` | `SetTotalItemsForTest(int)` | 1 | 与 `SetRealizedForTest(..., totalCount)` 写同一字段 |
| `Coax.Desktop/Controls/MarkdownView.cs` | `TranslateFromHost(Point)` | 1 | 恒等于 `ToLocal`，无调用方 |
| `Coax.Desktop/ViewModels/SessionStream/SessionStreamViewModel.cs` | `SameEntrySetForTest` | 1 | `SameEntrySetChecksForTest` 计数由生产路径给出，无需直连缝 |

按可见性：`public` 13、`internal` 3、`private` 5、`extern` 2、`const` 1。

## 3. 保留项与理由

扫描出的零引用候选里，下面这些**不能删**，逐项留证：

- `[RelayCommand]` 方法（`TodoPageViewModel.*`、`WorkbenchViewModel.*`、`MainWindowViewModel.*` 等 100+ 项）：XAML 用 `Command="{Binding XxxCommand}"` 按名字引用，grep 方法名只命中声明是正常现象。判定依据是 `*.axaml` 里的 `XxxCommand` 命中。
- `PendingUpdateQueue.GateEnteredForTest`：`B2cPendingQueueTests.cs:245/267` 使用。
- `MemoryGuard` 其余 P/Invoke：`GetCurrentProcess` / `GetProcessMemoryInfo` / `GlobalMemoryStatusEx` 在调用点使用。
- `GrokLocation.IsWindows`：同文件 2 处使用（`grok.exe` 路径判定）。
- `GrokLeaderDiscovery.RequestedSandboxProfile`：`GrokConnection.cs` 3 处使用。
- `AutomationService.StartScheduler`：`MainWindowViewModel.Runtime.cs:922` 使用。
- `SourceControlService.ReadAllStatus` / `ReadStatusBar`：文件树徽标与 `GitStatusBarItem` 使用。
- `TranscriptRecorder.MaxEntries` / `SubagentTimeline.MaxEntries`：同名常量分属两个类型，各自在用。

## 4. 量化对照

| 指标 | 清理前 | 清理后 |
|---|---|---|
| desktop 源文件数（.cs + .axaml，排除 bin/obj） | 696 | 696 |
| desktop `.cs` 行数 | 206 909 | 206 766（-143） |
| 本轮触及文件 | — | 16（净删除） |
| 删除成员 | — | 24（public 13 / internal 3 / private 5 / extern 2 / const 1） |
| 新增文件 / 新增成员 | — | 0 / 0 |

## 5. 验证

- `build.ps1 -Dev -Fast`：`0 Warning(s) / 0 Error(s)`，`OUT …Coax.Desktop.exe`。
  过程中删 `StopScheduler` 时连带删了 `StartScheduler`，编译报 `CS1061 MainWindowViewModel.Runtime.cs(922,30)`；用 `git checkout --` 复原该文件后只删 `StopScheduler`，重编通过。误删到复原的间隔内没有其他写入。
- desktop 单测：见 §5.1。
- server 单测 6 例失败，与本轮无关：`ChatACP.WorkerServer.Tests.TurnHistory.TurnHistoryServiceTests` 断言中文（`1 个文件`、`非 Git 工作区`），生产已输出英文（`Restored to … (1 files)`、`Not a Git workspace`）。`git status -- server` 为空，本轮未改 server 任何文件，该失败在 HEAD 上已存在。

### 5.1 desktop 单测（按受影响分组）

本环境单条命令在 60 s 左右被终止，desktop 全量（1500+ 例，约 2 分 30 秒）跑不完，因此按受影响分组跑，全部 `--no-build` 复用本轮编译产物：

| 过滤条件 | 结果 |
|---|---|
| `FullyQualifiedName~Transcript` | 86 / 86 通过 |
| `FullyQualifiedName~Pending|~SessionStream` | 76 / 76 通过 |
| `FullyQualifiedName~Todo|~Automation|~SourceControl|~SCM|~Leader` | 197 / 197 通过 |
| 合计 | 359 / 359，0 失败 |

同一批过滤条件放宽到 `Ui|Markdown|Memory|FocusTrap|Pane` 后共 613 例，其中 3 例失败，均为 `B3_8UiRefactorTests` 的 XAML 文案守卫，与本轮无关：`e689cbc`（2026-12-25 行内编辑器）删掉了右侧新建 / 编辑抽屉并改了 `TodoPageView.axaml` 文案，X05（期望 3 个 `Close drawer`，实际 2）、X07（`Endpoint (any one)`）、X02（`Text="agent" ToolTip.Tip="AGENT"`）三条断言没跟着更新。判定依据：`git status` 对 `TodoPageView.axaml`、`NotificationChannelsPageView.axaml`、`MainWindow.axaml`、`B3_8UiRefactorTests.cs` 均为空（干净，属 HEAD 状态），本轮未改任何 `.axaml` 与界面文案。

测试工程的编译本身在 `dotnet test`（带构建）阶段完成，删除成员后 0 编译错误。未跑 full 全量为已知缺口。

## 6. 未覆盖与后续

- 本轮是「零引用成员」切片，没做全仓重复实现聚类（200k 行里同名 helper）与 XAML 样式键（`Themes/CoaxControls.axaml`）清点。
- `COAX_*` 开关存量约 180 个，按规则 3 需要逐项确认场景与删除条件，一批一批清；本轮未动。
- SukiUI 7.0.1 实验引用是否退出 core，属功能变更，需用户确认。
