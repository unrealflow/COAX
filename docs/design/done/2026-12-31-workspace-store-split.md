# 工作区级存储统一与 Automation 拆分（2026-12-31）

在 SSH 远端模式基础上，把「属于工作区」的配置/状态统一收口到 `<workspace>/.wci/`，并让这些路径在 SSH 模式下
经远端工作区读写；用户级/环境级配置（凭据、Mail、通知渠道、全局 agents.json、AGENT.md）继续留本机。

## 存储位置

| 数据 | 新位置 | 说明 |
|---|---|---|
| 工作区列表 | 本机 `~/.chatacp/coax-workspaces.json`（本机）；SSH 目标 `coax-workspaces.ssh-<hash>.json` | 按环境分区，条目保存该环境路径 |
| TODO | `<ws>/.wci/todo/` | `TodoStore` 全部读写/锁/轮转走 `WorkspaceStore` |
| 记忆目录 | `<ws>/.wci/memory/`（`store.json`、`compactions.md`） | 旧 `.vscode/.wci/memory` 首次访问自动复制迁移，旧文件保留 |
| 会话置顶/归档 | `<ws>/.wci/session-flags.json` | 旧 `~/.chatacp/pinned-sessions.json` / `archived-sessions.json` 读取兼容 |
| 最近文件（QuickOpen） | `<ws>/.wci/quick-open.json` | 按工作区保存，不再写全局 `quick-open.json` |
| Agent 报告 | `<ws>/.wci/agent/reports/` | 写入与轮转走 `WorkspaceStore` |
| MCP 审计 | `<ws>/.wci/host/mcp-audit.jsonl` | 追加写走 `WorkspaceStore` |
| Worker 完成通知 | `<ws>/.wci/host/worker-notifications.jsonl` | Core `NotifyInbox` 经 `HostIo.AppendBytes` |
| 验证/任务日志 | `<ws>/.wci/validation/` | `TaskRunner` 读写/锁走 `WorkspaceStore`；`.vscode/tasks.json` 读取走 `WorkspaceStore` |
| Orchestrator 计划 | `<ws>/.wci/orchestrator/<planId>/` | 读写/清理走 `WorkspaceStore` |
| 工作流库（workspace 根） | `<ws>/.wci/workflows/` | `WorkflowLibrary` 经 `HostIo`（列表/读/写/改名/删除） |
| Automation 工作区任务 | `<ws>/.wci/automation/jobs.json` | 文件内 `workspace` 为空时按所在工作区补齐 |
| Automation 全局/特殊任务 | 本机 `~/.chatacp/cron.json` | 仅 `@super` / `@all` / `@control` / 空工作区；工作区任务写盘时从全局文件移除 |

`WorkspaceStore`（`desktop/Coax.Desktop/Services/WorkspaceStore.cs`）统一提供读写/原子替换/追加/列举/统计/锁/隔离/指纹：
本机走 `AtomicFile` + 本地 IO，SSH 模式走远端主机新操作（`fs.append`、原子 `fs.write`、带长度/时间戳的 `fs.list`、
`fs.latest` 目录树最新 mtime）。远端无跨进程锁，`Acquire` 退化为进程内按路径互斥。

## Automation 拆分与迁移

- 读：合并全局 `cron.json` 与各候选工作区（当前驻留工作区 + 本环境工作区列表 + 已知路径 + 全局/内存中出现的工作区）
  的 `.wci/automation/jobs.json`；同名键以工作区文件为准。
- 写：按作业归属分文件写入，各自维护 `rev` 与合并逻辑；全局写入失败或工作区写入失败时保留未迁移兜底条目，不丢任务。
- 迁移：首次加载时若全局文件里仍有具体工作区路径的作业且该工作区可访问，自动写回各工作区文件并从全局文件移除。
- 推送渠道、模型、Mail 凭据仍只在本机 `~/.chatacp`，工作区文件只存渠道名/ID，不落密钥。

## 验证（临时控制台探针，未入库）

- 远端（`13021@127.0.0.1:2222`）：`WorkspaceStore` 读/写/追加/列举/锁、`fs.latest` 指纹、`TodoStore` 增删/事件/租约、
  记忆旧目录迁移、`WorkflowLibrary` 经 `HostIo` 写/扫/读/改名/删除、`QuickOpenService` 落盘、会话置顶/归档、
  `WorkspaceLauncher` 生成 `coax-workspaces.ssh-<hash>.json` 并能登记远端路径、Automation 工作区任务落远端
  `.wci/automation/jobs.json` 且不进全局文件、`@super/@all/@control` 留全局文件、合并视图 4 条、删除同步移除——全部通过。
- 本机模式同样跑通上述存储与 Automation 拆分（`cron.json` 中不出现工作区任务，`coax-workspaces.json` 不变）。
- `pwsh -File build.ps1 -Dev -Fast -NoKill`：0 warning / 0 error。

## 保留与限制

- Automation 的脚本/任务/验证命令执行仍沿用本机执行路径（按用户此前决定「执行留在本机」）；其定义与状态已按工作区存放，
  远端工作区下执行若需真正在远端落地，后续可把 `TaskRunner`/`CronPrecheck` 接到远端主机执行。
- `.vscode/.wci/memory` 旧目录按读取兼容保留，未删除旧文件。
