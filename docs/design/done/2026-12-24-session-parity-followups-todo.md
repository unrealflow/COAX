# 会话流对标复核与后续项（ChatACP 踩坑点）TODO（2026-12-24）

> 状态：已完成（A1 / A2 / A3 已落地并通过全量单测；C1 子代理时间线待产品确认，转 `BACKLOG.md` §2.20 跟踪）。
> 来源：`docs/design/todo/New.md` 的「类似 ChatACP 踩坑点」15 条逐条复核，结论以本文为准；`New.md` 复核后删除。
> 基线：`D:\SDK\COAX` 工作树 HEAD `1440278` + 未提交改动（回合结算读 `TurnFinalText`、`TranscriptSegmentTests` / `TranscriptLoadSessionTests`）。行号随工作树变化，改动前先 `grep` 复核。
> 门禁：自动编译 / 自动跑测试 / 允许新增和修改测试均已获用户确认；本轮只跑测试与只读探针，未改代码。

## 0. 合同（5 行）

- **目标**：把 15 条对标疑点判定为「真问题 / 已排除 / 待产品确认」，真问题落成文件:行号级修法与验收。
- **非目标**：不改协议报文与 wire 名、不改会话流渲染 / 历史窗口策略、不重做 worker 多会话状态机。
- **验收证据**：A 类每条带回归测试（回退实现时转红）；`build.ps1 -Dev -Fast` 0 warning / 0 error；desktop 全量单测通过；命中探针覆盖点时跑 `probe.ps1 shot`。
- **允许放宽项**：A2 只修「显示串台」，不引入 per-session 状态机；C1 允许只给结论不落代码。
- **时间盒**：A1 + A3 合并为一个改造批次（≤0.5 天）；A2 单独排期；B 类不再投入。

## 1. 复核结论总表

| 原编号 | 原判 | 复核结论 | 关键依据 |
|---|---|---|---|
| 1 | `safeCwd` 盘符必须大写，Coax 未归一 | **不成立**：grok 1.0.116 实测小写盘符 `session/new` / `session/load` 均正常；真正敏感的只有分隔符形态，Coax 已覆盖 | §4.1 探针表；`GrokSessionDisk.cs:344-351` |
| 2 | `TrackSessionConfig` 未按 `sessionId` 过滤 | **已修复**：按会话快照分桶，连接级字段只跟随焦点会话 | `GrokSessionState.cs`；`WorkerPool.cs:330-342`；`SessionConfigRoutingTests` |
| 3 | `DecideAutoContinue` 只读 `TurnAssistantText`，长回合读不到定稿文本 | **已修复**：判定参数改为 UI 线程取的回合缓冲全文快照 | `SessionController.cs`；`MainWindowViewModel.Send.cs:1164`；`AutoContinue_Decision_Uses_Full_Turn_Buffer` |
| 4 | `SuperagentSession.CloseAssistantAsync` 未清 `_runtime.AssistantRow` | **不成立**：该流从不写 `AssistantRow`，正文行只存在局部变量 `assistant` | `SuperagentSession.cs:196`、`:354-358`、`:238-243` |
| 5 | `IsForeignSession` 位于 `InteractionResolved` 分支之前 | **已修复**：解决帧先于会话过滤；请求侧经核对不做过滤（ChatACP 同口径） | `GrokSession.cs`；`B4dGrokSplitTests` |
| 6 | 子代理只有生命周期行，没有 ChatACP 子代理时间线 | **产品确认项**：确为现状，非缺陷 | `MainWindowViewModel.Session.cs:406-490`；ChatACP `sessionController.ts` + `subagentCard.test.ts` |
| 7 | `WorkerPool.Apply` 未知 sid 回退焦点会话 | **设计如此**：空 sid 帧依赖该兜底；非空未知 sid 已被网络层丢弃 | `WorkerPool.cs:1457-1461`；`GrokSession.cs:835-842` |
| 8 | `session/prompt` 不设超时 | 已对齐 | `GrokSessionState.cs:388-393` |
| 9 | `NODE_DEBUG` / `DEBUG=*` 剥离 | 已对齐 | `server/.../Acp/EnvSanitize.cs:5-14` |
| 10 | stdout 单 listener | 已对齐 | `AcpClient.ReadStdoutAsync` |
| 11 | `session/load` 前先注册回放监听 | 已对齐（原表述的「入队」应改为「置回放抑制」） | `SessionController.cs:510-566` |
| 12 | 未知 `RawKind` 不建行 | 已对齐 | `MainWindowViewModel.Session.cs:325-327` |
| 13 | `planUpdate` 原地合并 | 已对齐 | `ApplyPlan` / `PlanRow` |
| 14 | `toolCallEmitted` 等四条 | 不适用 | Coax 无对应实现 |
| 15 | 全量测试 9 个既有失败 | **不成立（已过时）**：全量复跑 1503/1503 通过，失败已被后续测试与契约改动修掉 | §4.4 |

