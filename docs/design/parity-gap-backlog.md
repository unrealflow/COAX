# Coax 功能面对齐 · 可判定 Backlog

> 依据：用户 R1（ChatACP 已有功能全部支持）、R2（Cindy / Zcode / dsh 共有功能）、R3（文件游览接近 VS Code + Markdown 完整 + 代码高亮）、R4（终端接近 Windows Terminal + 完整自动补全）。
> 本文把 `2026-10-20-chat-acp-parity.md` 与 `2026-10-20-common-features-cindy-zcode-dsh.md` 的缺口逐条转成验收项。
> 每项四列：**操作路径 → 期望产物 → 取证方式 → 状态**。完成一项勾一项；未勾项不得在交付报告里写成「已支持」。

## 状态图例

- `[x]` 已实现并有本仓证据（代码 + 截图 / probe / spike 断言）。
- `[~]` 部分实现：已给可判定的一半，另一半在条目里写明。
- `[ ]` 未实现，保持缺口。

---

## 一、ChatACP 功能面（R1）

### A15 图片二进制直传

- [x] **操作路径**：composer 图片按钮（或 `--attach` 之外的 `AddImageAttachment`）→ 发送。
- **期望产物**：ACP `session/prompt` 的 `prompt[]` 里同时含 `{type:"text"}` 与每个 `{type:"image",mimeType,data(base64)}`；输入区显示待发送缩略条目，可单张移除；空文本 + 图片也能发送。
- **取证方式**：`13-terminal.probe.txt` 同批的 `--shot` 页 + `--wire` NDJSON 中 `prompt` 数组含 `image` 块；`PendingImages` 计数在 `13-*.probe.txt` 落盘。
- **实现**：`MainWindowViewModel.ImageAttachment` / `PendingImages` / `AttachImageAsync` / `SendTextAsync(images)`；`GrokSession.PromptAsync(blocks)` 原样透传。

### A16 会话历史 搜索 / 分页 / 删除

- [x] **操作路径**：页头「会话历史」→ 搜索框输入标题或 sessionId → 滚到底点「加载更多」→ 行尾删除按钮 → 确认条「删除」。
- **期望产物**：过滤只影响可见行；分页沿用 `GrokSessionDisk.ListSessions(cwd, cursor)` 的 100 条/页与 `NextCursor`；删除真正移除 `~/.grok/sessions` 下该会话目录；删除是两步确认。
- **取证方式**：`--shot` 页截「历史 + 搜索 + 确认条」；`Sessions.Count` / `HasMoreSessions` 写入 probe；删除后再列一次确认消失。
- **实现**：`RefreshSessionsAsync` / `LoadSessionPageAsync` / `ApplySessionFilter` / `RequestDeleteSession` / `ConfirmDeleteSession`。

### B2 agent-config 编辑器

- [x] **操作路径**：设置 → 「Agent 配置…」→ 左列选预设 / 新建 → 右侧编辑 id、command、args（每行一个）、env（每行 KEY=VALUE）、mcpServers（每行一个）、approvalMode、spawnMode、defaultModel → 保存 / 删除。
- **期望产物**：写回 `~/.chatacp/agents.json`（只覆盖编辑器管理的键，未知键原样保留，写前 `.bak`）；保存后页头 AGENT 下拉即时刷新；删除后条目消失。
- **取证方式**：`--shot` 页截编辑器与开关；保存后 `agents.json` 内容 + AGENT 下拉候选数量写入 probe。
- **实现**：`AgentConfigRow` / `LoadAgentConfigs` / `SaveAgentConfig` / `DeleteAgentConfig` + overlay `AgentConfigOpen`。

### C6 workflow 脚本库管理

- [x] **操作路径**：工作台 → Workflows → 选中脚本 → 「新建 / 另存为 / 重命名 / 移动 / 导入 / 导出 / 定位 / 删除」。
- **期望产物**：六个库动词全部落到 `WorkflowEngine`（create / saveAs / rename / moveTo / import / export / reveal / delete）；workspace ⇄ global 两库根之间移动；导出返回真实文件路径；定位在资源管理器选中文件。
- **取证方式**：对每个动词跑一次并把 `WorkflowStatusText` 与库目录文件名列表写进 probe。
- **实现**：`WorkflowRunner.CreateIn/SaveAs/Rename/MoveTo/Delete/Reveal` + `MainWindowViewModel` 同名命令 + 工作台按钮行。

### B4 审批档位

