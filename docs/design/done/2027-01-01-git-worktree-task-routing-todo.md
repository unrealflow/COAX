# 单仓库多 worktree：主从工作区、Master/Worker 会话路由与完成通知 TODO（2027-01-01）

> 状态：**已完成（P0 已实现并通过真实宿主探针，2027-01-01 归档）**。P1/P2 留 `BACKLOG.md` §2.31 跟踪；实施记录与验收证据见 §9。
> 来源：
> 1. 用户 2027-01-01 首轮原话——「想让COAX更明确且智能的管理单git仓库多worktree的情况，让用户在对底层实际worktree无感的情况下，一次性或连续派发多个任务时，可以自动路由给不同的worktree并新建session，每有一个任务完成可以及时通知到用户，分析成熟的开源项目中是怎么做的？该如何对COAX进行改造，写一个TODO文档」
> 2. 用户同日补充原话——「预想中右键一个普通工作区菜单中可以将其转为特殊工作区（你想个名字），对于特殊工作区下，首个session绑定到现有工作区目录，作为Master Session，第二个session自动绑定到.wci/worktrees/dev0，第三个绑定到dev1，依次类推，目录不存在则直接创建（只创建目录）。在session中首次发送会话时注入，"你作为Master管理.wci/worktrees下共x个工作区"或"你是Worker在项目xxx的dev(x)工作区工作"，Master在工作区数量变化后的首个用户消息输入时会再次注入。提供MCP工具让Master Session可以创建worker session、给Worker Session发送消息并让Worker处于监听状态以及一些其他的例如取消执行、删除等必备的工具，Worker完成后通知Master。可以参考当前Workbench或ChatACP中的Worker调用但不再设developer、reviewer等角色，先完善文档，不开工。」
> 关联：`done/2026-12-31-workspace-store-split.md`（工作区级 `.wci` 存储）、`done/2026-12-17-feishu-notification-channels-schedule.md`（飞书通知通道与回合触发作业）、`done/2026-12-28-superagent-independent-process.md`（`create_session` 派发）、`todo/2026-12-30-superagent-codealta-migration-todo.md`（CodeAlta 内核已在仓库 `desktop/third_party/codealta`）。

## 0. 合同（5 行）

- **目标**：把普通工作区通过右键菜单转为特殊工作区（本文定名 **主从工作区 / Master-Worker Workspace**）。主从工作区里首个会话绑定现有工作区目录成为 **Master Session**，后续会话依次绑定 `.wci/worktrees/dev0`、`dev1`……成为 **Worker Session**（目录不存在则只创建目录）。会话首次发送用户消息时由宿主注入 Master / Worker 身份提示；Master 在工作区数量变化后的首个用户消息时重新注入。通过 MCP 工具让 Master 创建 Worker 会话、给 Worker 发消息并让 Worker 保持监听、取消执行、删除等；Worker 每轮结束通知 Master。用户视角只看到工作区、Master/Worker 会话与完成通知。
- **非目标**：不设 `designer / developer / reviewer` 等职责角色与 Next 链、不做 workflow 编排、不做职责写门闩；不改现有 WorkspaceLauncher 工作区注册表语义；不自动合并/推送/删除有改动的目录；不把 Workbench 现有 `WorkerPool` 删掉或强改（可复用其契约形态）；不引入单元测试（遵守 `AGENT.md` §5 验证纪律）。
- **验收证据**：`build.ps1 -Dev -Fast` 0 warning / 0 error；`run.ps1 -Shot` mock 真实宿主探针（新增 `masterworker.*` 场景）留存截图 + `*.tree.txt` 布局树；probe 内核对 agent 收到的注入文本、槽位映射 JSON、`.wci/worktrees/devN` 目录、MCP 工具调用返回、Master 收到的完成通知原文；未验证项列入文档。
- **允许放宽项**：P0 阶段 Master/Worker 会话以会话行徽标 + 状态文案呈现，不新建独立面板；会话流显示 agent 真实收到的消息（含注入的身份文本，不隐藏）；「只创建目录」按字面实现（见 §4.2 决策点 D-1，已确认）。
- **时间盒**：P0 拆 4 个可独立提交的批次（每批 ≤ 1 个工作日改动量）；P1 逐项评估后排期；P2 只登记不排期。

## 1. 结论摘要

1. **主从工作区（Master-Worker Workspace）**：工作区行右键菜单新增「Convert to Master-Worker workspace」（退出时「Leave Master-Worker mode」）；开关状态落 `<workspace>/.wci/master-worker.json`（`WorkspaceStore` 读写）。工作区行显示主从徽标，会话行显示 `Master` / `dev0` 等槽位徽标；底层目录路径不出现在主界面。
2. **槽位与目录绑定**：槽位 0 = 现有工作区根目录 = Master；槽位 1..N = `<workspace>/.wci/worktrees/dev0`、`dev1`…… = Worker。新会话按「Master 空闲槽 → 最小空闲 devN」依次分配并持久化绑定；目录不存在时只创建目录（`Directory.CreateDirectory`，不自动 `git worktree add`、不建分支、不检出文件）；恢复已有会话按原绑定重新进入其目录；删除会话释放槽位（目录保留）。
3. **身份注入**：会话首次发送用户消息时由宿主在发送链路前置注入上下文——Master 注入 `你作为Master管理.wci/worktrees下共{x}个工作区` 并另起两行依次追加协作规则 `优先调用worker在worktree完成任务，Master验收后合并到主工作区。` 与派活约束 `不要过多替Worker设计实现，只交代目标、约束与验收；优先复用空闲Worker并行派活，尽量少新建会话与worktree。`，Worker 注入 `你是Worker在项目{项目名}的dev{x}工作区工作`；Master 记录上次注入时的 `.wci/worktrees` 下 `dev*` 目录数量，数量变化后的首个用户消息再次注入（取最新计数，宿主通知不触发重注入）。
4. **Master MCP 工具面**：新增 MCP 端点 `/mcp/master`（服务名 `chatacp-master`），只下发给主从工作区的 Master 会话。提供 `worker_list`、`worker_create`、`worker_send`、`worker_wait`、`worker_cancel`、`worker_delete` 六个工具；参考 `chatacp-workers` 的 `list / send / wait / stop / sessions` 形态与 `WorkerPool.CreateAsync/SendAsync/WaitAsync/StopAsync`，**不引入 designer/developer/reviewer 职责**，只有 Master / Worker 两种身份。
5. **Worker 生命周期与完成通知**：Worker 创建后空闲并保持存活，收到消息后 `Running`，回合结束回到 `Listening`（监听状态，可继续接收 `worker_send`）；每轮结束（完成 / 失败 / 取消）产生 `WorkerCompletionNotice` 写入持久收件箱并宿主注入 Master 会话（Master 空闲则起一轮处理，忙碌则入其输入队列），同时沿用原 TODO 的「任务完成通知用户」链路（应用内 + 飞书，P0-5/P1）。
6. **与既有能力关系**：这是「单仓库多 worktree 自动路由」的落地形态。首轮文档里的通用 `TaskDispatcher`、TODO 自动驾驶并行、Super `create_session` 批量派发作为 P1 扩展接入同一套槽位/注入/通知机制；既有 Workbench `WorkerPool` 与 `NotifyInbox` 只作为契约与实现参考保留，不改成职责体系。

## 2. 成熟开源项目与现有参考实现调研

### 2.1 调研口径与来源级别

| 来源 | 获取方式 | 级别 |
|---|---|---|
| Claude Code 官方文档《Run parallel sessions with worktrees》 | `https://code.claude.com/docs/en/worktrees`（2027-01-01 抓取原文） | 一手官方文档 |
| CodeAlta 源码与 README | 仓库内 `desktop/third_party/codealta/`（随 Super Agent 迁移引入） | 一手源码 |
| Grok CLI 文档 | 本机 `C:\Users\13021\.grok\docs\user-guide\17-sessions.md` §Worktree Sessions、`05-configuration.md` | 一手官方文档 |
| Vibe Kanban README | `https://raw.githubusercontent.com/BloopAI/vibe-kanban/main/README.md`（2027-01-01 抓取；项目已公告 sunsetting） | 一手 README |
| Uzi README | `https://raw.githubusercontent.com/devflowinc/uzi/main/README.md`（2027-01-01 抓取） | 一手 README |
| Worktrunk README | `https://raw.githubusercontent.com/max-sixty/worktrunk/main/README.md`（2027-01-01 抓取） | 一手 README |
| COAX / ChatACP 现有 Worker 实现 | 仓库内 `desktop/Coax.Desktop/Services/WorkerPool.cs`、`server/ChatACP.WorkerServer.Core/Workers/` | 一手源码 |

### 2.2 逐项目要点

#### Claude Code（官方文档）

- **创建与命名**：`claude --worktree <name>`（`-w`）在仓库根 `.claude/worktrees/<name>/` 建 worktree 并切到新分支 `worktree-<name>`；不给名字自动生成（如 `bright-running-fox`）；提示把 `.claude/worktrees/` 加进 `.gitignore`。同名 worktree 已存在时直接复用它（满足条件还会重置到默认分支）。
- **基础引用**：默认 `worktree.baseRef = "fresh"`，从远端默认分支拉新起点（超过 24 h 先 fetch，5 s 超时回退本地缓存）；可改 `"head"` 从本地 `HEAD` 起，保留未推送提交。
- **目录注入**：`.worktreeinclude`（`.gitignore` 语法）只复制同时被 gitignore 命中的文件（如 `.env`），受版本控制的文件不重复复制。
- **恢复规则**：未退出的会话在恢复（`--resume` / `-p` / Agent SDK）时自动回到它原来的 worktree，并校验其仍是独立检出；worktree 目录被删除时退回启动目录并清除绑定、明确告知；拒绝恢复时给出可操作原因（`Refusing to use <path> ...`）。
- **历史位置**：会话转录文件跟随会话的实际工作目录（进入/退出 worktree 时迁移），`/desktop` 与 `--resume` 在那里找得到它。
- **隔离强制**：隔离会话里禁止编辑主检出、禁止把 shell 的工作目录设为主检出、禁止 `git -C` / `--git-dir` / `GIT_DIR` / `GIT_WORK_TREE` / `cd` 把 git 重定向回主检出；子代理继承同一检查。
- **子代理隔离**：子代理 frontmatter 可写 `isolation: worktree`，与主会话并行编辑不冲突；子代理启动时指令来自主会话；干净的子代理 worktree（无改动、无新提交）可直接移除，其余留待定期清扫。
- **权限与配置共享**：worktree 会话的「不再询问」批准写入主检出的 `.claude/settings.local.json`，对主检出与其他 worktree 全部生效且不随 worktree 删除而失效；桌面端从主检出读 settings / hooks / skills / agents / commands / `.mcp.json`，从 worktree 读 `CLAUDE.md` 与 `.claude/rules/`；hook 的 `${CLAUDE_PROJECT_DIR}` 仍指主检出，`cwd` 字段跟随 worktree。
- **清理与锁**：给 agent 的 worktree 加 `git worktree lock`，防止并发清扫在首次恢复前删掉；定期清扫只删超过 `cleanupPeriodDays` 且无改动、无未推送提交、无脏子模块的 worktree，并释放进程退出后遗留的会话锁；绝不释放用户自己设的锁；命名会话退出时询问保留/移除，未命名且干净的自动移除；`-p` 非交互不自动清理。
- **边界情况**：拒绝把符号链接作为 worktree 路径；Windows 上移除 worktree 不跟随链接（junction / symlink 只删链接）；`git lfs install --local` 过滤器会让新 worktree 拿到 LFS 指针文件；部分克隆需先 fetch。

