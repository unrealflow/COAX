# aot-gate 失败 `c94dde6`（离线 Spike 三场景）根因与修复

## 失败定位

- 通知 run：`52564219525`（2026-12-29 16:30 UTC，`c94dde6`），job `aot`，8 分 36 秒。
- `server 单测`、`desktop 单测`、`NativeAOT publish` 依次通过；失败步骤是 `离线 Spike 场景（AOT 产物）`，
  退出码 1，脚本末行 `AOT spike failed: pressure, r2, terminal-vt`。
- 三条失败断言原文：
  - `[R6-PRESSURE-BACKLOG-BOUNDED] FAIL peak=8.5MB hard=8.0MB`
  - `[R8-DELIVERY-STATE] FAIL a='Pending (draft kept)' b='Inserted into composer' c='Inserted into composer' applied=False,True,True`
  - `terminal-vt` 场景无逐条输出（该场景断言只打印 `RESULT: FAIL`）。

## 为什么这次才暴露（根因不是环境偶发）

- 12-25 起 `离线 Spike 场景` 一直被前面的 `server 单测` / `desktop 单测` 挡住，从未真正执行；
  `c94dde6` 修好 desktop 单测后，本步骤第一次在 runner 上跑满 20 个场景，三处与生产实现脱节的断言同时现形。
- 三例都是确定性的口径差异（文案、策略开关、记账单位），与本机/runner 的时钟、负载无关；本地 IL 同样复现。

## 三例根因与修法（`3480bbe`）

| 场景 / 断言 | 根因 | 修法 |
|---|---|---|
| `r2` `R8-DELIVERY-STATE` | 场景断言仍是中文「待处理（草稿已保留）/ 已填入输入框」，生产 `AutomationPanelViewModel.StateText` 已英文化 | 断言改成 `Pending (draft kept)` / `Inserted into composer`，跟生产文案 |
| `terminal-vt`（OSC52 + 信任门禁） | B1-3 / S-10 起 `TerminalOscPolicy.ClipboardWriteEnabled` 恒为 false，场景仍断言 `clip == "coax-clip"`；信任门禁用例的 untrusted 根目录从未创建，门禁对不可解析根 fail-closed | 断言改为写入被策略拒绝；场景里先 `Directory.CreateDirectory` |
| `pressure` `R6-PRESSURE-BACKLOG-BOUNDED` | 预算单位混用：内存积压按 `EstimateBytes`（≈2.2 KB/条）记，溢出文件按编码行长度（≈1.1 KB/条）记；读回时同一事件从磁盘行转成内存对象，总量瞬间翻倍 → peak 8.5 MiB 越 8 MiB | 溢出侧也用 `EstimateBytes` 记预算（`_spillBudget`，读回时扣减），`TotalBytesLocked` / 背压 / 新增 `BacklogBytes` 同口径；场景改用锁内一次取齐的 `BacklogBytes` |

`pressure` 一例是产品代码记账 bug（`desktop/Coax.Desktop/Services/PendingUpdateQueue.cs`），修的是记账口径；
`PendingUpdateHardBytes = 8 MiB` 与体积闸门 160 MiB 均未改动，未删除或跳过任何断言，未引入抑制开关。

## 修复后的 run 链

- `52564219525`（`c94dde6`）：Spike 三场景失败（本条通知）。
- `52568236024`（`3480bbe`）：三场景已过，暴露出 `server 单测` 3 例基线超时/冷却。
- `52569031756`（`9c35d03`）：四步全部 success，aot-gate 全绿。

## 本地复核（HEAD `f104f6a`，IL 产物）

```
dotnet build desktop\Coax.Spike\Coax.Spike.csproj -c Release   → 0 Warning / 0 Error
Coax.Spike.exe pressure      → [R6-PRESSURE-BACKLOG-BOUNDED] PASS peak=8.0MB hard=8.0MB / RESULT: PASS
Coax.Spike.exe r2            → [R8-DELIVERY-STATE] PASS a='Pending (draft kept)' b='Inserted into composer' / RESULT: PASS
Coax.Spike.exe terminal-vt   → RESULT: PASS
```

## 未验证项

- 本轮本地复核跑的是 IL 产物；AOT 下的同一三例以 run `52569031756` 的 `离线 Spike 场景` success 为准。
