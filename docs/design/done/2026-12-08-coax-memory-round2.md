# 2026-12-08 内存整改落地：解耦与异步化（round 2）

- 来源：`done/2026-12-08-coax-memory-vs-dsh-zcode.md` §4 建议 1 / 2 / 3 / 5，以及 P2 / P4 的直接缺口。
- 目标：把「同一段正文多容器各留一份」和「档案常驻托管堆」两处结构性成本改成有界 + 可异步回读。
- 约束：视觉 / 交互在真实宿主验证；本轮全部数字来自本机 mock 探针与单测，构建哈希未单独归档。

## 1 已实施

| 序 | 改动 | 落点 | 内存效果 |
|---|---|---|---|
| 1 | 工具正文落盘后预览源只留首尾 16K 字符 | `desktop/Coax.Acp/ToolOutputStore.cs`、`ViewModels/Rows.cs` `SetFullOutput` / `PreviewSource` | 超过 8M 字符的正文不再被 `_previewSource` 整段持有；预览改首尾有界读取，UI 走 `TryReadPreviewSource` / `ReadPreviewSourceAsync` |
| 2 | 裁剪档案从托管堆移到磁盘 NDJSON，按段异步回读 | 新增 `ViewModels/SessionArchive.cs`；`SessionRuntime.Archive` / `RevealArchivedAsync` / `ClearArchive` / `DisposeArchive`；`MainWindowViewModel.LoadEarlierAsync` | 档案不再占用 150 万字符的托管堆预算；「显示更早」按段读盘，读走的段删文件 / 重写前缀 |
| 3 | 常量收敛成单一来源 + 统一降级顺序 | 新增 `desktop/Coax.Acp/SessionMemoryBudget.cs`；`SessionRuntime`、`VtTerminal`、`ImageDecoder`、`ToolOutputStore` 全部指过来 | 行 / 档案 / 工具正文 / 终端 / 图片预算只有一个口径，后续调参不再各改各的 |
| 4 | 图片共享缓存从软预算改硬预算 | `Services/ImageDecoder.cs` | 满额且无可淘汰条目时 `_cacheRejected++` 并交临时租约，缓存不会无限超出 16 MiB |
| 5 | 进程额度加入字节租约 | `Services/ProcessBudget.cs`、`SessionController.CreateAsync`、`MainWindowViewModel.EnforceSessionCapAsync`、`SessionRuntime.EnforceRowBudget` | primary 先按 32 MiB 上限占位，随后按行与工具正文的实际占用 `Lease.ReportBytes` 调整；Worker 按 16 MiB 预占；客户端总上限 256 MiB，字节不足时与进程满额走同一条回收路径 |
| 6 | 记录层不再保留无人读的内存副本 | `desktop/Coax.Acp/TranscriptRecorder.cs` | 没有落盘目标、也没有订阅者时，条目只走回调，不再累计到 100 万字符 |
| 7 | 待应用队列 / 记录层的独立常量并入单一预算 | `Services/PendingUpdateQueue.cs`、`Coax.Acp/TranscriptRecorder.cs`、`Coax.Acp/SessionMemoryBudget.cs` | 8 / 6 MiB、2000 条 / 100 万字符都从 `SessionMemoryBudget` 读，调参不再各改各的 |
| 8 | 会话级工具正文合计配额 | `SessionRuntime.EnforceToolOutputBudget`、`ToolRow.SpillOutputToDisk`、`ToolOutputStore.ForceSpill` | 单行 8M 字符之外再加会话合计 8M 字符上限；超限从最旧行开始强制落盘，内存只留首尾 16K 预览 |
| 9 | 摘要（第三态） | `SessionRuntime.NoteCompacted` / `BuildSummary` / `RequestAgentCompaction`、`GrokSession.CompactAsync`、`MainWindow` 的 `compactionSummary` 块 | 裁剪时累计轮数 / 工具计数 / 早期请求，摘要正文 ≤1000 字符；回合收尾把摘要发到 `x.ai/session/compact`（30s 节流），agent 不支持时只保留本地摘要态 |
| 10 | 持久会话日志（跨重启历史） | 新增 `ViewModels/SessionJournal.cs`；`SessionController.CreateAsync/LoadAsync`、`SessionRuntime.RestoreJournalAsync` / `RevealArchivedAsync`、`Program` 启动清理 | 每行 NDJSON 投影到 `%LOCALAPPDATA%\Coax\session-journal`；重启后先回填本地历史并跳过重放，「显示更早」在会话档案为空时读日志且不消费；30 天 / 512 MiB 清理 |
| 11 | 启动期面板延迟构造（剩余部分） | `WorkspaceState.VpnPanel` / `AutomationPanel` 懒构造；`FileTree` / `FileViewer` / `SourceControl` 首次可见构造；`WireFileTree` / `WireFileViewer` / `WireSourceControl` | 启动路径不再实例化不可见面板；XAML 不再直接绑定面板内容，宿主在面板可见时由 `MaterializePaneHosts` 赋值 |
| 12 | §4-7 ACP 内核移出 UI 进程 | 新增 `desktop/Coax.AcpHost`；`Coax.Acp/Host/AcpHostTransport`；`GrokSessionOptions.HostTransport`；`publish.ps1` 合并宿主 | agent 的 stdio 与生命周期由宿主进程持有，UI 只走命名管道；宿主崩溃按退避重启并 `session/load` 回原会话；宿主缺失回退同进程 stdio |

