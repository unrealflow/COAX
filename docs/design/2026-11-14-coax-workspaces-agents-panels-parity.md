# Coax 桌面端对标：多工作区 / agent / 会话历史 / 面板与浮层

> 2026-11-14。本文替代 `2026-11-14-coax-open-issues-and-startup.md` §5.7 里关于「侧栏 / 浮层 / 右栏」的零散结论，
> 作为这一族的唯一口径。五条复测缺陷 + 一条面板框架补充口径（第 6 条）逐条落到可判定的形态，
> 并给出 Cindy / zcode / dsh 的代码证据。参考工程证据只取本机源码与探测产物，行号对应当前工作副本。

---

## 0. 验收口径（用户原话 → 可判定形态）

| # | 用户原话要点 | 可判定形态（复测时逐条对照） |
|---|---|---|
| 1 | 切工作区会提示会话重启，与「同时多个工作区多个会话」不符；应列出每个工作区当前启动的 agent，默认不启动任何 agent，双击工作区启动新 agent | 左栏是「工作区 → agent」两层树；未启动时每个工作区行下为空；单击工作区只换主区视图，无 toast、无进程启动、无 session/load；双击工作区行才出现一条新 agent 行 |
| 2 | 点最左栏主题包按钮，弹窗跑到最右侧；打开右侧面板的按钮也不该在最左边 | 主题包弹层左缘跟随主题包按钮（左侧 rail）；右栏开关不在左 rail：右栏关着时它出现在 Chat 面板顶栏最右端，右栏打开后它从 Chat 面板消失、出现在右侧面板顶栏的最右端 |
| 3 | automation、会话历史、导出、新会话没跟着 primary 面板走，历史弹窗在最右侧 | 五颗会话动作键落在 Chat 面板自己的顶栏（该顶栏宽度等于 primary 列）；会话历史弹层锚定在历史键正下方，宽 480、右缘不越出窗口 |
| 4 | 会话历史缺 ChatACP 一致的默认过滤，点历史会话仍无法加载 | 默认隐藏 `numMessages < 5` 的会话（`numMessages` 缺失视为可见）；条目副标题为「N 条消息 · 模型 · agent · 时间」（与 §2.4 同序）；点条目后主区出现该会话的重放消息，失败时给出可见错误行 + toast |
| 5 | 工作台 / 文件 / 终端应是同一个面板窗口、主题一致，切页签不重置 | 右栏只有一个外框（同一背景、同一 `workersUiTheme` 资源、同一圆角/边界）；切换四个页签只换内容，滚动位置、终端进程、文件树展开态都保持 |
| 6 | 右栏按 VS Code 式页签做：worker 也只是一个页签；文件、worker 单实例，终端可多实例；空态默认列几个打开面板的按钮；三栏各有自己的子按钮，全局菜单与窗口钮收在一条顶栏；右栏关着时开关出现在 Chat 面板顶栏最右 | 页签条上 worker / 文件 / 终端并列，终端可开出多条；单实例 kind 再次打开只聚焦已有页签；右栏空态显示按钮组（工作台 / 文件 / 终端 / 检查器）；顶栏只放品牌 / 文件菜单 / AGENT / 状态胶囊 / 窗口三钮（主题 / 设置 / 命令面板在左 rail 图标列，§2.2）；右栏关闭时 Chat 顶栏最右是打开键，打开后该键离开 Chat 顶栏、出现在右栏顶栏最右（同一图标、同一命令） |

---

## 1. 参考实现证据

### 1.1 Cindy（Electron + React，`D:\SDK\cindy`）

Cindy 里没有 `workspace` 这个词，对应物是 **Project**：按 `session.workingDir` 归一化分组的会话树。

**左栏结构 = 顶部动作 + Pinned 段 + Projects 段（Unclassified + Project 树）**

- `apps/desktop/src/renderer/components/sidebar/Sidebar.tsx:1-18`：Shell 只提供「上半功能内容槽」，内容由当前 Feature Layout 注入。
- `apps/desktop/src/renderer/features/cc-agent/CCAgentSidebarUpper.tsx:1-16`：三层结构注释——Top Actions（`+ New`）/ Sidebar Scroll（Pinned + Projects，含 Unclassified + Project 树）。
- 分组数据：`features/cc-agent/hooks/useProjectGroups.ts:22-41` → `features/cc-agent/lib/projectGrouping.ts:390 groupSessions()`。

**Project 行显示什么**

- 数据模型 `features/cc-agent/lib/projectGrouping.ts:76-99`：`projectKey / scope / workingDir / displayName / sessions / latestActivityAt`。
- `displayName` 取 basename，撞名再加一级父目录（`projectGrouping.ts:169-210`）——Coax 的 `WorkspaceName` 用的是同一条规则。
- 行内：文件夹图标（收起 `Folder` / 展开 `FolderOpen`）+ 项目名 + 远程徽标 + hover 才渐显的 chevron（`features/cc-agent/sidebar/sections/ProjectNode.tsx:169-174, 309-381`）。
- 行右侧状态槽：折叠时只显示**聚合状态灯**，hover 换成「⋯ 菜单 / 在此目录新建会话」两枚按钮（`ProjectNode.tsx:383-449`）。聚合灯的计算在 `sidebar/projectCollapsedAttention.ts`。

**手势**

- 单击 = 折叠/展开（`ProjectNode.tsx:265-268` → `onToggle`）。
- **双击 = 重命名**（`ProjectNode.tsx:269-273`，`e.stopPropagation(); e.preventDefault(); beginRename()`）。
- 新建会话的入口是工作区行 hover 右侧的 SquarePen（`ProjectNode.tsx:434-448`）：预填 `workingDir` 后 `navigate('/cc-agent/new')`（`CCAgentSidebarUpper.tsx:2304-2313`）。

**默认不启动 agent**

- 所有新建入口只跳草稿页；会话与 agent 进程在**首条消息发送时**才创建（`features/cc-agent/NewMakerDraftRoute.tsx:2494-2510` 的 `await createSession({ agentKind, workingDir, workspaceKind:'project' })`）。

**运行态与列表的边界**

- 「运行中」是会话的一个运行态属性，不是独立列表：`hooks/useSessionRunningStatus.ts:6-9` 订阅 `makerChatStore.subscribeAll` 收所有会话的 `isRunning`；角标语义在 `:11-30`（done 橙 / error 红 / awaiting 黄）。
- 子 agent（Orca worker）**不进左栏**：`CCAgentSidebarUpper.tsx:1378-1384` 用 `isOrcaWorkerSession(s)` 过滤。
- 折叠状态持久化：`hooks/useCollapsedProjects.ts:1-13`（默认展开，只持久化「已折叠」集合）。

