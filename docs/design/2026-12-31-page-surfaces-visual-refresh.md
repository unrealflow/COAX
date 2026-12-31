# 顶层四页视觉重做与主题壁纸生效（TODO / Automation / Notification Channels / Mailbox）

> 日期：2026-12-31。范围：`desktop/Coax.Desktop` 四个顶层页 + 共用 `Themes/PagePanels.axaml` + 页面底/玻璃层。
> 结论：四页已改为共享一套「玻璃内容面 + 列表基元 + 状态徽章 + 空/加载/错误态 + 卡片编辑器」，
> 主题壁纸、洗色、`imageWeight` / `chromeOpacity` / `chromeBlur` / `workersUiTheme` 在四页上实证生效；
> 构建 0 警告 0 错误；主面板探针在暗/亮/有壁纸/无壁纸/低参数/workers 主题六组配置下全部断言通过。
> 未验证项见 §7。

## 1. 参考稿与设计语言

- **ZCode 3.10.1**（`Themes/PagePanels.axaml` 原有注释已声明对标其「自动化 / 插件 / 设置」三页；本机参考归档在
  `D:\SDK\zcode-re-archive\.tmp-zcode-re`，本轮未重新截取外部参考图）：24px 页标题 + 计数徽标 + 一行副标题 +
  胶囊筛选 + 圆角列表容器（行 = 图标块 + 标题 + 徽章 + 次要元信息 + 行尾 ⋯）+ 低对比空态 + 卡片式内联编辑器。
- **OpenBot**（openbot-hub/openbot，Electron + Vue 3 桌面端，本地无源码）：取「卡片 + 分组 + 明确状态徽章」的
  信息层次与状态呈现，不照搬智能体 / 团队编排形态。
- **参考截图落盘状态**：本轮未把 ZCode / OpenBot 截图复制进 `docs/evidence/`（未找到现成截图文件且未联网抓取），
  作为未验证项记在 §7；实现以 `PagePanels.axaml` 既有对标口径 + 本仓实际渲染截图为准。

落地后的统一视觉语言（全部收进 `Themes/PagePanels.axaml`，四页只做组合）：

| 基元 | 类 / 控件 | 作用 |
|---|---|---|
| 页面底 | `ctl:PageBackdrop`（新，`Controls/PageBackdrop.cs`） | 按 `workersUiTheme` 铺「纯色底 + 壁纸 + 洗色」三层；壁纸层命名 `PageWallpaperLayer`，并在尺寸变化时更新主区壁纸 cover 摆位 |
| 玻璃内容面 | `ctl:BackdropGlass.glassLayer` + `Border.glassTint` + `Border.glassBody` | 复用 BackdropGlass（子矩形重画 + BlurEffect 门控）+ `CoaxGlassTint = Alpha(Panel, chromeOpacity)` 覆盖；每页仅 1 层，四页互斥同屏最多 1 层 |
| 页头 | `TextBlock.pageTitle` / `Border.pageCount` / `TextBlock.pageSub` | 标题 + 计数徽标 + 副标题；主行动（`Button.tool.primary`）与 iconBtn 留在右侧 |
| 列表 | `Border.listGroup` / `Border.listRow` / `Border.rowIcon` / `Button.rowButton` | 圆角分组容器、行 hover（`CoaxGlassRowHover`）/ selected（`CoaxGlassRowSelected`）/ 行内 ⋯ 默认隐藏、hover 或 `:focus-visible` 浮出 |
| 徽章 | `Button.statusPill` / `Border.statusChip`（running / blocked / review / done / ok / err） | 半透明底（`CoaxGlassOk/Err/Accent/Neutral`），明暗主题共用 |
| 空 / 加载 / 错误 | `Border.emptyBox` + `emptyIcon` + `emptyTitle` + `emptyHint`；`Border.loadingBox` + `skeletonBar`；`Border.errorBanner` | 错误条改用新增的 `CoaxDanger` / `CoaxDanger16`（此前页面引用了不存在的色板键，DynamicResource 静默失配） |
| 编辑器 | `Border.fieldCard` / `Border.inlineEditor` | 玻璃上的半透明卡片（`CoaxGlassTint` + `CoaxGlassEdge`） |
| 焦点 | `:focus-visible` 描边走 `CoaxFocusVisibleBrush`（tool / iconBtn / rowIconBtn / rowAction / statusPill / rowButton / filterBox） | 与既有 `Button.iconBtn` 口径一致 |