### 1.1 降级顺序（现行）

1. 行对象先裁：前台 400 行 / 120 万字符，超出进磁盘档案。
2. 工具正文落盘：单行超过 8M 字符、或会话内合计超过 8M 字符时写临时文件，预览只读首尾 16K 字符。
3. 终端回滚：每终端 5000 行 / 24 MiB。
4. 图片：共享缓存 10 条 / 16 MiB 硬上限。
5. 摘要（第三态）：裁剪时更新有界摘要，被裁正文不再留在托管堆；摘要同时发给 agent 的压缩接口。
6. 持久日志：跨重启回填最近一窗；「显示更早」先读会话档案，档案为空再读日志，日志不消费。
7. ACP 边界：agent 由 `Coax.AcpHost` 持有；宿主退出按退避重启并回载，预算耗尽才把会话标成不可用。

### 1.2 复核整改（round-01）

| 复核项 | 处理 |
|---|---|
| 段名随 `_segments.Count` 变化，淘汰后重名 | `SessionArchive` 改用单调递增的 `_nextSegmentIndex`；`Clear` 后继续递增，不复用已删文件名 |
| 翻页等待期间切会话整页 `Dispose` | `SessionArchive.RestoreTail` + `SessionRuntime.ReturnArchived`：整页按原顺序归还档案，并撤回复活行预算；`LoadEarlierAsync` 在切走时归还、仅回放重开时丢弃 |
| 部分读走一段后计数错乱（复核未列，本轮探针抓出） | 剩余行数改为 `原行数 - take`、消耗按 `take` 累计；档案计数与文件行数在场景断言中对齐 |
| 统一字节预算不成立 | Worker 租约按 `WorkerReservedBytes` 预占；`PendingUpdateQueue` / `TranscriptRecorder` 指到 `SessionMemoryBudget`；`Lease.ReportBytes` 按行与工具正文实际占用升降预留 |
| 取消图片解码泄漏 Bitmap | `AcquireSharedToWidthAsync` 在取消分支 `Dispose` 已建位图后返回 `(null,null)` |
| 每次大正文 Set 都挂后台任务 | `ToolOutputStore` 改单写线程 + 单槽待写；`SessionArchive` 写链按批合并，链上最多一批待写项 |
| 预览源同步等待写盘 | 新增 `TryReadPreviewSource` / `ReadPreviewSourceAsync`；`ToolRow.PreviewSource` / `PreviewText` 走非阻塞路径，后台读完后通知绑定 |

