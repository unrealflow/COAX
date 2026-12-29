# COAX 五维审计 TODO（2026-12-24）

> 状态：待实现。来源：用户本轮指令（并行五路审计 + 汇总成一份 TODO）。
> 归档规则：本文件的 P0/P1 落地并验证后，把结论写回对应条目，再按 `docs/design/README.md` 的规则移入 `done/`。
> 口径：本文件只记「代码可证实的缺口」；每条给证据、判定、落点与验收方式。与 `BACKLOG.md` 已有的条目做过去重（见 §8）。

## 0. 摘要

一句话：COAX 在渲染、虚拟化、会话生命周期这些「难做对」的地方已经做得比多数 Electron 客户端好，
但**安全默认值**（密钥明文、无沙箱）、**失败可见性**（启动失败静默、取消不确认、复制假成功、草稿丢）、
**UI 线程上的无谓工作**（同步读盘、通知风暴）三类问题会直接损耗用户信任，属于必须先解决的。

五维计数（含交叉重复，去重后见 §7）：

| 维度 | 条目 | 分布 | 最重的一条 |
|---|---|---|---|
| A ChatACP 缺口 | 12 | 真缺陷 10（P1×2、P2×8）/ 设计差异 2 | A1 回合终态错误不能自动恢复；A2 原生提问被软 ack 打死 |
| B 前端实践 | 22 + 14 已达标 | P1×13 / P2×9 | UI-09 无错误边界：一行坏数据 = 整窗退出 |
| C 冗余开销 | 20 | CPU 12 / GPU 3 / 内存 5；P0×2 / P1×9 / P2×9 | C1 UI 线程同步读盘；C2 整窗重建 400+ 条通知 |
| D UX 缺陷 | 18 + 2 | P1×8 / P2×10 | UX-05 取消不确认、迟到更新继续渲染；UX-03 点历史会替换当前会话 |
| E 成熟度能力 | 21 | 已有 3 / 部分 14 / 缺失 4 | A15 密钥明文；A04 无沙箱 |

建议的 Top-10 顺序（跨维度按「信任损失 × 触发频率」排）：

1. 密钥出明文 + 密钥文件拒绝表（E-A15）——安全评审硬门槛，改动集中在配置读写。
2. 沙箱三档 + 记住授权（E-A04）——与自动批准叠加时是真实写盘风险。
3. UI 线程同步读文件止血（C1）——流式主路径，改 3 处、收益直接。
4. 整窗重建批量通知（C2）——同一段代码，和 3 一起提交。
5. 取消语义确认（UX-05）——用户点停止后仍看到内容在长、工具在跑，最伤信任。
6. 启动失败可见（UX-04）+ 历史载入不替换当前会话（UX-03）。
7. 草稿不再丢（UX-08 / UX-10 / UX-12 / UX-13）——四条文义相同，可一次收口。
8. 复制按结果反馈（UX-06）+ 复制/导出失败提示（UX-16）——一天会点几十次的动作。
9. 滚动不被代码块吞掉（UX-01）——长日志会话的高频阻塞感。
10. 原生提问接管（A2）+ 提问卡超时（A4）——agent 走原生路径时工具直接失败。

证据边界（必读）：本轮五路均为**只读代码审计**，没有 build / 单测 / 探针 / 真机。
除引用既有文档的读数外，时耗与频率都是结构推断；§7 每条都给了验收方式，但**验收本身还没做**。
因此本文件是「待验证的候选清单」，不是「已确认的缺陷定论」。

## 1. 方法与证据等级

- 五路并行审计（worker 各一路），coordinator 复核与去重：
  - A ChatACP 功能缺口 → `.tmp/audit/01-chatacp-parity.md`
  - B React/Vue 实践对照 → `.tmp/audit/02-ui-practices.md`
  - C 冗余 CPU/GPU/内存 → `.tmp/audit/03-perf-waste.md`
  - D UX 缺陷 → `.tmp/audit/04-ux-defects.md`
  - E 成熟 agent 能力 → `.tmp/audit/05-agent-capability.md`
- 证据等级：
  - `[代码]` 定位到文件与行，逻辑可复核；
  - `[实测]` 引用仓内既有探针 / 文档读数（写清出处）；
  - `[推断]` 未取读数，仅有代码形状或外部经验支撑，落地前必须先补测量。
- 判定口径：`真缺陷` = 与 COAX 自身设计意图矛盾或造成用户可感损失；`设计差异` = 与 ChatACP 形态不同但 COAX 侧自洽（不排期，只记录理由）。
- 下文表格里的证据默认是 `[代码]` 级；凡「量级 / 频率 / 触发覆盖面」为推断的，在条目的影响列或备注里标了「推断」，
  统一登记在 §9，落地前必须先补测量。

## 2. 维度 A：ChatACP 已实现而 COAX 缺失

基线：ChatACP `D:\SDK\ChatACP_Git` HEAD `28dc555`（2026-12-18 同步），COAX 当前工作树。逐条双侧读码，
12 条里 10 条判为真缺陷、2 条判为设计差异。已抽样核对无缺口的部分见 §8.3，不再重复立项。

| ID | 条目 | 判定 | 优先级 | ChatACP 证据 | COAX 现状 | 落点 |
|---|---|---|---|---|---|---|
| A1 | 回合终态错误的会话自动恢复（session-recovery）整链缺失 | 真缺陷 | **P1** | `src/shared/sessionRecovery.ts:1-70`、`sessionController.ts:4628/4759-4837/4917` | 失败只写 `ErrorRow`：`ViewModels/SessionController.cs:962,977-985`；全库无 `session-recovery` | 新增 `Services/SessionRecovery.cs`，在 `SessionController` 失败分支编排「导出 → 新会话 → 注入继续」 |
| A2 | Grok 原生 `ask_user_question` 未接管，未知 vendor 方法被软 ack `{}` | 真缺陷 | **P1** | `grokAskUser.ts:1-21`、`agent.ts:3567-3571/3650-3665` | 只有常量 `Coax.Acp/GrokProtocol.cs:77`；`Grok/GrokSessionState.cs:899-967` 无该 case，兜底 `new JsonObject()` | `GrokSessionState` 增 case + typed outcome；无 handler 回 `cancelled` 而非 `{}`。**已落地（2026-12-28）**：两种 wire 形态接管 + `GrokAskUserQuestions` 映射 + 10 min 超时，见 `done/2026-12-28-grok-ask-user-question-takeover.md` |
| A3 | 审批卡以待决键 = 工具标题（无 requestId），并发行互相顶掉 | 真缺陷 | P2 | `permissionHandler.ts:31-100`（以 requestId 为键、按 toolCallId 去重） | `MainWindowViewModel.Session.cs:1566/1500/1582` 用 `row.Title` 作键；`GrokModels.cs:358-386` 无 requestId | 键改 `ToolCallId`（缺失时自增 id），标题只作展示与策略匹配 |
| A4 | elicitation / 提问卡无超时，未回答的回合永久挂起 | 真缺陷 | P2 | `askHandler.ts:13`（600 s）、`grokAskUser.ts:239`、`grokExitPlanMode.ts:141-160` | `Session.cs:1619-1653` 建 TCS 后无限等待；超时只在取证钩子 `:1595-1617` | 正式路径加可配置超时（默认 10 min），超时回 `cancel` / `abandoned` 并在卡上标注。**部分落地（2026-12-28）**：原生 ask 卡已带 10 min 超时（`COAX_ASK_TIMEOUT_MS` 可覆盖）；ACP elicitation / exit_plan 仍未接 |
| A5 | 无 `auth/logout`，`authenticate` 不带 `_meta.api-key` | 真缺陷 | P2 | `agent.ts:2894-2920`、`ui/protocol.ts:571-572` | `Coax.Acp/GrokSession.cs:563-568` 注释称「ACP 无登出」；全库 `logout` 0 命中 | 解析能力位；设置页登出项；`AuthenticateAsync` 增可选 apiKey |
| A6 | 只用 `session/load`，未使用能力位声明的 `session/resume` | 真缺陷 | P2 | `agent.ts:2888-2892/3157-3228`、`sessionController.ts:3327-3368` | 全库 `session/resume` 0 命中；「续接」仍是 `LoadIntoAgentAsync(replay:false)` | `GrokSession.ResumeSessionAsync` 优先、失败回退 load |
| A7 | `automation_status` / `automation_config` / `automation_test` 三个 MCP 工具缺失 | 真缺陷 | P2 | `mcp/toolSchemas.ts:280-365` | `Services/McpBridge.cs:604-695` 工具面没有 automation 族；能力只在 UI 侧 | 包装 `AutomationService` 读写面，走 `McpPolicy` 门禁 |
| A8 | worker 池重启后不恢复 `workers.lastUsed` | 真缺陷 | P2 | `agentConfig.ts:486/847`（缺省 true）、`workerService.ts:961-1010/1608-1690` | `Services/WorkerPool.cs` 无 restore / lastUsed；服务端 `AgentsConfig.RestoreLastUsedOnOpen` 未接线 | `WorkerPool` 读写 lastUsed（CAS）+ 首次打开工作台时恢复，`workers` 工具回包带 `restoring` |
| A9 | `contextWindow` 无手工覆盖（写死 250k 兜底） | 真缺陷 | P2 | `src/shared/config.ts:165-172` | `Services/ContextBudget.cs:57-66` 第三级固定 250000，注释自认「没有这个配置项」 | `agents.json` 增 `contextWindow`，插在 catalog 与 250k 之间 |
| A10 | 工作区外文件「清空写入」无确认闸门 | 真缺陷 | P2 | `src/shared/permissions.ts:21-23`、`bridge/fs.ts:248-253` | `Coax.Acp/HostFileService.cs:76-113` 直接写；`WritePipeline.cs:72` 只约束 worker | `HostFileService.WriteAsync` 增「空内容 + 工作区外 → 确认」，拒绝抛 `rejected by user` |
| A11 | 无 OS 原生通知（Windows toast 等） | 设计差异 | P2 | `ui/systemNotify.ts:1-30` | 应用内收件箱 `AttentionService.cs` + 任务栏闪烁 `:129-135` + 托盘 | 可选：`AttentionService` 事件挂托盘气泡，用户可关 |
| A12 | 无第三方 agent 扩展注册机制（`~/.chatacp/extensions`） | 设计差异 | P2 | `extensions/types.ts:1-30`、`shared/config.ts:10-45` | agent 只来自 `AgentCatalog`（agents.json 预设），仅 stdio | 可选：`spawnMode:"pipe"` 预设键 + preStartScript |

