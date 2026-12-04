# Grok Build 桌面版方案（Avalonia 完整独立 · ChatACP 全功能对齐）

- 日期：2026-10-13
- 状态：§11 九项决策已闭合（2026-10-14 确认），范围定义见 §0.1
- 定位：S4（Avalonia 完整独立）在「初版仅支持 Grok agent」条件下的全功能实现
- 目标产物：Grok Build 的桌面版——不依赖 VS Code、不依赖 ChatACP 扩展包、不依赖 Node
- Grok CLI 基准：`grok 1.0.52 (0920c8169e27)`，`~/.grok/bin/grok.exe`
- 行为对照基准：`D:\SDK\ChatACP_Git` @ `f6e7111`（chatacp 0.24.6），逐功能对齐
- 姊妹文档：`2026-10-13-chatacp-desktop-avalonia-shell-plan.md`（壳 + 原版扩展包）、`2026-10-13-standalone-avalonia-full-rebuild-plan.md`（通用独立实现）

---

## 0. 目标与验收基准

| # | 需求 | 判定形态 | 验证方式 |
|---|---|---|---|
| 1 | Grok Build 的桌面版 | 图形前端完成 Grok CLI 的全部日常操作 | 功能矩阵逐项走查（§4 / §10） |
| 2 | **实现 ChatACP 中所有 Grok 可用的功能** | §4 矩阵中「Grok 适用」列全部落地；不适用的项在 §4.16 逐条列出理由 | 逐项走查 + 与 ChatACP 双跑对照 |
| 3 | 初版仅支持 Grok agent | 无 reasonix / dsh / zcode / myflicker / kimi / codex 等入口与特化代码 | 启动与配置面只出现 Grok |
| 4 | 不依赖 VS Code | 未安装 VS Code 的机器上全流程可用 | 进程树无 `Code.exe`；不读 VS Code 用户目录 |
| 5 | 不依赖 ChatACP 原版扩展包 | 产物内无 `dist/extension.js`、无 `media/next` | 产物清单与依赖审计 |
| 6 | 不依赖 Node | 全流程不启动 `node`（扩展机制按 §1.5 决策 A 不实现） | 移除 PATH 中的 node 后跑完整流程；断言进程树无 `node.exe` |
| 7 | 单包体 | 一个 solution 产出一个可执行程序 | 构建产物检查 |
| 8 | 与 ChatACP 共用配置 | `~/.chatacp` 下的共用配置两边都能读写且互不破坏（§11-8） | 配置互换验收（§10-7） |

### 0.1 范围定义（明确边界，避免歧义）

- **功能维度 = 全量**：ChatACP 的全部功能模块，只要对 Grok 可用，都纳入实现范围（含 workers、workflow、WCI、intelligence/自动化、VPN、MCP 四 server、宿主工具桥、inspector、usage/billing、主题包、auto-continue、导出、记忆日志）。
- **agent 维度 = 仅 Grok**：不做多 agent 选择器，不实现 dsh / reasonix / myflicker / kimi / codex 的特化。
- **结构性剔除**：只在其它 agent 或 VS Code 宿主语义下成立的功能（§4.16）。
- **已闭合的决策**：扩展机制（`~/.chatacp/extensions/*.mjs`）暂不实现、保留接缝（§1.5、§11-1），由此「不依赖 Node」无条件成立。

---

## 1. 依赖结论（本会话实测）

### 1.1 Grok CLI 本体是原生可执行文件

`C:\Users\Administrator\.grok\bin\grok.exe` 为 161.5 MB 的 PE（文件头 `MZ`），`grok --version` → `grok 1.0.52 (0920c8169e27)`；同目录 `agent.exe`、`grove.exe`、`grove-credential.exe`、`grove-fsmonitor.exe` 同为原生二进制。

`%APPDATA%\npm\grok.cmd` 是 npm 安装方式的垫片（内容为调用 `node "…\node_modules\@xai-official\grok\bin\grok"`），只在走 npm 安装路径时才需要 Node。解析顺序：`~/.grok/bin/grok.exe` → PATH 中的原生 `grok` → npm 垫片（需 Node，给出降级提示）。

### 1.2 MCP 走 HTTP，不需要 Node stdio 脚本

ChatACP 的四个内建 MCP server 以 `type: "http"` 注入会话（`src/acp-module/acp/mcpServers.ts`：`'http'` = 宿主 Streamable HTTP 端点，the only production path；`'stdio'` 的 `media/mcp/*.mjs` 瘦客户端仅保留为应急回退与单测）。桌面版自带 HTTP MCP 端点即可，`.mjs` 完全不需要。

### 1.3 宿主工具桥也是 HTTP

`~/.chatacp/host-bridge.json` 实测字段为 `version / url / token / pid / updatedAt` —— 宿主工具桥是带 token 的 loopback HTTP 服务，Agent 通过它调用宿主工具（白名单见 §2.4）。桌面版用 C# 实现该服务即可。

### 1.4 可选的 Python 依赖（OCR）

`bridge/viewImage.ts` 的 OCR 能力（1044 行中的一部分）通过**子进程调用 Python** 实现：自动探测 `python / python3 / py`，首次使用时 `pip install rapidocr_onnxruntime`，脚本落在 `~/.chatacp/ocr`（实测该目录存在）。桌面版三条路：① 换 .NET OCR 实现；② 沿用 Python 路径（保留同等探测与安装提示）；③ 关闭 OCR 子能力。此项与 Node 无关。**决策（§11-3）：沿用 Python**，保留同等探测、安装提示与脚本目录；Python 只服务 OCR，其余功能不依赖它；机器缺 Python 或 pip 不可用时降级为「图片直传、不做 OCR」并提示。

### 1.5 唯一的 JS 运行时耦合项：扩展机制

`src/acp-module/extensions/*`（6 文件 / 1000 行）从 `~/.chatacp/extensions/` 加载 `.mjs / .cjs / .js` 单文件或目录，入口为 `export default async (api) => {}`，可注册虚拟 agent、生命周期钩子（`beforeAgentStart` / `afterAgentStart` / 会话新建前后）、覆盖 `command / args / env`，并支持 `transport: 'pipe'`（dsh sidecar 用）。实测本机 `~/.chatacp/extensions` **为空**，`agents.json` 的 `extensions` 仅有 `dir` 与 `sources` 两个配置键。

三条处理路径供决策：

