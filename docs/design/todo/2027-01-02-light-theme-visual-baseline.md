# 亮色主题（coax-light）视觉与像素基线

> 状态：只做基线取证，未改源码、未调主题色值。取证日期：2027-01-02。
> 工作树：`D:\SDK\COAX\.wci\worktrees\dev2`（分支 `dev2`，取证基线提交 `d63cd59`）。
> 证据目录：`artifacts\light-baseline\`（`artifacts/` 在 `.gitignore` 中，不入库；复现命令见 §2）。
> 截图窗口尺寸：1440×900；坐标均以窗口客户区左上角为原点。

## 1. 摘要

- **整体过亮**：亮色主界面几乎被纯白铺满。空态聊天页 `00-main.png` 纯白像素占 `65.8%`、亮度 ≥240 的像素占 `93.9%`、全图平均亮度 `249.1/255`；Files 相关截图纯白占 `61.1%–66.5%`（空态主界面 65.8% / 11-filetree 65.7% / 12-fileviewer 61.1% / 80-filetree 66.3% / 80b-filetree 66.5%）、高亮像素占 `93.8%–94.3%`（`12-fileviewer` 为 89.4%）；TODO / Automation / Channels / Mailbox 四页高亮像素占 `94.3%–94.9%`（Mailbox `82.0%`），平均亮度 `241.8–245.6`。设置页卡片外仍保持满亮白底 / `#F8F8F8` 侧栏，外层卡片 `#F3F3F3`、内层设置卡 `#EBF2F9`。
- **最严重的可读性缺陷在占位/输入文字**：5 个常用输入控件的前景与底色几乎同色，实测对比度仅 `1.02–1.10 : 1`：
  - 侧栏搜索占位 `Filter workspaces and sessions`：`#F4F4F4` on `#EEEEEE` = `1.05 : 1`
  - 聊天输入框占位 `Message Grok…`：`#F6F6F6` on `#F4F4F4` = `1.02 : 1`
  - Model 下拉框占位 `Model`（空模型列表态）：`#F4F4F4` on `#EEEEEE` = `1.05 : 1`
  - Files 面板筛选框占位：`#F4F4F4` on `#EEEEEE` = `1.05 : 1`；**已输入的 `edit` 同样近乎看不见**：`#F9F9F9` on `#EEEEEE` = `1.10 : 1`
  - 设置页筛选框占位 `Filter settings (name or config key)…`：`#F3F3F3` on `#ECECEC` = `1.06 : 1`
- **低对比边界**：输入框 / 卡片边界与底色的对比度均低于 3:1（非文本 UI 图形门槛）：设置卡片边框 `#D6DCE2` on `#FFFFFF` = `1.38 : 1`；侧栏搜索框边框 `#D8DEE4` on `#F8F8F8` = `1.28 : 1`；Model 下拉框边框 `#D5DBE1` on `#EEEEEE` = `1.20 : 1`；面板层级 `#F8F8F8` on `#FFFFFF` = `1.06 : 1`、`#F0F0F0` on `#F8F8F8` = `1.07 : 1`。
- **其他低对比**：禁用发送按钮圆形底 `#87B1D9` 上的最亮图标像素为 `#BCD4EA`，对比度 `1.47 : 1`；Notification Channels 的 `Disabled` 小徽章文字 `#5D6673` on `#DFDFE0` = `4.36 : 1`，低于普通小字 AA 4.5:1。
- **正常文字基线（可读）**：正文 `#1F2328` on `#FFFFFF` = `15.80 : 1`；次级文字 `#5D6673` on `#FFFFFF` / `#F8F8F8` / `#F0F0F0` / `#EBF2F9` 分别为 `5.81 / 5.47 / 5.10 / 5.15 : 1`；设置行标签 `#4F5762` on `#EBF2F9` = `6.48 : 1`；邮箱输入框占位 `#5D6673` on `#ECECEC` = `4.92 : 1`。这些均过 AA，主要问题集中在占位文字、禁用态、边界与大面积高亮。

## 2. 环境与复现命令

### 2.1 隔离 home 与构建

所有运行都使用独立 `CHATACP_HOME`：在 `<shot>\home\agents.json` 写入 `theme.uiTheme=coax-light`，未触碰真实 `~/.chatacp` 与主工作区。`run.ps1 -Shot <dir>` 会自动把 `CHATACP_HOME` 设为 `<dir>\home`，不会覆盖已有的 `agents.json`；这些 home 下未生成 `theme-packs` 目录。

