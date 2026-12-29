# Source Control：三块区块可拖分界 + Graph 提交 → Diff（2026-12-29）

> 对应 TODO：三块区块（Changes / Staged Changes、Repositories、Graph）分界稳定化并可拖动、高度持久化；
> 点 Graph 历史提交弹出与 Changes 同一条 Diff 覆盖层（左侧 = 该提交的变更文件）；
> 彻底移除「Graph 点击 → Git Output 写 `git show` 文本」的旧支路。

## 1. 结论

- 面板内容区由「一个 ScrollViewer + StackPanel」改成 5 行栅格：三块内容各占一行、各自滚动，行间是 5px 分界条（1px 视觉线 + 拖动热区）。
- 三块高度与 Git Output 高度写进现有布局清单（`WorkspaceLayout.Scm`），切工作区 / 重启恢复；拖动上限、写盘 clamp 与恢复共用 `ScmSectionMetrics` 一份口径。
- 点 Graph 提交改为打开现有 Diff 覆盖层：左侧文件列表来自一次 `git diff-tree`，单文件内容在点开时才从该提交与父提交的 blob 生成；点提交不再写 Git Output。

## 2. 布局

### 2.1 结构（`Views/SourceControlPanel.axaml`）

```
DockPanel
├─ Dock=Top   ：标题行 / 提交框 / 提交失败条 / 错误 / 提示浮层（原样）
├─ Dock=Bottom：Git Output 框（Height=GitOutputHeight）
├─ Dock=Bottom：Git Output 分界条（6px，Border 拖动）
└─ Grid#ScmSections（RowDefinitions="*,5,*,5,*"，右侧留 12px 给覆盖式滚动条）
   ├─ Row 0：Changes / Staged Changes（ScrollViewer + 组行在列表内，原 ItemsControl / 树两态不变）
   ├─ Row 1：分界条 #ScmChangesSplitter
   ├─ Row 2：Repositories（DockPanel：组行 Dock=Top + 列表 ScrollViewer）
   ├─ Row 3：分界条 #ScmGraphSplitter
   └─ Row 4：Graph（DockPanel：组行 Dock=Top + 提交列表 ScrollViewer）
```

- 分界条是普通 `Border`（`Cursor=SizeNorthSouth`，`Background=Transparent`）加手写拖动，和 Git Output / 侧栏中缝同一条路径；
  `GridSplitter` 在「全像素行」上会把增量算丢（实测拖动后行 0 少了 60px、行 2 只加 1px，底部留白），因此不用它。
- 折叠的区块只留组行高度（28px），分界条随相邻块折叠隐藏；折叠态本身仍由 `ChangesExpanded` / `StagedExpanded` /
  `RepositoriesExpanded` / `GraphExpanded` 记录（原有字段）。

### 2.2 高度应用规则（`SourceControlPanel.axaml.cs` 的 `ApplySectionRows`）

- 可用高度 = 栅格实际高度 − 2 × 5px。
- 折叠的块固定 28px；其余块按 VM 偏好值（像素）等比分配可用高度：
  `h_i = (可用高度 − 折叠块高度) × w_i / Σw`，`w` 取 `ChangesSectionHeight` / `RepositoriesSectionHeight` / `GraphSectionHeight`。
- 展开态区块下限 96px：不足时从当前最高的行扣（最多 3 轮），面板过矮时按顺序让位。
- 折叠 / 展开只改哪几块参与分配，偏好值不动，所以再展开时回到原来的比例（「把高度让给相邻块并记住原高度」）。
- 拖动期间面板不重算（`_sectionDragging` 守卫），只改两条像素行，松手后统一写回 + 重新应用，面板不重排抖动。

### 2.3 默认高度与 clamp 口径（`Services/LayoutStore.cs` 的 `ScmSectionMetrics`）

| 项 | 默认 | 下限 | 上限 |
|---|---|---|---|
| Changes | 420 | 96 | 1600 |
| Repositories | 168 | 96 | 1600 |
| Graph | 220 | 96 | 1600 |
| Git Output | 190 | 90 | 480 |

- 拖动中的行内 clamp、`CommitSectionRows` 写回 VM、`ScmLayout` 字段的 setter、`LayoutStore.Normalize` 读盘校验，
  四处都用 `ScmSectionMetrics.ClampSection` / `ClampGitOutput`（同源；改上下限只改这一处）。
