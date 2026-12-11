# 2026-12-11 会话列宽对标 dsh 安装版（正文 920 / 输入卡 952）

> 状态：已实现并取证。运行中的 COAX 实例未重启，代码改动在下次启动生效。
> 用户原话：右栏收起后 Chat 最大宽度比 dsh / zcode 窄，排查两者的最大宽度并对标。
> 决策（用户确认）：按 dsh —— 正文列封顶 `920`，输入卡封顶 `952`；自动编译是、自动测试否、改测试代码否。

## 1. 参考实测

| 客户端 | 正文列 | 输入卡 | 依据 |
|---|---|---|---|
| COAX（改动前） | 877 | 877（同一列） | `ComposerMaxWidth = 877` |
| dsh 桌面端（已安装） | **920** | **952** | `resources/app.asar`：`--dsh-chat-content-width: clamp(680px, column×0.64, 920px)`；输入卡 `= 内容宽 + 32` |
| dsh 源码仓库 | 880 / 912 | 880 / 912 | `D:\SDK\deepseek-harness` 的 CSS，版本落后于安装包，不作准 |
| ZCode 3.10.1 渲染层 | 会话容器 ≥1536 → **1152**；1440 → 1056；1366 → 982；1280 → 896 | 同一列 | `styles-BrdMvRZW.css` 的 `w-[calc(100%-24rem)]` + `max-w-6xl`；Playwright 实测各档 |

ZCode 是响应式规则：容器宽减 384（<1280 时减 96）再封顶。COAX 这次按 dsh 固定封顶；ZCode 在宽屏仍更宽，属其布局选择。

## 2. 落地

| 文件 | 改动 |
|---|---|
| `Views/MainWindow.FlyoutLayout.cs` | `ComposerMaxWidth 877 → 952`；新增 `ChatColumnMaxWidth = 920` |
| `Views/MainWindow.ComposerLayout.cs` | 新增 `ChatColumnWidthFor(available) = min(920, available − 32)`；`ApplyChatColumnWidths` 改用它，输入卡仍走 `ComposerWidthFor` |
| `Views/MainWindow.axaml` | 主 / worker 两张输入卡的 `MaxWidth` 初值 877 → 952；注释同步 |
| `Views/MainWindow.Evidence.cs` | `48-composer-resize` 增加 `columnExpected`，`columnErr` 改与正文列期望（920）比较 |
| `Views/MainWindow.FoldProbe.cs` | `expectedRightEdge` 按 `ChatColumnWidthFor(pane)` 计算，不再写死 877 |

## 3. 取证（mock 真实宿主，右栏关闭 / 1440 窗宽）

`pwsh -File scripts/agent/probe.ps1 shot chat-column -Full -NoBuild`：`PROBE-WALL 4.1s`、`EXIT 0`、`png=39`、`err.txt` 0 字节。

```text
window=1440 pane=1156 column=920 columnMid=858 paneMid=858 composer=952 composerLeft=382
columnLeft=398 stickyW=920 changes=920 changesVisible=False jumpRight=1304 planRight=1304
planVisible=False expectedRightEdge=1304
```

- 布局树：`DockPanel#TranscriptColumn [118,14 920x682]`、`Border#ComposerShell [102,794 952x88]`、`Border#ChangesBar [118,0 920x47]`。
- 两列各自居中：`118 + 920/2 = 102 + 952/2 = 578`，与中栏中线一致；列左缘相差 16px（dsh 同样如此：输入卡比正文宽 32）。
- `jumpRight = planRight = expectedRightEdge = 1304`，浮动件仍贴正文列右缘 − 14。
- 编译：`build.ps1 -Dev -Fast` 0 warning / 0 error。

## 4. 操作注意

`-Scenario chat-column` 的隔离 home 会恢复 `coax-layout.json`。若其中 `DetailsOpen=true`，布局恢复发生在探针关右栏之后，会把右栏重新打开（表现为 `pane=436`、列宽 404）。取证前把 `artifacts\probe\last\home\coax-layout.json` 两处 `DetailsOpen` 置 `false` 即可；这只动探针产物，不碰用户真实布局。

## 5. 边界

