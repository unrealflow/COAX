# COAX Super agent 命令面补全（2026-12-15）

> 状态：已完成（2026-12-16 归档）。P0 与 P1 全部登记（注册表 51 条命令）；P2 授权域按后续期记入 `docs/design/BACKLOG.md` §2.12。主文档：`done/2026-12-15-coax-superagent-single-session.md`
> （已复核修订，B0–B6；主文档与本文冲突时以主文档为准）。
> 用户决定的授权口径：**会话 / Automation / 工作流 / TODO / 聊天全部免费**；终端执行、文件写入、工作区增删改、
> SCM 写、设置修改需要「本轮授权」。Coax UI 类能力整体延后，先做基础闭环。

## 1. P0：本批实现（基础 Super agent）

| 命令 | 工具 | 权限 | 说明 |
|---|---|---|---|
| 列出工作区 | `list_workspaces` | 免费 | label / path / active / busy / sessionCount |
| 最近会话 | `list_recent_sessions(workspace, limit)` | 免费 | 只返回 id / title / updatedAt |
| 新建会话 | `create_session(workspace, task, todoId?)` | 免费 | 复用 `SessionController.CreateAsync` + `Controller.SendAsync`；`task` 由 Super 整理成任务说明，以真实用户回合发送；逐字复制用户原话返回 `TASK_COPY_REJECTED`；传 `todoId` 时先 Claim 并绑定执行者 |
| 发送消息 | `send_message(sessionId, text)` | 免费 | 对已存在会话追加用户消息并发送 |
| 停止回合 | `stop_turn(sessionId)` | 免费 | 等价 Chat 停止按钮 |
| 列出 TODO | `list_todos(workspace, status, limit)` | 免费 | 只读元数据；`needs-you` = `Blocked or Failed`（与 TODO 页分区一致） |
| 新建 TODO | `create_todo(workspace, title, body, acceptance, checksJson)` | 免费 | 复用 `TodoStore.AddTodo`（`Origin=Agent`）；标题与正文至少一项；`checksJson` 是 JSON 数组；待做上限与正文截断沿用 `TodoPolicy` |
| 新建自动化 | `create_automation(workspace, name, prompt, scheduleKind, cron, enabled)` | 免费 | 复用 `AutomationService.UpsertJob`；`scheduleKind` = `cron` 或 `turn`（`cron` 仅 cron 时必填）；默认启用 |
| 查询自动化 | `list_automations(workspace?, enabled?, limit?)` | 免费 | 只读 `AutomationService.AllJobs`；返回 id / name / cron / trigger / workspace / enabled / lastRun / nextRun |
| 读文件 | `read_file(workspace, path, maxBytes)` | 免费 | 只读，工作区根内；允许读密钥类文件 |
| 列目录 | `list_dir(workspace, path)` | 免费 | 只读，只列一层 |
| 搜索 | `grep(workspace, pattern, glob, maxResults)` | 免费 | 只读，默认跳过构建目录 |
| 网络搜索 | `web_search(query, count, needContent, oriQuestion, localization)` | 免费 | 复用现有 `WebSearch`（DeepSeek Search API）；MCP 侧 `chatacp-tools/search` 已存在，Super 直接工具待接 |
| 能力清单 | `coax_capabilities(domain?)` | 免费 | 注册表摘要 |
| 执行命令 | `coax_do(name, params)` | 按命令 | 本批只登记 P0 免费命令（会话新建 / 发送 / 停止 / 列出、TODO 查询 / 新建、Automation 查询 / 新建） |
| 注册表基础设施 | `CoaxCommandRegistry` | — | 显式登记、参数校验、UI 线程、审计 |

P0 的验收闭环：识别工作区 → 查 TODO / 自动化 → 建会话并发送 → 追问 / 停止 → 建一条 TODO → 建一条自动化 →
读文件 / 搜索 → 一次网络搜索。不做终端、文件写、UI 导航。

## 1.1 网络搜索（MCP 已有；Superagent 直接工具待接）

### 现状

- 实现：`desktop/Coax.Desktop/Services/WebSearch.cs`，契约对齐 ChatACP `src/acp-module/bridge/search.ts`。
- 协议：`POST <baseUrl>/v1/tools/search`，`Authorization: Bearer <apiKey>`，JSON 体
  `{query, count, need_content, ori_question?, localization?}`。
