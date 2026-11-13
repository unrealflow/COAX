# COAX 桌面端：参考实现依据（对标基准）

本文件记录 COAX 桌面客户端（`desktop/Coax.Desktop`，Avalonia）在**功能**与**视觉**上对标
的参考实现及其**源码依据**。修改界面时可据此核对，避免凭记忆臆测。

对标目标：成熟商业桌面客户端的完成度（信息密度、层次、动效纪律、控件一致性）。

---

## 1. 参考源清单

| 参考 | 类型 | 位置 | 本地可用 |
|---|---|---|---|
| **ChatACP 插件** | VS Code 扩展（webview UI） | `D:\SDK\ChatACP_Git`（完整源码） | 是（权威依据） |
| **ZCode** | ACP 客户端 | https://github.com/zai-org/ZCode | 否，必要时 clone |
| **dsh 桌面版** | DeepSeek Harness 桌面端 | https://github.com/anywhere-labs/dsh-desktop | 否，必要时 clone |
| **Cindy** | ACP 桌面客户端 | https://github.com/makecindy/cindy | 否，必要时 clone |
| 参考截图 | 原版插件在 VSCode 的实际表现 | `TestSpace/Snipaste_2026-10-19_17-07-32.png` | 是 |

用户原话（2026-10-19）：「原版 ChatACP 插件在当前 VSCode 中的表现已经非常美观，但你必须对标，
美观程度上也需要达到成熟商业水平」。

---

## 2. ChatACP 源码依据（本地权威）

### 2.1 关键路径

| 路径 | 内容 |
|---|---|
| `webview-ui/src/next.css` | **新版 webview 全部样式**（token + 组件），视觉基准 |
| `webview-ui/src/App.tsx` / `chat/` / `workers/` | 新版 UI 结构（React） |
| `media/acp-chat/shared/messages.css` | transcript 行契约（`.msg` / `.thought` / `.code-block` / diff） |
| `media/acp-chat/theme-packs/{nova,vscode-dark}/theme.json` | 主题包 token（颜色） |
| `media/acp-chat/vendor/codicons/` | 图标字体（codicon） |
| `docs/design/2026-09-02-webview-next-visual-polish-vs-cindy-dsh.md` | **视觉打磨差异分析 + 实施清单**（对标 cindy/dsh） |
| `docs/design/2026-09-03-webview-next-maturity-round.md`、`round2` | 成熟度提升轮次 |
| `docs/design/2026-09-03-workers-panel-hive-visual-upgrade.md` | Workers 面板视觉升级 |
| `docs/design/2026-08-27-sidebar-visual-polish-shared-primitives.md` | 侧栏视觉打磨与共享基元 |
| `docs/design/2026-08-30-Webview UI gap vs old ChatACP inspector.md` | 差距对照 |
| `src/acp-module/ui/*.ts` | 面板/工具栏逻辑 |

### 2.2 视觉 token（`webview-ui/src/next.css` `:root`，逐条摘录）

颜色（默认回退值 = VS Code 深色）：

```
--nx-bg          #1e1e1e   页面底
--nx-panel       #1e1e1e   面板（= sidebar-background）
--nx-panel-alt   #2d2d30   提升层（= input/dropdown-background）
--nx-fg          #cccccc   正文
--nx-muted       #999999   次要文字
--nx-line        rgba(128,128,128,0.28)
--nx-accent      #0078d4   （= focusBorder / button-background）
--nx-ok          #3fb950
--nx-err         #f85149
--nx-warn        #d29922
--nx-running     #2f81f7
--nx-purple      #a371f7
```

几何：

```
--radius 10px   --radius-sm 6px   --radius-pill 999px
--radius-control 8px   --radius-chip 12px   --radius-btn 14px   --radius-card 22px
--radius-menu 12px   --radius-row 7px
--control-h 28px   --icon-size 28px   --send-size 34px
```

动效与阴影：

