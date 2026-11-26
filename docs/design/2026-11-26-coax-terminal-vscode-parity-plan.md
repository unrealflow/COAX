# Coax 终端对标 VS Code 全面补齐计划（2026-11-26）

文档性质：计划文档，含现状盘点、差距矩阵、分期任务、验收口径与取舍。本文不含实现。
对标基线：VS Code 内置终端的五篇官方文档（basics / advanced / appearance / profiles / shell-integration，2026-11 版）及其实际行为。
Coax 定位差异：Avalonia 桌面、终端是右栏页签、agent 原生（用户终端与 agent 运行记录分离）。这三条决定了部分能力需要换形态落地，也决定了不必照搬 VS Code 的扩展体系。

---

## 0. 结论

Coax 的终端已有可用基本盘：ConPTY 真 PTY、自写 VT 网格、多页签、agent 三条终端通道（执行、注册表、读取）。与 VS Code 的差距集中在四类：

1. 交互细节：字符级选择、列选择、多行粘贴、鼠标上报、右键菜单、滚动快捷键、bell、页签管理动作。
2. VT 与渲染完整度：光标、宽字符/emoji、更多 SGR、更多 CSI、超链接、链接检测、搜索形态、字体与光标设置。
3. shell 与 profile 体系：只探测 pwsh/powershell/cmd，固定 `-NoLogo -NoProfile -NoExit`，shell 集成只覆盖 pwsh 且默认关闭。
4. 多实例与布局：无分屏、无编辑器区终端、无跨窗口迁移、无进程级持久化。

ConPTY 后端从系统 `kernel32` 切到随包的 `conpty.dll` + `OpenConsole.exe`（默认，系统实现只作回退），作为 R0 的第一项地基。ConPTY 的行为随之固定在本应用发布的版本上，不再跟随用户 Windows 更新。

2026-11-26 用户反馈：当前右栏终端在持续输出、大回滚与多页签下卡顿明显。流畅度因此列为 P0 门槛，新增 R0.5 专项（与 R0 并行），并把帧时间、输入延迟、滚动/搜索耗时写进可量化验收（§1.1）。

补齐按 R0–R9 分期。R0–R2 是「用起来像终端」的门槛，R3–R5 是「效率对齐」，R6–R9 是「深度与差异化」。

---

## 1. 验收口径

分三层，每层有可判定的完成标准：

| 层 | 判定标准 | 覆盖期 |
| --- | --- | --- |
| 可用性 | 在真实窗口中完成常见终端任务，不需要外部终端兜底：跑 TUI（vim/htop/lazygit/fzf）、CJK 与 emoji、多行粘贴、鼠标操作、回滚查找、复制粘贴 | R0–R2 |
| 效率 | 与 VS Code 同任务的操作步数不高于 VS Code：链接跳转、命令导航、分屏、profile 切换、页签管理 | R3–R5 |
| 深度 | 重启/切窗口不丢工作；大输出与多页签下满足 §1.1 流畅度指标；agent 能读、能定位、能协作；可访问性达标 | R0.5、R6–R9 |

通用验收要求（沿用本仓既有做法）：

- 每个能力必须有 `Coax.Spike` 场景或 UI 探针输出，结论落在 `docs/evidence` 或 `.tmp` 探针文件里。
- 视觉/交互项在真实窗口截图验证，不以「代码已接」代替「效果已达成」。
- 既有 `agent-terminal`、`terminal-instances`、`terminal-title` 场景保持 PASS，作为回归门槛。
- 流畅度项必须给出 `terminal-perf` 的实测数值（P50/P95/最大值），「体感流畅」不算通过。

### 1.1 流畅度验收指标（R0.5 起生效）

基线机器：固定一台开发机，记录 CPU / 内存 / 显卡型号与 Windows 版本；同机跑 Windows Terminal 作为对照。首次测量记录实测值，之后按「不劣化超过 10%」做回归。

| 指标 | 目标（120×30，pwsh 7，本机） | 测量方法 |
| --- | --- | --- |
| 键入回显延迟 | P50 ≤ 30 ms，P95 ≤ 80 ms | 注入按键时间戳，量到对应字符出现在行集合/单元格的时间差 |
| 持续输出帧时间 | P95 ≤ 33 ms，最大 ≤ 100 ms | 逐帧统计 `RenderScreen` + 布局耗时；`seq 1 200000` 或 `yes` 持续 10 s |
| 大输出总耗时 | 1 MB 文本 ≤ 1.5 s 渲染完成 | 首字节到行集合稳定的时间 |
| Ctrl+C 中断响应 | ≤ 100 ms 停止刷屏 | 发送 `\x03` 到输出停止 |
| 滚动 / 翻页 | P95 ≤ 16.7 ms（scrollback 5000 行满） | 滚轮与 PageUp 连续 3 s 采样 |
| 搜索 | 5000 行子串 ≤ 100 ms；键入不阻塞 > 50 ms | 打开搜索，连续输入 10 个字符 |
| 窗口 resize | 每帧 ≤ 33 ms，无 > 300 ms 冻结 | 拖拽 2 s 采样 |
| 多实例 | 4 页签 + 1 条持续输出，主 UI P95 ≤ 33 ms | `terminal-perf` 并发场景 |
| 内存增量 | 单页签 5000 行 ≤ 80 MB；4 页签 ≤ 250 MB | 进程工作集前后差 |
| 空闲 CPU | ≤ 1%（光标闪烁开启 ≤ 2%） | 性能计数器 30 s 均值 |
| 新页签就绪 | 冷启动 ≤ 800 ms，热启动 ≤ 400 ms | 点击到提示符可见 |

阈值在首次基线后允许按硬件校准一次并写入本文；之后作为回归门槛。任一指标不达标，对应里程碑不算完成；R0.5 的验收即以上表全部达标为准。

---

## 2. VS Code 终端能力全景

按域列，作为差距矩阵的上界。标注「Coax 不适用」的项在 §8 说明。

