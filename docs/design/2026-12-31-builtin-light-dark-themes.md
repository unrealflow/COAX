# 内置 Light / Dark 默认主题（对标 ZCode）

> 状态：实施完成，交互点击链路待真机复核（编译、mock 启动、像素采样、trace 已取证）。

## 1. 目标与契约

- 主题弹层与设置页顶部固定 Light / Dark 两个内置项，与磁盘主题包分区展示，当前项高亮。
- 内置项使用保留 id `coax-light` / `coax-dark`，写回 `agents.json` 的 `theme.uiTheme`；不向 `theme-packs` 写入任何文件。
- 命中内置 id 时 `ShellTheme.Resolve()` 纯内存短路：不枚举 `theme-packs`、不读 `theme.css`、不调用 `VSCodeThemeService.Detect()`、不解码壁纸。
- `theme.uiTheme` 缺失 / 无效 / 不是内置 id 时落到内置 Dark；菜单始终有可见选中项。
- 主题日志与 `ThemeTitle` / `ThemeSubtitle` 区分「内置 Dark」「内置 Light」「宿主主题」「外部包」。

## 2. 实现落点

| 文件 | 改动 |
|---|---|
| `desktop/Coax.Desktop/Services/CoaxPalette.cs` | 新增 `DarkId` / `LightId`、`BuiltinDark` / `BuiltinLight`、`TryGetBuiltin` / `IsBuiltinId`；`Fallback` 指向 `BuiltinDark`；代码高亮 / 行内代码 / 文件引用 / 铃铛 / 下拉箭头改为可随主题覆盖的字段（内置 Light 取浅底可读值） |
| `desktop/Coax.Desktop/Services/ThemePackService.cs` | 新增 `ThemePackOption(Name, IsSelected)` 供菜单与设置页绑定选中态 |
| `desktop/Coax.Desktop/Services/Ui/ShellTheme.cs` | `ResolveBuiltin` 短路；无效 `uiTheme` 回退内置 Dark；新增 `ThemeId` / `IsBuiltinDarkSelected` / `IsBuiltinLightSelected` / `ThemePackOptions`；下载包列表与选中态同步；新增 trace 键 `theme.resolve.builtin` / `theme.resolve.packs` / `theme.resolve.host` / `theme.resolve.load` / `theme.resolve.workerload` |
| `desktop/Coax.Desktop/ViewModels/MainWindowViewModel.cs` | 启动时 `LoadThemePacks()` 填充一次包列表；转发 `ThemeId` / `IsBuiltin*Selected` / `ThemePackOptions` |
| `desktop/Coax.Desktop/ViewModels/MainWindowViewModel.Settings.cs` | `PickTheme` 接受内置 id（写回 `theme.uiTheme`，不调用 `ThemePackService.List()`） |
| `desktop/Coax.Desktop/Views/MainWindow.axaml` | `ThemeMenuPopover` 与设置页 Theme 卡片顶部新增 Built-in 分区（Dark / Light + 选中勾），主题包列表改绑 `ThemePackOptions`，导入区用分隔线隔开 |
| `desktop/Coax.Desktop/Themes/CoaxControls.axaml` | 新增 `Button.menuItem.selected`（`CoaxAccent14` 底） |

说明：内置主题路径不加载外部 `workersUiTheme` 包（`workersUiTheme` 为另一内置 id 时使用该内置项，否则跟随主主题），以保证切换全程无磁盘访问。这是本轮为避免破坏零开销口径而做的取舍，若后续需要「内置主主题 + 外部工作台包」组合，需要另加缓存层。

## 3. 内置 Light 色值

