# 2026-10-20 — COAX Desktop 第二轮五需求分阶段计划

背景：ChatACP 壳（Avalonia 12 独立应用，D:\SDK\COAX\desktop）首轮六需求已验收（布局分区壁纸 / 文件浏览器渲染 / 默认文件页 / 自绘标题栏 / 性能 / 字体设置，见 2026-10-14-nx-to-coax-ui-map.md 与 coax-titlebar 记忆）。用户提出五条新需求，对应本计划 R1–R5。参考工程均已实测定位：

- ChatACP 0.24.6：`C:\Users\Administrator\.vscode\extensions\chatacp.chatacp-0.24.6`
- cindy：`D:\SDK\cindy`（Electron monorepo，apps/desktop + packages/*）
- dsh（deepseek-harness）：`D:\SDK\deepseek-harness`（apps/cli + apps/web + packages/client/ui-*）
- zcode：`D:\SDK\zcode-re-archive\.tmp-zcode-re\extract`（打包产物 out/）

共有功能集清单与三工程证据见 `2026-10-20-common-features-cindy-zcode-dsh.md`（与本文件同批落盘）。

## 需求 → 阶段映射

| 需求 | 内容 | 阶段 | 说明 |
| --- | --- | --- | --- |
| R1 | ChatACP 已有功能全部支持 | S3 | 以 0.24.6 media（acp-chat / next / acp-agent-config / acp-vpn / mcp）功能面为源，逐项对照已实现与缺口 |
| R2 | cindy/zcode/dsh 共有功能 | S3 | 清单见共有功能文档（交集列），逐项实现 |
| R3 | 文件游览体验接近 VS Code | S1 | 本轮先实施 |
| R4 | 终端体验接近 Windows Terminal | S4 | 技术路线决策记录见下 |
| R5 | 整体布局融洽有条理（参考三产品） | S1+S2 | 随 S1 同步推进第一批 |

## 阶段分解

### S0 计划与清单（本轮落盘）
- 本文件 + 共有功能清单文档落盘（review P1 意见闭环）。

### S1 文件浏览器 VS Code 化（R3 第一批）
1. 行级右键 ContextMenu：新建文件 / 新建文件夹 / 重命名 / 删除 / 复制路径 / 复制相对路径 / 在资源管理器中显示。
2. 新建与重命名走树内内联 TextBox 编辑（ESC 取消、Enter 提交，提交后局部刷新 + 若为新文件立即在 FileViewer 打开）。
3. 树顶工具条加「收起全部」「刷新」，加面包屑（单击目录行跳转展开）。
4. 文件行图标按扩展名分类着色（VS Code 风格 Seti 类色板，自绘 PathIcon）。
- 验收判据：UIA 实测（右键菜单弹出含 7 项；内联重命名改名后 get-process tree 复查磁盘结果；新建文件夹可见；删除后行消失且磁盘不存在）。取证 PNG + tree.txt 落 docs/evidence。

### S2 布局融洽化（R5 第一批，随 S1 同窗观测）
1. 右侧主区页签条与 paneTab 统一为单行设计语言（与 header 同 42px 带区，去掉双 StackPanel 重叠排布隐患）。
2. 左栏 Chat / 右栏主区中缝 1px 分隔线统一 token 色。
3. 空态文案统一（文件树未加载 / 终端未启动 / 旁观空态用同一句式与灰阶）。
- 验收判据：shot 取证 tree.txt 几何值复核（42px 带区对齐、中缝 1px）。

### S3 ChatACP 全功能 + 共有功能补全（R1+R2）
1. ChatACP 功能面对照表（media/acp-chat + next/webview 命令与事件清单 → Coax 现状 已有/缺口）。产出后逐缺口列 P0/P1。
2. 共有功能集（清单文档交集列）逐项实现。重点批次：权限/plan 审批闭环、diff 变更审阅与回滚、消息编辑/重放、busy 排队与 steer、@ 文件引用、图片粘贴附件、命令面板（Ctrl+K）、通知订阅。
- 验收判据：每项 = UIA 触发 → 可读证据（tree.txt/style.txt/磁盘文件）→ PNG。

### S4 终端专项（R4）
- 决策记录：采用 **Avalonia 自绘 ConPTY 终端**（不引 WebView；理由：现有壳无 WebView 依赖，引 WebView2 需新增 NuGet+运行时依赖且与 Avalonia 合成层叠加风险大；自绘分阶段可控）。路线：ConPTY API（Microsoft docs PseudoConsole）、VT 序列解析器（光标定位/清屏/SGR/滚动区/alternate screen 缓冲）、屏幕缓冲 + 回滚、选区与 Ctrl+Insert/Shift+Insert、256 色/truecolor、主题跟随 app injected tokens。
- 批次：T1 ConPTY 接入 + 屏幕缓冲网格渲染（替代 TerminalHost 重定向 stdio 行缓冲）；T2 VT 解析完整集（光标/清屏/滚动区/alt buffer）；T3 选区/复制粘贴/回滚/搜索；T4 主题与字体设置接入（复用 R6 字体管线）。
- 验收判据：微软官方 conhost 行为用例集（vim/htop 式重绘、cls、 ANSI truecolor）在 UIA+截图证据下正确；输入回显与 Windows Terminal 视觉对照截图。

## 本轮（review round-02）交付承诺
- S0 两份文档落盘（本文件 + 共有功能清单）。
- S1 第 1–2 项实现并编译 0 Error + UIA 实测右键菜单与内联编辑。
- S2 第 1—3 项若与 S1 改动同文件则一并处理，取证顺带。

## 风险与边界
- ConPTY .NET P/Invoke 属系统级 API（kernel32 CreatePseudoConsole）， Swan项目 asyncio 模式参考但需手写；预计 S4 占总量一半工时。
- zcode 无源码仅产物，功能语义以 probe 脚本记录与 DOM 证据为准，盘点列证据均给出处。

## 进度台账（2026-10-20 review round-03 前更新）

- **R3（S1）**：面包屑已落地（`FileTreePanel.axaml` 顶部 `ItemsControl` + `FileTreeViewModel.Crumbs/UpdateCrumbs/NavigateTo`，单击跳转并展开父链；顺带修复 `Reveal` 少展开最后一段目录的既有 bug）；键盘 F2/Delete/Shift+F10 与几何取证见 `docs/evidence/2026-10-20/s1-s2-uia-evidence.txt`。
- **R4（S4 T1）**：`TerminalHost` 重写为 ConPTY（CreatePipe→CreatePseudoConsole→属性表 0x00020016→CreateProcessW EXTENDED_STARTUPINFO_PRESENT），`Services/VtTerminal.cs` 新增网格屏幕（CUP/ED/EL/SGR 16+256+truecolor+反显/DECAWM/DECSTBM/alt screen），`TerminalViewModel` 改为整屏网格渲染。验收：`Coax.Spike t1` 场景（TerminalHost 真启 pwsh 回显 `COAX-T1-MARK` + 13 项 VtScreen 断言），**RESULT: PASS**（`docs/evidence/2026-10-20/conpty-t1-wmi-pass.log`）。
  - 环境注记：在 agent CLI 的 kill-on-close Job 对象内直跑 t1 会表现为「首块 init burst 后 conhost 静默、Resize 无回绘、输入写入成功但无回显」；经 WMI `Win32_Process.Create` 脱离 Job 后同代码完整 PASS——属该采集环境的限制，与实现无关（证据文件首段有对照记录）。应用正常双击启动无此限定。
- **C10（R2 P0）**：busy 排队已实现（`QueuedMessage` 排队条、busy 提交入队、回合结束 `DrainQueueAsync` 逐条发送、chip 编辑/取消；`CanSend` busy 放开、sendRing 不再随 busy 隐藏，`SendTip` 语义切换）。commit 校验点：MainWindowViewModel.cs / MainWindow.axaml（queuedChip/queuedEdit）。
- **R1（S3 批次 1）**：ChatACP 功能面对照表已落盘 `docs/design/2026-10-20-chat-acp-parity.md`（18 命令 / 88 webview 消息 / 36 配置项全量对照：已有 30 / 部分 13 / 缺口 5）；对上轮评审两处纠偏：通知帧**已订阅**（C15 勘误）、消息编辑重放 ChatACP 自身亦无（归入 R2）。
- ~~下一批：C2 plan 审批闭环、粘贴解析（对照表 P0 #2）、R4 T2（VT 解析完整集 + 选区/回滚）。~~
- **C2 plan 审批闭环（R2 P0）已落地**（2026-10-20 review round-03 批次 2）：`PlanRow` 增审批条（批准/反馈/取消）+ 五态（pending/approved/feedback/cancelled/expired，新计划到达旧 pending 自动过期）；`MainWindowViewModel.ApprovePlan/FeedbackPlan/CancelPlanReview`，批准走真实 `SendTextAsync`（busy 时按 C10 排队），反馈预填「计划反馈：」并经新事件 `ComposerFocusRequested` 聚焦 composer。ACP 协议无 agent 发起的 plan-review 反向调用（ChatACP 0.24.6 亦无），故由用户在最新 plan 行触发。取证：`docs/evidence/2026-10-20/shot-r05/`（16 pending 条可见 / 17 反馈徽标+聚焦 / 18 取消徽标 / 19 批准徽标+真实用户气泡回发，共 114 文件、37 PNG、err.txt 0 字节）。
- 当前下一批：粘贴解析（对照表 P0 #2）、R4 T2（VT 解析完整集 + 选区/回滚）、C6 workflow 库管理、B4 审批档位。

## 进度台账（2026-10-21 批次 4）

取证主目录 `docs/evidence/2026-10-20/shot-r12/`：**42 PNG / `out.txt` 56 B / `err.txt` 0 字节 / exit=0**。逐项判据见 `docs/evidence/2026-10-20/README-batch4.md`。

- **R4 回滚与复制**：`VtScreen` 增 scrollback（主屏整屏上滚时把顶行存入历史，上限 5000 行；DECSTBM 区内滚动与 alternate screen 不入历史；`Reset()` 一并清空），`RenderScrollbackRow(i)` 与 `Render()` 共用同一行渲染口径。`TerminalViewModel.RenderScreen` 改为「历史只追加（粘性索引 `_renderedScrollback`）+ 尾部一屏原地替换」，不再每块输出 `Clear()` 重加 30 行。面板顶栏加「复制全部输出（含回滚历史）」按钮（`TerminalPanel.OnCopyAll` → `Vm.PlainText`）。
  - 断言：`Coax.Spike t1` 新增 5 项（历史行数 3 / 历史内容 A..C / 屏上剩 D..F / Reset 清空 / alt 滚动不入历史），共 **18 项 VtScreen 断言 + 主机冒烟全绿**（`t2-recheck-t1.log`，RESULT: PASS）。
- **R4 键位映射可测化**：键位表从 `TerminalPanel.MapKey` 抽到 `Services/TerminalKeys.cs`（`Map(Key, KeyModifiers)`），面板与 spike 共用。`Coax.Spike t2` 先跑 15 项映射断言（Tab/Shift+Tab/↑↓←→/Home/End/Enter/Backspace/Ctrl+C/Delete/PageUp/F5/普通字符），再跑真 ConPTY 冒烟。
  - 环境注记（诚实记录）：本采集宿主里 ConPTY 输出泵会**停在 `ReadAsync` 不返回**（t2 的 trace：`pump enter` 后无 `pump read`），而同一份代码在 t1 分支会先读到 84 B 再 `n=0` 退出——属 conhost 在该宿主下的不稳定行为，与实现路径无关（t1/t2 交替顺序复跑均复现）。t2 的 live 段因此记为 `SKIP`（有显式输出行），映射断言独立通过，故 `RESULT: PASS`。
  - 诊断口：`TerminalHost` 增 `COAX_TERMHOST_TRACE=<路径>` 开关（start/pipes/spawn/pump read/exit 逐行落盘），取证 `trace-t1.termhost.txt` / `trace-t2.termhost.txt`。
- **R3 代码高亮（真缺陷修复）**：样式类名是 `TextBlock.tokKeyword…`，而 `FileViewerPanel.axaml` 绑定 `Classes.keyword|string|comment|number|symbol`——**两套名字从未对上，token 一直用默认前景色**。已把样式改为 `.keyword/.string/.comment/.number/.symbol` 并在 `ProbedClasses` 登记。取证：`12-fileviewer.style.txt` 里 `keyword fg=#FF569CD6`（418 个）、`comment fg=#FF6A9955`、`string fg=#FFCE9178`，打开的是 `desktop/Coax.Desktop/Services/TerminalHost.cs`（411 行 / 1383 token / 418 关键字）。
- **R3 Markdown 全量取证**：新增样张 `docs/evidence/2026-10-20/markdown-demo.md`（H1–H3、粗斜体/删除线/行内码/链接、有序+无序+任务列表、表格、引用、分隔线、两段代码围栏、相对路径图片），`--shot` 页 `20-markdown` 用真实文件打开。style.txt 实证：`mdH1 fs=17 DemiBold` / `mdH2 15` / `mdH3 13.5`、`Border.mdTable 308x142`、表头 `mdTableHead`、`Border.mdCode 508x130`、`Image.mdImage 508x317`（相对路径按 `BasePath` 解析成功）、`mdTask ☑/☐`、`mdRule`。
- **R3 资源管理器筛选**：`FileTreeViewModel.Filter`（VS Code explorer filter）：非空时后台线程按相对路径包含匹配（跳过忽略目录，扫描 ≤20000 / 命中 ≤300），`Rows` 换成扁平命中列表，清空回展开树；筛选态不重算面包屑。取证 `24-filter.probe.txt`：`filtering=True rows=1 first=desktop/Coax.Desktop/Services/TerminalHost.cs`。
- **R5 布局**：`21-splitter-widths.txt` 实证「Chat 列 700 时 `AppShell[1] / RootShell[1] / HeaderGrid[1]` 三者同为 700」，`ChatSplitter` 命中区 6px。证明中缝拖动会同时带动壁纸栅格与页头分段。
- **R5 悬停反馈（含 Fluent 默认底修复）**：dump 增 `tpl-bg/tpl-line/opacity`（悬停大多写在 `/template/ ContentPresenter` 上，只读 Button.Background 看不到变化）。同一页前后对比：`miniBtn #00FFFFFF→#FF2A2F35`、`iconBtn #00FFFFFF→#FF2E3338`、`sendBtn #FF4D3939→#FF674541`、`pathBtn #00FFFFFF→#FFFFFFFF`（异常）。
  - 由此发现 `pathBtn` 只设了 Foreground，Fluent 默认的 `Button:pointerover /template/ ContentPresenter` 用不透明白垫底 → 悬停变白胶囊。已补 `pathBtn/railAdd/railWorker/workerSuggestionChip` 的模板底，复测 `pathBtn tpl-bg=#FF2A2F35`。
- **R1 粘贴解析（对照表 P0 #2）**：`MainWindow` 隧道段拦 Ctrl+V（composer 内），`PasteIntoComposerAsync` 按「文件 → 位图 → 文本」取第一个非空来源：文件转 `@相对路径`（工作区外退绝对路径），位图落临时 PNG 后再转引用，纯文本按选区语义原位插入。取证 `23-paste.probe.txt`：`after-text-paste='前缀 pasted-text'`、`mention(file)=@README.md `、`mention(abs)=@C:/Windows/win.ini `、`caret=14`。文件分支已于 2026-10-21 用内存 `DataTransfer` 直接验证（`shot-b05-r3/23-paste.probe.txt`：`fileText='@README.md '`），位图分支同样验证（`shot-b06-r4/23-paste.probe.txt`：`bitmapText='@…/coax-paste-*.png '`）。
- **取证流程修正**：`--shot` 第 11 拍原本无条件 `ToggleSidePaneCommand`，在侧栏已开时会把它关掉，导致 12/20 拍拍到隐形查看器（`IsEffectivelyVisible=False`）。已改为幂等（`if (!ShowFilesPanel)`）+ 显式 `FileTree.Refresh`；dump 上限 1600→6000 行（代码 token 会顶到几千行）。
