# Cursor 多 agent 工作模式对比 COAX 主从工作区（Master-Worker）TODO（2027-01-01）

> 状态：**调研与对比 TODO（未实施）**。只读分析 `D:\Programs\cursor` 既有安装产物与 COAX 当前源码，未修改二者，仅在 `dev1` 提交本文档。
> 任务来源（用户原话）：「安装官方 REA skill（github.com/morluto/rea，按其官方指引安装），并使用它分析 D:\Programs\cursor 中的多 agent 工作模式；结合 COAX 当前 Master-Worker 模式做对比，提炼可参考或可改进之处。」
> 关联文档：`docs/design/done/2027-01-01-git-worktree-task-routing-todo.md`（COAX 主从工作区设计与 P0 实施记录）。

## 0. 合同（5 行）

- **目标**：以 REA 与其可复核的静态证据为主，梳理 Cursor 桌面端（3.37.9）中与多 agent 协作、执行环境隔离、工作树生命周期相关的可观察设计；与 COAX 当前 Master-Worker 实现逐维对比，给出按价值/成本排序的可借鉴项。
- **非目标**：不修改 `D:\Programs\cursor` 原文件，不修改 COAX 源码，不修改 `docs/design/README.md`，不提交任何解包/反编译产物或大体积 bundle，不做 Cursor 运行时行为验证，不 push/rebase/merge。
- **验收证据**：每项结论给出产物的文件与位置（行:列或字节偏移）或 REA evidence id；结论标注 `CONFIRMED` / `INFERRED` / `UNKNOWN`；最终交付仅本文档的 `dev1` 提交。
- **允许放宽项**：REA 对超大单文件的全量静态分析受内存与别名状态上限限制，允许采用「部分结构图 + 直接只读产物取证」并在文中显式说明覆盖边界。
- **时间盒**：一轮调研与文档提交；不启动长期后台任务。

## 1. 结论先行

1. **Cursor 的多 agent 能力是分层组合，不是单一「主从」模型**：会话内部有 Task/subagent 体系（前台/后台、自定义 subagent、权限模式、本地/云端执行环境、按父工具调用关联的状态与消息）；其上是 Projects/Team 协作层（teammates、共享项目、coordinator、proof requirements、reply threads 等概念，多个特性开关默认关闭）；再外层是执行环境隔离与工作树治理（`local / worktree / cloud` 环境选择、worktree 元数据、Grove 回收/清理租约/上限）。`CONFIRMED`（产物结构、枚举、字符串与分支代码存在）；`INFERRED`（产品层映射与默认可用性）；具体运行时可达性为 `UNKNOWN`。
2. **COAX 主从工作区是宿主层的固定两角色协作**：Master 绑定工作区根，Worker 绑定 `.wci/worktrees/devN`，通过宿主注入身份提示、`chatacp-master` 六个 MCP 工具、持久化完成通知收件箱与自动注入串起来；当前按已确认决策 D-1 只创建**空目录**，不执行 `git worktree add`。`CONFIRMED`（源码与设计记录）。
3. **最值得借鉴的是「工作树生命周期治理」与「派单/验收/状态语义」**：Cursor 产物中已看到 worktree 环境字段（`ownership / worktreeId / sourceRepoRootPath / retentionPolicy / status / carriedChanges`）、管理上限（默认 `maxCount=25`、`maxTotalSizeGb=50`）、单清理租约与持有集（IPC 断开时释放）、symlink 安全的体积统计，以及后台任务/worker 的原因枚举（`TASK_PROGRESS / WORKER_MESSAGE / WORKER_NEEDS_ATTENTION / PROJECT_SESSION_MESSAGE / QUEUED_FOLLOW_UP`）和 `project_proof_requirements` 等概念。`CONFIRMED`（静态结构/代码）；`INFERRED`（对 COAX 的价值）。Projects/Team/云端协作多为默认关闭且依赖账号/后端，成本高、与 COAX 本地/SSH 单机多槽位定位偏离，不建议整体移植。`INFERRED`。
4. **COAX 当前可明确改进的缺口**：
   - 槽位元数据仅有 `name / role / directory / sessionLocalId / sessionAgentId / firstPromptInjected / state / lastError / lastSummary / updatedAt`，缺少 worktree 来源、基线提交、保留策略、占用者/所有权等治理字段；`CONFIRMED`（`desktop/Coax.Desktop/Services/MasterWorker/MasterWorkerStore.cs:5-33`）。
   - 工作树清理仅靠 `worker_delete` 默认保留目录、`purge=true` 只删空目录，没有清理租约、持有集、体积上限、路径包含校验与链接安全统计；`CONFIRMED`（`MasterWorkerViewModel` 与 `MasterWorkerStore.cs:722-731`）。
   - 通知只有「回合结束」一种，原因是已完成/失败/取消，缺少进度、需要关注、排队跟进等类型；Master 侧缺少结构化验收证据（仅有一句协作规则与完成摘要）；`CONFIRMED`（`MasterWorkerCoordinator.cs:6-56`、`MainWindowViewModel.MasterWorker.cs:576-704`）。
   - Worker 没有独立并发上限/任务队列/优先级，只有全局 `sessions.maxSessions`（缺省 6）与 `idleMinutes`（缺省 30 分钟）约束；`CONFIRMED`（`MainWindowViewModel.Agent.cs:848-863`、`ProcessBudget.cs:30`）。
   - 无工作树管理界面（P1-3 任务面板尚未实施），用户无法在界面查看各槽位目录占用、分支状态、保留策略或单独清理；`CONFIRMED`（设计记录 §9.3/§9.4）。
5. **排序建议（价值/成本）**：优先做「完成通知证据化与验收提示」「槽位环境元数据扩展」「清理租约/路径安全原语」三项低成本高收益改造；随后做「Worker 调度语义与进度/需关注通知」（配合既有 P1-1 批量派发）；再评估「真实 git worktree 模式 + 管理上限/管理界面」；`Projects/Team/cloud` 类只借概念（proof、ownership、readonly、threads）不搬实现。`INFERRED`。

## 2. 取证口径与 REA 安装记录

### 2.1 REA 安装方式（官方指引）

- 使用官方 setup 命令安装 `rea-agents@latest` 并注册 `grok_build` 客户端：
  - 预览：`npx.cmd --yes rea-agents@latest setup --client grok_build --dry-run --json`
  - 应用：`npx.cmd --yes rea-agents@latest setup --client grok_build --yes --json`
