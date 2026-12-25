# 2026-12-24 COAX 界面文案英文化

> 状态：已完成

## 1. 范围

- 改为英文：COAX 自身界面 chrome —— 标签、按钮、菜单、上下文菜单项、工具提示、占位符、空态、状态行 / 状态胶囊、错误提示、toast、面板标题、设置项名与说明、文件对话框标题、编排卡片标题、diff 标注行号。
- 保持中文：发给 agent / LLM 的提示词与指令、会话流正文（用户 / 助手 / 系统行 / 压缩摘要）、发给会话的回合正文、写盘日志与诊断文本、MCP / CLI 工具名与描述、代码注释、用户数据（任务名、提交说明、渠道名）。
- 设置过滤同时接受中英关键词：英文标签与中文别名并列登记，中文搜索能力保留（`ViewModels/SettingsUi.cs`）。

## 2. 术语表

| 英文 | 中文含义 |
|---|---|
| Session | 会话 |
| Workspace | 工作区 |
| Worker | worker |
| Turn | 回合 |
| Snapshot | 快照 |
| Tool call | 工具调用 |
| Approval mode | 批准档位 |
| Write guard | 写守卫 |
| Reasoning effort | 推理强度 |
| Details pane | 右栏 |
| Source control | 源代码管理 |
| Workbench | workbench |
| Inspector | 检查器 |
| Spectate | 旁观 |
| Hunk | hunk |
| Subagent | 子代理 |

风格：按钮 / 菜单 / 表头 Title Case；说明文字 sentence case；标签末尾不加句号；长句压缩，不逐字直译。

## 3. 落点

- XAML：`Views/MainWindow.axaml`（约 345 处可见属性）、`MainWindow.Resources.axaml`、`App.axaml` 的 `sys:String` 资源，以及全部面板 XAML（Automation / Todo / Channels / FileTree / FileViewer / SourceControl / Terminal / LegacyTerminal / Vpn / AgentRun / QuickOpen / ContextUsage / AutomationTools、`Controls/WindowCaptionButtons.axaml`、`Controls/InlineConfirmBar.axaml`）。
- 视图模型与服务：会话流 / 侧栏 / 输入卡 / 状态栏 / 设置 / 历史 / TODO / 自动化 / Super agent / 检查器 / 工作台 / 源代码管理 / 通知渠道 / VPN / 文件树 / 快捷键（`ViewModels/**`、`Services/**` 中面向界面的字符串）。
- 菜单与对话框：会话流右键菜单（复制 / 全选 / 折叠 / 原始 Markdown）、文件与主题包选择对话框标题、终端命令历史空态、空内容占位。
- 状态与卡片：状态胶囊（Ready / Running / Error / Reclaimed / Taken over / Reconnecting / Recovering）、Super agent 状态行、编排卡片标题与固定状态、diff 标注行号（`Line 3` / `Lines 12–13`）。

## 4. 随文案同步的逻辑修正

- `Controls/JsonText.cs`：截断尾注由只认 `…（` 改为同时认 `…(`，恢复截断 JSON 的 `IsJson` 判定（`RowMemoryTests` / `RowRangeSemanticsTests` 回归根因）。
- `ViewModels/Composer/ComposerViewModel.cs`：图片计数改为 `1 image` / `N images` 单复数。
- `ViewModels/SettingsUi.cs`：全部分区过滤关键词补中文别名，避免英文标签化后中文搜索失效；安全相关条目（批准档位 / 写守卫 / 动效 / 自动继续 / 主会话创建锁 / agent 读终端 / 计算机操作 / 终端命令历史）逐条保留原中文关键词。
- `Services/TurnHistoryService.cs`：用户可见的 `Note`（暂停 / 冷却 / 非 Git 工作区 / 无法定位仓库根 / 队列超时 / status 输出不完整 / 影子仓库不可用 / 超时）英文化；内部 trace 日志保持中文。
- `ViewModels/MainWindowViewModel.Superagent.cs`：`TODO_LIMIT` 判定随 `TodoStore` 文案从 `Contains("上限")` 改为 `Contains("limit")`，避免错误码误判。
- `Services/SharedConfig.cs`：保存失败文案（损坏 / 隔离 / 锁超时 / 写入失败）英文化，这些文本直接显示在设置与 VPN 面板。
- `Views/MainWindow.UiProbe.cs`、`Views/AutomationPageView.axaml`：探针判定与预设按钮文案同步为英文，避开既有禁用词守卫。
- 截图取证发现 `&amp;#10;` 双转义（从 `&#10;` 批量替换 `&` 时引入）：`MainWindow.axaml` 3 处与 `TodoPageView.axaml` 1 处换行提示恢复单转义，避免字面显示 `&#10;`。
- 左栏内存读数 `内存占用 N MB` → `Memory N MB`；会话流分页按钮 `显示更早…` → `Show earlier messages`；Goal 键四态标签与提示、复核回路状态、派发会话回报悬停文案一并英文化，探针 SA5 判定同步。

## 5. 守卫测试

新增 `desktop/Coax.Desktop.Tests/UiEnglishGuardTests.cs`：

| 用例 | 覆盖 |
|---|---|
| `Xaml_Visible_Text_Is_English_Only` | `desktop/Coax.Desktop` 下全部 `.axaml`（排除 bin / obj），去掉 XAML 注释后不得含 CJK |
| `Display_Text_Sources_Are_English_Only` | `Services/SettingsText.cs`、`Services/ShortcutTable.cs`、`ViewModels/ShortcutCatalog.cs` 的字符串字面量不得含 CJK（注释除外） |

