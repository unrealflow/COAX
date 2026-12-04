# Coax 编排 / leader 链路：四层闭环与边界缺陷审计

> **本步骤未修改任何源码。** 本文是只读审计的产出，所有结论来自本轮 `read_file` / `grep` / `git show` 的输出。
> 需要运行期才能判定的条目已显式标注「需运行验证」。

- 审计对象：`desktop/Coax.Desktop`（编排、复核、会话控制）+ `desktop/Coax.Acp`（leader 传输、会话恢复）。
- 审计基线：`git rev-parse HEAD` = **`e893537`**（r27 编排/leader 成果已提交的版本）。
- 审计时点：**2026-12-01 21:14 +08:00**。
- 编号约定：`D-xx` 为缺陷，`B-xx` 为构建/阻塞项。行号默认指 **HEAD 基线**；引用工作树时标「工作树」。
- 严重度：`P0` 本轮阻塞（编译不过 / 数据不可恢复）；`P1` 用户可见的功能失效或数据丢失；`P2` 可诊断性、资源滞留、单路径覆盖、防御缺口。

---

## 0. 审时点的两份代码面

工作树在本审计期间正处于主任务的在途改造，**两处代码面必须分开看**，否则行号与结论会对不上。下表只是 21:14 时点的快照；主任务随后继续改动（已扩到 `ReviewLoopService` / `WorkerPool` / `WorkflowRunner` / `SessionController` / `server/ChatACP.WorkerServer.Core`），行号与结论一律以 **HEAD 基线**为准。

`git status --porcelain`（审时点）：

| 文件 | 状态 | 规模 |
|------|------|------|
| `desktop/Coax.Desktop/Services/Orchestrator/OrchestratorService.cs` | 修改 | +633 行级别 |
| `desktop/Coax.Desktop/Services/Orchestrator/OrchestratorPlan.cs` | 修改 | 7 行 |
| `desktop/Coax.Desktop/Services/Orchestrator/OrchestratorPlanner.cs` | 修改 | 18 行 |
| `desktop/Coax.Desktop/ViewModels/Rows.cs` | 修改 | −59 行（删除 `OrchestratorRow`） |
| `desktop/Coax.Desktop/ViewModels/WorkspaceState.cs` | 修改 | +4 行 |
| `desktop/Coax.Desktop/Services/Orchestrator/OrchestratorSessionDigest.cs` | 新增（未跟踪） | 会话上下文摘要 |
| `desktop/Coax.Desktop/ViewModels/OrchestratorPanel.cs` | 新增（未跟踪） | 编排面板 VM |
| `docs/design/2026-11-24-chatacp-commit-inventory.md` | 新增（未跟踪） | 上一子任务的提交清单 |

工作树已经出现 `OrchestratorService.OnUserSend`、`ReviewWithRevisionsAsync`、`MaxReviewRevisions`、`SessionContext`、`MergePrimaryText`、`OrchestratorPanelViewModel`、`Func<string,bool> SetGoal`、`CancelReviewAsync`、`CurrentUserTurnSeq`、`WaitForUserTurnAsync` 等成员，方向与 ChatACP `9ce8aab` / `02541bb` 一致。

### B-01（P0，工作树）当前工作树不能编译

| 项 | 证据 |
|----|------|
| 模板仍引用已删除的类型 | `desktop/Coax.Desktop/App.axaml:510` → `<DataTemplate x:DataType="vm:OrchestratorRow">` |
| 类型已从 C# 删除 | 工作树 `Rows.cs` diff 删除 `OrchestratorRow`（原 HEAD `Rows.cs:1483-1541`，共 −59 行） |
| 全仓已无该类型 | `grep OrchestratorRow` 在 `desktop/` 只命中 `App.axaml:510` 一处 |

影响：AXAML 编译阶段找不到 `vm:OrchestratorRow`，`desktop/build.ps1` 必然 error，验收目标 6 无法达成。此状态属于主任务在途改动，本审计只记录。

### B-02（P1，工作树）新的编排面板 VM 没有任何 XAML 宿主

`MainWindowViewModel` 工作树已加 `OrchestratorPanel` / `HasOrchestratorPanel`（`MainWindowViewModel.cs:4604-4606`），`HasPlan` 也并入了 `HasOrchestratorPanel`（4601）。但：

- `grep OrchestratorPanel` 在 `MainWindow.axaml` / `App.axaml` **0 命中**。
- Goal/Plan 浮层只渲染 `PlanEntries`（`MainWindow.axaml:576-594`），没有「编排状态」分区、没有停止键、没有步骤行。

即：面板的数据源已就位，UI 侧一行都没接。这是典型的「VM 有属性、XAML 无数据模板/分区」半条链路。

---

## 1. 四层闭环矩阵（HEAD 基线）

判定口径：协议层（ACP 报文/帧/磁盘契约）→ 服务层（`Services/*`、`Coax.Acp/*`）→ ViewModel 层（命令、属性、状态机）→ UI 接线（`App.axaml` / `MainWindow.axaml` / 代码后置按键与事件）。

