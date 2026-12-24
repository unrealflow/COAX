# 会话身份与路由重构 TODO（2026-12-24）

> 状态：已完成（P0-1 ~ P0-4、P1-1、P1-2 已落地；P2-1 ~ P2-3 按原排期留在 `BACKLOG.md` §2.19 后续期）。
> 来源：2026-12-24 排查「从会话历史加载会话始终显示初始画面」时的根因与架构分析。
> 基线：`D:\SDK\COAX` 工作树（HEAD `1440278` 之后的会话流修复提交 + 本轮重构）。实施记录见 §8。
> 门禁：自动编译 / 自动跑测试 / 允许新增和修改测试均已获用户确认。

## 0. 合同（5 行）

- **目标**：把会话身份与按会话路由从「分散的可变字段 + 两层重复过滤 + 调用顺序约定」收敛为单一来源与显式契约，消除改一处波及无关路径的脆弱性。
- **非目标**：不改变会话流渲染、历史窗口策略、协议报文格式、UI 外观；不重写 `GrokSession` 连接层。
- **验收证据**：每项给出文件:行号落点；P0 项必须带回归测试（回退实现时测试转红）；`build.ps1 -Dev -Fast` 0 warning / 0 error；desktop 全量单测通过；必要时补 mock 探针。
- **允许放宽项**：纯内部重命名与机械搬移可合并为一次改动；`_renderTarget` 显式化的过渡期允许保留只读包装，但新增消费点不得再读它。
- **时间盒**：P0 分 2 批（各自独立可提交）；P1、P2 逐项评估后再排期，单批不超过 1 个工作日改动量。

## 1. 结论摘要

历史会话载入空屏的直接原因是**初始化顺序与按会话过滤的时序错位**：

1. `SessionController.LoadAsync` 先 `PrepareLoadState` 清空会话流，再去 `GrokTranscriptLog.Open` + `ReplayTranscriptAsync` 回放档案（`SessionController.cs:512-522`）。
2. 回放行经 `ISessionControllerHost.ApplyUpdate` → `MainWindowViewModel.Apply` → `AcceptsSession` 按 `sessionId` 路由（`MainWindowViewModel.Session.cs:183-185`、`:156-180`）。
3. 修复前 `runtime.LoadingSessionId` 在回放之后才写入，回放期间 `runtime.SessionId` 仍是复用连接上的旧会话 id，`AcceptsSession` 把目标会话的全部回放行判为外来会话并丢弃；`Rows` 为空但游标照常推进（`HiddenEarlierCount=256`），收尾后 `IsTranscriptEmpty` 为真，界面呈现空态。

本轮已做最小修复并加回归测试：

- `LoadAsync` 在 `PrepareLoadState` 后、读档案前写入 `runtime.LoadingSessionId = sessionId`（`SessionController.cs:512-516`）。
- `ReplayTranscriptAsync` 在调用方未登记身份时临时 adopt `log.SessionId`，`finally` 复位（`SessionController.cs:417-418`、`:490`）。
- `AcceptsSession` 在载入在飞期间只认目标 id 与 agent 刚返回的 live id（`MainWindowViewModel.Session.cs:159-167`）。
- `SessionStreamViewModel.ApplyEarlierPage` 的 scratch runtime 透传 `SessionId` / `LoadingSessionId`（`SessionStreamViewModel.cs:1663-1668`）。
- 回归测试：`TranscriptLoadSessionTests.cs` 两个用例（`:30-31`、`:94-95`）。

直接根因已消除，但暴露出以下结构性脆弱点，属于后续重构范围。

## 2. 现状问题清单（均带本会话证据）

