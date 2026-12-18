# 自动化任务目标直选 Super Agent（2026-12-16）

> 状态：已完成（2026-12-18 归档）。已落地（含 A 会话状态可读 / B 作业级渠道 / C 跨工作区巡检；2026-12-16 编译 0 warning / 0 error，
> `Superagent*` 单测 162 通过，`probe.ps1 shot automation-super -Full` 7/7 全绿；2026-12-17 AOT 修复后 `Superagent*` 163 通过）。
> 需求原话（2026-12-16）：「目标工作区直接增加Super Agent，没必要额外再弄一个开关吧？」；同日追加：「Super正忙时可以等到Super完成任务后空闲10分钟后派发，类似TODO列表的自动驾驶」；「先写TODO文档，不开工」。
> 目标链路：定时触发 → Super agent → 建 TODO / 派发会话 → 会话完成 TODO。其中「派发会话完成 TODO、未完成由自动驾驶重新认领」已由现有实现覆盖（用户确认是预期设计），本文只补第一环「定时触发 Super agent」。
> 关联：`done/2026-12-15-coax-superagent-single-session.md`、`done/2026-12-14-coax-todo-autopilot.md`、`done/2026-12-15-todo-complete-http-default.md`。

## 0. 结论摘要

1. 在「关联工作区」下拉里直接增加一项「Super Agent」，作业用 sentinel `@super` 写在既有 `CronJob.Workspace` 字段；不新增目标类型字段，不加启用开关。
2. 到点不再走 `OwnerFor` 的工作区投递，改由窗口注入的静态 Hook 在 UI 线程发一轮 Super 回合。
3. Super 正忙时不丢弃、不打断：作业进延迟派发队列；Super 回合结束、且用户与 Super 都空闲达到阈值（默认 10 分钟）后按入队顺序派发，与 TODO 自动驾驶「等空闲再接管」同口径。
4. Super 目标下 `task / script / input / precheck / channels / runAgent / reuseSession` 与 `turn` 触发都不适用：界面隐藏，保存时兜底拒绝。
5. 模型未就绪 / 无窗口宿主仍记跳过；延迟队列持久化，重启后继续等待。
6. 每轮「最多 1 个 create_session」限额照旧：一次触发最多派 1 个 TODO；Super 回合计入用户回合并清零自动继续链。

## 1. 现状核对（本轮证据）

| 事实 | 证据 |
|---|---|
| 「关联工作区」下拉来自注册表工作区 | `desktop/Coax.Desktop/ViewModels/MainWindowViewModel.Overlays.cs:1346-1359` |
| 下拉项只有 Path / Name | `desktop/Coax.Desktop/ViewModels/AutomationPageViewModel.cs:9-13` |
| 列表行工作区名按 Path 查表，找不到回落目录名 | `AutomationPageViewModel.cs:222-228` |
| 目标值写入 `CronJob.Workspace`，读写前先 `Normalize`（`Path.GetFullPath`） | `desktop/Coax.Desktop/Services/AutomationService.cs:14-26`、`:184-214`、`:711-715` |
| 到点按 `OwnerFor(job)` 找驻留工作区，找不到只记日志 | `AutomationService.cs:368-393`、`:659-675` |
| `runAgent` 段把提示词交给本工作区 `state.ActiveSession` | `desktop/Coax.Desktop/ViewModels/MainWindowViewModel.CronAgent.cs:39-60` |
| 「立即运行」同样按目标工作区投递 | `AutomationService.cs:255-284`、`AutomationPageViewModel.cs:240-247` |
| Super 忙标记在回合开始时置位，回合结束（完成 / 取消 / 异常）在 `finally` 复位 | `desktop/Coax.Desktop/Services/Superagent/SuperagentSession.cs:134`、`:173-181`、`:348-366` |
| 忙 / 空提示词时 `SendAsync` 直接返回 false；模型不可用也返回 false | `SuperagentSession.cs:142-167` |
| 每轮 create_session 限额 1 | `desktop/Coax.Desktop/ViewModels/MainWindowViewModel.Superagent.cs:458-466` |
| 作业 JSON 按原样字符串持久化 `workspace` | `AutomationService.cs:820-831` |
| Super 状态目录与原子写工具 | `desktop/Coax.Desktop/Services/Superagent/SuperagentStore.cs:84-98`、`AtomicFile.WriteAllText` |
| TODO 未完成由自动驾驶 `NextRunnable()` 重新认领并起新会话 | `desktop/Coax.Desktop/Services/Todo/TodoAutopilot.cs:398-458` |
| 用户活动源（对齐自动驾驶口径时可用） | `desktop/Coax.Desktop/Services/Todo/UserActivityProbe.cs:29-53` |

