# 待实现总账（BACKLOG）

> 更新：2026-12-14（第二版，含 dsh 0.3.0 对齐轮）。只收两类项：方案已定但代码未落地；实现已落地但验收证据缺失。
> 每项给来源、落点与验收方式。完成一项后回填来源文档，并从本表删除。
> 历史台账（`parity-gap-backlog.md`，2026-11-19 关闭）已归档，不再追加。

## 1. 折叠 / 展开对标

来源：`done/2026-12-04-grok-build-fold-expand-parity.md` §8。当前状态：P0–P2 已落地，实现明细见该文 §11；剩余证据缺口见本表 §3。

## 2. 终端后续期

来源：`2026-11-27-coax-ui-refactor.md` §6.12。替换稳定后再排期，不进当前验收。

| 期 | 内容 | 状态 |
|---|---|---|
| N1 | 分屏（水平 / 垂直）、页签组、主区终端编辑器、固定尺寸 | 未排期 |
| N2 | profile 检测与配置（pwsh / cmd / Git Bash / WSL / NuShell）、默认 profile、`TERM_PROGRAM` | 未排期 |
| N3 | 布局 / 进程持久化、崩溃恢复、关窗确认 | 未排期 |
| N4 | agent 深度：`terminal_selection` / `terminal_last_command` / `terminal_send`（审批）、失败 quick fix 联动 | 未排期 |
| N5 | 性能规模化：独立 pty host、XON/XOFF、30 分钟长跑、终端诊断面板 | 未排期 |
| N6 | 可访问性与国际化：屏幕阅读器文本提供者、命令态播报、高对比度、RTL | 未排期 |

## 2.5 跨模块架构与显示（2026-12-10 分析导入）

来源：`done/2026-12-10-coax-refactor-plan.md`（合并自原 MVVM / Orca 两篇，均已归档到 `deprecated/`）。只列已定优先级的前两批；P2 / 后续期条目留在来源文档。

| 项 | 来源 | 批次 / 状态 |
|---|---|---|
| `settings-scroll` / `font-switch` / `code-block` 长帧 | `done/2026-12-09-perf-scenes-triage.md` §4.1 / §4.3 / §4.4 | 暂缓，未排期（需真机目视或收益风险不匹配） |

> 2026-12-10 第 1 轮复核：PF4、A3、F8、F3、A6、F1、D1 已完成，证据见 `done/2026-12-10-coax-refactor-plan.md` §10.3；按本表规则从待实现区删除。
> 2026-12-10 第 2 轮复核：F5（file / terminal 命令族）、A3 完整组合根、A5 minidump、F7 唤醒 RSS 验收、PF1 冷启动构造数与 PF2 5,000 行 diff 帧读数、`-Live` 图片预览长会话、NativeAOT 发布均已补证，见同文件 §10.3 第 2 轮表；并发用例 `CasConflict_ExternalWriter_RetriesAndLands` 的原生 flake 已改为有界重试。

## 2.6 设计文档待跟踪（2026-12-14）

| 文档 | 待跟踪项 | 现状 |
|---|---|---|
| `todo/2026-12-12-memory-architecture-todo.md` | 内存架构 P1 三项硬门槛 / P2 行模型原语化 / P3 增量解析 / P4 原生归属 / P5 真实 3 天长跑 | P1 未完成；P2 M1–M8 + 折叠思考切片已落地、RenderRow 未开始；P3 文本分片快路径部分落地；P4 工具正文 >128K 落盘，终端 / 图片 / 合成未完成（§7.10–§7.13） |
| `done/2026-12-14-avalonia-row-memory-1.5x-todo.md` | 折叠思考预览只整形切片（row-memory） | 已落地 2026-12-14，见 §7.11；fold 探针 26,202 → 16,244（ratio 0.62）；未测 1 GB `priv`；用户提示头段未做 |
| `done/2026-12-14-avalonia-row-memory-1.5x-todo.md` | 长段行窗口化（row-memory） | 待评估：先做原型测量，不达标放弃 |
| `todo/2026-12-12-perf-cpu-memory-vs-dsh-todo.md` | P0-3 / P0-4 待取证；其余 P1 / P2 未完成 | 见该文 §2 表与文首状态 |
| `done/2026-12-15-coax-main-panel-routing.md` | TODO / 自动化页从覆盖层改为主面板路由：互斥、右栏释放列宽、页面占中栏、窗口三钮可见 | 已落地 2026-12-15：build 0/0、`mainpanel` 15/15、相关单测 138；见该文 §6/§9 |

