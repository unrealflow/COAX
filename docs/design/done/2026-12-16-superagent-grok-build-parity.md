# Super agent：对标 Grok Build 的能力审查与分批补齐（2026-12-16）

> 状态：已完成（2026-12-16 归档）。B0 / B1 / B2 已落地：用量与 Cache 行、MAF 自动压缩（schema v3 + 压缩卡）、P1 免费命令面；B1 单测 4 例与 `superagent` 探针 19/19。B3 授权域 / 工具审批与 B4 / B5 可选能力记入 `docs/design/BACKLOG.md` §2.12。
> 2026-12-16 用户决定：工具审批降为 P2（目前基本不使用）；Plan/Execute 模式不做。
> 本轮已补齐 B0–B2 实现与验收（2026-12-16，§12）；B3–B5 记入 BACKLOG §2.12。需求原话：「1. Super agnet的context用量为什么没有显示Cache命中率？需要显示
> 2. Super agnet会话是否有自动上下文压缩？若没有则需要支持」；本轮追加要求：「目标任务不限于我提的两个，
> 应该全面对标Grok Build，分析哪些功能是Super agent应该需要的，做一次全面审查和补齐，
> 文档中需要说明哪些功能可以使用MAF的相关组件，哪些需要自行实现」。

## 0. 结论摘要

1. **Super agent 的定位是 Coax 的宿主编排者，不是编码 agent。** 读写文件、跑终端、改代码由它派发的
   Grok ACP 会话承担；Super 自身负责识别意图、操作 Coax、监视 TODO、跟进派发结果。因此不能按
   Grok Build 的完整编码工具链逐项复制，只保留编排、上下文、权限与命令面。
2. **两条原始需求只是第一批。** 本轮审查出 6 组应补能力：用量可见（A）、自动压缩（B）、
   状态型 `AgentSession` 基础（C）、命令面（D）、授权域与工具审批（E，P2）、后台任务与记忆（F，可选）。
3. **MAF 1.29.0 能承担引擎级能力**：压缩策略管线、工具审批中间件（P2）、循环求值器、
   后台 agent 委派、文件记忆、历史记忆、技能、评估、遥测。Plan/Execute 模式本方案不采用。
   **不能承担产品级能力**：Coax 命令面、会话 schema、压缩卡、Anthropic SSE、TODO 监视、派发回报、跨工作区语义。
4. **第一批（B0/B1）只做 A + B + `AgentSession` 基础。** 压缩算法用 MAF，摘要持久化与压缩卡自研；
   不照搬 Grok ACP 的 `CompactionCheckpoint` 链路。
5. **当前最大的结构性缺口是每次 `RunStreamingAsync(messages, null, null, ct)` 都不带 session**
   （`SuperagentSession.cs:212`）。MAF 的压缩、审批、后台任务都依赖 `AgentSession` 状态；
   不先补这一层，后面只能继续自研。

## 1. 范围、判定口径与非目标

### 1.1 判定「Super agent 是否需要」的三条标准

| 标准 | 说明 |
|---|---|
| 用户可感知 | 用户能在 Super 会话里直接受益（成本可见、上下文不断、操作可审批、长任务可跟进） |
| 角色必需 | 支撑「识别意图 → 操作 Coax → 派发 → 跟进」这条主链路，或缺了会导致语义不完整 |
| Grok 有成熟形态 | Grok Build 用户指南里有明确入口、状态机与验收口径，可对标而非臆造 |

不满足三条的，标为「可选」或「不需要」。**不因为 Grok 有就照搬**：Grok 是编码 agent，Super 是宿主编排者，
两者的工具面和会话语义不同。

### 1.2 非目标

- 不把 Grok Build 的编辑 / 终端 / Git 工具链搬进 Super；这些由派发的 Grok ACP 会话执行。
- 不引入 `Microsoft.Agents.AI.Workflows` / `Hosting` / `AG-UI` / `Anthropic` provider 包。
  Workflows.Declarative 在 NativeAOT 下有已知崩溃（issue #9430，1.25.0 复现）；Anthropic provider 包
  在 TrimMode=full 下触发 IL2104/IL3053 且反射序列化被禁用（见 memory 与探针记录）。
- 不做第二套会话实现、第二套记忆系统、第二套技能系统。
- 不在本轮实现 P1/P2 命令面的代码；本文只定范围、归属与验收。

### 1.3 取证口径

| 来源 | 用途 | 位置 |
|---|---|---|
| Grok Build 用户指南 | Grok 能力形态、入口、状态机 | `C:\Users\Administrator\.grok\docs\user-guide\*.md` |
| MAF 1.29.0 XML 文档 | 组件、构造参数、工具名、约束 | `%USERPROFILE%\.nuget\packages\microsoft.agents.ai\1.29.0\lib\net10.0\Microsoft.Agents.AI.xml` |
| MAF Harness XML 文档 | `HarnessAgentOptions` 的装配项（仅作对照，不采用） | `...\microsoft.agents.ai.harness\1.29.0\lib\net10.0\Microsoft.Agents.AI.Harness.xml` |
| Coax 源码 | 现状与缺口 | `desktop/Coax.Desktop/Services/Superagent/*`、`Services/CoaxCommandRegistry.cs` |
| 工作区未提交改动 | 首轮需求的已完成部分 | `git diff`（2026-12-16，HEAD `e88a95e`） |

## 2. 现状基线（本会话核实）

### 2.1 运行时

- 单一全局 Super 会话，MAF `ChatClientAgent` + 自研 `AnthropicMessagesChatClient`；
  `SuperagentClientFactory.CreateAgent` 用 `AsAIAgent(instructions, name, description, tools)` 装配，
  没有 `ChatClientAgentOptions`（`Services/Superagent/SuperagentClientFactory.cs:27-48`）。
- 每回合把完整 `_history` 拼成消息列表后调用
  `_agent.RunStreamingAsync(messages, null, null, ct)`，**不传 `AgentSession`**（`SuperagentSession.cs:212`）。
- `BuildMessages()` = 基础 system 提示 + `_history`（`SuperagentSession.cs:476-484`）。
- `_history` 只含 `User` / `Assistant` 文本；工具调用与结果不进入模型上下文。启动恢复时
  `LoadPersisted()` 也只回放 `Prompt` / `Reply`（`SuperagentSession.cs:701-771`）。
- 会话持久化 `SuperagentStore.SchemaVersion = 2`，只有 `turns`；没有 `compactions`（`SuperagentStore.cs:54`）。

### 2.2 工具面与命令面

直接工具 14 个（`SuperagentTools.cs:139-163`）：

`list_workspaces`、`list_recent_sessions`、`list_todos`、`list_automations`、`read_file`、`list_dir`、
`grep`、`create_session`、`send_message`、`stop_turn`、`create_todo`、`create_automation`、
`coax_capabilities`、`coax_do`。

`CoaxCommandRegistry` 已登记 9 条（`Services/CoaxCommandRegistry.cs:180-373`）：

`workspace.list`、`session.list`、`session.create`、`session.send`、`session.stop`、`todo.list`、
`todo.create`、`automation.list`、`automation.create`。

缺口：设计文档列为 P0 的 `web_search` 尚未实现；命令面文档的 P1/P2 域（会话其余命令、Automation 全量、
工作流、TODO 写、聊天编辑、工作区管理、视图导航、终端、文件写、SCM、设置）尚未登记。

