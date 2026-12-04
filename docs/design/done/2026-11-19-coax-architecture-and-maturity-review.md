# COAX 架构与成熟度审查

- 日期：2026-11-19
- 对象：COAX 的桌面层、ACP 会话运行时、工作区服务、自动化、变更追踪、UI 调度和持久化。
- 方法：直接读取源码与已有设计记录；本轮未运行应用、压测或真实模型，未修改实现代码。本报告不依赖子代理结论。
- 定位：静态审查报告，不是实施计划或验收结论。

## 1. 结论与评价边界

COAX 已具备较完整的 Agent 桌面宿主基础：协议内核与桌面工程分离、会话运行时、多工作区驻留、Worker / Workflow、文件写入追踪、历史回放批处理及 UI 时间片调度。现有资产适合渐进改进，没有足够证据支持推倒重建。

本次审查中更值得优先关注的是多会话执行的目标绑定、外部修改后的安全回滚、进程额度、恢复一致性和共享持久化。它们比新增面板更直接影响正确性与可靠性。

架构上的主要观察是：部分执行逻辑仍依赖窗口 VM 的活动状态，服务与状态的作用域也不完全一致。这个判断来自具体调用链，不是仅根据文件大小或命名得出的结论。

### 1.1 证据与优先级

- **源码事实**：已读取并核实的结构或分支行为。
- **推导风险**：由上述事实推导的可能后果，仍需测试确认发生条件和影响范围。
- **设计建议**：可选的改进方向，不代表唯一正确实现。
- **P0**：潜在数据损失或任务目标错误，应优先验证和防护。
- **P1**：核心可靠性、恢复能力或负载控制问题。
- **P2**：交互语义与工程成熟度问题。

优先级表示建议处理顺序，不是对线上事故严重程度的已验证定级。证据链接使用文件与符号定位，未固定可能随实现变化的行号。

### 1.2 范围限制

不把底层 Agent 的推理、规划职责列为宿主缺失；不把已明确不做的 dsh 本体、扩展机制、音乐面板列为缺陷；不把已有记录中已修复的历史问题直接列为当前问题。本次并非全仓穷尽审查，涉及能力缺失的结论限定于已读取路径。

## 2. 高优先级问题：事实、影响与建议

本章按问题本身组织，不强制划分功能、性能或体验类别。每项只登记一次；第 3 章解释跨问题的架构关系，不另设重复的缺陷清单。

### R1 · P0：文件回滚未验证当前磁盘状态

**源码事实：**整文件 Undo 写回 `BeforeText` 并关闭 stale-write 守卫；新文件 Undo 直接删除路径。hunk Revert 从 `entry.After` 重建整份文件，不读取当前磁盘内容，也关闭守卫。

**推导风险：**Agent 写入后，用户、编辑器或其他会话继续修改文件，再回滚可能覆盖无关修改。新文件被继续编辑后也可能直接删除。“只还原这一块”的动作不能保证只影响这一块。

**建议：**回滚前检查磁盘指纹；一致时直接回滚，不一致时基于当前内容三方合并或显示冲突。新文件删除同样检查预期内容。用户点击撤销不应等同于授权覆盖后续修改。

**待验证：**写入后外部修改、两个会话交替修改、文件删除后重建，以及 hunk 位置变化。

**证据：**[ChangeTracker.cs](../../desktop/Coax.Desktop/Services/ChangeTracker.cs)：`UndoAsync()`、`RevertHunkAsync()`。

### R2 · P0：复核目标由活动界面间接决定

**源码事实：**`CreateReviewLoop()` 使用当前 `Rows` 构建交付、读取最后一条用户消息，并调用未指定目标 runtime 的 `SendTextAsync(text)`。回合结束仅在 runtime 仍是活动会话时触发复核；捕获在 `Task.Run()` 中执行。

**推导风险：**切换会话可能跳过原会话审查，或使捕获及返工读取不同会话。后台枚举 UI 集合还存在并发读取风险。

**建议：**武装时绑定工作区、会话、回合和验收基准；在所属会话上下文生成不可变快照；返工显式投递原会话。不要在异步完成时重新解析当前选择。

