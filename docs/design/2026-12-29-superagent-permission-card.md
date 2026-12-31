# Super agent 命令审批闭环（2026-12-29）

状态：已落地。范围：`desktop/Coax.Desktop`（注册表门禁 + Super 会话流权限卡 + 工具描述 + 单测 / 探针）。
关联：`done/2026-12-15-coax-superagent-single-session.md` §3.2 / §9.3 的「权限卡 UI 未启用」与
`BACKLOG.md` §2.12 P2 授权域条目。

## 1. 现象

Super agent 通过 `create_todo`（以及任何带 `requiresApproval` / `Destructive` / 运行期谓词的命令）
触到门禁时，工具返回 `PERMISSION_REQUIRED`，界面没有任何授权申请。用户无从批准，
命令永远不会执行，只能让 agent 去掉检查项绕开——审批机制在生产路径上是死路。

## 2. 根因复核（逐条对账）

| # | 原文结论 | 本轮复核 | 证据 |
|---|---|---|---|
| 1 | 门禁只返回码，从不弹卡 | 属实 | 改前 `CoaxCommandRegistry.ExecuteAsync` 的门禁分支直接 `return CoaxCommandResult.PermissionRequired(...)`，没有挂起语义 |
| 2 | 生产代码无 `approved: true` 调用点 | 属实 | `grep "approved: true"` 只命中 `desktop/Coax.Desktop.Tests/**`；生产三处调用恒 `approved: false`（`SuperagentTools.cs:760/1047/1120`） |
| 3 | 工具面恒定传 false | 属实 | 同上三行；`todo.create` 走 `CommandAsync("todo.create", …)`，命令类检查项必然命中 `ChecksJsonNeedsApproval` 谓词 |
| 4 | `coax_do` 描述指向不存在的界面入口 | 属实 | 改前描述写「返回 PERMISSION_REQUIRED 时改为请用户在界面执行」，界面没有「执行待批准命令」入口 |
| 5 | 文档已把该缺口记为未做 | 属实 | 单会话文档 §9.3「`PERMISSION_DENIED` 返回码未实现：权限卡 UI 未启用」；`BACKLOG.md` §2.12「需权限卡与本轮授权，按需再开」 |
| 6 | 可复用 `PermissionCardRow` / `ShowPermissionCard` | 属实 | `Rows.cs:3180`、`MainWindowViewModel.Session.cs:1422`、`App.axaml` 的 `DataTemplate`；该链路此前只服务 ACP `session/request_permission` |

结论：六条全部属实，没有已变化的部分。缺陷是「门禁有判定、没有交互」。

## 3. 实现

### 3.1 状态机

一次需授权调用经历四个阶段：

1. **判定**：`RequiresApproval` / `Destructive` / 运行期 `ApprovalPredicate` 命中 → 得到
   `approvalReason`（`requires_approval` / `destructive` / `argument_requires_approval`）。
2. **分流**：
   - `autoContinue`（自动继续轮）→ 不询问、不弹卡，直接 `PERMISSION_REQUIRED_AUTO`；
   - 调用方显式 `requestApproval: false`（探针非交互断言 / 单测）或注册表没挂审批表面
     → 直接 `PERMISSION_REQUIRED`（fail-closed，与改动前一致）；
   - 其余 → 进入挂起。
3. **挂起**：`CommandApprovalRequest`（命令名 / 描述 / 原因 / destructive / 脱敏参数摘要）交给
   `ApprovalHandler`；窗口实现在 UI 线程把 `PermissionCardRow` 追加到**发起本次调用的 Super 会话流**
   （`_superRuntime.Rows`），并进注意力收件箱。等待由两个令牌共同终止：
   `ct`（MAF 传下来的回合令牌）与 `ApprovalTimeout`（默认 10 分钟）。
4. **结算**：
   - 批准 → 同一次调用以已授权身份继续执行 handler，结果原样回给工具调用；
   - 拒绝 → `PERMISSION_DENIED`，handler 不执行；
   - 超时 → `PERMISSION_TIMEOUT`，handler 不执行；
   - 回合停止 / 卡片被关闭 → `PERMISSION_CANCELLED`，handler 不执行。

