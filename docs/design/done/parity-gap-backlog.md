# Coax 功能面对齐 · 可判定 Backlog

> 依据：用户 R1（ChatACP 已有功能全部支持）、R2（Cindy / Zcode / dsh 共有功能）、R3（文件游览接近 VS Code + Markdown 完整 + 代码高亮）、R4（终端接近 Windows Terminal + 完整自动补全）、R5（全局一个客户端、多工作区、多会话；三侧栏对标 Cindy / Zcode / dsh 桌面版）。
> 本文把 `2026-10-20-chat-acp-parity.md` 与 `2026-10-20-common-features-cindy-zcode-dsh.md` 的缺口逐条转成验收项。
> 每项四列：**操作路径 → 期望产物 → 取证方式 → 状态**。完成一项勾一项；未勾项不得在交付报告里写成「已支持」。
>
> 2026-11-17 清理：R1–R4 与 2026-10-21 布局批次的已完成项压成一行一条（证据索引保留），第六节主线不动；
> 新增第七节「视觉效果与交互打磨」，按 ChatACP 视觉批次提交逐条核对 COAX 的处理。
>
> 2026-11-18 追加：第十节按 Modern Web Guidance 的实践审查架构（调度、渲染、动效、缩放、焦点、内容边界）；
> 第十一节核对 Avalonia × Agent 的外部经验；第九节实现记录压成一张证据表。

## 状态图例

- [x] 已实现并有本仓证据（代码 + 截图 / probe / spike 断言）。
- `[~]` 部分实现：已给可判定的一半，另一半在条目里写明。
- `[ ]` 未实现，保持缺口。
- `not-planned` 2026-11-14 用户决定不做；保留条目只作对照记录，不进入排期，也不算缺陷。

范围变更（2026-11-14）：**dsh 本体、扩展机制、音乐面板不做**（对应 `dsh.stop`、`reloadExtensions`、
`agents.json.extensions`、`music.show`）。腾出的优先级让给下面第六节的 L / W / S 三组。
第六节的数值契约、收缩链与交互规范以 `2026-11-14-coax-open-issues-and-startup.md` §5 为准。

---

## 一、ChatACP 功能面（R1）

2026-11-17 归档：以下各项均已交付并有本仓证据，压成一行一条；回归时按证据文件复核。

- [x] **A15 图片二进制直传**：`prompt[]` 同时含 `{type:"text"}` 与 `{type:"image",mimeType,data}`，待发送缩略条目可单张移除，空文本 + 图片可发；`MainWindowViewModel.ImageAttachment` / `SendTextAsync(images)` + `GrokSession.PromptAsync(blocks)`；`13-terminal.probe.txt`。
- [x] **A16 会话历史 搜索 / 分页 / 删除**：过滤只影响可见行，100 条/页沿用 `ListSessions(cwd,cursor)` 与 `NextCursor`，删除真移除 `~/.grok/sessions` 目录且两步确认；`RefreshSessionsAsync` / `LoadSessionPageAsync` / `ConfirmDeleteSession`。
- [x] **B2 agent-config 编辑器**：写回 `~/.chatacp/agents.json`（只覆盖编辑器管理的键、未知键保留、写前 `.bak`），保存后 AGENT 下拉即时刷新；`AgentConfigRow` / `SaveAgentConfig` / `DeleteAgentConfig`。
- [x] **C6 workflow 脚本库**：八个库动词落到 `WorkflowEngine`（create / saveAs / rename / moveTo / import / export / reveal / delete），workspace ⇄ global 可移动；`WorkflowRunner.*` + 工作台按钮行。
- [x] **B4 审批档位**：主会话启动参数随档位变化，per-agent 写回 `agents.json`，`ConfirmPolicy` 按 deny → ask → allow 三态；`34-confirm-policy.probe.txt`、`ConfirmPolicyTests` 9 项。
- [x] **A19 agent 登录 / 登出**：`authMethods` 存在时给登录入口并回写「已通过 <id> 鉴权」，未声明时显示「无需登录」；`36-auth.png/.probe.txt`（`methods=1`）。ACP 无 logout，凭据归 agent 持有。
- [x] **A21 mermaid / mathjax**：`MermaidView`（flowchart + sequenceDiagram）与 `MathView`（TeX 子集）接入 `MarkdownBlock`，行内 `$…$` 按基线对齐，复杂指令按源码回退；`32-diagram-math.*`。
- [x] **G1 Validation 源选择 / tasks.json**：`enabled/source/task/script/timeout/maxLog` 全生效，JSONC、`dependsOn`、`options.env`、`${workspaceFolder}`、process/shell 两类都覆盖；`35-validation.*`。
- [x] **B3 agents.json 外挂 mcpServers**：对象 / 数组两种写法与内置 MCP 合并去重，stdio 的 `args/env/cwd` 原样透传；`33-mcp-servers.probe.txt`。

---

## 二、共有功能面（R2）

- [x] **C4 文件变更审阅（hunk 级）**：接受/取消接受只改审核标记（不动 Git index），Revert 只替换该 hunk 的新内容并在写回前校验磁盘（块内被外部改过就提示、不执行），整文件还原同样先校验基线、不一致转冲突，复原完成自动 Undone；`TextDiff.HunkSpan` + `HunkRow` + `ChangeTracker.RevertHunkAsync`；spike 断言旧/新行范围与冲突路径（R1–R6）。
- [x] **C5 消息编辑重放**：编辑把原文放进 composer 并聚焦，重放原样再发（空闲追加一轮、忙时进排队条），两条动作都不改历史；`EditMessageCommand` / `ReplayMessageCommand`；`31-chat-actions.probe.txt`（`editLoaded=True`）与 `.after.txt`（忙时 `queuedText` = 原文）。
- [x] **C13 用量与轨迹**：「轨迹」页签按会话流顺序列出每次工具调用的时刻 / 标题 / 类别 / 状态 / 目标路径；`TrajectoryRow` / `RefreshTrajectory`；`29-trajectory.png/.probe.txt`（9 行，首行 `12:05:42|读取 mock-notes.md|read|completed`）。
- [x] C2 Plan 审批条 / C3 工具与权限审批横幅 / C7 @ 文件引用 / C9 命令面板 / C10 busy 队列 / C11 设置中心 / C12 主题切换 / C14 子代理与 workflow 运行视图 / C15 通知与未读（2026-10-21 批次交付）。
  - 2026-12-31 追加（内置 Light/Dark）：C12 主题弹层与设置页增加 Built-in Dark / Light 固定项（保留 id `coax-dark` / `coax-light`）；内置 id 走 `theme.resolve.builtin` 纯内存短路，不再枚举 `theme-packs`、读 `theme.css` 或探测 VSCode 宿主主题；主题日志新增「内置 Dark / 内置 Light / 宿主主题 / 外部包」分类，trace 新键 `theme.resolve.packs` / `theme.resolve.host` / `theme.resolve.load` / `theme.resolve.workerload`。证据见 `docs/design/2026-12-31-builtin-light-dark-themes.md`。
