# docs/design 索引

> 最后整理：2026-12-21。目录按状态划分，123 篇文档：待实现 1 篇、已完成 102 篇、废弃 20 篇。
> 归档移动以原文件搬移为主；近两轮整改允许在归档稿上补充验收结论与状态，具体差异以 git 为准。正文内的相对引用按移动前的同级路径理解，跨文档查找以本索引为准。

## 1. 目录与状态

| 目录 | 状态 | 含义 | 篇数 |
|---|---|---|---|
| `todo/` | 待实现 | 方案已定、代码未落地 | 1 |
| `done/` | 已完成 | 实现或验收已结束，正文留档；标「参考」的文档仍用于日常回归 | 102 |
| `deprecated/` | 废弃 | 目标代码已删除、路线被后续方案取代，或长期未开工按规则丢弃 | 20 |

本目录另有：

- `BACKLOG.md`：待实现总账（折叠对标 P0–P2、文件引用 / Grok 工具结果 / 回合快照、折叠态时序、终端后续期 N1–N6、dsh 0.3.0 对齐、验收缺口、明确不做）。
- `README.md`：本索引。

## 2. 待实现（1）

| 文件 | 结论 | 备注 |
|---|---|---|
| `todo/2026-12-18-cross-domain-architecture-review.md` | COAX 跨领域架构评审与缺陷排查：对照 Web / 桌面 / 小程序 / 游戏 / 终端 / Agent 经验审视已有设计，给出 9 类架构调整建议、UI 布局 / 设计 / 用户理解 / 易用性专栏（X-01…X-15）、91 条缺陷清单（P0 5 / P1 44 / P2 42）、只针对已有功能的 B0–B4 路线图 | B0 已实施（2026-12-18；单测 792 例全绿，superagent / automation-super 探针通过，其余探针 / Spike 待运行）；B1-A 已实施并通过复审整改 b1a-fix-2（B1-1、B1-2 与 B0 放宽项收口；desktop 851 例 / server 634 例单测全绿，`ui-surface` / `automation-super` / `superagent` / `filetree` fast 探针全绿）；B1-B（B1-3、B1-5 与前批残留 P2 收口）已实施（2026-12-19；desktop 924 例 / server 634 例单测全绿，同一组 fast 探针全绿）；B1-C（B1-4 P-02…P-06、`Agents` 只读缓存与残留 P2-1…P2-11 收口）已实施并通过复审整改 b1c-fix-2（2026-12-19；desktop 973 例 / server 641 例单测全绿，同一组 fast 探针全绿）；B2-A（B2-1、B2-2：C-01…C-04）已实施并通过复审整改 b2a-fix-2（2026-12-19；desktop 994 例 / server 643 例单测全绿，`superagent` / `automation-super` fast 探针全绿）；B2-B（B2-3、B2-4：C-05…C-07、T-01…T-03）已实施（2026-12-19；desktop 1020 例 / server 643 例单测全绿，`fold` 36/36 与 `terminal-soak` fast 探针全绿）；B2-C1（B2-5、B2-6：C-08…C-10、C-18…C-22 与 `RowMemoryTests` 测量稳定化）已实施并通过复审整改 b2c1-fix-3（2026-12-19；desktop 1043 例 / server 643 例单测全绿，`superagent` 20/20 与 `automation-super` 7/7 fast 探针全绿）；B2-C2（B2-7：C-23…C-25 与前批残留 P2 收口）已实施并通过复审整改 b2c2-fix-2（2026-12-19；desktop 1067 例 / server 643 例单测全绿，`superagent` 20/20、`automation-super` 7/7 与 `sessions` 10/10 fast 探针全绿）；B2-D（B2-8：X-03、X-04、X-06 与前批残留 P2-3 小修、`RowMemoryTests` 偶发登记）已实施并通过复审整改 b2d-fix-2（2026-12-19；desktop 1090 例 / server 643 例（未重跑）单测全绿，`ui-surface` 28/28、`keys` 4/4、`automation-super` 7/7 fast 探针全绿；Tab 遍历 / 读屏 / `r` 无目标 toast / 真实宿主交互待实现）；B3-A（B3-1…B3-4：C-11、C-12、C-14、C-15、T-04、T-05(a)、S-16 与 B1 持久化回归复核）已实施并通过复审整改 b3a-fix-2（2026-12-19；b3a-fix-2 补 C-15 恢复成功 / 建会话失败释放点、C-14 流式超时口径与超时诊断、C-12 闸门拆解收尾与写循环取消用例；desktop 1156 例 / server 650 例单测全绿，`terminal-pages` 1/1、`superagent` 20/20、`automation-super` 7/7 fast 探针 exit 0；T-05 宿主级重启待用户确认；`fold -Full` / `terminal-soak` / Spike / AOT / 真实宿主交互待实现）；B3-B（B3-5：C-26、C-27、C-28 与 B3-A 残留 P2 收口）已实施并通过复审整改 b3b-fix-2（2026-12-19；b3b-fix-2 取消 Background 同 source 跨生产者合并、补超限丢弃回调与刷新门闩复位、压缩不支持终态；desktop 1183 例 / server 650 例单测全绿，`superagent` 20/20、`automation-super` 7/7、`sessions` 10/10 fast 探针 exit 0；其他探针 / Spike / AOT / 真实宿主交互待实现）；B3-C1（B3-6 前半：U-07、U-08、U-09 与 `RowMemoryTests` 稳定化、B3-B 残留小项）已实施并通过复审整改 b3c1-fix-2（2026-12-19；b3c1-fix-2 自选选区补稳定标识与重建复位、文档测试缝 / 行号订正；desktop 1183 → 1200 例 / server 650 例（未触及，未重跑）单测全绿，`selection` / `md-cards` / `superagent` fast 探针 exit 0；`fold -Full` / `terminal-soak` / 其余探针 / Spike / AOT / 真实宿主交互待实现）；B3-C2（B3-6 后半：U-10、U-11、U-12）已实施并通过复审整改 b3c2-fix-2（2026-12-19；b3c2-fix-2 流式追加保留交互状态并只丢弃失效悬停 / 抓条引用、追加分支清 `_visibleButtons`、`CreateHandCursor` 补诊断兜底与 `ButtonLayouts` 约束注释；desktop 单测 1216 例（连续两次全绿）/ server 单测 650 例（未触及，未重跑）全绿，`md-cards` / `selection` / `superagent` fast 探针 exit 0，另 `ui-surface` 28/28、`a11y` 2/2、`fold` 36/36、`keys` 4/4；`fold -Full` / `terminal-soak` / 其余探针 / Spike / AOT / 真实宿主交互待实现）；B3-D1（B3-7 前半：U-13、U-14、U-15、U-16、U-17 与 B3-C2 文档收口）已实施（2026-12-19；desktop 单测 1246 例（连续两次全绿）/ server 单测 650 例（未触及，未重跑）全绿，`md-cards` 5/5、`selection` 2/2、`a11y` 2/2 fast 探针 exit 0；`fold -Full` / `terminal-soak` / 其余探针 / Spike / AOT / 真实宿主交互待实现），B3-D2（B3-7 后半：U-18、U-19、U-20 与 B3-D1 残留 P2 收口）已实施（2026-12-20；复审整改 b3d2-fix-2 后 desktop 单测 1267 例、foldfix-1 修 `RowHeightCache.Record` 当前块前缀更新后 1269 例（连续两次全绿）/ server 单测 650 例（未触及，未重跑）全绿，`fold` / `md-cards` / `selection` / `superagent` / `a11y` fast 探针 exit 0；`fold -Full` / `terminal-soak` / 其余探针 / Spike / AOT / 真实宿主交互待实现），B3-8（X-01、X-02、X-05、X-07、X-08、X-14、X-15）已实施并通过复审整改 b3e-fix-2（2026-12-20；`NavEntry` 单一导航清单、术语与空态文案统一、ToolTip / 无障碍名与左栏过滤、上下文用量键盘可达（Enter / Space）与复制 / Esc 归焦、`CoaxLoadingWorkspaceText` 与通用空态建议、诊断节默认折叠与归因门控；b3e-fix-2 修进入 Super 后入口未读角标清零（P1-1）、补 Space 与未读角标探针断言、X-05 `.exe` 扫描白名单、工具说明 / 注释去旧称、X-15 文档订正；desktop 1269 → 1280 例（两次全量各 1 例既有偶发失败，单独重跑通过）→ b3e-fix-2 后 1281 例（首轮 1 例既有偶发失败，单独重跑通过后连续两次全量全绿；阈值与断言未改）/ server 650 例（未触及，未重跑）单测全绿，`ui-surface` 29/29、`a11y` 2/2、`keys` 4/4、`todo` 7/7、`automation-super` 7/7、`filetree` 12/12、`superagent` 21/21、`context-panel` 12/12 fast 探针 exit 0，`ui-surface -Full` 29/29 重跑留证 `artifacts/probe/b3-8-ui-surface`；`fold -Full` / `terminal-soak` / Spike / AOT（阶段产物已发布，启动耗时对照待运行验证）/ 真实宿主交互待实现）；B4-A（B4-1：U-01、U-02；B4-4：C-13、U-04 与 B3-8 残留 P2 收口）已实施（2026-12-20；`COAX_PROBE` 条件编译隔离 38 个探针文件 + 非探针构建移除 `ProbeSummary.cs` / `CardProbes.cs`、拆出 `MainWindowViewModel.Runtime.cs`、`Program.cs` 34 条声明式参数表与 `--`、`ScheduleExit` 静态定时器、C-13 订阅 / 定时器 / CTS 收口、`UiEventHandler` + 生产 `async void` 全量 try/catch、`SuperagentTools.cs` 术语统一；desktop 单测 1280 → 1302 例连续两次全绿（b4a-fix-3 后 1303 例连续两次全绿），fast 探针 `superagent` 21/21、`automation-super` 7/7、`ui-surface` 29/29、`fold` 36/36 exit 0，生产 DLL 无探针类型；b4a-fix-2 修 `run.ps1 -Shot` 探针链路（自动构建 / 运行探针产物 exit 0，非探针产物与生产 `--shot` 退出码 2 快速失败）、`AutomationService` 跳过文案统一「主回合」、`TerminalParityProbe.cs` 行尾归一、C-13 测试去固定等待；b4a-fix-3 修 `Coax.Spike` `terminal-control-parity` 走探针影子产物（实跑产出 `parity.txt` 17 PASS / 2 FAIL / 4 N/A，2 项耗时预算断言在本机未过）、`ApplyFilter` / `QueueCrossWorkspaceSearch` 外层 catch 与源码扫描收紧、非 `--shot*` 取证开关范围残余登记、§1.1 行数回填（150,031）；未触及 server，server 单测未重跑；AOT 对照 / 其余探针 / Spike / 真实宿主交互待实现）；B4-B（B4-7：X-09~X-13）已实施（2026-12-21；焦点环、主树名称补全与六视图稳定 `AutomationId`、字号与色值令牌、`noMotion` 覆盖空态动画 / `StartupVeil`；desktop 单测 1303 → 1308 例连续两次全绿，fast 探针 `a11y` 6/6、`keys` 4/4、`md-cards` 5/5、`selection` 2/2、`superagent` 21/21、`fold` 36/36 exit 0，`ui-surface -Full` 29/29 留证 `artifacts/probe/b4-b-ui-surface`；真实宿主 Tab / 读屏 / 关闭动效截图 / X-12 像素对照 / AOT 待实现）；B4-C（B4-5：U-03、U-05、U-06；B4-6：§3.9 契约一致性）已实施（2026-12-21；U-03 面板 / 行 / Markdown 标题 peer 与受控播报，U-05 `MemoryPolicy` / `MemoryGuardHost` / `COAX_MEM_DIAG` 诊断守卫 / `Stop()`，U-06 `MainWindow.axaml` 拆出 3 个资源 / 样式文件与 6 个 C# 文件各拆 2 个辅助文件，B4-6 新增 `CrossStackContractTests` 4 例与 server 读路径现状钉住例；desktop 单测 1308 → 1321 例连续两次全绿，server 单测 651 例全绿，fast 探针 `ui-surface` 30/30（`-Full` 留证 `artifacts/probe/b4-c-final-ui`）、`a11y` 8/8、`keys` 4/4、`md-cards` 5/5、`selection` 2/2、`superagent` 21/21、`fold` 36/36 exit 0；真实读屏 / 内存峰值读数 / 像素级对照 / AOT 待实现），B4-D（B4-2：§3.2 组合根与依赖注入；B4-3：§3.3 会话与连接状态机拆分）已实施（2026-12-21；desktop 单测 1321 → 1334 例连续两次全绿，server 单测 651 例全绿，fast 探针 `ui-surface` 30/30、`a11y` 8/8、`keys` 4/4、`md-cards` 5/5、`selection` 2/2、`superagent` 21/21、`fold` 36/36、`todo` 7/7、`filetree` 12/12 exit 0，`ui-surface -Full` 30/30 留证 `artifacts/probe/b4-d-ui-surface-full`；B4-D 复审整改 b4d-fix-2（2026-12-21）闭环 P1-1（关闭顺序改为 `sessions → acp-host`）、P2-1（`SetCurrent` 替换前停旧计时器）与 P2-2（锚点订正），desktop 单测 1338 例连续两次全绿 / server 单测 651 例全绿，9 个 fast 探针与 `ui-surface -Full` 30/30 留证 `artifacts/probe/b4d-fix2-ui-surface-full`；B4 路线图条目全部实施；polish-fix-1 全路线图收口（2026-12-21）：残留 P2 逐条处置、文档计数 / 状态 / 锚点同步，desktop 单测 1345 例连续两次全绿 / server 单测 651 例全绿，11 项探针全绿、AOT 阶段产物 82.8 MiB ≤ 160 MiB，记录见评审文档 §7 第 2 / 4 / 6 条；polish-fix-2 终审整改（2026-12-21）：8 条 P2 闭环，desktop 单测 1346 例连续两次全绿 / server 单测 651 例全绿，11 项探针与 `ui-surface -Full` 30/30 全绿（留证 `artifacts/probe/polish-fix2-ui-surface-full`），记录见评审文档 §7 第 6 条；polish-fix-3 终审整改（2026-12-21）：3 条 P2 闭环（a11y 读数订正 / 最终 DLL 核对 / 最终树重发 AOT 阶段产物），desktop 单测 1346 例连续两次全绿 / server 单测 651 例全绿，11 项探针与 `ui-surface -Full` 30/30 全绿（留证 `artifacts/probe/polish-fix3-ui-surface-full`），记录见评审文档 §7 第 6 条；polish2-fix-1 收口后置轮（2026-12-21）：重连 / 宿主恢复测试等待对齐生产 60 s 预算（65 s），仅调等待不改断言，desktop 单测 1346 例连续两次全绿，记录见评审文档 §7 第 6 条与文末「收口后置轮」；polish4-fix-1 收口后置轮（2026-12-21）：`SessionControllerDiagTests` 分配采样观测改 20 轮有界轮询（断言与公式未改），desktop 单测 1346 例连续两次全绿，记录见评审文档 §7 第 6 条与文末「收口后置轮」；放宽项与未验证项见 §3.2 / §3.3 / §7） |

