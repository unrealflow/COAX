# 源代码管理：卡死修复 / List + Tree / Git 菜单（2026-11-30）

本轮落点：`desktop/Coax.Desktop` 的源代码管理页（`Services/SourceControlService.cs`、
`Services/ChangeTracker.cs`、`ViewModels/SourceControlViewModel.cs`、`Views/SourceControlPanel.axaml`、
`ViewModels/MainWindowViewModel.cs`、`Views/MainWindow.axaml`）。

## 1. 「容易卡死」的三个根因

修复前用 131 个变更 + 一个 1.36 MB 文件的临时仓库复现（探针：`COAX_PROBE_SOURCECONTROL=1`）：

| 现象 | 证据 |
|---|---|
| 整场探针 44.4 s，列表要等全部条目建完才出现 | `docs/evidence/2026-11-30-scm/baseline-big.probe.txt` |
| 树视图没有任何目录（`treeRows=120`、`treeTop=[]`） | 同上 |
| 打开大文件后 `diffLines=59908`，窗口卡住 | 同上 |

根因：

1. **扫描期就把每个文件 diff 一遍**：`RefreshAsync` 对每条 status 调 `BuildEntry`，读
   `git show HEAD:path` + 磁盘全文，再在 `ChangeEntry` 构造里跑 `TextDiff`（LCS 上限 4M 单元格，
   最多 120 条 × 2 MB）。CPU 与 GC 被这段工作占满，列表又必须等它全部结束才填充。
2. **树用绝对路径分层**：`ChangeEntry.Path` 是绝对路径，`Path.Split('/')`
   在 Windows 路径上只剩一段，目录节点永远建不出来（旧实现因此只是「换了个壳的平铺」）。
3. **Diff 覆盖层不虚拟化**：hunk / 行都是 `ItemsControl` + `TextBlock`，几万行会在 UI 线程上
   实例化几万个控件；大 lockfile 点开即卡死。

并发刷新还会叠加：页签切换、工作区切换、`Refresh` 按钮、操作后刷新都能同时触发一次全量扫描
（代次号只丢弃过期结果，工作照跑）。

## 2. 数据链重构

| 阶段 | 现在 |
|---|---|
| 扫描 | 一次 `git status --porcelain -z --no-renames --untracked-files=all` 出条目；一次 `git diff HEAD --numstat -z` 出每行 ± 计数；分支一次 `rev-parse`。扫描期不读文件内容、不算 diff |
| 列表行 | `ChangeEntry.Pending(path, code, folder, relativePath)`：状态字母 / 文件名 / 相对目录立即可见，± 计数由 numstat 回填（未跟踪文件没有 numstat，点开后再补） |
| 打开 diff | `SourceControlViewModel.EnsureDiffAsync` 在线程池读 `HEAD:path` + 磁盘内容并算 `TextDiff`；完成后 `Apply(payload)` 回填并触发 `DiffUpdated`，宿主的 Diff 覆盖层重填 |
| 并发刷新 | `_refreshing` 合并：扫描期间来的请求只置 `_refreshAgain`，当前扫描结束后补跑一次 |
| 大 diff | `FillDiffView` 以 3000 行为上限：hunk 行数超限时退回扁平列表并截断，标题下显示「diff 较大：仅显示前 3000 行（共 N 行）」 |
| 二进制 / 超大 | `LoadDiff` 照旧按 2 MB / NUL 字节给说明行，不再在扫描期触碰 |

`ChangeEntry` 的 `Added / Removed / DeltaText / DiffLines / Hunks` 从构造期定值改为可回填属性
（`DiffReady` / `StatsReady`），agent 台账的 eager 构造路径保持原语义。

## 3. List / Tree 两种模式

- 工具栏按钮与 ⋯ 菜单都能切换；菜单项「以列表形式查看 / 以树形式查看」，默认树。
- 「查看与排序」：按名称 / 路径 / 状态排序（树里目录始终按名称，文件按所选口径）。
- **默认折叠到首个分叉**（`SourceControlViewModel.RebuildTree`）：
  从工作区往下，一个目录只有一个子项时继续展开；遇到第一个有多个子项的目录就停，
  该目录本身展开（显示它的子项），再往下的目录默认收起。
  - 工作区 A/B/C 都有改动 → 初始只显示 A、B、C 三个目录（都收起）；
    实测 `top=[A/ closed | B/ closed | C/ closed | big-lock.txt/ file] level1=[]`；
  - 只有 A 有改动 → A 是单链，展开后显示 A1 / A2 / A3；
    实测 `top=[A/ open] level1=[A1.txt | A2.txt | A3.txt]`；
  - 根目录直接改动的文件与目录同级显示。
- 用户点过的目录记在 `_folderOpen`；刷新后保留显式开合，没点过的按默认规则重算。
- 树的层级来自 `ChangeEntry.GitPath`（相对仓库根、`/` 分隔），目录节点带递归变更数。

## 4. Git 菜单

⋯ 按钮的 `MenuFlyout` 对标 VS Code SCM 标题菜单（中文标签，结构与截图逐项对应）：

