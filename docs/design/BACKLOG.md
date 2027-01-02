# 待实现总账（BACKLOG）

> 更新：2027-01-02（登记亮色主题参考调研与视觉基线 TODO 入口）。只收两类项：方案已定但代码未落地；实现已落地但验收证据缺失。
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
| `done/2026-12-12-memory-architecture-todo.md` | 内存架构（2026-12-16 归档）：P1 三项性能门槛 / P2 行模型原语化 / P3 增量解析 / P4 原生归属 / P5 真实 3 天长跑 | 主目标已落地，验收在 2026-12-16 结束，结论见该文 §11；残余项逐条列在 §2.13 |
| `done/2026-12-14-avalonia-row-memory-1.5x-todo.md` | 折叠思考预览只整形切片（row-memory） | 已落地 2026-12-14，见 §7.11；fold 探针 26,202 → 16,244（ratio 0.62）；未测 1 GB `priv`；用户提示头段未做 |
| `done/2026-12-14-avalonia-row-memory-1.5x-todo.md` | 长段行窗口化（row-memory） | 待评估：先做原型测量，不达标放弃 |
| `deprecated/2026-12-12-perf-cpu-memory-vs-dsh-todo.md` | 已归档（2026-12-16）：P1-4 诊断导出落地；P0-3 / P1-2 / P1-5 并入内存文档；其余见其 §7 | 见该文 §7 归档裁决 |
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

来源：`done/2026-12-16-superagent-grok-build-parity.md`（由首轮上下文用量工作单扩写，2026-12-16 归档）。
只列需要跨批次跟踪的项；MAF/自研归属与完整矩阵见该文 §4 / §5。

| 项 | 来源 | 状态 |
|---|---|---|
| Cache 命中率行常显 + `message_delta` 输入合并 | 同文 §7 | B0 已实现（面板行常显 + 传输层合并） |
| 自动上下文压缩（MAF 压缩管线 + schema v3 压缩卡） | 同文 §8 | B1 已落地（`SuperagentCompactionTests` 4 例；`superagent` 探针 SA10 压缩卡 19/19） |
| `AgentSession` 持有 / 序列化与 `ChatClientAgentOptions` 注入 | 同文 §5.3 | B0 已落地（`_agentSession` + `AgentSessionJson`） |
| 工具审批卡（当前基本不使用） | 同文 §6 B3 | 后续期，见 §2.12 |
| 命令面 P1（会话 / Automation / 工作流 / TODO / 聊天） | 同文 §6 B2 | 已完成（51 条命令；`SuperagentCommandSurfaceTests` 4 例） |
| 命令面 P2（工作区 / 视图 / 终端 / 文件 / SCM / 设置） | 同文 §6 B3 | 后续期，见 §2.12 |
| 后台任务 / Loop（`LoopAgent` + 循环求值器） | 同文 §6 B4 | 后续期，见 §2.12 |
| 文件记忆 / 技能 / 评估（MAF providers） | 同文 §6 B5 | 后续期，见 §2.12 |

## 2.10 Markdown 单控件（纯 TextLayout，2026-12-16）

来源：`done/2026-12-16-markdownview-textlayout-todo.md`（2026-12-16 归档：实现已落地，验收缺口见 §3）。参考 `centwon/AvaloniaRichEditor`，把每条输出 / 思考正文收敛成一个自绘 `MarkdownView`。

| 项 | 状态 |
|---|---|
| 解析器抽出（`MarkdownParser`）+ 块模型 | 已实现（验收见 done 文档） |
| 纯 `TextLayout` 排版 / 绘制 / 高度缓存 / 块起点裁剪 | 已实现（验收见 done 文档） |
| 代码围栏 / 表格 / 图片 / 公式 / Mermaid / JSON 自绘 | 已实现（验收见 done 文档） |
| 跨目标选区协调器（`ITranscriptTextTarget`）与复制格式 | 已实现（验收见 done 文档） |
| PF4 / 增量 / 分片流式对账 | 已实现（验收见 done 文档） |
| 探针 / 单测 / 内存 A/B / 无障碍收口，删除旧 `MarkdownBlock` | 已实现（验收见 done 文档） |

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

## 2.12 后续期（本轮不做，2026-12-16）

Super agent 的授权域 / 工具审批与可选能力不进入本轮；命令、审计与审批口径见
`done/2026-12-15-coax-superagent-command-surface.md` 与 `done/2026-12-16-superagent-grok-build-parity.md`。

| 项 | 来源 | 状态 |
|---|---|---|
| P2 授权域：工作区增删改、终端执行、文件写、SCM 写、设置修改 | 命令面 §3 | 权限卡与逐条审批已落地（2026-12-29，见 `2026-12-29-superagent-permission-card.md`）；「本轮授权」/ 一次性票据 / 按工具+参数免问仍待做 |
| 工具审批（`ToolApprovalAgent` / `ApprovalRequiredAIFunction`） | 对标文档 §5 / §6 B3 | 与 P2 同批 |
| 后台任务 / Loop、技能 / 评估；文件记忆写（捕获 / dream） | 对标文档 §6 B4 / B5 | 记忆读取已落地（2026-12-18：`memory_list` / `memory_get` / `memory_search`，只读 Grok memory-v2）；其余按需再评估 |
| Super 子 agent 并行、会话 fork / rewind / export | 对标文档 §4.1 / §4.2 | P2 评估 |

## 2.13 内存架构残余（2026-12-16 归档）

来源：`done/2026-12-12-memory-architecture-todo.md` §11。主目标（唯一源、删双档案、稀疏索引 + 分块读、工具正文落盘）已落地；下表是仍未完成与未验证的项，按该文 §9.2 的证据门槛排序。

| 项 | 内容 | 状态 / 门槛 |
|---|---|---|
| P5 长跑峰值 | 真实 agent 8 h × 3 天，整点读 `memory-*.log` | 未验证：现有读数峰值 `priv` 786–1097 MB，门槛 <600 MB；需要实发额度与连续实例 |
| P1 首帧 ≤16 ms | 同一 225 MB 级会话前 / 中 / 后三段，5 次中位数 + MAD | 未达：实测 15.0–134.4 ms；阻塞在单条事件 JSON 解析与行物化 |
| P1 >4 MB 分配为 0 | 真实宿主进程的 `GCAllocationTick` 事件级证据 | 未验证：读页相位 `maxEvent=154,008 B`，进程级未取证 |
| P2 `RenderRow` 原语化 | 历史行只读切片，不再建每行对象图 | 未开始：先取 IL 实例 `dotnet-gcdump` 存活对象排名（`RowObjectBytes` 4 KB/行 × 1899 行 ≈ 7.6 MB，行壳不是 `heap` 主体） |
| P3 全量增量解析 | 工具 / 计划 / 图片 / JSON 分片进 `Utf8JsonReader`，移除 `LOHThreshold` 补丁 | 未开始：先做同会话 A/B；两轮 `LOHThreshold` 回默认 A/B 都是收益不成立 |
| P4 原生归属 | 终端回滚环形文件、图片纹理直通、合成面 / 后端 A/B | 部分完成：渲染后端 A/B（软件 / ANGLE / Vulkan）与 `vmregions` / `private-by-module` 模块分解见 `done/2026-12-17-style-frame-attribution-todo.md` §4.3、§2.4；终端回滚与图片纹理直通未做 |
| 会话驻留策略 | 非活跃工作区释放行，切回按视口重建 | 待取证：冷启动首小时 `sessions/rows/chars` 与 `priv` 对照 |
| 压缩 / 碎片复测 | §10 三项修复后的 `lastPause` ≤150 ms、`frag` ≤60 MB、`realized` 约 2 屏 | 单测已绿（`RowModelStatsTests` / `MemoryGuardCompactTests`）；真实会话读数未取 |

## 2.14 自动化目标直选 Super Agent（2026-12-16；2026-12-18 归档）

来源：`done/2026-12-16-automation-superagent-target.md`。已落地并验收：`Superagent*` 单测 162 通过（AOT 修复后 163）、`probe.ps1 shot automation-super -Full` 7/7、AOT 独立包探针 18/18。剩余后续项：

| 项 | 内容 | 状态 |
|---|---|---|
| 队列展示与手动派发 | 自动化页展示等待派发条数（「N 条等待派发」）与「立即派发」命令（原文档 §5 P1 / §8 P2） | 未实现 |

## 2.15 Primary 回合飞书推送与定时启停（2026-12-17；2026-12-18 归档）

来源：`done/2026-12-17-feishu-notification-channels-schedule.md`。三任务模型、跨工作区脚本绝对路径校验、`jobToggle` 动作与通知渠道并列面板已落地；两工程编译 0 error；真实飞书 OpenAPI 送达 `via=openapi` 与回环 webhook 投递已验证；旧版全局通知开关设计已删除。

剩余验收缺口见 §3（单测用例、探针、渠道面板真实宿主目视、三工作区端到端与 21:00 / 10:00 到点翻转）。P2 未做：`script` 二次加工入口、启动时按当前时间对齐任务 1 状态。

## 2.16 内存峰值 ≤500 MB（2026-12-16；2026-12-18 归档）

来源：`done/2026-12-16-memory-peak-500mb-todo.md`、`done/2026-12-17-style-frame-attribution-todo.md`。主目标已落地：整档重放（55.8 MB / 1,600 行 / 672 万字符）改动前基线 725 MB → 软件光栅 299（IL）/ 268（AOT）、GPU 435 MB；补丁以本地 NuGet 包 `Avalonia 12.1.4.1` 接入 IL 与 AOT。基线现场（2802b4d，pid 110920）`privPeak=1097` MB；测试与取证全程 mock、零额度。2026-12-23 订正：同构建 `diff-5k` 实测软件光栅两项滚动门禁超阈值（DP1d / DP3），默认渲染后端保持 ANGLE（`AngleEgl` 优先，失败回退 `Software`），`COAX_RENDER=software` 为可选低内存模式（约省 95 MB priv、GPU 0），见 `done/2026-12-23-gpu-render-perf-optimization.md`。

| 项 | 内容 | 状态 |
|---|---|---|
| S0 余项 | 空闲 10 分钟 / 切工作区 / 图片 / 终端 4 个对账点；B6 UI 分配 churn 拆解 | 未做 |
| S3 长跑 | 8 h 单次 → 3 天连续 mock 回放，`privPeak` 与区间 `privMax` ≤500 MB | 未开始：已有 30 分钟现场口径 325 MB、1,200 s 319/325 MB |
| S4 验收 | 用户无感逐项对照与截图；`md-cards` 探针 4/5、`source-control` 不完整、`panes` 挂起、`plain-long` 831 s 提前退出 | 部分完成，余项见 §3 |

## 2.17 Grok leader 未使用会话关闭（2026-12-18 归档）

