# Diff 查看界面「在 Files 页签中打开」

> 状态：已完成（2026-12-25）

## 1. 目标

Diff 覆盖层标题栏新增 **Open in Files**：点击后收起 diff，右栏落到 Files 页签，文件树展开并选中当前 diff 的文件，文件查看器打开同一份文件。
两条进入 Diff 的入口（会话流 Write / 文件类工具卡片 `ShowDiffCommand`、源代码管理行 `SourceControlViewModel.OpenDiffCommand`）都要能拿到路径并使用该按钮。

非目标：不做行级定位（`OpenFileIn` 的 `startLine` 接口保持现状）；不改 Diff 的行内 / 整篇切换与 hunk 审核行为。

## 2. 落点

| 位置 | 改动 |
|---|---|
| `Views/MainWindow.axaml`（Diff 覆盖层标题栏） | 标题行由 `*,Auto,Auto` 扩成 `*,Auto,Auto,Auto`，在「Changes only」左侧插入 `miniBtn` 按钮：`IsEnabled={Binding CanOpenDiffInFiles}`、`Command={Binding OpenDiffInFilesCommand}`、`ToolTip.Tip={Binding DiffOpenInFilesHint}` + `ToolTip.ShowOnDisabled=True`（置灰后仍能读到原因） |
| `ViewModels/MainWindowViewModel.Session.cs` | `CanOpenDiffInFiles` / `DiffOpenInFilesHint` / `OpenDiffInFilesCommand`；`OnSelectedDiffFileChanged` 里重算可用性 |
| 同上 `OpenDiffInFiles` | 文件存在 → `FileOpenRequested`（宿主 `OpenFileIn` 合并落位：先给查看器内容，再一次改 `DetailsOpen` / `DetailsTab`）→ `OpenFilesTab()`（主区回会话、右栏 Files 页签、`EnsureFileTreeLoaded`）→ `FileTree.RevealAndSelectFresh(path)` → `DiffOpen=false` → toast。没有宿主订阅（单测 / 自建 VM）时自己 `FileViewer.Open` + `OpenFilesTab` |
| `ViewModels/MainWindowViewModel.Agent.cs` | `OnDiffOpenChanged` 在覆盖层露出时重算按钮可用性：同一条目重复打开时 `SelectedDiffFile` 不变，不发选中变更，否则文件此间被删后按钮仍是旧态 |
| `ViewModels/FileTreeViewModel.cs` | 新增 `RevealAndSelectFresh`：树里没有该行（目录缓存比磁盘旧）时重扫文件所在那一层再定位；那一层还在异步枚举时记 `_pendingReveal`，由 `Expand` 的 `finally` 补一次。工作区外路径不展开、不重扫 |

边界：删除 / 重命名后的旧路径、工作区外已不存在的文件 → `CanOpenDiffInFiles=false`，按钮置灰，tooltip 给「no longer exists on disk / deleted」原因；命令被命令面板或快捷键绕过时 `OpenDiffInFiles` 自身再查一次 `File.Exists`，给 toast「Cannot open … in the Files tab: the file no longer exists on disk」，`DiffOpen` 保持打开，不静默失败。

按钮的可用性同时由 `IsEnabled` 绑定与 `ICommand.CanExecute` 共同决定：Avalonia 的 `Button` 会把 `CanExecute` 汇总进 `IsEffectivelyEnabled`，探针断言读的是后者。

## 3. 验收证据

新探针场景 `diff-files`（`COAX_PROBE_DIFF_FILES=1`，`pwsh -File scripts/agent/probe.ps1 shot diff-files`），夹具放在工作区内的 `artifacts/probe/diff-files-<hex>`，跑完删除：

```
diffFiles.writeCard.openButton ok=True found=True visible=True enabled=True canExecute=True
diffFiles.writeCard.toggle     ok=True before=[Changes only|full=True] only=[Full file|full=False|hunks=True]
                                        back=[Changes only|full=True|rows=3]
diffFiles.writeCard.landing    ok=True diffOpen=False detailsOpen=True tab=1 lines=4
                                        viewer=<fixture>/diff-files-open.txt treeSelected=<同一个文件>
diffFiles.deleted.disabled     ok=True enabled=False canExecute=False
                                        hint='The file no longer exists on disk: nothing to open in the Files tab'
diffFiles.deleted.toast        ok=True diffOpen=True toast='Cannot open diff-files-gone.txt in the Files tab: …'
diffFiles.scm.openButton       ok=True (SourceControl.OpenDiffCommand → 同一条 diff)
diffFiles.scm.landing          ok=True diffOpen=False tab=1 viewer=…scm.txt treeSelected=…scm.txt
```

`PROBE diff-files total=7 pass=7 fail=0`；截图 `artifacts/probe/last/72a…72e-diff-files*.png`：72a 覆盖层标题栏可见 **Open in Files**，72b 落到 Files 页签且查看器有正文，72c 该按钮置灰，72e SCM 入口同样落位。

回归：`source-control` 探针本轮记录 `rowClick` / `rowClick.diff open=True` / `wsSwitch.after diffOpen=False` / `wsSwitch.back diffOpen=False`，切换工作区后旧 diff 不残留；该探针本轮仍以 exit=2 收口（报告里没有 `ok=` 断言行，属既有口径，非本次改动引入）。`keys` 探针未在本轮跑（整场景耗时超出单命令预算）。

## 4. 已知限制

- 未带 diff 起始行：落位走 `OpenFileIn(path)`，不带 `startLine`；需要行级定位时沿用工具行 read 的 `OpenAt` 链。
- 覆盖层收起后再打开同一文件仍是覆盖层，不记忆「上次从 Files 页签看过」。
- 置灰状态的 tooltip 依赖 `ToolTip.ShowOnDisabled`（属性已在 Avalonia 12.1.4 中确认存在、绑定随构建编译）：本轮验证到属性与绑定就位，未目视确认悬停弹出。
- 会话切换时的 Diff 残留清理本轮未单独取证（同一批清理逻辑由工作区切换路径覆盖）；`keys` 探针整场景耗时超出单命令预算，留给 CI 的全量探针。