| 方案 | 说明 | 代价 |
|---|---|---|
| A 不实现扩展 | 其余功能不受影响；Grok 的启动参数由内置配置直接给出 | 失去扩展生态 |
| B 内嵌 .NET JS 引擎实现子集 | 用 Jint 一类引擎跑扩展 | 兼容性风险（ESM 语法、异步钩子语义）；工作量 +1–2k 行 |
| C 为扩展保留可选 Node | 只在需要扩展时启动 Node | 与「不依赖 Node」目标冲突，需用户接受 |

**决策（§11-1）：选 A 暂不实现扩展。** 落地口径：不解析 `~/.chatacp/extensions`，不启动任何 JS 运行时；Grok 的 `command` / `args` / `env` 由内置配置直接给出；预留扩展宿主接缝（接口 + 空实现），后续评估更适用的方案（宿主侧脚本、声明式清单等）再接入。

### 1.6 不适用的 Node 资产

`acp-extensions/`（dsh / zcode / myflicker 三个 `.mjs` 包）只在支持这些 agent 时使用，初版仅 Grok 时不需要。

---

## 2. Grok 集成面（实测事实，作为实现规格）

### 2.1 进程与启动参数

`grok agent --help` 实测：子命令 `stdio` / `headless` / `serve` / `leader`；开关含 `-m, --model`、`--reasoning-effort`（别名 `--effort`）、`--always-approve`、`--agent-profile <PATH>`、`--plugin-dir <DIR>`、`--leader` / `--no-leader`、`--reauth`、`--debug-file <FILE>`、`--leader-socket <PATH>`。

| 项 | 取值 | 依据 |
|---|---|---|
| spawn | `grok agent stdio` | ChatACP grok 预设 `args: ['agent','--always-approve','stdio']` |
| 模型 | 启动 `-m <model>` 或会话内 `session/set_model` | CLI 两种都提供 |
| 推理强度 | `--reasoning-effort <effort>` 或会话内配置项 | `agent --help` |
| 权限 | **决策（§11-4）默认自动批准**：spawn 带 `--always-approve`，对齐 ChatACP 预设的 `approvalMode: auto`，工具调用不逐次弹确认 | ChatACP `shared/agentConfig.ts` grok 预设注释 |
| 关键 env | `GROK_MAX_MCP_OUTPUT_BYTES`（ChatACP 设 10 MiB，Grok 默认 MCP 内联上限 20 KB，`view_image` 的 data URI 会被截断） | 同上 |
| 并发 | **决策（§11-6）独立后端**：固定 `--no-leader`，与用户 CLI 会话各自独立，避免争抢共享后端 | `agent --help` 的 `--leader` 说明 |

环境净化沿用现有 `Core/Acp/EnvSanitize`。

### 2.2 ACP 方法面

| 方法 / 通知 | 方向 | 桌面版行为 |
|---|---|---|
| `initialize` | 客户端 → agent | 客户端能力 `fs.readTextFile` 与 `fs.writeTextFile` **必须同时为 true**，Grok 才启用 `AcpSessionFs`，否则 Keep/Undo 拿不到数据 |
| `session/new` | 客户端 → agent | 传 `cwd` 与 HTTP 型 `mcpServers`（四个内建 server，按配置开关） |
| `session/prompt` / `session/cancel` | 客户端 → agent | 发送与取消；斜杠命令按普通文本透传 |
| `session/update` | agent → 客户端 | 流式文本、思考、工具行、计划、用量 |
| `_x.ai/session_notification` | agent → 客户端 | 子代理生命周期；**`model_changed` 只在这里发** |
| `x.ai/task_backgrounded` / `x.ai/task_completed` | agent → 客户端 | 后台任务事件，需归一化 |
| `x.ai/ask_user_question` | agent → 客户端 | 结构化提问表单 |
| `x.ai/billing` | 客户端 → agent | 线上名 `_x.ai/billing`，15s 超时；额度/周期/档位（与 CLI `/usage` 同源） |
| 其它 `x.ai/*`、`_x.ai/*` | 双向 | 未实现的一律软 ack |

**实测补充（2026-10-14，报文见 `docs/evidence/2026-10-14-grok-acp-spike/`）**：一轮对话会收到 12 种 `_x.ai/*` 通知——`_x.ai/session/setup`、`_x.ai/mcp/servers_updated`、`_x.ai/mcp_initialized`、`_x.ai/models/update`、`_x.ai/settings/update`、`_x.ai/announcements/update`、`_x.ai/sessions/changed`、`_x.ai/queue/changed`、`_x.ai/session_notification`、`_x.ai/session/prompt_complete`；`_x.ai/session_notification` 的 `update.sessionUpdate` 实测取值含 `turn_completed`、`response_completed`、`tool_call_delta_chunk`、`pending_interaction`、`interaction_resolved`、`session_summary_generated`、`model_changed`；`session/update` 的 `sessionUpdate` 实测含 `agent_message_chunk`、`agent_thought_chunk`、`tool_call`、`tool_call_update`、`available_commands_update`、`session_info_update`。全部按「已识别归一化 + 未识别软处理」接入。
| `fs/read_text_file` / `fs/write_text_file` | agent → 客户端 | 反向文件桥，写走写管线（stale-write 保护、EOL/BOM 保留） |
| `terminal/create` / `output` / `wait_for_exit` / `kill` / `release` | agent → 客户端 | Grok 侧都是命令式调用（非交互 shell） |
| `session/request_permission` | agent → 客户端 | 权限确认 |
| `session/set_model` / `session/set_config_option` / `session/load` | 客户端 → agent | 模型与配置项（`reasoning_effort`、`sandbox_profile`） |
| 工具分类 | agent → 客户端 | 读 `_meta["x.ai/tool"]`；处理 `FileContent` 与字节数组 |

### 2.3 磁盘会话与历史

