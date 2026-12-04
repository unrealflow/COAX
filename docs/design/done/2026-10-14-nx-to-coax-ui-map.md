# nx- 选择器 → Coax 控件映射表（2026-10-14）

用途：ChatACP 的 next 版界面（内嵌 `nx-` 变量前缀 CSS 的 React bundle）是 Coax 桌面端（AvaloniaUI）的对标权威源。本表逐条给出「ChatACP 界面元素 → Coax 控件 / 文件:行 → 数值是否一致」，供 UI 回归时逐条回查。

## 源与抽取口径

| 项 | 值 |
|---|---|
| nx 权威源 | `C:\Users\Administrator\.vscode\extensions\chatacp.chatacp-0.24.6\media\next\next.js` |
| nx 样式位置 | 该文件首行 `sp.textContent=\`...\`` 内联样式表（单行 bundle，无稳定行号；按选择器名 + 数值定位） |
| nx 挂载点 | `#next-root`（聊天主界面 `.next-app` / `.chat-app`）；`#ins-root`（Inspector，`.ins-app`）；`.workers-app`（Workers/Workflow） |
| Coax 侧 | `desktop/Coax.Desktop/Themes/CoaxControls.axaml`、`desktop/Coax.Desktop/Views/MainWindow.axaml`、`desktop/Coax.Desktop/Services/CoaxPalette.cs`、`desktop/Coax.Desktop/Views/VpnPanel.axaml` |
| 抽取方式 | nx：对 `nx-`、`grid-template-columns`、`border-radius`、`min-height`、`padding` 等关键词做 `Select-String` / 正则抽取；Coax：直接读文件并记录行号 |

### 缩略语

- `Controls:NN` = `desktop/Coax.Desktop/Themes/CoaxControls.axaml` 第 NN 行
- `Main:NN` = `desktop/Coax.Desktop/Views/MainWindow.axaml` 第 NN 行
- `Palette:NN` = `desktop/Coax.Desktop/Services/CoaxPalette.cs` 第 NN 行
- nx 的 `var(--radius-card)=22px`、`var(--radius-control)=8px`、`var(--radius-chip)=12px`、`var(--radius-btn)=14px`、`var(--radius-menu)=12px`、`var(--radius-row)=7px`、`--control-h:28px`、`--icon-size:28px`、`--send-size:34px`（样式表 `:root` 段）
- Coax 的 `Coax*` 画刷在 `Palette:79-215` 按 ChatACP 的 `color-mix` 配方预计算

### 状态口径

- `一致`：主几何/字号/配色配方数值相同（±1px、±1% 混色比记入备注）。
- `有差异`：有可核对的数值差（下表给出两侧数值与行号）。
- `未对标`：nx 样式表中无对应选择器（给出检索结论）或 Coax 无对应控件。

---

## 主表

