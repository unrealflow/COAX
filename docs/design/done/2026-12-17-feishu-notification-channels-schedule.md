# Primary 回合飞书推送与定时启停（2026-12-17）

> 状态：已完成（2026-12-18 归档）。已实现（2026-12-17：代码、编译、渠道投递链路；真实飞书 OpenAPI 送达与回环 webhook 投递已验证）；单测 / 探针、渠道面板真实宿主目视与三工作区 / 定时翻转端到端为验收缺口，见 BACKLOG §2.15 / §3。
> 本文替代 2026-12-17 早先的「全局飞书通知开关」方案，旧版设计不再保留。
> 需求原话（2026-12-17）：
> 1.「创建自动化任务，每天晚上 9 点打开所有会话的飞书通知，每天早上 10 点关闭飞书通知」
> 2.「COAX 中可以配置管理测试通知渠道」
> 同日追加决策：
> - 自动化任务工作区仅 Primary 可选「所有工作区」，即跨工作区的 Primary 会话作业。
> - 参考 `D:\SDK\COAX\.vscode\chatacp-cron.jsonc` 的 ChatACP 配置形状。
> - 改为直接启停任务 1 本身。
> 关联：`done/2026-12-16-automation-superagent-target.md`（Super / 全局目标）、
> `done/2026-12-11-chatacp-latest-parity-batch.md`（飞书卡片三路投递）。

## 0. 结论摘要

采用三条独立自动化任务：

| 任务 | 触发 | 作用 |
|---|---|---|
| 任务 1 `primary-turn` | Primary 成功回合后（跨所有工作区） | 取该回合回答段，按渠道推送飞书卡片（可选脚本落盘） |
| 任务 2 `primary-turn-on` | cron `0 21 * * *` | 直接启用任务 1 |
| 任务 3 `primary-turn-off` | cron `0 10 * * *` | 直接停用任务 1 |

- 不引入全局飞书通知开关，不引入 `notifyEnabled` 字段；任务 1 的 `enabled` 就是唯一开关。
- 「所有工作区」只对 Primary 触发开放；任务 2 / 3 是全局控制作业，不暴露工作区选择。
- 渠道改由 COAX 独立文件 `~/.chatacp/coax-channels.jsonc` 提供（JSONC，支持注释），由「通知渠道」并列面板管理；
  与 ChatACP 的配置、`agents.json` 都不共享。

## 1. ChatACP 参考配置（本轮读取）

`D:\SDK\COAX\.vscode\chatacp-cron.jsonc` 的当前形状：

```jsonc
{
  "version": 1,
  "channels": {
    "feishu": {
      "type": "feishu",
      "secretKey": "chatacp.cron.feishu",
      "signSecretKey": ""
    }
  },
  "jobs": [
    {
      "name": "primary-turn",
      "enabled": false,
      "trigger": "turn",
      "script": "scripts/automation/primary-output.ps1",
      "input": "primaryOutput",
      "channels": ["feishu"],
      "timeoutMs": 120000
    }
  ]
}
```

对应脚本 `scripts/automation/primary-output.ps1` 从 `CHATACP_PRIMARY_OUTPUT_FILE` / `CHATACP_PRIMARY_OUTPUT` 
读取 Primary 输出（两者都没有时按空输出落盘，2026-12-18 起不再读 stdin），落盘到 `.chatacp/validation/primary-output/`；ChatACP 在脚本成功后按 `channels` 推卡片。

COAX 采用同样的语义字段：`trigger=turn`、`input=primaryOutput`、`channels`、`enabled`，`script` 作为可选步骤。
一处必要差异：ChatACP 的脚本路径相对当前工作区；COAX 的任务 1 跨所有工作区触发，脚本的 cwd 随触发工作区变化，
相对路径无法保证在每个工作区都存在。因此：

- `script` 留空时，COAX 直接推送 Primary 输出（不再走「无脚本只提醒」分支）。
- 需要 ChatACP 的落盘步骤时，跨工作区作业的 `script` 必须是绝对路径（如 `D:\SDK\COAX\scripts\automation\primary-output.ps1`），
  创建或编辑时校验；相对路径、`~`、`%ENV%` 形式一律拒绝。脚本成功后仍按 `channels` 推卡片，正文为该回合的 Primary 输出。

