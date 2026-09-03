# COAX 面板第二轮成熟度差距分析与改进规格（对标 cindy / dsh / chatacp → Codex Desktop / Antigravity）

日期：2026-09-03。范围：`server/web`（Vue 3 SPA）+ `server/ChatACP.WorkerServer.Core`（服务端）+ `scripts/start-server.ps1`。
前置：`2026-09-02-coax-usability-gap.md`（P0/P1/P2 清单）、`2026-09-03-ui-maturity-pass.md`（D1–D16 已大部分实现）。

## 〇、本次 4 个遗漏项（用户点名）

1. 新建 Hub 无法选择模型；工作区应默认为无工作区且此时禁止发送；选择工作区后应立刻拉起 agent 并提供模型选择。
2. Session history 看不到任何历史会话。
3. 变更列表中点击「打开」会弹窗提示"已在编辑器中打开"，但实际并没有打开成功。
4. 仓库有修改后 start-server 脚本如何重新编译并启动。

## 一、遗漏项根因（调查结论）

### 1.1 新建 Hub 无模型选择、工作区默认非空、选择后不自动拉起

- `NewHubView.vue`：`state` 只有 `{agentName, workspaceId, prompt, error, busy}`，无 `modelId`；工作区默认 = 当前选中 worker/hub 的 workspaceId，否则第一个工作区（应为**无工作区**）；提交时 `createWorker` 不传 `modelId`（`CreateWorkerArgs` 无该字段）。
- `Modals.vue` 创建弹窗（拉起 Hub）：同样无模型选择；`submitCreate` 不传 `modelId`。
- 服务端 `ApiDispatcher.Create` 已支持 `modelId`（`Opt(a, "modelId")` → `WorkerService.Create(..., modelId, "panel", role)`），`WorkerSlot.PreferredModelId` 已存在——**只差前端接线**。
- 模型可用性为运行时：`AgentManager` 从 agent `session/init` 的 `models.availableModels` 解析 `WorkerModelInfo[]`（agents.json 无静态模型配置），因此**模型选择器必须在 worker 已创建（spawn 完成）后才能填充**。
- 对标（Codex Desktop / Antigravity / chatacp）：新建会话先选工作区 → 立即拉起 agent 进程 → 模型下拉实时可用（进程已初始化）。COAX 当前是"输入 prompt 一起提交"，缺中间态。

### 1.2 Session history 为空

> **2026-09-03 修订**：本节的"bridge `agent_sessions_list` 兜底 / 服务端自建本地历史索引"方案已废弃，最终按 ChatACP 磁盘历史主路径落地（`GrokSessionDisk`/`DshSessionDisk`），详见下方修订行与 P0-2。

- `workers.sessions.list` → `WorkerService.Api.ListSessions`（WorkerService.Api.cs:498）→ `sess.Manager.ListSessionsAsync`：
  - `AgentManager.ListSessionsAsync`（AgentManager.cs:298）分派：grok → `GrokSessionDisk.ListSessions`（读 `~/.grok/sessions/<urlencoded-cwd>/<id>/summary.json`，候选目录/全量回退/排序/100 每页 offset cursor）；`dsh` → `DshSessionDisk.ListSessions`（读 `~/.dsh/sessions/<group>/<id>/`，sidecar 优先 + zstd 首帧慢路径）；其他 agent 仅当能力位 `Capabilities.SessionList` 时走 ACP `session/list`（参数带 `cwd`，失败 try/catch 降级为空列表）。
  - 根因复盘：旧实现依赖不存在的 bridge 工具 `agent_sessions_list`（ChatACP host bridge 只有 read_file/write_file/run_terminal 等）→ 兜底恒失败；且 `session/list` RPC 漏传 `cwd`。两条均已修复。
- **服务端其实自己跟踪会话**：`WorkerSession`（WorkerService.cs:69）有 `LocalId/SessionId/Title/Busy/Status`，`Sessions(workerId)`（WorkerService.Api.cs:493）返回��前进程内会话——但 `workers.sessions` 是"进程内 tabs"，`workers.sessions.list` 是"历史"；历史由 agent 磁盘目录提供。
- 前端 `HistoryPopover.vue`：`onMounted → listSessions(cursor)`，服务端返回空 entries → "无匹配会话"。
- 对标（chatacp）：grok/dsh 会话历史来自 agent 自身磁盘索引；COAX 已移植该磁盘主路径（不再自建本地索引）。

### 1.3 打开文件假成功

