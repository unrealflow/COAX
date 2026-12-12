# 2026-12-11 COAX UI 远程操作面（Agent 模拟用户操作）

> 状态：已实现并验证（2026-12-12）：宿主桥 `ui` 六动作、`AutomationId` 覆盖率、`click` 兼容别名、`docs/skills/coax-ui.md`；`probe.ps1 shot ui-surface -Full` 20/20（`artifacts\probe\ui-surface`）、`shot a11y -Full` 2/2（`artifacts\probe\a11y`）。可选 `/mcp/ui` 默认不启用。
> 目标：把「用户在界面上能做的操作」以最小工具集暴露给 Agent，Agent 通过本机 HTTP 完成同样的点击、文本输入、按键、滚动与拖拽。
> 边界：只提供**用户操作模拟**；不提供内部命令、服务方法或 ViewModel 属性调用。
> 形态：主形态复用宿主桥 `POST /call`（`name:"ui"`）；可选 MCP 视图存在但**不自动注入**。

## 0. 本稿相对上一稿的改动

| 上一稿 | 本稿 | 原因 |
|---|---|---|
| `ui.command` 按名字执行 `ICommand`（`ToggleSidebar` 等） | 删除 | 这是内部函数调用，不是用户操作 |
| P0/P1/P2 业务动作（`session.send`、`scm.commit`、`automation.upsert`…） | 删除 | 每个业务动作都要落到服务层，Agent 应通过点击 / 输入 / 快捷键自己完成 |
| `ui.matrix` 按 `[RelayCommand]` 命令表算覆盖率 | 改为**可交互控件命名覆盖率** | 覆盖对象从命令表换成真实控件树 |
| 工具只需 `click` 与语义动作 | 只保留 UI 原语：`ui.tree / ui.click / ui.type / ui.key / ui.scroll / ui.drag` | 原语能组合出全部用户操作，且不随内部重构失效 |
| 动作后由调用方轮询 `ui.tree` 判定下一态 | 动作内**静止等待 + 结构化增量**；异步完成用 `since` + `waitMs` 单次等待 | 减少往返与等待，token 约为全量树的 1/20–1/50 |
| 变更观察只有全量树 | 主路径结构化 JSON delta；文本 patch 作为可选观察模式 | 文本 diff 带上下文行、整行替换与几何抖动，噪声大 |
| 旧入口 `click` / `goto` / `snapshot` / `terminal_send` 各自游离 | 分层：`ui` 模拟层、`click` 兼容别名、`snapshot` 观察层、`goto` / `terminal_send` 内部捷径 | 兼容旧调用方，同时保持 `ui.*` 只用用户操作 |

现有 `click`、`goto`、`terminal_send`、`snapshot`、`worktree`、`tab`、`automations`、`artifacts` 继续以原名与旧返回形状服务 worker 与外部客户端；`click` 的实现改为转发 `ui.click`，其余保持内部捷径或观察层，不作为 `ui.*` 的实现手段。

## 1. 什么算“用户操作”

| 允许 | 说明 |
|---|---|
| 指针 | 左/右/中键单击、双击、按下移动释放（拖拽）、滚轮 |
| 键盘 | 单键、组合键（显式 `KeyModifiers`）、文本输入 |
| 焦点 | 聚焦可聚焦控件；相当于用户点击或 Tab 到该控件 |
| 观察 | 读界面树、控件状态、滚动偏移、当前焦点、动作前后增量 |

| 禁止 | 反例 |
|---|---|
| 执行命令 / 函数 | `ToggleSidebarCommand.Execute(null)`、`SessionController.SendAsync(...)` |
| 调服务层 | `AutomationService.Upsert`、`SourceControlGateway.Commit` |
| 写 ViewModel 属性绕过输入 | `vm.InputText = "..."`、`vm.SelectedWorker = ...` |
| 直写进程 / 文件 | `TerminalViewModel.SendRaw`、`File.WriteAllText`（查看器“保存”按钮的点击除外） |
| 代确认 | 自动点掉应用的确认弹层；Agent 必须像用户一样选择 |

判断标准：**删掉这条 `ui.*` 调用后，用户用鼠标键盘仍能完成同一件事**；反过来，一个操作只能在代码里调用而不在界面上出现，就不该有 `ui.*`。

## 2. 当前缺口（分析）

### G1 现有点击只覆盖“按控件名单击窗口内按钮”

`HostToolBridge` 的 `click` 走 `MainWindow.ClickControlFromCli`（`Views/MainWindow.CliActions.cs:35`）：

- 只按 `x:Name` 找控件（`FindNamed` 先查窗口名字作用域，再扫窗口可视树；定义在 `Views/MainWindow.FlyoutLayout.cs:927`，`Views/MainWindow.Evidence.cs:3001` 另有一份取证用同名副本，二者都只认 `x:Name`），没有 `AutomationProperties.AutomationId`、角色、可见文案寻址。
- `Button` 直接 `RaiseEvent(Button.ClickEvent)`，其它控件合成中心点的按下/抬起；没有右键、双击、相对坐标、命中测试。
- 不检查 `IsEffectivelyVisible` / `IsEffectivelyEnabled`，点到禁用或隐藏控件时静默无效果。
- 只扫窗口可视树：`ContextMenu`、`MenuItem`、ComboBox 下拉等打开在独立 Popup 顶层，当前入口点不到。
- 接线：`vm.CliClickHandler = ClickControlFromCli` 在 `Views/MainWindow.Lifecycle.cs:489`；本轮已删除该方法与回调，`click` 改走 `ui.click`。