两条 P1 的要点：

- **A1** 不是平台差异：导出 / 新建会话 / 注入 prompt 三个原语 COAX 都有，缺的是编排。长会话（导出动机最强）最痛。
- **A2** 的软 ack 正是 ChatACP 明确记录的失败形态（`{}` 缺 `outcome`），当前实现会让原生提问路径上的工具调用直接报错。

判定为设计差异的两条不排期，但 A11 的弱点要记：免打扰 / 专注助手会吞掉任务栏闪烁，需要用户主动看托盘。

## 3. 维度 B：React / Vue 页面实践对照

把 React/Vue 的**工程约束**（组件边界、单向数据流、派生状态、列表身份、失败隔离、a11y 声明、设计令牌）
翻译成 Avalonia 等价物后逐项对照：22 条待改（P1 13 / P2 9），14 条已达标不必动。
COAX 在渲染与调度上已经超出多数 Electron 前端（自研逐行高度缓存虚拟面板、更新积压队列、8 ms 切片调度、冻结快照），
差距集中在「组件边界 / 派生状态 / 列表身份 / 失败隔离 / a11y 作者期声明」五件事，形态是「命令式补丁」：
每个能力都有一份手写白名单或手工扇出，新增一处 UI 要人工同步 3–5 个位置。

| ID | 前端实践 | COAX 现状 | 级 | 一处改动覆盖面 |
|---|---|---|---|---|
| UI-01 | 组件化 / 窄 Context | 窗口 VM 实现 6 个 Host 接口、约 80 个成员（多为转发）；子 VM 无法脱离窗口构造 | P2 | 6 个 Host 接口按子域切成「服务 + 窄宿主」 |
| UI-02 | 路由判别式 + `<Transition>` | 9 个 bool + 7 个 `Show*Panel` 派生，魔法数字下标 `SourceControlTabIndex=5`，切页副作用埋在 setter；`TransitioningContentControl` 0 处 | P1 | `DetailsTabKind` 单一判别式 + 一个 `ContentControl` |
| UI-03 | `computed` / `useMemo` 依赖图 | `NotifyMainPanels()` 一次刷 8 个派生属性，扇出里还跑 `SyncFilesPanelVisibility`（可能触发 git 扫描）；漏加一行就静默停在旧值 | P1 | 派生属性挂 `[NotifyPropertyChangedFor]`，副作用拆成独立 effect |
| UI-04 | 派生状态自动失效 | `[ObservableProperty]` 616 处 vs `[NotifyPropertyChangedFor]` 67 处；`NotifyEarlierChanged` 7 条通知 + 末尾磁盘预取 | P1 | 同 UI-03，并拆 `InvalidateEarlier` / `EnsureEarlierPrefetch` |
| UI-05 | 长列表默认虚拟化 | 会话流 / diff / 提交图已虚拟化；SCM 变更列表（上限 500，实际约 1000 行）、Todo 四分区（`Done` 无上限）仍是 `<StackPanel/>`；`ItemsRepeater` 全仓 0 处 | P1 | 把 height-cache 能力抽成通用虚拟面板 / `ItemsRepeater` |
| UI-06 | 稳定 key + diff/patch | SCM / Todo 刷新是 `Clear()` + 重建对象，靠 `ReferenceEquals` + `RemapSourceControlSelection` 回接选中；`DetailsTabs` 已实现「按 key 就地合并」但未推广 | P1 | 抽 `KeyedCollectionSync.Sync(...)` 三处共用 |
| UI-07 | debounce + 单飞 | `OnChangesChanged` 直接 `RefreshAsync`（全量 `git status` + `numstat`），只有在途合并、无时间窗；回合内每次写文件都触发一次扫描 | P1 | `OnChangesChanged` 加 150–300 ms 重尾防抖 |
| UI-08 | `useDeferredValue` + 取消 | `@` 提及每键入一字符就 `Task.Run` 递归扫目录（深度 4 / 候选 400），旧轮不取消只丢结果 | P1 | 100–150 ms 防抖 + CTS 取消，或直接查 `QuickOpenService` 索引 |
| UI-09 | 错误边界 | 只有 `AppDomain` / `UnobservedTask` 事后转储；无 `Dispatcher.UIThread.UnhandledException`，行模板异常沿 `MeasureOverride` 冒到 Dispatcher 即整窗退出 | P1 | `RowErrorBoundary` 装饰器 + Dispatcher 兜底 toast |
| UI-10 | a11y 作者期声明 | 读屏名称靠 `DisplayRows.CollectionChanged` → 全窗 `GetVisualDescendants().OfType<Control>()` 运行期注入，与「数据变化」耦合。注意：这套回填是 `B4bDesignTokenTests.cs:137-147` 钉住的契约，不能直接删；缺口在「XAML 声明优先」与「无 `Missing==0` 断言」 | P1 | 图标钮在 XAML 写 `AutomationProperties.Name`，回填只兜底，并加缺失断言 |
| UI-11 | `prefers-reduced-motion` 全局兜底 | `.noMotion` 逐元素 `Transitions = {x:Null}` 白名单（4 个作用域各补一遍）；42 处 `Duration=` 9 种字面值，已有 `CoaxMotionFast/Base/Slow` 但只用了 3 处 | P1 | 通配 `Window.noMotion Control` 清 `Transitions`；时长改 token |
| UI-12 | 设计令牌禁止裸数值 | 内联数字已清零（单测钉住），但 217 处 `≥11px` 的 `Setter Value` 仍是字面量、不参与 `TextScale`；文档白名单记 214 处且已漂移到 217 | P2 | 把 ≥11px 档也接 TextScale，或给白名单加计数断言防漂移 |
| UI-13 | 样式随组件走 | 1515 条全局 `Style` / 仅 5 个 `ControlTheme`；`Scoped.Chat` 317 个选择器中 221 个与 `Scoped.Details` 同名 | P1 | 气泡 / 状态胶囊 / 珠 / 竖轨收敛进 `ControlTheme` |
| UI-14 | 乐观更新 + 回滚 | 发送乐观插入 `UserRow`，失败只追加 `ErrorRow`，不标记也不回滚，`ErrorRow` 无重试入口 | P1 | 失败标记「未送达」+ 一键重发 |
| UI-15 | 受控组件 | 光标 / 选区用 2 个命令式事件 + 属性轮询回写 VM | P2 | 选区模型化（`SelectionRange`） |
| UI-16 | 焦点与键盘可达 | `FocusTrap` 自造 Tab 循环会盖住弹层；折叠行无展开语义；`TabIndex` 0 处 | P2 | 折叠钮补 `ToggleButton` 语义；弹层内让原生 Tab 生效 |
| UI-17 | Suspense 式占位 | 只有启动骨架与个别文案，`DeferredContent` 无 fallback 槽 | P2 | `DeferredContent` 加 `Fallback` 内容槽 |
| UI-18 | 命令面板 key/稳定选区 | 每键 `Clear` + 全量 `IsSelected` 回写 | P2 | 按 id 命中，只改选中态 |
| UI-19 | i18n 消息目录 | 无 `.resx` / 消息目录，6165 行 ViewModel 含中日韩字面量 | P2 | 先抽 XAML 文案，再抽 VM 文案 |
| UI-20 | 行为与视图分离 | 非探针代码 111 处 `FindControl` / 29 处 `FindNamed` / 41 个 `DispatcherTimer` 在 code-behind | P2 | 逐个搬进 Behavior / VM |
| UI-21 | 选区模型化 | 跨行文本选区自研 830 行，选区未建模，只能靠模拟拖拽测 | P2 | `TranscriptSelectionModel` |
| UI-22 | 面板注册表单一真源 | `WorkspaceState.cs:161/166/179/202/218` 对同一组 6 个懒面板写了 5 遍枚举（计数 / 冻结 / 释放 / 构造 / 统计），新增第 7 个面板漏改一处就永不冻结或永不释放 | P2 | 一份声明表 + 派生列表 |

