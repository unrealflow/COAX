# ChatACP 最新提交对照 Coax：成熟度核查、缺口合并与缺陷修复（round-2）

- 取数时间：2026-12-01
- ChatACP 源码：`D:\SDK\ChatACP`，`git rev-parse HEAD` = **`02541bb6f25da6311dc4c448c25792c4fb5a9cae`**
- 台账上轮记录 HEAD：`49ea2a0`（本轮实测已前进 2 条：`9ce8aab`、`02541bb`）
- Coax 工作树基线：`e893537`（本轮全部改动为未提交工作树）
- 安装引用：`C:\Users\Administrator\.vscode\extensions\chatacp.chatacp-0.24.6`

> 验收目标里写的 `desktop\build.ps1` 在仓库中不存在；唯一入口是仓库根 `build.ps1`（与 `AGENT.md` §7 一致）。本轮的编译证据全部来自根 `build.ps1`。

---

## 0. 结论摘要（7 条验收目标对照）

| # | 目标 | 结论 | 证据位置 |
|---|------|------|----------|
| 1 | ChatACP 最近提交逐条清单 | 取 10 条（`02541bb` 最新），含 hash / 标题 / 改动面 / 要点 | §1 |
| 2 | 每条判定 Coax 是否存在，三分类 + 代码证据 | **10 条每条只归一类**；逐条给文件路径与符号，混合结论已拆成单条判定 | §2 |
| 3 | 全部「缺失」项的合并评估与理由 | 逐项评估：新提交增量 + `F-VI-2/4`、`F-BUD-1~9`、`F-ORC-4`、`F-DIFF-2`、`F-FS-1`、`F-PTY-1`、`F-TRM-2`、`F-CMP-1~5`、worker 写入基线；无「待定」 | §3 |
| 4 | 判定需要合并的全部实现 | 编排面板化（含后台工作区状态推送与切工作区补投影）、细调并入、复核 FAIL 真回合、Goal 回执（取 `Arm` 结果）、后台 FAIL 复核回路按所属工作区建、会话上下文、worker 微调、view_image raw/llm/PDF、终端 tombstone、diff 基线、worker 写入基线、16 MiB 图片闸门 | §4、§11 |
| 5 | 审计发现的 Coax 缺陷全部修复 | `D-01`~`D-20` + `B-01/B-02` 全部结清：修复 21 条（`D` 19 条 + `B` 2 条），证伪 1 条（`D-15`）；round-01 / round-02 评审新发现的后台面板、Goal 回执与后台回路归属也已修复，分别由 `BG-SNAPSHOT` / `R2-ARM-RECEIPT` / `BG-REVIEWLOOP-OWNER` 断言 | §5 |
| 6 | 编译 0 error + harness exit=0 / stderr 0 字节 | 根 `build.ps1` 0 warning 0 error；`r1/r3/turn/orc/agent-terminal` + 新增 `view_image/worker-baseline` 全部 exit=0、stderr=0；补充 `r2` 35 条 PASS；mock 取证 `png=113`、`err=0`、`BG-SNAPSHOT` / `BG-REVIEWLOOP-OWNER` PASS | §6 |
| 7 | 结论与证据写入本文档 | 本文档；差异说明见 §7；r27 交付说明见 §8；reviewer 逐条回应见 §9 | 全文 |

---

## 1. 提交清单

`git log -10 --date=short --pretty=format:"%h|%ad|%s"` 原文结果：

| # | hash | 日期 | 标题 | 改动面 |
|---|------|------|------|--------|
| 1 | `02541bb` | 2026-12-01 | feat(orchestrator): 编排中用户补充并入主任务；复核 FAIL 锚点丢失仍开启 Goal | 37 文件，+2111 / -279 |
| 2 | `9ce8aab` | 2026-11-26 | feat(orchestrator): 取消独立状态气泡，编排状态并入 Goal/Plan 面板 | 18 文件，+613 / -531 |
| 3 | `49ea2a0` | 2026-11-23 | chore: 脱敏 leader 相关测试与设计文档中的本机用户名 | 2 文件，+8 / -5 |
| 4 | `1ee6baf` | 2026-11-23 | feat(leader+orchestrator): Grok 共享 leader 实例 + 编排主任务直发 Primary | 71 文件，+10510 / -1127 |
| 5 | `db35ad9` | 2026-11-20 | feat: 任务编排助手 MVP（Ctrl+Shift+Enter 规划 → 工作流 → Goal 核对） | 31 文件，+5892 / -48 |
| 6 | `f9595c6` | 2026-11-19 | fix: 内置 MCP 握手超时自愈 + 终端 PTY 跨会话按 cwd 复用 + 压缩记忆提示词改中文 | 8 文件，+754 / -40 |
| 7 | `15ee8df` | 2026-11-17 | feat: Grok compaction summary card + compaction memory digest | 22 文件，+2599 / -935 |
| 8 | `22cb200` | 2026-11-14 | feat(exthost): 扩展宿主内存预算治理（P0/P1/P2）+ 回合末 JSON 卡片 | 60 文件，+5245 / -276 |
| 9 | `93fef63` | 2026-11-13 | feat(view_image+review-loop): 图片读取引导 view_image、默认 raw；Goal/Plan 面板开关与灰色取消态 | 21 文件，+567 / -149 |
| 10 | `959f723` | 2026-11-11 | feat(music): 音乐面板 + 中央 mpv daemon；日志改文件镜像并移除崩溃辅助内存记录 | 108 文件，+32295 / -673 |

改动面来自 `git show --shortstat`；文件数为 `git show --name-only` 的非空行数。

### 1.1 两条新提交的功能要点（第一手 `git show -s --format=%B` + diff）

**`9ce8aab`**

- 删除 `orchestratorCard` 的转录行语义：`orchestratorStatus` 成为单一活动快照，从 `TRANSCRIPT_MUTATING_TYPES` 移除，不再写入 transcript。
- 编排状态整体进入 Goal/Plan 面板：折叠 pill 显示「完成数/总数 + spinner」，Primary 结算即时写 plan 并推状态；worker 终态由订阅推送。
- webview ready 后 `replayStatuses()` 只回放当前活动计划。
- verdict 解析接受 `requirement` 别名、`p0/p1/p2` 对象条目归一为字符串。
- 测试改名 `orchestratorCard.test.tsx` → `orchestratorPanel.test.tsx`。

**`02541bb`**

- 编排运行/复核期收到用户发送 → 当作对主任务的细调：取消在途通道回合、采纳下一用户回合、合并 Primary 结果，验收 Goal 不变。
- 复核 FAIL 时**先** arm Goal，**再**注入修复要求；锚点（`u24`）被挤出仍开 Goal（`setAssistantGoal` 改为返回 `boolean`，锚点只是起点，不是门槛）。
- `plan.detail` 记录实际发生的事（被采纳的补充、Goal 是否武装）。
- 同提交还带出：会话摘要（6000 总预算 / 900 单条）、worker 步骤微调（`MAX_WORKER_REVISIONS = 4`）、显式取消的失败结算、`diffBaseline.ts` 的 `resolveDiffBefore`、Windows 路径匹配、`writeGuard.ts` / `workerService.writeBaselines` 的写入守卫与写前基线。
- 常量：`MAX_PLAN_REVISIONS=4`、`REVISION_TURN_TIMEOUT_MS=900_000`、`PRIMARY_TEXT_MAX_CHARS=24_000`、`MAX_REVIEW_REVISIONS=2`。

---

## 2. 逐条三分类结论与代码证据

分类口径（每条只取一类，不写「部分已有、部分缺失」这种混合结论）：

- **完整且成熟**：主路径 + 边界（取消 / 重连 / 回放 / 切换）+ 可诊断面都在，且有测试或 harness 覆盖。
- **已实现但有缺陷**：功能存在，本轮核对发现具体缺陷点；括号内注明本轮是否已修复。
- **缺失**：Coax 无对应功能，或只有不可复用的相邻能力。逐项合并评估见 §3。

| # | 提交 | 唯一分类 |
|---|------|----------|
| 1 | `02541bb` | **已实现但有缺陷**（`P1-A/B/C` 与 diff 基线缺口均已修，§11） |
| 2 | `9ce8aab` | **完整且成熟** |
| 3 | `49ea2a0` | **完整且成熟**（纯测试 / 文档脱敏，无功能面需要实现） |
| 4 | `1ee6baf` | **已实现但有缺陷**（`D-03/04/06/07/09/20` 已修） |
| 5 | `db35ad9` | **已实现但有缺陷**（`D-01/05/13/17/18/19` 已修） |
| 6 | `f9595c6` | **缺失**（PTY 按 cwd 复用与压缩提示词中文均无对应实现；MCP 握手自愈不适用） |
| 7 | `15ee8df` | **缺失** |
| 8 | `22cb200` | **已实现但有缺陷**（预算子项部分落地；缺项已在 §3 逐条评估） |
| 9 | `93fef63` | **已实现但有缺陷**（view_image 原只有 `data/ocr`，本轮补 `raw/llm/PDF`） |
| 10 | `959f723` | **缺失** |

### 2.1 `02541bb` 编排中用户补充并入主任务 + FAIL 先 arm Goal

**分类：已实现但有缺陷（本轮已修）。**

