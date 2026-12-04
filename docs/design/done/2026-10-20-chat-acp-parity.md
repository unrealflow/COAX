# 2026-10-20 — ChatACP 0.24.6 ⇒ Coax 功能面对照表（R1 / S3 批次 1）

需求 R1（用户原话）：「ChatACP 已有的功能需要全部支持实现」。对应 `2026-10-20-coax-desktop-round2-plan.md` S3 批次 1 的交付承诺。本文是 R1 的实现范围依据：ChatACP 功能面 → Coax 现状（已有 / 部分 / 缺口 / 不适用），逐条给证据。

## 方法与证据源

| 源 | 路径 | 取证手段 |
| --- | --- | --- |
| ChatACP 0.24.6 | `C:\Users\Administrator\.vscode\extensions\chatacp.chatacp-0.24.6` | `package.json` 全读；`dist/extension.js`（4.8 MB bundle）rg 提取 `registerCommand(...)`；侧栏 webview 实际是 `media/next/next.js`（576 KB，`#next-root`，webview 标题 "ChatACP next"，宿主接入面 2026-10-14 已核实），其内置两个宿主消息 API 对象（`Re`=主聊天 46 项、`Te`=workers 42 项）用字面量提取 |
| 其余 webview | `media/acp-chat`（markdown/messages.css + nova、vscode-dark 主题包 + codicons/highlight/mathjax/mermaid vendor）、`media/acp-agent-config/agent-config.js`（38 KB）、`media/acp-vpn/vpn-panel.js`（14 KB）、`media/mcp/*.mjs`（context / wci / workers / tools） | 文件清单 + 关键词计数 + 文案正则 |
| Coax | `D:\SDK\COAX\desktop`（git 大量 M/??，以当前工作区代码为准）＋ `docs/design/2026-10-20-common-features-cindy-zcode-dsh.md`、`docs/design/2026-10-14-nx-to-coax-ui-map.md`、coax-desktop 取证记忆 | grep 关键词逐项核对，每行给文件:行号或特征串 |

ChatACP 面总量：**命令 18 条**（`chatacp.*`，package.json contributes.commands，与 `dist/extension.js` 18 个 `registerCommand` 一致）、**视图 1 个**（activitybar 容器 `chatacp` + webview `chatacp.chatView`）、**配置项 36 个**（chatacp.*）、**webview→宿主消息类型 88 个**（chat 46 + workers 42）。

## 一、会话 / chat（`media/next` Re API + `media/acp-chat`）

