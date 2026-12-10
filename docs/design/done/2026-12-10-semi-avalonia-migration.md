# 2026-12-10 主题层切到 Semi.Avalonia（移除 SukiUI / Fluent）

> 状态：已完成并验证（Mock，未做 `-Live` 目视）。取代 `docs/design/deprecated/2026-12-09-sukiui-theme-switch.md` 的选型结论；
> 该文保留为 SukiUI 阶段的历史记录。验收基准是用户原话：
> 「切换到 Semi.Avalonia，不再使用 SukiUI 和 Fluent，并确保 AOT 编译无警告，使用 Mock 实测，不需要使用 Live 实测」。

## 0. 一句话结论

主题层由 `Semi.Avalonia 12.1.0.2` 提供；源码与依赖清单里 SukiUI / Avalonia.Themes.Fluent / Avalonia.Themes.Simple /
DataGrid / ColorPicker 全部清零；NativeAOT 四份产物发布 exit 0、0 条 warning；Mock 取证 124 张 PNG、
折叠全量探针 35/35。

## 1. 依赖与主题入口

| 项 | 值 |
|---|---|
| 包 | `Semi.Avalonia 12.1.0.2`（替代 `SukiUI 7.0.1`） |
| 传递依赖 | `Avalonia 12.1.0`、`Irihi.Avalonia.Shared 0.5.0`（无 DataGrid / ColorPicker） |
| 主题入口 | `App.axaml`：`xmlns:semi="https://irihi.tech/semi"` + `<semi:SemiTheme Locale="zh-CN" />` |
| 兼容层 | `Themes/SemiCompat.axaml`（新文件，排在 `CoaxControls.axaml` 之前） |
| 删除 | `Themes/SukiCompat.axaml`、`xmlns:suki`、全部 `suki\|GlassCard` / `ThumbBar*` / `ToggleButton#toggle Image` 选择器 |

`packages.lock.json` 只剩 `Semi.Avalonia` 与 `Irihi.Avalonia.Shared` 两组主题相关条目：

```text
dotnet list desktop\Coax.Desktop\Coax.Desktop.csproj package --include-transitive
   > Semi.Avalonia                      12.1.0.2    12.1.0.2
   > Irihi.Avalonia.Shared                       0.5.0
```

## 2. SemiCompat.axaml：量纲回收

Semi 的全局默认值会把 COAX 的小尺寸控件撑开，按源码（commit `b9b91a6`）逐项压回：

| Semi 默认 | COAX 覆盖 |
|---|---|
| 窗口字体 `SemiFontFamilyRegular`（Inter 系） | `TextBlock / SelectableTextBlock / TextBox / Button / ... / ComboBox` → `CoaxFontUi` |
| `Button`：MinHeight 32、Padding 12,0、FontSize 14、Bold | MinHeight 0、Padding 0、BorderThickness 0、FontSize `CoaxFsChat`、Normal、透明底 |
| `Button:pointerover` 前景拉到 Primary | 无类按钮保持 `CoaxFg` |
| `TextBox`：MinHeight 32、Padding 12,0、CornerRadius 3 | FontSize `CoaxFsChat`、MinHeight 32、`CoaxRadiusSm`（各控件类规则在其后覆盖） |
| `ComboBox`：MinHeight 32 | MinHeight 32、FontSize `CoaxFsChat`、`CoaxRadiusSm` |
| 焦点环：一圈 `SemiColorPrimaryLightActive` | `AdornerLayer` 的 `ControlTheme` 重画成「外 2px `CoaxAccent` + 内 1px `CoaxBg`」 |

## 3. 模板部件重挂（`CoaxControls.axaml`）

| 控件 | Semi 模板部件 | 改动 |
|---|---|---|
| `TextBox.navSearch` / `.composerInput` | `Border#PART_ContentPresenterBorder` | Semi 在 `:pointerover / :pressed / :focus` 直接改模板 Border 的底与边（不走 TemplateBinding），四个态各自清成透明 |
| `ComboBox.popSelect:disabled` | 控件级 `Background/BorderBrush` + `ContentPresenter#ContentPresenter` | 底 `CoaxPanelAlt`、边 `CoaxLineA90`、字 `CoaxFg`，替代 Suki 的 `GlassCard#border Opacity=1` |
| `ComboBox.popSelect / .headerSelect / .chSelect` | `PathIcon#DropDownGlyph` | `IsVisible=False`；Suki 时代的 `ToggleButton#toggle Width=26` 删除，右侧由 Padding 的 20px 占位 |
| `ComboBox.headerSelect:focus/:pointerover` | 控件级 `BorderBrush` | 直接 `CoaxAccent`（Semi 模板 Border 走 TemplateBinding） |
| `CheckBox.popCheck` | `Border#NormalRectangle` / `PathIcon#CheckGlyph` | 方框 15×15 + `CoaxRadiusXs`，勾 11×11 居中 |
| `ScrollBar` | `Thumb#thumb` | `Foreground=CoaxScrollThumb`，`Horizontal/Vertical` 宽高 6，hover 换 `CoaxScrollThumbHover`（Semi 收起态只有 2px） |
| `Button.sendBtn` 等 | `ContentPresenter#PART_ContentPresenter` | 控件级底色即可铺满整块 |

## 4. 调色板（`Services/CoaxPalette.cs`）

Fluent 死键块与 Suki 键全部换成 Semi 令牌，类型按 Semi 源码：`SemiColor*` 是 `SolidColorBrush`，
`ThemeDisabledOpacity` 是 `double`。