内存架构（`done/2026-12-12-memory-architecture-todo.md`）的剩余优化项按该文 §11 的归档裁决转 `BACKLOG.md` §2.13 跟踪。

其余证据缺口与暂缓项见 `BACKLOG.md` §2.5 / §3。

> row-memory 三份文档正文保留 `D:\SDK\COAX-dev2` / `TestSpace/rowmem` 出处，仅作来源记录；`TestSpace` 为 gitignored 临时项目，相关产物不在 main。

## 3. 已完成（103）

| 文件 | 结论 | 备注 |
|---|---|---|
| `done/2026-12-22-vendor-log-classification-and-session-info-wire-prefix.md` | vendor 日志标红与上下文窗口线名：vendor / permission 不再按类别标红，vendor 协议通知降为 debug，真实失败归 error；ACP 扩展方法补前导下划线（`_x.ai/session/info` 等） | 真实 grok 1.0.116 探测：`x.ai/session/info` 回 -32601 / `_x.ai/session/info` 返回 400k；`update_mcp_servers` 同样；build 0/0；单测 23/23；mock `context-window` 探针 ok=True |
| `done/2026-12-22-turn-history-delta-snapshot.md` | 大仓库发送卡住根治：影子仓库只跟踪真实 git status 报告有变更的文本文件，干净仓库影子索引为空；写前内容与差异按 meta 的 gitHead / statuses 三方合并，恢复只改写差异路径并跳过 skipped；清理后 HEAD 回到 unborn，复用提交前校验存在性；删除全部旧影子仓库，不保留旧版兼容 | 实测真实 status 1.7 s / 110 B / 2 条（旧影子 status 12.8 s / 20 MB / 216k 条）；影子树首轮 2 个文件、回合后 3 个，objects 86 KB；`TurnHistoryServiceTests` 25/25；build 0/0；bugfix mock 回合产出 base/end 与 meta；真机 `-Live` 未验 |
| `done/2026-12-21-user-bubble-shrink-no-fold.md` | 用户消息气泡按内容收缩、去掉 3 行自动折叠：`MarkdownView.ShrinkToContent` 在全部块为单行段落时报告固有文本宽；`UserRow` 改回完整 Markdown 渲染，对齐 ChatACP `UserRow`；删除 `UserRow` 折叠状态、`promptPreview` / `promptFold` 样式、`PromptColumns` / `HeadVisual` / `VisualLineCount` 及相关测试与持久化 / 全折叠分支 | `build.ps1 -Dev -Fast` 0/0；`MarkdownViewShrinkTests` 7/7；desktop 分批单测 1358 通过 + 1 例既有无关失败（`B2cLifecycleAuditTests`，`MainWindow.Evidence.cs:2773`）；server 全量 649/649；`fold` 探针 36/36（`70b-user-prompt bubble=161x67 markdownVisible=True shrink=True foldButtons=0`，留证 `artifacts/probe/user-bubble-20261221`）；超长单行观感未单独目视 |
| `done/2026-12-18-grok-leader-close-unused-sessions.md` | Grok leader 未使用会话关闭：关闭页签、重启、回收、失败回滚、退出时向 leader 发 `session/close` 回收 resident actor 与 MCP 子进程；以 claim 文件判定属主，被接管与保留旧页签的新会话不关闭 | 已完成（2026-12-18 归档）：`build.ps1 -Dev -Fast` 0/0；定向单测 23 通过（`CanClose` / `CloseSessionAsync` 线缆桩）；Spike r3 `R3-LEADER-CLOSE-*` 全部 PASS；真机矩阵与 §5.6 P2 孤儿清扫待补（BACKLOG §2.17 / §3） |
| `done/2026-12-17-style-frame-attribution-todo.md` | 样式帧归因与 Avalonia「按类延迟附加」补丁：整份 55.8 MB 档案重放基线 725 → 默认软件光栅 299（IL）/ 268（AOT）、GPU 可选 435 MB；补丁以本地包 `12.1.4.1` 接入 IL 与 AOT | 已完成（2026-12-18 归档）：`StyleSettings.DeferClassOnlyStyles` 默认关闭、Coax 显式开启；Avalonia.Base 单测 3,108 / 0；fold 36/36、diff-5k 3/3、selection 2/2；md-cards 探针 4/5（直接驱动 5/5，既有竞态）；`Coax.Desktop.Tests` 691 / 0；AOT 77.2 MiB；剩余探针与上游跟进项见 BACKLOG §2.16 / §3 |
| `done/2026-12-17-feishu-notification-channels-schedule.md` | Primary 回合飞书推送与定时启停：三条自动化任务（跨工作区 Primary 推送、21:00 启用任务 1、10:00 停用任务 1，直接启停任务 1 本身）；跨工作区脚本仅允许绝对路径；「通知渠道」作为与自动化、TODO 同级的并列面板，支持渠道 CRUD 与逐渠道测试，渠道存 `~/.chatacp/coax-channels.jsonc`（JSONC） | 已完成（2026-12-18 归档）：两工程编译 0 error；真实飞书 OpenAPI 送达 `via=openapi`、回环端点验证 webhook 投递；「所有工作区」仅 Primary 可选；单测 / 探针与渠道面板真实宿主目视为验收缺口（BACKLOG §2.15 / §3） |
| `done/2026-12-16-memory-peak-500mb-todo.md` | 内存峰值 ≤500 MB：先弄清每块内存去向（对账 ±5%），在用户完全无感的前提下压峰值专用提交 | 已完成（2026-12-18 归档）：同负载基线 725 → 默认软件光栅 299（IL）/ 268（AOT）、GPU 可选 435 MB；现场 1 GB 记录核实为 `privPeak=1097`；整档重放 1,600 行 / 672 万字符；fold 36/36；剩余对账点、8 h / 3 天长跑与部分视觉对照见 BACKLOG §2.13 / §2.16 / §3 |
| `done/2026-12-16-automation-superagent-target.md` | 自动化任务目标直选 Super Agent：目标下拉加 sentinel `@super`，到点经窗口 Hook 发一轮 Super 回合，Super 忙时排队并在用户离开 10 分钟后派发；不新增字段或开关 | 已完成（2026-12-18 归档）：`build.ps1 -Dev -Fast` 0 warning / 0 error；`Superagent*` 单测 162 通过、AOT 修复后 163 通过；`probe.ps1 shot automation-super -Full` 7/7；AOT 独立包探针 18/18；剩余 P2 见 BACKLOG §2.14 |
| `done/2026-12-18-dsh-cua-relay-on-demand.md` | dsh-cua 改经 AcpHost HTTP 端点 `/mcp/cua` 按需中转：initialize / tools/list 缓存应答不派生进程，`tools/call` 时向桌面端拉取实时配置并按需派生安装目录的 `DeepSeek Harness.exe`；子进程可被 dsh 更新器按路径前缀直接结束，COAX 下次调用检测到未运行再重启 | 真实中转探针 ALL-PASS（更新器式快照击杀 → 无自发重启 → 下次调用新 pid 重启；无 /T 结束宿主同样经 JobObject 清理子进程）；AcpHost Release 与 `build.ps1 -Dev -Fast` 0/0；定向单测 21/21；桌面 GUI 端到端与真实 `cua_run_code` 未验 |
| `done/2026-12-18-channels-empty-means-no-push.md` | 自动化渠道对齐 ChatACP：空 / null = 不推送，`["*"]` / `["@all"]` = 全部启用渠道；代码不含迁移，现有 `cron.json` 中需要通知的两条作业均显式写 `["feishu"]`（本机唯一渠道） | `build.ps1 -Dev -Fast` 0 warning / 0 error；按用户要求只编译不跑测试；渠道三态、空渠道不投递的用例记在文档 §4 待补；真实飞书投递未复测 |
| `done/2026-12-18-history-row-context-menu.md` | 会话历史行内按钮收进右键菜单：行内只留圆点 + 标题（左键载入），置顶 / 重命名 / 复制 ID / 免重放续接 / 归档 / 删除进 `Button.ContextFlyout`；顶部刷新按钮保留 | build 0/0；静默 mock 取证 `26-session-history.png` + 布局树（每行 1 个 445×62 的行按钮、标题宽 429，无图标钮）；右键弹层点击未自动化验证（隐藏桌面 PostMessage 无效） |
| `done/2026-12-18-todo-complete-status-gate.md` | `todo_complete` 状态闸门由白名单改黑名单：`Paused / Blocked / Failed` 可直接自报完成（仍需宿主证据复核），`Pending / Cancelled` 保持 `TODO_NOT_ACTIVE`，`Done` 仍返回 `alreadyDone`；不再要求目标是队列里唯一的 Running 项 | `build.ps1 -Dev -Fast` 0 warning / 0 error；按用户要求只编译不跑测试，四条回归用例记在文档 §4 待补 |
| `done/2026-12-18-file-tree-git-decorations.md` | 文件面板 Git 装饰对齐 VS Code：文件名按语义着色 + 行尾单字母徽章（M/A/D/U/C）、目录按子孙聚合着色、筛选态同样装饰、SCM 写操作后自动刷新 | `probe.ps1 shot filetree -Full` 12/12（行级回读 fg：改 #ffd19a66 / 增 #ff73c991 / 删 #fff48771 / 常态 #ffcccccc；提交后徽章自动消失）；定向单测 21；build 0/0；外部终端 git 与真实冲突未覆盖 |
| `done/2026-12-18-style-scope-visual-regressions.md` | 作用域化后的视觉回归：Context 用量面板样式搬回应用级；工具行状态变体与基样式恢复重构前级联顺序；应用级状态变体下沉到对应作用域；8 个主题文件按 `0d0e5d4` 顺序重排后逆序对为 0 | build 0/0；单测 691；`context-panel` 探针 8/8；`fold` 36/36；`panes` 截图确认绿色完成图标（场景未跑完，24 min 后终止） |
| `done/2026-12-18-superagent-memory-and-primary-turn.md` | Super agent 只读 Grok memory-v2（`memory_list` / `memory_get` / `memory_search`，按工作区解析 `workspaces/<slug>-<hash8>`）；turn 作业「直接运行」改用激活会话最后一条回答、无会话喂默认正文；按 ChatACP 复核 turn 发送链路（完整正文、运行中跳过、lastRun、空回答占位、agent meta） | build 0/0；新增单测 16；全量 683 通过；`superagent` 探针 20/20；真实 COAX 记忆目录读取已用临时用例核实 |
| `done/2026-12-17-superagent-automation-logs-config-read.md` | Super agent 补齐 `automation.logs`（跳过 / 失败原因 + 最近执行日志尾部）、`config.read`（cron.json / coax-channels.jsonc，密钥与 webhook 脱敏）；`@all` 作业的相对路径 script 返回 `AUTOMATION_BAD_SCRIPT_PATH`；工具面新增 `automation_get` / `automation_logs` / `config_read` / `todo_get` | build 0/0；Superagent 单测 195 |
| `done/2026-12-17-superagent-todo-automation-capability.md` | Super agent 命令面补齐 TODO / Automation：`todo.get`、`todo.complete`（只认机器检查项）、`automation.get`、`automation.create` / `automation.edit` 扩参（precheck / task / script / input / reuseSession / missedRunGraceMinutes / runAgent / agentPrompt / agentTimeoutMs / channels），改目标用独立 `target`（@super 仅 cron、@all 仅 turn） | build 0/0；Superagent 单测 190；`superagent` 探针 20/20（新增 SA2d 真实注册表 create→get→edit→get→delete） |
| `done/2026-12-17-super-context-surface-no-stomp.md` | Super 表面上中栏上下文环 / 标题 / 分母只由 Super 写：后台工作区会话的实时用量、回合结束用量与窗口上报不再覆盖同一个环 | 修复前探针红灯 `used=12345 window=262144`，修复后 `context-panel` 8/8（`super-no-stomp ok=True used=20000 window=400000`）；Superagent 单测 168、Context / Composer 25；build 0/0 |
| `done/2026-12-17-super-context-usage.md` | Super agent 上下文用量口径：环 / 标题的分子改为最后一次 API 调用的 prompt，成本累加只进面板回合行；后台压缩门槛改用上下文口径；旧落盘按「上下文未知」恢复 | build 0/0；Superagent 单测 166 全绿；Context / Composer 25 全绿；`context-panel` 探针 7/7（`used=20000` / `calls=5` / `input=100000`）；真实模型回合未跑 |
| `done/2026-12-12-memory-architecture-todo.md` | 内存架构整改：只保留 Grok 历史源，去掉双档案，稀疏索引 + 分块随机读，行模型 M1–M8，工具正文 >128K 落盘，压缩分级与诊断面 | 2026-12-16 归档（§11）：P0 全部落地；P1 读取层落地、三项性能门槛未达；P2 `RenderRow` / P3 全量增量解析 / P4 终端图片合成 / P5 长跑未做，残项见 BACKLOG §2.13；归档复核 build 0/0、定向单测 42/42 |
| `done/2026-12-15-coax-superagent-command-surface.md` | Super agent 命令面：会话 / Automation / 工作流 / TODO / 聊天（P0 + P1）；工作区、视图导航、终端执行、文件写、SCM 写、设置归 P2 | 注册表 51 条命令；P1 收尾 7 条（`session.search` / `automation.refresh` / `todo.autopilot` / `workflow.validate` / `chat.*-hunk` / `chat.clear-selection`）；`SuperagentCommandSurfaceTests` 4 例；P2 记入 BACKLOG §2.12 |
| `done/2026-12-16-superagent-grok-build-parity.md` | Super agent 对标 Grok Build：用量与 Cache 命中率常显、MAF 自动压缩、`AgentSession` 底座、免费命令面 P1 | B0 / B1 / B2 落地；`SuperagentCompactionTests` 4 例；`superagent` 探针 19/19（SA10 压缩卡）；B3–B5 记入 BACKLOG §2.12 |
| `done/2026-12-16-markdownview-textlayout-todo.md` | MarkdownView：纯 `TextLayout` 单控件渲染，每条输出 / 思考正文一个自绘控件，不再组合子控件 | 实现已落地：旧 `MarkdownBlock` 删除、全部宿主切换；`md-cards` 5/5、`selection` 2/2 已留档（§7.5）；内存 A/B 与 `-Live` 目视待补（BACKLOG §3） |
| `done/2026-12-15-coax-superagent-single-session.md` | 单一全局 Super agent 会话：唯一使用 MAF；工作区列表上方入口、TODO NeedsYou 监视、派发创建普通 Grok ACP 会话 | B0–B6 落地；`web_search` 与 P1 命令面大部分已登记；剩余 P1 缺口、P2 授权域见命令面对标文档；旧多 Ticket 方案在 deprecated |
| `done/2026-12-16-coax-workbench-refactor.md` | 工作台重构：删除 WCI 页面 / 索引服务 / `chatacp-wci` MCP 端点与三个工具；工作台去掉内层页签条与标题，只留 Workers / Workflow；轨迹 / 自动化页签删除，自动化提醒与验证迁为顶层页抽屉，旁观并入空态，VPN 提为右栏第 6 号页签 | W1–W7 全部落地；`build.ps1 -Dev -Fast` 0 warning / 0 error；按用户确认不跑单测；右键目录 `.wci/*` 与 `wci.llm` 配置保留 |
| `done/2026-12-15-todo-panel-cross-workspace-aggregation.md` | TODO 面板改为跨工作区聚合：每行显式工作区胶囊（label 与 `list_workspaces` 同源）、工作区 / 状态筛选可叠加、单工作区读取失败可见、合并顺序稳定 | `todo-aggregate` 探针 7/7（13 行 / 3 工作区、失败横幅与顺序稳定有读数）；`mainpanel` 15/15；聚合单测 6/6；全量 599 通过 + 1 项与本次无关的 MCP 环境失败；列表每刷新按工作区各读一次 `queue.json` |
| `done/2026-12-15-superagent-reasoning-streaming.md` | Super agent 思考 / 正文接真 SSE 增量交付；回合内按到达顺序持久化思考 / 工具 / 正文段，刷新完整回放 | 单测 146 通过；`superagent` 探针 18/18（`SA4/thought-stream` thoughtWhileBusy=True）；真实第三方端点未跑 |
| `done/2026-12-15-composer-reasoning-effort-config-options.md` | Chat 输入栏 REASONING EFFORT 取值域改由 ACP `configOptions` 驱动（模型元数据兜底），切换走 `set_config_option(reasoning_effort)` | mock 全量：MODEL `items=3` + EFFORT `items=5` 同排内联、`sel=high`；build 0/0、Composer VM 单测 11 通过；真机点选未做 |
| `done/2026-12-15-file-tree-copy-path.md` | 文件浏览器右键「复制路径」：改为带重试的剪贴板写入 + 失败 toast；根级与子目录文件走同一路径，复制绝对路径 | `ui-surface` 23/23；`71-ui.probe.txt` 根级 `.gitattributes`、子目录 `.git\COMMIT_EDITMSG` 与失败提示三条 ok=True；OS 剪贴板在本会话被系统级占用（进程外 `Get-Clipboard` 也失败），探针用 `InMemoryClipboardService` 验证链路 |
| `done/2026-12-15-todo-complete-http-default.md` | TODO 上报默认走宿主工具桥纯 HTTP（`todo_complete` / `todo_block` / `todo_note`），并修复 AOT 包缺 `Coax.AcpHost.exe` 导致 MCP 端点全挂 | dev 隐藏桌面实测 `/call` 完成 + `todo_note`，队列 `done`；`publish-aot.ps1 -SkipMockAgent` 旁路发布含宿主；运行中旧包需重建重启；单测未运行（用户要求） |
| `done/2026-12-15-coax-main-panel-routing.md` | TODO / 自动化页从 ZIndex 覆盖层改为主面板路由：互斥、右栏释放列宽、页面占中栏、42px 标题条 + 窗口三钮、导航回 Conversation | `mainpanel` 15/15、`superagent` 16/16、`ui-surface` 20/20；相关单测 138 通过；窄窗 1024/980 与切工作区重绑有读数；真实模型与标题拖动未验证 |
| `done/2026-12-14-coax-todo-autopilot.md` | 工作区 TODO 自动驾驶：持久队列 + 串行调度 + 自有会话 + 宿主证据复核 + MCP `chatacp-todo` + 顶层页面 | build 0/0；desktop 337 单测全绿；mock 真实宿主种三条 TODO 截图与快照核对；AOT P/Invoke、真 Grok 端到端与窄窗目视未验证（§23） |
| `done/2026-12-14-avalonia-row-memory-1.5x-todo.md` | Avalonia 行内存降到 Electron 1.5x 以内：真实 Grok 会话 + IL/AOT 双版本，window private commit 全部通过 1.5x，交互与 Markdown 渲染保留 | 研究验收已收口（§13.6 / §15）；折叠思考切片已迁回 main（ratio 0.62）；用户提示头段与长段行窗口化留在 BACKLOG；可迁移收益仍按 3–7 MiB（0.3%–0.7% 峰值）口径 |
| `done/2026-12-14-avalonia-row-memory-final-report.md` | Avalonia 行内存最终报告（验收结论，研究域）：交互保留 + Markdown 渲染下，三会话 window private commit 均 ≤ 1.5x Electron（IL 0.86 / 1.06 / 1.19，AOT 0.74 / 0.96 / 1.08） | 240 行 mdrow 19.49 MiB 为实验室全量物化口径，**不能作为 COAX 收益引用**（COAX 已行级虚拟化）；§7.4 折叠切片已在 main 落地，见 memory TODO §7.11；视口内整形收益约 7–10×；像素 parity 与真机 GPU 未验证 |
| `done/2026-12-14-avalonia-row-memory-research.md` | Avalonia 行内存阶段性研究报告（研究证据）：真实会话归一化、T0/T1 采样协议、IL/AOT 与 Electron 的 private commit 对照 | 方法论与护栏价值为主；结论以最终报告为准，本文留作证据底稿 |
| `done/2026-12-14-memory-growth-vs-dsh-todo.md` | 单条消息的底层内存机制：M1–M8 全部落地，文本行收尾为单份正文、助手分段区间引用、工具全文只由 store 持有一份（落盘后输出段改挂 ≤64K 内联前缀）、编辑台账去 `After`、行模型观测 | 37 条相关单测通过；`probe.ps1 shot fold` 33/33；2K 文本行 4.1–4.4 KB、64K 工具 130 KB；三块拆分待日志积累 |
| `done/2026-12-12-compaction-card-todo.md` | 上下文压缩气泡对齐 ChatACP：独立橙色卡片、不进入折叠，摘要读会话目录 checkpoint | `shot compaction -Full` 7/7、`md-cards` 5/5、`fold` 35/35；`dotnet test` 全量通过；Reviewer PASS |
| `done/2026-12-12-worker-fold-and-json-render-todo.md` | Worker 面板折叠与主 Chat 同步；输出 JSON 走 YAML 卡，表格铺满 | 真实宿主取证见正文 §6 |
| `done/2026-12-12-markdown-table-fill-width-todo.md` | Markdown 表格铺满 Chat 宽度（方案 A，去掉 `HorizontalAlignment="Left"`） | `md-cards` 5/5：chat cards=2 tables=1 filled=1 host=366/table=366 |
| `done/2026-12-11-coax-ui-remote-surface.md` | UI 远程操作面：宿主桥 `ui.*` 六动作、`click` 兼容层与覆盖率探针 | `ui-surface` 20/20、`a11y` 2/2（2026-12-12） |
| `done/2026-12-11-chatacp-latest-parity-batch.md` | ChatACP 最新功能对齐：T1 自动化 `trigger: turn` 与 Primary 输出三路输入 + 飞书卡片、T2 `memory_search`、T3 `session_export`、T4 退役 `chatacp-wci` 注入 | build 0/0；server 628 / desktop 188 全绿；Spike r1 28/28、r2 36 项 PASS；端到端 `tools/list` 与飞书送达未验证（§10.3） |
| `done/2026-12-10-coax-refactor-plan.md` | MVVM 边界收口 + Orca 形态借鉴的合并重构总纲：C1–C6 判定、目标架构、D1–D5 / PF1–PF4 / F1–F8 / A1–A6 清单、相互影响矩阵、Phase 0–6 统一路线 | 已完成：Phase 0–6 全部落地，23/23 编号收口，证据见该文档 §10；合并自两篇 deprecated 文稿 |
| `done/2026-12-10-goal-chatacp-parity.md` | Goal 开关与浮层对齐 ChatACP：气泡整框变紫 / 取消转灰、目标键常亮，浮层新增真实 Goal 分区，工具提示换成可读的主题浮层底 | 四态回读与浮层 / 胶囊截图；工具提示资源对比 9.59:1；悬浮目视待 `-Live` |
| `done/2026-12-10-chip-corner-radius.md` | 空态建议 chip 与「新建 Worker」的圆角由胶囊收成 12px（略方，参考 ChatACP） | 三处 `CornerRadius` 改 `CoaxRadiusMd`；Mock 120 PNG、style dump r=12、像素拟合 r≈12；未做 `-Live` |
| `done/2026-12-10-semi-avalonia-migration.md` | 主题层切到 Semi.Avalonia：SukiUI 与 Fluent 清零，NativeAOT 无告警 | AOT 四份产物 exit 0 / 0 warning；依赖只剩 `Semi.Avalonia` + `Irihi.Avalonia.Shared`；Mock 124 PNG、fold 全量 35/35；未做 `-Live`；round-02 用送审源码重发 AOT（exe 02:35:57、两份日志 0 warning） |
| `done/2026-12-10-transcript-scroll-up-pullback-r3.md` | 上翻被拽回第三轮：慢滚判据改为逐格匹配共同可见行，补布置锚定补偿的三处根因 | 旧产物重放 `worstReverse=553 @6→7 ⇒ ok=False`；慢滚 `reverseWorst=4.0 gaps=0 ok=True`；快速回放到顶 `held=True`；fold 全量 35/35 |
| `done/2026-12-10-transcript-scroll-up-pullback-r2.md` | 上翻被拽回第二轮：夹回还原不再被自己写的留白上界截断 | 慢速断言只保留正向漂移，已被审查证明放过 553 px 逆向位移；判据与最终取证见 r3 |
| `done/2026-12-09-probe-feedback-loop.md` | 探针反馈环提速：快探针开关 / 统一入口 / headless 布局断言 | P0-1 / P0-2 / P1-4 / P1-5 已落地归档；剩余 P0-3 与 40 s 目标已按规则丢弃，见 `deprecated/2026-12-10-probe-headless-assertions.md` |
| `done/2026-12-09-perf-scenes-triage.md` | perf 场景实测与体验问题清单：已修项证据 + 未修项的复现路径与不修理由 | `multi-session` 部分修（fmax 269→215，根因指向布局重建）；`settings-scroll` / `code-block` / `font-switch` 暂缓（理由见 §4）；严重项「载入后发送挂起」「思考结束回滚」已修 |
| `done/2026-12-09-history-fold-retention-chatacp-parity.md` | 会话流折叠对标 ChatACP：最近 3 个用户回合 + 至少 400 条不折，展开后不回缩 | build / Fold 单测 137 / Spike 15 项 / 全量折叠探针 31/31；真机 `-Live` 目视待验（BACKLOG §3） |
| `done/2026-12-09-thought-end-scroll-drift.md` | 思考结束后内容逐轮上移：跟随 / 跳底落点改按「内容末尾」计算，还原窗口内的增长记账后交还留白 | 构建 0/0；改动后 fold 快档两次 31/31 与 30/31（另一红为既有 `anchor.following` 时序项）；视觉待用户实测 |
| `done/2026-12-09-transcript-scroll-up-pullback.md` | 会话流上翻被自动滚回：浏览态禁止自动写入越过用户最后位置，大收缩还原不截断、不以新底部兑现 | 真实会话回放 A/B：修复前 pullbacks=21、修复后 0；快档 4/4、全量 fold 35/35、build 0/0 |
| `done/2026-12-11-chat-max-width-parity.md` | 会话列宽对标 dsh 安装版：正文列封顶 920、输入卡封顶 952 | 见该文档 §3 实测与 diff |
| `done/2026-12-09-chat-column-centered.md` | 右栏关闭时 Chat 内容列居中：会话流 / 粘性提示 / 变更条与输入卡同宽（当时 877 封顶）同中线 | 1440 宽右栏关闭实测列宽 877、左缘 420 与输入卡一致；整轮 120 PNG / `err.txt` 0 字节 |
| `done/2026-12-09-thought-end-scroll-jank.md` | 思考结束不再让会话流回滚：折叠三态保持原样，贴底收缩时补等量底部留白锚住视口，增长时回吐 | `thought.end` before/after 行顶与 offset 全等；`tool.click.collapse` / `scrollIntoView` 全绿；`follow.smooth` 8–9 个中间值 |
| `done/2026-12-08-three-stack-memory-benchmark.md` | 三栈内存 / 性能对比基准设计（Avalonia 原生 / Electron / Avalonia + WebView2） | 三套样例已实现并实测，六格矩阵与 A 链见 §8；COAX 内部 C 链 / DSH 未复测 |
| `done/2026-12-08-coax-transcript-grok-source.md` | 会话历史改读 Grok 档案（B+）：移除 `SessionJournal`，载入 / 「显示更早」都走 `updates.jsonl` | `Coax.Spike transcript` + 201.9 MB 会话 mock 翻页取证 |
| `done/2026-12-07-transcript-scroll-stability.md` | 会话流滚动稳定：点击折叠 / 滚轮 / 拖动不跳 | 局部重整、锚点与逐行高度面板已落地；mock 探针全绿，`-Live` 待验收 |
| `done/2026-09-02-worker-server-dotnet-vue.md` | Worker Server v3 设计 | 面板与 ASP.NET 宿主部分已移除，`server/ChatACP.WorkerServer.Core` 仍在 |
| `done/2026-09-02-worker-server-handoff.md` | 上述设计的实施交接 | 面板部分已废弃 |
| `done/2026-10-14-nx-to-coax-ui-map.md` | ChatACP `nx-` 选择器 → Coax 控件映射 | 参考：UI 回归逐条回查 |
| `done/2026-10-20-chat-acp-parity.md` | ChatACP 0.24.6 功能面对照基线 | 18 命令 / 88 消息 / 36 配置项 |
| `done/2026-10-20-coax-desktop-round2-plan.md` | 第二轮五需求分阶段计划 | 各批次已验收 |
| `done/2026-10-20-common-features-cindy-zcode-dsh.md` | cindy / zcode / dsh 共有功能清单 | 证据制 |
| `done/2026-11-14-coax-open-issues-and-startup.md` | 待修问题清单与启动时间实测 | 除 §3 P3 明确豁免外已实现 |
| `done/2026-11-14-coax-workspaces-agents-panels-parity.md` | 多工作区 / agent / 会话历史 / 面板对标 | 取代前一篇 §5.7 的零散结论 |
| `done/2026-11-19-coax-architecture-and-maturity-review.md` | 架构与成熟度静态审查 | 审查报告，不等同实施验收 |
| `done/2026-11-19-coax-defect-audit-and-fixes.md` | 缺陷审查与修复记录 | B 段已实施；A 段后续覆盖情况未逐条复核 |
| `done/2026-11-20-chatacp-latest-commits-parity.md` | ChatACP 20 笔提交功能对照 | 被 11-24 round2 收口 |
| `done/2026-11-20-coax-agent-terminal-visibility.md` | agent 终端可见性与可控性设计 | 参考：`Coax.Spike` 场景引用 |
| `done/2026-11-24-chatacp-commit-inventory.md` | ChatACP 提交清单 | 取数 2026-12-01，HEAD `02541bb` |
| `done/2026-11-24-chatacp-latest-commits-parity-round2.md` | 成熟度核查、缺口合并与缺陷修复 | 未验证项见其 §10 |
| `done/2026-11-24-coax-parity-defect-audit.md` | 编排 / leader 四层闭环只读审计 | 缺陷由 round2 结清 |
| `done/2026-11-24-nativeaot-compat-audit.md` | NativeAOT 兼容性静态审计 | |
| `done/2026-11-24-nativeaot-migration-and-comparison.md` | NativeAOT 全量迁移与 IL / AOT 四维对比 | |
| `done/2026-11-26-coax-defect-audit-r26.md` | 九条需求收口 + 额外问题核查 | 真实壁纸帧耗待取证 |
| `done/2026-11-27-coax-ui-refactor.md` | 启动骨架、会话流选区、终端控件定稿 | 参考：§6.12 后续期已转 BACKLOG |
| `done/2026-11-30-build-warning-cleanup.md` | 构建告警清零 | `build.ps1 -Dev -Force` 与 server 重建 0 warning |
| `done/2026-11-30-scm-list-tree-menu.md` | SCM 卡死修复、List + Tree、Git 菜单 | 远端 / 凭据分支未验证 |
| `done/2026-12-03-automation-quickopen.md` | 自动化任务顶层页 + Ctrl+P 快速打开 | OS 指针命中未验证 |
| `done/2026-12-03-file-panel-menus-reveal.md` | 文件面板页签菜单、全量目录、选中与自动定位 | 拖拽排序 / 分屏 / Pin 未做 |
| `done/2026-12-03-memory.md` | 内存口径复核（专用工作集） | 参考：源码注释引用，round-05 已整改 |
| `done/2026-12-08-coax-memory-vs-dsh-zcode.md` | 内存架构对照 dsh 桌面版 / ZCode：进程边界、真相归属、缓冲预算 | 参考：7 条问题 + 8 条建议；证据见 `docs/evidence/2026-12-08-memory`；ZCode 未采样、真机 GPU 与 WARP 对照未验证 |
| `done/2026-12-08-coax-memory-round2.md` | 内存整改落地：子模块解耦、档案落盘、异步回读与回压 | 参考：`SessionMemoryBudget` 单一常量源；archive / journal / host Spike 与 588 例单测 |
| `done/2026-12-08-coax-p1-p7-review-and-jank.md` | P1–P7 复核 + 架构级卡顿（六条通路）+ §7 以 AOT 为终态的取舍 | 参考：3 解决 / 3 部分 / 1 未动，12 条建议；异步=接线、解耦=有条件再做、不引入 R2R；AOT 只解 JIT 与启动、不解 GC 与内存；证据见 `docs/evidence/2026-12-08-jank`；AOT 22 场景与真实 agent 双通道已实测，真机 GPU 与 AOT 170 s GC 曲线未验证；§8 为 round-02 逐条响应 |
| `done/2026-12-04-file-refs-grok-tool-results-turn-history.md` | 正文文件引用、Grok 工具结果与工作区回合快照 | 需求 1 / 2 与 base→end 回合快照均已落地；`TurnHistoryServiceTests` 覆盖；真机取证见 BACKLOG §3 |
| `done/2026-12-04-user-message-goal-toggle-parity.md` | 用户消息 Goal 开关对标 ChatACP d250131 | 2026-12-07 实现；未验证项见正文 §8.3 |
| `done/2026-12-04-grok-build-fold-expand-parity.md` | Grok Build 折叠 / 展开对标（P0–P2） | 实现状态与未验证项见 §11；预览 / 展开视觉待目视 |
| `done/2026-12-07-history-window-chatacp-parity.md` | 会话流历史窗口对齐 ChatACP（400 行 + 3 回合保护 + 固定步长） | 内存与 mock 回放见 §3；工具密集会话未量测 |
| `done/2026-12-07-fold-collapse-chronological-order.md` | 折叠态会话流时序：思考随工具组折叠，展开恢复「工具 → 思考 → 工具」 | fold-thought-group-loop 终审 PASS；探针报告落盘时机与剪贴板项为遗留 P2 |
| `done/2026-12-07-transcript-scroll-anchor.md` | 点击/滚轮锚定：关闭焦点 BringIntoView，三态只认输入与真实末行 | 真实宿主 A/B 见 §4；OS 级物理滚轮未验证 |
| `done/2026-12-07-edit-collapse-run-merge-spacing.md` | Edit 默认收起、Run 并入 run、工具行 3px 行距 | mock 几何与 OCR 见 §3；改动前截图未留存 |
| `done/2026-12-07-transcript-hidden-row-blank.md` | 会话流隐藏行残留 12px 行距 | 已实施：行距跟随行本身；真实会话布局树 27px 见 §3.4 |
| `done/2026-12-07-transcript-spacing-click-model.md` | 会话流行距、点击跳转与切工作区模型名 | 三项根因已落地；行距 / 跳转为 mock 隐藏桌面取证，模型名走工作区往返探针 |
| `done/2026-12-07-history-archive-reveal.md` | 历史档案与「显示更早」跨数据层 | 三页翻页 + 面板重建见 §3；手动回顶后 extent 仍虚高 |
| `done/2026-12-07-review-round01-scroll-cards.md` | 会话流滚动复核整改：自动卡片不拽底、末行底边判到底 | 真实宿主读数见 §3；点击指针链 / OS 级滚轮未验证 |
| `done/2026-12-07-parallel-dev-workspace.md` | 并行开发工作区：`dev2` worktree、构建/实例/取证隔离与合并流程 | `dev2` 构建 0 错误；双实例长时间并发未验证 |
| `done/parity-gap-backlog.md` | 历史可判定台账 | 71 项 `[x]`、0 项 `[ ]`、4 项 `not-planned`，已关闭 |
| `done/2026-12-15-chatacp-batch-worker-agent-digest.md` | 三件 ChatACP 对齐：worker 面板粘贴发图（`d91a12a`）、cron `runAgent` / `agentPrompt` + 回答段 `agentFinalText`（`54a7c14` / `d91a12a`）、压缩日志合并进 `store.md`（`compactionDigest.ts`） | 29 例单测（含本地 `HttpListener` 桩的端到端合并）；全量 398 例；面板附图仅静态取证 |
| `done/2026-12-15-context-window-denominator.md` | 上下文用量分母三级口径：agent 上报的 `x.ai/session/info` → 模型元数据 `contextWindows` / `totalContextTokens` → 缺省 250,000；此前分母写死 250,000，换到 512k / 2M 档后百分比失真 | `ContextWindowTests` 6 例；探针 `58-context-window.probe.txt` ok=True（上报 635k 胜过模型 2M） |
| `done/2026-12-15-computer-use-bridge.md` | 计算机操作（Computer Use）：COAX **复用 dsh 桌面版自带的 `cua-mcp` stdio MCP server**（`cua_get_api_reference` / `cua_run_code` / `cua_reset` + 随包的原生助手 `dsh-cua-windows.exe`），不实现第二套输入 / 截图 / AX 栈 | 真实 stdio 握手 `dsh_cua 0.3.0-rc.2`，三工具与 16.7 KB API 参考实测；`DshComputerUseTests` 8 例；探针 `43-computer-use.probe.txt`；真机点击类验收见该文 §6 |
| `done/2026-12-14-dsh-0.3.0-parity.md` | dsh 0.3.0 发布说明对齐：输入区（本会话 ↑ 召回 / 光标处插引用 / 提问答案回灌）、会话面板（归档全会话 / 已读未读 / 复制 ID / 收起态角标与停止）、Markdown（`$` 金额、未闭合 `$$`、宽表内横向滚动、目录链接）、文件预览（一键复制 / 加到对话 / 压缩记忆右栏预览 / 发送前缩图）、模糊搜索（`cpt`→`/compact`） | 新增 7 个测试类，`dotnet test` 353 通过；`shots-accept` EXIT 0 / 120 PNG / err 0 B，`39b` 焦点断言 OK；未采纳项与遗留见该文 §7 / §8 |

