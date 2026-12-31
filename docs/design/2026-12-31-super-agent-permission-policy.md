# Super Agent 审批策略：按「立即生效的高风险」重定判定矩阵（2026-12-31）

状态：已落地。范围：`desktop/Coax.Desktop`（`CoaxCommandRegistry` 门禁/谓词/审计、`TodoEvidenceVerifier`
执行点授权、能力面与卡片文案）+ 真实宿主 mock 探针 `scripts/agent/probe.ps1 shot permission-policy`。
关联：`2026-12-29-superagent-permission-card.md`（审批卡链路与终态码）、
`done/2026-12-15-coax-superagent-command-surface.md`（命令面口径）。

## 1. 目标与判定标准

用户原话：「Super Agent不应该如此频繁的请求授权，应该只有真实且立即生效的高风险操作才请求，创建TODO这种远远算不上」。

把「是否需要用户授权」统一收进 `Services/CommandApprovalPolicy.cs`（R1–R4）：

- **R1 文档级、延后生效 → 永不弹卡**：只写描述性数据，当前不产生外部效果或代码执行。
- **R2 立即生效、可逆、仅本地配置 → 不弹卡但有审计**。
- **R3 立即生效、破坏 / 外部可见 → 保留入口卡**。
- **R4 延后但会执行代码 → 写入不弹卡，把门禁挂到真正执行的位置**（`reason=execution_gate`）：
  有审批面时弹同一张卡；自动继续轮不弹卡，返回可行动错误码 + `message` + 会话流 `SystemRow` 提示；
  没有审批面时返回 `PERMISSION_REQUIRED`（不再静默执行）。
- **R5 判定纪律**：fail-closed 只用于本来就是门禁点的动作；不再因查询 / 参数缺失把文档级写入升级成卡；
  每次裁决都有 `coax.command` 审计（命令名、脱敏参数、决策、原因、耗时），批准路径也写入 `reason=`；
  卡片一行可读说明「批准后立即发生什么」（`If approved, this runs immediately: …`），不暴露内部原因词。

`CoaxCommandRegistry.ExecuteAsync` 入口判定改为 `CommandApprovalPolicy.EntryReason(descriptor)`；
`AgentCapabilityServer` 的 `coax_capabilities` 输出 `requiresApproval = RequiresEntryCard`，并新增
`approvalAtExecution`（`todo.complete` / `automation.enable` / `automation.run`）；`coax_do` 描述同步新口径。

## 2. 审批矩阵（逐条对账）

现行 gated 点共 **15** 条（= 描述符级 10 + 运行期谓词 4 + 执行点 1），与探针库存
`METRIC commands total=75 gated=15 ratio=0.200` 一致；下表前 15 行为现行门禁点，末尾为已放宽 / 改挂的旧门禁点。