超时与回合取消在注册表里用两个独立令牌区分（`CancellationTokenSource(ApprovalTimeout)` 与
`CreateLinkedTokenSource(ct, expiry)`）：裁决为 Cancelled 时，回合没被取消、截止时间已到 → 归为超时。
卡片在任何终止路径上都会被收口为不可点（批准 / 拒绝由 `ResolveCommandApproval` 置 `IsResolved`，
取消 / 超时由 broker 的令牌回调或 `CancelPendingCommandApprovals` 置位）。

回合结束兜底：`OnSuperTurnEnded` 调 `CancelPendingCommandApprovals`，工具侧若随回合被框架中止，
不会留下一张还挂着、点了也没人接的卡。

### 3.2 关键落点

| 位置 | 作用 |
|---|---|
| `Services/CoaxCommandRegistry.cs`：`CommandApprovalRequest` / `CommandApprovalDecision` / `ApprovalHandler` / `ApprovalTimeout` | 审批请求、裁决枚举与等待通道 |
| 同文件 `ExecuteAsync` 门禁分支 + `AskAsync` | 分流、挂起、超时 / 取消归因、四种终态审计 |
| `ViewModels/MainWindowViewModel.SuperagentApproval.cs` | 卡片落在 Super 会话流；批准 / 拒绝 / 取消结算；回合结束兜底 |
| `ViewModels/MainWindowViewModel.Superagent.cs:133` | 装配点：`_superRegistry.ApprovalHandler = RequestCommandApprovalAsync` |
| `ViewModels/Rows.cs:3185` + `App.axaml:806` + `Themes/Scoped.Chat.axaml` | 卡片加 `destructive` 徽章（ACP 权限卡传 false，外观不变） |
| `Services/Superagent/SuperagentTools.cs:230` | `coax_do` 描述改为与实现一致：批准即执行、拒绝 `PERMISSION_DENIED`、超时 `PERMISSION_TIMEOUT`、取消 `PERMISSION_CANCELLED` |

### 3.3 卡片内容

- 标题：命令名（如 `todo.create`）；
- 描述：`Super command needs your approval (<reason>). <命令描述>`；
- 参数摘要：复用 `CoaxCommandRegistry.Summarize`（`token` / `key` / `password` / `secret` 脱敏为
  `<redacted>`，单值截断 120 字符）。摘要里的值不再二次 JSON 编码，卡片上可直接读；
- destructive 命令额外显示红色 `destructive` 徽章；
- 选项：`Approve` / `Reject`；结算后卡片显示「Approved — running now」/「Rejected — command not executed」/
  「No decision — command not executed」。

### 3.4 审计

`coax.command` 行新增 `decision=` 终态，四种可区分：

```
coax.command name=todo.create args={...} ok=True approved=True auto=False decision=approved ms=22
coax.command name=todo.delete args={...} ok=False denied=true decision=denied reason=requires_approval approved=False auto=False
coax.command name=… ok=False denied=true decision=timeout reason=… approved=False auto=False
coax.command name=… ok=False denied=true decision=auto reason=… approved=False auto=True
```

批准路径继续输出执行耗时 `ms=`；审计与卡片摘要共用同一份脱敏结果。

## 4. 边界（本轮不做）

- **不记授权**：一次批准只管本次调用；没有「本轮授权」、没有一次性票据复用、没有按「工具 + 参数」的
  免问规则。原单会话文档 §3.2 的「允许本轮」设计据此收窄为逐条审批，round-scope 留给后续。
- 审批范围不缩水：`requiresApproval` / `Destructive` / 运行期谓词的判定原样保留；
  `todo.create` 的命令类检查项照旧需要批准。
