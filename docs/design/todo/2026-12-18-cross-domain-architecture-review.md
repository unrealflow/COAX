# COAX 跨领域架构评审与缺陷排查

> 状态：实施中（2026-12-18 评审；B0 已完成并通过复审；B1-A 已实施（B1-1、B1-2 与 B0 放宽项收口）；B1-B 已实施（B1-3、B1-5 与前批残留 P2 收口，2026-12-19）；B1-C 已实施并通过复审整改 b1c-fix-2（B1-4 P-02…P-06、`Agents` 只读缓存与残留 P2-01…P2-11 收口，2026-12-19）；B2-A 已实施并通过复审整改 b2a-fix-2（B2-1、B2-2，2026-12-19）；B2-B 已实施（B2-3、B2-4：C-05…C-07、T-01…T-03，2026-12-19）；B2-5…B2-8 与 B3–B4 待实施）

本评审以只读静态证据为唯一依据，从 Web、桌面客户端、小程序、游戏、终端、Agent 与持久化等领域的外部工程经验出发，重新审视 COAX 桌面端（`desktop/Coax.Desktop`、`desktop/Coax.Acp`、`desktop/Coax.AcpHost`）及配套 `server/ChatACP.WorkerServer.Core` 的已有设计，给出架构调整建议、缺陷排查清单与**只针对已有功能**的优先级路线图。全文不新增功能，所有建议均落在已有能力的正确性、安全边界、稳定性、性能与可维护性上。

## 0. 结论摘要

COAX 的工程底座在同类桌面 Agent 客户端中处于较高水准：自绘虚拟化会话流、纯 `TextLayout` 单控件 Markdown 渲染、8 ms UI 时间片调度、单一内存常量源、有界图片缓存与租约、后台 GC 收口、进程外 PTY 宿主、NativeAOT 发布与完整的探针反馈环均已落地，并有 131 个 `.cs` 测试文件与逐轮设计档案支撑（2026-12-19 实测）。本轮评审的问题集中在**边界与一致性**，而非能力缺失：

1. **授权门禁与副作用脱节（P0）**：`automation.create` / `automation.run` 免审批即可写入并触发携带任意 `script` / `precheck` 的作业；`session.delete`、`automation.delete`、`workflow.delete`、`todo.delete`、`chat.reject-hunk` 同时标记 `Destructive: true` 与 `RequiresApproval: false`；`SuperagentTools` 固定以 `approved: false` 调用注册表。模型或自动继续轮可在无用户确认下删除会话、删除任务或执行本机命令。
2. **共享配置可能被抹除（P0）**：`SharedConfig.Save` 直接 `File.WriteAllText` 且无跨进程锁；`Load` 在解析失败时静默回退空对象，随后任何保存都会用空根覆盖磁盘，`~/.chatacp/agents.json` 等与 ChatACP 共享的配置存在丢失风险。
3. **本地信任边界呈点状分布（P1）**：MCP 终端读取开关在 `McpToolSurface` 侧可绕过且 `tools/call` 不过滤；宿主工具桥的读 / 列 / 建目录 / 执行 `cwd` 不做工作区约束；BrowserCdp 使用 `--remote-allow-origins=*` 且接受任意绝对输出路径；MCP / AcpHost / 单实例管道在 ACL、token 传递、鉴权实现上互不一致；终端旧路径的 OSC 52 可直接覆盖系统剪贴板，OSC 8 链接表无上限。
4. **会话回合独占与队列并发（P0）**：`DrainQueueAsync` 可多入口并发重入，出队先于发送且失败不回滚，`ConfigureAwait(false)` 后在池线程读写绑定 `Queue`（C-16）；`SendAsync` 忙碌检查与 `Busy = true` 之间隔着 `await`，回合尾在线程池读写绑定状态（C-17）。连发、排空、自动继续与宿主注入可并发开启同一会话的多个回合，排队消息可能重复发送或丢失。
5. **会话与并发正确性（P1）**：`GrokSession.CancelAsync` 按 method 清空全部 pending，多会话共享连接时误取消其他会话；回放抑制窗每帧顺延 2 秒，持续流量下会长期吞掉实时更新；`SuperagentSession.SendAsync` 的忙碌检查与 `Busy=true` 之间存在竞态；`AcpHostTransport.ConnectAsync` 对确定性错误重试 40 次；`PendingUpdateQueue` 软上限（8 MiB）高于硬上限（6 MiB），背压与溢出顺序倒挂；`SessionRuntime` 裁剪存在 O(n²) 与逐行 `CollectionChanged`；`UiWorkScheduler` 的 `Requeue` 会重置老化，低档长任务无法插队。
6. **持久化协议五套并存（P1）**：`SharedConfig` 裸写、`LayoutStore` 固定 `.tmp` 且吞异常并永久 `WasCorrupt`、`SessionArchiveStore` 无锁读改写、`SuperagentStore` 无锁读改写并反复隔离同一路径；`AtomicFile` 已具备 GUID 临时文件 + `Flush(true)` + 换名重试 + 锁文件 + 损坏隔离（B0-2），仍缺字节 / 流重载、rev 校验、schema 版本与「锁内读改写 + rev 重试」组合入口，`MoveWithRetry` 为同步 `Thread.Sleep` 退避；`WritePipeline` 直接 `File.WriteAllBytes` 覆盖目标文件；`TaskRunner` 的验证输入与日志写入工作区 `.chatacp/validation/` 且无轮转。上述 P-02…P-06 与 `Agents` 只读缓存已在 B1-C（B1-4，2026-12-19）收口。
7. **终端与 UI 工程卫生（P1/P2）**：`PtyOutputFanout` 每个读端使用无界队列；`TerminalHost.SendAsync` 持 `_gate` 同步阻塞写并阻塞 `Resize`；ConPTY 启动失败路径泄漏 `hpc` 等句柄；`MainWindow.*Probe.cs` 与 `Evidence.cs` 共 35 个文件、23,596 行编入生产程序集；`Program.cs` 的参数解析存在双份清单漂移；可访问性仅在少数控件上有 `AutomationPeer` 与 `LiveSetting`。
8. **会话生命周期与持久化 / 调度边界（P1）**：`CreateAsync` 失败不停进程、不移除、不解绑（C-20），在 `ConfigureAwait(false)` 后写 UI 绑定状态且首次服务启动失败不重试（C-21）；`LoadAsync` 先 `session/cancel` 再登记归属，`ClaimLeaderSession` 落到活动工作区归属表（C-22）；休眠仅释放当前工作区、草稿不校验会话、`Hibernating` 可能卡死（C-23）；空闲回收无单飞且与发送 / 激活竞态（C-24）；`MemoryGuard` 等会话键用工作区局部 `LocalId`，跨工作区撞名（C-25）；`PendingUpdateQueue` 在锁内同步读写磁盘与解析 JSON（C-18）且生产路径未 `Dispose`、`Clear` 与背压等待者竞态（C-19）。
9. **UI 渲染热路径与生命周期（P1）**：`RebuildDisplay` 漏调 `TruncationRow.Detach()` 导致订阅与对象图滞留（U-07）；选区拖拽每次指针移动全树扫描并清空全部选区、`_adapters` 只增不减、锚点行被回收后选区静默冻结（U-08）；流式表格整表重建、每次 `OnParsed` 清选区、每片正文全量 `Strip` / `Split`（U-09）；`ModelRunSource` 反向线性查找、命中测试三次遍历全部布局、每次指针移动新建 `Cursor`（U-10）；折叠 / 隐藏的 `MarkdownView` 仍随分片重建（U-11）；`ReleaseParsedState` 漏清 `_blockIndices` 与悬停 / 拖拽状态，`RestartImages` 不 `Dispose` 图片租约（U-12）。
10. **UI 布局、设计系统与用户理解（P1/P2）**：折叠 rail、展开侧栏与 Chat 顶栏三处重复同一组入口且两态位置不同（`MainWindow.axaml:178-265`、`:331-395`、`:663-686`）；同一动作存在「新建会话 / 新会话 / 新 agent / 新建对话」多种叫法，界面混用 `GOAL` / `MODEL` / `REASONING EFFORT` / `Chat` / `Trajectory` 等英文标签；设置卡 640×560 为单一滚动区、无搜索与分组，开关行直接暴露 `auto-continue` / `primary 创建锁` / `allow` / `elicit` / `--always-approve` / `stale-write` 等配置键与实现参数，底部诊断事实表列出 `宿主专用键`；快捷键一览 25 条遗漏 `Ctrl+R`、`Ctrl+Enter`、`Ctrl+Shift+Enter` 与终端 `F3` / `Shift+F3` / `Ctrl+Shift+↑↓`，命令面板不显示键位且页脚暴露 `MainWindow.OnKeyDown`；空态与页头直接给出 `agents.json` / `tasks.json` / `coax-channels.jsonc` 与「ChatACP 的脊柱行」等内部术语；TODO / 自动化 / 通知渠道删除无确认，与会话删除的确认条不一致；9–10.5px 小字号与 57 处硬编码色值偏离主题资源约定（X-01…X-15，详见 §3.10、§4.7）。

**建议顺序**：先完成 5 条 P0（授权门禁、破坏性命令、共享配置、回合独占与队列重入 C-16 / C-17），再统一本地信任边界与持久化协议，随后处理会话正确性、会话生命周期与队列 / 终端阻塞，再做 UI 渲染热路径与局部性能，最后做架构收口；UI 文案与术语、设置面板、快捷键清单与破坏性操作确认并入 B2–B4 的 X 系列与既有批次同批验收。详细路线见 §5。

## 1. 范围、方法与证据口径

### 1.1 评审范围

| 范围 | 说明 |
|---|---|
| `desktop/Coax.Desktop` | 328 个 `.cs` 文件、138,798 行；27 个 `.axaml` 文件；`Views/MainWindow*.cs` 41 个文件共 29,352 行，其中探针 / 取证类 35 个文件共 23,596 行；`MainWindow.axaml` 4,544 行 / 315,018 字节 |
| `desktop/Coax.Acp` | `GrokSession`、`TranscriptRecorder`、`Host/AcpHostTransport`、`GrokTerminalBridge`、`GrokFsBridge`、`SessionMemoryBudget`、`ToolOutputStore` |
| `desktop/Coax.AcpHost` | `Program`、`McpRelay`、`CuaSession` |
| `server/ChatACP.WorkerServer.Core` | `Acp/AcpClient`、`Workers/WritePipeline` |
| `docs/design` | `README.md`、`BACKLOG.md` 与近期 `done/` 文档（`2026-12-10-coax-refactor-plan.md`、`2026-12-18-grok-leader-close-unused-sessions.md` 等） |

### 1.2 取证方式

1. **主评审直读**：对入口、调度、会话、持久化、终端、本地桥、可访问性相关文件逐段读取并记录行号。
2. **四个视角的并行只读审计**（不改文件、不运行构建 / 测试）：
   - UI 渲染架构审计（已完成，输出 14 条发现与 5 条架构观察；关键证据由主评审直读复核后并入 U-07…U-20）；
   - 会话并发架构审计（已完成，输出 15 条发现与 5 条架构观察；关键证据由主评审直读复核后并入 C-16…C-28，与既有条目的重叠部分已合并）；
   - 终端与安全边界审计（已完成，输出 15 条发现与 5 条架构观察；关键证据由主评审逐条复核）；
   - Agent 与持久化层审计（已完成，输出 15 条发现与 5 条架构观察；关键证据由主评审逐条复核）。
3. **外部经验检索**：使用 zhihu CLI 与 web 检索获取的公开资料摘要（来源 URL 见 §8），仅对照工程做法，不照搬实现。
4. **UI 布局、设计与易用性专栏**（§2.8、§2.9、§3.10、§4.7）：主评审直读 `Views/*.axaml`、`Themes/*.axaml`、`Views/MainWindow.*.cs` 与 `ViewModels/*.cs` 的布局结构、界面文案、快捷键表、设置面板与删除确认路径，并检索 Nielsen NN/g、VS Code 文档、Fluent 2 与知乎设计文章（来源见 §8.6、§8.7）；由主评审直接完成，未另开子代理。

### 1.3 口径说明

- 每条缺陷标注「代码已证实」或「需运行验证」。行号均以本次只读文件内容为准。
- 文件规模统计使用 PowerShell `Get-Content` 行数（2026-12-18 实测）。
- **本轮只写文档，没有修改任何代码，没有运行构建、单测、探针或 Spike**；所有运行时结论（卡顿时长、死锁概率、AOT 反射行为、掉电一致性等）均标为「需运行验证」。
- 工作树中存在既有未提交改动（`GrokSession.cs`、`LeaderSessionClaim.cs`、`SessionController.cs`、`SessionRuntime.cs`、`docs/design/README.md`、`docs/design/BACKLOG.md` 等）。本次仅新增本文档并更新索引，不触碰其他改动。

## 2. 跨领域最佳实践对照

### 2.1 桌面进程边界与状态归属

| 外部做法 | 来源 | COAX 现状 | 差距 / 可借鉴 |
|---|---|---|---|
| 特权原生进程持有权威窗口 / 会话 / 页签列表，渲染端持有派生镜像；跨进程状态用显式消息与单写者 | Electron Architecture Doctrine；Multi-Process Desktop App State Management | 主进程同时承担窗口、会话、调度、持久化、探针与渲染；`WorkspaceRuntime` / `McpBridge` / `HostToolBridge` / `PtyHostServer` 各自启动子进程与管理清单 | 将「权威状态」与「派生镜像」显式区分；本地子进程（AcpHost、PTY 宿主、headless 浏览器）统一生命周期与退出回滚 |
| AI Agent 桌面端把执行逻辑放在主进程 IPC handler，preload 只暴露白名单能力 | 大型 AI Agent 桌面应用架构设计（知乎） | 桌面端已有 4 个本地通道（HostToolBridge HTTP、MCP 管道与 AcpHost 中继、PTY 管道、单实例管道），但 ACL / token / 鉴权策略各不相同 | 抽出 `LocalEndpointPolicy`：统一 `CurrentUserOnly` / DACL、token 下发通道与校验方式、最小化 `/health` |
| 多账号工作台把隔离做成硬约束：Cookie / 存储 / 能力互不可见，新增平台不改主流程 | MuxDesk 多账号隔离（知乎检索摘要） | 多工作区驻留时共享静态状态（`AutomationService` cron 静态字段、`QuickOpenService` 静态索引、`MemoryGuard` 静态字段） | 将进程级协调器与工作区级状态分开注入，隔离键显式化 |

### 2.2 长列表、高频流式 UI 与帧预算

| 外部做法 | 来源 | COAX 现状 | 差距 / 可借鉴 |
|---|---|---|---|
| 虚拟列表必须有界：高度估计 + 回收池 + 滚动锚定，缓存长度过大即白屏或抖动 | 虚拟列表为什么会白屏（华为云）；Virtualization and Windowing | `TranscriptVirtualizingPanel` 自绘虚拟化、`CacheLength` 默认 0、`RecyclePoolPerKey=2`、高度缓存与滚动锚定已完成 | 保持现状；把「每片全表扫描」（`EnforceRowBudget`）移出 8 ms 时间片热路径 |
| 小程序长列表用 `recycle-view` 与组件级 setData，避免整树 diff | 微信 `recycle-view` 文档；小程序长列表性能优化 | `MarkdownView` 单控件自绘、流式尾段增量解析、行级回收已对齐组件级更新思想 | 继续避免整屏重建；`TranscriptVirtualizingPanel` 增加可访问性 peer 与 live region 需沿用同一增量路径 |
| 游戏帧预算：每帧固定预算、超时切片、对象池、双状态缓冲（呈现读副本、逻辑写主本） | game-dev-skills 性能优化；game-ui-design；the presented world（双缓冲） | `UiWorkScheduler` 8 ms 时间片、三档队列、老化插队已落地；`SessionController.Flush` 按 8 ms 排空 | 修正 `Requeue` 重置老化导致低档长任务永不让位于更低的调度问题；流式落盘用双缓冲 / 单写者队列，避免 fire-and-forget 丢尾 |
| WPF 高频流 UI 降频、合并批量更新 | 拒绝 UI 卡死（知乎） | 30 Hz 流式行落盘节流（`StreamFlushMinMs=33`）、`UiWorkScheduler` 合并投递 | 将 `GC.GetTotalAllocatedBytes` 与全表预算扫描移出每片路径，减少诊断开销对帧预算的侵占 |
| 桌面端内存：取消事件订阅、释放图片、避免静态集合持有 UI 对象、对象池 | 知乎桌面内存优化检索摘要；`coax-desktop-memory` 系列档案 | 大量 `DataContextChanged` 成对退订；`MarkdownView` 卸载释放缓存；`ImageDecoder` LRU + 租约；`TranscriptAutoScroll.CancelPendingRestore` 正确解绑 `LayoutUpdated` | 仍有 `RegisterRuntime` 中 lambda 订阅不可退订、`QuickOpenService` 静态计时器无 `Dispose`、`QuickOpenView` 无卸载退订等遗留点 |

### 2.3 终端 / PTY

| 外部做法 | 来源 | COAX 现状 | 差距 / 可借鉴 |
|---|---|---|---|
| 专用 OS 线程泵 PTY、固定容量环形缓冲、剥离 ConPTY 回显查询（CPR / DSR） | Open Relay PTY 架构；Shell?Terminal?Bash? 是什么（知乎）；Linux Cygwin 知识库（知乎） | `PtyHostServer` 独立宿主 + `Local\` mutex + `CurrentUserOnly` 管道 + 空闲 30 分钟回收；`TerminalReplaySanitizer` 剥离查询 | `PtyOutputFanout` 每读端无界 `BlockingCollection`，慢读端内存无上限；净化器重复调用且匹配过宽 |
| 有界队列背压；Windows Job Object `KILL_ON_JOB_CLOSE` 保证子进程随父退出；生命周期串行化 | terax-ai `pty-shell-integration` | `PtyHostServer` 用 `Local\` mutex 与空闲巡检；PTY 宿主刻意保持 shell 存活；`AcpClient.KillTree` 有 Job terminate + `taskkill /T /F` | 没有为终端子进程建立统一 Job Object 监督（PTY 宿主与进程内 `TerminalHost` 两条路径），启动失败回滚也不完整 |
| OSC 52 写剪贴板默认禁用或需确认、限制载荷；标题报告禁用；bracketed paste 注入边界 | crux `security.md` | 旧路径 `VtTerminal.HandleClipboard` 无确认、无大小上限；默认控件路径由 Iciclecreek/XTerm 处理（仓库内不可审计）；B1-3 已收口为共享 `TerminalOscPolicy` 并设置 XTerm 剪贴板选项（默认控件真实宿主行为待运行验证） | 在解析层与渲染实现之间建立统一能力策略（剪贴板 / 链接 / 查询过滤），不再两条路径各写一遍 |
| RAII 句柄所有权，启动握手应答 DSR | stitch-pty；从 TTY 到 PTY（知乎） | `TerminalHost.StartCore` 正常路径管理句柄，失败路径 `hpc` / `inWrite` / `outRead` 无回滚 | 对 ConPTY 启动做统一失败回滚；`PtyHostClient` 读路径加超时与行长度上限 |

### 2.4 本地 MCP / HTTP 桥接

| 外部做法 | 来源 | COAX 现状 | 差距 / 可借鉴 |
|---|---|---|---|
| Streamable HTTP 必须校验 `Origin` / `Host` 防 DNS rebinding，绑定回环，Bearer 常量时间比较，会话随机 ID + TTL | MCP Streamable HTTP 威胁模型；MCP Authorization & Transport Security；secureconfig `mcp-servers.md` | `HostToolBridge` 与 `McpRelay` 仅监听 `127.0.0.1`；`Mcp-Session-Id = coax-<parentPid>` 固定可预测、无 TTL；`McpRelay` 用 `string.Equals` 比较 token，`/health` 与 `/` 免鉴权（B1-A 已补 Host / Origin 校验、常量时间比较与 `/health` 最小化；B1-3 已把会话 ID 随机化并加 30 分钟 TTL） | 增加 Host / Origin 白名单（B1-A 已实施：`LocalEndpointPolicy`，Origin 缺失放行）；统一复用 `LocalEndpointPolicy.Matches` 常量时间比较（B1-A 已实施，`TokenGuard` 委托）；`/health` 最小化为 `{"ok":true}`（B1-A 已实施，不加鉴权以兼容外部 `probeWindow` 契约）；会话 ID 随机化 + TTL 已在 B1-3 实施（2026-12-19，`McpSessionRegistry`：`coax-<32 hex>`、30 分钟空闲 TTL，`/health` 与 `/` 不带该 header） |
| 工具参数视为不可信输入；SSRF / 重定向再校验；日志脱敏 | IETF MCP 安全草案；GHSA-833v-v58w-294h；CSA Transport Trust Gap | 桥接工具面包含终端执行、文件读写、目录枚举、工作区注册表、自动化变更；部分工具无长度 / 超时 / 工作区限制；`/health` 返回 pid 与工具清单（B1-A 已最小化为 `{"ok":true}`） | 把授权与边界下沉到副作用点：工作区路径策略、命令执行审批、请求体上限、正则超时、输出脱敏 |
| 本地 Server 的 CA 处强制校验来源与凭据 | CSA MCP Transport Trust Gap | `HostToolBridge.Authorized` 已用 `TokenGuard`；`McpRelay.Authorized` 与 `cua.config` 路径未统一（B1-A 已统一到 `LocalEndpointPolicy`） | 抽出 `LocalEndpointPolicy`，一处实现 token 下发、ACL、鉴权、审计 |
| Agent CLI 的上下文膨胀与输出截断 | 别再迷信 Claude Code 的神话（知乎）；DSH-Sharp 发布说明（知乎） | `TaskRunner` / `CronPrecheck` / `SourceControlService` 用 `ReadToEndAsync` 全量读入再截断；`HostToolBridge.ReadBodyAsync` 与 `McpRelay` body 无上限（B1-5 已加 1 MiB 上限，超限 413） | 流式读取 + 有界缓冲；超限后再排空丢弃，保留头尾片段 |

### 2.5 持久化与崩溃恢复

| 外部做法 | 来源 | COAX 现状 | 差距 / 可借鉴 |
|---|---|---|---|
| append-only JSONL、`seq` 连续性、崩溃回合闭合、明确无 fsync 时的尾行丢失边界 | theopen-harness session-persistence | `TranscriptRecorder` 每条 `WriteLine` + `AutoFlush=true`，无 fsync，有界保留 `MaxEntries` / `MaxChars`；Grok 历史 `updates.jsonl` 只读回放 + sidecar 索引 | 明确「可丢 / 不可丢」分类：会话历史可容忍尾行丢失，共享配置与任务账本不可；不要用一个 `AtomicFile` 语义覆盖两类需求 |
| 检查点 + 幂等重放；日志唯一真相，派生缓存可重建 | 华为云断点续跑与状态持久化；caelis file store | `GrokTranscriptLog` 以 `updates.jsonl` 为唯一真相，sidecar 校验失败可重建（`ValidateAnchors`）；`CompactionDigest` 独立日志 | sidecar 改为临时文件 + 重命名；`CompactionDigest.cs:341/348` 直接 `File.WriteAllBytes(logPath, [])` 清空需改原子替换 |
| journal-first；torn tail 截断；tempfile + fsync + Windows replace 重试；PID 复用锁校验 | brainclaw event-log-store；letitloop；opslog；multi-agent-lab ledger | `AtomicFile` 已做同目录 GUID 临时文件 + `File.Move` + 锁文件轮询（15 ms）；但无 `Flush(true)`，锁文件不清理（崩溃后由 OS 释放句柄，残留空文件无害） | 在 `File.Move` 前对临时文件 `Flush(true)`；统一五套持久化策略到单一 `PersistStore`；为跨进程锁加持有者信息与超时诊断 |
| 写盘前读旧文件 + 编码检测 + 写后回读校验；WAL + 原子快照 | caelis file store；opslog；brainclaw | `WritePipeline.WriteAsync` 采用 `File.WriteAllBytes` 直接覆盖，写后回读比对 | 目标文件改为同目录临时文件 + 原子替换（保留编码规则）；大文件不要 `ReadAllBytes` 全量进内存 |

### 2.6 可访问性

| 外部做法 | 来源 | COAX 现状 | 差距 / 可借鉴 |
|---|---|---|---|
| 为自绘控件实现 `AutomationPeer`，提供 `Name` / `HelpText` / `LabeledBy` / `HeadingLevel` / `LiveSetting` / `PositionInSet` / `SizeOfSet`；键盘可达、焦点可见、装饰元素从 Raw 树排除 | Avalonia Accessibility 文档；avalonia-docs accessibility.md；chwezi Avalonia skill | `MarkdownView` 有 `MarkdownViewAutomationPeer`（Document，`Name=AutomationSummary`，`HelpText` 截 4,000 字符，虚拟复制按钮实现 `IInvokeProvider`）；`TerminalRowView` 有 `TerminalRowAutomationPeer`（Text）；`LegacyTerminalPanel` 实现 `IValueProvider` 并设 `LiveSetting=Polite` | `TranscriptVirtualizingPanel` 无 AutomationPeer / live region；`MainWindow.axaml:4465` 仅 toast 设置 `LiveSetting=Polite`；`AccessibilityNames` 的位置型 `AutomationId`（`#0/2/5`）仍不稳定且排除 `TemplatedParent != null`；动态字号缩放未在本次核查范围 |
| 焦点顺序与虚拟化回收协作：被回收元素若持焦点需重定向 | Avalonia 虚拟化实践 | `TranscriptVirtualizingPanel` 处理 `TabOnceActiveElementProperty` 变化并回收焦点元素（`OnItemsControlPropertyChanged`，`TranscriptVirtualizingPanel.cs:1534-1545`） | 需在真实屏幕阅读器（Narrator / NVDA / AT-SPI2）下验证虚拟化滚动时的朗读与焦点 |

### 2.7 Agent 回合、工具授权与自动化

| 外部做法 | 来源 | COAX 现状 | 差距 / 可借鉴 |
|---|---|---|---|
| 确定性工程约束优先于自然语言规则；禁用危险 API、显式授权模型 | Grok Bot 工程约束（知乎检索摘要） | `CoaxCommandDescriptor` 已有 `RequiresApproval` / `Destructive` 元数据与审计日志，但 `Destructive` 不参与门禁，`automation.create/run` 免审批 | 让授权判定落在副作用点（文件写、进程执行、删除、回滚、凭据读取）；`Destructive && !approved` 默认拒绝；修正描述符 |
| Agent 执行器对工具调用做工作区校验与环境过滤 | DSH-Sharp 发布说明（知乎：`Dsh.Tools` 有 envs 过滤 `DSH_*`、workdir 校验） | 写入路径有 `AssertWorkerWriteInWorkspace`，读 / 列 / 建目录 / 执行 `cwd` / 终端 `cwd` 无统一边界；`GrokTerminalBridge` 默认 shell 且接受任意 `cwd` | 抽出 `WorkspacePolicy.ResolveInWorkspace` 供所有工具与桥接复用；终端 `cwd`、`env` 覆盖纳入同一策略 |
| 自动化长任务有可靠的状态落盘与失败恢复，日志与输出有界 | 华为云断点续跑与状态持久化；opslog | cron 状态静态化、持久化 `AtomicFile` 已具备 GUID 临时文件 + `Flush(true)`（B0-2，B1-C 补字节 / 流重载与 `PersistStore`）；`TaskRunner` 输出全量读入后再截断；自动化 `script` 免审批 | 先修授权与持久化，再统一日志与输入文件的受控目录与轮转 |

### 2.8 UI 布局、信息架构与设计系统

| 外部做法 | 来源 | COAX 现状 | 差距 / 可借鉴 |
|---|---|---|---|
| 三栏工作台分工固定：左栏负责项目与会话，中栏负责当前会话或执行轨迹，右栏负责环境与工具；一级导航位置稳定 | 知乎《AI Native 工作台三栏架构》（§8.6） | 左栏在折叠态（`MainWindow.axaml:178-265`）与展开态（`:267-450`）各写一套入口，`ChatHeader`（`:663-686`）再放自动化、历史、导出、新会话、重启；右栏开关随状态在 Chat 顶栏与右栏页签条之间移动（`:264` 注释、`:689-696`） | 每个动作保留一个主入口与至多一个上下文入口；rail 作为固定一级导航，顶栏只放会话级动作，其余动作由命令面板统一可达 |
| 侧边栏：分组、可调宽、快速搜索 / 过滤；ToolTip 写快捷键 | 知乎《侧边栏导航设计终极指南》（§8.6） | 左栏可拖宽、双击复位（`MainWindow.axaml:1349-1357`）；工作区与会话树（`:459-570`）无过滤输入；大量图标钮依赖 ToolTip，部分未带快捷键 | 在既有侧栏头部复用命令面板的筛选输入过滤工作区与会话；快捷键一律写入 ToolTip，与快捷键一览同源 |
| 设置页按类别分组（常用 / 外观 / 高级 / 诊断）、可搜索；控件语义与标签一致 | VS Code Settings 文档（§8.6） | `MainWindow.axaml:3633-3870` 为 640×560 单一 `ScrollViewer`；「运行开关」8 行统一为「值 + 切换」按钮（`:3648-3728`）；标签混入配置键名（`:3669`、`:3676`、`:3705`） | 沿用 `fieldLabel` 分节并加过滤输入；开关改用复选框 / 切换语义；用户标签与配置键分离，键名只出现在 ToolTip 或诊断区 |
| 信息架构三要素：组织系统、标签系统、导航系统一致，让用户随时知道「在哪、能去哪」 | 知乎《系统界面信息架构》《信息架构三步》（§8.6） | `TODO`（`:375`）与 `TODO 队列与自动驾驶`（`:206`、`:370`）并存；中栏页签 `Chat` / `Trajectory`（`:708`、`:710`）与其余中文页签混用；命令面板标题「命令（agent 与应用的同一入口）」（`:3582`）解释内部设计 | 以术语表统一中英文与缩写；页签、标题与按钮使用用户语言；内部设计说明退出面向用户的界面 |
| 设计令牌：颜色、圆角、间距、字号、动效时长走主题资源 | `AGENT.md` §2；Fluent 2（§8.6） | 间距、圆角、动效已走令牌（`App.axaml:38-63`）；Views 与 Themes 仍有 57 处硬编码色值（`MainWindow.axaml:1377`、`Scoped.Sidebar.axaml:222-237` 与 `Scoped.Details.axaml:2206-2221` 重复同一组颜色）、38 处硬编码 `FontSize` | 硬编码色值改 `DynamicResource`；字号下沉为令牌；重复 token 色合并到 `CoaxPalette` |
| 自适应布局：收缩链有序，面板被收起时给出可读提示 | Fluent 2；VS Code 侧栏 | `LayoutMath.AutoCollapseBelow=1024` 收缩链、`LayoutHint`（`MainWindow.axaml:1341-1347`）提示右栏被整列收起、`ApplyComposerFit` 逐级折叠（`:1119-1127` 注释）、窄窗 rail + `SidebarScrim`（`:1376-1378`）均为正确样例 | 保留现有收缩链与提示；回归 640×560 设置卡与窄窗下的滚动与焦点保持 |

### 2.9 用户理解、可用性与文案反馈

| 外部做法 | 来源 | COAX 现状 | 差距 / 可借鉴 |
|---|---|---|---|
| 系统状态可见（Nielsen 第 1 条）：始终让用户知道系统在做什么 | NN/g Ten Usability Heuristics；Visibility of System Status（§8.7） | 历史回放条显示「已接收 N 条 · Ns」（`MainWindow.axaml:795-808`）、`StartupVeil` 与骨架屏、`ToastHost` `LiveSetting="Polite"`（`:4462-4465`）为正面；加载文案有两套（`:600`「正在准备工作区…」、`:4497`「正在载入工作区…」） | 统一加载措辞；空态、长操作与完成提示沿用既有可见反馈组件 |
| 使用用户的语言与概念，避免内部术语与实现细节（Nielsen 第 2 条） | NN/g；Fluent 2 文案原则（§8.7） | 空态暴露配置路径（`MainWindowViewModel.Superagent.cs:75`、`TodoPageViewModel.cs:219`、`NotificationChannelsPageView.axaml:60`、`AutomationPageView.axaml:274`）、内部概念（`MainWindow.axaml:822`「ChatACP 的脊柱行」、`:3626` 实现细节、`:3201`「WORKFLOW · RHAI 脚本 / DAG / 预算 / 报告」）与字段名直出（`VpnPanel.axaml:138-158`） | 空态先给用户目标与主操作，配置路径与键名收进 Tooltip 或诊断区；建立并执行术语表 |
| 用户控制与自由、防错（Nielsen 第 3、5 条） | NN/g；知乎《实测 10 个 UX 原则 3 个坑》（§8.7） | 会话删除有行内确认条并说明「磁盘目录会一并移除，不可恢复」（`MainWindowViewModel.History.cs:409-420`、`:642-644`）；TODO、自动化任务、通知渠道删除直接执行（`TodoPageViewModel.cs:585-588`、`AutomationPageViewModel.cs:288-291`、`NotificationChannelsPageViewModel.cs:162-167`）；终端关闭已有可选项确认（`MainWindow.axaml:3822-3823`） | 复用会话删除的确认条模式统一危险操作确认，文案写明后果与范围 |
| 一致性与标准（Nielsen 第 4 条）：同一动作同名、同义控件同形 | NN/g | 同一动作存在「新建会话 / 新会话 / 新 agent / 新建 agent / 新建对话」多种叫法（`MainWindow.axaml:194`、`:678`、`:413`、`:246`、`:490`、`:4267`）；快捷键一览 25 条（`MainWindowViewModel.History.cs:609-636`）与 `OnKeyDown` 实际处理不一致（`MainWindow.LayoutPersistence.cs:1027-1369`）；上下文用量仅悬停可见（`ContextUsagePanel.axaml:8`、`MainWindow.axaml:3542-3553`） | 单一快捷键数据源；命令面板显示快捷键；键盘可达的浮层与可发现的入口 |
| 识别而非回忆、反馈与帮助用户恢复（Nielsen 第 6、9、10 条；希克 / 米勒定律） | NN/g；知乎《UX 核心理论：菲茨、希克、米勒、雅各布、格式塔》（§8.7） | `EmptySuggestions` 只填不发（`MainWindowViewModel.cs:2701-2714`）、空态配主操作按钮（`AutomationPageView.axaml:153-166`、`TodoPageView.axaml:350-364`）、`FocusTrap` 归还焦点（`Services/FocusTrap.cs:65-95`）为正面；设置卡 200+ 行无搜索、`SettingsFacts` 暴露宿主专用键（`MainWindowViewModel.Settings.cs:583-617`）、切换批准档位 / 写守卫会重启会话的说明只写在底部（`MainWindow.axaml:3727`） | 高影响开关在行旁说明后果；诊断信息默认折叠；设置项支持过滤与分组，降低选择与记忆负担 |
| 可发现性与易用性：图标动作有名称与提示，触达距离短 | 知乎《UX 核心理论》；Coursera《What Is Usability》（§8.7） | iconBtn / railBtn 普遍有 ToolTip（`MainWindow.axaml` 119 处）；行尾「⋯」按钮（`TodoPageView.axaml:139/200/269/327`、`AutomationPageView.axaml:132`、`NotificationChannelsPageView.axaml:104`）所在行未见 `ToolTip.Tip`；`ContextUsagePanel` 外层 `IsHitTestVisible=False` | 补齐 ToolTip 与无障碍名；主操作不放进行内「⋯」；上下文用量浮层支持键盘聚焦与固定 |

## 3. 架构评审与调整建议

### 3.1 信任边界与授权面

**现状**：五类本地信任边界已统一到两份策略：`LocalEndpointPolicy`（管道 `CurrentUserOnly`、token 双 SHA-256 常量时间比较、回环 `Host` / `Origin` 校验、`/health` 与 `/` 只回 `{"ok":true}`、`Mcp-Session-Id` 随机会话 + TTL 登记表 `McpSessionRegistry`、请求体有界读取 `ReadBoundedTextAsync`）与 `WorkspacePolicy`（绝对 / 相对路径解析 + 逐段 junction / 符号链接校验，fail-closed）。四处命名管道统一走 `LocalEndpointPolicy.CreateUserPipe`（`McpBridge.PipeLoopAsync`、`Coax.AcpHost/Program.cs:AcceptLoopAsync`、桌面 `Program.cs:StartPipeServer`、`PtyHostServer.AcceptLoopAsync`）；token 经环境变量 `COAX_MCP_TOKEN` 下发；`cua.config` 帧携带 token 并常量时间校验；清单走 `AtomicFile.WriteAllText`。B1-3 / B1-5（2026-12-19）已补齐 `Mcp-Session-Id` 随机化 + TTL、`BrowserCdp` 输出路径接入 `WorkspacePolicy`、宿主桥 / 中继 1 MiB 请求体 413 上限与 `McpBridge` 管道行上限。仍待后续：清单文件 ACL 未收紧（`FileSystemAclExtensions` 的 NativeAOT 裁剪影响未验证）；`BrowserCdp.FreePort` 先探测后监听的 TOCTOU 与端口归属未校验。

**调整建议**：

1. **统一本地端点策略（`LocalEndpointPolicy`）**：所有命名管道加 `PipeOptions.CurrentUserOnly`（或等效仅当前用户 DACL）；所有回环 HTTP 监听校验 `Host` / `Origin` 并为会话 ID 加随机性与 TTL；token 一律常量时间比较；`/health` 只返回存活状态。**B1-A 已实施**：三处命名管道统一走 `LocalEndpointPolicy.CreateUserPipe`（`PipeOptions.CurrentUserOnly`），`HostToolBridge` / `McpRelay` 校验 `Host` / `Origin`（Origin 缺失放行），`McpRelay` 改用 `LocalEndpointPolicy.Matches` 常量时间比较，`/health` 与 `/` 只回 `{"ok":true}`；`Mcp-Session-Id` 已在 B1-3 随机化 + 30 分钟空闲 TTL（未知 / 过期 ID 平滑换发新 ID）。
2. **token 不走命令行**：改为父进程通过环境变量或已受保护管道下发；清单文件用 `AtomicFile` 写并以 `FileShare.None` 短暂持有或收紧 ACL。**B1-A 已实施**：token 改经 `COAX_MCP_TOKEN` 环境变量下发（`--mcp-token` 仅留手工兼容），MCP / 宿主桥清单改用 `AtomicFile.WriteAllText` 原子写；清单 ACL 收紧需 `FileSystemAclExtensions`，NativeAOT 裁剪影响未验证，列为 B1-A 残留。
3. **统一工作区策略（`WorkspacePolicy`）**：`ResolveInWorkspace(path)` 对绝对 / 相对路径都做 `GetFullPath` + 相对路径越界判断，并解析 junction / 符号链接；供 `list_dir`、`file_search`、`grep_search`、`artifacts`、`create_directory`、`run_terminal` cwd、`GrokTerminalBridge`、`BrowserCdp.ResolveOutPath` 共用；显式只读例外目录（如 `artifacts`）走白名单；B0-3 最小落点在 `Coax.Acp`（`GrokTerminalPolicy`），B1-2 再让 `SuperagentPaths` 委托，避免两套实现；B0-3 的 `TryResolveCwd` 要求目标目录已存在（工作区内尚未创建的子目录会被拒绝，见 S-05 实施说明）。**B1-2 已实施**：新增 `server/ChatACP.WorkerServer.Core/Workers/WorkspacePolicy.cs`，`HostToolBridge` 全部路径工具（含 `file_open` / `file_diff` 预校验）与 `artifacts` 接入，`SuperagentPaths` / `GrokTerminalPolicy` 委托同一实现；`artifacts` 只允许工作区内目录（未引入工作区外白名单）；`BrowserCdp.ResolveOutPath` 已在 B1-3 接入同一策略（2026-12-19，默认截图目录移到 `%LOCALAPPDATA%/Coax/browser-profile/<工作区键>/shots`，显式路径经 `WorkspacePolicy.TryResolveInWorkspace`，越界回 `path-escape`）。
4. **授权下沉到副作用点**：`CoaxCommandRegistry.ExecuteAsync` 对 `Destructive: true` 默认要求 `approved: true`；`automation.create` 在携带 `script` / `precheck` / `task` 字段时强制审批，`automation.edit` 对目标命令类作业同样复核，`automation.run` / `enable` 在执行命令类作业前按同一作业谓词复核审批（一次性审批票据评估结论：不实施，归放宽项——需要新增命令审批卡、票据生命周期与工具调用等待用户决策语义，属新增交互面；当前语义为模型侧恒拒）；`todo.create` / `todo.edit` 的 `checksJson` 含命令类检查项、`todo.complete` 命中非 `fileContains` 检查项时同样强制审批（查不到条目 / 形状异常 fail-closed）；MCP `todo_complete`（`TodoAutopilot.CompleteToolAsync`）不经注册表门禁，执行条目自带检查项，命令类检查项的创建 / 编辑 / 追加已由 `todo.create` / `todo.edit` / `todo_append_check` 约束；`SuperagentTools` 的 `_autoTurn` 自动继续轮对破坏性命令直接返回 `PERMISSION_REQUIRED_AUTO`。
5. **权限请求的缺省策略**：`GrokSession` 在未接入 `PermissionSelector` 时默认拒绝或挂起等待超时，只有显式策略回调（窗口 `RequestPermissionAsync` / worker `WorkerPoolOptions.AlwaysApprove`）才允许自动批准（`GrokSession.cs:1918-1927`、`1963-1971`）；`GrokTerminalBridge.Create` 校验 `cwd` 与 `useShell`、`env` 覆盖。B0-3 已实施：无选择器返回 `cancelled`，终端桥校验 `cwd`（解析链接）、`useShell` 默认 `false`（`shell=true` 需显式 `AllowShell` / `TerminalAllowShell`，默认抛 `AcpException` 拒绝）、`env` 黑名单扩展（白名单归 B1）并传会话级取消令牌。B1-A 已收口：env 改白名单（12 键：`LANG` / `LC_ALL` / `LC_CTYPE` / `LC_MESSAGES` / `TZ` / `TERM` / `COLUMNS` / `LINES` / `NO_COLOR` / `FORCE_COLOR` / `CLICOLOR` / `CLICOLOR_FORCE`）+ `GrokSessionOptions.TerminalEnvAllow` 显式扩展，未知键抛 `AcpException`（`ENV_NOT_ALLOWED`）；agent 侧 `--always-approve` 改为显式策略，`GrokSessionOptions` / `GrokLaunchOptions` / `WorkerPoolOptions` 默认 `false`，窗口保留 `AlwaysApprove = !ApprovalAskMode`，worker 自动批准由 `WorkerPool` 的 `PermissionSelector` 承担（`WorkspaceRuntime` 显式 `AlwaysApprove = false`），leader `YoloMode` 跟随显式选项。
6. **凭据暴露面收口**：`TodoAutopilot` 的提示词不再要求 agent 读取 `~/.chatacp/host-bridge*.json` 的 token（`TodoAutopilot.cs:1157-1168`），改用已有 ACP 工具通道或宿主侧受控通道；若保留 HTTP，则使用仅限 todo 三方法的短时单用途 token。

### 3.2 组合根与依赖注入

**现状**：`AppServices` 已引入 `Microsoft.Extensions.DependencyInjection`，启用 `ValidateOnBuild = true`、`ValidateScopes = true`（`AppServices.cs:45-46`），但注册的服务集中在 UI 适配器、工作区工厂、`SessionControllerFactory` 等（`AppServices.cs:23-42`），核心服务仍以静态单例 / 静态字段存在：

- `MemoryGuard`（静态字段与静态 worker，`MemoryGuard.cs:26-108`）；
- `AutomationService`（静态 `CronGate` / `CronJobs` / `CronTimer`、静态可写 `SuperTurn` 委托、静态事件 `ChangedShared`，`AutomationService.cs:113-118`、`165`、`1163`）；
- `QuickOpenService`（全静态索引与计时器，静态构造加载并启动持久化计时器，无 `Dispose`）；
- `SharedConfig`（静态 `Save` / `Load` 与静态 `_revision`）；
- `ImageDecoder`（静态 `Gate`、`SharedCache`、`SharedOrder`）；
- `UiWorkScheduler.UI`（静态单例）；
- `SuperagentStore` / `FeishuChannelStore` 的静态 `Gate`。

同时 `SessionController` 在 `CreateAsync` 内直接 `new SessionController(runtime, host)`（`SessionController.cs:180`），绕过已注册的 `SessionControllerFactory`（`AppServices.cs:37`、`87-93`）；`ISessionControllerHost` 是宽接口（`SessionController.cs:1029` 起），把渲染、诊断、leader 认领、日志等一并暴露给控制器。

**调整建议**（渐进式，不引入新框架）：

1. 将「进程级协调器」（cron 调度、MemoryGuard 观测、QuickOpen 索引）改为显式 `IHostedService` / 单例由组合根创建并注入 `Dispose` 生命周期；工作区级状态（运行时、终端会话表、桥接）保持按工作区实例化，不再借静态字段互访。
2. 为所有 `DisposeAsync` / `Shutdown` 建立统一顺序表（组合根先停定时器，再关通道与子进程），避免「某个实例 `Dispose` 停掉全局 `CronTimer`」（`AutomationService.cs:472-473`）这类跨实例副作用。
3. 收窄 `ISessionControllerHost` 为若干内聚接口：`ISessionUpdateSink`（`ApplyUpdate` / `LogBacklog`）、`ISessionDiagnostics`、`ISessionLeaderHost`、`ISessionUiBridge`；让 `SessionController` 通过工厂创建并使用窄接口，便于单测。
4. 为静态状态建立测试隔离点（已有 `*ForTest` 钩子，但分散）；以「进程级状态可重置」替代测试之间的隐式串行。

### 3.3 会话与连接状态机

**现状**：`GrokSession` 一个类同时承担 leader 选主 / 重连 / 退避、宿主恢复、回放帧抑制、共享 `AcpClient` 的请求路由、上下文窗口刷新、权限与 elicitation 交互、反向 fs / terminal 桥、转录记录与日志回调（其内 `_client`、`_reconnectTask`、`_hostRecoverTask`、`_replaySettleUntil`、`_contextWindowRefresh` 跨线程共享）。由此直接产生三类缺陷：

1. `CancelAsync(sessionId)` 先发只针对目标会话的 `session/cancel`，再调用不区分会话的 `_client.CancelPendingByMethod(SessionPrompt, ...)`（当前锚点：`GrokSession.cs:1405-1417`；`AcpClient.cs:288-298` 按 method 遍历全部 pending），worker 多会话共享连接时会取消其他会话的在途回合。
2. `ShouldSuppressReplayFrame` 对每一帧命中静默窗的消息先 `ExtendReplaySettle()` 再返回 `true`（当前锚点：`GrokSession.cs:1797-1809`；`BeginReplaySettle` `:1812-1821`），重连后只要 leader 持续推送任意通知，2 秒窗口被无限顺延。
3. `AcpHostTransport.ConnectAsync` 用 `catch (Exception) when (attempt < 39)` 把「宿主返回明确 `error`」与瞬时连接失败一并重试，每次 250 ms 连接 + 100 ms 延迟，最坏约 14 秒后才返回 `null`（当前锚点：`AcpHostTransport.cs:81-161`、`EnsureHost` `:227-273`、`ResolveHostPathFrom` `:281-303`）。

`SuperagentSession` 另有回合槽竞态：`if (Busy || ...) return false;` 在 `await _ui.InvokeAsync(...)` 之前检查，而 `_runtime.Busy = true` 在 `InvokeAsync` 回调内才设置（当前锚点：`SuperagentSession.cs:178-205`），用户发送、自动继续轮、派发队列、cron 触发可以同时通过检查；`SuperagentAutoContinue.TryBegin()` 的 `++Rounds` 无锁（`SuperagentAutoContinue.cs:25-32`）；`RecordTurn` 以 fire-and-forget `Task.Run` 写盘（`SuperagentSession.cs:1146-1195`）。以上为评审基线机制描述，B2-A 实施后的当前落点见 §4.3 C-01…C-04 的「实施」行。

**调整建议**：

1. 把 `AcpClient` 的 pending 记录增加会话键（从请求参数提取 `sessionId`），`CancelPendingByMethod` 增加可选 `sessionId` 过滤；`GrokSession.CancelAsync` 只释放目标会话 pending；上下文窗口 inflight 字段用 `Interlocked.CompareExchange` 并在会话维度缓存。
2. 回放抑制窗改为固定窗口或基于回放锚点 / 序号，实时帧不延长窗口，并设总上限；补「重连后持续心跳」单测。
3. `ConnectAsync` 区分可重试异常与确定性失败（显式 `error`、路径不存在、启动失败立即抛出并保留原始错误）；重试预算按时间计；宿主路径改按 `AppContext.BaseDirectory` 与发布布局解析，去掉对 `bin/Debug|Release/net10.0` 的依赖。
4. `SuperagentSession.SendAsync` 入口用 `Interlocked.CompareExchange` 原子占用回合槽；`_cts` 以局部变量捕获、`finally` 只清理自己持有的实例；回合与压缩持久化改为串行写队列并暴露失败状态；`SuperagentAutoContinue` 用锁或 `Interlocked` 保护计数。
5. 中期把 `GrokSession` 拆分为「连接 / 传输（`AcpClient`、重连、leader）」与「per-session 状态机（会话 id、上下文窗口、交互卡片、取消令牌）」两层，建立会话级请求路由与取消域。
6. 回合槽与排队单飞：`SendAsync` 在首个 `await` 之前用 `Interlocked.CompareExchange` 或每会话异步信号量原子占用回合槽；`DrainQueueAsync` 加单飞门闩，消息已被消费 / 处理后才出队（返回值不保证开启回合）、失败放回队首，调用点观察返回任务；回合状态、绑定队列与 `Rows` 的写入统一收敛到 UI 线程单写者，SDK 调用只产出结果消息由宿主按序应用（C-16、C-17）。
7. 会话生命周期单一状态机：`Create` / `Load` / `Close` / `Reclaim` / `Hibernate` / `Restore` 共用同一转换函数与释放清单（取消在途 → 停进程 → `ClearPendingUpdates` + 队列 `Dispose` → 裁行 → 解绑 `Rows.CollectionChanged` → 释放 leader 与租约 → `DisposeAsync`），失败路径复用同一清理（C-19、C-20、C-22、C-24）；`LoadAsync` 先完成归属仲裁再决定是否 `SettleLoadedTurnAsync`，`ClaimLeaderSession` 使用 `runtime.Workspace?.LeaderClaims`（C-22）；休眠 / 唤醒按 `snapshot.ActiveSessionId` 定位并校验会话，`MarkTranscriptRestored()` 在重载成功后调用并用 `try/finally` 复位 `Hibernating`（C-23）；`EnforceSessionCapAsync` 加单飞，回收候选转为原子 `Reclaiming` 状态（C-24）。
8. 静态协调器实例化与全局唯一会话键：`MemoryGuard` 收尾键、`AbortIfSession` 等跨工作区键改用 `SessionRuntime` 进程内唯一 ID，`LocalId` 仅作工作区局部显示用途；`HibernationService`、`UiWorkScheduler` 等静态状态由组合根创建与注入，支撑多工作区驻留与测试隔离（C-25、C-26）。

### 3.4 更新流水线、调度与内存

**现状与问题**：

- **`PendingUpdateQueue`**（评审基线；B2-3 已修复，见 §4.3 C-05 实施行）：`SoftLimitBytes = 8 MiB`（`SessionMemoryBudget.PendingUpdateSoftBytes`）、`HardLimitBytes = 6 MiB`（`PendingUpdateQueue.cs:30-33`）。入队时先 `WaitForRoomLocked`：当总量 + 新事件 ≥ 6 MiB 时进入 `Monitor.Wait`，最长 5 秒后才计入 `_stalls` 并继续（`218-267`）；而落盘溢出只在 `_bytes >= SoftLimitBytes` 时触发（`249-250`）。顺序倒挂导致：正常背压先阻塞生产者 5 秒，溢出阈值直到超时后继续写入才可能达到。另：`TryMerge` 对相邻 chunk 反复 `string.Concat`；溢出文件每条事件 `writer.Flush()`（`442`、`458`、`690`）；读回逐字节 `List<byte>` + `GetRange().ToArray()` + `JsonNode.Parse` DOM（`525-571`、`591`）。约束：`TryParseSpillLine` 走 `GrokUpdate.Parse(JsonObject)`（`desktop/Coax.Acp/GrokUpdate.cs:64`），去 DOM 需先在 `Coax.Acp` 增加 reader 入口；`TotalBytesLocked()` / `SpillBytes` 读 `writer.Length`，批量 flush 后需改为记账长度。
- **`SessionRuntime`**（评审基线；B2-3 已修复，见 §4.3 C-06 实施行）：`TrimToCore` 逐行 `Rows.RemoveAt(0)`，每删一行都同步触发 `OnRowsChanged`（其中 `EnforceToolOutputBudget` 与 `OwnedOutputChars` 均为 O(n)），并调用 `RemoveFromDisplay` 线性扫描（`SessionRuntime.cs:373-427`、`472-509`）；`EnforceRowBudget` 每片都 `RecomputeRowChars()`（O(n)）+ `EnforceToolOutputBudget()`（O(n)）+ `TrimToBytes` + `RequestAgentCompaction`（`522-532`）；`RequestAgentCompaction` 以 30 秒节流 fire-and-forget `Task.Run(Session.CompactAsync)`（`538-551`）。约束：`Rows` 为 `TranscriptRowCollection : ObservableCollection<TranscriptRow>`（`SessionRuntime.cs:1112-1129`），无 `RemoveRange`；`OnRowsChanged` 的 `Reset` 分支（`:475-481`）会清 `_rowChars` 并复位复活 / 行序号 / 转录 / 压缩摘要，批量删除必须发 `Remove`（带 `OldItems`）；`TrimToCore` 另被 `TrimInactive`（`:665-676`）与 `ReleaseTranscriptCore`（`:703-713`）调用；`RemoveAbsorbedRows` `:365-370` 是另一条逐行 `RemoveAt` 路径（归后续批次）。
- **`SessionController.Flush`**：8 ms 片内每条更新前后两次 `GC.GetTotalAllocatedBytes(precise:false)` 与 `Stopwatch`，片尾又两次 `GetTotalAllocatedBytes`；每片 `Runtime.EnforceRowBudget()`；注释称 `MemoryGuard.RelieveHeapPressure` 当前实现是空方法（`SessionController.cs:894-895`，评审文档原写 `:812-815`），而实际实现已于 2026-12-16 落地为非阻塞 gen2 触发（`MemoryGuard.cs:428-445`）——注释与实现漂移。
- **`UiWorkScheduler`**（评审基线；B2-3 已修复，见 §4.3 C-07 实施行）：`Requeue` 把 `EnqueuedSlice` 重置为当前 `_slices`（`UiWorkScheduler.cs:390-396`），长任务每片只跑一步就重排队，老化计时归零，低档长任务永远无法满足 `StarvationSlices=12` 的老化条件（`49-52`、`370`）；`YieldBelowInputAsync` 每次调用生成一个 `DispatcherOperation`（`77-78`）。补充：`OldestAgeSlices()`（`:229-239`）读 `Peek().EnqueuedSlice`，`Describe()` 的 `oldest=` 同样被重置掩盖；`PumpForTest`（`:146-149`）最多 4 片、`_slices++` 仅在 `ran > 0`（`:304`），原有 6 个用例无法观测 12 片老化，老化单测需先加片数测试缝。
- **`MemoryGuard`**：后台 250 ms worker 观测 `GetProcessMemoryInfo` / `GlobalMemoryStatusEx` / `VirtualQuery`，阈值可由环境变量覆盖，含大量 `*ForTest`；`BigPrivateRegionsSummary` 类诊断会做 20 万次 `VirtualQuery`（`MemoryGuard.cs:187-232`）。作为观测与收口机制设计扎实，但与业务代码强耦合、全部静态。

**调整建议**：

1. **修正队列阈值顺序**：溢出阈值 ≤ 背压阈值（例如 6 MiB 溢出、8 MiB 硬阻塞，或背压只做短暂让出而不再依赖 5 秒超时后继续写入）；`TryMerge` 改用 `StringBuilder` 或分片列表避免 O(n²)；溢出写按批 flush；读回用流式 `Utf8JsonReader` 与 `ArrayPool<byte>` 替代逐字节 `List<byte>` 与 DOM。
2. **批量裁剪**：`TrimToCore` 先 `RemoveRange(0, n)` 一次性移除并只触发一次通知（或改为延迟投影），把 `EnforceToolOutputBudget` / `OwnedOutputChars` 的增量维护替代每行全表扫描；`EnforceRowBudget` 仅在行数 / 字符数越限或每 N 片触发，不进入每个 8 ms 片。
3. **调度器老化**：重排队时保留原始入队片号（或以 `Work.EnqueuedSlice` 不动、另设 `lastRunSlice` 仅用于同档轮转）；减少 `YieldBelowInputAsync` 的 `DispatcherOperation` 分配（缓存或改为 `await Task.Yield()` + 调度器自检）。
4. **诊断计量**：把 `DiagApplyAllocBytes` 等 `GC.GetTotalAllocatedBytes` 采样改为仅在 `StartTrace.Enabled` 或采样计数开启时执行；同步修正 `RelieveHeapPressure` 注释。
5. **内存收口**：保留 `MemoryGuard` 观测，但把阈值源统一到 `SessionMemoryBudget` 或独立 `MemoryPolicy`，移除注释与常量的多份口径；`BigPrivateRegionsSummary` 只在显式诊断命令下执行。
6. **落盘与读回移出锁外**：`PendingUpdateQueue` 的 `_gate` 只保护短临界区入队 / 出队，溢出写入合并缓冲并批 flush，读回由后台 worker 批量完成并交给 UI；`WaitForRoomLocked` 返回后与写入前复查 `_closed`，`Dispose` 补 `PulseAll`，会话关闭先解绑 `Session.Update` 再封口释放（C-18、C-19）。
7. **调度器边界**：三档队列设容量上限或按 `source` 合并并周期清理取消项，跨线程入队经 `IUiDispatcher` 合并为一次唤醒，`Ui` 与 `SourceAttributionEnabled` 由组合根持有，`YieldBelowInputAsync` 走同一抽象（C-26）。
8. **收尾任务治理**：延迟刷新、压缩请求、额度回包、自动继续回调与工作区构造任务统一接入每会话 / 每工作区 CTS 与任务注册表，退出或回收时取消并等待，失败进入诊断日志而非静默吞掉；压缩成功后再推进 `_lastCompactionTurns`，`SendTextAsync` 透传实际派发结果（C-27、C-28）。

### 3.5 持久化层

**现状**（B1-C 后）：桌面端持久化已收敛到统一 `PersistStore`（`Services/Persistence/PersistStore.cs`）与 `AtomicFile`，评审时的策略差异与残余如下表：

| 存储 | 现状 | 证据 |
|---|---|---|
| `SharedConfig`（`~/.chatacp/agents.json` 等） | B0-2 已改锁 + 操作重放 + 损坏隔离；B1-C 新增 `Agents` 只读缓存（按 mtime / length + `Revision` 失效，`AgentsReadOnly` 不克隆供只读方使用，`Agents` 返回独立克隆；`Save` 成功 / `ReloadAgents` / `Home` 变化失效，`Save` 失败不改缓存） | `SharedConfig.cs:52-145`、`:193-296` |
| `AtomicFile` | 同目录 GUID 临时文件 + `FileStream` + `Flush(true)` + 换名重试（7 档同步退避，另有异步重载）+ `Acquire` 锁文件 15 ms 轮询（写入持有者信息 pid / 进程名 / 时间）+ `TryQuarantine`（毫秒 + GUID）；B1-C 补齐 `WriteAllBytes` / `Write(path, Stream)` 与 `WriteAllTextAsync` / `WriteAllBytesAsync`；仍无 rev / schema 版本，`MoveWithRetry` 同步分支保留 | `AtomicFile.cs:19-145`、`:148-219`、`:236` |
| `LayoutStore` | B1-C 改走 `PersistStore.Load` / `Replace`（锁 + rev + 原子写）；损坏先隔离再重建且允许写回（`WasCorrupt` 仅内部诊断属性，无外部读者）；`WorkspaceKey` 注释明确不做 8.3 短名归一（`GetFullPath` + `TrimEndingDirectorySeparator`）；`Save` 失败由 `MainWindow.LayoutPersistence.cs:180-185` 记录日志 | `LayoutStore.cs:141-181`、`MainWindow.LayoutPersistence.cs:180-185` |
| `SessionArchiveStore` | B1-C 改走 `PersistStore.Mutate`（跨进程锁 + 锁内重读 + rev + 原子写）；损坏先隔离再重建（不再按「没有归档」静默覆盖）；桶键归一为 `LayoutStore.WorkspaceKey`，读双读旧原始 cwd 键，写时移除旧键 | `SessionArchiveStore.cs:55-125` |
| `SuperagentStore` | B1-C 读改写在同一把页内锁内完成（`SaveTurns` / `SaveSession` / `MarkNotified` 共用静态 `Gate`，文件内 `__rev` 递增（只写不校验，无跨进程冲突检测，P2-2）；损坏隔离一次（`_quarantinedOnce`，不再重复隔离同一路径）并在快照暴露 `IsCorrupt`；未封装进 `PersistStore` 泛型（保留现有 `ReadState` / `MarkNotified` 语义） | `SuperagentStore.cs:150-159`、`:233-291`、`:347-368` |
| `WritePipeline`（server） | B1-C 改走 Core `Fs.AtomicFile.WriteAllBytes`（GUID 临时文件 + `Flush(true)` + 换名重试）并保留回读校验；编码检测为头尾各 64 KiB 采样 + 大文件整份流式严格 UTF-8 校验（固定 64 KiB 缓冲，P2-3），回读对 ≤ 8 MiB 精确比较、> 8 MiB 走 SHA-256 流式比较；父目录创建失败补日志 | `WritePipeline.cs:127-206`、`Fs/AtomicFile.cs:14-63`、`Text/TextCodec.cs:120-183` |
| `TaskRunner` 验证日志 / 输入文件 | B1-C 归档与 `last.log` 改 `AtomicFile.WriteAllText`，`last.log` 经进程内 `LastLogGate` 串行 + `AtomicFile.Acquire(2 s)`；输入文件迁到 `%LOCALAPPDATA%/Coax/validation-input/<工作区哈希>`（每工作区最多 20 个 / 总大小 8 MiB，按 mtime 清最旧，每次 `PrepareInput` 后 best-effort 清理）；验证日志仍留工作区（agent 与 `automation.logs` 按 `LogPath` 读取） | `TaskRunner.cs:335-373`、`:376-433` |
| `CompactionDigest` | B1-C 清空分支（原先 `File.WriteAllBytes(logPath, [])`）与 tail 分支均走 `AtomicFile.WriteAllText`（写锁 `LockWaitMs = 2 s` 不变），store 写走 `AtomicFile.WriteAllText` | `CompactionDigest.cs:333-352` |
| `TerminalRestoreStore` | B1-C 改走 `PersistStore.Load` / `Mutate`（锁 + 锁内重读 + rev + 原子写）；损坏先隔离再重建；`LoadEntries` 区分缺失 / 损坏；`MaxLines = 200` / `MaxBytesPerTab = 64 KiB` 保持 | `TerminalRestoreStore.cs:85-199`、`:242-250` |
| `GrokTranscriptLog` sidecar | B1-C 正常追加路径补 `Flush(flushToDisk: true)`，文件头升 v2（`crc=<8 hex>` 锚点主体 CRC32），v1 头兼容读取并升级 v2；v2 校验不匹配或截断回退重建，重建与 `ResetLocked` 改 `AtomicFile.WriteAllBytes`；`ValidateAnchors` 既有约束保留 | `GrokTranscriptLog.cs:971-1027`、`:1029-1124`、`:1201-1235` |

B1-C（2026-12-19）已按上表收口 P-02…P-06 与 `Agents` 只读缓存；仍存：`SuperagentStore` 保留页内静态 `Gate` + 文件内 `__rev`（只递增不校验）+ 隔离一次语义（未套 `PersistStore` 泛型），`SharedConfig.Load("agents.json")` 直接路径与缓存路径对损坏文件处置不同（前者 `IsCorrupt` 拒绝写盘、后者隔离后重建，P2-5），Core 侧 `AgentsConfig.cs:383-387`、`ServerConfig.cs:172`、`DshHistoryMutations.cs:82`、`GrokSessionDisk.Mutations.cs:41`、`DshSessionDisk.cs:291` 的分散临时文件写法未收敛（R6 记入 BACKLOG），掉电 / 强杀窗口需运行验证。

**调整建议**：

1. 抽出统一的 `PersistStore`（键 → 模型）抽象，统一：同目录 GUID 临时文件、`Flush(true)` + 原子替换、跨进程锁（含持有者信息与超时）、schema 版本、损坏隔离与重建、变更通知。
2. 明确数据分级：共享配置与任务账本必须原子 + 锁；会话历史与转录可容忍尾行丢失（不强制 fsync，但在文档中写明）；派生缓存（sidecar、布局）可重建且损坏不阻断主流程。
3. 修正 `SharedConfig`：区分「文件不存在」与「损坏」；损坏时先 `TryQuarantine` 并拒绝覆盖；增加按 `LastWriteTimeUtc` / `Length` 失效的只读缓存，减少高频 `Load` 磁盘 IO。
4. `LayoutStore` 改用 `AtomicFile` 语义、不要吞关键错误、`WasCorrupt` 隔离后允许重建；`SessionArchiveStore` / `SuperagentStore` 读改写进入锁并在写前校验 rev。
5. `WritePipeline` 改为临时文件 + 原子替换（保留编码嗅探）；`TaskRunner` 验证日志走原子写，输入文件移到 `%LOCALAPPDATA%` 或受控临时目录并加轮转 / 总量上限。

### 3.6 终端与 PTY 宿主

**现状**：存在两条终端渲染路径：默认 Iciclecreek/XTerm 控件与 `COAX_TERMINAL_LEGACY=1` 启用的旧自绘 `VtTerminal`（`TerminalViewModel.cs:390-391`）。旧路径自实现 OSC 52（剪贴板写入，`VtTerminal.cs:HandleClipboard`）、OSC 8（链接表，`HandleHyperlink`）、回放净化与快照重建；两条路径的 OSC 策略已在 B1-3 / S-10（2026-12-19）收口到共享 `Services/TerminalOscPolicy.cs`：默认禁止 OSC 52 写系统剪贴板、选择子只接受 c / s / p、单次写入上限 100 KB、读请求不回应；OSC 8 只接受长度 ≤ 2048 的 http/https 链接、链接表容量上限 512、`Reset()` 清空两张表。默认控件路径在 `TerminalPanel.ApplySettings` 构造 `TerminalOptions` 时显式设置 `ClipboardReadEnabled = false`、`ClipboardWriteEnabled = TerminalOscPolicy.ClipboardWriteEnabled`（固定关闭：`ClipboardWriteEnabled => false` 常量，待后续显式策略）、`MaxClipboardBytes = TerminalOscPolicy.MaxClipboardWriteBytes`（100 KB）；`UrlClicked` 携带 `e.FromSequence` 交给 `OpenLink`：http/https 走启动器，非 OSC 8 的 `path[:line]` 经 `TerminalOscPolicy.TryResolveFileReference`（`WorkspacePolicy`）落在工作区内才 `RequestFileReference`，其余忽略并记日志。默认路径不喂 `VtScreen`（`TerminalViewModel.FeedControlOutput` 只推 `_history`，`FlushOutput` 才 `_screen.Feed`），旧路径 OSC 处理在默认路径不生效。宿主侧：`PtyHostServer` 有 `Local\` mutex、`CurrentUserOnly` 管道（已统一走 `LocalEndpointPolicy.CreateUserPipe`）、空闲巡检与 `ATTACH` 顶替；`TerminalHost` 进程内 ConPTY 启动与输入写入持锁同步；`PtyOutputFanout` 每读端无界队列；`TerminalHostPtyConnection` 用反射构造 `PtyExitedEventArgs`。

**调整建议**：

1. **单一能力策略层**：把「终端能力边界」（剪贴板、超链接、查询应答、标题）定义为与渲染实现无关的策略对象，两条路径共用；OSC 52 默认拒绝或需用户确认并限制载荷（如 100 KB），OSC 8 链接表设容量与 URI 长度上限，`Reset()` 清空；退役旧路径前保持两者行为一致。
2. **有界通道与背压**：`PtyOutputFanout.FanoutStream` 改为有界通道（按块或字节），溢出按明确策略背压或丢弃最旧块并注入「输出已截断」标记；`TerminalHost.SendAsync` 改为独立有界写队列 + 异步写出，锁只保护状态不跨越 I/O，`Stop` / `Dispose` 先取消写循环。
3. **句柄生命周期**：`TerminalHost.StartCore` 增加统一失败回滚块（`ClosePseudoConsole(hpc)`、关闭 `inWrite` / `outRead`）；`PtyHostClient` 读路径加超时与单行长度上限；`KillAsync` 返回实际等待结果的任务；`PtyExitedEventArgs` 构造改为公开事件或裁剪安全回调，反射仅作兜底。
4. **净化器**：只在一处净化（journal 生成侧）；`IsCsiQuery` 区分 `CSI Ps SP q`（DECSCUSR）、kitty 键盘查询与真正查询；`StringEscape` 记录前态（OSC / DCS）；`ResetJournal` 同步重置 `TextDecoder`。

### 3.7 UI、可访问性与生命周期

**现状**：

- `MarkdownView` 在 `OnDetachedFromVisualTree` 释放解析 CTS、图片租约与解析缓存（`MarkdownView.cs:557-568`），`AutomationPeer` 完整（`MarkdownViewAutomationPeer.cs`）；`TerminalRowView` 有 `TerminalRowAutomationPeer` 并成对订阅 / 退订设置变更；`LegacyTerminalPanel` 实现 `IValueProvider` 与 `LiveSetting=Polite`。
- `TranscriptVirtualizingPanel` 处理焦点回收，但无 `AutomationPeer` 或 live region；`MainWindow.axaml:4465` 仅 toast 区域设置 `LiveSetting="Polite"`。
- `AccessibilityNames` 以 ToolTip / Content / 首个 TextBlock 兜底 `AutomationProperties.Name`，并生成稳定 `AutomationId`；但无稳定祖先时使用视觉路径（`#0/2/5`）并在 `PositionalIds` 标记为不稳定（`AccessibilityNames.cs:18-22`、`73-125`），且跳过 `TemplatedParent != null` 的控件（`33`）。
- 生命周期约定不统一：`MainWindowViewModel.RegisterRuntime` 用 lambda 订阅 `runtime.Rows.CollectionChanged`（`MainWindowViewModel.Agent.cs:910-913`），无法退订；`QuickOpenService` 静态计时器无 `Dispose`；`QuickOpenView` 只在 `DataContextChanged` 成对退订，未处理控件卸载（`QuickOpenView.axaml.cs`）；`TranscriptAutoScroll.CancelPendingRestore` 已正确解绑 `LayoutUpdated`（`TranscriptAutoScroll.cs:585-599`，核实非缺陷）。
- 同步阻塞面：`MainWindowViewModel.Send.cs:625-626` 在非 UI 线程以 `_ui.InvokeAsync(Body).GetAwaiter().GetResult()` 同步等待 UI 线程；`Todo.cs:157-181` 的 `OwnerWorkspaceBusy` / `OwnerSessionBusy` 同样同步等待；`WorkerPool.cs:902-903`、`SuperagentSession.cs:695` 存在同族调用；`ClaimLeaderSession` 在后台 `Task.Run` 中 `Thread.Sleep(100)` 轮询 3 秒（`MainWindowViewModel.Agent.cs:933-966`，调用点 `Session.cs:106`、`SessionController.cs:258/490` 均在 `Task.Run` 内，不阻塞 UI，但占用线程池线程最长 3 秒）。

**调整建议**：

1. 为 `TranscriptVirtualizingPanel`（或会话流宿主）实现 `AutomationPeer`，提供选中行 / 可见文本摘要 / `LiveSetting`（流式完成与状态变化时通过现有节流点播报，避免每帧播报）；为 Markdown 标题提供 `HeadingLevel`；`AccessibilityNames` 的稳定 ID 以控件声明为主，位置型 ID 仅作最后兜底并在探针中允许失败。
2. 统一订阅 / 退订约定：跨对象订阅一律保存委托字段并在卸载 / 分离时退订；将 `RegisterRuntime` 的 lambda 改为具名处理器并实现注销；`QuickOpenService` 计时器纳入组合根生命周期；`QuickOpenView` 在 `DetachedFromVisualTree` 退订。
3. 消除 UI 线程同步等待：`Send.cs` 与 `Todo.cs` 的同步包装改为异步接口（调用方已是后台线程可 `await`；同线程调用直接内联），并补「UI 线程调用不死锁」单测；`WorkerPool` 的同步停止移到后台收尾。
4. 把 `async void` 事件处理器（`TerminalPanel.axaml.cs:503`、`MainWindow.FlyoutLayout.cs:319/346/353/360/558`、`MainWindow.axaml.cs:676`、`FileTreeViewModel.cs:287/440/489`、`FileViewerViewModel.cs:696`、`MainWindowViewModel.History.cs:327`、`MarkdownView.cs:2587` 等）统一改为 `try/catch` 包裹的 `async void` 或 `AsyncRelayCommand`，避免未处理异常终止进程。
5. 显示窗口与行生命周期：`RebuildDisplay` 与 `DisposeDisplayRows` 共用同一 `ReleaseDisplayRow` 清理，对 `TruncationRow` 一律 `Detach()`（U-07）；`AppendDisplayRow` 只对尾部 run 做局部规范化，`SameEntrySet` 改 O(m)（U-18）；把「折叠 / 分组 / 截断」做成纯函数投影（输入 `runtime.Rows` + 折叠状态 + 版本号，输出不可变显示条目），行对象不保存组关系也不被组行挂订阅。
6. `MarkdownView` 订阅、缓存与热路径：`ReleaseParsedState` 清空 `_blockIndices` 与悬停 / 拖拽交互状态、`RestartImages` 释放图片租约（U-12）；隐藏 / 折叠视图门控重建（U-11）；流式表格前缀复用、选区按范围校验保留、增量规范化（U-09）；`ModelRunSource` 二分化、命中测试按块定位、`Cursor` 复用（U-10）；`FlushStreaming` 只处理新增后缀（U-13）；`LayoutKeep` 按可见范围裁剪（U-19）；解析 / 布局 / 交互缓存按组提供可枚举 `Reset`，便于 detach / dispose 测试断言归零。
7. 选区、滚动与虚拟化：`TranscriptSelection` 拖拽期间缓存有序目标并按 realized 变化增量刷新、`_adapters` 随控件生命周期裁剪、锚点被回收时按 `(行, 块, 字符)` 恢复选区、`Ctrl+A` 语义与来源过滤（U-08、U-16）；面板删除无消费者的均值估算，`RowHeightCache` 引入前缀和使全表求和与锚点查找达到 O(1) / O(log n)，展开历史设预算（U-14）；粘性提示与锚点改读面板有序快照、`StickyText` 只取前缀（U-17）；`TranscriptAutoScroll` 在 `Dispose` 复位开关、`TryAttach` 校验在树、定时器释放、静态事件隔离（U-15）；预取任务异常收口与 `ToolRow.Dispose` 观察（U-20）。滚动状态（面板高度模型、`TranscriptAutoScroll`、锚点、粘性提示）收敛到单一 offset 写者，其余为只读几何投影。

### 3.8 取证代码与生产程序集

**现状**：`Views/MainWindow*.cs` 共 41 个文件 29,352 行，其中 35 个探针 / 取证文件占 23,596 行（`MainWindow.Evidence.cs` 4,350、`MainWindow.FoldProbe.cs` 4,227、`MainWindow.Probes2.cs` 3,044、`MainWindow.TerminalMetricsProbe.cs` 1,293、其余 31 个文件 10,682 行）；`Program.cs` 含大量取证开关（`--shot*`、`--mem-soak-*`、`--ab-runtime`、`--mem-replay-*`、`--autorun` 等）与参数解析（`Program.cs:194-319`、`382-387`）；`MainWindow.Lifecycle.cs` 的 `Hook` 内嵌取证分支。探针通过 `probe.ps1` 走影子产物 `artifacts\probe\bin`，但源码与生产同程序集编译。

**调整建议**（不新增功能，只做工程隔离）：

1. 将探针 / 取证代码按 `#if COAX_PROBE` 条件编译或拆到独立项目（影子产物已独立，可把探针程序集与生产程序集分离），确保生产 AOT 产物不包含探针类型与依赖。
2. `Program.cs` 的开关解析改为声明式表（名称、是否带值、处理器），消除 `TakesValue` 与 `switch` 双清单漂移（当前漏 `--leader-pipe`、`--leader-socket`，`Program.cs:229-235` 与 `382-387`）；支持 `--` 分隔，避免位置参数被误判为启动文件（`310-316`）。
3. `ScheduleExit` 的局部 `System.Timers.Timer` 保存为字段并在退出时 `Dispose`（`Program.cs:492-511`）。

### 3.9 桌面与 server Core 的契约一致性

**现状**：desktop 与 `server/ChatACP.WorkerServer.Core` 存在并行实现与语义漂移：ACP 取消粒度（desktop 按 method 全量清 pending，server 端 `AcpClient` 同一实现被复用）、写盘方式（B1-C 已把 `WritePipeline` 收敛到 Core `Fs/AtomicFile.cs`，与桌面 `AtomicFile` 同语义但仍为两份实现）、文件读取路径（`WritePipeline.ResolveAbsolute` 无越界校验 vs 写入路径有 `AssertWorkerWriteInWorkspace`）、终端桥（desktop 自实现 `GrokTerminalBridge`，server 有 `TerminalManager`）、leader duplex 写（`AcpClient.cs:548-555` 在 `lock(_writeLock)` 内同步等待异步管道写）。两端没有共享契约测试。

**调整建议**：

1. 明确协议与写管线的归属：ACP 消息编解码、取消语义、写管线路径 / 脏文件 / stale 校验放到共享库或至少建立同一组契约测试（同一输入在 desktop 与 server 两端断言一致）。
2. `AcpClient` 在 leader 分支改为真正异步写队列（单写者 `Channel` + `SemaphoreSlim` 异步等待），去掉 `GetAwaiter().GetResult()`；server 反向请求派发加有界并发，避免线程池饥饿。
3. 统一「工作区路径解析」「原子写」「日志脱敏」三组基础原语，避免同一缺陷在两条路径上重复出现或修复不同步。

### 3.10 UI 布局、设计系统与易用性调整建议

**现状**：

- **导航与入口**：折叠态 `SidebarRail`（`MainWindow.axaml:178-265`）与展开态 `SidebarContent`（`:331-395`）各有一套「命令面板 / 主题包 / 设置 / 自动化 / TODO / 通知渠道 / Super」入口，两处布局顺序与文案并不一致（如 rail 的「新建会话」在展开态叫「新 agent」）；`ChatHeader`（`:663-686`）再放自动化、历史、导出、新会话、重启；右栏开关在 Chat 顶栏与右栏页签条之间随状态移动（`:264` 注释、`:689-696`）。
- **文案与术语**：同一动作存在「新建会话 / 新会话 / 新 agent / 新建 agent / 新建对话 / 新进程 Tab」多种叫法（`:194`、`:678`、`:413`、`:246`、`:490`、`:4267`、`:4274`）；中英文标签混用（`:708` `Chat`、`:710` `Trajectory`、`:400` `AGENT`、`:901` `GOAL`、`:1129` / `:1300` / `:3059` / `:3172` `MODEL`、`:1140` / `:1308` `REASONING EFFORT`、`:3201` `WORKFLOW · RHAI 脚本 / DAG / 预算 / 报告`）；`VpnPanel.axaml:138-158` 直接把 `enabled` / `subscriptionUrl` / `mixedPort` / `externalController` / `mode` / `pid` / `error` 作字段标签；自动化页面与抽屉混用「任务 / 作业 / Primary 作业」（`AutomationPageView.axaml:215`、`:274`）。
- **设置面板**：`SettingsCard` 固定 640×560（`MainWindow.axaml:3633-3638`），整卡单一 `SettingsScroll`（`:3643`）；「运行开关」8 项统一为「标签 + 当前值 + 切换按钮」（`:3648-3728`），无复选框语义；标签含配置键名或英文（`:3669` `auto-continue`、`:3676` `primary 创建锁`、`:3690` `计算机操作` 与 `:3696` `Computer Use` 相邻重复、`:3703` `CUA 授权` 的 Tooltip 写 `allow = 整场直接授权；elicit = …`）；值文案暴露实现参数（`MainWindowViewModel.Settings.cs:518` `--always-approve`、`:520` `stale-write`、`:550` `maxConsecutive=… prompt=…`、`:661-667` `OSC 133 命令历史`）；三处长段技术说明（`MainWindow.axaml:3710`、`:3719`、`:3727`）；保存语义混杂：终端快照 / 命令历史即改即存（`Settings.cs:681-699` 写回 `agents.json` 并 `AddAction`），背景图、字体、终端外观要按「应用…并写回」按钮（`MainWindow.axaml:3758`、`:3796`、`:3853`）；底部 `SettingsFacts` 展示 `EOL/BOM`、`wci.llm`、`桥契约清单`、`宿主专用键` 等诊断信息（`Settings.cs:583-617`），打开面板即启 `UiWorkScheduler.SourceAttributionEnabled`（`:610`）。
- **空态、加载与错误**：主空态正文写「agent 的工具调用会以 ChatACP 的脊柱行呈现」（`MainWindow.axaml:818-822`）；未配置 Super 模型时提示暴露 `~/.chatacp/agents.json` 的 `superagent.model`（`MainWindowViewModel.Superagent.cs:75`）；TODO 空态写「agents.json todoAutopilot.enabled」（`TodoPageViewModel.cs:219`）；通知渠道页头与表单写 `~/.chatacp/coax-channels.jsonc`、`Webhook`、`chatId`、`lark-cli / OpenAPI`、`oc_…`（`NotificationChannelsPageView.axaml:60`、`:171-187`）；自动化空态与占位写「所有工作区的 Primary 作业」「tasks.json 的 label」（`AutomationPageView.axaml:215`、`:274`）；AgentRun 空态自造「用户自己的 shell」（`AgentRunPageViewModel.cs:415`）；加载措辞两套（`MainWindow.axaml:600`「正在准备工作区…」与 `:4497`「正在载入工作区…」）；`EmptySuggestions` 三条中两条偏开发者（`MainWindowViewModel.cs:2702-2707`），`UseSuggestion` 只填充输入框不发送（`:2709-2714`，正面）。
- **快捷键与命令面板**：`ShortcutList` 25 条（`MainWindowViewModel.History.cs:609-636`）；`OnKeyDown` 还处理 `Ctrl+R` 重启（`MainWindow.LayoutPersistence.cs:1300`）、`Ctrl+Enter`（`:1237`）、`Ctrl+Shift+Enter` 编排（`:1229`）、终端 `F3` / `Shift+F3`（`:1085-1090`）与 `Ctrl+Shift+↑/↓`（`:1093`）、终端内 `Ctrl+Shift+F` 的搜索分区（`:1261`），均未列入一览；`r` 只对最近点击的 `_rawTarget` 生效（`:1132`），`E/l/h` 以最近目标行为准（`:1109-1134`），界面无指示；一览页脚写「按键处理集中在 MainWindow.OnKeyDown（隧道段）」（`MainWindow.axaml:3626`）；命令面板模型只有 `name / description / source`（`MainWindowViewModel.cs:272`），行模板不显示键位（`MainWindow.axaml:3588-3598`）。
- **可发现性与提示**：图标动作主要靠 ToolTip（`MainWindow.axaml` 119 处）；TODO / 自动化 / 通知渠道的行尾「⋯」（`TodoPageView.axaml:139/200/269/327`、`AutomationPageView.axaml:132`、`NotificationChannelsPageView.axaml:104`）所在行未见 ToolTip；左栏工作区与会话树（`MainWindow.axaml:459-570`）没有过滤输入；`ContextUsagePopover` 由 `ContextDonutHit`（`:1171-1173`）悬停 140 ms 打开（`MainWindow.FlyoutLayout.cs:825-837`），面板 `IsHitTestVisible="False"`（`MainWindow.axaml:3547-3548`，设计见 `ContextUsagePanel.axaml:8`），无法键盘聚焦或固定；`FileTreePanel.axaml:128-131` 未加载态只有一句话和一个「加载」按钮。
- **焦点与可访问性**：全局焦点环来自 `SemiCompat.axaml:22-28` 的 `DefaultFocusAdorner`（说明见 `App.axaml:119-122`），仅 `optionBtn` 有自定义 `:focus-visible`（`CoaxControls.axaml:423-426`）；`railBtn` / `iconBtn` / `tabClose` / `chatTab` / `ftRow` / `suggestionChip` 等类未见显式 `:focus-visible` 规则（实际可见性需运行验证）；`AccessibilityNames.Apply` 只在 `Services/FocusTrap.cs:70` 与 `Views/MainWindow.FlyoutLayout.cs:49` 调用，主树动态生成的工作区、会话与页签行未补名；`AutomationProperties.AutomationId` 在 `QuickOpenView` / `FileViewerPanel` / `TerminalPanel` / `SourceControlPanel` / `VpnPanel` / `ContextUsagePanel` 中为 0 处；`FocusTrap`（7 个浮层引用）、`ToastHost` `LiveSetting="Polite"`（`MainWindow.axaml:4462-4465`）为正面。
- **字号与令牌**：Views 有 38 处硬编码 `FontSize`，其中 `MainWindow.axaml:238`（9px 运行计数徽标）、`:327` / `:360` / `:446` / `:538` / `:546`（10px）、`:2987`（10.5px）、`QuickOpenView.axaml:50/65`（10.5px）等低于 `AGENT.md` §2 的 13px 正文口径，且不随「界面与列表」滑块（`MainWindow.axaml:3784-3788`）缩放；Views 与 Themes 共 57 处硬编码色值（`MainWindow.axaml:1377/2311/2317/2359/2362/3537/3570`、`QuickOpenView.axaml:15/37/38`、`VpnPanel.axaml:11/48`、`AutomationPageView.axaml:328`、`MainWindowStyles.axaml:47`、`CoaxControls.axaml` 15 处、`Scoped.Chat.axaml` 10 处、`Scoped.Sidebar.axaml` 7 处、`Scoped.Details.axaml` 9 处），其中 `Scoped.Sidebar.axaml:222-237` 与 `Scoped.Details.axaml:2206-2221` 重复同一组文件类型图标色。
- **动效与破坏性操作**：`Window.noMotion` 只关闭 `Border.chMenu` 与 `Border.navPopover` 的过渡（`App.axaml:126-131`）；主空态 `emptyGlow` / `emptyRing` 有 3.2 s / 12 s 动画（`Scoped.Chat.axaml:1126-1171`），`StartupVeil` 有 160 ms 淡出（`MainWindow.axaml:4484-4492`），均不在 `noMotion` 规则内；删除确认仅会话历史实现（`MainWindowViewModel.History.cs:409-420`、`:642-644`），TODO / 自动化 / 通知渠道直接删除（`TodoPageViewModel.cs:585-588`、`AutomationPageViewModel.cs:288-291`、`NotificationChannelsPageViewModel.cs:162-167`、`:259`）。

**调整建议**（全部落在已有页面、已有控件与已有功能上）：

1. **术语表与文案统一（X-01、X-02）**：建立单一术语表并在主题字典或 ViewModel 文案资源中引用；同一动作统一为一个名字（「新建会话」用于新会话；「新建 agent」专指在指定工作区起会话；「新建对话」与「新进程 Tab」按 worker 语义定名或收进同一分组）；`GOAL` / `MODEL` / `REASONING EFFORT` / `Chat` / `Trajectory` 中文化或保留英文并配中文 ToolTip；`WORKFLOW` 面板标题与自动化抽屉的「任务 / 作业」术语统一；VPN 字段改中文标签并保留键名 ToolTip。验证：grep 术语冲突清单归零；`probe.ps1 shot ui-surface -Full` 布局树与截图对照；不改绑定键名。
2. **设置面板重构（X-03、X-15）**：在 `SettingsCard` 内沿用 `fieldLabel` 分成「运行开关 / 登录鉴权 / 外观与字体 / 终端 / 诊断」，顶部加过滤输入；「切换」行改为复选框 / 开关语义并保留当前值的可读说明；标签只写用户语言，`auto-continue`、`primary 创建锁`、`allow` / `elicit`、`--always-approve`、`stale-write`、`maxConsecutive`、`ignoreBracketedPasteMode` 等键与参数只出现在 Tooltip 或诊断区；即改即存与「应用…并写回」统一或明确标注保存状态；长段说明折叠到「说明」入口；`SettingsFacts` 移入默认折叠的「诊断」节，`宿主专用键` 与 `wci.llm` 等不再出现在普通设置浏览路径；`UiWorkScheduler.SourceAttributionEnabled = true` 只在诊断节展开时开启。验证：640×560 设置卡截图与布局树；写回 `agents.json` / `coax-terminal.json` 的键值不变（单测或探针）。
3. **入口与导航收敛（X-01）**：折叠 rail 与展开侧栏共用同一入口清单渲染，不再手写两套；rail 承担一级导航（工作区 / 自动化任务 / TODO / 通知渠道 / Super / 设置），展开态只追加二级动作（工作区列表、新建 agent）；`ChatHeader` 只保留会话级动作，重复的「自动化任务」入口只留一个主入口；右栏开关固定位置或两处使用同一提示文案。验证：两态截图对照；命令面板与快捷键覆盖全部入口。
4. **破坏性操作确认一致（X-06）**：复用 `PendingDeleteSession` 的确认条（含对象名称、后果、不可恢复说明、确认与取消），为 TODO、自动化任务、通知渠道行尾删除与渠道编辑态删除统一接入；终端关闭确认沿用现有开关（`MainWindow.axaml:3822-3823`）。验证：各页点击删除先出确认，取消后数据保留；探针与单测同步。
5. **空态与加载文案（X-05、X-14）**：主空态改「工具调用会以可折叠的步骤行显示」；TODO、自动化、通知渠道、Super 未配置等空态先写用户目标与下一步，`agents.json` / `tasks.json` / `coax-channels.jsonc` / `superagent.model` / `lark-cli` 等技术细节收进「高级」Tooltip 或诊断区；统一「正在准备工作区…」与「正在载入工作区…」；`EmptySuggestions` 保持只填不发，示例文案覆盖通用任务并标注需要工作流时的前提；`FileTreePanel` 未加载态补一句说明。验证：grep 配置路径与键名不出现在空态与页头（Tooltip 除外）；各页截图。
6. **快捷键与命令面板（X-04）**：`ShortcutList` 由单一快捷键表生成（与 `OnKeyDown` 分支同源），补齐 `Ctrl+R`、`Ctrl+Enter`、`Ctrl+Shift+Enter`、终端 `F3` / `Shift+F3`、`Ctrl+Shift+↑/↓` 与终端内 `Ctrl+Shift+F` 分区；按「全局 / 会话 / 文件 / 终端」分组；命令面板显示键位；删除 `MainWindow.axaml:3626` 的实现细节脚注改为用户说明；`E/l/h/r` 的目标行给出可见指示或收进已有右键菜单。验证：单测比对快捷键表与 `OnKeyDown`；快捷键与命令面板截图。
7. **可发现性（X-07、X-08）**：为行尾「⋯」与无 ToolTip 的图标钮补 `ToolTip.Tip` 与 `AutomationProperties.Name`；左栏工作区与会话树复用既有筛选思路加过滤输入；`ContextDonutHit` 改为可点击 / 可键盘聚焦并复用 `FocusTrap` 打开同一 `ContextUsagePopover`（保留 hover 快捷打开），或提供固定状态；不新增页面。
8. **可访问性补齐（X-09、X-10）**：为 `railBtn` / `iconBtn` / `tabClose` / `chatTab` / `ftRow` / `suggestionChip` 补显式 `:focus-visible` 描边（沿用 `App.axaml:119-122` 的两层描边，不叠加 BoxShadow）；主树动态行在生成或切换时补 `AccessibilityNames.Apply`；QuickOpen / FileViewer / Terminal / SourceControl / Vpn / ContextUsage 的关键控件补 `AutomationId`。验证：Narrator / NVDA 走查（需运行验证）；`ui.tree` 断言 AutomationId 稳定；焦点环截图。
9. **字号与令牌收口（X-11、X-12）**：9–10.5px 固定字号抬到可读下限并改引用 `CoaxFs*` 动态资源（随「界面与列表」字号缩放）；Views 与 Themes 的 57 处硬编码色值改 `DynamicResource`，`Scoped.Sidebar` 与 `Scoped.Details` 重复的文件类型图标色合并到 `CoaxPalette`；阴影改资源令牌。验证：硬编码计数归零或有白名单说明；暗底对比度采样与截图对照。
10. **动效与响应式（X-13）**：`noMotion` 规则覆盖空态呼吸（`Scoped.Chat.axaml:1126-1204`）、`StartupVeil` 淡出与其余常驻动画（关闭时直接硬切），或由 `MotionPolicy` 统一注入；保留 `LayoutMath` 收缩链、`LayoutHint`、`ApplyComposerFit` 与窄窗 rail + `SidebarScrim` 的现有做法；回归 640×560 设置卡与窄窗下设置段滚动 / 焦点不出框（`MainWindow.axaml:3641-3642` 记录的历史修复不回退）。验证：关闭动效后的截图对照；1024 / 900 / 760 三档窄窗布局树。

## 4. 缺陷排查清单

### 4.1 严重级别定义与统计

| 级别 | 定义 | 数量 |
|---|---|---|
| P0 | 可导致任意本机命令执行、不可逆数据删除、跨进程共享配置被抹除或同一会话并发双回合；必须在其他改动之前修复 | 5 |
| P1 | 授权 / 隐私边界失效、确定性资源泄漏或长时间阻塞、多会话互相干扰、持久化可能丢数据、热路径 O(n²) / 无界积压 | 44 |
| P2 | 健壮性、边界条件、可维护性、可访问性、性能优化与工程卫生 | 42 |
| 合计 | | 91 |

统计口径：初写 49 条（S-01…S-16、C-01…C-15、T-01…T-06、P-01…P-06、U-01…U-06）；并入会话并发审计新增 C-16…C-28（P0 2 条、P1 8 条、P2 3 条）与 UI 渲染审计新增 U-07…U-20（P1 6 条、P2 8 条）；UI 布局、设计与易用性专栏新增 X-01…X-15（P1 6 条、P2 9 条）。与既有条目重叠的发现不重复计条。

下表按领域分组，每条给出位置（路径:行号）、机制、影响、修复方向与验证方式。「状态」列区分「代码已证实」与「需运行验证」。

### 4.2 授权与本地安全边界（S）

**S-01｜P0｜自动化 `script` / `precheck` 可免审批执行本机命令｜状态：代码已证实｜实施：已修复（B0-1，2026-12-18；一次性审批票据归 B1，当前模型侧恒拒）**
- 位置：`desktop/Coax.Desktop/Services/CoaxCommandRegistry.cs:354-376`（`automation.create`，`RequiresApproval: false`，参数含 `precheck` / `task` / `script`）、`CoaxCommandRegistry.cs:498-530`（`automation.edit`，`RequiresApproval: false`，参数含 `precheck` / `task` / `script`（513-515））、`CoaxCommandRegistry.cs:552-556`（`automation.run`，`RequiresApproval: false`）、`CoaxCommandRegistry.cs:542-548`（`automation.enable`，免审批可重新启用已停用的脚本作业）、`CoaxCommandRegistry.cs:98-100`（仅 `RequiresApproval && !approved` 才拒绝）、`Services/Superagent/SuperagentTools.cs:934` 与 `:664`（固定 `approved: false`）、`SuperagentTools.cs:192`、`:720-731`（模型可直接调用的 `create_automation` 走 `CreateAutomationCoreAsync`，不经过注册表）、`Services/AutomationService.cs:1016`（`ExecuteJobAsync`，961-1030，`_tasks.RunCommandAsync(job.Script!, options)`）、`AutomationService.cs:602`（`Tick`，530-620，`CronPrecheck.RunAsync(job.Precheck!, 60_000)`）、`Services/TaskRunner.cs:168-200`、`253-272`（以 `powershell.exe` / `cmd.exe` 执行）。
- 机制：Superagent 工具面以 `approved: false` 调注册表；`automation.create` / `automation.edit` / `automation.run` / `automation.enable` 未被标记为需审批；`ExecuteJobAsync` 与 `CronPrecheck` 把 `script` / `precheck` 交给 `TaskRunner` 执行。模型在一次回合（包括 `_autoTurn` 自动继续轮）内即可创建并触发携带任意脚本的持久化作业；注册表门禁覆盖不到直接工具 `create_automation`（`SuperagentTools.cs:192`、`:720-731`）。
- 影响：任意本机命令执行；作业持久化在 `cron.json` 中，后续按 cron 重复触发；用户侧无确认弹窗。加门禁后模型侧恒定被拒，须由用户在界面执行；`coax_capabilities` 的 `requiresApproval` 需同步为 `RequiresApproval || Destructive`。
- 修复方向：在 `ExecuteAsync` 对 `RequiresApproval || Destructive` 或运行时谓词命中的命令强制审批（谓词在 UI 线程求值，异常按需授权处理；一次性审批票据归 B1，当前语义为模型侧恒拒，生产无 `approved: true` 调用点）；`automation.create` / `automation.edit` 携带 `script` / `precheck` / `task` 时同样强制审批，`automation.edit` / `automation.run` / `automation.enable` 对命令类目标作业共用同一谓词复核，`automation.create` 的 `action=jobToggle` 按目标作业复核；`todo.create` / `todo.edit` / `todo.complete` 对命令类检查项（`kind: command`）同样强制审批；直接工具 `create_automation` 改走注册表同一门禁；`SuperagentTools` 自动继续轮返回 `PERMISSION_REQUIRED_AUTO` 已具备（`CoaxCommandRegistry.cs:98-100` + `SuperagentTools.cs:664`、`:934`），无需改动；保留纯 `prompt` / `turn` 作业的既有免审批行为。
- 验证方式：单测覆盖 `automation.create(script=...)` 未审批被拒绝、已审批成功；`automation.edit` / `automation.run` / `automation.enable` 对命令类字段 / 作业未审批被拒绝；直接工具 `create_automation` 未审批被拒绝；拒绝路径与批准路径审计日志脱敏；`probe.ps1 shot superagent` 探针回归；审计日志确认拒绝路径无副作用。
- 实施（B0-1，2026-12-18）：`CoaxCommandRegistry.ExecuteAsync` 门禁改为 `RequiresApproval || Destructive` + 可选 `ApprovalPredicate`（UI 线程求值，异常按需授权处理），拒绝与成功路径均写审计（`denied=true` / `approved=` / `auto=` / `reason=`，`Summarize` 脱敏）；5 条描述符置 `RequiresApproval: true`；`automation.create` / `edit` 加命令字段谓词、`automation.edit` 与 `automation.run` / `enable` 加目标作业谓词、`automation.create` 的 `action=jobToggle` 按目标作业复核（`AutomationEditNeedsApproval` / `AutomationCreateNeedsApproval` / `AutomationJobNeedsApproval`，查不到作业 fail-closed）；`todo.create` / `todo.edit` 的 `checksJson` 含 `kind=command` 与 `todo.complete` 命中命令类检查项时强制授权（`ChecksJsonNeedsApproval` / `TodoCompleteNeedsApproval`，后者与 `TodoStore.CheckFromJson` 一致把非 `fileContains` kind 视为命令类，查不到条目 / 返回形状异常 fail-closed）；直接工具 `create_todo` 改走注册表、MCP `todo_append_check` 拒绝追加命令类检查项（`TODO_PERMISSION_REQUIRED`）；MCP `todo_complete` 不经注册表（命令类检查项来源受 create / edit / append 约束）；`SuperagentTools.CreateAutomationAsync` 改走 `CommandAsync("automation.create", ...)`；`CapabilitiesAsync` 的 `requiresApproval` 改为 `RequiresApproval || Destructive`；`coax_do` 工具描述与 `SuperagentSession.BuildSystemPrompt` 补「`PERMISSION_REQUIRED` / `PERMISSION_REQUIRED_AUTO` 时请用户在界面执行，不要重试」。证据：`desktop/Coax.Desktop.Tests/Superagent/CoaxCommandRegistryTests.cs`（`Destructive_Without_RequiresApproval_Is_Gated_And_Audited_With_Redaction`、`Validation_Runs_Before_Destructive_Gate`、`ApprovalPredicate_Gates_Runtime_Condition_And_Audits`）、`SuperagentCommandSurfaceTests.cs`（`All_Destructive_Commands_Are_Gated_And_Reach_Handler_Only_When_Approved`、`Automation_Edit_Command_Fields_Require_Approval`、`Automation_Edit_Existing_Command_Job_Requires_Approval`、`Automation_Create_JobToggle_Targeting_Command_Job_Requires_Approval`、`Todo_Command_Checks_Require_Approval_On_Create_Edit_Complete`、`Todo_Complete_Fails_Closed_On_Missing_Or_NonFileCheck_Kind`、`Automation_Run_And_Enable_Require_Approval_Only_For_Command_Jobs`、`Capabilities_RequiresApproval_Matches_The_Gate`）、`SuperagentTodoAutomationTests.cs`（`CreateTodo_With_File_Checks_Writes_Item_And_Appends_Order`、`CreateTodo_Command_Check_Requires_Approval_And_Registry_Approved_Path_Writes_It`）、`TodoAutopilotTests.cs`（`AppendCheckTool_Rejects_Command_Check_And_Accepts_FileCheck`）、`SuperagentCapabilityTests.cs`（`AutomationCreate_All_Turn_Job_Keeps_Absolute_Script_And_Channels`、`AutomationCreate_Allows_Script_Only_Jobs_But_Rejects_Agent_Fields_For_Super` 等）；`build.ps1 -Dev -Fast` 0 warning / 0 error，desktop 单测 792 例全绿。

**S-02｜P0｜`Destructive: true` 不参与门禁，破坏性命令免确认｜状态：代码已证实｜实施：已修复（B0-1，2026-12-18）**
- 位置：`CoaxCommandRegistry.cs:447-451`（`session.delete`）、`:533-537`（`automation.delete`）、`:687-691`（`workflow.delete`）、`:744-746`（`todo.delete`）、`:843-847`（`chat.reject-hunk`）；另有第 6 条 `notification.channels.delete`（`:597-599`）已是 `RequiresApproval: true, Destructive: true`；`notification.channels.upsert`（`:581-594`）是既有 `RequiresApproval: true` 的正例；`CoaxCommandRegistry.cs:98-100`（拒绝路径提前 return，绕过 `:114-116` 的 `_audit?.Invoke`，生产接线 `MainWindowViewModel.Superagent.cs:107`）；`SuperagentTools.cs:934`。
- 机制：执行门禁只看 `RequiresApproval`，上述 5 条命令同时 `RequiresApproval: false, Destructive: true`；`SuperagentTools` 固定 `approved: false`；拒绝路径当前不写审计。
- 影响：模型或自动继续轮可无确认永久删除磁盘会话目录（描述写明「不可恢复」）、删除 TODO / 自动化作业 / 工作流，或撤回用户未提交的 hunk；拒绝动作无审计记录。
- 修复方向：`ExecuteAsync` 对 `RequiresApproval || Destructive` 默认要求 `approved: true`（低风险内部批量调用走显式白名单）；修正 5 条描述符使其 `RequiresApproval: true`；`Destructive` 进入工具描述与审批卡文案；拒绝路径先写审计再返回。
- 验证方式：参数化单测遍历所有 `Destructive: true` 命令断言未审批返回 `PERMISSION_REQUIRED`（`autoContinue` 返回 `PERMISSION_REQUIRED_AUTO`）且 handler 未被调用；拒绝路径产生审计行且脱敏；`superagent` 探针回归；确认审计日志记录审批结果（拒绝路径审计为 B0-1 新增）。
- 实施（B0-1，2026-12-18）：5 条命令改为 `RequiresApproval: true, Destructive: true`，第 6 条 `notification.channels.delete` 被同一门禁覆盖；`ExecuteAsync` 对未审批的 `Destructive` 命令返回 `PERMISSION_REQUIRED` / `PERMISSION_REQUIRED_AUTO` 并写拒绝审计（`denied=true reason=destructive approved=False auto=`，参数经 `Summarize` 脱敏），成功路径审计补 `approved=` / `auto=`；`CapabilitiesAsync` 的 `requiresApproval` 同步为 `RequiresApproval || Destructive`。证据：`desktop/Coax.Desktop.Tests/Superagent/CoaxCommandRegistryTests.cs`（`Destructive_Without_RequiresApproval_Is_Gated_And_Audited_With_Redaction`）、`SuperagentCommandSurfaceTests.cs`（`All_Destructive_Commands_Are_Gated_And_Reach_Handler_Only_When_Approved`、`Todo_Delete_Stays_Reachable_For_Done_Items`、`Capabilities_RequiresApproval_Matches_The_Gate`）。

**S-03｜P1｜无 `PermissionSelector` 时默认自动允许；反向终端桥无工作区约束｜状态：代码已证实（宿主接线已静态核实）｜实施：已修复（B0-3，2026-12-18；B1-A 收口 env 白名单与 agent 侧 `--always-approve`；一次性审批票据不实施（放宽项）；worker 恒批准为既定放宽项）**
- 位置：`desktop/Coax.Acp/GrokSession.cs:1918-1927`（`PermissionSelector is not null ? ... : DefaultPermissionChoice(request)`）、`:1963-1971`（优先 `allow_once` / `allow_always`）、`:1911`（case 块 1904-1911，终端桥以 `CancellationToken.None` 调用）；`GrokTerminalBridge.cs:137-139`（`cwd` 直接取入参，`useShell` 默认 `true`）、`:141-149`（`env` 任意覆盖，`Create` 123-200）。
- 机制：未注入选择器的路径在权限请求时自动选择允许（`DefaultPermissionChoice`）；反向终端桥接受任意 `command` / `args` / `cwd` / `env` 且默认走 shell，无工作区根校验，也无符号链接解析。宿主接线静态核实：窗口内所有会话都经 `SessionController.CreateAsync`（139-280），在 `StartAsync`（220）之前调 `host.HookSession(runtime)`（`SessionController.cs:218`）；`Hook` 在 `MainWindowViewModel.Agent.cs:1720` 注入 `PermissionSelector = request => RequestPermissionAsync(runtime, request)`；`RequestPermissionAsync`（`MainWindowViewModel.Session.cs:1465-1507`）有真实策略（`ConfirmPolicy.Explain` 三态 + `ApprovalAskMode`）。生产只有两处 `new GrokSession`：`SessionController.cs:172`、`WorkerPool.cs:506`；`WorkerPool.cs:1434-1437` 对 worker 恒自动批准（显式策略，§11-4）。
- 影响：(a) 无选择器兜底 `DefaultPermissionChoice`（1963-1971，含 `Options[0]` 兜底）今天只被测试 / Spike 命中；(b) `WorkerPool.cs:1434-1437` worker 恒自动批准（显式策略，§11-4）；(c) agent 侧默认带 `--always-approve`（`GrokSession.cs:16`、`GrokLaunchProfile.cs:19/73`、leader `YoloMode` `GrokSession.cs:674`），窗口由 `AlwaysApprove = !ApprovalAskMode`（`MainWindowViewModel.Agent.cs:1633`）控制，agent 可能根本不发权限请求；终端桥可越出工作区。
- 修复方向：缺省策略改为拒绝或挂起等待超时；只有显式策略回调（窗口 `RequestPermissionAsync` / worker `WorkerPoolOptions.AlwaysApprove`）才允许自动批准；`GrokTerminalBridge.Create` 校验 `cwd` 落在工作区根内（解析 junction / 符号链接），`useShell` 与 `env` 覆盖按统一策略裁决（策略落在 `Coax.Acp` 便于单测，B1-2 再让 `SuperagentPaths` 委托，避免两套实现）；`HandleAsync` 传会话级取消令牌。
- 验证方式：单测断言无选择器时返回 `cancelled`、有选择器走选择器；构造 `cwd=..\..`、绝对越界、工作区内 junction 指向外部均拒绝；`env` 覆盖 `PATH` 等按规则拒绝；`shell=true` 默认拒绝、显式 `AllowShell` 放行；会话关闭时等待中的终端调用取消；`probe.ps1 shot` 回归（自动继续 / TODO / cron `@super` 行为需运行验证）。
- 实施（B0-3，2026-12-18）：`GrokSession` 权限分支在 `PermissionSelector is null` 时返回 `{outcome: cancelled}` 并删除 `DefaultPermissionChoice`；新增会话级 `_sessionCts`，终端桥 `HandleAsync` 使用该令牌并在 `DisposeAsync` 取消 / 释放；新增 `desktop/Coax.Acp/GrokTerminalPolicy.cs`（`TryResolveCwd` 逐段解析链接、要求目标目录已存在；`IsAllowedEnvKey` 拒绝 `PATH` / `PATHEXT` / `COMSPEC` / `SystemRoot` / `WINDIR` / `SYSTEMDRIVE` / `LD_PRELOAD` / `LD_LIBRARY_PATH` / `DYLD_INSERT_LIBRARIES` / `PSMODULEPATH` / `DYLD_LIBRARY_PATH` / `GIT_SSH` / `GIT_SSH_COMMAND` / `NODE_OPTIONS` / `PYTHONSTARTUP` / `PYTHONPATH` / `PYTHONHOME` / `PERL5OPT` / `RUBYOPT` / `JAVA_TOOL_OPTIONS` / `__COMPAT_LAYER` / `HTTP_PROXY` / `HTTPS_PROXY` / `ALL_PROXY` / `NO_PROXY` / `BASH_ENV` / `ENV` / `SHELLOPTS` / `PROMPT_COMMAND` / `IFS`（共 30 键，`GrokTerminalPolicy.cs:15-48`），黑名单完整化归 B1；`TryResolveUseShell` 默认拒绝 `shell=true`），`GrokTerminalBridge.Create` 校验 `cwd` / `useShell` / `env` 并抛 `AcpException`（`AllowShell` / `GrokSessionOptions.TerminalAllowShell` 默认 `false`，仅显式策略放行；`shell` 省略或 `false` 按 argv 直接执行）。证据：`desktop/Coax.Desktop.Tests/GrokSessionSecurityTests.cs`（`Permission_Without_Selector_Is_Cancelled`、`Permission_Uses_Selector_When_Injected`、`Selector_Returning_Null_Is_Cancelled`、`Cwd_Policy_Accepts_Inside_And_Rejects_Escapes`、`Cwd_Policy_Rejects_Junction_To_Outside`、`Env_Policy_Allows_Whitelist_And_Explicit_Extensions_Only`、`UseShell_Policy_Defaults_Deny_And_Allows_Only_With_Explicit_Strategy`、`Terminal_Create_Rejects_Shell_True_By_Default_And_Accepts_With_Explicit_Strategy`、`Terminal_Create_Rejects_Escaped_Cwd_And_Blocked_Env`、`Terminal_Create_Env_Whitelist_Accepts_Display_Keys_And_Explicit_Extensions`、`Terminal_Create_Accepts_Default_And_Inside_Cwd`、`Terminal_Wait_Is_Cancelled_When_Session_Disposes`）。B1-A（2026-12-18）收口：env 改为白名单（12 键，`AllowedEnvKeys`，fail-closed；`GrokSessionOptions.TerminalEnvAllow` 与 `GrokTerminalBridge.ExtraAllowedEnvKeys` 作显式扩展，未知键抛 `AcpException` 错误码 `ENV_NOT_ALLOWED`）；agent 侧 `--always-approve` 改为显式策略（`GrokSessionOptions` / `GrokLaunchOptions` / `WorkerPoolOptions` 默认 `false`，窗口保留 `AlwaysApprove = !ApprovalAskMode`，`WorkspaceRuntime` 对 worker 显式 `false`，leader `YoloMode` 跟随显式选项，worker 恒批准由 `WorkerPool.SelectWorkerPermission` 承担）；证据：`GrokSessionSecurityTests.cs` 上述用例与 `AlwaysApproveDefaultTests.cs`（`LaunchProfile_Does_Not_Add_Flag_By_Default`、`LaunchProfile_Adds_Flag_Only_When_Explicitly_Enabled`、`Verbatim_CommandOverride_Is_Unaffected_By_AlwaysApprove`、`Session_And_Worker_Options_Default_To_No_AlwaysApprove`、`Worker_PermissionSelector_Still_Always_Approves`）。一次性审批票据：评估结论为不实施（放宽项）——`CoaxCommandRegistry.ExecuteAsync` 仅有 bool `approved` 形参，生产调用点全部 `approved: false`，全仓无命令审批卡 / 票据生命周期 / 工具调用等待用户决策语义；落地需新增交互面，当前保持「模型侧恒拒，请用户在界面执行」的现行提示。worker 恒批准（`WorkerPoolOptions.AlwaysApprove` 现默认 `false`，批准由选择器承担）为 §11-4 既定显式策略，属放宽项。

**S-04｜P1｜MCP 终端读取开关可被绕过，`tools/call` 不执行工具过滤｜状态：代码已证实｜实施：已修复（B1-2，2026-12-18）｜证据：`TerminalAccessToggleTests.cs`**
- 位置：`desktop/Coax.Desktop/Services/McpToolSurface.cs:118-127`（`ToolEnabled`；三件套在 `:122-123` 只看 `ReadTerminalContext is not null`；`TerminalSnapshotAsync` 守卫 `:348`、`TerminalHistoryAsync` `:366`、`TerminalContextAsync` `:385`）；`Services/WorkspaceRuntime.cs:218-221`（构造时无条件装配 `ReadTerminalContext` 并把 `TerminalSnapshotEnabled` 捕获进 init 选项）、`:280-291`（运行时 setter 只写 `Bridge.TerminalSnapshotEnabled` / `TerminalHistoryEnabled`）；`ViewModels/MainWindowViewModel.Settings.cs:736-741`（开关写回 `agents.json`）与 `:779-780`（同步到运行时 `TerminalSnapshotEnabled` / `TerminalHistoryEnabled`）；`Services/McpBridge.cs:476-483`（仅 `tools/list` 应用 `ToolFilter`）、`:488-494`（`tools/call` 直接调用 handler）。
- 机制：设置关闭「agent 可读取当前终端」后，`HostToolBridge` 侧生效；`McpToolSurface` 侧三类上下文工具不受该开关约束，`terminal_snapshot` 检查的是构造时捕获的旧值，且 `tools/call` 不经过 `ToolFilter`。
- 影响：用户显式关闭终端读取权限后，注入 MCP 的 agent 仍可读取终端选区、最后一条命令、工作目录与运行中切换后的快照。
- 修复方向：开关改为 `WorkspaceRuntime` / `HostToolBridge` 共享的可变状态（或由 `McpToolSurface` 回调读取实时值）；`ToolEnabled` 与 `TerminalContextAsync` 同时检查 `TerminalSnapshotEnabled` / `TerminalHistoryEnabled`；`McpBridge` 在 `tools/call` 分发前执行 `ToolFilter` 并在未启用时返回 `tool-not-allowed`。
- 验证方式：单测覆盖「设置关闭 → `tools/list` 不含、`tools/call` 被拒、三种上下文工具被拒」；运行中切换开关后调用一致性测试；`probe.ps1 shot ui-surface` / MCP 探针回归。
- 实施（B1-2，2026-12-18）：新增共享可变状态 `Services/TerminalAccessState.cs`，`WorkspaceRuntime` 持有同一实例并同时注入 `McpToolSurfaceOptions.TerminalAccess` 与 `HostToolBridge`，`TerminalSnapshotEnabled` / `TerminalHistoryEnabled` setter 同步两处，设置页切换即时生效；`McpToolSurface.ToolEnabled` 与 `TerminalContextAsync` 按 `HostToolBridge.EffectiveToolNames` 同口径（`terminal_selection` / `terminal_cwd` 需 Snapshot，`terminal_last_command` 需 Snapshot && History，`terminal_snapshot` / `terminal_history` 各自跟随开关）；`McpBridge.DispatchAsync` 的 `tools/call` 在调用 handler 前执行 `ToolFilter`，未启用返回 `tool-not-allowed: <name>`（`isError:true` 的 MCP 结果，非 JSON-RPC error），`ToolFilter` 为 null 时不过滤（`MainWindow.Probes2.cs:316-341` 自建桥不受影响）。证据：`desktop/Coax.Desktop.Tests/TerminalAccessToggleTests.cs`（`Shared_State_Toggle_Updates_ToolList_And_ToolEnabled_Live`、`ToolsCall_Rejects_Disabled_Terminal_Tools_Without_Touching_Handler`、`Null_ToolFilter_Leaves_ToolsCall_Unfiltered`）；`probe.ps1 shot ui-surface` 23/23、`superagent` 20/20 全绿。

**S-05｜P1｜宿主工具桥路径解析无工作区约束｜状态：代码已证实｜实施：已修复（B1-2，2026-12-18）｜证据：`WorkspacePolicyTests.cs`、`HostToolBridgePathTests.cs`**
- 位置：`desktop/Coax.Desktop/Services/HostToolBridge.cs:1065`（`Resolve(path) => WritePipeline.ResolveAbsolute(path, _cwd)`）；`server/ChatACP.WorkerServer.Core/Workers/WritePipeline.cs:181-187`（根路径直接 `GetFullPath` 放行，相对路径 `Combine(cwd, path)`）；调用点 `HostToolBridge.cs:378`（`list_dir`）、`:396`（`create_directory`）、`:695`（`artifacts`）、`:777`（`run_terminal` cwd）。
- 机制：写路径另有 `AssertWorkerWriteInWorkspace` 门禁；宿主桥**没有读文件工具**（`HostToolBridge.cs:26-28` 的文件类工具为 `list_dir` / `create_directory` / `file_search` / `grep_search` / `get_errors` / `file_open` / `file_diff` / `file_open_changed`），「读」实际指列目录 / 检索 / `artifacts`；列目录 / 检索 / 建目录 / `artifacts` / `run_terminal` cwd / `terminal_create` cwd 只走 `ResolveAbsolute`，无工作区根校验，也不解析 junction / 符号链接。`file_open` / `file_diff` / `file_open_changed` 把路径交给窗口侧（`FileOpenTarget` / `FileDiffTarget`），窗口侧解析需一并核对。
- 影响：持有宿主桥 token 的 agent 可枚举、读取工作区外任意目录、创建工作区外目录、把 `run_terminal` 的 cwd 指向任意路径，与已有写入隔离口径不一致。
- 修复方向：新增 `ResolveInWorkspace(path)` 并在上述调用点复用；`artifacts` 等只读例外目录走白名单；解析后目标路径再做前缀校验，防止符号链接逃逸。
- 验证方式：单测覆盖绝对路径越界、`..\` 相对路径、junction 指向外部三类输入均拒绝；`create_directory` / `run_terminal` 越界返回错误；工作区内正常路径不受影响。
- 实施（B1-2，2026-12-18）：新增 `server/ChatACP.WorkerServer.Core/Workers/WorkspacePolicy.cs`（`TryResolveInWorkspace(root, path, allowAbsolute, requireExists, out full, out error)` 及 `rejectParentSegments` 重载；`GetFullPath` + 词法包含判断 + 逐段解析 junction / 符号链接后再判真实路径包含，任一步失败 fail-closed）；`HostToolBridge.Resolve` 改走该策略（失败抛 `AcpException` 错误码 `PATH_OUTSIDE_WORKSPACE`），覆盖 `list_dir` / `create_directory` / `file_search` / `grep_search` / `artifacts` / `run_terminal` cwd（`requireExists: true`），`file_open` / `file_diff` 在交窗口前先校验（`file_diff` 无路径时仍选首个变更），`goto`（`kind=file`）同样在交窗口前校验；`terminal_create` 的 cwd 继续由 `GrokTerminalBridge` / `GrokTerminalPolicy`（现委托 `WorkspacePolicy`）校验；`artifacts` 口径为只允许工作区内目录（默认 `<cwd>/artifacts`），不引入工作区外白名单；`SuperagentPaths`（`TryResolve` / `RealRoot` / `IsEntryInside`）与 `GrokTerminalPolicy.TryResolveCwd` 委托同一实现，`SuperagentPaths` 保留既有公开签名与拒绝文案，`GrokTerminalPolicy.TryResolveCwd` 在通用文案前加 `cwd ` 前缀保持 agent 侧兼容；`Walk` 与 `artifacts` 递归不跟随内嵌 junction / 符号链接（`ReparsePoint` 跳过 + 逐项 `WorkspacePolicy.IsEntryInside` 校验真实路径，复审 P1-3）；`Resolve` 对越界 / 不存在 / 无效 / 无法解析统一抛 `PATH_OUTSIDE_WORKSPACE`，具体原因在消息的 `path rejected: …` 后；`Walk` 的异常收口仍属 S-13 / B1-5。口径（B1-B 补记，2026-12-19）：检索与 `artifacts` 走同一 `Walk`，跳过全部 `ReparsePoint`（文件与目录）并逐项 `WorkspacePolicy.IsEntryInside` 校验，深度上限 12（`depth > 12`）；`worktree set` / `rm` 是启动器注册表操作（`set` 只校验 `Directory.Exists` 后 `WorkspaceLauncher.Remember`，`rm` 只 `WorkspaceLauncher.Forget`），不读写目标路径，后续工具调用仍按 `_cwd` 走 `Resolve`，因此不加路径策略（放宽项）；`GrokSessionOptions.TerminalEnvAllow` 当前只有测试入口（`GrokSessionSecurityTests.cs`），无生产设置面；`Walk` 惰性枚举异常已由 S-13 / B1-5 改为逐目录隔离 + 全局条目预算（200,000）并返回 `truncated`。证据：`desktop/Coax.Desktop.Tests/WorkspacePolicyTests.cs`（9 用例，含 junction 逃逸与 requireExists / allowAbsolute / rejectParentSegments 组合）、`HostToolBridgePathTests.cs`（9 用例：正常路径、列目录 / 检索越界、建目录不落盘、artifacts 边界、run_terminal cwd、file_open / file_diff、goto kind=file、根参数 junction 跨工具拒绝、内嵌 junction 不被 `file_search` / `grep_search` / `artifacts` 遍历）；`SuperagentPathsTests` 与 `GrokSessionSecurityTests` 原用例保持绿。

**S-06｜P1｜BrowserCdp 放宽 CDP Origin、profile 落在工作区、输出路径可越界、接收缓冲无上限｜状态：代码已证实；端口竞争（TOCTOU）需运行验证｜实施：已修复（B1-3，2026-12-19；B1-C 补默认截图路径 `note`，P2-11；端口 TOCTOU 仍待运行验证）｜证据：`B1bBrowserCdpTests.cs`、`B1bMcpSessionTests.cs`**
- 位置：`desktop/Coax.Desktop/Services/BrowserCdp.cs:581-591`（`ResolveOutPath`：缺省落 profile 下 `shots`，显式路径经 `WorkspacePolicy.TryResolveInWorkspace`）、`:475-499`（`ReceiveLoopAsync`：逐块 `CanAppendFrame` 判断，超限清空并 `ws.Abort()`）、`:54-56` / `:83` / `:179-192`（`ProfileDir` / `ResolveProfileDir` / `BuildLaunchArguments` / `FreePort` 后启动，`BuildLaunchArguments` 已无 `--remote-allow-origins=*`）、`:601-622`（`DrainAsync` 固定 4K 块排空，超 64K 仅记一次提示）、`:624-631`（`FreePort` 先探测后监听，TOCTOU 未消除）。
- 机制：`--remote-allow-origins=*` 关闭 Chrome/Edge 对 CDP WebSocket 的 Origin 校验；先探测端口再启动浏览器存在 TOCTOU；浏览器 profile 位于工作区内可被工作区工具读写；截图输出接受任意绝对路径；接收循环在超限前累积帧字节。
- 影响：本机任意网页或进程只要知道端口即可连接并驱动该 headless 浏览器；工作区可能意外提交浏览器 profile 与登录态；agent 可通过截图路径覆盖任意文件；异常页面可使桌面进程单帧分配无界内存。
- 修复方向：移除 `--remote-allow-origins=*` 或固定允许来源；改用 `--remote-debugging-pipe` 或在启动后校验监听端口归属 PID 并重试；profile 迁到 `%LOCALAPPDATA%\Coax\...`；`ResolveOutPath` 对绝对路径同样执行工作区越界检查；接收循环累计字节超限立即中止并关闭连接，`DrainAsync` 限制最大读取量。
- 验证方式：单测 `ResolveOutPath` 绝对越界拒绝；启动浏览器后校验连接 Origin 行为（需运行验证）；构造超大 WebSocket 帧断言提前断开且无持续增长。
- 实施（B1-3，2026-12-19）：移除 `--remote-allow-origins=*`（`BuildLaunchArguments`）；profile 迁到 `%LOCALAPPDATA%/Coax/browser-profile/<工作区 SHA-256 前 16 位>`（`ResolveProfileDir` / `WorkspaceKey`，旧 profile 不搬运、登录态不复用）；`ResolveOutPath` 默认落 `<profile>/shots`，显式路径走 `WorkspacePolicy.TryResolveInWorkspace`（`allowAbsolute: true, requireExists: false`），失败抛 `AcpException(PATH_OUTSIDE_WORKSPACE)`，`ScreenshotAsync` 捕获回 `path-escape`；接收循环逐块判断 `CanAppendFrame(..., MaxFrameBytes = 64 MiB)`，超限清空缓冲并 `ws.Abort()`；`DrainAsync` 固定 4K 字符块排空，累计超过 64K 只记一次日志并继续排空；`McpRelay` 的 `Mcp-Session-Id` 改 `McpSessionRegistry` 随机 `coax-<32 hex>` + 30 分钟空闲 TTL，`/health` 与 `/`（以及 401 / 403）不带该 header，未知 / 过期 ID 平滑换发新 ID。前置检查（2026-12-19，静态核对 `D:\SDK\ChatACP_Git`）：ChatACP 侧 `src/acp-module/mcp/streamableHttp.ts:17` / `:49` 注明 `mcp-session-id` 只在 `initialize` 时签发、仅供诊断（`:292` / `:342` / `:386` 按请求读取与回传）；`docs/design/2026-09-14-wci-freshness-and-host-bridge-routing.md:43` / `:53` / `:512` / `:518` 实测真实 grok 客户端原样回传该 header，且其语义只标识「agent 连接」；`src/__tests__/mcpHttpEndpoint.test.ts:123` 断言签发值为 `[0-9a-f-]{16,}` 随机形态。未发现依赖旧 `coax-<parentPid>` 稳定值的客户端，因此无需旧值兼容窗口；实时客户端握手仍未运行。证据：`desktop/Coax.Desktop.Tests/B1bBrowserCdpTests.cs`、`B1bMcpSessionTests.cs`；端口 TOCTOU 与端口归属仍待运行验证。P2-11（B1-C，2026-12-19）：默认截图路径位于工作区外（`%LOCALAPPDATA%/Coax/browser-profile/<hash>/shots`），工作区路径工具拒绝该路径、`view_image` 可读；`ScreenshotAsync` 响应体仅在默认路径时附 `note`（`BrowserCdp.DefaultScreenshotNote` / `BuildScreenshotResult`），工具 `path` 描述同步说明；证据：`B1bBrowserCdpTests.cs` 的 `ScreenshotResult_DefaultPath_Carries_Note_And_ExplicitPath_DoesNot`。

**S-07｜P1｜本地通道 ACL / 鉴权不一致｜状态：代码已证实；时序攻击与同用户边界需运行验证｜实施：已修复（B1-1，2026-12-18）｜证据：`LocalEndpointPolicyTests.cs`、`SingleInstanceForwardTests.cs`**
- 位置：`McpBridge.cs:308-310`（`NamedPipeServerStream` 无 `CurrentUserOnly`）；`Coax.AcpHost/Program.cs:80-82`（同上）；`Coax.Acp/Host/AcpHostTransport.cs:119-120`（`--mcp-token` 走命令行）；`Coax.AcpHost/McpRelay.cs:184-191`（`Authorized`，`string.Equals(..., StringComparison.Ordinal)` 在 `:189`）、`:51-60`（`/health` 与 `/` 免鉴权）；`McpBridge.cs:334-337`（`cua.config` 在任何鉴权之前返回配置）；`HostToolBridge.cs:236-247`（`/health`、`/` 免鉴权返回 pid 与工具清单）；`Program.cs:468`（单实例管道无 `CurrentUserOnly`）；对照 `PtyHostServer.cs:63-65`（已使用 `CurrentUserOnly`）。
- 机制：本机其他同用户进程可连接缺少 ACL 限制的 MCP 管道、AcpHost 管道与单实例管道；AcpHost 子进程命令行可被进程枚举读取 token；中继 token 比较非常量时间；`cua.config` 绕过鉴权；`/health` 暴露端点与工具清单。
- 影响：扩大本地攻击面；同用户恶意进程可获取 token、读取 CUA 配置或直接向 AcpHost 管道发送命令。
- 修复方向：所有命名管道使用 `CurrentUserOnly`（或显式仅当前用户 DACL）；token 改由环境变量 / 受保护通道下发；`McpRelay.Authorized` 复用 `TokenGuard.Matches`；`cua.config` 纳入鉴权；`/health` 只返回存活状态；回环 HTTP 增加 `Host` / `Origin` 校验。
- 验证方式：尝试从同用户其他进程连接管道断言被拒绝；`/health` 响应字段断言最小集；单测覆盖 `Authorized` 对错误 token / 缺头的拒绝；启动参数检查不含 token。
- 实施（B1-1 / B1-A，2026-12-18）：新增 `server/ChatACP.WorkerServer.Core/Local/LocalEndpointPolicy.cs`（`Matches` 双侧 SHA-256 + `FixedTimeEquals`；`CurrentUserPipe` / `CreateUserPipe`；`HostAllowed` / `OriginAllowed` / `HeadersAllowed`；`HealthPayload` 仅 `{"ok":true}`）；`TokenGuard.Matches` 委托 `LocalEndpointPolicy.Matches`；`McpBridge.PipeLoopAsync`、`Coax.AcpHost/Program.cs:AcceptLoopAsync`、桌面 `Program.cs:StartPipeServer` 统一改用 `CreateUserPipe`（`PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly`）；`AcpHostTransport.StartMcpRelay` 改经 `BuildMcpRelayStartInfo` 以环境变量 `COAX_MCP_TOKEN` 下发 token（`--mcp-token` 只保留为 AcpHost 手工兼容解析）；`McpRelay.Authorized` 改用 `LocalEndpointPolicy.Matches`，`/health` 与 `/` 只回 `{"ok":true}`（不加鉴权——外部契约 `D:\SDK\ChatACP_Git\acp-extensions\extensions\dsh\sidecar\host-bridge.mjs:235-266` 的 `probeWindow` 带 Bearer 探 `GET /health` 并要求 200 + JSON `ok:true`，`host-bridge-server.test.mjs:526-531` 证明 401 会被判为不可达）；`McpRelay.HandleAsync` 与 `HostToolBridge.HandleAsync` 入口先校验 `Host` / `Origin`（仅 `127.0.0.1:<port>` / `localhost:<port>`，`Origin` 缺失放行），失败回 403，`HostToolBridge` 的 `/health` 与 `/` 同步最小化为 `{"ok":true}`（去掉 `pid` / `tools`）；`cua.config` 帧携带主 token，桌面 `McpBridge.BuildCuaConfigReply` 常量时间校验，失败回 `ok:false / error:"unauthorized"`，AcpHost 侧沿 `McpRelay` → `CuaSession.HandleMessageAsync` → `FetchConfigAsync` 透传；`Mcp-Session-Id` 随机化 + TTL 归 B1-3（需同时兼容既有客户端与宿主重启，本轮不改 header 语义）。残留：清单文件 ACL 收紧需 `FileSystemAclExtensions`，NativeAOT 裁剪影响未验证，未纳入本轮；同用户其他账号连接拒绝依赖 `PipeOptions.CurrentUserOnly`（由常量 / 工厂与当前用户回环单测验证，未在多账号环境实测）。证据：`LocalEndpointPolicyTests.cs`（`Matches_*`、`HostAllowed_*`、`OriginAllowed_*`、`HeadersAllowed_*`、`HealthPayload_Is_Minimal_Ok_True`、`CurrentUserPipe_Flags_CurrentUserOnly_And_RoundTrips`、`CuaConfig_Requires_Matching_Token`、`AcpHostStartInfo_Carries_Token_In_Environment_Only`）；`probe.ps1 shot ui-surface` 23/23、`automation-super` 7/7、`superagent` 20/20、`filetree` 12/12 全绿。

**S-08｜P1｜含 token 的清单 / 配置文件写入无原子且无权限收紧｜状态：代码已证实｜实施：已修复（B1-1，2026-12-18；原子写；ACL 收紧列为残留）｜证据：`LocalEndpointPolicyTests.cs`**
- 位置：`HostToolBridge.cs:1111-1130`（`WriteConfig` 普通 `File.WriteAllText` 写 `~/.chatacp/host-bridge.json` 或 `host-bridge.coax.json`，含 `token` / `url` / `pid`）；`McpBridge.cs:168-186`（`WriteManifest` 普通 `File.WriteAllText` 写 `~/.chatacp/mcp.coax.json`，含 `token` / `pipe` / `endpoints`；另含 `listenerPid` / `listening`，`:173-186`）。
- 机制：非临时文件 + 重命名的写法在并发写入或崩溃时可留下半截 JSON；文件继承 `~/.chatacp` 目录默认 ACL，没有额外限制。
- 影响：本机其他用户（若目录 ACL 收放不当）或并发写入者可读到 token；半截清单导致发现失败。
- 修复方向：走统一 `AtomicFile`（含 fsync）写；沿用 `SharedConfig.Home` 现有权限或显式收紧当前用户可读；清单版本号与失效清理保持一致。
- 验证方式：并发写清单压力下 JSON 始终完整；检查文件 ACL 仅当前用户与 SYSTEM / Administrators；进程崩溃后清单可由下次启动重建。
- 实施（B1-1 / B1-A，2026-12-18）：`McpBridge.WriteManifest` 与 `HostToolBridge.WriteConfig` 均改为经 `AtomicFile.WriteAllText`（临时文件 + `Flush(true)` + 有界换名重试，见 `Services/AtomicFile.cs`），字段集合保持不变（`McpBridge.BuildManifestPayload` 仍含 `version` / `url` / `token` / `pid` / `listenerPid` / `listening` / `pipe` / `endpoints` / `updatedAt`，`HostToolBridge.BuildConfigPayload` 仍含 `version` / `url` / `token` / `pid` / `updatedAt`，`CoaxCli.Health()` 读取契约不变）。ACL 收紧需 `FileSystemAclExtensions`，本轮未验证 NativeAOT 裁剪影响，列为残留（清单仍继承 `~/.chatacp` 目录 ACL）。证据：`desktop/Coax.Desktop.Tests/LocalEndpointPolicyTests.cs`（`McpManifest_AtomicWrite_Keeps_Json_Intact_And_FieldSet_Unchanged` 并发读写持续解析 JSON、`HostBridgeManifest_AtomicWrite_Keeps_Contract_Fields` 校验字段与无残留临时文件）。

**S-09｜P1｜TODO 自动驾驶提示词引导 agent 读取 host-bridge token｜状态：代码已证实｜实施：已修复（B1-3，2026-12-19）｜证据：`TodoAutopilotTests.cs`、`B1bHostBridgeLimitsTests.cs`**
- 位置：`desktop/Coax.Desktop/Services/Todo/TodoAutopilot.cs:1116-1234`（`BuildPrompt`）：通道选择在 `:1120-1134`（首选 MCP `chatacp-todo`，无凭据时只写 MCP 并提示无法完成则 `todo_block`）、流水线规则 2 在 `:1177-1183`、续跑 / 驳回 / 兜底提示在 `:1208`、`:1221-1222`、`:1229-1232`（只写 `{completionHint}`，不再引用 host-bridge 清单）。
- 机制：把宿主工具桥的通用凭据暴露给每一轮 TODO 回合，绕开 ACP 会话自身的工具审批面，直接把 `todo_complete` / `todo_block` / `todo_note` 及桥的其他能力交给模型回合。
- 影响：提示注入或异常输出可利用该 token 调用宿主桥其他工具（需运行验证当前桥暴露的工具集合）；凭据以明文存在于工作区可读文件。
- 修复方向：改用已有 ACP 工具通道上报 todo 状态，或由宿主提供短时、单用途（仅 todo 三方法）凭证且不落盘为通用 token；提示词移除读取 token 文件指令。
- 验证方式：端到端 mock 回合确认 todo 上报成功且不再读取 token 文件；构造被注入的提示词尝试越权调用断言被拒。
- 实施（B1-3，2026-12-19）：`BuildPrompt` 全部四个分支删除读 `~/.chatacp/host-bridge*.json` 与「HTTP 通道见首回合说明」表述，统一为首选 MCP 工具（`todo_complete` / `todo_block` / `todo_note`）并在工具不可用时提示 `todo_block`；保留宿主受控 HTTP 回退时提示从会话环境变量 `$env:COAX_TODO_BRIDGE_URL` / `$env:COAX_TODO_BRIDGE_TOKEN` 取值（不落盘、不进提示词）；`HostToolBridge` 新增进程内 `TodoToken`（32 字节随机 hex），`Authorized` 区分通用 token 与 TODO 专用 token，专用 token 调用 `TodoTools` 之外工具回 403 `forbidden`；`ITodoAutopilotHost.BridgeCredential()`（默认实现返回 null）由 `TodoWorkspaceHost` 从工作区宿主桥取值，`OwnerCreateTodoSessionAsync` 经 `SessionController.CreateAsync(extraEnv)` 注入 `COAX_TODO_BRIDGE_URL` / `COAX_TODO_BRIDGE_TOKEN` 到 TODO 会话环境；`GrokLaunchProfile.WithExtraEnv` 合并额外环境变量（不覆盖已有键）。证据：`TodoAutopilotTests.cs`（首回合 / 续跑 / 驳回 / 兜底提示不含 `host-bridge` 与取 token 指令；有凭据时提示专用通道、无凭据时只写 MCP；环境变量注入与 `WithExtraEnv` 合并不覆盖）、`B1bHostBridgeLimitsTests.cs`（TODO 专用 token 仅放行三个 todo 工具、通用 token 可调 `list_dir`）。

**S-10｜P1｜旧终端路径 OSC 52 无限制写入系统剪贴板，OSC 8 链接表无上限｜状态：代码已证实；仅 `COAX_TERMINAL_LEGACY=1` 路径，默认控件路径需运行验证｜实施：已修复（B1-3，2026-12-19；B1-C 订正 XTerm `MaxClipboardBytes` 口径并补阳性对照，2026-12-19；默认控件真实宿主剪贴板行为待运行验证）｜证据：`B1bTerminalOscTests.cs`**
- 位置：`desktop/Coax.Desktop/Services/VtTerminal.cs:1262-1292`（`HandleHyperlink` / `HandleClipboard`：经 `TerminalOscPolicy` 过滤后入表 / 触发 `ClipboardWrite`）、`:190-191`（`_links` / `_linkIds`）、`:580-582`（`Reset()` 清空两表并保留 `_links[0] = ""`）；`ViewModels/TerminalViewModel.cs:527-532`（`ClipboardWrite` 二次校验后异步写剪贴板，异常记日志）、`:390-391`（`COAX_TERMINAL_LEGACY != "1"` 时走控件渲染）；`Views/TerminalPanel.axaml.cs:258-260`（XTerm `TerminalOptions`：`ClipboardReadEnabled = false`、`ClipboardWriteEnabled = TerminalOscPolicy.ClipboardWriteEnabled`、`MaxClipboardBytes`）、`:668-680`（`OpenLink`）。
- 机制：终端内任意进程输出 `ESC ] 52 ; c ; <base64> BEL` 即可改写系统剪贴板，无来源判断、无长度上限；每个新 URI 永久驻留两张表。
- 影响：用户从终端复制后粘贴到 shell 可能执行攻击者写入的命令；长生命周期终端中 OSC 8 输出使链接表持续增长。
- 修复方向：OSC 52 默认禁用或需确认并限制载荷（如不超过 100 KB）；`Reset()` 清空 `_links` / `_linkIds`，设置容量与 URI 长度上限；在默认控件路径核实第三方控件的 OSC 52 策略（需运行验证）。
- 验证方式：单测写入超大 OSC 52 断言被丢弃 / 拒绝；`Reset` 后链接表为空；运行默认控件路径输出 OSC 52 验证剪贴板不被静默改写。
- 实施（B1-3，2026-12-19）：新增 `Services/TerminalOscPolicy.cs`（`ClipboardWriteEnabled => false` 固定关闭常量、`MaxClipboardWriteBytes = 100 * 1024`、`MaxLinkUriLength = 2048`、`MaxLinks = 512`、http/https 白名单、工作区内文件引用解析）；`VtScreen.HandleClipboard` 经 `TryDecodeClipboardWrite`（关闭 / 非法选择子 / 超长 / 畸形 base64 / 读请求一律丢弃），`HandleHyperlink` 非法 scheme / 超长 / 超容量不入表，`Reset` 清空 `_links` / `_linkIds`；`TerminalViewModel.ClipboardWrite` 二次校验并捕获剪贴板异常记日志；`TerminalPanel.ApplySettings` 为 XTerm `TerminalOptions` 设置 `ClipboardReadEnabled = false`、`ClipboardWriteEnabled = TerminalOscPolicy.ClipboardWriteEnabled`、`MaxClipboardBytes = MaxClipboardWriteBytes`；`OpenLink`（`TerminalPanel` / `LegacyTerminalPanel`）只放行 http/https 与工作区内 `path[:line]`，OSC 8 仅 http/https，其余忽略并 `Log`。证据：`B1bTerminalOscTests.cs`（策略拒绝、VtScreen OSC 52 / OSC 8、链接表容量与 `Reset`、无头 XTerm 不触发 `ClipboardWriteRequested`、文件引用越界与 junction）；默认控件真实宿主剪贴板行为仍待运行验证。B1-C（2026-12-19）：`ClipboardWriteEnabled` 实为固定关闭常量（`TerminalOscPolicy.cs:14` `=> false`），待后续显式策略（P2-7 只改文档）；反编译核对 XTerm.NET 3.0.3 `InputHandler.cs` 的 ServeOsc52 分支只检查 `ClipboardWriteEnabled`、不检查 `MaxClipboardBytes`（仅 kitty 剪贴板路径检查），报告中 P2-8「超限丢弃」预期不成立，生产侧由宿主 `TerminalViewModel` 二次校验 `TerminalOscPolicy.MaxClipboardWriteBytes` 兜底；`B1bTerminalOscTests.cs` 增加阳性对照 `XTerm_Terminal_Raises_ClipboardWrite_When_Enabled`，并将超限用例改为 `XTerm_Osc52_Raises_Regardless_Of_MaxClipboardBytes_So_HostPolicy_Gates` 记录该事实。

**S-11｜P2｜VPN 内核下载允许任意 http(s) URL 并直接执行｜状态：代码已证实｜实施：已修复（B1-5，2026-12-19；B1-C 补面板配置入口与可操作错误，P2-9，2026-12-19）｜证据：`B1bVpnServiceTests.cs`**
- 位置：`desktop/Coax.Desktop/Services/VpnService.cs:452-525`（`DownloadCoreFileAsync`：策略校验 → 流式下载 + SHA-256 → 大小 / 哈希校验 → 落盘）、`:574-591`（`BuildStartInfo` 以 `ArgumentList` 传参）；配置键 `vpn.coreAllowedHosts` / `vpn.coreSha256`（`:188-215`）；URL 来自面板自由输入（`VpnPanelViewModel.cs:112` `_coreUrl`、`:174` 调用 `DownloadCoreAsync`）；`agents.json` 的 `vpn` 段原有 `enabled` / `subscriptionUrl` / `mixedPort` / `externalController` / `mode` / `autoStart` / `refreshIntervalHours`，B1-5 新增 `coreAllowedHosts` / `coreSha256`；仓库内只有 mihomo，无 v2rayN / sing-box 代码或配置路径。
- 机制：无主机白名单、无 SHA-256 校验、无 Authenticode / PE 校验，HTTP 明文亦可；路径含引号时破坏参数结构。
- 影响：误填或被篡改的配置可导致下载并执行任意可执行文件；局域网中间人可替换 HTTP 下载内容。
- 修复方向：限制 HTTPS 与允许主机集合，或内置预期哈希校验；启动前校验 PE / 签名；改用 `ArgumentList` 传参。
- 验证方式：单测非白名单主机与哈希不匹配被拒；配置含引号路径时参数完整。
- 实施（B1-5，2026-12-19）：`DownloadCoreFileAsync` 只接受 `https`，主机必须在 `vpn.coreAllowedHosts`（数组或逗号 / 分号 / 空格分隔，精确主机名大小写不敏感匹配，空清单 fail-closed），且 `vpn.coreSha256` 必须为 64 位十六进制并随下载流式哈希比对；错误码 `core-url-invalid` / `core-host-not-allowed` / `core-hash-missing` / `core-download-invalid` / `core-hash-mismatch` / `core-download-failed`，失败清理临时文件；`BuildStartInfo` 改 `ArgumentList.Add` 传 `-d` / `-f`，含空格与引号路径保持完整；`DownloadStreamForTest` 为单测钩子。Authenticode / PE 签名校验未实施，交由白名单 + 必填 SHA-256 覆盖。证据：`B1bVpnServiceTests.cs`（https / 主机白名单 / 缺失与格式错误哈希 / 哈希不匹配 / 过小文件 / 成功落盘 / 参数含引号与空格）。P2-9（B1-C，2026-12-19）：缺省配置下内核下载必然被拒（fail-closed）；`VpnPanel` 补 `coreAllowedHosts`（逗号 / 分号 / 空格分隔）与 `coreSha256` 输入及「保存核心策略」按钮（`SaveCorePolicy` 经 `SharedConfig.Agents` 的 `Set` + `Save()` 写回，失败显示 `cfg.SaveFailureText`），`CoreUrl` placeholder 提示主机须在 `vpn.coreAllowedHosts` 内且需配置 `vpn.coreSha256`；`ErrorText` 经 `DescribeError` 把 `core-url-invalid` / `core-host-not-allowed` / `core-hash-missing` / `core-download-invalid` / `core-hash-mismatch` / `core-download-failed` 映射为可操作文案（不再只在日志）；证据：`B1bVpnServiceTests.cs` 新增 `Panel_SaveCorePolicy_Writes_Whitelist_And_Sha_To_AgentsJson`、`Panel_SaveCorePolicy_Failure_Shows_SaveFailureText`、`Panel_ErrorText_Maps_Core_Errors_To_Actionable_Text`。

**S-12｜P2｜FeishuCard 在 Windows 经 `cmd.exe` 拼接参数｜状态：代码已证实｜实施：已修复（B1-5，2026-12-19；B1-C 补 shim 正则超时，P2-10，2026-12-19）｜证据：`B1bFeishuCardTests.cs`**
- 位置：`desktop/Coax.Desktop/Services/FeishuCard.cs:463-479`（`BuildLarkStartInfo` 直接以 `FileName = lark-cli.exe` 或解析 `.cmd` / `.bat` shim 后的 node 入口 + `ArgumentList` 启动）、`:522-559`（`TryResolveShimEntry` 从 npm shim 读取 `node_modules` 下 `.js/.mjs/.cjs` 入口）。
- 机制：`line` 含配置中的 `ChatId` 与临时文件路径；`& | < > ^` 与引号可能突破引号边界；路径末尾反斜杠加引号改变实际参数。
- 影响：配置被篡改或路径异常时可造成命令注入或发送失败。
- 修复方向：Windows 分支直接以 `FileName = "lark-cli"` + `ArgumentList` 启动，完全绕开 `cmd.exe`。本机 `lark-cli` 是 npm shim 三件（`lark-cli` / `lark-cli.cmd` / `lark-cli.ps1`，位于 `%APPDATA%\npm`），`.cmd` 无法脱离 `cmd.exe` 执行；绕开 cmd 的前提是解析到真实入口（`node <pkg>\bin\*.js` 或 `lark-cli.exe`）。
- 验证方式：单测 `ChatId` 含 `&`、`"`、空格时参数原样传给 `lark-cli`；不再产生 `cmd.exe` 进程（mock 断言）。
- 实施（B1-5，2026-12-19）：移除 `COMSPEC` / `cmd.exe` 路径，PATH 上的 `lark-cli.exe` 直接执行；npm 的 `.cmd` / `.bat` shim 解析其引用的 `node_modules\...\*.js / .mjs / .cjs` 入口后以 `node` + `ArgumentList` 执行（解析失败抛 `InvalidOperationException`）；`RunnerForTest` 为单测钩子。证据：`B1bFeishuCardTests.cs`（exe 直连、shim 解析、`ChatId` 含 `&` / `"` / 空格时参数原样、`FileName` 不为 `cmd.exe`、PATH 缺失报错）。P2-10（B1-C，2026-12-19）：`TryResolveShimEntry` 的 `Regex.Matches` 加 `ShimRegexTimeout`（默认 2 s，`FeishuCard.ShimRegexTimeout`），`RegexMatchTimeoutException` 按 shim 解析失败返回 null（上层按「坏 shim 明确报错」抛 `InvalidOperationException`）；证据：`B1bFeishuCardTests.cs` 新增 `Pathological_Shim_Times_Out_And_Reports_Explicit_Error`。

**S-13｜P2｜本地桥请求体、正则、目录枚举无上限；中继同样无 body 上限｜状态：代码已证实｜实施：已修复（B1-5，2026-12-19；B1-C 残留 P2-1…P2-6 收口，2026-12-19；复审整改 b1c-fix-2 修正 Content-Length 字节预检与转发帧转义，2026-12-19）｜证据：`B1bHostBridgeLimitsTests.cs`、`B1bMcpSessionTests.cs`、`B1cMcpRelayTests.cs`**
- 位置（B1-C 后行号）：`HostToolBridge.cs:278-288`（`Content-Length` 字节预检用 `LocalEndpointPolicy.DefaultMaxBodyBytes`，超限 413 `payload-too-large`）、`:351-357`（`ReadBodyAsync` 委托 `LocalEndpointPolicy.ReadBoundedTextAsync`，1 MiB 字符上限）、`:492-493` / `:497-498`（grep 正则构造）、`:1196-1197`（`RegexMatchTimeout = 2 s`）、`:519-522`（grep 超时 catch，B1-C 改为抛 `AcpException TIMEOUT`）、`:1290-1299`（glob 正则 + 超时 catch，B1-C 改为抛 `AcpException TIMEOUT`）、`:505-506`（读取失败跳过该文件）、`:762-816`（`artifacts` `PriorityQueue` 增量 Top-K）、`:1246-1312`（`Walk` 逐目录隔离枚举期异常 + `WalkMaxEntries = 200_000`，B1-C 对深度 > 12 置 `truncatedReason = "depth"`、枚举构造 / 推进异常计 `enumErrors` 并置 `truncatedReason = "enum"`）、`:1222-1228`（三处消费点统一经 `AddTruncation` 输出 `truncated` / `truncatedReason` / `enumErrors`）；`LocalEndpointPolicy.cs:66-88`（`DefaultMaxBodyBytes = DefaultMaxBodyChars = 1 MiB`，`MaxMcpBodyChars = 32 * 1024`，`MaxMcpBodyBytes = MaxMcpBodyChars * 3`）；`Coax.AcpHost/McpRelay.cs:25-28`（转发帧 `UnsafeRelaxedJsonEscaping` 避免非 ASCII 放大）、`:84-121`（B1-C：DELETE / 405 路由；Content-Length 按 `MaxMcpBodyBytes` 字节预检，有界读取按 `MaxMcpBodyChars` 字符裁决，超限 413）、`:213-229`（管道无应答回 JSON-RPC 错误帧，不再空体 503）；`McpBridge.cs:333-363`（B1-C：管道首行超限回错误帧后断开）。
- 机制：无 body 上限；用户 / agent 正则可灾难性回溯；`artifacts` 先物化全部文件再排序；单条坏路径（`IOException` / `PathTooLongException`）会打断整次遍历；`Content-Length` 是字节而 `ReadBoundedTextAsync` 按 UTF-8 解码后的字符计数（共用 1 MiB 数值，非 ASCII 文本下字符上限先触发）；MCP 路径为 HTTP 32 KiB 字符上限（Content-Length 字节预检取 `MaxMcpBodyChars * 3`，UTF-8 每个 UTF-16 字符至多 3 字节）+ 桌面管道 64 KiB 字符单行帧上限，转发请求以非转义 Unicode JSON 序列化，非 ASCII 不放大；正文内引号 / 反斜杠仍会翻倍，极端超帧由桌面回错误帧（中继 413）。
- 影响：单次异常调用即可占满 CPU（正则）或内存（大 body / 全量枚举），导致桌面端无响应。
- 修复方向：请求体上限（如 1 MB）超限返回 413；正则加超时（1–2 秒）并捕获 `RegexMatchTimeoutException`；`artifacts` 有界扫描或增量 Top-K；`Walk` 对每个目录捕获 `IOException` 继续。
- 验证方式：单测超大 body 返回 413；`a*a*a*...b` 模式在超时阈值内返回错误；深层目录含不可读项时仍完成枚举。
- 实施（B1-5，2026-12-19）：`LocalEndpointPolicy` 新增 `DefaultMaxBodyChars = 1024 * 1024` 与 `ReadBoundedTextAsync(Stream, maxChars, ct)`；`HostToolBridge` 与 `McpRelay` 超限回 413 `{"error":"payload-too-large"}`（中继 413 携带 `Mcp-Session-Id`）；grep / glob 编译正则统一 `RegexMatchTimeout = 2 s` 并捕获 `RegexMatchTimeoutException` 返回错误；`artifacts` 改有界 Top-K；`Walk` / `SafeEnumerate` 对枚举构造与推进异常逐目录容错并以 `WalkMaxEntries`（测试钩子 `WalkMaxEntriesForTest`）截断、结果带 `truncated: true`；`McpBridge` 管道首行改 `Program.ReadBoundedLine`（超限断连）。证据：`B1bHostBridgeLimitsTests.cs`（超限 body 413 与恰好上限通过、TODO 专用凭据仅允许三个 todo 工具、artifacts Top-K 顺序、条目预算截断与 `truncated`、grep / glob 病态正则超时、`McpBridge` 超长帧断连）、`B1bMcpSessionTests.cs`（会话 ID 随机 / TTL / 过期换发 / 显式移除、`ReadBoundedTextAsync` 精确上限与分块计数）。残留 P2 收口（B1-C，2026-12-19）：P2-1 新增 `LocalEndpointPolicy.MaxMcpBodyChars = 32 * 1024`，`McpRelay` 与 `McpBridge` 超限回错误帧（中继 413 / 桌面侧原始 JSON 错误帧 `status=413` 后断开），中继对管道无应答回 JSON-RPC `-32603` 错误帧（不再空体 503）；P2-2 `WalkState` 增 `TruncatedReason` / `EnumErrors`，深度 > 12 记 `depth`，枚举异常计数并标 `truncated`，消费点输出 `truncated` / `truncatedReason` / `enumErrors`（测试钩子 `ForceEnumErrorForTest`）；P2-3 grep / glob 超时改抛 `AcpException(..., "TIMEOUT")`，不再静默跳过；P2-4 行号与常量行按源码订正；P2-5 `DefaultMaxBodyBytes` / `DefaultMaxBodyChars` 同值并注明字节预检与字符计数口径；P2-6 `McpRelay.HandleAsync` 在鉴权后处理 `DELETE`（`Sessions.Remove`，200 `{"ok":true}`，不下发新 `Mcp-Session-Id`）与 `GET` / 未知方法（405 + `Allow: POST, DELETE`），`TouchOrIssue` 移到方法判断之后。证据：`desktop/Coax.Desktop.Tests/B1cMcpRelayTests.cs`（`Post_Issues_Session_And_Delete_Removes_It_Without_New_Id`、`Delete_Without_Session_Header_Returns_Ok`、`Get_And_Unknown_Methods_Return_405_With_Allow`、`Post_Over_Mcp_Body_Limit_Returns_413`、`Pipe_Without_Reply_Returns_503_JsonRpc_Error_Frame`）、`B1bHostBridgeLimitsTests.cs` 新增（`GrepSearch_Catastrophic_Regex_Times_Out_With_Timeout_Error`、`GlobMatch_Pathological_Pattern_Times_Out_With_Timeout_Error`、`McpBridge_Pipe_Overlong_Line_Returns_Error_Frame_And_Disconnects`、`Walk_Depth_Limit_Is_Reported_By_Search_And_Artifacts`、`Walk_Enumeration_Errors_Set_Truncated_And_EnumErrors`）。复审整改（b1c-fix-2，2026-12-19）：P1-2 `McpRelay` 的 Content-Length 预检改用 `LocalEndpointPolicy.MaxMcpBodyBytes = MaxMcpBodyChars * 3`（UTF-8 每个 UTF-16 字符最多 3 字节，修掉中文请求体约 10.9k 字符被提前 413），转发帧改 `UnsafeRelaxedJsonEscaping` 避免非 ASCII 被转成 `\uXXXX` 放大 6 倍；证据：`B1cMcpRelayTests.cs` 新增 `Post_Over_Mcp_Byte_Precheck_Limit_Returns_413`、`Post_NonAscii_Body_Under_Char_Limit_Passes_Byte_Precheck_And_Pipe_Frame_Limit`。

**S-14｜P2｜终端信任判定按空白拆参数，可被含空格路径与符号链接绕过｜状态：代码已证实；构造场景已由单测覆盖（B1-5，2026-12-19）｜实施：已修复（B1-5，2026-12-19）｜证据：`B1bTerminalTrustGateTests.cs`**
- 位置：`desktop/Coax.Desktop/Services/TerminalTrustGate.cs:25-43`（`Apply`：根解析失败 fail-closed）、`:46-74`（`IsWorkspaceSourced`：参数经 `ParseCommandLineArgs` 拆分、`env` 值整体作候选）、`:80-108`（`Inside`：词法前缀 + `WorkspacePolicy.TryResolveInWorkspace` 逐段链接校验）、`:119-183`（`ParseCommandLineArgs` 按 CreateProcessW 规则拆分）。
- 机制：参数拆分不识别引号与转义；某个拆分出的片段可能被 `Path.Combine(root, text)` 后在文本前缀层面落入根内；junction / 符号链接在文本前缀判定下通过。
- 影响：信任门禁可能把实际在工作区外运行的 profile 判为可信。
- 修复方向：按 `CreateProcessW` 的命令行规则解析参数并逐个判断；候选路径解析 junction / 符号链接最终目标后再比较；相对路径先 `GetFullPath`。
- 验证方式：单测引号含空格路径、`D:\Other Place\sub`、工作区内指向外部的 junction 均判定为不可信。
- 实施（B1-5，2026-12-19）：`Apply` / `IsWorkspaceSourced` 对不可解析或不存在的工作区根按不可信处理（fail-closed）；参数改用 `CommandLineToArgvW` 规则解析（配对引号、反斜杠转义、空白分隔）；`Inside` 先做 `GetFullPath` 词法前缀判断，未命中时再经 `WorkspacePolicy.TryResolveInWorkspace` 逐段解析 junction / 符号链接真实路径，任何解析失败按工作区内来源处理；`env` 值整体作为候选路径。证据：`B1bTerminalTrustGateTests.cs`（命令行解析、引号含空格路径、外部路径放行、`env` 整体值、根 / 候选不可解析 fail-closed、指向工作区外的 junction、未信任工作区下外部 profile 保留）。

**S-15｜P2｜单实例管道 `ReadLine` 无长度上限；`Deliver` 在后台线程直接触发 `Forwarded`｜状态：代码已证实｜实施：已修复（B1-1，2026-12-18）｜证据：`SingleInstanceForwardTests.cs`**
- 位置：`desktop/Coax.Desktop/Program.cs:437-445`（`Deliver` 直接调用 `handler(request)`）、`:467-472`（`using reader = new StreamReader(server); var line = reader.ReadLine();`）。订阅方事实：`MainWindow.axaml.cs:379` 订阅 `Program.Forwarded`；`MainWindow.FlyoutLayout.cs:481` 原已自定义 `Dispatcher.UIThread.Post`；`MainWindow.Lifecycle.cs:150` 退订；`:533` 在窗口 Hook 时取走窗口创建前的挂起请求。
- 机制：单实例管道读到换行前无字节上限；转发事件在管道读线程触发，订阅方（窗口）若需要 UI 线程则只能自行切换，存在跨线程状态竞争窗口。
- 影响：本机进程向管道写入超长无换行数据可造成内存增长；订阅方竞态取决于实现。
- 修复方向：限制单行最大字节并在超限时断开；`Deliver` 统一投递到 UI 调度器或明确约定线程。
- 验证方式：写入超长无换行数据断言连接被关闭且内存不增长；转发后检查事件触发线程。
- 实施（B1-1 / B1-A，2026-12-18）：`Program.cs` 新增 `ReadBoundedLine`（上限 `MaxForwardLineChars = 64 * 1024` 字符，按块读并累计，超限置 `exceeded` 返回 null；`StartPipeServer` 遇到超限即 `continue`，离开 `using var server` 作用域断开连接，不保留超长缓冲）；管道同时改用 `LocalEndpointPolicy.CreateUserPipe`（`CurrentUserOnly`）。`Deliver` 在无订阅者时不触碰 `Avalonia.Threading.Dispatcher.UIThread`，直接 `lock (ForwardGate)` 写入 `_pendingForward` 返回（避免平台初始化前在管道线程创建并注册 UI 调度器），由 `MainWindow.Lifecycle.cs:533` 的 `TakePendingForward` 在 Hook 时取走；窗口订阅后经 `PostToUi`（默认 `Dispatcher.UIThread.Post`，测试可替换）在 UI 线程触发 `Forwarded`，调度器异常时回退挂起（复审 P1-1）；`MainWindow.FlyoutLayout.cs` 的 `OnForwarded` 去掉内层 `Dispatcher.UIThread.Post`，避免双重投递（调用方仅 `Deliver` 与 Hook，均在 UI 线程）。证据：`SingleInstanceForwardTests.cs`（`ReadBoundedLine_Reads_Normal_Line_And_Trims_CrLf`、`ReadBoundedLine_Returns_Null_When_Overlong_Without_Newline`、`ReadBoundedLine_Accepts_Exactly_Max_Chars`、`Overlong_Forward_Line_Is_Rejected_And_Connection_Disposed`、`Deliver_Posts_To_Ui_Thread_Before_Invoking_Forwarded`、`Deliver_Without_Subscriber_Stores_Pending_For_Hook_Without_Posting`、`Deliver_Without_Subscriber_Uses_Default_PostToUi_Without_Touching_Dispatcher`、`Deliver_Falls_Back_To_Pending_When_PostToUi_Throws`）。

**S-16｜P2｜`TodoAutopilot` 租约提前释放与每拍高频 IO｜状态：代码已证实**
- 位置：`TodoAutopilot.cs:173-188`（`_loop` 仅在 `Start` 创建，退出后不重置；`DisposeAsync` 最多等 `Task.Delay(1_500)` 后即 `_store.ReleaseLease(_instanceId)`）、`:308-336`（每拍循环内 `EnsureLease` / `HeartbeatLease` 与脏工作区检查）、`:799-800`（`SendTurnAsync`）。
- 机制：回合仍在执行时若 `DisposeAsync` 超时 1.5 秒即释放租约，另一实例可接管同一 TODO；每拍心跳写盘并触发 git 子进程。
- 影响：多实例可能重复执行同一 TODO；空闲时持续唤醒与 IO。
- 修复方向：释放租约前等待回合取消完成或按会话联动；心跳与脏检查降低频率并复用上次 git 快照。
- 验证方式：单测模拟慢回合下 `DisposeAsync` 不提前释放租约；统计空闲 60 秒内 git 进程调用次数。

### 4.3 会话、并发与调度（C）

**C-01｜P1｜ACP 取消按 method 全量清理 pending，误取消其他会话｜状态：已修复（B2-1，2026-12-19）**
- 位置：`desktop/Coax.Acp/GrokSession.cs:1405-1417`（`CancelAsync(sessionId)` 发 `session/cancel` 后调用 `_client.CancelPendingByMethod(GrokProtocol.SessionPrompt, ...)`）；`server/ChatACP.WorkerServer.Core/Acp/AcpClient.cs:288-298`（遍历同 method 的全部 pending）；`GrokSession.cs:1359-1388`（`PromptAsync` 支持多会话显式 `sessionId`）。
- 机制：一个 `AcpClient` 连接可挂多个会话的 `session/prompt`；取消只按 method 匹配，不区分 `sessionId`，目标会话取消时把所有会话的在途 prompt 以取消异常结算。
- 影响：用户停止 A 会话，B / C 会话在途回合被客户端误判为取消，模型侧继续输出但结果被丢弃，表现为其他会话「无故中断 / 结果丢失」，并污染回合状态与自动继续计数。
- 修复方向：pending 记录附带从请求参数提取的 `sessionId`；`CancelPendingByMethod` 增加可选 `sessionId` 过滤；`CancelAsync` 只释放目标会话；上下文窗口 inflight 字段用 `Interlocked.CompareExchange` 保护并按会话缓存。
- 验证方式：单测在同一 `AcpClient` 连接上挂 A / B 两个 prompt，取消 A 后断言仅 A 被取消、B 正常完成；Spike r2 多会话场景回归。
- 实施（B2-1 / B2-A，2026-12-19）：`AcpClient.PendingCall` 新增 `SessionId`（`server/ChatACP.WorkerServer.Core/Acp/AcpClient.cs:77`），`RequestAsync` 从 `parameters["sessionId"]` 提取；`CancelPendingByMethod` 增加可选 `sessionId` 参数，非空时仅释放该会话 pending（`:288`）；`AgentManager.cs:242` 传入会话 ID。`GrokSession.CancelAsync(string? sessionId)` 只按目标会话释放 pending（`desktop/Coax.Acp/GrokSession.cs:1405-1412`），`StopAsync` 逐会话发 `session/cancel` 后全量释放（`:1770`）；上下文窗口 inflight 改为 `Interlocked.CompareExchange` 单飞（`:1595`、`:1620`），并按会话缓存 `_sessionContextWindows`（`:1495`、`:1538-1573`）。`Coax.Acp.csproj:18` 增加 `InternalsVisibleTo Coax.Desktop.Tests` 供单测访问内部状态。证据：desktop `B2aGrokSessionTests.cs`（`CancelAsync_Only_Cancels_Target_Session_Pending_On_Shared_Client`、`StopAsync_Releases_All_Pending_Across_Sessions`、`ContextWindow_Concurrent_Refresh_Dedupes_And_Caches_Per_Session`、`ContextWindow_Stale_Refresh_Does_Not_Clear_Newer_Inflight`）；server `Acp/AcpClientPendingTests.cs`（`CancelPendingByMethod_Filters_By_SessionId`、`CancelPendingByMethod_Without_Session_Releases_All_Matching_Pending`）。Spike r2 仍待推送前全量运行。

**C-02｜P1｜回放抑制窗每来一帧顺延 2 秒，持续流量下长期吞掉实时更新｜状态：已修复（B2-1，2026-12-19）；真实 leader 流量频率需运行验证**
- 位置：`GrokSession.cs:1797-1809`（`ShouldSuppressReplayFrame`：命中 `_suppressReplayFrames` 或 `TickCount64 < _replaySettleUntil` 时先 `ExtendReplaySettle()` 再返回 `true`；`ExtendReplaySettle` 把截止时间设为 `now + ReplaySettleMs`）；调用点 `:1832`、`:1858`。
- 机制：重连或 `session/load` 后设置 2 秒静默窗；任何命中静默窗的通知（心跳、vendor 通知、其他会话更新）都把窗口再延 2 秒，形成「只要有流量就永不结束」的抑制；只有静默 2 秒或下次 `PromptAsync`（`1323-1324` 清零）才恢复。
- 影响：重连 / 切 leader 后模型持续输出但 UI 不更新，停止 / 超时状态可能被吞，直到用户再次发送或流量停顿。
- 修复方向：固定窗口或基于回放锚点（`session/load` 响应后的首帧 / 明确 replay 标记）启动；实时帧不延长窗口；窗口设总上限（如 10 秒或 N 帧）；补「重连后每秒一条心跳」单测。
- 验证方式：mock leader 在重连后每秒推一条通知，断言 2 秒后本会话更新可见；Spike / 单测锁定。
- 实施（B2-1 / B2-A，2026-12-19）：回放抑制窗改为固定窗口并设总上限：`BeginReplaySettle()`（`GrokSession.cs:1812`）把截止时间设为 `min(now + 2000, cap)`，`cap` 首次进入设为 `now + ReplaySettleMaxMs`（`ReplaySettleMaxMs = 10_000`，`:238`）；`ShouldSuppressReplayFrame()`（`:1797`）为纯判定，命中帧不再顺延窗口；重连 / 宿主恢复调用点（`:870`、`:963`）重新开启窗口，`PromptAsync` 清除 `_replaySettleUntil` 与 `_replaySettleCap`。b2a-fix-2 补齐宿主恢复路径的标志复位：`DoRecoverHostAsync` 的 `finally` 先置 `_suppressReplayFrames = false`（`:869`）再 `BeginReplaySettle()`（`:870`），与 leader 重连（`:961`、`:963`）对齐，恢复失败时也不让标志常驻。证据：`B2aGrokSessionTests.cs`（`ReplaySettleWindow_IsFixed_Capped_And_Cleared_By_Live_Prompt`，以 `TickCountForTest` 驱动 2 秒窗、每秒心跳不续期、10 秒总上限与实时 prompt 清窗；`HostRecovery_Resets_Replay_Suppression_And_Delivers_Live_Heartbeat`，经 `HostConnectForTest` 注入恢复连接，断言恢复后 2 秒窗内抑制、到期与越过 10 秒总上限后实时心跳持续送达）；`DoRecoverHost_DeterministicHostFailure_Aborts_Early`。真实 Grok leader 流量下的触发频率仍待运行验证。

**C-03｜P1｜`AcpHostTransport.ConnectAsync` 对确定性错误重试 40 次，约 14 秒后才失败｜状态：已修复（B2-2，2026-12-19）；发布产物路径解析需运行验证**
- 位置：`desktop/Coax.Acp/Host/AcpHostTransport.cs:81-161`（循环 40 次，每次 `ConnectAsync(250, ct)` + `Task.Delay(100, ct)`；`catch (Exception) when (attempt < 39)` 捕获包括 `throw new InvalidOperationException(error)` 在内的全部异常；评审基线版本为 `:41-92`，`EnsureHost` `:227-273`、`ResolveHostPathFrom` `:281-303`）。
- 机制：宿主返回明确 `error`、管道权限错误、agent 启动失败等确定性错误与瞬时连接失败一视同仁地重试；最后一次错误文本丢弃。
- 影响：宿主不可用时约 14 秒无反馈，随后回退到同进程 spawn 可能重复拉起 agent；真实错误被掩盖，排障困难。
- 修复方向：区分可重试异常（管道未就绪、连接被拒、超时）与确定性失败（显式 `error`、路径不存在、启动异常），后者立即抛出并保留原错误；重试预算按总时间；`ResolveHostPath` 按 `AppContext.BaseDirectory` 与发布产物布局解析。
- 验证方式：单测模拟宿主返回 `{error:...}` 断言立即失败且保留错误文本；发布产物下验证 AcpHost 路径解析（需运行验证）。
- 实施（B2-2 / B2-A，2026-12-19）：新增 `AcpHostConnectException`（`Kind` ∈ `HostPathMissing` / `HostStartFailed` / `HostRejected` / `Transient`，`IsDeterministic => Kind != Transient`，`desktop/Coax.Acp/Host/AcpHostTransport.cs:20-30`），显式 `error` 立即抛 `HostRejected` 并保留原始错误文本（`:138`），路径缺失 / 启动失败立即抛确定性异常并保留内部异常（`:237`、`:254`、`:269`）；`ConnectPipeAsync` 只对瞬时失败按总时间预算重试（250 ms 连接 + 100 ms 延迟，总预算 `ConnectBudgetMs = 14_000`，`:73`、`:85`；预算耗尽抛 `Transient` 并附最后错误文本，`:159`）；`ConnectAsync` 改为非空 `HostDuplex` 并向上传播确定性失败，`GrokSession.StartAsync` / `DoRecoverHostAsync` 遇到 `IsDeterministic` 直接中止恢复（`GrokSession.cs:568`、`:853`）；`ResolveHostPath` 改由 `AppContext.BaseDirectory` 与开发布局推导（`ResolveHostPathFrom`，`AcpHostTransport.cs:278-281`）。证据：`B2aAcpHostTransportTests.cs`（`ConnectPipe_HostRejected_IsDeterministic_And_PreservesOriginalError`、`ConnectPipe_Transient_Retries_Until_HostAccepts`、`ConnectPipe_BudgetExhausted_ThrowsTransient_WithLastError`、`ResolveHostPathFrom_Override_BaseDir_And_DerivedDevLayout`、`ConnectAsync_HostPathMissing_IsDeterministic`、`ConnectAsync_HostStartFailed_IsDeterministic_WithInnerException`）。真实 `Coax.AcpHost` 拒绝路径与发布产物路径解析仍待运行验证。

**C-04｜P1｜`SuperagentSession` 回合槽竞态、自动继续计数无锁、持久化 fire-and-forget｜状态：已修复（B2-2，2026-12-19）**
- 位置（评审基线）：`desktop/Coax.Desktop/Services/Superagent/SuperagentSession.cs:168-205`（`if (Busy || ...) return false;` 之后 `await _ui.InvokeAsync(() => { _runtime.Busy = true; ... })`；当前实现见实施行 `:178-205`）、`:407`（`_runtime.Busy = false`，实施后改为 `EndTurn`）、`:1129-1150`（`RecordTurn` 用 `_ = Task.Run(...)` 写盘，异常仅记日志；当前 `:1146-1195`）；`SuperagentAutoContinue.cs:16-20`（`TryBegin` 的 `++Rounds` 无锁；当前 `:25-32`）、`:25-28`（`Rollback`；当前 `:41-47`）。
- 机制：忙碌检查在 await 之前，真正的 `Busy=true` 在 UI 回调内；多个异步入口（用户发送、自动继续、派发队列、cron）可在 UI 调度前同时通过检查，各自创建 `_cts`、`BeginTurn`、启动流式回合，导致并发回合与工具调用；`_cts` 被覆盖且 `finally` 清理可能清掉新回合的 CTS；自动继续计数竞态；回合 / 压缩快照写盘失败对用户不可见，退出时最后回合可能未落盘。
- 影响：重复回复、同一工具并发调用、历史与自动继续计数错乱、最后回合丢失。
- 修复方向：入口用 `Interlocked.CompareExchange` 原子占用回合槽（或用异步信号量），`Busy=true` 与状态切换在锁内同步完成后再通知 UI；`_cts` 以局部变量捕获并在 `finally` 只清理自己持有的实例；回合 / 压缩写盘走串行写队列并把失败状态暴露到 UI；`SuperagentAutoContinue` 加锁。
- 验证方式：并发调用 `SendAsync` 20 次断言仅 1 次进入回合；`Cancel` 与快回合切换测试 CTS 不被误清；写盘失败注入后 UI 显示错误；`Superagent*` 单测回归。
- 实施（B2-2 / B2-A，2026-12-19）：`SuperagentSession.SendAsync` 入口改用 `_runtime.TryBeginTurn` 原子占用回合槽（`desktop/Coax.Desktop/Services/Superagent/SuperagentSession.cs:181`），`Busy = true` 与状态切换同步完成后才 `await _ui.InvokeAsync`（`:271` 注释）；`_cts` 以局部变量捕获并在锁内写入，`finally` 只清自己持有的实例（`ReferenceEquals`），UI 回调抛异常时仍确保 `EndTurn` 执行；回合 / 压缩 / 新会话写盘统一走串行写队列（`EnqueuePersist` `:1591`、`PumpPersistQueueAsync`、`ReportPersistFailureAsync` `:1632`；三个标签 `"历史写盘失败"` / `"压缩落盘失败"` / `"新会话落盘失败"` 位于 `:1174`、`:1571`、`:571`），失败写入 `LastPersistError`、追加 `ErrorRow` 并触发 `PersistFailed` 事件，由 `MainWindowViewModel.Superagent.cs:119` 订阅、`:144-153`（`AddLog` `:151`、`ShowToast` `:152`）经 `ShowToast` 与 `AddLog` 暴露到 UI；`SuperagentAutoContinue` 全部状态由 `_gate` 锁保护（`SuperagentAutoContinue.cs:11` 起）。证据：`Superagent/B2aSuperagentConcurrencyTests.cs`（`Concurrent_SendAsync_Twenty_Attempts_Only_One_Enters_Turn`、`Cancel_Then_Immediate_New_Turn_Keeps_New_Cts`、`Persist_Failure_Surfaces_ErrorRow_And_Event_Then_Queue_Recovers`）、`SuperagentAutoContinueTests.cs`（`Concurrent_TryBegin_Stops_At_MaxRounds`、`Concurrent_OnUserMessage_And_TryBegin_Keeps_Count_In_Range`）、`SuperagentCompactionTests.cs`（`Serial_Write_Queue_Persists_Latest_Turn_Then_Compaction`、`Serial_Write_Queue_Stale_Turn_Snapshot_Does_Not_Overwrite_Newer_Turn`）、`SuperagentWiringTests.cs`（`SuperagentSession_Persist_Failures_Are_Wired_To_Window_Feedback`）。

**C-05｜P1｜`PendingUpdateQueue` 软硬上限倒挂；溢出写 / 读路径低效｜状态：已修复（B2-3，2026-12-19）**
- 位置（评审基线）：`desktop/Coax.Acp/SessionMemoryBudget.cs:47`（`PendingUpdateSoftBytes = 8 MiB`）与 `:50`（`PendingUpdateHardBytes = 6 MiB`）；`desktop/Coax.Desktop/Services/PendingUpdateQueue.cs:30`（`SoftLimitBytes`）与 `:32-33`（`HardLimitBytes`）；`Enqueue` `:212-253`（`WaitForRoomLocked(bytes)` 调用点 `:221`；已溢出时 `AppendToSpillLocked` `:225-230`；`_spillBroken` 走 `AddToTailLocked` `:231-235`；`TryMerge` `:238-243`；入内存 `:245-246`；`if (_bytes >= SoftLimitBytes) StartSpillLocked();` `:249-250`）；`WaitForRoomLocked` `:255-268`（`while (TotalBytesLocked() + incoming >= HardLimitBytes)`、`Monitor.Wait(_gate, min(left, 200))`、超时 `_stalls++` 后写穿）；`TotalBytesLocked` `:270-274`；`TryMerge` `:283-297`（`string.Concat(previous.Text, next.Text)`，且 `:241` 每次合并重算两条 `EstimateBytes`）；`AppendToSpillLocked` `:417-465`（每条 `SpillJson(update).ToJsonString()` + `DeepClone` + `Encoding.UTF8.GetBytes` + `writer.Flush()`，flush 在 `:442` 与 `:458`，`CloseSpillLocked` 另有 `:690`）；`ReadSpillBatchLocked` `:497-537`（`new byte[64 * 1024]` `:520`、逐字节 `_spillPending.Add(chunk[i])` `:526`）；`DrainSpillLinesLocked` `:557-584`（`GetRange(pos, nl - pos).ToArray()`）；`TryParseSpillLine` `:588-604`（`JsonNode.Parse` `:591`，解析失败按原文合成正文）；`StartSpillLocked` `:388-412`（`GetRange(_head, LiveCountLocked)` 整段搬盘）。当前实现见实施行。
- 约束：`TryParseSpillLine` 依赖 `GrokUpdate.Parse(JsonObject)`（`desktop/Coax.Acp/GrokUpdate.cs:64`），去 DOM 需先在 `Coax.Acp` 增加 reader 入口；`TotalBytesLocked()` / `SpillBytes` 读 `writer.Length`，批量 flush 后需改记账长度（实施采用 `_spillLength`）。
- 机制：硬上限 6 MiB 先于软上限 8 MiB 触发，入队方在 6 MiB 即阻塞最长 5 秒，超时后才继续写入，积压随后达到 8 MiB 才落盘溢出；溢出期间不再合并相邻 chunk；`string.Concat` 反复拼接同一消息分片为 O(n²) 分配；溢出写逐条 flush、读回逐字节复制并建 DOM。
- 影响：大历史回放或流式大量输出时 agent 读线程反复 5 秒停顿，内存峰值与分配压力升高，回读吞吐低。
- 修复方向：修正阈值顺序（溢出先于背压，或背压只短暂让出不依赖超时后写穿）；`TryMerge` 改增量缓冲；溢出写批量 flush 并 `Flush(true)` 按需；读回用 `Utf8JsonReader` + 池化缓冲。
- 验证方式：单测验证积压达到硬上限前已溢出到磁盘且生产者停顿时间受限；大消息分片合并分配量对比（前后）；Spike `r2` 背压 / 溢出场景回归。
- 实施（B2-3 / B2-B，2026-12-19）：阈值对调，溢出 `PendingUpdateSoftBytes = 6 MiB`（`desktop/Coax.Acp/SessionMemoryBudget.cs:47`）、背压 `PendingUpdateHardBytes = 8 MiB`（`:50`）；`Enqueue`（`desktop/Coax.Desktop/Services/PendingUpdateQueue.cs:217-260`）顺序改为「已溢出直接追加 → 合并 / 入内存 → `_bytes >= SoftLimitBytes` 即 `StartSpillLocked()`（溢出先于背压）→ `TotalBytesLocked() + incoming >= HardLimitBytes` 才 `WaitForRoomLocked`」；`WaitForRoomLocked`（`:262-277`）`BackpressureWait = 250 ms`（`:34`）、轮询 `min(left, 50)`，超时只 `_stalls++`，溢出可用时事件已在磁盘上、不写穿内存，仅溢出不可用时记 `_spillError`（`:268-273`）；`TryMerge` 拆为 `CanMerge` + `TryMergeIncrementalLocked`（`:281-317`），相邻同类流式分片追加进 `StringBuilder _mergeBuffer` 并按新增正文增量记账（`_bytes += 2 * text.Length`），`MaterializeMergeLocked()` 在读取尾项 / 落盘 / 清空前把缓冲落成 `Text`（`:250`、`:323`、`:436`）；溢出写按 64 KiB / 512 条批量 flush（`SpillFlushBytes = 64 KiB`、`SpillBatch = 512`，`:37-40`、`:463-520`），`_spillLength` 记账长度（`TotalBytesLocked` `:279`、`SpillBytes` `:153`），`FlushSpillLocked` / `ReadSpillBatchLocked` / `CloseSpillLocked` 以 `writer.Length` 校正（`:446-460`、`:560`、`:711-749`），`PartialNextAppendForTest` 注入路径保留即时 flush（`:480-497`）；读回改用 `ArrayPool<byte>.Shared.Rent(64 KiB)`（`:577-605`）、池化 `byte[] _spillPending` + `Buffer.BlockCopy`（`:585-614`、`:656-662`）、`Span<byte>.IndexOf((byte)'\n')` 与 `Encoding.UTF8.GetString(span)` 切行（`:633-663`）；`TryParseSpillLine`（`:665-684`）仍走 `JsonNode.Parse` + `GrokUpdate.Parse(JsonObject)`（DOM 保留，去 DOM 需 `Coax.Acp` reader 入口，本批不改 `Coax.Acp` 解析面），解析失败仍按原文兜底；溢出未读回字节上限留给 B2-6（C-18 / C-19）。`Coax.Spike/PressureScenario.cs` 新增 `R6-PRESSURE-MEMORY-BOUNDED`（`memPeak <= SoftLimitBytes + 1 MiB`）并保留 `R6-PRESSURE-BACKLOG-BOUNDED`（未运行）。证据：`desktop/Coax.Desktop.Tests/PendingUpdateQueueTests.cs`（`Spill_Starts_Before_Backpressure`、`Backpressure_Yields_Briefly_Without_Write_Through`、`Merge_Allocation_Is_Linear`、`Spill_Batch_Flush_Keeps_Readback_Consistent`、`R6_Queue_Merge_Order_Metrics`、`R6_Fault_Write_Keeps_Events`、`R6_Fault_Read_Retries`、`R6_Fault_Parse_Keeps_Raw`、`R6_Fault_Partial_Write`）；Spike `pressure` / `r2` 仍待运行。

**C-06｜P1｜`SessionRuntime` 裁剪 O(n²) 且每 8 ms 片全表扫描｜状态：已修复（B2-3，2026-12-19）**
- 位置（评审基线）：`desktop/Coax.Desktop/ViewModels/SessionRuntime.cs:373-427`（`TrimToCore` 逐行 `Rows.RemoveAt(0)`，每行触发 `OnRowsChanged` 与 `RemoveFromDisplay` 线性扫描）、`:472-509`（`OnRowsChanged` 内 `EnforceToolOutputBudget()` 等）、`:522-532`（`EnforceRowBudget`：`RecomputeRowChars()` + `EnforceToolOutputBudget()` + `TrimToCore` + `TrimToBytes` + `RequestAgentCompaction`）、`:538-551`（`RequestAgentCompaction` 30 秒节流 `Task.Run(Session.CompactAsync)`）；调用点 `SessionController.cs:396`、`:401`、`:406`（载入历史回合补齐前后）、`:893`（回放 8 ms 片）、`:945`（积压排空片）、`:1046`（回放收尾）；`MainWindowViewModel.Send.cs:1177`（回合收尾）与 `:1299`（`Post(() => runtime.EnforceRowBudget())`）；Spike `Coax.Spike/TranscriptScenario.cs:94/103/113/125/134/150/163`（每例连调 10 次）。当前实现见实施行。
- 约束（评审基线）：`Rows` 为 `TranscriptRowCollection : ObservableCollection<TranscriptRow>`（`SessionRuntime.cs:1112-1129`），无 `RemoveRange`；`OnRowsChanged` 的 `Reset` 分支（`:475-481`）会清 `_rowChars` 并复位复活 / 行序号 / 转录 / 压缩摘要，批量删除必须发 `Remove`（带 `OldItems`）。`TrimToCore` 另被 `TrimInactive`（`:665-676`）与 `ReleaseTranscriptCore`（`:703-713`）调用；`EnforceToolOutputBudget` `:561-578`、`OwnedOutputChars` `:594-601` 为全表扫描，`TrimToBytes` `:644-659` 最多 8 轮；`RemoveAbsorbedRows` `:365-370` 是另一条逐行 `RemoveAt` 路径（归后续批次）。
- 机制：删除头部 N 行时每删一行都同步触发一次全表工具预算扫描与显示移除扫描，复杂 O(n²) 且触发 N 次 `CollectionChanged`；`EnforceRowBudget` 在每个 8 ms 片都重算全表字符与逐字节预算；`EstimateBytes` 以 `chars*2 + rows*4096 + rendered*63KiB` 估算。
- 影响：长会话裁剪时单帧超预算、UI 抖动与大量分配，探针上报 `over-slice` 次数增加。
- 修复方向：批量 `RemoveRange(0, n)` 后单次通知（或延迟投影）；增量维护字符数 / 工具预算而不是每行全表扫描；`EnforceRowBudget` 仅在越限或每 N 片触发；`TrimToCore` 中 `row.Dispose()` 批量处理；`TrimToBytes` 合并估算。
- 验证方式：单测 2,000 行裁剪耗时与 `CollectionChanged` 次数上限；`probe.ps1 shot fold` 与内存专项读数回归（允许放宽项：估算值差异 ±5%）。
- 实施（B2-3 / B2-B，2026-12-19）：`TranscriptRowCollection.RemoveRange`（`SessionRuntime.cs:1222-1233`）复制区间后批量移除并发一次带 `OldItems` 的 `Remove` 通知（不发 `Reset`）；`TrimToCore`（`:373-448`）改两段式：内层按 `trimBatch = 256` 与「删除前 `RowChars` − 已收集 `EstimatedChars`」收集待删行，逐行扣减 `RevealedRows` / `RevealedChars`、`NoteCompacted`、`RemoveFromDisplay`、`ToolRows.Remove`、`RowWindowStart`（`IsAbsorbed` 跳过摘要与 Dispose 但计入移除），一次 `_rows.RemoveRange(0, batch.Count)`，再循环外 `row.Dispose()`，保留 `ProtectedStart`、`memory.trim.protected`、`TranscriptCursor` 推进与 `memory.trim` 取证行；`OnRowsChanged`（`:505-550`）Reset 分支清 `_ownedOutputChars`，非 Reset 分支按 `NewItems` / `OldItems` 增量维护 `_ownedOutputChars`（`ToolRow.OutputMemoryChars`），不再每事件调用 `EnforceToolOutputBudget()` / 全量 `OwnedOutputChars()`；`EnforceToolOutputBudget`（`:620-643`）以 `total -= before - OutputMemoryChars` 增量扣减并写回 `_ownedOutputChars`；`EnforceRowBudget(bool force = false)`（`:564-590`）门控版先以 `RowChars + OwnedOutputChars()` 做 O(1) 越限判定（行数 / 字符 / 估算字节），未越限且 `_budgetSlices < BudgetReconcileSlices`（32 片 ≈ 256 ms，`:470`）直接返回（保留 `RequestAgentCompaction` 30 秒节流），越限或到期走全量路径（`RecomputeRowChars`、`RecomputeOwnedOutputChars`、`EnforceToolOutputBudget`、`TrimToCore`、`TrimToBytes`），新增 `_budgetFullScans` 诊断计数；`TrimToLimit` 走强制版（`:554-557`）；调用点 `SessionController.cs:396/401/406/1046`、`MainWindowViewModel.Send.cs:1177/1299` 与 Spike `TranscriptScenario.cs:94/103/113/125/134/150/163` 改 `EnforceRowBudget(force: true)`，`SessionController.cs:893/945` 保持门控版；`TrimToBytes`（`:729-760`）合并估算一次算出 `remove`（离屏行按对象图、渲染窗口内按对象图 + 布局树）并调一次 `TrimToCore`，最多 2 轮复查、受保护前缀拦住时早退，新增 `_trimToBytesPasses` 诊断。证据：`desktop/Coax.Desktop.Tests/SessionRuntimeTrimTests.cs`（`Trim_2000_Rows_Single_CollectionChanged`、`Trim_2000_Rows_Duration`、`EnforceRowBudget_Skips_Full_Scan_Within_Limits`、`Tool_Output_Budget_Incremental_Matches_Full_Scan`、`TrimToBytes_Converges_In_Two_Passes`）；`probe.ps1 shot fold` 36/36、exit 0。

**C-07｜P1｜`UiWorkScheduler.Requeue` 重置老化，低档长任务无法插队｜状态：已修复（B2-3，2026-12-19）**
- 位置（评审基线）：`desktop/Coax.Desktop/Services/UiWorkScheduler.cs:49-52`（`SliceBudgetMs=8`、`StarvationSlices=12`）、`:370`（低档老化判定 `_slices - _queues[i].Peek().EnqueuedSlice < StarvationSlices`）、`:390-396`（`Requeue` 以 `EnqueuedSlice = _slices` 重入队；注释在 `:391-393`）。当前实现见实施行。
- 补充（评审基线）：`OldestAgeSlices()`（`:229-239`）读 `Peek().EnqueuedSlice`，`Describe()` 的 `oldest=` 同样被重置掩盖；`PumpForTest`（`:146-149`）最多 4 片、`_slices++` 仅在 `ran > 0`（`:304`），原有 6 个用例无法观测 12 片老化，老化单测需先加片数测试缝；`Work` 字段在 `:408-413`（`Step, Ct, OnError, EnqueuedSlice, Source`）。
- 机制：长任务每跑一步即 `Requeue`，入队片号被重置为当前片，老化永远达不到 12 片；注释声称「避免长期霸占」对低档自身反而不成立，低档任务会持续在各档中被更高档挤压。
- 影响：后台归档、流式落盘等低档工作在持续交互或高档任务下可能长时间得不到推进。
- 修复方向：保留原始入队片号用于老化（另设 `LastRunSlice` 仅用于同档轮转），或老化计数单独累加不随重排队清零。
- 验证方式：单测向低档投递 100 个长任务（每步触发重排队）并在高档持续投递短任务，断言低档在 `StarvationSlices` 个片内有进展；`FoldProbe` / 流式场景回归。
- 实施（B2-3 / B2-B，2026-12-19）：`Work` 新增 `LastRunSlice`（`UiWorkScheduler.cs:418-424`），`Post` 与两个 `RunSliceForTest` 入队时写入 `LastRunSlice = _slices`；`Requeue`（`:396-405`）仅在本次经老化分支出队（`aged`）时把 `EnqueuedSlice` 与 `LastRunSlice` 一起重置为 `_slices`，普通重排队保留原始 `EnqueuedSlice`（老化不再清零）并只更新 `LastRunSlice`；`TryDequeue`（`:366-394`）继续按 `EnqueuedSlice` 判定老化并输出 `out bool aged`，`PumpCore`（`:255-316`）把 `aged` 传给 `Requeue`，老化插队后重新计时，避免低档长任务每片抢占高档造成高档饥饿；`OldestAgeSlices()`（`:232-241`）与 `Describe()` 的 `oldest=` 读数为真实等待片数；`PumpForTest` 保持默认 4 片（`:145`），新增 `internal void PumpSlicesForTest(int maxSlices)`（`:148-158`）。证据：`desktop/Coax.Desktop.Tests/UiWorkSchedulerTests.cs`（既有 6 用例 + `Background_Long_Task_Progresses_Within_StarvationSlices`、`Aged_Preemption_Does_Not_Starve_Higher_Tiers`、`OldestAgeSlices_Reports_True_Age`）。

**C-08｜P1｜自动化路径 UI / 调度线程同步调 git、正则无超时、锁内回调｜状态：代码已证实；触发频率需运行验证**
- 位置：`desktop/Coax.Desktop/Services/AutomationService.cs:1571-1601`（`BuildContext` 同步 `CaptureGitSnapshotAsync().GetAwaiter().GetResult()`）、`:1448-1477`（四次 `GitAsync`，`WaitForExitAsync` 带 `GitTimeoutMs`）、`:1437-1443`（`Glob` 每次 `Regex.Escape` + `Regex.IsMatch` 无超时）、`:1393-1424`（`EvaluateAutoContinue` 每次读 `SharedConfig.AutoContinue`）、`:1165-1172`（`LogOwners` 在 `CronGate` 锁内调用 `_log` 回调）；调用方 `ViewModels/AutomationPanelViewModel.cs:456-466`。
- 机制：`BuildContext` 在调用线程同步等待 4 个 git 子进程；若调用方为 UI 线程会直接冻结窗口；`Glob` 的正则无限回溯超时；回合结束高频路径重复读盘；持静态锁期间调用外部回调存在阻塞风险。
- 影响：自动化面板 / 回合结束路径卡顿、CPU 尖峰（回溯）与 cron tick 停滞。
- 修复方向：`BuildContext` 改异步或使用缓存快照并在后台刷新，调用方 `await`；`Glob` 用 `RegexOptions.NonBacktracking` 或带超时并缓存；`EvaluateAutoContinue` 使用 `SharedConfig` 缓存；`LogOwners` 先在锁内拷贝 owner 列表，释放锁后再回调。
- 验证方式：单测用后台线程调用 `BuildContext` 断言不阻塞调用线程（异步化后）；构造 `a*a*a*...b` 输入断言在超时内返回；锁内回调改为锁外后并发测试无死锁。

**C-09｜P1｜`TaskRunner` 全量读入子进程输出再截断｜状态：代码已证实**
- 位置：`desktop/Coax.Desktop/Services/TaskRunner.cs:288-289`（`ReadToEndAsync`）、`:319`（`Truncate(Merge(stdout, stderr), options.MaxLogBytes)`，截断发生在全量读入之后）；`CronPrecheck.cs:34-45`（同样先 `ReadToEndAsync`，超时路径 `Kill(true)` 后直接 `return -1`，未等待已启动的 stdout / stderr 读取任务）。
- 机制：stdout / stderr 先无限读入内存，再按 `MaxLogBytes` 截断；超时路径残留已启动的读取任务。
- 影响：构建日志、死循环脚本等长输出自动化任务导致内存峰值，严重时 OOM；超时后读取任务与管道句柄滞留。
- 修复方向：流式读取并按上限保留头尾片段，超限后继续排空丢弃；超时路径 `await` 读取任务（带短超时）或等待进程退出后释放。
- 验证方式：单测运行输出 200 MB 的子进程断言进程内存增量有界且输出头尾保留；超时用例断言无残留任务。

**C-10｜P1｜跨线程同步等待 UI 调度器｜状态：代码已证实；死锁取决于调用链，需运行验证**
- 位置：`ViewModels/MainWindowViewModel.Send.cs:625-626`（`if (_ui.CheckAccess()) Body(); else _ui.InvokeAsync(Body).GetAwaiter().GetResult();`）；`MainWindowViewModel.Todo.cs:157-181`（`OwnerWorkspaceBusy` / `OwnerSessionBusy` 同步等待 `_ui.InvokeAsync(...).GetAwaiter().GetResult()`）；`Services/WorkerPool.cs:902-903`（`StopAsync()/CancelAsync().GetAwaiter().GetResult()`）；`Services/Superagent/SuperagentSession.cs:695`；`Services/CoaxCli.cs:233`；`Coax.Acp/GrokFsBridge.cs:65`。
- 机制：在后台线程同步阻塞等待 UI 线程执行；若 UI 线程此时同步等待该后台线程或占用了其所需资源即形成死锁；同时阻塞线程池。
- 影响：UI 卡顿或被后台调用挂起；`Send.cs` 路径若在 UI 线程调用当前直接内联（`CheckAccess()` 为 true），非 UI 线程调用则阻塞等待 UI。
- 修复方向：改为异步接口并由调用方 `await`；必须同步的边界改为 `Task.Run` 隔离并带超时；`WorkerPool` 停止/取消改为异步收尾。
- 验证方式：单测在 UI 线程占住调度器时从后台调用 `OwnerWorkspaceBusy`（异步化后）断言不阻塞；搜索并清零生产代码 `.GetAwaiter().GetResult()`（保留纯控制台入口如 `PtyHostServer.cs:49`、`Coax.AcpHost/Program.cs:70`）。

**C-11｜P2｜`SessionController.Flush` 热路径分配计量与注释漂移｜状态：代码已证实**
- 位置：`SessionController.cs:794-797`（每条更新前后 `GC.GetTotalAllocatedBytes(precise:false)`）、`:803-806`（每片两次 `GetTotalAllocatedBytes`）、`:812-815`（每片 `EnforceRowBudget` + `MemoryGuard.RelieveHeapPressure`；注释称「当前实现是空方法」）对照 `MemoryGuard.cs:433-445`（已实现非阻塞 gen2 触发，5 秒节流）。
- 机制：诊断计量无条件在每个更新与每个 8 ms 片上执行；注释与实现不一致易误导后续维护。
- 影响：热路径多次运行时分配查询（成本未量化，需运行验证）；维护者据注释误判回收行为。
- 修复方向：仅当 `StartTrace.Enabled` 或采样开关开启时计量；修正注释。
- 验证方式：关闭 trace 时单测 / 探针确认 `Diag*` 计数为 0 且无 `GC.GetTotalAllocatedBytes` 调用（可用计数断言）；注释审阅。

**C-12｜P2｜`AcpClient` leader 分支持锁同步等待异步写；反向请求无界派发｜状态：代码已证实；线程池影响需运行验证**
- 位置：`server/ChatACP.WorkerServer.Core/Acp/AcpClient.cs:548-555`（`lock (_writeLock) { duplex.SendLineAsync(json).GetAwaiter().GetResult(); }`）；同文件 `EmitBufferedLine` 对每个 server request `Task.Run(() => HandleServerRequestAsync(...))`。
- 机制：高负载 / 对端慢消费时持锁线程同步等待管道写，其他写请求排队；反向请求无并发上限。
- 影响：worker 协议写入整体停顿、线程池饥饿风险。
- 修复方向：单写者异步队列（`Channel` + `SemaphoreSlim`），leader 分支 `await`；反向请求派发加有界并发或串行队列。
- 验证方式：并发写 + 慢消费 mock 管道压测断言写入有序且无线程池阻塞；单测覆盖取消。

**C-13｜P2｜事件 / 定时器订阅生命周期不统一｜状态：代码已证实**
- 位置：`ViewModels/MainWindowViewModel.Agent.cs:910-913`（`RegisterRuntime` 内 `runtime.Rows.CollectionChanged += (_, e) => OnRowsChanged(runtime, e);` lambda 无法退订；同文件 `Superagent.cs:169` 有同类写法）；`Services/QuickOpenService.cs`（全静态 `PersistTimer`，无 `Dispose`）；`Views/QuickOpenView.axaml.cs:20-70`（仅在 `DataContextChanged` 成对退订，未处理卸载）；对照已正确处理：`TranscriptAutoScroll.cs:585-599`、`MarkdownView.cs:557-568`、`TerminalRowView.cs`（`OnAttached/Detached` 与 `OnDataContextChanged` 成对处理）。
- 机制：不同控件 / 服务采用不同的订阅与释放约定，部分订阅只能依赖 VM 与视图同生命周期而不泄漏。
- 影响：长期切换工作区 / 会话或测试并行时可能出现事件残留、内存保留或行为叠加。
- 修复方向：统一约定——跨对象订阅保存委托并在卸载 / 更换 DataContext 时退订；`RegisterRuntime` 改为具名方法或保存事件处理器并在会话移除时解绑；`QuickOpenService` 计时器与索引交由组合根管理；`QuickOpenView` 在 `DetachedFromVisualTree` 退订。
- 验证方式：单测注册 / 注销 runtime 后断言 `Rows.CollectionChanged` 订阅数回到 0；`QuickOpenView` 卸载后更换 VM 无双重订阅（`Results.CollectionChanged` 处理一次）。

**C-14｜P2｜Anthropic 客户端缺少错误分类与重试，SSE 单坏事件中断整回合，脱敏边界有限｜状态：代码已证实**
- 位置：`desktop/Coax.Desktop/Services/Superagent/AnthropicMessagesChatClient.cs:114-127`（非流式：非 2xx 仅抛 `InvalidOperationException`）、`:152-161`（流式同样）、`:208`、`:386-399`（`ParseEvent` 遇非 JSON 抛异常中断流）、`:467`（共享 `new HttpClient()`，`Timeout = 10min`）、`:1109-1131`（`Redact` 仅对 `KnownSecrets` 做精确字符串替换，`RedactBody` 先脱敏后截断）。
- 机制：无 429 / 5xx 退避重试、无 `Retry-After` 解析、无状态码分类；单事件解析失败中断整个流；异常路径未在 `finally` 统一 `CompleteRequest`（部分分支已调用）；空 / 过短 key 的替换边界未处理。
- 影响：限流或服务抖动时瞬时失败且无自动恢复；流中一个畸形事件导致整回合中断；诊断计数可能缺失；日志脱敏对非精确形态凭据覆盖有限。
- 修复方向：解析错误响应 `type` / `message` / `Retry-After`，对 429 / 5xx / 连接重置做有界退避重试（尊重取消）；每请求超时改用 `CancellationTokenSource` 而非全局 `HttpClient.Timeout`；SSE 单事件失败记录并跳过（或按容忍度）；`try/finally` 统一结算诊断；`Redact` 跳过空 / 过短密钥并覆盖常见凭据形态。
- 验证方式：fake provider 模拟 429 → 200 断言重试成功；畸形事件后流继续产出后续更新；失败请求在诊断面板可见；脱敏单测覆盖空 key、短 key、header 形态。

**C-15｜P2｜`GrokTranscriptLog` 未实现 `IDisposable`，句柄 / CTS 依赖 GC｜状态：代码已证实**
- 位置：`desktop/Coax.Desktop/Services/GrokTranscriptLog.cs:34-50`（`Lazy<SafeFileHandle> _dataHandle`、`CancellationTokenSource _cancel`、后台 `_indexTask`，无释放路径）、`:88-93`（`Cancel()` 只取消未释放）、`:108`（`Length` 每次 `new FileInfo(Path).Length`）。
- 机制：会话关闭后句柄只能等终结器；`ReadSlice` 每次触发文件元数据查询。
- 影响：长生命周期频繁切换 / 重连时累积文件句柄，延迟文件删除；额外元数据 IO。
- 修复方向：实现 `IAsyncDisposable` / `IDisposable` 关闭 `_dataHandle`、释放 `_cancel` 并观察 `_indexTask`；`Length` 由调用方传入或缓存并在写入侧更新。
- 验证方式：单测 `DisposeAsync` 后句柄已关闭（尝试独占打开成功）；连续创建 / 释放 1,000 个实例句柄数稳定。

**C-16｜P0｜`DrainQueueAsync` 可多入口并发重入，出队先于发送且跨线程操作 `Queue`｜状态：代码已证实；并发触发频率需运行验证｜实施：已修复（B0-4，2026-12-18）**
- 位置：`desktop/Coax.Desktop/ViewModels/SessionController.cs:982-1008`（`while` 983、`Queue[0]` 1002、`RemoveAt(0)` 1003、`SendQueuedAsync` 1005）；触发点 `ViewModels/MainWindowViewModel.Send.cs:1298`、`ViewModels/MainWindowViewModel.Agent.cs:1741`、`:1769`（均为 `_ = runtime.Controller!.DrainQueueAsync()`）、`Coax.Spike/TurnStopScenario.cs:268`（`OnTurnIdle` → `DrainQueueAsync`，探针同样走这条路径）；`ViewModels/SessionRuntime.cs:911`（`ObservableCollection<QueuedMessage> Queue`）；`ViewModels/Composer/ComposerViewModel.cs:155（调用点）/ 159-163（方法）`（`AdoptQueue(runtime.Queue)`）；`Views/MainWindow.axaml:1209`（`ItemsSource="{Binding QueuedMessages}"`）。
- 机制：方法没有单飞门闩或代次检查，`OnTurnIdle`、`LeaderReconnected`、`HostReconnected` 均以 fire-and-forget 启动排空；两次触发可同时通过 `!Runtime.Busy` 并各自读到 `Count > 0`，在任意一方走到 `OnSendBegin` 置 `Busy = true` 之前取走不同的队首消息，并发开启两个回合。`await ...ConfigureAwait(false)` 后的续体落在线程池：重连等待或首条发送之后的 `Queue.Count` / `Queue[0]` / `RemoveAt(0)` 均在非 UI 线程执行，而活动会话的 `Queue` 正通过 `AdoptQueue` 绑定到输入栏 `ItemsControl`。循环无 `try/catch`；`SendQueuedAsync`（`Send.cs:742-744`）最终回到 `SendAsync`，异常同时丢消息与排空任务；`RemoveAt(0)` 先于发送且没有放回，发送抛异常或提前返回时消息丢失，异常被未观察的 `Task` 吞掉，队列停在该状态直到下一次触发。
- 影响：同一会话并发双回合、排队消息重复发送或丢失、跨线程修改绑定集合可能抛 `InvalidOperationException` 或导致排队条显示错乱；排空失败不可观测。
- 修复方向：为每个 `SessionRuntime` 增加排空单飞（`SemaphoreSlim(1,1)` 或 `Interlocked` 状态 + `try/finally` 复位）；队列读写统一回到 UI 线程（循环内 `ConfigureAwait(true)` 或经 `_ui.Post` 封送）；消息已被消费 / 处理后才出队（返回值不保证开启回合），失败时把消息放回队首并记录日志；所有调用点观察返回的 `Task` 并接入错误日志。
- 验证方式：单测并发触发 `DrainQueueAsync`（`OnTurnIdle` 与 `LeaderReconnected` 同时）断言只发出队首一条、不并发开启第二回合；注入 `SendQueuedAsync` 异常断言消息留在队首且日志可见；调试构建下挂 Avalonia 绑定线程校验断言无跨线程集合写入；`probe.ps1 shot` 排队发送场景回归。
- 实施（B0-4，2026-12-18）：`SessionController` 增加 `_draining` 单飞门闩（`Interlocked.CompareExchange` + `try/finally` 复位）；队首读取、出队与 `RefreshQueued` 全部经 `_ui.InvokeAsync` 回到 UI 线程；`SendQueuedAsync` 返回 `bool`（消息已被消费 / 处理才返回 true；空消息 / 图片超预算结算返回 true，不保证开启回合），返回 `true` 后才 `RemoveAt(0)`，返回 `false`（忙碌 / 重连重新入队）保留队首并记 `[queue] ... 排空未开启回合` 日志，异常记录 `[queue] ... 发送排队消息失败，消息保留在队首` 并保留队首；`SendAsync` 增加 `alreadyQueued` 参数避免排空重入时重复记录入队；`MainWindowViewModel.OnTurnIdle` 改为 `DrainQueueObserved(runtime)` 观察任务并记录异常 / 取消日志，`Agent.cs` 的重连触发点同样改走 `DrainQueueObserved`。证据：`desktop/Coax.Desktop.Tests/SessionControllerConcurrencyTests.cs`（`Concurrent_DrainQueue_SingleFlight_Sends_Head_Once`、`DrainQueue_Failure_Keeps_Head_Logs_And_Can_Retry`、`DrainQueue_TwoMessages_Second_OnSendBegin_And_Binding_Writes_Run_On_UiThread`）；Spike `TurnStopScenario` 未运行。

**C-17｜P0｜`SendAsync` 忙碌检查与 `Busy = true` 之间隔着 `await`，回合尾在线程池读写绑定状态｜状态：代码已证实；触发条件需运行验证｜实施：已修复（B0-4，2026-12-18）**
- 位置：`ViewModels/SessionController.cs:551-573`（551 行读取 `runtime.Busy`，563 行 `await _host.CaptureTurnBaselineAsync(runtime, text, userTurn: revisionEligible).ConfigureAwait(true)`，573 行 `_host.OnSendBegin(...)`）；`ViewModels/SessionController.cs:645-750`（`SendHostAsync`：`:657` 读 `Busy`、`:659` 写 `Busy = true`，中间隔着 `:652` 的 `await WaitForReconnectAsync`）；`ViewModels/SessionController.cs:619-626`（自动继续递归调用 `SendAsync(..., autoContinue: true)`）；`ViewModels/MainWindowViewModel.Send.cs:1037`（`runtime.Busy = true`）、`:1140-1145`（`OnPrimaryTurnCompleted` → `TurnAnswerSegment.Of(runtime.Rows, agentText)`）；`SessionController.cs:581`（`await session.PromptAsync(blocks).ConfigureAwait(false)`）、`:598-616`（`finally` 写 `runtime.Busy = false`、`OnTurnEnded`、`RefreshBillingAsync`、`OnPrimaryTurnCompleted`）；`ViewModels/MainWindowViewModel.Send.cs:742-744`（`SendQueuedAsync` 以 `ConfigureAwait(false)` 等待）；`ViewModels/SessionRuntime.cs:913`（`public bool Busy { get; set; }`）。`Busy` 写点清单：`SessionController.cs:600 / 659 / 744`；`MainWindowViewModel.Agent.cs:838 / 1090 / 1699 / 1746 / 1774`；`MainWindowViewModel.Send.cs:1037 / 1119 / 1160`（改成原子属性时一并适配）。
- 机制：忙碌检查位于等待回合基线之前，真正的占用发生在 `OnSendBegin` 内，两者之间有一个真实的 `await`；用户连发、排空循环与自动继续 / 宿主注入并发时，多个调用可以同时通过检查并各自执行 `PromptAsync`；`SendHostAsync` 在等待重连前读 `Busy`、之后才写 `Busy = true`。`PromptAsync` 的 `.ConfigureAwait(false)` 使 `finally` 块中的 `Busy`、`OnTurnEnded`、`OnPrimaryTurnCompleted` 与 `OnTurnIdle` 在线程池执行；经排空队列发出的后续消息（`SendQueuedAsync` 续接在池线程）甚至会在池线程执行 `SendAsync` 前段，包括 `OnSendBegin` 里的 `PaletteOpen`、`Busy`、`TurnStamp`、`LastPrompt` 写入（`OnSendBegin` 其余写入已在 `Post` 内，避免重复封送）。`OnTurnEnded`（1168）、`OnTurnFailed`（1154）、`OnTurnCompleted` 已是 `Post`；真正直写的是 `OnPrimaryTurnCompleted`（`Send.cs:1140-1146`，枚举 `runtime.Rows`）与 `SessionController` finally 的 `runtime.Busy = false`（600）。自动继续在 `finally`（599-616，已置 `Busy = false`）之后递归调自身（625，`autoContinue: true`），而 551 的忙碌检查对 `autoContinue` 直接放行。
- 影响：同一会话并发双回合，行流、工具行集合与 `PendingPrimaryTurn` 交错；UI 线程读取绑定集合与后台线程写入的 `Busy` / 队列状态竞态，可能出现绑定异常、重绘错乱或随后不发新回合的错误状态。
- 修复方向：`SendAsync` 在第一个 `await` 之前用 `Interlocked.CompareExchange` 或每会话异步信号量原子占用回合槽（`SendHostAsync` 与 `SendAsync` 共享同一回合槽）；`OnSendBegin` 的状态写入与 `finally` 的收尾统一经 `_ui.Post` 回到 UI 线程（或让宿主接口显式声明线程契约）；原子槽需明确链内持有 / 链尾释放，否则续跑被自己的槽挡住或与排空并发；`Busy` 改为原子 / `volatile` 访问封装（外部写点语义保持「释放槽」）。
- 验证方式：并发调用 `SendAsync` 20 次断言仅 1 次进入 `PromptAsync`；`TurnAnswerSegment.Of` 与 `OnTurnIdle` 在 UI 线程断言（调试期 `_ui.CheckAccess()`）；排空两条消息场景断言第二条的 `OnSendBegin` 落 UI 线程；发送 / 取消 / 自动继续链 / 外部释放槽单测与 Spike `r2` 回归。
- 实施（B0-4，2026-12-18）：`SessionRuntime.Busy` 改为 `lock (_turnGate)` + `bool _turnBusy` + `long _turnToken`（锁 + 代次令牌），`TryBeginTurn(out long token)` / `EndTurn(long token)` 与 `Busy` 同一状态（只释放自己那一代；`Busy` setter 仅在值变化时推进代次，同值写入是 no-op，外部 `Busy = false` 释放槽并使旧回合的 `EndTurn(token)` 失效）；`SuperSurfaceRouting.Capture` 不再回写 `runtime.Busy`（运行时为权威源，快照字段仅 `Restore` 读取）；`SendCoreAsync` 在首个 `await` 前原子占槽（失败则排队或记自动续跑拒绝日志），自动继续链内持槽、链尾释放后再 `OnTurnIdle`；`SendHostAsync` 占同一槽并返回 `PRIMARY_BUSY`，内层释放后外层跳过重复释放，不会清掉 `OnTurnIdle` 排空新开的回合；`EndTurn(slotToken)` 返回 false（被外部释放 / 换代）时记 `[turn] ... 跳过令牌释放` 日志；`OnSendBegin` 直写段移入 `Post` 且不再写 `Busy`；`OnTurnCompleted` / `OnTurnFailed` 不再清 `Busy`；`OnPrimaryTurnCompleted` 经 `_ui.InvokeAsync` 调用；`OnSendBegin` 在 `SendCoreAsync` 中经 `_ui` 回到 UI 线程；`SendAsync` / `SendHostAsync` 的 prompt 调用加 `SessionRuntime.PromptOverride` 测试缝（带注释说明仅测试用）。证据：`desktop/Coax.Desktop.Tests/SessionControllerConcurrencyTests.cs`（`Concurrent_SendAsync_Only_One_Enters_Prompt_And_Rest_Queue`、`Concurrent_DrainQueue_SingleFlight_Sends_Head_Once`、`External_Busy_Release_Frees_Turn_Slot`、`External_Busy_SameValue_And_Surface_Capture_Do_Not_Invalidate_Turn_Slot`、`SendHostAsync_Shares_Turn_Slot_With_SendAsync`、`SendHostAsync_Drain_After_Turn_End_Keeps_New_Turn_Slot`、`AutoContinue_Chain_Holds_Slot_Until_End_Then_Drains`、`Cancelled_Prompt_Releases_Slot_And_Triggers_OnTurnFailed`、`DrainQueue_TwoMessages_Second_OnSendBegin_And_Binding_Writes_Run_On_UiThread`）、`Superagent/SuperSurfaceRoutingTests.cs`（`Capture_Does_Not_Override_Runtime_Busy`）。

**C-18｜P1｜`PendingUpdateQueue` 锁内同步文件 IO 与 JSON 解析，UI 排空路径可同步读盘｜状态：代码已证实；帧耗时需运行验证**
- 位置：`desktop/Coax.Desktop/Services/PendingUpdateQueue.cs:300-305`（`TryDequeue` 在 `lock(_gate)` 内调用 `ReadSpillBatchLocked`）、`:454-460`（`AppendToSpillLocked` 锁内逐条 `Encoding.UTF8.GetBytes` + `writer.Write` + `writer.Flush()`）、`:633-651`（`CloseSpillLocked` 锁内 `File.Delete`，`:642`）、`:497-555`（锁内 `new FileStream` / `Seek` / 64 KB 块循环）、`:557-594`（`DrainSpillLinesLocked` 在锁内 `JsonNode.Parse` + `GrokUpdate.Parse`）；`ViewModels/SessionController.cs:791-801`（UI 调度的 `Flush` 循环调用 `TryDequeue`）。
- 机制：溢出文件写入、读回与解析全在 `_gate` 内同步完成；内存队列耗尽时，UI 线程的 `TryDequeue` 同步进入 Open / Seek / Read / 解析路径，没有异步让出点；同一期间 agent 读线程的 `Enqueue` 被同一把锁阻塞。
- 影响：有溢出积压时 UI 帧卡在同步磁盘 IO 与 JSON 解析上；入队线程被读盘阻塞，形成 UI 与 agent 读线程互相拖慢。
- 修复方向：内存队列与磁盘溢出解耦——`_gate` 内只做短临界区入队 / 出队；落盘与读回由后台 worker 批量完成并通过批次交给 UI；写侧合并缓冲并按批 flush；`CloseSpillLocked` 的文件删除移出锁。
- 验证方式：故障注入或压测让积压超过软上限，采样 `DiagFlushMs` 与 UI 长帧归因，对比修复前后同步读盘路径次数；单测断言 `TryDequeue` 在无溢出积压时不触发 `FileStream`（可注入 IO 计数器）。

**C-19｜P1｜`PendingUpdateQueue.Dispose` / `Clear` 与背压等待者竞态，生产路径从未 `Dispose`｜状态：代码已证实**
- 位置：`PendingUpdateQueue.cs:215-222`（`_disposed` 仅在进入 `WaitForRoomLocked` 前检查）、`:254-267`（`WaitForRoomLocked`）、`:350-363`（`Clear` 清空并 `PulseAll`，不封口）、`:370-382`（`Dispose` 不 `PulseAll`）；`ViewModels/SessionRuntime.cs:454-463`（`Lazy<PendingUpdateQueue>`）、`:895-898`（`ClearPendingUpdates` 只调用 `Clear()`）；全仓检索生产代码无 `Dispose()` 调用（仅 `Coax.Spike/R2Scenario.cs`、`PressureScenario.cs` 以 `using` 使用）。
- 机制：等待者被 `Clear()` 唤醒或其 5 秒超时返回后不再检查 `_disposed`，继续向已清空 / 已释放对象写入，甚至操作已关闭的溢出文件；`Dispose()` 不唤醒等待者，等待者仍要等满 `BackpressureWait`；`Clear()` 后若 `Session.Update` 尚未解绑仍可继续入队并重建溢出文件；`ClearPendingUpdates()` 从不 `Dispose()`，队列对象与统计随运行时长期存在。
- 影响：关闭 / 失败会话后残留待应用更新、溢出文件或句柄；等待线程无谓阻塞最长 5 秒；队列生命周期语义不可预测。
- 修复方向：`WaitForRoomLocked` 返回后与真正写入前重新检查 `_disposed`（或引入 generation / `_closed` 标志）；`Dispose` 补齐 `Monitor.PulseAll`；会话关闭先解绑 `Session.Update` 并停进程，再调用封口式 `ClearAndClose()` 并在 `finally` 中 `Dispose()`；明确 `Clear` 是否允许后续入队。
- 验证方式：单测在等待者阻塞期间调用 `Dispose`，断言等待者立即退出且不再写入；失败 / 删除会话后检查溢出目录无残留文件；连续创建 / 关闭会话 100 次队列对象可回收。

**C-20｜P1｜`CreateAsync` 非替换路径失败后不停进程、不移除运行时、不解绑订阅｜状态：代码已证实；子进程残留需运行验证**
- 位置：`ViewModels/SessionController.cs:183`（`host.RegisterRuntime(workspace, runtime)`）与 `:212`（`try` 起始）；`:187-210`（`ReplayTranscriptAsync`、`OnSessionStarting` 位于 `try` 之外）；`:287-309`（catch 分支）；`ViewModels/MainWindowViewModel.Send.cs:941-956`（`OnSessionStartFailed` 只清 pending、置错误状态并追加 `ErrorRow`）；`ViewModels/MainWindowViewModel.Agent.cs:910-914`（`RegisterRuntime` 以 lambda 订阅 `Rows.CollectionChanged`，无法退订）、`:819-830`（`LiveSessions` 过滤 `!runtime.Reclaimed`）；对照 `MainWindowViewModel.Send.cs:919-930`（`DetachFailedRuntimeAsync`）与 `SessionController.cs:297-305`（仅替换路径调用）。
- 机制：`RegisterRuntime` 与回放阶段位于 `try` 之外，`ReplayTranscriptAsync` 或 `OnSessionStarting` 抛异常会绕过 catch 清理；非替换失败分支只处理 `session/new` 已返回 id 的 leader 关闭与进程租约释放，不调用 `StopAsync` / `DisposeAsync`、不从 `workspace.Sessions` 移除、不解绑 `Rows.CollectionChanged`；失败运行时仍满足 `LiveSessions()` 过滤条件，占用进程上限判断并可能被回收循环当作正常会话处理。
- 影响：失败会话留下错误标签与死运行时，进程 / 句柄可能泄漏，进程额度被虚拟占用，失败路径与正常回收路径行为不一致。
- 修复方向：把 `try` 前移到 `RegisterRuntime` 之前或为注册 / 回放阶段单独包异常清理；失败路径统一复用同一清理函数（解绑事件、解绑 `Rows.CollectionChanged`、`ClearPendingUpdates` + 队列 `Dispose`、释放 leader / 租约、`StopAsync` / `DisposeAsync`、从 `workspace.Sessions` 移除或标记为已终结）；`OnSessionStartFailed` 与 `DetachFailedRuntimeAsync` 合并。
- 验证方式：单测分别让 `StartAsync`、`ReplayTranscriptAsync`、`OnSessionStarting` 抛异常，断言 `workspace.Sessions` 不含该运行时、`Session` 已停止、`Rows.CollectionChanged` 订阅数回到 0、进程句柄关闭；随后新建会话额度正常。

**C-21｜P1｜`CreateAsync` 在 `ConfigureAwait(false)` 后续体写 UI 绑定状态；服务启动非原子且失败不重试｜状态：代码已证实；跨线程异常需运行验证**
- 位置：`ViewModels/SessionController.cs:220`、`:233`、`:240`、`:250`、`:255`、`:260`（首次 `ConfigureAwait(false)` 之后写 `runtime.SessionId`、`LoadingSessionId`，并调用 `host.SetMcpSessionSummary`）；`ViewModels/MainWindowViewModel.Send.cs:843-849`（`SetMcpSessionSummary` 直接写 `McpSessionSummary`，对照 `:852-855` 的 `ApplySessionReadyAsync` 走 `_ui.InvokeAsync`）；`ViewModels/MainWindowViewModel.Probes.cs:1639-1656`（`EnsureServicesStarted` 无锁、先置 `ServicesStarted = true`、失败只记日志且 `ServicesReady.TrySetResult()`）、`ViewModels/MainWindowViewModel.Send.cs:837-841`（`EnsureServicesAsync`）；`ViewModels/MainWindowViewModel.Probes.cs:1466-1477`（`BuildRuntime` 内 `_ui.InvokeAsync(...).GetAwaiter().GetResult()`）。
- 机制：`CreateAsync` 在 220 行起连续以 `ConfigureAwait(false)` 等待，续体落在线程池，期间对绑定对象状态与 VM 属性直接赋值，未封送到 UI 线程。`EnsureServicesStarted` 的检查与置位非原子，并发的首次建会话（多工作区 / 后台会话）可能同时进入；启动失败时 `ServicesStarted` 保持 `true`、`ServicesReady` 仍被标记完成，后续不会重试。若 `workspace.Runtime` 尚未构造，池线程上的 `EnsureServicesAsync` 会经 `BuildRuntime` 以 `GetAwaiter().GetResult()` 同步等待 UI 线程（与 C-10 同族）。
- 影响：跨线程属性赋值可能触发 Avalonia 绑定线程校验异常或 UI 状态不刷新；服务启动失败被当作 ready，后续会话缺少 MCP 工具且无恢复路径；并发首次创建可能重复启动服务。
- 修复方向：`CreateAsync` 从 220 行起恢复 `ConfigureAwait(true)`（仅 SDK 调用内部 `false`，返回后封送 UI 线程），或宿主接口统一声明「经 `_ui` 封送到 UI 线程」；`EnsureServicesStarted` 用 `lock` / `Interlocked` 状态机（未启动 / 启动中 / 已启动），失败复位状态并让 `ServicesReady` 呈失败或可重试；移除池线程对 `_ui.InvokeAsync(...).GetAwaiter().GetResult()` 的同步等待。
- 验证方式：单测（带 UI 线程断言）走 `CreateAsync` 成功与失败路径，断言绑定属性写入均在 UI 线程；并发首次调用 `EnsureServicesStarted` 断言只启动一次；注入服务启动失败后第二次调用可重试；`probe.ps1 shot` 服务初始化场景回归。

**C-22｜P1｜`LoadAsync` 在 leader 归属前先 `session/cancel`；`ClaimLeaderSession` 使用活动工作区的归属存储｜状态：代码已证实；跨窗口行为需运行验证**
- 位置：`ViewModels/SessionController.cs:481-490`（`LoadSessionAsync` → `ApplyLoadCompletedAsync` → `SettleLoadedTurnAsync` → `Task.Run(() => _host.ClaimLeaderSession(runtime))`）、`:506-517`（`SettleLoadedTurnAsync` 发 `CancelAsync`）；对照 `:257-268`（`CreateAsync` 先 `Task.Run(ClaimLeaderSession)` 再 `SettleLoadedTurnAsync`）；`ViewModels/MainWindowViewModel.Agent.cs:933-937`（`var store = _state.LeaderClaims;`）；`ViewModels/MainWindowViewModel.Probes.cs:1024-1031`（每个 `WorkspaceState` 各建一份 `LeaderSessionClaimStore`）。
- 机制：`LoadAsync` 与 `CreateAsync` 的时序相反，先打断遗留回合，再在后台任务里登记归属；若该会话正被另一窗口作为 leader 驱动，新窗口会先发 `session/cancel` 中断对方正在进行的回合再尝试接管。`ClaimLeaderSession` 从 `_state.LeaderClaims` 取 store，而 `runtime.Workspace` 可能是其它工作区（`CreateAsync` 可由 TODO / Superagent 对任意工作区调用，见 `Todo.cs:204`、`Superagent.cs:504`），owner 记录落到活动工作区而非会话所属工作区的归属存储。
- 影响：跨窗口打开同一历史会话时会先打断对方在途回合；跨工作区恢复的后台会话归属登记错位，可能出现两个窗口各自认为拥有属主或关闭时误判可关闭。
- 修复方向：两条载入路径统一顺序，先完成归属仲裁（或至少等待 claim 完成）再决定是否 `SettleLoadedTurnAsync`；`ClaimLeaderSession` 改用 `runtime.Workspace?.LeaderClaims ?? _state.LeaderClaims`，并让 claim 读写在同一同步上下文 / 锁内串行。
- 验证方式：两个真实窗口同时打开同一会话，断言不打断另一窗口在途回合；构造后台工作区历史会话载入，断言 owner 落在该工作区的归属存储；单测以 `runtime.Workspace != _state` 断言 store 选择。

**C-23｜P1｜休眠 / 唤醒：仅释放当前工作区、草稿不校验会话、重载失败后 `Hibernating` 卡死｜状态：代码已证实；内存读数与草稿落点需运行验证**
- 位置：`ViewModels/MainWindowViewModel.cs:1333`（`_hibernating`）、`:1341-1357`（`Hibernate` 只遍历 `_state.Sessions`，`afterMb` 立即读取 `MemoryGuard.PrivateMb`）、`:1361-1368`（`WakeFromHibernation` 在 `await` 后直接写 `InputText`）、`:1374-1385`（`RestoreAfterHibernationAsync` 先 `MarkTranscriptRestored()` 再 `await reloadEarlier()`）；`Services/HibernationService.cs:23-25`（静态 `IsHibernating` / `LastSnapshot`）、`:45-51`（`Enter` 调用异步 `MemoryGuard.RequestFinishCollect()`）、`:55-59`（`Wake`）；`ViewModels/SessionRuntime.cs:689-717`（非 UI 线程投递 `ReleaseTranscriptCore`）。
- 机制：休眠只释放活动工作区的会话行，其它驻留工作区的会话不释放；`afterMb` 在后台 GC 收尾完成前读取，日志与 toast 的「释放后内存」不是实际落点；唤醒在 `await` 重载期间若用户切换会话，返回后仍把 `draft` 写入当前 `InputText`（只判断当前为空）；`MarkTranscriptRestored()` 先于重载，重载失败或抛异常时会话行已释放但标记已复位且不会再次触发重载，同时 `Hibernating = false` 位于 `await` 之后，异常会使 `Hibernate()` 的 `if (Hibernating) return;` 永久拒绝再次休眠；`ReleaseTranscriptForHibernation` 在非 UI 线程投递延迟释放，若晚于唤醒执行会把重载后的行再次清空。
- 影响：唤醒后草稿可能出现在错误会话；重载失败后会话流空白且无法再次休眠 / 唤醒恢复；内存收益读数失真；多工作区驻留内存未释放；静态快照无法表达多工作区 / 多窗口归属。
- 修复方向：明确休眠范围（全部驻留工作区或仅当前工作区），遍历所有驻留工作区会话并分别记录；进入休眠后在 GC 收尾完成回调后再采样「释放后内存」；唤醒按 `snapshot.ActiveSessionId` 定位并校验当前会话；重载成功后再 `MarkTranscriptRestored()`，并用 `try/finally` 复位 `Hibernating`；释放操作统一在 UI 线程同步完成或引入代次防止过期回调整清行；`HibernationService` 状态收敛到实例服务。
- 验证方式：单测「唤醒等待期间切换活动会话」断言草稿不落入其它会话；注入 `reloadEarlier` 抛异常断言 `Hibernating` 复位且可再次唤醒；休眠前后采样真实私有提交差值；多工作区各开会话后休眠断言各工作区行均释放。

**C-24｜P1｜空闲回收定时器无单飞，`ReclaimAsync` 与发送 / 激活存在竞态且未清队列与行｜状态：代码已证实；回收期间交互需运行验证**
- 位置：`ViewModels/MainWindowViewModel.cs:740`（`_scheduler.Create(TimeSpan.FromMinutes(1), () => _ = EnforceSessionCapAsync())`）；`ViewModels/MainWindowViewModel.Agent.cs:781-816`（`EnforceSessionCapAsync` 无单飞，筛选 `!Busy && !Rehydrating` 后 `await ReclaimAsync`）、`:835-850`（`ReclaimAsync` 直接置 `Reclaimed = true; Busy = false`，随后 `CloseLeaderSessionIfOwnedAsync` → `ReleaseLeaderSession` → `StopAsync`，无 `CancelAsync`、无 `ClearPendingUpdates` / 行裁剪）；对照 `:1186-1202`（正常关闭路径会 `ClearPendingUpdates` + `ResetTranscript`）；`Services/Ui/AvaloniaUiScheduler.cs:11-33`（`DispatcherTimer` 回调在 UI 线程）。
- 机制：每分钟的 fire-and-forget 巡检与新建会话前的 `needSlot` 调用可并发进入同一循环，重复回收；候选判定后到 `ReclaimAsync` 之间经过 `await`（含 leader 关闭等待），期间 `SendAsync` 可开始或 `ActivateSession` 触发 `RehydrateSessionAsync`，随后回收无条件 `Busy = false` 并 `StopAsync`，不先取消在途回合。回收只释放进程与租约，队列、待应用更新与行集合（`TrimInactive` 仅在切会话调用）保留。
- 影响：后台会话在途回合被误杀、回收数量超标、激活与回收竞态出现「已回收 / 运行中」状态混用；内存回收目标只完成进程侧，行内存仍占预算。
- 修复方向：`EnforceSessionCapAsync` 加单飞 `SemaphoreSlim`；候选转为回收前原子设置 `Reclaiming` 状态，`SendAsync` / `ActivateSession` 检查同一状态；回收顺序改为有在途时先 `CancelAsync` → 停止进程 → `ClearPendingUpdates` + 队列 `Dispose` → 释放行 / 裁剪窗口 → 释放租约 / leader；状态写入统一经 UI 线程。
- 验证方式：单测并发调用 `EnforceSessionCapAsync` 断言受害者不重复回收；构造「回收等待期间发送 / 激活」断言回合不被误杀或状态一致；回收后断言队列已清、行数下降、私有提交下降（需运行验证）。

**C-25｜P1｜`MemoryGuard` 会话收尾键使用工作区局部 `LocalId`，跨工作区同名互相误清｜状态：代码已证实**
- 位置：`ViewModels/MainWindowViewModel.Agent.cs:898-907`（`NextSessionLocalId` 只扫描单个 `workspace.Sessions`，每个工作区从 `session-1` 起）；`ViewModels/SessionController.cs:169`、`:495`（`CancelFinishCollect(runtime.LocalId)`）、`:961`、`:974`（`RequestFinishCollect(Runtime.LocalId)`）；`Services/MemoryGuard.cs:284`（静态 `Dictionary<string, long> PendingSessions`）、`:469-477`、`:486-490`；同族局部键 `MainWindowViewModel.Agent.cs:843`（`AbortIfSession(victim.LocalId, ...)`）。
- 机制：`MemoryGuard.PendingSessions` 是进程级静态字典，键仅为工作区局部 `LocalId`；两个工作区同时存在 `session-1` 时，一个会话载入失败调用 `CancelFinishCollect("session-1")` 会删掉另一个工作区会话的回放收尾请求，`RequestFinishCollect` 也会覆盖另一会话的代次。`AbortIfSession` 等把 `LocalId` 当作会话唯一标识的调用存在同样的跨工作区碰撞面。
- 影响：回放结束的合并 GC 收尾请求被另一工作区取消或覆盖，内存峰值延后到下次巡检才回收；复核中止可能命中错误会话；诊断归因困难。
- 修复方向：为 `SessionRuntime` 生成进程内唯一标识（GUID 或 `WorkspaceId + LocalId`），`MemoryGuard` 会话键、`AbortIfSession`、审阅 messageId 等跨工作区键统一改用该标识；`LocalId` 明确为工作区局部显示 / 标签用途。
- 验证方式：单测在两个工作区各建 `session-1`，断言其中一方请求收尾 / 取消不影响另一方 `PendingSessions` 条目；复核会话的 `LocalId` 相同而工作区不同时 `AbortIfSession` 只中止目标会话。

**C-26｜P2｜`UiWorkScheduler` 三档队列无界、跨线程逐项投递 Dispatcher、绕过 `IUiDispatcher`｜状态：代码已证实；队列深度需运行验证**
- 位置：`Services/UiWorkScheduler.cs:46`（静态 `Ui`）、`:55-56`（静态可变 `SourceAttributionEnabled`）、`:58`（`Queue<Work>[]`）、`:77-78`（`YieldBelowInputAsync` 直接使用 `Dispatcher.UIThread`）、`:97-100`（非 UI 线程每项 `Dispatcher.UIThread.Post` 一个闭包）、`:102-105`（直接 `Enqueue`，无容量上限）、`:272-276`（取消项出队时才跳过）；对照 `Services/UiDefaults.cs:13`、`Services/Ui/IUiScheduler.cs`。
- 机制：三档队列无容量、无按来源去重、取消项只能等被出队才清；后台多会话流式更新时每次 `Post` 都向 Avalonia Dispatcher 投递一个 `Background` 闭包，再由其执行真正的入队，这些逐项投递不受 8 ms 片预算约束；调度器直接依赖 `Dispatcher.UIThread`，与已有的 `IUiDispatcher` / `IUiScheduler` 抽象并行；静态 `Ui` 与 `SourceAttributionEnabled` 让测试主要覆盖 `RunSliceForTest` 同步路径（`UiWorkSchedulerTests.cs`）。
- 影响：多会话高吞吐下 UI 工作队列与 Dispatcher 待处理回调持续增长，增加长帧与调度延迟；真实 Dispatcher 泵与跨线程投递路径缺少回归保护。
- 修复方向：每档设容量上限或按 `source` 合并并周期性清理已取消项；跨线程 `Post` 经 `IUiDispatcher` 合并为一次唤醒（或单后台入口批量入队）；`YieldBelowInputAsync` 与 `EnsurePump` 走同一抽象；`Ui` 实例由组合根持有；补可控调度器上的跨线程 / 取消 / 背压测试。
- 验证方式：长跑探针在多会话流式输出下采样 `_queues` 深度、Dispatcher 待处理数、长帧归因分布；单测经可控 Dispatcher 模拟慢消费断言队列上限与取消清理。

**C-27｜P2｜fire-and-forget 状态路径：延迟刷新无取消、压缩先推进节流、`SendTextAsync` 恒真、额度回包不校验会话｜状态：代码已证实；失败与切换行为需运行验证**
- 位置：`ViewModels/SessionController.cs:886-905`（`Task.Delay(delay).ContinueWith(...)` 的延迟刷新没有 `CancellationToken` 与会话存活检查）；`ViewModels/SessionRuntime.cs:538-552`（`_lastCompactionTurns = CompactedTurns` 在 `CompactAsync` 之前，异常被吞）；`ViewModels/MainWindowViewModel.Send.cs:78-90`（`SendTextAsync` 对排队 / 拒绝一律返回 `true`）、`:1277-1279`（`_ = automation.OnPrimaryTurnAsync(...)` fire-and-forget）；`ViewModels/MainWindowViewModel.History.cs:25-47`（`RefreshBillingAsync` 的 `Post` 不校验会话是否仍为当前会话）；`ViewModels/MainWindowViewModel.Probes.cs:1466-1477`、`ViewModels/MainWindowViewModel.Todo.cs:157-181`（已有 C-10 覆盖的同步等待，不重复计条）。
- 机制：会话关闭 / 回收后延迟刷新仍会 `_ui.Post` 并访问捕获的 `Runtime`，没有取消路径；压缩请求失败被静默吞掉后 `_lastCompactionTurns` 已推进，同一摘要不再重试；`SendTextAsync` 无法区分「已发送」与「排队 / 拒绝 / 未发送」，自动化与 TODO 调用方把拒绝当成功；额度回包在切换会话后仍写入全局 `QuotaText`；`automation.OnPrimaryTurnAsync` 无异常观察与退出等待。
- 影响：关闭竞态下操作已释放运行时；agent 侧压缩机会长期丢失；自动化状态不可见；额度显示被旧会话回包污染；退出时未完成任务可能悬空。
- 修复方向：延迟刷新保存每控制器 CTS，在会话关闭 / `Dispose` 时取消并校验运行时状态；压缩成功后再推进 `_lastCompactionTurns`，失败按退避重试并记录日志；`SendAsync` 返回实际派发结果枚举（已发送 / 已排队 / 已拒绝）供 `SendTextAsync` 透传；`RefreshBillingAsync` 在 `Post` 内校验对应会话仍是当前活动会话；`OnPrimaryTurnAsync` 接入任务跟踪与异常日志。
- 验证方式：单测关闭会话后推进虚拟时间断言无延迟刷新回调；注入 `CompactAsync` 失败断言下次仍会尝试；自动化调用在图片超预算被拒时断言不标记为已发送；切换会话后旧会话额度回包不覆盖 `QuotaText`。

**C-28｜P2｜`WorkspaceRuntime` 构造任务未链接关闭令牌；`ReadOnUiAsync` 的 `post` 异常未收口｜状态：代码已证实；关闭时序需运行验证**
- 位置：`Services/WorkspaceRuntime.cs:162-174`（构造器 `_ = Task.Run(async () => ... TurnHistory.CheckGitWorkspaceAsync ... options.Post(...))`，未使用 `_shutdown.Token`，未保存任务句柄）、`:311-329`（`DisposeAsync` 只 `_shutdown.Cancel()`，未 `Dispose()`）、`:364-381`（`ReadOnUiAsync` 中 `post(() => ...)` 位于 `try` 之外，`byRequest` / `byShutdown` 取消注册在 `ContinueWith` 中释放）。
- 机制：`DisposeAsync` 取消 `_shutdown` 后，构造器的 Git 检查任务仍可能继续运行并向已关闭的运行时 / VM 投递 `options.Post`；`ReadOnUiAsync` 的 `post(...)` 若同步抛异常（Dispatcher 已停或投递失败），异常直接抛给调用方而 `tcs` 永不结算，等待方悬挂；`_shutdown` 的 `CancellationTokenSource` 未释放。
- 影响：窗口 / 工作区关闭阶段可能出现对已销毁运行时的异步回调与未观察异常；等待中的快照读取可能悬挂，CTS 与取消注册残留。
- 修复方向：构造器任务接收 `_shutdown.Token` 并由 `DisposeAsync` 取消 / 等待；`ReadOnUiAsync` 把 `post(...)` 包入 `try/catch` 并 `TrySetException` / `TrySetCanceled`；`DisposeAsync` 中 `_shutdown.Dispose()`；取消注册移至任务完成后的 `finally`。
- 验证方式：单测在 `DisposeAsync` 后断言构造任务已结束且无 `Post` 回调；注入 `post` 抛异常断言 `ReadOnUiAsync` 返回 faulted / canceled 而非悬挂；连续创建 / 释放工作区运行时 CTS 计数稳定。

### 4.4 终端与 PTY（T）

**T-01｜P1｜`PtyOutputFanout` 每读端无界队列，慢读端内存持续增长｜状态：已修复（B2-4，2026-12-19）**
- 位置（评审基线）：`desktop/Coax.Desktop/Services/PtyOutputFanout.cs:265`（`new BlockingCollection<byte[]>(new ConcurrentQueue<byte[]>())`）、`:155`（泵线程在 `lock` 内对 `_reader` 调用 `Enqueue(payload)`）。当前实现见实施行。
- 补充（评审基线）：`FanoutStream.Enqueue`（`:268-275`）吞 `InvalidOperationException`；`Complete()`（`:277-285`）只 `CompleteAdding()`，残留块等读端取完；`ReadCore`（`:298-323`）用 `TryTake(..., Timeout.Infinite)`；`Dispose`（`:334-338`）只 `Complete()`，不释放集合；`Attach`（`:85-101`）先 `_reader?.Complete()` 再新建，不校验旧读端释放；`Detach`（`:104-110`）只 `Complete()` + 置 null，不排空残留块。
- 机制：日志本身有 2M 软裁剪 / 8M 硬裁剪，但每个 `FanoutStream` 的队列无容量上限；`PtyHostServer.PumpToPipe` 阻塞于管道写（客户端未读）或控件读循环变慢时，读端队列无限增长。
- 影响：`yes`、大构建日志、大文件 `Get-Content` 等持续高吞吐输出下，桌面端或 PTY 宿主私有内存线性增长，最终 OOM 或严重 GC 抖动。
- 修复方向：有界通道（按块或字节容量）；溢出明确策略——对 PTY 泵背压，或丢弃最旧块并注入「输出已截断」标记；`Attach` / `Detach` 时校验并释放读端。
- 验证方式：单测慢读端 + 10 MB 输出断言队列上限与截断标记；`probe.ps1 shot terminal-soak` 或长跑探针观测私有内存稳定。
- 实施（B2-4 / B2-B，2026-12-19）：`FanoutStream` 有界化，新增 `MaxQueuedBytes = 4 MiB`、`MaxQueuedChunks = 4096`、`MaxChunkBytes = 64 KiB`（`desktop/Coax.Desktop/Services/PtyOutputFanout.cs:27-33`）与 `Volatile` / `Interlocked` 字节 / 块计数；`PushCore` 把超大 payload 按 `MaxChunkBytes` 切块（`:173-187`）；`Enqueue`（`:317-338`）在超限时循环 `TryTake` 丢最旧块到水位以下并 `RecordDrop`（`:340-352`，累计 `DroppedBytes` / `DroppedChunks` 与静态 `TotalConsumerDroppedBytes` / `TotalConsumerDroppedChunks`，`:67-69`），置 `_pendingTruncation`；`ReadCore` 取块前经 `TryTakeTruncationMarker`（`:390-450`）插入一次 VT 安全标记 `"\r\n\u001b[0m[coax: 输出已截断 {bytes} 字节]\r\n"`，静态 `TotalTruncationMarkers` 计数；`Enqueue` 留在 `lock (_gate)` 内，丢最旧不阻塞泵线程；`Attach`（`:97-116`）先 `Complete()` + `Dispose()` 旧读端再新建；`Detach`（`:119-126`）只 `Complete()` + 置 null，保留既有契约「已入队数据仍可读完、再读为 EOF」，残留块由持有方 `Dispose` 释放；`FanoutStream.Dispose`（`:462-471`）`Complete()` + `ReleaseQueued()` + `_chunks.Dispose()`。语义边界：丢最旧只影响实时读端，`Journal`（2 MiB 软裁剪 / 8 MiB 硬裁剪）仍完整但自身也会裁剪，截断标记不覆盖日志裁剪。证据：`desktop/Coax.Desktop.Tests/PtyOutputFanoutTests.cs`（既有 4 用例 + `Slow_Reader_10MB_Output_Bounded_And_Marked`、`Attach_Disposes_Previous_Reader`、`Detach_Releases_Queued_Chunks`）；`probe.ps1 shot terminal-soak`（fast）读数见 §7 第 2 条。

**T-02｜P1｜`TerminalHost.SendAsync` 持锁同步阻塞写，阻塞 `Resize` / `Stop` / `Dispose`｜状态：已修复（B2-4，2026-12-19）；真实终端粘贴大文本 UI 帧需运行验证**
- 位置（评审基线）：`desktop/Coax.Desktop/Services/TerminalHost.cs:269-284`（`lock (_gate)` 内 `input.Write` + `input.Flush`，返回 `Task.CompletedTask`）、`:288-303`（`Resize` 同锁，`:296-301` 在锁内调 `ConPtyApi.Resize`）、`:374-387`（`Stop` 锁在 `:377`）、`:553-570`（`Dispose` 锁在 `:555`）；`ViewModels/TerminalViewModel.cs:841-859`（`SendRaw`；`:847-857` 控件模式直写 `session.WriterStream`，`:858` 回落 `_ = _host.SendAsync(text)`）；`Services/PtySession.cs:51`（`WriterStream => _host.InputStream`）；`Services/PtyHostServer.cs:302`（服务端读线程 `_ = hosted.Host.SendAsync(...)`，当前 `:307`）。当前实现见实施行。
- 补充（评审基线）：控件模式经 `PtySession.WriterStream` → `TerminalHost.InputStream`（`:66-70`，`FileStream` 以 `isAsync: false` 创建于 `:222`）绕过 `SendAsync`；只改 `SendAsync` 不覆盖控件模式输入。
- 约束（复核订正）：`CreatePipe` 返回同步管道句柄，`FileStream(..., isAsync: true)` 实测抛 `ArgumentException: Handle does not support asynchronous operations`，故 `Input` 保留 `isAsync: false`（`TerminalHost.cs:240-248`），异步写循环在线程池上执行阻塞写但不占调用线程、不持锁；复核报告建议的 `isAsync: true` 不可行。
- 机制：子进程暂停读取 stdin 使输入管道写满时，`Write` 无限等待，调用线程被卡住，同时 `Resize`、`Stop`、`Dispose` 被同一把锁阻塞；`SendAsync` 并不真正异步。
- 影响：大段粘贴或挂起子进程可冻结 UI 线程、无法停止终端或调整尺寸。
- 修复方向：输入写改为独立有界队列 + 异步写循环（带取消令牌）；锁只保护状态，不跨越 I/O；`Stop` / `Dispose` 先取消写循环并关闭句柄。
- 验证方式：单测子进程不读 stdin 时写入大量文本，断言调用立即返回、`Resize` / `Stop` 不被阻塞；真实终端粘贴大文本观测 UI 帧（需运行验证）。
- 实施（B2-4 / B2-B，2026-12-19）：`TerminalHost.Session` 新增有界输入队列 `Writes = Channel.CreateBounded<byte[]>(256)`（`InputQueueChunks = 256`、`InputChunkBytes = 4096`，合计 ≤ 1 MiB）、`WriteCts`、`InputDroppedBytes` / `InputDroppedChunks` 与 `StartWriteLoop` / `CancelWrites`（`desktop/Coax.Desktop/Services/TerminalHost.cs:57-61`、`:768-801`）；`SendAsync`（`:360-374`）锁内只取存活的 `_session`，`EnqueueInput`（`:376-405`）分块非阻塞 `TryWrite`，队列满时循环 `TryRead` 丢最旧块并写 `LastWriteError = "输入队列已满：丢弃最旧 N 字节"`，立即返回 `Task.CompletedTask`；`WriteLoopAsync`（`:407-427`）以 `WaitToReadAsync` + `WriteAsync` / `FlushAsync(ct)` 写管道，异常分类写入 `LastWriteError`，`Stop` / `Dispose` 复位 `LastWriteError`；`InputStream`（`:79-82`）返回同一写队列的 `InputQueueStream` 适配器（`:430-465`），控件模式经 `PtySession.WriterStream` 直写该适配器即入同一队列，`SendAsync` 与控件模式均覆盖；`Resize`（`:467-491`）锁内只取 `hpc` / `gen` 快照，`ConPtyApi.Resize` 移到锁外；`Stop`（`:561-577`）与 `Dispose`（`:742-762`）锁内只翻状态，锁外先 `CancelWrites()` 再 `TerminateProcess`，`Dispose` 最后 `CloseHandles()`。证据：`desktop/Coax.Desktop.Tests/TerminalHostInputTests.cs`（`SendAsync_Returns_Immediately_When_Child_Ignores_Stdin`，真实 ConPTY 下 `cmd.exe /d /c ping -n 30 127.0.0.1 >nul` 写 8 MiB 调用 ≤ 100 ms 返回、`LastWriteError` 可见、`Resize` / `Stop` / `Dispose` 各 ≤ 200 ms）；真实终端粘贴大文本 UI 帧仍待运行验证。

**T-03｜P2｜ConPTY 启动失败路径泄漏 `hpc` / `inWrite` / `outRead` 句柄｜状态：已修复（B2-4，2026-12-19）；真实 conhost 句柄计数需运行验证**
- 位置（评审基线）：`TerminalHost.cs:162-170`（`CreatePseudoConsole` 失败仅关 `inWrite` / `outRead`；成功创建 `hpc` 后）、`:179-185`（`InitializeProcThreadAttributeList` / `UpdateProcThreadAttribute` 失败直接抛）、`:201-203`（`CreateProcessW` 失败直接抛）。当前实现见实施行。
- 补充（评审基线）：`inRead` / `outWrite` 已在 `:164-165` 无条件关闭；`attrList` / `envPtr` 由两层 `finally`（`:209-217`）释放；`Session` 赋值（`:220-227`）后的 `FileStream` 构造与 `ConPtyApi.Reparent`（`:233-236`）抛异常时同样泄漏 `hpc` / `hProcess` / 两端句柄，回滚块需覆盖到 `Session` 赋值完成。
- 机制：`attrList` 由 `finally` 释放；`hpc`、`inWrite`、`outRead` 只在正常路径交给 `Session`，中间抛异常时没有统一回滚。
- 影响：反复启动失败累积内核句柄与 conhost 资源，最终无法新建终端。
- 修复方向：`StartCore` 用统一失败回滚块，任何抛出点关闭 `hpc`（`ClosePseudoConsole`）与两对管道句柄。
- 验证方式：单测构造非法 cwd / 命令触发启动失败 100 次，句柄计数（`GetProcessHandleCount`）不增长。
- 实施（B2-4 / B2-B，2026-12-19）：`StartCore`（`desktop/Coax.Desktop/Services/TerminalHost.cs:139-335`）用最外层 `try { … } catch { Rollback(); throw; }` 包住管道、伪控制台、属性表、`CreateProcessW`、`FileStream` 构造、`Session` 赋值与 `Reparent` 全段；`inRead` / `outWrite` 在 `CreatePseudoConsole` 后立即关闭并置零（`:181-186`）；回滚对 `session` 已赋值（含 `Reparent` 失败）走 `CancelWrites()` + `CloseHandles()`（`:304-313`），其余关闭 `input` / `output`、`hpc`（`ConPtyApi.Close`）、`hProcess`（`TerminateProcess` + `CloseHandle`）、`inWrite` / `outRead` / `hThread`（`:314-332`），`SafeFileHandle` 在 `FileStream` 构造失败时显式 `Dispose`（`:243-262`）；新增测试缝 `StartStageHookForTest`（`:136-137`，阶段 `"attr"` / `"process"` / `"session"` / `"reparent"`，`:200`、`:223`、`:280`、`:286`）。证据：`desktop/Coax.Desktop.Tests/TerminalHostInputTests.cs`（`Start_Failure_100_Times_Does_Not_Leak_Handles`，50 次非法 cwd + 50 次非法 shellPath，`GetProcessHandleCount` 增量 ≤ 4；`Start_Failure_After_Process_Created_Rolls_Back`，Theory 4 阶段，断言 `ChildPid > 0` 且 1500 ms 内退出）。

**T-04｜P2｜回放净化器过宽剔除、重复调用；`StringEscape` 状态无前态；`ResetJournal` 未重置解码器｜状态：代码已证实**
- 位置：`desktop/Coax.Desktop/Services/TerminalReplaySanitizer.cs:110-130`（`case 'q'`、`case 'u'`、`case 'S'` 等终结字节一律删除）；`PtyHostServer.cs:238` 与 `TerminalSessionRegistry.cs:74` 对同一段日志各调用一次 `Clean`；`PtyOutputFanout.cs:203-209`（`VtState.StringEscape` 固定回到 `Osc`，不区分来自 OSC 还是 DCS）；`:160-168`（`ResetJournal` 清 `_journal` 与 `_state`，未重置 `_decoder`）。
- 机制：`IsCsiQuery` 的 `q` 分支不区分 DECSCUSR（`CSI Ps SP q`）与查询，`u` 不区分 kitty 键盘协议设置；`StringEscape` 丢失进入前状态；`ResetJournal` 后旧进程残留的半 UTF-8 字节参与新进程首段解码。
- 影响：重启 / 重连后终端外观与输入协议与实时状态不一致；日志断点与解码边界出现乱码首字符；重复净化增加启动耗时。
- 修复方向：细化 `IsCsiQuery`；只在一处净化；`StringEscape` 记录前态；`ResetJournal` 同步重置 `_decoder`。
- 验证方式：单测 DECSCUSR 序列保留、DCS 中 ESC 后接非 `\` 正确恢复、`ResetJournal` 后首段半字符丢弃；日志断点回放无乱码。

**T-05｜P2｜PTY 客户端读路径无超时、`KillAsync` 不等待、退出事件依赖反射｜状态：代码已证实；AOT 运行时表现需验证**
- 位置：`desktop/Coax.Desktop/Services/PtyHostClient.cs:112-143`（仅 `pipe.Connect` 带超时，`ReadLine` 可无限阻塞且 `StringBuilder` 无上限）、`:234-248`（`Attach` 的多次 `ReadLine` / `ReadExact` 无超时）；`TerminalHostPtyConnection.cs:61-68`（`KillAsync` 内部 `Task.Run` 后返回 `Task.CompletedTask`）、`:82-85`（反射非公开构造器构造 `PtyExitedEventArgs`）。
- 机制：PTY 宿主卡死或响应不完整时调用线程无限等待；`KillAsync` 调用方无法等待真正结束；AOT 裁剪或第三方库升级后反射构造器可能不可用，`Exited` 永不上报。
- 影响：终端无法启动 / 切换 / 释放，会话表与 UI 无法感知进程退出。
- 修复方向：读路径加取消令牌超时（如 5 秒）与单行长度上限，超时视为管道故障并重启宿主；`KillAsync` 返回实际等待与终止的任务；退出事件改用公开事件或裁剪安全回调，反射作兜底并记录一次性诊断。
- 验证方式：单测管道半开时控制命令在超时内失败；`KillAsync` 等待后可验证进程已退出；AOT 产物跑终端场景验证 `Exited` 上报（需运行验证）。

**T-06｜P2｜终端渲染双轨并存，安全与回放逻辑分裂｜状态：代码已证实**
- 位置：`ViewModels/TerminalViewModel.cs:390-391`（`ControlRendering = Environment.GetEnvironmentVariable("COAX_TERMINAL_LEGACY") != "1"`）；旧路径 `VtTerminal.cs` 自实现 OSC 52 / OSC 8 / 颜色 / 查询应答；新路径依赖 Iciclecreek / XTerm 控件；`Views/LegacyTerminalPanel.axaml.cs:60-61`（`_hoverLink` 注释「Ctrl+悬停命中的链接（OSC 8）；只有 http/https 会真的打开」）与 `TerminalViewModel.cs:525`（旧路径 `ClipboardWrite` 直写剪贴板）。
- 机制：终端的解析、剪贴板、链接、回放策略分散在两条渲染路径中，修复容易只覆盖一条。
- 影响：安全与行为不一致（如 S-10 只落在旧路径），测试与验收需要双份覆盖。
- 修复方向：把与渲染无关的能力边界抽成策略层供两路共用；明确旧路径退役条件与时间点。
- 验证方式：同一 OSC 序列在两条路径上行为一致的单测 / 探针；记录旧路径使用面决定退役。
- 实施（B1-3，2026-12-19，部分）：OSC 52 / OSC 8 策略收敛到共享 `Services/TerminalOscPolicy.cs`（旧路径 `VtTerminal` / `TerminalViewModel` 与默认控件路径 `TerminalPanel` / `LegacyTerminalPanel` 的 `OpenLink` 共用同一白名单与工作区文件引用解析）；两条渲染路径仍并存，退役 / 合并归后续批次。

### 4.5 持久化（P）

**P-01｜P0｜`SharedConfig` 非原子、无锁，损坏回空后覆盖磁盘｜状态：代码已证实；掉电窗口需运行验证｜实施：已修复（B0-2，2026-12-18；`Agents` 只读缓存已由 B1-C（B1-4，2026-12-19）收口）**
- 位置：`desktop/Coax.Desktop/Services/SharedConfig.cs:29-44`（解析 35、`catch` 36）、`:147-157`（`File.WriteAllText(FilePath, Root.ToJsonString(WriteOptions))` 无锁无临时文件，155）；`Services/AtomicFile.cs:91-104`（`TryQuarantine`）。
- 机制：`~/.chatacp/agents.json` 等由 Coax 与 ChatACP / 其他进程共享；并发写入可产生半截 JSON；`Load` 遇到损坏（包括另一进程正在写）时静默回空对象，合法 JSON 但非对象（`JsonNode.Parse(...) as JsonObject ?? new JsonObject()`，35）同样静默回空，随后任何 `Set` / `Save` 用空根覆盖磁盘；`Save` 先 `File.Copy(FilePath, FilePath + ".bak", overwrite: true)`（151-154），损坏后下一次保存会把 `.bak` 也覆盖成空根；`TryQuarantine`（91-104）用秒级时间戳 + `File.Move(overwrite: false)`，同秒第二次隔离抛异常返回 null；`Agents` 每次访问都重新 `Load`（无缓存）。`SharedConfig` 是长生命周期「读一次 → 内存 `Set` → `Save`」对象（`MainWindowViewModel.cs:348/351`、`SuperagentPolicy.cs:36-55`、`TodoPolicy.cs:64-89`、`ValidationSettings.cs:46`、`TerminalSettings.cs:238/307`），只加锁不能修「基于旧根整树覆盖」；另有直接改 `Root` 的旁路（`MainWindowViewModel.Settings.cs:189-216` `SaveAgentConfig`、`:252-266` `DeleteAgentConfig`）。
- 影响：模型 / provider / 自动化 / todoAutopilot 等配置丢失，且覆盖后无法恢复；高频读路径持续磁盘 IO。
- 修复方向：`Save` 进入 `AtomicFile.Acquire` 锁并用 `AtomicFile.WriteAllText`（补 `Flush(true)`）；`Load` 区分不存在与损坏，损坏时 `TryQuarantine` 并拒绝覆盖 / 暴露错误；`Save` 锁内重读磁盘根 + 重放本次 `Set` / `Remove` / `Update` 操作 + 原子替换；备份移到锁内、隔离判定之后；直接改 `Root` 的旁路先改成 `Set` / 操作记录；`Agents` 只读缓存移出 P-01（归 B1-4，缓存会改变外部进程改配置后的可见性，影响 `AgentCatalog.cs:48`、`UiActionRouter.cs:44/46`、`ReloadAgents`、`AgentsHash` / `Revision` 探针）。
- 验证方式：单测（`CHATACP_HOME` 隔离 + `xunit.runner.json` 串行范式，见 `SuperagentPolicyTests`）覆盖缺失创建、损坏 / 非对象隔离并拒绝覆盖、两实例合并、`.bak` 不被空根覆盖、`Revision` 自增、隔离失败仍拒绝写盘；`AtomicFile` 单测覆盖写后完整无临时残留、同秒两次 `TryQuarantine`、`Acquire` 超时、`AfterWriteForTest` 只触发一次；`config.read` 工具回归（脱敏不变）；并发读写基准（需运行验证）。
- 实施（B0-2，2026-12-18）：`AtomicFile.WriteAllText` 改为 `FileStream` + `Flush(flushToDisk: true)` 后原子换名（保留 `AfterWriteForTest` 与失败清理），`TryQuarantine` 目标名加毫秒与 GUID；`SharedConfig` 记录 `Set` / `Remove` / `Update` 操作序列，`Load` 区分缺失 / 损坏（解析失败、非对象、读取失败）并 `TryQuarantine`（失败时 `QuarantinedPath=null` 仍拒绝写盘），`Save` 返回 bool，损坏实例直接拒绝，锁内重读磁盘根（损坏先隔离、隔离失败拒绝写盘）→ 重放操作 → `.bak` 备份 → 原子写回 → `Revision` 自增；新增 `LastSaveError` / `SaveFailureText`，`Save` 失败原因（损坏已隔离 / 隔离失败 / 读取失败 / 锁超时 / 写入失败）由调用点转为用户可见提示：`SaveAgentConfig` / `DeleteAgentConfig` 的 `AgentConfigStatus` 改为按结果提示「配置未写盘：…」，`Settings` / `Overlays` / `ComputerUse` / `Superagent` / `Composer` / `AutomationPanel` / `TodoPage` / `HostToolBridge` 的保存调用点均按返回值分支记录日志或失败，不再静默忽略；`TodoPolicy.Save`、`SaveAgentConfig`、`DeleteAgentConfig` 改用 `Set` / `Remove` / `Update`。证据：`desktop/Coax.Desktop.Tests/SharedConfigTests.cs`（`Missing_File_Loads_Empty_And_Save_Creates`、`Corrupt_Json_Is_Quarantined_And_Save_Refuses_To_Overwrite`、`NonObject_Json_Is_Treated_As_Corrupt`、`Unreadable_Or_Unquarantinable_File_Refuses_Overwrite`、`Two_Instances_Saving_Different_Keys_Are_Merged`、`Update_Replays_Against_Latest_Disk_Root`、`Remove_Is_Replayed_And_Bak_Keeps_Previous_File`、`Lock_Timeout_Reports_Failure_And_Keeps_Disk_Untouched`、`Corrupt_Disk_At_Save_Time_Is_Quarantined_Before_Write`、`Corrupt_Disk_At_Save_Time_With_Failed_Quarantine_Refuses_Write`）、`desktop/Coax.Desktop.Tests/AtomicFileTests.cs`（`WriteAllText_Replaces_Without_Leaving_Temp_Files`、`AfterWriteForTest_Fires_Only_Once`、`TryQuarantine_Twice_In_Same_Second_Uses_Unique_Names`、`Acquire_Times_Out_While_Lock_Held_And_Recovers_After_Release`）；`SuperagentPolicyTests` / `config.read` 回归随 desktop 全量（792 例）通过。B1-C（B1-4，2026-12-19）`Agents` 只读缓存：`SharedConfig` 新增按 `(Home, Path, exists, Length, LastWriteTimeUtc, Revision)` 命中的进程内缓存（`AgentsCacheEnabledForTest` 测试开关），`AgentsReadOnly` 返回同根 `ReadOnlyConfig`（不克隆，供只读调用点），`Agents` 返回 `DeepClone()`（写入方仍拿独立实例）；`Save` 成功、`ReloadAgents`、`Home` 变化与文件 mtime / length 变化均失效，`Save` 失败不改缓存；`AgentsHash` 复用缓存字节，`ProbeAgentsHash` 仍从磁盘计算（`ComputeAgentsHashFromDisk`）；只读调用点已切换到 `AgentsReadOnly`（`AgentCatalog` / `CoaxFonts` / `CompactionDigest` / `VpnPanelViewModel` / `WebSearch` / `SuperagentDispatchQueue` / `VpnService` / `ViewImageService` / `ValidationSettings` / `TodoPolicy` / `UiActionRouter` / `SuperagentPolicy` / `ShellTheme`）。证据：`SharedConfigTests.cs` 新增 `AgentsReadOnly_Caches_Root_And_Sees_External_Changes`、`Agents_Returns_Independent_Clone_And_Save_Invalidates_Cache`、`Agents_Invalidate_Cache_Forces_Reload_Even_Same_Length`、`Agents_Hash_Matches_Disk_And_CacheDisabled_Path`、`Agents_SaveFailure_Does_Not_Change_Cache`。

**P-02｜P1｜持久化策略多套并存，原子性与损坏处理不一致｜状态：代码已证实；掉电 / 崩溃场景仍需运行验证｜实施：已修复（B1-C，B1-4，2026-12-19）｜证据：`B1cPersistenceTests.cs`、`AtomicFileTests.cs`**
- 位置（评审基线事实订正）：`Services/AtomicFile.cs:17-42`（B0-2 已改为 GUID 临时文件 + `Flush(true)` + 换名重试）、`:44-66`（`MoveWithRetry` 同步 `Thread.Sleep` 退避）、`:148-184`（B1-C `Acquire` 轮询锁并补持有者信息；评审基线为 `:68-111`）；`Services/LayoutStore.cs:147-181`（固定 `.tmp`、`catch {}` 吞异常、`WasCorrupt=true` 后本次运行永不写回，B1-C 改走 `PersistStore`）；`Services/SessionArchiveStore.cs:32-55`（无锁读改写，B1-C 改走 `PersistStore.Mutate`）；`Services/Superagent/SuperagentStore.cs:105-125`（无锁读、损坏时 `TryQuarantine` 同一路径并返回空，B1-C 同锁读改写 + 隔离一次）；`Services/TerminalRestoreStore.cs:131-133`（固定 `.tmp`，B1-C 改走 `PersistStore`）；对照 `TodoStore` / `MemoryStore` 走锁 + rev 重试。当前落点：`Services/Persistence/PersistStore.cs:7-146`（`Load` 三态 / `Mutate` / `Replace` / `ParseJsonObject` / `GetJsonRev` / `SerializeJson`）。
- 机制：五套策略在锁、临时文件命名、fsync、损坏隔离与重建上各不相同；固定 `.tmp` 并发写会互相覆盖；`WasCorrupt` 使布局损坏后本进程永久不持久化且无提示；`Endpoint` 锁轮询可能放大延迟。
- 影响：并发保存丢归档 / 丢回合历史；崩溃后 JSON 可能丢失最新写入或留下半截；布局损坏后用户调整不再保存。
- 修复方向：统一 `PersistStore` 抽象（GUID 临时文件 → `Flush(true)` → 原子替换 → 目录 fsync（可选）→ 跨进程锁 + rev → 损坏隔离与重建）；`LayoutStore` 使用统一实现且损坏隔离后允许重建；`SessionArchiveStore` / `SuperagentStore` 读改写加锁并校验 rev；去掉 `catch {}` 静默。
- 验证方式：故障注入（写临时文件后模拟崩溃）目标文件保持旧完整内容；并发保存 50 轮无丢失；固定 `.tmp` 冲突用例改为 GUID 后通过。
- 实施（B1-C，B1-4，2026-12-19）：`Services/AtomicFile.cs` 补 `WriteAllBytes` / `Write(path, Stream)` 重载与 `WriteAllTextAsync` / `WriteAllBytesAsync`（异步 `MoveWithRetryAsync`；同步 `MoveWithRetry` 保留），`Acquire` 锁文件写入持有者信息（pid / 进程名 / 时间，超时文案附持有者，`FileShare.Read` 锁文件经 `FileShare.ReadWrite` 读回）；新增 `Services/Persistence/PersistStore.cs`（`PersistLoadStatus { Missing, Ok, Corrupt }`、`Load<T>` 损坏先 `TryQuarantine` + 日志 + 重建默认、`Mutate` 锁内重读 + `__rev` 冲突重试（默认 3 次）+ 原子写 + 写后回读校验、`Replace`、`ParseJsonObject` / `GetJsonRev` / `SerializeJson`）；`LayoutStore`（`Rev`、`WasCorrupt` 降级为内部诊断且无外部读者、损坏隔离后允许重建写回、`Save` 失败由 `MainWindow.LayoutPersistence.cs:180-185` 记 `[layout] 保存失败：…`）；`SessionArchiveStore`（`Mutate`、`__rev`、桶键归一 `LayoutStore.WorkspaceKey` 并双读旧原始 cwd、写时移除旧键）；`TerminalRestoreStore`（`Load` / `Mutate`、`Rev`、`MaxLines = 200` / `MaxBytesPerTab = 64 KiB` 保持）；`SuperagentStore`（`SaveTurns` / `SaveSession` / `MarkNotified` 在同一页内 `Gate` 内读改写、文件内 `__rev`、`QuarantineOnce` 隔离一次、快照 `IsCorrupt`；保留页内锁语义，未套 `PersistStore` 泛型）。证据：`B1cPersistenceTests.cs`（`AtomicFile_Bytes_Stream_And_Async_Overloads_Leave_No_Temp`、`AtomicFile_MoveFailure_Keeps_Old_Content_And_Removes_Temp`、`Acquire_Records_Holder_Info_And_Timeout_Message_Names_Lock`、`PersistStore_Load_Reports_Three_States_And_Quarantines_Corrupt`、`PersistStore_Mutate_Quarantines_Corrupt_And_Rebuilds`、`PersistStore_Mutate_Retries_On_Rev_Conflict_And_Merges`、`PersistStore_Mutate_WriteFailure_Throws_And_Keeps_Old_Content`、`PersistStore_Concurrent_Mutate_Merges_All_Changes`、`LayoutStore_Corrupt_Is_Quarantined_Then_Rebuilt_By_Save`、`LayoutStore_WorkspaceKey_Normalizes_Path_Bookkeeping`、`SessionArchive_Corrupt_Is_Quarantined_And_Write_Rebuilds`、`SessionArchive_Reads_Legacy_Raw_Cwd_Bucket_And_Migrates_On_Write`、`SessionArchive_Concurrent_Add_And_Remove_Do_Not_Lose_Sessions`、`TerminalRestore_Concurrent_Save_Preserves_All_Workspaces_And_No_Fixed_Tmp`、`TerminalRestore_Corrupt_Is_Quarantined_And_Rebuilt_With_Caps`、`SuperagentStore_Quarantine_Once_And_State_Rebuild`、`SuperagentStore_Concurrent_Saves_Keep_File_Valid_And_Rev_Increments`、`SuperagentStore_SaveTurns_Preserves_Compactions_And_AgentSession`）；既有 `AtomicFileTests` 保持绿。复审整改（b1c-fix-2，2026-12-19）：P1-1 `MainWindowViewModel.History.cs:218-235` 新增 `TryPersistArchivedSessions`，`UnarchiveSession`（`:162-169`）与 `ArchiveSessions`（`:205-212`）捕获 `PersistStore.Mutate` 抛出的锁超时 / rev 冲突 / 写盘异常，回滚 `_archivedSessions` 本次改动并 `AddLog` + `ShowToast`（`ArchiveAllSessions` 在 `added == 0` 时提前返回）；证据：`B1cPersistenceTests.cs` 新增 `Archive_Persist_Success_Writes_And_Marks_Ok`、`Archive_Persist_Failure_Rolls_Back_Added_And_Removed_Ids`。

**P-03｜P1｜server 写管线直接覆盖目标文件，非原子｜状态：代码已证实；崩溃窗口仍需运行验证｜实施：已修复（B1-C，B1-4，2026-12-19）｜证据：`WritePipelineTests.cs`、`TextCodecTests.cs`**
- 位置（评审基线）：`server/ChatACP.WorkerServer.Core/Workers/WritePipeline.cs:136-166`（原 `:137` 读原字节 → `:139` `EncodeLike` → `:142` `File.WriteAllBytes` 覆盖 → `:155` / `:163` 回读 `SequenceEqual`）；server Core 原无共享原子写实现，现有临时文件写法分散在 `AgentsConfig.cs:383-387`、`ServerConfig.cs:172`、`DshHistoryMutations.cs:82`、`GrokSessionDisk.Mutations.cs:41`、`DshSessionDisk.cs:291`（收敛不在 P-03 验收范围）。B1-C 新增 `server/ChatACP.WorkerServer.Core/Fs/AtomicFile.cs:10-63`。
- 机制：写入直接覆盖目标，进程崩溃或断电时可能留下半截文件；编码检测与回读校验对大文件全量 `ReadAllBytes` 两次，增加峰值内存与 IO。
- 影响：用户源文件在崩溃窗口内可能不完整；大文件写入内存峰值。
- 修复方向：同目录临时文件 + 原子替换（保留编码规则）；大文件编码检测只读头尾采样或限制读取上限；写后校验改为哈希 / 长度抽样。
- 验证方式：单测写入中断（注入异常）后目标保持旧内容；大文件内存峰值对比；编码保留回归。
- 实施（B1-C，B1-4，2026-12-19）：Core 新增 `Fs/AtomicFile.cs`（`WriteAllBytes` / `WriteAllText`，同目录 GUID 临时文件 + `FileStream` + `Flush(flushToDisk: true)` + 换名重试 7 档，失败清理临时文件，保留 `AfterWriteForTest` / `BeforeMoveAttemptForTest` 内部钩子）；`WritePipeline.WriteAsync` 写盘段改 `Fs.AtomicFile.WriteAllBytes`、父目录创建 `catch` 补日志；`TextCodec` 新增采样 API（`EncodeSampleBytes = 64 KiB`、`FileSample`、`ReadSample`、`EncodeLike(text, FileSample, ...)` 与部分 UTF-8 边界裁剪），保留原 span 重载；回读校验 ≤ 8 MiB 精确比较，> 8 MiB 改长度检查 + SHA-256 流式比较，失败统一抛 `WorkerServerException` `WRITE_VERIFY_FAILED`；`SnapshotStore.Set` 与 `OnWritten` 位置不变。证据：`server/ChatACP.WorkerServer.Tests/Workers/WritePipelineTests.cs`（`AtomicWrite_Failure_Keeps_Old_Content_And_Cleans_Temp`、`Readback_Mismatch_Throws_WriteVerifyFailed`、`LargeFile_Uses_Hash_Verify_Path_And_Writes_Intact`、`LargeFile_Encoding_Detection_Uses_Sampled_HeadAndTail`）、`server/ChatACP.WorkerServer.Tests/Text/TextCodecTests.cs`（`Sample_Detects_Gb18030_And_Utf16_Bom_From_HeadAndTail`、`Sample_Does_Not_Misdetect_Utf8_When_Boundaries_Split_A_Character`）。复审整改（b1c-fix-2，2026-12-19）：P2-3 `TextCodec.ReadSample` 对大文件补整份流式严格 UTF-8 校验（`ValidateUtf8Stream`，固定 64 KiB 缓冲，`FileSample.WholeFileIsValidUtf8`），`EncodeLikeCore` 以整份结果判定 `utf-8` / `gb18030`；证据：`TextCodecTests.Sample_Detects_Gb18030_In_Middle_When_HeadAndTailAreAscii`。

**P-04｜P1｜验证日志与输入文件写入工作区、非原子、无轮转｜状态：代码已证实｜实施：已修复（B1-C，B1-4，2026-12-19；掉电 / 强杀场景待运行验证）｜证据：`B1cTaskRunnerTests.cs`**
- 位置：`desktop/Coax.Desktop/Services/TaskRunner.cs:345-357`（`File.WriteAllText(archive, text)`、`File.WriteAllText(last, text)`，异常仅记 `ex.GetType().Name`）、`:372-390`（`PrepareInput` 每次把输入原文写入 `Path.Combine(_root, ".chatacp", "validation", "primary-input-...txt")`）；验证日志必须留在工作区：`TaskRunResult.LogPath` 被 `AutomationService.cs`（`CronAgentPrompt.ComposeFix` / `DisplayPath`）、`FeishuCard.cs`、`SuperagentAutomationLogs.LatestRunLog`（枚举 `<ws>/.chatacp/validation/cron-<id>-*.log`）与 `automation.logs` 读取；输入文件唯一外部消费方是环境变量 `CHATACP_PRIMARY_OUTPUT_FILE`（`scripts/automation/primary-output.ps1:15-16`，与目录无关）。
- 机制：归档与 `last.log` 并发 / 重试时互相覆盖且可留半截；输入文件累积在工作区 `.chatacp/validation/`，无总数 / 总大小限制与清理。
- 影响：排障日志失真；含 prompt 的输入原文长期留在磁盘（`.gitignore:49-50` 已忽略 `.chatacp/`，不污染 git 状态），无数量 / 总大小上限与清理。
- 修复方向：日志写走原子替换 / 追加队列；输入文件改用 `%LOCALAPPDATA%` 受控目录或执行后清理，限制数量与总大小；`last.log` 更新按任务串行。
- 验证方式：并发任务输出日志完整；运行前后 `.chatacp/validation` 文件数受上限控制；输入文件不再出现在工作区（或按策略清理）。
- 实施（B1-C，B1-4，2026-12-19）：`AttachLog` 归档与 `last.log` 改 `AtomicFile.WriteAllText`，`last.log` 更新在 `lock (LastLogGate)` 内并用 `AtomicFile.Acquire(last, 2 s)` 跨进程串行；失败日志补路径与异常消息（`[tasks] 写入验证日志失败（{last}）：…`）；日志路径仍为 `<ws>/.chatacp/validation/`（`LogPath` 与 `cron-<id>-*.log` 不变）；`PrepareInput` 改写到 `%LOCALAPPDATA%/Coax/validation-input/<BrowserCdp.WorkspaceKey(root) 的 SHA-256 前 16 位>`（`ResolveInputDir`）并走 `AtomicFile.WriteAllText`，`CHATACP_PRIMARY_OUTPUT_FILE` 指向新路径，`CHATACP_PRIMARY_OUTPUT_BYTES` / `CHATACP_PRIMARY_OUTPUT`（≤ 8 KiB）/ `CHATACP_PRIMARY_OUTPUT_ERROR` 语义不变；每次 `PrepareInput` 后 `CleanupInputDir` best-effort 清理（每工作区最多 `InputDirMaxFiles = 20` 个 / 总大小 `InputDirMaxBytes = 8 MiB`，按 `LastWriteTimeUtc` 删最旧，异常不拦执行）；旧工作区 `primary-input-*.txt` 残留不自动迁移。证据：`desktop/Coax.Desktop.Tests/B1cTaskRunnerTests.cs`（`Input_File_Moves_Out_Of_Workspace_And_Is_Readable_By_Script`、`Input_Dir_Cleanup_Keeps_File_Count_Cap_And_Removes_Oldest`、`AttachLog_Concurrent_Tasks_Keep_Archives_And_One_Complete_LastLog`、`AttachLog_Failure_Logs_Path_And_Exception_Message`）；`CronAgentPromptTests` / `AutomationShadowEnvTests` / `TaskRunnerScriptWrapTests` 回归全绿。

**P-05｜P2｜`CompactionDigest` 非原子清空日志｜状态：代码已证实｜实施：已修复（B1-C，B1-4，2026-12-19）｜证据：`CompactionDigestRunnerTests.cs`**
- 位置：`desktop/Coax.Desktop/Services/CompactionDigest.cs:341`、`:348`（清空分支 `File.WriteAllBytes(logPath, [])` 非原子；`:351` tail 分支已走 `AtomicFile.WriteAllText`；`:337` 持 `AtomicFile.Acquire`；`:288` store 写已走 `AtomicFile.WriteAllText`）。
- 机制：清空操作直接覆盖为空文件；若随后写入失败，旧日志已丢失且无备份。
- 影响：压缩日志在异常时序下丢失，排障证据缺失。
- 修复方向：先写新内容到临时文件再原子替换（或截断前保留 `.bak`）。
- 验证方式：单测模拟替换前异常，旧日志仍可读。
- 实施（B1-C，B1-4，2026-12-19）：`TruncateConsumed` 两个清空分支统一改 `AtomicFile.WriteAllText(logPath, "")`（先写临时文件 + `Flush(true)` + 原子替换，锁内替换前失败时旧日志保持完整）；`:288` store 写与 `:352` tail 分支保持原子；锁语义（`LockWaitMs = 2_000`，超时保留已消费条目）不变。证据：`CompactionDigestRunnerTests.TruncateFailure_KeepsOldLogIntact_And_StoreStillWritten`（注入第二次换名失败，断言旧 `compactions.md` 可读、无临时残留且 store 已写入）；`CompactionLogFormatTests` 回归全绿。

**P-06｜P2｜`GrokTranscriptLog` sidecar 索引直接 `FileMode.Create` 覆盖｜状态：代码已证实｜实施：已修复（B1-C，B1-4，2026-12-19；掉电 / 截断重建待运行验证）｜证据：`GrokTranscriptLogTests.cs`**
- 位置：`GrokTranscriptLog.cs:969-1008`（`FlushLocked` 原地重写文件头 + 追加锚点，原仅 `stream.Flush()` 无 flushToDisk，异常置 `_persist = false`）、`:891-908`（`ResetLocked`）与 `:1076`（`LoadLocked` 回退重建）原用 `FileMode.Create`；`:1020-1041` 启动读取与 `ValidateAnchors` 校验；文件头版本硬编码 `1` 且无校验值。
- 机制：sidecar 写一半崩溃会留下半截索引；正常追加路径同样原地写，崩溃可留半截；文件头版本硬编码 1 且无校验值；因属于可重建派生缓存，下次启动校验失败会重建，但重建前可能读到不完整内容。
- 影响：风险低于数据文件；异常退出后首次打开会话可能多一次重建。
- 修复方向：写临时文件 + 原子替换；保留文件头版本与校验值。
- 验证方式：单测模拟写入中断后加载自动回退重建；重建后锚点一致。
- 实施（B1-C，B1-4，2026-12-19）：文件头升 v2 `coax-idx 2 len=… lines=… seq=… crc=<8 hex>`（锚点主体 CRC32 滚动状态保存在 `_crcState`）；`FlushLocked` 追加路径写头 + 正文后 `stream.Flush(flushToDisk: true)`；`ResetLocked`（`:893-907`）、`LoadLocked` 回退重建（`:1118-1124`）与 v1 升级写回改 `AtomicFile.WriteAllBytes`；`LoadLocked` 兼容 v1 头（按 `ValidateAnchors` 校验后升级 v2）与 v2 头（CRC 不匹配或截断视为损坏并重建）；`ValidateAnchors` 既有约束（行号 64 倍数、offset / seq 单调、锚点前 `\n`）与 `TryPersist()` 可写性探测保留。证据：`GrokTranscriptLogTests.cs` 新增 `Sidecar_Header_IsV2_WithCrc_And_TamperedCrc_Rebuilds`、`Sidecar_V1_Header_Loads_And_Upgrades_ToV2`、`Sidecar_Truncated_File_Rebuilds_And_Stays_Consistent`。

### 4.6 UI、可访问性与工程卫生（U）

**U-01｜P1｜探针 / 取证代码编入生产程序集，参数与取证开关混杂｜状态：代码已证实**
- 位置：`Views/MainWindow*.cs` 41 文件 29,352 行中探针 / 取证 35 文件 23,596 行（`MainWindow.Evidence.cs` 4,350、`MainWindow.FoldProbe.cs` 4,227、`MainWindow.Probes2.cs` 3,044、`MainWindow.TerminalMetricsProbe.cs` 1,293 等）；`Program.cs:194-319` 取证开关；`Views/MainWindow.Lifecycle.cs`（`Hook` 内嵌取证分支）。
- 机制：探针代码与生产代码同程序集、同命名空间，依赖 UI 控件内部状态；`Program.cs` 参数解析存在双份清单（`TakesValue` 与 `switch`），漏 `--leader-pipe` / `--leader-socket`（`Program.cs:229-235`、`382-387`）；位置参数对 `--` 无分隔支持（`310-316`）。
- 影响：生产产物包含大量调试类型与依赖，AOT 裁剪 / 体积受影响；参数漂移可导致位置参数被误判为 `StartupFile`；维护成本高。
- 修复方向：探针 / 取证代码按条件编译或独立工程隔离；参数解析改声明式表并支持 `--`；按探针场景清单核对开关对 AOT 产物的影响。
- 验证方式：`build.ps1 -Dev -Fast` 与 AOT 产物大小对比（需运行验证）；参数解析单测覆盖 `--leader-pipe x file.txt`、`-- --weird.txt`；`probe.ps1` 回归。

**U-02｜P2｜`ScheduleExit` 定时器未保存 / 未释放｜状态：代码已证实**
- 位置：`Program.cs:492-511`（`var timer = new System.Timers.Timer(ExitAfterSeconds * 1000.0) { AutoReset = false }; ...`）。
- 机制：局部变量在回调后仍被计时器事件持有到触发；无 `Dispose` 路径，异常退出时可能残留。
- 影响：轻微资源滞留；退出路径测试中可能产生多次触发。
- 修复方向：保存为静态字段并在触发后 `Dispose`，或改用 `Task.Delay` + 取消令牌。
- 验证方式：单测 `ScheduleExit` 触发后计时器已释放（字段为 null）；重复调用幂等。

**U-03｜P2｜可访问性覆盖不足：虚拟化会话流无 peer / live region，位置型 ID 不稳定｜状态：代码已证实；屏幕阅读器行为需运行验证**
- 位置：`Controls/TranscriptVirtualizingPanel.cs`（无 `OnCreateAutomationPeer`）；`MainWindow.axaml:4465`（仅 toast 设 `AutomationProperties.LiveSetting="Polite"`）；`Views/LegacyTerminalPanel.axaml.cs:73`（旧终端面板设 Polite）；`Services/AccessibilityNames.cs:18-22`（`PositionalIds`）、`:33`（跳过 `TemplatedParent != null`）、`:73-125`（视觉路径型 ID `#0/2/5`）；`Controls/TranscriptVirtualizingPanel.cs:1534-1545`（焦点元素回收）。
- 机制：虚拟化容器未暴露可访问性 peer 或 live region，读屏无法获知流式更新与可见行；兜底名称生成仍依赖位置型 `AutomationId`；模板内部控件不参与名称补全。
- 影响：读屏用户难以定位会话内容与状态变化；自动化测试使用的 ID 不稳定。
- 修复方向：为虚拟化面板实现 `AutomationPeer`（可见行摘要、选中与焦点、`LiveSetting` 受控播报）；Markdown 标题暴露 `HeadingLevel`；稳定 ID 以 XAML 显式声明为主，位置型 ID 仅兜底。
- 验证方式：Narrator / NVDA 下朗读会话流与流式更新（需运行验证）；`ui.tree` / 探针断言关键控件 `AutomationId` 稳定且 `unstable:false`。

**U-04｜P2｜`async void` 与同步阻塞面分散｜状态：代码已证实**
- 位置：生产代码 `async void`：`Views/TerminalPanel.axaml.cs:503`；`Views/MainWindow.FlyoutLayout.cs:319/346/353/360/558`；`Views/MainWindow.axaml.cs:676`；`Views/MainWindow.ComposerLayout.cs:575`；`Views/LegacyTerminalPanel.axaml.cs:735/738/757`；`ViewModels/FileViewerViewModel.cs:696`；`ViewModels/FileTreeViewModel.cs:287/440/489`；`ViewModels/MainWindowViewModel.History.cs:327`；`Controls/MarkdownView.cs:2587`。同步阻塞见 C-10、C-08、`MainWindow.Evidence.cs:2755`（`qpReady.Wait(20s)` 属取证代码）。
- 机制：`async void` 未被异常捕获时异常会抛到同步上下文导致进程退出；部分路径缺少 `try/catch`。
- 影响：异常路径下桌面进程可能崩溃且无提示。
- 修复方向：全部改为 `AsyncRelayCommand` 或 `try/catch` 包裹的 `async void`（仅事件处理器允许）；同步阻塞按 C-10 异步化。
- 验证方式：grep 统计生产 `async void` 均带 `try/catch` 或有测试覆盖；单测在事件处理器抛异常时不导致进程退出。

**U-05｜P2｜静态可变的 `MemoryGuard` 与阈值口径分散｜状态：代码已证实**
- 位置：`Services/MemoryGuard.cs:26-108`（静态字段、环境变量覆盖阈值、密集 `*ForTest`）、`:187-232`（`BigPrivateRegionsSummary` 逐区域 `VirtualQuery`，上限 20 万次）、`:389`（专用后台线程 `WorkerLoop`）、`:433-445`（`RelieveHeapPressure`）。
- 机制：进程级静态状态与业务静态单例混用，阈值通过环境变量与常量多份存在；诊断方法成本高但无显式守卫说明（是否仅为诊断命令调用需核对调用点）。
- 影响：测试之间需要显式复位；阈值口径漂移风险（如 `SessionController.cs:813-814` 注释与实现不一致）。
- 修复方向：阈值集中到单一 `MemoryPolicy`；后台 worker 交给组合根创建与停止；高成本诊断只在显式诊断开关下执行并在代码注释标明；保留既有 `*ForTest` 钩子但集中复位。
- 验证方式：单测切换阈值后复位正确；诊断接口在关闭时不触发 `VirtualQuery` 循环；`MemoryGuardCompactTests` 回归。

**U-06｜P2｜大文件职责集中｜状态：代码已证实**
- 位置：多个单文件超过 1,000 行：`Views/MainWindow.axaml`（4,544 行）、`Services/AutomationService.cs`（1,600+ 行）、`ViewModels/TerminalViewModel.cs`（1,900+ 行）、`Services/VtTerminal.cs`（1,400+ 行）、`Services/HostToolBridge.cs`（1,100+ 行）、`Controls/MarkdownView.cs`（2,700+ 行）、`ViewModels/SessionRuntime.cs`（1,100+ 行）等（行数按本会话读取到的末尾行号，精确统计可用 `Get-Content` 复核）。
- 机制：单文件同时承担多类职责（UI 布局 + 探针、协议 + 业务、解析 + 渲染 + 输入），静态分析与改动影响面大。
- 影响：维护与审查成本高，缺陷容易在长文件内隐蔽。
- 修复方向：与新需求解耦，按 §3 的边界（`LocalEndpointPolicy`、`WorkspacePolicy`、`PersistStore`、`SessionUpdateSink`、终端能力策略）拆分纯函数与策略类；`MainWindow.axaml` 拆分为用户控件资源字典（不改视觉）。
- 验证方式：每次拆分后仅做结构等价验证（`probe.ps1 shot ... -Full` 对照截图 / 布局树）；不改变行为。

**U-07｜P1｜`RebuildDisplay` 清理旧渲染窗口时漏调 `TruncationRow.Detach()`，订阅与行对象图滞留｜状态：代码已证实；滞留量需运行验证**
- 位置：`desktop/Coax.Desktop/ViewModels/SessionStream/SessionStreamViewModel.cs:870-881`（`RebuildDisplay` 对 `ToolBatchRow` 调 `Dispose`，对 `TruncationRow` 只处理其中 `ToolBatchRow`，不调 `Detach()`）；对照正确释放路径 `:745-758`（`DisposeDisplayRows` 对 `TruncationRow` 逐项 `Dispose` 并调用 `truncation.Detach()`）；订阅点 `ViewModels/Rows.cs:2527-2537`（`SetRunItems` 逐项挂 `PropertyChanged += OnRunItemChanged`）、`:2570-2576`（`Add` 挂 `PropertyChanged += OnItemChanged`）、`:2592-2598`（`Detach` 退订并清空 `Items` / `Lines`）、`:2600-2604`（`Dispose` 调 `Detach`）。
- 机制：`RebuildDisplay` 只释放截断组内的批行，没有对 `TruncationRow` 调 `Detach()` 或 `Dispose()`；其成员行（`ToolRow` / `ThoughtRow`）仍留在 `runtime.Rows` 中，成员行上的 `PropertyChanged` 委托反向引用旧截断组，旧组连同 `Items` / `_runItems` / `Lines` 持续存活，成员行之后的状态变化还会唤醒这个已脱离显示窗口的旧组。同一循环也未释放截断组内非批成员。
- 影响：中段插入、输入重算窗口、`LoadEarlierAsync` 翻页或回放收尾每次调用 `RebuildDisplay` 都会新增一批无法回收的旧截断组；反复「显示更早」时（`RevealedRows > 0` 后 `ProtectedStart` 返回 0，旧行长期不裁剪）滞留随重建次数累积，长会话内存峰值与无效通知随之上升。
- 修复方向：把清理分支与 `DisposeDisplayRows` 对齐，对 `TruncationRow` 调 `Detach()`（成员行仍归 `runtime.Rows`）；把「随显示窗口转移」与「永久丢弃」两类释放收口到单一 `ReleaseDisplayRow(TranscriptRow, bool permanent)` 方法，避免两处分支再次分叉。
- 验证方式：单测经反射或 internal 访问器断言 `RebuildDisplay` 后旧 `TruncationRow` 无 `PropertyChanged` 订阅残留、`Items` / `Lines` 为空；连续翻页 / 重建 200 次断言截断组实例可回收。

**U-08｜P1｜选区拖拽每次指针移动全可视树扫描并清空全部目标选区，`_adapters` 只增不减，锚点回收后选区静默冻结｜状态：代码已证实；卡顿与锚点回收触发频率需运行验证**
- 位置：`desktop/Coax.Desktop/Controls/TranscriptSelection.cs:382-395`（`Apply` 先 `CollectTargets()`，再 `_targets.IndexOf`，`ia < 0 || ib < 0` 直接 `return`，随后遍历全部目标 `ClearSelection()`）、`:336-358`（`CollectTargets` 遍历 `_host.GetVisualDescendants()` 并对每个 `SelectableTextBlock` 再走 `GetVisualAncestors()`，`_adapters[text] = adapter` 只插入不移除）、`:33`（`_adapters` 声明，全仓无移除点）、`:267-290`（`OnMoved` 每次移动即 `Apply`）、`:255-265`（`IsScrollBarHit` 每次 `PointerPressed` 全树 `OfType<ScrollBar>()`）。
- 机制：`Apply` 每次调用都重新收集全部可见目标并对每个目标 `ClearSelection()` 后重新 `SelectAll` 中间段；拖拽时 `PointerMoved` 按指针采样频率触发，整条链路是 O(可视结点数 + 目标数) 且带 LINQ 分配。`_adapters` 以 `SelectableTextBlock` 为键强引用历史文本块，模板重建、行容器回收换模板、会话切换后旧块无法释放。边缘自动滚动后锚点所在行若被虚拟化回收，`CollectTargets` 不再包含旧目标，`ia < 0` 静默返回，选区冻结而 `_dragging` 未结束。
- 影响：长会话跨多行拖选卡顿；长期使用后 `_adapters` 持有历史文本块不回落；自动滚动跨过回收行时选区停止跟随或无法继续扩展。
- 修复方向：拖拽开始时采集一次有序目标，并在 realized 区间变化时增量刷新（或由宿主提供「当前可见目标有序枚举」）；`_adapters` 随 `DetachedFromVisualTree` 或对账裁剪，或改为弱引用 / 绑定到控件生命周期；`Apply` 只更新首尾变化的目标并做前后集合 diff；锚点被回收时改按 `(行, 块, 字符)` 稳定标识恢复选区；滚动条命中复用宿主模板部件或缓存引用。
- 验证方式：单测模拟跨 3 行拖选断言目标只采集一次或按 realized 变化刷新；`DetachedFromVisualTree` 后 `_adapters.Count` 归零或只含当前控件；锚点行回收后继续拖选断言选区仍可扩展；`probe.ps1 shot` 会话选区场景回归。

**U-09｜P1｜流式追加路径表格整表重建、每次 `OnParsed` 清选区、每片正文全量 `Strip` 与 `Split`｜状态：代码已证实；卡顿时长与表格流式频率需运行测量**
- 位置：`desktop/Coax.Desktop/Controls/MarkdownView.cs:921-935`（`BuildEntries(true)` 的 `MdTable` 分支为所有行、所有单元格重建 `InlineModel` 与 `SelectionEntry`，并把整张表加入 `recreated`）、`:964-973`（按 `recreated` 移除整表 `_layouts` / `_heights`）、`:746-757`（`OnParsed` 无条件 `ClearSelection()`）、`:640-650`（`RebuildCore` 每次 `Text` 变化先做全量 `AnsiText.Strip` 与两次 `Replace` 再全文比较）、`:713-718`（`ReplaceLines` 每次 `Split('\n')` 重建全部行）。
- 机制：流式表格每到一个分片，下一次测量 / 排版都为整张表所有单元格重建 `TextLayout`，工作量随表格规模平方级放大并丢失已有排版缓存；`OnParsed` 无论选区是否仍在前缀块内，每次追加都清空选区；`RebuildCore` 对全文重复做 ANSI 清洗、换行归一、前缀比较与 `Split`。
- 影响：包含表格的会话流式输出时 UI 线程持续重排整表；用户选中文字后在流式更新瞬间被清空；长回复流式阶段产生大量临时字符串。
- 修复方向：表格纳入稳定前缀复用——行 / 单元格集合前缀不变时复用既有 `InlineModel` 与 `SelectionEntry`，只重建尾部新增或变化的单元格，`recreated` 只标记真正变化的表；选区清理改为范围校验，锚点与焦点块仍存在且偏移有效时保留、只裁剪越界端点；增量规范化仅对新增后缀执行 ANSI 清洗与换行归一，在 `_lines` 上增量追加。
- 验证方式：单测流式追加 50 行表格断言前缀单元格 `TextLayout` 实例复用（引用相等）；流式更新时前缀选区内选区保留；`MarkdownSelectionCrashTests`、`MarkdownAppendPolicy` 既有用例回归；`probe.ps1 shot fold -Full` 不回归。

**U-10｜P1｜`MarkdownView` 排版与命中路径多处线性 / 嵌套扫描，指针移动每次新建 `Cursor`｜状态：代码已证实；毫秒级开销需运行 profiler 验证**
- 位置：`desktop/Coax.Desktop/Controls/MarkdownView.cs:1734-1748`（`ModelRunSource.GetTextRun` 每次从 `entries` 末尾向前线性查找）、`:2308-2326`（悬停先遍历 `_layouts.Values` 找复制按钮，再调 `TryHitInlineTarget` 与 `TryHitImage` 各遍历一次，并 `Cursor = hand ? new Cursor(StandardCursorType.Hand) : null`）、`:2428-2440`（`TryHitButton` 遍历 `_layouts.Values`）、`:2445-2457`（`TryHitImage` 遍历 `_layouts.Values`）、`:2459-2465`（`TryHitInlineTarget` 遍历 `_layouts.Values`）、`:2489-2519`（`TryHitEntry` 遍历全部 `_entries` 并调用 `TryItem`）、`:2521-2533`（`TryItem` 线性扫描 `layout.Items`）。
- 机制：`TextLayout` 排版过程按字符索引多次回调 `GetTextRun`，大代码块 / JSON 块的大量 `SourceEntry` 使布局构建退化为 O(runs × entries)；悬停 / 拖选命中每移动一次都全量遍历布局与条目；`OnMoved` 无条件分配新 `Cursor` 并写依赖属性。
- 影响：长代码块、JSON 工具结果与大表格首次排版或流式追加时 UI 线程耗时显著；长 Markdown 行上移动鼠标 / 拖选掉帧；每次移动增加对象分配。
- 修复方向：`ModelRunSource` 构造时建立按起始偏移排序的索引并二分查找（或游标缓存），降为 O(log n)；命中测试先用 `_tops` / 高度前缀和二分定位块，只检查所在块及相邻块；复制按钮在渲染时收集可见矩形，`OnMoved` 只查可见项；`Cursor` 复用静态实例并仅在 hand 状态变化时赋值。
- 验证方式：单测构造 500 行代码块断言 `GetTextRun` 比较次数为对数级；`OnMoved` 连续 100 次同一位置移动断言 `Cursor` 只赋值一次；真实滚动 / 悬停 trace 对比修复前后 UI 线程耗时（需运行验证）。

**U-11｜P1｜折叠 / 隐藏的 `MarkdownView` 仍随流式分片实时重建｜状态：条件与绑定代码已证实；重建次数需运行验证**
- 位置：`desktop/Coax.Desktop/Controls/MarkdownView.cs:550-555`（`OnAttachedToVisualTree` 只判断 `!_parseComplete` 即 `Rebuild()`）、`:621-625`（`OnTextChanged` 只判断 `IsAttachedToVisualTree()`）；隐藏绑定点 `App.axaml:239-242`（折叠摘要 `SelectableTextBlock` 与 `MarkdownView Text="{Binding Text}" IsVisible="{Binding ShowFullText}"` 同时绑定）、`:306`（`TailMarkdown`）、`:351-357`（`ShowThoughtBody` 内 `MarkdownView Text="{Binding DisplayMarkdown}"`）、`:488-494`（批内思考行同结构）。
- 机制：`IsVisible=false` 的控件仍留在可视树中，`OnTextChanged` 未检查 `IsEffectivelyVisible` / `IsVisible`；折叠的用户消息、折叠思考与批内思考仍把完整文本绑定到隐藏视图，每个分片都触发完整 ANSI 清洗、解析与条目构建；`OnAttachedToVisualTree` 也对刚被折叠但仍在树内的视图立即重建。
- 影响：折叠行在流式阶段持续消耗解析与排版预算；多个折叠思考 / 折叠用户消息滚进滚出视口时，隐藏布局还占据内存；折叠用户消息的同一文本被摘要与隐藏渲染两条路径同时处理。
- 修复方向：`OnTextChanged` 在 `!IsEffectivelyVisible` 时只置 `_pendingRebuild = true` 返回；监听 `IsVisible` / `IsEffectivelyVisible` 变化，变为可见时补一次 `Rebuild`；`OnAttachedToVisualTree` 同样先检查有效可见性；折叠态延迟绑定或移除隐藏视图的 `Text`。
- 验证方式：单测折叠态下更新 `Text` 100 次断言解析 / 布局调用次数为 0，展开后一次重建完成；`probe.ps1 shot fold -Full` 对照折叠 / 展开布局树与截图。

**U-12｜P1｜`ReleaseParsedState` 漏清 `_blockIndices` 与悬停 / 拖拽交互状态；`RestartImages` 直接移除 `ImageState` 不 `Dispose`｜状态：代码已证实；泄漏规模与图片预算影响需运行验证**
- 位置：`desktop/Coax.Desktop/Controls/MarkdownView.cs:573-594`（清理列表止于 `_builtText = ""`，未清 `_blockIndices`）、`:1147`（`_blockIndices`）、`:2096-2100`（`_hoverLayout` / `_activeButton` / `_barLayout` / `_barVertical` / `_barPointer`）、`:2215-2224`（`EndBarDrag`、`_selfDragging` / `_selfPointer`）、`:786-798`（`RestartImages` 对 `_images.Remove(block)` 不调 `Dispose`）、`:774-784`（`ReleaseImages` 正确 `state.Dispose()`）、`:2626-2634`（`ImageState.Dispose` 取消 / 释放 CTS 与租约）。
- 机制：`OnDetachedFromVisualTree` 调 `ReleaseParsedState` 后 `_blockIndices` 仍保存旧文本全部 `MdBlock` 引用直到下次 `BuildEntries`；`_hoverLayout` / `_barLayout` 指向 `BlockLayout`（约 28–39 KB），控件回收后若正悬停复制按钮或正在拖动自绘滚动条，旧布局继续存活；`_selfDragging` / `_barPointer` / `_selfPointer` 未复位，指针捕获依赖后续事件清理；`RestartImages` 丢弃已加载 `ImageState` 时未归还位图租约与 CTS。
- 影响：虚拟化行回收 / 折叠 / 会话切换后解析块与 SDK 级 `TextLayout` 引用滞留；图片租约不能及时归还 `ImageDecoder` 共享预算，长滚动时可能缓存被占满、后续图片被拒绝或重复解码。
- 修复方向：`ReleaseParsedState` 补 `_blockIndices.Clear()`、清空悬停 / 滚动条布局与按钮状态、释放仍捕获的指针并复位拖拽字段；`RestartImages` 先逐个 `Dispose()` 再 `Clear()`，或直接复用 `ReleaseImages`；缓存按 `ParsedState` / `LayoutCache` / `InteractionState` 分组提供可枚举 `Reset`，所有 detach / dispose / recycle 路径调用同一组 reset。
- 验证方式：单测（internal 访问器）断言 detach 后各缓存字典计数为 0、`_blockIndices.Count == 0`、指针捕获已释放；构造已加载图片后 `RestartImages` 断言租约归零。

**U-13｜P2｜流式行 `FlushStreaming` 每次全量 `stream.ToString()` 与全文比较；`IsInsideFence` 每次从 0 扫描｜状态：代码已证实；性能占比需运行测量**
- 位置：`desktop/Coax.Desktop/ViewModels/Rows.cs:248-257`（`AssistantRow.FlushStreaming`）、`:460-471`（`ThoughtRow.FlushStreaming`）、`:911-920`（第三处同构实现）；`:1080-1101`（`BuildPreviewMarkdown` 调用 `IsInsideFence` 于 `:1087`）、`:1104-1133`（`IsInsideFence` 从 `lineStart = 0` 逐行扫描到 `position`）。
- 机制：每批分片落地时先把累积 `StringBuilder` 复制成完整字符串，再对全文执行 `AnsiText.Strip` 与全文比较；分片数为 k、总长为 n 时产生 O(k·n) 分配与扫描，ANSI 跨片状态也每次从头重算；思考行预览每次更新另做一次 O(position) 的围栏扫描。
- 影响：长回复（尤其带 ANSI 的工具输出）输出期间持续制造大字符串与 GC 压力，因 `FlushStreaming` 在 UI 调度器时间片执行而挤占滚动与输入预算。
- 修复方向：行内维护增量规范化状态，只对新增后缀做 `Strip` 并与已有 `Text` 拼接（保留流式 ANSI 状态机）；`IsInsideFence` 缓存每行「此前是否在围栏内」与开栏行位置，新分片只从上次已确认的闭合状态继续。
- 验证方式：单测 2,000 次分片追加断言累计分配字节相较全量实现显著下降（或 `AnsiText.Strip` 调用字符总量为 O(n)）；围栏扫描单测覆盖跨片未闭合代码块。

**U-14｜P2｜虚拟化面板每拍做无消费者的均值估算与全表高度求和；可展开历史使行数无上界，成本随行数线性增长｜状态：代码已证实；翻页后掉帧幅度需运行测量**
- 位置：`desktop/Coax.Desktop/Controls/TranscriptVirtualizingPanel.cs:66`、`:181-182`（`MeasureOverride` 每拍调用 `_ = EstimateElementSizeU()`）、`:930-957`（均值遍历，返回值仅内部写入 `_lastEstimatedElementSizeU`，无人消费）、`:233`、`:766-772`（`CalculateDesiredSize` 每拍 `SumItemHeights(items, 0, items.Count)`）、`:959-1008`（锚点从索引 0 逐行累加）、`Controls/RowHeightCache.cs:42-51`（`Sum` 逐项累加，无前缀和）、`ViewModels/SessionRuntime.cs:231`、`:234`（`RowLimit = MaxRows + RevealedRows`）、`:274`（`RevealedRows > 0 || RowWindowPinned` 时 `ProtectedStart` 返回 0）、`:828`（`HistoryRevealStep = 400` 可反复累加且无上限）。
- 机制：面板每轮 `MeasureOverride` 至少做一次结果丢弃的 realized 均值遍历和一次全表求和，排列与锚点定位再多次线性累加；高度缓存只是 `Dictionary`，求视口上方高度或总高度都是 O(窗口行数)；`RevealedRows` 随每次「显示更早」+400 递增且无上限，与面板注释中「列表被行窗口限制在数百行」的前提不符。
- 影响：常规 400 行会话下线性开销可接受；用户连续展开几千行历史后，每次布局、滚动锚定与补偿偏移都遍历整份行表，掉帧与滚动迟滞随翻页次数累积。
- 修复方向：删除 `EstimateElementSizeU` 调用与未消费字段（仅默认行高兜底路径需要时再计算）；`RowHeightCache` 增加版本号缓存与分块前缀和，使 `Sum` 与锚点查找为 O(1) / O(log n)，`CalculateDesiredSize` 直接取缓存总高；为已展开历史设定内存 / 行数预算并在超出时回退为分页投影（只调整已有翻页功能的窗口口径）。
- 验证方式：单测构造 10,000 行断言单次 `SumItemHeights` / 锚点查找不逐行累加（计数或耗时上限）；连续翻出 10 页后 `probe.ps1 shot` 滚动场景采样长帧（需运行验证）；`RowHeightCacheTests` 既有 4 用例回归。

**U-15｜P2｜`TranscriptAutoScroll` 在 `Dispose` 后仍可被 `TryAttach` 重建；静态事件无异常隔离；水合定时器重复创建不释放｜状态：机制已证实；竞态触发频率需运行验证**
- 位置：`desktop/Coax.Desktop/Controls/TranscriptAutoScroll.cs:280-285`（`TryAttach` 见 `Live` 中实例已 `_disposed` 后按开关 `Ensure(host)` 新建）、`:373-392`（`Dispose` 摘除事件与 `Live`，未清 `IsPinnedProperty` 之外的 `Enabled` / `IsEnabled` 附加属性）、`:394-395`（`OnDetached` 直接 `Dispose()`）、`:448`（`StateChanged?.Invoke(_host, next)`）、`:841`（`ScrollIntent?.Invoke(_host, kind)`）、`:794-802`（`ScheduleHydration` 每次新建 `DispatcherTimer` 只 `Stop()` 旧实例）、`:828-833`（`CancelHydration` 只 `Stop()` 不 `Dispose`）。
- 机制：宿主脱离后 `Dispose` 保留 `Enabled=true`，后续排队的 `NotifyNewTail` / `Follow` / `Rehydrate` 调 `TryAttach` 会为已脱离树的 `ScrollViewer` 新建实例并加入 `Live`，且错过 `DetachedFromVisualTree` 一直滞留；静态事件订阅者异常会从滚动 / 滚轮事件链路直接抛出，中断状态机后续逻辑；频繁 `ScheduleHydration` 产生多个已停止但未释放的定时器。
- 影响：切会话 / 重开模板 / 隐藏面板后可能并存多个自滚动行为（新内容把已上翻列表拽回底部）与额外定时器唤醒；订阅者异常使 AutoScroll 状态停留在半更新状态。
- 修复方向：`Dispose` 一并复位宿主 `Enabled` / `IsEnabled`，或在 `TryAttach` 增加 `host.IsAttachedToVisualTree()` 检查；`ScheduleHydration` / `CancelHydration` 替换前 `Dispose()` 旧定时器；静态事件改为逐个 `try/catch` 隔离的调用辅助方法或收敛为实例回调。
- 验证方式：单测宿主 detach 后调用静态 `NotifyNewTail` 断言不重建实例；订阅者抛异常时断言状态机其余逻辑仍完成；连续 `ScheduleHydration` 5 次断言仅 1 个活动定时器。

**U-16｜P2｜Ctrl+A 只选已实现目标；宿主 `KeyDown` 不区分事件来源｜状态：部分选区行为代码已证实；焦点冲突需运行验证**
- 位置：`desktop/Coax.Desktop/Controls/TranscriptSelection.cs:138-147`（`SelectAll` 只对 `CollectTargets()` 收集的已实现目标逐项 `SelectAll()`）、`:464-483`（`OnKeyDown` 冒泡处理 `Ctrl+C` / `Ctrl+A`，不检查 `e.Source` 与焦点元素）、`:485-496`（右键菜单「全选」同样走 `SelectAll`）。
- 机制：`SelectAll` 的范围是当前可视树中已实现且有非零尺寸的 `MarkdownView` / `SelectableTextBlock`，未实现行、折叠行与被裁剪内容不在其中；`host.KeyDown` 会截获会话流内可编辑或可复制子控件的快捷键。
- 影响：长会话中 Ctrl+A 复制的文本缺段且界面无提示；焦点位于会话流内其他控件时快捷键行为与预期不一致。
- 修复方向：保留「只选已实现行」实现时，把语义与界面提示对齐（或经 `SessionRuntime.Rows` 文本聚合支持真正的全选，仅利用已有文本字段）；`OnKeyDown` 检查 `e.Source` 与焦点元素，仅处理来自本宿主背景或 `MarkdownView` 自选焦点的按键。
- 验证方式：单测焦点在子输入控件时 `Ctrl+C` / `Ctrl+A` 不被宿主截获（`e.Handled == false`）；长会话 Ctrl+A 后复制内容与可见范围一致（或提示文案存在）。

**U-17｜P2｜粘性提示头与锚点测量在每次滚动 / 每 16 ms 全树扫描并全文 `Split`｜状态：代码已证实；每帧开销需运行 profiler 验证**
- 位置：`desktop/Coax.Desktop/Views/MainWindow.FlyoutLayout.cs:1250-1265`（`OnTranscriptScrollChanged` 每次调用 `UpdateStickyPrompt()`）、`:1281-1296`（每次重建 `_stickyRowIndex` 并遍历 `TranscriptList.GetVisualDescendants().OfType<ContentPresenter>()`）、`:1329-1334`（`StickyText` 对整段 `row.Text` 做 `Replace` + `Split('\n')` 后只取前两行）；`Views/MainWindow.LayoutPersistence.cs:821-832`（`AnchorTick` 16 ms 定时器）、`:919-939`（`TryMeasureAnchor` 对主行与最多 6 个备选行逐个查询）、`:963-968`（`PresenterTop`）、`:994-1004`（`FindRowPresenter` 全树 `GetVisualDescendants()`）、`:1007-1025`（`VisibleTopLevelRows` 同全树扫描）。
- 机制：每次滚动回调都重建行索引、扫描全部 `ContentPresenter`，并对可能很长的用户输入执行全文复制与切分（实际只需前两行）；锚定窗口内每 16 ms 对每个候选行单独全树扫描，每次构造 LINQ 迭代器。
- 影响：滚动瞬间与折叠后锚定窗口（约 90 拍）内出现额外可视树遍历与分配；嵌套批模板 `ContentPresenter` 较多时开销放大。
- 修复方向：面板对外暴露已实现行的 `(row, container)` 有序快照或变更事件，粘性提示与锚点直接读快照；`UpdateStickyPrompt` 合并到每帧一次或按滚动节流；`StickyText` 只扫描前两个换行符截取前缀；锚定窗口内缓存候选 presenter 引用、失效时重查。
- 验证方式：长用户输入下滚动一次断言 `StickyText` 不分配全文行数组；锚定 90 拍内全树扫描次数下降（探针计数或单测注入 `GetVisualDescendants` 计次）；`probe.ps1 shot` 滚动场景回归。

**U-18｜P2｜每追加一行触发整窗 `NormalizeDisplayRuns` 与 `CollapseTruncation` 重建，`SameEntrySet` 为 O(m²)｜状态：代码已证实复杂度；卡顿阈值需运行测量**
- 位置：`desktop/Coax.Desktop/ViewModels/SessionStream/SessionStreamViewModel.cs:358-365`（`AppendDisplayRow` 每次追加都调用 `NormalizeDisplayRuns` 与 `CollapseTruncation`）、`:381-397`（每次分配 `new DisplayRowInput[display.Count]`、`BuildRuns`、倒序 `MergeToolEntries`）、`:526-532`（`SameEntrySet` 对 `ObservableCollection` 调 `Contains`）、`:535-548`（`ReorderEntries` 的 `IndexOf` 与 `Items.IndexOf` 线性）、`:554-575`（`CollapseTruncation` 非全扫描路径仍做尾段还原与重建）。
- 机制：每追加一个工具 / 思考行都重建整份显示窗口输入数组并重走全部 run；组内条目数为 m 时 `SameEntrySet` 需 O(m²) 次引用比较；`ReorderEntries` 的线性查找与连续 `Move` 触发集合变更通知。
- 影响：一轮内几十个连续工具调用流式新增时，每条都做整窗分组与二次方比较；行窗口较大或翻出历史后，新工具到达的延迟与 UI 卡顿逐步显现。
- 修复方向：`SameEntrySet` 先构建 `HashSet<TranscriptRow>(ReferenceEqualityComparer)` 降为 O(m)（或继承「按序号有序」不变量直接比较）；`AppendDisplayRow` 只在尾部 run 受影响时做局部规范化与截断整理；`ReorderEntries` 先判断两端顺序一致再重排，必要时一次映射重排。
- 验证方式：单测 50 个连续工具调用流式追加断言 `SameEntrySet` 比较次数为 O(m) 且整窗重建次数为常量级；截图 / 布局树断言分组结果不变。

**U-19｜P2｜`MeasureMarkdown` 为文档所有块构建 `TextLayout`，`LayoutKeep = 48` 使布局常驻内存不可忽视｜状态：代码路径已证实；内存量与重建冻结时长需运行测量**
- 位置：`desktop/Coax.Desktop/Controls/MarkdownView.cs:1083-1098`（`MeasureMarkdown` 遍历所有块 `GetHeight`）、`:1152-1160`（`GetHeight` 缓存未命中即 `GetLayout(block, width).Height`）、`:1162-1176`（`GetLayout` 构建并缓存 `BlockLayout`）、`:1101-1114`（`TrimLayouts` 仅在 `_layouts.Count > LayoutKeep` 时裁剪）、`:68-69`（`LayoutKeep = 48`，注释每个 layout 约 28–39 KB）。
- 机制：首次测量一个多段落长 Markdown 消息会为所有块构造 `TextLayout`，期间受 `LayoutKeep` 限制可常驻约 48 个布局；消息块数不超过 48 时全部常驻；宽度变化（窗口缩放、侧栏开合）会全清后重走同一过程，每个已实现行中的 `MarkdownView` 各自持有这份缓存。
- 影响：长会话中多个长篇助手消息 / 思考预览同时在已实现窗口时，布局缓存占用按「已实现 `MarkdownView` 数 × 约 1.4 MB」放大；宽度变化触发所有可见视图重建全部布局造成冻结。
- 修复方向：`GetHeight` 与 `GetLayout` 分离，测量高度只为视口附近块保留 `TextLayout`；`TrimLayouts` 始终按可见范围裁剪而非等到超限；宽度变化先清布局并按宽度戳记保留可用高度，延迟重建视口内布局；将缓存命中率接入既有 trace。
- 验证方式：单测 100 段落文档渲染后断言 `_layouts.Count` 不超过可见范围 + 邻近余量；窗口 resize 前后采样 UI 线程耗时与布局分配（需运行验证）；`probe.ps1 shot fold -Full` 不回归。

**U-20｜P2｜后台预取故障越过 `FetchEarlierPageAsync` 的 `try/catch`；`ToolRow.Dispose` 后台释放不观察不等待｜状态：代码已证实故障路径；异常表现需运行验证**
- 位置：`desktop/Coax.Desktop/ViewModels/SessionStream/SessionStreamViewModel.cs:1017-1035`（命中缓存分支的 `await task` 位于 `:1027` 的 `try` 之前）、`:1037-1050`（`PrefetchEarlierPage` 的 `Task.Run` 无 `try/catch`，直接调用可能抛 I/O 或解析异常的 `ReadEarlierPage`）、`ViewModels/Rows.cs:1991-1998`（`ToolRow.Dispose` 把 `ToolOutputStore.Dispose` 放到 `Task.Run` 后立即返回）。
- 机制：预取任务抛异常后保存在 `_earlierReadTask`，下一次点击「显示更早」命中缓存分支时在 `try` 外抛出，成为异步命令未处理异常；未命中时该故障任务在 GC 时成为未观测异常且光标不变时重复命中；`ToolRow.Dispose` 的后台释放不观察异常、不等待，退出或大量裁剪时文件句柄释放时序与对象释放脱钩。
- 影响：磁盘错误或解析异常下「显示更早」可能触发未处理异常或持续失败；工具正文落盘清理在退出时可能未完成，异常无处上报。
- 修复方向：把 `_earlierReadTask` 的 `await` 移入 `try`，或在 `PrefetchEarlierPage` 的任务内捕获异常返回 `null` 并把故障转为 `(Read, Error)` 元组，任务完成 / 故障后清理 `_earlierReadTask`；`ToolRow.Dispose` 至少注册 continuation 观察异常，应用退出路径集中等待进行中的 store 释放（裁剪路径保持异步），并在诊断中记录未完成任务数。
- 验证方式：单测注入 `ReadEarlierPage` 抛异常后点击「显示更早」断言返回错误提示而非未处理异常、光标不变时失败不永久缓存；退出路径断言未完成 store 释放计数为 0。

### 4.7 UI 布局、设计与易用性（X）

**X-01｜P1｜导航入口在 rail、展开侧栏与 Chat 顶栏三处重复，两态位置不一致｜状态：代码已证实**
- 位置：`desktop/Coax.Desktop/Views/MainWindow.axaml:178-265`（`SidebarRail`：命令面板 181、主题 185、设置 189、新建会话 194、自动化 197、TODO 206、通知渠道 211、Super 218、工作区 226-259、展开 260）、`:331-395`（展开态再写一遍命令面板 331、主题 335、设置 339、自动化 346-364、TODO 367-379、通知渠道 382-395）、`:409-415`（新 agent）、`:429-449`（Super）、`:663-686`（`ChatHeader`：自动化 665、历史 670、导出 674、新会话 678、重启 682）、`:264`（右栏开关随状态移动的注释）、`:689-696`（右栏开关与自绘窗口三钮）。
- 机制：折叠态与展开态各手写一套入口按钮，命令、ToolTip 与标记重复；同一个「自动化任务」同时出现在 rail（197）、展开侧栏（346）与 `ChatHeader`（665），「新会话」出现在 rail（194）、展开侧栏（413）与 `ChatHeader`（678）；右栏开关按右栏状态在两个位置间移动。
- 影响：两态切换时入口位置跳变，用户难以形成稳定地图；重复实现使 ToolTip、文案与 `AutomationId` 容易漂移（X-02、X-04）；维护时每加一个入口要改三处。
- 修复方向：抽出单一入口清单（名称、图标、命令、ToolTip、`AutomationId`、可见条件），`SidebarRail` 与展开态共用同一数据源渲染；rail 承担一级导航，顶栏只保留会话级动作（历史、导出、重启、新建会话择一主入口）；右栏开关固定在顶栏一个位置或在两处使用同一文案与图标。
- 验证方式：探针与布局树断言 rail 与展开态入口集合来自同一清单；两态截图对照；命令面板与快捷键仍可达每个入口。

**X-02｜P1｜同一动作多种叫法，中英文标签与内部字段名混用｜状态：代码已证实**
- 位置：`Views/MainWindow.axaml:194`（新建会话）、`:678`（新会话）、`:413`（新 agent）、`:410`（在当前工作区启动一个新 agent（新会话））、`:246` / `:490`（新建 agent）、`:4267`（新建对话）、`:4274`（新进程 Tab）；`:375`（TODO）与 `:206` / `:370`（TODO 队列与自动驾驶）；`:354`（自动化任务）与 `:666`（自动化任务（顶层页））；`:708` / `:710`（Chat / Trajectory）；`:400`（AGENT）、`:901`（GOAL）、`:1129` / `:1300` / `:3059` / `:3172`（MODEL）、`:1140` / `:1308`（REASONING EFFORT）、`:3201`（WORKFLOW · RHAI 脚本 / DAG / 预算 / 报告）；`Views/VpnPanel.axaml:138-158`（`enabled`、`subscriptionUrl`、`mixedPort`、`externalController`、`mode`、`pid`、`error` 直接作字段标签）；`Views/AutomationPageView.axaml:215`（Primary 作业）。
- 机制：界面文案以 XAML 与 ViewModel 字面量分散书写，没有共享文案资源或术语表；英文标签沿用参考项目（dsh / ChatACP）的写法。
- 影响：初次使用者无法判断「新建对话」「新进程 Tab」「新 agent」与「新会话」是否同一动作；`RHAI`、`DAG`、`Primary`、`OSC 133`、`stale-write` 等工程词抬高理解门槛；同一概念在不同页面叫法不同，帮助与检索难以统一。
- 修复方向：建立统一术语表（会话、工作区、agent、自动化任务、通知渠道、运行记录、轨迹）并与文案资源挂钩；同一动作统一为一个名字，「新建对话」与「新进程 Tab」按 worker 语义定名或收进同一分组；`GOAL` / `MODEL` / `REASONING EFFORT` 中文化为「目标 / 模型 / 推理强度」（或保留英文并配中文 ToolTip）；`WORKFLOW` 面板标题与自动化抽屉动作名收敛；VPN 字段改中文标签并保留键名 ToolTip。
- 验证方式：术语冲突清单 grep 归零；`ui-surface` 与自动化页截图 / 布局树对照；文案改动不改绑定键名，探针中引用旧文本的断言同步更新。

**X-03｜P1｜设置面板单一滚动、无搜索分组，标签与值暴露配置键名与实现细节，保存语义混杂｜状态：代码已证实**
- 位置：`Views/MainWindow.axaml:3633-3638`（`SettingsCard` 640×560）、`:3643-3645`（单一 `SettingsScroll`）、`:3648-3728`（「运行开关」8 行均为 `Grid ColumnDefinitions="110,*,Auto"` + `optionBtn Content="切换"`）、`:3669`（`auto-continue`）、`:3676`（`primary 创建锁`）、`:3690` 与 `:3696`（「计算机操作」与「Computer Use」相邻重复）、`:3703-3705`（`CUA 授权` Tooltip 写 `allow = 整场直接授权；elicit = 每个请求由客户端询问…`）、`:3710` / `:3719` / `:3727`（三处长段技术说明）、`:3758` / `:3796` / `:3853`（「应用…并写回」按钮）；`ViewModels/MainWindowViewModel.Settings.cs:518`（`自动批准（--always-approve）`）、`:520`（`开启（stale-write 拒绝）`）、`:550`（`开 · maxConsecutive=… · prompt=…`）、`:661-667`（`TerminalSnapshotText` 含 `OSC 133`）、`:681-699`（`ToggleTerminalSnapshot` 直接写回并 `AddAction`）。
- 机制：设置项逐行手写，无分组容器、无过滤输入、无开关控件语义；标签与当前值直接复用配置字段与实现名；终端快照 / 命令历史即改即存，背景图、字体、终端外观需要另点按钮写回。
- 影响：640×560 卡片内浏览 200+ 行设置效率低；用户看到 `--always-approve`、`stale-write`、`allow` / `elicit`、`maxConsecutive` 等实现术语无法理解；无法确认改动是否已生效；键盘与读屏缺少复选框状态语义。
- 修复方向：用既有 `fieldLabel` 分节并在卡片顶部加过滤框；把「值 + 切换」改为 `CheckBox` / 切换语义并保留状态说明；用户标签与配置键分离（键名只进 Tooltip / 诊断节）；统一即改即存与延迟写回的保存提示；长段说明折叠。
- 验证方式：设置卡截图与布局树；Tab 键遍历每项并能读出当前状态；写回 `agents.json` / `coax-terminal.json` 的键值不变（单测 / 探针）。

**X-04｜P1｜快捷键一览与 OnKeyDown 不一致，命令面板不显示快捷键，折叠键作用对象不可见｜状态：代码已证实；键盘作用对象与探针引用需运行验证**
- 位置：`ViewModels/MainWindowViewModel.History.cs:609-636`（`ShortcutList` 25 条）、`Views/MainWindow.axaml:3609-3628`（快捷键浮层，`:3626` 页脚实现细节）、`:3574-3604`（命令面板，行模板 `:3588-3598`）、`ViewModels/MainWindowViewModel.cs:272`（`CommandItem(name, description, source)`）；`Views/MainWindow.LayoutPersistence.cs:1229`（`Ctrl+Shift+Enter` 编排）、`:1237`（`Ctrl+Enter`）、`:1300`（`Ctrl+R`）、`:1085-1090`（终端 `F3` / `Shift+F3`）、`:1093`（`Ctrl+Shift+↑/↓`）、`:1261`（终端内 `Ctrl+Shift+F` 搜索）、`:1109-1134`（`E / l / h / r`，`r` 只在 `_rawTarget != null` 时触发）。
- 机制：一览表与 `OnKeyDown` 是两份独立清单，新增按键只改处理分支；命令面板模型无键位字段；折叠与原始 Markdown 短键依赖最近交互目标，界面无高亮。
- 影响：用户按一览找不到 `Ctrl+Enter`、`Ctrl+Shift+Enter`、`Ctrl+R` 与终端滚动搜索，误判为不支持；页脚暴露 `MainWindow.OnKeyDown`；命令面板无法帮助记忆快捷键；按 `r` 无反应时无法知道原因。
- 修复方向：以单一快捷键表同时驱动 `ShortcutList` 与命令面板键位列，补全遗漏项并分组；删除实现细节脚注，改为用户语气的说明；`E / l / h / r` 的目标行加可见指示或收进已有右键菜单。
- 验证方式：单测比对快捷键表与 `OnKeyDown` 分支集合；快捷键浮层与命令面板截图；`r` 在无 `_rawTarget` 时给出提示（需运行验证）。

**X-05｜P1｜空态与页头直接暴露配置路径、内部术语与实现细节｜状态：代码已证实**
- 位置：`Views/MainWindow.axaml:818-822`（主空态「agent 的工具调用会以 ChatACP 的脊柱行呈现」）、`:3201`（`WORKFLOW · RHAI 脚本 / DAG / 预算 / 报告`）、`ViewModels/MainWindowViewModel.Superagent.cs:74-77`（未配置 Super 模型时指向 `~/.chatacp/agents.json` 的 `superagent.model`）、`ViewModels/Todo/TodoPageViewModel.cs:216-219`（`agents.json todoAutopilot.enabled`）、`Views/NotificationChannelsPageView.axaml:60`（`~/.chatacp/coax-channels.jsonc`）、`:133-135`（`webhook 或飞书 chatId`）、`:178-187`（`lark-cli / OpenAPI`、`oc_…`）、`Views/AutomationPageView.axaml:215`（「所有工作区」的 `Primary` 作业）、`:274`（`tasks.json 的 label`）、`ViewModels/AgentRunPageViewModel.cs:415`（「用户自己的 shell」）、`Views/FileTreePanel.axaml:128-131`（未加载态只有一句「文件树未加载」与「加载」按钮）。
- 机制：空态与页头说明由实现者直接写成，引用内部对象、文件与协议名；部分页面未提供面向用户目标的主操作说明。
- 影响：新用户看到 `agents.json`、`todoAutopilot.enabled`、`coax-channels.jsonc`、`lark-cli`、`oc_…` 等字符串无法直接行动；「脊柱行」「Primary 作业」「用户自己的 shell」需要读源码才能理解；`agents.json` 指向与 ChatACP 共享的文件，误改会影响其他工具。
- 修复方向：空态与页头首句写用户目标并配主操作（自动化与 TODO 已有按钮）；配置路径、键名与协议细节收进「高级 / 配置位置」Tooltip 或诊断区；主空态改为「工具调用会以可折叠的步骤行显示」；AgentRun 空态改为「宿主代 agent 执行的命令」；FileTree 未加载态补一句「点击加载工作区文件」。
- 验证方式：grep 空态与页头不再出现 `agents.json`、`tasks.json`、`coax-channels.jsonc`、`.exe`、`lark-cli`（Tooltip 与诊断区除外）；各页空态截图对照。

**X-06｜P1｜破坏性删除确认不一致：TODO / 自动化 / 通知渠道直接删除，会话有确认条｜状态：代码已证实**
- 位置：`ViewModels/MainWindowViewModel.History.cs:409-420`（`PendingDeleteSession` 与 `PendingDeleteText`「确认删除《{Title}》？磁盘目录会一并移除，不可恢复。」）、`:642-644`（确认后执行）；`ViewModels/Todo/TodoPageViewModel.cs:585-588`（`DeleteTodoAsync` 直接 `store.DeleteTodo`）；`ViewModels/AutomationPageViewModel.cs:288-291`（`Delete` 直接 `AutomationService.DeleteJob`）；`ViewModels/Notifications/NotificationChannelsPageViewModel.cs:162-167`（`Delete` 直接 `FeishuChannelStore.Delete`）、`:259`（编辑态删除同样直接调用）；`Views/MainWindow.axaml:3822-3823`（终端关闭已有可选确认）。
- 机制：只有会话历史实现「待确认状态 + 文案 + 确认 / 取消」交互；其他三处页面行尾「⋯」与编辑抽屉直接执行删除。
- 影响：误点即永久删除 TODO、自动化任务或通知渠道（含 webhook / chatId / appSecret 配置）；用户无法预期哪些删除会追问、哪些不会。
- 修复方向：抽出可复用的行内确认条（沿用 `PendingDeleteSession` 的模式与 `FocusTrap`），接入 TODO、自动化任务、通知渠道行尾删除与渠道编辑态删除；文案写明删除对象、不可恢复范围与附带数据；确认前的命令面板 / 探针路径保持经确认层执行。
- 验证方式：各页点击删除先出现确认条，取消或 Esc 后数据保留；删除后列表刷新；探针与单测同步断言。

**X-07｜P2｜行尾「⋯」与部分图标动作缺 ToolTip / 无障碍名，左栏工作区与会话树无过滤｜状态：行号代码已证实；弹层内容与键盘可达性需运行验证**
- 位置：`Views/TodoPageView.axaml:139/200/269/327`、`Views/AutomationPageView.axaml:132`、`Views/NotificationChannelsPageView.axaml:104`（`<Button Classes="tool" Content="⋯">` 所在行未见 `ToolTip.Tip`）；`Views/MainWindow.axaml:459-570`（`WorkspaceTree` 无过滤输入）；`Views/MainWindow.axaml:178-265` / `:331-395`（rail 与展开态图标钮只有部分 ToolTip 带快捷键）。
- 机制：行尾更多菜单依赖图标自解释，未写 ToolTip 与无障碍名；左栏树只提供滚动浏览，无筛选。
- 影响：不熟悉图标的用户需要逐个个点开「⋯」才知道能做什么；读屏用户听到空名；工作区与会话较多时查找成本高。
- 修复方向：为「⋯」与无提示图标钮补 `ToolTip.Tip`（含菜单摘要）与 `AutomationProperties.Name`；左栏复用既有筛选输入为工作区与会话树提供过滤（不新增页面，可与命令面板共用匹配逻辑）。
- 验证方式：grep 断言每个按钮有 ToolTip / Name（或白名单）；读屏走查「⋯」名称；侧栏过滤输入按键与空结果提示截图。

**X-08｜P2｜上下文用量浮层仅鼠标悬停可见，面板不参与命中测试｜状态：代码已证实；键盘路径需运行验证**
- 位置：`Views/MainWindow.axaml:1171-1173`（`ContextDonutHit` 只挂 `PointerEntered` / `PointerExited`）、`:3546-3553`（`ContextUsagePopover` `IsHitTestVisible="False"`）、`Views/MainWindow.FlyoutLayout.cs:825-837`（140 ms 悬停延迟打开）、`Views/ContextUsagePanel.axaml:8`（设计注释：面板只读、不抢焦点）。
- 机制：浮层由指针进入环形图触发，布局在覆盖层之外，不接收焦点也不可固定。
- 影响：只用键盘的用户无法查看回合与会话 token 用量；鼠标移开后信息消失，无法选中复制模型与用量数值。
- 修复方向：为 `ContextDonutHit` 增加可点击 / 可键盘聚焦的打开路径（复用 `FocusTrap` 与既有浮层定位），悬停快捷打开保留；面板内容允许文本选择或提供复制入口（复用现有右键菜单 / 按钮模式）。不新增页面或指标。
- 验证方式：Tab 聚焦到环形图后 Enter / Space 打开，Esc 关闭且焦点归还；截图对照；鼠标悬停行为不回归。

**X-09｜P2｜自定义按钮类未见显式 `:focus-visible` 规则，焦点环可见性未逐一验证｜状态：样式省略已证实；可见性需运行验证**
- 位置：`Themes/SemiCompat.axaml:22-28`（全局 `DefaultFocusAdorner` 两层描边）、`App.axaml:119-122`（说明）、`Themes/CoaxControls.axaml:423-426`（仅 `optionBtn` 与 `optionBtn.primary` 有 `:focus-visible`）；`Themes/MainWindowStyles.axaml`、`Themes/Scoped.Chat.axaml`、`Themes/Scoped.Sidebar.axaml`、`Themes/Scoped.Details.axaml` 无 `:focus-visible` 规则；对应类 `railBtn`、`iconBtn`、`tabClose`、`chatTab`、`ftRow`、`suggestionChip` 定义在 `CoaxControls.axaml` / `MainWindowStyles.axaml`。
- 机制：样式按类逐个覆写模板时未同步焦点态，部分模板可能清空 `FocusAdorner` 或把焦点态与 hover 合并。
- 影响：键盘用户 Tab 经过图标钮、页签、文件树行或空白建议时可能看不到焦点位置，无法配合读屏与键盘完成操作。
- 修复方向：为上述类补与 `optionBtn` 同源的 `:focus-visible` 描边（遵循 `App.axaml:119-122` 不叠加 BoxShadow 的约束），在主题文件内定义一次复用；确保鼠标点击不触发焦点环。
- 验证方式：键盘 Tab 走查每个类的焦点环截图（需运行验证）；`probe.ps1 shot ui-surface -Full` 不回归；对比度采样。

**X-10｜P2｜`AccessibilityNames.Apply` 只覆盖浮层，主树动态行缺可读名；六个视图无 `AutomationId`｜状态：代码已证实；读屏与 UIA 表现需运行验证**
- 位置：`Services/FocusTrap.cs:70`（进入浮层时调用）、`Views/MainWindow.FlyoutLayout.cs:49`（覆盖层实例化时调用，另见 `MainWindow.Probes2.cs:73/132` 探针）；`Services/AccessibilityNames.cs:18-22`（`PositionalIds`）、`:33`（跳过模板内控件）、`:73-125`（视觉路径型 ID）；`QuickOpenView.axaml`、`FileViewerPanel.axaml`、`TerminalPanel.axaml`、`SourceControlPanel.axaml`、`VpnPanel.axaml`、`ContextUsagePanel.axaml` 的 `AutomationProperties.AutomationId` 计数为 0；`MainWindow.axaml` 28 处、`TodoPageView.axaml` 3 处、`AutomationPageView.axaml` 4 处。
- 机制：名称补全只在浮层生命周期调用，主树动态生成的工作区行、会话行、页签、菜单项从未进入 `Apply`；部分页面完全依赖视觉位置。
- 影响：读屏与 UIA 自动化对动态列表项只能读到模板兜底名；探针与外部自动化难以稳定定位快速打开、文件查看器、终端、源代码管理、VPN 与上下文面板控件。
- 修复方向：在主树动态行生成 / 集合变更时（复用现有 `AccessibilityNames.Apply` 规则）补名；为六个视图的关键交互控件声明 `AutomationId`；位置型 ID 仅保留兜底并在探针中标不稳定。
- 验证方式：Narrator / NVDA 走查动态行与六个视图；`ui.tree` / 探针断言 `AutomationId` 稳定且 `unstable:false`。

**X-11｜P2｜9–10.5px 小字号与 38 处硬编码 `FontSize` 不随字号设置缩放｜状态：代码已证实；暗底可读性需运行验证**
- 位置：`Views/MainWindow.axaml:238`（运行计数徽标 `FontSize="9"`）、`:327` / `:360` / `:446` / `:538` / `:546`（10）、`:2987`（10.5）；`Views/QuickOpenView.axaml:50` / `:65`（10.5）；`Views/NotificationChannelsPageView.axaml:153`（11）、`Views/AutomationPageView.axaml:180`（11）；Views 共 38 处字面量 `FontSize`；字号设置写入 `ChromeFontSize` 等（`MainWindow.axaml:3784-3788`）后只影响引用 `CoaxFs*` 动态资源的文本；`AGENT.md` §2「13px 正文；小字压在暗底时要保证对比度」。
- 机制：图标徽标、计数与元信息直接写字号，未引用 `CoaxFsChrome` / `CoaxFsThoughtMeta` 等动态资源。
- 影响：小字在暗底与高 DPI 下可读性下降；用户调大「界面与列表」字号时这些文本不跟随，界面出现两套尺度。
- 修复方向：9–10.5px 抬到可读下限（或随 `CoaxFsChrome` 缩放）；硬编码 `FontSize` 改动态资源；对确实需要更小的徽标建立专用令牌并保证对比度。
- 验证方式：暗底截图像素采样对比度；调整「界面与列表」字号后徽标与元信息同步缩放截图；grep 字面量归零。

**X-12｜P2｜Views 与 Themes 仍有 57 处硬编码色值，两处作用域样式重复同一组 token 色｜状态：代码已证实**
- 位置：`Views/MainWindow.axaml:1377`（`#66000000` 遮罩）、`:2311/2317/2359/2362`（BoxShadow）、`:3537`（`#00000055`）、`:3570`（`#000000B0`）；`Views/QuickOpenView.axaml:15/37/38`；`Views/VpnPanel.axaml:11/48`；`Views/AutomationPageView.axaml:328`（`#AA000000`）；`Themes/MainWindowStyles.axaml:47`（`#E81123`）；`Themes/CoaxControls.axaml` 15 处（147、391、464、561、600、924、1261-1263、1316、1323、1333 等）；`Themes/Scoped.Chat.axaml` 10 处；`Themes/Scoped.Sidebar.axaml:222-237` 与 `Themes/Scoped.Details.axaml:2206-2221`（`#FFD19A5B`、`#FF8FBC8F`、`#FF9F80C9`、`#FF7DA8DF`、`#FF87B98A`、`#FFC586C0` 两处完全相同）。
- 机制：部分遮罩、阴影、图标语义色与关闭按钮悬停色写死在 AXAML；作用域样式各自复制同一组文件类型色。
- 影响：切换主题包或调整调色板时这些区域不同步；同一语义两处维护，修改容易漏。
- 修复方向：遮罩与阴影改为 `CoaxPalette` 的语义资源；文件类型色收拢到一处主题字典由两个作用域引用；保持「半透明色在落点底色上合成」规则（`AGENT.md` §2）。
- 验证方式：grep 硬编码计数归零或进入白名单；主题包切换前后同位置截图像素采样对照。

**X-13｜P2｜`Window.noMotion` 只覆盖两个选择器，空态呼吸与 `StartupVeil` 淡出未纳入｜状态：代码已证实；关闭动效后的实际表现需运行验证**
- 位置：`App.axaml:124-131`（`Window.noMotion Border.chMenu`、`Window.noMotion Border.navPopover` 两条过渡置空）；`Themes/Scoped.Chat.axaml:1126-1171`（`emptyGlow` 3.2 s、`emptyRing` 12 s 动画）、`:1182-1204`（`emptyCore` 2.4 s）；`Views/MainWindow.axaml:4480-4492`（`StartupVeil` 160 ms `SplineEasing` 淡出，注释称动效关闭时硬切，但 Transition 定义未受 `noMotion` 影响）。
- 机制：`noMotion` 规则按选择器逐条列举，新增动画未同步登记；`StartupVeil` 的退场由 code-behind 控制，与样式断开。
- 影响：系统关闭「显示动画」或设置「界面动效」关闭后，空态呼吸与启动淡出仍可能播放；公开动效设置与实现不一致。
- 修复方向：将空态动画与启动遮罩纳入 `noMotion` 规则，或统一由 `MotionPolicy` 在运行时决定是否挂 Transition / Animation；新增动画时在样式模板内统一走开关。
- 验证方式：关闭动效后启动与空态截图 / 录屏（需运行验证）；grep 断言所有 `Animation` / `Transitions` 受 `noMotion` 或 `MotionPolicy` 控制。

**X-14｜P2｜加载措辞两套；空态建议偏开发者场景｜状态：代码已证实**
- 位置：`Views/MainWindow.axaml:598-602`（`ChatSkeleton`「正在准备工作区…」）与 `:4497`（`StartupVeil`「正在载入工作区…」）；`ViewModels/MainWindowViewModel.cs:2701-2707`（`EmptySuggestions`：「读一遍当前仓库，列出这次要改的文件」「写一个 Rhai workflow 脚本并跑一遍」「解释刚才的改动，指出其中的风险」）、`:2709-2714`（`UseSuggestion` 只填充 `InputText` 不发送，正面）。
- 机制：两处加载提示分别写在 XAML 中，未共用文案；空态建议按开发者工作流编写。
- 影响：同一启动流程先后出现两种措辞，弱化「同一系统」感；非开发者用户看到 Rhai workflow 建议无法代入，建议 chip 与普通会话预期不一致。
- 修复方向：统一为一条加载措辞（二选一或共用资源）；`EmptySuggestions` 按当前工作区类型 / 是否配置工作流给出更通用的建议，保留「只填不发」行为与现有三条中与编辑器场景匹配的部分，工作流建议加前提说明。
- 验证方式：启动过程截屏 / 布局树文案对照；空态截图；`UseSuggestion` 单测保持只填不发。

**X-15｜P2｜设置页诊断事实表把宿主专用键与内部路径暴露在普通设置区，并在打开面板时启用 PF3 归因｜状态：代码已证实**
- 位置：`ViewModels/MainWindowViewModel.Settings.cs:574-618`（`RefreshSettingsFacts`）、`:583-608`（`EOL/BOM`、`配置共用` 路径、`VPN（vpn.enabled）`、`workers.maxWorkers`、`workers.injectMcpToPrimary`、`wci.llm`、`主题包目录`、`宿主工具桥` URL、`桥契约清单`、`桥工具白名单`、`agent 终端条目`）、`:609-611`（`UiWorkScheduler.SourceAttributionEnabled = true` 与 `UI 时间片（PF3）`）、`:613-617`（`日志级别（log.level）`、`宿主专用键` 列出 `logTraffic / debugAgent / detachedSpawn / inspector.refreshMs / statusBar.showBilling`）；`Views/MainWindow.axaml:3858-3869`（`SettingsFacts` 直接平铺在设置卡底部）。
- 机制：诊断事实与普通设置放在同一滚动区；打开设置即打开 PF3 来源归因，改变了运行期归因开关。
- 影响：普通用户看到 `宿主专用键`、`wci.llm`、`桥白名单` 等与日常设置无关的内容；打开设置面板会启用归因计量，影响性能读数与诊断语义。
- 修复方向：诊断事实移入默认折叠的「诊断」节（沿用 `fieldLabel` + 可展开容器），`宿主专用键` 从默认可见区移出；`SourceAttributionEnabled` 只在诊断节展开时开启并在关闭时复位；保留全部字段，仅调整暴露层级。
- 验证方式：设置卡首屏截图不含诊断字段；折叠节可展开；打开 / 关闭设置前后 `UiWorkScheduler.SourceAttributionEnabled` 状态断言（单测或探针）。

### 4.8 汇总表

| ID | 级别 | 领域 | 一句话结论 | 状态 |
|---|---|---|---|---|
| S-01 | P0 | 授权 | `automation.create` / `automation.run` 免审批可执行任意脚本 | 代码已证实 |
| S-02 | P0 | 授权 | `Destructive: true` 不参与门禁，5 条删除 / 回滚命令免确认 | 代码已证实 |
| P-01 | P0 | 持久化 | `SharedConfig` 无锁裸写 + 损坏回空覆盖 | 已修复（B0-2，2026-12-18；`Agents` 只读缓存归 B1-C 2026-12-19） |
| S-03 | P1 | 授权 | 缺省自动允许权限；反向终端桥无工作区约束 | 代码已证实 / 接线需运行验证 |
| S-04 | P1 | 授权 | MCP 终端读取开关可绕过；`tools/call` 不过滤 | 代码已证实 |
| S-05 | P1 | 授权 | 宿主工具桥路径解析无工作区边界 | 代码已证实 |
| S-06 | P1 | 安全 | BrowserCdp 放宽 Origin、profile 在工作区、输出越界、缓冲无上限 | 已修复（B1-3，2026-12-19；B1-C 补截图 `note`；竞争需运行验证） |
| S-07 | P1 | 安全 | 本地管道 ACL / token 传递 / 鉴权不一致 | 代码已证实 |
| S-08 | P1 | 安全 | 含 token 的清单文件无原子写与权限收紧 | 代码已证实 |
| S-09 | P1 | 授权 | TODO 自动驾驶提示词暴露 host-bridge token | 代码已证实 |
| S-10 | P1 | 终端 | 旧路径 OSC 52 无限制写剪贴板；OSC 8 表无上限 | 已修复（B1-3，2026-12-19；B1-C 订正 XTerm `MaxClipboardBytes` 口径；默认路径需运行验证） |
| C-01 | P1 | 会话 | 按 method 全量取消 pending，误取消其他会话 | 已修复（B2-1，2026-12-19） |
| C-02 | P1 | 会话 | 回放抑制窗每帧顺延，实时更新长期被吞 | 已修复（B2-1，2026-12-19；真实 leader 流量频率需运行验证） |
| C-03 | P1 | 会话 | 宿主连接确定性错误重试 40 次（约 14 s） | 已修复（B2-2，2026-12-19；发布产物路径解析需运行验证） |
| C-04 | P1 | 会话 | Superagent 回合槽竞态、计数无锁、写盘 fire-and-forget | 已修复（B2-2，2026-12-19） |
| C-05 | P1 | 调度 | `PendingUpdateQueue` 软硬上限倒挂，背压阻塞 5 秒 | 已修复（B2-3，2026-12-19；去 DOM 需 `GrokUpdate` reader 入口、溢出未读回上限归 B2-6、Spike 需运行验证） |
| C-06 | P1 | 调度 | `SessionRuntime` 裁剪 O(n²)，每片全表扫描 | 已修复（B2-3，2026-12-19；滚动锚定与 `fold -Full` 读数需运行验证） |
| C-07 | P1 | 调度 | `UiWorkScheduler.Requeue` 重置老化，低档饿死 | 已修复（B2-3，2026-12-19；真实交互负载待运行验证） |
| C-08 | P1 | 自动化 | `BuildContext` 同步 git、正则无超时、锁内回调 | 代码已证实 / 频率需运行验证 |
| C-09 | P1 | 自动化 | `TaskRunner` 全量读输出再截断 | 代码已证实 |
| C-10 | P1 | 并发 | 跨线程同步等待 UI 调度器 | 代码已证实 / 死锁需运行验证 |
| T-01 | P1 | 终端 | `PtyOutputFanout` 每读端无界队列 | 已修复（B2-4，2026-12-19；两条渲染路径截断标记显示与长跑需运行验证） |
| T-02 | P1 | 终端 | `TerminalHost.SendAsync` 持锁同步阻塞写 | 已修复（B2-4，2026-12-19；`Input` 保留 `isAsync: false`；真实终端粘贴 UI 帧需运行验证） |
| P-02 | P1 | 持久化 | 五套持久化策略并存；`AtomicFile` 缺字节 / 流重载、rev 与锁内读改写组合入口 | 已修复（B1-C，2026-12-19；掉电需运行验证） |
| P-03 | P1 | 持久化 | `WritePipeline` 直接覆盖写目标文件 | 已修复（B1-C，2026-12-19；崩溃窗口需运行验证） |
| P-04 | P1 | 持久化 | 验证日志非原子；输入文件写在工作区无轮转 | 已修复（B1-C，2026-12-19；掉电 / 强杀待运行验证） |
| U-01 | P1 | 工程 | 探针 / 取证 23,596 行编入生产程序集 | 代码已证实 |
| S-11 | P2 | 安全 | VPN 内核任意 URL 下载执行，无签名 / 哈希 | 已修复（B1-5，2026-12-19；B1-C 补面板入口 P2-9） |
| S-12 | P2 | 安全 | FeishuCard 经 `cmd.exe` 拼接参数 | 已修复（B1-5，2026-12-19；B1-C 补 shim 正则超时 P2-10） |
| S-13 | P2 | 安全 | 本地桥请求体 / 正则 / 目录枚举无上限 | 已修复（B1-5，2026-12-19；B1-C 残留 P2-1…P2-6 收口） |
| S-14 | P2 | 安全 | 终端信任判定参数拆分与符号链接绕过 | 代码已证实 / 构造由单测覆盖（B1-5，2026-12-19） |
| S-15 | P2 | 安全 | 单实例管道 `ReadLine` 无上限；后台线程触发 `Forwarded` | 代码已证实 |
| S-16 | P2 | 自动化 | `TodoAutopilot` 租约提前释放与每拍 IO | 代码已证实 |
| C-11 | P2 | 调度 | `SessionController.Flush` 热路径分配计量；注释漂移 | 代码已证实 |
| C-12 | P2 | 会话 | `AcpClient` leader 持锁同步等待异步写；反向请求无界派发 | 代码已证实 / 影响需运行验证 |
| C-13 | P2 | 生命周期 | 订阅与定时器生命周期约定不统一 | 代码已证实 |
| C-14 | P2 | Superagent | Anthropic 客户端无重试分类、SSE 单坏事件中断、脱敏有限 | 代码已证实 |
| C-15 | P2 | 持久化 | `GrokTranscriptLog` 未实现 `IDisposable` | 代码已证实 |
| T-03 | P2 | 终端 | ConPTY 启动失败路径句柄泄漏 | 已修复（B2-4，2026-12-19；真实 conhost 句柄计数需运行验证） |
| T-04 | P2 | 终端 | 回放净化器过宽 / 重复；状态与解码器重置缺口 | 代码已证实 |
| T-05 | P2 | 终端 | PTY 客户端读无超时、`KillAsync` 不等待、退出事件反射 | 代码已证实 / AOT 需运行验证 |
| T-06 | P2 | 终端 | 终端渲染双轨并存导致策略分裂 | 代码已证实 |
| P-05 | P2 | 持久化 | `CompactionDigest` 非原子清空日志 | 已修复（B1-C，2026-12-19） |
| P-06 | P2 | 持久化 | `GrokTranscriptLog` sidecar 直接覆盖 | 已修复（B1-C，2026-12-19；掉电 / 截断重建待运行验证） |
| U-02 | P2 | 工程 | `ScheduleExit` 定时器未释放 | 代码已证实 |
| U-03 | P2 | 可访问性 | 虚拟化会话流无 peer / live region；位置型 ID 不稳定 | 代码已证实 / 读屏需运行验证 |
| U-04 | P2 | 工程 | 生产 `async void` 与同步阻塞面分散 | 代码已证实 |
| U-05 | P2 | 内存 | `MemoryGuard` 静态可变与阈值口径分散 | 代码已证实 |
| U-06 | P2 | 工程 | 多个单文件超过 1,000 行，职责集中 | 代码已证实 |
| C-16 | P0 | 会话 | `DrainQueueAsync` 多入口重入、先出队后发送、跨线程改绑定队列 | 代码已证实 / 触发频率需运行验证 |
| C-17 | P0 | 会话 | `SendAsync` 忙碌检查与占用间隔 `await`；回合尾在线程池写绑定状态 | 代码已证实 / 触发条件需运行验证 |
| C-18 | P1 | 调度 | `PendingUpdateQueue` 锁内同步 IO 与 JSON 解析 | 代码已证实 / 帧耗时需运行验证 |
| C-19 | P1 | 调度 | 队列 `Dispose` / `Clear` 与等待者竞态；生产路径未 `Dispose` | 代码已证实 |
| C-20 | P1 | 会话 | `CreateAsync` 失败路径不停进程、不移除、不解绑 | 代码已证实 / 子进程残留需运行验证 |
| C-21 | P1 | 会话 | `CreateAsync` 池线程写绑定状态；服务启动非原子且失败不重试 | 代码已证实 / 跨线程异常需运行验证 |
| C-22 | P1 | 会话 | `LoadAsync` 先取消后登记归属；`ClaimLeaderSession` 用活动工作区归属表 | 代码已证实 / 跨窗口需运行验证 |
| C-23 | P1 | 生命周期 | 休眠仅当前工作区、草稿不校验会话、`Hibernating` 卡死 | 代码已证实 / 内存读数与草稿落点需运行验证 |
| C-24 | P1 | 生命周期 | 回收定时器无单飞、`ReclaimAsync` 竞态且未清队列与行 | 代码已证实 / 回收期间交互需运行验证 |
| C-25 | P1 | 内存 | `MemoryGuard` 等会话键用工作区局部 `LocalId`，跨工作区撞键 | 代码已证实 |
| C-26 | P2 | 调度 | `UiWorkScheduler` 队列无界、逐项 `Dispatcher.Post`、绕过 `IUiDispatcher` | 代码已证实 / 队列深度需运行验证 |
| C-27 | P2 | 会话 | fire-and-forget 状态路径：延迟刷新、压缩节流、`SendTextAsync` 恒真、额度回包 | 代码已证实 / 失败与切换行为需运行验证 |
| C-28 | P2 | 生命周期 | `WorkspaceRuntime` 构造任务未链接关闭令牌、`ReadOnUiAsync` 异常未收口 | 代码已证实 / 关闭时序需运行验证 |
| U-07 | P1 | UI | `RebuildDisplay` 漏 `TruncationRow.Detach()`，订阅与对象图滞留 | 代码已证实 / 滞留量需运行验证 |
| U-08 | P1 | UI | 选区拖拽全树扫描并清全部选区；`_adapters` 只增不减；锚点回收后冻结 | 代码已证实 / 卡顿与触发频率需运行验证 |
| U-09 | P1 | UI | 流式表格整表重建、每次 `OnParsed` 清选区、每片全量 `Strip` / `Split` | 代码已证实 / 卡顿时长需运行测量 |
| U-10 | P1 | UI | `ModelRunSource` 线性查找、命中三次遍历、每次移动新建 `Cursor` | 代码已证实 / 开销需 profiler 验证 |
| U-11 | P1 | UI | 折叠 / 隐藏 `MarkdownView` 仍随分片重建 | 代码已证实 / 重建次数需运行验证 |
| U-12 | P1 | UI | `ReleaseParsedState` 漏清索引与交互状态；`RestartImages` 不 `Dispose` | 代码已证实 / 泄漏规模需运行验证 |
| U-13 | P2 | UI | 流式行每次全量 `ToString` 与比较；`IsInsideFence` 从 0 扫描 | 代码已证实 / 占比需运行测量 |
| U-14 | P2 | UI | 面板无消费者均值估算与全表求和；展开历史行数无上界 | 代码已证实 / 掉帧幅度需运行测量 |
| U-15 | P2 | UI | AutoScroll 释放后可重建、静态事件无隔离、水合定时器不释放 | 机制已证实 / 触发频率需运行验证 |
| U-16 | P2 | UI | Ctrl+A 只选已实现目标；宿主 `KeyDown` 不区分来源 | 部分代码已证实 / 焦点冲突需运行验证 |
| U-17 | P2 | UI | 粘性提示与锚点每次滚动 / 16 ms 全树扫描并全文 `Split` | 代码已证实 / 每帧开销需 profiler 验证 |
| U-18 | P2 | UI | 每追加一行整窗规范化重建；`SameEntrySet` O(m²) | 代码已证实 / 卡顿阈值需运行测量 |
| U-19 | P2 | UI | `MeasureMarkdown` 为所有块建 `TextLayout`；`LayoutKeep=48` 常驻 | 代码路径已证实 / 内存量与冻结需运行测量 |
| U-20 | P2 | UI | 预取故障越过 `try/catch`；`ToolRow.Dispose` 后台释放不观察不等待 | 代码已证实 / 异常表现需运行验证 |
| X-01 | P1 | UI 布局 | 导航入口在 rail、展开侧栏、顶栏三处重复，两态位置不一致 | 代码已证实 |
| X-02 | P1 | 文案 | 同一动作多种叫法，中英文标签与内部字段名混用 | 代码已证实 |
| X-03 | P1 | 设置 | 设置面板单滚动无搜索，标签与值暴露配置键与实现细节，保存语义混杂 | 代码已证实 |
| X-04 | P1 | 快捷键 | 快捷键一览与 `OnKeyDown` 不一致，命令面板不显示键位，折叠键目标不可见 | 代码已证实 / 行为需运行验证 |
| X-05 | P1 | 空态 | 空态与页头暴露配置路径、内部术语与实现细节 | 代码已证实 |
| X-06 | P1 | 防错 | TODO / 自动化 / 通知渠道删除无确认，会话删除有确认 | 代码已证实 |
| X-07 | P2 | 可发现性 | 行尾「⋯」与部分图标缺 ToolTip / 无障碍名，左栏树无过滤 | 代码已证实 / 弹层内容需运行验证 |
| X-08 | P2 | 可发现性 | 上下文用量浮层仅悬停可见，面板不可命中 | 代码已证实 / 键盘路径需运行验证 |
| X-09 | P2 | 可访问性 | 自定义按钮类未见显式 `:focus-visible`，焦点环可见性未逐一验证 | 样式已证实 / 可见性需运行验证 |
| X-10 | P2 | 可访问性 | `AccessibilityNames` 只覆盖浮层；六个视图无 `AutomationId` | 代码已证实 / 读屏需运行验证 |
| X-11 | P2 | 排版 | 9–10.5px 小字号与 38 处硬编码 `FontSize` 不随设置缩放 | 代码已证实 / 对比度需运行验证 |
| X-12 | P2 | 主题 | 57 处硬编码色值，两处作用域重复同一组 token 色 | 代码已证实 |
| X-13 | P2 | 动效 | `noMotion` 只覆盖两个选择器，空态动画与 `StartupVeil` 未纳入 | 代码已证实 / 表现需运行验证 |
| X-14 | P2 | 文案 | 加载措辞两套；空态建议偏开发者场景 | 代码已证实 |
| X-15 | P2 | 设置 | 诊断事实表暴露宿主键与内部路径，打开设置即启用 PF3 归因 | 代码已证实 |

## 5. 只针对已有功能的优先级路线图

### 5.1 路线图约束

- 只调整已有功能：不新增设置项、不新增页面、不新增工具、不新增自动化能力；涉及交互变化仅限于「危险操作需要确认」「越界路径被拒绝」「关闭的开关真正生效」等已有行为的一致性修正。
- 每批先写 5 行契约（目标、非目标、验收证据、允许放宽项、时间盒），遵守 `AGENT.md` §5：默认验证止于 `build.ps1 -Dev -Fast`；涉及探针覆盖点时按 `probe.ps1 shot <场景>` 快档迭代、收尾跑一次 `-Full`；server 逻辑改动按命名空间过滤跑单测；本计划不改变默认迭代规则。
- 每批实施时同步在 `docs/design/` 留档证据（改动前后同位置对照、单测与探针读数），提交前按 `AGENT.md` §8 扫描临时调试开关与噪声。

### 5.2 B0：P0 热修（安全、数据保全与回合独占）——最小改动、最高收益

B0 = 5 条 P0 + S-03（P1，随审批语义一并落地）；2026-12-18 已实施（B0-1…B0-4），各条实施状态与证据见对应「实施（B0-x）」行。

| 序号 | 条目 | 改动要点 | 依赖 | 验收方式 | 实施状态 | 证据 |
|---|---|---|---|---|---|---|
| B0-1 | S-01、S-02 | `CoaxCommandRegistry.ExecuteAsync` 对 `RequiresApproval || Destructive` 默认拒绝（+ 运行时审批谓词，异常 fail-closed）；修正 5 条描述符并覆盖第 6 条 `notification.channels.delete`；自动化命令携带 `script` / `precheck` / `task` 时强制审批；`automation.edit` / `run` / `enable` 按目标命令类作业复核、`automation.create` 的 `action=jobToggle` 按目标作业复核；`todo.create` / `todo.edit` 对 `checksJson` 命令检查项、`todo.complete` 对非 `fileContains` 检查项强制审批（查不到条目 / 形状异常 fail-closed），MCP `todo_append_check` 拒绝命令类检查项；MCP `todo_complete` 不经注册表门禁，执行条目自带检查项（命令类检查项来源已由 `todo.create` / `todo.edit` 谓词与 `todo_append_check` 拒绝约束，并受单 token 约束 `ActiveIdMismatch`）；直接工具 `create_automation` / `create_todo` 改走注册表同一门禁；`SuperagentTools` 自动继续轮返回 `PERMISSION_REQUIRED_AUTO`（已具备，无需改动）；`coax_capabilities` 的 `requiresApproval` 同步 | 无 | 单测：所有 `Destructive` 命令未审批被拒（`autoContinue` → `_AUTO`）且 handler 未调用；`automation.create` / `edit` / `run` / `enable` 未审批被拒；TODO 命令检查项与 `jobToggle` 未审批被拒；`superagent` 探针回归（已运行 20/20） | 已实施（2026-12-18；一次性审批票据归 B1，当前模型侧恒拒，属待用户确认放宽项） | `Superagent/CoaxCommandRegistryTests.cs`、`Superagent/SuperagentCommandSurfaceTests.cs`、`Superagent/SuperagentCapabilityTests.cs`、`Superagent/SuperagentTodoAutomationTests.cs`、`Todo/TodoAutopilotTests.cs` |
| B0-2 | P-01 | `SharedConfig.Save` 走 `AtomicFile.Acquire` + `AtomicFile.WriteAllText`（同时为 `AtomicFile` 补 `Flush(true)`）；`Load` 区分缺失 / 损坏并隔离；锁内重读磁盘根 + 重放 `Set` / `Remove` / `Update` 操作 + 原子替换；`SaveAgentConfig` / `DeleteAgentConfig` 改走操作记录；`Save` 失败原因经 `LastSaveError` / `SaveFailureText` 传到 UI 与日志（不再静默忽略）；`Agents` 只读缓存归 B1-4 | 无 | 单测并发写、损坏隔离、缺失创建、`.bak` 保留、锁超时；`config.read` 工具回归（脱敏不变） | 已实施（2026-12-18；`Agents` 缓存归 B1-4） | `SharedConfigTests.cs`、`AtomicFileTests.cs`；`Superagent/SuperagentPolicyTests.cs` 与 `config.read` 回归随全量通过 |
| B0-3 | S-03 | 已核实：窗口统一注入（`MainWindowViewModel.Agent.cs:1720`）、worker 单独注入（`WorkerPool.cs:1434`）；B0 只改缺省策略与终端桥边界：`GrokSession` 无选择器默认拒绝；`GrokTerminalBridge` 校验 `cwd` 在工作区内（解析链接，目录须已存在）、`useShell` 默认 `false`（`shell=true` 仅显式 `AllowShell` / `TerminalAllowShell` 放行）与 `env` 键（黑名单扩展，白名单归 B1）；终端桥使用会话级取消令牌；agent 侧 `--always-approve` 归 B1 | B0-1 的审批语义 | 单测无选择器返回 `cancelled`；越界 `cwd` / junction / 危险 env 被拒；`shell=true` 默认拒绝 / 显式放行；运行验证自动继续 / TODO / cron `@super` 路径行为（未运行） | 已实施（2026-12-18；agent 侧 `--always-approve` 归 B1；探针未运行） | `GrokSessionSecurityTests.cs`；`Coax.Acp/GrokTerminalPolicy.cs` |
| B0-4 | C-16、C-17 | `SendAsync` 以每会话代次令牌原子占用回合槽（`SendHostAsync` 共用，`EndTurn(token)` 只释放自己那一代，防双重释放 / 外部释放误清后继回合）；`Busy` 同值写入不推进代次、`SuperSurfaceRouting.Capture` 不回写 `Busy`（防在途令牌失效 / 误释放）、槽失效记 `[turn]` 日志；自动继续链内持槽 / 链尾释放、`DrainQueueAsync` 加单飞并在消息已被消费 / 处理后才出队（`SendQueuedAsync` 返回 `bool`：空消息 / 图片超预算结算返回 true 不保证开启回合，忙碌 / 重连 / 失败保留队首并记日志）、调用点观察返回任务；回合尾 / `OnSendBegin` / `OnPrimaryTurnCompleted` 的绑定状态写入经 `_ui` 回到 UI 线程（`CreateAsync` 的线程归属归 B2-6 / C-21） | 无 | 单测并发 `SendAsync` 仅 1 次进入 `PromptAsync`；并发排空只发队首一条；注入发送异常断言消息留队首；宿主回合结束触发排空后新回合槽不被清；在途回合期间同值写 `Busy = true` / 调用 `Capture` 后回合结束仍释放槽；绑定线程断言；`probe.ps1 shot` 排队发送场景回归（未运行） | 已实施（2026-12-18；排队发送探针 / Spike 未运行） | `SessionControllerConcurrencyTests.cs`、`Superagent/SuperSurfaceRoutingTests.cs` |

**运行验证说明**：表中「验收方式」的探针项中 `pwsh -File scripts/agent/probe.ps1 shot superagent`（total=20 pass=20 fail=0）与 `automation-super`（total=7 pass=7 fail=0）已运行全绿；其余探针场景、Spike `TurnStopScenario`、AOT 与真实宿主交互尚未执行（P2-8）。已验证项为 `build.ps1 -Dev -Fast`（`-NoKill -OutDir artifacts/preflight/bin`，0 warning / 0 error）与 desktop 全量单测 792 例全绿（2026-12-18，B0 最终收口轮连续两次全绿），详见 §7 第 2、6 条。探针面直接调用（非模型可达，放宽项）：`MainWindow.AutomationSuperProbe.cs:152-153`（`AutomationService.UpsertJob`）、`:163-164`（`SuperagentTools.CreateAutomationCoreAsync`）不经注册表门禁；`AutomationService.DeleteJob` 直连清理站点：`MainWindow.AutomationSuperProbe.cs:198`、`MainWindow.SuperagentProbe.cs:344-345` 与 `:365-366`、`MainWindow.Evidence.cs:2866-2869`。

**出口条件**：B0 四项单测全绿；`build.ps1 -Dev -Fast` 0 warning / 0 error；不改变正常交互流程的探针（`superagent`、`automation-super`）保持全绿；审计日志记录拒绝与审批结果；并发双回合与丢失消息的回归用例通过。

### 5.3 B1：信任边界与持久化一致性

B1-A = B1-1 + B1-2 + B0 放宽项收口（终端 env 白名单、agent 侧 `--always-approve`、一次性审批票据评估结论）；2026-12-18 已实施，验证读数见 §7 第 2 / 6 条。

B1-B = B1-3 + B1-5 + 前批残留 P2 收口（S-06、S-09、S-10、S-11…S-14、注释漂移、`GrokSession.WithLog` 字段保留、junction 测试显式失败、`PtyHostServer` 管道工厂、`AtomicFile` 重试钩子等）；2026-12-19 已实施，验证读数见 §7 第 2 / 6 条。

B1-C = B1-4（P-02…P-06、`Agents` 只读缓存）与残留 P2-1…P2-11 收口；2026-12-19 已实施，验证读数见 §7 第 2 / 6 条。

| 序号 | 条目 | 改动要点 | 依赖 | 验收方式 | 实施状态 | 证据 |
|---|---|---|---|---|---|---|
| B1-1 | S-07、S-08、S-15 | 统一 `LocalEndpointPolicy`：管道 `CurrentUserOnly`、token 环境变量 / 受保护通道下发、`McpRelay` 常量时间比较、`cua.config` 鉴权、`/health` 最小化、Host / Origin 校验、清单原子写；单实例管道加行长度上限与线程约定（`Mcp-Session-Id` 随机化 + TTL 归 B1-3；清单 ACL 收紧列为残留） | B0 | 单测：token 比较 / Host-Origin / health 最小集 `{"ok":true}` / 管道 `CurrentUserOnly` 常量与回环 / `cua.config` 无或错 token 拒绝 / 启动参数不含 token / 单实例超长行断开与 `Deliver` UI 投递、平台未初始化时挂起不触碰 Dispatcher / 清单并发原子写 | 已实施（B1-A，2026-12-18；`Mcp-Session-Id` 随机化 + TTL 归 B1-3；清单 ACL 收紧为残留） | `LocalEndpointPolicyTests.cs`、`SingleInstanceForwardTests.cs` |
| B1-2 | S-04、S-05 | 终端开关改为共享可变状态并覆盖 `tools/call`；`WorkspacePolicy.ResolveInWorkspace` 接入 `HostToolBridge` 全部路径工具与 `artifacts` 白名单 | 无 | 单测：关闭开关 → `tools/list` 不含、`tools/call` 返回 `tool-not-allowed`、三类上下文工具拒绝；运行中切换同口径；`ToolFilter=null` 不过滤；绝对 / 相对越界与 junction 逃逸拒绝；`artifacts` 边界；`file_open` / `file_diff` / `goto`（kind=file）预校验；内嵌 junction 不被 `file_search` / `grep_search` / `artifacts` 遍历 | 已实施（B1-A，2026-12-18；`artifacts` 仅工作区内目录，无外部白名单） | `TerminalAccessToggleTests.cs`、`WorkspacePolicyTests.cs`、`HostToolBridgePathTests.cs`；`SuperagentPathsTests` / `GrokSessionSecurityTests` 保持绿 |
| B1-3 | S-06、S-09、S-10 | BrowserCdp 移除 `--remote-allow-origins=*`、profile 迁出工作区、输出路径越界检查、接收缓冲上限、`Mcp-Session-Id` 随机化 + TTL；TodoAutopilot 提示词 MCP 优先 + TODO 专用环境变量凭据；OSC 52 / OSC 8 共享策略 `TerminalOscPolicy`（旧路径 + XTerm 选项 + `OpenLink`） | B1-2 的路径策略 | 单测：`BuildLaunchArguments` 无通配 Origin；profile 在 `%LOCALAPPDATA%\Coax\browser-profile`；`ResolveOutPath` 越界 / `..` / junction 拒绝与默认 `shots`；`CanAppendFrame` 超限与 `DrainAsync` 有界；会话 ID 随机 / TTL / `/health` 不带 header；提示词无 `host-bridge` 取 token 指令且凭据入会话 env；TODO 专用 token 仅放行三个 todo 工具；OSC 52 关闭 / 超长 / 非法选择子丢弃、OSC 8 过滤与 `Reset` 清表、无头 XTerm 不触发 `ClipboardWriteRequested`；探针 `ui-surface` / `automation-super` / `filetree` / `superagent` 全绿 | 已实施（B1-3，2026-12-19；B1-C 补阳性对照并订正 XTerm `MaxClipboardBytes` 口径：OSC 52 分支不检查该参数，由宿主 `TerminalOscPolicy.MaxClipboardWriteBytes` 兜底；默认控件真实宿主剪贴板行为与 BrowserCdp 端口 TOCTOU 待运行验证） | `B1bBrowserCdpTests.cs`、`B1bMcpSessionTests.cs`、`B1bTerminalOscTests.cs`、`TodoAutopilotTests.cs`、`B1bHostBridgeLimitsTests.cs` |
| B1-4 | P-02、P-03、P-04、P-05、P-06 | 统一 `PersistStore`（`AtomicFile` 补字节 / 流 / 异步重载与锁持有者信息；`LayoutStore` / `SessionArchiveStore` / `TerminalRestoreStore` 收敛，`SuperagentStore` 同锁读改写 + `__rev` + 隔离一次）；`WritePipeline` 改 Core `Fs/AtomicFile` 原子写 + 采样编码 / 哈希回读；`TaskRunner` 日志原子串行与输入目录迁到 `%LOCALAPPDATA%` 并限量清理；`CompactionDigest` 清空原子化；`GrokTranscriptLog` sidecar v2 CRC 头 + `Flush(true)` + 原子重建；`Agents` 只读缓存（`AgentsReadOnly`） | B0-2 | 故障注入（写临时文件异常后目标保持旧内容、rev 冲突重试、损坏隔离后重建、并发 50 轮无丢失）、`WritePipeline` 回读失败 / 大文件哈希、`TaskRunner` 并发日志与输入目录上限、`CompactionDigest` 清空失败保留旧日志、sidecar v1 兼容 / v2 CRC 校验、`Agents` 缓存命中 / 失效 / 克隆隔离；四项 fast 探针不回归 | 已实施（B1-C，2026-12-19；`SuperagentStore` 保留页内锁而非 `PersistStore` 泛型、掉电 / 强杀与真实宿主行为待运行验证） | `B1cPersistenceTests.cs`、`B1cTaskRunnerTests.cs`、`CompactionDigestRunnerTests.cs`、`GrokTranscriptLogTests.cs`、`SharedConfigTests.cs`、`WritePipelineTests.cs`、`TextCodecTests.cs` |
| B1-C | 残留 P2-1…P2-11 | P2-1 MCP 请求体 32 KiB 字符上限（Content-Length 字节预检 `MaxMcpBodyBytes = MaxMcpBodyChars * 3`；转发帧非转义 Unicode）+ 错误帧；P2-2 枚举深度 / 枚举异常标 `truncated` / `truncatedReason` / `enumErrors`；P2-3 grep / glob 超时抛 `TIMEOUT`；P2-4 行号订正；P2-5 `DefaultMaxBodyBytes` / `DefaultMaxBodyChars` 口径；P2-6 DELETE 会话 + 405 + `Allow: POST, DELETE`；P2-7 `ClipboardWriteEnabled` 文档口径；P2-8 XTerm 阳性对照（并按源码订正 `MaxClipboardBytes` 预期）；P2-9 VpnPanel 核心策略输入 + 可操作错误；P2-10 FeishuCard shim 正则 2 s 超时；P2-11 截图默认路径 `note` 与工具描述 | B1-3…B1-5 | 单测：413 与错误帧、DELETE / 405、枚举与超时标记、超时 `AcpException(TIMEOUT)`、XTerm 阳性对照与宿主门禁、VpnPanel 保存 / 失败 / 错误文案、病态 shim 超时、截图 `note` 仅默认路径；`B1bHostBridgeLimitsTests` / `B1bMcpSessionTests` / `SingleInstanceForwardTests` 回归 | 已实施并通过复审整改 b1c-fix-2（B1-C，2026-12-19；P1-1 归档保存失败回滚、P1-2 字节预检与转发帧转义、P2-3 大文件整份流式编码校验；XTerm `MaxClipboardBytes` 不生效由源码反编译证实，真实宿主剪贴板仍待运行验证） | `B1cMcpRelayTests.cs`、`B1bHostBridgeLimitsTests.cs`、`B1bTerminalOscTests.cs`、`B1bVpnServiceTests.cs`、`B1bFeishuCardTests.cs`、`B1bBrowserCdpTests.cs`、`TextCodecTests.cs` |
| B1-5 | S-11、S-12、S-13、S-14 | VPN 内核仅 https + `vpn.coreAllowedHosts` 白名单 + 必填 `vpn.coreSha256` + `ArgumentList`；FeishuCard 去 `cmd.exe`（exe 直连或解析 npm shim 到 node 入口）；本地桥 / 中继 1 MiB 请求体 413、2 秒正则超时、`artifacts` Top-K、枚举异常隔离与 200,000 条目预算 + `truncated`、`McpBridge` 有界行；`TerminalTrustGate` fail-closed + CreateProcessW 规则 + `WorkspacePolicy` 链接校验 | 无 | 单测：非 https / 非白名单主机 / 缺失或错误哈希 / 哈希不匹配 / 过小文件被拒且不落盘，`ArgumentList` 保留引号与空格；`ChatId` 含 `&` / `"` / 空格原样传参且永不启动 `cmd.exe`、坏 shim 明确报错；超限 body 413 与恰好上限放行、病态正则超时、artifacts Top-K 与 `truncated`、`McpBridge` 超长帧断连；引号含空格路径 / 外部路径 / junction / 不可解析根 fail-closed | 已实施（B1-5，2026-12-19；Authenticode / PE 签名校验未实施，由白名单 + 必填 SHA-256 覆盖） | `B1bVpnServiceTests.cs`、`B1bFeishuCardTests.cs`、`B1bHostBridgeLimitsTests.cs`、`B1bTerminalTrustGateTests.cs`、`B1bMcpSessionTests.cs` |

**出口条件**：B1-A：每项有单测覆盖拒绝路径（同用户连接拒绝 / pipe 非当前用户由 `CurrentUserOnly` 常量与当前用户回环验证、Host / Origin、`cua.config` 鉴权、单实例管道超长行与平台未初始化时的转发挂起、清单原子写、workspace 逃逸含根参数与内嵌 junction、`goto`（kind=file）越界、MCP 关闭过滤、env 白名单、`--always-approve` 不默认出现）；desktop 单测全绿；既有探针 `ui-surface`、`automation-super`、`superagent`、`filetree` 不回归。B1-B：B1-3 / B1-5 各项拒绝路径与出口条件由单测覆盖（BrowserCdp 无通配 Origin / profile 迁出 / 路径策略 / 帧与排空上限 / 会话 ID 随机 + TTL、TODO 提示词去 token 与专用凭据、OSC 52 / OSC 8 策略与 XTerm 选项、VPN 白名单 / 哈希 / `ArgumentList`、FeishuCard 去 cmd、1 MiB 超限 body 413 与正则超时、`McpBridge` 有界行、`TerminalTrustGate` fail-closed 与链接校验）；desktop 单测 924 例、server 单测 634 例全绿；四项 fast 探针不回归。B1-C：B1-4 与残留 P2 各项故障注入 / 拒绝路径由单测覆盖（`PersistStore` 三态 / rev 冲突 / 写入失败 / 50 轮并发、`AtomicFile` 字节 / 流 / 异步与移动失败、`LayoutStore` / `SessionArchiveStore` / `TerminalRestoreStore` 损坏隔离重建、`SuperagentStore` 隔离一次与并发、`WritePipeline` 原子写 / 回读失败 / 大文件哈希、`TaskRunner` 并发日志 / 输入目录上限清理、`CompactionDigest` 清空失败、sidecar v1 / v2 / 截断、`Agents` 缓存与克隆隔离、MCP 413 / 错误帧 / DELETE / 405、grep / glob 超时、枚举深度 / 枚举异常、截图 `note`、VpnPanel 保存与错误文案、Feishu shim 超时）；复审整改 b1c-fix-2：归档保存锁超时回滚（`Archive_Persist_*`）、MCP 字节预检与中文正文帧长（`Post_Over_Mcp_Byte_Precheck_Limit_Returns_413`、`Post_NonAscii_Body_Under_Char_Limit_Passes_Byte_Precheck_And_Pipe_Frame_Limit`）、大文件中段 GB18030 检测（`Sample_Detects_Gb18030_In_Middle_When_HeadAndTailAreAscii`）；desktop 单测 973 例、server 单测 641 例全绿；四项 fast 探针不回归；掉电 / 强杀与真实宿主交互仍待运行验证。

### 5.4 B2：会话正确性与阻塞消除

B2-A = B2-1 + B2-2（C-01、C-02、C-03、C-04）；B2-B = B2-3 + B2-4（C-05、C-06、C-07、T-01、T-02、T-03）；2026-12-19 均已实施，验证读数见 §7 第 2 / 6 条。B2-5…B2-8 待实施。

| 序号 | 条目 | 改动要点 | 依赖 | 实施状态 | 证据 |
|---|---|---|---|---|---|
| B2-1 | C-01、C-02 | `AcpClient` pending 带 `sessionId`、`CancelPendingByMethod(sessionId)`；回放抑制窗改固定窗口 / 锚点并设上限 | 无 | 已实施（B2-A，2026-12-19；固定 2 秒窗 + 10 秒总上限，实时帧不续期；b2a-fix-2 补宿主恢复 `DoRecoverHostAsync` finally 复位 `_suppressReplayFrames` 与 leader 路径对齐；Spike r2 与真实 leader 流量频率待运行验证） | `AcpClientPendingTests.cs`、`B2aGrokSessionTests.cs`（含 `HostRecovery_Resets_Replay_Suppression_And_Delivers_Live_Heartbeat`） |
| B2-2 | C-03、C-04 | `AcpHostTransport.ConnectAsync` 区分确定性错误与瞬时失败、宿主路径解析；`SuperagentSession` 原子回合槽、CTS 代次、串行写队列、自动继续计数加锁 | 无 | 已实施（B2-A，2026-12-19；确定性失败立即抛 `AcpHostConnectException`，`ConnectAsync` 返回非空；`TryBeginTurn` 原子占槽 + `_ctsGate` + 串行写队列与 `PersistFailed` UI 反馈；真实 `Coax.AcpHost` 与发布产物路径解析待运行验证） | `B2aAcpHostTransportTests.cs`、`B2aSuperagentConcurrencyTests.cs`、`SuperagentAutoContinueTests.cs`、`SuperagentCompactionTests.cs`、`SuperagentWiringTests.cs` |
| B2-3 | C-05、C-06、C-07 | `PendingUpdateQueue` 阈值对调（6 MiB 溢出先于 8 MiB 背压）、背压 250 ms 短暂让出不写穿、`TryMerge` 增量缓冲、溢出批量 flush 与记账长度、读回池化缓冲（`JsonNode.Parse` DOM 保留，去 DOM 需 `GrokUpdate` reader 入口）；`SessionRuntime` `RemoveRange` 单次 `Remove` 通知（不发 `Reset`）、`TrimToCore` 批量化与批量 Dispose、`OnRowsChanged` 增量维护工具预算、`EnforceRowBudget` 门控（每片路径，32 片全表校正）、`TrimToBytes` 合并估算；`UiWorkScheduler` 保留原 `EnqueuedSlice` 用于老化、新增 `LastRunSlice` 诊断、老化插队后重计时 | 无（与 B2-1 的 `AcpClient` 取消语义无代码耦合；共享 `SessionMemoryBudget` 常量源） | 已实施（B2-B，2026-12-19；与复核方案一致；`TryParseSpillLine` 仍用 `JsonNode.Parse` + `GrokUpdate.Parse(JsonObject)`，去 DOM 需 `Coax.Acp` reader 入口；溢出未读回上限归 B2-6；Spike `r2` / `pressure` 与 `fold -Full` 待运行验证） | `PendingUpdateQueueTests.cs`、`SessionRuntimeTrimTests.cs`、`UiWorkSchedulerTests.cs`、`TranscriptScenario.cs`、`PressureScenario.cs` |
| B2-4 | T-01、T-02、T-03 | `PtyOutputFanout` 有界队列（4 MiB / 4096 块）、丢最旧 + 截断标记、`Attach` / `Detach` / `Dispose` 释放；`TerminalHost` 有界输入 Channel + 异步写循环（`InputQueueStream` 覆盖控件模式 `InputStream`）、`Resize` 原生调用移出锁、`Stop` / `Dispose` 锁外取消写循环，ConPTY 启动统一失败回滚（覆盖 `Session` 赋值后的 `FileStream` / `Reparent` 窗口） | 无 | 已实施（B2-B，2026-12-19；复核订正：`Input` 保留 `isAsync: false`——`CreatePipe` 返回同步句柄，`FileStream(isAsync: true)` 实测抛 `ArgumentException`；`Detach` 保留既有契约「已入队数据读完再 EOF、残留块由 `Dispose` 释放」；两条渲染路径截断标记显示与真实终端粘贴 UI 帧待运行验证） | `PtyOutputFanoutTests.cs`、`TerminalHostInputTests.cs` |
| B2-5 | C-08、C-09、C-10 | 自动化 `BuildContext` 异步化、`Glob` 无回溯 / 超时、锁外回调；`TaskRunner` 流式读取；UI 同步等待改异步 | B2-2 | 未开始 | — |
| B2-6 | C-18、C-19、C-20、C-21、C-22 | `PendingUpdateQueue` 锁外落盘 / 读回与封口释放；`CreateAsync` 失败统一清理与 UI 线程归属；`EnsureServicesStarted` 状态机与重试；`LoadAsync` 归属优先与 `ClaimLeaderSession` 按工作区取归属表 | B2-2、B2-3 | 未开始 | — |
| B2-7 | C-23、C-24、C-25 | 休眠范围与唤醒定位、`Hibernating` 复位；回收单飞与原子 `Reclaiming` 状态、回收清队列与行；`MemoryGuard` / 复核中止改用全局唯一会话键 | B2-3 | 未开始 | — |
| B2-8 | X-03、X-04、X-06 | 设置面板分节 / 过滤 / 开关语义与键名收口；快捷键单一数据源，补全一览并让命令面板显示键位；TODO / 自动化 / 通知渠道删除接入确认条 | 无 | 未开始 | — |

**出口条件**：多会话并发取消单测通过；`probe.ps1 shot fold -Full`（36 项基准）不回归；Spike 的 `r2` 回合 / 背压 / 溢出场景（推送前全量）通过；终端长跑探针私有内存稳定；生产代码同步阻塞清单清零（仅保留进程入口）；`CreateAsync` 失败清理、休眠唤醒、回收并发单测通过；跨工作区同名 `LocalId` 不再互相影响；X 系列：640×560 设置卡截图与布局树、快捷键表与 `OnKeyDown` 一致的单测、三页删除确认回归。B2-A：同连接双会话取消仅取消目标会话（desktop `B2aGrokSessionTests` + server `AcpClientPendingTests`）、回放固定窗与 10 秒上限（`ReplaySettleWindow_IsFixed_Capped_And_Cleared_By_Live_Prompt`）、宿主恢复后标志复位并送达实时心跳（`HostRecovery_Resets_Replay_Suppression_And_Delivers_Live_Heartbeat`，b2a-fix-2）、宿主确定性失败立即抛出且保留原错误 / 瞬时失败预算内重试 / 路径推导、20 并发 `SendAsync` 仅 1 次进入回合、`Cancel` 后立即新回合不清新 CTS、写盘失败注入后 `PersistFailed` 与 `ErrorRow` 可见且队列恢复、自动继续并发计数不超 `MaxRounds`；desktop 单测 994 例（较 B1-C 复审整改 973 例新增 21 例，含 b2a-fix-2 新增 1 例）/ server 单测 643 例（较 641 新增 2 例）全绿；fast 探针 `superagent`（20/20）与 `automation-super`（7/7）不回归；`fold -Full`、Spike r2、AOT 与真实宿主交互仍未运行。B2-B：C-05 溢出先于背压且停顿受限、读回一致与 R6 故障注入（`PendingUpdateQueueTests` 9 例）、C-06 2000 行裁剪单次通知与耗时、`EnforceRowBudget` 门控与工具预算增量一致、`TrimToBytes` 两轮收敛（`SessionRuntimeTrimTests` 5 例）、C-07 低档长任务在 `StarvationSlices` 内推进、老化插队不饿死高档、`oldest` 真实年龄（`UiWorkSchedulerTests` 新增 3 例）、T-01 慢读端 10 MB 输出队列有界与截断标记、`Attach` / `Detach` 释放（`PtyOutputFanoutTests` 新增 3 例）、T-02 子进程不读 stdin 时 `SendAsync` / `Resize` / `Stop` / `Dispose` 不阻塞、T-03 100 次启动失败句柄不增长与 4 个阶段回滚（`TerminalHostInputTests` 6 例）；desktop 单测 1020 例（较 B2-A 复审整改 994 例新增 26 例）/ server 单测 643 例全绿；fast 探针 `fold`（36/36）与 `terminal-soak` 不回归（读数见 §7 第 2 条）；`fold -Full`、Spike `pressure` / `transcript` / `r2`、AOT 与真实宿主交互仍未运行。

### 5.5 B3：热路径性能与内存

| 序号 | 条目 | 改动要点 | 依赖 |
|---|---|---|---|
| B3-1 | C-11 | `SessionController.Flush` 诊断计量按开关启用；修正 `RelieveHeapPressure` 注释 | B2-3 |
| B3-2 | T-04、T-05 | 净化器单点净化与精确匹配；`StringEscape` 前态；`ResetJournal` 重置解码器；PTY 客户端超时与退出事件裁剪安全化 | B2-4 |
| B3-3 | C-12、C-14、C-15 | `AcpClient` 异步写队列与有界反向请求；Anthropic 错误分类 / 重试 / SSE 容错；`GrokTranscriptLog` 实现 `IDisposable` | B2-2 |
| B3-4 | S-16、P-... 已覆盖项复核 | `TodoAutopilot` 租约与心跳频率；回归 B1 的持久化修复 | B1-4 |
| B3-5 | C-26、C-27、C-28 | `UiWorkScheduler` 队列上限 / 合并取消项、经 `IUiDispatcher` 唤醒；延迟刷新 / 压缩 / 额度回包 / 发送结果 / 自动继续任务治理；`WorkspaceRuntime` 关闭令牌与 `ReadOnUiAsync` 收口 | B2-6、B2-7 |
| B3-6 | U-07、U-08、U-09、U-10、U-11、U-12 | `RebuildDisplay` 统一释放；选区目标缓存与锚点恢复；流式表格前缀复用与选区保留；`ModelRunSource` 索引与命中定位、`Cursor` 复用；隐藏视图门控重建；`ReleaseParsedState` / `RestartImages` 清理 | B2-6 |
| B3-7 | U-13、U-14、U-15、U-16、U-17、U-18、U-19、U-20 | 流式行增量规范化与围栏扫描缓存；面板删估算 + `RowHeightCache` 前缀和 + 展开预算；`TranscriptAutoScroll` 生命周期；`Ctrl+A` 语义与来源过滤；粘性提示 / 锚点快照；显示规范化局部化；`LayoutKeep` 按可见范围裁剪；预取异常与 `ToolRow.Dispose` 观察 | B3-6 |
| B3-8 | X-01、X-02、X-05、X-07、X-08、X-14、X-15 | 入口清单单一数据源与两态同源渲染；术语表与文案统一；空态去配置路径与内部术语；行尾「⋯」与图标 ToolTip / 无障碍名补齐、左栏过滤；上下文用量键盘可达；统一加载措辞与空态建议；诊断事实折叠与 PF3 归因门控 | B2-8 |

**出口条件**：`MemoryGuard` / `SessionRuntime` / `Fold` 相关单测；内存峰值工作单（`done/2026-12-16-memory-peak-500mb-todo.md`）既有读数不回归（允许放宽项：±5% 估算误差）；UI 热路径新增单测（截断组订阅归零、选区缓存裁剪、表格前缀复用、隐藏视图零重建、缓存 detach 归零、`RowHeightCache` 前缀和）通过；`probe.ps1 shot fold -Full` 与滚动场景截图 / 布局树对照不回归；流式分配与长会话拖选 / 表格帧耗时采样改善（需运行验证）；AOT 产物终端与 Superagent 场景（需运行验证）；X 系列：术语与配置路径 grep 清单归零，两态与各页空态截图对照，左栏过滤与上下文用量键盘路径通过。

### 5.6 B4：架构收口与可访问性

| 序号 | 条目 | 改动要点 | 依赖 |
|---|---|---|---|
| B4-1 | U-01、U-02 | 探针 / 取证代码条件编译或独立工程；`Program.cs` 声明式参数表与 `--` 支持；`ScheduleExit` 定时器释放 | 无 |
| B4-2 | 3.2 组合根 | 进程级服务（cron、QuickOpen、MemoryGuard worker）由组合根管理；`SessionController` 经工厂创建、`ISessionControllerHost` 拆分窄接口 | B2-B3 |
| B4-3 | 3.3 会话拆分 | `GrokSession` 连接 / 传输层与 per-session 状态机拆分 | B2-1、B2-2 |
| B4-4 | C-13、U-04 | 事件 / 定时器生命周期统一；`async void` 收口为 `AsyncRelayCommand` / 带捕获的事件处理器 | 无 |
| B4-5 | U-03、U-05、U-06 | 虚拟化面板 AutomationPeer 与受控 live region；`MemoryPolicy` 单一阈值源；大文件按策略边界拆分（仅结构等价） | B4-2 |
| B4-6 | 3.9 契约一致性 | desktop / server 共享写管线与路径策略契约测试；`AcpClient` / `WritePipeline` 归属明确 | B1-4、B3-3 |
| B4-7 | X-09、X-10、X-11、X-12、X-13 | 自定义按钮 `:focus-visible` 焦点环；主树动态行名称补全与六个视图 `AutomationId`；小字号与硬编码 `FontSize` 收口；硬编码色值与重复 token 色合并；`noMotion` 覆盖空态动画与 `StartupVeil` | B4-5 |

**出口条件**：生产 AOT 产物大小与启动读数对照（需运行验证）；探针全量回归（`probe.ps1 shot ... -Full` 与 `Coax.Spike` 全量 22 场景只在推送前执行一次）；可访问性在真实读屏软件下的验收（需运行验证）；键盘 Tab 焦点环与读屏走查（需运行验证）；关闭动效截图对照；主题令牌 grep 计数归零。

### 5.7 路线图总览

| 批次 | 目标 | 包含条目 | 预计风险 | 验收证据 |
|---|---|---|---|---|
| B0 | 堵住 P0 与最紧的授权缺口 | S-01、S-02、P-01、S-03、C-16、C-17 | 审批语义可能影响现有自动化脚本与 Superagent 自动继续流；回合槽语义改变连发 / 排空时序 | 单测 + `superagent` / `automation-super` 探针 + 审计日志 + 并发发送 / 排空用例 |
| B1 | 本地信任边界与持久化统一 | S-04~S-10、S-11~S-15、P-02~P-06（B1-A：B1-1、B1-2 已实施，2026-12-18；B1-B：B1-3、B1-5 已实施，2026-12-19；B1-C：B1-4 与残留 P2 已实施，2026-12-19） | 路径策略可能拒绝既有合法调用（需按工作区根与白名单核对） | 安全单测 + 故障注入 + 既有探针 |
| B2 | 会话正确性、生命周期与阻塞消除 | C-01~C-10、C-18~C-25、T-01~T-03、X-03、X-04、X-06（B2-A：B2-1、B2-2 已实施，2026-12-19；B2-B：B2-3、B2-4 已实施，2026-12-19；B2-5…B2-8 待实施） | 队列阈值与释放顺序改变背压曲线；休眠 / 回收范围调整影响内存与交互；裁剪批量化可能影响滚动锚定；快捷键与设置面板文案调整需同步探针断言 | 多会话与生命周期单测 + `fold` 全量 + Spike `r2` + 终端长跑 + 设置卡截图 / 快捷键单测 / 删除确认回归 |
| B3 | 热路径性能、UI 渲染与客户端健壮性 | C-11、C-12、C-14、C-15、C-26~C-28、T-04、T-05、S-16、U-07~U-20、X-01、X-02、X-05、X-07、X-08、X-14、X-15 | 诊断开关默认关闭可能改变探针读数（需探针显式开启）；渲染缓存与局部规范化需保持视觉等价；入口与文案调整需保持既有可达路径 | 单测 + 内存读数对照 + 流式分配 / 长会话采样 + `fold` 全量 + AOT 终端场景 + 文案 grep 与截图对照 |
| B4 | 架构收口与可访问性 | U-01~U-06、3.2、3.3、3.9、X-09~X-13 | 大范围结构改动，需严格保持行为等价；焦点环与令牌调整需像素对照 | AOT 对照 + 探针全量 + 读屏验收 + 键盘 / 读屏走查 |

**B1 批次状态**：B1-A（B1-1、B1-2 与 B0 放宽项收口：终端 env 白名单、agent 侧 `--always-approve`、一次性审批票据评估）2026-12-18 已实施并通过复审整改（b1a-fix-2），desktop 单测 851 例 / server 单测 634 例全绿，`ui-surface` 23/23、`automation-super` 7/7、`superagent` 20/20、`filetree` 12/12 探针全绿；B1-B（B1-3、B1-5 与前批残留 P2 收口）2026-12-19 已实施，desktop 单测 924 例（新增 73 例）/ server 单测 634 例全绿，同一组 fast 探针 23/23、7/7、20/20、12/12 全绿；B1-C（B1-4 P-02…P-06、`Agents` 只读缓存与残留 P2-1…P2-11 收口）2026-12-19 已实施并通过复审整改 b1c-fix-2，desktop 单测 973 例（较 B1-B 新增 49 例）/ server 单测 641 例（较 B1-B 新增 7 例）全绿，同一组 fast 探针 23/23、7/7、20/20、12/12 全绿；明细见 §5.3 与 §7 第 2 / 6 条。

**B2 批次状态**：B2-A（B2-1、B2-2：C-01…C-04）2026-12-19 已实施并通过复审整改 b2a-fix-2（宿主恢复 finally 复位 `_suppressReplayFrames`），desktop 单测 994 例（较 B1-C 复审整改 973 例新增 21 例）/ server 单测 643 例（较 641 新增 2 例）全绿，`superagent`（20/20）与 `automation-super`（7/7）fast 探针全绿；B2-B（B2-3、B2-4：C-05…C-07、T-01…T-03）2026-12-19 已实施，desktop 单测 1020 例（较 B2-A 复审整改 994 例新增 26 例）/ server 单测 643 例全绿，`fold`（36/36）与 `terminal-soak` fast 探针全绿；B2-5…B2-8 待实施。明细见 §5.4 与 §7 第 2 / 6 条。

### 5.8 与 BACKLOG 的关系

本文档位于 `docs/design/todo/`，路线图条目在 `BACKLOG.md` 中以 §2.18 跟踪（只列 ID 与验收方式），设计结论与证据留在本文。按归档规则，若超过两个迭代周期没有开工项，则按 `docs/design/README.md` §5 移入 `deprecated/` 并写明原因。

## 6. 正面资产（保留项）

评审同时确认以下已有设计值得保留并作为后续改动的基线：

1. **内存与渲染主干**：`SessionMemoryBudget` 单一常量源（`desktop/Coax.Acp/SessionMemoryBudget.cs`，76 行）；`TranscriptVirtualizingPanel` 自绘虚拟化器（`CacheLength=0`、回收池、高度缓存、焦点回收）；`MarkdownView` 纯 `TextLayout` 单控件与卸载释放（`MarkdownView.cs:557-568`）；`ImageDecoder` 共享 LRU 缓存 + 租约防淘汰 + 并发解码闸门（`SemaphoreSlim(2,2)`）；`TranscriptAutoScroll` 的夹回还原与 `LayoutUpdated` 解绑正确（`TranscriptAutoScroll.cs:585-599`）。
2. **调度与观测**：`UiWorkScheduler` 8 ms 时间片与三档队列思想；`MemoryGuard` 后台 worker 与观测口径（只认专用字节的验收规则已写入文档）；`UiAllocStats`、`StartTrace` 等轻量可开关诊断。
3. **历史与持久化基础**：Grok `updates.jsonl` 作为唯一真相 + 稀疏索引 + 分块读取 + sidecar 校验重建（`GrokTranscriptLog.cs:34-50`、`1020-1088`）；`TranscriptRecorder` 有界保留（`TranscriptRecorder.cs:32-35`、`104-108`）；`AtomicFile` 的同目录临时文件 + 换名 + 锁文件思路（`AtomicFile.cs:12-74`）；`AtomicFile.TryQuarantine`（`90-100`）。
4. **本地安全已有正确样例**：`TokenGuard` 双 SHA-256 后 `CryptographicOperations.FixedTimeEquals` 并被 `HostToolBridge.Authorized` 与 `McpBridge.CallerOf` 使用；`PtyHostServer` 的 `Local\` mutex 与经 `LocalEndpointPolicy.CreateUserPipe` 创建的 `CurrentUserOnly` 管道（`PtyHostServer.cs:44`、`:64`）；`PtyHostServer` 空闲巡检与单附着顶替语义。
5. **进程隔离**：`Coax.AcpHost` 进程边界与管道协议；`AcpClient.KillTree` 的 Job terminate + `taskkill /T /F`；`GrokTranscriptLog` 只读共享打开 `updates.jsonl`（`FileShare.ReadWrite`）。
6. **测试与取证体系**：`desktop/Coax.Desktop.Tests` 131 个 `.cs` 测试文件（2026-12-19 实测，含 B1-C 新增 3 个）；`Coax.Spike` 场景；`probe.ps1` 影子产物与快 / 全两档；`docs/design` 逐轮证据档案（`done/` 101 篇）；`AGENT.md` 的验证纪律与归档规则。
7. **已核对正确的释放与订阅路径**：`TruncationRow.Detach` / `Dispose` 正确退订 `PropertyChanged` 并清空 `Items` / `Lines`（`Rows.cs:2592-2604`）；`DisposeDisplayRows` 对 `ToolBatchRow.Discard`、`TruncationRow` 逐项释放并 `Detach`、`ThoughtRow` / `ToolRow` `Dispose`（`SessionStreamViewModel.cs:745-758`）；`MarkdownView.OnTextChanged` 对未挂可视树的离屏 / 回收池视图不重建（`MarkdownView.cs:616-625`），`ReleaseImages` 正确归还图片租约（`MarkdownView.cs:774-784`）；`TranscriptAutoScroll.CancelPendingRestore` 解绑 `LayoutUpdated`（`TranscriptAutoScroll.cs:585-599`）。
8. **UI 与易用性已有正确样例**：`FocusTrap` 在打开时记录触发元素、Tab 循环、关闭后归还焦点并补可读名（`Services/FocusTrap.cs:65-95`）；`ToastHost` 设 `LiveSetting="Polite"`（`MainWindow.axaml:4462-4465`）；空态配主操作按钮（`AutomationPageView.axaml:153-166`、`TodoPageView.axaml:350-364`）；`EmptySuggestions` 只填不发（`MainWindowViewModel.cs:2701-2714`）；`LayoutHint` 在右栏被整列收起时给出不拦点击的提示（`MainWindow.axaml:1341-1347`）；`ApplyComposerFit` 逐级折叠选择器到「更多」（`:1119-1127` 注释、`:1152-1155`）；窄窗 rail + `SidebarScrim` 遮罩关闭（`:1376-1378`）；双击中缝回默认宽（`:1349-1357`）；禁用态统一 0.42（`App.axaml:105-117`）；设置页打开时一次性构建只读事实表、点击切换不重建（`MainWindowViewModel.Settings.cs:574-577`）；140 ms 悬停延迟（`MainWindow.FlyoutLayout.cs:825-837`）；首帧骨架（`MainWindow.axaml:598-602`、`:4480-4501`）。

## 7. 证据局限与待运行验证项

1. **评审轮仅文档，B0 已实施**：2026-12-18 评审轮没有修改任何源码、配置或测试，所有修复方向均为评审建议；工作树中既有未提交改动（`GrokSession.cs`、`LeaderSessionClaim.cs`、`MainWindowViewModel.Agent/History/Inspector/Probes/SuperagentCommands.cs`、`SessionController.cs`、`SessionRuntime.cs`、`MainWindow.Probes2.cs`、`Coax.Spike/R3Scenario.cs`、`docs/design/BACKLOG.md`、`docs/design/README.md`、`docs/design/done/2026-12-17-feishu-notification-channels-schedule.md`、`scripts/automation/primary-output.ps1`、删除的 `todo/2026-12-18-grok-leader-close-unused-sessions.md` 与新增的 `done/2026-12-18-grok-leader-close-unused-sessions.md`、未跟踪的 `Coax.Acp/Leader/GrokLeaderControl.cs` 与 `LeaderSessionCloseTests.cs`）未被评审轮触碰；文中行号以该工作树状态为准，提交后行号可能偏移。（2026-12-18 B0 实施轮、复审整改轮、第二轮复审整改与 B0 收口修补轮已按 B0-1…B0-4 修改源码与测试，实施落点与证据见 §4.2 / §4.3 / §4.5 各条「实施（B0-x）」行与 §5.2 表；B0 已完成并通过复审。同日 B1-A（B1-1、B1-2 与 B0 放宽项收口）已修改源码、测试与文档，落点见 §4.2 S-03 / S-04 / S-05 / S-07 / S-08 / S-15 的「实施（B1-x）」行与 §5.3 表；复审整改 b1a-fix-2（2026-12-18）已按复审报告增量修复 P1-1 / P1-2 / P1-3 与 P2-1~P2-7，记录见 §7 第 6 条；B1-B（B1-3、B1-5 与前批残留 P2 收口，2026-12-19）已修改源码、测试与文档，落点见 §4.2 S-06 / S-09 / S-10 / S-11…S-14 的「实施（B1-x）」行与 §5.3 表；B1-C（B1-4 与残留 P2-1…P2-11 收口，2026-12-19，并于同日完成复审整改 b1c-fix-2）已修改源码、测试与文档，落点见 §4.2 S-06 / S-10…S-13、§4.5 P-01…P-06 的「实施（B1-C）」行、§5.3 表与 §7 第 6 条；同日 B2-A（B2-1、B2-2：C-01…C-04）已修改源码、测试与文档，落点见 §4.3 C-01…C-04 的「实施（B2-x）」行、§5.4 表与 §7 第 6 条；同日 B2-B（B2-3、B2-4：C-05…C-07、T-01…T-03）已修改源码、测试与文档，落点见 §4.3 C-05…C-07、§4.4 T-01…T-03 的「实施（B2-x）」行、§5.4 表与 §7 第 6 条；B2-5…B2-8 与 B3–B4 待实施。）
2. **评审轮未运行构建 / 测试 / 探针 / Spike（B0 已补跑构建、全量单测与两项探针）**：评审轮编译、单测、探针、AOT 与真机行为均未核验；所有缺陷的「代码已证实」仅代表静态阅读一致，不代表运行时行为已复现。B0 实施轮、复审整改轮、第二轮复审整改、B0 收口修补轮与 B0 最终收口轮（2026-12-18）已运行 `pwsh -File build.ps1 -Dev -Fast -NoKill -OutDir artifacts/preflight/bin`（0 warning / 0 error）、desktop 全量单测（792 例全绿，含新增用例；最终收口轮连续两次全绿）以及 `probe.ps1 shot superagent`（total=20 fail=0）/ `automation-super`（total=7 fail=0）。B1-A 实施轮（2026-12-18）已运行同一构建命令（0 warning / 0 error）、`dotnet build desktop/Coax.AcpHost/Coax.AcpHost.csproj -c Release --nologo`（0 warning / 0 error）、`dotnet test desktop/Coax.Desktop.Tests/Coax.Desktop.Tests.csproj -c Release --nologo`（B1-A 首轮 847 例全绿，较 B0 基线 792 例新增 55 例；复审整改 b1a-fix-2 后 851 例全绿，新增 59 例；首轮全量 `RowMemoryTests.EmptyToolRow_BaseBytes` 单例报 710 B > 652 B 属测量抖动，单独重跑与整轮重跑均通过）、`dotnet test server/ChatACP.WorkerServer.Tests/ChatACP.WorkerServer.Tests.csproj -c Release --nologo`（634 例全绿）与 fast 档探针 `ui-surface`（23/23）、`automation-super`（7/7）、`superagent`（20/20）、`filetree`（12/12）；其余探针 / Spike / AOT 仍未运行。B1-B 实施轮（2026-12-19，基线 HEAD `ef21170`）已运行 `pwsh -File build.ps1 -Dev -Fast -NoKill -OutDir artifacts/preflight/bin`（0 warning / 0 error）、`dotnet build desktop/Coax.AcpHost/Coax.AcpHost.csproj -c Release --nologo`（0 warning / 0 error）、`dotnet test desktop/Coax.Desktop.Tests/Coax.Desktop.Tests.csproj -c Release --nologo`（924 例全绿，较 B1-A 851 例新增 73 例）、`dotnet test server/ChatACP.WorkerServer.Tests/ChatACP.WorkerServer.Tests.csproj -c Release --nologo`（634 例全绿）与 fast 档探针 `ui-surface`（23/23）、`automation-super`（7/7）、`superagent`（20/20）、`filetree`（12/12）；`RowMemoryTests` 本轮全量运行无抖动。B1-C 实施轮（2026-12-19，基线 HEAD `d5396dc`）已运行 `pwsh -File build.ps1 -Dev -Fast -NoKill -OutDir artifacts/preflight/bin`（0 warning / 0 error）、`dotnet test desktop/Coax.Desktop.Tests/Coax.Desktop.Tests.csproj -c Release --nologo`（969 例全绿，较 B1-B 924 例新增 45 例；首轮 `RowMemoryTests.ChangeEntry_TwoHundredKChars_LocalizedEdit` 报 19256 B 属已知偶发测量抖动，整轮重跑全绿）、`dotnet test server/ChatACP.WorkerServer.Tests/ChatACP.WorkerServer.Tests.csproj -c Release --nologo`（640 例全绿，较 B1-B 634 例新增 6 例）与 fast 档探针 `ui-surface`（23/23）、`automation-super`（7/7）、`filetree`（12/12）、`superagent`（20/20）；`probe.ps1 -Full`、Spike、AOT 与真实宿主交互仍未运行。B1-C 复审整改轮（b1c-fix-2，2026-12-19，基线 HEAD `d5396dc`）已运行 `pwsh -File build.ps1 -Dev -Fast -NoKill -OutDir artifacts/preflight/bin`（0 warning / 0 error）、`dotnet test server/ChatACP.WorkerServer.Tests/ChatACP.WorkerServer.Tests.csproj -c Release --nologo`（641 例全绿，较 640 新增 1 例）、`dotnet test desktop/Coax.Desktop.Tests/Coax.Desktop.Tests.csproj -c Release --nologo`（973 例全绿，较 969 新增 4 例）与 fast 档探针 `ui-surface`（23/23）、`automation-super`（7/7）、`filetree`（12/12）、`superagent`（20/20）。B2-A 实施轮（2026-12-19，基线 HEAD `5664b53`）已运行 `pwsh -File build.ps1 -Dev -Fast -NoKill -OutDir artifacts/preflight/bin`（0 warning / 0 error，25.3 s）、`dotnet test desktop/Coax.Desktop.Tests/Coax.Desktop.Tests.csproj -c Release --nologo`（993 例全绿，较 973 新增 20 例）、`dotnet test server/ChatACP.WorkerServer.Tests/ChatACP.WorkerServer.Tests.csproj -c Release --nologo`（643 例全绿，较 641 新增 2 例）与 fast 档探针 `superagent`（20/20）、`automation-super`（7/7）；`RowMemoryTests` 本轮全量运行无抖动。B2-A 复审整改轮（b2a-fix-2，2026-12-19，基线 HEAD `5664b53`）已运行 `pwsh -File build.ps1 -Dev -Fast -NoKill -OutDir artifacts/preflight/bin`（0 warning / 0 error）、`dotnet test desktop/Coax.Desktop.Tests/Coax.Desktop.Tests.csproj -c Release --nologo`（994 例全绿，较 993 新增 1 例）、`dotnet test server/ChatACP.WorkerServer.Tests/ChatACP.WorkerServer.Tests.csproj -c Release --nologo`（643 例全绿）与 fast 档探针 `superagent`（20/20）、`automation-super`（7/7）。B2-B 实施轮（2026-12-19，基线 HEAD `5651766`）已运行 `pwsh -File build.ps1 -Dev -Fast -NoKill -OutDir artifacts/preflight/bin`（0 warning / 0 error，22.8 s）、`dotnet build desktop/Coax.Spike/Coax.Spike.csproj -c Release --nologo`（0 warning / 0 error，24.3 s）、`dotnet test desktop/Coax.Desktop.Tests/Coax.Desktop.Tests.csproj -c Release --nologo`（1020 例全绿，较 B2-A 复审整改 994 例新增 26 例，1 m 18 s）、`dotnet test server/ChatACP.WorkerServer.Tests/ChatACP.WorkerServer.Tests.csproj -c Release --nologo`（643 例全绿，32 s）与 fast 档探针 `fold`（total=36 pass=36 fail=0，exit 0，elapsedMs=334810，PROBE-WALL 340.1 s）与 `terminal-soak`（total=1 pass=1 fail=0，exit 0，elapsedMs=629698，PROBE-WALL 634.1 s；`[SOAK-END]` wsMaxMB=293.4、wsEndMB=277.7、wsDeltaFromBaseMB=49.1、steadyDeltaMB=0.0、avgF95=30.5，RESULT: PASS）；`RowMemoryTests` 本轮全量运行无抖动。
3. **并行审计覆盖说明**：四个并行只读审计子任务（终端与安全边界、Agent 与持久化层、会话并发架构、UI 渲染架构）均已完成并纳入本文。会话并发与 UI 渲染两份报告的新增发现经主评审逐条直读复核行号与代码后，分别并入 C-16…C-28 与 U-07…U-20；与既有条目重叠的部分（`PendingUpdateQueue` 阈值倒挂并入 C-05、`Flush` 热路径并入 C-11 等）不重复计条。核对期间剔除 2 条不成立的子代理疑点（`AnthropicMessagesChatClient.Redact` 空 key 边界、`BuildSessionMcpServers` 调用 `EnsureServicesStarted`），未写入本文。UI 布局、设计与易用性专栏（§2.8、§2.9、§3.10、§4.7）由主评审直读 Views / Themes / ViewModels 与外部检索完成，未另开子代理。
4. **需运行验证清单**：
   - 默认控件路径（Iciclecreek / XTerm）对 OSC 52、OSC 8 的处置策略（S-10；B1-3 已设置 `TerminalOptions` 剪贴板选项并经无头 XTerm 单测验证不触发 `ClipboardWriteRequested`；B1-C 反编译 XTerm.NET 3.0.3 证实 OSC 52 分支不检查 `MaxClipboardBytes`，由宿主 `TerminalOscPolicy.MaxClipboardWriteBytes` 兜底；真实宿主的剪贴板与链接交互仍待运行验证）。
   - VPN 内核真实网络下载（主机白名单 + 必填 SHA-256，S-11；B1-C 已在 VpnPanel 补 `coreAllowedHosts` / `coreSha256` 输入与保存按钮、错误文案映射，真实宿主交互与保存失败提示待运行验证，P2-9）；FeishuCard 真实 `lark-cli` 发送（npm shim 解析到 node 入口，S-12）；`TerminalTrustGate` 真实终端 profile 判定（S-14）；`McpRelay` 真实 MCP 客户端握手（会话 ID 随机化 / TTL 的静态兼容核对见 S-06 实施行，实时握手未运行）。
   - MCP 客户端最大请求体与 B1-C 收紧后的上限（有界读取 32 KiB 字符、Content-Length 预检 96 KiB 字节、桌面管道单行 64 KiB 字符；正文引号 / 反斜杠转义极端放大仍会回错误帧，P2-1 / P1-2）在真实客户端下的兼容性，未运行验证。
   - B1-C 复审残留（P2）：`SuperagentStore` 双实例 `__rev` 只递增不校验；`SharedConfig.Load("agents.json")` 与缓存路径对损坏文件处置不同；`McpRelay` 应答方向无长度上限；`Agents` 只读缓存根对象直接外发依赖调用方只读约定；`TaskRunner` 输入目录无时间过期且工作区日志仍可能含提示词内容。
   - BrowserCdp 端口先探测后监听的 TOCTOU 是否可稳定抢占（S-06）；`McpRelay` 字符串比较的时序攻击在真实网络栈上的可行性（S-07；B1-A 已改为 `LocalEndpointPolicy.Matches` 常量时间比较，时序可行性仍待运行验证；同用户其他账号连接拒绝依赖 `PipeOptions.CurrentUserOnly`，未在多账号环境实测）。
   - 固定窗口改造后真实 Grok leader 流量下回放尾帧漏进会话流的频率（C-02）；宿主恢复成功后的回放尾帧窗口与实时心跳在真实宿主上的表现（b2a-fix-2 已补齐标志复位单测）；`ResolveHostPathFrom`（`AcpHostTransport.cs:281-303`）只按当前 `baseDir` 推导同一 `<cfg>/<tfm>` 查找宿主，桌面与宿主配置不一致时 `Available` 会变为 false 并回退同进程 stdio（符合去掉写死 Release / Debug / net10.0 的方向，需运行验证）；B2-A：真实 `Coax.AcpHost` 返回确定性 `error` / 启动失败时的立即失败路径与发布产物路径解析（C-03），以及 Superagent 写盘失败在真实窗口的 Toast / 日志呈现（C-04）；生产内测试缝 `GrokSession.TickCountForTest` / `HostConnectForTest`、`AcpHostTransport.ResolveHostPathForTest` / `ConnectBudgetMsForTest` 随程序集发布，其隔离依赖 `desktop/Coax.Desktop.Tests/xunit.runner.json` 的 `parallelizeTestCollections: false`（提交说明需保留此依赖）。
   - `PendingUpdateQueue` 阈值调整前后的停顿与内存曲线（C-05；B2-3 已补溢出先于背压、短暂让出与批量 flush / 池化读回单测，Spike `pressure` 与真实大回放停顿 / 内存曲线仍待运行验证）。
   - `SessionRuntime` 批量裁剪对滚动锚定和探针读数的影响（C-06；B2-3 已补 2000 行裁剪单次通知 / 耗时与门控单测，滚动锚定与 `fold -Full` 读数仍待运行验证）。
   - `UiWorkScheduler` 低档饥饿在真实交互负载下是否可感知（C-07；B2-3 已补老化与重计时单测，真实交互负载下的可感知延迟仍待运行验证）。
   - `PtyOutputFanout` 有界队列与截断标记在 `probe.ps1 shot terminal-soak` 长跑下的私有内存，以及标记在 Iciclecreek/XTerm 与旧 `VtTerminal` 两条渲染路径下的显示（T-01；B2-4 已补慢读端 10 MB 单测与 fast `terminal-soak` 读数，长跑与两条渲染路径显示仍待运行验证）。
   - `TerminalHost.SendAsync` 在子进程不读 stdin 时冻结 UI 的复现（T-02；B2-4 已补真实 ConPTY 下 `SendAsync` / `Resize` / `Stop` / `Dispose` 不阻塞单测，真实终端粘贴大文本 UI 帧仍待运行验证）。
   - `TerminalHost.StartCore` 失败回滚在真实 conhost 下的句柄计数（T-03；B2-4 已补 100 次启动失败与 4 阶段回滚单测，真实 conhost 累积计数仍待运行验证）。
   - `PtyHostClient` 反射构造器在 NativeAOT 产物中的可用性（T-05）。
   - `AtomicFile` / `SharedConfig` / `WritePipeline` 在掉电或强杀下的行为（P-01、P-02、P-03；B1-C 已补原子写、回读校验与 `PersistStore`，掉电窗口仍待运行验证）。
   - B1-C：`PersistStore` / `GrokTranscriptLog` sidecar v2 / `CompactionDigest` 清空 / `TaskRunner` 输入目录在掉电、强杀、并发与旧残留场景下的实际行为；`Agents` 只读缓存在外部进程同 mtime tick 等长改写下的滞后；VpnPanel 新输入与截图默认路径 `note` 的真实宿主表现（P2-9、P2-11）。
   - 虚拟化会话流在屏幕阅读器（Narrator / NVDA）下的朗读与焦点表现（U-03）。
   - `MainWindow.*Probe.cs` 条件编译或拆分后 AOT 产物大小与启动耗时（U-01）。
   - Spike `r2`（约 527 s）与全量 22 场景的实际回归结果（见到 B2/B3 实施后才可测）。
   - 并发触发 `DrainQueueAsync` / `SendAsync` 的实际频率与是否已出现重复发送或丢消息（C-16、C-17）；排空续体在 UI 线程绑定校验下的异常（C-16）。
   - 自动继续 / TODO 自动驾驶 / cron `@super` 在无人工确认下的实际权限流转与终端请求行为（S-03；agent 侧 `--always-approve` 已改为显式策略，B1-A 2026-12-18，运行流转仍待验证）。
   - worker 无 `--always-approve` 的权限流转（`WorkerPoolOptions.AlwaysApprove=false` + `SelectWorkerPermission` 恒批准，依赖真实 grok agent 在非 yolo 档发 `session/request_permission`；mock 不覆盖，需用 `workers send` + `wait` 冒烟；复审 P2-6）。
   - `PendingUpdateQueue` 积压时 UI 排空路径的同步读盘帧耗时（C-18）；生产会话关闭后溢出文件与队列对象残留、`Dispose` 后等待者退出时延（C-19）。
   - `CreateAsync` 失败后的子进程 / 句柄残留（C-20）；池线程续体写绑定属性的实际异常与并发首次服务启动（C-21）；两窗口同开同一会话时的取消打断与后台工作区归属落点（C-22）。
   - 多工作区驻留时休眠 / 唤醒的实际内存读数、GC 收尾完成时机、草稿落点与 `Hibernating` 卡死复现（C-23）；空闲回收与发送 / 激活并发时的状态一致性（C-24）。
   - `UiWorkScheduler` 多会话流式输出下的队列深度与 Dispatcher 待处理数（C-26）；延迟刷新 / 压缩 / 额度回包 / 自动继续在关闭或切换会话时的表现（C-27）；`WorkspaceRuntime` 关闭时序（C-28）。
   - `RebuildDisplay` 反复翻页后的订阅与对象滞留量（U-07）；长会话拖选卡顿与锚点回收触发频率（U-08）；流式表格重排耗时与分片频率（U-09）；`MarkdownView` 排版 / 命中路径毫秒级开销（U-10）；隐藏视图重建次数（U-11）；缓存泄漏规模与图片预算影响（U-12）。
   - 流式行分配占比（U-13）；连续展开多页历史后的掉帧幅度（U-14）；AutoScroll 释放后重建与定时器残留（U-15）；Ctrl+A 与子控件焦点冲突（U-16）；粘性提示 / 锚点每帧开销（U-17）；连续工具追加卡顿阈值（U-18）；布局缓存内存与窗口 resize 冻结（U-19）；预取故障后的命令异常表现与退出时 store 释放（U-20）。
   - UI 专栏：rail / 展开侧栏 / 顶栏入口在 1024 / 900 / 760 三档窄窗下的实际可见性与 `LayoutHint` 文案（X-01）；640×560 设置卡完整滚动长度、过滤与 Tab 顺序（X-03、X-15）；快捷键浮层与命令面板键位显示、`E / l / h / r` 目标行提示（X-04）；TODO / 自动化 / 通知渠道删除确认实测（X-06）；行尾「⋯」弹层内容、左栏过滤空结果与上下文用量浮层的键盘打开（X-07、X-08）。
   - UI 专栏：`railBtn` / `iconBtn` / `tabClose` / `chatTab` / `ftRow` / `suggestionChip` 的焦点环可见性（X-09）；Narrator / NVDA 下主树动态行与 QuickOpen / FileViewer / Terminal / SourceControl / Vpn / ContextUsage 的名称与 `AutomationId`（X-10）；9–10.5px 文字在暗底对比度与字号滑块联动（X-11）；关闭动效后空态呼吸与 `StartupVeil` 是否停止（X-13）。
5. **已核实非缺陷（避免误报）**：
   - `TranscriptAutoScroll.CancelPendingRestore` 会解绑 `LayoutUpdated`（`TranscriptAutoScroll.cs:585-599`）。
   - `TranscriptVirtualizingPanel.OnItemsControlChanged` 会先退订旧 `ItemsControl.PropertyChanged` 再订阅新（`TranscriptVirtualizingPanel.cs:533-536`）。
   - `Imagedecoder.ClearSharedCache` 仅对无租约节点执行 `Dispose`（有租约节点标记 `Evicted` 待最后租约归还时释放）。
   - `ClaimLeaderSession` 的 `Thread.Sleep(100)` 轮询仅在 `Task.Run` 后台任务中调用（`Session.cs:106`、`SessionController.cs:258`、`:490`），不阻塞 UI 线程。
   - `TruncationRow.Detach` / `Dispose` 正确退订并清空，`DisposeDisplayRows` 的释放分支完整（`Rows.cs:2592-2604`、`SessionStreamViewModel.cs:745-758`）；缺口只在 `RebuildDisplay`（U-07）。
   - `MarkdownView.OnTextChanged` 对未挂可视树的离屏 / 回收池视图不重建（`MarkdownView.cs:616-625`）；缺口在隐藏但仍留在树内的视图（U-11）。
   - `HibernationService` 的静态字段为跨 VM 共享休眠态的有意设计（`HibernationService.cs:23-25`）；由此带来的多工作区 / 多窗口局限记入 C-23。
   - `MemoryGuard` 后台 250 ms worker、`RelieveHeapPressure` 的非阻塞 gen2 触发与只认专用字节的验收口径为既有设计，本轮仅指出静态状态与注释漂移（C-11、U-05）。
6. **复核与实施记录**：2026-12-18 复核基线 HEAD `f59c429`（工作树干净），本文行号已按当前源码校正；同日实施 B0-1…B0-4，并按两轮复审意见（b0-fix-2 / b0-fix-3）增量整改：补齐 `automation.edit` 已存在命令作业 / `automation.create` 的 `jobToggle` / TODO 命令检查项（`todo.create` / `todo.edit` / `todo.complete`，非 `fileContains` kind 视作命令类，查不到条目 fail-closed）审批谓词与 MCP `todo_append_check` 拒绝、谓词异常 fail-closed；回合槽改为代次令牌并补 `SendHostAsync` 双重释放测试；`Busy` setter 同值写入不推进代次、`SuperSurfaceRouting.Capture` 不再回写 `Busy`（防在途令牌失效 / 误释放）且 `EndTurn(token)` 返回 false 时记 `[turn]` 日志；`useShell` 默认 `false` 与 `env` 黑名单扩展；`SharedConfig.LastSaveError` / `SaveFailureText` 与 UI 保存失败提示（含 ComputerUse 同意方式）；同步修订 §3.1、§4.2、§4.3、§4.5、§5.2 与本节；B0 收口修补轮（b0-close-fix-1）按最终复审 P2 清单改正草案口径：`AtomicFile.WriteAllText` 对 `File.Move` 的 `IOException` / `UnauthorizedAccessException` 做有界退避重试（最多 8 次，10/20/30/50/80/80/80 ms，共约 350 ms；`AfterWriteForTest` 仅在成功后调用一次，临时文件清理不变），新增 `AtomicFileTests` 读句柄临时占用与超窗口占用两例；`OnTurnEnded` / `OnTurnIdle` 的 VM `IsBusy` 改为以 `runtime.Busy` 为准（自动继续链内不再短暂显示空闲）；`SessionController` 与 `MainWindowViewModel.Send` 统一返回值口径（消息已被消费 / 处理，不保证开启回合）；订正 §4.3 C-17 回合槽表述、§5.2 B0-1 的 MCP `todo_complete` 口径、状态头与 §7 第 1 / 2 条。B0 最终收口轮（b0-final-fix-1）按复审 P2 清单收口：`MainWindow.SuperagentProbe.cs` 的 SA2d 改为校验带 `precheck` 的 `automation.create` 未审批被拒（`PERMISSION_REQUIRED`）、纯 `prompt` 作业 create → get → edit（channels）→ get，并校验 `automation.delete` 未审批被拒，清理改走探针既有的 `AutomationService.DeleteJob` 直连路径（不放宽产品门禁；`superagent` 探针 total=20 fail=0）；`SessionController` 回合槽释放后调用新增 `ISessionControllerHost.OnTurnBusyChanged`，链异常提前退出（`chainEnded=false`）也按 `runtime.Busy` 收口 VM `IsBusy`，补 `Chain_Exception_Escape_Releases_Slot_And_Refreshes_Busy_State` 单测；`AtomicFileTests` 读句柄临时占用用例改为接受「重试成功 或 有界抛出且旧内容完整」的稳定断言；`SuperagentRestartCacheTests.WaitForPersistAsync` 同时捕获 `IOException` 与 `UnauthorizedAccessException`；文档 789 / 791 口径统一为 792，§3.1 第 6 条与 §4.3 C-16 统一为「消息已被消费 / 处理后才出队（返回值不保证开启回合）」。已运行 `pwsh -File build.ps1 -Dev -Fast -NoKill -OutDir artifacts/preflight/bin`（0 warning / 0 error）、`dotnet test desktop/Coax.Desktop.Tests/Coax.Desktop.Tests.csproj -c Release --nologo`（792 例全绿，连续两次）、`pwsh -File scripts/agent/probe.ps1 shot superagent`（total=20 pass=20 fail=0）与 `automation-super`（total=7 pass=7 fail=0）。放宽 / 归后续项：一次性审批票据归 B1（当前模型侧恒拒，属待用户确认的放宽项）、agent 侧 `--always-approve` 归 B1、worker 恒批准与探针面直接调用 `AutomationService`（`MainWindow.AutomationSuperProbe.cs:152/163`，非模型可达）为既定放宽项、env 白名单归 B1、`Agents` 只读缓存归 B1-4、`SendHostAsync` 维持 UI 线程契约、MCP `todo_complete` 仅由检查项来源门禁约束；未运行项（其余探针、Spike、AOT、真实宿主交互）保留在上方待验证清单。

B1-A 实施轮（2026-12-18，基线 HEAD `457e967`，工作树干净）按复核报告与 §5.3 实施 B1-1、B1-2 与 B0 放宽项收口：新增 `server/ChatACP.WorkerServer.Core/Local/LocalEndpointPolicy.cs` 与 `server/ChatACP.WorkerServer.Core/Workers/WorkspacePolicy.cs`；`TokenGuard` / `SuperagentPaths` / `GrokTerminalPolicy` 委托统一策略；三处命名管道改 `CreateUserPipe`（`PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly`），`BuildMcpRelayStartInfo` 改经环境变量 `COAX_MCP_TOKEN` 下发 token；`McpRelay` / `HostToolBridge` 增加 Host / Origin 校验、`/health` 与 `/` 最小化为 `{"ok":true}`（保留外部 `probeWindow` 200 + `ok:true` 契约，不新增鉴权）；`cua.config` 帧携带 token 并由 `McpBridge.BuildCuaConfigReply` 常量时间校验；MCP / 宿主桥清单改经 `AtomicFile.WriteAllText` 原子写；单实例管道加 `ReadBoundedLine` 上限（64 Ki 字符）与 `Deliver` 经 `PostToUi` UI 投递。B1-2 新增 `TerminalAccessState` 共享状态并让 `McpBridge` 的 `tools/call` 执行 `ToolFilter`；`HostToolBridge` 路径工具与 `artifacts` 接入 `WorkspacePolicy`（含 junction / 符号链接真实路径校验）。B0 放宽项：终端 env 改 12 键白名单（显式 `TerminalEnvAllow` 扩展，未知键 `ENV_NOT_ALLOWED`）；`GrokSessionOptions` / `GrokLaunchOptions` / `WorkerPoolOptions` 的 `AlwaysApprove` 默认 `false`（窗口 `AlwaysApprove = !ApprovalAskMode` 保留，worker 由 `WorkerPool.SelectWorkerPermission` 显式承担）；一次性审批票据评估为不实施（放宽项：生产调用点全部 `approved: false`，落地需新增审批交互面）。新增测试文件 6 个（`LocalEndpointPolicyTests.cs`、`SingleInstanceForwardTests.cs`、`TerminalAccessToggleTests.cs`、`WorkspacePolicyTests.cs`、`HostToolBridgePathTests.cs`、`AlwaysApproveDefaultTests.cs`）并调整 `GrokSessionSecurityTests.cs`（新增 55 例：新文件 54 例 + 既有文件 1 例）；已运行 `build.ps1 -Dev -Fast -NoKill -OutDir artifacts/preflight/bin`（0/0）、`Coax.AcpHost` Release 构建（0/0）、desktop 单测 847 例、server 单测 634 例（全绿；desktop 首轮 `RowMemoryTests.EmptyToolRow_BaseBytes` 抖动，单跑与整轮重跑通过）与 fast 探针 `ui-surface` 23/23、`automation-super` 7/7、`superagent` 20/20、`filetree` 12/12（首轮读数；复审整改后为 desktop 851 例）。残留 / 归后续：清单 ACL 收紧（需 `FileSystemAclExtensions`，NativeAOT 裁剪影响未验证）为 B1-A 残留；`Mcp-Session-Id` 随机化 + TTL 归 B1-3；`BrowserCdp.ResolveOutPath` 归 B1-3；`artifacts` 仅工作区内目录、未引入工作区外白名单；同用户其他账号管道连接拒绝未在多账号环境实测。同步修订文档状态行、§3.1、§2.4、§4.2（S-03 / S-04 / S-05 / S-07 / S-08 / S-15）、§5.3、§5.7、§7 第 1 / 2 / 4 / 6 条与 `docs/design/BACKLOG.md` §2.18、`docs/design/README.md` §2。

B1-A 复审整改轮（b1a-fix-2，2026-12-18）按复审报告 P1 / P2 增量修复：`Program.Deliver` 在无订阅者时不触碰 `Dispatcher.UIThread`，直接挂起 `_pendingForward`，有订阅者时经 `PostToUi` 投递并在调度器异常时回退挂起（P1-1，`Program.cs:449-474`）；`HostToolBridge.GoTo` 对 `kind=file` 在交窗口前执行 `Resolve`（P1-2，`HostToolBridge.cs:735`）；`HostToolBridge.Walk` 与 `artifacts` 改显式递归，跳过 `ReparsePoint` 且逐项经 `WorkspacePolicy.IsEntryInside` 校验真实路径，不跟随内嵌 junction / 符号链接（P1-3，`HostToolBridge.cs:1102-1139`）；`GrokTerminalPolicy.TryResolveCwd` 错误文案恢复 `cwd ` 前缀（P2-1）；`AcpHostTransport.BuildMcpRelayStartInfo` 注释改为「不出现在命令行参数与进程列表里」（P2-3）；`Resolve` 注释写明 `PATH_OUTSIDE_WORKSPACE` 覆盖全部拒绝原因（P2-4）；`SingleInstanceForwardTests` 加独立集合 `[Collection("ProgramStatic")]` 并补不替换 `PostToUi` 的平台未初始化用例与调度器抛异常回退用例（P2-5）；校正文档行号（P2-2：`HostToolBridge.cs:1065`、`:435` / `:440`、`Program.cs:468`）并在 §7 第 4 条补 worker 无 `--always-approve` 的真实 agent 权限流转待验证（P2-6）；`Coax.Spike` 场景注释写明只验证宿主桥口径（P2-7）；§5.3 B1-5 出口条件补记 `McpBridge.cs:344` 管道帧读取无上限。新增 4 例（并将原 `Deliver_Without_Subscriber_Stores_Pending_For_Hook` 调整为 `Deliver_Without_Subscriber_Stores_Pending_For_Hook_Without_Posting`）：`Deliver_Without_Subscriber_Uses_Default_PostToUi_Without_Touching_Dispatcher`、`Deliver_Falls_Back_To_Pending_When_PostToUi_Throws`、`Goto_File_Is_Validated_Before_Window_Target`、`Nested_Junction_Escapes_Are_Not_Traversed_By_Search_And_Artifacts`（交付 2 例 + goto 1 例 + 内嵌 junction 1 例；Desktop 合计 851 例）。已运行 `build.ps1 -Dev -Fast -NoKill -OutDir artifacts/preflight/bin`（0/0）、`Coax.AcpHost` Release 构建（0/0）、desktop 单测 851 例全绿、server 单测 634 例全绿（重跑）与 fast 探针 `ui-surface` 23/23、`automation-super` 7/7、`superagent` 20/20、`filetree` 12/12。未运行项沿用上方待验证清单：worker 真实 grok agent 非 yolo 权限流转、多账号管道拒绝、时序攻击、Spike / AOT / 真实宿主交互。

B1-B 实施轮（2026-12-19，基线 HEAD `ef21170`，工作树干净）按复核报告与 §5.3 实施 B1-3、B1-5 与前批残留 P2 收口：S-06 `BrowserCdp` 移除 `--remote-allow-origins=*`、profile 迁至 `%LOCALAPPDATA%/Coax/browser-profile/<工作区 SHA-256 前 16 位>`、`ResolveOutPath` 接入 `WorkspacePolicy`（缺省落 `<profile>/shots`，越界 `path-escape`）、`CanAppendFrame` 逐块限帧 64 MiB、`DrainAsync` 有界排空；`McpRelay` 经 `McpSessionRegistry` 随机 `coax-<32 hex>` + 30 分钟空闲 TTL（`/health` / `/` / 401 / 403 不带 header）；S-09 `TodoAutopilot.BuildPrompt` 改为 MCP 优先、宿主 HTTP 回退只读会话环境变量 `COAX_TODO_BRIDGE_URL` / `COAX_TODO_BRIDGE_TOKEN`，`HostToolBridge` 新增进程内 `TodoToken`（仅放行 `TodoTools`，越权 403），`SessionController.CreateAsync(extraEnv)` 注入 TODO 会话环境；S-10 新增 `TerminalOscPolicy`（剪贴板写固定关闭（`ClipboardWriteEnabled => false` 常量，待后续显式策略）、100 KiB 上限、链接 2048 字符与 512 条上限、http/https 白名单、工作区内文件引用），`VtScreen` OSC 52 / OSC 8 与 `Reset` 收口，`TerminalPanel` 设置 `TerminalOptions` 剪贴板选项，两路径 `OpenLink` 统一；S-11 `VpnService` 仅 https + `vpn.coreAllowedHosts` + 必填 `vpn.coreSha256`（错误码 `core-url-invalid` 等 6 类）与 `BuildStartInfo` 改 `ArgumentList`；S-12 `FeishuCard` 去 `cmd.exe`（`lark-cli.exe` 直连或解析 npm shim 到 node 入口，失败明确报错）；S-13 `LocalEndpointPolicy.ReadBoundedTextAsync`（1 MiB）+ `HostToolBridge` / `McpRelay` 超限 413 + 2 秒正则超时 + `artifacts` Top-K + `Walk` 逐目录容错与 200,000 条目预算 + `truncated` + `McpBridge` 首行 `ReadBoundedLine`；S-14 `TerminalTrustGate` fail-closed、CreateProcessW 规则解析、`WorkspacePolicy` 链接与真实路径校验；残留：三处注释漂移修正、`GrokSession.WithLog` 保留 `TerminalAllowShell` / `TerminalEnvAllow` / `LeaderDiscoveryHome` / `LeaderDiscoveryIncludeBoundPipes`、junction 单测 `mklink` 失败显式断言、`PtyHostServer` 改用 `LocalEndpointPolicy.CreateUserPipe`、`AtomicFile.BeforeMoveAttemptForTest` 钩子与重试成功用例、文档事实修订（§1.1 表全部）。新增测试文件 7 个（`B1bMcpSessionTests.cs`、`B1bBrowserCdpTests.cs`、`B1bTerminalOscTests.cs`、`B1bVpnServiceTests.cs`、`B1bFeishuCardTests.cs`、`B1bHostBridgeLimitsTests.cs`、`B1bTerminalTrustGateTests.cs`）并补充 `WorkspacePolicyTests.cs`、`HostToolBridgePathTests.cs`、`GrokSessionSecurityTests.cs`、`AtomicFileTests.cs`、`TodoAutopilotTests.cs`（合计新增 73 例，desktop 924 例、server 634 例全绿）。放宽 / 归后续：B1-4 与 B2–B4 未实施（B1-4 已由后续 B1-C 实施，见下段）；Authenticode / PE 签名校验未实施（由白名单 + 必填 SHA-256 覆盖）；BrowserCdp 端口 TOCTOU 未消除；清单 ACL 收紧仍为 B1-A 残留；探针直连 `AutomationService.DeleteJob` 三处站点为放宽项（`MainWindow.AutomationSuperProbe.cs:198`、`MainWindow.SuperagentProbe.cs:344-345` 与 `:365-366`、`MainWindow.Evidence.cs:2866-2869`）。B0 残留归后续：`AtomicFile.MoveWithRetry` 的同步 `Thread.Sleep` 退避（`AtomicFile.cs:44-59`，7 档共约 350 ms）与 `SuperagentSession.RecordTurn` 写盘 fire-and-forget、失败仅记日志（`SuperagentSession.cs:1103`）分别归 B1-4 与 B2-2。

B1-C 实施轮（2026-12-19，基线 HEAD `d5396dc`，工作树干净）按复核报告与 §5.3 实施 B1-4（P-02…P-06、`Agents` 只读缓存）与残留 P2-1…P2-11 收口：P-02 新增 `Services/Persistence/PersistStore.cs`（三态加载、损坏隔离重建、`Mutate` 锁内重读 + `__rev` 冲突重试 + 原子写 + 回读校验），`AtomicFile` 补字节 / 流 / 异步重载与锁持有者信息，`LayoutStore` / `SessionArchiveStore` / `TerminalRestoreStore` 收敛到 `PersistStore`（桶键归一 + 旧 cwd 双读、上限保持），`SuperagentStore` 保留页内 `Gate` 并在锁内读改写 + 文件内 `__rev` + `QuarantineOnce` 隔离一次，`Agents` 新增只读缓存（`AgentsReadOnly` 不克隆、`Agents` 独立克隆、`Save` / `ReloadAgents` / mtime / length 失效，`AgentsHash` 复用缓存字节、`ProbeAgentsHash` 仍读盘，只读调用点全部切换）；P-03 Core 新增 `Fs/AtomicFile.cs`，`WritePipeline` 改原子写 + `TextCodec` 头尾各 64 KiB 采样编码 + 回读 ≤ 8 MiB 精确 / > 8 MiB SHA-256 流式比较；P-04 `TaskRunner` 日志改原子写且 `last.log` 进程内 `LastLogGate` + `Acquire(2 s)` 串行，输入文件迁到 `%LOCALAPPDATA%/Coax/validation-input/<工作区哈希>` 并按 20 个 / 8 MiB 上限清最旧，验证日志留工作区；P-05 `CompactionDigest` 清空分支改 `AtomicFile.WriteAllText`；P-06 `GrokTranscriptLog` sidecar 追加 `Flush(flushToDisk: true)`、头升 v2（CRC32）并兼容 v1、重建改 `AtomicFile.WriteAllBytes`；残留 P2-1 `MaxMcpBodyChars = 32 KiB` 同源上限 + `McpRelay` / `McpBridge` 错误帧，P2-2 枚举深度 / 异常写 `truncated` / `truncatedReason` / `enumErrors`，P2-3 grep / glob 超时抛 `AcpException(TIMEOUT)`，P2-4 行号订正，P2-5 `DefaultMaxBodyBytes` / `DefaultMaxBodyChars` 同值说明，P2-6 `McpRelay` 接线 DELETE 会话与 405 + `Allow: POST, DELETE`，P2-7 `ClipboardWriteEnabled` 文档改为固定关闭常量，P2-8 XTerm 阳性对照并订正 `MaxClipboardBytes` 预期（XTerm.NET 3.0.3 OSC 52 分支不检查该参数，由宿主 `TerminalOscPolicy.MaxClipboardWriteBytes` / `TerminalViewModel` 兜底），P2-9 `VpnPanel` 加 `coreAllowedHosts` / `coreSha256` 输入、保存按钮与 `DescribeError` 可操作文案，P2-10 `FeishuCard` shim 正则 2 s 超时按解析失败处理，P2-11 `BrowserCdp` 默认截图路径响应加 `note` 并同步工具描述。新增测试文件 3 个（`B1cPersistenceTests.cs` 18 例、`B1cTaskRunnerTests.cs` 4 例、`B1cMcpRelayTests.cs` 5 例）并补充 `SharedConfigTests.cs`（5 例）、`GrokTranscriptLogTests.cs`（3 例）、`CompactionDigestRunnerTests.cs`（1 例）、`B1bHostBridgeLimitsTests.cs`（2 例，另 3 例改为新语义）、`B1bVpnServiceTests.cs`（3 例）、`B1bFeishuCardTests.cs`（1 例）、`B1bBrowserCdpTests.cs`（1 例）、`B1bTerminalOscTests.cs`（2 例）、`server/ChatACP.WorkerServer.Tests/Text/TextCodecTests.cs`（2 例）、`server/ChatACP.WorkerServer.Tests/Workers/WritePipelineTests.cs`（4 例），desktop 合计新增 45 例（969 例全绿）、server 新增 6 例（640 例全绿）。已运行 `pwsh -File build.ps1 -Dev -Fast -NoKill -OutDir artifacts/preflight/bin`（0 warning / 0 error）与 fast 探针 `ui-surface` 23/23、`automation-super` 7/7、`filetree` 12/12、`superagent` 20/20。事实订正（复核报告 R1–R20 已并入 §3.5 / §4.2 / §4.5）：`AtomicFile` 的 `Flush(true)` 等能力以 B0-2 实际为准；P2-8 中「`MaxClipboardBytes` 超限丢弃」与 XTerm.NET 3.0.3 源码不符（OSC 52 分支不检查该参数），单测改为记录该事实并以宿主策略兜底；`VpnPanel` 新输入是既有 `vpn.coreAllowedHosts` / `vpn.coreSha256` 键的配置入口。放宽 / 残留：`SuperagentStore` 未套 `PersistStore` 泛型（保留页内锁 + `__rev` + 隔离一次）；`AtomicFile.MoveWithRetry` 同步分支保留并新增异步重载；Core 侧其余分散临时文件写法（`AgentsConfig` / `ServerConfig` / `DshHistoryMutations` / `GrokSessionDisk.Mutations` / `DshSessionDisk`）未收敛；掉电 / 强杀、MCP 客户端最大请求体、真实宿主剪贴板与 VpnPanel 交互仍待运行验证；`probe.ps1 -Full`、Spike 与 AOT 未运行。

B1-C 复审整改轮（b1c-fix-2，2026-12-19）按复审报告修复：P1-1 `MainWindowViewModel.History.cs` 新增 `TryPersistArchivedSessions`，`UnarchiveSession` / `ArchiveSessions` 捕获 `PersistStore.Mutate` 抛出的锁超时 / rev 冲突 / 写盘异常并回滚 `_archivedSessions`、记日志与 toast（`ArchiveAllSessions` 失败时提前返回，不覆盖失败提示）；P1-2 `LocalEndpointPolicy.MaxMcpBodyBytes = MaxMcpBodyChars * 3`（UTF-8 每个 UTF-16 字符最多 3 字节，避免中文请求体在约 10.9k 字符被字节预检提前 413；复审建议的等值 32 KiB 字节仍会提前拒绝，按源码字长口径取 3 倍），`McpRelay` 预检改用字节常量、转发帧用 `UnsafeRelaxedJsonEscaping` 防止非 ASCII 被 `\uXXXX` 放大 6 倍，注释与文档改为实际数值关系；P2-3 `TextCodec.ReadSample` 对大文件补整份流式严格 UTF-8 校验（`ValidateUtf8Stream`，固定 64 KiB 缓冲，`FileSample.WholeFileIsValidUtf8`），`EncodeLikeCore` 以整份结果判定 `gb18030` / `utf-8`，消除头尾 ASCII 掩盖中段 GB18030 的盲区；P2-7 文档行号锚点订正（`PersistStore.cs:7-146`、`AtomicFile.cs:148-184`）；P2-2 / P2-5 在 §3.5 与 §7 明确披露（`SuperagentStore.__rev` 只递增不校验、`SharedConfig.Load("agents.json")` 与缓存路径损坏处置不同），P2-4 / P2-6 / P2-8 / P2-9 / P2-10 / P2-11 / P2-12 按复审结论保留并记录（只读缓存根外发依赖调用方约定、同 mtime tick 缓存滞后已在待验证项、`IsActive` 仅测试、输入目录无时间过期且日志含提示词内容、MCP 应答方向无上限、README 既有 CRLF、生产内测试钩子随提交说明披露）。新增用例：desktop 4 例（`B1cPersistenceTests` 2、`B1cMcpRelayTests` 2）、server 1 例（`TextCodecTests` 1），desktop 973 例 / server 641 例全绿；build 0/0；fast 探针四条全绿。未运行验证项沿用上方清单。

B2-A 实施轮（2026-12-19，基线 HEAD `5664b53`，工作树干净）按复核报告与 §5.4 实施 B2-1（C-01、C-02）与 B2-2（C-03、C-04）：`AcpClient.PendingCall` 记录请求参数中的 `sessionId`，`CancelPendingByMethod` 支持可选 `sessionId` 过滤，`AgentManager.Cancel` 传入会话；`GrokSession.CancelAsync` 只释放目标会话 pending，`StopAsync` 逐会话发 `session/cancel` 后全量释放；上下文窗口刷新用 `Interlocked.CompareExchange` 单飞并按会话缓存；回放抑制窗改固定 2 秒窗 + 10 秒总上限，命中帧不再顺延，`PromptAsync` 清窗（`GrokSession.TickCountForTest` 测试缝驱动）；`AcpHostTransport` 新增 `AcpHostConnectException`（`HostPathMissing` / `HostStartFailed` / `HostRejected` / `Transient`），显式 `error` 与启动失败立即抛出并保留原错误，瞬时失败按总时间预算重试，`ResolveHostPathFrom` 改为 `AppContext.BaseDirectory` + 覆盖变量 + 开发布局推导，`ConnectAsync` 返回非空并向调用方传播确定性失败（`GrokSession` 遇确定性失败提前中止恢复）；`SuperagentSession.SendAsync` 入口以 `_runtime.TryBeginTurn` 原子占槽并同步 UI 状态，`_cts` 局部捕获且 `finally` 仅清自己持有的实例，回合 / 压缩 / 新会话落盘统一走串行写队列，失败经 `LastPersistError`、`ErrorRow` 与 `PersistFailed` 事件暴露并接入 `MainWindowViewModel.Superagent.cs` 的 `ShowToast` / `AddLog`；`SuperagentAutoContinue` 全部状态加锁。基础设施改动：`Coax.Acp.csproj` 增加 `InternalsVisibleTo Coax.Desktop.Tests`，`AcpHostTransport` 与 `GrokSession` 增加内部测试缝（`ResolveHostPathForTest`、`ConnectBudgetMsForTest`、`ResolveHostPathFrom`、`TickCountForTest`）。复核偏差：`AcpHostTransport.ConnectAsync` 原返回 `Task<HostDuplex?>`，实施改为抛出类型化异常的非空返回，以防调用方继续吞掉真实错误；其余条目按 §5.4 原文落地。新增用例：desktop 20 例（`B2aGrokSessionTests` 6、`B2aAcpHostTransportTests` 6、`B2aSuperagentConcurrencyTests` 3、`SuperagentAutoContinueTests` 2、`SuperagentCompactionTests` 2、`SuperagentWiringTests` 1）、server 2 例（`AcpClientPendingTests` 2）；desktop 993 例 / server 643 例全绿；`build.ps1 -Dev -Fast -NoKill -OutDir artifacts/preflight/bin` 0 warning / 0 error；fast 探针 `superagent`（20/20）与 `automation-super`（7/7）全绿；未运行 B2-3…B2-8、其余探针、Spike `r2`、AOT 与真实宿主交互。未运行验证项沿用上方清单。

B2-A 复审整改轮（b2a-fix-2，2026-12-19）按复审报告修复 P1-1：`DoRecoverHostAsync` 的 `finally` 原先只 `if (recovered) BeginReplaySettle();` 而未复位入口置位的 `_suppressReplayFrames`，导致宿主恢复后该连接后续实时帧一直被吞到下次 `PromptAsync`，固定窗口与 10 秒总上限在该路径不参与判定；现与 leader 重连路径对齐，在 `GrokSession.cs:869` 先置 `_suppressReplayFrames = false` 再于 `:870` 调 `BeginReplaySettle()`（失败路径同样复位）。为单测覆盖恢复成功路径，新增内部测试缝 `GrokSession.HostConnectForTest`（`:244`，生产为 null 时走真实 `AcpHostTransport.ConnectAsync`），并在 `B2aGrokSessionTests.cs` 新增 `HostRecovery_Resets_Replay_Suppression_And_Delivers_Live_Heartbeat`（注入响应 `initialize` / `session/load` 的假双工，断言恢复后 2 秒窗内抑制、到期与越过 10 秒总上限后实时心跳持续送达）。同步修订 P2：§3.3 与 §4.3 C-01…C-04「位置」行锚点更新为当前工作树行号（评审基线行号保留标注）、`MainWindowViewModel.Superagent.cs` 实现行改为 `:144-153`（`AddLog :151`、`ShowToast :152`）、§7 第 4 条补记 `ResolveHostPathFrom` 不跨配置兜底风险与测试缝串行依赖。新增用例 desktop 1 例；desktop 994 例 / server 643 例全绿；`build.ps1 -Dev -Fast -NoKill -OutDir artifacts/preflight/bin` 0 warning / 0 error；fast 探针 `superagent`（20/20）与 `automation-super`（7/7）全绿；未运行 B2-3…B2-8、其余探针、Spike `r2`、AOT 与真实宿主交互。未运行验证项沿用上方清单。

B2-B 实施轮（2026-12-19，基线 HEAD `5651766`，工作树干净）按复核报告与 §5.4 实施 B2-3（C-05、C-06、C-07）与 B2-4（T-01、T-02、T-03）：C-05 阈值对调（`PendingUpdateSoftBytes = 6 MiB` 溢出先于 `PendingUpdateHardBytes = 8 MiB` 背压），`Enqueue` 顺序改为溢出先于背压，`WaitForRoomLocked` 改 `BackpressureWait = 250 ms`、轮询 50 ms、超时只 `_stalls++` 且溢出可用时不写穿内存（仅溢出不可用记 `_spillError`），`TryMerge` 改 `CanMerge` + `TryMergeIncrementalLocked` 增量 `StringBuilder` 缓冲（`MaterializeMergeLocked` 落成 `Text`，去掉每次合并重算 `EstimateBytes`），溢出写按 64 KiB / 512 条批量 flush 并以 `_spillLength` 记账、`FlushSpillLocked` / `ReadSpillBatchLocked` / `CloseSpillLocked` 校正，读回改 `ArrayPool` 64 KiB 块 + 池化 `byte[]` + `Span` 切行（`JsonNode.Parse` DOM 保留，去 DOM 需 `GrokUpdate` reader 入口，留在文档约束与后续）；C-06 `TranscriptRowCollection.RemoveRange` 发单次带 `OldItems` 的 `Remove`（不发会复位的 `Reset`），`TrimToCore` 按 256 行批量收集后一次移除再循环外 `Dispose`，`OnRowsChanged` 增量维护 `_ownedOutputChars` 不再每事件全表扫描，`EnforceToolOutputBudget` 增量扣减，`EnforceRowBudget(bool force = false)` 门控版 O(1) 判定 + 每 32 片全表校正（新增 `_budgetFullScans`），`TrimToLimit` 与回合 / 回放收尾 / Spike `TranscriptScenario` 改 `force: true`，`TrimToBytes` 合并估算最多 2 轮并提前早退；C-07 `Work` 新增 `LastRunSlice`，`Requeue` 普通重排队保留原 `EnqueuedSlice`、仅老化分支（`TryDequeue` 输出 `aged`）插队后重计时，`TryDequeue` / `PumpCore` 传递 `aged`，`OldestAgeSlices()` / `Describe()` 反映真实年龄，新增 `PumpSlicesForTest` 测试缝；T-01 `PtyOutputFanout.FanoutStream` 有界化（`MaxQueuedBytes = 4 MiB` / `MaxQueuedChunks = 4096` / `MaxChunkBytes = 64 KiB`），超限丢最旧 + `RecordDrop` 计数并在读端插入 VT 安全截断标记 `[coax: 输出已截断 N 字节]`（静态 `TotalConsumerDroppedBytes` / `TotalConsumerDroppedChunks` / `TotalTruncationMarkers`），`PushCore` 切超大块，`Attach` 先 `Complete()` + `Dispose()` 旧读端，`FanoutStream.Dispose` 排空并释放集合（`Detach` 保持既有契约：已入队数据读完再由持有方 `Dispose` 释放）；T-02 `TerminalHost` 新增有界输入 `Channel<byte[]>`（256 块 × 4 KiB）、`WriteLoopAsync` 与 `InputQueueStream`（覆盖控件模式经 `PtySession.WriterStream` 的 `InputStream`），`SendAsync` 分块非阻塞入队、满时丢最旧并写 `LastWriteError`，`Resize` 原生调用移出锁，`Stop` / `Dispose` 锁外先 `CancelWrites()` 再终止进程 / 关句柄；T-03 `StartCore` 统一失败回滚覆盖 `hpc` / 管道 / 进程 / `FileStream` 构造 / `Session` 赋值 / `Reparent` 全段并保留 `isAsync: false`（`CreatePipe` 返回同步句柄，`FileStream(isAsync: true)` 实测抛 `ArgumentException`，异步写循环改由池线程执行阻塞写），新增 `StartStageHookForTest` 四阶段注入缝。复核偏差：去 DOM 需 `Coax.Acp/GrokUpdate.cs` 增加 reader 入口，本批保留 `JsonNode.Parse` + 原文兜底；`Detach` 不释放残留块以保持既有 `Detach_KeepsJournalAndStopsForwarding` 契约；`WaitForRoomLocked` 超时不再主动写穿内存（溢出可用时事件已在磁盘），仅溢出不可用记录错误；溢出未读回字节上限留给 B2-6（C-18 / C-19）。探针既有回归修正：`MainWindow.TerminalSoakProbe.cs:24-25` 等 `_vm` 由启动骨架接管后再取样（此前 `[SOAK0] vm=<null>` 致 `shot terminal-soak` exit 2）；`PtyHostServer.cs:27/49/168` 在 `KillAll` 后取消 `_runCts`，取证退出清理时让 pty-host 立即退出，避免 `run.ps1 -Wait` 被残留子进程树卡住。新增测试文件 3 个（`PendingUpdateQueueTests.cs` 9 例、`SessionRuntimeTrimTests.cs` 5 例、`TerminalHostInputTests.cs` 6 例）并补充 `UiWorkSchedulerTests.cs`（3 例）、`PtyOutputFanoutTests.cs`（3 例），合计新增 26 例；desktop 1020 例 / server 643 例全绿；`build.ps1 -Dev -Fast -NoKill -OutDir artifacts/preflight/bin` 0 warning / 0 error；`Coax.Spike` Release 构建 0 warning / 0 error；fast 探针 `fold`（36/36）与 `terminal-soak`（1/1，`[SOAK-END]` wsMaxMB=293.4、steadyDeltaMB=0.0，RESULT: PASS）全绿；`fold -Full`、Spike `r2` / `pressure` / `transcript`、AOT 与真实宿主交互未运行。未运行验证项沿用上方清单。

## 8. 参考来源

### 8.1 桌面进程、状态与渲染

- Electron Architecture Doctrine：<https://github.com/openmined/screamingface/blob/5a57d4ba677fbabd5d625f87f94304aa34869b91/.claude/skills/arch-electron/SKILL.md>
- Multi-Process Desktop App State Management — Best Practices：<https://raw.githubusercontent.com/agentmuxai/agentmux/fbdb4c151d634325eacf7376d0721e2973138450/docs/specs/ANALYSIS_MULTI_PROCESS_BEST_PRACTICES_2026_04_27.md>
- 大型 AI Agent 桌面应用架构设计（知乎）：<https://zhuanlan.zhihu.com/p/2042380585205752628>
- 虚拟列表为什么会白屏：高度测量、滚动锚定与回收时机（华为云）：<https://bbs.huaweicloud.com/blogs/542670>
- Virtualization and Windowing：<https://raw.githubusercontent.com/sujeet-pro/sujeet.pro/refs/heads/main/content/articles/virtualization-and-windowing/README.md>
- 微信小程序 `recycle-view` 官方文档：<https://developers.weixin.qq.com/miniprogram/dev/platform-capabilities/extended/component-plus/recycle-view.html?lang=en>
- 小程序长列表性能优化：<https://github.com/echo-cool-coding/cool-coding/blob/main/docs/framework/wechatminiprogram/15-applet-performance-optimization/9-long-list-performance-optimization.mdx>
- 游戏性能优化参考（帧预算、时间切片、对象池）：<https://github.com/Yuki001/game-dev-skills/blob/main/skills/game-architect/references/performance-optimization.md>
- Game UI Design（帧时间测量）：<https://github.com/tachyon-beep/skillpacks/blob/main/plugins/lyra-ux-designer/skills/using-ux-designer/game-ui-design.md>
- The presented world（双状态缓冲）：<https://raw.githubusercontent.com/franjom/netherhold/refs/heads/master/docs/plans/2026-11-06-presented-world.md>
- 拒绝 UI 卡死（WPF 高频流降频，知乎）：<https://zhuanlan.zhihu.com/p/2054923619663360128>

### 8.2 终端 / PTY

- Open Relay PTY Architecture：<https://github.com/slaveoftime/open-relay/blob/766eb3513dca8d3310256bd1490fa41771d906fc/ARCHITECTURE_PTY.md>
- terax-ai PTY & Shell Integration：<https://github.com/crynta/terax-ai/blob/bf7e03df0922dd6a707b916471c3eeedd962a373/docs/architecture/pty-shell-integration.md>
- crux security notes（OSC 52、bracketed paste、终端查询）：<https://github.com/HarryJhin/crux/blob/fbc63a2743d51e32604d4fca6e29c5a0cf1bb6b7/research/core/security.md>
- stitch-pty（Windows 句柄所有权、NamedPipeServer、RAII）：<https://pypi.org/project/stitch-pty/0.5.6/>、<https://pypi.org/project/stitch-pty/0.10.7/>
- Shell?Terminal?Bash?这些到底是什么（知乎，ConPTY）：<https://zhuanlan.zhihu.com/p/1999109724461888069>
- Linux Cygwin 知识库（一）：控制台、终端、shell 概念（知乎）：<https://zhuanlan.zhihu.com/p/2060775280747222621>
- 别再迷信 Claude Code 的神话（知乎，PTY 与上下文膨胀）：<https://zhuanlan.zhihu.com/p/2097415911405834564>
- 从 TTY 到 PTY：Agent 如何接住子进程的登录二维码（知乎）：<https://zhuanlan.zhihu.com/p/2112622428409034708>

### 8.3 本地 MCP / HTTP 与 Agent 授权

- MCP Streamable HTTP transport and threat model：<https://raw.githubusercontent.com/AraneaDev/knossos/f2c203e1a5a3f9773edf93bbe53c64b5bd0183df/docs/operations/http-threat-model.md>
- MCP Streamable HTTP — Authorization & Transport Security：<https://github.com/felores/kie-cli-mcp/blob/6baf36c54224ea1aaab3e4ce118ea4928c84702a/docs/mcp/streamable_http_security.md>
- Security Considerations for MCP Implementations（IETF draft）：<https://www.ietf.org/archive/id/draft-mohiuddin-mcp-security-considerations-00.html>
- secureconfig：MCP servers exposing safely：<https://github.com/jposluns/secureconfig/blob/47d131d10cd7fae009a9f0947c1d6008d3d9ec21/mcp-servers.md>
- GHSA-833v-v58w-294h（本地 MCP HTTP 的 Host / Origin 与 DNS rebinding）：<https://docs.devguard.org/vulnerability-database/GHSA-833v-v58w-294h/>
- CSA Research Note: MCP's Transport Trust Gap：<https://labs.cloudsecurityalliance.org/research/csa-research-note-mcp-transport-trust-gap-20261109-csa-style/>
- DeepSeek Harness Sharp（DSH-Sharp）发布说明（知乎，工具层环境过滤与 workdir 校验）：<https://zhuanlan.zhihu.com/p/2090765697022440192>
- Zorv AI 终端技术架构与开发指南（知乎）：<https://zhuanlan.zhihu.com/p/2078203072837435737>

### 8.4 持久化与崩溃恢复

- theopen-harness session persistence（append-only JSONL、seq、崩溃回合闭合）：<https://github.com/dustinwloring1988/theopen-harness/blob/HEAD/.agents/notes/implemented/architecture/2026-06-14-session-persistence.md>
- Agent 长任务跑一半就丢？断点续跑与状态持久化的工程实践（华为云）：<https://bbs.huaweicloud.com/blogs/530430>
- caelis file store（JSONL + 原子重命名 + fsync WAL、派生缓存可重建）：<https://pkg.go.dev/github.com/caelis-labs/caelis@v0.72.0/agent-sdk/session/file>
- opslog（append-only + 原子快照 + 损坏行跳过 + group commit）：<https://www.npmjs.com/package/@backloghq/opslog?activeTab=versions>
- letitloop（CRC32 + 哈希链、torn tail 截断、fsync + Windows replace 重试）：<https://pypi.org/project/letitloop/>
- brainclaw event-log-store proposal B（journal-first、`\n` 包裹、O_APPEND 原子性）：<https://github.com/jberdah/brainclaw/blob/8f1d0afaed68abe85472210a408453a9ba3efa99/docs/concepts/event-log-store-proposal-B.md>
- multi-agent-lab persistence（WAL + NORMAL、事件 UUID 幂等）：<https://huggingface.co/spaces/build-small-hackathon/multi-agent-lab/blob/28cf0fafd6091f7e6281fa3d3da0d2d626fa7145/docs/architecture/persistence.md>

### 8.5 可访问性

- Avalonia Accessibility 文档：<https://docs.avaloniaui.net/docs/app-development/accessibility>
- Avalonia UI 文档源码 accessibility.md：<https://github.com/AvaloniaUI/avalonia-docs/blob/main/docs/app-development/accessibility.md>
- chwezi-dev-engine Avalonia 桌面开发技能：<https://github.com/peterbamuhigire/chwezi-dev-engine/blob/main/skills/frontend-ux/avalonia-desktop-development/SKILL.md>

### 8.6 UI 布局、信息架构与设计系统

- Nielsen Norman Group：10 Usability Heuristics for User Interface Design：<https://www.nngroup.com/articles/ten-usability-heuristics/>
- Nielsen Norman Group：Visibility of System Status：<https://www.nngroup.com/articles/visibility-system-status/>
- Visual Studio Code：User Interface（Command Palette）：<https://code.visualstudio.com/docs/getstarted/userinterface#_command-palette>
- Visual Studio Code：Keyboard Shortcuts：<https://code.visualstudio.com/docs/getstarted/keybindings>
- Visual Studio Code：Settings：<https://code.visualstudio.com/docs/getstarted/settings>
- Microsoft Fluent 2 Design System（设计原则入口；空态与错误文案原则取自检索摘要）：<https://fluent2.microsoft.design/>
- AI Native 工作台三栏架构（知乎）：<https://zhuanlan.zhihu.com/p/2078848968470034172>
- 侧边栏导航设计终极指南：12 个知识点（知乎）：<https://zhuanlan.zhihu.com/p/14802738648>
- 系统界面信息架构：知道自己在哪、接下来去哪（知乎）：<https://zhuanlan.zhihu.com/p/1908863733700232740>
- 信息架构三步：卡片分类、组织系统、导航与标签系统（知乎）：<https://zhuanlan.zhihu.com/p/1923508320775410824>
- UX 核心理论：菲茨、希克、米勒、雅各布与格式塔定律（知乎）：<https://zhuanlan.zhihu.com/p/2027462957026550188>
- 用户体验五要素（知乎）：<https://zhuanlan.zhihu.com/p/2025316644885467708>
- Telerik：UX Crash Course — Nielsen's Usability Heuristics：<https://www.telerik.com/blogs/ux-crash-course-nielsens-usability-heuristics>
- Coursera：What Is Usability and Why It Matters：<https://www.coursera.org/articles/what-is-usability-and-why-it-matters>

### 8.7 可用性、文案与用户理解

- Nielsen Norman Group：Ten Usability Heuristics for User Interface Design：<https://www.nngroup.com/articles/ten-usability-heuristics/>
- Nielsen Norman Group：Visibility of System Status：<https://www.nngroup.com/articles/visibility-system-status/>
- Microsoft Fluent 2 Design System（空态 / 错误文案原则取自检索摘要）：<https://fluent2.microsoft.design/>
- 尼尔森十大可用性原则速查（知乎）：<https://zhuanlan.zhihu.com/p/2117007214565250696>
- 实测 10 个 UX 原则中的 3 个坑：真实用户测试、设计系统一致性与反馈（知乎）：<https://zhuanlan.zhihu.com/p/2039994706948514235>
- CSDN 可用性 / UX 相关文章（检索结果）：<https://blog.csdn.net/qq_52395343/article/details/155056826>
- CSDN 可用性 / UX 相关文章（检索结果）：<https://blog.csdn.net/Mario_z/article/details/155237984>