```powershell
cd D:\SDK\COAX\.wci\worktrees\dev2

# 开发编译（本轮结果：EXIT=0，0 warning / 0 error，ELAPSED 33.9s）
pwsh -NoProfile -File build.ps1 -Dev -Fast -NoKill

# 每个取证目录的隔离主题配置（下面各命令前先执行；以 main 为例）
$home = 'artifacts\light-baseline\main\home'
New-Item -ItemType Directory -Force -Path $home | Out-Null
Set-Content -LiteralPath (Join-Path $home 'agents.json') -Encoding UTF8 -Value '{"theme":{"uiTheme":"coax-light"}}'
```

### 2.2 截图取证命令与结果

```powershell
# 1) 默认全量静默取证（空态聊天 + Files 面板 + 文件查看器等）
pwsh -NoProfile -File run.ps1 -Shot artifacts\light-baseline\main -ShotWait 20 -ShotExit -Quiet -Wait

# 2) 带自动对话的聊天主界面（对话正文 + 工具卡 + 输入栏）
pwsh -NoProfile -File run.ps1 -Shot artifacts\light-baseline\chat -AutoRun "列出当前目录文件" -ShotWait 15 -ShotExit -Quiet -Wait -NoBuild -OutDir artifacts\probe\bin

# 3) Files 面板筛选态（占位态 + 已输入 edit 的筛选态）
pwsh -NoProfile -File scripts\agent\probe.ps1 shot filetree -Dir artifacts\light-baseline\filetree -NoBuild -Full

# 4) 设置页 / 覆盖层
pwsh -NoProfile -File scripts\agent\probe.ps1 shot ui-surface -Dir artifacts\light-baseline\ui-surface -NoBuild -Full

# 5) 其他主页面（TODO / Automation / Mailbox / Channels）
pwsh -NoProfile -File scripts\agent\probe.ps1 shot mainpanel -Dir artifacts\light-baseline\mainpanel -NoBuild -Full

# 6) 重新计算像素采样表（脚本已归档在 artifacts 下）
pwsh -NoProfile -File artifacts\light-baseline\sampling\sample-screens.ps1
```

