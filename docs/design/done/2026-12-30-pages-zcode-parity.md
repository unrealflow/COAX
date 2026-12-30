# 顶层四页样式对标 ZCode（Automation / TODO / Notification / Mail）

日期：2026-12-30
范围：`desktop/Coax.Desktop` 的主面板四页（`AutomationPageView` / `TodoPageView` /
`NotificationChannelsPageView` / `MailPageView`）、共用外壳 `Themes/PagePanels.axaml`，
以及新增的内容列控件 `Controls/PageColumn.cs`。

## 1. 用户原话与验收口径

1. 「Automation、TODO、Notification、MailBox 等这些的样式和布局看着很不舒服，帮按 zcode 的自动化、
   插件、设置这三个节目的样式和布局进行对标，且**尽量减少文本描述**。但注意仍需保持与 COAX 主题的融洽」
2. 「还需要进一步对标自动化、插件、设置三页的内容布局和样式，包括但不限于**不占满整个页面宽度**等，
   先列一个清单让我看看」
3. 「先 1–18 全做，E 组不做」

验收以真实宿主产物为准：`probe.ps1 shot mainpanel -Full` 的截图与布局树，加关键像素采样；
单测只覆盖派生属性，不代替目视。

## 2. 对标来源

ZCode Desktop 3.10.1 解包产物（`D:\SDK\zcode-re-archive\.tmp-zcode-re\extract`）：

- 自动化页：`out/renderer/assets/styles-C2WGZ-SY.js` 偏移 2,720,000–2,756,000（列表 / 卡片网格 / 空态 / 模板）。
- 插件页：同文件偏移 4,235,000–4,290,000（分组 + 圆角列表行 + 行尾菜单 + 开关）。
- 设置页外壳：同文件偏移 4,389,500–4,412,000（分组、导航项、内容区）。
- token：`out/renderer/assets/styles-BrdMvRZW.css`（`--text-ui-*`、`--color-foreground-*`、
  `--color-surface/hover/selected/border`）。

内容列的直接依据：`J2 = "mx-auto w-full max-w-4xl px-4 pb-8 pt-0 lg:px-8 lg:pb-10"`
（@2,639,790），4 处使用——off-peak 编辑 @2,650,344、自动化编辑器 @2,688,804、
自动化列表 @2,733,370、设置主区 @4,410,205。

解包产物对应的安装目录已为空壳，未运行 GUI；结构来自组件 JSX 与 CSS，未做与 ZCode 的像素级对照。

## 3. 清单 1–18 落地

| # | 目标（ZCode） | 落地值 |
|---|---|---|
| 1 | 内容最大宽 896 居中 | 新 `PageColumn`：`ColumnMaxWidth = 896`，`max-w-4xl` = 56rem |
| 2 | 左右内边距 32 / <1024 时 16 | `PageColumn`：可用宽 ≥1024 取 32，否则 16 |
| 3 | 底部留白 40 | 四页内容根容器 `Margin="0,0,0,40"`（Automation / TODO / Mail 的 StackPanel、Channels 的 listGroup） |
| 4 | 拖动条 42 + 12 | 页面壳 `Grid RowDefinitions="42,*"`；页头 `Margin="0,12,0,24"` |
| 5 | 标题 24 SemiBold | `TextBlock.pageTitle` 22 → 24 |
| 6 | 标题↔副标题 12 | 页头左列 `StackPanel Spacing="12"` |
| 7 | 页头↔工具行 20~24 | 页头 `Margin` 下沿 24（含副标题取 24） |
| 8 | 工具行↔列表 16 | 筛选 / 工具行 `Margin="0,0,0,16"` |
| 9 | 主按钮 30、图标钮 30 | `Button.tool` 28 → 30；`Button.iconBtn` 28 → 30 |
| 10 | 容器 3% 底、无边框 | `Border.listGroup`：`CoaxFg03`、`BorderThickness 0`、`CoaxRadiusMd`、`ClipToBounds` |
| 11 | 行内边距 16,11 | `Border.listRow` `Padding="16,11"` |
| 12 | 分隔 1px 5%、末行无 | 行底 `CoaxFg05` 1px；`ContentPresenter:nth-last-child(1) Border.listRow` 去掉末行 |
| 13 | 行图标 36 / 圆角 12 / 行底色块 | `Border.rowIcon` 36×36、`CoaxRadiusMd`、`CoaxBg` |
| 14 | 分组头 13 SemiBold + 计数 | `TextBlock.sectionHeader` 12.5 → 13；组头文案带计数（`Pending (n)` 等） |
| 15 | 分组间距 24 | `sectionHeader` `Margin="0,24,0,10"`，容器不再自带上下间距 |
| 16 | 卡片间距 16 | `Border.cardSlot` `Margin 8` + 卡片 `ItemsControl Margin="-8,0,-8,40"` |
| 17 | 卡片内边距 12 | `Border.gridCard` `Padding 12`、`Height 132` |
| 18 | 标题↔描述 10~12 | 卡片内描述块 `Margin="0,10,0,0"`（10px） |