| ChatACP 元素（nx- 选择器 / 中文名） | nx- 关键数值 | Coax 控件/实现（文件:行） | Coax 数值 | 状态 | 备注 |
|---|---|---|---|---|---|
| 会话流·行间距 `.virtuoso-row` | `padding-bottom:12px` | `Main:81` `StackPanel Spacing="12"` | 12 | 一致 | nx 用 virtuoso 行内 padding 实现行距 |
| 会话流·内边距 `.transcript` | 无 padding；`scrollbar-gutter:stable`；背景 `radial-gradient(ellipse 80% 40% at 50% -10%, accent 6%, transparent 70%)` | `Main:76`；`Palette:193` `CoaxWashBrush` | `Padding="0,14,16,18"`；radial 顶部 accent 10% | 有差异 | 2026-10-14 第二轮：水平内边距改为 0（气泡满宽），右侧常留 16px 等价于 nx 的 `scrollbar-gutter:stable`（Avalonia 滚动条叠加在内容上）；上下留 14/18 以免首末行贴边。剩余差异：顶部洗色 10% vs nx 6% |
| 消息脊柱行 `.spine-row` | `grid-template-columns:26px minmax(0,1fr) 40px; column-gap:9px; padding:1px 0` | `Main:116`、`Main:141` | `Grid ColumnDefinitions="26,*,40" ColumnSpacing="9"` | 一致 | nx 的 `padding:1px 0` 在 Coax 未单设 |
| 脊柱竖轨 `.spine-gut:before/:after` | 1px 线；`:before{top:-8px;height:9px}`、`:after{top:21px;bottom:-8px}`；`.spine-gut{min-height:22px}` | `Controls:150` `Border.rail` | `Width=1`；`Margin="0,-12,0,-12"`；`VerticalAlignment=Stretch` | 有差异 | nx 为 22px gutter + 上下各 8px 溢出；Coax 为 ±12px 溢出 |
| 珠 `.spine-bead` | `20px × 20px`；`border-radius:50%`；`margin-top:1px`；bg `fg 5%`；border `line 70%` | `Controls:158` `Border.bead` | `Width=20`、`Height=20`、`CornerRadius=10`、`Margin="0,1,0,0"`、`CoaxFg05`、`CoaxLine70` | 一致 | — |
| 珠内图标 `.spine-bead .tool-icon svg` | `11px × 11px`；`.spine-bead .tool-icon{font-size:11px}` | `Controls:170`；`Main:119-121` | `FontSize=11`（图标字体 Segoe MDL2） | 一致 | 字形不同（Coax 用 Segoe 图标字），尺寸一致 |
| 珠按 kind 着色 `.spine-row[data-kind=…] .spine-bead` | read/list=running 45%；search/fetch=purple 45%；write/edit=warn 45%；execute/delete=ok 42%；think=muted 45%；subagent=purple 50% | `Controls:178-201`；`Palette:143-146` | `.bead.read/search/write/execute` + `CoaxRunningBorder/WarnBorder/OkBorder` | 有差异 | Coax 只实现 read/search/write/execute 四类，缺 list/fetch/edit/delete/think/subagent 变体 |
| 批量工具行 `.spine-row.tool-row--batch` | 内层 grid `16px minmax(0,1fr) 40px`，gap 8；珠 `15×15`；未展开时 `display:none` | `App.axaml:147-153`；`Controls:565` `Border.bead.batchBead`；`Controls:578` 珠内图标 | 珠 15×15、无描边无底、上外边距 2（逐值同 nx） | 已对标 | 2026-10-19 复核：`00g-tool-batch` / `00h-tool-batch-open` 两拍 |
| 行状态列 `.spine-status` | `justify-self:end; align-self:start; padding-top:4px; padding-right:3px; text-align:right` | `Controls:204` `TextBlock.statusLane`；`Main:169` | `Margin="0,4,3,0"`；`HorizontalAlignment=Right`；`VerticalAlignment=Top` | 一致 | — |
| 工具摘要行 `.spine-row .tool-summary` | mono `10.5px`/500；`letter-spacing:.03em`；`min-height:20px`；`padding:2px 6px 2px 0`；`border-radius:7px` | `Controls:295` `Button.toolSummary` | `Padding="0,2,6,2"`；`MinHeight=20`；`CornerRadius=7`；mono 10.5 | 一致 | 2026-10-14 第二轮：左内边距 2 → 0。缺 `letter-spacing`（Avalonia 的 `LetterSpacing` 为像素值，此处未设） |
| 思考摘要行 `.spine-row .thought-head` | 同 `.tool-summary` 规则块（mono 10.5/500、min-height 20、radius 7、`padding:2px 6px 2px 0`） | `Controls:255` `Button.thoughtToggle`；`Controls:231` `thoughtHead` | `Padding="0,2,6,2"`；`MinHeight=20`；`CornerRadius=7`；mono 10.5 | 一致 | 同上（左内边距已改 0） |
| 工具名 `.spine-row .tool-label` | `font-size:11.5px`；`font-variant-numeric:tabular-nums`；色 `fg` | `Controls:225` `TextBlock.toolLabel`；`Main:154` | `FontSize=11.5`；`TextTrimming=CharacterEllipsis` | 一致 | Coax 未设 tabular-nums |
| 工具详情 `.spine-row .tool-detail` | `padding:7px 9px`；`border-radius:8px`；`margin:4px 0 3px`；border `line 55%`；bg `fg 4%` | `Controls:277`（重复定义于 `Controls:310`） | `Padding="9,7"`；`CornerRadius=8`；`Margin="0,4,0,3"`；`CoaxLine55`；`CoaxToolDetailBg`(fg 4%) | 一致 | 同一选择器在文件里定义了两次（277/310），后者覆盖 |
| 思考正文 `.spine-row .thought-body` | `padding:7px 9px`；`border-radius:8px`；`margin:3px 0`；border `line 45%`；bg `fg 3.5%` | `Controls:260` `Border.thoughtBody` | `Padding="9,7"`；`CornerRadius=8`；`Margin="0,3,0,3"`；`CoaxLine45`；`CoaxFg0535` | 一致 | — |
| 思考预览 `.thought-preview` | mono `10.5px`；色 `muted 65%`；单行省略 | `Controls:238` `TextBlock.thoughtPreview`；`Main:128` | mono 10.5；`CoaxMuted65`；`MaxWidth="620"` | 一致 | Coax 额外给 620 上限 |
| 用户气泡 `.msg.user` | `padding:9px 14px`；`line-height:1.55`；bg `ok 24%`；`border:1px solid ok 40%`；**无 border-radius**；满宽 `.row` | `Controls:122`（`Border.bubble`）；`Controls:128`（`.user`）；`Main:88` | `Padding="14,9"`（横向 14 / 纵向 9）；`CornerRadius=0`；`HorizontalAlignment=Stretch`；`BorderThickness=1`；`CoaxUserBg/Border` | 一致 | 2026-10-14 修正：原为 `Padding="9,14"`（横纵写反）+ 圆角 10 + 锚点角 + `MaxWidth=560` + 右对齐，均无 nx 依据；`.row.spine-row.msg` 的零圆角/透明底只作用于工具与思考行（DOM 侧消息行类名是 `row user-row msg user`，不带 spine-row）。残留差异：`Main:76` 会话流 `Padding="12,14,12,18"` 使气泡水平内缩 12（nx `.transcript` 无 padding，见该行） |
| 助手气泡 `.msg.assistant` | `padding:9px 14px`；`line-height:1.55`；bg `editor-inactiveSelectionBackground 42%`；`border:1px solid line 70%`；**无圆角** | `Controls:122`（`Border.bubble`）；`Controls:134`（`.agent`）；`Main:102` | `Padding="14,9"`；`CornerRadius=0`；`HorizontalAlignment=Stretch`；`CoaxAgentBg/Border` | 一致 | 同上（原圆角 10 + 锚点角已移除） |
| 气泡正文行高 `.next-app .md-body` / `.next-app .msg` | `line-height:1.6`（md-body）；`1.55`（msg） | `Controls:561` `mdText`；`Controls:142` `body` | `LineHeight=21`（mdText）；`LineHeight=20`（body） | 一致 | 1.6×13≈20.8→21；1.55×13≈20.15→20 |
| 气泡标签 `.label` | 无基础字号/间距规则（继承 13px）；仅 `.msg.user.from-primary .label{color:accent}` | `Controls:131` `bubbleLabel`；`Controls:138` | `FontSize=10`；`Bold`；`Margin="0,0,0,6"`；user 下 `CoaxUserLabel` | 有差异 | nx 的 `.label` 无字体/间距规则，Coax 自定 10px 粗体 + 6px 下边距 |
| 气泡复制按钮 `.msg-copy` | `20×20`；`border-radius:6px`；hover 才显形（opacity .55→1） | `Controls` `Button.msgCopy`（+ `.copied`）；`Main:112` | `Width/Height=20`；`CornerRadius=6`；默认 `Opacity=0`，`.bubble:pointerover` → 0.55、自身 `:hover` → 1；`Margin="0,-7,-9,0"` 近似 nx 的 `top:3;right:6` | 已对标 | 实测 `Button.msgCopy [1123,-7 20x20]`，换算到气泡边框盒即 top 3 / right 6；`.copied` 变体在 00b 生效 |
| 页头 `.header` | grid `minmax(0,1fr) auto`；`column-gap:8px`；`padding:6px 12px`；`min-height:42px`；渐变 `180deg, panel 92%+accent 8% → panel`；`backdrop-filter:blur(16px)` | `Controls:21` `Border.header`；`Main:24`；`Palette:149` `CoaxHeaderBrush` | `MinHeight=42`；`Padding="12,6"`；`BorderThickness="0,0,0,1"`；渐变 `(0.5,0)→(0.5,1)`，`Mix(Panel,Accent,0.08)→Panel` | 一致 | 2026-10-20 更正：页头走 `ctl:BackdropGlass`（`Controls/BackdropGlass.cs`：底层主题艺术 + `BlurEffect` 冻结层），取证探针 `frost=…`（`MainWindow.axaml.cs:622`）。早前「Avalonia 无 backdrop-filter，页头为不透明渐变」作废 |
| 品牌标 `.brand-mark` | `24px × 24px` | `Main:26` | `Ellipse Width="24" Height="24"`（accent→purple 渐变） | 一致 | 2026-10-14 第二轮：26 → 24 |
| 标题 `.brand-text .title` | `font-weight:650`（继承 body `13px`）；`letter-spacing:.01em` | `Controls:29` `brandTitle`；`Main:35` | `FontSize=13`；`FontWeight=SemiBold`；`LetterSpacing=0.13` | 一致 | 2026-10-14 第二轮：字号 14 → 13 并补字距（0.01em×13px）。字重取 SemiBold(600) 近似 nx 的 650 |
| 副标题 `.brand-text .subtitle` | `10px`；`text-transform:uppercase`；`letter-spacing:.06em` | `Controls:36` `brandSubtitle`；`Main:37` | `FontSize=10`；`LetterSpacing=0.6` | 一致 | 补了字距；`uppercase` 对中文无效果，未设 |
| agent 标签 `.agent-label` | `10px`；色 `muted`；uppercase；`letter-spacing:.05em` | `Controls:43` `agentLabel`；`Main:40` | `FontSize=10`；`LetterSpacing=0.5`；`CoaxMuted` | 一致 | 补了字距 |
| 状态胶囊 `.status-pill` | `padding:4px 10px`；`border-radius:999px`；`font-size:12`；`font-weight:600`；`max-width:220px`；bg `vscode-badge-background` | `Controls:46` `statusPill`；`Controls:62` `statusText`；`Main:41,44` | `Padding="10,4"`；`CornerRadius=999`；`FontSize=12`；`SemiBold`；`MaxWidth=220`；`CoaxChipBg` | 一致 | 2026-10-14 第二轮：内层 `MaxWidth` 380 → 220。底色仍用 `CoaxChipBg`(fg 18%)，属「有意替代」（VS Code badge 色在桌面版无对应） |
| 图标按钮 `.icon-btn` | `28×28`（`--icon-size`）；`border-radius:999px`；`border:1px solid transparent`；`opacity:.82`；hover `opacity 1` + `fg 8%` 底 + `fg 14%` 边 | `Controls:69-92` `iconBtn`；`Main:52-68` | `Width/Height=28`；`CornerRadius=999`；`BorderBrush=Transparent`；`Opacity=0.82`；hover 显 `CoaxFg16` 边 + `CoaxFg09` 底 + 不透明 | 一致 | 2026-10-14 修正：原为 `CornerRadius=12` + 常显 `CoaxLine` 边框、无透明度 |
| 页头菜单弹层 `.header-menu-pop` | `top:calc(100%+6px)`；`right:0`；`min-width:190px`；`padding:5px`；`border-radius:12px` | `Controls:87` `menuPop`；`Main:731` | `MinWidth=190`；`Padding=5`；`CornerRadius=12`；`Margin="0,52,16,0"` | 一致 | 2026-10-14 第二轮：固定宽 260 → `MinWidth=190`（随内容扩展）。锚点仍按窗口定位而非按钮，属「有意替代」 |
| 菜单项 `.header-menu-pop button` | `padding:6px 10px`；`font-size:12px`；`border-radius:7px` | `Controls:102` `menuItem` | `Padding="10,6"`；`FontSize=12`；`CornerRadius=7` | 一致 | 2026-10-14 第二轮：`8,6` → `10,6` |
| 输入区外距 `.composer` | `padding:4px 16px 18px` | `Main:360` `composerShell` | `Margin="16,4,16,18"` | 一致 | — |
| 输入壳 `.composer-shell` | `border-radius:22px`（`--radius-card`）；bg `panel-alt 92%`；`box-shadow: 0 1px #fff 5% inset, 0 1px 2px #00000038, 0 6px 20px #00000047, 0 16px 40px #0000002e` | `Controls:559`；`Palette:124` | `CornerRadius=22`；`CoaxComposerBg`(panel-alt 92%)；`BoxShadow="inset 0 1 0 0 #0DFFFFFF, 0 1 2 #00000038, 0 6 20 #00000047, 0 16 40 #0000002e"` | 一致 | 2026-10-14 第二轮：补上 nx 的 `inset 0 1px #fff 5%` 顶部高光（#0D ≈ 5%） |
| 输入行 `.input-wrap` | `padding:6px 10px 2px`；`gap:8px` | `Main:361` | `Grid Margin="10,6,10,2"`；发送按钮 `Margin="8,0,0,0"`（即 gap 8） | 一致 | 2026-10-14 修正：原为 `Margin="14,8,10,8"` |
| 输入框 `.composer-input` | `min-height:34px`；`max-height:200px`；`line-height:1.45`；`padding:4px 2px` | `Controls:554` `composerInput`；`Main:362` | `MinHeight=34`；`MaxHeight=200`；`Padding="2,4"` | 一致 | 2026-10-14 修正：原为 `MinHeight=26` / `MaxHeight=180` / `Padding="0"` |
| 发送按钮 `.send-btn` | `34×34`（`--send-size`）；`border-radius:999px`；bg `accent`；禁用 `opacity:.45` | `Controls:514` `sendBtn`；`Main:366` | `Width/Height=34`；`CornerRadius=999`；`CoaxAccent`；禁用 `Opacity=0.45` | 一致 | 2026-10-19：`17` → `999`，补 `:disabled` 0.45 与 `:pointerover` 的 `CoaxSendHover`（accent 84% + #fff） |
| composer 工具条 `.composer-toolbar` | `padding:2px 10px 8px`；`justify-content:space-between`；`gap:8px`；内含附件钮 + `select.header-select` + ContextDonut + 复核盾牌 + 发送/停止 | `Controls:1516` `composerToolbar`；`Main:522` | `Padding="10,2,10,8"`；`Grid ColumnDefinitions="*,Auto"`；两段 `StackPanel Spacing=8` | 一致 | 2026-10-19：工具条落地（此前无）；发送/停止从输入行右侧移入本排 |
| composer 下拉箭头 `--select-chevron` | `background-image` 12×12 内联 SVG：`M3 4.5 L6 7.5 L9 4.5`、stroke `#81858C`、宽 1.5、圆头圆角；`background-position:right 4px center` | `Controls:1577` `selectChevron`；`CoaxIcons.axaml` `GeoSelectChevron`；`Main:537,545,1049` | `Width/Height=12`；`Stretch=None`；`Stroke=CoaxSelectChevron(#81858C)`；`StrokeThickness=1.5`；`StrokeLineCap/Join=Round`；`Margin="0,0,5,0"`（= 4px + 1px 边框） | 一致 | 2026-10-19：Fluent 模板箭头 `PathIcon#DropDownGlyph` 实测 `[0,0 0x0] hidden`；选中/内容对齐、`pad=8,0,20,0` 与 nx 相同 |
| 下拉字段宽度 | `select.header-select{max-width:170px}`，无 `min-width`（原生 select 按最宽选项定宽） | `Controls:1520` `headerSelect`；`Controls:666` `chSelect` | `MinWidth=0`；`MaxWidth=170`（`chSelect` 120） | 一致 | 2026-10-19：去掉固定 `MinWidth=104/86`；实测 `headerSelect 103x28`、`chSelect 101x26`（同一组选项、不同字号） |
| 按下反馈 `.icon-btn:active` / `.send-btn:active` | `transform:scale(.94)` | `Controls:1499` / `Controls:1506` | `RenderTransform = ScaleTransform(0.94)`；`RenderTransformOrigin="50%,50%"` | 有差异 | 无头取证触发不了 `:pressed`，只验证到「XAML 编译期解析通过」 |
| 额度条 `.usage-bar` / `.usage-fill` | `140px × 5px`；`border-radius:999px`；bg `fg 16%` + `inset 0 0 0 1px fg 8%`；fill 渐变 `accent 70%×running → accent` | `Controls:534` `usageBar`；`Controls:541` `usageFill`；`Palette:185` | `Width=140`；`Height=5`；`CornerRadius=999`；`CoaxFg16`；`BoxShadow=CoaxUsageBarShadow`（按主题算的 `inset 0 0 0 1 fg 8%`）；`CoaxUsageBrush`=`Mix(Running,Accent,0.7)→Accent` | 已删除 | 2026-10-19：参考截图的 composer 里没有进度条，Coax 也不再画（`Border.usageBar` / `usageFill` / `CoaxUsageBrush` / `CoaxUsageBarShadow` 全仓无残留），额度改走页头 `.usage-pill` 胶囊 |
| 额度区 `.usage-strip` | `padding:4px 12px 6px`；`gap:8px`；`font-size:11px`；`font-variant-numeric:tabular-nums` | `Main:351`；`Controls:491` `usageText` | `Grid Margin="12,4,12,6"`；`FontSize=11` | 一致 | — |
| 额度胶囊 `.usage-pill` | `height:28px`（`--control-h`）；`padding:0 8px`；`border-radius:8px`；`font-size:11`；`.`usage-fill-dot` `7×7` | `Controls:1412` `usagePill`；`Main:294` | `Height=28`；`CornerRadius=8`；`FontSize=11`；`Ellipse.usageDot 7×7`（running 色） | 一致 | 2026-10-19：额度胶囊落到页头右侧（`_x.ai/billing` 的周额度 + 重置倒计时），与参考截图的次要元信息同排 |
| 计划胶囊 `.plan-bubble` | `height:28px`；`padding:0 10px`；`border-radius:999px`；border `purple 45%`；bg `purple 12%`；`font-size:11`/600 | `Controls:636` `planPill`；`Controls:646` | `Height=28`；`Padding="10,0"`；`CornerRadius=999`；`CoaxPurpleBorder`(45%)；`CoaxPurple13`(13%)；FontSize=11/SemiBold | 一致 | 底色 13% vs 12%；Coax 无 8px backdrop 模糊 |
| 计划胶囊锚点 `.plan-bubble-wrap` | `top:12px`；`right:14px`；`left:14px`；`align-items:flex-end` | `Main:295` | `Margin="0,12,14,0"`；`HA=Right`；`VA=Top` | 一致 | nx 的 `.below-earlier{top:52px}` 变体 Coax 未实现 |
| 计划清单 `.plan-row` | `padding:8px 12px 10px`；`border-radius:6px`；border `purple 32%` + **左边 3px purple 85%**；bg 渐变 `purple 7% → transparent 46%` 叠 `fg 3%` | `Controls:718` `planRow`；`Controls:730` `planRail`；`Main:179`；`Palette:173` | `Padding=0`（内容层 `Margin="12,8,12,10"`）；`CornerRadius=6`；`BorderThickness="0,1,1,1"` + `CoaxPurpleBorder32`；`Grid ColumnDefinitions="3,*"` 内 `Border.planRail`（`CoaxPurple85`，`CornerRadius="5,0,0,5"`）；`CoaxPlanBrush` | 一致 | 2026-10-14 第二轮：补齐左侧 3px 紫轨（原来四边均 1px）。实测 `Border.planRow [0,1 1164x135]` + `Border.planRail [0,0 3x133]` |
| 计划标题 `.plan-title` | `10.5px`/700；uppercase；`letter-spacing:.06em`；purple 80% | `Controls:734` `planTitle`；`Main:182` | `FontSize=10.5`；`Bold`；`CoaxPurple80` | 一致 | 2026-10-14 第二轮：`CoaxPurple`(100%) → `CoaxPurple80`。字距与 uppercase 未设 |
| 计划计数 `.plan-count` | `padding:1px 8px`；`border-radius:999px`；bg `fg 9%`；`font-size:10`/600 | `Controls:677` `planCount`；`Main:183` | `Padding="8,1"`；`CornerRadius=999`；`CoaxFg09` | 一致 | — |
| 计划勾选框 `.plan-box` | `12×12`；`border-radius:3px`；`margin-top:3px`；`border:1px solid fg 28%`；doing=`running 62%` 边 + `running 16%` 底；done=`ok 65%` 边 + `ok 20%` 底 | `Controls:757` `planBox` | `Width/Height=12`；`CornerRadius=3`；`Margin="0,3,0,0"`；`BorderBrush=CoaxFg28`；`.doing`=`CoaxRunning62`/`CoaxRunning16`；`.done`=`CoaxOk65`/`CoaxOkBg20` | 一致 | 2026-10-14 第二轮：边框 14% → fg 28%，并补齐 doing/done 的边底色（原 doing 用 purple 13%、done 用 ok 18%）。nx 的 doing 内点与 done 对勾由字形承担 |
| 计划项文本 `.plan-list` / `.plan-text` | `font-size:12.5px`；`line-height:1.5` | `Controls:668` `planText`；`Main:196` | `FontSize=12.5`；`TextWrapping=Wrap` | 一致 | — |
| 变更条容器 `.changes` | `padding:8px 12px`；`border-top:1px solid line`；渐变 `90deg, ok 8% → transparent 45%` 叠 `panel 92%`；`box-shadow:0 -6px 16px #0000001f`；`max-height:180px` | `Controls:401` `changes`；`Main:305`；`Palette:161` | `Padding="12,8"`；`BorderThickness="0,1,0,0"`；`CoaxChangesBrush`(ok 8%→45%)；`BoxShadow="0 -6 16 #0000001f"` | 一致 | max-height 差异见下一行 |
| 变更列表高度 | 容器 `max-height:180px; overflow:hidden` | `Main:320` | `ScrollViewer MaxHeight="134"` | 一致 | 2026-10-14 修正：原 150。134 = 180 − 上下 padding(8×2) − 标题行(24) − Spacing(6)，实测标题行 24（`Grid [0,0 1156x24]`） |
| 变更图标 `.changes-icon` | `20×20`；`border-radius:5px`；bg `ok 18%`；色 ok | `Controls:409` `changesIcon`；`Main:309` | `Width/Height=20`；`CornerRadius=5`；`CoaxOkBg18` | 一致 | — |
| 变更标题 `.changes-title` | `font-size:12px`/650；flex:1 | `Controls:424` `changesTitle`；`Main:312` | `FontSize=12`；`SemiBold` | 一致 | — |
| 变更行 `.change-row` | `padding:6px 8px`；`border-radius:8px`；bg `fg 4%`；border `fg 7%` | `Controls:430` `changeRow`；`Main:323` | `Padding="8,6"`；`CornerRadius=8`；`CoaxChangeBg`(4%)/`CoaxChangeBorder`(7%) | 一致 | — |
| 文件徽标 `.file-badge` | `20×20`；`border-radius:5px`；`font-size:10`/700；mod=`warn 18%`、new=`ok 18%` | `Controls:484-506` `fileBadge`；`Main:326` | `Width=20`；`Height=20`；`CornerRadius=5`；`FontSize=10`/Bold；mod=`CoaxWarnBg18`、new=`CoaxOkBg18`（字色 warn/ok） | 一致 | 2026-10-14 修正：原 `Width=34`、`FontSize=9`、底色 `CoaxChipBg` |
| 变更路径 `.change-path` | `font-family:mono`；`font-size:11px`；色 textLink | `Controls:512` `pathBtn`；`Main:328` | mono；`FontSize=11`；`CoaxLink` | 一致 | 2026-10-14 第二轮：11.5 → 11 |
| 增删计数 `.change-delta` | `font-size:11px`；mono；add=ok / del=err | `Controls:467` `delta`；`Main:332` | `FontSize=11`；mono | 一致 | — |
| 全部保留/撤销 `.mini-btn.keep` / `.mini-btn.undo` | `height:24px`；`padding:0 9px`；`border-radius:12px`；`font-size:11`；keep=ok 填充 16% / undo=err 填充 12%；hover ok 26% / err 22% | `Main:315`、`Main:316`；`Controls:392-422` `miniBtn` | `Height=24`；`Padding="7,0"`（`.changes .change-actions .mini-btn{padding:0 7px}`）；`CornerRadius=12`；`FontSize=11`/SemiBold；keep=`CoaxOkBg18`+`CoaxOkBorder`+`CoaxOk` 字色（hover `CoaxOkBg26`）；undo=`CoaxErrBg12`+`CoaxErrBorder`+`CoaxErr` 字色（hover `CoaxErrBg22`） | 一致 | 2026-10-14 修正：原用 `optionBtn`（`Height=28`、`Padding="12,0"`、`CornerRadius=14`、仅 reject 改字色）。新增资源键见 `Palette:144`（`CoaxOkBg18`）、`Palette:145`（`CoaxOkBg26`）、`Palette:148`（`CoaxErrBg12`）、`Palette:149`（`CoaxErrBg22`）、`Palette:150`（`CoaxErrBorder`） |
| 单行保留/撤销 `.mini-btn`（.changes 内） | `height:24px`；`padding:0 7px`（窄屏覆盖） | `Main:335`、`Main:338` | `miniBtn`：`Height=24`；`Padding="7,0"`；`CornerRadius=12` | 一致 | 2026-10-14 统一为与「全部保留/撤销」同一 `miniBtn` 样式 |
| 命令面板 `.suggest-palette` / `.start-menu` | 输入框上方 `bottom:calc(100%+6px)`；`max-height:240px`；`border-radius:12px`；项 `padding:6px 10px`（start-menu 5px 8px）/`radius:7px` | `Main:378`；`Controls:546` | 居中覆盖 `Width=620`、`MaxHeight=440`、`Margin="0,90,0,0"`；项 `rowBtn` `Padding="8,6"`、`CornerRadius=7` | 有差异 | 形态：输入框上方抽屉 vs 居中覆盖；尺寸 620×440 对应 nx 无固定值 |
| 会话历史 `.history-popover` | `top:calc(100%+4px)`；`right:8px`；`width:min(480px, 100%-16px)`；`max-height:60vh`；`border-radius:12px`；`padding:10px` | `Main:410`；`Controls:532` | 居中覆盖 `Width=560`、`MaxHeight=520`；`overlayCard` `CornerRadius=12`、`Padding=12` | 有差异 | 宽 560 vs 480；锚点：右上 popover vs 居中 |
| 历史行 `.history-main` / `.history-row` | 行 `border-radius:8px`；主按钮 `padding:6px 8px`；标题 12.5px；副行 11px | `Main:425`；`Controls:546` | `rowBtn` `Padding="8,6"`、`CornerRadius=7` | 有差异 | 内边距 8,6 vs 6,8；圆角 7 vs 8 |
| 历史行状态点 `.history-dot` | `7×7`；active=`ok` + 3px ok 16% 光环 | `Controls:2986` `Ellipse.historyDot`（`.active` 在 `Controls:2994`）；`Main:759`（历史弹窗）、`Main:1549`（会话标签） | 7×7；选中态走 `Classes.active` 两处接线 | 已对标 | 2026-10-19 复核 |
| 会话标签页 `.session-tab` | `padding:2px 8px`；`border-radius:999px`；`font-size:12`；`max-width:160px` | `Controls:2562` 起 `ItemsControl.sessionTabs`；`Main` 的 `.chRow2` | 见第七轮快照的 `00j`–`00o` 五拍 | 已对标 | 2026-10-19 复核：worker 头下方的会话标签行 |
| 设置面板 `.config-drawer` | 输入框上方 `bottom:calc(100%+6px)`；grid `repeat(auto-fill,minmax(160px,1fr))`；`gap:6px 12px`；`padding:10px 12px`；`max-height:260px`；`border-radius:12px` | `Main:656` | 居中覆盖 `Width=640`、`MaxHeight=560` | 有差异 | 形态不同；Coax 设置项无 160px 网格布局 |
| 设置项标签 `.config-label` | `font-size:10px`；uppercase；`letter-spacing:.05em`；`opacity:.5` | `Controls:380` `fieldLabel`；`Main:667,682` | `FontSize=12` | 有差异 | 12 vs 10 |
| 设置输入/下拉 `.config-input` / `select.header-select` | `height:28px`（`--control-h`）；`border-radius:8px`；`font-size:11px`；`max-width:110/170px` | `Controls:391` `TextBox.field`；`Main:668` | `CornerRadius=8`；`FontSize=12`；`Padding="8,5"`；`Slider Width=280` | 有差异 | 字号 12 vs 11；无统一 28px 高 |
| 模态卡 `.modal-card` | `width:min(420px, 100%)`；`border-radius:16px`；`padding:18px`；`.modal` 背景 `#000 48%` + blur 10px | `Controls:592` `overlayCard`；`Main:377`（遮罩） | `CornerRadius=16`；`Padding=18`；遮罩 `#0000007A`（48%） | 有差异 | 2026-10-14 第二轮：圆角 12 → 16、内边距 12 → 18、遮罩 45% → 48%。剩余：各面板宽度按内容自定（420 不适用），遮罩无模糊 |
| 权限/提问卡 `.permission-card` / `.elicitation-card` | `.elicitation-card` border `line 85%`，bg `panel` × `--chatacp-chrome-opacity-pct` 88%，backdrop blur 12 | `Controls:333` `card`；`Main:208`、`Main:235` | `CornerRadius=10`；`Padding="12,10"`；`Margin="12,2"`；`CoaxCardBg`(bg+accent 8%)/`CoaxCardBorder`(fg 14%)；`BoxShadow` | 有差异 | 底色配方不同（Coax 叠 accent 8%，nx 用 panel 88% + 页头玻璃） |
| 卡片选项按钮 `.option-btn` | `height:26px`；`padding:0 12px`；`border-radius:14px`；`font-size:12`/550；`border-color:fg 16%`；hover `fg 28%` | `Controls:372` `optionBtn`；`Main:222,265,266` | `Height=26`；`Padding="12,0"`；`CornerRadius=14`；`FontSize=12`；`BorderBrush=CoaxFg16` | 一致 | 2026-10-14 第二轮：高 28 → 26，边框色改为 fg 16% |
| 多步提问导航 `.elic-dots` / `.elic-progress` / `.elic-marker` | dot `18×18`；marker `15×15`；`.elic-body{max-height:min(46vh,420px)}`；progress 胶囊 | `Controls:3500` `Border.elicProgress`、`Controls:3515` `ItemsControl.elicDots`、`Controls:3530` `Button.elicDot`、`Controls:3663` `Border.elicMarker`；`App.axaml:334-353`、`App.axaml:388` | dot 环 `Border.elicDotRing`；状态变体 `elicDotAnswered` / `elicDotCurrent`；progress 用 `elicProgressText` | 已对标 | 2026-10-19 复核：`00c`–`00f` 四拍覆盖两步提问与作答 |
| 工作台容器 `.workers-layout` | `grid-template-columns:248px 1fr`，整屏 app（DOM 侧 `.next-app.workers-app`）；折叠 `56px 1fr`；≤720px `200px 1fr` | `Main:485`（整屏壳）；`Main:511`（`Grid ColumnDefinitions="248,*"`） | 整屏：`CornerRadius=0` + `HorizontalAlignment/VerticalAlignment=Stretch`（无 `Width`/`MaxHeight`）；Workers 页签左栏固定 248、右栏自适应 | 一致 | 2026-10-14 修正：原为 `Width=880`、`MaxHeight=620`、居中弹窗。折叠态（56px）与 720px 断点未实现；页签内容区仍多一层 `TabControl`（nx 用左导航切换 worker 会话）。WCI / 旁观 / VPN / 自动化 四页签为 nx 无对标源的 Coax 聚合视图 |
| 工作台左侧导航 `.workers-nav` | `padding:8px 8px 12px`；`border-right:1px solid line 82%`；bg `panel 82%`（+ backdrop 模糊）；品牌行高 48px | `Main:512`（`Border.workbenchNav`）；`Controls:601-613`；`Palette:134-135` | `Padding="8,8,8,12"`；`BorderThickness="0,0,1,0"`；`CoaxLine82`；`CoaxNavBg`（panel 82% 叠页面底色） | 一致 | 2026-10-14 新增。Avalonia 无 `backdrop-filter`，用预混色近似 nx 的 `chrome-opacity-pct` 82% 毛玻璃 |
| 工作台导航项 `.nav-item` | `min-height:56px`；`padding:12px 14px`；`border-radius:10px`；选中左 2.5px duty 色轨 | `Main:518,546`；`Controls:546` | `rowBtn` `Padding="8,6"`；`CornerRadius=7` | 有差异 | 行高 56 vs 自适应；圆角 10 vs 7；无 duty 色轨 |
| 导航标题 `.nav-title` | `font-size:11px`/650；uppercase；`letter-spacing:.05em` | `Controls:380` `fieldLabel`；`Main:507` | `FontSize=12`；`SemiBold` | 有差异 | 12 vs 11 |
| worker 头像 `.row-avatar` / 状态点 `.row-dot` | `28×28`；dot `8×8`（starting/running/perm/err/done 五态） | `Controls:2562` `Border.rowAvatar`、`Controls:2591` `Ellipse.rowDot`；`Main:1103`、`Main:1106`；头部头像 `Main:1260` `rowAvatar headAvatar` | 头像 28×28 + dot 8×8；五态类 `rowDot.starting/running/perm/err/done`（`Controls:2598-2618`） | 已对标 | 2026-10-19 复核：worker 导航行与 worker 头两处 |
| 折叠 rail `.rail-new` / `.rail-worker` / `.rail-avatar` / `.rail-dot` | `36` / `36` / `28` / `8`（px） | `Controls:1401` `Button.railAdd`、`Controls:1437` `Button.railWorker`、`Controls:1458` 选中态；`Main:999`、`Main:1011`；折叠开关 `WorkbenchNavCollapsed` | 折叠态为 56px 轨（`Button.railAdd` 36 高全宽 + `Button.railWorker` 行） | 已对标 | 2026-10-19 复核：折叠轨与其两枚按钮均存在；720px 断点仍未实现，见「有意替代与未生效台账」 |
| duty 徽标/胶囊 `.duty-badge` / `.duty-pill` | badge `padding:0 6px`、`radius:999px`、`font-size:10`/600；pill `height:28px`、`radius:999px`、`font-size:12` | `Controls:2621-2666` `Border.dutyBadge`；`Main:1131`（导航行）、`Main:1264`（worker 头） | badge：`Padding="6,0"`、`CornerRadius=999`、FontSize 10 / SemiBold；四变体 `designer` / `developer` / `reviewer` / `auto` | 已对标 | 2026-10-19 复核：徽标落在导航行第二行与 worker 头；duty 下拉保留用于改派 |
| 创建 worker 按钮 `.btn-create` | 全宽 accent 填充、`font-weight:600` | `Main:512`；`Controls:361` | `Button.optionBtn Content="创建"` | 有差异 | Coax 用描边 `optionBtn`，非 accent 实心主按钮 |
| workflow 编辑器 `.wf-editor` / `.wf-gutter` | editor `min-height:200px`、`radius:10px`；gutter `flex:0 0 44px`、mono 12、`line-height:1.55` | `Main:1596` `Border.wfEditor`、`Main:1598` `Border.wfGutter` + `wfGutterText` | 编辑器外框 + 44px 行号槽（`ScriptGutterText`） | 已对标 | 2026-10-19 复核 |
| workflow 运行输入 `.wf-run-input` | `min-height:38px`；`max-height:120px`；虚线边；`radius:8px` | `Main:1614` `TextBox.wfRunInput` | 高 38 / 上限 120 / 虚线边 / 圆角 8 | 已对标 | 2026-10-19 复核：`01b-wf-running` / `01c-wf-stopped` 两拍 |
| workflow 运行按钮 `.wf-run-btn` | `height:26px`；`padding:0 14px`；`border-radius:14px`；bg accent；`.is-resume`=warn | `Main:1618` `Border.wfRunWrap` + `Main:1619` `Button.wfRunBtn` | 26 高、accent 实心、圆角 14；`Classes.isResume` 走 warn（绑 `IsRunPaused`） | 已对标 | 2026-10-19 复核 |
| workflow 状态徽标 `.wf-status-chip` / `.wf-phase-pill` / `.wf-step-badge` | chip `padding:2px 10px`、`radius:999px`、11px/600；phase pill `radius:12px`、11px/600；step badge `radius:999px`、10.5px、dot 6×6 | `Main:1515` `Border.wfChip` + `wfChipDot`；`Main:1525` `Border.wfPhasePill`；`Main:1580` `Border.wfStepBadge` + `wfStepDot` | chip 圆角 999 / 11px-600；phase pill 圆角 12；step badge 999 + 6×6 dot | 已对标 | 2026-10-19 复核 |
| workflow 日志/结果 `.wf-log` / `.wf-result-box` | log：mono 11、`line-height:1.6`、`max-height:170px`、`min-height:34px`、`radius:6px`；result：`radius:6px`、`padding:6px 10px` | `Main:1632` `Border.wfLog` + `wfLogEmpty` / `wfLogLine`；`Main:1649` `Border.wfResult` | log：mono 11 / 行高 1.6 / min 34 / max 170 / 圆角 6；result：圆角 6、内边距 `6,10` | 已对标 | 2026-10-19 复核 |
| WCI 视图 | nx 无 WCI 界面；样式表中仅出现路径字符串 `.wci/workflows`（workflow 保存位置选项） | `Main:575` | `TabItem Header="WCI 视图"`（wci_search/outline/extract/related 输出） | 未对标 | Coax 独有视图，nx 无对标源 |
| 旁观 | nx 无旁观界面；最接近的是 `.spine-row[data-variant=subagent] .spine-bead{color:purple;border 50%}` | `Main:613` | `TabItem Header="旁观"`（`SpectatorRow` 只读镜像列表） | 未对标 | Coax 独有，nx 无对标源 |
| VPN | nx 样式表中 `vpn`/`VPN`/`proxy`/`mihomo`/`tunnel` 全为 0 命中 | `Main:643`；`Views/VpnPanel.axaml` | `TabItem Header="VPN"`（`VpnStatusText`/`AutomationText`） | 未对标 | Coax 独有，nx 无对标源 |
| Inspector `.ins-*`（`#ins-root`） | `.ins-header{gap:10;padding:8px 12px;border-bottom:1px line;bg panel}`；`.ins-layout{230px 1fr}`；`.ins-nav{右边线 1px line 82%;padding:8px;gap:2px}`；`.ins-nav-item{padding:7px 9px;radius:7px;选中 = accent 12% 底 + accent 32% 边}`；`.ins-card{padding:8px 12px;radius:10px;bg panel-alt 55%}`；`.ins-usage-bar{flex:1;height:6px;radius:999;bg fg 9%}`；`.ins-status-dot{8×8}`；`.ins-timeline{min-height:120px;radius:10px}`；`.ins-step-pill{padding:2px 10px;radius:999}`；标题 "Inspector" | `Main:535`（整屏壳）、`Main:649`（用量条）；`Controls:1634-1999`（ins 样式）；`VM:2171` / `VM:2277`（通道与详情）；`VM:22`（WireLine）、`VM:817`（OnWire） | 整屏 `CornerRadius=0` + Stretch；`Grid ColumnDefinitions="230,*"`；左导航（状态点 + 标题 + 副标题 + 计数徽标）+ 详情（run-header / KV 卡 / 用量条 / 步骤胶囊 / 时间线 / footer / 空状态） | 已对标 | 2026-10-15 第四轮：由「居中覆盖 760×560 + 报文明细流 + 诊断日志两段」重构为 nx `#ins-root` 结构。通道 = 主会话 / 各 worker / 运行日志（`.ins-nav-item`）；剩余差异见「有意替代与未生效台账」 |
| 滚动到底 `.jump-bottom` | `30×30`；`border-radius:50%`；`right:14px`；`bottom:16px`；未读变体 `.has-unread` | `Controls:2221` `Button.jumpBottom`、`Controls:2253` `.hasUnread`；`Main:499-510` `Border.jumpWrap`；`VM:609` / `VM:615` | 30×30、圆角 15、`CoaxPanel78` 底 + 1px `CoaxLine90` 边；未读变体带 `JumpBottomText` | 已对标 | 2026-10-19 复核：`ShowJumpBottom` = 未到底 或 有未读 |
| 加载更早 `.load-earlier` | `padding:6px 10px`；`border-radius:8px`；`border:1px dashed line 90%`；`background:panel 55%` | `Controls` `Button.loadEarlier`；`Main:85`（外层 `Grid` + `Rectangle.dashed`） | `Padding="10,6"`；`CornerRadius=8`；`BorderThickness=0`（虚线由同尺寸 `Rectangle` 承担）；`CoaxPanel55` 底；`HorizontalAlignment=Stretch` + 内容居中 | 已对标 | 实测 `Button.loadEarlier [0,0 1140x29] r=8`（29 = 6 + 17 + 6）|
| 空状态 `.empty-state` / `.empty-art` | `max-width:360px`；`padding:28px 16px 40px`；art `156×156`；logo `.acp-mark{92×92}` | `Controls:684` `StackPanel.workerEmpty`、`Controls:696` `Panel.emptyMark`（`emptyMarkGlow` / `emptyMarkRing` / `emptyMarkGlyph`）；`Main:194` `StackPanel.viewerEmpty` | 空态族共用：72px 盒（环 70×70、1.5px 虚线、`CoaxFg30`；辉光 72×69 带 3.2s 呼吸）+ 品牌 mark；标题 15px SemiBold、说明 12px / 行高 19.2 / 最大宽 300 | 已对标 | 2026-10-19 复核：worker 空态（`00q`）、文件查看器空态（`11-filetree`） |
| 提示条 `.toast-item` | `padding:7px 12px`；`border-radius:8px`；`max-width:260px` | `Controls:2201` `Border.toastItem`；`Main:1860` `ItemsControl`（`Toasts`） | `Padding="12,7"`、圆角 8、`CoaxPanel92` 底 + `CoaxLine80` 边 + 投影、MaxWidth 260 | 已对标 | 2026-10-19 复核：`00b-copy-toast` 一拍 |
| 滚动条 `::-webkit-scrollbar` | `10px`；thumb `radius:8px`、`border:2px transparent` | `Main:76`（未定制样式） | Avalonia 默认滚动条 | 未对标 | Coax 未定制滚动条外观 |
| Markdown 代码块 `.code-block` / `.code-header` | `.code-block{border-radius:8px}`；`.code-header{padding:5px 10px}` | `Controls:588` `mdCode`；`Controls:596` `mdCodeLang` | `CornerRadius=8`；`Padding="10,8"`；lang `FontSize=10` | 有差异 | code-header 内边距 5,10 vs 块整体 10,8 |