#### CodeAlta（仓库内源码）

- **会话元数据两层**：`AgentSessionCreateOptions.WorktreeDirectory` 是会话实际执行的 worktree，`WorkingDirectory` 仍是会话“属于”的目录；`AgentSessionFiles.ExecutionDirectory => WorktreeDirectory ?? WorkingDirectory`；恢复会话时不传 worktree 就沿用原 worktree，`LeaveWorktree` 才退出（`AgentRuntime.cs:446`）。
- **worktree 缺失即显式失败**：会话启动前检查 `Directory.Exists(WorktreeDirectory)`，不存在抛出带路径的错误（`AgentSession.cs:809-810`）。
- **路径布局**：`.alta/worktrees/<repo>/<name>`（`SensitivePathPolicy.cs:88-93` 的特例放行），并把该路径视为合规指令位置。
- **产品面**：README 明确「Worktrees：给会话独立检出与分支，带对话移动到另一 worktree；管理并清理；查看项目/worktree/会话的磁盘占用与 git 状态」。执行路径、指令加载（`AgentInstructionComposer.cs:90`）、会话存储字段（`FileSystemAgentSessionStore.cs:1890` `WorktreePath`）都围绕同一两层模型。

#### Grok CLI / Grok Build（本机用户指南）

- **会话级 worktree**：`grok -w` / `grok -w -r <session-id>` 在 worktree 中恢复会话；`/fork [--worktree|--no-worktree]` 可选是否在新 worktree 中分叉；`grok --resume <session> --worktree` 把会话分叉进新 worktree。
- **内部操作**：`x.ai/git/worktree/*` 扩展，提供 Create / Apply（把 worktree 改动并回主工作目录）/ Remove。
- **默认策略可配**：`new_session_worktree_mode = "never" | "ask" | "always"`、`fork_worktree_mode = "ask" | "always" | "never"`（`05-configuration.md:449-458`）。
- **按 worktree 分组**：`grok sessions list` 按 worktree 标签分组显示会话。
- **权限继承**：worktree 继承主检出的 `deny` / `ask` 规则；默认开启 `worktree_inherits_main_approvals`，让 worktree 沿用主检出的「总是允许」答案（Windows 独立 worktree 等场景有例外）。

#### Vibe Kanban（README）

- 每个 workspace（任务工作区）给 agent 一条分支、一个终端、一个 dev server；工作区之间并行跑 10+ 种 coding agent；支持审阅 diff、行内评论、开 PR 与合并。
- 环境变量 `DISABLE_WORKTREE_CLEANUP` 说明其内部有 worktree 清理系统，覆盖「孤儿 worktree」与「过期 workspace」两类清理。

#### Uzi（README）

- 每个 agent 自动管理独立 git worktree + tmux 会话；`uzi prompt --agents claude:3,codex:2 "..."` 一次起多个并行会话。
- `uzi.yaml`：`portRange`（如 `3000-3010`）与带 `$PORT` 的 `devCommand`，因为每个 worktree 依赖独立，命令里包含安装依赖步骤。
- `uzi ls -w` 实时看进度；`uzi checkpoint <agent> "msg"` 提交并把该 agent worktree 的改动 rebase 回当前分支；`uzi kill` 回收资源。

#### Worktrunk（README）

- 定位「给并行 AI agents 用的 git worktree 管理器」：worktree 以分支名寻址，路径按模板计算；`wt switch -c -x claude feat ...` 一条命令创建并启动 agent；`wt list` 显示各 worktree 的分支、staged、ahead/behind、CI 状态。
- Hooks 覆盖 create / pre-merge / post-merge 等生命周期；`wt step copy-ignored` 用写时复制（APFS / btrfs / XFS）把被忽略的 `target/`、`node_modules/` 等共享给多个 worktree，避免重复构建；`hash_port` 模板过滤器为每个 worktree 分配不冲突端口。
- `wt merge main` 把 squash / rebase / fast-forward 合并 / 清理合成一条命令，合并后在后台移除 worktree 与分支；`wt remove` 负责清理。

#### COAX / ChatACP 现有 Worker 参考（本轮读码）

- **Workbench WorkerPool**（`desktop/Coax.Desktop/Services/WorkerPool.cs`）：每个 worker 一个 agent 进程 + 一个 ACP 会话；已有 `List / CreateAsync / SendAsync / WaitAsync / WaitAnyAsync / StopAsync / Sessions` 以及 `WorkerSlotStatus`（starting / idle / running / error / stopped）、`NotifyMode`（primary / next / none）。完成通知双通道：MCP `workers action=wait` 长轮询 + `<ws>/.wci/host/worker-notifications.jsonl` 文件通道。
- **ChatACP Workers**（`server/ChatACP.WorkerServer.Core/Workers/`）：`chatacp-workers` MCP 工具 `action = list / send / wait / sessions / stop / set_model / run_workflow`（`McpBridge.cs:661-673`）；`NotifyInbox` / `WorkerCompletionNotice` 提供 per-workspace 完成通知队列（seq、poll/wait/ack、可持久化），`WorkerService.Notify.cs` 负责 `ArmPrimaryNotify` / 完成入队。
- **旧职责体系（本次明确不沿用）**：`WorkerDuty.cs` 定义 designer / developer / reviewer / designer+reviewer 固定职责、developer 写门闩与 Next 链（designer → developer → reviewer → primary）；`WorkersModel.WorkerDutyId` 与 `Workflow/Rhai/Interp.cs` 的 duty 校验同源。主从工作区只保留 Master / Worker 两种身份，不带 duty、不带 workflow 节点角色。
- **MCP 下发方式**：`MainWindowViewModel.Agent.cs:1841-1900` `BuildSessionMcpServers(workspace, role)` 按角色调用 `McpBridge.BuildMcpServers(names, role)`，经 `McpToolSurface.FilterServers` / `AllowedForAgent` 过滤；`McpBridge.cs:85` 现有内置端点 `/mcp/tools`、`/mcp/context`、`/mcp/workers`、`/mcp/todo`。新工具面照同一套扩展。
- **宿主注入消息**：`SessionController.cs:113,643` 区分真实用户回合与宿主注入通知（`revisionEligible=false`，不占用户回合号）；`MainWindowViewModel.Send.cs:579-590` `InjectOrchestratorRepairAsync` 展示了向指定会话注入一轮的路径（忙碌时入该会话队列）。Worker 完成通知注入 Master 复用这一语义。

### 2.3 共性模式提炼

| 模式 | 代表实现 | 对 COAX 主从工作区的启示 |
|---|---|---|
| 归属目录与执行目录分离 | CodeAlta `WorkingDirectory` / `WorktreeDirectory`；Claude Code 桌面端配置读主检出、`CLAUDE.md` 读 worktree | 会话对象持有「所属工作区（Master 根）」与「绑定目录（槽位目录）」；工作区状态 `.wci` 留在工作区根，文件/shell/会话历史走绑定目录 |
| 一任务一分支一 worktree | Claude Code `worktree-<name>`；Uzi checkpoint；Worktrunk 分支寻址 | COAX 主从工作区的槽位目录按 `devN` 固定命名；若启用 git worktree 模式（P1）再绑定任务分支 |
| 隐藏放置 + gitignore | Claude Code `.claude/worktrees/`（提示忽略）；CodeAlta `.alta/worktrees/<repo>/<name>` | 放 `<ws>/.wci/worktrees/devN`，复用 `.gitignore:2` 已忽略的 `.wci/`；文件搜索/监听/历史发现需显式纳入或排除该目录 |
| 会话可恢复回原执行目录 | Claude Code 恢复自动重入、缺失则清绑定并告知；CodeAlta 缺失报错；Grok `-w -r` | 槽位注册表持久化 `slot ↔ sessionId ↔ directory`；恢复会话按原槽位重新绑定，目录被删则重建目录或提示 |
| 权限与配置继承主检出 | Claude Code 批准写主检出 settings；Grok 继承 deny/ask/always-allow | 审批答案、模型/agent 配置、通知渠道继续按工作区/用户级存，不按槽位分裂 |
| 角色极简 | ChatACP 旧 duty 体系是本次反例 | 只保留 Master（管理者）与 Worker（执行者）两种身份；无 designer/developer/reviewer、无 Next 链、无 workflow |
| 完成通知与等待 | ChatACP `NotifyInbox`（poll/wait/ack、可持久化）、Workbench `worker-notifications.jsonl`、`workers action=wait` | Worker 回合结束 → 完成通知入队并注入 Master；同时提供 `worker_wait` 长轮询；通知持久化可重启补投 |
| 主从提示注入 | 无直接开源先例（由用户定义） | 宿主在发送层前置注入身份上下文，保持用户消息原文与历史干净 |
| 安全清理 | Claude Code `git worktree lock` + 定期清扫 + 有工作则询问；Vibe Kanban 清理孤儿/过期 | 删除 Worker 默认只删会话释放槽位、保留目录；`delete` 带 purge 也只删空目录；有改动必须显式确认 |

## 3. COAX 现状与差距（均带本轮仓库证据）