## 2. A 类：需要处理（均已落地）

### A1（原第 3 项）auto-continue 在长回合读不到定稿正文 —— 已修复

**实现**：`SessionController.SendCoreAsync` 在 prompt 返回后、判定之前，于 UI 线程取
`runtime.TurnAssistant.ToString()` 的完整快照，作为 `turnText` 参数传给
`ISessionControllerHost.DecideAutoContinue(runtime, stopReason, turnText)`；
`MainWindowViewModel` 直接交给 `EvaluateAutoContinue`，不再读 `TurnAssistantText`。
接口实现与 Spike stub（`TurnStopScenario`）同步改签名。

**回归**：`SessionControllerConcurrencyTests.AutoContinue_Decision_Uses_Full_Turn_Buffer`
（70 000 字符 + 尾部错误文本，断言判定收到的长度与结尾）；回退到旧实现时该用例失败。

**现状**

- `MainWindowViewModel.DecideAutoContinue` 只把 `runtime.TurnAssistantText` 交给 `AutomationService.EvaluateAutoContinue`（`MainWindowViewModel.Send.cs:1164-1165`）。
- `TurnAssistantText` 只在 `FlushStreamingRows` 中、且 `TurnAssistant.Length <= 64_000` 时写回（`SessionController.cs:1263-1267`，阈值常量 `TurnAssistantFlushChars` 在 `:1271`）；每个新回合入口会把它清空（`MainWindowViewModel.Send.cs:1077`）。
- 判定发生在 prompt 返回后、`OnTurnEnded` 之前（`SessionController.cs:759-766` vs `:789`），此时本回合尾段的 `TurnFinalText` 还没写入。

**影响**

`EvaluateAutoContinue` 用 `patterns` 做包含 / glob 匹配（`AutomationService.cs:1596-1600`）。正文超过 64 000 字符时，`TurnAssistantText` 停留在最后一次低于阈值的**前缀**（或在两次落盘之间保持空串），尾部文本匹配不到配置的模式，续跑不触发。`max_tokens` 一类的 `stopReason` 分支不受影响。

**触发条件**

`auto-continue.json` 为 `enabled=true` 且配置了 `patterns`，并且单回合正文超过 64 000 字符。本机配置满足前两项（具体内容不入库），因此该路径是可达的。

**方案要点**

- 回合末在 UI 线程取一次权威正文：`var turnText = await _ui.InvokeAsync(() => runtime.TurnAssistant.ToString());`，作为显式参数传给判定。
- `ISessionControllerHost.DecideAutoContinue` 增加 `string turnText` 形参；`MainWindowViewModel` 实现直接把它交给 `EvaluateAutoContinue`，不再读 `TurnAssistantText`。
- 不要在控制器线程直接读 `StringBuilder`：UI 线程还在 `Append`（`MainWindowViewModel.Session.cs:523`），跨线程读会竞争。
- `TurnAssistantText` 保留给流式展示与诊断，不再作为判定输入。回合末单次 `ToString` 是 O(n)，与 `:1260-1262` 注释里「超大串留给回合末读」的既有取舍一致。