| # | 命令 / 位置 | 门禁来源 | 效果时机 | 可逆性 | 影响面 | 外部可见 | 最终裁决 | 理由 |
|---|---|---|---|---|---|---|---|---|
| 1 | `session.delete` | `RequiresApproval+Destructive` | 立即 | 不可逆（删磁盘会话目录） | 本地工作区会话 | 否 | 保留（R3） | 真实且立即生效的破坏 |
| 2 | `automation.delete` | `RequiresApproval+Destructive` | 立即 | 不可逆（删作业） | 本地调度配置 | 否 | 保留（R3） | 立即删除不可恢复 |
| 3 | `notification.channels.delete` | `RequiresApproval+Destructive` | 立即 | 不可逆（删渠道与凭据） | 本地通知配置 | 否 | 保留（R3） | 立即删除凭据配置 |
| 4 | `workflow.delete` | `RequiresApproval+Destructive` | 立即 | 不可逆（删脚本） | 本地脚本库 | 否 | 保留（R3） | 立即删除脚本文件 |
| 5 | `todo.delete` | `RequiresApproval+Destructive` | 立即 | 不可逆（删 TODO） | 工作区 TODO 队列 | 否 | 保留（R3） | 立即丢弃条目不保留审计轨迹 |
| 6 | `chat.reject-hunk` | `RequiresApproval+Destructive` | 立即 | 有损（丢弃未应用变更） | 当前会话变更 | 否 | 保留（R3） | 变更内容丢失不可恢复 |
| 7 | `workflow.run`（`CoaxCommandRegistry.cs`） | `RequiresApproval`（本轮补齐） | 立即 | 不可逆（脚本可任意执行） | 工作区 / 宿主 | 取决于脚本（可外部） | 保留入口卡（R4 立即执行） | 原先谓词为空、直接跑脚本；与 R3 同级立即执行代码 |
| 8 | `mail.account.delete` | `RequiresApproval+Destructive`（`MailCommands.cs`） | 立即 | 不可逆（删账户与加密凭据） | 本地邮箱凭据 | 否 | 保留（R3） | 立即删除凭据 |
| 9 | `mail.send` | `RequiresApproval`（`MailCommands.cs`） | 立即 | 不可逆（邮件已发出） | 外部收件人 | 是 | 保留（R3） | 外部可见、不可撤回 |
| 10 | `mail.rule.delete` | `RequiresApproval+Destructive`（`MailCommands.cs`） | 立即 | 不可逆（删规则） | 本地邮件规则 | 否 | 保留（R3） | 立即删除规则 |
| 11 | `automation.create` | 谓词：携带 `script`/`precheck`/`task`，或 `jobToggle` 目标为命令类作业 | 延后（写入即武装未来调度执行） | 可逆（可停用 / 删除 / 改写） | 调度器将执行脚本 / 任务 | 否（执行时可能） | 保留入口卡（R4 武装执行） | 避免「创建即启用命令作业」绕过 `automation.enable` 门禁；仅查询失败不再 fail-closed（目标不存在交 handler 报错） |
| 12 | `automation.edit` | 谓词：写入命令类字段，或目标作业本身是命令类 | 延后（改写既有武装作业） | 可逆 | 调度器将执行脚本 / 任务 | 否（执行时可能） | 保留入口卡（R4 武装执行） | 同上；目标不存在返回 false 交 handler 报错 |
| 13 | `automation.enable` | 谓词：`enabled=true` 且目标作业是命令类 | 延后（启用周期执行） | 可逆（停用免费） | 周期无人值守执行 | 否（执行时可能） | 保留入口卡（R4 执行点） | 启用即授权后续周期执行；停用不弹卡 |
| 14 | `automation.run` | 谓词：目标作业是命令类 | 立即触发一次执行 | 不可逆（执行本身） | 脚本 / 任务运行 | 取决于脚本 | 保留入口卡（R4 执行点） | 立即执行代码 |
| 15 | `todo.complete`（执行点：`TodoEvidenceVerifier`） | 入口谓词移除；执行点调用 `RequestExecutionApprovalAsync("todo.check", reason=execution_gate)` | 延后（完成验证时真正要跑命令） | 可逆（未授权不执行、状态不变） | 验证命令（check.command / 命令证据复跑） | 否 | 改挂执行点（R4） | 建单 / 编辑不再弹卡；仅当验证阶段真要执行命令时弹卡；拒绝 / 超时 / 取消不跑且 TODO 停在原状态（Review 仍 Review）；自动轮返回 `PERMISSION_REQUIRED_AUTO` + 可读提示 |
| — | `todo.create` | 旧谓词 `ChecksJsonNeedsApproval` → **移除** | 延后（仅落库） | 可逆 | 工作区 TODO 队列 | 否 | 放宽（R1） | 写 `checksJson` 只是字符串落库，不执行；原先被高频卡丢单（`PERMISSION_TIMEOUT`） |
| — | `todo.edit` | 旧谓词 `ChecksJsonNeedsApproval` → **移除** | 延后（仅落库） | 可逆 | 工作区 TODO 队列 | 否 | 放宽（R1） | 同上；命令要到完成验证时才跑 |
| — | `notification.channels.upsert` | 旧 `RequiresApproval: true` → **false** | 立即 | 可逆（可覆盖 / 删除） | 本地通知配置（含 webhook / 密钥） | 否 | 放宽（R2，保留审计） | 可逆本地配置写入；`token/key/password/secret` 在审计摘要中脱敏为 `<redacted>` |
| — | `workflow.create` / `mail.rule.upsert`（既有非门禁） | 无 | 延后 / 本地配置 | 可逆 | 本地脚本 / 规则 | 否 | 保持不弹卡（R1/R2） | 与策略一致，未新增门禁 |

