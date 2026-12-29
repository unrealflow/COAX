# COAX Super agent：一个全局会话（2026-12-15）

> 状态：已完成（2026-12-16 归档）。B0–B6 已落地，designer+reviewer 终审 PASS（2026-12-15）；`web_search` 已实现；P1 命令面全部登记（`done/2026-12-15-coax-superagent-command-surface.md`），对标补齐见 `done/2026-12-16-superagent-grok-build-parity.md`；P2 授权域记入 `BACKLOG.md` §2.12。
> 2026-12-15 增补：网络搜索复用现有 `WebSearch` / `chatacp-tools/search`，Superagent 直接工具 `web_search` 待实现（§4.2 / §4.4）。
> 2026-12-15 首批增补：查询 + 创建 TODO / Automation —— `list_todos`、`list_automations`、`create_todo`、
> `create_automation` 已实现；`web_search` 待实现；Automation 列表与新建提前到 P0。
> 2026-12-15 确认并实现：`create_session(workspace, task, todoId?)` 已支持绑定 TODO 执行者（Claim / 首回合自动回收，§3.3.1）。
> 基线：远程 `origin/main` = `db90d15`。本地在该基线上有 **17** 个提交（HEAD `93954d3`）：
> TODO 自动驾驶（已完成）、Super agent 模型层（已落地）、本设计与命令面文档的多次扩写。
> 旧的多 Ticket / Router / Worker 方案归档为 `deprecated/2026-12-14-coax-superagent-implementation.md`，
> 其中**模型层与 TODO 自动驾驶保留**，作为本方案的数据源与能力底座。
> 允许破坏性改动，不保留旧版兼容。

## 0. 一句话

Super agent 是聊天区里的一个**全局会话**：入口在工作区列表上方，点击后 Chat 切到它。
它可以像你一样操作 Coax：建会话、加工作区、打开面板、在终端跑命令、建 Automation、改设置；同时监视 TODO，
在你离开且某条 TODO 进入「需你处理」时提醒你。写 / 破坏性操作需要一次「本轮授权」。

## 1. 产品决策（2026-12-15 用户逐项确认）

| 维度 | 决定 |
|---|---|
| 入口 | 工作区列表上方、与工作区同级并列的全局入口；点击把 Chat 切到 Super agent 会话 |
| 形态 | 就是一个会话，复用现有 Chat 视图与输入栏；不做独立页、浮层或抽屉 |
| 自动拉起 | 设置里提供开关，**默认开**。开：COAX 启动即创建/恢复 Super 会话并开始监视 TODO；关：首次点击入口才拉起 |
| TODO 职责 | 监视 TODO，**只在「需你处理」时**主动提示；不自动派发 |
| 提示渠道 | Super 会话内追加提示 + 注意力中心各一条；入口显示未读标记 |
| 派发后 | 自动切换 Chat 到新会话；Super 会话保留，可随时切回 |
| 确认 | 直接创建，不弹确认 |
| 首条消息 | 创建后立即发送，等价用户手动新建后马上输入并回车 |
| 新会话标题 | 默认用首条 prompt 截断；现有自动标题到达后替换；一直没到达则保持截断 |
| 新会话模型 | 沿用该工作区默认（与用户点击新建完全一致） |
| 可读会话信息 | 工作区清单 + 各工作区最近会话的**标题与更新时间**；不读正文 |
| Super 自身模型 | 在 Super 会话的模型菜单里按会话切换（per chat），选择持久化 |
| 历史 | 本地持久化，进程重启恢复 |
| 批量 | 一轮最多创建 **1 个**会话 |
| 结果回报 | 派发会话的每个助手回合结束后进入 **5 分钟观察窗**；窗内用户未操作 Coax 才回报，操作了则取消 |
| 回报内容 | 结束状态 + 最后一条助手消息 + 完整最后一回合的 Markdown 文档链接 |
| 回报文档 | 存到该工作区 `.wci/superagent/reports/`；点击在右侧栏切换到文件面板并打开该文档 |
| 回报状态图标 | 显示在被派发的会话行上：等待回报 / 已取消回报 / 已回报 |
| 自动继续 | 收到回报后自动让 Super agent 跑，最多 3 轮；不切换当前界面，只亮 Super 入口标记 |
| 直接工具边界 | **只读**文件工具（`read_file` / `list_dir` / `grep`，限定在工作区内，允许读密钥类文件）+ 网络搜索（`web_search`，公网只读）；写入、终端与全部 UI 操作通过统一命令注册表执行 |
| 操作面 | 覆盖用户在 Coax 内的全部操作；**分阶段落地**：首批仅实现 Super agent 基础闭环（工作区/会话/TODO/聊天），其余命令见 `done/2026-12-15-coax-superagent-command-surface.md`。不含退出应用与系统休眠 |
| 权限模型 | 会话、Automation、工作流、TODO、聊天：**全部免费**；终端执行、文件写入、工作区增删改、SCM 写、设置修改：首次触发弹一次「本轮操作授权」；只读与视图导航免费；Super 进入空闲或用户发新消息即失效 |
| 自动轮次权限 | 用户离开后的自动继续轮**不能**执行需授权的操作；停下并在 Super 会话提示用户回来批准 |

## 2. 基线与现状（已核实）

| 项 | 状态 | 去留 |
|---|---|---|
| `origin/main` `db90d15` | 基线，无 Super agent 相关代码 | 基线 |
| TODO 自动驾驶（`124d9b5`…`c6d6386`） | 已实现，三轮 acrew 复核最终 PASS | **底座**：Super 的 TODO 监视直接读它的队列与 NeedsYou 口径；本方案不再改其调度语义 |
| `SuperagentModelCatalog` + `AnthropicMessagesChatClient` + `SuperagentClientFactory`（`854bf39`、`ee2d47b`） | 已实现；`ee2d47b` 提交说明称 build 0/0、365 单测、publish-aot 0 IL 警告（本轮未复跑） | **底座**：Super 自身模型来源 |
| 模型层 2 个 P1 | **已修（B0）**：thinking 与 sampling 互斥；`budget_tokens` 与 `max_tokens` 校验 + 单测 | 已闭环 |
| 多 Ticket / Router / Worker / Watchdog 编排 | 不实施 | 归档；不占本方案范围 |
| Super 会话运行时 / 入口与 Chat 表面 / TODO 监视 / 派发工具 / 结果回报 / 命令注册表与权限 / 持久化 | 已落地（B1–B6） | 本方案主体；P1/P2 命令面另批 |
| 终端、文件写、SCM 写、工作区增删改、设置修改、视图导航命令 | 未实现 | P2，见命令面文档 |

## 3. 交互细节

### 3.1 宿主架构：Super 会话如何复用现有 Chat（禁止第二套渲染）

**结论：Super 会话是一个 `SessionRuntime`，Chat 表面由窗口级槽位决定。**

