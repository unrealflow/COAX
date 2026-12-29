# aot-gate 失败 `3480bbe`（server 单测 3 例基线超时/冷却）根因与修复

## 失败定位

- 通知 run：`52568236024`（2026-12-29 16:51:49 UTC 触发，16:54:08 结束，`3480bbe`），job `aot`，2 分 19 秒。
- 失败步骤是第一个步骤 `server 单测`，退出码 1；`desktop 单测`、`NativeAOT publish`、`离线 Spike 场景` 均未执行。
- 结果行：`Failed: 3, Passed: 651, Skipped: 0, Total: 654, Duration: 1 m 18 s`。
- annotations：`.github#41 Process completed with exit code 1`；另一条 Node.js 20 deprecation 提示与本次失败无关。
- 三例及日志原始错误：

| 用例 | 日志错误 |
|---|---|
| `SkipsBinaryAndOversizedFiles` | `Baseline timed out (>1200ms)` |
| `BaselineReusesPreviousCommitWhenTreeUnchanged` | `Assert.True` 失败，Note=`cooldown`（测试第 95 行） |
| `CleanupAllTurnRefsThenNextTurnStaysCorrect` | `Assert.Equal() Failure: Values differ / Expected: 0 / Actual: 129`（测试第 595 行，`update-ref` 退出码） |

## 根因：一次基线超时 + 60 s 冷却的连锁

- `CaptureBaselineAsync` 的生产预算 `BaselineTimeoutMs = 1_200`（`desktop/Coax.Desktop/Services/TurnHistoryService.cs:46`），面向增量回合。
- runner 上测试 fixture 先 `git init` 再首次全量哈希（含 5 MB 文件），冷启动耗时超过 1.2 s，基线直接超时。
- 超时后进入 `BaselineCooldownMs = 60_000` 冷却；同一测试类后续用例在冷却窗口内 `Capture` 返回 Skipped，`Assert.True(..., second.Note)` 收到 `cooldown`。
- `CleanupAllTurnRefsThenNextTurnStaysCorrect` 的 `baseline.BaseCommit` 因此为空，`git update-ref <ref> ""` 以 129 退出，断言期望 0 失败。
- 三例是同一条链上的三个观察点，不是三个独立 bug；本机（暖缓存、无同跑负载）不复现。

## 修复（`9c35d03`）

- 在测试 fixture 里用既有测试缝把 `BaselineTimeoutOverrideMs` / `CleanupTimeoutOverrideMs` 放宽到 15 s。
- 测试缝定义在 `desktop/Coax.Desktop/Services/TurnHistoryService.cs:133` / `:149`（`internal`），server 测试工程链接该源文件使用。
- 生产 1.2 s 预算与 60 s 冷却未改，断言未改；AOT 体积闸门 160 MiB 未动，未删除或跳过任何用例，未加抑制开关。

## 修复后的 run 链

- `52568236024`（`3480bbe`，本条通知）：`server 单测` 3 例基线超时/冷却。
- `52569031756`（`9c35d03`）：`server 单测` / `desktop 单测` / `NativeAOT publish` / `离线 Spike 场景` 四步全部 success。
- `5ba4f0a`（文档提交）触发的 run 在 GitHub 侧排队，未用于判定。

## 本地复核

```
dotnet test server/ChatACP.WorkerServer.Tests -c Release
Passed!  - Failed:     0, Passed:   654, Skipped:     0, Total:   654, Duration: 40 s
```

## 未验证项

- 本机没有 runner 的冷启动条件（git 对象缓存已就绪、无同跑负载），超时链的判定依据是 run `52568236024` 的日志与 `52569031756` 的四步 success。
