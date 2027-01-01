# New Session 原地替换当前会话（2027-01-01）

> 状态：**已完成（2027-01-01，真实宿主探针通过）**。

## 0. 合同（5 行）

- **目标**：点击 Chat 右上角 New Session（以及共用 `NewSessionCommand` 的 Ctrl+N / 命令面板）时，原地用全新对话替换当前工作区会话：标签位置与会话数不变，旧会话完整关闭释放进程与句柄，新会话占据原位并激活，标题、对话流与注入状态属于新会话；Master / Worker / 普通会话预设都保持各自身份与目录。Worker 原地替换与新建 Worker 一样按 `.wci/worktree-links.json` 检查并刷新复用链接，缺配置 / 非法配置时本次替换失败并保留旧 Worker。
- **非目标**：不改双击工作区、`LaunchAgentCommand`、`StartNewAgent` 与 `ProbeNewSessionAsync` 的「新开额外会话」语义；不改主从槽位分配规则与标签排序；不改 Super / Coordinator 表面的新对话；不新增单元测试。
- **验收证据**：`pwsh -NoProfile -File build.ps1 -Dev -Fast` 0 warning / 0 error；`master-worker` 全量探针（dev2 的 MW14a–MW14d + 本改动的 MW16 / MW16a / MW16b / MW16c / MW16d / MW17）核对标签数、会话数、旧运行时关闭、新身份 / 槽位 / 目录 / 注入 / 失败保留，以及 Worker 原地替换缺配置保留旧会话、配置有效时刷新链接；真实 `.wci/master-worker.json` 不被探针污染。
- **允许放宽项**：无。
- **时间盒**：1 个批次完成实现、探针与构建验证。

## 1. 实现

- `MainWindowViewModel.AgentRuntime.cs`
  - `NewSessionInContextAsync` 在非 Super 表面改走 `ReplaceActiveSessionInPlaceAsync`：当前有活动会话时调用 `CreateSessionRuntimeAsync(null, null, null, current, workspace, activate: true, replaceWithNewSession: true)`；没有活动会话时仍走普通 `CreateSessionAsync(null)`。
  - Super 表面分支仍调用 `StartAgentConversationAsync()`，行为不变。
- `SessionController.cs`
  - `CreateAsync` 增加 `replaceWithNewSession` 模式（`freshReplacement = replaceWithNewSession && replacing is not null && loadSessionId is null`）。
  - 原地新对话复用 `replacing.LocalId`（标签位置与标签行不变），但标题不继承旧值，预设与启动配置走当前界面 `BuildLaunchProfile`，`SuppressActivation` 不再继承旧 Worker 的后台标记，执行目录由槽位绑定目录（Master = 工作区根、Worker = `devN`）或工作区根目录决定。
  - 成功时走新钩子 `RetireReplacedForNewSessionAsync`：清空旧队列 / 续跑计数，调用 `TeardownSessionRuntimeAsync` 完整关闭旧会话（不迁移队列、不把旧标题 / 旧连接留给新会话）；槽位仍由新会话在 `onSessionIdentitySet` 中 `BindSlotSession` 接续并重置首次注入标记。
  - 失败时走新钩子 `RestoreReplacedForNewSessionFailedAsync`：把原会话按原位放回、保持原会话流 / 队列 / 可用状态并恢复活动投影；不把原会话标记成恢复失败。
- `MainWindowViewModel.Agent.cs`
  - `CreateSessionRuntimeAsync` 同时保留 dev2 的 `workerLinksPrepared` 与新的 `replaceWithNewSession` 参数；原地替换前记录槽位快照，若新会话在身份绑定后失败，通过 `MasterWorkerStore.RestoreSlotSnapshot` 回滚槽位绑定。`reservedByUs` 释放分支对原地替换保持关闭，不释放原槽位。
  - 链接检查覆盖三种入口：新建 Worker（`replacing is null`）、`worker_create`（`workerLinksPrepared: true` 不重复同步）、Worker 原地替换（`freshReplacement && slot.Role == "worker"`）。Worker 原地替换复用 `WorktreeLinks.EnsureWorkerSlot`：配置合法则刷新槽位目录联接后继续；失败时在 `SessionController` detach 之前返回 null，原 Worker 不关闭、槽位绑定与快照不变，toast 与日志输出链接层的含 `.wci/worktree-links.json` 完整路径与配置方法的提示；Master 原地替换与普通会话不进入该检查。
  - 实现 `RetireReplacedForNewSessionAsync` 与 `RestoreReplacedForNewSessionFailedAsync`。
