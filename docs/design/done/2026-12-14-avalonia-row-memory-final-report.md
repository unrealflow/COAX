# Avalonia 行内存研究 - 最终报告（2026-12-14）

> 复核：main 22c8dab「单条消息内存整改 M1–M8」已合入；本文件的收益预估已按该基线修订。

> 仓库 D:\SDK\COAX-dev2，分支 dev2；临时项目 TestSpace/rowmem（gitignored）。
> 未修改 desktop/Coax.Desktop、Coax.AcpHost、server 与 Electron 源码。

## 1. 结论

在保留行内交互 + 两栈同口径 Markdown 渲染的条件下，Avalonia 三个真实 Grok 会话的 window 总专用字节增量（private commit）都落在同一会话 Electron 的 1.5x 以内，且 IL 与 AOT 两个版本同时通过：

| 会话 | IL | AOT | Electron | 门槛 1.5x | 比值 IL / AOT |
|---|---:|---:|---:|---:|---|
| S1 | 21.50 | 18.40 | 25.03 | 37.54 | 0.86x / 0.74x |
| S2 | 22.28 | 20.30 | 21.07 | 31.60 | 1.06x / 0.96x |
| S3 | 28.68 | 26.16 | 24.12 | 36.19 | 1.19x / 1.08x |

full 形态（全行入模型、视口 12 行）同样远低于门槛：IL 63.6-98.0、AOT 60.4-98.4，Electron 154.2-430.1 MiB。
## 2. 达标实现

mdrow：每行一个 SelectableTextBlock 富文本控件。

- header（kind / tool / status）作为首个 run；
- Markdown 走 run 级样式：标题加粗放大、代码 12 px 等宽、列表圆点、引用竖线斜体、链接蓝色下划线；
- 选择：控件原生选择；复制、折叠：行右键菜单；链接：命中测试后 Launcher.LaunchUriAsync；
- 正文只在行进入视口时构建（EffectiveViewportChanged），行本身始终存在于视觉树。

Electron 对侧：每行 .row + 块级 Markdown DOM + 行内复制/折叠按钮 + shell.openExternal，正文同样惰性插入，保证对比口径一致。

## 3. 关键发现

1. 成本主项是文本整形，不是 Markdown 解析：240 行全量整形（无论 1 个还是 2,686 个控件）都要 200 MiB 级；把整形限制在视口行后降到 18-29 MiB。
2. 每行控件树有固定底价：240 个行容器加 3 个 TextBlock 约 36.9 MiB；收敛到每行一个富文本控件约 19.5 MiB。
3. 虚拟化与交互可以并存：保留每行独立控件（可选择、可右键、可点击链接）不妨碍把整形推迟到视口内，与 TranscriptVirtualizingPanel 的产品方向一致。
## 4. 与 COAX 现状的对照

| 研究做法 | COAX 是否需要 |
|---|---|
| 行级虚拟化 | 已有 TranscriptVirtualizingPanel |
| 逐行高度估算与缓存 | 已有 RowHeightCache / EstimatedRowHeight |
| 只整形视口行 | 已是产品方向；本报告量化收益约 7-10 倍 |
| 整段会话单控件自绘 | 不建议，且按新约束不作为验收实现 |
| 固定 42 字符行高 | 仅估算，不能当真高 |
| 正文放非托管 UTF-8 | 只搬字节，不改 private commit |

可直接借鉴三点：

1. 折叠态预览只整形切片（思考尾段、用户提示头部），展开态才用全文；
2. 超长工具/代码段的展开态做行窗口化控件；
3. Markdown 渲染用每行一个富文本控件加 run 级样式，不要再拆成每块一个控件。

## 5. 口径与偏差（必须与结论同时阅读）

