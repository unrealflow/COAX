# 2026-12-09 会话流折叠对标 ChatACP：最近 3 个用户回合永不折叠（体验优先）

> 状态：已完成（2026-12-10 归档；真机 `-Live` 目视待验，见 `BACKLOG.md` §3）。2026-12-09 复核 + 实施轮。§2 的 ChatACP 事实与 §3 的 COAX 现状已按本会话代码坐标逐条复核；
> 本修订版是本轮唯一验收基准，实施以 §5 为准、验收以 §6 为准，与原稿的差异见 §9。
> 来源：用户同日两条反馈，原文见 §1。
> 范围：`desktop/Coax.Desktop/ViewModels/SessionRuntime.cs`（数据层裁剪）、
> `ViewModels/MainWindowViewModel.cs`（渲染窗口 / 横幅 / 翻页）、`ViewModels/SessionController.cs`（载入回放）、
> `Views/MainWindow.axaml.cs`（已实现行数采样）、`desktop/Coax.Acp/SessionMemoryBudget.cs`（预算）、
> `desktop/Coax.Spike/TranscriptScenario.cs`（回归断言）。
> 参考：`D:\SDK\ChatACP_Git` 的 `webview-ui/src/lib/historyWindow.ts`、
> `webview-ui/src/chat/chatStore.ts`、`src/acp-module/workers/uiMessages.ts`；
> 本文 ChatACP 结论均来自这些文件的本会话阅读。

## 0 结论摘要

| 项 | 结论 |
|---|---|
| 用户可见问题 1 | 「显示更早的 N 条」出现太早：工具密集会话里一个回合就能超过 400 行，数据层随即从头部裁掉 |
| 用户可见问题 2 | 点开「显示更早」后，流式更新 / 回合收尾 / 预算上报时被再次裁回 |
| 根因 A | `SessionRuntime.TrimToCore` 只认行数上限 `RowLimit = MaxRows + RevealedRows`，没有 ChatACP 的「最近 3 个用户回合」锚点：超过上限就从头部裁 |
| 根因 B | 字节预算 `TrimToBytes` 只按估算占用裁最旧行，不认已展开页；`TrimToCore` 的 `RowChars > CharLimit` 分支也会越过 `RowLimit` 继续裁头部 |
| 根因 C | `EstimateBytes` 把整个 `DisplayRows` 当已实现渲染行（63 KiB/行）；翻出一页后估算越过 32 MiB 租约，反过来触发根因 B |
| 方案 | 折叠底（fold floor）只决定渲染窗口起点；数据层裁剪下限 = `ProtectedStart`：未展开时取「折叠底」与「尾部 1600 行起点」的较前值，用户展开历史（`RevealedRows` / `RowWindowPinned`）后冻结为 0；`EstimateBytes` 改用虚拟化面板的已实现行数 |
| 实施状态 | 已实施 + 复核轮（2026-12-09）：`build.ps1 -Dev -Fast` 0 警告 0 错误；`Coax.Spike transcript` 15 项全绿（`FOLD-FLOOR-MEMORY perRow≈480 B`）；`Fold` 单测 137 passed；全量折叠探针 31/31、`err.txt` 0 字节；载入探针 `loadedMatches=True` / `send.queued=0`。复核轮补：载入回填 3 个用户回合、展开后窗口头钉住（新输入不折回）、流式落盘合并到 30 Hz、perf 场景分配 / GC 暂停分项读数。验收见 §6 |

## 1 需求原文与验收点

原文：

1. 「当前为了COAX的性能似乎牺牲了很多体验，如这个显示更早的xxx条出现的太早了，经常没跑多少条就被折叠了，需要对标ChatACP的规则，最近xx条用户输入及Agent回复不再折叠，加载的Sessionhistory中的用户输入也算」
2. 「另外我点击显示更早的xxx条之后，过一段时间或者最小化一下，它就又被折叠了，体验很不好。应该始终以体验优先，需要在保证体验的前提下进行性能优化，继续任务」

拆成可判定验收点：

