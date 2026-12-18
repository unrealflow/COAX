# 自动化渠道语义改为「空 = 不推送」（2026-12-18）

> 状态：已落地（2026-12-18）。需求原话：「空=全部默认渠道，那不就是必定推送？如果不想要推送呢？」；
> 选定方案 C（对齐 ChatACP）。随后确认：代码不写迁移，现有 `cron.json` 直接改成显式渠道名。

## 1. 契约

ChatACP 的模板写明 `channels: [] // 不推送`，COAX 原先把空渠道解释为「全部启用渠道」，导致脚本 / 任务作业
只要存在一条启用渠道就必定推送，无法按作业关闭。新语义：

| `channels` 取值 | 行为 |
|---|---|
| 空数组 / 键缺失 / `null` | 不推送。脚本 / 任务作业照常执行并写日志；回合作业只进应用内提醒 |
| `["*"]` 或 `["@all"]` | 全部 `enabled=true` 的渠道 |
| 具名渠道数组 | 按名字匹配，保留通知渠道面板「测试停用渠道」的能力 |

- 空渠道的回合作业（无 task / script）不再因为目标为 `@all` 而隐式推送；推送只由 `channels` 决定。
- 自动化面板的「飞书推送」按钮与通知渠道页的「测试」属于显式操作，走 `["*"]` / 具名渠道，不受本语义影响。

## 2. 现有数据

代码不含迁移逻辑。核对本机 `~/.chatacp/coax-channels.jsonc`：只有一条启用渠道 `feishu`。
核对 `~/.chatacp/cron.json`（rev 94）：

| 作业 | `channels` |
|---|---|
| `coaxaot验证闸门prima-20261218120513429`（turn + script，当前停用） | `["feishu"]` |
| `primary回合推飞书-20261217205939873`（`@all` turn + script） | `["feishu"]` |
| `@control` 启停作业、`shot-qa-*`、`shot新建任务-*`（无 task / script，不产生通知） | `null` |

需要通知的两条作业都已显式写 `["feishu"]`，本轮核对无需再改；修改期间的临时备份与误改行已还原。

## 3. 代码落点

| 文件 | 变更 |
|---|---|
| `Services/FeishuCard.cs` | `AllChannels="*"` / `AllChannelsAlias="@all"` / `IsAllChannels`；`ResolveChannels` 空渠道返回空集，哨兵返回启用渠道 |
| `Services/AutomationService.cs` | `CronJob.WantsPush`；`DispatchCardAsync` 空渠道跳过并记日志；无脚本回合作业只看渠道；`PushFeishuAsync` 显式传 `["*"]` |
| `ViewModels/AutomationPanelViewModel.cs` | `FeishuText` 改用 `ResolveChannels(["*"])`，空渠道不再误报「未配置」 |
| `Views/AutomationPageView.axaml`、`Views/NotificationChannelsPageView.axaml` | 渠道占位与说明改为「空 = 不推送；`*` / `@all` = 全部启用渠道」 |
| `Services/CoaxCommandRegistry.cs`、`Services/Superagent/SuperagentTools.cs` | `automation.create/edit`、`create_automation` 的参数描述同步 |

## 4. 验证

- `build.ps1 -Dev -Fast`：0 warning / 0 error。
- 按用户要求本轮不跑测试、不新增或修改测试代码。
- 待补用例：`ResolveChannels` 空 / 哨兵 / 具名三态；空渠道脚本作业不投递。
- 未验证：真实飞书投递、自动化页对改后 `cron.json` 的展示。

## 5. 已知边界

- `*` 与 `@all` 成为渠道保留名，不能再用作渠道名。
- 显式点名渠道仍跳过 `enabled` 过滤（面板测试需要）；停用渠道只影响 `["*"]`。
- 新增脚本 / 任务作业默认不推送，需要在渠道框填 `feishu`（或 `*`）。
