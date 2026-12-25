# 2026-12-25 左栏视觉：参考稿落地

> 状态：已完成（暗主题 mock 取证通过；亮主题、折叠 rail、角标/未读态未复核）

## 1. 来源与边界

- 参考：小红书笔记「侧边栏设计🎨」（`https://www.xiaohongshu.com/explore/6b27937f0000000013004bff`），
  三张轮播图：Tempo 日历侧栏（629×2048）、Splice / Pulse / Quire 三款侧栏对照（1080×1440）、Splice 放大稿（629×2048）。
  获取方式：kimi-webbridge 在用户已登录的浏览器里打开笔记，取 `#noteContainer` 的 slider 原图。
- 只改左栏外观；数据、命令、页面结构不变。用户逐项裁定：
  - A 搜索框右侧 `Ctrl K` 键帽：**不做**。
  - B 一级导航行计数（TODO / Notifications）：**不做**。
  - C 分组标题右侧 `+`：**做**，语义是「新建工作区」（`AddWorkspaceCommand`）。
  - 全宽 `Add workspace…` 按钮：**保留**，与标题行 `+` 同一命令，两处并存。
  - D 底部「运行状态 + 内存 + 设置」组合行：**不做**。

## 2. 参考稿语言 → COAX 落点

| 参考稿 | COAX 落点 | 类名 / 位置 |
|---|---|---|
| 实心圆角方块品牌标记 + 加大品牌名 | 32×32 圆角 9 方块（品牌色实底 + `CoaxAccentFg` 字形 18），标题 14.5 SemiBold，副标题 9.5 宽字距全大写 | `Border.sideBrandMark`、`TextBlock.brandTitle/brandSubtitle` |
| 整条浅填充搜索框 + 左缘放大镜 | 高 32、圆角 10、`CoaxFieldBg` 底、左侧 14px 放大镜、文字内边距 30；focus 描边 `CoaxAccent45`（含 Semi 模板 `PART_ContentPresenterBorder` 三态） | `TextBox.sideFilter`、`CoaxIcon.sideFilterIcon` |
| 42–48 高的导航「药丸」行，激活为中性实底 | 行高 42、圆角 10、内边距 10,0、图标 15；激活 `CoaxFg10` 底 + 图标 accent；hover `CoaxFg07` | `Button.rowBtn.automationNav(.active)` |
| 分组标题：细分隔线 + 全大写宽字距小标题 + 组动作 | 1px `CoaxLine82` 分隔线；`WORKSPACE` 10.5 SemiBold、字距 1.2；行尾 24×24 `+`（`AddWorkspaceCommand`） | `Border.sideDivider`、`TextBlock.sideSectionTitle`、`Button.railBtn.sideSectionBtn` |
| 列表项卡片化（圆角 + 极浅描边 + 浮底） | 工作区行 34 高、圆角 10、预留 1px 描边；当前工作区 `CoaxFg08` 底 + `CoaxLine82` 边；行内 `+` 收到 24×24、常态 0.55 透明 | `Button.rowBtn.sideWsRow(.active)`、`Button.iconBtn.sideRowAction` |
| 树形子项只靠缩进表达层级 | 会话列表 `Margin="20,2,8,2"`，行高 38、圆角 8；未读徽章 `CoaxAccent30` 底 | `ItemsControl`（Agents）、`Button.rowBtn.historyRow`、`Border.sideUnreadBadge` |
| 底部一整条分隔线 + 小字 | 内存行上方 1px `CoaxLine82`，文案 `MEMORY {n} MB`、10px、字距 0.8 | `Border.sideDivider`、`TextBlock.sideFooterText` |
| 入口排与导航同一左缘 | `Files` 菜单按钮 26 高 / 圆角 8；三枚图标钮 26×26 / 圆角 8 | `Button.fileMenuBtn`、`Button.railBtn.sideActionBtn` |

行尾图标对齐：分组标题 `+`、工作区行 `+`、会话行 `×` 统一 24×24、右缘距内容边 8，
三者中心落在同一条竖线上。1440×900 取证 PNG 的像素扫描实测中心均为 x=257.5。

顺序调整：`WORKSPACE` 分组标题与分隔线移到 `AGENT` 行之后、`Add workspace…` 之前，
使「标题 → 组内元素」自上而下成立（改前标题在工作区列表之后）。

## 3. 改动文件

