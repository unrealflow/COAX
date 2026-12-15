# COAX Super agent：一个全局会话（2026-12-15）

> 状态：方案已定，待实现。
> 基线：远程 `origin/main` = `db90d15`（本机 fetch 于 2026-12-15）。本地在该基线上有 11 个提交：
> TODO 自动驾驶（已完成，acrew PASS）、Super agent 模型层（已落地，复审遗留 2 个 P1）、文档。
> 旧的多 Ticket / Router / Worker 方案归档为 `deprecated/2026-12-14-coax-superagent-implementation.md`，
> 但其中**模型层与 TODO 自动驾驶保留**，作为本方案的数据源与能力底座。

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
| 直接工具边界 | **只读**文件工具（`read_file` / `list_dir` / `grep`，限定在工作区内，允许读密钥类文件）；写入、终端与全部 UI 操作通过统一命令注册表执行 |
| 操作面 | 覆盖用户在 Coax 内的全部操作；**分阶段落地**：首批仅实现 Super agent 基础闭环（工作区/会话/TODO/聊天），其余命令见 `todo/2026-12-15-coax-superagent-command-surface.md`。不含退出应用与系统休眠 |
| 权限模型 | 会话、Automation、工作流、TODO、聊天：**全部免费**；终端执行、文件写入、工作区增删改、SCM 写、设置修改：首次触发弹一次「本轮操作授权」；只读与视图导航免费；Super 进入空闲或用户发新消息即失效 |
| 自动轮次权限 | 用户离开后的自动继续轮**不能**执行需授权的操作；停下并在 Super 会话提示用户回来批准 |

## 2. 基线与现状对照（相对 `origin/main`）

| 项 | 状态 | 去留 |
|---|---|---|
| `origin/main` `db90d15` | 基线，无 Super agent 相关代码 | 基线 |
| TODO 自动驾驶（`124d9b5`…`c6d6386`） | 已实现、三轮 acrew 复核 PASS | **保留**：Super agent 的 TODO 监视直接读它的队列与 NeedsYou 口径 |
| `SuperagentModelCatalog` + `AnthropicMessagesChatClient`（`854bf39`、`ee2d47b`） | 已实现，构建 / 365 单测 / AOT 0 警告通过 | **保留**：Super 自身模型来源 |
| 模型层复审遗留 2 个 P1 | 未修 | 实施第 1 步修掉（thinking 与 sampling 互斥、`budget_tokens` < `max_tokens`） |
| 多 Ticket / Router / Worker / Watchdog 编排 | 不实施 | 归档；不占本方案范围 |
| Super agent 会话运行时 / 入口 / TODO 监视 / 派发工具 / 结果回报 / 操作注册表与权限 / 持久化 | 未实现 | 本方案主体 |

## 3. 交互细节

### 3.1 入口与切换

- 侧栏工作区列表上方新增一行「Super Agent」，与工作区同级；不加入任何工作区的会话列表。
- 点击后 Chat 区切到 Super 会话，效果与点击某个普通会话一致：中间会话区换成 Super 内容，输入栏可用。
- Super 会话没有工作区绑定：文件树、源代码管理、终端等跟随当前工作区的其他面板不因它改变。
- 切走再切回保留当前滚动位置与输入草稿。

### 3.2 启动与恢复

- `superagent.enabled`（默认 true）为 true 时，应用启动即创建（或从磁盘恢复）Super 会话，并启动 TODO 监视。
- 为 false 时，仅首次点击入口才创建/恢复；监视同时启动（监视本身零模型调用）。
- 模型未配置或 key 缺失时，会话仍可打开，但输入栏禁用并给出设置提示。

### 3.3 派发

用户说「在 COAX 新建会话修一下登录」「让 dsh 那个工作区开个会话整理日志」：

1. Super agent 调 `list_workspaces` / `list_recent_sessions` 识别目标（口述不清时先反问）。
2. 调 `create_session(workspace, prompt)`：走与用户点击工作区新建**完全相同**的路径，
   首条用户消息就是 `prompt`，随后立即发送。
3. Chat 自动切到新会话；Super 会话里留一条「已创建：<工作区> · <标题>」，可点回 Super。
4. 新会话的标题先显示首条 prompt 截断；现有自动标题到达后替换。

### 3.4 TODO 提示

- 监视口径与 TODO 页「需你处理」一致：`Blocked` / 需要人确认的 `Paused` / 证据或回合失败到上限等。
- 进入「需你处理」时：Super 会话追加一条系统提示（工作区、条目、为什么需要人、可点跳转）；
  同时写一条注意力中心记录；入口亮未读标记。
