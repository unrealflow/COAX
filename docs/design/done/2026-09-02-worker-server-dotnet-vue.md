# 2026-09-02 — 独立 Worker Server（dotnet + Vue）设计与实现

状态：design v3（独立运行模式修订版）
负责人：ChatACP
关联：`AGENTS.md` workers 块、`docs/design/2026-08-20-workers-workflow-rhai-scripts.md`
参考仓库：原仓库 `D:\SDK\ChatACP`（实现移植来源，见 §17）
历史：v2 为「VS Code 插件两版并行」模式；本版（v3）将项目定位为**独立运行**，不再依赖 VS Code 插件。

---

## 0. 一句话

把 Workers 子系统做成一个**独立进程的统一 HTTP Server（ASP.NET Core + Vue 3）**：由 server 直接 spawn / 驱动 / 强杀各工作区的 ACP agent 进程，worker 面板是**浏览器打开的纯网页**。实现逻辑**参考 ChatACP 项目**（workerService.ts / workflow / rhai 等移植），但**不依赖 VS Code 插件**——server 独立启动、独立加载工作区配置、独立管理 agent 进程。Worker / workflow 的完成输出**注入回「调用方 Agent」**的能力，通过两条通道实现：

1. **CLI 通道（可选交付）**：本项目额外产出 `chatacp-worker-cli` 工具，提示调用方 Agent 通过**后台 terminal 任务**调用 CLI（`notify wait`）阻塞等待 worker 完成，CLI 把 `[worker_complete]` 注入文本打到 stdout，调用方 Agent 读取后纳入自身上下文。
2. **HTTP 通道**：调用方 Agent 直接调用 server 的 `notifications.*` HTTP 接口（长轮询 / 轮询 / ack）获取完成通知并注入上下文。

## 1. 背景与目标

现状：worker 全部由 ChatACP（VS Code 扩展）宿主（`src/acp-module/workers/workerService.ts`，≈4200 行）管理——spawn、duty 门闩、notify 三态、Rhai workflow、面板 webview。痛点：绑定 VS Code 扩展宿主与单窗口生命周期、面板是 webview（无浏览器可达性）、无法被非 VS Code 的调用方（CLI / 脚本 / 其它 Agent 宿主）使用。

本版目标（v3）：

1. **独立运行**：server 是**自足**进程，无 VS Code 依赖。工作区经配置文件或 HTTP API 注册；agent 全部从 `~/.chatacp/agents.json` 解析；不注入任何依赖 IDE 宿主的 MCP server（`wci` / `host_context` / `view_image` 在独立模式下不注入，见 §5.3）。
2. **server 模式功能对齐**：server 实现 worker 子系统的全部核心能力（duty 体系、send/wait/stop/set_model/switchAgent、多 session、notify 三态 + Next 链、写文件管线（duty/工作区/脏文件/stale-write/回读校验）、权限审批、compact 导出、lastUsed、restoreLastUsedOnOpen、Rhai workflow 全量、workers MCP 工具 7 mode 与全部错误码）——参考 ChatACP 源码逐条移植。
3. **技术栈**：dotnet（ASP.NET Core，C#，.NET 9）+ Vue 3（Vite + TS）。可选附加 `chatacp-worker-cli`（dotnet 控制台，发布为单文件 exe）。
4. **强隔离**：server 与 agent 进程互相独立——server 可强杀它创建的**每一个** agent（进程树级）；agent 崩溃时 server 不崩溃、收到报错并正常处置（session 置 error、pending 拒绝、UI 事件）。
5. **面板**：纯 HTTP 网页（浏览器打开），布局参考 cindy（OrcaWorkerPanel / RolePillDropdown / 进程强杀双保险 / 状态徽章语义 / attention 未读点）与 dsh web（三栏 grid / `POST /api/<method>` unary RPC + 下行事件流 + 整表快照收敛 / 滚动契约 / 三层 CSS token）。
6. **输出注入回调用方 Agent**：Worker / workflow 完成时，把结果注入回发起调用的 Agent。两种通道（CLI 后台 terminal 任务 或 HTTP），见 §10。

非目标（本设计不做的）：

- 不做远程多机（server 只绑 loopback；远程访问是后续课题）。
- 不做任何 VS Code 集成（不注册 workspace bridge、不打开编辑器、不读 EditTracker、不取 LSP 诊断）。依赖 IDE 的能力（openFile / dirty 精确集 / LSP）在独立模式下**降级或替代**，见 §6.7 / §8.2 / §10。
- 不承接 Primary subagent spectator 卡片（数据源在 VS Code 宿主，独立模式下 spectator 恒空，§6.13）。
- 不要求调用方必须是 VS Code 插件——调用方可以是任意能跑 CLI 或 HTTP 的 Agent / 脚本。

## 2. 总体架构

### 2.1 进程拓扑

```
┌──────────────────────────────┐     ┌─────────────────────────────────────┐
│  调用方 Agent（任意 ACP 宿主）  │     │  ChatACP.WorkerServer (dotnet)       │
│  ├─ Primary / 编排 Agent     │     │  ├─ ASP.NET Core Kestrel (127.0.0.1) │
│  │   ├─ 后台 terminal 任务    │     │  │   ├─ POST /api/<method> unary RPC │
│  │   │   chatacp-worker-cli ──┼─HTTP┼→ │   ├─ POST /tool (workers MCP 兼容)│
│  │   │   notify wait / send  │     │  │   ├─ GET  /api/events (SSE 下行)  │
│  │   ├─ HTTP 直连            │     │  │   ├─ POST /api/notifications.*   │
│  │   │   notify.wait /tool   │     │  │   ├─ GET  /health, 静态面板 dist  │
│  │   └─ agents.json          │     │  ├─ WorkspaceRegistry(配置/API 注册) │
│  └──────────────────────────┘     │  ├─ WorkerService(C#, 按 workspace  │
│                                    │  │   分池)                           │
│                                    │  │   └─ AgentManager × N (每 session │
│                                    │  │      1 进程, JobObject 隔离)       │
│                                    │  ├─ WorkflowEngine + Rhai(C#)        │
│                                    │  └─ NotifyInbox(完成通知队列)         │
│                                    └───────────┬─────────────────────────┘
│                                                │ stdio(ACP)
│                                    ┌───────────▼──────────────┐
│                                    │ agent 进程 (w_xxx)       │
│                                    │ dsh/grok/kimi/…          │
│                                    │ JobObject=kill-on-close  │
│                                    └──────────────────────────┘
浏览器 (http://127.0.0.1:<port>/)  ← Vue 3 SPA（worker 面板 + workflow 编辑器）
```

要点：

- **server 是唯一 owner**：worker 的 ACP 进程由 server spawn（1 session : 1 进程），进程放进 Windows Job Object（kill-on-close）——server 死则 agent 全灭，天然无孤儿；server 可随时强杀任意一个（§11）。
- **无宿主依赖**：server 不反向调用任何 IDE / 插件 bridge。`wci` / `host_context` / `view_image` 这类依赖宿主的 MCP server 不注入 worker（§5.3）；`dirty_paths` / `get_errors` / `open_file` 以独立替代方案实现（§6.7 / §7 / §8.2）。
- **调用方 Agent 是消费者**：worker / workflow 完成通知写入 `NotifyInbox`（per-workspace 队列），由调用方 Agent 经 CLI（§9）或 HTTP（§10）拉取，并把注入文本纳入自身上下文。
- **面板无状态**：Vue SPA 全部经 unary RPC + SSE 与 server 通信；token 鉴权；多标签页天然收敛（整表快照 + seq + §8.5 订阅模型）。

### 2.2 独立运行与启动

- server 手动启动：`dotnet ChatACP.WorkerServer.dll --port <P>`（或发布后的 exe）。也支持 env `CHATACP_SERVER_PORT` / `CHATACP_SERVER_MCP_DIR` 等。
- **单实例**：启动即对 `~/.chatacp/worker-server/server.lock` 取独占锁；第二实例静默退出（§8.1）。
- **工作区来源**：① 配置文件 `~/.chatacp/worker-server/workspaces.json`（启动时加载，常驻）；② `POST /api/workspaces.register` 动态注册（进程内有效，可持久化）。无插件注册、无心跳（§13）。
- 面板打开：用户或调用方执行 `chatacp-worker-cli panel open`（读 runtime.json 打开浏览器 `#token=`），或手动访问 `http://127.0.0.1:P/`。

### 2.3 Workspace 作用域（多工作区正确性的根基）

server 是全局单例、多工作区共享，**所有池操作必须以 workspaceId 为第一维**：

- `WorkerService` 内部池为 `Dictionary<workspaceId, WorkerPool>`；workerId 全局唯一（server 级 counter），但每个 worker 归属创建时的 workspace，**永不跨区迁移**。
- `ensureWorker`（duty 复用）、Next 链 `dispatchNextHop`、`requireWorker`、面向 agent 的 `mode=list`（不含 `includeCatalog`）一律只在**同一 workspace 池**内匹配。
- `/tool` 作用域判定：`X-ChatACP-Caller: worker` → 以该 workerId 所属 workspace 为准；`primary` → **必须**带 `X-ChatACP-Workspace: <workspaceId>` 头（由调用方 / CLI 附加），缺失 → `MISSING_PARAM`。
- 面板（浏览器）可显式带 `workspaceId` 操作任意工作区；`state` 快照默认返回全部已注册 workspace，前端按当前筛选展示。
- workflow 脚本库的 workspace 库（`<ws>/.wci/workflows`）按其所属 workspace 归属；全局库（`~/.chatacp/workflows`）共享。