---

## 关键差异清单（供优先回归）

下列 6 条原为 2026-10-14 首轮的「明显偏离」，同日晚间第二轮已按 nx 权威值收敛，逐条给出收敛后的数值与证据。状态以主表为准。

1. 气泡圆角与锚点角 —— **已收敛**。nx `.msg.user` / `.msg.assistant` 只有 `padding:9px 14px` 与 1px 边框、无 border-radius、满宽；Coax 现为 `Controls:122`（`Border.bubble` `CornerRadius=0`、`Padding="14,9"`）、`Controls:128`（user `HorizontalAlignment=Stretch`）、`Controls:134`（agent 同）。原 `Padding="9,14"`（横纵写反）、圆角 10、锚点角、`MaxWidth=560`、右对齐均已移除。证据：`docs/evidence/2026-10-14-grok-acp-spike/bubbles2/00-main.tree.txt` 中 `Border.bubble.user [0,0 1156x60]`、`Border.bubble.agent [0,0 1156x598]`，内容层 `StackPanel [15,10 …]`（= 14/9 + 1px 边框）。
2. composer 输入几何 —— **已收敛**。`Controls:554-563`（`MinHeight=34`、`MaxHeight=200`、`Padding="2,4"`）与 `Main:361`（`Grid Margin="10,6,10,2"` + 发送按钮 `Margin="8,0,0,0"`，即 nx 的 `gap:8px`）。证据：同目录 `00-main.tree.txt` 的 `Border.composerShell [16,760 1148x42]`、`TextBox#ComposerInput [0,0 1086x34]`（42 = 2 + 34 + 6）。
3. 变更条与其中按钮 —— **已收敛**。`Main:320` 列表 `MaxHeight=134`（= 180 − 16 padding − 24 标题行 − 6 Spacing）；`Controls:392-422` 新增 `Button.miniBtn`（`Height=24`、`Padding="7,0"`、`CornerRadius=12`、`FontSize=11`/SemiBold）与 `.keep`/`.undo` 变体（ok 18%/35%、err 12%/35%，hover 26%/22%），`Main:315-316`、`Main:335/338` 四个按钮改用该类。证据：`Border.changes [0,642 1180x89]`、`Button.miniBtn.keep [0,0 60x24]`（padding 7 + 1px 边框 → 内容 44）。
4. 文件徽标尺寸 —— **已收敛**。`Controls:484-506`：`Width=20`、`Height=20`、`CornerRadius=5`、`FontSize=10`/Bold，mod 用 `CoaxWarnBg18`、new 用 `CoaxOkBg18`（字色 warn/ok）。
5. 页头图标按钮 —— **已收敛**。`Controls:69-92`：`Width/Height=28`、`CornerRadius=999`、`BorderBrush=Transparent`、`Opacity=0.82`，hover 才显 `CoaxFg16` 边 + `CoaxFg09` 底。证据：`00-main.tree.txt` 中连续 9 个 `Button.iconBtn [n,0 28x28]`。
6. 工作台形态 —— **已收敛（形态）**。nx 是整屏两栏 app（`.Next-app.workers-app` + `.workers-layout{248px 1fr}` + `.workers-nav`）；Coax 现为 `Main:485` 整屏壳（`CornerRadius=0`、Stretch、无 `Width`/`MaxHeight`）+ `Main:511` `Grid ColumnDefinitions="248,*"` + `Main:512` `Border.workbenchNav`（`Padding="8,8,8,12"`、右边线 `CoaxLine82`、底 `CoaxNavBg` = panel 82%）。WCI / 旁观 / VPN / 自动化 四个 Coax 聚合页签保留在同一工作台内（nx bundle 中 WCI / VPN / mihomo / 旁观检索 0 命中）。仍存差异：nav 折叠态（56px）与 720px 断点未实现，页签条为 Coax 特有（nx 用左导航切换）。证据：`docs/evidence/2026-10-14-grok-acp-spike/workbench/01-Workers---Workflow.tree.txt`（`TabControl#WorkbenchTabs [0,78 1154x716]`、`ContentPresenter#PART_SelectedContentHost [12,0 1130x666]`、`Border.workbenchNav [0,0 248x658]`）；五个页签的内容根节点底边均等于内容宿主高 666，无裁切。

