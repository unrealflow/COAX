# COAX — 独立 Worker Server（ChatACP Worker Server）

独立运行于 VS Code 之外的统一 Worker Server：ASP.NET Core（.NET 9）+ Vue 3。实现参考
ChatACP 项目（workerService / workflow / rhai 等逻辑移植），但**不依赖 VS Code 插件**。

- server 直接 spawn / 驱动 / 强杀各工作区的 ACP agent 进程（Windows Job Object 进程树隔离）。
- **Hub（托管 Primary）**：面板一键拉起专属 Primary 会话 agent——不进 duty 池、send 不注入任何提示词；其 workers MCP 派生 token 自动升级为 primary 语义（可编排 workflow），与 worker 完全隔离（伪造 worker token 仍被拒）。
- 浏览器打开纯网页 Worker 面板（Vue 3 SPA）——**完整 primary hub**：面板内直接添加/移除工作区（写入 `workspaces.json` 常驻）、创建/编排 worker 与 workflow。
- **主题包换肤**：加载 `~/.chatacp/theme-packs/` 下的 Codex-Dream-Skin 包格式（theme.json + theme.css + 背景图），与 ChatACP 资源共用，不依赖 VS Code 主题颜色。
- Worker / workflow 完成输出**注入回调用方 Agent**，双通道：
  - **CLI**（可选交付）：`chatacp-worker-cli`，调用方 Agent 经后台 terminal 任务 `notify wait` 取回 `[worker_complete]` 注入文本；
  - **HTTP**：`/api/notifications.wait|poll` 长轮询 / 轮询取回完成通知。

- 设计文档：`docs/design/2026-09-02-worker-server-dotnet-vue.md`
- 交接文档：`docs/design/2026-09-02-worker-server-handoff.md`
- 实现：`server/`（`ChatACP.WorkerServer` + `ChatACP.WorkerServer.Core` + `ChatACP.WorkerCli` + Tests + `web/` Vue SPA）

构建：`cd server && dotnet build`；测试：`dotnet test`；Vue 面板：`cd server/web && npm run build`。
运行：`dotnet run --project ChatACP.WorkerServer -- --port 8901`；面板打开 `http://127.0.0.1:8901/`。

## 一键启动

```powershell
# 启动（默认端口 8900；已在运行则直接打印地址并打开面板）
scripts\start-server.cmd                 # 双击 / cmd 入口
powershell -File scripts\start-server.ps1 -Port 8900

# 常用动作
powershell -File scripts\start-server.ps1 -Status   # 查看运行状态
powershell -File scripts\start-server.ps1 -Stop     # 停止实例
powershell -File scripts\start-server.ps1 -Restart  # 重启
powershell -File scripts\start-server.ps1 -Build    # 先构建再启动
```

脚本行为：

- 检测已有健康实例（读 `~/.chatacp/worker-server/runtime.json` 的 pid + `/health`）→ 已运行则跳过启动。
- DLL 缺失或 `-Build` 时自动 `dotnet build`；`wwwroot/index.html` 缺失时提示先构建 Vue 面板。
- 后台启动 server（日志写 `~/.chatacp/worker-server/server.log|server.err.log`），轮询 `/health` 就绪（60s 超时）。
- 打印带 `#token=` 的面板链接（浏览器打开即自动登录），CLI（`chatacp-worker-cli`）自动读同一 `runtime.json`。