1. **复用 `SessionRuntime`。** 行集合、渲染窗口、折叠预算、未读、滚动恢复、草稿、排队、状态字段全部沿用。
   `SessionRuntime.Session` 改为可空（`GrokSession?`），`Controller` 改为可空，新增 `bool IsSuperagent`。
   现有 `RequestAgentCompaction` 已对 `Session is null` 判空，可空化有先例。
2. **窗口级「Chat 表面」槽位。** 新增 `_superRuntime` 与 `_superSurfaceActive`，只读属性
   `ChatSurface => _superSurfaceActive ? _superRuntime : _state.ActiveSession`。
   `_activeSession`（= `_state.ActiveSession`）语义不变，避免 `SaveWorkspaceState` / `RefreshSessionTabs` /
   复核回路 / Goal 把 Super 当成工作区会话。
3. **路由清单（逐条改到 `ChatSurface`）**：窗口 `Rows` / `DisplayRows`；`ISessionStreamHost.ActiveSession`；
   `IComposerHost.ActiveSession` / `Session`；`SendAsync` 的 `origin` 与 `SendTextAsync` 的默认 target；
   停止命令 `CancelAsync`；`ActivateSession` 的写入目标；`RestoreSessionSurface`；`SessionViewChanged`；
   页头状态 `ApplyRuntimeStatus`；`NotifyEarlierChanged`。
4. **注册。** 窗口级 `RegisterSuperRuntime(runtime)`：只订阅 `Rows.CollectionChanged → OnRowsChanged`。
   不进任何 `WorkspaceState.Sessions`、不走 `Hook(runtime)`、不占 `ProcessLease`、不进 `EnforceSessionCapAsync`。
5. **切换。** 点入口 → `_superSurfaceActive = true`；点任何工作区会话或切工作区 → `_superSurfaceActive = false`，
   再走原 `ActivateSession` / `AttachWorkspace`。切走时把草稿 / `AtBottom` / 状态写回 Super 运行时（与
   `ActivateSession` 切走分支同口径），切回恢复。切走再切回保留滚动位置与输入草稿。
6. **面板不动。** 文件树、源代码管理、终端、TODO 页、右栏页签仍绑 `_state`；Super 表面只换中栏会话流与输入栏。
7. **输入栏路由。**
   - 模型菜单来源按表面切换：ACP 表面 `ReplaceModels(session.Models, runtime)`；Super 表面用
     `SuperagentModelCatalog.Load()` 填同一 `Models` 集合（显示名），切换写 `superagent.model`，下一轮生效。
   - `ApplyModelAsync` / `ResolveModelSelection` / `CurrentModelInfo` / `SyncModelMeta` 各加 Super 分支。
   - 忙碌时 **不排队**：`CanSend` 在 Super 表面且回合进行中时为 false，保留停止按钮（取消 Super 的 CTS）。
     ACP 会话的排队语义不变。
8. **入口落点有两处**：折叠 rail 的工作区列表上方与展开树的工作区列表上方，各加一行，绑窗口级
   `ActivateSuperAgentCommand` 与未读数。
9. **内存口径。** Super 运行时没有 `ProcessLease`（`ReportMemoryUsage` 会返回 `long.MaxValue`），
   必须给它独立的字节上限（沿用 `SessionMemoryBudget` 常量），否则行预算不生效、进程内存口径失控。

### 3.2 启动与恢复

- `superagent.enabled`（默认 true）：启动即创建（或从磁盘恢复）Super 会话并启动 TODO 监视。
- 为 false：仅首次点击入口才创建/恢复；监视同时启动（监视本身零模型调用）。
- 模型未配置或 key 缺失（`SuperagentModel.HasCredentials == false`）：会话仍可打开，输入栏禁用并给设置提示。
- 配置段读写沿用 `TodoPolicy` 范式（`SharedConfig.Agents` + 段名常量 + `Save`），只动 `superagent` 段。

### 3.3 派发

1. Super agent 调 `list_workspaces` / `list_recent_sessions` 识别目标（口述不清时先反问）。
2. 调 `create_session(workspace, task)`：走与用户点击工作区新建**完全相同**的路径
   （`SessionController.CreateAsync(host, workspace, loadSessionId: null, title: <task 截断>, …)`）。
   传输上 `task` 是**真实用户回合**（`Controller.SendAsync(task)`，落用户气泡、占用户回合号），不是 `SendHostAsync`；
   内容上 `task` 必须由 Super agent 整理成可执行任务说明（目标 / 范围 / 验收 / 约束），可以引用用户原文，
   但**不得逐字转发**——与最近一条用户消息按空白归一化后完全相同则返回 `TASK_COPY_REJECTED`。
   目标工作区不是当前工作区时，先切到该工作区再发（`CreateAsync` 的 `autoRunPrompt` 只在 `host.IsActive(runtime)` 时生效）。
3. Chat 自动切到新会话；Super 会话里留一条「已创建：<工作区> · <标题>」，可点回 Super。
4. 标题先显示首条 prompt 截断；现有自动标题（`SessionInfoUpdate.title`）到达后替换。

### 3.3.1 绑定 TODO 的派发（`todoId`）

`create_session(workspace, task, todoId?)`。传 `todoId` 时进入“派发会话即执行者”模式：

1. **认领**：读取条目，只接受 `Pending` / `Paused`；`TodoStore.Claim` 置 `Running` 并写 `todo.claimed`。
   已是 `Running` 返回 `TODO_ALREADY_RUNNING`；其它状态返回 `TODO_NOT_CLAIMABLE`；id 不存在返回 `TODO_UNKNOWN_ID`；
   条目不属于该工作区返回 `WORKSPACE_MISMATCH`。
2. **绑定**：`SessionRuntime` 记 `BoundTodoId`；认领成功后 `BeginTurn` 计一次 attempt。返回
   `{sessionId, todoId, claimed:true}`。
3. **互斥**：认领后条目是 `Running`，自动驾驶的 `NextRunnable`（只取 Pending/Paused）不会再认领；
   认领失败时不接管自动驾驶的会话，直接报错。
4. **回收**：订阅该会话的回合结束——
   - 条目已 `Done / Blocked / Failed / Cancelled`：正常结束，计入完成统计；
   - 仍是 `Running`：按 attempt 上限转 `Blocked`（超 `MaxTurnsPerTodo`）或 `Paused`（未提交完成，可继续），
     写 `todo.bound-session-ended`；避免永久占住 Running。
5. **边界**：显式派发不跑自动驾驶的脏工作区闸门与 shift 限额；执行会话仍通过 `chatacp-todo` MCP 调
   `todo_complete`，宿主照常执行检查项 / 复核证据。`todo_complete` 当前只校验“有 Running 条目且 id 匹配”，
   不校验调用会话；绑定是产品语义，不是安全边界。
