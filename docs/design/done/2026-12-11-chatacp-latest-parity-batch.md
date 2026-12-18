# 2026-12-11 ChatACP 最新功能对齐（T1–T4 设计）

> 状态：已完成（2026-12-11 落地，证据见 §10）。对标源 `D:\SDK\ChatACP` HEAD `ebcb8d9`（2026-12-09）。
> 范围：自动化 `trigger: turn` 的 Primary 输出输入（T1，完整对齐含飞书卡片）、`memory_search` 独立工具（T2）、`session_export` 独立工具（T3）、退役 `chatacp-wci` 会话注入（T4）。T5（worker 发图）不在本批。

## 1. 对标结论

| ChatACP 提交 | 功能 | COAX 现状 | 结论 |
|---|---|---|---|
| `54a7c14`（12-02） | `trigger: turn` 作业、Primary 输出三路喂脚本、飞书卡片、`automation_*` 工具 | `AutomationService` 只有 cron 提醒；`TaskRunner` 无 stdin 输入；飞书只有纯文本 webhook | 做 T1（含飞书卡片），`automation_*` 工具不做 |
| `ebcb8d9`（12-09） | `memory_search` / `session_export` 独立工具；退役 `chatacp-wci` 会话注入 | `memory_search` 挂在 `host_context` 且读 `store.json`；无 `session_export`；仍注入 `chatacp-wci` | 做 T2 / T3 / T4 |
| `d91a12a`（12-08） | worker 粘贴发图 | 服务端已有 `images` 参数，桌面端未透出 | T5，另行排期 |

T1–T4 的 ChatACP 语义已在本会话核实到行号，见各节引用。

## 2. T1 自动化 turn 触发与 Primary 输出输入

### 2.1 数据模型

`Services/AutomationService.cs:18` 的 `CronJob` 末尾追加四个可选字段，保持现有 `new CronJob(...)` 少参调用兼容：

```csharp
public sealed record CronJob(
    string Id, string Cron, string Prompt, bool Enabled,
    DateTimeOffset? NextRun, DateTimeOffset? LastRun, string Workspace = "", string Name = "",
    string? Precheck = null, bool ReuseSession = false, int MissedRunGraceMinutes = 0,
    string Trigger = "cron",        // cron | turn
    string? Task = null,            // .vscode/tasks.json 的 label
    string? Script = null,          // 工作区相对路径
    string Input = "");             // 空串 = 未设置；none | primaryOutput
```

约束：

- `Trigger` 非法值回落 `cron`；`Cron` 对 turn 作业可为空串。
- `Task` 与 `Script` 至多一个；两者都为空时该作业维持现有提醒语义（`JobFired` → 填输入框 / 提醒列表）。
- `Input` 空串在解析后归一化：`turn` → `primaryOutput`，`cron` → `none`；显式 `none` / `primaryOutput` 优先。
- `NextRun`：turn 作业恒为 `null`，现有 `Tick`（`AutomationService.cs:280-313`）已按 `NextRun is null` 跳过。
- `PersistLocked`（`:496-556`）与 `ReadDiskJobsLocked`（`:454-492`）增加四个键读写；旧文件缺键时按默认值。

### 2.2 执行链路

`AutomationService` 新增：

```csharp
public sealed record PrimaryTurnOutput(string Text, int TurnId, string? SessionId, DateTimeOffset At);

public PrimaryTurnOutput? LastPrimaryOutput { get; }   // 上限 200_000 字符，对齐 cronScheduler.ts:105
public Task OnPrimaryTurnAsync(string agentText, int turnId, string? sessionId);
```

- 记录 `LastPrimaryOutput` 后，取 `Trigger == "turn" && Enabled && Owns(job)` 的作业，按 `Changed` 列表顺序串行执行。
- 串行化用实例级 `SemaphoreSlim(1,1)`，替代 ChatACP 的 Promise 链；前一个失败只记日志，不打断后一个。
- 作业目标解析：`Task != null` → `Tasks.RunAsync(label, options)`；`Script != null` → `Tasks.RunCommandAsync(script, options)`；两者为空 → 维持 `JobFired` 提醒。
- 超时取作业自身或 `ValidationSettings.TimeoutMs` 默认值；执行结果写 `_log`（成功 / 失败 / 耗时）。
- 不阻塞回合收尾：接入点用 `_ = OnPrimaryTurnAsync(...)`，内部捕获异常。

