# Worker 面板折叠未与主 Chat 同步 + 输出 JSON 未走 YAML 卡（2026-12-12）与 TODO

> 状态：已实现（2026-12-12）。折叠同步、worker 批量键、截断 JSON 复位、助手正文 JSON 卡与表格铺满均已在真实宿主取证；
> 取证命令与断言见 §6。
> 需求原话：「再来一个TODO文档：1. Worker面板中的消息气泡折叠规则为什么没有和主Chat进行同步 2. 输出内容中的json内容没有像ChatACP那样使用yaml样式显示」
> 本轮只读代码与截图，未编译、未运行、未改代码。

## 0. 现状与证据

### 0.1 两个界面共用同一套行模板与行类型

| 落点 | 事实 |
|---|---|
| `ViewModels/MainWindowViewModel.Overlays.cs:781` | `WorkerTranscript` 是一个独立的 `ObservableCollection<TranscriptRow>` |
| `MainWindowViewModel.Overlays.cs:866-869` | `ToTranscriptRow`：`message` → `UserRow` / `AssistantRow`，`thought` → `ThoughtRow`，`tool` → `ToolRow`，`plan` / `error` / 其他 → 各自行 |
| `MainWindow.axaml:2705-2730` | `ItemsControl ItemsSource="{Binding WorkerTranscript}"`，行模板取自 `App.axaml` 的 `Application.DataTemplates` |
| `MainWindow.axaml:2716-2718` | 与主会话同一套 `TranscriptVirtualizingPanel CacheLength="1"` |

结论：模板、控件、行类型都不是分叉点。差异全在折叠状态的驱动逻辑上。

### 0.2 折叠状态机只在主会话上跑

1. 批量折叠命令只遍历主会话行。
   - `Views/MainWindow.LayoutPersistence.cs:594-607` `ToggleAllFolds()` 用 `vm.Rows` 判断可折叠项；`MainWindowViewModel.cs:691` `Rows => _activeSession?.Rows ?? EmptyRows`。
   - `SessionStream/SessionStreamViewModel.cs:1055-1069` `SetAllFolds` 只对 `runtime.Rows` 里的 `ThoughtRow` / `ToolRow` / 可折叠 `UserRow` 设档。
   - `SessionStreamViewModel.cs:1026-1052` `ToggleAllThinking` 同样只遍历 `runtime.Rows`，并把结果写进 `runtime.ThinkingFoldMode`。
   - `WorkerTranscript` 不出现在以上任何路径里，所以 E / Shift+E / Ctrl+E 对右栏没有作用。
2. 思考的结束态没有回写。
   - 主会话路径：`MainWindowViewModel.Session.cs:585` `thought.MarkDone(runtime.ThinkingFoldMode)`；`Rows.cs:789-797` `MarkDone` 置 `IsRunning=false`，再按 `FoldContract.AfterThoughtDone(FoldMode, sticky)` 落结束档。
   - worker 路径：`MainWindowViewModel.Overlays.cs:871-876` `WorkerThought` 只在建行时给一次 `FoldContract.ThoughtInitial(running)`；`Overlays.cs:933-954` `UpdateWorkerRow` 对 `ThoughtRow` 只赋 `Text`，不改 `IsRunning`、不调 `MarkDone`。
   - 后果：记录 `Status` 已结束的回放行仍停在运行态，表头按 `Rows.cs:841-846` 的 `HeadText` 恒为「思考中」，结束档（默认收起、Ctrl+E 后展开）永不生效。附图中成排的「思考中」行与该路径一致。
3. 主会话有显示归一，worker 没有。
   - 主会话绑定的是 `DisplayRows`，`NormalizeDisplayRuns` / `CollapseTruncation` 把已结束思考与工具并成组头和截断组（`SessionStreamViewModel.cs:1055` 之后的同一段逻辑）。
   - worker 直接绑定 `WorkerTranscript` 原始集合（`MainWindow.axaml:2714`），没有组归一、没有截断组，逐行独立折叠。
4. 折叠阈值是固定列预算，两栏共用一套数值。
   - `desktop/Coax.Acp/FoldPreviewContract.cs:31` `PreviewColumns = 48`、`:37` `PromptColumns = 48`；注释写明按 520px 气泡 / 900px 窗口折算。
   - `MainWindow.axaml:2637-2638` 注释给出 worker 栏固定 555px。
   - 同一段提示文字在两栏按同一列预算算折叠，视觉上的「几行」并不对应各自实际宽度，这也是「看着不同步」的来源之一。