| 域 | VS Code 能力 |
| --- | --- |
| 进程与 shell | 自动检测 profile（PowerShell 7、Windows PowerShell、cmd、Git Bash、WSL 发行版、NuShell、VS 开发者环境、Cmder、Cygwin、MSYS2）；`path`/`source`/`args`/`env`/`cwd`/`icon`/`color`/`overrideName`；默认 profile；automation profile；不安全的检测路径需显式确认；ConPTY 与自带 conpty.dll 可切换 |
| 实例与布局 | 多实例、页签（标题/描述/图标/颜色/分组/状态/动画）、页签重命名、拖拽排序、分屏（组）、页签拖到主区换组、Unsplit、编辑器区终端、终端编辑器多维布局、移动到新窗口、跨窗口拖拽、detach/attach |
| 会话与持久化 | 窗口 reload 重连进程并恢复内容；重启后 revive（按原环境重开，恢复 scrollback）；持久化 scrollback 行数可配；`hideOnStartup`/`hideOnLastClosed` |
| 渲染 | xterm.js + WebGL/DOM 双渲染器；GPU 加速开关；字体、字号、行高、letterSpacing、fontWeight、连字与 font-feature；光标形状/宽度/闪烁/失焦样式；最小对比度 4.5；Powerline/Nerd Font；自绘 box/block/braille 等约 800 字形；歧义宽度缩放；CJK 宽度（Unicode 6/11）；图片（Sixel/iTerm2） |
| 输入 | 按键转 VT、Ctrl+字母、Alt 组合、IME、bracketed paste、`sendSequence` 自定义序列、`sendSignal`、`commandsToSkipShell`、`sendKeybindingsToShell`、chord、mnemonic、Tab 宽度、Alt+点击移动光标、Ctrl+Space 建议 |
| 选择与剪贴板 | 字符/行/列（Alt）选择、双击选词、三击选行、`copyOnSelection`、多行粘贴警告、右键行为（copyPaste/paste/selectWord/nothing）、中键粘贴、拖入文件路径自动转义、复制为 HTML |
| 搜索 | Ctrl+F、正则、大小写、整词、命中高亮、上下跳、搜索框内计数 |
| 链接 | URL/URI、文件（`file:1:2`、`file:line 1, column 2`）、目录、word 链接、Ctrl+悬停、`Open Detected Link` 快速选择、扩展链接提供者、可点击的 OSC 8 |
| shell 集成 | 自动注入（bash/fish/pwsh/zsh、Windows 上 Git Bash 与 pwsh）、手动安装；质量等级 None/Rich/Basic；命令检测与退出码；命令装饰与概览标尺；命令导航（Ctrl+Up/Down、Shift 选输出）；命令 guide；sticky scroll；Quick Fix；最近命令；最近目录；cwd 检测；PowerShell 扩展键位 |
| 命令与提示 | 命令面板命令集（新建/杀死/重启/清屏/全选/固定尺寸/按内容宽度/最大面板）、Tab 完成建议（IntelliSense）、自动回复（autoReplies）、退出确认、子进程提示 |
| 可访问性 | 可访问缓冲区、屏幕阅读器、命令导航无障碍、失败音频提示、a11y 信号、高对比度、`terminal.integrated.tabs` 状态动画可关 |
| 性能 | 输出背压/流控（XON/XOFF）、渲染节流、scrollback 内存预算、GPU 渲染、pty host 独立进程 |
| 安全 | workspace trust 阻止终端自动执行、受限设置（env/cwd/conpty.dll）、不安全 profile 检测、多行粘贴警告、发送信号需显式配置 |
| 扩展与集成 | 扩展 API（sendText、onDidWriteTerminalData、link provider、profile provider）、Tasks 集成、debug 集成、Copilot 内联 chat、`#terminalSelection`/`#terminalLastCommand` 作为会话上下文 |

---

## 3. 现状盘点（代码证据）

### 3.1 已有能力

| 能力 | 位置 | 状态 |
| --- | --- | --- |
| ConPTY 真 PTY（当前为系统 `kernel32` 实现）、重启分代、输出泵、Resize、退出结算 | `Services/TerminalHost.cs:39-337` | 可用 |
| VT 网格：CSI 子集、SGR 16/256/truecolor、alternate screen、DECSTBM、DECAWM、5000 行回滚 | `Services/VtTerminal.cs` | 可用 |
| OSC 0/2 标题、OSC 7 / ConEmu 9;9 目录 | `Services/VtTerminal.cs:507-589` | 可用 |
| 行集合增量渲染、行级选择、整行子串搜索 | `ViewModels/TerminalViewModel.cs:247-357` | 可用 |
| 键盘直通、Ctrl 组合、Ctrl+C 复制/中断、Ctrl+V、Ctrl+Shift+F | `Views/TerminalPanel.axaml.cs:268-338`、`Services/TerminalKeys.cs` | 可用 |
| 多页签、跨工作区视图缓存、活动页签恢复 | `ViewModels/MainWindowViewModel.cs:2091-2233`、`Views/MainWindow.axaml.cs:6135-6171` | 可用 |
| 页签命名规则（标题→命令→cwd→序号） | `Services/TerminalTitleFormatter.cs` | 已实现，未接线 |
| agent 执行通道：`run_terminal` + ACP `terminal_*` | `Services/HostToolBridge.cs:416`、`Coax.Acp/GrokTerminalBridge.cs` | 可用 |
| agent 注册表、运行记录页、停止链路、输出合批 | `Services/AgentTerminals.cs`、`Views/AgentRunPageView.axaml` | 可用 |
| agent 读取用户终端（快照/历史） | `Services/TerminalSnapshots.cs`、`Services/Osc133.cs` | 可用 |
| 面板尺寸→字符网格换算 | `Views/TerminalPanel.axaml.cs:133-158` | 可用 |

### 3.2 差距矩阵

状态：`✅` 对齐、`◐` 部分、`✗` 缺失。

2026-11-26 用户报告：右栏终端卡顿严重。下表「输入回显」到「内存预算」一组把症状拆成可判定项；根因候选均带代码证据，运行时归因由 R0.5 的探针完成。此前文档只在 R2 任务 8 与 R7 里写了性能任务，差距矩阵与验收口径都没有单列流畅度，这是本次补充的重点。

