# COAX 全面优化与改进清单（2026-09-05）

> **处置进度（2026-09-06 Round-10 · lucide 图标落地）**：
> - ✅ **修复图标从未渲染的 bug**：Round-7 的内联 SVG 是裸 `<g>` 片段（无 `<svg>` 包裹），`.tool-icon` 高度恒 0——此前"80 个图标在 DOM"只存在于探针，用户看到的行头没有任何图标。
> - ✅ **接入 `@lucide/vue`**（ChatACP 新版 UI 同款 lucide 集，官方维护包；`lucide-vue-next` 已弃用）：新增 `ToolIcon.vue`（kind→组件映射：read BookOpen / list FolderOpen / search Search / fetch Globe / execute Terminal / write·edit FilePen / think Brain / subagent Bot / 默认 Wrench，13px stroke 1.9）；状态图标 CircleCheck / CircleX / LoaderCircle（0.9s 旋转）/ CircleMinus；chevron ChevronRight 11px；批组 Layers；thought 行头补 Brain。`util/toolIcons.ts` 精简为状态词汇映射。
> - 实证：浏览器探针 `.tool-icon svg` 真实渲染（lucide-layers 13×13、状态/箭头 svg 在位）；真实 grok 会话截图——批组橙层叠 / edit 琥珀笔 / search 紫镜 / execute 绿终端 / Think 蓝脑，与 ChatACP 图标语言一致。vue-tsc 0 错、vitest 5/5、构建通过。

> **处置进度（2026-09-06 Round-9 · 工具「点击展开内容」完整复刻）**：
> - ✅ **服务端结构化详情构建器**（`Workers/ToolDetailSections.cs`，ChatACP `toolUi.ts buildToolDetailSections/peelRawOutput` 移植）：rawInput → Input 段 **key-value 字段行**（解包信封/丢 null/去 variant）；locations → Locations；content[] → Content 文本段与 Diff 段（path 字段 + before/after 体）；rawOutput 人类优先剥离（returnDisplay 优先、llmContent 降级、FileContent → Content(path/lines 字段+体)、ListDir → Listing、EditsApplied → Edits、stdout/stderr/exitCode/command/cwd → Terminal 字段+体、prompt 面重复键丢弃、残余浅字段 → Details）。Body 100k / 字段 32k 截断、ANSI 剥离、内容去重（bodiesRoughlyEqual）。
> - ✅ **跨 update 合并**：rawInput 只随首个 tool_call 到达，后续 tool_call_update 重建 sections 时保留已捕获的 Input 段（否则展开只剩 Diff/Content）。
> - ✅ **前端展开渲染**（`WorkerMessageDetailSection.fields`）：`.detail-field` 网格行（key 22% 弱化 10.5px / val 前景 0.95，mono 档等宽）+ 正文 DetailPre 一键复制（✓ 1.2s 反馈）；agent 自带 fields 时透传。
> - ✅ `--wcs-font-mono` token 落定义（ChatACP messages.css --font-mono 同源栈）。
> - 实证：`dotnet test` 363/363、vue-tsc 0 错、vitest 5/5、构建通过；echo `__tool2`（rawInput+content-diff+FileContent）端到端截图：INPUT（target_file/offset/limit 字段行，variant 已去）+ DIFF·APP.VUE（path 字段 + before/after + 复制键）+ CONTENT（path/lines 字段 + 体 + 复制键）——与 ChatACP 展开形态一致。

> **处置进度（2026-09-06 Round-8 · 工具卡完整复刻 + markdown 颜色对标）**：
> - ✅ **工具条目完整复刻 ChatACP 卡片形态**（messages.css `.tool-row` 逐值移植，非仅图标）：
>   - 卡体 `fg 8%` 边 / `fg 3.5%` 底 / 6px 圆角；summary `5px 8px / min-height 28 / 12px`；is-open 边框加深。
>   - 结构 = `[kind 图标] [label] [chevron] [状态图标锚右]`：去掉 COAX 原 kind 文字徽章与 path 芯片（ChatACP 形态），path 进 tooltip；label `flex 0 1 auto` + tabular-nums + 0.92。
>   - 图标状态色：running 蓝 + 1.4s 脉冲（read/list 蓝、search/fetch 紫、edit/write 琥珀、execute 绿的 running kind-tint）/ completed 绿 / failed 红。
>   - 状态 = ChatACP ToolStatus 图标（✓ 圈 / ✗ 圈 / 旋转弧 0.9s / 取消圈），`margin-left:auto` 锚右，未知状态回退文字；单动作行无 chevron、hover 虚线下划线；chevron 10px 0.4→0.7 is-open 旋转 90°，无详情 0.2。
>   - 详情体：`fg 7%` 分隔 + `fg 4%` 底 + 外层单滚动 `min(72vh,720px)`；sec 卡（`fg 9%` 边 / 6px 圆角 / sticky 大写标签 + input 蓝·output 绿·content 绿底·diff 蓝·terminal 琥珀·locations 紫）+ mono 11px 体（diff 段蓝色 4% 底 + COAX 增强的逐行 add/del 染色）。
>   - 批组 = `.tool-row--batch`：600 摘要 + 内嵌单行去边框 / 发丝分隔 / 22px 缩进，保留各自展开；聚合状态图标同 ToolStatus。
> - ✅ **markdown 元素颜色对标 ChatACP**（`.wcs-md` 段重写）：标题 600 + 字距 -0.02em + h2 下缘线（fg 14%）；行内码 fg 12% 半透明底（原实色 code-bg）；链接改 `--wcs-alias-link`（#3794ff）；表格细边 fg 12~16% + th fg 10% 600 0.88em + 首末行/列去边；**hljs token 换 VS Dark+ 色板**（keyword #569cd6 / string #ce9178 / number #b5cea8 / title #dcdcaa / type #4ec9b0 / variable #9cdcfe / comment #6a9955 斜体，light 用 GitHub Light 变体）。
> - 实证：vue-tsc 0 错、vitest 5/5、构建通过；浏览器计算值探针——链接 rgb(55,148,255)、keyword rgb(86,156,214)、string rgb(206,145,120)、th/inline-code fg 半透明全部命中；真实 grok 会话截图批组展开 + INPUT sec 卡形态与 ChatACP 一致。

> **处置进度（2026-09-06 Round-7 · 用户三项对标要求）**：
> - ✅ **工具条目图标对标 ChatACP**（Transcript TOOL_KIND_ICON 语义同款）：read→书 / list→文件夹 / search→放大镜 / fetch→地球 / execute→终端 / write·edit→文件笔 / think→脑 / subagent→机器人 / 默认→扳手；批组=层叠（Layers）。单行与批组行头均为图标优先（`util/toolIcons.ts` 内联 SVG），kind 语义色着色，running 呼吸脉冲（reduced-motion 降级），替代原 6px 状态点/扫光槽（状态语义由右侧状态文字 + kind 色缘承载）。
> - ✅ **日志升级为独立大页「运行轨迹」**（对标 dsh web 轨迹页；dsh web 资产本机无 vendor，按其文档化设计语言实现）：`LogsView.vue` 全主区页面 = 顶栏（标题+计数+错误/警告小计+导出/清空/关闭）+ 工具行（级别 chips / 搜索 / 自动滚动开关）+ 密集 mono 轨迹行（HH:mm:ss.mmm 毫秒时间戳 + INFO/WARN/ERR 级别 pill + 正文，err 行浅红底左缘，行级 hover 复制）+ 吸底跟随/回底 FAB/新行计数。侧栏「日志」按钮与命令面板均路由大页（`mainView='logs'`），Esc 关闭；LogsPanel 弹层移除只留图标组；缓冲 200→2000。
> - ✅ **轨迹内容投影**：server `log` 帧之外，把 SSE 生命周期事件写入轨迹——连接状态迁移（已连接/重连中）、Worker 就绪/移除、Worker 状态迁移（启动中/空闲/运行中/出错，仅真实变化防刷屏）。此前轨迹页因 server 日志稀疏近乎恒空，投影后成为可用的事件回溯面。
> - ✅ **输出/思考颜色对标 ChatACP**：新增 `--wcs-static/alias-link`（dark #3794ff = ChatACP textLink-foreground；light #006ab1）；Think 标签/流式计时由 Cindy 橙改为链接蓝，thought 行加 ChatACP 签名「3px 链接蓝左缘 + 右圆角」，展开体左缘改蓝色 40% 混合；assistant 正文维持前景色（= ChatACP .msg.assistant 语义）。
> - 实证：vue-tsc 0 错误、vitest 5/5、构建通过；浏览器验证——真实 grok 会话 80 单行 + 23 批组图标在 DOM 且着色正确、Think 色计算值 rgb(55,148,255)、轨迹页投影行（17:57:00.333 INFO 连接 → 已连接）。