### 2.3 首轮两条需求的完成度（含工作区未提交改动）

| 需求 | 已完成（工作区） | 仍缺 |
|---|---|---|
| A. Cache 命中率可见 | `AnthropicMessagesChatClient` 已接 SSE 增量；`message_start` 与非流式已读取 `cache_read_input_tokens` / `cache_creation_input_tokens`；`UsageDetails` 与 `ContextUsagePanel` 已有 Cache 字段；`ContextUsagePanelTests` 已加 | **`message_delta.usage.input_tokens` 未读取**（`AnthropicMessagesChatClient.cs:250-257` 只读 `output_tokens`），本机网关输入仍会落 0；`ContextUsagePanel` 仍按 `turnCache is not null` 隐藏 Cache 行（`Services/ContextUsagePanel.cs:51`），未做到「行常显、未知显示 –」 |
| B. 自动上下文压缩 | 无 | 仍是 `TrimTurns` 硬裁剪：超 400 行 / 1.2M 字符直接丢弃旧回合（`SuperagentStore.cs:155-187`），没有摘要、检查点或摘要注入 |

### 2.4 已落地、可作为底座的 Super 能力

- 单一全局会话、入口与 Chat 表面切换、草稿 / 滚动保留（设计主文档 §3.1）。
- 派发 `create_session(workspace, task, todoId?)`、TODO 认领 / 绑定 / 回合回收（`SuperagentBoundTodoLifecycle`）。
- 回合结束后的 5 分钟观察窗、回报 Markdown、会话行状态（`DispatchedSessionTracker`、`SuperagentReportWriter`）。
- 回报后自动继续，最多 3 轮（`SuperagentAutoContinue`）。
- TODO NeedsYou 监视、注意力中心、入口未读（`SuperagentTodoWatcher`）。
- `AnthropicMessagesChatClient` 的 SSE 增量（工作区未提交改动）。
- Super 自己的命令注册表与 `coax_capabilities` / `coax_do` 元工具。

### 2.5 审查发现（按严重度）

| 编号 | 发现 | 影响 | 级别 |
|---|---|---|---|
| R1 | `message_delta` 只合并 `output_tokens`，忽略同帧的 `input_tokens` / cache 字段 | 本机网关输入恒 0，Cache 行无法出现，压缩触发条件失真 | P0 |
| R2 | `CaptureUsage` 把 `null` 与 `0` 都折成 0（`SuperagentSession.cs:546-550`） | 无法区分「网关未上报」与「真实 0」，面板只能显示 0.0% 或隐藏，不能显示 – | P0 |
| R3 | `ContextUsagePanel` 在 `CacheHitRate` 为 null 时隐藏整行 | 用户看不到字段，也无法判断是未上报还是没缓存 | P0 |
| R4 | `RunStreamingAsync(..., null, ...)` 不持有 `AgentSession` | MAF 的状态型组件（压缩、审批、后台任务）无法接入 | P0 |
| R5 | `_history` 与恢复不含工具调用 / 结果 | 模型看不到自己上一回合查过什么，压缩摘要也缺少工具证据 | P1 |
| R6 | 会话累计 / 回合 `TotalTokens` 只填输入（`SuperagentSession.cs:588-591`、`:635`） | 面板可能出现「总 160 / 输入 160 / 输出 20」的矛盾 | P1 |
| R7 | `TrimTurns` 硬丢旧回合，摘要不可恢复 | 长会话上下文断层，用户可见历史与模型上下文不一致 | P1 |
| R8 | `web_search` 未实现 | 设计 P0 工具面不完整 | P1 |
| R9 | 权限卡未启用，`PERMISSION_DENIED` 未实现 | 当前不阻塞免费域；P2 写操作落地前再补 | P2 |
| R10 | `CreateAgent` 无 `ChatClientAgentOptions` | 无法注入 `AIContextProviders` / `ChatHistoryProvider` | P1 |

## 3. Grok Build 能力盘点

来源均为本机用户指南。这里只列与 Super 角色相关的形态，不列主题、快捷键、认证等宿主细节。

| 能力域 | Grok Build 形态 | 关键点 | 来源 |
|---|---|---|---|
| 会话生命周期 | `/new`、`/resume`、`/fork`、`/rename`、`/delete`、`/rewind`、`/tree`、`/export`、`/session-info` | 会话落盘、可恢复、可回溯、可导出；worktree 会话 | `17-sessions.md`、`04-slash-commands.md` |
| 上下文压缩 | `/compact`；plan mode 与压缩的交互 | 压缩后可继续长会话；有压缩结果卡 | `17-sessions.md`、`04-slash-commands.md`、`19-plan-mode.md` |
| 上下文用量 | `/context`、`/context-window` | 用量、窗口、模型切换 | `04-slash-commands.md` |
| 模型与推理强度 | `/model`、`/models`、`/effort` | 会话级模型、推理强度 | `04-slash-commands.md`、`11-custom-models.md` |
| 跨会话记忆 | `/memory`、`/remember`、`/flush`、`/dream` | topics / observations 两层，自动捕获与整合 | `13-memory.md` |
| 项目规则 | `AGENTS.md` / `CLAUDE.md` | 全局 / 仓库 / 子目录层级 | `12-project-rules.md` |
| 技能 | `SKILL.md`、`/skills`、自动调用 | 渐进披露：广告 → `load_skill` → 资源 → 脚本 | `08-skills.md` |
| 插件 | marketplace、安装 / 启停 / 信任 | 插件可带技能、hooks、MCP | `09-plugins.md` |
| Hooks | 生命周期事件、阻断、HTTP | 工具前 / 后、会话开始 / 结束等 | `10-hooks.md` |
| MCP | stdio / HTTP / SSE、OAuth、运行时开关、子 agent 继承 | 工具命名、项目级配置 | `07-mcp-servers.md` |
| 子 agent / persona | `spawn_subagent`、内置 `general-purpose` / `explore` / `plan`、隔离、上下文继承 | 能力模式 read-only / read-write / execute / all；worktree 隔离 | `16-subagents.md` |
| 后台任务 | 后台命令、`/loop`、`monitor`、scheduler、Tasks 面板 | 周期任务、事件流、任务列表 | `20-background-tasks.md` |
| Plan 模式 | `plan.md`、`/plan`、`/view-plan`、审批 / 评论 | 限制编辑、状态持久化、可迭代 | `19-plan-mode.md` |
| 权限 | ask / auto-review / acceptEdits / plan / dontAsk / always-approve；allow / ask / deny 规则；记住授权 | `PreToolUse` hook 先行，deny 最高优先 | `22-permissions-and-safety.md` |
| 沙箱 | off / workspace / devbox / read-only / strict / minimal、自定义 | 文件与网络限制，平台差异 | `18-sandbox.md` |
| Dashboard | 多会话总览、派发、peek、搜索 | 状态分组、未读、pin | `23-dashboard.md` |
| 用量监控 | OpenTelemetry metrics / events | token、工具、会话维度 | `24-monitoring-usage.md` |
| 状态栏 | 自定义 status line | 命令输出、刷新间隔 | `25-status-line.md` |
| Headless / ACP | `grok -p`、JSON / streaming-json、`grok agent stdio/serve` | 脚本与 IDE 集成 | `14-headless-mode.md`、`15-agent-mode.md` |
| 工作流 / 深研 / 目标 | `/workflow`、`/workflows`、`/deep-research`、`/goal` | 多步编排、研究、目标模式 | `04-slash-commands.md` |
| 媒体生成 | `/imagine`、`/imagine-video` | 图像 / 视频 | `04-slash-commands.md` |
| Worktree / clone | `grok -w`、worktree create / apply / remove、`grok clone` | 隔离工作树与仓库克隆 | `17-sessions.md`、`27-grok-clone.md` |