### 1.3 复核整改（round-02）

| 复核项 | 处理 |
|---|---|
| 部分页字符公式对调 | `SessionArchive.TakeTailAsync` 的剩余字符改成「保留前缀字符合计」，消耗量按「总字符 − 保留字符」；`Coax.Spike archive` 新增 `ARCHIVE-PARTIAL-CHARS` 断言 |
| 写链待写列表无上限 | `_pendingWrites` 增加行数 / 字符上限（与档案自身 4000 行 / 150 万字符同值）；round-02 超限时丢弃最新快照，round-03 改为回压等待写链排空（见下表） |
| 归还页排到新行之后 | `RestoreTail` 不再追加到尾部：按取出时的段集合定位，插到「取出时最后一段之后、等待期间新段之前」；`ARCHIVE-RESTORE-ORDER` 覆盖「归还后后台又归档一条」的交错场景 |
| 字节预算只计数不降级 | `Lease.ReportBytes` 返回实际授予值；`SessionRuntime` 在估算占用超过授予值时调用 `TrimToBytes` 裁最旧行（每行按对象图 + 布局树两份估算换算，最多 8 轮收敛） |
| 普通行变更漏算工具全文 | `OnRowsChanged` 与 `EnforceRowBudget` 统一按 `RowChars + OwnedOutputChars()` 上报；工具正文按内存中直接持有的部分计 |
| 每行只按 512 B 估算 | 改为 `RowObjectBytes=4 KiB`（离屏保留行）+ `RowRenderBytes=63 KiB`（已实现渲染行）；设计文档实测 663 行 ≈ 42 MiB 的口径落在渲染行上 |
| 启动期直接构造文件面板 | `FileTree` / `FileViewer` / `SourceControl` 改为按首次访问构造；三个面板的事件各自在首次用到时接线（`WireFileTree` / `WireFileViewer` / `WireSourceControl`），XAML 不再直接绑定内容 |
| 验收缺首次输入 / 滚动延迟 | mock 探针新增 `input.first.latency`（属性变更 → Render 派发）与 `scroll.latency`（`scroll.Offset` 赋值 → Render 派发）；`measure.ps1` CSV 增加 `input_first_ms` / `scroll_latency_ms` 两列 |

### 1.4 复核整改（round-03）

| 复核项 | 处理 |
|---|---|
| 慢盘积压超限直接丢弃最新快照 | 改为回压：`Append` 在待写项到达上限时等写链排空再接收，`_backpressureWaits` 计数；`ARCHIVE-PENDING-BOUND` 断言 `waits>0`，`ARCHIVE-SLOW-NO-LOSS` 断言慢盘后仍连续保留到最新一条 |
| 工具行归档后全文与落盘文件一起丢失 | `RowSnapshot` 新增 `OutputPath` / `OutputLength`；`ToolRow.SnapshotForArchive` 对超过内联上限的正文先 `ForceSpill`，再把落盘文件所有权交给档案（`ToolOutputStore.Detach`），档案把文件移入自己的目录；恢复时 `AdoptSpilledOutput` 按路径回读全文，`Dispose` 再删文件 |
| 档案读异常被当成空文件并删段 | `TakeTailAsync` 读失败只记 `readFailures` 并跳过该段，不扣计数、不删文件；`ARCHIVE-READ-FAILURE-KEEPS` / `RECOVERS` 覆盖「文件暂时不可读 → 恢复后可读回」 |
| 启动延迟构造被提前实例化抵消 | XAML 不再直接绑定三个面板的 `Content`，改由 `MaterializePaneHosts` 在面板可见时赋值；`CreateWorkspaceState` 的 deferred 预热只在文件面板本来就可见时铺根目录；接线拆成三个面板各自的幂等方法 |
| 裁剪路径同步等大正文写盘 | `ToolRow.Dispose` 把 `ToolOutputStore.Dispose` 放到后台线程，UI 裁剪不再等落盘写链 |
| 档案复活页再次被裁会消失 | `TranscriptRow.RevealedFromArchive` / `RestoredFromJournal` 区分来源；档案页裁回去走 `RestoreTail` 按原位置归还，日志页不重复归档 |