> **处置进度（2026-09-06 Round-6 · ChatACP 逐元素 UI 对标）**：
> - ✅ **FE-14**：`containsMath` 收紧（裸 `$…$` 要求定界符内侧非空白，"价格 $5 与 $10" 不再触发 MathJax）。
> - ✅ **斜杠命令全链路（ChatACP composer palette 对齐）**：服务端捕获 `session/update: available_commands_update`（`WorkerService.Records.HandleAvailableCommands`）→ `WorkerListItem/WorkerUiEntry.AvailableCommands` 随快照下发 → Composer 内联命令面板（名称/描述子串过滤、↑↓ 钳制、Enter/Tab 应用为 "/name "、Esc 关闭；无 agent 命令时空草稿 "/" 仍回退全局面板）。echo-agent 增 `__commands` 指令供 e2e；回归测试 `BuildState_SurfacesAvailableCommands_FromUpdate`。
> - ✅ **回合结束 streaming 悬挂（走查实测发现）**：正常完成的回合从不推整表帧，tail 流式覆盖永不清理 → 最后一回合的行永远 streaming（think 计时器狂奔、复制按钮缺失）。修复：Run.G finally 补 `PushSessionMessages`；客户端 `worker/status` busy→idle 时兜底 `resetTail()`。
> - ✅ **worker/changed 帧补 Sessions**：活新建/懒建会话的 worker 不必等下一次全量快照即可显示会话 tab（`ToListItem` 锁内构建 `Sessions`）。
> - ✅ **会话自动标题剥离 duty 注入头**（Run.G）：Tab 标题不再显示 "[ChatACP Worker · …"。
> - ✅ **duty 注入折叠**（MessageRow dutyFold）：user 气泡只显用户正文，注入头收进「职责注入 prompt」details 卡；编辑重放预填剥离注入头（防二次拼接）。
> - ✅ **Plan 卡对齐 ChatACP PlanRow**：`- [ ]/[~]/[x]` 与 COAX 原生 `[plan]/[in_progress]/[completed]` 双词汇表解析 → todo/doing/done 三态 checkbox 清单 + done/total 计数徽章。
> - ✅ **Thought "Think · Xs" 冻结时长**：流式台账（watchEffect 登记，历史重放不伪造）；折叠预览改取最新输出（末行，280 封顶）。
> - ✅ **error 行重试**：回填上一条 user 消息到 composer（不自动发送，同建议 chip）。
> - ✅ **超长消息 120k 截断提示**（legacy MAX_RENDER_CHARS 语义；完整文本保留可复制/导出）。
> - ✅ **批组动词聚合**（ToolGroupRow）：查看 N 个文件 / 执行 N 条命令（ChatACP batchLabel 对齐），保留 "· N 失败" 尾注。
> - ✅ **Composer IME 守卫前置**（整 keydown，候选词 ↑↓ 不再被历史导航劫持）；**附件部分跳过**（超限/超大的那张跳过，其余照常附加）。
> - ✅ **workflow.run 支持notifyPrimary** + WorkflowView「注入 Primary」checkbox（ChatACP Run 对齐）。
> - ✅ **HistoryPopover ↑↓ 键盘导航**（ChatACP historyKeyNav 对齐）；**FE-07 已确认修复**（per-worker flush timer）；NewHub 问候句点改品牌点缀色 + 动态工作区名。
> - 实证：`dotnet test` 363/363（含新增 1 条快照回归；AgentsConfigTests.CasConflict 在并行负载下偶发、单跑稳定——既有 flake，待 BE-19 一并处理）；vue-tsc 0 错误、vitest 5/5、构建通过；浏览器端到端验证：echo `__commands` → 斜杠面板、`__plan` → 三态清单、`__thought 8000` → 流式计时 + "Think · 8s" 冻结、duty 折叠、tab 实时出现、回合结束 streaming 清除。
> - 仍未做（记录在案）：workflow「导出脚本」（服务端无下载端点）；HistoryList 逐条 resume/delete（服务端 session/list 无 numMessages 元数据）；转录虚拟化（FE-12）。

> **处置进度（2026-09-05 同日更新）**：
> - ✅ **全部 12 条 P0 已完成**（BE-01..09、HT-01/02、FE-01），含新增回归测试 24 个（Rhai 8 + 鉴权 8 + 终端转义 8）；`dotnet test` 362/362 通过，vitest 5/5 通过。HT-04（恒时比较）随 HT-01 一并修复。
> - ✅ **配置共享已核对并补齐热同步**：agents.json / auto-continue.json / workflows / theme-packs 均与 ChatACP 同路径共用（`~/.chatacp/`）；agents.json 本就每次调用现读（maxWorkers/dirtyFilePolicy 等即改即生效）。本次补上：agents.json 外部变更 → SSE `config/changed` → 面板 theme 视觉参数/包名跟随热同步；`?access_token` 面板选择仍 localStorage 优先（主题包名称不共享）。**附带修复 FE-02**（SSE 白名单缺 plan/notification 具名帧）。
> - ✅ **UI 暗色板对齐 ChatACP**：tokens.css dark 色板切换为 ChatACP panel.css `--cp-*` 同源值（bg #1a1b1e / card #25262b / line #373a40 / fg #e9ecef / accent #228be6 / 状态四色），CTA 改 accent 实心、user 气泡 accent 染色 + 45% 边、滚动条 10px/前景 22%、输入焦点环、按钮按压缩放、转录顶部径向洗光、tabular-nums。
> - ✅ MC-03：误生成的根 `package-lock.json` 已删除。
> - 未完成项见下文各 P1/P2（M3 工程化 / M4 重构 / M5 性能）。

日期：2026-09-05。范围：全仓库（`server/ChatACP.WorkerServer.Core`、宿主与 API、`server/web`、`server/thirdparty/mcp`、脚本 / 测试 / 文档 / 仓库卫生）。
方法：4 路并行深度评审（后端核心 / 宿主层 / 前端 / MCP 与卫生）+ 构建测试实证，共 **134 条**去重后的改进项。
定位：Round2–Round5 gap 文档聚焦 UX 对标；本文是**工程全维度**清单（安全 / 正确性 / 并发 / 架构 / 性能 / 测试 / 工程化）。每条含位置与建议，ID 前缀：`BE`=后端核心、`HT`=宿主与 API、`FE`=前端、`MC`=MCP 脚本、`EN`=工程化与文档。

---

## 0. TL;DR — 12 条 P0（上线前必修）

| ID | 领域 | 问题 | 位置 |
|----|------|------|------|
| FE-01 | 前端 | 工具详情 v-html 回退分支未转义 → 存储型 XSS | `MessageRow.vue:387` |
| HT-01 | 宿主 | caller 角色信任客户端请求头且缺省 primary → worker 派生 token 可提权 | `ToolEndpoint.cs:34-48` |
| HT-02 | 宿主 | `/api/*` 放行 worker 派生 token 且 60+ 方法零角色检查（fs.list_dir / shutdown / workspaces.register 可被 agent 直调） | `ToolEndpoint.cs:92-102` + `ApiDispatcher.cs:39-51` |
| BE-01 | 后端 | Rhai `str.pad`/`arr.pad` 无上限 → 模型可内联脚本触发 OOM | `Rhai/Stdlib.cs:186-191,269-275` |
| BE-02 | 后端 | Rhai `push` 自引用 + DeepClone/ToStr 无环检测 → 不可捕获的 StackOverflow，进程崩溃 | `Stdlib.cs:213-215` + `Value.cs:146-172` |
| BE-03 | 后端 | Rhai 解析/求值无递归深度守卫 → 深嵌套脚本栈溢出崩溃 | `Rhai/Parser.cs:457-554` + `Interp.cs:558-706` |
| BE-04 | 后端 | 终端反向调用 command+args 空格拼接 → 参数错位 / shell 注入 | `TerminalManager.cs:226-231` |
| BE-05 | 后端 | git diff 超时不杀进程且对活进程读 ExitCode → git 进程泄漏 + 异常 | `WorkerService.Tool.cs:729-737` |
| BE-06 | 后端 | AcpClient 超时注册竞态 → 请求永不超时 + CTS 泄漏 | `AcpClient.cs:135-149,165` |
| BE-07 | 后端 | 完成通知双发竞态（两段加锁拆开） | `WorkerService.Notify.cs:97-100` |
| BE-08 | 后端 | NotifyInbox 长轮询 OnAvailable 清空整个队列只取一条 → 并发完成通知丢失 | `NotifyInbox.cs:137-143` |
| BE-09 | 后端 | builtin 编辑器重选无条件重置脚本 → 未落盘编辑丢失 | `WorkflowEngine.cs:459-466` |