未做：第 19 条（超 8 张限高滚动，清单里标可选、在 18 之外）；E 组 20–22（Mailbox 两栏导航、
行式设置编辑器、页面卡片外壳）；23–26 维持原状（42px 拖动条、行尾 `⋯` 常显、卡片固定两列、
13px 正文基准）。

## 4. token 换算

ZCode 以 `--ui-font-size`（默认 14）为基准；COAX 正文 13、说明 11。

| ZCode | 值 | COAX 落点 |
|---|---|---|
| `text-ui-xl` / `lg` / `base` / `sm` / `xs` | 18 / 16 / 14 / 12 / 10 | 24 页标题、13 行标题、12 副标题、11 说明 |
| `foreground-subtle` / `subtlest` | 前景 60% / 40% | `CoaxMuted` / `CoaxMutedBody` |
| `bg-surface` / `hover` / `selected` | 3% / 6% / 10% 叠加 | `CoaxFg03` / `CoaxFg05` / `CoaxFg12` |
| `border` / `card-border` | 10% 前景 | `CoaxLine` / `CoaxCardBorder` |
| `bg-card` | 卡片色 | `CoaxCardBg` |
| `rounded-xl` / `rounded-full` | 12 / 胶囊 | `CoaxRadiusMd` / `CoaxRadiusPill` |

## 5. 内容列 `PageColumn`

`Controls/PageColumn.cs`（`Decorator` 子类）：测量时把子元素宽度压到
`min(896, 可用宽 - 2×边距)`，排列时水平居中；页面占满整行高度，列表区拿到真实视口。
四页统一结构：

```
Grid RowDefinitions="42,*"
├─ 42px 拖动条（WindowDragRegion + WindowCaptionButtons）
└─ PageColumn
   └─ Grid RowDefinitions="Auto,*"
      ├─ 页头（Margin 0,12,0,24）
      └─ 工具行 + 内容区
```

1440 窗口实测：中栏 1160 宽（侧栏 280 + 分隔线），内容列 x=412..1308（896），
列表容器 888 宽（右侧 8 让位覆盖式滚动条）。

## 6. 共用样式 `PagePanels.axaml`（最终值）

- `TextBlock.pageTitle`：24 SemiBold。
- `Border.pageCount`：`CoaxFg07` 胶囊 + `Padding 8,1`。
- `TextBlock.sectionHeader`：13 SemiBold `CoaxFg`，`Margin 0,24,0,10`。
- `Border.listGroup`：`CoaxFg03`、无边框、`CoaxRadiusMd`、`ClipToBounds`、`VerticalAlignment=Top`。
- `Border.listRow`：`Padding 16,11`、底边 1px `CoaxFg05`；hover `CoaxFg05` 底。
- `ContentPresenter:nth-last-child(1) Border.listRow`：`BorderThickness 0`（末行无线）。
- `Border.rowIcon`：36×36、`CoaxRadiusMd`、`CoaxBg`。
- `Border.cardSlot` / `Border.gridCard`（`Margin 8` / `Height 132`、`Padding 12`）：本次对标时新增，
  已于 2026-12-30 晚些随整栏行改造从 `PagePanels.axaml` 删除（`2026-12-30-automation-full-width-rows.md`）。
- `Border.fieldCard`：`Padding 14,12`、`Margin 0,12,0,10`。
- `Border.emptyBox`：`CoaxFg03` + `CoaxLine` 1px、`CoaxRadiusLg`、`MinHeight 226`。
- `Button.tool` 30、`Button.iconBtn` 30、`Button.rowIconBtn` 24、`Button.rowAction` 22。
- `Button.statusPill.on` 用 `CoaxOkBg14/CoaxOk`：浅色强调主题下 `CoaxAccent16/CoaxAccent` 前景与底色同档，读不出状态。

## 7. 四页结构

**Automation**：页头「Automation + 计数」+ 刷新 / `⋯`（Notification Channels / Reminders / Close）/
`New Task`；工具行 = 胶囊筛选（Enabled / Paused / All）+ 300px 搜索；任务列表在
2026-12-30 当天晚些按用户要求改回整栏行布局（`listGroup` / `listRow`，对齐 TODO 的行形态与
行内编辑器展开/折叠，见 `2026-12-30-automation-full-width-rows.md`）；空态满宽。
原两列 132px 卡片网格与卡片内 `⋯` 菜单已被该变更取代。