- 环境注意：系统 Node v24.16.0 不满足 `rea-agents@7.2.0` 的 Node 版本要求（`^22.23.4 || ^24.22.1 || >=26.12.1`），因此从 nodejs.org 下载官方 Node v24.22.1 Windows x64 zip，校验 `SHASUMS256.txt` 后解压到 `C:\Users\13021\AppData\Local\Programs\node-v24.22.1-win-x64`，用其 `npx.cmd` 完成安装。
- 结果：`setup --json` 返回 `status: ready`、动作 `configured_grok_build` 与 `installed_skill`；skill 位于 `C:\Users\13021\.agents\skills\reverse-engineer-anything`；Grok Build 配置 `C:\Users\13021\.grok\config.toml` 增加 `[mcp_servers.rea]`（原配置备份 `config.toml.rea.backup`），由上述 Node 运行缓存的 `rea-agents` MCP 入口；连接后暴露 288 个 REA 工具。本文不记录任何密钥。
- 使用结束后已执行 `rea__reset_investigation` 清理保留证据（10 条记录），并重置运行时调过的 `javascript.member_mutation_alias_states`（8388608 → 524288）；临时导出的 bundle 与取证脚本在提交前删除，不入库。

### 2.2 目标版本与 REA 覆盖边界

- 目标：`D:\Programs\cursor\resources\app` 下的已安装 Cursor 桌面端产物。`CONFIRMED`：`package.json` 版本 `3.37.9`；`product.json` 对应 VSCode `1.151.1`；`molten/dist/build-commit` 为 `7dd8d6c50e5b31703f6680c0f888041fe403ee92`。文件体量：`out/main.js` 4,340,922 B、`out/vscode/workbench/workbench.glass.main.js` 约 41 MB、`molten/dist/engine/engine.cjs` 约 10.28 MB、`molten/dist/engine/chat-engine.cjs` 约 8.10 MB、`molten/dist/engine/grove-client.cjs` 约 191 KB、`molten/dist/electron-main/host.cjs` 约 902 KB、`molten/dist/renderer/assets/managed-worktrees-settings-CdI4N6Sf.js` 约 11 KB。
- REA 分析①（完整 `engine.cjs`）：默认堆 1024 MB 与提高到 2048/3072 MB 均在 V8 heap 耗尽；提高 `javascript.member_mutation_alias_states` 到上限后仍受内存限制。`engine.cjs`、`chat-engine.cjs` 未完成全量静态分析（`UNKNOWN`：未覆盖全部跨文件路径）。`CONFIRMED`（本轮工具报错与设置回读）。
- REA 分析②（`molten/dist` 六文件、结构模式、2048 MB 堆）：`electron-main/host.cjs`、`engine/grove-client.cjs`、`renderer/assets/new-agent-pane-DWDO5n3I.js`、`renderer/assets/managed-worktrees-settings-CdI4N6Sf.js`、`renderer/assets/main-window-boot-Bgfa-Rtq.js`、`engine/storage-cleanup-loader.cjs` 解析成功 6 个 JS、0 解析失败、670,410 个 AST 节点、993 条 finding；仍有 1776 个未选中文件，因此是**部分应用图**。证据：
  - 分析父证据 `ev_b4eabd0c3da143e9bf0857f4a324617d959663fd3fbbc6fb5a4946e291719623`，摘要 `ev_4cb69dc290450171ce3840b4a8c92884dcb0f2e140d10232a911289092aae662`。
  - `trace_application_feature` seed `"subagent"`：父 `ev_ebb16335138c38d7b197aae8900eae11cf994bda80b579ab607cfce0b8a6a1ae`，摘要 `ev_63c690c6a2119f0df0a5a5c4e74fe3afe9319863ebff759449884676fd47e72d`；matched_seeds=2、traced_nodes=3、edges=2、terminal_paths=0、observed=4、unavailable=1，覆盖不足。
  - `trace_application_feature` seed `"worktree"`：父 `ev_a9fa8e903ff6172f9f67f130184f12f0742a0882a95a63c7fb24ee29a0c7e104`，摘要 `ev_ab016b87aaf9c29309fdf4ed8116d6f1dbd6c45e94f2efa05295d3fcc8a4aa33`；matched_seeds=3、traced_nodes=409、edges=827、terminal_paths=217、observed=565、inferred=515、unavailable=186。节点大量来自 inventory/parse-scope/unknown（结构模式且未选文件多），不能当作完整数据流证明。
- 由于 REA 对巨型 minified bundle 只形成部分图，本文的具体字段/字符串/代码片段另用**只读静态检查**直接核对已安装产物（`fs.readFileSync` + 位置定位）；这些检查只读、不执行、未修改原文件。内部 `minified` 位置以「文件 @行:列（字节偏移）」或「行:列」标注。
- 证据标签定义：
  - `CONFIRMED`：本轮直接读到的产物结构/字符串/代码分支，或仓库源码/设计记录原文。
  - `INFERRED`：由静态证据或架构对比得出的行为/价值判断，尚未经运行时验证。
  - `UNKNOWN`：运行时可达性、后端行为、云端能力、默认开关实际生效情况、未完成 REA 覆盖的路径等。

## 3. Cursor 侧观察（按主题）

### 3.1 会话内 subagent / Task 体系