| 编号 | 问题 | 证据 |
|---|---|---|
| I-1 | 会话身份分散在多个可变字段：`SessionRuntime.SessionId`、`SessionRuntime.LoadingSessionId`、`GrokSessionState.SessionId`、`GrokSessionState.LoadingSessionId`、`runtime.Session?.SessionId`，没有单一来源 | `SessionRuntime.cs:1528`、`:1540`；`GrokSessionState.cs:46`、`:49`；多处赋值见 `SessionController.cs:227-228`、`:315`、`:320`、`MainWindowViewModel.Session.cs:75`、`:79`、`:136`、`MainWindowViewModel.Send.cs:963`、`MainWindowViewModel.Agent.cs:1507` |
| I-2 | 两套按会话过滤重复且规则不同：网络层 `GrokSession.IsForeignSession`（放行 `_state.SessionId` / `_state.LoadingSessionId` / `MultiSession && KnowsSession`）与 VM 层 `AcceptsSession`（放行 `LoadingSessionId`、`Session?.SessionId`、未知 id 全放行）；两侧各自维护「载入在飞」语义 | `GrokSession.cs:835-842`；`MainWindowViewModel.Session.cs:156-180` |
| I-3 | 载入流程对调用顺序有隐式依赖：`PrepareLoadState` 清空内容却不写身份，身份写入必须早于回放消费点；`CreateAsync` 则在构造时同时写 `SessionId` 与 `LoadingSessionId`，两条路径契约不一致 | `SessionController.cs:512-522`（LoadAsync）、`:225-228`（CreateAsync）；`MainWindowViewModel.Session.cs:28-59`（PrepareLoadState） |
| I-4 | `PrepareLoadState` 清理范围不全：不重置身份字段，也不重置 `_compactionPairing` 等按会话/按流的派生状态；失败路径 `ApplyLoadFailedAsync` 只清 `LoadingSessionId`，旧 `SessionId` 保留 | `MainWindowViewModel.Session.cs:28-59`、`:128-149`（`:136`）；`_compactionPairing` 见 `MainWindowViewModel.cs:365`、`MainWindowViewModel.Session.cs:287`、`:603` |
| I-5 | 渲染目标靠可变字段 `_renderTarget` 隐式传递：`Apply` / `ApplyNotification` 在入口写字段、`ApplyCore` / `ApplyNotificationCore` 与 `RenderState`、`LiveUsageGate` 隐式读取，栈内状态可被间接访问 | `MainWindowViewModel.Session.cs:183-187`、`:331-335`；`MainWindowViewModel.cs:340`、`:887`、`:1304`；`MainWindowViewModel.Session.cs:286`、`:598` |
| I-6 | 多条直接注入路径绕过控制层，需要各自手工维护身份：`MemReplay` 直接 `Apply(update, runtime)`；`CompactionProbe` / 探针；`ApplyEarlierPage` 手工构造 scratch runtime 并逐字段复制身份；`Send.ApplyUpdate` 透传 | `MainWindowViewModel.MemReplay.cs:126`；`MainWindowViewModel.Send.cs:741`；`SessionStreamViewModel.cs:1663-1670`；`MainWindowViewModel.Session.cs:1326` |
| I-7 | 巨型 partial ViewModel：`MainWindowViewModel` 共 26 个 partial 文件、合计 19,240 行（`.cs` 2,999、`.Session.cs` 2,349、`.Agent.cs` 2,240、`.Overlays.cs` 1,938），会话路由、回放、压缩配对、发送、探针混在同一类；`ISessionControllerHost` 聚合五个窄接口给 `SessionController` 一个宽面 | 本会话统计 `ViewModels/MainWindowViewModel*.cs`；`SessionController.cs:1419-1420`；窄接口定义见 `Session/SessionHostContracts.cs` |
| I-8 | 多会话连接（worker）有另一套平行路由：`MultiSession=true` 时 `IsForeignSession` 改走 `KnowsSession`，网络层放行后由 `WorkerPool.Apply` 按 `update.SessionId` 自行落到 slot 条目，不经 VM `AcceptsSession`；主会话与 worker 的过滤语义无法共用同一原语 | `GrokSession.cs:156`、`:840`；`WorkerPool.cs:540`、`:1459-1461` |
| I-9 | `IsForeignSession` 位于 `InteractionResolved` 分支之前：若交互答复来自过滤判定为外部的会话，网络层直接丢弃，不会触发本地关卡片，存在跨订阅者卡片残留风险（上一轮分析记录，本轮未单独复测） | `GrokSession.cs:768-772`、`:775-782` |