- 运行中的 COAX（PID 49660 / 88476 等）未重启，未关闭；本次只编译与 mock 取证，未做 `-Live`。
- 右栏打开、中栏 <952 时行为不变：正文列 = 中栏 − 32，输入卡 = 中栏 − 32。
- Trajectory 页签仍铺满，不收进正文列。

## 6. 复核（2026-12-11 二次）：窗口同大，差在 dsh 的 1.25 设备缩放

用户在两张同尺寸（2000×1171）截图上仍觉得 COAX 短。用应用内已知常量反解每张截图的缩放：

| 常量 | COAX 截图实测 | 反解缩放 | dsh 截图实测 | 反解缩放 |
|---|---|---|---|---|
| 侧栏宽 | 310 px（382） | 0.81 | 284 px（280） | 1.01 |
| 正文列 | 750 px（920） | 0.815 | 938 px（920） | 1.019 |
| 输入卡 | 775 px（952） | 0.814 | 970 px（952） | 1.019 |
| `Button.capBtn` 42 宽（三钮图标中心间距） | 34 px | 0.81 | Windows 原生钮间距 46.5 | 1.01 |

四处互相独立，缩放解唯一：**两侧客户区物理宽度相同（≈2460 px）；COAX 的 CSS px 就是物理 px（`RenderScaling 1.0`，`--shot` PNG 与窗口逻辑尺寸 1:1），dsh 的 CSS px × 1.25 = 物理 px（Chromium `devicePixelRatio 1.25`）。**

- 占比：COAX 920/2470 = 37.4%；dsh 920/1970 = 46.7%。差 1.25×，与 devicePixelRatio 完全相等。
- 根因：本机 `GetDpiForSystem / GetDpiForWindow = 96`、显示缩放 100%，但 `HKCU\Software\Microsoft\Accessibility\TextScaleFactor = 125`。Chromium（dsh）把 Windows 的文字缩放当成设备缩放系数，整页排版（列宽 + 字号）放大 1.25；Avalonia（COAX）`RenderScaling` 仍是 1.0，`TextScale` 只放大字号。
- dsh 实测（最大化）：`innerWidth 1968`、`devicePixelRatio 1.25`、`.column = 920 CSS`、输入卡 `952 CSS` → **正文列 1150 物理 px、输入卡 1190**。COAX 同窗口下正文列 952 物理 px。
- 结论：CSS 基数两边一致（920 / 952），观感差来自 dsh 的 1.25 设备缩放；逐像素对标要让 COAX 的列宽基数也乘同一个 `TextScale.Factor`。

## 7. 落地（二次）：列宽基数随系统文字缩放

| 文件 | 改动 |
|---|---|
| `Views/MainWindow.FlyoutLayout.cs` | `ComposerMaxWidth` / `ChatColumnMaxWidth` / `ComposerSideInset` 改为基数 × `TextScale.Factor`（`WidthZoom`）；基数仍是 952 / 920 / 32 |
| `Services/CoaxFonts.cs` | 发布 `CoaxComposerMaxWidth = TextScale.Point(952)`、`CoaxChatColumnMaxWidth = TextScale.Point(920)` |
| `Views/MainWindow.axaml` | 4 处输入卡 `MaxWidth` 与 `TranscriptColumn.MaxWidth` 改绑上面两个资源（原先写死 952 会把命令式写入的 1190 夹回去） |

取证（隔离 home：`DetailsOpen` 两处 false、`WindowWidth 2560`、`SidebarWidth 382`，模拟用户的最大化窗口）：

```text
window=2560 pane=2174 column=1150 columnMid=1469 paneMid=1469 composer=1190
composerLeft=874 columnLeft=894 stickyW=1150 changes=1150 jumpRight=2030
```

布局树：`DockPanel#TranscriptColumn [512,14 1150x1222]`、`Border#ComposerShell [492,1334 1190x88]`；PNG 2560×1440（`RenderScaling 1.0`）。同一 home 设 `COAX_TEXT_SCALE=100` 复跑：`column=920 composer=952`，基数不漂。

运行中的 COAX 仍是旧 dev2 产物（`ComposerMaxWidth 877`，PID 49660），未重启；改动在主仓库，合并 dev2 后重新构建生效。