- `store.ts openFile()`（store.ts:1535）：`toast(res?.path ? '已在编辑器打开：${res.path}' : '已请求打开：${path}', 'ok')` —— **无条件成功 toast**。
- 服务端 `OpenInEditorAsync`（ApiDispatcher.cs:528）：bridge 在线 → `{opened: bool, path}`；bridge 离线 → `{opened:false, path, text:true}`。
- 即：bridge 离线时前端仍弹"已在编辑器打开"，与实际不符。对标：诚实反馈（Codex/Antigravity 打开失败会明确提示 + 给路径/复制兜底）。

### 1.4 start-server 不重新编译

- `scripts/start-server.ps1`：只有 DLL 缺失或 `-Build` 才编译 server；从不编译 web（`npm run build`）、从不同步 wwwroot（`server/web/dist` → `server/ChatACP.WorkerServer/wwwroot`）；`-Restart` 只停+启，不重建。
- 对标（商业产品 dev loop）：源码变更 → 自动重编 server + web + 重启。仓库修改后用户期望一个命令完成"重新编译并启动"。

## 二、与遗漏项类似的全量差异（功能逻辑 × 视觉因素）

### A. 新建/启动链路（与 1.1 同类）

| # | 差异 | 现状 | 对标（cindy/dsh/chatacp / Codex） | 影响 |
|---|------|------|------|------|
| A1 | 工作区默认 | NewHubView 默认选中首个/已选工作区 | 新建会话默认无工作区，明示"先选目录" | 误发到错误目录 |
| A2 | 未选工作区禁止发送 | send 按钮 `:disabled="!workspaceId"`，但文字提示弱、textarea 可输入 | 无工作区时 composer 整区禁用 + 提示"先选择工作目录" | 明确性 |
| A3 | 选工作区即拉起 agent | 需填 prompt 一起提交 | 选目录 → 立即 spawn agent → 模型选择实时可用 | 启动链路断裂 |
| A4 | 模型选择 | 无 | Codex/Antigravity 会话内模型下拉 | 无法切换模型 |

### B. 会话历史（与 1.2 同类）

| # | 差异 | 现状 | 对标 | 影响 |
|---|------|------|------|------|
| B1 | 历史为空 | 依赖 agent 能力位/bridge | 移植 ChatACP 磁盘历史主路径（grok/dsh 读磁盘目录；其他 agent 走带 cwd 的 session/list RPC） | 已修复 |
| B2 | 会话标题 | `WorkerSession.Title` 从未赋值（grep 无赋值处） | 首条 user 消息截断做标题 | tabs/历史无标题 |
| B3 | 历史可点开 | `loadHistorySession` → `workers.sessions.load`（能力位门控） | 无能力位时本地快照重放 | 历史点开无效 |
| B4 | 空态引导 | "无匹配会话" | 空态建议（"发送第一条消息后出现在这里"） | 空态可解释性 |

### C. 宿主动作反馈（与 1.3 同类）

| # | 差异 | 现状 | 对标 | 影响 |
|---|------|------|------|------|
| C1 | open_file 假成功 | 无条件 ok toast | 按 `opened` 诚实反馈 + 复制路径兜底 | 信任度 |
| C2 | revert/diff 越界反馈 | revert 失败 toastError | 明确"越界/无基线"原因 | 可诊断性 |
| C3 | 导出失败 | exportSession toastError | 失败原因 + 路径 | 可诊断性 |

### D. 启动/构建（与 1.4 同类）

| # | 差异 | 现状 | 对标 | 影响 |
|---|------|------|------|------|
| D1 | 源码变更检测 | 无 | 自动重编 server+web | dev loop 断裂 |
| D2 | wwwroot 同步 | 手动 | build 后自动 sync dist → wwwroot | 面板不更新 |
| D3 | -Restart 语义 | 只停+启 | 停 → 检测变更 → 重建 → 启 | 重启不更新 |

### E. 其余已识别但本次不实现（记录在案）

- 会话删除/重命名（C6）、tab 拖拽（C7）、语音输入（C10）、workflow 编辑器增强（C11）——已有设计文档，后续轮次。

## 三、最终改进建议（全部实现）

### P0（本次 4 遗漏项修复）

1. **P0-1 新建 Hub 流程重做**
   - 工作区默认 `''`（无工作区）；无工作区时 composer 整区禁用态（文字+placeholder 提示"先选择工作目录"）。
   - 选择工作区 → 立即 `createWorker({role:'hub', modelId?})` 拉起 agent；拉起成功后从该 worker 的 `availableModels` 填充模型选择器。
   - `CreateWorkerArgs` 增加 `modelId?: string`；`NewHubView` 与 `Modals` 创建弹窗均提供模型选择（选项来自已创建 hub 的 availableModels，未拉起时隐藏/禁用并提示"拉起后可选择模型"）。
   - 发送门控：无工作区禁止发送（现有 disabled 保留 + 强提示）。