- [x] **C8 附件**：与 A15 同一落点，待发送条目带缩略图，点开走 `ImageLightbox` 全窗灯箱（点背景 / Esc / 「关闭」收起）；`28b-lightbox.probe.txt`（`overlay=True`、`overlayAfterClose=False`）、`28b-image-lightbox.png`。
- [x] **C16 快捷键面**：Ctrl+Enter / K / H / N / B / W / I / ` / , / / / F / Shift+F / Esc 共 13 条，Ctrl+/ 打开一览浮层（Esc 关闭）；`39-shortcuts.png/.probe.txt`（count=13）。

---

## 三、文件游览（R3）

- [x] **页签组**：双击多开、同路径不重复建页签、关闭活动页签切邻居、「全部关闭」回空态，Ctrl+Tab / Ctrl+Shift+Tab 循环；`EditorTab` / `Tabs` / `CycleTab`；`27-file-tabs.png/.probe.txt`（3 个页签，活动 `TerminalHost.cs`）。
- [x] **文件内查找**：Ctrl+F 命中高亮 + `当前/总数` + 把目标行带进视口，Esc 关闭并清空；`FileViewerViewModel.RefreshFind/FindNext` + `viewerLine.match`；`27-file-tabs.probe.txt`（`matchCount=4`、`findNext=181`）。
- [x] **文件监听**：外部保存后 150 ms 合并自动重载，删除给错误提示，文本 / Markdown / 图片都监听；`FileSystemWatcher` + 防抖 Timer + `Dispatcher.UIThread`；`27b-watch.*`。
- [x] **Markdown 小节**：链接可点击（http/https/mailto 走系统浏览器；本地路径交系统默认程序，应用内跳转见 V3.9）、围栏头部「复制」按钮写剪贴板并回显「已复制」、mermaid / mathjax 走原生渲染；`20-markdown.*`、`32-diagram-math.*`。
- **预留**：页签只读，没有「未保存」态；页签圆点表示「磁盘已更新（已自动重载）」。

---

## 四、终端（R4）

- [x] **PTY 输入通道**：`STARTF_USESTDHANDLES + NULL` 让伪控制台接管子进程 std 句柄，修复「提示符打到父终端、输入读不到 PTY」；`dotnet run -- t1` 的 `echo/output : COAX-T1-MARK seen=True`（pwsh 与 cmd 双跑）。
- [x] **尺寸回流**：面板 `SizeChanged` → 字体度量换算行列 → `VtScreen.Resize` + `TerminalHost.Resize`；`13-terminal.probe.txt` 的 `grid=107x56`。
- [x] **拖选复制 / 终端内搜索 / Tab 补全与 ↑ 历史**：行级拖选 + Ctrl+C（无选区发中断）、Ctrl+Shift+F 命中计数与上/下一个、真实 ConPTY 里 `Get-Chi` + Tab → `Get-ChildItem` 且 ↑ 重发；`selection=True`、`searchHits=2`、`tabCompleted=True`、`historyRecalled=True`（`13-terminal.*`、`13b-terminal-select.png`、`13c-terminal-live.png`）。
- [x] **粘贴**：Ctrl+V 归一化 CR 后写 PTY；composer 粘贴按「文件 → 位图 → 文本」解析（A14），`23-paste.probe.txt` 的 `fileText='@README.md '`、`bitmapText='@…/coax-paste-*.png '`。

---

## 五、窗口与分栏（2026-10-21 历史布局批次，已归档 2026-11-17）

> 本节原编号 R5 指「布局」。2026-11-14 起 R5 改指多工作区 / 多会话改造，见第六节。

- [x] Chat 与右侧面板中缝可拖动（`ChatSplitter`）。
- [x] **整体窗口大小可鼠标拖动**：无边框窗口没有原生 `WS_THICKFRAME`，`RootShell` 顶层铺 8 条透明缩放边（四边 5px、四角 10px），`PointerPressed` 直接 `BeginResizeDrag`；最大化时整组取消命中。取证 `41d-window-resize.png`、`41d-window-resize.probe.txt`（真鼠标右边缘 1440→1200，恢复 1440；`window-resized` 段 `HeaderGrid=[56,640,4,354,146]`）。
- [x] 工作台侧栏 / 查看器分隔可拖动。
- [x] 按钮悬停反馈（Fluent 白洗修复 + `:pointerover` 变体）。
- [x] **整体栅格一致性（有尺寸 dump）**：页头 / 会话栏 / 主区共用同一栅格（`RootShell=[56,700,4,680]`、`AppShell=[56,700]`、`HeaderGrid=[56,700,4,325,355]`，中缝 4px 对齐），主区四种状态（工作台 home / 文件 / 终端 / 检查器）逐一实测可见性与面板 bounds；把 Chat 列从 700 拖到 640 后 `RootShell=[56,640,4,740]`、`splitter x=755→695`、工作台宽度 680→740，证明拖动同时重排中缝与右栏。
- **取证**：`41-layout-workbench.png`、`41b-layout-terminal.png`、`41c-layout-inspector.png` 与 `41-layout.probe.txt`（7 个状态段）。
- **设计口径**：主区是「四选一」（工作台为 home，文件/终端/检查器顶替它），因此没有「四面板同时全开」的状态；对齐取证按四种状态逐项做，不伪造叠加态。

---

## 六、三侧栏 · 多工作区 · 多会话（R5，2026-11-14）

现状基线（`2026-11-14-coax-open-issues-and-startup.md` §5.2 有 file:line）：根栅格 `ColumnDefinitions="56,568,4,*"`；
左栏是 6 个按钮的 56 px rail；会话列表只是页头浮层；`Cwd` 只读、文件树单根、worker 池固定 `coax-primary`；
右栏四面板互斥（`CloseMainPanels()`）；工作区切换靠新开进程；无布局存储、无单实例锁。
因此本节条目起步全为 `[ ]`，按 Phase 1–4 完成后逐条改 `[x]`。

判定口径：每项要真实窗口 + `--shot` / probe 的尺寸或状态证据；只写代码不改状态。

### L 组 · 三栏壳与分栏（Phase 1）

- [x] **L1 三列根栅格**
  - 操作路径：启动 → 1440×900 窗口。
  - 期望产物：`sidebar | center | details` 三列；sidebar 264–420（默认 280），center ≥640，details 300–520（默认 360）；分隔条 4 px；页头 / 左栏 / 中栏 / 右栏共用同一列定义。
  - 取证方式：probe 打印 `RootShell.ActualWidth` 与三列 `Bounds`（键 `layout.columns`）；断言三列宽度在区间内且总宽等于客户区。
- [x] **L2 两个拖动柄**
  - 操作路径：拖左栏右缘、拖右栏左缘；双击任一柄。
  - 期望产物：pointer capture + rAF 节流，拖动跟手不跳帧；宽度钳制在各自 min/max；双击恢复默认 280 / 360；拖动中不重排闪烁。
  - 取证方式：自动化鼠标拖 200 px 后 probe `sidebar.width` / `details.width` 与钳制值；双击后回到默认值。
- [x] **L3 收缩链**
  - 操作路径：窗口从 1440 依次缩到 1200 / 1024 / 900。
  - 期望产物：① 偏好宽度全开；② details 压到 300；③ 仍不足则 details 关闭（宽度 0、子树仍挂载、偏好保留）；④ 最后才压 center；sidebar 不因宽度收缩。
  - 取证方式：四档列宽 dump + `details.mounted=true`（关闭态仍能取到子树）；回到 1440 后 details 恢复关闭前宽度。
- [x] **L4 左栏 rail 折叠**
  - 操作路径：点折叠按钮 / `Ctrl+B`（从「文件树」改为左栏折叠；文件树移到 `Ctrl+Shift+E`）。
  - 期望产物：左栏收到 56 px rail（slide + crossfade，约 150 ms）；宽内容在动画结束后卸载、展开重建；rail 保留新建会话与工作区图标。
  - 取证方式：probe `sidebar.collapsed` 与 rail 宽度 56；折叠态点 rail 图标能展开并激活对应工作区。
- [x] **L5 窄窗自动折叠**
  - 操作路径：窗口宽度 <1024。
  - 期望产物：自动收 rail；手动展开时以覆盖层压在 center 上，不挤压 center；变宽后恢复手动偏好。
  - 取证方式：1024 / 900 两档 probe `sidebar.mode`（rail / overlay / expanded）。
- [x] **L6 右栏 tab 组**
  - 操作路径：右栏 TabBar 依次开 文件树 / 文件预览 / 终端 / 检查器 / 工作台（`Ctrl+Shift+E` 文件树、反引号键终端、`Ctrl+I` 检查器、`Ctrl+W` 工作台）；关闭一个 tab；再切回。
  - 期望产物：五个面板可并存为 tab（取消互斥）；关闭 = 隐藏但保持挂载；切 tab 不重建内容（终端会话、文件页签、检查器时间线保活）；右键「关闭其他 / 全部关闭」。
  - 取证方式：probe `details.tabs` 列表与每个 tab 的 `mounted`；关闭再开终端后 `TerminalHost` 实例 id 不变。
- [x] **L7 右栏最大化 / 独立窗口**
  - 操作路径：右栏标题栏的最大化按钮；detach 按钮；关闭独立窗口。
  - 期望产物：最大化临时占满主区（center 收成可点回条）；detach 成独立窗口，关闭后回嵌。
  - 取证方式：probe `details.mode=maximized|window` + 新窗口句柄；回嵌后列宽恢复。
- [x] **L8 布局持久化**
  - 操作路径：调列宽 / 折叠左栏 / 切右栏 tab / 选工作区与会话 → 退出 → 重启；以及只切工作区（不退出）。
  - 期望产物：`~/.chatacp/coax-layout.json`，tmp + rename 原子写；第一帧即用户布局，无「先默认再跳变」；文件损坏时回退默认且不覆盖原文件。列宽（sidebar / details）、右栏开合、窗口 bounds 是**窗口一份**，切工作区不改列宽；`Workspaces` 只记每工作区的页签集合 / 活动页签 / 选中会话。
  - 取证方式：重启首帧截图与文件内容一致；写入损坏 JSON 后仍能启动且不重写该文件；拖两条中缝后逐个切工作区再切回，`app=` 与 `want=` 的列宽不变（`docs/evidence/2026-11-18-r20/harness-layout-switch.ps1`）。
- [x] **L9 标题与页头**
  - 操作路径：切换工作区 / 会话。
  - 期望产物：自绘标题栏与页头显示「<工作区名> · <会话标题>」；同名工作区加路径尾段区分。
  - 取证方式：probe `titlebar.text` / `header.text` 与当前选中项一致。

### W 组 · 工作区（Phase 2）

- [x] **W1 工作区注册表**
  - 操作路径：首次启动 → 添加两个目录。
  - 期望产物：`~/.chatacp/coax-workspaces.json` 存 `id / path / displayName / lastUsedAt / agent? / model?`；旧 `WorkspaceLauncher` 的 `recent` 自动迁移；目录不存在时标灰、不删条目。
  - 取证方式：文件内容 dump + 启动后左栏条目数；手工删目录后条目变灰。
- [x] **W2 左栏工作区列表**
  - 操作路径：左栏上半区。
  - 期望产物：按最近使用排序的分组列表，当前工作区高亮；每项显示名称 + 路径尾段 + 会话数 + 运行中标记；顶部「添加工作区」。
  - 取证方式：probe `workspaces[]`（name / path / sessionCount / active）+ 截图。
- [x] **W3 添加 / 移除 / 重命名工作区**
  - 操作路径：添加 → 选目录；右键条目 → 重命名 / 从列表移除。
  - 期望产物：选目录后立即注册并切换（不再 `TryOpenNewWindow` 新开进程）；重命名只改显示名；移除只删注册项、不动磁盘目录；移除当前工作区时先切到邻居。
  - 取证方式：操作后注册表 dump；被移除目录仍存在；进程数不变。
- [x] **W4 进程内切换**
  - 操作路径：点左栏另一个工作区。
  - 期望产物：`Cwd` 变为可切换；文件树根、历史列表、WCI 索引、变更追踪、worker 池（`workspaceId`）、终端（新开 PTY 用新 cwd，已有 PTY 不强行改目录）、自动化 / VPN 绑定随工作区切换；不新开进程、不重启 client。
  - 取证方式：probe `cwd` / `fileTree.root` / `workerPool.workspaceId` 三个值同步变化；pid 不变；切回后原会话行数不变。
- [x] **W5 每工作区独立运行时**
  - 操作路径：两个工作区各开会话，分别触发文件变更与 WCI 查询。
  - 期望产物：变更列表只含当前工作区文件；WCI 查询不跨工作区；worker 的 `workspaceId` 与所属工作区一致；workflow 的 workspace 库指向该工作区目录。
  - 取证方式：同一时刻两边的 `changes.paths` / `wci.scope` / `workflow.workspaceLib` dump 对比。
- [x] **W6 全局共享面**
  - 操作路径：改设置 / 主题 / agent 配置 / 快捷键，然后切工作区。
  - 期望产物：`agents.json`、设置、主题包、MCP host、快捷键、布局默认值全局一份；切工作区不重读、不重置。
  - 取证方式：两个工作区下 `settings.revision` 与 `agents.hash` 相同；主题切换后两边一致。
- [x] **W7 单实例**
  - 操作路径：再次启动 `Coax.Desktop.exe`；或从资源管理器用「打开方式」打开文件。
  - 期望产物：第二实例把 `--cwd` / 文件路径转发给已有窗口（激活 + 聚焦 + 打开对应工作区 / 文件）后退出；已有窗口不重启。
  - 取证方式：进程数保持 1；probe `forwarded.cwd` / `forwarded.file`；第二实例 exit code 0。

### S 组 · 会话（Phase 3）

- [x] **S1 会话池**
  - 操作路径：同一工作区新建三个会话。
  - 期望产物：`SessionRuntime` 列表，每项 = `GrokSession` + 行集合 + 输入队列 + 用量 + 未读；`ActiveSession` 只切视图；三个会话各自独立 ACP 连接。
  - 取证方式：probe `sessions[]`（id / title / state / rows / busy）+ 三个 `sessionId` 互不相同。
- [x] **S2 新建会话**
  - 操作路径：左栏「新建会话」→ 选 agent / model。
  - 期望产物：新会话加入列表并激活，旧会话不销毁、后台保留；页头显示当前工作区与 agent / model。
  - 取证方式：`sessions.count` +1、旧会话 `rows` 不变；`activeSession` 切到新 id。
- [x] **S3 后台继续产出**
  - 操作路径：会话 A 流式输出时切到 B，等 A 完成再切回。
  - 期望产物：A 后台继续收流；切回行数与内容连续，无重放、无丢行、无「已加载会话」占位。
  - 取证方式：切走前后 `sessionA.rows` 递增；切回首末行时间戳连续；`--wire` 中 A 的 `session/update` 未中断。
- [x] **S4 历史加载改为打开会话**
  - 操作路径：左栏会话历史 → 点一条历史会话。
  - 期望产物：以新会话项打开，不覆盖当前会话流；历史行经 `session/load` 重放后落到该项；重复打开同一 `sessionId` 聚焦已有项。
  - 取证方式：首次打开 `sessions.count` +1 且 `rows > 0`；当前活跃会话既有行数不变。
- [x] **S5 会话列表条目**
  - 操作路径：左栏下半区。
  - 期望产物：搜索过滤、置顶、重命名、删除（两步确认）、未读点、状态（运行中 / 空闲 / 错误）；按最近更新排序。
  - 取证方式：逐操作 probe `sessions[]` 的 `pinned / unread / state`；删除后 `~/.grok/sessions` 对应目录消失。
- [x] **S6 关闭会话**
  - 操作路径：会话项右键 → 关闭。
  - 期望产物：终止该会话 ACP 进程并释放运行时；活动会话关闭后自动选邻居；未读与状态清理。
  - 取证方式：子进程数下降；`sessions.count` -1；`activeSession` 变成邻居。
- [x] **S7 未读与通知**
  - 操作路径：后台会话完成一轮 / 报错 / 等待审批；窗口失焦。
  - 期望产物：非活动会话在左栏加未读点与计数；等待审批的会话有醒目状态；窗口失焦时任务栏闪烁或系统通知（可关）。
  - 取证方式：probe `unread[]`；失焦时 `notified=true`。
- [x] **S8 重启恢复**
  - 操作路径：选中工作区 B 的会话 2 → 退出 → 重启。
  - 期望产物：恢复工作区 B 与选中会话；布局文件记录 `activeWorkspaceId` / `activeSessionId`；历史分页位置不要求持久。
  - 取证方式：重启后 probe `activeWorkspace` / `activeSession` 与退出前一致。

### E 组 · 支撑项

- [x] **E1 agent 进程上限与空闲回收**：多工作区多会话会放大进程数；加 `maxAgentProcesses` + 空闲超时回收；被回收会话再激活走 `session/load` 恢复。取证：probe `agentProcesses` 峰值与回收后数量。
- [x] **E2 取证脚本改造**：现有 `41` 系列按「主区四选一」写死，改为三列 bounds + 右栏 tab 断言；新增 `42-layout-three-column` / `43-multisession`，覆盖 1440 / 1200 / 1024 / 900。
- [x] **E3 `--cwd` 语义迁移**：迁移期仍表示「首个工作区」，配合 W7 转发。取证：`run.ps1` 起窗后 probe `cwd`。
- [x] **E4 数据迁移**：旧 `coax-workspaces.json` 的 `recent` 升级为新结构，升级前写 `.bak`；文件不可解析时按空注册表启动并保留原文件。
- [x] **E5 退出守护**：关窗时逐个释放会话（ACP 连接 / agent 子进程 / PTY），落盘未完成状态；崩溃残留由下次启动清理。取证：退出后进程与子进程归零；重启后会话列表无残留运行态。

### 2026-11-14 R7 代码状态（仍未打勾，等待真实窗口取证）

判定口径不变：下面是「代码已接线」的清单，补齐 `--shot` / probe 证据后再把上方条目改成 `[x]`。
R7 的 `dotnet build desktop\Coax.Desktop\Coax.Desktop.csproj -c Debug` 通过（0 error）；本轮按用户约束
未启动应用、未跑 `--shot` / probe，因此尺寸、进程数与回放类证据仍待补。

| 组 | 代码已落地 | 尚未做 / 待取证 |
|---|---|---|
| L | L1 三列栅格、L2 两个拖动柄（含双击复位）、L3 收缩链、L4 rail 折叠、L5 窄窗自动折叠、L6 右栏页签（关闭保挂载 + 右键关闭/关闭其他/全部关闭，`MainWindow.axaml.cs:3482-3510`）、L7 右栏最大化（`DetailsMaximized`；detach 独立窗口并未落地，2026-11-18 全库 grep 无 `DetachedPane` / `Reattach`）、L8 布局持久化（含 `ActiveSessionId`，坏文件不覆盖）、L9 标题档 | L2/L3/L5 的尺寸断言；L7 的新窗口句柄与回嵌后列宽取证 |
| W | W1 注册表（旧 `recent` 升级 + `.bak`）、W2 左栏工作区列表、W3 添加/移除/重命名、W4 进程内切换、W5 每工作区独立运行时（`WorkspaceRuntime` 容器 + VM 级隔离）、W6 全局共享面、W7 单实例转发 | W5 的 `wci.scope` / `changes.paths` 双开取证；W7 的进程数 / 转发探针 |
| S | S1 会话池（`SessionRuntime`，含每会话 `Queue`）、S2 新建会话（新连接）、S3 后台继续收流与未读、S4 历史加载为新会话、S5 历史列表搜索/置顶/重命名/删除 + 标签拖动排序（`MoveSessionTab` + `OnSessionTabList*`）、S6 关闭会话释放进程、S7 任务栏闪烁（`SessionAttention` → `FlashWindowEx`）、S8 选中会话持久化（`LayoutState.ActiveSessionId` 恢复） | S5/S7/S8 的 probe 与失焦 / 重启取证 |
| E | E1 会话进程上限 + 空闲回收（`sessions.maxSessions` / `sessions.idleMinutes`）、E2 取证脚本改造（`42-layout-{1440,1200,1024,900}` 与 `43-multisession` 已写入 `--shot`，`MainWindow.axaml.cs:2224-2276`）、E3 `--cwd` 首工作区语义、E4 数据迁移、E5 退出逐个释放会话 | E2 的实际 probe 产物；E1/E5 的进程数证据 |


### 2026-11-18 r19 真实窗口取证（本轮新补）

证据目录 `docs/evidence/2026-11-18-r19/`；先 publish（`SIZE 156.8 MiB / 224 files / PDB 0`）再采证。
脚本：`harness-shot.ps1`（隔离 home + 两工作区，内置 41/41d/42/43/46/47 探针）、
`harness-workspaces.ps1`（切换 / 新建会话 / 退出 / 不带 `--cwd` 重启）、`harness-title.ps1`。

| 条目 | 本轮取证 | 结论 |
|---|---|---|
| L1 三列根栅格 | `shots/41-layout.probe.txt`：`AppShell=[280,636,4,520]`，`columns sum=1440 balanced=True` | 打勾 |
| L2 拖动柄 | `shots/47-probe.txt`：`pref=640 max=696`、`synthetic dx=-120 → [340,400,4,696]`、`dx=60 → 636`；文件树列宽 340 提交后保留。双击复位未单独测 | 部分 |
| L3 收缩链 | 42 段八档 1600→900：details 520/596/596/516/416/340/520/440；1024 以下 sidebar 收 56。`details=0`（关闭档）未出现 | 部分 |
| L4 左栏折叠 | 980/900 自动 `sidebar=56`；折叠按钮与 `Ctrl+B` 未单独探针 | 部分 |
| L5 窄窗自动折叠 | 980/900 自动收 rail（56）并让 details 回 520/440；手动展开的覆盖层未测 | 部分 |
| L6 右栏 tab | `tabOpen=[workbench:True,files:True,terminal:True,inspector:True]`，`terminals=1` 跨屏稳定；关闭页签保挂载未测 | 部分 |
| L7 最大化 / 独立窗口 | 本轮无探针 | 未取证 |
| L8 布局持久化 | `workspaces-uia.txt`：退出后 `coax-layout.json` 含全局 + 两工作区（宽度 / 页签 / `ActiveSessionId`）；不带 `--cwd` 重启回到 ws-b。损坏 JSON 回退未测 | 部分 |
| L9 标题与页头 | `title-uia.txt`：`title='coax-r19 · 模拟回合 · 请只回复一行：R19-TITLE-OK'`，页头同文 | 打勾 |
| W1 注册表 | `coax-workspaces.json` 为 `version:1` + `path/displayName/lastUsedAt`；`41e-workspace-menu.probe.txt` 列出两行。目录不存在标灰未测 | 部分 |
| W2 工作区列表 | `workspaces-uia.txt`：两行 `249x40@121,300` / `249x40@121,350`。会话数 / 运行中标记未进探针 | 部分 |
| W3 增删改 | 目录选择器与右键菜单本轮未自动化 | 未取证 |
| W4 进程内切换 | 切 ws-a→ws-b→ws-a 全程 `pid=43416`、页头 `RuntimeId` 三次一致；右栏 520→430→520；trace `workspace.switch.end 17.3 / 6.4 / 10.0 ms`、`workspace.layout.restore 1.0 / 0.3 / 0.4 ms`（首次 17.3 ms 略超一帧） | 打勾 |
| W5 独立运行时 | 双开 `changes.paths` / `wci.scope` 未采 | 未取证 |
| W6 共享面 | 本轮无 settings/theme 双工作区探针（X3 已在 r17/r18 覆盖主题一份） | 部分 |
| W7 单实例 | 需要非隔离 home，本轮未跑 | 未取证 |
| S1 会话池 | `43-multisession.probe.txt`：`tabs=1`（本轮只起一个会话） | 部分 |
| S2 新建会话 | 点「启动一个新 agent」后 `children=1`，布局写入 `ActiveSessionId=01a1mock-…-000000000001`；页签数未取 | 部分 |
| S3 后台产出 | 未跑双会话流式对照 | 未取证 |
| S4 历史打开 | 未跑 `--load-session` | 未取证 |
| S5–S7 列表 / 关闭 / 未读 | `45b-scroll.probe.txt`：离开底部时 `unread=1`、跳回后 `unread=0`；重命名 / 置顶 / 删除 / 任务栏闪烁未测 | 部分 |
| S8 重启恢复 | 退出前 `ActiveSessionId` 落盘；重启恢复 ws-b。会话本身未自动载入 | 部分 |
| E1 进程上限 | 未压测 `maxAgentProcesses` / 空闲回收 | 未取证 |
| E2 取证脚本 | `42-layout-three-column.probe.txt` 与 `43-multisession.probe.txt` 均生成且有内容 | 打勾 |
| E3 `--cwd` | 三个 harness 均以 `--cwd <ws>` 起窗，窗口落在该工作区 | 打勾 |
| E4 数据迁移 | 注册表现存 `version:1`；`.bak` 未在本次流程触发 | 部分 |
| E5 退出守护 | 关窗后 `children-before=1 children-after=0 exited=True`；重启无残留运行态 | 打勾 |

上表的「部分 / 未取证」已在 r20–r22 逐项补齐：L2/L3/L7/W7 见 r20，G 组见第十一节，其余见第十二节；
本表保留 r19 当轮的实际边界，不作为当前缺口。

### 2026-11-18 r20 真实窗口取证（L3 / L8 / W7 补齐）

证据目录 `docs/evidence/2026-11-18-r20/`；发布包 `SIZE 157.0 MiB / FILES 224 / PDB 0`（`ELAPSED` 约 30 s）。
`harness-shot.ps1` 连跑三轮均为 `exit=0`、`shot-stderr.txt` 0 字节（115–116 PNG）；L8 / W7 用各自独立的临时 home。

| 条目 | 本轮取证 | 结论 |
|---|---|---|
| L2 双击复位 | `50-layout-interactions.probe.txt`：`before-dbl app=[340,456,4,640]`；双击左柄 → `sidebarPref=280 app=[280,516,4,640] saved=280`；双击右柄 → `detailsPref=720 app=[280,436,4,720] saved=720` | 打勾（连带 r19 的 synthetic 拖动与钳制） |
| L3 收缩链 | `[L3] w=1440 app=[280,436,4,720]` → `w=1200 [280,400,4,516]` → `w=1024 [280,400,4,340]` → `w=900` 手动展开 `[280,616,4,0]`（details 归零，`mounted=True children=2716 tabs=4`）→ 回 1440 `[280,436,4,720]`，偏好 720 未丢 | 打勾；④「压 center」在 `MinWidth=900` 下不可达，实测 center 最低 616 |
| L4 rail | `collapsed=True app=[56,660,4,720] railVisible=True railButtons=7 contentVisible=False`；展开后 `[280,...] railVisible=False railButtons=0 contentVisible=True`；折叠态点 rail 工作区图标 → `cwd=…\ws-b current='ws-b' railVisible=True` | 部分：功能已证，slide / crossfade 动画时长未量化 |
| L5 窄窗 | `narrow-auto [56,920,4,0] railVisible=True`；`narrow-manual [280,696,4,0] center=696` | 部分：手动展开挤压 center（696），未实现「覆盖层压在主区上」 |
| L6 页签保活 | 打开终端 → 切文件页签 → 切回 → 收起再展开右栏，`pid` 三轮一致、`writeErr=''` | 部分：单页签关闭保挂载与右键「关闭其他 / 全部」未测 |
| L7 右栏 | `[L7] maximized flag=True app=[56,0,0,1384]`（center 归零、页签条仍在）；还原 `flag=False app=[56,950,4,430]` | 部分：最大化已实测；detach 独立窗口在代码里不存在（全库无 `DetachedPane` / `Reattach`），仍是缺口 |
| L8 损坏文件 | `corrupt-layout.probe.txt`：`started=True / exited=True / unchanged=True / stillCorrupt=True`，39 字节坏 JSON 前后同哈希 | 部分：首帧即用户布局（无默认跳变）未量化 |
| W1 / W3 | `[W1] registered found=True`；`[W3] renamed store='probe-renamed'`；`[W3] removed stillListed=False dirExists=True`；缺目录 `missing=True meta='目录不存在 · …'` | 部分：旧 `recent` → v1 的 `.bak` 迁移未触发；W3 段未断言进程数 |
| W2 列表 | 首屏流式期间 `[W2] meta='ws-a · 1 个 agent · 1 运行中 · 当前工作区' running=1 dot=True`；未启动行 `meta='ws-b · 双击启动 agent'` | 部分：会话数以 agent 计数呈现，高亮 / 排序有截图无断言 |
| W7 单实例 | `single-instance.probe.txt`：第二实例 `secondExited=True secondExitCode=0`、转发后 UIA 标题变 `ws-b`（`forwarded=True`）、`aliveSameExe=1`、trace `workspace.switch.end 21.3 ms` | 打勾；`--cwd` 转发已证，文件路径转发未单独跑 |

上表标「部分」的 L4 动画时长、L5 覆盖层、L6 关闭保挂载、L7 detach、L8 首帧布局、W1 `.bak` 迁移、
W2 断言与 W3 进程数，均已在 r22 补齐（第十二节）。

**本轮据证据修掉的实现问题**

1. **窄窗 rail 显示错**：列已压到 56，但 `SidebarRail` / `SidebarContent` 绑的是用户偏好 `SidebarCollapsed`（窄窗自动收起时它仍是 false），56px 列里继续排完整侧栏。新增 `SidebarRailShown`，由 `ApplyLayoutColumns` 写「实际生效的折叠态」；实测折叠态 `railVisible=True railButtons=7`、展开态 0。
2. **单实例被 `CHATACP_HOME` 整体关掉**：原来只要设了隔离 home 就允许任意多开，第二实例直接开新窗口（`secondExited=False`）。改为按配置组隔离：同一 home / 同一 `--shot` 目录共享一个互斥体与管道，不同组互不影响。
3. **右栏页签集合的 `Collection was modified` 崩溃**（间歇、退出时）：`RefreshDetailsTabs` 逐条 `Remove / Insert / Move`，容器生成器处理通知期间集合再被改动。改成键序不变时就地更新、变化时整表替换（单次 Reset）。
4. **关机路径的同一类崩溃仍在**（2026-11-18 复现）：栈顶仍是 `PanelContainerGenerator.<OnItemsChanged>…Add`，但这次是 `ShutdownAllAsync` 清空会话 / 页签 / 终端集合时，隐藏中的窗口还挂着绑定。`OnClosing` 的收尾拍先 `DataContext = null`（可视树退订）再 shutdown；复测 `--shot` 全流程 `exit=0`、`shot-stderr.txt` 0 字节、116 PNG。
5. **宽度被过渡列宽改写**：`AdoptDetailsWidthFromLayout` 靠「窗口宽没变而列宽变了」推断拖动，切工作区 / 换内容 / 窗口状态变化时的过渡列宽也会被采纳并落盘。改成只认中缝拖动（`_detailsDragging`，PointerPressed 置位、Released / CaptureLost 清零）。

### 2026-11-18 r20b 切工作区不改列宽（窗口级布局）

用户复测：「切换工作区仍会导致界面布局重置，比如 Chat 面板宽度和右侧面板宽度」。取证确认根因是列宽与右栏开合**按工作区**存，切换时用目标工作区的值覆盖窗口列宽；不是窗口尺寸或持久化写入的问题。

| 场景 | 本轮取证 | 结论 |
|---|---|---|
| 夹具三工作区（全局 818 开；条目故意写 698 / 430 关闭 / 1241） | `start app=[280,725,4,818]` → 拖中缝 `[280,605,4,938]` → 拖左柄 `[340,545,4,938]` → `to-ws-b` / `to-ws-c` / `back-home` 全部 `[340,545,4,938]`，`window=938/True` 不变；页签仍按工作区恢复（`ws-c tab=1`、`ws-a tab=0`） | 列宽 / 开合窗口一份，切工作区不动 |
| 用户真实配置副本（全局 720 关；条目 698 / 720 关 / 1241） | 四次切换列宽始终 `[.., .., 4, 0]`、`pref=720 open=False`；只有 `wsTab` 随工作区变（`ChatACP=1`） | 同上；`harness-layout-real.ps1` |
| 启动取值 | 第二次起窗 `start app=[.., 818]`（ws-a 条目里写的是 698） | 首帧取窗口值，不读旧的工作区宽度 |

复跑：`harness-layout-switch.ps1`（夹具）、`harness-layout-real.ps1`（真实配置副本），判据行都在
`00a-layout-roundtrip.txt`；`COAX_PROBE_LAYOUT_SWITCH=1` 先拖两条中缝，`COAX_PROBE_LAYOUT_ONLY=1` 跑完即退出。

### 2026-11-14 R8 复测缺陷（R9 已修）

用户在真实窗口复测到四项，加上本轮同类排查。R7 表里 `L2` / `L6` / `W5` / `S4` 的口径据本轮复核修正：
代码在场，但行为未达标；下列条目修好后，对应 R7 行才可打勾。

- [x] **W5a 多工作区同时驻留**：`OpenWorkspaceInProcess` 换 VM + `ShutdownAsync` 旧 runtime（`MainWindow.axaml.cs:2902-2917`），会话不能跨工作区并存；`SessionRuntime` 无工作区字段。取证：两工作区各一运行中会话，来回切换 pid 不变、行数连续。
- [x] **L2a 布局上限按窗口求值**：`SidebarMax=420` / `DetailsMax=520` 硬夹（`MainWindow.axaml.cs:3260-3263`、`Views/MainWindow.axaml:430/435/482`）；全屏下中栏 1000+。取证：2560 宽把 sidebar 拖到 700、details 拖到 1100。
- [x] **L2b 拖拽折叠 + 窄窗提示**：sidebar < 120 收 rail、details < 240 关闭；窄窗放不下时给提示（现在列宽被置 0 但 `DetailsOpen` 仍为真，`MainWindow.axaml.cs:3312-3322`）。
- [x] **L6a 面板入口归属**：rail 三键控制右栏（`Views/MainWindow.axaml:699-710`）；页头动作行在第 4 列（`:587-610`）控制中栏，并把窗口钮挤到左侧。
- [x] **S4a `session/load` 与基线对齐**：能力位、`ResolveLoadCwd`、非空 `mcpServers`、`_meta.sessionId`、`session/new` 兜底（`desktop/Coax.Acp/GrokSession.cs:364-386`、`GrokModels.cs:263-274`）。
- [x] **S4b 历史列表可靠性**：`GrokSessionDisk.ListSessions` 漏拷 `LoadCwd`（`server/ChatACP.WorkerServer.Core/Acp/GrokSessionDisk.cs:281-292`）；`LoadSessionPageAsync` 吞异常、`_sessionsLoading` 无 `finally`（`MainWindowViewModel.cs:4104-4117`）。
- [x] **S4c 回放完整性**：实测 `session/load` 回放 131 条且没有 `tool_call_update`；首屏只渲染最近 60 行（`MainWindowViewModel.cs:1198`、`:1278`）。

**R9 实现记录（2026-11-14）**

- 多工作区驻留：`Services/WorkspaceHost.cs`（按 cwd 缓存 VM）+ `MainWindow.OpenWorkspaceInProcess`
  改为换视图，不再 `ShutdownAsync` 旧 VM；关窗 `ShutdownAllAsync` 统一收尾。
- 布局按工作区：`LayoutState.Workspaces` 只记 `DetailsTab / DetailsKinds / ActiveSessionId`；
  列宽与右栏开合是窗口一份（`LayoutState.DetailsWidth / DetailsOpen`），切工作区不改列宽。
  旧文件里每工作区的 `DetailsWidth / DetailsOpen` 只为兼容读取保留，不参与恢复
  （2026-11-18 修正：按工作区恢复宽度会让每次切换都把面板改成另一块工作区的值）。
- 布局上限：`SidebarMaxFor` / `DetailsMaxFor` 按窗口求值；XAML 去 `MinWidth / MaxWidth`；
  拖 sidebar < 140 收 rail、details < 240 折叠；窄窗提示条；文件树列宽入 `LayoutState.FileTreeWidth`。
- 面板归属：rail 只留「右栏」开关；页签条是唯一入口；页头动作行移中栏右缘；窗口钮在最右。
- 历史会话：`GrokSession.LoadSessionAsync` 对齐基线（能力位 / `ResolveLoadCwd` / 非空 `mcpServers` /
  `_meta.sessionId` / 回退 `session/new`）；`runtime.SessionId` 回填；`ListSessions` 补 `LoadCwd`；
  分页 `try/finally` + 提示卡片；回放窗口 2000 行 + 工具行「历史回放」收尾。
- 全局服务：VPN 改进程级共享（`VpnService.Shared`）；MCP 与自动化仍按工作区（取舍见主文档 §5.7.5 第 7 条）。
- 验证状态：`dotnet build ... -c Debug` 通过（0 Error）；真实窗口行为（切工作区 pid / 历史会话首屏 /
  大宽度拖拽）尚未取证，按用户本轮约束未启动应用。

### 不做（2026-11-14）

- `not-planned` dsh 本体与 `dsh.stop`。
- `not-planned` 扩展机制：`reloadExtensions`、`agents.json` 的 `extensions` 块。
- `not-planned` 音乐面板 `music.show`。

---

## 七、视觉效果与交互打磨（2026-11-17 新增）

依据：`agent.md` §2.2 / §2.4 的 token 与 9 点清单，以及 ChatACP 的视觉批次提交：`50e25fe`（对照 cindy / dsh
的视觉打磨）、`ff47d36` / `3566de3`（成熟度轮）、`3826a53`（滚动三态）、`91664bb` / `5d38469`（历史渲染窗口）、
`e276b15`（工具行稳定 key）、`055b949`（工具整段折叠）、`97d765e` / `22cb200`（附件缩略图与回合末卡片）、
`e441936` / `c4ef7eb` / `3f5ecdb`（思考行）、`67ee131`（流式 markdown 与文件链）、`38db024` / `051be7e` /
`f645fab`（追问卡）、`696c8b1`（已写徽标）、`e71a73e`（Workers Hive）、`500c045` / `1171876` / `d250131` /
`93fef63`（Plan 与 Goal）、`7a6c25e`（状态栏 MCP）。

判定口径：本轮按用户约束未启动应用、未跑 `--shot` / probe，所以本节以**源码值级证据**为主（token / 尺寸 /
圆角 / 缓动 / 结构可与 nx 逐值比对）。`[x]` = 静态值与结构对齐且无已知行为缺口；`[~]` = 已实现但有已知差距，
或必须真实窗口才能判定；`[ ]` = 未实现。四列仍按约定：操作路径 → 期望产物 → 取证与现状 → 状态。

### V1 基础观感（9 点清单）

| 操作路径 | 期望产物 | 取证与现状 | 状态 |
|---|---|---|---|
| 打开任意界面，缩放字号 / 切主题 | 文本灰度 AA，独立 `PopupRoot` 里的浮层同样平滑 | `Controls/CoaxTextRender.cs` 用附加属性声明 `Antialias` / `Hinting=None`；`CoaxControls.axaml:36-52` 覆盖 TextPresenter / SelectableTextBlock / TextBox / PopupRoot；注释记实测 R−B 标准差（参考 3–6，Coax 曾 56–59） | `[x]` |
| 滚动任意列表 / 会话流 | 10px 槽 + 2px 透明边把可见 thumb 收成约 6px，fg 22% → hover 34%，轨道透明 | `CoaxControls.axaml:2865-2875`（槽 / thumb / hover）与 `:3623-3630`（模板 Thumb）；值与 `next.css:170-181` 一致 | `[x]` |
| 悬停页头动作键 | 图标钮静止无可见描边，hover 才浮出底色与细边；激活态保留描边 | `Button.iconBtn` 基态 `BorderBrush=Transparent`、`Opacity=.82`（`CoaxControls.axaml:211-224`），`pointerover` 才给 `CoaxFg14` 边与 `CoaxFg09` 底；`isActive` 变体见 `:2698` | `[x]` |
| 打开菜单 / 浮层 | 12px 容器圆角、5px 内边距、行圆角、0.97→1 / 140ms scale-in、inset 顶高光 | `Border.menuPop`（`:240-271`）基态 `translate(0,4px) scale(.98)`，`.shown` 推回；`DoubleTransition` + `TransformOperationsTransition`，`SplineEasing(.16,1,.3,1)`、`Duration 0:0:0.14`；`overlayCard.menu` 取 12 / 10（`:1990`） | `[x]` |
| 阅读会话流正文 | 气泡内边距 9 / 14、正文行高 1.6、代码块 8px 圆角与 5 / 10 头部内边距、行内码不铺底 | `Border.bubble` `Padding=14,9`（`:297-300`）；`CoaxFsChatLine = ChatFontSize × 1.6`（`MainWindowViewModel.cs:5774`）；`Border.mdCode` 圆角 8（`:2076-2082`）、`mdCodeLang` padding 10,5；`Run.mdInlineCode` 只给色不给底（`:2126`） | `[x]` |
| 等待模型输出 | 2026-09 曾要求 7×14 品牌色块状光标 + 1.1s step 闪烁；2026-09-04 用户要求移除 | ChatACP `3826a53` 后已无 caret（`useScrollLifecycle.test.ts:409-411` 断言不再产出），BusyCursor / msg-enter 也移除；COAX 同样不渲染光标块、无忙碌弹跳点 | `[x]`（按现行期望） |
| 空会话 / 空面板 | mark 后 accent 椭圆辉光，空态「发亮」而非只有线框 | `CoaxControls.axaml:776-866`：`.emptyMarkGlow` 3.2s、`.emptyMarkRing` 12s、`.emptyMarkGlyph` 2.4s；workers 空态同族 | `[x]` |
| 悬停 / 展开 / 入场 | 禁 `transition-all`；入场 ease-out，状态切换 base | 全表只有 12 处过渡声明，均按属性单列（Opacity / RenderTransform / Background 等），无整对象过渡 | `[x]` |
| 打开模态 / 设置 / Diff 全屏卡 | 模态 scale(0.97→1) + 6px 位移，200ms ease-out | `Border.overlayCard` 基态 from 值 + `.shown` 推 to 值（`:1955-1999`）；模态 16 / 18，菜单档 12 / 10 | `[x]` |
| 选中正文 / 输入框文字 | 选区用品牌 accent 30% 混合 | `CoaxControls.axaml` 末尾给 `TextBox` 与 `SelectableTextBlock` 设 `SelectionBrush={DynamicResource CoaxAccent30}`（token 见 `CoaxPalette.cs:341`） | `[x]` |

### V2 会话流渲染

| 操作路径 | 期望产物 | 取证与现状 | 状态 |
|---|---|---|---|
| 模型先思考再回答，中间夹 patch 型工具更新 | 思考→正文→思考分段；patch 型工具行不额外切段 | 对已有工具行的 `tool_call_update` 走 patch 分支，不调用 `FinalizeAssistantTail` / `CloseThought`（`MainWindowViewModel.cs` `UpsertTool` 开头 `isPatch`）；r19 证据 `docs/evidence/2026-11-18-r19/stream-trace.txt` 有 42 条 `tool.patch noclose`（read / edit / execute / delete 各批），切段只剩首帧 `tool_call` | `[x]` |
| 折叠思考行 | 头部显示「思考 Xs」，按 id 起止；回放不补造时长 | `ThoughtRow` 有 `_startedAt/_endedAt` 台账，`MarkDone` 收束，`HeadText` 输出「思考 Xs」；回放构造 `timed: !TargetReplaying`，没有起止就不显示秒数。r19 证据 `shots/19-plan-approved.style.txt:73`：`TextBlock.thoughtHead … text="思考 1s"` | `[x]` |
| 折叠思考行（长思考） | 预览显示**最新**输出（尾部），不是开头 | `ThoughtRow.Preview`：`IsRunning` 时取 `Text` 末 72 字（前缀省略号），结束后取开头；`OnTextChanged` 每次刷新。流式尾部打点见 `docs/evidence/2026-11-18-r19/stream-trace.txt`（`assistant.tail len=59 body=26`，尾部独立成段） | `[x]` |
| 工具连续调用 | 同类工具批折叠（read / list / search / fetch 一族，execute 一族），移窗时整批移除 | `ToolBatchRow.FamilyOf` + `ToolSection` + `CodeText`；`App.axaml:158-203` 批模板；ChatACP `055b949` / `8240666` | `[x]` |
| 打开历史会话 | 回放结束把无 `tool_call_update` 的工具行标「历史回放」，不被占位标题覆盖 | `MainWindowViewModel.cs:1922-1934`（`row.Status = "历史回放"`），R9 记录已复核 | `[x]` |
| 流式输出时观察窗口顶部 | 历史窗口头冻结，仅用户输入时裁剪，新消息不闪 | `OnRowsChanged` 的 Add 分支：非用户输入时上限是 `RowWindow * 3`，用户输入才收回 `RowWindow`；裁剪记 `rows.trim` 打点。r19 `stream-trace.txt` 全程 0 条 `rows.trim`（流式期间窗口头未动），用户输入时正常回收 | `[x]` |
| 模型流式输出 Markdown | 已封口块冻结、尾部走纯文本，回合结束同容器收尾 | `AssistantRow` 拆 `BodyText`（空行/围栏外的已封口段，交给 `MarkdownBlock`，文本不变不重建）与 `TailText`（纯文本 `TextBlock`）；`FinalizeStreaming` 在正文→思考/工具/用户/回合末把尾部并入正文。r19 `stream-trace.txt`：`assistant.tail len=59 body=26 text=86` → `assistant.finalize len=688` | `[x]` |
| 打开长历史会话 | 首屏最近 N 行 + 「加载更早」翻倍；回放先放大窗口再收尾 | r22：`RowWindow` / `ReplayRowWindow=2000`；`HasEarlier` 改按窗口起点判定，`LoadEarlier` 每次把窗口翻倍并整批补头部。真实窗口 3000 轮（6000 行）回放：`[V2.5] opened rows=6000 shown=2000 earlier=True` → 两次「加载更早」`shown=4000` → `shown=6000 earlier=False`；trace `replay.finish.build.begin rows=6000 shown=61` → `replay.finish.build.end 9.3ms` | `[x]` |
| 会话流滚动 / 切会话 / 回放 | 48px 粘底阈值、未读浮动、切会话与回放不误判离开底部 | r22：`FollowThreshold=48`；`ChaseStep` 每帧吃 25% 剩余距离，并在离开底部时立刻收手（本轮修掉「上翻被追帧拉回」）；未读浮标按行计。真实窗口：上翻 `[V2.8] up+… atBottom=False chase=False`、新行 `new-row+80 atBottom=False unread=1 show=True text='1 条新消息'`、跳回 `back atBottom=True unread=0 show=False` | `[x]` |
| 空闲会话最后一条是 JSON | 换成 YAML 形状树 + 单图标复制，主题 token 渲染 | `ToolSection.IsJson` 走 `Border.jsonCard`：内层 `TextBlock.mono.jsonTree` 渲染 YAML 形状树（键值缩进、数组 `-` 序列、`{}/[]` 成行），右上 `Button.iconBtn.jsonCopyBtn` 复制原始 JSON 回剪贴板。r20 证据 `docs/evidence/2026-11-18-r20/shots/00s-json-card.style.txt`（`jsonTree [0,0 504x182] fg=#FFCCCCCC fs=12 font=Cascadia Mono text="servers: - name: chatacp-context tools: 4 …"`、`jsonCopyBtn [486,0 18x18] opacity=0.82`）与 `00s-json-copy.probe.txt`（`realized=True sectionIsJson=True bodyLen=217 clipboardLen=217 clipboardError=''`） | `[x]` |

