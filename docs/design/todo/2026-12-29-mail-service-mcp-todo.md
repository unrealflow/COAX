# 邮箱独立进程 + MCP 服务（TODO / 设计草案，2026-12-29）

> 状态：**待实现**（本文件只定范围、契约与拆分，不落代码）。
> 来源：用户 2026-12-29 原话——
> 「邮箱本身做成一个独立进程，减少与 desktop 之间的耦合，按照最新的 MCP 协议规则给 COAX 和 Super Agent 提供服务，保留让第三方 agent 接入的能力。」
> 「注意需要保留现在的 COAX 内的邮箱面板的功能。」
> 现状基线：`done/2026-12-28-coax-mail-inbox.md`（进程内实现）、`BACKLOG.md` §2.26。

## 0. 目标与非目标

**目标**

1. 把 IMAP 收信、规则求值、账户 / 规则 / 状态 / 队列 / 日志 / 正文快照收进独立进程 `Coax.MailService`。
2. 该进程按 MCP 规范对外提供工具 / 资源 / 通知；协议基线取当前最新修订（搜索到的公开快照为 `2025-11-25`，仓库现有 `McpBridge` 实现为 `2025-06-18`，见 §3）。
3. COAX 桌面以 MCP 客户端接入，Super Agent 通过桌面的工具桥获得邮件能力（Super 子进程只做模型调用，工具在桌面执行，见 `Services/Superagent/SuperagentWire.cs:15-19`）。
4. 第三方 agent 通过 stdio 或本地 HTTP + token 接入，按 scope 限制读写。
5. 桌面「邮箱」面板的全部现有功能保留：账户增删改 / 测试连接 / 发测试信、规则增删改 / 启停、队列批准 / 丢弃、日志、状态，以及 `MP12/mail` 探针。
6. 凭据不落明文：`password` / `token` 首版即用 DPAPI（`CurrentUser`）加密存储，配置文件、面板、工具与日志里只出现掩码。

**非目标（本批）**

- 邮件发送的模板 / 回复线程、附件字节下载（继续留在 `BACKLOG.md` §2.26）。
- IMAP IDLE / 推送（先保留 60 s 轮询）。
- 把会话、TODO、自动化整体拆进程（本轮只拆邮箱）。
- 公网暴露；默认只监听 loopback。

## 1. 现状与耦合点（本轮证据）

| 位置 | 现状 |
|---|---|
| `Services/Mail/MailInboxHost.cs:23` | 进程内静态单例 `MailInboxService`；`App.axaml.cs:143` 在窗口首次显示后 `Start()` 轮询 |
| `Services/Mail/MailInboxHost.cs:63-125` | 命中邮件后在桌面进程内派发：`AutomationService.SuperTurn` / `RunAgentPrompt` |
| `ViewModels/MailPageViewModel.cs:336/416/533` | 面板直接 `MailStore.LoadAccounts/LoadRules/SaveAccounts/SaveRules` 读写 `~/.chatacp/coax-mail*.jsonc` |
| `ViewModels/MailPageViewModel.cs:467/489/584` | 面板直调 `MailInboxHost.TestAccountAsync/SendTestAsync` 与 `MailInboxService.ApproveAsync` |
| `Services/CoaxCommandRegistry.cs:525` | 命令面 60 条里只有 `config.read` 涉及邮箱，且只读、脱敏；无 `mail.*` |
| `Services/Superagent/SuperagentTools.cs:152-206` | Super 工具面没有邮件工具 |
| `Services/McpBridge.cs:25` | 现有 MCP 服务端：HTTP + Bearer、仅 tools、`initialize` 直接回显请求版本（`McpBridge.cs:499-503`），清单写 `~/.chatacp/mcp.coax.json` |
| `desktop/Coax.SuperAgent/Coax.SuperAgent.csproj` | 独立进程范式：独立 csproj + 源码链接共享、stdio NDJSON、`SuperagentHostProcess` 懒启动 / 免重启重载 |
| `build.ps1` / `run.ps1` / `publish*.ps1` / `probe.ps1` | 已有独立进程产物校验与影子构建流程，可照抄给新服务 |

核心耦合：桌面同时拥有「配置写入口」「轮询」「派发」「UI」四件事，Super 与第三方都被挡在外面。

## 2. 目标架构