---

## 1. 实证基线（当前状态）

| 项 | 结果 |
|----|------|
| `dotnet build` | ✅ 0 警告 0 错误（29s） |
| `dotnet test` | ✅ 338/338 通过（7s，30 个测试文件，仅覆盖 Core；宿主程序集结构性不可测） |
| `npm run build` | ✅ 成功；主 chunk 432KB（gzip 144KB），mermaid.core 653KB / tex-chtml 980KB 超 500KB 警告 |
| `vitest` | ⚠️ 仅 1 个 spec 文件、3 条用例（全仓唯一） |
| CI | ❌ 无任何 CI 配置（无 .github/workflows、azure-pipelines） |
| git 工作区 | 6 个未提交文件 + 未跟踪 `Core/Os/`、`Tests/Os/`（进行中的 fs.list_dir 功能，闭环完整）；根 `package-lock.json` 为误生成的空壳（应删除，见 MC-03） |

---

## 2. 后端核心 `ChatACP.WorkerServer.Core`（BE，42 条）

### 2.1 P0 — 崩溃 / 数据丢失 / 注入

| ID | 位置 | 问题 | 建议 |
|----|------|------|------|
| BE-01 | `Workflow/Rhai/Stdlib.cs:186-191, 269-275` | `str.pad(n)`、`arr.pad(n,val)` 循环无上限（`MaxStringLen`/`MaxArraySize` 只在 `DoPlus` 等处检查）；`run_workflow` 支持内联脚本，模型可触发 OOM/卡死 | pad 循环加 `MaxStringLen`/`MaxArraySize` 上限，越限抛 `RhaiRuntimeException` |
| BE-02 | `Stdlib.cs:213-215` + `Value.cs:146-172` | `push` 不 DeepClone，`let a=[]; a.push(a);` 自引用；DeepClone/ToStr/JsonEncode/RhaiEquals 无环检测 → `StackOverflowException`（.NET 不可捕获，全进程崩溃） | push/set/extract 存入前 DeepClone；或 DeepClone/ToStr 加深度 + 已访问引用 ID 集合断环 |
| BE-03 | `Rhai/Parser.cs:457-554` + `Interp.cs:558-706` | 解析与求值无递归深度上限（`MaxCallLevels=64` 只管 fn 调用）；深嵌套 `((((…` 或 `#{a:#{a:…` 栈溢出，deep validate 的 try/catch 也拦不住 | Parser 加 depth>N(如 256) → ParseException；EvalExpr/ExecStmt 传 depth 截断 |
| BE-04 | `Acp/TerminalManager.cs:226-231, 50-81` | `BuildShellCommandText` 把 command+args 空格拼接为 `-Command`/`/c` 单串：`["commit","-m","hello world"]` 参数错位；含 `;`/`|` 的参数升级为 shell 语法 | pwsh 改 base64 `-EncodedCommand` 或逐参 `'…'` 转义；cmd 逐参 `^` 转义；文档标注该反向方法按单串语义只接受 `args=[]` |
| BE-05 | `Workers/WorkerService.Tool.cs:729-737` | `WaitForExit(60_000)` 返回值被忽略：超时不 Kill 也不跳过，随后读 `ExitCode` 抛 `InvalidOperationException`，git 进程泄漏；`result["diff"]` 无上限 | 对照同文件 `RunTerminal`：超时 `Kill(entireProcessTree:true)` + 置 timed_out；diff 输出封顶 |
| BE-06 | `Acp/AcpClient.cs:135-149, 165` | 超时回调先 `_pending.Remove`，若在 CancelAfter 注册后、`_pending[...]=pending` 前触发 → 不 TrySetException，请求发出后**永无超时**（session/new 卡 60s+ 变永久挂起），TimeoutCts 泄漏 | 先把 pending 插入 `_pending` 再挂超时回调；回调 `removed==false` 时也 SettlePending |
| BE-07 | `Workers/WorkerService.Notify.cs:97-100` | `FireCompletionNotifyAsync` 两段加锁（读 pending → 出锁 → 置 null）：与 StopCoreAsync 路径并发时两边都读到非空 → 同一 completion 注入两次 | 合并为一次 `lock { pending = sess.PendingPrimaryNotify; sess.PendingPrimaryNotify = null; }` |
| BE-08 | `Workers/NotifyInbox.cs:137-143` | `OnAvailable` handler 里 `Poll(ws)` 清空整个队列却只 `FirstOrDefault()` 返回一条 → 等待期间到达的多个完成通知被丢弃 | handler 改 `TryPeek` 非破坏取一条，或整批 `TrySetResult` 到队列化 TCS；`Poll` 拆出非破坏性方法 |
| BE-09 | `Workflow/WorkflowEngine.cs:459-466` | `EnsureBuiltinEditor` 命中已有槽时无条件 `existing.Script = DefaultScripts.DefaultChainScript`；debounce 未 flush / 落盘失败 / RestoreLast 路径都会抹掉用户编辑 | 已存在槽仅在非 dirty 时刷新；dirty 保留 `existing.Script` |

### 2.2 P1 — 竞态 / 架构 / 有真实代价的性能