| 运行 | 结果 | 产物 |
|---|---|---|
| `main` 默认取证 | 探针影子重建 28.8s（0/0），`EXIT 0`；`png=43`；`err.txt=821 B`（mock/spawn 日志）；自动流程在 `23-paste` 抛 `IOException`（临时 PNG 被占用）中止，`run.ps1` 打印 `SHOT-CHECK-FAILED`；中止前产物完整有效 | `artifacts\light-baseline\main\`（`00-main.png`、`11-filetree.png`、`12-fileviewer.png`、`20-markdown.png`、`21-splitter.png`、`22-hover.png` 等 43 张 + 布局树/样式/`out.txt`/`err.txt`/`shot-error.txt`） |
| `chat` 自动对话 | `EXIT 0`；`png=47`；`err.txt=1381 B`；同样中止在 `23-paste`（`shot-error.txt` 记录同一位置） | `artifacts\light-baseline\chat\`（`00-main.png`、`45-turn-transcript.png`、`45b/45c` 等 47 张） |
| `filetree` 探针 | `total=12 pass=12 fail=0`，`exit=0`，`elapsedMs=12062`，`png=5`，`err.txt=0 B` | `artifacts\light-baseline\filetree\`（`80-filetree-git.png`、`80b-filetree-filter-git.png`、`80c/80d`） |
| `ui-surface` 探针 | `total=31 pass=30 fail=1`，`exit=1`，`elapsedMs=115403`，`png=5`，`err.txt=643 B`；唯一失败为既有设置卡片尺寸断言 `size=820x560`（大于 `CoaxOverlayW640=640`，本机文字缩放基线，与主题无关） | `artifacts\light-baseline\ui-surface\`（`00-main.png`、`71-ui-settings.png`、`71-ui-settings-diagnostics.png`、`71-ui-shortcuts.png`、`71-ui-palette.png`） |
| `mainpanel` 探针 | `total=19 pass=19 fail=0`，`exit=0`，`elapsedMs=32371`，`png=10`，`err.txt=589 B` | `artifacts\light-baseline\mainpanel\`（`90-mainpanel-{todo,automation,channels,mail,conversation,narrow-1024,narrow-980,workspace-rebind,workspace-restore}.png`） |

说明：`run.ps1` 会把应用 stderr 收进 `err.txt`，mock / spawn 日志导致 `err-bytes>0`，因此默认与专项运行也会打印 `SHOT-CHECK-FAILED`；本基线以截图、布局树、`probe.json` 与 `samples.txt` 为准。`main` / `chat` 的 `23-paste` 异常是默认取证流程在「删除被预览占用的临时 PNG」处抛错，源码未改，设置页与 Files 筛选态改由专项探针取证。

### 2.3 采样口径

- 采样脚本：`artifacts\light-baseline\sampling\sample-screens.ps1`；布局树坐标解析辅助：`artifacts\light-baseline\sampling\tree-rects.ps1`；完整输出：`artifacts\light-baseline\sampling\samples.txt`。
- 每个区域记录：`mode` = 区域内出现次数最多的 RGB（视为底色）、`extreme` = 与 mode 对比度最大的像素（视为文字/图形前景，附像素数与对比度）、`dark` / `light` = 区域最暗/最亮像素。
- 对比度用 WCAG 2.x 相对亮度公式计算：`(L1+0.05)/(L2+0.05)`，真实渲染 RGB 取整到 8 位。抗锯齿会让字形边缘像素介于前景与背景之间；表中同时给出 `style.txt` 中的声明色（有样式转储的截图）和实际渲染像素。设置页未生成样式转储，只以像素采样为准。
- 所有采样区域都从控件外框向内缩进 2–12 px 以避开 1px 边框；边框色单独按像素行扫描。

## 3. 截图清单与覆盖

| 界面 | 关键截图（相对 `artifacts\light-baseline\`） | 说明 |
|---|---|---|
| 聊天主界面（空态，含输入区 + Model 控件） | `main\00-main.png`、`main\11-filetree.png`、`main\21-splitter.png` | 1440×900；左侧栏、空态会话、输入壳、`Model` 标签与下拉框、Files 面板、文件查看器；`main\00-main.tree.txt` / `.style.txt` 提供坐标与声明色 |
| 聊天主界面（对话态） | `chat\00-main.png`、`chat\45-turn-transcript.png` | `-AutoRun "列出当前目录文件"` 后的对话、工具批、提权/表单卡片、输入栏；对话态模型下拉显示 `Grok 4.7` / `high` |
| Files 面板（筛选框空态 / 输入态） | `filetree\80-filetree-git.png`、`filetree\80b-filetree-filter-git.png` | `80b` 已输入 `edit`，树被筛到 `edit.txt` / `untracked.txt`，标题显示 `Filtered 2 files`；两张均含 Filter 输入框 |
| 设置页 | `ui-surface\71-ui-settings.png`、`ui-surface\71-ui-settings-diagnostics.png`、`ui-surface\71-ui-palette.png`、`ui-surface\71-ui-shortcuts.png` | `71-ui-settings` 为设置卡片 + Runtime toggles 行；`71-ui-settings-diagnostics` 为展开诊断节后的同位置截图 |
| TODO Queue 页 | `mainpanel\90-mainpanel-todo.png` | 空态页头、状态筛选芯片、空态面板与 `New TODO` 主按钮 |
| Automation 页 | `mainpanel\90-mainpanel-automation.png` | 页头、`Enabled/Paused/All`、`Search tasks` 输入框、空态面板 |
| Notification Channels 页 | `mainpanel\90-mainpanel-channels.png` | 两个渠道行（Disabled / Enabled）、状态徽章、元信息 |
| Mailbox 页 | `mainpanel\90-mainpanel-mail.png` | 账户/规则、编辑表单、密码与 OAuth2 输入框占位文案 |
| 布局/窄窗覆盖 | `mainpanel\90-mainpanel-narrow-1024.png`、`mainpanel\90-mainpanel-narrow-980.png`、`mainpanel\90-mainpanel-conversation.png` | 窄窗与工作区重绑/恢复不参与本轮像素采样，仅证明可到达与截图覆盖 |
| 放大裁剪（供人工核对） | `crops\00-sidebar-search-x4.png`、`crops\00-composer-x3.png`、`crops\00-model-x4.png`、`crops\71-settings-filter-x3.png`、`crops\71-settings-rows-x2.png`、`crops\80b-filter-edit-x4.png`、`crops\90-channels-rows-x2.png`、`crops\90-mail-form-x2.png` | 最近邻放大，直接展示占位文字几乎与底色融合 |

## 4. 过亮区域证据

### 4.1 全图亮度统计

| 截图 | 纯白 `#FFFFFF` 占比 | 近白（min RGB ≥250） | 高亮（min RGB ≥240） | 平均亮度（0–255） |
|---|---:|---:|---:|---:|
| `main\00-main.png`（空态聊天） | 65.8% | 68.7% | 93.9% | 249.1 |
| `main\11-filetree.png` | 65.7% | 68.7% | 93.8% | 249.0 |
| `main\12-fileviewer.png` | 61.1% | 64.0% | 89.4% | 244.2 |
| `filetree\80-filetree-git.png` | 66.3% | 69.2% | 94.2% | 249.6 |
| `filetree\80b-filetree-filter-git.png` | 66.5% | 69.4% | 94.3% | 249.8 |
| `chat\00-main.png`（对话态） | 58.4% | 60.3% | 85.0% | 246.7 |
| `ui-surface\71-ui-settings.png` | 28.2% | 28.6% | 58.9% | 238.0 |
| `mainpanel\90-mainpanel-todo.png` | 13.5% | 13.5% | 94.9% | 244.9 |
| `mainpanel\90-mainpanel-automation.png` | 13.6% | 13.6% | 94.5% | 244.9 |
| `mainpanel\90-mainpanel-channels.png` | 13.8% | 13.8% | 94.3% | 245.6 |
| `mainpanel\90-mainpanel-mail.png` | 13.6% | 13.6% | 82.0% | 241.8 |