- 路径：`~/.grok/sessions/<URL 编码 cwd>/<session-id>/`；编码是逐字符 %-编码（`\`→`%5C`、`:`→`%3A`、`/`→`%2F`）。实测同一目录下 `D%3A%2FSDK%2Fhive` 与 `D%3A%5CSDK%5CChatACP` 并存 → 必须扫描实际目录名匹配。
- `summary.json` 实测字段：`info.id`、`info.cwd`、`session_summary`、`generated_title`、`created_at`、`updated_at`、`last_active_at`、`num_messages`、`num_chat_messages`、`current_model_id`、`chat_format_version`、`git_root_dir`、`head_commit`、`head_branch`、`agent_name`、`sandbox_profile`、`reasoning_effort`、`last_turn_summary`。
- 会话目录实测文件：`chat_history.jsonl`、`events.jsonl`、`updates.jsonl`、`rewind_points.jsonl`、`hunk_records.jsonl`、`plan.json`、`plan_mode.json`、`prompt_context.json`、`system_prompt.txt`、`signals.json`、`resources_state.json`、`announcement_state.json`、`compaction*/`、`terminal/`、`segment_000.md`、`INDEX.md` 与若干 `<uuid>.json`，多个文件带 `.lock`。
- 结论：会话列表与历史可纯磁盘读（Windows 上 ACP `session/list` 的 cwd 过滤大小写敏感、可能返回 0 行，这正是 ChatACP 走磁盘的原因）；现有 C# `GrokSessionDisk` 可直接复用。写回类操作（重命名、删除、rewind）需尊重 `.lock` 与 `rewind_points.jsonl` 的既有约束。

### 2.4 宿主工具桥（Grok 可用的宿主工具白名单）

`src/acp-module/bridge/hostTool.ts` 实测白名单：

- 文件类：`read_file`、`list_dir`、`create_directory`、`file_search`、`grep_search`、`get_errors`、`write_file`
- 终端类：`run_terminal`、`terminal_create`、`terminal_wait_for_exit`、`terminal_output`、`kill_terminal`、`release_terminal`

工具由宿主 HTTP 桥（`host-bridge.json`）暴露；`get_errors` 在 ChatACP 里取自 `languages.getDiagnostics()`（VS Code 语言服务器）。**决策（§11-2）不挂 LSP**：该工具保留在工具清单中（保持 Agent 侧工具面与 ChatACP 一致），调用时返回空诊断集并在返回体与日志中标注「诊断不可用」，登记为已知缺口（§4.16、§9-3）。

### 2.5 与 CLI 共享的状态

`~/.grok/` 下除 `sessions/` 还有 `active_sessions.json`、`worktrees.db`、`installed-plugins/`、`skills/`、`memory-v2/`、`rules/`、`completions/`、`logs/`、`auth.json`、`config.toml`。桌面版只读 `auth.json`（不接管登录，`--reauth` 交回 CLI），`config.toml` 只读用于展示。

---

## 3. 架构

```
Coax.Desktop.exe（Avalonia，单进程）
  ├─ Presentation   Avalonia 原生
  │                 会话流与工具行 · 输入框 · 会话列表/历史 · 权限卡 · diff 与 Keep/Undo
  │                 Workers/Workflow 面板 · Spectator 旁观 · WCI 视图 · VPN 面板
  │                 设置（36 项 + agents.json） · Inspector · 日志 · 状态栏配额 · 命令面板
  ├─ Application    GrokSessionService · TranscriptRecorder · PermissionBroker · SendQueue
  │                 WorkerHost（worker 池 + duty + workflow 引擎 + 通知注入）
  │                 WciService（索引/查询/记忆） · AutomationHost（验证 oracle · cron · task runner）
  │                 VpnManager · UsageService · ThemeService · AutoContinue · MemoryLog · Exporter
  ├─ Host           AcpClient（JSON-RPC over stdio） · GrokProcessManager（Job Object）
  │                 FsBridge · TerminalBridge · WritePipeline（写守卫 + 快照）
  │                 HostToolBridge（HTTP，白名单见 §2.4）
  │                 McpHost（HTTP Streamable JSON-RPC：tools / context / wci / workers 四个端点）
  └─ 外部进程       grok.exe（原生，唯一必需） · 可选：Python（OCR） · 可选：mihomo（VPN） · 浏览器（CDP）
