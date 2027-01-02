# 分模块代码精简研究与高置信安全削减（2027-01-02）

## 口径

基线 `3ee3ef0`；受跟踪代码（`.cs/.axaml/.xaml/.ps1/.mjs/.js`，排除 `docs/`、`artifacts/`、
`third_party/`、`thirdparty/`、`bin/`、`obj/`）共 660 文件、**259,635 物理行**。
用户目标为在不破坏功能、效果、性能的前提下全仓物理行减半（目标约 129,818 行）。

三路并行只读研究（dev0 Services、dev1 ViewModels/Controls/Themes、dev2 Views/server/其他工程）结论：
可证明安全的结构性削减量约为 1.3–1.4 万行（约 5%），距离 50% 尚需删除功能/验证资产或压缩源码排版，
均属需产品确认的范围。用户授权先行实施高可行、可确认零行为/零性能风险的项目。

## 已落地削减

| 提交 | 内容 | 口径内净减 |
|---|---|---:|
| `fed9baf` | 删除 `server/ChatACP.WorkerServer.Core` 不可达簇（`Workers/WorkerService*.cs` 24 文件、12 个关联文件如 `AgentManager`/`DshSessionDisk`/`TerminalManager`、`server/thirdparty/mcp` 3 个脚本）与 `MainWindowViewModel` 私有死方法 `OpenWorkspaceInNewWindow`，并清理 `Interfaces.cs`/`WorkersModel.cs`/`CoreJsonContext.cs` 中仅服务已删簇的契约/DTO | 9,035（另 `thirdparty/mcp` 1,820 行不在口径内） |
| `851883e` + `acc179e` | Services 删除全仓零引用私有/internal 成员、死命令、测试缝与两个零引用类文件（`AgentInstructions`、`SynchronousUiDispatcher`），收敛纯静态重复辅助（`JsonRpc`、`ReadOnlyStream`、JSON 投影/日志目录/PATH 查找等）；发现并恢复被 `COAX_PROBE` 探针引用的 `PtyHostClient.HostFaultsForTest` 及配套计数 | 744（原 748，恢复 4 行） |
| `dadd86a` | ViewModels/Controls 删除 A1 `RowSnapshot` 序列化链路（`RowSnapshot.cs`、`RowSnapshotJson.cs` 及 `Rows.cs` 中 12 处零调用 `Snapshot()` 重写，257 行）、A2 零引用成员/测试钩子/死命令（597 行）、A6 零引用控件壳 `MathView`/`MermaidView`（189 行，保留 `MathParser`/`MermaidParser` 等被 `MarkdownView` 复用的解析代码） | 1,043 |
| **合计** | 120 文件变更（含文档），口径内物理行 **259,635 → 248,813（-10,822，约 -4.17%）** | **10,822** |

过程说明：`build.ps1 -Dev -Fast` 不编译 `#if COAX_PROBE` 探针文件，`acc179e` 修复了首轮只在普通构建下验证
导致的探针构建失败；后续验收同时执行普通构建与 `probe.ps1 build -Force`。

## 未实施（留待产品决策或后续批次）

- Services：旧数据兼容迁移（`MemoryStore`、旧 `store.json`/会话归档/终端恢复等）、`R06` 语义差异统一、公开 API 待核实项。
- ViewModels/Controls/Themes：A3 旧自动化面板子系统（约 220–250 行）、A4 未用样式（248 行，涉及探针样式清单）、
  A5 未用图标资源（18 行，生成脚本未知）、A7 旧 CLI 兼容入口（22 行）、B1 Scoped 样式共享（1,190–2,380 行，需逐页视觉对比）、
  B2–B10 重复收敛、C1/C2 空行与注释裁剪。
- Views/server/其他：server 公开零引用 API、探针 helper 重构、旧终端渲染路径 `LegacyTerminalPanel`（约 1,186 行）、
  Views 探针专用文件（30,571 行）、Spike 工程（9,293 行）、MockAgent（2,097 行）——均涉及功能/验证取舍，本轮不动。

## 验证

- `pwsh -NoProfile -File scripts/agent/probe.ps1 build -Force`：0 警告 / 0 错误（Desktop、AcpHost、AgentHost、MailService、MockAgent）。
- `dotnet build desktop/Coax.slnx -c Debug`：10 个项目全部 0 警告 / 0 错误（含 Coax.Spike）。
- 快探针（`-NoBuild`，均产出 `probe.json`）：
  - `md-cards` 5/5、`filetree` 12/12、`selection` 2/2、`source-control` 13/13、`master-worker` 53/53；
  - `fold` 36/37：唯一失败 `thought.end.chase round=1`（`已渲染帧=0px 每帧布局=NaNpx`）为仓库文档已登记的既有偶发
    （`docs/design/README.md`、`2026-12-24-session-parity-followups-todo.md`）；
  - `ui-surface` 30/31：唯一失败 `settings card=False size=820x560` 为本机文字缩放环境的既有现象
    （`docs/design/2027-01-01-skill-driven-visual-polish.md:103` 已登记，与本次改动无关）。
  - 合计 151/153 通过，2 项为既有已知问题。
- `Coax.Spike`（Debug）：`vm` PASS、`fold` PASS、`transcript` PASS。
- 未验证：全量 `probe.ps1 shot all -Full`、全量 22 个 Spike 场景（含 527 s 的 `r2`）、AOT 门禁与跨主机 SSH；
  本轮未推送远端。