| 能力 | Coax 落点 | 证据 |
|------|-----------|------|
| 编排中用户发送按微调采纳 | `Services/Orchestrator/OrchestratorService.cs` `OnUserSend` / `AdoptPendingRevisionsAsync`；`MaxPlanRevisions=4`、`RevisionTurnTimeoutMs=900_000`、`PrimaryTextMaxChars=24_000` | `OrchestratorService.cs` 同名符号 |
| 等待「下一用户回合」 | `ViewModels/SessionController.cs` `UserTurnSeq` / `WaitForUserTurnAsync` / `UserTurnRecord`；端口接线 `MainWindowViewModel.WaitForOrchestratorUserTurnAsync` | `SessionController.cs` 同名符号 |
| 合并的是助手交付 | `UserTurnRecord.AgentText`（回合末取 `runtime.AssistantRow.Text`）；`OrchestratorUserTurn.Text` 传 `record.AgentText`，用户原话单独在 `Prompt` | `SessionController.cs` `NoteUserTurn`；`MainWindowViewModel.cs` `WaitForOrchestratorUserTurnAsync` |
| 复核被打断后重新送审（≤2 轮） | `ReviewWithRevisionsAsync`、`MaxReviewRevisions=2` | `OrchestratorService.cs` 同名符号 |
| 会话上下文摘要进入 planner / 复核材料 | `Services/Orchestrator/OrchestratorSessionDigest.cs`（6000 / 900）；`OrchestratorPlanner.BuildPlanningPrompt(..., sessionContext)`；`OrchestratorPlan.CompilePlanToRhai(..., sessionContext)`；`WriteReviewMaterial` | `OrchestratorSessionDigest.cs` 全文件 |
| FAIL 先 arm Goal 再注入 + 回执 | 端口 `SetGoal` 为 `Func<string,bool>`；FAIL 分支先 `SetGoal` 再 `InjectRepairAsync`，`detail` 写实际结果 | `OrchestratorService.ExecuteAsync`；`MainWindowViewModel.SetOrchestratorGoal` |
| FAIL 后真的发起修复回合 | `InjectOrchestratorRepairAsync` → `SendTextAsync(text, target: session, revisionEligible: false)`；回合结束由已武装的 `ReviewLoopService` 再送审 | `MainWindowViewModel.cs` `InjectOrchestratorRepairAsync`；`OrchestratorService.InjectRepairAsync` |

**本轮修正的缺陷（P1-A/B/C）**

- `P1-A`：FAIL 原来只写 `AddLog` + `SystemRow`，没有发起回合。现在 `InjectOrchestratorRepairAsync` 直接把复核意见作为宿主回合发给编排绑定的会话（`PromptKind=orchestrator` 语义，`revisionEligible:false`），回合结束后复核回路自动再送审。
- `P1-B`：细调合并原来把 `UserTurnRecord.Text`（用户那句补充）当 Primary 交付。现在记录里 `Text`=用户原话、`AgentText`=助手交付，编排合并只取 `AgentText`（对齐 ChatACP `index.ts` 的 `s.agentText`）。
- `P1-C`：`revisionEligible` 从调用方一路传到 `SessionController.SendAsync`、`OnMessageQueued`、`QueuedMessage.RevisionEligible`、出队 `SendQueuedAsync`；auto-continue 显式 `revisionEligible:false`，不占用户回合号。

**成熟度边界**：细调只作用于当前工作区的编排；切换工作区后的编排按 §2.2 的面板继续可见可停。

### 2.2 `9ce8aab` 编排状态并入 Goal/Plan 面板

**分类：完整且成熟（本轮补齐 UI 宿主并取证）。**

| 能力 | Coax 落点 | 证据 |
|------|-----------|------|
| 单一活动快照，不进 transcript | `ViewModels/OrchestratorPanel.cs` `OrchestratorPanelViewModel`（`Apply(OrchestratorRunState)` 整体替换）；`ViewModels/Rows.cs` 删除 `OrchestratorRow` | `OrchestratorPanel.cs` 全文件 |
| 面板挂在 Goal/Plan 浮层最上 | `Views/MainWindow.axaml` `goalPanel` 的「编排状态」分区 + `ContentControl Content="{Binding OrchestratorPanel}"` | XAML 同名绑定 |
| 数据模板 | `App.axaml` `DataTemplate x:DataType="vm:OrchestratorPanelViewModel"` | 无硬编码 `FontSize`，走资源令牌 |
| 折叠 pill 的进度段 | `MainWindow.axaml` `planPill` + `OrchestratorPanel.PillText` | `OrchestratorPanel.cs` `PillText` |
| 工作区级保留，不随会话流清空 | `WorkspaceState.OrchestratorCard`；`MainWindowViewModel.OrchestratorPanel`；后台推送 `ApplyOrchestratorState` 落到该工作区自己的卡；切工作区 `ProjectOrchestratorCard` 按服务快照补投影 | `WorkspaceState.cs` / `MainWindowViewModel.cs` |
| 只保留当前活动计划 | 面板只保留最新快照，不读历史 `plan.json` | `OrchestratorPanelViewModel` 单快照模型 |

**验证**：`COAX_PROBE_ORC=1` 在真实宿主断言 `ContentControl` 与标题 / 三步骤 / pill / 状态 chip 的几何，并断言后台工作区的卡会应用新快照（`BG-SNAPSHOT`），全部 PASS（§6.3）。后台推送此前按当前工作区过滤，会在后台丢弃快照；本轮改为按快照所属工作区应用，并在切工作区时按 `Orchestrator.State` 补投影（§11.5）。

### 2.3 `49ea2a0` leader 测试与文档脱敏

**分类：完整且成熟（无对应代码面）。**

- 该提交只改 2 个文件（测试夹具与设计文档），目标是去掉本机用户名。
- Coax 侧 leader 夹具使用中性路径与端口：`desktop/Coax.Spike/R3Scenario.cs` 以 `LeaderStartTimeoutMs = 300` 等参数构造，不含本机用户名常量。
- 本轮在 `desktop/` 与 `server/` 的 C# 源码中未发现写死的本机用户名。

### 2.4 `1ee6baf` 共享 leader 实例 + 编排主任务直发 Primary

**分类：已实现但有缺陷（6 条，全部修复）。**

| 能力 | Coax 落点 | 状态 |
|------|-----------|------|
| 管道名推导 | `Coax.Acp/Leader/GrokLeaderEndpoint.cs`（`RustPathHash64` / `SipHash13` / `LeaderPipeName`） | 完整 |
| leader 发现与 detached 拉起 | `GrokLeaderDiscovery.cs`（`DiscoverEndpointsAsync` / `ParseLeaderList` / `SpawnAndProbeAsync`）+ `GrokSession.TryAttachLeaderAsync` | 完整 |
| 长度前缀帧 + 双工 | `GrokLeaderTransport.cs` / `LeaderDuplex.cs` / `AcpClient.AttachDuplex` | 完整 |
| 跨进程会话归属 | `Services/LeaderSessionClaim.cs` + `MainWindowViewModel.ClaimLeaderSession` / `ReleaseLeaderSession` | 缺陷 `D-04` 已修 |
| 断线重连 + 重放抑制 | `GrokSession.ReconnectLeaderAsync`、`ShouldSuppressReplayFrame`、`_replaySettleUntil` | 缺陷 `D-03` / `D-09` 已修 |
| 交互卡去重 | `GrokSession.RunInteractionAsync` / `DismissInteraction` / `CancelInteractions` | 完整 |
| 编排主任务直发 | `OrchestratorService` 的 Primary 通道（`SafePrimaryAsync` / `RunRuntime`） | 完整 |

**缺陷点与修复**

- `D-03`：重连 `finally` 立即解除回放抑制 → 2 s 静默窗口（`ReplaySettleMs`）+ 重连成功 `ExtendReplaySettle()` + `PromptAsync` 作为明确边界。
- `D-04`：claim key 用启动 cwd → 用 `LoadedCwd` 暴露真实 cwd，claim 用 `LeaderClaimCwd`，载入完成后迁移 key。
- `D-06`：排空遇到重连失败静默 return → `DrainQueueAsync` 记录日志并置状态；`LeaderReconnectGaveUp` 对非空队列给出提示。
- `D-07`：重连 / 复核 / 编排 CTS 只 Cancel 不 Dispose → 三处补齐释放（§5）。
- `D-09`：`InteractionResolved` 在抑制检查之前 → 抑制检查提前到 `switch` 之前。
- `D-20`：leader 属主只有日志 → 状态胶囊显示「已被接管」，悬停提示给出属主窗口 id（§5）。

### 2.5 `db35ad9` 任务编排 MVP

**分类：已实现但有缺陷（面板化、Goal 回执、Plan 覆盖、复核取消、卡片身份、UI 宿主）。**

- `F-ORC-1`~`F-ORC-7`（Primary 直发 / 双通道 / 复核门 / 配置 / 规划 LLM / 重试 / 契约 + Rhai）主路径完整。
- 缺陷与修复：
  - `D-01` 编排卡是会话流行，载入历史会话即丢 → 改为工作区级面板。
  - `D-05` Goal 无回执 → `SetGoal` 返回 bool，`detail` 写实际结果。
  - `D-13` FAIL 时 `PlanEntries.Clear()` 覆盖计划 → Goal 与 Plan 分区共存。
  - `D-17` 复核取消并入 Done → 单独 `OrchestratorStatus.Cancelled` 分支，spike `R-ORC-REVIEW-CANCELLED` 断言。
  - `D-18` 卡片固定 `op-pending` → 面板 `Apply(snapshot)` 同步 `PlanId`。
  - `D-19` 面板属性无 XAML 宿主 → 已接 Goal/Plan 浮层。

### 2.6 `f9595c6` MCP 握手自愈 + PTY 按 cwd 复用 + 压缩提示词中文

**分类：缺失。**

- **MCP 握手超时自愈**：不适用。Coax 的 MCP 是进程内本地 HTTP 宿主（`Services/McpHost.cs` 的 `Start` + `case "initialize"` 同步应答），不存在 ChatACP 扩展宿主式的跨进程握手等待；agent 侧初始化超时由 `GrokSessionOptions.InitializeTimeoutMs` 覆盖。
- **PTY 跨会话按 cwd 复用**：**缺失**。`GrokTerminalBridge.Create` 每次都 `new Terminal` 起一个命令级进程；没有按 cwd 的空闲 shell 池、TTL 或「每 cwd 1 个」配额。本轮补的是资源上界与闲置回收（`MaxLiveTerminals=6`、`IdleTerminalTtlMs=30 min`、`SweepIntervalMs=5 min`、`TrimIdle`），不是 ChatACP 的池化语义。合并评估见 §3.3：**不合并**。
- **压缩记忆提示词改中文**：**缺失**。Coax 没有 VS Code 扩展的压缩摘要生成链路（见 §2.7），没有可改的提示词。判定不合并。

