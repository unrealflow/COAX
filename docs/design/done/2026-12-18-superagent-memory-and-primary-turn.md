# Super agent 读记忆、turn 作业手动运行输入、Primary 回合发送复核（2026-12-18）

> 状态：已完成。三条需求均落地；编译 0 warning / 0 error，新增单测 16 通过，Superagent 定向回归见 §6。
> 需求原话：
> 1. 对标 Grok Build 源码，提供工具让 super agent 可以读取指定工作区的记忆。
> 2. Coax 自动任务类型为 Primary 回合结束时触发时，用户点击直接运行可以让其从激活的含已完成消息的工作区会话任选一个的最后一条消息作为脚本输入，没有激活会话时使用默认字符串作为输入。
> 3. 对标 ChatACP 复核 Primary 回合结束时发送的全流程逻辑。

## 1. 结论摘要

1. 新增三个只读工具 `memory_list` / `memory_get` / `memory_search`，直接读 Grok Build 的
   memory-v2 存储（`~/.grok/memory-v2/global` 与 `workspaces/<slug>-<hash8>`），按工作区解析目录，
   不复制记忆系统、不写索引、不触发 `/dream`。
2. turn 作业「直接运行」不再依赖进程内的 `LastPrimaryOutput`：窗口宿主从目标工作区已驻留且最近回合完成的
   会话里取最后一条回答（当前会话优先，其次按标签从后往前）；没有可用会话时喂
   `AutomationService.DefaultTurnRunNowInput`（`（无激活会话）`）。`@all` 作业遍历所有驻留工作区。
3. 按 ChatACP `cronScheduler.onPrimaryTurn / executeJob` 逐个对照，补齐四处差异：本回合作业拿完整正文
   （落盘才截 200K）、同一作业运行中跳过、turn 触发写回 `lastRun`、空回答也推卡片占位、卡片 meta 增加 agent。

## 2. 需求 1：Super agent 读取指定工作区的 Grok 记忆

### 2.1 Grok Build 源码事实（本会话核对）

| 事实 | 出处 |
|---|---|
| 记忆工具是 `memory_search` + `memory_get`；输入分别是 `query/max_results/min_score` 与 `path/from/lines` | `crates/codegen/xai-grok-tools/src/implementations/memory/{search_tool,get_tool,types}.rs` |
| `memory_get` 输出 `**File:**` / `**Lines:**` 头 + `行号→正文`（1 基，末行换行也编号） | 同上 `get_tool.rs` |
| memory-v2 目录：`global/`、`workspaces/<project>-<hash8>/`，每域有 `MEMORY.md`、`topics/`、`observations/_inbox/` | `docs/user-guide/13-memory.md`；`crates/codegen/xai-grok-memory/src/v2.rs`、`storage_v2.rs` |
| 工作区目录名：有 `origin` 远端时 `slug(仓库名, 40) + '-' + blake3(org/repo)[..8]`；无仓库时用规范路径与目录名 | `crates/codegen/xai-grok-memory/src/storage.rs`：`compute_workspace_hash` / `extract_repo_identity` / `normalize_remote_url` / `slugify` |
| `memory_search` 走 FTS + 向量；`memory_get` 直接读文件 | `crates/codegen/xai-grok-memory/src/backend.rs`：`search` / `get` |

### 2.2 Coax 落点

- `Services/Superagent/GrokMemoryStore.cs`：只读存储层。
  - 目录名按 Grok 源码复刻；`$GROK_HOME` 优先，否则 `~/.grok`。
  - BLAKE3 为单 chunk 实现（`Services/Superagent/Blake3.cs`，输入上限 1024 字节），
    用官方向量 `""` / `"abc"` 校验；本机 `unrealflow/COAX` 算得 `0ba23b7e`，与
    `~/.grok/memory-v2/workspaces/coax-0ba23b7e` 一致。
  - `List` 返回两个作用域的 `MEMORY.md`（16K 上限）、topics 与 inbox 文件元数据；`Read` 返回带行号正文；
    `Search` 是字面、大小写不敏感检索，扫 `topics/` 与 `observations/_inbox/`。
  - 路径只接受作用域内 `.md`；拒绝绝对路径、盘符、`..`、`.`，并做根前缀校验。
