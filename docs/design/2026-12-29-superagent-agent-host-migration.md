# Super Agent 宿主化：会话循环 / 工具面移入子进程，桌面改通用能力通道（2026-12-29）

对应 `BACKLOG.md` §12「会话循环 / 工具面外迁」。上一轮（`done/2026-12-28-superagent-independent-process.md`）只把
模型层（`IChatClient`）拆进 `Coax.SuperAgent.exe`；本轮把它变成**真正的 agent 宿主**：循环、工具调用、上下文压缩、
用量上报都在子进程里跑，桌面只保留「守望 / 投影 / 用户决策」。

## 1. 边界表

| 能力 | 归属 | 理由 |
|---|---|---|
| 模型调用 → 工具选择 → 执行 → 结果回流 → 继续（MAF `ChatClientAgent` + 函数调用） | 子进程 `AgentRuntime` | 这就是 agent 循环；留在桌面等于桌面替 agent 编排 |
| 工具清单发现与调用（`tools/list` / `tools/call`） | 子进程 `McpToolset`（通用 MCP 客户端） | 声明来自服务端，子进程不认具体能力 |
| 上下文压缩（策略管线 + 摘要调用 + token 估算） | 子进程 `CompactAsync` | 压缩是模型行为；桌面只落压缩卡 |
| 用量原始计数（每模型调用） | 子进程上报，桌面投影成输入栏环 / hover 面板 | 环是显示物，数值来自事件 |
| 会话状态（`ChatClientAgentSession` 序列化） | 子进程持有，序列化结果随 `turn.end` 回桌面落盘 | 下一轮据此只送增量；换模型 / 压缩后由桌面丢掉 |
| 会话历史 / 归档（`session.json`、压缩卡、附图侧车） | 桌面 `SuperagentStore` | 行投影与刷新回放的输入 |
| 事件流 → 会话流行（思考 / 正文 / 工具 / 错误 / 状态） | 桌面 `SuperagentSession.SendAsync` | UI 渲染；桌面唯一做的事 |
| 审批卡（`PermissionCardRow`）、用户的批准 / 拒绝 | 桌面 | 需要真实窗口与焦点语义 |
| `create_session` 限额 / `TASK_COPY_REJECTED` / TODO 认领 | 桌面（命令核心） | 会话派发是桌面状态 |
| 工作区视图、TODO、自动化、邮件、`coax_do` 命令面 | 桌面，经能力通道暴露 | 这些能力本来就住在桌面 |
| 文件 / 检索 / 记忆 / 网络搜索 | 桌面通用工具面（`SuperagentTools` + 能力通道声明） | 依赖桌面侧图片缩放（Skia）与工作区解析 |

刻意**没有**外迁的东西，以及原因：

- **图片缩放（`ImageSendPolicy` / SkiaSharp）**：留在桌面，`read_file` 经能力通道回 `image` 内容块。子进程是 AOT 发布件，
  再引一层原生 Skia 会直接顶体积闸门，且它只服务「读文件」这一项。
- **历史归档**：`session.json` 是会话流投影的输入，随窗口存在；子进程无状态更利于重载不丢历史。
- **命令审批**：`CoaxCommandRegistry.ExecuteAsync` 的授权门禁与卡片必须在 UI 线程，搬进子进程就没有「等用户点」。

## 2. 通用能力通道契约

形态：**MCP 服务端**（`2025-06-18`），loopback TCP + `Bearer`，端点 `/mcp/superagent`，实现
`desktop/Coax.Desktop/Services/Superagent/SuperagentCapabilityServer.cs`。

- 发现：`initialize` → `notifications/initialized` → `tools/list`（每次请求重新生成，注册表新增命令即刻可见）。
- 调用：`tools/call {name, arguments}` → `{content:[{type:text,...}|{type:image,...}], isError, structuredContent}`。
- 鉴权：每次启动生成 24 字节随机 token，只经 stdio 交给本窗口拉起的子进程；`Authorization: Bearer` 定长比较。
- 错误码：沿用命令面的 `{ok:false,error,message,permission}`；审批拒绝是 `PERMISSION_DENIED`，超时 `PERMISSION_TIMEOUT`，
  自动继续轮 `PERMISSION_REQUIRED_AUTO`。
