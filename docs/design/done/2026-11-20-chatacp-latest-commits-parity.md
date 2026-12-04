# ChatACP 最近 20 笔提交：功能逻辑与 Coax 落点

研究范围：`D:\SDK\ChatACP` 的 `git log -20`（最新 `49ea2a0`，最早 `c794d6d`）。
对照对象：`D:\SDK\COAX` 工作区提交 `e39f47e`（2026-11-23）。
文件名按任务指定为 `2026-11-20`；实际覆盖到 2026-11-23 的 `49ea2a0`。

结论先行：20 笔提交里，Coax 已有或部分已有的功能集中在 UI 层（追问卡片、工具折叠、思考合并、
Goal/Plan 开关、变更条、会话删除）；完全缺失的是四块新子系统——**Grok leader 共享实例**、
**任务编排助手**、**压缩卡片与压缩记忆**、**音乐面板与 mpv daemon**——以及若干横向能力
（DeepSeek 网页搜索、会话自动恢复、自动唤醒回合、原生 `ask_user_question` 接管、MCP 握手自愈、
终端壳池化、`view_image` 的 raw/PDF/llm 语义、仅只读变更条、`session/list` 查询）。

每条功能要点都带编号（`F-*`），第四节「实现状态」按同一编号留 `[ ]` / `[x]` 供主任务回填。
定位一律用文件路径 + 符号名；行号会漂移，未使用。

研究口径：提交侧结论来自 `git show <hash> -- <path>` 实际读到的 diff 与新增文件正文；
Coax 侧结论来自对 `desktop/`、`server/` 源码的 `grep` / `read`（本会话执行）。
未读到实现细节的项会显式标「未验证」。

---

## 一、提交清单

| # | hash | 日期 | 标题 | 改动文件 | 功能要点 |
|---|------|------|------|----------|----------|
| 1 | `49ea2a0` | 2026-11-23 | chore: 脱敏 leader 相关测试与设计文档中的本机用户名 | 2 | 测试夹具与设计文档把本机用户名换成 `dev`，重新推导 SipHash 管道名（配套 #2） |
| 2 | `1ee6baf` | 2026-11-23 | feat(leader+orchestrator): Grok 共享 leader 实例 + 编排主任务直发 Primary | 71 | leader 管道发现/传输/会话归属/重连；共享交互卡去重；编排主任务改 Primary 直发；worker 角色抽象；pwsh 退出码透传 |
| 3 | `db35ad9` | 2026-11-20 | feat: 任务编排助手 MVP（Ctrl+Shift+Enter 规划 → 工作流 → Goal 核对） | 31 | 规划 LLM、计划契约校验、Rhai 编译、独立 workflow run、里程碑卡片、助手 Goal |
| 4 | `f9595c6` | 2026-11-19 | fix: 内置 MCP 握手超时自愈 + 终端 PTY 跨会话按 cwd 复用 + 压缩记忆提示词改中文 | 8 | `startupTimeoutMs` 预算、握手失败重注册、PTY 按 cwd 池化、压缩摘要提示词中文化 |
| 5 | `15ee8df` | 2026-11-17 | feat: Grok compaction summary card + compaction memory digest | 22 | 压缩卡片、磁盘 checkpoint 读取、`compactions.md` 记录、合并进 `store.md`、退役 `store.json` |
| 6 | `22cb200` | 2026-11-14 | feat(exthost): 扩展宿主内存预算治理（P0/P1/P2）+ 回合末 JSON 卡片 | 60 | 图片/HTTP/流式文本/快照/终端 tombstone 上界；回合末 JSON 树卡片 |
| 7 | `93fef63` | 2026-11-13 | feat(view_image+review-loop): 图片读取引导 view_image、默认 raw；Goal/Plan 面板开关与灰色取消态 | 21 | `view_image` 默认 raw、`read_file` 拒图并引导；Goal/Plan 浮层开关与灰色 cancelled |
| 8 | `959f723` | 2026-11-11 | feat(music): 音乐面板 + 中央 mpv daemon；日志改文件镜像并移除崩溃辅助内存记录 | 108 | 完整音乐子系统、中央 mpv daemon、面板与设置；面板日志文件镜像；删除 memoryLog |
| 9 | `d250131` | 2026-11-07 | feat(review-loop): 送审改为用户消息 Goal + view_image 工具行/PDF 支持 | 30 | 用户消息行 Goal 三态、epoch、终态自动重试、hostPromptLedger、PDF OCR、图片工具行 |
| 10 | `88e6b5e` | 2026-11-04 | feat(mcp): chatacp-tools 新增 DeepSeek 网页搜索工具 search | 17 | `search` 工具、`agents.json` `search` 块、三路分派、配置面板类别 |
| 11 | `055b949` | 2026-11-04 | fix(chat): 工具运行整段折叠 + 回放标签不再被占位标题覆盖 | 5 | 连续工具整段折叠并分类汇总；回放 result 帧不覆盖 tool_call 标题 |
| 12 | `53cb13b` | 2026-10-28 | feat(flick): 内联 diff 与只读变更条 + 后端切换刷新模型目录 + 会话搜索/删除 | 21 | flick 内联 diff、外部写入只读条目、`set_config_option` 回传模型目录、`session/list` query |
| 13 | `7a6c25e` | 2026-10-27 | feat: 会话自动恢复 + browser 诊断/自动配对 + 状态栏 MCP 提示 | 24 | 会话自动恢复导出并续跑；browser 诊断与版本升级；状态栏 MCP 段 |
| 14 | `8ff23b5` | 2026-10-21 | fix(grok): 自动唤醒回合可见可取消 + 接管原生 ask_user_question + 已释放 terminal 收敛答复 | 26 | 自动唤醒回合、原生 `ask_user_question`、terminal tombstone 语义、billing 零值、送审机械门 |
| 15 | `051be7e` | 2026-10-13 | feat(chat-ui): ask_user 追问卡片分页与选中态 | 3 | 多字段逐题分页、进度点、选项选中态 |
| 16 | `49bead4` | 2026-10-13 | feat(view-image): llm 模式在端点未配置/调用失败时回退 raw | 10 | `view_image` llm 失败返回像素 + 回退说明 |
| 17 | `e441936` | 2026-10-13 | fix(chat): 思考块强制合并，patch 型工具行不再切段 | 3 | patch-only 工具更新不切思考段；相邻思考块合并 |
| 18 | `696c8b1` | 2026-09-22 | feat(workers): 已写文件改徽标+弹层 | 2 | 单行徽标 + 弹层文件清单（过滤/打开/Diff/复制） |
| 19 | `38db024` | 2026-09-22 | feat(ask-user): 追问卡片平铺选项+Custom 行，选项描述全链路透传 | 11 | 平铺选项行、Custom 行、选项描述透传 |
| 20 | `c794d6d` | 2026-09-19 | feat(review-loop): 两条 Cancel 语义 | 6 | Chat Cancel 不送审、Worker Cancel 不重试不退出、armed 超时顺延、reviewer prompt 精简 |

---

## 二、逐条功能逻辑与 Coax 落点

### 1. `49ea2a0` 脱敏 leader 测试与设计文档

**改了什么**：`src/__tests__/leaderPipe.test.ts` 的 golden 用例把本机用户名换成 `dev`，并据此重新推导
SipHash 管道名；`docs/design/2026-11-20-grok-leader-shared-instance.md` 的 Rust 示例路径同步改成 `dev`。
没有运行期代码改动。

**用户可见效果**：无。

**Coax 落点**：`[ ] 不适用`。Coax 没有 leader 管道推导与对应测试夹具，无需脱敏。
若后续实现 `F-LDR-1`，测试夹具应直接使用 `dev` 这类中性用户名。

---

### 2. `1ee6baf` Grok 共享 leader 实例 + 编排主任务直发 Primary

这是 20 笔里跨度最大的一笔（71 文件、+10510/-1127）。它把三件事合并提交：leader IPC、
编排「Primary 直发」、以及 worker/terminal 的小修。

#### 2.1 leader 管道发现与名称推导

**改了什么**：
- 新增 `src/acp-module/acp/leaderPipe.ts`。它复刻 Rust `Path::hash`（组件写入 + `chunk_bits` 尾字节）
  与 Windows `Prefix::Disk` 判别式，再对结果做固定密钥的 **SipHash-1-3**，得到
  `\\.\pipe\grok-leader-<16 hex>`。文件里同时给出 `LEADER_PROTOCOL_VERSION = 1`、
  `MAX_MESSAGE_SIZE = 64 MiB`、连接/注册/ready/takeover 各阶段超时。
- 入口符号：`sipHash13`、`leaderPipePath`、`leaderEndpointCandidates`、`listLeaderPipes`、
  `expandHome`、`suffixedLeaderSocketPath`。
- **功能要点**：`F-LDR-1` 按 grok 的规则推导 leader 管道名（含 `~` 展开、多候选顺序）。

**Coax 落点**：`[ ] 缺失`。
落点层 = **协议解析 / 进程接入**。建议新增 `desktop/Coax.Acp/LeaderPipe.cs`（SipHash-1-3 + Path::hash 复刻），
由 `GrokSessionOptions` 增加 `LeaderPipe`/`UseLeader` 选项，`GrokSession` 在 spawn 前解析端点。

#### 2.2 leader 发现、profile 判定与 detached 拉起

**改了什么**：新增 `src/acp-module/acp/leaderDiscovery.ts`。
- `parseLeaderList(raw)` 接受数组、`{leaders:[…]}` 或 NDJSON 三种形状；`isReachableLeaderEntry`
  要求 `classification` **整词**等于 `reachable`（注释点明 `Unreachable` 含 `reachable` 子串，不能用包含判断）。
- `leaderLogPath()` 指向 `~/.grok/leader.log`；`listLeaderPipes` / detached `grok agent leader` spawn；
  沙箱 profile 判定失败时回退。
- **功能要点**：`F-LDR-2` 发现已有 leader、必要时 detached 拉起、区分沙箱限制。

**Coax 落点**：`[ ] 缺失`。落点层 = **Service**。建议 `desktop/Coax.Desktop/Services/LeaderDiscovery.cs`，
或放进 `Coax.Acp` 与 `GrokLocation` 同层（它已是「找 grok 可执行文件」的现有入口）。

#### 2.3 leader 传输与 `AcpClient.attachDuplex`

**改了什么**：新增 `src/acp-module/acp/leaderTransport.ts`。
- 帧格式：4 字节大端长度 + UTF-8 JSON。控制帧（`register`/`registered`/`leader_ready`/
  `shutting_down`/`shutdown`/`pong`/`error`）本地消费；`acp` 帧把 `payload` 作为一条 NDJSON
  交给 `AcpClient`。
- `destroy()` 只关本连接，不拥有 leader 进程。
- `AcpClient.attachDuplex` 让客户端接管一条已存在的双工流，且**不进入** `globalAlive` / `taskkill` 路径。
- **功能要点**：`F-LDR-3` 长度前缀帧解析、ACP 帧转 NDJSON、连接生命周期与进程生命周期解耦。

**Coax 落点**：`[ ] 缺失`。落点层 = **协议解析**。
Coax 的 ACP 客户端在 `server/ChatACP.WorkerServer.Core/Acp/AcpClient.cs`（`class AcpClient`），
当前按 stdio 读写。需要给它加 `AttachDuplex(Stream)`（或等价的端点注入），并新增
`desktop/Coax.Acp/LeaderTransport.cs`。注意 Coax 的 `AcpClient` 是共享 Core 组件，
改动要同时考虑 `Coax.Acp/GrokSession.cs` 与 `server/ChatACP.WorkerServer.Core` 的使用方。

