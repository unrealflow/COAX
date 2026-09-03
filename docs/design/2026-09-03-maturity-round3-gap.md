# COAX 面板第三轮成熟度差距分析与改进（对标 cindy / dsh / ChatACP）

日期：2026-09-03。范围：`server/web`（Vue 3 SPA）。
前置：`2026-09-02-coax-usability-gap.md`、`2026-09-03-ui-maturity-pass.md`、`2026-09-03-maturity-round2-gap.md`。

## 〇、本轮结论（复盘）

对当前 `server/web` 与既有设计文档交叉核对后：

- Round1 P0/P1（busy 队列、plan 审批、changes diff、消息操作/编辑、附件、markdown、侧栏 pin/搜索、通知、命令面板、a11y、设置、workflow 查找等）在主分支代码中已落地。
- UI maturity D1–D16（回合节奏、工具批组、运行指示、Think 计时、代码语言标签、monogram、草稿、输入历史、队列可视、toast 暂停、断线条、空态建议等）已落地。
- Round2 P0（New Hub 工作区/模型拉起、grok/dsh 磁盘历史、open_file 诚实反馈、start-server 重建同步）已落地。

相对 cindy（DESIGN.md 近单色 / pill / 零页内阴影）、dsh（工作区 dashed trigger / TurnStatus）、ChatACP（对话几何 / 会话 tabs），基础盘已达商业可用；本轮仅处理仍造成「未完成感 / 中英混排 / 误导 stub」的残留项。

分析依据：COAX `server/web` 源码、仓库设计文档、Cindy `docs/design-rules/DESIGN.md`（GitHub raw）、ChatACP `media/acp-*` 目录清单。未实机打开 cindy.app / dsh-desktop GUI。

## 一、Round3 改进项（全部实现）

| # | 差异 | 现状 | 对标 | 改动 |
|---|------|------|------|------|
| R3-1 | 会话历史标题英文 | HistoryPopover 标题 Session history | 全 UI 中文 | 改为「会话历史」 |
| R3-2 | 历史空态不可解释 | 仅「当前 Agent 暂无历史会话」 | Cindy 空态指向首个动作 | 增加「发送第一条消息后会出现在这里」 |
| R3-3 | New Hub 附件假 stub | disabled「附件（即将支持）」 | Composer 已支持粘贴/拖拽/@ | 移除 stub，避免误导 |
| R3-4 | Gate 文案偏 VS Code | 主 CTA 复制 VS Code 命令 | COAX 独立启动脚本 | 独立脚本优先 + 复制 start-server.ps1 |
| R3-5 | 长会话无日期分隔 | 消息流无日界线 | Cindy/ChatACP 时间分组 | MessageStream 插入今天/昨天/日期分隔 |

## 二、明确延期（Won’t do this round）

| 项 | 原因 |
|----|------|
| Session tab 关闭 / 拖拽排序 / 右键重命名 | 服务端尚无 workers.sessions.close/rename API；需单独后端轮次 |
| 语音输入 | 依赖 Web Speech + 权限 UX；非阻塞商业可用性 |
| Workflow 注释 / 括号配对 / host hover | 编辑器增强，收益低于对话主路径 |
| 完整 i18n 字典（en/zh） | 当前产品中文优先已满足；字典化另立轮次 |
| 消息级虚拟化窗口 | content-visibility 已覆盖长会话成本 |

## 三、验收

- History 弹层标题为中文；空列表有首条消息引导。
- New Hub 页无「即将支持」附件按钮。
- 无 token / server 未响应 gate 文案以 scripts start-server 为主路径。
- 跨日转录出现日期分隔线（有 at 的消息）。
- npx tsc --noEmit / npm run build（在 server/web）通过。

## 四、实现清单

| 文件 | 改动 |
|------|------|
| server/web/src/components/HistoryPopover.vue | R3-1 / R3-2 |
| server/web/src/components/NewHubView.vue | R3-3 |
| server/web/src/App.vue | R3-4 |
| server/web/src/components/MessageStream.vue | R3-5 |
| docs/design/2026-09-03-maturity-round3-gap.md | 本文档 |