### 2.3 输入投递（`Services/TaskRunner.cs`）

`TaskRunOptions`（`:23`）扩展：

```csharp
public sealed record TaskRunOptions(
    int TimeoutMs = 600_000, int MaxLogBytes = 0,
    string? InputText = null, string? InputLabel = null,
    IReadOnlyDictionary<string, string>? ExtraEnv = null);
```

`ExecuteAsync`（`:154-248`）在 `InputText != null` 时，对齐 `taskRunner.ts:93-114`：

1. 建 `<ws>/.chatacp/validation/`，写 `primary-input-<sanitize(InputLabel)>-<yyyyMMdd-HHmmss-fff>.txt`；写盘失败设 `CHATACP_PRIMARY_OUTPUT_ERROR`。
2. 环境变量：`CHATACP_PRIMARY_OUTPUT_FILE`、`CHATACP_PRIMARY_OUTPUT_BYTES`；字节数 ≤ 8 KiB 时再设 `CHATACP_PRIMARY_OUTPUT`（`INLINE_INPUT_MAX_BYTES`，Windows 环境块上限 32767）。
3. `psi.RedirectStandardInput = true`；进程启动后先取 stdout / stderr 读任务，再写 stdin 并立即 `Close()`，避免管道阻塞。
4. `ExtraEnv` 合并到 `psi.Environment`，用于 `CHATACP_TURN_ID`。

`RunCommandAsync(string command, ...)` 增加带 `TaskRunOptions` 的重载（当前只有 `:146-152` 两参/三参版本）。

### 2.4 接入点

| 文件 | 改动 |
|---|---|
| `ViewModels/SessionController.cs:507-521` | `finally` 内、`turnSeq > 0 && ok` 时组装 `agentText`（沿用 `:516-519` 的取值）并调 `_host.OnPrimaryTurnCompleted(...)` |
| `ViewModels/SessionController.cs:1055-1064` | `ISessionHost` 增加 `void OnPrimaryTurnCompleted(string agentText, int turnSeq)` |
| `Services/SessionHostAdapter.cs:112-120` | 转发到 `MainWindowViewModel` |
| `ViewModels/MainWindowViewModel.Send.cs` | 新方法按 `state.Runtime` 取对应工作区的 `Automation`，`_ = automation.OnPrimaryTurnAsync(...)` |
| `ViewModels/MainWindowViewModel.Probes.cs:859` | 现有 `JobFired` 订阅保持不变；turn 作业执行脚本时不再发 `JobFired`（除非无 task/script） |

### 2.5 面板

`ViewModels/AutomationPanelViewModel.cs`：

- `CronJobRow` 增加 `TriggerText`（`定时` / `Primary 回合后`）与 `TargetText`（task label / script 路径 / `提醒`）。
- 新建表单增加 `Trigger` 选择与 `Script` 输入；`UpsertJob` / `AddJob` 透传新字段。
- 现有 cron 作业的「下次运行 / 上次运行」显示不变。

### 2.6 飞书卡片（完整对齐）

对齐 `feishuPush.ts` 全文：

- **卡片形态**：`config {enable_forward:true, width_mode:"fill"}` + `header {template, title, subtitle}` + `markdown` 正文 + `hr` + 灰色 `<font color='grey'>meta</font>` + `note {log}`。
- **状态映射**：`passed` → `green` / ✅ / 完成；`failed` → `red` / ❌ / 失败；`error` → `orange` / ⚠️ / 错误；`info` → `indigo` / ✨ / 信息。
- **正文处理**：`normalizeFeishuMarkdown` 把 `| a | b |` 管道表改成 `- 列：值；列：值`（围栏代码内不动）；截断 4000 字符；未闭合围栏补齐。
- **投递链**（每个渠道依次尝试）：OpenAPI（`appId + appSecret + chatId`，`/open-apis/auth/v3/tenant_access_token/internal` → `/open-apis/im/v1/messages?receive_id_type=chat_id`）→ `lark-cli im +messages-send --chat-id … --msg-type interactive --content @<tmp.json> --as bot|user` → Webhook（`msg_type:"interactive"` + 可选 `timestamp/sign`）。返回 `via` 标明成功通道。
- **渠道配置**：`agents.json` 新增 `automation.channels: [{name, webhook?, signSecret?, chatId?, appId?, appSecret?, domain?}]`；保留 `automation.feishuWebhook` 作为单渠道兼容。`CronJob` 新增 `Channels: string[]?`（2026-12-18 起空 = 不推送，`*` / `@all` = 全部启用渠道）。
- **触发时机**：turn 作业脚本执行结束后，正文用 Primary 最后输出；cron 作业仅在声明了 `task`/`script` 时推送。
- **脱敏**：日志只记渠道名与 `via`，不出现 webhook / appSecret。

