# COAX Round5 commercial UX maturity — first-workspace journey

日期：2026-09-05。范围：`server/web`（侧栏空态 + boot 落地 + store 合并）。
分支：`coax/maturity-round5-journey`。对标 Cindy / DSH / ChatACP。

## Gap analysis（vs Cindy / DSH / ChatACP）

| 对标 | 历史缺口 | Round 处置 |
|------|----------|------------|
| **Cindy** 空态引导 | 零工作区仍露出「自动化」段 + 默认落在空 chat | **R5-P0-1** 瘦侧栏 + boot → New Hub |
| **Cindy** QueueDock | 排队可编辑 | ✅ **R4** prior PASS（`updatePendingText`） |
| **Cindy** session tabs | 重命名 / 关最后 Tab | ✅ **R3/R4** prior PASS；本轮不改 last-tab 策略 |
| **DSH** markdown / tables | 转录高亮与表格 | ✅ **prior/verified PASS**（已在 main，本轮不重做） |
| **DSH** PermissionBanner | wait 计时器 | ✅ **prior/verified PASS**（已在 main，本轮不重做） |
| **ChatACP** transcript images | user bubble 重载缩略图 | ✅ **R4** prior PASS |
| **ChatACP** history | Supported 三态 | ✅ **R4** prior PASS |

R3/R4 已关闭绝大多数对标缺口；Round-5 聚焦「第一次打开」旅程与 store 文件卫生，不再扩 workflow / theme。

## MUST（本 PR）

| ID | Item | Status | Files / behavior |
|----|------|--------|------------------|
| **R5-P0-1** | Thin empty sidebar + first-workspace journey | ✅ | `Sidebar.vue`：`workspaces.length===0` 隐藏整块「自动化」（section-head / wf-list / wf-open-row）；Spectator 仍仅有 spectators 时显示。空卡文案「还没有工作区 · 添加后即可开始对话」，主按钮「添加第一个工作区」→ `openModal({ kind: 'ws-add' })`；次要提示「新建 Hub 需先有工作区」。`store.ts`：首次 boot 收敛后若零工作区且 `mainView==='chat'` → `openNewHubView()`，`ui.autoOpenedNewHubOnEmpty` 防重复 |
| **R5-P0-2** | Merge `store.r4.ts` | ✅ | `updatePendingText` / `renameSessionTab` 并入 `store.ts`；`Composer.vue` / `ChatHeader.vue` 改从 `store` 导入；删除 `store.r4.ts` |
| **R5-P0-3** | Docs only for already-done items | ✅ | Markdown highlight/tables、PermissionBanner wait timer：**prior/verified PASS**（见上表，不重实现） |
| **R5-P0-4** | Design doc | ✅ | 本文 |

## Out of scope（本轮 / 延期）

- workflow deep editor（`WorkflowView` 扩展）
- theme packs（`theme.ts` 扩展）
- `WorkerService.Api` / `Run` partial 文件再合并（deferred）
- voice、tab drag、Good/Bad
- last-tab close 策略（保持服务端拒绝 + toast「至少保留一个会话」）

## Notes

- 零工作区自动开 New Hub 只在成功 boot 收敛时触发一次；用户手动回到 chat 后不会再次强制跳转。
- 不发明无工作区的破损 send 路径；CTA 仅指向添加工作区 / New Hub 说明。