**会话历史：没有独立弹层**

Cindy 把历史做成「左栏列表 + 会话搜索浮层」：

- 搜索浮层用 Radix `PopoverContent`：`align="start"`、`side="right"`、`sideOffset={8}`、`collisionPadding={12}`，宽 `min(640px, 100vw-32px)`（`features/cc-agent/sidebar/ConversationSearchBox.tsx:764-787`）。
- 默认过滤全为 `all`（status / agent / lastActivity / project），排序默认 `relevance` 且是唯一持久化的搜索偏好（`ConversationSearchBox.tsx:223-228`；`sidebar/conversationSearchPrefs.ts:29-37`）。
- 单页固定 24 条（`ConversationSearchBox.tsx:84`），协议层只有 `limit/sortBy/semanticMode/filters`，没有游标（`apps/desktop/src/shared/conversationSearch.ts:13-29`）；主进程再钳到 `DEFAULT_LIMIT=20 / MAX_LIMIT=50`（`main/localDb/conversationSearch.ts:30-38`）。
- 搜索字段：标题做子序列模糊匹配（`main/localDb/conversationSearch.pure.ts:32-70`），正文走 FTS（角色限定 `user/assistant/ask_user/plan_review`）。

**会话头部：动作贴着标题，弹层贴着按钮**

- Shell 的 `ContentHeader` 右端是**纯占位**（mac 36px / Windows 138px），没有会话按钮（`components/layout/ContentHeader.tsx:116-186`）。
- 会话操作全在标题行的 ⋯ 菜单里（`features/cc-agent/SessionContentHeader.tsx:517-527`），`DropdownMenuContent` 用 `align="start" sideOffset={4}`（`:584-608`）——**弹层锚定在触发按钮左缘、向下 4px**。

**右栏是页签系统，单例是 per-kind 属性**

- kind 联合：`file-browser / web-browser / ios-simulator / terminal / review / orca-workers / subagents / background-tasks / resource-usage`（`features/right-sidebar/types.ts:26-34`）。
- 单例语义写在元数据上：`singleton: true` = 「每个 session 至多 1 个该 kind 的 tab」，dropdown 里已存在时显示「已打开」，点击等于聚焦现有 tab（`types.ts:64-70`）。
- 持久层另有数据库级约束：`addOrFocusSingletonTab`（`store.ts:688-708`）与 `ensureSingletonTab`（`store.ts:712-742`）靠 partial unique index 保证单例，跨窗口/重连都成立。
- 实际标记：`review`（`types.ts:69` 注释）、`subagents`（`plugins/subagents/index.tsx:38`）、`orca-workers`（`plugins/orca-workers/index.tsx:60`）为单例；`terminal`（`plugins/terminal/index.tsx:60-68`）、`file-browser`（`plugins/file-browser/index.tsx:90`）、`web-browser`（`plugins/web-browser/index.tsx:133`）可多开。
- 壳子对具体 kind 零感知：`plugins/index.ts:12-20` 只做 import-side-effect 注册，TabBar / 持久层通过 registry 取渲染器（`types.ts:6-8` 的「壳子 / TabBar / 持久层永远不感知具体 kind」）。

### 1.2 dsh（DeepSeek Harness，`D:\SDK\deepseek-harness`）

**工作区自带会话账本**

- `packages/host/apiproxy/src/api/workspace.ts:21-46`：`WorkspaceView { workspaceId, path, title, sessionIds[], createdAt, updatedAt }`；`list` 同时返回 `archivedSessionIds`。
- 分组：一个工作区一个 section，组内是会话（`packages/client/ui-workspace/src/client/tree.ts:176-211`）；没有账本归属的会话进「未分组」。

**可见性过滤（默认口径）**

- `tree.ts:111-122`：普通会话可见；blank 会话只保留当前选中那一条；`origin==='subagent'` 与已归档都不可见，但账本槽位保留以便取消归档后归位。
- 排序默认 `groupBy:'workspace'`、`orderBy:'updated'`，持久化键 `dsh.workspace.view.v5`（`stores.ts:54-61`）；比较函数「最近更新优先 + session id 兜底」（`WorkspaceBrowser.tsx:99-105`）。
- 每组默认 5 条 + 「展开其余 N 个会话」（`WorkspaceBrowser.tsx:38-39, 526-537`）。

**工作区行与新建手势**

- `rows/Rows.tsx:133-197`：行是 `role="treeitem"` + `aria-expanded`，`onClick={onToggle}`；hover 出「⋯ 菜单 / + 新建会话」。
- `+` 直接在该工作区起会话：`WorkspaceBrowser.tsx:462-467`（`setGroupExpanded(...); startSession(group.workspaceId)`）。
- 「添加工作区」菜单选中后也直接起会话：`WorkspaceBrowser.tsx:1088-1101, 1112-1118`。

**默认不自动跑回合**

- `packages/client/runtime/src/client/workspaces/service.ts:117-150`：首帧只做「恢复 current session，否则连最近工作区，复用或创建它的 blank 会话」。
- blank 的语义：`session.create` 在 Host 侧同时生 Session+Agent，但客户端不发 prompt；第一次被接受的 `prompt()` 或 `running:true` 状态帧把 `blank` 翻成 false（`sessions/service.ts:61-69`；`runtime/README.md:39`）。
- agent 与 session 是 1:1 同一个 id，UI 里没有独立的「运行中 agent 列表」（`agents/scope.ts:9-15`）。子代理只在父会话顶栏的下拉树里出现。

**搜索**

- 本地命中：会话标题 + 工作区标题，大小写不敏感子串（`tree.ts:346-360`）。
- 内容命中：Host 的 `session.search`，限定 `user/message`、`assistant/message` 与 `surface=current`（`packages/host/apiproxy/src/api-proxy.ts:1986-1994`），单次上限 20（`api/session-search.ts:1-2`）；防抖 250ms。

**顶栏：左侧 titleCluster（面包屑 + actions），右侧 headerUtilities**

- `packages/client/ui-conversation/src/client/skeleton/ConversationSession.tsx:79-163`：`titleRow > titleCluster(crumbs + headerActions) + headerUtilities`，`tabs` 只在多视图时出现。
- `ConversationRoot.module.css:53-66, 121-138`：`titleCluster { flex:1; min-width:0 }`、`headerUtilities { flex:none; margin-left:20px }`、`:empty { display:none }`。
- Slot 契约写明「actions 贴近标题、utilities 右对齐」（`contract/slots.ts:90-105`）。
- blank 新会话整条 chrome 隐藏（`ConversationSession.tsx:76-78`）。

