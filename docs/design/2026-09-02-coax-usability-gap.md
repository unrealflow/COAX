# 2026-09-02 — COAX 面板易用性差距分析与改进规格（vs cindy / dsh / chatacp）

状态：designer 分析完成，进入实现
负责人：ChatACP Worker Server（COAX）
分析来源：worker `w_f4c43ba9`（designer+reviewer duty）只读分析，产出 3×P0 / 16×P1 / 11×P2

## 0. 分析范围与方法

- 主分析对象：`server/web/src` 全部组件 + store/theme/api/util + tokens.css/base.css，以及
  `docs/design/2026-09-02-worker-server-dotnet-vue.md`（v3 设计正本，明确标注参考 cindy/dsh/chatacp 语义）。
- 参照一 cindy：`D:/SDK/cindy`（help-knowledge 功能文档、product-rules、renderer 生产组件
  MessageActionBar / NewMessageIndicator / JumpToBottomChip / ThinkingCard / PlanReviewBubble 等）。
- 参照二 dsh：`D:/SDK/deepseek-harness/apps/web`（DOM 快照级证据）+ `packages/client` 的 `ui-*` 包。
- 参照三 chatacp：`D:/SDK/ChatACP/media/acp-workers/panel.html` + `media/acp-chat/chat.html`
  （COAX 的同源移植对象）。

结论：COAX 面板框架质量高（三层 token、滚动契约、SSE 收敛、骨架/空态、折叠 rail、主题包系统均已具备），
差距集中在交互闭环缺失（消息不可编辑、plan 不可审批、改动不可回滚）、信息只收不用
（metrics 收了不展示、notification 帧未订阅）、busy 态消息静默丢失等硬伤。

---

## P0（明显影响使用/体验硬伤，必须改）

### 1. busy 时 Composer 输入被静默丢弃，无排队、无提示

- 现状：`Composer.vue` `send()` 开头 `if (!body || props.worker.busy) return;`——busy 时按 Enter 静默丢弃。
- 参照：cindy busy 时继续输入，回合结束后按序自动发送；dsh 排队消息可 Edit/Remove/Steer；
  chatacp `#sendQueue` 发送队列展示。
- 影响：长回合期间编辑好的指令回车后凭空消失，无提示，最伤信任。
- 建议：busy 时 Enter 入队 → composer 上方"N 条排队消息"pill（可查看/取消）；busy→idle 自动 flush；
  至少禁用输入并提示，杜绝静默丢失。

### 2. Plan 审批交互缺失：agent 提出 plan 后用户无法批准/编辑/反馈

- 现状：`MessageRow.vue` 对 `kind === 'plan'` 仅静态渲染 `plan-row`，无操作按钮；store/API 无 plan 审批通道。
- 参照：cindy PlanReviewBubble（Approve / Feedback / Edit / Cancel，批准后保留 approved 态）；
  dsh plan-review 快照（Approve / Refuse / Chat about it）。
- 影响：plan 是 Agent 工作流核心关卡，COAX 只能展示不能决策，等于删除用户控制点。
- 建议：服务端拦截 ExitPlanMode → `plan/requested` SSE 帧 + pending；`plan.respond` API；
  前端 plan 卡升级为审批卡（Approve / 反馈 / 卡内编辑 / 取消 + 已批准态）；无面板连接按 deny 回传。

### 3. 文件改动不可审阅、不可回滚：ChangesBar 只有文件名

- 现状：`ChangesBar.vue` 只渲染 `writtenFiles` 文件名 pill，点击仅 openFile；无 diff、无 keep/revert。
- 参照：cindy Review 面板 = 真实 git diff（hunk 级 stage/unstage/revert）；
  chatacp changes 区带 Undo All / Keep All。
- 影响：写文件是 COAX 核心价值，但用户看不到内容也无法撤销——成果可见性硬伤。
- 建议：服务端 `open_diff` 真实现（磁盘 vs 基线/git）；前端 ChangesBar 升级为可展开变更卡
  （文件名 + 行数徽章 + 内联 diff + 打开/复制/还原）；还原走 `workers.revert_file`（写回基线快照）。

