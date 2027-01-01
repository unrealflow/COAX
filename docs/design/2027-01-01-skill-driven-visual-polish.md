# 参考 6 个开源设计 Skill 的 COAX 视觉精修（动效令牌 / 独立动效开关 / 页面降噪）

> 日期：2027-01-01。范围：`desktop/Coax.Desktop` 的主题令牌、全局交互过渡、四页基元、TODO 页头与动效策略。
> 结论：把 6 个 Skill 中可迁移到 Avalonia 桌面端的规则落到本轮改动——动效时长收敛到现有三档令牌、
> 补全 hover/按压过渡并修复原本被全局规则压掉的按压回弹、去掉页面嵌套装饰边框、数值读数启用等宽数字、
> TODO 页头统计不再截断；同时按用户要求把界面动效改为 COAX 自有开关（默认开、不跟随系统、写 `agents.json`）。
> 构建 0 警告 0 错误，`mainpanel` 全量取证 19/19 通过。

## 1. 六个 Skill 的来源与取舍

通过 `gh api` 读取各仓库 README / SKILL 正文与参考文件（本机 `web_search` 当时被限流）：

| Skill | 仓库（实测存在） | 核心内容 | 本轮采用 / 未采用 |
|---|---|---|---|
| chris-skills（去 AI 味 UI 四步） | `tinydesign-wq/chris-skills` | 8px 间距栅格、中性底色 + 单主色、去多余描边与框套框、圆角阶梯、清零 Emoji、文案提纯、等宽数字（`tnum`） | 采用：去掉 `emptyBox` / `emptyIcon` / `rowIcon` 的嵌套 1px 描边，靠浅色面区分层级；数值读数启用 `tnum`；TODO 统计文案 `awaiting verification` 提纯为业务词 `review` 并修掉截断。保留：现有 2px 间距令牌与圆角五档已自成体系；不改深浅主题极性与品牌主色（沿用 ChatACP / 主题包口径） |
| awesome-design-for-agents | `SpaceZephyr/awesome-design-for-agents` | 818 条带标签 UI/动效灵感与双语拆解 | 采用其 `Interruptible UI Animation` 与 `Glass Navigation Bar` 条目的思路：状态切换走短时长可打断过渡（Avalonia `Transitions` 天然可中断）；玻璃内容面沿用上一轮实现，本轮只加交互反馈过渡 |
| Shouzhuo-Cursor-Skill | `Shouzhuo03/Shouzhuo-Cursor-Skill` | 画面指针的微弧指向、点击回弹（按压与回弹约 4/30 s）、拖拽惯性 | 只取「点击回弹」用于真实 UI 控件：修复 `Button.iconBtn` / `Button.sendBtn` 的 0.94 按压缩放被全局 `pressed:pointerover { RenderTransform=none }` 压掉的问题，并给 `Button.tool` 加 0.97 按压缩放；不引入画面模拟鼠标（不操控系统指针） |
| unparalleled-motion-design | `Phantom-Con-Art/unparalleled-motion-design` | 动效 token（少量缓动/时长按角色复用）、禁用廉价动效清单、令牌审计 | 采用其 token 纪律：`CoaxControls.axaml` 中 0.13 / 0.14 / 0.16 / 0.2 s 的硬编码进场时长全部收敛到既有 `CoaxMotionFast/Base/Slow`（0.12 / 0.16 / 0.2 s），统一 `cubic-bezier(.16,1,.3,1)`。Skill 明确标注「不面向 App UI」，未照搬镜头/转场/音画规则 |
| reel-skills | `satyaxbt/reel-skills` | 66 种视频视觉风格包与样帧 | 不适用于 Avalonia 桌面 UI，本轮不引入 |
| pixel-worlds | `aimrdy/pixel-worlds` | WebGPU + Three.js 的悬浮 3D 世界 | 不适用于 Avalonia 桌面 UI，本轮不引入 |

## 2. 改动落点