| # | 需求 | 落地形态 | 验收证据 |
|---|---|---|---|
| R1 | 折叠规则对标 ChatACP | 最近 3 个用户回合 + 至少 400 条（§2）；单回合超过 400 条也不折 | 场景：单回合 800 行 → 无「显示更早」、`ArchivedRemaining=0` |
| R2 | 「最近 xx 条用户输入及 Agent 回复」不折叠 | xx 按 ChatACP 语义 = 3 个用户回合；这段的用户消息、Agent 回复、思考、工具行整段保留 | 数据层连续 `EnforceRowBudget` 后，折叠底之后的行使数不变 |
| R3 | 加载的 Session history 中的用户输入也算 | 回放出来的 `UserRow` 同样计入 anchor；回放期间的裁剪也按折叠底 | 载入 10 轮历史会话 → 折叠底 = 倒数第 3 个回放 `UserRow` |
| R4 | 点开「显示更早」后不再被折回 | 已展开的行在会话内保持；新输入 / 流式更新 / 空闲 / 最小化恢复都不回收 | 翻 2 页后强制预算 10 次、最小化 4 s 再恢复，`rows/revealed/label` 不变 |
| R5 | 体验优先，性能优化不牺牲体验 | 预算不足时先降级正文（工具输出落盘、图片、渲染树），最后才折行；折行必须有可见原因 | `memory.tick pwsp` 不越过 300 MB 硬上限，且 R1–R4 全绿 |

## 2 ChatACP 的规则（源码事实）

常量（`webview-ui/src/lib/historyWindow.ts:22-26`）：

- `HISTORY_WINDOW_KEEP = 400`：渲染窗口至少保留的条数。
- `HISTORY_WINDOW_USER_TURNS = 3`：从尾部倒数第 3 个用户消息起的整段（用户消息、Agent 回复、思考、工具行）永不裁剪，即使这一段自己就超过 400。
- `HISTORY_REVEAL_STEP = 400`：「显示更早」每次前移 400 条，`clamp 0`。

算法（`historyWindow.ts:39-69`）：

```ts
let anchor = -1, seen = 0;
for (let i = len - 1; i >= 0; i--) {
  if (transcript[i]?.kind === 'user') {
    seen++;
    if (seen >= turns) { anchor = i; break; }
  }
}
const keepFrom = anchor >= 0 ? Math.min(anchor, len - budget) : len - budget;
```

- `keepFrom` 就是折叠底；`hiddenCount = keepFrom`。
- 数据层不丢：裁剪只在渲染层，store / host 仍保有全量（`historyWindow.ts:15-17`）。
- 窗口头冻结：只在用户输入（`chatStore.ts:604-610`）和历史回放提交（`chatStore.ts:751-772`）时重算；流式更新 / `agentEnd` / 工具行 / 计划不重算，避免行 key 平移（`chatStore.ts:194-202`）。
- 历史回放的用户消息同样计入 anchor（回放提交时 `tailWindowRecs(buffered)`）。
- Workers 宿主快照同一条契约（`src/acp-module/workers/uiMessages.ts:17-24`，`MIN_PROTECTED_USER_TURNS = 3`）。
- 按钮文案（`webview-ui/src/chat/components/Transcript.tsx:1729-1741`）：`显示更早的 {min(400, hidden)} 条`，`hidden > step` 时追加 `（共 {hidden} 条未显示）`。

结论：用户说的「最近 xx 条」落到 ChatACP 是「最近 3 个用户回合」，不是 3 条消息；不折叠范围包含 Agent 回复与工具行。

## 3 COAX 现状（修复前，本会话代码复核；已由 §4 的落地覆盖）

### 3.1 已对齐的部分（渲染层）

`MainWindowViewModel.ComputeWindowStart`（`ViewModels/MainWindowViewModel.cs:4125-4147`）与 ChatACP 的 `tailWindowRecs` 同构：

- 常量在 `SessionRuntime.cs:752`（`HistoryWindowKeep = 400`）、`:755`（`HistoryProtectedTurns = 3`）、`:758`（`HistoryRevealStep = 400`）、`:765`（`ProtectedRowCeiling = 1600`）；
- 倒数第 3 个 `UserRow` 为 anchor，`start = max(0, min(anchor, len - HistoryKeep))`；
- 只在新增 `UserRow` 时重算（`MainWindowViewModel.cs:4241-4269`），流式更新期间冻结；
- 回放收尾把 `RowWindowStart` 置 `-1`（`SessionController.cs:729-758`），`RebuildDisplay` 时按同一规则重算（`MainWindowViewModel.cs:4736-4749`）。