## 4. Super agent 对标矩阵

图例：**需要** = 三条标准均满足；**可选** = 有价值但可延后；**不需要** = 角色不匹配。
归属：**MAF** = 引擎由 MAF 组件承担；**MAF+自研** = MAF 引擎 + Coax 产品层；**自研** = 无对应组件或语义不匹配。

### 4.1 上下文与会话

| 能力 | Grok 形态 | 判定 | 现状 | 补齐动作 | 归属 | 批次 |
|---|---|---|---|---|---|---|
| Cache 命中率 / 用量可见 | `/context` | 需要：成本必须可见 | 解析缺 `message_delta` 输入；Cache 行按 null 隐藏 | 补传输层合并、行常显、未知显示 – | MAF `UsageDetails` + 自研解析 / 面板 | B0 |
| 会话累计总 tokens 口径 | `/context` | 需要：数字不能自相矛盾 | 只计输入 | 改为输入 + 输出（ACP 口径） | 自研 | B0 |
| 自动上下文压缩 | `/compact` 自动触发 | 需要：全局会话长跑 | 硬裁剪 | MAF 压缩管线 + 自研摘要持久化 / 卡片 | MAF+自研 | B1 |
| 手动压缩 | `/compact` | 需要：用户可控 | 无 | `context.compact` 命令复用同一策略 | MAF+自研 | B1 |
| 状态型 `AgentSession` | 会话状态 | 需要：压缩与 P2 审批的前置 | 每回合传 null | 持有 `ChatClientAgentSession`，跨回合复用并持久化 | MAF `AgentSession` + 自研存储 | B0 |
| 历史保真（工具调用回放） | Grok 会话流 | 需要：模型要知道自己做过什么 | 只回放 prompt / reply | 落盘片段回放；压缩后由摘要承载旧工具证据 | 自研 | B1 |
| Plan 模式 | `/plan`、`plan.md`、审批 | 不需要：Super 只做编排，复杂实施由派发会话规划 | 无 | 不实现（2026-12-16 决定） | — | 不做 |
| 会话 fork / rewind / tree / export | `/fork`、`/rewind`、`/tree`、`/export` | 可选：Super 单会话，只有「新会话」 | 仅「新会话」 | P2 评估是否需要 fork / 导出 | 自研 | P2 |

### 4.2 工具、执行与安全

| 能力 | Grok 形态 | 判定 | 现状 | 补齐动作 | 归属 | 批次 |
|---|---|---|---|---|---|---|
| Coax 全量命令面 | 工具面 | 需要：产品已定「覆盖用户全部操作」 | 9 条 P0 免费命令 | 按命令面文档 P1 / P2 逐域登记 | 自研（复用 ViewModel） | B3 / B4 |
| 只读文件 / 搜索 | `read_file` / `list_dir` / `grep` | 需要 | 已实现，grep 由 ripgrep 驱动 | 保持；补边界与截断测试 | 自研（已有） | 已落地 |
| 网络搜索 | `web_search` / `web_fetch` | 需要：编排常要查外部信息 | 未实现（MCP `chatacp-tools/search` 已有） | 接现有 `WebSearch.RunAsync`，与 MCP 同实现 | 自研 | B0 |
| 工具审批 | 权限卡、记住授权 | 可选（P2）：目前基本不使用；等 P2 写操作真正落地再开 | 只有返回码，无卡 | 与 P2 授权域同批；默认只登记免费命令 | MAF+自研 | B3/P2 |
| 后台任务 / monitor | 后台命令、`/loop`、`monitor`、scheduler | 需要：长任务跟进 | 只有 TODO 监视与回报 | `BackgroundAgentsProvider` / `LoopAgent` + Coax 调度 | MAF+自研 | B5 |
| 子 agent / 并行 | `spawn_subagent` | 可选：派发 Grok 会话已是子 agent 形态 | `create_session` 已覆盖 | 先不引入第二套子 agent；P2 再评估 | 自研 | P2 |
| 沙箱 | profiles | 不需要 Super 自身：派发会话由 Grok ACP 负责 | 无 | 不实现 | 继承 | 不排期 |
| Hooks / 插件 | 生命周期 hook、marketplace | 不需要 Super 自身：宿主扩展面 | 无 | 不实现 | 自研 | 不排期 |

### 4.3 记忆、技能与可观测性

| 能力 | Grok 形态 | 判定 | 现状 | 补齐动作 | 归属 | 批次 |
|---|---|---|---|---|---|---|
| 文件记忆 | memory-v2 | 可选：压缩后仍要留长期事实 | 无 | `FileMemoryProvider` + `FileSystemAgentFileStore` | MAF | P2 |
| 历史语义记忆 | memory-v2 / `memory_search` | 可选：需要向量库与嵌入 | 无 | `ChatHistoryMemoryProvider` | MAF+自研 | P2 |
| 技能 | `SKILL.md` | 可选：Super 目前没有技能目录与 UI | 无 | `AgentSkillsProvider` + `AgentFileSkillsSource` | MAF+自研 | P2 |
| 评估 | 无用户入口 | 可选：用于回归与提示词质量 | 无 | `AgentEvaluationExtensions` / `EvalChecks` | MAF（测试用） | P2 |
| 用量监控 / OTel | OTel metrics / events | 可选：Coax 已有 Inspector | Inspector 日志 | 评估 `UsageAggregator` / `OpenTelemetryAgent` | MAF+自研 | P2 |
| Dashboard / 状态栏 | 多会话 Dashboard、status line | 不需要：Coax 已有工作区 / 会话 / 页头 | 已有 | 不实现 | 自研 | 不排期 |
| Headless / ACP | `-p`、`agent stdio` | 不需要：Super 是应用内会话 | 无 | 不实现 | 自研 | 不排期 |
| 媒体生成 | `/imagine` | 不需要：与编排职责无关 | 无 | 不实现 | 自研 | 不排期 |
| Worktree | `grok -w` | 可选：派发会话由用户或 Grok 决定 | 无 | P2 评估 | 自研 | P2 |

### 4.4 一句话结论

Super 真正需要的是「看得见成本、撑得住长会话、管得住写操作、覆盖得了 Coax、跟得住长任务」。
Grok 的编码工具链、插件、hooks、沙箱、Dashboard 由宿主或派发会话承担，不进入 Super 的实现面。

## 5. MAF 1.29.0 组件归属清单（实查）

### 5.1 组件清单与取舍（可复用 / 不采用）