| # | 能力 | 协议层 | 服务层 | ViewModel 层 | UI 接线 | 结论 |
|---|------|--------|--------|--------------|---------|------|
| 1 | 编排启动与规划 | n/a | `OrchestratorService.Start`（`OrchestratorService.cs:141`）、`OrchestratorPlanner.CompleteAsync` | `OrchestrateAsync`（`MainWindowViewModel.cs:6270`）→ `OrchestrateCommand` | `MainWindow.axaml.cs:11107` Ctrl+Shift+Enter | 闭环 |
| 2 | 双通道执行（Primary + Rhai） | n/a | `ExecuteAsync`（182）、`WorkflowRunner.RunScriptAsync`（`WorkflowRunner.cs:354`） | `RunOrchestratorPrimaryAsync`（6539）、`RunOrchestratorWorkflowAsync`（6557） | 进度靠卡片，无独立视图 | 闭环 |
| 3 | 编排状态显示 | n/a | `Changed` / `Push`（495） | `ApplyOrchestratorState`（6694） | `App.axaml:510` `OrchestratorRow` 模板 | **半条**（D-01：切会话即丢） |
| 4 | 编排停止 | n/a | `Stop`（164）+ 取消 CTS | `StopOrchestration`（6482） | 卡片「停止编排」按钮（`App.axaml:510` 模板内 `StopCommand`） | 闭环 |
| 5 | 编排内复核门 | n/a | `ExecuteAsync:240-275`、`PassRejection`、`WriteReviewMaterial:368` | `RunOrchestratorReviewAsync`（6570） | 卡片 `Verdict` 文本 | 闭环 |
| 6 | 复核回路（用户送审） | n/a | `ReviewLoopService` 全量 | `ToggleReviewLoop`（3357）、`ReviewLoopAvailable/Active/Tip` | `MainWindow.axaml:800-803` 页头按钮 | 闭环 |
| 7 | FAIL → Goal → 再送审 | n/a | `SetGoal`（`OrchestratorPorts:101`，HEAD 为 `Action<string>`） | `SetOrchestratorGoal`（6653）、`CreateReviewLoop`（1664） | `PlanEntries` / `GoalText`（`MainWindow.axaml:562-594`） | **半条**（D-05 / D-13） |
| 8 | leader 附着 | `GrokLeaderEndpoint` / `GrokLeaderTransport` / `GrokLeaderDiscovery` | `GrokSession.TryAttachLeaderAsync`（479） | `SessionController.CreateSessionAsync`（133 后台 claim） | 只有日志文案，无状态面 | **半条**（D-20） |
| 9 | leader 断线重连 | `AcpClient` 双工 + `LeaderDuplex` | `DoReconnectLeaderAsync`（625） | `SessionController` 事件处理（6087-6100） | `StatusPill` / `StatusText` | 闭环（边界见 D-03 / D-06） |
| 10 | leader 归属仲裁 | claim JSON 契约（`LeaderSessionClaim`） | `LeaderSessionClaimStore` 全量 | `ClaimLeaderSession`（5447）、`StartLeaderClaimWatch`（5539）、`ReleaseLeaderSession`（5596） | 无（用户看不到属主/接管） | **半条**（D-20） |
| 11 | 交互卡去重与清理 | `interaction_resolved`（`GrokProtocol.cs:92`） | `RunInteractionAsync`（1318）、`DismissInteraction`（1358）、`CancelInteractions`（1377） | `DismissInteractionCard`（8050） | 卡片从 `Rows` 移除 | 闭环 |
| 12 | 会话上下文摘要 | n/a | 缺失（HEAD） | 缺失 | 缺失 | **缺失**（F-ORC-16） |
| 13 | 编排中用户补充按微调并入 | n/a | 缺失（HEAD） | 缺失 | 缺失 | **缺失**（F-ORC-14） |
| 14 | 历史计划不回放 | n/a | 缺失 | `FinishReplay`（`SessionController.cs:503`）只收尾行 | n/a | **缺失**（F-ORC-17） |

统计（HEAD）：**闭环 7 项、半条 4 项、缺失 3 项**。

半条链路的成因归纳：

1. **编排状态寄生在会话流里**（#3、#7）：`OrchestratorRow` 是 `TranscriptRow`，被 `session.Rows.Add(card)` 塞进会话流（`OrchestrateAsync:6334-6338`）。凡是清会话流的路径（`PrepareLoadState:7117`、`Reset`、新建会话）都会把它连带丢掉，而 `state.OrchestratorCard` 仍持有引用。
2. **leader 归属只有服务层**（#8、#10）：`LeaderSessionClaimStore` 与 `ClaimLeaderSession` 完整，但界面没有任何「共享后端 / 属主窗口 / 接管中」的表达，用户无法判断当前会话是不是被别人驱动。
3. **Goal 端口无回执**（#7）：`SetGoal` 是 `Action<string>`（HEAD `OrchestratorPorts:101`），服务层无从知道 Goal 是否真的开成。

---

## 2. 缺陷表

