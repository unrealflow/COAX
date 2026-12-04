# 2026-12-03 自动化任务顶层页与 Ctrl+P 快速打开

> 功能文档（两件事合在一起）。内存口径复核见 `docs/design/2026-12-03-memory.md`。
> 内容对应 2026-12-02 / 2026-12-03 已落地的改动。

## 1. 自动化任务顶层页

### 1.1 入口与布局

- 入口两处：折叠态 56 px rail 的闪电按钮（带未开启计数角标），展开态左栏
  「自动化任务 · 定时 / 计划 / 运行记录」整行按钮；两处都绑 `ToggleAutomationPageCommand`，
  选中态 `Classes.active` / `Classes.automationActive` 跟 `AutomationPageOpen`。
- 探针取当前可见的入口，执行它自己的 `Command` 绑定（`Button.OnClick` 的同一路径），
  覆盖「控件 → 绑定 → 命令」；OS 级指针投递的缺口见 §1.4。
- 页面占满会话栏 + 右栏（`Grid.Row=1 Column=1 ColumnSpan=3 ZIndex=10`），左栏保持可见；
  页内是页头（标题 + 计数胶囊 + 副标题 + 关闭 / 新建）、筛选（已开启 / 已暂停 / 全部）、
  搜索、任务卡列表与空态。
- 搜索框有 320 px 下限（`MinWidth`），避免按内容收缩到 209 px；tree 实测 `TextBox [0,0 320x32]`。

### 1.2 任务卡、抽屉与数据

- 任务卡：名称 + 可点击状态胶囊（开启 / 暂停）+ 工作区胶囊 + 摘要 + 「计划 · 下次 · 上次」，
  右侧「立即运行 / 编辑 / ⋯（暂停·删除）」。
- 新建 / 编辑抽屉 380 px：名称、内容、关联工作区、重复（仅一次 / 每天 / 每周 / 自定义 cron）、
  时间、周几、创建后立即开启；底部错误行 + 取消 / 保存。
- 数据仍走进程级 `AutomationService`（`~/.chatacp/cron.json`，20 s 调度），页面每 250 ms
  合并一次变更通知；保存 / 删除 / 启停立即回写。
- Esc 分层：抽屉打开先关抽屉、页面保留；再按一次关整页。探针
  `esc1 handled=True drawer=False page=True`、`esc2 handled=True page=False`。

### 1.3 探针

`52-quick-open-automation.probe.txt`（`--shot`，mock）关键行：

```
navButton=True navVisible=True navCommand=True railCommand=True railVisible=False entry=nav
open=True host=visible=True bounds=[280,0 1160x900]
tasks=1 enabled=1 paused=1 countText='1 个已开启 · 1 个已暂停'
rows=每日会话摘要/已开启/COAX
badge=1/1 railBadge=True
filters=已开启,已暂停,全部 filter=0
filterStyle item=Transparent cp=#ff3c4045
drawer=True title='新建自动化任务' workspaces=1 cron='0 9 * * *'
afterSave drawer=False status='已创建「shot 新建任务」' jobs=3
savedCron=30 8 * * *
pausedFilter=1 empty=False
search='依赖' hits=1 first='每周依赖巡检'
pageClosed=True
esc1 handled=True drawer=False page=True
esc2 handled=True page=False
```

### 1.4 未验证

- OS 指针命中链路：隐藏桌面的背景点击没有送达 Avalonia。2026-12-03 复审用 `--mock` 重跑对照：
  点自动化 rail 按钮（client 28,177）与不点的两场截图，像素差 497 / 435 个采样点、差异框都在
  空态氛围动画区间 `[660,492 2000,708]`，点击没有产生页面级变化；`mouse_click` 返回
  `mode=background` 而不是前台注入。可见入口按钮的 Command 绑定 → 页面打开、按钮几何与截图已验证，
  OS 指针命中与 `WM_LBUTTONDOWN → Avalonia 输入` 这一段仍未验证（需要一次前台桌面回归）。

## 2. Ctrl+P 快速打开

- `Services/QuickOpenService.cs`：只扫路径、不读正文；跳过 `.git/bin/obj/node_modules/...`；
  扫描在后台线程（`quickopen.built files=N` 打点）。
- 最近列表：查看器每次 `Open`、agent 的 `read/edit/write/list` 工具行都会 `Touch`；
  相对路径落 `~/.chatacp/quick-open.json`（每工作区 200 条，1.5 s 防抖写）。
- 排序：文件名全等 1200 / 前缀 900 / 包含 700 / 路径包含 320 / 文件名子序列 120，
  再按路径长度给短路径加分，最近使用加 1500 并随名次衰减；空查询只列最近。
- 交互：`Ctrl+P` 打开（终端聚焦时也先由应用接管），↑/↓ 选择、Enter 打开、Esc 关闭；
  打开走 `FileViewer.Open` + 右栏 Files 页签 + 最近记录。
- 索引上限：每个工作区最多 120,000 条路径；同时只保留 2 个工作区的完整文件表，
  第三个工作区用到时重新扫描（最近列表不丢）；大仓库搜索按核分块，每块只留前 256 条候选
  （块内按当前末位剪枝），合并后取前 40，避免为「e」这类单字母查询分配十万条记录。
