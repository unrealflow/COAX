# 2026-12-11 COAX UI 远程操作面（Agent 替代用户）

> 状态：待实现（方案已定，代码未动）。
> 目标：用一个本机 HTTP Server，把界面上用户能做的操作暴露给 Agent；Agent 通过 HTTP 请求完成同样的操作。
> 形态判断：主形态走非 MCP 的 `POST /call`（复用现有宿主桥）；另提供可选的 MCP 视图，但**不自动注入**到任何 agent 会话。

## 1. 现状盘点

| 载体 | 已有能力 | 位置 |
|---|---|---|
| `HostToolBridge` | loopback HTTP + Bearer token + `POST /call`；清单 `~/.chatacp/host-bridge.json`（冲突时退到 `host-bridge.coax.json`）；`/health` 返回工具清单 | `Services/HostToolBridge.cs` |
| 宿主桥工具 | 文件目录 / 搜索 / 诊断（8）、终端（14）、`worktree`、`tab profile`、`automations`（只读）、`artifacts`、`goto`、`snapshot`、`click` | 同上，`ToolNames` |
| `McpBridge` | 桌面侧管道分发；`Coax.AcpHost` 暴露 `/mcp/tools`、`/mcp/context`、`/mcp/wci`、`/mcp/workers`，同一 Bearer token | `Services/McpBridge.cs`、`Coax.AcpHost/McpRelay.cs` |
| `CoaxCli` | CLI 包装宿主桥，`--json` 输出；别名表 | `Services/CoaxCli.cs` |
| 契约测试 | `HostToolBridge.ToolNames` 必须等于 `CoaxIpcContract.ToolNames` | `CliSurfaceTests`、`CoaxIpcContractTests` |

界面侧：`ViewModels` 下共 309 个 `[RelayCommand]`（本会话 grep 计数），覆盖会话、工作区、文件树、文件查看器、源代码管理、自动化、工作台、设置、检查器、历史窗口。主窗口还有手写 `AsyncRelayCommand`（`NewSessionCommand`、`RestartCommand`、`ExportCommand`、`RefreshHistoryCommand`、`SendCommand`、`SendWorkerCommand`）。

缺口：宿主桥只覆盖「文件 + 终端 + 少量导航」，会话发送、源代码管理、自动化增删改、设置等界面操作都没有远程入口。

## 2. 架构：一个 Server，两种视图

```
Agent ──HTTP──► 127.0.0.1:<port> /call {name:"ui", arguments:{action, params}}
                    │
                    ▼
              HostToolBridge.DispatchAsync   （鉴权 / 白名单 / 审计）
                    │
                    ▼
              UiActionRouter（窗口线程排队）
                    │
        ┌───────────┴───────────┐
        ▼                       ▼
   专用动作处理器            ICommand 兜底
   (session.send …)          (toggleSidebar …)
```

- 复用 `HostToolBridge`：不新开端口、不新增 token、不新增清单文件。`/call` 的 `name` 用 `ui`，`arguments` 为 `{action, ...params}`。
- `ui` 加入 `HostToolBridge.ScriptTools` 与 `CoaxIpcContract.Tools`，通过现有契约测试。
- 所有动作在窗口线程执行（`UiScheduler.Post` / `InvokeAsync`），不抢前台焦点，不阻塞桥线程读循环。

### 2.1 可选 MCP 视图（不自动注入）

- `Coax.AcpHost` 增加 `/mcp/ui` 路由，桌面侧 `McpBridge` 增加 `ui` 端点；MCP 工具只暴露一个 `ui`（`tools/list` 一项，`inputSchema` 为 `{action, ...params}`）。
- `Endpoints` 从 4 项变 5 项，`/health` 同时列出 `mcpUi: true`。
- **不注入**：`ViewModels/MainWindowViewModel.Agent.cs` 的 `WantedMcpNames` 不返回 `chatacp-ui`；`server/.../AgentManager.BuildSessionMcpServers` 不注入；`Services/McpToolSurface.cs` 的 `FilterServers` 不返回它。
- 发现方式：`~/.chatacp/mcp.json` 清单（url / token / endpoints）与仓库内 `docs/skills/coax-ui.md` 示例；agent 需要时自行添加 MCP 条目或直接 `curl`。
- 运行开关：`agents.json` 的 `ui.mcpView`（默认 true 只表示端点存在；注入始终需要手动配置）。

### 2.2 动作契约

新文件 `Services/Contracts/UiActionContract.cs`：

```csharp
public sealed record UiActionSpec(
    string Name,      // domain.verb，例如 session.send
    UiRisk Risk,      // read | write | danger
    bool Synchronous, // 是否等待界面操作完成后再应答
    string Summary);

public static class UiActions
{
    public static IReadOnlyList<UiActionSpec> All { get; }  // 静态清单，供 ui.matrix 与文档生成
    public const string SessionSend = "session.send";
    // …
}
```

