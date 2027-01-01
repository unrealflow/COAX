# compaction 探针稳定性修复（2027-01-01）

## 根因

复验命令 `probe.ps1 shot compaction -NoBuild -Full -Dir artifacts\probe\compaction-verify` 在真实 dev1 压缩会话
`01a2d1ae-37a6-7630-8390-39ac20992e54` 上出现 `compact.assert.replay fail applied=289 cards=1 (expected 2)`。

- 隔离副本沿用了真实样本的 `sessionId`。`GrokTranscriptLog.Open` 经 `SessionDiscovery.FindSessionDirectory` 搜索时，
  会同时包含隔离 home 与真实 `~/.grok`；选择规则是取 `updates.jsonl` / `summary.json` 最新的目录。
  复验时该 dev1 会话仍在追加写入，真实目录持续更新，回放读到的是真实会话（随后已到 939 行、没有夹具追加的第二次压缩），
  而不是隔离副本（934 行、含第二次 `auto_compact_completed`），因此只渲染出 1 张 `CompactionRow`。
- 这是探针样本隔离与发现逻辑的问题：用旧探针显式指向 934 行失败快照副本回放时，产品链路得到
  `applied=294 cards=2 firstAt=407 lastAt=451/453`，产品解析、配对和尾部窗口均正常。
- 重写过程中另发现一处探针状态残留：连续两次回放之间只清了 `Rows`，没有清 `ToolRows` 与 runtime 重置状态；
  确定性夹具两轮工具 ID 相同，第二次回放的 `UpsertTool` 命中已从 `Rows` 摘除的旧工具行，导致卡后无 `ToolRow`。

## 修改

只改 `desktop/Coax.Desktop/Views/MainWindow.CompactionProbe.cs`，未改产品回放/压缩实现：

- 隔离副本每次生成全新的 fixture `sessionId`（`Guid`），切断与真实同名会话的 `SessionDiscovery` 碰撞。
- 自动发现：
  - 跳过 30 秒内改写过 `updates.jsonl` 或 `summary.json` 的活跃写入会话，以及超过 64MB 的会话；
  - 只接受尾部窗口内恰好一对 `compaction_checkpoint` + `auto_compact_completed`、标记在完成之前、checkpoint 摘要非空的样本；
  - 要求完成事件之后不超过 `WindowLines / 2`（400 行）且不超过 `WindowBytes / 2`（1MB），且压缩后用户回合少于
    `HistoryProtectedTurns`（3），避免首个压缩事件被行预算/尾部窗口裁掉；
  - 候选按文件长度、再按 id 排序，逐个尝试。
- 一致性快照：最多 3 次重试读取完整 `updates.jsonl`，校验读取前后 `Length`/`LastWriteTimeUtc` 未变、末字节为换行、
  严格 UTF-8 合法；连同 `summary.json` 与 `compaction_checkpoints/*.json` 一起取出，写入隔离目录时把旧 `sessionId`
  统一替换成新 fixture id。
- 确定性回退：没有合适真实样本或拷贝瞬间发生变化时，在隔离目录生成固定长尾夹具：压缩前 80 对工具更新（超过 2MB
  尾部窗口的前置历史）、`auto_compact_started`、`compaction_checkpoint`、`auto_compact_completed`、压缩后 45 对工具更新，
  再追加回放夹具；不依赖真实会话写入状态。显式 `COAX_PROBE_COMPACTION_SESSION` 仍支持覆盖样本。
- 回归断言：`compact.assert.replay` 在同一断言内先后回放主样本与确定性长尾样本（覆盖压缩后仍有大量工具更新的场景），
  每次回放前重置 `SuppressReplay`、`Rows`、`ToolRows`、subagent 状态、行序号、展开/摘要状态与窗口钉住状态；
  `longTailOk=True` 才通过，探针断言总数保持 8 项。

## 验证

- 构建：
  - `pwsh -NoProfile -File build.ps1 -Dev -Fast`：`0 个警告`、`0 个错误`，`ELAPSED 15.9s`。
  - `pwsh -NoProfile -File scripts/agent/probe.ps1 build -Force`：探针影子构建 `0 个警告`、`0 个错误`。
- 两轮隔离 TEMP 全量探针（`scripts/agent/probe.ps1 shot compaction -NoBuild -Full`，每轮使用独立 TEMP）：
  - `artifacts\probe\compaction-final-1`：`probe.json` `total=8 passed=8 failed=0 elapsedMs=40954`；
    `compact.assert.replay pass applied=201 ... cards=2 pending=False firstAt=84 lastAt=134/136 ... toolAfter=True display=True | longTailOk=True longTail=(applied=201 ... cards=2 ... toolAfter=True display=True)`；
    fixture 回退 `source=deterministic-long-tail(01a2d09a...:pairs=0/0,01a2d19e...:active,01a08d90...:pairs=0/0,01a2c9ea...:pairs=0/0)`。
  - `artifacts\probe\compaction-final-2`：`probe.json` `total=8 passed=8 failed=0 elapsedMs=41121`；
    `compact.assert.replay pass applied=201 ... cards=2 pending=False firstAt=84 lastAt=134/136 ... toolAfter=True display=True | longTailOk=True longTail=(applied=256 ... cards=2 pending=False firstAt=83 lastAt=133/135 ... toolAfter=True display=True)`。
  - 两轮 `card-shape`/`expand`/`on-screen`/`truncation`/`notification` 均通过，摘要与顺序字段一致。
- 真实样本快照路径：用含单次压缩的 dev1 快照（930 行、7,887,089 字节，checkpoint + summary 齐全）作
  `COAX_PROBE_COMPACTION_SESSION` 覆盖样本，隔离 TEMP 跑 `artifacts\probe\compaction-final-override`：
  `total=8 passed=8 failed=0`，`source=override:01a2d1ae-37a6-7630-8390-39ac20992e54`，
  `compact.assert.replay pass applied=294 ... cards=2 firstAt=407 lastAt=451/453 ... firstLen=16832 ... toolAfter=True display=True | longTailOk=True`。

## 未验证项

- 未用真实 Grok CLI 再触发一次 `/compact`（避免消费额度）；live 与回放链路由既有断言和真实样本覆盖。
- 隔离夹具首次回放是否已生成 `updates.idx` 会使 `applied` 计数在 201/256 间变化（索引锚点对齐到 64 行步长），
  卡片、摘要、顺序与可见性断言两轮保持稳定；探针不对 `applied` 具体值做断言。