### 第二轮取证快照

| 项 | 路径 | 判据 |
|---|---|---|
| 工作台五页签 | `docs/evidence/2026-10-14-grok-acp-spike/workbench/` | `workbench-probe.ps1` RESULT: PASS（pass=15 fail=0）；`01-…tree.txt` 左栏 248×658、内容宿主 1130×666，`root.y + root.h = 666 = host.h` |
| 气泡 / 变更条 / 输入卡 | `docs/evidence/2026-10-14-grok-acp-spike/bubbles2/` | `Coax.Desktop.exe --mock --autorun … --auto-elicit 3 --shot … --shot-wait 50 --shot-exit`；几何见上 |


### 第三轮取证快照（2026-10-14 晚，零额度 mock）

本轮把判据从「数像素」升级为「读控件的实际渲染属性」：`--shot` 除 PNG 与几何 dump 外，
另为每个页签产出 `NN-<页签>.style.txt` —— 命中文末 `ProbedClasses` 的控件各占一行
（`bg` / `line` / `lw` / `r` / `pad` / `fs` / `font` / `fg` / `fill` / `hidden`）；
命中类名的容器，其内部未命中类名的 `TextBlock` 也一并记录，用来暴露「容器有样式、文字没前景」这类缺陷。

| 项 | 证据 | 实测值 |
|---|---|---|
| 会话流补充件 | `docs/evidence/2026-10-14-grok-acp-spike/bubbles9/00-main.style.txt` | `Button.loadEarlier r=8`（修正前 3）、`Button.msgCopy [1123,-7 20x20] r=6`、`Border.usagePill 241x28 r=8`、`ComboBox.headerSelect 110x28`、`Border.composerToolbar h=38` |
| 复制反馈与 toast | `bubbles9/00b-copy-toast.style.txt` | `Button.msgCopy.copied`、`Border.toastItem bg=#FF0F1A2B line=#FF6193B5 r=8` |
| 工作台左栏 | `bubbles9/01c-wf-stopped.style.txt` | `Button.rowBtn.navRow[.selected.dutyDeveloper] 231x44 r=8`、`Border.dutyRail.developer 3x44`（修正前 3x32）、`Border.rowAvatar 28x28 r=14`、`Ellipse.rowDot.done fill=#FF3FB950`、`Border.dutyBadge.designer line=#FF2F81F7` / `.developer line=#FF3FB950`、`Button.dutyPill[.selected] h=28 r=999` |
| workflow 面板 | `bubbles9/01b-wf-running.style.txt`（运行中）与 `01c`（完成） | `Border.wfChip.running line=#FF19417C` / `.done line=#FF205A31`、`Border.wfPhasePill 42x19 r=12`、`Border.wfStepBadge.done 89x18 r=999` + `Ellipse.wfStepDot fill=#FF3FB950`、`Border.wfEditor r=10`、`Border.wfGutter 44x130` + `TextBlock.wfGutterText 29x110`、`TextBox.wfRunInput h=38`、`Button.wfRunBtn 52x26 r=14`、`Border.wfLog` 内含 7 行 `TextBlock.wfLogLine`（`wfLogEmpty` 已隐藏） |