编号按「链路位置」排：会话/回放 → leader → 编排 → 复核 → 资源与可诊断性。

| 编号 | 严重度 | 文件与方法 | 触发条件 | 影响 | 建议修法 | 工作树 |
|------|--------|------------|----------|------|----------|--------|
| D-01 | P1 | `ViewModels/MainWindowViewModel.cs` `OrchestrateAsync`（6334-6338）、`ApplyOrchestratorState`（6694）、`PrepareLoadState`（7117-7131） | 编排运行/复核中切换会话并载入历史（`SessionController.LoadAsync:186`），或新建会话 | `Rows.Clear()` 把卡片移出渲染集合，`state.OrchestratorCard` 仍指向不可见的行；之后所有 `Apply` 都落在孤儿对象上。用户失去进度与「停止编排」入口，而 `state.Orchestrator.Active` 仍为 true，双通道继续跑 | 编排状态改为工作区级面板（不随会话流清空），UI 加「编排状态」分区与停止键；面板在 `ApplyLoadCompletedAsync` 后重新投影 | 已做 VM 侧 `OrchestratorPanelViewModel`，UI 未接（B-02） |
| D-02 | P1 | `ViewModels/MainWindowViewModel.cs` `PrepareLoadState`（7130） | 会话忙碌时排队若干消息，然后载入历史会话 | `runtime.Queue.Clear()` 静默丢弃全部排队消息，无日志无提示；`QueuedMessages` 直接绑定该队列，界面瞬间清空。同一文件 5272-5275 在替换 runtime 时有「迁移旧队列」逻辑，说明该场景作者已识别，Load 路径漏了 | 载入前把 `Queue` 迁移到新 runtime（对齐 5272-5275），或至少 `AddLog` + 提示「N 条排队消息已丢弃」 | 未处理 |
| D-03 | P1 | `Coax.Acp/GrokSession.cs` `DoReconnectLeaderAsync`（625-717，标志置位 637，`finally` 解除 696） | 重连成功，`session/load` 已返回但回放帧仍在管道里 | `session/load` 的响应先返回，回放通知随后到达（`TryConnectCandidateAsync:757` 之后）。`finally` 在 696 就把 `_suppressReplayFrames=false`，`OnNotification:1216` 会把仍在途的回放帧当实时更新派发 → 重复行、重复 `ToolCall`、可能重复触发回合级自动化 | 把「解除抑制」绑定到回放边界（首个非回放帧或明确的 replay 结束标志），或把解除放到 `LeaderReconnected` 处理完（`DrainQueueAsync` 之后） | 未处理 |
| D-04 | P1 | `ViewModels/MainWindowViewModel.cs` `ClaimLeaderSession`（5447-5452）→ `GrokSession.Cwd`（`GrokSession.cs:273` = `_options.Cwd`）→ `LeaderSessionClaim.ClaimKey`（`Services/LeaderSessionClaim.cs:134`） | 两个窗口在不同工作区打开同一 `sessionId`（跨工作区交接：`ApplyLoadCompletedAsync:7156` 注释明确支持只带 sessionId） | `LoadSessionCoreAsync:936` 用 `GrokSessionDisk.ResolveLoadCwd`（`server/ChatACP.WorkerServer.Core/Acp/GrokSessionDisk.cs:327-334`）拿会话记录里的真实 cwd；claim 却用启动 cwd。两侧 key 不同 → 都判「无主」→ 双方写 owner → 同一 leader 会话被两个窗口同时驱动（重复 prompt、交互卡互抢、reply 竞态） | claim 改用载入后的真实 cwd（把 `ResolveLoadCwd` 结果暴露为 `GrokSession.LoadedCwd`，载入完成后重新 claim/迁移 key），或 key 只取 `sessionId` | 未处理（需运行验证：真实 leader + 两进程） |
| D-05 | P2 | `Services/Orchestrator/OrchestratorService.cs` FAIL 分支（269-275）、`OrchestratorPorts.SetGoal`（101）、`MainWindowViewModel.SetOrchestratorGoal`（6653-6675） | FAIL 时 `state.OrchestratorSession` 为 null，或 `ReviewLoop.Arm` 后没有 reviewer 载体 | Goal 静默不落、复核回路未武装，但修复回合照发；计划卡停在 `review_failed`，之后无人复核。用户以为闭环，实际是死路 | `SetGoal` 返回 bool（是否真武装）；FAIL 分支把结果写进 detail；未武装时 `Log` 并明确「后续不会自动复核」 | 已改为 `Func<string,bool>`（`OrchestratorService.cs:138`，`SetOrchestratorGoal` 返回 `armed`） |
| D-06 | P1 | `ViewModels/SessionController.cs` `DrainQueueAsync`（524-541） | 排空过程中 leader 重连失败（`LeaderUnavailable` 为 true），或 `WaitForReconnectAsync` 抛异常 | `catch (Exception) { return; }` 与 `if (LeaderUnavailable) return;` 都直接结束排空，无日志、无状态变更。`LeaderReconnectGaveUp` 处理（6094-6100）只置 `Busy=false` + 错误 pill，不重排也不提示 → 消息永久滞留队列，界面一直显示「排队中」 | 两处 return 前 `AddLog` 并置明确状态（或把消息转成 `ErrorRow`）；`LeaderReconnectGaveUp` 里对非空队列给出提示与手动重试入口 | 未处理 |
| D-07 | P2 | 四处 CTS 只 Cancel 不 Dispose：`GrokSession.DoReconnectLeaderAsync`（636 / 697）、`GrokSession.DisposeAsync`（1206）、`ReviewLoopService.Arm`（158-159）与 `Stop`（214）、`OrchestratorService.Start`（151-153）与 `Stop`（178） | 每次重连 / 每次武装复核 / 每次启动编排 | `CancellationTokenSource` 及其注册回调在 GC 前滞留；`Cancel` 后不 Dispose 会让 `Register` 的回调继续被 token 引用。长会话反复重连/复核定会累积 | 取消后 `Dispose`（`Arm` 里先把旧实例捕到局部变量再 Cancel+Dispose）；`Stop` 同样处理 | 未处理 |
| D-08 | P2 | `Services/ReviewLoopService.cs` `Push`（223-227）、`CaptureAndReviewAsync`（229-350） | 后台复核任务推进状态（`Task.Run`）与 UI 线程的 `Toggle`/`Stop` 并发 | `Push` 在**调用线程**计算 `Snapshot()`（含 `HasCarrier()` → `_workers.List()`），只有 `Changed?.Invoke` 被 post；`_phase` / `_round` / `_lastVerdict` / `_target` 无锁跨线程读写。可能出现「界面显示武装中、实际已 Stop」或反向 | `Snapshot()` 移进 `_post` 内计算（或先把状态拷到局部再 post）；`_phase/_round` 用锁或 `Interlocked` | 未处理 |
| D-09 | P2 | `Coax.Acp/GrokSession.cs` `OnNotification`（1216-1234） | 重连回放里带 `interaction_resolved` 帧 | `InteractionResolved` 分支在 `_suppressReplayFrames` 检查**之前**处理并 `return`，回放帧会关闭本地卡片并发事件。若 Grok 会复用 `toolCallId`（未取证），会误关当前回合的卡片 | 把抑制检查提到 `switch` 分支之前；或只对非回放帧生效 | 未处理（需运行验证 id 是否复用） |
| D-10 | P2 | 异常吞噬点：`GrokSession.Safe`（1509）、`GrokLeaderClient.SendAcpLineAsync`（`Leader/GrokLeaderTransport.cs:205`）、`PingAsync`、`GrokLeaderEndpoint.ListLeaderPipes`、`MainWindowViewModel.BuildOrchestratorStoreExcerpt`（6716）、`ReviewLoopService.HasCarrier`（110-122） | 各处底层失败 | 故障表现为「功能没有」而非报错：管道发现失败返回 `[]`（与「没有 leader」不可区分）；`HasCarrier` 吞异常后按钮显示「没有 reviewer 载体」；记忆检索失败静默返回空摘录；Release 构建下 `Debug.WriteLine` 不可见 | 至少 `_options.Log` / `AddLog` 一条 warn，并在 UI 可诊断面保留一条最近失败原因 | 未处理 |
| D-11 | P2 | `Services/Orchestrator/OrchestratorPlanner.cs` `CompleteAsync`（124-205，`using var http = new HttpClient` 在重试循环内 155） | 每次规划（最多 3 次尝试） | 每次尝试 new 一个 `HttpClient`，短时间多次编排会累积 TIME_WAIT 套接字；`Timeout=60s` × 3 无整体预算（只受用户取消约束），规划最坏 ~180 s | 静态共享 `HttpClient`（或注入 `IHttpClientFactory`）；加整体 deadline（例如 120 s）与超时文案 | 未处理 |
| D-12 | P2 | `ViewModels/MainWindowViewModel.cs` `SendAsync`（6208，工作树 6232）→ `TakeOverOrchestration`（6470）/ `HandleOrchestrationSend`（6497） | 工作区 A 启动编排后切到工作区 B，在 B 发送 | 接管只作用于 `_state`（当前工作区）。A 的编排继续跑，而 `ApplyOrchestratorState` 只在 `ReferenceEquals(state,_state)` 时推送（工作树 6791）→ 用户看不到、也停不掉 A 的编排 | 接管遍历全部工作区的活动编排，或明确「编排属于工作区，切换即后台运行」并在切换提示中说明 | 未处理（需产品确认语义） |
| D-13 | P2 | `ViewModels/MainWindowViewModel.cs` `SetOrchestratorGoal`（6653-6671，`session.PlanEntries.Clear()` 6659） | FAIL 后开 Goal | 计划步骤清单被单条 Goal 覆盖，用户失去「哪几步做完了」的视图（与 ChatACP `9ce8aab` 的 Goal/Plan 分区模型相反） | Goal 与 Plan 分区共存：保留步骤行，Goal 作为独立分区/首行 | 未处理（工作树仍是 Clear + Add） |
| D-14 | P2 | `ViewModels/MainWindowViewModel.cs` `OnRowsChanged`（3836-3847）、`DisposeDisplayRows`（3925-3932）、`ViewModels/Rows.cs` `ToolBatchRow.Dispose`（878-882）与 `ToolRow.Dispose`（695-698） | 带缩略图的工具行被裁出渲染窗口，或 `Rows.Clear()`（Reset） | 裁剪只对 `ToolBatchRow` 调 `Dispose`，而 `ToolBatchRow.Dispose` 只解事件订阅，不释放成员 `ToolRow` 的 `Sections[].Image`；单独 `ToolRow` 被裁/被 Reset 时也不 Dispose。`Bitmap` 的非托管内存滞留到 GC | 区分两种语义：离开窗口只解订阅（成员还在 `Rows` 里，可能回到窗口）；`Reset`/重建前的整体丢弃递归释放成员图片 | 未处理 |
| D-15 | P2 | `Services/WorkflowRunner.cs` `RunScriptAsync`（354-397，`finally` 里 `Delete(workflowId)`） | 编排结束后 reviewer 读 `review-input.md` 里的「完整产物」路径（`OrchestratorService.WriteReviewMaterial:394-395`） | 若 `WorkflowEngine.Delete` 连同该槽位的运行报告一起删除，复核材料指向不存在的文件 → reviewer 判未达成，FAIL 冤案 | 复核材料把报告复制进 `PlanDir`，或确认 `Delete` 只删脚本、不删报告 | 未处理（需运行验证 `Delete` 作用域） |
| D-16 | P2 | `Services/Orchestrator/OrchestratorService.cs` `NotifyAsync`（312-317）→ `InjectPrimaryAsync` → `MainWindowViewModel.SendToOrchestratorSessionAsync`（6645-6651） | 每次编排完成 / 复核通过 / 复核失败 | 「通知」实现为向主会话注入一条真实用户消息（`session.Controller.SendAsync`），会额外触发一次 agent 回合，消耗额度并推进 `TurnSeq`（影响复核回路判定）。与 ChatACP `notifyPrimaryOnComplete` 的语义等价性未核实 | 区分「通知」与「注入回合」；若要回合，文案标明这是编排通知并纳入预算统计 | 未处理（需与 ChatACP 语义核对） |
| D-17 | P2 | `ViewModels/MainWindowViewModel.cs` `RunOrchestratorReviewAsync` 的 `catch (OperationCanceledException) → 「复核已取消」`（6624-6627）；`OrchestratorService.ExecuteAsync:230-235` 把 `!Available` 统一降级为 `Done` | 复核被**非编排 CTS** 取消（例如 worker 侧取消，而 `run.Cts` 未取消） | 卡片落到「完成（复核降级：复核已取消）」，掩盖「有人取消了复核」。用户 Stop 路径因 `ExecuteAsync:229` 的 `ct.IsCancellationRequested` 守卫会提前 return，所以本条只在非 Stop 取消时可见 | `OrchestratorReviewOutcome.Cancelled` 在 `ExecuteAsync` 里单独分支（`return` 或 `Cancelled` 状态），不要并入 `Done` | 已加 `Cancelled` 字段，但 `ExecuteAsync` 仍未分支 |
| D-18 | P2 | `ViewModels/Rows.cs` `OrchestratorRow.PlanId`（HEAD 1485，构造时固定 `"op-pending"`） | 任何需要行身份的路径（诊断、去重） | 卡片永远自称 `op-pending`，与真实 planId 不一致；`Apply` 不更新它。当前只有 UI 使用，暂无功能影响，但会给后续「按 planId 定位卡片」埋坑 | `Apply` 时同步 `PlanId`，或在面板 VM 里读快照 | 工作树已改：`OrchestratorPanelViewModel.Apply(snapshot)` 会同步 `PlanId`（`OrchestratorPanel.cs:119-125`） |
| D-19 | P2 | `ViewModels/MainWindowViewModel.cs` `OrchestratorPanel`（4604-4606）、`HasPlan`（4601） | 任何时候 | 面板属性存在但无 XAML 宿主（见 B-02）；`HasPlan` 已把 `HasOrchestratorPanel` 并入，浮层胶囊会因为「有编排面板」而显示，点开后却只有 Goal 条目 | 在 Goal/Plan 浮层加「编排状态」分区（标题/detail/步骤行/停止键），并在 `Apply(snapshot)` 后 `OnPropertyChanged` | 工作树（未接 UI） |
| D-20 | P2 | `ViewModels/MainWindowViewModel.cs` `ClaimLeaderSession`（5447）、`StartLeaderClaimWatch`（5539）、`ReleaseLeaderSession`（5596） | 任何 leader 会话 | 服务层有完整仲裁与监听，界面没有任何「共享后端 / 属主 / 接管中 / 已放弃」的表达；接管失败只进日志。用户无法判断为何输入被排队或为何卡片被别处关掉 | 页头或状态栏加一段 leader 状态（属主窗口 / 接管中 / 只订阅），并在接管失败时提示 | 未处理 |