## 2.7 dsh 0.3.0 对齐轮（2026-12-14）

来源：`done/2026-12-14-dsh-0.3.0-parity.md`。采纳项已全部落地并有单测 / 探针证据，见该文 §2–§6；未采纳项与理由见 §7。

| 项 | 来源 | 状态 |
|---|---|---|
| 会话状态聚合面板（环境 / 变更 / 子智能体 / 侧栏对话 / 后台任务一屏） | 同文 §7 | 未排期：信息已分散在左栏树 / 页头 / 工作台，需先确认「一眼看全」的真实需求 |
| `@` 引用扩展到插件 / 技能（当前只列文件） | 同文 §8.3 | 未排期：需扩展 `AgentCatalog` 模型与命令面板条目 |
| 会话从侧栏拖到输入框 | 同文 §7 | 未排期：无跨会话消息工具，插进 prompt 只是无意义文本 |

## 2.8 计算机操作（Computer Use，2026-12-15）

来源：`done/2026-12-15-computer-use-bridge.md`。实现已完成：COAX 直接挂 dsh 桌面版的 `cua-mcp`（stdio MCP），
不在 COAX 内再造一套输入 / 截图 / AX 栈。剩余为验收与后续面。

| 项 | 来源 | 状态 |
|---|---|---|
| 真机点按验收（让 agent 通过 `cua_run_code` 点一个可见按钮并回读窗口标题） | 同文 §7.1 | 待取证：需要人看着屏幕，自动取证不动鼠标 |
| `elicit`（每次询问）在 ACP agent 上的可行性 | 同文 §7.2 | 待评估：需要 agent 侧实现 MCP elicitation 转发；当前默认 `allow` |
| 非 Windows（macOS provider）下的探测与权限引导 | 同文 §7.5 | 未排期：现有探测只覆盖 Windows 桌面版安装布局 |

## 2.9 Super agent 对标 Grok Build（2026-12-16）

来源：`todo/2026-12-16-superagent-grok-build-parity.md`（由首轮上下文用量工作单扩写，文件名同步改为能力对标）。
只列需要跨批次跟踪的项；MAF/自研归属与完整矩阵见该文 §4 / §5。

| 项 | 来源 | 状态 |
|---|---|---|
| Cache 命中率行常显 + `message_delta` 输入合并 | 同文 §7 | B0，待实现 |
| 自动上下文压缩（MAF 压缩管线 + schema v3 压缩卡） | 同文 §8 | B1，待实现 |
| `AgentSession` 持有 / 序列化与 `ChatClientAgentOptions` 注入 | 同文 §5.3 | B0，待实现 |
| 工具审批卡（当前基本不使用） | 同文 §6 B3 | P2，按需；与授权域同批 |
| 命令面 P1（会话 / Automation / 工作流 / TODO / 聊天） | 同文 §6 B2 | B2，待实现 |
| 命令面 P2（工作区 / 视图 / 终端 / 文件 / SCM / 设置） | 同文 §6 B3 | B3，按需 |

## 2.10 Markdown 单控件（纯 TextLayout，2026-12-16）

来源：`todo/2026-12-16-markdownview-textlayout-todo.md`。参考 `centwon/AvaloniaRichEditor`，把每条输出 / 思考正文收敛成一个自绘 `MarkdownView`。

| 项 | 状态 |
|---|---|
| 解析器抽出（`MarkdownParser`）+ 块模型 | 未开始 |
| 纯 `TextLayout` 排版 / 绘制 / 高度缓存 / 块起点裁剪 | 未开始 |
| 代码围栏 / 表格 / 图片 / 公式 / Mermaid / JSON 自绘 | 未开始 |
| 跨目标选区协调器（`ITranscriptTextTarget`）与复制格式 | 未开始 |
| PF4 / 增量 / 分片流式对账 | 未开始 |
| 探针 / 单测 / 内存 A/B / 无障碍收口，删除旧 `MarkdownBlock` | 未开始 |

## 2.11 工作台重构（2026-12-16）

来源：`done/2026-12-16-coax-workbench-refactor.md`。已落地：WCI 视图与 `chatacp-wci` MCP 工具彻底移除；工作台只剩 Workers / Workflow，无内层页签条；轨迹 / 自动化页签删除，自动化提醒与验证迁为顶层页抽屉；旁观并入空态；VPN 提为右栏第 6 号页签。