## 2. 范围

### 2.1 要做

- 下拉项、sentinel 存储、cron 到点与「立即运行」的派发、延迟派发队列、列表显示、保存校验。
- 单测 + 真实宿主探针（替身 Super 模型，不触网）。

### 2.2 不做（本轮）

- 不给 `CronJob` 加目标类型字段，也不做独立开关。
- Super 目标下不支持 `task / script / input / precheck / channels / runAgent / reuseSession` 与 `turn` 触发。
- 不做多 worker 并发派发、优先级、重试次数上限；队列按 `jobId` 合并。
- 不改 `create_automation` 工具（Super 给自己排期见 §8 P1）。
- 不改 TODO 派发的首回合回收口径；未完成由自动驾驶兜底（2026-12-16 用户确认）。
- 不把 Super 目标接进 `todoAutopilot` 配置段；两者独立开关、独立阈值。

## 3. 数据模型

- 常量 `AutomationService.SuperTarget = "@super"`；`Normalize` 命中 sentinel 时原样返回（比较前去空白与尾部分隔符，大小写不敏感）。
- `CronKey` 保持 `Normalize(job.Workspace) + "|" + job.Id`，sentinel 稳定即不会与工作区键冲突。
- `Owns(job)` 对 sentinel 返回 false：右栏自动化面板按工作区展示，Super 作业只在顶层自动化页（`AllJobs`）出现。
- `OwnerFor` 前置 sentinel 分支，交给静态 Hook；其余保持现状。
- 持久化兼容：旧版本读到 `workspace:"@super"` 会按「目标工作区未驻留」跳过，不崩溃、不丢条目。
- 工作区路径恰好是 `@super` 的极端情况：sentinel 判定按整串相等，且 Windows 绝对路径不可能等于 `@super`，不会误伤。

## 4. 投递契约

窗口注入的静态入口（桌面进程内单窗口）：

```csharp
public enum CronSuperOutcome { Sent, Queued, Unavailable }

public sealed record CronSuperDispatch(CronSuperOutcome Outcome, string? Reason = null);

public static Func<CronJob, CancellationToken, Task<CronSuperDispatch>>? SuperTurn { get; set; }
```

### 4.1 立即派发

- 调度线程调用 `SuperTurn(job)`；窗口侧 `_ui.InvokeAsync` 回 UI 线程，`EnsureSuperRuntime()` 后走 `SuperagentSession.SendAsync(job.Prompt)`。
- 条件：Hook 已注入、快照 `Available`、`!session.Busy`、提示词非空。
- 跳过（不入队）：Hook 未注入（「无窗口宿主」）、模型未就绪（「Super agent 模型未配置」）、提示词为空（「提示词为空」）。写 `CronSkipRecord` 与进程日志。
- 成功：日志 `[automation] cron <id> 到点 → Super agent（<n> 字）`；`LastRun` 在到点判定时已更新。

### 4.2 延迟派发队列（Super 忙）

- 到点或「立即运行」时 Super 在跑回合（或派发瞬间 `SendAsync` 返回 false 而模型可用）→ 作业按 `jobId` 入队，不丢弃、不打断当前回合。
- 队列项：`jobId / name / prompt / firedAt`。同一 `jobId` 只保留一条，后到覆盖提示词与时间（合并，不堆叠）。
- 触发判定（默认口径）：
  1. 队列非空；
  2. Super 不在跑回合，模型可用；
  3. `now - LastTurnEndedAt >= dispatchIdleMinutes`（默认 10 分钟）；
  4. `UserActivityProbe.Shared.Idle >= dispatchIdleMinutes`（`dispatchRequireUserIdle`，默认 true）。