### V3 卡片与消息

| 操作路径 | 期望产物 | 取证与现状 | 状态 |
|---|---|---|---|
| 追问卡多题 | dots + 已完成态 + 「第 N / M 题 · 已答 K」+ 上 / 下一题 | `ElicitationCardRow.Dots / ProgressText / GoTo / Prev / Next`；dots 样式 `CoaxControls.axaml:3196`；ChatACP `051be7e` | `[x]` |
| 追问卡选项 | choice 字段追加「Custom / Other」行，选中后可输入自由文本 | `ElicitationFieldViewModel` 为 choice 字段追加保留 id `__custom` 的选项；选中后 `IsCustomActive` 显示自由文本框，`Value` 回传该文本。r19 证据 `shots/00e-elicit-option.style.txt:121`：第四个选项 `text="Custom / Other"` | `[x]` |
| 追问卡多选 | `multiselect` 渲染 checkbox 组，答案按数组回传 | 字段模型新增 `IsMulti / IsSingleChoice`；多选渲染 `CheckBox`（`IsChecked={Binding IsActive}`），`Value` 返回 `IReadOnlyList<string>`，`ToJson` 写 `JsonArray`；解析端把 `type=array + items.enum/oneOf` 归一成 `multiselect`，MCP `ask_user` 不再把 multiselect 降级成 string。本轮 mock 表单只覆盖 select/text，该行按源码值级判定 | `[x]` |
| 提交 / 拒绝追问或权限卡 | 卡片收起为结果文案，动作按钮不再可点 | `ElicitationCardRow.IsResolved` / `ResolvedText`，选项与表单 `IsVisible="{Binding !IsResolved}"`（`App.axaml:404`、`MainWindowViewModel.cs:4201-4281`）；ChatACP `e6876fa` | `[x]` |
| 发送带图消息后回看 | 用户气泡回显附图缩略图，纯图片消息不出现 `(N image)` 占位 | `UserRow` 持有 `Images`，气泡模板在正文前渲染 `WrapPanel` 缩略图（`App.axaml` `Border.msgThumb`）；发送路径不再拼「（图片）/N 张图片」，纯图消息正文为空。按源码值级判定 | `[x]` |
| 工具 / MCP 返回图片 | 详情里能看到图片（缩略或灯箱），不只一行路径 | r22：`McpHost` 解析工具结果 `content` 数组中的 `{type:"image",mimeType,data}` 成 `ToolSection.Image`，`WorkerPool.ToolOutputOf` 同步；真实窗口 `[V3.6] mcp status=200 content=text+image image=True mime=image/png data=12 text=1` | `[x]` |
| 查看 Goal / TODO | 右上角浮动胶囊合并 Goal 与 Plan；Goal 行点击即开关（active/done → 灰色 cancelled，可再点恢复），消息气泡同步灰化 | r22：Goal 从 Plan 首行推导（`GoalText` / `GoalCancelled` / `GoalOpen`），胶囊点击开关浮层、Plan 行点击切三态。真实窗口 `[V3.7] hasPlan=True goal='整理语言设置' cancelled='cancelled' pillDim=True rowCancelled='cancelled' restored='in_progress' rowRestored='in_progress' open=True entries=2` | `[x]` |
| agent 连发 planUpdate | 同一计划行原地刷新，高度不抖、顺序不跳 | `PlanRow.Update` 按序复用已有条目（改 `Content/Status/Priority` 并通知计数），只在尾部追加/裁剪；`PlanEntryViewModel` 改为可变属性。`ApplyPlan` 找到最后一行 `PlanRow` 就原地刷新，不再移除后追加 | `[x]` |
| 点击 Markdown 里的文件引用 | `path:line` 在应用内打开查看器并定位，而不是交给外部程序 | `MarkdownBlock.OpenLink`：http/https/mailto 仍走 Launcher；本地路径先解析成绝对路径、剥掉 `:line` 后缀，文件存在就抛 `FileRefInvoked`（窗口的 `OnMarkdownFileRef` 打开文件查看器），不再 `Process.Start`。按源码值级判定 | `[x]` |
| 查看代码变更 | ChatACP 的 flick 扩展把 diff 内联进聊天流，变更条只读 | COAX 没有 flick 扩展；等价能力走 C4 hunk 级审阅与 Keep / Undo 条（`28b` 批次证据），形态不同 | `[x]`（等价） |

