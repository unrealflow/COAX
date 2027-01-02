# 内置 Light 主题（coax-light）桌面端可读性与过亮问题审计（TODO，2027-01-02）

> 状态：**只读审计**，未修改源码；待排期修复。
> 审计范围：`desktop/Coax.Desktop` 的 `BuiltinLight` / `Apply`、`Themes/*.axaml`、视图与样式中的硬编码颜色与 Semi.Avalonia 资源绑定。
> 取证口径：源码静态核对 + WCAG 2.x 对比度计算（sRGB 合成 alpha 后按相对亮度公式计算，保留两位小数）；Semi.Avalonia 对照版本为 NuGet 包 `12.1.0.2` 对应的源码 tag `v12.1.0.2`（commit `b9b91a6`）。
> 未运行真实宿主 / 探针截图，未验证项见文末。

## 0. 结论摘要

内置 Light 主题当前有两个互相叠加的根因：

1. **Semi Dark 控件级别名泄漏**：`App.axaml:12` 固定 `RequestedThemeVariant="Dark"`，而 Semi 的 Dark 主题字典用 `StaticResource` 把一批控件级资源键固化成「暗色变体的浅色画刷」。`CoaxPalette.Apply` 只覆盖了顶层 `SemiColor*` 与少量弹层键，没有覆盖这些控件级键，导致亮色底上出现：
   - TextBox 正文约 `#F9F9F9`、占位白色 60%、光标白色、禁用白色 35%（几乎不可见）；
   - ComboBox 占位白色 60%、下拉项 `#F9F9F9`、默认底为白色 12%、边框透明、箭头白色 60%；
   - CheckBox 未选中边框白色 35%、选中底色为 Semi Dark 亮蓝 `#54A9FF`、勾选白字约 2.47:1；
   - Button 默认文字为 Semi Dark 亮蓝 `#54A9FF`（白底 2.47:1）；
   - ListBoxItem 悬停/选中前景 `#F9F9F9`、选中底为 Semi Dark 浅蓝；
   - MenuFlyout / MenuItem 仍是 Semi Dark 的深色底 `#43444A`（亮色下形成深色孤岛）；
   - Slider 轨道为白色 12%、已填充轨道 `#54A9FF`、禁用轨道 `#1C1F23`。
2. **BuiltinLight 令牌本身过亮、层级与描边偏淡**：底色纯白 `#ffffff`，面板 `#f3f3f3`、次要面板 `#ececec`；叠加 `ChromeOpacity=0.55` 与大量「前景混白」派生令牌后，界面层次对比只有 1.05–1.16:1，边框只有 1.17–1.45:1，多个次级文字令牌仅 2.75–3.06:1。

两个已知现象的直接归因：

| 截图现象 | 直接根因 | 当前实际色值 | 对亮色底对比度 |
|---|---|---|---|
| Files 面板 `Filter files (name / rela…)` 几乎不可见 | `Views/FileTreePanel.axaml:25-26` 的 `TextBox.ftFilter` 未设 `PlaceholderForeground`，样式（`Themes/Scoped.Sidebar.axaml:262-269`、`Themes/Scoped.Details.axaml:2334-2341`）也未设；落到 Semi `TextBoxPlaceholderForeground` → Dark 别名 `SemiColorText2` | `#F9F9F9` @ 60% 叠加在 `CoaxFieldBg #EEEEEE` 上 ≈ `#F5F5F5` | **1.06:1**；同框正文 `#F9F9F9` 对 `#EEEEEE` 为 **1.10:1**；光标 `#FFFFFF` 不可见 |
| 输入区 `Model` 标签 / 下拉框文字几乎白底白字 | 下拉框占位：`Views/MainWindow.axaml:1124-1127` 的 `ComboBox.headerSelect` `PlaceholderText="Model"` 未设 `PlaceholderForeground`（`Themes/CoaxControls.axaml:1558-1581` 也未设）；落到 Semi `ComboBoxSelectorPlaceHolderForeground` → Dark 别名 `SemiColorText2`。下拉项则由 `ComboBoxItemForeground` → Dark 别名 `SemiColorText0` 控制 | 占位 `#F9F9F9` @ 60% 叠加在 `CoaxFieldBg #EEEEEE` 上 ≈ `#F5F5F5`；下拉项 `#F9F9F9` 叠加在 `ComboBoxPopupBackground = Panel #F3F3F3` 上 | 占位 **1.06:1**；下拉项 **1.05:1**；下拉悬停底 `#F4F4F4`、选中底 `#DDE4F5` 配 `#F9F9F9` 文字约 **1.21:1** |

说明：输入区旁的 `TextBlock.microLabel` 标签（`Views/MainWindow.axaml:1119`，样式 `Themes/Scoped.Chat.axaml:1600-1608` / `Themes/Scoped.Details.axaml:1894-1902`）走 `CoaxMicroLabel = Muted #5d6673`，对白底 5.81:1、对面板 5.24:1，本身可读；截图里不可读的「Model」对应的是 **ComboBox 内的占位文字**（以及下拉列表项）。如果后续确认截图里的 microLabel 标签也确实发白，则需要另查该处 Scoped 样式是否被运行时覆盖，本审计按源码未复现该标签发白。

---

## 1. 根因一：Semi Dark 控件别名泄漏（系统性）

### 1.1 链路证据

- `desktop/Coax.Desktop/App.axaml:12`：`RequestedThemeVariant="Dark"`；运行时未找到按主题切换 `RequestedThemeVariant` 的代码（全仓仅 `Controls/MarkdownView.cs:196` 订阅 `ActualThemeVariantChanged`）。
- `desktop/Coax.Desktop/App.axaml:110`：`<semi:SemiTheme Locale="zh-CN" />`，Semi 的 Dark 主题资源字典参与解析。
- `desktop/Coax.Desktop/Services/CoaxPalette.cs:735-791`：`Apply` 覆盖了 `SemiColorText0..3`、`SemiColorFill0..2`、`SemiColorBackground0..4`、`SemiColorBorder`、`SemiColorDisabled*`、语义色、`WindowDefault*`、`ComboBoxPopupBackground/BorderBrush`、`ToolTip*` 等，但**未覆盖** Semi 控件字典中的 `TextBox*`、`ComboBoxItem*`、`ComboBoxSelector*`、`CheckBox*`、`ButtonDefault*`、`ListBoxItem*`、`MenuItem*`、`MenuFlyout*`、`Slider*` 等键。
- Semi 12.1.0.2 的 `src/Semi.Avalonia/Themes/Dark/*.axaml` 中这些键都是 `StaticResource` 指向 Dark 调色板画刷（解析时固化，不随 `Application.Resources` 后写同名 `SemiColor*` 变化）。Dark 调色板关键值（`src/Semi.Avalonia/Tokens/Palette/Dark.axaml`）：
  - `SemiColorText0 = #F9F9F9`（不透明近白）
  - `SemiColorText2 = #F9F9F9` @ 60%（`Opacity=0.6`）
  - `SemiColorText3 = #F9F9F9` @ 35%
  - `SemiColorDisabledText = #F9F9F9` @ 35%
  - `SemiColorPrimary = #54A9FF`（浅天蓝）
  - `SemiColorFill0 = #FFFFFF` @ 12%
  - `SemiColorBackground3 = #43444A`
  - `SemiColorWhite = #FFFFFF`