### G2 没有可交互控件清单

- `snapshot` 是 ViewModel 快照（会话、终端、工作区状态），不含控件、几何与启停状态。
- `--shot` 的 `*.tree.txt` 是取证产物（`DumpTreeAsync`，`Views/MainWindow.Probes.cs:548`），只转储窗口树，不包含 `AutomationProperties`、启停、焦点，且只在探针里生成。
- Agent 无法先“看见界面有什么可点”，只能猜 `x:Name`。

### G3 没有文本输入与键盘工具

- 合成输入链路在本仓库已被探针验证：`TextInputEventArgs` 直达 `TerminalKeySink` 后回显进 ConPTY（`Views/MainWindow.InputProbe.cs`，产物 `67-input-path.probe.txt`）；`KeyEventArgs` 在窗口与输入框上合成（`Views/MainWindow.Probes2.cs:289`、`Views/MainWindow.FoldProbe.cs:2511`）。
- 这些能力都是 `--shot` / 环境变量下的私有探针，没有对外入口；Chat 输入框、设置输入框、终端都不可被 Agent 键入。
- 外部 `lowlevel-computer-use` 的 `win_send_keys` 投递 Ctrl/Shift 时，Avalonia 看到的 `KeyModifiers` 为 `None`（`docs/design/done/2026-12-04-grok-build-fold-expand-parity.md` §11.7）。键位模拟必须在进程内自带修饰键，不能依赖 OS 物理键态。

### G4 没有滚轮与拖拽

滚轮与拖拽同样只在探针里可用：`PointerWheelEventArgs`（`Views/MainWindow.FoldProbe.cs:4055`）、分栏拖拽与滚动条拖拽（`Views/MainWindow.Evidence.cs`、`Views/MainWindow.Probes2.cs:1740`）。会话流滚动、右栏分栏宽度、页签重排、文件树拖动都依赖指针移动序列，目前 Agent 无法完成。

### G5 动态行缺少稳定标识

- 视图层 `x:Name=` 共 153 处；XAML 静态 `AutomationProperties.*` 共 4 处（`Views/MainWindow.axaml:745` 与 `:4301`、`App.axaml:272` 与 `:761`），其中 `Name` 3 处、`LiveSetting` 1 处；`AutomationProperties.AutomationId` 本轮前为 0 处。
- `AccessibilityNames` 只在运行期给“有 ToolTip 且无名字的可见按钮”补名（`Services/AccessibilityNames.cs:20`），非按钮控件与模板行不覆盖。
- 本轮补了 21 处静态 / 模板 `AutomationId`，并让 `AccessibilityNames.Coverage` 对可见可交互控件做 `AutomationId → x:Name → 可读名` 兜底与唯一化。
- 会话项、历史项、自动化作业行、文件树行、终端页签等由 `DataTemplate` 生成，既没有 `x:Name`，窗口级 `FindControl` 也不可见；Agent 无法指名“第 3 个会话”。
- 增量观察按 id 匹配前后快照，动态行没有稳定 id 时会表现为 removed + added，必须由命名覆盖率补齐。

### G6 没有公开的焦点入口

- 键盘输入依赖焦点。隐藏桌面 / 无前台句柄环境下不能用 `Activate()` 抢前台，也不能靠 OS 键盘注入；只能进程内 `Focus()`（探针已验证 headless 可用）。
- 当前没有工具能“聚焦某个控件并确认焦点落在它身上”。

### G7 终端输入存在内部捷径

`terminal_send` 在 `WorkbenchViewModel.SendToTerminal` 里直接 `row.Terminal.SendRaw(text)`（`ViewModels/Workbench/WorkbenchViewModel.cs:126`），绕过键盘路由。用户等价路径是：聚焦终端 `TerminalKeySink`，再发 `TextInput` / `KeyDown`（`InputProbe` 已验证）。`ui.*` 必须走后者；`terminal_send` 保留但不参与新面。

### G8 安全与审计缺口

- 现有 `click` 无风险分级、无审计行。
- `terminal.agentTerminalSend` / `terminal.agentTerminalSendApproval` 只在 `Services/TerminalSettings.cs:114` 声明与读取，桌面代码没有引用点，实际不约束任何写入。

### G9 暴露与文档缺口

- `ui` 不在 `HostToolBridge.ScriptTools`、`CoaxIpcContract.Tools`、`McpBridge.Endpoints` 中；`docs/skills/coax-ui.md` 不存在。
- `--cli` 只映射到现有 29 个工具，没有 UI 原语入口。
- 接入点：宿主桥属于每工作区 `WorkspaceRuntime`（`Bridge = new HostToolBridge(...)`），窗口在 `Views/MainWindow.axaml.cs` 构造里调用 `UiActionRouter.Attach(this, …)` 自注册（`:158`），`Closed` 时 `Detach`（`:163`）；桥只转发 `ui`，不能只靠给桥加属性。
- `/mcp/ui` 的改动面：`McpBridge.Endpoints` 是 4 项硬编码，`HandleRequestAsync` 的 index → serverName 数组、`BuildMcpServers` 的 `i → name` 映射、`Coax.AcpHost/McpRelay.cs` 的 `/health` 端点清单也各硬编码 4 项。新增端点要同时改这四处，并新增 `ToolDefinitions("chatacp-ui")`。