- 选中行：背景走 `ListBoxItem:selected /template/ ContentPresenter`，色值用 `CoaxFg16`
  （#3C4045）。主题 accent 是 #3E4452，`CoaxAccent20` 混底只有 #272B33，和卡片底 #23272E
  几乎分不出来，所以没有沿用 accent 档。
- 结果重建后保持高亮：`Results.Clear()` 会让 ListBox 把 `SelectedIndex` 双向写回 -1，
  `Apply` 先记住旧索引、重建后再按新数量夹紧写回（0..Count-1）。
- 性能（本仓库，约 1,500 个最近 + 全量索引）：索引构建 `buildMs=41–44`，
  直接搜索 `directSearchMs=2.0–4.0`，查询「MainWindow」16 条命中。十万文件基准见 §2.1。

`52-quick-open-automation.probe.txt` 关键行：

```
indexBuilt=True buildMs=43 ctrlPHandled=True open=True loading=False
focus='SearchBox' results=10 status='最近 10 个文件 · 输入文件名搜索全部'
first=MainWindow.axaml@desktop/Coax.Desktop/Views/s1500/recent=True | Rows.cs@…/s1500/recent=True
rowStyle idx=0 classes=':selected' item=Transparent cp=#ff3c4045
query results=16 status='16 个结果'
top=MainWindow.axaml/s2466/recent=True | MainWindow.axaml.cs/s965/recent=False
directSearchMs=4.0 hits=16 firstIsAxml=True
keys=Down:True,Up:True,Return:True
afterEnter open=False viewer='…\Views\QuickOpenView.axaml' detailsTab=1 filesOpen=True
noMatch results=0 isEmpty=True status='没有匹配的文件'
escHandled=True closed=True
```

像素复核：`52d-quick-open-query.png` 首行 y=141–179、x=414–1026 连续 `#3C4045`，
行高 39 px、宽 614 px，与 `ListBoxItem [0,0 614x39]` 对齐；视觉模型确认「第一行有选中底色」。

### 2.1 十万文件基准

场景：`Coax.Spike quickopen <root> 100000` 在 `%TEMP%` 新建 100,000 个空文件
（1,000 个目录，`.cs/.axaml/.md/.json/.ts` 轮换），生成后立即建索引；每组查询 20 次、
前 3 次预热，取 p50 / p95 与每次分配字节。生成耗时 41.4 s（不计入 buildMs）。

| 阶段 | 冷建索引 | 宽查询 p50 | 单次查询分配 |
|---|---:|---:|---:|
| 初始实现 | 21,739 ms | 38.9–42.6 ms | ~61 MB |
| 路径扫描 `string.Create` + span 打分 | 460–465 ms | 22–28 ms | 61–94 KB |
| 下标二分映射 + 阈值剪枝（512） | 460 ms | 22.5–24.8 ms | 93 KB |
| 并行分块 + 每块 256（当前） | **441–464 ms** | **4.8–8.6 ms** | **80–82 KB** |

中间两行是同一棵十万文件树的复跑；首行与末行都是新建 10 万文件后立即构建（生成与建索引同一场运行）。

当前实现（新树冷跑 `docs/evidence/2026-12-02-final9/quickopen-100k-cold.txt`；
重跑同树的连续输入 `quickopen-100k-typed.txt`；宽查询为命中 40 条的单字母）：

| 查询 | 命中 | p50 | p95 | 分配 |
|---|---:|---:|---:|---:|
| `a` | 40 | 8.57 ms | 11.98 ms | 81.9 KB |
| `e` | 40 | 5.98 ms | 21.46 ms | 81.3 KB |
| `s` | 40 | 4.75 ms | 6.00 ms | 81.3 KB |
| `widget` | 40 | 4.77 ms | 5.78 ms | 81.3 KB |
| `ma` / `main` / `view` / `readme` / `zzz-none` | 0–40 | 1.76–2.32 ms | ≤4.07 ms | 22.4 KB |
| `0123` | 40 | 2.34 ms | 2.69 ms | 45.1 KB |

连续输入（每步多一个字符，每步 10 次取 p50）：

```
typedP50Ms=w:5.58,wi:5.00,wid:5.20,widg:4.98,widge:5.13,widget:5.37,widget0:4.95,widget00:3.07
```

索引常驻 9.5 MB（10 万条相对路径 + 数组）；同时最多保留 2 个工作区，上限约 19 MB。
索引在后台线程构建，首开 Ctrl+P 等这一次构建（十万文件约 0.45 s），之后每次按键是上表的单次延迟。

## 3. 验证方式

```powershell
pwsh -File .\build.ps1 -Dev -Fast
pwsh -File .\run.ps1 -Dev -Shot docs\evidence\2026-12-02-final9 -Quiet -ShotExit -Wait -NoBuild
# 判据：exit=0、118 张 PNG、err.txt 0 字节；52-quick-open-automation.probe.txt 见上
```

十万文件基准：

```powershell
& .\desktop\Coax.Spike\bin\Release\net10.0\Coax.Spike.exe quickopen $env:TEMP\coax-bench-100k-cold 100000 $env:TEMP\coax-quickopen-cold.txt
# 已有树重复跑把 genCount 换成 0；输出末行应为 RESULT: PASS
```

## 4. 未验证

- 自动化页的 OS 指针命中链路未验证，见 §1.4。