```

数据流：UI ← 进程内事件总线 ← TranscriptRecorder ← `session/update`；UI → AcpClient → `grok.exe`。
对外只暴露两个 loopback HTTP 服务：宿主工具桥与 MCP 端点（agent 侧需要）。

---

## 4. 功能矩阵：ChatACP 全量 × Grok 适用性 × 落地方式

### 4.1 会话核心（`acp-module/chat`，11 文件 / 6,076 行）

| 功能 | ChatACP 实现 | Grok 适用 | 桌面版落地 |
|---|---|---|---|
| 会话状态机与发送队列 | `sessionController.ts` (3149)、`sendQueue.ts` (49)、`sessionState.ts` (15) | ✅ | `GrokSessionService` + `SendQueue` |
| 工具行渲染与分类 | `toolUi.ts` (2097) | ✅ | 原生工具行控件（依赖 `_meta["x.ai/tool"]`） |
| 权限确认 | `permissionHandler.ts` (97) | ✅ | 默认不弹（§11-4 自动批准）；权限卡与三档策略保留为设置项，可切回确认模式 |
| 提问交互 | `askHandler.ts` (138) | ✅ | 结构化表单 |
| elicitation | `elicitationHandler.ts` (147) | ✅ | 表单/确认弹层 |
| 记录镜像 | `transcriptMirror.ts` (199) | ✅ | `TranscriptRecorder` |
| 会话历史存储 | `sessionHistoryStore.ts` (70) | ✅ | 读 `~/.grok/sessions` |
| 终端释放 | `terminalRelease.ts` (58) | ✅ | 终端生命周期回收 |
| 剪贴板路径 | `clipboardPaths.ts` (57) | ✅ | 粘贴路径/图片 |

### 4.2 文件与写管线（`bridge/fs.ts` 354、`edits/*` 357、`bridge/imageFs.ts` 153）

| 功能 | Grok 适用 | 桌面版落地 |
|---|---|---|
| fs 反向桥（读/写/stat） | ✅ | `FsBridge`（复用 Core） |
| 写守卫（stale-write 保护） | ✅ | 复用 `Core/Workers/WritePipeline` 的守卫与快照 |
| Keep/Undo 快照 | ✅ | 复用 `FsSnapshotStore` |
| EOL/BOM 保真 | ✅ | 字节级读写策略 |
| 图片文件读写 | ✅ | `imageFs` 对应实现 |

### 4.3 宿主工具桥（`bridge/hostTool.ts` 315、`directTools.ts` 411）

| 工具 | Grok 适用 | 桌面版落地 |
|---|---|---|
| `read_file` / `list_dir` / `create_directory` / `file_search` / `grep_search` / `write_file` | ✅ | 进程内实现（grep 用自研扫描器） |
| `get_errors` | ⚠️ 不挂 LSP | 返回空诊断集并标注不可用（§11-2、§4.16） |
| `run_terminal` / `terminal_create` / `terminal_wait_for_exit` / `terminal_output` / `kill_terminal` / `release_terminal` | ✅ | 复用 `Core/Acp/TerminalManager` |
| 桥协议（`host-bridge.json`：url/token/pid） | ✅ | C# loopback HTTP + token 校验 |

### 4.4 终端（`bridge/terminal.ts` 920）

命令池 + 输出环形缓冲 + 退出码上报；命令执行由客户端自身 `Process` 完成，终端仅作显示面。✅ Grok 适用；桌面版用 `Process` + 管道即可，不需要 ConPTY。

### 4.5 视觉与浏览器（`bridge/viewImage.ts` 1044、`bridge/browser.ts` 264）

| 功能 | Grok 适用 | 桌面版落地 |
|---|---|---|
| `view_image`（读图→data URI 给 agent） | ✅ | 原生图像解码/缩放 + base64 |
| OCR（Python + `rapidocr_onnxruntime`） | ✅ 可选 | 沿用 Python 路径（§11-3）：同等探测、安装提示与脚本目录 |
| `browser`（`cp.spawn` 起浏览器 + CDP over HTTP） | ✅ | 起 Edge/Chrome `--remote-debugging-port` + CDP 客户端 |

### 4.6 MCP 宿主（`acp-module/mcp` 4 文件 / 1,242 行 + `media/mcp/*.mjs`）

| Server | 工具 | Grok 适用 | 桌面版落地 |
|---|---|---|---|
| `chatacp-tools` | `view_image`、`browser` | ✅ | HTTP MCP 端点，逻辑见 §4.5 |
| `chatacp-context` | `host_context`（snapshot / memory_search / memory_checkpoint）、`ask_user` | ⚠️ 部分 | `ask_user` 全量；`host_context` 的「IDE 快照」改为应用内状态（工作区地图、记忆存储 `.vscode/.wci/memory/store.json`），Problems 段为空并在返回体标注（§11-2） |
| `chatacp-wci` | `wci_search`、`wci_extract`、`wci_related` | ✅ | 见 §4.8 |
| `chatacp-workers` | `workers`（单工具多 mode：`send` / `wait` / `run_workflow` …） | ✅ | 见 §4.7 |
| 传输 | `type: "http"`，路径 `/mcp/tools|wci|context|workers` | ✅ | 自实现 Streamable HTTP（含 transport 门控） |

### 4.7 workers + workflow + spectator（`acp-module/workers` 36 文件 / 14,409 行）

| 功能 | Grok 适用 | 桌面版落地 |
|---|---|---|
| worker 池（spawn / 状态 / 终止） | ✅（worker 也是 grok 进程） | 复用 `Core/Workers` 并审计对齐 |
| duty / 角色编排 | ✅ | 同上 |
| workflow（Rhai 脚本、DAG、预算、报告） | ✅ | 复用 `Core/Workflow`（纯 C# Rhai 解释器） |
| `workers` MCP 注入（primary / worker 角色门控） | ✅ | 复用 `Core/Workers/WorkerService.Tool` 对应实现 |
| 完成通知双通道（CLI + HTTP 长轮询） | ✅ | 两条都实现 |
| 通知注入回 primary | ✅ | 同上 |
| spectator（子代理只读旁观） | ✅ | `SpectatorStore` 对应实现 + 面板 |
| 脏文件策略 / maxWorkers / injectMcpToPrimary | ✅ | 读 `agents.json` 的 `workers` 块 |

### 4.8 WCI 工作区缓存索引（`acp-module/wci` 19 文件 / 4,397 行）

`query` (1285)、`types` (396)、`store` (340)、`service` (323)、`segments` (289)、`memory` (253)、`flush` (239)、`ignoreFilter` (221)、`seedIndex` (190)、`relations` (176)、`symbols` (158)、`cooccurrence` (144)、`summaryLlm` (124)、`keywords` (89)、`config` (68)、`stats` (50)、`pathUtil` (27)、`index` (16)、`hash` (9)。✅ Grok 适用。摘要 LLM 走**直接 HTTP 配置**（`baseUrl` + `apiKey` + `modelId`，见 `summaryLlm.ts`），不是 ACP agent，因此桌面版只需实现 HTTP 调用与配置项（`agents.json` 顶层 `wci.llm`）。

### 4.9 intelligence / 自动化（`acp-module/intelligence` 18 文件 / 2,888 行）

| 功能 | Grok 适用 | 桌面版落地 |
|---|---|---|
| 验证 oracle 循环 | ✅ | `oracleLoop` (473) 对应实现 |
| cron 定时调度 | ✅ | `cronScheduler` (458) + `cronConfig` (266) + `cronExpr` (116) |
| 任务解析与执行 | ✅ 需替代任务来源 | ChatACP 用 `vscode.tasks.fetchTasks()`；桌面版自建 task runner，解析 `.vscode/tasks.json` |
| 脚本解析 / 新任务提示 | ✅ | `scriptResolve` (102) + `newTaskPrompt` (35) |
| 飞书推送 | ✅ | `feishuPush` (154)，外部 webhook |
| 上下文构建 / 文件建议 | ✅ | `contextBuilder` (98)、`fileSuggest` (109)；「已打开编辑器」改为应用内打开的文件/会话 |
| 宿主快照 | ✅ | `hostContextSnapshot` (62) |
| git 快照 | ✅ | `gitSnapshot` (117)，调用 git CLI |
| 诊断汇聚 | ⚠️ 不挂 LSP | `diagnostics` (122) 依赖 `languages.getDiagnostics` → 保留调用点，返回空集并标注（§11-2） |
| 代码路径 / 偏好 | ✅ | `codePath` (143)、`prefs` (44) |

### 4.10 VPN / mihomo（`acp-module/vpn` 9 文件 / 2,219 行）

`vpnManager` (728)、`mihomoApi` (356)、`coreDownload` (287)、`subscription` (279)、`vpnPanel` (199)、`types` (152)、`config` (110)、`vpnStatusBar` (77)、`index` (31)。配置项实测：`enabled` / `subscriptionUrl` / `mixedPort` / `externalController` / `autoStart` / `refreshIntervalHours` / `mode`。Grok 预设默认 `useVpn: true`，✅ Grok 适用；核心下载与订阅更新都是 HTTP 操作，不需要 Node。

### 4.11 主题与外观

`~/.chatacp/theme-packs/` 实测 16 个主题包 + `CATALOG.json` + `index.json`；配置项 `uiTheme` / `imageWeight` / `chromeOpacity` / `chromeBlur` / `workersUiTheme`。✅ Grok 适用。**决策（§11-7）兼容现有主题包，重点在背景图片**：完整读取主题 JSON（令牌、背景图路径、图片权重、窗口透明度与模糊），`theme.css` 用 ExCSS 解析后按键直接读值映射到 Avalonia `ResourceDictionary`；不为 CSS 选择器语义、继承与优先级做完整支持，未识别的键忽略并记日志。16 个现有包作为回归样本，判定口径为「背景图片与主要配色生效」。

### 4.12 usage / billing（`acp-module/usage` 2 文件 / 415 行）

`billing.ts` (147) 解析 `_x.ai/billing` → 状态栏额度（tier / 已用百分比 / 预付余额 / 周期 / 重置时间 / 按需开关与上限）；`usageStats.ts` (268) 做用量聚合。✅ Grok 适用。

### 4.13 Inspector（`acp-module/inspector` 2 文件 / 431 行 + `shared/inspectorProtocol.ts`）

协议/会话检查器（`inspectorPanel` 231 + `inspectorSnapshot` 200），含 `inspector.devServerUrl` / `refreshMs` 配置。✅ Grok 适用（通用 ACP 能力）。

### 4.14 其它跨模块功能（`shared/*`）

| 功能 | 实现 | Grok 适用 | 说明 |
|---|---|---|---|
| 配置模型与 schema | `agentConfig.ts` (1048)、`agentConfigSchema.ts` (610) | ✅ | 36 个配置项 + `agents.json` 校验；**决策（§11-8）与 ChatACP 共用同一配置来源**：直接读写 `~/.chatacp` 下的 `agents.json` / `auto-continue.json` / `theme.json` / `workers.*` / `vpn.*` / `wci.llm`，不另建平行配置；仅桌面版独有的 UI 状态另存 |
| auto-continue | `autoContinue.ts` (280) + `~/.chatacp/auto-continue.json`（`enabled` / `patterns` / `maxConsecutive` / `prompt`） | ✅ | 回合结束自动续跑 |
| 记忆/崩溃日志 | `memoryLog.ts` (332)、`log.ts` (145) | ✅ | 落 `~/.chatacp/logs` |
| 系统代理 | `systemProxy.ts` (178) | ✅ | 与 VPN 协同 |
| 会话导出 | `sessionExportMarkdown.ts` (73) | ✅ | 导出 Markdown |
| 权限策略 | `permissions.ts` (44) | ✅ | 审批档位 |
| 扩展机制 | `extensions/*` (1000) | ❌ 暂不实现 | 决策见 §1.5 与 §11-1；预留扩展宿主接缝 |

### 4.15 界面能力（`acp-module/ui` 20 文件 / 4,698 行 + `webview-ui` 21,044 行）

命令 18 个、activitybar 视图 1 个、独立面板 4 个（Inspector / Agent 配置 / VPN / Workers）、36 个配置项、`view/title` 菜单 13 项。✅ Grok 适用（Agent 配置面板收敛为 Grok 单条目的编辑）。UI 在桌面版全部重写为原生。

### 4.16 结构性不适用（逐条理由）

| 项 | 理由 |
|---|---|
| dsh 全套（`dshSessionDisk`、dsh 配置、sidecar 宿主、`transport: 'pipe'`、overlay 插件监听、`~/.chatacp/dsh*`） | dsh 专属 agent 集成 |
| reasonix / myflicker / kimi / codex / Agy 预设与特化；`bridge-providers.json`（实测仅 `myflickerbridge` / `zcodebridge`） | 其它 agent 的桥接 |
| `vscode.lm.*`（`directTools` 的 Copilot LM 回退路径） | 实测全仓仅注释提及，且属 VS Code 语言模型 API |
| VS Code 编辑器模型语义（`workspace.textDocuments`、`applyEdit`、`activeTextEditor` 的 buffer 同步） | 桌面版无编辑器文档模型；ChatACP 自身在文件未打开时就走字节直写分支，桌面版恒走该分支 |
| Problems / `languages.getDiagnostics` 的原始来源 | 需要语言服务器；**决策（§11-2）不挂 LSP**，`get_errors` 与 `host_context` 的 Problems 段返回空并标注 |
| VS Code 原生任务提供者（`tasks.fetchTasks` 的真实实现） | 桌面版自建 task runner 等价替代 |
| `vscode.open` / `revealFileInOS` 等宿主命令 | 由 OS 集成等价替代 |
| `acp-extensions/`（dsh / zcode / myflicker `.mjs` 包） | 初版仅 Grok |

---

## 5. 关键技术选型

| 领域 | 选择 | 说明 |
|---|---|---|
| Markdown | Markdig + 自绘 Avalonia 控件 | 流式增量渲染；社区控件作为备选，需 spike |
| 代码高亮 | AvaloniaEdit + `AvaloniaEdit.TextMate` | 覆盖 ChatACP 已注册语言子集 |
| diff | 复用 `Core/TextDiff` 自绘 | 与 Keep/Undo 变更条联动 |
| 终端 | `Process` + stdout/stderr 管道 + 环形缓冲 + 只读输出视图 | Grok 的 terminal 调用都是命令式；ConPTY 交互终端列为后续可选 |
| 宿主工具桥 | C# loopback HTTP + token（对齐 `host-bridge.json` 的 `url` / `token` / `pid`） | `grep_search` / `file_search` 自研扫描器；`get_errors` 见下行 |
| 诊断来源 | 不实现 LSP（§11-2） | `get_errors` 与 `host_context` 的 Problems 段返回空并标注；登记为已知缺口 |
| MCP 端点 | 自实现 Streamable HTTP JSON-RPC（`/mcp/tools|context|wci|workers`） | 新协议与门控按 `streamableHttp.ts` / `transportGate.ts` 对齐 |
| OCR | 沿用 Python + `rapidocr_onnxruntime`（§11-3） | 保留 Python 为可选运行时依赖，仅 OCR 使用；缺失时降级 |
| 浏览器工具 | 启动 Edge/Chrome `--remote-debugging-port` + CDP over WebSocket | 与 `bridge/browser.ts` 能力对齐 |
| 任务执行 | 自建 task runner（解析 `.vscode/tasks.json`） | 替代 `vscode.tasks` |
| WCI 存储 | 与 ChatACP 对齐的索引格式与查询语义 | 需按 `store.ts` / `segments.ts` / `query.ts` 对齐 |
| WCI 摘要 LLM | 直接 HTTP（`baseUrl` + `apiKey` + `modelId`） | 不引入 agent 依赖 |
| VPN | 进程管理 mihomo + 订阅/核心下载（HTTP） | 与 `mihomoApi` / `coreDownload` 对齐 |
| 主题 | `theme.json` → Avalonia `ResourceDictionary`；`theme.css` 用 ExCSS 解析后按键直接读值 | 16 个现有包作为兼容样本；背景图片与主配色为准（§11-7） |
| 会话持久化 | 只读 `~/.grok/sessions`（不改格式）；配置与 ChatACP 共用（§11-8），仅桌面版独有的 UI 状态放 `%APPDATA%` | 与 CLI、与 ChatACP 双向都不互扰且可互换 |
| 凭据 | 只读 `~/.grok/auth.json`，登录交回 CLI | 不实现 OAuth |
| MVVM | CommunityToolkit.Mvvm + 进程内事件总线 | |
| 扩展宿主 | 预留接缝：接口 + 空实现（§11-1）；不引入 JS 运行时 | 后续评估更适用的方案后再接入 |
| agent profile | 保留抽象接缝（§11-9）：会话层与进程层按 profile 参数化，界面只暴露 Grok | 后续扩展其它 agent 的成本更低 |
| 打包 | 自包含优先；Native AOT 作为后续优化 | AOT 与 XAML/反射需实测 |

---

## 6. 复用与新建（代码矩阵与估算）

| 模块 | TS 行数 | 现有 C# 资产 | 动作 | 估算新增 |
|---|---|---|---|---|
| acp（grok 收敛） | 5,502 | `Core/Acp` 9 文件 | 复用 + 删减多 agent 分支 | 1–1.5k |
| 会话核心（chat） | 6,076 | 无 | 新建状态机/处理器/记录层 | 6–8k |
| 工具行渲染 | （含 chat/UI） | 无 | 原生控件（计入 UI） | — |
| fs 反向桥 + 写管线 + 图片文件 | 864 | `WritePipeline` / `FsSnapshotStore` / `TextDiff` | 复用 + 补齐 | 1–1.5k |
| 宿主工具桥 + directTools | 726 | `TerminalManager` | 新建桥 + 7 文件工具 + 6 终端工具 | 2–2.5k |
| 终端 | 920 | `Core/Acp/TerminalManager` | 复用 + 输出视图 | 0.5k |
| view_image（含 OCR） | 1,044 | 无 | 新建（含 OCR 选型） | 2–3k |
| browser（CDP） | 264 | 无 | 新建 | 1.5–2k |
| MCP 宿主（4 server 框架 + 工具实现） | 1,242（+ `.mjs`） | 无 | 新建 HTTP 端点 + 工具逻辑 | 2.5–3.5k |
| workers + workflow + spectator | 14,409 | `Core/Workers` 36 文件 + `Core/Workflow` | 复用 + 审计对齐 + spectator | 2–3k |
| WCI | 4,397 | 无 | 新建 19 文件对应实现 | 4–5k |
| intelligence / 自动化 | 2,888 | 无 | 新建（含 task runner） | 2.5–3.5k |
| VPN / mihomo | 2,219 | 无 | 新建 | 2–2.5k |
| usage / billing | 415 | 无 | 新建 | 0.5k |
| inspector | 431 | 无 | 新建 | 0.5k |
| 扩展机制 | 1,000 | 无 | 暂不实现，预留接缝（§11-1） | 0 |
| 主题与外观 | （media） | 无 | 主题令牌映射 + 导入 | 1–1.5k |
| auto-continue / memoryLog / 导出 / 配置模型 | 约 2,000 | 部分（`Config/AgentsConfig`） | 新建/复用 | 1.5–2k |
| 原生 UI（全功能） | 21,044（React） | `server/web` 不可直接复用 | 会话流、工具行、权限、会话列表、diff、终端、Workers/Workflow、WCI、VPN、Inspector、设置、日志、状态栏、命令面板 | 16–20k |

**决策（§11-5）：复用现有 C# 资产。** 复用的部分：`Core/Acp`（ACP 客户端、进程树、`EnvSanitize`、Job Object、`TerminalManager`）、`Core/Workers`（36 文件，含写管线、快照、通知收件箱）、`Core/Workflow`（纯 C# Rhai 引擎）、`TextDiff`、`Config/AgentsConfig`、`GrokSessionDisk`。不复用 `ChatACP.WorkerServer`（ASP.NET 宿主）与 `server/web`（Vue）。取舍口径是最终形态与功能对齐 ChatACP：现有 Core 服务的是 worker-server 场景，复用时逐模块与 ChatACP 语义对照审计，不一致处以 ChatACP 为规格修正。

新增总量估算：**约 38–48k 行**，单人约 **7–10 个月**（含 Spike 与全功能验收；估算值，非承诺）。

对照说明：前一版把范围限定为「Grok 核心对话」时估 18–24k 行；本次把范围扩到「ChatACP 全部 Grok 可用功能」后上升至 38–48k，增量主要来自 workers 对齐、WCI、intelligence/自动化、VPN、MCP 工具实现与相应 UI。

---

## 7. 阶段与判据

| 阶段 | 内容 | 完成判据 |
|---|---|---|
| 0 | Spike 核对：最小 C# 程序起 `grok agent --always-approve --no-leader stdio`（§11-4、§11-6），跑通 initialize / session/new / prompt / update / cancel；抓 `_x.ai/billing` 与 `_x.ai/session_notification`；验证 Grok 接受 HTTP 型 MCP 与宿主工具桥调用；验证主题包与 `agents.json` 的共用读取（§11-7、§11-8） | 一轮真实对话 + 一次 MCP 工具调用成功；报文与磁盘产物存档为对照基线 |
| 1 | 宿主内核：AcpClient 会话层、进程树、记录层、fs 反向桥、写管线与 Keep/Undo | 无 UI 下写入成功、stale-write 被拒、EOL/BOM 保留、terminal 往返与退出码正确 |
| 2 | 宿主工具桥 + 终端：7 个文件工具 + 6 个终端工具 + `host-bridge.json` 契约 | Agent 经桥完成读/列/搜/写/建目录/跑命令；越权工具被拒 |
| 3 | 原生 UI 核心：会话流、工具行、权限、会话列表/历史、diff 与变更条、日志 | 同一 prompt 与 ChatACP 双跑，呈现与记录一致 |
| 4 | 视觉与浏览器：`view_image`（含 OCR 选型）、`browser`（CDP） | 图片问答与浏览器工具均可用；MCP 内联上限不被截断 |
| 5 | workers + workflow + spectator + 通知双通道 | 能 spawn grok worker、跑一个 Rhai workflow、旁观子代理、通知注入回 primary |
| 6 | MCP 四端点 + `ask_user` + `host_context`（应用内快照）+ WCI 全模块 | `wci_search` / `wci_extract` / `wci_related` 可用；索引与查询结果与 ChatACP 对齐 |
| 7 | intelligence / 自动化：验证 oracle、cron、task runner、git/host 快照、文件建议、飞书推送 + auto-continue + 导出 + 记忆日志 | 各子项功能矩阵条目通过；cron 到期触发一次验证回合 |
| 8 | VPN / mihomo + 主题包 + usage/billing + inspector + 设置面（36 项） | 主题包可导入生效；额度状态栏正确；VPN 可启停与订阅更新 |
| 9 | 打包与验收：单实例、托盘、通知、自包含发布、无 Node 与无 VS Code 验收 | §10 全部通过 |

---

## 8. 与其它方案的对比

| 维度 | S1 VS Code + ChatACP | S4 通用独立实现 | **本方案（S4-Grok 全功能）** | Electron 壳 + 原版扩展 |
|---|---|---|---|---|
| 支持的 agent | 全部 | 全部 | 仅 Grok | 全部 |
| 功能覆盖 | 基准 | 全量 | ChatACP 全量中 Grok 可用子集 | 100% |
| 依赖 Node | 是 | 是 | 否 | 内置 Node |
| 依赖 VS Code | 是 | 否 | 否 | 否 |
| 依赖 ChatACP 扩展包 | 是 | 否 | 否 | 是 |
| 需实现 ACP 面 | 0 | 全量 | Grok 面 + `_x.ai/*` | 0 |
| 需实现编排层 | 0 | 全量 | 全量（workers / workflow / WCI / VPN / automation） | 0 |
| 新增代码量 | 0 | 40–48k | 38–48k | 迷你 workbench（≈40 个 API 面） |
| 上游耦合 | 强 | 弱 | 弱（只跟 Grok CLI 契约 + ChatACP 语义） | 强 |
| 一致性保证 | 基准 | 对照台账 | 对照台账 | 逐行一致（除宿主替代点） |

---

## 9. 风险清单

| # | 风险 | 说明 | 缓解 |
|---|---|---|---|
| 1 | Grok CLI 版本漂移 | 1.0.x 迭代快；`_x.ai/*`、`summary.json` 字段、`--always-approve` 语义都可能变 | 启动探测 `grok --version`；字段缺失降级；定期重跑对照 |
| 2 | 扩展生态缺失 | 决策 A（§11-1）后 `~/.chatacp/extensions` 下的扩展不可用；实测该目录为空，当前影响为零 | 预留扩展宿主接缝；后续评估更适用的方案（宿主侧脚本、声明式清单） |
| 3 | 诊断来源缺失 | 决策（§11-2）不挂 LSP → `get_errors` 与 `host_context` 的 Problems 段恒为空，这是相对 ChatACP 的确定功能缺口 | 登记进差异台账（§10-8）；返回体明确标注；后续如需再单独立项 |
| 4 | 任务执行语义 | `.vscode/tasks.json` 的自建 runner 与 VS Code 行为可能细节不同 | 以 ChatACP 的 `taskResolve` / `taskRunner` 为规格逐条对齐 |
| 5 | WCI 索引算法对齐 | 索引/查询语义复杂（19 文件、4.4k 行），差异会体现在检索质量上 | 用同一仓库双跑对比 `wci_search` 结果 |
| 6 | OCR 与 Python | 决策（§11-3）沿用 Python → 首次使用需 `pip install rapidocr_onnxruntime` | 保留同等探测与安装提示；Python 或 pip 不可用时降级为图片直传并提示 |
| 7 | 与 CLI 并发 | 决策（§11-6）独立后端 | 固定 `--no-leader`；阶段 0 验证两进程共存下的会话隔离 |
| 8 | mihomo 分发 | 需下载内核并按平台管理 | 复用 ChatACP 的下载与校验策略 |
| 9 | 长会话性能 | 实测单会话 `events.jsonl` 14 MB、`num_messages` 过千 | 阶段 3 专做分页与增量渲染；设内存上限验收 |
| 10 | 主题 CSS 映射 | `theme.css` 无法直接用 | 用 ExCSS 解析子集 + 令牌映射，以 16 个现有包做回归样本 |
| 11 | Native AOT | XAML/反射与第三方控件兼容 | 先自包含发布，AOT 后续 |
| 12 | 自动批准的执行风险 | 决策（§11-4）后写盘、终端与 MCP 工具调用不经确认即执行 | 保留写管线的 stale-write 守卫与 Keep/Undo；变更条与日志留审计轨迹；设置中可切回确认模式 |
| 13 | 配置共用带来的耦合 | 决策（§11-8）后两边读写同一批 `~/.chatacp/*.json`，可能互相覆盖未知字段 | 按 schema 校验；只改自己拥有的键；保留未知字段不丢；写入前备份 |

---

## 10. 验收

1. **功能矩阵走查**：§4 中所有「Grok 适用」条目逐项记录操作步骤、观察结果、证据文件。
2. **与 VS Code + ChatACP 双跑对照**：同一工作区、同一 prompt，对比会话流渲染、工具行分类、写盘产物（内容与 EOL/BOM）、`summary.json` 关键字段、`wci_search` 结果、workers 与 workflow 的产物。
3. **宿主工具桥对照**：同一工具调用在白名单与越权两种情况下行为一致。
4. **无 Node 验收**：移除 PATH 中的 node 后跑完整流程；断言进程树无 `node.exe`（扩展机制按 §11-1 不实现，此项无条件成立）。
5. **无 VS Code 验收**：未安装 VS Code 的环境重复 1–3。
6. **长会话验收**：打开实测规模的历史会话，断言首屏时间、滚动流畅度与内存上限。
7. **配置互换验收**：在 ChatACP 与桌面版之间交替修改同一份 `~/.chatacp/*.json`，断言双方都能正确读取且未知字段不丢失（§11-8）。
8. **差异台账**：每处不一致登记为「实现差异 / 有意替代 / 缺陷」三类；已知缺口（诊断 §11-2、扩展 §11-1）明确归类为「有意替代」。

---

## 11. 决策记录（2026-10-14 确认）

九项全部闭合，无遗留待确认项。实现过程中出现新的必须决策项时，按同样格式追加到本表。

| # | 决策项 | 结论 | 落地口径 |
|---|---|---|---|
| 1 | 扩展机制 | 暂不实现（方案 A），后续探索更适用的扩展方案 | 不解析 `~/.chatacp/extensions`，不启动 JS 运行时；预留扩展宿主接缝；见 §1.5、§5、§6 |
| 2 | 诊断（`get_errors`、Problems） | 不支持 LSP | 工具保留在清单中并返回空集且标注；`host_context` 与 `diagnostics` 的 Problems 段为空；见 §2.4、§4.3、§4.16、§9-3 |
| 3 | OCR 路径 | 沿用 Python（`rapidocr_onnxruntime`） | 保留同等探测、安装提示与脚本目录；缺 Python 或 pip 不可用时降级；见 §1.4、§4.5 |
| 4 | 权限默认 | 自动批准 | spawn 带 `--always-approve`；对齐 ChatACP 的 `approvalMode: auto`；设置中可切回确认模式；见 §2.1、§4.1 |
| 5 | 复用现有 C# 资产 | 复用 | 复用范围与取舍见 §6 的决策段；审计对齐以 ChatACP 为规格 |
| 6 | 与 CLI 并发 | 独立后端 | 固定 `--no-leader`；见 §2.1、§7 阶段 0 |
| 7 | 主题包兼容 | 兼容现有主题包，重点在背景图片；CSS 其它键直接读值，不做完整支持 | `theme.json` 全读；`theme.css` 按键读值映射；16 个现有包做回归；见 §4.11、§5 |
| 8 | 配置共用 | 所有能与 ChatACP 共用的配置全部共用 | 直接读写 `~/.chatacp` 下的配置文件，不另建平行配置；仅桌面版独有的 UI 状态另存；见 §4.14、§5 |
| 9 | agent profile 接缝 | 保留 | 会话层与进程层按 profile 参数化，界面只暴露 Grok；见 §5 |

---

## 附录 A：本会话实测证据

| 事实 | 来源 |
|---|---|
| Grok CLI 原生、版本 1.0.52 | `~/.grok/bin/grok.exe` 文件头 `MZ`、161.5 MB；`grok --version` |
| `agent` 子命令与开关 | `grok agent --help` |
| npm 垫片才需要 Node | `%APPDATA%\npm\grok.cmd` 内容 |
| Grok 预设启动参数与 env | ChatACP `src/shared/agentConfig.ts` 的 `grok` 预设 |
| MCP 生产路径为 HTTP | ChatACP `src/acp-module/acp/mcpServers.ts`（`builtinTransport` 注释、`MCP_HTTP_PATHS`） |
| 四个 MCP server 的工具清单 | `media/mcp/*.mjs`：tools→`view_image`/`browser`；context→`host_context`/`ask_user`；wci→`wci_search`/`wci_extract`/`wci_related`；workers→`workers` |
| 宿主工具白名单 | `src/acp-module/bridge/hostTool.ts` 的 `DIRECT_TOOLS` / `TERMINAL_TOOLS` |
| 宿主桥契约 | `~/.chatacp/host-bridge.json`：`version` / `url` / `token` / `pid` / `updatedAt` |
| 配置结构 | `~/.chatacp/agents.json`：`defaultAgent=grok`、`agents{grok,kimi,reasonix,Agy,codex,echo}`、`wci.llm`、`vpn.*`、`workers.*`、`theme.*`、`extensions{dir,sources}` |
| auto-continue 配置 | `~/.chatacp/auto-continue.json`：`enabled` / `patterns` / `maxConsecutive` / `prompt` |
| 桥接 provider 与 Grok 无关 | `~/.chatacp/bridge-providers.json`：`myflickerbridge` / `zcodebridge` |
| 主题包数量 | `~/.chatacp/theme-packs/`：16 个包 + `CATALOG.json` + `index.json` |
| 扩展目录当前为空 | `~/.chatacp/extensions/` 实测无条目 |
| OCR 依赖 Python | `src/acp-module/bridge/viewImage.ts`：探测 `python/python3/py`、`pip install rapidocr_onnxruntime`、脚本落 `~/.chatacp/ocr` |
| 浏览器工具用 CDP | `src/acp-module/bridge/browser.ts`：`cp.spawn` + `http`/`https` + `cdp` |
| WCI 摘要 LLM 走 HTTP | `src/acp-module/wci/summaryLlm.ts`：`baseUrl` / `apiKey` / `modelId` |
| `_x.ai/billing` 语义 | `src/acp-module/usage/billing.ts` |
| `model_changed` 走 `_x.ai/session_notification` | `src/acp-module/acp/agent.ts` |
| 会话磁盘结构与字段 | 直接读取 `~/.grok/sessions/D%3A%5CSDK%5CChatACP/<id>/` |
| cwd 目录名两种编码并存 | 同一 `sessions/` 下 `D%3A%2FSDK%2Fhive` 与 `D%3A%5CSDK%5CChatACP` |

## 附录 B：实现对照要点（避免踩坑）

1. `initialize` 必须同时声明 `fs.readTextFile` 与 `fs.writeTextFile`，否则 Grok 走 LocalFs，Keep/Undo 永远为空。
2. `model_changed` 只从 `_x.ai/session_notification` 到达。
3. 会话 cwd 目录名按实际磁盘目录匹配，不要按单一编码规则反推。
4. 未实现的 `x.ai/*`、`_x.ai/*` 方法一律软 ack。
5. 权限策略与启动参数必须一致：默认带 `--always-approve`（§11-4），UI 默认不弹确认；切回确认模式时必须同步去掉该 flag。
6. `view_image` 返回 data URI，注意 MCP 内联上限与 base64 体积。
7. 宿主工具桥需带 token 校验，并拒绝白名单外的工具名（对齐 `UNKNOWN_HOST_TOOL` 行为）。
8. 配置与 ChatACP 共用（§11-8）：写 `~/.chatacp/*.json` 时保留未知字段，避免覆盖对方写入的键。
9. `get_errors` 保留在工具清单中并返回空集（§11-2），不要从清单移除，否则 Agent 侧工具面与 ChatACP 不一致。
