# Coax UI 远程操作面（`ui` 工具）

> 对应设计：`docs/design/done/2026-12-11-coax-ui-remote-surface.md`。
> 只提供用户操作模拟：点击、文本输入、按键、滚动、拖拽。不执行命令、不调服务、不写 ViewModel 属性。

## 1. 接入

宿主桥清单位置：`~/.chatacp/host-bridge.json`（`url` + `token`）。

```powershell
$cfg = Get-Content -Raw "$HOME\.chatacp\host-bridge.json" | ConvertFrom-Json
$body = @{ name = "ui"; arguments = @{ action = "ui.tree"; interactiveOnly = $true } } | ConvertTo-Json -Depth 6
Invoke-RestMethod -Method Post -Uri ($cfg.url + "/call") -Headers @{ Authorization = "Bearer $($cfg.token)" } `
  -ContentType "application/json" -Body $body
```

CLI 等价入口：

```powershell
Coax.Desktop.exe --cli ui '{"action":"ui.tree","interactiveOnly":true}'
Coax.Desktop.exe --cli ui '{"action":"ui.type","target":"ComposerInput","text":"你好"}'
Coax.Desktop.exe --cli ui '{"action":"ui.key","key":"Enter"}'
```

## 2. 动作

| 动作 | 参数 | 说明 |
|---|---|---|
| `ui.tree` | `interactiveOnly?=true`, `scope?=all/window/popups`, `limit?=400`, `includeValues?`, `includeBounds?`, `since?`, `waitMs?`, `until?` | 读可交互控件树；`since` 返回增量 |
| `ui.click` | `target` 或 `at`, `button?=left`, `count?=1`, `observe?=delta` | 左/右/中键，单击/双击 |
| `ui.type` | `text`, `target?`（缺省焦点）, `observe?` | 先聚焦再发 `TextInput` |
| `ui.key` | `key`, `modifiers?`, `target?`, `observe?` | `KeyDown` + `KeyUp`，修饰键显式填写 |
| `ui.scroll` | `target?`, `deltaX?`, `deltaY?`, `at?`, `observe?` | 滚轮；`at` 指定窗口坐标，命中点下没有滚动区时返回 `NOT_INTERACTIVE` |
| `ui.drag` | `target` 或 `from`/`to`, `steps?=12`, `observe?` | 分栏、滚动条、页签 |

观察模式：`none` / `summary` / `delta`（默认）/ `patch`。

`until` 只读界面事实：`{ "id": "SendButton", "enabled": true }`、`{ "id": "X", "appear": true }`、`{ "id": "X", "disappear": true }`、`{ "id": "X", "valueEquals": "..." }`、`{ "id": "X", "textContains": "..." }`。`valueEquals` / `textContains` 会自动带 `includeValues`，调用方不需要另传。

页签的选中态：`ui.tree` 对 `tab:` / `tab2:` 行输出 `selected`（读 `active` 样式类），点击后只变选中行。

## 3. 寻址

- `target` 依次匹配 `AutomationProperties.AutomationId`、控件 `x:Name`、唯一可见文案。
- 动态行带业务键：`session:<SessionId>`、`tab:<Key>`、`workspace:<Path>`、`file:<FullPath>`、`job:<Id>`、`turn:<Id>`。
- 模板内部控件没有显式 id 时，`AccessibilityNames.Coverage` 用最近的稳定祖先 + 角色拼出结构键（如 `SettingsScroll/ScrollBar:Vertical`）；只有拿不到稳定祖先或需要数字后缀去重时才退化为位置型 id，`ui.tree` 对这类节点输出 `unstable:true`。
- 多命中返回 `AMBIGUOUS_TARGET` 与候选；找不到返回 `TARGET_NOT_FOUND`。
- 弹层（菜单、下拉）在 `ui.tree` 里带各自的 `topLevel`，点击时坐标相对该弹层。

## 4. 兼容入口

```powershell
Coax.Desktop.exe --cli click HistoryButton
```

`click` 是 `ui.click { observe:"none" }` 的别名，返回形状仍为 `{ok,target}`；找不到或歧义映射为 `ok:false`。

## 5. 内部捷径的等价配方

| 目标 | 用户操作序列 |
|---|---|---|
| 切会话 | `ui.click` 左栏会话行（`session:<id>`） |
| 打开文件 | `ui.click` 文件树节点（`file:<path>`），或 `ui.key` `Ctrl+P` 后输入路径 |
| 切右栏页签 | `ui.click` `tab:<Key>` |
| 切工作区 | `ui.click` `workspace:<path>` |
| 终端输入 | `ui.click` 终端页签 → `ui.click` 终端正文 → `ui.type` → 可选 `ui.key Enter` |
| 分栏宽度 | `ui.drag` `target:"ChatSplitter"` 或 `from`/`to` |
| 会话流滚动 | `ui.scroll` `target:"TranscriptScroll"` |

## 6. 配置与安全

`~/.chatacp/agents.json`：

| 键 | 默认 | 作用 |
|---|---|---|
| `ui.enabled` | `true` | 关闭后 `ui` 返回 `UI_DISABLED` |
| `ui.allowDangerous` | `false` | 目标命中删除 / 推送 / 强制 / 撤销 / 退出 / 关闭窗口时默认返回 `CONFIRM_REQUIRED` |

- 审计写到 `McpAuditLog`：动作、目标、坐标、文本长度、观察模式、耗时、结果；不记录文本内容。
- 密码框值恒为空；输入框值默认不返回。
- 焦点只在进程内 `Focus()`，不调用 `Activate()`，不改变前台窗口句柄。

## 7. 可选 MCP 视图

设计允许 `/mcp/ui`（`chatacp-ui`），但默认不注入：`WantedServers` / `BuildSessionMcpServers` 不含它。需要时用户自行把端点加到 `~/.chatacp/mcp.json`。