结论：渲染层的「显示更早」判定与 ChatACP 一致；问题不在这一层。

### 3.2 数据层把规则盖掉了

- `SessionRuntime.MaxRows = SessionMemoryBudget.LiveRows = 400`（`SessionRuntime.cs:45`、`SessionMemoryBudget.cs:15`）；
- `RowLimit = MaxRows + RevealedRows`（`SessionRuntime.cs:186`），已展开页只在**行数**上抬高了上限；
- `EnforceRowBudget` 超过上限就 `TrimToCore(RowLimit)`（`SessionRuntime.cs:474-486`）；
- `TrimToCore`（`SessionRuntime.cs:321-373`）逐行从 `Rows[0]` 删除，直到行数不超目标且 `RowChars <= CharLimit`；
  没有 anchor，也不区分这一段是不是最近 3 个用户回合。`RowChars > CharLimit` 时即使行数已到 `RowLimit`，也会继续删头部（包括已展开页）。

后果：任何超过 400 行的会话都会在数据层丢头。工具行密集时一个回合就能超过 400 行，于是「新会话没跑多少条」就出现折叠；
渲染层按 anchor 算出 `start=0` 也没有用，行已经被裁进档案。

现场证据（旧构建，同一机制）：`docs/evidence/2026-12-08-jank/post-fix-2/66-visual.probe.txt:1`

```text
[V2.5] opened rows=400 shown=400 earlier=True hidden=9156 archived=9156 revealed=0 label='显示更早的 400 条（共 9156 条未显示）'
```

### 3.3 「显示更早」翻出的页会被预算再裁

- `TrimToBytes`（`SessionRuntime.cs:573-586`）在租约放不下估算占用时调用 `TrimToCore(Rows.Count - remove)`，
  下限只夹到 0，没有抬到已展开页对应的行数；
- `TrimInactive(keep=400)`（`SessionRuntime.cs:592-603`）在切会话 / 切工作区时调用（`MainWindowViewModel.cs:1400`、`:6957`），
  会把已翻出的页一起裁掉；
- `EstimateBytes`（`SessionRuntime.cs:549-556`）把 `Math.Min(DisplayRows.Count, rows)` 全按 `RowRenderBytes = 63 KiB` 计
  （`SessionMemoryBudget.cs:100-106`）；翻出一页后 `DisplayRows.Count` 到 800，估算约 50 MiB，超过
  `PerSessionReservedBytes = 32 MiB`（`SessionMemoryBudget.cs:94`），下一次预算上报就按字节裁回头部。

同一条现场证据里能看到翻页后被裁回：

```text
[V2.5] earlier1 rows=800 shown=800 ... revealed=400 label='显示更早的 400 条（共 8356 条未显示）'
[V2.5] earlier2 rows=488 shown=488 ... revealed=88  label='显示更早的 400 条（共 8981 条未显示）'
```

第二次点击后行数从 800 掉到 488，复活行从 400 掉到 88：已展开的内容被预算裁掉了。

触发点（本会话 grep 到的调用方）：

- 回合收尾：`MainWindowViewModel.cs:8715`、`:8794`；
- 读 Grok 档案一页之后：`SessionController.cs:290`、`:295`；
- 行集合新增且估算超限：`SessionRuntime.OnRowsChanged`（`:432-461`）投递 `TrimToLimit`；
- 新用户行：`MainWindowViewModel.cs:4241-4269` 重算窗口起点，`RowWindowStart` 可能被改大，已展开页随之离开渲染窗口；
- 切会话 / 切工作区：`TrimInactive`（`MainWindowViewModel.cs:1400`、`:6957`）。

「最小化」路径（本会话复核）：窗口状态变化只调用 `MemoryGuard.SetWindowMinimized`（`Views/MainWindow.axaml.cs:244-252`），
后者只请求一次工作集换页（`Services/MemoryGuard.cs:409-413`）；最小化本身不裁行。恢复后重新折叠来自翻页时已排队的
`TrimToLimit` / 回合收尾的 `EnforceRowBudget` 走到本节的预算裁剪，而不是最小化事件。

