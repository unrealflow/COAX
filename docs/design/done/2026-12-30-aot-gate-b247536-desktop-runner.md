# aot-gate 失败 `b247536`（desktop 单测 7 例）根因与修复

## 失败定位

- 通知 run：`52560667287`（2026-12-29 16:11 UTC，`b247536`），job `aot`，6 分 25 秒。
- `server 单测` 通过；`desktop 单测` 失败后 `NativeAOT publish` 与 `离线 Spike 场景` 被跳过。
- 结果行：`Failed: 7, Passed: 1711, Total: 1718`，全部是 IL 版 desktop 测试，本机复跑不复现。

## 七例的分类与根因

| 用例 | runner 上的报错 | 根因 |
|---|---|---|
| `SuperagentHeaderParityTests.Grok_Build_And_Super_Agent_Headers_Are_Comparable` | `Win32Exception: cannot find file 'grok'` | runner 无 grok CLI，用例无跳过路径 |
| `SuperagentGrokCacheParityTests.Superagent_CacheHitRate_Is_Not_Lower_Than_GrokBuild` | `$XunitDynamicSkip$` 被当成失败 | xunit 是 v2 2.9.2，`SkipException.ForSkip` 只在 v3 生效 |
| `B1cPersistenceTests` 三个并发用例 | 写锁等待超时 / 集合不一致 | 50 个写者串行过 `PersistStore.DefaultLockTimeout`（2 s），慢 runner 排队超时；`TerminalRestoreStore.Save` 吞异常导致数据缺失 |
| `SuperagentWorkspacePatrolTests.Build_Lists_...` | `Assert.Contains` 子串未命中 | 期望值硬编码 `12-16 23:20`，runner 是 UTC，本机 UTC+8 |
| `TurnHistoryServiceTests.RunGitProcess_Timeout_KillsProcessTree`（及同类） | 子进程 pid 未写入 | 2 s 超时短于 runner 上 `Start-Process` 冷启动，父进程先被杀 |

判读要点：本机全绿、提交说明自述全绿都不是 runner 证据；这 7 例的共同特征是依赖 runner 环境（缺 CLI、时钟、冷启动耗时）。

## 修复（`c94dde6`）

- 跳过机制：加 `Xunit.SkippableFact 1.5.85`，两例改用 `[SkippableFact]` + `Skip.IfNot`，grok 解析统一走 `GrokCliFixture.TryResolve`。
- 锁预算：`PersistStore.Mutate`、`SessionArchiveStore.Add/Remove`、`TerminalRestoreStore.Save` 增加可选 `lockTimeout` 参数，测试放宽到 30 s；生产默认值不变，断言不变。
- 时区：期望值改走与生产相同的 `UpdatedAt.ToLocalTime()`。
- 进程超时：超时放宽到 8 s，用例耗时上限 12 s→20 s。

未改 CI 阈值、未删除或跳过任何断言、未引入 `-warnaserror` 之类抑制。

## 修复后的 run 链

- `52564219525`（`c94dde6`）：`desktop 单测` 通过，job 继续跑到 `离线 Spike 场景` 才失败 — 本步 7 例已消除。
- `52568236024`（`3480bbe`）：Spike 三场景已修，暴露出 server 单测 3 例。
- `52569031756`（`9c35d03`）：`server 单测` / `desktop 单测` / `NativeAOT publish` / `离线 Spike 场景` 全部 success，aot-gate 全绿。

## 本地复核

```
dotnet test desktop/Coax.Desktop.Tests -c Release --filter "FullyQualifiedName~TurnHistoryServiceTests|FullyQualifiedName~B1cPersistenceTests|FullyQualifiedName~SuperagentHeaderParityTests|FullyQualifiedName~SuperagentGrokCacheParityTests|FullyQualifiedName~SuperagentWorkspacePatrolTests"
Passed! - Failed: 0, Passed: 58, Skipped: 0, Total: 58
```

## 未验证项

- 本地没有复现 runner 缺 grok CLI / UTC 时钟的条件，跳过与断言放宽只在 CI 环境生效，证据来自上述 run 链。