| 菜单 | 项 |
|---|---|
| 顶栏 | 以列表形式查看 / 以树形式查看（随当前形态切换文案） |
| 查看与排序 ▸ | 按名称 / 按路径 / 按状态排序；以列表 / 以树形式查看 |
| 仓库 | 拉取 / 推送 / 克隆… / 签出到… / 获取 |
| 作者 | 添加共同作者…（追加 `Co-authored-by:` 到提交说明） |
| 提交 ▸ | 提交 / 提交已暂存的更改 / 提交所有更改 / 提交（修改上次提交）/ 撤销上次提交… |
| 更改 ▸ | 暂存所有更改 / 取消暂存所有更改 / 丢弃所有更改… |
| 拉取、推送 ▸ | 拉取 / 推送 / 同步（拉取后推送） |
| 分支 ▸ | 创建分支… / 重命名分支… / 删除分支… / 合并分支… |
| 远程 ▸ | 添加远程… / 移除远程… |
| 贮藏 ▸ | 贮藏更改 / 弹出贮藏 / 应用贮藏 / 删除贮藏… |
| 标签 ▸ | 创建标签… / 删除标签… |
| 底部 | 显示提交图 / 可视化仓库历史 / 显示 Git 输出 |

实现要点：

- 所有命令走 `SourceControlService.RunResult`（capture stdout + stderr、非交互环境
  `GIT_TERMINAL_PROMPT=0` / `GCM_INTERACTIVE=never` / `GIT_OPTIONAL_LOCKS=0`、超时终止），
  结果写进面板底部的「Git 输出」；失败自动展开。
- 分支 / 远程 / 贮藏 / 标签选择用面板内的提示条（下拉框）；破坏性操作
  （丢弃所有更改、丢弃单个文件、删除贮藏、删除标签、撤销上次提交）先弹确认。
- 提交说明在列表上方（Ctrl+Enter 提交已暂存更改）。
- 文件行右键：暂存更改 / 取消暂存 / 丢弃更改… / 打开文件。

## 5. 取证

命令（两种仓库都用）：

```pwsh
$env:COAX_PROBE_SOURCECONTROL='1'
pwsh -File run.ps1 -Dev -NoBuild -Cwd <repo> -Shot <dir> -ShotWait 3 -ShotExit -Quiet -Wait
# 暂存 / 取消暂存链路（只对临时仓库开）：
# $env:COAX_PROBE_SCM_GITOPS='1'
# 全量菜单动作清单（本地 bare 远端夹具）：
# $env:COAX_PROBE_SCM_GITOPS='2'
# 慢 git 响应（PATH 前置一个只在 git 枚举命令上 sleep 1.5 s 的 git.exe 垫片）：
# $env:COAX_PROBE_SCM_SLOWGIT='1'
```

| 指标 | 修复前 | 修复后 |
|---|---|---|
| 131 变更 + 1.36 MB 文件，整场探针 | 44.4 s | 10.4 s（结构定稿后构建实测，含启动 + 5 张截图） |
| 列表出现 | 等全部条目建完 | `listMs=246–322` |
| 树顶层 | 无目录（`treeTop=[]`） | `A/ closed · B/ closed · C/ closed` + 根目录文件 |
| 只有 A 有改动 | 无目录 | `A/ open` + `A1/A2/A3`（`only-a.probe.txt`） |
| 大文件 Diff | `diffLines=59908`（卡死） | `diffLines=3000` + 截断说明 |
| 菜单 | 无 | 38 个叶子项全部绑定命令（`menu-items.txt`） |
| 暂存 / 取消暂存 | 无 | `gitopsMs=399`，`[exit 0]` |
| 选项型命令响应（慢 git 1.6 s） | UI 线程阻塞到枚举完 | 浮层 `execMs=6`，候选 1 664 ms 后到位（`slowgit.probe.txt`） |
| 全量菜单动作 | 未逐条验证 | 38 个叶子项全部映射到执行用例，38/38 `ok`（`menu-coverage.txt`） |

证据：`docs/evidence/2026-11-30-scm/`（`baseline-big.probe.txt`、`after-big.probe.txt`、
`after-small.probe.txt`、`only-a.probe.txt`、`sweep.probe.txt`、`slowgit.probe.txt`、
`gitops-sweep.txt`、`menu-coverage.txt`、`menu-items.txt`、`01-scm-tree.png`…`08-scm-menu-presenter.png`）。

## 6. 复核整改（round-01 review）

review 的 FAIL 落在两条 P1：菜单的选项型命令仍在 UI 线程同步跑 git；「全部 Git 功能」只有结构绑定与
暂存 / 取消暂存两个写操作。整改与证据：