- 配置：`~/.chatacp/agents.json` 顶层 `search` 块：`baseUrl`（默认 `https://api.deepseek.com`）、`apiKey`、
  `count`（默认 10，上限 50）、`needContent`（默认 false）、`localization`、`timeoutMs`（默认 60000，下限 1000）。
  `baseUrl` 支持根域名、`…/v1`、完整 `…/tools/search` 三种写法。**apiKey 只在宿主进程内读取，不下发给 agent 进程。**
- MCP 注入：`chatacp-tools` 的 `search` 工具（`McpBridge.ToolDefinitions` + `McpToolSurface.ToolsCoreAsync`）。
  `WantedServers` 给 primary 下发 `chatacp-tools / chatacp-context / chatacp-workers / chatacp-todo`，
  worker 下发 `chatacp-tools / chatacp-context`。未装配 `WebSearch` 时 `ToolEnabled("search")=false`，
  `tools/list` 不广告、调用被拒。审计走 `.wci/host/mcp-audit.jsonl`（记录参数键与体积，不落 query 正文）。
- 返回：`{query, count, results[]}`；单条结果字段 `rerank_score / title / url / snippet / summary / content /
  site_name / site_icon / date / authority`。错误：`{error, message}`，code 为
  `search-config | search-query | search-http | search-response | search-timeout | search-failed`。
- 限制：`query` 1–128 字符（按 rune 计）；`count` 1–50；HTTP 401 / 402 / 429 错误文案带提示。

### Superagent 直接工具（本批待接）

- 工具名 `web_search`，与 MCP 的 `search` 同一实现（复用 `WebSearch.RunAsync`），不复制请求逻辑。
- 参数与 MCP 一致：`query`（必填）、`count`、`needContent`、`oriQuestion`、`localization`。
- 权限：免费（只读外部网络）。不做站点白名单；由模型自行判断是否搜索。
- 装配：`SuperagentSession` 持有一个 `WebSearch` 实例（配置是全局 `agents.json`，与工作区无关）；
  未配置 apiKey 时不向模型广告该工具，`coax_capabilities` 显示 `search: unavailable`；强制调用返回 `search-config`。
- 结果注入：工具行只显示 `query / count / 耗时`；结果 JSON 作为工具结果回填，`needContent=true` 时按
  单条 `content` 上限截断（建议 16 KB），避免一次搜索塞满上下文。
- 验收：mock 替身断言参数与结果映射；真实档只做一次 `web_search`（与既有 `superagent-live` 同一纪律，人工触发、单轮）。
- 不在本批：搜索结果的引用网站聚合、按域名去重、搜索历史面板。Super 行只保留 query/count。

## 1.2 首批新增：TODO 与 Automation 查询 / 创建

### 查询（只读）

- `list_todos(workspace, status, limit)`：见 §1 P0 表；只返回元数据（id / title / status / updatedAt / blockedReason），
  不读正文；`status=needs-you` 与 TODO 页「需你处理」一致。
- `list_automations(workspace?, enabled?, limit?)`：`AutomationService.AllJobs` 只读过滤；默认全部工作区、最多 100 条；
  返回 `id / name / cron / trigger / workspace / enabled / lastRun / nextRun`。不返回 task / script / prompt 正文
  （prompt 详情留给 P1 查询命令）。
- 权限免费；不改调度、不触发运行。

### create_session(workspace, task, todoId?) 绑定 TODO

- 不传 `todoId`：普通派发，语义不变。
- 传 `todoId`：条目只接受 `Pending` / `Paused` → `TodoStore.Claim` 置 `Running` 并 `BeginTurn`；
  `SessionRuntime` 记 `BoundTodoId`；返回 `{sessionId, todoId, claimed}`。认领后自动驾驶的 `NextRunnable`
  （只取 Pending/Paused）不会再认领；认领失败不接管，直接报错。
- 错误码：`TODO_UNKNOWN_ID` / `TODO_ALREADY_RUNNING` / `TODO_NOT_CLAIMABLE` / `WORKSPACE_MISMATCH`。
- 回合结束回收：`Done/Blocked/Failed/Cancelled` 正常结束；仍是 `Running` 时按 attempt 上限转 `Blocked`，
  否则转 `Paused`，写 `todo.bound-session-ended`，避免永久占住 Running。