**验收**

- 新增单测：stub 回合正文超过 64 000 字符，尾部带配置的模式；断言判定收到的文本长度等于全文且命中该模式。回退到旧实现时该用例转红。
- 定向：`SessionControllerConcurrencyTests`、`AutomationService` 相关用例、`TranscriptSegmentTests`。
- `build.ps1 -Dev -Fast` 0 warning / 0 error。

### A2（原第 2 项）worker 多会话连接的模式 / 配置项串台 —— 已修复

**现状**

- `TrackSessionConfig` 不区分 `update.SessionId`，直接改连接级的 `CurrentModeId` / `ConfigOptions`（`GrokSessionState.cs:668-691`）。
- worker 一条连接挂多条会话：`MultiSession = true`（`WorkerPool.cs:540`），`AddSessionAsync` / `ResetSessionAsync` 在同一个 `slot.Session` 上再开 `session/new`（`:958-965`、`:1123-1130`）。
- 展示读的是连接级字段：`ActiveSessionModeId` 取 `slot.Session?.CurrentModeId`、`ConfigOptions` 取 `slot.Session?.ConfigOptions`（`WorkerPool.cs:330-334`、`:337-342`）。

**影响**

worker 开多个标签后，后台标签的 mode / config 更新会覆盖前台标签的显示（模式名、REASONING EFFORT 下拉的当前值）。发出去的 `set_model` / `set_config_option` 仍按焦点会话点名，属显示不一致。主会话连接一次只承载一条会话，不受影响。

**方案要点（推荐 a）**

- a) `GrokSessionState` 增加按 `sessionId` 的配置快照（mode id + configOptions），`TrackSessionConfig` 按 `update.SessionId ?? SessionId` 写入；`WorkerPool` 的读取改为按焦点会话 id 取值；`set_*` 成功后回写对应 key。
- b) 过渡方案：`TrackSessionConfig` 只接受 `update.SessionId == SessionId` 的帧，后台会话更新丢弃；切焦点时依赖 agent 重新上报（需先核实 grok 是否会重发 `CurrentModeUpdate`，未验证）。

**风险**：改动落在 `GrokSessionState` 的共享状态，`B2aGrokSessionTests` 与 worker 相关用例都要覆盖；不要顺手改 `GrokSession` / `WorkerPool` 的会话状态机。

**验收**

- 单测：同一连接两条 `sessionId` 交替发 `CurrentModeUpdate` / `ConfigOptionUpdate`，断言各自会话读到自己的值；回退旧实现转红。
- 未做真实 worker 多标签目视与真 agent 复现，实施后补一次 `superagent` 或 worker 面板探针。

**实现（方案 a）**

- `GrokSessionState` 增加 `_configBySession` 快照与 `ModeIdForSession` / `ConfigOptionsForSession`；
  `TrackSessionConfig` 按 `update.SessionId ?? SessionId` 写入快照，只有焦点会话（当前 / 载入目标）才更新连接级字段。
- `session/new` / `session/load` 成功后把返回的 mode / configOptions 记到该会话名下；`ActivateSession` 切焦点时按快照还原连接级字段并通知一次。
- `GrokSession` 暴露 `ModeIdForSession` / `ConfigOptionsForSession`；`WorkerPool.ActiveSessionModeId` / `ConfigOptions` 改为按 `slot.SessionId` 读取。

**回归**：`SessionConfigRoutingTests.Mode_And_Config_Are_Per_Session_On_MultiSession_Connection`
（两条 session 交替上报，断言各自快照与连接级字段只跟随焦点会话）。未做真实 worker 多标签目视。

### A3（原第 5 项）`interaction_resolved` 在会话过滤之后 —— 已修复（只修正顺序）

**现状**

