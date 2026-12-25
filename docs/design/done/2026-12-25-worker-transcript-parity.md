# Worker / Subagent 会话面板与主 Chat 面板：差异清单与统一（2026-12-25）

## 结论

- 面板骨架（worker 头、会话标签、transcript、composer 三下拉、上下文环、停止键）已经与主 Chat 同形；
  用户看到的「没对标」落在**会话流的行投影**：主 Chat 直接消费 ACP `session/update` 并逐分片建行，
  Worker 面板消费 `WorkerPool` 二次投影的 `WorkerMessageRecord` 再映射一遍，工具行只拿到
  `label / kind / status / detail`，没有 Diff、输出全文、图片、读取行区间与引用站点。
- 本轮把「ACP 工具调用 → 工具行」收敛成一份实现 `TranscriptProjection`
  （`desktop/Coax.Desktop/ViewModels/TranscriptProjection.cs`），主 Chat、Worker 面板、两条旁观来源都走它；
  多帧合并规则收敛到 `GrokToolCallMerge`（`desktop/Coax.Acp/GrokToolCallMerge.cs`）。
- 面板层（创建、发送、停止、切换、用量环、输入栏附件）本轮不改行为，只把行映射接到同一投影上。

## 逐项差异（改造前）

| 能力 | 主 Chat（`SessionRuntime.Rows`） | Worker 面板（`WorkerTranscript`） | 本轮处置 |
|---|---|---|---|
| 消息来源 | ACP `session/update` 事件驱动（`ApplyCore`） | `WorkerPool.Messages` 快照轮询 + 按 id 差量合并 | 保留：进程边界决定只能快照；分片合并语义已一致（连续同类并入尾行） |
| 工具气泡名 | MCP `Server Action` / terminal `Run: 说明` / agent 标题 | 记录上的 `Label` 原样 | 统一：`TranscriptProjection.ToolBubbleTitle` |
| 输入段 | 截断后的 `rawInput` JSON | `DetailSections`（输入 / 输出两段纯文本） | 统一：输入段；输出段改由结果解析生成 |
| Diff 段 | `GrokToolResult.Diffs` → `Changes` 段 | 无 | 统一：`ApplyResult` |
| 输出全文 / 内联段 / 预览 | `SetFullOutput` + `BindOutputBody` + `RefreshPreview` | 无（只有一段正文） | 统一 |
| 图片产物段（view_image / 截图） | 有（缩略图，展开时解码） | 无 | 统一：`ApplyResult` 里补 `Image` 段 |
| read 行区间 / 点击定位到行 | 有（`StartLine` / `EndLine`） | 无 | 统一 |
| WebSearch 引用站点 | 有（按域名进动词组） | 无 | 统一 |
| 完成 / 失败折叠 | `ToolRow.OnStatusChanged` → `FoldContract.AfterToolDone` | 状态写入后同样触发（共用 `ToolRow`） | 已一致 |
| 思考折叠与粘性档 | `FoldContract` + 会话粘性档 | `FoldContract` + `WorkerThinkingFoldMode` | 统一到 `CreateThoughtRow` / `ApplyThoughtUpdate` |
| 分段（工具打断正文段、正文冻结思考） | 有（`CloseSegmentCore` / `PauseThoughtSegment`） | 无段概念（记录本身就是独立行） | 保留差异：Worker 来源已按记录分段 |
| 行合并 / 动词组 / 截断组头 | `NormalizeDisplayRuns` | 平铺 | 未做，记后续（面板宽度与信息密度不同，需单独定分组阈值） |
| 显示更早 / 历史翻页 | `RevealedRows` + 源文件游标 | 无（走「On-disk session history」另开页） | 保留差异 |
| 审批卡 / 交互请求 | 有 | worker 恒自动批准，无卡 | 保留差异（设计如此） |
| 停止 | 会话级 stop（回合 abort） | 停该 worker 进程 | 保留差异；文案待统一评审 |
| 输入栏 | Composer（模式 / 模型 / 思考、上下文环、附图、斜杠） | 同形三下拉 + 上下文环 + 附图 | 已对齐 |
| 会话切换 | 左栏会话列表 + 标签 | `WorkerSessionTabs`（同进程多 ACP 会话） | 已对齐 |
| 用量显示 | `ContextDonut` + 状态栏 tokens | `WorkerDonut`（同一环几何与百分比口径） | 已对齐 |
| 旁观（子代理） | 子代理链接行 → 只读时间线 | 同一只读时间线；工具行只有标题 | 本轮统一行投影；只读 / 无 composer 保留 |
| worker 槽位旁观 | — | 每条 `session/update` 追加一条消息（流式分片与工具多帧各占一行） | 本轮修：文本并尾行、工具按 toolCallId 原地合并 |