| ID | 位置 | 问题 | 建议 |
|----|------|------|------|
| BE-10 | `WorkflowEngine.cs:1229-1236` | run 被 Stop 置 `stopped` 后，interp 内部异常进 `catch (Exception)` 无条件改回 `error`，覆盖 stopped 终态 | catch 分支加终态守卫（仅本次 run 真实失败才置 error） |
| BE-11 | `WorkflowEngine.cs:1749-1768 vs 1454-1477, 2137-2161` | run 事件集合三把锁不一致（AddEvent 用 `_eventGate`，CloneRun 无锁枚举 Events/Steps，WriteRunReport 用 `_reportGate`）→ 枚举时 "Collection was modified" | Events/Steps 统一 `lock(run)` 或改 ImmutableList 快照交换，读者同锁取快照 |
| BE-12 | `WorkerService.Run.G.cs:58-59` vs `Run.H.cs:57` | `RunPromptAsync` 锁外 `CancelSource?.Dispose()`，Cancel 并发对已 Dispose CTS 调 Cancel → `ObjectDisposedException`（public API 直接 500） | CancelSource 生成/释放都进 `_stateLock`；Cancel 锁内取局部引用再 Cancel |
| BE-13 | `Run.E.cs:48-55` + `Run.G.cs:24-33` | busy 检查（锁内读）与 `Busy=true`（RunPromptAsync 锁内置）非原子 → 并发双 send 对同一 ACP session 发两个 prompt | check-and-set 合并进 RunPromptAsync 入口一把 `_stateLock`（busy 直接 throw WORKER_BUSY） |
| BE-14 | `WorkerService.Tool.cs:270-286` | workflow `AgentAsync` 找空闲 worker 遍历**全部工作区** → A 区 workflow 把步骤派给 B 区 worker（cwd/写管线根错区，产物落错工作区） | 增加 workspaceId 参数，只在同 workspace 池内找；跨区需求显式开关 |
| BE-15 | `Acp/AcpClient.cs:256-283` | stdout 行缓冲 `lineBuf` 无上限（单条无换行的异常输出可至 GB） | lineBuf 设上限（如 16MB），超限截断 + 告警 |
| BE-16 | `WorkerService.cs:573,612,639`、`Api.D.cs:127`、`Api.E.cs:21,33,48,64,100`、`Api.F.cs:157`、`WritePipeline.cs:93`、`WorkflowEngine.cs:598,1988` | 10+ 处 sync-over-async（`GetAwaiter().GetResult()`）；`ListSessions` 内部 `EnsureReadyAsync` 最坏阻塞 60s，HTTP 线程池占满风险 | 接口本来就是自有的，改 async；或统一 `Task.Run` 隔离；WritePipeline confirm 分支改 await |
| BE-17 | `WorkerService.cs:528-663` vs `Run.D.cs:16-82` | Create 与 CreateSlotAsync 近 60 行重复（slot 构造/上限检查/失败回滚/FireWorkerChanged 两份，hub 分支未完全对齐） | Create 收敛为 `CreateSlotAsync(role:…)` 单实现 |
| BE-18 | `WorkflowEngine.cs:1170-1182, 1241-1270, 1017-1057` | 全局 `_gate` 粗粒度：finally 持锁做磁盘写 + FireState SSE 广播；FireChange 持锁调用 sink 回调 → 慢 sink 全局停摆 | 锁内只做状态机变更，IO/广播移出锁（快照后执行）；考虑 per-workspace 粒度 |
| BE-19 | `Config/AgentsConfig.cs:48-74, 158-166` | `Cfg`/`AgentBudget()`/`HandleWorkersToolAsync` 高频路径每次 `GetRoot()` 全树 DeepClone agents.json | 按 mtime+size 缓存解析后的视图，或惰性快照 |
| BE-20 | `Workers/WorkerService.Api.B..K.cs`、`Run.B..I.cs` | 19 个分部文件按字母序命名不承载语义（Api.C=wait、Api.J=Rewind…），9 个文件头注释完全相同 | 按域重命名（`Api.Sessions.cs`/`Run.Send.cs`…）或合并到 <8 个文件 |
| BE-21 | `Workflow/WorkflowEngine.cs`（2248 行） | slot 存储、run 状态机、RunHost、运行报告、persist、库轮询六块职责混在一个 partial | RunHost（1733-2106）与 run-report（2125-2234）拆独立文件/类 |
| BE-22 | `Acp/DshSessionDisk.cs` vs `GrokSessionDisk.cs` | 分页/`ParseMs`（三份：Dsh:433、Grok:327、AgentManager:406）/排序过滤骨架逐行同构 | 抽 `SessionDiskPaging.Paginate<T>` 与共用 `ParseIsoMs` |
| BE-23 | `Workers/FsSnapshotStore.cs:20-38` | 每 session 读过的文件全文常驻到 session 销毁，长会话+大仓库数百 MB | LRU/总字节上限（如 32MB），逐出记 Truncated |

### 2.3 P2 — 低概率缺陷与打磨

| ID | 位置 | 问题 | 建议 |
|----|------|------|------|
| BE-24 | `WorkflowEngine.cs:83-93` | Dispose 不等待 run 收尾，run 协程在引擎死后仍写报告/广播 | Dispose 记录 run Task，`Task.WhenAll` 带超时 |
| BE-25 | `WorkflowEngine.cs:1371-1387, 1432-1451`、`Api.C.cs:86-100` | 三处 50ms 忙等轮询且每次抢全局锁 | 改 TCS 通知（复用 RunHandle 终态 TCS） |
| BE-26 | `TerminalManager.cs:288-314` | PumpExitAsync 同步 WaitForExit 占线程池线程；ForceKill 无 start-time 校验（PID 复用风险）；已退出 terminal 留在字典 | `WaitForExitAsync`；kill 用 `AgentSpawn.KillTree(pid, startTime)`；PumpExit 移除已退出条目 |
| BE-27 | `AgentSpawn.cs:770-806, 469-474` | `RunCommand` 先 WaitForExit 后 ReadToEnd（输出>管道缓冲假超时）；`WhichCmd` 的 where 跑两遍 | ReadToEndAsync 起步再 WaitForExit；where 只跑一遍 |
| BE-28 | `EnvSanitize.cs:190-212` | reg.exe 探测 `ReadToEnd()` 无超时，卡死即永久阻塞（30s 缓存锁内） | `ReadToEndAsync(ct)` + 超时 |
| BE-29 | `AgentManager.cs:106-125, 518, 560-596, 189-190` | 外部 ct 取消后孤儿 spawn 无人收尸；`_ready` 锁外写；prestart proc 不 Dispose；图片字段 `GetValue<string>()` 遇非串抛原生异常 | 失败路径统一 KillTree；`_ready` 全锁内写；proc 用 using；TryGetValue |
| BE-30 | `Os/DirBrowser.cs`（新代码） | (a) 一个不可访问子目录使整批条目清空返回 `[]`；(b) limit 截断无 HasMore 字段；(c) 非 rooted 输入按服务器 CWD 解析意外；(d) `ShouldHide` 对任意层级生效；(e) 同步 API 阻塞线程池 | per-entry try；补 Truncated 字段；拒绝非 rooted；白名单根配置 + junction 标注；改异步 |
| BE-31 | `WorkerService.Tool.cs:389-441` | read_file/list_dir/file_search/grep_search 接受任意绝对路径（写有 `IsInsideWorkspace` 门闩读没有）；`file_search` 遇 access-denied 整体报错 | 与写侧对称加只读根限制或审计日志；换 `EnumerationOptions{IgnoreInaccessible=true}` |
| BE-32 | `Stdlib.cs:168-183` + `Value.cs:63,170` | `let t=s; s.trim();` 后 t 一并被改（Str 共享引用的原地变异破坏值语义） | trim/clear/pop 返回新值，或文档化为已知偏差 |
| BE-33 | `Interp.cs:410-415` | try/catch 把 NullReferenceException 等宿主 bug 转成脚本可捕获字符串，排障困难 | 只捕获 RhaiRuntimeException/协议/Worker 异常，其余记日志重抛 |
| BE-34 | `Interp.cs:470-493` | 数组越界写、对非 map 赋值静默 no-op | 抛 `RhaiRuntimeException`（与宽容读语义区分） |
| BE-35 | `Lexer.cs:73, 115-150, 170-171` | 逐字符 `string +=` 拼接（num/str/ident），长字面量 O(n²) | StringBuilder/span 切片 |
| BE-36 | `Run.E.cs:134-161` | 对 async 方法用 try/catch（同步段）是死代码，`PendingPrimaryNotify=null` 清理形同虚设 | 改 `try { await … }` 或删除 |
| BE-37 | `GrokSessionDisk.cs:16, 112-135` | `SummaryFileCache` 静态缓存按目录累积无淘汰，缓慢泄漏 | 简单 LRU 或容量上限 |
| BE-38 | `NotifyInbox.cs:69, 196-200` | `_consumed` 已消费 seq 永久保留 | 只保留最近 N 条 / 按 seq 水位清理 |
| BE-39 | `WorkflowEngine.cs:1650-1663` | MCP 内联 `script`+`name` 命中现有 stem 时静默覆写磁盘库脚本（用户手写内容被替换） | 覆写前走 UniqueStem，或要求 `overwrite:true` |
| BE-40 | 多处 | duty 集合双份维护（Interp.cs:896 与 WorkerDuty.cs）；`"wf:"`/`"hub"` 前缀、prompt 文案等魔法串散布 | 集中到常量类，duty 校验单一来源 |
| BE-41 | `Interp.cs:783-788` | 注释称"并发求值参数"实为起 Task 后顺序 await，且两参数表达式共享同一 RhaiScope，副作用顺序不定 | 明确顺序求值（删注释）或参数求值不动 scope |
| BE-42 | `WritePipeline.cs:136-146` | `File.WriteAllBytes` 直写目标，崩溃留半截文件 | temp + `File.Move(overwrite)` 原子写 |

**总体评估**：移植质量整体较高（Win32 spawn 的 suspend-first + JobObject + PID 复用防护、agents.json CAS patch、写管线七步闸门都严谨）。系统性风险集中在**自研 Rhai 解释器缺内存与递归两条腿**（BE-01/02/03 三个 P0 都是脚本可直触的进程级崩溃）；并发模型是"一把大锁 + 局部细锁"混合体，WorkflowEngine 四把锁无统一顺序文档（BE-11/18 的竞态源于此）；19 个分部文件 + 2248 行引擎是纯可维护性负债（行为不变的重命名/合并收益高风险低）；同步阻塞 API 面在"多 agent 多工作区"方向下应尽早全异步化。

