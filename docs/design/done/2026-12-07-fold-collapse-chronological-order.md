# 2026-12-07 折叠态会话流时序（思考随工具组折叠，展开恢复有序）

> 状态：已完成（2026-12-07 `fold-thought-group-loop` 终审 `VERDICT:PASS`）。
> 终审读数：折叠样本 `sample=[]`（只剩组头）；单组展开与全展开的数据层和实际视觉树均为
> `Tool73 → Think74 → Tool75 → Think76 → Tool77`，`ascending=True`；OCR 读回 `T1 → 思考 → T2 → 思考 → T3`。
> Fold 单测 136/136、全量 570/570；最终 Shot exit=0、23 张 PNG、`err.txt` 为空。
> 遗留 P2：探针报告只在末尾落盘（失败时丢现场）；剪贴板两项因 `CLIPBRD_E_CANT_OPEN` 未确认。
> 本文只记录问题、目标规则与落点，不改代码。
> 用户原话（2026-12-07）：折叠时，仍需要按照旧规则按时序 工具调用->思考->工具调用 的有序显示。
> 用户补充（2026-12-07）：思考内容需要与工具条目一起折叠，点击展开后恢复到有序；两条工具调用之间最多一条思考，不得连续出现 Think1 → Think2。
> 范围：`desktop/Coax.Desktop` 会话流渲染窗口（`DisplayRows`）、`ToolBatchRow` 折叠体与归一逻辑；不含工具输出正文折叠、历史窗口裁剪与滚动策略。

## 0. 结论摘要

| 需求 | 现状 | 目标 |
|---|---|---|
| 折叠形态 | 思考行与工具行各自有行；部分折叠思考被吞并后高度归零，但仍留在 `DisplayRows` 里，折叠态会出现游离的思考块 | 同族工具 run 与其间思考作为一个折叠单位；组收起时只显示组头，思考不单独露出 |
| 展开恢复 | 组展开只渲染 `ToolBatchRow.Items`（纯工具），被吞并思考在 `DisplayRows` 原位单独出现，通常落到工具块之后 | 组展开按到达序号输出「工具 → 思考 → 工具」，恢复原始交错顺序 |
| 组头位置 | `PromoteLeadingThoughts` 把组头搬到前置思考的位置 | 组头固定在该组最早成员（含前置思考）的位置 |
| 连续思考 | `AppendThought` 在上一段思考已结束时新建 `ThoughtRow`，可能出现 `Think1 → Think2` | 两条工具调用之间最多一条思考；相邻思考合并为一条 |
| 验收 | 只有可见性 / 折叠态断言，没有组内交错顺序断言 | 构造 T1 / Think1 / T2 / Think2 / T3，折叠只看组头，展开后行序与 `Seq` 完全一致 |

## 1. 现状取证

### 1.1 用户可见现象

用户提供的 2026-12-07 截图（折叠态会话流）里，工具行集中显示在上方，多条「思考 Ns」行成块排在下方；展开后也没有恢复「工具 → 思考 → 工具」的到达顺序。折叠单位应当是整段工具 run 连同其间思考，展开后按原时序回读。

### 1.2 代码路径（基线提交 `37b2e49`）

入口：`AppendDisplayRow` → `NormalizeDisplayRuns`（`desktop/Coax.Desktop/ViewModels/MainWindowViewModel.cs:4289`）。当前实现把折叠态思考和工具成员分开处理，导致组内无法按序输出：

| 步骤 | 位置 | 行为 | 对时序的影响 |
|---|---|---|---|
| `PromoteLeadingThoughts` | `MainWindowViewModel.cs:4192` | 连续收起态思考后面紧跟组成员时，把组头移到思考位置，并把这些思考 `Absorb` 进组 | 折叠态组头覆盖了思考位置，方向正确；但组与思考仍是两套集合 |
| `ExtractExpandedMembers` | `MainWindowViewModel.cs:4227` | 把展开态成员从批行里提出来，插到批行之后 | 组内展开成员被移到组后，展开顺序被打散 |
| `AbsorbCollapsedThoughts` | `MainWindowViewModel.cs:4251` | 收起态思考挂到最近的组成员；组收起时 `IsVisibleInTranscript=false`（`Rows.cs:622`） | 思考仍留在 `DisplayRows` 原位，组展开时它按旧位置出现，不在组内 |
| `MergeToolEntries` | `MainWindowViewModel.cs:4319` | 区间内的成员 `RemoveAt` 后 `Add` 到组头 | 工具成员被压缩进 `Items`，思考不在 `Items` 里，组内无法交错 |
| `CollapseTruncation` | `MainWindowViewModel.cs:4375` | 连续收起条目超过阈值时收进截断组，组头放在 run 起点 | 跨过思考时同样打散组内顺序 |

### 1.3 根因：组只拥有工具，不拥有思考

