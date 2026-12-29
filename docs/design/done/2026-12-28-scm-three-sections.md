# 源代码管理：三块可折叠区块（Changes / Repositories / Graph）

日期：2026-12-28。用户原话：「让 COAX 的 Source Control 能对标 vscode，有可折叠的三块面板并在功能上也能对标，
Changes 内就是现有的面板功能，需要保持不受影响」；形态以用户随后给出的 VS Code 截图为准。

## 1. 目标形态（按截图）

截图里 VS Code 的 SCM 视图是**三块可折叠区块**，第二块是 **Repositories**（不是「Staged Changes」）：

| 区块 | 截图内容 | COAX 落点 |
|---|---|---|
| `Changes` | 折叠箭头 + 标题 + 计数；展开是文件行 | 现有列表 / 树的 Staged/Changes 组行，标题行保持箭头 + 计数；Changes 组 0 条也保留标题（VS Code 同形），组下补空态说明 |
| `Repositories` | 仓库行：仓库名 + 分支 + ↑↓ ahead/behind + 每行操作 | 面板内扫描工作区里的 Git 仓库（工作区根 + 嵌套仓库），列出名称 / 分支 / `↓behind ↑ahead` / 待提交条数；点行切活动仓库 |
| `Graph` | 折叠箭头 + 标题，默认收起 | 面板内第三块；展开才跑 `git log`，提交行可选中看摘要 / patch |

Changes 块内的既有能力原样保留：状态字母、文件名 + 相对目录、± 行数、点行开 diff、右键暂存 / 取消暂存 / 丢弃、
提交说明框、提交失败内联、⋯ 菜单（38 个叶子项）。

## 2. 实现

### 2.1 视图模型（`ViewModels/SourceControlViewModel.cs`）

- 三个区块共用一个滚动面：Changes / Staged Changes 仍由 `FlatItems`（列表）与 `TreeRows`（树）生成，
  组行类型不变（`SourceControlGroupRow` / `SourceControlNode.IsGroup`），文件行模板逐字保留。
- 组顺序改为 VS Code 形态：`Changes` 在前（始终存在，0 条也显示 `0`），`Staged Changes` 只在有暂存条目时出现。
- 新增 `Repositories`（`ObservableCollection<RepositoryRow>`）：首次 `RefreshAsync` 完成后在后台扫描一次；
  标题上的刷新按钮与仓库行的 fetch / pull / push 之后按 `force` 重扫。
- 新增 Graph 区块状态：`GraphExpanded`（默认 **收起**，展开才跑 git）、`GraphLoading`、`GraphEmptyText`、
  `ShowGraphRows` / `ShowGraphEmpty` / `GraphCountText`、`SelectedCommit`。
- `CommitGraphRow` 换成「短哈希 + 标题 + 作者 + 引用列表」的行模型：面板取
  `git log --all -n 200 --pretty=format:%H%x01%h%x01%s%x01%an%x01%D`，`%D` 拆成引用胶囊（HEAD / 远程分支 / 标签，
  最多 3 个），不渲染 `--graph` 的 ASCII 轨道（那是终端观感）。
- 图内交互：点提交行 → `git show --stat --format=fuller` 落到 Git 输出区；右键 → 整条 patch（`git show`）。
  原 `Show Commit Graph` 菜单仍把原始 `--graph` 输出写进 Git 输出区（探针口径不变），同时展开 Graph 区块；
  `Visualize Repository History` / `Turn Snapshots…` 不动。
- 活动仓库：`_root` 从 `readonly` 改为可变，`_workspaceRoot` 保留工作区根；所有既有 git 操作仍用 `_root`，
  因此在 Repositories 点另一个仓库后，Changes / Graph / 菜单命令都作用于该仓库。`Root` 返回活动仓库，
  新增 `WorkspaceRoot` 返回工作区根（探针与外部工具定位用）。

### 2.2 服务层（`Services/SourceControlService.cs`）

- `DiscoverRepositories(root, maxDepth=4, maxDirectories=4000, timeBudgetMs=800, maxRepos=24)`：
  广度优先发现 `.git`，跳过 `node_modules` / `bin` / `obj` / `Intermediate` / `Saved` / `DerivedDataCache` /
  `artifacts` / `Library` / `Temp` / `Build` / `.cache` 与隐藏目录；命中仓库后继续下探（工作区根是仓库时仍能列出子仓库）。
- 各仓库的分支 / ahead-behind / 待提交条数复用状态栏同一条读取链 `ReadStatusBar`（`rev-parse --show-toplevel`
  + `status --porcelain=v2 --branch -z`），不额外算 diff。

### 2.3 面板（`Views/SourceControlPanel.axaml`）

- 删掉底部提交图输出框；三块按 `Changes/Staged → Repositories → Graph` 顺序排在同一 `ScrollViewer` 里。
- 行样式按 VS Code 的密度收口：文件行单行（文件图标 + 名称 + muted 目录 + ± + 右侧状态字母）、
  区块标题右侧是纯文本计数（不再用药丸底）、Repositories / Graph 上沿加细分隔线、仓库行单行
  （名称 / 分支 / ↑↓）。滚动内容右侧留 12px：Avalonia 的覆盖式滚动条不占布局宽度，不留白会压住计数与作者。
