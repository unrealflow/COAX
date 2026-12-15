# COAX 顶层页改为主面板路由（TODO / 自动化）

> 状态：已实现（P0–P4，2026-12-15）。build 0/0、相关单测 138 通过、`mainpanel` 15/15、`superagent` 16/16、
> `ui-surface` 20/20；designer+reviewer PASS。
> 范围：`desktop/Coax.Desktop` 的 TODO 页、自动化任务页、中栏与右栏布局。
> 参考：dsh Web GUI `packages/client/ui-layout` 的 `main` keyed slot 与 `ctx.layout.selectPanel(id)`。

## 1. 背景

当前 TODO 页与自动化任务页通过两层 `ContentControl` 覆盖「会话栏 + 右栏」。用户在真实界面中看到的是：

- 页面像一层遮罩压住 Chat 与右栏；
- 右侧栏仍保持打开状态，只是不可见；
- 两个页面可以同时打开，后声明的 TODO 页盖住自动化页，左栏点击自动化入口看起来没有反应；
- 页面盖住窗口的最小化 / 最大化 / 关闭按钮，只能先按 Esc 关闭页面再操作窗口。

dsh 桌面版的全局面板走主面板路由：`main` keyed slot 在 Conversation 与全局面板之间切换，右栏只在 Conversation 可见时占用 track，左栏保留，窗口 chrome 是独立层。用户提出 COAX 是否应改成同形态。

## 2. 现状证据（2026-12-15）

| 事实 | 证据 |
|---|---|
| 两个页面宿主都是覆盖层 | `Views/MainWindow.axaml:532-541`：`AutomationPageHost` / `TodoPageHost` 均为 `Grid.Column="1" ColumnSpan="3"`、`ZIndex="10"` |
| 左栏保留，右栏未关闭 | 宿主只覆盖列 1–3；`DetailsOpen` 不变，`DetailsFrame` 仍在列 3 挂载 |
| 页面可同时打开 | `OpenAutomation()` 只置 `AutomationPageOpen=true`；`OpenTodoPage()` 只置 `_state.TodoPageOpen=true`，互不关闭 |
| 后层盖前层 | 两个宿主同一 ZIndex，后声明的 `TodoPageHost` 绘制在上 |
| 窗口按钮被盖住 | `ChatHeader` / `DetailsFrame` 内的三钮都在覆盖层下方 |
| 打开页面只收起浮层 | `MainWindowViewModel.Overlays.cs:1317-1320` 与 `MainWindowViewModel.Todo.cs:87-89` 只清 `PaletteOpen` / `DetailsPickerOpen` |
| 右栏列宽仍参与布局 | `ApplyLayoutColumns` 只读 `DetailsOpen`，不知道顶层页状态；页面跨 3 列只是视觉遮盖 |

2026-12-15 隐藏桌面验证时复现：TODO 页打开时点击左栏「自动化任务」，自动化页实际打开但界面仍是 TODO，因为 `TodoPageHost` 在上层。

## 3. dsh 参考口径

| 维度 | dsh | COAX 现状 |
|---|---|---|
| 主区 | 根级 `main` keyed slot；`selectPanel(id)` 选择全局面板，`null` 回到 Conversation | 中栏 Conversation 与右栏同时存在，页面另起覆盖层 |
| 互斥 | 同一时刻只有一个 `main` 面板 | 两个页面宿主可同时可见 |
| 右栏 | `rightbar.session` 只在 Conversation 被选中时渲染；全局面板释放 track | 右栏保持打开，被覆盖 |
| 左栏 | 保留 | 保留 |
| 窗口 chrome | 独立 caption 行，覆盖所有主面板 | 标题区嵌在 ChatHeader / DetailsFrame，页面会盖住 |
| 页面宽度 | 占据 main 区域，右栏列宽归零 | 视觉跨 3 列，右栏列宽仍占位 |

dsh 的 `selectPanel` 是 root-scoped 选择，不改变当前 Session；右栏宽度偏好保留，返回 Conversation 后恢复。

## 4. 目标与非目标

### 目标

1. 同一时刻只有一个主面板：Conversation / TODO / 自动化任务。
2. 顶层页选中时右栏释放列宽，返回 Conversation 时恢复原宽度与页签状态。
3. 删除两个 `ZIndex` 覆盖层，页面只占会话列。
4. 顶层页可见窗口最小化 / 最大化 / 关闭按钮。
5. 左栏入口的 active 状态与主面板一致；再次点击同一入口返回 Conversation。
6. 会话跳转、打开文件、Super agent 入口等既有动作在顶层页打开时能正确回到 Conversation。

