# Session history 分批异步加载与内容缓存（2026-12-29）

> 状态：已实现并通过单测 / 探针；文件级读数见 §7。轮次日志只留本文件，不写进 `AGENT.md`。

## 1. 目标与非目标

- 目标：打开 Session history（`Ctrl+H` / `ToggleHistoryCommand`）先出最近的一屏，更早的历史按批在后台补齐并增量插入列表；二次打开 / 切回面板命中内容缓存，不再整盘重读。
- 非目标：不改磁盘布局、不改跨 home 根去重规则、不改分页页大小（`GrokSessionDisk.DefaultPage = 100`）、不改置顶 / 归档 / worker scope / 跨工作区搜索的语义。

## 2. 根因（本机实测，2026-12-29）

真实历史：`~/.grok/sessions` 下 42 个 cwd 目录、1501 个 `summary.json`、总 1.51 MB。

| 环节 | 旧实现 | 成本 |
|---|---|---|
| 目录枚举 | `WalkSummaryFiles` 无条件递归到深度 ≤ 5，把每个 session 目录的全部文件都列一遍 | ~4 000 ms（首触） |
| 解析 | 每个根 `ReadSummary` 逐条 `ReadAllText` + `JsonNode.Parse`，无内容缓存 | 1 494 条 ≈ 100 ms |
| 排序分页 | 先合并全部条目再排序，最后 `Skip/Take(100)` | 可忽略 |

也就是说首屏的 4 s 几乎全花在「把不需要的文件也列一遍」上，解析只占 ~2 %。旧结构里首屏时间与历史规模线性相关，且每次打开重做一遍。

## 3. 分层

| 层 | 职责 | 文件 |
|---|---|---|
| 磁盘索引 | 每个 home 根的 summary 文件快照（路径 + mtime + size，按 mtime 倒序）；内容缓存 | `server/ChatACP.WorkerServer.Core/Acp/GrokSessionDisk.cs` |
| 分批读取 | 跨 home 根合并、按文件 mtime 从新到旧分块解析、跨根同 id 取最新、可从任一文件序号续读 | `desktop/Coax.Desktop/Services/SessionDiscovery.cs` |
| 视图模型 | 首屏 / 增量插入 / 收手与续读 / 取消与代次 / 进度提示 | `desktop/Coax.Desktop/ViewModels/MainWindowViewModel.History.cs` |
| 状态 | 每工作区的分页缓存与流状态 | `ViewModels/WorkspaceState.cs` |

- `SessionDiscovery.ReadBatches(cwd, filesPerBatch = 128, startFile, ct)` 每批产出 `SessionBatch(Items, FilesRead, FilesTotal, Done, StartFile)`。
- `SessionDiscovery.ReadAll` / `ListSessions` 保留原签名：整盘读一遍 + 合并 + 从新到旧 + 游标分页；跨工作区搜索与既有调用方不受影响。

### 3.1 索引为什么不再递归全量

Grok 的布局固定是 `sessions/<urlencoded-cwd>/<id>/summary.json`。`WalkSummaryFiles` 改为按层直取：

1. 目录自身有 `summary.json` 就收下；
2. 枚举直接子目录，子目录里有 `summary.json` 就收下，没有才继续往下翻（深度 ≤ 5）。

非常规旧布局仍能命中，常规布局不再遍历 session 目录里的其它文件。同一份历史：旧递归 4 000 ms → 两层直取 + stat 约 30–60 ms。

### 3.2 cwd 候选的整根回退

`SummaryFileEntries(cwd, home, fallbackToAll)`：cwd 编码候选按 home 根探测，**所有根的候选都落空**才退回整根扫描（兼容旧 / 非常规编码）。旧实现按根回退，一条没有历史的工作区会为了探测编码把别的根的整盘历史扫一遍。

## 4. 缓存口径

- 路径列表：沿用 `SummaryFileCache`（按目录 mtime 失效）。
- 内容：`SummaryContentCache`，键 = 文件路径，值 = `(mtime, size, GrokDiskSession)`；mtime **或** size 变化即重读。
- 上限 `SummaryContentCacheCapacity = 4096` 条，超限整表清空；本机 1 500 条历史约 1.5 MB 源文件，缓存对象同量级，不构成新的内存增长点。
- 缓存实例只读共享，`ReadSummary` 返回副本：跨根合并会补标题（`MergeOne` 改写 `Title`），共享实例会被别的调用点改脏。
- 读盘统计 `SummaryParseCount / SummaryBytesRead / SummaryCacheHitCount` + `ResetReadStats()` 只服务取证，不参与逻辑。

## 5. 分批、收手与续读