**三栏框架：details 列常驻，关闭只把宽度收 0**

- `packages/client/ui-layout/src/client/AppFrame.tsx:1-14`：整个 shell 就是一个三栏 frame（sidebar | center | details），注册进 `root` slot，负责 grid 轨道、拖柄与列宽让步链。
- `AppFrame.tsx:30-33` 的 `DetailsColumn` 注释写明：「width 0 keeps the subtree mounted (never unmount on close)」——关闭只改列宽，**子树不卸载**。
- `AppFrame.tsx:170-171`：`data-sidebar-collapsed` / `data-details-collapsed` 只作为状态属性驱动样式，节点本身一直在树上。
- `AppFrame.tsx:96-108`：details 是 **session 域**的——当前 session 变化（且不是 blank）时先 `actions.closeDetails()`；`:186-189` 说明没有当前会话时 details 槽位自然渲染为空。
- `AppFrame.tsx:143-146`：列宽由 `computeColumns(viewport, sidebarPreference, detailsWidth)` 一次求解；`ui-layout/src/client/columns.ts` 之外没有第二份宽度真相。

### 1.3 zcode（`D:\SDK\zcode-tui-analysis`、`D:\SDK\zcode-re-archive`）

zcode 本机可取到的证据分两类：**协议层探测**（真实产品 `ZCode.exe` 的 app-server）与 **TUI 源码**。

**会话按工作区显式寻址**

- `session/list` 的参数是 `{ workspace: { workspaceKey, workspacePath }, includeArchived }`（`zcode-re-archive\.tmp-zcode-re\probe8-session-list.mjs:41-43`，同一脚本先后用两个工作区各查一次，再查一次「不带 workspace」的全局列表）。
- 载入路径分四步：`session/resume { sessionId, workspace }` → `session/read { sessionId }` → `session/subscribe { sessionId, deliveryKind, includeSnapshot }` → `session/send`（同目录 `probe4-resume-send.mjs:30-54`）。
- 结论：**工作区是会话寻址的一部分**，历史会话的「列出」和「载入」都把工作区带上；全局列表是单独一种调用。

**主题是注册表，不是散落的字符串**

- `zcode-tui-analysis\xhls\src\theme_registry.rs:4-19` 定义 `ThemePalette` / `BuiltInTheme`，`:220-236` 暴露 `built_in_theme(name)` / `is_built_in_theme` / `theme_names` / `theme_name_list`。
- 主题包解析集中在一处，UI 只按名字取调色板——面板之间不会各自解释「主题」。

**边界说明（未取到证据）**

zcode 的**桌面右栏**（工作台/文件/终端同框、页签切换不重置）没有取到可引用的源码或探测输出：
`zcode-tui-analysis\xhls` 是单会话 TUI（`src/app/state.rs` 只有 `app_session`），`zcode-re-archive\.tmp-zcode-re\probe12..26` 是 CDP 探测脚本本体，输出日志未随档保存。
因此第 5 条的外框结论取 dsh 的 `AppFrame`（三栏常驻、关闭只收宽度）与 Cindy 的页签注册表；zcode 只贡献「主题集中在一处解析」这一条。

---

## 2. 逐条对标与设计决定

### 2.1 左栏：工作区 → agent 树（第 1 条）

**目标形态**

```
工作区 A                      ← 单击：切主区视图（无提示、无进程启动）
  ● agent-session-3  运行中    ← 单击：切到该 agent 的会话流
  ○ agent-session-5  空闲      ← 关闭键：结束该 agent
工作区 B
  （空：未启动 agent）          ← 双击工作区行：起一个新 agent
```

**设计决定**

| 决定 | 依据 |
|---|---|
| 行下列 agent（每个 agent 一条会话），列在所属工作区下 | Cindy 的 Project→sessions 两层树（`ProjectNode.tsx` + `SessionEntryList.tsx`）；dsh 的一组一会话账本（`tree.ts:176-211`） |
| 工作区默认零 agent，双击才启动 | Cindy 的入口只跳草稿页、首条消息才 `createSession`（`NewMakerDraftRoute.tsx:2494-2510`）；dsh 的 blank 会话不发 prompt（`sessions/service.ts:61-69`） |
| 「新 agent」= 新会话（1:1） | dsh `agents/scope.ts:9-15`：agent 与 session 同一 id；Cindy 的 vendor 图标只是会话行的一个维度 |
| 切工作区不提示、不重建会话 | 双击/新建之外没有任何启动路径；会话进程按工作区驻留（Coax 的 `WorkspaceHost`） |
| 子 agent / worker 不进主树 | Cindy `CCAgentSidebarUpper.tsx:1378-1384` 过滤子 agent；dsh `tree.ts:118-122` 过滤 `origin==='subagent'` |
| 空态给一行说明（「双击启动 agent」） | dsh 的空组仍占位并显示标签（`locales.ts:9` 的「未分组」）；Cindy 折叠态用聚合灯表达「里面有内容」 |

**跨工作区操作**：点开别的工作区的 agent，先切工作区再激活同一个 `LocalId`；关闭同理（先切后关）。这样「多工作区同屏」与「agent 归属明确」同时成立。

**双击与单击的分工**：Cindy 的双击是重命名，Coax 的双击是起 agent。重命名走工作区行的右键菜单（Coax 已有），不与双击抢手势。

### 2.2 主题包弹层与右栏开关（第 2 条）

**问题**：主题包按钮在左 rail，弹层却固定在窗口右上（`HorizontalAlignment="Right"` + 固定 `Margin`），视觉上属于另一块面板。右栏开关放在左 rail，则「左栏的键控制右栏」。

**设计决定**

- 主题包弹层、会话历史弹层都放进窗口的浮层带（`FlyoutLayer` Canvas），位置由 `PlaceFlyouts()` 按触发控件实时算：`left = clamp(锚点right − 浮层宽, 4, 视口宽 − 浮层宽 − 4)`、`top = 锚点bottom + 6`。这套机制已经在「新建 Worker」与 worker ⋯ 菜单上跑过一版，浮层不参与任何单元格尺寸计算，也不会把页头撑高。
- 右栏开关从左侧 rail 撤掉，并随右栏状态换宿主：右栏关着时它挂在 **Chat 面板顶栏最右端**（打开右栏）；右栏打开后同一枚按钮从 Chat 顶栏消失，挂到 **右侧面板顶栏的最右端**（收起右栏）。两处用同一个图标、同一个命令，用户看到的是「按钮跟着面板走」，而不是两枚不同的键。左 rail 只保留「命令面板 / 主题包 / 设置 / 折叠侧栏」这些应用级入口。
- 依据：Cindy 的 ⋯ 菜单 `align="start" sideOffset={4}`（`SessionContentHeader.tsx:584-608`）、搜索浮层 `side="right" sideOffset=8`（`ConversationSearchBox.tsx:764-787`）——浮层位置由触发元素决定；dsh 的 `headerUtilities{flex:none;margin-left:20px}` 把「当前会话的按钮」钉在标题行右端（`ConversationRoot.module.css:121-138`）。右栏开关的位置规则见 §2.6。