### V4 面板与状态

| 操作路径 | 期望产物 | 取证与现状 | 状态 |
|---|---|---|---|
| 打开 Workers 面板 | Hive 风：duty 徽标 / 胶囊配色，转录贴底不遮忙碌三点 | r22：worker 转录新行到达即 `Post(ScrollToEnd, Background)`。真实窗口：`[V4.1] transcript offset=4420 max=4420 atEnd=True viewport=622 extent=5042 tabs=1 headVisible=True dot=bottom=139 transcriptTop=168 dotAbove=True`（80 行转录贴底，忙碌点仍在转录区之上） | `[x]` |
| worker 写了很多文件 | 已写文件收成徽标 + 弹层，不铺满面板 | `WorkerRow.WrittenFiles` 从 `WorkerListItem.WrittenFiles` 取路径；列表行只在标题旁显示 `✎ N` 胶囊，点击弹出文件清单（`Button.writesBadge` + `Flyout`），悬停给前 12 条 | `[x]` |
| 悬停状态胶囊 | 提示里附「MCP 服务（N）」及服务名 | 新增 `StatusTip`：会话状态行 + `MCP 服务（N）：chatacp-tools / context / wci / workers`（未启动时写「MCP 服务（0）：未启动」），页头胶囊 `ToolTip.Tip` 已改绑；`StatusText` 变化与工作区切换都会通知 | `[x]` |

