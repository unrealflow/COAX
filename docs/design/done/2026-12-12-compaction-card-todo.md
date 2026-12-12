# COAX 上下文压缩气泡（对齐 ChatACP）TODO（2026-12-12）

> 状态：**已完成（2026-12-12）**。落地文件见 §5.1，实测读数与产物路径见 §5.2，未验证项单列在 §6。
> 2026-12-12 复审整改（r3）：压缩去重与标记配对收进 `CompactionPairing.Complete`（按会话隔离；
> 命中 15 s 去重的重复完成事件清掉重试标记）；外壳圆角改用 `CoaxRadiusCompact`（6，展开体仍 8）；
> §5.2 的几何 / 字号 / 圆角读数已按本轮 1440×900 全量产物重取。
>
> 需求原话：「触发上下文压缩时同样需要有与 ChatACP 一致的气泡条目，该条目不进入折叠」。
> 背景（落地前）：Grok 发来的压缩事件在 COAX 里被当成未知事件丢弃，会话流没有任何条目；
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
| 行 | 独立 `row compaction-row`；橙色系 `--nx-compact`（`--vscode-charts-orange`），左侧 3px 强调边、外壳圆角 6px（展开体 8px）、顶部橙色渐变 7% |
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
   - `compaction_checkpoint` 到达即按会话入队（记录 `checkpoint_file` / `checkpoint_id`），完成事件消费最近一条未消费标记；
   - 按该标记读它自己的 checkpoint：同一会话多次压缩时，旧卡读旧文件，不会落到最后一次；
   - 标记尚未落盘时，先按 id 在同目录找同名文件，仍没有才取 `compaction_checkpoints/*.json` 里 mtime 最新的一份；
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
| 记忆日志（可选） | 新增 `Services/CompactionMemoryLog.cs` | **已实现**：追加 `.vscode/.wci/memory/compactions.md`，按 checkpoint id 去重（复用 ChatACP 的 `<!-- chatacp-compaction: … -->` 标记），卡片显示相对路径 |

### 3.1 命名区分（避免与顶部条混淆）

- 新卡片：`CompactionRow` / `GrokUpdateKind.AutoCompactCompleted` / `CompactionCheckpoint`。语义是 **Grok agent 的上下文窗口被压缩**，摘要来自会话目录 checkpoint。
- 旧顶部条：`SessionRuntime.CompactionSummary` / `HasCompactionSummary` / `TextBlock.compactionSummary`。语义是 **本地行预算裁掉的历史**，展开走「显示更早」。
- 两处代码注释（`Rows.cs` 的 `CompactionRow`、`MainWindow.axaml` 的 `compactionSummary`）都写明这一点。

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

### 5.1 落地文件（2026-12-12）