```
--ease cubic-bezier(0.2,0.8,0.2,1)     状态切换
--ease-out cubic-bezier(0.16,1,0.3,1)  入场（减速到达）
--dur-fast 120ms   --dur-base 180ms   --dur-enter 220ms
--shadow-soft 0 1px 2px rgba(0,0,0,.12), 0 4px 16px rgba(0,0,0,.08)
--shadow-pop  0 4px 12px rgba(0,0,0,.18), 0 16px 40px rgba(0,0,0,.24)
--inset-highlight inset 0 1px 0 rgba(255,255,255,6%)
```

排版：`font-size: 13px`（VS Code 侧栏惯例）、`-webkit-font-smoothing: antialiased`
（小字暗底必修）、全局 `::selection` 用 accent 30%。

按钮基线：`border 1px fg14%`、`radius-chip(12px)`、hover `bg fg7%`、
active `scale(0.97)`、disabled `opacity .45`。

duty 色（Workers 视角）：designer 蓝 `#58a6ff` / developer 绿 `#3fb950` /
reviewer 紫 `#a371f7` / designer+reviewer 琥珀 `#d29922`。

### 2.3 transcript 契约（`media/acp-chat/shared/messages.css`）

```
.msg                  radius 10px / padding 8px 12px / max-width min(100%,520px) / line-height 1.5
.msg .label           10px / weight 650 / letter-spacing .04em / uppercase / opacity .55 / 前置 6px 圆点
.msg.user             右对齐 / button-bg 28% tint + 45% 边 / 右下角 4px
.msg.agent            全宽 / inactiveSelection 42% tint + panel-border 70% 边 / 左下角 4px
.msg.thought          左缘 3px 竖条 + radius 0 8px 8px 0 / padding 6px 10px 6px 12px / 正文 11px / 无斜体
行内 code             fg 12% tint / padding 1px 5px / radius 3px
.code-block           radius 6px / 边 border70% / 底 editor-bg 72% / pre padding 10px 12px / .87em
.code-header          padding 4px 8px / fg 8% tint / 底边
diff-line/diff-add/diff-del  行内块 + inserted/removed 底色
```

### 2.4 视觉打磨清单（`2026-09-02` 文档结论，本项目同样适用）

1. Tokens：补 `--ease-out` 与时长档；正文 antialiased；全局选区品牌色。
2. 滚动条：透明边把 thumb 收窄（12px 槽 → 可见 6px）+ hover 加深。
3. 图标钮：**去掉常驻 1px 描边**（状态类保留），hover 才浮底。
4. 弹层族统一：容器 12px 圆角 / 5px 内边距 / 行 7px 圆角 + 3px 外边距 + scale 入场
   （0.97→1 / 140ms）+ inset 顶高光。
5. transcript 放大呼吸感：`.msg` 内边距 9px 14px、正文行高 1.6、代码块 8px 圆角、
   header 5px 10px、行内码 4px。
6. 流式反馈：正文尾部 caret 块（7×14px 品牌色，1.1s step 闪烁）；回合状态文字扫光。
7. 空态：mark 后加 accent 椭圆辉光（dsh heroGlow 手法）。
8. 动效纪律：入场 ease-out、状态切换 --ease，禁 `transition-all`。
9. modal/卡片入场：`scale(0.98→1)` 微缩放 + 淡入（250ms 侧栏尺度收敛为 140ms）。

### 2.5 截图观察（原版插件实际表现，`Snipaste_2026-10-19_17-07-32.png`）

- 顶栏：`ChatACP / AGENT CLIENT` 品牌块 → 竖分隔 → `AGENT | Grok ▾` 胶囊 →
  `● ready · session resumed` → 一排**无描边**图标钮。
- 工具行：细边圆角卡片，左彩色工具图标（类型色），右侧状态圈（空心=完成）。
- 思考行：淡灰小字 + 前置小圆点，左缘竖向细轨。
- 用户消息：普通文本块 + `◷ 0/8` 计时药丸（右对齐区域）。
- 底部 composer：`MODEL <名> ▾` + `REASONING EFFORT <档> ▾` 两个下拉 →
  输入区 → 右侧**圆形 accent 发送钮（白箭头）**。
- 密度：正文 13px、行高 ~1.6、行间距小；层次靠背景深浅（#1e1e1e → #252526 → #2d2d30）。
- 强调色：蓝（#0078d4 系）+ 青（#7dd3fc，工具/链接）+ 状态绿（#3fb950）。