- [x] **操作路径**：设置 → 切换批准档位；agent 配置 → `approvalMode` 下拉（空 / ask / auto / yolo / dontAsk / never）。
- **期望产物**：主会话启动参数随档位变化；per-agent 档位写回 `agents.json`；`confirmPolicy` / `confirmPatterns` 在权限请求前按 deny → ask → allow → 默认档位给出三态。
- **取证方式**：`34-confirm-policy.probe.txt`（4 条规则命中/未命中与默认档位）；`ConfirmPolicyTests` 单测 9 项通过。
- **实现**：`ApprovalModeOptions` + `ToggleApprovalModeCommand` + Core `ConfirmPolicy`（glob/regex，正则 250 ms 超时）+ `ExplainPermission` 在 Inspector/审批条上复用。

### A19 agent 登录 / 登出

- [x] **操作路径**：initialize 返回 `authMethods` 时，设置页显示登录方式；点「登录」→ ACP `authenticate {methodId}`。
- **期望产物**：成功后状态显示「已通过 &lt;id&gt; 鉴权」并写一条 agent 日志；未声明 `authMethods` 时显示「无需登录」。
- **取证方式**：`36-auth.png` + `36-auth.probe.txt`（`methods=1`、`methodLabels=Mock 登录（mock-login）`、`status='已通过 mock-login 鉴权'`）。
- **边界**：ACP 没有 logout 方法，凭据由 agent 自己持有；Coax 提供登录入口，不伪造登出。

### A21 mermaid / mathjax