### 视觉项排期建议

r22 清掉最后三条 `[~]`（V2.5 长历史分页、V2.8 滚动三态、V4.1 Workers 贴底）与 V3.6 的 MCP 结构化图片块、V3.7 的 Goal；第七节至此全部 `[x]`。

---

## 八、下一批判定顺序

2026-10-21 批次已关闭 A19 / A21 / B3 / B4 / C1 / C4 / G1 与当时编号 R5（窗口与分栏）的判定项。

2026-11-14 起的主线是第六节：

1. Phase 1：L1–L4、L8、L9（三列壳 + 持久化），随后 L5–L7。
2. Phase 2：W1–W4，随后 W5–W7。
3. Phase 3：S1–S4，随后 S5–S8。
4. Phase 4：E1 / E2 随阶段并行，E3 / E4 在对应阶段收尾。
5. R8 复测缺陷（2026-11-14）：W5a 与 L2a/L2b/L6a 先做；S4a–S4c 随后（详见「2026-11-14 R8 复测缺陷」）。

并行小项（不占主线）：

1. A7 / A8 / A22 三行「部分已有」的体验差距（diff 到宿主、子代理详情、通知下拉语义）。
2. E3 Keep → 决策记忆联动（未核实）。
3. P2：Markdown 脚注 / HTML、代码块语言标签与切换；终端多标签 / 分屏。
4. 第七节视觉缺口：V2.3 / V2.6 / V2.7 / V3.2 / V3.3 / V4.2 先做；V3.5–V3.7 与 A15 / ReviewLoop 同批。

2026-11-17 追加：第九节（X 组）排在上述 Phase 之前 —— 它是切换延迟与主题重复应用的根因项。

2026-11-18 追加：第十节（G 组）是横切架构项，G1 / G3 / G4 先做（它们同时压住输入卡顿、滚动抖动与
后台解码）；其余可随对应面板的改动顺带落地。

2026-11-18 追加：第十一节是 G 组的旁证（9 条已满足、4 条部分、2 条未做），已满足项不再重复排期。

---

## 九、分层与生命周期（2026-11-17，用户第 6/7 条需求）

用户原话（验收基准，不改写）：

> 应该只需要为实际启动的 agent 启动 vm，没有 agent 启动时只需要界面
>
> 且 vm 应该只与底层 agent 绑定，与界面内容无关，所有 agent 共用一个主题，所有右侧边栏也共用一个主题

### 现状基线（2026-11-17 r15 实测，QPC 时基）

| 阶段 | 冷切换（首次进 ws-b，新建 VM） | 热切换（已驻留） |
|---|---|---|
| `workspace.switch.ensure` | 48.2 ms（其中 VM 构造 17.7） | 6.8–8.5 ms |
| `hook.tree`（`SyncWorkspaceSelection` → 读 `coax-workspaces.json` 重建左栏） | 5.8 ms | 5.7–8.6 ms |
| `hook.layout`（`RestoreLayoutFor` → 命中即 `LayoutStore.Save` 写盘） | 5.0 ms | 3.5–4.1 ms |
| `hook.chrome`（`ApplyWorkersResources` 每次克隆资源字典 + 壁纸重挂） | 7.6 ms | 4.0–4.6 ms |
| `Hook` 合计 | 25.8 ms | 18.5–19.9 ms |
| `workspace.switch.end`（同步总计） | 114.0 ms | 42.7–44.9 ms |
| 切走前的 `SaveLayout()`（同步 tmp+rename 写盘） | 未单独打点，含在切换总时 | 同左 |

结论基线：当前是「每个工作区一份完整 VM + 每次切换重读注册表 / 重写布局 / 重克隆主题资源」，
所以热切换停在 40 ms 档，`hook.chrome` 不为零。证据：`docs/evidence/2026-11-17-r15/05-switch-latency.txt`。

### X 组 · 分层与生命周期

- [x] **X1 空工作区不建运行时**
  - 操作路径：启动（不带 `--prompt`）→ 直接切到一个从未起过 agent 的工作区。
  - 期望产物：只换视图与布局；不构造 `WorkspaceRuntime`（文件树 / 终端 / WCI / worker 池 / VPN 客户端 / 自动化调度），不建 PTY，不扫 git status。
  - 取证方式：trace 里该工作区段无 `vm.runtime.built` / `vm.ctor.*`；probe `runtime.built=false`；进程内 PTY 数与 loopback 监听数不变。
  - 现状（2026-11-18 r18）：**整项达标**。运行时按需建（`Runtime => _runtime ??= BuildRuntime()`）；
    S4 之后窗口只有一份 `MainWindowViewModel`，工作区只是一份 `WorkspaceState` 数据，空工作区切过去不再构造任何 VM。
    证据 `docs/evidence/2026-11-18-r18/02-lazy-runtime.txt`：两个空工作区来回切，`empty.children=0`、`bridge-manifest=0`、
    `mcp-manifest=False`、`runtime-built=0`、**`vm-ctor=1`**（进程内只此一份）。