#### 2.4 跨窗口会话归属与接管仲裁

**改了什么**：新增 `src/acp-module/chat/leaderSessionClaim.ts`。
- claim 文件路径：`~/.chatacp/grok-leader/sessions/<sha1(normalizedCwd + "\0" + sessionId)>.json`。
- 内容记录 `owner`（windowId/pid/claimedAt）、`takeover`（请求方）、`releasedAt`。
- 写入走临时文件 + rename；读取方永远看不到半份 JSON。
- 关窗时 release；接管有 3 s 等待与 250 ms 结算窗口（两个接管者背靠背写 owner 时重新读一次）。
- **功能要点**：`F-LDR-4` 跨窗口会话所有权与接管仲裁。

**Coax 落点**：`[ ] 缺失`。落点层 = **Service**。
Coax 是「同一 home 单实例」模型（`Program.cs` 的 `coax-desktop-<user>-<组哈希>` 管道 + 转发），
但不同 `--shot` / `CHATACP_HOME` 的进程可以并行。若启用 leader，仍需要一份
「哪个进程正在驱动哪个 session」的磁盘仲裁。建议 `desktop/Coax.Desktop/Services/LeaderSessionClaim.cs`，
并在 `WorkspaceHost` / `WorkspaceRuntime` 的关闭路径 release。

#### 2.5 断线重连

**改了什么**：leader 连接断开后按 backoff 重连，重连后重发 `initialize` 并用 `session/load` 重放；
重放帧不再误触发 auto-wake。

**功能要点**：`F-LDR-5` 断线重连 + 重放不误触发唤醒。

**Coax 落点**：`[ ] 缺失`。落点层 = **协议解析 / 会话编排**。
`GrokSession` 目前没有重连逻辑；`SessionRuntime.Replaying` 有回放态，但没有「重连带起回放」的路径。
建议在 `desktop/Coax.Acp/GrokSession.cs` 加连接监督器，回放完成走 `SessionController` 的既有
`ApplyLoadCompletedAsync` 收尾。

#### 2.6 共享交互卡去重

**改了什么**：`permissionHandler` / `askHandler` / `grokExitPlanMode` 三处都按 `toolCallId` 去重；
`interaction_resolved` 在本地关闭卡片且**不回第二次 JSON-RPC**。新增
`src/acp-module/chat/grokExitPlanMode.ts`，处理 grok 的 `_x.ai/exit_plan_mode` 反向请求，
返回 `{outcome: approved|cancelled|abandoned, feedback?}`，并复用 elicitation 表单。

**功能要点**：`F-LDR-6` 交互卡按 `toolCallId` 去重；`F-LDR-7` 原生 `exit_plan_mode` 接管。

**Coax 落点**：
- 去重：`[ ] 部分缺失`。Coax 有 `ElicitationCardRow` / 权限行，但当前按请求 id 建 TCS
  （`WorkspaceState.PendingElicitations`），没有 `toolCallId` 维度。落点 = `ViewModels/MainWindowViewModel.cs`
  的 `AskUserFromMcpAsync` 与 `Coax.Acp/GrokSession.cs` 的反向请求分发。
- `exit_plan_mode`：`[ ] 缺失`。Coax 的 `GrokProtocol` 只有 `ElicitationCreate` 与常量
  `Vendor.AskUserQuestion`；未声明的 `x.ai/*` 反向请求走「软 ack 空结果」，
  对 grok 的强类型响应契约不成立。落点 = `Coax.Acp/GrokProtocol.cs` 加方法名 +
  `Coax.Acp/GrokSession.cs` 分发 + 复用 `ElicitationCardRow` 的五态计划审批条
  （`Rows.cs` 的 `PlanRow` 已有 pending/approved/feedback/cancelled/expired）。

#### 2.7 编排主任务直发 Primary

**改了什么**：`src/acp-module/orchestrator/orchestratorService.ts` 增加双通道模型：
- 通道 1（`primary`）：主任务由 Primary 在**当前会话**执行，`runPrimaryTask()`，
  `PromptKind = orchestrator_task`，不进 workflow。
- 通道 2（`steps`）：次要任务编译成 worker-only Rhai 脚本，宿主再合成一个只读 `design` 步。
- 两通道并行、独立失败；复核门复用 `WorkflowDispatch`：PASS 只通知，FAIL 开 Goal 并注入修复要求；
  入口 `clearGoal()`，无 designer 走 `setUserGoal` 回退，契约失败 `rejected` 恢复 Composer。
- 编排 run 支持 `runTimeoutMs` 覆盖（0 = 本次不限时）。

**功能要点**：`F-ORC-1` 主任务 Primary 直发；`F-ORC-2` 双通道并行与 design 步；
`F-ORC-3` 复核门复用 WorkflowDispatch。

**Coax 落点**：`[ ] 缺失`。落点层 = **ViewModel 编排 + Service**。
Coax 已有可复用的底座：`Services/WorkflowRunner.cs` 的 `RunAsync(workflow, input, notifyPrimary, …)`
与 Core `WorkflowEngine` 的 notify 语义。缺的是编排服务、PromptKind、双通道调度与复核门。

#### 2.8 worker 角色抽象

**改了什么**：`src/acp-module/workers/workerDuty.ts` 新增 `WORKER_ROLES`、
`dutyRoles(duty)`、`dutyCanServe(requested, actual)`、`anyDutyCanServe`。
`designer+reviewer` 合并职责同时满足 designer 与 reviewer 两个角色请求。

**功能要点**：`F-WRK-1` 角色级可用性判断，调用方不再自己比较合并职责。

**Coax 落点**：`[x] 部分已有`。
`server/ChatACP.WorkerServer.Core/Model/WorkersModel.cs` 有 `WorkerDutyId.DesignerReviewer = "designer+reviewer"`；
`Services/ReviewLoopService.HasCarrier()` 用「reviewer 或 designer+reviewer」判断载体；
`ViewModels/WorkbenchRows.cs` 有 `IsMergedDuty`。缺统一的 `dutyRoles` / `dutyCanServe` 抽象，
编排落地时需要（否则每个调用方重复写串比较）。落点 = `WorkersModel.cs` 或新
`desktop/Coax.Desktop/Services/WorkerRoles.cs`。

#### 2.9 pwsh 原生退出码透传

**改了什么**：`src/acp-module/bridge/terminal.ts` 给 `pwsh -Command` 追加
`if (-not $?) { if ($LASTEXITCODE) { exit $LASTEXITCODE } else { exit 1 } }`，
避免 `pwsh -Command 'cmd /c exit 7'` 统一返回 1，让 `terminal/wait_for_exit` 不再对 agent 说谎。

**功能要点**：`F-TRM-1` 透传命令自身的退出码。

**Coax 落点**：`[x] 不适用（已有等价语义）`。
`desktop/Coax.Acp/GrokTerminalBridge.cs` 的 `Terminal` 在 `useShell` 时用
`COMSPEC /d /s /c <line>`，并直接读取 `Process.ExitCode` 回填 `ExitStatusJson()`；
未退出时 `exitCode = null`，不谎报 0。Coax 默认壳是 cmd.exe，不存在 pwsh 的退出码折叠问题。
若以后把默认壳改成 pwsh，需要补同样的 guard。

---

### 3. `db35ad9` 任务编排助手 MVP

**改了什么**：
- 新增 `src/acp-module/orchestrator/` 四个模块：
  - `orchestratorService.ts`：单一活动计划、`plan.json` 持久化、进度卡与接管。
  - `planner.ts`：OpenAI 兼容 `/chat/completions`，附 store 摘录与 workers 快照；
    回包支持原样 / json 代码块 / 平衡花括号，确定性修复智能引号、单引号、未加引号键、
    尾随逗号、注释、`True/False/None`。
  - `planCompiler.ts`：契约校验（`ORCHESTRATOR_DUTIES`、只读职责不得声明 writes、
    `MISSING_FIELD`/`DUPLICATE_STEP_ID`/`UNKNOWN_DEPENDENCY`/`CYCLE` 等 issue code）、
    拓扑波次、固定 Rhai 模板。模型只产出 JSON，**不写脚本正文**。
  - `storeExcerpt.ts`：按 Markdown 标题切段，query token 命中打分（ASCII 词 ≥2 字符 + CJK 2-gram），
    按字符预算拼接；无命中不注入。
- 有界重试：`MAX_PLAN_ATTEMPTS=3`、`MAX_TRANSPORT_RETRIES=2`；408/429/5xx 与网络错误指数退避
  （尊重 `Retry-After`），400/401/403/404/413/422 立即失败；输出预算固定 128K；
  单次请求 `requestTimeoutMs` 默认 10 分钟。
- 配置块 `workers.orchestrator`：`enabled` / `llm` / `goalFromPlan` / `maxSteps` /
  `maxStoreChars` / `planTimeoutMs` / `requestTimeoutMs` / `keepPlans`；`llm` 缺省复用 `wci.llm`；
  不进 Agent Configuration 表单。
- 入口：`SessionController.beginOrchestration`，记真实用户锚点 `u<turn>`（`opensTurn:false`），
  busy 时拒绝并恢复 Composer；运行期普通发送即接管。
- 编译出的 Rhai 经 `WorkflowService.createDetached` 跑独立 run（`notifyPrimary:false` /
  `autoFocus:false`），终态 `sendHostNotify` 只注入一次 Primary 汇总。
- ReviewLoop 助手 Goal：新增 `source` / `originText` / `planId` / `anchorMessageId`，
  `setAssistantGoal` 以真实锚点 arm，暂停/取消/重启用语义与用户 Goal 一致。
- webview：`orchestratorCard` 里程碑卡（步骤状态、取消、交接、停止）、Goal/Plan 合并列表、
  `Ctrl+Shift+Enter` 一次性触发。

**功能要点**：`F-ORC-4` 配置块与校验；`F-ORC-5` 规划 LLM + 容错 JSON 解析；
`F-ORC-6` 有界重试与修复闭环；`F-ORC-7` 计划契约校验 + Rhai 编译 + 独立 run；
`F-ORC-8` 编排入口与接管；`F-ORC-9` 助手 Goal；`F-ORC-10` 里程碑卡与快捷键。

**Coax 落点**：全部 `[ ] 缺失`。逐项落点：
- `F-ORC-4` 配置块 → `Services/SharedConfig.Agents`（新增 `workers.orchestrator` 子树）+ `Services/AgentCatalog`
- `F-ORC-5` 规划 LLM → `desktop/Coax.Desktop/Services/Orchestrator/OrchestratorPlanner.cs`（`CompleteAsync`）
- `F-ORC-6` 重试与修复闭环 → 同 `OrchestratorPlanner`（300ms/900ms 退避、issue 回送修正提示）
- `F-ORC-7` 契约 + Rhai → `Services/Orchestrator/OrchestratorPlan.cs`（契约与校验）、`OrchestratorPlanCompiler`；
  运行复用 `Services/WorkflowRunner.cs` 的 `RunScriptAsync`