已达标、不要重复投入（14 条）：批量 / 合并更新（`PendingUpdateQueue`）、时间切片调度（`UiWorkScheduler`）、
非等高虚拟面板（`TranscriptVirtualizingPanel` + `RowHeightCache`）、冻结 / 离屏保持（`IPaneFreezable`）、
子 VM 窄接口 + `WeakReferenceMessenger`、颜色/字号/字体全 `DynamicResource`、编译绑定（`AvaloniaUseCompiledBindingsByDefault=true`，13 视图全带 `x:DataType`）、
转换器单例零分配、快捷键单一真源（`ShortcutTable`）、崩溃转储 + 凭据脱敏、探针隔离（23,295 行全在 `#if COAX_PROBE`）、
动效开关（`MotionPolicy` 跟系统设置）、live region（`AutomationLiveSetting.Polite` + 1.5 s 静默窗）。

两条自我修正（避免后续把已知取舍当新缺陷重提）：

- 字号字面量不是「纪律没执行」：`B4bDesignTokenTests.cs:156-179` 已断言「无内联数字 / 无 <11px」，`BACKLOG.md:171` 把 214 处 `≥11px` 记为 B4-B 的已知取舍。真正的缺口是「白名单不参与 TextScale + 无计数断言」，已降为 P2。
- a11y 运行期回填是有意设计（有单测与 57 个稳定 `AutomationId` 正向断言），不是疏漏；可改进的是「XAML 声明优先 + 缺失断言」。

落地顺序（按「一处改动覆盖多处」）：UI-11 + UI-12（纯样式与字面量，零逻辑风险）→ UI-03 + UI-04（派生状态收口）
→ UI-06 + UI-05（先修身份再修实例化）→ UI-07 + UI-08（两处 debounce + 取消）→ UI-02（页签判别式 + 切页动效）
→ UI-09 + UI-14（两条关键路径，依赖稳定的行身份）→ UI-13 → UI-01 → UI-20（结构性长线）。

coordinator 补充（本轮实测统计，落在同一维度）：`MainWindow.axaml` 单文件 4,109 行 / 296 KB，全应用只有 15 个视图 axaml；
其中 65 处 `$parent[Window].((vm:MainWindowViewModel)DataContext)` 靠可视树向上捞上下文，是 UI-01 的直接量化证据。
另外 `Views/MainWindow.axaml` 与多个面板仍硬编码 `FontFamily="Cascadia Mono,Consolas,ui-monospace,monospace"`
与 `MaxWidth="300"` 之类字面量，属 UI-12 同族。

## 4. 维度 C：冗余 CPU / GPU / 内存

只读代码审计，20 条：CPU 12 / GPU 3 / 内存 5；P0 2 / P1 9 / P2 9。全部标「未实测」，仅 C5、G3 引用既有探针读数作量级旁证。
已修项（阴影离屏层收敛、字体批量通知、stream-append 批处理、MarkdownView 合并 token、设置卡延迟挂载、
工具正文落盘、图片与壁纸缓存上限）复核仍在生效，不重复列。

