# 压缩条目时序位置修复（2026-12-17）

> 需求：COAX 界面里的压缩条目（compaction / 压缩摘要 / compact summary）无视实际发生时间，始终渲染在列表末尾。
> 结论：两类根因叠加——会话载入时把 agent 重推的压缩事件当成新卡追加到末尾；渲染窗口的增量同步忽略
> 中段插入，把卡追到窗口末尾。另有 Super agent 压缩卡用绝对行号定位、恢复路径边界偏移一个回合。

## 1. 语义选择

压缩条目保留**真实时序位置 = 被压缩段的边界**：最后被压缩回合之后、第一个保留回合之前。
与 live 流在事件到达处落卡一致，也与磁盘档案里 `compaction_checkpoint` / `auto_compact_completed`
的行序一致；ChatACP 的 `compactionCard` 同样在事件到达点插入。置顶 / 独立区块没有任何产品依据。

## 2. 根因（修复前证据）

1. **载入会话时 agent 重推的压缩事件被追加到末尾。**
   agent 的 `session/load` 会重放整段历史，wire 抓包确认包含压缩事件
   （`auto_compact_started / compaction_checkpoint / auto_compact_completed`，本次样本 4 组，与 `session/update`
   交错）。磁盘档案已按真实时序回填了卡片，但 `ApplyCore` 的 `SuppressReplay` 过滤只含正文 / 工具 / 计划
   （`ViewModels/MainWindowViewModel.Session.cs:193-201`），压缩事件放行 → 每张卡再追加一次。
   实测 `-LoadSession 01a254ad-…` 的会话流末尾多出 `seq=182/183/184` 三张卡（窗口内只有 3 次压缩）。
2. **渲染窗口的增量同步忽略插入下标。**
   `OnRowsChanged` 的 `Add` 分支无条件 `AppendDisplayRow`（`ViewModels/SessionStream/SessionStreamViewModel.cs:289`），
   中段 `Rows.Insert`（Super agent 压缩卡）在 `DisplayRows` 里落成最后一行；全量集合与窗口顺序不一致。
3. **Super agent 压缩卡用绝对行号定位，跨压缩漂移。**
   `_turnRowStarts` 记录回合起始下标；压缩卡插入、行预算裁头后下标不再指向原行，第二次压缩会插错位置。
   恢复路径的边界判定用 `ToAt <= turn.At`（`Services/Superagent/SuperagentSession.cs:918-923`），
   会把卡插到被压缩段最后一个回合之前，刷新后比 live 提前一个回合。

## 3. 修复

| 位置 | 改动 |
|---|---|
| `ViewModels/SessionRuntime.cs:920` | 新增 `DropsDuringReplay(kind)`：正文 / 工具 / 计划 / 压缩事件的回放行整条丢弃 |
| `ViewModels/MainWindowViewModel.Session.cs:200` | `ApplyCore` 改用该判定；`SuppressReplay` 期间压缩事件不再插卡，也不再污染 `CompactionPairing` 的标记队列 |
| `ViewModels/SessionStream/SessionStreamViewModel.cs:295` | `Add` 且插入点不在尾部时按新集合 `RebuildDisplay`；窗口起点在被插入行之后时平移 `added.Count`，贴底时保留追底 |
| `Services/Superagent/SuperagentSession.cs:1030` | `ResolveCompactionInsertIndex`：按回合首行**对象**定位插入点，插入 / 裁头都不会漂移 |
| `Services/Superagent/SuperagentSession.cs:922` | 恢复路径改用 `ToAt < turn.At`，与 live 边界同口径 |

稳定回退：定位只依赖行对象引用与回合时间序（`ToAt` / `At` 为高精度 `DateTimeOffset`，同签名另有
`ThenBy(At)`）；没有更晚的保留回合 → 追加末尾；边界回合首行已被预算裁掉（其之前的行也都不在集合里）
→ 插到 0（当前最早保留行之前）。不使用秒级时间戳或会漂移的绝对下标。

## 4. 验证

- `dotnet test desktop/Coax.Desktop.Tests/Coax.Desktop.Tests.csproj -c Release`：657 通过 / 0 失败。
- 新增回归：
  - `SessionStreamViewModelTests.MidListInsert_KeepsModelOrderInDisplay`：插入前失败（卡在末尾），修复后通过。
  - `SuperagentCompactionTests.Consecutive_Compactions_Keep_Boundary_Order_After_Restart`：连续两次压缩 +
    重启后，两张卡分别停在第 4 / 第 5 问之前；改动前重启断言失败（卡片提前一个回合）。
  - `CompactionCardTests.ReplaySuppression_DropsCompactionEvents`：压缩事件在回放抑制名单内。
- 真实宿主取证（零额度 load，无模型调用）：
  `pwsh -File run.ps1 -Dev -Live -LoadSession 01a254ad-76b1-7a90-abd5-8e70e938a6a1 -Wire <dir> -Shot <dir> -ShotExit -Quiet -Wait -ExitAfter 40`
  - 修复前 `83-replay-top.probe.txt`：`rows=347`，末尾 `seq=181 agent` 之后跟着 `182/183/184 compaction`。
  - 修复后：`rows=344`，末尾为 `seq=163 agent`；压缩卡只存在于 `-171 / -46 / 149` 三个历史位置。
- wire 抓包：`wire-ui.ndjson` 里 `session/load` 之后有 4 组压缩事件（inbound 771 条中 12 条），
  证明 agent 重放确实包含压缩事件。

## 5. 未覆盖

- Super agent 的中段插入修复以单测覆盖渲染同步；未跑 `probe.ps1 shot superagent` 全量截图（压缩卡形态未改，只改插入点）。
- 「显示更早」翻页路径走 `SuppressRowEvents` + 整窗重建，不受本次改动影响。