| 文件 | 改动 |
|---|---|
| `desktop/Coax.Desktop/App.axaml` | 新增资源 `CoaxTabularNums`（`FontFeatureCollection`，`tnum=1`）；收口层新增交互过渡：按钮类（`iconBtn` / `sendBtn` / `tool` / `railBtn` / `fileMenuBtn` / `menuItem` / `chMenuItem` / `rowBtn` / `crumbBtn` / `ftRow` / `diffNavItem`）与模板 `ContentPresenter`（`tool` / `iconBtn` / `rowAction` / `rowIconBtn` / `statusPill` / `filterBox` 项）以及 `Border.listRow`，只过渡底色/前景/描边/透明度/按压变换，时长 `CoaxMotionFast` 0.12 s + `SplineEasing(0.16,1,0.3,1)`；按压回弹规则放在全局 `none` 兜底规则之后；新增 `.noMotion` 清空过渡规则 |
| `desktop/Coax.Desktop/Themes/CoaxControls.axaml` | `menuPop` / `chMenu` / `navPopover` / `contextPopover` 进场 0.14 / 0.13 s → `CoaxMotionBase` 0.16 s；`overlayCard` / `scrim` 0.2 s → `CoaxMotionSlow`；`.rowEnter` 0.16 s → `CoaxMotionBase`；更新时间相关注释 |
| `desktop/Coax.Desktop/Themes/PagePanels.axaml` | `Border.emptyBox` / `Border.emptyIcon` / `Border.rowIcon` 去掉 1px 描边（`BorderThickness=0`），保留浅色面；`TextBlock.meta` 与 `TextBlock.pageSub` 加 `FontFeatures={StaticResource CoaxTabularNums}` |
| `desktop/Coax.Desktop/Themes/Scoped.Chat.axaml`、`Scoped.Details.axaml` | 用量胶囊文本 / `usageText` / `statusBarText` 加 `tnum` |
| `desktop/Coax.Desktop/Views/TodoPageView.axaml` | 页头标题 + 统计徽标从横向 `StackPanel` 改为 `Grid Auto,*`，徽标 `MaxWidth=580`、`HorizontalAlignment=Left`，去掉文本固定 `MaxWidth=310`；宽屏完整显示、窄窗仍按列宽省略（Tooltip 保留全文） |
| `desktop/Coax.Desktop/Services/Todo/TodoModels.cs` | `TodoQueueStats.Summary` 中 `awaiting verification` 收短为 `review`（与 `TodoStatus.Review` 对应） |
| `desktop/Coax.Desktop/Services/MotionPolicy.cs` | 移除 `SystemParametersInfo` 读取与 `SystemAllows` / `RefreshSystem`；`Enabled => _userOverride ?? true`（默认开）；`UserOverride` / `Changed` / `Duration` 保留 |
| `desktop/Coax.Desktop/Services/SettingsText.cs` | `Motion(bool enabled)` → `"On"` / `"Off"`（去掉跟随系统 / 被系统关闭文案） |
| `desktop/Coax.Desktop/ViewModels/MainWindowViewModel.cs`、`MainWindowViewModel.Settings.cs` | 启动读 `agents.json` 的 `ui.motion`（缺省 true）写入 `MotionEnabled`；`ToggleMotionCommand` 切换后写回 `ui.motion` 并 `Save()`，写盘失败记日志；`MotionText` 改单参；移除系统同步注释 |
| `desktop/Coax.Desktop/Views/MainWindow.axaml`、`MainWindow.axaml.cs`、`MainWindow.Lifecycle.cs` | 设置页动效行副文案改 `Saved to agents.json (ui.motion)`、Tooltip 改为 COAX 自有开关；设置页底部说明同步；移除窗口 `Activated` 里的 `MotionPolicy.RefreshSystem()` 调用；注释同步 |
| `desktop/Coax.Desktop/Views/MainWindow.MainPanelProbe.cs` | 新增 `[MPx/style]` 样式回读（`noMotion` / `motion` / `tnum` / 过渡计数 / 三个边框厚度）、`[MP12/style.motion]` 开态回读、`[MP14/motion]` 默认开 + 切换后 `agents.json` `ui.motion` 写入/还原断言 |