运行态数据取自引擎真实状态（`WorkflowRun` 的 `Status` / `CurrentPhase` / `Steps` / `Events`），
日志行形如 `17:26:44 phase 设计`、`17:26:46 agent agent developer (a2) starting`。

本轮由上述 style dump 定位并修掉的问题：

1. `Button.loadEarlier` 缺 `CornerRadius`，实测 3（nx `.load-earlier{border-radius:8px}`）→ 显式设 8。
2. `Border.toastItem TextBlock` 缺 `Foreground`，落到 Fluent 默认前景 → 设 `CoaxFg`。
3. `Border.dutyRail` 原先放在按钮内部，按钮内边距把轨压成 32px → 轨移到与按钮同尺寸的外层 `Grid`，实测 3x44（贴满）。
4. `Button.rowBtn.navRow` / `.navItem` 的圆角被 `Button.rowBtn` 的基础 `CornerRadius=7` 盖掉（Avalonia 按声明顺序取后者）
   → 在 `CoaxControls.axaml` 末尾重申 8 / 10，实测 8。
5. 工作台 workflow 列表恒空 —— 引擎 `WorkflowEngine.List()` 是「单活动项 0～1 条」语义（源码注释：当前编辑器 active），
   Coax 把它当列表源头。改用 `Catalog()`（只 readdir + stat，扫 global / workspace 两个库根）。
6. 库脚本打不开 —— `WorkflowEngine.Select` 的容错分支要求引用**不含冒号**（`!workflowId.Contains(':')`），
   而 `Catalog().ScriptFile` 是 `global:stem` 形式 → 改为按 stem 打开，并回填引擎 workflowId
   （运行态快照与 `Run()` 都以它为键）。
7. 「选中失败 / 运行失败」看不见 —— 反馈文本原先放在 `IsVisible="{Binding HasWorkflowRun}"` 的容器里，
   失败时连容器一起隐藏 → 反馈文本改单独一行常显。

### 第四轮取证快照（2026-10-15，零额度 mock）

Inspector 的通道数据是**真实报文明细**：主会话取自 `AcpClient.WireTap`，worker 通道取自本轮新增的
`WorkerPool.Wire`（接在 `WorkerPool.Hook` 里），「运行日志」通道取自 `AddLog` 的诊断事件。
`--shot` 流程依次点火五个态：空状态 → worker 通道 → 主会话通道 → 运行日志通道 → 清空通道。

| 项 | 证据 | 实测值 |
|---|---|---|
| 空状态（nx `.ins-empty`） | `docs/evidence/2026-10-14-grok-acp-spike/bubbles13/06-ins-empty.style.txt` | `StackPanel.insEmpty [298,332 317x64]`（居中、max-width 360）、`TextBlock.insEmptyTitle fs=15 fw=DemiBold fg=#FFEDF4F7`、`DockPanel.insRunView hidden`、四个 `Button.insNavItem` 均无 `.selected` |
| 通道导航 | `bubbles13/07-ins-worker.tree.txt` | `Border.insNav [0,0 230x729]`；`Button.insNavItem [0,0 213x50]`（`r=7`、`pad=9`）；`Ellipse.insStatusDot.done 8x8 fill=#FF3FB950`；`Border.insBadge 26x16 r=999 line=#FF6DA3C8`；标题 fs=12、副标题 fs=11 muted |
| 详情 + 用量条 | `bubbles13/07-ins-worker.tree.txt`、`.style.txt` | `DockPanel.insRunView [12,10 888x709]`；`Border.insCard [0,45 888x132] r=10 bg=#FF0F1C2C line=#FF679BBF` + 5 行 `Grid.insKv`；`Border#InsUsageBar.insUsageBar [58,6 559x6] r=999 bg=#FF1C222C`，`Border.insUsageFill [0,0 51x6] bg=#FF2F81F7`（559 × 额度 9%） |
| 步骤胶囊 + 时间线 | `bubbles13/08-ins-session.style.txt`、`.tree.txt` | 8 个 `Border.insStepPill[.running]`（142x22 ~ 219x22，`r=999`）；`Border.insTimeline [0,275 888x392] r=10`；`Grid.insEventRow(.phase/.error) [10,3 866x64]` + `TextBlock.insEventTime 52x13`（mono 11）+ `Border.insEventBadge 23x16` + `TextBlock.insEventMsg 775x64` |
| 空时间线 + 底部反馈 | `bubbles13/10-ins-cleared.tree.txt`、`.style.txt` | `Rectangle.insDashed [0,0 866x446] stroke=#FF272D37`（fg 14% 虚线）、`TextBlock.insTimelineEmpty [385,214 96x17]`（居中）、`TextBlock.insFooterNote [780,4 108x17] fg=#FF3FB950 fs=12` |
| 可见文本（OCR 复核） | `bubbles13/08-ins-session.png`、`10-ins-cleared.png` | 「Inspector」「·就绪」「4 通道 · 190 条报文」「通道概况 / 通道 session / 报文 58 条（上行 13 · 下行 49）/ 错误 / 归档 未启用（未设 --wire-log 目录）」「SuperGrok · 已用 9% · 周额度 · 4.0 天后重置」「清空 / 复制时间线 / 打开归档」「已清空该通道的报文」「该通道还没有报文」 |

本轮由取证定位并修掉的问题：

1. `SelectedInsChannel` 变化没有挂 `OnSelectedInsChannelChanged` → 选通道后详情不重建，
   实测 `DockPanel.insRunView hidden` + `StackPanel.insEmpty` 常显；补上后 `insRunView 888x709` 正常。
2. `.ins-timeline-more` 的 `BorderThickness` / `BorderBrush` 写在 `TextBlock` 上、`.ins-footer-note` 的 `FontSize`
   写在 `Border` 上 → 改为 `Border.insTimelineMore > TextBlock` 与只保留 `TextBlock.insFooterNote`。
3. 设了 `--wire-log` 时 Inspector 收不到报文 —— `StartAsync` 先 `Hook(session)`（Hook 内按 `_wireLog` 是否就绪
   决定要不要同时落盘）再建 `WireLogRecorder`，随后又整段覆盖 `session.WireTap`。改为先建归档器再 `Hook`。

### 第五轮取证快照（2026-10-15，零额度 mock；批次 4b）

本轮三块：多步提问（`.elic-*`）、工具批分组（`.tool-row--batch`）、worker 多会话标签页（`.session-tabs`）。

多步提问 —— mock 的 `elicitation/create` 连问两题（单选题 + 多选项），`--auto-elicit` 自动作答到收口。
改 1 处：`MainWindowViewModel` 的题序、dots、进度、逐题答案回填全部接上。

| 项 | 证据 | 实测值 |
|---|---|---|
| 卡片与进度 | `bubbles16/00d-elicit-q2.style.txt` | `Border.card.elicitationCard [12,2 1140x331] r=10 pad=12 line=#FF272D37`；`Border.elicProgress [1005,0 109x19] r=999 bg=#FF132232 line=#FF244258`、`TextBlock.elicProgressText fg=#FF4F91B8 fs=11 fw=DemiBold`（「2/2」） |
| dots | `bubbles16/00f-elicit-answered.style.txt` | `ItemsControl.elicDots [0,52 1114x26]`；`Border.elicDotRing(.elicDotRingCurrent) [0,0 22x22] lw=2 r=999 line=#FF1D3548`；`Button.elicDot [2,2 18x18] r=999`；已答 `bg=#FF1A2F42 line=#FF4F91B8`、当前 `bg/line=#FF4F91B8` |
| 选项与被选项 | `bubbles16/00e-elicit-option.style.txt` | 普通：`Button.elicOption [0,0 1112x46] r=12 pad=9 line=#FF2C323C` + `Border.elicMarker 15x15 r=999 lw=1.5 line=#FF51575F`；被选：`bg=#FF152738 line=#FF4F91B8`、marker 实心、`Border.elicStrip [1,1 3x44] bg=#FF4F91B8`、`TextBlock.elicOptionLabel fg=#FF4F91B8 fw=Bold` |
| 输入题 | `bubbles16/00c-elicit-q1.style.txt` | `TextBox.elicInput [0,38 1114x32] r=8 line=#FF6DA3C8`；`StackPanel.elicNav` 内 `Button.optionBtn.elicNavBtn 54x26 r=14`（「上一题」`.:disabled`、「下一题」）；底部 `Button.optionBtn` 「跳过」+ 主按钮 |