## 3. T2 `memory_search`

### 3.1 算法（新 `Services/MemorySearch.cs`）

对齐 `src/acp-module/memory/memorySearch.ts` 全文：

```csharp
public sealed record MemoryMatch(string File, int Line, int Column, string Text);
public sealed record MemorySearchResult(
    string Status, string Query, IReadOnlyList<MemoryMatch> Matches,
    int FilesScanned, int FilesMatched, bool Truncated, string? Fallback);

public static MemorySearchResult Search(
    string? workspaceRoot, string query, bool caseSensitive = false, int limit = 50);
```

- 目录 `<ws>/.vscode/.wci/memory`，递归深度 ≤ 8；单文件 > 512 KiB 跳过；行超过 2000 字符截断。
- 相对路径统一正斜杠；排序 路径 → 行 → 列；一行 N 次出现返回 N 条。
- `Status`：`ok` / `empty` / `no_memory_dir` / `no_query`；`Fallback` 文案照 ChatACP（`memorySearch.ts:169` 等）。
- 工具层 `limit` 默认 50、最大 200；实现层上限 2000。
- 大小写匹配用 `ToLowerInvariant`（与 JS `toLowerCase` 在 ASCII 上一致；非 ASCII 差异写入注释）。

### 3.2 工具面

| 文件 | 改动 |
|---|---|
| `Services/McpToolSurface.cs:119-123` | `ToolsCoreAsync` 增加 `case "memory_search"`，参数校验与 `Error("HOST_CONTEXT_BAD_ARGS", ...)` 风格一致 |
| `Services/McBridge.cs` 的 `ToolDefinitions` | `chatacp-tools` 增加 `memory_search` schema：`query`（1–256，必填）、`caseSensitive`、`limit`（1–200）、`cwd` |
| `Services/McpPolicy.cs` | `memory_search` 只读，`RequiresWrite` 返回 false |
| `Services/McpToolSurface.cs:31-35` | `RemoveMemorySearch`：`host_context` 的 `action` 枚举收窄为 `["snapshot"]`；`memory_checkpoint` 按 §6 决策处理 |

`ToolDefinitions` 中 `chatacp-tools` 的 `search` 描述（现写「仓库内代码用 wci_search」）改为「代码/仓库文本用 `memory_search` 或终端 grep」。

### 3.3 编排摘录

`ViewModels/MainWindowViewModel.Send.cs:706-723` 的 `BuildOrchestratorStoreExcerpt` 改为移植 `orchestrator/storeExcerpt.ts`：

- token 切分：拉丁 `[A-Za-z0-9_.-]{2,}` 转小写；CJK 连续片段取相邻二元组。
- 每个 token 调 `MemorySearch.Search(cwd, token, caseSensitive:false, limit:80)`，按 `file:line:column` 合并去重。
- 预算 `max(1000, maxStoreChars)`，逐行拼 `- {file}:{line}:{col} {text}`，超预算停止。
- 标题固定 `## memory 匹配（.vscode/.wci/memory）`；无命中返回空串。
- 失败时保留现有 `AddLog("编排：会话记忆检索失败，已跳过摘录：…")`。

## 4. T3 `session_export`

### 4.1 服务（新 `Services/SessionExportService.cs`）

```csharp
public sealed record SessionExportResult(
    bool Ok, string? Path, string? RelativePath, string? SessionId, string? AgentName,
    int Records, long Bytes, string? ExportedAt, string? Error);

public Task<SessionExportResult> ExportAsync(
    string workspace, string caller, bool includeThoughts = true, CancellationToken ct = default);
```