### 1.2 受影响的 Semi 键与亮色表现

| Semi Dark 键 | Dark 别名实际值 | 亮色表现 / 对比度 | 涉及 COAX 控件 |
|---|---|---|---|
| `TextBoxForeground` | `SemiColorText0` `#F9F9F9` | 白底 **1.05:1**；FieldBg `#EEEEEE` 上 **1.10:1** | 未显式设 Foreground 的 TextBox |
| `TextBoxPlaceholderForeground` | `SemiColorText2` `#F9F9F9`@60% | FieldBg 上 ≈`#F5F5F5`，**1.06:1** | 所有未设 `PlaceholderForeground` 的 TextBox |
| `TextBoxTextCaretBrush` | `SemiColorWhite` `#FFFFFF` | 白底 **1.00:1**（光标不可见） | 全部 Semi TextBox（含 composer） |
| `TextBoxDisabledForeground` | `SemiColorDisabledText` `#F9F9F9`@35% | 白底合成 ≈`#FDFDFD`，**1.02:1**；再叠全局 `Opacity=0.42`（`App.axaml:123-125`）更不可见 | 禁用输入框 |
| `TextBoxInnerForeground` / `ComboBoxIconDefaultForeground` | `SemiColorText2` `#F9F9F9`@60% | 白底 **1.06:1** | 未隐藏模板箭头的 ComboBox 箭头、InnerContent |
| `ComboBoxSelectorPlaceHolderForeground` | `SemiColorText2` `#F9F9F9`@60% | FieldBg 上 **1.06:1** | 所有 ComboBox 占位（含 `Model` / `Effort`） |
| `ComboBoxItemForeground` / `*Pointerover*` / `*Selected*` / `*Pressed*` / `*Focus*` | `SemiColorText0` `#F9F9F9` | Popup 底 `Panel #F3F3F3` 上 **1.05:1** | 全部 ComboBox 下拉项 |
| `ComboBoxSelectorBackground` / `ComboBoxSelectorBorderBrush` | `SemiColorFill0`（白 12%）/ `Transparent` | 白底上几乎无底无边 | 无类/`ComboBox.field`/`ComboBox.pick` 等未自设底边的下拉 |
| `ComboBoxItemPointeroverBackground` / `SelectedBackground` | Semi Dark `SemiColorFill0` / `SemiColorPrimaryLight` | 悬停底变白；选中底 ≈`#DDE4F5`，配 `#F9F9F9` 字 **1.21:1** | ComboBox 下拉项状态 |
| `CheckBoxForeground` | `SemiColorText0` `#F9F9F9` | 白底 **1.05:1**；仅 PagePanels 作用域覆盖了文字，`popCheck`/`elicCheck` 仅设 CheckBox 自身 Foreground | CheckBox 文案 |
| `CheckBoxDefaultBorderBrush` | `SemiColorText3` `#F9F9F9`@35% | 白底合成 ≈`#FDFDFD`，**1.02:1**（未选中方框几乎不可见） | 全部 CheckBox 方框 |
| `CheckBoxCheckedDefaultBackground/BorderBrush` | Semi Dark `SemiColorPrimary` `#54A9FF` | 白底 **2.47:1**（白勾对 `#54A9FF` 同约 2.47:1，低于非文本 3:1） | 全部勾选态 CheckBox |
| `CheckBoxDisabledForeground` | `SemiColorDisabledText` `#F9F9F9`@35% | 白底 **1.02:1** | 禁用 CheckBox |
| `ButtonDefaultPrimaryForeground` | Semi Dark `SemiColorPrimary` `#54A9FF` | 白底 **2.47:1**，面板 `#F3F3F3` 上 **2.23:1** | 未显式设 Foreground 的 Button（SemiCompat 仅设 `:pointerover` 为 `CoaxFg`） |
| `ListBoxItemPointerover/Selected/Pressed/Focus*Foreground` | `SemiColorText0` `#F9F9F9` | 亮底 **≈1.05:1** | 悬停/选中的 ListBoxItem（`QuickOpen`、`filterBox` 等） |
| `ListBoxItemSelectedBackground` / `PointeroverBackground` | Semi Dark `SemiColorPrimaryLight` / `SemiColorFill0` | 选中浅蓝底 + 近白字 **≈1.2:1**；悬停白 12% 叠加几乎无变化 | 同上 |
| `MenuItemForeground` / 状态前景 | `SemiColorText0` `#F9F9F9` | 配深色菜单底可读（9.22:1），但菜单整体仍为 Dark 表面 | 全部右键菜单 / MenuFlyout |
| `MenuFlyoutBackground` / `MenuItemSeparatorBackground` 等 | `#43444A` / Semi Dark border | 亮色主题中出现深色 `#43444A` 菜单岛；若后续只把背景改浅而不覆盖前景，会立即变成近白字压浅底 | 同上 |
| `SliderTrackBackground` / `SliderTrackForeground` | 白 12% / `#54A9FF` | 白底轨道 **≈1.0:1**；已填充轨道 **2.47:1** | 设置页 9 个 Slider（`MainWindow.axaml:3268/3301/3307/3321/3327/3333/3369/3376/3414`） |
| `SliderTickForeground` / `SliderTrackDisabledBackground` / `SliderTrackDisabledForeground` | 固定 `#41464C` / `#1C1F23` / `#41464C` | 禁用轨道为深色块，与亮色体系不符 | 同上 |

### 1.3 修复方向（本根因）

