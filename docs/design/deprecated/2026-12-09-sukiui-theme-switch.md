# SukiUI 主题切换工作单（dev2）

> 状态：废弃。已被 `done/2026-12-10-semi-avalonia-migration.md` 取代：主题层现为 `Semi.Avalonia 12.1.0.2`，
> SukiUI 与 Fluent 已从源码和依赖清单移除。本文保留为 SukiUI 阶段的实施记录。

> 目标读者：在 `D:\SDK\COAX-dev2` 里接手实施的其他 Agent。
> 本文件是唯一验收基准；与 `AGENT.md` 冲突时，`AGENT.md` 的验证纪律优先。
> 编写日期：2026-12-09。基线提交：`70a1b85`。
> 实施期复核（2026-12-09）：按实际编译错误与 SukiUI `GlassCard.axaml` 源码修正了 3 处——
> `CoaxControls.axaml` 需要 `xmlns:suki`；`GlassCard` 没有 `BoxShadow` 属性；ComboBox 的
> hover / focus 描边要挂到内层 `Border#PART_ClipBorder`。修订点已在对应小节标注「实施修订」。

## 0. 一句话目标

把 COAX 桌面端原来由 `Avalonia.Themes.Fluent` 提供的主题层换成 `SukiUI 7.0.1`，
保持现有控件布局与自绘标题栏不变，最终产物里不再有 Fluent 组件
（包引用、`<FluentTheme />`、Fluent 模板部件选择器）。

## 1. 工作区与边界

- 唯一允许改动的工作区：`D:\SDK\COAX-dev2`（分支 `dev2`）。
- 禁止改动 `D:\SDK\COAX`（main 工作区另有未提交改动：`TranscriptAutoScroll.cs`、`MainWindow.FoldProbe.cs`、
  `build-aot.ps1`、`docs/design/README.md`、`docs/theme-preview/`）。
- 开工前确认：

```powershell
git -C D:\SDK\COAX-dev2 rev-parse HEAD      # 期望 70a1b85beea94c7fde0463728ce2de427044440b
git -C D:\SDK\COAX-dev2 status --porcelain  # 期望只有本文件（未跟踪）
```

- dev2 重置前的未提交内容已备份到 `C:\Users\ADMINI~1\AppData\Local\Temp\coax-dev2-backup-20261209-145304`
  （`tracked.diff` + 3 个未跟踪文件），与本任务无关，不要删除。
- 未经用户确认不要提交、推送、建 changelist。

## 2. 已核实的环境事实（不要重新猜）

`SukiUI 7.0.1` 在 `net10.0` + `Avalonia 12.1.4` 工程里 `dotnet restore` 成功，无 NU1605 降级告警。

| 项 | 值 |
|---|---|
| SukiUI 版本 | `7.0.1`（NuGet owner `Suki`，仓库 `kikipoulet/SukiUI`，包内 commit `495a238268b8778ecd71b20f6727e82a17df38da`） |
| 传递依赖 | `Avalonia 12.0.3`、`Avalonia.Skia 12.0.3`、`Avalonia.Controls.ColorPicker 12.0.3`、`Avalonia.Controls.DataGrid 12.0.0`、`Avalonia.Themes.Simple 12.0.3`、`System.Linq.Dynamic.Core 1.7.2` |
| 主题入口 | `avares://SukiUI/Theme/Index.axaml`，类型 `SukiUI.SukiTheme` |
| 基础主题 | `Theme/Index.axaml` 第一行就是 `<SimpleTheme />`：SukiUI **替换**基础主题，不能与 `<FluentTheme />` 并存 |
| 包体 | 仅 `lib/net8.0/SukiUI.dll` + `SukiUI.xml`，XAML 已编译进 dll；源码事实按上面的 commit 核对 |

### 2.1 运行期写资源的代码路径（源码核对）

- `SukiUI/Theme/Index.axaml.cs` 的 `SetColorTheme()` 会往 `Application.Resources` 写
  `SukiPrimaryColor` / `SukiAccentColor` 及其 `75/50/25/20/15/10/7/5/3/1/0` 与暗色下的 `120/150` 变体，
  **值类型是 `Color`**（不是 `SolidColorBrush`）。
- 这段代码只在 `ThemeColor` 属性被赋值时执行。`App.axaml` 里只写 `<suki:SukiTheme />` 时
  没有赋值动作，`SukiPrimaryColor*` 会缺失，SukiUI 控件取不到强调色。
  **必须显式写 `<suki:SukiTheme ThemeColor="Blue" />`**（或启动后调用 `ThemeColor = ...`）。
- `CoaxPalette.Apply` 在 `App.OnFrameworkInitializationCompleted` 里执行，晚于 XAML 加载，
  因此它的同名覆盖会盖住 SukiUI 构造函数写入的值。

### 2.2 全局默认值（会和 COAX 现有布局打架的部分）