补充：`todo.complete` 的入参 / 查询失败 fail-closed 已删除（`data is not JsonObject → true` 属于 R5 明令禁止的
「参数查不到就升级成卡」），现在只有真正要跑命令时才进入执行点判定。

## 3. 实现落点

| 位置 | 改动 |
|---|---|
| `Services/CommandApprovalPolicy.cs` | 新增统一判定：`EntryReason` / `RequiresEntryCard` / `ExecutionReason = execution_gate` / `MayRequireExecutionApproval` |
| `Services/CoaxCommandRegistry.cs` | 入口用策略取原因；移除 `ChecksJsonNeedsApproval` / `TodoCompleteNeedsApproval` 及 todo 三处谓词；`notification.channels.upsert` 降为 false；`workflow.run` 标 `RequiresApproval: true`；新增 `RequestExecutionApprovalAsync`（同卡 / 超时 / 取消 / 自动轮 / 审计）；批准路径审计补 `reason=`；自动轮返回 `message` 并调 `StreamNotice`；`ToResult` 保留 `PERMISSION_*`；`HasApprovalPredicate` 供探针清点 |
| `Services/Todo/TodoEvidenceVerifier.cs` | 构造可注入执行点授权回调；`check.command` 与命令证据复跑前先 `AuthorizeCommandAsync`；无审批面返回 `PERMISSION_REQUIRED`；`TodoVerificationResult` 增加 `Permission / PermissionMessage` |
| `Services/Todo/TodoModels.cs` | `TodoVerificationResult` 增加可选 `Permission` / `PermissionMessage` |
| `Services/Agent/AgentTodoDetail.cs` | `CompleteAsync` 接收授权回调；权限未通过时不扣验证失败次数、不改状态，返回 `PERMISSION_*` 与可读 message |
| `Services/Todo/TodoAutopilot.cs` | 权限未通过直接返回可行动错误，不计失败 / 不驳回 Review |
| `ViewModels/MainWindowViewModel.AgentCommands.cs` | `todo.complete` 把注册表 `RequestExecutionApprovalAsync` 接到 `AgentTodoDetail` |
| `ViewModels/MainWindowViewModel.AgentRuntime.cs` | 注册表审计镜像到探针钩子；`StreamNotice` 落到 Super 会话流 `SystemRow` |
| `ViewModels/MainWindowViewModel.AgentApproval.cs` | 卡片文案改为一行「If approved, this runs immediately: <立即效果>」，不再显示内部 reason 词 |
| `Services/Agent/AgentCapabilityServer.cs` | `requiresApproval` 走策略；新增 `approvalAtExecution`；`coax_do` 描述同步 R1/R4 与自动轮可行动 message |
| `scripts/agent/probe.ps1` + `Views/MainWindow.PermissionPolicyProbe.cs` | 新场景 `permission-policy`（真实宿主 + mock 宿主，不触网） |

## 4. 验证（真实宿主 mock 探针，本轮实测）

命令：`pwsh -NoProfile -File scripts/agent/probe.ps1 shot permission-policy -Dir artifacts\probe\perm -Full`
结果：`probe.json total=24 pass=24 fail=0`（含 `#` 外所有断言；报告 `90-permission-policy.probe.txt`）。
说明：本轮用 `run.ps1 --shot`（真实 Avalonia 宿主窗口 + mock agent，隔离 `CHATACP_HOME`），
审批卡通过宿主内真实 `PermissionCardRow` 挂起 / 由探针解析，不依赖前台键鼠。

- **场景 A（正向）**：默认 `agent.autoApprove=true`（内置常驻授权）下 `todo.create`×3（带 `kind=command`）→
  `todo.edit` → `todo.complete`：审批卡数 **0**，全部成功；`queue.json` 3 条、`events.jsonl` 3 条 `todo.created`；
  6 条 `coax.command` 审计行中 `reason=requires_approval` / `reason=argument_requires_approval` 计数 **0**；
  另在 `autoApprove=false` 询问模式下 `todo.create` / `todo.edit`（带命令检查）仍 **0 卡**。