| 编号 | 现状 | 证据 | 差距 |
|---|---|---|---|
| G-1 | 一等公民是「工作区目录」：注册表 `~/.chatacp/coax-workspaces.json` 存 `WorkspaceEntry { Path, DisplayName, LastUsedAt }`；驻留按路径键 `WorkspaceHost.Residents` | `desktop/Coax.Desktop/Services/WorkspaceLauncher.cs`；`Services/WorkspaceHost.cs:10,28,31` | 没有「普通工作区 / 主从工作区」区分与槽位概念 |
| G-2 | 每个工作区一份 `WorkspaceState`，含 `Sessions`、按 cwd 建的 `TodoStore` 等；工作区级状态统一落 `<workspace>/.wci/` | `ViewModels/WorkspaceState.cs:158,296`；`docs/design/done/2026-12-31-workspace-store-split.md`；`.gitignore:2` | 需要一个持久化槽位表与「会话绑定目录 != 工作区根」的执行根覆盖 |
| G-3 | 会话执行目录固定为 `workspace.Cwd`：`SessionController.CreateAsync` 用 `workspace.Cwd` 建 `GrokTranscriptLog`；`BuildProfile` 设 `Cwd = workspace.Cwd`；会话历史按 cwd 存 `~/.grok/sessions/<urlencoded-cwd>/...` | `ViewModels/SessionController.cs:190-260,531`；`ViewModels/MainWindowViewModel.Agent.cs:1940`；`Services/GrokTranscriptLog.cs:12,209-212`；`Services/SessionDiscovery.cs` | 需要 `SessionRuntime` 绑定槽位目录并让启动 cwd、工具根、会话历史/发现按绑定目录走，同时侧栏仍归属工作区 |
| G-4 | 工作区右键菜单只有 New agent / Rename… / Archive all sessions / Remove from list | `Views/MainWindow.axaml:402-419`；`ViewModels/Sidebar/SidebarViewModel.cs:189-276` | 需新增「Convert to Master-Worker workspace / Leave Master-Worker mode」菜单与命令 |
| G-5 | MCP 按角色下发：`BuildSessionMcpServers(workspace, role)`，`WantedMcpNames` 当前固定给 `chatacp-tools/context/workers/todo`；`McpBridge` 只有四个内置端点 | `ViewModels/MainWindowViewModel.Agent.cs:1841-1900`；`Services/McpBridge.cs:85,661-673`；`Services/McpToolSurface.cs` | 需新增 `chatacp-master` 端点并仅下发给 Master 会话 |
| G-6 | 现有 Worker 机制是 Workbench `WorkerPool` + ChatACP `WorkerService`，带 designer/developer/reviewer 职责与 Next 链；完成通知有 `WorkerCompletionNotice` / `NotifyInbox` / `worker-notifications.jsonl` | `Services/WorkerPool.cs`；`server/ChatACP.WorkerServer.Core/Workers/NotifyInbox.cs`、`WorkerDuty.cs`、`WorkerService.Notify.cs` | 新建 `MasterWorkerService`，只保留 Master/Worker 身份，复用通知/等待/发送契约形态，不继承 duty 与 workflow |
| G-7 | 会话发送链路支持宿主注入消息（不计真实用户回合号），已有 `InjectOrchestratorRepairAsync` 的定向注入示例 | `ViewModels/SessionController.cs:113,643,904`；`ViewModels/MainWindowViewModel.Send.cs:579-590` | 需增加「首次用户消息前置身份注入」与「Worker 完成通知注入 Master」两类宿主注入 |
| G-8 | 完成反馈：`DispatchedSessionTracker` 有 5 分钟观察窗；飞书推送靠自动化作业 `primary-turn` | `Services/Agent/DispatchedSessionTracker.cs`；`docs/design/done/2026-12-17-feishu-notification-channels-schedule.md`；`Services/FeishuCard.cs`；`Services/Notifications/FeishuChannelStore.cs` | Worker/任务完成通知需即时触发，不复用 5 分钟观察窗；用户侧通知复用飞书渠道（P0-5/P1） |

## 4. 目标架构（主从工作区）

### 4.1 名称、入口与状态

- **名称**：特殊工作区定名 **主从工作区**（英文 UI：**Master-Worker workspace**）。右键菜单项：未转换时 `Convert to Master-Worker workspace`，已转换时 `Leave Master-Worker mode`；文案跟现有英文界面（`MainWindow.axaml:402-419` 现有菜单均为英文，见 `done/2026-12-24-coax-ui-english.md`）。
- **入口**：侧栏工作区行的 `MenuFlyout` 增加上述菜单项与分隔符，命令落在工作区行/`SidebarViewModel` → `MainWindowViewModel` 新命令（如 `ToggleMasterWorkerCommand`）。
- **持久化**：`<workspace>/.wci/master-worker.json`（`WorkspaceStore` 读写，SSH 路径同现有工作区级存储）：

```json
{
  "enabled": true,
  "slots": [
    { "name": "master", "role": "master", "directory": ".", "sessionLocalId": "", "sessionAgentId": "", "createdAt": 0 },
    { "name": "dev0", "role": "worker", "directory": ".wci/worktrees/dev0", "sessionLocalId": "", "sessionAgentId": "", "createdAt": 0 }
  ],
  "masterContextCount": 0,
  "pendingNotices": []
}
```

- **退出主从模式**：只把 `enabled` 置 false，停止后续自动分配与注入；已有 Master/Worker 会话与 `devN` 目录保留，后续新建会话恢复绑定工作区根目录。删除工作区时按现有移除逻辑处理，不自动删 `.wci/worktrees`（P1 提供显式清理）。
- **工作区徽标**：已转换的工作区行显示主从徽标（沿用现有 `WorkspaceRow` 右侧元素位置）与 tooltip；会话行显示槽位徽标 `Master` / `dev0` / `dev1`；底层路径仅在会话详情/工具提示中可见，主界面不出现 worktree 字样。

### 4.2 槽位分配与会话目录绑定

- **槽位定义**：
  - `master`：目录 = 工作区根目录（现有工作区目录），角色 Master Session，每个主从工作区至多 1 个。
  - `devN`：目录 = `<workspace>/.wci/worktrees/devN`（相对路径 `.wci/worktrees/dev0`、`dev1`……），角色 Worker Session；N 从 0 递增。
- **新会话分配规则**：主从工作区开启后，新建会话（New agent）走 `MasterWorkerService.AllocateForNewSession(workspace)`：
  1. 若 `master` 槽未绑定会话 → 绑定工作区根目录，分配为 Master Session；
  2. 否则取最小空闲 `devN`（优先复用已释放槽位目录，保持「第二个会话 dev0、第三个 dev1」在无删除场景成立）→ 绑定 Worker Session；
  3. 该目录不存在 → **只创建目录**：`Directory.CreateDirectory(<workspace>/.wci/worktrees/devN)`，不自动执行 `git worktree add`、不建分支、不检出文件、不复制文件；目录已存在则直接使用；
  4. 槽位与 `sessionLocalId` / `sessionAgentId` 写回 `master-worker.json`。
- **转换时已有会话**：默认不改写已有会话；转换后**首个新会话**成为 Master。如果 `master` 槽为空且用户想立即让当前会话当 Master，P1 可加「设为 Master」动作（P0 不做，文档登记）。**决策点 D-3 已确认**。
- **目录只建空目录的边界（决策点 D-1，用户已确认按原话字面落地）**：空目录里没有仓库文件，Worker 若要拉取仓库由会话自行决定（不自动 `git worktree add`）。P0 只做 `Directory.CreateDirectory`；P1 若需要再提供 `git worktree add` 模式（创建真实 git worktree + 分支）并补充清理/合并流程。两者共用同一槽位与目录规则，切换不影响会话绑定与注入。
- **会话执行目录**：`SessionRuntime` 增加 `SlotName` / `SlotRole` / `BoundDirectory`（默认 `workspace.Cwd`）。`SessionController.CreateAsync` 与 `BuildProfile` 用 `BoundDirectory` 作为 agent 启动 cwd、转录位置（`GrokTranscriptLog.Open(sessionId, boundDirectory)`）、工具与终端根；工作区级状态 `.wci/*` 仍用 `workspace.Cwd`，避免在 `devN` 下出现分裂的 `.wci`。`SessionDiscovery` 列工作区历史时合并根目录 + `.wci/worktrees/dev*` 槽位目录中的会话并按工作区聚合（侧栏仍只有一个工作区节点）。
- **恢复与删除**：恢复已有会话按 `sessionLocalId ↔ slot` 映射重进原目录并显示原徽标；会话被删除/归档后释放槽位（目录保留，供复用）；目录被手工删除后，新会话再次分配时按规则重建空目录（若走 git worktree 模式则按 P1 恢复策略）。
- **并发/上限**：P0 不设 Worker 数量上限（受现有会话上限约束）；槽位表是唯一分配依据，用 `WorkspaceStore` 锁串行化 `AllocateForNewSession`。

### 4.3 首次消息身份注入与 Master 重注入

- **注入模板（文字按用户原话）**：
  - Master：`你作为Master管理.wci/worktrees下共{x}个工作区`
  - Master 协作规则（2027-01-01 补充）：身份行后固定追加一行 `优先调用worker在worktree完成任务，Master验收后合并到主工作区。`，与身份行、用户消息依次以 `\n`、`\n\n` 分隔。
  - Master 派活约束（补充）：协作规则后固定追加一行 `不要过多替Worker设计实现，只交代目标、约束与验收；优先复用空闲Worker并行派活，尽量少新建会话与worktree。`，与身份行、协作规则、用户消息依次以 `\n`、`\n`、`\n\n` 分隔。
  - Worker：`你是Worker在项目{项目名}的dev{x}工作区工作`
- **变量口径**：
  - `{x}`（Master）：`.wci/worktrees` 下当前存在的 `dev*` 目录数量（以文件系统实际目录计数；新建 Worker/删除含目录的 Worker 后变化）。每次发送前现算。
  - `{项目名}`（Worker）：工作区显示名（`WorkspaceLauncher.NameOf` / 自定义名，回退目录名）；`dev{x}` 为槽位名（`dev0`、`dev1`…）。
- **注入时机**：
  - 每个会话（Master/Worker）**首次发送真实用户消息**时注入一次。注入由宿主在发送链路（`SendTextAsync` 组装 prompt 前）前置到发给 agent 的用户文本前，以 `\n\n` 分隔；**会话流按实际发往 agent 的完整文本原样显示（决策点 D-4，用户确认：不得隐蔽，ChatACP 的消息注入同样未隐藏）**，探针同时核对发往 agent 的 payload 与会话流用户行文本一致。
  - Master **重注入**：`master-worker.json` 记录 `masterContextCount`（最近一次注入时统计的 `dev*` 目录数）。每次用户向 Master 输入消息前现算当前计数，若与记录不同 → 在本次消息前重新注入最新 Master 模板文本并更新记录；数量未变不重复注入。一次变化多次后再发只注入一次。宿主注入消息（Worker 完成通知）不算用户消息、不触发重注入（严格按「首个用户消息输入时」）。
  - Worker 只注入首次消息，后续消息不重复注入（即使 Worker 数量变化）。