来源：`done/2026-12-18-grok-leader-close-unused-sessions.md`。关闭页签 / 重启 / 回收 / 启动失败回滚 / 删除 / 关窗退出已接入 `session/close`（单次 1500 ms，关窗按工作区与会话并行），`CanClose` 以 claim 文件判定属主。已落地验收：`build.ps1 -Dev -Fast` 0/0、定向单测 23 通过、Spike r3 `R3-LEADER-CLOSE-*` PASS。剩余：

| 项 | 内容 | 状态 |
|---|---|---|
| P2 崩溃孤儿兜底清扫 | §5.6：读 leader `x.ai/sessions/list` 对「有 claim 且已 released / 属主 pid 已死、无外来活 takeover」的 resident 会话提供手动清扫入口（复用 `GrokLeaderControl`，无 claim 只列提示，不在启动时自动跑） | 未实现 |
| 视图模型层生命周期单测 | §7.1：关闭页签 / 回收 / 重启 / 退出并行 close 的顺序与 `CanClose=false` 跳过、删除流，目前靠代码走查与单测契约覆盖 | 待补 |

## 2.18 跨领域架构评审与缺陷排查（2026-12-18）

来源：`todo/2026-12-18-cross-domain-architecture-review.md`。只优化已有功能、不新增功能；2026-12-18 B0 已实施（单测 792 例全绿，superagent / automation-super 探针全绿，其余探针 / Spike 未运行）；同日 B1-A（B1-1、B1-2 与 B0 放宽项收口：终端 env 白名单、agent 侧 `--always-approve`、一次性审批票据评估）已实施（2026-12-18；复审整改 b1a-fix-2 后 desktop 单测 851 例 / server 单测 634 例全绿，`ui-surface` / `automation-super` / `superagent` / `filetree` fast 探针全绿，其余探针 / Spike / AOT 未运行）；B1-B（B1-3、B1-5 与前批残留 P2 收口）已实施（2026-12-19；desktop 单测 924 例 / server 单测 634 例全绿，`ui-surface` / `automation-super` / `superagent` / `filetree` fast 探针全绿，其余探针 / Spike / AOT 未运行）；B1-C（B1-4 P-02…P-06、`Agents` 只读缓存与残留 P2-1…P2-11 收口）已实施并通过复审整改 b1c-fix-2（2026-12-19；desktop 单测 973 例 / server 单测 641 例全绿，同一组 fast 探针全绿，其余探针 / Spike / AOT 未运行）；B2-A（B2-1、B2-2：C-01…C-04）已实施并通过复审整改 b2a-fix-2（2026-12-19；desktop 单测 994 例 / server 单测 643 例全绿，`superagent` / `automation-super` fast 探针全绿，其余探针 / Spike / AOT 未运行）；B2-B（B2-3、B2-4：C-05…C-07、T-01…T-03）已实施（2026-12-19；desktop 单测 1020 例 / server 单测 643 例全绿，`fold` 36/36 与 `terminal-soak` fast 探针全绿，`fold -Full`、其余探针 / Spike / AOT 未运行）；B2-C1（B2-5、B2-6：C-08…C-10、C-18…C-22 与 `RowMemoryTests` 测量稳定化）已实施并通过复审整改 b2c1-fix-3（2026-12-19；desktop 单测 1043 例 / server 单测 643 例全绿，`superagent` 20/20 与 `automation-super` 7/7 fast 探针全绿，其余探针 / Spike / AOT 未运行）；B2-C2（B2-7：C-23…C-25 与前批残留 P2 收口）已实施并通过复审整改 b2c2-fix-2（2026-12-19；desktop 单测 1067 例 / server 单测 643 例全绿，`superagent` 20/20、`automation-super` 7/7 与 `sessions` 10/10 fast 探针全绿，`fold -Full`、其余探针 / Spike / AOT 未运行）；B2-D（B2-8：X-03、X-04、X-06 与前批残留 P2-3 小修、`RowMemoryTests` 偶发登记）已实施并通过复审整改 b2d-fix-2（2026-12-19；desktop 单测 1090 例（连续三次全绿）/ server 单测 643 例（未触及 server，未重跑）全绿，`ui-surface` 28/28、`keys` 4/4、`automation-super` 7/7 fast 探针全绿，`ui-surface -Full` 28/28、`todo` 7/7 留证；Tab 遍历 / 读屏 / `r` 无目标 toast / 真实宿主交互待运行验证）；B3-A（B3-1…B3-4：C-11、C-12、C-14、C-15、T-04、T-05(a)、S-16 与 B1 持久化回归复核）已实施并通过复审整改 b3a-fix-2（2026-12-19；b3a-fix-2 补 C-15 恢复成功 / 建会话失败释放点与 Dispose 迟到异常观察 / WakeIndex 竞态、C-14 流式超时只覆盖发送 + 响应头并补超时诊断、C-12 闸门拆解竞态 / 单创建路径 / 删除 `_writeLock`、T-05 宿主侧口径文档与注释笔误、文件末尾换行；desktop 单测 1156 例 / server 单测 650 例全绿，`terminal-pages` 1/1、`superagent` 20/20、`automation-super` 7/7 fast 探针 exit 0；`fold -Full` / `terminal-soak` / Spike / AOT / 真实宿主交互未运行；T-05 宿主级重启待用户确认）；B3-B（B3-5：C-26、C-27、C-28 与 B3-A 残留 P2 收口）已实施并通过复审整改 b3b-fix-2（2026-12-19；b3b-fix-2 取消 Background 同 source 跨生产者合并、超限丢弃回调 `onDropped` 与刷新门闩复位、压缩不支持终态；desktop 单测 1183 例 / server 单测 650 例全绿，`superagent` 20/20、`automation-super` 7/7、`sessions` 10/10 fast 探针 exit 0；`fold -Full` / `terminal-soak` / 其余探针 / Spike / AOT / 真实宿主交互未运行），B3-C1（B3-6 前半：U-07、U-08、U-09 与 `RowMemoryTests` 稳定化、B3-B 残留小项）已实施并通过复审整改 b3c1-fix-2（2026-12-19；b3c1-fix-2 自选选区补稳定标识与重建复位、文档测试缝 / 行号订正；desktop 单测 1200 例 / server 单测 650 例（未触及 server，未重跑）全绿，`selection` 2/2、`md-cards` 5/5、`superagent` 20/20 fast 探针 exit 0；`fold -Full` / `terminal-soak` / 其余探针 / Spike / AOT / 真实宿主交互未运行），B3-C2（B3-6 后半：U-10、U-11、U-12）已实施并通过复审整改 b3c2-fix-2（2026-12-19；b3c2-fix-2 流式追加保留交互状态、追加分支清 `_visibleButtons` 并只丢弃失效悬停 / 抓条引用，非追加重建 / 主题 / 字体 / 宽度 / detach 全量复位，`CreateHandCursor` 补诊断兜底与 `ButtonLayouts` 共享缓冲区约束注释；desktop 单测 1216 例（连续两次全绿）/ server 单测 650 例（未触及 server，未重跑）全绿，`md-cards` 5/5、`selection` 2/2、`superagent` 20/20 fast 探针 exit 0，另跑 `ui-surface` 28/28、`a11y` 2/2、`fold` 36/36、`keys` 4/4；`fold -Full` / `terminal-soak` / 其余探针 / Spike / AOT / 真实宿主交互未运行），B3-D1（B3-7 前半：U-13、U-14、U-15、U-16、U-17 与 B3-C2 文档收口）已实施（2026-12-19；desktop 单测 1246 例（连续两次全绿）/ server 单测 650 例（未触及 server，未重跑）全绿，`md-cards` 5/5、`selection` 2/2、`a11y` 2/2 fast 探针 exit 0；`fold -Full` / `terminal-soak` / 其余探针 / Spike / AOT / 真实宿主交互未运行），B3-D2（B3-7 后半：U-18、U-19、U-20 与 B3-D1 残留 P2 收口）已实施（2026-12-20；`SameEntrySet` O(m)、`ReorderEntries` 序一致零 `Move`、`AppendDisplayRow` 尾部 run 局部规范化；`MarkdownView` 高度与布局分离 / 按可见范围裁剪 / 宽度戳记保留高度 / 命中率 trace；`ToolOutputReleaseRegistry` 观察后台释放与退出 2 s 有界等待；`LoadEarlierForAsync` 插入失败回滚；`IncrementalAnsiText` 待定 ESC 重配对修正；desktop 单测 1246 → 1264 例连续两次全绿（复审整改 b3d2-fix-2 后 1267 例、foldfix-1 修 `RowHeightCache.Record` 当前块前缀更新后 1269 例连续两次全绿；`TryHitEntryFull` 命中全量回退限定指针所在块 ±2 与未测量期只读缓存兜底、`IncrementalAnsiText` 待定尾部同受 4096 上限），`md-cards` 5/5、`selection` 2/2、`superagent` 20/20 fast 探针 exit 0；fast 探针 `fold` 36/36、`md-cards` 5/5、`selection` 2/2、`superagent` 20/20、`a11y` 2/2 exit 0；`fold -Full` / `terminal-soak` / 其余探针 / Spike / AOT / 真实宿主交互未运行），B3-8（X-01、X-02、X-05、X-07、X-08、X-14、X-15）已实施并通过复审整改 b3e-fix-2（2026-12-20；`NavEntry` 单一导航清单、术语与空态文案统一、ToolTip / 无障碍名与左栏过滤、上下文用量键盘可达（Enter / Space）与复制 / Esc 归焦、`CoaxLoadingWorkspaceText` 与通用空态建议、诊断节默认折叠与归因门控；b3e-fix-2 修进入 Super 后入口未读角标清零（P1-1）、补 Space 与未读角标探针断言、X-05 `.exe` 扫描白名单、工具说明 / 注释去旧称、X-15 文档订正；desktop 1269 → 1280 例（两次全量各 1 例既有偶发失败，单独重跑通过）→ b3e-fix-2 后 1281 例（首轮 1 例既有偶发失败，单独重跑通过后连续两次全量全绿；阈值与断言未改），fast 探针 `ui-surface` 29/29、`a11y` 2/2、`keys` 4/4、`todo` 7/7、`automation-super` 7/7、`filetree` 12/12、`superagent` 21/21、`context-panel` 12/12 exit 0，`ui-surface -Full` 29/29 重跑留证 `artifacts/probe/b3-8-ui-surface`；真实宿主 / 读屏 / 三档窄窗未运行；B4-A 订正 b3e-fix-2 记录：`SuperagentTools.cs:198` 为启停作业说明，旧称实际位于 `:194-196` / `:793` / `:830` 与 `SuperagentAutomationCapability.cs:119`，已由 B4-A 统一为「主回合 / 主作业」并补 X-15 / 计数口径）；B4-A（B4-1：U-01、U-02；B4-4：C-13、U-04 与 B3-8 残留 P2 收口）已实施（2026-12-20；`COAX_PROBE` 条件编译隔离 38 个探针文件 + 非探针构建移除 `ProbeSummary.cs` / `CardProbes.cs`、拆出 `MainWindowViewModel.Runtime.cs`、`Program.cs` 34 条声明式参数表与 `--`、`ScheduleExit` 静态定时器、C-13 订阅 / 定时器 / CTS 收口、`UiEventHandler` + 生产 `async void` 全量 try/catch、`SuperagentTools.cs` 术语统一；desktop 1280 → 1302 例连续两次全绿（b4a-fix-3 后 1303 例连续两次全绿），fast 探针 `superagent` 21/21、`automation-super` 7/7、`ui-surface` 29/29、`fold` 36/36 exit 0，生产 DLL 无探针类型；b4a-fix-2 修 `run.ps1 -Shot` 探针链路（自动构建 / 运行探针产物 exit 0，非探针产物与生产 `--shot` 退出码 2 快速失败）、`AutomationService` 跳过文案统一「主回合」、`TerminalParityProbe.cs` 行尾归一、C-13 测试去固定等待；b4a-fix-3 修 `Coax.Spike` `terminal-control-parity` 走探针影子产物（实跑产出 `parity.txt` 17 PASS / 2 FAIL / 4 N/A，2 项耗时预算断言在本机未过）、`ApplyFilter` / `QueueCrossWorkspaceSearch` 外层 catch 与源码扫描收紧、非 `--shot*` 取证开关范围残余登记、§1.1 行数回填（150,031）；未触及 server，server 单测未重跑；AOT 对照 / 其余探针 / Spike / 真实宿主交互待运行验证）；B4-B（B4-7：X-09、X-10、X-11、X-12、X-13）已实施（2026-12-21；9 个类 / 11 处 `:focus-visible` + `CoaxFocusVisibleBrush` / `CoaxFocusVisibleThickness`；`AccessibilityNames.Apply` 扩至清单控件与主树 5 个集合变更合并补名、六视图 57 个稳定 `AutomationId`；`CoaxFsBadge` / `CoaxFsCaption` / `CoaxFsMonoSmall` / `CoaxFsBrand` 令牌，Views 属性型 37 / < 11px Setter 67 处收口、214 处 ≥ 11px 白名单；`CoaxPalette` 阴影 / 遮罩 / 文件类型色 / 关闭悬停 / 头像前景令牌，Views / Themes 去注释 `#hex` 清零；`.noMotion` 类祖先覆盖空态呼吸 / 残留过渡 / `StartupVeil`，`toast` `.motion` 与 `spin` 类驱动；desktop 单测 1303 → 1308 例连续两次全绿，fast 探针 `a11y` 6/6、`keys` 4/4、`md-cards` 5/5、`selection` 2/2、`superagent` 21/21、`fold` 36/36 exit 0，`ui-surface -Full` 29/29 留证 `artifacts/probe/b4-b-ui-surface`；真实宿主 Tab / 读屏 / 关闭动效截图 / X-12 像素对照 / AOT 待运行验证）；B4-C（B4-5：U-03、U-05、U-06；B4-6：§3.9 契约一致性）已实施（2026-12-21；U-03 面板 / 行 / Markdown 标题 peer 与受控播报，`a11y` 8/8 + `ui-surface -Full` 30/30；U-05 `MemoryPolicy` / `MemoryGuardHost` / `COAX_MEM_DIAG` 诊断守卫 / `Stop()`，`MemoryPolicyTests` 2 例 + `MemoryGuardStopTests` 3 例；U-06 `MainWindow.axaml` 拆出 `Scoped.Inspector.axaml` / `Scoped.Workflow.axaml` / `MainWindow.Resources.axaml` 与 6 个 C# 文件各拆 2 个辅助文件，逐步 `ui-surface -Full` 30/30 结构等价；B4-6 新增 `CrossStackContractTests` 4 例 + server `WritePipelineTests.ReadTextFile_HasNoWorkspaceGate_KnownGapPinned`；desktop 单测 1308 → 1321 例连续两次全绿，server 单测 651 例全绿，fast 探针 `ui-surface` 30/30、`a11y` 8/8、`keys` 4/4、`md-cards` 5/5、`selection` 2/2、`superagent` 21/21、`fold` 36/36 exit 0；未验证：真实读屏朗读、内存峰值读数、像素级对照、AOT 对照；未做：统一日志脱敏原语、读路径工作区门、`AtomicFile` 合并、终端桥统一）。B4-D（B4-2：§3.2 组合根与依赖注入；B4-3：§3.3 会话与连接状态机拆分）已实施（2026-12-21；`AutomationCronHost` / `AppShutdown` 关闭顺序表 / `QuickOpenService.EnsureInitialized` / `AutomationService.ResetForTest` / `SessionControllerFactory` 注入与五个窄接口 / `GrokSession` 拆为 `Grok/GrokConnection.cs` + `Grok/GrokSessionState.cs` + 门面，公共 API 不变；desktop 单测 1321 → 1334 例连续两次全绿，server 单测 651 例全绿，fast 探针 `ui-surface` 30/30、`a11y` 8/8、`keys` 4/4、`md-cards` 5/5、`selection` 2/2、`superagent` 21/21、`fold` 36/36、`todo` 7/7、`filetree` 12/12 exit 0，`ui-surface -Full` 30/30 留证 `artifacts/probe/b4-d-ui-surface-full`；B4-D 复审整改 b4d-fix-2（2026-12-21）闭环 P1-1（关闭顺序改为 `sessions → acp-host`）、P2-1（`SetCurrent` 替换前停旧计时器）与 P2-2（锚点订正），desktop 单测 1338 例连续两次全绿 / server 单测 651 例全绿，9 个 fast 探针与 `ui-surface -Full` 30/30 留证 `artifacts/probe/b4d-fix2-ui-surface-full`；B4 路线图条目全部实施；放宽项与未验证项见该文 §3.2 / §3.3 / §7）。按路线图分 B0–B4，验收证据与逐条机制见该文 §4、§5；含 UI 布局、设计与易用性专栏（§2.8、§2.9、§3.10、§4.7，缺陷 X-01…X-15）。