- `session/update` 先过 `IsForeignSession`（`GrokSession.cs:768-772`），`InteractionResolved` 分支在其后（`:773-783`）。
- 权限**请求**（反向请求）没有任何会话过滤：`GrokSessionState.cs:813-826` 解析出 `request.SessionId` 后直接 `RaisePermissionRequested`；VM 对所有请求建卡（`MainWindowViewModel.Agent.cs:2002-2011`）。
- 于是「子代理请求不会被过滤，子代理解决帧会被过滤」形成不对称。

**影响**

若 Grok 以子会话 id 下发子代理的审批请求，主窗口会显示该卡片；卡片在别处被应答后，`interaction_resolved` 因 `sessionId` 不同被丢弃，本地卡片停在等待态。未在真实子代理审批上复现；判定依据是请求 / 解决两侧过滤不对称。

**实现**

- `InteractionResolved` 分支移到 `IsForeignSession` 之前：按 `toolCallId` 关卡片 / 吞回包，对未知 id 是无操作；
  其后的正文 / 通知仍按会话过滤。
- 反向权限请求**不新增过滤**：核对 ChatACP 后确认子代理审批卡同样挂在父会话上（`agent.ts` 的
  `requestPermission` 不分会话，`interaction_resolved` 负责关卡），过滤会改变审批可见性。此项只修顺序。

**回归**：`B4dGrokSplitTests.InteractionResolved_Closes_Card_Even_For_Foreign_Session`
（外部会话 id 的解决帧触发 `InteractionResolved`；同一条外部会话的正文仍被丢弃）。

## 3. C 类：子代理时间线（用户已确认补齐）

### C1（原第 6 项）子代理时间线

- **结论**：用户 2026-12-24 确认补齐，实现见下。
- **原状**：子会话自己的 `session/update` 被 `IsForeignSession` 丢弃（`GrokSession.cs`）；主会话只按 `SubagentLifecycle` 的 spawn / progress / finish 建一条工具行（`MainWindowViewModel.Session.cs`，文案见 `desktop/Coax.Acp/SubagentLifecycle.cs`），行内没有正文。
- **ChatACP**：主会话流里子代理只是一条只读链接行（`webview-ui/src/chat/components/Transcript.tsx` 的 `rec.variant === 'subagent'` → `chat.openSubagent(rec.id)`）；`src/acp-module/index.ts` 的 `onOpenSubagent` 把卡片 `upsertSpectator` 进 Workers 面板、`workerPanel.show()`、`focusSpectator(id)`；`spectatorStore.ts` 把时间线（input → thought → message → tool，进度行插在结果前）映射成只读消息，单条 50 000 字符、条目 200 条。

**实现**（2026-12-24，按 ChatACP 工作台形态对齐）