### 非目标

- 不重写 TODO 页与自动化页的内容布局；本轮只改路由外壳。
- 不改变 TODO 的持久化与自动驾驶调度。
- 不新增第二个右栏或新的全局面板注册表；先用显式枚举覆盖两个页面。
- 不改变左栏工作区切换语义。

## 5. 设计

### 5.1 路由状态

在 `MainWindowViewModel` 增加窗口级枚举：

```csharp
public enum MainPanel { Conversation, Todo, Automation }
```

- `MainPanel CurrentMainPanel`：唯一事实来源。
- `TodoPageOpen` / `AutomationPageOpen` 改为派生属性（`CurrentMainPanel == ...`），保留命令兼容。
- `ShowMainPanel(MainPanel panel)` 统一入口：
  - `Conversation`：关闭当前页面（调用页面 `ClosePage` / 停止刷新计时器），恢复 Chat。
  - `Todo`：打开当前工作区的 `TodoPage`，确保运行时就绪；关闭自动化页。
  - `Automation`：构建 / 刷新 `AutomationPage`；关闭 TODO 页。
- `ToggleTodoPage` / `ToggleAutomationPage` 走同一入口，避免两套开关。
- `MainPanel` 不写盘；重启回到 Conversation。

### 5.2 页面宿主

`MainWindow.axaml`：

- 删除 `AutomationPageHost`、`TodoPageHost` 两个覆盖层。
- 在中栏列（`Grid.Column="1"`）增加唯一 `MainPanelHost`：
  - `Conversation`：现有 Chat 栅格（ChatHeader / 会话流 / 变更条 / 输入卡）。
  - `Todo` / `Automation`：对应页面视图。
- 页面宿主不再 `ColumnSpan`，不再 `ZIndex`；同列互斥由 `IsVisible` 与 `CurrentMainPanel` 控制。
- Chat 子树隐藏但常驻，保留滚动位置、草稿、输入历史与终端状态。

### 5.3 列布局与右栏

不在打开页面时写 `DetailsOpen=false`，避免污染用户的右栏偏好。改为把「顶层页」作为布局入参：

```csharp
private readonly record struct LayoutDemand(
    double Width, bool SidebarCollapsed, bool DetailsOpen, bool DetailsMaximized, bool MainPanelActive);
```

- `MainPanelActive` 为 true 时，`LayoutMath.Resolve` 产出的 details 列宽为 0、center 吃掉剩余宽度、隐藏 `ChatSplitter` 与右栏拖拽手柄。
- `DetailsFrame.IsVisible` 绑定 `DetailsOpen && !MainPanelActive`。
- 右栏子树保持挂载（dsh 的 `width 0 keeps the subtree mounted` 同一规则），PTY / 工作台 / 文件树状态不丢。
- 返回 Conversation 时按原 `DetailsOpen` / `DetailsMaximized` / 宽度偏好恢复。

### 5.4 窗口标题区

顶层页需要独立的 caption 座位：

- 新增共享 `WindowCaptionButtons` 控件（最小化 / 最大化 / 关闭），供 ChatHeader、DetailsFrame、页面页头复用。
- 页面页头固定 42px 的标题条（与 `ExtendClientAreaTitleBarHeightHint=42` 对齐），右侧放三钮，左侧放页面标题或留空。
- 页面内容顶部留白改为 `42 + 22`，与自动化页 / TODO 页现有 `Margin="28,22,28,0"` 叠加。
- 页面打开后仍可拖动窗口：标题条空白区域标记为窗口拖动区。

### 5.5 交互与导航

| 动作 | 顶层页打开时的行为 |
|---|---|
| 点击同一入口 / Esc | 返回 Conversation |
| 点击另一顶层入口 | 直接切换到该页面 |
| 点击工作区 / 会话页签 | 返回 Conversation 并激活目标会话 |
| 打开文件 / 打开右栏页签 | 返回 Conversation，再按原逻辑打开右栏 |
| Super agent 入口 | 返回 Conversation 并切到 Super 表面 |
| TODO「会话」/ 回报链接 | 返回 Conversation 并跳到目标会话 |
| `Ctrl+Alt+B` / 右栏快捷键 | 返回 Conversation 后执行原命令 |
| 左栏 rail active | `TodoPageOpen` / `AutomationPageOpen` 派生自 `MainPanel`，保持高亮 |