- Repositories 标题行右侧加刷新按钮；仓库行缩进一级、活动仓库 accent 底色；行右键 = Open Changes / Fetch / Pull / Push。
- Graph 标题行右侧加刷新按钮；内容区 `MaxHeight=320` 的独立滚动 + `TranscriptVirtualizingPanel`（沿用原虚拟化行集），
  提交行 = 圆点 + 标题 + 引用胶囊 + 作者。
- Git 输出框仍是面板底部 dock（菜单命令与 `[exit N]` 的落点），提交图不再写在这里（`Show Commit Graph` 例外，见上）。
- 组行右键补批量操作（暂存全部 / 取消暂存全部 / 丢弃全部），标题「块级操作」与 ⋯ 菜单同源。

### 2.4 布局持久化（与页签同一条链）

- `WorkspaceLayout` 新增 `Scm`（`ScmLayout`：`TreeView` / `SortMode` / `ChangesExpanded` / `StagedExpanded` /
  `RepositoriesExpanded` / `GraphExpanded`）。不新开文件。
- 恢复：`RestoreLayoutFor` 把本工作区的 `Scm` 先挂到 `WorkspaceState.PendingScmLayout`（面板懒加载，不提前建），
  首次 `WireSourceControl` 时 `ApplyLayout` 灌进 VM。
- 保存：VM 的 `LayoutChanged`（折叠 / 视图 / 排序）→ `MainWindowViewModel.LayoutSaveRequested` →
  `SaveLayout(persist:false)`（并到本帧后合并写盘）；`SaveLayout` 只读 `SourceControlIfConstructed`，
  没建过的面板不写、保留清单旧值。

## 3. 验收证据（2026-12-28）

- `pwsh -File build.ps1 -Dev -Fast`：0 warning / 0 error。
- `dotnet test desktop/Coax.Desktop.Tests --filter "FullyQualifiedName~SourceControl"`：14/14
  （既有 10 + 新增 `SourceControlSectionsTests` 4：空态组行、布局快照往返、仓库发现含嵌套仓库、提交图哈希解析）。
- `pwsh -File scripts/agent/probe.ps1 shot source-control -Full -NoBuild`：exit 0，`probe.json` total=3 / pass=3。
  - `scmSections headers=3 repos=1 active=COAX branch=main sync=↓0 ↑0 ok=True`：三块标题行都在可视树里，仓库行有分支读数。
  - `scmGraph rows=200 collapsed=True reopened=True ok=True`：折叠后内容不显示、行集保留，重新展开同一批行。
  - `treeRowClick file=build.ps1 can=True open=True selected=build.ps1 same=True ok=True`：
    树视图逐级展开目录后点真实文件行（Button 的 Command / CommandParameter），Diff 打开且选中同一条。
  - 既有断言行保持：`ready=True … rows=40`、`view=tree` / `toggle` / `list`、`menuShot popup`、
    `commitGraph visible=True`、列表行点击 / 页签切换 / 工作区切换 / 台账只读行点击。
  - 截图 `artifacts/probe/last/69-scm-sections.png`：Changes(41) / Repositories(1, COAX + main + ↓0 ↑0) /
    Graph(200, 圆点 + 标题 + 引用胶囊 + 作者) 三块同屏；`61-scm-tree.png` / `62-scm-list.png` 为单行树 / 列表。
- 持久化：探针跑完后 `%USERPROFILE%\.chatacp\coax-layout.json` 的 `D:\SDK\COAX` 项出现
  `Scm: tree=True sort=name changes=True staged=True repos=True graph=True`，与探针结束状态一致（走页签同一条清单）。
- 回归：`SourceControlF1Tests`（AI 起草 / force-push 文案 / 提交失败内联）10/10 未受影响。
- 全量菜单动作（`COAX_PROBE_SCM_GITOPS=2`，`%TEMP%` 夹具仓库 + 本地 origin）：`67-scm-gitops.txt` 里
  sort ×3 / viewFlat / viewTree / toggleView / addCoAuthor / commitAll / stageAll / unstageAll / commit /
  commitStaged / commitAmend / fetch / 分支四步 / 标签两步 / 贮藏四步（apply、drop）/ 远程两步 / clone /
  undoLastCommit / discardAll / showCommitGraph / visualizeHistory 全部 ok。
  `pull` / `push` / `sync` / `stashPop` 4 项 FAIL 是夹具自身条件（本地与 origin 分叉、贮藏里有未跟踪文件），
  与本轮改动无关；`68-scm-menu-coverage.txt` 的 `mapped=0` 是菜单在英文化后 `MapScmMenuCase` 仍按中文表匹配的旧账。

## 4. 残余与边界

- Repositories 点行是「切换活动仓库」，不是 VS Code 的「每个仓库节点下内联展开自己的 Changes 树」；
  嵌套仓库能列出与切换，但同一时刻只显示一个仓库的改动。
- 提交图取 `--all -n 200`；没有分支过滤 / 提交搜索 / 双栏差异视图。
- Changes / Staged 的批量操作在组行右键与 ⋯ 菜单，标题行没有 hover 按钮；没有多选与目录级暂存。
- 仓库扫描受深度 4 / 4000 目录 / 800 ms 预算限制，更深的仓库不会出现在 Repositories 里。
- 上述边界登记在 `BACKLOG.md` §2.25。