| 批次 | 条目 | 改动要点 | 验收方式 | 状态 |
|---|---|---|---|---|
| B0 | S-01、S-02、P-01、S-03、C-16、C-17 | 授权门禁、破坏性命令、共享配置原子写、默认拒绝的权限选择器、`SendAsync` 原子回合槽与 `DrainQueueAsync` 单飞 | 单测（`Destructive` 未审批被拒、并发发送 / 排空、损坏隔离）+ `superagent` / `automation-super` 探针 + 审计日志 | 已实施（2026-12-18；探针 / Spike 未运行；一次性审批票据为待用户确认放宽项、agent 侧 `--always-approve`、`Agents` 缓存归 B1） |
| B1 | S-04~S-15、P-02~P-06 | 本地信任边界（`LocalEndpointPolicy`、`WorkspacePolicy`、BrowserCdp / OSC 策略）与 `PersistStore` 统一；含 B0 放宽 / 归后续项：一次性审批票据、agent 侧 `--always-approve`、终端 env 白名单、`Agents` 只读缓存 | 拒绝路径单测 + 故障注入 + 既有探针 | 已实施（B1-A 2026-12-18 并完成复审整改 b1a-fix-2；B1-B 2026-12-19；B1-C 2026-12-19 收口 B1-4 与残留 P2-1…P2-11 并完成复审整改 b1c-fix-2（P1-1 / P1-2 / P2-3）：desktop 973 例 / server 641 例单测全绿，四项 fast 探针全绿；残留：一次性审批票据不实施为放宽项、清单 ACL 收紧、BrowserCdp 端口 TOCTOU、`SuperagentStore` 保留页内锁、掉电 / 强杀与真实宿主行为待运行验证） |
| B2 | C-01~C-10、C-18~C-25、T-01~T-03、X-03、X-04、X-06 | 会话正确性与生命周期、队列锁外 IO / 封口释放、休眠回收、终端阻塞消除；设置面板分节 / 过滤 / 开关语义与键名收口、快捷键清单与命令面板键位、TODO / 自动化 / 通知渠道删除确认 | 多会话与生命周期单测 + `probe.ps1 shot fold -Full` + Spike `r2`（推送前全量）+ 终端长跑 + 设置卡截图 / 快捷键单测 / 删除确认回归 | 部分实施：B2-A（B2-1、B2-2：C-01 取消按会话过滤与上下文窗口单飞缓存、C-02 回放固定窗 + 10 秒上限与宿主恢复路径复位抑制标志、C-03 宿主确定性失败立即抛出与路径推导、C-04 Superagent 原子回合槽 / CTS / 串行写队列与失败可见 / 自动继续加锁）已实施并通过复审整改 b2a-fix-2（2026-12-19；desktop 994 例 / server 643 例单测全绿，`superagent` 20/20 与 `automation-super` 7/7 fast 探针全绿；`fold -Full`、Spike r2、AOT、真实宿主交互待运行验证）；B2-B（B2-3、B2-4：C-05…C-07、T-01…T-03：队列阈值对调 / 背压短暂让出不写穿 / 增量合并 / 批量 flush / 池化读回；裁剪批量 `RemoveRange` 单次通知 / 增量工具预算 / 门控预算 / `TrimToBytes` 合并估算；老化保留原片号且插队后重计时；扇出队列有界 / 丢最旧 + 截断标记；终端输入有界 Channel + 异步写循环 / 锁不跨 I/O；ConPTY 启动统一回滚）已实施（2026-12-19；desktop 1020 例 / server 643 例单测全绿，`fold` 36/36 与 `terminal-soak` fast 探针全绿；`fold -Full`、Spike r2、AOT、真实宿主交互待运行验证）；B2-C1（B2-5、B2-6：C-08…C-10、C-18…C-22 与 `RowMemoryTests` 测量稳定化：自动化 `BuildContext` 异步 / 整体 30 s 预算 / `Glob` NonBacktracking + 200 ms 超时缓存 / auto-continue 只读缓存 / `LogOwners` 锁外回调；`TaskRunner` / `CronPrecheck` 流式头尾捕获与超时等待读取任务；C-10 9 处 UI 调度器等待与 6 处非 UI 同步等待异步化、桌面同步等待白名单审计；`PendingUpdateQueue` 锁分层 / 后台写线程 / 后台预取 / `TryDequeueReady` / `ClearAndClose` + `Dispose` 唤醒与关闭路径接入；`CreateAsync` `try` 前移统一清理 / `UnhookSession` / `UnregisterRuntime`；`CreateAsync` UI 线程续体与服务状态机；`LoadAsync` 归属优先与 `ClaimLeaderSession` 按工作区取归属表 / 返回 bool；`RowMemoryTests` 存活中位数稳定化）已实施并通过复审整改 b2c1-fix-3（2026-12-19；desktop 1043 例 / server 643 例单测全绿，`superagent` 20/20 与 `automation-super` 7/7 fast 探针全绿；真实宿主交互 / 其余探针 / Spike / AOT 待运行验证）；B2-C2（B2-7：C-23…C-25 与前批残留 P2 收口：休眠范围扩大到所有驻留工作区 / 收尾后采样 / 唤醒按快照定位且成功后才标记 + `finally` 复位 / `HibernationService` 实例化；回收 `_sessionCapGate` 单飞 + `Reclaiming` 生命周期 / 在途回合先取消 / 封口队列 / UI 线程释放行与显示窗口；`SessionRuntime.SessionKey` 全局唯一键覆盖 `MemoryGuard` 与复核键 + `LegacyKey` 双匹配；`FileTreeGitDecorationTests` 稳定化 / `SharedConfig.Save` 缓存失效接线 / `RunResult` 保留原始换行 / server 用例更名 / cron 日志上限接线 / `ScheduleFlushRetry` 8 ms / `DrainAsync` 15 s 保留 / `sessions` 探针断言与 VM 等待修正；b2c2-fix-2 回收失败不空转、拆解后失败收口为已回收并补 4 例失败路径用例）已实施并通过复审整改 b2c2-fix-2（2026-12-19；desktop 1067 例 / server 643 例单测全绿，`superagent` 20/20、`automation-super` 7/7 与 `sessions` 10/10 fast 探针全绿；真实宿主交互 / 其余探针 / Spike / AOT 待运行验证）；B2-D（B2-8：X-03、X-04、X-06 与前批残留 P2-3 小修、`RowMemoryTests` 偶发登记）已实施并通过复审整改 b2d-fix-2（2026-12-19；desktop 1090 例 / server 643 例（未重跑）；fast 探针 `ui-surface` 28/28、`keys` 4/4、`automation-super` 7/7 全绿；Tab 遍历 / 读屏 / `r` 无目标 toast / 真实宿主交互待运行验证） |
| B3 | C-11、C-12、C-14、C-15、C-26~C-28、T-04、T-05、S-16、U-07~U-20、X-01、X-02、X-05、X-07、X-08、X-14、X-15 | 热路径性能、UI 渲染（释放 / 选区 / 流式表格 / 隐藏重建 / 布局缓存）与调度器边界；入口清单与术语统一、空态去内部术语、ToolTip 与左栏过滤、上下文用量键盘可达、诊断事实折叠 | 单测 + 内存读数对照 + 流式分配 / 长会话采样 + `fold` 全量 + AOT 终端场景 + 文案 grep 与截图对照 | 部分实施：B3-A（B3-1…B3-4：C-11、C-12、C-14、C-15、T-04、T-05(a)、S-16 与 B1 持久化回归复核）已实施并通过复审整改 b3a-fix-2（2026-12-19；desktop 1156 例 / server 650 例单测全绿，`terminal-pages` 1/1、`superagent` 20/20、`automation-super` 7/7 fast 探针 exit 0；T-05 宿主级重启待用户确认、`fold -Full` / `terminal-soak` / Spike / AOT / 真实宿主交互待运行验证）；B3-B（B3-5：C-26、C-27、C-28 与 B3-A 残留 P2 收口：调度器队列上限 / 取消项清理 / 超限丢弃回调（不跨生产者合并）/ 单唤醒 / 实例注入与归因、延迟刷新取消、压缩成功推进与退避、压缩不支持终态、`SendDispatchResult` 与 bool 兼容、额度回包校验、自动化任务跟踪、`WorkspaceRuntime` 关闭令牌 / CTS / `ReadOnUiAsync` 收口、预取异常观察、写循环 CTS 释放、坏事件日志限频、S-16 二次 Dispose、`GrokTranscriptLog` 释放后拒绝重开句柄、文档订正）已实施并通过复审整改 b3b-fix-2（2026-12-19；b3b-fix-2 取消 Background 同 source 跨生产者合并、补超限丢弃回调与刷新门闩复位、压缩不支持终态；desktop 1183 例 / server 650 例单测全绿，`superagent` 20/20、`automation-super` 7/7、`sessions` 10/10 fast 探针 exit 0；`fold -Full` / `terminal-soak` / Spike / AOT / 真实宿主交互待运行验证）；B3-C1（B3-6 前半：U-07、U-08、U-09 与 `RowMemoryTests` 稳定化、B3-B 残留小项）已实施并通过复审整改 b3c1-fix-2（2026-12-19；b3c1-fix-2 自选选区补稳定标识与重建复位、文档测试缝 / 行号订正；desktop 1183 → 1200 例 / server 650 例（未触及，未重跑）单测全绿，`selection` / `md-cards` / `superagent` fast 探针 exit 0；`fold -Full` / `terminal-soak` / 其余探针 / Spike / AOT / 真实宿主交互待运行验证）；B3-C2（B3-6 后半：U-10、U-11、U-12）已实施并通过复审整改 b3c2-fix-2（2026-12-19；`ModelRunSource` 起始偏移数组二分 + 游标缓存；`BlockIndexAt` 二分定位与命中 ±1 块窗口（未测量回退全量）；`_visibleButtons` 渲染收集 + `ButtonLayouts` 共享块序按钮序列（共享缓冲区约束注释）；静态 `HandCursor` 仅在 hand 状态变化时写入（`CreateHandCursor` 补 `Trace` 诊断与兜底）；隐藏 / 折叠门控 `_pendingRebuild` + `IsVisible` 静态处理器 + `LayoutUpdated` 采 `IsEffectivelyVisible` 边沿 + attached / detached 统一入口；`ResetParsedState` / `ResetLayoutCache` / `ResetInteractionState` 分组复位（主题 / 字体 / 宽度 / 非追加重建 / detach 全量复位，流式追加经 `ReconcileInteractionAfterRebuild` 只丢弃失效悬停 / 抓条引用并清 `_visibleButtons`）与 `RestartImages` 复用 `ReleaseImages` 归还租约 + `ImageDecoder.ActiveLeasesForTest`；desktop 1200 → 1216 例单测连续两次全绿，`md-cards` / `selection` / `superagent` fast 探针 exit 0，另 `ui-surface` 28/28、`a11y` 2/2、`fold` 36/36、`keys` 4/4；`fold -Full` / `terminal-soak` / 其余探针 / Spike / AOT / 真实宿主交互待运行验证），B3-D1（B3-7 前半：U-13、U-14、U-15、U-16、U-17 与 B3-C2 文档收口）已实施（2026-12-19；流式行增量 ANSI 清洗与围栏续扫缓存；面板删估算 + `RowHeightCache` 分块前缀和 + 展开预算 `MaxRevealedRows = 8_000` 滑动窗口；`TranscriptAutoScroll` 离树门槛 / 复用单定时器 / 事件隔离；`Ctrl+A` 来源过滤与「全选已显示内容」提示；粘性提示节流 / 快照 / 前缀扫描 / presenter 缓存；渐进解析口径与 `CreateHandCursor` 异常分支诊断登记；desktop 单测 1216 → 1246 例连续两次全绿，`md-cards` 5/5、`selection` 2/2、`a11y` 2/2 fast 探针 exit 0；`fold -Full` / `terminal-soak` / 其余探针 / Spike / AOT / 真实宿主交互待运行验证），B3-D2（B3-7 后半：U-18、U-19、U-20 与 B3-D1 残留 P2 收口）已实施（2026-12-20；显示规范化局部化与 `SameEntrySet` O(m)、`ReorderEntries` 零冗余 `Move`；`MarkdownView` 高度与布局分离、布局按可见范围裁剪、宽度戳记保留高度、`md.layout` trace；`ToolOutputReleaseRegistry` 观察 `ToolRow.Dispose` / `ScheduleDelete` 与退出 2 s 有界等待；`LoadEarlierForAsync` 插入失败回滚行 / 预算 / 游标；`IncrementalAnsiText` 待定 ESC 重配对修正与 `_hydrationDueAt` 早到重排；desktop 单测 1264 例连续两次全绿（复审整改 b3d2-fix-2 后 1267 例、foldfix-1 后 1269 例连续两次全绿），`fold` 36/36、`md-cards` 5/5、`selection` 2/2、`superagent` 20/20、`a11y` 2/2 fast 探针 exit 0；`fold -Full` / `terminal-soak` / 其余探针 / Spike / AOT / 真实宿主交互待运行验证），B3-8（X-01、X-02、X-05、X-07、X-08、X-14、X-15：`NavEntry` 单一导航清单驱动 rail / 展开侧栏并删标题区自动化图标；术语与中文标签统一、空态 / 页头去配置路径与内部术语；行尾「⋯」与图标 ToolTip / 无障碍名、左栏 `SidebarFilter` 过滤；上下文用量环形图键盘可达（Enter / Space）、复制用量与 Esc 归焦；`CoaxLoadingWorkspaceText` 共用与通用空态建议；诊断节默认折叠、归因仅展开时开启）已实施并通过复审整改 b3e-fix-2（2026-12-20；b3e-fix-2 修进入 Super 后入口未读角标清零（P1-1）、补 Space 与未读角标探针断言、X-05 `.exe` 扫描白名单、工具说明 / 注释去旧称、X-15 文档订正；desktop 1269 → 1280 例（两次全量各 1 例既有偶发失败，单独重跑通过）→ b3e-fix-2 后 1281 例（首轮 1 例既有偶发失败，单独重跑通过后连续两次全量全绿；阈值与断言未改）/ server 单测 650 例（未触及，未重跑）全绿，fast 探针 `ui-surface` 29/29、`a11y` 2/2、`keys` 4/4、`todo` 7/7、`automation-super` 7/7、`filetree` 12/12、`superagent` 21/21、`context-panel` 12/12 exit 0，`ui-surface -Full` 29/29 重跑留证 `artifacts/probe/b3-8-ui-surface`；`fold -Full` / `terminal-soak` / 其余探针 / Spike / AOT（阶段产物已发布，启动耗时对照待运行验证）/ 真实宿主交互待实现）；B3-8 残留 P2 由 B4-A 收口（`SuperagentTools.cs` / `SuperagentAutomationCapability.cs` 统一「主回合 / 主作业」，X-15 文档与计数口径订正），B4 全部条目已实施（B4-A…B4-D，2026-12-21；最终代码 desktop 单测 1345 例连续两次全绿 / server 单测 651 例全绿，11 项探针与 `ui-surface -Full` 全绿，AOT 阶段产物 82.8 MiB ≤ 160 MiB，polish-fix-1 全路线图收口；polish-fix-2 终审整改 8 条 P2 闭环，desktop 单测 1346 例连续两次全绿 / server 单测 651 例全绿，11 项探针与 `ui-surface -Full` 全绿，见评审文档 §7 第 6 条；polish-fix-3 终审整改 3 条 P2 闭环（a11y 读数订正 / 最终 DLL 核对 / 最终树重发 AOT 阶段产物 82.8 MiB / 15 文件 / 0 PDB），desktop 单测 1346 例连续两次全绿 / server 单测 651 例全绿，11 项探针与 `ui-surface -Full` 全绿，见 §7 第 6 条；polish2-fix-1 收口后置轮（2026-12-21）：重连 / 宿主恢复测试等待对齐生产 60 s 预算（65 s），仅调等待不改断言，desktop 单测 1346 例连续两次全绿，见评审文档 §7 第 6 条与文末「收口后置轮」；polish4-fix-1 收口后置轮（2026-12-21）：`SessionControllerDiagTests` 分配采样观测改 20 轮有界轮询（断言与公式未改），desktop 单测 1346 例连续两次全绿，见评审文档 §7 第 6 条与文末「收口后置轮」） |
| B4 | U-01~U-06、3.2 组合根、3.3 拆分、3.9 契约、X-09~X-13 | 探针隔离、参数表、事件生命周期、可访问性、desktop / server 契约测试；焦点环 `:focus-visible`、主树名称补全与 `AutomationId`、字号与令牌收口、`noMotion` 覆盖 | AOT 对照 + 探针全量 + 读屏验收 + 键盘 / 读屏走查 | B4 条目全部实施：B4-A（B4-1：U-01、U-02；B4-4：C-13、U-04 与 B3-8 残留 P2 收口）已实施（2026-12-20；`COAX_PROBE` 条件编译隔离探针、拆分 `MainWindowViewModel.Runtime.cs`、`Program.cs` 34 条声明式参数表 + `--`、`ScheduleExit` 静态定时器、C-13 订阅 / 定时器 / CTS 收口、`UiEventHandler` + 生产 `async void` 全量 try/catch；desktop 单测 1280 → 1302 例连续两次全绿（b4a-fix-2 后 1303 例连续两次全绿），fast 探针 `superagent` 21/21、`automation-super` 7/7、`ui-surface` 29/29、`fold` 36/36 exit 0，生产 DLL 无探针类型（b4a-fix-2 补 `run.ps1 -Shot` 探针链路与生产取证参数快速失败；b4a-fix-3 补 Spike `terminal-control-parity` 走探针影子产物、`ApplyFilter` / `QueueCrossWorkspaceSearch` 外层 catch 与范围残余登记）；AOT 对照 / 其余探针 / Spike / server 单测未重跑 / 真实宿主交互待运行验证）；B4-B（B4-7：X-09~X-13）已实施（2026-12-21；desktop 单测 1303 → 1308 例连续两次全绿，fast 探针 `a11y` 6/6、`keys` 4/4、`md-cards` 5/5、`selection` 2/2、`superagent` 21/21、`fold` 36/36 exit 0，`ui-surface -Full` 29/29 留证 `artifacts/probe/b4-b-ui-surface`；真实宿主 Tab / 读屏 / 关闭动效截图 / X-12 像素对照 / AOT 待运行验证）；B4-C（B4-5：U-03、U-05、U-06；B4-6：§3.9 契约一致）已实施（2026-12-21；desktop 单测 1308 → 1321 例连续两次全绿，server 单测 651 例全绿，fast 探针 `ui-surface` 30/30 且 `-Full` 留证 `artifacts/probe/b4-c-final-ui`、`a11y` 8/8、`keys` 4/4、`md-cards` 5/5、`selection` 2/2、`superagent` 21/21、`fold` 36/36 exit 0，U-06 逐步等价留证 `artifacts/probe/b4-c-baseline` 与 `b4-c-step1`…`b4-c-step5`；真实读屏 / 内存峰值读数 / 像素级对照 / AOT 待运行验证，统一日志脱敏原语 / 读路径工作区门 / `AtomicFile` 合并 / 终端桥统一登记未做）；B4-D（B4-2：§3.2 组合根与依赖注入；B4-3：§3.3 会话与连接状态机拆分）已实施（2026-12-21；`AutomationCronHost` / `AppShutdown` / `QuickOpenService.EnsureInitialized` / `AutomationService.ResetForTest` / `SessionControllerFactory` + 窄接口；`GrokSession` 拆为门面 + `Grok/GrokConnection.cs` + `Grok/GrokSessionState.cs`；desktop 单测 1321 → 1334 例连续两次全绿，server 单测 651 例全绿，fast 探针 `ui-surface` 30/30、`a11y` 8/8、`keys` 4/4、`md-cards` 5/5、`selection` 2/2、`superagent` 21/21、`fold` 36/36、`todo` 7/7、`filetree` 12/12 exit 0，`ui-surface -Full` 30/30 留证 `artifacts/probe/b4-d-ui-surface-full`；B4-D 复审整改 b4d-fix-2（2026-12-21）：关闭顺序改为 `sessions → acp-host`，`SetCurrent` 替换前停旧计时器，补 4 例，desktop 单测 1338 例连续两次全绿 / server 单测 651 例全绿，9 个 fast 探针与 `ui-surface -Full` 30/30 留证 `artifacts/probe/b4d-fix2-ui-surface-full`；B4 全部条目已实施；放宽项：QuickOpen 索引 / ImageDecoder / SharedConfig / Store Gate / AcpHostTransport 静态化、UiWorkScheduler 静态访问、cron 计时器由 VM 启动、交互挂起表按会话过滤、生命周期单一 transition 类型合并；polish-fix-1 收口后 desktop 单测 1345 例连续两次全绿 / server 单测 651 例全绿，11 项探针与 `ui-surface -Full` 全绿，AOT 阶段产物发布 82.8 MiB ≤ 160 MiB，详见评审文档 §7 第 6 条；polish-fix-2 终审整改后 desktop 单测 1346 例连续两次全绿 / server 单测 651 例全绿，11 项探针与 `ui-surface -Full` 全绿，见 §7 第 6 条；polish-fix-3 终审整改后 desktop 单测 1346 例连续两次全绿 / server 单测 651 例全绿，11 项探针与 `ui-surface -Full` 全绿，最终树 AOT 阶段产物已重发（82.8 MiB / 15 文件 / 0 PDB），见 §7 第 6 条；polish2-fix-1 收口后置轮（2026-12-21）：重连 / 宿主恢复测试等待对齐生产 60 s 预算（65 s），仅调等待不改断言，desktop 单测 1346 例连续两次全绿，见评审文档 §7 第 6 条与文末「收口后置轮」；polish4-fix-1 收口后置轮（2026-12-21）：`SessionControllerDiagTests` 分配采样观测改 20 轮有界轮询（断言与公式未改），desktop 单测 1346 例连续两次全绿，见评审文档 §7 第 6 条与文末「收口后置轮」） |