- **落点**：`MainWindowViewModel.Send.cs` 的发送入口（`SendTextAsync` / `Send` 路径统一汇合处）增加 `MasterWorkerPromptInjector`，按 `SessionRuntime.SlotRole` 与 `master-worker.json` 组装前置文本；不写入用户输入历史；日志记录注入版本便于探针断言。
- **边界**：Master 被删除后新 Master 的首次消息按当前计数注入；Worker 槽位目录外部被改（手工增删 `dev*` 目录）按文件系统计数识别；注入失败不阻断发送，记日志并在探针可见。

### 4.4 Master 的 MCP 工具面（`chatacp-master`）

- **端点与下发**：新增内置 MCP 端点 `/mcp/master`，服务名 `chatacp-master`；在 `BuildSessionMcpServers` / `WantedMcpNames` 中仅当工作区 `enabled=true` 且当前会话 `SlotRole == Master` 时加入。Worker 会话、普通工作区会话、Super/Workbench 自有 worker 都不下发。工具实现挂在 `MasterWorkerService`，经 `McpToolSurface` 暴露、`McpPolicy` 角色门控（非 Master 调用返回 `MASTER_ONLY`）。
- **工具列表（P0 必需）**：

| 工具 | 入参 | 行为与返回 |
|---|---|---|
| `worker_list` | 无 | 返回本项目所有槽位：`name`（master/dev0…）、`role`、`directory`（相对工作区）、`sessionLocalId`、`title`、`state`（`starting / listening / running / error / stopped`）、`busy`、`queueDepth`、最近结果摘要；不含内部绝对路径也可用 |
| `worker_create` | `title?`、`prompt?`、`agent?`（可选） | 分配最小空闲 `devN`（无空闲则取下一个递增编号）、目录不存在则只创建目录、创建绑定该目录的 Worker 会话（与普通会话同样的 agent 预设/审批机制）、槽位落盘；带 `prompt` 则立即发送（Worker 首次消息按 §4.3 注入）；返回 `{ worker: "dev0", sessionLocalId, directory, state }`。P0 Worker 无独立职责角色 |
| `worker_send` | `worker`（`devN` 或 sessionLocalId）、`message`、`wait?`、`timeoutMs?` | 把消息发到对应 Worker 会话；忙碌时按现有会话输入队列排队并返回 `queued` 状态；发送后 Worker 进入 `running`，回合结束回到 `listening`；`wait=true` 时等待该轮结束或超时后返回结果摘要；不回传内部 worktree 术语 |
| `worker_wait` | `worker?`（缺省任一）、`timeoutMs?` | 取一条尚未读取的 Worker 完成通知（走独立 `wait.cursor`，消费一次，不改 Master 注入的 pending/ack）。默认开启 `masterWorker.workerWaitImmediate`（`~/.chatacp/agents.json`，缺省 `true`，设置页「Instant worker_wait」可切换）：立即返回——已有匹配且 `seq > wait.cursor` 的通知则立即返回并推进游标；没有则立即返回 `{ ok:false, timeout:true, immediate:true }`（保留 `timeout` 兼容调用方），不等待、不轮询。关闭开关后恢复原长轮询行为：等到通知返回其 JSON，超时返回 `{ ok:false, timeout:true }`。Worker 完成通知始终由宿主自动注入 Master（`OnMasterWorkerTurnEnded` → `DeliverPendingNoticesToMasterAsync`，pending/ack），不因该开关或 `worker_wait` 消费而改变 |
| `worker_cancel` | `worker`、`force?` | 取消该 Worker 正在执行的回合（复用现有会话取消/停止路径）；Worker 回到 `listening`（或 `stopped` 若会话已结束）；返回 `ok` |
| `worker_delete` | `worker`、`purge?` | 停止并删除该 Worker 会话、释放槽位（`worker_list` 不再出现；下次新建可复用 `devN`）。默认保留目录；`purge=true` 仅当目录为空时删除目录，非空拒绝并返回错误；不得静默丢失改动。删除前校验归一化槽位目录严格位于工作区 `.wci/worktrees` 内且路径各段不含符号链接 / 重解析点，越界或不安全路径拒绝（`UNSAFE_WORKER_DIRECTORY`） |

- **错误码**：`MASTER_ONLY`（非 Master 会话调用）、`MASTER_WORKER_DISABLED`（工作区未启用主从模式）、`WORKER_NOT_FOUND`、`BAD_ARGUMENT`、`PURGE_NOT_EMPTY`、`UNSAFE_WORKER_DIRECTORY`（槽位目录越界 / 链接 / 重解析点）、`SESSION_CREATE_FAILED` 等。
- **参考与取舍**：形态参考 `chatacp-workers` 的 `list / send / wait / stop / sessions` 与 `WorkerPool` 的 `CreateAsync / SendAsync / WaitAsync / StopAsync`；但**不设 duty、不设 designer/developer/reviewer、不设 Next 链与 workflow 编排**；Worker 就是绑定到 `devN` 目录的普通 COAX 会话，拥有与普通会话一致的文件/终端/审批能力（不含 `chatacp-master` 工具）。
- **实现承载**：新增 `desktop/Coax.Desktop/Services/MasterWorker/MasterWorkerService.cs`（每工作区一个，挂在 `WorkspaceRuntime` 或按工作区路径单例）：槽位分配、目录创建、会话创建/恢复绑定、`worker_send` 转发到现有会话发送管线、取消/删除、通知收件箱与注入；MCP 工具定义放 `McpBridge`/`McpToolSurface`，会话角色判定经 `SessionRuntime.SlotRole` 传入 `BuildSessionMcpServers`。

### 4.5 Worker 生命周期、监听状态与完成通知 Master

- **状态机**：`starting`（进程/会话创建中）→ `listening`（空闲，可接收消息）→ `running`（收到 `worker_send` 或初始 prompt 执行中）→ 回合结束回到 `listening`；异常 → `error`（带 `LastError`）；取消 → `listening`（若取消掉整会话则 `stopped`）；删除 → 槽位释放。
- **监听语义**：
  - Worker 回合结束后**会话不关闭**、不自动归档，保持 `listening`，可继续接收 `worker_send`；同一 Worker 忙碌时收到新消息进入该会话输入队列（排队并显示 `queueDepth`）。
  - 应用重启后会话若已被回收（现有空闲会话回收策略）：槽位保留绑定；再次 `worker_send` 时按 `sessionAgentId` / `sessionLocalId` 恢复原会话并继续绑定原目录。会话不存在或无法恢复则返回错误，不静默丢弃消息。
- **完成通知（Worker → Master）**：
  - 触发点：Worker 会话的回合结束（成功 / 失败 / 取消）事件（`OnTurnEnded` / `SessionController` 收尾链路，任务会话分支）。
  - 通知模型：`WorkerNotice` 字段形态：`{ seq, workspace, worker, sessionLocalId, sessionAgentId, status: completed|failed|cancelled, ok, summary（最后助手回复截断）, error?, acceptanceHint, evidence?, finishedAt }`。`evidence` 为结构化的可核实变更证据（工作区 / 目录 / 分支 / HEAD / 最近提交 / 工作树与最近提交的变更文件列表、numstat 与 diffstat；非 git 或采集失败时 `available:false` + `error` 优雅降级）；`acceptanceHint` 与注入文本末尾的「验收提示」提醒 Master 先核对变更证据并运行必要测试后再合并。旧版通知缺少 `evidence` 字段仍可解析并渲染（向后兼容）。
  - 收件箱：`<workspace>/.wci/master-worker/notifications.jsonl`（或复用 `WorkspaceStore` 追加），带 seq 与 ack 游标；应用重启后未消费通知可补投；`worker_wait` 可消费一条未读通知（独立 `wait.cursor`，poll/ack 语义参考 `NotifyInbox`）。`worker_wait` 默认立即返回不阻塞（`masterWorker.workerWaitImmediate` 缺省 `true`），而 Worker 完成通知的宿主自动注入（pending/ack）始终生效，两者互不干扰。
  - 注入 Master：通知事件到达后把通知文本作为宿主消息注入 Master 会话——Master 空闲则直接发送并启动一轮 Master 回合（`SendTextAsync(..., target: masterRuntime, revisionEligible: false)` 的宿主语义）；Master 忙碌则排入 Master 会话输入队列，当前回合结束后按序送达；Master 不存在（已删除/未创建）则只保留收件箱并在 Master 重建时投递。注入文本包含 `[Worker dev0 完成]`、状态、摘要与需要 Master 处理提示（由 Master 注入模板配套约定）。
  - 用户侧通知（延续首轮需求）：同一完成事件同时驱动应用内 toast + 飞书卡片（复用 `FeishuChannelStore` / `FeishuCard.SendAsync`；字段：工作区、Master/Worker 槽位、结果、摘要、时间），P0-5 先接应用内与飞书；不再等待 `DispatchedSessionTracker` 的 5 分钟窗口。
- **与现有注入机制的关系**：Master 的 Worker 完成通知与普通用户消息在 UI 上可区分（系统行/通知样式），且不占真实用户回合号（对齐 `revisionEligible=false` 现状）；Master 的注入重算计数只在真实用户消息前做（§4.3）。

### 4.6 交互与展示

- **右键菜单**：工作区行菜单新增 `Convert to Master-Worker workspace` / `Leave Master-Worker mode`；转换后工作区行显示徽标；转换/退出不弹阻塞对话框，toast 提示结果。
- **会话行**：Master 会话行显示 `Master` 徽标，Worker 会话显示 `dev0`/`dev1`；会话标题可由用户/agent 正常编辑；Worker 状态 `Listening` 以小状态点/文案呈现；`running` 沿用现有运行指示。
- **主界面不含 worktree 术语**：`worktree` 路径仅在会话详情/工具提示等次级位置出现；用户看到的是项目、Master/Worker、槽位编号。
- **不新增独立页面（P0）**：Worker 列表可由 Master 通过 `worker_list` 获取；会话列表/侧栏即可看到全部 Worker 会话。P1 可考虑在 Master 会话旁加 Worker 状态条（可选）。