| # | ChatACP 功能 | 证据（源 + 特征串） | Coax 现状 | 结论 |
| --- | --- | --- | --- | --- |
| A1 | 发送 / 取消 / 回合流式渲染 | next.js `send:(e,r,o)=>pe({type:"send",text:e,images:r,files:o})`、`type:"cancel"`；`acp-chat/shared/markdown.js`、`messages.css` | `MainWindowViewModel.SendAsync` + `Coax.Acp` 回合流；MarkdownBlock | 已有 |
| A2 | **busy 排队**（回合中继续输入，排队后 dequeue 逐条发） | next.js `Queue`(×64)、`dequeueSend`、`type:"dequeueSend",id` | `QueuedMessages` + `dequeue` 逐条发送（MainWindowViewModel.cs `SendTextAsync`/`RefreshQueued`） | 已有（2026-10-20 批次 2） |
| A3 | steer（回合中改道） | next.js 0 命中（本轮实测）——0.24.6 亦无 steer | 同左无 | 不适用 R1（steer 属 R2 共有集 C10，来自 dsh） |
| A4 | 权限请求卡（多选项 / 拒绝） | next.js `permissionResponse:(e,r)`、`"Deny"`（extension.js 命中） | `PermissionCardRow`（Rows.cs:430）+ `ShowPermissionCard`/`RequestPermissionAsync`（MainWindowViewModel.cs:2004/2044） | 已有 |
| A5 | elicit 追问表单（多题 / 进度点 / 单题导航） | next.js `elicitationResponse:(e,r,o)` ×13 | `ElicitationCardRow` + 题点/导航/选项（Rows.cs:468-610、App.axaml:336） | 已有 |
| A6 | plan 记录展示 | next.js `plan`(×69)；extension.js plan update | `PlanRow` + `PlanEntryViewModel`（Rows.cs:702-727）、`WorkerPlanEntries`（MainWindowViewModel.cs:3421） | 已有 |
| A7 | diff 变更条 Keep / Undo / 全部 / 打开 diff | next.js `keep/undo/keepAll/undoAll/openDiff` ×2 两组 | `ChangeTracker`（Keep/Undo 台账, KeepAsync）、`change_snapshot` MCP 项（McpToolSurface.cs:33）、变更条（MainWindow.axaml:657）、`DiffOpen` | 部分已有（单项+全部+MCP 联动有；「打开 diff 到 VS Code」语义由内嵌 DiffOpen 替代，hunk 级操作属 R2 C4） |
| A8 | 工具行 / 工具批 / 子代理行 | `acp-chat/shared/messages.css` `.tool-row`；next.js `openSubagent` | ToolRow/ToolBatchRow 模板（App.axaml 19 模板，取证 00m-00o）；子代理详情用「旁观」页镜像替代 openSubagent | 部分已有 |
| A9 | 打开文件 / 打开 URL | next.js `openFile`、`openUrl` | `MarkdownBlock.OpenLink`：http/https/mailto 走 `TopLevel.Launcher`，本地相对/绝对路径走默认程序；取证 20-markdown.links.txt（linkRuns=1 cursor=Hand） | 已有 |
| A10 | 模型 / 模式 / configOption 切换 | next.js `selectModel/selectMode/selectConfigOption` | `SetModelAsync`/`SetMode`/`SetConfigOption("reasoning_effort")`（MainWindowViewModel.cs:931/3056/3069；取证 `07-ins-worker` 证实真实发出） | 已有 |
| A11 | 上下文用量 donut + usage | next.js `.context-donut`/`.usage-fill-dot`/`donut`(×5)、`contextWindow`(×11) | `ContextDonutPercent` + `usagePill`/`insUsage*`（MainWindowViewModel.cs:1173-1230、CoaxControls.axaml:2455/3477） | 已有 |
| A12 | 订阅额度状态栏（Grok billing） | package.json `chatacp.statusBar.showBilling`；extension.js `_x.ai/billing` | `_quotaText`/`_quotaTooltip` 额度胶囊（MainWindowViewModel.cs:616-621；MainWindow.axaml:500） | 已有 |
| A13 | @ 文件引用（fileSuggest 补全） | next.js `fileSuggestQuery` | `MentionHits`/`RefreshMentions`/`InsertMention`（MainWindowViewModel.cs:410/1418/1131；取证 15-mention） | 已有（2026-10-21 实证）：fuzzy 打分 = 文件名前缀 > 文件名包含 > 路径包含 > 子序列；取证 `15-mention.probe.txt`（`rankPrefixFirst=True`、`fuzzyHasMainWindowViewModel=True`） |
| A14 | 粘贴文件名解析 resolvePasteFiles / 图片粘贴 | next.js `resolvePasteFiles:(e,r)` | `PasteIntoComposerAsync`（文件→位图→文本），取证 23-paste.probe.txt | 已有 |
| A15 | 附件（带 images:[] 发送） | next.js `send` 的 `images` 参数 | `ImageAttachment.ToBlock()` → `PromptAsync(blocks)` 原样透传 `{type:"image",mimeType,data}`；composer 待发送条目可移除；取证 28-image-attach.probe.txt（blockType=image、base64Len=96、空文本可发送） | 已有 |
| A16 | 会话历史（listSessions 分页/搜索 + load/resume/delete） | next.js `listSessions(cursor,query)/loadSession/resumeSession/deleteSession` | `RefreshSessionsAsync`/`LoadSessionPageAsync`（100 条/页 + `NextCursor`）/`ApplySessionFilter`/两步 `ConfirmDeleteSession`；取证 26*.probe.txt（37 条、过滤 10 条、确认条）与单元测试 `DeleteSession_RemovesSessionDirectory_AndDisappearsFromList` | 已有 |
| A17 | 新会话 / 重启 agent | next.js `newSession/restartAgent` | 新会话/重启按钮（MainWindow.axaml:358 五颗会话级动作） | 已有 |
| A18 | 导出 Markdown（主会话 + worker 焦点会话） | next.js `exportSession(filename,markdown)` ×2 | `ExportAsync` + worker 导出（MainWindowViewModel.cs:2427/3245） | 已有 |
| A19 | agent 认证 / 登出 | next.js `authenticate/logout/methodId` | `GrokSession.AuthenticateAsync` + `GrokProtocol.Authenticate`；设置页列出 initialize 的 `authMethods` 并调用 `authenticate {methodId}`；mock 演练取证 36-auth.probe.txt（`methods=1`、`status='已通过 mock-login 鉴权'`） | 已有（ACP 无 logout 方法，凭据由 agent 持有） |
| A20 | 主题包（classic/nova/vscode-dark + imageWeight/chromeOpacity/chromeBlur 插值） | `media/acp-chat/theme-packs/{nova,vscode-dark}`；package.json `chatacp.theme.*` ×7 | `ThemePackService`（packs 插值对齐 `packClassicMixCss`）+ `CoaxPalette`/`BackdropGlass`（chromeOpacity/blur） | 已有 |
| A21 | 数学 / 图表 / 高亮 | `media/acp-chat/vendor`（mathjax/mermaid/highlight/codicons） | 原生 `MermaidView`（flowchart 边标签/菱形/节点标签 + sequenceDiagram 虚线箭头与参与者）与 `MathView`（\frac/\sqrt/\sum 上下限、基线一致的盒模型）接入 `MarkdownBlock`，行内 `$…$` 用 InlineUIContainer 嵌真实控件；取证 32-diagram-math.probe.txt（`mermaidAssert=flowchart:OK,sequence:OK`、`mathAssert=fraction:OK,sum:OK`、`inlineAssert=OK`、`mdMathRuns=0`）；代码高亮沿用 `viewerLine` token 样式 | 已有（内置子集渲染，无 JS 宿主） |
| A22 | 通知下拉（完成通知 .notify-select）/ 复核循环 | next.js `Te` 头部下拉为 agent 切换；extension.js `chatacp.cron.feishu` | worker 头 `.notify-select` 三态 Primary/Next/关闭（merged duty 下 Next 置灰），切换落到 `WorkerPool.SetNotifyMode` 并回写列表 P/N 徽标；取证 `00r-worker-notify.probe.txt`（`options=3`、`rowModeNext=next`、`badgeNext=N`、`rowModeRestore=primary`） | 已有 |