6. 每轮最多 1 个 `create_session` 的限额不变；绑定与不绑定共用同一计数器。

### 3.4 TODO 提示

- 监视口径 **= TODO 页「需你处理」分区**：`Status is Blocked or Failed`（`TodoPageViewModel.Refresh` 现状）。
  `Paused` 不属于「需你处理」（它落在待做分区，文案「已暂停 · 下次接管时继续」）。
  Blocked 的成因（回合上限 / 连续 5 次起不来会话 / 证据连续失败到上限 / agent 自报 `todo_block` / 调度器 Stop）
  只用于提示文案，不参与判定。
- **实施前置**：把该判定抽成公共谓词（如 `TodoNeedsYou.IsNeedsYou(TodoStatus)`），TODO 页与 Super 监视共用，
  禁止两处各写一份。
- 进入「需你处理」时：Super 会话追加一条系统提示（工作区、条目、为什么需要人、可点跳转）；
  注意力中心写一条；入口亮未读标记。
- 注意力条目：与自动驾驶已写的条目**同键覆盖**（`Workspace = <该工作区 cwd>`，`Source = "todo:<id>"`），
  避免同一 TODO 出现两条；侧栏只显示当前工作区的条目，Super 入口未读标记负责跨工作区可见性。
- 去重键 `(workspace, todoId, status, updatedAt)`：同一状态只提示一次，状态变化后可再次提示；
  提示记录写进 Super 状态文件，重启后不重复提示。
- 不自动建会话、不自动执行 TODO。进程重启后 `LoadAndMigrate` 把 Running 转 Paused，这些条目不进「需你处理」。

### 3.5 模型与历史

- Super 自身模型在输入栏模型菜单切换；来源是 `SuperagentModelCatalog`（Grok/dsh 自定义模型目录，Anthropic Messages），
  选择写回 `agents.json` 的 `superagent.model`（存 `Key` = `<identityBaseUrl>|<modelId>`），下一轮生效。