| 复核项 | 整改 | 证据 |
|---|---|---|
| P1：分支 / 远程 / 贮藏 / 标签在 UI 线程枚举 | `ShowOptionsPrompt` 先开浮层，候选走 `Task.Run`，回来按代次号填；枚举期「确定」禁用、`PromptAccept` 拒绝执行；取消 / 新提示会丢弃迟到的结果 | `slowgit.probe.txt`：垫片把 `for-each-ref` 拖到 1.6 s，`execMs=6`、`immediate[open=True loading=True options=0 acceptEnabled=False]`、`loadMs=1664`；取消后 `afterLate[open=False options=0]` |
| P1：「全部 Git 功能」未逐条执行 | 新增 `COAX_PROBE_SCM_GITOPS=2` 全量清单：先 dump 菜单叶子项路径，再逐条执行，最后按「叶子路径 → 用例」映射出覆盖表。执行 39 步（含 3 次准备提交 / 贮藏），每步以最后一条 `[exit N]` 判定成功；覆盖表把 38 个叶子项逐项标 ok / FAIL / NO-CASE | `menu-coverage.txt`：`leaves=38 mapped=38 ok=38`，逐项带用例 id 与结果；`gitops-sweep.txt` 是执行流水（提交 4 种、暂存 / 取消暂存 / 丢弃、拉 / 推 / 取 / 同步、分支 5 种、标签 2 种、贮藏 4 种、远程 2 种、克隆、撤销、提交图、可视化历史、输出开关、视图与排序） |
| P2：菜单没有截图 | 弹出层是独立 `PopupRoot`，`Popup.OpenedPopups` 取不到；从 `PopupFlyoutBase._popupLazy` 拿到 Popup，渲染 host | `08-scm-menu-presenter.png`（166x577，OCR 读回 17 项）；`sweep.probe.txt` 的 `menuShot popup presenter=166x577 host=PopupRoot` |
| P2：列表 >500 条截断 | 仍为已知限制（本轮未换虚拟化面板） | 见 §7 |

顺带修掉的问题（全量清单跑出来的）：

- 丢弃所有更改先 `git reset` 再 checkout + clean：已暂存的新文件原来会留在 index 里
  （旧实现 `dirty=A undo.txt`，整改后 `dirty=none`）。
- 丢弃单个已暂存新文件（`A` / `AM`）先 `reset HEAD -- path` 再 `clean -f`，不再走会报错的 checkout。

## 7. 限制 / 未验证

- 38 个叶子项全部映射到执行用例（`leaves=38 mapped=38 ok=38`），映射表在 `menu-coverage.txt`；
  排序与视图只核对属性状态，没有逐项截图。
- 远端夹具是本机 bare 仓库：验证了命令构造、非交互环境、输出与本地传输；真实 HTTPS / SSH 远端、
  凭据与网络失败分支未验证。
- 列表仍是 `ItemsControl`（不虚拟化），上限 500 条；更大的仓库需要先换虚拟化面板（未做）。
- Diff 截断阈值 3000 行是经验值，未做逐档帧时间对比。

## 8. 2026-11-30 反馈：切回页签 / 跟随工作区 / 点击开 Diff

三个反馈点的根因与修法：

| 反馈 | 根因 | 修法 |
|---|---|---|
| 切到其他页签后切不回源代码管理 | 页签条点击按 key 解析 kind 的上下界写成了 `AgentRunsTabIndex`（4），源代码管理是 5：点它的页签落到终端分支按实例 id 找不到就静默返回；页签上的 × 同样收不掉 | `SelectDetailsTab` / `CloseDetailsTabCore` / `ClosePaneTabAt` 的上界改为 `SourceControlTabIndex`；`FocusNextOpenTab` 的编号空间同步到 5 |
| 源代码管理没有跟着当前 Session / 工作区走 | `ApplyWorkspaceState` 为 FileTree / FileViewer 等发了变更通知，唯独漏了 `SourceControl`；右栏 `ContentControl Content="{Binding SourceControl}"` 因此一直挂着第一个工作区的 VM，列表、Git 菜单与行点击都落在后台工作区 | 切工作区时补发 `SourceControl` 与 `SourceControlTabOpen`；同时收起 Diff 覆盖层并清空选中项（上一条 diff 属于别的仓库） |
| 源代码管理里点击打不开 Diff | 页面绑在旧工作区的 VM 上时，行的 `OpenDiffCommand` 走的是那个 VM，`DiffRequested` 回调按 `ReferenceEquals(state, _state)` 判定后丢弃；另外 `OpenDiffCommand` 不允许并发，一条 diff 生成期间其余行全部不可点 | 随上一条修复后点击落在当前 VM；`OpenDiff` 改为 `AllowConcurrentExecutions = true`，加载中仍可切看别的文件（迟到结果按当前选中项过滤） |

取证（同一夹具、同一探针，只回退这三处改动跑 A/B）：

| 探针行 | 修复前 | 修复后 |
|---|---|---|
| `tabSwitch` 从工作台 / 文件 / 检查器点「5」 | `tab=3 panel=False`、`tab=0 panel=False` | `tab=5 panel=True` |
| `tabSwitch` 点 SCM 页签的 × 再点回页签 | `close5 sourceTab=True`（没关掉），`reopen5 panel=False` | `close5 tab=0 sourceTab=False`，`reopen5 tab=5 panel=True` |
| `rowClick`（列表第一条的 Button 的绑定命令） | `open=True selected=A1.txt same=True` | 同左（当前工作区本来就正常） |
| `wsSwitch.after`（切到第二个仓库） | `hostBound=False panelVm=False`，列表仍是 A1.txt | `hostBound=True panelVm=True rows=second.txt` |
| `wsSwitch.click`（新工作区里点第一行） | `param=A1.txt open=False` | `param=second.txt open=True selected=second.txt` |
| `wsSwitch.back`（切回原工作区） | `selected=A1.txt`（旧选中项残留） | `selected=- diffOpen=False` |