## 3. 重构项

### P0-1 会话身份收敛为单一来源

- **目标**：`SessionRuntime` 上的会话身份由同一处读写，`LoadingSessionId` 变成路由层的显式状态，不再作为可由任意调用方随手写入的公有可写字段。
- **落点**：`SessionRuntime.cs:1528`、`:1540`；`SessionController.cs:225-228`、`:315`、`:320`、`:512-516`；`MainWindowViewModel.Session.cs:75-79`、`:136`；`MainWindowViewModel.Send.cs:963`；`MainWindowViewModel.Agent.cs:1507`。
- **方案要点**：
  - 引入不可变值对象（如 `SessionIdentity`：`LocalId`、`CurrentSessionId`、`LoadingSessionId`、`LiveSessionId`）或统一的封装方法（`BeginLoad(target)` / `CommitLoaded(liveId)` / `ClearLoading()` / `FailLoad()`），替换散落赋值。
  - 路由判定改为只读该对象；`SessionRuntime.SessionId` 若需兼容测试可留转发属性，但只允许封装内写。
- **风险**：波及新建、恢复、回收、跨工作区交接、Super 会话与大量测试替身；一次性替换面较大。
- **验收**：全量单测通过；新增针对 `BeginLoad` / `CommitLoaded` / `FailLoad` 的状态迁移单测；保留并强化 `TranscriptLoadSessionTests`（回退修复仍应失败）。

### P0-2 路由规则单点定义并统一语义

- **目标**：把「一条报文是否属于该会话」的判定收成一份可读、可单测的规则，网络层与 VM 层不再各自推导。
- **落点**：`GrokSession.cs:835-842`、`MainWindowViewModel.Session.cs:156-180`、`GrokSessionState.cs:46-49`、`WorkerPool.cs:1459-1461`。
- **方案要点**：
  - 抽出纯函数 / 静态判定（入参：报文 id、当前 id、在飞目标 id、live id、多会话已知集合），两层共用或由 VM 层直接依赖同一份规则说明。
  - 明确规则矩阵并写成测试表：空 id 放行；等于当前 / 在飞目标 / live id 放行；在飞期间旧 id 拦截；未知 id 仅在「当前尚无任何身份」时放行；`MultiSession` 走已知集合。
  - 顺带裁决 I-9：`InteractionResolved` 是否应在外来会话过滤之前先本地关卡片（需查 ChatACP 行为后定，未验证前按现状记录）。
- **风险**：规则变化可能影响子代理流隔离与 worker 后台会话收流；需要覆盖两侧现有测试。
- **验收**：判定规则表驱动单测（网络层 + VM 层同一矩阵）；现有 `B2aGrokSessionTests`、`TranscriptLoadSessionTests`、worker 相关用例全绿。

### P0-3 载入流程显式化与状态复位统一

- **目标**：`LoadAsync` / `ReplayTranscriptAsync` 显式接收目标 `sessionId`，不再依赖「调用方是否提前写了 `LoadingSessionId`」；进入与退出载入的所有状态在同一对入口复位。
- **落点**：`SessionController.cs:512-522`、`:411-492`；`MainWindowViewModel.Session.cs:28-59`、`:128-149`、`:75-79`；`MainWindowViewModel.Send.cs:960-965`。
- **方案要点**：
  - `ReplayTranscriptAsync(string targetSessionId, bool agentReplaysBody)`：内部用局部路由作用域替代 `adoptIdentity` 布尔分支，退出统一复位；`log.SessionId` 与目标不一致时显式处理（跳过或按目标走）。
  - `PrepareLoadState` 与失败 / 启动失败路径统一走 P0-1 的复位方法；评估并重置 `_compactionPairing` 等按流派生状态（先确认失败后重新载入是否会串旧 checkpoint 标记，未验证）。
  - `LoadAsync` 在入口处完成身份登记，删除「必须先写 LoadingSessionId」的顺序约定依赖。