- Super 会话历史存 `%LOCALAPPDATA%\Coax\superagent\`（`AtomicFile` 原子写，启动恢复）；与工作区 `.wci`、`~/.grok` 档案分开。
- 历史裁剪：按 `SessionMemoryBudget` 口径（400 行 / 1.2M 字符 / 单行 40,000 字符 / 工具内联段 64,000 字符），
  不另立一套数字。

### 3.6 派发会话的结果回报

**时机：**

- 只跟踪由 Super agent `create_session` 创建的会话。该会话**每个助手回合结束**（正常 / 失败 / 取消）都开启一个独立的
  5 分钟观察窗；多轮追问各自计时。
- 回合结束信号：用户回合取 `OnTurnCompleted` / `OnTurnFailed` + `OnTurnEnded`；宿主回合取 `SendHostAsync` 返回值
  （`Ok` / `Cancelled` / 错误）+ `OnTurnEnded`。跟踪器在两处分别取结局，或新增一个带结局的统一回调。
- 观察窗内用户在 **Coax 窗口内任意操作**（点击、滚轮、输入、快捷键）即取消本回合的回报。
  信号源：窗口级 `PointerPressed` / `KeyDown` / **新增 `PointerWheelChanged`** 钩子写入的**应用内专用时间戳**
  （不得用 `UserActivityProbe.Idle`，它会混入 OS 级输入）。
- 5 分钟内无操作：生成回报。进程中途退出时丢弃未完成的观察窗，重启后不补报。
- 观察窗时长可注入（测试用短窗口），默认 5 分钟。

**状态图标（显示在被派发会话行上）：** `SessionTabRow` 新增回报状态与悬停文案（页签行与侧栏 agent 行共用同一行对象）。

| 状态 | 图标 | 说明 |
|---|---|---|
| 等待回报 | 计时器/沙漏，悬停显示剩余时间 | 观察窗进行中 |
| 已取消回报 | 静音/取消图标，悬停说明「你在 5 分钟内操作了 Coax」 | 本回合不回报 |
| 已回报 | 对勾/信封 | 已写入 Super 会话 |

**回报内容：**

- 一条短系统消息进入 Super 会话：`<工作区> · <会话标题>`、结束状态（完成 / 失败 / 取消）、最后一条助手消息（截断 ≤1 KB）。
- 同一消息附「查看完整最后一回合」链接与本地文档路径。
- 完整最后一回合写成 Markdown：`<workspace>/.wci/superagent/reports/<sessionId>-<turnSeq>.md`。
  渲染复用 `TranscriptMarkdown.Append`，行切片取**最后一个 `UserRow` 到末尾**；回合标识由
  `DispatchedSessionTracker` 按 (workspace, localId) 单调编号（每个会话各自从 1 起，不复用
  `SessionRuntime.TurnSeq`）。每个会话只保留最近 `MaxTurnsPerSession = 8` 轮，更早的记录与计时器一并回收。
- 点击链接：先确保目标工作区是当前工作区（不是则切过去），再走文件面板打开链
  （`FileViewer.Open(path)` + `ShowFilesPane()`）；工作区已被移除时退回系统默认应用。

**自动继续：**

- 回报写入后自动唤醒 Super agent，最多连续 **3 轮**（每轮仍受「最多创建 1 个会话」约束）；计数在用户亲自发消息后清零。
  口径：按下发送即清零（模型未配置 / 装配失败也清零）；没有真正开回合的自动轮（忙碌早退 / 模型不可用）回退该轮额度。
  该链是 Super 自己的计数，不复用会话级 `runtime.AutoContinues` / `autoContinue.maxConsecutive`。
- 自动继续不抢焦点：界面保持用户当前所在会话，只点亮 Super 入口未读标记。
- 自动继续产生的 Super 消息默认折叠为一条「自动处理」摘要。

**已知限制（流式）：** Super 自身回复暂不逐字流式。`AnthropicMessagesChatClient.GetStreamingResponseAsync`
仍把非流式 Messages 结果折成单个 `ChatResponseUpdate`（SSE 未接），回合内没有增量文本；
工具行仍按 MAF 每轮迭代的 update 追加。本批不接 SSE。

### 3.7 操作能力面与权限

所有用户可执行的 Coax 操作收进 `CoaxCommandRegistry` 显式条目（禁止反射），每条含
`name / 说明 / 参数 schema / domain / requiresApproval / destructive`。Super agent 通过两个元工具访问：

- `coax_capabilities(domain?)`：列出命令与参数摘要，只读、免费。
- `coax_do(name, params)`：调用一条命令，返回结构化 JSON `{ok, data?, error?, permission?}`。

命令分组（与现有 ViewModel 命令一一对应，落地时逐条登记）：

| 域 | 代表性命令 | 授权 | 批次 |
|---|---|---|---|
| 工作区 | 列出 / 切换 / 添加 / 移除 / 重命名、信任当前工作区 | 列出、切换免费；其余需授权 | 列出 P0；其余 P2 |
| 会话 | 列出 / 切换 / 新建 / 发送 / 停止 / 关闭 / 重命名 / 固定 / 删除 / 恢复历史 | **全部免费** | 新建 / 发送 / 停止 / 列出 P0；其余 P1 |
| 视图与面板 | 切换侧栏、打开右侧栏各页、打开设置 / 命令面板 / 历史 | 免费 | P2 |
| 终端 | 列出标签、读取输出、新建 / 关闭标签、输入命令执行 | 读取免费；执行需授权 | P2 |
| 文件 | 读、列目录、搜索、打开文件、新建 / 重命名 / 删除（回收站）、保存编辑 | 读免费；写需授权 | 读走 §4 的直接工具（P0）；注册表命令 P2 |
| 源代码管理 | 变更列表、打开 diff、保留 / 撤销、提交 | 读免费；写需授权 | P2 |
| Automation | 列表 / 新建 / 编辑 / 删除 / 启停 / 立即运行 / 校验 | **全部免费** | 列表 + 新建 P0；其余 P1 |
| 工作流 | 列表 / 运行 / 等待 / 停止 / 新建 / 导入 / 导出 / 重命名 / 删除 | **全部免费** | P1 |
| TODO | 列表 / 新增 / 编辑 / 删除 / 暂停 / 恢复 / 重试 / 取消 / 打开页面 | **全部免费** | 只读列表 + 新增 P0；其余 P1 |
| 网络搜索 | 公网检索（与 `chatacp-tools/search` 同一 `WebSearch` 实现） | 免费 | P0 |
| 设置 | 主题、字体、动效、审批模式、AutoContinue、终端快照、Shell 集成、Agent 配置、壁纸 | 读取免费；修改需授权 | P2 |
| 聊天 | 发送、停止、编辑 / 重放 / 复制消息、保留 / 撤销变更、diff 操作 | **全部免费** | 发送 / 停止 P0；其余 P1 |

授权流程：

> 2026-12-29 落地更正：权限卡已启用，语义收窄为**逐条命令审批**（见
> `../2026-12-29-superagent-permission-card.md`）。原「允许本轮 / 本轮授权」的 round-scope
> 设计仍是 BACKLOG P2 项；当前每张卡只决定本次调用。

1. 活动回合内首次调用 `requiresApproval` 命令时，Super 会话插入权限卡：
   「允许 Super 在本轮操作 Coax？范围：终端命令 / 文件写入 / 工作区管理 / 设置 / SCM 写」，
   按钮：允许本轮 / 拒绝。破坏性命令在卡内单独列明。
   现状：卡片标题是命令名，描述给出授权原因与参数脱敏摘要，按钮为 Approve / Reject，
   destructive 命令带单独徽章；批准只对本次调用生效。
2. 允许后，本活动回合及其连续工具调用不再询问；Super 头部状态条显示「操作权限：已授权（本轮）」，可手动撤销。
   现状：未实现 round-scope，「批准后本轮不再询问」仍需后续批次。
3. 失效：Super 进入空闲（回合结束且无自动继续）、用户发送新消息、应用退出、手动撤销。
   现状：未决卡片在回合结束（完成 / 停止 / 异常）时收口为不可点，命令按 `PERMISSION_CANCELLED` 结算。
4. 自动继续轮遇到需授权命令：不弹卡，返回 `PERMISSION_REQUIRED_AUTO`，Super 写提示等你回来批准；不执行。
5. 拒绝或失效的命令返回 `PERMISSION_DENIED`（超时 `PERMISSION_TIMEOUT`、回合取消 `PERMISSION_CANCELLED`）；
   模型应改写方案，不得重复同一命令。

审计与安全：

- 每条 `coax_do` 写入 Super 会话工具行 + 日志面板审计行（含耗时与脱敏参数）。
- 全部命令在 UI 线程执行；长操作走现有异步路径，不阻塞渲染。
- 不暴露退出应用、休眠 / 唤醒、进程终止与系统级快捷键。
- `create_session` 与 `create_automation` 允许无授权执行（用户明确指定），其余写操作一律走权限卡。

## 4. 运行时

### 4.1 表面、状态机与数据流

- 单例 `SuperagentSession`：`AnthropicMessagesChatClient` + MAF `ChatClientAgent`（`SuperagentClientFactory.CreateAgent`）；
  不用 `HarnessAgent`（避免 OTel / skills / 内置 todo 副作用）。
- 系统提示：全局身份、工作区清单（label/path/active）、可用工具、硬约束（不读会话正文、每轮最多建 1 个、不伪造消息）。
- **Super 会话状态机**：

```
未创建 ──(enabled / 首次点击)──▶ 空闲
空闲 ──(用户发送 / 自动继续)──▶ 回合中 ──(工具循环)──▶ 回合中
回合中 ──(首次需授权命令)──▶ 等待授权 ──(允许)──▶ 回合中
回合中 ──(回合结束)──▶ 空闲        回合中 ──(停止 / 失败)──▶ 空闲（带错误行）
任意态 ──(模型未配置 / key 缺失)──▶ 禁用输入（会话仍可见）
```

- **派发会话观察窗状态机**：

```
无 ──(回合结束)──▶ 等待回报(5 min) ──(窗内无操作)──▶ 已回报 ──▶ 自动继续链(≤3)
                              └──(窗内应用内输入)──▶ 已取消回报
                              └──(进程退出)──▶ 丢弃