### 4.2 关键区域底色

| 界面 / 区域 | 位置（1440×900 窗口坐标） | 实测 RGB（mode） | 说明 |
|---|---|---|---|
| 聊天会话区页面底 | `[700,380 60×40]`（`main\00-main.png`） | `255,255,255` `#FFFFFF` | 纯白大面积；`chat\00-main.png` 同位置同为 `#FFFFFF` |
| 左侧栏底 | `(240,250)` / `(250,470)` / `(150,860)`（`main\00-main.png`） | `248,248,248` `#F8F8F8` | 与主区白底差 `1.06 : 1` |
| 聊天输入壳底 | `[305,765 386×114]`（`main\00-main.png`） | `244,244,244` `#F4F4F4`（点 `500,790`） | 输入壳相对白底差异也很弱；上边框像素 `#AAABAC`（见 §6） |
| Files 面板底 / 文件查看器底 | `[740,400 200×60]`（`main\00-main.png`、`filetree\*.png`） | `255,255,255` `#FFFFFF` | 文件树与查看器均为白底；`80b` 空白区域全白 |
| 设置卡片外层底 | `(1120,200)`、`(1120,700)`（`ui-surface\71-ui-settings.png`） | `243,243,243` `#F3F3F3` | 卡片范围 `[310,170 820×560]`（布局树） |
| 设置内层设置卡底 | `(1000,710)`、`(400,700)`（`ui-surface\71-ui-settings.png`） | `235,242,249` `#EBF2F9` | 整个 Runtime toggles 行区的大面积浅蓝灰底 |
| 设置页卡片外背景（右侧主区 / 侧栏） | `[1250,600 30×30]` / `[120,360 80×40]` | `#FFFFFF` / `#F8F8F8` | 与未开设置时一致，未观察到压暗 scrim，卡片外仍满亮 |
| 设置筛选框底 | `[335,215 770×24]` | `236,236,236` `#ECECEC` | 聚焦态有蓝色描边，但底色与文字接近 |
| TODO / Automation / Channels / Mailbox 页面底 | `[700,500 60×40]`（四页） | `#F8F8F8`（TODO / Automation / Channels）；Mailbox 点 `[700,500]` 为 `#F4F4F4` | 页头/卡片区域多为 `#FFFFFF` |
| 四页空态面板 / 列表卡片底 | `[350,210 60×40]`（TODO / Automation）、`[360,175 60×40]`（Channels）、`[1000,210 60×30]`（Mailbox） | `240,240,240` `#F0F0F0`；Mailbox 账户卡 `#F0F0F0`，编辑区 `#F5F5F5` / 输入框 `#ECECEC` | 面板层级 `#F0F0F0` on `#F8F8F8` = `1.07 : 1` |

**过亮定位小结**