| 观察 | 证据 | 级别 |
|---|---|---|
| Task 模式枚举 `TaskMode = UNSPECIFIED / AGENT / PLAN`；子代理类型含 `computer_use / custom / explore / media_review / bash / browser_use / shell / vm_setup_helper / debug / cursor_guide / watch_video / computer_use_v2`；`CustomSubagent` 字段含 `full_path,name,description,tools*,model,prompt,permission_mode,is_background,plugin?,marketplace?,plugin_id?,marketplace_id?,force_default_model,source?` | `molten/dist/engine/engine.cjs` @69:128467（offset 552653）；`out/main.js` protobuf 定义同期存在 | `CONFIRMED`（结构与字段存在） |
| 子代理权限 `SubagentPermissionMode = UNSPECIFIED / DEFAULT / READONLY / AGENT_ONLY`；执行环境 `SubagentExecutionEnvironment = UNSPECIFIED / LOCAL / CLOUD`；后台原因 `SubagentBackgroundReason = UNSPECIFIED / AGENT_REQUEST / USER_REQUEST / QUEUED_FOLLOW_UP` | `engine.cjs` @69:128065（offset 552251）附近同一 protobuf 块 | `CONFIRMED` |
| 后台任务完成原因枚举：`TASK_FINISHED / TASK_PROGRESS / WORKER_REPARENTED / WORKER_MESSAGE / WORKER_NEEDS_ATTENTION / PROJECT_SESSION_MESSAGE` | `engine.cjs` @69:128065 起同一枚举块；`out/main.js` @91:165876（offset 1135904）起同样枚举 | `CONFIRMED` |
| 会话状态持久化字段含 `subagentStates / subagentThreads / subagentRunsByParentToolCallId / communicateUpdateStatesByParentToolCallId / subagentStateRefs / usesSendMessage`，会话构造时初始化，重置时一并清空 | `engine.cjs` @52:208（offset 189560）、@52:372（offset 189724）、@52:532（offset 189884）、@69:341840（offset 766026） | `CONFIRMED` |
| 产物字符串含 `Subagent prompt`、`Open Subagent`、`Subagent`、`New subagent`、`A subagent is still at work, so no files were reverted and the message wasn't sent.` 等；分析埋点有 `SIMULATED_MSG_REASON_MULTITASK / BUILD_IN_PARALLEL / MULTITASK_SPLIT_PRS / APPLY_LOCALLY` | `out/nls.messages.json`（此前检索摘录）；`out/main.js` 枚举/字符串 | `CONFIRMED`（字符串存在） |
| 子代理何时前台/后台、如何被主会话等待/发消息/重挂、`READONLY` 在运行时的实际拦截效果、`LOCAL/CLOUD` 子代理的执行路径 | 仅见结构/枚举/状态字段 | `UNKNOWN`（未运行验证，REA 对 `engine.cjs` 未完成全量分析） |

### 3.2 Projects / Team 协作层

| 观察 | 证据 | 级别 |
|---|---|---|
| 存在大量 Projects/协作特性开关且**默认 false**：`project_agent_team_store`、`project_coordinator_side_chats`、`project_coordinator_worker_rows`、`project_local_worker_improvements`、`project_proof_requirements`、`project_reply_threads`、`project_worker_side_chats`、`projects_external_task_board` 等 | `out/vs/workbench/workbench.glass.main.js` @62:182062（offset 638176）起（同一开关表中另有 `project_insights` 等） | `CONFIRMED` |
| 界面/协议文案强调多 agent 并行与团队共享：`Projects keep related work together`、`Use your credits to run parallel cloud agents in a Project.`、`Projects run many agents at once, get smarter over time, and share context and tasks with your teammates.`、`Run Many Agents in Parallel`、`Only the teammate who started this agent can open it.`、`A subagent is still at work...` | `out/nls.messages.json`、`new-agent-pane` 渲染包（此前摘录） | `CONFIRMED`（文案存在） |
| Agent 指示/授权过滤中存在 `isProject`、`ownedByTeammate`、`isReadOnlyForViewer`、`isInSharedProject`、`sharedProjectRootId`、`agentSource === "local"`、`subagentParentId`、`subagentTypeName`、`isSideChat` 等判断；有 `agents/agentForkAccess.js` 相关常量 `cloud_agent_teammate_fork` 及 side chat 限制字符串 `This agent has reached its side chat limit...` | `workbench.glass.main.js` @601:13322、@17101、@21723/21725、@20285/20287/20471；`engine.cjs` @52:372 附近（`peer-side-chat`、`New Side Chat`、`sideChatPromoteRefusedReason` 等） | `CONFIRMED`（代码/常量存在） |
| 存在 `agent.v1.ThreadReply { message_id, root_id }` 及 `ThreadSummary` 等线程回复结构；会话字段 `project_proof_requirements_seen` | `workbench.glass.main.js` @66:519581（offset 1301641）附近 protobuf | `CONFIRMED` |
| Projects 团队/云端后端、共享上下文与任务板是否对当前本地用户开放、各默认关闭开关是否由服务端/实验放量 | 仅见客户端 gating 代码与字符串 | `UNKNOWN`（`INFERRED`：大概率受账号/云端/实验开关控制） |

### 3.3 执行环境与工作树（Worktree）管理