- 脱敏：命令参数摘要与 `config.read` 的既有脱敏逻辑原封不动（审批卡吃的是同一份摘要）。
- 工具来源三类：
  1. **命令注册表**（`CoaxCommandRegistry.Describe()`）：`coax_do`（`name` 为动态 enum）+ `coax_capabilities`，
     另有 13 条历史工具名到命令名的别名（`list_workspaces` → `workspace.list` …），参数 schema 由
     `CoaxCommandParam` 直接生成。邮件族（15 条）与 workflow / notification / chat 命令因此自动可见。
  2. **通用工具面**：`read_file` / `list_dir` / `grep` / `memory_list` / `memory_get` / `memory_search` / `web_search`，
     声明在 `BuildFileTools()` 一张表里，实现是 `SuperagentTools` 的同一份方法。
  3. **工具过滤**：`web_search` 只在 `search.apiKey` 配置时进入清单。

通用性判据：**新增一项能力时，`desktop/Coax.Desktop/Services/Superagent/` 与 `ViewModels/*Superagent*` 的改动文件数 = 0。**
- 新增命令 → `CoaxCommandRegistry` 注册一次，`coax_do` 的 enum 与 `coax_capabilities` 自动包含；
- 新增独立 MCP 服务的工具 → 子进程 `tools/list` 自动拿到（前提是桌面把它作为第二个能力端点下发，见 §6 未完成项）。

## 3. 协议升版与兼容

`SuperagentWire.Protocol = 2`。新增：

| op | 方向 | 内容 |
|---|---|---|
| `agent.turn` | 桌面 → 子进程 | `SuperagentTurnRequest`：模型 / 身份 / 系统提示 / 摘要 / 历史回合 / 环境快照 / 本轮输入与图片 / 上轮 agentSession / 能力通道坐标 |
| `agent.compact` | 桌面 → 子进程 | `SuperagentCompactRequest`：待压缩回合 + 预算 + keepTurns |
| `delta` / `tool.call` / `tool.result` / `usage` / `status` / `log` / `turn.end` | 子进程 → 桌面 | 流式事件 |
| `compaction` / `error` | 子进程 → 桌面 | 压缩结果 / 压缩失败 |

兼容策略：

- **旧桌面 + 新子进程**：`chat.stream` / `chat.complete` 原样保留，旧桌面照常工作（只是没有宿主化收益）。
- **新桌面 + 旧子进程**：握手 `capabilities` 不含 `agent.turn` 时，发送前明确写一行系统提示
  「Coax.SuperAgent.exe 未提供 agent.turn（协议 1）：用 build.ps1 重编独立进程」并结束回合；**不**静默退化成「没有工具」。
- 线上格式新增字段一律可省；`SuperagentTurnWire` 两端同源编译，字段只在 encode / decode 一对里出现。

## 4. 工具面收敛（改造前 → 改造后）

| 项 | 改造前 | 改造后 |
|---|---|---|
| `Services/Superagent/` 文件数 / 总字节 | 39 / 454,125 B | 42 / 465,044 B（新增能力通道 32,929 B、线上格式、探针替身；会话与工具各减约 18 KB / 23 KB） |
| `SuperagentSession.cs` | 97,812 B / 2,021 行 | 80,161 B / 1,677 行 |
| `SuperagentTools.cs` | 62,394 B / 1,161 行 | 38,983 B / 780 行 |
| 手写工具包装（`AIFunctionFactory.Create`） | 35 | 0 |
| `ISuperagentToolHost` 成员 | 15 | 15（保留：每一条都是桌面状态；见 §1 表格。工具面不再经过它做逐工具包装） |
| `SuperagentWire.Protocol` | 1 | 2 |
| 子进程 capabilities | chat.stream / chat.complete / thinking / images / usage / prompt-cache | 上述 6 项 + `agent.turn` / `agent.compact` / `mcp.tools` |

统计命令：

```powershell
(Get-ChildItem desktop/Coax.Desktop/Services/Superagent/*.cs | Measure-Object -Property Length -Sum).Sum
(Get-Content desktop/Coax.Desktop/Services/Superagent/SuperagentSession.cs).Count
(Select-String -Path desktop/Coax.Desktop/Services/Superagent/*.cs -Pattern "AIFunctionFactory.Create\(" | Measure-Object).Count
```