## 4. 废弃（20）

| 文件 | 废弃原因 |
|---|---|
| `deprecated/2026-12-12-perf-cpu-memory-vs-dsh-todo.md` | 被内存架构文档取代：P1-4 诊断导出落地，P0-3 / P1-2 / P1-5 并入内存文档；P0-4 证据缺口入 BACKLOG §3；字体 / 后端 / A-B 不做 |
| `deprecated/2026-12-14-coax-superagent-implementation.md` | 多 Ticket / Router / Worker / Watchdog 的 Super-agent 方案；2026-12-15 被单一全局会话方案取代，§10.2 / §10.5 的 MAF 与模型层实测继续有效 |
| `deprecated/2026-12-10-probe-headless-assertions.md` | 探针 P0-3 / 40 s 预算长期未开工；P0-3 的 in-process headless 路线未纳入现行快档 + 真实宿主探针，2026-12-12 按归档规则丢弃 |
| `deprecated/2026-12-10-coax-mvvm-improvement.md` | MVVM 现状与改进方案；已合并进 `done/2026-12-10-coax-refactor-plan.md`，正文留作证据底稿 |
| `deprecated/2026-12-10-orca-gui-reference-todo.md` | Orca GUI 参考 TODO；已合并进同一重构总纲，正文留作证据底稿 |
| `deprecated/2026-12-08-history-banner-phantom-count.md` | 「显示更早」横幅条数虚高；`SessionJournal` 删除后该路径不复存在 |
| `deprecated/2026-09-02-coax-usability-gap.md` | 旧 Vue 面板易用性分析与改进规格；面板已删除 |
| `deprecated/2026-09-03-maturity-round2-gap.md` | Vue 面板 Round-2 差距与修复；面板已删除 |
| `deprecated/2026-09-03-maturity-round3-gap.md` | Vue 面板 Round-3 shipped checklist；面板已删除 |
| `deprecated/2026-09-03-ui-maturity-pass.md` | Vue 面板成熟度终审 pass；面板已删除 |
| `deprecated/2026-09-04-maturity-round4-gap.md` | Vue 面板 Round-4 shipped checklist；面板已删除 |
| `deprecated/2026-09-04-routine-round3-plan.md` | Vue 面板 Round-3 实施计划；面板已删除 |
| `deprecated/2026-09-05-maturity-round5-gap.md` | Vue 面板 Round-5 首工作区旅程；面板已删除 |
| `deprecated/2026-09-05-optimization-review.md` | Vue 面板全面优化清单；面板已删除 |
| `deprecated/2026-09-07-maturity-round7-gap.md` | Vue 面板 Round-7 差距；面板已删除 |
| `deprecated/2026-09-08-maturity-round8-gap.md` | Vue 面板 Round-8 差距；面板已删除 |
| `deprecated/2026-10-13-chatacp-desktop-avalonia-shell-plan.md` | 「Avalonia 壳 + 原版扩展包」路线未采用 |
| `deprecated/2026-10-13-grok-build-desktop-avalonia-plan.md` | 完整独立方案被实际实现与 11-27 定稿取代 |
| `deprecated/2026-10-13-standalone-avalonia-full-rebuild-plan.md` | 独立重建方案被实际实现取代 |
| `deprecated/2026-12-09-sukiui-theme-switch.md` | SukiUI 主题切换工作单；主题层已切到 Semi.Avalonia，路线被取代 |

Vue 面板与 ASP.NET 宿主在提交 `8947029` 移除，上述 10 篇仅作历史对照。

## 5. 新增与移动规则

1. 文件名 `YYYY-MM-DD-<主题>.md`；标题下第一段写 `> 状态：…`（设计 / 实施中 / 已完成 / 废弃）。
2. 新文档先放 `todo/`；代码落地并验收后移入 `done/`；目标代码删除或路线被取代后移入 `deprecated/`；长期未开工的 todo（超过一个迭代周期）按 2026-12-12 归档规则移入 `deprecated/` 并写明原因。
3. 移动时同步更新本索引与 `BACKLOG.md` 的路径，并检查源码注释中的引用。
4. 需要继续跟踪的项写入 `BACKLOG.md`，设计文档只保留结论与证据。

