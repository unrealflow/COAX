# COAX Maturity Round-8 Gap（2026-09-08）

> Baseline：R7 tip `@0f0e68c` / [PR #5](https://github.com/unrealflow/COAX/pull/5)；main 仍为 `@091f5b6`。  
> 分支：`coax/maturity-round8-ux`（自 `coax/maturity-round7-ux` @ `0f0e68c` 建出）。  
> **CloudAgent 不可用** — 本轮经 GitHub MCP（`user-Github`：`get_file_contents` / `push_files` / `create_pull_request`）落地。

## Gap 分析（相对 Cindy / DSH / ChatACP，R7 之后仍剩）

| 缺口 | 现象 | Round-8 处置 |
|------|------|--------------|
| 键盘 a11y · cmdk | ArrowUp/Down 改 `activeIdx` 后高亮项可能滚出可视区 | R8-1 `scrollIntoView({ block: 'nearest' })` |
| 键盘 a11y · tab close | 关闭控件是 `<span role="button">`，焦点/语义弱 | R8-2 真 `<button>` + reset CSS |
| aria-live 噪音 | `.stream` 整列 `aria-live="polite"` 导致流式朗读刷屏 | R8-3 仅保留 new-msg-pill / working-row |
| splitter 键盘 | 分割条仅鼠标拖拽 | R8-4 `role=separator` + 方向键/Enter·Space |
| history 分派卫生 | R6/R7 在 `Program.cs` 特判 rename/delete | R8-5 迁入 `ApiDispatcher`，Program 只留 `DispatchAsync` |

## MUST 检查清单（R8-1..R8-6）

- [x] **R8-1** `CommandPalette.vue`：`watch` + `nextTick`；`activeIdx` 变后 `#wcs-cmdk .cmdk-item.act` → `scrollIntoView({ block: 'nearest' })`
- [x] **R8-2** `ChatHeader.vue`：tab-close 改为 `<button type="button" … aria-label="关闭会话">`；scoped CSS `border/background/padding/cursor/font` reset
- [x] **R8-3** `MessageStream.vue`：`.stream` 去掉 `aria-live` / `aria-relevant`（保留 `role="log"`）；pill / working-row 不变
- [x] **R8-4** `App.vue`：splitter ARIA + `tabindex=0` + ArrowLeft/Right±16 / Enter·Space `toggleSidebar`（collapsed 跳过）；保留 mousedown/dblclick
- [x] **R8-5** `ApiDispatcher.cs` 增加 `workers.sessions.history.rename|delete`；`Program.cs` 删除对应特判 if 块
- [x] **R8-6** 本文档

## FREEZE（与 R7 相同，本轮不做）

- workflow 深编辑器、theme packs 深化、voice、tab drag、Good/Bad
- 完整 i18n、mermaid/mathjax、虚拟列表、wallpaper
- mid-chat cwd 切换
- WorkerService.Api/Run shard 再合并
- 完整 Modals / store 大拆分

## 过设计过滤（明确拒绝）

- FE-12 / FE-17 / FE-18 / FE-34 等扩展项本轮 **不做**（避免提前主题包、虚拟化、i18n、拖拽 Tab 等）。
- 不新增 `*.setup.ts`；逻辑留在 `.vue`。

## 说明

- 本分支基于 Round-7 tip，**包含 PR #5 全部提交**；对 `main` 开 PR。
- Vue：保持既有行为，仅手术式 a11y / 分派卫生改动。