## 二、agent 配置（`media/acp-agent-config` + agents.json）

| # | ChatACP 功能 | 证据 | Coax 现状 | 结论 |
| --- | --- | --- | --- | --- |
| B1 | 多 agent 预设定义与切换 | `chatacp.agents` 配置树（package.json）; next.js `selectAgent/switchAgent/listAgents` | `AgentCatalog`（读同一份 `~/.chatacp/agents.json` agents 段）+ 页头 AGENT 下拉（重启会话切换） | 已有 |
| B2 | agent-config 编辑器（save/delete/env/args/approvalMode/mcpServers/theme，agent-config.js 计数 50×env、22×mcpServers、17×save） | `media/acp-agent-config/agent-config.js` | 设置 →「Agent 配置…」浮层：预设列表 + id/command/args/env/mcpServers/approvalMode/spawnMode/defaultModel，保存/删除写回 `agents.json`（未知键保留 + `.bak`）；取证 25-agent-config.probe.txt（6 条预设、9 文本框、5 下拉） | 已有 |
| B3 | per-agent mcpServers / mcpTools 外挂注入（node 子进程） | package.json agents.mcpServers/mcpTools*；`media/mcp/tools-mcp.mjs` | `AgentPreset.McpServers` + `ParseMcpServers`（对象/数组两种写法）+ `BuildSessionMcpServers` 与内置 MCP 合并去重；取证 33-mcp-servers.probe.txt（预设 3 个 server，`session/new` 报 `mcpServers=3`） | 已有 |
| B4 | 审批策略（agentApprovalMode 六档 / autoApprovePermissions / confirmPolicy / confirmPatterns） | package.json 4 项配置 | 六档开关 + per-agent `approvalMode` + Core `ConfirmPolicy`（glob/regex，deny→ask→allow→default，正则 250 ms 超时）；取证 34-confirm-policy.probe.txt 与 `ConfirmPolicyTests`（9 项通过） | 已有 |
| B5 | fs 桥 caps + stale-write 守卫 + EOL/BOM 保真 | package.json `chatacp.fs.acpBridge/writeGuard/preserveEol` | `GrokFsBridge`（read/write caps + vision 直读）+ Core 写管线（stale-write 守卫 + EOL/BOM 保真，复用决策 §11-5） | 已有 |