## 3. 目录结构

```
server/
  ChatACP.WorkerServer/            # ASP.NET Core 宿主
    Program.cs                     # minimal API 装配、鉴权、SSE、异常过滤、配置加载
    Auth/                          # bearer token + per-worker 派生 token 校验
    Api/                           # unary RPC handlers（按域分文件，含 notifications.*）
    Sse/EventHub.cs                # 下行事件流 hub（seq、订阅投影、重放）
    Registry/WorkspaceRegistry.cs  # 工作区配置加载 / API 注册 / 注销（无 bridge、无心跳）
    wwwroot/                       # Vue 构建产物（dotnet publish 一并输出）
  ChatACP.WorkerServer.Core/       # 领域层（无 ASP.NET 依赖，可单测）
    Acp/AcpClient.cs               # NDJSON JSON-RPC over stdio
    Acp/AgentManager.cs            # spawn/initialize/session/prompt/反向方法
    Acp/AgentSpawn.cs              # spawn 语义（raw/bypass/cmd.exe）+ CREATE_SUSPENDED + JobObject
    Acp/EnvSanitize.cs             # sanitizeEnv 白名单 + 系统代理兜底（移植 ChatACP client.ts）
    Acp/AgentType.cs               # detectAgentType / buildAgentArgs / approvalModeToPolicy
    Workers/WorkerService.cs       # 按 workspace 分池、duty、send/wait/notify、导出
    Workers/WorkerDuty.cs          # 4 duty + 门闩 + 注入 prompt + Next 链
    Workers/WritePipeline.cs       # 写文件管线（含 stale-write + 回读校验）
    Workers/FsSnapshotStore.cs     # 读播种/写更新基线（guardWrite 对比；存 slice 前全文）
    Workers/TerminalManager.cs     # terminal/* 反向方法（环形输出缓冲）
    Workers/NotifyInbox.cs         # 完成通知队列（per-workspace，可选持久化，ack 语义）
    Workflow/Rhai/*.cs             # Rhai 子集解释器（lexer/parser/eval/host）
    Workflow/WorkflowEngine.cs     # run/pause/resume/stop/报告
    Workflow/WorkflowLibrary.cs    # 双库文件操作
    Config/AgentsConfig.cs         # agents.json JsonNode 原文 patch + CAS + watch
    Config/ServerConfig.cs         # worker-server/config.json + workspaces.json 加载
    Net/WorkersTool.cs             # workers 工具 7 mode 分派 + 错误码
  ChatACP.WorkerCli/               # chatacp-worker-cli（可选，dotnet 控制台，单文件 exe 发布）
    Program.cs                     # list/create/send/wait/stop/notify/workflows/export/panel 子命令
    CliHttp.cs                     # server HTTP 客户端（读 runtime.json 取 token；env 覆盖）
    Output.cs                      # text（注入友好）/ json 两种输出格式
  ChatACP.WorkerServer.Tests/      # xunit
  tests/TestAgent/echo-agent.mjs   # 最小 ACP 假 agent（e2e + 崩溃演练 + notify 演练）
  tests/smoke_e2e.py               # 端到端冒烟（10 步，含 CLI/HTTP 注入通道）
  web/                             # Vue 3 + Vite + TS
    src/
      api/                         # rpc client + SSE client + types
      stores/                      # 轻量 reactive store（无 pinia）
      views/WorkersView.vue        # worker 聊天页
      views/WorkflowView.vue       # workflow 编辑器页
      components/…                 # Sidebar / MessageStream / Composer / …
      styles/tokens.css            # 三层 CSS 变量（static→alias→specific）
  thirdparty/mcp/workers-mcp.mjs   # 从 ChatACP media/mcp/workers-mcp.mjs vendored 副本（行为不变）
```

构建：`server/build.ps1`（dotnet build/test + `npm ci && vite build` 拷贝 dist 到 wwwroot）。server 二进制定位 MCP 目录：优先 env `CHATACP_SERVER_MCP_DIR` / server-config `mcpDir`，默认从 server 程序集位置向上找 `media/mcp`，找不到则用 vendored `thirdparty/mcp`。

## 4. 领域模型与契约（与 ChatACP TS 版逐字段对齐）

C# 端类型（`Core/Workers/Model.cs`）与 ChatACP `src/acp-module/workers/workerTypes.ts` 保持**同名同义**，JSON 序列化用 camelCase。核心枚举/结构：

- `WorkerSlotStatus = starting|idle|running|error|stopped`；`WorkerNotifyMode = primary|next|none`
- `WorkersToolMode = list|wait|sessions|send|stop|set_model|run_workflow`（readonly=前 3）
- `WorkersToolArgs` / `WorkersToolResult {ok, mode, data, error{code,message}}` / `WorkerListItem` / `WorkerSessionInfo` / `WorkerMessageRecord` / `WorkerWaitData` / `WorkerWaitNotifyData` / `WorkerUiSnapshot` / `WorkflowListItem` / `WorkflowRun` — 字段一一对应（含 `messagesRevision` / `messagesTruncated` / `writtenFiles` / `usageDisplay`）。`uiPumpEnabled` / `retainOnPanelDispose` 在 server 版恒值（true），保留字段仅为形状兼容。
- **新增 `WorkerCompletionNotice`**（独立模式通知载体）：`{seq, workspaceId, workerId, duty, label, status, exportPath?, assistantText?, writtenFiles[], nextHop?, nextHopError?, finishedAt}`。`assistantText` 降级 ≤12000 字符（同 `buildPrimaryNotifyText` 语义）。
- **错误码全集**（`ErrorCode.cs`，常量字符串，与现版一致）：`MISSING_PARAM UNKNOWN_MODE FORBIDDEN_MODE INTERNAL WORKER_BUSY PRIMARY_CREATE_LOCKED ALL_BUSY MAX_WORKERS MAX_PROCESSES DEVELOPER_LIMIT UNKNOWN_AGENT WORKER_NOT_FOUND SESSION_NOT_FOUND WAIT_TIMEOUT SET_MODEL_FAILED SWITCH_WHILE_BUSY WRITE_FORBIDDEN WRITE_OUTSIDE_WORKSPACE DIRTY_FILE_CONFLICT STALE_WRITE WRITE_FAILED WRITE_VERIFY_FAILED NOTIFY_MODE_CONFLICT INVALID_NOTIFY_MODE NOTIFY_MCP_ONLY NOTIFY_PRIMARY_ONLY NOTIFY_NO_PRIMARY NOTIFY_NEXT_UNSUPPORTED NOTIFY_WORKFLOW_NODE WORKFLOW_TOO_LARGE WORKFLOW_BUSY WORKFLOW_VALIDATION CANCELLED BUSY UNAUTHORIZED BAD_JSON NOT_FOUND UNKNOWN_TOOL NO_ASK_HANDLER CWD_OUTSIDE_WORKSPACE NO_WORKSPACE UNKNOWN_ACTION BRIDGE_UNAVAILABLE VIEW_IMAGE_FAILED`。独立模式下语义注记：`NOTIFY_PRIMARY_ONLY` / `NOTIFY_NO_PRIMARY` 指「通知目标 = 调用方主通道」（CLI/HTTP 等待方）不存在；`BRIDGE_UNAVAILABLE` 保留常量（HTTP/CLI 注入通道不可达时）；`CHAIN_DEPTH_LIMIT` 仍是 next 链回退时 `nextHopError` 里的文本标记，实现按文本保留。
- workerId：`w_` + 8 hex，server 全局唯一；duty：`designer|developer|reviewer|designer+reviewer`（+ workflow pseudo-duty 不建实体）。workflow 引擎 spawn/复用的 worker label 恒以 **`wf:`** 开头（`NOTIFY_WORKFLOW_NODE` 判定依赖该前缀）。

## 5. ACP 客户端（C#）——对标 ChatACP `AcpClient` + `AgentManager`

### 5.1 spawn 语义（必须逐条复刻，Windows 为一等公民）

输入：agent entry（从 `~/.chatacp/agents.json → agents.<name>` 解析；**无插件虚拟 agent 通道**，查不到 → `UNKNOWN_AGENT`）。

1. **preStartScript**：spawn 前同步执行（node 解释器：PATH `node` 优先；超时默认 120s、非零退出中止启动）。
2. **spawnMode 解析**（per-agent > 顶层 > `raw`）：
   - `raw`：`.exe` / 绝对路径 → 直接 CreateProcess；其余（npm/bun shim、短名）→ `cmd.exe /d /s /c <command+args>`。
   - `bypass`：解析 `.cmd` shim（找 node/bun + JS entry），用 `node.exe`（或 `bun.exe`，按 `_prog`/shebang 识别）直跑 entry。
3. env：**移植 `sanitizeEnv` 白名单**（含「无代理变量时从注册表探测系统代理注入」兜底）→ 叠加 agent `env` → 叠加工具注入（§5.3）。
4. stdio 三路 pipe；stderr 全速排空进环形日志（面板可看，防管道满死锁）。
5. **Windows Job Object**：P/Invoke `CreateProcess`（**`CREATE_SUSPENDED`**）→ `CreateJobObject`（`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`）→ `AssignProcessToJobObject` → `ResumeThread`。suspend-first 消除「子进程抢先生孙、孙不进 job」的竞态；Assign 失败时记 warn、回退「TaskKill /T 兜底 + 退出清扫」。POSIX 无 Job Object：`Process.Kill(entireProcessTree:true)` + 退出清扫（孤儿风险文档化，主战场是 Windows）。
6. 退出感知：`Process.Exited` + stdout EOF → 标记 exited、**reject 所有 pending**（`agent exited (code=N)`）、`worker/changed(status=error)` + `log` 帧；**绝不影响 server 进程本身**（所有 agent IO 在独立 Task 中，异常经 `Channel` 上报）。不自动重启（与现版一致，lastError 呈现）。
7. PID 复用防护：记录 `(pid, processStartTime)`，强杀前校验 start time 匹配才 `Kill`。