- 动作名固定 `domain.verb`，domain 取 `app / session / composer / workspace / file / scm / change / terminal / automation / worker / layout / history`。
- `read` 直接放行；`write` 放行并审计；`danger` 默认拒绝，返回 `CONFIRM_REQUIRED`，除非 `agents.json` `ui.allowDangerous=true` 或请求带 `confirm:"<action>"`。

### 2.3 通用兜底 `ui.command`

```
{ "action": "ui.command", "vm": "main", "command": "ToggleSidebar", "argument": null }
```

- 只接受**无参**或**单个标量参数**的命令；行对象类参数（`FileTreeNode`、`SessionListItem`）走专用动作。
- 命令查找表在 `UiActionRouter` 构造时显式注册，避免 NativeAOT 下运行时反射裁剪。注册方式：每个 ViewModel 提供 `RegisterUiCommands(UiCommandSink sink)`，内部用 `sink.Add("ToggleSidebar", ToggleSidebarCommand)`。
- `CanExecute` 为 false 时返回 `NOT_EXECUTABLE`，不抛异常。

## 3. 动作清单与分批

### P0 会话与输入（首批）

| 动作 | 参数 | 对应界面入口 |
|---|---|---|
| `session.new` | `title?` | `NewSessionCommand` / Ctrl+N |
| `session.send` | `text`, `images?: [{mimeType,data}]`, `autoContinue?`, `sessionId?` | 输入栏发送 |
| `session.stop` | `sessionId?` | 停止键 / `CancelAsync` |
| `session.select` | `sessionId` | 侧栏会话项 / `goto kind=session` |
| `session.list` | `limit?`, `cursor?` | 会话历史窗口 |
| `session.rename` | `sessionId`, `title` | 历史项重命名 |
| `session.delete` | `sessionId` | 历史项删除（danger） |
| `session.pin` | `sessionId`, `pinned` | 历史项置顶 |
| `session.export` | `sessionId?`, `includeThoughts?` | 导出按钮 |
| `session.loadEarlier` | `count?` | 「显示更早」 |
| `session.setModel` | `model` | 模型选择 |
| `session.setAgent` | `agent` | agent 选择 |
| `session.toggleGoal` | `goalId?` | Goal 开关 |
| `composer.setDraft` | `text` | 输入框 |
| `composer.attachImage` | `mimeType`, `data(base64)` | 附件按钮 / 粘贴 |
| `settings.autoContinue` | `enabled` | 设置开关 |

### P1 文件、查看器与源代码管理

| 动作 | 参数 | 备注 |
|---|---|---|
| `filetree.refresh` / `expand` / `collapseAll` | `path?` | |
| `filetree.newFile` / `newFolder` / `rename` / `delete` | `path`, `name?` | 删除为 danger |
| `viewer.save` / `revert` / `close` / `closeAll` | `path?` | 保存走现有编辑器写盘 |
| `scm.refresh` | — | |
| `scm.stage` / `unstage` | `path?` | 单文件或全部 |
| `scm.commit` | `message`, `amend?`, `all?` | |
| `scm.push` / `pull` / `fetch` / `sync` | — | 推送为 danger |
| `scm.checkout` / `createBranch` / `renameBranch` / `deleteBranch` | `name` | |
| `scm.stash` / `stashPop` / `stashApply` | — | |
| `change.keepAll` / `undoAll` / `keep` / `undo` / `showDiff` | `path?` | 撤销为 danger |
| `change.acceptHunk` / `unacceptHunk` / `revertHunk` | `path`, `hunkIndex` | |

### P2 自动化、工作台、设置与布局

| 动作 | 参数 |
|---|---|
| `automation.list` / `upsert` / `delete` / `toggle` / `fireNow` | 作业字段同 `CronJob` |
| `automation.runValidation` / `pushFeishu` | 复用 `AutomationService` |
| `worker.create` / `send` / `stop` / `list` / `export` | worker 面板 |
| `layout.toggleSidebar` / `toggleDetails` / `openTab` / `closeTab` / `splitTab` / `maximizeTab` | 右栏页签 |
| `app.setTheme` / `app.setFont` / `app.setMotion` | 设置页 |
| `history.open` / `loadMore` / `toggleShortcuts` | 历史窗口 |

### 保留的现有工具

`list_dir`、`create_directory`、`file_search`、`grep_search`、`get_errors`、`terminal_*`、`worktree`、`tab`、`automations`（只读）、`artifacts`、`goto`、`snapshot`、`click` 全部保留；新动作与它们语义重叠时以 `ui.*` 为准，旧名保持兼容。

## 4. 覆盖率与自检 `ui.matrix`

返回：

```json
{
  "commands": [{ "vm": "main", "name": "ToggleSidebar", "mapped": true, "action": "layout.toggleSidebar" }],
  "actions": [{ "name": "session.send", "risk": "write", "implemented": true }],
  "coverage": { "mapped": 42, "commands": 309, "p0": "16/16", "p1": "22/24", "p2": "8/30" },
  "unmapped": ["…"]
}
```