工具批分组 —— 连续 ≥2 条 read/list/search/fetch（view 族）或 execute（exec 族）合并成一行摘要。

| 项 | 证据 | 实测值 |
|---|---|---|
| 摘要行 | `bubbles16/00g-tool-batch.style.txt` | `Button.toolSummary.batchSummary [0,0 1080x18] r=7 fs=10.5 font=Cascadia Mono`、`TextBlock.batchChevron [84,3 6x12] fg=#FF617080`；文案「查看 3 个文件」/「执行 2 条命令」（`00i-exec-batch`） |
| 展开列表 | `bubbles16/00h-tool-batch-open.style.txt`、`00i-exec-batch.style.txt` | `ItemsControl.toolBatchList [0,20 1129x54]`（3 行）、`[0,20 1129x36]`（2 行）；每行 `Grid.toolBatchItem [0,0 1129x18]` + `Border.bead.batchBead.read [2,2 15x15] line=#FF19417C` / `.batchBead.execute line=#FF1F5530` + `TextBlock.toolLabel.batchLabel fs=11 fg=#FF91A6B8` |

worker 多会话标签页 —— 一条 stdio 连接上跑多个 `session/new`，`FocusSession` 切焦点。

| 项 | 证据 | 实测值 |
|---|---|---|
| 标签条 | `bubbles20/00j-session-tabs.style.txt` | `ItemsControl.sessionTabs [0,34 858x27]`（单标签时带 `.:singleitem` 类）；活动 `Button.sessionTab.active [0,0 140x23] bg=#FF132232 line=#FF2F5670 lw=1 r=999 pad=8 fs=12`、label `[0,0 122x17] fg=#FF4F91B8 fs=12 fw=DemiBold` |
| 新会话 | `bubbles20/00k-session-tabs-new.style.txt` | 集合重建（`.:singleitem` 消失）：第二个 `Button.sessionTab [0,0 148x23] bg=#00FFFFFF line=#FF272D37`、label `fg=#FF91A6B8 fw=Normal` 并截断到 130；焦点落到新会话（`.active [0,0 40x22]`） |
| 切回焦点 | `bubbles20/00l-session-tab-focus.style.txt` | active 回到第一个标签（`140x23`、accent 字色 DemiBold），第二个变 `41x22`、muted/`Normal` |

本轮由取证定位并修掉的问题：

1. 会话标签文字溢出 —— `bubbles17` 里 `Button.sessionTab [0,0 160x23]` 内的 label 宽到 `378x17`，nx 的 `overflow:hidden;text-overflow:ellipsis` 未等效。修法：`Button.sessionTab` 加 `ClipToBounds`、label 加 `MaxWidth=130`；`bubbles18` 复核为 `148x23` + `130x17`。
2. 标签字色不跟按钮 —— `bubbles18` 里 active 标签的 label 仍是 `fg=#FFEDF4F7`（fg）：`Controls` 第 16 行的全局 `TextBlock` 样式按类型命中，覆盖了从 `Button` 继承来的字色。修法：`TextBlock.sessionTabLabel` 显式设色并补 hover / active 两条；`bubbles19` 复核 active 为 `#FF4F91B8` + `DemiBold`。
3. 标签 active 底色不生效 —— `Controls` 里曾存在**两块** `Button.sessionTab` 样式，后一块把 `Background` 设回 `Transparent`，同属性按声明顺序后者生效，`bubbles19` 的 dump 里 `.active` 一直是 `bg=#00FFFFFF`。修法：删掉重复块，`.active` 的 `Background=CoaxAccent16` 成为唯一声明；`bubbles20` 复核 `bg=#FF132232`（= accent 16% 叠页面底色）。

### 第六轮取证快照（2026-10-15，零额度 mock；批次 4c）

本轮补上 nx 右栏的主体：worker 会话视图（`.worker-view` = 头 → 会话标签 → transcript → composer），
并把右栏改成 nx 的「主视图二选一」（选中 worker 看会话流，选中 workflow 看编辑器，等价 `setMainMode("editor")`）。

前置改动：会话流行模板从 `MainWindow` 的 `ItemsControl.DataTemplates` 提升到 `App.axaml` 的
`Application.DataTemplates`（19 个模板，主会话与 worker 会话共用一套；`App.axaml` 需补
`xmlns:vm` / `xmlns:svc` / `xmlns:ctl`）。提升前后 `00-main.tree.txt` 逐行一致（均 525 行），
即主会话渲染未受影响。

| 项 | 证据 | 实测值 |
|---|---|---|
| 视图骨架 | `bubbles23/00m-worker-transcript.style.txt` | `Grid.workerView [0,10 858x636]`（`.worker-view{padding:10px 0 0}` → 顶距 10）、`StackPanel.workflowView hidden` |
| transcript 容器 | 同上 | `Border.workerTranscript [14,61 830x467]`（`.worker-view>:not(.composer)` 的左右 14px 内边距）、`bg=RadialGradientBrush`（== nx `radial-gradient(ellipse 80% 40% at 50% -10%, accent 6%, transparent 70%)`） |
| 会话流内容 | 同上、`00o-worker-session-back.style.txt` | 一条投递后长出真实行：`Border.bubble.user [0,0 822x80]`、`Border.bubble.agent [0,0 822x602]`（内含思考/计划/工具/回复）、4 条计划行（`TextBlock.planTitle` + `body.planText.done`/`.planText`）、两枚 `Button.toolSummary.batchSummary` |
| composer | `bubbles23/00m-worker-transcript.tree.txt` | `Border.composerShell [10,8 838x86]`、`TextBox.composerInput [0,0 818x34]`、`Button.sendBtn [784,0 34x34]`（数值与主输入卡同一套样式） |
| 会话分流 | `00m` / `00n` / `00o` | 会话 1 活跃时 label `122x17 fg=#FF4F91B8 fw=DemiBold` 且有 4 条 822 宽行；切到会话 2 后 label `22x16`、`822x` 行 0 条、`StackPanel.workerEmpty [370,286 117x18]` 转为可见（`fs=13 fg=#FF91A6B8`）；切回会话 1 后 4 条行原样回来 |
| 模式互斥 | `bubbles23/01-Workers---Workflow.style.txt` | 与 `00m` 相反：`Grid.workerView hidden`、`StackPanel.workflowView` 可见（`Border.wfEditor [0,187 858x132]`、`TextBox.wfRunInput [0,0 800x38]`） |

数据面：`WorkerPool` 的记录按会话分流（`MessagesBySession`，`Messages(workerId, localId)` 只回该会话；
聚合的 `Snapshot` 语义不变），plan 更新额外解析出 `WorkerPlanEntry`（content/status/priority），
让 worker 会话流里的计划行能显示真实勾选态。

### 第七轮取证快照（2026-10-15，零额度 mock；批次 5a）

本轮补上 nx 的头部下拉与两个节头，并修掉头部可见性谓词。

- 头部结构：`Border.workerHead`（nx `.worker-head.ch-head`：列向、gap 4、padding 8/12、底边 1px line 70%、
  下外边距 8）+ `Grid.chRow1`（gap 8：头像 → 名字 → duty 徽标 → 会话概要 → 撑杆 → `.ch-select` → mini-btn）
  + `ItemsControl.chRow2`（会话标签）。`.run-name` / `.run-meta` 用 nx 原语数值（与 inspector 的
  `.ins-run-name` / `.ins-run-meta` 同源，故两处一致）。
- 节头：左栏 `Workers`、workflow 面板 `Workflows` 各一枚 `.section-head`（标题 13px/500 + `.section-count`
  11px muted，右侧 `.nav-title-actions` 槽位放只读说明「仅 developer 可写」）；worker 列表为空时出
  `.nav-empty`（nx 原文「暂无 Worker（Primary create/send 会自动创建或复用）」）。
- 可见性谓词修复：头部原先绑 `IsVisible="{Binding HasSelectedWorker}"`，而 `HasSelectedWorker` 是
  `[RelayCommand(CanExecute = ...)]` 用的**方法**（`MainWindowViewModel.cs:2399`）。Avalonia 12.1.4 的绑定
  表达式节点只有属性/命令类（按 `Avalonia.Data.Core.ExpressionNodes` 反射枚举：`PropertyAccessorNode` /
  `ArrayIndexerNode` / `MethodCommandNode` … 无方法调用节点），且方法名不会产生变更通知；本轮改为真实属性
  `WorkerHeadVisible`（在 `OnSelectedWorkerChanged` 里通知）。
- 说明：旧绑定失效的画面本轮未单独复现（改法先于取证），`00q` 实测的是改后的行为。
- 模型下拉的口径与主会话 `headerSelect` 一致：候选 = 会话上报的 `availableModels`（显示 `name ?? modelId`），
  用户切换时按名字换回 `modelId` 再发 ACP `session/set_model`；无候选时只显示当前模型。
- 取证口径扩充：`.style.txt` 里 `TextBlock` 多出 `text=`、`ComboBox` 多出 `sel=` / `items=`（压掉换行、截断
  48 字），并新增 `00p`（切模型）/ `00q`（清空选中）两拍。

| 项 | 证据 | 实测值 |
|---|---|---|
| 头部容器 | `bubbles24/00m-worker-transcript.tree.txt`、`.style.txt` | `Border.workerHead [0,0 858x76]`（满宽）、`line=#FF5682A1 lw=0,0,0,1`（底边 1px，line 70% 叠页面底）、`pad=12`（= `Padding="12,8"`）；内层 `StackPanel.workerHeadBody [12,8 834x59]`；`Grid.chRow1 [0,0 834x28]`、`ItemsControl.sessionTabs.chRow2 [0,32 834x27]` |
| 头与会话流的间距 | 同上 | `Border.workerTranscript [14,84 830x444]`（84 = 头 76 + `margin-bottom:8`） |
| `.run-name` / `.run-meta` | `bubbles24/00m-worker-transcript.style.txt` | `TextBlock.runName [36,5 43x18] fs=13 fw=DemiBold text="UI 取证"`、`TextBlock.runMeta [149,6 460x17] fs=12 fg=#FF91A6B8`（muted） |
| 模型下拉几何 | `00j` / `00m` / `00p` | `ComboBox.chSelect [678,1 99x26] bg=#FF16283D line=#FF6DA3C8 lw=1 r=8,8,8,8 pad=8,0,18,0 fs=11`（26 高 = nx）；内容起点 `ContentPresenter [8,0 41x26]`（= nx 的 padding-left 8），箭头 `PathIcon#DropDownGlyph [77,7 12x12]`（Fluent 模板自带；nx 是 right 4px 居中的 10×10 图像） |
| 头行右端对齐 | `00m-worker-transcript.tree.txt` | `Button.miniBtn [785,2 49x24]`：785 + 49 = 834 = `chRow1` 内宽，右端无溢出（`chSelect` 678…777，间距 8） |
| 模型下拉的选项与选中 | `00j` → `00m` → `00p.style.txt` | `items=3`（mock 的三个 `availableModels`）；`sel` 由 `Grok 4.7`（initialize 的 `currentModelId`）切到 `Grok 4.6` |
| 切换真的到 ACP | `07-ins-worker.style.txt`（worker 通道） | 出站 `session/set_model {"jsonrpc":"2.0","id":7,…}`；回程 `_x.ai/models/update` ×2 与 `_x.ai/session_notification`；通道副标题行 `[w001] session/set_model -> grok-4.6` |
| 未选 worker 时头部 | `00q-worker-head-none.tree.txt` / `.style.txt` | `Border.workerHead [0,0 858x76] hidden`，同时 `StackPanel.workerEmpty [368,255 121x18]` 转为可见 |
| 左栏节头 | `01-Workers---Workflow.style.txt` | `Grid.sectionHead [8,101 215x18]`（Avalonia 的 `Grid` 无 `Padding`，nx 的 `padding:6px 8px 5px` 走 `Margin="8,6,8,7"`）；`sectionHeadTitle "Workers" fs=13 fw=Medium`、`sectionCount "2" fs=11 fg=#FF91A6B8`、`sectionHint "仅 developer 可写" fs=11`；`navEmpty` 文案 = nx 原文且 `hidden`（该拍有 2 个 worker） |
| workflow 面板节头 | 同上 | `Grid.sectionHead [8,75 842x18]`、`sectionHeadTitle "Workflows"`、`sectionCount "2"` |
| 主会话未受影响 | `00-main.tree.txt` | 新类名在主会话子树命中 0 条（命中行号 519/520 > `overlayCard` 479）；该文件行数 525 → 575 是两次运行的会话流状态不同（transcript 内容高 1473 vs 927），非本轮改动 |