### 4.7 与既有 Workbench / ChatACP Worker 的关系

- **不沿用**：`WorkerDuty` 的 designer / developer / reviewer / designer+reviewer 职责、duty 写门闩、Next 链、workflow `agent(duty=...)` 与 `chatacp-workers` 的 `run_workflow`。
- **复用形态与实现参考**：`WorkerPool` 的 `CreateAsync / SendAsync / WaitAsync / StopAsync` 行动语义与 `WorkerSlotStatus`；`NotifyInbox` 的 seq/poll/wait/ack/JSONL 持久化；`McpBridge` 端点注册与 `BuildSessionMcpServers` 角色过滤；`SessionController` 宿主注入语义。
- **保留现状**：Workbench 里的既有 WorkerPool 与 chatacp-workers 端点不删除（当前 Workbench 面板、工作流测试依赖它们）；主从工作区是新的一层标准会话管理，P2 再评估是否归并。

### 4.8 后续自动任务路由（原首轮方案，P1/P2 扩展）

首轮 TODO 的「一次性/连续派发多个任务自动路由 + 任务级完成通知」在本方案落稳后接入主从工作区机制：

- 批量/连续派发（Composer 连续发送、`create_session` 批量、TODO 自动驾驶）改为向主从工作区申请槽位：自动创建 Worker 会话（或由 Master 的 `worker_create` 承担），复用 §4.2 槽位与 §4.5 通知。
- 任务状态机 `Queued → Running → Completed/Failed/Cancelled` 挂在槽位/Worker 上；项目并发上限与队列在 P1 加。
- **P1 再考虑**真实 git worktree 模式（`git worktree add -b` + 分支、差异查看、合并、清理、`.worktreeinclude` / setupCommand / 端口分配）；P0 只建目录。

## 5. 改造 TODO

### P0（主从工作区最小闭环）

#### P0-1 主从工作区开关与槽位绑定
- **落点**：`desktop/Coax.Desktop/ViewModels/Sidebar/SidebarViewModel.cs`、`Views/MainWindow.axaml:402-419`（工作区右键 `MenuFlyout`）、`ViewModels/MainWindowViewModel*.cs` 新命令、`Services/WorkspaceStore.cs`、`ViewModels/SessionController.cs:190-260`、`ViewModels/MainWindowViewModel.Agent.cs:1910-1960`（`BuildLaunchProfile` 的 `Cwd`）、`ViewModels/SessionRuntime.cs`、`Services/SessionDiscovery.cs`、`Services/GrokTranscriptLog.cs`。
- **做法**：新增 `MasterWorkerConfig` / `MasterWorkerService`；`master-worker.json` 读写；右键转换/退出；`AllocateForNewSession` 按 `master → 最小空闲 devN` 分配并只创建目录（`Directory.CreateDirectory`）；`SessionRuntime` 加 `SlotName / SlotRole / BoundDirectory`，启动 cwd、工具/终端根、会话转录与发现改用绑定目录；侧栏会话行加 `Master`/`dev0` 徽标与工作区徽标；恢复会话按槽位映射重绑定；`.wci/worktrees` 下会话归入工作区列表且不新建工作区节点。
- **验收**：mock 探针 `masterworker.p0-1`：右键转换工作区 → 新建第 1 个会话为 Master、绑定工作区根目录（agent 启动 cwd=根目录）；新建第 2/3 个会话分别绑定 `.wci/worktrees/dev0`、`dev1` 且目录被创建（空目录，`git status` 无新增未跟踪项因 `.wci/` 已忽略）；`master-worker.json` 槽位映射正确；删除 dev0 会话后下次新建复用 dev0；退出主从模式后新会话回到工作区根目录；重启后槽位与会话恢复。截图 + 布局树 + 槽位 JSON。
- **风险**：会话发现/历史与转录按新 cwd 归属；现有空闲会话回收与新角色状态的协调；Windows 路径长度。

#### P0-2 首次用户消息身份注入与 Master 重注入
- **落点**：`ViewModels/MainWindowViewModel.Send.cs` 发送入口（`SendTextAsync` 组装 prompt 处），新增 `Services/MasterWorker/MasterWorkerPromptInjector.cs`；日志/探针断言接口。
- **做法**：Master/Worker 模板按 §4.3；首次真实用户消息前注入；Master 记录 `masterContextCount`，每次真实用户消息前比较当前 `.wci/worktrees` 下 `dev*` 目录数，变化则重新注入并更新；宿主注入通知不触发；会话流用户行按实际发给 agent 的完整文本显示（决策点 D-4）。
- **验收**：mock 探针 `masterworker.p0-2`：Master 第一次发送的 agent 请求 payload 含 `你作为Master管理.wci/worktrees下共0个工作区`（或实际数量）；创建 dev0 后 Master 下一条用户消息前重新注入 `共1个工作区`；数量不变时不重复注入；Worker 首次发送 payload 含 `你是Worker在项目<名称>的dev0工作区工作`，第二次发送不再注入；会话流用户行文本与 payload 一致。留存请求 raw 日志摘录与截图。
- **风险**：发送链路多个入口（输入框、Super/自动继续、MCP）需统一汇合；避免注入被当作真实用户输入持久化或污染输入历史。

#### P0-3 Master MCP 工具面 `chatacp-master`
- **落点**：`Services/McpBridge.cs`（端点注册 `/mcp/master` 与工具定义）、`Services/McpToolSurface.cs`（工具实现接线与 `McpPolicy` 门控）、`ViewModels/MainWindowViewModel.Agent.cs:1841-1900`（`BuildSessionMcpServers`/`WantedMcpNames` 条件下发）、新 `Services/MasterWorker/MasterWorkerService.cs`。
- **做法**：实现 §4.4 六个工具与错误码；仅主从工作区 Master 会话下发；`worker_create` 分配槽位/建目录/建会话；`worker_send` 走会话发送管线（忙碌入队）；`worker_wait` 消费通知；`worker_cancel` 走现有取消；`worker_delete` 释放槽位、默认保留目录、`purge` 只删空目录；不含 duty/角色/工作流。
- **验收**：mock 探针 `masterworker.p0-3`（真实宿主 + mock agent/MCP 调用）：Master 会话可见 `chatacp-master` 工具清单，Worker/普通会话不可见；调用 `worker_create` 生成 dev0 槽位与会话并落盘；`worker_send` 送达 Worker 并在忙碌时排队；`worker_wait` 返回完成通知且 ack 后不再重复；`worker_cancel` 将运行中回合取消并回到 listening；`worker_delete` 释放槽位且非空目录 `purge=true` 被拒。截图 + 布局树 + 工具返回 JSON。

#### P0-4 Worker 监听状态与完成通知 Master
- **落点**：`ViewModels/MainWindowViewModel.Send.cs`（`OnTurnEnded` 任务会话分支）、`ViewModels/SessionController.cs` 收尾链路、新 `MasterWorkerService` 通知队列/持久化、`MainWindowViewModel.Send.cs` 的宿主注入路径（参考 `InjectOrchestratorRepairAsync`）。
- **做法**：Worker 回合结束产生 `WorkerCompletionNotice`（去掉 duty/chain）→ 追加 `.wci/master-worker/notifications.jsonl` 并触发注入：Master 空闲起一轮宿主回合，忙碌入 Master 队列，Master 不存在留收件箱待重建投递；Worker 回到 `listening`；失败/取消同通知；重启后补投未消费通知；UI 系统行与状态点。
- **验收**：mock 探针 `masterworker.p0-4`：Master `worker_send` 后 Worker 执行一轮，结束时 Master 会话出现宿主注入通知（不占真实用户回合号）且内容含 `dev0`、状态、摘要；Master 忙碌时通知在回合结束后送达不丢失；Worker 失败时通知状态为 failed；应用重启后未消费通知仍可送达；Worker 回到 listening 可再次 `worker_send`。留存 Transcript/日志/截图。

#### P0-5 任务完成通知用户（延续首轮需求）
- **落点**：新 `Services/TaskCompletionNotifier.cs` 或并入 `MasterWorkerService`；复用 `Services/FeishuCard.cs`、`Services/Notifications/FeishuChannelStore.cs`、`ViewModels/MainWindowViewModel.Notifications.cs`、现有 toast 基建。
- **做法**：Worker/任务回合结束（完成/失败/取消）立即触发应用内 toast + 已启用飞书渠道卡片（工作区、槽位 `devN`、结果、摘要、变更统计可用时、时间），去重键（`workspace + slot + turnSeq + status`）；发送失败记录不阻断；不引入全局飞书开关。
- **验收**：mock 探针 `masterworker.p0-5`：本地假飞书端点收到卡片，时间戳与回合结束日志差 < 1 s；失败状态同样推送并含原因；无启用渠道不报错；同一结果不重复推送。截图/请求体/时间戳。

### P1（自动派发、集成与清理）

#### P1-1 批量/连续派发接入主从工作区
- **落点**：`ComposerViewModel` / `MainWindowViewModel.Send.cs`、`Services/Agent/AgentTools.cs`（`create_session` / 批量派发）、`MainWindowViewModel.AgentRuntime.cs`、TODO 自动驾驶 `Services/Todo/TodoAutopilot.cs`。
- **做法**：首轮方案的 `TaskDispatcher` 落到主从工作区槽位：并发上限（默认 3，可配）、排队、多个任务自动建 Worker 会话；`create_session` 放宽/可配每轮限额或新增批量工具且返回体不暴露目录；TODO 自动驾驶每条 TODO 走 Worker 槽位，证据校验在绑定目录执行；Master 可经 `worker_list` 看到任务状态。
- **验收**：探针 `masterworker.p1-1`：连续派发 3 个任务生成 3 个 Worker 槽位/会话并行，第 4 个排队并在释放后开跑；Super 返回体不含 worktree 术语；TODO 并行执行与回收正确。

#### P1-2 git worktree 真正模式（决策点 D-1 确认后）
- **落点**：`MasterWorkerService` 创建目录分支、`WorktreeManager`（首轮文档的注册表/分支/git 命令）、清理与恢复。
- **做法**：槽位目录缺失时执行 `git worktree add -b coax/devN <dir> <baseRef>`（或复用既有 worktree），绑定分支；合并/差异/清理动作；有改动不自动删；启动 `git worktree prune` 对账。
- **验收**：探针 `masterworker.p1-2`：`git worktree list` 出现 devN、主检出 `git status` 干净；删除/合并/清理路径符合安全规则。