- [x] **操作路径**：打开含 ```mermaid（flowchart / sequenceDiagram）、`$$…$$`、行内 `$…$` 的 Markdown。
- **期望产物**：围栏走 `MermaidView` 画出节点/连线与参与者/时序；公式走 `MathView` 排版（希腊字母、分式、根号、上下标、求和）；行内公式在文本流里按基线对齐。
- **取证方式**：`32-diagram-math.png` + `32-diagram-math.probe.txt`（`mermaid=2`、`math=2`、`inlineMathRuns=3`，含实际 bounds 与 LaTeX 源）。
- **实现**：`Controls/MermaidView.cs`（flowchart + sequenceDiagram）、`Controls/MathView.cs`（TeX 子集）、`MarkdownBlock` 接线；样式见 `Themes/CoaxControls.axaml` 的 `mdMermaid` / `mdMathBlock` / `mdMath`。
- **边界**：内置解析器覆盖常用子集（flowchart LR/TD、sequenceDiagram、分式/根号/上下标/希腊字母/运算符）；复杂指令（classDef、subgraph 嵌套、矩阵）按源码文本回退。

### G1 Validation 源选择 / tasks.json 语义

- [x] **操作路径**：工作台 → 自动化 → Validation：勾选启用，选择源（`script` 脚本 / `task` tasks.json 任务），填脚本或任务名、超时、日志上限 → 运行。
- **期望产物**：`enabled=false` 直接返回「validation 未启用」；`source=script` 执行脚本文本；`source=task` 按 label 查 `.vscode/tasks.json`（JSONC 注释/尾逗号、`dependsOn` 顺序、`options.env`、`${workspaceFolder}`、shell/process 两类）；超时与日志上限生效。
- **取证方式**：`35-validation.png` + `35-validation.probe.txt`（`depends.ok=True`、`orderOk=True`、`process.ok=True`、`truncMarked=True`、`timeout.error='任务超时（0.6 秒）'`、两种源 + 禁用态）。
- **实现**：`TaskRunner`（JSONC、dependsOn、env、变量展开、process/shell、尾部截断）+ `ValidationSettings`（enabled/source/task/script/timeout/maxLog）+ 自动化面板的源选择与字段。

### B3 agents.json 外挂 mcpServers 来源

- [x] **操作路径**：`~/.chatacp/agents.json` 的预设里写 `mcpServers`（对象或数组形式）→ 用该预设启动 worker。
- **期望产物**：预设的 stdio / http server 与 Coax 内置 MCP 合并后进 `session/new` 的 `mcpServers`；stdio 的 `args` / `env` / `cwd` 原样透传。
- **取证方式**：`33-mcp-servers.probe.txt`（`demo.servers=local-fs:stdio,shared-kb:http,inline:http`、`session.line=... mcpServers=3`）。
- **实现**：`AgentCatalog.AgentPreset.McpServers` + `ParseMcpServers`（兼容对象/数组）+ `MainWindowViewModel.BuildSessionMcpServers` 合并去重。

---

## 二、共有功能面（R2）

### C4 文件变更审阅（hunk 级）

- [x] **操作路径**：变更条 → 打开 diff → 每个 hunk 头部「接受 / 取消接受 / 还原」。
- **期望产物**：Stage/Unstage 只改审核标记；Revert 用写前内容替换该 hunk 的新内容，其余 hunk 不动；还原后文件内容与 diff 重新计算；整文件还原完自动标记 Undone。
- **取证方式**：spike 断言 `TextDiff.HunkSpans` 的旧/新行范围；`--shot` 截 hunk 卡；还原后文件内容落盘对比。
- **实现**：`TextDiff.HunkSpan` + `HunkRow` + `ChangeTracker.RevertHunkAsync`。

### C5 消息编辑重放

- [x] **操作路径**：用户消息右上动作条 → 编辑（载入输入框）/ 重放（原样再发）/ 复制。
- **期望产物**：编辑把原文放进 composer 并聚焦；重放原样再发（空闲时追加一轮，忙时进排队条）；两条动作都不改动已有历史（ACP 无 rewind 通道）。
- **取证方式**：`--shot` 截动作条；点击后 `InputText` / `Rows.Count` / `QueuedMessages` 写 probe。
- **证据**：`31-chat-actions.probe.txt`（`editLoaded=True`）；`31-chat-actions.after.txt`（忙时 `queuedText` = 原文）。
- **实现**：`EditMessageCommand` / `ReplayMessageCommand`。

### C13 用量与轨迹

- [x] **操作路径**：工作台 → 「轨迹」页签。
- **期望产物**：按会话流顺序列出每次工具调用的时刻 / 标题 / 类别 / 状态 / 目标路径；空态给提示。
- **取证方式**：`--shot` 截轨迹页；`Trajectory.Count` 与首行字段写 probe。
- **证据**：`29-trajectory.png`、`29-trajectory.probe.txt`（9 行，首行 `12:05:42|读取 mock-notes.md|read|completed`）。
- **实现**：`TrajectoryRow` / `RefreshTrajectory`（`UpsertTool` 每次更新后重建）。

### R2 其余项（既有多轮批次已交付，保留回归）

- [x] C2 Plan 审批条
- [x] C3 工具 / 权限审批横幅
- [x] C7 @ 文件引用
- [x] C8 附件（图片粘贴 / 拖拽）→ 与 A15 同一落点；待发送条目带缩略图，点开走全窗灯箱（`ImageLightbox`，点背景 / Esc / 「关闭」收起）。证据：`28b-lightbox.probe.txt`（`overlay=True`、`overlayAfterClose=False`）与 `28b-image-lightbox.png`（四角遮罩 `#040506`、图像中心 `#4E65F5`）。
- [x] C9 命令面板
- [x] C10 busy 队列
- [x] C11 设置中心（字体 / 主题 / agent 配置）
- [x] C12 主题切换
- [x] C14 子代理 / workflow 运行视图
- [x] C15 通知 / 未读
- [x] C16 快捷键面：Ctrl+Enter / K / H / N / B / W / I / ` / , / / / F / Shift+F / Esc 共 13 条；Ctrl+/ 打开一览浮层（Esc 关闭）。证据：`39-shortcuts.png`、`39-shortcuts.probe.txt`（count=13）。

---

## 三、文件游览（R3）

### 页签组

- [x] **操作路径**：资源管理器双击多个文件 → 查看器顶部页签组 → 点页签切换 / × 关闭 / 「全部关闭」/ Ctrl+Tab、Ctrl+Shift+Tab。
- **期望产物**：打开同一路径不重复建页签；关闭活动页签自动切邻居；全部关闭回到空态。
- **实现**：`EditorTab` / `Tabs` / `CycleTab`。
- **证据**：`27-file-tabs.png`、`27-file-tabs.probe.txt`（3 个页签、活动 `TerminalHost.cs`）。
- **预留**：只读预览没有「未保存」态；页签上的圆点表示「磁盘已更新（已自动重载）」。

### 文件内查找

- [x] **操作路径**：查看器 Ctrl+F（或搜索图标）→ 输入 → 回车 / Shift+回车 上下跳。
- **期望产物**：命中行高亮、计数 `当前/总数`、跳转把目标行带进视口；Esc 关闭并清空。
- **实现**：`FileViewerViewModel.RefreshFind/FindNext` + `viewerLine.match` 样式。
- **证据**：`27-file-tabs.png`（查找条 `Resize 2/4`）、`27-file-tabs.probe.txt`（`matchCount=4`、`findNext=181`）。

### 文件监听

- [x] **操作路径**：外部编辑器保存当前打开的文件。
- **期望产物**：150 ms 合并后自动重载；文件删除时显示错误提示；文本 / Markdown / 图片都监听。
- **实现**：`FileSystemWatcher` + 防抖 Timer + `Dispatcher.UIThread`。
- **证据**：`27b-watch.png`、`27b-watch.probe.txt`（临时 .md 被外部改写后 `reloaded=True`）。

### Markdown

- [x] 链接可点击：点击段落内链接用系统浏览器 / 默认程序打开（http/https/mailto 或本地相对路径）。证据：`20-markdown.links.txt`（`linkRuns=1`、`cursor=Hand`）与 `TextBlock.mdText` 上的 PointerPressed 处理器。
- [x] 代码块复制按钮：每个围栏头部「复制」，写系统剪贴板并回显「已复制」。证据：`20-markdown.copy.probe.txt`（按钮 Click → 剪贴板 186 字符，标签变「已复制」）。
- [x] mermaid / mathjax（同 A21）：原生 `MermaidView`（flowchart 边标签/菱形 + sequenceDiagram 虚线与参与者）与 `MathView`（\frac/\sqrt/\sum 上下限、行内 `$…$` 用 InlineUIContainer 嵌真实控件）接入 `MarkdownBlock`。证据：`32-diagram-math.png`、`32-diagram-math.probe.txt`（`mermaidAssert=flowchart:OK,sequence:OK`、`mathAssert=fraction:OK,sum:OK`、`inlineAssert=OK`、`mdMathRuns=0`）。

---

## 四、终端（R4）

- [x] **PTY 输入通道**：`STARTF_USESTDHANDLES + NULL` 让伪控制台接管子进程 std 句柄；修复「提示符打到父终端、输入读不到 PTY」。取证：`dotnet run -- t1` 的 `echo/output : COAX-T1-MARK seen=True`（pwsh 与 cmd 双跑）。
- [x] **尺寸回流**：面板 `SizeChanged` → 字体度量换算行列 → `VtScreen.Resize` + `TerminalHost.Resize`。取证：`13-terminal.probe.txt` 的 `grid=107x56`（非默认 120x30）。
- [x] **鼠标拖选 + 复制**：行级拖选、`Ctrl+C` 复制选区（无选区时发中断）、右键/按钮复制。证据：`13b-terminal-select.png`、`13-terminal.probe.txt`（`selection=True`、`selectedLen=90`）。
- [x] **终端内搜索**：Ctrl+Shift+F，命中计数、上/下一个、`BringIntoView`。证据：`13b-terminal-select.png`（搜索条「命中 2」）、`13-terminal.probe.txt`（`searchHits=2`、`searchBarVisible=True`）。
- [x] **Tab 补全 / ↑ 历史**：真实 ConPTY 桌面会话里输入 `Get-Chi` + Tab → `Get-ChildItem`，执行后 ↑ + 回车再发一次。取证 `13c-terminal-live.png`、`13-terminal.live.txt`（`tabCompleted=True`、`historyRecalled=True`）。
- [x] **粘贴**：Ctrl+V 归一化 CR 后写入 PTY；composer 粘贴按「文件 → 位图 → 文本」解析（A14），文件与位图分支用内存 `DataTransfer` 取证（`23-paste.probe.txt` 的 `fileText='@README.md '`、`bitmapText='@…/coax-paste-*.png '`）。

---

## 五、布局（R5）

- [x] Chat 与右侧面板中缝可拖动（`ChatSplitter`）。
- [x] **整体窗口大小可鼠标拖动**：无边框窗口没有原生 `WS_THICKFRAME`，`RootShell` 顶层铺 8 条透明缩放边（四边 5px、四角 10px），`PointerPressed` 直接 `BeginResizeDrag`；最大化时整组取消命中。取证 `41d-window-resize.png`、`41d-window-resize.probe.txt`（真鼠标右边缘 1440→1200，恢复 1440；`window-resized` 段 `HeaderGrid=[56,640,4,354,146]`）。
- [x] 工作台侧栏 / 查看器分隔可拖动。
- [x] 按钮悬停反馈（Fluent 白洗修复 + `:pointerover` 变体）。
- [x] **整体栅格一致性（有尺寸 dump）**：页头 / 会话栏 / 主区共用同一栅格（`RootShell=[56,700,4,680]`、`AppShell=[56,700]`、`HeaderGrid=[56,700,4,325,355]`，中缝 4px 对齐），主区四种状态（工作台 home / 文件 / 终端 / 检查器）逐一实测可见性与面板 bounds；把 Chat 列从 700 拖到 640 后 `RootShell=[56,640,4,740]`、`splitter x=755→695`、工作台宽度 680→740，证明拖动同时重排中缝与右栏。
- **取证**：`41-layout-workbench.png`、`41b-layout-terminal.png`、`41c-layout-inspector.png` 与 `41-layout.probe.txt`（7 个状态段）。
- **设计口径**：主区是「四选一」（工作台为 home，文件/终端/检查器顶替它），因此没有「四面板同时全开」的状态；对齐取证按四种状态逐项做，不伪造叠加态。

---

## 六、下一批判定顺序

2026-10-21 批次已关闭 A19 / A21 / B3 / B4 / C1 / C4 / G1 / R5 的判定项。剩余（均为 R1 对照表的非缺口行或 P2）：

1. A7 / A8 / A22 三行「部分已有」的体验差距（diff 到宿主、子代理详情、通知下拉语义）。
2. E3 Keep → 决策记忆联动（未核实）。
3. P2：Markdown 脚注 / HTML、代码块语言标签与切换；终端多标签 / 分屏。