| 令牌 | 值 | 令牌 | 值 |
|---|---|---|---|
| Background | `#ffffff` | Text | `#1f2328` |
| Panel | `#f3f3f3` | Muted | `#5d6673` |
| PanelAlt | `#ececec` | Line | `#d0d7de` |
| Accent | `#005fb8` | AccentAlt | `#106ebe` |
| Secondary | `#005fb8` | Highlight | `#dbeafe` |
| Ok / Warn | `#1a7f37` / `#9a6700` | Err / Running / Purple | `#cf222e` / `#0969da` / `#8250df` |
| SelectionInactive / TextSelection | `#eaeef2` / `#b3d7ff` | 代码高亮 | Keyword `#0000ff`、String `#a31515`、Comment `#008000`、Number `#098658`、Symbol `#795e26`、Type `#267f99` |
| InlineCode / FileRef | `#a31515` / `#0451a5` | Bell / SelectChevron | `#9a6700` / `#6e7781` |

## 4. 验收证据（2026-12-31）

### 4.1 构建

`pwsh -NoProfile -File build.ps1 -Dev -Fast` → 四个项目均 0 warning / 0 error，退出码 0。

### 4.2 mock 启动与像素采样

隔离 home（`CHATACP_HOME` 由 `run.ps1 -Shot` 注入）：

- 默认空 home（无 `uiTheme`）：落到内置 Dark。`dark/err.txt` 0 字节，截图 `dark/00-main.png`。
- `home/agents.json` 写 `theme.uiTheme = "coax-light"`：`light/err.txt` 0 字节，截图 `light/00-main.png`，`home` 下没有 `theme-packs` 目录。

同位置像素采样（1440×900）：

| 位置 | Dark（默认回退） | Light（`coax-light`） |
|---|---|---|
| 页头 (720,20) | 27,29,34 | 255,255,255 |
| 侧栏底 (120,400) | 41,45,51 | 238,238,238 |
| 会话区底 (700,400) | 27,29,34 | 255,255,255 |
| 输入壳底 (700,820) | 25,27,32 | 243,243,243 |
| 正文区最暗像素 | 26,28,33 @ (330,758) | 31,35,40 @ (766,144) |

Light 底 `#ffffff` 与正文 `#1f2328` 相对亮度对比约 15:1；次级文案 `#5d6673` 对白底约 5.7:1。

### 4.3 trace（零开销）

`light/start-trace.txt` 的 theme 段落：

```
466  theme.prime.begin
467  theme.resolve.builtin
469  theme.prime.end
1531 theme.apply.props 0.97
1532 theme.apply.chatwall 2.04
1533 theme.apply.workerswall 2.56
```

全程仅有 `theme.resolve.builtin`，没有 `theme.resolve.packs` / `theme.resolve.host` / `theme.resolve.load` / `theme.resolve.workerload`，即没有 `theme-packs` 枚举、`theme.css` 解析与 `VSCodeThemeService.Detect()` 盘扫描。对照：空 home 回退内置 Dark 的启动 trace 里仍有 `theme.resolve.packs`（启动时做主题包扫描并在回退后落内置 Dark）。

### 4.4 未验证项

- 隐藏桌面点击 ThemeButton 打开弹层、点击 Light / Dark 的截屏与 `agents.json` 写回：本轮没有可用的低层鼠标自动化工具，未执行真实点击；「弹层关闭 / 写回 / 当前项高亮」只按代码链路与编译复核。
- 「从内置 Dark 切 Light」的切换耗时与「切换现有主题包」同口径对比：未在运行中切换实测；启动路径 trace 已证明内置路径没有磁盘扫描项。
- 设置页 Theme 卡片的改后截图未补。

## 5. 日志口径变化

- 内置主题：`主题包：内置 Dark（coax-dark，纯内存色板，无壁纸）` / `内置 Light（coax-light…）`，工作台跟随或另一内置项分别注明。
- 回退：`主题包：内置 Dark（回退：未配置 / 未找到 theme.uiTheme=…，coax-dark）`。
- 外部包：`主题包：外部包 {Name}（id=…，权重 …）`，宿主基线写 `宿主主题：{Name}（{Source}）` 或 `宿主主题：未检测到（用内置 Dark 作基线）`。
- trace 新键见 §2；`parity-gap-backlog.md` C12 行已同步。