| 能力 | 现状 | 证据 / 说明 | 状态 |
| --- | --- | --- | --- |
| 光标显示 | 无光标绘制 | `VtScreen` 维护 `_x/_y`，`Render()` 只出行/段；`?25` 被忽略 | ✗ |
| 宽字符 / emoji | 每 `char` 占一格 | `VtScreen.Put` 单格写入，无 wcwidth | ✗ |
| 组合字符 / 代理对 | 未处理 | 代理对会被拆成两格 | ✗ |
| SGR 完整度 | 粗体/下划线/反显 + 颜色 | 缺斜体（3）、删除线（9/29）、隐藏（8/28）、上划线（53/55）、双下划线（21） | ◐ |
| CSI 完整度 | 光标/擦除/滚动/插删字符 | 缺 IL/DL、REP、DECSCUSR、DECRQM/DECRST、IRM/DECOM、CHT/CBT | ◐ |
| 制表位 | 固定 8 | 无 HTS/TBC | ✗ |
| 鼠标上报 | 忽略鼠标模式 | `?1000/?1002/?1003/?1006` 被忽略，vim 鼠标不可用 | ✗ |
| 括号粘贴 | 忽略 `?2004` | 多行粘贴直接替换为 `\r`，无包裹、无警告 | ✗ |
| OSC 8 超链接 | 丢弃 | `HandleOsc` 只认 0/2/7/9 | ✗ |
| OSC 52 剪贴板 | 丢弃 | 程序无法写系统剪贴板 | ✗ |
| bell | 忽略 `\x07` | 无视觉/声音反馈 | ✗ |
| 字符级 / 列选择 | 行级选择 | `SelectLines(a,b)` + 行级 `IsSelected` | ◐ |
| 搜索形态 | 整行子串、忽略大小写 | `RefreshSearch` 用 `Contains(OrdinalIgnoreCase)`，命中整行 | ◐ |
| 右键菜单 | 无 | 面板未接 `PointerPressed` 右键分支 | ✗ |
| 滚动快捷键 | 仅滚轮 | PageUp/PageDown 被映射为 VT 序列发给 shell | ◐ |
| 多行粘贴警告 | 无 | `PasteClipboardAsync` 直接写入 | ✗ |
| 页签动态标题 | 静态「终端 N」 | `TerminalTabRow.Title` 为 `init` 只读；`TitleInputChanged` 无订阅者 | ◐ |
| 页签重命名/颜色/图标 | 固定图标、不可改名 | `DetailsTabRow` 有 `Title/Icon` 可观察，但没有编辑入口 | ◐ |
| 页签拖拽排序 | 无 | 页签条按集合顺序 | ✗ |
| 分屏 | 无 | 一条页签一个 `TerminalPanel`，宿主为 `Panel` | ✗ |
| 编辑器区终端 / 新窗口 | 无 | 终端只存在于右栏 | ✗ |
| profile 体系 | 固定探测 pwsh→powershell→cmd | `TerminalHost.ResolveShell`；无 args/env/source 配置 | ✗ |
| 启动参数 | 固定 `-NoLogo -NoProfile -NoExit` | 用户 profile（oh-my-posh 等）不加载 | ◐ |
| WSL / Git Bash / NuShell | 不支持 | 没有检测与启动路径 | ✗ |
| shell 集成覆盖面 | 仅 pwsh，默认关闭 | `Osc133.cs:330` 只生成 PowerShell 脚本；`terminal.history` 默认 false | ◐ |
| shell 集成协议 | OSC 133 子集 | 无 OSC 633、无 nonce、无 `Cwd` 属性、无 quality 标记 | ◐ |
| 命令装饰 / 导航 / sticky scroll | 无 | 历史数据已有，UI 未消费 | ✗ |
| 链接检测 / 点击 | 无 | 文本不可点击 | ✗ |
| 最近命令 / 最近目录 | 无 | `Osc133` 有 200 条内存历史，无 UI | ✗ |
| 字体/字号/行高/letterSpacing | 主题固定 | `TerminalPanel` 用 `CoaxFsMono` 与硬编码字体族 | ✗ |
| 光标样式设置 | 无 | 无 DECSCUSR 支持 | ✗ |
| 最小对比度 | 无 | 颜色直接来自 SGR | ✗ |
| 复制为 HTML / 拖入文件路径 | 无 | 剪贴板只有纯文本 | ✗ |
| 持久化 | 标题、活动下标、页签数量 | `LayoutStore.cs:84-87`；PTY 与内容不恢复 | ◐ |
| 重连 / revive | 无 | 重启即新 shell | ✗ |
| 跨窗口迁移 | 无 | 单窗口内工作区切换保留视图缓存 | ✗ |
| 输出背压 / 流控 | 用户终端无 | `AgentTerminals` 有 100 ms/4 KB 合批，用户终端直通 | ◐ |
| 输入回显 | 无度量、无合批 | `TerminalViewModel` 构造里每块输出 `_post(() => …)`；没有输入到显示的时间戳 | ✗ |
| 输出调度 | 逐块 Feed + RenderScreen | `DataReceived` 每块直接 `Feed` + `RenderScreen`，无 16 ms 合批与背压 | ✗ |
| 尾屏渲染 | 每次重建整屏行 | `RenderScreen()` 对 `_screen.Render()` 的每行 `new TerminalRow(ToLine(...))`，单行变化也替换整屏 | ✗ |
| 回滚区控件数 | 全量实体化 | `TerminalPanel.axaml` 的 `ItemsControl` 显式用 `StackPanel`；5000 行 × 每行多段 = 万级控件 | ✗ |
| 搜索开销 | 在渲染路径内全量扫描 | `RenderScreen()` 末尾 `if (SearchText.Length > 0) RefreshSearch()`，逐行 `Contains` | ✗ |
| Resize 开销 | 全网格重算 + 全行重建 | `Resize` → `_screen.Resize` → `RenderScreen`，拖拽期间每次尺寸变化都触发 | ◐ |
| 后台页签 | 不可见页签继续解析并刷新行集合 | `SyncTerminalHosts` 只隐藏视图，`DataReceived` 仍 `Post` + `RenderScreen` | ✗ |
| 性能探针 | 无 | 没有帧时间、输入延迟、滚动/搜索耗时、内存的量化输出 | ✗ |
| 内存预算 | 无 | scrollback 固定 5000 行、无字节上限，行对象与段对象长期驻留 | ✗ |
| PTY 进程隔离 | PTY 在 UI 进程 | `TerminalViewModel` 内 `new TerminalHost()` | ✗ |
| ConPTY 后端 | 固定 kernel32 | 无 conpty.dll 加载与回退；D2 目标为默认 `OpenConsole`、系统实现回退 | ✗ |
| 可访问性 | 无 | 无 a11y 缓冲、无信号、无高对比度适配 | ✗ |
| 设置入口 | 仅两个开关 | `terminal.snapshot` / `terminal.history` 写回 `agents.json` | ◐ |
| 安全 | 无 workspace trust 概念 | 终端启动即执行工作区无关的 shell | ◐ |