1. 在 `CoaxPalette.Apply` 里显式覆盖 Semi 控件级资源键（动态资源查找到 Application.Resources 优先于 Semi 主题字典；与现有 `ComboBoxPopupBackground` / `ToolTipBackground` 覆盖同一机制）：
   - `TextBoxForeground = Text`
   - `TextBoxPlaceholderForeground = Placeholder`（新增亮色占位令牌，建议 `#5C6775`）
   - `TextBoxTextCaretBrush = Text`（或 `Accent`）
   - `TextBoxDisabledForeground = Disabled`（建议 `#76818F`）
   - `TextBoxInnerForeground = Muted`
   - `ComboBoxSelectorPlaceHolderForeground = Placeholder`
   - `ComboBoxItemForeground / Pointerover / Focus / Pressed / Selected = Text`
   - `ComboBoxItemPointeroverBackground = RowHoverBg`，`ComboBoxItemSelectedBackground = Accent14`，`ComboBoxItemSelectedPointeroverBackground = Accent20`
   - `ComboBoxIconDefaultForeground = Muted`，`ComboBoxSelectorBackground = Card`，`ComboBoxSelectorBorderBrush = LineStrong`
   - `CheckBoxForeground = Text`，`CheckBoxDefaultBorderBrush = LineStrong`，`CheckBoxCheckedDefaultBackground/BorderBrush = Accent`，`CheckBoxGlyphFill = AccentFg`，`CheckBoxDisabledForeground = Disabled`
   - `ButtonDefaultPrimaryForeground = Text`（同时建议在 `SemiCompat.axaml` 增加全局 `Style Selector="Button"` `Foreground=CoaxFg` 兜底）
   - `ListBoxItemPointerover/Focus/Pressed/SelectedForeground = Text`，悬停/选中背景走 `RowHoverBg` / `Accent14`
   - `MenuItemForeground` 及各状态前景 = `Text`；`MenuFlyoutBackground = Card`，`MenuFlyoutBorderBrush = Line`，`MenuItemPointeroverBackground = RowHoverBg`，`MenuItemSeparatorBackground = Line`，手势/箭头前景 = `Muted`
   - `SliderTrackBackground = Over(Text, 0.12, bg)`，`SliderTrackForeground = Accent`，`SliderThumbBackground = Card`，`SliderThumbBorderBrush = Accent`，`SliderTickForeground = Muted`，`SliderTrackDisabled*` 由 `Disabled` / `DisabledFill` 派生
2. 建议同时在主题切换时把 `Application.RequestedThemeVariant` 设为 `Dark ? Dark : Light`，避免任何遗漏键回落到 Semi Dark 近白别名；但 Semi Light 的颜色也不等于 COAX 色板，仍应保留第 1 步的显式覆盖。
3. 把 `TextBox`/`ComboBox`/`CheckBox`/`Button`/`ListBoxItem`/`MenuItem` 的兜底规则从页面级（`PagePanels.axaml` 只被四个顶层页 include）移到全局 `SemiCompat.axaml` 或 `CoaxControls.axaml`，避免落到未覆盖作用域。

---

## 2. 问题清单（按严重度）

### P0 — 几乎不可读 / 无法操作