### 3.4 计数口径

`HiddenEarlierCount = clamp(RowWindowStart, 0, Rows.Count) + ArchivedRemaining`（`MainWindowViewModel.cs:4063-4072`），
`ArchivedRemaining = _archive.Count`（`SessionRuntime.cs:192`，本进程裁剪档案）。

复核结论（更正原稿）：窗口起点就是折叠底，档案里的行严格早于折叠底；这个公式本身已经等于 ChatACP 的 `hiddenCount`
（`keepFrom` + 更早的事件），不需要再改成「只统计折叠底之前」。长会话里 ChatACP 同样会显示「共几千条未显示」。

## 4 方案（体验优先）

### 4.1 折叠底与受保护前缀

```text
anchor = 倒数第 HistoryProtectedTurns（默认 3）个 UserRow 的下标；找不到 = -1
foldFloor = anchor >= 0 ? max(0, min(anchor, len - HistoryKeep)) : max(0, len - HistoryKeep)
未展开：protectedStart = min(foldFloor, max(0, len - ProtectedRowCeiling))
已展开（RevealedRows > 0 或 RowWindowPinned）：protectedStart = 0
```

- 数据层只在超过上限时才裁：`ProtectedStart` 之前的行才可能进档案；最近 3 个用户回合是硬承诺，
  `len <= ProtectedRowCeiling` 时 `protectedStart = 0`，常规会话因此完全不会丢历史；
- 折叠底 `foldFloor` 与 `protectedStart` 分开：前者决定渲染窗口从哪一行开始显示；
  后者是裁剪下限。最近 3 个回合合计超过 1600 行时保留整段（§4.7），不被上限折断；

- 所有 `UserRow` 都计入 anchor，不限来源（`User` / `Host` / `Injected`）与是否回放，对齐 ChatACP 的 `kind === 'user'`；
- 下标 `>= protectedStart` 的行是受保护前缀，任何裁剪路径（行数 / 正文 / 字节 / 切后台）都不能删；
- 用户展开过历史后本会话内冻结行级裁剪（`protectedStart = 0`）：已展开页不回收是 R4 的硬要求，
  代价见 §7 的风险条；`TrimToBytes` 无进展即停，只留 `memory.trim.protected` 诊断。

### 4.2 预算降级顺序

保留现有预算，把顺序固定为：

1. 工具正文落盘（已有 `EnforceToolOutputBudget` / `SpillOutputToDisk`）；
2. 图片 / 渲染树释放；
3. 折叠底之前的行裁进档案；
4. 受保护段自己也超正文预算：本轮只写诊断日志（`memory.trim.protected`），不静默折回；要真正折回必须另做可见说明（§4.7）。

### 4.3 已展开页不回收

- 用户点「显示更早」后（会话内档案或 Grok 档案页），已插入的行计入 `RevealedRows`，且窗口头置 `RowWindowPinned`：
  `TrimToCore` / `TrimToBytes` / `TrimInactive` 都因 `ProtectedStart = 0` 不再裁行；
- `TrimInactive` 按「`keep` 与受保护行数取大」裁：切走再切回来的画面与切走前一致（未展开时受保护前缀照留）；
- 新用户输入只允许**前移**窗口头（`RowWindowPinned` 时 `RowWindowStart = min(RowWindowStart, ComputeWindowStart)`），
  已展开页不因新回合、流式更新、预算上报重新折回；
- 生命周期：切会话 / 关闭会话 / 重新载入时可以放弃已展开页（`Rows.Clear()` 的 Reset 会清档案与 `RevealedRows`，`PrepareLoadState` 清 `RowWindowPinned`）；
  最小化 / 失焦 / 空闲 / 流式更新不放弃。

### 4.4 估算口径修正（本会话核实过 API）

- `TranscriptVirtualizingPanel`（`Controls/TranscriptVirtualizingPanel.cs:136-143`）暴露 `FirstRealizedIndex` / `LastRealizedIndex`；
  XAML 三处主面板都是 `CacheLength="0"`（只实现视口内的行）。