---

## 4. 架构决策点

### D1. VT 与渲染路线（最高优先级的决策）

| 方案 | 内容 | 优势 | 代价 |
| --- | --- | --- | --- |
| A. 继续自写 `VtScreen` + Avalonia 渲染（推荐起步） | 补 VT 能力、光标、宽字符、选择模型、脏行刷新 | 无新依赖；主题/缩放/输入法可完全控制；现有代码可渐进改造 | VT 完整度要靠自测矩阵堆；复杂 TUI 兼容性风险长期存在 |
| B. WebView + xterm.js | 内嵌 WebView2，前端用 xterm.js + addons（搜索/链接/图片/Unicode11） | 兼容性与功能密度最高；VS Code 同源实现 | 引入 WebView2 运行时依赖；输入法/焦点/拖拽与 Avalonia 集成成本高；主题同步、AOT 发布、离线安装都要重新验证 |
| C. 第三方 .NET 终端控件 | 引入成熟控件 | 省 VT 工作 | 目前没有与 Avalonia 生态匹配、维护活跃的选择；定制能力受限 |

决策建议：先走 A，把 R0–R2 做完；设触发条件——出现无法在两周内修好的 TUI 兼容问题，或需要图片协议/复杂超链接生态时，再评估 B。D1 的结论要写进 R0 的产出，后续各期按它排任务。

### D2. ConPTY 后端（默认 OpenConsole）

默认随包分发 `conpty.dll` + `OpenConsole.exe`（来自 microsoft/terminal 的 winconpty / OpenConsole 构建，固定版本，按 `win-x64`、`win-arm64` 分发）。系统 `kernel32` 的 `CreatePseudoConsole` 只作为回退，不再作为默认路径。