## 2. 现状与缺口（本轮证据）

| # | 事实 | 证据 |
|---|---|---|
| 1 | `turn` 作业按工作区归属匹配，一个作业只在一个工作区触发 | `desktop/Coax.Desktop/Services/AutomationService.cs:174-177` |
| 2 | Primary 回合结束只把回答段交给该工作区的自动化服务 | `AutomationService.cs:560-575`；`ViewModels/MainWindowViewModel.Send.cs:1137-1142` |
| 3 | 没有 task / script 的 turn 作业只触发内部提醒，不推飞书卡片 | `AutomationService.cs:643-648` |
| 4 | 有脚本 / 任务的作业在成功后会把 Primary 输出作为卡片正文推送 | `AutomationService.cs:681-686` |
| 5 | 全局目标（Super / 全部工作区）目前只允许 cron，turn 被拒绝 | `Services/Superagent/SuperagentTools.cs:592-596` |
| 6 | cron 作业没有「启停另一个作业」的动作；`automation.enable` 只存在于命令面 | `Services/CoaxCommandRegistry.cs:482-489` |
| 7 | 自动化页的工作区下拉对所有触发方式都含「全部工作区」 | `ViewModels/AutomationPageViewModel.cs:346-348`、`:585-588` |
| 8 | ChatACP 的 turn 作业配置是 `trigger=turn` + `input=primaryOutput` + `channels` | `.vscode/chatacp-cron.jsonc:15-26` |
| 9 | 渠道只从 `agents.json automation.channels` 读取；COAX 内无渠道增删改与测试入口 | `Services/FeishuCard.cs:63-105`；`Views/AutomationToolsPanel.axaml` 全文无飞书绑定 |

## 3. 三条任务契约

### 3.1 任务 1：跨工作区 Primary 推送

固定 id：`primary-turn`。

| 字段 | 值 |
|---|---|
| `trigger` | `turn` |
| `workspace` | `@all`（所有工作区；仅 Primary 触发可选） |
| `input` | `primaryOutput` |
| `channels` | 例如 `["feishu"]`；空 = 不推送，`*` / `@all` = 全部启用渠道（2026-12-18 改制，见 `done/2026-12-18-channels-empty-means-no-push.md`） |
| `script` / `task` | 首版留空：直接推送；可选的落盘脚本必须是绝对路径 |
| `enabled` | 初始 `false`，由任务 2 打开 |

触发与内容：

- 任一驻留工作区的 Primary 会话成功完成真实用户回合时触发（`OnPrimaryTurnCompleted`），
  排除 worker 会话、Super 自身回合、auto-continue / 宿主注入回合。
- 没有 task / script、但 `channels` 非空的 turn 作业：直接把该回合回答段作为卡片正文推送。
  有脚本 / 任务时沿用现有链路：先执行，成功后推送。
- 正文取该回合的回答段（`TurnAnswerSegment.Of`），不是整段工具轨迹；卡片标题带工作区名与会话标题，
  便于多工作区同时到点时区分来源。
- 每个工作区的每个成功 Primary 回合各推一张；同一会话同一回合只推一次（会话 id + 回合代次去重）。
- 手动「立即运行」在没有当前回合时使用该工作区最近一次 Primary 输出；没有输出则只报跳过，不推空卡片。

匹配落点：

- `AutomationService.Owns` 对 `@all` 返回 false，但 `OnPrimaryTurnAsync` 在筛选作业时额外纳入
  `@all` 的 turn 作业；只在「该工作区自己的 Primary 回合」里执行一次，不会跨工作区重复。
- 任务 1 的脚本（若配置）以触发工作区为 cwd，但路径必须绝对；相对路径无法保证在每个工作区都存在。

### 3.2 任务 2：21:00 启用任务 1

固定 id：`primary-turn-on`。

| 字段 | 值 |
|---|---|
| `trigger` | `cron` |
| `cron` | `0 21 * * *`（本地时间） |
| `workspace` | `@control`（内部 sentinel；界面不显示工作区） |
| `action.kind` | `jobToggle` |
| `action.targetId` | `primary-turn` |
| `action.enabled` | `true` |

### 3.3 任务 3：10:00 停用任务 1

固定 id：`primary-turn-off`，其余同任务 2，`cron = 0 10 * * *`、`action.enabled = false`。

执行语义：