### 0.3 输出里的 JSON 为什么不是 YAML 形状

仓库里已经有 YAML 形状的渲染器：

| 落点 | 事实 |
|---|---|
| `Controls/JsonTree.cs:16-19` | `MaxLines = 4000`、`MaxChars = 256 * 1024` |
| `JsonTree.cs:47` | 类名 `mono jsonTree`，文件头注释说明与 ChatACP `.json-card` 同职责 |
| `JsonTree.cs` `EmitObject` / `EmitPair` / `EmitArray` | 输出 `key:` / `- key:` 缩进树，键、字符串、数字、标点各走 token 色 |
| `App.axaml:437-438`、`:570-571` | 工具详情段模板：`JsonTree IsVisible="{Binding IsJson}"`，`CodeText IsVisible="{Binding ShowRawBody}"` |
| `ViewModels/Rows.cs:926` | `ShowRawBody => HasBody && !IsJson` |

进入 `JsonTree` 的前提很窄，三个环节会把它挡回扁平文本：

1. 整段必须是一份完整文档。`Rows.cs:1021-1034` `LooksLikeJson` 先看 `TrimStart` 首字符是 `{` / `[`，再 `JsonDocument.Parse(body)` 整段解析；夹带说明文字、多份 JSON 拼接都判 false。
2. 大正文直接放弃。`Rows.cs:1026` 超过 256K 不解析；`Rows.cs:934-949` 退出 JSON 时对 >64K 正文只做尾字符检查。
3. 主会话工具输出先截断再加尾注。`MainWindowViewModel.Session.cs:1015-1018` `CapToolBody` 超过 `SessionMemoryBudget.ToolBodyChars`（`desktop/Coax.Acp/SessionMemoryBudget.cs:27`，64 000）时截到 64 000 字符并追加「…（内联仅显示前 64000 字符…）」。截断后的正文不可能通过整段解析，`IsJson` 落 false，界面走 `CodeText` 原样铺大括号。

助手正文里的 JSON 完全不经过 `JsonTree`：

- `App.axaml:299-304` 助手已封口块由 `MarkdownBlock` 渲染。
- `MarkdownBlock.cs:531-536` 围栏分发：`mermaid`、`math/latex/tex` 之外的围栏交给 `BuildCode`；`:574-616` 代码围栏是「头部条（语言 + 复制）+ 横向滚动 mono 正文」，`json` 围栏只做着色。
- 裸 JSON 段落按普通段落排版。`MarkdownBlock` 里没有 ChatACP 的 JSON 段切分。

Worker 工具段还有一层：`Overlays.cs:899-918` `SyncToolSections` 把服务端 `WorkerMessageDetailSection.Body` 原样塞进 `ToolSection`，能否进 `JsonTree` 取决于服务端 `FormatNested(...)` 之后的文本形状（`server/ChatACP.WorkerServer.Core/Workers/ToolDetailSections.cs:304`），本轮未逐条取证。

ChatACP 的对照实现（`D:\SDK\ChatACP_Git\webview-ui`）：

- `src/chat/jsonCard.ts:176` `splitJsonCardSegments`：围栏 JSON 段 + 独立 `{…}` / `[…]` 裸段，带 protected ranges 避免误切。
- `jsonCard.ts:359` `renderJsonCardHtml`：`.json-card` 卡头（标题 `JSON`、`describeValue` 元信息、复制按钮）+ YAML 形状正文 + 超预算尾部提示。
- `jsonCard.ts:377-386` `renderAssistantMarkdown`：按段替换，非 JSON 段仍走 markdown。
- `src/next.css:1123-1215`：`.json-card` 边框、卡头底色、`.json-card-body { max-height: 340px; overflow: auto; }`、token 色。
- 只有空闲会话的最后一条助手行拿 `jsonCardId`（其测试「renders the card only for the last assistant row passed as jsonCardId」）。

COAX 与它差三层：触发面（助手正文与大输出进不来）、卡面（`JsonTree` 没有标题 / 元信息 / 复制 / 尾部提示）、归属（不区分是否最后一条助手行）。

## 1. 目标 / 非目标

目标：