- **风险**：并行载入（另一条会话正在回放）与免重放续会路径的行为边界；需保留并行载入的既有用例。
- **验收**：并行载入 / 单条载入 / 读尾失败回退 / 载入失败 / 启动失败五类路径单测；回放顺序错误时测试能直接捕获。

### P0-4 回归测试补齐（随 P0 各项落地）

- **目标**：把本轮靠手工构造真实 VM 才覆盖的路径固化为稳定测试。
- **测试点**：
  - `LoadAsync` 在 runtime 已带旧 `SessionId` 时应收音（已有：`TranscriptLoadSessionTests.cs:30-31`）。
  - `AcceptsSession` 规则矩阵（已有部分：`:94-95`；P0-2 扩成表驱动）。
  - `ApplyEarlierPage` scratch runtime 身份透传后，翻页内容在旧 `SessionId` 场景下仍能落到真实集合。
  - `ReplayTranscriptAsync` 独立调用（不经 `LoadAsync`）时的身份 adopt 与复位。
  - `MemReplay` / `ApplyUpdate` 直接注入路径的会话路由。
- **验收**：上述用例在回退对应实现时至少有一条转红（逐个手工回退验证，验证后恢复）。

### P1-1 渲染目标显式化，移除隐式 `_renderTarget`

- **目标**：`Apply` / `ApplyNotification` 把目标会话作为参数贯穿到 `ApplyCore` / `ApplyNotificationCore` 及其辅助方法，消除「入口写字段、深层读字段」的隐式状态。
- **落点**：`MainWindowViewModel.Session.cs:183-187`、`:331-335`、`:286`、`:598`；`MainWindowViewModel.cs:340`、`:887`、`:1304`。
- **方案要点**：
  - `ApplyCore(GrokUpdate update, SessionRuntime? target)`；压缩配对、计划应用、未读计数、页头投影等改为读取 `target` 参数。
  - `RenderState` 改为显式参数或由调用方传入；`IComposerHost.LiveUsageGate` 不再读 `_renderTarget`。
  - 过渡期可保留 `_renderTarget` 只读诊断属性，但禁止新增消费点。
- **风险**：`ApplyCore` 深度较大，遗漏某个隐式读取会把目标错落到活动会话（表现为后台会话内容写进当前会话流）；必须用后台会话 + 非活动 target 的用例压住。
- **验收**：新增「向非活动会话 `Apply` 一条更新，活动会话 `Rows` 不变」回归；`MainWindowViewModel` 中 `_renderTarget` 读取点清零（grep 证据）；全量单测通过。

### P1-2 直接注入路径统一入口

- **目标**：探针 / 回放 / 翻页等绕过 `SessionController` 的调用统一经过同一路由入口，不再各自复制身份字段。
- **落点**：`MainWindowViewModel.MemReplay.cs:120-127`；`MainWindowViewModel.Send.cs:741`；`SessionStreamViewModel.cs:1663-1670`；`MainWindowViewModel.Session.cs:1326`；探针调用点（`MainWindowViewModel.Probes.cs` 等）。
- **方案要点**：
  - 提供受控的测试 / 探针入口（如 `ApplyForProbe(runtime, update)` 或构造期注入的 `ISessionUpdateSink`），内部走与生产一致的路由。
  - `ApplyEarlierPage` 的 scratch runtime 改由统一工厂构造并继承身份，避免新增字段时漏拷。
- **风险**：探针产物与 Spike 行为可能变化；需要跑相关 mock 探针复核。
- **验收**：相关单测 + `probe.ps1 shot` 对应场景（改动命中探针覆盖点时跑）；grep 确认不再有手工拷贝 `SessionId` / `LoadingSessionId` 的 scratch 构造。

### P2-1 拆分 `MainWindowViewModel`（按会话域先行）