## 2 验证

### 2.1 构建与单测

- `pwsh -File build.ps1 -Dev -NoKill`：`Build succeeded. 0 Warning(s) 0 Error(s)`。
- `dotnet test server\ChatACP.WorkerServer.Tests\ChatACP.WorkerServer.Tests.csproj -c Release`：`Passed: 588, Failed: 0`。
- `ProcessBudgetTests` 10 例：字节不足拒租、释放后归还、进程上限仍生效、`HasHeadroom` 只读、worker 上限取较小值、缺省 6×32 MiB 不超过 256 MiB、上报用量升降与截断、worker 字节租约。
- `ToolOutputStoreTests` 共 12 例（`ToolOutput/` 8 例 + `Fold/` 4 例）：有界预览、完整回读、单槽合并写、异步预览、同步预览在写链排空后可用。
- `Coax.Spike archive`：18 项断言全部 ok（`SEGMENT-UNIQUE / DRAIN-NO-DUP / DRAIN-ORDER / DRAIN-COUNT / DRAIN-CHARS / PARTIAL-CHARS / RESTORE-ROUNDTRIP / RESTORE-ORDER / RESTORE-CHARS / PENDING-BOUND / SLOW-NO-LOSS / TOOL-FULL-FILE / TOOL-FULL-RESTORE / TOOL-FILE-CLEANED / TOOL-MEMORY-RESTORE / READ-FAILURE-SETUP / READ-FAILURE-KEEPS / READ-FAILURE-RECOVERS`，见 2.2）。
- `Coax.Spike journal`：7 项断言全部 ok（`COUNT / CHARS / TAIL-ORDER / BEFORE / UPSERT / REOPEN / DELETE`）。
- `Coax.Spike host`：10 项断言全部 ok（`AVAILABLE / MOCK / ATTACHED / PROMPT-BEFORE / RECONNECTING / RECOVERED / NEW-PIDS / SESSION-KEPT / NO-EXIT-EVENT / PROMPT-AFTER`）。

### 2.2 真实宿主探针（mock）

**「显示更早」走磁盘档案**（`COAX_PROBE_VISUAL=1`，长历史会话 3000 轮）：

```
[V2.5] opened      rows=400  archived=3937 revealed=0
[V2.5] earlier1    rows=800  archived=3537 revealed=400 （从磁盘档案读回 400 行）
[V2.5] earlier2    rows=488  archived=3849 revealed=88  （32 MiB 会话字节上限触发回收后）
```

两页档案读回后，会话行数一度到 1200；按 63 KiB/渲染行 + 4 KiB/保留行的估算超过每会话
32 MiB 授予值，`TrimToBytes` 把最旧的行重新归档，稳定在 488 行。这是本轮的硬上限行为：
「显示更早」在 32 MiB 内可用，超过后按最旧行回收，不再让单会话无界增长。

**首次输入 / 滚动延迟**（`round2/latency.probe.txt`）：`input.first.latency ms=27.1`、
`scroll.latency ms=102.5 / 107.4`（两轮，488 行、extent=44849、上翻 5 个视口）。隐藏桌面 WARP 下数值仅供同构建前后对照。

**档案分段 / 分页 / 归还**（`Coax.Spike archive`，4800 行写入 + 滚动淘汰 + 连续分页）：

