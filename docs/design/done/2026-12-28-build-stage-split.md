# build.ps1 / run.ps1 的 stage 与最终目录职责拆分（2026-12-28）

## 背景

`build.ps1` 原来默认直接发布到 `artifacts\win-x64`，并把该目录纳入产物占用检查。实例正在从该目录
运行时，一次完整构建会 `Stop-Process -Force` 结束宿主。2026-12-28 19:27 实测：COAX 内会话发起
`pwsh -File build.ps1`，运行实例 `pid=155448` 被结束，`crashes` 无新增转储，Windows `Application`
日志也没有崩溃记录。

预期分工：

- `build.ps1` 只解锁并编译到中间目录 `artifacts\win-x64-stage`。
- `run.ps1` 启动前解锁最终目录，把 stage 复制过去；stage 已有最新产物时不重编。

## 改动

| 文件 | 改动 |
|---|---|
| `build.ps1` | 合规包固定发 stage（`-Stage` 保留为兼容开关，`-StageDir` 只改 stage 位置）；解锁范围收敛为 stage 目录 + `Coax.MockAgent` + `-Dev` 时的 bin；删除 stage→最终目录复制与形态标记写入 |
| `run.ps1` | 新增 `Copy-StageToLaunch`：解锁最终目录、`Remove-Item` 后复制 stage、写 `.publish-form-win-x64.txt`；stage 新鲜时直接复制，缺失或过期才调 `build.ps1`；`-NoStage` 改为解锁最终目录后直接调 `publish.ps1` |
| `scripts/build/outputs-unlock.ps1` | 新增共享函数：`Test-OutputLocked` / `Stop-Instance` / `Wait-OutputsUnlocked` / `Unlock-Outputs` |

退出码：`run.ps1` 复制前被占用且 20 s 内未解锁时打印 `LAUNCH-BLOCKED` 并以 3 结束，与 `build.ps1` 一致。

## 实测（2026-12-28）

| 步骤 | 结果 |
|---|---|
| `build.ps1`（无实例） | stage exe 19:47:35；最终目录保持 19:28:18，形态标记未改；`ELAPSED 16.7s` |
| `run.ps1` | `STAGE-COPY` → `STARTED pid=129832`；launch exe 时间 = stage 19:47:35 |
| 实例运行中 `build.ps1 -Force` | stage 更新到 19:48:40；`pid=129832` 存活（核心回归） |
| 再次 `run.ps1` | `STOPPED pid=129832`（`UNLOCKED waited=0.3s`）→ `STAGE-COPY` → `STARTED pid=150172` |
| stage 未变再 `run.ps1` | 无 `STAGE-COPY`，直接启动（幂等） |

## 兼容与剩余

- `build.ps1 -Stage` 与默认等价；`-StageDir` 只换位置，不再触发复制。
- `run.ps1 -NoStage` 不读 stage，但仍由 `run.ps1` 解锁最终目录后调用 `publish.ps1`。
- 根目录两个脚本没有自动化测试覆盖，本次用真实构建与启动链路验收；CI 未调用它们。
- `probe.ps1` 的 `-Dev -Fast -OutDir` 影子构建只锁影子目录，与本次改动无关。