## 三、workers（next.js Te API，42 个消息类型）

| # | ChatACP 功能 | 证据 | Coax 现状 | 结论 |
| --- | --- | --- | --- | --- |
| C1 | worker 生命周期（建 duty/agent/label、停、解散旁观） | next.js `create/stop/dismissSpectator/setPrimaryCreateLock` | WorkerPool 建/停 + duty 徽标 + `setPrimaryCreateLock`（锁上后 primary 新建被拒，写入 agents.json）；取证 37-create-lock.probe.txt（`workersBefore=2`、`workersAfter=2`、日志含 `setPrimaryCreateLock`） | 已有 |
| C2 | worker 多会话（标签 / 焦点 / 新增 / session 列表） | next.js `focusSession/addSession/listSessions(workerId,cursor)` | `SessionIds`+`ActivateSession`、`WorkerSessionTabs`、`AddSession/FocusSession`（取证 00j-00r、bubbles17-23） | 已有 |
| C3 | worker 逐项 setModel/setMode/setConfigOption/switchAgent | next.js 同名 4 项 | 全部有（MainWindowViewModel.cs:3008/3056/3069 + AgentCatalog 下拉；HostToolBridge workers.switch 语义在工作台） | 已有 |
| C4 | worker 会话历史 / 导出 / 复制 | next.js `listSessions/loadSession/newSession/exportSession/copyText` | worker 导出已有；历史浮层按该 worker 的 `Sessions` sessionId 过滤磁盘列表，条目可 `session/load` 挂回 worker（新标签页）；`copyText` 用系统剪贴板（取证 msgCopy.toast）；取证 38-worker-history.probe.txt（磁盘 37 条 → worker 作用域 1 条、`tabs=3`） | 已有 |
| C5 | 通知模式（primary / next / none）+ 通知帧 | next.js `setNotify(mode)` | `SetNotifyMode` + `WorkerNotifyOption`(Primary/Next/None)（MainWindowViewModel.cs:3142/3240-3242）+ `NotifyInbox` jsonl | 已有（评审方 common-features 文档 C15 一栏所记「notification 帧未订阅」与现状不符：`SessionNotification` 在 MainWindowViewModel.cs:1620 订阅；未核实的是「通知帧 UI 呈现完整度」） |
| C6 | workflow 引擎（run/stop/resume/select/validate…） | next.js `workflow*` 14 动词（create/select/updateScript/validate/run/stop/resume/delete/openFromLibrary/export/import/saveAs/rename/moveTo/reveal） | `WorkflowRunner` 全部动词（Create/SaveAs/Rename/MoveTo/Import/Export/Reveal/Delete）+ 工作台按钮行；取证 30-workflow-library.probe.txt（verbs=新建,另存为,重命名,移动,导入,导出,定位,删除）；引擎单测覆盖 saveAs/rename/moveTo | 已有 |

## 四、VPN（`media/acp-vpn`）

| # | ChatACP 功能 | 证据 | Coax 现状 | 结论 |
| --- | --- | --- | --- | --- |
| D1 | mihomo 管理（external-controller / mixed-port / URLTest 组 / 节点切换 / 订阅 / 测速 / 关闭全部连接 / 打开目录） | vpn-panel.html 文案 `external-controller`、`mixed-port`、`URLTest`、`订阅 / 测速`、`关闭全部连接`；`chatacp.vpn.showMenu` | `VpnService`（mihomo 生命周期/订阅下载/状态栏，其余全命中）+ `MihomoApi`（GET /proxies、PUT 选中、GET delay 测速）+ VPN 页签 + VpnPanel | 已有 |
| D2 | VPN 状态栏指示 | extension.js `chatacp.vpn.statusBar` 字面量 | VpnService 状态栏文本（`mixed=… 节点=…`） | 已有 |

## 五、WCI / host intelligence（`media/mcp`）

