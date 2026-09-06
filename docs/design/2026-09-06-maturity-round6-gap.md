# COAX Round6 commercial UX maturity — history elicitation

日期：2026-09-06。范围：磁盘历史 rename/delete（Grok/DSH）+ elicitation 失败重试。
分支：`coax/maturity-round6-history-elicitation`。对标 Cindy / DSH / ChatACP。

## Gap analysis（vs Cindy / DSH / ChatACP）

| 对标 | 历史缺口 | Round 处置 |
|------|----------|------------|
| **Cindy / ChatACP** 历史管理 | 可列/加载，但不可重命名/删除磁盘历史 | **R6-P0-1** Grok/DSH 磁盘 mutate + HistoryPopover 行操作 |
| **Cindy** elicitation | 提交失败后表单锁死或假成功 | **R6-P0-2** 失败显示错误 + 重试，成功仍「已提交，等待 agent 继续…」 |
| **DSH** markdown / PermissionBanner | prior PASS | 本轮不重做 |
| **ChatACP** history Supported 三态 | ✅ R4 prior PASS | 保留 search / load-more / empty 三态 |

R5 已关闭首开旅程；Round-6 只补历史管理与 elicitation 韧性，不扩 workflow / theme。

## MUST（本 PR）

| ID | Item | Status | Files / behavior |
|----|------|--------|------------------|
| **R6-P0-1** | History rename + delete | ✅ | `GrokSessionDisk` / `DshHistoryMutations` 最小磁盘 mutate；`WorkerService.Api.F` + `Program.cs`：`workers.sessions.history.rename` / `.delete`；`storeHelpers` + `HistoryPopover` 行内重命名（prompt）/ 删除（confirm），成功刷新列表 |
| **R6-P0-2** | Elicitation fail→retry | ✅ | `ElicitationDialog.vue`：`respondElicitation` 失败不设 `submitted`，显示「提交失败，请重试」并将主按钮改为「重试」；成功仍「已提交，等待 agent 继续…」。`Modals.vue` 因 MCP 体积限制拆出子组件（行为等价） |
| **R6-P0-3** | Design doc | ✅ | 本文 |

## Unsupported-agent degrade

- 非 Grok / 非 DSH → `HISTORY_UNSUPPORTED`，中文错误「当前 Agent 不支持磁盘历史重命名/删除（仅 Grok / DSH）」。
- 找不到磁盘条目 → `SESSION_NOT_FOUND`。
- 列表能力仍走既有 `Supported` 三态（R4）；本轮不改变非磁盘 agent 的 list/load 语义。

## Out of scope / OVERDESIGN rejected

- workflow deep editor / theme packs / voice / tab-drag / Good-Bad 反馈
- WorkerService.Api·Run shard 再合并
- 将 helpers paste 回巨型 `store.ts`
- ACP 通用 session/rename·delete RPC（仅磁盘路径；非 grok/dsh 明确 unsupported）
- ApiDispatcher 内嵌 history cases（本轮由 `Program.cs` `/api` 直连同名 method；可选 follow-up）

## Notes

- Grok：改 `summary.json` 的 `session_summary` + `updated_at`；删除整会话目录。
- DSH：best-effort 写 sidecar `title`；删除整会话目录（含 zstd 日志）。
- 删除为破坏性操作：前端二次确认。
- Modal 拆分（MCP size-split，非功能扩张）：`ElicitationDialog` / `CreateWorkerModal` / `ThemeModal` / `SettingsModal` / `WsModal`。
