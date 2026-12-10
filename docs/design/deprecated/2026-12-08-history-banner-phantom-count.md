# 2026-12-08 「显示更早」横幅条数虚高（新会话误报折叠历史）

> 状态：废弃（已失效）。2026-12-08 会话历史改读 Grok 档案（`updates.jsonl`）后 `SessionJournal` 整体删除，
> `ArchivedRemaining` 只计会话内档案 `_archive.Count`，本文描述的「追加次数被当成去重行数」路径不复存在。
> 正文保留为历史记录。
> 范围：`desktop/Coax.Desktop` 的 `ViewModels/SessionRuntime.cs`、`ViewModels/SessionJournal.cs`、
> `ViewModels/MainWindowViewModel.cs` 中「显示更早」的计数与翻页链路。
> 来源：2026-12-08 用户反馈「明明是新的 Session，为什么就有折叠历史了？」；本轮只读代码与
> `%LOCALAPPDATA%\Coax\session-journal` 取证，未构建、未启动、未改动工作区。

## 0. 结论摘要

| 项 | 结论 |
|---|---|
| 现象 | 新会话跑过一轮后，会话流顶部出现「显示更早的 400 条（共 N 条未显示）」；N 可达数千。该会话实际只有约 70–120 行，全部在 400 行首屏窗口内 |
| 根因 | `JournalRemaining = Journal.Count - Rows.Count`。`Journal.Count` 是持久日志的**追加次数**，同一 `Seq` 会被 `JournalTurnTail` 重复写上百次；按 `Seq` 去重后的真实行数远小于它 |
| 次因 | `ArchivedRemaining = _archive.Count + JournalRemaining`，本进程裁掉的行在档案与日志里各计一次 |
| 后果 | `HasEarlier` 误报；按钮点击后 `ReadBeforeAsync` 读不到更早的行，直接返回，横幅不消失 |
| 优先级 | P0（用户每次开新会话都会看到错误的历史计数） |

## 1. 现象与影响

- 截图（2026-12-08 16:0x，`ChatACP · Commit and …` 会话）：顶部横幅「显示更早的 400 条（共 2044 条未显示）」，
  下方第一条可见用户消息是本次新任务的 prompt。
- 该会话的持久日志只有 66–120 个去重行（见 §2），远低于 `HistoryWindowKeep = 400`，`RowWindowStart` 恒为 0，
  没有任何真实被折叠的行。
- 点击横幅走 `MainWindowViewModel.LoadEarlierAsync`（`:4744`）：`start = 0` 时调用
  `RevealArchivedAsync(400)`；档案为空，日志 `ReadBeforeAsync(Rows.Min(Seq))` 返回空页，直接 `return`
  （`:4755`）。横幅保持原样，用户看到「点了没反应」。
- `CompactionTip`（`MainWindowViewModel.cs:4046`）也会因为 `HasEarlier` 为真而提示「被折叠的历史仍可回看」。

## 2. 取证

### 2.1 代码锚点

| 文件 | 位置 | 事实 |
|---|---|---|
| `ViewModels/MainWindowViewModel.cs` | `:4024-4033` | `HiddenEarlierCount = clamp(RowWindowStart, 0, Rows.Count) + ArchivedRemaining` |
| `ViewModels/MainWindowViewModel.cs` | `:4039` | `HasEarlier => HiddenEarlierCount > 0` |
| `ViewModels/MainWindowViewModel.cs` | `:4050-4062` | `LoadEarlierText` 直接用 `HiddenEarlierCount` 生成「共 N 条未显示」 |
| `ViewModels/SessionRuntime.cs` | `:262` | `ArchivedRemaining => _archive.Count + JournalRemaining` |
| `ViewModels/SessionRuntime.cs` | `:77` | `JournalRemaining => max(0, Journal.Count - Rows.Count)` |
| `ViewModels/SessionRuntime.cs` | `:148-160` | `JournalTurnTail()` 每次把 `AssistantRow`、`ThoughtRow`、最后 8 个 `ToolRow` 再写一份 |
| `ViewModels/SessionRuntime.cs` | `:513-524` | `EnforceRowBudget()` 调 `JournalTurnTail()`；调用点包含回合结束、`TrimToLimit`、回放分片 |
| `ViewModels/SessionRuntime.cs` | `:671` | 裁剪时为被裁行再写一份最终快照 |
| `ViewModels/SessionJournal.cs` | `:74-89` | `Append` 每次 `_count++`，不做 `Seq` 去重 |
| `ViewModels/SessionJournal.cs` | `:119-121` | 只有 `ReadTailAsync` / `ReadBeforeAsync` 读取时按 `Seq` 去重 |

