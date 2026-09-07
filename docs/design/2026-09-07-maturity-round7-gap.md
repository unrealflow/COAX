# COAX Maturity Round-7 Gap（2026-09-07）

> 基于 main `@091f5b6`（已含 ChatACP Round-6..10 UI 对标）。  
> 本轮 **不** force-push 过期 PR #4（`coax/maturity-round6-history-elicitation`）；新开分支 `coax/maturity-round7-ux`，把 R6 仍缺的 history/elicitation 最小迁入，并补商业化 UX 跟进项。

## Gap 表

| ID | 项 | main 现状 | Round-7 处置 | 状态 |
|----|----|-----------|--------------|------|
| R6-P0-1 | History rename/delete | HistoryPopover 仅 list/load | 端口服务端 mutations + UI + storeHelpers；保留 main ↑↓ 键盘导航 | MUST → 本 PR |
| R6-P0-2 | Elicitation fail→retry | 失败时不提示、按钮仍「提交」 | Modals 最小补丁：失败不设 submitted、文案「提交失败，请重试」、按钮「重试」 | MUST → 本 PR |
| R7-1 | Composer autofocus | 仅 draft restore | `workerId` + `activeLocalId` 变化后 `nextTick` focus | MUST → 本 PR |
| R7-2 | Lightbox Esc + a11y | 仅点击遮罩关闭 | Escape（capture，优先于 App Esc）+ `role=dialog` + `aria-label` | MUST → 本 PR |
| R7-3 | Disconnect recovery | 门闸页有「重新连接」；conn-banner 无按钮 | banner「重新连接」+ 命令面板「重新连接服务器」+ `reconnectServer()` | MUST → 本 PR |
| R7-4 | Selection quote | 无 | MessageRow 划词浮动「引用」→ `> …\n\n` prefill | MUST → 本 PR |
| R7-5 | cwd honesty | 仅 title tooltip | ChatHeader 只读 cwd chip（截断 + full title） | MUST → 本 PR |

## MUST 检查清单

- [x] 新分支自 main tip，不碰 PR #4
- [x] `DshHistoryMutations.cs` + `GrokSessionDisk` Rename/Delete
- [x] `WorkerService.Api.F` history API + `ApiDispatcher` 路由（main 无 Program.cs 方法表；接线在 ApiDispatcher）
- [x] `ErrorCodes.HistoryUnsupported`
- [x] HistoryPopover rename/delete + ↑↓ nav 合并
- [x] storeHelpers：`renameHistorySession` / `deleteHistorySession` / `reconnectServer`
- [x] Modals elicitation fail→retry（未整文件替换为 R6 Modals 拆分）
- [x] Composer autofocus + lightbox Esc/a11y
- [x] App conn-banner + CommandPalette 重连
- [x] MessageRow 划词引用
- [x] ChatHeader cwd chip（无 switcher）
- [x] 本文档

## FREEZE（本轮不做）

- workflow 深编辑器、theme packs 深化、voice、tab drag、Good/Bad
- 完整 i18n、mermaid/mathjax、虚拟列表、wallpaper
- mid-chat cwd 切换
- WorkerService.Api/Run shard 再合并
- 完整 Modals FE-17 拆分（除非 elicitation 必要；本轮仅内联最小补丁）

## 说明

- PR #4 保留为历史参考；本 PR 覆盖其 history/elicitation 端口目标，**不要关闭 #4**，正文注明 R7 超集。
- Vue 约束：逻辑留在 `.vue` + 可选 `import './X.styles.css'`；无 `*.setup.ts`。