- `SukiUI/Theme/TextStyles.axaml` 对 `TextBlock, SelectableTextBlock, TextBox, Button, RepeatButton,
  ToggleButton, RadioButton, SplitButton, ToggleSplitButton, DropDownButton, NumericUpDown` 设
  `TextElement.FontFamily = avares://SukiUI/CustomFont#Quicksand`。不覆盖会让 `CoaxFontUi` 失效，
  中文还会落到缺字回退。
- `SukiUI/Theme/TextBlock.axaml` 的隐式 `TextBlock` 主题设 `FontSize=14`（直接值，压过父级继承的 13）。
- `SukiUI/Theme/Button.axaml` 的 `SukiBaseButtonStyle` 设 `FontSize=15`、`Padding=20,8`、
  `BorderThickness=1.2`、`CornerRadius=SmallCornerRadius(8)`，hover 只改 `BorderBrush` 与 `Foreground`，
  按下带 `scale(0.97)`。
- `SukiUI/Theme/TextBox.axaml` 的 `SukiTextBox` 设 `MinHeight=36`、`Padding=10,8`、`FontSize=14`、
  `Background=SukiGlassCardBackground`、`CornerRadius=SmallCornerRadius`，hover/focus 只改 `BorderBrush`。
- `SukiUI/Theme/ComboBoxStyles.xaml` 设 `MinHeight=45`、`Padding=6,6,-6,6`，模板根 `Border` 另有 `Padding=5`；
  下拉弹层带 0.4 s `SukiEaseOutBack` 缩放 + 0.35 s 淡入，收起 0.3 s。
- `SukiUI/Theme/CheckBoxStyles.axaml` 的方框是 `suki:GlassCard#border`，固定 `20×20`、`CornerRadius=6`，
  `Background` 由类 `.Control` 读 `ControlSukiGlassCardBackground`，选中态由 `.PrimaryOpaque` 读 `SukiPrimaryColor`。
- `SukiUI/Theme/ScrollBarStyle.axaml` 的 Thumb 名为 `thumb`，颜色画在内层
  `Border#ThumbBarVertical` / `Border#ThumbBarHorizontal` 上；默认宽 3，`ScrollViewer:pointerover`
  把 `AllowAutoHide` 置 True 后变为 8。

## 3. 实施步骤

### 3.1 包引用

`desktop/Coax.Desktop/Coax.Desktop.csproj` 第 64 行：

```xml
<!-- 删除 -->
<PackageReference Include="Avalonia.Themes.Fluent" Version="12.1.4" />
<!-- 加入 -->
<PackageReference Include="SukiUI" Version="7.0.1" />
```

该 csproj 有 `<RestorePackagesWithLockFile>true</RestorePackagesWithLockFile>` 和已跟踪的 `packages.lock.json`：
改完先 `dotnet restore desktop\Coax.Desktop\Coax.Desktop.csproj` 刷新锁文件，确认锁文件里出现 `SukiUI 7.0.1`、
`Avalonia.Themes.Simple 12.0.3`，且不再有 `Avalonia.Themes.Fluent`。

### 3.2 主题入口与兼容层

`desktop/Coax.Desktop/App.axaml`：

```xml
<!-- Application 根节点加命名空间 -->
xmlns:suki="using:SukiUI"

<!-- Application.Styles 里替换 -->
<suki:SukiTheme ThemeColor="Blue" />
<StyleInclude Source="avares://Coax.Desktop/Themes/SukiCompat.axaml" />
<StyleInclude Source="avares://Coax.Desktop/Themes/CoaxControls.axaml" />
<StyleInclude Source="avares://Coax.Desktop/Themes/MainWindowStyles.axaml" />
```

新增 `Themes/SukiCompat.axaml`，只做两件事：

1. 把 SukiUI 的全局字体换回 COAX（选择器与 SukiUI `TextStyles.axaml` 同集，声明在 `CoaxControls` 之前，
   各控件自己的等宽字形规则才能覆盖它）。
2. 把 Button 的默认字号 / 内边距 / 描边 / 圆角压回 Fluent 量级（`FontSize=CoaxFsChat`、`Padding=0,0`、
   `BorderThickness=0`、`CornerRadius=CoaxRadiusSm`），避免无显式尺寸的按钮被 SukiUI 的 `20,8` 撑大。
   这里同时给 TextBox 一个 `MinHeight=32`、ComboBox 一个 `MinHeight=32` 的兜底，各控件类规则在其后覆盖。

实施修订：只要选择器里出现 `suki|GlassCard` 这类模板部件名，`CoaxControls.axaml` 的根节点就必须补
`xmlns:suki="using:SukiUI.Controls"`（`App.axaml` 里的 `xmlns:suki="using:SukiUI"` 是主题类型，两者不是同一命名空间）。

`RequestedThemeVariant="Dark"` 保留；SukiUI 的 `ThemeDictionaries` 有 `Light` / `Dark` 两套。
`App.axaml` 里的 `Application.DataTemplates`、资源字典、收口层样式全部保留，只动主题那一行。

### 3.3 模板部件对照（已按 SukiUI 源码核对）