证据：`docs/evidence/2026-11-30-scm/tab-switch.probe.txt`（修复后）、
`tab-switch.before.probe.txt`（回退三处改动）、`09-scm-row-diff.png`、`10-scm-ws2.png`、
`11-scm-back.png`；全量截图回归 112 PNG / `err.txt` 0 字节 / exit 0。

## 9. 多工作区 / 多 Session 切换复查（第二轮）

验收基准是用户原话：同一窗口里多 Session 来回切换、多个 Session 任务并行推进。复查只有一条主线：
**切换之后，视图是否仍指向正确的对象**（工作区 / 会话 / 页签 / 面板 VM / 布局 / 滚动位置）。

取证入口都可复跑：

| 探针 | 环境变量 | 覆盖 |
|---|---|---|
| 跨工作区 + 跨会话切换 | `COAX_PROBE_SESSIONSWITCH=1` | 页签集合与选中、面板 VM 归属、A/B 会话流不串、快速连切 30 次、列宽与窄窗不漂移 |
| 每会话 / 每工作区状态 | `COAX_PROBE_SESSIONLEAK=1` | 草稿、待发图、滚动位置、WCI 命中、空工作区投影、窄窗切页签 |
| 工作区作用域 | `COAX_PROBE_WORKSPACES=1` | 每工作区的 store 路径 / agent 行 / 会话作用域 |
| 性能场景 | `COAX_PROBE_PERF=1` | 会话切换、流式追加、多会话并行 |
| 全量截图 | 无（`-Shot`） | 112 张：布局 900–1600、页签 0–6、窄轨、主题、会话、终端、SCM |

### 9.1 复查结论

| # | 现象 | 触发路径 | 根因（file:line） | 级别 | 状态 |
|---|---|---|---|---|---|
| 1 | 切到其他页签后点不回源代码管理，页签上的 × 也收不掉 | 点页签 / 点 × | 页签 key→kind 解析的上界写成 `AgentRunsTabIndex`(4)，SCM 是 5 | 功能 | 已修（§8）：`MainWindowViewModel.cs:2769`、`2795`、`2838`、`2852` |
| 2 | 切工作区后 SCM 列表 / Git 菜单 / 行点击仍落在上一块仓库；旧 diff 与选中项残留 | 切工作区 | `ApplyWorkspaceState` 漏发 `SourceControl` / `SourceControlTabOpen`；Diff 覆盖层与选中项没清 | 功能 | 已修（§8）：`MainWindowViewModel.cs:1216`、`1274`、`1306-1307` |
| 3 | 页签 5（SCM）在布局落盘 / 恢复时被夹成 0 | 重启、切回工作区 | `LayoutStore.Normalize` 夹到 0..4，`NormalizeKinds` 丢掉 kind>4 | 功能 | 已修：`Services/LayoutStore.cs:17`、`221`、`238`、`261` |
| 4 | 窄窗切工作区时侧栏从 56 rail 抬成 280 覆盖层，列宽漂移 | 快速连切 | `QueueLayoutRestore` / `QueueSwitchPrewarm` 按「偏好展开」重推 `_narrowExpanded` | 外观 | 已修：`MainWindow.axaml.cs:6184-6196`、`5518-5530` |
| 5 | 窄窗里点右栏页签，侧栏同样被抬成 280 覆盖层 | 窄窗 + 点右栏页签 | `OnViewModelPropertyChanged` 把 `DetailsOpen` / `DetailsTab` / `DetailsMaximized` 的任何变化都当作手动展开 | 外观 | 已修（本轮）：`MainWindow.axaml.cs:6229-6233`；A/B 见 9.3 |
| 6 | 同一工作区里，A 会话的未发送草稿 / 待发图带到 B | 切会话 | 草稿与待发图挂在 `WorkspaceState` / VM 的单份字段上 | 功能 | 已修：`SessionRuntime.cs:198-216`、`MainWindowViewModel.cs:1093`、`1169`、`5375`、`5392` |
| 7 | 切回会话时滚动条停在上一块内容的位置，文本选区指向已不可见的行 | 切会话 / 切工作区 | 滚动偏移没按会话记；换会话时没人清选区 | 功能 | 已修：`SessionRuntime.ScrollOffset`、`MainWindow.axaml.cs:6576-6600` |
| 8 | WCI 查询词按工作区换了，命中列表还是上一块仓库的文件 | 切工作区 | 命中列表是 VM 单份 | 功能 | 已修：`WorkspaceState.cs:126-131`、`MainWindowViewModel.cs:1325-1326`、`11765-11772` |
| 9 | 并行载入两条历史会话时，一条收尾会清掉另一条的免重放抑制 | 同时 load A / B | `SuppressReplayFor` 挂在 `WorkspaceState`（每工作区一份） | 功能 | 已修：`SessionController.cs:196`、`693`、`MainWindowViewModel.cs:6824`、`6958` |
| 10 | 后台工作区的 agent 终端输出会把前台「Agent 运行」页的抽屉滚走 | A 会话在跑，用户在看 B | 输出合批回调不校验工作区与前台页 | 外观 / 功能 | 已修：`MainWindow.axaml.cs:10843-10868` |
| 11 | 切工作区尾块里，workflow 目录扫描与 Background 档的 idle 打点抢同一档 | 切工作区 | `RefreshWorkflows` 同步扫 global / workspace 两个根 | 性能 | 已修：退到 `ContextIdle`，`MainWindowViewModel.cs:11188-11220` |
| 12 | 后台会话的流式内容 / 状态写进当前会话视图 | 并行流式 | 不成立：`_renderTarget` + `TargetIsActive` 已按 runtime 分派 | — | 复核实测无缺陷（`C2/no-cross-stream PASS`，A/B 六轮 own/foreign 判定正确） |