| ID | 级 | 证据 | 浪费点 | 修复方向 |
|---|---|---|---|---|
| C1 | **P0** | `SessionStream/SessionStreamViewModel.cs:147-158`（`HiddenEarlierCount`）、`:199-210`、`:611-613`；`Services/GrokTranscriptLog.cs:907-951`（`LinesBefore` 回退 `:928-949`） | 每次 flush 发 7 条通知，其中 5 条各自重算 `HiddenEarlierCount` → `LinesBefore`；索引未覆盖游标时走 `File.OpenHandle` + `RandomAccess.Read` **在 UI 线程同步读文件**。按 30 Hz flush 上限最多约 150 次文件打开/秒（`SessionController.cs:1255` `StreamFlushMinMs=33`） | 按 `(log, cursor, RowWindowStart)` 缓存计数；`!exact` 时返回索引下界不再读盘；行数在 apply 路径增量累加。**部分落地（2026-12-29）**：`!exact` 直接返回下界、不再读盘；每次 flush 的重算变为锁内锚点扫描（见 `done/2026-12-29-component-perf-audit.md` §13.4）。缓存与增量累加未做 |
| C2 | **P0** | `SessionStreamViewModel.cs:1381-1383`（`Clear()` + 逐行 `Add`）、`SessionRuntime.cs:907-919`（已有 `AddRange`）、`TranscriptVirtualizingPanel.cs:380-390`、`:898-944` | 整窗重建发 N+1 条集合通知（400 行 = 401 条），每条触发 measure 失效、高度缓存 `Prune(0)` 全清、无障碍角色键 `new HashSet`+`Sort`+`string.Join` | 改 `AddRange` 一次通知；能保留同引用行时用差异通知，避免 `Reset` 全表剪枝 |
| C3 | P1 | `SessionStreamViewModel.cs:199-210/449/613-614` | 每次 flush 无条件重发 8 个横幅属性 + `IsTranscriptEmpty`，重算并重分配文案字符串（约 240 次属性/秒） | 记录 `(RowWindowStart, cursor, Rows.Count)`，未变不通知；文案字符串缓存 |
| C4 | P1 | `Controls/MarkdownView.cs:1977-1996`（`TrimLayouts`）、`:1886/1904`、`:2932`、`:2083`（`VisibleClip`） | 每次 measure/render 都 `new List` + 线性扫全部解析块（含 `ContainsKey`），即使只有 2–3 个布局；`VisibleClip` 每次沿祖先链枚举 | 维护已建布局下标集合，裁剪只遍历 `_layouts.Keys` |
| C5 | P1 | `MarkdownView.cs:3067-3102`（`DrawCodeBody`） | 代码块每帧从第 0 行顺序累加到裁剪底边，O(总行数)：5k 行 fence 每帧 5000 次迭代 | 行顶前缀 + 二分定位首行 |
| C6 | P1 | `Controls/BackdropGlass.cs:160/121-126/173-184` | 每次布局 `Sync()` 内做 2 次 `Environment.GetEnvironmentVariable`（A/B 残留，源码注释自写「落地后删除」）+ 构造 10 元 tuple key；5 实例 × 每布局拍 | 开关提 `static readonly` 或删除；`Sync` 只在属性 / 尺寸变化时跑 |
| C7 | P1 | `MarkdownView.cs:1855-1866/2889-2899`、`Services/UiAllocStats.cs:33-41` | 生产热路径无条件 `GC.GetAllocatedBytesForCurrentThread()` ×2 + `Interlocked.Add`，只喂小时日志；20 行 × 60 fps ≈ 2400 次/秒 | 由 `UiAllocStats.Enabled` 门控，默认不计数 |
| C8 | P1 | `SessionStreamViewModel.cs:1570-1585/1604-1633`、`GrokTranscriptLog.cs:276` | 预取按 `_earlierReadLog/_earlierReadCursor` 引用比较，每次 flush 都触发预取判定；游标抖动会反复重读同一页 | 同会话同页只读一次 + 最小间隔节流（C1 修复后抖动本身消失） |
| C9 | P2 | `SessionStreamViewModel.cs:331-335/465-477/561/1808-1818` | 每 flush 固定 3 处分配 + O(DisplayRows) 签名重算；集合事件里 LINQ `OfType` 分配枚举器 | `_pendingAppends` 复用缓冲；`OfType` 换 for 循环；快照改增量尾部签名 |
| C10 | P2 | `Services/Superagent/SuperagentTodoWatcher.cs:49/96-140` | 30 s 轮询在 **UI 线程**对每个驻留工作区 `Store.Load()` 读盘 + JSON 解析，内容未变也照读 | 扫描移后台；按文件 mtime 跳过未变工作区 |
| C11 | P2 | `Services/AgentTerminals.cs:569/588-600` | 有终端在跑时每秒 UI 线程回调 + 每个运行中条目一条属性变更，纯展示型轮询 | 只在终端面板可见时启动 ticker，或合并成单条文本属性 |
| C12 | P2 | `server/ChatACP.WorkerServer.Core/Workers/WorkerService.Api.E.cs:21/33/48/64/100` | `…Async(...).GetAwaiter().GetResult()` 同步等待异步，占用请求线程，池饥饿风险 | 接口异步化，或至少 `Task.Run` 包裹 |
| G1 | P1 | `Themes/Scoped.Chat.axaml:208/261`、`Scoped.AgentRun.axaml:159/209`（`IterationCount="Infinite"`） | 只要界面存在「运行中」bead / spinner，整窗持续出帧（跟随刷新率），空闲本可 0 帧 | 首 2–3 s 后退化为静态图标，或 8 fps 离散帧；接 `noMotion` 再给「空闲降帧」档 |
| G2 | P2 | `MarkdownView.cs:3139-3175`（`DrawTable` 只整表 `PushClip`） | 表格每帧把全部行 × 列录进绘制命令，靠 clip 丢弃；100×4 表 ≈ 800 draw/帧 | 用行顶前缀和求可见行区间，只画可见行 + 余量 |
| G3 | P2 | `MarkdownView.cs:2902-2938`、`:1846-1853` | 流式期间每次行文本变化整行 `InvalidateVisual` → 整块可见 Markdown 重新录制（含表格 / 代码扫描） | 尾部块单独成子视觉只失效尾部，或已封口块复用 `RenderData` |
| M1 | P1 | `SessionStreamViewModel.cs:1570-1585/1604-1633` | 预取页（`TranscriptSlice` + 最多 400–800 条事件正文）与 `_earlierReadLog` 只在被消费或下次预取时替换，**会话切换 / 关闭不清理**，旧页与旧 log 无限期驻留 | `DetachRows` / 会话切换 / `FinishReplay` 清 `_earlierRead*`；预取加 TTL 或按内存压力丢弃 |
| M2 | P1 | `SessionRuntime.cs:1051-1083`、`MainWindowViewModel.cs:1395/1428` | 非活跃工作区释放行仍未实现（BACKLOG §2.13 会话驻留策略）：8 个驻留会话各持 `Rows`+`DisplayRows`+工具正文 | 复用 `RebuildDisplay`/`ReleaseDisplayRows`，按空闲阈值释放 `DisplayRows`，保留窗口起点与游标 |
| M3 | P2 | `MarkdownView.cs:76`（`LayoutKeep=48`）、`:1968-1996` | 已封口块的**高度缓存 `_heights` 对全部解析块常驻**（布局已裁、高度未裁） | `_heights` 按视口裁剪，未测块按估值重算 |
| M4 | P2 | `MarkdownView.cs:92-114/1516-1524/1647-1649` | `_entryCache` 与 `_entryByBlock` 同键双表，重解析时两份并存；`_images` 的 `ImageState` 持 `Bitmap` | 合并为一个字典；图片状态随块生命周期提前释放 |
| M5 | P2 | `Services/MarkdownParser.cs:199/236`、`MarkdownView.cs:1276-1289` | 「非前缀增长」整段重解析 + `ReplaceLines` + `NormalizeFull` 各生成一份完整字符串；6.8 KB 正文实测一次 57 MB 分配（`Rows.cs:800-802` 注释） | 迟到分片也走前缀快路径 |

落地顺序建议：C1 + C2 一批（改动面小、都在 UI 线程、收益直接），随后 C3/C6/C7 三处「无条件执行」一并门控，
再排 M1 + C8（同一段预取代码），其余按探针复测结果决定。

## 5. 维度 D：影响用户体验的功能缺陷

18 条（P1 8 / P2 10，无 P0）。每条都是「真实使用会踩到且代码可证实」，严重度按 阻断 / 烦人 / 损耗信任 三档。
基线里已明确不做或已修的（长帧、滚动稳定性、终端持久化、启动不恢复会话等）不重复登记。