---

## P1（明显提升易用性，应改）

### 4. 消息操作条缺失

- 现状：msg-meta 只有角色标 + copy。
- 参照：cindy MessageActionBar（assistant [Copy][Fork][More]；user [Time][Copy][Fork][Edit][More]）；
  dsh [Copy][Good][Bad][Branch] + 回合尾 `Ran for Xs Y tok/s`。
- 建议：assistant=[Copy][Fork→新会话][More(删除)]；user=[时间][Copy][Edit(仅末条)][More]；
  回合末展示用时/token（复用 usageDisplay）。

### 5. 消息编辑/重放（rewind）能力缺失

- 参照：cindy Edit 最后一条 user 消息 → rewind（丢弃之后内容重发，savepoint 回滚文件改动）。
- 建议：服务端 `workers.rewind`；前端 user 气泡 Edit → 原地 textarea → 提交重放；
  附"将回退此消息之后的内容"说明。

### 6. 附件能力缺失

- 现状：附件按钮 disabled + "附件（即将支持）"。
- 参照：cindy 粘贴/拖拽图片缩略图 + lightbox；`@` picker（文件+目录 fuzzy）；chatacp attachImage + pendingImages。
- 建议：图片粘贴/拖拽 → 缩略图条 → 发送（ACP image content block 转发）；`@` 文件 picker 插入 `@path`；
  未实现前隐藏 disabled 占位按钮。

### 7. Markdown 渲染能力落后

- 现状：marked + DOMPurify，无语法高亮、无 mermaid/mathjax、宽表格溢出。
- 参照：chatacp 引入 highlight.js + mathjax + mermaid；dsh 有 math/wide-table 专项测试。
- 建议：highlight.js 语言子集；mermaid/mathjax 懒加载（仅当文本含对应围栏）；宽表格 `overflow-x:auto`。

### 8. 侧栏无搜索、排序/筛选、pin、右键菜单

- 参照：cindy sidebar 搜索框、状态过滤、排序、Pin、右键菜单（Pin/Rename/Move/Archive/Delete）。
- 建议：搜索框（标签/agent/duty/路径包含匹配）；最近活跃排序；pin 段（localStorage）；
  右键菜单（重命名/复制 id/新建对话/删除）。

### 9. 完成通知中心缺失

- 现状：`notification/available|consumed` SSE 帧未订阅；`worker/metrics` 收了不渲染。
- 建议：sse.ts 补注册；store 维护 notifications[]；侧栏 footer 铃铛段展开列表；metrics 接 worker 行 tooltip。

### 10. 消息流无"新消息计数"pill；滚动回底仅有裸 FAB

- 参照：cindy NewMessageIndicator（"↓ N 条新消息"居中 pill）+ JumpToBottomChip。
- 建议：FAB 升级为居中 pill：无未读"回到底部"，有未读"↓ N 条新消息"；点击平滑滚动并清零。

### 11. 无消息流性能保护

- 现状：transcript 全量 v-for；`messagesTruncated` 从不渲染截断提示。
- 建议：截断提示 + "加载更早"（新 API 或复用 sessions.load）；`content-visibility:auto` 窗口渲染兜底。

### 12. 命令面板：无 fuzzy、无快捷键提示、覆盖面窄

- 建议：fuzzy 匹配（字符序列包含 + 前缀加分）；动作扩充（新建对话/导出/通知/主题包/日志/侧栏）；
  底部快捷键提示；composer `/` 斜杠命令共用注册表。

### 13. 全局快捷键覆盖不足

- 建议：`util/shortcuts.ts` 注册表：Ctrl+N 新建 Hub、Ctrl+Shift+O 命令面板、Ctrl+Enter 发送备选、
  Ctrl+\ 折叠侧栏、Ctrl+Shift+W 停止；图标按钮补 tooltip 提示。