| 观察 | 证据 | 级别 |
|---|---|---|
| 新会话环境选择支持 `local / worktree / cloud` 三态；有「已有 worktree」选择逻辑与 `localWorktrees` 命令、`Worktree...` 子菜单；构造参数形如 `{hostId:'local', location:'worktree', baseBranch:null, project:a}` | `molten/dist/renderer/assets/new-agent-pane-DWDO5n3I.js` @11:6475、@11:18921–20228、@11:21336、@11:25895、@11:34850、@11:36099、@11:37271（此前摘录） | `CONFIRMED`（渲染层代码存在） |
| 托管工作树环境对象字段：`type:"worktree"`，含 `environment`、`worktreePath`、`ownership`（缺省 `"unknown"`）、可选 `worktreeId`、`sourceRepoRootPath`、`sourceEnvironment`、`retentionPolicy`、`status`、`carriedChanges:{baseCommit, tree}` | `out/main.js` @591:517742–518050（offset 3460133 起，行 591 约 517k 列） | `CONFIRMED`（解析/序列化代码） |
| 托管工作树管理设置页：标题 `{product}-Managed Worktrees`，按 `sourceRepoRoot` 分组，列出每个 worktree 关联的活跃 agent（匹配归一化路径），显示创建/最近访问时间；状态含 `Grove isn't serving this worktree` / `Unavailable`；支持移除/删除（`I().remove({path:e})`）、错误 `Couldn't delete worktree`、空状态 | `molten/dist/renderer/assets/managed-worktrees-settings-CdI4N6Sf.js` @2:1872、@2:2256 及其余设置页文案（此前摘录） | `CONFIRMED`（UI 代码/字符串） |
| 托管工作树 RPC：`managedWorktrees` 方法 `list`、`remove({path})`、`limits`、`setLimits({maxCount, maxTotalSizeGb})`；默认值 `{maxCount:25, maxTotalSizeGb:50}`；校验范围 `maxCount: min 1 max 500`、`maxTotalSizeGb: min 0 max 1000` | `molten/dist/renderer/assets/managed-worktrees-rpc-CWCUejyn.js` @2:172–258（offset 556） | `CONFIRMED`（前端 schema/默认值/校验范围） |
| 主进程工作树清理服务：单一 `activeLease`（含 `leaseId/owner/reason/startTime`），`heldWorktrees` 映射按 owner 记录 `worktreePaths/pending`，`reportHeldWorktrees/getHeldWorktrees`，`releaseCleanupLeasesForOwner(owner, reason)` 在 IPC 客户端断开时释放；另有 `worktreeSizeWalk` 体积统计（遍历时区分符号链接/目录、跳过 `.git`）与工作树路径包含校验 | `out/main.js` @674:30113（offset 4094938）起至约 offset 4097555；`worktreePathContainment.js` / `worktreeSizeWalk.js` 模块名同处；IPC 释放调用见同文件后续 | `CONFIRMED`（主进程服务代码） |
| Grove 客户端导出 `GROVE_RECLAIM_VERSION` 与 `GROVE_WORKTREE_CAPABILITIES`；沙箱/工作区扫描排除 `!**/.cursor/worktrees`、`!**/.cursor/worktrees/**`、`!**/.cursor/agents/**`，并保护 `.cursor/retention-policy.json`、`.cache`/lock 等保留策略文件；主进程存在 `worktree-limits.json` 偏好文件与 `engine.unfinished-worktree-creates` 活性任务 | `molten/dist/engine/grove-client.cjs` @2:5046（offset 5443）、@61:6802–7855；`host.cjs` @28:13076、@72:58376（此前摘录） | `CONFIRMED`（符号/模式/文件名存在） |
| 工作树创建/回收分析埋点：`worktree.create_ms / create_failed / send_wait_ms / remove_attempt / grove_fallback_ms / grove_reclaim / grove_reattach` | `out/main.js`（此前摘录） | `CONFIRMED`（埋点字符串存在） |
| 托管工作树上限是否真正强制、Grove 回收/回退/重挂的触发条件、`retentionPolicy` 的值域与实际清理时机、清理服务 IPC 通道的调用方 | 仅见前端 schema、主进程服务与埋点 | `UNKNOWN` |
| 能否把工作树放在 `.cursor/worktrees` 之外、跨仓库共享池如何调度、云端 worktree 如何与本地同步 | 见 `sourceRepoRootPath/sourceEnvironment/shared-pool/remote-control` 字段与选项 | `UNKNOWN`（`INFERRED`：存在跨环境语义，未验证） |

### 3.4 宿主默认偏好与调度/队列选项

| 观察 | 证据 | 级别 |
|---|---|---|
| 主进程设置默认值含 `newAgentDefaultEnvironment:"last-used"`、`projectCoordinatorEffort:"low"`、`projectAgentPlacement:"takeover"`；环境候选含 `["last-used","cloud","local","new-worktree","shared-pool","remote-control"]`；存在 queue / steer / stop-and-send 发送模式字符串 | `molten/dist/electron-main/host.cjs` @12:40422（offset 168227/173382 附近） | `CONFIRMED`（默认值与选项字符串存在） |
| 活性任务包含 `engine.unfinished-worktree-creates`（owner `hosts`）；偏好文件列表含 `worktree-limits.json`、`projects-nudge.json`、`project-tips.json` | `host.cjs` @28:13076、@72:58376（此前摘录） | `CONFIRMED`（字符串存在） |
| queue/steer/stop-and-send 的交互差异、coordinator effort 与 placement 的运行时策略、last-used 环境选择如何持久化 | 仅见字段/字符串，未运行 | `UNKNOWN` |

## 4. COAX 当前 Master-Worker 基线（dev1 源码）