## 2.19 会话身份与路由重构（2026-12-24）

来源：`done/2026-12-24-session-identity-and-routing-refactor-todo.md`（2026-12-24 归档）。背景：历史载入空屏根因（`LoadAsync` 在回放后才写 `LoadingSessionId`，回放行被 `AcceptsSession` 按旧 `SessionId` 整批丢弃）；P0 / P1 六项已落地，P2 三项留在本表。

| 项 | 内容 | 状态 |
|---|---|---|
| P0-1 | 会话身份收敛为单一来源（`SessionRuntime.SessionId` / `LoadingSessionId`、`GrokSessionState.SessionId` / `LoadingSessionId`、`runtime.Session?.SessionId` 统一封装） | 已完成（2026-12-24）：`SessionRuntime` 两个 id 改 `private set`，只经 `BeginLoad` / `CommitLoaded` / `FailLoad` / `SetSessionId` / `CopyIdentityTo` 迁移；`SessionIdentityTests` 5 例 |
| P0-2 | 路由规则单点定义：`GrokSession.IsForeignSession` 与 `MainWindowViewModel.AcceptsSession` 共用同一判定矩阵；裁决 `InteractionResolved` 过滤顺序 | 已完成（2026-12-24）：新增 `desktop/Coax.Acp/SessionRouting.cs`（`SessionRouteState` + `SessionRouting.Accepts`），网络层 `allowWhenUnbound: false`、VM `true`；`SessionRoutingTests` 规则表 |
| P0-3 | 载入流程显式化：`ReplayTranscriptAsync(targetSessionId, …)` 去 `adoptIdentity` 分支；`PrepareLoadState` / 失败 / 启动失败统一复位身份与 `_compactionPairing` 等派生状态 | 已完成（2026-12-24）：`ReplayTranscriptAsync(string? targetSessionId, bool agentReplaysBody)` + 作用域 `BeginLoad` / `FailLoad`；`CompactionPairing.Reset(runtime)` 进 `PrepareLoadState` |
| P0-4 | 回归测试补齐：`ApplyEarlierPage` 身份透传、`ReplayTranscriptAsync` 独立调用、`MemReplay` / `ApplyUpdate` 注入路径路由；回退实现应转红 | 已完成（2026-12-24）：`SessionApplyRoutingTests` 覆盖后台会话注入不污染前台行；`TranscriptLoadSessionTests` 覆盖独立回放 |
| P1-1 | 渲染目标显式化：`Apply` / `ApplyNotification` 目标参数贯穿，清零 `_renderTarget` 隐式读取点 | 已完成（2026-12-24）：删除 `_renderTarget` 字段，`Apply` / `ApplyCore` / `ApplyNotification` 及全部 helper 收 `SessionRuntime runtime`；`grep _renderTarget` 0 命中 |
| P1-2 | 直接注入路径统一入口：`MemReplay`、`CompactionProbe`、`Send.ApplyUpdate`、`ApplyEarlierPage` scratch runtime | 已完成（2026-12-24）：注入路径全部汇入 `Apply(update, runtime)`；`ApplyEarlierPage` 影子 runtime 用 `CopyIdentityTo` 继承身份 |
| P2-1 | 拆分 `MainWindowViewModel`（26 文件 / 19,240 行）：先拆会话路由、回放编排、压缩配对 | 后续期 |
| P2-2 | 收口 `ISessionControllerHost` 宽接口（聚合五个窄接口） | 后续期 |
| P2-3 | `WorkerPool` 多会话路由复用同一 id 匹配原语 | 后续期 |