### 2.6 逐像素核验的组件值（本地实测，2026-10-19）

长度换算：**真实 px = 1.25 × CSS px**（参考截图 2491×1316 = 125% 缩放，CSS 取景框 1993×1053；
第八轮列扫描复核 `.workers-nav` 宽 247.6 CSS ≈ nx 的 248）。
下表的值全部来自 `TestSpace/coax-shot12` 的 `00-main.tree.txt` / `.style.txt`，不是纸面推算。

| 组件 | nx 依据 | 实测（Coax） |
|---|---|---|
| 页头容器 | `.header` 高 46（截图量得 58 real） | `Border.header [0,0 1440x46]`，线性渐变底 + 1px 下边框（`lw=0,0,0,1`） |
| 状态胶囊 | `.status-pill{pad:4px 10px;r:999}`、`.status-dot{7px}` | `Ellipse.statusDot [3,3 7x7] fill=#FF3FB950`；`TextBlock.statusText fs=12 fw=DemiBold` |
| 下拉字段 | `select.header-select{height:28px;padding:0 20px 0 8px;max-width:170px}` | `ComboBox.headerSelect 103x28 pad=8,0,20,0 fs=11.5`（宽度 = 最宽选项「Grok 4.7 Build Fast」内容 75 + 内边距 28） |
| 下拉箭头 | `--select-chevron`：12×12 视框、`M3 4.5 L6 7.5 L9 4.5`、stroke `#81858C`、宽 1.5、圆头圆角 | `Path.selectChevron [86,8 12x12] stroke=#FF81858C sw=1.5 bounds=(3,4.5 6x3)` |
| 模板箭头（被替换者） | 同上一行 | `PathIcon#DropDownGlyph [0,0 0x0] hidden`（塌陷后不再占位） |
| ContextDonut | 16×16 视框、`circle r=6`、stroke 3、`rotate(-90 8 8)` | `Ellipse.donutTrack [2,2 12x12] sw=3`；`Path.donutArc.ok bounds=(8,2 0.38x0.01)`（pct=1，弦 0.38 ≈ r·sin 3.6°） |
| worker 头部下拉 | 同 `select.header-select` 的 8/20 内边距 | `ComboBox.chSelect 101x26 pad=8,0,20,0 fs=11`；`Path.selectChevron [84,8 12x12]`（右缘 = 101-5） |

两条 Avalonia 侧的硬事实（本轮实测，非推断）：

- Fluent 的 ComboBox 箭头是 **`PathIcon#DropDownGlyph`**（不是 `Path`），且是**填充**几何（12 视框里 12×6 的 V）。
  早前按 `Path#DropDownGlyph` 写的样式一条都不命中、静默无效；要换形态只能换几何 + 换描边，或让模板箭头塌陷另画。
- `IsVisible=False` 会让 `Layoutable.MeasureCore` 直接返回 `default`，模板箭头的右端占位随之归零；
  而 `Shape` 在 `Stretch=None` 时变换是单位阵（`CalculateSizeAndTransform` 只在 `Stretch != None` 时做 `CreateTranslation`），
  12 视框几何按自身坐标落位，因此与 nx 的同一张 SVG 同构。

---

## 3. 其余参考源已知要点

- **Cindy**：纸面极简、全 token 化、严格动效纪律；确立的五档时长 + 三曲线唯一定义；
  菜单族 `rounded-xl(12px) + p-1 + --shadow-menu`，行 `h-8 px-2 rounded-lg(8px)`；
  键盘与鼠标同一高亮；弹窗入场 `scale(0.95→1)` 250ms、退场 150ms 仅 opacity。
- **dsh 桌面版 / web**：蓝色业务色 + 扫光动效体系；用户气泡 `22px` 大圆角 + 品牌浅蓝底；
  菜单卡 `r12 + p-4px + lv3 阴影`，行 `min-height 40px r10` + 尾部勾选态；
  模态 `r24` + 遮罩 `blur(2px)` + lv3；hero 品牌椭圆辉光。
- **ZCode**：ACP 客户端形态参考（会话/工具/终端布局），本地无源码，需要时再 clone。