**待验证：**送审后切标签、切工作区、reviewer 等待期间切换、捕获期间持续流式输出。

**证据：**[MainWindowViewModel.cs](../../desktop/Coax.Desktop/ViewModels/MainWindowViewModel.cs)：`CreateReviewLoop()`、`BuildTranscriptMarkdown()`、回合结束处理；[ReviewLoopService.cs](../../desktop/Coax.Desktop/Services/ReviewLoopService.cs)：`OnTurnEnd()`、`CaptureAndReviewAsync()`。

### R3 · P1：后台续跑与队列推进受活动会话影响

**源码事实：**续跑条件成立后仅向仍为 `_activeSession` 的 runtime 发送下一轮；不满足活动条件时跳过。该续跑分支不进入后续队列排空分支。续跑计数保存在 VM / 工作区字段中。

**推导风险：**切标签改变任务是否继续；符合续跑条件的后台会话队列可能滞留；同工作区多个会话可能相互影响计数。

**建议：**续跑计数、预算及队列推进归属会话或任务运行对象，显式向原 runtime 发送。用户主动暂停与视图切换必须是不同操作。

**待验证：**两个会话分别续跑、续跑时排队输入、后台完成、取消与新用户消息重置计数。

**证据：**[MainWindowViewModel.cs](../../desktop/Coax.Desktop/ViewModels/MainWindowViewModel.cs)：`SendTextAsync()`、自动续跑分支、`DrainQueueAsync()`。

### R4 · P1：进程额度不是客户端级硬约束

**源码事实：**`EnforceSessionCapAsync()` 统计当前 `_sessionRuntimes`，未统一统计所有驻留工作区和 Worker。没有可回收的后台空闲会话时返回，创建路径仍继续启动。

**推导风险：**配置值不能保证整个客户端的进程总量。多个工作区或全部会话忙碌时仍可能增长，放大内存、CPU 和模型并发成本。

**建议：**明确额度究竟是软目标还是硬上限；若为硬上限，所有启动入口先申请进程级租约，满额时排队或拒绝。进程数和模型并发预算分别治理。

**待验证：**多工作区 Primary 与 Worker 混合并发、全部 busy、启动失败后的额度释放。

**证据：**[MainWindowViewModel.cs](../../desktop/Coax.Desktop/ViewModels/MainWindowViewModel.cs)：`CreateSessionAsync()`、`EnforceSessionCapAsync()`；[WorkspaceHost.cs](../../desktop/Coax.Desktop/Services/WorkspaceHost.cs)；[WorkspaceRuntime.cs](../../desktop/Coax.Desktop/Services/WorkspaceRuntime.cs)。

### R5 · P1：回收后的恢复缺少原配置和失败保留语义

**源码事实：**`RehydrateSessionAsync()` 先移除旧 runtime，再调用 `CreateSessionAsync(loadId, title)`。后者使用当前 Agent 选择与 `BuildProfile()`，未显式迁移旧 runtime 的完整配置和队列。

**推导风险：**旧会话用不同 Agent 尝试加载；恢复失败时原本地状态已被移出；待发送输入和运行状态不能保证保留。

**建议：**保留会话启动配置与恢复能力；新连接成功后再交换，失败保持原本地状态。对不支持可靠 load 的 Agent，明确限制自动回收或提示不可恢复。

**待验证：**改变 Agent 后恢复、load 失败、空 ID、重复激活和有待发送输入的恢复。

**证据：**[MainWindowViewModel.cs](../../desktop/Coax.Desktop/ViewModels/MainWindowViewModel.cs)：`RehydrateSessionAsync()`、`CreateSessionAsync()`；[SessionRuntime.cs](../../desktop/Coax.Desktop/ViewModels/SessionRuntime.cs)。

### R6 · P1：更新调度有时间片，但缺少积压边界和公平保障

**源码事实：**`PendingUpdates` 是无界队列；非回放更新进入 `UserVisible` 档，包括不可见会话。调度器严格先处理高档队列，没有老化或保底份额。20,000 行上限不约束单行字节数。