| 组件 | 实查事实 | Super 用法 | 归属 |
|---|---|---|---|
| `AIFunctionFactory.Create` | 现网已在用（14 个工具） | 继续包装 Coax 工具方法 | MAF |
| `UsageContent` / `UsageDetails` | `InputTokenCount` / `OutputTokenCount` / `CachedInputTokenCount` / `AdditionalCounts` | 用量承载；wire 解析仍自研 | MAF 数据结构 |
| `UsageAggregator` / `UsageAggregationExtensions` | 聚合用量 | P2 评估 Inspector 汇总 | MAF（可选） |
| `CompactionProvider` | `AIContextProvider`；构造 `(strategy, stateKey, loggerFactory)`；`CompactAsync(strategy, messages, logger, ct)` 支持管线外 ad-hoc 压缩 | 注册进 `ChatClientAgentOptions.AIContextProviders`；回合后 ad-hoc 压缩取结果 | MAF 引擎 |
| `ContextWindowCompactionStrategy` | `(maxContextWindowTokens, maxOutputTokens, toolEvictionThreshold=0.5, truncationThreshold=0.8)`；输入预算 = 窗口 − 输出 | 作为保底截断；不产生摘要 | MAF |
| `SummarizationCompactionStrategy` | `(IChatClient, trigger, minimumPreservedGroups, prompt, target)`；用 LLM 摘要旧组，摘要作为 `Summary` 组替换原文 | 生成摘要；需要可信的摘要客户端 | MAF |
| `SlidingWindowCompactionStrategy` | `(trigger, minimumPreservedTurns, target)`；按用户回合删最旧 | 回合维度保底，不产生摘要 | MAF |
| `TruncationCompactionStrategy` | `(trigger, minimumPreservedGroups, target)`；删最旧非 system 组，保持工具调用 / 结果成组 | 硬上限 | MAF |
| `ToolResultCompactionStrategy` | 把旧工具组折叠成 YAML 风格摘要消息 | 可先于摘要使用，成本低 | MAF |
| `PipelineCompactionStrategy` | 顺序执行多个策略 | 组合「工具折叠 → 摘要 → 截断」 | MAF |
| `CompactionTriggers` | `TokensExceed` / `TurnsExceed` / `MessagesExceed` / `GroupsExceed` / `HasToolCalls` / `All` / `Any` / `Always` / `Never` | 触发与目标条件 | MAF |
| `AgentSession` / `ChatClientAgentSession` | 携带状态包；`Serialize` / `Deserialize` | Super 每会话持有并持久化 | MAF 状态 + 自研存储 |
| `InMemoryAgentSessionStore` / `DelegatingAgentSessionStore` | 会话状态存取抽象 | 可参考，不替换产品 schema | MAF（可选） |
| `ToolApprovalAgent` | 中间件；`ToolApprovalRule` 支持工具级 / 工具+参数级「别再问」；审批请求可排队逐个呈现 | P2：授权域命令面落地时再包装 Super agent 并接权限卡；当前不启用 | MAF 中间件（P2） |
| `ApprovalRequiredAIFunction` / `ToolApprovalRequestContent` / `AlwaysApproveToolApprovalResponseContent` | 标记需审批工具、请求 / 响应内容、记住授权 | 工具入口统一标记；响应映射到「本轮授权」 | MAF + 自研 UI |
| `AgentModeProvider` | `AIContextProvider`；默认 `plan` / `execute`；工具 `mode_set` / `mode_get`；状态在 session | 不采用（2026-12-16 决定：Plan/Execute 不做） | 不采用 |
| `LoopAgent` | 包装 agent；`LoopEvaluator` 决定是否重跑；`MaxIterations` 安全上限；遇审批请求中断 | 「继续直到完成」；回报后自动继续可评估替换 | MAF |
| `TodoCompletionLoopEvaluator` / `CompletionMarkerLoopEvaluator` / `AIJudgeLoopEvaluator` / `DelegateLoopEvaluator` | 现成循环终止条件 | 与 `LoopAgent` 组合 | MAF |
| `BackgroundAgentsProvider` | 一组命名 `AIAgent`；工具 `background_agents_start_task` / `wait_for_first_completion` / `get_task_results` / `get_all_tasks` / `continue_task` / `clear_completed_task`；需 `ReleaseSessionAsync` | P2 并行分析；主链路仍用派发 Grok 会话 | MAF |
| `FileMemoryProvider` + `FileSystemAgentFileStore` | 工具 `file_memory_write` / `read` / `delete` / `ls` / `grep` / `replace` / `replace_lines`；flat namespace | P2 长期事实 | MAF |
| `ChatHistoryMemoryProvider` + `VectorStore` | 语义检索历史；可自动注入或按需工具；有 PII / 注入风险 | P2；需要向量库 | MAF + 自研配置 |
| `AgentSkillsProvider` + `AgentFileSkillsSource` | 渐进披露；`load_skill` / `read_skill_resource` / `run_skill_script`；脚本需信任 | P2；接 Coax 技能目录 | MAF + 自研 |
| `FileAccessProvider` | 读 / 写 / 删 / 列 / grep / 替换；默认全部需审批；可只读 | 可作为文件写 P2 的引擎；当前只读自研已够 | MAF（可选） |
| `OpenTelemetryAgent` / `DeferredOpenTelemetryChatClient` | OTel 语义约定 | P2 评估 | MAF（可选） |
| `LoggingAgent` / `ReplacingRedactor` | 日志与脱敏 | 可复用到 Inspector | MAF（可选） |
| `AgentEvaluationExtensions` / `EvalChecks` / `FunctionEvaluator` | 跑查询、评分、期望工具调用 | 单测 / 回归 | MAF（测试用） |
| `HarnessAgent` / `HarnessAgentOptions` | 一站式装配：压缩、文件记忆、文件访问、托管搜索、TODO、模式、技能、OTel、后台 agent、审批 | **不采用**：默认带 OTel / skills / TodoProvider / hosted web search，与 Coax 语义冲突；只借核心组件 | 不采用 |

### 5.2 必须自行实现

| 能力 | 为什么不能直接用 MAF |
|---|---|
| Anthropic Messages `IChatClient` | `Microsoft.Agents.AI.Anthropic` 在 NativeAOT 下反射序列化被禁用，发布产物运行即抛；现网自研客户端已 AOT 安全 |
| 会话 schema / 持久化 | MAF `AgentSessionStore` 只存 agent 状态；Coax 需要 `turns`、`segments`、`usage`、`compactions`、UI 回放 |
| 压缩卡与摘要持久化 | MAF 压缩是「调用前改写消息列表」的运行时行为；产品级检查点、卡片、恢复顺序需要自研 |
| Coax 命令面 | 工作区 / 会话 / 视图 / 终端 / 文件 / SCM / Automation / 工作流 / TODO / 设置都是 Coax 产品语义；MAF 无对应组件 |
| 权限「本轮授权」范围 | MAF 规则是会话级「别再问」；Coax 的授权只在活动回合内有效，需自研生命周期 |
| TODO NeedsYou 监视 / 派发回报 / 自动继续链 | 依赖 Coax 会话与注意力中心；MAF 无对应产品语义 |
| Anthropic SSE 增量 | 现网已自研（工作区未提交改动）；MAF 只消费 `IChatClient` 流 |
| 网络搜索 | MAF `HostedWebSearchTool` 依赖服务端托管搜索；Coax 用 DeepSeek Search API（`Services/WebSearch.cs`） |
| 文件只读工具 | 现网已有工作区根校验、符号链接校验、ripgrep 引擎；换 `FileAccessProvider` 会丢掉这些语义 |
| 子 agent 生命周期 / worktree | 派发的 Grok ACP 会话由 Coax 管理；MAF 后台 agent 是进程内 `AIAgent`，语义不同 |
| Hooks / 插件 / 沙箱 | 宿主扩展与 Grok ACP 能力，Super 不需要也不应重造 |