```text
┌──────────────────────────┐   MCP (stdio, 首选)     ┌─────────────────────────────┐
│ COAX Desktop             │◄───────────────────────►│ Coax.MailService            │
│  - 邮箱面板（保留）       │   MCP (Streamable HTTP)  │  - 账户 / 规则 / 状态        │
│  - 派发 Super/工作区回合  │────────────────────────►│  - MailKit 收信 / 发信       │
│  - Super 工具桥（mail_*） │                          │  - 规则求值 / 限流 / 队列     │
└──────────▲───────────────┘                          │  - 日志 / 正文快照           │
           │ 事件（long-poll / resources）              └──────────▲──────────────────┘
           │                                                        │ MCP (stdio / HTTP+token)
┌──────────┴───────────────┐                                        │
│ Coax.SuperAgent（子进程） │                       ┌────────────────┴─────────────┐
│  只做模型调用，工具在桌面  │                       │ 第三方 agent（Claude / 自研） │
└──────────────────────────┘                       └──────────────────────────────┘
```

**职责划分**

| 能力 | 归属 |
|---|---|
| IMAP / SMTP 连接、收信游标、去重、限流、规则求值 | MailService |
| 账户 / 规则 / 状态 / 队列 / 日志 / 快照文件的唯一写者 | MailService（桌面不再直接写这些文件） |
| 邮箱面板 UI、批准交互 | Desktop（数据全部经 MCP 工具） |
| 命中后启动 Super 回合 / 工作区回合 | Desktop（沿用 `AutomationService.SuperTurn` / `RunAgentPrompt`） |
| Super 的 `mail_*` 工具 | Desktop 桥接（MCP 客户端 → `AIFunction`） |
| 第三方接入、token / scope | MailService |

**派发链路（保持现有语义）**

1. Service 轮询 → 命中规则 → 写 `mail-dispatch-events.json`（新，含 eventId / 账户 / UID / 规则 / 目标 / 是否需批准）与正文快照。
2. `policy=queue` 的邮件进 `coax-mail-queue.json`，等面板批准；`auto` 的直接产生 dispatch 事件。
3. Desktop 用 `mail_events_next { cursor, waitMs }` 长轮询消费事件 → 调现有派发（Super / 工作区）→ 回报 `mail_event_ack { eventId, outcome }`。
4. 至少一次投递；cursor 与 ack 落到 service 侧状态文件。第三方如果也消费事件，用各自 cursor（scope=consume），默认不开启。

## 3. MCP 契约

### 3.1 协议基线

- 规范最新公开修订为 `2025-11-25`（搜索结论；实现前须逐条对照 `modelcontextprotocol/specification` 的 changelog，本文件不把未核实的 delta 当事实）。
- 服务声明支持版本列表 `["2025-11-25", "2025-06-18"]`，`initialize` 按客户端请求返回**交集内最高的版本**；不认识的版本返回服务最高版本并让客户端决定。现有 `McpBridge` 的回显实现不照抄（它会把任意版本原样回显）。
- 能力集：`tools`（含 `listChanged`）、`resources`（含 `subscribe`、`listChanged`）、`logging`；`prompts` 留 P2。
- 传输：
  - **stdio**：桌面启动 `Coax.MailService --stdio`，NDJSON / JSON-RPC 单行；父进程退出即收（`--parent <pid>` 守望）。
  - **Streamable HTTP**：单端点 `http://127.0.0.1:<port>/mcp`，`POST` JSON-RPC，响应可 `application/json` 或 `text/event-stream`；`Mcp-Session-Id` 会话头；`DELETE` 结束会话；不支持已废弃的 HTTP+SSE 双端点。
- 工具结果带 `structuredContent` + `outputSchema`；文字内容只放摘要，结构化数据给模型消费。工具带 `annotations`（`readOnlyHint` / `destructiveHint` / `idempotentHint` / `openWorldHint`）。
- 取消（`notifications/cancelled`）、进度、日志通知（`notifications/message`）都按规范实现；**服务不主动发起回合**，事件只走资源 / 长轮询。

### 3.2 工具面（草案）

命名统一 `mail_*`；`scope` 用于第三方 token 授权。