### G10 没有变更观察能力

- 一次操作后 Agent 只能重新拉全量树或读 `snapshot`，无法知道“哪几个节点变了”；轮询还引入固定等待与重复请求。
- 现有 `TextDiff` 可供文本 patch，但全量树文本化会包含大量未变行与几何抖动。

## 3. 工具集（最小集合）

一个工具名 `ui`，动作六项。动作名仍用 `domain.verb`，但 domain 只有 `ui`。

| 动作 | 参数 | 等价用户动作 | 风险 |
|---|---|---|---|
| `ui.tree` | `interactiveOnly?=true`, `scope?=all/window/popups`, `limit?=400`, `includeValues?=false`, `includeBounds?=false`, `since?`, `waitMs?`, `until?` | 看界面 / 看变更 | read |
| `ui.click` | `target`, `button?=left`, `count?=1`, `at?={x,y}`, `observe?=delta`, `includeBounds?=false`, `quietMs?=100`, `maxMs?=800` | 鼠标点击 / 双击 / 右键 | write |
| `ui.type` | `text`, `target?`（缺省当前焦点）, `observe?=delta`, `quietMs?=100`, `maxMs?=800` | 键入文本 | write |
| `ui.key` | `key`, `modifiers?=[]`, `target?`（缺省当前焦点）, `observe?=delta`, `quietMs?=100`, `maxMs?=800` | 按键 / 快捷键 | write |
| `ui.scroll` | `target?`（缺省命中点下的可滚动区）, `deltaX?`, `deltaY?`, `at?`, `observe?=delta`, `quietMs?=100`, `maxMs?=800` | 滚轮 | read |
| `ui.drag` | `target` 或 `from`/`to`, `steps?=12`, `observe?=delta`, `quietMs?=100`, `maxMs?=800` | 拖分栏 / 滚动条 / 页签 | write |

不提供单独的 `wait` 动作：写动作在服务端等到界面静止并回增量；需要等异步结果时用 `ui.tree { since, waitMs, until }` 一次阻塞请求（见 §3.4）。

### 3.1 寻址

```jsonc
// 目标：按稳定标识（推荐）
{ "target": "ComposerInput" }
// 目标：按坐标（相对顶层窗口客户区）
{ "at": { "x": 640, "y": 700 } }
```

- `target` 依次匹配 `AutomationProperties.AutomationId`、控件 `Name`、唯一可见文案；命中多个返回 `AMBIGUOUS_TARGET` 与候选列表。
- 不允许模糊匹配“第几个”；动态行必须把行 key 写进 `AutomationProperties.AutomationId`（见 §5）。
- 弹层打开后 `ui.tree` 返回 `topLevel` 字段；点击菜单项时 `target` 在该弹层内解析，坐标相对该弹层。

### 3.2 `ui.tree` 节点

```json
{
  "topLevel": "main",
  "id": "ComposerInput",
  "role": "TextBox",
  "label": "输入消息",
  "value": "",
  "bounds": [632, 688, 560, 44],
  "enabled": true,
  "visible": true,
  "focused": true,
  "interactive": true,
  "scrollOffset": null
}
```

- `role` 取控件类型名（`Button`、`TextBox`、`MenuItem`、`TabItem`…）。
- `value` 默认不返回；`includeValues=true` 时返回文本，`PasswordBox` 永远返回空串。
- `bounds` 默认不返回；`includeBounds=true` 或快照口径需要几何时才带。
- 节点标识生成顺序：`AutomationId` → `Name` → 唯一 `label` → 生成路径（`#0/2/5`，标注 `unstable:true`，仅用于当次操作）。
- 只返回可交互元素时上限 400；超出返回 `truncated:true` 与 `total`。

### 3.3 观察模式 `observe`

每个写动作在投递前抓一次规范化快照，投递后等界面静止再抓一次，服务端计算增量。

| 模式 | 返回内容 | 估算 token | 用途 |
|---|---|---|---|
| `none` | `{ok, tookMs, rev}` | ~10 | 连续动作，中间不看结果 |
| `summary` | `{counts, changedIds}` | 15–40 | 先判断有没有变化 |
| `delta`（默认） | `{diff:{added,changed,removed}, counts, truncated}` | 80–180（3–6 个节点） | 常规操作 |
| `patch` | 文本 diff（基于规范化节点的逐行文本） | 250–700 | 人工排查 / 落日志 |

`delta` 响应示例：

```json
{
  "ok": true,
  "action": "ui.click",
  "target": "HistoryButton",
  "tookMs": 47,
  "settled": true,
  "rev": 118,
  "focus": "HistoryPopover",
  "counts": { "added": 1, "changed": 2, "removed": 0 },
  "diff": {
    "added": [
      { "id": "HistoryPopover", "role": "Popup", "label": "历史" }
    ],
    "changed": [
      { "id": "HistoryButton", "focused": false, "expanded": true },
      { "id": "TranscriptList", "scrollOffset": 1204 }
    ],
    "removed": []
  }
}
```