SukiUI 覆盖了 `Button` / `TextBox` / `CheckBox` / `ComboBox` / `ScrollBar` 等模板，部件名与 Fluent 不同：

| 控件 | SukiUI 模板根与关键部件 | 说明 |
|---|---|---|
| `Button` / `RepeatButton` | 根 `Border#RootBorder`；内容 `ContentPresenter#PART_ContentPresenter` | 根 Border 绑定 `Background` / `BorderBrush` / `BorderThickness` / `CornerRadius` / `Padding`；`Background` 由根 Border 铺满整块。hover 只改 `BorderBrush` 与 `Foreground`，按下 `scale(0.97)` |
| `TextBox` | 根 `suki:GlassCard#PART_GlassBorder`；`TextBlock#PART_Placeholder`；`TextPresenter#PART_TextPresenter`；`DockPanel#PART_InnerDockPanel` | **没有 `Border#PART_BorderElement`**；GlassCard 绑定 `Background` / `BorderBrush` / `BorderThickness` / `CornerRadius` |
| `CheckBox` | `suki:GlassCard#border`（固定 20×20、CornerRadius 6）；`Path#checkMark`；`Border#IndetBorder`；`ContentPresenter#PART_ContentPresenter` | **没有** `Border#PART_Border`、`Border#NormalRectangle`、`Viewbox`、`Grid#RootGrid`；方框底不接 `CheckBox.Background`（模板里没有 TemplateBinding），由 GlassCard 的 `.Control` / `.PrimaryOpaque` 类决定 |
| `ComboBox` | 根 `Border` → `suki:GlassCard#border`（`.Discrete`）；`TextBlock#PlaceholderTextBlock`；`ToggleButton#toggle`（内部是 `Image` 箭头）；`Popup#PART_Popup` → `LayoutTransformControl#PART_LayoutTransform` | **没有** `Border#Background`、`PathIcon#DropDownGlyph`、`ContentPresenter`；GlassCard 不接 `Background`，`.Discrete` 直接读 `SukiGlassCardBackground`；`MinHeight` 默认 45 |
| `ScrollBar` | `Track` → `Thumb#thumb` → `Border#ThumbBarVertical` / `Border#ThumbBarHorizontal` | 颜色画在内层 Border 上，改 `Thumb.Background` 看不出变化 |

### 3.4 必须重挂的选择器（行号基于 `70a1b85`）

`desktop/Coax.Desktop/Themes/CoaxControls.axaml`：

| 行 | 现值 | 问题 | 建议改法 |
|---|---|---|---|
| 1583 | `ComboBox.popSelect:disabled /template/ ContentPresenter` | SukiUI ComboBox 无该部件 | 改挂 `/template/ suki|GlassCard#border`，设 `Opacity=1`；字色回到 `ComboBox.popSelect` 上的 `Foreground` |
| 1602 | `ComboBox.popSelect /template/ PathIcon#DropDownGlyph` `IsVisible=False` | 部件不存在 | 改 `ComboBox.popSelect /template/ ToggleButton#toggle Image`，`IsVisible=False`（保留「popSelect 不画自己的箭头」的现状） |
| 1621 | `CheckBox.popCheck /template/ Border#PART_Border` | 部件不存在 | 删掉；行高由 `CheckBox.popCheck` 的 `Height=19` 承担 |
| 1625 | `CheckBox.popCheck /template/ Border#NormalRectangle`（15×15/圆角） | 部件不存在 | `CheckBox.popCheck /template/ suki|GlassCard#border` 设 `Width=15 Height=15 CornerRadius={StaticResource CoaxRadiusXs}` |
| 1631 | `CheckBox.popCheck /template/ Viewbox`（11×11 勾） | 部件不存在 | 改挂 `CheckBox.popCheck /template/ Path#checkMark`（11×11、居中） |
| 1640/1644 | `Grid#RootGrid` 与其子 Grid 清零 `MinHeight` | 部件不存在 | 删掉；SukiUI 的 Grid 无 32 固定高 |
| 1649 | `ContentPresenter#PART_ContentPresenter` | 仍存在 | 保留，按布局树回读确认 |
| 2095/2102/2108 | `TextBox.composerInput[/:pointerover/:focus] /template/ Border#PART_BorderElement` | 部件不存在 | 三条全部改成控件级 setter：`Background=Transparent` / `BorderThickness=0` / `BorderBrush=Transparent` / `CornerRadius=0`；TextBox 模板会把这四个属性 TemplateBinding 进 GlassCard |
| 3203/3211/3217 | `ComboBox.headerSelect[/:focus/:pointerover] /template/ Border#Background` | 部件不存在 | 基础态删掉（控件级 setter 已经在了）；focus / hover 改挂 `/template/ suki|GlassCard#border /template/ Border#PART_ClipBorder` 的 `BorderBrush`（实施修订：`GlassCard` 是 `ContentControl`，没有 `BoxShadow` 属性，写到这里会编译失败；`GlassCard.BorderBrush` 在暗色主题会被液体渐变顶掉） |
| 3227/3231 | `ComboBox.headerSelect` / `.chSelect` `/template/ PathIcon#DropDownGlyph` | 部件不存在 | 改 `ToggleButton#toggle Image`（该里填满右侧内边距，隐藏后宽度会缩，需回读尺寸） |
| 4021/4025 | `ScrollBar /template/ Thumb` | 颜色画在内层 | 改 `ScrollBar /template/ Thumb /template/ Border#ThumbBarVertical` 与 `#ThumbBarHorizontal`（两个方向都要；hover 只改粗细分两档实现） |