| 工具 | 参数 | scope | 审批 | 说明 |
|---|---|---|---|---|
| `mail_status` | `account?` | read | 否 | 运行态：最近一拍、错误、各账户计数 |
| `mail_accounts_list` | — | read | 否 | 账户列表，`password` / `token` 恒为掩码 |
| `mail_account_upsert` | `json`（id/name/address/imap/auth/username/password/token/folder/enabled/smtp…） | write | 否 | 复用 `MailStore.ValidateAccount` + 原子写；`password` / `token` 省略表示保持原值，响应回掩码行 |
| `mail_account_delete` | `id` | write | 是 | 二次确认，删除只影响账户配置 |
| `mail_test` | `id` | read | 否 | 建连 + 认证 + `EXAMINE`（沿用 `MailKitTransport.TestAccountAsync`） |
| `mail_send` | `id`, `to`, `subject`, `text` | send | 是 | SMTP；`smtpHost` 未配置时明确失败 |
| `mail_list` | `account`, `folder?`, `limit≤50`, `beforeUid?` | read | 否 | 文件夹最近 N 封的头部（uid/date/from/subject/messageId/flags/是否有附件）；新增只读查询接口，不动轮询游标 |
| `mail_read` | `account`, `uid`, `folder?`, `maxChars≤20000` | read | 否 | 单封正文（text 优先，html 可选转文本）+ 附件元数据；写一份隔离快照并返回路径（复用 `MailQuarantine`） |
| `mail_rules_list` | — | read | 否 | 规则全字段 |
| `mail_rule_validate` | `json` | read | 否 | 不落盘校验（正则、目标、上限） |
| `mail_rule_upsert` | `json` | write | 否 | 复用 `MailRule.Parse` + 校验 + `SaveRules` |
| `mail_rule_delete` | `id` | write | 是 | 删除规则 |
| `mail_queue_list` | `limit≤50` | read | 否 | 待批准队列 |
| `mail_queue_approve` | `queueId` | write | 是 | 生成 dispatch 事件（不在服务内启动回合） |
| `mail_queue_reject` | `queueId` | write | 否 | 移除队列项并记日志 |
| `mail_poll` | — | write | 否 | 立即收一拍（面板「刷新」与调试用） |
| `mail_events_next` | `cursor?`, `waitMs≤30000` | consume | 否 | 长轮询派发事件；桌面与第三方各持 cursor |
| `mail_event_ack` | `eventId`, `outcome` | consume | 否 | 回报消费结果，写日志 |
| `mail_log` | `limit≤200` | read | 否 | 收信日志尾部 |
| `mail_reset_cursor` | `account` | admin | 是 | 重建基线（危险，明确提示会重放 / 漏派） |

工具错误统一 `isError: true` + `structuredContent.error`（`MAIL_UNKNOWN_ACCOUNT` / `MAIL_VALIDATION` / `MAIL_IMAP` 等），不在文本里回显凭据。

### 3.3 资源与通知

| URI | 内容 |
|---|---|
| `mail://accounts` | 账户与状态（掩码、只读） |
| `mail://rules` | 规则 JSONC（无凭据） |
| `mail://state` | 游标 / 去重 / 限流（只读） |
| `mail://queue` | 待批准队列 |
| `mail://log` | 日志尾部 |
| `mail://inbox/{account}/{uid}` | 隔离快照原文（上限 1 MiB） |

- 资源模板 `mail://inbox/{account}/{uid}`；`resources/subscribe` 后，队列 / 状态变化发 `notifications/resources/updated`。
- 日志走 `notifications/message`（`logger: "mail"`），默认只发 `warning` / `error`，避免刷屏。

### 3.4 鉴权与第三方接入

- **stdio**：进程由调用方启动，天然绑定；不做额外鉴权，靠 OS 账户隔离。
- **HTTP**：`Authorization: Bearer <token>`；token 清单 `~/.chatacp/mail-mcp-clients.json`：
  ```jsonc
  { "version": 1, "clients": [
    { "id": "coax-desktop", "label": "COAX", "token": "…", "scopes": ["read","write","send","consume","admin"], "createdAt": "…" }
  ] }
  ```
- 桌面首次启动生成自己的 token；第三方 token 在邮箱面板「接入」区创建 / 吊销（面板仍是唯一管理 UI）。
- 默认 scope 建议：第三方新 token 只有 `read`；`send` 与 `admin` 必须显式勾选。
- 只监听 `127.0.0.1`；校验 `Origin`（无 Origin 的非浏览器客户端放行）；token 比较用定时安全比较（对齐 `TokenGuard`）。
- 服务清单 `~/.chatacp/mail-mcp.json`：`{ version, pid, transport, url, endpoints, startedAt }`（**不含 token**；token 只在 clients 文件与桌面内存）。
- 审计：`~/.chatacp/mail-mcp-audit.jsonl`，一行一次调用（clientId / tool / 参数摘要 / 结果 / 耗时），凭据字段恒 `<redacted>`。

## 4. 保留桌面邮箱面板