### 2.3 会话动作键跟随 primary 面板（第 3 条）

**问题**：automation / 历史 / 导出 / 新会话四颗键控制的是主区这个会话，却读作右栏或窗口的按钮；历史弹层又在最右侧弹出。

**设计决定**

- 页头按真实归属分三段：全局顶栏（品牌 / 文件菜单 / AGENT / 状态胶囊 / 主题 / 设置 / 命令面板 / 窗口三钮）；Chat 面板自己的顶栏（额度胶囊 + 五颗会话动作键 + 右栏关闭时的打开键）；右栏自己的顶栏（页签条 + 右栏打开时的收起键）。右栏开关只存在一份，随状态在两个顶栏之间移动。
- 三栏的列宽由 `ApplyLayoutColumns()` 单点写入（`RootShell` / `AppShell` / `HeaderGrid`），Chat 顶栏的右缘因此始终等于 primary 列的右缘；右栏最大化时 primary 压到 0，Chat 顶栏随之让位（见 §2.6）。
- 历史弹层锚定历史键（§2.2），不再用窗口右缘。
- 依据：dsh 的 `titleCluster(flex:1) + headerUtilities(flex:none)`（`ConversationRoot.module.css:53-66`）；Cindy 把会话级动作收进标题行的 ⋯ 菜单（`SessionContentHeader.tsx:517-527`），Shell 页头右端留给窗口钮（`ContentHeader.tsx:176-184`）。

### 2.4 会话历史：默认过滤与载入（第 4 条）

**默认过滤（对齐 ChatACP `webview-ui/src/components/historyList.tsx`）**

```ts
const visible = entries.filter((e) => e.numMessages === undefined || e.numMessages >= 5);
```

Coax 侧按同一条判据实现：`Messages` 为 `null`（磁盘缺 `num_chat_messages` / `num_messages`）的条目保留，显式小于 5 的条目隐藏；过滤发生在显示层（`ApplySessionFilter`），翻页与置顶不受影响。

**副标题**：ChatACP 的形态是「`{numMessages} 条 · {modelId} · {agentName} · 相对时间`」。Coax 磁盘摘要里有消息数与模型，agent 名取当前 agent 预设，时间用绝对到分钟（与现有 `MetaText` 一致）。

**载入**

| 环节 | 做法 | 依据 |
|---|---|---|
| 列 | `GrokSessionDisk.ListSessions(cwd, cursor)` 读 `~/.grok/sessions` 摘要，100/页游标翻页 | 与 ChatACP `grokSessionDisk.ts` 同构（Coax 是逐行移植） |
| 载入 | `session/load { sessionId, cwd: 磁盘里记的 cwd 原样, mcpServers }` | ChatACP `agent.ts:1911-2000`：Grok 只认 summary.json 里那串 cwd；Coax `GrokSession.LoadSessionAsync` 用 `ResolveLoadCwd` 取原样 cwd |
| 回放 | 注册监听后才发 `session/load`，回放行落进该会话自己的集合，收尾时把渲染窗口提到 2000 行 | ChatACP `SESS-HIST-05b`（`loadSession registers replay listener before session/load`）；Coax 的 `Hook(runtime)` 在 `StartAsync` 之前 |
| 工作区 | 会话所属工作区是寻址的一部分：跨工作区命中先切工作区，再按 sessionId 载入 | zcode `session/list`/`session/resume` 都带 `workspace`（`probe8:41-43`、`probe4:30-34`） |

**失败可见化**：`session/load` 失败时保留回退会话，同时在主区落一条 `SystemRow` 说明原因、在日志通道记原文，并对当前会话弹一次 toast。`SessionLoadError`（历史弹层顶部那条说明）只承接历史列表读取失败；载入失败会把历史弹层关掉，所以它不走那条通道。

### 2.5 右栏：一个外框 + VS Code 式页签（第 5、6 条）

**问题**：四个面板在 XAML 里是四个平级 `Border`（`FilesPane` / `TerminalPane` / `InspectorPane` / `WorkbenchPane`），各自带 `IsVisible` 绑到 `Show*Panel`。切换页签等于换一棵子树：外框、圆角、背景、主题资源的挂载点都跟着换，视觉上就是「面板窗口重置」。此外「工作台」被当成了一种整屏应用，跟「文件」「终端」不在同一个层级。

**设计决定**

- 右栏只留一个外框（`DetailsFrame`），外框内一条页签条（`TabStrip`）+ 一个内容区；工作台（worker / workflow / WCI / 旁观 / VPN / 自动化）与文件、终端、检查器是**同级页签**。
- 页签模型按 kind 走，单例是 kind 的属性：

| kind | 实例数 | 再次打开的行为 | 关闭语义 |
|---|---|---|---|
| 工作台（worker / workflow / WCI / 旁观 / VPN / 自动化） | 1（每工作区） | 聚焦已有页签 | 收起页签，面板状态保留 |
| 文件（资源管理器 + 查看器） | 1（每工作区） | 聚焦并切到该文件 | 收起页签 |
| 终端 | 多条 | 新建一条终端页签 | 结束该 PTY，页签消失 |
| 检查器（ACP 报文） | 1 | 聚焦已有页签 | 收起页签 |

- 外框只在 `DetailsOpen` 变化时显示/收起；页签切换只改内容宿主的可见性，**子树不卸载**（终端进程、文件树展开态、滚动位置、检查器选中通道都留在原处）。这条与 dsh 的 `DetailsColumn` 同一条规则：`AppFrame.tsx:30-33`「width 0 keeps the subtree mounted (never unmount on close)」。
- 主题资源（`workersUiTheme` 主题包）挂在**外框**上一次，所有页签共用；先前是逐面板克隆一份 `ResourceDictionary`。
- 空态（右栏开着但一条页签都没开）不给空白：列一组按钮（工作台 / 文件 / 终端 / 检查器），点哪个开哪个页签。空态是「入口」，不是「缺内容」。
- 四个内容宿主的 `Content` 直接绑当前工作区的模型（`FilesTreeHost` → `FileTree`、`FilesViewerHost` → `FileViewer`、检查器 / 工作台 → VM 本身），切工作区自动换内容；面板不可见时不量测，模板不展开，视图仍按需创建。
- 依据：Cindy 的右栏页签由 registry 驱动、单例写在 kind 元数据上（`features/right-sidebar/types.ts:26-34, 64-70`）；壳子对具体 kind 零感知（`plugins/index.ts:12-20`）。dsh 的 shell 把三栏当同一条轨道的三个座位、关闭只收列宽（`ui-layout/src/client/AppFrame.tsx:1-14, 30-33, 143-146`）。
- 主题集中解析取 zcode：`theme_registry.rs:4-19, 220-236` 把调色板与内置主题收在一处，UI 只按名字取。