- `LastTurnEndedAt` 取 Super 回合结束时刻（`SendAsync` 的 `finally` 复位处上报）；应用启动后尚未跑过回合时取启动时刻。
- 第 4 条就是 TODO 自动驾驶的「用户离开」口径。把 `dispatchRequireUserIdle` 设为 false 才退化为「只看 Super 空闲」。
- 派发顺序：`firedAt` 升序，每次 tick 只派一条；该回合结束后重新计时，再派下一条（等下一段 10 分钟空闲）。
- 调度：专用 15 s 轻量定时器（零模型调用），另在 Super 回合结束回调与页面「立即运行」后各补一次尝试。
- 持久化：`%LOCALAPPDATA%\Coax\superagent\dispatch-queue.json`（`AtomicFile.WriteAllText`，schema `{v:1, items:[...]}`）；重启恢复。
- 过期与上限：`firedAt` 超过 24 h 的条目丢弃并记 `CronSkipRecord`（「延迟派发过期」）；队列上限 20 条，超出丢最旧并记录。
- 配置（`agents.json`）：`superagent.dispatchIdleMinutes`（默认 10，夹取 1–240）、`superagent.dispatchRequireUserIdle`（默认 true）。与 `todoAutopilot.*` 完全独立。

## 5. UI 契约

- 下拉：`WorkspaceOptions` 首位插入 `new AutomationWorkspaceOption(AutomationService.SuperTarget, "Super Agent")`；「新建任务」默认仍选当前工作区，用户显式选择才生效。
- 选中 Super / 全部工作区时：触发方式锁定「定时」；隐藏前置检查 / 错过宽限 / 执行目标 / agent 段；飞书渠道保留（按渠道推送由 `job.Channels` 决定）；保存时对非空的不适用字段返回 `DraftError` 兜底，不依赖 XAML 可见性（现状「执行目标」段由 `IsTurnJob` 控制，见 `desktop/Coax.Desktop/Views/AutomationPageView.axaml:227-249`）。
- 列表：`WorkspaceName` 对 sentinel 返回「Super Agent」；筛选、搜索沿用现有字段。
- 「立即运行」走同一入口：Super 忙时入队并在 `StatusText` / toast 说明「已排队，等 Super 空闲 10 分钟后派发」。
- P1（可选）：自动化页显示队列条数（「N 条等待派发」）。

## 6. 验收

单测（预期类名 `AutomationSuperTargetTests` / `SuperagentDispatchQueueTests`）：

1. `Normalize("@super")` 原样、`CronKey` 稳定；`UpsertJob` 往返保留 sentinel。
2. `Owns` 对 sentinel 为 false，工作区作业不受影响。
3. 忙时入队；Super 与用户空闲都 ≥10 分钟才派发，任一未满不派发。
4. 同 `jobId` 两次触发合并为一条、提示词取最新、顺序按 `firedAt`。
5. 过期（>24 h）与超上限丢弃记 `CronSkipRecord`。
6. 队列文件往返（写入 / 重载 / 原子写无残留临时文件）。
7. 保存校验拒绝 `turn` 触发与 `task / script / runAgent / channels` 组合。
8. 旧 `cron.json`（无 sentinel）读取路径回归。
9. `dispatchRequireUserIdle=false` 时只看 Super 空闲；`UserActivityProbe.OverrideLastTouch` 可推进用户空闲用于覆盖判定。

真实宿主探针：`pwsh -File scripts/agent/probe.ps1 shot automation-super -Full`。新增 `COAX_PROBE_AUTOMATION_SUPER=1`，与 `COAX_PROBE_SUPERAGENT=1` 同时设置，复用替身聊天客户端，不触网；注入可控时钟推进 10 分钟阈值。

- AS1 下拉含「Super Agent」，位置稳定。
- AS2 用页面命令新建一条每分钟 Super 作业，`cron.json` 的 `workspace` 为 `@super`。
- AS3 重新打开页面后按 sentinel 回选 Super（编辑路径）。
- AS4 Super 空闲时「立即运行」→ Super 会话新增用户行与替身助手行，作业 `lastRun` 更新。
- AS5 Super 回合进行中再次「立即运行」→ 不新增会话行，队列文件出现 1 条。
- AS6 推进时钟至回合结束 + 10 分钟 → tick 派发，队列清空。
- AS7 Super 或用户未满 10 分钟（例如 9 分钟）→ tick 不派发；用户空闲用 `UserActivityProbe.OverrideLastTouch` 控制。
- AS8 同一作业连续触发两次 → 队列仍 1 条，提示词为最新。
- AS9 重启窗口后队列恢复，满足条件即派发；过期条目被丢弃。
- AS10 Super 目标下填写不适用字段被拒，错误文案可见。
- AS11 右栏某个工作区的提醒列表不含 Super 作业。

收尾：`build.ps1 -Dev -Fast` 0 warning / 0 error；报告 `94-automation-super.probe.txt`。

## 7. 风险与边界