验收方式见该文档 §3、§6 与 §8 实施记录（`build.ps1 -Dev -Fast` 0/0 + desktop 全量单测 1521/1521；`git diff --check` 干净）。

## 2.20 会话流对标复核后续项（2026-12-24）

来源：`done/2026-12-24-session-parity-followups-todo.md`（2026-12-24 归档）。对上一轮「类似 ChatACP 踩坑点」15 条逐条复核：3 条判为真问题并已修复、1 条待产品确认，其余不成立或已对齐（含盘符大写在 grok 1.0.116 上实测不成立、9 个既有测试失败已被工作树修复）。

| 项 | 内容 | 状态 |
|---|---|---|
| A1 | auto-continue 判定改读回合末权威正文（`TurnAssistant` 一次性快照），不再依赖仅 ≤64 000 字符写回的 `TurnAssistantText` | 已完成（2026-12-24）：`SessionController` 在 UI 线程取 `runtime.TurnAssistant.ToString()`，`DecideAutoContinue` 增 `turnText` 参数；`AutoContinue_Decision_Uses_Full_Turn_Buffer` |
| A2 | worker 多会话连接的模式 / 配置项按 `sessionId` 分桶，修后台标签覆盖前台显示 | 已完成（2026-12-24）：`GrokSessionState` 增 `_configBySession` 快照、`ModeIdForSession` / `ConfigOptionsForSession`；`WorkerPool` 按 slot 会话取值；`SessionConfigRoutingTests` |
| A3 | `interaction_resolved` 提到会话过滤之前，并按同一规则过滤反向权限请求 | 已完成（2026-12-24）：解决帧先于过滤（`B4dGrokSplitTests`）；请求侧经 ChatACP `requestPermission` 核对同为不过滤，不新增过滤 |
| C1 | 子代理时间线（ChatACP child listener 卡片）是否补齐 | 已完成（2026-12-24，用户确认补齐并按 ChatACP 形态对齐）：spawn 登记 `child_session_id`，子会话帧只进 `SessionRuntime.SubagentSpectators` 的时间线；主会话流里子代理行是只读链接行，点开在工作台「旁观」里以只读会话列时间线（输入 / 思考 / 子工具 / 正文 / 进度 / 结果），父档案与主会话流不落；spawn 工具帧（`spawn_subagent` / `Task`）实时与回放都收口为同一链接行；历史回放按 `updates.jsonl` 的 `_x.ai/session/update` 生命周期重建链接行与状态，旁观输入取同回合 spawn 帧的 `rawInput.prompt`、结果取 `subagent_finished.output`（子会话正文不在父档案，时间线只有 Input + 进度 + Result）；`SubagentTimelineTests` 8 例、`SubagentSpawnFrameTests` 5 例、`SubagentChildRoutingTests` 3 例、`TranscriptLoadSessionTests` 回放用例；回放 / 压缩 / 子代理 / 休眠相关 152 / 0；mock `fold` 探针 `subagent.spectator ok=True`（`leaked=0` / `unrouted=0`）、`spectator.view rows=6 nav=4` |