#### P1-3 任务面板与 Worker 状态展示
- **落点**：主面板任务/Worker 视图（沿用现有页表面约定）、会话行徽标与详情抽屉。
- **做法**：Worker 列表（槽位、状态、当前摘要、最近完成）、点击跳到会话；Master 会话旁展示 worker 统计；样式走主题资源。
- **验收**：`run.ps1 -Shot` 截图 + 布局树：`worker_create` 后条目出现，状态随 `running/listening` 变化，键盘可达。

#### P1-4 工作树环境引导与清理
- **做法/验收**：`include`（复制 gitignore 文件）、`setupCommand`、`.worktreeinclude` 风格配置；完成/失败的 Worker 清理策略与孤立目录列表；对齐首轮文档 P1-5。

#### P1-5 Super Agent 派发与 Workbench 关系收口
- **做法**：评估把首次 `create_session` 及 Workbench 旧 WorkerPool 的通用会话操作改走 `MasterWorkerService`，保留兼容；文档登记。

### P2（只登记，按需排期）

- **P2-1 SSH 远端主从工作区**：`.wci/worktrees/devN` 会话与通知走 `WorkspaceStore` / 远端会话发现。
- **P2-2 空闲槽位回收/池化**：已完成 Worker 的会话回收与槽位复用策略；目录清理。
- **P2-3 任务队列优先级与同文件冲突串行化**。
- **P2-4 合并队列、冲突处理与 PR 集成**（`gh` 走 `C:\Program Files\GitHub CLI\gh.exe`）。
- **P2-5 端口/构建缓存共享**（`hash_port` / `copy-ignored` 思路）。
- **P2-6 旧 `worktree` 脚本面命名治理**：`HostToolBridge.Worktree` 现为工作区注册表操作（`HostToolBridge.cs:659-712`），评估改名 `workspace` 并保留兼容期。

## 6. 验收与取证计划

- **构建**：每个 P0 批次收尾跑 `pwsh -File build.ps1 -Dev -Fast`，要求 0 warning / 0 error。
- **零额度真实宿主取证**：`pwsh -File run.ps1 -Shot`（mock agent）加新增探针场景 `masterworker.p0-1` ~ `masterworker.p0-5`，每场景留存：截图、`*.tree.txt` 布局树、`master-worker.json`、`.wci/worktrees` 目录列表、发往 agent 的原始请求摘录（注入断言）、Master 转录中的完成通知原文、假飞书端点请求体与时间戳。
- **不写单元测试**（`AGENT.md` §5）：验收只以真实宿主 / 探针运行证据为准；无头取证触发不了的交互态只声明「样式已编译进产物」。
- **逐条对照用户原话**：
  - 「右键一个普通工作区菜单中可以将其转为特殊工作区」→ 右键菜单项 + `master-worker.json` + 工作区徽标（P0-1）；
  - 「首个session绑定到现有工作区目录，作为Master Session，第二个…dev0，第三个…dev1，依次类推」→ 槽位分配规则与探针断言（P0-1）；
  - 「目录不存在则直接创建（只创建目录）」→ `Directory.CreateDirectory` 行为断言（P0-1）与决策点 D-1；
  - 「首次发送会话时注入 Master/Worker 两段文本」→ 发送 payload 断言（P0-2）；
  - 「Master在工作区数量变化后的首个用户消息输入时会再次注入」→ 计数变更重注入断言（P0-2）；
  - 「提供MCP工具…创建 worker session、发送消息并处于监听状态、取消执行、删除」→ `chatacp-master` 工具清单与行为探针（P0-3/P0-4）；
  - 「Worker完成后通知Master」→ 通知注入原文与持久化探针（P0-4）；
  - 「不再设developer、reviewer等角色」→ 工具/代码中无 duty/Next 链（`rg -i "developer|reviewer"` 对新模块零命中）；
  - 首轮原话「每有一个任务完成可以及时通知到用户」→ P0-5 toast + 飞书卡片时间差实测。
- **全量 / aot-gate 仅在推送前按 `AGENT.md` §7 规则跑一次**。

## 7. 风险、边界与已确认决策

- **D-1（已确认）「只创建目录」与 git worktree**：用户确认只创建空目录，由 session 自行决定是否拉取仓库；P0 只做 `Directory.CreateDirectory`。P1 若再做 `git worktree add` 模式另开条目。
- **D-2（已确认）Master 数量 `x` 的口径**：取 `.wci/worktrees` 下现存 `dev*` 目录数（现算，含手工创建/删除的目录）。已按此口径实现并写入探针断言。
- **D-3（已确认）转换时已有会话**：转换不改写已有会话，转换后首个新会话成为 Master。
- **D-4（已确认）注入与界面**：会话流显示 agent 真实收到的消息（注入的身份文本随用户消息原样呈现），不得擅自隐蔽；对齐 ChatACP 消息注入不隐藏的现状。实现落点为 `SendTextWithResultAsync` 注入后将完整文本交给 `OnSendBegin` 作为 `UserRow` 文本显示，`ProbeLastAgentText` 与用户行一致由探针断言。
- **状态分裂风险**：Worker 会话 cwd 在 `.wci/worktrees/devN`，COAX 状态（TODO/记忆/设置/通知渠道）必须继续按工作区根解析；需在 P0-1 探针检查 `devN` 下不产生 `.wci` 状态文件。
- **通知重复**：Worker 完成通知与既有 `primary-turn` 飞书自动化可能对同一回合各发一次；P0-5 实现时定规则（倾向任务/Worker 会话不计入 `primary-turn` 或在卡片标明来源）。
- **会话回收/恢复**：现有空闲会话回收与工作区切换可能卸载 Worker 会话；槽位绑定落盘后按 `sessionAgentId/sessionLocalId` 恢复，失败要返回明确错误，不静默丢消息。
- **明确不做**：designer/developer/reviewer 等 duty、Next 链、workflow 编排、职责写门闩；自动合并/推送/删除非空目录；把机器路径暴露给用户主界面；单元测试。

## 8. 参考证据清单

- 首轮开源调研：Claude Code `https://code.claude.com/docs/en/worktrees`（2027-01-01 原文）；CodeAlta `desktop/third_party/codealta/src/CodeAlta.Agent/AgentSessionCreateOptions.cs:112-122`、`Runtime/AgentSessionFiles.cs:53-63`、`Runtime/AgentRuntime.cs:444-446`、`Runtime/AgentSession.cs:809-810`、`Runtime/AgentInstructionComposer.cs:88-90`、`src/CodeAlta.Core/Security/SensitivePathPolicy.cs:88-93`、`desktop/third_party/codealta/readme.md:84-85`；Grok `C:\Users\13021\.grok\docs\user-guide\17-sessions.md:374-388`、`05-configuration.md:449-458`；Vibe Kanban README；Uzi README；Worktrunk README。
- COAX 现状：`desktop/Coax.Desktop/Services/WorkspaceLauncher.cs`、`Services/WorkspaceHost.cs:10,28,31`、`ViewModels/WorkspaceState.cs:158,296`、`ViewModels/SessionController.cs:190-260,531,113,643,904`、`ViewModels/MainWindowViewModel.Agent.cs:1841-1900,1910-1960`、`ViewModels/MainWindowViewModel.Send.cs:579-590`、`Views/MainWindow.axaml:402-419`、`ViewModels/Sidebar/SidebarViewModel.cs:189-276`、`Services/GrokTranscriptLog.cs:12,209-212`、`Services/SessionDiscovery.cs`、`Services/HostToolBridge.cs:659-712`、`Services/McpBridge.cs:85,279,661-673`、`Services/McpToolSurface.cs`、`Services/WorkerPool.cs`、`Services/FeishuCard.cs`、`Services/Notifications/FeishuChannelStore.cs`、`.gitignore:2`。
- ChatACP 参考：`server/ChatACP.WorkerServer.Core/Workers/NotifyInbox.cs`（`WorkerCompletionNotice`、`INotifyInbox`/`NotifyInbox`）、`Workers/WorkerDuty.cs`（旧职责与 Next 链，作为反例）、`Workers/WorkerService.Notify.cs`、`Model/WorkersModel.cs`（`WorkerSlotStatus`、`WorkerNotifyMode`、`WorkersToolMode`）。
- 未验证项：见 §9.4；Claude Code 桌面端 UI、CodeAlta 桌面端 worktree 面板（仓库只含内核源码）、Vibe Kanban 内部清理实现细节仅 README 证据。

## 9. 实施记录（2027-01-01）

### 9.1 落地文件