| 层 | 落点 |
|---|---|
| 登记 | `subagent_spawned` 的 `child_session_id`（缺省退回 `subagent_id`，与 ChatACP 同口径）写进 `GrokSessionState.RememberChildSession` / `KnowsChildSession`；通知先登记再按会话过滤 |
| 路由 | `GrokSession.OnNotification` 在解决帧之后、外部会话过滤之前截获子会话帧：不写父档案、不触发主 `Update`、不做配置跟踪，只发 `ChildSessionUpdate(childSessionId, update)`；只放行输入 / 思考 / 正文 / 工具四类 |
| 时间线 | `Coax.Acp.SubagentTimelineModel`：连续同类分片合并成一条、子工具按 `toolCallId` 原位更新、进度行插在结果前；`subagent_finished.output` 与最后一段正文相同（或以它为尾）时不再重复成「Result」（对齐 ChatACP `formatSubagentDetail` 的去重口径）；单段 64 000 字符（`SessionMemoryBudget.ToolBodyChars`）、旁观消息单条 50 000、子工具 128 条 / detail 200、条目与消息各 200 条上限 |
| 旁观会话 | `SessionRuntime.SubagentSpectators`（child id → `SubagentSpectator`，绑定子代理工具行与时间线）；`RebuildSpectators` 把 worker 槽位旁观与主会话子代理合并成同一条列表，条目 id `spec_<工具行 id>`、标签 `Subagent · <描述>` |
| 主会话流 | 子代理行改成只读链接行（`ToolRow.IsSubagentLink` + 链接图标）：正文不内联、不参与三态折叠；点击经 `OpenWorkbenchSpectator` 打开工作台页签并选中该条目（ChatACP `onOpenSubagent` 同一路径） |
| spawn 工具帧 | `spawn_subagent` / `Task` 这类 spawn 调用的 `tool_call` / `tool_call_update` 只做子代理登记，不再生成普通工具行（`Coax.Acp.SubagentSpawnFrame`，对齐 ChatACP `isSubagentToolCall`；输出轮询 `get_command_or_subagent_output` / `TaskOutput` 仍走普通工具行）。实时与回放同一口径 |
| 历史回放 | `updates.jsonl` 里子代理生命周期走 `_x.ai/session/update`（`subagent_spawned` / `subagent_progress` / `subagent_finished`）：`GrokUpdate.Parse` 归一成 `GrokUpdateKind.SubagentLifecycle` 并带 `SubagentEvent`，不再被 `Unknown` 过滤丢弃；会话层走同一 `SubagentAttemptTracker` / `ApplySubagentFrame`，重开后链接行与旁观条目都在。旁观 Input 取同回合 spawn 帧的 `rawInput.prompt`（回放期暂存到 `SessionRuntime.PendingSubagentSpawns`，spawn 到达时绑定；描述相同者优先，否则按到达顺序）；「显示更早」页里重建的旁观条目随行从临时运行时搬回真实会话（`SessionStreamViewModel.ApplyEarlierPage`） |
| 载入重置 | `PrepareLoadState` 清空 attempt 归并 / 旁观条目 / 暂存 spawn 与工作台选中：同一条会话二次载入时新的 spawn 不会被当成重复事件丢掉 |
| 主区 | 选中旁观条目时复用 worker 会话流模板（`SyncTranscript`）按到达顺序渲染；头部只显示标签 / 状态 / 只读徽章，composer 收起（`WorkerComposerVisible`） |
| 移除 / 清空 | 主会话子代理条目可手动移除（同一工具行有新输出时按 revision 重新出现）；换会话 / 切工作区清空选中与移除记录；worker 槽位旁观属于进程池，不在这里删 |
| A3 口径 | 解决帧仍先于一切；子会话帧在会话过滤之前分流，`SessionRouting` 的主会话矩阵不变（子会话 id 从不进主矩阵） |

**验收**：`SubagentTimelineTests` 8 例（到达顺序与同种合并 / 上限 / 子工具原位更新 / detail 截断 / revision / 结果去重 / 标签 / 描述修订）；`SubagentSpawnFrameTests` 5 例（spawn 帧取 prompt / 状态帧的标题不是分类依据 / 轮询与普通工具不误判 / Task 标题与 subagent_type / 生命周期帧归一）；`SubagentChildRoutingTests` 3 例（网络层：spawn 前的子会话帧被丢弃、spawn 后只走 `ChildSessionUpdate` 且档案为空、父会话帧照常；视图模型：子会话帧后主会话行数不变、行无段不可折、旁观时间线六条有序、选中后主区只读渲染、点子代理行打开工作台页签并选中；实时 spawn 工具帧不建普通工具行、输入来自子会话回显）；`TranscriptLoadSessionTests` 新增回放用例（spawn 工具帧 + `_x.ai/session/update` 生命周期 → 一条链接行、旁观 Input 取 `rawInput.prompt`、Result 收尾、工作台可选中）。相关过滤（回放 / 压缩 / 子代理 / 休眠）**152 / 0**。

- 历史回放对齐 ChatACP `ingestSubagentReplay`（`sessionController.ts:2725-2775`）：回放期不挂 child listener，时间线只有 Input + 进度 + Result；ChatACP 用 `isSubagentToolCall` + `peelSubagentMeta` 重建卡片，本实现同口径。