- `F-ORC-8` 编排入口 → `ViewModels/MainWindowViewModel.cs`（`OrchestrateAsync` / `StopOrchestration` / `TakeOverOrchestration`）
- `F-ORC-9` 助手 Goal → `Services/ReviewLoopService.cs`（`ReviewTarget` 扩 `Source`/`AnchorMessageId`）
- `F-ORC-10` 里程碑卡 + 快捷键 → `ViewModels/Rows.cs` 新增 `OrchestratorRow`、
  `App.axaml` 加 `DataTemplate`、`Views/MainWindow.axaml.cs` 加 `Ctrl+Shift+Enter`

Coax 侧已有但语义不同的部分：`ReviewLoopService` 的 `_goal` 取最后用户文本，没有 assistant goal
的 `source`/`anchorMessageId`；`Rows.cs` 的 `Goal` 是从计划首条推导（见 `F-GOAL-1`）。

---

### 4. `f9595c6` MCP 握手超时自愈 + PTY 按 cwd 复用 + 压缩提示词中文

#### 4.1 内置 MCP 握手预算与自愈

**改了什么**：
- `agent.ts` 给内置 `chatacp-*` HTTP MCP 的 `_meta.mcpConfig` 加 `startupTimeoutMs = 90_000`，
  吸收窗口启动期扩展宿主卡顿。
- 记录 `builtinMcpHttpNames` 与实际下发的 `sessionMcpSpecs`；握手失败的 server 进 `failedBuiltinMcp`。
- `/health` 恢复后经 `x.ai/session/update_mcp_servers` 重发开户时的 `mcpServers`，
  仅失败项加 `X-ChatACP-Retry` 击穿配置 diff；探测 20 次、重注册 2 次，两个计数分开。

**功能要点**：`F-MCP-1` 握手预算 90 s；`F-MCP-2` 失败后恢复重注册。

**Coax 落点**：`[ ] 缺失`。
- `desktop/Coax.Desktop/Services/McpHost.cs` 的 `BuildMcpServers()` 目前只发
  `{type,name,url,headers}`，没有 `_meta.mcpConfig`。加字段即可覆盖 `F-MCP-1`。
- `F-MCP-2` 需要 `Coax.Acp/GrokSession.cs` 新增 `UpdateMcpServersAsync`（发
  `x.ai/session/update_mcp_servers`），并让 `McpHost` 暴露「哪些端点被访问过/失败过」。
  Coax 的 `/health` 路径尚未实现（`McpHost` 有监听循环与鉴权，没有 health 恢复钩子）；落点层 = **Service**。

#### 4.2 终端 PTY 跨会话按 cwd 复用

**改了什么**：`TerminalBridge` 池化键从「sessionId」改成**规范化 cwd**；
- 退出/取消/释放立即归还壳槽（`freeSlot` 幂等）；
- 空闲壳 30 分钟 TTL、每 cwd 1 个、全局 6 个；
- 5 分钟清扫 + 会话关闭 `trimIdle`；
- tab 名带子目录后缀。

**功能要点**：`F-PTY-1` 按 cwd 池化与配额/TTL。

**Coax 落点**：`[ ] 缺失`。落点层 = **协议解析 / 进程接入**。
`desktop/Coax.Acp/GrokTerminalBridge.cs` 的 `Create()` 每次 `new Terminal(...)`，`terminal/release`
直接 `Dispose()` 并移除；没有壳池。Coax 另有 `Services/TerminalHost.cs`（用户终端页的 ConPTY）
与 `Services/AgentTerminals.cs`（agent 终端注册表，200 条上限），二者都不是 agent 壳池。

#### 4.3 压缩摘要提示词中文化

**改了什么**：`compactionDigest.ts` 的提示词与超长重写改中文，明确要求沉淀
「Agent 在本仓库的工作流」。

**功能要点**：`F-MEM-1` 压缩摘要提示词中文化。

**Coax 落点**：`[ ] 缺失`，且依赖 `F-CMP-3`/`F-CMP-4`（压缩记录与合并）先落地。

---

### 5. `15ee8df` 压缩卡片与压缩记忆

**改了什么**：
- 新增 `src/acp-module/chat/compactionCard.ts`。
  - grok 只在 `x.ai/session_notification` 的 `auto_compact_completed` 给 token 数；
    `summary_preview` 永远是 `None`。摘要实际落盘在
    `~/.grok/sessions/<urlencoded-cwd>/<session-id>/compaction_checkpoints/<id>.json`，
    正文是 `synthetic_reason = compaction_meta` 的 user item。
  - `updates.jsonl` 每个 `compaction_checkpoint` 标记一条，用来定位最新 checkpoint，不靠 mtime。
  - 卡片先以 pending 写入，再按同一 id upsert 摘要；带 `stale-session` 守卫。
- 新增 `src/acp-module/chat/compactionDigest.ts` + `fileLock.ts`。
  - 每次压缩向 `.vscode/.wci/memory/compactions.md` 追加一条记录（WCI 关闭也能写）。
  - 超过 10 条时把日志与 `store.md` 交给 `wci.llm`，输出替换 `store.md`；
    消费掉的字节从日志头部截断（truncate），运行期间追加的条目保留。
  - 模型失败、空文档、合并结果仍 ≥ 200k 字符时不写；下次压缩在失败退避后重试。
  - 文件锁是 advisory lock（stale/wait 时限）。
- 退役 `.vscode/.wci/memory/store.json`：删除 `wci/memory.ts`，`host_context` 去掉
  `memory_search` / `memory_checkpoint`（只留 snapshot），tool schema、context-mcp、
  dsh host-tools、HTTP `/call` 四处同步。
- `grokSessionDisk` 新增 `findGrokSessionDir`，复用 cwd 编码探测。

**功能要点**：`F-CMP-1` 压缩卡片；`F-CMP-2` 磁盘 checkpoint 读取；
`F-CMP-3` `compactions.md` 记录；`F-CMP-4` 合并进 `store.md`；
`F-CMP-5` 退役 `store.json` 并收窄 `host_context`。

**Coax 落点**：
- `F-CMP-1` `[ ] 缺失`。落点 = `ViewModels/Rows.cs` 新增 `CompactionRow`，
  `ViewModels/SessionRuntime.cs` 挂记录，`Coax.Acp/GrokUpdate.cs` 解析
  `auto_compact_completed`（当前未识别，落入通用 vendor 通知）。
- `F-CMP-2` `[ ] 缺失`。落点 = `server/ChatACP.WorkerServer.Core/Acp/GrokSessionDisk.cs`
  加 `FindSessionDir`，由 `Coax.Acp` 调用读取 checkpoint。
- `F-CMP-3`/`F-CMP-4` `[ ] 缺失`。落点 = 新 `desktop/Coax.Desktop/Services/CompactionLog.cs`
  与 `Services/MemoryStore.cs` 的 store 写入路径。注意 `MemoryStore` 现在**就是** `store.json`
  （`_path = .vscode/.wci/memory/store.json`），与 ChatACP 已退役的方向相反。
- `F-CMP-5` `[ ] 缺失（且需先决策）`。Coax 的 `McpToolSurface.HostContextAsync` 仍支持
  `memory_search` / `memory_checkpoint`，`McpHost` 的 tool schema 也列出 `memory_search`。
  直接照搬会改动既有工具契约与取证（`docs/design/2026-10-20-chat-acp-parity.md` 记录过现状），
  建议主任务先与用户确认是「跟随退役」还是「保留双写」。

---

### 6. `22cb200` 扩展宿主内存预算治理 + 回合末 JSON 卡片

**改了什么**：
- P0：
  - `shared/imageLimits.ts`：单图 8 MiB、一次合计 16 MiB、最多 8 张；超限整体拒绝，
    返回 `thumb`/`bytes` 瘦身回显，被拒时按 `restoreComposer` 回填草稿与图片。
  - ACP stdout 单行 32M 字符硬顶，按顶层 `id` 归属。
  - MCP / worker bridge / browser 守护进程的请求与响应体全部有界（`shared/httpBody.ts`，
    超限 reject，不「读一半当真值」）。
- P1：`snapshotStore` 改字符 LRU（超大单条不存但保留旧基线）；`EditTracker` 折叠预算；
  `lastPlanTextByAgent` 按回合清；terminal tombstone 64 条 + LRU + 头尾裁剪；
  镜像 ceiling 收紧并只告警一次。
- P2：流式正文改 `StreamText` 分片累积（`STREAM_TEXT_MAX_CHARS = 8M`，
  截断保头 30% / 保尾 70%，插可见标记）；工具明细只发 `detailSections`；
  三个 O(1) 计数（snapshot 字符、EditTracker pending、terminal released）挂进
  `[acp] -> session/prompt` 日志行（`memoryFacts.ts`）。
- 附带：回合末 JSON 卡片（`webview-ui/src/chat/jsonCard.ts`）：整条助手消息以 JSON 结尾时
  （围栏 json 块 / 整条 JSON / 独立 `{…}` 或 `[…]`），渲染为 YAML 形状树 + 单图标复制；
  **只对最后一条助手行、且会话空闲时**生效。

**功能要点**：`F-BUD-1` 附图合计闸门与恢复；`F-BUD-2` stdout 单行硬顶；
`F-BUD-3` HTTP 体有界；`F-BUD-4` snapshot LRU；`F-BUD-5` EditTracker 折叠；
`F-BUD-6` terminal tombstone；`F-BUD-7` 流式文本分片；`F-BUD-8` 只发 detailSections；
`F-BUD-9` O(1) 计数日志；`F-JSON-1` 回合末 JSON 卡片。

**Coax 落点**：
- `F-BUD-1` `[x] 部分已有`。`Services/ImageDecoder.cs` 有 `MaxImageBytes = 16 MiB` 与
  `MaxImagePixels = 40M`；`MainWindowViewModel.PendingImages` 有张数上限（`MaxImages`，取证钩子
  打印「最多 N 张图片」）。缺「一次合计 16 MiB」闸门、单图 8 MiB 的新口径与 `restoreComposer`
  回填。落点 = `Services/ImageDecoder.cs` + `MainWindowViewModel` 的发送前校验。
- `F-BUD-2` `[ ] 缺失`。`server/ChatACP.WorkerServer.Core/Acp/AcpClient.cs` 的
  `ReadStdoutAsync` 用 `StringBuilder lineBuf` 累积到 `\n`，没有长度上限（只对 stderr 尾部
  保留 8 KiB）。落点 = 同一 `ReadStdoutAsync` 加单行硬顶 + 超限按顶层 `id` 归属/丢弃。
- `F-BUD-3` `[ ] 缺失`。`Services/McpHost.cs` 读取请求体时没有字节上限；
  落点 = 新 `Services/HttpBody.cs` + `McpHost` 的读循环（超限回 4xx，不销毁 socket）。
- `F-BUD-4` `[ ] 缺失`。`server/ChatACP.WorkerServer.Core/Workers/FsSnapshotStore.cs` 是
  `Dictionary<string,string>` + lock，没有字符 LRU、单条上限或总量上界。
  落点 = `FsSnapshotStore` 加字符预算与 LRU 淘汰（超大单条不存、保留旧基线）。
- `F-BUD-5` `[x] 部分已有`。`SessionRuntime.MaxRowChars = 200_000` 与
  `MaxToolBodyChars = 400_000` 是单条上限，没有「折叠但仍列出、Undo 不可用」的条目。
- `F-BUD-6` `[ ] 缺失`。见 `F-TRM-2`（`GrokTerminalBridge` 无 tombstone）。
- `F-BUD-7` `[x] 部分已有`。`SessionRuntime` 用 `StringBuilder TurnAssistant`，
  `NoteStreamedText` / `CapToolBody` 有单条上限，但没有分片累积与「保尾」截断标记。
