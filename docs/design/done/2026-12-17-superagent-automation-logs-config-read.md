# Super agent：automation.logs / config.read 与 @all 脚本校验（2026-12-17）

## 1. 范围

承接 `2026-12-17-superagent-todo-automation-capability.md`（`todo.get` / `todo.complete` / `automation.get` /
`automation.create` / `automation.edit` 扩参）。本轮补齐同一能力族剩下的三项：

| 能力 | 行为 |
|---|---|
| `automation.get` 工具面 | 新增 `automation_get` 工具，直接复用命令面 `automation.get`，工具与 `coax_do` 同一实现 |
| `automation.logs` | 新增。返回单条作业最近的跳过 / 失败原因（`CronSkipRecord`）与最近一次执行日志尾部（`<workspace>/.chatacp/validation/cron-<id>-*.log`） |
| `config.read` | 新增。白名单 `~/.chatacp/cron.json`、`~/.chatacp/coax-channels.jsonc`；`appSecret` / `signSecret` 整值替换，`webhook` 保留 scheme + host |
| `automation.create` 脚本校验 | `@all`（跨工作区）作业的 `script` 必须是绝对路径，否则 `AUTOMATION_BAD_SCRIPT_PATH`；编辑路径原本已由 `SuperagentAutomationCapability.Merge` 校验 |

工具面新增 `automation_get` / `automation_logs` / `config_read` / `todo_get` 四个 MCP 工具，
全部转发到已登记的 Coax 命令，参数校验与宿主实现只有一份。

## 2. 实现落点

- 纯逻辑：
  - `Services/Superagent/SuperagentConfigRead.cs`：`ResolvePath`（target → 白名单文件）、`Read`、`Redact`（正则覆盖 JSON / JSONC，不解析注释文件）。
  - `Services/Superagent/SuperagentAutomationLogs.cs`：`Rows`（按作业过滤跳过记录、按时间倒序、`limit` 截断）、`LatestRunLog`（多工作区取文件名最大的日志，取尾部）。
- 宿主：`ISuperagentCommandHost.AutomationLogsAsync` / `ConfigRead`；`MainWindowViewModel.SuperagentCommands` 里 `@all` 作业的日志在 UI 线程枚举已登记工作区后逐个查找，具体工作区只看自己。
- 注册表：`automation.logs`（id / workspace / limit）、`config.read`（target），`automation` 与 `config` 两个域。
- 工具面：`SuperagentTools.CommandAsync` 统一转发；`CommandArgs` 丢弃空值参数，避免把 `null` 当显式入参。

## 3. 口径与约束

- `config.read` 只认两个文件名与常见别名（`cron`、`channels`），其余 target 返回 `CONFIG_UNKNOWN_TARGET`；文件不存在返回 `CONFIG_NOT_FOUND`。不读 `agents.json`，不读工作区文件。
- 脱敏在返回前完成，原文不出进程：`"appSecret":"***"`、`"signSecret":"***"`；`webhook` 变成 `https://<host>/***`。
- `automation.logs` 不改落盘格式：跳过记录来自进程内 `AutomationService.RecentSkips`（上限沿用 `SkipLogLimit`），日志只读。
- `@all` 作业只能 `turn`；`@super` 仍拒绝 `task` / `script` / `agent` 字段。相对路径脚本在 `@all` 上直接拒绝，避免按触发工作区解释出不同文件。
- 无 `task` / 无 `script` 且 `channels` 非空的 turn 作业仍直接推送该回合回答段（§3.1 分支未动）。

## 4. 验证

- `pwsh -File build.ps1 -Dev -Fast`：0 warning / 0 error。
- `dotnet test --filter FullyQualifiedName~Superagent`：195 passed（新增 5 例）；全量 `dotnet test`：654 passed。
  - `config.read`：两个白名单文件可读、`appSecret` / `signSecret` / webhook 脱敏、`agents.json` 与绝对路径被拒、缺文件返回 `CONFIG_NOT_FOUND`。
  - `automation.logs`：只保留目标作业的跳过记录、读最新日志尾部、`limit` 截断、无日志目录返回 null。
  - `automation.create`：`@all` + turn + 绝对路径 script + `channels=["feishu"]` 落盘并可经 `Detail`（`automation.get` 投影）读回 script / input / channels；相对路径脚本返回 `AUTOMATION_BAD_SCRIPT_PATH`。
  - 注册表与工具面：`automation.logs` / `config.read` 已登记，`automation_get` / `automation_logs` / `config_read` / `todo_get` 在工具清单里。

## 5. 残余

- `automation.logs` 的窗口宿主（枚举工作区、真实 cron.json）未起窗口单测；纯逻辑与注册表映射已覆盖。
- `config.read` 的脱敏对注释内文本同样生效（正则），若注释里出现同一键名也会被替换，属于可接受的保守口径。