### 2.7 `15ee8df` compaction summary card + memory digest

**分类：缺失。**

- Coax 的 `desktop/` 与 `server/` 中没有 compaction 事件源、摘要生成或卡片渲染（`compaction` 关键字在 `desktop/**/*.cs` 零命中）。
- 该功能依赖扩展宿主侧的 LLM 摘要回合与 webview 卡片；Coax 的会话记忆由 `MemoryStore` + `chatacp-context` MCP 承载，agent 自身的压缩由 Grok CLI 完成。
- 合并评估见 §3.4：**不合并**。

### 2.8 `22cb200` 宿主内存预算治理 + 回合末 JSON 卡片

**分类：已实现但有缺陷。**

- 已实现：`F-BUD-1` 图片上限（单图 10 MB + 每次 8 张 + 合计 16 MiB 闸门）、`F-BUD-5` 行/工具正文上限（`SessionRuntime.MaxRowChars`、`CapToolBody`）、`F-BUD-7` 流式正文聚合（`TurnAssistant`）、`F-BUD-8` 工具明细截断。
- 缺陷点 `F-BUD-2` stdout 单行硬顶、`F-BUD-3` HTTP 体有界、`F-BUD-4` snapshot 字符 LRU、`F-BUD-6` terminal tombstone、`F-BUD-9` O(1) 计数日志、`F-JSON-1` 回合末 JSON 卡片：逐条判定见 §3.5（`F-BUD-6` 本轮按 `F-TRM-2` 补齐，其余不合并并给出理由）。

### 2.9 `93fef63` view_image 默认 raw + Goal/Plan 面板开关 + 灰色取消态

**分类：已实现但有缺陷（view_image 缺陷已修）。**

- **修正前**：`Services/ViewImageService.cs` 的 `RunAsync` 只有 `data` / `ocr` 两个模式，默认 `data`；没有 `raw` / `llm`，没有 PDF。`McpToolSurface` 的 `view_image` 分支因此只能回 data URI 或本地 OCR。
- **本轮修复**：`RunAsync` 支持 `raw`（默认）/ `ocr` / `llm` / `data`（raw 别名）；PDF 输入走 `ocr`（文本层直取，扫描页 `pypdfium2` 200 DPI 渲染后 OCR，前 20 页，600 s 预算，100 MiB 上限）；`llm` 未配置或失败时回退 raw 并说明。`McpHost.ToolDefinitions` 的 schema 同步为 `raw|ocr|llm` + `prompt` + `maxEdge`。
- Goal/Plan 开关与灰色取消态：`MainWindowViewModel.ToggleGoalEntry`、`GoalCancelled`、`PlanEntryViewModel.ToggleCancelled`；探针断言 pill 变灰与恢复。
- 验证：spike `vi` 场景 8 条断言全 PASS（raw 默认 / raw 别名 / 未知 mode 回落 / PDF raw 拒绝 / llm 未配置回落 / llm 端点调用 / PDF 逐页 OCR / 20 MiB 闸门）。

### 2.10 `959f723` 音乐面板 + mpv daemon

**分类：缺失。**

- Coax 没有音乐面板、`mpv` 进程管理或日志文件镜像（`mpv` / `MusicPanel` 在 `desktop/**/*.cs` 零命中；日志由 `AddLog` 的内存通道承载）。
- 合并评估见 §3.6：**不合并**。

### 2.11 r27「已完成」项的四层链路核实

| 能力 | 协议层 | 服务层 | VM 层 | UI 层 | 回放 / 恢复 | 测试 / harness |
|------|--------|--------|-------|-------|-------------|----------------|
| `F-LDR-4` 会话归属 | `LeaderSessionClaimStore` 文件协议 | `ClaimLeaderSession` / `ReleaseLeaderSession` | `SessionRuntime.LeaderClaims` / `LeaderClaimCwd` | 胶囊「已被接管」+ 属主窗口提示 | 载入后按 `LoadedCwd` 重新 claim | `r3` 的 leader 夹具；双进程场景未跑 |
| `F-LDR-5` 重连 | 长度前缀帧 + `session/load` | `ReconnectLeaderAsync` | `LeaderReconnecting` / `LeaderReconnected` 事件 | 胶囊「重连中」 | 2 s 回放静默窗口 + `PromptAsync` 边界 | `r3` 重连分支；真实断线未跑 |
| `F-ORC-3` 复核门 | reviewer 回合 + JSON verdict | `ReviewLoopService` / `WriteReviewMaterial` | `OrchestratorService.ExecuteAsync` | 面板 verdict / 状态 chip | 复核被取消单独成态（`Cancelled`） | `orc` 的 FAIL / PASS / CANCELLED 分支 |
| `F-ORC-8` 编排入口 | — | `OnUserSend` / `Stop` | `HandleOrchestrationSend` | 浮层停止键 | 规划期接管、运行期细调 | `orc` 的 fine-tune / Stop |
| `F-ORC-9` Goal | — | `SetGoal` bool | `SetOrchestratorGoal` | Goal 分区 | FAIL 后先 arm 再注入 | `orc` 的 `goal,inject` 顺序 |
| `F-ORC-10` 状态卡 | — | `OrchestratorService.Changed` | `OrchestratorPanelViewModel` | Goal/Plan 浮层 + pill | 工作区级保留，不随会话流清空 | `orc` 面板断言 + `COAX_PROBE_ORC` 几何 |
| `F-ORC-11` 面板化 | — | 单快照 `Snapshot` | `Apply(OrchestratorRunState)` | 模板 + 步骤行 | 切工作区重投影 | 同上 |
| `F-ORC-12` 即时刷新 | — | `PublishCurrent` / `ApplyWorkflowProgress` | `ApplyOrchestratorState`（按状态所属工作区的卡应用，不按当前视图过滤） | spinner + 进度文本 | 切工作区 `ProjectOrchestratorCard` 补投影 | `orc` 进度断言 + 探针 `BG-SNAPSHOT` |
| `F-ORC-13` verdict 容错 | reviewer JSON | `ParseRequirements` / `ParseList` | — | verdict 文本 | — | `orc` 的 PASS 通知 |
| `F-ORC-14` 细调 | — | `OnUserSend` / `AdoptPendingRevisionsAsync` | `HandleOrchestrationSend` | 输入栏行为 | 取消在途回合后采纳下一回合（只合并 `AgentText`） | `orc` revision 断言 + `turn` 的 `R-TURN-USER-RECORD-AGENTTEXT` |
| `F-ORC-15` 复核重送 | — | `ReviewWithRevisionsAsync` | `CancelOrchestratorReviewAsync` | — | ≤2 轮有界 | `orc` 取消分支 |
| `F-ORC-16` 会话上下文 | — | `OrchestratorSessionDigest` | `BuildOrchestratorSessionContext` | — | 复核材料同源 | `orc` digest 预算 / 顺序 / tool 行断言 |
| `F-ORC-17` 只回放当前计划 | — | 单快照 | 面板不读历史 plan | — | 切工作区只保留最新 | 代码证据（无历史回放路径） |
| `F-WRK-2` worker 微调 | `workflowTurn` | `WorkerPool.RevisionQueue` | `SendWorkerAsync` 日志 | — | 取消无替换记步骤 error | `orc` 队列 / 采纳 / 清理断言 |
| `F-RL-12` 先 arm 再注入 | — | `SetGoal` bool + 回路按工作区建 | `SetOrchestratorGoal` | detail 文案 | 后台 FAIL 用所属工作区的 worker 池 | `orc` 顺序断言 + 探针 `BG-REVIEWLOOP-OWNER` |

结论：r27 标 `[x]` 的 leader / 编排项，在**主路径**上四层都存在；缺口集中在边界路径（回放尾帧、跨工作区 claim、复核取消、Goal 回执、面板宿主、FAIL 后的真回合），本轮已按 §5 / §11 补齐。`F-LDR-4/5` 的双进程与真实断线场景仍属未验证（§10）。

---

## 3. 缺失项合并评估

评估维度：用户价值 / 与现有架构契合度 / 成本 / 风险。判定只有两种结果：**需要合并（已实现）** 或 **不合并（给出理由）**，不留「待定」。

### 3.1 `02541bb` 的增量

| 编号 | 能力 | 判定 | 理由与落点 |
|------|------|------|------------|
| `F-ORC-14` | 编排中用户补充按微调并入主任务 | **需要合并 → 已实现** | 原实现任何发送都整单取消，用户只能在「丢掉进度」与「不插话」之间选；落点 `OrchestratorService.OnUserSend` + `SessionController.WaitForUserTurnAsync`；合并只取 `AgentText` |
| `F-RL-12` | FAIL 先 arm Goal 再注入；锚点丢失仍开 Goal | **需要合并 → 已实现** | Coax 的 Goal 直接取 `plan.Goal`，不存在锚点丢失；`SetGoal` 返回 `Arm` 的 bool 回执 + `detail` 写实际结果；后台工作区按需创建的复核回路绑定该工作区自己的 worker 池 / cwd / 投影（`CreateReviewLoop(WorkspaceState)`，探针 `BG-REVIEWLOOP-OWNER`） |
| `F-WRK-2` | worker 步骤接受面板微调（≤4）；无替换回合的取消记 error | **需要合并 → 已实现** | `WorkerPool.Slot.RevisionQueue` / `WorkflowWait` / `MaxWorkerRevisions=4`；`WorkflowRunner` 传 `workflowTurn:true` |
| `F-ORC-15` | 复核被打断后重新送审（≤2 轮） | **需要合并 → 已实现** | `ReviewWithRevisionsAsync`，`MaxReviewRevisions=2` |
| `F-ORC-16` | 会话摘要进入 planner / 复核材料 | **需要合并 → 已实现** | `OrchestratorSessionDigest`（6000 / 900） |
| `F-DIFF-2` | 工具行点击打开 Before ↔ Current diff | **需要合并 → 已实现（本轮重判）** | 原实现只在台账命中时 `ShowDiff`，未命中退化为文件视图，**不是等价实现**。现在按 ChatACP `resolveDiffBefore` 三档：台账 Before → worker 写前副本 → 空基线；`MainWindowViewModel.OpenToolPath` / `OpenAdhocDiff(path, baseline)` |
| `F-FS-1` | 文件引用解析（`file://` / UNC / 大小写） | **不合并（已有等价实现）** | `ResolveToolPath` 已用 `Uri.IsFile` 取 `LocalPath`、`Path.GetFullPath` 处理 UNC；Windows 大小写不敏感 |
| worker 写入基线 | `slot.writeBaselines` / `getWriteBaseline` | **需要合并 → 已实现** | 新增 `Services/WorkerWriteBaselines.cs`（第一次写入优先、16 条 / 4 MiB 上限、路径键归一）；`WorkerPool.Hook` 在 `FileWritten` 时记 `written.Before`，`WorkerPool.GetWriteBaseline` 按最近活跃槽位查找；`OpenToolPath` 用它当左栏 |
| 显式取消的失败结算 | 取消无替换回合时步骤记 error | **需要合并 → 已实现** | `WorkerPool.SendAsync` 的 `workflowTurn` 循环 + `WorkflowRunner` 步骤终态；`orc` 的 worker 队列断言 |