1. 空态聊天主界面（`main\00-main.png`）：会话区 `x≈280–720`、Files 树区 `x≈730–992`、文件查看器区 `x≈1000–1430` 全为 `#FFFFFF`，加上 `#F8F8F8` 侧栏，整图 93.9% 像素 ≥240，平均亮度 249.1；只有输入壳（`#F4F4F4`）和少量浅灰描边打断白场。
2. Files 面板（`main\11-filetree.png`、`filetree\80-filetree-git.png`、`80b-filetree-filter-git.png`）：文件树与查看器均为白底，`80-filetree` 与 `80b` 纯白分别 66.3% / 66.5%，高亮 94.2% / 94.3%。
3. 设置页（`ui-surface\71-ui-settings.png`）：卡片 `[310,170 820×560]` 叠在未压暗的亮色背景上；卡片外右侧 `#FFFFFF`、左侧栏 `#F8F8F8`。卡片本身 `#F3F3F3` → 内层 `#EBF2F9` → 输入框 `#ECECEC`，相邻层差约 1.06–1.10，边界只靠 1px `#D6DCE2`（1.38:1）和阴影区分。
4. 其余主页面（`mainpanel\90-mainpanel-*.png`）：页面底 `#F8F8F8`、空态/列表底 `#F0F0F0`，四页 94.3%–94.9% 像素 ≥240（Mailbox 因表单/输入区面积大，≥240 占 82.0%），平均亮度 241.8–245.6。

## 5. 看不清的文字与低对比证据

### 5.1 高危：占位 / 输入文字几乎不可见

| # | 界面与截图 | 控件 / 坐标 | 实测底色 | 实测文字像素（含像素数） | 实测对比度 | 声明样式（若有） | 目视结果 / 裁剪图 |
|---:|---|---|---|---|---:|---|---|---|
| 1 | 聊天主界面 `main\00-main.png`（`chat\00-main.png` 同位置复现） | 侧栏搜索框占位 `Filter workspaces and sessions`，占位文本 `[42,79 217×14]`，输入框 `[11,70 259×32]` | `#EEEEEE` `238,238,238` | `#F4F4F4` `244,244,244`（n=271） | **1.05 : 1** | `00-main.style.txt`：`TextBox.sideFilter` bg `#FFEEEEEE` line `#FFD8DEE4`；占位 `TextBlock` `fg=#FFF9F9F9`（声明色对 `#EEEEEE` 为 1.10 : 1） | 放大图 `crops\00-sidebar-search-x4.png`：占位文字只呈极淡白雾，正常观看几乎看不见 |
| 2 | 聊天主界面 `main\00-main.png` / `chat\00-main.png` | 输入框占位 `Message Grok… (Enter to send, Shift+Enter for a new line; / commands, @ mentions files)`，占位块 `[313,773 370×58]`（`op=0.7`），采样内区 `[317,777 362×50]` | `#F4F4F4` `244,244,244` | `#F6F6F6` `246,246,246`（n=1532） | **1.02 : 1** | `00-main.style.txt`：占位 `TextBlock` `fg=#FFF9F9F9`；`00-main.tree.txt`：`TextBlock#PART_Placeholder ... op=0.7` | `crops\00-composer-x3.png`：输入区上部空白，仅放大后可辨认极淡字影；对话态（`chat\00-main.png`）同样几乎不可见 |
| 3 | 聊天主界面 `main\00-main.png`（空模型列表态） | `ComboBox#ComposerModelSelect` 占位 `Model` `[427,849 34×14]`，下拉框 `[419,842 62×28]` | `#EEEEEE` `238,238,238` | `#F4F4F4` `244,244,244`（n=60） | **1.05 : 1** | `00-main.style.txt`：`ComboBox` bg `#FFEEEEEE` line `#FFD5DBE1`；占位 `fg=#FFF9F9F9` | `crops\00-model-x4.png`：下拉框里 `Model` 几乎不可见，只能看到右侧下拉箭头；左侧标签 `Model` `[373,848 40×15]` 为 `#5D6673` on `#F4F4F4` = `5.28 : 1` 可读，因此控件可定位但取值不可读。对话态 `chat\00-main.png` 已选模型后文字恢复可读 |
| 4 | Files 面板 `main\00-main.png`、`filetree\80-filetree-git.png` | Filter 输入框空态占位 `Filter files (name / relative path)`，`TextBox#FtFilter` `[734,84 254×22]` | `#EEEEEE` `238,238,238` | `#F4F4F4` `244,244,244`（n=280） | **1.05 : 1** | `80-filetree-git.style.txt`：占位 `TextBlock` `fg=#FFF9F9F9` | 空态筛选框只看到浅灰圆角条，看不到占位提示 |
| 5 | Files 面板筛选态 `filetree\80b-filetree-filter-git.png` | 已输入的筛选文本 `edit`（`TextBox#FtFilter` tree 记录 `text='edit'`）；文本区 `[743,88 120×14]`，输入框 `[734,84 254×22]` | `#EEEEEE` `238,238,238` | `#F9F9F9` `249,249,249`（n=21；整框 n=26） | **1.10 : 1** | 树中 `TextBox#FtFilter.ftFilter [0,34 262×26] text='edit'`；`80b` 无样式转储，按像素判定 | `crops\80b-filter-edit-x4.png`：虽然树已被筛到 2 个文件（`edit.txt`、`untracked.txt`），筛选框内 `edit` 仍近乎不可见（白色字影） |
| 6 | 设置页 `ui-surface\71-ui-settings.png` | 设置筛选框占位 `Filter settings (name or config key)…`，`TextBox` `[329,211 782×32]`，占位 `TextBlock#PART_Placeholder` `[338,220 764×14]` | `#ECECEC` `236,236,236` | `#F3F3F3` `243,243,243`（n=318） | **1.06 : 1** | `71-ui-settings.tree.txt`；无样式转储，按像素判定。聚焦蓝色描边可见 | `crops\71-settings-filter-x3.png`：占位文字为极淡浅灰白，正常观看难以辨认 |

