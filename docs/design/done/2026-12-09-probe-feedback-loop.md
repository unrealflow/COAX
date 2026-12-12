# 探针反馈环提速：把「小功能改动」的验证压到 30 秒级

> 状态：已完成部分已验收并归档（2026-12-10）。P0-1 / P0-2 / P1-4 / P1-5 已落地；剩余 P0-3
> headless 布局 / 滚动断言与「单次探针 ≤ 40 s」已拆到 `deprecated/2026-12-10-probe-headless-assertions.md`。
> 用户 2026-12-09 决定：`agent.md` 默认不跑探针与 Spike，探针只在验收取证或改动落在覆盖点时显式运行。
> 范围：只覆盖能直接缩短 COAX 迭代耗时的改动；每条都附本轮实际读到的代码位置。

## 1. 现状：时间花在哪里

| 环节 | 现状 | 依据 |
|---|---|---|
| 探针把「断言」和「取证」绑死 | fold 探针有 33 处 `CaptureAsync`，每处 = 一张整窗 PNG + 可视树转储 + 样式转储，全部压在 UI 线程 | `FoldProbe.cs:1172-1182`；`ShotAsync` 自述 1440x900 约 1 s（`MainWindow.axaml.cs:5263-5276`）；树上限 12000 行（`:5344`）；样式上限 6000 行（`:5554`） |
| 采样等待固定 | 16 次 `ClickHeaderMeasuredAsync`，每次固定 30 拍 × 30 ms ≈ 0.9 s；`SettleAsync` 每拍 350 ms | `FoldProbe.cs:1664-1678`、`:2408-2412` |
| 等待叠加 | 调用方常给 `-ShotWait`（`run.ps1` 默认 0 不传，`Program.cs:77` 默认 3 s），而探针内部已自同步：等 `!IsBusy` 最多 90 s、等 `probe_tail` 落地最多 60 s | `FoldProbe.cs:77-85,116-123`；`MainWindow.axaml.cs:782` |
| 结论没有机器可读出口 | 断言只以 `ok=True/False` 写进 `70-fold.probe.txt`；进程退出码与断言无关，全仓只有参数错误时设 `ExitCode=2` | `FoldProbe.cs:1706-1718`；`Program.cs:278` |
| 没有布局/滚动级快速断言 | `Coax.Spike` 是纯控制台（无 AppBuilder），`FoldScenario` 只做文本折叠对拍，滚动与锚定只能启整应用 | `Coax.Spike/Program.cs`；`Coax.Spike/FoldScenario.cs` |
| 探针与用户实例争产物 | `build.ps1` 无 `-OutDir`，`run.ps1` 只能在 package 与 `-Dev` 之间选；产物被锁时默认结束占用实例 | `build.ps1:24-45,232-257`；`run.ps1:51-53` |
| 没有统一入口 | `scripts/` 下只有 `automation/primary-output.ps1`，每次现拼命令行 | 目录实测 |

## 2. 目标

- 单次假设验证探针 ≤ 40 s。
- 一条命令得到结论：退出码 + 机器可读汇总。
- 布局/滚动回归有一条不启整应用的快速断言（5–10 s）。
- 探针与用户正在用的实例不再争产物。

## 3. 任务

### P0-1 快探针开关（`COAX_PROBE_FAST=1`）

- `CaptureAsync` 在快模式下只追加行清单与读数，跳过 `ShotAsync` / `DumpTreeAsync` / `DumpStylesAsync`。
- `00-main` 的 PNG / tree / styles / tokens 一并跳过（`MainWindow.axaml.cs:789-792`）。
- 探针环境变量存在时不再叠加调用方的固定 `-ShotWait`，保留探针内部自同步。
- 收尾写 `*.probe.json`（每条断言的 `stage` / `ok` / 关键读数），并把 `ok` 汇总成退出码：0 全绿、1 有红、2 探针未跑完。
- 约束：30 拍采样是判据的一部分，快模式只砍截图与转储，不砍采样；快模式产物**不作为验收证据**，验收仍跑一次全量取证（`agent.md` §5）。
- 验收：同一场景快/慢两档各跑一次，读数字段一致（截图相关字段除外），快档 ≤ 40 s。
- 预估：半天。

### P0-2 `scripts/agent/probe.ps1` 统一入口

- 子命令 `build / shot / assert / logs / ps`；`assert` 读 `*.probe.json` 并以退出码收口，输出 JSON。
- 验收：`probe.ps1 assert fold` 在有红项时返回非 0，且 JSON 列出红项。
- 预估：半天。

### P0-3 Headless 布局/滚动断言（先做可行性）