| ID | 场景 | 证据 | 用户可见后果 | 严重度 | 级 |
|---|---|---|---|---|---|
| UX-01 | 鼠标停在长代码 / 宽表 / 公式块上滚轮 | `Controls/MarkdownView.cs:3555-3596`（`HMax>0` 时改 `HOffset` 并 `e.Handled=true`） | 会话流不滚，只做 3px 横向挪动；到边界后滚轮完全无响应，像卡死 | 烦人（高频） | **P1** |
| UX-02 | 回合中切到空工作区，或关掉最后一个运行中会话 | `Agent.cs:1636-1643` / `Runtime.cs:664-690` / `Agent.cs:1788-1815` 只调 `SetIdleStatus()`，不写 `IsBusy` | 空态页头写「没有打开的会话」，却仍显示停止键、发送提示变「排队」，点停止无反应 | 烦人 | **P1** |
| UX-03 | 左键点历史条目（= 原地替换当前会话） | `History.cs:744-765` + `Session.cs:28-61` 先清 `Rows`/`Queue`；失败不回滚（`SessionController.cs:590-595`）；行 ToolTip 无提示 | 当前对话消失、页签被改名；失败时只剩一条错误行；排队消息丢失 | 损耗信任 | **P1** |
| UX-04 | agent 启动失败时点新建 / 重启 | `Send.cs:940-973` 错误行写进已摘除的 runtime；`Agent.cs:2245` 先报「已重启会话」再 `CreateSessionAsync` 且忽略返回值 | 界面回空态且无任何提示；重启路径给假成功 | 损耗信任 | **P1** |
| UX-05 | 回合中点停止 | `Overlays.cs:173-192` 立刻置「已取消/就绪」；`GrokSessionState.cs:504-517` 只发 Notify 无 ack；`SessionController.cs:1017-1022` 迟到 update 照常入队；`:1338-1401` 立刻排空队列 | 界面说已取消，正文/思考/工具行继续冒；agent 可能仍在写盘；排队消息在 agent 未停时发进连接 | 损耗信任 | **P1** |
| UX-06 | 剪贴板被占用时复制消息 / 工具 JSON / 会话 ID | `MainWindowViewModel.cs:2717-2735/2754-2793`、`History.cs:598-610` 无条件 toast + 打勾；真正失败只在 `FlyoutLayout.cs:1616-1634` 留 `LastClipboardError` | 提示「已复制」，粘贴出来是旧内容；与应用内 Markdown 复制「复制失败」口径矛盾 | 损耗信任 | **P1** |
| UX-07 | 1366×768 首启 / 拔掉副屏后重启 / 拖窄到 900–959 | `LayoutStore.cs:31-33` 默认 1440×900；`MainWindow.axaml.cs:226-232` 构造期直接设几何；`LayoutPersistence.cs:166-174` 只校验宽度，`Position` 无条件写；全仓 `Screens` 0 命中 | 输入框落屏外无法发送；窗口恢复到不存在的显示器，像启动失败；窄窗回弹 | 烦人（小屏为阻断） | **P1** |
| UX-08 | 草稿非空或回合运行中点会话 × | `MainWindow.axaml:458-463` 无确认；`MainWindowViewModel.cs:1689-1699` fire-and-forget；`SessionRuntime.cs:1447` `DraftText` 仅内存 | 草稿不落盘不进历史，永久丢失；回合被强杀；无撤销 | 损耗信任 | **P1** |
| UX-09 | 选图超 10 MB / HEIC / 第 10 张 | `ComposerViewModel.cs:686-690/724-727` 只 `AddLog`；只有选择器本身抛异常才 toast | 对话框关掉后 chip 不出现、无提示，用户反复重试 | 烦人 | P2 |
| UX-10 | 草稿非空时点「编辑并重发」 | `MainWindowViewModel.cs:2701-2706` 直接 `InputText = user.Text` | 原草稿被静默覆盖，Ctrl+Z 也多半回不来 | 烦人 | P2 |
| UX-11 | 队列排空失败（leader 重连失败 / agent 已死） | `ComposerViewModel.cs:869-873` 文案固定；`SessionController.cs:1353-1390` 与 `Send.cs:1319-1348` 只写日志后 return | 排队条永远在，用户以为会自动发；无失败标识、无重试入口 | 损耗信任 | P2 |
| UX-12 | Super 模型不可用时发送 | `Superagent.cs:388-397` 先清 `InputText` + `DraftText` 再 `SendAsync`；`SuperagentSession.cs:250-263` 失败只 `AppendSystemAsync` | 输入被清空，原文无处找回 | 烦人 | P2 |
| UX-13 | 空工作区有草稿时手动休眠再唤醒 | `MainWindowViewModel.cs:1509-1513` 无 active session 也 `Succeeded=true`，`Draft` 未应用；`HibernationService.cs:129-135` 先 `Remove` 再判空 | 提示「已唤醒」，草稿永久丢失 | 烦人 | P2 |
| UX-14 | 点「已回收」会话 | `Agent.cs:1050-1081` 置 `Rehydrating` 但无 UI 投影；标签状态枚举无「恢复中」 | 数秒内毫无变化，再点被静默吞掉 | 烦人 | P2 |
| UX-15 | Worker 卡输入框按 Ctrl+Enter / Ctrl+Shift+Enter | `MainWindow.LayoutPersistence.cs:1415-1428` 无条件走主会话命令 | 发的是主会话草稿（常为空 → 无反应），worker 文本留在原处 | 烦人 | P2 |
| UX-16 | 导出 Markdown 时工作区只读 / 磁盘满 | `History.cs:862-882` 无 try/catch；`MainWindowViewModel.cs:686` 与 `Overlays.cs:304` 两个入口 | 点击后无提示、无文件；异常可能抛到 dispatcher | 烦人 | P2 |
| UX-17 | 同时驻留 ≥3 个工作区，反复 Ctrl+P | `QuickOpenService.cs:41` `MaxBuiltIndexes=2`、`:152-165` 把最旧 `Files` 置 null、`:110-150` 重建全扫 | 每次被挤出再回来都要重扫（数秒到十几秒），只能搜最近文件 | 烦人 | P2 |
| UX-18 | 深色主题 + `######` 六级标题 | `MarkdownView.cs:2279` 用 `Muted65`，合成 `#6e727c` 对 `#1b1d22` 约 3.4:1 | H6 比 H5 更浅，层级语义倒挂，低视力难读 | 烦人（轻） | P2 |

补充（coordinator 独立核对，未在 18 条内）：

- **关窗默认收进托盘且没有首次说明**：`MainWindow.Lifecycle.cs:97-107` 默认 `e.Cancel=true` + `Hide()`，
  只有代码注释说明「点托盘图标回来」，用户第一次点 × 会以为已退出，而 agent 还在跑、还在花额度。建议首次关闭显示一次性提示。
- **崩溃转储从不面向用户**：`Services/CrashDump.cs` 会写 `crashes/*.json` + minidump，但全仓只有 `Program.cs:182` 一处引用，
  启动时既不提示上次崩溃，也不提供「打开转储目录」。配合 UI-09（无行级错误边界），用户看到的是窗口直接消失。

## 6. 维度 E：成熟 agent 必备能力缺口

21 项能力逐条判定：**已有 3 / 部分 14 / 缺失 4**。判定口径：已有 = 产品级实现且主路径可用；
部分 = 有实现但缺关键一环，或只覆盖 Super / 只覆盖 ACP 一侧；缺失 = 无实现或无产品入口。

| ID | 能力 | 判定 | 级 | 缺口 |
|---|---|---|---|---|
| A01 | 模型 / 供应商切换与 fallback | 部分 | P1 | 可切模型，无跨模型 / 跨供应商 fallback 链，无配额降级；换模型会清空 `ChatClientAgentSession` |
| A02 | 上下文管理、自动压缩、token 预算 | 部分 | P1 | Super 压缩完整（70% 触发、90% 同步压缩、工具折叠→摘要→截断），ACP 完全依赖 agent；无客户端预算与手动压缩入口 |
| A03 | 系统提示与规则文件（AGENTS.md） | 部分 | P1 | 只有全局 `~/.chatacp/AGENT.md`，无仓库 / 子目录层级与 UI |
| A04 | 工具权限、沙箱、审批粒度 | 部分 | **P0** | 审批与路径守卫细，但无 OS / 容器沙箱、无网络与只读档、无长期授权与审计 |
| A05 | Hooks（agent 生命周期） | 缺失 | P2 | 只有进程退出 hook，无 before/after 回合、工具前后钩子 |
| A06 | 检查点 / 回滚（文件级） | 部分 | P1 | 回合级影子 Git 完整，但仅 Git 工作区、仅文本文件；无会话 rewind |
| A07 | 多 agent 编排与子代理 | 已有 | P2 | 缺 per-worker worktree 隔离与能力模式 |
| A08 | 任务计划与 TODO | 已有 | P2 | 计划不入库、TODO 无依赖图 |
| A09 | 长时运行与断点续跑 | 部分 | P1 | 自动化与队列可持久化，交互回合进程崩溃后不能自动续跑 |
| A10 | 会话检索与语义记忆 | 部分 | P1 | 只按标题搜会话；记忆只读且字面检索，无全文 / 向量 |
| A11 | 成本与用量可视化 | 部分 | P1 | token 与 cache 命中可见，无货币成本、无跨会话账单、无预算告警 |
| A12 | 可观测性（轨迹 / 导出 / 回放） | 已有 | P2 | 缺 OTel / 指标导出与确定性回放 |
| A13 | 评测与回归 | 部分 | P1 | 单测与 UI 探针强，无 agent 质量评测集与提示词回归 |
| A14 | 离线与错误降级 | 部分 | P1 | 有重试与传输回退，无离线模式 / 本地降级 / 离线队列 |
| A15 | 密钥与隐私 | 部分 | **P0** | 密钥明文落 `agents.json`，无 DPAPI / 凭据库；`read_file` 无密钥文件拒绝表 |
| A16 | 扩展与插件 / MCP 市场 | 缺失 | P1 | 只注入 COAX 自有 MCP，无用户 MCP 注册表、OAuth、插件市场 |
| A17 | IDE 集成与 LSP / 诊断 | 部分 | P2 | 有文件树 / SCM / diff，无编辑器、无 LSP，诊断恒为空 |
| A18 | 多模态输入 | 部分 | P2 | 只支持图片，无 PDF / 任意文件附件，无音视频 |
| A19 | 语音 | 缺失 | P2 | 无 STT / TTS |
| A20 | 国际化与无障碍 | 部分 | P2 | 无障碍做得较完整，i18n 为零（硬编码中文） |
| A21 | 协作与共享 | 缺失 | P2 | 只有 Markdown 导出与飞书单向推送，无共享会话 / 评论 / 在场 |