## 3. 动效语义收敛（借鉴 UMD motion tokens）

| 语义 | 令牌 | 值 |
|---|---|---|
| 状态切换 / hover / 按压回弹 | `CoaxMotionFast` | 0.12 s，`cubic-bezier(.16,1,.3,1)` |
| 浮层、菜单、弹层进场；追加行入场；启动遮罩/Toast | `CoaxMotionBase` | 0.16 s，同缓动 |
| 模态卡与遮罩进出 | `CoaxMotionSlow` | 0.2 s，同缓动 |

- 过渡只挂在真正变化的属性上：`BrushTransition`（Background / Foreground / BorderBrush）、`DoubleTransition`（Opacity）、`TransformOperationsTransition`（RenderTransform）；没有 `transition-all` 等价物。
- 页面 hover 底色由模板 `ContentPresenter` 承载的按钮类（`tool` / `statusPill` 等）把过渡挂在 `/template/ ContentPresenter`，避免把过渡写到不变化的层上。
- 关闭动效（`Window.noMotion` / `MotionEnabled=false`）时 `.noMotion` 规则清空按钮、模板 `ContentPresenter`、`Border`、`ListBoxItem` 的 `Transitions`，按压回弹同步失效，直接落终态。

## 4. COAX 自有动效开关（用户要求）

- 不再读取 Windows「在 Windows 中显示动画」，窗口 `Activated` 不再刷新系统策略。
- 默认开启：`MotionPolicy.Enabled => _userOverride ?? true`；新 home 下探针实测 `noMotion=False motion=True`。
- 设置页「界面动效」开关 = `ToggleMotionCommand`：切换 `MotionEnabled` → 更新 `MotionPolicy` → 写 `agents.json` 的 `ui.motion`（`true/false`）并落盘；下次启动在 VM 构造时读回。
- 设置页文案：「Saved to agents.json (ui.motion)」；状态值 `On` / `Off`。
- 代码/探针直接改 `MotionPolicy.UserOverride` 仍通过 `Changed` → `SyncMotionFromPolicy()` 回填设置项（探针兼容）。

## 5. 验证与证据

### 5.1 构建

- `pwsh -NoProfile -File build.ps1 -Dev -Fast -NoKill` → 0 warning / 0 error（退出码 0）。
- 探针影子构建 `build.ps1 -Dev -Fast -OutDir artifacts\probe\bin -NoKill -NoElevate -Probe` → 0 warning / 0 error。

### 5.2 `mainpanel` 全量取证（最终干净目录）

`pwsh -NoProfile -File scripts/agent/probe.ps1 shot mainpanel -Dir artifacts\evidence\2027-01-01-skill-polish-mainpanel-final -Full -NoBuild`

- `PROBE mainpanel total=19 pass=19 fail=0`，退出码 0；`90-mainpanel.probe.txt` 末行 `[MP99] RESULT: PASS pass=17 fail=0`；`err.txt` 0 字节；`png=10`。
- 样式回读（证明选择器命中，非静默失效）：

```
[MP1/style]  host=TodoPageHost                  noMotion=False motion=True tnum=True toolTrans=5 iconBtnTrans=5 listRowTrans=-1 emptyBoxBorder=0 emptyIconBorder=0 rowIconBorder=-
[MP2/style]  host=AutomationPageHost            noMotion=False motion=True tnum=True toolTrans=5 iconBtnTrans=5 listRowTrans=-1 emptyBoxBorder=0 emptyIconBorder=0 rowIconBorder=-
[MP12/style] host=MailPageHost                  noMotion=False motion=True tnum=True toolTrans=5 iconBtnTrans=5 listRowTrans=2  emptyBoxBorder=0 emptyIconBorder=0 rowIconBorder=0
[MP13/style] host=NotificationChannelsPageHost  noMotion=False motion=True tnum=True toolTrans=5 iconBtnTrans=5 listRowTrans=2  emptyBoxBorder=0 emptyIconBorder=0 rowIconBorder=0
[MP12/style.motion] host=MailPageHost noMotion=False toolTrans=5 iconBtnTrans=5 listRowTrans=2
```