1. Worker 面板与主 Chat 用同一套折叠决定：思考结束后回写 `IsRunning` 和结束档，批量键能作用到当前焦点栏，已结束的思考不再显示「思考中」。
2. 输出中的完整 JSON 走 YAML 形状渲染；助手正文里的 JSON 段同样进入卡面；被内联截断的大输出仍能按 YAML 展示预算内的行，并保留复制原始 JSON 的入口。

非目标：重写 `JsonTree` 的排版算法；引入 YAML 序列化；照搬 ChatACP 的 HTML/CSS 实现；本轮不改服务端 `ToolDetailSections` 的正文格式。

## 2. 验收

1. 数据层：worker 思考记录 `Status` 变为结束态后，`HeadText` 变为「思考 n s」，`FoldMode` 跟随会话的思考粘性档；探针读取属性并落盘。
2. 按键：焦点在 worker 面板时 E / Shift+E / Ctrl+E 改变 worker 行的折叠态；前后各取一次属性快照对照。
3. JSON 卡：同一段 >64K 的工具输出，详情显示 `JsonTree`（`ShowRawBody=false` 或退化为预算内 YAML 预览），截图 + 样式转储佐证。
4. 助手正文：含裸 JSON 的回复出现卡形容器（标题 / 键值缩进 / 复制取到原文）；非 JSON 段落排版不变。
5. 回归：`pwsh -File scripts/agent/probe.ps1 shot fold` 全绿；收尾跑一次 `-Full` 取证。

## 3. 改法候选（待确认后执行）

方案 A：折叠同步（最小闭环）

1. `UpdateWorkerRow` 里对 `ThoughtRow`：记录结束态时调 `MarkDone(sticky)`，重新打开时调 `Resume()`；`sticky` 取当前焦点会话的 `ThinkingFoldMode` 或为 worker 维护同义字段。
2. `ToggleAllFolds` / `ToggleAllThinking` 增加 worker 分支：焦点在 worker 面板时遍历 `WorkerTranscript`，焦点在主 Chat 时走现状。
3. 视觉一致再进一步：给 `WorkerTranscript` 复用 `DisplayRows` 的组归一（改动面大，可拆第二批）。

方案 B：JSON 渲染

1. `ToolSection` 判定放宽：解析失败时剥离已知截断尾注，或在截断点前找最近闭合符后尝试解析；成功则保留 `IsJson=true` 并记忆「已截断」。
2. `JsonTree` 补卡面：`JSON` 标题、`object · N keys` 元信息、复制原始 JSON、超预算尾部提示行（预算沿用 `MaxLines` / `MaxChars`）。
3. 助手正文：`MarkdownBlock` 前加 JSON 段切分（围栏 + 裸段），命中且整段解析成功才替换为 `JsonTree`，失败保持现有 markdown。
4. 切分只对最后一条助手行生效，避免回放全量解析开销。

风险：

- 助手正文全量扫描增加预览成本，需保留 protected ranges 或只在尾部增量检测。
- `JsonTree` 无虚拟化，4000 行上限内一次性建控件。
- worker 组归一牵扯虚拟化与钉底滚动，需要单独一轮取证。

## 4. 未验证

- 本轮未编译、未跑探针、未做 worker / 主 Chat 同段文字的像素对照；结论来自代码路径。
- 截图 2 的 JSON 来源（助手正文 vs 工具输出段）按文本位置推断在「结论：FAIL」段落之后，未取 trace 佐证。
- `ShowsChevron` / `IsFoldable` 在后续 `SyncToolSections` 追加段后是否刷新：`Rows.cs:1052-1056` 的 `Sections.CollectionChanged` 只补缩略图，状态变更时会连带通知，时序未实测。
- worker 思考记录的真实 `Status` 流转（`in_progress` → `completed`）未查运行时记录。

## 5. 待确认（本轮已按推荐项执行）

1. 是否自动执行编译检查（`build.ps1 -Dev -Fast`）？——是。
2. 是否自动运行测试（`build.ps1 -Tests`）？——是。
3. 是否允许新增 / 修改测试代码？——是。
4. 折叠同步范围：worker 面板获得焦点时批量键只作用 worker（推荐）。——按推荐落地，见 `MainWindow.LayoutPersistence.cs:594-657`。
5. 助手正文裸 JSON 是否纳入本轮（推荐纳入）。——纳入，`MarkdownBlock.cs:305` 与 `:547` 两处入口。

