# 后台工作区操作：不要求先激活工作区（2026-12-25）

## 1. 目标

TODO 的 Start、Super agent 的 `todo.open` / `workflow.*` / `session.create`、通知里的「打开 TODO」与按工作区归属的 cron 作业，
都不再要求目标工作区是当前视图或曾经驻留。窗口按需为目标工作区建驻留状态与运行时，操作直接落在该工作区，不切当前视图。

保留的限制：右栏（Files / Terminal / SCM / Inspector）与主区会话流只显示当前工作区的数据；进入这些视图的导航
（左栏点击、历史会话、工作台运行记录、通知里的回报文档）仍会切工作区，因为切换本身就是动作。

## 2. 共用访问口

`ViewModels/MainWindowViewModel.WorkspaceAccess.cs`：

- `WorkspaceStateFor(path, create)`：当前工作区直接返回 `_state`；已驻留复用；其余在 `create` 时 `Host.Ensure(path)`
  （只建状态，不建运行时）。目录不存在返回 null。
- `EnsureWorkspaceRuntime(state)`：`state.Runtime` 为空时在后台 `BuildRuntime`，失败记日志返回 null。
- `EnsureWorkspaceRuntime(path)`：上两步的组合。

所有入口都在 UI 线程调用（TODO 命令、命令表 handler、cron 共享表回调均已封送 UI）。

## 3. 落点

| 入口 | 原行为 | 现行为 |
|---|---|---|
| TODO 行 Start（`TodoPageViewModel.StartTodoAsync` + `TodoAutopilotForWorkspace`） | 非当前 / 未驻留工作区返回 null，提示「switch to it first」 | 按需建该工作区运行时，取它的 `Autopilot` 直接启动；失败提示运行时不可用并指向日志 |
| `todo.open(workspace)` | 非当前工作区返回 `WORKSPACE_NOT_ACTIVE` | 校验工作区后直接打开窗口级聚合页，回执目标路径 |
| `workflow.*`（list / run / wait / stop / create / import / export / rename / delete / validate） | `EnsureWorkflowWorkspace` 要求当前工作区 | `TryResolveWorkflowTarget` 按目标工作区取 `WorkflowRunner`（运行时按需建）；`run` 对目标 state `EnsureServicesStarted`；列表刷新只对当前工作区做 |
| `session.create(workspace)` | 先 `AttachWorkspace` 把窗口切到目标工作区，再用 `autoRunPrompt` 发首回合 | 直接对目标 `WorkspaceState` 建会话；后台 `host.IsActive` 不放行 `autoRunPrompt`，改为建好后 `Controller.SendAsync(task.Trim())` |
| 通知「打开 TODO」 | 先 `SuperagentEnterWorkspaceAsync` 切工作区 | 直接打开聚合 TODO 页 |
| cron / turn 作业 | 目标工作区未驻留时 `OwnerFor` 返回 null，作业按「未驻留」跳过 | 窗口在启动预热与共享表变更时 `EnsureCronWorkspaceStates`：为每个真实作业工作区建驻留状态（`AutomationService` 是实例级的）；`automation.run` 也先补目标状态 |

TODO 页同时订阅 Start 过的其它工作区调度器（`_watched`），后台条目从 Pending → Running / Done 会按 500 ms 脏标记刷新；
页面关闭 / 冻结时与当前工作区的订阅一起退订。

## 4. 语义与副作用

- TODO 目标工作区第一次 Start 会构造一份运行时（桥 / MCP / worker 池 / 终端等）；该工作区随即成为驻留工作区、左栏可见，
  之后的 TODO / 会话 / 工作流复用同一份。
- cron 只为「有作业的真实工作区」建状态，不建运行时；真正跑 agent 段时由 `CreateSessionAsync(null, workspace: state)` 起会话。
- `AutomationTaskTracker` 的续体顺序改为「先通知异常 / 取消，再摘除任务」：观察 `Count == 0` 的调用方（含单测）不会再读到未写入的日志。

## 5. 验证

- `pwsh -File build.ps1 -Dev -Fast`：0 warning / 0 error。
- `dotnet test --filter "FullyQualifiedName~TodoWorkspaceStartTests|FullyQualifiedName~TodoAggregationTests|FullyQualifiedName~TodoAutopilotTests|FullyQualifiedName~Superagent|FullyQualifiedName~Automation"`：318 passed。
- 新增 `TodoWorkspaceStartTests`：
  - `Start_From_Another_Workspace_Asks_That_Workspace_And_Does_Not_Require_Switching`：Start 用行的归属工作区解析调度器，失败文案不再出现「switch」。
  - `TodoAutopilotForWorkspace_Builds_Background_Runtime_Without_Switching_View`：非驻留工作区拿到 `Autopilot`，`Cwd` 仍是原工作区，目标工作区进入驻留表。

## 6. 未改 / 后续

- `session.activate` / `close` / `set_pinned` 仍会先进入目标工作区：这些命令操作当前视图的会话页签，改成后台操作需要把页签逻辑下沉到 `WorkspaceState.SessionTabs`。
- `session.delete` 读 `_state.LeaderClaims` 判定另一个窗口的属主；跨工作区删除应改读目标工作区的 claim store（本轮未改）。
- 全量 `dotnet test` 仍有两条与本次无关的既有失败：`B4bDesignTokenTests.X11`（`Scoped.Sidebar.axaml` 9.5px）与
  `B2cLifecycleAuditTests`（`PtyHostClient.cs:387`、`MainWindow.Evidence.cs:2788` 的同步等待），涉及文件本轮均未改动。