### 2.20.1 已关闭（复核不成立）

| 原项 | 结论 |
|---|---|
| 盘符必须大写 | grok 1.0.116 实测小写盘符 `session/new` 257 ms / `session/load` 537 ms 均正常；正斜杠 cwd 才是 `FS_NOT_FOUND` 的原因，Coax 已用 summary `cwd` 与 `Path.GetFullPath` 覆盖 |
| `SuperagentSession` 未清 `_runtime.AssistantRow` | 该流从不写 `AssistantRow`，正文行只存在局部变量 |
| `WorkerPool.Apply` 未知 sid 兜底 | 非空未知 sid 已被网络层丢弃；空 sid 依赖该兜底 |
| 9 个既有测试失败 | 全量复跑 1503/1503 通过，工作树已修复，清单作废 |

## 2.21 五维审计（2026-12-24）

来源：`todo/2026-12-24-coax-five-dimension-audit-todo.md`（五路并行只读审计：ChatACP 缺口 / React-Vue 实践 /
冗余 CPU-GPU-内存 / UX 缺陷 / 成熟度能力）。72 条原始发现去重为 34 项动作（P0 4 / P1 19 / P2 11）。
本表只占一行，明细与验收方式以该文档 §7 为准；落地后按批次回填该文档，再把对应行从本表删除。

| 项 | 内容 | 状态 |
|---|---|---|
| 五维审计 34 项 | P0：密钥出明文（E-A15）、密钥文件拒绝表、沙箱三档（E-A04）、UI 线程同步读盘 + 通知风暴（C1/C3/C8）。P1：整窗重建批量通知、绘制视口裁剪、预取生命周期、滚轮被块吞掉、忙碌态收口、历史载入不替换会话、启动失败可见、取消确认、复制结果反馈、窗口几何感知屏幕、草稿保护、列表身份与虚拟化、两处 debounce、错误边界、乐观发送回滚、ACP 上下文预算、会话恢复编排、原生提问接管。P2：页签判别式、动效与字号 token、样式收敛、窄宿主、模型 fallback、worker 恢复与 contextWindow、审批身份化、协议面补齐、视觉与文案一致性 | 未开始（只读审计，未取测量与真机证据；先按 §7.1 的 P0 四项开工） |

## 2.22 用户可见交互缺口（2026-12-24）

来源：`todo/2026-12-24-user-visible-interaction-gaps-todo.md`。与 §2.21 同一天、不同口径：
§2.21 问「实现对不对、有没有浪费」，本节只问「成熟客户端里点得到，COAX 点不到」，判断单位是**用户手上的动作**。
33 项发现收在该文档 §2 / §3，但只排下面 3 条，其余 30 条留在文内作参考、不进排期。

| 项 | 内容 | 状态 |
|---|---|---|
| SCM 缺「范围」 | 只有单文件 / 全部两种粒度：目录行与组头都没有 `ContextFlyout`（`SourceControlPanel.axaml:285-313`），行是 `Button` 无多选（`:314`）。`git add -- <dir>` 现成，缺三个命令加菜单。合并 SCM-01/02/03 | 未开始 |
| 冲突与普通修改同形 | `ChangeTracker.SideLetter()` 只映射 `A/D/?`，`UU` 落到 `M`（`:334-346`）；无徽标无计数无解决入口，右键暂存即让 git 认为冲突已解决，带 `<<<<<<<` 的文件会被提交。SCM-07 | 未开始 |
| >500 变更不可见 | `MaxEntries=500`（`SourceControlService.cs:74`）且无过滤框，第 501 个文件不在模型里，唯一出路是「暂存所有」。SCM-12 | 未开始 |

## 2.23 新建终端探针 `newterm.assert.ui-thread-block`（2026-12-25）

来源：`done/2026-12-25-pty-host-handshake.md` §5、`done/2026-12-25-new-terminal-async-start.md` §5。
独立宿主握手修好后这条断言反而常红：两次读数 `medianMs=21.4 / maxMs=30.7` 与 `medianMs=23.6 / maxMs=24.5`
（阈值中位 ≤16、上限 50，见 `desktop/Coax.Desktop/Views/MainWindow.NewTerminalProbe.cs` 的
`newterm.assert.ui-thread-block` 行）；宿主改造前同一条也出现过 `medianMs=22.4`，与握手无关。

口径：`blockMs` 量的是一次 `NewTerminalTabCommand.Execute` 在 UI 线程上的同步占用。异步化后命令不再等 PTY，
剩下的 12–31 ms 是点「+」时 `TerminalPanel` + XTerm 控件实例化的一次性成本——`WorkbenchViewModel.NewTerminalTab`
在命令内把 `DetailsOpen` / `TerminalOpen` / `DetailsTab` 一并切到终端页，面板随之实体化；探针的预热轮只暖首次
字体 / 控件初始化，每个新面板仍各付一次。机器负载会让读数落在 12–31 ms 之间。

| 项 | 内容 | 状态 |
|---|---|---|
| 预热 / 复用面板 | 保留一个已实体化的 `TerminalPanel`（或按页签预创建，`MainWindow.TerminalParityProbe.cs` 的 17b 已有同思路），点击时复用控件、只换 `BoundViewModel` | 未开始（2026-12-25 只登记，未改代码、未重跑探针） |
| 按真实分布重定阈值 | 用同探针多轮读数定门槛（例如中位 ≤32 ms、上限 50 ms），并在读数行写明采样条件；定门槛前先确认探针自身不在被测区间里引入 GC | 未开始（2026-12-25 只登记，未改代码、未重跑探针） |

## 2.24 代码卫生存量清理（2026-12-28）

来源：`done/2026-12-28-code-hygiene-reaffirm.md` §6；规则 `50-code-hygiene.md`。第一批已删除 24 个零引用成员（净 -143 行），剩余按下表分批。

| 项 | 内容 | 验收 | 备注 |
|---|---|---|---|
| H1 | 同名 helper 聚类：200k 行里重复实现（路径归一、字节格式化、时间格式）未做全仓聚类 | 每批给出 grep 命中拓扑 + 合并后单测全绿 | 需先定「同名不同义」白名单 |
| H2 | `Themes/CoaxControls.axaml` 样式键清点：无引用的 key / setter | XAML 引用计数 0 的键删除后跑 `probe.ps1 shot keys` | 与主题重构一起做更省事 |
| H3 | `COAX_*` 开关审计：约 180 个名字，一半是探针，生产侧开关需逐项写场景与删除条件 | 逐项确认后删除；每批更新 `AGENT.md §5.1` | 需用户确认，不能自行删 |
| H4 | SukiUI 7.0.1 实验引用是否退出 core | 用户确认；退出后跑主题与设置页探针 | 属功能变更 |

## 2.25 源代码管理三块区块的残余（2026-12-28）

来源：`done/2026-12-28-scm-three-sections.md` §4。三块（Changes / Repositories / Graph）已落地，下列是尚未对齐 VS Code 的能力。

| 项 | 内容 | 验收 | 备注 |
|---|---|---|---|
| S1 | Repositories 行内展开各仓库自己的 Changes 树（现在是点行切换活动仓库，同一时刻只显示一个仓库的改动） | 点仓库节点在行下内联展开该仓库的文件行；多仓库并行显示时行能力与 Changes 块一致 | 需要改动行模型（仓库 × 组 × 文件三层） |
| S2 | 提交图过滤与规模：`--all -n 200`，无分支过滤 / 提交搜索 / 选中提交与工作树的双栏 diff | 图标题上加分支过滤；选中提交打开双栏 diff 而不是只落 Git 输出 | 与 Diff 覆盖层的数据契约耦合 |
| S3 | Changes / Staged 标题行的 hover 批量按钮（现在是组行右键 + ⋯ 菜单） | 标题行右侧 hover 出现暂存 / 取消暂存 / 丢弃图标，行为与菜单同源 | 需要把组行从单 Button 改成「按钮 + 动作槽」两段，避免嵌套按钮 |
| S4 | 多选与目录级暂存（来自 `todo/2026-12-24-user-visible-interaction-gaps-todo.md` 的 SCM 范围项） | 选中多个文件 / 一个目录后右键可暂存 / 取消暂存 / 丢弃 | 列表当前单选 |

## 2.26 内置邮箱（2026-12-28）

来源：`done/2026-12-28-coax-mail-inbox.md`。收信 → 规则 → Agent 派发与面板已落地，下面是本批明确边界之外的后续。

| 项 | 内容 | 状态 |
|---|---|---|
| 真实邮箱端到端 | 用真实 IMAP 账户跑「收一封测试信 → 命中 → 启动 Super / 工作区回合」，留会话 id 与日志。163 账户已真机验证连接 / 认证 / `EXAMINE` / UID 基线（`MailKitTransport` 现先发 IMAP `ID`，2026-12-29）；命中 → 派发一段未跑 | 部分完成 |
| AOT 运行时 | MailKit / MimeKit 未声明裁剪注解；AOT 版收信（SASL / MIME 解码）未验证。当前 `build-aot-stage.ps1` 已因既有文件（`FeishuChannelStore` / `GrokAskUserQuestions` 的 `JsonArray.Add<T>`）报 IL2026/IL3050 而失败，邮件代码本身 0 条告警；清理既有告警后再验 MailKit | 未做 |
| 附件抽取 | 附件字节下载、大小 / 类型白名单、`extract=attachment` 的正文抽取；当前只有元数据 | 未做 |
| IMAP IDLE | 目前是 60 s 低频轮询（`COAX_MAIL_POLL_SECONDS` 可调）；IDLE / 推送未接 | 未做 |