- 面板仍是唯一 UI：账户列表 / 编辑、测试连接、发测试信、规则列表 / 编辑 / 启停、队列批准 / 丢弃、日志、状态。
- 数据通道改为 `MailServiceClient`（桌面侧 MCP 客户端）：
  - `MailPageViewModel` 不再直接 `MailStore.*` 写文件；保存走 `mail_account_upsert` / `mail_rule_upsert`。
  - 刷新订阅 `resources/updated` + 500 ms 合并，失败时保留上次快照并展示可读错误（服务未启动 / 重启中）。
  - 「测试连接」「发测试信」走 `mail_test` / `mail_send`（面板场景属用户主动操作，桌面侧直接批准）。
- 凭据编辑：已有账户不回填 `password` / `token`，编辑框留空并标注「已保存（留空保持不变）」；面板保存时留空即不传这两个字段，新建账户或主动更换时必须填写。
- 服务不可用时的降级：面板显示「Mail service unavailable」+ 重试按钮；**不回退到进程内实现**（避免双写）。`COAX_MAIL_DISABLE=1` 仍可整体关闭邮箱功能（探针 / 离线）。
- 探针：`MP12/mail` 断言字段不变（panel / rows / editor / draftFields），新增 `MP13/mail-service` 覆盖「服务启动 + 工具往返 + 面板刷新」。

## 5. Super Agent 接入

- 桌面已持有 Super 的工具执行权（`SuperagentWire`：工具在桌面执行），因此**不需要给 `Coax.SuperAgent` 加 MCP 客户端**。
- 新增 `Services/Mail/MailServiceTools.cs`：把 MCP 工具注册成 `AIFunction`，命名与 §3.2 一致（`mail_list`、`mail_read`、`mail_rules_list`、`mail_rule_upsert`、`mail_queue_list`、`mail_queue_approve`、`mail_send`…）。
- 审批映射：`annotations.destructiveHint || RequiresApproval` → 走现有 `PERMISSION_REQUIRED` 卡（`coax_do` 同款）；`mail_send` 与删除类默认需批准；`mail_rule_upsert` / 账户写入不需要，便于 Super 自主配置规则。
- 同时把这些能力登记进 `CoaxCommandRegistry`（`mail.*` 命令），供 `coax_do` 与 `coax_capabilities` 发现；工具实现与命令实现共用同一 `MailServiceClient`，不复制业务逻辑。
- `config_read` 保持现状（脱敏只读），作为服务不可用时的旁证；不再作为 Super 的邮件主通道。

## 6. 进程、构建与发布

- 新项目 `desktop/Coax.MailService/Coax.MailService.csproj`（net10.0，AOT 目标）：
  - 引用 MailKit / MimeKit / `System.Security.Cryptography.ProtectedData`（DPAPI）；按 `Coax.SuperAgent` 方式源码链接共享：`MailStore` / `MailModels` / `MailPrompt` / `MailKitTransport` / `AtomicFile` / `MailJsonc`（必要时抽到 `desktop/Coax.MailKit.Shared` 目录，避免跨项目反向链接散乱）。
  - `--stdio`、`--http <port>`、`--parent <pid>`、`--selftest` 四个入口；AOT 下 JSON 手写编解码（对齐 `SuperagentWire` / `McpBridge` 的口径）。
- 桌面侧 `Services/Mail/MailServiceClient.cs`（形态对齐 `SuperagentHostProcess`）：定位 exe → 懒启动 → stdio 握手（`initialize` + 版本比对，不一致明确报错，不静默降级）→ 请求 / 响应 + 通知回调 → `ReloadAsync`（拉起新进程成功后才替换旧进程）。
- 单实例：按 `CHATACP_HOME` 取互斥名；第二实例直接退出 0（桌面已持有时不再抢端口）。
- 生命周期：父进程退出即收；服务崩溃 → 面板显示错误 + 自动重启一次；`run.ps1` 的项目产物校验加入 `Coax.MailService.exe`（对齐 SuperAgent 的 `MISSING-SUPERAGENT` 检查）。
- 构建 / 发布：`publish.ps1`、`publish-aot.ps1`、`build-aot.ps1`、`build-aot-stage.ps1`、`run-aot.ps1`、`scripts/build/package-integrity.ps1`、`probe.ps1`（影子目录）各加一份产物项；体积预算随包更新。
- AOT：MailKit / MimeKit 未声明裁剪注解（`BACKLOG.md` §2.26），先跑通 CoreCLR，再按 `TrimmerRootAssembly` 收口；`--selftest` 覆盖 MCP 握手 + 三个只读工具 + 一次假传输收信。