| 维度 | 现状 | 证据 |
|---|---|---|
| 角色与目录 | 仅两种角色：Master = 工作区根目录；Worker = `.wci/worktrees/devN`。无 designer/developer/reviewer 职责与 workflow 链。 | `docs/design/done/2027-01-01-git-worktree-task-routing-todo.md` §1、§4.1–§4.4、§9.1；`MasterWorkerStore.cs:5-47` |
| 槽位持久化字段 | `MasterWorkerSlot { Name, Role, Directory, SessionLocalId, SessionAgentId, FirstPromptInjected, State, LastError, LastSummary, UpdatedAt }`；配置含 `Enabled / MasterContextCount / Slots / MasterHistoryIds`，落 `<workspace>/.wci/master-worker.json`（走 `WorkspaceStore`） | `desktop/Coax.Desktop/Services/MasterWorker/MasterWorkerStore.cs:5-44,67` |
| 目录创建 | 只做 `Directory.CreateDirectory` 创建空目录，不执行 `git worktree add`、不建分支/检出文件（用户确认 D-1）；`CountDevDirectories` 统计 `.wci/worktrees` 下 `dev*` 目录数决定 Master 注入中的数量 | `MasterWorkerStore.cs:657-683`；设计记录 §4.2、§7 D-1/D-2 |
| 会话绑定/重连 | 新建会话按「Master → 最小空闲 devN」分配；新建前 `ReconcileBindings` 清理不属于存活会话的绑定（失联 Worker 槽移除、Master 槽清空，目录保留）；槽位编号按当前存活会话重新开始（先 Master 再 dev0）；关闭标签释放槽位；历史重开按落盘/磁盘 cwd 回绑 | `MasterWorkerStore.cs:315,537,642`；设计记录 §9.1、§9.3；记忆与设计记录中的 MW1b/MW11/MW12 探针 |
| 身份注入 | 宿主在发送链路前置注入：Master `你作为Master管理.wci/worktrees下共{x}个工作区`，固定追加协作规则 `优先调用worker在worktree完成任务，Master验收后合并到主工作区。` 与派活约束；Worker 注入一次 `你是Worker在项目{名}的dev{x}工作区工作`；Master 在 `dev*` 目录数量变化后的首条真实用户消息前重注入；注入文本在会话流原样显示（D-4） | `desktop/Coax.Desktop/ViewModels/MainWindowViewModel.MasterWorker.cs:117`；设计记录 §4.3、§9.1 |
| MCP 工具面 | `/mcp/master`（服务名 `chatacp-master`）仅下发给 Master；`McpPolicy.cs:30` 规定仅 `worker_list` / `worker_wait` 为非写工具（其余写工具需策略放行）。六工具：`worker_list / worker_create / worker_send / worker_wait / worker_cancel / worker_delete` | `desktop/Coax.Desktop/Services/McpBridge.cs:683-698`；`McpPolicy.cs:30`；设计记录 §4.4、§9.1 |
| 工具实现 | `WorkerCreateAsync`（支持 `title?/prompt?`，`agent?` 未实现）、`WorkerSendAsync`（忙碌入队并支持 wait）、`WorkerCancelAsync`、`WorkerDeleteAsync`（默认保留目录，`purge=true` 仅删空目录，非空返回 `PURGE_NOT_EMPTY`）、`WorkerWaitAsync`、`WorkerListJson` 等 | `MainWindowViewModel.MasterWorker.cs:166-171,255,289,436,462,548`；设计记录 §9.3 |
| 完成通知与等待 | Worker 回合结束在链尾触发 `OnMasterWorkerTurnEnded` → 通知写入 `<workspace>/.wci/master-worker/notifications.jsonl`（seq），独立 `wait.cursor` 供 `worker_wait` 消费，`notifications.ack` 供 Master 注入消费；`DeliverPendingNoticesToMasterAsync` 按会话空闲+队列排空条件投递、成功发送才 `AckUpTo`，Master 忙碌/被关闭不丢通知；同时推送应用内 toast 与飞书卡片（若启用渠道） | `MasterWorkerCoordinator.cs:62-249`（`Enqueue` 140、`AckUpTo` 183、`WaitAsync` 201）；`MainWindowViewModel.MasterWorker.cs:576,644-704,706-725`；设计记录 §9.1、§9.2 |
| `worker_wait` 语义 | `masterWorker.workerWaitImmediate` 缺省 `true`（设置页 `Instant worker_wait`）：有未读匹配通知立即取一条并推进 `wait.cursor`，否则立即返回 `{ok:false,timeout:true,immediate:true}`；关闭后恢复长轮询（默认 60s、最大 600s）；宿主自动注入链路与开关无关 | `MainWindowViewModel.cs:693`、`MainWindowViewModel.Settings.cs:636-656`、`MasterWorkerCoordinator.cs:201`；设计记录 §4.4、§9.1；探针 MW7/MW7c |
| 并发/资源约束 | 无 Worker 专属并发上限或任务队列优先级；Master/Worker 均是普通会话，受 `sessions.maxSessions`（缺省 6）与 `sessions.idleMinutes`（缺省 30 分钟）及内存预算约束；空闲会话可被回收，槽位绑定保留 | `MainWindowViewModel.Agent.cs:848-863`；`ProcessBudget.cs:30`；设计记录 §4.2、§4.5；记忆笔记 |
| 清理/安全 | `worker_delete` 默认保留目录；`purge=true` 仅当目录为空时删除；未实现清理租约、持有集、体积统计/上限、保留策略、路径包含校验、符号链接安全遍历；未实现真实 git worktree/分支/合并 | `MasterWorkerStore.cs:722-731`；`MainWindowViewModel.MasterWorker.cs:462`；设计记录 §9.4 |
| 未实施/未验证 | P1/P2 未实施：批量/连续派发接入槽位（P1-1）、真实 git worktree 模式（P1-2）、任务/Worker 面板（P1-3）、工作树环境引导与清理（P1-4）、SSH 远端主从模式（P2-1）；探针未模拟真实右键点击与真实大模型在空目录内行为 | 设计记录 §5、§9.3、§9.4 |

## 5. 对比矩阵

| 维度 | Cursor（已安装 3.37.9 产物） | COAX Master-Worker（当前 dev1） | 差距/判断 |
|---|---|---|---|
| 工作单元与隔离 | 会话内 subagent（TaskV2，自定义类型/工具/模型/权限/前后台）与会话级环境（local/worktree/cloud）；worktree 是带元数据的托管环境。`CONFIRMED`（结构）；运行时 `UNKNOWN` | Master/Worker 都是完整普通会话，Worker 绑定槽位目录；当前目录仅创建空目录（D-1），不是 git worktree。`CONFIRMED` | COAX 缺真正的 git 隔离/分支/合并；但「两角色+宿主注入」更贴合用户要的无感知路由。`INFERRED` |
| 协作层与角色 | Projects/Team/teammates 协作（多开关默认 false），有 coordinator、ownership、sharedProjectRootId、只读查看、线程回复等概念；云端协作依赖后端。`CONFIRMED`（代码/文案）；默认可用性 `UNKNOWN` | 固定 Master/Worker，无 duty、无团队/账号层、无共享项目/只读查看；Master 经 MCP 工具管理 Worker。`CONFIRMED` | 不建议照搬 Projects/Team；可借 ownership、只读模式、proof/thread 概念。`INFERRED` |
| 调度与任务生命周期 | 有 queue/steer/stop-and-send 模式字符串、`projectCoordinatorEffort/placement`；后台任务完成原因区分 progress/message/needs-attention/reparent；排队跟进标记 `QUEUED_FOLLOW_UP`。`CONFIRMED`（枚举/字符串）；具体调度 `UNKNOWN` | `worker_send` 忙碌入队、`wait=true` 等待；通知仅回合结束（completed/failed/cancelled，含摘要/错误），无进度/需关注类型；无独立并发上限/任务队列/优先级。`CONFIRMED` | COAX 可补进度/需关注通知与 Worker 级并发/队列；保留现有 pending/ack + 独立 `wait.cursor` 的可靠性优势。`INFERRED` |
| 环境元数据与保留策略 | worktree 环境含 ownership、worktreeId、sourceRepoRootPath、sourceEnvironment、retentionPolicy、status、carriedChanges；host 偏好 `newAgentDefaultEnvironment=last-used`。`CONFIRMED` | 槽位仅有名称/角色/目录/会话绑定/状态/摘要/更新时间；无环境类型、基线、保留策略。`CONFIRMED` | 低成本先扩元数据，可为真实 worktree、清理、恢复、统计提供依据。`INFERRED` |
| 工作树管理与上限 | `managedWorktrees` RPC 提供 list/remove/limits/setLimits，默认上限 `25` 个 / `50 GB`（范围 1–500 / 0–1000）；设置页按 `sourceRepoRoot` 分组展示关联 agent、时间、Grove 不可用状态、删除与空态。`CONFIRMED`（前端/主进程/文案）；服务端是否强制 `UNKNOWN` | 无上限设置、无管理页/占用可见性、无关联会话分组（侧栏仅有槽位徽标）；P1-3 任务面板未做。`CONFIRMED` | 中价值；建议作为真实 git worktree 的配套（列表、上限、状态、删除/清理），而非先于安全原语。`INFERRED` |
| 清理与安全 | 单 `activeLease`（owner/reason/startTime）防并发清理；`heldWorktrees` 报告持有；IPC 断开释放 owner 的租约与持有集；symlink 安全的体积遍历；路径包含校验；`.cursor/worktrees` 被排除出工作区扫描。`CONFIRMED`（主进程/Grove 客户端代码）；实际效果 `UNKNOWN` | 仅 `purge=true` 且空目录才删；无租约/持有集/上限/路径包含/链接安全统计；无自动清理。`CONFIRMED` | 高价值低成本借鉴项：任何真实 worktree/清理/上限实施前应先落这些安全原语。`INFERRED` |
| 权限与可见性 | CustomSubagent 支持 `READONLY/AGENT_ONLY`；Projects 有 `isReadOnlyForViewer`/`ownedByTeammate`/`isInSharedProject`；agent 打开权限按 teammate/来源判断。`CONFIRMED`（字段/分支）；运行时拦截 `UNKNOWN` | 仅 MCP 面按角色门控（非 Master 调用 master 工具返回 `MASTER_ONLY`，写工具策略门控）；Worker 拥有与普通会话一致的文件/终端/审批能力。`CONFIRMED` | 可考虑可选只读 Worker/工具白名单（不新增 duty 角色名）；中价值、中高成本。`INFERRED` |
| 可观测性/恢复 | worktree create/remove/Grove fallback/reclaim/reattach 埋点、活性任务 `engine.unfinished-worktree-creates`；会话状态持久化 subagent 状态；`managed-worktrees` UI 标注 Grove 不可用。`CONFIRMED`（字符串/字段） | 日志 `[masterworker] ...`；通知/游标落盘可重启补投；槽位绑定按存活会话重算；无清理/创建失败指标与工作树状态 UI。`CONFIRMED` | 低成本增加关键事件计数/原因与槽位健康状态展示即可。`INFERRED` |