- 拖到最小高度：区块高度 < 96 × 0.6 时按折叠收口（`RepositoriesExpanded = false` / `GraphExpanded = false`），
  高度让给相邻块、偏好值保留到下次展开；Changes 区块常驻，最低压到 96。
- 双击分界条：`ResetSectionHeights()` 三块回到默认比例（420 / 168 / 220）。

### 2.4 持久化字段（`ScmLayout`，每工作区一份）

- 新增 `ChangesHeight` / `RepositoriesHeight` / `GraphHeight` / `GitOutputHeight`（`double?`，缺字段 = 旧文件，用默认值）。
- 与 `TreeView` / `SortMode` / 四个 `*Expanded` 同一条链：拖动松手 → `PersistSectionHeights()` → `LayoutChanged`
  → `LayoutSaveRequested` → `SaveLayout`；恢复走 `WireSourceControl` 里的 `ApplyLayout(PendingScmLayout)`。
- 高度是「偏好值」：面板按实际高度等比缩放，窗口 / 右栏改宽度后分界位置按比例保持（记录的是相对比例，不锁死像素）。

## 3. Graph 提交 → Diff

### 3.1 文件列表（`Services/SourceControlService.ReadCommitFiles`）

- 一条 `git diff-tree --no-commit-id --name-status -r -z -M <hash>`：状态字母 + 路径。
  token 形态实测：普通记录 `M\0path\0`；重命名 / 复制 `R100\0old\0new\0`。
- 一条 `git diff-tree --no-commit-id --numstat -r -z -M <hash>`：± 行数。重命名记录是
  `added\tremoved\t\0old\0new\0`（第三字段为空、旧 / 新路径各占一个 token），键按新路径；二进制为 `-`（记 -1，不显示计数）。
- 空提交 / merge 提交（diff-tree 不给对父提交的 diff）返回空列表 → 覆盖层标题保留提交信息并给
  「This commit has no file changes (merge commit or empty commit).」空态，不是空白弹窗。

### 3.2 行与内容

- 行：`ChangeEntry.CommitFile(path, code, folder, gitPath, source)`，与 Changes 行同形（状态字母 / 相对目录 / ± 行数）；
  `Source = "commit <short>"`，重命名补 ` · renamed from <old>`，删除补 ` · deleted in this commit`（Diff 左栏的 SourceNote 直接显示）。
- 单文件 diff（点左侧那一行才生成）：`git cat-file -s` 判大小 → `git show <hash>^:<旧路径>` ↔ `git show <hash>:<新路径>`
  → 复用 `ChangeEntry.Compute`（同一套 TextDiff / hunk 渲染）。删除文件右侧为空、根提交左侧为空基线、二进制 / > 2 MB 给说明。
- 两段式与 Changes 一致：文件列表一次 git；单文件 diff 后台线程生成，完成经 `DiffUpdated` 回填当前选中行。

### 3.3 宿主接线（`MainWindowViewModel`）

- `SourceControlViewModel.CommitDiffRequested`（立即开覆盖层，`DiffDisplayNote = "Loading commit changes…"`）
  → `CommitDiffLoaded`（文件到了：空态或选中第一条）。
- `SetDiffFiles(set.Files)` 复用现有 Diff 覆盖层；`_commitDiffSet` / `_diffTitlePrefix` 由 `SetDiffFiles` 唯一收口：
  传入的不是提交自己的集合就清掉（关弹窗 / 切工作区 / 点工作区文件 / 现场 diff 都走这一处）。
- 标题：`commit <短哈希>  <提交标题>  ·  <文件名> (<目录>)  +N -M`；空态时只显示提交前缀。
- 能力边界：`DiffHunkActionsEnabled` 仍为 false（git 来源本就没有可写基线）；「Open in Files」对历史提交显式禁用，
  tooltip 写明「内容来自该提交而不是工作树」；分段 / 并排、hunk、选中区与批注照常。

## 4. 移除的旧 Git Output 支路

