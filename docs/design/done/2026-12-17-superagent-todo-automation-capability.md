# Super agent：TODO / Automation 操作能力补齐（2026-12-17）

## 1. 需求与范围

用户原话：「创建TODO：1. 补齐Super Agent对Automation和TODO列表的所有操作能力」。

本轮只补命令面（`coax_capabilities` 可见、`coax_do` 可调），不改 MCP 工具面：

| 能力 | 改动 |
|---|---|
| `todo.get` | 新增。返回单条 TODO 的正文 / 验收 / 检查项 / 证据 / 交接 / 最近事件，正文按 `TodoPolicy` 的 `maxBodyBytes` 截断并标 `truncated` |
| `todo.complete` | 新增。宿主执行条目自带的机器检查项，全部通过才转 Done；无检查项 → `TODO_NO_EVIDENCE`，任一失败 → `TODO_CHECK_FAILED` 且状态不变 |
| `automation.get` | 新增。返回 list 刻意省略的正文与全部字段（prompt / task / script / input / precheck / channels / runAgent / agentPrompt / agentTimeoutMs / reuseSession / missedRunGraceMinutes） |
| `automation.edit` 扩参 | 新增 `target`（改目标工作区，与定位用 `workspace` 分离）、`channels / precheck / task / script / input / reuseSession / missedRunGraceMinutes / runAgent / agentPrompt / agentTimeoutMs` |
| `automation.create` 扩参 | 同上可选字段，使 Super 能创建 script / task / agent 段作业；`prompt` 在存在 `task` / `script` 时可空 |

`todo.delete` / `automation.delete` 仍为 destructive，未并入新增白名单；不做批量删除 / 批量改。

## 2. 实现落点

- 纯逻辑：
  - `Services/Superagent/SuperagentAutomationCapability.cs`：`Find`（id + 工作区消歧）、`Detail`（完整投影）、`Merge`（省略保持原值 / 空串清除 / 目标与触发方式校验）。
  - `Services/Superagent/SuperagentTodoDetail.cs`：`Get`（截断 + 最近事件）、`CompleteAsync`（复用 `TodoEvidenceVerifier`，只跑条目自带 checks）。
- 宿主接线：`MainWindowViewModel.SuperagentCommands.cs` 新增 `TodoGet` / `TodoCompleteAsync` / `AutomationGet`，`AutomationEditAsync` 改为接收 `SuperagentAutomationEdit`；改目标时先 `UpsertJob` 到新工作区，再删除旧副本，删失败则回滚新副本（避免同 id 两条作业）。
- 透传：`ISuperagentToolHost.SuperagentCreateAutomation` 增加可选 `SuperagentAutomationFields`，生产实现原样传给 `AutomationService.UpsertJob`；`UpsertJob` 签名语义未动。
- 审计：`todo.complete` 的完成事件 actor 记为 `superagent`（`TodoStore.Complete` 增加可选 `actor`，默认值仍是 `agent`）；改目标另写一条 `superagent` 日志。`coax.command` 行按命令名与 `target` 参数即可区分。
- 失败明细：注册表 `ToResult` 在失败时保留 outcome 的 `data`，`TODO_CHECK_FAILED` 因此能带回每条 check 的 `ok / detail`（exit code 或匹配结果）。

## 3. target 的语义（与现有产品规则对齐）

- `workspace` = 定位参数（默认全部作业中按 id 查找）。
- `target` = 改目标，取值 `@super` / `@all` / 已登记工作区路径或显示名：
  - `@super` 仅 `cron`；`@all` 仅 `turn`；`@control` 是内部目标，拒绝。
  - cron 改到 `@all` 会被调度器永久跳过（`AutomationService.FireNow` 与派发循环都拒绝 `@all` + 非 turn），因此直接返回 `AUTOMATION_BAD_ARGS`，提示改用 `@super`。
  - 启停作业（`action=jobToggle`）不允许改目标。
- 原任务文本写的是「target（@super / @all / 注册路径），只允许 cron」。按 2026-12-17 的既定语义（`@all` 仅 Primary turn、cron 跨工作区统一 `@super`），实现为「target 的合法值随触发方式而定」，并保留 `@all` 在 turn 作业上的可用性。`@all` + cron 不落盘，避免生成永不触发的作业。

## 4. 验证

- `pwsh -File build.ps1 -Dev -Fast`：0 warning / 0 error（2026-12-17 19:27）。
- `dotnet test --filter FullyQualifiedName~Superagent`：190 passed（新增 `SuperagentCapabilityTests` 12 例）。
  - `todo.get`：正文 / 验收 / checks / evidence / handoff / 最近事件；未知 id → `TODO_UNKNOWN_ID`；64 字节上限截断不拆码点。
  - `todo.complete`：checks 全绿 → Done 且事件 actor=`superagent`；文件不匹配 → `TODO_CHECK_FAILED`、状态保持 Pending、无 `todo.completed` 事件；无 checks → `TODO_NO_EVIDENCE`。
  - `automation.get`：完整字段；未知 id 在定位函数返回 null（宿主映射 `AUTOMATION_NOT_FOUND`）。
  - `automation.edit`：改 prompt 不动 channels / precheck / task / script / agent 段；空串与 `[]` 才清除；`input` 白名单；`target` 与触发方式匹配，三种非法组合被拒。
  - `automation.create`：task / script / input / precheck / reuseSession / missedRunGraceMinutes / runAgent / agentPrompt / agentTimeoutMs / channels 落盘可读回；纯脚本作业允许空 prompt；`@super` 拒绝脚本 / 任务 / agent 字段。
  - 注册表：三条新命令存在；`automation.edit` / `automation.create` 的新参数已登记；未登记参数仍 `UNKNOWN_PARAM`。
- `pwsh -File scripts/agent/probe.ps1 shot superagent -Full`：20/20 pass，exit 0；新增 `SA2d/automation-detail`
  走真实注册表 `automation.create → get → edit(channels) → get → delete`，读回 `channels=[ops]` 且 prompt / precheck 未变。

## 5. 残余

- `automation.edit(target=...)` 的「`AllJobs` 读回 `Workspace=@all`」由探针覆盖（真实 `AutomationService`）；单测覆盖同一合并函数与目标校验。xunit 进程直连 `AutomationService` 会读写真 `~/.chatacp/cron.json`，未在单测里做。
- `automation.get` 的 `AUTOMATION_NOT_FOUND` 分支只在宿主（窗口）里两行拼接，未单独起窗口单测。