全部 `Button.* /template/ ContentPresenter`（`CoaxControls` 65 条 + `MainWindowStyles.axaml` 14 条 +
`MainWindow.axaml` 4 条）在 SukiUI 下仍能命中，但底色只铺在内容区（根 Border 另有整块底色）。
统一改成控件级 setter，让根 Border 接住 `Background` / `BorderBrush` / `BorderThickness` / `CornerRadius`。
改完必须检查同类的基态规则是否在后声明、会盖掉 hover 值。

实施修订（箭头占位）：按上表隐藏 `ToggleButton#toggle Image` 后，`ComboBox.headerSelect` 从基线的
151×28 缩到 125×28（空态 158→57），正好差 26px——原占位 = 10 左外边距 + 12 图片 + 右内边距。修复方式：
隐藏图片的同时把 `ToggleButton#toggle` 设为 `Width=26`，宽度回到 151×28（`headerSelect` / `popSelect` /
`chSelect` 三处同改）。

仍然命中的：

- `TextBox.navSearch /template/ TextBlock#PART_Placeholder`（1474）、`TextBox.popInput /template/ TextBlock#PART_Placeholder`（1606）、`TextBox.composerInput /template/ TextBlock#PART_Placeholder`（2117）。

### 3.5 配色

- `Services/CoaxPalette.cs` 的 `Coax*` 画刷（页面底、面板、正文、accent、滚动条等）与 `CoaxPalette` → VS Code 主题解析链路不动；它们是 COAX 自有资源。
- 同文件 459–682 行覆盖的是 Fluent 资源键（`ButtonBackground*`、`ToggleButton*`、`CheckBox*`、`RadioButton*`、`TabItem*`、`MenuFlyoutItem*`、`SystemControlFocusVisualPrimaryBrush/SecondaryBrush`）。SukiUI 覆盖了 Button/CheckBox/ComboBox/TextBox 模板并读自己的 `Suki*` 键，这些 Fluent 键在切换后**是死键**。
- 在 `CoaxPalette.Apply` 里补一组 SukiUI 覆盖。**类型必须与 SukiUI 源码一致**：
  颜色键写 `Color`（`res[key] = color`），阴影键写 `BoxShadows`。写成 `SolidColorBrush` 会让
  `GradientStop.Color` / `Pen.Brush` 之类的位置拿到错误类型。

| 键 | 类型 | 取值口径 |
|---|---|---|
| `SukiBackground` | Color | `Colors.Transparent`（COAX 的底色由各面板自己铺） |
| `SukiCardBackground` | Color | `Panel` |
| `SukiGlassCardBackground` | Color | `Over(Text, 0.05, bg)`（TextBox 默认底 / ComboBox `.Discrete` 底） |
| `ControlSukiGlassCardBackground` | Color | `Over(Text, 0.14, bg)`（CheckBox 方框底） |
| `SukiControlBorderBrush` | Color | `Line` |
| `SukiLightBorderBrush` | Color | `Over(Text, 0.30, bg)` |
| `SukiMediumBorderBrush` | Color | `Over(Text, 0.22, bg)`（滚动条 thumb） |
| `SukiMenuBorderBrush` | Color | `Line` |
| `SukiPopupBackground` | Color | `Panel` |
| `SukiText` | Color | `Text` |
| `SukiLowText` | Color | `Muted` |
| `SukiMuteText` | Color | `Muted` |
| `SukiDisabledText` | Color | `Over(Text, 0.42, bg)` |
| `GlassBorderBrush` | Color | `Line` |
| `SukiPrimaryColor` 族 | Color | `Accent` 及其 alpha 档位（0/1/3/5/7/10/15/20/25/50/75）+ 暗色 `120` = 提亮 |
| `SukiAccentColor` 族 | Color | 同 `Accent`（COAX 只有一个强调色） |
| `SukiSuccessColor` / `SukiWarningColor` / `SukiDangerColor` / `SukiInformationColor` | Color | `Ok` / `Warn` / `Err` / `Running`，`Foreground` 变体取 `bg` 或不透明白 |
| `ThemeForegroundColor` / `ThemeForegroundBrush` | Color / Brush | `Text`（SukiUI 的 `Colors.xaml` 是浅色值，暗色下会漏黑字） |
| `ThemeBorderMidBrush` | Brush | `Line` 画刷 |
| `ThemeDisabledOpacity` | Double | `0.42` |
| `GlassOpacity` / `ControlGlassOpacity` / `DiscreteControlGlassOpacity` | Double | `1`（COAX 不用玻璃透明度叠层，颜色自己带 alpha） |