```
ARCHIVE-SEGMENT-UNIQUE  ok  files=31 segments=32
ARCHIVE-DRAIN-NO-DUP    ok  seen=3904 expected=3904 distinct=3904
ARCHIVE-DRAIN-ORDER     ok  first=896 last=4799 count=3904
ARCHIVE-DRAIN-COUNT     ok  count=0
ARCHIVE-DRAIN-CHARS     ok  chars=0
ARCHIVE-PARTIAL-CHARS   ok  count=156 chars=6240 expected=6240
ARCHIVE-RESTORE-ROUNDTRIP ok  first=100 second=100
ARCHIVE-RESTORE-ORDER   ok  count=257 first=0 last=256
ARCHIVE-RESTORE-CHARS   ok  chars=0
ARCHIVE-PENDING-BOUND   ok  mid=1389/1389000 after=1387/1387000 waits=1
ARCHIVE-SLOW-NO-LOSS    ok  count=1464 last=2999 monotonic=True readFailures=0
ARCHIVE-TOOL-FULL-FILE  ok  exists=True
ARCHIVE-TOOL-FULL-RESTORE ok  chars=100000 expected=100000
ARCHIVE-TOOL-FILE-CLEANED ok  exists=False
ARCHIVE-TOOL-MEMORY-RESTORE ok  chars=100000 expected=100000
ARCHIVE-READ-FAILURE-KEEPS    ok  page=0 count=39 expected=39 failures=1
ARCHIVE-READ-FAILURE-RECOVERS ok  count=39 expected=39
```

该场景同时抓出了旧实现里的第二处计数缺陷：部分读走一段后，段元数据被写成「本次取走条数」
而不是「剩余条数」，随后整段读完时 `_count` 少扣。round-02 又修了字符口径：`keptChars`
现在直接取保留前缀的合计，`ARCHIVE-PARTIAL-CHARS` 锁定。round-03 把慢盘上限从「丢弃最新快照」
改成回压：`ARCHIVE-PENDING-BOUND` 用 1 ms/条的慢盘把写链压到上限并断言 `waits>0`，
`ARCHIVE-SLOW-NO-LOSS` 断言读回的行连续到最新一条（1464 行是 1.5M 字符 / 4000 行的保留预算）；
`ARCHIVE-TOOL-FULL-*` 覆盖已落盘工具全文的归档、100000 字符完整回读与文件释放；
`ARCHIVE-TOOL-MEMORY-RESTORE` 覆盖「正文还在内存、但超过内联 64000 字符」的工具行：归档前强制落盘，恢复后仍是完整 100000 字符；
`ARCHIVE-READ-FAILURE-*` 覆盖段文件暂不可读时计数与历史保留。

**字节租约按实际占用上报**（`COAX_PROBE_SESSIONS=1`）：

```
[S0] budget agents=0/6 workers=0 bytes=0/256MiB
[S8] budget agents=1/6 workers=0 bytes=0/256MiB
```

空会话不再固定占 32 MiB：创建时先占上限作为准入判据，首个行变更 / 预算重算后按实际正文占用
回落。有正文的会话由 `ReportBytes` 上升，超过客户端上限时 `rejects` 计数进入 `Describe()`。

**持久日志**（`Coax.Spike journal`，600 行写入 → 重启读回 → 同 Seq 覆盖 → 删除）：

```
JOURNAL-COUNT  ok  count=600
JOURNAL-CHARS  ok  chars=7690
JOURNAL-TAIL-ORDER  ok  count=100 first=500 last=599
JOURNAL-BEFORE  ok  count=50 first=450 last=499
JOURNAL-UPSERT  ok  count=1 seq=599 text='assistant-599-final'
JOURNAL-REOPEN  ok  count=1 text='assistant-599-final'
JOURNAL-DELETE  ok  exists=False
```

**跨重启回填（真实宿主 + mock）**：第一次运行建会话并退出，第二次用同一 id 载入：

```
2719  journal.restore rows=46 total=480 chars=519913
2766  replay.window start=0 rows=46 groups=31 chars=68133
2985  session.load.begin
7578  session.load.returned
```