| 层 | 文件 | 内容 |
|---|---|---|
| 主从配置与槽位 | `desktop/Coax.Desktop/Services/MasterWorker/MasterWorkerStore.cs` | `master-worker.json` 读写（`WorkspaceStore`）、`NormalizeRoot`（`Path.TrimEndingDirectorySeparator(Path.GetFullPath(...))`）、`SetEnabled`、`ReserveNewSlot` / `ReserveWorkerSlot`、槽位与会话互相查找/绑定/释放、`EnsureSlotDirectory`（只 `WorkspaceStore.CreateDirectory`）、`CountDevDirectories`（现算 `.wci/worktrees` 下 `dev*` 目录数，按名称 `dev` 前缀）、`TryMarkFirstPromptInjected`（按槽位绑定会话重置，新 Master 首条消息必注入）、`FindMasterSlotForHistory` / `MasterHistoryIds`、`ReconcileBindings`（新建会话前清理不属于当前存活会话的绑定：失联 Worker 槽位移除、Master 槽位清空，目录保留；编号不跨应用进程延续，新会话从 Master → dev0 重新开始）、`IsWorkerSessionCwd` / `IsWorkerSession`（按落盘槽位或磁盘 cwd 识别历史 Worker 会话） |
| 通知与等待 | `desktop/Coax.Desktop/Services/MasterWorker/MasterWorkerCoordinator.cs` | 每工作区 `notifications.jsonl` + `notifications.ack` + `wait.cursor`；`WorkerNotice`（seq/worker/sessionLocalId/sessionAgentId/status/success/summary/finishedAt/error）；`TakeAllPending` 消费待投通知并推进 ack；`WaitAsync` 独立游标长轮询（不推进 Master 注入 ack）；`worker_wait` 默认立即返回（`masterWorker.workerWaitImmediate` 缺省 `true`：有未读通知立即取一条，否则返回 `{ok:false,timeout:true,immediate:true}`；关闭后恢复长轮询） |
| 会话绑定 | `ViewModels/SessionRuntime.cs`、`ViewModels/SessionController.cs`、`Coax.Acp/GrokSession.cs`、`ViewModels/MainWindowViewModel.LeaderSessions.cs` | `SlotRole` / `SlotName` / `BoundDirectory` / `ExecutionCwd`；`GrokSessionOptions.WithCwd`；`CreateAsync` 支持绑定目录与不抢焦点创建；`LoadAsync` 与压缩摘要用 `ExecutionCwd`；关闭会话（活动工作区 `CloseSessionTabAsync` 与 leader 面板关闭非活动工作区）均释放槽位绑定 |
| 自动路由与会话生命周期 | `ViewModels/MainWindowViewModel.Agent.cs`、`MainWindowViewModel.Session.cs`、`MainWindowViewModel.History.cs` | 普通新建会话在启用主从模式时自动分配槽位（首个 Master，后续最小空闲 devN）、只建空目录、关闭标签释放槽位；历史重开按磁盘 cwd 识别 Worker 并回绑原槽位，避免复用活跃 Master 运行时 |
| 身份注入与通知注入 | `ViewModels/MainWindowViewModel.MasterWorker.cs`、`MainWindowViewModel.Send.cs` | `ApplyMasterWorkerInjection` 在每个 Master 会话首条真实用户消息前注入 Master 文本（不因前任 Master 注入过或数量未变而跳过），并在 `dev*` 目录数变化后下一条真实用户消息再注入；Worker 首次真实用户消息注入一次；注入后完整文本作为 `UserRow` 显示（D-4）；Worker 回合结束（完成/失败/取消）经 `OnMasterWorkerTurnEnded` 在 auto-continue 链尾生成通知、投递 Master 并推送用户侧 toast + 飞书卡片；Master 忙碌 / 有排队消息时通知保留 pending 不入队不提前 ack，回合结束或队列排空后送达，真正发送成功后推进 ack（Master 忙碌期间被关闭时通知留在收件箱）；Master 不存在时保留磁盘收件箱并在新 Master 就绪/回合结束时补投；Worker 回合不重复触发主回合自动化 turn 作业 |
| MCP 工具面 | `Services/McpBridge.cs`、`Services/McpPolicy.cs`、`Services/McpToolSurface.cs`、`Services/WorkspaceRuntime.cs`、`MainWindowViewModel.Runtime.cs`、`server/ChatACP.WorkerServer.Core/Local/LocalMcpTokens.cs` | 新增 `/mcp/master`（服务名 `chatacp-master`）；桌面 `McpBridge.CallerOf/TokenFor` 与 `Coax.AcpHost/McpRelay.Authorized` 共用 `LocalMcpTokens`（primary=`token`、worker=`SHA256(token+":worker")`、master=`SHA256(token+":master")`），修复真实 Master 经 HTTP 中继调用全部 401；仅主从工作区 Master 会话下发；6 工具 `worker_list / worker_create / worker_send / worker_wait / worker_cancel / worker_delete`；非 Master 调用返回 `MASTER_ONLY`，写工具在 `McpPolicy` 门控；`worker_create` 支持 `title?` / `prompt?`（带 prompt 立即发送并注入 Worker 身份；`agent?` 参数未提供）；`worker_send` 的 `timedOut` 按是否真的等到新通知判定，Worker 忙碌入队时等队列清空且回到空闲再取通知 |
| 会话发现 | `Services/SessionDiscovery.cs` | `ExpandCwds` 合并槽位目录与 `.wci/worktrees` 下现存/历史 `dev*` 目录；`FindSession` / `FindSessionDirectory` 跨槽位目录查找；历史列表仍聚合成一个工作区节点 |
| 侧栏与界面 | `ViewModels/Sidebar/WorkspaceRow.cs`、`SidebarViewModel.cs`、`MainWindowViewModel.cs`、`Views/MainWindow.axaml`、`Themes/Scoped.Sidebar.axaml`、`Services/CoaxPalette.cs` | 工作区行 `IsMasterWorker` 与 `MetaText · Master-Worker`、右键菜单 `Convert to Master-Worker workspace` / `Leave Master-Worker mode`、会话行 `SlotBadge`（`Master` / `dev0`…），Worker 空闲标签显示 `Listening`；主从视觉标记：`CoaxMw*` 主题色 token（`CoaxMwAccent/AccentFg/GroupBg/GroupBgActive/GroupBorder/WorkerBg/WorkerBorder/Text`，`BestContrastForeground`），展开侧栏整组紫色调底 + 描边 + 3px 左强调条 + 实心 `MW` 徽章（前景对比度 5.6），`Master` 槽位实底徽章、Worker 槽位描边淡底徽章；折叠 rail 的工作区按钮与字形、工作区行按钮与文件夹图标均直接挂 `.mw` 类（不靠父级后代选择器，避免类移除后子元素样式不刷新导致退出主从后图标仍紫色），退出主从后分组底/描边/强调条/徽章/行高亮/图标颜色/rail 全部复原 |
| 验证探针 | `Views/MainWindow.MasterWorkerProbe.cs`、`Views/MainWindow.SessionSwitchProbe.cs`、`Views/MainWindow.Evidence.cs`、`scripts/agent/probe.ps1`、`build.ps1` | 场景 `master-worker`（`COAX_PROBE_MASTER_WORKER=1`），28 条断言输出 `91-master-worker.probe.txt`、`probe.json`、5 组 PNG/布局树（`converted` / `master-injection` / `rail` / `slots` / `completed-notice`）与 JSON/JSONL 副本；`probe.ps1` 影子目录补编并复制 `Coax.AcpHost` 与 `Coax.MockAgent`；`build.ps1` Dev 模式补编 `Coax.AcpHost` 并输出路径 |
| 其他建会话入口 | `ViewModels/MainWindowViewModel.AgentRuntime.cs` | Super `create_session` 改走 `CreateSessionRuntimeAsync` 与 `SendTextWithResultAsync`，主从工作区内新建会话同样分配槽位并应用首次身份注入；TODO 自动驾驶会话创建仍走原入口（P1） |
| `worker_wait` 立即返回开关 | `ViewModels/MainWindowViewModel.MasterWorker.cs`、`MainWindowViewModel.Settings.cs`、`MainWindowViewModel.cs`、`Services/SettingsText.cs`、`ViewModels/SettingsUi.cs`、`Views/MainWindow.axaml`、`Services/McpBridge.cs` | 新增 `masterWorker.workerWaitImmediate`（`agents.json`，缺省 `true`）与设置页「Instant worker_wait」开关行；开启时 `worker_wait` 立即返回（已有未读通知立即取一条并推进 `wait.cursor`，没有则 `{ok:false,timeout:true,immediate:true}`），关闭时保留原长轮询与返回结构；宿主自动注入 Master 的 pending/ack 链路不受影响 |

### 9.2 验收结果（2027-01-01，含同日修复复核）

- 构建：`pwsh -File build.ps1 -Dev -Fast -NoKill` → 0 warning / 0 error；Dev 产物含 `Coax.Desktop.exe`、`Coax.MockAgent.exe`、`Coax.AgentHost.exe`、`Coax.AcpHost.exe`、`Coax.MailService.exe`（`AcpHostTransport` 在 Dev 模式按同级 `desktop/Coax.AcpHost/bin/Release/net11.0` 解析，路径存在）；影子构建 `probe.ps1 build -Force` 0 warning / 0 error。
- 真实宿主全量取证：`pwsh -File scripts/agent/probe.ps1 shot master-worker -NoBuild -Full` → `artifacts/probe/last/probe.json`：`total=29 passed=29 failed=0 incomplete=false`（耗时 89.7 s）。
- 真实 HTTP MCP 中继复核（MW2b）：`initialize` 返回 200 / `chatacp-master`、`notifications/initialized` 202、`tools/list` 200（6 工具）、primary / master / worker token 访问 `/mcp/tools` 均 200、primary 调 master 工具返回 `MASTER_ONLY`、坏 token 401、master token `tools/call worker_list` 200 且 `ok=true`。
- 断言覆盖：MW1 右键转换与持久化；MW1b 预置上次进程遗留的持久化槽位绑定（master/dev0/dev1/dev2，存活的当前会话为 0）后，首个新会话仍绑定 Master、旧 Worker 槽位被移除且新槽位从 dev0 重新分配；MW2 Master 绑定工作区根、徽标、`chatacp-master` 下发与鉴权；MW2 MCP 工具清单 6 项、非 Master `MASTER_ONLY`、坏 token 401；MW2b 真实 HTTP 中继（initialize / notifications / tools / tools/call / 各角色 token / 401）；MW3 Master 首条注入在 agent 文本、会话流用户行与轨迹标题可见；MW3b 普通新建会话自动路由 `dev0`（空目录）且关闭释放槽位；MW4 `worker_create` 后台建 Worker 不抢焦点、`Listening`、徽标 `dev0`；MW4c 侧栏视觉回读（分组底 `A41/A371F7`、描边 `A128/A371F7`、3px 左强调条、`MW` 实心徽章 `A255/A371F7` 前景 `#101216` 对比度 5.6、Master 实底/Worker 描边槽位徽章、工作区行 `.mw` 激活底 `A66/A371F7`、文件夹图标前景 `A255/A371F7`（普通工作区为 `A255/9AA1AD`）、普通组透明；折叠 rail 按钮底 `A41/A371F7`、描边 `A166/A371F7`、字形前景 `#B495EE`）；MW4b 自动路由 `dev1`（空目录）与 `worker_delete purge=true` 清理；MW5 Master 在数量变化后重注入、数量不变不重复注入；MW6 Worker 首个完整回合注入/执行/回 `listening`、完成通知注入 Master、toast、飞书卡片、jsonl/ack/摘要；MW7 `worker_wait` 独立游标、第二次完成 seq=2、默认立即返回（两个通知均即时取到、空队列即时返回 `{"ok":false,"timeout":true,"immediate":true}`）；MW7c 设置开关默认开启、切换 OFF 写盘并恢复长轮询（300 ms 期望耗时有等待且不返回 `immediate`）、切回 ON 写盘并恢复立即返回（以下为 2027-01-01 追加开关后的探针更新，全量 probe 待 Master 合并后验收）；MW7b Worker 忙碌时第二条消息入队、等待到队列清空且回 `listening` 才返回、`timedOut=false`；MW8 `worker_cancel` 取消运行中回合并通知（含飞书）；MW9 `[mock-stop:error]` 结算为 failed 并通知；MW10 `worker_create` 后 Master 计数 2、删除后 1、目录清理；MW11 历史会话发现/关闭/重开回绑 Worker 槽位；MW12 `purge=true` 非空拒绝 `PURGE_NOT_EMPTY`、默认删除保留目录；MW12b 保留的孤立 `dev0` 目录被新会话复用；MW12c 关闭 Master 后从历史重开按 `masterHistoryIds` 回到 Master 槽；MW12d Master 不存在时 Worker 完成通知落盘，模拟重启丢弃内存态后新建 Master 自动补投且 ack 对齐；MW12e 重启后新 Master 首条用户消息必带数量注入；MW12f Master 慢回合忙碌期间 Worker 完成通知已落盘但 ack 不提前推进（7→7），慢回合结束后送达 Master 并推进 ack（7→8）；MW12g `worker_create` 带 `prompt` 立即发送、首条 Worker 注入在用户行/agent 文本可见并回到 `listening`；MW13 退出主从模式后菜单复原、新会话无槽位；MW13b 视觉标记（含工作区行/图标前景回到普通工作区 `A255/9AA1AD`、rail）全部复原；MW90 清理还原。
- 证据文件（`artifacts/probe/last/`）：`91-master-worker-converted.png` / `.tree.txt` / `.master-worker.json`、`91-master-worker-master-injection.png` / `.tree.txt`、`91-master-worker-rail.png` / `.tree.txt`、`91-master-worker-slots.png` / `.tree.txt` / `.master-worker.json`、`91-master-worker-completed-notice.png` / `.tree.txt`、`91-master-worker-completed.notifications.jsonl`、`91-master-worker-final.master-worker.json`、`91-master-worker-final.notifications.jsonl`、`91-master-worker.probe.txt`、`probe.json`。
- 回归：`todo-bound` 探针在 Super `create_session` 接入槽位后 TB1–TB8 通过；TB9 失败为探针自身缺陷（`review3` 引用在 Super 确认后原地变为 Done，断言仍比较 `Review`；报告 `final=Done verifiedBy=agent bound='' paused=0` 实际状态正确），与本次改动无关。

