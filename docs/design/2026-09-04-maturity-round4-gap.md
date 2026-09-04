# COAX Round4 commercial UX maturity — shipped checklist

日期：2026-09-04。范围：`server/web` + WorkerServer sessions/messages API。
分支：`coax/maturity-round4-ux`。对标 Cindy / DSH / ChatACP。

## Gap analysis（剩余商业痛点）

| 对标 | 缺口 | Round-4 处置 |
|------|------|--------------|
| **Cindy** QueueDock | 排队消息只读，无法改字再发 | **R4-P0-1** inline edit |
| **Cindy** session tabs | Tab 仅关闭，无重命名 | **R4-P0-3** dblclick + 右键「重命名」 |
| **DSH** process honesty | Worker 行 tooltip 无 PID/CPU/mem/uptime（metrics SSE 已有） | **R4-P0-2** metrics 拼进 `rowTitle` |
| **DSH** turn polish | 回合 footer 已在 Round-3 落地 | 本轮不改 |
| **ChatACP** transcript images | send 带图但 user bubble 重载后无缩略图 | **R4-P0-5** 持久 `Images` + MessageRow 条 |
| History empty | 单空态文案，无法区分加载失败 / 真空 / 不支持 | **R4-P0-4** 三态 |

Prior rounds 已交付：queue 可见、plan、changes Keep/Undo、NewHub、history 列表、turn footer、tab close、CN、shortcuts。

## MUST（本 PR）

| ID | Item | Status | Files / behavior |
|----|------|--------|------------------|
| **R4-P0-1** | Queue inline edit | ✅ | `store.updatePendingText`；`Composer.vue` 点击排队文本 → input；Enter/blur 保存、Esc 取消；空文本仅当仍有 images；✕ 仍可删 |
| **R4-P0-2** | Worker metrics tooltip | ✅ | `WorkerRow.vue` `rowTitle`：有 `store.metrics[id]` 时追加 `PID · CPU% · mem · 运行 Xs`（`fmtBytes`）；无 metrics 保持安静 |
| **R4-P0-3** | Session tab rename | ✅ | `workers.sessions.rename`（ApiDispatcher → `RenameSession` → `WorkerSession.Title` + FireWorkerChanged）；`renameSessionTab`；ChatHeader 双击 `.tab-label` inline + 右键「重命名」`promptModal`；close × / last-tab toast 不变 |
| **R4-P0-4** | History empty dual-state | ✅ | `SessionListResult.Supported`：`ListSessionsAsync` null → `Supported=false`；磁盘/RPC 空列表 → `Supported=true`。HistoryPopover：加载失败「加载失败」；`supported===false`「当前 Agent 不支持会话历史」（无 send-first hint）；真空「暂无历史会话」+ hint |
| **R4-P0-5** | Transcript images | ✅ | `WorkerMessageRecord.Images` / `WorkerMessageImage`；`RunPromptAsync` 用户消息写入；TS `images?`；MessageRow 缩略图条 + lightbox；snapshot/SSE 随 model 序列化 |

## Out of scope（本轮）

voice、full i18n、Good/Bad、tab drag、wallpaper、mid-chat cwd switch、virtualization、workflow deep editor、metrics 行内微标（仅 tooltip）。

## Notes

- `WorkerService.ListSessions` 旧逻辑 `?? new SessionListResult()` 会把「不支持」折叠成真空；本轮改为显式 `Supported`。
- 图片持久化用 `dataUrl` 优先（面板 send 形状）；仅 `data`+`mimeType` 时 MessageRow 拼 data URL 预览。
