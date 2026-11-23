# Coax 桌面端缺陷审查与修复记录（2026-11-19）

审查对象：`D:\SDK\COAX`（Avalonia 12 桌面客户端，`Coax.Desktop`，net9.0）。
审查基准：当前主流 Agent 桌面客户端（ChatACP / VS Code 侧栏、dsh、Cindy、ZCode）的交互规格。
本文分两段：**A 段是需要你逐条批准后才实施的功能缺失**；**B 段是已直接实施的性能 / 外观 / 重构 / 优化项**，附根因与验证证据。

---

## 0. 审查方法与证据

### 0.1 静态审查

- 逐文件核查 `desktop/Coax.Desktop`（88 个 `.cs`/`.axaml` 源文件，2.43 MB，不含 `bin`/`obj`）。
- 重点：`Views/MainWindow.axaml.cs`（8144 行）、`ViewModels/MainWindowViewModel.cs`（9784 行）、`Views/MainWindow.axaml`（3656 行）、`Themes/CoaxControls.axaml`、`Services/*`。
- 列几何、输入卡适配、侧栏覆盖、工作台导航四条链路逐行读到方法级。

### 0.2 真实运行截图测试（零配额）

命令（Release，`--mock`，113 个脚本化场景）：

```powershell
pwsh -NoProfile -File run.ps1 -Dev -Configuration Release -NoBuild `
  -Shot D:\SDK\COAX\.tmp\shot-audit-1119 -ShotWait 45 -ShotExit -Quiet -Wait