## 7. 数据与安全

- 文件位置保持 `~/.chatacp`（零迁移）：`coax-mail.jsonc`、`coax-mail-rules.jsonc`、`coax-mail-state.json`、`coax-mail-queue.json`、`coax-mail-log.jsonl`、`coax-mail-inbox\`；新增 `coax-mail-secrets.json`（DPAPI 密文）、`mail-dispatch-events.json`、`mail-mcp-clients.json`、`mail-mcp-audit.jsonl`。
- 唯一写者原则：服务启动后，桌面 / 第三方都不再直接写这些文件；需要写就走工具。面板编辑草稿留在内存，保存时整体提交。
- 凭据：所有读路径恒掩码（工具、资源、日志、审计、错误文本）。**首版即加密**（2026-12-29 确认）：
  - `coax-mail.jsonc` 只保留 `id` / `name` / `address` / `imapHost` / `imapPort` / `imapSecurity` / `auth` / `username` / `folder` / `enabled` / SMTP 非密字段。
  - `password` / `token` 存 `coax-mail-secrets.json`：`ProtectedData.Protect(..., DataProtectionScope.CurrentUser, "coax-mail-v1")` 的 base64，按账户 id 索引；服务启动时解密到内存，退出不落盘。
  - 迁移（首次启动）：加密写 secrets → 读回校验 → 原子重写 `coax-mail.jsonc` 去掉凭据；任何一步失败都不改原文件，下次启动重试。不保留明文备份。
  - 面板 / 工具 / 资源的账户响应只有 `hasPassword` / `hasToken` 布尔与掩码；`mail_account_upsert` 省略这两个字段表示保持原值。
  - 依赖：`System.Security.Cryptography.ProtectedData`（Windows DPAPI，`CurrentUser`）；服务与桌面必须同一 Windows 用户运行，换用户无法解密，文档与错误文案要写明。
  - 加密后的文件是二进制 base64，`read_file` 不再能读出凭据；`config_read` 的脱敏规则保留作第二道防线。
- 第三方沙箱：默认 `read`；`send` 单独审批；`admin` 不接受第三方；审计可回溯。

## 8. 兼容与迁移

1. **阶段一（P0）**：服务实现 + 桌面客户端 + 面板全量切换；首启把现有明文 `password` / `token` 迁移进 DPAPI secrets 文件并改写 JSONC。**桌面端不保留进程内回退**（2026-12-29 确认）：`MailInboxHost` 只做派发事件消费（`mail_events_next` → 自动化链路 → `mail_event_ack`），`Coax.MailService` 进程找不到或启动失败时邮箱整页显示不可用，不启动第二份收信实现。
2. 现有 `MailCoreTests`（规则 / 存储 / 提示词）继续有效；新增 `MailServiceProtocolTests`（握手 / 工具清单 / 校验 / 掩码 / scope / 审计）、`MailSecretsTests`（加密 / 迁移 / 失败回滚）与 `MailServiceClientTests`（懒启动 / 重载 / 崩溃恢复）。
3. 面板探针 `MP12/mail` 必须保持通过；新增服务探针。

## 9. 任务拆分与验收

**进度（2026-12-29）**：P0-1 / P0-1b / P0-2 / P0-3 / P0-4 已落地。证据：服务 `--selftest` 10/10 PASS；stdio 并发校验（长轮询 20 s 期间普通调用 0.01 s 返回）；`probe.ps1 shot mainpanel` 16/16 通过（`MP12/mail` rows=1/1、`page='Mail service running'`）；`build.ps1 -Dev -Fast` 0/0 且同时产出 `Coax.MailService.exe`。P1/P2 未开始。

| 编号 | 任务 | 验收 |
|---|---|---|
| P0-1 | 服务骨架：`--stdio` + MCP 握手 + `tools/list` + `mail_status` / `mail_accounts_list` / `mail_rules_list`；单实例 + 清单文件 | `--selftest` 全绿；手工 stdio 会话可 `initialize` / `tools/call`；`build.ps1 -Dev -Fast` 0/0 |
| P0-1b | 凭据加密与迁移：DPAPI secrets 文件、首启迁移、面板「留空 = 保持」语义、错误文案（换用户无法解密） | `--selftest` 覆盖加密 / 解密 / 迁移 / 失败不改原文件；迁移后 `coax-mail.jsonc` 无凭据且明文 grep 0 命中；面板保存后真实 163 仍可收信 |
| P0-2 | 面板改 `MailServiceClient`：账户 / 规则 / 队列 / 日志 / 状态 / 测试 / 测试信全部保留 | `probe.ps1 shot mainpanel -Full` 含 `MP12/mail` 全绿；面板手工走查（含服务重启中） |
| P0-3 | 派发事件：`mail_events_next` / `mail_event_ack`；桌面消费 → 现有 Super / 工作区派发 | 假传输单测覆盖「命中 → 事件 → ack」；真实 163 收一封测试信命中并启动回合（留会话 id 与日志） |
| P0-4 | Super 工具桥：`mail_list` / `mail_read` / `mail_rules_list` / `mail_rule_upsert` / `mail_rule_delete` 进 `CreateTools` + 命令面 `mail.*` | 定向单测（工具名 / schema / 审批映射 / 掩码）；Super 会话内真实调用一次 `mail_list` + 一次规则写入 |
| P1-1 | Streamable HTTP 单端点 + token / scope / 审计 + 第三方接入文档 | 外部 MCP 客户端（Claude Desktop / `mcp` inspector）完成握手、`tools/list`、一次只读调用；错误 token 401 |
| P1-2 | 账户 / 规则写工具与删除审批；`mail_send` 审批 | 面板与 Super 双路径写入同一份配置；删除需批准；审计脱敏 |
| P1-3 | 生命周期 / 构建 / 发布 / AOT 接线；`run.ps1` 校验 | `publish.ps1` / `publish-aot.ps1` 含新 exe；`--selftest` AOT 全绿或明确记录告警 |
| P2-1 | 资源订阅、`prompts`、`mail_search`、附件下载、OAuth 2.1 | 按需排期 |

## 10. 设计决策（2026-12-29 已确认）

用户确认：除凭据改为「首版即加密」外，其余按推荐执行。

| # | 决策 | 落地影响 |
|---|---|---|
| Q1 | 桌面随启随停的 stdio 服务，另开可选 HTTP 监听；不做开机常驻 | `Coax.MailService` 由桌面懒启动，父进程退出即收；第三方在 COAX 运行时接入 |
| Q2 | 服务只产生 dispatch 事件，桌面消费后启动回合（`SuperTurn` / `RunAgentPrompt` 不变） | 新增 `mail_events_next` / `mail_event_ack`；至少一次投递 |
| Q3 | 凭据首版即加密（覆盖原推荐）：DPAPI `CurrentUser` + 独立 secrets 文件 + 首启迁移 | 见 §7；新增任务 P0-1b；面板「留空 = 保持原值」 |
| Q4 | 第三方默认只有 `read`；`send` / 写规则按 token 显式勾选 | token 管理面板与 scope 校验进 P1-1 |
| Q5 | 协议基线 `2025-11-25`，握手兼容 `2025-06-18` | 实现前对照 changelog 逐条核对 |
| Q6 | ~~过渡版本保留 `mail.transport=inproc` 开关~~ **改为：桌面端不保留内置回退**（2026-12-29 二次确认） | 服务进程缺失 / 启动失败 → 面板「Mail service unavailable」，收信与规则全部不可用；桌面端只保留事件消费循环 |

## 11. 风险

- **协议漂移**：`2025-11-25` 的具体 delta 未逐条核实；实现第一步先对 changelog，不照搬本文件的概括。
- **双写风险**：迁移期面板 / 服务同时写配置文件会产生覆盖；必须坚持「服务唯一写者」，开关切换时禁止两边同时写。
- **进程复杂度**：SuperAgent 已经引入一套子进程生命周期；再拆一个服务要复用其握手 / 重载 / 退出守望代码，避免第二套实现漂移。
- **AOT**：MailKit / MimeKit 裁剪告警未清（既有 IL2026 / IL3050 与本批无关），服务 AOT 验收要单独记录。
- **第三方滥用**：`send` 与写规则的 token 是外发通道；审计与 scope 必须先于开放。
- **DPAPI 边界**：`CurrentUser` 加密绑定 Windows 用户；换用户、漫游配置、备份到别的机器都解不开。迁移写失败时原文件保持不变，但旧进程内实现若同时运行会读到「无凭据」的 JSONC，必须在开关切换时禁止双实例。
- **明文残留**：迁移只覆盖 `coax-mail.jsonc`；`coax-mail.jsonc.bak`、日志、`coax-mail-inbox` 快照、审计文件里若曾出现凭据，需要一次扫描（`grep` 授权码模式）并清理，验收项单列。