### 3.2 `9ce8aab` 的增量

| 编号 | 能力 | 判定 | 理由与落点 |
|------|------|------|------------|
| `F-ORC-11` | 编排状态并入 Goal/Plan 面板 | **需要合并 → 已实现** | 解决 `D-01` 的状态丢失，用户价值高；落点 `OrchestratorPanelViewModel` + `MainWindow.axaml` |
| `F-ORC-12` | Primary 结算即时刷新 + 后台状态推送 | **需要合并 → 已实现** | 主任务先完成时界面停在 Running 是可见缺陷；`WorkflowRunner.PumpProgressAsync` 每 400 ms 推送；后台工作区的快照落到它自己的 `OrchestratorCard`，切回来按 `Orchestrator.State` 补投影（`ApplyOrchestratorState` / `ProjectOrchestratorCard`，探针 `BG-SNAPSHOT`） |
| `F-ORC-13` | verdict 容错（`requirement` 别名、P0–P2 对象归一） | **需要合并 → 已实现** | 一条不规范的 reviewer 会冤判 FAIL；`PassRejection` 仍 fail-closed |
| `F-ORC-17` | 只回放当前活动计划 | **需要合并 → 已满足** | 面板只保存最新快照、不读历史 plan |

### 3.3 `f9595c6` 的增量

| 编号 | 能力 | 判定 | 理由 |
|------|------|------|------|
| `F-MCP-1` | MCP 握手超时自愈 | **不合并（不适用）** | Coax 的 MCP 是进程内 HTTP 宿主，没有跨进程握手等待；agent 侧初始化预算由 `InitializeTimeoutMs` 覆盖 |
| `F-PTY-1` | 终端 PTY 按 cwd 跨会话复用 | **不合并（语义不契合）** | ChatACP 复用交互式 shell（每 cwd 1 个、全局 6、TTL 30 min）。Coax 的 ACP 终端是**命令级进程**（`terminal/create` 带 command/args），复用交互式 shell 需要改写 ACP 契约（命令注入、输出分隔、退出码归属），风险高、收益低。本轮只合并「资源不会无限累积」这一半：`MaxLiveTerminals=6` + `IdleTerminalTtlMs=30 min` + `SweepIntervalMs=5 min` + `TrimIdle`（§4.8） |
| `F-MEM-1` | 压缩记忆提示词改中文 | **不合并** | Coax 没有压缩摘要生成通道；提示词只对扩展宿主的摘要回合有意义 |

### 3.4 `15ee8df` / `959f723`

| 编号 | 能力 | 判定 | 理由 |
|------|------|------|------|
| `F-CMP-1~5` | compaction summary card + digest（含 `compactions.md`、checkpoint） | **不合并** | 需要先实现整条摘要链路（LLM 回合 + webview 卡片 + 数据源）；Coax 的会话记忆由 `MemoryStore` + `chatacp-context` MCP 承载，agent 自身压缩由 CLI 负责 |
| `959f723` | 音乐面板 + mpv daemon | **不合并** | 与 ACP 客户端主线无关；依赖中央守护进程与 3 万行 webview 资产，维护成本高 |

### 3.5 `22cb200` 的预算子项

| 编号 | 能力 | 判定 | 理由 / 落点 |
|------|------|------|-------------|
| `F-BUD-1` | 图片预算 | **需要合并 → 已实现** | 单图 10 MiB（`MainWindowViewModel.MaxImageBytes`）、每次 8 张（`MaxImages`，`28c-image-cap` 探针）、**合计 16 MiB 闸门**（`SessionController.MaxTotalImageBytes`）；拒绝后图片回草稿、文字回输入框、toast + 日志（`ISessionControllerHost.OnImagesRejected`）；回归 `R-TURN-IMAGE-BUDGET` |
| `F-BUD-2` | ACP stdout 单行硬顶 | **不合并** | `StreamReader` 逐行读；强加单行上限会把合法大帧（工具结果、图片 data URI）判错，风险大于收益 |
| `F-BUD-3` | HTTP 体有界 | **不合并** | Coax 的 MCP 是本地回环 HTTP，输入由工具面参数与 `McpToolSurface` 约束；统一读取上限需要改所有调用点，收益低 |
| `F-BUD-4` | snapshot 字符 LRU | **不合并** | `FsSnapshotStore` 已按条目数封顶；桌面端活动会话数远小于 VS Code 窗口数 |
| `F-BUD-6` | terminal tombstone | **需要合并 → 已实现（按 `F-TRM-2`）** | `GrokTerminalBridge` 在 `release` 时保存最后一帧（`ReleasedTerminal`，TTL 5 min、上限 64）；迟到的 `output` / `wait_for_exit` / `kill` / 重复 `release` 都收敛，不再 `unknown terminal`；回归 `AT-ACP-RELEASE` |
| `F-BUD-9` | O(1) 计数日志 | **不合并** | `StartTrace` 已按事件打点；`[acp]` 行日志仅在诊断开关下产生 |
| `F-JSON-1` | 回合末 JSON 卡片 | **不合并** | 工具段已有 `JsonTree` 渲染；独立汇总卡是 webview 形态，桌面端用详情页签替代 |

### 3.6 `93fef63` 的 view_image 子项

| 编号 | 能力 | 判定 | 理由 / 落点 |
|------|------|------|-------------|
| `F-VI-1` | 默认 raw（像素回给视觉模型） | **需要合并 → 已实现** | `ViewImageService.RunAsync` 默认 `raw`；`data` 作别名；`McpHost` 补 `image` 内容块；回归 `VI-RAW-DEFAULT` / `VI-RAW-ALIAS` |
| `F-VI-2` | PDF 输入（文本层 + 逐页渲染 OCR） | **需要合并 → 已实现** | `pypdfium2` 200 DPI、前 20 页、600 s 预算、100 MiB 上限；脚本返回 `kind=pdf` + `pages[]`；回归 `VI-PDF-OCR`（真实生成 PDF，`source=ocr`） |
| `F-VI-4` | `llm` 模式（视觉端点） | **需要合并 → 已实现** | `agents.json` 的 `viewImage.llm`（baseUrl/modelId/apiKey/headers），600 s 预算；未配置/失败回退 raw；回归 `VI-LLM-FALLBACK` / `VI-LLM-ENDPOINT`（本地回环端点，断言 image_url 与 Authorization） |
| `F-VI-3` | PDF 的 raw / llm 拒绝 | **需要合并 → 已实现** | PDF 没有像素：明确返回 `pdf-raw` / `pdf-llm`，提示走 `ocr`；回归 `VI-PDF-RAW-REJECT` |

### 3.7 `F-ORC-4` 配置块

**需要合并 → 已实现。** 新增 `Services/Orchestrator/OrchestratorPolicy.cs`：`workers.orchestrator` 的 `enabled` / `goalFromPlan` / `maxSteps` / `maxStoreChars` / `planTimeoutMs` / `requestTimeoutMs` / `keepPlans`，每次调用重读 `agents.json`，缺省与夹取范围写在字段注释；`MainWindowViewModel` 在启动与 `GoalAllowed` / `KeepPlans` 端口读它。回归 `R-ORC-POLICY-DEFAULTS` / `R-ORC-POLICY-CLAMP` / `R-ORC-POLICY-LLM-FALLBACK`。

---

## 4. 本轮实现清单（需要合并的功能）

### 4.1 编排面板（`F-ORC-11/12/17`）

- 新增 `desktop/Coax.Desktop/ViewModels/OrchestratorPanel.cs`：`OrchestratorStepViewModel`（`StatusText` / `IsRunning` / `IsDone` / `IsFailed` / `IsSkippedOrCancelled` / `HasReason`）、`OrchestratorPanelViewModel`（`Apply(string,...)` 规划期、`Apply(OrchestratorRunState)` 运行期、`PillText`、`StopCommand`）。
- `ViewModels/WorkspaceState.cs`：`OrchestratorCard`（工作区级）。
- `ViewModels/MainWindowViewModel.cs`：`OrchestratorPanel` / `HasOrchestratorPanel` / `OrchestratorPillText` / `NotifyOrchestratorPanel`；`ApplyOrchestratorState` 改为 `card.Apply(snapshot)`。
- `Views/MainWindow.axaml`：Goal/Plan 胶囊加编排进度段；浮层加「编排状态」分区（标题、detail、步骤行、verdict、Goal、停止键）。
- `App.axaml`：`OrchestratorRow` 模板替换为 `OrchestratorPanelViewModel` 模板（无硬编码字号，走资源令牌）。
- `ViewModels/Rows.cs`：删除 `OrchestratorRow`。

### 4.2 编排中用户补充（`F-ORC-14`）

- `OrchestratorService.OnUserSend`：运行/复核期把用户文本记入待采纳队列；`AdoptPendingRevisionsAsync` 取消在途 Primary 回合、等待下一用户回合、合并**助手交付**；`MergePrimaryText` 追加「## 执行中的用户补充」。
- `SessionController.UserTurnSeq` / `WaitForUserTurnAsync` / `NoteUserTurn`：用户回合序号与等待器；`UserTurnRecord` 同时带 `Text`（原话）与 `AgentText`（交付）。
- `MainWindowViewModel.HandleOrchestrationSend`：规划期走接管，运行/复核期走细调。