## 2. 实现落点

| 文件 | 改动 |
|---|---|
| `desktop/Coax.Desktop/Controls/PageBackdrop.cs`（新增） | 页面底三层（底 / 壁纸 / 洗色），订阅 `ShellTheme` 的 Workers* 属性；尺寸变化调用 `UpdateMainWallpaperGeometry`（四页打开时右栏列宽为 0，接管主区 cover 摆位） |
| `desktop/Coax.Desktop/Themes/PagePanels.axaml` | 扩展上述基元；列表行 / 徽章 / 筛选 / 按钮全部改真半透明玻璃令牌；行内动作 hover 浮出；焦点环；`glassBody` / `glassScroll` / `searchField` 收敛内边距与字号字面量；亮色对照修复：主按钮内 `TextBlock` / `CoaxIcon` 显式取 `CoaxAccentFg`（全局 `TextBlock` 样式会把文字拉回 `CoaxFg`）、`CheckBox` 前景取 `CoaxFg`、`TextBox.field.PlaceholderForeground` 取 `CoaxMuted`（模板子元素是 TemplateBinding 本地值，不能靠改 `TextBlock#PART_Placeholder`） |
| `desktop/Coax.Desktop/Views/TodoPageView.axaml` | 去掉根 `Background="{DynamicResource CoaxBg}"`；接入 `PageBackdrop` + 玻璃内容面；字号字面量清零；空态换基元；Done 组头改 `sectionToggle` |
| `desktop/Coax.Desktop/Views/AutomationPageView.axaml` | 同上；新增副标题；空态换基元 |
| `desktop/Coax.Desktop/Views/NotificationChannelsPageView.axaml` | 同上；新增副标题；空态换基元 |
| `desktop/Coax.Desktop/Views/MailPageView.axaml` | 去掉根 CoaxBg；删除页内 `mailRow` / `listRow.selected` 局部样式（合并进 PagePanels 的 `Button.rowButton` / `Border.listRow.selected`）；整页滚动内容放进玻璃内容面；消息列表新增 `IsLoadingMessages` 骨架加载态 |
| `desktop/Coax.Desktop/Themes/Scoped.Automation.axaml` / `Scoped.Todo.axaml` | 四页已不再引用这两份文件（此前即未在四页的 StyleInclude 里，仅保留在仓库给其它面板使用） |
| `desktop/Coax.Desktop/Views/MainWindow.axaml.cs` | `ApplyWorkersResources` 除 DetailsFrame 外，把同一份工作区主题（各自克隆，Avalonia ResourceDictionary 单宿主）挂到 `TodoPageHost` / `AutomationPageHost` / `NotificationChannelsPageHost` / `MailPageHost`，四页的 `Coax*` 令牌整体走 `workersUiTheme` |
| `desktop/Coax.Desktop/Services/CoaxPalette.cs` | 新增 `CoaxDanger` / `CoaxDanger16`（补齐缺失键）+ `CoaxGlassTint` / `CoaxGlassRow` / `CoaxGlassRowHover` / `CoaxGlassRowSelected` / `CoaxGlassLine` / `CoaxGlassEdge` / `CoaxGlassOk` / `CoaxGlassErr` / `CoaxGlassAccent` / `CoaxGlassNeutral`（全部 Alpha 半透明，不按底预混） |
| `desktop/Coax.Desktop/Views/MainWindow.MainPanelProbe.cs` | 探针报告追加 `[MPx/glass]`：打印四页玻璃的 `ArtOpacity` / `BlurRadius` / `FrostProbe`，作为壁纸 / 模糊生效旁证 |