- 规范化节点字段：`id, role, label, value, enabled, visible, focused, selected, checked, expanded, scrollOffset`。
- `changed` 只带变化字段；`added` 带节点摘要；`removed` 只给 id。
- `value` 截 200 字（`UiTreeReader.MaxValueChars`），不附原文长度；`PasswordBox` 恒为空。
- 增量上限 40 条；超出 `truncated:true`，再按需 `ui.tree { since }` 或单节点读取。
- `rev` 单调递增，每个动作与每次 `ui.tree` 都携带；并发产生的界面变化也会算进这次增量，`rev` 标明范围。
- `settled:false` 表示到达 `maxMs` 时界面仍在变（例如流式回合继续追加）；增量仍然有效。

### 3.4 增量游标与单次等待

```jsonc
// 拉取 rev 118 之后的变化；最多阻塞 30 s，命中 until 立刻返回
{ "action": "ui.tree", "since": 118, "waitMs": 30000,
  "until": { "id": "SendButton", "enabled": true } }
```

- `since`：返回 `rev > since` 的累计增量，形状与 `observe:"delta"` 相同；没有变化时返回空 diff。
- `waitMs`：服务端阻塞到 `until` 命中或超时；命中即回增量，超时回 `{timeout:true, diff}`。
- `until` 支持 `appear / disappear / enabled / valueEquals / textContains`，只按界面事实判断，不读取业务状态。
- 没有 `since` 时返回全量快照并附 `rev`；`since` 过旧（环已淘汰）返回 `staleRev:true` 与最新全量（不抛错）。
- 这样 Agent 不需要自带轮询循环，一次请求即可等回合结束、等菜单出现、等按钮启用。

### 3.5 与现有入口的分层

| 层 | 工具 | 用途 |
|---|---|---|
| UI 模拟层 | `ui`（`tree / click / type / key / scroll / drag`） | Agent 的主入口 |
| 兼容层 | `click` | `ui.click` 的别名，旧脚本与 worker 继续可用 |
| 观察层 | `ui.tree`、`snapshot` | 控件状态与业务状态 |
| 内部捷径 | `goto`、`terminal_send`、`worktree`、`tab`、`automations`、`artifacts` | worker / 外部 IDE；`ui` 不依赖它们 |

#### `click`：兼容别名

```jsonc
{ "name": "click", "arguments": { "target": "HistoryButton" } }
// 等价于
{ "name": "ui", "arguments": { "action": "ui.click", "target": "HistoryButton", "observe": "none" } }
```

- 返回形状保持 `{ok, target}`；`TARGET_NOT_FOUND` / `AMBIGUOUS_TARGET` 映射为 `ok:false`，其余错误原样抛出。
- 已删除 `MainWindow.ClickControlFromCli`、`CliClickHandler` 与 `HostToolBridge.ClickTarget`；单一实现走 `UiActionRouter` → `UiInputSimulator`，探针同步点击走 `UiActionRouter.ClickSync`。
- `CoaxCli click <name>` 保持可用，同一别名链。

#### `goto`：保留内部捷径

四种落点分别写 `OpenWorkspaceCommand`、`CliActivateSession`、`CliOpenFile`、`DetailsTab`，属于内部状态写入。改成用户模拟要覆盖“目标不在可视区”的分支（跨工作区会话、历史窗口、文件树逐级展开、命令面板输入路径、工作区菜单）。

- 第一阶段保持现状，`ui` 不提供 `goto` 动作。
- `docs/skills/coax-ui.md` 给等价配方：会话 = 侧栏点行；文件 = 文件树点节点或 Ctrl+P 输入路径；页签 = 点右栏页签；工作区 = 点工作区菜单。
- 若后续仍要 `ui.goto`，只做纯点击实现并标注 `best-effort`，不调用现有 `GoToTarget`。

#### `snapshot`：留在观察层

- 无输入语义，不违反“只提供用户操作模拟”。
- 已被 `host_context`、worker 与外部客户端使用，改名收益低。
- 文档明确两层观察：`ui.tree` 给控件与几何，`snapshot` 给会话 / 终端 / 工作区语义状态；两者都只读。

#### `terminal_send`：双轨处置

`terminal_send` 是 `TerminalTools` 一员，worker 与程序化流程用它向指定页签写入，支持后台页签；用户无法向未选中、未聚焦的终端键入，所以它天然是捷径。用户等价路径：`ui.click` 选中终端页签 → `ui.click` 终端正文（聚焦 `TermKeySink`）→ `ui.type` → 可选 `ui.key Enter`。

| 方案 | 行为 | 代价 |
|---|---|---|
| A 保留捷径（先行） | `terminal_send` 继续直写 PTY，文档标注 `shortcut`；`ui.type` 覆盖前台终端 | 两套写入语义并存 |
| B 严格单轨 | `terminal_send` 改为“选中目标页签 + 聚焦 + 键入”，返回形状不变 | 会切换目标页签到前台；需接入 `terminal.agentTerminalSend` 开关并跑现有 `HostToolBridgeTerminalTests` 与终端探针 |

第一阶段取 A；B 作为后续收口项，落地前先补齐 `terminal.agentTerminalSend` / `terminal.agentTerminalSendApproval` 的实际约束。

## 4. 事件合成与静止判定（Avalonia 12）

所有动作在 UI 线程排队执行（`Dispatcher.UIThread`），不激活窗口、不抢前台。