- 1.5x 只约束 window 的 private commit 增量；pwsp 与托管堆仅作跟踪。
- 原生 mdrow 与 Electron DOM 结构不同：原生是单富文本控件内的 run 级样式，Electron 是块级 DOM（代码块有独立背景）。两栈 Markdown 块/代码块/链接计数一致（1618/39/71、1715/34/0、2484/11/22），但像素级外观未做 parity 断言。
- 原生复制/折叠在右键菜单，Electron 在行内按钮；功能等价、位置不同。
- 图片只统计占位/链接，未解码；工具卡未做独立折叠面板。
- full 形态 Electron S2 分母 MAD 7.37 MiB（超过 2 MiB），该分母判噪声不足，未用于判定。
- 隐藏桌面、软件合成；真机 GPU 与可见桌面未验证。
- 迁移回 COAX 需单独一轮验收：真实控件、主题、Markdown 管线、无障碍与选择回归。
## 6. 复现

    pwsh -NoProfile -File TestSpace/rowmem/scripts/build-variants.ps1
    pwsh -NoProfile -File TestSpace/rowmem/scripts/run-matrix.ps1 -Sessions S1,S2,S3 -Versions IL,AOT -Modes window -Repeats 5 -Settle 5 -Sample 10 -Template mdrow -OutDir results\matrix-md -NativeOnly
    pwsh -NoProfile -File TestSpace/rowmem/scripts/run-matrix.ps1 -Sessions S1,S2,S3 -Versions E -Modes window -Repeats 5 -Settle 5 -Sample 10 -OutDir results\matrix-md-electron -ElectronOnly
    python TestSpace/rowmem/scripts/eval-md.py
    python TestSpace/rowmem/scripts/eval-md-full.py
    python TestSpace/rowmem/scripts/parity-md.py

产物：`results/matrix-md*/`、`results/parity-md.json`、`results/build.json`。

> 上述脚本与产物位于测试开发工作区 `D:\SDK\COAX-dev2\TestSpace\rowmem`（gitignored），主工作区 `D:\SDK\COAX` 不包含该目录；在主工作区直接复制命令前需先切到测试区。
## 7. main M1–M8 整改后的复核与对 COAX 收益预估

复核 `main` 22c8dab「单条消息内存整改 M1–M8」（289 测试通过）。该波提交先吃掉了模型层大头，
因此本报告的定位应下调为：**方法论 / 护栏价值为主，直接 MiB 收益为单数字量级**。

### 7.1 已被 M1–M8 覆盖（本报告的对应建议作废）

| 本报告建议 | main 现状 |
|---|---|
| 去掉正文重复副本 | 已做：流缓冲收尾释放，续写从 Text 懒重建 |
| 收敛工具正文重复持有 | 已做：SetBodySlice + 首尾预算预览 + 落盘独立前缀 |
| 变更账本瘦身 | 已做：ChangeEntry 不再常驻 After、DiffLines 按需 |
| 观测设施 | 已做：RowModelStats + 每小时 MemoryLog |

### 7.2 复核后仍然成立的缺口

| 位置 | main 现状 | 影响 |
|---|---|---|
| App.axaml 239-241 promptPreview | 仍 Text=Text + MaxLines=3 | 折叠用户提示整形全文 |
| App.axaml 353-357 / 490-494 | 思考预览仍把完整 Text 交给 MarkdownBlock（TailClipHost 只裁显示） | 折叠思考段整形全文 |
| MarkdownBlock | 仍每块一个 SelectableTextBlock | 展开行成本随块数线性增长 |
| SessionMemoryBudget | RowChars 40K / ToolBodyChars 64K / 预览 16K | 长行仍然存在 |
| TranscriptVirtualizingPanel | 只实现视口内容器 | 行级虚拟化已是产品现状，本报告该结论已落地 |

工具卡预览已是切片（FoldPreviewText FullText=PreviewSource），不需要再改。

### 7.3 整形成本系数（工作台实测，Avalonia 12.1.4，mdrow，IL）

| 单行字符数 | private commit 增量（3 次） |
|---:|---|
| 1,000 | 3.34 MiB |
| 10,000 | 3.30 / 3.45 MiB |
| 40,000 | 6.25 / 5.59 / 5.39 MiB（中位 5.59） |

斜率约 0.057 MiB / 1,000 字符 → 一条 40K 字行整段整形约 +2.2 MiB（下界）。

### 7.4 预估收益

| 项 | 预估 | 置信度 |
|---|---|---|
| 折叠预览只整形切片（用户提示 + 思考） | 3–7 MiB（0.3%–0.7% 峰值） | 中 |
| 展开态超长段行窗口化 | 首次展开 few MiB | 低 |
| 展开行改单富文本控件（替代每块一控件） | 视口内 few MiB，单行约降 1.9x | 低（需重做链接命中/选择） |
| 整段会话单控件自绘 | 不计入（按新约束不可用） | — |
| 可动上限 | 视觉相关内存仅在 14% 原生活动份额内，可动 < 2% 峰值 | 高 |

> 提醒：实验室「240 行 63→19 MiB」不能作为 COAX 收益引用 —— COAX 已行级虚拟化，
> 该数字对应的是「240 行同时物化」的实验室场景。

### 7.5 修订后的落地顺序