```

结果：`EXIT 0`，`SHOT ... png=113 err-bytes=0`，耗时约 275 s。

证据目录 `D:\SDK\COAX\.tmp\shot-audit-1119\`：

| 类别 | 文件 |
| --- | --- |
| 截图 | 113 张 `*.png` |
| 可视树 / 样式快照 | 同名 `*.tree.txt`、`*.style.txt` |
| 行为探针 | `41-layout.probe.txt`、`47-probe.txt`、`48-composer-resize.probe.txt`、`50-layout-interactions.probe.txt` |
| 性能探针 | `99-perf.probe.txt` |

截图通过 `chatacp-tools view_image` 逐张目视核对，像素级交叉验证用 Pillow 采样（脚本放在 `%TEMP%`，不落仓库）。

### 0.3 结论摘要

- **外观/布局/易用性缺陷 5 处**，全部已定位到具体控件与方法，本轮直接修复并复拍对照（B1–B4、B7）。
- **性能与健壮性缺陷 4 处**，本轮直接修复并给出单元级实测（B8：队列出队 13.4×、文件树 Git 聚合 12.8×）。
- **仍需单独一轮的性能项 3 处**：worker 会话流虚拟化（B5）、文件树虚拟化（C9）、长帧归因（C10）。
- **架构风险 6 处**，本轮只记录方案（B6、D1–D6）。
- **功能缺失 8 项**，写入 A 段待你批准。

---

## A. 功能缺失清单（**待批准，未实施**）

每项的「代码证据」是本轮在仓库里检索到的结果：`(none)` 表示全仓无该能力的关键字或实现。

### A1 会话流内查找与跳转（Ctrl+F）

| 项 | 内容 |
| --- | --- |
| 现状 | 会话流仅支持「跳到最新」（`45b-jump-bottom`）；没有在已加载的会话里查找文本、逐条跳转、命中计数。 |
| 证据 | 全仓检索 `FindInTranscript`、`TranscriptSearch` 均 `(none)`。 |
| 参考规格 | VS Code 聊天 / Cursor：`Ctrl+F` 唤起条，输入即高亮、`Enter`/`Shift+Enter` 上下跳、`n/m` 计数、`Esc` 关闭并还原滚动位。 |
| 实现要点 | 命中定位在可视树上的 `TextBlock` 需改用 `MarkdownBlock` 的文本索引层；193 行以上的行渲染走虚拟化，需要「按行索引 + 滚动到行」两段式实现。 |
| 优先级 | P1（长会话最容易卡在「找不到刚才那条」） |

### A2 消息级操作：重新生成 / 编辑后重发 / 从该处分叉

| 项 | 内容 |
| --- | --- |
| 现状 | 每条消息只有复制、引用（`31-chat-actions` 探针覆盖复制与引用），没有重新生成、编辑重发、从该轮分叉新会话。 |
| 证据 | 全仓检索 `Regenerate`、`Fork`、`BranchSession` 均 `(none)`。 |
| 参考规格 | ChatGPT / Cline / ChatACP：助手消息尾部「重新生成」；用户消息「编辑」；两者都可「从这里新开会话」并保留上下文前缀。 |
| 实现要点 | 分叉要落成新 session 目录 + 复制到分叉点的 transcript；`SessionRuntime` 已有会话目录结构，可复用。 |
| 优先级 | P1 |

### A3 系统托盘常驻 + 全局热键 + 完成通知

| 项 | 内容 |
| --- | --- |
| 现状 | 关闭窗口即退出；agent 跑长任务时没有系统级完成提示；`00r-worker-notify` 只覆盖进程内 toast。 |
| 证据 | 全仓检索 `TrayIcon` 为 `(none)`。 |
| 参考规格 | ZCode / Cindy：托盘图标显示运行数与未读数，`Ctrl+Shift+Space` 全局唤起，任务完成发系统通知并可在通知上直接打开会话。 |
| 实现要点 | Avalonia 12 的 `TrayIcon` + `Window.Hide()`；通知走 Windows Toast（可用 `Microsoft.Toolkit.Uwp.Notifications` 或自绘）。 |
| 优先级 | P2 |

### A4 自动更新

| 项 | 内容 |
| --- | --- |
| 现状 | 只有 `build.ps1 -Publish` 手工发包，客户端无版本检查与增量更新。 |
| 证据 | 全仓检索 `AutoUpdate`、`UpdateCheck` 均 `(none)`。 |
| 参考规格 | VS Code / Cursor：启动后静默检查、托盘角标提示、下一版本在重启时生效。 |
| 优先级 | P2（内部分发阶段可继续手工发包） |

### A5 语音输入

| 项 | 内容 |
| --- | --- |
| 现状 | 输入卡只有文本、附件、图片；没有语音转写入口。 |
| 证据 | 全仓检索 `Voice`、`Speech` 均 `(none)`。 |
| 优先级 | P3 |

### A6 成本 / token 预算面板

| 项 | 内容 |
| --- | --- |
| 现状 | 只有上下文占用环（`ContextDonut`）与检查器的 `InsUsageBar`；没有按会话 / 按工作区累计的 token 与成本统计，也没有预算告警。 |
| 证据 | 全仓检索 `Cost`、`TokenBudget` 均 `(none)`。 |
| 参考规格 | Cursor / Claude Code：状态栏显示本轮与累计用量，超预算前提醒。 |
| 优先级 | P2（多 agent 并行时最容易失控的一项） |

### A7 可编辑文件页签

| 项 | 内容 |
| --- | --- |
| 现状 | 右栏文件查看器是多页签预览，带后台分词与虚拟化，但只能看不能改：`FileViewerViewModel.EditorTab` 的注释写明「只读预览」，`IsDirty` 表示磁盘外部更新并触发自动重载，没有编辑缓冲区与保存命令。 |
| 证据 | `ViewModels/FileViewerViewModel.cs`（`EditorTab` / `IsDirty` 语义）、`Views/FileViewerPanel.axaml`（文本/Markdown/图片三种预览，无编辑器）。 |
| 参考规格 | VS Code：多页签 + 脏标记 + `Ctrl+S` 保存 + 外部修改冲突提示；保留现有只读模式作为默认。 |
| 实现要点 | 编辑缓冲区与磁盘快照分离；保存走已有 `AtomicFile`；外部变更与本地脏写冲突时给三选一（保留本地 / 重载 / 对比）。 |
| 优先级 | P1 |

### A8 同屏终端分屏

| 项 | 内容 |
| --- | --- |
| 现状 | 已有多 PTY 页签（`Terminals` / `NewTerminalTab`，每个页签独立 `TerminalViewModel`），但 `TerminalPaneHosts` 只呈现 `ActiveTerminalId`，同时只能看一个。 |
| 证据 | `Views/TerminalPanel.axaml.cs` 的 `TerminalPaneHosts`。 |
| 参考规格 | Windows Terminal / dsh：左右或上下拆分，两个 PTY 同时可见、各自焦点独立、单独关闭。 |
| 实现要点 | 拆分布局模型（列/行 + 比例）落在 `TerminalViewModel` 之上；分屏与页签共存，关闭分屏不销毁 PTY。 |
| 优先级 | P2 |

---

## B. 已实施修复（性能 / 外观 / 重构 / 优化）

### B1 右栏最大化时中栏内容越界绘制

**现象**：`50c-details-maximized.png` 里右栏最大化、侧栏收成 56 rail 后，中栏列宽被写成 0，但空态 hero（虚线圆、建议 chip）、变更条、输入卡仍在 `x=56..92` 涂出碎片，压在工作台页签与终端内容上。

**根因**：`Views/MainWindow.axaml.cs` 的 `ApplyLayoutColumns()`（约 6100 行）在 `DetailsMaximized` 分支把 `maxCols[1].Width = new GridLength(0)`，而持有中栏内容的容器 `MainWindow.axaml:327`

```xml
<Grid Grid.Row="1" Grid.Column="1" RowDefinitions="Auto,*,Auto,Auto">
```

没有裁剪，列宽为 0 时子元素仍按测量宽绘制。

**改法**：给该容器加 `ClipToBounds="True"`。列宽恢复时裁剪框同步恢复，视觉无副作用。

**验证**：见 E 段 `50c-details-maximized.png` 复拍。

---

### B2 窄窗手动展开的侧栏是半透明的，聊天内容透出来

**现象**：`50-rail-narrow-expanded.png`（900 px 宽，侧栏手动展开 280 px 覆盖层）里，底下的 `Chat` / `Trajectory` 页签、hero 文案透到侧栏上，与侧栏自身内容叠字。

**根因**：侧栏底色是 `CoaxNavBg = Alpha(Panel, ChromeOpacity)`（`Services/CoaxPalette.cs:247`），82% 半透明。占自己一列的常驻侧栏透出的是页面壁纸，观感正常；覆盖层背后是聊天内容，透出即成叠字。像素采样确认底层被 `SidebarScrim` 压暗（`(20,22,26)` vs 常态 `(33,37,43)`），透字来自侧栏自身的半透明底。

**改法**：

1. `CoaxPalette.cs` 新增近不透明资源 `CoaxNavOverlayBg = Over(Panel, 0.99, bg)`。
2. `Themes/MainWindowStyles.axaml` 新增 `Border.leftRail.overlay` 样式：换用该底色 + 右侧投影。
3. `ApplySidebarOverlay(bool overlay, double width)` 里 toggle `Classes.Set("overlay", overlay)`。

这样宽窗常驻侧栏保持原来的毛玻璃观感，只有覆盖层变实。

**验证**：见 E 段 `50-rail-narrow-expanded.png` 复拍。

---

### B3 主输入卡缺少「更多」折叠级，第二个下拉被压成裸箭头

**现象**：`42-layout-900.png`（中栏 400 px）里 `REASONING EFFORT` 下拉被压成只剩一个箭头、没有任何文字，也无法从别处改。

**根因**：主输入卡只有一级紧凑适配——`ApplyComposerWidthFor()` 写了 `ComposerCompact`，效果只是隐藏 `MODEL` / `REASONING EFFORT` 两个微标签（`MainWindowViewModel.cs:3012-3015`）。标签去掉后仍放不下时，选择器列由 `ClipToBounds` 硬裁。worker 输入卡早有两级退让（`ApplyWorkerComposerFit()`，约 5974-6050 行）：去标签 → 折 THINKING → 折 MODEL，折起来的组进 `WorkerConfigMore` 抽屉。主卡没接这套。

**改法**：把 worker 的退让链照搬到主卡。

- VM 新增 `ComposerModelInline` / `ComposerEffortInline` / `ComposerConfigDrawerOpen` 与派生属性 `ComposerShowEffortGroup` / `ComposerFoldModel` / `ComposerFoldEffort` / `HasComposerFoldedConfig` / `ComposerFoldedConfigCount`；`ShowModelLabel` / `ShowEffortLabel` 增加 inline 条件。
- XAML：选择器栅格从 `Auto,6,Auto,8,Auto,6,*` 改为 `Auto,6,Auto,8,Auto,6,Auto,*`，第 7 列放 `ComposerConfigMore`（sliders 图标 + 折叠计数角标），并给 `ComposerShell` 加 `ComposerConfigDrawer` 抽屉（MODEL / REASONING EFFORT）。
- 代码：新增 `ApplyComposerFit()`，逻辑与 `ApplyWorkerComposerFit()` 对称（自然宽缓存、`avail = shell - 20 - right`、`moreWidth = 26`），在 `SyncComposerWidthFromLayout()` 末尾调用。

**验证**：`42-layout-900.png` 复拍应显示模型下拉带文字 + 一个 sliders 角标，抽屉可打开。

---

### B4 右栏窄时工作台导航把检查器挤到不可用

**现象**：`42-layout-900.png` 里 details=440 px，工作台导航固定 248 px，检查器只剩 192 px——头部 `UI 取证` 胶囊、"design" 角标、会话胶囊 `s1-1`/`s1-2`、worker 输入卡占位文案全部被剪。

**根因**：`Border.workbenchNav` 的宽度硬写在样式里（`Width=248`、`MinWidth=248`，`CoaxControls.axaml:2059`），只有用户手动切换 `WorkbenchNavCollapsed` 才会变 56 rail。右栏宽度变化不触发任何降级。

**改法**：新增 `WorkbenchNavAutoCollapsed`（VM），`WorkbenchNavRailShown = WorkbenchNavCollapsed || WorkbenchNavAutoCollapsed`；`ApplyLayoutColumns()` 里按 `details < 640` 自动置位。三处 `IsVisible="{Binding WorkbenchNavCollapsed}"` 改绑 `WorkbenchNavRailShown`。用户偏好原样保留，只影响当前窗口宽度下的呈现。

**验证**：`42-layout-900.png` 复拍应在右栏显示 56 窄轨 + 检查器占满余宽。

---

### B5 worker 会话流虚拟化（性能，**本轮只定位，未实施**）

**现象**：`99-perf.probe.txt` 单轮 13532 帧样本，`frameP95Ms=31.0`、`frameMaxMs=2281.0`；`01-Workers---Workflow` 阶段出现 2281 ms 帧空档。

**根因**：全仓只有主会话流（`DisplayRows`，`MainWindow.axaml:438-443`）和 `WireLines` 用了 `VirtualizingStackPanel`；worker 会话流 `WorkerTranscript`（`MainWindow.axaml` 的 `.workerTranscript` 块）用的是普通 `StackPanel`。worker 会话每条消息都要建一整套 `MarkdownBlock` 视觉树，轮次一多，切换 worker 页签就是一次全量重建。

**结论**：改动面在消息行模板的复用路径上，需要单独一轮并配合滚动位置回归，本轮不做，转入 C.2 待办。

---

### B6 布局与输入卡适配拆出 MainWindow 主文件（重构，**本轮只定方案，未实施**）

**现象**：`Views/MainWindow.axaml.cs` 8144 行 / 442 KB，`MainWindowViewModel.cs` 9784 行 / 420 KB，二者都是单文件巨型类；B1–B4 的改动全部落在这些文件里，改一处要看三处。

**根因**：`MainWindow` 是单一 `partial` 类，全仓没有第二个 `MainWindow.*.cs`，列几何、侧栏动效、输入卡适配、拖拽、探针、自动化脚本堆在一起。

**方案**：把「列几何 + 侧栏覆盖 + 输入卡适配 + 探针」整块搬到新文件 `Views/MainWindow.Layout.cs`（`partial class MainWindow`），主文件只留 XAML 事件接线。纯机械搬移，不改行为。

**结论**：搬移要落在 B1–B4 稳定之后，避免与同一批方法交叉改；本轮不做，转入 D 段。

---

### B7 窄轨「展开导航」在自动收起下的死键（易用性）

**现象**：B4 落地后，右栏窄于 640 时导航自动收成 56 窄轨；此时点窄轨底部的「展开导航」只会翻转用户偏好，而自动位仍为真，界面不动——一个点了没反应的键。

**改法**：窄轨按钮改接 `OnExpandWorkbenchNavClick`：若收起来自自动位，则置 `_navAutoSuppressed` 并清自动位（本次由用户主导）；右栏拉宽到 640 以上或完全关闭时复位该标志，自动位重新接管。审查员同时指出窄轨 `navRailBar` 的可见性仍绑手动位 `WorkbenchNavCollapsed`，与内容区的 `!WorkbenchNavRailShown` 不一致——自动收起时两者同时隐藏，导航整块消失（首次修复的 900 px 截图就是这么表现的）。已改为绑 `WorkbenchNavRailShown`。

**验证**：`42-layout-900.png`（最终轮 `shot-audit-1119e`）右栏 440 px 下显示 56 窄轨（新建键 + 两个 worker 头像 + 展开键），检查器占满余下 384 px，头部、会话胶囊、气泡、worker 输入卡完整可见。

---

### B8 四条由审查员定位的性能 / 健壮性缺陷（C4–C7）

| 条目 | 改法 | 实测 |
| --- | --- | --- |
| C4 `PendingUpdateQueue.TryDequeue` 的 `List.RemoveAt(0)` | 改头索引出队，超阈值才压缩一次；`Count` / 尾项合并 / 溢出读回 / spill / 背压语义不变 | 26000 条全出队：`2.6 ms` vs 旧 `35.1 ms`（13.4×）；顺序逐条一致；仓库自带 `Coax.Spike r2` 的 10 项队列/溢出/故障回归全部 PASS |
| C5 页签隐藏时 `RefreshTrajectory` 仍全量重建 | 新增 `TrajectoryOnScreen`（中栏轨迹页或右栏工作台可见）与 `_trajectoryDirty`；不可见时只置脏，四个入口（中栏页签、右栏打开、右栏切页签、工作台内部切页签）调 `FlushTrajectoryIfDirty()` | 隐藏期不再 `Clear` + 遍历；打开时强制重建一次，`29-trajectory` 的 `rows/hasRows/countText` 语义不变 |
| C6 图片解码失败退回原尺寸 `new Bitmap(path)` | 删掉该回退，失败直接走 `ErrorText` 空态 | 代码路径核对；超大图不再有原尺寸分配入口 |
| C7 `ApplyGitStatus` 的「目录数 × 行数」扫描 | 先建「相对路径 → 可见目录行」字典，再让有状态的可见行沿父路径上溯标记 | 16081 行 × 2000 变更：`2.9 ms` vs 旧 `37.4 ms`（12.8×），逐行结果差异 0；`src` / `src2` 前缀陷阱、大小写键、折叠目录都覆盖 |

---

## C. 性能测量与待办

### C.1 本轮基线（`99-perf.probe.txt`）

| 指标 | 值 |
| --- | --- |
| 峰值工作集 | 635.9 MB |
| GC 托管堆 | 280.1 MB |
| 帧样本 | 13532 |
| frameP95 | 31.0 ms |
| frameMax | 2281.0 ms |
| 调度器超预算切片 | 0（`budgetHits=0`、`over8=0`、`over12=0`） |
| 帧空档 | 1750 ms @ `<startup>`；2281 ms @ `01-Workers---Workflow` |

两点判读：

- `frameP95=31 ms` 出现在脚本化取证过程中（连续打字、切页签、抓可视树快照），高于 16.7 ms 的流畅线。调度器自身零超预算切片，说明卡顿不在 `UiWorkScheduler` 的分片逻辑，而在**取证/同步 I/O/全量集合重建**这条路径上。
- 两次长帧都落在「取证步骤切换」附近，与工具链同步读写可视树快照的时间点重合。

### C.2 待办

| 编号 | 项 | 现状 | 建议 |
| --- | --- | --- | --- |
| C1 | 文件树未虚拟化 | `Views/FileTreePanel.axaml:49` 的 `Rows` 用普通 `ItemsPanel`，`FileTreeViewModel.RebuildVisible()` 整表重建 | 换 `VirtualizingStackPanel`；大仓库（万级文件）展开时才看出差别 |
| C2 | GC 托管堆 280 MB | 未见泄漏证据，但与 13532 帧/轮的重建行为一致 | 对 `DisplayRows` / `WorkerTranscript` 的行对象做池化或增量更新，避免每次全量替换 |
| C3 | 启动 1750 ms 帧空档 | 落在 `<startup>` 阶段 | 把工作区/主题/布局的恢复挪出首帧（延到第一次 `LayoutUpdated` 之后） |

C2、C3 需要先做一次不带取证的纯交互性能跑（`--shot` 会引入工具链自身的 I/O），本轮不下结论。

C4–C10 是设计+审查 worker 独立复核出的条目，逐条给了代码位置，按「本轮是否已修」标注。

| 编号 | 问题 | 代码位置 | 状态 |
| --- | --- | --- | --- |
| C4 | 未合并更新出队是平方级：`List.RemoveAt(0)` 逐条搬移剩余元素 | `Services/PendingUpdateQueue.cs` `TryDequeue` | 本轮修复（B8） |
| C5 | 页签隐藏时 `RefreshTrajectory` 仍在每次工具更新后 `Clear` + 全量重建 | `MainWindowViewModel.UpsertTool` / `RefreshTrajectory` | 本轮修复（B8） |
| C6 | 图片降采样失败后退回 `new Bitmap(path)` 原尺寸解码，超大图会瞬间放大内存 | `FileViewerViewModel.LoadImage` 的 catch | 本轮修复（B8） |
| C7 | 文件树 Git 聚合是「目录数 × 行数」：每个目录执行 `Rows.Any(...)` | `FileTreeViewModel.ApplyGitStatus` | 本轮修复（B8） |
| C8 | worker 会话流未虚拟化（普通 `StackPanel`） | `MainWindow.axaml` `WorkerTranscriptScroll` | 待办（B5） |
| C9 | 文件树未虚拟化，`RebuildVisible` 对 `Rows` 逐项 `Clear/Add` | `Views/FileTreePanel.axaml` `FtTree` | 待办 |
| C10 | 长帧无法归因：调度器计数全 0，只能证明工作未经过 `UiWorkScheduler` | `RefreshWorkers` / `RefreshWorkflows` / `RebuildSnapshot` 等没有阶段计时 | 待办：先补 `StartTrace` 阶段耗时与行数，再决定优化点 |

---

## D. 架构风险

| 编号 | 风险 | 证据 | 建议 |
| --- | --- | --- | --- |
| D1 | 单文件巨型类 | `MainWindow.axaml.cs` 8144 行、`MainWindowViewModel.cs` 9784 行 | B6 方案：布局/输入卡适配拆 `MainWindow.Layout.cs`；VM 按「附件 / 历史 / 会话 / 工作台 / 文件 / 终端 / 设置」拆 partial |
| D2 | 布局状态有三个写入口 | `ApplyLayoutColumns()`、`AdoptDetailsWidthFromLayout()`、`CommitDetailsWidthFromLayout()` 都会写列宽 | 只保留 `ApplyLayoutColumns()` 写 `AppShell` 列定义，其余两处只更新偏好值 |
| D3 | 样式与代码双份几何常量 | `workbenchNav` 宽度 248 写在样式里，`SidebarMin`/`RailWidth`/`DetailsMin` 写在代码常量里 | 收敛到一个 `LayoutMetrics` 静态类，样式用 `StaticResource` 引用 |
| D4 | worker 配置切换是 fire-and-forget：`SetModel` / `SetMode` / `SetConfigOption` 都是未跟踪的 `Task.Run`，VM 立刻提示「已切到」 | `Services/WorkerPool.cs` | 按 slot 串行化配置请求、捕获目标 session id、失败写 `LastError` 并回 UI；不要在失败时假报成功 |
| D5 | 定时任务对未驻留工作区静默丢触发：先推进 `LastRun/NextRun` 再找 owner，owner 为空只记日志 | `Services/AutomationService.cs` `CheckCron` | 找到 owner 并完成触发后再推进时间；owner 为空时保留原 due，等下一次 Tick 补投 |
| D6 | 同一 hover 背景被声明两次，前者必然被覆盖 | `Themes/CoaxControls.axaml` 两条 `Button.iconBtn:pointerover /template/ ContentPresenter` | 合并为一条，保留设计要求的最终色 |

D2、D3、D4、D5、D6 都是「每加一个控件就会再踩一次」的结构性问题，建议排进下一轮；D4、D5 直接影响用户对「切换成功」「定时任务跑过」的信任，优先级应高于外观类。

---

## E. 验收记录

### E.1 构建

| 步骤 | 结果 |
| --- | --- |
| `dotnet build desktop\Coax.slnx -c Release -p:UseSharedCompilation=false` | `0 Error(s)`，`27 Warning(s)`，12.8 s |

27 条 warning 全部在改动区之外（`Bitmap.Save` 弃用、nullable、MVVM Toolkit 直引字段、`Watermark` 弃用、`Coax.Spike` 的 `CS4014`），本轮新增代码没有引入 warning。

> Debug 产物被 6 个残留 `Coax.Desktop` 僵尸进程锁住（PID 19276 / 41748 / 55000 / 65544 / 89920 / 91364，`Access is denied`，`Stop-Process -Force` 无效），本轮全程用 Release。

### E.2 截图复跑

命令同 0.2 节（`-Configuration Release -NoBuild`）。共跑 4 轮，结果一致：

| 轮次 | 退出码 | PNG | err.txt |
| --- | --- | --- | --- |
| 基线 `shot-audit-1119` | 0 | 113 | 0 字节 |
| 修复后 `shot-audit-1119b` | 0 | 113 | 0 字节 |
| 修复后 `shot-audit-1119c` | 0 | 113 | 0 字节 |
| 复核 `shot-audit-1119d` | 0 | 113 | 0 字节 |
| 最终 `shot-audit-1119e`（含 B7 绑定修复与 B8 四项） | 0 | 113 | 0 字节 |

逐张对照结论：

| 截图 | 修复前 | 修复后 |
| --- | --- | --- |
| `50c-details-maximized.png` | `x=56..92` 有 hero 虚线圆、建议 chip、变更条、输入卡碎片压在工作台与终端上 | 干净，无任何越界绘制；像素对比差异只落在 `x<55` 的 rail 区 |
| `50-rail-narrow-expanded.png` | `Chat` / `Trajectory` 页签与 hero 文案透到 280 px 覆盖侧栏上，与侧栏内容叠字 | 侧栏不透明，无透字；底层由 scrim 统一压暗 |
| `42-layout-900.png` | 第二个下拉只剩裸箭头；右栏工作台导航 248 + 检查器 192，头部与会话胶囊被剪 | 模型下拉带文字 + sliders 角标「1」（推理强度折进抽屉）；右栏为 56 窄轨（新建键 + worker 头像 + 展开键），检查器占满 384 px，头部、`s1-1`/`s1-2`、会话气泡、worker 输入卡完整可见 |
| `00-main.png` / `42-layout-1440.png` | — | 宽窗无回归；差异集中在 logo 呼吸态、worker 行「N 分钟前」计时文本、推理强度下拉约 10 px 的横向位移 |

### E.3 性能对比（`99-perf.probe.txt`）

| 指标 | 基线 | 最终（1119e） | 判读 |
| --- | --- | --- | --- |
| 峰值工作集 | 635.9 MB | 629.8 MB | −1.0%，在轮次波动内 |
| GC 托管堆 | 280.1 MB | 291.8 MB | +4.2%，同批轮次在 283–292 之间浮动 |
| frameP95 | 31.0 ms | 32.0 ms | +1 ms，浮点采样噪声 |
| frameMax | 2281 ms | 3969 ms | 单次启动相邻帧；同一二进制的 1119d 为 1296 ms，说明该项由机器负载主导 |
| 最长帧空档 | 1750 / 2281 ms | 2015 / 3969 ms | 同上 |
| 调度器超预算切片 | 0 | 0 | 持平 |

`1119c` 那一轮曾出现 `peakWorkingSetMB=2559.9`、`gcHeapMB=1808.8`、`frameMax=16750`，与代码无关：同一族二进制在 `1119d`、`1119e` 回到 643 / 630。该轮与本机其他构建任务重叠（当时整机已用约 43 GB / 63 GB）。

**结论**：外观类修复（B1–B4、B7）没有引入可测的性能回归；性能类修复（B8）的收益在单元级对照上可测（13.4× / 12.8×），在端到端取证跑里被「单次长帧 + 机器负载」掩盖，需要用下一轮补的阶段计时（C10）才能归因。
