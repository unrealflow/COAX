# COAX Maturity Round-7 Gap（2026-09-07）

> 基于 main `@091f5b6`（已含 ChatACP Round-6..10 UI 对标）。  
> 本轮 **不** force-push 过期 PR #4（`coax/maturity-round6-history-elicitation`）；新开分支 `coax/maturity-round7-ux`。  
> PR：https://github.com/unrealflow/COAX/pull/5 · tip `@3d3923c`（续推后会前进）

## Gap 表

| ID | 项 | main 现状 | Round-7 处置 | 状态 |
|----|----|-----------|--------------|------|
| R6-P0-1 | History rename/delete | HistoryPopover 仅 list/load | mutations + UI + storeHelpers；**Program.cs** 接线；保留 ↑↓ | **LANDED** |
| R6-P0-2 | Elicitation fail→retry | 失败无提示 | Modals 最小补丁 | **PENDING**（script 已有 fail→retry；**full SFC 未齐**，见 `/tmp/mcp_push_full_slim.json`） |
| R7-1 | Composer autofocus | 仅 draft restore | workerId+activeLocalId → nextTick focus | **LANDED** |
| R7-2 | Lightbox Esc + a11y | 仅遮罩关闭 | Escape capture + role=dialog | **LANDED** |
| R7-3 | Disconnect recovery | 仅文案 | banner+命令面板「重新连接」 | **LANDED** |
| R7-4 | Selection quote | 无 | MessageRow 划词「引用」→ prefill | **LANDED**（`5d4f060`） |
| R7-5 | cwd honesty | 仅 title tooltip | 只读 cwd chip | **LANDED** |

## MUST 检查清单

- [x] 新分支自 main tip，不碰 PR #4
- [x] `DshHistoryMutations.cs` + `GrokSessionDisk` Rename/Delete
- [x] `WorkerService.Api.F` history API；**Program.cs** 接线（未改 ApiDispatcher 整文件）
- [x] `ErrorCodes.HistoryUnsupported`
- [x] HistoryPopover rename/delete + ↑↓ nav 合并
- [x] storeHelpers：`renameHistorySession` / `deleteHistorySession` / `reconnectServer`
- [ ] Modals elicitation fail→retry（完整 SFC：`/tmp/mcp_push_full_slim.json` 或 READY `/workspace/agent-tools/MODALS_PATCHED.vue`；当前 tip 仅 script+template 头）
- [x] Composer autofocus + lightbox Esc/a11y
- [x] App conn-banner + CommandPalette 重连
- [x] MessageRow 划词引用（`5d4f060`，quoteSel/applyQuote/msg-quote-btn）
- [x] ChatHeader cwd chip（无 switcher）
- [x] 本文档

## FREEZE（本轮不做）

- workflow 深编辑器、theme packs 深化、voice、tab drag、Good/Bad
- 完整 i18n、mermaid/mathjax、虚拟列表、wallpaper
- mid-chat cwd 切换
- WorkerService.Api/Run shard 再合并
- 完整 Modals FE-17 拆分（除非 elicitation 必要；本轮仅内联最小补丁）

## 说明

- PR #4 保留为历史参考；本 PR 覆盖其 history/elicitation 端口目标，**不要关闭 #4**。
- Vue 约束：逻辑留在 `.vue` + 可选 `import './X.styles.css'`；无 `*.setup.ts`。
- Modals：已落地 `Modals.styles.css`；`Modals.vue` 需一次完整 `push_files`（~29k slim 或 ~44k READY）。