| 位置 | 旧行为 | 现在 |
|---|---|---|
| `SourceControlViewModel.OpenCommit` | `git show --stat --format=fuller --no-color <hash>` → `SetOutput` | 打开 Diff 覆盖层（不写 Git Output） |
| `SourceControlViewModel.ShowCommitDiff`（命令 + XAML 右键项） | `git show --format=medium --no-color <hash>` → `SetOutput` | 命令删除；右键菜单只剩「View Changed Files in Diff」，绑 `OpenCommitCommand` |
| 提交行右键「Show Commit Details」 | 同 `OpenCommit`（写 Git Output） | 合并进上面一项 |

保留（不在本轮范围）：

- `ShowCommitGraph` 菜单项仍把 `git log --graph --oneline --decorate` 的原始输出写 Git Output（菜单命令，不是 Graph 点击）。
- Git Output 框本身：`GitAsync` 的 `AppendOutput` / 失败自动展开 `GitOutputVisible`、`ShowGitOutputCommand`、
  pull / push / fetch / clone / 分支 / 标签 / 贮藏 / 提交失败等命令路径的 `SetOutput` 全部保留；本轮只去掉「点提交写 show 文本」。

## 5. 取证

- 构建：`pwsh -File build.ps1 -Dev -Fast` → 0 warning / 0 error。
- 单测：`dotnet test desktop/Coax.Desktop.Tests -c Release` → 1710 例，1709 通过；唯一红是
  `B4bDesignTokenTests.X11_View_FontSize_Literals…`，来源是**他人未提交**的 `MailPageView.axaml:255`（`FontSize="12.5"`），与本项无关。
  `SourceControlSectionsTests` 9/9、`SourceControlF1Tests` + `DetailsTabsViewModelTests` 合计 23/23。
  本项新增断言：高度快照往返 + clamp、恢复默认、`ReadCommitFiles` 的重命名 / 删除 / 二进制 / merge 空集、
  `OpenCommit` 触发提交文件集且 `GitOutputVisible=false`、merge 提交给空集合、单文件 diff 可生成。
- 探针：`pwsh -File scripts/agent/probe.ps1 shot source-control -Full` → exit 0，13/13（`artifacts/probe/scm-r05`）：
  - `scmRows.default rows=[277,111,145] stable=True`（三块各占稳定高度，不再挤在最上面）
  - `scmRows.graphCollapsed rows=[360,144,28]` / `graphRestored rows=[277,111,145]`（折叠让位、展开还原）
  - `scmRows.drag defs=[216.5,…,170.6,…,144.9] vm=[217,171,145]`（合成指针拖动 +60px 写回）
  - `scmRows.persist changes=216.5 repos=170.6 graph=144.9`（与真实行高同源）、`scmRows.reset rows=[277,111,145]`
  - `scmOutput.drag before=190 after=240 height=240`（Git Output 拖高）
  - `scmCommitDiff files=10 expected=10 pathsOk=True gitOutput=False canOpenInFiles=False`
    （左侧列表与 `git diff-tree` 的 10 个路径逐条一致；旧路径不再展开 Git Output）
  - `scmCommitDiff.file title=[commit 8a385b4 …]`（单文件标题带提交前缀）
  - `scmCommitDiff.closed residue=0 open=False`（关弹窗不残留）
  - 布局清单落盘实测（探针 home 的 `coax-layout.json`）：
    `"ChangesHeight":420,"RepositoriesHeight":168,"GraphHeight":220,"GitOutputHeight":240`（每工作区一条，Git Output 拖到 240 后写回）
  - 截图：`69-scm-sections.png`、`72-scm-split-drag.png`、`73-scm-commit-diff.png`（探针产物目录，`artifacts/` 不入库）。

## 6. 未验证与限制

- 拖动用的是合成指针事件链（按下 → 逐步移动 → 松手，`MainWindow.SourceControlProbe.SyntheticPanelRowDragAsync`），
  与 `ChatSplitter` 的回归口径相同；本机没有真实鼠标拖动该面板的目视记录。
- 覆盖层里 `.gitignore` 的示例 diff 命中了「整篇文件」模式（`DiffFullFile` 为真），所以 `DiffLines=0`；内容走 `DiffFullRows`，
  与改动前一致。
- 高度是偏好值的等比缩放：面板高度变化后三块按比例变化，不保证与拖动时的绝对像素相同。
