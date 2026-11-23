# Coax agent 终端可见性与可控性设计（2026-11-20）

目标：agent 调用的终端命令对用户可见、可中止；用户自己终端里的内容对 agent 可见。

本文只给设计，不含实现。四个决策点在文末第 9 节，需要你选定后再排实现。

---

## 1. 目标与验收口径

| 编号 | 能力 | 验收口径（真实窗口 + 真实 agent） |
| --- | --- | --- |
| G1 | 用户能看到 agent 命令的执行过程 | 命令跑到一半时，界面上有它的条目，状态为运行中，能看到持续增长的最新输出与已用时 |
| G2 | 用户能中止 agent 命令 | 点「停止」后进程树被终止，条目状态变「已中止」并保留已产出的输出；agent 收到的工具结果里带中止标记 |
| G3 | 用户能看到命令的最终结果 | 完成后条目保留退出码与完整输出（受上限截断），直到用户清除 |
| G4 | agent 能看到用户的终端 | agent 有一次工具调用能取到指定/当前终端页签的文本快照；调用本身在会话流里可见 |
| G5 | 不改动现有隔离 | `terminal/create` 仍然不落到用户页签；用户页签的开合、标题、当前页不受 agent 影响 |

非目标：

- 不让 agent 直接往用户终端敲命令（`terminal_send`）。这会改变「用户终端归用户」的边界，单列决策点。
- 不做终端录制与回放。
- 不改 Windows Terminal 侧任何东西。

---

## 2. 现状（代码证据）

### 2.1 agent 的两条终端路径

| 入口 | 实现 | 输出去向 | 用户可见性 |
| --- | --- | --- | --- |
| `run_terminal` | `Services/HostToolBridge.cs:362` `RunTerminalAsync`：`Process` + `CreateNoWindow=true` + 重定向，`ReadToEndAsync` 一次性收完 | 返回 JSON `{command, cwd, exitCode, timedOut, stdout, stderr}` 给 agent | 无。只有 agent 回传工具结果后，会话流里的工具行才有「输出」段 |
| `terminal_create` 等五件套 | `Coax.Acp/GrokTerminalBridge.cs:130` 内部 `Terminal`：`Process` + `StringBuilder _buffer`（默认 1 MB 环形，`Append` 在 216 行） | agent 轮询 `terminal/output`、`terminal/wait_for_exit` | 无 |

关键点：

- 两条路径都不创建 `TerminalViewModel`，不碰 ConPTY，不碰 `VtScreen`。
- `GrokTerminalBridge` 由 `Coax.Acp/GrokSession.cs:146` 按会话创建，`TerminalBridgeEnabled` 默认 true（`GrokSession.cs:48`）。
- `run_terminal` 的超时默认 120 秒（`HostToolBridge.cs:22` `DefaultTimeoutMs`），超时走 `Kill(true)` 并返回 `timedOut:true`。
- `run_terminal` 的输出目前**没有字节上限**：`ReadToEndAsync` 会把整段 stdout 读进内存，一条刷屏命令就能顶到几百 MB。

### 2.2 用户的可视终端

- `Views/MainWindow.axaml:1082` `<Panel x:Name="TerminalPaneHosts" Margin="10,8" />` 承载 `views:TerminalPanel`（模板见同文件 :24）。
- `ViewModels/TerminalViewModel.cs:52` 持有 `VtScreen _screen`（120×30）、`Lines`、`PlainText`（152 行，把渲染行拼成纯文本）、`SendRaw`（137 行）。
- `TerminalHost`（`Services/TerminalHost.cs:15`）是 ConPTY 宿主：`SendAsync`（161）、`Exited` 事件、`ChildPid`。shell 以 `-NoLogo -NoProfile -NoExit` 启动（53 行）。
- 页签模型 `DetailsTabs.cs:21` `TerminalTabRow { Id, Title, Terminal }`，页签只由 `MainWindowViewModel.NewTerminalTab()`（2024 行）创建。

### 2.3 缺口

| 缺口 | 证据 |
| --- | --- |
| agent 终端无 UI 投影 | `Terminals` 集合的写入点只有 `NewTerminalTab`；`GrokTerminalBridge._terminals` 是独立字典 |
| 无中止入口 | `GrokTerminalBridge.Terminal.Kill()`（267 行）只由 agent 的 `terminal/kill` 调用；`run_terminal` 的取消令牌来自 HTTP 请求，UI 拿不到 |
| 用户终端对 agent 不可见 | 宿主工具白名单固定 13 项（`HostToolBridge.cs:24-30`），无读取终端项；`TerminalViewModel.PlainText` 只给本地渲染用 |
| 无命令级结构化历史 | 全仓检索 `133`、`ShellContext`、`RecentCommand`、`CommandHistory` 均为空；shell 以 `-NoProfile` 启动，也不会装集成脚本 |

