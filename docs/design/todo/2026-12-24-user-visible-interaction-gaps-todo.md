# COAX 用户可感知的「做不到」清单（2026-12-24）

> 状态：待实现。来源：用户本轮反馈——「源代码管理面板不能右键文件夹整体 stage / unstage 这类用户有明显感知的问题」。
> 与 `todo/2026-12-24-coax-five-dimension-audit-todo.md`（五维审计，保留不动）互补：那一份按「代码缺陷 / 性能 / 能力」扫，
> 这一份按「用户手上的动作」走查——**成熟客户端里用户会去做的动作，COAX 有没有入口**。
> 归档规则：落地并验证后回填结论，再按 `docs/design/README.md` 移入 `done/`。

## 0. 只做三件事

口径不是「代码哪里不对」，而是「用户哪一步走不下去」。33 条里只有下面 3 条是**走不下去**或**走完会坏事**，
其余 30 条都属于「能走，但别扭」，见 §0.4。

### 0.1 提交前挑不出范围：只有「一个文件」和「全部」两种粒度

改一个模块 20-40 个文件、暂存一半、留一半调试，是提交前的常态动作。COAX 现在的粒度是：
单个文件（行菜单四动作）、全部（溢出菜单 `StageAll`）、或者只能折叠的组头。
目录行没有右键菜单（`SourceControlPanel.axaml:299-313` 只有左键折叠），组头也没有（`:285-298`），
行是 `Button`、没有选中态（`:314`）。Git 侧 `git add -- <dir>` 现成，缺的是三个命令 + 一个 `ContextFlyout`。

这是 33 条里成本最低、收益最高的一条，也是用户本轮原话指的那条。**SCM-01 + SCM-02 + SCM-03 是同一个问题，合并做一次。**

### 0.2 冲突和普通「修改」长得一样，点「暂存」就等于宣布已解决

`SideLetter()` 只映射 `A / D / ?`，其余一律落到 `M`（`ChangeTracker.cs:334-346`），
所以 `UU` 在列表里就是一条普通的「修改」，没有徽标、没有计数、没有解决入口。
用户右键「暂存更改」→ git 认为冲突已解决 → 带 `<<<<<<<` 的文件被提交，自己和队友都编译不过。

这是唯一一条「用户当场不会发现、后果不可逆」的问题，所以排在便利性问题之前。**SCM-07。**

### 0.3 超过 500 条变更，第 501 个文件在应用里不存在

`MaxEntries=500`（`SourceControlService.cs:74`），没有过滤框，只有 `Summary` 里一行提示。
UE / Unity 级仓库一次生成上千变更：用户既搜不到、也点不到，唯一出路是「暂存所有」——正好落回问题 1。
**SCM-12。**

### 0.4 其余 30 条为什么不排期

- 有替代路径：重新生成 ≈ 改一版用户消息重发（「编辑并重发」已有）；会话切换有左栏 agent 列表，UIX-08 缺的是总览不是通道。
- 条件触发：「用久了才想要」——worker 重命名 / 删除确认、终端导出、状态栏分段点击、文件树复制粘贴。
- 要产品先定口径：Todo 指派执行者（职责还是具体 worker）、丢弃备份的保留策略。
- 已在别的账上：文件写入授权（BACKLOG §2.12）、会话 fork（§2.12）、终端分屏（N1）。

清单与证据仍留在 §2 / §3，§4 的 28 项动作保留作落地参考；排期只看上面 3 条。

### 0.5 为什么上一轮漏了（先认账）

上一轮五维审计的 SCM 条目只有两条，且都不是这个问题：

- UI-05：SCM 变更列表用 `<StackPanel/>` 未虚拟化（性能，P1）；
- UI-06：SCM 刷新 `Clear()` + 重建对象、丢选中身份（状态一致性，P1）。

两条都在看「同一个列表怎么渲染得更快/更稳」，没有问「用户在树上右键一个目录时想干什么」。
根因是方法：五维的切法是**代码视角**（parity / perf / UX defect / capability），
SCM 在 `done/2026-11-30-scm-list-tree-menu.md` 之后被默认为「已补齐」，
而那份文档的落地范围是「卡死修复 + List/Tree + Git 菜单」，行内右键只做了**文件**四动作（暂存 / 取消暂存 / 丢弃 / 打开），
目录节点从头到尾没有菜单。

这一份改用**动作走查**：先列用户动作，再找入口；缺入口就记一条，并写明缺在数据 / 命令 / 菜单 / 快捷键哪一层。

## 1. 方法

- 对每个面板列「成熟同类客户端（VS Code SCM、JetBrains、GitHub Desktop）里用户会做的动作」；
- 到 `Views/*.axaml` 找 `ContextFlyout` / `MenuItem` / `Command`，到 `ViewModels/*.cs` 找 `[RelayCommand]`，
  到 code-behind 找动态菜单；三层都没有 = 缺失；