### 4.3 复核重送与 FAIL 真回合（`F-ORC-15` / `F-RL-12` / `P1-A`）

- `ReviewWithRevisionsAsync`：复核被取消/无结论时先尝试采纳下一用户回合，再送审，最多 2 轮。
- FAIL 分支顺序固定为 `Update(review_failed)` → `SetGoal` → `InjectRepairAsync`；`detail` 写「Goal 已开启 / 未开启（原因）」。
- `MainWindowViewModel.InjectOrchestratorRepairAsync`：把修复要求作为宿主回合发给编排绑定的会话（`revisionEligible:false`）；`ReviewLoopService` 在回合结束时自动再送审。
- `OrchestratorPorts.CancelReviewAsync` + `WorkspaceState.OrchestratorReviewCts`：停止编排时同时取消复核派发。

### 4.4 会话上下文（`F-ORC-16`）

- 新增 `Services/Orchestrator/OrchestratorSessionDigest.cs`：`SessionDigestRecord`、`Build`（最新优先取满 6000 字符后反转）、`Block`、`Render`（user/assistant/tool/plan/error，thought 丢弃）、`ClampText`（头 70% + 中段省略 + 尾 30%）。
- `OrchestratorPlanner.BuildPlanningPrompt/BuildUserContent` 与 `OrchestratorPlan.CompilePlanToRhai` 增加 `sessionContext` 参数；`OrchestrateAsync` 传入 `BuildOrchestratorSessionContext`。

### 4.5 worker 步骤微调（`F-WRK-2`）

- `Services/WorkerPool.cs`：`Slot.WorkflowWait` / `RevisionQueue` / `ActiveTurnCts`；`MaxWorkerRevisions=4`；`SendAsync(..., workflowTurn)` 在 `WorkflowWait` 时入队并静默取消在途回合，随后循环把队列作为同一 worker 的后续回合。
- `Services/WorkflowRunner.cs`：`RunScriptAsync` 传 `workflowTurn:true`；`PumpProgressAsync` 每 400 ms 回传步骤快照。
- `server/ChatACP.WorkerServer.Core/Model/WorkersModel.cs` 与 `Workflow/WorkflowEngine.cs`：`WorkflowStepRun.Label` 贯通。

### 4.6 verdict 容错（`F-ORC-13`）

- `ReviewLoopService.ParseRequirements` 接受 `item` / `requirement`；`ParseList` 把字符串条目与 `p0/p1/p2` 对象条目统一成一行文本；机械门 `PassRejection` 保持 fail-closed。

### 4.7 view_image 全模式 + PDF（`F-VI-1/2/3/4`）

- `Services/ViewImageService.cs`：
  - `RunAsync`：`raw`（默认）/ `ocr` / `llm` / `data`（raw 别名）；未知 mode 按 raw（ChatACP 同口径）；先做文件存在与大小闸门（图片 20 MiB、PDF 100 MiB）。
  - `OcrAsync`：PDF 走同一 Python 脚本，追加 `--max-pages 20`、`--dpi 200`、`--max-seconds`（600 s 预算 - 30 s）；文本层 ≥24 字符直接用，否则 `pypdfium2` 渲染后 `RapidOCR`；返回 `kind=pdf`、`totalPages`、`processedPages`、`truncated`、`pages[]`。
  - `LlmAsync`：OpenAI 兼容 `/chat/completions`，`image_url` 用 data URI；未配置或失败回退 raw 并附 `note`；测试注入面 `LlmConfigOverride`。
  - `Data`：raw 模式附 `note`，≥8 MiB 提示改 `ocr`。
- `Services/McpHost.cs`：`view_image` schema 改为 `raw|ocr|llm` + `prompt` + `maxEdge`。

### 4.8 终端资源上界与 release 收敛（`F-PTY-1` 的一半 + `F-TRM-2`）

- `Coax.Acp/GrokTerminalBridge.cs`：`MaxLiveTerminals=6` 拒绝闸门、`IdleTerminalTtlMs=30 min`、`SweepIntervalMs=5 min`、`TrimIdle` / `EnsureSweep` / `DisposeAsync`；`FinishedAtTick` 记录退出时刻。
- release 后保留 `ReleasedTerminal`（输出 / 退出码，TTL 5 min、上限 64）：迟到 `output` / `wait_for_exit` / `kill` / 重复 `release` 都收敛，不再 `unknown terminal`。

### 4.9 diff 基线与 worker 写入基线（`F-DIFF-2`）

- `MainWindowViewModel.OpenToolPath` 按三档取左栏：台账 `ChangeEntry.BeforeText` → `WorkerPool.GetWriteBaseline(path)` → 空基线；后两档走 `OpenAdhocDiff(path, baseline)`（`resolveDiffBefore` 的「空体不等于更早版本」：基线与当前内容相同则按空基线）。
- 新增 `Services/WorkerWriteBaselines.cs`：第一次写入优先、16 条 / 4 MiB 上限、`FsSnapshotStore.NormalizePathKey` 归一。
- `WorkerPool.Hook` 在 `FileWritten` 时 `Remember(written.AbsolutePath, written.Before)`；`GetWriteBaseline` 按 `LastActiveAt` 降序找最近的槽位。

### 4.10 图片合计预算与拒绝恢复（`F-BUD-1`）

- `SessionController.MaxTotalImageBytes = 16 MiB`；发送前按原始字节求和，超限调用 `ISessionControllerHost.OnImagesRejected` 并直接返回（不建回合、不占用户回合号）。
- `MainWindowViewModel.OnImagesRejected`：图片放回 `PendingImages`、文字回 `InputText`、`ShowToast` + `AddLog`，用户可以减图后重发。
- 单图 10 MB 与每次 8 张的旧上限保留（`28c-image-cap` 探针）。

### 4.11 编排配置块（`F-ORC-4`）

- 新增 `Services/Orchestrator/OrchestratorPolicy.cs`（见 §3.7）；`MainWindowViewModel` 在启动与端口回调中读取。

---

## 5. 缺陷修复清单（来源：`2026-11-24-coax-parity-defect-audit.md`）

| 编号 | 来源 | 修复前 | 修复后 | 证据 |
|------|------|--------|--------|------|
| `B-01` | audit §0 | `App.axaml` 仍引用已删除的 `OrchestratorRow`，工作树不编译 | 模板替换为 `OrchestratorPanelViewModel` | 编译 0 error（§6.1） |
| `B-02` | audit §0 | 面板 VM 无 XAML 宿主 | Goal/Plan 浮层加「编排状态」分区 | 探针 PASS（§6.3） |
| `D-01` | audit §2 | 编排卡随会话流 `Rows.Clear()` 丢失；后台工作区的推送被丢弃 | 状态迁到工作区级面板；后台快照落到所属工作区的卡，切会话/切工作区按 `Orchestrator.State` 补投影 | `WorkspaceState.OrchestratorCard`、`ApplyOrchestratorState`、`ProjectOrchestratorCard`、探针 `BG-SNAPSHOT` |
| `D-02` | audit §2 | `PrepareLoadState` 静默 `Queue.Clear()` | 记录丢弃条数 + toast | `MainWindowViewModel.PrepareLoadState` |
| `D-03` | audit §2 | 重连 `finally` 立即解除回放抑制，尾帧重复渲染 | 2 s 静默窗口 + `PromptAsync` 边界清除 | `GrokSession._replaySettleUntil` / `ExtendReplaySettle` / `ShouldSuppressReplayFrame` |
| `D-04` | audit §2 | claim key 用启动 cwd，跨工作区双属主 | 用 `LoadedCwd` 迁移 key | `GrokSession.LoadedCwd`、`SessionRuntime.LeaderClaimCwd`、`ClaimLeaderSession` |
| `D-05` | audit §2 | Goal 未武装也照发修复回合 | `SetGoal` 返回 `Arm` 的实际结果（对齐 ChatACP `setAssistantGoal` 的 boolean）；无 reviewer 时 Goal 照样开启并记一条「无法自动再送审」，`detail` 写真实结果 | `OrchestratorPorts.SetGoal` / `SetOrchestratorGoal` / `ReviewLoopService.Arm`；`r2` 的 `R2-ARM-RECEIPT` |
| `D-06` | audit §2 | 排空遇重连失败静默 return | 日志 + 状态；放弃重连时提示 | `SessionController.DrainQueueAsync`、`LeaderReconnectGaveUp` 处理 |
| `D-07` | audit §2 | 重连 / 复核 / 编排 CTS 只 Cancel 不 Dispose | 三处释放：重连任务 `finally`、`DisposeAsync`、复核任务 `finally`、编排 `ExecuteAsync` `finally` | `GrokSession.cs`、`ReviewLoopService.cs`、`OrchestratorService.cs` |
| `D-08` | audit §2 | `Push` 在调用线程算 `Snapshot()` | 快照移进 `_post` 内计算 | `ReviewLoopService.Push` |
| `D-09` | audit §2 | `InteractionResolved` 在抑制检查之前 | 抑制检查提前到 `switch` 之前 | `GrokSession.HandleFrame` |
| `D-10` | audit §2 | 多处异常静默 | 全部留原因：`GrokSession.Safe` 走 `Emit`；`GrokLeaderClient.SendAcpLineAsync` / `PingAsync` 记 `_log`；`GrokLeaderEndpoint.ListLeaderPipes` / `DiscoverEndpointsAsync` 接收 `log`；`HasCarrier` / `BuildOrchestratorStoreExcerpt` 写日志 | `GrokLeaderTransport.cs` / `GrokLeaderEndpoint.cs` / `GrokLeaderDiscovery.cs` / `ReviewLoopService.cs` |
| `D-11` | audit §2 | 每次尝试 new `HttpClient`，无整体预算 | 静态共享 `HttpClient` + 整体 / 单次双层截止 | `OrchestratorPlanner.cs` `Http` / `CompleteAsync` |
| `D-12` | audit §2 | 切工作区后停止键停错对象 | 停止键闭包绑定卡片所属工作区 | `MainWindowViewModel.StopOrchestration(WorkspaceState)` |
| `D-13` | audit §2 | FAIL 开 Goal 清空计划步骤 | Goal 与 Plan 分区共存 | `SetOrchestratorGoal` |
| `D-14` | audit §2 | Reset 只解批行订阅，不释放成员图片 | `ToolBatchRow.Discard()` 递归释放成员 | `Rows.cs` / `DisposeDisplayRows` |
| `D-15` | audit §2 | 担心 `Delete` 删掉复核材料指向的报告 | **证伪**：`WorkflowEngine.Delete` 只删库文件与内存槽；报告在 `.vscode/workers/workflow-*.md` | `WorkflowEngine.cs` `Delete` / `WriteRunReport` |
| `D-16` | audit §2 | 完成通知注入真实用户回合，额外消耗额度 | 系统行 + 日志；不再触发 agent 回合 | `SendToOrchestratorSessionAsync`；ChatACP `orchestratorService.ts:589` |
| `D-17` | audit §2 | 复核取消并入 Done | `OrchestratorStatus.Cancelled` 单独分支 + spike `R-ORC-REVIEW-CANCELLED` | `OrchestratorService.ExecuteAsync` |
| `D-18` | audit §2 | 卡片固定 `op-pending` | `Apply(snapshot)` 同步 `PlanId` | `OrchestratorPanel.cs` |
| `D-19` | audit §2 | 面板无 XAML 宿主 | 已接浮层 | 同 `B-02` |
| `D-20` | audit §2 | leader 状态无 UI 表达；属主窗口只在日志 | 状态胶囊「已被接管」+ `StatusTip` 给出「属主：本窗口 / 属主窗口 X / 接管请求来自 X」；旧属主未释放时胶囊与文案同步 | `MainWindowViewModel.LeaderOwnerText` / `ClaimLeaderSession` |