导航类命令统一先调用 `ShowMainPanel(Conversation)`，避免页面覆盖后续右栏 / 会话动作。

### 5.6 工作区切换

- `MainPanel` 是窗口级选择；切换工作区时保持当前面板类型。
- TODO 页内容按新工作区重绑：`TodoPage` 属性读取当前 `_state.TodoPage`；新工作区没有实例时复用 `OpenTodoPage` 的按需创建路径。
- 自动化页跨工作区，不重建；刷新列表即可。
- 页面打开期间不得让后台工作区的 TODO 实例被冻结；沿用 `WorkspaceState.TodoPage` 生命周期。

### 5.7 可访问性与探针

- 每个页面宿主带 `AutomationProperties.AutomationId`：`mainPanel:todo` / `mainPanel:automation`。
- 新增探针场景（实现阶段补）：
  - 打开 TODO → 断言右栏列宽 0、`ChatSplitter` 隐藏、窗口三钮可见；
  - 点自动化 → 断言 TODO 不再可见、只有一个 `mainPanel:*` 可见；
  - 返回 Conversation → 右栏恢复原宽度与页签；
  - 1024 / 980 窄窗各跑一次。

## 6. 实施拆分

| 批次 | 内容 | 验收 |
|---|---|---|
| P0 | `MainPanel` 状态、互斥命令、删除两个覆盖层、页面宿主进中栏 | 页面切换互斥；只有一个主面板 |
| P1 | 布局入参加 `MainPanelActive`；右栏列宽 0、splitter 隐藏；子树保持挂载 | 右栏几何与恢复；终端 / 工作台状态不丢 |
| P2 | `WindowCaptionButtons` 复用与页面标题条；窗口拖动区 | 三钮可见可点；页面可拖动 |
| P3 | 导航动作统一回 Conversation；工作区切换重绑；rail active | 会话 / 文件 / 右栏 / Super 链接逐条回查 |
| P4 | 探针与截图证据；旧覆盖层相关代码 / 注释清理 | build 0/0 + 探针全绿 |

## 7. 验收证据

- `pwsh -File build.ps1 -Dev -Fast -NoKill`：0 warning / 0 error。
- 真实宿主（隐藏桌面）1440×900 截图：
  - TODO 页（右栏此前打开）→ 右栏消失、页面占满中栏、三钮可见；
  - 自动化页 → TODO 消失；
  - 返回 Conversation → 右栏恢复原宽度与页签。
- 布局树 / 列宽读数：`details=0`、`center=剩余宽度`、`splitter` 不可见。
- 窄窗 1024 / 980：页面不横向溢出，右栏不因页面打开而挤压中栏。
- 既有 `ui-surface` 探针与 TODO / 自动化页截图回归。

## 8. 风险

| 风险 | 缓解 |
|---|---|
| 右栏临时宽度 0 导致终端 / 工作台 resize 抖动 | 子树保持挂载；P1 前后对照终端帧耗与列宽事件 |
| 页面标题条与右栏页签条抢顶部 42px | caption 座位只出现在页面中栏；右栏隐藏 |
| `DetailsOpen` 偏好被误写 | 布局入参新增 `MainPanelActive`，不改 `DetailsOpen` |
| 页面打开时后台会话流停止渲染 | Chat 子树常驻、仅 `IsVisible=false`；不冻结 SessionRuntime |
| 工作区切换时 TODO 页绑到旧 state | `TodoPage` 属性读当前 `_state`；切工作区后强制刷新 |
| 快捷键在页面打开时行为不清 | 导航类命令统一先回 Conversation，再执行原逻辑 |

## 9. 已确认口径

1. 顶层页打开时右栏：释放列宽（0）、保留状态、返回恢复。已实现，`mainpanel` MP1/MP3 有列宽与页签读数。
2. 切工作区时 TODO 页：保持页面、内容按新工作区重绑。已实现，`mainpanel` MP10/MP11 有新旧 state 页面实例与可见性读数。
3. 页面标题条：42px 标题条 + 右侧三钮。已实现，`mainpanel` MP6 有几何与按钮命中读数。