- [x] **X2 loopback 服务按 agent 启动**
  - 操作路径：空工作区 → 发首条消息 / 双击工作区行起 agent；关掉该工作区最后一个 agent。
  - 期望产物：`HostToolBridge` 与 `McpHost` 在该工作区首个 agent 启动时才绑定端口；最后一个 agent 关闭后随该工作区运行时收尾（`host-bridge.json` 不残留活端口）。
  - 取证方式：空工作区 probe `bridge.running=false` / `mcp.running=false` 且 `netstat` 无该进程监听；起 agent 后变为 true；关闭后回到 false。
  - 现状（2026-11-18 r17）：启动侧 `EnsureServicesStarted()` 只在 `StartAsync` / 工作流 / worker 创建时调用；
    收尾侧新增 `StopServicesIfIdleAsync()`（会话运行时清空后停两个监听），`HttpListener.Close()` 释放 http.sys 前缀注册。
    证据 `docs/evidence/2026-11-18-r17/06-last-agent-stop.txt`：关闭前 `bridge=1 mcp=True children=1` 且两个 url `http=200`；
    关闭后 `bridge=0 mcp=False children=0`、`netstat listening=0`、`netsh-url hits=0`、两个 url `http=DOWN`，trace 有 `services.stop.begin/end`。
- [x] **X3 主题全进程一份**
  - 操作路径：切工作区 / 切 agent / 新建窗口。
  - 期望产物：`uiTheme` + `workersUiTheme` 只解析一次；切工作区不调用 `ApplyThemeByName`、不读主题包 zip、不解码壁纸，`DetailsFrame.Resources` 不重新克隆。
  - 取证方式：trace 中热切换段无 `theme.resolve.begin` / `theme.cache.hit`；`ApplyWorkersResources` 段
    （`hook.chrome` 减 `hook.chrome.narrow`）≤ 0.5 ms —— `hook.chrome` 本身是从 `hook.begin` 起的累计值，含前置
    `hook.tree/layout/wallpaper/panes`，只作参考；换主题后所有窗口同一帧内一致。
  - 现状（2026-11-18 r17）：主题解析 / 壁纸解码 / `WorkersResources` 全部移进进程级 `ShellTheme.Shared`，VM 只转发绑定；
    `Theme.Apply` 同 key 且已应用时立即返回（不读盘、不重解析、不重克隆）。
    证据 `docs/evidence/2026-11-18-r17/08-switch-bench-a.txt` / `08-switch-bench-b.txt` 与 `10-theme-trace.txt`：
    热切换 `workers.res.skip 0.00`；累计 `hook.chrome` 0.3–0.6 ms（两轮 26 次采样，单次 0.6），
    `ApplyWorkersResources` 段本身（`hook.chrome` − `hook.chrome.narrow`）0.0–0.1 ms；切工作区没有 `theme.resolve`。
    新 VM 的构造仍调 `ApplyThemeByName`，但命中已应用状态后立即返回（不读盘、不重克隆）。
- [x] **X4 右栏单实例**
  - 操作路径：在 A 工作区开终端页签、调宽右栏；切到 B 工作区再切回。
  - 期望产物：右栏控件树只有一份，切工作区只换数据与宽度/页签状态；终端页签的 `TerminalHost` 实例 id 不变；A 的宽度与页签在切回时原样恢复。
  - 取证方式：probe `details.tree.identity`（同一实例标记）与 `details.tabs` / `details.width` 前后对比。
  - 现状（2026-11-18 r17）：`DetailsFrame` 是 XAML 里唯一一份外框；终端视图改为按「工作区 + 页签 id」缓存，
    切走只脱离面板、切回挂回同一个控件（此前按页签 id 缓存并在切换时整组清空，跨工作区重名会串）。
    证据 `docs/evidence/2026-11-18-r17/07-details-identity.txt`：五次 Hook 的 `frame=0172ebba` 一致；
    ws-a 两次 `tabs=3 width=560 term-1=01570f58`，ws-b 两次 `tabs=2 width=430 term-1=0060539b`。
- [x] **X5 Agent VM 只绑 agent**
  - 操作路径：同一工作区开两个 agent，来回切换；再切工作区。
  - 期望产物：会话流 / 工具行 / 权限与追问 / 模型与思考强度 / 回放进度 / 用量归 Agent VM；Shell 只持有主题、布局、工作区注册表、右栏状态。切 agent 只换中栏 `DataContext`，侧栏与页头不重排。
  - 取证方式：trace 中切 agent 无 `hook.*` 段；侧栏 `Bounds` 与页头文本前后完全一致。
  - 现状（2026-11-18 r18）：**整项达标**。
    agent 侧：同一工作区两个 agent 来回切只出 `agent.open` / `session.activate`，无 `hook.*`；
    侧栏「新 agent」按钮 `277x28@611,418`、首行 `233x40@627,552`、页头 Chat 键 `64x28@898,314` 三次快照完全一致
    （`docs/evidence/2026-11-18-r17/09-agent-switch.txt`）。
    工作区侧：窗口 `DataContext` 固定为唯一一份 `MainWindowViewModel`（S4），切工作区只把目标 `WorkspaceState`
    挂到同一个 VM 上；trace 里 `window.datacontext first` 只在启动出现一次，`vm.ctor.done` 只有一条。
    左栏与页头锚点（新 agent 键 / 添加工作区 / rail 收起键 / 工作区名 / 就绪）的几何与 UIA `RuntimeId` 三次快照完全一致，
    右栏按工作区恢复自己的宽度（560 / 430，UIA `Tab` 元素几何实测）。
    证据 `docs/evidence/2026-11-18-r18/04-shell-split.txt`。
- [x] **X6 切换耗时 ≤ 一帧**
  - 操作路径：1440×900，两个已驻留工作区来回切 10 次。
  - 期望产物：`workspace.switch.end` ≤ 16.7 ms（60 Hz 一帧），且 `workspace.switch.idle` 与 `end` 之差 ≤ 一帧；空工作区切过去无 `vm.ctor.*`。
  - 取证方式：`harness-switch-latency.ps1` 取 QPC trace，10 次取中位数与最大值。
  - 现状（2026-11-18 r18，两轮各 14 次、热切换各 10 刀，全部归档）：**每一刀都在一帧内，首次切换也进帧**。
    轮 A：热切换中位 5.0 ms、最大 5.9 ms，首次切换 13.9 ms；轮 B：中位 4.8 ms、最大 5.4 ms，首次切换 13.7 ms。
    计时口径为「用户看到的那一帧」：`workspace.switch.end` 加上紧随其后的 `workspace.layout.restore`
    （重排列在 S4 里挪到装完后一拍，harness 已把两段相加）。
    证据 `docs/evidence/2026-11-18-r18/01-switch-bench-a.txt` / `01-switch-bench-b.txt`（含 `warm-all` 全量）。
    空工作区切换无 `vm.ctor`：见 `02-lazy-runtime.txt`（`vm-ctor=1`）。

### 边界判定（2026-11-17 定）

| 归属 | 内容 |
|---|---|
| Shell（每窗口一份，`DataContext` 不换） | 主题与字体、窗口 bounds、三列几何、左栏工作区树、页头/标题、浮层、右栏控件树与每工作区状态 |
| Workspace services（按工作区一份，按需创建） | 文件树 / 文件查看器 / 终端 PTY / WCI / 记忆与变更台账 / 自动化 / VPN；`HostToolBridge` / `McpHost` 随该工作区首个 agent |
| Agent VM（每个实际启动的 agent 一份） | 会话流、工具行、权限与追问、模型与思考强度、回放与用量、未读 |

### 实施顺序

1. **S1 切换路径去同步 I/O**：布局改为「先改内存、空闲落盘」；`SyncWorkspaceSelection` 改为内存标记（集合有变化才回读注册表）；`ApplyWorkersResources` 同一主题源跳过克隆。（已完成，r16）
2. **S2 空工作区不建运行时**：`WorkspaceRuntime` 改为按需（首个 agent / 终端 / 文件树请求才建），服务启动随 agent。（已完成，r16 启动侧 + r17 收尾侧）
3. **S3 主题与右栏提到 Shell**：主题与右栏资源挂窗口级一份，工作区只保留宽度/页签状态。（已完成，r17：`ShellTheme.Shared` + 右栏单实例）
4. **S4 Agent VM 拆分**：`MainWindowViewModel` 退化为窗口级 Shell（固定 `DataContext`），每个工作区只保留一份 `WorkspaceState` 数据，切工作区只换这份引用。（已完成，r18）

S1 / S2 完成后按 `harness-switch-latency.ps1` 出前后对比；S3 / S4 每步都要 `hook.*` 归零与侧栏 `Bounds` 不变的证据。

### 实施记录与证据（S1–S4）

| 步骤 | 关键改动 | 结果 | 证据 |
|---|---|---|---|
| S1 切换去同步 I/O（r16） | 布局改为「先改内存、`DispatcherPriority.Background` 合并落盘」；`SyncWorkspaceSelection` 不再回读注册表；`WorkspaceLauncher` 改线程池单写者；同一 `WorkersResources` 跳过克隆 | Hook 19.9→4.5 ms；热切换中位 15.2 ms（最大 48.4 ms，剩余成本是 `DataContext` 换绑） | `2026-11-17-r16/03-switch-bench.txt` |
| S2 服务按 agent 启动（r16 / r17） | `StartDeferredStartup` 不再起 bridge / MCP / VPN；`EnsureServicesStarted()` 幂等；最后一个 agent 关闭调 `StopServicesIfIdleAsync()`，`StopAsync` 补 `Close()` 释放 http.sys 前缀 | 空工作区无清单、无子进程、无监听；关最后一个 agent 后 `bridge=0 mcp=False`、`netstat listening=0` | `r16/02-empty-workspace.txt`、`r17/06-last-agent-stop.txt` |
| S3 主题与右栏提到 Shell（r17） | `ShellTheme.Shared` 统一解析、壁纸与 `WorkersResources`；`Theme.Apply` 同 key 直接返回；终端视图按「工作区 + 页签 id」缓存 | 热切换无 `theme.resolve`；`hook.chrome` 0.3–0.6 ms；右栏 `frame` 五次一致 | `r17/08-switch-bench-a/b.txt`、`10-theme-trace.txt`、`07-details-identity.txt` |
| S4 Shell 固定 DataContext（r18） | 新增 `WorkspaceState`；`AttachWorkspace` 只换数据；布局重排列合并到一拍；首刀预热 | 热切换中位 5.0 / 4.8 ms、最大 5.9 / 5.4 ms；首切 13.9 / 13.7 ms；`vm-ctor=1` | `r18/01-switch-bench-a/b.txt`、`02-lazy-runtime.txt`、`04-shell-split.txt` |

口径：r18 的 `switch-end` 已含 `workspace.layout.restore`，即用户看到新工作区的总花费。`2026-11-17-r16/` 的 `03/04/05` 采集于中间构建，只作过程参照；终态以 r17 / r18 归档为准。

---

## 十、Modern Web Guidance 视角的架构审查（2026-11-18 新增）

依据：GoogleChrome/modern-web-guidance-src 的 `guides/` 实践库，取与桌面 UI 架构同构的条目：
`performance/break-up-long-tasks`、`performance/schedule-tasks-by-priority`、
`performance/defer-rendering-heavy-content`、`performance/efficient-background-processing`、
`performance/interaction-paint-timing`、`ui-behaviors/motion`、
`ui-behaviors/declarative-dialog-popover-control`、`accessibility/respect-os-text-scale`、
`security/sanitize-untrusted-html`。

COAX 是 Avalonia 12 / .NET 9 桌面应用。指南里的浏览器 API 在这里按「同一条约束的桌面等价物」映射，
引用实践时看的是约束，API 名只作索引：

| 指南约束 | COAX 的等价机制 |
|---|---|
| `scheduler.yield()` + 50 ms deadline | `Dispatcher` 优先级 + 时间片让出 |
| `content-visibility` + `contain-intrinsic-size` | 控件虚拟化 + 延迟物化 + 占位尺寸 |
| `prefers-reduced-motion` + WCAG 2.2.2 暂停控件 | Windows「在 Windows 中显示动画」+ 应用内动效策略 |
| `<dialog>` 焦点陷阱 + `aria-live` | `OverlayLayer` 焦点作用域 + `AutomationProperties.LiveSetting` |
| `text-scale` + `rem` | Shell 级文字倍率 + 相对字号 |

判定口径：本轮未启动应用、未跑 `--shot` / probe；证据以源码值与既有 trace 归档为主。两条运行时事实
（Avalonia 12 的调度优先级数值、`IPlatformSettings` 成员）由本机 `Avalonia.Base.dll` 反射核对，
另核对了 `DispatcherPriorityQueue.MaxPriority` 取 `SortedList` 末键的实现。状态沿用图例：
`[x]` 已对齐；`[~]` 有部分机制但未覆盖该实践；`[ ]` 未实现。