- 输出 `<workspace>/sessions-export/session-export-<yyyy-MM-ddTHH-mm-ss>.md`。
- 正文复用 `ViewModels/MainWindowViewModel.History.cs` 的 `AppendTranscriptMarkdown`；抽取为静态方法供服务与按钮共用。
- `caller` 为 `primary` 时导出当前会话；为 `worker:<id>` 时从 `WorkerPool` 取该 worker 会话，沿用 `MainWindowViewModel.Overlays.cs` 的 worker 导出头部（多 `- worker` / `- cwd`）。
- 错误：`NO_WORKSPACE`（无工作区）、`NO_SESSION`（无会话）、`WRITE_FAILED`（写盘异常）。
- 时间戳用本地时间，格式 `yyyy-MM-ddTHH-mm-ss`（与 ChatACP 一致）。

### 4.2 工具面

- `chatacp-tools` 增加 `session_export`：`includeThoughts`（默认 true）、`cwd`。
- `ToolDefinitions` 描述写明「导出 caller 自己的会话」。
- 权限：只读（写文件不算仓库写），`RequiresWrite` false。

### 4.3 与现有按钮的关系

现有按钮写 `.vscode/exports/coax-<stamp>.md`（`MainWindowViewModel.History.cs` `ExportAsync`），worker 侧写 `.vscode/exports/<slug>-export-session_-<stamp>.md`。设计上把两者切到 `SessionExportService` 的 `sessions-export/` 目录，文件名与工具统一；是否切由 §6 决策。若保留旧目录，工具仍必须写 `sessions-export/`。

## 5. T4 退役 `chatacp-wci` 会话注入

| 落点 | 改动 |
|---|---|
| `server/ChatACP.WorkerServer.Core/Acp/AgentManager.cs` `BuildSessionMcpServers` | 删除 `entry.Wci` 触发的 `chatacp-wci` 注入；`chatacp-context` 的注入条件保持现状 |
| `ViewModels/MainWindowViewModel.Agent.cs` `WantedMcpNames` | 不再因 `Wci.Config.Enabled` 加入 `chatacp-wci` |
| `ViewModels/MainWindowViewModel.Agent.cs` `AllowedForAgent` | `wci` 配置不再映射出服务器 |
| `Services/McpToolSurface.cs` `FilterServers` | agent 侧集合不含 `chatacp-wci`；`ToolsAsync` 的 `chatacp-tools` 仍然可见 |
| `Services/McBridge.cs` | 保留 `wci` handler 与 `ToolDefinitions("chatacp-wci")`，供 HTTP `/call {name:"wci"}` 手动入口 |
| `Services/McpPolicy.cs:29` | `chatacp-wci` 写策略保留（手动入口仍走） |
| `server/thirdparty/mcp/context-mcp.mjs` | 保留；`/call` 的 `wci_*` 仍可用 |
| `server/ChatACP.WorkerServer.Tests/Acp/McpInjectionTests.cs:110-140` | `Wci_Entry_Requires_Bridge_Coordinates` 改为断言不注入；context 注入断言保留 |

`ViewModels/MainWindowViewModel.Agent.cs` 的 `BuildSessionMcpServers` 仍调用 `WantedMcpNames`，改动集中在上表三个函数。

## 6. 已定决策

1. **`store.json` 与 `MemoryStore`**：采用退役——删除 `host_context` 的 `memory_checkpoint`，`ChangeTracker` 停止写决策记忆。`MemoryStore` 类型本身保留（读取旧文件与共享文件的能力仍在），只是不再作为 `memory_search` 的数据源。
2. **本批范围**：B。T1–T4 加飞书卡片正文与 `channels`。
3. **T5 worker 发图**：下批。
4. **导出目录**：现有按钮保持 `.vscode/exports/`（不改变用户可见行为）；`session_export` 工具写 `sessions-export/`，与 ChatACP 一致。

## 7. 实施顺序