两条 P0（安全评审硬门槛）：

- **A04 无沙箱**：agent 进程以当前用户权限运行，`GrokTerminalPolicy` 只约束 `cwd` / `env` / `useShell`，命令本身可越出工作区；
  `--always-approve` 与 worker 自动批准叠加时，提示注入可直接落盘。落地：`GrokLaunchProfile` 加 `--sandbox` 透传位 +
  `Services/SandboxPolicy.cs`（read-only / workspace / strict 三档）+ `ConfirmPolicy` 的「记住授权」（带 TTL、可撤销、写 Inspector）。
- **A15 密钥明文**：`~/.chatacp/agents.json` 明文 JSON、无 ACL；工作区内 `.env` / `*.pem` / `id_rsa*` 可被 `read_file` 读走并发给模型。
  落地：`Services/Secret/SecretStore.cs`（Windows DPAPI / Credential Manager，macOS Keychain），`agents.json` 只存 `apiKeyRef`，
  首次加载迁移旧明文；`SuperagentPaths` 增 `SecretDenyList` 返回 `SECRET_FILE_BLOCKED` 并写审计。

三条结构性建议（比单点补丁更省后续成本）：

1. 抽 `Services/ContextPolicy.cs`：窗口、预警阈值、压缩开关、保留回合数统一读 `agents.json`，Super 与 ACP 共用（解决 A02 + A09 的预算面）。
2. 抽 `Services/ModelRouting.cs`：错误分类 `auth | quota | retryable | fatal` + fallback 链 + 降级时插一条 `SystemRow` 说明（A01）。
3. 抽 `Services/SessionResume.cs`：崩溃后「续跑」与 A 维度的 session-recovery 共用一个编排入口（A09 + A1）。

口径说明：`done/2026-12-16-superagent-grok-build-parity.md` 曾把 hooks / 插件 / 沙箱判为「Super agent 不需要」，
那是按 Super 角色划的；本表按「COAX 宿主」整体划，两者不矛盾，但需要在 BACKLOG 里区分口径，避免后续再被当成已裁决项。

## 7. 汇总 TODO（按优先级）

计数：五维共 72 条（A 12 / B 22 / C 20 / D 18 + 补充 2 / E 21，含交叉重复项）。
去重后落成下表的 **34 项动作**：P0 4 项、P1 19 项、P2 11 项。
每条动作都写明「改哪里」与「怎么算完成」，验收统一走 `build.ps1 -Dev -Fast`（0 warning / 0 error）+
定向单测 + 零额度 mock 探针；需要真机的在 §9 单独列。

### 7.1 P0（安全与主链路，先做）

| # | 动作 | 关联 | 落点 | 验收 |
|---|---|---|---|---|
| 1 | 密钥出明文：`agents.json` 只存 `apiKeyRef`，实际值进 DPAPI / Credential Manager，首次加载迁移旧明文并清空原字段 | E-A15 | 新增 `Services/Secret/SecretStore.cs`；`Services/SharedConfig.cs:48/183-215` | 迁移用例（旧明文 → 新引用 → 读回一致、原字段为空）；`AtomicFile` 写配置时设当前用户 ACL |
| 2 | 密钥文件拒绝表：`.env` / `*.pem` / `*.key` / `id_rsa*` / `.npmrc` 默认不可被 agent 读取，命中返回 `SECRET_FILE_BLOCKED` 并写审计 | E-A15、E-A04 | `Services/Superagent/SuperagentPaths.cs:14`、`HostFileService` | 拒绝路径单测 + 一条 mock 会话尝试读取被拒 |
| 3 | 沙箱三档（read-only / workspace / strict）落到 `agents.json` 并透传 `--sandbox`；`ConfirmPolicy` 增「记住授权」（TTL + 可撤销 + 写 Inspector） | E-A04 | `Coax.Acp/GrokLaunchProfile.cs:76-80`；新增 `Services/SandboxPolicy.cs` | 三档各一条拒绝/放行单测；撤销后立即生效 |
| 4 | UI 线程同步读文件止血：`HiddenEarlierCount` 按 `(log, cursor, RowWindowStart)` 缓存，`LinesBefore` 非精确时返回索引下界不再读盘；`NotifyEarlierChanged` 拆成纯失效 + 显式预取 | C1、C3、C8、UI-04 | `SessionStream/SessionStreamViewModel.cs:147-210/611-613`；`Services/GrokTranscriptLog.cs:907-951` | 流式 30 s 采样：`LinesBefore` 读盘次数 0、属性通知数下降；fold 探针 36/36 不回退 |

### 7.2 P1（体验与主功能，做完 P0 立即接）