---

## 3. 总体方案

一句话：**加一层与页签无关的「agent 终端注册表」，两条终端路径都往里报事件；UI 从注册表读，agent 从工具读。**

```
HostToolBridge.run_terminal ─┐
                             ├─► AgentTerminals（注册表，UI 线程投影）
GrokTerminalBridge.Terminal ─┘      │
                                    ├─► 终端面板「Agent 运行」条（可见 / 停止 / 输出）
                                    └─► 页头运行计数 chip

TerminalViewModel（用户页签） ─► terminal_snapshot 工具 ─► agent
```

注册表是窗口级单例：worker 会话里的终端调用同样能在主窗口看到。

---

## 4. 数据模型与服务

### 4.1 条目

```csharp
public enum AgentTerminalState { Running, Exited, Failed, Killed, TimedOut }

public sealed partial class AgentTerminalEntry : ObservableObject
{
    public required string Id { get; init; }          // "run-3" / "acp-1"，与 ACP 的 term-N 区分
    public required string Origin { get; init; }      // "run_terminal" | "terminal_create"
    public required string Command { get; init; }
    public required string Cwd { get; init; }
    public required DateTimeOffset StartedAt { get; init; }

    public AgentTerminalState State { get; set; }
    public int? ExitCode { get; set; }
    public string OutputTail { get; set; }            // 最近 64 KB，UI 直接绑
    public long OutputBytes { get; set; }
    public bool OutputTruncated { get; set; }
    public TimeSpan Elapsed { get; set; }             // 运行时按 1 s 刷新
}
```

### 4.2 `Services/AgentTerminals.cs`

| 成员 | 语义 |
| --- | --- |
| `ObservableCollection<AgentTerminalEntry> Entries` | 只增不改序，最新在前 |
| `Begin(origin, command, cwd, Action<AgentTerminalEntry>?) -> Handle` | 建条目，返回句柄（内含 `CancellationTokenSource` 与停止回调） |
| `Append(handle, text)` | 追加输出；合并 100 ms / 4 KB 批量投 UI |
| `Complete(handle, exitCode, timedOut)` | 落状态与退出码 |
| `Stop(id)` | 触发该条目的停止回调（杀进程树），状态置 `Killed` |
| `RunningCount` | 供页头 chip 绑定 |
| `ClearCompleted()` | 清除已完成条目 |

约束：

- 所有 UI 侧变更走与 `TerminalViewModel` 相同的 `Action<Action> post` 封送，不直接跨线程改集合。
- 每进程最多 200 条；总量 2 MB tail；超限先丢最早的已完成条目。
- `OutputTail` 截断时保留尾部（用户关心结尾），标 `OutputTruncated=true`。

---

## 5. 采集点

### 5.1 `run_terminal`（`HostToolBridge.RunTerminalAsync`）

改动：

1. 由 `ReadToEndAsync` 改为 `OutputDataReceived` / `ErrorDataReceived` 逐行：stdout 与 stderr 各进一个 `StringBuilder`（保持返回 JSON 的字段语义），同时 `registry.Append`。
2. 每条命令增加字节上限 1 MB（新增常量），超出停止收集并把 `"truncated": true` 加进返回 JSON。这条顺带修掉现在无上限的隐患。
3. 注册停止回调：`cts.Cancel()`；`OperationCanceledException` 分支沿用现有 `Kill(true)`，返回 `exitCode=-1`，并新增 `"killed": true`。
4. 返回结构保持向后兼容：只新增 `killed` / `truncated` 两个可选字段。

### 5.2 `terminal_create`（`GrokTerminalBridge`）

改动：

1. `Terminal` 构造时接 `AgentTerminals?` 与 origin；`Append(string? line)`（216 行）里追加 `registry.Append`。
2. 进程退出时 `registry.Complete(exitCode)`；`Kill()`（267 行）里 `registry` 标记 `Killed`。
3. `terminal/release` 只释放桥内资源，注册表条目保留（用户还要看结果）。
4. `GrokSession` 增加可选参数 `AgentTerminals?`，默认 null 时行为与现在完全一致。

---

## 6. 中止链路