| 文件 | 改动 |
|---|---|
| `desktop/Coax.Desktop/Views/MainWindow.axaml` | 品牌方块、过滤框 + 放大镜、入口排类名、分隔线 + WORKSPACE 标题行（含 `+`）、`Add workspace…` 类名、工作区行类名与右缘留白、会话列表缩进、底部读数行、未读徽章类名 |
| `desktop/Coax.Desktop/Views/MainWindow.Resources.axaml` | `NavRowTemplate`：行距 10,1,8,1、图标 15、列距 12、角标改 accent 实底（字色 `CoaxAccentFg`） |
| `desktop/Coax.Desktop/Themes/Scoped.Sidebar.axaml` | 文件末尾新增整块「参考稿」样式（作用域覆盖前文同名规则），含品牌 / 过滤框 / 入口排 / 导航 / 分组 / 工作区行 / 会话行 / 底部读数 |
| `desktop/Coax.Desktop/Views/MainWindow.axaml.cs` | 内存读数文案 `Memory n MB` → `MEMORY n MB` |
| `desktop/Coax.Desktop/Views/MainWindow.Probes.cs` | `ProbedClasses` 增加本轮新类名，供 style dump 复核 |

## 4. 实测（`00-main.style.txt`，改前 → 改后）

| 控件 | 改前 | 改后 |
|---|---|---|
| `brandTitle` | fs 13 / DemiBold / 98×16 | fs 14.5 / DemiBold / 81×18 |
| `brandSubtitle` | fs 12.4 / 字距 0.6 | fs 9.5 / 字距 1.0 |
| `sideBrandMark` | —（裸 24px 图标） | 32×32、r=9、bg `#FF3E4452`、1px 边 |
| `sideFilter` | —（`TextBox.field` 方角） | 259×32、r=10、pad 30,0,10,0、fs 12 |
| `sideFilterIcon` | — | 14×14 @ (11,9) |
| `automationNav` | 259×40、r=8、pad 8 | 259×42、r=10、pad 10 |
| `sideDivider` | — | 259×1、bg `#FF393E4B` |
| `sideSectionTitle` | —（「Workspace」fs 12.4） | fs 10.5 / DemiBold / 字距 1.2 |
| `sideAddWorkspace` | —（方角 `optionBtn`） | 259×30、r=10、1px 边、fs 12 |
| `sideWsRow.active` | —（扁平行） | 237×34、r=10、bg `#FF2F3238`、1px 边 |
| `sideRowAction` | 28×28 胶囊 | 24×24、r=7、opacity 0.55 |
| `sideSectionBtn` | —（无此入口） | 24×24、r=7、opacity 0.75；与行内 `+`、会话 `×` 同列 |
| `sideFooterText` | —（`fieldDesc`「Memory …」） | fs 10、字距 0.8、`MEMORY 236 MB` |

## 5. 取证

- 改前基线：静默 mock `--shot`，115 PNG、`err.txt` 0 字节。
- 改后终版（含对齐微调）：静默 mock `--shot`，115 PNG、`err.txt` 0 字节；`00-main.style.txt` 复核了上表全部类名。
- 中间还跑过三轮（逐步调整品牌底、间距、缩进），只用于定位差异，不作为验收证据。
- 行尾图标对齐另起一轮取证：1440×900 PNG 上按「中性色 + 亮度」筛图标像素，
  分组 `+`、工作区 `+`、会话 `×` 的中心均为 x=257.5；放大证据
  `docs/evidence/2026-12-25-sidebar-visual/sidebar-row-icons-aligned.png`。
- 对照图：`docs/evidence/2026-12-25-sidebar-visual/sidebar-main-before-after.png`、
  `sidebar-automation-before-after.png`（`docs/evidence/` 被 `.gitignore` 整体排除，属本地产物）。
  左半为改前、右半为改后，均裁左侧 272×500 并等比标注。
- 构建：`pwsh -File build.ps1 -Dev -Fast` → 0 warning / 0 error。

## 6. 未验证 / 限制

- 只证了当前暗主题；亮色主题与自定义壁纸下的对比度未取像素。
- 折叠 rail（56px，`SidebarRailShown`）未改：品牌方块只出现在展开侧栏。本轮没有拍 rail 的对照。
- 导航角标（`BadgeVisible`）与未读徽章没有造态截图，样式值只来自 XAML 与资源换算。
- 搜索框 `:focus` 依赖 Semi 模板 `PART_ContentPresenterBorder`；`--shot` 不触发输入焦点，模板三态未目视。
- 本轮按用户「开始实现」推进：只做编译检查，未跑单测。