| # | 动作 | 关联 | 落点 | 验收 |
|---|---|---|---|---|
| 5 | 整窗重建改一次批量通知：`DisplayRows.Clear()`+逐行 `Add` 换 `AddRange`（必要时差异通知），避免 `Reset` 全表高度剪枝 | C2 | `SessionStreamViewModel.cs:1381-1383`、`SessionRuntime.cs:907-919` | 400 行重建：`CollectionChanged` 1 次、长帧数不增 |
| 6 | 无条件执行的三处门控：`TrimLayouts` 只遍历已建布局、`UiAllocStats` 默认关闭、`BackdropGlass` 的 A/B 环境变量提 `static readonly` | C4、C6、C7 | `Controls/MarkdownView.cs:1977-1996`、`Services/UiAllocStats.cs:33-41`、`Controls/BackdropGlass.cs:173-184` | `code-block` / `diff-5k` 探针不回退；`Environment` 调用计数为 0 |
| 7 | 大块绘制按视口裁剪：代码块行顶前缀 + 二分，表格只画可见行 | C5、G2 | `MarkdownView.cs:3067-3102/3139-3175` | `code-block` `paintMs` 下降；5k 行 fence 首帧不超阈值 |
| 8 | 预取与会话切换的生命周期：`DetachRows` / 切换 / `FinishReplay` 清 `_earlierRead*`，预取加 TTL | M1、C8 | `SessionStreamViewModel.cs:1570-1585/1604-1633` | 连切 8 个会话后 `priv` 与 `sessions/rows` 不单调上涨 |
| 9 | 滚动不被块吞掉：普通滚轮不处理横向，只在 Shift+滚轮或拖动横条时改 `HOffset`，且到边界不 `Handled` | UX-01 | `MarkdownView.cs:3555-3596` | 鼠标停在 5k 行代码块上滚轮，会话流位移 > 0；横向条仍可用 |
| 10 | 忙碌态单一收口：`SetIdleStatus` / `RestoreSessionSurface` / 关闭最后一个会话统一执行 `IsBusy = runtime?.Busy == true` | UX-02 | `Agent.cs:1636-1643/1788-1815`、`Runtime.cs:664-690` | 回合中切空工作区：停止键隐藏、`SendTip` 回「发送」、点停止无副作用 |
| 11 | 历史载入不再原地替换：改为新标签打开（或先确认），失败保留原 `Rows` / `Queue` 并回滚身份 | UX-03 | `History.cs:744-765`、`Session.cs:28-61`、`SessionController.cs:516-529/590-595` | 单击历史行后原会话仍在；mock 让 `session/load` 失败，原对话与队列完整 |
| 12 | 启动失败可见且不假成功：错误行投影到发起工作区，`AddAction("已重启会话")` 移到成功之后，`NewSessionInContextAsync` 检查返回值 | UX-04 | `Send.cs:940-973`、`Agent.cs:2245-2249`、`Superagent.cs:346-350` | `--agent-path` 指向不存在 exe：点新建/重启出现 toast + 错误行 |
| 13 | 取消语义显式化：取消后进「停止中」，迟到 update 标记为已取消，队列等 agent 确认或超时再排空 | UX-05 | `Overlays.cs:173-192`、`SessionController.cs:790-804/1017-1022/1338-1401` | mock：cancel 后不入队新正文、队列不动；超时后回 idle 并提示 |
| 14 | 复制按结果反馈：`CopyRequested` 回传 bool/事件，失败 toast「复制失败」、不打勾 | UX-06 | `MainWindowViewModel.cs:2717-2735/2754-2793`、`History.cs:598-610` | 用 `InMemoryClipboardService` 失败桩：无「已复制」、显示失败 |
| 15 | 窗口几何感知屏幕：启动按 `Screens.All` 工作区求交并夹取，`<960` 也持久化，位置在离屏时居中 | UX-07 | 新增 `Services/WindowPlacement.cs`；`LayoutStore.cs:31-33`、`LayoutPersistence.cs:166-174` | 模拟 1366×768 与副屏移除：窗口完整可见、输入框可见 |
| 16 | 草稿不再丢：关闭会话 / 休眠 / Super 发送前三处保护（确认或落盘/回填），`ApplyPending` 先判空再 Remove | UX-08、UX-10、UX-12、UX-13 | `Agent.cs:1763-1815`、`HibernationService.cs:129-135`、`Superagent.cs:388-397`、`MainWindowViewModel.cs:1509-1513` | 四条路径各一例：草稿可恢复或明确提示 |
| 17 | 列表身份与虚拟化：先抽 `KeyedCollectionSync`，SCM / Todo 改按 key 就地合并；再把 SCM 变更列表与 Todo `Done` 换成虚拟化面板 | UI-06、UI-05 | 新增 `Services/Ui/KeyedCollectionSync.cs`；`SourceControlPanel.axaml:212-217/278`、`TodoPageView.axaml:106/174/233/309` | 1000 行变更 + 500 条 Done：首开行容器数 ≈ 视口、滚动与选中不跳 |
| 18 | 两处 debounce + 取消：`OnChangesChanged` 加 150–300 ms 重尾防抖；`RefreshMentions` 加防抖 + CTS 并复用 `QuickOpenService` 索引 | UI-07、UI-08 | `SourceControlViewModel.cs:95-98`、`ComposerViewModel.cs:88-97/993-1016/1064-1101` | 一个回合内 `git status` 调用 ≤2；键入 6 字符只跑 1 次扫描 |
| 19 | 行级错误边界 + Dispatcher 兜底：`RowErrorBoundary` 装饰器把抛异常的 DataTemplate 降级成错误行；订阅 `Dispatcher.UIThread.UnhandledException` 记转储 + toast | UI-09、D-补充 | 新增 `Controls/RowErrorBoundary.cs`；`Program.cs:265` 附近；`Services/CrashDump.cs` | 注入抛异常的 DataTemplate：只坏一行、窗口存活；启动时提示上次崩溃 |
| 20 | 乐观发送可回滚：失败时给那条 `UserRow` 标记「未送达」并提供重试，不清空输入上下文 | UI-14、UX-11 | `Send.cs:1039-1091/1170-1181`、`Rows.cs:3053` | mock 注入发送失败：行显示未送达 + 重试成功 |
| 21 | ACP 上下文预算与手动压缩：抽 `ContextPolicy`（窗口、预警、压缩开关、保留回合），给 ACP 会话加 `CompactAsync` 入口与命令 | E-A02、E-A09 | 新增 `Services/ContextPolicy.cs`；`ContextBudget.cs:57-66`、`GrokSessionState.cs:715-732`、`CoaxCommandRegistry.cs:436` | 设置窗口后用量环分母变化；手动压缩产出压缩卡 |
| 22 | 会话恢复编排：回合终态错误 → 导出 → 新会话 → 注入继续；与崩溃断点续跑共用入口 | A1、E-A09 | 新增 `Services/SessionRecovery.cs` + `Services/SessionResume.cs`；`SessionController.cs:962/977-985` | mock 注入终态错误：自动导出并继续；`maxConsecutive` 达上限给说明 |
| 23 | 原生提问接管：`_x.ai/ask_user_question` / `x.ai/ask_user_question` 两种 wire 形态都解析，回 typed outcome，无 handler 回 `cancelled`；提问卡加 10 min 超时 | A2、A4 | `Coax.Acp/Grok/GrokSessionState.cs:899-967`、`MainWindowViewModel.Session.cs:1619-1653` | mock 投递两种形态各一次：不出现 `missing field outcome`；超时后回合回 idle。**已完成（2026-12-28）**：`probe.ps1 shot ask-user -Full` 7/7，超时由单测覆盖 |

### 7.3 P2（成熟度与结构，按需排期）