- 动效开关与持久化回读：

```
[MP14/motion] ok=True defaultOn=True offClass=True backOn=True savedOff=False savedOn=True
[MP14/motion].assert.motion pass ui.motion persistence
```

  `offClass=True` 表示切到关后窗口挂上 `noMotion`、`backOn=True` 表示切回后恢复；`savedOff=False / savedOn=True` 来自
  隔离 home 的 `agents.json` 实际文件解析（`ui.motion`）。

- TODO 页头：`90-mainpanel-todo.tree.txt` 中 `Border.pageCount` 由基线 326 px 变为 568 px（`MaxWidth=580`，受页头列宽约束），
  `artifacts/evidence/2027-01-01-skill-polish-mainpanel-final/90-mainpanel-todo.png` 干净 home（单工作区）截图里
  统计完整显示为 `0 pending · 0 active · 0 review · 0 done · 0 blocked`；窄窗 1024 仍按列宽省略且不与右侧按钮重叠。
  基线截图对照：`artifacts/evidence/2027-01-01-baseline-mainpanel/90-mainpanel-todo.png`（原为 `0 awaiting ve…` 截断）。
- 四页改动前后截图对照目录：
  - 基线（改动前）：`artifacts/evidence/2027-01-01-baseline-mainpanel/`
  - 最终（改动后）：`artifacts/evidence/2027-01-01-skill-polish-mainpanel-final/`

### 5.3 `ui-surface` 回归

`pwsh -NoProfile -File scripts/agent/probe.ps1 shot ui-surface -Dir artifacts\evidence\2027-01-01-skill-polish-ui-surface -Full -NoBuild`

- 断言文件 `71-ui.probe.txt` 共 31 行 `[UI]`；其中 30 行 `ok=True`，唯一 `ok=False` 为既有环境项
  `[UI] settings card=False size=820x560 ... ok=False`（本机文字缩放环境设置卡 820×560 超过资源 `CoaxOverlayW640`；
  已记在 `coax-build-and-probe-commands` 记忆，非本轮引入）。
- `[UI] viewer-wheel ... intermediate=8 ok=True` 本轮通过；`[UI] settings-filter hit=True empty=True ok=True`、
  `settings-diagnostics expanded=True collapsed=True ok=True`、`shortcuts groups=5 paletteKeys=True ok=True`、
  `transcript-peer ... ok=True` 均通过；`err.txt` 0 字节。
- 说明：该场景耗时约 110 s（`turn` 一步 81 s），进程在汇总写 `probe.json` 前被外部约 115 s 时限终止；
  已落盘的 `71-ui-settings.png` / `71-ui-settings-diagnostics.png` / `71-ui-shortcuts.png` / `71-ui-palette.png`
  与 `71-ui.probe.txt` 为本次运行产物，`probe.json` 未生成。

### 5.4 未验证 / 已知限制

- 悬停过渡与按压回弹的瞬时画面（帧）未逐帧目视：回读证明了 `Transitions=5` / `Transitions=2` 已挂到目标控件且 `noMotion` 关闭时清空；
  最终观感仍以真实窗口鼠标操作为准。
- `tnum` 是否改变字形取决于当前 UI 字体（默认 LXGW WenKai）是否提供 `tnum` 特性；回读证明 `FontFeatures` 已带上，未做逐字形像素对照。
- `ui-surface` 的 `probe.json` 汇总未落盘（见 §5.3），以 `71-ui.probe.txt` 逐行断言为准。
- 视频类（`reel-skills`）与 WebGPU 3D（`pixel-worlds`）本轮未引入，理由见 §1。