- 截图确认无回退后，再删 459–682 的 Fluent 死键与注释；同步改掉 `CoaxControls.axaml` 里提到 `FluentTheme` 的注释（2091–2116），避免误导。

### 3.6 焦点环

`App.axaml` 的键盘焦点说明依赖 Fluent 的 `FocusAdornerTemplate`。切到 SukiUI/Simple 后必须用真实键盘 Tab 验证：
焦点环仍可见且是 accent 色。

实施修订（已核实源码）：Simple 的 `Controls/AdornerLayer.xaml` 只给 `DefaultFocusAdorner` 一个
`Rectangle Margin=1 Stroke=Black StrokeDashArray=1,2`，在暗底上等于不可见；SukiUI 不再提供别的焦点环。
`CoaxPalette` 里的 `SystemControlFocusVisualPrimaryBrush/SecondaryBrush` 在 Simple 下没有消费者。
做法：在 `SukiCompat.axaml` 里重定义 `ControlTheme x:Key="{x:Type AdornerLayer}"`，把 `DefaultFocusAdorner`
换回「外 2px `CoaxAccent` + 内 1px `CoaxBg`」的两层描边，`Button.optionBtn`（已有 `FocusAdorner=null`）的 opt-out 不受影响。

### 3.7 动效纪律

- SukiUI 的按钮按下缩放（`scale(0.97)` / `0.95`）与 0.1/0.2/0.35 s 过渡不在 COAX 的 0.12/0.16/0.2 三档里；
  收口层里加一条 `Button:pressed:pointerover { RenderTransform: none }` 关掉按压缩放，过渡时长保留在控件级规则。
- ComboBox 弹层的 0.4 s 缩放是 SukiUI 自带；先按原样保留，截图确认后再决定是否在 `noMotion` 收口里关掉。

### 3.8 预备知识：SukiUI 的 `GlassCard`

`TextBox` / `CheckBox` / `ComboBox` 的根都是 `suki:GlassCard`。它是 `ContentControl` 子类，自有属性是
`Background`（继承）/ `BorderBrush` / `BorderThickness` / `CornerRadius` / `Padding` / `IsInteractive` / `IsOpaque`，
**没有 `BoxShadow`**。模板是 `Panel#RootPanel`（入场淡入）→ `Border#PART_BorderCardLight`（亮色主题，接
`BorderBrush` TemplateBinding）/ `Border#PART_BorderCardDark`（暗色主题，`BorderBrush` 被换成液体渐变，忽略
TemplateBinding）→ `Border#PART_ClipBorder`（承接 `BorderThickness` / `CornerRadius`，`BorderBrush` 默认
`SukiPrimaryColor0`；`IsInteractive` 时 hover / pointerdown 只改这里）→ `ContentPresenter#PART_CP`。含义：

- 在暗色主题下，**给 GlassCard 设 `BorderBrush` 看不到变化**（`PART_BorderCardDark` 用渐变）。
  输入框的焦点 / 悬停描边要靠 `Border#PART_ClipBorder` 或干脆 `BorderThickness=0`。
- 类 `.Discrete`（ComboBox）把两个 `PART_BorderCard*` 的底换成 `SukiGlassCardBackground`，`.Control`（CheckBox）
  换成 `ControlSukiGlassCardBackground`，命中态 `.PrimaryOpaque` 用 `SukiPrimaryColor`。
- `Background` 只影响 `PART_BorderCard*`，不影响内容区；`Padding` 进的是 `PART_CP` 的 Margin。
- `Button` 不走 GlassCard，`Background` 正常生效。

## 4. 验证纪律（缺一不算完成）

在 `D:\SDK\COAX-dev2` 根目录：

1. 构建：`.\build.ps1 -Dev -Fast`，记录退出码与告警。
2. 零额度取证：`.\run.ps1 -Dev -Shot <dir> -ShotWait 3 -AutoElicit 3 -AutoRun "复核当前仓库改动，列出风险" -ShotExit -Quiet -Wait`
   （mock），留截图与 `*.tree.txt`；主窗口、右栏、输入栏、弹层、回合后的会话流至少各一张。
   不带 `-AutoRun` 时 mock 不会起回合，`45-turn-*` 与 `00c`–`00f` 会拍到空态。
3. 依赖核对：

```powershell
dotnet list desktop\Coax.Desktop\Coax.Desktop.csproj package --include-transitive | Select-String 'Fluent|SukiUI|Simple'
```

要求：无 `Fluent`；出现 `SukiUI 7.0.1` 与 `Avalonia.Themes.Simple 12.0.3`。

4. 代码核对：`rg -n 'Fluent' desktop --glob '!**/bin/**' --glob '!**/obj/**'`，只允许出现在历史文档/无害注释；`<FluentTheme />` 必须为 0。
5. 布局核对：与 `70a1b85` 的同尺寸截图逐区对照，自绘标题栏（42px 拖动区、最小化/最大化/关闭三键）位置不变；
   主窗口三栏宽度与页头高度不变。用 `*.tree.txt` 里的 `ActualSize` 作为可读证据。
