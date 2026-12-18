# 文件面板 Git 装饰对齐 VS Code（着色 + 单字母徽章 + 自动刷新）

> 状态：已完成（2026-12-18）。取证走 `probe.ps1 shot filetree -Full`，12/12 断言通过。

## 1. 目标与结果

文件面板（资源管理器 / `FileTreePanel`）把 Git 变更直接标在文件上，形态对齐 VS Code explorer：

| 需求 | 落地 |
|---|---|
| 变更文件名着色 | `TextBlock.ftName` 按色档加 `gitMod / gitAdd / gitDel / gitConflict`，取主题 `CoaxWarn / CoaxOk / CoaxErr` |
| 行尾单字母徽章 | `FileTreeNode.GitLetter`（M/A/D/U/C）挂在行尾 14px 等宽 `TextBlock.gitBadge`，只有文件行可见 |
| 目录按子孙聚合着色 | `ApplyGitStatus` 按「变更路径 → 父路径」上溯，目录写回规范码（M/U/D/C），目录不带字母 |
| 筛选结果态同样装饰 | `ApplyFilter` 新建的命中行复用最近一次 git 结果（`_gitStatus` 缓存） |
| 状态自动更新 | SCM 写操作广播 `WorktreeChanged` → 文件树重读；文件面板由隐藏变可见时补一次 |
| 未跟踪目录提示 | 聚合走变更表而非可见行，折叠的新目录也能着色（子文件不必先枚举） |
| 死分支清理 | 去掉 `StatusText` 的中文映射与 `R`/`UU` 死码；`UU/AA/DD/AU/UA/DU/UD` 统一为冲突 C |

## 2. 语义口径

`GitDecoration.Of(porcelain)` → （字母, 色档）：

| porcelain | 字母 | 色档 | 主题色 |
|---|---|---|---|
| `??` | U | added | `CoaxOk` |
| `A` / `AM` | A | added | `CoaxOk` |
| `M` / `MM` | M | modified | `CoaxWarn` |
| `D` / `MD` | D | deleted | `CoaxErr` |
| `UU` / `AA` / `DD` / `AU` / `UA` / `DU` / `UD` | C | conflict | `CoaxErr`（Bold） |
| `!!` | —（不装饰） | — | — |

- 取消 `R`（重命名）分支：取数口径是 `--no-renames`，R 永远不会出现（旧实现里的 R 是死码）。
- `AD`（暂存新增、工作树已删）按 D 处理：磁盘上没有该文件时，红字比「已新增」更贴近用户看到的状态。
- 目录聚合优先级：冲突 > 删除 > 新增/未跟踪 > 修改；目录取子孙里最高的一档，只着色不出字母。

## 3. 代码落点

- `desktop/Coax.Desktop/ViewModels/FileTreeViewModel.cs`
  - `GitCode` 改为带通知的属性；派生 `GitLetter / GitTone / ShowGitBadge / IsGit*`。
  - `ApplyGitStatus`：逐可见行写码 → 建「相对路径 → 可见目录行」字典 → 每条变更路径沿父路径上溯一次。
    成本为「变更数 × 深度」，与可见行数无关，保留 `docs/design/done/2026-11-19-coax-defect-audit-and-fixes.md` C7 的 12.8× 结论（不做全表 `StartsWith`）。
  - `ApplyFilter` 末尾应用缓存；首次筛选且缓存为空时补一次后台读取。
  - `Expand` 结束后复用缓存给新枚举出的子行补装饰。
  - 新增 `GitDecoration`（映射 / 规范码 / 优先级）。
- `desktop/Coax.Desktop/Views/FileTreePanel.axaml`：文件名与徽章绑定 4 个语义类，徽章由 `Border`+中文换成 `TextBlock`+单字母（每行少一层控件）。
- `desktop/Coax.Desktop/Themes/Scoped.Sidebar.axaml` / `Scoped.Details.axaml`：base 字形与语义色分开声明。
  Avalonia 按声明顺序覆盖（不计算特异性），base 必须写在语义色之前 —— 第一版把 `TextBlock.gitBadge` 放在后面，徽章前景被压回 `CoaxMuted`，回读 `fg=#ffabb2bf` 才发现。
- `desktop/Coax.Desktop/ViewModels/SourceControlViewModel.cs`：`RunAndRefresh` 末尾广播 `WorktreeChanged`（提交 / 暂存 / 丢弃 / 分支 / 贮藏都走这条写路径）。
- `desktop/Coax.Desktop/ViewModels/MainWindowViewModel.Probes.cs`：`WireSourceControl` 订阅该事件，用 `FileTreeIfConstructed` 只刷已存在的树（不因为一次后台回调把面板建出来）。
- `desktop/Coax.Desktop/ViewModels/MainWindowViewModel.cs`：`NotifyMainPanels` 里检测文件面板由隐到显，补一次状态（agent 写盘 / 外部 git 操作在面板关着时不刷）。
- `desktop/Coax.Desktop/ViewModels/WorkspaceState.cs`：新增 `FileTreeIfConstructed`。

