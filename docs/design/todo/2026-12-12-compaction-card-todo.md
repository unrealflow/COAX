# COAX 上下文压缩气泡（对齐 ChatACP）TODO（2026-12-12）

> 需求原话：「触发上下文压缩时同样需要有与 ChatACP 一致的气泡条目，该条目不进入折叠」。
> 现状：Grok 发来的压缩事件在 COAX 里被当成未知事件丢弃，会话流没有任何条目；
> ChatACP 有一张独立的橙色 compaction 卡片。本文件给出形态、数据来源、落点与折叠契约，不含代码改动。

## 0. 现状与证据

- COAX 的 `GrokUpdateKind` 只映射 `agent_message_chunk / agent_thought_chunk / user_message_chunk /
  tool_call / tool_call_update / plan / available_commands_update / usage_update /
  current_mode_update / config_option_update / session_info_update / interaction_resolved`
  （`desktop/Coax.Acp/GrokUpdate.cs:5-112`），没有压缩事件。
- 未识别的行在 `GrokTranscriptLog.ParseAt` 被过滤成 `null`
  （`desktop/Coax.Desktop/Services/GrokTranscriptLog.cs:126-137`），`MainWindowViewModel.ApplyCore`
  也没有对应 `case`（`ViewModels/MainWindowViewModel.Session.cs:192` 起）。所以 **live 与回放都丢**。
- 本机真实样本（本次会话所在工作区，`~/.grok/sessions/D%3A%5CSDK%5CCOAX/01a268bc-45e1-7bf2-99f8-9b5a54f681b7/updates.jsonl`）：

  ```json
  {"params":{"update":{"sessionUpdate":"compaction_checkpoint","checkpoint_id":"bfeb8776-20ec-4b08-9530-e4ce85746e7c",
    "prompt_index_at_compaction":3,"checkpoint_file":"compaction_checkpoints/bfeb8776-20ec-4b08-9530-e4ce85746e7c.json",
    "schema_version":1,"created_at":"2026-12-12T07:03:42.993393900+00:00"}}}
  {"params":{"update":{"sessionUpdate":"auto_compact_completed","tokens_before":234879,"tokens_after":27664,
    "elapsed_ms":41154,"summary_preview":null}}}
  ```

- 同一会话的 checkpoint JSON：顶层 `checkpoint_id / prompt_index_at_compaction / compacted_history /
  schema_version / created_at / original_user_info / reread_file_paths`；摘要条目位于 `compacted_history`，
  `synthetic_reason == "compaction_meta"`，正文以
  `This session is being continued from a previous conversation that ran out of context.`
  开头。本样本 6 条 `compacted_history`，摘要条目 17,391 字符。
- 注意：COAX 已有一个**同名易混**的顶部条 `compactionSummary`（`MainWindow.axaml:569`，
  来自 `SessionRuntime.CompactionSummary`，语义是「被行预算裁掉的历史摘要」，不是 Grok 的上下文压缩）。
  本次新增的条目要另起命名，并在文档/注释里区分。

## 1. ChatACP 的形态（权威依据）

实现：`D:\SDK\ChatACP_Git\src\acp-module\chat\compactionCard.ts`、
`webview-ui/src/chat/components/Transcript.tsx:534-592`、`webview-ui/src/next.css:1643-1724`。

| 元素 | 规格 |
|---|---|
| 行 | 独立 `row compaction-row`；橙色系 `--nx-compact`（`--vscode-charts-orange`），左侧 3px 强调边、圆角 6px、顶部橙色渐变 7% |
| 表头（按钮） | 13px `Layers` 图标 + 大写标题 `Context compacted`（10.5px / 700 / 字距 0.06em / 橙 78%）；meta 等宽字体 `234.9k → 27.7k tokens · 41.2s`；省略号截断 |
| 状态 | `pending` 时表头右侧 1.1s 旋转指示；读 checkpoint 期间已插入卡片（upsert 同 id，展开态保持） |
| 展开体 | 默认收起；`MarkdownHtml` 渲染摘要，`max-height: 320px; overflow: auto`；底部 `Memory: <code>路径</code>` |
| 空态 | pending：`Reading the compacted summary…`；无正文：`Summary unavailable for this compaction.` |
| 插入时机 | `auto_compact_completed` 到达即关闭当前输出段（`closeAgentTextSegment` + `streamSeg += 1`），卡片落地后模型继续输出会开一条**新气泡在卡片下方** |
| 去重 | 签名 `tokensBefore\|tokensAfter\|elapsedMs`，15 s 内重复不再插卡；卡片 id 单调 `…_compact_N` |
| 记忆日志 | 每次压缩追加到 `.vscode/.wci/memory/compactions.md`，按 checkpoint id 去重（卡片只显示相对路径） |

## 2. 数据来源与解析规则

1. 事件：`auto_compact_completed`（`tokens_before` / `tokens_after` / `elapsed_ms` / `summary_preview` 恒 null）。
   摘要不走 wire，必须读会话目录里的 checkpoint。
2. 定位 checkpoint：
   - 在 `updates.jsonl` 尾部窗口（1 MB）倒序找最后一条 `compaction_checkpoint`，取 `checkpoint_file` 与 `checkpoint_id`；
   - 标记尚未落盘时，取 `compaction_checkpoints/*.json` 里 mtime 最新的一份；
   - 读取重试 5 次、间隔 200ms×n（shell 的持久化通道可能晚几百毫秒）。