6. 空闲 CPU：mock 空态静置 ≥60 s 采样，对照 `docs/design` 里空闲 CPU 预算（历史根因是空态动画）；SukiUI 已知 issue `#167 High CPU usage`，超标即回退该动效。
7. 无头取不到的交互态（hover / focus / 按压），只声明「样式已编译进产物」，不得声明「已目视确认」。

## 5. 已知风险

- SukiUI 的 Button 默认 `Padding=20,8`、`BorderThickness=1.2`、FontSize 15，会在 COAX 的小尺寸图标钮/胶囊钮上撑大布局；用 `SukiCompat.axaml` 的控件级默认值压回，不改 `MainWindow.axaml` 的结构。
- SukiUI ComboBox `MinHeight=45`，COAX 的下拉是紧凑行；需要按类覆盖。
- SukiUI 的 ComboBox 弹层带 0.4 s `SukiEaseOutBack` 缩放动画；COAX 的动效纪律是 0.12/0.16/0.2 三档，必要时在 `App.axaml` 的 `noMotion` 收口层里一并关闭。
- NativeAOT：项目有 AOT 发布链路（`build-aot.ps1`、`.github/workflows/aot-gate.yml`）。SukiUI 引入 `System.Linq.Dynamic.Core` 与反射型模板选择器，若 AOT/裁剪告警新增，先记录再做取舍，不要擅自关掉门禁。
- 自绘标题栏是窗口级模板，SukiUI 的 `SukiWindow` 不采用；本任务只换主题层，不换窗口类。
- SukiUI 的 `SelectableTextBlock` 主题把 `SelectionForegroundBrush` 设成不透明白；COAX 的选区样式在 `CoaxControls` 里覆盖了 `SelectionBrush`，两者都要核对。

## 6. 交付物

1. dev2 上的代码改动（csproj、`packages.lock.json`、`App.axaml`、新增 `Themes/SukiCompat.axaml`、`CoaxControls.axaml`、`MainWindowStyles.axaml`/`MainWindow.axaml` 中重挂的选择器、`CoaxPalette.cs`）。
2. `docs/design/deprecated/2026-12-09-sukiui-theme-switch.md` 追加「实测结果」一节：构建退出码、截图路径、布局树对照、依赖清单、空闲 CPU 数值、仍未解决的视觉差异。
3. 一段可复核的结论：Fluent 引用清零的证据、SukiUI 生效的证据、布局未变的证据。

## 7. 实测结果

### 7.1 构建与依赖

- IL 构建：`.\build.ps1 -Dev -Fast` → exit 0，0 Warning / 0 Error（删除 Fluent 死键后重编同结果）。
- NativeAOT：`pwsh -File desktop\publish-aot.ps1 -MaxSizeMB 160` → exit 0，
  产物 `artifacts\win-x64-aot`（15 个文件 / 77.0 MiB / 0 个 pdb，闸门 160 MiB），形如 `FORM aot runtime=win-x64 self-contained trim=full`。
  新增告警只有 `Avalonia.Controls.DataGrid` 的 IL2104 / IL3053（SukiUI 的传递依赖；Desktop 与 Spike 各 2 条），无其它 trim / AOT 告警。
- AOT 产物复跑 `artifacts\win-x64-aot-spike\Coax.Spike.exe palette` → `RESULT: PASS`（body=7.48、muted=6.48、muted45=2.36）。
- `dotnet list desktop\Coax.Desktop\Coax.Desktop.csproj package --include-transitive`：`SukiUI 7.0.1`、`Avalonia.Themes.Simple 12.0.3`，无 `Avalonia.Themes.Fluent`。
- `packages.lock.json` 同步：移除 `Avalonia.Themes.Fluent`，新增 `SukiUI`、`Avalonia.Themes.Simple`、`System.Linq.Dynamic.Core 1.7.2`。

#### 7.1.1 AOT 告警复核（2026-12-09）

- `ProbeSummary.cs` 的 IL2026 / IL3050 已按根因修掉：`assertions.Add(new JsonObject{…})` 绑定到泛型
  `JsonArray.Add<T>(T)`（非基元类型的 `JsonValue` 需要运行期生成代码），改为显式 `(JsonNode)` 转换走非泛型重载。
  复核：`dotnet publish … -p:TrimmerSingleWarn=false` 全量展开后，`ProbeSummary` 0 条告警；
  全量 `publish-aot.ps1`（Desktop / MockAgent / AcpHost / Spike 四份产物，exit 0）里也不再出现 `ProbeSummary.cs`，
  剩余告警只有下面这条 DataGrid。