### 5.3 接入前置改造（B0）

1. `SuperagentClientFactory.CreateAgent` 增加 `ChatClientAgentOptions` 重载：
   `ChatOptions`（tools / instructions）、`AIContextProviders`、`UseProvidedChatClientAsIs = false`。
2. `SuperagentSession` 持有 `ChatClientAgentSession`（或 MAF `AgentSession`），每次
   `RunStreamingAsync(messages, session, options, ct)`；回合结束 / 应用退出时序列化。
3. 持久化时把 agent session 状态与 `turns` 分文件或分字段保存；schema 升到 v3 时一并迁移。
4. 先做一个最小探针：注册空 `CompactionProvider`（`CompactionTriggers.Never`），
   确认消息仍按原样到达客户端，再上真实压缩。

## 6. 分批补齐计划

### B0：用量可见与状态底座（第一批，先做）

- 传输层：`message_start.message.usage` 与 `message_delta.usage` 全字段合并，后到的非空值优先；
  `input_tokens` / `output_tokens` / `cache_read_input_tokens` / `cache_creation_input_tokens`
  与兼容别名统一走同一读取函数。
- 会话层：`CaptureUsage` 区分「未上报」与「0」；`ContextUsage` / `ContextSessionUsage` 的 Cache 字段可空。
- 展示层：`HasTurn` 时固定渲染 Cache 行，未知显示 `–`；会话累计同理；总 tokens 改为输入 + 输出。
- 状态底座：`AgentSession` 持有、传递、序列化；`ChatClientAgentOptions` 重载。
- `web_search` 直接工具：复用 `WebSearch.RunAsync`，未配置 apiKey 时不广告。
- 验收：`AnthropicMessagesChatClientTests` 覆盖「`message_start` 输入 0 + `message_delta` 输入 84」；
  `ContextUsagePanelTests` 三态；`context-panel` 探针 Super 分支；`build.ps1 -Dev -Fast` 0/0。

### B1：自动上下文压缩（第二批）

- 策略：`PipelineCompactionStrategy` 组合 `ToolResultCompactionStrategy` → `SummarizationCompactionStrategy`
  → `TruncationCompactionStrategy`；阈值由 `_model.ContextWindow - _model.MaxOutputTokens` 计算。
- 触发：回合收尾后 `prompt tokens >= 70%` 输入预算且可压缩回合 >= 4；发送前估算 >= 90% 同步压缩一次。
- 摘要持久化：`session.json` schema v3 `compactions` 数组；恢复时注入最新摘要。
- 会话流：复用 `CompactionRow`，插入摘要边界；恢复按同一位置回放。
- 手动：`context.compact` 命令与 `/compact` 同义。
- 验收：单测（触发 / 不触发、保留最近 2 回合、摘要注入、恢复、失败退避、新会话丢弃）；
  `probe.ps1 shot superagent -Full` 断言压缩卡与 `Rows`。

### B2：P1 免费命令面（第三批）

- 会话：切换 / 关闭 / 重命名 / 固定 / 删除 / 恢复历史。
- Automation：编辑 / 删除 / 启停 / 立即运行 / 校验。
- 工作流：列表 / 运行 / 等待 / 停止 / 新建 / 导入 / 导出 / 重命名 / 删除。
- TODO：编辑 / 删除 / 暂停 / 恢复 / 重试 / 取消 / 上下移动 / 打开页面。
- 聊天：编辑 / 重放 / 复制 / 保留 / 撤销 / diff。
- 验收：每条命令的参数校验、目标不存在、UI 线程封送、审计脱敏。

### B3：P2 授权域命令面与工具审批（第四批，按需）

- 工作区管理、视图导航、终端读 / 执行、文件写、SCM 写、设置修改。
- 每条先确认对应 ViewModel 方法可无副作用调用；找不到入口的不登记。
- 工具审批降级到本批：`ToolApprovalAgent` + 自研「允许本轮 / 拒绝」；授权只在活动回合有效；
  自动继续轮直接拒绝。当前基本不使用，默认不启用，待授权域真正落地再开。
- 验收：审批范围测试（新回合失效、自动轮拒绝）；权限卡逐条走通；破坏性命令单独列明；
  执行前回读目标存在。

### B4：后台任务与循环（可选，视用户需求）

- `LoopAgent` + `TodoCompletionLoopEvaluator`：Super 在收到回报后继续推进，直到 TODO 完成或达到上限。
- `BackgroundAgentsProvider`：仅在需要「多个 Super 并行分析」时引入；子 agent 仍用命名 `AIAgent`。
- Coax 侧复用现有 Automation / TODO 调度，不新增第二套定时器。
- 验收：上限、取消、进程退出、费用保护。

### B5：记忆、技能、评估（可选）

- `FileMemoryProvider`：跨会话事实；目录纳入 Coax 配置与隐私说明。
- `ChatHistoryMemoryProvider`：需要向量库；先做技术验证再决定。
- `AgentSkillsProvider`：接 Coax 技能目录与 UI；脚本执行需审批。
- `AgentEvaluationExtensions`：作为提示词与工具面的回归工具，不进产品 UI。

## 7. 需求 A：用量解析与展示（B0 详细设计）

### 7.1 传输层（`Services/Superagent/AnthropicMessagesChatClient.cs`）

- 流式：`message_start.message.usage` 与 `message_delta.usage` 都参与合并，**后到的非空值优先**；
  四个字段同一规则。当前 `message_delta` 只读 `output_tokens`（`:250-257`），需补
  `input_tokens` / `cache_read_input_tokens` / `cache_creation_input_tokens`。
- 兼容字段族：`inputTokens`、`outputTokens`、`cache_read_input_tokens`、`cacheReadInputTokens`、
  `cache_read_tokens`、`cache_creation_input_tokens`、`prompt_tokens_details.cached_tokens`、
  `input_tokens_details.cached_tokens`。空值保持 `null`，显式 0 保持 0。
- 非流式 `MapResponse` 用同一读取函数。
- `finishReason` 仍挂在最后一个 `UsageContent` 上；空流与错误路径不变。

### 7.2 会话累计（`Services/Superagent/SuperagentSession.cs`）

- `CaptureUsage` 不再把 `null` 折成 0：`_turnCached` / `_sessionCached` 用可空累加器或
  `long + bool known`；未上报时快照给 `null`。
- `ContextUsage.CachedReadTokens` / `ContextSessionUsage.CachedReadTokens` 未上报为 null；
  显式 0 为 0；按模型的桶同样处理。
- 本回合 / 会话累计的输入继续取 `input + cached + creation`（Anthropic 的 `input_tokens` 不含缓存）。
- `TotalTokens` 改为输入 + 输出；`ContextUsage` 与 `ContextSessionUsage` 同步。

### 7.3 展示层（`Services/ContextUsagePanel.cs`）

- 回合用量区：`HasTurn` 时固定渲染「Cache 命中率」行；文本 `Rate(turnCache) ?? "–"`。
- 会话累计区：`HasSession` 时固定渲染；未知时 `–`。
- 输入行为 0 时也要有 Cache 行（显示 `–`，不显示 `0.0%`）。
- 「网关未上报」提示默认放同一行右侧小字；若用户希望更干净，可只留 `–`（见 §11 问题 1）。