- **焦点**：`Control.Focus()`，返回实际焦点控件标识；不可聚焦时返回 `NOT_FOCUSABLE`。
- **点击**：对命中元素发 `PointerPressed` → `PointerReleased`，携带 `PointerPointProperties(button, LeftButtonPressed / RightButtonPressed …)` 与显式 `KeyModifiers`；双击为两组间隔 < 系统双击阈值的事件。`Button` 通过自身指针处理器产生 `Click`，与真实鼠标同一条路径。
- **文本**：先聚焦，再发 `TextInputEventArgs`（`RoutedEvent = InputElement.TextInputEvent`）。不写 `TextBox.Text`，不写绑定属性。返回控件读回的 `text` 供核对；读回 `Text` 只用于观察，写入仍只走路由事件。
- **按键**：在焦点元素上发 `KeyDown` / `KeyUp`，`Key` 与 `KeyModifiers` 显式填写；窗口隧道段的快捷键（Ctrl+N、Ctrl+E 等）因此与真实键盘一致。修饰键不依赖 OS 物理键态。
- **滚轮**：`PointerWheelEventArgs`，`Delta` 取 `(deltaX, deltaY)`，默认投到目标控件中心。
- **拖拽**：同一 `IPointer` 的 `PointerPressed` → N 次 `PointerMoved`（保持左键属性）→ `PointerReleased`；分栏、滚动条、页签条走各自既有处理器。
- **静止判定**：事件投递后按 40 ms 间隔重抓规范化签名，连续 `quietMs`（默认 100 ms）签名不变即返回；上限 `maxMs`（默认 800 ms），超时返回 `settled:false`。典型耗时 40–120 ms。
- **快照时点**：投递前与静止后各抓一次，都在 UI 线程内完成；不使用上一次请求的旧快照。
- `settled` 只表示界面停止抖动，不表示业务完成；动画完成也不在语义内。

## 5. 可交互控件命名覆盖率（替代命令矩阵）

- 目标：`ui.tree { interactiveOnly:true }` 能唯一命中每一个可交互控件。
- 现状（本轮落地）：关键静态控件（输入框、发送/停止、历史、主题、右栏页签按钮、分栏、模型/强度下拉）与五类动态行（`session:`、`tab:`/`tab2:`、`workspace:`、`file:`、`job:`、`turn:`）已挂 `AutomationId`；`job:` / `turn:` 只作稳定祖先，实际操作按钮另挂业务键（`job-toggle:<Id>`、`job-run:<Id>`、`job-edit:<Id>`、`turn-open:<Id>`）。`AccessibilityNames.Coverage` 对剩余可见可交互控件按 `x:Name` → 可读名兜底并唯一化，兜底生成的 `类型#序号` 记入 `PositionalIds`，`ui.tree` 对它们输出 `unstable:true`，`generated` 计数按「当前为位置型 id 的控件数」统计。
- 改造：
  1. 关键控件与模板行根挂 `AutomationProperties.AutomationId`；重复行绑定业务键（`SessionId`、`Key`、`Path`、`FullPath`、`Id`）。
  2. `AccessibilityNames` 扩展到非按钮控件，用 `x:Name` / 可见文案 / ToolTip 兜底，并把结果写进 `AutomationId`。
  3. 探针断言：`--probe a11y` 输出 `[G7] ui-coverage main/settings … ok=True`，未覆盖清单为空；失败即红。
- 覆盖率口径：`named / interactive`，按视图分组统计；不统计内部命令。**覆盖集合排除 `TemplatedParent != null`**（模板内部重复按钮、纯装饰容器不在本轮 `Coverage` 里，留 §9 第 7 步持续收敛）；CI 门禁只要求**关键分组全覆盖且未覆盖清单为空**。
- 本轮实测（`COAX_PROBE_A11Y=1`）：主界面 `named=76 / interactive=76`、设置卡 `122 / 122`，`missing=0`；`AccessibilityNames.Coverage` 的 `controls` 过滤条件为 `IsEffectivelyVisible && TemplatedParent is null && UiTreeReader.IsInteractive`，探针输出 `excludeTemplated=True`。

## 6. 架构与落点

```
Agent ──HTTP──► 127.0.0.1:<port> /call {"name":"ui","arguments":{"action":"ui.click",…}}
                    │
                    ▼
              HostToolBridge（鉴权 / 白名单 / 审计）
                    │
                    ▼
              UiActionRouter（窗口线程排队 / 风险 / 审计）
                    │
        ┌───────────┼───────────────┐
        ▼           ▼               ▼
   UiObserver   UiInputSimulator  UiRevisionStore
   （快照/差分） （合成路由输入）  （rev 环）
                    │
                    ▼
              UiTreeReader（枚举窗口 + 打开的 Popup 顶层）
```