**与 Cindy 的差异（有意为之）**

Cindy 里 `file-browser` 可多开（`plugins/file-browser/index.tsx:90` 没有 `singleton`），Coax 按用户口径把「文件」定为单实例：资源管理器 + 查看器共用一套树与选中态，第二条页签只会重复同一棵树。Cindy 的 `review` / `subagents` / `orca-workers` 是单例，与 Coax 的「工作台 / 文件」定性一致。

### 2.6 三栏 chrome：一条顶栏 + 三组子按钮（第 6 条）

**目标形态（两态，⊟ = 右栏开关，同一图标同一命令）**

```
右栏关闭
┌────────────────────────────────────────────────────────────────────────┐
│ [Coax] [文件] [AGENT▾] …                       主题 设置 命令面板 – □ × │  ← 全局顶栏
├──────────────┬─────────────────────────────────────────────────────────┤
│ 工作区        │ <工作区> · <会话>   Zap 历史 导出 + 重启            … ⊟ │  ← ⊟ 在 Chat 顶栏最右
│  · agent A   │                                                         │
│  · agent B   │  会话流 / 输入卡                                         │
└──────────────┴─────────────────────────────────────────────────────────┘

右栏打开
┌────────────────────────────────────────────────────────────────────────┐
│ [Coax] [文件] [AGENT▾] …                       主题 设置 命令面板 – □ × │
├──────────────┬──────────────────────────────┬──────────────────────────┤
│ 工作区        │ <工作区> · <会话>  Zap 历史 … │ [文件 ×] cmd.exe  +  ⊟  │  ← ⊟ 移到右栏顶栏最右
│  · agent A   │                              │ ┌──────────────────────┐ │
│  · agent B   │  会话流 / 输入卡              │ │ 页签内容              │ │
└──────────────┴──────────────────────────────┴──────────────────────────┘
```

> 图里的「主题 设置 命令面板」落在左侧 rail 的图标列（§2.2）；页头实际只画品牌 / 文件 / AGENT / 状态与窗口三钮。

**设计决定**

- 顶部只留**全局**项：品牌 / 文件菜单 / AGENT 下拉 / 状态胶囊 / 窗口三钮（最小化、最大化、关闭）；应用级入口（主题包 / 设置 / 命令面板）挂在左侧 rail 的图标列（§2.2），与会话动作分开两处。会话级动作不放在这条全局带里。
- 三栏各自有子按钮行：左侧栏顶部是「新 agent / 添加工作区」；中间 Chat 面板顶栏是「额度胶囊 + Automation / 历史 / 导出 / 新会话 / 重启」，右栏关闭时再加最右的 ⊟；右侧面板顶栏是页签条 + 「新建终端页签」+ 右栏打开时最右的 ⊟。
- **⊟ 只存在一份，随右栏状态换宿主**。右栏关闭时，它在 Chat 面板顶栏最右端（紧贴分隔条），点它打开右栏。
- 右栏打开时，⊟ 从 Chat 面板顶栏消失，出现在右侧面板顶栏的最右端（页签条与页签操作的右侧），点它收起右栏。Chat 顶栏因此不会同时出现「打开」与「收起」两枚键，右栏顶栏也不会与 Chat 顶栏重复放置。
- 三栏之间有可见分界（分隔条 + 各自顶栏的底边），读起来是三个有独立标题栏的面板，而不是一整块内容。
- 依据：dsh 的 shell 是三个同轨道的座位，各自渲染自己的 header（`AppFrame.tsx:174-193` 的 `sidebar` / `conversation` / `details` 槽位）；会话级 actions 挂在会话标题行（`ConversationRoot.module.css:53-66, 121-138`）。Cindy 的 Shell 页头右端只放窗口钮（`ContentHeader.tsx:176-184`），会话动作收在会话标题行（`SessionContentHeader.tsx:517-527`）。两态换宿主的形态取自用户提供的 VS Code 截图：关闭态 ⊟ 在 Chat 顶栏最右，打开态 ⊟ 在右栏顶栏最右。

**与第 2 条的衔接**

第 2 条要求「右栏开关不在最左边」，本节把它落到「随右栏状态在 Chat 顶栏最右 / 右栏顶栏最右之间移动」；第 3 条要求「会话动作键跟着 primary 面板走」，本节把它们收进 Chat 面板自己的顶栏。两条合起来：全局带只放全局项，会话项归 Chat 面板，面板项归右栏。

---

## 3. 本轮代码落点

状态标记：**已改** = 代码已写入当前工作副本；**待改** = 结论确定、改动未落。

