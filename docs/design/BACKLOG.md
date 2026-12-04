# 待实现总账（BACKLOG）

> 更新：2026-12-04。只收两类项：方案已定但代码未落地；实现已落地但验收证据缺失。
> 每项给来源、落点与验收方式。完成一项后回填来源文档，并从本表删除。
> 历史台账（`parity-gap-backlog.md`，2026-11-19 关闭）已归档，不再追加。

## 1. 折叠 / 展开对标

来源：`2026-12-04-grok-build-fold-expand-parity.md` §8。当前状态：分析完成，代码未开始。

| 优先级 | 项 | 落点 | 验收方式 | 状态 |
|---|---|---|---|---|
| P0 | `ToolRow` 三态（Collapsed / Preview / Expanded）+ 按类型行预算 | `Rows.cs`、`App.axaml`、`CoaxControls.axaml` | 单测覆盖模式切换与完成收起；真实宿主截图对照折叠 / 预览 / 展开 | 未开始 |
| P0 | 思考块三态 + 正文 Markdown + 结束时自动收起（尊重手动展开） | `Rows.cs`、`App.axaml` | 长推理样本；检查尾部 3 行与滚动位置 | 未开始 |
| P0 | 折叠短键 `e` / `E` / `Ctrl+E`；双击表头切换 | `MainWindow.axaml.cs`、`MainWindowViewModel.cs` | 键盘探针 + 双击探针；确认不抢占输入框 | 未开始 |
| P1 | 输出「内联 N 行 + 查看全文」替代 64 000 字符硬截断 | `ToolSection`、详情模板、查看器 | 大输出样本：内联行数、查看器全文、复制一致性 | 未开始 |
| P1 | 批行动词分桶 + 失败后缀 + 运行态时态 | `ToolBatchRow`、`App.axaml` | 固定样本断言标签文案 | 未开始 |
| P1 | 长串 `N more` 截断组（阈值 10） | 会话流分组逻辑 | 12 / 30 条连续工具样本 | 未开始 |
| P1 | 折叠态降权 + 选中反白 + 完成 flash | `CoaxControls.axaml` | 像素采样比较折叠 / hover / 选中；尊重 `noMotion` | 未开始 |
| P2 | 会话流粘性提示头 | 会话流 `ScrollViewer` | 长会话滚动截图；与终端面板 sticky 行为对齐 | 未开始 |
| P2 | 检索来源去重、思考吞并、组头复制 | `ToolBatchRow`、复制命令 | 标签断言 + 剪贴板内容检查 | 未开始 |
| P2 | Markdown H4–H6 层级 | `MarkdownBlock.cs`、样式 | 标题样本截图 | 未开始 |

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

## 3. 验收缺口（实现已落地，证据缺失）

| 项 | 来源 | 需要的证据 | 状态 |
|---|---|---|---|
| 自动化页入口的 OS 指针命中（`WM_LBUTTONDOWN → Avalonia 输入`） | `done/2026-12-03-automation-quickopen.md` §1.4 / §4 | 一次前台桌面回归，覆盖两个入口 | 待取证 |
| SCM 真实 HTTPS / SSH 远端与凭据失败分支 | `done/2026-11-30-scm-list-tree-menu.md` §7 | 真实远端仓库的拉取 / 推送 / 凭据失败 | 待取证 |
| leader 双进程与真实断线（`F-LDR-4/5`） | `done/2026-11-24-chatacp-latest-commits-parity-round2.md` §10 | 双进程实例 + 断线重连场景 | 待取证 |
| 真实壁纸下拖动期的帧耗 | `done/2026-11-26-coax-defect-audit-r26.md` §3 | 真实壁纸 + 拖动采样 | 待取证 |
| 内存 §7 / §8 列出的未验证项 | `2026-12-03-memory.md` §7 / §8 | 按各条口径复测 | 待取证 |

## 4. 明确不做（not-planned）

| 项 | 决定与来源 |
|---|---|
| dsh 本体、扩展机制、音乐面板 | 2026-11-14 用户决定；原台账四条 `not-planned` 记录，见 `done/parity-gap-backlog.md` |
| 文件面板页签拖拽排序、分屏、Pin、Share、File History、Reopen Editor With | 依赖多窗口或编辑器组，2026-12-03 明确本轮不做，见 `done/2026-12-03-file-panel-menus-reveal.md` §1 / §5 |
| 终端 `terminal_send` | 2026-11-20 设计决策第 2 条明确不做，见 `2026-11-20-coax-agent-terminal-visibility.md` §9 |

## 5. 文件引用 / Grok 工具结果 / 回合快照

来源：`todo/2026-12-04-file-refs-grok-tool-results-turn-history.md`。当前状态：分析完成，代码未开始。

| 优先级 | 项 | 落点 | 验收方式 | 状态 |
|---|---|---|---|---|
| P0 | 正文裸路径 / 行内代码路径 linkify，行号落位，工作区回退搜索 | `MarkdownBlock.cs`、`FileViewerViewModel.cs`、`MainWindow.axaml.cs` | 同段多引用、`#L10` / `:10-20`、同名文件回退、找不到提示 | 未开始 |
| P0 | 关闭 ACP 反向 fs，解析 Grok `content` / `rawOutput` 喂 Quick Open 与 Diff | `GrokUpdate.cs`、`MainWindowViewModel.cs`、`HostToolBridge.cs` | 一轮 read → edit → write；wire log 反向 fs 为 0；工具行显示真实 diff | 未开始 |
| P1 | 每轮用户输入一条工作区快照（独立 `GIT_DIR`，3 天清理） | 新增 `TurnHistoryService`、`WorkspaceRuntime` | 真实仓库 refs / index 不变；过期 ref 与对象被清；大仓库不卡 UI | 未开始 |

## 6. 维护方式

- 新待实现项先写进对应设计文档，再在本表占一行；本表不复制设计细节。
- 验收缺口补齐后，把证据路径写回来源文档，再删除本表行。
- 优先级沿用设计文档的 P0 / P1 / P2；未排期的后续期用 N 编号。