**推导风险：**生产快于消费时持续积压；后台实时流与前台竞争；低优先级回放可能长时间等待；巨大单条输出突破按行计数的内存保护。

**建议：**先度量队列字节与年龄，再设置合并、限流和磁盘溢出策略。不可见会话减少 UI 投影；调度提供公平份额。不能简单丢弃影响协议语义的事件。

**待验证：**多会话高吞吐、巨大工具输出、回放与实时流并行下的等待时间、内存峰值和帧延迟。

**证据：**[SessionRuntime.cs](../../desktop/Coax.Desktop/ViewModels/SessionRuntime.cs)；[UiWorkScheduler.cs](../../desktop/Coax.Desktop/Services/UiWorkScheduler.cs)；[MainWindowViewModel.cs](../../desktop/Coax.Desktop/ViewModels/MainWindowViewModel.cs)：`ScheduleUpdateFlush()`。

### R7 · P1：异常隔离可能留下永久调度门闩

**源码事实：**调度器捕获工作项异常后视为完成，没有错误回调或日志。`FlushUpdates()` 在正常尾部释放 `UpdateFlushScheduled`。

**推导风险：**若 `Apply()` 或刷新抛错，工作项结束但门闩未释放，后续更新无法再调度，表现为静默停流。

**建议：**门闩释放使用 `finally`；工作项携带所属会话和错误处理入口；明确哪些事件可以继续、哪些需要会话进入失败或恢复态。避免无条件重试同一个坏事件。

**待验证：**注入 Apply 和刷新异常，确认后续更新可处理，错误可定位且不形成重试循环。

**证据：**[UiWorkScheduler.cs](../../desktop/Coax.Desktop/Services/UiWorkScheduler.cs)：`Pump()`；[MainWindowViewModel.cs](../../desktop/Coax.Desktop/ViewModels/MainWindowViewModel.cs)：`FlushUpdates()`。

### R8 · P1：cron 的实例作用域与作业存储不一致

**源码事实：**每工作区有独立 `AutomationService`，但读写同一全局 `cron.json`，各自保存作业缓存与 Timer。触发后当前工作区填输入框，后台工作区积累提醒；切回只取最后一条并清空。

**推导风险：**重复触发、配置相互覆盖、提醒折叠及草稿替换。现有行为不是可靠的无人值守任务执行。

**建议：**先明确产品语义。若是提醒，按提醒保存与展示，不覆盖草稿；若是执行，使用单一调度所有者、显式目标、持久化执行记录、幂等及并发策略。

**待验证：**两个驻留工作区加载同一作业、并发编辑作业、多次触发和重启。

**证据：**[AutomationService.cs](../../desktop/Coax.Desktop/Services/AutomationService.cs)；[MainWindowViewModel.cs](../../desktop/Coax.Desktop/ViewModels/MainWindowViewModel.cs)：`CreateWorkspaceState()`、`AttachWorkspace()`。

### R9 · P1：共享持久化可能丢更新或覆盖损坏证据

**源码事实：**记忆首次加载后使用缓存，没有磁盘新鲜度检查；记忆与 cron 整表写入。损坏读取按空表处理，后续写入可以覆盖原文件。项目记忆设计上与 ChatACP 共用文件。

**推导风险：**其他写入者更新不可见；旧缓存覆盖新数据；写入中断损坏文件；损坏后的空表覆盖使原始数据难以找回。

**建议：**配置使用原子替换、版本检查和备份；损坏文件保留或隔离，不自动覆盖。高频运行数据可选 SQLite 或追加日志，但数据库选型不是解决所有问题的前提。

**待验证：**并发写入、进程中断、损坏文件、外部更新后的检索和追加。

**证据：**[MemoryStore.cs](../../desktop/Coax.Desktop/Services/MemoryStore.cs)；[AutomationService.cs](../../desktop/Coax.Desktop/Services/AutomationService.cs)。

### R10 · P2：审核操作使用了容易误解的 Git 术语

**源码事实：**Stage / Unstage 仅改变审核标记，不操作 Git index。