### 5.2 协议（NDJSON JSON-RPC over stdio）

- `initialize` `{protocolVersion:1, clientCapabilities:{fs:{readTextFile,writeTextFile 由 entry.acpFsBridge 决定}}, clientInfo:{name:"chatacp-worker-server",version}}` → 解析 `agentCapabilities`（promptCapabilities / loadCapabilities / sessionCapabilities）。
- `session/new` `{cwd, mcpServers:[…], modes?, configOptions?}` → 缓存 models/modes/configOptions；`session/set_model`（失败回退 `session/set_config_option`）/ `session/set_config_option`。
- `session/prompt` `{sessionId, prompt:[{type:"text",text}]}` — **无墙钟超时**（timeout=0）。取消 = 发 `session/cancel` 通知的**同时，server 端立即本地 reject 该 pending `session/prompt`**——不能等 agent 回包，否则卡死的 agent 会让 session 永久 running 占坑。
- 通知消费：`session/update`（`agent_message_chunk / agent_thought_chunk / tool_call / tool_call_update / current_mode_update / config_option_update / available_commands_update / model_changed`）+ `_meta.totalTokens` usage 合并（camel/snake 双形态 `parsePromptMeta`）。
- 反向方法（server 实现 handler）：
  - `fs/read_text_file`（fsCaps 门；**无大小上限**；**快照基线存 slice 截取前的全文**——先 snapshot 后 sliceLines，否则局部读的 agent 会被误判 stale）
  - `fs/write_text_file`（走 §6.7 写管线）
  - `terminal/create|output|wait_for_exit|kill|release`（TerminalManager：cmd/pwsh、环形输出缓冲、exit code 上报）
  - `request_permission` / `session/request_permission`（approvalMode auto/yolo/dontAsk → 自动 allowAll；否则 pending 队列 + SSE，§6.16）
  - `elicitation/create`：form 模式 → SSE `elicitation/requested`；**无面板连接时**：approvalMode allowAll → 按 schema 默认值 accept，否则 `{action:'decline'}`。URL 模式 → SSE 通知面板在新标签页打开 URL + 等待 agent 的 `elicitation/complete` 通知或面板 `elicitation.respond`
  - `session/list`（能力位门控）；历史列表数据源：grok/dsh → 直读磁盘历史（`GrokSessionDisk`/`DshSessionDisk`，读 `~/.grok/sessions` / `~/.dsh/sessions`，与 ChatACP grokSessionDisk.ts / dshSessionDisk.ts 语义对齐）；其他 agent → 能力位可用时直接 ACP RPC（带 `cwd`，失败降级空列表）；`session/load` 直接 ACP RPC（能力位门控，replayListener 重放历史进 messages），grok 的 cwd 由 `GrokSessionDisk.ResolveLoadCwd` 从磁盘解析
  - 未知 method → soft-ack `{}`（与现版一致，防止 agent 卡死）
- 崩溃/可恢复错误：`~/.chatacp/auto-continue.json` patterns 匹配 → 自动 `continue` 续跑（≤maxConsecutive；fail-closed、mtime 缓存；**武装轮跳过 completion notify，由续跑轮统一上报**）。

### 5.3 MCP 注入（session/new 的 mcpServers）

与 ChatACP `mcpServers.ts` 同构，由 server 构造。**独立模式仅注入指向 server 自身的 MCP server**：

| server | 条件 | 指向 |
|---|---|---|
| `workers`（vendored `workers-mcp.mjs`） | `injectMcpToWorkers !== false` 且 entry.mcpWorkers!==false | env `CHATACP_WORKERS_URL=<server 基址，不带 /tool>`（vendored 脚本自己拼 `/tool`）、`CHATACP_WORKERS_TOKEN=<per-worker 派生 token>`、`CHATACP_WORKERS_TOOL=<workers.mcpToolName>`、`CHATACP_WORKERS_CALLER=worker`、`CHATACP_WORKERS_ID=<workerId>` |
| `wci` / `host_context` / `view_image` | **不注入**（依赖 IDE 宿主的 bridge；独立模式无宿主） | — |
| ask_user | worker 永远 `CHATACP_ASK_CALLER=worker` → 本地 unavailable | — |

`workers-mcp.mjs` 从不信任 body 里的 caller 字段；server 的 `/tool` 对 worker caller 的 readonly 门（禁 create/stop/set_model、允许 send idle）与现版一致。

**Per-worker 派生 token**（防 worker 伪造 primary 身份）：server 启动生成 secret（存 runtime.json）；发给 agent 进程的 token = `HMACSHA256(secret, workerId)`；`/tool` 收到 `X-ChatACP-Caller: worker` 时校验 token 与 `X-ChatACP-Worker-Id` 匹配，不匹配 → `UNAUTHORIZED`；primary 调用使用主 token。残余边界（worker 仍可自称别的 workerId）文档化为已知限制。

## 6. WorkerService（C#）——功能对齐清单

每项括号内是 ChatACP TS 参照（移植来源，非运行时依赖）。**池操作全部以 workspaceId 为第一维（§2.3）**。

1. **worker 池**：slot{workerId, label(缺省 `agent:duty`), agentName, duty, sessions Map, activeLocalId, writtenFiles(≤40 去重), lastActiveAt, lastError}；`create` 仅面板；复用策略五条（同 workspace 同 duty idle 复用→busy 即 `WORKER_BUSY`→MCP 无匹配 `PRIMARY_CREATE_LOCKED`→maxWorkers 满 LRU 回收非同 duty→`MISSING_PARAM`）。maxWorkers/maxAgentProcesses（0=不限）、developer 全局最多 1（DEVELOPER_LIMIT）均按 workspace 池生效。
2. **duty**：4 预设 + `assertWorkerWriteAllowed`(WRITE_FORBIDDEN) + `assertWorkerWriteInWorkspace`(WRITE_OUTSIDE_WORKSPACE) + 每次 send 注入 `composeWorkerSendText`（workflow 引擎 skipDutyCompose 只注入一次）+ `nextWorkerDutyHop` designer→developer→reviewer→primary（workerDuty.ts 全量移植）。
3. **send**：仅 idle 双检查；MCP 通道 `wait` 默认 true、**面板通道（callerChannel=panel）默认 `wait:false`**；timeout clamp 5s–15min 默认 300s → `WAIT_TIMEOUT` 部分快照 + hint；notify≠none 强制异步；结果 exportPath 优先（`includeMessages` 强制）。send/cancel 均支持 `localId?`。
4. **wait**：阻塞至 idle；busy+notify → 注册回调立即返回 `WorkerWaitNotifyData`（幂等 `alreadyRegistered`）；`buildWaitResult` 同构。
5. **notify 三态**：`resolveNotifyMode`（legacy 布尔别名 + `NOTIFY_MODE_CONFLICT` / `INVALID_NOTIFY_MODE`）；gates（callerChannel 必须 mcp / callerRole 必须 primary / 通知目标必须存在，否则 `NOTIFY_MCP_ONLY` / `NOTIFY_PRIMARY_ONLY` / `NOTIFY_NO_PRIMARY`）；session sticky（`setSessionNotifyMode`，'none' 丢弃 pending、`wf:` 前缀 label → `NOTIFY_WORKFLOW_NODE`、designer+reviewer 的 next `NOTIFY_NEXT_UNSUPPORTED`）；**Next 链**：仅 ok 推进、`chainDepth≤8`（超限 nextHopError 文本含 CHAIN_DEPTH_LIMIT）、busy/缺失回退注入调用方带 `nextHop/nextHopError`、失败 `chainAborted`；**Cancel 视为暂停**：cancelActive 清队列、pendingPrimaryNotify 保留、下一回合补 fire。
6. **注入调用方 Agent**：完成时用 `buildWorkerCompletionNotice` 生成 `WorkerCompletionNotice`（`[worker_complete]` 头 + exportPath 主通道 + assistantText 降级 ≤12000 字符 + writtenFiles + 继续指令），Next 链用 `buildChainDispatchText`（`[worker_chain]`）语义。产物**入队 NotifyInbox**（per-workspace），经 CLI / HTTP 通道交给调用方（§10）。**无 bridge、无 side effect 注入**。
7. **写管线**（顺序固定）：duty 门闩 → 工作区边界 → **dirtyFilePolicy**（独立模式替代：`git` 模式——用 `git status --porcelain` / `git diff --name-only` 探测未提交修改作为脏文件集；`confirm` 时 SSE `confirm/requested` 弹面板对话框，无客户端/超时 120s 视为拒绝 → `DIRTY_FILE_CONFLICT`；`block` 直接拒；`off` 跳过；git 不可用视为无脏文件；比较键 = workspace 相对路径 + `/` 化 + 小写）→ **stale-write guard**（先于 createDirectory；FsSnapshotStore：agent `fs/read_text_file` 播种全文基线、写后更新；写时与磁盘现状对比，EOL/BOM 归一（preserveEol 默认开）；分叉 → 重置基线 + `STALE_WRITE` 拒绝并附当前行号开头）→ create parent dirs → 写盘 → **回读校验**（`WRITE_VERIFY_FAILED`）→ 记录 writtenFiles + message tool 行 + chunk 事件。
8. **导出**：每完成 turn 写 `<workspace>/.vscode/workers/<duty>-sv-<UTCstamp>.md`（毫秒冲突 +1ms 到唯一；内容/结构同现版：元信息 + Written files + 每轮 User/Assistant，剔除 duty 前缀、CRLF 归一）；保留池只数 `-sv-` 文件、保留最新 5 份。workflow 报告同理 `workflow-<name>-sv-<stamp>.md`。**导出路径是注入文本的主通道**（`exportPath`）。
9. **lastUsed / restore**：面板创建写 `workers.lastUsed[duty]={agentName,label?,modelId?}`；set_model / switchAgent 同步；面板删除且无同 duty 存活清除；`restoreLastUsedOnOpen` 触发 = **server 生命周期内每个 workspace 首次收到 state 请求且该池无存活 slot 时执行一次（幂等）**。**agents.json 写入硬性规范**：一律 `JsonNode` 读原文 → 只 patch `workers.lastUsed[duty]` / `workers.workflow.last` → 写回；写前 stat（mtime+size）CAS，失败重读重试 3 次；**绝不从 typed model 生成整文件**。独立模式下写 `workers.lastUsed` 的并发方仅本 server（文档化：若用户同时跑 VS Code 插件版则最后写者胜，已知限制）。
10. **多 session**：addSession（新进程 tab）/ focusSession / newSession（同进程新会话，确认后清消息、notify 重置 none）/ listSessions（能力位直连；无能力位 → 空，见 §5.2）/ loadSession（replay）/ switchAgent（busy → `SWITCH_WHILE_BUSY`，dispose 重 spawn、label 跟随、lastUsed 同步）。
11. **set_model / set_config_option**：`session/set_model` 失败回退 configOption（`SET_MODEL_FAILED`）。
12. **usage**：`parsePromptMeta` 等价 + update 里程碑合并 + `usageDisplay`（donut 数字；contextWindow 来自 workspace 注册配置，per-workspace）。
13. **spectator（裁剪）**：独立模式无 VS Code 宿主数据源 → **server 版 spectator 恒空列表**，面板在该区为空时隐藏；字段与帧保留（`spectator/changed {spectators:[]}`）。
14. **auto-continue**（§5.2）。
15. **快照/增量**：`getUiSnapshot` 同构（messagesRevision / messagesUnchanged / messagesOmitted / workflowsUnchanged / tail 200 条窗口 + 当前 turn 完整保护）。revision 语义依赖「重连必全量 refetch」。
16. **权限等待语义**：approvalMode 非 allowAll 且无面板连接时请求进 pending 队列 + `log` 帧；**首个面板连接时补发全部 pending**；`permissionTimeoutMs` 可选（缺省 0=不超时），pending 请求在面板顶部持久横幅可见。
17. **`.wci/host/workers.json` 摘要**：server 按 workspace 写**独立文件** `.wci/host/workers-server.json`（同 schema + `server:true` 标记）。独立模式下**不依赖插件消费方**——该文件主要供 host_context 类调用方读取；无消费者时仅作调试视图。