| 编号 | 现象 | 位置（文件:行号） | 当前色值 | 对亮色底对比度估算 | 建议修复方向 |
|---|---|---|---|---|---|
| P0-1 | Files 面板筛选框占位、输入正文、光标不可见（已知现象 1）；边框因引用未定义键 `CoaxCardLine` 也缺失 | `Views/FileTreePanel.axaml:25-26`；`Themes/Scoped.Sidebar.axaml:262-269`；`Themes/Scoped.Details.axaml:2334-2341`；`Themes/CoaxControls.axaml:836-842`；`CoaxPalette.cs:739-791` | 占位 `#F9F9F9`@60% over `CoaxFieldBg #EEEEEE` ≈ `#F5F5F5`；正文 `#F9F9F9`；光标 `#FFFFFF` | 占位 **1.06:1**；正文 **1.10:1**；光标不可见 | 覆盖 `TextBoxPlaceholderForeground`/`TextBoxForeground`/`TextBoxTextCaretBrush`；给 `.ftFilter` 补 `Foreground=CoaxFg`、`PlaceholderForeground=CoaxPlaceholder`、`CaretBrush=CoaxFg`；把 `CoaxCardLine` 换为已定义的 `Line`/`LineStrong` |
| P0-2 | 输入区 `Model` / `Effort` 等 ComboBox 占位不可见（已知现象 2）；下拉列表项 `#F9F9F9` 压浅底，悬停/选中态同样近白；默认箭头白色 60%、默认底边透明 | 视图：`Views/MainWindow.axaml:1124-1127`、`1136-1139`、`333`；样式：`Themes/CoaxControls.axaml:1558-1581`、`647-658`、`Themes/PagePanels.axaml:400-403`、`Themes/Scoped.Details.axaml:633-645`、`Views/VpnPanel.axaml:118-120`；无类下拉：`MainWindow.axaml:2704`、`3593`、`3598`、`AutomationToolsPanel.axaml:82`、`SourceControlPanel.axaml:155`；根因：`App.axaml:12` + `CoaxPalette.cs:739-791` | 占位 `#F9F9F9`@60% over `#EEEEEE` ≈ `#F5F5F5`；项 `#F9F9F9` over `Panel #F3F3F3`；选中底 ≈`#DDE4F5`；箭头 `#F9F9F9`@60% | 占位 **1.06:1**；下拉项 **1.05:1**；选中项 **1.21:1**；箭头 **1.06:1** | 覆盖 `ComboBoxSelectorPlaceHolderForeground`、`ComboBoxItem*Foreground`、`ComboBoxIconDefaultForeground`、`ComboBoxSelectorBackground/BorderBrush`、`ComboBoxItem*Background`；给 `.field`/`.pick`/裸 ComboBox 补 `Foreground`、`PlaceholderForeground`、`Background`、`BorderBrush` 与箭头样式；`headerSelect` 补 `PlaceholderForeground` |
| P0-3 | 全局/作用域内多个 TextBox 正文与占位近白：① MainWindow `.field` 输入（侧栏筛选、工作流脚本名/路径、命令面板、设置筛选、会话搜索）占位不可见；② composer / navSearch / popInput 的占位样式改的是模板子元素，已被证明对 `TemplateBinding PlaceholderForeground` 无效；③ 无类/无前景 TextBox（工作流脚本编辑框、ftEditBox、queuedEdit、wfRunInput、scmCommit、terminalInput、VpnPanel.url 占位、quickInput 占位、elicInput 占位） | 全局 `.field`：`Themes/CoaxControls.axaml:836-842`（缺 `PlaceholderForeground`；仅 `PagePanels.axaml:391-399` 在四个顶层页补了）；占位模板子元素规则：`Themes/Scoped.Chat.axaml:640-647`、`Themes/Scoped.Details.axaml:814-817`、`Themes/Scoped.Details.axaml:1071`、`Themes/CoaxControls.axaml:690-692`（反证注释 `PagePanels.axaml:383-384`）；其他类：`Scoped.Sidebar.axaml:209-218`、`321-345`，`MainWindowStyles.axaml:110-114`，`Scoped.Chat.axaml:1696-1703`，`Scoped.Workflow.axaml:39-47`，`Scoped.Details.axaml:2216-2222`，`Views/MainWindow.axaml:2667-2673`，`Views/VpnPanel.axaml:107-112/167-184`，`Views/QuickOpenView.axaml:18-25/49`，`Scoped.Chat.axaml:1499-1510`，`Scoped.AgentRun.axaml:750-761`，`Themes/Scoped.Details.axaml:1718+`，`App.axaml:1020-1022` | 正文 `TextBoxForeground` `#F9F9F9`；占位 `#F9F9F9`@60%；`quickInput` / 全局 `.field` 的正文虽为 `CoaxFg`，但占位仍为 Semi Dark 白色 60% | 正文 **1.05–1.10:1**；占位 **1.05–1.07:1** | ① 在 `Apply` 覆盖 `TextBoxForeground` / `TextBoxPlaceholderForeground` 全局止血；② 给所有 TextBox 类补 `PlaceholderForeground=CoaxPlaceholder`（属性设在 TextBox 本身，模板子元素规则删掉）；③ 给未设前景的类补 `Foreground=CoaxFg`；④ 补 `CaretBrush` |
| P0-4 | 所有 Semi TextBox 光标为白色，亮色输入框里不可见 | `App.axaml:110`；Semi `Themes/Dark/TextBox.axaml`（`TextBoxTextCaretBrush = SemiColorWhite`）；`CoaxPalette.cs:739-791` 未覆盖 | `#FFFFFF` | 白底 **1.00:1** | `Apply` 中 `B("TextBoxTextCaretBrush", Text)`（或 Accent），并在 `SemiCompat` 全局 `TextBox` 设 `CaretBrush=CoaxFg` |
| P0-5 | 所有 CheckBox 未选中边框几乎不可见；选中态使用 Semi Dark 亮蓝 `#54A9FF` + 白勾（2.47:1）；`popCheck`/`elicCheck` 可能仍有文案暗色残留 | `PagePanels.axaml:385-390`（仅覆盖 CheckBox 与 ContentPresenter 前景）；`CoaxControls.axaml:694-716`（`popCheck` 未设 ContentPresenter 前景/方框）；`Scoped.Chat.axaml:1511-1516`、`Scoped.AgentRun.axaml:762-767`、`Scoped.Details.axaml:1730`；`MainWindow.axaml:3051-3210`；Semi `Themes/Dark/CheckBox.axaml`；`CoaxPalette.cs:739-791` 未覆盖 `CheckBox*` | 边框 `#F9F9F9`@35% → 合成 ≈`#FDFDFD`；选中底 `#54A9FF`；勾 `#FFFFFF` | 边框 **1.02:1**；选中底对白底 **2.47:1**；白勾对蓝底 **2.47:1** | 覆盖 `CheckBoxDefaultBorderBrush = LineStrong`、`CheckBoxCheckedDefaultBackground/BorderBrush = Accent`、`CheckBoxGlyphFill = AccentFg`、`CheckBoxDisabledForeground = Disabled`；全局补 `CheckBox` + `ContentPresenter#PART_ContentPresenter` 的 `TextElement.Foreground=CoaxFg`（从 PagePanels 上移） |

### P1 — 明显可读性问题或主要层级失效