## 6. 落地与取证（2026-12-12）

探针入口：`Views/MainWindow.UiCardsProbe.cs`（`COAX_PROBE_MD_CARDS=1`，场景 `md-cards`），
复跑命令 `pwsh -File scripts/agent/probe.ps1 shot md-cards -Full`，产物 `%TEMP%\coax-r3-md4`，
`PROBE md-cards total=5 pass=5 fail=0`。

- 折叠同步（数据层）：
  `[MD] worker-fold rows=2 runningHead='思考中' runningFold=Preview doneRunning=False doneHead='思考 0s' doneFold=Collapsed stickyDoneFold=Expanded ok=True`
  —— 记录结束态后 `IsRunning=false`、表头由「思考中」变「思考 0s」，粘性档为 `Expanded` 时结束行落在 `Expanded`。
  落点 `ViewModels/MainWindowViewModel.Overlays.cs:939-951`（`UpdateWorkerRow` 内 `Resume()` / `MarkDone(WorkerThinkingFoldMode)`）、`:787`（`WorkerThinkingFoldMode`）。
- 首条即 completed：`WorkerThought` 改为实例方法，已结束记录按 `FoldContract.AfterThoughtDone(FoldContract.ThoughtInitial(false), WorkerThinkingFoldMode)` 落档。落点 `ViewModels/MainWindowViewModel.Overlays.cs:886`、断言 `MainWindowViewModel.CardProbes.cs`（`firstDoneRunning=False firstDoneFold=Expanded`）。
- 批量键：焦点在 `WorkerView` 时，`[MD] worker-keys view=True focus=True panel=True before=[Collapsed,Expanded] expand=[Expanded,Expanded] collapse=[Collapsed,Collapsed] ok=True`
  —— E / Ctrl+E 两轮覆盖到 worker 行。落点 `MainWindow.LayoutPersistence.cs:594-657`。
- 截断大输出仍进 JSON 面：
  `[MD] seed transcript=rows=10 chars=241;tool=bodyLen=87781 cappedLen=64033 sectionJson=True showRaw=False ok=True`
  —— 原始 87 781 字符被 `CapToolBody` 截到 64 033 字符，`JsonText` 的截断修复路径仍解析出文档，
  `ToolSection.IsJson=true`、`ShowRawBody=false`。落点 `Controls/JsonText.cs`（`RepairCandidates`）与 `Rows.cs:1022-1025`。
- 助手正文 JSON 卡与表格：`[MD] chat blocks=2 cards=2 trees=[1,1] tables=1 filled=1 [host=366/table=366] ok=True`
  —— 围栏 JSON 与裸 JSON 段落各渲染 1 个 `JsonCard`，每个卡内 1 棵 `JsonTree`；同一气泡内两列表格铺满正文列。
- 截图 / 布局树 / 样式：`%TEMP%\coax-r3-md4\60-md-cards*.png|.tree.txt|.style.txt`、`61-md-viewer*`。

未验证：滚动回放整段会话时助手正文 JSON 切分的增量开销（本轮只测单条尾部消息）；worker 组归一（`DisplayRows` 同款折叠组）
按 §3 风险保留为第二批；服务端 `ToolDetailSections` 的正文形状未逐条取证。

## 7. 2026-12-12 复核整改

- 改动：`WorkerThought` 改为实例方法，首条记录即 `completed` 时按
  `FoldContract.AfterThoughtDone(FoldContract.ThoughtInitial(false), WorkerThinkingFoldMode)` 落档；`CardProbes`
  新增 `firstDoneRunning=False firstDoneFold=Expanded` 断言。`md-cards` 的 chat / viewer 改为结构化计数断言：
  `cardsOk = cards==2 && 每卡 JsonTree>=1`、`tablesOk = tables>=1 && filled==tables`。
- 取证：`pwsh -File scripts/agent/probe.ps1 shot md-cards -Full` → 5/5（产物 `artifacts\probe\md-cards`）：
  `worker-fold ... firstDoneRunning=False firstDoneFold=Expanded ok=True`；
  `chat blocks=2 cards=2 trees=[1,1] tables=1 filled=1 cardsOk=True tablesOk=True`；
  `viewer tables=2 filled=2 tablesOk=True`。
- 未验证：真实 worker 记录的 `in_progress → completed` 流转（仍用探针构造）；滚动回放时的 JSON 切分开销。