**影响：**用户可能误认为文件已暂存，提交前发现实际状态不一致。

**建议：**命名为接受此块 / 取消接受；若保留 Git 术语，应实际实现对应行为，并区分修改审核与 Git staging。

**证据：**[ChangeTracker.cs](../../desktop/Coax.Desktop/Services/ChangeTracker.cs)：`HunkRow`；[parity-gap-backlog.md](parity-gap-backlog.md)：C4。

## 3. 架构归因与演进原则

本章不增加新的事故定级，而是将第 2 章的问题归纳为六个结构性主题。主题之间有关联，但不能假定所有问题都由同一个“大 VM”造成；安全回滚、额度和持久化各自仍需要明确契约。

### 3.1 执行目标与展示选择应分离

**观察：**部分业务使用当前活动会话、当前 Rows 或当前 Agent 选择。`HostToolBridge` 也通过函数获取会话，其安全性取决于调用方提供的绑定方式，不能仅凭这个函数类型认定已发生串线。

**关联：**R2、R3、R5。

**原则：**命令发起时解析目标，执行期间保持不变；界面切换只改变投影。可使用执行上下文携带工作区、会话、run / turn、权限与取消信息，不必每个底层方法都重复传所有字段。

**演进：**先修复复核、续跑和恢复入口的明确目标绑定，再抽离 Session Controller。保留“向当前会话发送”作为 UI 便利入口，但不允许后台回调使用它。

### 3.2 状态所有权与迁移规则应显式化

**观察：**`WorkspaceState` 与活动 VM 各保存状态，切换时手工保存和恢复。多个抑制开关和直写后备字段避免属性恢复触发 Agent 命令。`SessionRuntime` 用多个布尔字段、ID 和文案表达生命周期。

**关联：**R2、R3、R5，以及未来状态同步回归风险。

**原则：**执行状态归会话或任务，工作区状态归工作区，布局与当前选择归窗口。属性恢复不应隐式发送业务命令。连接、回合和回放可以分别使用小状态机，不需要一个巨型枚举。

**演进：**减少 VM 与业务容器的双写，逐步改为引用或投影。恢复连接成功后才提交状态交换；区分取消请求、实际取消完成和失败。

**证据：**[WorkspaceState.cs](../../desktop/Coax.Desktop/ViewModels/WorkspaceState.cs)；[MainWindowViewModel.cs](../../desktop/Coax.Desktop/ViewModels/MainWindowViewModel.cs)：`SaveWorkspaceState()`、`ApplyWorkspaceState()`；[SessionRuntime.cs](../../desktop/Coax.Desktop/ViewModels/SessionRuntime.cs)。

### 3.3 并发需要所有者，负载需要端到端预算

**观察：**ACP 线程、HTTP、Timer、Task.Run 与 UI Dispatcher 并存。线程安全入队没有覆盖集合读取、状态迁移和异常收尾；时间片调度没有约束生产端和所有驻留资源。

**关联：**R2、R4、R6、R7。

**原则：**明确谁可以修改某个会话状态；异步结果回到该所有者应用。进程额度、事件积压、内存与模型并发分别设预算，避免把一个局部计数当作全局治理。

**演进：**可用每会话串行 Channel / mailbox 统一处理命令和事件，耗时 I/O 并行，结果带 generation 返回。全局资源管理器发放租约。UI 调度仅负责投影，不应成为所有后台执行状态的唯一处理场所。

### 3.4 服务实例、数据范围与生命周期应一致

**观察：**工作区 cron 使用全局文件，局部额度读取全局含义配置；工作区复核实际服务于某个会话任务。工作区桥使用全局发现路径，还需要核实多实例清单的注册与注销语义，不能据此直接断言冲突已经发生。

**关联：**R4、R8、R9。

**原则：**共享资源由高层所有者管理，不能只靠实例内锁。建议作用域如下：