### 9.3 与计划的差异

- 探针合并为单个 `master-worker` 场景（29 条断言含 MW99），未拆成 `masterworker.p0-1` ~ `p0-5` 五个场景。
- 槽位编号按当前存活会话重新开始（用户 2027-01-01 追加确认「不应该是持久化计数，第一个是 Master 第二个是 dev0」）：新建会话前 `ReconcileBindings` 清理失联绑定并移除失联 Worker 槽位（目录保留），应用重启后首批新会话从 Master → dev0 分配；关闭会话立即释放绑定，关闭 Master 后下一新会话回到 Master 槽，关闭的 Worker 槽位由后续新会话按最小空闲编号复用。
- `worker_create` 的 `agent?` 选参未实现（创建会话沿用当前默认 agent 预设）；`title?` / `prompt?` 已提供，其中带 `prompt` 已由 MW12g 验证。
- `worker_send` 成功响应中的上次错误字段名为 `lastError`（避免 `McpBridge` 以 `error` 字段判 `isError`）；`McpBridge` 同时将空字符串 `error` 视为无错误。
- 通知收件箱文件名 `notifications.jsonl`、ack 游标 `notifications.ack`、等待游标 `wait.cursor`，均在 `<workspace>/.wci/master-worker/`。
- Super `create_session` 已接入主从槽位与首次注入；TODO 自动驾驶会话创建未接入（P1）。
- P1/P2 未实施（见 `BACKLOG.md` §2.31）：批量/连续派发与 TODO 自动驾驶接入槽位、真实 `git worktree add` 模式、任务/Worker 面板、工作树环境引导与清理、Super `create_session` 批量放宽、SSH 远端等。

### 9.4 未验证项

- 远端 SSH 工作区上的主从模式（P2；路径与 `WorkspaceStore` 已按远端文件操作抽象，但未在 SSH 会话中实跑）。
- 无头探针未模拟真实鼠标右键点击菜单项，菜单文案与命令通过视图模型/产物断言，交互态只声明样式与绑定已编译进产物。
- 浅色主题下主从视觉 token 未单独回读（颜色由同一 `BestContrastForeground` 与 alpha token 派生，深色已回读对比度 5.6）。
- 真实大模型 agent（非 mock）在 Worker 空目录内自主 `git worktree`/拉取仓库的实际行为（按用户决策 D-1 由会话自行决定，不在探针范围）。

### 9.5 探针隔离（`--shot` 不改写真实工作区主从状态）

- **根因**：`--shot` 探针以仓库根为工作区并带 `--autorun`（如 `fold`），mock 会话走正常新建路径 `ResolveMasterWorkerSlotForSession`。当仓库根 `.wci/master-worker.json` 已启用主从模式时，`ReconcileBindings` 会清理「不属于当前进程存活会话」的绑定并移除真实 Worker 槽位，`ReserveNewSlot` / `BindSlotSession` 再把 mock 会话写成 Master 并追加 `masterHistoryIds`；关闭会话或回合结束还可能写槽位状态与 `notifications.jsonl` / ack。
- **修复**：`MasterWorkerStore` 在探针构建的探针运行（`--shot` 或 `COAX_PROBE_*`）启动时开启写保护 `EnableProbeGuard()`；`IsProbeProtected(workspace)` 对未登记工作区为 true，真实/外部工作区不参与槽位解析与绑定、不注入身份、不下发 `chatacp-master`、不产生完成通知；`SaveCore` 与 `MasterWorkerCoordinator` 的通知 / ack / wait.cursor 写入在受保护工作区直接跳过，`EnsureSlotDirectory` 不创建目录。仅 `master-worker` 探针对其 `%TEMP%\coax-mw-*` 临时工作区调用 `AllowProbeWorkspace` 放行；正常应用运行时 `IsProbeProtected` 恒为 false，`master-worker` 探针的临时工作区读写路径不变。
- **回归断言**：`master-worker` 探针新增 MW0：用未登记的临时工作区（种子内容模拟真实仓库已启用主从且绑定会话）执行 `ReserveNewSlot` / `SetEnabled` / `ReconcileBindings` / `UpdateMasterContextCount` / `UpdateSlotState`，断言 `IsProbeProtected` 为 true、分配返回 null、配置文件逐字节不变，同时 `master-worker` 临时工作区与当前探针工作区均受保护（`originalProtected=true`、`probeAllowed=true`）。
- **验证**：`fold` 快档在带真实 `.wci/master-worker.json` 副本的隔离工作区（`--cwd` 隔离临时目录）运行通过 `total=37 pass=37 fail=0`（232.6 s），运行前后配置 SHA256 一致（`6C6AFC80…`），`.wci/master-worker/` 通知目录与 `.wci/worktrees/` 未被创建；`master-worker` 探针 `total=31 pass=31 fail=0`（含 MW0，90.2 s）；真实仓库 `D:\SDK\COAX\.wci\master-worker.json` 测试前后与备份哈希一致（`6C6AFC80…`，mtime 未变）。

### 9.6 第一批优化：完成通知证据化与删除路径安全

- **变更证据（`Services/MasterWorker/WorkerEvidence.cs`、`WorkerNotice`、`MainWindowViewModel.MasterWorker.cs`）**：
  - `WorkerEvidenceCollector.CaptureAsync` 在后台（不占 UI 线程）只读采集 Worker 目录的 git 证据：`git status --porcelain=v1 --branch --untracked-files=all`（分支 + 工作树状态）、`git log -1 --format=%h%x09%s`（HEAD 与最近提交）、`git diff HEAD --numstat`（工作树增删统计，无 HEAD 时回退 `git diff --numstat`）、`git show -1 --numstat --format= HEAD`（最近提交的变更文件与增删统计）。总预算 1.5 s，git 子进程超时杀进程树；仅当 Worker 目录自身存在 `.git`（目录或 worktree 文件）才采集，否则立即降级 `available=false` + `error`（不拖慢通知、不误报父仓库状态）。
  - `WorkerNotice` 新增可为空的 `evidence` 对象（字段见 §4.5），`ToJson` 仅在存在时写入，`FromJson` 对旧通知（无 `evidence`）返回 null；`ToJson` 同时输出 `acceptanceHint`。
  - `OnMasterWorkerTurnEnded` 异步补全证据后在 UI 线程重新校验槽位 / `_deletingWorkers` / 启用状态，再执行原有的槽位状态更新、`Enqueue`、toast、Master 自动注入、`worker_wait` 与飞书推送；pending/ack、`wait.cursor`、自动注入与 `worker_wait` 立即返回语义均未改变。`BuildMasterNoticeText` 在摘要 / 错误后渲染「变更证据」块（最多列 10 个文件，超出注明数量）并追加「验收提示」。
  - 回归断言：MW6 验证非 git Worker 目录的降级证据（`变更证据: 不可用`、JSON `"evidence":{"available":false...}`、`acceptanceHint`、验收提示）；MW6b 用临时 git 仓库验证可用证据（branch / HEAD / lastCommit / 工作树 M+?? 文件 / numstat / diffstat / HEAD 提交文件统计）、文本渲染、JSON 往返、旧通知无 `evidence` 兼容、非 git 与缺失目录快速降级（0–数 ms，git 仓库采集约 0.27 s）。
- **删除路径安全（`MasterWorkerStore.TryResolveSafeWorkerDirectory` / `IsSafeWorkerDirectory`、`WorkerDeleteAsync`、`TryRemoveEmptySlotDirectoryAsync`）**：
  - 归一化 `slot.Directory`（拒绝 `..` 段）；候选路径必须严格位于 `<workspace>/.wci/worktrees` 子路径（不允许等于根或越出，大小写按平台比较）；从工作区根逐段检查 `.wci` / `worktrees` / 槽位路径，任一段为符号链接 / 重解析点（junction）或非目录即拒绝；巡检与 `purge` 删除循环均在删前重新校验，保持「`purge=true` 只删空目录」承诺。
  - 越界或不安全路径统一返回 `UNSAFE_WORKER_DIRECTORY`，不关闭会话、不移除槽位、不删除目录。回归断言 MW12h 构造三类恶意槽位（相对 `..` 逃逸、绝对路径越界、junction 指向外部空目录）调用 `worker_delete` / `purge=true`，断言全部拒绝、槽位与外部目标保持原样，并清理 junction。
- **验收**：`build.ps1 -Dev -Fast` 0 警告 / 0 错误；探针影子构建 0 警告 / 0 错误；`master-worker` 探针快档新增 MW6b / MW12h 后全部通过（`MW99 RESULT: PASS pass=32 fail=0`）。