### 7.4 测试

- `AnthropicMessagesChatClientTests`：`message_start` 全 0 + `message_delta` 输入 84；
  缓存字段三种别名；未上报时 `CachedInputTokenCount is null`；显式 0 保持 0。
- `ContextUsagePanelTests`：有缓存 → `12.3%`；显式 0 → `0.0%`；未上报 → `–` 且行可见。
- `SuperagentSessionTests`：cached 的 known / unknown 两种落盘与恢复；总 tokens 口径。
- 探针：`MainWindow.ContextPanelProbe` 注入 Super 形状用量三态，断言面板文本。

## 8. 需求 B：自动上下文压缩（B1 详细设计）

### 8.1 总体方案：MAF 引擎 + 自研产品层

| 层 | 归属 | 说明 |
|---|---|---|
| 触发条件 / 策略 / 分组原子性 | MAF | `CompactionTriggers` + `CompactionStrategy`；工具调用与结果成组，不会拆散 |
| 摘要生成 | MAF | `SummarizationCompactionStrategy` 调 `IChatClient`；提示词可自定义 |
| 模型侧压缩 | MAF | `CompactionProvider` 注册为 `AIContextProvider`，调用前改写消息列表 |
| 摘要持久化 / schema v3 | 自研 | MAF 不提供产品级检查点；`session.json` 新增 `compactions` |
| 压缩卡 / 恢复回放 | 自研 | 复用 `CompactionRow`；按摘要边界插入 |
| 手动 `/compact` | 自研命令 + MAF | 调同一策略；命令面登记 |

**不建议**照搬 Grok ACP 的 `auto_compact_completed` + `CompactionCheckpoint`：那套链路由 Grok agent
产生事件并落盘摘要，Super 不走 Grok ACP，无法复用其 wire 与检查点语义。

### 8.2 触发条件

| 时机 | 条件 | 行为 |
|---|---|---|
| 回合收尾后 | 最后一次模型调用 `input + cached + creation >= 70% × 输入预算`，且可压缩回合 >= 4 | 后台压缩，不阻塞下一轮输入 |
| 发送前 | 估算 `BuildMessages()` + 新输入 >= 90% × 输入预算 | 同步压缩一次再发送，状态条显示「正在压缩上下文…」 |
| 失败后 | 连续失败 >= 2 | 冷却 3 个回合 / 10 分钟后再试，只写 Inspector 日志 |

输入预算 = `SuperagentModel.ContextWindow - MaxOutputTokens`；窗口缺失时回落
`ContextBudget.DefaultContextWindowTokens`。不允许在回合进行中改写 `_history`。

### 8.3 策略组合

推荐：

```
ToolResultCompactionStrategy(TokensExceed(0.5 * budget), minGroups)
→ SummarizationCompactionStrategy(chatClient, TokensExceed(0.7 * budget), minGroups, prompt, TokensBelow(0.4 * budget))
→ TruncationCompactionStrategy(TokensExceed(0.9 * budget), minGroups)
```

- `minGroups` 以「最近 2 个回合对应的 group 数」为下限；实现时先构造 `CompactionMessageIndex`
  读取 `TurnIndex` 再折算，避免把 group 当回合。
- 摘要输入 = 上一次摘要（若有）+ 待压缩回合的 `Prompt` / `Reply` / 工具名与输出（每条工具输出截 2,000 字符）。
- 摘要提示词固定四段：任务与目标 / 关键决定 / 工具与结果 / 未完成与风险。
- 摘要调用走当前 Super 模型与 `IChatClient`（非流式，`Tools = null`，`MaxOutputTokens = 800`）；
  不新增配置项。摘要文本上限 4,000 字符，超长截断并记日志。
- 安全：摘要会成为后续 system / assistant 上下文，等同信任摘要服务；只指向与主模型同等可信的端点。

### 8.4 历史与持久化

- `_turns` 仍保留被压缩的回合（会话流可回放），`_history` 改为摘要 + 最近回合：
  `BuildMessages()` = 基础 system 提示 + `[上下文摘要]` system 消息 + 摘要边界之后的回合 + 新输入。
- `session.json` 升到 schema v3，新增顶层 `compactions`：

```json
{"at":"...","summary":"...","fromAt":"...","toAt":"...",
 "tokensBefore":312000,"tokensAfter":42000,"model":"...","elapsedMs":5100}
```

- 恢复时读最新摘要注入；压缩卡按 `at` 顺序回放。
- `TrimTurns` 只按预算裁旧回合；摘要独立数组，保留最近 10 条。
- 「新会话」清空摘要与 `compactions`；在途压缩用 `_conversationEpoch` 丢弃结果。
- 取消（停止键）只取消当前回合，不取消后台压缩；切模型后下一次压缩用新模型。
- 工具调用 / 结果的保真：压缩前把 `segments` 中的工具名与输出纳入摘要输入；恢复后 `_history`
  至少保留摘要与最近回合的文本，工具原文不重复注入（避免上下文膨胀）。

### 8.5 压缩卡

- 复用 `CompactionRow`（`Rows.cs:3256`，模板 `App.axaml:668`）：`pending: false`、`Summary`、
  `TokensBefore`、`TokensAfter`、`ElapsedMs`；`MemoryPath = null`，「在右栏查看」自然隐藏。
- 压缩进行中不插 pending 卡；完成后插入在摘要边界处。
- 恢复时按同一位置回放，保证刷新前后卡片位置一致。

### 8.6 测试与取证

- 单测：阈值触发 / 不触发、保留最近 2 回合、摘要注入顺序（system → summary → 最近回合）、
  刷新恢复（摘要 + 压缩卡 + 未压缩回合）、失败退避、新会话丢弃、`TrimTurns` 与摘要边界共存。
- 探针：`superagent` 场景的 mock 客户端返回固定用量，使第二次回合触发压缩；
  断言 `CompactionRow` 存在、`BuildMessages()` 里旧回合消失、刷新后仍在。
- 兼容：schema v2 读取保持可用（没有 `compactions` 就按空数组）。

## 9. 测试、探针与 AOT

| 层 | 命令 | 覆盖 |
|---|---|---|
| 编译 | `pwsh -File build.ps1 -Dev -Fast` | B0–B2 每批 |
| 单测 | `dotnet test desktop/Coax.Desktop.Tests/Coax.Desktop.Tests.csproj --filter FullyQualifiedName~Superagent`；`ContextUsagePanelTests` 单独过滤 | 用量 / 压缩 / 命令面 |
| 用量面板 | `pwsh -File scripts/agent/probe.ps1 shot context-panel -Full` | Super 三态、行可见 |
| Super 主链路 | `pwsh -File scripts/agent/probe.ps1 shot superagent -Full` | 工具面、压缩卡、恢复 |
| TODO 绑定 | `pwsh -File scripts/agent/probe.ps1 shot todo-bound` | 认领 / 回收不回退 |
| 主面板路由 | `pwsh -File scripts/agent/probe.ps1 shot mainpanel` | 页面路由不回归 |
| AOT | `pwsh -File desktop/publish-aot.ps1 -SkipMockAgent -SkipSpike` | 压缩组件；审批组件留到 P2 |

AOT 说明：MAF 核心包与 Harness 曾在 1.29.0 做过 AOT 探针（工具回合、流式外的核心路径通过），
但 `CompactionProvider` 的 AOT 表现**本会话未验证**；B1 收尾必须补一次发布，不能沿用旧结论。
`ToolApprovalAgent` 留到 P2 再验。