| 项 | 状态 |
|---|---|
| W1 删除 WCI UI / VM / 状态 / 索引服务 | 已实现 |
| W2 删除 `chatacp-wci` 端点与三个工具 | 已实现 |
| W3 工作台去内层页签条与标题 | 已实现 |
| W4 删除轨迹 / 自动化页签，迁移提醒与验证 UI | 已实现（抽屉形态） |
| W5 旁观并入 Workers / Workflow | 已实现（空态卡片） |
| W6 VPN 提为右栏同级页签 | 已实现 |
| W7 单测 / 探针 / 取证更新 | 已实现（按用户确认只做编译验证，未跑单测） |

## 3. 验收缺口（实现已落地，证据缺失）

| 项 | 来源 | 需要的证据 | 状态 |
|---|---|---|---|
| 自动化页入口的 OS 指针命中（`WM_LBUTTONDOWN → Avalonia 输入`） | `done/2026-12-03-automation-quickopen.md` §1.4 / §4 | 一次前台桌面回归，覆盖两个入口 | 待取证 |
| SCM 真实 HTTPS / SSH 远端与凭据失败分支 | `done/2026-11-30-scm-list-tree-menu.md` §7 | 真实远端仓库的拉取 / 推送 / 凭据失败 | 待取证 |
| leader 双进程与真实断线（`F-LDR-4/5`） | `done/2026-11-24-chatacp-latest-commits-parity-round2.md` §10 | 双进程实例 + 断线重连场景 | 待取证 |
| 真实壁纸下拖动期的帧耗 | `done/2026-11-26-coax-defect-audit-r26.md` §3 | 真实壁纸 + 拖动采样 | 待取证 |
| 内存 §7 / §8 列出的未验证项 | `2026-12-03-memory.md` §7 / §8 | 按各条口径复测 | 待取证 |
| 行模型小时日志的三块拆分 | `done/2026-12-14-memory-growth-vs-dsh-todo.md` §9.3 | 真实实例积累整点日志后，核对 `sessions / rows / chars / toolChars / ledgerBytes` | 待日志 |
| 折叠预览 / 展开、双击表头、`e` / `E` / `Ctrl+E` 的真实宿主行为 | `done/2026-12-04-grok-build-fold-expand-parity.md` §11 | 键盘 / 双击探针与展开态截图 | 待取证 |
| 粘性提示头、finish flash、选中反白的可见效果 | 同上 §11 | 长会话滚动截图 + 像素采样 | 待取证 |
| 真实 agent 下反向 `fs/*` 请求计数为 0；正文引用 / 行号高亮 / 回退搜索的目视效果 | `done/2026-12-04-file-refs-grok-tool-results-turn-history.md` §7 | `-Live` 会话 wire log + 真实宿主点击 | 待取证 |
| 大仓库首轮基线（发送时快照）耗时与 UI 流畅度 | `done/2026-12-04-file-refs-grok-tool-results-turn-history.md` §8 | UE / Unity 级仓库一轮记录 | 待取证 |
| 思考结束后逐轮上移的真实宿主视觉结果 | `done/2026-12-09-thought-end-scroll-drift.md` §3 | 多轮「思考出现 → 消失」后的偏移序列与尾行屏幕位置 | 待用户实测 |
| 会话流折叠预算的真机目视（最近 3 回合 + 400 条不折，展开不回缩） | `done/2026-12-09-history-fold-retention-chatacp-parity.md` §6 | 一次 `-Live` 长会话的折叠 / 展开截图与布局树 | 待取证 |
| 工具提示悬浮态目视（主题浮层底 + 正文色的实际观感） | `done/2026-12-10-goal-chatacp-parity.md` §4 | 样式已编译进产物 + 资源对比度 9.59:1；弹层是独立 PopupRoot，整窗截图抓不到 | 待取证 |
| 宽表（≥5 列）表内横向滚动的目视效果 | `done/2026-12-14-dsh-0.3.0-parity.md` §4 | 含 6 列表格的 Markdown 在窄窗下的截图（缩到 900 宽再抓） | 待取证 |
| 图片发送前缩图的真实效果 | 同文 §5 | 一张 >1 MiB 照片附加后的 `MetaText`（应显示「已缩图」与目标像素）与 agent 侧收到的字节数 | 待取证 |
| worker 面板附图的真机粘贴（Ctrl+V 位图 / 拖入文件 → worker 回合带上图片） | `done/2026-12-15-chatacp-batch-worker-agent-digest.md` §1 | 一次前台桌面回归：粘贴后 chip 出现、回合请求里带 image 块 | 待取证 |
| cron `runAgent` 段的真实 agent 回路（脚本失败 → agent 读日志 → 卡片写 agent 结论） | 同文 §2 | 真实 agent + 一个会失败的脚本，核对卡片正文是 agent 的话而不是 exit 码 | 待取证 |
| 压缩日志合并进 `store.md` 的真实 LLM 效果（40k 目标 / 80k 硬上限 / 分批） | 同文 §4 | 真实 `wci.llm` + 一份 >10 条的日志，核对成品长度与章节结构 | 待取证 |