```

- **数据流**：
  输入栏 → `SuperagentSession.RunStreamingAsync`（MAF + 工具）→ 逐迭代 update 写 Super `SessionRuntime.Rows`
  （`UserRow` / `AssistantRow` / `ToolRow` / `SystemRow` / `ErrorRow`）→ `Stream.OnRowsChanged` → `DisplayRows`。
  工具 → `CoaxCommandRegistry` 或直接只读工具 → `FunctionResultContent` 回填。
  `create_session` → 目标 `WorkspaceState` → `SessionController.CreateAsync` → 回合结束钩子 → `DispatchedSessionTracker`。

### 4.2 工具（首批 15 个：14 个已实现 + `web_search` 待实现，均为 P0）

1. `list_workspaces()` → `[{label, path, active, busy, sessionCount}]`（来源：驻留工作区 + `WorkspaceLauncher.List()`）。
2. `list_recent_sessions(workspace, limit=5)` → `[{id, title, updatedAt}]`，只读元数据。
3. `list_todos(workspace, status="needs-you", limit=20)` → `[{id, title, status, updatedAt, blockedReason}]`；
   `status` 支持 `needs-you`（= Blocked|Failed）/ `pending` / `running` / `done` / `all`，只读、不返回正文，最多 50 条。
4. `read_file(workspace, path, maxBytes=262144)` → 文本内容或截断标记；路径按工作区根解析，拒绝越界。
5. `list_dir(workspace, path=".")` → `[{name, type, size, updatedAt}]`，只列一层。
6. `grep(workspace, pattern, glob=null, maxResults=50)` → `[{path, line, text}]`；默认跳过 `.git` / `bin` / `obj` /
   `node_modules` / `.vs` / `artifacts`，可显式要求包含。
7. `web_search(query, count=10, needContent=false, oriQuestion=null, localization=null)` → `{query, count, results[]}`；
   复用现有 `WebSearch.RunAsync`（DeepSeek Search API，配置 `agents.json` 顶层 `search`）；`query` 1–128 字符、
   `count` 1–50、默认 `needContent=false`；未配置 apiKey 时不向模型广告、强制调用返回 `search-config`。
8. `create_session(workspace, task, todoId=null)` → `{sessionId, title, workspace, todoId?}`；`task` 由 Super agent 整理成任务说明，
   作为真实用户回合发送；逐字复制最近用户消息被拒（`TASK_COPY_REJECTED`）。传 `todoId` 时先 Claim 并绑定执行者，见 §3.3.1。
9. `send_message(sessionId, text)` → 对已存在会话追加用户消息并发送。
10. `stop_turn(sessionId)` → 等价 Chat 停止按钮。
11. `coax_capabilities(domain=null)` → 已登记命令摘要，免费。
12. `coax_do(name, params)` → 执行注册表命令；本批只登记 P0 免费命令（会话新建 / 发送 / 停止 / 列出、TODO 查询 / 新建、Automation 查询 / 新建）。
13. `create_todo(workspace, title, body=null, acceptance=null, checksJson=null, order=null)` → `{id, title, status, order}`；
    复用 `TodoStore.AddTodo`（`Origin=Agent`）；标题与正文至少一项；`checksJson` 先解析为 `TodoCheck[]`；
    正文截断、待做上限、checks 校验沿用 `TodoPolicy`。
14. `create_automation(workspace, name, prompt, scheduleKind, cron=null, enabled=true)` → `{id, name, cron, trigger, workspace, enabled, nextRun}`；
    复用 `AutomationService.UpsertJob`；`scheduleKind` = `cron` / `turn`，cron 由 `CronExpression` 校验。
15. `list_automations(workspace=null, enabled=null, limit=100)` → `[{id, name, cron, trigger, workspace, enabled, lastRun, nextRun}]`；
    只读 `AutomationService.AllJobs`；不返回 task / script / prompt 正文，默认最多 100 条。

- 路径安全：每次调用把 `workspace` 解析到已知工作区根，`Path.GetFullPath` 后必须仍在根内；符号链接按真实路径再校验。
- 用户明确允许读取密钥类文件（`.env`、`*.pem`、`*.key` 等），不做屏蔽；代价是这些内容可能进入模型上下文与本地 Super 历史。
- 失败一律以内联助手消息呈现：模型未配置、工作区不存在、会话上限、额度满、创建失败；不建半成品会话、不重试。
- **流式限制（已知）**：`GetStreamingResponseAsync` 当前把非流式结果折成单个 update（SSE 未接），
  回合内没有逐字流式，工具行依赖 MAF 每轮迭代的 update；本批不接 SSE。

### 4.3 回报与自动继续的运行时

- `DispatchedSessionTracker`：记录 `(workspace, sessionId, turnSeq, endedAt, status, phase)`；回合结束信号见 §3.6；
  观察窗用后台计时器，不阻塞会话；状态变化立即更新会话行图标。
- `SuperagentReportWriter`：按 §3.6 切片渲染 Markdown，`AtomicFile` 写入 `<workspace>/.wci/superagent/reports/`，
  再向 Super 会话追加回报消息与链接；单文件上限 2 MB，旧文件按 50 份轮转。
- 链接打开：先切到目标工作区，再 `FileViewer.Open(path)` + `ShowFilesPane()`；工作区已移除时退回 `Process.Start`。
- `SuperagentAutoContinue`：回报后按链式计数唤醒，最多 3 轮；用户发言清零；链内每轮沿用正常工具权限与限额，
  并禁止连续自动轮次创建超过 1 个会话。
- 流式限制同 §3.6：`AnthropicMessagesChatClient` 的非流式结果折成单个 `ChatResponseUpdate`，
  Super 回合内的助手正文一次性到达；回报 / 自动继续不依赖流式增量。

### 4.4 网络搜索（MCP 已有；Super 直接工具接入同一实现）

- **MCP 基线（已实现）**：`chatacp-tools` 的 `search` 工具由 `WebSearch` 提供，`McpBridge.ToolDefinitions` 声明，
  `McpToolSurface.ToolsCoreAsync` 分发；primary 下发 `chatacp-tools`，worker 下发 `chatacp-tools`（只读）。
  未装配 `WebSearch` 时 `ToolEnabled("search")=false`，`tools/list` 不广告；审计写 `.wci/host/mcp-audit.jsonl`。
- **协议与配置**：DeepSeek Search API，`agents.json` 顶层 `search` 块
  （`baseUrl / apiKey / count / needContent / localization / timeoutMs`）；`apiKey` 只在宿主进程内读取，
  不写进 agent 配置、不下发进程。`query` 1–128 字符，`count` 1–50，超时下限 1000 ms。
- **Super 直接工具**：`web_search`，复用 `WebSearch.RunAsync`；未配置 apiKey 时不广告，强制调用返回 `search-config`。
  工具行只显示 query / count / 耗时；`needContent=true` 时单条正文按 16 KB 截断，避免塞满上下文。
- **不新增 MCP 端点**：本批把同一能力接到 Superagent 工具面即可；命令面细节见
  `done/2026-12-15-coax-superagent-command-surface.md` §1.1。

### 4.5 查询与创建 TODO / Automation（首批）

- 查询：
  - `list_todos(workspace, status, limit)`：只读元数据，不读正文；`needs-you` 与 TODO 页同口径。
  - `list_automations(workspace?, enabled?, limit?)`：只读 `AutomationService.AllJobs`，按工作区 / 启用态过滤，
    返回 id / name / cron / trigger / workspace / enabled / lastRun / nextRun；不返回 prompt / task / script 正文。
- `create_todo(workspace, title, body, acceptance?, checksJson?, order?)`：
  - 走 `TodoStore.AddTodo(..., TodoOrigin.Agent, ...)`，写 `.wci/todo/queue.json`，落 `todo.created`（actor=`agent`）。
  - `title` 与 `body` 至少一项非空；`checksJson` 是可解析为 `TodoCheck[]` 的 JSON 字符串（command / fileContains），
    服务端按 TODO 页同规则校验。
  - 默认 `Pending`、`order` 追加末尾；正文超过 `TodoPolicy.MaxBodyBytes` 截断；达到 `MaxPendingItems` 返回 `TODO_LIMIT`。
  - 创建后进入现有 TODO 监视与自动驾驶口径；Super 不自动派发。
- `create_automation(workspace, name, prompt, scheduleKind, cron?, enabled?)`：
  - 走 `AutomationService.UpsertJob`；`scheduleKind=cron` 时 `cron` 必填并由 `CronExpression` 校验；`scheduleKind=turn` 不参与 cron 计时。
  - 默认 `enabled=true`、`channels=[]`；`id` 由服务端按名称 slug + 时间戳生成，工作区内唯一。
  - 首批不暴露 `task` / `script` / `precheck` / `channels` / `reuseSession`；这些留给 P1 编辑命令。
  - 自动化会在未来无人值守时执行 prompt；权限免费，但必须写审计行。
- 两者都要求 `workspace` 为已知工作区；失败返回结构化错误，不留下半成品。详细参数与错误码见
  `done/2026-12-15-coax-superagent-command-surface.md` §1.2。

## 5. TODO 监视实现口径

- 数据源：各工作区 `.wci/todo/queue.json`（`TodoStore.Load`）；`LoadError` 非空时跳过该工作区并记一条诊断。
- 监视范围：驻留工作区 + `WorkspaceLauncher.List()` 中的工作区；不要求工作区运行时已建立。
- 触发：工作区已有 `TodoAutopilot` 实例时订阅 `Changed`（调度线程触发，订阅方自行封送 UI）；
  其余工作区与跨实例写入用 30 s 低频轮询兜底。
- 判定：与 TODO 页共用同一谓词（§3.4），不新增第二套判断。
- 只读，不调用 TODO 写接口；提示记录写 Super 状态文件，避免重启后重复提示。

## 6. 与现有代码的复用（禁止第二套实现）

| 能力 | 复用 |
|---|---|
| Chat 渲染 | `SessionRuntime` 行集合 / 渲染窗口 / 折叠 / 未读 / 滚动恢复；`SessionStreamViewModel` 不改语义 |
| 会话显示 / 输入 | 现有 Chat 视图、消息模型、输入栏、模型菜单、停止按钮（按 §3.1 路由） |
| 新建会话 | `SessionController.CreateAsync` + `Controller.SendAsync` + 现有 `AgentPreset` / 模型默认 |
| 自动标题 | 现有 `SessionInfoUpdate.title` 管线 |
| TODO 数据 | `TodoStore` / `TodoAutopilot` / TODO 页 NeedsYou 谓词；只读 + 新建（`Origin=Agent`），编辑 / 删除等留 P1 |
| Automation | `AutomationService.AllJobs`（只读查询）+ `UpsertJob`（cron / turn，默认启用）；首批只查与建，不编辑 |
| 注意力 | 现有 `IAttentionService`（同键覆盖，见 §3.4） |
| 只读文件 | 直接读工作区文件系统（`Path.GetFullPath` + 根校验）；不经过 Grok 工具，也不写盘 |
| 网络搜索 | 现有 `WebSearch.RunAsync`（`Services/WebSearch.cs`）+ 已注入的 `chatacp-tools/search` MCP；Super 直接工具与 MCP 共用实现 |
| 搜索配置 | `agents.json` 顶层 `search`（baseUrl / apiKey / count / needContent / localization / timeoutMs）；apiKey 只在宿主进程内读取 |
| UI 操作 | 现有 ViewModel 命令与方法，经 `CoaxCommandRegistry` 显式登记；不复制业务逻辑 |
| 回报文档 | `TranscriptMarkdown.Append`（`BuildTranscriptMarkdown` 的底层） |
| 持久化 | 现有 `AtomicFile`；配置走 `SharedConfig.Agents` |

Super agent 自身的会话不进 Grok ACP、不写 `~/.grok` 历史；它派发的会话全部走 Grok ACP。

## 7. 非目标

多 Ticket 编排、Worker 池、Watchdog、外部 Source、headless host、批量 >1、自动派发、Super 专属工作区、第二套会话实现、
Anthropic SSE 逐字流式（本批）。

## 8. 实施顺序

- **B0** 模型层 2 个 P1 整改（thinking/sampling 互斥、`budget_tokens` < `max_tokens`），同步改断言旧行为的单测。
- **B1** 宿主表面：窗口级 Chat 表面槽位、入口（rail + 树）、切换与草稿/滚动保留、输入栏与模型菜单路由、停止路由、
  `SessionRuntime` 可空化与 Super 内存上限。
- **B2** `SuperagentSession`：MAF agent、持久化、模型切换与 `superagent` 配置段、错误呈现。
- **B3** P0 工具与 `CoaxCommandRegistry`（§4.2 的 15 个工具 + 审计；`web_search` 复用现有 `WebSearch`，
  与 `chatacp-tools/search` 同一实现；`list_automations` / `create_todo` / `create_automation` 复用
  `AutomationService.AllJobs` / `TodoStore.AddTodo` / `AutomationService.UpsertJob`）。
- **B4** TODO 监视与提示（公共谓词 + 会话提示 + 注意力 + 未读）。
- **B5** 结果回报：观察窗、会话行状态图标、Markdown 文档、跨工作区打开链。
- **B6** 自动继续（最多 3 轮、无授权不执行）+ mock 宿主验收 + acrew designer+reviewer 复核。
- P1 / P2 命令按 `done/2026-12-15-coax-superagent-command-surface.md` 分批补全，不阻塞 B0–B6。

## 9. 验收（P0 范围）

- 单测：模型层（含 B0 新断言）+ Super 会话持久化 / 恢复、模型切换、工具限额、创建路径断言（替身）、TODO 去重、
  观察窗取消（注入短窗口与应用内时间戳）。
- mock 宿主：
  - 启动自动拉起：两处入口可见，Chat 可切到 Super；切到工作区会话再切回，草稿与滚动位置保留。
  - 种一条 `Blocked` TODO：Super 会话出现提示、注意力中心新增（同键覆盖，不出现两条）、入口未读。
  - 种一条 `Paused` TODO：**不**触发提示。
  - 说「在 COAX 新建会话修 X」：Super 先整理任务说明，再以真实用户回合建会话；目标会话首条消息是任务说明，
    不是用户原话逐字；逐字复制返回 `TASK_COPY_REJECTED`；Chat 自动切过去；无第二套会话实现。
  - 说「TODO 现在怎么样」：`list_todos` 返回状态列表，不包含正文；写操作一律拒绝。
  - 说「搜一下最新的 X」：`web_search` 返回结构化 `results`，工具行显示 query / count；未配置 apiKey 时
    不广告该工具，强制调用如实返回 `search-config`；与 `chatacp-tools/search` 使用同一 `WebSearch` 实现。
  - 说「给 <工作区> 新建一个 TODO：…」：`create_todo` 成功，`queue.json` 新增 `origin=agent`、`status=pending` 的条目，
    TODO 页立即可见；标题与正文都为空时被拒；待做达到上限时返回 `TODO_LIMIT`，不落半条。
  - 说「跑一下这个 TODO：…」：`create_session(workspace, task, todoId)` 认领为 `Running` 并绑定执行者；
    执行会话内 `todo_complete` 通过宿主复核后变 `Done`；会话结束仍未提交则按 attempt 上限转 `Paused` 或 `Blocked`；
    同一 TODO 不会被自动驾驶重复认领；`todoId` 非法 / 已 Running / 跨工作区分别返回对应错误码。
  - 说「加一个每天 9 点的自动化：…」：`create_automation` 成功，Automation 页出现启用任务，cron 与工作区正确；
    非法 cron 返回 `AUTOMATION_BAD_CRON`；`{kind:"turn"}` 创建 Primary 回合后任务。
  - 说「现在有哪些自动化任务？」：`list_automations` 返回启用 / 停用任务，按工作区过滤正确；
    只含 id / name / cron / 状态 / 时间，不含 prompt 正文。
  - 说「读一下 AGENTS.md，按规则在 COAX 建会话」：`read_file` 成功、派发成功；`../../` 与绝对路径被拒；密钥类文件可读。
  - 说「给刚才那个会话追问一句」「停掉它」：`send_message` / `stop_turn` 生效。
  - 标题：截断 → 自动标题到达后替换。
  - 结果回报：派发会话完成一个回合，窗口内无操作 → 图标「等待回报」→「已回报」，Super 会话出现状态 + 最后消息 + 链接；
    点击链接切到目标工作区并在文件面板打开 Markdown。
  - 取消回报：回合结束后在 Coax 内点击 / 滚轮 → 图标变「已取消回报」，Super 会话无该回合回报。
  - 自动继续：收到回报后 Super 自动跑一轮并在入口亮标记、不切走当前界面；连续自动轮次上限 3。
- 真机：创建出的会话可继续对话，模型 / 工具面与用户点击新建一致；回报文档内容与最后一回合一致。
- AOT：`publish-aot.ps1 -SkipMockAgent -SkipSpike` 0 条 IL 警告（本批必须复跑，不沿用 `ee2d47b` 的结论）。
- 复核：acrew designer+reviewer PASS。

### 9.1 验收开关（探针）

| 开关 / 入口 | 用途 | 去留 |
|---|---|---|
| `COAX_PROBE_SUPERAGENT=1` | 走 `SuperagentProbeInjection` 的替身模型目录 + 延迟/阻塞 `IChatClient`（不触网）；报告 `90-superagent.probe.txt`，场景 `probe.ps1 shot superagent` | 保留：默认真实宿主验收档 |
| `COAX_PROBE_SUPERAGENT_LIVE=1` | 与上一个开关并用时回落真实 `SuperagentModelCatalog` / `SuperagentClientFactory`（消耗 token），只跑入口 / 进入 / 一次真实回合（要求调用 `list_workspaces`）/ 恢复；场景 `probe.ps1 shot superagent-live`，仅人工触发 | 保留：一次性真实模型快速验证 |
| `COAX_PROBE_SUPERAGENT_OUT` | 探针报告目录（缺省 `--shot` 目录，再缺省 `%TEMP%\coax-superagent-out-*`） | 保留：自接线路径取证 |
| `COAX_PROBE_SUPERAGENT_EXIT=1` | 无 `--shot` 的自接线路径跑完即关窗 | 保留：探针退出 |
| `COAX_SUPERAGENT_REPORT_WINDOW_SECONDS` | 把派发观察窗从 5 分钟压到秒级（单测 / 探针） | 保留：验收专用 |
| `COAX_SUPERAGENT_TODO_POLL_SECONDS` | 把 TODO 监视轮询从 30 s 压到秒级 | 保留：验收专用 |
| `SuperagentScanTodoNow()` | 立即扫一遍 TODO 队列（只读），mock / 探针入口 | 保留：探针与单测 |
| `SuperagentTouchInput(at)` / `SuperagentInputClock.OverrideLastInput(at)` | 伪造应用内最后输入时刻，驱动「已取消回报」 | 保留：探针与单测（`OverrideLastInput` 是时钟 API） |
| `COAX_PROBE_MAINPANEL=1` | 主面板路由验收（TODO / 自动化互斥、右栏释放与恢复、导航回 Conversation、1024/980 窄窗、窗口三钮最小化）；报告 `90-mainpanel.probe.txt`，场景 `probe.ps1 shot mainpanel` | 保留：面板路由默认真实宿主验收档 |
| `COAX_PROBE_MAINPANEL_OUT` | 探针报告目录（缺省 `--shot` 目录，再缺省 `%TEMP%\coax-mainpanel-out-*`） | 保留：自接线路径取证 |
| `COAX_PROBE_MAINPANEL_EXIT=1` | 无 `--shot` 的自接线路径跑完即关窗 | 保留：探针退出 |
| `COAX_PROBE_TODO_BOUND=1` | TODO 绑定派发验收（Claim / 绑定 / 首回合自动回收 / 首回合 Done 保持）；报告 `90-todo-bound.probe.txt`，场景 `probe.ps1 shot todo-bound` | 保留：绑定链路验收档 |

### 9.2 本轮实跑（2026-12-15）

- `build.ps1 -Dev -Fast`：0 warning / 0 error；`dotnet test` 全量 449/449（过滤 Superagent/Todo 145/145）。
- `probe.ps1 shot superagent -Full`：替身档 13/13 PASS（12 条断言 + RESULT 汇总）。
- `probe.ps1 shot superagent-live -Full`：真实 `MyFlicker 【公有云】DeepSeek-V4.1-Flash-1017`，单轮 4.2 s，
  `list_workspaces` 工具行 completed，助手回复 44 字符，5/5 PASS；未创建会话。
- `publish-aot.ps1 -SkipMockAgent -SkipSpike`：exit 0，产物 75.1 MiB，日志无 IL 警告。
- 真实模型端点只做了这一轮只读验证；TODO 提示、回报链接点击、标题替换仍由单测覆盖，未在真实宿主逐项目视。
- 面板 + Superagent 能力批（同日）：`build` 0/0；全量单测 474/474；`mainpanel` 15/15、`superagent` 16/16、
  `ui-surface` 20/20；窄窗 1024/980 页面宿主 ≤ 中栏，右栏返回恢复 `details=720`、页签 2/2；切工作区重绑有读数。
- TODO 绑定批（同日）：过滤单测 167/167；`todo-bound` 11/11。`create_session(…, todoId)` 认领后首回合自动回收：
  `status=Paused attempts=1 reason=派发会话结束未提交完成`，事件 `created→claimed→turn.started→paused→bound-session-ended`；
  首回合完成时 `status=Done`、`paused=0`；自动驾驶 `NextRunnable` 不含已认领条目。
- AOT（同日终态）：`publish-aot.ps1 -SkipMockAgent -SkipSpike` exit 0，75.4 MiB，日志 0 条 IL 警告。

### 9.3 已知残余（P2，不阻塞本批）

- `todo_complete` 只校验“有 Running 条目且 id 匹配”，不校验调用会话；`todoId` 绑定是产品语义，不是安全边界。
- 42px 页面标题条高度在 TODO 页、自动化页、探针与 `ExtendClientAreaTitleBarHeightHint` 各写一份字面量；未抽主题资源。
- ~~`PERMISSION_DENIED` 返回码未实现：权限卡 UI 未启用，当前只返回 `PERMISSION_REQUIRED` / `PERMISSION_REQUIRED_AUTO`。~~
  2026-12-29 已实现：需授权命令在 Super 会话流出卡，批准即执行、拒绝 `PERMISSION_DENIED`、
  超时 `PERMISSION_TIMEOUT`、回合取消 `PERMISSION_CANCELLED`（见 `../2026-12-29-superagent-permission-card.md`）。
- 从 Super 返回会话时模型下拉的选中项未在真实宿主断言，`ProjectSessionSurface` 未补 `ScheduleReplayModelSelection`；可能出现一拍 `SelectedIndex=-1`。
- `superagent-live` 人工档把完整工具面交给真实模型，探针不阻断写类工具、也不断言会话集合未变；本次实际只调了 `list_workspaces`。
- §9 的滚动位置、Blocked/Paused 提示、回报链接点击、标题截断→替换仍由单测覆盖，未在真实宿主逐项。
- `RowMemoryTests` 的 GC 读数存在抖动；全量结论以本轮 449/449 为准，不保证每次复现。

P1 / P2 的验收（Automation、工作流、TODO 写、聊天编辑、终端授权卡、工作区增删改、设置修改、视图导航）
在各自批次定义，不属于本批验收。

## 9.4 会话流行投影修复（2026-12-15）

真实模型（`CLAUDE-MYFLICKER-DEEPSEEK_V4_FLASH_0731`）的 Messages 响应在没有 `thinking` 参数时也会返回
`content=[thinking, tool_use|text, ...]`。此前 `SuperagentSession` 只消费 `TextContent` / `FunctionCallContent` /
`FunctionResultContent`，`TextReasoningContent` 被丢弃；同时每回合只建一个 `AssistantRow`，工具调用后的正文仍
续写到这条旧气泡，导致「正文全部在工具卡之前」。

现在按内容到达顺序投影成与 Chat 同一套行：

| 内容 | 行 |
|---|---|
| `TextReasoningContent` | 新建 / 续写 `ThoughtRow`；正文或工具到达时 `MarkDone` |
| `TextContent` | 当前 `AssistantRow`；正文段在工具调用 / 思考块处收口 |
| `FunctionCallContent` | `ToolRow`（`in_progress`），追加到当前行序末尾 |
| `FunctionResultContent` | 回填对应 `ToolRow` 的输出与状态 |

真实宿主证据（`artifacts/probe-superagent-live3/90-superagent.probe.txt`）：
`rows=[user,thought,tool:list_workspaces(completed),assistant]`，`PROBE superagent total=5 pass=5 fail=0`。
同轮在隐藏桌面截图确认「思考」行可展开出英文推理正文，工具卡位于思考与最终答复之间。

## 10. 风险

| 风险 | 缓解 |
|---|---|
| `SessionRuntime` 可空化影响面大（数十处 `runtime.Session`） | 只在 §3.1 的路由点加 Super 分支；ACP 路径不改语义；B1 单独验收并全量单测 |
| Super 会话不吃进程额度、行预算失效 | 给 Super 独立字节上限（沿用 `SessionMemoryBudget` 常量），纳入进程内存口径 |
| 后台监视消耗 | 只读本地队列 + 低频轮询，零模型调用；提示只在 NeedsYou 触发 |
| 模型端点不稳定 | 内联错误 + 重试仅由用户发起；不自动重放 |
| 全局会话与工作区会话混淆 | 入口与列表严格分区；Super 会话不进任何 `WorkspaceState.Sessions` |
| 与 TODO 页口径漂移 | 抽公共谓词，页面与监视共用 |
| 注意力重复条目 / 侧栏不可见 | 同键覆盖；跨工作区可见性由 Super 入口未读标记承担 |
| 观察窗误判 | 只认应用内输入（补滚轮钩子，不用 OS 级 `Idle`）；图标明确显示三态；进程重启丢弃未完成窗 |
| 自动继续费用 / 连环派发 | 每链最多 3 轮；用户发言清零；每轮最多 1 个新会话；回报只在窗口内 5 分钟无操作时触发 |
| 回报文档膨胀 | 只存最后一回合，单文件上限 2 MB；旧文件按 50 份轮转 |
| 跨工作区打开报告 | 先切工作区再打开；工作区已移除时退回默认应用 |
| 只读文件泄漏密钥 | 用户明确选择允许；Super 历史本地存储；仍限定工作区根、拒绝越界与符号链接逃逸 |
| 注册表与现有命令漂移 | 新增 / 重命名 UI 命令必须同步登记；`coax_capabilities` 以注册表为唯一事实来源 |
| 权限卡被绕过 | `requiresApproval` 在工具入口统一校验，注册表执行前二次校验；自动继续轮直接拒绝 |
| 破坏性操作误触 | 破坏性命令在权限卡内单独列明；执行前回读目标存在且属于当前应用状态 |
| 全量命令面膨胀 | 按域分批登记与验收；未登记命令不暴露 |
| 大文件 / grep 拖慢 UI | 读取默认 256 KB 截断；grep 默认跳过构建目录、最多 50 条；全部在后台线程执行 |
| 无逐字流式 | 本批接受「每轮迭代一个 update」；SSE 列入后续批次 |

## 11. 未实现项清单（本批之后）

> 2026-12-16 全面对标 Grok Build 与分批补齐见
> `done/2026-12-16-superagent-grok-build-parity.md`；本节只保留主文档范围内的残余。

- Anthropic SSE 逐字流式：已落地，验收见 `done/2026-12-15-superagent-reasoning-streaming.md`。
- P1：会话 / Automation / 工作流 / TODO 写 / 聊天基础命令已登记；剩余「接受 / 拒绝 hunk、清空选择」与跨工作区搜索结果见命令面文档。
- P2：终端（读 / 执行）、文件写、源代码管理、工作区增删改、设置修改、视图与导航。
- 权限卡 UI：2026-12-29 已落地（逐条命令审批，Super 会话流卡片 + `PERMISSION_DENIED` / `PERMISSION_TIMEOUT` / `PERMISSION_CANCELLED`，
  见 `../2026-12-29-superagent-permission-card.md`）；「本轮授权」仍属 BACKLOG P2。