### 5.2 其他低对比元素

| 元素 | 截图 / 坐标 | 实测值 | 对比度 | 说明 |
|---|---|---|---:|---|
| 禁用发送按钮图标 | `main\00-main.png`，`Button.sendBtn.:disabled` `[651,839 34×34]`，`op=0.45` | 圆形底 `#87B1D9`；图标内区 `[657,845 22×22]` 最亮像素 `#BCD4EA`（n=2） | 实测 **1.47 : 1**；若按纯白图标理论值 `#F9F9F9` vs `#87B1D9` 为 2.14 : 1 | 非文本 UI 图形门槛 3:1；`crops\00-composer-x3.png` 中发送箭头几乎融进浅蓝圆 |
| 通知渠道 `Disabled` 徽章文字 | `mainpanel\90-mainpanel-channels.png`，`[466,140 70×18]` | 徽章底 `#DFDFE0`（`223,223,224`）；文字 `#5D6673`（n=95） | **4.36 : 1** | 小号状态文字低于 AA 4.5 : 1；`crops\90-channels-rows-x2.png` |
| 设置卡片边框 | `ui-surface\71-ui-settings.png`，卡片边 `x=310` / `y=170` | 边框 `#D6DCE2` `214,220,226`；外部白 `#FFFFFF` / 侧栏 `#F8F8F8` | `1.38 : 1`（白底）/ `1.30 : 1`（侧栏底） | 非文本边界 <3:1 |
| 侧栏搜索框边框 | `main\00-main.png`，`x=120, y=70` | 边框 `#D8DEE4` `216,222,228`；底 `#EEEEEE`，侧栏 `#F8F8F8` | `1.17 : 1`（对填充）/ `1.28 : 1`（对侧栏） | 声明 `line=#FFD8DEE4` |
| Model 下拉框边框 | `main\00-main.png`，`[419,842 62×28]` | 边框声明 `#D5DBE1`；填充 `#EEEEEE`；外部输入壳 `#F4F4F4` | `1.20 : 1`（对填充）；填充对输入壳 `1.05 : 1` | 下拉边界很弱 |
| 聊天输入壳上边框 | `main\00-main.png`，`x=498..504, y=762` | 实测 `170,171,172` `#AAABAC`；壳底 `#F4F4F4` / 外部 `#FFFFFF` | `2.09 : 1`（对壳底）/ `2.30 : 1`（对白底） | 声明 `line=#381F2328`（22% 墨色叠底），实测边框仍低于 3:1 |
| Files 筛选框边界 | `main\00-main.png` / `filetree\80-filetree-git.png`，`x=800, y=80..85` | `y80–81=#FFFFFF`，`y82` 起为 `#EEEEEE` | 填充对白底 `1.16 : 1`；行扫描未见独立深色边框像素 | 筛选框几乎只靠浅灰填充与白底区分 |
| 页面/面板层级差 | 四页主面板 | `#FFFFFF` / `#F8F8F8` / `#F0F0F0` | `#F8F8F8` on `#FFFFFF` = `1.06 : 1`；`#F0F0F0` on `#F8F8F8` = `1.07 : 1` | 层级几乎不可分 |

### 5.3 对照：可读文字基线