## 6. 可参考/可改进项（按价值/成本排序）

> 价值/成本为基于静态证据的 `INFERRED` 排序；具体工期与优先级需结合 `BACKLOG.md` §2.31 的 P1/P2 计划确认。

| 排名 | 建议 | 价值 | 成本 | 对应证据/参考 | 级别 |
|---|---|---|---|---|---|
| 1 | **完成通知证据化与验收提示**：在 `WorkerNotice`/`BuildMasterNoticeText` 中加入变更文件列表、diffstat、工作树 HEAD/分支、最后提交与失败原因；Master 协作规则补充验收要求（例如必须核对 diff/测试证据再合并）；可选在通知内附「待验收/可合并/需关注」建议状态。 | 高 | 低 | COAX `MasterWorkerCoordinator.cs:6-56`、`MainWindowViewModel.MasterWorker.cs:576-704`；设计规则已有「Master验收后合并」；Cursor `project_proof_requirements` 开关、`project_proof_requirements_seen` 字段（`workbench.glass.main.js` @62:182062、@66:519581，仅证明概念存在，具体实现 `UNKNOWN`） | 建议 `INFERRED`；Cursor 字段 `CONFIRMED` |
| 2 | **槽位环境元数据扩展**：`MasterWorkerSlot` 增加 `EnvironmentType(local/worktree/cloud?)`、`WorktreeId`、`Ownership`、`SourceRepoRootPath`、`BaseCommit/Tree`、`RetentionPolicy`、`Status`、`CreatedAt/LastAccessedAt` 等可选字段（缺省保持向后兼容）；写入/读取/探针校验同步。 | 高 | 低 | Cursor `out/main.js` @591:517742–518050（offset 3460133）；COAX `MasterWorkerStore.cs:5-44,90-130` 当前字段 | Cursor 字段 `CONFIRMED`；落地建议 `INFERRED` |
| 3 | **清理/删除安全原语**：在 `worker_delete`/purge 与后续 worktree 清理前加入：单活动清理租约（owner/reason/leaseId）、按 owner 报告持有的工作树/待处理状态、异常断开/超时释放、归一化路径前缀包含校验（分隔符安全）、符号链接不跟随的体积统计（跳过 `.git`）、删前空目录/占用/会话绑定检查。 | 高 | 低 | Cursor `out/main.js` @674:30113–32000（offset 4094938 起 `WorktreeCleanupMainService`、`worktreeSizeWalk`、`worktreePathContainment`、`releaseCleanupLeasesForOwner`）；COAX `MasterWorkerStore.cs:722-731`、`MainWindowViewModel.MasterWorker.cs:462` | Cursor 代码 `CONFIRMED`；COAX 缺口 `CONFIRMED`；价值 `INFERRED` |
| 4 | **Worker 调度语义与进度/需关注通知**（与 P1-1 批量派发合流）：增加 Worker 级并发上限与等待队列（可复用现有会话队列/`ProcessBudget` 思路）；通知类型从回合结束扩展出进度、需要关注/阻塞、排队跟进/消息到达，提供对应 `worker_wait` 过滤或列表；保留现有 pending/ack 与独立 `wait.cursor`，不因新增类型破坏已交付的立即返回与自动注入语义。 | 高 | 中低 | Cursor `BackgroundTaskCompletionReason`（`TASK_PROGRESS / WORKER_MESSAGE / WORKER_NEEDS_ATTENTION / PROJECT_SESSION_MESSAGE`，`engine.cjs` @69:128065；`out/main.js` @91:165876）、`SubagentBackgroundReason.QUEUED_FOLLOW_UP`（同处）、host 发送模式字符串（`host.cjs` @12:40422）；COAX 设计记录 §4.4/§5 P1-1、`MainWindowViewModel.Agent.cs:848-863` | Cursor 枚举 `CONFIRMED`；COAX 缺口 `CONFIRMED`；落地行为 `INFERRED` |
| 5 | **真实 git worktree 模式（P1-2 落地细化）**：在用户显式启用模式下，槽位目录缺失时执行 `git worktree add -b` 并记录基线/分支；提供合并/差异/清理动作；`retentionPolicy`（保留/可回收/固定）与 `carriedChanges` 基线元数据；缺目录/被手工删除时给出可操作错误或重建策略；配套锁与安全清理原语。 | 高 | 中高 | COAX 设计记录 §5 P1-2、§7 D-1；Cursor worktree 环境字段（`out/main.js` @591:517742–518050）、Grove 回收/回退埋点与 capabilities、`worktree-limits.json` | COAX 缺口 `CONFIRMED`；Cursor 字段/符号 `CONFIRMED`；运行时回收行为 `UNKNOWN` |
| 6 | **托管工作树管理页与上限**：按源仓库分组展示槽位/关联会话（含空闲/运行/失联）、创建/最近访问时间、目录体积、分支/基线、健康状态（对应 Cursor 的 `Grove isn't serving this worktree`/Unavailable 思路），提供删除/清理与可配置上限（数量与总 GiB，含输入范围校验）。 | 中高 | 中 | Cursor `managed-worktrees-rpc-CWCUejyn.js` @2:172–258（`maxCount:25`、`maxTotalSizeGb:50`、范围 1–500 / 0–1000）；`managed-worktrees-settings-CdI4N6Sf.js` @2:1872/@2:2256；COAX 设计记录 §5 P1-3/P1-4、§9.3 未实施 | Cursor 前端/文案 `CONFIRMED`；服务端强制 `UNKNOWN`；COAX 建议 `INFERRED` |
| 7 | **新会话环境选择与默认策略（克制引入）**：保留 COAX 当前自动槽位路由（用户要求无感知），仅在创建入口增加可选覆盖（本次在根目录/自动分配/指定已有槽位），并支持「最近使用环境」类默认偏好；云端环境不在 COAX 当前范围内。 | 中 | 中 | Cursor `new-agent-pane` 环境三态与已有 worktree 选择（@11:21336、@11:25895、@11:34850、@11:36099、@11:37271）、`newAgentDefaultEnvironment:"last-used"`（`host.cjs` @12:40422）；COAX 设计记录 §4.2 自动分配 | Cursor 代码/默认值 `CONFIRMED`；产品交互 `UNKNOWN`；建议 `INFERRED` |
| 8 | **可选只读/受限 Worker 能力（不新增职责角色）**：给 Worker 增加可选 `READONLY`/工具白名单能力（例如探索、审查、性能取证），复用现有 `McpPolicy`/审批门控思路并在槽位元数据中记录能力；避免恢复 designer/developer/reviewer 固定 duty 与 workflow 链。 | 中 | 中高 | Cursor `SubagentPermissionMode READONLY/AGENT_ONLY`、`CustomSubagent.tools*`（`engine.cjs` @69:128065/128467）、Projects `isReadOnlyForViewer`（`workbench.glass.main.js` @601:13322）；COAX `McpPolicy.cs:30`、设计记录 §4.7 明确不沿用固定 duty | Cursor 字段 `CONFIRMED`；运行时拦截 `UNKNOWN`；建议 `INFERRED` |
| 9 | **可观测性与故障诊断**：为 worktree 创建失败、清理尝试/失败、槽位状态迁移、通知投递重试/失败补投记录结构化计数与原因；按槽位暴露健康状态给列表/管理页；保留已有日志与探针断言可能扩展。 | 中低 | 低 | Cursor 埋点 `worktree.create_ms / create_failed / remove_attempt / grove_fallback_ms / grove_reclaim / grove_reattach` 与 `engine.unfinished-worktree-creates`；COAX 日志 `[masterworker] ...`（`MainWindowViewModel.MasterWorker.cs:687,702,718`） | Cursor 字符串 `CONFIRMED`；COAX 现有日志 `CONFIRMED`；收益 `INFERRED` |
| 10 | **Projects/Team/云端协作层：只借概念不移植**：可吸收 proof（验收证据）、ownership、reply/thread、side chat、共享状态可见性等数据模型思路；不建议照搬 teammates/共享项目/云端并行 agent 与外部任务板（多开关默认关闭、涉及账号与云端后端，且与当前单机/SSH 主从定位不符）。 | 低–中 | 高 | Cursor 特性开关（`workbench.glass.main.js` @62:182062 多个 `default:!1`）、Projects 文案（`nls.messages.json`）、线程/团队判断（@601/@20285 等）；COAX 范围与设计记录 §0/§4.8 | 开关默认值/文案 `CONFIRMED`；可用性 `UNKNOWN`；不移植建议 `INFERRED` |