---

## 4. 本项目对标映射

| 职责 | 文件 |
|---|---|
| 主题 token（颜色混色落到 Avalonia 资源） | `desktop/Coax.Desktop/Services/CoaxPalette.cs` |
| 控件样式（按钮/输入/滚动条/气泡/弹层基元） | `desktop/Coax.Desktop/Themes/CoaxControls.axaml` |
| transcript 行模板（消息/思考/工具/计划/卡片） | `desktop/Coax.Desktop/App.axaml` |
| 主壳（header/三栏/composer/changes/覆盖层） | `desktop/Coax.Desktop/Views/MainWindow.axaml` |
| 侧栏面板（文件树/查看器/终端） | `desktop/Coax.Desktop/Views/{FileTreePanel,FileViewerPanel,TerminalPanel}.axaml` |
| 取证管线（截图/布局树/样式旁证） | `desktop/Coax.Desktop/Views/MainWindow.axaml.cs` `CaptureEvidenceAsync` |

取证命令（零额度）：

一键脚本（仓库根，2026-10-20）：`pwsh -File build.ps1` 编译（默认 `desktop/Coax.slnx`；`-Fast` 只编桌面工程、
`-Kill` 先结束占用实例、`-Tests` 追加 server 单测、`-Publish` 追加发布单包）；`pwsh -File run.ps1` 启动
（默认 `--mock`；`-Live` 实发；`-Shot <dir> -ShotWait 30 -ShotExit -Wait` 时末行输出 `SHOT <dir>  png=36  err-bytes=0`）。
下面两条手工命令等价，仍可单独使用。

```powershell
cd D:\SDK\COAX
dotnet build desktop/Coax.Desktop/Coax.Desktop.csproj -c Debug -p:UseSharedCompilation=false -v q
& desktop\Coax.Desktop\bin\Debug\net9.0\Coax.Desktop.exe --mock --cwd D:\SDK\COAX `
  --autorun "界面取证" --shot $env:TEMP\coax-shot --shot-wait 2 --shot-exit
```

---

## 5. 现状与差距（每次迭代更新）

已落地（功能）：三栏布局 + rail、资源管理器（文件树 + Git 状态）、内嵌终端（pwsh + ANSI）、
Diff 文件列表 + 逐文件展开、文件查看器（面包屑 + 行号 + 语法高亮）、Composer @ 补全。

视觉对标已核实（证据分批见下，每批都是本机零额度 mock 的截图 + 布局树/样式旁证）：

**批次 `coax-shot12`（2026-10-19 上）**

- composer 工具条齐备：附件钮 + `MODEL` / `REASONING EFFORT` 下拉 + ContextDonut + 复核盾牌 + 停止 / 发送。
- 下拉字段与箭头按 nx 的 `--select-chevron` 逐值对齐（12 视框、1.5 描边圆头、右缘 4px + 1px 边框）。
- 图标钮 hover 才显形（实测 `Button.iconBtn bg=#00FFFFFF line=#00FFFFFF`）；发送钮 `r=999` + 白箭头。
- 额度进度条已删除（`Border.usageBar` / `usageFill` / `CoaxUsageBrush` 全仓无残留），额度改走页头 `.usage-pill` 胶囊。
- 状态胶囊按 nx 分档：ready/ok 绿 + 3px 光环，running 走 `CoaxRunning`，error 走 `CoaxErr`。

**批次 `coax-shot56` / `coax-shot57`（2026-10-19/20，页头与主区页签条；结论见下一批次的更正）**

- 该批次把四枚主区页签从页头里挪出去、独立成行（根栅格 `Auto,*` → `Auto,Auto,*`），理由是参考截图最上一行
  的 `ChatACP Workers ✕` 是 VS Code 自己的编辑器页签栏。这条理由只对了一半：参考 webview **内部**没有
  第二条横条，`.workers-nav` 顶端紧贴 webview 顶边。Coax 因此凭空多出 34px 横条，主区被压短，页头中段
  还空出 ~500px。**第九轮更正**：页签回到页头的**主区列**，`Border.paneTabBar` 删除（见下一批次）。