- `SessionController` / `SessionHostContracts.cs` / `SessionHostAdapter.cs` / `Coax.Spike/TurnStopScenario.cs`
  - 为生命周期宿主新增上述两个钩子并补齐 Spike stub。
- `MasterWorker.cs` / `MasterWorkerStore.cs`
  - `OnMasterWorkerTurnEnded` 跳过已从工作区移除的旧会话迟到收尾；异步完成通知写入前确认槽位仍由同一存活 Worker 会话持有，避免旧 Worker 迟到完成覆盖原地替换后的新绑定。
  - 新增 `MasterWorkerStore.RestoreSlotSnapshot` 用于失败回滚。
- `MainWindowViewModel.Overlays.cs`
  - 命令面板 `New session` 改为与页头 / Ctrl+N 同一入口 `NewSessionInContextAsync()`，工作区表面同样原地替换（Super 表面仍开新对话）。
- `MainWindow.MasterWorkerProbe.cs`
  - 本改动新增断言改名为 MW16 / MW16a / MW16b / MW16c / MW16d / MW17（不与 dev2 的 MW14a–MW14d 重名）；同时把既有 MW12c / MW12d 关闭 Master 的等待条件补上「活动会话已清空」，消除历史重开误走活动连接加载的时序竞态。
  - MW16：缺 `worktree-links.json` 时 Master 原地替换仍成功；MW16a：缺配置时 Worker 原地替换失败并保留原 Worker，toast / 日志含配置路径与写法；MW16b：配置有效时 Worker 原地替换成功，新增 `linked-refresh` 联接、清理过期 `assets/cache` 联接，并继续校验槽位 / 注入；MW16c：缺配置不影响普通会话原地替换；MW16d / MW17 维持原有新增会话与失败保留验证。

## 2. 验收证据

### 2.1 构建

命令：`pwsh -NoProfile -File build.ps1 -Dev -Fast`

结果：`Coax.Desktop.csproj`、`Coax.MockAgent`、`Coax.MailService`、`Coax.AgentHost`、`Coax.AcpHost` 全部 `0 个警告 / 0 个错误`，`OUT` 产物已生成。

### 2.2 主从工作区全量探针

命令（与另一工作区并行运行时用私有 `TEMP`/`TMP` 隔离）：

```powershell
$env:TEMP = Join-Path $env:LOCALAPPDATA 'Temp\dev1-probe-tmp3'
$env:TMP = $env:TEMP
pwsh -NoProfile -File scripts/agent/probe.ps1 shot master-worker -NoBuild -Full -Dir artifacts\probe\last
```

结果：`artifacts/probe/last/probe.json`：

```json
{
  "probe": "master-worker",
  "total": 45,
  "passed": 45,
  "failed": 0,
  "incomplete": false,
  "elapsedMs": 99617
}
```

报告尾部：`[MW99] RESULT: PASS pass=44 fail=0`。本轮断言全部通过：