## 2.27 邮箱独立进程 + MCP 服务（2026-12-29）

来源：`todo/2026-12-29-mail-service-mcp-todo.md`。把邮箱收信 / 规则 / 队列 / 日志拆到 `Coax.MailService`，按 MCP 规范对桌面、Super Agent 与第三方 agent 提供服务；桌面邮箱面板功能全部保留（改经 MCP 工具读写）。用户原话见该文 §0。

| 项 | 内容 | 状态 |
|---|---|---|
| 服务骨架与协议 | stdio + Streamable HTTP 单端点、版本协商（2025-11-25 基线 / 兼容 2025-06-18）、工具 / 资源 / 通知、结构化输出与工具注解 | 待实现 |
| 桌面面板切换 | `MailPageViewModel` 改走 `MailServiceClient`，账户 / 规则 / 队列 / 日志 / 测试连接 / 测试信保留；`MP12/mail` 探针不退 | 待实现 |
| 派发链路 | 服务只产生 dispatch 事件（`mail_events_next` + ack），桌面消费后沿用 `AutomationService.SuperTurn` / `RunAgentPrompt` | 待实现 |
| Super 工具桥 | `mail_list` / `mail_read` / 规则读写 / 队列批准等进 `CreateTools` 与 `coax_do`，审批映射沿用 `PERMISSION_REQUIRED` | 待实现 |
| 第三方接入 | 本地 HTTP + Bearer token，scope（read / write / send / consume / admin）、审计与 token 管理面板 | 待实现 |
| 凭据加密 | 首版即把 `password` / `token` 迁入 DPAPI `CurrentUser` 加密的 `coax-mail-secrets.json`；JSONC 去凭据、首启迁移、面板「留空 = 保持」（2026-12-29 确认） | 待实现 |

## 2.28 TODO 完成权收口到 Super Agent（2026-12-29）

来源：`done/2026-12-29-todo-completion-superagent-gate.md`。执行会话 `todo_complete` 只提交完成申请（`review`），
Super agent 的 `todo.complete` 复核 `Checks` / 证据后才落 Done。代码与单测已落地，剩余为真实宿主取证。

| 项 | 内容 | 状态 |
|---|---|---|
| 真实宿主 Super 在线确认 | 执行会话提交申请 → SuperagentTodoWatcher 提示 → Super 调 `todo.complete` → 面板从「Awaiting Super verification」转 Done，验证者 / 依据可见 | 待取证 |
| `todo-bound` 探针 | `probe.ps1 shot todo-bound -Full` 跑改写后的 TB9（申请 → review → Super 确认 → done） | 待运行 |
| 无 Super 场景 | 关闭 / 不启动 Super，条目停在 review 且不刷屏、不重试 | 单测覆盖申请侧；真实宿主待目视 |

## 2.29 Super Agent 内核迁移 CodeAlta + .NET 11（2026-12-30）

来源：`todo/2026-12-30-superagent-codealta-migration-todo.md`。三步：全仓升级 .NET 11 并跑通 AOT；源码引入 CodeAlta 内核，剪枝为独立进程 `Coax.AgentHost` 且依赖单一版本；删除旧 `Coax.SuperAgent` 与全部回退路径。

| 项 | 内容 | 状态 |
|---|---|---|
| .NET 11 升级 | 安装 SDK、`Directory.Build.props` 改 `net11.0`、AOT 体积与告警对照 net10 基线 | 待实现 |
| 内核拷贝与剪枝 | 拷贝 `Core` / `Agent` / `Agent.Anthropic` / `Artifacts.Format` / `Catalog` / `Plugins.Abstractions` / `Plugin.Mcp`；不拷 UI、TUI、前端、Fleet、Sandbox、Artifacts | 待实现 |
| 依赖单一版本 | 中央包管理、`dotnet list package --include-transitive` 无重复；SkiaSharp 桌面 3.119.4 / 宿主 4.159.0 按进程隔离，作为唯一例外登记 | 待决策 D1 |
| 独立进程与工具面 | `Coax.AgentHost` stdio NDJSON + 桌面 MCP 工具桥；事件投影到行模型；审批沿用 `PERMISSION_REQUIRED` | 待实现 |
| 删除旧实现 | `Services/Superagent` 39 文件、测试 29 文件、VM 4 个、View 1 个、独立工程、9 个脚本接线、命令与 `agents.json` 键 | 待实现 |
| 验收 | 探针 `AH1`–`AH4`；`rg -i superagent` 代码零命中；桌面与宿主 AOT 双产物通过 | 待取证 |

## 2.30 性能复核未收口项（2026-12-30）

来源：`done/2026-12-30-overlay-first-open-long-frame.md` §6；`done/2026-12-30-perf-review-regressions.md`。浮层首开长帧已修（fmax 2133.2 → 350.7），以下为修复后仍剩余的观测项。

| 项 | 现状 | 状态 |
|---|---|---|
| 生产内存峰值 | 12-30 的 `memory-20261230.log`（pid 104240）12:10–13:10 出现 `privPeak=1289`、`privMax=1252`、`heap=806`、`ledgerBytes=19.4 MB`、`gc=2117/1474/859`、`gcPause=57.5 s`；13:20 压缩后回落 825 → 623 MB；新实例稳态 486–577 MB。需用真实 `updates.jsonl` 回放复现并拆 `ledger` / `mdRebuilds` / `layouts` 增量 | 未取 |
| 首开剩余长帧 | 修复后 `settings-scroll` 仍 351 ms（12-28 为 230 ms）；覆盖层带首次 inflate 227–300 ms；可考虑按浮层延迟加载 | 未做 |
| `font-switch` 冷整形 | 4 次改字号各 200 ms 级（改后 55.8 ms）；可在可见行重整形或分批派生资源键 | 未做 |
| AOT 口径 | release 未编译 `COAX_PROBE`，未取 AOT 帧耗；需要时用 `build-aot-stage.ps1 -WithMock` | 未取 |
| JIT 冷路径 | 关分层编译后设置首开 1205 ms vs 2133 ms；生产走 AOT，不为 IL 迭代加开关 | 记录 |

## 2.31 单 git 仓库多 worktree：主从工作区与 Master/Worker 会话路由（2027-01-01）

来源：`done/2027-01-01-git-worktree-task-routing-todo.md`（P0 已实现并验收，2027-01-01 归档并同日修复复核）。目标是用户对底层 worktree 无感：右键把普通工作区转为「主从工作区」，Master/Worker 会话自动绑定槽位目录，MCP 工具管理与通知。

> 验收：`probe.ps1 shot master-worker -NoBuild -Full` 29/29 通过（真实宿主 mock，90.1 s）；`build.ps1 -Dev -Fast -NoKill` 0 warning / 0 error；证据见 `artifacts/probe/last/91-master-worker-*`（5 组 PNG/布局树 + JSON/JSONL）。未验证项：SSH 远端、真实鼠标右键、浅色主题单独回读。

| 项 | 内容 | 状态 |
|---|---|---|
| P0-1 主从工作区开关与槽位绑定 | 工作区右键 `Convert to Master-Worker workspace` / `Leave Master-Worker mode`；`<ws>/.wci/master-worker.json` 槽位表；第 1 个会话绑工作区根为 Master，后续依次绑 `.wci/worktrees/dev0/dev1…` 为 Worker（目录缺失只创建目录）；槽位编号不跨应用进程延续：新建前清理失联绑定/移除失联 Worker 槽位（目录保留），重启后新会话从 Master→dev0 重新开始；关闭会话立即释放槽位；会话启动 cwd/历史/发现按绑定目录，侧栏显示 Master/devN 徽标；侧栏主从组紫色调底 + 3px 左强调条 + 实心 `MW` 徽章 + 折叠 rail 高亮，退出后完全复原 | 已完成（2027-01-01 验收，含 MW1b/MW4c/MW13b） |
| P0-2 首次消息身份注入 | 每会话首条用户消息前置注入「你作为Master管理.wci/worktrees下共x个工作区」/「你是Worker在项目xxx的dev(x)工作区工作」；新 Master 会话首条消息必注入；Master 在 dev* 目录数量变化后的首条用户消息重注入；`dev*` 计数按 `.wci/worktrees` 下现存 `dev` 前缀目录 | 已完成（2027-01-01 验收，含 MW12e） |
| P0-3 Master MCP 工具面 `chatacp-master` | `/mcp/master`，仅 Master 会话下发；`LocalMcpTokens` 统一桌面与 `Coax.AcpHost` 的 primary/worker/master token 校验，修复真实 Master 401；`worker_list / worker_create / worker_send / worker_wait / worker_cancel / worker_delete`；`worker_create` 带 `prompt` 立即发送；不设 designer/developer/reviewer，不设 duty/workflow | 已完成（2027-01-01 验收，含 MW2b/MW12g） |
| P0-4 Worker 监听与完成通知 Master | Worker 回合结束回到 listening；完成/失败/取消生成通知入持久收件箱并宿主注入 Master（Master 忙碌/有排队消息时保留 pending 不提前 ack，回合结束或队列排空后送达并推进 ack；不占用户回合号；Master 缺失或被关闭时落盘，新 Master 建立后补投）；auto-continue 链只在链尾通知且不触发主回合 turn 作业；`worker_wait` 可消费 | 已完成（2027-01-01 验收，含 MW12d/MW12f） |
| P0-5 任务完成通知用户 | Worker 回合结束即触发应用内 toast + 已有飞书渠道卡片，不等 5 分钟观察窗 | 已完成（2027-01-01 验收） |
| P1 | 批量/连续派发与 TODO 自动驾驶接入槽位、git worktree 真正创建模式（D-1 已确认只建空目录；真实 worktree 作为 P1 可选）、任务/Worker 面板、环境引导与清理、Super `create_session` 批量放宽（单次调用已接入槽位与首次注入） | 待排期 |
| P2 | SSH 远端、槽位回收池、同文件冲突串行化、合并队列/PR、端口与构建缓存共享、旧 `worktree` 脚本面改名 | 待评估 |

## 2.32 内置 Light 主题参考调研（2027-01-02）

来源：`todo/2027-01-02-light-theme-reference-research.md`。只读调研 dsh 桌面版 0.3.0-rc.5、ZCode 4.2.0 @ `82a618d`、OpenBot 0.99.0 @ `6bf5af1` 的亮色主题令牌与对比度，未改源码、未跑探针。

| 项 | 内容 | 状态 |
|---|---|---|
| 内置 Light 取值调整 | 按调研建议调整 `CoaxPalette.BuiltinLight`：底 `#f6f7f9`、面板 `#eef0f4`、次要面板 `#e7eaef`、正文 `#1b1f24`、次级 `#58616d`、边框保持 `#d0d7de`、强调 `#0a5fb8`，并复核占位符 `CoaxMuted` 绑定与选中/hover 派生令牌 | 待实施（调研已完成） |
## 2.33 亮色主题视觉与像素基线（2027-01-02）