- 到点由调度器直接执行 `jobToggle`：调用 `AutomationService.SetJobEnabled(targetId, "@all", enabled)`，
  不跑脚本、不开 agent 回合、不推卡片。
- 目标不存在时写跳过日志（`automation.job-toggle.missing`），不改其它状态。
- 任务 2 / 3 自身始终启用；停用它们即取消对应时段的自动切换。

### 3.4 跨工作区脚本路径校验

适用范围：`workspace` 为 `@all`，且 `script` 非空的作业。

- 只接受绝对路径：以 `Path.IsPathFullyQualified(script)` 为唯一判据（Windows 盘符路径与 UNC 均通过）。
- 拒绝相对路径、仅盘符相对路径（`C:foo`）、`~` 开头、`%ENV%` / `$env:` 形式；不做变量展开。
- 创建、编辑、Super `create_automation` / `automation.create` / `automation.edit` 共用同一校验函数。
- UI 校验失败写 `DraftError`；工具面返回 `AUTOMATION_BAD_SCRIPT_PATH`，消息包含作业 id 与「跨工作区作业的 script 必须是绝对路径」。
- 已有作业不因升级被改写；下次编辑保存时若仍为相对路径则拒绝，运行侧按原值执行并记录一次警告日志。
- `task` 不走该规则：跨工作区作业首版不使用 `task`；需要落盘时用绝对路径脚本。

## 4. 数据模型与持久化

`CronJob` 新增一个可选动作字段（只用于任务 2 / 3）：

```csharp
public sealed record CronJobAction(string Kind, string TargetId, bool Enabled);
// Kind 首版只接受 "jobToggle"
```

`CronJob` 增加 `CronJobAction? Action`；JSON 键 `action`，只在非空时落盘：

```json
{
  "jobs": [
    {
      "id": "primary-turn",
      "name": "Primary 回合推飞书",
      "trigger": "turn",
      "workspace": "@all",
      "input": "primaryOutput",
      "channels": ["feishu"],
      "enabled": false
    },
    {
      "id": "primary-turn-on",
      "name": "21:00 打开 Primary 飞书通知",
      "trigger": "cron",
      "cron": "0 21 * * *",
      "workspace": "@control",
      "enabled": true,
      "action": { "kind": "jobToggle", "targetId": "primary-turn", "enabled": true }
    },
    {
      "id": "primary-turn-off",
      "name": "10:00 关闭 Primary 飞书通知",
      "trigger": "cron",
      "cron": "0 10 * * *",
      "workspace": "@control",
      "enabled": true,
      "action": { "kind": "jobToggle", "targetId": "primary-turn", "enabled": false }
    }
  ]
}
```

- 旧作业没有 `action` 时按原有语义运行，不迁移、不重写无关字段。
- `@all` 与 `@control` 都是 sentinel；Windows 绝对路径不可能等于这两个字符串，不会误伤真实工作区。
- 任务 1 的 `enabled` 只影响 `OnPrimaryTurnAsync` 的筛选；不改变任务 2 / 3 的 cron 计划。

## 5. 自动化页的工作区与动作规则

### 5.1 工作区下拉

| 触发方式 | 可选工作区 |
|---|---|
| Primary 回合后（`turn`） | 已登记工作区 + 「所有工作区」（`@all`） |
| 定时（`cron`，提示词 / 脚本 / 任务） | 已登记工作区 + 「Super Agent」（`@super`） |
| 定时（启停作业动作） | 不显示工作区；内部写 `@control` |

Sentinel 只由页面按当前触发方式追加；工作区列表工厂只返回真实工作区。
2026-12-17 修正：工厂曾同时插入 `@all` / `@super`，导致 cron 下拉混入「所有工作区」、turn 下拉混入「Super Agent」并重复一项。

目标语义：

- `@all` = 所有工作区的 Primary 会话，只对 Primary 触发开放；不再作为「全部工作区巡检」的 cron 目标。
- `@super` = 到点发一轮 Super 回合；需要跨工作区摘要时，由 Super 自己读会话 / 调工具，不再由窗口侧注入巡检快照。
- `@control` = 启停作业的内部目标，界面不显示。

「全部工作区巡检」这一目标与相关提示词注入随本轮删除；原巡检任务可以改成 `@super` 作业，让 Super 自行读取各工作区会话。