- `MainWindow.OnWindowLayoutUpdated` 每帧布局收尾把已实现行数写进 `MainWindowViewModel` → `SessionRuntime.RealizedRenderRows`；
- `EstimateBytes` 改为「正文字符 × 2 + 保留行 × `RowObjectBytes` + 已实现行 × `RowRenderBytes`」；视图未就绪时按
  `min(rows, 32)` 兜底（首帧 / 回放期间）；
- 调参以实测为准，不先改预算。

### 4.5 横幅与计数

- 公式保持 `clamp(RowWindowStart) + ArchivedRemaining`（§3.4）：窗口起点 = 折叠底，档案行严格更早；
- 「显示更早」从折叠底继续向前翻；翻回的行进入受保护前缀（§4.3）。

### 4.6 与 ChatACP 的有意差异

1. ChatACP 在下一条用户输入时重算窗口头，已展开的页会重新折回。用户明确要求「点开之后又被折回去，体验很不好」，
   因此 COAX 保留用户已展开的前缀直到切会话。
2. 不足 3 个用户回合时，ChatACP 的 anchor 为 -1（只保尾部 400 行）；COAX 取最早的 `UserRow`
   （首回合超过 400 行也不折）。依据是用户原话「最近 xx 条用户输入及 Agent 回复不再折叠」：首回合就是最近的回合。

### 4.7 受保护段上限与降级

- `ProtectedRowCeiling = 1600` 行（4 个渲染窗口）是**常规**裁剪目标：没有展开历史时，超过 1600 行才从头部裁，
  裁到 1600 行为止；最近 3 个用户回合合计超过 1600 行时整段保留（R2 是硬承诺），此时单会话行数由这几个回合决定。
- 默认值依据见 §6.1 的 `FOLD-FLOOR-MEMORY` 实测：200 字符合成行约 480 B/行，1600 行约 0.77 MB 对象图；
  工具行更重，仍远低于 `PerSessionReservedBytes`。用户展开历史后本会话冻结行级裁剪，翻页次数决定内存上限；
  这是有意取舍（R4），风险见 §7。若真实会话实测明显更低可上调，改动需同步本节。
- 受保护段正文超过 `CharLimit` 时不自动折行，只留 `memory.trim.protected` 诊断日志与 `ProbeWindowState` 的 `overChars`；
  这是本轮明确的取舍（避免静默丢掉用户刚要求保留的内容）。

## 5 实施拆分（本轮落地）

| # | 文件 | 改动 |
|---|---|---|
| 1 | `ViewModels/SessionRuntime.cs` | 新增 `FoldFloor` / `ProtectedStart` / `ProtectedRowCeiling` / `RealizedRenderRows`；`TrimToCore` / `TrimToBytes` / `TrimInactive` 夹到受保护前缀；`EstimateBytes` 用已实现行数；诊断字段 |
| 2 | `ViewModels/MainWindowViewModel.cs` | 新用户输入只前移已钉住的窗口头（`RowWindowPinned`）；展开后钉住（会话档案 + Grok 档案页）；`NoteRealizedTranscriptRows`；`BackfillLoadedHistory`；`ProbeWindowState` 增加 `floor` / `protected` / `realized` |
| 3 | `Views/MainWindow.axaml.cs` | `OnWindowLayoutUpdated` 采样虚拟化面板已实现行数 |
| 4 | `Coax.Spike/TranscriptScenario.cs` | `FOLD-FLOOR-*` 断言与内存实测（复核轮补 `LAST-TURNS` / `PIN`） |
| 5 | `ViewModels/SessionController.cs` | 载入回放尾页不足 3 个用户回合时回填更早的 Grok 页；流式落盘合并到 30 Hz（`COAX_STREAM_FLUSH_MS` 可覆盖）；`apply` / `flush` 分配与耗时诊断 |
| 6 | `Views/MainWindow.PerfProbe.cs` | `multi-session` 记录步骤分配与两条通路诊断，场景追加 `gcpauseMs` |
| 7 | 本文 | 复核坐标 / 更正结论 / 验收条目 |

## 6 验收（可逐条核对）

### 6.1 `Coax.Spike transcript`（无 UI，直接驱动 `SessionRuntime`）