- 延迟队列意味着 cron 只保证「到点尝试」，真正执行时间取决于用户与 Super 何时都空闲（默认要求用户离开 10 分钟）；需要到点尽快执行时，把 `dispatchRequireUserIdle` 设为 false。
- Super 回合若持续数小时，队列一直等待；24 h 过期兜底避免无限积压。
- 多开 Coax 时 cron 计时器、Super Hook 与队列都跟着取得调度租约的进程；另一个窗口的 Super 不会收到触发。与现有工作区作业是同一条限制。
- 队列项不区分工作区（Super 是全局会话）；提示词里需要工作区时由用户自己写清楚或让 Super 自行解析。

## 8. 关联待办（不进本批）

- P1（已完成，2026-12-16）：`create_automation` / `automation.create` 接受 `workspace="@super"` 与 `workspace="@all"`；全局目标只允许 cron。
- P2（已完成，2026-12-16）：Super 回合结束后按 `job.Channels` 推飞书卡片；未配置渠道的作业保持不推。
- P2：自动化页展示等待派发条数与「立即派发」命令。

## 9. 落地清单

| 文件 | 改动 |
|---|---|
| `desktop/Coax.Desktop/Services/AutomationService.cs` | sentinel 常量与判定、`Normalize` / `Owns` / `OwnerFor` 分支、`FireNow`、静态 Hook、跳过结果 |
| `desktop/Coax.Desktop/Services/Superagent/SuperagentDispatchQueue.cs` | 持久化队列、空闲判定、时钟与配置、过期与上限、跳过记录 |
| `desktop/Coax.Desktop/Services/Superagent/SuperagentSession.cs` | 回合结束上报 `LastTurnEndedAt`（只读属性 / 回调） |
| `desktop/Coax.Desktop/ViewModels/MainWindowViewModel.Overlays.cs` | 下拉首位插入 Super 项 |
| `desktop/Coax.Desktop/ViewModels/MainWindowViewModel.Superagent.cs`（或新 `*.AutomationSuper.cs`） | 注入 Hook、UI 线程派发、忙时入队、定时器接线 |
| `desktop/Coax.Desktop/ViewModels/AutomationPageViewModel.cs` | `IsSuperTarget`、`WorkspaceName` 映射、保存校验、立即运行文案 |
| `desktop/Coax.Desktop/Views/AutomationPageView.axaml` | Super 目标隐藏不适用字段 |
| `desktop/Coax.Desktop.Tests/Automation/*`、`Tests/Superagent/SuperagentDispatchQueueTests.cs` | §6 单测 |
| `desktop/Coax.Desktop/Views/MainWindow.AutomationSuperProbe.cs` + `scripts/agent/probe.ps1` | 探针实现与清单注册 |
| `docs/design/README.md` / `docs/design/BACKLOG.md` | 索引与总账（本文修订时同步） |

## 10. 实现记录（2026-12-16）

- 代码：`AutomationService` 的 sentinel / Hook / 跳过上报；`SuperagentDispatchQueue`（持久化、空闲门槛、24 h 过期、上限 20）；
  `MainWindowViewModel.AutomationSuper`（15 s tick、回合结束补一次、立即派发与入队）；`SuperagentSession.LastTurnEndedAt` + `TurnEnded`；
  自动化页下拉 / 保存校验 / 可见性。`create_automation` 未改（§8 P1）。
- 验证：`build.ps1 -Dev -Fast` 0 warning / 0 error（2026-12-16 20:53）。按用户要求未跑单测与探针；
  §6 的 `AutomationSuperTargetTests` / `SuperagentDispatchQueueTests` 与 `automation-super` 场景待补。

## 11. 闭环记录：会话状态 + 作业级渠道 + 跨工作区巡检（2026-12-16）

承接 TODO「支持每晚 23:30 巡检各工作区会话状态＋按渠道推飞书卡片」，三项落地：

### A. 会话状态可读

- `SuperagentRecentSessionInfo` 扩为 `{ id, title, updatedAt, busy, unread, status }`；
  `list_recent_sessions` 输出同字段（`SuperagentTools.cs`）。
- 数据源：磁盘会话元数据 + 驻留工作区的 `SessionRuntime`（按 `SessionId` / `LoadingSessionId` 匹配）；
  `busy = runtime.Busy`，`unread = runtime.Unread`（UI 同一字段），`status = running | unread | idle`。
  未打开会话没有未读状态，按 0 计；不读会话正文。
- 单测：`SuperagentTodoAutomationTests.ListRecentSessions_Includes_Busy_Unread_And_Status`。

### B. 作业级渠道