## 7. Workflow（Rhai 引擎 C# 移植）

**范围**：与 ChatACP `src/acp-module/workers/workflow*` + `rhai/` 等价——最大单块，独立子项目 + 独立单测（移植 `src/__tests__/rhai/` 用例）。

- **解释器**：lexer/parser/async-eval，语法子集与现版一致；限制：MAX_OPS 10M、调用深 64、host 调用 1 万、parallel ≤16。
- **脚本可见函数**：`agent(prompt, #{duty 必填, label?, phase?, output_schema?, capability_mode?})`（prompt 截 12k、注入 `[workflow:<name> · agent:<seq> <duty>]` + duty inject + **运行日志路径**；结果 `#{agent_id, success, output, cancelled, tokens_used, duration_ms, export_path, skipped, last_error}`——`tokens_used` 恒 0（现版 stub，照实保留）；output_schema 从尾部抽 JSON + required 校验）、`parallel([...])`（预算检查、单槽失败回 UNIT）、`phase/log/print/complete/pause(kind∈user|back_off|no_progress|verification|infra)/await_user/budget/write_scratch_file/read_scratch_file/git_diff_since/telemetry_event`、宿主工具 `read_file/list_dir/create_directory/file_search/grep_search/get_errors/write_file/run_terminal`：
  - fs 类（read_file/list_dir/create_directory/file_search/grep_search）：server 原生实现（primary 身份、无 duty 门闩——读类）。
  - **`write_file`：一律过 §6.7 写管线（developer duty 门闩 + 工作区边界 + stale-write + 回读校验）**。与现版差异：现版以 primary 身份走宿主写路径（无 developer 门闩），server 版收紧到 developer 门闩——文档化该差异。
  - `get_errors`：独立模式无 LSP。实现 = 可配置外部命令（server-config `getErrors.cmd`，如 eslint / dotnet build），按行号解析输出；**未配置 → 返回空集**。
  - `run_terminal`：server 原生（cmd/pwsh、cwd=workspace、超时与环形缓冲对齐 TerminalManager）。
  - `git_diff_since`：git CLI。
- **存储**：双库 `~/.chatacp/workflows/` 与 `<ws>/.wci/workflows/`（`workers.workflow.storage/workspacePath`）；256KiB 上限、扫描上限 200；agents.json 只存指针 `last.scriptFile('workspace:stem'|'global:stem')/presetId/cleared/lastInput/updatedAt`；fs.watch 双库。
- **槽位**：单活动项编辑器（**server 全局共享**）；running/paused 时切换/新建/打开拒绝；运行互斥（`WORKFLOW_BUSY`，含 validate 干跑窗口占坑）；saveAs/rename/move/import/export/reveal/delete/open-from-library/新建；**内置 default-chain 为内存槽**，稳定 id `builtin:default-chain`，对其 rename/move/delete → `WORKFLOW_VALIDATION`，首次编辑且内容有变才按 storage 落库并绑定 `uniqueStem`。
- **运行**：状态机 running/paused/done/error/stopped；`pause()/await_user()` 同进程挂起、面板 Resume（换新门 + abort 兜底）；stop 同步 abort；`run_timeoutMs` 显式正整数才启用；MCP `run_by_preset_or_id` 优先级 workflowId > scriptFile > script(自动落库+同 stem 覆盖) > presetId，MCP Primary 默认 `wait:false`（只等 onRunStart）+ notify 调用方，HTTP/面板默认 `wait:true` 超时返回 timedOut 快照 + hint 后台继续；**面板 Run 不注入调用方**（`notifyPrimary` 仅 MCP primary 语义）。
- **报告/日志**：`.vscode/workers/workflow-<name>-sv-<stamp>.md`，每次 `agent()` 调用同步覆盖写盘 + 终态 finally 带 finishedAt/result；保留 5 份（只数 `-sv-`）；`reportPath` 中途即有效；完成注入 `[workflow <name>] <status> · skipped… · report… · lastError…` → NotifyInbox（§10）。
- **面板聚焦**：MCP/Primary 触发 run → SSE `workflow/focus`（面板切到该脚本页，已选中跳过）。
- **server 重启语义**：运行中 run 与 steps 全丢（无 stale `WORKFLOW_BUSY`），`last` 指针幸存、不自动续跑；NotifyInbox 若开启持久化则保留未消费通知（§10）。

## 8. HTTP API（server ↔ 浏览器 / 调用方 / CLI）

### 8.1 通用

- 绑定 `127.0.0.1`（`--host` 显式非 loopback 拒绝启动，防远程 RCE）。
- **单实例**：server 启动即对 `~/.chatacp/worker-server/server.lock` 取独占锁（`FileShare.None`，持锁到进程退出）；第二实例发现锁被占 → 静默退出。
- 鉴权：Bearer token（主 token，首次启动生成 48 hex，存 `~/.chatacp/worker-server/runtime.json` `{version,pid,port,url,token,secret,startedAt}`，atomic 写）。`GET /health` 与静态资源免鉴权；`/api/*`、`/tool` 必须 token（worker 调用用 per-worker 派生 token，§5.3）。面板 token 传递：打开 `http://127.0.0.1:P/#token=…`，页面 JS 读 hash → localStorage → `history.replaceState` 抹掉。
- unary：`POST /api/<method>`，body JSON，响应 `{ok:true,result}` | HTTP 200 + `{ok:false,error:{code,message}}`（载体错误才用 HTTP 4xx/5xx）。
- SSE：`GET /api/events`（token via query `?access_token=` 或 header）；帧 `id:<seq>\nevent:<type>\ndata:<json>`。

### 8.2 unary 方法表