| 文字 / 位置 | 实测或声明值 | 底色 | 对比度 |
|---|---|---|---:|
| 正文 / 文件名（`main\00-main.png` 文件树、`filetree\80-filetree-git.png` 文件行） | `#1F2328` | `#FFFFFF` | 15.80 : 1 |
| 空态标题（Automation / TODO） | `#1F2328` | `#F0F0F0` | 13.86 : 1 |
| 侧栏标签 `AGENT` / `WORKSPACE` / `MEMORY` | `#5D6673` | `#F8F8F8` | 5.47 : 1 |
| 主页面副标题（`Scheduled tasks…` / `Autopilot…`） | `#5D6673` | `#FFFFFF` | 5.81 : 1 |
| 空态说明（`Let the agent…` / `Add a TODO…`） | `#5D6673` | `#F0F0F0` | 5.10 : 1 |
| 设置行说明 / 保存提示（`This run only…` / `Saved to agents.json`） | `#5D6673` | `#EBF2F9` | 5.15 : 1 |
| 设置行标签（`Approval mode` 等） | `#4F5762` | `#EBF2F9` | 6.48 : 1 |
| 设置行取值（`Auto-approve` 等） | `#1F2328` | `#EBF2F9` | 13.99 : 1 |
| 邮箱输入框占位（`Saved in mail service – leave blank to keep`） | `#5D6673` | `#ECECEC` | 4.92 : 1 |
| 渠道行元信息（`chat oc_***be · app cli***be`） | `#4F5762` | `#F0F0F0` | 6.42 : 1 |
| git 状态色（修改 / 新增 / 删除，`filetree\80-filetree-git.png`） | `#9A6700` / `#1A7F37` / `#CF222E` | `#FFFFFF` | 4.87 / 5.08 / 5.36 : 1（小字刚过 4.5） |

### 5.4 根因线索（仅记录观察）

- `main\00-main.style.txt`、`filetree\80-filetree-git.style.txt` 中，侧栏搜索、Files 筛选、聊天输入占位、Model / Effort 空占位的 `TextBlock` 声明前景都是 `fg=#FFF9F9F9`，与浅色底 `#EEEEEE` / `#F4F4F4` 基本同亮度；实际渲染还带占位透明度（`op=0.7` / 模板透明度），进一步降到 `#F4F4F4` / `#F6F6F6`。
- 设置筛选框、Files 筛选已输入文本的渲染像素分别为 `#F3F3F3`、`#F9F9F9`，同样落在近白区间；后续调整需要在主题资源层统一占位前景与输入前景，而不是逐控件修色。
- 对比参照：同一主题下 `#1F2328` / `#5D6673` / `#4F5762` 的文字读数正常（§5.3），说明问题集中在占位 / 输入 / 禁用态与浅色边界令牌。

## 6. 证据文件路径