| 行为 | 文件 | 状态 |
|---|---|---|
| 默认零 agent；首条消息就地起 agent | `ViewModels/MainWindowViewModel.cs` 构造期不再自动 `StartAsync`；`SendAsync` 在 `_activeSession is null` 时先 `CreateSessionAsync(null)` | 已改 |
| 工作区 → agent 树（视图模型侧） | 同文件：`WorkspaceRow`（含 `Agents`）、`LoadWorkspaces`、`LaunchAgent` / `OpenAgent` / `CloseAgent`、`StartNewAgent` / `ActivateAgent` / `CloseAgentAsync`、`AgentsChanged` | 已改 |
| 多工作区驻留与跨工作区操作 | `Services/WorkspaceHost.cs`（`Changed` 事件、`Ensure` 内挂 `Host`）、`Views/MainWindow.axaml.cs`（`OnAgentLaunchRequested` / `OnAgentOpenRequested` / `OnAgentCloseRequested`、`OpenWorkspaceInProcessAsync` 返回切到的 VM；换 DataContext 时 `UnhookWorkspace` 摘旧 VM 事件、`ResetWorkspaceViewCaches` 清窗口级缓存） | 已改 |
| agent 行的归属 | `ViewModels/SessionRuntime.cs` 的 `SessionTabRow.WorkspacePath` | 已改 |
| 左栏 XAML 改成「工作区 → agent」两层树（删掉会话标签段与侧栏历史列表） | `Views/MainWindow.axaml` 左侧栏（`WorkspaceTree`，行双击走 `OnWorkspaceTreePressed`）；`ViewModels/MainWindowViewModel.cs` 的 `LoadWorkspaces` 就地合并、行序稳定 | 已改 |
| 弹层锚定 | `Views/MainWindow.axaml`（`HistoryPopover` / `ThemeMenuPopover` 进 `FlyoutLayer`）、`Views/MainWindow.axaml.cs`（`PlaceFlyouts` / `PlaceFlyoutBeside` / `HookFlyouts` / `OnWindowLayoutUpdated`；历史在右栏最大化时退到右栏收起键） | 已改 |
| 右栏单一外框 + VS Code 式页签（工作台/文件/终端/检查器同级） | `Views/MainWindow.axaml`（`DetailsFrame` + `DetailsTabStrip` + 四个内容宿主 + 空态）、`Views/MainWindow.axaml.cs`（`ApplyWorkersResources` 挂到外框、四个宿主 `Content` 绑当前工作区的模型、`MaterializePaneHosts` 只管终端宿主、页签条滚轮横滚与 `BringIntoView`） | 已改 |
| 页签实例规则：工作台 / 文件 / 检查器单例，终端多实例 | `ViewModels/MainWindowViewModel.cs`（`ShowPaneTab(kind)` 单例聚焦、`NewTerminalTabCommand` 追加终端、`ApplyPaneState` / `PaneStateSnapshot`）、`Services/LayoutStore.cs`（`WorkspaceLayout.DetailsKinds` 页签集合持久化） | 已改 |
| 右栏空态按钮组 | `Views/MainWindow.axaml`（空态面板四个按钮）、`ViewModels/MainWindowViewModel.cs`（`HasAnyDetailsTab`；关掉最后一条页签仍保持右栏打开） | 已改 |
| 三栏 chrome：全局顶栏只放全局项；⊟ 随右栏状态在 Chat 顶栏最右 ↔ 右栏顶栏最右之间移动 | `Views/MainWindow.axaml`（`HeaderGrid` 重排、rail 去掉右栏开关、两处 ⊟ 互斥绑定、Chat 顶栏 `Border.chatHeader` 样式）、`Views/MainWindow.axaml.cs`（`ApplyLayoutColumns` 的 `HeaderGrid` 列宽） | 已改 |
| 历史默认过滤与副标题 | `ViewModels/MainWindowViewModel.cs` 的 `ApplySessionFilter`（`MinHistoryMessages = 5`）与 `SessionListItem.MetaText`（消息数 · 模型 · agent · 时间） | 已改 |

本轮自审补的四处（都落进了上面的行为，单列出来便于复测）：

- 双击工作区行：Button 在类处理器里把 `PointerPressed` 标成 `Handled`，XAML 上的实例处理器收不到；单击切工作区又会重建行模板，Avalonia 的 `DoubleTapped` 按「同一元素」判双击会失配。改为在 `WorkspaceTree` 的隧道阶段用平台 `ClickCount` 判定（`OnWorkspaceTreePressed`），并用 `Tag="workspace-row"` 排除行尾的「+」。
- 关掉最后一条页签不再收起整列：右栏保持打开、显示空态按钮组（否则 §2.5 的空态永远看不到）。
- 页签条 38px 高放不下滚动条：改为 `HorizontalScrollBarVisibility="Hidden"` + 滚轮横滚，切换页签后 `BringIntoView` 把当前页签滚进视野。
- 「重新打开已关闭的工作台 / 文件 / 检查器页签」统一走 `ShowPaneTab(kind)`：此前只改 `DetailsTab`，数值没变时命令会变成「收起面板」。

第二轮自审补齐的三处（都在页签框架这一族里，复测时一起看）：

- PTY 只在该页签真正显示时启动：右栏关着、或停在别的页签上时，恢复出来的终端页签不拉起 shell。
  入口是 `SyncTerminalHosts` 对当前页签的 `EnsureStarted()`（判定条件 `ShowTerminalPanel` 已含
  `DetailsOpen` 与页签相等）；`TerminalPanel` 在 DataContext 落地且 `IsEffectivelyVisible` 时再兜一次，
  `ApplyPaneState` 只建页签对象、不碰 PTY。
- 页签条的滚轮横滚放在隧道阶段：`ScrollViewer` 的类处理器会先吃掉纵向滚轮并标 `Handled`，
  XAML 上的实例处理器收不到（`Hook` 里 `AddHandler(..., RoutingStrategies.Tunnel, handledEventsToo: true)`）。
- 历史弹层在右栏最大化时直接把锚点定为右栏页签条上的收起键：列宽压到 0 时按钮仍留在可视树里，
  `IsEffectivelyVisible` 不感知裁剪，按可见性退让并不可靠。

`session/load` 失败的可见化补了一处：主区 `SystemRow` + 日志原文之外再弹一次 toast，只对当前会话提示，
后台工作区的失败不串到前台；历史弹层顶部的 `SessionLoadError` 只承接列表读取失败（载入失败会先关掉弹层）。

Review 复核补的四处：

- 右栏宿主的内容改绑当前工作区（文件树 / 查看器 / 检查器 / 工作台）。此前由 code-behind 只在
  `Content is null` 时回填，切工作区后宿主仍挂着旧工作区的模型；现在 `Content` 绑在 DataContext 上，
  切工作区自动换内容，面板不可见时不量测、模板不展开，懒加载保持不变。
- 切工作区时清窗口级缓存并解绑旧 VM 事件：终端宿主按页签 id 缓存（`term-1` 在不同工作区重名）、
  `WorkbenchTabs` / `InsUsageBar` 的引用属于上一个工作区的模板，`UnhookWorkspace` 摘掉旧 VM 的
  事件订阅（它仍驻留在宿主里继续跑）。
- 空页签列表能恢复成空态：新增 `ApplyPaneLayoutState(kinds, tab, open)`，恢复期间抑制「设
  `DetailsTab` 即把该 kind 放回页签条」的副作用（此前显式空列表会被重新填上）。
- 删掉无 XAML 入口的面板 detach 代码（`OnDetachPaneClick` / `ReattachPane` / `DetachedPaneWindow`）。

---

## 4. 复测清单（按用户原话逐条走）