- `build.ps1 -Dev -Fast`：0 warning / 0 error。
- desktop 全量单测：**1529 / 0**。
- `probe.ps1 shot fold`：`total=37 pass=36 fail=1`；`subagent.spectator id=spec_subagent:sub_parity_a#att-a1 ok=True label="Subagent · 核对折叠预览的视觉行预算" status=completed kinds=[message,thought,tool,message,message,message] input=12 thought=39 tool="read_file/completed" output=27 result=43 progress="时长 42s · 子工具 6 次 · 9,500 tokens · 回合 2" selected=True transcript=6 readOnly=True leaked=0 unrouted=0`。
- 工作台视图（`probe.ps1 shot fold -Full`，产物 `artifacts/probe/c1-spectator-full/`）：`spectator.view selected=spec_… head=True composer=False rows=6 nav=4 scroll=432x761`；`spectator.panels … WorkerTranscriptScroll/TranscriptRow/items=6/panel=TranscriptVirtualizingPanel`（真实模板在跑）；截图 `76c-spectator.png` 目视核对：左栏「旁观 4」四条 `Subagent · …`，右栏头部「只读 + Subagent · 核对折叠预览的视觉行预算 + 完成 · 6 条消息 · 只读」，正文按 输入 → 思考 → read_file → 输出 → 进度 → Result 排列，底部无 composer。唯一红项 `thought.end.chase round=1` 在改动前基线（`git stash` 后同探针）同样红，属既有偶发。

**已知限制**：子代理的流仍逐条 Post 到 UI（与通知同一路径），旁观列表按 100 ms 合批刷新；同一个 child session 的多个 attempt 共用一条旁观条目（新 attempt 接管，旧行保留自己的终态与标题）。历史回放的子会话正文（思考 / 工具 / 正文）不在父档案里，时间线只有 Input + 进度 + Result；归档尾窗口若恰好从 spawn 工具帧与 `subagent_spawned` 之间截断，该 prompt 留在暂存里不显示（此前会显示成一条普通 spawn 工具行，属退化面）。实时会话的输入仍由子会话自己的 `user_message_chunk` 回显，spawn 帧的 prompt 只在回放期绑定，避免两份输入。

## 4. B 类：建议关闭

### 4.1 盘符大写（原第 1 项）

实测对象：`C:\Users\Administrator\.grok\bin\grok.exe`（agent 自报 `1.0.116`），`grok agent --no-leader stdio` 直连 ACP。

| cwd 形态 | `initialize` | `session/new` | `session/load` |
|---|---|---|---|
| `d:\SDK\COAX`（小写盘符） | 704 ms | 257 ms，ok | 537 ms，ok |
| `D:\SDK\COAX`（大写盘符） | 71 ms | 211 ms，ok | 322 ms，ok |
| `D:/SDK/COAX`（正斜杠） | — | — | 14 ms，`FS_NOT_FOUND` |

结论：

