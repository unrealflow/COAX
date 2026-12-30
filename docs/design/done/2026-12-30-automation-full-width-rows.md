# Automation 页：整栏行布局与 TODO 一致的展开/折叠

## 需求

用户原话：Automation 内各任务展示必须用和 TODO Queue 一致的整栏布局，不要双栏，
并像 TODO 那样有正确的展开与折叠。

## 现状（改前，`95df173`）

- `desktop/Coax.Desktop/Views/AutomationPageView.axaml`：任务列表 `ItemsControl` 的
  `ItemsPanel` 为 `<UniformGrid Columns="2" />`，每张卡片 `Border.cardSlot` → `Border.gridCard`
  （132 px 高、Padding 12），行级动作在右上角 `⋯`；行内编辑器 `CollapsiblePanel` 在卡片外
  `Margin="8,0,8,12"`。截图（`~/attachments/199b8dc3…/image.png`）显示双栏 132px 卡片网格
  （两栏各一张 + 第二行左侧第三张），标题带 `Enabled` 胶囊、`⋯`、`PromptPreview` 等。
- `Themes/PagePanels.axaml` 中 `Border.cardSlot` / `Border.gridCard` / `Border.gridCard:pointerover`
  全仓仅 `AutomationPageView.axaml` 引用，文件头注释写「两列 132px 任务卡」。
- 旧版（`95df173^`）Automation 页是整栏行布局（`Border.listCard` `Grid ColumnDefinitions="Auto,*,Auto"`）。

## 改动

- `desktop/Coax.Desktop/Views/AutomationPageView.axaml`
  - 去掉 `UniformGrid Columns="2"`，改为单组 `Border.listGroup` + `ItemsControl` 整栏行，
    `ItemsControl` 的 `Margin` 从 `-8,0,-8,40` 改 `0,0,0,40`，去掉 `ItemsPanel`。
  - 每行 `Border.listRow`（`AutomationId="job:{0}"`）→ `Grid ColumnDefinitions="Auto,*,Auto" ColumnSpacing="12"`：
    - Column 0：`Border.rowIcon`（36×36）内 `ctl:CoaxIcon IconZap`；
    - Column 1：`StackPanel` 标题行（`itemTitle Name` + `Button.statusPill` 开关 `job-toggle:{0}` +
      `Border.statusChip` `HasLastStatus` → `LastStatus` + `WorkspaceName`）、`itemDesc PromptPreview`、
      `meta Detail`、`meta MetaText`；
    - Column 2：`Button.rowIconBtn` 竖向居中 `⋯` `MenuFlyout`（Run now / Edit / ToggleText /
      Separator / Delete task），命令绑定保持 `$parent[UserControl].((vm:AutomationPageViewModel)DataContext)`。
  - 行内编辑 `CollapsiblePanel` 紧接 `listRow` 之后、无 `Margin`，`IsExpanded="{Binding IsEditing}"`、
    `DeferredTemplate="{StaticResource AutomationInlineEditor}"`，与 `TodoPageView.axaml` 的
    `TodoRow` / `CollapsiblePanel` 形态一致。
  - 保留 `AutomationId` 白名单里的 `job:` / `job-toggle:`（`AccessibilityNames.cs:228`）。
  - 页头（`pageTitle` + 计数徽标 + 刷新 / `⋯` / `New Task`）、筛选 + 搜索、空态 `emptyBox`、
    工具抽屉 `Border` 与 `WindowCaptionButtons` 保持原样。
  - 文件头注释从「两列 132px 任务卡」改为整栏行布局说明。
- `desktop/Coax.Desktop/Themes/PagePanels.axaml`：删除 `Border.cardSlot` / `Border.gridCard` /
  `Border.gridCard:pointerover` 样式（全仓已无引用）；文件头注释同步改掉「两列 132px 任务卡」。
- 不引入硬编码 `FontSize="数字"`（`B4bDesignTokenTests.X11_View_FontSize_Literals_Move_To_Theme_Tokens_And_Small_Floors_Hold`
  扫描 Views 断言 `DoesNotMatch("FontSize=\"[0-9]")`）。

## 展开与折叠形态（如实说明）

- 「像 TODO 那样有正确的展开与折叠」：本次对齐的是 TODO 行的**行内编辑器展开/折叠**——
  `CollapsiblePanel` 紧贴 `Border.listRow` 下、无外边距、`IsExpanded="{Binding IsEditing}"`，
  点 `Edit` 在行下方展开 `AutomationInlineEditor`，`CancelEditCommand` / `Save` 收起。
- TODO 页另有按状态分组的五节（`NeedsYou/Running/Review/Pending/Done`）与 `Done` 节的
  `ToggleDoneCommand` 折叠头；Automation 页**未新增**分组与折叠头（`AutomationPageViewModel`
  无 `ShowXxx` / `ToggleXxxCommand`，本次不改 VM）。任务列表仍是一组整栏行，不在本次范围内新增分组。

## 未验证项

- 本机无 `dotnet` / `pwsh`，`build.ps1 -Dev -Fast` 未运行，XAML 编译与单测未实测。
- 真实宿主中整栏行高、分隔线末行、行内编辑器展开/收起未目视验证；
  `docs/design/done/2026-12-30-pages-zcode-parity.md` 里原「自动化卡片网格与行内编辑器展开态未目视」的说明保持有效。
