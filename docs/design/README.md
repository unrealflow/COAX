# docs/design 索引

> 最后整理：2026-12-31。目录按状态划分，184 篇文档：待实现 4 篇、已完成 159 篇、废弃 21 篇。
> 归档移动以原文件搬移为主；近两轮整改允许在归档稿上补充验收结论与状态，具体差异以 git 为准。正文内的相对引用按移动前的同级路径理解，跨文档查找以本索引为准。

## 1. 目录与状态

| 目录 | 状态 | 含义 | 篇数 |
|---|---|---|---|
| `todo/` | 待实现 | 方案已定、代码未落地 | 4 |
| `done/` | 已完成 | 实现或验收已结束，正文留档；标「参考」的文档仍用于日常回归 | 155 |
| `deprecated/` | 废弃 | 目标代码已删除、路线被后续方案取代，或长期未开工按规则丢弃 | 21 |

本目录另有：

- `BACKLOG.md`：待实现总账（折叠对标 P0–P2、文件引用 / Grok 工具结果 / 回合快照、折叠态时序、终端后续期 N1–N6、dsh 0.3.0 对齐、会话身份与路由重构 P2、验收缺口、明确不做）。
- `README.md`：本索引。

## 2. 待实现（4）

| 文件 | 主题 | 备注 |
|---|---|---|
| `todo/2026-12-29-mail-service-mcp-todo.md` | 邮箱拆独立进程 `Coax.MailService`：MCP 服务端（stdio + Streamable HTTP，协议基线 2025-11-25 / 兼容 2025-06-18），桌面面板与 Super 工具桥经 MCP 接入，第三方 agent 按 token / scope 接入；面板现有功能全保留；凭据首版即 DPAPI 加密 | 只定契约与拆分，未落代码；`BACKLOG.md` §2.27 登记入口 |
| `todo/2026-12-24-coax-five-dimension-audit-todo.md` | 五维审计（ChatACP 缺口 / 前端实践 / 冗余开销 / UX 缺陷 / 成熟度能力）：72 条原始发现 → 34 项动作（P0 4 / P1 19 / P2 11） | 只读代码审计，未 build / 未跑测试 / 未取真机；`BACKLOG.md` §2.21 登记入口 |
| `todo/2026-12-24-user-visible-interaction-gaps-todo.md` | 用户可见交互缺口（动作走查）：33 项独立动作，但只排 3 条——SCM 缺「范围」（目录级 / 组头批量 / 多选）、冲突与普通修改同形（误暂存即宣布已解决）、>500 变更无过滤（第 501 个文件不存在） | 其余 30 条记在 §3 / §4 作参考、不排期；`BACKLOG.md` §2.22 登记入口 |
| `todo/2026-12-30-superagent-codealta-migration-todo.md` | Super Agent 内核迁移 CodeAlta + .NET 11：全仓升级 TFM 并跑通 AOT；源码拷贝 `CodeAlta.Core/Agent/Agent.Anthropic/Catalog/Plugins.Abstractions/Plugin.Mcp`，剪枝为独立进程 `Coax.AgentHost`，依赖单一版本；删除旧 `Coax.SuperAgent` 与全部回退路径 | 只定范围与验收，未落代码；`BACKLOG.md` §2.29 登记入口 |

新增 TODO 仍放 `todo/`，并在本索引与 `BACKLOG.md` 同步登记。

原 `todo/2026-12-24-session-identity-and-routing-refactor-todo.md` 与 `todo/2026-12-24-session-parity-followups-todo.md` 的 P0 / P1 与 A1–A3 已实施，两份文档已移入 `done/`（见 §3）；其 P2 留在 `BACKLOG.md` §2.19，C1（子代理时间线）已按用户确认补齐并记在 §2.20。

原 `todo/2026-12-18-cross-domain-architecture-review.md` 的 B0–B4 路线图已全部实施，文档已移入 `deprecated/`，记录见 §4。

内存架构（`done/2026-12-12-memory-architecture-todo.md`）的剩余优化项按该文 §11 的归档裁决转 `BACKLOG.md` §2.13 跟踪。

其余证据缺口与暂缓项见 `BACKLOG.md` §2.5 / §3。

> row-memory 三份文档正文保留 `D:\SDK\COAX-dev2` / `TestSpace/rowmem` 出处，仅作来源记录；`TestSpace` 为 gitignored 临时项目，相关产物不在 main。

## 3. 已完成（159）

