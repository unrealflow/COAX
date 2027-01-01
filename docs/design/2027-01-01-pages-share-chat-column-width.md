# 四页面内容列复用 Chat 面板宽度（2027-01-01）

> 范围：`desktop/Coax.Desktop` 的 Automation、TODO、Notification Channels、Mailbox 四个顶层页面与 Chat 会话流。

## 改动

- 新增 `Services/ChatColumnMetrics.cs`：Chat 内容列宽度口径的唯一来源。上限基数 `920`、两侧留白合计基数 `32`（左右各 16），按 `TextScale.Factor` 同比缩放；`WidthFor(available)` = `max(0, min(920×倍率, available − 32×倍率))`。
- `Controls/PageColumn.cs`：移除固定值 `896` 与「≥1024 左右各 32 / 否者各 16」断点，测量与排列改为调用 `ChatColumnMetrics.WidthFor`，内容列始终与 Chat 会话流同宽并水平居中。
- `Services/CoaxFonts.cs`：`CoaxChatColumnMaxWidth` 资源改由 `ChatColumnMetrics.MaxWidth` 生成；`MainWindow.ComposerLayout.ChatColumnWidthFor` 也委托同一方法，消除两套口径。
- 四个页面视口注释同步更新（不再写 896 / 32 / 16）。

## 证据

- `pwsh -NoProfile -File build.ps1 -Dev -Fast`：0 警告 / 0 错误。
- `pwsh -NoProfile -File scripts/agent/probe.ps1 shot mainpanel -Full`：`PROBE mainpanel total=17 pass=17 fail=0`，产物在 `artifacts/probe/last/`。
- 按本轮布局读数反推本机文字缩放 `TextScale.Factor = 1.25`（`1120 = 1160 − 32×1.25`、`396 = 436 − 32×1.25`）；1440 窗宽、四页面板打开时中栏宽 1160。
  - `90-mainpanel-todo.tree.txt` / `90-mainpanel-automation.tree.txt` / `90-mainpanel-mail.tree.txt` / `90-mainpanel-channels.tree.txt` 中 `PageColumn` 的子内容 `Grid` 均为 `[20,0 1120x858]`（相对 `PageColumn [0,42 1160x858]`）。
  - 同一窄中栏场景 `90-mainpanel-conversation.tree.txt`：`MainPanelHost` 宽 436，`TranscriptColumn` 为 `[20,14 396x686]`；`396 = min(920×1.25, 436 − 32×1.25)`，页面内容列与 Chat 使用同一公式，宽窗时 `1120 = min(1150, 1160 − 40)`。

## 未验证

- 文字缩放 100% 下的真实宿主截图未单独重跑；该档位由同一 `ChatColumnMetrics.WidthFor` 公式直接覆盖（上限 920、留白 32）。
- 四页各自的深/浅主题与壁纸组合下宽度由布局几何保证，本轮只跑了默认主题的 `mainpanel` 探针。