本轮新增的改动点：

- `Views/MainWindow.axaml.cs:6229-6233`：窄窗手动展开只认 `SidebarCollapsed` 翻转。
- `Views/MainWindow.axaml.cs:10575`、`10582`、`10601`：`RestoreLayoutFor` 增加
  `layout.restore.side / panes / done` 三个 StartTrace 打点（未开 trace 时只多一次布尔判断），
  把「列布局恢复」拆成可归因的阶段。
- `Views/MainWindow.SessionLeakProbe.cs`：新增 E1（窄窗切右栏页签）与 `IsoShellChrome`
  （四列实际宽度 + rail / 内容区可见性），把第 5 条做成可复跑的 A/B。

### 9.2 性能

30 次切换（28 次热切换）的 `begin→end` 与 `begin→idle`，三次修复后运行与一次修复前基线：

| 运行 | 状态 | `begin→end` 中位 / 最大 | `begin→idle` 中位 / 最大 |
|---|---|---|---|
| sws3 | 本轮修复前 | 23.12 / 83.24 ms | 145.56 / 312.06 ms |
| sws7 | 页签编号 + 窄窗推导修好 | 25.18 / 77.38 ms | 169.70 / 313.01 ms |
| sws8 | 加阶段打点 | 23.26 / 66.86 ms | 153.08 / 336.28 ms |
| sws10 | 最终（含第 5 条） | 25.61 / 78.74 ms | 144.59 / 327.13 ms |

同版本内的波动（中位 23–30 ms、最大 64–79 ms）大于两次运行之间的差异：这批改动的目标是正确性，
没有在切换路径上新增同步工作。sws10 的阶段分解（中位，按目标工作区）：

| 阶段 | A（2 个终端页签） | B（0 个终端页签） |
|---|---|---|
| `vm.SidebarCollapsed` 赋值（含一次面板实例化） | 9 ms | 8 ms |
| `RestoreLayoutFor`（页签集合 + 列宽） | 11.5 ms | 39.3 ms |
| `SaveLayout` / `Ensure` | 0.1 ms | 0.1 ms |
| 整个 `begin→end` | 21 ms | 51 ms |

- `begin→idle` 是 Background 队列排空：Render 档的布局恢复本身 0.2–1.2 ms，后面排着延后的
  `WorkspaceLauncher.Remember` 与新一帧渲染。首帧在 `end` 前提交，这个数不能当「切换卡顿」读。
- A→B 多出的 ~28 ms 落在 `RestoreLayoutFor` 的右栏面板实例化 / 终端视图摘除（A 有 2 个终端页签、
  B 为 0；B→A 是挂回，11.5 ms）。这是「按工作区缓存终端视图、切走只脱离面板」的固有成本，
  本轮只定位到阶段，未改实现。
- 切换路径上没有新增同步 IO：`SaveLayout(persist:false)` 只改内存快照；`Remember` 在 Background 档，
  且工作区注册表首次读入内存后不再回读磁盘；workflow 目录扫描退到 `ContextIdle`；
  worker / workflow / 检查器通道投影走 `QueueWorkspaceRuntimeProjection`。
- 连切 30 次没有累积漂移：首末两轮列宽、页签集合、选中页签一致
  （`C3/layout-no-drift`、`C3/tabs-stable`、`C3/tab-selection-stable` 全 PASS）。

### 9.3 A/B 对照

| 探针 | 修复前 | 修复后 |
|---|---|---|
| E1 窄窗切右栏页签（82） | `[FAIL] narrowExpanded False->True`, `rail=True sideContent=False -> rail=False sideContent=True` | `[PASS] narrowExpanded False->False`，`rail=True sideContent=False` 前后不变 |
| C3 列布局不漂移（81） | `[FAIL] diffs=narrowExpanded False->True; rail True->False; sideContent False->True`（sws3） | `[PASS] narrowExpanded=False rail=True sideContent=False`（sws10） |
| A2/A3 草稿归属（82） | `[FAIL] A2 input='DRAFT-S1-…'`、`[FAIL] A3 input='DRAFT-S2-…'` | `[PASS] A2 input=''`、`[PASS] A3 input='DRAFT-S1-…'` |