### 2.2 磁盘日志实测

目录：`%LOCALAPPDATA%\Coax\session-journal\01a254af-676c-7023-88ad-b132c577-689a73c085581e39\`
（与会话内容一致：`D:\SDK\ChatACP_Git` 的拉取、rebase、`git push origin main` 工具行）。

| 项 | 值 | 口径 |
|---|---:|---|
| 追加快照总数 | 6,096 | 全部 `seg-*.ndjson` 行数 |
| 去重后的 `Seq` | 66–120 | 按 `Seq` 去重（读取时分段锁定导致两次扫描略有差异） |
| 同一工具行的写入次数 | 132 | `Seq=101`、`CallId=call_32722a38a115413bb3cb03f6`、`Status=completed` 全部相同 |
| 按现行公式的「未显示」 | 6,096 − 120 ≈ 5,976 | 截图 2044 为同一会话更早时刻的计数 |

设计文档同口径记录过这个现象：`docs/design/done/2026-12-08-coax-memory-round2.md:161`
「日志共 480 次写入、519913 字符，按 Seq 去重后 46 行」——`count` 与真实行数相差一个数量级。

## 3. 根因

1. **计数口径错误**：`Journal.Count` 表示「追加事件数」。同一 `Seq` 的覆盖快照只在读取时去重，
   计数永远包含重复。
2. **重复写入**：`JournalTurnTail` 把已经在 `Rows` 里的行再写一遍，且 `EnforceRowBudget` 在回合结束、
   裁剪 `TrimToLimit`、回放分片都会调用；工具密集会话里每个工具行可被写 100+ 次。
3. **新会话立即触发**：`CreateAsync(loadSessionId: null)` 会 `OpenJournal(id, clear: true)`，
   第一个回合结束时 `JournalTurnTail` 已让 `Journal.Count > Rows.Count`，`HasEarlier` 立刻为真。
4. **档案重复计数**：本进程裁掉的行先追加到 `_archive`，又早已在日志里，`ArchivedRemaining` 把两边相加。
5. **按钮无操作**：`RowWindowStart=0`、档案为空时，日志读页以 `Rows.Min(Seq)` 为界，
   自然读不到「更早」的行，`LoadEarlierAsync` 空转返回。

## 4. 修复方案

### 4.1 日志提供去重行数

`SessionJournal` 维护去重 `Seq` 计数（`HashSet<int>`，上限 20,000 行，内存可控）：

```csharp
private readonly HashSet<int> _seqs = [];
private int _distinct;

public void Append(RowSnapshot snapshot)
{
    // ... 现有写入逻辑
    if (_seqs.Add(snapshot.Seq)) _distinct++;
}

public int DistinctCount => Volatile.Read(ref _distinct);
```

- `Clear()` 清空 `_seqs` 与 `_distinct`。
- `Load()` 读索引时，现有 `journal.json` 只存 `rows`（追加数）。两种兼容做法：
  A. 索引升级为 `distinctRows`，首次按段扫描一次重建并回写；
  B. 惰性：第一次 `DistinctCount` 需要时扫描段文件（20,000 行 / 8 MB，后台线程）。
  推荐 A，避免 UI 线程首次查询卡顿；扫描失败按追加数回退，并记日志。
- 提供 `CountBefore(int seqExclusive)`：返回小于给定 `Seq` 的去重行数（可在索引里存每段
  `minSeq/maxSeq/distinctRows`，或直接按已有的 `ReadBeforeAsync` 读取后 `Count`）。

### 4.2 修正剩余量公式

```csharp
public int JournalRemaining => Journal is null ? 0
    : Math.Max(0, Journal.CountBefore(Rows.Count > 0 ? Rows.Min(r => r.Seq) : int.MaxValue));