```
用户点「停止」
  → AgentTerminals.Stop(id)
  → entry.Handle.Stop()
      ├─ run_terminal：cts.Cancel() → 现有 Kill(true) 分支
      └─ terminal_create：Terminal.Kill()（267 行，已 Kill(entireProcessTree:true)）
  → 条目 State=Killed，保留 OutputTail
  → 该命令的工具调用返回 agent 一个带 killed 标记的结果
```

agent 侧不需要新协议：`terminal/kill` 本来就是 ACP 的既有方法，用户按钮复用它背后的同一个 `Kill()`。`run_terminal` 的中止对 agent 表现为一次正常的失败/取消结果。

---

## 7. UI

### 7.1 位置

终端面板顶部，`TerminalPaneHosts`（`MainWindow.axaml:1082`）之前插入一条 `Border`，DataContext 是主窗口 VM（不是 `TerminalViewModel`，因为终端面板的 DataContext 已被占用）。

### 7.2 形态

收起态（默认，高度 32）：

```
⚡ 2 个 agent 命令运行中 · 最近 git status            ▾
```

展开态（最高 220，可滚动）：

```
⚡ agent 运行 (2)                                    清除已完成  ▴
● git status                        运行 00:12        [停止]
● npm run build:watch               运行 03:41        [停止]
✓ powershell -c Get-Date            退出 0  00:01
✕ rg --files /                        已中止  00:04
```

- 点击条目行展开输出抽屉：等宽字体、最近 200 行、只读可复制、自动滚到底。
- 状态色沿用现有语义色：运行 `CoaxAccent`、成功 `CoaxOk`、失败/中止 `CoaxDanger`、超时 `CoaxWarn`。
- 没有条目时不渲染这条（不占高度）。
- 页头 chip：`RunningCount > 0` 时显示「⚡ N」，点击切到右栏终端页签并展开本条。

### 7.3 与工具行的关系

工具行保持不变：它显示的是 agent 视角的「输入 / 输出」。新条带解决的是「agent 还没回传、或命令正在跑」这段时间的可见性。两者不互相替代。

---

## 8. agent 可见用户终端

### 8.1 G4：`terminal_snapshot`（P3，建议先做）

新增宿主工具，加入白名单（`HostToolBridge.cs:27` `TerminalTools`）：

```
入参  { "tabId": "可选，缺省用当前页签", "maxLines": 200, "includeScrollback": true }
出参  { "tabId", "title", "cwd", "cols", "rows", "state": "running|exited",
        "text": "...", "truncated": false }
```

实现：

- 取 `TerminalTabRow.Terminal`，优先 `PlainText`（`TerminalViewModel.cs:152`）；`includeScrollback=false` 时只用 `_screen.Render()` 的当前视口。
- `TerminalHost` 不运行时返回 `state:"exited"` 与空文本，不抛错。
- 单次上限 20 000 字符（比会话流的 400 000 更保守，避免一次读屏把上下文顶满）。
- `HostToolBridge` 构造时注入 `Func<string?, (string title, string cwd, string text)> readTerminal`，由 `MainWindowViewModel` 提供；桥不直接引用 UI 类型。

每次调用在会话流里自然产生一条工具行，用户能看到「agent 读了终端」。

### 8.2 G5 之外的边界

- 只读文本，不读光标、颜色、选中区。
- 不读其他工作区的终端（多工作区各有一份 `Terminals`），除非后续明确要跨工作区。
- 不缓存历史快照，每次调用现读。

### 8.3 `terminal_history`（P4，需要 OSC 133）

结构化获取「用户跑了什么、退出码多少、输出是哪几行」，需要 shell 侧配合：

- 现在 shell 以 `-NoLogo -NoProfile -NoExit` 启动（`TerminalHost.cs:53`），不会加载集成脚本。
- 方案：启动后由 `TerminalHost.SendAsync` 注入一段包装脚本，重定义 `prompt`，在每次命令结束时输出 `ESC ] 133 ; D ; <exit> BEL`，并在提示符起始输出 `133;A`；命令文本用 `PSReadLine` 的 `AddToHistoryHandler` 或 `133;E` 补。
- 需要实测 PowerShell 7 与 5.1 的差异：`$?` 在 prompt 时刻的可用性、`$LASTEXITCODE` 对原生命令、包装后 `prompt` 的用户自定义是否被覆盖。
- 解析点：`TerminalViewModel` 的 `_screen.Feed(raw)`（67-70 行）前面加一层 OSC 嗅探，命中后不喂屏、只记事件。

因为涉及改用户 shell 的启动行为，单独一期，且默认关闭。

---

## 9. 需要你定的四个决策点