- `F-BUD-8` `[x] 部分已有`。`ToolRow.Sections` 的 `ToolSection` 只带
  `Label`/`Kind`/`Body`（外加图片），没有 detail/原始双份；`CapToolBody` 在源头截断。
- `F-BUD-9` `[ ] 缺失`。Coax 有 `Services/ProcessBudget.cs`（进程预算）与 `StartTrace`，
  但不是同样三个结构计数；不属于用户可见功能，可后置。
- `F-JSON-1` `[x] 部分已有`。`Controls/JsonTree.cs` 已能把 JSON 正文渲染成树，
  `ToolSection.IsJson` / `ShowRawBody` 与 `MainWindow.axaml` 的 `JsonTree` 绑定都在；
  缺的是「最后一条助手消息、空闲态才切换」的回合末判定。落点 = `MainWindowViewModel` 的
  `FinalizeAssistantTail` / `ISessionControllerHost.RebuildDisplayWindow`。

---

### 7. `93fef63` view_image 默认 raw + Goal/Plan 面板开关

#### 7.1 `view_image` 默认 raw

**改了什么**：
- `mode` 省略或未知 → `raw`（返回像素给调用模型；调用模型必须多模态）。
- `mode:"ocr"` 仍然本地 RapidOCR；PDF 输入保持 ocr（逐页文本层，扫描页渲染后 OCR）。
- `mode:"llm"` 需要配置 endpoint。
- `grok read_file` 先按扩展名拒绝图片；ACP 图片读取改回引导文案指向 `view_image`，
  避免 "Cannot read binary file" 被误读为「没有视觉」；`limit=0` 的存在性探测不再返回像素。
- tool schema、media MCP、dsh overlay、文档同步。

**功能要点**：`F-VI-1` 默认 raw；`F-VI-2` PDF 默认 ocr、llm/raw 拒绝 PDF；
`F-VI-3` `read_file` 拒图并引导 `view_image`。

**Coax 落点**：
- `F-VI-1` `[x] 部分已有`。`Services/ViewImageService.cs` 的 `RunAsync` 默认 `mode:"data"`，
  返回 data URI（`["bytes"]`、`["dataUri"]` 等字段），不是 MCP image content block；
  语义上接近 raw。缺 `raw`/`llm` 的命名与「调用模型必须多模态」的提示。
- `F-VI-2` `[ ] 缺失`。`ViewImageService` 只接受 `data` / `ocr`，无 PDF 分支。
- `F-VI-3` `[x] 已有（实现不同）`。`Coax.Acp/GrokFsBridge.cs` 的 `Read()` 对图片路径返回
  base64 data URL（`IsVisionImage` + `data:<mime>;base64,…`），不会落到
  `cannot read binary file`。缺的是「先拒绝并给出 `view_image` 引导」的提示文案。

#### 7.2 Goal/Plan 面板开关与灰色取消态

**改了什么**：
- Goal 与 Plan 统一 section header + checklist 行；Goal 行可点击开关
  （active/done → 灰色 cancelled，paused/cancelled → 重新启用），去掉行尾动作字。
- Goal 取消后保留灰色状态而非消失；消息气泡同步灰化；仅会话/agent 切换时才真正清除。

**功能要点**：`F-GOAL-1` Goal/Plan 浮层开关与灰色取消。

**Coax 落点**：`[x] 已有`。
- `ViewModels/MainWindowViewModel.cs`：`GoalText`、`GoalCancelled`、`GoalOpen`、`ToggleGoalEntry`。
- `ViewModels/Rows.cs`：`PlanEntryViewModel.ToggleCancelled`、`IsCancelled`。
- `Views/MainWindow.axaml.cs`：`OnGoalPillPressed`。
Coax 的 Goal 语义是「计划首条推导」，不是 ChatACP 的独立 Goal 实体；视觉行为已对齐。

---

### 8. `959f723` 音乐面板 + 中央 mpv daemon

**改了什么**（108 文件，是本批最大的一笔）：
- 新增 `src/acp-module/music/` 子系统：
  - 平台接入：`platforms/bilibili.ts`、`platforms/youtube.ts`（innertube + yt-dlp）、
    `platforms/lyrics.ts`、`platforms/text.ts`。
  - 登录态：`browserLogin.ts`（browser 工具 CDP / cookies.txt）。
  - 播放：`playbackService.ts`、`streamServer.ts`（loopback）、`queueStore.ts`、
    `playlistStore.ts`、`localLibrary.ts`、`downloadManager.ts`、`ytdlp.ts`。
  - 歌词：`lyricParser.ts`、`lyricMatch.ts`、`lyricLink.ts`、`lyricCacheStore.ts`。
  - 中央 daemon：`daemonClient.ts` + `daemon/*`（`daemonMain.ts`、`musicDaemon.ts`、
    `mpvHost.ts`、`mpvEnsure.ts`、`daemonLog.ts`），单实例跨窗口同步
    display/pause/seek/volume。
  - 插件宿主：`plugins/*` + `dist/music-plugin-host.js`（MusicFree 风格插件）。
- 新增 webview 面板 `media/acp-music/`（搜索/正在播放/歌单/历史/下载/本地/设置/账号）。
- `package.json` 增加 `chatacp.music.show` 命令与激活事件；`agents.json` 增加顶层 `music` 块
  （`enabled`/`cacheDir`/`defaultQuality`/`statusBar`/`maxCacheBytes`/`fetchTimeoutMs`/
  `youtubeBackend`/`ytdlpPath`/`ytdlpCookiesFile`）。
- 插件宿主依赖只进 devDependencies，主扩展运行时不新增依赖。
- 日志：`src/shared/log.ts` 增加 `addLogFileMirror`（按行过滤把面板行镜像到文件，
  写盘失败不影响 panel）；music 把含 `[music` 的行写 `~/.chatacp/music/chatacp-music.log`。
- 删除 `src/shared/memoryLog.ts` 与其测试，移除宿主三处 `memorySample` 接线与 webview 心跳。

**功能要点**：`F-MUS-1` 音乐模块与搜索/取流/下载；`F-MUS-2` 中央 mpv daemon；
`F-MUS-3` 音乐面板与命令；`F-LOG-1` 面板日志文件镜像；`F-LOG-2` 移除崩溃辅助内存记录。

**Coax 落点**：
- `F-MUS-1` / `F-MUS-2` / `F-MUS-3` `[ ] 缺失`。落点 = **新子系统 + 新页签**。
  建议 `desktop/Coax.Desktop/Services/Music/`（平台、队列、歌词、daemon 客户端），
  一个独立进程工程（如 `desktop/Coax.MusicDaemon/`）承载 mpv 与单实例 IPC，
  `Views/MusicPanel.axaml` + `ViewModels/MusicPanelViewModel.cs` 作为
  `TabControl#WorkbenchTabs` 的新 `TabItem`。`SharedConfig.Agents` 加 `music` 块。
  这一项与「研究提交并在当前项目实现」的字面要求一致，但它与 Coax 桌面端的核心用途
  （ACP 会话宿主）关系最远，建议主任务与用户确认优先级。
- `F-LOG-1` `[ ] 缺失`。Coax 只有诊断口（`COAX_LAYOUT_TRACE`、`COAX_START_TRACE`、
  `COAX_TERMHOST_TRACE`、`COAX_TITLEBAR_TRACE`）按需写文件，没有「面板行常驻镜像」。
  落点 = `MainWindowViewModel.AddLog` 旁路 + 新 `Services/PanelLog.cs`。
- `F-LOG-2` `[x] 不适用`。Coax 从未实现 `memoryLog`，无需删除。

---

### 9. `d250131` 送审改为用户消息 Goal + hostPromptLedger + PDF

**改了什么**：
- ReviewLoop 的 composer「送审」按钮移除，改为**用户消息行上的 Goal 开关**
  （`reviewLoopGoal{messageId,text}`，三态 active/paused/done）。
- `epoch` 代际：旧目标迟到的裁决不会落到新目标。
- `GOAL_RETRYABLE_END` 终态在下一正常回合结束时自动重试；goal 模式关闭 armed idle 计时。
- 更早的用户原话移入 `round-NN-user-words-for-reviewer.md` 侧文档，提示词只给路径。
- 新增 `src/shared/hostPromptLedger.ts`：宿主自有 prompt（Review 反馈 / worker notify / 恢复）
  按 ACP session id 落盘，`session/load` 重放时按正文匹配补标 `hostAuthored`，
  Review 意见不会被当成验收基准。
- `view_image` 的 ocr 模式支持 PDF：逐页文本层（≥24 字符即用），扫描页经 pypdfium2 渲染 +
  RapidOCR；默认前 20 页、10 分钟超时下限、页数/时间预算（`stoppedReason: page_cap/time_budget`）；
  llm/raw 拒绝 PDF。
- tool-ui：`view_image` 调用映射为 image kind 工具行，点击直接打开图片；
  grok MCP 调用从 `_meta`/serde 信封探测工具名。

**功能要点**：`F-RL-1` 用户消息 Goal 三态；`F-RL-2` epoch 代际；`F-RL-3` 终态自动重试；
`F-RL-4` 用户原话侧文档；`F-RL-5` hostPromptLedger；`F-VI-4` PDF OCR；
`F-VI-5` 图片工具行可点击；`F-TOOL-1` 信封探测工具名。

**Coax 落点**：
- `F-RL-1` `[ ] 缺失`。Coax 的 `ReviewLoopService` 只有 `Toggle()`/armed，
  `_goal = target.LastUserText()`，没有用户行上的三态开关。落点 =
  `ViewModels/Rows.cs` 的 `UserRow` 加 Goal 状态 + `ReviewLoopService` 的 `setGoal` 类接口。
- `F-RL-2` `[ ] 缺失`。`ReviewLoopService` 用 `_round` + `ReviewTarget.Turn` 校验归属，
  没有 epoch；落点同上。
- `F-RL-3` `[ ] 缺失`。无 idle 计时，也没有 `GOAL_RETRYABLE_END` 重试。
- `F-RL-4` `[ ] 缺失`。Coax 把 `_goal` 直接写进 subject 首段，不生成侧文档。
- `F-RL-5` `[ ] 缺失`。落点 = 新 `Services/HostPromptLedger.cs`，
  与 `Coax.Acp/TranscriptRecorder.cs` / `SessionController` 的 `session/load` 回放路径接。
- `F-VI-4` `[ ] 缺失`。见 `F-VI-2`。
- `F-VI-5` `[x] 部分已有`。`MainWindowViewModel` 在工具行 path 是图片时加
  `ToolSection("图片","image","",imagePath)`，`App.axaml` 用 `Border.toolImage` + `Image` 显示缩略图；
  **没有**点击打开（`ImageLightbox` 只接 Markdown 图片与查看器）。落点 = `App.axaml` 的
  `toolImage` 加 `PointerPressed` → `ImageLightbox.Show`。
- `F-TOOL-1` `[x] 部分已有`。`Coax.Acp/GrokUpdate.cs` 读
  `_meta["x.ai/tool"]`（外层与 update 内层两种位置）；没有 serde 信封（`_meta` 嵌套 `params`）探测。
  Coax 的 grok 版本是否产生该形态未验证，建议先取证再补。

---

### 10. `88e6b5e` DeepSeek 网页搜索工具