日志共 480 次写入、519913 字符，按 Seq 去重后 46 行；窗口在 agent 的 `session/load`
返回前 4.8s 已经由本地历史回填，`session/load` 只补 agent 侧上下文。

**宿主进程边界 / 崩溃恢复**（`Coax.Spike host`，杀宿主后自动恢复）：

```
HOST-ATTACHED  ok  host=75536 agent=56104
HOST-PROMPT-BEFORE  ok  stopReason=end_turn
HOST-RECONNECTING  ok  fired=True
HOST-RECOVERED  ok  fired=True
HOST-NEW-PIDS  ok  host=75536->69908 agent=56104->95352
HOST-SESSION-KEPT  ok  session=01a1mock-db28-... 保持不变
HOST-NO-EXIT-EVENT  ok  fired=False
HOST-PROMPT-AFTER  ok  stopReason=end_turn
```

真实桌面进程树（`round2/host-probe.txt`）：`Coax.Desktop(62496) → Coax.AcpHost(90188) → Coax.MockAgent(43400)`，
界面进程不是 agent 的父进程；退出后三个进程都无残留。

**整改前 → 整改后 同场景基线**（整改前 = HEAD `37b2e49` 快照构建，同一采样脚本）：

| 场景 | | WS 峰值 | 私有提交峰值 | WS 末值 | 私有提交末值 | pwsp 末值 |
|---|---|---|---|---|---|---|
| idle | 前 | 428.9 | 413.2 | 86.2 | 338.4 | 44 |
| idle | 后 | 422.4 | 411.7 | 86.0 | 339.9 | 45 |
| soak | 前 | 516.7 | 476.6 | 485.6 | 424.4 | 335 |
| soak | 后 | 511.2 | 460.0 | 495.7 | 433.0 | 342 |
| long | 前 | 423.7 | 404.5 | 95.2 | 348.9 | 50 |
| long | 后 | 437.8 | 405.0 | 8.3 | 372.5 | 2 |

单位 MiB。三个场景的启动峰值在 ±3% 内；私有提交末值 idle 持平、soak +2.0%、long +6.8%。
托管堆提交高水位不随裁剪回落，长历史场景的日志序列化让提交更高，这不等于常驻对象增长。
long 场景 WS 95.2 → 8.3 MiB、pwsp 50 → 2 是换页 / GC 策略差异，不能当成释放了等量内存。
结构边界由 archive / journal 断言判定：前台行固定 400 行上限、档案读走即删、日志按 Seq 去重并限额清理。

**启动期面板延迟构造**（`round2/startup-lazy.txt`）：`COAX_START_TRACE` 记录每个面板第一次构造的时刻。
首帧布局里文件面板本身可见（`FilesPane 720x860`），所以 `filetree` / `fileviewer` 在 `hook.panes` 构造；
`SourceControlPane` 首帧为 `hidden`，它的 `panel.create:sourcecontrol` 直到探针第一次打开该页（73s）才出现，
`automation`（73s）与 `vpn`（87s）同样只在探针打开对应页时构造。XAML 不再直接绑定三个面板的 `Content`，
隐藏面板不会在启动时被绑定求值提前实例化。

**折叠 / 滚动回归**（`COAX_PROBE_FOLD=1 -AutoRun 折叠探针`）：25 张 PNG，`err.txt` 0 字节。
折叠三态、选中反白、截断组、批量组、粘性头、`anchor.thumb.drag ok=True`、
`scrollIntoView.open ok=True`、`output.copy match=True` 通过。最新两轮复跑都只剩
`tool.click.collapse` 一条 `no-witness`（`seen=0/30`，探针找不到用于判定的锚点行），
这条是既有的探针见证缺口（TODO m7），与本轮内存改动无关；其余断言通过。

### 2.3 证据文件