- `Services/Superagent/SuperagentTools.cs`：三个工具。
  - `memory_list(workspace?, scope="all")`：省略 workspace 时取当前激活工作区。
  - `memory_get(path, workspace?, from?, lines?)`：路径可带 `global/` / `workspace/` 前缀；
    无前缀时先找工作区、再找全局。
  - `memory_search(query, workspace?, scope="all", limit?)`：返回 `scope/path/line/text`。
- 系统提示的工具清单同步加入三个名字；未把记忆正文注入 system，仍由模型按需调用。

### 2.3 与 Grok 的差异（有意）

- 检索是字面匹配，不含 FTS 索引与嵌入向量；Coax 不维护第二套记忆索引。
- 只读：不提供写记忆 / `/remember` / `/dream`，避免与 Grok 的捕获与整合竞争。
- 只读 `.md`；`memory_state.sqlite`、索引库等状态文件不暴露给模型。

## 3. 需求 2：turn 作业「直接运行」的脚本输入

### 3.1 行为

- 触发条件：自动化作业 `trigger=turn`，用户在自动化页点「直接运行」→ `AutomationService.FireNow` →
  `FireTurnJobAsync`。
- 输入来源（窗口宿主注入 `AutomationService.TurnRunNowInputProvider`）：
  1. 目标工作区的当前会话，若回合已结束且最后一条回答非空；
  2. 否则该工作区其余驻留会话，按标签顺序从后往前；
  3. `@all`：按上述规则遍历所有驻留工作区。
- 「含已完成消息」的判定：`!Busy` 且 `TurnAnswerSegment.Of(rows, TurnAssistantText)` 非空
  （取最后一个工具 / 计划边界之后的回答段，与回合结束上报同口径）。
- 没有可用会话：喂 `DefaultTurnRunNowInput = "（无激活会话）"`；
  `input=primaryOutput` 时它作为脚本 stdin / 临时文件 / 环境变量正文。
  纯推送（无 task / script）的 turn 作业不用默认正文冒充卡片内容：没有会话回答时只记跳过日志。
- 无窗口宿主（探针 / 测试）未注入 provider：回退到进程内最近一次 Primary 输出，再回退默认正文。

### 3.2 相关代码

- `Services/AutomationService.cs`：`TurnRunNowInputProvider`、`DefaultTurnRunNowInput`、`FireTurnJobAsync`。
- `ViewModels/MainWindowViewModel.AutomationTurn.cs`：`LastCompletedTurnForAutomationOnUi`、
  纯选择逻辑 `FindCompletedTurn(IReadOnlyList<SessionRuntime>, SessionRuntime?)`、`SameWorkspace`。
- `ViewModels/MainWindowViewModel.Probes.cs`：每个工作区创建 `AutomationService` 时注入 provider
  （非 UI 线程经 `IUiDispatcher.InvokeAsync` 回 UI）。
- `ViewModels/AutomationPageViewModel.cs`：成功 / 失败状态文案改为「激活会话的最后一条回答」。

## 4. 需求 3：Primary 回合结束发送的全流程复核

### 4.1 ChatACP 基准

`cronScheduler.ts`：

- `onPrimaryTurn`：只由真实用户回合调用；记录 `agentText`（截断 200K）后，按启用顺序把 turn 作业串成
  promise 链（前一条失败不断链）。
- `executeJob`：同一作业 `running` 时跳过；开跑即更新 `lastRunAt`；`input=primaryOutput` 时把
  Primary 正文作为 `inputText`；turn 作业**总是**推卡片，正文为空时用 `_(本轮 Primary 无文本输出)_`；
  meta 依次是 `session`、`agent`、`turn #N · 秒数`；turn 作业不跑 `runAgent` 段。
- `runJobNow`：手动运行可带 `primaryText`，不带时按 `input` 配置回退 `lastPrimaryOutput`。

### 4.2 Coax 对照与整改