| 编号 | 现象 | 位置（文件:行号） | 当前色值 | 对亮色底对比度估算 | 建议修复方向 |
|---|---|---|---|---|---|
| P1-1 | 部分直出文本按钮默认浅蓝字：Inspector 底部 Clear / Copy timeline / Open archive | `Views/MainWindow.axaml:1785-1790`；样式 `Themes/Scoped.Inspector.axaml:473-480` 未设 Foreground；`Themes/SemiCompat.axaml:39-52` 仅在 `:pointerover` 设 `CoaxFg`；Semi Dark `ButtonDefaultPrimaryForeground = SemiColorPrimary` | `#54A9FF` | 白底 **2.47:1**；面板 `#F3F3F3` 上 **2.23:1** | `Apply` 覆盖 `ButtonDefaultPrimaryForeground = Text`；`SemiCompat` 补全局 `Button { Foreground=CoaxFg }`；`insFooterBtn` 显式 `Foreground=CoaxFg`；顺带扫描其余直接 `Content` 且样式缺 Foreground 的按钮 |
| P1-2 | 次级文字令牌过淡：工具文本截断行、Markdown H6、tool 预览文本、变更阻塞文案、面包屑分隔符、右侧节头按钮等只有 2.75–3.06:1 | 定义：`CoaxPalette.cs:491-497`（`CoaxMuted65 = Over(Muted,0.65,bg)`、`CoaxMuted70 = Over(Muted,0.70,bg)`）；使用：`Themes/CoaxControls.axaml:298-301`、`1055-1060`；`Themes/Scoped.Chat.axaml:361-368`、`523-527`；`Themes/Scoped.Details.axaml:336-343`、`2328-2333`、`818-828`；`Themes/Scoped.AgentRun.axaml:309-316` | `CoaxMuted65 = #969CA4`；`CoaxMuted70 = #8E949D`；`CoaxMuted45 = #B6BAC0` | 白底：Muted65 **2.77:1**、面板 **2.49:1**、PanelAlt **2.34:1**；Muted70 白底 **3.06:1**、面板 **2.75:1**；Muted45 白底 **1.95:1** | 亮色下不要用「Muted 混白」压淡：`CoaxMuted65/70` 改为 `Mix(Muted, Text, 0.10~0.18)` 或直接 `CoaxMuted`/`CoaxMutedBody`；`CoaxMuted45` 仅保留装饰用途；把这几个文本选择器改到 `CoaxMuted` 或 `CoaxMutedBody` |
| P1-3 | 整体纯白底过亮、表面层级几乎拉不开；卡片/输入/输入壳/助理气泡在纯白底上几乎融在一起 | `CoaxPalette.cs:99-108`（`Background #ffffff`、`Panel #f3f3f3`、`PanelAlt #ececec`）；派生：`CoaxPalette.cs:434-435,444,449,468,660,857,862`；`CoaxPalette.cs:410-417`（用户/助手气泡）；`CoaxComposerBg/Edge` 见 `444-447` | 表面：Bg `#FFFFFF`、Panel `#F3F3F3`、PanelAlt `#ECECEC`；派生：ComposerBg `#F5F5F5`、FieldBg `#EEEEEE`、NavBg/HeaderBg `#F8F8F8`、MenuBg `#FFFFFF`、CardBg `#EBF2F9`、AgentBg `#F6F8FA`、UserBg `#B8D2EB` | 对白底：Panel **1.11:1**、ComposerBg **1.09:1**、FieldBg **1.16:1**、NavBg/HeaderBg **1.06:1**、CardBg **1.13:1**、AgentBg 与白底近同色（字仍可读但卡片不可辨）；`Muted` 在 UserBg 上 **3.72:1** | 采用第 4 节的分层色板（底色 `#F2F4F7`、面板 `#E8ECF2`、次要面板 `#DFE4EC`、卡片/输入底 `#FFFFFF`）；亮色下建议 `ChromeOpacity` 提高到 0.85–1.0 或直接使用 Panel；UserBg 可略降为 accent 20% 或用户气泡内次级字改用 `CoaxMutedBody` |
| P1-4 | 按钮/输入描边与分隔线普遍过淡（1.17–1.45:1），按钮轮廓几乎消失 | 定义：`CoaxPalette.cs:435` `CoaxCardBorder`、`485-486` `Fg16/Fg14`、`506` `PillBorder`、`550-563` 各类 Line 混白、`866` `GlassEdge`；使用：`Themes/CoaxControls.axaml:384`、`399`、`784`、`1962`、`1982`；`Themes/PagePanels.axaml:201`、`216`、`29`、`463`；`Themes/Scoped.Details.axaml:167`、`453`、`674`、`827`、`1510`、`1751`；`Themes/Scoped.AgentRun.axaml:143`、`783`；`Themes/Scoped.Sidebar.axaml:431`；`Themes/Scoped.Workflow.axaml:84`；`CoaxComposerEdge` `CoaxPalette.cs:447` | `Line #D0D7DE`；`CoaxCardBorder #E0E0E1`；`CoaxPillBorder #E6E7E7`；`CoaxChipBorder #D5DBE1`；`CoaxFg14 #E0E0E1`、`CoaxFg16 #DBDCDD`；`CoaxGlassEdge` ≈`#E2E2E3`；`CoaxComposerEdge` 对壳 `#CECFD0`；`CoaxToolBorder #EDEDEE` | 白底：Line **1.45:1**；CardBorder **1.32:1**；PillBorder **1.24:1**；ChipBorder **1.40:1**；Fg14 **1.32:1**、Fg16 **1.37:1**；GlassEdge 对玻璃底 **1.22:1**；ComposerEdge 对壳 **1.43:1**；ToolBorder **1.17:1** | 新增 `LineStrong`（建议 `#96A2B3`，白底 2.59、Bg 2.35、PanelAlt 2.03）给按钮/输入/下拉/复选框描边；常规分隔用 `Line #C2CBD7`（白底 1.64、Bg 1.49）；`optionBtn` / `miniBtn` / `panePick` / `headIconBtn` / 输入框边框改引用 `LineStrong`；阴影可按需减弱但优先级低于描边 |
| P1-5 | 右键菜单 / MenuFlyout 仍为 Semi Dark 深色表面（`#43444A`），在亮色主题中形成深色孤岛；若只改背景不改前景又会变成白底近白字 | 使用：`Views/FileTreePanel.axaml:53-66`、`Views/MainWindow.axaml:202-214`、`275-292`、`418-434`、`491-501`、`4182-4207`、`Views/TodoPageView.axaml:77-101`、`Views/MailPageView.axaml:58-65`、`136-151`、`342-351`、`Views/AutomationPageView.axaml:83-88`、`181-195`、`Views/NotificationChannelsPageView.axaml:150-166`、`Views/SourceControlPanel.axaml:33-100` 等；定义：Semi Dark `Themes/Dark/Menu.axaml`；`CoaxPalette.cs:739-791` 未覆盖 `MenuFlyout*` / `MenuItem*` | 菜单底 `#43444A`；项文字 `#F9F9F9`；分隔线/描边 Semi Dark border | 深底上 **9.22:1**（可读），但亮色主题表面层级不一致；若未来仅覆盖背景为浅色，`#F9F9F9` 字对白底 **1.05:1** | 同时覆盖 `MenuFlyoutBackground = Card`、`MenuFlyoutBorderBrush = Line`、`MenuItemForeground = Text`、各状态前景与背景、`MenuItemSeparatorBackground = Line`、手势文字/箭头 = `Muted` |
| P1-6 | 设置页 Slider 轨道几乎不可见、已填充轨道浅蓝、禁用轨道为深色块 | `Views/MainWindow.axaml:3268`、`3301`、`3307`、`3321`、`3327`、`3333`、`3369`、`3376`、`3414`；Semi Dark `Themes/Dark/Slider.axaml`；`CoaxPalette.cs:739-791` 未覆盖 `Slider*` | 轨道 `#FFFFFF`@12%；已填充 `#54A9FF`；拇指白底 + `#54A9FF` 边；禁用轨道 `#1C1F23` / 轨道 `#41464C` | 轨道对白底≈**1.0:1**（不可见）；已填充对白底 **2.47:1**；拇指边 **2.47:1** | `Apply` 覆盖 `SliderTrackForeground = Accent`、`SliderTrackBackground = Over(Text, 0.12, bg)`、`SliderThumbBackground = Card`、`SliderThumbBorderBrush = Accent`、`SliderTickForeground = Muted`；禁用轨道用 `DisabledFill`/`Disabled` 派生 |

### P2 — 中等：局部主题失效 / 缺失资源 / 次级卡片