- 额度胶囊收短到 201px（原 242）：`SuperGrok · 已用 9% · 4.0 天后重置`；周期词与新说明进 `QuotaTooltip`
  （原来该胶囊的 ToolTip 绑 `UsageText`，说的是上下文 token，与胶囊内容不符，已改正）。

**批次 `coax-shot63` / `coax-shot64`（2026-10-20，页头更正 + 左栏导航刷新入口）**

- 四枚 `Button.paneTab` 回到页头的**主区列**（x ≥ 557，与参考里主区页签同一层级位置）：实测左簇
  （品牌 → `AGENT` → select → 状态胶囊）止于 555，页签 567..787（`StackPanel [567,2 220x24]`，
  高 24 / 间距 4），右簇（额度胶囊 201 + 5 枚 28×28 `Button.iconBtn`）1063..1428，中段空档 276
  （改前 ~500）。主区回到整高：`Border.workbenchNav` 790 → 824 高，`Border.paneTabBar` 那条 34px
  横条删除后主区内容起于绝对 y 76（改前 110）。
- 左栏导航的刷新入口对齐参考：被动的 9×9 `Border.navBrandDot` → 可点的 `Button.navStatusDotBtn`
  （28×28 圆钮 + 内嵌 8×8 `Border.navBrandDot`，ok 态 3px ok 18% 环），走 `RefreshWorkersCommand`；
  `Workers` 节头那枚多出来的 `.mini-btn` 删除（nx `.section-head` 该段只有标题 + 计数，刷新键在品牌行）。
  实测 `Button.navStatusDotBtn [173,10 28x28]`、`Border.navBrandDot.isOk [10,10 8x8] bg=#FF73C991
  sh=0,0,0,3 #2E00A44A`、`Button.navCollapse [205,10 26x26]`（间距 4 = nx `.nav-brand-actions{gap:4px}`）。
- 颜色逐点复核（参考截图 vs Coax，取中位数）：品牌行 CTA 底 `#3C4857` vs `#3B4856`；搜索胶囊底
  `#1E2128` vs `#1F2229`；品牌行状态珠 `#7EC88E` vs `#73C991` —— 都在 1–11/255 内。
- 字号量测（墨迹包围盒；参考真实 px ÷ 1.25 归一为 CSS px）：节头 `Workers` 参考墨迹宽 59.2 CSS、
  Coax 59；worker 卡高参考 56.3 vs Coax 55。此前「参考正文字更大更粗」的观感来自 1.25 → 1 重采样
  造成的粗化，不是字号差异。
  （原来该胶囊的 ToolTip 绑 `UsageText`，说的是上下文 token，与胶囊内容不符，已改正）。

**批次 `coax-shot79` / `coax-shot80`（2026-10-20，多模态逐块 A/B + worker 用量；取证留存 `TestSpace/cmp80/`）**

- **取证方式升级**：本轮改用 `chatacp-tools__view_image mode:"raw"` 直接读参考截图与自截图的像素
  （此前模型无视觉，只能靠布局树/样式旁证）。数值口径仍是参考 1.25 real px / CSS px。
- **composer 右簇（聊天列）逐项实测对上**：环外径 ~15 CSS（= nx `circle r=6` + `stroke 3`，环心 css x 496）；
  复核盾牌是**裸字形、无底圈**（参考与 Coax 的像素图形态一致，字形宽 12.8 vs 14 CSS）；
  发送钮 34.4 CSS，启用态参考 `#414C5D` vs Coax `#404C5C`（差 1/255），禁用态 `#3B4856`。
  三件套簇宽：参考 98.4 CSS vs Coax 96 CSS。
- **参考的发送钮是启用态**：参考输入区 css y 970..1016 有 4121 个亮像素，即框内确有两行文本，
  `canSend` 为真。所以参考那枚静默蓝灰 `#414C5D` 就是它主题的**启用**底色，Coax 已经一致。
