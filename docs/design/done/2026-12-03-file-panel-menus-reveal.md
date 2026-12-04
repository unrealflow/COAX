# 2026-12-03 文件面板：页签菜单、全量目录、选中与自动定位

> 功能文档。三项需求一次落地，验证走 `run.ps1 --shot`（mock）与隐藏桌面真实宿主。

## 1. 编辑器页签右键菜单

- 触发点：`Views/FileViewerPanel.axaml` 的 `Border.editorTab` 挂 `ContextRequested`；
  处理函数 `OnTabContextRequested` 用右击页签自身的 `EditorTab` 构建菜单，菜单动作作用于该页签。
- 菜单（`BuildTabMenu`，VS Code 布局的子集）：
  - 关闭族：关闭 / 关闭其他页签 / 关闭右侧页签 / 关闭全部
  - 复制族：复制路径 / 复制相对路径 / 复制文件名
  - 定位族：在文件树中定位 / 在资源管理器中显示
- 未纳入的 VS Code 项：分屏、Pin、Share、File History、Reopen Editor With、移动/复制到新窗口等，
  依赖多窗口或编辑器组，本轮不做。
- 视图模型侧新增：`TabActivated`、`RevealInTreeRequested`、`RequestClipboardText` 三个事件，
  `CloseOtherTabs` / `CloseTabsToRight` / `CopyPathOf` / `CopyRelativePathOf` / `CopyNameOf` /
  `RevealInExplorerOf`；复制走 `DataTransfer` + `TopLevel.Clipboard`。
- 夹带修复：活动页签落到横向滚动区外时 `ScrollActiveTabIntoView` 把它带进视野。

## 2. 文件树显示全部目录

- 删除 `IgnoreDirs` 名单：`.git` / `node_modules` / `bin` / `obj` / `sessions-export` 等不再按名字隐藏；
  `ReadChildPaths` 枚举目录不再过滤，懒加载成本由用户展开触发。
- 忽略名单只保留文件级噪声（`IgnoreFiles`：`.DS_Store`、锁文件等）。
- 筛选框（文件名 / 相对路径）随之修复三处：
  - 扫描改为广度优先，`maxScan` 20000 → 60000：根与浅层先命中，`docs`（15071 文件）、
    `TestSpace`（5172）不再先吃光预算。
  - 筛选中跳过点目录与 `node_modules` / `bin` / `obj`（`SkipSearchDirs`）。
  - `RebuildVisible` 的根节点从 `_rootNode` 取：原先取 `Rows[0]`，筛选 0 命中后清空筛选
    会把整棵树留在空白；同时加 `if (Filtering) return`，避免后台展开回调晚到覆盖筛选结果。

## 3. 选中态与页签切换自动定位

- `FileTreeNode.IsSelected` + `Button.ftRow.selected`（`CoaxAccent14` 底）：
  选中行底色 `#26282F`，普通行 `#1F2228`（隐藏桌面截图 2560×1400 像素采样）。
- `FileTreeViewModel`：`OnSelectedNodeChanged` 维护唯一选中行；`Reveal(rel, selectFile)` 展开父链并选中；
  `RevealAndSelect(fullPath)` 供宿主按绝对路径定位；`RevealRequested` 事件让行滚进视野。
- 宿主接线（`MainWindowViewModel`）：
  - `FileViewer.TabActivated` → 文件面板可见（或树已加载）时 `RevealAndSelect`；
  - `FileViewer.RevealInTreeRequested` → `OpenFilesTab()` 后定位；
  - `EnsureFileTreeLoaded()` 在打开文件面板时定位当前页签。

## 4. 取证

`--shot` 产物（`coax-filepanel-shot7`）关键读数：

```
24-filter.probe.txt      filtering=True rows=2 first=desktop/Coax.Desktop/Services/TerminalHost.cs
27-file-tabs.probe.txt   tabNames=TerminalHost.cs,markdown-demo.md,publish.ps1,README.md
                         treeSelected=…\Services\TerminalHost.cs IsSelected=True Visible=True
                         treeExpanded=,desktop,desktop/Coax.Desktop,desktop/Coax.Desktop/Services
27c-tab-switch.probe.txt active=README.md treeSelected=…\README.md IsSelected=True Visible=True
27-file-tabs.menu.txt    items=11 headers=关闭|关闭其他页签|关闭右侧页签|关闭全部|复制路径|
                         复制相对路径|复制文件名|在文件树中定位|在资源管理器中显示
11-filetree.png         根目录全量：.git .playwright-cli .tmp .vscode .wci artifacts desktop docs
                         memory scripts server sessions-export TestSpace（OCR）
```

隐藏桌面真实宿主（`coax-menu-ws` 临时工作区，2560×1400）：

- 右击页签弹出菜单窗口 174×289，OCR 读出 9 个菜单项与两条分隔（y 间隔 113→136、208→232）。
- 页签 alpha.md / beta.cs，右击 alpha.md 选「关闭其他页签」→ 只剩 alpha.md；
  文件树面包屑同步变为 `coax-menu-ws > alpha.md`（选中态驱动的面包屑）。
- 局限：该窗口不能用 UIA，坐标取自截图 OCR bbox；选中底色用像素采样，未做像素级比对图。

## 5. 未验证项

- 键盘 Shift+F10 在页签上开菜单：页签目前只有右键入口。
- 拖拽页签排序、分屏、Pin 等未实现。