- `ToolBatchRow.Items` 的类型是 `ObservableCollection<ToolRow>`，模板只渲染 `Items`（`App.axaml:360` 的 `DataTemplate`）。
- 被吞并思考单独记在 `ToolBatchRow._absorbed`（`Rows.cs:1489`），只用于 `IsVisibleInTranscript` 的显隐计算，不参与模板输出。
- 组展开时，`Items` 按合并顺序列出全部工具，`_absorbed` 里的思考仍在 `DisplayRows` 的旧位置显隐。两套顺序无法交错，展开后自然变成「工具块 + 思考块」。
- `ExtractExpandedMembers` 还会把用户单独展开的工具移出组，进一步改变行序。

### 1.4 连续思考行的来源

`AppendThought`（`MainWindowViewModel.cs:8845`）只在最后一行就是仍在运行的思考行时追加分片；一旦上一段思考已经 `MarkDone`（`IsRunning=false`），新的思考分片会先 `CloseThought` 再 `new ThoughtRow`（`MainWindowViewModel.cs:8852-8865`）。因此数据层就可能产生 `Think1 → Think2` 两条相邻 `ThoughtRow`。本 TODO 要求在数据层合并，视图层不再补兜底。

## 2. 目标规则

1. **折叠单位**：同族工具 run 与其间思考作为一个组。组收起时只显示组头，思考行不单独露出；组头代表整段工具 + 思考。
2. **展开恢复有序**：点击组头展开后，按到达序号输出组内完整序列——工具行与思考行交错排列。`T1 → Think1 → T2` 展开后必须仍是该顺序，工具成员不得整体上移或下沉。
3. **组头就地**：组头固定在该组最早成员（含前置思考）的位置；折叠 / 展开只改变组内可见性，不改变组在会话流中的位置。
4. **两条工具之间最多一条思考**：相邻两条工具调用之间只能有一条思考内容。相邻的 `ThoughtRow` 必须合并成一条，`T1 → Think1 → Think2 → T2` 归一为 `T1 → Think(1+2) → T2`。
5. **断行规则**：正文、edit、MCP、Other 等不可合并条目仍是组边界；边界两侧各自成组，思考归属最近的可合并组。
6. **稳定排序**：同一时刻到达的行按递增序号稳定排序，不依赖集合遍历序或字典序。
7. **不回归**：滚动锚定、目标行锚定、历史窗口裁剪、工具输出折叠与四态样式保持现状。

## 3. 实现落点

| 文件 | 位置（`37b2e49`） | 改动 |
|---|---|---|
| `ViewModels/Rows.cs` | `TranscriptRow` 基类 | 增加会话内单调递增的到达序号 `Seq`；`Snapshot()` 带上 `Seq`，供探针与单测使用 |
| `ViewModels/Rows.cs` | `ToolBatchRow` | 把 `Items` 扩展为有序的组内条目（`ToolRow` + `ThoughtRow`），或新增 `Entries` 保留 `Items` 兼容；组头记录首个条目的 `Seq`；`_absorbed` 并入条目列表，不再作为侧表 |
| `ViewModels/MainWindowViewModel.cs` | `AbsorbCollapsedThoughts:4251` | 吸收思考时把它从 `DisplayRows` 的独立位置移入宿主组的条目列表（保留 `Seq`），折叠态只由组头代表 |
| `ViewModels/MainWindowViewModel.cs` | `MergeToolEntries:4319` | 扫描区间时把 `ThoughtRow` 一并收进组条目列表；组内顺序按 `Seq` 稳定排序；不再让思考留在原位 |
| `ViewModels/MainWindowViewModel.cs` | `ExtractExpandedMembers:4227` | 取消“把展开成员插到组后”；展开成员仍属于组，组模板按 `Seq` 输出 |
| `ViewModels/MainWindowViewModel.cs` | `PromoteLeadingThoughts:4192` | 组头位置取该组最早条目（含前置思考）；吸收后组头仍只出现一次 |
| `ViewModels/MainWindowViewModel.cs` | `AppendThought:8845` | 上一行是 `ThoughtRow` 时一律追加到该行（必要时重新置为运行态），不再 `CloseThought` 后新建 |
| `ViewModels/MainWindowViewModel.cs` | `AppendDisplayRow` | 归一化入口增加兜底：相邻两个 `ThoughtRow` 合并为一条，内容按到达顺序拼接 |
| `App.axaml` | `DataTemplate x:DataType="vm:ToolBatchRow"`（`:360`） | 组展开时对组条目列表做 `ItemsControl`，同时支持 `ToolRow` 与 `ThoughtRow` 模板，按 `Seq` 输出，恢复交错顺序 |
| `ViewModels/MainWindowViewModel.cs` | `CollapseTruncation:4375` | 截断组头固定在被隐藏区间的最早位置；被隐藏的思考随所在组一起折叠 |
| `server/ChatACP.WorkerServer.Tests/` | 新增 `Display/` 或并入 `Fold/` | 把「折叠分组 + 展开排序」抽成可测纯函数，断言三态顺序 |

实现建议：让 `ToolBatchRow` 成为唯一的组内顺序来源（工具 + 思考统一条目、统一 `Seq`），`DisplayRows` 只保留组头与组外条目。这样折叠与展开共用同一份有序数据，模板只需按 `IsOpen` 决定是否渲染组体。