- `create_automation`（工具）与 `automation.create`（命令）新增可选 `channels: string[]`，去空白 / 去重后写入 `CronJob.Channels`；
  空数组 2026-12-18 起 = 不推送；`*` / `@all` = 全部启用渠道（见 `done/2026-12-18-channels-empty-means-no-push.md`）。`ISuperagentToolHost.SuperagentCreateAutomation` 同步扩参。
- Super 目标回合结束按 `job.Channels` 推卡片（`AutomationService.PushCardAsync`）；未配置渠道保持不推，兼容旧行为。
- 自动化页：Super / 全部工作区目标允许填写飞书渠道；保存校验只拒绝任务 / 脚本 / 前置检查 / agent 段。
- 单测：`CreateAutomation_Persists_Channels` / `CreateAutomation_Without_Channels_Keeps_Default_Semantics` /
  `Automation_Create_Command_Accepts_Channels_Array`。

### C. 跨工作区巡检

- 新增 sentinel `AutomationService.AllWorkspacesTarget = "@all"`；`Normalize` / `Owns` / 到点派发 / 立即运行按全局目标处理，
  仍复用延迟派发队列与「Super 回合结束 + 用户空闲 ≥ `dispatchIdleMinutes`」门禁。
- 自动化页下拉新增「全部工作区」；`CreateAutomationCoreAsync` 对 `@super` / `@all` 只允许 cron。
- 到点派发前 `MainWindowViewModel.AutomationSuper.BuildAllWorkspacesPatrol()` 遍历 `list_workspaces` 的驻留状态，
  由纯函数 `SuperagentWorkspacePatrol.Build` 生成卡片正文：按工作区分节列出运行中 / 已完成未查看会话
  （标题 + id + updatedAt）与无活动工作区清单；模型回答作为附加摘要。队列出队时按当时数据重建。
- 单测：`SuperagentWorkspacePatrolTests`（运行中 / 未读 / 无活动 / 不含正文字段）。

### 验收证据（本会话）

- `build.ps1 -Dev -Fast -OutDir artifacts\probe\bin -NoKill`：0 warning / 0 error（2026-12-16 22:42）。
- `dotnet test --filter FullyQualifiedName~Superagent`：162 passed / 0 failed。
- `pwsh -File scripts/agent/probe.ps1 shot automation-super -Full`：`total=7 pass=7 fail=0`，报告
  `artifacts/probe/last/94-automation-super.probe.txt`（AS0a 共享表可用、AS1 巡检正文、
  AS2 @all + channels 落盘、AS3 @super 仅 cron、AS4 10 分钟门禁、AS5 忙时入队合并）。
- 已知边界：`unread` 只覆盖进程内已打开的会话；跨进程 / 历史会话无未读信息。真实晚间作业需用户在带渠道配置的
  环境里新建（`workspace="@all"`, `cron="30 23 * * *"`, `channels=[...]`），探针不触网、不发真实卡片。

## 12. AOT 修复：create_automation 的 channels 参数（2026-12-17）

- 现象：`desktop\run-aot.ps1 -Live` 在 Super agent 首次发送时崩溃；`.NET Runtime` 事件日志为
  `System.NotSupportedException: NoMetadataForType, System.String[]`，栈为
  `AIFunctionFactory...GetParameterMarshaller → SuperagentTools.CreateTools → SuperagentSession.EnsureAgent`。
- 原因：工具参数写成 `string[]?`。NativeAOT 下 `AIFunctionFactory` 用 `AIJsonUtilities` 的源生成上下文解析参数元数据，
  该上下文只有 `IEnumerable<string>`、没有 `string[]`，发布又关闭了反射回退（`JsonSerializerIsReflectionEnabledByDefault=false`），
  因此首次建工具清单即抛异常；IL 构建带反射回退，不复现。
- 修复：工具参数改为 `IEnumerable<string>? channels`（JSON schema 仍是 array），core 调用前转 `List<string>`。
- 回归：`SuperagentTodoAutomationTests.CreateAutomation_ToolSignature_Resolves_With_SourceGenerated_Json_Context_Only`
  用仅源生成上下文构造工具，并走一次模型侧 JSON 数组封送。
- 验证：`build.ps1 -Dev -Fast` 0 warning / 0 error；`dotnet test --filter FullyQualifiedName~Superagent` 163 passed；
  独立输出目录的 AOT 包跑 `COAX_PROBE_SUPERAGENT=1` 探针 18/18 PASS（含 `SA2b/tools`、`SA4/send`）。