| # | ChatACP 功能 | 证据 | Coax 现状 | 结论 |
| --- | --- | --- | --- | --- |
| E1 | WCI 索引（search/extract/related + 缓存统计 / 清缓存 / 冷启动种子） | `wci-mcp.mjs`（50 KB，`wci_search/wci_extract/wci_related`）；命令 `chatacp.wci.showStats/clearCache/seedIndex` | `WciIndex`+`WciIndex.Modules`（47+25 KB）、McpHost `chatacp-wci` 服务、WCI 页签（wci_search discover 实况） | 已有 |
| E2 | host_context（快照 / memory_search / memory_checkpoint） | `context-mcp.mjs`（`host_context`、`ask_user`） | McpToolSurface `host_context` 三动作 + `MemoryStore`（McpHost.cs:343-348） | 已有 |
| E3 | Keep 触发决策记忆（intelligence.enabled） | package.json `chatacp.intelligence.enabled`；next.js `memorySample`(×7) | `MemoryStore` 挂 McpToolSurface（`memory`=MemoryStore，McpToolSurface.cs:15）；`ChangeTracker.KeepAsync` 保留时写一条决策记忆（同一改动重复保留只记一条）；取证 `14d-keep-memory.probe.txt`（`entries=1`、`storeExists=True`、`assert=OK`） | 已有 |

## 六、MCP 工具面 / 桥

| # | ChatACP 功能 | 证据 | Coax 现状 | 结论 |
| --- | --- | --- | --- | --- |
| F1 | 内置四 MCP 注入 session/new | `media/mcp/{context,wci,workers,tools}-mcp.mjs` | `McpHost` 四服务 `chatacp-tools/context/wci/workers` + Bearer http 注入（McpHost.cs:113-116） | 已有 |
| F2 | tools-mcp：view_image + browser | `tools-mcp.mjs` `name: 'browser'`、`name: 'view_image'` | `ViewImageService` + `BrowserCdp`（McpToolSurface 归 chatacp-tools） | 已有 |
| F3 | workers-mcp（send/wait/list 模式） | `workers-mcp.mjs` `"send"/"wait"/"list"/"primary"` | `chatacp-workers` 五工具（McpToolSurface WorkersToolMode） | 已有 |
| F4 | host fs 桥白名单（fs/terminal + Bearer 鉴权） | tools/context mcp 复用；扩展侧 fs 读转发 vscode.workspace.fs | `HostToolBridge`（15 工具白名单 15/15 PASS）+ `GrokFsBridge` | 已有 |

## 七、验证 / 自动化 / 通知

| # | ChatACP 功能 | 证据 | Coax 现状 | 结论 |
| --- | --- | --- | --- | --- |
| G1 | Validation Task（enabled/source/task/script/timeout/maxLog + VS Code tasks.json 语义） | package.json `chatacp.validation.*` ×5；next.js `setValidation*` ×5 | `TaskRunner`（JSONC、`dependsOn` 顺序、`options.env`、`${workspaceFolder}`/`${env:}`、shell/process、超时、尾部截断）+ `ValidationSettings` 的 enabled/source/task/script/timeout/maxLog + 自动化面板源选择；取证 35-validation.probe.txt（`depends.orderOk=True`、`process.ok=True`、`truncMarked=True`、`timeout.error='任务超时（0.6 秒）'`、`disabled.detail='validation 未启用'`） | 已有 |
| G2 | cron 作业 + agent 代跑 + 飞书推送 / 测试频道 | next.js `createValidationCronConfig/setValidationCronSecret/testValidationCronChannel/runValidationCronJob`；extension.js `chatacp.cron.feishu` | `AutomationService`（cron 调度 + JobFired + 飞书 webhook POST）+ AutomationPanel（cron/tasks/git/飞书/auto-continue） | 已有（agent 代跑→推飞书链路未核实） |
| G3 | 完成通知 / 状态帧 | extension.js `type:"feishu"`；next.js `notify`(×16) | 见 C5：订阅已有，Inbox jsonl 已有 | 已有 |

## 八、宿主壳专属（VS Code 能力，桌面壳另解）