| # | 动作 | 关联 | 落点 | 验收 |
|---|---|---|---|---|
| 24 | 页签判别式 + 切页动效：9 个 bool 收成一个枚举，面板改一个 `ContentControl` + `TransitioningContentControl`，副作用移出 setter | UI-02、UI-03 | `DetailsTabsViewModel.cs:85-145/441-457`、`MainWindow.axaml:1532/1608/1821` | 新增一个页签只动 1 处；切页有统一 120 ms 淡入 |
| 25 | reduce-motion 与字号缩放：通配 `Window.noMotion Control` 清 `Transitions`；`≥11px` 的 217 处 `Setter Value` 接 `TextScale`（或给白名单加计数断言防漂移） | UI-11、UI-12 | `Themes/CoaxControls.axaml:2025-2071`、各 `Scoped.*.axaml`、`B4bDesignTokenTests.cs:156-179` | 关动效后无任何过渡；150% 文本缩放下同面板字号一致 |
| 26 | 样式收敛进 `ControlTheme`：气泡 / 状态胶囊 / 珠 / 竖轨 221 个重复选择器先合并 | UI-13 | `Scoped.Chat.axaml`、`Scoped.Details.axaml` | 重复选择器数降为 0（脚本对照） |
| 27 | 窗口 VM 拆窄宿主：6 个 Host 接口按子域切成「服务 + 窄宿主」，跨面板刷新走 Messenger | UI-01 | `MainWindowViewModel.cs:313/1640-1665/2130-2151` | 子 VM 可脱离窗口构造；窗口 VM 行数下降 |
| 28 | 列表与派生状态基元：派生属性挂 `[NotifyPropertyChangedFor]`，`NotifyMainPanels` 去掉副作用，面板注册表收成一份声明表 | UI-03、UI-04、UI-22 | `MainWindowViewModel.cs:83-94/2372-2384`、`TodoPageViewModel.cs:345-356`、`WorkspaceState.cs:161/166/179/202/218` | 新增派生属性 / 新增面板都不再需要人工名单 |
| 29 | `@` 提及与命令面板的稳定 key、`@` 引用扩展到技能 / 插件 | UI-08、UI-18、`BACKLOG.md` §2.7 | `ComposerViewModel.cs:993-1101`、`QuickOpenViewModel`、`AgentCatalog` | 键击 6 次只扫一次；面板选中不跳 |
| 30 | 模型 fallback 与错误分类：`auth / quota / retryable / fatal` + 备用模型链 + 降级插 `SystemRow` | E-A01 | 新增 `Services/ModelRouting.cs`；`AnthropicMessagesChatClient.cs:639-728`、`SuperagentSession.cs:142-157` | 主模型 429 时自动切备用，会话流可见降级说明 |
| 31 | worker 池恢复与 `contextWindow` 覆盖：`workers.lastUsed` 恢复 + `workers` 工具回包 `restoring`；`agents.json` 增 `contextWindow` | A8、A9 | `WorkerPool.cs:51-60`、`ContextBudget.cs:57-66` | 重启后 worker 面板恢复上次那套；窗口分母按配置生效 |
| 32 | 审批与提问的身份化：`PendingPermissions` 改 `ToolCallId` 键；审批卡按 `toolCallId` 去重 | A3 | `MainWindowViewModel.Session.cs:1500/1566/1582`、`Coax.Acp/GrokModels.cs:358-386` | 两条同标题并发请求各自结算，不互相顶掉 |
| 33 | 协议面补齐：`session/resume` 优先 + 回退 load、`auth/logout` 与 api-key、`automation_*` 三个 MCP 工具 | A5、A6、A7 | `Coax.Acp/GrokSession.cs:563-590`、`Services/McpBridge.cs:604-695` | 能力位存在时续接不重放；登出可用；agent 能自建一条 cron |
| 34 | 视觉与文案一致性：H6 对比度提到 ≥4.5:1；首次关窗提示「仍在托盘运行」；导出失败 toast | UX-18、D-补充、UX-16 | `MarkdownView.cs:2279`、`CoaxPalette.cs:373`、`Lifecycle.cs:97-107`、`History.cs:862-882` | 对比度脚本通过；首次关闭出现一次性提示；只读工作区导出出现失败 toast |

## 8. 与既有台账的关系

### 8.1 已有登记、本轮只补证据（不重复立项）

| 本轮条目 | 既有落点 | 关系 |
|---|---|---|
| M2 非活跃工作区释放行 | `BACKLOG.md` §2.13「会话驻留策略」 | 同一条；本轮补出「预取页与旧 log 不清理」的独立泄漏点（M1） |
| E-A09 长跑 / 断点续跑 | `BACKLOG.md` §2.16 S3、§2.13 P5 | 断点续跑本身未登记，长跑读数缺口已登记 |
| E-A02 上下文预算 | `BACKLOG.md` §2.9（B1 压缩已落地） | Super 侧已落地，ACP 侧手动压缩与预算未登记 |
| C11 终端 ticker / C10 TODO 轮询 | `BACKLOG.md` §2.18 B3（热路径性能批次） | 同族，本轮给出具体行号与门控建议 |
| UI-05 未虚拟化列表 | `done/2026-11-26-coax-defect-audit-r26.md` §2（只修了 Agent 运行页） | 当时只修一处，SCM / Todo 仍全量实例化 |
| A1 session-recovery | `done/2026-11-20-chatacp-latest-commits-parity.md:639-642` `F-REC-1/F-REC-2` 标「缺失」 | 已登记过但没进 BACKLOG，本轮升级为 P1 |
| UI-01 巨型上下文 / UI-03 派生扇出 | `done/2026-12-10-coax-refactor-plan.md` §2.3 剩余步骤、`BACKLOG.md` §2.19 P2-1 / P2-2 | 同源；本轮给出前端等价口径与量化证据 |

### 8.2 已明确不做、本轮维持

`BACKLOG.md` §4「明确不做」的条目（字体子集化、Super 的沙箱 / Hooks / 插件 / Dashboard、`Microsoft.Agents.AI.Workflows`、
MarkdownView 编辑能力、dsh 本体、文件面板页签拖拽等）本轮不推翻。唯一需要标注口径的是 E-A04 / A05 / A16：
旧结论是「Super agent 角色不需要」，本轮按「COAX 宿主整体」重新划为缺口，两条口径并存，落地前需要在 BACKLOG 里写明适用范围。

### 8.3 已抽样核对、确认无缺口（防止下轮重复立项）

ChatACP 侧：终端 tombstone（TTL 5 min / 64 条）、图片预算（8 张 / 10 MiB + 超限放回草稿）、系统代理注入（注册表 + 30 s 缓存）、
exit_plan_mode 审批卡（含 feedback / plan 摘要）、队列可编辑可取消、压缩卡与记忆合并、文件引用行号解析、
会话列表离线兜底（磁盘 `SessionDiscovery`）、斜杠命令 / `available_commands_update`。

前端实践侧：批量合并、时间切片、非等高虚拟化、冻结保持、窄接口 + Messenger、主题 token、编译绑定、
转换器单例、快捷键单一真源、崩溃取证、探针隔离、动效开关、live region（详见 §3 末）。

## 9. 未验证 / 需补测清单

本文件所有「未实测」条目的统一补测口径：能走零额度 mock 的用 `run.ps1 -Shot` 与 `scripts/agent/probe.ps1 shot <场景> -Full`，
必须真机的写清「需要人看屏幕」。

| 待测项 | 口径 | 关联条目 |
|---|---|---|
| UI 线程文件读的实际频率与耗时 | 流式期对一个 >50 MB 会话采样 `LinesBefore` 调用次数与总耗时（诊断计数 + 小时日志） | C1、C3 |
| 整窗重建的集合通知数与帧影响 | 400 行窗口 `FinishReplay` 一次，记录 `CollectionChanged` 次数与长帧数 | C2 |
| 5k 行代码块每帧迭代与 `paintMs` | 沿用 `code-block` 场景，A/B 对比行顶前缀二分 | C5、G2 |
| 无限动画的出帧与 GPU 占用 | 运行中 bead 存在 / 不存在的 60 s 采样（`COAX_PROBE_PERF=1`） | G1 |
| 预取页与会话切换后的驻留 | 连续切 8 个会话，读 `priv` 与 `sessions/rows/bytes` 小时日志 | M1、M2 |
| SCM / Todo 首开耗时与实例化数 | 1000 行变更 + 500 条 Done，记录首次 `Measure` 时间与行容器数 | UI-05、UI-06 |
| `@` 提及的键击成本 | 大仓库键入 6 字符，记录目录遍历次数与线程数峰值 | UI-08 |
| 行模板异常的真实传播路径 | `#if COAX_PROBE` 注入一次抛异常的 `DataTemplate`，确认是否整窗退出 | UI-09 |
| `ComboBox` 弹层与 `FocusTrap` 冲突 | 一次键盘操作取证（隐藏桌面 PostMessage 无效，需人造焦点路径） | UI-16 |
| 文本缩放一致性 | 150% / 200% 下同面板字号实际像素对照 | UI-12 |
| 尺寸恢复与多显示器 | 拔插副屏 / 改分辨率后重启，窗口是否回到可见区 | D 维度 |
| 提问卡超时后的回合状态 | mock 注入 elicitation 不回答，等 10 min 后确认状态机回到 idle | A4 |
| `ask_user_question` 原生路径覆盖率 | 真实 grok 会话触发一次原生提问（而非 MCP `ask_user`），看是否报 `missing field outcome` | A2 |
| 并发行审批卡互顶 | mock 同时投递两条同标题不同 `toolCallId` 的权限请求 | A3 |
| `session/resume` 能力位与收益 | 真实 grok 1.x `initialize` 回包读能力位；对比续接的 agent 侧重放字节数 | A6 |