| 令牌 | 取值口径 |
|---|---|
| `SemiColorBackground0` | 页面底 `bg` |
| `SemiColorBackground1..4` | `Panel` / `PanelAlt` |
| `SemiColorFill0/1/2` | `Alpha(Text, 0.12/0.16/0.20)` |
| `SemiColorBorder` | `Alpha(Text, 0.10)` |
| `SemiColorText0..3` | `Text` 及其 80/60/35 % |
| `SemiColorDisabled{Text,Fill,Background,Border}` | 42 % 字 / 4 % 填 / `PanelAlt` / `Line` |
| `SemiColorPrimary/Secondary` | `Accent` |
| `SemiColorTertiary` | `Muted` |
| `SemiColorInformation/Success/Warning/Danger` | `Running / Ok / Warn / Err` |
| 语义族变体 | `Pointerover` +16 % 白、`Active` +28 %、`Disabled` 叠 35 % 到页面底、`Light*` 20/30/40 % alpha |
| `WindowDefaultBackground/Foreground`、`ComboBoxPopup*` | 页面底 / 正文 / `Panel` / `Line` |
| `AdornerLayerBorderBrush` / `AdornerLayerSolidBorderBrush` | `Alpha(Accent, 0.40)` / `Text` |
| `ThemeDisabledOpacity` / `ThemeForegroundBrush` | 0.42 / `Text` |

## 5. 验证（Mock / AOT）

| 项 | 结果 |
|---|---|
| IL 构建 `build.ps1 -Dev -Fast` | exit 0，0 Warning / 0 Error（多次） |
| NativeAOT `pwsh -File desktop/publish-aot.ps1` | exit 0；`artifacts\win-x64-aot` 15 个文件 / 75.1 MiB；发布日志 `warning` 0 条（Desktop / MockAgent / AcpHost / Spike 四份）。另用 `-p:TrimmerSingleWarn=false` 展开 Desktop 全量告警再发一次：exit 0、0 warning（不依赖单告警折叠）。round-02 补验：最终送审源码重发 Desktop AOT，exe `02:35:57` 晚于全部源码修改，两份日志 0 warning / 0 ILxxxx，见 §5.1 |
| 依赖核对 | 无 Fluent / SukiUI / Simple / DataGrid；`packages.lock.json` 与 `dotnet list ... --include-transitive` 只有 Semi + Irihi |
| Mock 视觉 | `%TEMP%\coax-semi1`：124 张 PNG、`err.txt` 0 字节；本地归档 `docs/evidence/2026-12-10-semi/`（该目录被 `.gitignore` 忽略，仅本机留档） |
| 折叠全量探针 | `probe.ps1 shot fold -Full`：35/35、exit 0、27 张 PNG、`err.txt` 0 字节 |
| 真实档案回放 | `scroll.up.replay.persist/climb/top` 全 ok；慢速上滚 `scroll.up.slow` ok（详见同日滚动文档） |

## 5.1 送审源码 AOT 复验（round-02）

审查指出原 AOT 日志对应的是 `01:11:13` 的产物，早于 `TranscriptAutoScroll.cs`（`01:30:15`）、
`TranscriptVirtualizingPanel.cs`（`01:58:02`）和 `MainWindow.FoldProbe.cs`（`02:22:02`）的修改。
用当前工作树重发，并记录源码标识：

| 项 | 结果 |
|---|---|
| 源码标识 | `HEAD=fdcc3d6ad5fa48800d29c526c5503234329bc14f`；`WORKTREE-TREE=d2b0c56f5af687ad075a9e111a1b3c0043ede0fe`（三次 `git stash create` 快照的 tree 一致）；改动文件逐个 SHA-256 见 `docs/evidence/2026-12-10-semi/aot-semi3.source.txt` |
| `pwsh -File desktop/publish-aot.ps1` | exit 0，143.5 s；`Coax.Desktop.exe` 生成于 `02:35:57`（晚于最新源码 `02:22:02`）；整包 15 文件 / 75.1 MiB / PDB 0；日志 37 行，`warning` 0、`ILxxxx` 0、`error` 0 |
| Desktop 展开告警（`-p:TrimmerSingleWarn=false`） | exit 0，43.9 s；日志 9 行，`warning` 0、`ILxxxx` 0；证明不依赖 `IL2104` 单告警折叠 |
| 日志与清单 | `docs/evidence/2026-12-10-semi/aot-semi3.log`、`aot-semi3-expanded.log`、`aot-semi3.source.txt`（该目录被 `.gitignore` 忽略，提交需 `git add -f`） |

`Coax.MockAgent.exe` 根目录副本的 mtime 是 `Copy-Item` 保留的旧构建时间（`00:43:26`）；MockAgent 源码最后修改 `00:41:58`，本次发布为 up-to-date 复用，日志有对应 `->` 行。

## 6. 结论与保留项

- 「不再使用 SukiUI 和 Fluent」按源码与依赖清单达成；`bin/obj` 里的旧 DLL 是构建产物，重新构建即刷新。
- Semi 的 ComboBox 右侧 20px 由 `Padding` 提供，COAX 的叠加层箭头仍贴在字段右缘；`ComboBox.headerSelect` 空态 158×28（`00-main.tree.txt`），与 Suki 阶段一致。
- 本轮未跑 `-Live`（用户明确不需要）；截图来自 mock 隐藏桌面。Semi 的亮色词典没有被 COAX 使用（`RequestedThemeVariant="Dark"`）。