### 6.1 落地顺序建议（与既有 BACKLOG 对齐）

1. **第一批（小步、可独立探针）**：排名 1、2、3、9。均不改变现有自动路由/只读/通知的对外语义，风险低；为后续真实 git worktree 与批量派发提供数据和安全基础。注意把 `MasterWorkerSlot` 新字段的缺省值与旧 `master-worker.json` 兼容写入探针，保留 `worker_delete purge` 只删空目录的现有承诺，除非新增显式清理路径。
2. **第二批（与 P1-1/P1-3 合流）**：排名 4、6。先把并发/队列/通知类型打稳，再在工作树模式下展示状态与上限；上限校验值可参考 Cursor 默认 25 个 / 50 GB 的保守区间，但需结合 COAX 本机内存与会话上限（`maxSessions` 缺省 6）调整，不直接照搬。
3. **第三批（需用户再次确认模式切换）**：排名 5、7、8。真实 git worktree 与空目录模式是两种行为，应在 UI/设置中显式选择并记录在 `master-worker.json` 槽位元数据；`READONLY`/工具白名单仅作为可选能力，避免与用户「不再设 designer/reviewer」决策冲突。
4. **不做**：排名 10 的 teammates/共享项目/云端 agent 整体实现。

### 6.2 保留的 COAX 既有优势（不建议为对齐 Cursor 而削弱）

- **宿主侧持久化通知与注入**：`notifications.jsonl` + `notifications.ack` + 独立 `wait.cursor`，Master 忙碌或关闭期间通知不丢，成功发送后才 ack（`MasterWorkerCoordinator.cs:62-249`、`MainWindowViewModel.MasterWorker.cs:644-704`）。Cursor 静态产物只能看到后台任务原因/状态字段，未见等价本地通知投递证明（`UNKNOWN`）。
- **`worker_wait` 立即返回默认开启**：宿主自动注入完成通知，Master 不需要空等；关闭开关后兼容长轮询（`MainWindowViewModel.cs:693`、`MasterWorkerCoordinator.cs:201`、`MainWindowViewModel.Settings.cs:636-656`）。这比仅依赖工具轮询更抗阻塞。
- **身份注入可见**：会话流显示发给 agent 的完整文本（D-4），便于用户审计与探针核对（`MainWindowViewModel.MasterWorker.cs:117`、设计记录 §4.3/§7）。
- **槽位会话重算**：按存活会话重算绑定、失联槽位回收、目录保留（`MasterWorkerStore.cs:537`、设计记录 §9.3）。