1. 冷启动后左栏每个工作区行下都没有 agent；单击别的工作区，主区换过去，无任何 toast；双击工作区行，出现一条 `启动中 → 就绪` 的 agent 行；再切走切回，两条 agent 行都在。
2. 点左 rail 主题包键，弹层出现在该键右侧、与 rail 同高；左 rail 找不到右栏开关；右栏关闭时 Chat 顶栏最右端是 ⊟（打开右栏），点开后 Chat 顶栏的 ⊟ 消失、右栏顶栏最右出现 ⊟；再点它右栏收起、⊟ 回到 Chat 顶栏最右。
3. 页头只有全局项（品牌 / 文件 / AGENT / 状态 / 窗口三钮；主题 / 设置 / 命令面板在左 rail 图标列）；五颗会话动作键在 Chat 面板自己的顶栏里；点历史键，弹层出现在它正下方（右栏最大化时贴在右栏顶栏下）；三栏之间有明显分界。
4. 会话历史里 `numMessages < 5` 的条目默认不显示；点一条历史会话，主区出现该会话的重放消息；人为让 `session/load` 失败时，主区出现错误行并弹一次 toast；把 `~/.grok/sessions` 读坏（或目录无权限）再打开历史，弹层顶部出现错误文案。
5. 右栏依次切工作台 → 文件 → 终端 → 工作台：外框、背景、圆角、配色不变化；终端里的进程与滚动位置保持；文件树展开态保持。
6. 右栏空态：四条页签都没开时显示四个按钮（工作台 / 文件 / 终端 / 检查器），点哪个开哪个；工作台与文件重复点只聚焦已有页签；终端重复点会多出一条终端页签，关掉一条不影响其它；worker 面板与文件、终端并排在同一条页签条上。

---

## 5. 已知边界

- zcode 桌面右栏的源码/输出未取到证据（见 §1.3 末尾）：页签与外框的结论取自 dsh 的 `AppFrame` 与 Cindy 的 kind 注册表，zcode 只贡献主题集中解析与「会话按工作区寻址」两条。
- Cindy 的双击手势是重命名，Coax 的双击是起 agent；两者在同一控件上互斥，Coax 把重命名放在右键菜单里。
- dsh 的 `+` 按钮、Cindy 的 SquarePen 都是「显式按钮起会话」。Coax 采用双击工作区行（用户指定），工作区行右键菜单里同时保留「新建 agent」一项作为等价入口。
- dsh 的 client 包内没有原生窗口按钮（它由宿主 shell 提供窗口 chrome），所以「全局顶栏含最小化 / 最大化 / 关闭」沿用 Coax 自绘标题栏的既有形态；dsh 提供的证据是三栏座位结构与「各栏渲染自己的 header」（`AppFrame.tsx:174-193`）。
- Cindy 的 `file-browser` 可多开，Coax 按本用户口径定为单实例；差异已写在 §2.5 末尾。
- 终端多实例的「多」在本轮按页签数（多个 PTY）实现；同一 PTY 的多视图（分屏）不在本轮范围。
- 右栏页签集合在切工作区与退出时写进 `coax-layout.json`（`WorkspaceLayout.DetailsKinds`，终端按条数重复 2）。恢复终端页签会在同一 cwd 起新的 PTY，进程里的历史不跨重启；条上最多恢复 8 条终端，坏文件不会在启动时拉起一堆 shell。
- 页签条超宽时靠滚轮横滚（38px 的条里不画滚动条），切页签 / 新建终端后 `BringIntoView` 把当前页签滚进视野。
- 主题 / 设置 / 命令面板沿用左 rail 的图标列（§2.2），页头右端只留窗口三钮；两处入口不做重复放置。
- 左栏的 agent 列表在 `RefreshSessionTabs` 里随会话状态刷新（`AgentsChanged`）。`LoadWorkspaces` 就地合并行与 agent 列表，行对象与滚动位置保持不变。
- 右栏顶栏的按钮顺序是「页签条 → 新建终端页签 → 最大化 / 还原 → ⊟」。最大化沿用既有能力（`DetailsMaximized` 把 center 列压到 0），历史弹层在这个状态下以 ⊟ 为锚点。
- 终端 PTY 的启动时机由「页签可见」决定：恢复出来的终端页签只还原条数，第一次显示时才起 shell；关掉右栏不结束 PTY（子树保持挂载）。
- 切工作区时右栏视图按新工作区重建（宿主内容跟着 DataContext 换）：目录树的展开态、打开的文件、检查器选中通道在 VM 里保留，各面板的滚动位置会重置；后台工作区的终端进程不受影响。

---

## 6. 2026-11-15 运行时几何对标（本机 dsh web）

基准是用户在本机起的 dsh web（DeepSeek Harness，127.0.0.1:3080），用浏览器实测 DOM 几何，不靠截图目测。

**三栏列宽（右栏打开）**

下表是本轮 `--mock --shot` 的实测（`shot-r3/41-layout.probe.txt`，每个宽度先写宽度、等 450ms 再读数）。
Coax 侧写成 `RootShell` 的四列：sidebar / center / 4px 中缝 / details。

| 窗口宽 | dsh（浏览器 DOM） | Coax（RootShell 列） |
|---|---|---|
| 1920 | 280 / 920 / 720 | 未测（规则：中栏吃剩余） |
| 1600 | 280 / 600 / 720 | 280 / 596 / 4 / 720 |
| 1440 | 280 / 440 / 720 | 280 / 436 / 4 / 720 |
| 1280 | 280 / 400 / 600 | 280 / 400 / 4 / 596 |
| 1100 | 280 / 400 / 420 | 280 / 400 / 4 / 416 |
| 1024 | 280 / 400 / 344 | 280 / 400 / 4 / 340 |
| 980 | 56 / 400 / 524 | 56 / 400 / 4 / 520 |

规则同形：左栏 280；中栏吃剩余宽度、保底 400；右栏按剩余求值、封顶 720；窄于 1024 左栏收成 56 的 rail。
每个宽度差出来的 4px 是 Coax 自己那条 4px 中缝（它从 details 列里扣）；dsh 的栏间分隔在布局宽度里。

**结构对齐（2026-11-15 第二轮改动）**

本轮把三栏从「全局横条 + 各栏内容」改成 dsh 的「各栏自带顶段、内容从 y=0 起」。实测
（`shot-r3/00-main.tree.txt`，1440×900，右栏打开）：

- 全局 43px 顶栏已删除：`Grid#RootShell [0,0 1440x900]`，`Border.leftRail [0,0 280x900]`、
  `Border#ChatHeader.chatHeader.session [0,0 436x76]`、`Border#DetailsFrame [720,0 720x900]`。
- 左栏 280 是整列内容宽：品牌行 60 高（图标 + Coax / AGENT CLIENT + 折叠键），其下是应用入口、
  AGENT 行与工作区树。56 图标 rail 只在 `SidebarCollapsed` 或窗口窄于 1024 时出现（980 实测
  `RootShell=[56,400,4,520]`）。