- 执行会话仍通过 `chatacp-todo` 调 `todo_complete`；宿主照常执行检查项 / 复核证据。当前 `todo_complete`
  只校验“有 Running 条目且 id 匹配”，不校验调用会话；绑定是产品语义，不是安全边界。
- 显式派发跳过自动驾驶的脏工作区闸门与 shift 限额；每轮最多 1 个会话的限额不变。

### create_todo(workspace, title, body, acceptance?, checksJson?, order?)

- 权限：免费。写入该工作区 `.wci/todo/queue.json`。
- 实现：`TodoStore.AddTodo(title, body, acceptance, checks, order ?? NextOrder(), TodoOrigin.Agent, ...)`；
  工具参数 `checksJson` 先解析成 `TodoCheck[]`。
- 必填：`workspace`；`title` 与 `body` 至少一项非空（与 TODO 页新建同口径）。
- `checksJson`：可选 JSON 字符串，解析为数组，元素与 `TodoCheck` 同形：
  `{kind:"command"|"fileContains", command?, expectExit?, path?, pattern?, expect?:"present"|"absent"}`。
  服务端按 TODO 页同一规则校验，不接受 UI 的文本 DSL。
- 默认：`status=Pending`、`origin=Agent`、`order` 追加到末尾；正文超过 `TodoPolicy.MaxBodyBytes` 时截断并置
  `BodyTruncated=true`；待做条目达到 `MaxPendingItems` 时返回 `TODO_LIMIT`，不落半条。
- 返回：`{id, title, status, order}`。不做去重、不自动启动；TODO 自动驾驶开启时按现有调度规则接管。
- 失败码：`TODO_BAD_ARGS` / `TODO_LIMIT` / `TODO_WRITE_FAILED` / `WORKSPACE_NOT_FOUND`。

### create_automation(workspace, name, prompt, scheduleKind, cron?, enabled?)

- 权限：免费。写入 Automation 的 `tasks.json`（`AutomationService.UpsertJob`）。
- 必填：`workspace`（必须是已知工作区）、`name`、`prompt`、`scheduleKind`。
- `scheduleKind`：
  - `"cron"`：必须同时传 `cron`（5 段，`m h * * *`），服务端用 `CronExpression` 校验；非法返回 `AUTOMATION_BAD_CRON`。
  - `"turn"`：Primary 回合后触发，不参与 cron 计时。
- 默认：`enabled=true`、`channels=[]`（2026-12-18 起 = 不推送；`*` / `@all` = 全部启用渠道）、`reuseSession=false`、`graceMinutes=0`。
- 本批不暴露 `task` / `script` / `precheck` / `channels` / `reuseSession` 等高级字段；这些留给 P1 的编辑命令。
- `id`：服务端按名称 slug + 时间戳生成，工作区内唯一；重复调用会新增而不是覆盖。
- 返回：`{id, name, cron, trigger, workspace, enabled, nextRun}`。创建后在 Automation 页面可见、按计划运行。
- 失败码：`AUTOMATION_BAD_ARGS` / `AUTOMATION_BAD_CRON` / `AUTOMATION_WRITE_FAILED` / `WORKSPACE_NOT_FOUND`。
- 风险：自动化会在未来无人值守时执行 prompt；权限虽免费，仍写入审计行（命令、参数键、耗时）。

## 2. P1：免费域补全（第二批）

| 域 | 命令（全部免费） |
|---|---|
| 会话 | 切换、关闭、重命名、固定 / 取消固定、删除、恢复历史、跨工作区搜索命中 |
| Automation | 编辑、删除、启停、立即运行、校验、刷新（列表与新建已提前到 P0） |
| 工作流 | 列表、运行、等待、停止、新建、导入、导出、重命名、移动、删除、校验 |
| TODO | 编辑、删除、暂停、恢复、重试、取消、上下移动、打开页面、设置开关（新建已提前到 P0） |
| 聊天 | 编辑、重放、复制消息 / 工具输出、保留 / 撤销变更、打开 diff、接受 / 拒绝 hunk、清空选择 |