- `docs/evidence/2026-12-08-memory/round2/visual.probe.txt`
- `docs/evidence/2026-12-08-memory/round2/archive-spike.txt`
- `docs/evidence/2026-12-08-memory/round2/startup-lazy.txt`
- `docs/evidence/2026-12-08-memory/round2/fold.probe.txt`
- `docs/evidence/2026-12-08-memory/round2/sessions-budget.txt`
- `docs/evidence/2026-12-08-memory/round2/latency.probe.txt`
- `docs/evidence/2026-12-08-memory/round2/memory-ticks.txt`
- `docs/evidence/2026-12-08-memory/round2/tests-build.txt`
- `docs/evidence/2026-12-08-memory/round2/journal-spike.txt`
- `docs/evidence/2026-12-08-memory/round2/journal-restart.txt`
- `docs/evidence/2026-12-08-memory/round2/host-spike.txt`
- `docs/evidence/2026-12-08-memory/round2/host-probe.txt`
- `docs/evidence/2026-12-08-memory/round2/ab-baseline.txt`
- `docs/evidence/2026-12-08-memory/round2/ab-before-*.csv` / `ab-after-*.csv`
- `docs/evidence/2026-12-08-memory/round2/summary.probe.txt`（摘要块可见性与正文）

## 3 仍未验证

| 项 | 状态 | 原因与取舍 |
|---|---|---|
| `x.ai/session/compact` 的真实 grok 支持 | 未验证 | 本轮按 seam 实现（8s 超时，失败只记日志）；mock 上没有该方法，真实 agent 的请求 / 响应形态需要在 `-Live` 下确认 |
| 多会话真实 agent 驻留曲线 | 未测 | 本轮 mock 行数远少于真实会话；需 `-Live` 多会话场景 |
| `-Live` 最终验收 | 未运行 | 需用户批准，消耗额度 |

原「未实施」项本轮已全部落地：§4-7 宿主进程边界与崩溃恢复、持久会话日志、摘要第三态、
会话级工具正文配额、§4-8 面板延迟构造剩余部分。§4-4 的「整改前 → 整改后」同场景基线已补，
见 2.2。

### 3.1 作废 / 降级的口径

- **预算边界（2026-12-08 决定）**：原生侧（渲染表面 / 字体 / JIT / 驱动私有提交）不做 COAX 侧预算。
  这些占用没有可控的释放入口，也无法在 ANGLE 与 WARP 两套后端之间给出同一口径；
  COAX 只对自身可控层做预算与降级：托管堆里的行对象图、正文、工具正文、档案、终端缓冲、图片位图。
  原生侧占用继续只出现在「私有提交」诊断列里，不作为验收主列。
- 本节的内存 tick 记录了当前构建的 `pwsp / ws / mb`，与报告 §1.2 的场景数字分属不同构建与参数，不横比。
- `pwsp` 继续作诊断列；验收主列已加入私有提交、首次输入延迟与滚动延迟，并补了同场景「整改前 → 整改后」基线（见 2.2）。
- 32 MiB 每会话字节上限会让「显示更早」在约 480 行后开始回收最旧行；要突破需提高 `PerSessionReservedBytes` 并同步降低会话数上限，属于产品取舍。

## 4 关键实现约束（供后续改动参考）