### 9.4 证据

`docs/evidence/2026-11-30-session-switch/`：

| 文件 | 内容 |
|---|---|
| `81-session-switch.probe.txt` | sws10，最终构建，`pass=20 fail=0` |
| `switch-trace-sws10.txt` | 30 次切换的 `COAX_START_TRACE` 阶段打点（含 `layout.restore.*`） |
| `81-session-switch.c3-before.probe.txt` | sws3，修复前 `C3/layout-no-drift FAIL` |
| `82-session-isolation.probe.txt` | 每会话 / 每工作区状态，`pass=16 fail=0` |
| `82-session-isolation.narrow-before.probe.txt` | 回退第 5 条改动，`E1 FAIL` |
| `82-session-isolation.draft-before.probe.txt` | 草稿按会话隔离前，`A2/A3 FAIL` |
| `63-workspace-scopes.probe.txt` | 每工作区 store / agent / 会话作用域 |
| `72-perf-scenes.txt` | `session-switch` 46 帧 f50=18.7 f95=38.0 fmax=42.9；`multi-session` 207 帧 fmax=67.7 |
| `41-layout.probe.txt`、`42-layout-three-column.probe.txt`、`50-layout-interactions.probe.txt` | 列宽 / 窄窗 / 中缝交互读数 |

截图与布局轨迹留在 `.tmp/evidence/2026-11-30-session-switch/`：
`shots-final2/`（112 PNG、`err.txt` 0 字节、exit 0）、`layout-trace-sws.txt`、`sws10/*.png`。

### 9.5 已知未处理限制

- 沿用 §7：SCM 列表未虚拟化（上限 500 条）；真实 HTTPS / SSH 远端与凭据分支未验证。
- 探针夹具在清理时报 `[CLEANUP] wsA/wsB delete=failed:IOException`：应用仍持有 git 进程 / 文件监视句柄，
  目录留在 `%TEMP%` 下。不是产品缺陷，未改。
- A→B 方向的 39 ms 只定位到 `RestoreLayoutFor` 阶段，未细分到具体控件；本轮未改（终端视图按工作区缓存的
  固有成本）。
- Toast 与 Agent 运行记录抽屉是窗口级单例：toast 是瞬态提示；抽屉条目带工作区标签、点条目会先切工作区，
  因此不按工作区隔离。
- `ShellTheme.Shared` 是窗口级主题，切工作区不换主题（设计如此）。
- `GrokLaunchProfile` 的 `--no-leader` 开关未改动。

## 10. 多工作区 / 多 Session 切换复查（第三轮：后台台账与审批归属，2026-11-30）

复核意见引用的是更早的源码快照，行号与当前工作树已经不符。本轮按要求先逐行核对当前源码，
再补修仍然存在的窗口级取值，并把每一项做成可复跑的探针断言。

### 10.1 逐条核对（当前源码）

| 复核项 | 复核指认 | 当前落点 | 结论 |
|---|---|---|---|
| P0 后台工作区可读 / Keep / Undo 当前台账 | `:1401-1404`、`:12069-12117` | `MainWindowViewModel.cs:1579` 闭包捕获 `state`；`:12373` 用 `state.Runtime?.Changes`；`WorkspaceRuntime.cs:63/69/127` 同一委托注入 MCP | 已修；F5/F6/F9 + A/B 见 10.3 |
| P0 审批 / elicitation / 退出计划模式落到当前会话 | `:5766-5770`、`:5795-5796`、`:7645-7743` | `:5991-5997` 卡片写 `runtime.Rows`；`:6022-6024` 三个 handler 都捕获 runtime；`:7829` `ShowPermissionCard(runtime, ...)` | 已修；G7 |
| P1 创建 / 重启 / 回收未固定工作区 | `:5891-5922`、`SessionController.cs:43-166` | `CreateSessionAsync(..., workspace)`；`SessionController.cs:50` 预设优先 `workspace.SelectedAgent`；`RestartAsync` `:6123` 捕获；`RehydrateSessionAsync` `:5344` 传 `runtime.Workspace`；服务 / MCP / 失败恢复都带 workspace | 已修（本轮补 `workspace.SelectedAgent`）；F2-F4 |
| P1 后台会话写盘进当前 Changes | `:5757-5763` | `:5978` 起用 `runtime.Workspace ?? _state` 取属主 tracker | 已修（代码核对；F9 覆盖台账归属） |
| P1 历史列表慢回包覆盖 | `:8484-8542` | `:8763` 分页 / 游标 / 加载态挂在 `WorkspaceState`，`SessionPageSeq` 丢弃旧回包 | 已修；G3/G4 |
| P1 置顶只在启动时加载 | `:564`、`:8222-8255`、`:8588-8594` | `:8498` `LoadPins(state)` 在 `CreateWorkspaceState` 里逐工作区装载；`_pinnedSessions => _state.PinnedSessions` | 已修；G1/G2 |
| P1 模型 / 强度回包未固定 runtime | `:3980-4000`、`:4179-4190` | `:4159` / `:4363` 先捕获 runtime；成功路径 `:4377` 写回 `runtime.EffortId` | 已修（代码核对；mock 无声明强度，G/effort 记 INFO） |
| P1 后台回合污染当前圆环 / 去重基线 | `:6754`、`:6973-6977` | `:4667` 门控按 `(_renderTarget ?? _activeSession)`；`:7237-7244` 只写目标会话；`:7017` 权威值先落 runtime | 已修；H1/H2 |
| P1 Inspector 主通道跨会话混流 | `:2043`、`:5830-5836` | `:396` `primary:<workspaceId>:<localId>`；通道列表按 runtime 建 | 已修；G5 |
| P1 复核胶囊未按工作区恢复 | `:1478`、`:3167-3172` | `:1648` 回路归创建它的工作区，`Changed` 只投影当前；`:1468` 切回按快照重投影 | 已修；G6 |
| P1 热切换同步 `TryStartNoGCRegion` | `MainWindow.axaml.cs:5971` | `:5970` 仅在热切换、堆 < 256 MB、无跳闸时尝试；`:5979` 预占 > 4 ms 立即退出并跳闸 20 次 | 已修（代码核对 + 81 C4 耗时） |