- `MW14a/invalid-config-rejected`：9 种非法 `.wci/worktree-links.json` 均返回 `WORKTREE_LINKS_NOT_CONFIGURED`，不泄漏槽位 / 会话，已有 dev1 链接不受影响。
- `MW14b/config-change-refresh`：修改配置后 `worker_create` 刷新 dev1 链接（共享目录 / 新目录联接正确，过期链接移除）。
- `MW14c/conflict-no-overwrite`：目标已有普通目录时拒绝覆盖并保留用户数据，不泄漏槽位。
- `MW14d/existing-sessions-unaffected`：缺配置时已有 Master / Worker 仍可收发消息，新 Worker 创建被拒绝且不泄漏槽位。
- `MW16/master-inplace-new-session`：无 `worktree-links.json` 配置下 Master 原地替换仍成功；`sessions=2`、`tabs=2`、标签顺序不变、槽位仍为 `[master,dev0]`、无新增 dev 目录；旧会话 `oldDetached=True`、`oldClosed=True`；新会话 `alive=True`、`rows=0`、`title=session-2`、`role=master slot=master`、`exec=工作区根`、`badge=Master`、`servers` 含 `chatacp-master`；首条消息注入 Master 身份文本，`firstAfter=True`。
- `MW16a/worker-inplace-missing-config-keeps-worker`：无配置时 Worker dev0 原地替换失败；原 Worker 仍为同一运行时对象（`sameRuntime=True`、`alive=True`）、`rows=6` / 标题 / 活动会话 / 会话数 / 标签 / 槽位绑定 `worker:session-1:…:True:listening` 全部不变；toast 与日志均含 `.wci/worktree-links.json` 完整路径、`directories` 配置写法与配置失败说明。
- `MW16b/worker-inplace-new-session`：写入新配置后 Worker dev0 原地替换成功；旧运行时关闭、新会话仍在 `session-1` 标签位、`role=worker slot=dev0`、`exec/sessionCwd=.wci/worktrees/dev0`、`badge=dev0`；槽位绑定为 `(session-1, 新 sessionId)` 且 `FirstPromptInjected=False`，首条消息注入 Worker 身份文本后 `firstAfter=True`；链接刷新证据：`linked-refresh` 联接指向工作区主目录且 `refresh.txt` 可读，过期 `assets/cache` 联接已移除。
- `MW16c/normal-inplace-new-session`：无配置时普通会话原地替换仍成功；标签 / 会话数不变、槽位配置签名不变、旧会话关闭、新会话 `role= slot=` 在工作区根目录、标题重置、会话流 `rows=0`、无身份注入。
- `MW16d/workspace-launch-adds`：`LaunchAgentCommand`（双击工作区入口）仍新开额外会话：`sessions 3→4`、`tabs 3→4`、`session-4` 新增且原普通会话保持存活。
- `MW17/inplace-new-failure-keeps-original`：用无效 agent 预设制造启动失败后，原会话仍为同一运行时对象、`alive=True`、`rows` / 标题 / 活动会话 / 标签与会话数均不变，`preset` 恢复，toast 与日志含失败提示。

隔离核对：MW0 `probe-workspace-guard` 通过；探针临时工作区位于私有 `TEMP` 下的 `coax-mw-8ab47457` 并由探针清理为 `delete=deleted`；本工作区 `.wci/master-worker.json` 始终不存在，仓库根 `git status` 保持干净。

说明：`run.ps1` 的 `SHOT-CHECK-FAILED... err.txt` 是既有 MockAgent spawn 诊断日志输出到 stderr 的提示（master-worker 探针历史如此），应用退出码为 0，探针判定以 `probe.json`（45/45）为准。

运行提示：本机前台/后台工具调用约 60 秒会结束命令进程树，全量探针约 100 秒，需要以独立进程启动（`Start-Process pwsh ... -WindowStyle Hidden` 重定向输出）并轮询 `probe.json`。

## 3. 未验证项

- 额度满 / 内存预留不足在 detach 之前拒绝新会话的路径未单独制造探针（该分支沿用既有 `EnforceSessionCapAsync` / `TryAcquire` 早退，原会话从未离开列表）；MW17 覆盖了启动失败后 detach 再恢复的完整回滚路径。
- 身份绑定之后才失败（槽位快照回滚分支）未在探针中强制触发，仅按代码路径核对（通过 `MasterWorkerStore.RestoreSlotSnapshot` 回滚槽位绑定）。
- Worker 原地替换时 `.wci/worktree-links.json` 存在但非法 JSON / 越界路径 / 链接冲突的分支与缺配置走同一 `EnsureWorkerSlot` 失败返回，未在探针中逐项重复；MW14a / MW14c 已覆盖 `EnsureWorkerSlot` 对这些配置的拒绝，MW16a 已覆盖原地替换失败后保留旧 Worker。
- Worker 原地替换在 `EnsureWorkerSlot` 成功但随后启动失败（例如无效预设）时的恢复未单独制造探针；槽位快照回滚与旧会话恢复分支按代码路径核对，MW17 覆盖普通会话的启动失败恢复。
- Super / Coordinator 表面新对话路径未在本轮探针中重跑（代码分支保持 `StartAgentConversationAsync()` 未改）。
- 未通过真实鼠标点击按钮，而是通过按钮绑定的同一 `NewSessionCommand.ExecuteAsync(null)` 驱动；Ctrl+N 与命令面板共用该命令。