| 编号 | 现象 | 位置（文件:行号） | 当前色值 | 对亮色底对比度估算 | 建议修复方向 |
|---|---|---|---|---|---|
| P2-1 | 上下文压缩卡使用深色主题默认橙色；图标前景引用未定义键 `CoaxCompactBrush`；标题对比不足 | `CoaxPalette.cs:192`（`Compact #d18616`）、`390-402`；使用：`Themes/Scoped.Chat.axaml:789-878`（标题 826、图标 817/820）、`Scoped.AgentRun.axaml:473-562`、`Scoped.Details.axaml:1185-1274`；未定义键：Chat `817/820`、AgentRun `501/504`、Details `1213/1216` | `Compact #D18616`；`CompactTitle` = `#AA701A`；`CompactFade` = `#8A5E1D`；`CompactEdge` = 橙 80%；`CompactLine` = 橙 30%；`CompactBrush` 未定义 | 白底：Compact **2.94:1**；Title **4.17:1**（11px 小字不达标）；Fade **5.68:1** | 给 `CoaxPalette` 增加可覆盖的 `Compact` 字段（Light 建议 `#965400`：白底 5.89、Bg 5.35、PanelAlt 4.61），并定义 `CoaxCompactBrush`（或改用 `CoaxCompact`） |
| P2-2 | 文件类型图标颜色为深色主题亮粉彩，亮色下偏淡 | 定义：`CoaxPalette.cs:725-730`；使用：`Themes/Scoped.Sidebar.axaml:220-235`、`Themes/Scoped.Details.axaml:2302-2317` | Code `#D19A5B`、Cfg `#8FBC8F`、Script `#9F80C9`、Doc `#7DA8DF`、Img `#87B98A`、Proj `#C586C0` | 白底：**2.48 / 2.15 / 3.28 / 2.46 / 2.25 / 2.78:1**；PanelAlt 上 **2.10 / 1.82 / 2.78 / 2.08 / 1.90 / 2.36:1** | 内置 Light 单独给一组可读色：Code `#8A4B0F`、Cfg `#2E6B34`、Script `#6B3FA0`、Doc `#205F9E`、Img `#2F7036`、Proj `#8F3F86`（对 PanelAlt 约 4.71–5.78:1） |
| P2-3 | 多个 `DynamicResource` 引用不存在的键，描边/背景静默为空 | `CoaxCardLine`：`Themes/Scoped.Sidebar.axaml:267`、`Themes/Scoped.Details.axaml:2339/2352`、`Themes/CoaxControls.axaml:1788/1870`（`CoaxControls.axaml:1830` 注释已承认未定义）；`CoaxPanelBg`：`CoaxControls.axaml:1787`；`CoaxFg0535`：`Scoped.Chat.axaml:311`、`Scoped.AgentRun.axaml:259`、`Scoped.Details.axaml:286`；`CoaxCompactBrush` 见 P2-1 | 无定义（资源缺省为空/null） | N/A（元素描边/背景丢失，直接削弱可读性） | 在 `Apply` 中补齐键，或把 `CoaxCardLine` 等引用改为既有 `CoaxLine`/`CoaxCardBorder`/`CoaxLineStrong`；删除无效引用并回读产物确认 |
| P2-4 | 禁用态输入/下拉/复选框文字被 Semi Dark 白色 35% + 全局 `Opacity 0.42` 双重压暗，几乎消失 | `App.axaml:123-130`（`TextBox:disabled` 等 `Opacity=0.42`）；Semi Dark `TextBoxDisabledForeground`/`ComboBoxDisabledForeground`/`CheckBoxDisabledForeground` = `#F9F9F9`@35%；`CoaxPalette.cs:758` 只覆盖运行时 `SemiColorDisabledText`，别名不跟随 | 文字 `#F9F9F9`@35%（合成近白）；再乘 0.42 不透明度 | 白底 **1.02:1**（叠加透明度后更低） | 覆盖控件级 `*DisabledForeground = Disabled`（建议 `#76818F`，白底 3.96、Bg 3.59、PanelAlt 3.10）；禁用只使用一层透明度（建议去掉对文字的额外 `Opacity 0.42` 或提升到 `0.6`） |
| P2-5 | 已修复的占位规则若按模板子元素改动会失效：composer / navSearch / popInput 的占位前景仍可能是 Semi 暗色白 60%；即便生效，composer 的 `Opacity=0.7`、navSearch `0.75` 也只有约 2.9–3.2:1 | `Themes/Scoped.Chat.axaml:640-647`；`Themes/Scoped.Details.axaml:814-817`、`1071`；`Themes/CoaxControls.axaml:690-692`；反证：`Themes/PagePanels.axaml:383-384`（模板子元素对 TemplateBinding 无效）；`Scoped.Chat.axaml:647`（0.7）、`Scoped.Details.axaml:816`（0.75） | 预期 `CoaxMuted #5D6673` @ 0.7 叠 `#F5F5F5` ≈ `#9CA1A8`；@0.75 ≈ `#A0A5AB`；若规则不生效则为 `#F9F9F9`@60% ≈ `#F5F5F5` | 生效时 composer **2.91:1**、navSearch **3.20:1**；不生效时 **≈1.05:1** | 删掉模板子元素规则，统一在 TextBox 自身设 `PlaceholderForeground=CoaxPlaceholder`（建议 `#5C6775`，对 Composer 壳/FieldBg ≥4.5:1）；不要把占位再叠 0.7 透明度 |
| P2-6 | `ListBoxItem` 悬停/选中前景走 Semi Dark `#F9F9F9`，在亮色列表上有变白风险；`QuickOpen` 内层 TextBlock 显式设了 `CoaxFg` 暂时掩盖，但 `filterBox` 等直接字符串项和未来新增列表仍受影响 | Semi Dark `Themes/Dark/ListBox.axaml`；Semi `Controls/ListBox.axaml`（ControlTheme 在 `:pointerover`/`:selected` 设置 `ListBoxItemPointeroverForeground`/`ListBoxItemSelectedForeground`，TemplateBinding 到 `ContentPresenter.Foreground`）；COAX：`Themes/PagePanels.axaml:406-430`（只覆盖 selected 前景与 hover 背景）、`Views/QuickOpenView.axaml:26-44`（只改背景）、`CoaxPalette.cs:739-791` 未覆盖 `ListBoxItem*Foreground` | `#F9F9F9`；选中背景 Semi Dark `SemiColorPrimaryLight` | 列表亮底 **≈1.05:1**；选中浅蓝底 **≈1.2:1** | 覆盖 `ListBoxItem*Foreground = Text`、悬停/选中背景走 COAX `RowHoverBg` / `Accent14`；`PagePanels` 的 `filterBox` 补 pointerover 前景 |
| P2-7 | `popCheck` / `elicCheck` 只覆盖了 `CheckBox.Foreground`，未覆盖模板 `ContentPresenter#PART_ContentPresenter` 的 `TextElement.Foreground`；PagePanels 已验证必须同时覆盖，否则经 Semi 深色残留仍可能发白 | `Themes/CoaxControls.axaml:694-716`；`Themes/Scoped.Chat.axaml:1511-1516`；`Themes/Scoped.AgentRun.axaml:762-767`；`Themes/Scoped.Details.axaml:1730`；对照已验证写法：`Themes/PagePanels.axaml:385-390` | 风险回落 `CheckBoxForeground = #F9F9F9` | **≈1.05:1**（若回落） | 统一在全局补 `CheckBox` 与 `ContentPresenter#PART_ContentPresenter` 前景，并删除三处重复补丁 |