| 编号 | 决策 | 建议 |
| --- | --- | --- |
| 1 | 条带放哪：终端面板顶部 / 右栏新增「运行」页签 / 会话流内联 | 终端面板顶部（零新页签、与「进程在哪」的直觉一致） |
| 2 | `terminal_snapshot` 默认开还是默认关 | 默认开，设置里给「agent 可读取当前终端」开关与说明；`terminal_send` 不做 |
| 3 | `run_terminal` 输出上限设多少 | 1 MB，超出截断并在 JSON 里标 `truncated` |
| 4 | OSC 133 命令历史是否排期 | 排到 P4，默认关闭，先在 PowerShell 7 上实测再决定 |

---

## 10. 实施计划

| 阶段 | 内容 | 依赖 | 可独立回退 |
| --- | --- | --- | --- |
| P1 | `AgentTerminals` 注册表 + `run_terminal` 流式与 1 MB 上限 + 条带 UI + 停止按钮 + 页头 chip | 无 | 是（去掉条带即回到现状，注册表无副作用） |
| P2 | `GrokTerminalBridge` 报事件，`terminal_*` 也进条带 | P1 | 是（`AgentTerminals` 传 null 即旧行为） |
| P3 | `terminal_snapshot` 工具 + 设置开关 | P1 | 是（从白名单移除即消失） |
| P4 | OSC 133 注入与解析、`terminal_history` | P3 | 是（默认关闭） |

每阶段结束都跑一次零配额取证（113 张基线不得回退）。

---

## 11. 验证方案

### 11.1 新增取证场景（`AutomationService`）

| 场景 | 截图 | 断言 |
| --- | --- | --- |
| 51-agent-terminal-running | `51-agent-terminal-running.png` | 条带可见、状态为运行中、输出非空、停止按钮可点 |
| 51b-agent-terminal-stopped | `51b-agent-terminal-stopped.png` | 点击后状态为已中止、进程已退出、输出保留 |
| 51c-agent-terminal-done | `51c-agent-terminal-done.png` | 完成后退出码与输出保留，「清除已完成」可用 |
| 51d-terminal-snapshot | `51d-terminal-snapshot.png` | 工具行标题为 `terminal_snapshot`，输出段含终端文本 |

配套探针 `51-agent-terminals.probe.txt`：条目数、各条状态、累计字节、被停止条目的退出码。

### 11.2 单元与回归

- 注册表：上限淘汰顺序、批量合并不丢行、`Stop` 后的状态迁移。
- `run_terminal`：stdout / stderr 分流与 JSON 字段与改动前逐字段一致（除新增的可选字段）；1 MB 截断标记正确。
- `GrokTerminalBridge`：`Append` / `Kill` / `Release` 的事件顺序，沿用 `Coax.Spike r2` 那套对照写法。
- 现有 113 张截图逐张无回退。

### 11.3 手工验证（不可省）

真实 agent + 真实 `pwsh`：跑一条 30 秒的命令，确认条带实时刷新、点停止后进程消失（任务管理器核对 `ChildPid`）、agent 的下一条消息里知道命令被中止。

---

## 12. 风险与取舍

| 风险 | 说明 | 处理 |
| --- | --- | --- |
| 隐私 | `terminal_snapshot` 会把用户终端内容送进模型上下文 | 默认开关可关；每次调用在会话流可见；单次 20 000 字符上限；不缓存 |
| 输出洪泛 | `while(1)` 类命令会顶满内存 | 注册表 2 MB 总量 + 每命令 1 MB 上限；UI 批量合并 |
| 停止不彻底 | `Kill(entireProcessTree:true)` 覆盖子进程，但脱离进程树的守护进程收不到 | 条带显示「已中止」，不承诺无残留；后续可用 Job Object 收紧 |
| 行为变化 | `run_terminal` 从整体读取改为逐行，行序与编码边界可能变化 | 保留 `StandardOutputEncoding=UTF8`；JSON 字段不变；用同一命令对照前后输出 |
| 多工作区 | 注册表是窗口级，切工作区时条目仍在，可能让用户困惑 | 条目记录工作区名；切走时条带保留但标注来源工作区 |

---

## 13. 附：与产品现状的对照

| 产品 | 对应能力 | 差异 |
| --- | --- | --- |
| Windows Terminal | 无外部可见的 agent 终端概念 | 不适用 |
| Intelligent Terminal | agent 状态栏 + 会话钩子，命令注入需用户确认 | 它是 ACP 客户端内建 agent；Coax 是把 agent 的终端调用投影成可观测条目 |
| VS Code | 任务/终端「运行中」列表 + 停止按钮 | Coax 的条带是同一交互的最小形态 |