- 命令清单在构建时由 `UiCommandCatalog` 维护（与 `[RelayCommand]` 同步，缺项由 CI 测试对比 `ViewModels` 源码里的标记数与清单条目数）。
- 验收标准：P0 100%；P1 100%；P2 ≥ 90%，剩余项逐条写明「纯视觉 / 不可远程 / 默认危险关闭」。
- 该动作也是 Agent 的发现入口：先 `ui.matrix`，再按动作名调用。

## 5. 安全

| 项 | 方案 |
|---|---|
| 网络 | 只监听 `127.0.0.1`；沿用 `FreePort` 与 Bearer token |
| 鉴权 | 复用 `host-bridge.json` 的 token；不新增凭据 |
| 风险分级 | `read` 放行；`write` 放行并审计；`danger` 默认 `CONFIRM_REQUIRED` |
| 危险动作 | `session.delete`、`filetree.delete`、`scm.push`、`scm.deleteBranch`、`change.undoAll`、`worker.stop` |
| 开关 | `agents.json` `ui.allowDangerous`（默认 false）、`ui.enabled`（默认 true） |
| 审计 | 每次调用写 `McpAuditEntry` → `.wci/host/mcp-audit.jsonl`，参数只记键与体积 |
| 并发 | 窗口线程串行；同步动作带 30 s 超时，超时返回 `TIMEOUT`，不取消底层操作 |
| 焦点 | 不激活窗口、不抢前台；`click` 仅在隐藏桌面或当前窗口内生效 |

## 6. 落点文件

| 文件 | 改动 |
|---|---|
| `Services/HostToolBridge.cs` | `ScriptTools` 加 `ui`；`DispatchAsync` case `ui` → `UiActionRouter.DispatchAsync` |
| `Services/Ui/UiActionRouter.cs` | 新：动作注册、窗口线程排队、风险校验、审计 |
| `Services/Contracts/UiActionContract.cs` | 新：动作清单与风险枚举 |
| `Services/Contracts/CoaxIpcContract.cs` | `Tools.Ui = "ui"`，加入 `ToolNames` |
| `Services/CoaxCli.cs` | 新命令 `coax ui <action> [--json '{...}']` |
| `Services/McpBridge.cs` | `Endpoints` 加 `/mcp/ui`；`ui` 端点复用同一 router |
| `Coax.AcpHost/McpRelay.cs` | `/health` 的 endpoints 列表加 `/mcp/ui` |
| `ViewModels/MainWindowViewModel*.cs` | 各 VM 的 `RegisterUiCommands`；`session.send` 接 `SendTextAsync` / `SessionController.SendAsync` |
| `ViewModels/MainWindowViewModel.Agent.cs` | `WantedMcpNames` 不返回 `chatacp-ui` |
| `server/.../AgentManager.cs` | 不注入 `chatacp-ui` |
| `docs/skills/coax-ui.md` | 新：给 agent 的 curl / MCP 接入示例 |
| `Coax.Desktop.Tests` | 契约测试、风险分级、未映射清单 |

## 7. 实施顺序

1. `ui` 工具 + `UiActionRouter` 骨架 + `ui.matrix`（先只读，覆盖已注册命令）。
2. P0 会话动作与 `session.send` 端到端。
3. `CoaxCli ui` 与 `docs/skills/coax-ui.md`。
4. `/mcp/ui` 视图（不注入）+ `/health` 更新。
5. P1 文件与 SCM。
6. P2 自动化、工作台、设置、布局；覆盖率补齐。

每步构建一次；第 2 步是首个可用里程碑。

## 8. 验收

- `curl -H "Authorization: Bearer <token>" -d '{"name":"ui","arguments":{"action":"ui.matrix"}}' http://127.0.0.1:<port>/call` 返回覆盖率。
- `session.send` 后会话流出现用户消息并完成一轮；`session.stop` 能中断。
- `scm.stage` / `scm.commit` 在 mock 仓库产生真实 git 状态变化。
- `danger` 动作在默认配置下返回 `CONFIRM_REQUIRED`，开关打开后可执行。
- `build.ps1 -Dev -Fast` 0 warning；契约测试通过；折叠探针不回归。
- 新会话的 `mcpServers` 中不含 `chatacp-ui`（server 侧 `McpInjectionTests` 覆盖）。

## 9. 风险与回滚

- **AOT 反射**：命令注册走显式表，不用运行时反射扫描属性。
- **动作膨胀**：以 `ui.matrix` 为准分期；未实现动作返回 `NOT_IMPLEMENTED` 并给出替代动作名。
- **并发与 UI 线程**：所有动作 `Post` 到窗口线程；同步等待只在请求线程，不阻塞 UI。
- **语义重叠**：旧宿主工具保持不变，`ui.*` 是新命名空间，两者可并存。
- **回滚**：`ui` 工具与独立文件为主，删除 `ScriptTools` 中的 `ui` 即关闭整个面向 agent 的入口。