本轮实际新增的代码：

- `ViewModels/SessionController.cs:50`：创建会话的 agent 预设优先取发起方工作区的
  `workspace.SelectedAgent`，`host.CurrentAgentPreset` 只作兜底（后台工作区建会话不再用前台页头的选择）。
- `Services/WorkspaceRuntime.cs:63/69`：暴露该工作区实际注入 MCP 的 `ChangeSnapshot` 委托，
  探针直接调用同一实例验证台账归属。
- `ViewModels/MainWindowViewModel.cs`：新增 `ProbeCreateSessionInAsync`、`ProbeChangeSnapshotInAsync`、
  `ProbePinsIn`、`ProbePageSeqIn`、`ProbeInsChannelIds`、`ProbeReviewLoopId`、`ProbePermissionCardIn`、
  `ProbeElicitationCardIn`、`ProbeTurnUsedIn`、`ProbeSendInAsync` 等取证入口（只读或最小注入，不改生产路径）。
- `Views/MainWindow.SessionLeakProbe.cs`：新增 F（后台建会话 + 台账归属）、G（置顶 / 历史页 / 检查器 /
  复核回路 / 审批卡）、H（后台回合用量）三组断言；G3/G4 显式等待后台刷新收尾，避免「加载中」去重造成假失败。

### 10.2 探针结果

可复跑入口（`D:\SDK\COAX`）：

```powershell
$env:COAX_PROBE_SESSIONLEAK='1'
pwsh -NoProfile -File run.ps1 -Dev -NoBuild -Cwd D:\SDK\COAX `
  -Shot docs\evidence\2026-11-30-session-ownership\iso-shots -ShotWait 3 -ShotExit -Quiet -Wait