| 断言 | 输入 | 期望 |
|---|---|---|
| `FOLD-FLOOR-ONE-TURN` | 1 个 `UserRow` + 800 个 `ToolRow`（801 行，远超旧的 400 行上限），连续 `EnforceRowBudget` 10 次 | `Rows.Count=801`、`TrimmedRows=0`、`ArchivedRemaining=0`、`FoldFloor=0`、`ProtectedStart=0` |
| `FOLD-FLOOR-THREE-TURNS` | 10 轮 × 200 行（每轮 1 个 `UserRow` + 199 个 `ToolRow`，共 2000 行），连续 `EnforceRowBudget` 10 次 | `Rows.Count=1600`、`TrimmedRows=400`、首行仍是第 2 轮用户输入、`ArchivedRemaining=400`（后台写盘异步，探针轮询到 400） |
| `FOLD-FLOOR-CEILING` | 1 个 `UserRow` + 3000 个 `ToolRow` | `Rows.Count=3001`、`TrimmedRows=0`（最近回合硬承诺优先，`ProtectedStart=0`） |
| `FOLD-FLOOR-LAST-TURNS` | 10 轮 × 600 行（共 6000 行，最近 3 个回合合计 1800 行 > 1600） | `Rows.Count=1800`、`TrimmedRows=4200`、首行是第 7 轮用户输入、`ProtectedStart=FoldFloor` |
| `FOLD-FLOOR-REVEAL-KEEP` | `ReserveRevealed(400)` 的复活页 + 800 行尾巴（共 1200 行，超过旧的 800 行 `RowLimit`），连续 `EnforceRowBudget` 10 次 | `RevealedRows=400`、首行引用不变、`Rows.Count=1200`、`TrimmedRows=0` |
| `FOLD-FLOOR-PIN` | 10 轮 × 200 行（2000 行），置 `RowWindowPinned=true`，连续 `EnforceRowBudget` 10 次 | `Rows.Count=2000`、`TrimmedRows=0`、首行引用不变（冻结行级裁剪） |
| `FOLD-FLOOR-INACTIVE` | 对 `FOLD-FLOOR-THREE-TURNS` 的运行时调 `TrimInactive()` | `Rows.Count >= 1200`、尾行引用不变 |
| `FOLD-FLOOR-MEMORY` | 2000 个正文 200 字符的 `SystemRow`，采样 `GC.GetTotalMemory(true)` 前后差 | 打印每行字节数（本轮实测 ≈480 B），断言 `< 8 KiB`，作为 `ProtectedRowCeiling=1600` 的依据 |

运行：

```powershell
pwsh -File build.ps1 -Dev -Fast
dotnet run --project desktop/Coax.Spike -- transcript
```

（`Coax.Spike` 默认不跑；按 AGENT.md §7，只在改动落在其覆盖点或做验收证据时显式运行。）

### 6.2 单测

```powershell
dotnet test server\ChatACP.WorkerServer.Tests -c Release --filter "FullyQualifiedName~Fold"
```

### 6.3 真实宿主探针（零额度 mock，2026-12-09 实测）

折叠（布局 / 交互；`EXIT 0`、27 张 PNG、`err.txt` 0 字节、`probe.json` 31/31）：

```powershell
pwsh -File scripts/agent/probe.ps1 shot fold -Full -Dir <dir>
```

- 判定：全部点击类读数 `rowTopΔ=0.0`、`earlyΔ=0.0`；`thought.end.before/after` 的 `offset`、`rowTop` 相同；
  `follow.smooth` 采样单调；`anchor.thumb.drag rebound=0.0 settled=0.0`；无反向位移。

载入（历史会话载入后立即发送）：

```powershell
$env:COAX_PROBE_LOAD_SESSION='1'
pwsh -File run.ps1 -Dev -NoBuild -Configuration Release -OutDir <bin> -Shot <dir> -ShotExit -Quiet -Wait
```

- 判定：`loadedMatches=True`（`SessionText` = 目标 id）、`send.accepted=True`、`send.queued=0`；
  `send.awaitingUser=True` 时 `send.turnEnded=False` 属预期 —— mock 回合停在表单追问卡，等待用户提交。