- **目标**：把会话路由、回放编排、压缩配对、未读 / 页签状态从巨型 partial VM 中拆成独立协作对象，降低「改一处波及无关路径」的概率。
- **落点**：`ViewModels/MainWindowViewModel*.cs`（26 个文件、19,240 行，见 §2 I-7）。
- **方案要点**：
  - 先拆会话域：`SessionRouter`（`AcceptsSession` + 目标解析）、`SessionReplayCoordinator`（回放收尾 / 补充页 / 思考收尾）、`CompactionTracker`（`_compactionPairing` 归属）。
  - 拆分后 `MainWindowViewModel` 只保留转发与界面投影；每步保持公共 API 与探针入口不变。
- **风险**：大面积机械搬移易引入绑定 / 生命周期差异；需逐步小批并每批回归。
- **验收**：每批 `build.ps1 -Dev -Fast` 0/0 + 全量单测 + 相关探针；行数统计作为辅助证据。

### P2-2 收口 `ISessionControllerHost` 宽接口

- **目标**：`SessionController` 按实际消费方接收窄接口，而不是聚合五个接口的宽面，减少测试替身与实现类的样板。
- **落点**：`SessionController.cs:1419-1420`；`Session/SessionHostContracts.cs`；`Services/SessionHostAdapter.cs`。
- **方案要点**：`SessionController` 构造参数按需注入（或拆成多组适配器），重命名 `ISessionControllerHost` 的聚合用途仅保留给旧测试 / Spike stub。
- **风险**：测试替身数量多，签名变更会触及大量测试文件；容易与 P2-1 冲突，建议后者先落。
- **验收**：编译 0/0，全量单测通过；统计实现类与 stub 的改动清单。

### P2-3 多会话连接路由原语复用

- **目标**：`WorkerPool` 的多会话落点与主会话过滤共用同一套会话 id 匹配原语（已知集合 + 精确匹配），减少规则漂移。
- **落点**：`GrokSession.cs:835-842`；`WorkerPool.cs:1459-1461`、`:540`。
- **方案要点**：只共享 id 匹配判定，不改变 worker slot 的状态机。
- **风险**：低；需确认 worker 现有路由测试覆盖「找不到时退回焦点会话」行为。
- **验收**：worker 相关单测通过；判定原语单测覆盖。

## 4. 建议顺序

1. **第 1 批（P0-3 + P0-4）**：先把载入流程与复位显式化并补测试，改动集中在 `SessionController` / `MainWindowViewModel.Session.cs`，风险最低。
2. **第 2 批（P0-1 + P0-2）**：身份值对象与路由单点化，同步迁移测试替身。
3. **第 3 批（P1-1 + P1-2）**：渲染目标显式化与注入路径统一。
4. **后续期（P2）**：按实际维护痛点排期拆分 VM、收口宽接口与 worker 原语复用。

每批完成后更新 `docs/design/BACKLOG.md` 对应条目并回填本节状态；全部完成后将本文移入 `docs/design/done/`。

## 5. 非目标与约束

- 不改协议字段、不改 `GrokTranscriptLog` 读尾窗口口径、不改渲染行模型与折叠 / 滚动策略。
- 不引入新依赖；保持 NativeAOT 兼容。
- 不合并 `GrokSession` 与 `WorkerPool` 的会话状态机。
- 现有修复（`LoadAsync` 先写 `LoadingSessionId`、`ReplayTranscriptAsync` adopt、`AcceptsSession` 载入分支、scratch runtime 透传）在重构完成前保持不变；重构项必须保留其语义并保留对应测试。
- 文档与源码格式：UTF-8 无 BOM、末尾换行；每步 `git diff --check` 干净。

## 6. 验证清单（每批收尾）

- `pwsh -File build.ps1 -Dev -Fast`：0 warning / 0 error。
- `dotnet test desktop/Coax.Desktop.Tests/Coax.Desktop.Tests.csproj`：全量通过（2026-12-24 基线 1503 例通过，含新增 2 例）。
- 命中探针覆盖点时：`pwsh -File scripts/agent/probe.ps1 shot <场景>`（验收用 `-Full`）。
- 改动含行号引用时：复查本文与 `BACKLOG.md` 中的 `文件:行号`。
- `git diff --check` 干净。