```
state                          → 全量快照：{serverVersion, stateSeq, workspaces[], workers[](含订阅选中者的 messages),
                                  workflows[](含 builtin:default-chain 槽), workflowScripts 瘦目录, config{maxWorkers,
                                  maxAgentProcesses, contextWindow(per-ws)}, duties[], defaultDuty, agentNames[](
                                  [{name,displayName}]), pending:{permissions[], confirms[], elicitations[]}}
workers.select                 {workerId|null}          （per-connection 订阅态，存于 SSE 连接，见 §8.5）
workers.list                   {workspaceId?, includeCatalog?}
workers.create                 {workspaceId, agentName, duty, label?, forceNew?, modelId?}   （仅面板）
workers.send                   {workerId, localId?, text, wait?, timeoutMs?, notifyMode?…}   （panel 通道默认 wait:false）
workers.wait                   {workerId, localId?, timeoutMs?}
workers.stop                   {workerId, force?}       （缺省=优雅：cancel 当前回合+宽限 dispose；force=true=Job terminate
                                                         +taskkill /T /F；busy worker 删除先弹 force 确认）
workers.cancel                 {workerId, localId?}
workers.set_model              {workerId, modelId}
workers.set_config_option      {workerId, configId, value, category}
workers.set_notify             {workerId, localId?, mode:'primary'|'next'|'none'}
                               → {notifyMode, notifyEnabled, notifyPending}；错误：NOTIFY_MODE_CONFLICT /
                                 INVALID_NOTIFY_MODE / NOTIFY_NEXT_UNSUPPORTED / NOTIFY_WORKFLOW_NODE
workers.switch_agent           {workerId, agentName}
workers.sessions               {workerId}
workers.sessions.list          {workerId, cursor?} → {entries[], activeId, hasMore, nextCursor}
workers.sessions.load          {workerId, sessionId}
workers.sessions.new           {workerId}
workers.sessions.add           {workerId}
workers.focus_session          {workerId, localId}
workers.export_session         {workerId, filename, markdown} → {path}   （server 写 <workspace>/sessions-export/，
                                                          注入 work_dir frontmatter）
permissions.respond            {requestId, optionId|null}
confirms.respond               {requestId, approved}
elicitation.respond            {requestId, values|{cancelled:true}}
open_file                      {workspaceId, path}      （独立模式无编辑器：返回 {path, text:true}，面板展示+复制）
open_diff                      {workspaceId, path}      （legacy 同 open_file）
agents.list                    {workspaceId?} → [{name, displayName}]（agents.json 全量，无虚拟 agent 合并）
workspaces.register            {workspaceId?, workspacePath, agentNames?, contextWindow?, persistent?}
                               → 工作区注册/生成 id；persistent 时写入 workspaces.json
workspaces.unregister          {workspaceId}
notifications.poll             {workspaceId?} → {notices[], nextSeq}   （非阻塞拉取未消费通知，拉取即 ack）
notifications.wait             {workspaceId?, timeoutMs?}  → {notices[], nextSeq}（长轮询：有新通知立即返回；
                                                               超时返回空 + timedOut 快照）
notifications.ack              {workspaceId, seq}   （显式确认；poll/wait 已默认 ack，供 CLI 幂等用）
workflow.select                {workspaceId, workflowId?}
workflow.update_script         {workflowId, script}     （server 侧 200ms debounce 落盘）
workflow.validate              {workflowId, deep?}
workflow.run                   {workflowId, input?}     （面板 Run 不注入调用方）
workflow.stop / resume / delete {workflowId}
workflow.create                {workspaceId, label, storage:'workspace'|'global'}
workflow.open_from_library     {workspaceId, scriptFile?}（空=返回分组目录给面板做选择器）
workflow.save_as               {workflowId, name}
workflow.rename                {workflowId, currentStem, newStem}
workflow.move_to               {workflowId, storage}
workflow.import                {workspaceId, path}
workflow.reveal                {workflowId}
workflow.export                {workspaceId, workflowId}
```

### 8.3 SSE 帧类型

```
hello                       {serverVersion, stateSeq}
workspace/changed           {workspaces:[…]}                    （整表）
worker/changed              {workspaceId, worker: WorkerListItem(无 messages, 含 pid/processStartTime)}
worker/removed              {workspaceId, workerId}
worker/focus                {workspaceId, workerId}
worker/messages             {workerId, localId, messages[], truncated, revision}
worker/chunk                {workerId, localId, record: WorkerMessageRecord, revision}
worker/status               {workerId, localId?, status, busy?}
worker/metrics              {workerId, pid, cpuPercent, memBytes, uptime}          （2s 节流，仅订阅者）
permission/requested|resolved {workspaceId, workerId, requestId, toolName, description, options[]}
confirm/requested|resolved    {workspaceId, kind:'dirty-file', workerId, path, requestId}
elicitation/requested|resolved {workspaceId, requestId, mode:'form'|'url', message, schema?, url?}
notification/available       {workspaceId, seq, workerId}      （NotifyInbox 有新完成通知，广播）
notification/consumed        {workspaceId, seq}                （通知被 CLI/HTTP 拉取）
workflow/changed            {workspaceId, workflows:[…]}        （整表）
workflow/script             {workflowId, script, diagnostics?, metaName?, metaDescription?, filePath?, storage?}
workflow/state              {workspaceId, workflowId, run, lastError, reportPath}
workflow/focus              {workspaceId, workflowId}
workflow/diagnostics        {workspaceId, workflowId, ok, error, name, description}
workflow/exported           {workspaceId, workflowId, path}
spectator/changed           {spectators:[]}                     （恒空，见 §6.13）
agents/changed              {workspaceId?, names:[…]}
log                         {level, message}                    （server 日志尾随，含 agent 退出等）
```

（agent 退出不设独立帧：并入 `worker/changed(status=error)` + `log`。）

### 8.4 `/tool`（workers MCP 兼容面）

与 ChatACP WorkerMcpBridge 完全同构：`POST /tool`，header `Authorization: Bearer`（主 token 或 per-worker 派生 token）、`X-ChatACP-Caller: primary|worker`、`X-ChatACP-Worker-Id`、`X-ChatACP-Workspace: <workspaceId>`（primary 时由调用方 / CLI 附加，缺失 → `MISSING_PARAM`）；body = `WorkersToolArgs`；**永不信任 body 里的 caller 字段**；worker caller 校验派生 token 与 Worker-Id 匹配（§5.3）；响应 `{ok, mode, data|error}`；`GET /health`。`run_workflow` worker caller → `FORBIDDEN_MODE`；readonly 门同 §5.3。vendored `workers-mcp.mjs` 行为不变（超时策略、>120k 截断、CLI 直调）。

### 8.5 SSE 订阅投影与收敛时序

- **per-connection 订阅**：连接持有 `selectedWorkerId`（`workers.select` 设置）。server 仅向订阅连接推送该 worker 的 `worker/chunk` / `worker/messages` / `worker/metrics`；`worker/changed` / `worker/removed` / workflow / permission / confirm / elicitation / notification / log 帧广播全部连接。`state` 只为订阅选中者携带 messages（未选中者 `messagesOmitted:true`）。
- **切选瞬间语义**：面板 `workers.select` 新 worker → server 立即推该 worker 的 `worker/messages` 整表；面板在收到前先清空转录区。
- **收敛时序**（防 refetch 与帧竞态）：① 客户端先开 SSE 并**缓冲**收到的帧 → ② `POST /api/state` 返回 `stateSeq` → ③ 应用 state → ④ 丢弃缓冲中 `seq <= stateSeq` 的帧 → ⑤ 顺序应用其余。`hello.stateSeq` 与之对齐；`worker/chunk` 帧带 `revision`，乱序到达时低 revision 的整表不覆盖高 revision 的局部更新。
- **重连**：指数退避（500ms×2^n + 抖动，上限 10s）；重连 = 重开流 + 全量 refetch；UI 只有 connected/reconnecting 两态。

## 9. CLI 工具（可选交付）—— chatacp-worker-cli

**定位**：可选但推荐交付。让「调用方 Agent」通过**后台 terminal 任务**与 server 交互，尤其是等待 worker / workflow 完成并把输出注入回自己上下文。CLI 是 server HTTP API 的薄客户端。

- **形态**：`server/ChatACP.WorkerCli/`（dotnet 控制台），`dotnet publish -c Release -r win-x64 --self-contained` 产出单文件 `chatacp-worker-cli.exe`；亦可用 `dotnet run`。
- **认证**：启动时读 `~/.chatacp/worker-server/runtime.json` 取 `{url, token}`；env `CHATACP_SERVER_URL` / `CHATACP_SERVER_TOKEN` 覆盖（供外部宿主注入）。
- **子命令**（与 §8.2 方法一一对应）：

```
chatacp-worker-cli state                      # 全量快照（机器可读）
chatacp-worker-cli list       [--workspace]   # workers 列表
chatacp-worker-cli create     --workspace <id> --agent <name> --duty <duty> [--label] [--model]
chatacp-worker-cli send       --worker <id> [--local-id] <text> [--wait] [--timeout] [--notify primary|next|none]
chatacp-worker-cli wait       --worker <id> [--timeout]      # 等 worker idle；notify 武装时返回通知
chatacp-worker-cli stop       --worker <id> [--force]
chatacp-worker-cli sessions   --worker <id>
chatacp-worker-cli set-model  --worker <id> --model <id>
chatacp-worker-cli export     --worker <id> [--session <id>] [--out <path>]   # 导出 transcript（缺省 stdout）
chatacp-worker-cli workflows list|run|stop|resume|validate|export
chatacp-worker-cli notify wait [--workspace <id>] [--worker <id>] [--timeout 300] [--format text|json]
chatacp-worker-cli notify poll [--workspace <id>] [--format text|json]
chatacp-worker-cli panel open                  # 读 runtime.json，打开浏览器 #token=
```