## 4. 验收

- **折叠态**：`T1 / Think1 / T2` 同族时可合并；组收起后会话流只出现一个组头，不出现游离的 `Think1` 行。
- **展开态**：点击组头展开后，组内顺序严格为 `T1 → Think1 → T2`；再构造 `T1 → Think1 → T2 → Think2 → T3`，顺序与 `Seq` 完全一致，无工具块 / 思考块重新聚合。
- **单思考约束**：构造 `T1 → Think1 → Think2 → T2`，断言两条工具之间只有一个 `ThoughtRow`，内容为 Think1 + Think2 的顺序拼接；折叠与展开态都不得出现两条连续思考行。
- **mock 取证**：`run.ps1 -Shot` 跑一个工具 → 思考 → 工具的回合，截整窗图并导出布局树；在 `MainWindow.FoldProbe` 增加组内条目 `Seq` 序列与控件实际顺序读数，对照折叠 / 展开两态。
- **真实宿主**：折叠、单组展开、`Ctrl+E` 全展开、单条点击切换后确认没有跳行；沿用既有探针口径核对滚动 `Offset / Extent` 与目标行顶边不跳。
- **回归**：Fold 全量单测、会话流滚动与历史窗口相关测试保持通过；工具组标签、四态样式、粘贴 / 选择不受影响。

## 5. 边界与未决

- **与 Grok Build `ThoughtMember` 的对齐**：Grok 把折叠思考吞进相邻组（组收起时高度 0）。COAX 采用同一折叠单位，但要求组件拥有思考条目、展开时按 `Seq` 恢复交错顺序，不用「思考留在原位 + 组只渲染工具」的两套集合。
- **同族工具跨思考合并**：允许同族工具跨思考合并，思考作为组内条目参与排序；正文 / edit / MCP / Other 仍断开组。跨组边界的思考归属在实现时按最近可合并组定标，并把结论补进本文。
- **旧规则出处**：用户 2026-12-07 的两段口述口径，本文以用户原话为验收基准。

## 6. 返工记录（2026-12-07，复审 P1）

复审判定 `VERDICT:FAIL`：无 P0，两项 P1，一项 P2（探针）。本轮只修 P1，P2 仍开放。

### 6.1 P1-1 相邻思考合并落到全量数据源

- `MergeAdjacentThoughts` 增加 `source` 参数：`left.Absorb(right)` 后调用 `SessionRuntime.DropAbsorbedThought(right, left)`，把被吸收行从 `Rows` 摘掉；`ThoughtRow` 若指向被吸收行则改指所有者。
- `ObservableCollection` 不允许在自身 `CollectionChanged` 回调内改集合，`SessionRuntime.Rows` 换成带 `IsRaisingEvents` 标记的 `TranscriptRowCollection`：回调期间用 `Dispatcher.Post(..., Send)` 延后摘除，回调之外同步摘除。
- 归一、全量重建、归档与增量入口都跳过 `IsAbsorbed` 行，保证「归一 → 全量重建 → 再归一」幂等。

### 6.2 P1-2 复活思考从收起组头释放

- `AppendThought` 续写已结束思考时先 `Resume()`，再调用 `RevealRunningThought`。
- `RevealRunningThought`：回放期直接返回；否则先 `DissolveAllTruncations`，把包含该思考的 `ToolBatchRow` 按 `TakeEntries()` 拆回独立行、按 `Seq` 插回原位，再 `NormalizeDisplayRuns` + `CollapseTruncation(fullScan: true)`；返回 `runtime.ThoughtRow ?? thought`。
- `Resume()` 在收起态把 `FoldMode` 切回 `Preview`，表头回「思考中」，实时分片可见。

### 6.3 本轮取证

- `build.ps1 -Dev -Fast`：本次复核输出 `SKIP unchanged`（源码与产物同戳）；本轮完整构建为 0 Warning / 0 Error。
- Fold 子集：136/136。全量 570 项本次 569 通过，`AgentsConfigTests.CasConflict_ExternalWriter_RetriesAndLands` 为未触及文件的计时型 flake（单跑 5 次 3 过 2 败，该文件与相关实现均无 diff）。
- `run.ps1 -Shot`（`.vscode/workers/fold-shot-20261207-2126`）：退出 0，`err.txt` 0 字节。
  - `absorbcheck.setup ... immediateOk=True`
  - `absorbcheck.rebuild rightInRows=False rebuilt="折叠时序样本：幂等左段。折叠时序样本：幂等右段。" once=True idempotent=True thoughtRows=1`
  - `absorbcheck.source rightInRows=False firstOk=True rebuiltOk=True thoughtRows=1`
  - `resumecheck grouped=True hiddenTop=True running=True fold=Preview head=思考中 standalone=True inGroup=False`
  - 数据层行序：折叠 `sample=[]`；单组展开与全展开 `sample=[73,74,75,76,77] ascending=True`。
- P2 未修：展开阶段仍有 `rendered=[]`，视觉行序证据来自 `order=` / `sample=` 与 PNG、布局树产物。