| 层 | 文件 | 改动 |
|---|---|---|
| 协议 | `desktop/Coax.Acp/GrokProtocol.cs`、`GrokUpdate.cs`、`GrokSession.cs` | 新增 `XaiSessionUpdate="_x.ai/session/update"` 通知路由（压缩事件实测方法名），`UpdateKind.AutoCompactCompleted` / `CompactionCheckpoint`，`GrokCompaction` record（`TokensBefore/TokensAfter/ElapsedMs/Payload` + checkpoint 配对字段） |
| 解析 | `desktop/Coax.Desktop/Services/GrokTranscriptLog.cs` | `TranscriptSlice.ParseAt` 接受 `*session/update` 两种方法名；kind 仍由 `GrokUpdate.Parse` 归一，Unknown / UsageUpdate 过滤不变 |
| 摘要 | `desktop/Coax.Desktop/Services/CompactionCheckpoint.cs` | 每会话按到达顺序排队 `CompactionMarker`（`CompactionPairing`）：完成事件与最近的前置标记配对，按标记的 `CheckpointFile/CheckpointId` 读自己的 checkpoint；同签名 15 s 重复的完成事件不插卡并清掉重试带来的标记；文件名缺失时先按 id 找同名文件，仍没有才取 mtime 最新；重试 5 次 × 200ms×n；`compacted_history` 的 `compaction_meta` 条目优先 lead 句、否则排除 `<user_info>` 取最长，去 lead；返回 `CompactionCheckpointInfo(CheckpointId, CheckpointFile, Summary, CreatedAt)` |
| 记忆日志 | `desktop/Coax.Desktop/Services/CompactionMemoryLog.cs` | 追加 `.vscode/.wci/memory/compactions.md`；1 MB 尾部按 checkpoint 标记去重；仅 live 回合写（回放不重复追加） |
| 应用 | `ViewModels/MainWindowViewModel.Session.cs`、`MainWindowViewModel.cs` | `case AutoCompactCompleted` 先 `FinalizeAssistantTail` + `CloseThought` 再落 pending 卡；后台 `FillCompactionSummaryAsync` 回填；`CompactionPairing.Complete` 内做按会话隔离的 15 s 同签名去重（重复事件顺手清标记） |
| 行模型 | `ViewModels/Rows.cs`、`ViewModels/RowSnapshot.cs` | `CompactionRow : TranscriptRow`（`Pending/Summary/MemoryPath/IsOpen`，`Role="compaction"`）；snapshot 往返；派生属性变更通知（`HasSummary/HasMemoryPath/EmptyText`） |
| 折叠 | `ViewModels/SessionStream/SessionStreamViewModel.cs` | `DisplayKindOf => Break`；`TruncationSlot => Break`；`SetAllFolds` 只动 Thought/Tool，不动卡片 |
| 视图 | `App.axaml`、`App.axaml.cs`、`Themes/CoaxControls.axaml`、`Services/CoaxPalette.cs` | DataTemplate + `OnCompactionHeaderClick`；3px 橙色左轨、外壳圆角 6（`CoaxRadiusCompact`）/ 展开体 8（`CoaxRadiusSm`）、10.5px 大写标题 / 等宽 meta、pending spinner、展开体 Markdown `MaxHeight=320`、底部 Memory；摘要正文与列表符号走 `ScrollViewer.compactionScroll` 作用域 11.5px / 行高 17.3；颜色全走 `CoaxCompact*` 资源（`Compact = #d18616`，ChatACP `--nx-compact`） |
| 探针 | `scripts/agent/probe.ps1`、`Views/MainWindow.Evidence.cs`、`Views/MainWindow.CompactionProbe.cs` | 新场景 `compaction`；默认创建临时 `-GrokHome`，把真实样本复制进隔离目录（绝不写 `~/.grok`）；副本尾部补造回放夹具（第二条压缩 + 两次压缩后正文）；样式转储覆盖 `compactionRow/Head/Title/Meta/Body/Scroll/Memory` 与卡片内 `mdText/mdBullet/mdTask` 字号 |
| 单测 | `desktop/Coax.Desktop.Tests/CompactionCardTests.cs` | `formatTokens`、meta 文案、checkpoint 定位 / 摘要摘取 / mtime 回退、两次压缩的标记配对（各读自己的文件）、重试重复标记被清 / 下一张卡读下一份检查点、会话间去重与标记隔离、标记缺失回退、`_x.ai` 方法名解析、折叠分组断行、snapshot 往返、记忆日志去重（24 例全绿） |

### 5.2 实测读数（2026-12-12）

**全量探针** `pwsh -File scripts/agent/probe.ps1 shot compaction -Full -Dir artifacts/evidence/2026-12-12-compaction-full`：

```
PROBE compaction total=7 pass=7 fail=0 elapsedMs=41377 exit=0
compact.assert.fixture pass ok dest=%TEMP%\coax-probe-grok-<id>\.grok\sessions\D%3A%5CSDK%5CCOAX\<sample> ok second=probe-second-checkpoint bodyAt=270
compact.assert.inject pass rows=5 marker=CompactionCheckpoint completed=AutoCompactCompleted tokens=234879->27664
compact.assert.card-shape pass rows=5 cards=1 displayCards=1 pending=False meta='234.9k → 27.7k tokens · 41.2s'
    summaryLen=17238 open=False cardAt=2 beforeAt=0 afterAt=4 assistantBefore=True assistantAfter=True
    distinct=True oldExtended=False afterExtended=False afterBody=True orderOk=True
    order=agent>thought>compaction>tool>agent thoughtAt=1 toolAt=3
    grouped=False truncatedInto=False thoughtStandalone=True toolStandalone=True
compact.assert.expand pass clicked=raised open=True scroll=True h=320 block=True blockH=3099
compact.assert.on-screen pass visible=True y=76 h=403
compact.assert.truncation pass groups=1 inside=False topLevel=True participants=[12]
compact.assert.replay pass applied=303 session=01a1mock-… cards=2 pending=False firstAt=126 lastAt=141/143
    afterAt=127 distinct=True postBody=True oldIntact=True orderOk=True ownSummaries=True
    firstLen=17238 secondLen=15 secondMeta='15k → 900 tokens · 1.0s' toolAfter=True display=True
```

- 表头摘要长度 17,238 字符（去掉 lead 句后）；展开体 `ScrollViewer.compactionScroll` 高度恰为 320，内部 Markdown 高度 3,099（11.5px 档，滚动可见）。
- 输出段边界由对象引用判定：压缩前正文（`beforeAt=0`）与压缩后正文（`afterAt=4`）是两条不同的 `AssistantRow`，旧气泡不含新文本（`oldExtended=False`），新气泡含新文本（`afterBody=True`）；相对顺序 `beforeAt < thoughtAt(1) < cardAt(2) < toolAt(3) < afterAt`。
- 回放走产品路径 `SessionController.ReplayTranscriptAsync`（`updates.jsonl` → `ParseAt` → `ApplyUpdate`），应用 303 条（307 行 − 4 条 Unknown）。回放夹具在隔离副本尾部补了第二条压缩（`probe-second-checkpoint`）与两条压缩后正文：两张卡位于第 126 / 141 行（共 143 行），各自读到自己的摘要（17,238 与 15 字符，互不相同）；压缩后正文落在第 127 行，旧气泡未续写。
- 真实样本 303 行里压缩事件的方法名是 `_x.ai/session/update`（第 268/269 行），原先 `method == "session/update"` 的精确过滤会同时丢掉 live 与回放；已在 `ParseAt` 与 `GrokSession.OnNotification` 双向放行并加单测钉住。
- 卡片内字号：`62-compaction.style.txt` 里 `compactionRow` 子树下 `mdText/mdBullet/mdTask` 共 130 处全部 11.5px（与 ChatACP `.compaction-body` 一致），卡片外壳的聊天气泡仍为 16.2px。