### 5.2 动作选择

「作业动作」下拉扩展为：

- `提示词 / 脚本`（默认，保持现状）
- `启停 Primary 作业`（新建时自动填 `trigger=cron`；提供目标作业下拉，只列 turn 作业；打开 / 关闭二选一）

任务 1 的创建入口放在「提示词 / 脚本」动作里：提供「Primary 回合推飞书」预设按钮，点击后设置
`trigger=turn`、工作区 `@all`、`input=primaryOutput`、任务与脚本留空，并展开渠道输入。

校验：

- `Primary 回合推飞书` 预设必须保留 `trigger=turn` 与 `@all`；`script` / `task` 同时为空时按直接推送处理。
- 跨工作区作业（`@all`）填写 `script` 时必须是绝对路径，见 §3.4；相对路径在保存时直接拒绝。
- `启停 Primary 作业` 必须选择目标；目标必须是 `trigger=turn` 的作业；自身不能作为目标。
- 与现有 Super / 全部工作区规则一致：不适用的字段在界面隐藏并在保存时兜底拒绝。

## 6. 通知渠道并列面板（保留）

位置与形态沿用 2026-12-17 已确定的并列面板方案：

- 新增 `MainPanel.Channels`，与 `Conversation / Todo / Automation` 同一时刻只显示一个；
  中栏 `Grid#MainPanelHost` 增加 `NotificationChannelsPageHost`（`AutomationId="mainPanel:channels"`）。
- 入口与自动化 / TODO 并列：展开侧栏的顶层入口行、折叠态 56px rail 各一枚「通知渠道」按钮；
  自动化页页头保留快捷入口。
- 页面外壳与 `AutomationPageView` / `TodoPageView` 同构：`Grid RowDefinitions="42,Auto,*"`，
  42px 窗口拖动区 + 右侧窗口三钮，页头 `Margin="28,22,28,0"`，列表区 `Margin="28,16,28,0"`。
- 样式只复用 `Themes/PagePanels.axaml` 的 `pageTitle / pageSub / meta / sectionHeader / itemTitle / itemDesc /
  listCard / itemIcon / tool / statusPill / statusChip / field / fieldLabel / pageDrawer / drawerFooter`。

页面内容：

- 列表：渠道名、投递方式（OpenAPI / lark-cli / webhook）、端点摘要（掩码）、启用状态、最近测试结果。
- 操作：新增、编辑、删除、启停、逐渠道测试。
- 编辑字段：`name`、`domain`（feishu / lark）、`webhook`、`signSecret`、`chatId`、`appId`、`appSecret`、`enabled`。
- 校验：`name` 唯一且非空；webhook 必须是 http(s)；OpenAPI 三项需同时填写；`domain` 只接受两个值。
- 测试：`FeishuCard.SendAsync(..., wantedChannels: [name])`，卡片标题「COAX 渠道测试」，
  成功显示 `via` 与耗时，失败显示脱敏错误。
- 持久化：写回 `~/.chatacp/coax-channels.jsonc`（JSONC）；保存前重读并按 `name` 合并，保留未知字段；
  停用渠道用 `enabled: false`，投递侧过滤。
- JSONC：读取时去掉 `//`、`/* */` 注释与尾逗号，字符串内的 `//` 与逗号不受影响；
  面板保存会重写文件，行内注释不保留，文件头两行说明固定写入。
- 文件形状：`{ "version": 1, "channels": [ { name, webhook?, signSecret?, chatId?, appId?, appSecret?, domain?, enabled? } ] }`；
  文件缺失或损坏按空表处理，不拖垮主界面。
- Secret 只做掩码与日志脱敏；当前仍是明文存储，风险记入 BACKLOG。

页面不承载「所有会话通知」总开关；通知是否发送由任务 1 的 `enabled` 决定，状态在自动化页列表可见。

## 7. Super agent

- `create_automation` / `automation.create`：
  - 任务 1：允许 `workspace="@all"` 与 `scheduleKind=turn`，传 `channels`；`script` / `task` 可省略。
  - 跨工作区作业传 `script` 时必须是绝对路径，否则返回 `AUTOMATION_BAD_SCRIPT_PATH`。
  - `@all` 只接受 `scheduleKind=turn`；cron 目标只接受 `@super` 或具体工作区。
  - 任务 2 / 3：增加 `action=jobToggle`、`targetJobId`、`targetEnabled`；工作区内部 `@control`。