- 已核实的前提：本机 NuGet 缓存有 `avalonia.headless 12.1.4`，与 `Coax.Desktop` 的 Avalonia 12.1.4 同版本；`Coax.Spike` 已 `ProjectReference` 桌面工程。仓库当前没有任何 headless 设施。
- 包只加在 `Coax.Spike`：`Coax.Desktop` 开了 `RestorePackagesWithLockFile`，改它的锁文件会牵动发布面。
- 内容：headless `AppBuilder` + 真实 `MainWindow`，喂脚本化 updates 流，逐帧断言 `ScrollViewer.Offset` / `Extent` / 锚点行顶位移 / 折叠后位置。
- 边界：headless 无真实窗口与 DPI，绝对像素值不与 `--shot` 证据对比，只比相对位移与不变量；`agent.md` §5 的真实宿主验收不变。
- 第一步只做可行性：headless 能否渲染出非空布局树、模板与主题资源能否正常加载。`MainWindow` 依赖 `Program.ShotDirectory` 等静态入口，需要桩。不通过就停在 P2，不铺开。
- 验收：同一滚动场景 headless 与整应用探针的位移结论一致，单场景 5–10 s。
- 预估：可行性 半天；铺开 1–2 天。

### P1-4 影子输出目录

- `build.ps1` 加 `-OutDir`（新增变体指纹与 stamp，`build.ps1:76-83`），`run.ps1` 加对应 exe 选择；探针默认走影子产物。
- 验收：用户实例在跑时，探针构建与运行不再出现 `STOPPED` / `BUILD-BLOCKED`。
- 预估：半天。

### P1-5 `agent.md` §5 增补验证预算

- 每个假设最多 3 次整应用探针；相关微调合并为一次；全量取证只在收尾或提交前跑一次。
- 开工先写 5 行契约：目标、非目标、验收证据、允许放宽项、时间盒。
- 查文件优先 grep 定位后一次读取，不逐文件用 shell 读。
- 预估：1 小时内（纯文档）。

## 4. 落地顺序

P0-1 → P0-2 → P1-5 → P0-3 可行性 → P1-4。

## 5. 度量

- 单次探针墙钟：从 `probe.ps1` 启动到退出码返回。
- 阶段拆分：复用现成打标 `Program.ShotStage` 与长帧记录（`MainWindow.axaml.cs:744-766,5267,5346,5556`），不新增埋点即可拆出截图 / 转储 / 采样各占多少。
- 全流程：编译 + 探针次数 + 工具调用数 + 上下文压缩次数。目标 20–40 min、工具调用 < 200、0–1 次压缩。
- 对照场景固定用 12-09 的「思考结束回滚」（`done/2026-12-09-thought-end-scroll-jank.md`），不换场景。

## 6. 落地记录（2026-12-09）

| 任务 | 状态 | 落点 |
|---|---|---|
| P0-1 快探针档位 | 已落地（快 / 慢对照未跑） | `Services/ProbeSummary.cs`；`FoldProbe` 的 `CaptureAsync` 与 `MainWindow.axaml.cs` 的 `00-main` 在 `COAX_PROBE_FAST=1` 时跳过整窗图 / 布局树 / 样式 / 令牌；探针环境变量存在时不再叠加 `--shot-wait` |
| P0-1 机器可读结论 | 已落地 | 同上；扫描 `*.probe.txt` 写 `probe.json`，退出码 0 全绿 / 1 有红 / 2 未跑完，`PROBE-FAIL` 逐条打印红项 |
| P0-2 统一入口 | 已落地 | `scripts/agent/probe.ps1`：`build / shot / assert / logs / ps`，`shot` 默认快档、`-Full` 全量 |
| P1-4 影子产物 | 已落地 | `build.ps1 -OutDir`（隐含 `-Fast`，独立变体指纹与 stamp）与 `run.ps1 -OutDir`；探针默认落 `artifacts\probe\bin` |
| P1-5 验证预算 | 已落地 | `agent.md` §5.1；用户在 §0 / §7 补充了确认门禁与「默认都不跑」的纪律 |
| P0-3 headless 断言 | 未开始 | 先做可行性；目标单场景 5–10 s |
| 40 s 目标 | 未达成 | 见 §6.1 |

### 6.1 实测（fold 场景，快档）

- 整场约 140 s：启动 + mock 回合约 12 s，探针体内约 122 s。
- 33 处 `CaptureAsync` 的截图 / 转储合计约 33 s 已省掉（整窗图约 1 s / 张）。
- 大头：`SettleAsync`（56 处，350 ms）、`ScrollToAsync` / `RealizeRowAsync` 的固定等待与虚拟化行实现轮询
  （40 × 140 ms 上限）、17 处 `ClickHeaderMeasuredAsync`（30 拍 × 30 ms）。
- 试过把探针等待按 1/2 缩放：整场 76 s，但 `thought.end` 的测量窗口随之变短，出现 8 条假红，已整体撤回；
  1/4 缩放为 55 s、6 条假红。缩放的边界是 `thought.end` 依赖动画帧窗口与延迟重建落定。
- 快 / 慢两档对照未跑：用户 2026-12-09 决定停止优化，`-Full` 保留为验收时的全量路径。

### 6.2 若重启该目标

1. P0-3 headless：不启整应用，把「折叠 / 滚动不变量」压到 5–10 s，这是不牺牲测量窗口的唯一路径。
2. 场景子集：给折叠探针加 section 选择（如 `COAX_PROBE_SECTIONS=fold,end`），单次只跑当前假设覆盖的段。
3. 固定等待与轮询预算逐项复核（`SettleAsync`、`RealizeRowAsync`），以假红为门槛，不按比例硬压。