### 2.1 边界路径逐项核对（任务要求的八个方向）

| 方向 | 结论 | 依据 |
|------|------|------|
| 重连与重放帧抑制 | 有机制，解除时机偏早 | D-03；`_suppressReplayFrames` 覆盖 `SessionUpdate` 与 `SessionNotification`（1225-1251），但 `InteractionResolved` 在其前 |
| 会话恢复（`session/load` 失败与 cwd 解析） | 主路径完整，跨工作区 claim 有缺口 | `LoadSessionCoreAsync:914-982`：`loadSession=false` 与 RPC 失败都回退 `session/new`（`allowFallback=true`），重连路径 `allowFallback=false` 直接抛；cwd 走 `ResolveLoadCwd`。缺口在 D-04 |
| 取消与交互请求清理 | 完整 | `CancelAsync`（1115-1120）→ `CancelPendingByMethod` + `CancelInteractions`；`StopAsync`（1193-1200）/`DetachLeaderAsync`（784-787）/`DisposeAsync`（1203-1208）都调 `CancelInteractions` |
| 并发 leader claim | 仲裁逻辑完整，key 有缺口 | `CompareTakeovers`（`LeaderSessionClaim.cs:297-306`）晚者胜、平手比 pid；写后复核（5518-5527）。缺口在 D-04 |
| 时间片排空时的队列泄漏 | 队列本身不丢，排空会被静默终止 | `PendingUpdateQueue` 有背压 + 磁盘溢出（`Enqueue:183-222`、`WaitForRoomLocked:224-236`），无静默丢弃；`Flush` 的 `_flushScheduled` 在 `finally` 释放（`SessionController.cs:435`）。排空终止见 D-06 |
| 行对象 Dispose 与图片资源 | 不完整 | D-14；`ToolRow.Dispose` 有、`ToolBatchRow.Dispose` 不递归 |
| 异常吞掉导致静默失败 | 共 6 处高风险 | D-10 清单 |
| 跨线程访问 UI 集合 | 主路径已 marshal，服务层状态计算未隔离 | `Post`（`MainWindowViewModel.cs:12742-12746`）统一 marshal；`AddLog`（12563-12568）有 `CheckAccess` 守卫；`ApplyOrchestratorState` 在 `Post` 内。唯一跨线程状态计算是 D-08 |