**改了什么**：
- 新增 `src/acp-module/bridge/search.ts`：POST `{baseUrl}/v1/tools/search`（Bearer），
  返回 `{query,count,results[]}`（`title`/`url`/`snippet`/`summary`/`content`/
  `rerank_score`/`authority`/`date`/`site_name`/`site_icon`）。
- 参数：`query`（1–128 码点，支持 `site:`/`-site:`/`"短语"`/`lang:`/`after:`/`before:`）、
  `count`（1–50）、`needContent`、`oriQuestion`、`localization`。
- `agents.json` 顶层 `search` 块（`baseUrl`/`apiKey`/`count`/`needContent`/`localization`/
  `timeoutMs`）；`apiKey` 只在扩展宿主读取、不下发 agent；standalone 兜底只读
  `CHATACP_SEARCH_*`。
- 分派三路一致：HTTP MCP `/mcp/tools`、`/call`（dsh overlay）、stdio 兜底。
  错误带状态与提示（401/402/429）。
- 契约三处同步：`toolSchemas.ts`、`media/mcp/tools-mcp.mjs`、dsh `host-tools.mjs`。
- Agent Configuration 面板新增「网页搜索（DeepSeek）」类别（apiKey 为密码字段）。

**功能要点**：`F-SRCH-1` search 工具；`F-SRCH-2` 配置块与密钥边界；
`F-SRCH-3` 三路分派一致；`F-SRCH-4` 配置面板类别。

**Coax 落点**：全部 `[ ] 缺失`。逐项落点：
- `F-SRCH-1` 工具 → `desktop/Coax.Desktop/Services/McpToolSurface.cs` 的 `Dispatch` switch 加
  `"search"`，新 `Services/SearchBridge.cs`
- `F-SRCH-2` 配置与密钥边界 → `Services/SharedConfig.cs`（`search` 块）；
  Coax 是单进程桌面端，没有「扩展宿主 → webview」的下发链路，`apiKey` 天然只在进程内，
  不需要照搬三路副本
- `F-SRCH-3` 分派一致 → Coax 只有一条进程内分派（`McpToolSurface`），实现一次即覆盖
- `F-SRCH-4` 配置面板类别 → `Services/AgentCatalog.cs` 与 agent-config 表单
  （`MainWindowViewModel` 的 `AcMcpServers` 一带已有表单回填先例）
- 错误映射：401/402/429 的提示文案直接复用 `SearchBridge` 的状态映射

---

### 11. `055b949` 工具运行整段折叠 + 回放标签

**改了什么**：
- `Transcript.tsx`：任意**连续**工具调用折叠为**一组**（不再按 kind 拆行）；
  表头按类别汇总「查看 N 个文件 · 编辑 N 个文件 · 执行 N 条命令 · 工具 N 项」，
  编辑按**唯一路径**计数；工具/批次行底部间距收紧到 3px。
- `SessionController.loadSession` 清空 `toolCallId → label` 表；历史回放的 result 帧只带输出，
  不再用占位 title 覆盖 `tool_call` 已给出的可读标题。

**功能要点**：`F-TOOL-2` 连续工具整段折叠与分类汇总；`F-TOOL-3` 回放不覆盖标题；
`F-UI-1` 行底部间距 3px。

**Coax 落点**：
- `F-TOOL-2` `[x] 部分已有`。`ViewModels/Rows.cs` 的 `ToolBatchRow.FamilyOf` 只把
  `read|list|search|fetch` 归 `view`、`execute` 归 `exec`，其余不合并；
  `Label` 只有「查看 N 个文件 / 执行 N 条命令」，没有「编辑 N 个文件（唯一路径）」与「工具 N 项」。
  落点 = `ToolBatchRow`（合并条件与 `Label`）+ `MainWindowViewModel` 的 `GroupToolRows`
  （`DisplayRows` 组装处）。
- `F-TOOL-3` `[x] 已实现`。`MainWindowViewModel.UpsertTool` 现在只在
  `isUpdate && !TargetReplaying` 时覆盖 title；回放期的 result 帧保留 `tool_call` 给出的标题。
- `F-UI-1` `[x] 不适用/已有`。Coax 的样式在 `Themes/MainWindowStyles.axaml` / `App.axaml`，
  行距是本地 XAML 值，不是 nx CSS 的 3px；视觉上无需逐像素照搬。

---

### 12. `53cb13b` flick 内联 diff + 只读变更条 + 模型目录 + 会话搜索

**改了什么**：
- `_meta.flickEdit` 的 hunk 由 `Transcript` 的 `DiffLines` 直接着色渲染（`+`/`-`/上下文/折叠），
  带 diff 的行不再整行跳 `openDiff`。
- changes 条支持外部写入：`EditTracker.recordExternal` 记 `readOnly` 条目
  （Keep 关闭、Undo 拒绝、undoAll 只计可还原项）；patch-only 变更按 diff 的 ± 行计数；
  `tool_call` 与参数更新两条路径都会记录（云路径把 `flickEdit` 挂在 `tool_call_update` 上）。
- `session/set_config_option` 可回传 `models` / `modes` / `sessionReset`
  （flick 换后端后模型目录整体替换，换绑定时清会话）。
- `session/list` 支持 `query` 透传；严格校验的 agent 拒绝该字段时退回不带 query 再请求一次。
- 会话历史：删除后先把该行移出缓存再刷新；换后端状态行改 `configId` 标注。
- `SessionPickers`：runtime / backend 配置项排在 mode / model 之后，不落折叠抽屉。
- 文档：测试模型策略固定 `DEEPSEEK_V4_FLASH_0731` 并有守卫测试。

**功能要点**：`F-DIFF-1` flick 内联 diff；`F-EDT-1` 外部写入只读条目；
`F-CFG-1` 配置项回传模型目录/重绑清会话；`F-SESS-1` `session/list` query 与回退；
`F-SESS-2` 删除后缓存同步；`F-CFG-2` picker 顺序。

**Coax 落点**：
- `F-DIFF-1` `[ ] 缺失`。Coax 有 `ChangeEntry.DiffLines` / `HunkRow`（变更条），
  但工具行没有 `diff` 类 `ToolSection`，也不解析 `_meta.flickEdit`。
  落点 = `MainWindowViewModel` 的工具更新处理（`UpdateToolRow` 一带）+ `Rows.cs` 的
  `ToolSection` 增加 `diff` 种类 + `App.axaml` 模板分支。
- `F-EDT-1` `[ ] 缺失`。`Services/ChangeTracker.cs` 只有 `Pending/Kept/Undone/Failed/Conflict`
  五种 `ChangeStatus`，没有 `ReadOnly`；`Record(GrokFileWriteEvent)` 只接宿主写入。
  落点 = `ChangeStatus` 加 `ReadOnly`，`Record` 旁加 `RecordExternal`，`KeepAsync`/`UndoAsync`/
  `UndoAllAsync` 跳过只读项。
- `F-CFG-1` `[ ] 缺失`。`Coax.Acp/GrokSession.SetConfigOptionAsync` 返回结果，但两个调用方
  （`MainWindowViewModel` 的 reasoning_effort、`WorkerPool` 的 config 切换）都不处理
  `models`/`modes`/`sessionReset`。
- `F-SESS-1` `[ ] 缺失`。`GrokSessionListResult`（`server/ChatACP.WorkerServer.Core/Acp/GrokSessionDisk.cs`）
  只有 `Sessions` / `NextCursor`；无 query 字段。
- `F-SESS-2` `[x] 已有`。`MainWindowViewModel` 有 `RequestDeleteSession` / `ConfirmDeleteSession`
  与 `ProbeSessionList` 取证；删除后刷新列表。ChatACP 的「先移出缓存」是它的 store 细节。
- `F-CFG-2` `[x] 已有（结构不同）`。Coax 的 worker 输入卡按宽度折叠
  （`MainWindow.axaml.cs` 的 `ApplyWorkerComposerFit`），picker 顺序在 XAML 里固定；
  没有 ChatACP 的抽屉优先级问题。

---

### 13. `7a6c25e` 会话自动恢复 + browser 诊断 + 状态栏 MCP 提示

**改了什么**：
- 会话自动恢复（`~/.chatacp/session-recovery.json`）：
  - 配置 `{enabled, patterns, maxConsecutive, promptTemplate}`；首次缺失时以 `wx` 引导，
    配置不可用则 fail-closed 且不改写文件。
  - `session/prompt` 命中规则时先把 Primary 镜像导出到
    `sessions-export/session-export-<时间戳>.md`，再 `newSession` 并注入
    「`sessions-export\<file>`，继续任务」。
  - 恢复轮不送审（ReviewLoop 让位、Validation 跳过）；额度只在会话建立成功后计数；
    恢复说明在 `clearChat` 之后以注入行发布，并列出随旧会话丢弃的排队消息。
- browser 工具：失败时自动拉 `/status` 诊断（daemon/扩展版本、skills、mismatch 命令）；
  daemon 与扩展版本真不匹配时自动 `upgrade` 并重试一次（10 分钟冷却 + 单飞）；
  action 表随已安装 `SKILL.md` 更新（`browserCatalog.ts`），未知 action 转发 daemon。
- 状态栏 tooltip 增加 MCP 服务段（`statusBarTooltip.ts`：只描述本次会话被提供的 server
  与传输方式，不声称运行健康）。

**功能要点**：`F-REC-1` 会话自动恢复；`F-REC-2` 恢复轮让位与注入行；
`F-BRW-1` browser `/status` 诊断；`F-BRW-2` 版本不匹配自动升级；
`F-MCP-3` 状态栏 MCP 段。

**Coax 落点**：
- `F-REC-1`/`F-REC-2` `[ ] 缺失`。Coax 有 `SessionController` 的会话切换与
  `TranscriptRecorder`，但没有错误模式配置、导出与自动续跑。落点 =
  新 `Services/SessionRecovery.cs` + `SessionController` 的 prompt 失败分支。
  Coax 的 `--shot` 取证与 `StartTrace` 可复用来写恢复说明行。
- `F-BRW-1`/`F-BRW-2` `[ ] 不适用`。Coax 的 `Services/BrowserCdp.cs` 是**自启 Chrome**
  + CDP 直连（`/json/version` → WebSocket），不是 Kimi WebBridge 的 daemon + 扩展配对模型；
  没有 `/status` 与 `upgrade` 可对接。若用户要求对接 Kimi WebBridge，需要另起一层
  daemon 客户端，属于新功能而非补齐。
- `F-MCP-3` `[ ] 缺失`。Coax 的状态栏是 `StatusText`（`MainWindowViewModel`），
  没有 tooltip 聚合。落点 = `MainWindow.axaml` 状态胶囊的 `ToolTip.Tip` 绑定 +
  `MainWindowViewModel` 生成 MCP 段（数据来自 `McpHost.BuildMcpServers` 的 name/type）。

---

### 14. `8ff23b5` 自动唤醒回合 + 原生 ask_user_question + 已释放 terminal

**改了什么**：
- 后台任务自动唤醒：仅对 grok 广告 `x.ai/userMessageEcho` 的注入 turn 生效；
  注入 prompt 渲染为「Agent 注入」行并标 `injected`；wake 回合**并入 busy**（Stop 可点），
  cancel 走 `session/cancel` 通知；`turn_completed` 释放并排空发送队列；
  另有 15 分钟静默 fail-safe（`WAKE_HOLD_IDLE_MS`，每次更新顺延）。