## 4. 明确不做（not-planned）

| 项 | 决定与来源 |
|---|---|
| dsh 本体、扩展机制、音乐面板 | 2026-11-14 用户决定；原台账四条 `not-planned` 记录，见 `done/parity-gap-backlog.md` |
| Super agent 的 Plan/Execute 模式 | 2026-12-16 用户决定完全不实现，见 `todo/2026-12-16-superagent-grok-build-parity.md` §0 / §4。 |
| 文件面板页签拖拽排序、分屏、Pin、Share、File History、Reopen Editor With | 依赖多窗口或编辑器组，2026-12-03 明确本轮不做，见 `done/2026-12-03-file-panel-menus-reveal.md` §1 / §5 |
| 终端 `terminal_send` | ~~2026-11-20 设计决策第 2 条明确不做~~ → **2026-12-10 第 3 轮复核裁决作废**：总纲 §3.3 F5 要求完整 CLI 面，已实现 `terminal.send`（`HostToolBridge.TerminalTools` + `CoaxCli` 别名 + `CoaxIpcContract.Tools.TerminalSend`），旧 not-planned 决定不再适用，见 `done/2026-12-10-coax-refactor-plan.md` §10.3 第 3 轮。 |

## 5. 文件引用 / Grok 工具结果 / 回合快照

来源：`done/2026-12-04-file-refs-grok-tool-results-turn-history.md`。当前状态：需求 1 / 2 与 base→end 回合快照均已落地（2026-12-10）；剩余证据缺口见本表 §3。

| 项 | 内容 | 状态 |
|---|---|---|
| 回合快照口径 | 用户发送时提交 base，回合完成时提交 end，台账与面板用 base→end；同批修复恢复守卫与 HEAD/state 回移 | 已完成（`TurnHistoryService` base/end 配对，`TurnHistoryServiceTests` 17 例） |

## 6. 折叠态会话流时序

来源：`done/2026-12-07-fold-collapse-chronological-order.md`。用户口径：折叠时仍按到达时序显示「工具调用 → 思考 → 工具调用」。

| 项 | 内容 | 状态 |
|---|---|---|
| 折叠不改变行序 | 思考随同族工具组一起折叠，组收起只显示组头；展开后按到达序号恢复「工具 → 思考 → 工具」交错顺序；两条工具调用之间最多一条思考，相邻思考合并 | 已完成（2026-12-07 `fold-thought-group-loop` PASS） |

## 7. 会话流滚动稳定

来源：`done/2026-12-07-transcript-scroll-stability.md`。用户口径：点击折叠、展开、滚轮、上下拖动不得出现视口跳转。

| 项 | 内容 | 状态 |
|---|---|---|
| 点击 / 滚轮 / 拖动不跳 | 用户滚动输入立即结束布局锚定；锚点只在可信几何上写；折叠只局部重整；extent 漂移收敛 | 已完成（2026-12-08 mock 真实宿主探针；`-Live` 待用户验收） |

## 8. 内存架构（2026-12-08）

来源：`done/2026-12-08-coax-memory-vs-dsh-zcode.md` §4；落地明细见 `done/2026-12-08-coax-memory-round2.md`。