- 保留 `notification.channels.list/upsert/delete/test` 供渠道管理；不提供全局通知开关命令。
- Super 可以直接用 `automation.enable` 启停任务 1；任务 2 / 3 使用同一底层 `SetJobEnabled`。

## 8. 与旧版设计的差异（旧版删除）

以下内容不再进入实现：

- `agents.json` 的 `notifications.feishu` 全局策略、`enabled` 总开关。
- 回合结束的统一飞书推送钩子（`TryNotifyFeishuTurn` / 全局去重与节流）。
- `CronNotifyAction` 的 `feishu` 目标与 `notification.feishu.get/set` 命令。
- 会话级三态通知覆盖、通知总开关页面按钮。
- 用 `notifyEnabled` 区分「作业启用」与「通知启用」；任务 1 的 `enabled` 直接控制发送。

## 9. 验收

### 9.1 单元测试

本轮按用户要求不新增测试；下列用例是后续补测清单，当前均未落地。

- `CronJobActionTests`：旧作业反序列化无动作；`jobToggle` 往返；非法 kind 拒绝。
- `PrimaryAllWorkspaceTests`：`@all` 的 turn 作业在每个工作区的 Primary 回合各触发一次；worker / Super 回合不触发；
  停用后不触发；无脚本 + channels 时直接推卡片；去重键生效。
- `CrossWorkspaceScriptPathTests`：`@all` 的绝对路径通过；相对路径、`C:foo`、`~`、`%ENV%` 拒绝；
  UI 保存与 Super 工具返回同一错误码。
- `JobToggleActionTests`：到点启用 / 停用目标；目标缺失只记跳过；目标自身 / 非 turn 目标拒绝。
- `FeishuChannelStoreTests`：渠道 CRUD、名称唯一、未知字段保留、停用过滤、脱敏。
- `SuperagentCommandSurfaceTests`：`create_automation(workspace=@all, scheduleKind=turn)` 与
  `action=jobToggle` 的登记与参数校验。

### 9.2 探针

- `probe.ps1 shot automation -Full`：新建三类作业；列表显示动作与目标；立即运行任务 2 / 3 后任务 1 的启用状态翻转。
- `probe.ps1 shot channels -Full`：并列面板从侧栏 / rail 打开；渠道新增 / 编辑 / 删除 / 测试可达；
  测试用本地 mock 端点，断言成功与失败两种提示；页面打开时右栏释放列宽。
- `probe.ps1 shot mainpanel -Full`：Channels 与 TODO / 自动化互斥，回 Conversation 后右栏列宽恢复。

### 9.3 真实环境（本轮实测）

- 渠道文件换成 COAX 独立配置：`~/.chatacp/coax-channels.jsonc`（JSONC，带注释）。
  当前配置一条 `feishu` 渠道：`chatId` + `appId` + `appSecret`（取自 `D:\SDK\Zenith\.env`），`domain=feishu`。
- 实测：`FeishuChannelStore.List()` 读到 1 条 `OpenAPI` 渠道（`chat oc_***70 · app cli***eb`），
  `FeishuCard.SendAsync` 返回 `ok=true / via=openapi / 977 ms`，真实飞书群收到「COAX 渠道测试」卡片。
- 回环端点另一轮验证 webhook 分支：夹具渠道 `ok=true / via=webhook`，端点收到 483 字节、
  含 `msg_type=interactive` 的卡片 JSON。
- 未验证：三个工作区各一张卡片的端到端形态、21:00 / 10:00 到点翻转任务 1。

## 10. 实施拆分

| 阶段 | 内容 | 依赖 |
|---|---|---|
| P0 | `@all` turn 匹配 + 无脚本 turn 作业直接推送 + 卡片正文 / 去重 | 无 |
| P0 | 跨工作区脚本绝对路径校验（UI / 工具 / 命令面共用） | 无 |
| P0 | `jobToggle` 动作 + 调度分支 + 自动化页动作与工作区规则 | P0 动作模型 |
| P1 | 通知渠道并列面板（CRUD + 测试 + 停用过滤） | 无（可并行） |
| P1 | Super `create_automation` 扩展 + 渠道命令 | P0 / P1 |
| P2 | `script` 二次加工入口、启动时按当前时间对齐任务 1 状态 | P0 |