- `terminal/*`：release 留 256 条有界 tombstone；ACP 反向路径传 `unknownTerminal=gone`，
  已释放/外来 id 回终止态而非报错，终止 grok 对旧 task 的轮询（曾单窗口 7.3 万行 WARN）。
- Grok 原生 `ask_user_question`：解析 gateway 包裹与非包裹两种 wire 形态，复用 ask_user 卡片，
  按 `AskUserQuestionExtResponse` 回包（含 plan 模式 `skip_interview`、无 handler 回 `cancelled`）。
  注释明确：任何其他形状会让工具调用失败（`missing field outcome`），软 ack `{}` 不可用。
- billing：config 存在但零值标量被 proto3 省略时按已用 0% 处理，额度不再从状态栏消失。
- ReviewLoop：送审提示词带用户原话（latest/history 分块），新增 `requirementCheck` 与机械
  PASS 闸门 `passRejection`；锚点被挤出镜像窗口不再中止送审，主体为空或写盘失败回 `Armed`。

**功能要点**：`F-WAKE-1` 自动唤醒回合与 busy 并入；`F-TRM-2` 已释放 terminal 收敛；
`F-ASK-1` 原生 `ask_user_question` 接管；`F-BIL-1` billing 零值；`F-RL-6` 送审提示词与机械门；
`F-RL-7` 锚点被挤出不再中止。

**Coax 落点**：
- `F-WAKE-1` `[ ] 缺失`。本会话全库 grep `Wake|wake|injected|Injected` 在 `desktop/` 无命中。
  落点 = `ViewModels/SessionController.cs` 的回合状态机 + `Rows.cs` 新增「Agent 注入」用户行 +
  `MainWindowViewModel` 的 `Busy`/`CanStop` 与排队排空。
- `F-TRM-2` `[ ] 缺失`。`Coax.Acp/GrokTerminalBridge.cs` 的 `Require()` 对未知 id 直接
  `throw new AcpException($"unknown terminal: {id}")`；`terminal/release` 立即移除，无 tombstone。
  落点 = `GrokTerminalBridge` 加 `_released` 有界字典与「终止态 result」。
- `F-ASK-1` `[ ] 缺失`。`Coax.Acp/GrokProtocol.cs` 只有常量
  `Vendor.AskUserQuestion = "x.ai/ask_user_question"`；`GrokSession` 的反向请求分发只处理
  `elicitation/create` 等，未知 `x.ai/*` 走软 ack。落点 = `GrokSession` 反向请求 case +
  新 `Coax.Acp/GrokAskUser.cs`（解析两种 wire 形态）+ 复用 `ElicitationCardRow`。
- `F-BIL-1` `[x] 部分已有`。`Coax.Acp/GrokModels.cs` 的 `GrokBillingSnapshot.UsedPercent`
  只读 `usedPercent`/`used_percent`；零值被省略时返回 null。落点 = 加「config 存在但标量缺失
  → 0%」的判定。
- `F-RL-6` `[x] 部分已有`。`ReviewLoopService` 已把 `_goal` 写进 subject 的
  「用户设定目标（验收基准）」段，并有 `PassRejection(verdict)` 机械门与
  `ReviewRequirement`/`requirementCheck` 记录。缺「latest/history 分块」与「用户原话侧文档」。
- `F-RL-7` `[x] 部分已有`。Coax 用整段会话流导出（`ReviewSnapshot.Transcript`），
  没有镜像窗口，因此不存在「锚点被挤出」；主体为空走 `NO_PRIMARY` 并 `Stop`，
  与 ChatACP 的「回 Armed」不同。是否需要改回 Armed 取决于产品语义，建议主任务确认。

---

### 15. `051be7e` 追问卡片分页与选中态

**改了什么**：`Cards.tsx` 多字段追问改为逐题分页（进度点 + 上一题/下一题、已填计数），
单字段仍平铺；选项渲染带选中态高亮（单选/多选/自定义行）、字段序号与描述、自定义输入框；
`next.css` 补 `elic-*` 分页/选中态样式。

**功能要点**：`F-ASK-2` 逐题分页与选中态。

**Coax 落点**：`[x] 已有`。
- `ViewModels/Rows.cs`：`ElicitationCardRow.CurrentField`、`Dots`、`PrevCommand`/`NextCommand`、
  `ElicitationDotViewModel`、`ElicitationOptionViewModel.IsActive`。
- `Views/MainWindow.axaml.cs`：`00p` 取证里对 `ElicitationCardRow` 的 `PrevCommand` 调用。
- `App.axaml` 的 `ElicitationCardRow` 模板承载 dot / 分页 / 选项行。

---

### 16. `49bead4` view_image llm 回退 raw

**改了什么**：`viewImage.ts` 与 `media/mcp/tools-mcp.mjs` 的 llm 模式在端点未配置或调用失败时，
不再报错，而是返回原始图片字节 + 一条说明（回退原因、调用模型须多模态）；
tool schema、dsh host-tools、文档同步。

**功能要点**：`F-VI-6` llm 失败回退 raw 并说明。

**Coax 落点**：`[ ] 不适用（无 llm 模式）`。
`Services/ViewImageService.cs` 只有 `data` 与 `ocr`；若将来加 `llm`，回退应直接返回
`data` 分支的 data URI 与 `note` 文本，形状可复用 `RunAsync` 的 `Err`/`Ok` 结构。

---

### 17. `e441936` 思考块强制合并 + patch 工具不切段

**改了什么**：
- `chatStore.toolLine` 只有会插入新行的帖子（`!patch`）才 bump `streamSeg` 并冻结上行时钟；
  patch-only（子代理卡每次进度）只做原地 `patchTool`。
- thought 分段时若 transcript 末尾已是思考行则并入（新增 `segmentBase` 判定）；
  同源保持 streaming，异源合并文本但保留已冻结时长。
- 保证渲染形态只有「思考 → 输出/工具/Plan → 思考」或合并成一块。

**功能要点**：`F-TH-1` patch-only 不切段；`F-TH-2` 相邻思考块合并。

**Coax 落点**：`[x] 已有`。
`ViewModels/MainWindowViewModel.cs` 的工具更新路径已区分 `isPatch`：
`isPatch = isUpdate && _toolRows.ContainsKey(id)`，只有 `!isPatch` 才
`FinalizeAssistantTail()` / `_assistantRow = null` / `CloseThought()`；注释直接引用
`e441936`。思考分片在 `_thoughtRow` 存在时追加，否则新起一行。

---

### 18. `696c8b1` 已写文件徽标 + 弹层

**改了什么**：平铺 changes-bar 换成单行「已写文件 N」徽标，点击经 `NavPopover` 弹出文件列表：
路径过滤框 + 42vh 滚动列表，每行保留 打开/Diff/复制；Escape/点击外部关闭，徽标可反复开合。

**功能要点**：`F-UI-2` 徽标 + 弹层（过滤、打开/Diff/复制）。

**Coax 落点**：`[x] 部分已有`。
`Views/MainWindow.axaml` 有 `Button.writesBadge` + `Flyout`，标题 `WritesHeader`、
列表 `WrittenFiles`（纯文本）、`WritesTip`；`MainWindowViewModel` / `WorkbenchRows` 提供
`HasWrites` / `WriteCount` / `WrittenFiles`。缺过滤框与每行「打开 / Diff / 复制」动作。
落点 = `MainWindow.axaml` 的 `Flyout` 内容 + `WorkbenchRows` 的 `WrittenFiles` 改为
带命令的行模型。

---

### 19. `38db024` 追问卡片平铺选项 + 描述透传

**改了什么**：
- `questionsToFields`：select 的 `oneOf` 携带 `option.description`；`multiselect` 新增
  `multiOptions`（label+description），解析侧 ACP `oneOf` 同步透传。
- `ElicitationCard`：单选由下拉改为平铺选项行（label+description 两行，Copilot `ask_question`
  风格），末尾「自定义…」行点选后展开输入框；多选升级为 label+description 复选行。
- toolSchemas 要求 agent 填写选项说明；dsh 与 stdio 两份契约副本同步。

**功能要点**：`F-ASK-3` 平铺选项与 Custom 行；`F-ASK-4` 选项描述全链路透传。

**Coax 落点**：`[x] 已有`。
`ViewModels/Rows.cs` 的 `ElicitationFieldViewModel` 有 `ElicitationOptionViewModel`
（`Title`/`Description`/`HasDescription`/`IsActive`）、`CustomOptionId`、
`IsMulti`/`IsSingleChoice`、`Choose` 的 checkbox 语义；`App.axaml` 的选项行模板两行布局。
`McpToolSurface.AskUserAsync` 也把 `questions` 转成卡片（`MainWindowViewModel.AskUserFromMcpAsync`）。
是否在 tool schema 文案里强制要求 agent 填 description 未核对（Coax 的 `agents.json` 工具描述
在 `McpHost` 的 schema 区），属于文案级差异，记为 `[x] 部分已有`。

---

### 20. `c794d6d` 两条 Cancel 语义

**改了什么**：
- Chat 面板 Cancel：`stopReason` 命中 `/cancel/i` 的回合不自动送审、不算 `PRIMARY_ERROR`，
  环路保持 armed，用户下一轮成为新主体。
- Worker 面板 Cancel：`WorkerSessionRuntime` 新增 `lastTurnCancelled`（仅 busy 时置位、
  `sendAndWait` 回合前清陈旧标志）；`dispatchForVerdict` 收到 `cancelled` 后不重试、不写意见、
  不注入，回 armed 且轮次编号延续。
- armed 空闲超时在 Primary 回合在途或 carrier busy 时顺延，不再把在途返工掐死成
  `ARMED_IDLE_TIMEOUT`。
- Reviewer prompt 精简：首轮不带 JSON 规则，retry 附带完整判定规则。

**功能要点**：`F-RL-8` Chat Cancel 不送审；`F-RL-9` Worker Cancel 不重试不退出；
`F-RL-10` armed 超时顺延；`F-RL-11` reviewer prompt 精简。

**Coax 落点**：
- `F-RL-8` `[ ] 缺失`。`ReviewLoopService.WantsTurnEnd` 只看 phase/key/turn，不看
  `stopReason`；`MainWindowViewModel.CancelAsync()` 仅发 `session/cancel` 并改状态文案。
  落点 = `ReviewLoopService` 的回合结束入参加 `stopReason` 判定（`/cancel/i`）。
- `F-RL-9` `[ ] 缺失`。Coax 的 `AskReviewerAsync` 在 `result["ok"] != true` 时返回 null，
  调用方 `Stop("SEND_FAILED")`；没有 `cancelled` 分支。落点 = `WorkerPool.SendAsync` 的返回
  增加 `cancelled`，`ReviewLoopService` 回 Armed。
- `F-RL-10` `[ ] 缺失`。Coax 没有 idle 超时计时器，所以也没有顺延；若实现 `F-RL-1`
  的 goal 模式，需要一并加。
- `F-RL-11` `[x] 部分已有`。`ReviewLoopService.BuildReviewerPrompt` 是单一模板，
  没有「首轮不带 JSON 规则 / retry 附带」的分支。属于提示词成本优化，可后置。

---

## 三、已知不适用项

以下能力属于 VS Code 扩展宿主或 ChatACP 的 webview/扩展生态，Coax 是原生桌面进程，
不需要照搬。逐项说明理由。