public int ArchivedRemaining => Math.Max(_archive.Count, JournalRemaining);
```

- `JournalRemaining` 改为「严格早于当前最小 `Seq` 的去重行数」，与 `RevealArchivedAsync` 的读取条件一致。
- 档案是本进程日志的子集，用 `max` 取代相加；如需精确拆账，单独暴露 `ArchiveCount` 供诊断，不进入 `HiddenEarlierCount`。

### 4.3 降低重复写入

- `JournalTurnTail` 只写「上次快照后内容变化」的行：`TranscriptRow` 增加 `JournalDirty` 标记
  （正文、状态、段、计划更新时置位），写入后清位。
- 裁剪最终快照与最近一次快照相同（按 `Seq` + 内容哈希）时跳过。
- `EnforceRowBudget` 在「没有行变化且预算未越线」时直接返回，不触发 `JournalTurnTail`。

### 4.4 视图侧

- `HasEarlier` / `LoadEarlierText` / `CompactionTip` 保持现有绑定，只改数据源。
- 新增探针字段：`ProbeWindowState` 输出 `journalWrites` / `journalDistinct`，便于回归对照
  （`MainWindowViewModel.cs:982`）。

## 5. 验收

### 5.1 单测

- `Coax.Spike journal` 增加断言：
  - 同一 `Seq` 写 3 次 → `Count=3`、`DistinctCount=1`；
  - 写入 600 行后 `DistinctCount=600`；
  - `CountBefore(k)` 与按 `Seq` 去重后的实际行数一致。
- 新增 `SessionRuntime` 级用例：连续调用 `EnforceRowBudget()` 10 次后 `JournalRemaining == 0`。

### 5.2 真实宿主（mock，零额度）

```powershell
$env:CHATACP_HOME = "$env:TEMP\coax-hb-<guid>"
pwsh -File run.ps1 -Shot -Dir "$env:TEMP\coax-hb" --autorun "一行的任务"
```

判据：

- 一轮结束后横幅不出现（`HasEarlier=false`，`LoadEarlierText` 不渲染）；
- 日志追加数与去重行数在 `ProbeWindowState` 中可读，且 `journalWrites` 不再随裁剪次数线性增长；
- 长历史会话（`--load-session` 或 mock 3000 轮）里真实被折叠的行仍能翻页，计数等于真实更早行数。

### 5.3 回归

- `SessionRuntime.TrimmedRows`、摘要第三态、`RevealedRows` 预算不变。
- 已有日志目录（旧 `journal.json`）升级后可正常载入，不丢历史。

## 6. 风险与取舍

| 风险 | 说明 | 处理 |
|---|---|---|
| 旧索引不兼容 | `journal.json` 无去重计数 | 索引版本升级 + 首次扫描回写；扫描失败按追加数回退并记日志 |
| 扫描成本 | 20,000 行段文件 | 后台线程、按段索引缓存；只在启动 / 首次查询时做 |
| 去重集合内存 | `HashSet<int>` 20,000 项 | 约 160 KB，可接受；段淘汰时同步移除 |
| 与在途改动冲突 | 当前工作区有未提交的 `SessionController.cs` / `MemoryGuard.cs` 等改动 | 排期时先合并，再改 `SessionRuntime` / `SessionJournal` |

## 7. 工作量

| 步骤 | 改动面 | 预计 |
|---|---|---|
| 日志去重计数 + 索引升级 | `SessionJournal.cs`、`Coax.Spike` journal 场景 | 0.5 天 |
| `JournalRemaining` / `ArchivedRemaining` 修正 | `SessionRuntime.cs`、`MainWindowViewModel.cs` | 0.2 天 |
| dirty 标记与跳过重复写 | `SessionRuntime.cs`、`Rows.cs` | 0.5 天 |
| 单测 + mock 取证 + 长会话翻页回归 | `Coax.Spike`、`run.ps1 -Shot` | 0.5 天 |

## 8. 未验证 / 待确认

- 日志去重后，长会话「显示更早」是否仍能覆盖全部历史：`SessionArchive` 读走即删，日志是唯一不消费的副本；
  需要用 3000 轮 mock 会话验证翻页与计数一致。
- `Rows.Min(Seq)` 在回放中/窗口重建后的稳定性：复活行使用负数区间，需确认 `CountBefore` 的边界。
- 是否需要把「追加数」继续暴露给诊断：建议保留 `Count`，新增 `DistinctCount`，不改旧口径。
- 本轮只读取证，没有运行 `build.ps1` 或任何测试；代码未改动。