## 10. 风险

| 风险 | 缓解 |
|---|---|
| MAF 压缩产物不可识别 / 不可持久化 | B0 最小探针先验证 `CompactionProvider.CompactAsync` 返回的消息结构；若摘要不可识别，退回「MAF 引擎 + 自研摘要」混合 |
| `CompactionProvider` 与手工消息列表不兼容 | 同上探针；必要时改用 `ChatHistoryProvider` 托管历史 |
| 摘要注入造成间接提示注入 | 摘要只指向可信端点；提示词固定；摘要长度上限；不把外部搜索结果直接当摘要 |
| 压缩阈值误判导致频繁压缩 | 70% / 90% 双阈值；失败冷却；压缩次数与耗时进 Inspector |
| 回合中压缩破坏工具循环 | 只在回合收尾 / 发送前压缩；`_history` 不在工具循环内改写 |
| `AgentSession` 序列化破坏旧 schema | schema v3 迁移；v2 读取兼容；单测覆盖 |
| 审批规则跨会话残留 | 授权只在活动回合有效；回合结束 / 用户新输入 / 退出即失效；自动轮直接拒绝 |
| MAF 组件 AOT 缺口 | B1 收尾跑 `publish-aot.ps1`；有 IL 警告即回退自研；审批组件 P2 再验 |
| 全量命令面膨胀 | 按域分批登记与验收；未登记命令不暴露 |
| 摘要成本 | 摘要调用非流式、`MaxOutputTokens = 800`；只在触发时调用；失败不重试 |

## 11. 未验证与待确认

### 11.1 未验证（本轮没有跑代码）

- `CompactionProvider` 在「手工传 messages + 无 `ChatHistoryProvider`」下是否按预期压缩；未跑探针。
- `CompactionProvider.CompactAsync` 返回的消息中，摘要消息能否稳定识别（`CompactionGroupKind.Summary`）；
  未读实现、未跑探针。
- `ToolApprovalAgent` / `BackgroundAgentsProvider` 在 Coax AOT 口径下的表现；P2 再验证。
- 本机网关未来是否透出 `cache_read_input_tokens`；当前 SSE / JSON 都没有，不能伪造 0%。
- `SuperagentSession` 现有 SSE 改动在真实网关下的逐字流式效果；工作区改动未在本轮验收。

### 11.2 待确认（代码落地前）

1. Cache 未上报时显示 `–（网关未上报）` 还是只显示 `–`？推荐前者，信息更明确。
2. 会话累计总 tokens 是否同批改为输入 + 输出？推荐是，避免面板自相矛盾。
3. 压缩阈值 70% / 90%、保留最近 2 回合，是否符合预期？
4. 压缩完成后的 UI：复用橙色 `CompactionRow`（推荐）还是只留一行系统提示？
5. 摘要调用使用当前 Super 模型（推荐，不新增配置）还是允许 `superagent.compactionModel`？
6. 摘要落点：`session.json` 的 `compactions` 数组（推荐）还是单独文件？
7. B3 的授权域与工具审批是否进入当前范围？默认只做 B0–B2（用量、压缩、免费命令面）；B3 按需，B4/B5 另批。


## 12. 落地与验收（2026-12-16）

### 12.1 B0 用量可见

- 传输层：`AnthropicMessagesChatClient` 在 `message_start` / `message_delta` / 非流式三条路径合并 `input_tokens`、`output_tokens`、`cache_read_input_tokens`、`cache_creation_input_tokens`，后到的非空值优先。
- 展示层：`ContextUsagePanel` 有回合用量时固定渲染 Cache 行，网关未上报显示 `–`；会话累计同口径。
- 验收：`AnthropicMessagesChatClientTests`、`ContextUsagePanelTests` 通过；`superagent` 探针 SA2b 覆盖模型目录与命令面。

### 12.2 B1 自动上下文压缩

- 引擎：`PipelineCompactionStrategy`（工具结果折叠 → MAF 摘要 → 截断），预算 = `ContextWindow − MaxOutputTokens`；发送前 ≥90% 同步压缩，回合收尾 ≥70% 后台压缩，失败两次冷却 3 回合 / 10 分钟。
- 产品层：`SuperagentCompaction` 落 `session.json`（schema v3）；`CompactionRow` 插入摘要边界；`BuildMessages` = system → 最新摘要 → 边界后回合；手动入口 `context.compact`。
- 验收：`SuperagentCompactionTests` 4 例通过（摘要落库 + 压缩卡、重启恢复、无早期回合拒绝、失败不留摘要）；`probe.ps1 shot superagent -Full` → 19/19、EXIT 0（`artifacts/probe-superagent-r6`，SA10 `turns=3 card=True stored=True`）。

### 12.3 B2 免费命令面

注册表 51 条命令，分域：workspace 1 / session 11 / automation 8 / workflow 10 / todo 10 / chat 10 / context 1。
`SuperagentCommandSurfaceTests` 覆盖新增 7 条命令的登记与参数契约。

### 12.4 后续期与不做

- B3（P2 授权域、工具审批）、B4（后台任务 / Loop）、B5（文件记忆 / 技能 / 评估）：记入 BACKLOG §2.12，按需再开。
- Plan/Execute、沙箱、Hooks、Dashboard、Headless、媒体生成：BACKLOG §4 not-planned。

## 13. Prompt cache 前缀对齐（2026-12-17）

### 13.1 现象与口径

真实 Super 会话（`%LOCALAPPDATA%\Coax\superagent\session.json`）第 1 轮输入 2,311,729 / 命中 2,138,368（92.5%），
第 2 轮 1,071,200 / 877,824（81.9%）。同机 Grok Build（`~/.grok/logs/unified.jsonl`）单次调用 94.5%–99.6%，
跨回合首个调用 98.5%。口径均为 `cache_read_input_tokens / (input_tokens + cache_read_input_tokens)`。

### 13.2 根因

1. **每轮重放整段历史 + MAF 默认历史提供者再前置一次。** `ChatClientAgentSession` 已持有历史，
   `LoadChatHistoryAsync` 会把存储历史前置到传入的 messages；`BuildMessages` 又按 `_turns` 全量重建，
   system 与正文每轮各多一份，前缀从第 0 个 token 起变化。
2. **system 混入实时环境快照。** 工作区清单与搜索状态每轮重新拼接，system 不稳定。
3. **工具结果二次转义。** MAF 把函数返回的 `string` 包成 `JsonElement(String)`，
   `GetRawText()` 产出 `"\"{\\\"ok\\\":true...\""`，模型侧多一层引号与反斜杠。
4. **中文结果按 `\uXXXX` 输出。** 工具结果直接进上下文，默认序列化器把每个非 ASCII 字符膨胀成 6 个字符。
5. **请求没有显式 `cache_control`。** Anthropic Messages 需要 content block 断点；缺失时只能依赖网关自动缓存。

### 13.3 修复

- `SuperagentSession`：新增 `_sessionNeedsSeed`。首轮 / 压缩后 / 换模型时用 `BuildMessages` 完整播种一次，
  之后每轮只送新消息（`BuildDeltaMessages`）。system 只保留身份、工具清单与硬约束；
  工作区清单与搜索可用性移到用户消息尾部的环境快照，内容未变化时不再重复附加（`_sentEnvironmentSnapshot`）。
  压缩成功后清空 `_agentSession` 并要求重新播种；发送前压缩估算改用「上次调用 prompt + 本轮新增消息」。