| 文件 | 结论 | 备注 |
|---|---|---|
| `2026-12-31-builtin-light-dark-themes.md` | 内置 Light / Dark 默认主题：主题弹层与设置页顶部固定 Light/Dark 入选并写回保留 id（`coax-light` / `coax-dark`）；`ShellTheme.Resolve()` 对内置 id 纯内存短路（不枚举 theme-packs、不读 theme.css、不探测 VSCode 宿主主题）；无效 `uiTheme` 回退内置 Dark；日志区分内置 / 宿主 / 外部包 | 实施完成（根目录，待真机点击复核）：`build.ps1 -Dev -Fast` 0/0；隔离 home mock 启动 Dark/Light 各 `err.txt` 0 B；像素采样 Light 页头 `255,255,255`、侧栏 `238,238,238`、输入壳 `243,243,243`、最暗正文 `31,35,40`；Light trace 仅 `theme.resolve.builtin`、无 packs/host/load；弹层点击与切换耗时未实测 |
| `2026-12-31-super-agent-permission-policy.md` | Super Agent 审批策略按「立即生效的高风险」重定矩阵：文档级写入 / 可逆本地配置不弹卡，延后执行代码改挂执行点（R4）；`CommandApprovalPolicy` 统一判定；`todo.complete` / `automation.enable` / `automation.run` 执行点授权；`TodoEvidenceVerifier` 注入授权回调 | 已完成：`build.ps1 -Dev -Fast` 0/0；`permission-policy` 探针 24/24（场景 A–D）；改前旧二进制未重跑；MCP `todo_complete` 无审批面时返回 `PERMISSION_REQUIRED`（本轮已在 `2026-12-31-todo-complete-ssh.md` 补接 autoApprove / 审批卡） |
| `2026-12-31-page-surfaces-visual-refresh.md` | TODO / Automation / Notification Channels / Mailbox 四页视觉重做：共享 `PagePanels` 基元（页头、玻璃内容面、列表行三态、状态徽章、空/加载/错误态、卡片编辑器）；新增 `PageBackdrop` 铺 workersUiTheme 壁纸+洗色，四页玻璃走 `BackdropGlass` + chromeOpacity；补齐 `CoaxDanger` 族与半透明玻璃令牌 | 实施完成：`build.ps1 -Dev -Fast` 0/0；主面板探针暗/亮/有壁纸/低参数/opacity0/workers 六组 16/16 通过；`PageWallpaperLayer op` 0.75→0.25、玻璃 `frost blur=16→0`、chromeOpacity 0.55→0 像素 58,50,73→97,71,110、workersUiTheme 切浅色包四页变浅；内置 Light/Dark 对比度 AA（正文 11.3/14.88，次要 6.27/5.47）；性能对比与部分交互/状态截图未验证 |
| `2026-12-31-todo-complete-ssh.md` | `todo_complete` 去掉 Pending / Cancelled 状态闸门；证据校验改走 `IWorkspaceBackend`（SSH 模式在远端执行文件检查与命令）；SSH 模式经 `ssh -R` 反向转发下发 `chatacp-todo` 与 TODO 宿主桥地址；MCP 路径接执行点授权（autoApprove / 审批卡） | 实施完成：`build.ps1 -Dev -Fast` 0/0；本机模式构建与探针启动无异常；SSH 反向转发与 SSH 端到端 `todo_complete` 未实测（本机 sshd 2222 未监听），列为未验证 |
| `done/2026-12-31-two-package-paths-unified.md` | 两条发布路径统一：IL 路径统一目录形态（删除 `-SingleFile`/`-Compress`，邮箱服务改目录形态递归合并共享主包运行时）；AOT 路径全工程补 `-p:PublishSingleFile=false` 且邮箱服务递归合并；`package-integrity` 删除单文件分支、`-RequireMailService` 扩为四件 | 已完成（2026-12-31 归档）：linux-x64 实测 IL 邮箱服务目录 203 文件 / 196 同名共享，新增 7 个 / 2.90 MiB；`--selftest` 6 项通过（4 项 DPAPI 平台差异）；AOT 仅 1 个可执行文件 10.1 MiB；结构校验缺件报错生效；Windows 整链待补验 |
| `done/2026-12-31-mail-service-nativeaot.md` | `Coax.MailService` 切 NativeAOT：9 处 `JsonArray.Add` 泛型调用改 `Add(JsonNode?)` 后 0 IL 告警；`publish-aot.ps1` 邮箱服务段改 AOT 参数；附多程序共享运行时调研结论 | 已完成（2026-12-31 归档）：linux-x64 AOT 产物 10.1 MiB（原 IL 单文件 39.3 MiB），MCP 19 工具与 MailKit IMAP/MIME 实测通过；`--selftest` 6/10，4 项因 Linux 无 DPAPI；Windows 侧待补验 |
| `done/2026-12-30-aot-gate-net11-server-tfm.md` | aot-gate 失败 `95df173`（server 单测 NU1201）：`server/Directory.Build.props` 升 `net11.0`、`aot-gate.yml` `11.0.x`、`publish-aot.ps1` `11.0.1` | 已完成（2026-12-30 归档）：本机无 dotnet/pwsh 未实测，待推送后 run 复核 |
| `done/2026-12-30-automation-cron-reload.md` | 进入 Automation 页与 `automation.refresh` 时重读 `cron.json`：新增 `AutomationService.ReloadFromDisk()` 并接入 `EnsureAutomationPage()` / `AutomationRefresh()` | 已完成（2026-12-30 归档）：未本地验证；CLI `automations` 仍无 `refresh` 动词，MCP 经 `coax_do` 触发 |
| `done/2026-12-30-automation-full-width-rows.md` | Automation 页改整栏 `listGroup` / `listRow` 行布局（对齐 TODO 行内编辑器展开/折叠），删 `cardSlot` / `gridCard` 样式 | 已完成（2026-12-30 归档）：本机未编译；未新增 TODO 式分组折叠头 |
| `done/2026-12-30-overlay-first-open-long-frame.md` | 浮层首开 2 秒长帧：`25f7663` 回归（`OverlayExit.IsOpen` 默认 false 导致装载期不触发 `Changed`），11 处浮层根显式 `IsVisible="False"` + `OverlayExitTests` | 已完成（2026-12-30 归档）：数值来自 perf 复核记录，需重跑；未逐帧目视 200 ms 退场 |
| `done/2026-12-30-perf-review-regressions.md` | 按 perf skill 复核历史性能修复在 HEAD 的复发情况 | 已完成（2026-12-30 归档）：逐项 grep 确认，未发现除浮层长帧外新复发项；未跑运行态 |
| `done/2026-12-30-pages-zcode-parity.md` | 顶层四页（自动化 / TODO / 通知渠道 / 邮箱）样式与布局对标 ZCode 3.10.1 的自动化、插件、设置三页：24px 标题 + 计数徽标，内容列 `max-w-4xl` 落成 `PageColumn`（最大 896 居中，宽窗左右 32、窄窗 16）；3% 底圆角列表容器与 16/11 行（5% 分隔线、末行去掉）、36px 圆角行图标、13px 分组头（24/10）、两列 132px 任务卡（间距 16）、卡片式编辑器；页头动作收进图标钮与 `⋯` | 已完成（2026-12-30 归档）：`build.ps1 -Dev -Fast` 0 warning / 0 error；`probe.ps1 shot mainpanel -Full` 17/17（`png=10 err-bytes=0`，新增 `MP13/channels rows=2`）；截图像素采样核对内容列 896 居中、行分隔与容器底缘；1024/980 窄窗目视；临时 fixture 核对 TODO 行形态后已还原 `queue.json`；自动化卡片网格与行内编辑器展开态未目视 |
| `done/2026-12-29-scm-sections-split-and-commit-diff.md` | 源代码管理三块区块改为稳定分界 + 可拖高度（含 Git Output，高度写进 `ScmLayout` 持久化）；点 Graph 提交打开同一条 Diff 覆盖层（左侧 = `git diff-tree` 的该提交变更文件，单文件 diff 点开才生成），删除「点提交 → `git show` 写 Git Output」旧支路 | 已完成（2026-12-29 归档）：`build.ps1 -Dev -Fast` 0 warning / 0 error；`SourceControlSectionsTests` 9/9（新增高度往返 / clamp / 提交文件集映射 / merge 空集 / 旧输出支路移除断言；全量 1710 例仅 1 红来自他人未提交的 `MailPageView.axaml` 字号）；`probe.ps1 shot source-control -Full` 13/13（`scmRows.default [277,111,145]`、拖动写回 `vm=[217,171,145]`、`scmCommitDiff files=10==git expected`、`gitOutput=False`）；真实鼠标拖动未目视 |
| `done/2026-12-29-test-cleanup.md` | 测试代码清理：删 `B3_8UiRefactorTests`（8 条源码文本断言，4 条已因合法实现改动而红）、重复的 Grep 边界用例、server 端重复的 `ToolOutputStoreTests`（4 条）；补 1 条覆写不新增落盘文件的断言 | 已完成（2026-12-29 归档）：`build.ps1 -Dev` 0 warning / 0 error；桌面 1714 → 1705 条、失败 6 → 1（剩余红为他人未提交的 `MailPageView.axaml` 字号字面量）；server 654/654 |
| `done/2026-12-29-mail-browse-and-todo-target.md` | 邮箱页可查看邮件（账户选择 / 最近 30 封 / 正文与附件 / 翻页）；Mail 规则新增 `target=todo`，命中后按稳定 id 写入目标工作区 TODO 队列，由自动驾驶起独立会话 | 已完成（2026-12-29 归档）：`build.ps1 -Dev -Fast` 0 warning / 0 error；`MailCoreTests` 23/23；`probe.ps1 shot mainpanel -Full` 16/16（`MP12/mail` browse[combo=True selected=probe todoTarget=True]）；真实邮箱服务直调 670 封、可读 GitHub 失败通知；未在真实桌面目视组合链路 |
| `done/2026-12-29-todo-completion-superagent-gate.md` | TODO 完成权收口：执行会话 `todo_complete` 只提交完成申请（新状态 `review`），Super agent 的 `todo.complete` 复核 `Checks` / 证据后才落 Done 并记录验证者、时间与依据；无 Super 时停在待验证，不重试、不自报完成 | 已完成（2026-12-29 归档）：`build.ps1 -Dev -Fast -NoKill` 0 warning / 0 error；Todo/Superagent/Mcp/B1bHostBridge 定向单测 377/377；新增 / 改写用例见该文 §8；真实宿主 Super 在线确认与 `todo-bound` 探针未跑 |
| `done/2026-12-29-mail-service-packaging.md` | 发布链路补齐邮箱服务：`publish.ps1` / `publish-aot.ps1` 都发布自包含单文件 `Coax.MailService.exe` 并跑 `--selftest`；`package-integrity` 增 `-RequireMailService`；`run.ps1` / `run-aot.ps1` 缺件即触发重发 | 已完成（2026-12-29 归档）：IL 包 165.3 MiB / 275 文件、AOT 包 127.7 MiB / 17 文件均含邮箱服务，自检 10/10；旧启动目录按新规则判 `必需文件缺失`；`run.ps1 -NoBuild` 启动后桌面从包目录拉起 `Coax.MailService.exe` |
| `done/2026-12-29-transcript-row-host-recycle.md` | 会话流行容器复用：`TranscriptRowHost` 缓存子树 + 分类型回收池（24），池满释放子树；锚点 / 折叠 / 持久化判定同步 | 已完成（2026-12-29 归档）：build 0/0；相关单测 79/79；行树重建 677→272、存活 `MarkdownView` 1,603→22、live heap 1,710→326 MB，8 分钟扫描末 priv 455 MB |
| `done/2026-12-29-transcript-scroll-soak-evidence.md` | soak 滚动取证：逐拍记录请求 / 回读偏移、行程与实现区间，到顶自动翻「显示更早」；新增 `--mem-soak-earlier-pages` / `--mem-soak-scroll-stop` | 已完成（2026-12-29 归档）：build 0/0；未翻页 soak 行程仅 2,667 px（4.7 屏）、翻页后 264,895 px / 19 页 / 218 行；停手后对象回落、无无界托管泄漏 |
| `done/2026-12-29-component-perf-audit.md` | 组件级复核：文件查看器查找防抖 + 命中索引，56 处垂直滚动面全部接平滑滚轮（含 MarkdownView 内 JSON / 代码块），工具输出与回合 diff 分块虚拟化，文件查看器复制族统一重试与失败提示，会话流横幅去 UI 线程读盘，文件树/SCM/会话/面板列表整表 Reset，浮层 200 ms 退场与追加行渐入，字号守卫收口 | 已完成（2026-12-29 归档）：build 0/0；相关单测 74/74（字号守卫转绿）；`ui-surface` 探针 31/31（exit 0，含 `viewer-wheel` 中间帧）；`fold` 36/37（唯一红为既有 `thought.end.chase` 偶发，见该文 §13.5） |
| `done/2026-12-29-motion-perceived-smoothness.md` | 体感动效：8 个按钮类补 ≤100 ms 按压反馈；会话流滚轮按 48 px/格、55 ms 时间常数插值，精度滚动/修饰键/内层滚动容器/关动效全部旁路 | 已完成（2026-12-29 归档）：`build.ps1 -Dev -Fast` 0 warning / 0 error；`TranscriptAutoScrollTests` 6/6（含 2 条新增）；演示页 `todo/2026-12-29-motion-demos.html` 自检 8/8；其余项（乐观更新/弹簧跟随/overscan/边缘渐隐）已存在，Flip 不适用、浮层退出已由 `done/2026-12-29-component-perf-audit.md` 补上，见该文 §2 |
| `done/2026-12-29-session-history-batched-load.md` | Session history 首屏慢：从「递归遍历整盘 + 每条 summary.json 重读解析」改为按文件 mtime 从新到旧分批异步加载（128 文件/批，首屏 3 页后收手，`Load More` 续读），`summary.json` 解析结果按路径 + mtime + size 缓存 | 已完成（2026-12-29 归档）：真实历史 1 501 文件 / 1.51 MB，首屏首批 128 条 / 57.9 ms（旧递归枚举单项 ~4 s），整盘补齐 101.9 ms，缓存热 0 次解析 / 31.7 ms；`SessionBatchedLoadTests` 5 例 + 原 `SessionDiscoveryTests` 5 例；端到端目视与滚到底自动续读记 BACKLOG §3 |
| `done/2026-12-29-super-slash-commands.md` | Super 输入栏斜杠命令：Super 会话按 ACP `available_commands_update` 同一契约发布 `/compact` `/new` `/history` `/stop` `/help`，选中即由会话本机执行、原文不进模型 prompt；ACP 表面仍插入文本交给 agent | 已完成（2026-12-29 归档）：`build.ps1 -Dev -Fast` 0 warning / 0 error；相关单测 69/69；`probe.ps1 shot superagent` 29/29（SA11 全绿）、`probe.ps1 shot slash` 8/8（ACP 插入语义不变）；真实模型压缩与真实桌面目视未走 |
| `done/2026-12-28-idle-perf-cpu-memory.md` | 按 12-28 内存日志做空闲态对账：`priv` 稳定在 440 MB 硬上限之上导致压缩回路每 45 s 一次（`compact`/`gc` 各 +80/h、`gcPause` +8.2 s/h、`cpuSec` +14 s/h）；改提交触发为「压缩后底座 + 10 MB」并 5 s 后判定收益，claim 看护改文件戳轮询，内存读数去重 | 已完成（2026-12-28 归档）：`build.ps1 -Dev -Fast` 0 warning / 0 error；定向单测 32/32（含 2 条新增）；压低触发线 A/B 同 102 s：`compact` 14→3、`gcPause` 704→222 ms、`privPeak` 282→281；生产 7 会话长序列复测与 `alloc` 剩余归因记 BACKLOG §2.23 |
| `done/2026-12-28-coax-mail-inbox.md` | COAX 内置邮箱：MailKit 收信（多账户 / OAuth2 / UID 游标）、JSONC 账户与规则、确定顺序求值、Message-Id 去重与每分钟限流、命中后接 `AutomationService.SuperTurn` / 工作区 `RunAgentPrompt`；邮箱面板（账户 / 规则 / 队列 / 日志） | 已完成（2026-12-28 归档）：`build.ps1 -Dev -Fast` 0 warning / 0 error；`--filter FullyQualifiedName~Mail` 21/21；`probe.ps1 shot mainpanel -Full` 16/16（新增 `MP12/mail`：panel=Mail、rows=1/1、editor=True、draftFields=5），截图 `90-mainpanel-mail.png`；真实邮箱端到端与 AOT 运行时未验证，边界见该文 §10 |
| `done/2026-12-28-superagent-independent-process.md` | Super Agent 模型层拆成独立 exe（`desktop/Coax.SuperAgent`）：stdio NDJSON 协议、懒启动、免重启重载；会话循环 / 工具 / 记忆 / TODO 留在桌面进程 | 已完成（2026-12-28 归档）：独立 build / publish 0 warning；`--selftest` 16/16；`build.ps1` 全量通过（`SUPERAGENT-MERGE added=4`，stage 125.5 MiB）；`probe.ps1 shot superagent` 24/24（SA2/lazy、SA8/reload 为新增）；Superagent 单测 256/256；边界见该文 §8 |
| `done/2026-12-28-build-stage-split.md` | build.ps1 只发 stage、run.ps1 负责解锁最终目录并从 stage 复制（用户确认的预期分工） | 已完成（2026-12-28 归档）：build.ps1 不再触碰 artifacts\win-x64；实例运行中 `build.ps1 -Force` 后存活；`run.ps1` 的 STOPPED→STAGE-COPY→STARTED 全链路实测通过 |
| `done/2026-12-28-scm-three-sections.md` | 源代码管理改三块可折叠区块（Changes / Repositories / Graph，按用户提供的 VS Code 截图）：Changes 保留现有列表 / 树与行能力；Repositories 扫描工作区 Git 仓库（单行：名称 / 分支 / ↑↓，点行切活动仓库）；Graph 从底部输出框升级为面板内第三块（展开才跑 git log；提交列表 = 圆点 + 标题 + 引用胶囊 + 作者，点行看摘要 / patch）；折叠 / 视图 / 排序写入 `WorkspaceLayout.Scm` | 已完成（2026-12-28 归档）：`build.ps1 -Dev -Fast` 0 warning / 0 error；新增 `SourceControlSectionsTests` 4 例，SCM 定向 14/14；`probe.ps1 shot source-control -Full` 3/3（`scmSections headers=3`、`scmGraph collapsed/reopened`），截图 `69-scm-sections.png`；残余见 BACKLOG §2.25 |
| `done/2026-12-28-code-hygiene-reaffirm.md` | 50-code-hygiene 逐条重申 + 第一批零引用成员清理：24 个成员 / 16 个文件 / 净 -143 行；@RelayCommand 与测试缝保留项逐条留证 | 已完成（2026-12-28 归档）：`build.ps1 -Dev -Fast` 0 warning / 0 error；受影响分组单测 359/359；每项删除都有 `git grep` 零引用证据；存量未覆盖：同名 helper 聚类、`COAX_*` 开关 ~180 个、SukiUI 去留（记 BACKLOG §2.24） |
| `done/2026-12-28-agent-runs-stop-and-terminal-timeout.md` | Agent Runs 的 Stop 停不掉、终端 48 分钟不收尾：`Exited` 回调的无参 `WaitForExit()` 被 detached 孙进程继承的管道卡死；`Kill` 只做树杀，脱离父链的 daemon 杀不到，根进程已退出时仍报成功 | 已完成（2026-12-28 归档）：新增作业对象 `ProcessJob`（不设 kill-on-close）、2 s 有界排空、`wait_for_exit` 的 `MaxWaitMs` 截断（超时只交还控制权、不强杀）；`Coax.Spike agent-terminal` RESULT PASS（新增 3 条检查），定向回归 109/109，`build.ps1 -Dev -Fast` 0 warning / 0 error |
| `done/2026-12-28-session-tab-busy-stale.md` | 回合已结束但左栏会话行仍显示 Running：会话行状态在 `OnTurnCompleted`（持回合槽）时被快照；槽释放后的 `OnTurnBusyChanged` 补刷 `UpdateSessionTab`，按真实 Busy 重写行状态 | 已完成（2026-12-28 归档）：新增 `SessionTabBusyRefreshTests` 2 例；相关回归 43/43；`probe.ps1 shot ask-user -Full` 8/8（`askUser.tab.idle status=Idle`），截图 80c 左栏 Idle |
| `done/2026-12-28-grok-ask-user-question-takeover.md` | Grok 原生 `ask_user_question` 接管：网关包裹 `_x.ai/ask_user_question` 与平铺 `x.ai/ask_user_question` 两种形态都解析，复用会话流提问卡（选项 label+描述、Custom/Other、多选、分页、提交/拒绝/取消三键），回 `AskUserQuestionExtResponse`（accepted answers / preview 标注 / 自由文本 Other+notes / plan Skip 的 skip_interview / cancelled）；10 min 超时（`COAX_ASK_TIMEOUT_MS` 可覆盖）卡片标 Timed out；未接线回 cancelled 而非软 ack 空对象 | 已完成（2026-12-28 归档）：`build.ps1 -Dev -Fast` 0 warning / 0 error；新增 `GrokAskUserQuestionTests` 8 例 + `AskUserQuestionTakeoverTests` 4 例 + 卡片 Cancel 例，ask 相关回归 47/47；`probe.ps1 shot ask-user -Full` 7/7（`ask_wrapped=accepted/UI`、`ask_flat=accepted/Core`、无 `missing field outcome`），截图 80a–80c；真实 grok 未触发原生提问 |
| `done/2026-12-28-agent-injected-turn-running-state.md` | Agent 自注入回合（后台任务 auto-wake）不显示运行态、无法取消：注入块到达且回合槽空闲时替它占槽并记 `WakeTurnToken`，`IsBusy` / 停止键 / 左栏 Running 随之出现，`turn_completed`（update 与通知两条通道）释放并排空队列 | 已完成（2026-12-28 归档）：档案证据 `01a2bb61…/updates.jsonl` 542–543 行 `turn_completed` + `hideFromScrollback` 注入块；新增 `WakeTurnAdoptionTests` 4/4，受影响回归 70/70，`build.ps1 -Dev -Fast` 0 warning / 0 error；真实宿主未现场复现 auto-wake |
| `done/2026-12-30-agent-turn-running-state-wake-hold.md` | Agent 在跑但 Coax 空闲、无法取消：wake 回合改为独立锁存，注入块与本端回合重叠也认领；终态按 prompt_id / 合成前缀匹配；锁存期间发送排队；15 分钟兜底 | 已完成（2026-12-30 归档）：档案 `01a2c4bf…` 541/542/564/565 行取证；`WakeTurnAdoptionTests` 9/9，`FullyQualifiedName~Session` 258/259（1 个并行 TODO 失败）、Hibernation+Transcript 97/97、Composer+StatusBar+SessionTab 26/26、Grok+Workbench 95/95；真实宿主未现场复现 |
| `done/2026-12-28-superagent-image-and-path-preview.md` | Super agent 图片直读 + 输入框只读预览：composer 附件按 Anthropic `image` 块（base64）随 user 消息发送，用户气泡回显缩略图；图片字节落 `superagent\images\` 侧车、`session.json` schema v4 记引用，重启/换模型重播种按引用回读；粘贴仍插 `@路径`，任何 `@图片路径` 出只读缩略图 chip（点击灯箱），Super 与 Agent 输入框同口径 | 已完成（2026-12-28 归档）：`build.ps1 -Dev -Fast` 与 `-Probe` 均 0 warning / 0 error；Superagent + Composer + B1c 定向 290/290；`probe.ps1 shot superagent -Full` 23/23（SA4b：`previews=1 / stripVisible=True / clientImages=1`），截图 `90-super-path-preview.png`；真实多模态模型未调用 |
| `done/2026-12-28-markdown-chatacp-parity.md` | Markdown 渲染对齐 ChatACP：`_` 不再当强调标记（`create_session` / `TODO_UNKNOWN_ID` 原样显示）、`*` 支持嵌套与三连强调、反斜杠转义与硬换行、GFM 表格 1+ 短横线分隔 + 左/中/右对齐、连续引用合并；行内代码改 textPreformat 暖色 + 12% 前景 chip + 等宽，链接默认无下划线、悬停加下划线，h2 加分隔线，列表标记留 6px 间隔 | 已完成（2026-12-28 归档）：`build.ps1 -Dev -Fast` 0 warning / 0 error；新增 `MarkdownAlignmentParserTests` 9 条，`--filter FullyQualifiedName~Markdown` 74/74 通过；隐藏桌面 mock 截图对照 `%TEMP%\coax-md-review\final-agent-md.png`、`v4-blocks.png`、`v3-line1.png`；悬停下划线样式已编译、隐藏桌面无法注入鼠标未目视确认 |
| `done/2026-12-25-diff-open-in-files.md` | Diff 覆盖层标题栏新增 **Open in Files**：收起 diff → 右栏 Files 页签 → 文件树展开选中该文件 → 查看器打开同一份文件；Write 工具卡片与源代码管理行两条入口共用同一命令；删除 / 重命名后的旧路径置灰并给 tooltip 原因，绕过置灰时 toast 提示且不静默 | 已完成（2026-12-25 归档）：新探针 `COAX_PROBE_DIFF_FILES=1`（`probe.ps1 shot diff-files`）6/6 绿，截图 72a–72e；`source-control` / `keys` 探针回归；`build.ps1 -Dev -Fast` 0 warning / 0 error |
| `done/2026-12-25-inline-row-editors.md` | TODO / 自动化 / 通知渠道：`Edit` 在条目下方就地展开同一份表单；`New` 直接落一条默认条目（TODO 空条目 / 自动化停用任务 / 通知停用渠道）并滚进视口进入编辑；右侧新建 / 编辑抽屉整体删除；新增 `CollapsiblePanel`（惰性构建、160 ms 高度 + 透明度过渡、收起后移出可视树）；顺手修 `FeishuChannelStore.Upsert` 对已有渠道保存必抛「node already has a parent」 | 已完成（2026-12-25 归档）：隔离 mock 实例三页逐页截图（New TODO 长列表滚到新行并展开、New Task 停用默认作业、New Channel 停用默认渠道、`✕`/`Cancel` 收起、渠道保存 246 B → 431 B）；动画用临时 20 s 时长抓中间帧后恢复 160 ms 复测；`build.ps1 -Dev -Fast` 0 warning / 0 error；TODO 行内 Save 未在宿主点到、导入 / 设置抽屉保持原样 |
| `done/2026-12-25-file-tab-hover-contrast.md` | File 页签 hover 文字消失：根因是原 `:pointerover` 把前景设为 `CoaxAccent`（暗主题深色 `#3E4452`）叠在 Semi hover 灰底上；改为基态 `CoaxMuted`、hover/pressed `CoaxFg`、active `CoaxFg`，并把模板根 `PART_ContentPresenter` 背景三态置透明 | 已完成（2026-12-25 归档）：`22-hover.probe.txt` 实测 before `#ABB2BF` → after `#CCCCCC`、`tpl-bg` 透明；局部放大 `docs/evidence/2026-12-25-sidebar-visual/file-tab-hover-after.png`；`build.ps1 -Dev -Fast` 0/0；整轮 `--shot` 启动无异常、`err.txt` 0 |
| `done/2026-12-25-new-terminal-async-start.md` | 右侧面板新建终端卡顿：`NewTerminalTabCommand` 在 UI 线程同步跑 `StartControlSession`（宿主握手超时 8 s + ConPTY 附着），面板一起冻结；改为 `EnsureStartedAsync` 后台启动 + 「Starting terminal…」占位 + `ControlConnectionReady` 交给面板 attach | 已完成（2026-12-25 归档）：新探针 `COAX_PROBE_NEW_TERMINAL=1` 同口径前后对照，点击主线程耗时 8051 ms → 12.5 ms（中位），新建窗口 ≥100 ms 帧 3 → 0，首屏与键入回显三轮全 True；4 个单测 + 110 个终端/工作台用例通过；`build.ps1 -Dev -Fast` 0/0；遗留：独立 PTY 宿主本机不可达（首屏固定 ~8 s）另记 |
| `done/2026-12-25-pty-host-handshake.md` | 独立 PTY 宿主客户端 `PING` 恒失败：宿主对 `PING` / `KILL` / `KILLALL` / `TAIL` 只写一行内容就关流（只有 `LIST` 写 `.` 终止行），而 B3-2 后的 `ReadControlReply` 等终止行，EOF 后返回 `null` → `EnsureStarted` 恒 `False`、每次 attach 退回进程内宿主；宿主侧改为所有控制应答统一以 `.` 结束，客户端对「已读内容 + 断流」按完整应答收 | 已完成（2026-12-25 归档）：外部进程对同一管道连续 `PING` 全 `OK` 证明宿主与管道健康，临时诊断两侧时间戳显示宿主回包、客户端拿 `null`；修复后 `hostEnsure=True ms=815`、`HostDiagnostics` 五处全 `remote pid=…`、首屏 8086–8190 ms → 643–751 ms、`startSessionMs` 8100.6 → 10.8；`PtyClientRobustnessTests` 11/11、终端/工作台/本地端点 124/124、`build.ps1 -Dev -Fast -Probe` 0/0；遗留：`newterm.assert.ui-thread-block` 现红（控件实体化 21–31 ms，另立事项） |
| `done/2026-12-25-coax-sidebar-visual-refresh.md` | 左栏视觉对齐参考稿：实底方块品牌标记、胶囊过滤框 + 放大镜、42 高导航药丸（中性激活底）、分隔线 + 全大写 `WORKSPACE` 标题（右侧「新建工作区」入口）、工作区行卡片化、会话缩进、底部读数行；分组 `+` / 工作区 `+` / 会话 `×` 三个行尾图标同列（中心 x=257.5，1440×900 像素实测） | 已完成（2026-12-25 归档）：`build.ps1 -Dev -Fast` 0 warning / 0 error；静默 mock `--shot` 改前/改后各 115 PNG、`err.txt` 0；亮色主题、折叠 rail、角标 / 未读态、搜索框 focus 态未复核；本轮按用户口径只做编译检查，未跑单测 |
| `done/2026-12-25-worker-transcript-parity.md` | Worker / Subagent 会话面板与主 Chat 面板对标：行投影收敛为 `TranscriptProjection`（工具气泡名 / 输入段 / Diff / 输出全文 / 图片 / read 行区间 / 引用站点与主面板同一实现），多帧合并收敛为 `GrokToolCallMerge`；`WorkerPool` 与子代理时间线保留合并帧供面板取用；worker 槽位旁观改为文本并尾行、工具按 `toolCallId` 原地更新 | 已完成（2026-12-25 归档）：`build.ps1 -Dev -Fast` 0 warning / 0 error；新增 `WorkerTranscriptParityTests` 10 条，`Transcript` 组 86 条、`Row*` / `SessionStreamViewModelTests` 组 77 条、Subagent / Worker 组 30 条全绿；面板骨架与只读 / 进程级停止等差异按文档保留 |
| `done/2026-12-24-coax-ui-english.md` | 界面文案英文化：COAX 自身界面 chrome（标签 / 按钮 / 菜单 / 工具提示 / 占位符 / 空态 / 状态行 / 错误提示 / toast / 面板标题 / 设置项 / 对话框标题）全部改英文并统一术语；提示词、会话流正文、系统行、日志、MCP 工具描述与用户数据保持中文，设置过滤保留中文别名 | 已完成（2026-12-24 归档）：`build.ps1 -Dev -Fast` 0 warning / 0 error；desktop 全量单测 1540 / 0；新增 `UiEnglishGuardTests`（XAML 注释外无 CJK + 展示文案文件无 CJK）；mock `-Shot` 截图留证 |
| `done/2026-12-24-session-identity-and-routing-refactor-todo.md` | 会话身份与路由重构：收敛会话身份单一来源（`SessionRuntime` 身份字段私有化，只经具名方法迁移）、路由规则单点定义（新增 `SessionRouting`，网络层与 VM 共用一条判定，`allowWhenUnbound` 区分两层）、载入流程显式化（`ReplayTranscriptAsync(targetSessionId)` + `CompactionPairing.Reset`）、渲染目标显式化（删除 `_renderTarget`），注入路径统一入口；P2-1~P2-3 留 BACKLOG §2.19 | 已完成（2026-12-24 归档）：`build.ps1 -Dev -Fast` 0 warning / 0 error；desktop 全量单测 1521 / 0；新增 `SessionRoutingTests` / `SessionIdentityTests` / `SessionConfigRoutingTests` / `SessionApplyRoutingTests`；`grep _renderTarget` 0 命中；§8 实施记录逐项列出落点 |
| `done/2026-12-24-session-parity-followups-todo.md` | 会话流对标复核（ChatACP 踩坑点 15 条）：3 条真问题已修复（A1 auto-continue 读回合缓冲全文快照、A2 worker 多会话模式 / 配置项按 `sessionId` 分桶、A3 `interaction_resolved` 提到会话过滤之前），C1 子代理时间线按用户确认补齐并对齐 ChatACP 形态（主会话流只读链接行 → 工作台「旁观」只读会话），其余判为不成立或已对齐；盘符大写在 grok 1.0.116 上实测不成立 | 已完成（2026-12-24 归档）：`build.ps1 -Dev -Fast` 0 warning / 0 error；desktop 全量单测 1529 / 0；`AutoContinue_Decision_Uses_Full_Turn_Buffer` / `SessionConfigRoutingTests` / `B4dGrokSplitTests.InteractionResolved_Closes_Card_Even_For_Foreign_Session` / `SubagentTimelineTests`（6）/ `SubagentChildRoutingTests`（2）；A3 请求侧经 ChatACP 核对不做过滤；C1 的 mock `fold` 探针 `subagent.spectator ok=True` 与 `spectator.view` 见 §2.20 |
| `done/2026-12-23-vulkan-render-backend-evaluation.md` | Vulkan 渲染后端评估（`COAX_RENDER=vulkan`）：9 个探针场景 75 项断言全绿、布局树/样式转储与 ANGLE 完全一致、截图 MAE 0.0029–0.0314；采样 CPU 持平、线程 48 vs 173、GPU 3D 峰值 7% vs 2–3%；私有提交峰值 542–564 MB vs 428–433 MB、共享显存 67 MB vs 5 MB；`image-attach` 3/3 次 143–396 ms GC 暂停（ANGLE 3–9 ms）；结论：保持 ANGLE 默认，Vulkan 保留实验开关 | 已完成（2026-12-23 归档）：PerfProbe Vulkan r1–r3 vs ANGLE v2–v3；探针 ui-surface 30/30、a11y 11/11、md-cards 5/5、wallpaper 2/2、visual 1/1、selection 2/2、diff-5k 14/14、panes 6/6、keys 4/4；chat-column / agent-terminals / source-control 两侧同为 exit=2（脚本或夹具问题）；未验真实回合与 RenderDoc Vulkan 抓帧 |
| `done/2026-12-23-gpu-render-perf-optimization.md` | GPU 渲染与性能优化收尾：Unreal Insights GPU 维度映射 + RenderDoc 离线解析 + PerfProbe / 进程采样；首帧 draw 100→22、字体逐键通知改批量、stream-append 批处理、MarkdownView 合并 token / 裁剪绘制 / 缓存、settings 延迟挂载、TurnHistory 基线不阻塞发送；默认渲染后端保持 ANGLE | 已完成（2026-12-23 归档）：`font-switch` actMs 1389.5→374.6、gt100 4→0；`stream-append` actMs 108.6→6.4；`code-block` allocMB 6.6→4.2；`diff-5k` ANGLE 14/14、software 12/14（DP1d / DP3 超阈值）；收尾 `privMB=410.4 wsMB=469.2 LOH=16.0 gcFrag=4.5 threads=173`；工具脚本入仓 `scripts/renderdoc/`；遗留见该文 §6 |
| `done/2026-12-22-vendor-log-classification-and-session-info-wire-prefix.md` | vendor 日志标红与上下文窗口线名：vendor / permission 不再按类别标红，vendor 协议通知降为 debug，真实失败归 error；ACP 扩展方法补前导下划线（`_x.ai/session/info` 等） | 真实 grok 1.0.116 探测：`x.ai/session/info` 回 -32601 / `_x.ai/session/info` 返回 400k；`update_mcp_servers` 同样；build 0/0；单测 23/23；mock `context-window` 探针 ok=True |
| `done/2026-12-22-turn-history-delta-snapshot.md` | 大仓库发送卡住根治：影子仓库只跟踪真实 git status 报告有变更的文本文件，干净仓库影子索引为空；写前内容与差异按 meta 的 gitHead / statuses 三方合并，恢复只改写差异路径并跳过 skipped；清理后 HEAD 回到 unborn，复用提交前校验存在性；删除全部旧影子仓库，不保留旧版兼容 | 实测真实 status 1.7 s / 110 B / 2 条（旧影子 status 12.8 s / 20 MB / 216k 条）；影子树首轮 2 个文件、回合后 3 个，objects 86 KB；`TurnHistoryServiceTests` 25/25；build 0/0；bugfix mock 回合产出 base/end 与 meta；真机 `-Live` 未验 |
| `done/2026-12-21-user-bubble-shrink-no-fold.md` | 用户消息气泡按内容收缩、去掉 3 行自动折叠：`MarkdownView.ShrinkToContent` 在全部块为单行段落时报告固有文本宽；`UserRow` 改回完整 Markdown 渲染，对齐 ChatACP `UserRow`；删除 `UserRow` 折叠状态、`promptPreview` / `promptFold` 样式、`PromptColumns` / `HeadVisual` / `VisualLineCount` 及相关测试与持久化 / 全折叠分支 | `build.ps1 -Dev -Fast` 0/0；`MarkdownViewShrinkTests` 7/7；desktop 分批单测 1358 通过 + 1 例既有无关失败（`B2cLifecycleAuditTests`，`MainWindow.Evidence.cs:2773`）；server 全量 649/649；`fold` 探针 36/36（`70b-user-prompt bubble=161x67 markdownVisible=True shrink=True foldButtons=0`，留证 `artifacts/probe/user-bubble-20261221`）；超长单行观感未单独目视 |
| `done/2026-12-18-grok-leader-close-unused-sessions.md` | Grok leader 未使用会话关闭：关闭页签、重启、回收、失败回滚、退出时向 leader 发 `session/close` 回收 resident actor 与 MCP 子进程；以 claim 文件判定属主，被接管与保留旧页签的新会话不关闭 | 已完成（2026-12-18 归档）：`build.ps1 -Dev -Fast` 0/0；定向单测 23 通过（`CanClose` / `CloseSessionAsync` 线缆桩）；Spike r3 `R3-LEADER-CLOSE-*` 全部 PASS；真机矩阵与 §5.6 P2 孤儿清扫待补（BACKLOG §2.17 / §3） |
| `done/2026-12-17-style-frame-attribution-todo.md` | 样式帧归因与 Avalonia「按类延迟附加」补丁：整份 55.8 MB 档案重放基线 725 → 软件光栅 299（IL）/ 268（AOT）、GPU 435 MB（2026-12-23 起默认渲染后端保持 ANGLE，`COAX_RENDER=software` 为可选低内存模式）；补丁以本地包 `12.1.4.1` 接入 IL 与 AOT | 已完成（2026-12-18 归档）：`StyleSettings.DeferClassOnlyStyles` 默认关闭、Coax 显式开启；Avalonia.Base 单测 3,108 / 0；fold 36/36、diff-5k 3/3、selection 2/2；md-cards 探针 4/5（直接驱动 5/5，既有竞态）；`Coax.Desktop.Tests` 691 / 0；AOT 77.2 MiB；剩余探针与上游跟进项见 BACKLOG §2.16 / §3 |
| `done/2026-12-17-feishu-notification-channels-schedule.md` | Primary 回合飞书推送与定时启停：三条自动化任务（跨工作区 Primary 推送、21:00 启用任务 1、10:00 停用任务 1，直接启停任务 1 本身）；跨工作区脚本仅允许绝对路径；「通知渠道」作为与自动化、TODO 同级的并列面板，支持渠道 CRUD 与逐渠道测试，渠道存 `~/.chatacp/coax-channels.jsonc`（JSONC） | 已完成（2026-12-18 归档）：两工程编译 0 error；真实飞书 OpenAPI 送达 `via=openapi`、回环端点验证 webhook 投递；「所有工作区」仅 Primary 可选；单测 / 探针与渠道面板真实宿主目视为验收缺口（BACKLOG §2.15 / §3） |
| `done/2026-12-16-memory-peak-500mb-todo.md` | 内存峰值 ≤500 MB：先弄清每块内存去向（对账 ±5%），在用户完全无感的前提下压峰值专用提交 | 已完成（2026-12-18 归档）：同负载基线 725 → 软件光栅 299（IL）/ 268（AOT）、GPU 435 MB（2026-12-23 起默认保持 ANGLE）；现场 1 GB 记录核实为 `privPeak=1097`；整档重放 1,600 行 / 672 万字符；fold 36/36；剩余对账点、8 h / 3 天长跑与部分视觉对照见 BACKLOG §2.13 / §2.16 / §3 |
| `done/2026-12-16-automation-superagent-target.md` | 自动化任务目标直选 Super Agent：目标下拉加 sentinel `@super`，到点经窗口 Hook 发一轮 Super 回合，Super 忙时排队并在用户离开 10 分钟后派发；不新增字段或开关 | 已完成（2026-12-18 归档）：`build.ps1 -Dev -Fast` 0 warning / 0 error；`Superagent*` 单测 162 通过、AOT 修复后 163 通过；`probe.ps1 shot automation-super -Full` 7/7；AOT 独立包探针 18/18；剩余 P2 见 BACKLOG §2.14 |
| `done/2026-12-18-dsh-cua-relay-on-demand.md` | dsh-cua 改经 AcpHost HTTP 端点 `/mcp/cua` 按需中转：initialize / tools/list 缓存应答不派生进程，`tools/call` 时向桌面端拉取实时配置并按需派生安装目录的 `DeepSeek Harness.exe`；子进程可被 dsh 更新器按路径前缀直接结束，COAX 下次调用检测到未运行再重启 | 真实中转探针 ALL-PASS（更新器式快照击杀 → 无自发重启 → 下次调用新 pid 重启；无 /T 结束宿主同样经 JobObject 清理子进程）；AcpHost Release 与 `build.ps1 -Dev -Fast` 0/0；定向单测 21/21；桌面 GUI 端到端与真实 `cua_run_code` 未验 |
| `done/2026-12-18-channels-empty-means-no-push.md` | 自动化渠道对齐 ChatACP：空 / null = 不推送，`["*"]` / `["@all"]` = 全部启用渠道；代码不含迁移，现有 `cron.json` 中需要通知的两条作业均显式写 `["feishu"]`（本机唯一渠道） | `build.ps1 -Dev -Fast` 0 warning / 0 error；按用户要求只编译不跑测试；渠道三态、空渠道不投递的用例记在文档 §4 待补；真实飞书投递未复测 |
| `done/2026-12-18-history-row-context-menu.md` | 会话历史行内按钮收进右键菜单：行内只留圆点 + 标题（左键载入），置顶 / 重命名 / 复制 ID / 免重放续接 / 归档 / 删除进 `Button.ContextFlyout`；顶部刷新按钮保留 | build 0/0；静默 mock 取证 `26-session-history.png` + 布局树（每行 1 个 445×62 的行按钮、标题宽 429，无图标钮）；右键弹层点击未自动化验证（隐藏桌面 PostMessage 无效） |
| `done/2026-12-18-todo-complete-status-gate.md` | `todo_complete` 状态闸门由白名单改黑名单：`Paused / Blocked / Failed` 可直接自报完成（仍需宿主证据复核），`Pending / Cancelled` 保持 `TODO_NOT_ACTIVE`，`Done` 仍返回 `alreadyDone`；不再要求目标是队列里唯一的 Running 项 | `build.ps1 -Dev -Fast` 0 warning / 0 error；按用户要求只编译不跑测试，四条回归用例记在文档 §4 待补 |
| `done/2026-12-18-file-tree-git-decorations.md` | 文件面板 Git 装饰对齐 VS Code：文件名按语义着色 + 行尾单字母徽章（M/A/D/U/C）、目录按子孙聚合着色、筛选态同样装饰、SCM 写操作后自动刷新 | `probe.ps1 shot filetree -Full` 12/12（行级回读 fg：改 #ffd19a66 / 增 #ff73c991 / 删 #fff48771 / 常态 #ffcccccc；提交后徽章自动消失）；定向单测 21；build 0/0；外部终端 git 与真实冲突未覆盖 |
| `done/2026-12-18-style-scope-visual-regressions.md` | 作用域化后的视觉回归：Context 用量面板样式搬回应用级；工具行状态变体与基样式恢复重构前级联顺序；应用级状态变体下沉到对应作用域；8 个主题文件按 `0d0e5d4` 顺序重排后逆序对为 0 | build 0/0；单测 691；`context-panel` 探针 8/8；`fold` 36/36；`panes` 截图确认绿色完成图标（场景未跑完，24 min 后终止） |
| `done/2026-12-18-superagent-memory-and-primary-turn.md` | Super agent 只读 Grok memory-v2（`memory_list` / `memory_get` / `memory_search`，按工作区解析 `workspaces/<slug>-<hash8>`）；turn 作业「直接运行」改用激活会话最后一条回答、无会话喂默认正文；按 ChatACP 复核 turn 发送链路（完整正文、运行中跳过、lastRun、空回答占位、agent meta） | build 0/0；新增单测 16；全量 683 通过；`superagent` 探针 20/20；真实 COAX 记忆目录读取已用临时用例核实 |
| `done/2026-12-17-superagent-automation-logs-config-read.md` | Super agent 补齐 `automation.logs`（跳过 / 失败原因 + 最近执行日志尾部）、`config.read`（cron.json / coax-channels.jsonc，密钥与 webhook 脱敏）；`@all` 作业的相对路径 script 返回 `AUTOMATION_BAD_SCRIPT_PATH`；工具面新增 `automation_get` / `automation_logs` / `config_read` / `todo_get` | build 0/0；Superagent 单测 195 |
| `done/2026-12-17-superagent-todo-automation-capability.md` | Super agent 命令面补齐 TODO / Automation：`todo.get`、`todo.complete`（只认机器检查项）、`automation.get`、`automation.create` / `automation.edit` 扩参（precheck / task / script / input / reuseSession / missedRunGraceMinutes / runAgent / agentPrompt / agentTimeoutMs / channels），改目标用独立 `target`（@super 仅 cron、@all 仅 turn） | build 0/0；Superagent 单测 190；`superagent` 探针 20/20（新增 SA2d 真实注册表 create→get→edit→get→delete） |
| `done/2026-12-17-super-context-surface-no-stomp.md` | Super 表面上中栏上下文环 / 标题 / 分母只由 Super 写：后台工作区会话的实时用量、回合结束用量与窗口上报不再覆盖同一个环 | 修复前探针红灯 `used=12345 window=262144`，修复后 `context-panel` 8/8（`super-no-stomp ok=True used=20000 window=400000`）；Superagent 单测 168、Context / Composer 25；build 0/0 |
| `done/2026-12-17-super-context-usage.md` | Super agent 上下文用量口径：环 / 标题的分子改为最后一次 API 调用的 prompt，成本累加只进面板回合行；后台压缩门槛改用上下文口径；旧落盘按「上下文未知」恢复 | build 0/0；Superagent 单测 166 全绿；Context / Composer 25 全绿；`context-panel` 探针 7/7（`used=20000` / `calls=5` / `input=100000`）；真实模型回合未跑 |
| `done/2026-12-12-memory-architecture-todo.md` | 内存架构整改：只保留 Grok 历史源，去掉双档案，稀疏索引 + 分块随机读，行模型 M1–M8，工具正文 >128K 落盘，压缩分级与诊断面 | 2026-12-16 归档（§11）：P0 全部落地；P1 读取层落地、三项性能门槛未达；P2 `RenderRow` / P3 全量增量解析 / P4 终端图片合成 / P5 长跑未做，残项见 BACKLOG §2.13；归档复核 build 0/0、定向单测 42/42 |
| `done/2026-12-15-coax-superagent-command-surface.md` | Super agent 命令面：会话 / Automation / 工作流 / TODO / 聊天（P0 + P1）；工作区、视图导航、终端执行、文件写、SCM 写、设置归 P2 | 注册表 51 条命令；P1 收尾 7 条（`session.search` / `automation.refresh` / `todo.autopilot` / `workflow.validate` / `chat.*-hunk` / `chat.clear-selection`）；`SuperagentCommandSurfaceTests` 4 例；P2 记入 BACKLOG §2.12 |
| `done/2026-12-16-superagent-grok-build-parity.md` | Super agent 对标 Grok Build：用量与 Cache 命中率常显、MAF 自动压缩、`AgentSession` 底座、免费命令面 P1 | B0 / B1 / B2 落地；`SuperagentCompactionTests` 4 例；`superagent` 探针 19/19（SA10 压缩卡）；B3–B5 记入 BACKLOG §2.12 |
| `done/2026-12-16-markdownview-textlayout-todo.md` | MarkdownView：纯 `TextLayout` 单控件渲染，每条输出 / 思考正文一个自绘控件，不再组合子控件 | 实现已落地：旧 `MarkdownBlock` 删除、全部宿主切换；`md-cards` 5/5、`selection` 2/2 已留档（§7.5）；内存 A/B 与 `-Live` 目视待补（BACKLOG §3） |
| `done/2026-12-15-coax-superagent-single-session.md` | 单一全局 Super agent 会话：唯一使用 MAF；工作区列表上方入口、TODO NeedsYou 监视、派发创建普通 Grok ACP 会话 | B0–B6 落地；`web_search` 与 P1 命令面大部分已登记；剩余 P1 缺口、P2 授权域见命令面对标文档；旧多 Ticket 方案在 deprecated |
| `done/2026-12-16-coax-workbench-refactor.md` | 工作台重构：删除 WCI 页面 / 索引服务 / `chatacp-wci` MCP 端点与三个工具；工作台去掉内层页签条与标题，只留 Workers / Workflow；轨迹 / 自动化页签删除，自动化提醒与验证迁为顶层页抽屉，旁观并入空态，VPN 提为右栏第 6 号页签 | W1–W7 全部落地；`build.ps1 -Dev -Fast` 0 warning / 0 error；按用户确认不跑单测；右键目录 `.wci/*` 与 `wci.llm` 配置保留 |
| `done/2026-12-15-todo-panel-cross-workspace-aggregation.md` | TODO 面板改为跨工作区聚合：每行显式工作区胶囊（label 与 `list_workspaces` 同源）、工作区 / 状态筛选可叠加、单工作区读取失败可见、合并顺序稳定 | `todo-aggregate` 探针 7/7（13 行 / 3 工作区、失败横幅与顺序稳定有读数）；`mainpanel` 15/15；聚合单测 6/6；全量 599 通过 + 1 项与本次无关的 MCP 环境失败；列表每刷新按工作区各读一次 `queue.json` |
| `done/2026-12-15-superagent-reasoning-streaming.md` | Super agent 思考 / 正文接真 SSE 增量交付；回合内按到达顺序持久化思考 / 工具 / 正文段，刷新完整回放 | 单测 146 通过；`superagent` 探针 18/18（`SA4/thought-stream` thoughtWhileBusy=True）；真实第三方端点未跑 |
| `done/2026-12-15-composer-reasoning-effort-config-options.md` | Chat 输入栏 REASONING EFFORT 取值域改由 ACP `configOptions` 驱动（模型元数据兜底），切换走 `set_config_option(reasoning_effort)` | mock 全量：MODEL `items=3` + EFFORT `items=5` 同排内联、`sel=high`；build 0/0、Composer VM 单测 11 通过；真机点选未做 |
| `done/2026-12-15-file-tree-copy-path.md` | 文件浏览器右键「复制路径」：改为带重试的剪贴板写入 + 失败 toast；根级与子目录文件走同一路径，复制绝对路径 | `ui-surface` 23/23；`71-ui.probe.txt` 根级 `.gitattributes`、子目录 `.git\COMMIT_EDITMSG` 与失败提示三条 ok=True；OS 剪贴板在本会话被系统级占用（进程外 `Get-Clipboard` 也失败），探针用 `InMemoryClipboardService` 验证链路 |
| `done/2026-12-15-todo-complete-http-default.md` | TODO 上报默认走宿主工具桥纯 HTTP（`todo_complete` / `todo_block` / `todo_note`），并修复 AOT 包缺 `Coax.AcpHost.exe` 导致 MCP 端点全挂 | dev 隐藏桌面实测 `/call` 完成 + `todo_note`，队列 `done`；`publish-aot.ps1 -SkipMockAgent` 旁路发布含宿主；运行中旧包需重建重启；单测未运行（用户要求） |
| `done/2026-12-15-coax-main-panel-routing.md` | TODO / 自动化页从 ZIndex 覆盖层改为主面板路由：互斥、右栏释放列宽、页面占中栏、42px 标题条 + 窗口三钮、导航回 Conversation | `mainpanel` 15/15、`superagent` 16/16、`ui-surface` 20/20；相关单测 138 通过；窄窗 1024/980 与切工作区重绑有读数；真实模型与标题拖动未验证 |
| `done/2026-12-14-coax-todo-autopilot.md` | 工作区 TODO 自动驾驶：持久队列 + 串行调度 + 自有会话 + 宿主证据复核 + MCP `chatacp-todo` + 顶层页面 | build 0/0；desktop 337 单测全绿；mock 真实宿主种三条 TODO 截图与快照核对；AOT P/Invoke、真 Grok 端到端与窄窗目视未验证（§23） |
| `done/2026-12-14-avalonia-row-memory-1.5x-todo.md` | Avalonia 行内存降到 Electron 1.5x 以内：真实 Grok 会话 + IL/AOT 双版本，window private commit 全部通过 1.5x，交互与 Markdown 渲染保留 | 研究验收已收口（§13.6 / §15）；折叠思考切片已迁回 main（ratio 0.62）；用户提示头段与长段行窗口化留在 BACKLOG；可迁移收益仍按 3–7 MiB（0.3%–0.7% 峰值）口径 |
| `done/2026-12-14-avalonia-row-memory-final-report.md` | Avalonia 行内存最终报告（验收结论，研究域）：交互保留 + Markdown 渲染下，三会话 window private commit 均 ≤ 1.5x Electron（IL 0.86 / 1.06 / 1.19，AOT 0.74 / 0.96 / 1.08） | 240 行 mdrow 19.49 MiB 为实验室全量物化口径，**不能作为 COAX 收益引用**（COAX 已行级虚拟化）；§7.4 折叠切片已在 main 落地，见 memory TODO §7.11；视口内整形收益约 7–10×；像素 parity 与真机 GPU 未验证 |
| `done/2026-12-14-avalonia-row-memory-research.md` | Avalonia 行内存阶段性研究报告（研究证据）：真实会话归一化、T0/T1 采样协议、IL/AOT 与 Electron 的 private commit 对照 | 方法论与护栏价值为主；结论以最终报告为准，本文留作证据底稿 |
| `done/2026-12-14-memory-growth-vs-dsh-todo.md` | 单条消息的底层内存机制：M1–M8 全部落地，文本行收尾为单份正文、助手分段区间引用、工具全文只由 store 持有一份（落盘后输出段改挂 ≤64K 内联前缀）、编辑台账去 `After`、行模型观测 | 37 条相关单测通过；`probe.ps1 shot fold` 33/33；2K 文本行 4.1–4.4 KB、64K 工具 130 KB；三块拆分待日志积累 |
| `done/2026-12-12-compaction-card-todo.md` | 上下文压缩气泡对齐 ChatACP：独立橙色卡片、不进入折叠，摘要读会话目录 checkpoint | `shot compaction -Full` 7/7、`md-cards` 5/5、`fold` 35/35；`dotnet test` 全量通过；Reviewer PASS |
| `done/2026-12-12-worker-fold-and-json-render-todo.md` | Worker 面板折叠与主 Chat 同步；输出 JSON 走 YAML 卡，表格铺满 | 真实宿主取证见正文 §6 |
| `done/2026-12-12-markdown-table-fill-width-todo.md` | Markdown 表格铺满 Chat 宽度（方案 A，去掉 `HorizontalAlignment="Left"`） | `md-cards` 5/5：chat cards=2 tables=1 filled=1 host=366/table=366 |
| `done/2026-12-11-coax-ui-remote-surface.md` | UI 远程操作面：宿主桥 `ui.*` 六动作、`click` 兼容层与覆盖率探针 | `ui-surface` 20/20、`a11y` 2/2（2026-12-12） |
| `done/2026-12-11-chatacp-latest-parity-batch.md` | ChatACP 最新功能对齐：T1 自动化 `trigger: turn` 与 Primary 输出三路输入 + 飞书卡片、T2 `memory_search`、T3 `session_export`、T4 退役 `chatacp-wci` 注入 | build 0/0；server 628 / desktop 188 全绿；Spike r1 28/28、r2 36 项 PASS；端到端 `tools/list` 与飞书送达未验证（§10.3） |
| `done/2026-12-10-coax-refactor-plan.md` | MVVM 边界收口 + Orca 形态借鉴的合并重构总纲：C1–C6 判定、目标架构、D1–D5 / PF1–PF4 / F1–F8 / A1–A6 清单、相互影响矩阵、Phase 0–6 统一路线 | 已完成：Phase 0–6 全部落地，23/23 编号收口，证据见该文档 §10；合并自两篇 deprecated 文稿 |
| `done/2026-12-10-goal-chatacp-parity.md` | Goal 开关与浮层对齐 ChatACP：气泡整框变紫 / 取消转灰、目标键常亮，浮层新增真实 Goal 分区，工具提示换成可读的主题浮层底 | 四态回读与浮层 / 胶囊截图；工具提示资源对比 9.59:1；悬浮目视待 `-Live` |
| `done/2026-12-10-chip-corner-radius.md` | 空态建议 chip 与「新建 Worker」的圆角由胶囊收成 12px（略方，参考 ChatACP） | 三处 `CornerRadius` 改 `CoaxRadiusMd`；Mock 120 PNG、style dump r=12、像素拟合 r≈12；未做 `-Live` |
| `done/2026-12-10-semi-avalonia-migration.md` | 主题层切到 Semi.Avalonia：SukiUI 与 Fluent 清零，NativeAOT 无告警 | AOT 四份产物 exit 0 / 0 warning；依赖只剩 `Semi.Avalonia` + `Irihi.Avalonia.Shared`；Mock 124 PNG、fold 全量 35/35；未做 `-Live`；round-02 用送审源码重发 AOT（exe 02:35:57、两份日志 0 warning） |
| `done/2026-12-10-transcript-scroll-up-pullback-r3.md` | 上翻被拽回第三轮：慢滚判据改为逐格匹配共同可见行，补布置锚定补偿的三处根因 | 旧产物重放 `worstReverse=553 @6→7 ⇒ ok=False`；慢滚 `reverseWorst=4.0 gaps=0 ok=True`；快速回放到顶 `held=True`；fold 全量 35/35 |
| `done/2026-12-10-transcript-scroll-up-pullback-r2.md` | 上翻被拽回第二轮：夹回还原不再被自己写的留白上界截断 | 慢速断言只保留正向漂移，已被审查证明放过 553 px 逆向位移；判据与最终取证见 r3 |
| `done/2026-12-09-probe-feedback-loop.md` | 探针反馈环提速：快探针开关 / 统一入口 / headless 布局断言 | P0-1 / P0-2 / P1-4 / P1-5 已落地归档；剩余 P0-3 与 40 s 目标已按规则丢弃，见 `deprecated/2026-12-10-probe-headless-assertions.md` |
| `done/2026-12-09-perf-scenes-triage.md` | perf 场景实测与体验问题清单：已修项证据 + 未修项的复现路径与不修理由 | `multi-session` 部分修（fmax 269→215，根因指向布局重建）；`settings-scroll` / `code-block` / `font-switch` 暂缓（理由见 §4）；严重项「载入后发送挂起」「思考结束回滚」已修 |
| `done/2026-12-09-history-fold-retention-chatacp-parity.md` | 会话流折叠对标 ChatACP：最近 3 个用户回合 + 至少 400 条不折，展开后不回缩 | build / Fold 单测 137 / Spike 15 项 / 全量折叠探针 31/31；真机 `-Live` 目视待验（BACKLOG §3） |
| `done/2026-12-09-thought-end-scroll-drift.md` | 思考结束后内容逐轮上移：跟随 / 跳底落点改按「内容末尾」计算，还原窗口内的增长记账后交还留白 | 构建 0/0；改动后 fold 快档两次 31/31 与 30/31（另一红为既有 `anchor.following` 时序项）；视觉待用户实测 |
| `done/2026-12-09-transcript-scroll-up-pullback.md` | 会话流上翻被自动滚回：浏览态禁止自动写入越过用户最后位置，大收缩还原不截断、不以新底部兑现 | 真实会话回放 A/B：修复前 pullbacks=21、修复后 0；快档 4/4、全量 fold 35/35、build 0/0 |
| `done/2026-12-11-chat-max-width-parity.md` | 会话列宽对标 dsh 安装版：正文列封顶 920、输入卡封顶 952 | 见该文档 §3 实测与 diff |
| `done/2026-12-09-chat-column-centered.md` | 右栏关闭时 Chat 内容列居中：会话流 / 粘性提示 / 变更条与输入卡同宽（当时 877 封顶）同中线 | 1440 宽右栏关闭实测列宽 877、左缘 420 与输入卡一致；整轮 120 PNG / `err.txt` 0 字节 |
| `done/2026-12-09-thought-end-scroll-jank.md` | 思考结束不再让会话流回滚：折叠三态保持原样，贴底收缩时补等量底部留白锚住视口，增长时回吐 | `thought.end` before/after 行顶与 offset 全等；`tool.click.collapse` / `scrollIntoView` 全绿；`follow.smooth` 8–9 个中间值 |
| `done/2026-12-08-three-stack-memory-benchmark.md` | 三栈内存 / 性能对比基准设计（Avalonia 原生 / Electron / Avalonia + WebView2） | 三套样例已实现并实测，六格矩阵与 A 链见 §8；COAX 内部 C 链 / DSH 未复测 |
| `done/2026-12-08-coax-transcript-grok-source.md` | 会话历史改读 Grok 档案（B+）：移除 `SessionJournal`，载入 / 「显示更早」都走 `updates.jsonl` | `Coax.Spike transcript` + 201.9 MB 会话 mock 翻页取证 |
| `done/2026-12-07-transcript-scroll-stability.md` | 会话流滚动稳定：点击折叠 / 滚轮 / 拖动不跳 | 局部重整、锚点与逐行高度面板已落地；mock 探针全绿，`-Live` 待验收 |
| `done/2026-09-02-worker-server-dotnet-vue.md` | Worker Server v3 设计 | 面板与 ASP.NET 宿主部分已移除，`server/ChatACP.WorkerServer.Core` 仍在 |
| `done/2026-09-02-worker-server-handoff.md` | 上述设计的实施交接 | 面板部分已废弃 |
| `done/2026-10-14-nx-to-coax-ui-map.md` | ChatACP `nx-` 选择器 → Coax 控件映射 | 参考：UI 回归逐条回查 |
| `done/2026-10-20-chat-acp-parity.md` | ChatACP 0.24.6 功能面对照基线 | 18 命令 / 88 消息 / 36 配置项 |
| `done/2026-10-20-coax-desktop-round2-plan.md` | 第二轮五需求分阶段计划 | 各批次已验收 |
| `done/2026-10-20-common-features-cindy-zcode-dsh.md` | cindy / zcode / dsh 共有功能清单 | 证据制 |
| `done/2026-11-14-coax-open-issues-and-startup.md` | 待修问题清单与启动时间实测 | 除 §3 P3 明确豁免外已实现 |
| `done/2026-11-14-coax-workspaces-agents-panels-parity.md` | 多工作区 / agent / 会话历史 / 面板对标 | 取代前一篇 §5.7 的零散结论 |
| `done/2026-11-19-coax-architecture-and-maturity-review.md` | 架构与成熟度静态审查 | 审查报告，不等同实施验收 |
| `done/2026-11-19-coax-defect-audit-and-fixes.md` | 缺陷审查与修复记录 | B 段已实施；A 段后续覆盖情况未逐条复核 |
| `done/2026-11-20-chatacp-latest-commits-parity.md` | ChatACP 20 笔提交功能对照 | 被 11-24 round2 收口 |
| `done/2026-11-20-coax-agent-terminal-visibility.md` | agent 终端可见性与可控性设计 | 参考：`Coax.Spike` 场景引用 |
| `done/2026-11-24-chatacp-commit-inventory.md` | ChatACP 提交清单 | 取数 2026-12-01，HEAD `02541bb` |
| `done/2026-11-24-chatacp-latest-commits-parity-round2.md` | 成熟度核查、缺口合并与缺陷修复 | 未验证项见其 §10 |
| `done/2026-11-24-coax-parity-defect-audit.md` | 编排 / leader 四层闭环只读审计 | 缺陷由 round2 结清 |
| `done/2026-11-24-nativeaot-compat-audit.md` | NativeAOT 兼容性静态审计 | |
| `done/2026-11-24-nativeaot-migration-and-comparison.md` | NativeAOT 全量迁移与 IL / AOT 四维对比 | |
| `done/2026-11-26-coax-defect-audit-r26.md` | 九条需求收口 + 额外问题核查 | 真实壁纸帧耗待取证 |
| `done/2026-11-27-coax-ui-refactor.md` | 启动骨架、会话流选区、终端控件定稿 | 参考：§6.12 后续期已转 BACKLOG |
| `done/2026-11-30-build-warning-cleanup.md` | 构建告警清零 | `build.ps1 -Dev -Force` 与 server 重建 0 warning |
| `done/2026-11-30-scm-list-tree-menu.md` | SCM 卡死修复、List + Tree、Git 菜单 | 远端 / 凭据分支未验证 |
| `done/2026-12-03-automation-quickopen.md` | 自动化任务顶层页 + Ctrl+P 快速打开 | OS 指针命中未验证 |
| `done/2026-12-03-file-panel-menus-reveal.md` | 文件面板页签菜单、全量目录、选中与自动定位 | 拖拽排序 / 分屏 / Pin 未做 |
| `done/2026-12-03-memory.md` | 内存口径复核（专用工作集） | 参考：源码注释引用，round-05 已整改 |
| `done/2026-12-08-coax-memory-vs-dsh-zcode.md` | 内存架构对照 dsh 桌面版 / ZCode：进程边界、真相归属、缓冲预算 | 参考：7 条问题 + 8 条建议；证据见 `docs/evidence/2026-12-08-memory`；ZCode 未采样、真机 GPU 与 WARP 对照未验证 |
| `done/2026-12-08-coax-memory-round2.md` | 内存整改落地：子模块解耦、档案落盘、异步回读与回压 | 参考：`SessionMemoryBudget` 单一常量源；archive / journal / host Spike 与 588 例单测 |
| `done/2026-12-08-coax-p1-p7-review-and-jank.md` | P1–P7 复核 + 架构级卡顿（六条通路）+ §7 以 AOT 为终态的取舍 | 参考：3 解决 / 3 部分 / 1 未动，12 条建议；异步=接线、解耦=有条件再做、不引入 R2R；AOT 只解 JIT 与启动、不解 GC 与内存；证据见 `docs/evidence/2026-12-08-jank`；AOT 22 场景与真实 agent 双通道已实测，真机 GPU 与 AOT 170 s GC 曲线未验证；§8 为 round-02 逐条响应 |
| `done/2026-12-04-file-refs-grok-tool-results-turn-history.md` | 正文文件引用、Grok 工具结果与工作区回合快照 | 需求 1 / 2 与 base→end 回合快照均已落地；`TurnHistoryServiceTests` 覆盖；真机取证见 BACKLOG §3 |
| `done/2026-12-04-user-message-goal-toggle-parity.md` | 用户消息 Goal 开关对标 ChatACP d250131 | 2026-12-07 实现；未验证项见正文 §8.3 |
| `done/2026-12-04-grok-build-fold-expand-parity.md` | Grok Build 折叠 / 展开对标（P0–P2） | 实现状态与未验证项见 §11；预览 / 展开视觉待目视 |
| `done/2026-12-07-history-window-chatacp-parity.md` | 会话流历史窗口对齐 ChatACP（400 行 + 3 回合保护 + 固定步长） | 内存与 mock 回放见 §3；工具密集会话未量测 |
| `done/2026-12-07-fold-collapse-chronological-order.md` | 折叠态会话流时序：思考随工具组折叠，展开恢复「工具 → 思考 → 工具」 | fold-thought-group-loop 终审 PASS；探针报告落盘时机与剪贴板项为遗留 P2 |
| `done/2026-12-07-transcript-scroll-anchor.md` | 点击/滚轮锚定：关闭焦点 BringIntoView，三态只认输入与真实末行 | 真实宿主 A/B 见 §4；OS 级物理滚轮未验证 |
| `done/2026-12-07-edit-collapse-run-merge-spacing.md` | Edit 默认收起、Run 并入 run、工具行 3px 行距 | mock 几何与 OCR 见 §3；改动前截图未留存 |
| `done/2026-12-07-transcript-hidden-row-blank.md` | 会话流隐藏行残留 12px 行距 | 已实施：行距跟随行本身；真实会话布局树 27px 见 §3.4 |
| `done/2026-12-07-transcript-spacing-click-model.md` | 会话流行距、点击跳转与切工作区模型名 | 三项根因已落地；行距 / 跳转为 mock 隐藏桌面取证，模型名走工作区往返探针 |
| `done/2026-12-07-history-archive-reveal.md` | 历史档案与「显示更早」跨数据层 | 三页翻页 + 面板重建见 §3；手动回顶后 extent 仍虚高 |
| `done/2026-12-07-review-round01-scroll-cards.md` | 会话流滚动复核整改：自动卡片不拽底、末行底边判到底 | 真实宿主读数见 §3；点击指针链 / OS 级滚轮未验证 |
| `done/2026-12-07-parallel-dev-workspace.md` | 并行开发工作区：`dev2` worktree、构建/实例/取证隔离与合并流程 | `dev2` 构建 0 错误；双实例长时间并发未验证 |
| `done/parity-gap-backlog.md` | 历史可判定台账 | 71 项 `[x]`、0 项 `[ ]`、4 项 `not-planned`，已关闭 |
| `done/2026-12-15-chatacp-batch-worker-agent-digest.md` | 三件 ChatACP 对齐：worker 面板粘贴发图（`d91a12a`）、cron `runAgent` / `agentPrompt` + 回答段 `agentFinalText`（`54a7c14` / `d91a12a`）、压缩日志合并进 `store.md`（`compactionDigest.ts`） | 29 例单测（含本地 `HttpListener` 桩的端到端合并）；全量 398 例；面板附图仅静态取证 |
| `done/2026-12-15-context-window-denominator.md` | 上下文用量分母三级口径：agent 上报的 `x.ai/session/info` → 模型元数据 `contextWindows` / `totalContextTokens` → 缺省 250,000；此前分母写死 250,000，换到 512k / 2M 档后百分比失真 | `ContextWindowTests` 6 例；探针 `58-context-window.probe.txt` ok=True（上报 635k 胜过模型 2M） |
| `done/2026-12-15-computer-use-bridge.md` | 计算机操作（Computer Use）：COAX **复用 dsh 桌面版自带的 `cua-mcp` stdio MCP server**（`cua_get_api_reference` / `cua_run_code` / `cua_reset` + 随包的原生助手 `dsh-cua-windows.exe`），不实现第二套输入 / 截图 / AX 栈 | 真实 stdio 握手 `dsh_cua 0.3.0-rc.2`，三工具与 16.7 KB API 参考实测；`DshComputerUseTests` 8 例；探针 `43-computer-use.probe.txt`；真机点击类验收见该文 §6 |
| `done/2026-12-14-dsh-0.3.0-parity.md` | dsh 0.3.0 发布说明对齐：输入区（本会话 ↑ 召回 / 光标处插引用 / 提问答案回灌）、会话面板（归档全会话 / 已读未读 / 复制 ID / 收起态角标与停止）、Markdown（`$` 金额、未闭合 `$$`、宽表内横向滚动、目录链接）、文件预览（一键复制 / 加到对话 / 压缩记忆右栏预览 / 发送前缩图）、模糊搜索（`cpt`→`/compact`） | 新增 7 个测试类，`dotnet test` 353 通过；`shots-accept` EXIT 0 / 120 PNG / err 0 B，`39b` 焦点断言 OK；未采纳项与遗留见该文 §7 / §8 |