- `Avalonia.Controls.DataGrid` 的 IL2104 / IL3053（默认单告警折叠）展开后是 6 条，全部落在该程序集内部的
  `Avalonia.Controls.Utils.TypeHelper.GetPropertyOrIndexer`：4 × IL2070（`Type.GetProperty` / `GetInterfaces` /
  `GetDefaultMembers` 未标注 `DynamicallyAccessedMembers`）+ 2 × IL3050（`Type.MakeGenericType`）。
  来源是 SukiUI 7.0.1 的传递依赖 `Avalonia.Controls.DataGrid 12.0.0`（应用自身 `*.cs` / `*.axaml` 无任何 `DataGrid` 引用）。
- 应用侧无法消除：ILC 的抑制只从**告警所属程序集**解码 `UnconditionalSuppressMessageAttribute`
  （`UnconditionalSuppressMessageAttributeState.GetModuleFromProvider`），我们的源文件加不了 DataGrid 的元数据；
  且 `Avalonia.Controls.DataGrid 12.1.2`（NuGet 最新，仓库 commit `1e12211`）的 `ReflectionHelper.cs` 仍是无标注的反射代码。
  按 `docs/design/done/2026-11-24-nativeaot-compat-audit.md` 的口径，不为这两条第三方告警加整包 `NoWarn`。
- 上游出路（未在本轮执行）：`SukiUI 7.0.2-nightly`（如 `7.0.2-nightly20261204.539`）已移除 `Avalonia.Controls.DataGrid` /
  `Avalonia.Controls.ColorPicker` 依赖（nuspec 与 dll 内均无 `DataGrid` 引用），代价是改为依赖 `Avalonia 12.2.0` 并新增
  `SukiUI.Motion`，属于预发布包 + Avalonia 大版本升级，需要单独立项评估。

### 7.2 代码核对

- `<FluentTheme` 元素 0 处；`Fluent` 提及 10 处，全部是注释里的对照说明（`CoaxControls` 3、`MainWindowStyles` 1、`SukiCompat` 3、`App.axaml` 2、`csproj` 1）。
  `desktop\Coax.Spike\bin|obj` 里的 `Avalonia.Themes.Fluent` 是 `**/bin/`、`**/obj/` 忽略目录中的旧产物，重新构建 Spike 会刷新。
- `CoaxPalette.cs` 删除原 459–682 行（224 行）Fluent 资源键与注释；备份在 `%TEMP%\CoaxPalette.cs.20261209-sukiui.fluent-block.bak`。
- 选择器全部落到 SukiUI 部件：`suki:GlassCard#border`、`Border#PART_ClipBorder`、`ToggleButton#toggle`、`Path#checkMark`、`Border#ThumbBarVertical|#ThumbBarHorizontal`；`Button.* /template/ ContentPresenter` 一律降为控件级 setter。

### 7.3 取证截图（mock，零额度）

- 仓库归档：`docs/evidence/2026-12-09-sukiui/`，9 张场景图 + `focus-ring-crop.png` + `layout-and-diff.txt`。
- 原始目录：`%TEMP%\coax-suki-17`（304 个文件，`err.txt` 0 字节）；删死键前的对照目录 `%TEMP%\coax-suki-13` 保留，供 §7.4 复算。
- 对照基线：`docs/evidence/2026-12-08-jank/post-fix-2/00-main.png`（Fluent 时代同尺寸 00-main）。

### 7.4 布局对照（`00-main.tree.txt`，1440×900）

| 节点 | 删死键前（coax-suki-13） | 最终（coax-suki-17） |
|---|---|---|
| `Grid#AppShell` | 1440×900 | 1440×900 |
| `Border#ComposerShell.composerShell` | [16,794 404×88] | 同 |
| `Border.composerToolbar` | [0,42 402×44] | 同 |
| `Border.sendRing` | 34×34 | 同 |
| `ComboBox.headerSelect`（空态） | 158×28 | 同 |
| `ComboBox.headerSelect.:singleitem` | 151×28 | 同 |
| `FileTreePanel` | 262×844 | 同 |

分区像素差（13→17，阈值 10/255）：标题栏 + 页签条 0，输入栏 25，侧栏 2278，文件树 6171。
后两处全部落在动态文字（会话行的运行计数、文件列表项）；静态页 `after-settings-bottom.png` 全图差 218 px、`after-shortcuts.png` 141 px。

### 7.5 主题层生效的旁证

- ComboBox 描边像素采样（`after-worker-model-switch.png`）：胶囊底 `#2A2D33`（`SukiGlassCardBackground` = `Over(Text,0.05,bg)`），1 px 描边 `#4C4E52`，暗色下清晰可见；`GlassCard` 没有 `BoxShadow`，描边挂在 `Border#PART_ClipBorder`。
- 焦点环：隐藏桌面 `suki-focus` 上启动 dev2 mock 实例，用真实 `Tab` 键导航。焦点落到「工作台」页签时，页签外围出现 86×26 的圆角描边，采样色 `#3E4452`，与 `VSCodeThemeService.cs:123` 的 `focusBorder` 兜底值一致（`CoaxAccent` 的取值来源）；再按一次 `Tab` 描边消失，两帧差分 416 px。裁图 `docs/evidence/2026-12-09-sukiui/focus-ring-crop.png`（4× 放大）。
- 按压缩放收口：`COAX_PROBE_BUTTONS=1` 探针（`coax-suki-14`）枚举 56 个按钮，hover / pressed / focus 白像素全 0。

