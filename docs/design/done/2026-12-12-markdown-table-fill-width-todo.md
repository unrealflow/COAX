# COAX Markdown 表格铺满 Chat 宽度（2026-12-12）与 TODO

> 状态：已实现（2026-12-12，方案 A）。`Border.mdTable` 去掉 `HorizontalAlignment="Left"` 后回到 `Stretch`；
> Chat 与会话流共用同一渲染器，文件查看器同样铺满。取证见 §6。
> 需求原话：「这里表格渲染的宽高是怎么定的，能始终让表格的宽填满这个 Chat 宽度吗？」
> 本轮只读代码 + 量测截图，未编译、未改代码。

## 0. 现状：宽高由什么决定

### 0.1 宽

| 落点 | 事实 |
|---|---|
| `desktop/Coax.Desktop/Controls/MarkdownBlock.cs:786` | `BuildTable(List<string> rows)`：首行表头，分隔行丢弃，逐格加右侧 / 下侧 1px 分隔线 |
| `MarkdownBlock.cs:797-802` | 每列一个 `ColumnDefinition(1, GridUnitType.Star)`，意图是 N 列等分 |
| `desktop/Coax.Desktop/Themes/CoaxControls.axaml:2528-2534` | 外框 `Border.mdTable`：1px 边、8px 圆角、`ClipToBounds` |
| `CoaxControls.axaml:2533` | `HorizontalAlignment="Left"`：外框按自身期望宽度收在内容宽度上 |
| `CoaxControls.axaml:2536-2541` | 单元格 `Padding=8,5`、`MinWidth=56` |

Avalonia `Grid` 的期望宽度 = 各列内容宽度（`MinSize`）之和。外框左对齐后拿到的排布宽度就等于这个内容宽度，Star 列只在排布空间大于内容宽度时才等分；当前这条路径永远走不到，列宽停在每列内容宽度上。

取证一（样式转储，`artifacts/verify/dev2-merge/startup/20-markdown.style.txt`，宿主内容宽 406）：

- `Border.mdTable [0,936 274x162]`，三列实际 `86 / 56 / 130`（合计 272 + 2px 边框）；
- 同一宿主 `Border.mdCode [0,1202 406x162]`，代码块铺满 406。

取证二（用户截图逐像素量测）：

- 表格 `x=34..505`，宽 471；列分隔线在 `x=90 / 267 / 323`，列宽 `56 / 177 / 56 / 182`；
- 表格右侧到图右缘留 178px 空底（`#21242B`）；
- 表头底色 `#2C2F35`（`CoaxFg07` 压在 `#21242B` 上），行内代码 `#CC9962`、文件引用 `#6DB0F1`，与 `CoaxPalette.cs:562-564` 一致，确认为 Coax 会话流渲染。

### 0.2 高

- `MarkdownBlock.cs:807`：每行 `RowDefinition(GridLength.Auto)`，表格无固定高度、无上限、无内部滚动。
- 行高 = 该行最高单元格 = `Padding(8,5)`（`CoaxControls.axaml:2539`）+ 折行后文本高度；表高 = 各行行高之和。
- 截图数据行高 `326 / 209 / 322`：证据列被压到 182px，路径按字符折行，行高被撑开。

## 1. 目标 / 非目标

目标：表格宽度始终等于承载容器宽度，列宽等分；长单元格按新列宽重新折行，行高随之下降。

- Chat：agent 气泡沿用正文列（上限 920，右栏展开时 ≤ 909），user 气泡 `Border.bubble.user` 上限 520（`CoaxControls.axaml:339`）。
- 文件查看器：`Views/FileViewerPanel.axaml:150` 同一渲染器，铺满查看器内容宽。

非目标：固定列宽比例、`max-width` 封顶、横向滚动、按内容自适应列宽。

## 2. 验收

1. 样式旁证：`Border.mdTable` 的 `Bounds.Width` 与宿主内容宽相同（如 406 → 406），各列 = 内容宽 / N。
2. 截图：同一张表铺满正文列，右侧无空底；证据列变宽后行高下降。
3. 快探针：`pwsh -File scripts/agent/probe.ps1 shot chat-column` 绿；收尾跑一次 `-Full` 出截图 + 布局树。
4. 回归：文件查看器 markdown 页（`--shot` 的 `20-markdown`）不因铺满出现横向溢出。

## 3. 改法（待确认后执行）

- 方案 A（推荐，一行）：删除 `CoaxControls.axaml:2533` 的 `HorizontalAlignment="Left"`，外框回到默认 `Stretch`。Chat 与文件查看器同时铺满。
- 方案 B（分流）：`MarkdownBlock` 按宿主加类名或属性（如 `mdTableFill`），只让 Chat 生效；文件查看器保持内容宽。改动多一点。

风险：

- 短表（如两列「能力 / 状态」）会等分成很宽的列，信息密度下降；若只想要 Chat 铺满、查看器保持紧凑，走方案 B。
- 铺满后 `MinWidth=56` 不再影响布局（列宽远大于下限），样式无需删。

## 4. 未验证

- 铺满后的实机截图与行高收敛值（需改完后取证）。
- 极窄窗口（正文列 ≈ 400）下四列表格的折行观感。
- 文件查看器铺满是否符合预期。

## 5. 待确认（本轮已按推荐项执行）

1. 是否自动执行编译检查（`build.ps1 -Dev -Fast`）？——是，本轮已跑 `probe.ps1 build`（0 警告 0 错误）。
2. 是否自动运行测试（`build.ps1 -Tests`）？——是，见 ui 文档 §8 的 37 项单测重跑记录。
3. 是否允许新增 / 修改测试代码？——是，探针断言随本轮新增。
4. Chat 与文件查看器两处都铺满（方案 A），还是只 Chat（方案 B）？——方案 A，两处都铺满。

## 6. 落地与取证（2026-12-12）

- 样式落点：`desktop/Coax.Desktop/Themes/CoaxControls.axaml:2566-2571` 的 `Border.mdTable` 已无 `HorizontalAlignment="Left"`，
  外框按 `Stretch` 取宿主宽；`MinWidth=56` 仍在（列宽远大于下限，不参与当前布局）。
- 探针：`pwsh -File scripts/agent/probe.ps1 shot md-cards -Full`，产物目录 `%TEMP%\coax-r3-md4`，
  `PROBE md-cards total=5 pass=5 fail=0`。断言原文（`60-md-cards.probe.txt`）：
  - 会话流：`[MD] chat blocks=2 cards=2 trees=[1,1] tables=1 filled=1 [host=366/table=366] ok=True`
  - 文件查看器：`[MD] viewer tables=2 filled=2 [host=366/table=366;host=416/table=416] ok=True`
  - 判定：表格外框 `Bounds.Width` 与宿主内容宽差 ≤ 2 px 计为铺满；两处均为 0 px 差。
- 截图与布局树：同目录 `60-md-cards*.png`、`60-md-cards.tree.txt`、`60-md-cards.style.txt`、`61-md-viewer*.png`。
- 未验证：极窄窗口（正文列 ≈ 400）下四列表格的折行观感；铺满后行高的收敛数值（需要人工目视截图确认观感）。