## 4. 取证（`probe.ps1 shot filetree -Full`，2026-12-18）

产物：`artifacts/probe/last/80-filetree.probe.txt`、`80-filetree-git.png`、`80-filetree-git.tree.txt`、
`80b-filetree-filter-git.png`、`80c-filetree-after-commit.png`、`80d-filetree-created.png`；
`probe.json` 12/12，`err.txt` 0 字节，`EXIT 0`。

夹具：`%TEMP%\coax-filetree-probe-*`，`base.txt`（不动）、`edit.txt`（改）、`dead/gone.txt`（删）、
`newdir/untracked.txt`（未跟踪目录，折叠）、`sub/keep.txt`（不动）。

行级读数（探针从真实可视树回读 `TextBlock`）：

```
dead    code=D letter=D tone=deleted  name fg=#fff48771  badge(vis=False)
newdir  code=U letter=U tone=added    name fg=#ff73c991  badge(vis=False)
edit.txt code=M letter=M tone=modified name fg=#ffd19a66  badge text=M vis=True fg=#ffd19a66
base.txt code=  letter=  tone=         name fg=#ffcccccc  badge(vis=False)
sub     code=  letter=  tone=         name fg=#ffcccccc  badge(vis=False)
```

- 文件 / 目录 / 未变更行三类断言全绿（`file/modified`、`dir/untracked-aggregate`、`dir/deleted-aggregate`、`row/unchanged-clean`、`dir/untouched-clean`）。
- 截图（`80-filetree-git.png`）同位置可见：`dead` 红、`newdir` 绿、`edit.txt` 琥珀且行尾 `M`。
- 筛选 `edit`：`rows=7`，命中行 `code=M letter=M badge=True`，`80b` 截图同位置带色。
- 自动刷新：SCM 面板 `CommitAll` 后 `committed=True cleared=True`，文件树 7 行全部 `code=`（空），
  全程没有执行 `RefreshCommand`；随后树内新建 `created-probe.txt` 得到 `code=?? letter=U tone=added badge=True`。

## 5. 性能

- git 读取仍在 `Task.Run(GitStatusService.Read)`（后台线程），`ApplyGitStatus` 回 UI 线程只做赋值。
- 合成树：300 目录 + 5,000 / 50,000 可见文件行，变更表固定 2,000 条（每条 3 级深）：
  `5k = 0.79 ms`、`50k = 2.81 ms`（先热身一轮再计时）。行数翻 10 倍耗时约 3.5 倍，
  主要是 50k 行的逐行赋值本身；聚合部分走字典上溯，没有「目录数 × 行数」的乘积项。
- 徽章从 `Border + TextBlock` 收成一个 `TextBlock`，虚拟化行每行少一个控件。

## 6. 单测

`desktop/Coax.Desktop.Tests/FileTreeGitDecorationTests.cs`：

- `GitDecoration_MapsPorcelainCodesToVsCodeLetters`：13 组 porcelain → 字母/色档。
- `FileTree_FileRows_DirectoryAggregate_AndUnchangedRows`：临时仓库 + 生产读取路径，
  断言 `edit.txt=M`（带徽章）、`newdir=U`、`dead=D`（目录只着色）、`base.txt` / `sub` 无状态。
- `FileTree_FilteredRows_KeepGitDecoration`：筛选命中行仍带 `M` 与徽章；无命中清空行。

命令：`dotnet test desktop/Coax.Desktop.Tests/Coax.Desktop.Tests.csproj -c Release --filter "FullyQualifiedName~FileTreeGitDecoration|FullyQualifiedName~PaneFreeze"`
→ 21 通过 / 0 失败。构建：`pwsh -File build.ps1 -Dev -Fast` → 0 warning / 0 error。

## 7. 探针与已知限制

- 新场景 `probe.ps1 shot filetree`（`COAX_PROBE_FILETREE=1`）。第一版在证据流程起点读 `_vm.Cwd` 拿到空串，
  `OpenWorkspaceInProcessAsync` 因 `_vm` 未就位返回 null，后续提交落到了启动工作区。现已加两道护栏：
  先等 `_vm` 就位，写操作前再核一次「工作区在 `%TEMP%` 下」，否则直接失败退出。
- 未覆盖：真实三方冲突（fixture 不造 merge 冲突，C 档只有映射单测）、
  面板可见期间由外部终端执行的 `git commit`（没有 `FileSystemWatcher`；回到面板时补刷）、
  `-Live` 真实主题下的像素对照（本次色值来自 mock 主题 `CoaxPalette` 的实际资源值）。