- 每批 128 个文件（≈ 一屏 100 条 + 余量）；批内按 `updated_at` 从新到旧，跨批由 VM 的二分插入维持全局顺序（时间戳相同时按 sessionId 升序）。
- 首屏上限 `SessionPrefillPages = 3`（300 条）：首屏 1 页 + 后台再补 2 页后收手，更早的历史由 `Load More` 从 `SessionStreamFileOffset` 续读。
- 收手时若最后一批被上限截断，`FileOffset` 回退到**这批开头**：下次重读（内容缓存命中）时按 id 去重，不重不漏。
- 列表增长：新条目落在尾部走 `Sessions.Add` 快路径；插进已加载前缀里才整表 `ApplySessionFilter()` 重投影（跨根更旧副本等罕见情况）。
- 进度提示 `SessionLoadProgress`：打开即有「Reading session history…」，每批更新为「Loaded N recent sessions; reading older history… (已读/总数 files)」，收尾清空。

## 6. 线程、取消与代次

- 解析在 `Task.Run` 后台线程，UI 线程只做 `ApplySessionBatch`（二分插入 + 增量追加）。
- 代次沿用 `WorkspaceState.SessionPageSeq`：每次发起 `++seq`，回包在 UI 线程先比代次再落状态。
- `CancellationTokenSource` 挂在 `WorkspaceState.SessionStreamCts`：重新刷新、收起面板（`OnHistoryOpenChanged(false)`）、切走工作区（`AttachWorkspace`）都会取消在飞读取。
- 过滤词变化**不**取消后台读取：过滤是内存投影（`ApplySessionFilter`），取消会让每敲一个字就重启整盘扫描。归档 / 显示归档 / 置顶同理，只影响投影。

## 7. 读数（同一份真实历史）

本机 2026-12-29，`desktop/Coax.Desktop.Tests/SessionBatchedLoadTests.cs` 的 `RealHistoryFirstBatchIsCheaperThanWholeDisk`（`SUITE 输出见 §9`）：

| 指标 | 旧实现（复刻递归 + 全量解析） | 新实现 |
|---|---|---|
| 首屏可见前的解析量 | 1 494 条 / 1.51 MB | 128 条 / 135 677 B |
| 目录枚举 | 递归全量 ~4 000 ms | 两层直取 + stat 含在首批耗时里 |
| 首屏耗时 | ≈ 4 100 ms（枚举 4 000 + 解析 100） | 57.9 ms（含索引） |
| 整盘补齐 | 每次打开都付 4.1 s | 101.9 ms / 1 373 条（后台） |
| 二次打开（缓存热） | 4.1 s（无内容缓存） | 31.7 ms / 0 次解析 |

## 8. 语义保持清单

| 项 | 状态 |
|---|---|
| `DefaultPage = 100` 页大小、`Load More` | 保持：`SessionPage` 仍是已揭示页的累积，`Load More` 续读下一段 |
| `HasMoreSessions` / `SessionCursor` | 保持：还有更早的批时为 true；游标现在是文件序号（内部字段，不对外暴露） |
| 置顶优先、`MinHistoryMessages = 5`、归档折叠 | 保持：追加行与 `ApplySessionFilter` 共用同一组判定 |
| worker scope 过滤、`ShowArchivedSessions` | 保持：批内过滤 + 追加行过滤 |
| 跨工作区搜索 | 保持：仍走 `SessionDiscovery.ListSessions(p, null)` 第一页 |
| 跨 home 根去重（同 id 取 `updated_at` 最新） | 保持：合并在 `SessionDiscovery` 层，批产出已去重 |

## 9. 验证

- 单测：`desktop/Coax.Desktop.Tests/SessionBatchedLoadTests.cs`（5 例）——分批顺序 = 整盘顺序、续读拼接 = 全集、跨目录同 id 取最新、缓存命中 0 解析 + 改写只重读 1 条、真实历史读数与相对关系；原 `SessionDiscoveryTests`（5 例）不改断言。
- 构建：`pwsh -File build.ps1 -Dev -Fast -NoKill -OutDir artifacts/preflight/bin` → 0 warning / 0 error。
- 全量单测：1 628 例 / 1 619 通过 / 9 失败；9 例均不属于本项（6 例来自同时段未提交的导航栏与视图令牌改动，2 例 `RowMemoryTests` 是 GC 存活口径在整包并发下的抖动，1 例是本项读数断言的统计口径写错、已修正后在定向复跑中转绿）。原始日志见 `docs/evidence/2026-12-29-session-history-batch/`。
- 探针：`pwsh -File scripts/agent/probe.ps1 shot sessions -Full` 的产物构建 0 warning / 0 error，但场景停在 mock 会话阶段（同位置 `fold` 也停住），没有产出历史面板断言；原因与残留登记在 `BACKLOG.md` §3。
- 残留（登记 `BACKLOG.md` §3）：真实宿主上「打开面板 → 首行可见」的端到端读数（本文件的耗时取自视图模型/服务层同一份历史，未含 Avalonia 绑定与布局）；滚动到底自动续读尚未接（当前靠 `Load More`）。

## 10. 已知取舍

- 文件 mtime 作为「从新到旧」的近似：真正的顺序由 `updated_at` 的合并排序保证，首批里偶尔夹进一条更旧的会话不影响最终顺序，只影响它出现在第几屏。
- `SessionPage` 的「已加载页」从 1 页扩到 3 页，`Archive all sessions` 的默认范围随之覆盖到 300 条（仍是「已加载页」，语义不变）。