- **场景 B（负向对照）**：`mail.send`（超时）、`session.delete`（拒绝）、`todo.delete`（批准）、
  `mail.account.delete`（拒绝）、`notification.channels.delete`（取消）全部弹卡；终态码分别为
  `PERMISSION_TIMEOUT` → `PERMISSION_DENIED` → 批准执行成功 → `PERMISSION_DENIED` → `PERMISSION_CANCELLED`；
  拒绝 / 超时 / 取消共 4 条 `denied=true` 审计；额外一条 `todo.delete` 拒绝后条目仍在（handler 未执行）。
- **场景 C（无人值守）**：`autoContinue=true` 下 `todo.create` / `todo.edit` 仍成功且无 `PERMISSION_REQUIRED_AUTO`；
  `todo.complete` 的执行点门禁返回 `PERMISSION_REQUIRED_AUTO` + 可读 `message`（`Auto-continue turn cannot approve deferred execution …`）
  并落 1 条会话流 `SystemRow`；`workflow.run` 同样返回可行动错误 + 会话流提示（不再静默死路）。
- **场景 D（执行点）**：`autoApprove=false` 下完成带命令检查的 TODO：
  弹卡文案为 `If approved, this runs immediately: Run TODO check command: …`；批准后命令真跑
  （`approved_marker.txt` 存在）且条目 Done，审计 `reason=execution_gate decision=approved`；
  拒绝后 `denied_marker.txt` 不存在、返回 `PERMISSION_DENIED`、条目停在 **Review**，审计
  `coax.command name=todo.check … denied=true decision=denied reason=execution_gate …`。

### 4.1 改前 / 改后数量对比（同一脚本：create → edit → complete，询问模式 `autoApprove=false`）

| 指标 | 改前 | 改后（本轮探针） |
|---|---|---|
| 审批卡数 | 3（create / edit / complete 各 1） | 1（仅 complete 执行点 `execution_gate`） |
| 审批原因分布（`reason=`） | `argument_requires_approval: 3` | `execution_gate: 1` |
| 首次通过率（无卡直接成功 / 命令数） | 0 / 3 = 0% | 2 / 3 = 66.7%（默认 `autoApprove=true` 下场景 A 为 3/3 = 100%） |
| gated 命令占全部命令 | 17 / 75 = 22.7% | 15 / 75 = 20.0% |

改前数值口径：依据改动前 `CoaxCommandRegistry.cs` 描述符表（10 条入口）+ 7 处谓词逐条判定，并与
`2026-12-29-superagent-permission-card.md` §5.2 的实测（`todo.create` 命令检查项触发 1 张审批卡）一致；
本轮工作区已有他人未提交改动，未回退整树重跑旧二进制。改后数值为本轮探针 `METRIC` 行实测
（`METRIC scenario=abc ask-mode cards=1 commands=3 firstPass=0.667 reasons=[reason=execution_gate:1]`、
`METRIC commands total=75 gated=15 ratio=0.200`）。

### 4.2 构建

`pwsh -NoProfile -File build.ps1 -Dev -Fast` → 0 warning / 0 error（探针影子构建同样 0/0）。
仓库当前没有 `desktop/Coax.Desktop.Tests` 目录，未新增测试套件。

## 5. 未验证 / 边界

- **改前旧二进制未在本轮重跑**（见 §4.1 口径）；如需严格同二进制 A/B，应在提交前干净检出改前提交重跑同一探针。
- **MCP `todo_complete` 路径**（`TodoAutopilot.CompleteToolAsync` 的宿主侧 verifier）没有 Super 审批表面：
  带命令检查项时现在返回 `PERMISSION_REQUIRED` 可行动错误而非静默执行；如需该路径也能跑命令检查，需后续把
  审批表面注入 `TodoAutopilot` 或提供一次性票据。
- **计划任务到点自动触发**仍由「启用命令类作业」时的授权承担，不在每次 cron 触发时弹卡（后台无交互面）。
- 未做前台键鼠点击验收；卡片挂起 / 审批 / 拒绝通过真实宿主内的 `PermissionCardRow` 回调完成。