| 能力 | 提交 | 为何不适用 |
|------|------|------------|
| webview 消息协议（`HOST_TO_WEBVIEW_TYPES`、`nextApi.ts`、`postMessage`、`chatStore`） | 全部 UI 类提交（#5、#6、#7、#9、#11、#15、#17、#19） | Coax 用 Avalonia 直接绑定 ViewModel；行模板在 `App.axaml` 的 `DataTemplate`。协议层的「消息类型」在 Coax 对应「行模型类型」 |
| Extension host 内存预算里的「扩展宿主与其它扩展共享 V8 堆」 | #6 | Coax 是单进程 .NET，没有共享宿主的第三方扩展；只保留与运行期峰值相关的上限（行字符、图片像素、HTTP 体） |
| `media/` 下的独立 MCP 脚本与 dsh overlay 三路契约同步 | #10、#15、#19、#2 | Coax 只有一个进程内的 `McpToolSurface` + `McpHost`；没有「扩展宿主 vs stdio 兜底 vs dsh overlay」三份副本 |
| `x.ai/session/update_mcp_servers` 的 `X-ChatACP-Retry` 击穿配置 diff | #4 | 这是 ChatACP 为了让 grok 重新握手自己的 loopback 端点而设计的；Coax 若实现 `F-MCP-2`，可以直接重发同一份 `mcpServers`，不需要「击穿 diff」的头 |
| 面板日志文件镜像的 `addLogFileMirror` 接线 | #8 | Coax 的日志是 ViewModel 的 `AddLog` + 诊断口；`F-LOG-1` 需要的是等价能力（按前缀镜像到文件），不是同一份 API |
| 崩溃辅助内存记录（`memoryLog.ts` 删除） | #8 | Coax 从未实现，无需删除 |
| Kimi WebBridge browser daemon `/status` 诊断与 `upgrade` 自动配对 | #13 | Coax 的 `BrowserCdp` 自启 Chrome 并直连 CDP，没有扩展版本配对模型；对接 WebBridge 是新功能 |
| `package.json` 的 `contributes.commands` / 激活事件 / `package.nls.json` | #8、#1 | VS Code 扩展清单概念；Coax 的等价物是 `Program.cs` 参数、`MainWindow` 菜单与 `WorkbenchTabs` |
| `webview-ui` 的 `Virtuoso` 虚拟列表与 `chatStore` 分段 | #6、#11 | Coax 用 `SessionRuntime.RowWindow`（60 行窗口）+ `DisplayRows` 组装；虚拟化机制不同 |
| `Ctrl+Shift+Enter` 所需的 webview 键盘事件与 Composer 一次性触发 | #3 | 快捷键本身适用（`F-ORC-10`），但「webview 一次性触发」的实现不适用；Coax 在窗口级 `KeyBindings` 里做 |

另外两项「看似不适用、实际需要决策」的：

- **`store.json` 退役（`F-CMP-5`）**：ChatACP 已删；Coax 的 `MemoryStore` 仍以它为存储。
  这是方向性差异，照搬会改动既有 `host_context` 工具契约与取证文档，需用户确认。
- **pwsh 退出码（`F-TRM-1`）**：Coax 默认 cmd.exe，不存在该症状；若把默认壳改为 pwsh，
  需要补同一个 guard。

---

## 四、实现状态

供主任务逐条回填。`[x]` 表示 Coax 当前已有等价实现（含「部分已有」的已覆盖部分），
`[ ]` 表示缺失或需要改动。方括号后的路径是落点锚点，便于核对。

### leader 与编排（#2、#3）

- `[x]` `F-LDR-1` leader 管道名推导 → `Coax.Acp/Leader/GrokLeaderEndpoint.cs`（`RustPathHash64` / `SipHash13` / `LeaderPipeName`）
- `[x]` `F-LDR-2` leader 发现与 detached 拉起 → `Coax.Acp/Leader/GrokLeaderDiscovery.cs`（`DiscoverEndpointsAsync` / `WsSuffixAddress` / `ParseLeaderList` / `LeaderSpawnArgs` / `SpawnLeaderAsync` / `SpawnAndWaitAsync` / `SpawnAndProbeAsync`）。候选顺序为显式 pipe / socket → 默认 socket → 唯一已绑定管道 → `GROK_WS_URL` 后缀端点（`SuffixedLeaderSocketPath`，`leader-<suffix>.sock`）；`grok leader list` 的可达端点只在「唯一一项且带 socketPath」时追加到末尾，显式配置因此始终优先（ChatACP §5.4 step 4）。`GrokSession.TryAttachLeaderAsync` 逐个试连，全部失败且 `LeaderAutoStart`（默认 true）时以 `agent leader --no-exit-on-disconnect --relay-on-demand` detached 拉起，并每 250ms 重试同一组候选直到 `LeaderStartTimeoutMs`（默认 120s）。重连路径复用同一兜底：候选全灭（含发现不到端点）时只在首次拉起一次，避免每轮退避重复 spawn。
- `[x]` `F-LDR-3` 长度前缀帧 + `AcpClient` 双工接入 → `Coax.Acp/Leader/GrokLeaderTransport.cs`、`Leader/LeaderDuplex.cs`、`Core/Acp/AcpClient.AttachDuplex`
- `[x]` `F-LDR-4` 跨进程会话归属 → `Services/LeaderSessionClaim.cs`（`LeaderSessionClaimStore`、`Watch`、`AtomicFile` 写）；`MainWindowViewModel.ClaimLeaderSession` 走 3 s 等待 + `CompareTakeovers` 仲裁，旧属主由 watch 触发 `DetachLeaderAsync` + `Release`（不再无条件 `ClaimOwner`）
- `[x]` `F-LDR-5` 断线重连与重放 → `AcpClient.DuplexClosed` / `HoldOnDuplexClose`；`GrokSession.ReconnectLeaderAsync`（250ms→5s 退避、60s 预算、`initialize` + `session/load`，禁止回退 `session/new`），每轮先按候选列表逐个接入（`TryConnectCandidateAsync`），全部失败时 `SpawnAndProbeAsync` 按 autoStart 拉起一次并 250ms 轮询；重连期 `_suppressReplayFrames` 丢弃重放帧（不重复渲染、不触发回合自动化）。重连期发送保护：`PromptAsync` 先 await `WaitForReconnectAsync`，重连放弃后抛「leader 重连失败」；`SessionController.SendAsync` 把重连当忙碌进队列、`DrainQueueAsync` 与 `SendHostAsync` 先等重连收敛再发送；`LeaderReconnecting` / `LeaderReconnected` 事件驱动状态与队列补发，`LeaderReconnected` 在 `finally` 清 `_reconnectTask` 之后触发，事件处理读到的 `IsLeaderReconnecting` 已是终态
- `[x]` `F-LDR-6` 交互卡 `toolCallId` 去重 → `GrokSession.RunInteractionAsync` / `DismissInteraction` / `CancelInteractions`；`GrokUpdateKind.InteractionResolved`；`AcpClient.SkipReply` 吞掉第二次 JSON-RPC；`MainWindowViewModel.DismissInteractionCard` 关闭本地卡片
- `[x]` `F-LDR-7` `exit_plan_mode` 接管 → `GrokProtocol.Vendor.ExitPlanMode`、`GrokSession.ExitPlanModeHandler`、`MainWindowViewModel.RequestExitPlanModeAsync`
- `[x]` `F-ORC-1` 主任务 Primary 直发 → `Services/Orchestrator/OrchestratorService.cs`（`RunPrimaryAsync` 通道）
- `[x]` `F-ORC-2` 双通道并行 + design 步 → `OrchestratorService.ExecuteAsync`、`OrchestratorPlanCompiler.BuildDesignStep`
- `[x]` `F-ORC-3` 复核门复用 WorkflowDispatch → `OrchestratorService.WriteReviewMaterial` + `PassRejection`；`RunOrchestratorReviewAsync` 按角色解析 duty（合并 `designer+reviewer` 复用）、只释放自己新建的 worker、同一 reviewer 会话上做一次 JSON-only 重发；`ReviewLoopService` 同样按 duty 解析并在 `finally` 释放租约
- `[x]` `F-WRK-1` 角色可用性 → `WorkerPool.DutyCanServe` / `RoleAvailability` / `ResolveDutyForRole`
- `[x]` `F-TRM-1` 退出码透传 → `GrokTerminalBridge.ExitStatusJson`（cmd.exe 语义）
- `[x]` `F-ORC-4` `workers.orchestrator` 配置块 → 以常量 + 入口参数承载（`OrchestratorMaxSteps`、`OrchestratorPlanOptions`），未新增 `SharedConfig` 子树
- `[x]` `F-ORC-5` 规划 LLM 与容错 JSON 解析 → `OrchestratorPlanner.CompleteAsync`（独立 `/chat/completions`，`orchestrator.planner.*` 优先、回退 `wci.llm.*`）+ `ExtractPlanJson`；未配置时回退 Primary 规划回合
- `[x]` `F-ORC-6` 有界重试与修复闭环 → `CompleteAsync` 传输失败 300ms/900ms 退避重试；`OrchestrateAsync` 单次修正（LLM 走独立请求、回退路径走 Primary）+ 拒收恢复 Composer
- `[x]` `F-ORC-7` 计划契约 + Rhai 编译 → `OrchestratorPlanCompiler`、`WorkflowRunner.RunScriptAsync`（成功 / 校验失败 / 取消都在 `finally` 删槽位）、`WorkflowEngine` `runTimeoutMs`
- `[x]` `F-ORC-8` 编排入口与接管 → `MainWindowViewModel.OrchestrateAsync` / `TakeOverOrchestration`；规划期有 `OrchestratorPlanning` CTS 与 run 代次，Stop / 普通发送可取消规划回合
- `[x]` `F-ORC-9` 助手 Goal（source/anchor/planId） → `OrchestratorService` PASS/FAIL 分支 + `SetOrchestratorGoal`：FAIL 开 Goal 时武装 `ReviewLoopService`，修复回合结束自动再送审，后续 FAIL 由回路注入返工
- `[x]` `F-ORC-10` 里程碑卡 + 快捷键 → `Rows.OrchestratorRow`、`App.axaml` 模板、`Ctrl+Shift+Enter`

> **实现范围**：验收目标 3 的「完成等价实现」以最新提交 `49ea2a0` / `1ee6baf` / `db35ad9`
> 的功能要点（`F-LDR-*` / `F-ORC-*`）为准。更早提交的横向能力（压缩、预算、搜索、音乐等）
> 逐条保留 `[ ]` 并在行内写明未实现原因（验收目标 6），不静默跳过。

### MCP / 终端 / 压缩（#4、#5）

- `[x]` `F-MCP-1` `startupTimeoutMs=90000` → `GrokSession.BuildMcpConfigMeta`（`session/new` / `session/load` 的 `_meta.mcpConfig`）
- `[ ]` `F-MCP-2` 握手失败恢复重注册 → 未实现：已有 `GrokSession.UpdateMcpServersAsync`，缺失败后的健康探测循环；Coax 的内置 MCP 是进程内 loopback，没有 ChatACP 扩展宿主卡顿的前提，探测收益低
- `[ ]` `F-PTY-1` 终端壳按 cwd 池化 → 未实现：`GrokTerminalBridge.Create` 仍是每会话新建；池化会改终端生命周期与 tombstone 语义，需单独立项
- `[ ]` `F-MEM-1` 压缩摘要提示词中文 → 未实现：依赖 `F-CMP-3/4` 的压缩摘要写入通道，通道未接
- `[ ]` `F-CMP-1` 压缩卡片 → 未实现：`GrokUpdate` 尚未解析 compaction 通知，卡片没有数据源
- `[ ]` `F-CMP-2` 磁盘 checkpoint 读取 → 未实现：checkpoint 文件格式随 grok 版本变化，尚未取证
- `[ ]` `F-CMP-3` `compactions.md` 追加 → 未实现：与 `F-CMP-4/5` 共用压缩记忆通道，需先定存储契约
- `[ ]` `F-CMP-4` 合并 `store.md` → 未实现：需要压缩摘要 + LLM 配置，且会改动 `MemoryStore` 的写入路径
- `[ ]` `F-CMP-5` 退役 `store.json` / 收窄 `host_context` → 未实现：会退役现有存储并收窄工具契约，属破坏性变更，需用户决策