- 每条给 file:line，并给出「最小落地」：命令加在哪个 VM、菜单挂在哪个节点；
- 已在 `BACKLOG.md` §4「明确不做」或 `done/` 里明确不做的写进 §5，不重复立项。

判定用语：`无入口`（三层都没有）、`半入口`（有命令但没接到 UI，或只能靠全局动作绕过）、`错入口`（有入口但指向别处）。

## 2. 源代码管理面板（本轮主战场）

现状一句话：文件级四动作齐（暂存 / 取消暂存 / 丢弃 / 打开），**目录级、多选、批量、冲突、部分暂存全部没有**；
树的目录行只有一个左键折叠命令，右键不出菜单。全部 `git` 能力靠 `SourceControlService.RunResult(root, args, timeout)` 拼参数，
所以「补一个目录级命令」的成本主要是 UI 接线，不是协议。

| ID | 用户想做的动作 | 现状 | 证据 | 用户为什么在意 | 最小落地 | 级 |
|---|---|---|---|---|---|---|
| SCM-01 | 右键目录 → 暂存整个文件夹 / 取消暂存整个文件夹 / 丢弃该目录的更改 | **无入口**：目录行没有 `ContextFlyout`，只有左键 `ToggleFolderCommand` | `Views/SourceControlPanel.axaml:299-313`（目录 `Button` 仅 `Command=ToggleFolderCommand`，无 `ContextFlyout`）；文件行才有菜单 `:314-334`；VM 只有单文件 `StageFile` / `UnstageFile` / `DiscardFile`（`ViewModels/SourceControlViewModel.cs:1063-1099`） | 改一个模块 20-40 个文件是常态；逐个右键或「暂存所有」都不对。Git 原生支持 `git add -- <dir>`，能力在、入口不在 | `SourceControlViewModel` 加 `StageFolder(string path)` / `UnstageFolder` / `DiscardFolder`（`add -- <p>` / `reset HEAD -- <p>` / `reset HEAD -- <p>`+`checkout -- <p>`+`clean -fd -- <p>`）；目录 `Button` 挂 `ContextFlyout`，`MenuFlyout` 复用文件菜单文案 | **P1** |
| SCM-02 | 右键「暂存的更改 / 更改」组头 → 只对这一组批量暂存 / 取消暂存 / 丢弃 | **无入口**：组头行只能折叠 | `SourceControlPanel.axaml:285-298`（组头 `Button` 仅 `ToggleGroupCommand`）；全局动作在溢出菜单 `:61-63`（`StageAll`=`add -A`、`UnstageAll`=`reset`、`DiscardAll`） | 用户想「只把这组暂存的撤回来」，现在只能「取消暂存所有」或逐个点 | 组头 `ContextFlyout` + `StageGroup(key)` / `UnstageGroup(key)` / `DiscardGroup(key)`；staged 组走 `reset HEAD -- .`，unstaged 组走 `add -A`（或按需限定路径） | **P1** |
| SCM-03 | Ctrl / Shift 多选若干文件后批量操作 | **无入口**：行是 `Button`，没有选中态，也没有 `SelectedEntries` | `SourceControlPanel.axaml:314`（`Button` 直接 `OpenDiffCommand`）；`SourceControlViewModel` 无 `Selected*` 成员（`findstr Selected` 只命中排序/选项） | 批量提交前挑几个文件是高频动作；没有多选就只能一个个来 | 行改 `ListBox`/`ItemsControl` + 选中模型（或用 `Button` 的 `Classes.selected` + 手动集合）；右键菜单批量时取选中集合，空选中则作用于本行 | **P1** |
| SCM-04 | 鼠标悬停文件行 → 行尾出现 `+`（暂存）/ `−`（取消暂存） | **无入口**：只有右键 | `SourceControlPanel.axaml:314-347`（行内只有状态字母 / 名称 / ± 统计） | VS Code 用户的第一反应是点行尾的 `+`；右键是第二反应 | 行模板右侧加一个 `iconBtn`（`IsVisible` 绑 `Entry.CanStage` / `CanUnstage`），hover 才显形 | P2 |
| SCM-05 | 把文件从「更改」拖到「暂存的更改」组（反向拖回） | **无入口** | `SourceControlPanel.axaml` 全文件无 `DragDrop` / `AllowDrop`；组头也没有 drop 处理 | 拖拽是最直观的「暂存」手势，GitHub Desktop 主路径 | 组头 `Border` 设 `DragDrop.AllowDrop`，`DragDrop.DropEvent` 里读拖拽的 `ChangeEntry` 调 `StageFile`/`UnstageFile` | P2 |
| SCM-06 | 在 diff 里暂存 / 还原单个 hunk（部分提交） | **错入口**：hunk 工具条有「接受 / 取消接受 / 还原」，但「接受」只改一个显示标记，不写 git index；而 SCM diff 与 agent 变更 diff 共用这套按钮 | 按钮：`Views/MainWindow.axaml:3551-3570`（`AcceptDiffHunkCommand` / `UnacceptDiffHunkCommand` / `RevertDiffHunkCommand`）；「接受」实现只有 `hunk.IsAccepted = true`（`ViewModels/MainWindowViewModel.Session.cs:2331-2343`），文案由 `Services/ChangeTracker.cs:840` 的 `StatusText` 显示成「已接受」；无 `StageHunk` / `git apply --cached`（`findstr StageHunk` 0 命中） | 一次改动里混了「要提交的」和「调试残留」时，用户会点「接受」以为已暂存，实际什么都没进 index；提交后发现缺文件 | ① SCM diff 里隐藏「接受/取消接受」，只留「还原」；② hunk 头加「暂存此块」：把 hunk 写成临时 patch 走 `git apply --cached`（还原走 `--reverse`） | P2 |
| SCM-07 | 看出哪些文件是冲突，并解决冲突（接受当前 / 接受传入 / 打开合并） | **错入口**：`IsConflict` 只用于「归到 Changes 组」，徽标与颜色和普通改动完全相同，没有任何解决入口 | 分类：`SourceControlViewModel.cs:327`（`IsConflict`）、`:1237`（定义，认 `UU/AA/DU/UD/DD/AU/UA`）；徽标：`Services/ChangeTracker.cs:334-346` 的 `SideLetter()` 只把 `A / D / ?` 映射成字面量，**其余一律落到 `M`** → `UU` 显示为「修改」、`AA` 显示为「新增」，与普通改动无法区分；全仓无 `accept ours/theirs`、无合并编辑器、无冲突计数 | 拉取/合并后用户第一件事就是找冲突；现在它和普通「修改」长得一样，右键「暂存更改」就会把冲突标记一起 add 进 index（git 视为已解决），极易误提交带 `<<<<<<<` 的文件 | 冲突单独分组或加 `scmConflict` 样式 + `Conflict` 徽标与计数；菜单加「接受当前更改 / 接受传入更改 / 用合并工具打开」；检测复用 `IsConflict`，解决走 `git checkout --ours/--theirs -- <p>` + `git add -- <p>` | **P1** |
| SCM-08 | 重命名文件后在列表里看到一条 `R` 并保留 diff | **半入口**：`--no-renames` 把重命名拆成 `D` + `U` 两条 | `Services/SourceControlService.cs:195`（`status --porcelain -z --no-renames`）、`:239`（`diff --numstat --no-renames`） | 改名一个文件，列表里像是「删了旧的又加了个新的」，diff 也分成两半，review 时看不出是改名 | 去掉 `--no-renames`，`-z` 解析支持第二条路径字段（`R` 记录形如 `R\0old\0new`），`GitChange` 增 `OrigPath`，行内显示 `old → new` | P2 |
| SCM-09 | 右键文件 → 复制路径 / 在资源管理器中显示 / 加入 .gitignore / 查看文件历史 | **无入口** | 行菜单只有四动作 `SourceControlPanel.axaml:319-333`；`RevealInExplorerOf` 只在文件树与查看器实现（`ViewModels/FileTreeViewModel.cs:893`、`ViewModels/FileViewerViewModel.cs:669`），SCM VM 无 | 同一个文件面板能复制路径、能定位，SCM 里反而不能；提交前想「忽略这个构建产物」必须切到文件树或手写 .gitignore | 菜单补「复制相对路径 / 复制绝对路径 / 在资源管理器中显示 / 加入 .gitignore（写一行 pattern 再刷新）/ 查看历史（`git log --follow -- path`）」 | P2 |
| SCM-10 | 点顶部当前分支 → 切换分支 / 新建分支 | **半入口**：分支标签是只读文本，切换藏在「更多 → 签出到…」 | `SourceControlPanel.axaml:20-22`（`Border` + 图标 + `TextBlock`，无 `Command`）；切换命令 `SourceControlViewModel.cs:680-683`（`ShowOptionsPrompt` 选分支） | 分支是日常最高频的上下文切换；现在要点开「⋯」再选菜单项 | 分支标签改 `Button`，点击弹出分支列表（复用 `LocalBranches`）；列表项带「签出」「新建分支…」 | P2 |
| SCM-11 | 拉取/推送失败时看到「人话」的下一步（先拉取 / 有冲突 / 没有上游 / 凭据失败） | **半入口**：失败自动展开「Git 输出」原始英文 | `SourceControlViewModel.cs:561-579`（`if (!result.Ok) GitOutputVisible = true;`，没有分类）；`Pull`/`Push` 只是 `RunAndRefresh(["pull"/"push"])`（`:617-620`） | 推送被拒（non-fast-forward）、无上游、凭据失败是最常见的三种；用户看到的是一整段 git 英文 | 失败分类：`! [rejected]`→提示「先拉取/合并」+ 提供「拉取」按钮；`no upstream`→提示并给 `git push -u`；`Authentication failed`→提示凭据；都做成提交框同款内联提示 | P2 |
| SCM-12 | 大仓库（>500 变更）里过滤文件、或继续加载第 501 条 | **无入口**：无过滤框，超过 500 只有一行提示 | `Services/SourceControlService.cs:74`（`MaxEntries=500`）；`SourceControlViewModel.cs:364-365`（只改 `Summary` 文案）；`SourceControlPanel.axaml` 无搜索 `TextBox`（只有提交框与提示框输入） | UE / Unity 级仓库一次生成上千个变更；现在既搜不了，也点不到第 501 个之后的文件，只能「暂存所有」 | 顶部加过滤框（按路径子串 + 状态字母，纯前端过滤已加载集合）；`Summary` 行加「加载全部」按钮，把 `max` 提到无上限或分页 | **P1** |
| SCM-13 | 丢弃更改前的后悔药（备份 / 撤销） | **无入口**：确认框是唯一保护，丢弃后不可恢复 | `SourceControlViewModel.cs:1076-1099`（`checkout` / `clean -f` 直接执行）、`:871-881`（`DiscardAll` 同样直接执行） | 误点「丢弃」等于删掉未提交的工作；`git checkout` 无法找回未 add 的内容 | 丢弃前把目标文件复制到 `%LOCALAPPDATA%\Coax\trash\<timestamp>\`，提示里给「打开备份目录」；或先 `git stash push -- <path>` 再丢弃，提供「恢复上一次丢弃」 | P2 |
| SCM-14 | 提交框支持「提交并推送」、提交模板 / sign-off | **无入口** | `SourceControlViewModel.cs:772-857`（四种提交命令都只 `commit`）；菜单 `SourceControlPanel.axaml:52-55` | 个人仓库/小团队里「提交并推送」是标准动作；现在要提交后再点推送 | 加 `CommitAndPush`（commit 成功后 `push`，失败按 SCM-11 分类提示） | P2 |

补充（同一面板的可见性小事，合并进上面条目、不单列优先级）：
树视图没有「全部折叠 / 全部展开」；`Summary` 里的 `N 个变更（M 个 Git 未覆盖）` 文案对普通用户是内部术语；
`Error` 行（如「非 Git 工作区」）常驻但不可关闭。

## 3. 其他面板（动作走查）

同一套动作走查覆盖了其余 10 个面板：20 行，其中 UIX-18 与 §2 的 SCM-06 是同一条，**独立计 19 条**（P1×4 / P2×15），
逐条证据见 `.tmp/audit/06-interaction-gaps.md`（该报告按 20 条计、把 UIX-18 记作 P1，本文按去重后的口径计）。
已核实「齐备、不立项」的 8 组动作列在 §3.2，避免下轮重复。

### 3.1 缺失动作

| ID | 面板 | 用户想做的动作 | 现状 | 证据 | 为什么在意 | 级 |
|---|---|---|---|---|---|---|
| UIX-08 | 会话 | 多会话页签条（标题 / 忙碌点 / 未读），关闭其他 / 全部 | **无视图**：数据 `SessionTabs`、命令 `ActivateSessionTab` / `CloseSessionTabAsync`、Ctrl+1..9 全都有，XAML 只渲染了 Worker 的标签条 | `ViewModels/MainWindowViewModel.cs:956`；`MainWindowViewModel.Agent.cs:1742/1765`；`MainWindow.axaml:2182`（唯一的 `ItemsControl` 是 `WorkerSessionTabs`） | 并行会话是主卖点；现在只能看左栏列表，侧栏一折（Ctrl+B）就只剩数字快捷键，「开了几个、哪个在跑」全盲 | **P1** |
| UIX-10 | 聊天 | 重新生成 / 删除消息 / 引用 | 无（助手行只有复制） | `App.axaml:275-312`（用户行四动作）、`:337-344`（助手行仅复制）；全库 `Regenerate｜DeleteMessage｜QuoteMessage` 0 命中 | 「重新生成」是最常用的纠错动作，现在只能手打一遍上一条；发错的消息删不掉，长会话越用越脏 | **P1** |
| UIX-11 | Workers | 重命名 worker | 无（服务层有 `SetLabel`，全库无调用点） | `Services/WorkerPool.cs:1374-1379`；worker 行无 `ContextFlyout`（`MainWindow.axaml:1949-2026`） | 标签是多个 worker 的唯一身份；建完发现名字不好就只能删了重建 | **P1** |
| UIX-12 | Workers | 删除 worker 前确认 | 无（直接 `RemoveAsync` + toast） | `MainWindowViewModel.Overlays.cs:821-834`；`WorkerPool.cs:1364-1372` | 删除即丢进程内会话与未落盘回合；同仓 Todo / 自动化 / 渠道都已接确认条，唯独这里是 danger 菜单一点就执行 | **P1** |
| UIX-18 | Diff | 逐 hunk 暂存到 index | 无（「接受此块」只改审核标记，ToolTip 已写明） | `MainWindow.axaml:3558-3571`；`Session.cs:2331-2343` 只 `IsAccepted = true` | 与 §2 SCM-06 同一条，只做交叉引用：**优先级随 SCM-06（P2），计入 §4 的第 11 项，本表不另计** | P2（随 SCM-06） |
| UIX-01 | 文件树 | 空白处右键新建文件 / 文件夹 | 无（菜单挂行上，空白处 `ContextRow=null` → 8 项全禁用） | `FileTreePanel.axaml:52-66`、`.axaml.cs:95-100` | 空仓库 / 新工作区第一步就卡住，入口看起来不存在 | P2 |
| UIX-02 | 文件树 | 复制 / 剪切 / 粘贴文件 | 无（只有复制路径） | `FileTreePanel.axaml:62-65`；`FileTreeViewModel.cs:812-877` 只有新建/重命名/删除 | 文件树第二高频动作；现在只能去 Explorer 完成 | P2 |
| UIX-03 | 文件树 | 在终端中打开该目录 | 无 | `FileTreePanel.axaml:65` 止于资源管理器；全库 `OpenInTerminal` 0 命中 | 看代码时想在该目录跑构建；菜单里已经有「复制路径」，说明预期过这条链路 | P2 |
| UIX-04 | 文件树 | 删除前确认 / 撤销删除 | 半（Delete 直接进回收站，无确认无撤销） | `FileTreePanel.axaml.cs:112-126`；`FileTreeViewModel.cs:861-877` | 目录删除会连未提交改动一起走；快捷键误触没有拦截 | P2 |
| UIX-05 | 文件查看器 | 编辑并保存 / 另存 | 无（只读预览，`ViewerLine` 没有可编辑文本） | `FileViewerViewModel.cs:54-55`、`:24-47`；`FileViewerPanel.axaml:65-87` | 发现错字还得切外部编辑器；授权域见 BACKLOG §2.12，本题只记「最近的一屏改不了」 | P2 |
| UIX-06 | 文件查看器 | 跳转到指定行（Ctrl+G） | 无入口（只有文件引用触发） | `FileViewerViewModel.cs:425`、`:891`；查找条 `FileViewerPanel.axaml:91-109` | 编译错误的 `file.cs:128` 无法直达，只能 Ctrl+F 找唯一文本 | P2 |
| UIX-07 | 文件查看器 | 切换编码重开 | 无（角标只显示检测结果） | `FileViewerPanel.axaml:66-68`；`FileViewerViewModel.cs:760-790` | 老项目 GBK 被误判成 UTF-8 时只能去外部编辑器 | P2 |
| UIX-09 | 左栏会话行 | 重命名 / 归档当前会话 | 半（历史浮层有，活跃会话没有） | `MainWindow.axaml:444-456` 对比 `:3987-4012` | 正在用的会话名字是自动生成的，想改要先 Ctrl+H 找到历史那一条；「用完收起」的归档反而更常用 | P2 |
| UIX-13 | Workers | 关闭 worker 内的会话标签 | 无（标签只能 `Focus`） | `MainWindow.axaml:2182-2202`；`Overlays.cs:1284-1294` | 标签会持续累积，清理只能删整个 worker | P2 |
| UIX-14 | Workers | 批量停止 / 行右键 / 结论送主对话 | 无 / 半（停止只作用于选中项；结论只能复制） | `MainWindow.axaml:2402-2403`、`:1949-2026`；`Overlays.cs:803-819` | 多个 worker 跑完要逐个点停；带结论回主会话会丢来源 | P2 |
| UIX-15 | Todo | 批量完成 / 取消 / 删除 | 无（全部逐行，无选中态） | `TodoPageView.axaml:265-297`；`TodoPageViewModel.cs:558-690` | 同一批生成的条目要重复确认几十次 | P2 |
| UIX-16 | Todo | 指派执行者 | 无（`TodoItem` 无 assignee 字段） | `Services/Todo/TodoModels.cs:105-133` | 有 Worker 工作台后，「这条给 reviewer」是自然预期；现在只能写进正文 | P2 |
| UIX-17 | 终端 | 全选输出 / 保存输出 | 无（`SelectAll` 只作用于搜索框） | `TerminalPanel.axaml:17-34`；`.axaml.cs:351/561` | 复制整段构建日志时拖选几万行不现实 | P2 |
| UIX-19 | Diff | unified 视图 / 忽略空白 / 跳下一改动 | 无（只有「整篇文件 / 只看改动」） | `MainWindow.axaml:3491-3493`、`:29-71`；全库无 `忽略空白` | 格式化产生大量空白噪声；大 diff 里找下一处真实改动只能滚 | P2 |
| UIX-20 | 状态栏 | 点分支切换 / 点 ahead-behind 同步 | 无（整块只打开 SCM） | `StatusBar/GitStatusBarItem.cs:22-25`、`:75-86`；`MainWindow.axaml:74-92` | 看到 `3↑` 最自然的动作是点它推送，现在被送到面板再找菜单 | P2 |

### 3.2 已具备、不立项（本轮核实）

文件树：新建 / 重命名 / 删除 / 复制路径族 / 资源管理器 / 收起全部 / 刷新 / 筛选 / F2·Delete·Shift+F10；
文件查看器：多页签、关闭族、复制路径族、在文件树定位、文件内查找、外部修改自动重载；
会话历史：搜索、跨工作区搜索、置顶、重命名、复制 ID、续接、归档、删除确认、加载更多；
聊天：编辑重发、原样重放、Goal、复制、折叠此行、原始 Markdown、全选；
Workers：新建、停止、清空对话、新建会话标签、导出 Markdown、复制会话、会话历史；
Todo：新建/编辑、启动、重试、取消、中断、上移/下移、删除确认、打开会话、筛选；
自动化与通知渠道：启停、立即运行、编辑、删除确认、测试、新建、刷新（两组都完整）；
终端：复制选中、清屏、重启、搜索、最近命令、失败命令解释、多行粘贴确认、页签重命名、关闭确认；
排除项（BACKLOG 明确不做）：文件页签拖拽/分屏/Pin、终端分屏（N1）、文件写入授权域（§2.12）、会话 fork（§2.12）。

## 4. 汇总 TODO

> 排期只看 §0 的三条（下表 1-3 与 6、8）。其余条目是落地时的参考做法，不排期。

### 4.1 批次一：右键菜单与批量动作（用户投诉主体，建议一批做）

| # | 动作 | 关联 | 落点 | 验收 |
|---|---|---|---|---|
| 1 | 目录行挂 `ContextFlyout`：暂存 / 取消暂存 / 丢弃整个文件夹 | SCM-01 | `SourceControlPanel.axaml:299-313`；`SourceControlViewModel` 新增 `StageFolder` / `UnstageFolder` / `DiscardFolder` | mock 仓库：一个目录下 3 个文件，右键暂存后「暂存的更改」组出现 3 条；取消暂存后回到「更改」 |
| 2 | 组头挂 `ContextFlyout`：只对本组批量；丢弃组内需二次确认 | SCM-02 | `SourceControlPanel.axaml:285-298`；VM 新增 `StageGroup` / `UnstageGroup` / `DiscardGroup` | 同时有 staged/unstaged 文件时，只对目标组生效，另一组不动 |
| 3 | 行选中模型 + 多选批量（Ctrl / Shift，右键作用于选中集合） | SCM-03（依赖五维审计 UI-06 的稳定身份） | `SourceControlPanel.axaml:314` 行改可选容器；VM 增 `SelectedEntries` | 选中 2 个文件右键暂存，两个都进 staged；单选时菜单只作用于该行 |
| 4 | 行尾 hover 快捷 `+` / `−` | SCM-04 | 文件行模板右侧 | 悬停出现、移开消失；点击后组别切换 |
| 5 | 行菜单补复制路径 / 资源管理器显示 / 加入 .gitignore / 文件历史 | SCM-09 | 复用 `FileTreeViewModel.RevealInExplorerOf`、`CopyPathOf` 的实现 | 四条各执行一次并回读结果（路径在剪贴板、资源管理器打开、.gitignore 多一行、历史浮层出现） |

### 4.2 批次二：状态可见性与大数据量

| # | 动作 | 关联 | 落点 | 验收 |
|---|---|---|---|---|
| 6 | 冲突单独可见（分组或徽标 + 计数），并提供「接受当前 / 接受传入 / 打开合并」 | SCM-07 | `ChangeTracker.SideLetter()` + `SourceControlPanel` 样式与菜单 | 造一个 `UU`：列表显示冲突徽标与计数；「接受当前」后文件内容为 ours 且进 staged |
| 7 | 重命名识别为 `R`（去掉 `--no-renames`，解析第二条路径） | SCM-08 | `SourceControlService.cs:195/239`、`GitChange` 增 `OrigPath`、行显示 `old → new` | `git mv` 一个文件：列表只有一条 R，diff 显示改名 |
| 8 | 变更列表过滤框 + 超过 500 条的「加载全部」 | SCM-12 | `SourceControlPanel.axaml` 顶部；`SourceControlService.ReadSnapshot(max)` | 1000 条变更：过滤「.uasset」只剩匹配项；点加载全部后第 501 条可点开 |
| 9 | 拉取/推送失败分类提示（先拉取 / 无上游 / 凭据） | SCM-11 | `SourceControlViewModel.cs:561-579` 增失败分类 | 造 non-fast-forward：提交框下方出现「先拉取」提示与按钮，而不是只弹 Git 输出 |

### 4.3 批次三：手势与高级操作（按需）

| # | 动作 | 关联 | 落点 | 验收 |
|---|---|---|---|---|
| 10 | 组头接收拖拽（拖入暂存 / 拖出取消暂存） | SCM-05 | 组头 `Border` 的 `DragDrop.AllowDrop` | 拖动一行到另一组后组别切换 |
| 11 | hunk 级暂存 / 还原（SCM diff 隐藏无意义的「接受」标记） | SCM-06 | diff hunk 头 + `git apply --cached` / `--reverse` | 一个文件两个 hunk，只暂存其一后 `git diff --cached` 只含该 hunk |
| 12 | 分支标签可点（切换 / 新建） | SCM-10 | `SourceControlPanel.axaml:20-22` | 点击弹出分支列表，切换后列表与状态栏同步 |
| 13 | 丢弃前备份 + 恢复入口 | SCM-13 | `DiscardFile` / `DiscardAll` / `DiscardFolder` | 丢弃后备份目录有文件；「恢复上一次丢弃」能还原 |
| 14 | 提交并推送 | SCM-14 | VM `CommitAndPush` | 提交成功后自动 push，失败按 4.2-9 提示 |

### 4.4 批次四：会话与聊天的可见性（每天撞上，建议随批次一之后做）

| # | 动作 | 关联 | 落点 | 验收 |
|---|---|---|---|---|
| 15 | 主会话页签条：标题 + 忙碌点 + 未读，点击切换、× 关闭，右键关闭其他/全部 | UIX-08 | `MainWindow.axaml` 中栏页头下新增 `ItemsControl`（样式 `Themes/Scoped.Details.axaml:472-483`，可照 Worker 条 `:2182-2202`）；命令 `ActivateSessionTab` / `CloseSessionTabAsync` 已有 | 开 3 个会话：页签条出现 3 条、忙碌点正确；折叠侧栏后仍可切换与关闭 |
| 16 | 助手消息「重新生成」+ 消息「引用」+ 「删除（本地隐藏）」 | UIX-10 | `App.axaml:337-344` 助手行动作条；`Rows.cs` 的助手行模型；`ComposerViewModel.AppendDraftBlock` 可做引用 | 重新生成：截断该回答后续行并重跑，旧回答不再重复显示；引用：输入框出现 quote 块 |
| 17 | 活跃会话行右键补「重命名 / 归档」 | UIX-09 | `MainWindow.axaml:444-456`；`RequestRenameSessionCommand` / `ArchiveSessionCommand` 已有，补 localId 适配 | 左栏当前会话右键可改名、归档后从列表消失且历史里可恢复 |

### 4.5 批次五：Workers / Todo 的管理面

| # | 动作 | 关联 | 落点 | 验收 |
|---|---|---|---|---|
| 18 | worker 行右键菜单 + 重命名（`SetLabel` 接线） | UIX-11 | `MainWindow.axaml:1949-2026`；`WorkerPool.cs:1374` | 改名后列表与后续通知都用新标签 |
| 19 | 删除 worker 二次确认（busy 时文案说明中断后果） | UIX-12 | `Overlays.cs:821-834`；复用 `InlineConfirmBar` / `ShowConfirm` | 点删除先出确认；取消后 worker 仍在运行 |
| 20 | worker 会话标签可关闭 + 批量停止 | UIX-13、UIX-14 | `MainWindow.axaml:2182-2202`、`:2402-2403`；VM 增 `CloseWorkerSessionTabCommand` / `StopAllWorkersCommand` | 关掉一个标签其余保留；批量停止后所有状态回 idle |
| 21 | Todo 多选 + 批量完成 / 取消 / 删除；指派职责 | UIX-15、UIX-16 | `TodoPageView.axaml:265-297`；`Services/Todo/TodoModels.cs:105-133` 增 `AssigneeRole` | 选中 5 条一次删除（只确认一次）；指派后行上显示职责徽章 |

### 4.6 批次六：文件 / 终端 / 状态栏的零散补口

| # | 动作 | 关联 | 落点 | 验收 |
|---|---|---|---|---|
| 22 | 文件树空白处右键新建（把 `ContextRow` 落到根/当前目录）、「在终端中打开」 | UIX-01、UIX-03 | `FileTreePanel.axaml.cs:95-100`、`:112-133` | 空白处右键出现可用菜单；「在终端中打开」起一个以该目录为 cwd 的终端 |
| 23 | 文件树复制 / 剪切 / 粘贴（含同名冲突确认） | UIX-02 | `FileTreeViewModel.cs:812-877` 新增原语 | Ctrl+C/V 一次复制一个文件与一个目录；同名时弹确认 |
| 24 | 文件树删除确认（目录或含 Git 变更的项） | UIX-04 | `FileTreePanel.axaml.cs:112-126` | Delete 后出确认条，取消不删 |
| 25 | 查看器 Ctrl+G 跳行、编码下拉重开、「用外部编辑器打开」 | UIX-06、UIX-07、UIX-05 | `FileViewerViewModel.cs:425/760-790`、`FileViewerPanel.axaml:66-109` | `:128` 直达第 128 行；GB18030 文件重开不乱码；外部编辑器能打开当前文件 |
| 26 | 终端「全选输出 / 导出输出」 | UIX-17 | `TerminalPanel.axaml:17-34` | 全选后复制得到整段缓冲；导出生成文件 |
| 27 | Diff 补 unified / 忽略空白 / 跳下一改动 | UIX-19 | `SourceControlService.LoadDiff` 加 `-w`；`DiffSplitRow` 增单栏模式；F7 在 `DiffHunks` 间跳 | 格式化提交只看真实改动；F7 依次定位每个 hunk |
| 28 | 状态栏分支段与 ahead/behind 段可点 | UIX-20 | `StatusBar/GitStatusBarItem.cs:75-86`、`MainWindow.axaml:74-92`；命令复用 `SourceControlViewModel` | 点分支出选择器；点 `3↑` 直接推送并回读状态 |

## 5. 与既有文档的关系

### 5.1 不重复的部分

| 既有条目 | 关系 |
|---|---|
| 五维审计 UI-05（SCM 列表未虚拟化） | 性能问题，与本文件的「动作缺失」正交；本文件 SCM-12 的「加载全部」落地后要连带看虚拟化 |
| 五维审计 UI-06（SCM 刷新 `Clear()` + 重建丢身份） | 本文件 SCM-03 多选的前置：没有稳定身份，多选会在每次刷新后丢失 |
| 五维审计 UI-07（每改动一次全量 `git status`） | 与本文件无关，属刷新频率 |
| `done/2026-11-30-scm-list-tree-menu.md` | 提供了 List/Tree 两种视图与 Git 溢出菜单；行内右键只覆盖**文件**四动作，目录节点从未有菜单，本文件是其补集 |
| `done/2026-12-18-file-tree-git-decorations.md` | 文件树的 Git 装饰与右键操作（复制路径 / 资源管理器）已实现；SCM-09 是把同一套动作补到 SCM |
| `BACKLOG.md` §4「明确不做」 | 「文件面板页签拖拽排序 / 分屏 / Pin」与 SCM 内部拖拽（SCM-05）不是同一件事，不冲突；终端分屏（N1）依旧不做 |
| `done/2026-09-02-worker-server-dotnet-vue.md:467` | 该文档明确要求「busy worker 删除先弹 force 确认」，UIX-12 是这条验收在 Avalonia 侧一直没落地 |
| `BACKLOG.md` §2.12（文件写 / SCM 写 / 会话 fork） | UIX-05 只记「查看器没有保存入口」，不重开授权方案；UIX-10 只收重新生成 / 删除 / 引用，完整 fork 仍留在 BACKLOG |
| 本文件 SCM-06 与 UIX-18 | 同一条（hunk「接受」只改审核标记），SCM 侧从「diff 与 SCM 不一致」看，UIX 侧从「点不到 Stage Hunk」看；落地一次即可，计数只算一次 |

### 5.2 用户口径

用户本轮原话是「不能右键文件夹整体 stage 或 unstage 等这种用户有明显感知的问题」，重点在「等」：
本文件把同一类（有 Git 能力、无 UI 入口）尽量收齐；判断标准是「成熟客户端里点得到，COAX 点不到」，
而不是「Git 支持而 COAX 不支持」（例如 `git bisect`、`git worktree` 这类命令行专属能力不进本清单）。

## 6. 未验证

- 右键菜单与拖拽在隐藏桌面无法自动化（`agent.md` §6 已知 PostMessage 对弹层无效），本文件的 SCM 条目全部是**代码级确认**，
  没有一次真实宿主点击取证；落地后需要一次前台桌面回归。
- SCM-05 拖拽：行是 `Button`，`Button` 会吃掉指针事件，`DragDrop.DoDragDrop` 需要从 `PointerPressed` 手动发起；Avalonia 12 下是否与 `ContextFlyout` 冲突未验证。
- SCM-07 冲突徽标：新增 `scmConflict` 样式需要在深色 / 浅色主题各验一次对比度（沿用 `CoaxPalette` 的语义色）。
- SCM-12 提高 `MaxEntries`：`ReadSnapshot` 一次 `git status` + `numstat` 在 5000 条变更时的耗时未测；
  探针 `source-control` 场景在 `BACKLOG.md` §3 已记为「不完整」，落地后要先补这个场景。
- SCM-13 备份目录：`%LOCALAPPDATA%\Coax` 下的清理策略（保留天数 / 体积上限）未定，需产品确认。
- 其他面板 19 条同样是**代码级确认**，没有一次真实宿主点击。其中三条需落地时先复核：
  - **UIX-08**：确认「主会话没有页签条」不是被别的容器（如 `ContentPresenter` 套的主题模板）渲染的。已用 AXAML 全量检索
    `SessionTabs` 只命中 `MainWindow.axaml:2182` 的 `WorkerSessionTabs`，但 `Themes/` 下若有隐式 `ItemsControl` 模板无法排除，需要在真机上看一眼。
  - **UIX-11**：`SetLabel` 无调用点已确认；但 worker 标签是否会被会话首条消息覆盖未追（`RefreshWorkerRows` 里可能重算 display name）。
  - **UIX-17**：终端正文右键由控件自身处理，`SelectAll` 是否能从外部触发取决于该控件是否暴露 `SelectAll()`（`TerminalPanel.axaml.cs:351/561` 只对搜索框调过）。