```

`82-session-isolation.probe.txt`：`pass=35 fail=0`（耗时 68.5 s）。本轮新增读数：

| 断言 | 读数 | 覆盖 |
|---|---|---|
| F2/F3/F4 | 后台建 B 会话成功；当前活动仍是 A 的 `session-1`；A 会话数 2 → 2 | 创建路径固定工作区 |
| F5/F6/F7 | 当前 A：A 台账 1、B 台账 0；切到 B：A 仍 1、B 仍 0 | `change_snapshot` 读属主台账 |
| F8/F9 | 两块各 1 条；对 B 执行 Keep 后 A 仍为 1、B 为 0 | Keep 不跨工作区 |
| G1/G2 | A 置顶集合含 `session-1`，B 为空 | 置顶按工作区 |
| G3/G4 | B 刷新 `seq 1→2` 时 A 保持 `seq=1`；切回 A 刷新 `1→2` 时 B 保持 2 | 历史页缓存 / 代次 |
| G5 | `primary:ws-…:session-1`、`primary:ws-…:session-2` 两条独立通道 | 检查器按会话 |
| G6 | A 的回路实例 id 往返一致，且与 B 不同 | 复核回路按工作区 |
| G8 | `buckets=1 channels=3` | 检查器报文桶按通道回收 |
| G7 | 当前显示 A 时向后台 B 投权限卡 + 表单：B 新增 2 张卡，A 仍 0 张 | 审批 / 表单归属 |
| H1/H2 | 后台 B 回合结束后当前圆环 `0 → 0`；B 自己记录了用量（`set`） | 后台回合不污染当前 |

切换探针 `81-session-switch.probe.txt`：`pass=20 fail=0`，30 次切换（28 次热切换）
`begin→end` 中位 22.81 ms / 最大 65.58 ms，`begin→idle` 中位 158.15 ms / 最大 315.63 ms。

### 10.3 A/B（P0 台账归属）

把 `MainWindowViewModel.cs:1579` 临时退回窗口级 `ChangeSnapshotFromMcpAsync(_state, args)`，
其余代码不变，同一探针得到 `82-session-isolation.ab-before.probe.txt`：

| 断言 | 修复后 | 退回窗口级 |
|---|---|---|
| F5 `ledger-read-owner` | `a=1 b=0` PASS | `a=1 b=1` FAIL |
| F6 `ledger-a-from-b-view` | `a=1` PASS | `a=0` FAIL |
| F9 `keep-b-not-touch-a` | `a=1 b=0` PASS | `a=0 b=0` FAIL |

退回后 `pass=31 fail=3`，三处失败正好对应复核指认的串台账路径；恢复闭包后回到 `35/0`。

### 10.4 截图与构建

- `build.ps1 -Dev -Fast -Force`：`Build succeeded. 0 Warning(s) 0 Error(s)`（告警已按根因清零）。
- 全量截图回归：`docs/evidence/2026-11-30-session-ownership/shots/`，112 PNG、`err.txt` 0 字节、exit 0。
- 隔离探针自带首屏截图：`iso-shots/00-main.png` + `00-main.tree.txt` / `00-main.style.txt`。

### 10.5 已知未处理限制

- mock 的 prompt 结果没有回合级顶层 token（只有 `_meta.usage` 会话累计），H2 因此断言
  「后台会话记录了自己的用量」而非非零圆环值；真实 agent 的圆环值来自 `_meta.totalTokens`。
- `ActivateSession` 无法把另一个工作区的会话切到当前列表，这是既有产品行为；修复后
  后台审批卡落在该会话自己的流并计未读（G7 覆盖）。
- 真实 HTTPS / SSH 远端与 SCM 列表虚拟化仍未覆盖，沿用上一轮限制。
- `_insByChannel` 是窗口级归档字典，键含 `workspaceId + localId`（不构成时间线混流）；
  通道列表重建时按存活 id 回收（`MainWindowViewModel.cs:11617-11620`），见 §11 S4。

## 11. 复核整改（round-02：截断提示 / gitops 护栏 / 选中重映射 / 归属兜底，2026-11-30）

外部复核提出 9 条问题，逐条核实后的处理与证据：

| 编号 | 问题 | 处理 | 证据 |
|---|---|---|---|
| S1 | 500 条上限静默丢变更 | `RepoSnapshot.Truncated`；`ParseStatus` 扫到第一条被丢弃的有效记录即置位，列表与提示同源；`Summary` 显示「N+ 个变更（仅显示前 500 条）」 | `review-fixes/scm-500-truncation.probe.txt`：`summary=500+ 个变更（仅显示前 500 条） rows=500 stats=500`；`scm-500-truncation.png` OCR 同文 |
| S2 | `COAX_PROBE_SCM_GITOPS=2` 可对任意仓库跑 39 步破坏性清单 | 执行前把根目录规范化后与 `%TEMP%` 比对；不在其下直接 `gitops SKIPPED`，不写 `67-scm-gitops.txt`（`MainWindow.SourceControlProbe.cs:222-238`） | `scm-gitops-guard.probe.txt`：`gitops SKIPPED root=D:\coax-guard-7d8f6e1d（仅允许 %TEMP% 下的夹具仓库）`；夹具 `HEAD=18ac169`、`branches=* master`、`status=1` 未变 |
| S3 | 刷新 / 暂存后选中 diff 与列表脱钩 | 新增 `ChangesRebuilt` 事件；宿主按 `GitPath` 把 `SelectedDiffFile` 重映射到新条目 | `scm-500-truncation.probe.txt`：`gitops.remap expectPath=d1/f001.txt open=True selected=d1/f001.txt inList=True ready=True changes=500` |
| S4 | 检查器报文桶只增不回收 | `_insByChannel` 在通道列表重建时按存活 id 回收（`MainWindowViewModel.cs:11617-11620`） | `82-session-isolation.probe.txt`：`G8/inspector-buffers-bounded buckets=1 channels=3` |
| W1 | `runtime.Workspace ?? _host.Workspace` 静默兜底 | 显式判空并记一条 `PostAgentLog`（`SessionController.cs:221-225`） | 读码核对 |
| W2 | `WorkerUiEntry.Sessions` 用 `new` 隐藏基类成员 | `Sessions` 下沉到 `WorkerListItem`，派生类不再声明；两种静态类型读到同一成员 | `WorkerService.Api.B.cs:57` 构造赋值；编译 0 warning |
| C1 | `Note` 兜底路径重复 | `EnsureDiffAsync` 不再写「正在生成 diff…」，条目只承载结果，加载中文案由宿主 `DiffDisplayNote` 兜底 | `SourceControlViewModel.cs:263-270`、`MainWindowViewModel.cs:8424` |
| R1 | 「选项枚举读错根」 | 不成立：`_root` 是构造时固定的只读字段，VM 按工作区各建一份；旧浮层跨切换残留已在 round-01 修复 | `wsSwitch.back hostBound=True panelVm=True diffOpen=False selected=-` |
| P1 | 探针进发布产物 | 保留：探针只由环境变量触发，无外部入口；如后续要裁剪，用编译期常量剔除 | 本轮未改 |

回归：`build.ps1 -Dev -Fast -Force` → `Build succeeded. 0 Warning(s) 0 Error(s)`；
`82-session-isolation` 35/0；`81-session-switch` 20/0；`dotnet test server\ChatACP.WorkerServer.Tests` 384 passed / 0 failed。