### 5.1 残项结清

**审计清单（§2）内无保留残项；round-01 / round-02 评审新发现的三处源码缺陷也已修复（见本节末三条）。** 上轮 §5.1 的两条「接受」已在本轮关闭：

- `D-10`：三处无日志通道的异常现在都有 `log` 参数或 `_log` 字段；上层仍保留自己的状态兜底。
- `D-20`：属主窗口 id 已进入状态悬停提示与「已被接管」文案，不再只在日志里。
- `D-17`：`review.Cancelled` 结算为 `OrchestratorStatus.Cancelled`，`R-ORC-REVIEW-CANCELLED` 断言 `status=Cancelled`、`goals=0`、`notifies=1`。
- `D-01` / `F-ORC-12`：后台工作区的推送落到它自己的 `OrchestratorCard`，切工作区按 `Orchestrator.State` 补投影；探针 `BG-SNAPSHOT` 断言后台卡 `status=running plan=op-bg` 且当前面板不被改写。
- `D-05`：Goal 回执改读 `ReviewLoopService.Arm` 的返回值，不再用 `HasCarrier` 代替；`R2-ARM-RECEIPT` 断言无 reviewer 时 `receipt=True active=True`。
- `F-RL-12` 补充（round-02 评审）：后台工作区首次 FAIL 时按需创建的 `ReviewLoopService` 原来绑定当前工作区的 worker 池 / cwd / 投影。现在 `CreateReviewLoop(WorkspaceState)` 取该 state 自己的 `Runtime.Workers` 与 `ActiveSession`；探针 `BG-REVIEWLOOP-OWNER` 断言 `own=True distinct=True`。

### 5.2 并行审计的采纳情况

- 采纳：`D-01`~`D-20`、`B-01`/`B-02` 的缺陷定义与建议修法；`§3.1` 的 11 条增量编号（`F-ORC-11`~`17`、`F-RL-12`、`F-WRK-2`、`F-DIFF-2`、`F-FS-1`）。
- 不采纳：`D-15`（读 `WorkflowEngine.Delete` 与 `WriteRunReport` 后证伪）。
- 审计基线 HEAD `e893537` 与本轮工作树一致；审计的 P0 结论（工作树不能编译）在本轮开始时成立，现已修复。

---

## 6. 验收证据

### 6.1 编译

命令：`pwsh -File build.ps1 -Dev -Fast`（仓库根）

```
BUILD Release Coax.Desktop.csproj
  ChatACP.WorkerServer.Core -> ...\ChatACP.WorkerServer.Core.dll
  Coax.Acp -> ...\Coax.Acp.dll
  Coax.Desktop -> ...\Coax.Desktop.dll

Build succeeded.
    0 Warning(s)
    0 Error(s)

OUT ...\Coax.Desktop.exe  0.3 MB  23:10:52
OUT ...\Coax.MockAgent.exe  0.2 MB  20:55:45
ELAPSED 1.6s
BUILD_EXIT=0
```

Spike 编译：`dotnet build desktop\Coax.Spike\Coax.Spike.csproj -c Release -v q` → `0 Warning(s) 0 Error(s)`，exit=0。

### 6.2 harness（七场景 + 补充 `r2`）

`Start-Process -RedirectStandardOutput/-Error -PassThru -Wait` 逐个运行（`Coax.Spike.exe <scenario> TestSpace`）：

| 场景 | exit | stderr 字节 | 检查项 | 结果 |
|------|------|-------------|--------|------|
| `r1` | 0 | 0 | 29 | `RESULT: PASS` |
| `r3` | 0 | 0 | 42 | `RESULT: PASS` |
| `turn` | 0 | 0 | 16 | `RESULT: PASS`（含 `R-TURN-AUTOCONTINUE-*` / `R-TURN-QUEUED-HOST-*` / `R-TURN-USER-RECORD-*` / `R-TURN-IMAGE-BUDGET`） |
| `orc` | 0 | 0 | 34 | `RESULT: PASS`（含 `R-ORC-FAIL-ORDER=goal,inject`、`R-ORC-REVIEW-CANCELLED`、`R-ORC-POLICY-*`、`R-ORC-FINETUNE-*`、worker 队列断言） |
| `agent-terminal` | 0 | 0 | 51 | `RESULT: PASS`（含 `AT-ACP-CAP`、`AT-ACP-RELEASE`） |
| `view_image` | 0 | 0 | 8 | `RESULT: PASS`（raw 默认 / raw 别名 / 未知 mode / PDF raw 拒绝 / llm 回落 / llm 端点 / PDF OCR / 20 MiB 闸门） |
| `worker-baseline` | 0 | 0 | 6 | `RESULT: PASS`（first-wins / key / new-file / body cap / entry cap / clear） |
| `r2`（补充） | 0 | 0 | 35 | `RESULT: PASS`（8 条 `R2-*`：`R2-ARM-RECEIPT`、`R2-TURN-NOT-YET` / `R2-TURN-OTHER-SESSION` / `R2-TURN-NEXT` / `R2-TURN-ONCE`、`R2-ABORT-BINDING`；其余为 R3/R5–R8 回归） |

### 6.3 零额度取证（mock）

`run.ps1 -Dev -Shot <dir> -ShotWait 12 -ShotExit -Quiet -Wait`（`COAX_PROBE_ORC=1`）：

```
MODE mock（零额度）  dev  ...\Coax.Desktop.exe
EXIT 0
SHOT C:\Users\ADMINI~1\AppData\Local\Temp\coax-shot-r02-231844  png=113  err-bytes=0
```

探针报告 `82-orchestrator-panel.probe.txt`：

```
# 编排状态面板探针
vm.HasOrchestratorPanel=True HasPlan=True GoalOpen=True
cardContent=found bounds=193x182
[HEADER] PASS 191x13
[STEP-1] PASS 138x15
[STEP-2] PASS 127x15
[STEP-3] PASS 121x15
[PILL] PASS 43x14
[STATUS-CHIP] PASS 31x12
[BG-SNAPSHOT] PASS status=running plan=op-bg current=True
[BG-REVIEWLOOP-OWNER] PASS own=True distinct=True
```

`14e-untracked-diff.probe.txt`（`F-DIFF-2` 空基线）：

```
open=True path=...\14e-untracked-diff.md before=null added=3 removed=1 lines=4 hunks=1
hunkActions=False title='14e-untracked-diff.md ... +3 -1'
```

`28c-image-cap.probe.txt`：`attempted=12 count=8 cap=PASS countText='8 张图片'`（单次张数上限；合计 16 MiB 由 `R-TURN-IMAGE-BUDGET` 覆盖）。

含义：面板模板在真实宿主实例化，`ContentControl` 有非零尺寸，标题 / 三个步骤行 / pill / 状态 chip 全部有实际几何；后台工作区的快照也落到它自己的卡（`BG-SNAPSHOT` 同时断言当前面板不被改写），后台 FAIL 按需创建的复核回路绑定该工作区自己的 worker 池（`BG-REVIEWLOOP-OWNER`）；工具行在台账无记录时也打开 Before ↔ Current。该探针验证布局与绑定，不替代鼠标交互验证（见 §10）。

### 6.4 关键场景说明

- **细调并入**：`orc` 断言 revision 计数为 1、`CancelPrimary` 被调用、合并后的 material 同时含 `## 执行中的用户补充` 与 `## 当前会话上下文`，且验收 Goal 不变。
- **FAIL 真回合**：`orc` 断言调用顺序为 `goal,inject`，`inject` 文本以「【编排复核未通过】」开头并带验收目标。
- **Goal 回执**：`r2` 的 `R2-ARM-RECEIPT` 在零 reviewer 载体的池上断言 `Arm` 返回 true 且回路进入 Armed；`SetOrchestratorGoal` 以该返回值作为 `SetGoal` 回执。
- **后台 FAIL 回路归属**：探针 `BG-REVIEWLOOP-OWNER` 为第二个工作区建复核回路，断言它用该工作区 `Runtime.Workers`，且与当前工作区的池不是同一实例。
- **复核取消**：`R-ORC-REVIEW-CANCELLED` 断言 `status=Cancelled`、`detail` 含「取消」、没有开 Goal。
- **停止编排**：`orc` 断言双通道与复核都被取消、迟到结果不再触发复核（0 次 review）。
- **真实用户回合隔离**：`turn` 断言 auto-continue 不占号、结算记录 `AgentText` 是助手交付、排队宿主通知保留 `revisionEligible=false`、16 MiB 闸门拒绝后不占号。
- **worker 队列**：`orc` 通过反射读 `WorkerPool._slots`，断言 `queued=True count=1`、采纳后 `users=2`、清理后 `workflowWait=False queued=0`。