---

## 3. 宿主与 API 层（HT，34 条）

### 3.1 P0 — 鉴权旁路

| ID | 位置 | 问题 | 建议 |
|----|------|------|------|
| HT-01 | `Api/ToolEndpoint.cs:34-48` | caller 角色完全信任请求头 `X-ChatACP-Caller` 且缺省即 `"primary"`：worker 进程**不带该头**（或谎报）即获得 primary 全量工具面（run_workflow / 向任意 worker send / notify primary）；smoke_e2e 的"worker token still forbidden"用例因测试自己诚实带 worker 头而假绿 | 鉴权中间件把「token 类别（master/derived）与绑定 workerId」写入 `HttpContext.Items`，端点据此**强制**角色，header 仅作冗余提示 |
| HT-02 | `ToolEndpoint.cs:92-102` + `Api/ApiDispatcher.cs:39-51` | `/api/*` 同样放行 worker 派生 token，且 ApiDispatcher 对 60+ 方法零角色检查：agent 可调 `fs.list_dir`（全盘枚举）、`shutdown`、`workspaces.register`(persistent=true 持久写入)、`workers.create`、`workflow.run` 等 | /api 增加 master-token-only 白名单或按调用方类别过滤；shutdown / fs.list_dir / workspaces.register 至少限 master |

### 3.2 P1

| ID | 位置 | 问题 | 建议 |
|----|------|------|------|
| HT-03 | `Auth/RuntimeState.cs:70-88` + `ToolEndpoint.cs:95-98` | token/secret 明文落盘 runtime.json（Windows 无 DPAPI/显式 ACL）；支持 `?access_token=` 查询参数 → token 进浏览器历史/代理日志（与前端 token.ts 精心抹除 hash 的做法相悖） | Windows 下设文件 ACL 或 DPAPI；SSE 改「master token 换一次性短时 ticket」再拼 query |
| HT-04 | `RuntimeState.cs:128` | master token `string.Equals(Ordinal)` 非恒时比较（worker 派生路径倒用了 FixedTimeEquals） | 统一 `CryptographicOperations.FixedTimeEquals` |
| HT-05 | `ChatACP.WorkerCli/Program.cs:172` | `send` 的 text 取"第一个非 `--` 开头参数"但 Opts 不消费 args 数组：`send --worker w1 hello` 实际发送 "w1" | 先剥离已识别 flag 及其值再取位置参数，或改 `--text` 显式传参 |
| HT-06 | `ChatACP.WorkerServer.Tests.csproj:17` | 测试工程只引用 Core 不引用宿主：ApiDispatcher（60+ 分支）、ToolEndpoint 鉴权中间件、EventHub、RuntimeState、WorkspaceRegistry 零测试且**结构性不可测**——恰是 HT-01/02 漏洞所在层 | 补宿主工程引用（或 dispatcher/auth/hub 下沉 Core）；优先补「token 类别×角色矩阵」「EventHub 订阅过滤」「ApiDispatcher 参数校验」 |
| HT-07 | `Program.cs:17-36` | CLI 解析 `for (i < args.Length-1)` 末尾孤立 `--port` 被静默丢弃、TryParse 失败静默回退；`host` 恒有默认值 → **config.json 的 host 永远被覆盖**（死配置） | 严格解析（未知参数 exit 2）；host 用 `string?` 仅显式传参时覆盖 |
| HT-08 | 仓库根 | 无任何 CI（已确认）：30 个 xunit 测试文件与 2 个 Python e2e 无自动执行入口 | 加最小 CI：build+test（ubuntu/windows 矩阵）→ echo-agent → smoke_e2e.py（随机端口） |
| HT-09 | `server/tests/hub_e2e.py:10` + `smoke_e2e.py:37-39` | e2e 硬编码 `C:\Users\Administrator\.chatacp\...`、端口 8912/8901 写死、DLL 路径写死 `bin\Debug\net9.0`、`--connect` 不校验 URL 与 runtime.json 一致 → 换机器/CI 必挂 | `Path.home()` 推导、端口随机化、DLL 路径参数化 |
| HT-10 | `Program.cs:249-279` + `Sse/EventHub.cs:41` | 每连接 `Channel.CreateUnbounded` 且 TryWrite 永成功：慢/僵死客户端无背压，帧无限堆积；无周期 keep-alive（`heartbeatMs=15000` 是死变量）→ 空闲流被代理掐断 | bounded channel（满即断开）+ 周期 `: ping` 注释帧 |

### 3.3 P2

| ID | 位置 | 问题 | 建议 |
|----|------|------|------|
| HT-11 | `ApiDispatcher.cs:39-192` | 60+ case 巨型 switch，每加端点都改主 switch | method→handler 字典或按域拆 partial（配合 HT-06 单测） |
| HT-12 | `ApiDispatcher.cs:214-218` | `Req/Opt` 直接 `GetValue<string>`：客户端传数字/null 抛 InvalidOperationException → INTERNAL+原始异常消息（泄漏细节） | TryGetValue 防御 + 类型不符回 INVALID_PARAM |
| HT-13 | `ApiDispatcher.cs:322-362` | `workspaces.register` 不校验路径存在/是目录，persistent=true 直接追加 workspaces.json | `Directory.Exists` 校验 + 持久化需显式开关 |
| HT-14 | `Registry/WorkspaceHeartbeat.cs` 全文 | 从未注册进 DI，v3 下是死代码；registry `Online` 置 true 后永不回落 | 删除，或注册并加"目录不存在→offline"探活 |
| HT-15 | `Sse/EventHub.cs:56-65` | `Emit` 在全局 `_seqLock` 内做 JSON 序列化（大帧高频时全串行化） | 锁内只取 seq，序列化移锁外 |
| HT-16 | `Program.cs:224-231, 342-345` | shutdown 无来源限制（结合 HT-02 任何 agent 可关服务）；ApplicationStopping 回调为空，不主动 force-stop worker | shutdown 限 master + 记日志；停机回调里主动 force-stop 全部 worker |
| HT-17 | `scripts/start-server.ps1:266-272` | 每次启动**覆盖** server.log（历史丢失），无轮转/上限 | 按日期命名或启动时归档旧日志 |
| HT-18 | `start-server.ps1:239` | `-Stop/-Restart` 直接 `Stop-Process -Force`，无优雅停机 | 先带 token POST /api/shutdown，超时再强杀 |
| HT-19 | `start-server.ps1:137, 265` + `Directory.Build.props:5` | npm install 硬编码 `--registry npmjs.org` 覆盖 `.npmrc`（镜像配置被架空）；RollForward=Major 双重声明（.NET 10/11 跑 net9.0 行为漂移） | 去掉 --registry 交给 .npmrc；RollForward 降 LatestMinor 或仅 props 单点声明 |
| HT-20 | `start-server.ps1:150-157` | `Test-ServerNeedsBuild` 递归扫全部 *.cs 含 Tests 工程（改测试文件也触发重建）；只比 mtime 感知不到文件删除 | 排除 Tests/ 或直接 `dotnet build`（增量本身快） |
| HT-21 | `WorkerCli/Program.cs:111-123` | 开关型 flag（--force-new）被当"带值"处理，吃掉下一个参数 | 区分 switch/value 两类 flag |
| HT-22 | `WorkerCli/Program.cs:16` | 静态 `HttpClient.Timeout=16min` 与 per-request CTS 双重超时语义重叠 | `Timeout=InfiniteTimeSpan`，统一交 cts |
| HT-23 | `WorkerCli/Program.cs:296-341` | `export` 拉全量 state 只为取一个 worker；BuildMarkdown 对结构化消息 `GetValue<string>` 直接 fatal | 类型防御；后端支持按 worker 过滤 state |
| HT-24 | `Program.cs:47` | 全局日志最小级别 Warning，hub.Log 只发 SSE 不落盘：API 500 的异常上下文重启即失；无请求日志/结构化字段/metrics | ILogger=Information + Console JSON formatter；dispatcher catch 处 LogError |
| HT-25 | `Program.cs:206` | `/health` 仅 `{ok,version}`：无 uptime/worker 计数/SSE 连接数/NotifyInbox 深度 | 扩展健康负载（不含敏感值） |
| HT-26 | `ToolEndpoint.cs:54` + `ApiDispatcher.cs:251-256` | `X-ChatACP-Workspace` 头/args 直接作 caller.WorkspaceId，依赖内部校验；需确认派生 token 强制锁定归属 workspace | 端点层对派生 token 强制 workspace=worker 归属 |
| HT-27 | `Registry/WorkspaceRegistry.cs:63-70` | `UpdateOnline` 对 Online/LastHeartbeat 非原子写，与 All() 排序读竞态 | 字段 volatile/加锁 |
| HT-28 | `Program.cs:289-290` | `MapGet("/")` 在静态中间件之后永不可达，且每请求重读 index.html | 删除 |
| HT-29 | `Program.cs:27-31` | `--host ::1` 生成 `http://::1:port`，Kestrel IPv6 需 `[::1]`，启动即异常 | 规范化 IPv6 括号格式 |
| HT-30 | `Program.cs:271-274` | SSE 循环只 catch OperationCanceledException，客户端 RST 的 ConnectionResetException 成噪音 | `catch (Exception) when (ctx.RequestAborted.IsCancellationRequested)` |
| HT-31 | `Program.cs:311-339` | CPU/metrics 轮询裸 `Task.Run`+PeriodicTimer 停机不取消；lastCpu 字典按 pid 只增不减；每 2s 构建全量快照只为读一个 worker | 改 IHostedService；缓存只保留当前 pid |
| HT-32 | `server/tests/smoke_e2e.py:221-285` | 断言依赖 echo 文案子串，步骤间时序耦合，CI 易 flaky | echo-agent 输出机器可读标记（如 `[SMOKE:ok]`） |
| HT-33 | `WorkerCli/Program.cs:470` | `panel open` 把含 token 的完整 URL 打到 stdout（进终端记录） | 打印去掉 token 的 URL |
| HT-34 | `ToolEndpoint.cs:74-79` | 401 无法区分"无 token / token 错 / worker 派生不匹配"，排障靠猜 | 401 响应附 reason 或服务端 audit log |