回放（`--load-session <长会话 id>`，走 `RunReplayProbeAsync`）：`history.realClick ... sameRow=True`、
`loadEarlier page=1..3` 全绿；翻开一页后等待 2 s、最小化 4 s 恢复，再读 `ProbeWindowState`：`rows / revealed / label` 不变。

- 载入回填（R3）：`ReplayTranscriptAsync` 尾部窗口不足 3 个 `UserRow` 时，`BackfillLoadedHistory` 从
  `TranscriptCursor` 继续向前读页（最多 4 页 × 400 行）补到 3 个回合；回填行不计入复活预算，
  游标停在新页起点，下一次「显示更早」从这里继续。
- 展开后钉住（R4）：会话档案翻页（`LoadEarlierAsync` 的 `start <= 0` 分支）与 Grok 档案翻页都置
  `RowWindowPinned=true`；下一条用户输入只取 `min(新起点, 已展开起点)`，不会把已展开页折回。
  代码坐标 `MainWindowViewModel.cs` 的 `LoadEarlierAsync` 与 `RebuildDisplayWindow` 分支。

### 6.4 回归

- `pwsh -File build.ps1 -Dev -Fast` 0 警告 0 错误；
- 外观：折叠三态（中心折叠 / 预览 / 展开）与探针截图逐张对照，`tool.click.collapse`、`thought.end`、`anchor.following` 不因本轮变红；
- 内存：`memory.tick pwsp` 不越过 300 MB 硬上限。
- 主题层（dev2 SukiUI 7.0.1）：同一全量折叠探针 31/31 全绿；开发产物启动 trace `first.frame` 1610 ms（合入前 1578 ms，同一开发产物口径，无回归）。

## 7 风险 / 待定 / 未验证

- `FoldFloor` 按 `Rows` 尾部扫描，O(用户回合数)；调用点在裁剪 / 窗口重算，不在逐行热路径。
- `ProtectedRowCeiling` 是经验值，需 §6.1 实测支撑；未展开时超过上限从头部裁到 1600 行，
  但最近 3 个用户回合合计超过 1600 行时整段保留（R2 硬承诺）。
- 用户展开历史后本会话冻结行级裁剪：翻页越多，保留的行对象图越多；`PerSessionReservedBytes` 租约不足时
  `TrimToBytes` 无进展即停并留 `memory.trim.protected`，工具正文仍按 `EnforceToolOutputBudget` 落盘。
  这是 R4 的直接代价；切会话 / 重开可释放。
- `TrimInactive` 保留受保护前缀：后台会话内存高于旧行为（每条最多 `ProtectedRowCeiling` 行对象图），配额不足时租约上报会拒绝上调并留日志。
- 回放期间 `EnforceRowBudget` 每 8 ms 片调用一次，保留行变多会让首屏重建更重；§6.3 记录重建耗时与首屏行数。
- `EstimateBytes` 的已实现行数依赖视图采样；视图未就绪时按 32 行兜底，可能低估（不越过租约）或高估（触发一次无进展裁剪，`TrimToBytes` 现在会直接停）。
- 「最小化恢复后被折回」的现场读数在本轮探针里复核（§6.3）；代码路径已确认不在最小化事件里裁行。
- 行数统计是否应排除 `SystemRow` / 权限卡等 ChatACP 没有的行：待用真实会话统计后决定（本轮不动）。
- 旧证据里 `ArchivedRemaining=9156` 与 `ArchiveRows=4000` 的口径差异未核实（旧构建）。

## 8 证据与代码坐标（2026-12-09 工作区，本会话复核）