---

## 7. 与 `2026-11-20-chatacp-latest-commits-parity.md` 的差异

### 7.1 被证实的 r27 结论

- `F-LDR-1`（管道名推导）、`F-LDR-2`（发现与 detached 拉起）、`F-LDR-3`（长度前缀帧 + 双工）、`F-LDR-6`（交互卡去重）、`F-LDR-7`（`exit_plan_mode` 接管）主路径完整，本轮未改动这些链路。
- `F-ORC-1`~`F-ORC-7`（Primary 直发、双通道、复核门、配置、规划 LLM、重试、契约 + Rhai）主路径成立。
- `F-BUD-5/7/8` 已实现：行 / 工具正文上限、流式正文聚合、工具明细截断；本轮未改动这三条。
- `F-TOOL-2/3` 的折叠与回放标题守卫成立。

### 7.2 被推翻或需修正的 r27 结论

| r27 结论 | 本轮判定 | 依据 |
|----------|----------|------|
| `F-ORC-10` 里程碑卡 = `Rows.OrchestratorRow` + `App.axaml` 模板 | **推翻**：卡片已删除，状态在 `OrchestratorPanelViewModel` + 浮层分区；不再进 transcript | `Rows.cs` 无 `OrchestratorRow`；探针 PASS |
| `F-ORC-8` 编排入口 `TakeOverOrchestration` | **修正**：改名 `HandleOrchestrationSend`，语义分规划期接管与运行期细调 | `MainWindowViewModel.HandleOrchestrationSend` |
| `F-ORC-9` Goal 主路径可用 | **修正**：`SetGoal` 无回执、Goal 会覆盖 Plan；均已修 | `SetGoal` bool、`SetOrchestratorGoal` |
| `F-ORC-3` 复核门完整 | **修正**：复核材料缺会话上下文、复核取消并入 Done；已修 | `WriteReviewMaterial` + `sessionContext`；`Cancelled` 分支 |
| `F-LDR-5` 重连与重放完整 | **修正**：抑制解除时机与排空收尾有缺口；已修 | `_replaySettleUntil`；`DrainQueueAsync` |
| `F-LDR-4` 跨进程归属完整 | **修正**：跨工作区 key 有缺口；已修 | `LoadedCwd` / `LeaderClaimCwd` |
| `F-DIFF-2` 已在 `OpenToolPath` 实现 | **推翻（上轮结论）**：上轮只做台账命中，未命中退化为文件视图；本轮补三档基线与 worker 写入基线 | `OpenToolPath` / `OpenAdhocDiff` / `WorkerWriteBaselines` |
| `F-VI-1` view_image 完整 | **推翻（上轮结论）**：只有 `data/ocr`；本轮补 `raw/llm/PDF` | `ViewImageService.RunAsync` |
| `F-PTY-1` 已有等价实现 | **推翻（上轮结论）**：没有按 cwd 的池化；本轮只合并资源上界与回收，并明确不合并池化 | `GrokTerminalBridge`；§3.3 |
| 台账「11 条」口径 | **澄清**：r27 台账的 leader/编排段实际是 17 条；「11 条」指 inventory §3.3 的增量编号 | 台账原文；audit §3.0 |

### 7.3 r27 未覆盖的提交

`9ce8aab` 与 `02541bb` 两条提交在 r27 台账中不存在（台账 HEAD 停在 `49ea2a0`）。本轮按 §2.1 / §2.2 补齐，新增编号 `F-ORC-11`~`17`。

---

## 8. r27 遗留交付说明（6 条验收口径 + round-01 证据）

r27 只差「最终交付说明」。按 6 条验收口径补齐：

1. **提交清单**：r27 覆盖到 `49ea2a0`；本轮实测 HEAD 已到 `02541bb`，清单见 §1（新增 `9ce8aab`、`02541bb`）。
2. **三分类**：r27 的 11 条增量在本轮按源码复核，每条只归一类，结论见 §2。
3. **缺失项合并评估**：见 §3（含 `F-VI-2/4`、`F-BUD-1~9`、`F-ORC-4`、`F-DIFF-2`、`F-PTY-1`、`F-TRM-2`、`F-CMP-1~5`、worker 写入基线）。
4. **需要合并的实现**：见 §4。
5. **缺陷修复**：`D-01`~`D-20` + `B-01/B-02` 全部结清（§5）；round-01 / round-02 评审新发现的三处源码缺陷已修复并各有断言。
6. **编译与 harness**：见 §6。

**round-01 三条证据并入**（r27 记录的口径，本轮复核后仍成立）：

- 编译：`build.ps1` 0 error。
- `r1`：全部 PASS。
- `r3`：全项 PASS。

### 8.1 `--no-leader` 开关结论

**保留恒定 `--no-leader`，本轮的语义不做改动。**

- 位置：`desktop/Coax.Acp/GrokLaunchProfile.cs`，注释与实现一致：leader 通道由 `GrokSession` 显式接管（`TryAttachLeaderAsync` / `ReconnectLeaderAsync`），本地 stdio 是明确的回退面。
- 理由：
  1. 若 CLI 自行接入共享后端，会出现两条接入路径，claim 仲裁与重连抑制都会被绕过。
  2. stdio 回退必须是确定性的：失败时落到本地进程，而不是 CLI 再尝试一次 leader。
  3. 本轮所有 leader 修复（`D-03/D-04/D-06/D-07/D-09/D-10/D-20`）都建立在「显式接管」这一前提上。
- 因此：`--no-leader` 保留；leader 复用继续走 `TryAttachLeaderAsync`。本轮未修改该常量。

---

## 9. 并行产物采纳、冲突与 reviewer 回应

### 9.1 采纳

- `2026-11-24-coax-parity-defect-audit.md`：缺陷 `D-01`~`D-20`、`B-01/B-02` 全部纳入 §5。
- `2026-11-24-chatacp-commit-inventory.md`：§3.3 的 11 条编号纳入 §3.1；§3.4 的 7 个问题逐条回答（§9.3）。

### 9.2 冲突说明

- audit §2 的 `D-15` 以「需运行验证」挂起，本轮读 `WorkflowEngine.Delete` 与 `WriteRunReport` 后证伪，按「非缺陷」处理（§5）。
- r27 台账称 `F-ORC-10` 落在 `Rows.OrchestratorRow`；inventory 与 audit 都提示「面板化」。本轮独立读源码确认 inventory/audit 正确，r27 结论作废（§7.2）。
- 提交数量：r27 记录 HEAD `49ea2a0`，实测 `02541bb`（多 2 条）。以本轮 `git rev-parse HEAD` 为准。

### 9.3 inventory §3.4 的 7 个问题

1. 编排状态是否在面板而非 transcript？**是**：`OrchestratorPanelViewModel` + `MainWindow.axaml` 浮层；`OrchestratorRow` 已删。
2. 运行/复核期用户发送是整单取消还是并入？**并入**：`OnUserSend` + 细调队列，只合并助手交付。
3. FAIL 是否先 arm Goal 再注入？锚点丢失是否仍开 Goal？**是**；Coax 无锚点，Goal 直接取 `plan.Goal`，`SetGoal` 回执 bool。
4. 会话上下文是否交给 planner / worker / 复核材料？**是**：`OrchestratorSessionDigest`（6000/900）经 `sessionContext` 进入规划提示词与 Rhai 输入，复核材料同源。
5. worker 步骤是否接受面板输入作为下一步回合？**是**：`WorkerPool.RevisionQueue`（≤4）。
6. 工具行无精确 before 时是否仍开 diff？**开**：台账 Before → worker 写前副本 → 空基线三档（`OpenToolPath` / `OpenAdhocDiff`），空基线 diff 全部是新增。
7. `file://` / UNC / 大小写是否能命中？**能**：`ResolveToolPath` 取 `LocalPath`、`GetFullPath` 处理 UNC，Windows 大小写不敏感。

### 9.4 reviewer 独立核对结论（verify 产物）

verify 产物：`.vscode/workers/designer+reviewer-2026-12-01-13-21-20-246Z.md`。逐条回应其 8 个问题：