来源：`todo/2027-01-02-light-theme-visual-baseline.md`。本轮只做 mock 隔离取证，未改源码；证据在 `artifacts\light-baseline\`（gitignored），后续调整按该文 §8 的优先项对照复核。

| 项 | 内容 | 状态 |
|---|---|---|
| 占位/输入文字与禁用态 | 侧栏搜索、聊天输入、Model 下拉占位、Files 筛选占位与已输入 `edit`、设置筛选占位实测对比度 1.02–1.10:1；禁用发送图标 1.47:1；Channels Disabled 徽章 4.36:1 | 基线已留证据，待调整 |
| 表面过亮与低对比边界 | 主界面纯白 65.8% / 高亮像素 93.9%；输入框/卡片边框与面板层级对比 1.06–1.38:1；设置页无压暗 scrim | 基线已留证据，待调整 |
| 基线复现 | 隔离 `CHATACP_HOME` + `theme.uiTheme=coax-light`；`build.ps1 -Dev -Fast -NoKill` 0/0；`run.ps1 -Shot` / `probe.ps1 shot filetree|ui-surface|mainpanel -Full`；采样脚本与读数在 `artifacts\light-baseline\sampling\` | 可复现；真实鼠标交互与多 DPI 未验证 |

## 3. 验收缺口（实现已落地，证据缺失）
| 项 | 来源 | 需要的证据 | 状态 |
|---|---|---|---|
| Session history 首屏端到端读数与滚到底自动续读 | `done/2026-12-29-session-history-batched-load.md` §9 | 真实宿主上「打开面板 → 首行可见」的界面层耗时（现有读数止于视图模型/服务层，未含绑定与布局）；列表滚到底自动续读尚未接线，当前靠 `Load More`；另外 `probe.ps1 shot sessions -Full` 在本轮停在 mock 会话阶段（`fold` 同位置同样停住，属同时段未提交改动把探针 log 契约打破），历史面板的探针断言待 mock 链路恢复后补跑 | 待取证 / 待排期 |
| Primary 飞书推送 / 渠道管理单测与探针 | `done/2026-12-17-feishu-notification-channels-schedule.md` §9.1 / §9.2 | 补齐 6 组单测与 `automation` / `channels` / `mainpanel` 探针场景 | 待补 |
| Grok leader 未使用会话关闭真机矩阵 | `done/2026-12-18-grok-leader-close-unused-sessions.md` §7.2 | 真实 `grok agent leader` 上逐项验证：关闭页签 / 重启 / 回收后恢复 / 退出（leader pid 不变、耗时增量）/ 接管 / 跨宿主保护 / 历史恢复 / 删除 / cua 子进程退出 / 失败回滚；以 `_x.ai/sessions/list` 的 `resident` 与进程表为证 | 待取证 |
| 渠道面板真实宿主目视、三工作区各一张卡片、21:00 / 10:00 到点翻转任务 1 | 同文 §9.2 / §9.3 | 真实宿主与到点证据 | 待取证 |
| 整档内存对账剩余 4 点、B6 UI churn 拆解、8 h × 3 天 mock 长跑 | `done/2026-12-16-memory-peak-500mb-todo.md` §8 / `done/2026-12-17-style-frame-attribution-todo.md` §7.4 | 按两文口径补读数 | 待补 |
| `panes` 卡死、`md-cards` viewer tables=2 竞态、`plain-long` 831 s 提前退出、Avalonia 补丁上游提交 | `done/2026-12-17-style-frame-attribution-todo.md` §7.4 | 定位并决定修复或记录；补丁提交上游 | 待查 / 待提交 |
| 自动化页入口的 OS 指针命中（`WM_LBUTTONDOWN → Avalonia 输入`） | `done/2026-12-03-automation-quickopen.md` §1.4 / §4 | 一次前台桌面回归，覆盖两个入口 | 待取证 |
| SCM 真实 HTTPS / SSH 远端与凭据失败分支 | `done/2026-11-30-scm-list-tree-menu.md` §7 | 真实远端仓库的拉取 / 推送 / 凭据失败 | 待取证 |
| leader 双进程与真实断线（`F-LDR-4/5`） | `done/2026-11-24-chatacp-latest-commits-parity-round2.md` §10 | 双进程实例 + 断线重连场景 | 待取证 |
| 真实壁纸下拖动期的帧耗 | `done/2026-11-26-coax-defect-audit-r26.md` §3 | 真实壁纸 + 拖动采样 | 待取证 |
| 内存 §7 / §8 列出的未验证项 | `done/2026-12-03-memory.md` §7 / §8 | 按各条口径复测 | 待取证 |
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
| 启动 8–20 s 约 26 % 单核的归因 | `deprecated/2026-12-12-perf-cpu-memory-vs-dsh-todo.md` §7 | 真实桌面 `COAX_START_TRACE` 按动画 / 索引 / 壁纸分类计数 | 待取证 |
| Super agent P1 写命令的真实宿主执行（hunk / 跨工作区搜索 / TODO 开关） | `done/2026-12-15-coax-superagent-command-surface.md` §6 | 一次 `-Live` / mock 宿主执行并回读目标状态 | 待取证（参数契约已有单测） |
| MarkdownView 内存 A/B 与 `-Live` 视觉对照（各类型块、选区像素） | `done/2026-12-16-markdownview-textlayout-todo.md` §7.3 / §7.4 | 三条真实会话同位置 A/B + 改动前后同位置截图 | 待取证（`md-cards` 5/5、`selection` 2/2 已留档） |

## 4. 明确不做（not-planned）

| 项 | 决定与来源 |
|---|---|
| 字体子集化 / 渲染后端与驱动线程池对比 / dsh 同规模 A-B | `deprecated/2026-12-12-perf-cpu-memory-vs-dsh-todo.md` §7：映射页不计入 `priv`，驱动线程不可回收，dsh 无同规模长会话 |
| Super agent 沙箱 / Hooks / 插件 / Dashboard / Headless-ACP / 媒体生成 | `done/2026-12-16-superagent-grok-build-parity.md` §4.2 / §4.3 判定「不需要：角色不匹配」，2026-12-16 审计归档 |
| Super agent 引入 `Microsoft.Agents.AI.Workflows` / `Hosting` / `AG-UI` / Anthropic provider | 同文 §1.2：NativeAOT 不兼容（Workflows.Declarative issue #9430；Anthropic provider IL2104 / IL3053） |
| MarkdownView 的编辑 / 光标 / IME / 撤销 / 分页 / 导出 / 第三方包 | `done/2026-12-16-markdownview-textlayout-todo.md` §1.2 非目标，2026-12-16 审计归档 |
| dsh 本体、扩展机制、音乐面板 | 2026-11-14 用户决定；原台账四条 `not-planned` 记录，见 `done/parity-gap-backlog.md` |
| Super agent 的 Plan/Execute 模式 | 2026-12-16 用户决定完全不实现，见 `done/2026-12-16-superagent-grok-build-parity.md` §0 / §4。 |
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

## 12. Super agent 独立进程（2026-12-28）

来源：`done/2026-12-28-superagent-independent-process.md`。模型层（Messages 请求 / 解析）已拆成独立 exe 并支持懒启动与免重启重载；下面两项是本批明确边界之外的后续。

| 项 | 内容 | 状态 |
|---|---|---|
| 会话循环 / 工具面外迁 | 会话循环 / 工具 / 压缩 / 用量已移入 `Coax.SuperAgent`（协议 2：`agent.turn` / `agent.compact`），桌面改通用能力通道（MCP 端点 `/mcp/superagent`，工具声明由服务端 `tools/list` 驱动，手写包装 35 → 0）。AOT 126.8 MiB / 160 通过；桌面单测 1718、server 654 全绿；`superagent` 探针 -Full 全绿。剩余：探针真实子进程 + 假 Anthropic 端点组合、桌面下发第二个 MCP 端点（见 `2026-12-29-superagent-agent-host-migration.md` §7） | 部分完成（2026-12-29） |
| 重载 UI 入口 | 页头 `Restart agent`（Ctrl+R）在 Super 表面重载独立进程（等价 `superagent.reload`），工作区表面仍重启当前会话 | 已完成（2026-12-29） |

## 13. 空闲态内存 / CPU 二次归因（2026-12-28）

来源：`done/2026-12-28-idle-perf-cpu-memory.md`。压缩回路（提交触发线 + 5 s 收益判定）、claim 文件戳轮询、内存读数去重已落地；下面是还缺证据的两项。

| 项 | 内容 | 状态 |
|---|---|---|
| `alloc` 剩余归因 | 生产 9 h 空闲段 `alloc` +713 MB/h，隔离空载实例只有 0.0 MB/s；需要在真实 7 会话实例上开 `COAX_START_TRACE` 看 `memory.tick` 的 `md / measure / render / realize` 拆分 | 未取 |
| 生产长序列复测 | 新构建连续空闲 ≥1 h，核对 `gc / gcPause / compact / cpuSec / alloc / layouts` 的小时增量（同一采样口径） | 未取 |

## 14. 体感动效残余（2026-12-29）

来源：`done/2026-12-29-motion-perceived-smoothness.md`。两项均已落地：
浮层 / 模态退场见 `done/2026-12-29-component-perf-audit.md` §5（200 ms 退场 + 遮罩同档淡出）；
追加行入场见同文 §11（160 ms 渐入，`RenderTransform` 在 Avalonia 12 无 KeyFrame 动画器）。

## 15. 会话流滚动取证残余（2026-12-29）

来源：`done/2026-12-29-transcript-scroll-soak-evidence.md`。滚动已可逐拍观测；下面是停手前后 dump 显示的未收口项。

| 项 | 内容 | 状态 |
|---|---|---|
| 回收容器保持挂树 | 滚动期 `StyleClassActivator` 每 235 s 增 ~8.8 k、`CompositionDrawListVisual` 停手后仍 +1.1 k；若把回收容器留在视觉树里（只移出视口）应能消掉挂树 / 离树的样式与组合对象 churn。验证：同一 soak（`--mem-soak-earlier-pages 10`）对比 `alloc` / `priv` 曲线 + 锚点 / 折叠单测 | 未做 |
| 超长单行 | 一条 6,528 字 `AssistantRow` 在 366 px 正文列下实测 6,137 px，滚动条在动而 6,000 多像素都停在这一行内部（观感「滚不动」）。是否给超长消息加内部折叠 / 独立滚动，需要先定交互形态 | 待设计 |
| 停手后排队操作 | `DispatcherOperation` 在停手 100 s 内 +1.1 MB，尚未区分是取证日志自身还是应用侧排队 | 未取 |

## 16. 维护方式

- 新待实现项先写进对应设计文档，再在本表占一行；本表不复制设计细节。
- 验收缺口补齐后，把证据路径写回来源文档，再删除本表行。
- 优先级沿用设计文档的 P0 / P1 / P2；未排期的后续期用 N 编号。