- 加载顺序：应用目录 `conpty\conpty.dll` → 同目录或 `x64\`/`arm64\` 子目录的 `OpenConsole.exe`；任一缺失、加载失败或版本不匹配时回退 `kernel32`。
- 开关：`COAX_CONPTY=dll|system`，默认 `dll`；`system` 仅用于诊断与应急。
- 诊断：启动日志记录实际实现（dll / kernel32）、conpty.dll 版本、OpenConsole 路径、host 进程 pid。
- 默认可用的扩展入口：`ConptyReparentPseudoConsole`（弹窗置前）、`ConptyClearPseudoConsole`（清屏同步）、`ConptyShowHidePseudoConsole`、`ConptyReleasePseudoConsole`、宽度/歧义宽度 flag。
- 分发：MIT 许可与第三方声明随包；`OpenConsole.exe` 必须与 `conpty.dll` 同目录（或架构子目录），否则 winconpty 会回退系统 conhost。
- 收益：ConPTY 行为跟随固定版本，不随用户 Windows 更新漂移；与 Windows Terminal、VS Code 使用同一实现，VT 约定与宽度规则有共同基准。
- 升级策略：每个里程碑评估一次 microsoft/terminal 稳定版；升级需跑 `terminal-conpty` 与 TUI 矩阵，版本号写入发布说明与诊断输出。

### D3. PTY 进程模型

首版继续在 UI 进程内，R7 评估独立 pty host（子进程 + 命名管道，协议与 `node-pty` 的 socket 转发同构）。触发条件：单条刷屏命令导致界面掉帧、或需要跨窗口共享会话。

### D4. shell 集成协议

以 OSC 133 为主、兼容 OSC 633（`A/B/C/D/E/P`）与 iTerm2 的 `1337`；增加 nonce 防伪；`P` 属性至少支持 `Cwd`、`IsWindows`、`HasRichCommandDetection`。注入方式分三层：启动参数注入（pwsh `-EncodedCommand`，已有）、环境变量 + rc 脚本（bash/Git Bash）、手动安装入口。质量等级 `None/Basic/Rich` 要能展示。

### D5. profile 数据模型

新增 `TerminalProfile`（Id/Name/Path/Source/Args/Env/Cwd/Icon/Color/OverrideName/IsDefault），持久化位置建议独立文件 `~/.chatacp/coax-terminal.json`，与 `agents.json` 解耦；设置面板读写同一份。`source` 仅用于 PowerShell/Git Bash 的探测；不安全路径需显式确认。

### D6. 持久化边界

布局清单扩展：分屏树、每 pane 的 profile、cwd、scrollback 行数上限。首版只恢复「文本 + 光标位置 + 布局」，不做 VT 状态序列化；进程 reconnection 依赖 R6 的 attach 方案，进程 revive 作为独立开关。

---

## 5. 分期计划

规模定义：S ≤ 2 人日，M 3–5 人日，L 6–10 人日，XL > 10 人日（粗估，按验证结果调整）。

### R0 地基与门槛（M1）

目标：把后续各期都要用的底座先立起来，避免每期重复改同一处。

任务：

1. `Services/ConPtyApi.cs`：把 `TerminalHost` 里的 P/Invoke 抽成可加载 API 表；默认加载随包的 `conpty.dll`（`ConptyCreatePseudoConsole` / `ConptyResizePseudoConsole` / `ConptyClosePseudoConsole`），失败回退 `kernel32`；`COAX_CONPTY=dll|system` 应急开关；启动日志记录实现、dll 版本、OpenConsole 路径。发布脚本按 `win-x64`/`win-arm64` 带 `conpty\conpty.dll` 与 `conpty\OpenConsole.exe`，缺失时回退并告警。落点：`Services/TerminalHost.cs`、`desktop/publish.ps1`、`Coax.Desktop.csproj`。
2. `TerminalStartOptions`：`ShellPath/Args/Env/Cwd/Cols/Rows/InitScript/Utf8` 收口，替代 `Start(cwd, shellOverride, initScript)` 的位置参数。落点：`Services/TerminalHost.cs`、`ViewModels/TerminalViewModel.cs:146`。
3. 光标模型：`VtScreen` 暴露 `CursorX/CursorY/CursorVisible/Shape/Blink`，`Render()` 附带光标信息；`TerminalRow` 增加行内光标位置。落点：`Services/VtTerminal.cs`、`ViewModels/TerminalViewModel.cs`、`Views/TerminalPanel.axaml`。
4. 选择模型升级：把行级选择换成 `(row, col)` 锚点 + 范围，`SelectedText` 支持字符级与列选择（列选择可放 R1）。落点：`TerminalViewModel.SelectLines` → `Selection` 结构。
5. 输入路由收口：`TerminalPanel` 的键盘/文本/粘贴分支抽到 `Controls/TerminalInputRouter.cs`，为 R1 的鼠标与粘贴模式留接口。
6. VT 自检探针：`Coax.Spike terminal-vt` 输出序列覆盖矩阵（已支持/部分/缺失），作为 R2 的清单与回归。落点：`Coax.Spike` 新场景。

验收：光标可见；字符级选择可复制；`terminal-vt` 报告生成；默认后端为 `conpty.dll` + `OpenConsole.exe`（诊断可见 dll 版本与 host 路径）；临时改名 `OpenConsole.exe` 后自动回退 `kernel32` 且日志可见；`agent-terminal`/`terminal-instances` 仍 PASS。

规模：L。依赖：无。

### R0.5 流畅度专项（P0，与 R0 并行）

目标：先把「卡顿严重」变成可度量、可回归的问题，并修掉低风险高收益的根因；后续各期在达标基线上叠加功能。

任务：

1. 探针先行：`Coax.Spike terminal-perf`，输出 §1.1 全部指标（JSON + 摘要），带基线机器信息与同机 Windows Terminal 对照。落点：`Coax.Spike` 新场景、`Services/StartTrace.cs`（帧计时）。
2. 输出合批：`TerminalHost.DataReceived` 进环形缓冲，UI 线程每 16 ms 取一批 `Feed` + 一次 `RenderScreen`；空闲立即刷；控制字符（`\x03`）与用户输入不走合批。落点：`TerminalViewModel` 构造、`TerminalHost`。
3. 增量渲染：`VtScreen.Render()` 附带行签名（文本 + 样式哈希），只替换签名变化的行；回滚区追加复用行对象。落点：`Services/VtTerminal.cs`、`TerminalViewModel.RenderScreen`。
4. 视图虚拟化：终端行容器改为虚拟化面板（`ListBox`、`ItemsRepeater` 或自定义虚拟化 `Panel`），只实体化视口 ± 1 屏；Avalonia 的 `ItemsControl` 默认 `StackPanel` 不虚拟化。落点：`Views/TerminalPanel.axaml`。
5. 搜索移出渲染路径：只在搜索条打开时计算，按行缓存，输入 debounce 100 ms；命中标注只做可见行。落点：`TerminalViewModel.RefreshSearch`、`TerminalPanel`。
6. 行内控件降数量：每行从 `Border + ItemsControl + N×TextBlock` 改为单次文本布局（`TextBlock.Inlines` 或自定义 `TextLayout` 绘制），同色段合并。落点：`TerminalPanel.axaml`、`Controls/CoaxTextRender.cs`（评估复用）。
7. 后台页签节流：不可见页签只解析屏幕、不刷新行集合，切回时一次性同步；或把刷新降到 4 Hz。落点：`TerminalViewModel`、`MainWindow.axaml.cs:6135`。
8. 背压与内存：输出速率超阈值时合并中间帧（保留最终屏）；scrollback 增加字节上限（如 8 MB/页签）与行数上限，超出从头部丢弃。落点：`VtTerminal`、`TerminalViewModel`。
9. 回归门槛：`terminal-perf` 进入每次改动必跑场景；§1.1 不达标不允许合入后续性能相关改动。

验收：§1.1 全部指标达标；`terminal-perf` 报告落盘；同机 Windows Terminal 对照不劣于 1.5 倍（同指标）。规模：L（若走自定义虚拟化面板则 XL）。依赖：R0（探针可用即可并行）。

### R1 交互补齐（M1）

目标：常见终端操作不再需要外部终端兜底。

任务：

1. bracketed paste：解析 `?2004` 状态；粘贴时按状态包裹 `ESC[200~ … ESC[201~`；多行粘贴警告（可配）；`ignoreBracketedPasteMode` 开关。落点：`VtTerminal.HandleOsc` 之外的 CSI 私有模式、`TerminalPanel.PasteClipboardAsync`。
2. 鼠标上报：`?1000/?1002/?1003/?1006/?1015` 状态；SGR 编码上报（按下/释放/移动/滚轮）；Alt 强制本地选择；焦点上报 `?1004`。落点：`VtTerminal`、`TerminalPanel.OnPointer*`、`Services/TerminalKeys.cs`。
3. 右键菜单：复制/粘贴/全选/清屏/查找/重启/关闭页签；行为可配（copyPaste/paste/selectWord/nothing）。落点：`Views/TerminalPanel.axaml(.cs)`、`Themes/MainWindowStyles.axaml`。
4. 滚动：PageUp/PageDown/Shift+PageUp/PageDown/Ctrl+Home/End 在回滚区滚动，条件为 `!MouseMode` 且不在 alternate screen；滚轮平滑与速度设置。落点：`TerminalPanel`、`TerminalViewModel`。
5. 剪贴板与键位：Ctrl+Shift+C/V、Shift+Insert、Ctrl+A 语义（选择全部 vs 发给 shell）、Ctrl+U/K/W 直通、`sendSequence` 配置入口。落点：`TerminalKeys`、`MainWindowViewModel` 键位分区。
6. bell：视觉 bell（页签闪铃 + 状态图标）、可选声音；`bellDuration`。落点：`VtTerminal` 事件、`DetailsTabRow`。
7. 页签管理：重命名（双击/右键）、颜色、图标、拖拽排序、关闭确认（有子进程时）、关闭其余/右侧。落点：`MainWindowViewModel`、`Views/MainWindow.axaml` 页签条、`DetailsTabRow`。
8. 页签动态标题：订阅 `TitleInputChanged`，按 `TerminalTitleFormatter` 重算，节流刷新；写回布局清单时保留用户重命名优先。落点：`TerminalViewModel`、`MainWindowViewModel.RefreshDetailsTabs`、`LayoutStore`。
9. 快捷键总表：`Ctrl+Shift+5` 分屏（R4 前先留命令）、`Ctrl+Shift+T` 新建、`Ctrl+Tab` 切换、`Ctrl+Shift+W` 关闭；终端聚焦时窗口级快捷键让位规则扩展。

验收：vim 鼠标可用；粘贴多行有警告且 bracketed paste 生效；右键菜单可用；PageUp 能回滚；页签可改名/拖动/关闭确认；标题随 OSC 变化。规模：L。依赖：R0。

### R2 VT 与渲染完整度（M2）

目标：TUI、CJK、颜色与光标达到「与 Windows Terminal 同任务无明显差异」。

任务：

1. 宽字符与组合字符：内置 wcwidth 表（Unicode 11/15 可配），代理对合并，零宽连接与变体选择符，双宽字符占两格并记录续格。落点：`Services/VtTerminal.cs`（Cell 增 `Width`/`IsContinuation`）、`TerminalViewModel` 渲染。
2. 光标：形状（block/line/underline/outline）、闪烁、失焦样式、DECSCUSR（`CSI Ps SP q`）、`?25` 显隐、软光标与硬件光标两种呈现。落点：`VtScreen`、`TerminalPanel` 行模板。
3. SGR 补齐：斜体、删除线、隐藏、上划线、双下划线、`21/53/55`、默认前景/背景、`SGR 0` 完整复位；`drawBoldTextInBrightColors` 语义。落点：`VtTerminal.ApplySgr`。
4. CSI 补齐：IL/DL（`L/M`）、REP（`b`）、CHA/VPA/HPA（`G/d/`` ` ``）、CNL/CPL（`E/F` 已有部分）、SU/SD（`S/T` 已有）、IRM（`4h/l`）、DECOM（`?6`）、DECRQM/DECRST（`?$p`）、HTS/TBC（`H/g`）、DECALN（`#8`）。落点：`VtTerminal.ParseCsi`。
5. OSC 补齐：OSC 8 超链接（记录区间与 URI）、OSC 52 剪贴板（受开关与确认）、OSC 10/11 前景/背景查询、OSC 4 调色板、OSC 104 重置、OSC 1337 SetMark。落点：`VtTerminal.HandleOsc`。
6. 主题与对比度：16 色跟随主题、256/truecolor 不变、最小对比度（默认 4.5，可关）、`drawBoldTextInBrightColors`。落点：`TerminalViewModel.BrushOf`、`ShellTheme`。
7. 字体与排版设置：fontFamily/fontSize/lineHeight/letterSpacing/fontWeight，单元格测量缓存，DPI 变化重算网格。落点：`TerminalPanel.ApplyGridSize`、设置模型。
8. 渲染性能：脏行刷新（只重建变化的 `TerminalRow`）、输出合批（16 ms 帧）、`ItemsControl` 虚拟化复核、回滚区惰性渲染。落点：`TerminalViewModel.RenderScreen`、`TerminalPanel`。
9. OpenConsole 增强（默认后端已就绪）：`ConptyClearPseudoConsole` 接清屏、`ConptyReparentPseudoConsole` 接主窗口、`ConptyShowHidePseudoConsole` 接窗口状态、`ConptyReleasePseudoConsole` 接会话结束、宽度/歧义宽度 flag 接设置；回退到 `kernel32` 时这些入口按能力探测跳过。

验收：`terminal-vt` 覆盖矩阵达标；vim/htop/lazygit/fzf 截图对比；CJK 表格与 emoji 对齐；`yes` 压测下 UI 不掉帧。规模：XL。依赖：R0。

### R3 搜索、链接与命令（M2）

目标：从「看输出」升级到「在输出里工作」。

任务：

1. 搜索升级：单元格级高亮、正则、大小写、整词、命中计数与上下跳、搜索框停靠位置可选。落点：`TerminalViewModel.Search*`、`TerminalPanel` 搜索条。
2. 链接检测：URL/URI、`file:line:col`、目录、word 链接；Ctrl+悬停下划线；Ctrl+点击打开（文件进 Coax 的 FileViewer，URL 走系统浏览器）；`Open Detected Link` 快速选择。落点：新增 `Services/TerminalLinks.cs`、`TerminalViewModel` 行片段带链接区间、`TerminalPanel` 点击命中。
3. OSC 8 点击：与链接检测共用打开逻辑。
4. shell 集成扩展：Git Bash（`bash.exe` + `--init-file` 或 `BASH_ENV`）、WSL（`wsl.exe` 内注入）、pwsh 保持；OSC 633 兼容；nonce；质量等级展示。落点：`Services/Osc133.cs`、新增 `Services/ShellIntegrationScripts.cs`、`TerminalHost.Start` 的 init 参数。
5. 命令装饰：左侧成功/失败标记、滚动条概览标尺、命令 guide、点击重跑/复制输出。落点：`TerminalViewModel` 命令索引、`TerminalPanel` 行模板、`Themes`。
6. 命令导航：Ctrl+Up/Down 跳命令、Shift+Ctrl+Up/Down 选输出、sticky scroll。落点：`TerminalPanel` 键位、`ScrollViewer` 定位。
7. 最近命令 / 最近目录：数据源为会话历史 + 磁盘历史（`Get-History`/`~/.bash_history`），Alt 仅写入不执行。落点：新增 `Services/RecentCommands.cs`、`TerminalPanel` 浮层。

验收：链接可跳转；命令导航与装饰与 VS Code 截图对照；最近命令可选择执行。规模：L。依赖：R2。

### R4 多实例与布局（M3）

目标：终端成为可编排的工作面。

任务：

1. 分屏：`SplitNode`（水平/垂直/叶子），每个叶子一个 `TerminalViewModel`；分屏/关闭/切换焦点/调整比例；`Ctrl+Shift+5`、Alt+方向；分屏 cwd 继承（workspaceRoot/initial/inherited）。落点：新增 `ViewModels/TerminalLayout.cs`、`MainWindowViewModel`、`MainWindow.axaml` 容器、`LayoutStore`。
2. 编辑器区终端：主区新增「终端编辑器」kind，可与文件页签并列；`TerminalPaneTemplate` 复用。落点：`MainWindowViewModel.DetailsTabKind` 扩展、`MainWindow.axaml` 主区。
3. 新窗口与迁移：多窗口承载同一工作区；窗口间拖拽/命令迁移（依赖 R6 attach）。
4. 页签组：组命名、组内切换、组装饰。
5. 固定尺寸与按内容宽度：`Set Fixed Dimensions`、`Toggle Size to Content Width`。落点：`TerminalHost.Resize` 调用侧。

验收：两条终端可并排；布局重启后恢复；分屏各自独立 PTY；编辑器区终端可拖动。规模：L。依赖：R1（页签管理）、R2（渲染）。

### R5 profile 与设置（M3）

目标：不同 shell 与不同启动方式都能在 Coax 里开箱使用。

任务：

1. `TerminalProfiles` 检测：pwsh 7、Windows PowerShell、cmd、Git Bash、WSL 发行版（`wsl -l -q`）、NuShell、VS 开发者环境；不安全路径标记。落点：新增 `Services/TerminalProfiles.cs`。
2. profile 配置与持久化：`coax-terminal.json`；`path/source/args/env/cwd/icon/color/overrideName`；变量替换（`${env:...}`、`${workspaceFolder}`、`${cwd}`）。落点：`Services/TerminalProfiles.cs`、`Services/SharedConfig.cs`、`LayoutStore`。
3. 新建终端的 profile 下拉、默认 profile、按 profile 新建快捷键、profile 删除（`null`）。
4. 启动参数策略：保留用户 profile（去掉默认 `-NoProfile`）、登录 shell 选项、`-NoLogo` 可配；`TERM_PROGRAM=coax`、`COLORTERM`、`TERM` 与 UTF-8 代码页（`chcp 65001` 或 `SetConsoleOutputCP`）。
5. 设置面板：终端页（字体/字号/行高/光标/滚动/对比度/粘贴警告/鼠标/ConPTY 后端（默认 OpenConsole，可切系统）/shell 集成/agent 读取）。落点：`Views/MainWindow.axaml` 设置浮层、`MainWindowViewModel`。
6. 安全：workspace trust 对齐（受限模式不自动执行工作区来源的 profile 脚本）、受限设置、不安全 profile 确认。

验收：Git Bash 与 WSL 可开；默认 profile 持久化；设置改动即时生效；受限模式行为符合预期。规模：L。依赖：R1、R2。

### R6 持久化与会话（M4）

目标：切窗口、重启、崩溃后工作不丢。

任务：

1. 布局持久化扩展：分屏树、profile、cwd、scrollback 上限、活动 pane。落点：`LayoutStore`。
2. 进程 reconnection：窗口 reload / 切工作区时保留 PTY（当前视图缓存已保留，需确认 `TerminalHost` 生命周期不被 `Shutdown` 误杀）；跨窗口 attach/detach（`ConptyPackPseudoConsole` + 命名管道或共享内存转发）。落点：`TerminalHost`、新增 `Services/TerminalSessionBroker.cs`。
3. 进程 revive：重启后按 profile 重开，恢复 scrollback 文本与光标行；可配。
4. 崩溃恢复：记录 PTY 退出来源（进程退出/宿主退出/崩溃），下次启动提示恢复。
5. 退出确认与后台会话：关窗时若有运行中子进程，按设置确认；`hideOnStartup`/`hideOnLastClosed` 等价设置。

验收：重启后布局与文本恢复；跨窗口迁移一条运行中的终端；关窗确认生效。规模：XL。依赖：R4、R5。

### R7 性能与稳定性（M4）

目标：在 R0.5 已达标的基础上做规模化与长时间稳定性。

任务：

1. 输出背压深化：R0.5 的帧合批之上，加 PTY 读取与 UI 解耦、XON/XOFF 流控（可配）、极端速率下的跳帧策略。落点：`TerminalHost.PumpOutputAsync`、`TerminalViewModel`。
2. 独立 pty host（评估后实施）：子进程 + 命名管道，协议含 create/resize/write/close/exit；UI 进程只消费。落点：新增 `Coax.TerminalHost` 项目或 `Services/PtyBroker`。
3. 内存预算复核：R0.5 的 scrollback 字节上限之上，复核多页签/多分屏总预算、brush 缓存上限、`AgentTerminals` 的 64 KB/2 MB 口径。
4. 压测：`yes`、`Get-ChildItem -Recurse`、`git log -p`、多分屏并发；指标为 UI 帧时间、内存、CPU，阈值沿用 §1.1 并加「连续 30 分钟不劣化」。
5. 诊断：`/health` 风格终端诊断（实际后端 dll/system、OpenConsole 路径与 pid、PTY pid、网格、队列深度、帧时间直方图）。

验收：压测下满足 §1.1；30 分钟稳定性无内存增长趋势；诊断可定位「无输出/卡顿」。规模：L。依赖：R0.5、R2。

### R8 agent 深度（M5，COAX 特色）

目标：把「agent 能看见终端」升级为「agent 与终端协作」。

任务：

1. 上下文工具扩展：`terminal_selection`（当前选中）、`terminal_last_command`（命令 + 退出码 + 输出）、`terminal_cwd`；沿用 `terminal.snapshot` 开关与作用域规则。落点：`HostToolBridge`、`TerminalSnapshots`。
2. 受控写入：`terminal_send`（默认关，需审批；只允许写入用户当前页签，落盘审计）。落点：`HostToolBridge`、`TerminalViewModel.SendRaw`、审批 UI。
3. 失败联动：命令失败时，终端行旁的 Quick Fix 提供「让 agent 解释/修复」，把命令 + 输出作为上下文送入会话。落点：`TerminalViewModel` 命令标记、`MainWindowViewModel` 会话。
4. 输出选中 → 会话：右键/快捷键把选中文本加入输入框（`@terminal` 等价物）。落点：`TerminalPanel`、`MainWindowViewModel.MentionPath` 同类实现。
5. agent 运行页与终端页联动：从运行记录跳到对应终端/命令位置；agent 用用户终端执行时的隔离策略单列决策。

验收：agent 能读取选中与最近命令；`terminal_send` 受审批且可审计；失败 Quick Fix 可把上下文送入会话。规模：L。依赖：R3。

### R9 可访问性与国际化（M5）

目标：可被屏幕阅读器使用；CJK 与 emoji 在各类 shell 下稳定。

任务：

1. 可访问缓冲：把屏幕行暴露为文本提供者，支持按行/按命令导航（Alt+F2 等价）。
2. a11y 信号：命令成功/失败、bell、搜索无命中；高对比度主题适配。
3. 宽度设置：`unicodeVersion`（6/11/15）、`ambiguousIsWide`、`rescaleOverlappingGlyphs` 等价项。
4. 键盘可达性：所有终端动作有命令与快捷键；焦点环与 Tab 顺序复核。

验收：Narrator 手动走查；CJK/emoji 矩阵通过。规模：M。依赖：R2。

---

## 6. 测试与验证

| 类型 | 内容 | 落点 |
| --- | --- | --- |
| 单元/探针 | VT 序列覆盖矩阵、按键映射、粘贴包裹、链接解析、wcwidth、profile 解析、布局序列化、ConPTY 后端加载与回退、流畅度指标（帧时间/输入延迟/滚动/搜索/内存） | `Coax.Spike`：`terminal-vt`、`terminal-input`、`terminal-links`、`terminal-profiles`、`terminal-layout`、`terminal-persist`、`terminal-conpty`、`terminal-perf` |
| 集成 | 多页签/分屏各自独立 PTY、重启后恢复、跨窗口迁移、agent 三通道 | `Coax.Spike`：扩展 `terminal-instances`、`agent-terminal` |
| UI 探针 | 截图 + probe.txt：光标、选择、右键菜单、搜索高亮、分屏比例、页签状态 | `.tmp/coax-shot*` 沿用 |
| 真机 | vim/htop/lazygit/fzf/ssh、Git Bash、WSL、CJK/emoji、IME（微软拼音）、多显示器 DPI | 手动 + 截图 |
| 压力 | `yes`、递归列目录、大 `git log`、多分屏并发 | R0.5 / R7 场景 |

回归门槛：`agent-terminal`、`terminal-instances`、`terminal-title`、`terminal-perf` 必须保持 PASS；每个里程碑补一条对应场景。

---

## 7. 风险与取舍

| 风险 | 影响 | 应对 |
| --- | --- | --- |
| 自写 VT 的长期成本 | 复杂 TUI 兼容问题持续出现 | R0 用覆盖矩阵量化；D1 设切换 xterm.js 的触发条件 |
| Avalonia 输入/IME 与终端键位冲突 | 中文输入、Ctrl 组合异常 | R0 输入路由收口；真机 IME 用例纳入每期验收 |
| OpenConsole 版本与分发 | dll/host 缺失或版本不匹配导致静默回退，行为与预期不一致 | 版本固定 + 启动自检 + 诊断标识 + `COAX_CONPTY` 应急开关；发布前校验 `conpty\` 目录 |
| 分屏与多窗口的内存/句柄 | 多 PTY 常驻 | R7 内存预算；关窗/切工作区的生命周期用例 |
| 持久化引入崩溃恢复复杂度 | 句柄泄漏、僵尸进程 | R6 先做文本恢复，attach 单独开关；退出路径统一结算 |
| 设置项膨胀 | 配置文件与 UI 失控 | D5 独立 `coax-terminal.json`；设置分组与默认值表 |
| 性能优化引入行为回归（输出顺序、Ctrl+C 即时性、滚动贴底） | 合批/跳帧/虚拟化改变时序 | 合批只合并显示帧，输入与信号直通；探针覆盖单行输出、中断、滚动；功能场景与 `terminal-perf` 同跑 |
| agent 写入终端的安全边界 | 误执行、越权 | 默认关闭 + 审批 + 审计 + 作用域限定 |

---

## 8. 不做 / 延后

| 项 | 理由 |
| --- | --- |
| 扩展 API 与第三方 profile/link provider | Coax 是单产品桌面端，没有插件生态需求 |
| Tasks / debug 集成 | 与 Coax 的 agent 编排重叠，后续按实际场景设计 |
| 远程开发、SSH 会话托管 | 当前定位本地桌面；如需要，走 agent 的远程通道 |
| Sixel / iTerm2 图片 | 依赖渲染层升级（D1 方案 B），当前优先级低 |
| 本地回显（remote latency 补偿） | 无远程终端场景 |
| Copilot / `@terminal` chat 参与者 | Coax 有自己的会话与工具通道，R8 用等价能力实现 |
| winpty 回退 | 目标 Windows 版本已满足 ConPTY 要求 |
| 终端录制与回放 | 与 R6 持久化部分重叠，单列需求再排 |
| 完整 VT 状态序列化 | 首版只恢复文本与光标；状态序列化成本高、收益低 |

---

## 9. 实施顺序与里程碑

```
R0 地基 ──► R0.5 流畅度 ──► R1 交互 ──► R2 VT/渲染 ──► R3 搜索/链接/命令 ──► R5 profile
                               │                              │
                               └──────► R4 布局 ◄─────────────┘
                                            │
                                            ├──► R6 持久化 ──► R7 性能
                                            └──► R8 agent 深度 ──► R9 无障碍
```

| 里程碑 | 内容 | 规模合计（粗估） |
| --- | --- | --- |
| M1 | R0 + R0.5 + R1 | L + L（或 XL） + L |
| M2 | R2 + R3 | XL + L |
| M3 | R4 + R5 | L + L |
| M4 | R6 + R7 | XL + L |
| M5 | R8 + R9 | L + M |

排期建议：M1 先做 R0.5（探针 + 输出合批 + 增量渲染 + 视图虚拟化），卡顿是当前第一痛点，交互项在其上叠加；R1 落「光标 + 字符级选择 + bracketed paste + 鼠标 + 页签动作」；M2 用 `terminal-vt` 矩阵驱动，避免「凭感觉补序列」；M3 的 profile 与布局可以并行；M4 的持久化先做文本恢复，attach 与 pty host 各自独立开关；M5 与 agent 主线合并排。

---

## 10. 开放决策（需确认）

1. D1 路线：先自写补齐，还是直接上 WebView + xterm.js（影响 R2 的全部任务形态）。
2. 是否接受新增 `coax-terminal.json` 作为终端配置载体（D5）。
3. 分屏首发形态：仅水平/垂直二分，还是做任意网格（影响 R4 的布局模型）。
4. 持久化首发范围：仅布局 + 文本，还是同时做跨窗口 attach（影响 R6 规模）。
5. agent 写入终端是否进入近期范围（R8 的 `terminal_send` 需要审批 UI 与审计落点）。
6. 流畅度基线机器与阈值：§1.1 的目标值按开发机还是用户机校准，决定 R0.5 的验收口径。