- Grok 对小写盘符没有 `session/new` 挂起问题；ChatACP 的 `safeCwd` 注释写的是「some ACP agents」（`ChatACP_Git/src/shared/config.ts:120-128`、`docs/PLAN.md:131`），未指名 Grok。
- 真正敏感的是 cwd 的**分隔符与记录形态**，不是盘符大小写：正斜杠会让 `session/load` 直接 `FS_NOT_FOUND`。
- Coax 已经覆盖这条约束：`session/load` 优先用 summary.json 里记下的 `cwd`（`GrokSessionDisk.ResolveLoadCwd`，`server/ChatACP.WorkerServer.Core/Acp/GrokSessionDisk.cs:344-351`），落回退时 `Path.GetFullPath` 会把 `/` 归一成 `\`；`session/new` 的 cwd 来自 `WorkspaceLauncher.Normalize` → `Path.GetFullPath`（`desktop/Coax.Desktop/Services/WorkspaceLauncher.cs:169-188`），分隔符同样是反斜杠。
- 因此**不引入盘符大写归一**。若将来接入的 verbatim 预设 agent（kimi 等）确有该缺陷，按具体 agent 单独归一，并先补实测；本会话未验证其它 agent。

### 4.2 `SuperagentSession.CloseAssistantAsync`（原第 4 项）

Super agent 的正文行只保存在局部变量 `assistant`（`SuperagentSession.cs:196`，创建于 `:354-358`），`_runtime.AssistantRow` 在该文件只出现于 `Reset` 的清理（`:551`），从不被写入。因此 `CloseAssistantAsync`（`:238-243`）不清 `_runtime.AssistantRow` 不会让后续分片续写到旧行；同文件的 `ThoughtRow` 相反，是因为它确实写共享字段（`:337`）。无需修改。

### 4.3 `WorkerPool.Apply` 兜底（原第 7 项）

- 非空且未登记的 `sessionId` 在网络层就被 `IsForeignSession` 丢弃（`GrokSession.cs:835-842`），到不了 `Apply`。
- 空 `sessionId` 的帧需要「退回焦点会话」的兜底（`WorkerPool.cs:1457-1461`）；删掉会让无 id 帧全部丢失。
- 维持现状；若以后放宽网络层过滤，需要同时把未知 sid 的落点改成丢弃并计数。

### 4.4 9 个既有失败（原第 15 项）

工作树已包含修复：`ViewModelDependencyTests` 白名单补 `TailWindow`、`CoaxIpcContract` 补 `_x.ai/sessions/list`、`B2cLifecycleAuditTests` 更新白名单行号并登记 `TurnHistoryService.cs:222`、两条流式截断用例补注释口径。

本轮复跑：

- 目标 5 个测试类（`ThoughtPreviewTests` / `ViewModelDependencyTests` / `CoaxIpcContractTests` / `B2cLifecycleAuditTests` / `RowsStreamingIncrementalTests`）34/34 通过。
- `dotnet test desktop/Coax.Desktop.Tests/Coax.Desktop.Tests.csproj` 全量 **1503 通过 / 0 失败**（3 m 48 s）。

原清单作废，不再登记为遗留问题。

## 5. 已对齐项抽查（原第 8–14 项）

| 项 | 复核落点 | 结论 |
|---|---|---|
| `session/prompt` 超时 | `GrokSessionState.cs:388-393` 使用 `timeoutMs: 0`；60 s 默认只作用于其它方法 | 已对齐 |
| env 剥离 | `server/ChatACP.WorkerServer.Core/Acp/EnvSanitize.cs:5-14` 白名单排除 `NODE_DEBUG` 等 | 已对齐 |
| stdout 单 listener | `AcpClient.ReadStdoutAsync` 单一读循环，stderr 全速排空 | 已对齐 |
| 载入前抑制回放 | `LoadAsync` 先 `PrepareLoadState` → 本地档案回放 → `SuppressReplay` / `SetReplaySuppression`，之后才发 `session/load`（`SessionController.cs:510-566`）；原表述的「入 PendingUpdates」是帧到达后的结果，不是前置步骤 | 已对齐，口径订正 |
| 未知 `RawKind` | `MainWindowViewModel.Session.cs:325-327` 只记日志 | 已对齐 |
| `planUpdate` 合并 | `ApplyPlan` 原地更新 `PlanRow` | 已对齐 |
| `toolCallEmitted` 等四条 | Coax 无对应实现 | 不适用 |

## 6. 提交前遗留（与本复核无关，避免遗漏）

- `desktop/Coax.Desktop/packages.lock.json`：保持 HEAD 形态（含 `net10.0/win-x64` 段）。实测该段会随 restore 形态翻转（不带 `-r` 会删、`-r win-x64` 会写回），已在 `Coax.Desktop.csproj` 声明 `<RuntimeIdentifiers>win-x64</RuntimeIdentifiers>` 让两种 restore 收敛到同一形态；实测加属性后，含 / 不含该段的种子都会稳定保留该段。
- 工作树仍有上一轮修复的 30 个文件未提交（含 `TranscriptSegmentTests` / `TranscriptLoadSessionTests` 两个新文件）。
- 提交前按 AGENT.md §8 扫 diff 里的临时调试开关与噪声日志。

## 7. 建议顺序

1. **第 1 批**：A1 + A3（同属回合结算与交互路由，改动面小，各带一条回归）。
2. **第 2 批**：A2（共享状态改造，等 worker 面板有真实多标签用例后再动）。
3. **产品决策**：C1 结论先行，决定做或不做；决定做时并入 A3 的过滤口径。
4. B 类不再投入；`docs/design/BACKLOG.md` 对应条目按本文结论收口。

## 8. 验证清单（每批收尾）

- `pwsh -File build.ps1 -Dev -Fast`：0 warning / 0 error。
- `dotnet test desktop/Coax.Desktop.Tests/Coax.Desktop.Tests.csproj`：全量通过（2026-12-24 工作树基线 1503/1503）。
- 命中探针覆盖点时：`pwsh -File scripts/agent/probe.ps1 shot <场景>`（验收用 `-Full`）。
- A 类改动逐条做「回退实现 → 用例转红 → 恢复」确认。
- `git diff --check` 干净。

## 9. 参考

- `desktop/Coax.Desktop/ViewModels/SessionController.cs`、`MainWindowViewModel.Send.cs`、`MainWindowViewModel.Session.cs`、`MainWindowViewModel.Agent.cs`
- `desktop/Coax.Desktop/Services/Superagent/SuperagentSession.cs`、`Services/WorkerPool.cs`、`Services/AutomationService.cs`
- `desktop/Coax.Acp/GrokSession.cs`、`Grok/GrokSessionState.cs`、`SubagentLifecycle.cs`、`Coax.Acp/GrokModels.cs`
- `server/ChatACP.WorkerServer.Core/Acp/GrokSessionDisk.cs`、`Acp/EnvSanitize.cs`
- ChatACP：`src/shared/config.ts`、`docs/PLAN.md`、`src/__tests__/subagentCard.test.ts`、`src/acp-module/chat/sessionController.ts`
- 探针脚本（本会话临时文件，已删除）：`%TEMP%\coax-cwd-probe.ps1`、`%TEMP%\coax-cwd-load-probe.ps1`

## 附录 A：上一轮回合结算修复（来源记录）

`New.md` 第 1 节记录的改动已完成；本附录留档，避免复核后丢失上下文。

- **问题**：`CloseSegmentCore` 收尾时把 `runtime.AssistantRow` 置空，回合结算若继续读该行会拿到空值或旧值。
- **修复**：`FinalizeAssistantTail` 在置空之前把定稿文本写回 `SessionRuntime.TurnFinalText`；结算按「实时行 → `TurnFinalText` → `TurnAssistantText`」顺序取正文。
- **落点**：`MainWindowViewModel.Session.cs`（`FinalizeAssistantTail` / `PrepareLoadState`）、`MainWindowViewModel.Send.cs`（`OnSendBegin` / `OnTurnCompleted` / `OnTurnEnded`）、`SessionController.cs`（`SendCoreAsync` 的 `agentText` 与 `HostTurn` 的 `reply`）、`SuperagentSession.Reset`。
- **测试**：新增 `desktop/Coax.Desktop.Tests/TranscriptSegmentTests.cs`（211 行），修改 `B2aGrokSessionTests.cs`。
- **当轮验证**：`build.ps1 -Dev -Fast` 0/0；7 个聚焦测试类 110/110 通过；全量 1491 通过 / 9 失败（当轮在干净 HEAD 上复现，判定为既有失败）。
- **本轮状态**：9 个既有失败已由后续测试与契约改动修掉，全量 1503/1503 通过；改动仍在工作区、未提交。