| 文件 | 改动 |
|---|---|
| `Services/HostToolBridge.cs` | `ScriptTools` 加 `ui`；`DispatchAsync` case `ui` → `UiActionRouter`；`click` 兼容映射到 `ui.click {observe:none}`；新增 `UiTarget`、`UiAsync`、`ClickCompatAsync`，删除 `ClickTarget` |
| `Services/WorkspaceRuntime.cs` | `UiTarget = UiActionRouter.DispatchAsync`；桥构造其余不变 |
| `Views/MainWindow.axaml.cs` | 构造里 `UiActionRouter.Attach(this, () => cwd)`，`Closed` 时 `Detach` |
| `Services/Ui/UiActionRouter.cs` | 新：六个动作分发、窗口线程、风险、审计、观察模式 |
| `Services/Ui/UiTreeReader.cs` | 新：枚举窗口 + 打开的 Popup 顶层，输出规范化节点 |
| `Services/Ui/UiObserver.cs` | 新：前后快照、结构化差分、静止判定、文本 patch 渲染 |
| `Services/Ui/UiRevisionStore.cs` | 新：最近 50 个 rev 的增量环 + `since` 查询 + `waitMs/until` 等待 |
| `Services/Ui/UiInputSimulator.cs` | 新：`Focus` / 指针 / 滚轮 / 拖拽 / 键盘 / 文本，全部发路由事件 |
| `Services/Contracts/UiActionContract.cs` | 新：动作名、参数、风险、顶层 id、观察模式 |
| `Services/Contracts/CoaxIpcContract.cs` | `Tools.Ui = "ui"`，加入 `ToolNames` 与 `host.tools` 消息 |
| `Services/CoaxCli.cs` | 别名 `ui` → `ui`；`click` 别名保持 |
| `Views/MainWindow.CliActions.cs` | 删除 `ClickControlFromCli`；`GoToFromCli` 保留给 `goto` |
| `Services/AccessibilityNames.cs` | 扩展命名兜底；写 `AutomationId` |
| `Views/*.axaml` | 可交互控件与模板行补 `AutomationProperties.AutomationId` |
| `Services/McpBridge.cs`、`Coax.AcpHost/McpRelay.cs` | 可选 `/mcp/ui`：本轮不启用，`Endpoints` 仍 4 项；改动面见 §6.1 |
| `docs/skills/coax-ui.md` | 新：curl / MCP 接入示例、动作清单、`goto` 等价配方 |
| `Views/MainWindow.Probes2.cs` | `--probe a11y` 增加 `[G7] ui-coverage` 断言 |
| `Coax.Desktop.Tests` | `UiContractTests`（六动作、写入集、观察模式、白名单、`Services/Ui` 源码扫描）；`CliSurfaceTests` 增 `ui` 别名 |

- 命令注册表、`RegisterUiCommands`、按 `[RelayCommand]` 的映射全部不做。
- `ui.tree` 的节点来自真实可视树，NativeAOT 下不依赖反射。
- 差分按 id 集合运算，输出按可视树文档序；快照约 100–300 个节点，单次抓取在毫秒级。

### 6.1 可选 MCP 视图（不自动注入）

- `Coax.AcpHost` 增加 `/mcp/ui`，桌面侧 `McpBridge` 增加 `ui` 端点；`tools/list` 只暴露一个 `ui`。
- 硬编码四处：`McpBridge.Endpoints`（4 项）、`HandleRequestAsync` 的 index → serverName 数组、`BuildMcpServers` 的 `i → name` 字典、`Coax.AcpHost/McpRelay.cs` 的 `/health` 端点清单；新增端点必须同步这四处，并补 `ToolDefinitions("chatacp-ui")`。
- `WantedMcpNames`、`AgentManager.BuildSessionMcpServers`、`McpToolSurface.FilterServers` 均不注入 `chatacp-ui`；需要时用户自行加到 `~/.chatacp/mcp.json`。
- 开关 `agents.json` 的 `ui.mcpView` 只控制端点是否存在。本轮未启用（`Endpoints` 4 项），`ui` 只在宿主桥 `/call` 暴露。

## 7. 安全

| 项 | 方案 |
|---|---|
| 网络 | 只监听 `127.0.0.1`；沿用宿主桥 Bearer token |
| 审计 | 每次调用写 `McpAuditEntry`：action、target、坐标、文本长度、observe 模式、耗时、结果；不记录文本内容 |
| 风险分级 | `tree` / `scroll` 放行；`click` / `type` / `key` / `drag` 放行并审计 |
| 危险控件 | 目标标识或可见文案命中 `删除 / Delete / 推送 / Push / 强制 / Force / 撤销 / Undo / 退出 / Quit / 关闭窗口 / Close` 时返回 `CONFIRM_REQUIRED`；`agents.json` `ui.allowDangerous=true` 或请求带 `confirm:"<target>"` 才执行 |
| 应用内确认 | 不代点确认层；点“取消/确认”必须由 Agent 显式再发一次 `ui.click` |
| 敏感值 | 节点值与增量沿用同一口径：密码框恒为空，输入框值默认不返回，`value` 截断；`patch` 由规范化节点生成，不额外带原文 |
| 开关 | `agents.json` `ui.enabled`（默认 true）、`ui.allowDangerous`（默认 false） |
| 限流 | 单请求最多 `ui.type` 8000 字符；连续动作串行，超时返回 `TIMEOUT`，不撤销已投递事件 |
| 捷径层 | `goto` / `terminal_send` 保持现状，不纳入 `ui` 的风险分级；严格单轨前先接线 `terminal.agentTerminalSend` |
| 焦点 | 只做进程内 `Focus()`；不调用 `Activate()`；不改变前台窗口句柄 |

## 8. 验收