2. **P0-2 会话历史：移植 ChatACP 磁盘历史主路径（废弃本地索引方案）**
   - 服务端在会话首次收到 user 消息时设置 `sess.Title`（首条消息截断 ≤48 字符）。
   - 新增 `Acp/GrokSessionDisk.cs` 与 `Acp/DshSessionDisk.cs`（与 grokSessionDisk.ts / dshSessionDisk.ts 语义对齐）：grok 读 `~/.grok/sessions/<urlencoded-cwd>/<id>/summary.json`（候选目录、全量回退、updatedAt 降序、100/页 offset cursor、LoadCwd 解析）；dsh 读 `~/.dsh/sessions/<group>/<id>/`（sidecar mtime 新鲜优先 + zstd 首两帧慢路径）。
   - `AgentManager.ListSessionsAsync` 分派：grok/dsh → 磁盘；其他 agent → 能力位 `SessionList` 时走 ACP `session/list`（参数带 `cwd`，失败 try/catch 降级为空列表）。
   - `HistoryPopover` 空态文案：区分"真无历史"与"agent 不支持"。
3. **P0-3 open_file 诚实反馈**
   - `openFile()`：读取 `res.opened`；false 时 toast 失败（"宿主离线，无法在编辑器中打开"）+ 自动复制路径到剪贴板（提供可用路径）。
4. **P0-4 start-server 重编译重启**
   - 增加源码变更检测：server 源码（`server/**/*.cs`、`*.csproj`）或 web 源码（`server/web/src/**`）mtime 新于产物 → 自动 `dotnet build` + `npm run build` + 同步 `web/dist → wwwroot`。
   - `-Restart` 也执行检测（停 → 重建 → 启）；`-Build` 强制全量。

### P1（与遗漏项同类的低风险增量，一并实现）

5. **P1-1 NewHubView 未选工作区 UI 强化**：composer `disabled` 视觉态 + 空态文案（对标 A2）。
6. **P1-2 HistoryPopover 空态可解释**：`无历史会话`（agent 未提供 session/list，或真无）双态文案（对标 B4）。
7. **P1-3 exportSession / revertFile 失败原因增强**：错误信息带原因（保持 toastError，服务端已给 message）。

### 验收标准

- P0-1：打开新建 Hub → 默认无工作区、发送禁用；选择工作区 → 自动出现 agent 且模型下拉可选；选模型后发送生效。
- P0-2：与 echo agent 会话后，Session history 显示带标题的历史条目；grok/dsh 读磁盘历史可见，其他 agent 走带 cwd 的 session/list RPC。
- P0-3：bridge 离线时点击"打开" → 失败 toast + 路径复制到剪贴板，不再假成功。
- P0-4：修改任意 server/web 源码后执行 `start-server.ps1 -Restart` → 重新编译并启动，wwwroot 同步新产物。
- 全部：`dotnet build` / `dotnet test` / `tsc --noEmit` / `npm run build` 四绿。

## 四、实现清单（对应代码）

| # | 文件 | 改动 |
|---|------|------|
| P0-1a | `server/web/src/stores/store.ts` | `CreateWorkerArgs.modelId`；`createWorker` 透传；`openFile` 诚实反馈；`listSessions` 空态信息 |
| P0-1b | `server/web/src/components/NewHubView.vue` | 工作区默认空、选择即拉起、模型选择器、发送门控强化 |
| P0-1c | `server/web/src/components/Modals.vue` | 创建弹窗模型选择器（拉起后可选） |
| P0-2a | `server/ChatACP.WorkerServer.Core/Acp/AgentManager.cs` | `ListSessionsAsync` 分派：grok/dsh → 磁盘历史；其他 agent → 能力位门控 ACP `session/list`（带 `cwd`，失败降级空列表） |
| P0-2b | `server/ChatACP.WorkerServer.Core/Acp/GrokSessionDisk.cs` + `Acp/DshSessionDisk.cs` | 磁盘历史读取（grok summary.json / dsh sidecar+zstd 慢路径，对齐 ChatACP） |
| P0-2c | `server/web/src/components/HistoryPopover.vue` | 空态双态文案 |
| P0-4 | `scripts/start-server.ps1` | 源码变更检测 + web build + wwwroot sync + -Restart 语义 |
| P1-1 | `server/web/src/components/NewHubView.vue` | disabled 视觉态 |
| P1-2 | `server/web/src/components/HistoryPopover.vue` | 空态文案 |