---

## 3. 与 11 条编号的对照

### 3.0 编号来源说明

任务书要求「与 `docs/design/2026-11-20-chatacp-latest-commits-parity.md` 的 11 条编号对照」。台账实际内容与此不一致，需先说明口径：

- `2026-11-20-chatacp-latest-commits-parity.md` §四「leader 与编排」段共 **17 条**（`F-LDR-1`~`F-LDR-7`、`F-ORC-1`~`F-ORC-10`），全部标 `[x]`。
- 恰好 11 条的清单在 `docs/design/2026-11-24-chatacp-commit-inventory.md` §3.3「建议新增的台账编号」：`F-ORC-11`~`F-ORC-17`、`F-RL-12`、`F-WRK-2`、`F-DIFF-2`、`F-FS-1`。这 11 条对应的正是台账未覆盖的 `9ce8aab` / `02541bb`。

下面按这 11 条对照（它们才是「最新几次提交」的增量），§3.2 再对台账里 r27 标成「已修完」的 6 条做单一分支复核。

### 3.1 11 条增量对照（HEAD 基线）

| 编号 | 能力 | HEAD 状态 | 代码证据 | 覆盖问题 | 工作树 |
|------|------|-----------|----------|----------|--------|
| `F-ORC-11` | 编排状态并入 Goal/Plan 面板（单快照，不进 transcript） | 未实现 | `Rows.cs:1483` `OrchestratorRow : TranscriptRow`；`App.axaml:510` 模板；`OrchestrateAsync:6334-6338` `session.Rows.Add(card)` | 状态随会话流清空（D-01） | 已做面板 VM，未接 XAML（B-02/D-19） |
| `F-ORC-12` | Primary 结算即时刷新 + 后台状态推送 | 部分 | `ExecuteAsync:186` 先 `Task.WhenAll(workflow, primary)`，两条通道都结束才 `Update`；无 workflow 步骤级进度 | 只有「双通道都完成」一个推送点：主任务先完成时界面仍显示 Running，不即时 | 已加 `ApplyWorkflowProgress` / `ApplyWorkflowOutcome` / `PublishCurrent` |
| `F-ORC-13` | 复核 verdict 容错（`requirement` 别名、P0–P2 对象归一） | 未实现 | `ReviewLoopService.ParseVerdict:468-501` 只认 `verdict` + `requirementCheck`；`ParseList:518-526` 用 `Json.Str`，对象条目被丢弃 | 一条提交不规范的 reviewer 会直接判 FAIL（fail-closed 是对的，但没有归一化容错） | 未处理 |
| `F-ORC-14` | 编排中用户补充按微调并入主任务 | 未实现 | `TakeOverOrchestration:6470-6479`：任何普通发送都 `orchestrator.Stop` + `ReviewLoop.Stop` | 运行/复核期用户补充会整单取消，而不是只取消在途回合并采纳下一回合 | 已加 `OnUserSend` / `ReviewWithRevisionsAsync` / `WaitForUserTurnAsync`，`SendAsync` 已接 `HandleOrchestrationSend` |
| `F-ORC-15` | 复核被用户打断后的重新送审（≤2 轮） | 未实现 | 无对应成员 | 复核被打断后编排直接降级 Done（D-17） | 已加 `MaxReviewRevisions` 循环 |
| `F-ORC-16` | 会话上下文摘要进入 planner / worker / 复核材料 | 未实现 | `WriteReviewMaterial:368-418` 只有「用户原话 / 验收目标 / 主任务 / 次要任务 / 方案」；`OrchestratorPlanner.BuildPlanningPrompt:68` 只带 origin + store 摘录 | 规划与复核都只看触发时的一句话，长会话的既有进展全部丢失 | 已加 `OrchestratorSessionDigest`（6000/900 预算）与 `run.SessionContext`，`OrchestrateAsync` 已传 `sessionContext` |
| `F-RL-12` | 复核 FAIL 先 arm Goal 再注入；锚点丢失仍开 Goal | 部分 | `ExecuteAsync:269-275` 顺序为 `Update(review_failed)` → `SetGoal` → `NotifyAsync`；`SetGoal` 为 `Action`（无回执） | 「先 arm 再注入」顺序成立，但没有「arm 是否成功」的回执；Coax 的 Goal 直接取 `plan.Goal`，不存在锚点，因此「锚点丢失」不适用，剩下的是 D-05 的可诊断缺口 | 已改为 bool 回执并写进 detail |
| `F-WRK-2` | worker 步骤在工作流回合中接受面板微调（≤4）；无替换回合的取消记步骤 error | 未实现 | `WorkflowRunner.Dispatch.AgentAsync`（`WorkflowRunner.cs:438-480`）每步 `CreateAsync` + 一次 `SendAsync` | 步骤内没有续回合，也没有「取消但无替换」的 error 语义 | 已加 `revisionQueue` 类能力（`OrchestratorService` 的修订采纳只覆盖主任务；worker 步骤侧未见实现） |
| `F-DIFF-2` | 工具行点击一律打开 Before ↔ Current diff | 未实现 | `Rows.cs` 的 `ToolSection`（501-637）只有 label/kind/body/imagePath，没有 diff 渲染段 | 工具行没有 diff 视图；点击行为需在 `MainWindow` 侧核对（本轮未读该分支） | 未处理 |
| `F-FS-1` | 文件引用解析（`file://` / UNC / fs bridge 真实路径 / 大小写） | 未核对 | 本轮未读 `ChangeTracker` / 文件定位链路 | 结论待补证 | 未核对 |