`Scoped.Automation.axaml` / `Scoped.Todo.axaml` 本身未删除（其中包含其它面板仍在用的 `statusPill` 运行态样式），
四页不再引用它们，不再形成「页内局部 + 共享 + scoped」三套并行口径。

## 3. 构建与探针

- `pwsh -NoProfile -File build.ps1 -Dev -Fast` → 0 warning / 0 error，退出码 0。
- `pwsh -NoProfile -File scripts/agent/probe.ps1 shot mainpanel -Full` 六组配置均 16/16 断言通过、`err.txt` 0 字节：

| 配置 | 隔离 home 的 `agents.json` | 产物目录 |
|---|---|---|
| 暗色无壁纸（默认） | 空 home | `artifacts/probe/page-surfaces/`（最终全量一轮 17/17，含 `90-mainpanel-{todo,automation,channels,mail}.png/.tree.txt`；玻璃 `frost=off:no-master`、`artOpacity=0`，无离屏模糊） |
| 亮色无壁纸 | `uiTheme=coax-light, workersUiTheme=coax-light` | `artifacts/evidence/page-surfaces-light/`（亮色修复后复拍 16/16 通过；亮色自动化页为空态实拍） |
| 暗色有壁纸 | 外部包 `probe-main`（带 640×360 渐变图），`imageWeight=0.75, chromeOpacity=0.55, chromeBlur=16` | `artifacts/evidence/page-surfaces-wp/` |
| 壁纸低参数对照 | 同上包，`imageWeight=0.25, chromeOpacity=0.10, chromeBlur=0` | `artifacts/evidence/page-surfaces-wp-low/` |
| `chromeOpacity=0` 对照 | 同上包，`imageWeight=0.75, chromeOpacity=0.0, chromeBlur=16` | `artifacts/evidence/page-surfaces-wp-opacity0/` |
| `workersUiTheme` 切换 | `uiTheme=probe-main`（暗）+ `workersUiTheme=probe-work`（浅色包，带不同壁纸） | `artifacts/evidence/page-surfaces-wp-workers/` |

四页均拍摄列表态；邮箱页截图含展开的账户编辑器（MP12 断言 `editor=True`），TODO / 自动化 / 渠道页为列表态；
窄窗 1024 / 980 截图在 `90-mainpanel-narrow-*.png`，断言不横向溢出。选中行 / 键盘焦点态、其余页的展开编辑器
未单独截图（§7 未验证）。

## 4. 背景与设置联动（实测）

### 4.1 壁纸层与玻璃参数（探针 `[MPx/glass]` 原样输出）

有壁纸（`page-surfaces-wp`，最终构建）：

```
[MP1/glass] host=TodoPageHost artOpacity=0.75 blur=16 frost=art u0=0.22,v0=0.134 r=0.56x0.848 blur=16 wash=yes alpha=0.75
[MP2/glass] host=AutomationPageHost artOpacity=0.75 blur=16 frost=art u0=0.22,v0=0.131 r=0.56x0.851 blur=16 wash=yes alpha=0.75
[MP12/glass] host=MailPageHost artOpacity=0.75 blur=16 frost=art u0=0.22,v0=0.131 r=0.56x0.851 blur=16 wash=yes alpha=0.75
[MP13/glass] host=NotificationChannelsPageHost artOpacity=0.75 blur=16 frost=art u0=0.22,v0=0.131 r=0.56x0.851 blur=16 wash=yes alpha=0.75
```

低参数对照（`page-surfaces-wp-low`）：四页均变为 `artOpacity=0.25 blur=0 ... blur=0 wash=yes alpha=0.25`。
布局树旁证（`90-mainpanel-todo.tree.txt`）：
- 无壁纸：`Border#PageWallpaperLayer [0,0 1160x900] op=0`；`BackdropGlass.glassLayer [0,0 896x763]`。
- 有壁纸：`Border#PageWallpaperLayer [0,0 1160x900] op=0.75`；低参数：`op=0.25`。