| 项 | 内容 | 状态 |
|---|---|---|
| 工具正文预览有界 | 落盘后预览只读首尾 16K 字符，不再整段持有 | 已完成（`ToolOutputStoreTests` 9 例） |
| 裁剪档案落盘 | 档案 NDJSON 按段落盘，「显示更早」异步读回 | 已完成（`COAX_PROBE_VISUAL` archived 3937 → revealed 400/800） |
| 每会话字节配额 | 32 MiB / 会话，256 MiB / 客户端，接进 `ProcessBudget` 租约 | 已完成（`ProcessBudgetTests` 8 例；`COAX_PROBE_SESSIONS` bytes=32/256MiB） |
| 图片硬上限 | 共享缓存 16 MiB / 10 条，无可淘汰时拒收 | 已完成 |
| 摘要第三态 | 大输出「裁剪 → 落盘 → 摘要」的最后一层 | 已完成（`summary.probe.txt`：3000 轮裁到 400 行，摘要块可见） |
| 会话级工具正文合计配额 | 单行 8M 之外再加会话合计 8M，超限从最旧行强制落盘 | 已完成（`EnforceToolOutputBudget`） |
| 持久会话日志 | 跨重启 NDJSON 投影，重启回填、「显示更早」读日志不消费 | 已完成（`Coax.Spike journal` 7/7；`journal-restart.txt`） |
| 原生侧预算 | 渲染表面 / 字体 / JIT 计数与降级 | 不做（2026-12-08 决定：原生侧只作诊断列） |
| ACP 内核移出 UI 进程 | agent stdio 与生命周期交给 `Coax.AcpHost` | 已完成（`Coax.Spike host` 10/10，含宿主崩溃恢复） |
| 启动期面板延迟构造 | 文件树 / 查看器 / 源代码管理 / VPN / 自动化面板首访构造 | 已完成 |
| 整改前后同场景基线 | 私有提交 + 首次输入 / 滚动延迟 | 已完成（`ab-baseline.txt`，三场景 ±3% 启动峰值） |

## 9. 三栈内存 / 性能对比（2026-12-08）

来源：`done/2026-12-08-three-stack-memory-benchmark.md`。状态：三套样例、采样器与分析脚本已落地；六格矩阵与 A 链结果见该文 §8。COAX 内部 C 链与 DSH 未测。

| 项 | 内容 | 状态 |
|---|---|---|
| 三栈基准执行 | 按该文 §6 的分阶段计划搭样例与采样器，跑空壳试点 → 全矩阵，产出归因判定 | 已完成核心矩阵（3 次重复）；C 链 / DSH / 帧指标待补 |

## 10. 会话流「显示更早」计数（2026-12-08）

来源：`deprecated/2026-12-08-history-banner-phantom-count.md`。**已关闭**：`SessionJournal` 随会话历史改读 Grok 档案删除，`ArchivedRemaining` 只计会话内档案；下表仅留档。

| 项 | 内容 | 状态 |
|---|---|---|
| 日志去重行数 | `SessionJournal` 维护 distinct `Seq` 计数，`JournalRemaining` / `ArchivedRemaining` 改用严格早于 `Rows.Min(Seq)` 的去重行数 | 已关闭 |
| 减少重复写入 | `JournalTurnTail` 只写变化过的行，裁剪最终快照内容相同时跳过 | 已关闭 |
| 回归 | `Coax.Spike journal` 加去重计数断言；mock 新会话一轮后 `HasEarlier=false` | 已关闭 |

## 11. 探针反馈环（2026-12-09）

来源：`done/2026-12-09-probe-feedback-loop.md`；剩余项原见 `deprecated/2026-12-10-probe-headless-assertions.md`（2026-12-12 按归档规则丢弃）。P0-1 / P0-2 / P1-4 / P1-5 已落地；用户同日决定 `AGENT.md` 默认不跑探针与 Spike。

| 项 | 内容 | 状态 |
|---|---|---|
| P0-3 headless 布局 / 滚动断言 | headless `AppBuilder` + 真实 `MainWindow`，feed 脚本化 updates，单场景 5–10 s；先做可行性 | 已丢弃（2026-12-12，未开工） |
| 单次探针 ≤ 40 s | fold 快档实测约 140 s；大头是探针内部固定等待与虚拟化实现轮询；按比例缩放等待会在 `thought.end` 上产生假红 | 已丢弃（2026-12-12，未达成） |

## 12. 维护方式

- 新待实现项先写进对应设计文档，再在本表占一行；本表不复制设计细节。
- 验收缺口补齐后，把证据路径写回来源文档，再删除本表行。
- 优先级沿用设计文档的 P0 / P1 / P2；未排期的后续期用 N 编号。