| # | ChatACP 功能 | 证据 | Coax 现状 | 结论 |
| --- | --- | --- | --- | --- |
| H1 | showLog / showTraffic（输出通道） | 命令 `chatacp.showLog/showTraffic` | 等价物：Inspector 报文检查器（Ctrl+I，通道=主会话/各 worker/运行日志）+ NDJSON 归档（`--wire`） | 已有替代 |
| H2 | Inspector dev-server / snapshot pump | package.json `chatacp.inspector.*` ×2 | Ctrl+I 内嵌面板替代 webview（insTimeline/复制 TSV/清空） | 已有替代 |
| H3 | reloadExtensions / dsh.stop / URI 处理 | 命令 `chatacp.reloadExtensions/dsh.stop`；activationEvents `onUri` | 不适用（VS Code 宿主专属） | 不适用 |
| H4 | 命令面板动机（VS Code F1） | — | 壳内已有（Ctrl+K，`PaletteOpen`+CommandItem；R3-P1-3 语义服务端已 ship） | 已有 |
| H5 | VS Code 终端 / 文件树（host 侧） | — | Coax 超集：TerminalHost/TerminalPanel + FileTreePanel（R3/S4 各自深化） | 已有（超集） |

## P0 / P1 缺口汇总

**P0（1 项，已关闭）**
1. **busy 排队**：回合进行中允许继续输入、入队、逐条 dequeue 发送（A2；ChatACP `dequeueSend` 直接对齐）。这是 R1 里 ChatACP 有而 Coax 明确禁掉的唯一交互缺口。→ **已实现（2026-10-20 批次 2）**。

**P1（8 项：8 项已关闭）**
2. 粘贴文件 / 图片解析（A14，对齐 `resolvePasteFiles` + composer 图片附件）。
   → **已实现（2026-10-21 批次 4）**：`MainWindow` 隧道段拦 composer 内 Ctrl+V，`PasteIntoComposerAsync` 按
   「文件 → 位图 → 文本」取第一个非空来源，文件转 `@相对路径`（工作区外退绝对路径），位图落临时 PNG 后再转引用。
   系统剪贴板分支已实测（`shot-b04-a19-r2/23-paste.probe.txt`：`after-text-paste='前缀 pasted-text'`）；文件与位图分支用内存
   `DataTransfer` 直接喂粘贴入口验证（`shot-b06-r4/23-paste.probe.txt`：`fileText='@README.md '`、
   `bitmapText='@C:/Users/Administrator/AppData/Local/Temp/coax-paste-161452007.png '`）。
   剪贴板被其它进程独占（`CLIPBRD_E_CANT_OPEN`）时重试 3 次后静默返回并提示，不再把异常抛到 UI 线程。
3. 附件 images 直传（A15）→ **已实现（2026-10-21 批次 5）**：`ImageAttachment.ToBlock()` 生成
   `{type:"image",mimeType,data}`，`SendTextAsync(images)` 与文本块同一 `session/prompt`；取证 `28-image-attach.probe.txt`。
4. agent-config 编辑器（B2）→ **已实现（2026-10-21 批次 5）**：`AgentConfigOpen` 浮层 + `AgentConfigRow`，
   写回只覆盖编辑器管理的键并留 `.bak`；取证 `25-agent-config.probe.txt`。
5. 审批档位开关（B4）→ **已实现（2026-10-21）**：主会话档位切换 + per-agent `approvalMode` 下拉 +
   `ConfirmPolicy`（glob/regex，deny→ask→allow→默认档位）；取证 `34-confirm-policy.probe.txt`，单测 9 项。
6. 会话历史搜索 / 分页 / 删除（A16）→ **已实现**（`26*.probe.txt` + `DeleteSession` 单测）；登录鉴权流（A19）**已实现**（`36-auth.probe.txt`：initialize `authMethods` → `authenticate`）。
7. workflow 脚本库管理 6 动词（C6）→ **已实现**（`30-workflow-library.probe.txt`）。
8. Validation 源选择 / tasks.json 语义对齐（G1）→ **已实现（2026-10-21）**：`TaskRunner` JSONC/依赖/环境/变量/process/shell + 超时/截断，面板可选 `script`/`task`；取证 `35-validation.probe.txt`。
9. mermaid / mathjax 渲染（A21）→ **已实现（内置 MermaidView / MathView）**，取证 `32-diagram-math.probe.txt`；openUrl（A9）→ 已实现（Markdown 链接可点，`20-markdown.links.txt`）。