---

## 4. 前端 `server/web`（FE，40 条）

### 4.1 P0

| ID | 位置 | 问题 | 建议 |
|----|------|------|------|
| FE-01 | `components/MessageRow.vue:387` | `v-html="diffHtml(sec.body,sec.label) \|\| (sec.body\|\|'')"`：label 非 patch/diff 时回退分支把工具输出**未转义原样**塞进 v-html（网页抓取/报错文本可带 `<img onerror>`）→ 存储型 XSS，完全绕过 DOMPurify 管线；且 token 在 localStorage（FE-06），组合即令牌窃取 | 回退分支 `escapeHtml(sec.body)`（script 里预计算 `sectionHtml(sec)`），补 `vue/no-v-html` 豁免注释 |

### 4.2 P1

| ID | 位置 | 问题 | 建议 |
|----|------|------|------|
| FE-02 | `api/sse.ts:106-131` | 客户端 EVENTS 白名单缺 `plan/requested`、`plan/resolved`、`notification/available`、`notification/consumed`，而 store.ts:973-983 明确处理这四种帧、服务端 EventHub 以具名 event 发送（EventSource 未监听具名事件不触发 onmessage）→ plan 审批与完成通知**无实时推送** | 补齐 4 个事件名；事件清单与 applyFrame switch 单源化（导出共享常量） |
| FE-03 | `stores/theme.ts:453` | `--wcs-pack-image:url('${meta.image}')` 直接插入 theme.json 字符串，含 `')` 即逃出 url() 造成 CSS 注入 | `encodeURIComponent` + 仅允许 `[A-Za-z0-9._/-]` |
| FE-04 | `stores/theme.ts:365-380` | 主题包 theme.css 全文注入 `<style>`（`~/.chatacp/theme-packs` 用户可写）：可 `background:url(//evil/…)` 外传 / `@import` 拉远端 / 界面伪装 | 注入前过滤 `@import` 与绝对地址 `url(`；或服务端 themes 接口返回前消毒 |
| FE-07 | `stores/store.ts:553-560` | `scheduleQueueFlush` 单个全局 flushTimer：300ms 内两个 worker 先后 busy→idle，第二次 clearTimeout 吞掉第一个的 flush，排队消息滞留 | `Map<workerId, timer>` 每 worker 独立计时 |
| FE-12 | `components/MessageStream.vue:362-378, 55-72` | 转录无虚拟化全量渲染；`transcript` computed 对每条 tail 记录 `findIndex`（O(tail×messages)），流式期间每 chunk 重算 + 展开新数组 → 长会话（千条+markdown）卡顿 | Map 按 id 建索引 upsert；消息 >300 条启用窗口化（vue-virtual-scroller / content-visibility 分块） |
| FE-17 | `components/Modals.vue`（1372 行） | 单文件塞 9 个弹窗，所有 reactive 状态常驻、v-if 链超长；进行中的目录选择器改动正沿"继续往里塞"的惯性走 | 拆 `modals/*.vue` + ModalHost 动态装配；picker 抽 `DirPicker.vue` |
| FE-18 | `stores/store.ts`（1900 行） | 单例 reactive 混杂 SSE 合流、40+ 业务 RPC、toast、编辑器、UI 状态；applyFrame switch 实为无解耦事件总线 | 先按域拆 `store/connection.ts`/`actions.ts`/`ui.ts` 共享 reactive 根；applyFrame 改 handler 注册表 |
| FE-35 | `package.json` + `Toasts.vue:39` | 无 ESLint/Prettier/stylelint（注释里还引用了不存在的 lint 规则）；`format.ts:122` case 粘前一行即例证 | eslint + eslint-plugin-vue + prettier，`"lint"` script 进 CI |
| FE-36 | `package.json:9` + `tsconfig.json:20` | build 的 `tsc --noEmit` 不处理 `.vue`：26 个 SFC 的 script/模板表达式**零类型检查** | 换 `vue-tsc --noEmit && vite build` |
| FE-40 | `components/MessageRow.spec.ts`（全仓唯一，3 条断言） | 关键纯函数零覆盖：markdown 管线（XSS 回归！含 FE-01 的 diffHtml）、rpc 信封归一、sse 收敛缓冲、store 合流（revision 防回退）、theme 颜色插值、shortcuts、focusTrap | 优先补 `markdown.spec.ts`（含恶意输入）、`rpc.spec.ts`、`sse.spec.ts`（mock EventSource）、`store-merge.spec.ts`；vitest 已就绪成本低 |

### 4.3 P2