## 5. 拒绝过的方案

| 方案 | 拒绝理由 |
|---|---|
| 用 MAF 自带 MCP 客户端包 | 未在 AOT 下取证；子进程是 NativeAOT 发布件，新依赖一旦触发 IL2104/IL3053 只能回退。手写 160 行的 `initialize / tools/list / tools/call` 客户端已够用，零新依赖（证据：本轮 `dotnet build Coax.SuperAgent` 无新增包，`publish-aot.ps1` 的包清单未变）。 |
| 让子进程直连 `Coax.MailService` 的 stdio MCP | 邮件服务是单实例 stdio，已有桌面客户端占用；第二连接会被互斥拒绝。邮件族改走命令注册表（`mail.status` … `mail.log`），能力不缩水。 |
| 把 `read_file` 的图片缩放搬进子进程 | 需要 SkiaSharp 原生库，顶 AOT 体积；文件工具留在桌面并回 MCP `image` 内容块，模型侧无差别。 |
| 桌面保留「进程内循环」作为测试 / 探针专用路径 | 等于保留两套循环，等于目标 1 没达成。测试改为在同一进程里直接跑 `Coax.SuperAgent` 的 `AgentRuntime`（源码链接），仍是同一份实现。 |

## 6. 事实性证据（本轮命令输出）

- **AOT**：`pwsh -File desktop/publish-aot.ps1 -MaxSizeMB 160` → `SIZE 126.8 MiB  FILES 17  PDB 0  LIMIT 160 MiB`，`FORM aot`、`SUPERAGENT-MERGE`、`SUPERAGENT-SELFTEST RESULT: PASS pass=16 fail=0`。
  子进程与桌面的 trim/AOT 分析器零告警；`Coax.Spike` 的 r3 重连场景此前用 `connection.GetType()` 反射私有成员，
  ILC 报 `IL2075`，`#pragma warning disable IL2075` 只压得住 Roslyn、压不住 ILC。改为 `Coax.Spike` 友元 +
  `typeof(GrokConnection)` 静态反射目标后消失（`#pragma` 已删除）。
- **通用性实证**：`SuperagentCapabilityTests.Any_Module_Registers_A_Command_Once_And_The_Channel_Exposes_And_Runs_It`
  只在注册表登记一条 `demo.ping`，随后 `tools/list` 的 `coax_do.name.enum` 自动含它，
  `tools/call` 经 `ExecuteAsync` 跑通。工具清单每次按 `registry.Describe()` 重建，桌面侧没有第二处登记点。
- **缓存/前缀回归**：三个缓存对照用例（重启恢复、压缩重播种、Grok Build 命中率对照）改为经真实 MCP 能力通道取工具，
  覆盖「工具声明 → 循环调用 → 结果回流」整条链路。
- **单测**：`Coax.Desktop.Tests` 1718/1718，`ChatACP.WorkerServer.Tests` 654/654。
- **探针**：`probe.ps1 shot superagent -Full` → `total=34 pass=34 fail=0`（含新增 `SA2b/channel`：
  `list=200 tools=21 coax_do=True call=200 ok=True`）；`shot automation-super -Full` → `total=7 pass=7 fail=0`。
- **修复的重启前缀回归**：`RefreshModel()` 原来把 `_modelKey` 置 null，构造后首次 `SendAsync` 的 `EnsureModel()` 把
  `LoadPersisted()` 刚读回的 agentSession 当成换模型清掉，改用 `Turns` 重播（丢失首轮环境快照，命中率 82.5%）。
  改为保留本次解析出的 Key 后恢复首调 96% 以上。

## 7. 未完成 / 后续

- `probe.ps1 shot superagent -Full` 的替身档仍用脚本化事件流（`SuperagentProbeTurn`）投影桌面侧；真实子进程 + 假 Anthropic 端点的组合未接入探针。
- 桌面把「第二个 MCP 端点」下发给子进程（用于把独立 MCP 服务的工具也纳入通用通道）尚未实现；当前通用性判据覆盖命令注册表与通用工具面两条来源。