### P3 — 低：打磨项 / 轻微

| 编号 | 现象 | 位置（文件:行号） | 当前色值 | 对比度估算 | 建议修复方向 |
|---|---|---|---|---|---|
| P3-1 | 代码高亮整体合格，但 Number/Type 与灰色代码底（若改用新底色）略低于 4.5:1 | `CoaxPalette.cs:117-126` | Keyword `#0000ff`、String `#a31515`、Comment `#008000`、Number `#098658`、Symbol `#795e26`、Type `#267f99`、Inline `#a31515`、FileRef `#0451a5`、Bell `#9a6700`、SelectChevron `#6e7781` | 对白底：**8.59 / 7.85 / 5.14 / 4.60 / 6.10 / 4.59 / 7.85 / 7.71 / 4.87 / 4.55**；对 `#f6f8fa`：**8.07 / 7.37 / 4.83 / 4.32 / 5.73 / 4.31 / 7.37 / 7.24 / 4.57 / 4.27** | 保持代码块白底或把 Number 调到 `#08744A`（对新底色 `#F2F4F7` 5.28）、Type 相应加深；SelectChevron 若底色换成 `#F2F4F7` 可改 `#5F6B79`（4.93:1） |
| P3-2 | 半透明遮罩/阴影仍为深色主题参数，亮色下可能偏重；滚动条 thumb 22% 混底偏淡 | 阴影：`CoaxPalette.cs:699-715`；滚动条：`CoaxPalette.cs:822-824`、`CoaxControls.axaml:2008-2021` | 阴影多为黑色 `#00000022`–`#00000055`；滚动条 `Over(Text,0.22,bg)` ≈ `#CECFD1` | 滚动条对白底约 **1.57:1**（仅装饰性） | 可让亮色主题使用更轻的阴影 alpha；滚动条可提高到 0.28–0.32 或直接用 `LineStrong` |
| P3-3 | `VpnPanel.axaml:12` 注释仍写「面板自带深色底（#1F2428）」，实际样式已改用 `Coax*` 资源；仅 `ComboBox.pick` 未设底/边/前景/占位/箭头（并入 P0-2） | `Views/VpnPanel.axaml:10-13`；`Views/VpnPanel.axaml:118-120` | 注释值 `#1F2428`（无实际样式）；`ComboBox.pick` 走 Semi Dark 默认 | 见 P0-2 | 更新过期注释；给 `.pick` 补 `Foreground`/`PlaceholderForeground`/`Background`/`BorderBrush` 或并入全局 Semi 覆盖 |
| P3-4 | `CoaxStatusPillBg` 等表面在纯白背景上层次过弱（黑 5% 叠加 `Panel`） | `CoaxPalette.cs:651`；`Themes/PagePanels.axaml:318-337` | 状态胶囊底 ≈ `#E8E9E9` over Panel `#F3F3F3` | 对 Panel **1.10:1** | 采用新 Panel 后仍可保留；建议提高 `CoaxGlassEdge`/`CoaxGlassLine` 到 `Line` 档位以保住胶囊轮廓 |

---

## 3. 已核查但未列为问题的项（避免误报）

- `TextBlock.microLabel` / `sectionHead` 前景 `CoaxMicroLabel = Muted`：白底 5.81:1、面板 5.24:1，可读；无需改色，但 10px 小字建议维持 ≥ 4.5:1。
- `CoaxMutedBody`（`Mix(Muted, Text, 0.22)`）≈ `#4F5762`：白底 7.31:1、Panel 6.59:1、FieldBg 6.19:1，可读。
- `CoaxLink #0556A2` 7.34:1、`CoaxStatusBarFg #4C535E` 对状态栏 7.12:1、`CoaxAccent65 #0B4A86` 8.98:1、`CoaxOk80Muted #277A43` 5.31:1、`CoaxErr85Muted #BE2C38` 5.82:1，均合格。
- `BuiltinLight` 语义色 `Ok #1a7f37`、`Err #cf222e`、`Running #0969da`、`Purple #8250df`、`Warn #9a6700` 对白底 4.87–5.36:1，合格（换用新底色 `#F2F4F7` 后 `Warn` 降至 4.42:1，建议亮色改为 `#8F5E00`，对 Bg 5.06:1）。
- `ToolTip` 样式已在 `CoaxControls.axaml:49-58` 与 `CoaxPalette.cs:631-637` 覆盖为浮层底 + 正文色，亮色下可读。
- `MathView.cs:125` 与 `MermaidView.cs:493/598` 的 `Brushes.White` 只用于 `FormattedText` 测量宽高，不参与最终绘制前景，不构成亮色不可读问题。
- `VpnPanel` 实际样式已使用 `Coax*` 资源（仅注释过期，见 P3-3）；未发现生效的 `#1F2428` 硬编码背景。
- `Themes/*.axaml` 内未发现直接写死的 UI 文字/底色十六进制值；硬编码主要集中在 `CoaxPalette.cs` 的 `BuiltinLight`、`Compact`、文件类型色、阴影/遮罩和 Semi Dark 默认资源。

---

## 4. 亮色色板层级建议

### 4.1 建议令牌表