### 3.2 台账「已修完」但只覆盖单一路径的 6 条

| 台账编号 | r27 结论 | 实际只覆盖的路径 | 未覆盖的分支 | 对应缺陷 |
|----------|----------|------------------|--------------|----------|
| `F-LDR-5` 断线重连与重放 | `[x]` | 重连成功后的主流程（退避、60 s 预算、禁回退、事件顺序） | 抑制解除与在途回放帧的边界；排空在重连失败时的收尾 | D-03、D-06 |
| `F-LDR-4` 跨进程会话归属 | `[x]` | 同一 cwd 下的同会话仲裁 | 跨工作区载入同一 sessionId（key 用启动 cwd） | D-04 |
| `F-ORC-3` 复核门 | `[x]` | 「有 reviewer 载体、返回可解析 JSON」的主路径 | 复核材料缺会话上下文与用户补充；复核被非 Stop 取消时的结算 | D-17、F-ORC-16、F-ORC-14 |
| `F-ORC-8` 编排入口与接管 | `[x]` | 当前工作区的规划期取消 | 其他工作区的活动编排；运行/复核期的细调语义 | D-12、F-ORC-14 |
| `F-ORC-9` 助手 Goal | `[x]` | Goal 落 UI + 武装复核回路 | Goal 是否真武装的无回执；Goal 覆盖计划步骤 | D-05、D-13 |
| `F-ORC-10` 里程碑卡 + 快捷键 | `[x]` | 卡片与快捷键存在 | 卡片是会话流行，切会话/重载即丢 | D-01 |