| 内容 | 位置 |
|---|---|
| ChatACP 常量与窗口算法 | `D:\SDK\ChatACP_Git\webview-ui\src\lib\historyWindow.ts:22-69` |
| ChatACP 窗口头冻结 / 回放提交 | `D:\SDK\ChatACP_Git\webview-ui\src\chat\chatStore.ts:194-202`、`:604-610`、`:751-772` |
| ChatACP 宿主快照契约 | `D:\SDK\ChatACP_Git\src\acp-module\workers\uiMessages.ts:17-65` |
| ChatACP 横幅文案 | `D:\SDK\ChatACP_Git\webview-ui\src\chat\components\Transcript.tsx:1729-1741` |
| COAX 渲染窗口 | `desktop/Coax.Desktop/ViewModels/MainWindowViewModel.cs:4125-4147`、`:4241-4269`、`:4736-4749` |
| COAX 数据层裁剪 | `desktop/Coax.Desktop/ViewModels/SessionRuntime.cs:321-373`、`:474-486`、`:573-586`、`:592-603` |
| COAX 预算常量 | `desktop/Coax.Acp/SessionMemoryBudget.cs:15`、`:94`、`:100-106` |
| COAX 回放收尾 | `desktop/Coax.Desktop/ViewModels/SessionController.cs:729-758` |
| COAX 最小化路径 | `desktop/Coax.Desktop/Views/MainWindow.axaml.cs:244-252`、`Services/MemoryGuard.cs:409-413` |
| 虚拟化面板已实现行数 | `desktop/Coax.Desktop/Controls/TranscriptVirtualizingPanel.cs:136-143` |
| 翻页后被裁回的现场读数 | `docs/evidence/2026-12-08-jank/post-fix-2/66-visual.probe.txt:1-3` |
| 既有显示层对标记录 | `docs/design/done/2026-12-07-history-window-chatacp-parity.md` |

## 9 变更记录（2026-12-09 复核轮）

| 原稿 | 修订 |
|---|---|
| 状态「待实现 / 未改代码」 | 复核 + 实施轮；本文件作为本轮验收基准 |
| §3.3 说 `TrimToBytes` 没有把下限抬到 `RowLimit` | 更正：`TrimToBytes` 不知道 `RevealedRows`；`TrimToCore` 的 `RowChars > CharLimit` 分支也会越过 `RowLimit` |
| §3.4 建议 `hidden` 只统计折叠底之前并剔除档案行 | 更正：窗口起点即折叠底，原公式与 ChatACP `hiddenCount` 等价，保持不变 |
| §3.3 最小化触发点「待探针确认」 | 复核：最小化只请求换页，不裁行；折回来自预算路径 |
| §4.1 没有受保护段上限 | 新增 `ProtectedRowCeiling` 与 §4.7 |
| §4.4 只给方向 | 落点：`TranscriptVirtualizingPanel.First/LastRealizedIndex` + `MainWindow.OnWindowLayoutUpdated` 采样 |
| §5 / §6 只列计划 | 落点文件表 + 可执行断言与命令 |
| §0 方案公式 | 实施后更正：折叠底只管渲染窗口，数据层裁剪下限 = `len - (ProtectedRowCeiling + RevealedRows)` |
| §6.1 / §6.3 | 断言与读数按已落地实现逐条对齐；载入探针、回放探针与折叠探针拆开 |
| §6.4 | 补 dev2 主题合入后的折叠探针与启动 trace 对照 |

## 10 复核轮（2026-12-09 第二段：实现复核 + 体验收口）

| 项 | 修订 |
|---|---|
| 硬承诺优先级 | 最近 3 个用户回合合计超过 1600 行时整段保留（`FOLD-FLOOR-CEILING=3001/0`、`FOLD-FLOOR-LAST-TURNS=1800/4200`），`ProtectedRowCeiling` 只裁折叠底之前的行 |
| 展开后裁剪 | `RevealedRows > 0` 或 `RowWindowPinned` → `ProtectedStart=0`，本会话冻结行级裁剪；旧稿「已展开页计入上限」作废 |
| 展开后折回 | 会话档案翻页分支原来把 `RowWindowPinned` 复位为 false，下一条输入会按默认窗口重算并把已展开页折回；改为钉住（R4） |
| 载入历史 | 新增 `BackfillLoadedHistory`：尾页不足 3 个用户回合时从 Grok 档案继续向前读（R3）；游标停在回填页起点 |
| 流式落盘 | `FlushStreamingRowsThrottled` 合并到约 30 Hz（`COAX_STREAM_FLUSH_MS`）；perf 诊断 `apply` / `flush` 分开计量 |
| 验收计数 | `Coax.Spike transcript` 15 项（新增 `LAST-TURNS` / `PIN`）；`Fold` 单测 137 passed |
| 未验证 | 冻结裁剪的内存上界只有 Spike 级证据；真实 `-Live` 会话的翻页内存、回填耗时、输入观感未验证（本轮无额度） |