| ID | 位置 | 问题 | 建议 |
|----|------|------|------|
| FE-05 | `api/sse.ts:89` | token 以 `?access_token=` 拼进 EventSource URL，落日志（与 HT-03 同源） | fetch 流式 polyfill 带 Bearer，或 HttpOnly cookie；至少文档声明威胁模型 |
| FE-06 | `api/token.ts:29-36` | hash token 处理正确（replaceState 抹除），但落 localStorage 永久保存；与 FE-01 组合即令牌窃取 | sessionStorage + 轮换；XSS 修复后风险自然降低 |
| FE-08 | `store.ts:723-731, 1066, 544` | messageAt Map、notifiedSeqs Set、lastTurnElapsedMs、已删 worker 的 pendingQueue 均无上限/不清理 | removeWorker/applySnapshot 同步清理；messageAt 改 LRU |
| FE-09 | `WorkerRow.vue:26` + `store.ts:441-458` | `pinned` 读非响应式 localStorage，toggle 只写不触发 reactive → 置顶图标/排序不即时更新 | pin 集合入 store（reactive），localStorage 仅持久化镜像 |
| FE-10 | `LogsPanel.vue:112,55` + `Modals.vue:687,700` | 模板里调用模块级非响应式 `getTheme()`，切深浅色后图标/active 态不即时刷新 | current 放 store 或 ref + applyTheme 同步 |
| FE-11 | `store.ts:1296-1299` | `msg.includes('WORKER_BUSY')` 字符串匹配判错，而 rpc.ts 已有 `isRpcError`（store.ts:1148 自己在用） | `isRpcError(e, 'WORKER_BUSY')` |
| FE-13 | `util/markdown.ts:95-108` | 渲染缓存以完整源文本为 key、FIFO 300 条：流式时每快照都是新串，命中率≈0 还占内存（大 HTML×300） | 缓存挂 MessageRow 组件实例（record.id 维度），模块级缓存只服务历史回看 |
| FE-14 | `util/markdown.ts:198-199` | `containsMath` 对"价格 $5 与 $10"同行双 `$` 误报 → 触发 MathJax 动态加载全容器 typeset | 收紧为 `$$…$$`、`\[…\]`、`\(…\)`；`$…$` 要求首尾非空白 |
| FE-15 | `LogsPanel.vue:148` + `store.ts:348` | 日志行 `:key="i"` 而 store 用 `shift()` 淘汰 → 每条新日志整列表 key 错位重渲染 | LogItem 加自增 id 作 key |
| FE-16 | `store.ts:593-657` | 每次 snapshot 全量替换 workers/workflows 数组（当前规模可接受，配合 FE-12 放大） | 合流时复用未变更 entry 对象引用 |
| FE-19 | `Composer.vue:36` + `ChatHeader.vue:84` | `document.querySelector('.queue-item-edit'/'.tab-rename-input')` 聚焦，多实例命中错误节点 | 模板 ref + nextTick |
| FE-20 | `WorkerRow.vue:122`/`ChatHeader.vue:138`/`CommandPalette.vue:83` 等 | 新建对话确认文案三处、删除 Worker 确认两处 | 收敛为 store 层 `confirmNewSession()`/`confirmDeleteWorker()` |
| FE-21 | `store.ts:687-696 vs 1349-1358` | removeWorker 与 stopWorker 乐观移除逻辑重复 | stopWorker 复用 removeWorker |
| FE-22 | `stores/storeHelpers.ts`（仅 2 函数） | 半成品文件；Toasts.vue:39 引用未安装的 ESLint 规则 | 并回 store 或扩充迁移；装 ESLint 后注释才有意义 |
| FE-24 | `App.vue:84` | Escape 直接 `store.modal = null` 绕过 closeModal；ws-picker 打开时连父弹窗一起关 | 统一走 closeModal，picker open 时优先关 picker |
| FE-25 | `api/rpc.ts:30-44` | fetch 无超时/AbortController：网络挂起时 busy 状态永久 pending，UI 卡"注册中…" | `AbortSignal.timeout(15000)`（可按 method 配置） |
| FE-26 | `store.ts:303` | toast 上限 4 条用 shift() 挤掉最旧（可能是 error），被挤掉的 toast 计时器空转 | error 不被 info 挤掉；移除时 clear timer |
| FE-27 | `api/sse.ts`（整体） | 无 visibilitychange/onLine 联动：笔记本唤醒后要等 EventSource 自行超时才重连 | visible 且未连接时立即 `cycle()` |
| FE-28 | `util/shortcuts.ts:51` | `stop-turn` 绑 Ctrl+Shift+W（Chrome 关窗口保留组合，页面无法拦截）→ 恒无效 | 换 Ctrl+Shift+X 等非保留组合 |
| FE-29 | `util/focusTrap.ts` | 背景内容未加 inert/aria-hidden；多层弹窗只靠 DOM 兄弟关系规避，未栈化 | trap 栈 + 对 #app 其余部分加 inert |
| FE-30 | `App.vue:182` | 拖拽 splitter 无 `role="separator"`、无键盘调整路径 | 补 ARIA + keydown 步进 ±16px |
| FE-31 | `MessageStream.vue:321` | `aria-live="polite"` 挂整条流，流式期间读屏刷屏 | live 区只包新消息 pill 与 working-row，正文 aria-live="off" |
| FE-32 | `CommandPalette.vue:170-180` + `ChatHeader.vue:218` | ↑/↓ 移动后未 scrollIntoView，高亮项可滚出可视区；tab 关闭 × 是 tabindex=-1 的 span，键盘不可达 | watch activeIdx 滚动对齐；tab-close 改真 button |
| FE-33 | `util/shortcuts.ts:32` | `navigator.platform` 已废弃 | `navigator.userAgentData?.platform ?? navigator.platform` |
| FE-34 | 全局 | 文案硬编码散在组件（无集中字典），零星中英混排（Think 标签、duty 短名两套并存） | 暂不引 i18n 框架，先集中文案常量、duty 短名单源化 |
| FE-37 | `vite.config.ts:20-25` | 无 manualChunks：hljs core+19 语言、marked、dompurify 全进主包（432KB）；`strictPort:false` 可能换端口 | manualChunks 拆 vendor；开发期 strictPort:true |
| FE-38 | `package.json` | `@fontsource` 与 `@fontsource-variable/inter` 重复安装；无 `engines` 字段锁 Node | 删 `@fontsource/inter`；加 `"engines":{"node":">=20"}` |
| FE-39 | `tsconfig.json:20` | include 漏 `vitest.config.ts`；无 `noUncheckedIndexedAccess`（rhai.ts/format.ts 大量下标访问） | 补 include；可选开启 noUncheckedIndexedAccess |

**总体评估**：成熟度相当高的"手写精简栈"（无 Pinia/路由的单 reactive store + SSE 收敛时序是亮点，设计注释与代码高度一致）。最大结构性债是 store.ts 与 Modals.vue 两个巨石；安全面上主 markdown 管线规范但 FE-01 是真实存储型 XSS、主题注入扩大攻击面、SSE 事件清单双源漂移是典型事故源；性能短板集中长会话转录；工具链"类型严格但无 lint、无 vue-tsc、测试近零"失衡——投入约三个下午（vue-tsc + ESLint + 4 个核心 spec）可压掉大半回归风险。

---

## 5. MCP 脚本 `server/thirdparty/mcp`（MC，22 条）

**重复度判定**：4 个脚本各自复制了同一套 JSON-RPC/MCP stdio 骨板（respond/textResult/log/readline 循环/initialize 分发，约 490 行，同构约 350 行）；HTTP 桥接 POST 助手存在 **5 份拷贝**（约 296 行）；合计约 500–600 行重复，其中 400+ 行近乎逐字相同 → 抽 `vendored _shared.mjs`（单文件、无依赖、同目录 import）。

### 5.1 P1

| ID | 位置 | 问题 | 建议 |
|----|------|------|------|
| MC-01 | `view-image-mcp.mjs:103-108, 178-197` | `resolvePath`/`readImage` 无工作区边界校验（对比 wci-mcp 的 `isUnderWorkspace`）：agent 可读任意绝对路径图片并 base64 外发，仅受 20MB 限制 | 仿 wci-mcp 加 `CHATACP_CWD` 约束开关（默认限工作区内），至少在工具 description 声明风险 |
| MC-02 | `workers-mcp.mjs:382-386, 447-452` | 未知 method 且无 id（通知帧如 notifications/cancelled）时回错误帧，`id:undefined` 被 stringify 丢弃 → 产出非法 JSON-RPC 响应；parse error 被静默吞 | 加 `id !== undefined` 守卫；parse error 回 `-32700` 或 log（仿 context-mcp:650） |
| MC-03 | `D:\SDK\COAX\package-lock.json` | **空壳锁文件**（无依赖条目）且仓库无根 package.json —— 误跑 npm 的意外产物 | 删除；`.gitignore` 加根级锁文件防复发 |
| MC-04 | `server/web/.npmrc`（未跟踪）+ `package-lock.json`（diff 506 行） | lockfile 把全部 corp 镜像地址改写为 npmjs.org，而固化该行为的 `.npmrc` 尚未 git add → 不同机器配置反复搅动 lockfile | `.npmrc` 与 lockfile 改动**同一提交**入库 |

### 5.2 P2