| 作用域 | 主要责任 |
|---|---|
| 进程 | 配置、调度所有者、全局额度、发现注册表 |
| 工作区 | 文件服务、索引、项目记忆、终端集合 |
| 会话 | Agent 连接、消息、输入队列、审批、启动配置 |
| 任务运行 | 目标、预算、复核、产物、取消及执行记录 |
| 窗口 | 布局、选择、提示和状态投影 |

该表是责任分配建议，不要求所有对象都对应独立类或进程。

### 3.5 恢复和回滚需要可验证的事务边界

**观察：**台账以路径合并 pending 写入，未按任务来源隔离；回滚不检查当前内容；恢复先替换本地状态；JSON 保存不足以表达完整执行恢复。

**关联：**R1、R5、R9。

**原则：**恢复失败不能破坏原可用状态，回滚不能覆盖未授权变化。应记录操作来源、预期基线和结果，区分已完成、部分完成及待确认。

**演进：**引入轻量 ChangeSet（来源、基线指纹、结果指纹、patch、审核状态）。按需要增加 Run 账本连接目标、回合、子执行、验证和产物。本次已读取路径尚未看到统一贯穿这些模块的 Run 模型，但不据此声称全仓没有任何任务类型。

不必立即采用完整 Event Sourcing 或跨文件原子事务。先保证安全回滚、恢复失败保留和关键记录可追踪。

### 3.6 协议适配与执行策略应各自承担责任

**观察：**已有 `Coax.Acp`，桌面运行时仍直接使用 `GrokSession`、`GrokUpdate` 与特定历史载入行为。类型命名本身不是缺陷；问题在于协议差异是否影响通用恢复、取消和会话控制。

**关联：**R5，以及多 Agent 支持的长期维护成本。

**原则：**适配层负责协议与 Agent 特性，控制层根据能力决定执行策略，UI 展示规范化状态。

**演进：**优先隔离 load / resume、取消、动态模型和权限、历史完整性、稳定调用 ID、主动后台回合等差异。只抽象已存在的差异，不为假想 Agent 建造过度通用框架。

## 4. 推荐结构与改进顺序

```text
Desktop UI / Window VM
    │ Explicit commands / State projection
    ▼
Application controllers
    ├─ Workspace ownership
    ├─ Session lifecycle and event processing
    ├─ Run / Review / Queue coordination
    ├─ Approval handling
    └─ Global resource and scheduling policies
    ▼
Domain services
    ├─ Safe changes and rollback
    ├─ Validation and artifacts
    └─ Memory / Worker / Workflow
    ▼
Infrastructure
    ├─ ACP adapters
    ├─ File / Terminal / Browser
    ├─ MCP / HTTP
    └─ Persistence and logs
```

这是责任划分，不是必须新增同名工程的要求。现有资产应尽量复用，内核逻辑可在无窗口环境测试即可，不要求立即拆独立后台进程。

| 顺序 | 建议工作 | 对应问题 |
|---|---|---|
| 1 | 定向验证并保护回滚与复核目标 | R1、R2 |
| 2 | 固定后台执行目标，隔离续跑和队列状态 | R3 |
| 3 | 全局额度与失败保留式恢复 | R4、R5 |
| 4 | 异常收尾、背压及公平调度 | R6、R7 |
| 5 | 明确 cron 产品语义、协调共享写入 | R8、R9 |
| 6 | 渐进抽离控制层、减少状态双写、澄清术语 | 第 3 章、R10 |

不建议先进行大规模类名重命名或机械拆文件，再期待这些正确性问题自然消失。

## 5. 验证与后续边界

第 2 章所列定向场景均未在本轮执行。实施前应使用 mock、可控事件序列和故障注入验证风险，再建立回归用例。性能结论需补充实测：队列年龄、积压字节、内存峰值、全局进程数、帧延迟和恢复成功率。

优先证明行为契约，而非仅证明控件或类型存在。真实模型测试需核实适用成本约束并显式固定获准模型。

本报告的最终判断是：COAX 的基础分层可以保留，但应让任务目标、状态所有权、资源额度和恢复边界成为明确契约。是否采用 Channel、SQLite 或新的 Controller 类是实现选择；核心验收标准是切换界面和并发执行不改变任务归属，异常与恢复不导致静默损失。