（R2 共有集 C10 steer、C5 消息编辑重放不在本表范围：ChatACP 0.24.6 本身无此二功能，证据见 §A3 说明与 next.js 0 命中。）

## 实现批次建议（对应 plan S3 内）

- **S3-b2（本批，P0）**：busy 排队（composer 状态机 + 队列记录 + dequeue 发送 + `--mock` 回归取证）。验收：回合中投递 2 条排队、回合结束自动连发；tree.txt 为可读证据。
- **S3-b3（P1 交互面）**：粘贴解析 + images 直传（A14/A15）；随后会话历史搜索/分页/删除（A16）。
- **S3-b4（P1 配置面）**：agent-config 编辑面板（B2）+ 审批档位开关（B4）+ agents.json 外挂 mcpServers 来源接通（B3）。
- **S3-b5（收尾）**：workflow 库管理 6 动词（C6）、Validation 源选择（G1）、mermaid/mathjax 渲染（A21）与 openUrl（A9）；每项按 plan 验收判据（UIA → 可读证据 → PNG）。

## 结论统计（按上表 50 行逐行计）

| 结论 | 行数 | 占比 |
| --- | --- | --- |
| 已有（含「已有替代」） | 46 | 92% |
| 部分已有 | 2 | 4% |
| 缺口 | 0 | 0% |
| 不适用（VS Code 宿主专属 / R2 范围） | 2 | 4% |

- 2026-10-21 批次关闭的 7 行：A19、A21（原缺口）与 B3、B4、C1、C4、G1（原部分已有），逐行证据见 `docs/evidence/2026-10-21/shot-b04-a19-r2/`。
- 2026-10-21 收尾批次再关闭 3 行：A13（fuzzy 排序，`15-mention.probe.txt`）、A22（`.notify-select` 语义，`00r-worker-notify.probe.txt`）、E3（Keep→决策记忆，`14d-keep-memory.probe.txt`）。
- 剩余「部分已有」2 行 = A7（diff 宿主语义由内嵌 DiffOpen 替代）、A8（子代理详情用旁观页镜像）。
- 这 2 行的降级理由：A7 的「打开 diff 到 VS Code」在桌面壳内由内嵌 DiffOpen + hunk 操作覆盖；A8 的 `openSubagent` 由旁观页镜像承载。
- A19 的 logout 在 ACP 无对应方法，日志口径为「凭据由 agent 持有」，不再挂缺口。

## 范围说明（与 R2 划界）

- 本文只对照 ChatACP 0.24.6（R1 源）。cindy/zcode/dsh 共有集（plan R2）另见 `2026-10-20-common-features-cindy-zcode-dsh.md` 交集列；ChatACP 本身也有的交集项（如 busy 排队）已收进本文 P0/P1，实现时不重复立项。
- ChatACP 的「以 VS Code 为宿主」的能力（输出通道、扩展重载、URI 深链、tasks.json）按 §八「桌面壳另解」处理，不计缺口。
- 文件树 / 终端 / 自绘标题栏等 Coax 超集能力见 `2026-10-14-nx-to-coax-ui-map.md` 与 S1/S4 计划，不在本表展开。

## 未核实项台账

- A13 fuzzy 排序口径、A22 notify-select 语义、E3 Keep→决策记忆联动已在 2026-10-21 收尾批次实证（`15-mention.probe.txt`、`00r-worker-notify.probe.txt`、`14d-keep-memory.probe.txt`）。
- 仍未实证：G2 agent 代跑推飞书链路——需要真实飞书凭据与外部网，桌面壳不代跑该链路。
- 2026-10-21 批次已解除：B3 agents.json 外挂来源（33-*，隔离 home 内真实选中预设后核对 session/new 报文）、B4 pattern 级策略（34-*）、C1 primaryCreateLock（37-*）、C4 worker 会话历史（38-*）、G1（35-*）。
- A16 搜索/分页/删除已在 2026-10-21 批次 5 补齐并取证（`docs/evidence/2026-10-21/shot-b02-r13/26*.probe.txt` + `DeleteSession_RemovesSessionDirectory_AndDisappearsFromList` 单测）。
- 本文档未对 Coax 做编译或 UIA 实测（任务边界：只写文档）；所有 Coax 结论为源码 grep 证据。