> 这些域没有权限卡；但仍是 UI 线程操作，执行前必须回读目标存在且属于当前工作区/会话。

## 3. P2：Coax UI 与授权域（后续）

| 域 | 命令 | 权限 |
|---|---|---|
| 工作区管理 | 添加、移除、重命名、信任当前工作区 | 需本轮授权 |
| 视图与导航 | 切侧栏、右侧栏终端 / 文件 / SCM / TODO / Inspector / Automation / Worker、设置 / 命令面板 / 历史 / Quick Open | 免费 |
| 终端 | 列标签、读输出 | 免费 |
| 终端 | 新建 / 关闭标签、输入命令执行 | 需本轮授权 |
| 文件 | 读、列目录、搜索、打开 | 免费 |
| 文件 | 新建、重命名、删除（回收站）、保存编辑 | 需本轮授权 |
| 源代码管理 | 变更列表、打开 diff | 免费 |
| 源代码管理 | 保留 / 撤销文件或 hunk、提交 | 需本轮授权 |
| 设置 | 读取当前值 | 免费 |
| 设置 | 主题、字体、动效、审批模式、AutoContinue、终端快照、Shell 集成、Agent 配置、壁纸 | 需本轮授权 |

P2 的每一条都要先确认对应 ViewModel 方法可被无副作用地调用；找不到入口的命令不登记。

## 4. 登记规则

- 每条命令一个 `CoaxCommandRegistry` 条目：`name / description / domain / params schema / requiresApproval /
  destructive / handler`。禁止反射与动态调用。
- handler 必须复用现有 ViewModel 方法或服务，不在注册表里复制业务逻辑。
- 返回值统一结构化 JSON：`{ok, data?, error?, permission?}`；异常转 `error`，不抛穿工具层。
- 破坏性命令单独标记 `destructive`，权限卡内逐条列出。
- 密钥类参数（token / key / password）在审计记录中脱敏。
- 每批新增命令必须补单测：参数校验、权限判定、目标不存在、UI 线程封送。

## 5. 为什么这样排序

- 用户当前最需要的是“让 Super agent 派发任务并跟进”“查 TODO / 自动化现状”，以及**让它自己建 TODO / 自动化任务**；
  P0 覆盖这三条闭环。
- Automation 编辑 / 删除 / 启停 / 立即运行、工作流、TODO 其余写操作免费但不属于首日闭环，放第二批可减少一次性改动面。
- Coax UI 操作（加工作区、开面板、终端、文件写）权限与线程约束最复杂，放最后逐条补，避免阻塞基础功能。


## 6. 收尾记录（2026-12-16）

本批补齐 P1 剩余命令并归档：

| 命令 | 说明 |
|---|---|
| `session.search` | 跨工作区按标题 / 会话 id 搜索（当前工作区 + 已登记工作区，每区第一页 100 条，最多 50 条命中） |
| `automation.refresh` | 刷新自动化页（页面未挂载时只回读作业数） |
| `todo.autopilot` | 写 `agents.json` 的 `todoAutopilot.enabled` 并启动调度循环 |
| `workflow.validate` | `WorkflowEngine.Validate(workflowId, deep)`，返回语法 / 元数据诊断 |
| `chat.accept-hunk` / `chat.reject-hunk` | 标记接受 / 撤回（`RevertHunkAsync`）一条或整文件的 hunk；后者 `destructive: true` |
| `chat.clear-selection` | 窗口事件清空会话流选区（选区协调器挂在窗口上） |
| `chat.copy(target=tool)` | 复制最近一条工具输出 |

验收：`build.ps1 -Dev -Fast` 0 warning / 0 error；`SuperagentCommandSurfaceTests` 4 例通过（命令存在、参数校验先于 handler、类型校验、未知参数拒绝）。

P2 范围（工作区管理、视图导航、终端执行、文件写、SCM 写、设置修改）需要「本轮授权」与权限卡，本轮明确不做，记入 `docs/design/BACKLOG.md` §2.12。
---

> 2026-12-31 口径更新：审批判定改按 CommandApprovalPolicy（R1–R4）；coax_capabilities 的 equiresApproval 表示入口卡，新增 pprovalAtExecution 标记延后代码执行点。详见 ../2026-12-31-super-agent-permission-policy.md。