| 项 | 整改前 | 整改后 |
|---|---|---|
| 本回合作业正文 | 存盘截断值也用于本回合作业 | 作业拿完整正文；只有 `LastPrimaryOutput` 截 200K |
| 重复触发 | `_turnGate` 串行排队，同一作业会重复跑 | `_runningTurnJobs` 按 `id|workspace` 去重，运行中跳过并记日志 |
| `lastRun` | 只有 cron / 手动触发写 | turn 自动触发也 `MarkJobRun`（共享表 + 持久化 + `Changed` 通知） |
| 空回答卡片 | 不推卡片，退化为提醒 | 有渠道 / `@all` 时推 `_(本轮 Primary 无文本输出)_` |
| 卡片 meta | `session` + `turn #N · 秒数` | 增加 `agent: <name>`（`PrimaryTurnOutput.AgentName`） |
| 失败 / 运行中日志 | 无 | 运行中跳过、取会话输入失败都写 automation 日志 |
| `input=none` | Coax 不喂正文 | 保持不喂（比 ChatACP 的 turn 分支更严格，按配置语义） |
| 空渠道 | Coax 空 = 不推送（2026-12-18 改；此前为全部启用渠道） | 与 ChatACP 对齐，见 `done/2026-12-18-channels-empty-means-no-push.md` |

其余链路逐段核对无差异：仅成功用户回合触发（auto-continue / 宿主回合的 `revisionEligible=false` 不触发）、
按工作区归属执行、串行执行且单条失败不断链、turn 作业跳过 agent 段、`CHATACP_TURN_ID` 环境变量、
卡片状态 `passed/failed` 与脚本退出码一致。

## 5. 验证

- `pwsh -File build.ps1 -Dev -Fast`：Build succeeded，0 warning / 0 error（2026-12-18）。
- `dotnet test ... --filter "FullyQualifiedName~GrokMemoryTests|FullyQualifiedName~AutomationTurnInputTests"`：
  16 passed（BLAKE3 官方向量、`coax-0ba23b7e`、远端 URL、slug、双作用域列举 / 读取 / 检索 / 路径拒绝；
  当前会话优先、跳过运行中 / 空回答、取最后一条回答）。
- Superagent 定向回归：`dotnet test ... --filter FullyQualifiedName~Superagent` 见 §6。
- 探针 `SA2b/tools` 增加 `memory_list` / `memory_get` / `memory_search` 断言。

## 6. 验收记录

- `pwsh -File build.ps1 -Dev -Fast`：Build succeeded，0 warning / 0 error（2026-12-18）。
- 新增单测：`GrokMemoryTests` + `AutomationTurnInputTests` 共 16 通过。
- 定向回归：`--filter "FullyQualifiedName~Superagent|FullyQualifiedName~Automation"` 217 通过。
- 全量：`dotnet test desktop/Coax.Desktop.Tests` 683 通过 / 0 失败（45 s）。并行负载下
  `RowMemoryTests.ToolRow_LargeJson_KeepsSingleBodyCopy` 出现过一次分配阈值抖动；单跑通过，
  与本轮改动无关（未触碰 `ToolRow` / `ToolOutputStore`）。
- `pwsh -File scripts/agent/probe.ps1 shot superagent -Full`：20/20，exit 0（`SA2b/tools` 已包含三个记忆工具）。
- 真实存储：临时用例对 `D:\SDK\COAX` 调用 `List` / `Read` / `Search`，命中
  `~/.grok/memory-v2/workspaces/coax-0ba23b7e`（90 个 topic），读取与检索成功；用例已删除，未入库。

## 7. 残余与边界

- 记忆检索不含 FTS / 向量与访问计数；大量 topic 时 `memory_list` 单域上限 500 条、索引 16K。
- 工作区目录名依赖 `git remote get-url origin`；仓库改过 origin 时旧目录不会自动迁移（与 Grok 的
  hash 规则一致，旧目录由 Grok 自己回收）。
- 符号链接工作区按 `Path.GetFullPath` 计算，未解析最终链接目标；与 `dunce::canonicalize` 在链接路径上可能不同。
- 手动运行使用当前已加载会话；历史里已卸载的会话不参与选择。