结论：台账的 `[x]` 是「主路径可用」的结论，`F-LDR-4/5`、`F-ORC-3/8/9/10` 这 6 条在边界分支上都不成立。这与 `9ce8aab` / `02541bb` 两笔提交做的事正好对应：它们在 ChatACP 侧修的正是这些边界（面板化、细调、会话上下文、Goal 回执）。

---

## 4. 必须在本轮修掉（P0 / P1 子集）

只列本轮必须收口的项，每条给验收口径。

| 序 | 编号 | 动作 | 验收 |
|----|------|------|------|
| 1 | B-01 | 删除或改写 `App.axaml:510` 的 `OrchestratorRow` 模板（改为面板分区，或恢复类型） | `desktop/build.ps1` 0 error |
| 2 | B-02 | 在 Goal/Plan 浮层（`MainWindow.axaml:576-594`）加「编排状态」分区：标题、detail、步骤行（`OrchestratorStepViewModel`）、停止键 | 面板可见、停止键可停双通道与复核 |
| 3 | D-01 | `PrepareLoadState` 后不丢编排状态：要么状态迁到工作区面板（随 #2），要么在 `ApplyLoadCompletedAsync` 重新挂卡片并更新 `state.OrchestratorCard` | 运行中切会话再切回，进度与停止键仍在 |
| 4 | D-02 | `PrepareLoadState` 不再 `Queue.Clear()`：迁移到新 runtime 或提示丢弃条数 | 排队 2 条 → 载入历史会话 → 队列仍在（或明确提示） |
| 5 | D-03 | 重连抑制的解除绑定到回放边界，或移到 `LeaderReconnected` 处理完成之后 | 重连后会话流行数与重连前一致，无重复 `ToolCall`（需运行验证） |
| 6 | D-04 | claim key 改用载入后的真实 cwd，或只用 `sessionId` | 两进程跨工作区打开同一会话，只有一个窗口写 owner（需运行验证） |
| 7 | D-06 | `DrainQueueAsync` 的两处静默 return 加日志 + 状态；`LeaderReconnectGaveUp` 对非空队列给出提示 | 重连失败后界面不再显示「排队中」而无进展 |