1. **折叠预览切片**（用户提示头段、思考尾段）：改动小、可 A/B，预期 3–7 MiB。
2. 用 RowModelStats/MemoryLog 做前后同位置对照（5 次中位 + MAD）。
3. 展开态长段窗口化 / 单富文本行：先原型测量，再决定是否投入。

## 8. 与最新 main 的同步记录

- 同步时间：2026-12-14 18:2x（本机）
- 同步基线：`main` = `origin/main` = **22c8dab** `feat(desktop): 单条消息内存整改 M1–M8`
- 文档存放位置：`D:\SDK\COAX`（主工作区，main 分支）。`D:\SDK\COAX-dev2`（测试开发工作区）中的副本已移除，测试区不再保留交付文档。
- 说明：本文件引用的事实全部取自 `D:\SDK\COAX` 的 `main@22c8dab`；实验工作台在 `D:\SDK\COAX-dev2`（测试开发工作区，gitignored `TestSpace/rowmem`）。

### 8.1 同步时逐项复核的锚点（`git show main:`，路径 + 行号 + 符号）

| 路径 | 行号 | 事实 | 本报告用途 |
|---|---:|---|---|
| `desktop/Coax.Desktop/App.axaml` | 239-241 | `SelectableTextBlock` `promptPreview`，`Text="{Binding Text}"` `MaxLines="3"` | 折叠用户提示仍整形全文 |
| `desktop/Coax.Desktop/App.axaml` | 353-357 / 490-494 | `TailClipHost` → `MarkdownBlock Text="{Binding Text}"` | 折叠思考段仍整形全文 |
| `desktop/Coax.Desktop/App.axaml` | 420 / 545 | `FoldPreviewText FullText="{Binding PreviewSource}"` | 工具卡预览已是切片 |
| `desktop/Coax.Desktop/ViewModels/Rows.cs` | 1664 / 230-239 | `PreviewSource` 现切；`ToolOutputStore.BuildPreviewSource` | 同上（模型层证据） |
| `desktop/Coax.Acp/SessionMemoryBudget.cs` | 15 / 24 / 27 / 33 / 48 | `LiveRows 400`、`RowChars 40_000`、`ToolBodyChars 64_000`、`ToolOutputPreviewChars 16_384`、`TranscriptEntries 2_000` | 长行上限未变 |
| `desktop/Coax.Desktop/Controls/MarkdownBlock.cs` | 315 / 426 / 455 / 640 / 823 | 5 处 `new SelectableTextBlock`，长围栏走 `CodeText` | 每行仍是多控件 |
| `desktop/Coax.Desktop/Views/MainWindow.axaml` | 636 / 863 / 2766 / 3261 / 3907 | `TranscriptVirtualizingPanel CacheLength="1"`（3907 为 `"0"`） | 行级虚拟化已是产品现状 |
| `desktop/Coax.Desktop/Controls/TranscriptVirtualizingPanel.cs` | 49 | `CacheLength` 注册默认值 0.0 | 同上 |

以上 8 项全部在 `main@22c8dab` 上复核成立，§7 的结论无需修改。

### 8.1b 锚点复核范围说明

上表锚点在 2026-12-14 18:3x 同时对照了两处：已提交的 `HEAD`（`22c8dab`）与主工作区**当前工作树**。两处结论一致，仅有行号微移：`SessionMemoryBudget.ToolOutputPreviewChars` 在 `HEAD` 为第 33 行、工作树为第 37 行（`App.axaml` 的 239/241 两处未变）。

注意：主工作区当前有未提交的内存改动（`SessionMemoryBudget.cs`、`ToolOutputStore.cs`、`Rows.cs`、`App.axaml`、`GrokTranscriptLog.cs`、`MainWindow.FoldProbe.cs`、`Coax.MockAgent/Program.cs` 及若干测试）。本文的收益预估基于 `22c8dab`，若这批改动包含预览切片或行模型进一步瘦身，§7.4 的区间需按新基线重算。

### 8.2 同步后仍未复核的部分

- 未重新运行产品探针：§7.4 的 3–7 MiB 仍是「工作台系数 × 行分布」的推算，不是产品实测。
- 未复核 `main` 上 1 GB 复现是否仍存在（§7 引用的 1 GB 基线来自 2026-12-12 文档，晚于该日无新产品读数）。
- `MemoryLog` 里已有 `priv/pwsp/heap/frag/faults`，但没有「折叠态长行数量」字段；§7.4 的区间需要先补这个可观测量，或改用 realized 行统计代理。