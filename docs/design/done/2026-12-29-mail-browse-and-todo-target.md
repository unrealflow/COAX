# 邮箱浏览与 Mail 规则 target=todo（2026-12-29）

> 状态：**已完成**。
> 前置：`done/2026-12-29-mail-service-packaging.md`（邮箱独立进程）、`done/2026-12-28-coax-mail-inbox.md`（规则与派发）。

## 1. 目标

1. 桌面「邮箱」页能直接查看邮件：选账户、看最近 N 封、点开正文，不再只有账户 / 规则 / 队列 / 日志。
2. Mail 规则新增 `target=todo`：命中邮件后写入目标工作区 TODO 队列，由 TODO 自动驾驶起独立会话执行；不抢占用户当前会话，也不强制立即启动。

## 2. 浏览（mail_list / mail_read）

- `MailPageViewModel` 新增浏览账户下拉、最近 30 封列表、正文详情；数据只走已有 MCP 工具 `mail_list` / `mail_read`。
- 账户下拉与 6 秒状态刷新解耦：id / 文案不变时不重建集合，选中项保持同一实例，避免每 6 秒重复连 IMAP。
- 打开页面只填账户下拉；点 `Refresh messages` 加载最近 30 封，切换账户清空旧内容但不自动连 IMAP（隐藏的 30 秒连接会拖住探针退出）。
- `Load older` 以最后一条 UID 的 `beforeUid` 翻页；正文 20 000 字符上限，HTML-only 邮件提示查看隔离快照；附件与快照路径随详情展示。
- `Views/MailPageView.axaml` 在 Accounts 与 Rules 之间加 Messages 区；整行可点，选中行加 `CoaxAccent` 描边。

## 3. target=todo

- `MailTarget` 增加 `Todo = "todo"`；`ValidateRule` 放行 `super / session / todo`，`session` 与 `todo` 都要求 `workspace`，非 `session` 不允许 `sessionId`。
- 服务进程与桌面共用 `MailModels` / `MailStore` 源码，校验在两端一致；服务契约与 MCP 工具面不变。
- `MailInboxHost` 新增 `targetKind=todo` 分支，经窗口注入的 `TodoDispatch` 写入：
  - 稳定 id `todo-<sha256(account|messageId|ruleId)[0..8]>`，ack 重试不会重复建条目。
  - 标题 `[Mail] <主题>`，空主题回落到规则名，最长 120；正文用规则展开后的提示词（含引用正文与隔离快照路径）。
  - 写入前建目标工作区状态与运行时，保证 TODO 自动驾驶存在；**不调用 `StartTodoAsync`**，由自动驾驶按 `todoAutopilot.idleMinutes` 与工作区互斥自行认领。
- 写入失败返回未处理，事件不 ack，消费循环 15 秒后重试；工作区不存在 / 状态不可用属于永久错误，确认事件并写桌面日志，避免堵住后续邮件。消费循环遇到未处理事件继续处理同批其余事件，不再整批停住。

## 4. 验证（2026-12-29 本轮）

- `pwsh -File build.ps1 -Dev -Fast`：0 warning / 0 error（Desktop / MockAgent / MailService 全部通过）。
- `dotnet test ... --filter "FullyQualifiedName~MailCoreTests"`：23/23 通过（新增 `Target_Todo_ParsesAndRequiresWorkspace`、`TodoPlanner_StableIdAndClippedTitle`）。
- `pwsh -File scripts/agent/probe.ps1 shot mainpanel -NoBuild -Full`：16/16 通过，`PROBE-WALL 39.8s`，`MP99 RESULT: PASS pass=15 fail=0`。
  - `MP12/mail` 报告：`rows=1/1 editor=True draftFields=4 browse[combo=True selected=probe todoTarget=True]`。
- 真实邮箱服务（临时 home、`--stdio` 直调，2026-12-29）：
  - `mail_test` → `connected; 670 messages in INBOX`。
  - `mail_list` → 最近 5 封包含 `[unrealflow/COAX] Run failed: aot-gate - main (25f7663)`。
  - `mail_read` → 正文 680 字符，含 `https://github.com/unrealflow/COAX/actions/runs/52465154597`，隔离快照已写。

## 5. 边界与未验证

- 未在运行中的真实桌面里对「真实账户 + 邮件列表 + 正文」做目视确认；本轮以服务直调 + MP12 界面探针 + 定向单测组合取证。
- 未自动创建真实 `coax-mail-rules.jsonc` 规则；规则由用户确认后再写入。
- TODO 自动驾驶默认 `idleMinutes=30`；工作区有忙会话时让位。需要更快响应时调小该值或手动启动 TODO。
- `target=session` 保持原语义（当前活动会话、会话忙时事件仍会 ack），本轮未改动。