### 7.6 空闲 CPU（mock 空态）

- 起测点取启动 80 s 后（空态动画已收敛），单核占用 0.62 % / 0.70 % / 0.63 %（三段 20–31 s 采样）。
- 窗口显示与最小化两态同为 0.70 %，说明占用来自应用自身的周期任务而非重绘循环；SukiUI 本任务使用的控件集没有无限动画（issue #167 的 `SukiBackground` 未启用）。

### 7.7 未解决 / 保留项

- SukiUI ComboBox 弹层保留自带的 0.4 s `SukiEaseOutBack` 缩放与 0.3 s 收起；不在 COAX 的 0.12/0.16/0.2 三档内，本轮按原样保留，截图未见突兀。
- SukiUI 按钮 hover 会把前景拉向 `SukiPrimaryColor120`；`SukiCompat` 只兜无类按钮，有类按钮由各自规则覆盖。
- AGENT §7 要求的全量 22 个 Spike 场景本轮未跑（仅 `palette`）；推送前需补跑，CI 的 `aot-gate` 合并时会跑全量。
- 改动尚未提交 / 推送 / 建 changelist，停在待确认状态。

### 7.8 图标钮内容左移 5px（打开终端页签后必现、关掉也不恢复）

现象：初始状态的图标钮正常居中；打开一个终端页签后，`railBtn` / `hdrIcon` / `paneTab` 的图标整体左移约 5px，关闭终端也不恢复。

根因：`SukiBaseButtonStyle` 的模板用 `StackPanel(Spacing=10)` 依次排「进度环 / 扩展图标 / 内容」，
后两者的 `IsVisible` 来自 `TemplateBinding`，绑定求值前取默认 `true`。Avalonia 12 的
`StackPanel.MeasureOverride` 按**测量当时**的 `child.IsVisible` 累加 `Spacing`，模板首次测量
若落在绑定求值之前，面板期望宽度会永久多算一段 10px（之后不再重测），内容就从面板左侧起排，
在 28px 图标钮里表现为 `dx=-5`。

取证（`COAX_PROBE_ALIGN=1` 临时探针，1440×900，dev2 mock；`sp` = 模板 StackPanel，`cp` = 内容）：

| 状态 | `hdrIcon`（28×28） | `railBtn`（34×34） | 结论 |
|---|---|---|---|
| initial（布局里无终端、首次测量竞态未命中） | `sp=6,1 16x26` `cp=6,1` `dx=0` | `sp=10,1 14x32` `dx=0` | 居中 |
| 打开终端后 | `sp=1,1 26x26` `cp=1,1` `dx=-5` | `sp=5,1 24x32` `dx=-5` | 左移 5px |
| 关闭终端后 | 同上 | 同上 | 保持错误值 |
| 打开终端后强制 `InvalidateMeasure()` | `sp=6,1 16x26` `dx=0` | `dx=0` | 证明是陈旧期望宽度，不是变换 |

面板宽度差恰好等于 `Spacing`（16→26、14→24），且三个 Viewbox 的 `IsVisible` 读数在两个状态下
都是 `false`，说明多出来的间距来自那次「求值前为 true」的测量。

修复：`Themes/SukiCompat.axaml` 为 `{x:Type Button}` 重挂隐式 `ControlTheme`（`BasedOn=SukiButtonStyle`），
模板换成 `Border#RootBorder` + 单个 `ContentPresenter#PART_ContentPresenter`。COAX 的按钮只用
`Content`，从不设 `ButtonExtensions.Icon` / `ShowProgress`（全仓 grep 无引用；`SplitButton` /
`DropDownButton` 等 SukiUI 自带控件也未使用），去掉两个 Viewbox 后布局与绑定求值时序无关，
同时 hover 底色也回到整格尺寸。

复验：同一探针在 initial / 打开终端 / 关闭终端三态下所有 `hdrIcon`、`railBtn`、`paneTab` 均为
`dx=0`（`paneTab` 的 `DetailsPageMenuButton` 例外：内容是图标+文字，图标本就在文字左侧）。
键盘焦点落在「导出 Markdown」时，AdornerLayer 子项几何 `[608,6 28x28]` 与按钮完全一致，
放大截图三态同心。探针与其临时产物（放大截图、`.probe.txt`）已全部删除，下面用最终产物复验。

探针移除后重新构建的二进制（DLL 内已无 `COAX_PROBE_ALIGN` 字符串）跑完整 `--mock --shot` 流程：
`00-main`、`13-terminal`（终端页签已打开）、`20-markdown`、`45-turn-transcript` 四张截图在
`[590,0 70×40]` 区域逐字节一致（SHA256 相同），说明打开终端后图标不再位移；
全量 119 张 PNG，`err.txt` / `out.txt` 均 0 字节，抽查 `22-hover`、`51a-theme-switched` 未见回归。