### 预算与渲染（#6、#11、#17、#18）

- `[x]` `F-BUD-1` 图片上限（部分：单图 16 MiB + 张数；缺合计闸门与回填） → `Services/ImageDecoder.cs`
- `[ ]` `F-BUD-2` ACP stdout 单行硬顶 → 未实现：`AcpClient` 用 StreamReader 逐行读，没有单行上限；加顶要定义超长行的拆分或报错语义
- `[ ]` `F-BUD-3` HTTP 体有界 → 未实现：HTTP 读取分散在 MCP 宿主等调用点，统一上限需要先收口读取入口
- `[ ]` `F-BUD-4` snapshot 字符 LRU → 未实现：`FsSnapshotStore` 有条目上限，没有按字符淘汰的 LRU
- `[x]` `F-BUD-5` 行/工具正文上限（部分：无折叠条目） → `SessionRuntime.MaxRowChars`
- `[ ]` `F-BUD-6` terminal tombstone → 未实现：与 `F-TRM-2` 同一条终端生命周期改造，需一起做
- `[x]` `F-BUD-7` 流式正文上限（部分：无分片与保尾标记） → `SessionRuntime.TurnAssistant`
- `[x]` `F-BUD-8` 工具明细截断（部分） → `MainWindowViewModel.CapToolBody`
- `[ ]` `F-BUD-9` O(1) 计数日志 → 未实现：`[acp]` 仍是逐行字符串拼接，没有聚合计数器
- `[x]` `F-JSON-1` JSON 树渲染（部分：缺回合末判定） → `Controls/JsonTree.cs`
- `[x]` `F-TOOL-2` 工具整段折叠（部分：无编辑/其它族） → `ToolBatchRow.FamilyOf` / `Label`
- `[x]` `F-TOOL-3` 回放期不覆盖标题 → `UpsertTool` 的 `isUpdate && !TargetReplaying` 守卫
- `[x]` `F-UI-1` 行距（Coax 本地样式，无需照搬） → `Themes/MainWindowStyles.axaml`
- `[x]` `F-TH-1` patch 不切段 → `MainWindowViewModel` 的 `isPatch` 分支
- `[x]` `F-TH-2` 思考块合并 → `MainWindowViewModel` 的 `_thoughtRow` 逻辑
- `[x]` `F-UI-2` 已写文件徽标（部分：缺过滤与行操作） → `MainWindow.axaml` `writesBadge`

### view_image / 送审 / 问答（#7、#9、#14、#15、#16、#19、#20）

- `[x]` `F-VI-1` 默认返回像素（部分：命名为 `data`） → `Services/ViewImageService.RunAsync`
- `[ ]` `F-VI-2` PDF 默认 ocr → 未实现：`ViewImageService` 没有 PDF 渲染与 OCR 依赖链
- `[x]` `F-VI-3` 图片读取（实现为 data URL，缺引导文案） → `Coax.Acp/GrokFsBridge.Read`
- `[x]` `F-GOAL-1` Goal/Plan 浮层开关与灰色取消 → `MainWindowViewModel.ToggleGoalEntry`
- `[ ]` `F-RL-1` 用户消息 Goal 三态 → 未实现：Goal 取最后一条用户文本，`UserRow` 没有三态渲染
- `[ ]` `F-RL-2` epoch 代际 → 未实现：复核回路只按 `TurnSeq` 去重，没有 epoch 状态机
- `[ ]` `F-RL-3` 终态自动重试 → 未实现：当前按 armed 窗口超时停止，没有终态触发的自动重试
- `[ ]` `F-RL-4` 用户原话侧文档 → 未实现：复核材料由编排侧写，没有独立的用户原话文档
- `[ ]` `F-RL-5` hostPromptLedger → 未实现：没有跨回合的宿主提示持久账本
- `[ ]` `F-VI-4` PDF OCR → 未实现：同 `F-VI-2`，缺 PDF/OCR 管线
- `[x]` `F-VI-5` 图片工具行（部分：缩略图已有，点击未接） → `App.axaml` `toolImage`
- `[x]` `F-TOOL-1` 工具名解析（部分：无 serde 信封） → `Coax.Acp/GrokUpdate.cs`
- `[ ]` `F-WAKE-1` 自动唤醒回合 → 未实现：没有 leader auto-wake 通道，`SessionController` 无唤醒入口
- `[ ]` `F-TRM-2` 已释放 terminal 收敛 → 未实现：已释放终端再次请求直接报错，没有收敛答复
- `[ ]` `F-ASK-1` 原生 `ask_user_question` → 未实现：目前只有 `GrokProtocol.Vendor.AskUserQuestion` 常量，缺分发与卡片
- `[x]` `F-BIL-1` billing 零值（部分：只读 usedPercent） → `GrokModels.GrokBillingSnapshot`
- `[x]` `F-RL-6` 送审提示词与机械门（部分） → `ReviewLoopService.BuildReviewerPrompt` / `PassRejection`
- `[x]` `F-RL-7` 锚点挤出（Coax 无镜像窗口，语义不同）
- `[x]` `F-ASK-2` 追问分页与选中态 → `ElicitationCardRow`
- `[ ]` `F-VI-6` llm 回退 raw → 不适用：Coax 的 `view_image` 没有 llm 模式
- `[x]` `F-ASK-3` 平铺选项 + Custom 行 → `ElicitationFieldViewModel`
- `[x]` `F-ASK-4` 选项描述透传 → `ElicitationOptionViewModel.Description`
- `[ ]` `F-RL-8` Chat Cancel 不送审 → 未实现：取消路径没有显式的「取消不触发捕获」分支
- `[ ]` `F-RL-9` Worker Cancel 不重试不退出 → 未实现：worker 取消同样没有独立的重试/退出分支
- `[ ]` `F-RL-10` armed 超时顺延 → 未实现：armed 窗口固定，未接顺延
- `[x]` `F-RL-11` reviewer prompt 精简（部分：无首轮/重试分支）

### 搜索 / 会话 / 恢复 / 音乐（#8、#10、#12、#13）

- `[ ]` `F-SRCH-1` `search` 工具 → 未实现：没有 DeepSeek 搜索桥与工具入口
- `[ ]` `F-SRCH-2` `search` 配置块与密钥边界 → 未实现：`SharedConfig` 没有 `search` 子树
- `[ ]` `F-SRCH-3` 分派一致 → 未实现：Coax 单路即可满足，但没有实现
- `[ ]` `F-SRCH-4` 配置面板类别 → 未实现：依赖 `F-SRCH-2` 的配置模型
- `[ ]` `F-DIFF-1` flick 内联 diff → 未实现：工具行只有文本段，没有内联 diff 渲染
- `[ ]` `F-EDT-1` 只读变更条目 → 未实现：`ChangeTracker` 只记录 agent 写入，外部修改不产生只读条目
- `[ ]` `F-CFG-1` 配置项回传模型目录/重绑 → 未实现：`SetConfigOptionAsync` 的调用方没有回传模型目录
- `[ ]` `F-SESS-1` `session/list` query → 未实现：只有协议常量，历史列表仍走磁盘扫描
- `[x]` `F-SESS-2` 删除后刷新 → `MainWindowViewModel.ConfirmDeleteSession`
- `[x]` `F-CFG-2` picker 顺序（Coax 按宽度折叠，结构不同）
- `[ ]` `F-REC-1` 会话自动恢复 → 未实现：没有恢复计划导出与重启后自动续跑
- `[ ]` `F-REC-2` 恢复轮让位与注入行 → 未实现：依赖 `F-REC-1`
- `[ ]` `F-BRW-1` browser `/status` 诊断 → 不适用：Coax 没有 browser 扩展宿主；接 WebBridge 属新功能
- `[ ]` `F-BRW-2` 版本不匹配自动升级 → 不适用：同上
- `[ ]` `F-MCP-3` 状态栏 MCP 段 → 未实现：状态栏没有 MCP 连接段落
- `[ ]` `F-MUS-1` 音乐模块 → 未实现：音乐子系统整体不在本次范围
- `[ ]` `F-MUS-2` 中央 mpv daemon → 未实现：同上，且需要独立进程工程
- `[ ]` `F-MUS-3` 音乐面板与命令 → 未实现：同上
- `[ ]` `F-LOG-1` 面板日志文件镜像 → 未实现：面板日志只在内存
- `[x]` `F-LOG-2` 移除 memoryLog（Coax 从未实现）

---

## 附：核对方式

```powershell
# 提交清单与改动面
cd D:\SDK\ChatACP
git log -20 --date=iso --pretty=format:'%H|%ad|%s'
git show --shortstat --format='' <hash>

# 单笔的功能逻辑（读新增文件与关键 diff）
git show <hash>:src/acp-module/orchestrator/orchestratorService.ts
git show <hash> -- <path>

# Coax 落点核对
cd D:\SDK\COAX
rg -n "SelectConfigOption|SetConfigOptionAsync|BuildMcpServers|unknown terminal|auto_compact_completed" desktop server
```

判据：本文每条「功能要点」都能在 ChatACP 的 diff 里找到对应代码；每条 Coax 结论都能在
`desktop/` 或 `server/` 里找到（或明确标注「未验证」）。行号未引用，定位一律靠路径 + 符号名。

---

## 附：round-2 修订（2026-12-01）

- ChatACP HEAD 已从 `49ea2a0` 前进到 `02541bb`（新增 `9ce8aab`、`02541bb` 两条编排提交），
  详细清单与结论见 `docs/design/2026-11-24-chatacp-latest-commits-parity-round2.md`。
- `F-ORC-10` 的 `Rows.OrchestratorRow` 落点已作废：编排状态改为工作区级
  `OrchestratorPanelViewModel`，经 Goal/Plan 浮层呈现，不再进会话流。
- `F-ORC-8` 的 `TakeOverOrchestration` 已更名为 `HandleOrchestrationSend`：
  规划期普通发送仍是接管，运行/复核期改为「细调并入主任务」（对齐 `02541bb`）。
- `F-ORC-9` 的 `SetGoal` 改为返回 bool，FAIL 分支把「Goal 是否真武装」写进 detail。
- `F-LDR-4` / `F-LDR-5` 的主路径结论保留，跨工作区 claim key 与回放抑制边界已补（round-2 的
  `D-03` / `D-04`）。
- `F-ORC-3` 的复核材料已补会话上下文摘录，复核被取消单独成态（round-2 的 `D-17`）。
- `F-BUD-*` / `F-MEM-*` / `F-TOOL-*` 的逐项状态沿用本文；round-2 对缺失子项给出了
  「不合并」的理由，见 round-2 文档 §3.2。