- `SessionArchive` 的写入走后台写链：`Append` 只做入链与计数，序列化与落盘在后台串行执行；回读前先封口当前段并等待写链，保证读到的都是不再追加的文件。UI 线程不为裁剪付序列化代价。
- 写链待写项上限 = 档案自身的 4000 行 / 150 万字符；到达上限时回压等待写链排空，不丢弃快照。在途批次与待写列表合计因此最多两份档案预算。
- 工具正文全文在归档时把文件所有权转给档案（`ToolOutputStore.Detach` → `SessionArchive` 移入自己的目录）；超过内联上限但仍在内存的正文先 `ForceSpill` 再归档。恢复时 `AdoptSpilledOutput` 按路径回读，行释放时再删文件。档案段淘汰 / 清空时连同段内引用全文文件一起删除。全文文件不计入 `ArchiveChars`，随所在段按行淘汰。
- `TakeTailAsync` 读段失败只跳过该段并记 `readFailures`，不扣计数、不删文件；恢复可读后仍能读回。
- 档案复活页再次被裁时按 `RevealedFromArchive` 归还档案（`RestoreTail` 的锚点按取出段与上次归还段定位）；日志复活页（`RestoredFromJournal`）不重复归档。
- 归还页按「取出时的段集合」定位：插到取出时最后一段之后、等待期间新段之前，归还顺序不会被期间的新归档打乱。
- 档案段文件在 `%TEMP%\coax\session-archive\<guid>\`；会话关闭 / 退出时删除，启动时清理 24 小时前的残留（单实例下不会碰到当前会话）。
- `ProcessBudget.TryAcquire(out lease, reservedBytes)` 先预占字节再占进程位；任一失败都会回滚字节，`Lease.Dispose` 同时归还两者。
- `EnforceSessionCapAsync(needSlot: true)` 把字节压力并入 `overCap`，字节不足时同样回收最久未用的空闲会话；周期巡检不因字节触发回收。
- `ProcessBudget.Lease.ReportBytes` 返回实际授予值；`SessionRuntime` 按「正文字符 × 2 + 保留行 4 KiB + 已实现渲染行 63 KiB + 未落盘工具正文」上报，超过授予值时 `TrimToBytes` 继续裁最旧行。新会话准入仍按 `PerSessionReservedBytes` 计算 headroom。
- `ToolOutputStore` 落盘是单写线程 + 单槽待写：连续 `Set` 只保留最新全文。UI 读预览走 `TryReadPreviewSource` / `ReadPreviewSourceAsync`；同步 `ReadPreviewSource` 只留给探针与诊断。
- `SessionArchive` 的写链按批合并：同批快照在一个后台任务里连续落盘；段名用单调序号，`RestoreTail` 只在「读出后会话被切走」时使用。
- 文件树 / 查看器 / 源代码管理三个视图模型按首次访问构造；窗口事件接线集中在 `WireWorkspacePanels`，探针共享实例通过 `init` 传入。VPN / 自动化面板同样按首次访问构造，启动路径不再实例化不可见面板。
- `SessionJournal` 是跨重启投影，`SessionArchive` 是进程内裁剪档案：前者读不消费、按 Seq 去重取最后一份，后者读走即删。`RevealArchivedAsync` 先读档案，档案为空再读日志；归还一页只在档案分支执行，日志分支不写回。
- 日志索引（`journal.json`）只存段文件名 / 行数 / 字符数；索引缺失时扫 `seg-*.ndjson` 重建。超过 20000 行 / 8M 字符从最旧段淘汰，启动时按 30 天 + 512 MiB 清理目录。
- 摘要只在真正丢弃行时累计（`TrimToCore` 调用 `NoteCompacted`）；从日志回填的行不重复计入。`x.ai/session/compact` 30s 节流且同一轮数只发一次，agent 不支持时请求失败按普通异常吞掉。
- 会话级工具正文配额复用落盘路径：`ToolRow.SpillOutputToDisk` → `ToolOutputStore.ForceSpill`，落盘前先把首尾预览折进内存，避免小正文也整段落临时文件。
- `Coax.AcpHost` 每个界面进程一个：命名管道 `coax-acp-host-<pid>-<guid>`，每条会话一条连接；`open` 回执带 agent pid，`exit` 控制帧带退出码。宿主 3s 轮询父进程、空闲 10 分钟自停，界面退出显式 `Shutdown`。
- 宿主恢复与 leader 重连共用 `_reconnectGate` / `_reconnectCts` / `_suppressReplayFrames`；恢复成功先替换 `_client` 再收旧连接，避免旧通道的退出触发第二次恢复。恢复走 `session/load`，不回退 `session/new`。