- `ui.tree` 返回 `ComposerInput`；`ui.type "你好"` 后返回的 `diff.changed` 中 `ComposerInput.value == "你好"`。
- `ui.key Enter`（焦点在输入框）后 mock 回合启动，返回增量里有用户消息行；`observe:"none"` 的同一操作没有 `diff` 字段。
- `ui.click` 点右栏页签按钮后增量里页签 `selected` 状态变化；右键文件树行后增量 `added` 含菜单项与 `label`，再点中菜单项生效。
- `ui.scroll` 后增量里会话流 `scrollOffset` 变化；`ui.drag` 在 `ChatSplitter` 上改变中栏宽度，拖页签改变顺序。
- `ui.tree { since }` 返回的增量与上一条动作的 `rev` 连续；`waitMs + until` 在 mock 回合结束时一次请求返回，不产生轮询；`rev` 单调递增。
- `settled:false` 场景（流式输出中）在 `maxMs` 内返回，不挂起请求。
- `click` 与 `ui.click` 对同一控件产生一致的焦点与状态变化；旧 `click` 返回 `{ok, target}`。
- 前台窗口句柄在全部调用前后不变（`GetForegroundWindow` 对照）。
- 默认配置下点“删除会话”返回 `CONFIRM_REQUIRED`，打开 `allowDangerous` 后可执行。
- 源码扫描断言：`Services/Ui/*` 不出现 `Command.Execute(`、`SendAsync(`、`AutomationService.`、`SourceControlGateway`、`GoToTarget`、`TerminalSendTarget`、`AppSnapshotFactory`；只允许控件事件与树读取 API。
- `probe.ps1 shot ui-surface -Full`（2026-12-12 最终版复跑，`PROBE ui total=20 pass=20 fail=0`，exit 0，109 s；产物在 `artifacts\probe\ui-surface`，`probe.json` 同目录）：
  - `[UI] tree count=57 rev=1 composer=True`、`keys typeSeq=0 unstable=5`；
  - `[UI] not-interactive target=HistoryButton disabled-click=NOT_INTERACTIVE type-on-scroll=NOT_INTERACTIVE`；
  - `[UI] type settled=true valueLen=13`；`[UI] until-value timeout=false`；
  - `[UI] settled-false seen=True [#0:settled=False,ms=3034]`；
  - `[UI] enter settled=true added=5 changed=3 cancel=True appearMs=0 composerLen=0`；
  - `[UI] turn timeout=false rev=8 ms=91188`；`[UI] key settled=true`；
  - `[UI] click-tab settled=true focus=tab:1 tab1=True tab0=False back=tab:0`；
  - `[UI] scroll at=498,389 host=True before=2085.0 at=0.0 target=2085.0 atCounts={"added":24,"changed":2,"removed":0,"total":133} targetCounts={"added":5,"changed":2,"removed":31,"total":107} offsetChanged=True`（探针关闭 `AllowOffsetFallback`，位移只来自滚轮事件链）；
  - `[UI] since=1 rev=20 stale=false`；`[UI] drag settled=true restore=true moved=True`；
  - `[UI] drag-points settled=true restore=true moved=True`（不带 `target`，仅 `from/to`）；
  - `[UI] click-parity sync=True focused=True back=True`；`[UI] observe-none hasDiff=False`；
  - `[UI] right-click target=file:D:\SDK\COAX menuItems=7 clicked=True`；`[UI] confirm code=CONFIRM_REQUIRED`；
  - `[UI] confirm-at target+at=CONFIRM_REQUIRED at=CONFIRM_REQUIRED`（坐标点击的危险判定落在实际命中控件上）；
  - `[UI] foreground self=637345684 before=263194 after=263194 selfSeen=0`。
  断言原文见产物目录下 `71-ui.probe.txt`；`probe.json` 为同目录汇总。探针开头会把右栏（工作台 / 文件页签）与文件树铺好，复用的 evidence 目录不会因为保存的布局不同而改变断言口径。
- `probe.ps1 shot a11y -Full`（2026-12-12 复跑，产物 `artifacts\probe\a11y`，`PROBE a11y total=2 pass=2 fail=0`，18 s）：`ui-coverage main named=76 interactive=76 missing=0`、`ui-coverage settings named=122 interactive=122 missing=0`。
- `probe.ps1 shot all`：任一场景 `total=0` 或 `incomplete=true` 计入 `missing` 并以退出码 2 结束；`assert` 读到 `incomplete=true` 同样返回 2。空断言 / 畸形报告不再判绿（`ProbeSummaryTests` 覆盖空报告、无断言、红项）。
- `build.ps1 -Dev -Fast` 0 warning；`Coax.Desktop.Tests` 全量 210 项通过（含 `UiContractTests` / `CliSurfaceTests` / `CoaxIpcContractTests`，以及新增的 `MemoryGuardCompactTests`、`ProbeSummaryTests`）。`HibernationTests` 独立运行 2/2 通过，全量运行通过；它与 `MemoryGuardCompactTests` 同属 `hibernation-serial` 集合，断言落在托管堆下降 ≥6 MB、行释放与唤醒重载；进程专用字节只作记录（手动换页已删除）。

## 9. 实施顺序

1. `UiTreeReader` + `UiObserver`（快照 / 差分 / 静止判定）+ `ui.tree` 全量模式 + 命名覆盖率 CI（先覆盖输入框、主要按钮、页签）。
2. `ui.click` / `ui.type` / `ui.key`（窗口顶层）与 `observe` 四种模式，`click` 兼容别名，CLI 别名与 `docs/skills/coax-ui.md`。
3. `UiRevisionStore` + `since` + `waitMs/until` 单次等待。
4. 弹层枚举（`ContextMenu` / `MenuItem` / ComboBox 下拉）与弹层内点击。
5. `ui.scroll` / `ui.drag`（会话流、分栏、滚动条、页签重排）。
6. 审计与危险关卡；可选 `/mcp/ui` 视图。
7. 模板内非关键控件覆盖率补齐与剩余未命名清单收敛：当前 `missing=0` 由 `类型#序号` 兜底实现，本步把兜底标识收敛为稳定业务键；第 1 步的 CI 门禁只要求关键分组全覆盖，不以此步为前提。`terminal_send` 严格单轨评估。

