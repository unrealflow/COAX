> 状态：已完成。首屏历史窗口从 12 行改为 ChatACP 的 400 行 + 倒数第 3 个用户回合保护，翻页改为固定 +400，按钮带未显示条数；内存与回放收尾已实测。

# 会话流历史窗口对齐 ChatACP

## 1. 目标与参考

ChatACP 的渲染窗口由 `webview-ui/src/lib/historyWindow.ts` 定义：

- `HISTORY_WINDOW_KEEP = 400`：尾部保留量。
- `HISTORY_WINDOW_USER_TURNS = 3`：倒数第 3 个用户消息及其之后整段不裁；
  `keepFrom = min(anchor, len - budget)`，anchor 找不到时退回 `len - budget`。
- `HISTORY_REVEAL_STEP = 400`：每次「显示更早」把冻结的窗口头前移 400 条。
- 窗口只在用户输入 / 回放提交时重算，agent 流式更新期间冻结
  （`chat/chatStore.ts:605-609`、`:769-772`、`:898-901`）。
- 按钮文案在 `chat/components/Transcript.tsx:1729-1741`：
  `显示更早的 {min(400, hidden)} 条`，未显示总数大于步长时追加 `（共 {hidden} 条未显示）`。

Coax 原先的 `RowWindow` 是「尾部保留多少行」，首屏 12、用户输入时收回、
「加载更早」每次翻倍。单位与 ChatACP 不同，长会话一打开就只剩十几行。

## 2. 实现

窗口状态改为绝对下标 `SessionRuntime.RowWindowStart`（`SessionRuntime.cs:251`）：

- `0`：从保留的最早一行显示；`-1`：回放收尾哨兵，由视图重建时重算。
- 数据层从头部裁行时同步左移（`SessionRuntime.cs:155`），避免重建多跳一行。

首屏规则 `MainWindowViewModel.ComputeWindowStart`（`:3970`）：

- 尾部预算 400 行（`SessionRuntime.HistoryWindowKeep`，`:238`）。
- 从尾部向前数第 3 个 `UserRow` 作为 anchor；起点取 `min(anchor, len - 400)`，
  anchor 与尾部预算重合时显示更多，不会切在半截回合。
- 仅在两处重算：历史回放收尾（`SessionController.FinishReplay` 置 `-1`，`:618`；
  `RebuildDisplay` 重算，`:4516`）和用户输入（`OnRowsChanged`，`:4081`）。
- 流式更新期间窗口头不动；数据层超过 400 行时由裁行推动窗口头。

翻页 `LoadEarlier`（`:4570`）：

- `from = max(0, start - 400)`，只补窗口头到当前起点之间尚未进入渲染窗口的行；
- 补完统一 `NormalizeDisplayRuns` + `CollapseTruncation(fullScan: true)`，
  跨边界合并同一条工具 run。

按钮（`MainWindow.axaml:516`）：

- `Content="{Binding LoadEarlierText}"`，`ToolTip.Tip="{Binding LoadEarlierTip}"`。
- `HiddenEarlierCount` 直接取 `RowWindowStart`，与 ChatACP 的 `hiddenCount` 同语义；
  文案在 `MainWindowViewModel.cs:3941`，步长取 `min(400, hidden)`。

数据层仍保持 `MaxRows = 400` / `MaxRowCharsTotal = 1.2M`。默认配置下首屏窗口覆盖
全部保留行，按钮不出现；`COAX_AB_ROW_WINDOW=4..400` 可把窗口调小做 A/B，
按钮与固定步长在该配置下生效。超过 400 行的旧行仍在数据层丢弃，
「显示更早」只能展开仍在 `Rows` 里的行；源码里原先「从磁盘重载」的注释已改正。

顺带补齐数据层裁行时的两个漏洞：

- `SessionRuntime.RemoveFromDisplay` 现在也会从 `TruncationRow` 里摘成员（`:163`）；
- `TruncationRow.Remove` 同步从展开标签的 `_runItems` 退订（`Rows.cs:1641`）。

## 3. 验证

### 3.1 行为探针（mock，3000 轮 = 6000 条更新，数据层保留 400 行）

默认 400（`docs/evidence/2026-12-07-history-window/66-visual-400.probe.txt`）：

```
[V2.5] opened rows=400 shown=400 earlier=False hidden=0 label='显示更早的消息' start=0 first=0
[V2.5] earlier1 rows=400 shown=400 earlier=False hidden=0 ...
```

`COAX_AB_ROW_WINDOW=24`（`66-visual-24.probe.txt`）：

```
[V2.5] opened rows=400 shown=24 earlier=True hidden=376 label='显示更早的 376 条' start=376 first=376
[V2.5] earlier1 rows=400 shown=400 earlier=False hidden=0 label='显示更早的消息' start=0 first=0
```

`--load-session` 回放收尾（`82-replay-tail-24.probe.txt`）：

```
replay.finished rows=24 thoughts=0 ...   // DisplayRows = 24，窗口头 376
```

### 3.2 内存（mock 长历史，40 s，200 ms 采样，2 轮/配置）

| 配置 | pwsp 峰值 | pwsp p95 | private 峰值 | private p95 |
|---|---:|---:|---:|---:|
| 400-a | 248 | 244 | 342.5 | 338.6 |
| 400-b | 252 | 245 | 345.4 | 338.7 |
| 12-a | 250 | 236 | 344.0 | 332.0 |
| 12-b | 248 | 238 | 342.4 | 333.8 |

峰值差在噪声内；400 行窗口的 p95 比 12 行高 7–9 MB。回放收尾重建窗口耗时：
400 行 9.0 / 9.7 ms，12 行 10.7 / 9.6 ms（`replay.window` / `replay.finish.build` trace）。
样本与完整 trace 见 `docs/evidence/2026-12-07-history-window/win*.csv|txt`。

## 4. 未验证与限制

- 倒数第 3 个用户回合保护没有构造「anchor 早于尾部 400 行」的真实用例；
  代码逐行对应 ChatACP 的 anchor 计算，A/B 24 行窗口只验证了预算分支。
- 内存样本是 mock 文本历史（每轮 user + agent 各一行），没有工具行；
  真实工具密集会话的 400 行容器/样式内存未量测。
- 多驻留会话的聚合内存未量测：后台会话的 `DisplayRows` 现在也保留全部 400 行引用
  （行对象与 `Rows` 共享，新增的是分组容器）。
- 数据层不回读磁盘：超过 400 行的旧行不可恢复，默认配置下按钮不会出现。
  3 回合保护作用于渲染窗口；数据层的 400 行硬上限仍可能从半截回合开始，
  要彻底消除需要改数据层保留策略（本次未动）。
- 隐藏桌面 WARP 软件渲染；真机 GPU 未量测。
