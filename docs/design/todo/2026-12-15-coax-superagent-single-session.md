# COAX Super agent：单一全局会话（2026-12-15）

> 状态：方案更新，待实现。本文取代 `deprecated/2026-12-14-coax-superagent-implementation.md` 的多 Ticket / Router / Worker 方案。
> 模型层（Anthropic Messages + Grok/dsh 自定义模型目录）已先行落地：`854bf39`、`ee2d47b`。

## 1. 范围

- 只增加**一个全局的 Super agent 会话**。它在整个应用里唯一存在，不随工作区切换，不进任何工作区的会话列表。
- 只有这个会话使用 Microsoft Agent Framework（MAF）驱动；其余会话、Orchestrator、Worker 全部维持原样。
- Super agent 的主要工作：**识别用户意图，并派发创建 Session**。创建出的会话与用户点击工作区「新建会话」得到的完全一致：
  走原有 Grok ACP 链路，出现在该工作区原有的会话列表与历史里，后续对话由现有 Chat 界面负责。
- 不做：Router / Worker 双层编排、Ticket / Mandate、Watchdog、外部 Source、常驻 headless host、TODO 自动派发、
  Super agent 专属工作区或第二套会话实现。旧方案已在归档稿写明作废。

## 2. 形态

- 入口：左侧 rail 增加「Super」按钮，打开一个单例页面（与 TODO 页同级的顶层页，不占工作区布局）。
- 单会话：全局一份对话历史，存 `%LOCALAPPDATA%\Coax\superagent\session.jsonl`（原子写 + 启动恢复），
  与 `~/.grok` / 工作区会话档案分开。
- 交互：页面顶部一句说明「告诉我在哪个工作区做什么」；输入 → MAF agent → 工具调用 → 结果回到该页。
  消息渲染复用现有消息组件，不新增工具卡片类型。
- 模型：Super agent 自身使用模型目录里选中的条目（`agents.json` 的 `superagent.model`，缺省目录第一条）；
  它创建的普通会话使用该工作区原有的默认模型 / `AgentPreset`，两者互不影响。

## 3. 运行时

- `SuperagentSession`：进程内单例，`AnthropicMessagesChatClient` + MAF `ChatClientAgent`（首批不用 `HarnessAgent`，
  避免 OTel / skills / 内置 todo 的副作用），系统提示带工作区清单与行为约束。
- 首批工具三个：
  1. `list_workspaces()`：只读，返回 `[{label, path, active, busy, sessionCount}]`，用于识别用户说的「哪个工作区」。
  2. `list_sessions(workspace)`：只读，返回该工作区最近会话的 `{id, title, updatedAt}`，用于「接着上次那个」。
  3. `create_session(workspace, prompt, title?, open?)`：写操作，走与点击新建完全相同的路径：
     `SessionController.CreateAsync`（沿用该工作区的默认 `AgentPreset` / 模型）→ `SendHostAsync(prompt)` 作为首条用户消息 →
     会话出现在该工作区、进入历史 → 返回 `{sessionId, label, workspace}`。
- 一轮最多 3 次 `create_session`；超额返回结构化错误，让 Super agent 先与用户确认。
- 同一轮相同 `(workspace, prompt)` 的重复调用合并为一次（幂等）。
- 工具执行结果只回给 Super agent 与页面；不伪造助手消息、不绕过 `SessionController`。

## 4. 一致性与失败

- 新建会话必须复用用户路径：同一个 `CreateAsync`、同一套默认 preset / 模型、同一条 transcript 管线、同一份历史写入。
- 工作区识别：label 精确匹配（忽略大小写），也接受 path；缺少目标时返回候选列表让用户确认。
- 失败：模型未配置 / key 缺失 → 页面禁用发送并提示；工作区不存在 / 未就绪 → 候选列表；
  会话上限或额度满 → 结构化错误原样告知用户，不建半成品会话、不重试。
- 会话上限、进程额度、忙判定沿用原 `SessionController` / 宿主逻辑，本功能不新增预算口径。

## 5. 模型层（已落地）

- 默认协议 Anthropic Messages；自实现 `AnthropicMessagesChatClient : IChatClient`。MAF 官方 Anthropic 适配器在
  Coax 的 AOT 口径下带 IL2104/IL3053 且运行期反射序列化被禁用，不可用（实测见归档稿 §10.5）。
- `SuperagentModelCatalog` 只读 Grok / dsh 配置里的**自定义**模型：`[model.*]` 需要 `base_url` 且
  `api_backend = "messages"`；dsh 取 `llm-pi-ai.providers.*` 中 `api: anthropic-messages`。
  内置模型（`grok-4.7` 等）与其他协议条目跳过；两来源按 `(协议, 规范化 baseURL, 模型 id)` 去重。
- 明文 key 不落日志、不进 `ToString` / 诊断；请求错误正文脱敏。
- 复审遗留（下一批修）：thinking 启用时不得同时发 `temperature` / `top_p` / `top_k`；`budget_tokens` 必须小于 `max_tokens`。

## 6. 页面

- rail「Super」入口 + 顶层页面：单会话 transcript、输入栏、Super agent 模型选择、状态条（模型是否可用 / 目录条数）。
- 创建成功后在对话里给一条可点击的「已创建：<工作区> · <标题>」；点击切到该工作区并激活该会话（复用现有激活路径）。
- 不做工作区页签，不进入工作区布局持久化。

## 7. 验收

- 单测：目录 / 客户端（已有）+ 工具层（工作区枚举、创建会话调用真实路径的可替身断言、限额、幂等、失败文案）。
- 宿主：mock 运行打开「Super」→ 输入「在 COAX 新建会话做 X」→ 断言 COAX 工作区新增一条首条用户消息为 X 的普通会话，
  且 Super 页出现创建结果；确认没有第二套会话实现、没有绕过历史写入。
- 真机：Grok ACP 可用时，创建出的会话可继续对话，模型 / 工具面与用户点击新建一致。
- AOT 冒烟：`publish-aot.ps1 -SkipMockAgent -SkipSpike` 0 条 IL 警告。
- 文档：本索引、`BACKLOG.md` 同步。

## 8. 实施顺序

1. 文档更新与旧方案归档（本次）。
2. 修模型层复审的两个 P1。
3. `SuperagentSession` + 三个工具 + rail 页面。
4. mock 宿主验收 + acrew designer+reviewer 复核。
5. 延后项：多步确认、跨工作区批量创建、Super agent 记忆压缩。