## 7. 参考

- `desktop/Coax.Desktop/ViewModels/SessionController.cs`、`MainWindowViewModel.Session.cs`、`MainWindowViewModel.cs`、`SessionRuntime.cs`、`SessionStream/SessionStreamViewModel.cs`、`Session/SessionHostContracts.cs`
- `desktop/Coax.Acp/GrokSession.cs`、`desktop/Coax.Acp/Grok/GrokSessionState.cs`
- `desktop/Coax.Desktop.Tests/TranscriptLoadSessionTests.cs`（本轮新增）
- `docs/design/BACKLOG.md` §2.19（本重构的待办登记）
- `docs/design/done/2026-12-10-coax-refactor-plan.md`（MVVM 边界收口与窄接口的早期约定）
- `docs/design/deprecated/2026-12-18-cross-domain-architecture-review.md`（B2 会话正确性与生命周期批次）

## 8. 实施记录（2026-12-24）

| 项 | 落点 | 验收 |
|---|---|---|
| P0-1 | `SessionRuntime`：`SessionId` / `LoadingSessionId` 改为 `private set`，新增 `BeginLoad` / `CommitLoaded` / `FailLoad` / `SetSessionId` / `CopyIdentityTo` / `IsLoading`；`SessionController`、`MainWindowViewModel.Session/Send/Agent` 的全部写入点改走方法 | `SessionIdentityTests` 5 例（载入在飞保留旧 id、成功 / 失败 / 空 live id、空目标拒绝、身份复制） |
| P0-2 | 新增 `desktop/Coax.Acp/SessionRouting.cs`（`SessionRouteState` + `Accepts` 规则表，含 `allowWhenUnbound` 开关）；网络层 `GrokSession.IsForeignSession` 与 VM `AcceptsSession` 共用；worker 已知集合仍走 `KnowsSession`（哈希查找，避免逐帧复制） | `SessionRoutingTests` 6 组规则表用例 |
| P0-3 | `ReplayTranscriptAsync(targetSessionId, agentReplaysBody)` 显式接收目标：档案与目标不一致时跳过并记日志；`LoadAsync` 入口 `BeginLoad`；`ApplyLoadCompleted` → `CommitLoaded`；载入失败 / 启动失败 → `FailLoad`；`PrepareLoadState` 额外重置 `CompactionPairing`（新增 `Reset`） | `TranscriptLoadSessionTests`、`TranscriptSegmentTests`、`TranscriptRevealTests`（直接调用回放的 adopt / 复位） |
| P0-4 | 新增 `SessionIdentityTests` / `SessionRoutingTests` / `SessionApplyRoutingTests`；`TranscriptLoadSessionTests` 适配新 API；`B4dGrokSplitTests` 增加外部会话 `interaction_resolved` 用例 | 见各行；全量单测见下 |
| P1-1 | `Apply` / `ApplyCore` / `ApplyNotification` 以 `runtime` 参数贯穿；`RenderState` 只代表活动会话；删除 `_renderTarget` 字段；`TargetIsActive` / `TargetReplaying` 改为按 runtime 判定；工具台账、轨迹、跟随、计划、命令、压缩、思考释放全部按目标运行时读取 | `SessionApplyRoutingTests`（向后台会话 Apply 不动活动会话）；`grep _renderTarget` 0 命中 |
| P1-2 | `ApplyEarlierPage` 的 scratch runtime 改用 `CopyIdentityTo`；`MemReplay` / `Send.ApplyUpdate` / `ApplyTranscriptUpdate` 统一经 `Apply` 路由 | 同上 + 现有回放用例 |

**未做**：P2-1 / P2-2 / P2-3（按本文 §4「后续期」保留在 `BACKLOG.md` §2.19）。