| 角色 | 建议 hex | 与当前值对比 / 实测对比度（新色板） |
|---|---|---|
| 底色 Background（窗口底） | `#F2F4F7` | 替换 `#FFFFFF`，降低纯白刺眼；`Text #1C2128` **14.69:1**、`Muted #4B5563` **6.86:1** |
| 面板 Panel（侧栏/页头/导航） | `#E8ECF2` | 替换 `#F3F3F3`；与 Bg 层次 1.08:1；`Text` **13.65:1**、`Muted` **6.37:1** |
| 次要面板 PanelAlt（次级表面/输入区/次要块） | `#DFE4EC` | 替换 `#ECECEC`；与 Panel 1.08:1、与白卡 1.28:1；`Text` **12.67:1**、`Muted` **5.92:1** |
| 卡片/输入底 Card / Field | `#FFFFFF` | 白卡/白输入框落在浅灰底上形成清晰层次；可配 `LineStrong` 描边；`Text` **16.18:1** |
| 边框 / 分隔线 Line（常规） | `#C2CBD7` | 替换 `#D0D7DE`；对白底 **1.64:1**、对 Bg **1.49:1**（用于分隔线、卡片轮廓等非关键边界） |
| 控件描边 LineStrong（强） | `#96A2B3` | 新增；对白底 **2.59:1**、Bg **2.35:1**、PanelAlt **2.03:1**；用于按钮、输入框、下拉、复选框等需要轮廓的控件（未达 1.4.11 的 3:1，关键控件可再压暗一档） |
| 正文 Text | `#1C2128` | 与现 `#1f2328` 相近；白底 **16.18:1**、Bg **14.69:1** |
| 次级 Muted | `#4B5563` | 比现 `#5d6673` 更深；白底 **7.56:1**、Bg **6.86:1**、PanelAlt **5.92:1** |
| 占位 Placeholder | `#5C6775` | 新增语义令牌；白底 **5.75:1**、Bg **5.22:1**、PanelAlt **4.50:1**（刚好达 4.5） |
| 禁用 Disabled | `#76818F` | 新增语义令牌；白底 **3.96:1**、Bg **3.59:1**、PanelAlt **3.10:1**；配合单一层禁用透明度不叠乘 |
| Hover | `#E6EBF2` | 文本 **13.51:1**；替代 `CoaxRowHoverBg` 的前景文字混底（当前仅 ~1.1:1 的差异） |
| 选中 Selected | `#D3E2F3`（可配 Accent 边） | 文本 **12.29:1**、Accent **4.79:1**；替代当前接近白的选中底 |
| Accent | `#005FB8` | 保持；白底 **6.31:1**、Bg **5.73:1**、Selected 上 **4.79:1** |
| AccentFg | `#FFFFFF` | Accent 实底上白字 |
| 语义色 Ok / Warn / Err / Running / Purple | `#1A7F37` / `#8F5E00` / `#CF222E` / `#0969DA` / `#8250DF` | 在原白底合格；新底色下 Warn 需由 `#9A6700` 加深为 `#8F5E00`（Bg **5.06:1**、白卡 **5.57:1**），其余在 Bg 约 **4.58–4.86:1** |
| Compact（压缩卡橙） | `#965400` | 替代 `#D18616`；Bg **5.35:1**、白卡 **5.89:1**、PanelAlt **4.61:1** |
| 代码高亮 Number / SelectChevron（若换灰底） | Number `#08744A`；Chevron `#5F6B79` | 对 Bg `#F2F4F7`：**5.28:1** / **4.93:1** |
| 文件类型图标（亮色） | Code `#8A4B0F`、Cfg `#2E6B34`、Script `#6B3FA0`、Doc `#205F9E`、Img `#2F7036`、Proj `#8F3F86` | 对 PanelAlt `#DFE4EC` 约 **5.32 / 5.03 / 5.78 / 5.15 / 4.71 / 5.10:1** |

### 4.2 落地顺序建议

1. **先止血（P0）**：`CoaxPalette.Apply` 增加 Semi 控件级键覆盖 + 全局 `Button`/`TextBox`/`ComboBox`/`CheckBox` 兜底样式；修复 `.ftFilter`、MainWindow `.field`、composer/navSearch/popInput 的 `PlaceholderForeground` 与 `CaretBrush`；修复 `insFooterBtn` 前景。
2. **再换色板（P1）**：调整 `BuiltinLight` 六个基础色 + 新增 `Placeholder` / `Disabled` / `LineStrong`；调整 `Apply` 中混白派生的 `Muted65/70/45`、`CardBorder`、`Fg14/16`、`GlassEdge`、`ComposerEdge` 等引用目标；确保 `ChromeOpacity` 在亮色下不把面板稀释到接近白色。
3. **补局部（P2/P3）**：`Compact`/文件类型色按主题取色；补齐 `CoaxCardLine`、`CoaxPanelBg`、`CoaxFg0535`、`CoaxCompactBrush`；统一处理菜单、滑块、禁用态、ListBoxItem 状态与过期注释。
4. **验收**：按 AGENT §5 用 `pwsh -File scripts/agent/probe.ps1 shot <场景> -Full` 在 `coax-light` 下取证，重点核对 Files 筛选框、Composer 的 `Model`/`Effort` 占位与下拉、`TextView` 输入光标、CheckBox、菜单、设置页 Slider、MainWindow 搜索框，并留存同位置前后截图与布局树。

---

## 5. 未验证项

- 本审计为**只读源码审计**，未启动真实宿主、未运行 `build.ps1` / `probe.ps1 -Full`，未采集亮色截图或布局树；所有对比度为静态计算值（sRGB alpha 合成 + WCAG 相对亮度），未计抗锯齿/字体粗细/亚像素渲染的观感差异。
- Semi `StaticResource` 别名固化的运行期表现依据 Semi 12.1.0.2 源码与 COAX 既有注释/历史修复记录推断；未在运行实例中逐控件读取实际 `Foreground`/`Background` 画刷。
- `popCheck`/`elicCheck` 的 ContentPresenter 文案是否确实发白、`ListBoxItem` 在 `QuickOpen`/`filterBox` 悬停时是否确实变白，需真实运行取证确认（源码显示风险明确，但被局部覆盖的可能性不能仅凭静态分析排除）。
- 壁纸/半透明玻璃（`ChromeOpacity`、`BackdropGlass`）叠加后的实际对比度随壁纸亮度变化，未在本审计中模拟；新色板对比度仅按不透明表面计算。
- 右上角终端（`TerminalRowView`/`TerminalThemeDefaults`）内 ANSI 颜色与自定义提示符在亮色主题下的可读性未逐色审计；其默认前景来自 `CoaxTermFg = Text`、背景 `CoaxTermBg = Alpha(Panel, ChromeOpacity)`，但终端输入搜索框（`terminalInput` / `ftFilter`）已列入 P0-1/P0-3。