**TODO**：页头「TODO Queue + 统计徽标」+ 相位副标题 + 刷新 / `⋯` / `New TODO`；
工作区下拉（`MinWidth 150`）+ 状态胶囊；五段共用行模板（36 图标 + 标题 + 状态胶囊 + ID、
单行正文 + 工作区、行尾 `⋯`）；Done 组用折叠箭头收纳；抽屉保留。
临时把队列首条改为 `pending` 取证行形态（36 图标、16/11 内边距、5% 分隔线），随后已还原 `queue.json`。

**Notification**：页头「Channels + 计数」+ 刷新 / 关闭 / `New Channel`；行 = 铃图标 + 名称
（`MaxWidth 220`）+ 启停胶囊 + 单行 endpoint + 类型 chip + `⋯`（Test / Edit / Toggle / Delete）。
底部状态条只在有操作结果时出现（`ShowStatusNote`），不再与页头计数重复同一句「N channels」。

**Mail**：页头「Mailbox + Accounts/Rules 计数」+ 刷新 / 轮询 / `⋯` / `New Rule`；
五段（Accounts / Messages / Rules / Awaiting approval / Recent activity）各 `sectionHeader` + `listGroup`；
账户与规则行同为「图标 + 名称 + 启停胶囊 + 单行信息 + `⋯`」；消息区保留左列表行 + 右详情卡；
编辑器统一 `fieldCard` 两列表单。

四页主 `ScrollViewer` 统一 `Padding="0,0,8,0"`，给覆盖式滚动条让位，避免压住容器圆角。

## 8. 过程中修掉的问题

- `Border.listGroup` 在 `ScrollViewer` 里被拉伸到整屏：加 `VerticalAlignment=Top`。
- 滚动条贴住容器右缘：主滚动区右内边距 8。
- TODO 行标题 `Auto` 列导致长标题挤出：改 `*` 并单行截断。
- 页头统计徽标溢出压住右侧按钮：计数胶囊 `MaxWidth` + 省略号。
- 启停胶囊在浅色强调主题下对比过低：换 `CoaxOkBg14/CoaxOk`。
- Channels 页头计数与底部状态条重复：新增 `ShowStatusNote`（空态或与计数相同则隐藏）。
- 末行分隔线：Avalonia 的选择器**没有** `:last-child` 别名，写成 `:last-child` 会被当作未知伪类
  **静默永不匹配**；只有函数式 `:nth-last-child(n)`。用红色背景做命中实验确认后改成
  `ContentPresenter:nth-last-child(1) Border.listRow`。

## 9. 验证证据

- `pwsh -File build.ps1 -Dev -Fast`：0 warning / 0 error。
- `pwsh -File scripts/agent/probe.ps1 shot mainpanel -Full`：**total=17 pass=17 fail=0**、`EXIT 0`、
  `png=10 err-bytes=0`、`PROBE-WALL 41.3s`。
  - `MP13/channels ... rows=2 model=2 details=0`。
  - `MP5/narrow-1024 center=744 page=744`、`MP5/narrow-980 center=924 page=924`。
- 像素采样（`90-mainpanel-channels.png`，1440×900）：
  - 容器底色 `38,42,48`（`CoaxFg03` 叠在 `33,37,43` 页面底上），x=412..1299、宽 888。
  - 行间分隔线 1px `42,45,51`（`CoaxFg05`，y=169）。
  - 容器底缘 y=232 直接回到页面底色 `33,37,43`，末行分隔线已去掉。
- 截图目视：`90-mainpanel-{automation,todo,channels,mail,narrow-1024,narrow-980}.png`；
  1024 窄窗下内容列左右 16、页头计数胶囊与副标题按可用宽度省略。

## 10. 已知限制

- ZCode 的「悬停才显形」行操作在 Avalonia 用常驻弱化按钮实现（`rowIconBtn` / `rowAction`），
  没有 group-hover；行尾 `⋯` 始终可见。
- 两列 132px 任务卡是本次对标时的形态，已于 2026-12-30 晚些改为整栏行（见
  `2026-12-30-automation-full-width-rows.md`）；整栏行与行内编辑器展开/收起未目视。
- TODO 行内编辑器、通知页编辑抽屉、邮箱消息详情长正文同样未目视。
- 本机 ZCode 安装目录为空，无法运行 GUI 做像素级对照；结论基于组件源码与 CSS 变量。