数据面：`WorkerPool.Models(workerId)` / `ActiveSessionModelId(workerId)` 读会话上报的模型；
`GrokSession.CurrentModelId` 在 initialize / session/new / session/load / set_model / 厂商 models 更新时更新。

### 第八轮取证快照（2026-10-19/20，零额度 mock；批次 5b）

本轮两件事：修正参考源的量测口径，把主区页签条从页头里挪出来。

#### 口径修正（本轮实测；被修正的旧结论作废）

- **DPI**：参考截图 2491×1316 真实像素 = **1.25 真实像素 / CSS 像素**（125% 缩放），CSS 取景框 **1993×1053**。
  验证方式：对真实像素做列扫描找 `.workers-nav` 的右边线，最强边在真实 x 1073–1075（= CSS 858.4–860.0），
  左边线真实 766（= CSS 612.8），宽 **247.6 CSS ≈ nx 的 `248px`**；按 1.2727 反算得 243，与 nx 不符。
  复现方式：读入参考截图，对 x∈[560,1160]、y∈[120,900) 逐列求 x 与 x+2 的通道差之和，取最大者。
- **主区导航区间**：正确为 **CSS 612.8..860.4**。早前记的「CSS 936..1248」作废（把抓图坐标当 CSS 用）。
- **会话流行距**：参考实测 36.0–36.4 CSS（珠间距），Coax 36.00，一致。早前「Coax 行高比参考多 25–30%」
  的结论是量测错误，作废。
- **页头里的竖分隔线**：参考截图页头那一小段竖线在本版 `next.css` 里**没有**对应选择器（检索
  `brand-divider` / `header-sep` 均 0 命中），它是 VS Code 自己的界面元素，不属 webview 页头。

#### 页头 / 主区页签条

参考实现的页头只有四段：品牌块 → `AGENT` + 下拉 → 状态胶囊 → 一排无描边图标钮。参考截图最上一行的页签
（`ChatACP Workers ✕`）是 VS Code 自己的编辑器页签栏，位置在页头**之上**、页头之外，不是页头的一部分。
Coax 原先把四个主区页签塞进页头同一行，页头因此变成「品牌 → AGENT → 状态 → 页签 → 额度 → 图标」六段，
是本轮之前页头最显眼的一处不对标。

改动：

- 根栅格 `RowDefinitions="Auto,*"` → `"Auto,Auto,*"`。第二行只占主区那一列，放新建的
  `Border.paneTabBar`；会话栏与左 rail 改 `Grid.RowSpan="2"`（因此仍与主区同高），四个主区面板落到第三行，
  壁纸洗色与覆盖层的 `RowSpan` 2 / 4 → 3。
- `Button.paneTab` 重做：由「`MinHeight 30` / `Padding 12,0` / `CornerRadius 0` / `Stretch` / 选中画 2px accent 顶线」
  改为「`MinHeight 24` / `Padding 10,0` / `CornerRadius 7` / 居中 / 选中 = accent 12% 底 + accent 32% 边 + SemiBold」。
  选中配方与 nx `.ins-nav-item` 的选中态同源，配色仍取 `CoaxAccent12` / `CoaxAccent32`。
- 页头删掉两枚与页签重复的图标钮（`IconActivity` 报文检查器、`IconLayers` 工作台）：两者都已有常驻入口
  （页签条 + 左 rail）与快捷键（Ctrl+I / Ctrl+W）。页头图标钮 10 → 8 枚。
- 页头额度胶囊文案收短：`SuperGrok · 已用 9% · 周额度 · 4.0 天后重置`（242px，比参考自己的
  `ready · session resumed` 胶囊还宽）→ `SuperGrok · 已用 9% · 4.0 天后重置`，周期词（周 / 月额度）移入
  新增的 `QuotaTooltip`。原先这枚胶囊的 `ToolTip` 绑的是 `UsageText`（上下文 token 数），与胶囊说的不是
  一回事，一并改正。

| 项 | 证据 | 实测值 |
|---|---|---|
| 页头三段 | `coax-shot63/00-main.tree.txt` | 左簇 `Grid [68,0 488x28]`（品牌 → `AGENT` → select → 状态胶囊）止于 555；主区列上的四枚 `Button.paneTab` 567..787；右簇 `StackPanel [1063,0 365x28]`（额度胶囊 + 5 枚 28×28 图标钮）止于 1428；中段空档 276 |
| 页签条已删 | 全仓检索 + `coax-shot63/00-main.tree.txt` | `Border.paneTabBar` 0 命中；页签改在页头主区列（`StackPanel [567,2 220x24]`） |
| 会话栏 / 竖线与主区同高 | `coax-shot63/00-main.tree.txt` | `Border.leftRail [0,42 56x858]`、`Border.panelSep [556,42 1x858]` |
| 四枚页签常驻页头 | `coax-shot63/00-main.tree.txt` | `Button.paneTab` 四枚（58 / 46 / 46 / 58，高 24，间距 4）恒在页头主区列上，选中项随面板切换 |
| 页头图标钮枚数 | `coax-shot63/00-main.tree.txt` | 右簇 5 枚 `Button.iconBtn`（28×28，步长 32），与 nx `.header-actions` 的五个槽位同数（上一批次记的 8 枚作废） |
| 额度胶囊宽度 | `coax-shot57/00-main.tree.txt` | `Border.usagePill [0,0 201x28]`（改前 242） |

> 一条误读的更正：`TestSpace/cmp56/worker-ab.png` 里参考 worker 头第二行那枚胶囊，先前被读成运行计时
> 「`⏱ 3d34s`」。把该区裁到 3 倍（`TestSpace/cmp57/ref-worker-head-3x.png`）后确认它是会话标签
> `s_34a3e6b9`（nx `.session-tab`），**参考的 worker 头没有运行计时**。据此两侧 worker 头同构：
> `GD` 头像 → `run-name` → duty 徽标 `d+r` → `.head-spacer` → 两枚 `select.ch-select` + menu，
> 与 nx bundle 偏移 464525 的 DOM 逐项对应（`head-avatar` / `run-name` / `duty-badge` / `head-spacer` /
> `agent-select` / `notify-select` / `ch-menu-wrap`）；Coax 侧见 `MainWindow.axaml:1258-1272`
> （`rowAvatar headAvatar` / `runName` / `dutyBadge` 四变体）。`d+r` 徽标在两侧都取琥珀 warn。

### 第九轮取证快照（2026-10-20，零额度 mock；批次 63/64）

本轮两件事：**更正第八轮「把主区页签条挪出页头」的结论**，以及把左栏导航的刷新入口对齐参考。

#### 更正：主区页签回到页头（第八轮结论作废）

第八轮把四枚主区页签从页头里挪出去、独立成行（根栅格 `Auto,*` → `Auto,Auto,*`），理由是参考截图最上一行
的 `ChatACP Workers ✕` 是 VS Code 自己的编辑器页签栏。这条理由只对了一半：

- 参考的**宿主**页签栏确实在 webview 之外（`ChatACP Workers ✕` 是 VS Code 的编辑器页签）；
- 参考 webview **内部**并没有第二条横条：`.workers-nav` 顶端紧贴 webview 顶边，品牌行就是网页的第一行。
  第八轮的做法在 Coax 里凭空多出一条 34px 的横条，主区被压短一档，页头中段还空出 ~500px。

第九轮把根栅格改回两行，四枚 `Button.paneTab` 放进页头的**主区列**（x ≥ 557，即参考里主区页签所处的那一层），
`Border.paneTabBar` 删除。实测：

| 项 | 证据 | 实测值 |
|---|---|---|
| 页头三段 | `coax-shot63/00-main.tree.txt` | 左簇止于 555；页签 567..787；右簇 1063..1428；中段空档 276（改前 ~500） |
| 页签在主区列 | 同上 | `StackPanel [567,2 220x24]` 内四枚 `Button.paneTab`，高 24、间距 4、宽 58 / 46 / 46 / 58 |
| 页签条已删 | 全仓检索 | `Border.paneTabBar` 0 命中 |
| 主区收回高度 | `coax-shot57/00-main.tree.txt` vs `coax-shot63` | `Border.workbenchNav` 790 → 824 高；主区内容起于绝对 y 110 → 76 |
| 左栏与主区同高 | `coax-shot63/00-main.tree.txt` | `Border.leftRail [0,42 56x858]`、`Border.panelSep [556,42 1x858]` |

#### 左栏导航：刷新入口归位

nx `next.css` L3252-3263 的 `.workers-app .status-dot-btn{width:28px;height:28px;border-radius:50%}`
（hover `fg 8%`）+ `.status-dot-btn .status-dot{8×8}` + `.is-ok{ok 底 + 3px ok 18% 环}`，配
`WorkersApp.tsx` L357-376：刷新入口在品牌行，**`Workers` 段头（L584-588）没有任何动作键**。

| 项 | 证据 | 实测值 |
|---|---|---|
| 品牌行刷新钮 | `coax-shot64/01-Workers---Workflow.tree.txt` | `Button.navStatusDotBtn [173,10 28x28]`，内嵌 `Border.navBrandDot.isOk [10,10 8x8]` |
| ok 态配方 | 同拍 `.style.txt` | `bg=#FF73C991`（参考实测 `#7EC88E`）、`sh=0,0,0,3 #2E00A44A`（nx ok 18%） |
| 与收起键的间距 | 同拍 `.tree.txt` | `Button.navCollapse [205,10 26x26]`：173+28 → 205，间距 4（nx `.nav-brand-actions{gap:4px}`） |
| Workers 节头无动作键 | 同拍 `.tree.txt` | `Grid.sectionHead [8,6 215x18]` 内只有 `sectionHeadTitle` / `sectionCount`（改前多一枚 `headIconBtn [182,0 33x24]`） |
| Workflows 节头保留动作键 | 同拍 `.tree.txt` | `Grid.sectionHead [8,151 215x24]` + `Button.headIconBtn [182,0 33x24]` |
| CTA / 搜索胶囊底色 | 参考截图 vs `coax-shot64` 同区取中位数 | `#3C4857` vs `#3B4856`；`#1E2128` vs `#1F2229` |
| 节头字号 | 墨迹包围盒（参考 ÷ 1.25） | `Workers` 参考 59.2 CSS 宽 vs Coax 59 —— 同号字 |
| worker 卡高 | 同上 | 参考 56.3 CSS vs Coax 55 |

> 一条量测教训：把参考截图按 1.25 → 1 归一后再放大做目视对比，会把字体「看起来更粗更大」。
> 字号类结论一律走原生真实像素的墨迹包围盒，再除 1.25。

### 有意替代与未生效台账

