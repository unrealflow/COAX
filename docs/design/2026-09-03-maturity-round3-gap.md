# COAX Round3 commercial UX maturity — shipped checklist

日期：2026-09-04。范围：`server/web` + WorkerServer sessions/writes API。
分支：`coax/maturity-round3-ux`。对标 Cindy / DSH / ChatACP。

## Shipped（本 PR MUST）

| ID | Item | Status | Files / behavior |
|----|------|--------|------------------|
| **R3-P0-1** | Completed-turn status | ✅ | `MessageRow.vue` footer：`运行 Xs · 入 A / 出 B tok`（+ tok/s / 缓存%）；`MessageStream.vue` 记录 `store.lastTurnElapsedMs`（busy 结束）；`UsageDisplay` 既有字段 |
| **R3-P0-2** | Session tab close | ✅ | `workers.sessions.close`：`ApiDispatcher` → `WorkerService.CloseSession` → `store.closeSessionTab` → `ChatHeader` hover × + 右键「关闭」。**Last tab：block + toast「至少保留一个会话」**（不自动新建）。关闭当前 Tab 时选中右邻（否则左邻） |
| **R3-P0-3** | ChangesBar Keep/Undo All | ✅ | Header「全部保留」→ `workers.dismiss_writes`；「全部还原」→ confirm → `workers.revert_all`（失败 toast；客户端可回退逐文件）。成功清 list |
| **R3-P0-4** | NewHub attach stub | ✅ | 已无 disabled「即将支持」附件 CTA（核实 `NewHubView.vue`） |
| **R3-P1-1** | CN leftovers | ✅ | Plan CTA「批准」；PermissionBanner 英文 Allow/Deny/Approve →「批准」「拒绝」；History 标题「会话历史」 |
| **R3-P1-3** | Ctrl+Shift+O | ✅ | `matchShortcut('cmdk')` = mod+K **或** mod+Shift+O；SHORTCUTS 标签已更新；`App.vue` 既有 cmdk 接线 |
| **R3-P1-8** | Richer usage | ✅ | 并入 P0-1（入/出 + 缓存%） |

## Out of scope（本轮）

full i18n、voice、tab drag、Good/Bad、workflow deep editor shortcuts、virtualization、wallpaper、mid-chat cwd switch。

## Notes

- Turn duration：优先客户端 `busySince` 累计（写入 `lastTurnElapsedMs`）；无则回退 user→assistant `at` 差。
- `workers.revert_file` 现同步从 `WrittenFiles` 移除并 `FireWorkerChanged`。