- 去重键 `(workspace, todoId, status, updatedAt)`：同一状态只提示一次，状态变化后可再次提示。
- 不自动建会话、不自动执行 TODO。

### 3.5 模型与历史

- Super 自身模型在输入栏模型菜单切换；菜单来源是 Grok/dsh 自定义模型目录（Anthropic Messages），
  选择写回 `agents.json` 的 `superagent.model`，下一轮生效。
- Super 会话历史存 `%LOCALAPPDATA%\Coax\superagent\`（原子写，启动恢复）；与工作区 `.wci`、`~/.grok` 档案分开。
- 历史裁剪：保留最近 200 条消息 + 每条工具结果 ≤64 KB 的内联前缀（与现有消息内存口径一致）。

### 3.6 派发会话的结果回报

**时机：**

- 只跟踪由 Super agent `create_session` 创建的会话。该会话**每个助手回合结束**（正常结束 / 失败 / 取消）都开启一个独立的
  5 分钟观察窗；多轮追问各自计时，互不影响。
- 观察窗内用户在 **Coax 窗口内任意操作**（点击、滚动、输入、快捷键）即取消本回合的回报；用户显然已经看到结果。
- 5 分钟内无操作：生成回报。进程中途退出时丢弃未完成的观察窗，重启后不补报。

**状态图标（显示在被派发会话行上）：**

| 状态 | 图标 | 说明 |
|---|---|---|
| 等待回报 | 计时器/沙漏，悬停显示剩余时间 | 观察窗进行中 |
| 已取消回报 | 静音/取消图标，悬停说明「你在 5 分钟内操作了 Coax」 | 本回合不回报 |
| 已回报 | 对勾/信封 | 已写入 Super 会话 |

**回报内容：**

- 一条短系统消息进入 Super 会话：`<工作区> · <会话标题>`、结束状态（完成 / 失败 / 取消）、最后一条助手消息（截断 ≤1 KB）。
- 同一消息附「查看完整最后一回合」链接与本地文档路径。
- 完整最后一回合（用户消息、助手消息、工具调用与结果、用量）写成 Markdown：`<workspace>/.wci/superagent/reports/<sessionId>-<turnId>.md`。
- 点击链接：右侧栏切到**文件面板**并打开该文档（复用现有文件面板打开路径；工作区已被移除时退回系统默认应用）。

**自动继续：**

- 回报写入后自动唤醒 Super agent，最多连续 **3 轮**（每轮仍受「最多创建 1 个会话」约束）；计数在用户亲自发消息后清零。
- 自动继续不抢焦点：界面保持用户当前所在会话，只点亮 Super 入口未读标记；用户点开时能看到总结与派发结果。
- 自动继续产生的 Super 消息默认折叠为一条「自动处理」摘要，避免刷屏。

### 3.7 操作能力面与权限

所有用户可执行的 Coax 操作收进 `CoaxCommandRegistry` 显式条目（禁止反射），每条含
`name / 说明 / 参数 schema / domain / requiresApproval / destructive`。Super agent 通过两个元工具访问：

- `coax_capabilities(domain?)`：列出命令与参数摘要，只读、免费。
- `coax_do(name, params)`：调用一条命令，返回结构化 JSON 结果。

命令分组（与现有 ViewModel 命令一一对应，落地时逐条登记）：

| 域 | 代表性命令 | 授权 |
|---|---|---|
| 工作区 | 列出 / 切换 / 添加 / 移除 / 重命名、信任当前工作区 | 列出、切换免费；添加 / 移除 / 重命名 / 信任需授权（**延后**） |
| 会话 | 列出 / 切换 / 新建 / 发送 / 停止 / 关闭 / 重命名 / 固定 / 删除 / 恢复历史 | **全部免费** |
| 视图与面板 | 切换侧栏、打开右侧栏终端 / 文件 / 源代码管理 / TODO / Inspector / Automation / Worker、打开设置 / 命令面板 / 历史 | 免费（**延后**） |
| 终端 | 列出标签、读取输出、新建 / 关闭标签、输入命令执行 | 读取免费；执行需授权（**延后**） |
| 文件 | 读、列目录、搜索、打开文件、新建文件 / 目录、重命名、删除（回收站）、保存编辑 | 读免费；写需授权（**延后**） |
| 源代码管理 | 变更列表、打开 diff、保留 / 撤销文件或 hunk、提交 | 读免费；写需授权（**延后**） |
| Automation | 列表 / 新建 / 编辑 / 删除 / 启停 / 立即运行 / 校验 | **全部免费** |
| 工作流 | 列表 / 运行 / 等待 / 停止 / 新建 / 导入 / 导出 / 重命名 / 删除 | **全部免费** |
| TODO | 列表 / 新增 / 编辑 / 删除 / 暂停 / 恢复 / 重试 / 取消 / 打开页面 | **全部免费** |
| 设置 | 主题、字体、动效、审批模式、AutoContinue、终端快照、Shell 集成、Agent 配置、壁纸 | 读取免费；修改需授权（**延后**） |
| 聊天 | 发送、停止、编辑 / 重放 / 复制消息、保留 / 撤销变更、diff 操作 | **全部免费** |

首批实现范围见 `todo/2026-12-15-coax-superagent-command-surface.md` 的 P0 清单；标记「延后」的域本批只登记、不实现。

授权流程：

1. 活动回合内首次调用 `requiresApproval` 命令时，Super 会话插入权限卡：
   「允许 Super 在本轮操作 Coax？范围：终端命令 / 文件写入 / 工作区管理 / 设置 / SCM 写」，
   按钮：允许本轮 / 拒绝。破坏性命令在卡内单独列明。
2. 允许后，本活动回合及其连续工具调用不再询问；Super 头部状态条显示「操作权限：已授权（本轮）」，可手动撤销。
3. 失效：Super 进入空闲（回合结束且无自动继续）、用户发送新消息、应用退出、手动撤销。
4. 自动继续轮遇到需授权命令：不弹卡，返回 `PERMISSION_REQUIRED_AUTO`，Super 写提示等你回来批准；不执行。
5. 拒绝或失效的命令返回 `PERMISSION_DENIED`；模型应改写方案，不得重复同一命令。

审计与安全：

- 每条 `coax_do` 写入 Super 历史：命令、参数摘要（密钥类参数脱敏）、结果、耗时。
- 全部命令在 UI 线程执行；长操作走现有异步路径，不阻塞渲染。
- 不暴露退出应用、休眠 / 唤醒、进程终止与系统级快捷键。
- `create_session` 与 `create_automation` 允许无授权执行（用户明确指定），其余写操作一律走权限卡。

## 4. 运行时

- 单例 `SuperagentSession`：`AnthropicMessagesChatClient` + MAF `ChatClientAgent`；不用 `HarnessAgent`（避免 OTel / skills / 内置 todo 副作用）。
- 系统提示：全局身份、工作区清单（label/path/active）、可用工具、硬约束（不读会话正文、每轮最多建 1 个、不伪造消息）。
- 工具（首批 11 个）：
  1. `list_workspaces()` → `[{label, path, active, busy, sessionCount}]`。
  2. `list_recent_sessions(workspace, limit=5)` → `[{id, title, updatedAt}]`，只读元数据。
  3. `list_todos(workspace, status="needs-you", limit=20)` → `[{id, title, status, updatedAt, blockedReason}]`；
     `status` 支持 `needs-you` / `pending` / `running` / `done` / `all`，只读、不返回正文，最多 50 条。
  4. `read_file(workspace, path, maxBytes=262144)` → 文本内容或截断标记；路径按工作区根解析，拒绝越界（`..`、绝对路径、符号链接逃逸）。
  5. `list_dir(workspace, path=".")` → `[{name, type, size, updatedAt}]`，只列一层。
  6. `grep(workspace, pattern, glob=null, maxResults=50)` → `[{path, line, text}]`；默认跳过 `.git` / `bin` / `obj` /
     `node_modules` / `.vs` / `artifacts`，可显式要求包含。
  7. `create_session(workspace, prompt)` → `{sessionId, title, workspace}`；复用 `SessionController.CreateAsync` +
     `SendHostAsync`，沿用该工作区默认 `AgentPreset` / 模型与现有标题生成。
  8. `coax_capabilities(domain=null)` → 已登记命令摘要，免费。
  9. `coax_do(name, params)` → 执行注册表命令；本批只登记免费域（会话 / Automation / 工作流 / TODO / 聊天）。
  10. `terminal_read(tab=null)` → 终端输出尾部（≤64 KB），免费；**延后批次**。
  11. `terminal_exec(tab=null, command, cwd?)` → 终端执行，**需本轮授权**；**延后批次**。
- **本批（MVP）只实现 1–9**；10–11 与工作区/文件/SCM/设置/视图命令在命令面 TODO 中按优先级补全。
- 路径安全：每次调用把 `workspace` 解析到已知工作区根，`Path.GetFullPath` 后必须仍在根内；符号链接按真实路径再校验。
- 用户明确允许读取密钥类文件（`.env`、`*.pem`、`*.key` 等），不做屏蔽；代价是这些内容可能进入模型上下文与本地 Super 历史。
- 单轮单请求：输入栏在回合进行中禁用发送，保留停止按钮；停止走现有取消路径。
- 失败一律以内联助手消息呈现：模型未配置、工作区不存在、会话上限、额度满、创建失败；不建半成品会话、不重试。

### 4.1 回报与自动继续的运行时

- `DispatchedSessionTracker`：记录 `(workspace, sessionId, turnId, endedAt, status, phase)`；订阅被跟踪会话的回合结束事件，
  同时监听 Coax 窗口内的用户输入时间戳（窗口级 pointer/key 事件），任一输入使当前所有观察窗进入「已取消」。
- 观察窗用 UI 计时器 / 后台任务实现，不阻塞会话；状态变化立即更新会话行图标。
- `SuperagentReportWriter`：把最后一回合渲染成 Markdown（复用消息模型，不复制渲染逻辑），原子写入
  `<workspace>/.wci/superagent/reports/`，再向 Super 会话追加回报消息与链接。
- 链接打开：调用右侧栏文件面板的「定位并打开文件」入口；该入口不存在时退回 `Process.Start` 默认应用，并在状态图标悬停说明。
  实施前置核对：当前右栏文件面板是否已暴露「打开指定文件」入口；没有则先补该入口（本方案的用户明确要求，不接受长期退回）。
- `SuperagentAutoContinue`：回报后按链式计数唤醒，最多 3 轮；用户发言清零。链内每轮沿用正常工具权限与限额，
  并禁止连续自动轮次创建超过 1 个会话。

## 5. TODO 监视实现口径

- 数据源：各工作区 `.wci/todo/queue.json`（`TodoStore.Load`）；不要求工作区运行时已建立。
- 触发：优先订阅 `TodoAutopilot.Changed`；跨实例写入用 30 s 低频轮询兜底。
- 只读，不调用 TODO 写接口；提示记录写 Super 状态文件，避免重启后重复提示。
- NeedsYou 口径与 TODO 页一致，不新增第二套判断。

## 6. 与现有代码的复用（禁止第二套实现）

| 能力 | 复用 |
|---|---|
| 新建会话 | `SessionController.CreateAsync` + `SendHostAsync` + 现有 `AgentPreset` / 模型默认 |
| 会话显示 / 输入 | 现有 Chat 视图、消息模型、输入栏、模型菜单、停止按钮 |
| 自动标题 | 现有会话标题生成与替换管线 |
| TODO 数据 | `TodoStore` / `TodoAutopilot` / TODO 页 NeedsYou 口径（只读；写接口不暴露给 Super agent） |
| 注意力 | 现有 `IAttentionService` |
| 只读文件 | 直接读工作区文件系统（`Path.GetFullPath` + 根校验）；不经过 Grok 工具，也不写盘 |
| UI 操作 | 现有 ViewModel 命令与方法，经 `CoaxCommandRegistry` 显式登记；不复制业务逻辑 |
| 持久化 | 现有 `AtomicFile` |

Super agent 自身的会话不进 Grok ACP、不写 `~/.grok` 历史；它派发的会话全部走 Grok ACP。

## 7. 非目标

多 Ticket 编排、Worker 池、Watchdog、外部 Source、headless host、批量 >1、自动派发、Super 专属工作区、第二套会话实现。

## 8. 实施顺序

1. 修模型层 2 个 P1（thinking/sampling 互斥、`budget_tokens` < `max_tokens`）。
2. `SuperagentSession`：MAF agent、持久化、模型切换、错误呈现。
3. 入口与 Chat 切换：工作区列表上方入口、未读标记、启动自动拉起 / 首次点击拉起。
4. 操作能力层（P0）：`CoaxCommandRegistry` + 工作区 / 会话 / TODO / 聊天免费命令、`coax_capabilities` / `coax_do`、
   审计；不实现终端、文件写与 UI 导航。
5. 高频工具：`create_session`、`list_*`、`send_message`、`stop_turn`。
6. TODO 监视与提示（会话 + 注意力 + 未读）。
7. 结果回报：5 分钟观察窗、会话行状态图标、Markdown 文档与文件面板打开。
8. 自动继续（最多 3 轮、无授权不执行）+ mock 宿主验收 + acrew designer+reviewer 复核。
9. P1 / P2 命令按 `todo/2026-12-15-coax-superagent-command-surface.md` 分批补全，不阻塞前 8 步。

## 9. 验收

- 单测：模型层（已有）+ Super 会话持久化/恢复、模型切换、工具限额、创建路径断言（替身）、TODO 去重。
- mock 宿主：
  - 启动自动拉起：侧栏入口可见，Chat 可切到 Super。
  - 种一条 `Blocked` TODO：Super 会话出现提示、注意力中心新增、入口未读。
  - 说「在 COAX 新建会话修 X」：COAX 新增一条首条用户消息为 X 的普通会话，Chat 自动切过去；无第二套会话实现。
  - 说「TODO 现在怎么样」：`list_todos` 返回状态列表，不包含正文；写操作一律拒绝。
  - 说「读一下 AGENTS.md，按规则在 COAX 建会话」：`read_file` 成功、派发成功；`../../` 与绝对路径被拒。
    密钥类文件可读（用户明确允许）。
  - 说「添加工作区 D:\SDK\Foo」「打开右侧栏终端」「建一个每天 9 点跑 X 的 Automation」：
    视图类直接生效；添加工作区与 Automation 创建按免费/授权规则执行。
  - 说「在终端跑 nx build」：首次弹本轮授权卡；允许后命令进入终端标签并执行；Super 空闲或用户发下一条消息后再次执行重新弹卡。
  - 自动继续轮尝试终端执行：不弹卡、不执行，Super 会话出现「需你回来批准」提示。
  - 标题：截断 → 自动标题到达后替换。
  - 结果回报：派发会话起一个普通回合并完成，5 分钟内不操作 Coax → 会话行图标「等待回报」→「已回报」，Super 会话出现状态 +
    最后消息 + 链接；点击链接右侧栏文件面板打开 Markdown。
  - 取消回报：回合结束后 2 分钟内在 Coax 任意位置点击 → 图标变「已取消回报」，Super 会话无该回合回报。
  - 自动继续：收到回报后 Super 自动跑一轮并在入口亮标记、不切走当前界面；连续自动轮次上限 3。
- 真机：创建出的会话可继续对话，模型 / 工具面与用户点击新建一致；回报文档内容与最后一回合一致。
- AOT：`publish-aot.ps1 -SkipMockAgent -SkipSpike` 0 条 IL 警告。
- 复核：acrew designer+reviewer PASS。

## 10. 风险

| 风险 | 缓解 |
|---|---|
| 后台监视消耗 | 只读本地队列 + 低频轮询，零模型调用；提示只在 NeedsYou 触发 |
| 模型端点不稳定 | 内联错误 + 重试仅由用户发起；不自动重放 |
| 全局会话与工作区会话混淆 | 入口与列表严格分区；Super 会话无工作区绑定 |
| 与 TODO 页口径漂移 | 直接复用同一 NeedsYou 判定，禁止复制逻辑 |
| 自动继续费用 / 连环派发 | 每链最多 3 轮；用户发言清零；每轮最多 1 个新会话；回报只在用户 5 分钟无操作时触发 |
| 观察窗误判 | 以 Coax 窗口内输入事件为准；图标明确显示等待/取消/已回报；进程重启丢弃未完成窗 |
| 回报文档膨胀 | 只存最后一回合，单文件上限 2 MB；旧文件按 50 份轮转 |
| 只读文件泄漏密钥 | 用户明确选择允许（不做屏蔽）；Super 历史本地存储；仍限定工作区根、拒绝越界与符号链接逃逸 |
| 注册表与现有命令漂移 | 新增 / 重命名 UI 命令必须同步登记；`coax_capabilities` 以注册表为唯一事实来源，不在提示词里手写能力清单 |
| 权限卡被绕过 | `requiresApproval` 在工具入口统一校验，注册表执行前二次校验；自动继续轮直接拒绝；无授权时返回 `PERMISSION_DENIED` |
| 破坏性操作误触 | 删除工作区 / 会话 / TODO、撤销变更、清历史在权限卡内单独列明；执行前回读目标存在且属于当前应用状态 |
| 全量命令面膨胀 | 按域分批登记与验收；未登记命令不暴露；每批补单测，命令数不是目标 |
| 大文件 / grep 拖慢 UI | 读取默认 256 KB 截断；grep 默认跳过构建目录、最多 50 条；全部在后台线程执行 |