- 自动继续轮依旧无权批准（`PERMISSION_REQUIRED_AUTO`），路径上没有「自我批准」的分支。
- 后台工作区会话的 ACP 权限卡链路未改；本次只给注册表补了 Super 自己的审批表面。

## 5. 验证

### 5.1 单测（`desktop/Coax.Desktop.Tests`）

新增，全部走真实注册表：

- `CoaxCommandRegistryTests.Approval_Card_Approved_Runs_Handler_And_Audits_Approved`：批准后 handler 调用一次、
  审计含 `decision=approved` / `approved=True` / `ms=`，摘要含 `<redacted>` 且不含凭据原文；
- `Approval_Card_Denied_Skips_Handler_And_Returns_PermissionDenied`：拒绝时 handler 不执行、返回 `PERMISSION_DENIED`、
  审计 `decision=denied`；
- `Approval_Card_Timeout_Skips_Handler_And_Returns_PermissionTimeout`：50 ms 截止时间到点 → `PERMISSION_TIMEOUT`；
- `Approval_Card_Turn_Cancel_Returns_PermissionCancelled`：回合令牌已取消 → `PERMISSION_CANCELLED`；
- `Auto_Turn_And_Free_Command_Never_Request_Approval`：自动轮不询问、免审批命令不多弹卡；
- `SuperagentCommandSurfaceTests.Todo_Command_Check_Goes_Through_Approval_Card_Before_Creating`：
  `todo.create` 命令检查项拒绝不落盘、批准真的写入宿主。

既有「未审批即拒」断言保持不变：注册表没有审批表面时仍是 `PERMISSION_REQUIRED`（fail-closed），
探针的非交互入口显式传 `requestApproval: false`，语义与改动前相同。相关套件
（`CoaxCommandRegistryTests` / `SuperagentCommandSurfaceTests` / `SuperagentCapabilityTests` /
`SuperagentTodoAutomationTests`）本轮全绿。

### 5.2 探针（真实宿主，mock 档）

`pwsh -File scripts/agent/probe.ps1 shot superagent -Full`，`90-superagent.probe.txt` 新增：

```
[SA2e/approve].assert.approve pass result=True/ok stored=1 reason=True destructive=False args='{"workspace":"…","title":"探针审批 TODO","checksJson":"[{\"kind\":\"command\",\"command\":\"exit 0\"}]"}'
[SA2e/audit].assert.audit pass line='coax.command name=todo.create … ok=True approved=True auto=False decision=approved ms=22'
[SA2e/reject].assert.reject pass result=False/PERMISSION_DENIED destructive=True resolved=True
[SA2e/audit-deny].assert.audit-deny pass line='coax.command name=todo.delete … denied=true decision=denied reason=requires_approval approved=False auto=False'
```

截图（`artifacts/probe/last`）：

- `90a-command-approval-pending.png`：`todo.create` 卡显示命令名、原因、脱敏参数摘要、Approve / Reject；
- `90b-command-approval-destructive.png`：`todo.delete` 卡带红色 `destructive` 徽章，上一张卡已显示
  「Approved — running now」。

场景 33 项断言全绿（total=33 pass=33 fail=0）。

## 6. 残余

- 超时 / 回合取消的卡片文案是通用的「No decision — command not executed」；返回码可区分，
  卡面不区分（broker 只拿到合并令牌）。
- 审批等待期间 `Coax` 不显示「等待用户批准」的独立状态条，只靠会话流卡片与注意力徽标。
- 逐条审批在连续多条写命令时会连续出卡；「本轮授权」仍在 BACKLOG 的 P2 授权域里。

---

> 2026-12-31 口径更新：审批矩阵已按「立即生效的高风险」重定（R1–R4），详见 2026-12-31-super-agent-permission-policy.md。
todo.create / 	odo.edit 的命令检查项不再弹卡；	odo.complete 改挂到验证执行点（reason=execution_gate）；
otification.channels.upsert 放宽为审计；workflow.run 补入口卡；自动轮返回可行动错误码与可读提示。本文 §4「审批范围不缩水」等旧描述以新策略文档为准。

