# 2026-12-25 File 页签 hover 文字不可见

> 状态：已完成

## 1. 现象

文件查看器的页签（`editorTab`）在鼠标悬停时，标题文字消失，只剩一块灰底胶囊和一个 `×`
（用户截图：页签为 `build.ps1` / `ui.html` / 第三个悬停页签）。

## 2. 根因

两条叠加：

- `Button.editorTabLabel:pointerover` 把文字设为 `TextBlock.Foreground = CoaxAccent`。
  当前暗主题的 `CoaxAccent` 是深色 `#3E4452`，落在 Semi 主题的 hover 灰底上对比≈0。
- Semi 的 Button 在 `:pointerover` 会把模板根 `ContentPresenter#PART_ContentPresenter`
  的背景换成 `ButtonBackgroundPointerOver`（灰胶囊）；控件级 `Background=Transparent` 盖不住它。

`22-hover.probe.txt` 实测（改前）：基态 `fg=#FF54A9FF`（Semi 默认蓝），hover `fg=#FF3E4452`（深灰）。

## 3. 修复（`Themes/Scoped.Details.axaml`）

| 状态 | 前景 | 背景 |
|---|---|---|
| 基态 `Button.editorTabLabel` | `CoaxMuted`（`#ABB2BF`） | 透明 |
| `:pointerover` / `:pressed` | `CoaxFg`（`#CCCCCC`） | 按钮与模板根都透明 |
| `Border.editorTab.active` 内 | `CoaxFg` | 沿用 active 的 `CoaxAccent16` |
| `Border.editorTab:pointerover` | — | `CoaxFg07`（悬停浮底移到整条页签） |

基态前景同时从 Semi 默认蓝收到 `CoaxMuted`，让页签与前后的工具栏、侧栏同一套前景档位。

踩坑：`Foreground` 与 `TextBlock.Foreground` 是同一个 AvaloniaProperty，写在同一 Style 里会在运行时抛
`InvalidOperationException: Duplicate setter encountered for property 'Foreground'`（启动即崩）。只设一次。

## 4. 取证

- `22-hover.probe.txt`（改后）：`editorTabLabel: before fg=#FFABB2BF` → `after fg=#FFCCCCCC`，
  `tpl-bg=#00FFFFFF`（模板根透明）。
- 局部放大：`docs/evidence/2026-12-25-sidebar-visual/file-tab-hover-after.png`（悬停页签标题可见）。
- 改后整轮 `--shot`：应用启动无异常、`err.txt` 0 字节；`build.ps1 -Dev -Fast` 0 warning / 0 error。

## 5. 备注

本轮取证期间工作区存在并行改动（`Controls/CollapsiblePanel.cs` 为未跟踪新文件、
`NotificationChannelsPageView.axaml` 与 `Scoped.Details.axaml` 的 user bubble 宽度也在变），
一度导致构建被阻断（`CollapsiblePanel.cs` 裸调 `BringIntoView()` 缺 `this.`）。
为解锁构建只补了 `this.`；随后该文件又出现 `ClearFocusInside` 未定义（并行会话仍在写入），
等其保存完整后构建恢复，本会话未再改动该文件。