### 14. 权限/elicitation 请求缺少等待态与失败重试

- 建议：pending 卡显示等待时长（每秒刷新）；响应失败变 error 态 + 重试按钮；
  elicitation 提交后"已提交，等待 agent 继续…"。

### 15. 无障碍缺失

- 现状：弹窗无焦点陷阱、流式区域无 aria-live。
- 建议：焦点陷阱（首元素聚焦、Tab 循环、关闭还原）；`role="dialog" aria-modal="true"`；
  MessageStream `role="log" aria-live="polite"`。

### 16. Worker 行与 session tab 信息/操作缺口

- 建议：WorkerRow notify 徽章渲染 + 最近活跃相对时间；session tab 完整标题 tooltip + 右键（重命名/关闭）；
  HistoryPopover 条目删除/重命名（可 P2）。

### 17. Workflow 编辑器：诊断无行号、无查找、run 历史缺失

- 建议：诊断解析行号点击跳行高亮；Ctrl+F 简易查找；run ���史折叠区（最近 5 次）；
  reveal 升级"在资源管理器显示"。

### 18. 设置入口缺失

- 建议：设置弹窗（常规：连接/版本/主题包；Server：config 只读 + 关键项内联修改；关于）。
  P1 内可只读展示 + 引导改 config.json。

---

## P2（锦上添花）

- C1 空态文案按 worker.role 区分（hub vs worker）。
- C2 Gate 连接失败引导（15s 未收敛 → server 未响应 + 重载；UNAUTHORIZED → 清 token）。
- C3 Toast 关闭按钮 + error 操作槽 + 长文本展开。
- C4 日志面板级别筛选 + 搜索 + 导出。
- C5 i18n 文案抽字典（en/zh）+ 主题弹窗字号/密度档位。
- C6 会话历史弹层删除/重命名。
- C7 Session tab 关闭/拖拽排序/右键重命名。
- C8 消息时间分组/日期分隔线（服务端补 `at`）。
- C9 per-turn cost 显示（服务端按模型单价估费）。
- C10 语音输入（Web Speech API 基础 dictation）。
- C11 Workflow 编辑器 Ctrl+/ 注释、括号配对、host 函数 hover 提示。

---

## 最终规格（实现清单）

### A. P0

| # | 范围 | 实现要点 | 验收标准 |
|---|---|---|---|
| A1 | busy 输入不丢失 | Composer + store：pendingQueue；busy 入队 + pill；busy→idle flush（300ms 防风暴）；WORKER_BUSY 也入队 | busy 连发 3 条，回合结束自动依次发出；pill 可展开/取消；不出现消息消失 |
| A2 | Plan 审批闭环 | 服务端拦截 ExitPlanMode → plan/requested + pending；plan.respond；前端审批卡（Approve/反馈/编辑/取消 + 已批准态）；无面板连接 deny 回传 | echo agent 触发 plan → 可交互审批卡；Approve 后继续；刷新后 pending 恢复 |
| A3 | 改动可审阅可回滚 | 服务端 open_diff 真实 diff；workers.revert_file 写回基线；前端 ChangesBar 变更卡（行数徽章 + 内联 diff + 打开/复制/还原） | 写入 3 文件后显示每文件 diff；还原回基线；越界报错明确 |

### B. P1（B1–B15，见上文各条建议）

### C. P2（C1–C11，见上文各条建议）

实施顺序：A1→A2→A3 → B4/B1/B2（渲染与操作）→ B5/B6/B7/B8（信息密度）→ 其余 P1 → P2 按需。
A、B 全部完成后达到与 cindy/dsh/chatacp 对齐的成熟商业产品形态。

---

## 附：实现状态追踪

| # | 状态 | 说明 |
|---|---|---|
| A1 | 待实现 | |
| A2 | 待实现 | |
| A3 | 待实现 | |
| B1–B15 | 待实现 | |
| C1–C11 | 待实现 | |