### G 组 · 架构级问题

| 实践条目 | 期望形态 | COAX 现状（文件:行） | 状态 |
|---|---|---|---|
| G1 `performance/break-up-long-tasks` | 单次 UI 线程任务控制在 50 ms 内；超出即让出，让出后输入能先跑 | r22：`Services/UiWorkScheduler.cs` 统一 8 ms 时间片；`FlushUpdates` / `DrainPendingUpdatesAsync` / `MarkdownBlock` 渐进解析都走它（`MarkdownBlock.cs:390` 投 `Background`），让出投 `Input` 以下。真实窗口 `[G1] longParse rows=1200 slices=6 steps=6 overBudget=5 max=29.5–39.9ms`（100/150/200% 三档；多轮实测 37.7/33.7/35.4 与 39.9/31.3/32.2） | `[x]` |
| G2 `performance/schedule-tasks-by-priority` | 工作分 user-blocking / user-visible / background 三档；低档可被高档抢占；可取消 | r22：`UiWorkScheduler` 三档队列 + `CancellationToken`，`[G2] tier first=blocking order=blocking,bg,bg,bg cancelledSkipped=True`；`[G1]` 的 `overBudget` 计数即「片间让出」次数 | `[x]` |
| G3 `performance/defer-rendering-heavy-content` | 离屏重内容跳过渲染，并用占位尺寸避免滚动跳动 | r22：会话流 `VirtualizingStackPanel CacheLength="0.5"`；`MarkdownBlock` 已封口块增量追加、正文不变不重建（`[G3] md children=7 appended=5 raw=72 equal=True len=72`，全文解析只发生在首次）；块图先给占位高度再由 `ImageDecoder` 后台换入。剩余：没有按文本哈希的块缓存，回收重绑仍解析一次 | `[x]` |
| G4 `performance/efficient-background-processing` | 离屏组件的重渲染与解码暂停；数据到达与呈现解耦 | r22：非活动会话只累积行与未读（`Apply`）；流式行用 `StringBuilder` 攒分片、片尾一次写回；`ImageAttachment.Thumb` 改为 `BeginLoadThumb` 异步按 320 宽解码；`Rows` 设 20000 行上限，超出从头部丢弃并 `Dispose`（裁剪排到 UI 下一拍，避免在 `CollectionChanged` 里改同一集合）。真实窗口 `[G4] cap=20000 rows-before=6001 added=14049 rows-at-add=20050 rows-after=20000 trimmed=50 shown=18000 addMs=655–702`（三轮） | `[x]` |
| G5 `ui-behaviors/motion` | 只动合成器属性；自动播放超过 5 秒提供可见暂停/停止；减动效下停在最终态；不把全局时长压成 0 | r22：`Services/MotionPolicy.cs` 读 Windows「显示动画」设置，设置页「界面动效」可覆盖；关闭时窗口挂 `Classes.noMotion`。真实窗口 `[G5] motionOn class=False loops=7 visible=7 still=0` → `motionOff class=True loops=7 visible=0 still=2 left=`（`left` 为空即循环装饰零残留，`still=2` 是静态替代标记） | `[x]` |
| G6 `accessibility/respect-os-text-scale` | 字号以用户倍率为基准；200% 下不溢出；窄宽度可回流 | r22：`Services/TextScale.cs` 读 `HKCU\Software\Microsoft\Accessibility\TextScaleFactor`（100–225），Shell 按倍率生成字号；浮层改 `MaxWidth` + 可用宽度回流。真实窗口 100/150/200%：`chat=15/22.5/30`、`w640=640/960/1280`、`max=1392`；设置卡 `fitsWindow=True overflow=0 hscroll=0`（200% 时 1280×560）；980 窄窗 `card=640 max=932 fitsWindow=True` | `[x]` |
| G7 `ui-behaviors/declarative-dialog-popover-control` | 模态浮层困住 Tab；关闭后焦点回到触发元素；隐藏浮层不丢焦点 | r22：`Services/FocusTrap.cs`（附加属性）+ `ImageLightbox` 接入：打开记触发元素、Tab/Shift+Tab 在卡内循环、关闭还原；图标钮批量补 `AutomationProperties.Name`；toast 宿主 `LiveSetting=Polite` 并在文本变化时发通知。真实窗口 `[G7] trap-open … inside=True`、`tab1/tab2/shift-tab inside=True`、`trap-close … restored=True`、灯箱 `closed … restored=True`、`toast live=Polite count=1 peer=ItemsControlAutomationPeer`、三档字号 `a11y first missing=0` 与设置卡 `missing=0`（named 计数随当前面板 2–37 不等） | `[x]` |
| G8 `security/sanitize-untrusted-html` | 不可信内容只落在受限能力面内；先定策略再解析与解码 | r22：`AgentContentPolicy` 统一为「扩展名白名单 + 16 MB + 40 MP 源图像素上限（头解析 PNG / JPEG / GIF / BMP）+ 工作区 / 临时 / 用户目录根白名单 + 拒绝 UNC」；`ImageDecoder` 的文件与 base64 两条入口都先过策略，并发 2；Bearer 用 `TokenGuard` 定长比较。真实窗口 `[G8] bomb allowed=False reason='源图 12000x12000 超过 40 MP' decoded=null`、`small allowed=True decoded=320x320`、`unc allowed=False reason='拒绝 UNC 路径'`、`ext allowed=False reason='扩展名不在白名单'`；本地链接只进只读查看器，UNC 在 `OpenLink` 直接拒绝。边界：WebP 容器头不解析像素尺寸（按未知放行），由解码宽度与体积上限兜底 | `[x]` |
| G9 `performance/interaction-paint-timing` | 能测「输入 → 下一帧内容」的时延，回归可发现 | `StartTrace` 只有阶段打点（切换 / 回放 / 服务启停），没有输入到绘制的配对；滚动与输入卡顿只能靠肉眼。桌面等价物是「输入事件时间戳 → 该任务在 `Render` 优先级完成」；映射按指南语义推定，指南的 `interaction-contentful-paint` 是浏览器 API | `[x]` r21：入口时间戳 → `Render` 优先级打 `input.paint <kind> Nms`，见 `2026-11-18-r21/06-input-paint.txt` |

### 架构级整改建议（按依赖顺序）

1. **统一 `UiWorkScheduler`**：把 `FlushUpdates`、`DrainPendingUpdates`、`BuildProgressiveAsync`、回放 ticker 收进一个组件，
   提供「时间片（8 ms 或一帧）+ 三档优先级 + `CancellationToken`」。让出必须投到 `Input` 以下，输入才有机会先跑；
   回放尾段的整队排空改成按时间片接力。这一项同时解掉 G1 与 G2。
2. **块级渲染缓存与懒物化**：`MarkdownBlock` 按文本哈希缓存解析结果（或在行模型里保存已解析的块列表），
   命中时只挂控件；长文档按视口物化；会话流给 `VirtualizingStackPanel` 设 `CacheLength`（0.5–1 屏）。图片先给占位尺寸（宽高比或与 `MaxHeight` 对应的占位高度），再异步替换。
   这一项解掉 G3 的块级与图片部分。
3. **媒体解码管道**：复用 `ShellTheme` 已有的 `Task.Run` + `DecodeToWidth` + `WallpaperCache` 形态
   （`ViewModels/ShellTheme.cs:371-411`），建立有界队列、像素与体积上限、按行生命周期释放。
   `ImageAttachment.Thumb` 与 `Rows.LoadImage` 都改走这条管道；流式文本改用 `StringBuilder`，只在刷新时 `ToString()`。这一项解掉 G4 与 G8 的一半。
4. **`MotionPolicy` 与 `TextScale` 进 Shell**：两者都是进程级或窗口级概念，适合挂在 `ShellTheme.Shared`。
   `MotionPolicy` 读 Windows「显示动画」设置并监听变化，关闭时动画直接落在最终态；长时间循环动效提供暂停/停止。
   `TextScale` 从系统读取倍率，字号 token 一律「基准 × 倍率」，浮层改用 `MaxWidth` 与回流。这一项解掉 G5 与 G6。
5. **浮层契约与可读名**：`OverlayLayer` 统一提供「打开时记录触发元素、Tab 困住、关闭恢复焦点」；
   图标钮批量补 `AutomationProperties.Name`；toast 用 `LiveSetting=Polite` 并在文本变化时触发通知。这一项解掉 G7。
6. **边界策略单点**：新增 `AgentContentPolicy`，统一处理 agent 给出的路径（工作区根白名单，UNC 与盘符路径需确认）、
   体积与像素上限、允许的扩展名；Bearer token 改用 `CryptographicOperations.FixedTimeEquals`。这一项解掉 G8 的其余部分。
7. **交互时延打点**：在输入事件入口记时间戳，在该任务完成后记一次 `StartTrace.Mark`，按会话落盘。
   它给上面几项提供回归证据，解掉 G9。

### 2026-11-18 r21 实现记录（G1 / G2 / G3 / G4 / G5 / G8 / G9）

| 条目 | 本轮改动（file:line） | 覆盖到的要求 | 仍未覆盖 |
|---|---|---|---|
| G1 / G2 | 新增 `Services/UiWorkScheduler.cs`：三档队列（blocking / visible / background）、8 ms 时间片、取消令牌、`YieldBelowInputAsync`（实测 `Background = -2 < Input = -1`）；`MainWindowViewModel.ScheduleUpdateFlush` 改走调度器（实时 = visible、回放 = background），`FlushUpdates` 与新的 `DrainPendingUpdatesAsync` 都按 8 ms 切片，片间投到 Input 以下让出 | 时间片、三档、抢占、可取消 | 没有对「单片是否 ≤ 50 ms」的独立计量；`MarkdownBlock` 渐进解析仍是 `Task.Delay(1)`，未接调度器 |
| G3 | `MainWindow.axaml:932` 会话流 `VirtualizingStackPanel CacheLength="0.5"`；`MarkdownBlock.BuildImage` 先给 200 px 占位，`ImageDecoder.DecodeToWidthAsync` 后台解码后换入 | 回收缓冲、占位尺寸、异步替换 | 块级解析仍整树重建，未按文本哈希缓存 |
| G4 | 流式行（`UserRow` / `AssistantRow` / `ThoughtRow`）改用 `StringBuilder` 攒分片、片尾 `FlushStreaming` 一次写回；`SessionRuntime.TurnAssistant` 同为缓冲；工具行图片改 `ObservableProperty` + 后台解码 | 消除每 chunk 整串复制、解码离开 UI 线程 | `Rows` 未设上限；`ImageAttachment.Thumb` 仍是构造期同步解码 |
| G5 | 新增 `Services/MotionPolicy.cs`（`SPI_GETCLIENTAREAANIMATION`，用户覆盖优先）；设置页「界面动效」开关（可见暂停控件）；窗口 `Classes.noMotion` + 样式层取消 `overlayCard` / `menuPop` / `toastItem` 过渡 | 跟随系统、可见开关、过渡落终态 | 装饰性循环动效（空态辉光 / 环 / 心跳）仍无条件播放 |
| G8 | 新增 `Services/ImageDecoder.cs` 与 `AgentContentPolicy`：扩展名白名单、16 MB 体积上限、工作区 / 临时 / 用户目录白名单、按宽度解码、并发 2；Markdown 块图与工具图走同一管道；`TokenGuard`（SHA-256 + `FixedTimeEquals`）替换两处 Bearer 比较 | 边界策略单点、定长比较 | 用户自选附件缩略图仍同步解码；像素上限用解码宽度近似，未做源尺寸拒绝 |
| G9 | `MainWindow` 在 `PointerPressed` / `KeyDown` 隧道段记入口时间戳，投 `Render` 优先级打 `input.paint <kind> Nms` | 输入 → 下一帧的配对时延 | 只覆盖鼠标与键盘，不含触控与 IME |

证据：`docs/evidence/2026-11-18-r21/06-input-paint.txt`（7 条，pointer 0–15 ms、key 32 ms）；
`shots/36-auth-settings.probe.txt`（新增「界面动效」行后 `extent=602x1191`、`insideCard=True`、`insideCardX=True`）；
`shots-load/51-load-session.probe.txt`（新调度下 `loadedMatches=True`，载入完成打点带 `UiWorkScheduler` 计数）。
构建 `0 Error(s)`；`--shot` 全流程 `exit=0`、`stderr` 0 字节、117 PNG。

### 未核实与边界

- 本轮未启动应用、未跑 `--shot` / probe，以上都是静态证据；实际卡顿、动画耗电、200% 缩放溢出、灯箱 Tab 逃逸
  都要在真实窗口复测后才能改成 `[x]`。
- Avalonia 12 在窗口最小化或面板隐藏时是否继续驱动动画，未读渲染循环源码，未核实。
- 调度优先级数值（`Normal=8`、`Input=-1`）与「高数值先执行」已由 `Avalonia.Base.dll` 反射和
  `DispatcherPriorityQueue.MaxPriority` 的实现核对；`Task.Delay` 续体在真实窗口里的排队位置仍以一次 trace 为准。