| 项 | nx | Coax | 理由 |
|---|---|---|---|
| 会话流滚动条槽位 | `scrollbar-gutter:stable`（预留 16px） | 右侧固定 16px 内边距 | Avalonia 滚动条叠加在内容之上 |
| 滚动条宽度 | 10px | 16px（Fluent 模板决定） | `ScrollBar:vertical{Width=10}` 对模板无效，属未生效项 |
| toast 位置 | `right:12; bottom:12` | `Margin="0,0,12,96"` | 避开常驻输入卡 |
| `.msg-copy` 定位 | `position:absolute` | 负外边距近似 | Avalonia 无 absolute |
| 气泡标签字号 | `.label` 无字号规则（继承 13px） | 10px/Bold | Coax 自定，nx 无权威值 |
| 虚线边框 | `border-style:dashed` | 同尺寸 `Rectangle.StrokeDashArray` | `Border` 无虚线属性 |
| 按钮阴影 | `box-shadow` | 外层 `Border` 承载 | Avalonia `Button` 无 `BoxShadow` |
| 半透明混色 | `color-mix` | `CoaxPalette` 预计算资源键 | Coax 无 `color-mix` / `backdrop-filter` |
| 断点与折叠 | `.workers-nav` 56px 折叠 + 720px 断点 | 未实现 | 见「关键差异清单」第 6 条 |
| Inspector 状态点发光/脉冲 | `.ins-status-dot.status-running{box-shadow:0 0 8px running 60%;animation:nx-pulse-dot}` | 只保留底色 | Avalonia `Ellipse` 无 `BoxShadow`（与 `.row-dot` 同处理） |
| Inspector 用量条宽度 | `.ins-usage-fill{width:pct}`（百分比宽度） | `Width` 绑定 VM 值 = 实测轨宽 × 额度百分比 | Avalonia 无百分比宽度绑定；轨宽由 `InsUsageBar.SizeChanged` 回读（`MainWindow.axaml.cs:378`） |
| Inspector 数字等宽 | `.ins-counts{font-variant-numeric:tabular-nums}` | 未生效 | Avalonia 需 `FontFeatures`，未验证可用 |
| Inspector 下拉选择器 | `.ins-select-trigger` / `.ins-select-content` / `.ins-select-item` | 未实现 | nx 用它切通道，Coax 用左侧 `.ins-nav` 列表完成同一动作 |
| Inspector 文件/步骤行 | `.ins-file-row` / `.ins-step-row` / `.ins-step-list` | 未实现（`.ins-steps` 胶囊已实现） | Coax 的 inspector 只呈现报文与诊断，未接文件清单数据源 |
| Inspector 待批准徽标 | `.ins-badge.badge-perm`（warn 字色 / warn 45% 边 / warn 8% 底） | 已接线到 `WorkerListItem.PendingPermission` | mock worker 恒自动批准，该分支本轮取证未触发 |
| Inspector 导航玻璃底 | `.ins-nav{background:panel 82%;backdrop-filter:blur(16px)}` | `CoaxNavBg`（panel 82% 叠页面底色） | 2026-10-20 更正：早前写「Avalonia 无 backdrop-filter」不准确——同效毛玻璃由 `ctl:BackdropGlass` 承担（`BlurEffect` 冻结层，用于页头与两处 composer），导航条此处只差底色的就地合成 |
| 提问卡 dots 双环 | `.elic-dot{box-shadow:0 0 0 2px panel,0 0 0 4px line}` | `Border.elicDotRing`（22×22、2px 边框）外包 18×18 的 `Button.elicDot` | Avalonia 无 `box-shadow` |
| 提问选项左侧竖条 | `.elic-option--active{box-shadow:inset 3px 0 accent}` | `Border.elicStrip`（3×44、radius 10,0,0,10）覆在选项左缘 | `Border` 无 inset 阴影 |
| 提问卡正文上限 | `.elic-body{max-height:46vh}` | `MaxHeight=420` | Avalonia 无 vh 单位，按 913px 窗口高取整 |
| 单题提问的进度 | 只有多题才出 `.elic-progress` / `.elic-dots` | 同规则（`Answers.Count<=1` 时隐藏） | 与 nx 行为一致，非替代 |
| 工具批内珠子 | 每行各带自己的工具字形 | 复用该批首条的工具字形 | 批内同族工具，字形一致 |
| 会话标签截断 | `.session-tab{max-width:160px;overflow:hidden;text-overflow:ellipsis}` | `Button.sessionTab` 的 `ClipToBounds` + label `MaxWidth=130` | Avalonia 无 `text-overflow`，靠 `TextTrimming` |
| 会话标签字色 | 继承按钮字色 | label 显式设色（muted / hover fg / active accent） | 全局 `TextBlock` 样式按类型命中，覆盖继承字色 |
| transcript 顶部高光 | `.transcript{background:radial-gradient(ellipse 80% 40% at 50% -10%,accent 6%,transparent 70%)}` | `CoaxTranscriptGlow`（`RadialGradientBrush`，同圆心/半径，0.7 处透明） | Avalonia 无 CSS 渐变函数 |
| 行模板复用 | 主会话与 worker 会话共用 `.msg.*` / `.spine-row` 原语 | 19 个 `DataTemplate` 提升到 `Application.DataTemplates` | 两处 `DataTemplates` 各写一份会立刻漂移 |
| 右栏主视图切换 | `setMainMode("editor")` | `WorkflowMainMode` + 两个互斥容器（`Grid.workerView` / `StackPanel.workflowView`） | Coax 的页签结构里右栏承载两种视图 |
| 头部 `.ch-select` 的语义 | 两个 select：切换 Agent（`.agent-select`，走 `workers.switch_agent`）与完成通知（`.notify-select`） | 一个 select：切换模型（走 ACP `session/set_model`） | 桌面端一个 worker 就是一条 ACP 会话，没有 switch_agent / notify 通路；与同仓库 web 端 `ChatHeader.vue` 的 `.ch-model` 同一职责 |
| `.ch-select` 的焦点描边环 | `:focus{border-color:accent;box-shadow:0 0 0 1px accent 45%}` | `:focus` / `:pointerover` 只换边框色（`CoaxAccent`） | 与既有 Coax 下拉一致（描边环要 `BoxShadow` 资源） |
| `.section-head` 的内边距 | `padding:6px 8px 5px` | `Grid.sectionHead` 用 `Margin="8,6,8,7"`（含节头自身 2px 下间距） | Avalonia 的 `Grid` 无 `Padding`（AVLN2000 编译错，实测） |
| 节头计数为空时 | Workers 段只要有快照就显示计数；Workflows 段仅非空时显示 | 两段都只在非空时显示 | 取 nx 的 Workflows 口径，避免空列表出现「0」 |
| 头部可见性谓词 | nx 未选中会话时不渲染 `.worker-head` | 真实属性 `WorkerHeadVisible`（`OnSelectedWorkerChanged` 通知） | 原绑定 `IsVisible="{Binding HasSelectedWorker}"` 指向 `[RelayCommand]` 的 CanExecute 方法（`MainWindowViewModel.cs:2399`）：Avalonia 12.1.4 的绑定节点无方法调用类，方法名也不产生变更通知 |

---

## 回归用法

改动 Coax 样式后，按下表逐条回查；每条都给出「改哪个文件」与「该看的数值」。
主表「Coax 控件」列写的是**各轮落盘时**的 `文件:行`，插入改动会让行号整体漂移 —— 回查以**选择器名**为准，
或按本表末尾的命令重新定位；第 2 / 4 行的行号已按第七轮（批次 5a）落盘状态核过。

| 步骤 | 操作 | 判据 |
|---|---|---|
| 1 | 打开 `desktop/Coax.Desktop/Themes/CoaxControls.axaml`，对照本表「Coax 控件」列的行号找样式 | 该选择器的 `Width/Height/CornerRadius/Padding/Margin/FontSize/LineHeight` 与本表「nx- 关键数值」列一致；不一致的条目状态仍是「有差异」 |
| 2 | 打开 `desktop/Coax.Desktop/Views/MainWindow.axaml` 与 `App.axaml`（会话流与工具行模板在后者） | 重点看：`App:61`/`App:87`/`App:153` 的 `ColumnDefinitions="26,*,40" ColumnSpacing="9"`（脊柱列宽）；`App:17`/`App:40` 的 `Classes="bubble user"` / `"bubble agent"`（气泡模板）；`Main:156` 的 `MaxHeight="134"`（变更列表）；`Main:151`/`Main:152`/`Main:171`/`Main:174` 的 `Classes="miniBtn keep"` / `"miniBtn undo"`；`Main:203` 的 `Margin="16,4,16,18"`（composer 外距）；`Main:189` 的 `usageBar`（额度条）；`Main:132` 的 `Margin="0,12,14,0"`（计划胶囊锚点）；`Main:496` 的整屏工作台壳；`Main:522` 的 `ColumnDefinitions="248,*"`；`Main:523` 的 `Border.workbenchNav`；`Main:563`（左栏）/ `Main:754`（workflow 面板）的 `Grid.sectionHead`；`Main:635` 的 `Border.workerHead` |
| 3 | 颜色改动只应发生在 `desktop/Coax.Desktop/Services/CoaxPalette.cs` | 逐条核对混色比：`Palette:106`（user bg ok 24%）、`Palette:107`（user border ok 40%）、`Palette:109`（agent bg panel-alt 42%）、`Palette:110`（agent border line 70%）、`Palette:118`（tool detail fg 4%）、`Palette:133-135`（fg16/fg09/fg05）、`Palette:143-146`（珠描边 42%~45%）、`Palette:161-171`（changes 渐变 ok 8%→45%）、`Palette:173-183`（plan 渐变 purple 7%→46%）、`Palette:185-192`（usage 渐变） |
| 4 | 专项几何回查 | 珠 `Controls:174` 必须 20×20；额度条 `Controls:760` 必须 140×5；发送按钮 `Controls:801` 必须 34×34；计划胶囊 `Controls:941` 必须 height 28；输入壳 `Controls:784` 必须圆角 22；页头 `Controls:21` 必须 MinHeight 42 且底边 1px；气泡 `Controls:129` 必须 `CornerRadius=0` 且 `Padding="14,9"`；头部 `Controls:489` 必须 `Padding="12,8"` + 底边 1px `CoaxLine70`；模型下拉 `Controls:529` 必须 height 26 / `MaxWidth=120` / radius 8 / `Padding="8,0,18,0"` |
| 5 | 已判定「未对标」的条目（WCI / 旁观 / VPN / rail / duty 徽标 / 空状态 / toast / jump-bottom / load-earlier / batch 工具行） | 这些在 nx bundle 中确实无对应选择器（WCI/VPN/旁观检索 0 命中）。若要新增，需先在 nx 侧找到新权威源，不得按 Coax 现状反向定义「对标」 |
| 6 | 判定标准 | 只接受「数值可核对」的结论：文件 + 行号 + 实际值。禁止以「应当一致」结案；不确定的标「未查到」 |

复核命令（只读，不构建）：

```powershell
# nx 侧：确认某选择器与数值（CSS 从偏移 427 起，按规则切分后按关键字筛）
$p='C:\Users\Administrator\.vscode\extensions\chatacp.chatacp-0.24.6\media\next\next.js'
$t=[IO.File]::ReadAllText($p); $rules=$t.Substring(427,200000).Split('}')
$rules | Where-Object { $_ -like '*workers-layout*' } | ForEach-Object { $_.Trim() }
$rules | Where-Object { $_ -like '*.mini-btn*' }      | ForEach-Object { $_.Trim() }
# Coax 侧：确认行号
rg -n "Border\.bubble|Button\.miniBtn|Button\.iconBtn|Border\.fileBadge|Border\.workbenchNav|Border\.planPill|Border\.workerHead|Grid\.sectionHead|ComboBox\.chSelect|TextBlock\.navEmpty" desktop\Coax.Desktop\Themes\CoaxControls.axaml
rg -n "miniBtn|workbenchNav|MaxHeight=\"134\"|ColumnDefinitions=\"248,\*\"|workerHead|sectionHead|navEmpty|chSelect" desktop\Coax.Desktop\Views\MainWindow.axaml
rg -n "Classes=\"bubble|ColumnDefinitions=\"26,\*,40\"" desktop\Coax.Desktop\App.axaml
```

界面取证（零 token）：

```powershell
# 任意页签的样式（computed）dump：每个关注类名控件一行 bg/line/r/pad/fs/fg/fill
#   docs\evidence\2026-10-14-grok-acp-spike\bubbles9\01b-wf-running.style.txt
# 工作台五页签（截图 + 几何 dump）
pwsh -File docs\evidence\2026-10-14-grok-acp-spike\workbench-probe.ps1      # 期望 RESULT: PASS
# 气泡 / 变更条 / 输入卡
desktop\Coax.Desktop\bin\Debug\net9.0\Coax.Desktop.exe --mock --cwd D:\SDK\COAX `
  --autorun "气泡对齐核对" --auto-elicit 3 `
  --shot docs\evidence\2026-10-14-grok-acp-spike\bubbles2 --shot-wait 50 --shot-exit
# 判据：00-main.tree.txt 里 Border.bubble.user / .agent 宽度 = 会话流宽（满宽），
#       内容层 StackPanel 偏移 = (15,10)（= nx 的 14/9 + 1px 边框）
```
