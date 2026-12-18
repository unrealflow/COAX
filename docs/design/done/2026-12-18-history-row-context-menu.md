# 会话历史行内按钮收进右键菜单（2026-12-18）

> 需求：会话历史面板的标题被右侧按钮挤占，标题区域太窄。把标题右边的按钮全部收进右键菜单，
> 右键会话弹出面板；面板顶部标题右侧的「刷新会话历史」按钮保留。

## 1. 改法

| 位置 | 改动 |
|---|---|
| `desktop/Coax.Desktop/Views/MainWindow.axaml`（历史行 DataTemplate） | 行 Grid 由 `Auto,*,Auto×6` 收为 `Auto,*`；删掉置顶 / 重命名 / 删除 / 复制 ID / 归档或取消归档 / 免重放续接 6 个 `iconBtn`；标题按钮加 `ContextFlyout`（MenuFlyout），菜单项依次为：置顶或取消置顶（Header 取 `PinTip`）、重命名…、复制会话 ID、免重放续接（只装载上下文）、分隔线、归档（从列表收起）/ 取消归档、分隔线、删除会话… |
| 同上 | 标题按钮加 `ToolTip.Tip="{Binding Title}"`，长标题被截断时可悬停看全文 |
| `desktop/Coax.Desktop/ViewModels/MainWindowViewModel.cs`（`SessionListItem.MetaText`） | 置顶状态改为副标题前缀「★ 置顶」——行内没有置顶按钮后，★ 不再占标题宽度 |

菜单项的命令与参数沿用原按钮：`TogglePinSession / RequestRenameSession / CopySessionId /
ResumeSession / ArchiveSession / UnarchiveSession / RequestDeleteSession`，`CommandParameter={Binding}`。
归档 / 取消归档按 `IsArchived` 二选一显示；免重放续接沿用 `CanLoadSession`（无 agent 时菜单项自动变灰）。

## 2. 证据

- 编译：`build.ps1 -Dev -Fast` → `Build succeeded`，0 Warning / 0 Error，`ELAPSED 40.5s`。
- 静默 mock 取证：`run.ps1 -Dev -Shot <dir> -ShotExit -Quiet -Wait -NoBuild -AutoRun "列出当前目录文件"`，
  产物 `docs/evidence/2026-12-18-history-row-context-menu/26-session-history.png`。
- 布局树（`26-session-history.tree.txt`）：每行只有 `Ellipse.historyDot` + 一个
  `Button.rowBtn.historyRow`（445×62），按钮内是 3 个 `TextBlock`（宽 429）；改动前同位置还有 6 个
  `Button.iconBtn`。
- 顶部「刷新会话历史」按钮未动。

## 3. 未验证项

- 右键弹层在真实窗口里的弹出、菜单项点击未做自动化触发：隐藏桌面上的 `PostMessage` 点击不被 Avalonia 接受
  （`lowlevel-computer-use` 已实测点击无任何界面反应），按仓库规则未切到前台注入鼠标。菜单结构与绑定沿用
  工作区列表 / 会话页签相同的 `Button.ContextFlyout` 模式，编译期绑定校验通过。
- 本次截图里没有置顶样本（隔离 home 的 `pinned-sessions.json` 未命中该工作区桶），「★ 置顶」前缀只有代码路径，
  没有目视图。置顶状态的读写本身未改动。