- `AutomationProperties.Name` 的统计只覆盖 `MainWindow.axaml`、`App.axaml`、`FileViewerPanel.axaml` 三个文件。
- 第九节的 X 组解决「切换与主题」的架构分层；本节解决「UI 线程工作与内容边界」的架构分层，两组不重叠。

---

## 十一、外部 Avalonia × Agent 经验核对（2026-11-18 新增）

用户提供了一组来自 Stargazer / TKCode / UiharuMind 等项目的经验。逐条对照本仓源码后，方向性建议多数成立；
少数 API 名称与协议表述按 Avalonia 12 与 MCP 的实际能力修正。核对口径同第十节：未启动应用、未跑 probe。

| 建议 | 核对结果 | COAX 现状 | 处理 |
|---|---|---|---|
| Agent 核心不引用 UI 程序集 | 正确 | `Coax.Acp` 只引用 `ChatACP.WorkerServer.Core`，没有 Avalonia 引用；`Coax.Desktop` 反向依赖它 | 已满足 |
| Desktop 与 Agent Host 分进程 | 正确 | agent 以 `grok agent stdio` 子进程运行（`GrokSession.cs:77-80`），`ProcessExited` / `StderrTail` 暴露故障 | 已满足 |
| 统一 `SessionEvent` | 正确 | `GrokUpdate` 统一文本 / 思考 / 工具 / 计划；UI 只消费这一套 | 已满足 |
| 流式更新批量调度 | 正确 | `FlushUpdates` 每批 200 条（`MainWindowViewModel.cs:4297-4306`），实时 `Normal` / 回放 `Background` | 部分，见 G1 |
| 增量文本用 `StringBuilder` | 正确 | `_assistantRow.Text += chunk`（`:4496`，思考 `:4514`、用户 `:4471`） | 未做，见 G4 |
| 聊天列表虚拟化 + 缓冲 | 方向正确；Avalonia 12 的缓冲属性是 `CacheLength`（默认 0.0），`BufferFactor` 是内部字段名 | `VirtualizingStackPanel` 已在用（`MainWindow.axaml:932`），未设 `CacheLength` | 部分，见 G3 |
| 稳定前缀 Markdown + 尾部纯文本 | 正确 | `StreamingMarkdown.Split` 把已封口段给 `MarkdownBlock`、尾部给 `TextBlock`（`Rows.cs:68-90`） | 已满足 |
| 块级增量解析 | 正确 | 每次 `BodyText` 变化整树重建，没有缓存 | 部分，见 G3 |
| 图片缓存 / 解码 / 释放 | 正确 | 同步全尺寸解码、无缓存、无 `Dispose`（`Rows.cs:235-256`、`MainWindowViewModel.cs:260-270`） | 未做，见 G4 / G8 |
| ViewModel `IDisposable` + 取消 | 正确 | `MainWindowViewModel` 未实现 `IDisposable`；退出走 `ShutdownAllAsync` 集中收尾 | 部分，见 G4 |
| MCP 仅绑定 loopback | 正确 | `127.0.0.1`（`McpHost.cs:71-73`、`HostToolBridge.cs:77-79`） | 已满足 |
| 危险命令审批 / 拦截 | 正确 | `ConfirmPolicy` 支持 `deny:*rm -rf*` 等规则并有测试（`MainWindow.axaml.cs:2309`）；另有 `ApprovalAskMode` | 已满足 |
| MCP 不能主动通知 Client | 需修正：MCP 定义 server→client 通知（progress / logging / list_changed）；工具调用本身是请求—响应（本轮未抓规范原文） | COAX 按请求—响应处理工具调用 | 记录，无需改动 |
| 首屏优先，Agent 初始化后置 | 正确 | `StartDeferredStartup` 把 bridge / MCP / VPN 推迟到首个 agent | 已满足 |
| 错误作为会话行 | 正确 | `ErrorRow` 进会话流（`:3612`、`:4228`、`:5930`） | 已满足 |
| 锁定 Avalonia 版本 | 正确 | 全部 Avalonia 包锁 12.1.4 | 已满足 |
| 官方 `MarkdownStreamingSession` / Markdown 控件 | 当前 12.1.4 的 11 个程序集里没有该类型（反射扫描），可能属于更高版本或社区库 | 自研 `MarkdownBlock` | 不作为依据 |
| NativeAOT 首帧 / 内存数字 | 未核实（来源与测量条件不明）；COAX 当前用 ReadyToRun + SingleFile，未启用 AOT / 裁剪 | 保持现状 | 待决策，不在本轮动手 |

结论：已满足 9 条，部分 4 条，未做 2 条，另有 1 条修正、1 条不成立与 1 条未核实。需要动手的仍是第十节的 G1、G3、G4。

虚拟化的机制说明：Avalonia 12 的 `VirtualizingStackPanel` 按 `EffectiveViewport` 计算视口，`CacheLength` 控制上下缓冲。
`ListBox` 放进 `StackPanel` 会被无限高度测量而失去滚动视口；COAX 用 `ItemsControl` 套在外层 `ScrollViewer` 里，
走的是有效视口路径，机制可用，缓冲与块级缓存仍需补。

---

## 十二、2026-11-18 r22 全组真实窗口取证（L / W / S / E / V / G）

证据目录 `docs/evidence/2026-11-18-r22/`；`build.ps1` 发布 `SIZE 157.6 MiB / FILES 224 / PDB 0`。
harness 全部 `exit=0`、`stderr` 0 字节：`layout`（5 PNG）、`sessions`（2）、`workspaces`（2）、
`restore`（沿用 sessions 的 fixture）、`visual`（4），以及 `shots-a11y-100/150/200` 三档字号。

| 条目 | 本轮取证 | 结论 |
|---|---|---|
| L4 rail 折叠 | `[L4] collapsed=True app=[56,740,4,640] animMs=167 contentOpacity=0.44`（多轮采样：折叠 167–181 ms、展开 174–236 ms、折叠中 opacity 0.44–0.81）；展开 `animMs=174` 回 `[280,516,4,640]`；trace `sidebar.anim 167ms / 174ms`；折叠态点 rail 工作区图标进程内切到 ws-b | 打勾 |
| L5 窄窗覆盖层 | `[L5] narrow-auto app=[56,920,4,0]`；手动展开 `overlay=True span=2 align=Left width=280 centerDelta=0`；点遮罩 `narrowExpanded=False` 回到 rail | 打勾 |
| L6 页签保挂载 | 关闭终端页签：`pane=mounted=True visible=False termBefore=alive=True pid=67448`；重开与「关闭其他」后 `pid` 仍 67448；`close-all tabs= open=True frame=mounted=True` | 打勾 |
| L7 独立窗口 | `detached flag=True windows=2 extraVisible=True extraSize=640x810 frameInExtra=True`；关闭后 `reattached flag=False parent=Grid app=[280,516,4,640]` | 打勾 |
| L8 布局持久化 | trace `layout.first … stored=280/720 open=True appliedBeforeVisible=True`（首帧即用户布局）；r20 的坏文件回退仍在 | 打勾 |
| W1 / W3 注册表 | `[W1] bak=True`（旧 `recent` 已备份并升为 `version:1`）；`[W3] added=True renamed='probe-w3' removed=True dirExists=True opened='…coax-ws-r22-…' movedTo='D:\SDK\COAX' procs 5->5 sameProcess=True` | 打勾 |
| W2 工作区列表 | `[W2] rows-after :: COAX …agents=1 ;; coax-ws-r22-… current=True agents=1 ;; legacy-ws agents=0`（副标题 = 路径尾段 · agent 数 · 运行中 · 当前；agent 即会话项） | 打勾 |
| W5 独立运行时 | 两个工作区各起一个会话：`runtime=ws-87b9b1908b wci='D:\SDK\COAX' workers='ws-87b9b1908b' wf='ws-87b9b1908b@D:\SDK\COAX' sessions=1` 对 `ws-62aa1d9b93 / wci='…coax-ws-r22-d03b1879' / wf='ws-62aa1d9b93@…'`，切走再切回不变 | 打勾 |
| W6 全局共享面 | 三次切换 `[W6] agentsHash='2b4de33a14e2f2bb' revision=0 sameHash=True` | 打勾 |
| S1–S4 会话池 / 新建 / 后台 / 历史 | `[S1] ids distinct=True`（两会话不同 pid 与 id）；`[S2] old-kept rows=18 unchanged=True`；`[S3] background rows=20->21 grew=True pidAlive=True`、`[S3] turn-done replayNotice=False`；`[S4] opened … count=3 rows=3 prevRows=36 (was 36) replayNotice=False` | 打勾 |
| S5 列表条目 | `[S5] pin pinned=True first=…102`；`rename title='r22-改名-乙' pending=False`；`delete confirmLen=32 dir=True->False` | 打勾 |
| S6 / S7 关闭与未读 | `[S6] closed=True pidAlive True->False runtimes=2 live=2 active='session-3'`；`[S7] unread background=1`、`attention unfocused=flash flashed=1 / focused=skip-focused / quiet=skip-quiet / disabled=skip-off`、`unread-after-activate=0` | 打勾 |
| S8 重启恢复 | 退出前 `[S8] layoutActive=… match=True`；重启 `[S8] boot cwd='D:\SDK\COAX' active='session-1'` → `[S8] restored active=session-1 id='01a1mock-…' rows=3 want='01a1mock-…' sameId=True`（`want` 取自启动前备份的 `coax-layout-before.json`，与重启后的活动会话 id 实比） | 打勾 |
| E1 进程上限 / 空闲回收 | 峰值 `live=2 peak=3`；回收后 `live=1` 且被回收项 `pid=- reclaimed=True state='idle'`；再激活 `[E1] rehydrated … sameId=True live=2`（走 `session/load`） | 打勾 |
| E4 数据迁移 | 夹具先写 `{"recent":[repo, legacy-ws]}`：启动后 `[W1] bak=True`，`store` 变 `version:1` + 两条 `path/displayName/lastUsedAt`，旧文件字节留在 `.bak` | 打勾 |
| V2.5 / V2.8 / V4.1 / V3.6 / V3.7 | 见第七节四行与本表上方 harness 产物；断言值分别为 2000→4000→6000 行、`unread=1`/`unread=0`、`atEnd=True + dotAbove=True`、`image=True mime=image/png`、`cancelled→in_progress` | 打勾 |
| G1 / G2 / G3 / G5 / G6 / G7 | `[G1] … overBudget=5 max=29.5–39.9ms`（多轮）；`[G2] order=blocking,bg,bg,bg cancelledSkipped=True`；`[G3] children=7 appended=5 equal=True`；`[G5] visible=7→0 still=2 left=`（无循环残留，静态标记 2 个）；`[G6] chat=15/22.5/30 fitsWindow=True`；`[G7] missing=0（三档字号） trap restored=True` | 打勾 |
| G4 / G8 | `[G4] cap=20000 rows-before=6001 added=14049 rows-after=20000 trimmed=50 shown=18000 addMs=655–702`（三轮）；`[G8] bomb allowed=False reason='源图 12000x12000 超过 40 MP' decoded=null`、`small allowed=True decoded=320x320`、`unc allowed=False reason='拒绝 UNC 路径'`、`ext allowed=False reason='扩展名不在白名单'` | 打勾 |

**本轮据证据修掉的三个实现问题**

1. **追帧把用户上翻拉回底部**：`ChaseStep` 只在启动时看一次 `AtBottom`，6000 行历史里用户上翻后
   16 ms 追帧继续按 25%/帧把视图拽回末尾（`[V2.8] up+825ms … atBottom=False chase=True`，
   随后 `up+1302ms atBottom=True`）。改法：`OnTranscriptScrollChanged` 在检测到上翻时先停追帧，
   `ChaseStep` 每帧也先确认仍贴底。实测 `chase=False` 后 `new-row+80 unread=1 show=True`。
2. **worker 读路径在 slot 已回收时抛异常**：`RefreshWorkerComposerMeta` → `WorkerPool.Models/Modes/ConfigOptions`
   走 `Require`，选中行比 slot 活得久时抛 `unknown worker`，整个 dispatcher 操作连同探针一起中断
   （`shots-visual/shot-error.txt` 的栈）。改成与 `Messages` 相同的读路径容错（查不到按「未上报」处理），
   写路径的 `Require` 不动。
3. **行上限裁剪在事件里改同一集合**：`SessionRuntime.OnRowsChanged` 直接在 `CollectionChanged` 回调中
   `Rows.RemoveAt(0)`，超过 20000 行时抛 `Cannot change ObservableCollection during a CollectionChanged event`，
   会话从此不再刷新。改成只在 Add 时置位、把裁剪排到 UI 队列的下一拍（`DispatcherPriority.Background`），
   汇总一次裁完。实测 `[G4] rows-after=20000 trimmed=50`。

**已知边界**

- G8：WebP 容器头不解析像素尺寸（按未知放行），由解码宽度与体积上限兜底。
- G4 / G8 的探针断言在 `shots-a11y-100` 与 `shots-visual` 两个目录里（`[G8]` / `[G4]` 行）。
