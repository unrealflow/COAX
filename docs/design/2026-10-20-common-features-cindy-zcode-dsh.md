# 2026-10-20 — cindy / zcode / dsh-desktop 共有功能清单（证据制）

判定方法：三个参考工程各自的功能来源（代码/产物路径为主，文档语义为辅），取三者交集为「必须实现」。Coax 现状列基于 2026-10-20 shot-verify 取证（`%TEMP%\coax-shot-verify`）与仓库代码。

## 参照物与证据源

| 工程 | 路径 | 功能面来源 |
| --- | --- | --- |
| cindy | `D:\SDK\cindy` | `apps/desktop`（Electron）、`packages/file-browser-core`、`packages/browser-control-runtime`、`packages/github-client`、`packages/gitlab-client`、`packages/maker-*`（manager 系列）、历史 gap 文档引用组件（PlanReviewBubble / MessageActionBar / NewMessageIndicator / JumpToBottomChip / ThinkingCard / Review 面板 = git diff hunk 级 stage/unstage/revert） |
| dsh | `D:\SDK\deepseek-harness` | `packages/client` 的 ui-* 包（本轮实测目录列表，30+ 包，见下） |
| zcode | `D:\SDK\zcode-re-archive\.tmp-zcode-re\extract`（产物 out/） | `.tmp-zcode-re` 内 probe 系列脚本对 DOM/交互的记录（settings、connect、send、escape、palette、navigate、state、cdp-inspect 等），语义以 probe 与历史会话证据为准 |
| ChatACP（R1 源） | `C:\Users\Administrator\.vscode\extensions\chatacp.chatacp-0.24.6` | `media/acp-chat`、`media/next`、`media/acp-agent-config`、`media/acp-vpn`、`media/mcp` |

## dsh ui-* 包全列（2026-10-20 实测 `packages/client` 目录）

connection, hmr, locale, modules, runtime, ui-agent-preset, ui-attachment, ui-brand-official,
ui-commands, ui-conversation, ui-deliverables, ui-directory-picker-browse, ui-directory-picker-native,
ui-goal, ui-input-trigger, ui-jobs, ui-layout, ui-message-feedback, ui-model-selection, ui-permission-presets,
ui-plan, ui-primitives, ui-reference, ui-renderer, ui-settings, ui-settings-general, ui-settings-models,
ui-settings-plugin-inventory, ui-settings-plugins, ui-sidebar, ui-skill, ui-slots, ui-subagent, ui-theme,
ui-tool, ui-trajectory, ui-user-questions, ui-workflow-run, ui-workspace

## 共有功能交集（三工程都有 ⇒ 必须实现）