## 4. 废弃（21）

| 文件 | 废弃原因 |
|---|---|
| `deprecated/2026-12-18-cross-domain-architecture-review.md` | 只优化已有功能的 B0–B4 路线图已全部实施（2026-12-21），文档归档为废弃留档；实施记录见 `docs/design/README.md` §3 与 `BACKLOG.md` §2.18 |
| `deprecated/2026-12-12-perf-cpu-memory-vs-dsh-todo.md` | 被内存架构文档取代：P1-4 诊断导出落地，P0-3 / P1-2 / P1-5 并入内存文档；P0-4 证据缺口入 BACKLOG §3；字体 / 后端 / A-B 不做 |
| `deprecated/2026-12-14-coax-superagent-implementation.md` | 多 Ticket / Router / Worker / Watchdog 的 Super-agent 方案；2026-12-15 被单一全局会话方案取代，§10.2 / §10.5 的 MAF 与模型层实测继续有效 |
| `deprecated/2026-12-10-probe-headless-assertions.md` | 探针 P0-3 / 40 s 预算长期未开工；P0-3 的 in-process headless 路线未纳入现行快档 + 真实宿主探针，2026-12-12 按归档规则丢弃 |
| `deprecated/2026-12-10-coax-mvvm-improvement.md` | MVVM 现状与改进方案；已合并进 `done/2026-12-10-coax-refactor-plan.md`，正文留作证据底稿 |
| `deprecated/2026-12-10-orca-gui-reference-todo.md` | Orca GUI 参考 TODO；已合并进同一重构总纲，正文留作证据底稿 |
| `deprecated/2026-12-08-history-banner-phantom-count.md` | 「显示更早」横幅条数虚高；`SessionJournal` 删除后该路径不复存在 |
| `deprecated/2026-09-02-coax-usability-gap.md` | 旧 Vue 面板易用性分析与改进规格；面板已删除 |
| `deprecated/2026-09-03-maturity-round2-gap.md` | Vue 面板 Round-2 差距与修复；面板已删除 |
| `deprecated/2026-09-03-maturity-round3-gap.md` | Vue 面板 Round-3 shipped checklist；面板已删除 |
| `deprecated/2026-09-03-ui-maturity-pass.md` | Vue 面板成熟度终审 pass；面板已删除 |
| `deprecated/2026-09-04-maturity-round4-gap.md` | Vue 面板 Round-4 shipped checklist；面板已删除 |
| `deprecated/2026-09-04-routine-round3-plan.md` | Vue 面板 Round-3 实施计划；面板已删除 |
| `deprecated/2026-09-05-maturity-round5-gap.md` | Vue 面板 Round-5 首工作区旅程；面板已删除 |
| `deprecated/2026-09-05-optimization-review.md` | Vue 面板全面优化清单；面板已删除 |
| `deprecated/2026-09-07-maturity-round7-gap.md` | Vue 面板 Round-7 差距；面板已删除 |
| `deprecated/2026-09-08-maturity-round8-gap.md` | Vue 面板 Round-8 差距；面板已删除 |
| `deprecated/2026-10-13-chatacp-desktop-avalonia-shell-plan.md` | 「Avalonia 壳 + 原版扩展包」路线未采用 |
| `deprecated/2026-10-13-grok-build-desktop-avalonia-plan.md` | 完整独立方案被实际实现与 11-27 定稿取代 |
| `deprecated/2026-10-13-standalone-avalonia-full-rebuild-plan.md` | 独立重建方案被实际实现取代 |
| `deprecated/2026-12-09-sukiui-theme-switch.md` | SukiUI 主题切换工作单；主题层已切到 Semi.Avalonia，路线被取代 |

Vue 面板与 ASP.NET 宿主在提交 `8947029` 移除，上述 10 篇仅作历史对照。

## 5. 新增与移动规则

1. 文件名 `YYYY-MM-DD-<主题>.md`；标题下第一段写 `> 状态：…`（设计 / 实施中 / 已完成 / 废弃）。
2. 新文档先放 `todo/`；代码落地并验收后移入 `done/`；目标代码删除或路线被取代后移入 `deprecated/`；长期未开工的 todo（超过一个迭代周期）按 2026-12-12 归档规则移入 `deprecated/` 并写明原因。
3. 移动时同步更新本索引与 `BACKLOG.md` 的路径，并检查源码注释中的引用。
4. 需要继续跟踪的项写入 `BACKLOG.md`，设计文档只保留结论与证据。