所有路径相对 `D:\SDK\COAX\.wci\worktrees\dev2\artifacts\light-baseline\`：

- 主流程：`main\00-main.png`、`main\00-main.tree.txt`、`main\00-main.style.txt`、`main\00-main.tokens.txt`、`main\11-filetree.png`、`main\12-fileviewer.png`、`main\20-markdown.png`、`main\21-splitter.png`、`main\22-hover.png`、`main\shot-error.txt`、`main\out.txt`、`main\err.txt`；同目录共 43 张 PNG 与对应布局树/样式转储。
- 对话态：`chat\00-main.png`、`chat\45-turn-transcript.png`、`chat\45-turn.rows.txt`、`chat\shot-error.txt`；同目录共 47 张 PNG。
- Files 筛选：`filetree\80-filetree-git.png`、`filetree\80-filetree-git.tree.txt`、`filetree\80-filetree-git.style.txt`、`filetree\80b-filetree-filter-git.png`、`filetree\80b-filetree-filter-git.tree.txt`、`filetree\80c-*`、`filetree\80d-*`、`filetree\probe.json`。
- 设置页：`ui-surface\71-ui-settings.png`、`ui-surface\71-ui-settings.tree.txt`、`ui-surface\71-ui-settings-diagnostics.png`、`ui-surface\71-ui-settings-diagnostics.tree.txt`、`ui-surface\71-ui-palette.png`、`ui-surface\71-ui-shortcuts.png`、`ui-surface\00-main.png`、`ui-surface\probe.json`、`ui-surface\71-ui.probe.txt`。
- 主页面：`mainpanel\90-mainpanel-todo.png`、`90-mainpanel-automation.png`、`90-mainpanel-channels.png`、`90-mainpanel-mail.png`、`90-mainpanel-conversation.png`、`90-mainpanel-narrow-1024.png`、`90-mainpanel-narrow-980.png`、`90-mainpanel-workspace-rebind.png`、`90-mainpanel-workspace-restore.png` 及对应 `.tree.txt`、`mainpanel\probe.json`。
- 放大裁剪：`crops\00-sidebar-search-x4.png`、`crops\00-composer-x3.png`、`crops\00-model-x4.png`、`crops\71-settings-filter-x3.png`、`crops\71-settings-rows-x2.png`、`crops\80b-filter-edit-x4.png`、`crops\90-channels-rows-x2.png`、`crops\90-mail-form-x2.png`。
- 采样与复现：`sampling\samples.txt`（完整读数）、`sampling\sample-screens.ps1`、`sampling\tree-rects.ps1`；运行日志在 `logs\*.out.txt` / `logs\*.err.txt`。

## 7. 未验证项与限制

- `main` 与 `chat` 的默认取证流程均在 `23-paste` 处中止（`shot-error.txt`：`System.IO.IOException: The process cannot access the file '...\coax-paste-*.png' because it is being used by another process`，位于 `MainWindow.Evidence.cs:1749`）；因此 `24-file-filter` 与默认流程中的 `36-auth` 设置页未生成，设置页与 Files 筛选态由 `ui-surface` / `filetree` 专项探针补齐。该异常与本轮主题无关，未改源码。
- `ui-surface` 探针 30/31：唯一失败为设置卡片尺寸 `820×560` 超过 `CoaxOverlayW640=640`（既有环境/文字缩放基线，见记忆与本轮 `probe.json`），非视觉主题回归；真实鼠标点击交互未验证。
- 未做真实鼠标点击/悬停：主题菜单弹层、设置筛选框输入态、Files 筛选框聚焦输入、发送按钮可用态等交互中的动态颜色未截图；只采到探针设置的状态（`80b` 为程序设置 `Filter=edit` 后的筛选态；`71-ui-settings` 为聚焦态筛选框）。
- 仅覆盖 1440×900 默认窗口尺寸；未覆盖不同 DPI / 文字缩放、窄窗下的文字截断（`mainpanel\90-mainpanel-narrow-*.png` 已有截图但未做像素采样）、系统高对比度模式与多显示器。
- 设置页 `71-ui-settings-diagnostics.png` 与 `71-ui-settings.png` 的可见上半区基本一致（诊断节位于可视区域下方），本轮未对展开后的诊断字段另做采样；如后续调整设置页，需滚动后补拍。
- 采样为 8 位 sRGB 像素；抗锯齿与占位透明度会让字形边缘像素偏离声明色，正文中已同时标注声明色与实际渲染像素。设置页没有样式转储，其颜色结论仅来自截图像素。
- 证据目录 `artifacts\light-baseline\` 被 `.gitignore` 忽略，不在本次提交中；其他机器需按 §2 命令复现。所有临时采样脚本已归档到 `artifacts\light-baseline\sampling\`，未改仓库源码。

## 8. 供后续调整对照的优先项（建议，不在本轮实施）

1. **P0：统一修复浅色占位 / 输入前景令牌**：让 `TextBox.sideFilter`、`TextBox.ftFilter`、`ComposerInput`、`ComboBox` 空占位、设置筛选框 `.field` 使用可读的 `CoaxMuted`（`#5D6673`）或更深色，并确保已输入文本走 `CoaxFg`（`#1F2328`）；至少满足普通文字 4.5:1。修复后应复跑本基线 §5.1 的 6 个位置并回读像素。
2. **P1：拉开亮色表面层级**：当前 `#FFFFFF` / `#F8F8F8` / `#F0F0F0` / `#EBF2F9` / `#F3F3F3` 相邻层差只有 1.05–1.10；可考虑主工作区降白、卡片与输入框分层、提高 1px 边界的对比或增加可见表面差，并将设置覆盖层补上压暗 scrim 或提高卡片边界对比，目标是非文本边界 ≥3:1。
3. **P1：禁用态可读性**：发送按钮禁用态（圆形 `#87B1D9` + 图标 `#BCD4EA`，1.47:1）与 Channels `Disabled` 徽章（4.36:1）需要提高对比或改用不依赖低亮度的禁用表达。
4. **P2：补交互态与新截图**：调整后补拍 Settings 筛选输入、Theme 弹层、Files 筛选聚焦/输入态、发送按钮可用态、预览/悬停与窄窗；保留 `artifacts\light-baseline\` 基线并用同位置像素对照。