**产物路径**（`artifacts/evidence/2026-12-12-compaction-full/`，窗口 1440×900、会话列 1116 宽）：

| 文件 | 作用 |
|---|---|
| `62-compaction.png` | 展开态整窗截图：橙色卡片、标题 `CONTEXT COMPACTED`、meta、滚动摘要、底部 Memory |
| `62-compaction.tree.txt` | 卡片几何：`Border.compactionRow` 1116×403、`Border.compactionRail` 3×401、`ScrollViewer.compactionScroll` 1069×320、`Border.compactionMemoryBox` 1069×20（可见） |
| `62-compaction.style.txt` | 样式旁证：`compactionRow` 渐变底 / `#4CD18616` 边 / 外壳圆角 6（`r=6,6,6,6`，资源 `CoaxRadiusCompact`）、展开体 `compactionBody` 圆角 8（`r=8,8,8,8`，`CoaxRadiusSm`）；`compactionTitle` 10.5 Bold `#FFD0953E`；`compactionMeta` 10.5 mono；`compactionBody` 底 `#0ACCCCCC`、边 `#38D18616`；`compactionScroll` 1069×320；`compactionMemory` 10.5 mono `#FFCFA25F`；卡片内 `mdText/mdBullet/mdTask` 全部 11.5px |
| `probe.json` | 7 条断言的结构化结果 |

**记忆日志**：首轮 live 注入把样本压缩追加到 `.vscode/.wci/memory/compactions.md`（`<!-- chatacp-compaction: bfeb8776-… -->`，行 1735）；重复探针因同标记跳过（`CompactionCardTests.MemoryLog_AppendsOncePerCheckpoint` 同时钉住单进程去重）。

### 5.3 回归与自测

| 项 | 命令 | 结果 |
|---|---|---|
| 编译 | `pwsh -File build.ps1 -Dev -Fast -NoKill -OutDir artifacts/preflight/bin` | `0 Warning(s) / 0 Error(s)` |
| 全量单测 | `dotnet test desktop/Coax.Desktop.Tests/Coax.Desktop.Tests.csproj --nologo` | `Failed: 0, Passed: 234, Total: 234` |
| 折叠回归 | `probe.ps1 shot fold`（快档） | `total=35 pass=35 fail=0` |
| Markdown 卡回归 | `probe.ps1 shot md-cards`（快档） | `total=5 pass=5 fail=0` |

## 6. 未验证项（单列）

1. **真实 live agent 的压缩事件端到端**：探针注入的是 §0 的两条真实 wire 原文（`Parse` → `ApplyUpdate`），`_x.ai/session/update` 的传输路由由单测覆盖；本会话未触发一次真实 agent 的自动压缩来复跑 live 链路。
2. **pending spinner 的动画帧**：回填通常在数百毫秒内完成，只确认了回填后 `compactionSpinner` 隐藏与 `Pending=false`；未截到旋转中的帧。
3. **真实 live 的第二次压缩**：本机样本只有 1 次压缩；标记配对与「旧卡读旧文件」由单测（两次压缩各读自己的 checkpoint）和回放夹具（隔离副本追加第二条压缩）覆盖，没有真实 live agent 连续两次压缩的端到端样本。
4. **ChatACP 像素级对照**：形态（橙轨 / 标题 / meta / 320 上限 / Memory）经截图与布局树核对，未做同位置像素采样差值。
5. **`original_user_info` / `reread_file_paths` 展示**：本轮不展示，保持原判断（是否需要另开卡片待产品确认）。
6. **checkpoint 被清理后的降级**：代码路径返回 `null` → 表头 + 空态文案，但只有在临时目录构造过，未在真实磁盘清理场景复现。

**落地摘要（2026-12-12）**：`CompactionRow`（`desktop/Coax.Desktop/ViewModels/Rows.cs`）、`CompactionCheckpoint` / `CompactionPairing`（`desktop/Coax.Desktop/Services/CompactionCheckpoint.cs`）、`CompactionMemoryLog`（`desktop/Coax.Desktop/Services/CompactionMemoryLog.cs`）已落地；探针 `shot compaction -Full` 7/7、`md-cards` 5/5、`fold` 35/35；`dotnet test` 全量通过；Reviewer PASS。