| ID | 位置 | 问题 | 建议 |
|----|------|------|------|
| MC-05 | `ToolEndpoint.cs:95-98` | `?access_token=` 查询串与 Bearer 等价（与 HT-03 同源） | 限制回退只用于静态页首载，或文档警示 |
| MC-06 | `docs/design/2026-09-02-worker-server-dotnet-vue.md:24,71` vs `AgentManager.cs:637-684` | 设计文档断言独立模式"不注入 wci/host_context/view_image"，但代码在 entry 开关+bridge 坐标存在时**会注入**（view_image 甚至无需 bridge） | 二者对齐：更新文档为"按 entry 开关可注入"，或移除死配置注入路径 |
| MC-07 | `Program.cs:351-368` + `Tests/Acp/TestDoubles.cs:137-145` | `ResolveMcpDir` 仍向上 8 级找 `media/mcp`（v2 并行期遗留），可能误匹配仓库外目录并静默注入外来脚本 | 移除 media/mcp 优先级，只认 vendored thirdparty/mcp + `--mcp-dir` |
| MC-08 | 4 脚本 | tools/call 失败表达各不相同（isError:true / -32000 / -32601 语义错用）；context-mcp 强制校验 jsonrpc 字段其余不校验 | 统一 isError 结果 + 统一校验策略 |
| MC-09 | `context-mcp.mjs:192-213, 244-266` | acquireMemoryLock 忙等（sleepSync 阻塞事件循环至 2s）；拿锁失败仍无锁写入 store（竞态可丢 checkpoint） | 拿锁失败报错返回；忙等改异步重试 |
| MC-10 | `view-image-mcp.mjs:271-278, 334-378` | OCR 默认 autoInstall=true 自动 pip install 并落盘 ~/.chatacp/ocr/ —— 与只读工具定位不符 | 默认 false，首次调用提示用户同意 |
| MC-11 | `README.md:19 vs 24` | 手动示例 8901 vs 一键脚本默认 8900，初读者混淆；未提及 thirdparty/mcp 注入脚本与 dotnet test | 统一端口叙述，补 MCP/测试说明 |
| MC-12 | `AgentsConfig.cs:189` 等 | `RestoreLastUsedOnOpen` 默认 true→false 是行为变更，README 与 2026-09-02 设计文档未更新 | 文档同步 |
| MC-13 | `Os/DirBrowser.cs:15-45` + `ApiDispatcher.cs:50` | fs.list_dir 覆盖全盘（空 path 返回所有盘符），暴露面扩张（仅 Bearer 单 token 隔离） | 可配置白名单根（如仅已注册 workspace 祖先目录）+ API 补入设计文档 |
| MC-14 | 4 脚本 | 无最低 Node 版本声明（view-image 需 ≥18，context/workers 顶层 await 需 ≥14.8），server 用裸 `"node"` 取 PATH | 头注释注明 requires Node ≥18，或启动版本守卫 |
| MC-15 | `Directory.Build.props:9` | 显式 TreatWarningsAsErrors=false、无 EnforceCodeStyleInBuild、全仓无 .editorconfig、包版本散落无 Directory.Packages.props | 开 editorconfig + nullable 违规当错误；考虑中央包管理 |
| MC-16 | Tests/Core csproj | Test.Sdk 17.11.1 落后；`System.IO.Hashing 8.0.0` 在 net9.0 下版本线不齐 | 升级对齐；纳入定期 `dotnet list package --vulnerable` |
| MC-17 | `wci-mcp.mjs:1327-1330`、`view-image-mcp.mjs:562-565, 126`、`context-mcp.mjs:589-600` | 死代码：无条件 return 使条件死代码；未使用形参；standalone 下不可达的旧工具名别名 | 清理 |
| MC-18 | `context-mcp.mjs:664-688`、`workers-mcp.mjs:402-425` | CLI usage 文案仍写 `node media/mcp/...`（实际路径已是 server/thirdparty/mcp） | 更新为真实路径 |
| MC-19 | 三脚本 | 输出截断预算各不相同（12k / 120k / 不截断） | 统一 helper + 共享常量 |
| MC-20 | 4 脚本 initialize | 无条件回显客户端 protocolVersion，未校验是否支持（MCP 规范要求回自己支持的版本） | 维护已知版本集合，不支持时回退自有最新 |
| MC-21 | `start-server.ps1` diff | 脚本内硬编码 registry 与 `.npmrc` 重复定义 | 脚本去掉 --registry（同 HT-19） |
| MC-22 | docs/design | 实为 9 份文档（非 10）；未发现描述已删除功能的段落；2026-09-02 正本需按 MC-06/12/13 更新 | 文档同步 |

---

## 6. 测试与 CI 专项（跨层汇总）

| ID | 现状与建议 |
|----|-----------|
| QA-1 | **无 CI**（=HT-08）：加最小 build+test 矩阵（ubuntu/windows）+ smoke_e2e 随机端口，是所有回归防护的地基 |
| QA-2 | **宿主程序集不可测**（=HT-06）：ApiDispatcher / 鉴权中间件 / EventHub / RuntimeState / WorkspaceRegistry 零测试；补引用后优先写「worker 派生 token 不得触达 /api 与 primary 角色」回归用例，封死 HT-01/02 |
| QA-3 | **e2e 不可移植**（=HT-09/32）：hub_e2e 硬编码 Administrator 路径必挂；断言依赖文案子串易 flaky → 机器可读标记 |
| QA-4 | **前端测试近零**（=FE-40）：全仓 1 个 spec / 3 条断言；markdown 管线（含 XSS 回归）、rpc、sse、store 合流四大件优先 |
| QA-5 | 现有 338 个 xunit 用例质量为**真断言**而非烟雾（WorkflowEngine 29KB 测试对 93KB 引擎属部分覆盖；Acp 靠 TestDoubles 脚本化 fake 不起真进程）——底子好，缺的是宿主层与自动化入口 |

---

## 7. 建议执行顺序

| 里程碑 | 内容 | 对应 ID |
|--------|------|---------|
| **M1 安全加固**（先行，改动小收益大） | 前端 XSS、鉴权角色强制、/api 方法白名单、终端参数注入、view-image 路径边界、token 恒时比较与落盘 ACL | FE-01、HT-01/02/04、BE-04、MC-01 |
| **M2 稳定性**（进程级崩溃与数据正确性） | Rhai 三连（pad/自引用/递归深度）、AcpClient 超时竞态、通知双发/丢失、git diff 泄漏、builtin 编辑器丢稿、SSE 背压 | BE-01/02/03/05/06/07/08/09、HT-10 |
| **M3 工程化补课**（约三个下午） | CI、宿主工程引用 + 鉴权矩阵单测、vue-tsc、ESLint、前端 4 个核心 spec、e2e 可移植化、删根 package-lock + 提交 .npmrc | QA-1/2/3/4、FE-35/36/40、HT-06/08/09、MC-03/04 |
| **M4 结构重构**（行为不变，先拆再改） | store.ts / Modals.vue 拆分、WorkerService 分部按域重命名、WorkflowEngine 拆 RunHost/报告、dispatcher 字典化、Dsh/Grok 抽公共分页 | FE-17/18、BE-17/20/21/22、HT-11 |
| **M5 性能与打磨** | 转录虚拟化 + markdown 缓存重构、FsSnapshotStore LRU、锁粒度收敛、剩余 P2 按需清理 | FE-12/13、BE-18/19/23、各 P2 |

---

## 8. 保持现状的良好实践（勿动）

- Win32 spawn：suspend-first + JobObject kill-on-close + PID 复用防护（`AgentSpawn.cs`）
- agents.json 原文 CAS patch 与原子写（`AgentsConfig.PatchRoot`）
- 写管线七步闸门与 stale-write guard（`WritePipeline.cs`）
- wci-mcp 的 extract live-hash 二次校验 + 中毒 segment 路径拒绝
- workers-mcp 主动剥离 agent 传入的 callerRole/callerWorkerId/callerChannel 防伪造；服务端 HMAC 派生 per-worker token
- server 强制 loopback 绑定（防远程 RCE）、前端 SSE 收敛时序（缓冲-refetch-丢帧）、token hash 的 replaceState 抹除
- 前端 mermaid/mathjax 懒加载、tsconfig strict 已开

---

## 附：评审覆盖面

- 后端核心 60 个 .cs 全读（含 WorkflowEngine.cs 93KB / Interp.cs 53KB / 19 个 WorkerService 分部）
- 宿主 8 个文件 + CLI + 启动脚本 + 30 个测试文件 + 2 个 Python e2e
- 前端 ~12.6k 行全读 + 服务端 SSE 发帧侧交叉验证
- 4 个 MCP 脚本 + sln/csproj + .gitignore + 9 份设计文档比对
- 实证：`dotnet build`（0 警告）、`dotnet test`（338 通过）、`npm run build`（成功，chunk 警告）、`vitest`（3 通过）
- 局限：静态评审 + 抽查验证（4 条 P0 已逐一人工核实）；未做运行时压测/模糊测试，Rhai 上限类结论建议先写回归用例复现再修