- `AnthropicMessagesChatClient`：`system` 改为 text block 并挂 `cache_control: ephemeral`；
  最后一条消息的最后一个 content block 也挂断点（回合内工具循环与下一回合都能复用前缀）。
  `ResultText` 对 `JsonValueKind.String` 取 `GetString()`，去掉二次转义。
- `SuperagentTools`：工具结果与 `ok / fail` 信封统一用 `UnsafeRelaxedJsonEscaping`，中文按原字符输出。

### 13.4 假 Provider 对照测试

假 Provider 先按官方桥（`Old/official_anthropic.py` + `Old/official_body.py`）把 Anthropic 请求改写成
OpenAI chat / Kuaishou 固定字段体，再做前缀缓存模拟：

- 丢弃桥不消费的字段：`metadata`、`top_k`、未知 message/tool 字段；`cache_control` 提升到 message 级；
- 固定 `mode=agent`、`sessionId/chatId=cli-default-*`、`round=0`、默认 `temperature=1`、默认 thinking 10k；
- 强制 `tool_choice` 直接 400（与桥一致）；
- 缓存前缀按真实 prompt 顺序 tools → system → messages → 生成参数拼装，剔除 `cache_control` 指令。

`SuperagentGrokCacheParityTests` 两端各跑 16 个预热回合，再测量 3 个回合（每回合一次 `read_file` 工具循环）。
命中率只读 Provider 自己的计数：`Σcached / Σprompt`，与 Grok Build 的
`cached_prompt_tokens / prompt_tokens` 同义；不引用客户端二次换算。结果为：

| 端 | 测量请求 | Provider prompt | Provider cached | 命中率 |
|---|---|---|---|---|
| Grok Build（grok 1.0.112，`-c` 续会话） | 6 | 260,058 | 211,106 | 81.18% |
| Super agent | 6 | 194,105 | 185,348 | 99.85% |

桥的 `/v1/messages` 实测日志（2026-12-17，`pt=21062, cached=32768`）确认 `input_tokens` 是未命中部分，
`cache_read_input_tokens` 是命中部分，二者之和为完整 prompt；假 Provider 的 Anthropic 门面按同一口径返回，
测试同时断言 `facade input + cached == provider prompt`。

新增 `FakeAnthropicBridgeTests` 3 例：未知字段丢弃、强制 `tool_choice` 拒绝、`cache_control` 不参与前缀。
不依赖 Grok 的回归用例继续保留：`Later_Turns_Send_Only_New_Messages_And_A_Stable_System_Prompt` 断言第二轮
system 只出现一次且不含工作区清单；`Restored_Session_Keeps_The_System_Prompt_Once` 覆盖重启恢复。
`Superagent` 过滤单测 174/174 通过；桌面端全量 633/633；测试工程 0 warning / 0 error。
Grok 每个 `-p` 是新进程，回合首个请求需要重建会话，命中率自然低于回合内后续调用（约 58–66% 对 99.9%）；
真实长会话区间以 13.1 的日志为准。

### 13.5 限制

- 假 Provider 的 token 折算为 4 字符 ≈ 1 token、缓存按字节前缀而非真实 token 块对齐，只用于两端同一口径的对比；
  数值不能当作真实网关的绝对命中率。
- 桥翻译覆盖请求字段与 usage 口径；上游模型行为、限流与真实缓存 TTL 未模拟。
- 本轮未对真实第三方端点复测；上线后以日志中的 cache 字段复核。

## 14. 压缩前后、命中率差距归因与真实端点短测（2026-12-17）

### 14.1 长会话压缩前后的缓存命中率（假 Provider，3 次）

模型窗口 40K、max output 512；每轮 15K 字符预热把上下文推到 90% 阈值，压缩后只发短回合。
`SuperagentCompactionCacheTests` 连跑 3 次，结果：

| 次数 | 压缩前 | 重播种首调 | 同轮第二次 | 压缩稳定后 |
|---|---|---|---|---|
| 1 | 94.65% | 16.65% | 99.42% | 99.53% |
| 2 | 94.01% | 16.65% | 99.42% | 99.53% |
| 3 | 94.01% | 16.65% | 99.42% | 99.53% |

压缩链路在小窗口下会排队两次（后台压缩 + 发送前压缩），每次重播种都只剩 system/tools 前缀；
同一回合的第二次调用立即恢复到 99.4%，压缩队列稳定后的短回合为 99.5%。
测试断言：重播种低于压缩前 20 个百分点、同轮第二次与稳定后均高于 95%。

### 14.2 为什么 Super 99.85% 远高于 Grok 81.18%

对 Grok 每回合首个请求与上一回合最后一条请求做逐字符比对，首个分歧点固定在旧工具结果：

```
lcp=108186/173334
prev: …</user_query>"}]|assistant|[]|tool|[{"type":"text","text":"1→first line\nsecond line\n"}]|…
cur : …</user_query>"}]|assistant|[]|tool|[{"type":"text","text":"[Tool result omitted — too old]"}]|…
```

- Grok 每个 `-p` 是新进程；重建会话时把旧工具结果替换为 `[Tool result omitted — too old]`，
  因此回合首个请求只能复用替换点之前的前缀（58–66%）。同回合第二次调用使用进程内的完整历史，命中 99.9%。
- Super 单进程、增量发送；旧工具结果不改写，只有显式压缩才重播种（14.1 的 16.65%），
  所以每个回合都能复用约 99.8% 的前缀。
- 这是 Grok 的上下文收敛策略（用旧工具结果换上下文空间），不是缓存实现差异；
  Grok 的工具表（24 个）与 system 也更大，替换点更靠前。

### 14.3 真实端点短测（MyFlicker bridge 17889）

`RealProviderCacheComparisonTests` 默认跳过，`COAX_REAL_CACHE_TEST=1` 才跑；2 个回合，每回合一次 read_file。
用量取两端从 SSE 归一化的 Provider 数据：prompt 是完整 prompt，cached 是命中子集。

| 模型 | 端 | 调用 | prompt | cached | 命中率 |
|---|---|---|---|---|---|
| DeepSeek-V4 Flash 0731 | Grok Build | 5 | 84,757 | 73,472 | 86.69% |
| DeepSeek-V4 Flash 0731 | Super agent | 4 | 10,536 | 9,728 | 92.33% |
| DeepSeek-V4.1 Flash Public | Grok Build | 4 | 65,306 | 54,528 | 83.50% |
| DeepSeek-V4.1 Flash Public | Super agent | 4 | 10,086 | 9,216 | 91.37% |

- 0731 首次跑遇到桥的流式 502（`stream_error status=502`），重试后正常；桥 access log 只对非流式请求写 usage 行，
  流式测量以客户端侧归一化用量为准（Super `TurnUsage.Session`、Grok 临时 `GROK_HOME` 的 `unified.jsonl`）。
- 短测只有 2 个回合，首调冷启动权重大；Super 的 system / 工具面更小，prompt 总量约为 Grok 的 1/8–1/6，
  命中率不能直接外推到长会话。模型可用 `COAX_REAL_MODEL_ID` / `COAX_REAL_GROK_KEY` 覆盖。