## 7. 未验证项与风险

- **REA 覆盖限制**：`engine.cjs`、`chat-engine.cjs` 全量分析因 V8 heap/别名状态上限失败；六文件结构图仍有 1776 个未选中文件，trace 结果只是部分证据（`UNKNOWN`）。本文没有、也不能据其未命中断言某能力不存在。
- **Cursor 运行时未验证**：未启动 Cursor 客户端、未登录账号、未做 UI 操作或网络抓包；所有 Cursor 运行行为（后台任务真实调度、子代理读写拦截、Projects/Team 放量、Grove 回退/回收、管理上限是否服务端强制、worktree 与环境选择实际交互）均为 `INFERRED`/`UNKNOWN`。
- **Cursor 版本差异**：仅针对本机已安装 3.37.9 / 构建 `7dd8d6c...`；其他版本字段/开关可能变化。
- **COAX 侧未运行验证**：本次不修改源码，未运行 `build.ps1`、`run.ps1`、`probe.ps1`；对比基线来自当前 `dev1` 源码、既有设计记录与探针记录（如 MW7c、MW12f）。既有设计记录中已标未验证项（SSH 主从、真实右键交互、真实大模型在空目录的行为）继续有效。
- **REA 临时产物**：曾导出约 34.8 MB bundle 到系统临时目录用于核对，未入库并在提交前删除；保留调查已重置。

## 8. 参考证据清单

- **Cursor 产物**（只读，均在 `D:\Programs\cursor\resources\app\` 下）：
  - `package.json`（3.37.9）、`product.json`（VSCode 1.151.1）、`molten/dist/build-commit`（`7dd8d6c50e5b31703f6680c0f888041fe403ee92`）。
  - `molten/dist/engine/engine.cjs` @52:208 / @52:372 / @52:532 / @69:128065（offset 552251，含子代理权限/环境/后台原因/完成原因枚举）/ @69:128467（offset 552653，TaskMode、SubagentType、CustomSubagent 字段）/ @69:341840。
  - `molten/dist/engine/grove-client.cjs` @2:5046（offset 5443，`GROVE_RECLAIM_VERSION`/`GROVE_WORKTREE_CAPABILITIES`）、@61:6802–7855（排除 `.cursor/worktrees`、`.cursor/agents`、保护 retention policy 文件）。
  - `out/main.js` @91:165876（offset 1135904，后台任务完成原因/发送模式）、@591:517742–518050（offset 3460133 起 worktree 环境字段）、@674:30113–32000（offset 4094938 起 `WorktreeCleanupMainService`/`worktreeSizeWalk`/`worktreePathContainment`/`releaseCleanupLeasesForOwner`）、`managedWorktrees` 埋点（此前摘录）。
  - `molten/dist/electron-main/host.cjs` @12:40422 / @12:44782 / @12:49937（offset 168227/173382 附近，`newAgentDefaultEnvironment:"last-used"`、`projectCoordinatorEffort:"low"`、`projectAgentPlacement:"takeover"`、环境候选与发送模式）、@28:13076、@72:58376（`engine.unfinished-worktree-creates`、`worktree-limits.json` 等）。
  - `molten/dist/renderer/assets/new-agent-pane-DWDO5n3I.js` @11:6475、@11:18921–20228、@11:21336、@11:25895、@11:34850、@11:36099、@11:37271（环境三态与 worktree 选择）。
  - `molten/dist/renderer/assets/managed-worktrees-settings-CdI4N6Sf.js` @2:1872、@2:2256（管理页分组/关联会话/状态/删除）。
  - `molten/dist/renderer/assets/managed-worktrees-rpc-CWCUejyn.js` @2:172–258（offset 556；`managedWorktrees` RPC、默认上限 25/50、范围 1–500/0–1000）。
  - `out/vs/workbench/workbench.glass.main.js` @62:182062（offset 638176，Projects 特性开关默认 false）、@601:13322、@17101、@21723/21725、@20285/20287/20471、@66:519581（线程回复/项目证明字段）。
  - `out/nls.messages.json`（Projects/Subagent/Teams 文案）。
- **REA 证据 ID**：分析父 `ev_b4eabd0c3da143e9bf0857f4a324617d959663fd3fbbc6fb5a4946e291719623`、摘要 `ev_4cb69dc290450171ce3840b4a8c92884dcb0f2e140d10232a911289092aae662`；subagent trace 父/摘要 `ev_ebb16335138c38d7b197aae8900eae11cf994bda80b579ab607cfce0b8a6a1ae` / `ev_63c690c6a2119f0df0a5a5c4e74fe3afe9319863ebff759449884676fd47e72d`；worktree trace 父/摘要 `ev_a9fa8e903ff6172f9f67f130184f12f0742a0882a95a63c7fb24ee29a0c7e104` / `ev_ab016b87aaf9c29309fdf4ed8116d6f1dbd6c45e94f2efa05295d3fcc8a4aa33`。
- **COAX 源码与设计记录**：
  - `desktop/Coax.Desktop/Services/MasterWorker/MasterWorkerStore.cs:5-44,67,90-130,315,537,642,657-683,722-731`。
  - `desktop/Coax.Desktop/Services/MasterWorker/MasterWorkerCoordinator.cs:62-249`（`Enqueue` 140、`LatestSeqFor` 157、`PeekPending` 173、`AckUpTo` 183、`WaitAsync` 201）。
  - `desktop/Coax.Desktop/ViewModels/MainWindowViewModel.MasterWorker.cs:117,166-171,255,289,436,462,548,576,644-704,706-725`。
  - `desktop/Coax.Desktop/ViewModels/MainWindowViewModel.cs:693`；`ViewModels/MainWindowViewModel.Settings.cs:636-656`；`ViewModels/MainWindowViewModel.Agent.cs:848-863`；`Services/ProcessBudget.cs:30`。
  - `desktop/Coax.Desktop/Services/McpBridge.cs:683-698`；`Services/McpPolicy.cs:30`。
  - `docs/design/done/2027-01-01-git-worktree-task-routing-todo.md`（§1、§4、§5 P1/P2、§7、§9）。
