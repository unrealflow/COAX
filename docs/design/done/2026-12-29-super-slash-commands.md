# Super agent 输入栏斜杠命令（2026-12-29）

> 状态：已完成（实现 + 单测 + 探针断言）；真实模型 / 真实桌面目视未走。

## 1. 目标与结论

Super agent 输入栏的 `/` 面板以前是空的：面板数据源来自 ACP 的 `available_commands_update`，Super 表面没有 ACP agent。
本轮让 **Super 会话按 ACP 同一条契约发布自己的命令集**，选中的命令由会话在本机执行，原文不进入模型 prompt。

| 命令 | 语义 | 落点 |
|---|---|---|
| `/compact` | 立即压缩上下文（`CompactAsync(manual: true)`，与自动压缩共用 `_compacting` 互斥） | `SuperagentSession.CompactContextAsync` |
| `/new` | 新对话：当前对话归档后清空（在途回合先取消并等 10 s） | `StartNewConversationAsync` |
| `/history` | 打开归档对话浮层（会话发 `ShowHistoryRequested`，窗口展开与 Ctrl+H 同一套行） | `SuperagentStore.ListConversations` + 窗口浮层 |
| `/stop` | 取消在途回合；没有回合时返回可读原因 | `SuperagentSession.Cancel` |
| `/help` | 命令清单落会话流，并说明命令不发模型 | 会话系统行 |

## 2. 分工：命令归 agent，Desktop 只做通用路由

- 目录与执行在 `Services/Superagent/SuperagentCommands.cs` + `SuperagentSession.Commands.cs`；
  窗口把会话的命令表投影进 `runtime.Commands`（`ShowSuperSurface`），走的是 ACP 现有的
  `ProjectCommands → Composer.SetAgentCommands` 链路，没有第二套命令源。
- `IComposerHost` 只多两项通用能力：`SurfaceCommandsRunLocally`（面板是否随忙碌收起）与
  `TryExecuteSurfaceCommand`（选中后由本面执行，返回 false 则仍插入文本）。
- ACP 表面 `TryExecuteSurfaceCommand` 恒为 false：保持「插入 `/name ` 交给 agent 解析」的原行为，
  `MainWindow.Probes2.cs` 的斜杠面板断言不受影响。

## 3. 执行语义

- **不误发**：面板里选中即执行；面板关闭后手敲命令回车，`SuperagentSession.SendAsync` 在开回合前识别
  （`SuperagentCommands.Match`，整段输入就是一条已登记命令）并转为本机执行，不落用户行、不发模型。
- **清空规则**：只有输入框整段就是这条命令（允许首尾空白与大小写差异）才在执行成功后清空；
  同一行后写了正文（`/compact 解释一下`）时保留原文，不吞用户草稿。判定在
  `SuperagentCommands.IsCommandOnly`，单测覆盖。
- **匹配排序**：名字命中排在说明命中之前（前缀 &lt; 包含 &lt; 说明），`/c` 时 `/compact` 稳定在首位；
  ACP 与 Super 共用这一条排序。
- **忙态**：本机执行的命令集不随 `IsBusy` 收起，`/stop` 在回合进行中仍可选；`/compact` 在忙碌时返回
  `SESSION_BUSY` 并在会话流写「a turn is running; stop it or wait for the turn to end」，不静默失败。
- **不可用**：模型未配置 / 独立进程缺失时 `/compact` 明确报出原因；`/help` 与 `/history` 不依赖模型。
- **反馈**：压缩期间状态栏显示 `Super agent · Compacting context…`，成功后会话流加
  `Context compacted: <before> → <after> tokens`；失败统一以 `/cmd did not run: <原因>` 落系统行。

## 4. 与现有机制的关系

- `context.compact`（`CoaxCommandRegistry` → `ISuperagentCommandHost.CompactContextAsync`）与 `/compact`
  调同一条 `CompactContextAsync`，压缩策略、计数与冷却口径不变。
- Ctrl+K 命令面板读同一份 `runtime.Commands`；其中 Super 命令仍按 agent 命令插入文本，回车再由会话执行。
- 离开 Super 表面时 `ActivateSession` 以工作区会话的命令表重新投影，两侧命令集互不污染。

## 5. 验证

- `build.ps1 -Dev -Fast`：0 warning / 0 error。
- `ComposerViewModelTests` + `SuperagentCommandCatalogTests` + `SuperSurfaceRoutingTests` +
  `SuperagentCapabilityTests` + `SuperagentCompactionTests`：76/76 通过（新增本机执行、ACP 仍插入、
  忙碌时面板保持、匹配排序、目录匹配 6 例；压缩链路由原有用例覆盖）。
- `probe.ps1 shot superagent`（快档）：SA11 断言面板顺序、`/c` 过滤、`/help` 执行与清空、`/stop` 空态提示；
  运行结果见下方 §5.1。
- `B3_8UiRefactorTests` 中与 Super 文案相关的断言通过；该文件另有 4 项导航 / XAML 文案断言失败，
  属工作区未提交的他人改动（断言的 `MainWindowViewModel.Nav.cs` / `MainWindow.axaml` 字符串不在本轮 diff 内）。

### 5.1 探针结果

- `probe.ps1 shot superagent`（快档，证据在 `docs/evidence/2026-12-29-super-slash-commands/superagent`）：
  29/29。`SA10/compaction` 走真实斜杠链路 = `hits=1 first='/compact' commit=True card=True stored=True
  notice=True`（会话流出现 `Context compacted: 19 → 19 tokens`，替身摘要不缩 token）；
  `SA11/command-set` = `/compact,/new,/history,/stop,/help`；`SA11/filter` 首项 `/compact`；
  `SA11/help` = `commit=True row=True input='' echoed=False`；`SA11/stop-idle` = `commit=True row=True`。
- `probe.ps1 shot slash`（ACP 表面，证据在 `.../slash`）：8/8。`slash.apply` 仍是 `text='/compact '`、
  `slash.nomatch commit=False`，新增 Super 命令集没有改变 ACP 的插入语义。

### 5.2 落地时发现的两处口径

- 压缩结果里的 `tokensBefore` / `tokensAfter` 是 `JsonValue<Int32>`，按 `GetValue<long>()` 读会抛
  `InvalidOperationException`；命令层按能读到的宽度取值，并把命令异常统一收口成 `COMMAND_FAILED`
  系统行，避免漏成静默 toast。
- 手动 `/compact` 撞上自动继续链刚起的回合时按 `SESSION_BUSY` 拒绝并落可读原因；探针据此先等回合槽空闲再提交。

### 5.3 未覆盖

- `/new`、`/history` 的斜杠入口没有在探针里逐一现场执行：它们分别落到已覆盖的
  `StartNewConversationAsync`（SA2c 走 Ctrl+N 同一函数）与历史浮层（Ctrl+H 同一行集合）。
- 真实模型下的压缩 token 变化与真实桌面目视未验证；探针用替身客户端，`19 → 19 tokens` 是替身摘要。

