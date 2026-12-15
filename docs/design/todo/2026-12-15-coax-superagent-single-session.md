# COAX Super agent：一个全局会话（2026-12-15）

> 状态：方案已定，待实现。
> 基线：远程 `origin/main` = `db90d15`（本机 fetch 于 2026-12-15）。本地在该基线上有 11 个提交：
> TODO 自动驾驶（已完成，acrew PASS）、Super agent 模型层（已落地，复审遗留 2 个 P1）、文档。
> 旧的多 Ticket / Router / Worker 方案归档为 `deprecated/2026-12-14-coax-superagent-implementation.md`，
> 但其中**模型层与 TODO 自动驾驶保留**，作为本方案的数据源与能力底座。

## 0. 一句话

Super agent 是聊天区里的一个**全局会话**：入口在工作区列表上方，点击后 Chat 切到它。
它只做两件事——看见 TODO 进入「需你处理」时提醒你；按你的话在指定工作区**新建一个普通会话**并把首条消息发出去。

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

## 2. 基线与现状对照（相对 `origin/main`）

| 项 | 状态 | 去留 |
|---|---|---|
| `origin/main` `db90d15` | 基线，无 Super agent 相关代码 | 基线 |
| TODO 自动驾驶（`124d9b5`…`c6d6386`） | 已实现、三轮 acrew 复核 PASS | **保留**：Super agent 的 TODO 监视直接读它的队列与 NeedsYou 口径 |
| `SuperagentModelCatalog` + `AnthropicMessagesChatClient`（`854bf39`、`ee2d47b`） | 已实现，构建 / 365 单测 / AOT 0 警告通过 | **保留**：Super 自身模型来源 |
| 模型层复审遗留 2 个 P1 | 未修 | 实施第 1 步修掉（thinking 与 sampling 互斥、`budget_tokens` < `max_tokens`） |
| 多 Ticket / Router / Worker / Watchdog 编排 | 不实施 | 归档；不占本方案范围 |
| Super agent 会话运行时 / 入口 / TODO 监视 / 派发工具 / 持久化 | 未实现 | 本方案主体 |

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

## 4. 运行时

- 单例 `SuperagentSession`：`AnthropicMessagesChatClient` + MAF `ChatClientAgent`；不用 `HarnessAgent`（避免 OTel / skills / 内置 todo 副作用）。
- 系统提示：全局身份、工作区清单（label/path/active）、可用工具、硬约束（不读会话正文、每轮最多建 1 个、不伪造消息）。
- 工具（首批 3 个）：
  1. `list_workspaces()` → `[{label, path, active, busy, sessionCount}]`。
  2. `list_recent_sessions(workspace, limit=5)` → `[{id, title, updatedAt}]`，只读元数据。
  3. `create_session(workspace, prompt)` → `{sessionId, title, workspace}`；复用 `SessionController.CreateAsync` +
     `SendHostAsync`，沿用该工作区默认 `AgentPreset` / 模型与现有标题生成。
- 单轮单请求：输入栏在回合进行中禁用发送，保留停止按钮；停止走现有取消路径。
- 失败一律以内联助手消息呈现：模型未配置、工作区不存在、会话上限、额度满、创建失败；不建半成品会话、不重试。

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
| TODO 数据 | `TodoStore` / `TodoAutopilot` / TODO 页 NeedsYou 口径 |
| 注意力 | 现有 `IAttentionService` |
| 持久化 | 现有 `AtomicFile` |

Super agent 自身的会话不进 Grok ACP、不写 `~/.grok` 历史；它派发的会话全部走 Grok ACP。

## 7. 非目标

多 Ticket 编排、Worker 池、Watchdog、外部 Source、headless host、批量 >1、自动派发、Super 专属工作区、第二套会话实现。

## 8. 实施顺序

1. 修模型层 2 个 P1（thinking/sampling 互斥、`budget_tokens` < `max_tokens`）。
2. `SuperagentSession`：MAF agent、持久化、模型切换、错误呈现。
3. 入口与 Chat 切换：工作区列表上方入口、未读标记、启动自动拉起 / 首次点击拉起。
4. 工具：`list_workspaces` / `list_recent_sessions` / `create_session`（与用户路径一致）。
5. TODO 监视与提示（会话 + 注意力 + 未读）。
6. mock 宿主验收 + acrew designer+reviewer 复核。

## 9. 验收

- 单测：模型层（已有）+ Super 会话持久化/恢复、模型切换、工具限额、创建路径断言（替身）、TODO 去重。
- mock 宿主：
  - 启动自动拉起：侧栏入口可见，Chat 可切到 Super。
  - 种一条 `Blocked` TODO：Super 会话出现提示、注意力中心新增、入口未读。
  - 说「在 COAX 新建会话修 X」：COAX 新增一条首条用户消息为 X 的普通会话，Chat 自动切过去；无第二套会话实现。
  - 标题：截断 → 自动标题到达后替换。
- 真机：创建出的会话可继续对话，模型 / 工具面与用户点击新建一致。
- AOT：`publish-aot.ps1 -SkipMockAgent -SkipSpike` 0 条 IL 警告。
- 复核：acrew designer+reviewer PASS。

## 10. 风险

| 风险 | 缓解 |
|---|---|
| 后台监视消耗 | 只读本地队列 + 低频轮询，零模型调用；提示只在 NeedsYou 触发 |
| 模型端点不稳定 | 内联错误 + 重试仅由用户发起；不自动重放 |
| 全局会话与工作区会话混淆 | 入口与列表严格分区；Super 会话无工作区绑定 |
| 与 TODO 页口径漂移 | 直接复用同一 NeedsYou 判定，禁止复制逻辑 |