第 2 步是首个可用里程碑：Agent 可“点开输入框 → 键入 → 回车”，并在同一次响应里看到输入框与消息行的变化。

## 10. 风险与回滚

- **并发变化**：回合流式追加会混进同一次增量；`rev` 与 `counts` 标明范围，超出上限 `truncated`，调用方再按 `since` 拉取。
- **几何抖动**：`bounds` 默认不进规范节点；需要时按 2 px 阈值过滤。
- **无稳定 id**：路径 id 在模板重建后表现为 removed + added；关键分组由命名覆盖率门禁兜底，模板内部兜底标识按 §9 第 7 步收敛。
- **静止判定**：只认布局 / 渲染空闲，不认业务完成；异步结果用 `waitMs + until`。动画完成不保证。
- **rev 环**：只保留最近 50 个版本，过旧返回 `staleRev:true` 与最新全量（`TARGET_NOT_FOUND` 才是标识失效）；环容量与节点数（400 上限）决定内存上界。
- **弹层枚举 API（已定案）**：Avalonia 12.1.4 公开 `TopLevel.OpenedPopups`；递归 `Popup.OpenedPopups` 取嵌套弹层，内容根为 `Popup.Child`（`TopLevel.GetTopLevel(child)` 即弹层顶层）。`UiTreeReader` 按此枚举 `main + ≤4 层弹层` 并去重输出 `topLevels`；独立 Popup 不可用时返回空列表，不抛错。
- **patch 实现**：`UiObserver.Patch` 把规范化节点渲染成一行一个的稳定行，按行集合求差并加 `+` / `-` 前缀，上限 60 行；不复用服务端 `TextDiff`。
- **指针捕获与拖拽**：分栏和滚动条依赖同一条指针序列；事件落在窗口而非控件时按坐标重新命中。
- **目标失效**：`ui.tree` 与动作之间界面变化导致标识消失，返回 `TARGET_NOT_FOUND` 并附最新候选。
- **禁用 / 隐藏控件**：直接返回 `NOT_INTERACTIVE`，不静默吞掉；隐藏控件不进快照，寻址失败按 `TARGET_NOT_FOUND`。
- **滚轮偏移兜底**：隐藏桌面有时不把合成滚轮路由到 `ScrollContentPresenter`，`UiInputSimulator.AllowOffsetFallback`（默认开）才直接写 `Offset`。`ui-surface` 探针显式关闭该兜底，并要求 `scrollOffset` 的位移来自事件链；产物里的 `offsetChanged=True` 即证明这一条。
- **坐标点击的危险判定**：`at` 命中后先归一到可交互祖先，再以该控件的 id / label 做 `CONFIRM_REQUIRED` 判定；`target + at` 不再复用被点名的安全目标。
- **输入法**：`ui.type` 只产生已提交文本，不模拟候选与预编辑；中文按整段提交。
- **模板重建**：同一标识在列表更新后可能指向新实例，动作只认当前树，不缓存控件引用。
- **兼容层形状**：`click` 的 `ok:false` 映射只覆盖“找不到 / 歧义”；参数缺失与桥不可用仍走错误码，旧脚本需要按原错误处理。
- **`terminal_send` 严格单轨**：会切换目标页签到前台，影响用户当前视图；上线前接好 `agentTerminalSend` 审批，并跑 `HostToolBridgeTerminalTests` 与终端探针。
- **双观察口径**：`ui.tree` 与 `snapshot` 字段不同，文档需标明各自用途，避免调用方混用。
- **回滚**：`ui` 是独立工具与独立文件；从 `ScriptTools` 与 `CoaxIpcContract` 删除 `ui` 即可关闭全部入口；`click` 保留旧实现即可回退兼容层。

## 11. 2026-12-12 复核整改

- 改动：`AccessibilityNames.Coverage` 的 Pass 2 注释与集合口径统一为「可见、`TemplatedParent == null`、`UiTreeReader.IsInteractive`」；
  a11y 探针输出 `excludeTemplated=True`；`UiTreeReader` 快照构建后按文档序对重复 id 确定性去重（保留第一个，其余 `#n` 后缀并标 `unstable`），
  `UiObserver.Index` 改用 `TryAdd` 不再覆盖，`DescribeEntry` 保持同一 id 顺序与 unstable 口径；新增 `UiTreeReader.MakeUnique` 纯函数单测。
- 取证：`probe.ps1 shot a11y -Full` 2/2（`artifacts\probe\a11y`）：`ui-coverage main named=76 interactive=76 generated=19 missing=0 excludeTemplated=True ok=True`、
  `ui-coverage settings named=122 interactive=122 generated=28 missing=0 excludeTemplated=True ok=True`；
  `probe.ps1 shot ui-surface -Full` 20/20（`artifacts\probe\ui-surface`）；`dotnet test` 210/210。
- 未验证：模板内部控件（`TemplatedParent != null`）仍不在 `Coverage` 集合，按 §5 / §9-7 保留为后续项；重复 id 去重仅单测覆盖，未构造真实重复 id 的宿主场景。