| # | 功能 | cindy 证据 | dsh 证据 | zcode 证据 | Coax 现状（shot-verify / 代码） | 结论 |
| --- | --- | --- | --- | --- | --- | --- |
| C1 | 多会话/多 agent 管理与会话切换历史 | apps/desktop 会话列表 | ui-conversation + ui-session 系列 | probe16-state（会话状态机） | 已有（2026-10-21 收尾）：session-tabs / worker（00j-00r 取证）+ 历史搜索/分页 + 会话重命名（写回磁盘 `RenameSession`）与置顶（`~/.chatacp/pinned-sessions.json`，置顶行排前）；取证 `40-history-pin.probe.txt`（`renameOpen=True`、`pinnedOnce=True`、`glyph='★'`、`pinnedNow=False`） | 已有 |
| C2 | Plan 提案审批流 | PlanReviewBubble（Approve/Feedback/Edit/Cancel） | ui-plan、ui-permission-presets | plan-review 语义 | 已补（P0，2026-10-20）：plan 行审批条（批准=回发执行指令、反馈=预填输入框并聚焦、取消=收起；新计划到达旧 pending 自动过期）。四态取证 `docs/evidence/2026-10-20/shot-r05/16~19-plan-*`。ChatACP 自身无 plan-review 请求，ACP 协议无对应反向调用，故交互由用户在最新 plan 行触发 | 已有 |
| C3 | 工具/权限审批横幅 | 权限横幅 | ui-user-questions、ui-permission-presets | 权限审批 | 已有（2026-10-21）：elicit 表单询问四态（`00c`-`00f`）+ 写盘审批条（批准/拒绝/自动批准），档位与 pattern 策略见 `ConfirmPolicy`；取证 `00c-elicit-q1.png`、`34-confirm-policy.probe.txt`（`deny.env.Wins`、`ask.terminal`、`default`） | 已有 |
| C4 | 文件变更审阅（diff + 回滚/保留） | Review 面板 hunk 级 stage/unstage/revert | ui-deliverables | diff 审阅 | 已有（2026-10-21）：`TextDiff.HunkSpans` + `HunkRow` + `RevertHunkAsync`，diff 右侧按 hunk 卡渲染「接受/取消接受/还原」；取证 `docs/evidence/2026-10-21/shot-b02-r13/14b-hunks.png`、`14c-hunk-reverted.probe.txt`（落盘回到旧内容、整文件 Undone） | 已有 |
| C5 | 消息操作条 + 编辑重放 | MessageActionBar（Copy/Fork/Edit/More） | ui-message-feedback | 消息 feedback | 已有（2026-10-21）：用户行动作条含 编辑/重放/复制；编辑把原文载入 composer 并聚焦，重放原样再发（busy 时进队列）。取证 `31-chat-actions.probe.txt`（editLoaded=True）与 `31-chat-actions.after.txt`（queuedText=原文） | 已有 |
| C6 | 文件/目录浏览与引用 | packages/file-browser-core | ui-workspace、ui-directory-picker-* | 文件树 | 已有（2026-10-21）：懒加载树 + Git 徽章 + 按类别图标 + 右键菜单（新建文件/目录、重命名、删除到回收站、复制路径/相对路径、资源管理器）+ 内联编辑；`FileTreePanel.axaml:61-84`、`FileTreeViewModel.BeginRename/DeleteRecycle`；取证 `11-filetree.png`、`24-file-filter.png` | 已有 |
| C7 | @ 文件引用（mention picker） | 引用传入 | ui-reference | rewrite 引用 | 已有（2026-10-21）：fuzzy 排序（文件名前缀 > 文件名包含 > 路径包含 > 子序列，同分按路径长度）；取证 `15-mention.probe.txt`（`rankQuery=view` 前缀命中居首、`fuzzyQuery=mvm` 命中 `MainWindowViewModel.cs`） | 已有 |
| C8 | 附件（图片粘贴/拖拽） | 附件缩略图+lightbox | ui-attachment | 附件 | 已有（2026-10-21）：composer 待发送条目（缩略图 + 文件名 · mime · KB + 移除），点缩略图开全窗灯箱（Esc/背景/关闭收起），发送走 ACP image block；取证 `28-image-attach.png` / `28-image-attach.probe.txt`、`28b-lightbox.probe.txt`（`overlay=True`、`overlayAfterClose=False`） | 已有 |
| C9 | 命令面板（Ctrl+K/Ctrl+Shift+O） | cmdk | ui-commands | probe18/19（palette） | 已有（2026-10-21）：`Ctrl+K` 打开命令面板（输入即筛、回车执行、Esc 关闭），动作源与快捷键一览同源；取证 `39-shortcuts.png`、`39-shortcuts.probe.txt` | 已有 |
| C10 | busy 队列/steer | busy 续输入自动发送 | 排队消息 Edit/Remove/Steer | 排队 | 已实现（2026-10-20）：QueuedMessages 排队条 + busy 时提交自动排队 + 回合结束逐条发送 + chip 编辑/取消（MainWindowViewModel.cs QueuedMessage / MainWindow.axaml queuedChip）；对照表另证「R1 唯一 P0」同源 | **已补（P0）** |
| C11 | 设置中心（模型/主题/代理/插件清单） | settings | ui-settings-*（general/models/plugins/plugin-inventory） | probe-settings | 已有（2026-10-21）：设置浮层分「外观 / Agent / 校验 / 代理 / 事实」段，含主题包、字号、agent 配置编辑、Validation、VPN；取证 `25-agent-config.png`、`35-validation.png`、`39-shortcuts.png` | 已有 |
| C12 | 主题切换（多主题/亮暗） | theme 包 | ui-theme | 主题 | 已有（2026-10-21）：页头主题菜单 + 设置页主题包列表（点选即应用并写回 `theme.uiTheme`），`ThemePackService` 插值 `classic/nova/vscode-dark`；代码 `MainWindow.axaml:2269/2480`、`PickThemeCommand` | 已有 |
| C13 | 用量与轨迹（usage/trajectory） | messages 显示 tok/s | ui-trajectory、ui-jobs | 用量显示 | 已有（2026-10-21）：工作台「轨迹」页签按会话流列出每次工具调用（时刻 / 标题 / 类别 / 状态 / 路径），`RefreshTrajectory` 在每次工具更新后重建；取证 `29-trajectory.png` / `29-trajectory.probe.txt`（9 行） | 已有 |
| C14 | 子代理/工作流运行视图 | orca-workflow | ui-subagent、ui-workflow-run、ui-agent-preset | 多 agent | 已有（2026-10-21）：worker 面板（列表/头部 ⋮ 菜单/模型切换/通知三态）+ workflow 脚本库 6 动词；agent preset 编辑见 B2 设置页；取证 `00m-00r-*`、`30-workflow-library.png`、`00r-worker-notify.probe.txt` | 已有 |
| C15 | 通知/未读指示 | NewMessageIndicator | （notification 帧订阅） | 未读点 | 勘误（2026-10-20 parity 表）：`SessionNotification` 已订阅（MainWindowViewModel.cs 约 :1620），`setNotify` Primary/Next/None 已实现——本行先前记的「未订阅」不成立 | 已有 |
| C16 | 快捷键体系统一 | 快捷键集 | ui-input-trigger | 快捷键 | 已有（2026-10-21）：13 条快捷键统一在 `MainWindow.OnKeyDown` 隧道段处理，Ctrl+/ 打开一览浮层（Esc 关闭，文案注明焦点范围）；取证 `39-shortcuts.png` / `39-shortcuts.probe.txt`（count=13、open=True） | 已有 |

## 说明

- zcode 仅产物无源码，「共有」判定以 probe 脚本记录的交互为准，不硬凑。
- 本清单是 R2 的实现范围依据，也是 review round-02 的盘点交付；每实现一项在本表打勾并附 UIA/截图证据路径。
- ChatACP（R1）功能面对照表产出后在 `2026-10-20-chat-acp-parity.md` 展开（S3 批次 1）。