- **核心：`notify wait`**（注入回调用方的推荐路径）：
  - 行为：向 `POST /api/notifications.wait` 长轮询（默认超时 300s，clamp 5s–15min）；有通知立即返回；超时退出码 `3` 并打印 hint（提示 `notify poll` / `export`）。
  - 输出（`--format text`，注入友好，打到 stdout）：

    ```
    [worker_complete]
    workspace: ws_a · worker: w_xxxx · duty: developer · agent: dsh
    export: <workspace>/.vscode/workers/developer-sv-<stamp>.md
    written files:
    - src/foo.ts
    - tests/foo.test.ts

    <assistantText 摘要，≤12000 字符>
    ```

  - `--format json` 输出 `WorkerCompletionNotice` 原文（程序化消费）。
- **调用方 Agent 的使用提示**（写入调用方 system prompt 的推荐模板，也见 §10）：

  ```
  当你要把任务派给 worker 并等待结果时：
  1. 用后台 terminal 任务启动：chatacp-worker-cli notify wait --workspace <ws> --timeout 600
  2. 任务执行期间你可以继续做其它事；CLI 完成后 stdout 是 [worker_complete] 注入文本
  3. 读取该输出，将其中内容（结果摘要、written files、export 路径）纳入你的上下文继续处理
  4. 若 CLI 退出码 3（超时），改用 chatacp-worker-cli notify poll 查询
  ```

## 10. 注入回调用方 Agent（原 Bridge 反向协议 → CLI + HTTP 双通道）

v2 通过 VS Code bridge 把 `worker_notify` 注入侧栏；独立模式**无宿主可注入**，改为「**完成通知队列（NotifyInbox）+ 调用方拉取**」。

### 10.1 通知生命周期

1. worker 完成（turn 结束，notify≠none）或 workflow 完成（终态）→ server 生成 `WorkerCompletionNotice`（§4，文本构造对齐 `buildPrimaryNotifyText` / `buildChainDispatchText`）。
2. 入队该 workspace 的 `NotifyInbox`（上限 `notify.queueLimit`，默认 100；满则丢弃最旧并记 log）。`notify.persist=true` 时追加写 `.wci/host/worker-notifications.jsonl`，server 重启后恢复未消费通知。
3. 广播 SSE `notification/available {workspaceId, seq, workerId}`。
4. 调用方消费：CLI `notify wait` / HTTP `notifications.wait`（长轮询）或 `notifications.poll`（轮询）→ 返回并 ack（默认 ack；`notifications.ack` 供幂等）。
5. 调用方把 `WorkerCompletionNotice`（text 或 json）纳入自身上下文，继续处理（读取 export、处理 written files、按 nextHop 发起下一轮）。

### 10.2 双通道

| 通道 | 适用 | 机制 | 不可用时 |
|---|---|---|---|
| **CLI（后台 terminal 任务）** | ACP 类调用方 Agent（有 terminal 工具，如主/编排 Agent） | 提示 Agent 执行 `chatacp-worker-cli notify wait`（§9）；CLI 长轮询 server → stdout 注入文本 | CLI 不可用/未装 → 退出码非 0 + hint 指向 HTTP 通道 |
| **HTTP** | 程序化调用方（脚本 / 其它 Agent 宿主） | `POST /api/notifications.wait`（长轮询）/ `notifications.poll`；调用方把响应作为工具结果注入上下文 | 超时 → 返回空 + timedOut 快照；调用方重试 poll |

### 10.3 notify 三态在独立模式的语义

- `primary`：完成后通知入队（等调用方拉取）。**独立模式不再区分「MCP primary 通道」与「VS Code 侧栏」**——通知目标就是「调用方主通道」（CLI/HTTP 等待方）。`NOTIFY_PRIMARY_ONLY` 仅约束「只有 primary 角色可设置 primary 通知」。
- `next`：Next 链继续推进（designer→developer→reviewer）；链终点或回退（busy/缺失/`CHAIN_DEPTH_LIMIT`）→ 通知入队注入调用方，携带 `nextHop/nextHopError`。`NOTIFY_NEXT_UNSUPPORTED`（designer+reviewer）、`NOTIFY_WORKFLOW_NODE`（`wf:` 前缀）语义不变。
- `none`：不入队（丢弃 pending）。

### 10.4 依赖 IDE 能力的降级/替代（替代 v2 §10 表）

| v2 bridge 工具 | 独立模式替代 |
|---|---|
| `worker_notify`（注入侧栏） | → NotifyInbox + CLI/HTTP 拉取（本 §） |
| `dirty_paths`（EditTracker） | → `dirtyFilePolicy: git`（git status/diff 探测，§6.7）；git 不可用视为无脏文件 |
| `get_errors`（LSP） | → 可配置外部命令 `getErrors.cmd`；未配置返回空集（§7） |
| `open_file` / `open_diff` | → 返回路径文本，面板展示+复制（§8.2）；调用方 Agent 自行打开 |
| `resolve_agent`（插件虚拟 agent） | → 从 agents.json 全量解析；无虚拟 agent（§5.1） |
| `session/list`（grok/dsh 历史） | → grok/dsh 直读磁盘历史（`GrokSessionDisk`/`DshSessionDisk`，读 `~/.grok/sessions` / `~/.dsh/sessions`，§5.2）；其他 agent 能力位可用时直连 ACP RPC（带 `cwd`），失败降级空列表 |
| `host_context` / `wci_*` / `view_image` | → 不注入（§5.3） |

## 11. 进程隔离与稳定性（需求 4 逐条落实）

| 需求 | 机制 |
|---|---|
| server 能强杀每个 agent | Job Object（kill-on-close，整树）+ `Process.Kill(entireProcessTree:true)` + `taskkill /T /F` 兜底；强杀前校验 `(pid, processStartTime)` 防 PID 复用误杀；`workers.stop{force:true}` 即强杀 |
| agent 崩溃 server 不崩 | agent IO 全部在独立 Task + `Channel<T>` 上报；`Process.Exited` → reject pending（`agent exited (code=N)`）→ session 置 error → SSE `worker/changed`；不重启（lastError 呈现） |
| server 自身健壮 | Kestrel 每请求异常过滤 → `INTERNAL`；后台服务 `try/catch` 全包；`UnobservedTaskException` 只记日志；配置坏 → fail-closed + 继续服务；agents.json 读失败 → 沿用上次缓存 |
| 资源防护 | 每 agent 独立进程（崩溃互不传染）；stdout/stderr 读取循环独立（stderr 全速排空防管道满死锁）；terminal 输出环形缓冲（500 行/256KiB 默认） |
| 优雅停机 | SIGINT/SIGTERM/`POST /api/shutdown`（token）→ cancel 全部 session、kill 全部 job、flush（含 NotifyInbox 持久化）、exit |
| 孤儿 | JobObject kill-on-close：server 任何形式退出（含崩溃/被杀）→ OS 关闭 job → agent 全灭（Assign 失败的个体回退 taskkill 路径，见 §5.1.5） |

## 12. Vue 面板设计（布局参考 cindy + dsh web）

### 12.1 布局（三栏 grid，可拖拽，栏不卸载）

```
┌────────┬──────────────────────────────────────────┐
│sidebar │  header（worker 标题 / workflow 工具栏）    │
│ 260px  ├──────────────────────────────────────────┤
│可折叠   │  message stream（880px 居中，工具行单行折叠）│
│56px rail│  …                                       │
│        ├──────────────────────────────────────────┤
│Workers │  changes bar（written files）              │
│Spectators│ permission banner（内联批准/拒绝，pending 补发）│
│Workflows│ composer（textarea + usage donut + Stop/●Send）│
│footer  │                                          │
└────────┴──────────────────────────────────────────┘

主区视图 = `chat`（worker 会话）/ `new-hub`（新建 Hub 页面）/ `workflow` 编辑页。
```