既有 `B3_8UiRefactorTests`（X02 术语与禁用词）、`SettingsPanelTests`（可见文案不直出实现术语）继续覆盖点击路径上的文案约束。

## 6. 验证

- 编译：`pwsh -File build.ps1 -Dev -Fast` → 0 Warning(s) / 0 Error(s)（2026-12-24 21:29）。
- 测试：`dotnet test desktop\Coax.Desktop.Tests` → **1540 / 0 通过**，Duration 3 m 27 s（2026-12-24 21:51 收尾轮）。此前各轮失败的断言（VPN 错误文案、SharedConfig 损坏 / 隔离 / 锁超时、设置 XAML 的 `primary` / `allow` 禁用词、diff 标注行号、`DispatchedSessionTracker` 回报悬停文案）已逐条修正。
- 零额度取证：`run.ps1 -Shot %TEMP%\coax-ui-english2 -ShotWait 25 -ShotExit -Quiet -Wait`（mock + 静默截图）；结果见 §7。

## 7. 截图取证结果

- 运行结果：`EXIT 0`，`png=115`，`err-bytes=0`，产物目录 `%TEMP%\coax-ui-english2`（`out.txt` 仅 `PROBE-STAGE evidence.start appMs=…` 一行）；关键文件已复制到 `docs/evidence/2026-12-24-ui-english/`（`00-main.png`、`00c-elicit-q1.png`、`00-main.style.txt`、`out.txt`）。
- 主窗口 `00-main.png` 目视：左栏 `Files / Automation / TODO queue / Notifications / Super agent`，空态 `Start a conversation`、三条建议 chip、输入占位 `Message Grok…`、右栏 `Workbench / Files`、`File Viewer / Double-click a file in the explorer…`、左栏内存读数 `Memory 233 MB`，未见中文。
- 布局树 `00-main.tree.txt` 无 CJK；样式转储 `00-main.style.txt` 唯一命中的隐藏 `AccessText`（`显示更早的消息`，0×0）已改为 `Show earlier messages`。
- 首轮取证发现两处真实缺陷并已修复：空态说明字面显示 `&#10;`（双转义）、左栏 `内存占用 233 MB`；第二轮 `00-main.png` 已确认换行正常、读数为 `Memory 233 MB`。

## 8. 未覆盖与风险

- `MainWindow.*Probe.cs` / `MainWindow.Evidence.cs` 中的中文 UI 断言未逐条同步；本轮只跑默认启动截图，未跑全部 `--shot` 场景；后续跑 `probe.ps1 -Full` 时如遇文案断言红灯，按新英文文案同步。
- 真实 `-Live` 会话未跑（本轮零额度）。
- 会话流系统行、压缩摘要、编排计划正文与日志仍为中文；这些属于「系统消息 / 工作内容」边界，若日后希望系统行也改英文，需要单独一轮并同步探针断言。

## 9. 代码拼接文案收口（2026-12-25）

XAML 与纯展示型 C# 文案由守卫测试覆盖，但由代码拼接、直接显示在界面上的字符串不在守卫范围内。本轮按落点逐处英文化，日志、发给 agent 的提示词、会话流正文、用户数据保持中文。

| 落点 | 内容 |
|---|---|
| `ViewModels/MainWindowViewModel.History.cs`、`SuperagentCommands.cs` | 归档 / 置顶 / 重命名 / 删除会话的 action 文案与 toast；会话计数 `N sessions` |
| `ViewModels/MainWindowViewModel.Inspector.cs`、`ComputerUse.cs` | workflow 新建 / 导入 / 另存 / 重命名 / 移动 / 删除 / 停止，`cron fired`，worker 完成，计算机操作检测 |
| `Services/AutomationService.cs`、`Automation/CronTargets.cs` | `Emit` 事件文案、跳过原因、turn / agent / 飞书推送状态、`DefaultTurnRunNowInput`、`EmptyTurnBody`、git 快照错误 |
| `Services/Orchestrator/**` | 编排卡片 detail、toast、计划校验错误、步骤跳过原因 |
| `Services/Todo/**`、`Superagent/SuperagentBoundTodoLifecycle.cs` | autopilot 阶段原因、阻塞原因、证据失败文案、占位符 |
| `Services/Notifications/FeishuChannelStore.cs` | 渠道校验错误、`Not configured` 与端点占位 |
| `Services/ConPtyApi.cs`、`Superagent/AnthropicMessagesChatClient.cs` | 终端后端回退明细、模型错误载荷 |
| `Controls/**`、`Views/**` | 自动化名（`Transcript, lines a–b of N`、`Heading N`）、灯箱关闭、确认条默认文案、JSON 树截断注、文件页签右键菜单、托盘菜单、终端搜索与粘贴提示、工作区打开失败提示 |

同步更新的测试断言：`SessionStreamViewModelTests`（未读文案）、`TranscriptPanelAutomationPeerTests`（自动化名与播报文本）。

验证：`build.ps1 -Dev -Fast` 0 警告 0 错误；`dotnet test` 过滤 UI 守卫、会话流、TODO、自动化、编排、Super agent 相关用例，首轮 409 项中 `TranscriptPanelAutomationPeerTests` 播报断言随文案更新后 421 项全部通过（`B3bRuntimeTests.Automation_Turn_Task_Fault_Is_Logged_And_Observed` 在并发下偶发时序抖动，单独重跑与最终整组重跑均通过）。