### 4.2 同位置像素采样（`90-mainpanel-todo.png`，1440×900，取样点按比例）

| 配置 | 页面底 (0.22,0.60) | 玻璃内容面 (0.55,0.50) | 行区 (0.55,0.26) | 页头底 (0.40,0.05) |
|---|---|---|---|---|
| 暗色无壁纸 | 27,29,34 | 30,32,37 | 37,39,44 | 27,29,34 |
| 暗色有壁纸（weight .75 / opacity .55 / blur 16） | 107,60,90 | 58,50,73 | 69,54,77 | 126,58,88 |
| 同壁纸 `chromeOpacity=0`（其余不变） | 107,60,90 | 97,71,110 | 113,73,108 | 126,58,88 |
| 低参数（weight .25 / opacity .10 / blur 0） | 59,41,53 | 49,42,55 | 59,49,59 | 63,39,52 |
| `workersUiTheme=probe-work`（浅色包 + 黄绿壁纸） | 203,205,154 | 195,200,175 | 193,197,171 | 211,207,149 |
| 亮色无壁纸（内置 Light） | 255,255,255 | 248,248,248 | 240,240,240 | 255,255,255 |

结论：
- `imageWeight`：0.75 → 0.25 页面底由 107,60,90 降到 59,41,53；布局树 `PageWallpaperLayer op` 同步 0.75→0.25。
- `chromeOpacity`：仅把 0.55 改 0，玻璃中心由 58,50,73 变 97,71,110（壁纸透出更多），页面底不变。
- `chromeBlur`：16 → 0 时 `FrostProbe` 的 `blur=16` → `blur=0`（无模糊离屏层）。
- `workersUiTheme`：主主题保持暗色 `probe-main` 时把 workers 包换成浅色 `probe-work`，四页的页面底 / 玻璃 / 页头
  全部变浅（203,205,154 / 195,200,175 / 211,207,149），左栏仍是暗色主题 —— 说明四页吃的是工作区主题（与右栏
  同一支 `workersUiTheme`），对话页与左栏吃窗口主题（`uiTheme`）。差异口径：右栏是第二主题的独立视口，四页
  打开时右栏列宽为 0，四页的 `PageBackdrop` 接管主区壁纸 cover 摆位；二者颜色与壁纸来源一致、视口几何各自按
  自身尺寸计算。
- 无壁纸外观：暗色页面底 27,29,34 = `#1b1d22` 与改前 CoaxBg 纯色一致；玻璃内容面 30,32,37 比页面底略亮
  （chromeOpacity 0.55 的 panel 覆盖），改前列表容器背景是 `CoaxFg03`；二者都保持低对比层级，允许差异为
  「内容面由预混实色改为半透明 chrome 覆盖 + 1px 玻璃边」。亮色页面底 255,255,255 与内置 Light 一致。

## 5. 对比度（WCAG）

采样底：暗色玻璃 30,32,37 / 暗色页底 27,29,34 / 亮色玻璃 248,248,248 / 亮色页底 255,255,255 /
有壁纸暗色玻璃 58,50,73 / workers 浅色包玻璃 195,200,175。字体色取主题令牌。