- **sidebar**（cindy CCAgentSidebarUpper 三层结构对齐）：① brand 行（logo + server 状态点 + 刷新/折叠）；② **Top Actions**——「＋新建 Hub」（主按钮，主区切换到新建 Hub 页面）与「＋Worker」（次按钮，create 弹窗）；③ **自动化**段（Workflows 活动项 + ＋新建 + 打开脚本）；④ **项目**段（工作区分组树，cindy ProjectsSection/ProjectNode 语义：可折叠分组头（chevron + 项目名 + 计数，折叠态持久化 localStorage）→ **hub 置顶**（HUB 琥珀徽章）→ duty workers（duty 色徽章 designer=蓝/developer=绿/reviewer=紫））；⑤ 底部：连接横幅 / 主题包 / 日志 / 版本。**工作区不再用全局下拉切换**——以项目分组呈现，行选中即进入该工作区会话；折叠 rail 保留（＋新建 Hub 入口 + worker 状态点列）。
- **新建 Hub 页面**（`NewHubView`，cindy NewMakerDraftRoute 语义对齐）：主区居中卡片——工作目录 pill（输入区**上方**，默认「无工作目录」，唯一工作区时自动选中；必选后才能发送）+ Agent pill（右侧）+ 大输入区（首条消息，自适应高度，**Enter 发送 / Shift+Enter 换行**）+ 圆形 ↑ 发送钮（未选工作目录 disabled）。提交 = `createWorker(role:'hub')` → 若列表尚未同步该 hub 则全量 reload → `selectWorker` 进入会话 → 首条消息非空时自动 `sendText` 投递（cindy「send 即创建会话并发第一条消息」语义）。
- **composer**（chat 视图，cindy ChatInput 语义对齐）：textarea 自适应高度（max 180px）+ 圆形 ↑ 发送钮（28px，primary 底色）+ Stop 图标钮 + usage donut；**Enter 发送 / Shift+Enter 换行 / IME 组合中 Enter 不发送**；底部提示行显示可写性（可写/只读）。
- **worker 聊天页 header**：session tabs（busy `*`）、Agent 下拉（switchAgent）、Model 下拉、notify 三态 select（Primary/Next/None，designer+reviewer 时 Next disabled）、History popover、Export MD、新建对话、新进程 Tab、删除 worker（icon 化 trash，busy 先弹 force 确认）。
- **消息流**：markdown 渲染取 **marked + DOMPurify**；kind 分支：message 气泡（source=primary/panel/system 左侧色条区分）、thought「Think」折叠行、tool 单行摘要卡（可展开 detailSections，文件路径可点 → `open_file` 返回路径文本）、plan/error 行；流式 tail upsert；**滚动契约**（dsh）：底部 24px 内=跟随吸底、向上翻页锚点保位、用户滚动即解除跟随、新 user 消息强制吸底。
- **workflow 编辑页**：gutter+`<pre>` 高亮叠层+textarea 三层同宽字体（tokenizer 移植）、Tab 缩进、Ctrl+Enter 运行、200ms 防抖保存+lint；工具栏（校验/另存为/重命名/移动到/导入/显示文件/删除/Stop/Run）；diagnostics 列表；pause 横幅；run input；进度条+事件日志+结果框+report 路径。
- **弹窗**：create、新建 workflow、删除确认、dirty-file confirm、elicitation（form/URL）、重命名/另存为 input、打开脚本分组下拉、**主题包选择**、**工作区管理**（primary hub）。
- **主题**：dark 默认 + light，三层 CSS token；`prefers-color-scheme` 兜底 + 手动切换持久化 localStorage。禁用浏览器默认控件外观（自绘 select/button/input）。**不再依赖 VS Code 主题颜色**（`--vscode-*` 全部不出现）。
- **状态管理**：无 pinia，单 `store.ts`（reactive）+ SSE 合流（§8.5 时序）；重连 = 全量 refetch + 指数退避；UI 只有 connected/reconnecting 两态。

### 12.6a 主题包（~/.chatacp/theme-packs，Codex-Dream-Skin 包格式）

- **包结构**（Codex-Dream-Skin 契约）：`theme.json`（`schemaVersion/id/name/image?/appearance/art{focusX,focusY}/colors{background,panel,panelAlt,accent,accentAlt,secondary,highlight,text,muted,line}`）+ `theme.css`（`[data-ds-part="…"]` 部件 overlay）+ 可选背景图（`background.jpg|png`）。
- **服务端**：`GET /themes/<pack>/<file>` 静态服务（`PhysicalFileProvider` 直指包目录，路径穿越防护；免鉴权，loopback-only 且无敏感信息）；`POST /api/themes.list` 扫描一级子目录返回包元数据（坏包跳过）。目录可经 `config.json → themePacksDir` 覆盖，默认 `~/.chatacp/theme-packs`。
- **前端应用**（`stores/theme.ts`）：
  1. colors → 三套变量同注入：`--wcs-static-*`（覆盖 dark/light 基座，选择器 `:root,:root[data-theme=…]{…}` 同特异度后插胜出）+ `--chatacp-pack-*`（ChatACP 包变量，资源共用）+ `--ds-theme-color-*`（DreamSkin 变量）；
  2. `theme.css` → `<style id="wcs-theme-pack">` + `html.wcs-theme-pack`；
  3. 背景图 → `html[data-pack] body::before` 固定壁纸层（`--wcs-pack-focus-x/y` 定焦点），`.gate/.app-shell` 提 `z-index:1` 浮于其上；容器背景经 `html.wcs-theme-pack` 全局规则让位给 pack（scoped 实底色特异度高于包 overlay，需提权）。
- **部件挂钩**：面板容器挂 Codex-Dream-Skin 的 12 部件属性——`.app-shell→root`、`.sidebar-pane→sidebar`、`.main-pane→main`、`.chat-header→header`、`.composer-shell→composer`、`.stream-wrap→thread`、`.msg→message`（包 css 直接命中）。
- **选择 UI**：sidebar 底部调色板按钮 → 主题弹窗（深色/浅色基础项 + 包列表含名称/外观/壁纸标记 + 恢复默认）；选中持久化 `localStorage('wcs_theme_pack')`，boot 时 `initThemePack()` 自动恢复（themes.list 不可用则静默降级基础主题）。

### 12.6b Hub（托管 Primary 会话，`role: "hub"`）

面板可把任意 agents.json agent 拉起为**专属 Primary 会话**（ChatACP primary 的托管版）：与 hub 对话，它经 workers MCP 自主派活 / 编排 workflow——server 自足闭环，不依赖外部调用方。

- **创建**：`workers.create {role:"hub"}`（**仅 panel 通道**，MCP/primary 调用 → FORBIDDEN_MODE）；每 workspace 至多 1 个，重复创建**幂等返回**同一 slot；`workerId` 前缀 `hub_`；不写 lastUsed（不污染 duty 复用记忆）；不计入 maxWorkers。
- **提示词透传**：`RunPromptAsync` 对 hub 恒 `skipDutyCompose`——send 的文本原样直达 agent（无 `[ChatACP Worker · …]` duty 注入、无 '---' 分隔）。
- **duty 池隔离**：`EnsureWorkerAsync` / `ListIdleWorkers` / workflow `AgentAsync` 派发池查找全部排除 `Role=="hub"`——workflow 永不派发 hub，ensure(duty) 永不复用 hub。写门闩（WritePipeline）对 hub 放行（primary 语义可写）。
- **/tool 权限升级**（`ToolEndpoint`）：`X-ChatACP-Worker-Id` 指向 hub → caller 翻转为 **primary**（`WorkspaceId` 兜底取 hub 归属，MCP 脚本不带 workspace header）——hub 的派生 token 可 `run_workflow` / full 工具面 / notify primary。**防伪造**：派生 token = HMAC(secret, workerId)，普通 worker 的 token 对 hub id 校验必败（401）；worker token 调 run_workflow 仍 FORBIDDEN_MODE。
- **UI**：sidebar 顶部「HUB」区块（Primary 会话）——未拉起显示「＋」专属创建按钮（create 弹窗 hub 变体：无 duty 选择、文案区分）；已拉起显示 hub 行（primary-inject 色描边 + HUB 徽章），点击进聊天页（header 徽章 `HUB · primary`）。workers 列表不显示 hub（`visibleWorkers` 过滤）。
- **验收**：单测 HubTests 6 项 + `tests/hub_e2e.py` 8 步（创建/幂等/透传/升级放行/workflow 跑完/防伪造/state role）。



面板是**完整 primary hub Client**（参考 cindy / dsh / codex desktop 的壳形态），支持加载本机主题包换肤。与 ChatACP 插件**资源共用同一包目录** `~/.chatacp/theme-packs/<pack>/`：


## 13. 配置（独立配置文件，无插件开关）

server 自身配置集中在 `~/.chatacp/worker-server/config.json`（首启生成默认值）；CLI 参数优先级 > env > config.json。**不再读取 `agents.json → workers.server.enabled` 之类插件开关**（本版恒独立运行）。

```jsonc
{
  "port": 0,                    // 0=随机；runtime.json 记录实际
  "host": "127.0.0.1",
  "mcpDir": "",                 // 默认程序集向上找 media/mcp，否则 vendored thirdparty/mcp
  "maxWorkers": 0,              // 0=不限（per-workspace）
  "maxAgentProcesses": 0,
  "permissionTimeoutMs": 0,     // 非 allowAll 权限等待超时；0=不超时
  "notify": {
    "queueLimit": 100,          // 每 workspace 完成通知队列上限
    "persist": false,           // 通知是否持久化到 .wci/host/worker-notifications.jsonl
    "defaultMode": "primary"    // send 未显式 notifyMode 时的默认
  },
  "dirtyFilePolicy": "git",     // off | git | block | confirm（confirm 需面板在场）
  "getErrors": { "cmd": "" },   // 可选外部诊断命令（eslint/dotnet build 等）；空=返回空集
  "workspacesFile": "workspaces.json"
}
```

`~/.chatacp/worker-server/workspaces.json`（启动加载，常驻工作区）：

```jsonc
{
  "workspaces": [
    { "id": "ws_a", "path": "D:\\repo\\project-a", "agentNames": ["dsh", "grok"], "contextWindow": 200000 },
    { "id": "ws_b", "path": "D:\\repo\\project-b" }
  ]
}
```

- `agents.json` 仍由 server 直接读（agent 定义、`workers.lastUsed`、`workers.workflow.last`、`theme.uiTheme`；watch mtime 热生效），但**不读**插件专用开关。
- 动态注册：`POST /api/workspaces.register {persistent:true}` 会把工作区追加进 `workspaces.json`。
- CLI 参数：`--port --host --mcp-dir --log-level --config <path>`。

## 14. 实施分期与验收矩阵

