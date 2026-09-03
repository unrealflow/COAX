# COAX 面板成熟度终审 pass（对标 cindy / dsh / ChatACP → Codex Desktop / Antigravity）

日期：2026-09-03。范围：`server/web`（Vue 3 SPA）。

## 一、对标结论（差距分析）

COAX 已具备：三层 token（Cindy 近单色契约）、busy 排队、通知中心、pin/搜索/排序、
rewind/fork/删除、session tabs、命令面板、主题包 + 密度档、@ 文件引用、图片附件、
plan 审批、changes bar、usage donut、load-earlier、新消息 pill、启动骨架、错误 gate。
**基础盘已到 80 分；离 Codex Desktop / Antigravity 的差距集中在「对话流的成熟度」
与「身份感」，而非功能数量。** 视觉走查（含壁纸包 + 基础 dark 主题截图）与三个
对标代码库分析交叉验证后，剩余差距：

### A. 消息流（核心体验，权重最大）
| # | 差距 | 对标 | 影响 |
|---|------|------|------|
| A1 | 所有行统一 12px gap，无回合节奏 | cindy 按回合分组（回合首大间距/回合内紧） | 长会话失去结构感 |
| A2 | 连续同类工具行不合并 | ChatACP 批组「查看 12 个文件」/ cindy 动词聚合 | agent 长回合刷屏 |
| A3 | tool 状态直接显示英文原文（completed/running） | 全 UI 中文 | 廉价感 |
| A4 | busy 无「正在处理…」运行指示行 | dsh TurnStatus shimmer + ≥N s 计时 | 用户不知 agent 是否活着 |
| A5 | Think 流式无耗时 | cindy "Thinking"+计时 / dsh Think 行 | 同上 |
| A6 | 代码块无语言标签 | cindy/dsh 语言 banner + copy | 可读性 |
| A7 | 长会话 DOM 无优化 | ChatACP content-visibility + 80 行窗口 | 长会话卡顿 |
| A8 | user 气泡无对话感圆角 | ChatACP 右下 4px 收角 | 视觉细节 |
| A9 | assistant 消息 hover 无时间 | cindy hover 时间戳 | 可用性 |

### B. 身份系统（Codex/Antigravity 都有）
| # | 差距 | 对标 | 影响 |
|---|------|------|------|
| B1 | Worker 无 monogram 头像（侧栏只有状态点） | cindy/Codex agent 头像位 | 无身份感、扫描性差 |
| B2 | 折叠 rail 只剩点，无法区分 worker | dsh 56px 图标轨 | rail 形同虚设 |

### C. Composer（对话产品的脸）
| # | 差距 | 对标 |
|---|------|------|
| C1 | 切 worker 丢草稿 | cindy per-session 草稿持久化 |
| C2 | 无输入历史（↑ 回溯） | ChatACP 终端式 ↑ 历史 |
| C3 | 排队只有「N 条」pill，逐条不可见/不可删 | cindy QueueDock 逐条编辑删除 |

### D. 全局
| # | 差距 | 对标 |
|---|------|------|
| D1 | toast 无 hover 暂停（阅读中被吞） | cindy hover 暂停 |
| D2 | 断线只有侧栏底部小字 | 商业产品主区顶部提示条 |
| D3 | 空态只有 kbd 提示，无可点建议 | Codex/Antigravity 建议提示词；文案「Stop 取消运行」中英混排 |
| D4 | New Hub 快速卡无副文、图标 hover 无反馈 | Codex 卡片 desc |
| D5 | gate 未提独立启动方式 | — |

不做的（评估后排除）：壁纸 scrim / 全局 text-shadow（用户已通过 imageWeight 自主
调节，覆盖会破坏已有偏好）；滚动条 auto-hide（webkit 常显 8px 已够克制）；
消息级虚拟化窗口（A7 的 content-visibility 已覆盖长会话成本，窗口化复杂度高收益小）。

## 二、本轮改动清单（D 系列 = 本 pass 编号 D1…）

1. **D1 回合节奏**：stream gap 12→8，user 回合首 margin-top +10；user 气泡右下 4px 收角。
2. **D2 工具批组**：连续同 toolKind（≥2）合并为「N 个调用」组行，可展开（ToolGroupRow）。
3. **D3 状态中文化**：toolStatusText 映射（完成/运行中/失败/已取消/等待中），空状态隐藏。
4. **D4 运行指示行**：busy 时消息流末尾 shimmer「正在处理 + ≥5s 计时」。
5. **D5 Think 计时**：流式思考行显示「思考中 · Xs」（≥3s）。
6. **D6 代码块语言标签**：pre[data-lang] CSS 伪元素标签（左上角 10px 大写）。
7. **D7 长列表性能**：消息行 content-visibility:auto（流式中的行除外）。
8. **D8 monogram 头像**：WorkerRow / rail / ChatHeader 三处，28/24px 圆片 +
   状态点叠层（灰底近单色契约，hub 琥珀字）。
9. **D9 草稿持久化**：per-workerId localStorage；切选/刷新不丢。
10. **D10 输入历史**：↑（光标在首）回溯最近 50 条，↓ 恢复草稿。
11. **D11 队列逐条可见**：排队消息逐条摘要 + 单条 ✕ + 全部取消/立即发送。
12. **D12 toast hover 暂停**：mouseenter 暂停计时、mouseleave 按剩余时长续走。
13. **D13 断线 banner**：主区顶部琥珀条（booted 后非 connected 时）。
14. **D14 空态建议**：hub/worker 各 3 条建议提示词（点击填入 composer），
    快捷键行中文化（Enter 发送 · Shift+Enter 换行 · Ctrl+K 命令面板）。
15. **D15 New Hub 快速卡**：加副文描述 + hover 图标 accent。
16. **D16 gate 文案**：补充独立启动脚本说明。