| 组合 | 对比度 | 判据 |
|---|---|---|
| Dark 正文 `#d4d7dd` / 玻璃 | 11.3:1 | AA 正文 ≥4.5 通过 |
| Dark 次要 `#9aa1ad` / 玻璃 | 6.27:1 | 通过 |
| Dark 次要正文 `CoaxMutedBody` / 玻璃 | 7.23:1 | 通过 |
| Dark Ok / Err 徽章文字 / 玻璃 | 6.42 / 4.86 | 通过 |
| Light 主按钮白字 `CoaxAccentFg` / accent `#005fb8` | 6.31:1 | 通过（修复前主按钮内 `TextBlock` 被全局样式拉回 `CoaxFg`，深字压蓝底） |
| Light 复选框文字 `CoaxFg` / 玻璃 | 14.88:1 | 通过（修复前 Semi 默认浅色字，白字压浅底） |
| Light 输入占位符 `CoaxMuted` / 输入底 `CoaxPanelAlt` | 4.92:1 | 通过（修复前占位符为近白字） |
| Light 正文 `#1f2328` / 玻璃 | 14.88:1 | 通过 |
| Light 次要 `#5d6673` / 玻璃 | 5.47:1 | 通过 |
| Light Ok / Err / AccentFg-on-Accent | 4.78 / 5.04 / 6.31 | 通过 |
| 有壁纸 Dark 正文 / 玻璃（58,50,73） | 8.41:1 | 通过 |
| 有壁纸 Dark 次要 / 玻璃 | 4.66:1 | 通过（贴线） |
| 有壁纸 workers 浅色包正文 / 玻璃 | 9.06:1 | 通过 |
| 有壁纸 workers 浅色包次要 / 玻璃 | 3.39:1 | **未达 4.5**：外部主题包自带 muted `#5c6672` 叠在高亮壁纸上，属包色 + 用户壁纸组合；内置 Light / Dark 不受影响 |

分隔线 / 玻璃边为装饰性 1px 线（Line 对比约 1.37:1），不承担信息承载；交互控件边界由焦点环（Accent）与
hover 底提供可辨识状态。

硬编码色值：四份页面 axaml 与 `PagePanels.axaml` 的 hex 颜色计数均为 **0**（`#[0-9a-fA-F]{3,8}` 匹配 0 处）。
字号字面量已清零；结构性的抽屉 / 工具浮层 Padding 保留原值（非列表/页头口径）。

## 6. 性能

- 新增玻璃层：每页 1 个 `BackdropGlass.glassLayer`（共 4 个实例，互斥路由下同屏最多 1 个可见）。
  门控沿用既有逻辑：不可见 / `BlurRadius<=0` / 无壁纸（`ArtOpacity<=0` 或 Image/MasterBrush 为空）时
  `Clear()` 且不挂 `BlurEffect`，无壁纸时无离屏 RT。
- 有壁纸时每页可见玻璃 1 个 `BlurEffect`（半径 = `chromeBlur`，默认 16），离线 RT 与既有
  ComposerGlass / ChangesGlass 同口径。
- **未验证**：本轮未做改前 / 改后 RenderDoc 抓帧（首帧 draw call、离屏 RT 数）与滚动帧耗同场景对比；
  只给出上述层数与门控口径，数值对比记入 §7。

## 7. 未验证项

- 改前 / 改后有壁纸首帧 draw call、离屏 RT 数、滚动帧耗的实测数值对比（未跑 RenderDoc / PerfProbe）。
- 四页 × 暗/亮 × 有/无壁纸 × 空/加载/错误态的完整截图矩阵：本轮覆盖了暗/亮/壁纸/低参数/workers 列表态、
  邮箱展开编辑器、亮色自动化空态；错误态无 mock 数据未截图；加载态仅邮箱有绑定；TODO / 渠道的展开编辑器与
  其余空态未逐组合截图。
- 交互三态（行 hover、selected、键盘 `:focus-visible`）只验证了样式已编译进产物与静态截图，未用低层鼠标 /
  键盘自动化做真实 hover / 选中 / Tab 走查。
- 1000 / 500 行密度下滚动与选中稳定性未测试。
- 加载态仅邮箱消息列表有 `IsLoadingMessages` 绑定并新增骨架；其余三页 VM 无加载标志，未呈现加载态。
- ZCode / OpenBot 参考截图未落盘到 `docs/evidence/`。
- 窄窗 1024 / 980 截图已由探针生成并断言不溢出，但未逐页目视复核。

## 8. 顺带发现

- `CoaxDanger` / `CoaxDanger16` 原先被 `PagePanels.axaml` 与 `TodoPageView.axaml` 引用但色板未定义，
  DynamicResource 静默失效（错误条无底色、文字不变红）；本轮已在 `CoaxPalette` 补齐。