| 期 | 内容 | 验收 |
|---|---|---|
| M0 | server 骨架：Kestrel+鉴权+SSE hub（订阅/收敛时序）+runtime.json+单实例锁+config/workspaces 加载+state RPC+Vue 壳+echo 测试 agent | 浏览器打开面板显示空态；配置文件工作区出现且可用；双开 server 第二实例退出 |
| M1 | AcpClient+AgentManager+WorkerService 核心：create/send/wait/stop/sessions/set_model/duty 注入/导出(-sv-)/lastUsed(JsonNode+CAS)/NotifyInbox+notifications.poll/wait | 测试 agent 全流程跑通；导出 md 生成；notifications API 能取到完成通知；agent env 与现版逐键对比 |
| M2 | 写管线（dirtyFilePolicy git）+权限（pending 补发）+多 session+switchAgent+restore（幂等）+elicitation+auto-continue | 写管线各错误码可触发；git 脏文件可触发 confirm；审批横幅可用；双 session tab；pending 横幅仍在 |
| M3 | Rhai+WorkflowEngine+面板编辑器 | 移植单测全绿；default-chain 可视化跑通；pause/resume/stop；builtin 槽禁改名/删除 |
| M4 | workers `/tool` 兼容面（派生 token）+Next 链+**chatacp-worker-cli（notify wait/poll/send/export/panel）+HTTP 注入通道** | MCP 7 mode 行为与错误码对齐；`run_workflow` 异步/等待两态；CLI `notify wait` 阻塞至完成并输出注入文本；worker 伪造 primary token 被拒 |
| M5 | 打磨：主题（uiTheme 初值）/断线重连/进程监控（worker/metrics）/强杀按钮/日志页/崩溃演练/文档 | kill agent → 面板 ERR 药丸；server 崩溃 → agent 全灭；重连 refetch 收敛 |

**最终验收 = 功能完备性矩阵**（§6 全部 17 项 + §7 workflow + §8 API + §11 隔离表 + §9 CLI + §10 注入通道逐条对照），由评审子 agent 逐项核对实现与测试。

## 15. 风险与权衡

1. **Rhai 移植体量**：最大单块（≈2600 行 C#）。缓解：独立子项目+单测移植+语法子集锁定；M3 独立交付。
2. **agents.json 并发写**：JsonNode 原文 patch + CAS + 重试；typed-model 整写禁止。独立模式下并发方仅本 server（若用户同时跑 ChatACP VS Code 插件版则 lastUsed 最后写者胜，已知限制）。
3. **注入回调用方依赖调用方配合**：CLI 通道要求调用方 Agent 正确使用后台 terminal 任务（prompt 模板 §9）；HTTP 通道要求调用方轮询/长轮询。缓解：双通道并存 + `notify wait` 幂等 + 超时 hint。**完成通知不会被「推送」进调用方上下文**（与 v2 侧栏注入不同）——这是独立模式的固有差异，文档化。
4. **JobObject 仅 Windows**：`CREATE_SUSPENDED`+Assign+Resume；Assign 失败回退 taskkill；POSIX 无 kill-on-close（孤儿风险文档化）。
5. **无 IDE 能力**：脏文件精确集（仅 git 近似）、LSP 诊断、编辑器 openFile 在独立模式降级（§10.4）。对有强编辑器集成的使用场景是已知取舍。
6. **浏览器面板的 openFile/QuickPick 类交互**：改为面板内路径输入 + server 端返回路径文本。
7. **安全**：loopback + bearer + token 不入 URL query（hash 传递）；per-worker 派生 token（§5.3）防 worker 提权；server 写文件严格工作区边界。CLI 读 runtime.json 的 token——依赖用户 profile 目录 ACL（默认本用户可读）。
8. **server 模式已知差异**（相对 ChatACP 插件版，均已文档化）：spectator 恒空、WCI journal 不记 server worker 读写、workflow `write_file` 收紧 developer 门闩、导出文件名 `-sv-` 段、server 重启丢运行态、注入回调用方为拉取式而非推送式。

## 16. 测试策略

- **xunit**：AcpClient 帧解析/伪进程；spawn 语义（raw/bypass/suspend+assign）；duty 门闩；写管线 5 类错误；snapshot diff；notify resolve/next 链（含 wf: 前缀门）；NotifyInbox（入队/上限/persist/ack）；workflow 库操作；`/tool` 门（readonly/primary-only/派生 token/作用域头）；agents.json JsonNode patch CAS。
- **Rhai 单测**：移植 `src/__tests__/rhai/` 全部用例。
- **echo 假 ACP agent**（`server/tests/TestAgent/echo-agent.mjs`）：最小 ACP 实现（initialize/session/new/session/prompt 流式回声/tool_call/反向 fs 写/权限请求/elicitation/崩溃注入 `__crash` 指令）。
- **smoke_e2e.py**（10 步）：health → 注册/加载 workspace → create worker → send+echo+SSE → duty 写门闩 → `/tool`（primary/worker/伪造 token/FORBIDDEN_MODE）→ permission → workflow run → **CLI notify wait 拿到注入文本** → force stop → crash 隔离。
- **CLI 测试**：`chatacp-worker-cli` 集成测试（对真实 server + echo agent：`send`、`notify wait` 阻塞返回、`notify poll`、`export`、`panel open` 路径输出）。

## 17. 参考仓库与实现来源

本项目为**独立运行实现**，逻辑移植自 ChatACP 仓库；面板视觉/交互参考 cindy 与 dsh。以下为移植/验收时逐条对照的权威来源。

### 17.1 原仓库

| 项 | 值 |
|---|---|
| 路径 | `D:\SDK\ChatACP`（本机工作区） |
| 分支 | `main` |
| 远程 | 无（本地 git 仓库） |
| 定位 | ChatACP VS Code 扩展（worker 子系统 / ACP 客户端 / workflow+Rhai / media/mcp） |
| 与本项目关系 | **移植来源，非运行时依赖**——v3 独立运行，启动时不加载该仓库任何代码 |

### 17.2 关键源码映射（TS 参照 → C# 移植目标）

| ChatACP 源文件 | 本项目对应 |
|---|---|
| `src/acp-module/workers/workerService.ts`（≈4200 行） | `Core/Workers/WorkerService.cs` + `.Api/.Run/.Tool/.Notify/.Records` |
| `src/acp-module/workers/workerDuty.ts` | `Core/Workers/WorkerDuty.cs` |
| `src/acp-module/workers/workerTypes.ts` | `Core/Model/WorkersModel.cs` |
| `src/acp-module/acp/agentArgs.ts` | `Core/Acp/AgentType.cs`（detectAgentType / buildAgentArgs / approvalModeToPolicy） |
| `src/acp-module/acp/mcpServers.ts` | `Core/Acp/`（MCP 注入构造，v3 仅注入指向 server 自身的 `workers`） |
| `src/acp-module/workers/dirtyFileGuard.ts` | `Core/Workers/WritePipeline.cs`（dirty 判定；v3 用 `git status` 替代 EditTracker） |
| `src/acp-module/workers/workflowHost.ts` | `Core/Workflow/WorkflowEngine.cs` |
| `src/acp-module/workers/workflowService.ts` | `Core/Workflow/WorkflowLibrary.cs` |
| `src/acp-module/workers/workflowLibrary.ts` | `Core/Workflow/WorkflowLibrary.cs` |
| `src/acp-module/workers/workerMcpBridge.ts` | `Api/ToolEndpoint.cs` + `Net/WorkersTool.cs` |
| `src/acp-module/workers/ringBuffer.ts` | `Core/Acp/TerminalManager.cs` |
| `src/acp-module/workers/uiSnapshotDiff.ts` | `Core/Workers/WorkerService.Api.cs`（快照/增量） |
| `src/__tests__/rhai/` | `Tests/Workflow/RhaiInterpreterTests.cs`（移植用例） |
| `media/mcp/workers-mcp.mjs` | `server/thirdparty/mcp/workers-mcp.mjs`（vendored，行为不变） |

### 17.3 相关参考目录/仓库

- **`D:\SDK\ChatACP\media\mcp\`**：`workers-mcp.mjs`（vendored 进本项目 `server/thirdparty/mcp/`，workers 注入唯一使用）；`context-mcp.mjs` / `view-image-mcp.mjs` / `wci-mcp.mjs` 独立模式**不注入**（依赖 IDE 宿主，§5.3）。
- **`D:\SDK\ChatACP\acp-extensions\`**：扩展模块（dsh 扩展 / acp-rich-core）——独立模式不解析虚拟 agent（§5.1，agent 仅从 agents.json 解析）。
- **`D:\SDK\ChatACP\docs\design\`**：`2026-08-20-workers-workflow-rhai-scripts.md`（workflow + Rhai 脚本设计，§7 移植范围依据）及 workers 相关历史设计。
- **`D:\SDK\ChatACP\media\acp-workers\`**：`panel.css`（workers 面板样式正本——radius scale / shadow 三档 / 状态徽章语义色 / 玻璃拟态 composer / focus-visible 契约，§12 面板样式改动的出处）、`panel.html` / `panel.js`（面板结构与逻辑参照）。
- **`D:\SDK\cindy`**（本机工作区，只读视觉/交互参考）：面板布局与视觉规范来源。关键参考文件：根 `DESIGN.md`（跳转入口）、`docs/design-rules/cindy-design-system.md`（设计文档索引与版本台账）、`docs/design-rules/DESIGN.md`（权威正本——§2 颜色与语义色、§5 圆角三档/间距系统、§6 深度与零阴影哲学、§14 交互约定与 motion token、§15.12 玻璃拟态、§10 三层 token）。参考要素：OrcaWorkerPanel / RolePillDropdown / 状态徽章语义 / attention 未读点。
- **dsh web（非本仓库）**：三栏 grid / unary RPC + SSE / 滚动契约 / 三层 CSS token。