1. **新面板如何形成可见闭环？** `App.axaml` 已换成 `OrchestratorPanelViewModel` 模板，`MainWindow.axaml` 的 Goal/Plan 浮层有「编排状态」分区；`COAX_PROBE_ORC=1` 在真实宿主断言 `ContentControl` 与标题 / 三步骤 / pill / chip 的几何（§6.3）。鼠标交互未做（§10）。
2. **新增异步状态机用什么可执行回归证明？** `orc` 场景覆盖 running/reviewing 微调、Stop 取消、迟到结果、workflow 持续运行、面板快照、复核 FAIL 顺序、复核取消、worker 队列；新增 `R-ORC-REVIEW-CANCELLED`。
3. **如何阻止 auto-continue 和排队宿主通知冒充真实用户回合？** `SendAsync` 的 `revisionEligible` 一路传进队列模型与出队重发；auto-continue 显式 `revisionEligible:false`；回归 `R-TURN-AUTOCONTINUE-SEQ` / `R-TURN-AUTOCONTINUE-NO-USER-TURN` / `R-TURN-QUEUED-HOST-FLAG` / `R-TURN-QUEUED-HOST-NO-USER-TURN`。
4. **`F-ORC-9` 的 `source/anchor/planId` 放在哪里，Goal 武装成功如何判定？** Coax 的 Goal 直接取 `plan.Goal`，没有 ChatACP 的锚点概念，因此不引入 `source/anchor`；`planId` 在 `OrchestratorRunState.PlanId` 与面板。武装成功由 `SetGoal` 返回 `ReviewLoopService.Arm` 的布尔结果（对齐 ChatACP `setAssistantGoal`），与 reviewer 载体是否存在无关；无 reviewer 时 Goal 照样开启，只记一条「无法自动再送审」。FAIL 的 `detail` 写「Goal 已开启 / 未开启（原因）」。
5. **`02541bb` 的关联功能是否纳入本轮？** 是：worker 微调（`F-WRK-2`）、显式取消失败结算、`resolveDiffBefore`（`F-DIFF-2`）、Windows 路径大小写（`F-FS-1`，已有等价实现）、worker 写入基线（新增 `WorkerWriteBaselines` + `GetWriteBaseline`）逐项见 §3.1；回归 `orc` / `view_image` / `worker-baseline`。
6. **旧缺口哪些判定需要合并？** `F-BUD-2/3/4/9` 不合并；`F-BUD-1` 需要合并且已实现（16 MiB + 恢复）；`F-BUD-6` 按 `F-TRM-2` 需要合并且已实现（release 快照）；`F-VI-2/4` 需要合并且已实现（PDF + llm/raw）；`F-CMP-1~5` 不合并；`F-PTY-1` 不合并（语义不契合，只合并资源上界与回收）。逐条理由见 §3.3–§3.6。
7. **`workers.orchestrator` 配置块和 `--no-leader` 差异如何处理？** 配置块补齐为 `OrchestratorPolicy`（§3.7）；`--no-leader` 属于有意的生命周期隔离（§8.1），保持不变。
8. **验收命令与最终报告如何收口？** 使用根 `build.ps1`（仓库无 `desktop/build.ps1`）；编译、七场景退出码 / stderr 字节、mock 取证、七项目标对照见 §0 / §6 / 本文档。

---

## 10. 未验证项与限制

- `D-03` 的真实重复程度：需要真 leader 断线重连并在 `session/load` 后立即观察行数；本轮以 2 s 静默窗口 + `PromptAsync` 边界做静态收口，未跑真实断线。
- `D-04` 的双属主：需要两个 Coax 进程 + 同一 leader + 跨工作区载入同一 `sessionId`；本轮只验证了 key 迁移代码路径。
- `D-09` 的误关：需要确认 Grok 是否为不同交互复用同一 `toolCallId`；本轮只把抑制检查提前。
- `D-12` / `D-16` / `D-20` 的 UI 观感：探针验证布局与绑定，未做鼠标点击与真实 leader 会话的人工核对。
- `F-PTY-1` 的池化语义：明确不合并；本轮只验证资源闸门与 TTL 回收（`AT-ACP-CAP`）。
- `agent-terminal` 有两条 `skip`：控件路径的输出泵随面板 `Attach` 启动，无头 Spike 没有面板；这两条不计作实测覆盖（`COAX_TERMINAL_LEGACY=1` 可重跑旧路径）。
- `F-VI-2` 的 PDF 文本层：测试 PDF 由 SkiaSharp 生成，实际走的是「渲染 + OCR」分支；真实带文本层 PDF 的直取分支未单独取证。
- `llm` 端点：用本地回环 mock 验证请求 / 回包 / 鉴权；真实视觉模型未调用（零额度）。
- FAIL → 修复 → 再送审的整链：`orc` 断言 arm 与注入的顺序、注入文本与「不占用户回合号」，`r2` 的 `R2-TURN-*` 断言武装后下一回合触发捕获且只触发一次，探针 `BG-REVIEWLOOP-OWNER` 断言后台 FAIL 的回路绑定所属工作区；这些**组合**起来构成闭环，但一次真实 FAIL 后由修复回合自动再送审的端到端运行未跑（需要真实 agent 会话）。

---

## 11. 复核 FAIL 整改（P1-A / P1-B / P1-C / P1-D）

### 11.1 P1-A：复核 FAIL 后真的发起修复回合

- 复制路径：`OrchestratorService.ExecuteAsync` 的 FAIL 分支 → `SetGoal`（武装复核回路）→ `InjectRepairAsync` → `MainWindowViewModel.InjectOrchestratorRepairAsync` → `SendTextAsync(text, target: session, revisionEligible:false)`。
- 语义：这是宿主注入回合（ChatACP `sendSummary` 的 `PromptKind=orchestrator`），可见气泡但不占用户回合号；回合结束由 `ReviewLoopService.OnTurnEnd` 自动再送审，FAIL → 修复 → 再送审闭环成立。
- 证据：`orc` 的 `R-ORC-FAIL-ORDER`（`goal,inject`）与 `R-ORC-FAIL-INJECT`（注入文本前缀与验收目标）。

### 11.2 P1-B：细调合并用助手交付

- `SessionController.NoteUserTurn`：`UserTurnRecord(seq, text, agentText, ok, stopReason)`，`agentText` 取回合末 `runtime.AssistantRow.Text`。
- `MainWindowViewModel.WaitForOrchestratorUserTurnAsync`：`new OrchestratorUserTurn(record.Seq, record.AgentText, record.Ok, record.StopReason, record.Text)`；`OrchestratorUserTurn.Text` 即交付，`Prompt` 才是用户原话。
- `OrchestratorService.AdoptPendingRevisionsAsync`：`text = MergePrimaryText(text, turn.Text)`，日志打印 `turn.Prompt`。
- 证据：`turn` 的 `R-TURN-USER-RECORD-PROMPT`（Text=原话）与 `R-TURN-USER-RECORD-AGENTTEXT`（AgentText 含助手正文且不含原话）。

### 11.3 P1-C：真实用户回合隔离

- `SessionController.SendAsync(text, autoContinue, images, revisionEligible)`：忙碌时 `OnMessageQueued(runtime, text, images, revisionEligible)`；`QueuedMessage.RevisionEligible` 持久化；出队 `SendQueuedAsync` 原样回传。
- auto-continue：`SessionController` 内部 `SendAsync(prompt, autoContinue:true, revisionEligible:false)`，不占号、不满足 `WaitForUserTurnAsync`。
- 证据：`turn` 的四条断言（§9.4 第 3 条）。

### 11.4 P1-D：缺失项合并评估与实现

- `F-VI-2/4` PDF + llm/raw：§4.7，spike `vi` 8 条 PASS。
- `F-PTY-1` 按 cwd 池化：评估为不合并（语义不契合），只合并资源上界 + TTL 回收；§3.3 / §4.8，spike `AT-ACP-CAP`。
- `F-DIFF-2` 空基线 diff：§4.9，probe `14e`；worker 写入基线：`WorkerWriteBaselines` + `GetWriteBaseline`，spike `wb` 6 条 PASS。
- `F-BUD-1` 合计 16 MiB + 拒绝恢复：§4.10，spike `R-TURN-IMAGE-BUDGET`。
- `F-ORC-4` 配置块：§3.7，`R-ORC-POLICY-*`。
- `F-TRM-2` release 收敛：§4.8，`AT-ACP-RELEASE`。

### 11.5 复核 round-01 / round-02 整改（后台面板、Goal 回执、回路归属）

- **后台工作区编排状态停滞**：`MainWindowViewModel.ApplyOrchestratorState` 原来在 `state != _state` 时直接 return，后台工作区的 `Changed` 快照被丢弃。现在先对快照所属工作区的 `OrchestratorCard` 应用，只有当前工作区才刷新绑定；切工作区时 `ProjectOrchestratorCard` 按 `Orchestrator.State` 补投影（运行中快照或同 `PlanId` 的终态快照）。证据：探针 `BG-SNAPSHOT`（`status=running plan=op-bg current=True`）。
- **Goal 武装回执**：`SetOrchestratorGoal` 原来先无条件 `loop.Arm(...)`，再返回 `loop.HasCarrier()`；没有 reviewer 时实际已进入 Armed，却把回执报成「未开启」。现在 `ReviewLoopService.Arm` 返回 `bool`，`SetOrchestratorGoal` 直接返回该结果（对齐 ChatACP `setAssistantGoal` 的 boolean），无 reviewer 时另记一条「无法自动再送审」的日志。证据：`r2` 的 `R2-ARM-RECEIPT`（`receipt=True active=True carriers=0`）。
- **后台 FAIL 的复核回路归属**：`CreateReviewLoop()` 原来无参数、固定捕获当前 `_state` 与 `_workers`；`SetOrchestratorGoal(state)` 可代表后台工作区，首次 FAIL 会让 A 的复核用 B 的 worker 池、cwd 与状态投影。现在 `CreateReviewLoop(WorkspaceState)` 从该 state 自己的 `Runtime.Workers` 建回路，目标工厂绑定该 state 的 `ActiveSession`，`Changed` 只在它是当前工作区时投影。证据：探针 `BG-REVIEWLOOP-OWNER`（`own=True distinct=True`）。

---

## 12. 逐条验收目标映射

| 目标 | 本轮交付 | 可核对证据 |
|------|----------|------------|
| 1 提交清单 | §1 十条（hash / 标题 / 改动面 / 要点） | `git log -10` |
| 2 三分类 | §2 每条唯一分类 + 文件 / 符号 | 各小节表格；§7.2 修正项 |
| 3 缺失项合并评估 | §3 逐项判定，无「待定」 | §3.1–§3.7 |
| 4 需要合并的实现 | §4 / §11 | 代码落点 + `orc` / `turn` / `vi` / `wb` / `AT-*` / `R2-ARM-RECEIPT` / `BG-SNAPSHOT` / `BG-REVIEWLOOP-OWNER` 断言 |
| 5 缺陷全部修复 | §5 审计清单结清 + round-01/02 评审项 | `R-ORC-REVIEW-CANCELLED`、`LeaderOwnerText`、`D-10` 三处日志、`BG-SNAPSHOT`、`R2-ARM-RECEIPT`、`BG-REVIEWLOOP-OWNER` |
| 6 编译 + harness | §6.1 / §6.2 | 根 `build.ps1` exit=0；七场景 exit=0 / stderr=0 |
| 7 文档 | 本文档 | §7 / §8 / §9 / §10 |