- 中栏页头两行：空态 40、会话态 76（标题行 + Chat / Trajectory 页签）。
  `Button.chatTab.active [0,0 64x28]`、`Button.chatTab [66,0 80x28]`，状态胶囊
  `Border.statusPill [217,9 77x25]`、额度 `Border#UsagePill [310,8 201x28]` 都在标题行里。
- 窗口三钮跟着右栏走：右栏关闭时落在会话面板右缘，右栏打开时在右栏页签条右端。

**输入卡**：dsh 的输入卡在中栏里居中并封顶 877（会话态 877×98，seat 高 128，圆角 28）。Coax 落地为「按中栏实际宽度写宽度：min(877, 中栏 − 32)，HorizontalAlignment=Center」。没有用 Stretch + MaxWidth：Avalonia 在 Stretch 被 MaxWidth 夹住后靠左排，宽栏（右栏关闭、中栏 1156）时卡会贴左，实测 x=16；改成写宽度后 x=140、宽 877，居中成立。

**输入卡工具条**：中栏窄到 520 以下（右栏 720 打开时中栏 436）时收起 MODEL / REASONING EFFORT 两个微标签，只留下拉；模型没声明推理强度取值域时整组照旧隐藏。判据是 ComposerCompact（由 ApplyComposerWidth 按输入卡实际宽度设置），两个标签的可见性由 ShowModelLabel / ShowEffortLabel 表达——Avalonia 的局部绑定优先于样式 setter，所以不能靠样式类隐藏。

### 6.1 真实通道验证（Grok / MyFlicker Deepseek V4 Flash 0731）

`artifacts\win-x64\Coax.Desktop.exe` + 独立 `CHATACP_HOME`，`--cwd D:\SDK\COAX --autorun "回复一行：COAX-LIVE-0731-OK" --shot <dir> --shot-wait 95`。

实测（`shot-live8`）：77 张 PNG、`err.txt` 0 字节；AGENT 下拉 `sel=Grok 0731 items=7`，模型下拉 `sel=MyFlicker Deepseek-V4 Flash 0731 items=28`，状态胶囊 `就绪`，额度胶囊 `Free · 已用 0% · 6.7 天后重置`；会话流里用户行 `回复一行：COAX-LIVE-0731-OK`、助手行 `COAX-LIVE-0731-OK`（真实往返）。live8 跑在结构改造前：`Border.leftRail [0,43 336x857]`、`SidebarSplitter [330,43 6x857]`、`DetailsFrame [740,43 700x857]`、`ComposerShell [16,753 368x86]`（左栏 336、中栏 400、右栏 700）。结构改造后的 mock 读数见 §6。

钉住模型的配置与启动命令存档：`docs/evidence/2026-11-15-coax-dsh-parity/`（`agents-0731.json` + `run-live-0731.ps1`）。

结构改造后复跑（`shot-live-r`，同一份存档配置，81 张 PNG、`err.txt` 0 字节）：AGENT 下拉 `sel=Grok 0731 items=1`，模型下拉 `sel=MyFlicker Deepseek-V4 Flash 0731 items=28`，会话行 `回复一行：COAX-LIVE-R3-OK` / `COAX-LIVE-R3-OK`；几何 `Border.leftRail [0,0 280x900]`、`Border#ChatHeader.chatHeader.session [0,0 436x76]`、`Border#DetailsFrame [720,0 720x900]`、`Border#ComposerShell [16,796 404x86]`；`44-wire.probe.txt` 为 `bytes=1665267 lines=551`，`agents.json` 跑完仍是预设置信（未被 B3 夹具覆盖）。

**模型固定（实测坑）**：`agents.json` 里 id 为 `grok` 的预设走 Coax 的 grok 参数面（`BuildProfile` 的 verbatim 只对非 grok 预设生效），它自带的 `args` 不会被采用，所以往 `args` 里加 `-m <modelId>` 无效——进程实测是 `grok agent --always-approve --no-leader stdio`，模型落到 CLI 默认值。要固定模型有两个办法：界面上用模型下拉（走 `session/set_model`），或在 `agents.json` 里另建一个别的 id 的 grok 预设（逐字透传），把它设成 `defaultAgent`。本轮用后者取证。

### 6.2 空工作区页头的旧文案

没有活动会话时（冷启动的空工作区、关闭最后一个会话），页头沿用字段初值，长期显示「启动中」与「额度读取中…」，读起来像启动卡住。已改为共用 `SetIdleStatus()`：胶囊「就绪」、悬停「没有打开的会话」、额度「未连接」。取证（结构改造后复跑 `shot-empty-r`，81 张 PNG、`err.txt` 0 字节）：`00-main.style.txt` 里 `TextBlock.statusText [19,0 24x15] text="就绪"`、`Border.usagePill [176,6 64x28]` 内 `text="未连接"`；同轮 `00-main.tree.txt` 显示 `Border#ChatHeader.chatHeader [0,0 436x40]`（空态 40 高）与 `Border.leftRail [0,0 280x900]`。

### 6.3 取证管线的三处修复

- **`--wire` 归档整轮一份**：`WireLogRecorder` 用 `FileMode.Create` 打开文件，而一次 `--shot` 取证跑里 `session/new` 会调用多次（`33-mcp-servers.probe.txt` 的 `session.newLines=4`）。旧写法每次 `CreateSessionAsync` 都新建归档器，等于在同一路径上反复截断；现改为进程内单例（`_wireLog ??=`），整轮写同一份文件。对照（同一 mock 命令）：单例版收尾 `bytes=472689 lines=136`；把这一行改回「每次新建」的临时包，同一命令的归档长度涨到 1,743,858（多个句柄写同一路径，长度不再对应单轮报文）。此前报告里「`--shot` 下归档恒 0 字节」在本会话两种写法下都未能复现（短等待 8s 与 40s 均在数秒内出现 23 万字节），因此本次关闭的是「重复截断」这一确定缺陷，并补上归档自检。
- **归档自检**：取证收尾写 `44-wire.probe.txt`（路径 / 字节数 / 行数 / 首尾两条记录），用 `FileShare.ReadWrite` 读取，归档器仍在写也能读。本轮读数：`bytes=472689 lines=136`，首条 `initialize`（out）、末条 `elicitation/create`（in）。
- **隔离 home 的 `agents.json` 不再被夹具覆盖**：B3（预设 mcpServers 取证）会往隔离 home 写 demo 夹具，此前跑完就留在那里，真实通道的钉模型配置因此丢失。现在取证前备份、收尾写回，并留 `45-agents-restore.probe.txt`；本轮读数 `restored=True`，盘上内容与取证前一致。