## 统一方案（已落地）

1. `TranscriptProjection`（唯一「工具调用 → 行」实现）
   - `CreateToolRow(call, id, meta)`：名称、气泡名、输入段、状态、类型、路径。
   - `ApplyToolCall(row, call, isUpdate, allowTitleFromUpdate, meta)`：MCP / terminal / agent 标题口径，
     回放期不覆盖已有标题（对应主 Chat 的 `055b949` 规则）。
   - `ApplyResult(row, result, isUpdate, absolutePath)`：Diff 段、输出全文 + 内联段 + 预览、图片段、
     read 行区间与写前基线；返回 `ToolResultShape` 给主 Chat 记账（Quick Open / 基线 / 写盘台账留在主 Chat）。
   - `CreateThoughtRow` / `ApplyThoughtUpdate`：思考折叠与结束档。
   - `DiffBodyOf` / `StripReadLineNumbers` / `CapBody` 一并搬入，主 Chat 的私有副本删除。
2. `GrokToolCallMerge`（`Coax.Acp`）：首帧 `rawInput` + 末帧 `content / title / status` 合到同一条
   `GrokToolCall`；`Raw` 顶层键浅合并。Worker 池、子代理时间线与旁观都用它。
3. `WorkerPool`：每槽 `ToolCalls` 记录合并帧，`ToolCallOf(workerId, messageId)` 给面板；
   `_spectatorCalls` 给旁观条目，`SpectatorToolCallOf(spectatorId, messageId)`。
   worker 槽位旁观改为：文本并尾行、工具按 `toolCallId` 原地更新（原来一条更新一行）。
4. `SubagentTimelineEntry.Call`：主会话子代理的时间线同样保留合并帧；
   `SubagentSpectator.ToolCallOf("spec_tool_<id>")` 供旁观会话流取用。
5. VM 侧（`MainWindowViewModel.Overlays`）：`SyncTranscript` 增加 `toolCallOf` 解析器；
   `ToToolRow` / `UpdateWorkerRow` 有合并帧时走 `TranscriptProjection`，没有时按记录字段兜底
   （外部通道写入 / 早期记录）。

## 保留的差异（有意）

- 旁观只读：无 composer、无停止、无审批（子代理由主会话 / worker 回合控制）。
- worker 的停止是进程级；主会话的停止是回合级。两者文案与确认流程需要单独评审，本轮不改。
- 主 Chat 的分段（工具打断正文、正文冻结思考）依赖事件顺序；worker transcript 是记录快照，
  记录本身已经分段，不再套用段状态机。
- 动词组 / 截断组分头：worker 面板仍平铺。分组阈值与面板宽度绑定，留给单独一轮。
- 「显示更早」翻页：worker 走磁盘会话历史页，不在 transcript 内翻页。

## 验证

- `build.ps1 -Dev -Fast`：0 warning / 0 error。
- 新增 `desktop/Coax.Desktop.Tests/WorkerTranscriptParityTests.cs`：10 条，覆盖 MCP / terminal 标题口径、
  回放期标题保护、Diff 段与共享正文一致、输出段绑定、read 行区间与基线、范围读取不算基线、
  多帧合并保留输入与结果、思考结束档、旁观合并帧解析。
- 相关既有用例：`Transcript*` 86 条、`RowRangeSemantics` / `RowsStreamingIncremental` / `RowModelStats` /
  `RowHeightCache` / `SessionStreamViewModelTests` 77 条、`SubagentTimeline` / `SubagentSpawnFrame` /
  `WorkerImagePayload` + 本轮 10 条共 30 条，全部通过。
- 未在真实宿主点开 worker 面板截图：本轮只做了编译、单测与共享投影的契约验证；
  面板侧的创建 / 停止 / 切换行为未改动。

## 后续（不在本轮）

1. worker 面板引入动词组 / 截断组头，与主面板同规则。
2. worker transcript 的行预算与 `TrimmedRows` 口径对齐（当前仅旁观的 400 条上限）。
3. worker 停止的文案与主会话 stop 统一评审（进程级 vs 回合级）。