3. 摘取摘要：`compacted_history` 里 `synthetic_reason == "compaction_meta"` 的 `content.text`，
   优先以 lead 句子开头的那条，否则在排除 `<user_info>` 的候选里取最长；去掉 lead 句子后作为正文。
4. 历史回放：`updates.jsonl` 里有压缩事件时，同样按上述规则重建卡片；回放不做 15 s 去重（按行序各出一张）。

## 3. COAX 落点

| 层 | 文件 | 改动 |
|---|---|---|
| 协议 | `desktop/Coax.Acp/GrokProtocol.cs`、`GrokUpdate.cs` | 增加 `auto_compact_completed`（可含 `auto_compact_started` / `compaction_checkpoint` 供配对），字段 `TokensBefore/TokensAfter/ElapsedMs` |
| 解析 | `Services/GrokTranscriptLog.cs` | 不再把该 kind 过滤为 null；live 与回放同一路径 |
| 摘要 | 新增 `Services/CompactionCheckpoint.cs` | 按 §2 定位并解析 checkpoint，返回 `(summary, checkpointPath, checkpointId)`；异步、可取消 |
| 应用 | `ViewModels/MainWindowViewModel.Session.cs` | `case AutoCompactCompleted:` 先落一张 pending 卡（同一行），再后台回填摘要；后续 `agent_message_chunk` 另起新气泡 |
| 行模型 | `ViewModels/Rows.cs` | 新增 `CompactionRow : TranscriptRow`：`TokensBefore/TokensAfter/ElapsedMs/Pending/Summary/MemoryPath/IsOpen`；`Role => "compaction"` |
| 折叠 | `ViewModels/SessionStream/SessionStreamViewModel.cs` | 契约见 §4；`DisplayKindOf` 保持 `Break` |
| 视图 | `Views/MainWindow.axaml` + `Themes/CoaxControls.axaml` | 模板对齐 §1；颜色走 `CoaxPalette` 新增 `Compact` 橙，不写硬编码 |
| 记忆日志（可选） | 新增 `Services/CompactionMemoryLog.cs` | 追加 `.vscode/.wci/memory/compactions.md`，按 checkpoint id 去重；卡片显示相对路径 |

## 4. 折叠契约（需求的重点）

「该条目不进入折叠」落到可判定规则：

1. **不并入工具组 / 思考组**：`DisplayKindOf(CompactionRow) => Break`（默认分支已满足，需用测试钉住），
   相邻的 `ThoughtRow` 不会跨过它合并（`MergeAdjacentThoughts` 只合并相邻两条）。
2. **不进截断组**：`TruncationSlot(CompactionRow)` 返回非成员，`N more` 组不得包含它；
   连续可折叠行 ≥ 11 条的收组在卡片处断开。
3. **不受全局折叠影响**：`SetAllFolds` / `Shift+E` 只动 `ThoughtRow` / `ToolRow` / `UserRow`；
   卡片展开态只由自身 `IsOpen` 控制，默认收起。
4. **它是输出段边界**：卡片落地后，后续流式正文开一条新气泡；卡片之前的正文气泡不得被续写。
5. 卡片永远在会话流里可见（不因「显示更早」、折叠预算或行预算被吞掉；被行预算裁掉时随行一起进档案，
   翻回时原位复活，与其它行一致）。

## 5. 验收

- 探针场景（新增 `compaction`）：注入 §0 的两条真实事件 + 指向真实 checkpoint 的合成会话目录，断言：
  - `DisplayRows` 里恰有一张 `CompactionRow`，`Pending` 在摘要回填后为 false；
  - 表头 meta 文本为 `234.9k → 27.7k tokens · 41.2s`（格式化函数与 ChatACP `formatTokens` 同规则）；
  - 默认 `IsOpen=false`，点击后正文可见且高度上限 320；
  - 前后各有一行 `ToolRow` / `ThoughtRow` 时，三者仍在 `DisplayRows` 各自独立，`N more` 组不包含卡片；
  - 压缩后的 `agent_message_chunk` 落成新行（行 id 与卡片前正文不同），顺序为「正文 → 卡片 → 正文」。
- 回放：载入本机 `01a268bc-45e1-7bf2-99f8-9b5a54f681b7`，卡片出现在与原回合一致的位置，摘要非空。
- 视觉：真实宿主截图对照 ChatACP 同位置卡片（橙色强调边、标题、meta、展开体）。

## 6. 未验证 / 风险

- 本机样本只覆盖 1 条压缩、6 条 `compacted_history`；`original_user_info` / `reread_file_paths`
  暂不展示，是否需要另开卡片待确认。
- `auto_compact_started` 的负载字段未核对；默认不落行（对齐 ChatACP），只保留「completed + 读 checkpoint」。
- checkpoint 可能被 Grok 清理（标记缺失且目录为空）时的降级：只显示表头，正文空态「Summary unavailable…」。
- `.vscode/.wci/memory/compactions.md` 的记忆日志属于可选内存侧写；若不做，卡片底部不显示 Memory 路径。
- 工作区当前有并行改动，落地前先与 `Services/Ui/*`、`MemoryGuard` 等改动对账；本文件不含代码。