§3.1 里 `F-ORC-11/12/14/15/16` 与 `F-RL-12` 的合入属于验收目标 3/4 的「实现」范畴，工作树已在推进；上表只收「已实现但不闭环/会丢数据」的部分，避免与主任务的实现工作重复。

---

## 5. 未验证项

1. D-03 的实际重复程度：需要真实 leader 断线重连，并在 `session/load` 后立即观察行数。静态代码只证明「抑制解除与在途回放无同步」。
2. D-04 的双属主：需要两个 Coax 进程 + 同一 leader + 跨工作区载入同一 `sessionId`。
3. D-09 的误关：需要确认 Grok 是否会为不同交互复用同一 `toolCallId`。
4. D-15 的报告失效：需要读 `WorkflowEngine.Delete` 的删除范围，并跑一次编排后检查 `reportPath` 是否还存在。
5. D-16 与 ChatACP `notifyPrimaryOnComplete` 的语义是否等价：需要读 ChatACP 的 notify 实现。
6. `F-FS-1`：本轮未读 `ChangeTracker` / 文件定位链路，结论空白。
7. B-01 的编译结论基于「类型已删除且模板仍引用」；本审计不执行构建（只读），最终以 `desktop/build.ps1` 输出为准。

---

## 6. 核对命令（原文，可直接复跑）

```powershell
# 基线
git -C D:\SDK\COAX rev-parse HEAD
git -C D:\SDK\COAX status --porcelain=v1
git -C D:\SDK\COAX diff --stat

# 工作树是否仍引用已删除类型
Select-String -Path D:\SDK\COAX\desktop\Coax.Desktop\App.axaml -Pattern 'OrchestratorRow'
Get-ChildItem -Path D:\SDK\COAX\desktop -Recurse -Filter *.cs |
  Select-String -Pattern 'class OrchestratorRow'

# 编排状态 / 队列 / 回放
Select-String -Path D:\SDK\COAX\desktop\Coax.Desktop\ViewModels\MainWindowViewModel.cs `
  -Pattern 'PrepareLoadState|Queue.Clear|ApplyOrchestratorState|TakeOverOrchestration|SetOrchestratorGoal'
Select-String -Path D:\SDK\COAX\desktop\Coax.Desktop\ViewModels\SessionController.cs `
  -Pattern 'DrainQueueAsync|FinishReplay|LoadAsync'

# 重连与抑制
Select-String -Path D:\SDK\COAX\desktop\Coax.Acp\GrokSession.cs `
  -Pattern '_suppressReplayFrames|DoReconnectLeaderAsync|InteractionResolved|CancelInteractions'

# claim key 与 cwd 解析
Select-String -Path D:\SDK\COAX\desktop\Coax.Desktop\Services\LeaderSessionClaim.cs -Pattern 'ClaimKey'
Select-String -Path D:\SDK\COAX\server\ChatACP.WorkerServer.Core\Acp\GrokSessionDisk.cs -Pattern 'ResolveLoadCwd'

# 复核回路
Select-String -Path D:\SDK\COAX\desktop\Coax.Desktop\Services\ReviewLoopService.cs `
  -Pattern 'private void Push|public void Stop|internal void Arm|ParseList'

# UI 接线
Select-String -Path D:\SDK\COAX\desktop\Coax.Desktop\Views\MainWindow.axaml `
  -Pattern 'ReviewLoop|HasPlan|PlanEntries|OrchestratorPanel'
Select-String -Path D:\SDK\COAX\desktop\Coax.Desktop\Views\MainWindow.axaml.cs -Pattern 'OrchestrateCommand'
```