- **工具行珠（残余差异，记录未改）**：Coax `#272C31` 底 / `#394250` 边 vs 参考 `#2B303A` 底 / `#4C4F5A` 边。
  根因是 Coax 的 `CoaxFg05` / `CoaxLine70` 为**按页面底色预混**的实色，nx 的
  `color-mix(…, transparent)` 是就地与该处底色合成，于是在比页面底更亮的 transcript 面上偏暗 4–19/255。
  结构（fg 5% / line 70%）与 nx 一致，本轮不改，留作已知残差。
- **功能修复（本轮唯一代码改动）**：`Services/WorkerPool.cs` 的 `usage_update` 只认嵌套 `usage` 对象，
  而 MockAgent 与主会话通路发的是扁平 `totalTokens / inputTokens / outputTokens`，
  导致 worker 侧用量恒空、worker composer 的 ContextDonut 弧恒隐藏。现两种形态都认
  （`MainWindowViewModel` 的同一 case 早已按扁平字段读）。
  取证（before/after 同位置，两份样式旁证已存 `TestSpace/cmp80/`）：修复前
  `before-00m-worker-transcript.style.txt` 第二组为 `Path.donutArc.ok hidden`；修复后
  `after-00m-worker-transcript.style.txt` 同位置为 `Path.donutArc.ok [0,0 9x3] … bounds=(8,2 0.38x0.01)`；
  `00p-worker-model-switch` / `00j-session-tabs` 同样由 hidden 转活。构建 11 warning / 0 error。

**多模态取证的两条纪律（本轮踩到，写下来以免重犯）**

1. `view_image` 的图片块**返回顺序不一定等于调用顺序**（同一条回复里并列两张时本轮出现过反序）。
   认图要靠**内容特征**（品牌名、下拉选中值、已知像素色），不要靠调用顺序。
2. **颜色一律以像素采样为准，图只用于形状与布局**：本轮曾把 Coax 忙时的「停止」钮（`#4D3939` 锈红）
   误看成参考的发送钮，随后用裁剪文件的主色统计（`#414C5D` vs `#4D3939`）纠正。

**参考源量测口径已修正**

- 参考截图 2491×1316 = **1.25 真实 px / CSS px**，CSS 取景框 1993×1053；`.workers-nav` 宽 247.6 CSS ≈ nx 的 248
  （列扫描复核，见 `docs/design/2026-10-14-nx-to-coax-ui-map.md` 第八轮）。本文件早前写的 1.2727 作废。
- 主区导航区间 **CSS 612.8..860.4**（早前「CSS 936..1248」作废）；会话流行距参考 36.0–36.4 vs Coax 36.00，一致
  （早前「Coax 行高多 25–30%」作废）。

**主表状态修正（2026-10-19 逐条回查源码）**

`docs/design/2026-10-14-nx-to-coax-ui-map.md` 主表里 15 条标「未对标」的条目已落地并改为「已对标」：
批量工具行、历史行状态点、会话标签页、多步提问导航、worker 头像 + 状态点、折叠 rail、duty 徽标、
workflow 编辑器 / 运行输入 / 运行按钮 / 状态徽标 / 日志结果框、滚动到底、空状态、提示条。
仍属真差异的只有 WCI / 旁观 / VPN / 自动化四个 Coax 独有视图（nx 无对应选择器）与滚动条宽度（Fluent 模板不认）。

尚未取证（下一轮再做，不许当成已完成）：

- 弹层族（历史/设置/模态）的圆角/阴影/入场动效与 nx 的逐条对照。
- 代码块与行内码圆角、流式 caret 的对照核对（空态辉光已在第八轮核实）。
- （作废一条误读）曾把参考 worker 头第二行的会话标签 `s_34a3e6b9` 读成运行计时「`⏱ 3d34s`」。
  3 倍裁图（`TestSpace/cmp57/ref-worker-head-3x.png`）确认它是 `.session-tab`；参考的 worker 头没有计时，
  Coax 侧 `MainWindow.axaml:1258-1272` 已与 nx bundle 偏移 464525 的 DOM 逐项同构，此项不是缺口。
- 浅色主题包下 nx 的固定字面色（如箭头 `#81858C`）是否仍合适。

取证口径：`:pressed` / `:pointerover` 这类交互态在无头取证里无法触发，涉及交互态的条目只声明
「样式已编译进产物（编译期校验通过）」，不声明「效果已目视确认」。