## 11. 边界与风险

- 任务 2 / 3 只在 Coax 运行且取得调度租约时执行。21:00 未运行则任务 1 保持上一次状态，直到下一次 21:00；
  需要可选「启动时对齐」时按 P2 处理。
- 多工作区同时结束会推多张卡片；首版接受，必要时再加工作区级节流。
- `@all` 只用于 Primary turn；cron 的 Super 目标统一用 `@super`。原「全部工作区巡检」提示词注入删除，
  需要巡检时由 Super 自行读取会话。
- 跨工作区脚本的 cwd 随触发工作区变化；因此只允许绝对路径，创建 / 编辑时校验，避免「在 A 工作区能跑、在 B 工作区找不到脚本」。
- 渠道密钥当前明文存放在 `~/.chatacp/coax-channels.jsonc`；面板只做掩码与日志脱敏，不改变存储形态。
- 旧数据：原 `@all` + cron 巡检作业（`每日2330工作区会话巡检-20261217114339403`）已于 2026-12-17 迁移为
  `@super`，提示词改为自行调用 `list_workspaces` / `list_recent_sessions`；`cron=30 23 * * *`、`enabled=true`
  保持不变，`channels=null` 所以不推飞书卡片。

## 12. 实施记录（2026-12-17）

| 文件 | 变更 |
|---|---|
| `Services/AutomationService.cs` | `@all` / `@super` / `@control` 分离；`CronJobAction(jobToggle)`；`@all` turn 匹配；无脚本直推；绝对路径校验 |
| `ViewModels/MainWindowViewModel.AutomationSuper.cs` | 删除 `PrepareSuperPrompt` / `BuildAllWorkspacesPatrol`；Super 卡片只含模型回答 |
| `ViewModels/AutomationPageViewModel.cs`、`ViewModels/MainWindowViewModel.Overlays.cs` | 工作区规则（sentinel 只按触发方式追加；工厂只返回真实工作区，修正重复的「全部工作区」）、启停作业动作、目标作业下拉、预设按钮、`DraftError` |
| `Views/AutomationPageView.axaml` | 动作 / 目标作业 / 工作区下拉；删除通知勾选 |
| `ViewModels/Notifications/NotificationChannelsPageViewModel.cs`、`Views/NotificationChannelsPageView.axaml` | 并列面板：列表 / 新建 / 编辑 / 启停 / 删除 / 测试 |
| `ViewModels/MainWindowViewModel.Notifications.cs` | `notification.channels.*` 命令面；去掉全局开关 |
| `Services/Notifications/FeishuChannelStore.cs` | `coax-channels.jsonc`（JSONC 读取 + 原子写）CRUD / 校验 / 脱敏 |
| `Services/FeishuCard.cs` | 渠道来源改为 `coax-channels.jsonc`；去掉 `agents.json` 单 webhook 回退 |
| `Services/Superagent/SuperagentTools.cs`、`Services/CoaxCommandRegistry.cs`、`ViewModels/MainWindowViewModel.SuperagentCommands.cs` | `action` / `targetJobId` / `targetEnabled`；`@all` 仅 turn；`AUTOMATION_BAD_SCRIPT_PATH` |
| `Views/MainWindow.axaml`、`Themes/CoaxIcons.axaml`、`ViewModels/MainPanel.cs` | 顶层页路由、rail / 侧栏入口、铃铛图标 |

验证：`build.ps1 -Dev -Fast` 与测试工程编译均 0 error（时间见本轮回复）；真实 OpenAPI 送达与回环 webhook 投递见 §9.3。
修复（2026-12-17）：自动化页删除作业只从内存移除，`PersistLocked` 重新读盘合并又把作业加回来，表现为「点删除没反应」。
新增 `DeletedKeys` 墓碑：`DeleteJob` / `RemoveJob` 删除时登记，写盘合并跳过对应的 `workspace|id`，写成功后清除；
`UpsertJob` / `AddJob` 重建同名作业时清除墓碑。临时夹具验证：删除前 `D:\SDK\COAX|j1,@super|j2`，
删除 j1 后 `@super|j2`，删除 j2 后空表。
本轮按用户要求不补测试，渠道面板的真实宿主目视未做。