1. `TaskRunner` 输入投递（stdin / 文件 / env）与 `RunCommandAsync` 重载。
2. `CronJob` 四字段 + 读写兼容 + `UpsertJob` / `AddJob` 透传。
3. `AutomationService.OnPrimaryTurnAsync` + 会话接入 + 面板字段。
4. `FeishuCard` 服务（卡片构建 / 规范化 / 三路投递）+ `channels` 配置 + turn 作业推送。
5. `MemorySearch` + 工具面 + 编排摘录替换。
6. `SessionExportService` + 工具面 + 按钮接线。
7. 退役 `chatacp-wci` 注入 + server 测试同步 + 工具描述改写。
8. 构建、定向单测、探针与 Spike 收尾。

每步单独可编译；第 3、4、6 步各自带一次 `build.ps1 -Dev -Fast`。

## 8. 验收

- `pwsh -File build.ps1 -Dev -Fast` 退出码 0，0 warning。
- `pwsh -File build.ps1 -Tests`：server 与桌面端测试项目全绿。
- 端到端：重启桌面端后 `tools/list` 出现 `memory_search` 与 `session_export`，且不含 `chatacp-wci`；各调用一次返回预期 JSON。
- 端到端：一条 `trigger: turn` 作业在真实回合结束后产出入参文件，内容与助手正文一致。
- 端到端：飞书卡片在 `webhook` / `lark-cli` / `OpenAPI` 任一可用渠道送达；`via` 与状态色、标题、正文、meta 行正确。
- 不回归：`Coax.Spike` R1 / R2（`CronReminders`）；现有 `chatacp-tools` 工具描述无漂移。

## 9. 风险与回滚

- **stdin 死锁**：写入与读 stdout 的时序必须按 §2.3 处理；用例覆盖 40 KB 大输出。
- **环境变量上限**：内联阈值 8 KiB，超出只走文件与 stdin。
- **`cron.json` 并发**：现有 `rev` 合并与跨进程写锁保留，新字段参与整表读写。
- **退役注入影响**：`agents.json` 里 `wci: true` 的 agent 将失去 `wci_*` 工具；手动 `/call` 与面板仍可用。发布说明需写明。
- **回滚**：四块改动互相独立（T1 数据模型 / T2 新服务 / T3 新服务 / T4 注入删除），可单独回退；`cron.json` 新字段为可选，旧版本读新文件会忽略。

## 10. 落地记录（2026-12-11）

### 10.1 改动文件

| 块 | 文件 | 内容 |
|---|---|---|
| T1 | `Services/TaskRunner.cs` | `TaskRunOptions.InputText / InputLabel / ExtraEnv / InlineInputMaxBytes`；stdin 在启动读取器之后写入；`input` 目录落盘 + 环境变量三路投递；`LogPath` 与 `validation/<label>-<utc>.log` |
| T1 | `Services/AutomationService.cs` | `CronJob` 增 `Trigger / Task / Script / Input / Channels`；`FireTurnJobAsync` / `ExecuteJobAsync`；`OnPrimaryTurnAsync` 由成功用户回合调用 |
| T1 | `Services/FeishuCard.cs` | 新文件：卡片构建 / Markdown 规范化（表格转「列：值」）/ 4000 字截断 / OpenAPI → `lark-cli` → webhook 三路投递（webhook 支持 `sign`） |
| T1 | `ViewModels/AutomationPageViewModel.cs`、`AutomationPanelViewModel.cs`、`Views/AutomationPageView.axaml` | 触发方式（定时 / Primary 回合后）、执行目标、喂给脚本的输入、飞书渠道 |
| T2 | `Services/MemorySearch.cs` | 新文件：`.vscode/.wci/memory` 字面检索，深度 ≤ 8、单文件 512 KiB、行 2000 字、状态 `ok/empty/no_memory_dir/no_query` |
| T2 | `Services/McpToolSurface.cs`、`McpBridge.cs` | `memory_search` 成为 `chatacp-tools` 一等工具；`host_context` 收为仅 `snapshot`；`search` 描述改写 |
| T2 | `Services/ChangeTracker.cs`、`WorkspaceRuntime.cs`、`MainWindowViewModel.Send.cs` | Keep 不再写 `store.json`；编排摘录改用目录检索 |
| T3 | `Services/TranscriptMarkdown.cs`、`SessionExportService.cs` | 新文件：会话流 → Markdown 冻结（`## 👤 user` / `## 🤖 assistant` / `> 💭` / `- 🔧 [status]`）；导出写 `<工作区>/sessions-export/session-export-<stamp>.md` |
| T3 | `Services/McpToolSurface.cs`、`WorkspaceRuntime.cs`、`MainWindowViewModel.History.cs` / `.Probes.cs` / `.Overlays.cs` / `.cs` | `session_export` 工具注册与按 caller / workerId / cwd 解析会话；三个按钮路径共用 `TranscriptMarkdown`（按钮仍写 `.vscode/exports/`） |
| T4 | `server/.../Acp/AgentManager.cs`、`MainWindowViewModel.Agent.cs`、`Services/McpToolSurface.cs` | 会话不再注入 `chatacp-wci`；`entry.wci` 只保留 host_context 自动带上；`FilterServers` 抽出 `WantedServers` |
| T4 | `McpBridge.cs`、`McpPolicy.cs` | 保留 `chatacp-wci` 的 `ToolDefinitions`、`/call {name:"wci"}` 与写策略（手动入口） |

### 10.2 实现中与设计的差异

- `SessionExportService` 改为构造注入 `(caller, workerId, cwd) → snapshot` 解析委托，服务本身不依赖 ViewModel；按钮路径仍由 VM 拼头部。
- `McpToolSurface.WantedServers(role, injectMcpToPrimary)` 抽成静态方法，供单测直接断言注入集合。
- `host_context` 的 `memory` 段改为 `{ dir, store, storeRetired: true, note }`：`store.json` 退役后 `count / recent` 恒为 0，按 ChatACP 的 snapshot-only 口径去掉。
- T3 文档里 `ExportAsync(workspace, caller, ...)` 的签名落为 `new SessionExportService(workspace, resolve).ExportAsync(caller, workerId, cwd, includeThoughts, ct)`。

### 10.3 证据

| 项 | 结果 |
|---|---|
| `pwsh -File build.ps1 -Dev -Fast` | `Build succeeded`，0 Warning / 0 Error（含测试的全量构建与本轮最后两次增量构建一致） |
| `pwsh -File build.ps1 -Tests` | server `ChatACP.WorkerServer.Tests` 628 passed / 0 failed；desktop `Coax.Desktop.Tests` 188 passed / 0 failed |
| 新增单测 | `McpSurfaceParityTests`（5）：工具清单含 `memory_search` / `session_export`，`chatacp-context` 仅 `host_context` + `ask_user`，注入集合四角色 × 两开关均不含 `chatacp-wci`；`MemoryAndExportTests`（6）：递归检索 / 大小写 / limit 截断 / 三种状态，导出头部与思考开关，`NO_WORKSPACE` / `NO_SESSION`，Keep 不写 `store.json` |
| `Coax.Spike r1` | `RESULT: PASS`，R1-SUMMARY 28/28，含 `R9-CRON-OVERWRITE-MERGED` |
| `Coax.Spike r2` | `RESULT: PASS`，36 项 PASS / 0 FAIL（回合绑定、队列归属、溢出、注入故障、cron 提醒） |
| 未验证 | 真实 grok 会话的端到端 `tools/list`、飞书三渠道实际送达、`trigger: turn` 作业在真实回合后的入参文件 |

### 10.4 Spike r2

本环境单条命令有 60 s 上限，`r2` 全程约 9 min：用 `Start-Process` 脱离父进程把输出重定向到临时日志，再分段轮询。结果：

- R2 回合绑定：`R2-ARM-*` / `R2-TURN-*` / `R2-ABORT-BINDING` / `R2-SEND-TARGET` 全 PASS（同一回合只触发一次、别的会话不触发）。
- R3 归属：`R3-QUEUE-OWNER` / `COUNTER` / `TURN` / `PENDING` 全 PASS。
- R5 / R6：profile 保留、队列合并 / 顺序 / 指标、4.2 MB 溢出、注入写盘 / 读盘 / 解析故障全部 PASS。
- R8 cron 提醒：`R8-DELIVERY-KEEP-DRAFT` / `-STATE` / `-NONE` / `R8-REMINDER-CLEAR` 全 PASS。
- 末行 `RESULT: PASS`。

