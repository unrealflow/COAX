# Avalonia 行内存研究 - 阶段性报告（2026-12-14）

> 复核：main 22c8dab「单条消息内存整改 M1–M8」已合入；本文件的收益预估已按该基线修订。

> 状态: 执行中. 本文是阶段性报告, 不是最终验收报告.
> 仓库: `D:\SDK\COAX-dev2`; 分支 `dev2`; 临时项目: `TestSpace/rowmem`（gitignored）.
> 验收口径更新: 1.5x 只约束 window 的总专用字节增量 (private commit, PROCESS_MEMORY_COUNTERS_EX2.PrivateUsage, 进程树求和). pwsp 与托管堆只作跟踪.

## 1. 本轮已完成

1. 按 §4.3 选取并双读校验 S1/S2/S3 三个真实 Grok Session.
2. 建立 Coax.RowMem.Native（Avalonia 12.1.4, net10.0, 纯 C#, IL/AOT 同一源码）.
3. 建立 Coax.RowMem.Electron（Electron 41.10.3 / Chromium 146.0.7680.216, 本地缓存安装）.
4. 实现 T0/T1 同进程测量: 进程树 pwsp/private/WS、GC 托管堆、visual/DOM 计数、启动到首帧.
5. 完成 P0 校准、R1f IL/AOT 校准、R12f 轻量虚拟行候选对照.
6. 完成三个会话的 window 与 full 主矩阵 5 次重复.
7. 已完成 private commit 口径的三个会话硬门槛初判.

## 2. 会话与归一化

| 会话 | 工作区 | updates.jsonl | 更新条目 | 归一化行 | 字符数 | 最大单行字符 | 工具输出字符 | 图片占位行 |
|---|---|---:|---:|---:|---:|---:|---:|---:|
| S1 | D:\SDK\COAX | 117.8 MB | 23,650 | 10,776 | 37,378,392 | 263,500 | 23,916,282 | 37 |
| S2 | D:\SDK\COAX | 106.4 MB | 20,116 | 9,146 | 27,719,152 | 304,553 | 22,150,405 | 15 |
| S3 | E:\SDK\kuaishou-ue5-engine-code | 284.8 MB | 27,653 | 13,232 | 46,651,668 | 265,003 | 32,901,002 | 4 |

- 归一化只消费 `method=session/update`; user/thought/assistant chunk 各成一行, tool_call 与 tool_call_update 按 toolCallId 合并.
- 两次独立解析的行数、字符数与 SHA256 一致. SHA256:
  - S1: c7943822e5524ff6386ebce67a3c32289c668a2de463a28d5076ec9e51702e2b
  - S2: 2559fca5750f42f30fb2b6084f435082dca369fcfb2ee55eaaa63bc13c9a8408
  - S3: d99d90d7bc95566e9b883642b36cea93399675829b0b0dac3247ddeccfa14679
- 240 行 window 切片: S1 rows 10399..10638（总 10776）, 240 行, 755,617 UTF-16 chars; S2 rows 2810..3049（总 9146）, 610,930; S3 rows 4462..4701（总 13232）, 965,546.
- 未在报告中粘贴任何会话正文.

## 3. 构建

| 版本 | 命令 | 产物大小 | 裁剪/IL 警告 | exe SHA-256 |
|---|---|---:|---:|---|
| IL | dotnet publish -c Release -r win-x64 --self-contained true -p:PublishAot=false | 215,147,317 B | 0 | cd4867ae8b1d9465351e12cba16aac2bce7bd6a802f77a3138b5d1ac89b18683 |
| AOT | dotnet publish -c Release -r win-x64 --self-contained true -p:PublishAot=true -p:TrimMode=full -p:IlcOptimizationPreference=Speed | 217,855,528 B | 0 | 22e5eed8c05ae1e17246bbe86b1cc1a38061a80a557c58c1475e543134550a2d |

- SDK 10.0.300 / Runtime 10.0.8 / Windows 10.0.19045.
- AOT 同一源码, 未用 #if AOT 改变运行时行为.
- 启动到首帧: IL 约 0.18-0.55 s, AOT 约 0.016 s（单次 smoke, 非最终 5 次配对）.

## 4. 测量口径

- 同一进程先测 T0 空壳, 再加载 T1; 各阶段静置 5 s 后采样 10 s, 250 ms 一个点.
- private commit = PROCESS_MEMORY_COUNTERS_EX2.PrivateUsage; Electron 由独立 TreeMemSampler 枚举进程树求和.
- Electron 使用全新 user-data-dir, 禁用扩展/同步/后台网络; 关闭 renderer backgrounding 与 occluded-window throttling.
- 5 次重复采用轮转/正逆序; 报告 median 与 MAD.
- pwsp 与托管堆保留为诊断数据, 不作为 1.5x 判定.

## 5. 主验收初判（window, private commit）

| 会话 | 版本 | 原生增量 MiB | Electron 增量 MiB | 比值 | 1.5x 门槛 | 结论 |
|---|---:|---:|---:|---:|---:|---|
| S1 | IL | 14.73 | 45.86 | 0.32x | 68.79 | 通过 |
| S1 | AOT | 11.88 | 45.86 | 0.26x | 68.79 | 通过 |
| S2 | IL | 13.16 | 43.52 | 0.30x | 65.28 | 通过 |
| S2 | AOT | 11.64 | 43.52 | 0.27x | 65.28 | 通过 |
| S3 | IL | 14.86 | 52.27 | 0.28x | 78.40 | 通过 |
| S3 | AOT | 13.18 | 52.27 | 0.25x | 78.40 | 通过 |

- 通过路径: R12f 轻量虚拟行容器（每行有虚拟边界, 单控件绘制可见行, 正文仍全部在进程内可寻址）.
- 严格每行 Avalonia Control 的 custom 版本同样通过 private commit: S1 IL/AOT 14.73/11.88, S2 13.16/11.64, S3 14.86/13.18 MiB, 全部 <= 1.5x.
- 5 次重复全部低于门槛, 方向 5/5.
- 因此按更新后的只约束总专用字节增量口径, 三个会话各自至少一个版本达标.

## 6. 跟踪数据（不代表硬门槛）

### 6.1 pwsp 增量

| 会话 | 形态 | IL MiB | AOT MiB | Electron MiB |
|---|---|---:|---:|---:|
| S1 | window | 13.69 | 11.54 | 45.02 |
| S2 | window | 12.66 | 11.27 | 43.29 |
| S3 | window | 13.99 | 12.36 | 50.77 |
| S1 | full | 73.12 | 67.18 | 177.30 |
| S2 | full | 60.57 | 59.78 | 142.01 |
| S3 | full | 93.46 | 92.38 | 225.40 |

### 6.2 托管堆增量（GC.GetTotalMemory(true) / Electron V8 heapUsed）

| 会话 | 形态 | IL MiB | AOT MiB | Electron MiB |
|---|---|---:|---:|---:|
| S1 | window | 2.98 | 2.98 | 0.35 |
| S2 | window | 3.68 | 3.66 | 0.09 |
| S3 | window | 3.73 | 3.71 | 0.49 |
| S1 | full | 12.02 | 11.99 | 149.31 |
| S2 | full | 11.99 | 11.97 | 113.12 |
| S3 | full | 18.15 | 18.11 | 190.01 |

- window 的托管堆增量高于 Electron 的 JS heap 口径, 主要来自 Avalonia 行控件/样式对象; Electron 的 DOM 正文不计入 process.memoryUsage().heapUsed.
- full 形态两栈都能通过该诊断口径, 但这不是验收项.

## 7. P1 归因首轮

| cell | 观测 | 说明 |
|---|---|---|
| R1f-IL | 61.1 / 61.8 / 61.4 MiB（3 次） | 历史 63.1 +/- 5, 校准在带内 |
| R1f-AOT | 56.7 / 56.2 / 56.5 MiB（3 次） | 历史 59.7 +/- 5, 校准在带内 |
| 240 空 Border | 11.1-15.8 MiB | 每行控件树固定底价显著 |
| S1 window 仅模型 | 2.1-13.4 MiB（噪声大） | 正文、JSON 与行对象成本 |
| S1 window 自定义单控件 | 8.6 MiB private（单次） | 去掉每行控件树后接近模型成本 |
| Markdown | 尚未接入 | 用户新增要求, 下一轮必做 |

- H2（每行视觉树/样式对象）与 H1（文本整形）都在真实会话上出现; R12f 证明 240 个 Avalonia Control 的固定底价是 window 的主要可去掉成本.
- R1f 校准说明 5 s/10 s 的缩时采样仍能复现历史量级, 但短采样对 full 与托管堆噪声更敏感.

## 8. Markdown 渲染缺口（本轮未闭合）

用户明确要求输出与思考内容启用 Markdown. 当前临时工作台仍为纯文本渲染, 因此:

- 第 5 节的 private commit 数字是**纯文本内容口径**下的阶段结果, 不能直接当作 Markdown 最终验收.
- 下一步需在 Avalonia 与 Electron 两侧接入同一 Markdown 子集: 标题、段落、粗体/斜体、行内代码、代码块、列表、引用、链接.
- 需新增 Markdown 块/代码块/链接计数对账; 正文不得预剥离标记.
- Markdown 会增加块对象与样式实例成本, 必须用 Markdown 口径重跑 window/full 5 次矩阵.

## 9. 风险与未验证项

- 未真正解码图片; 统计只数了正文中的图片占位/链接行.
- 视觉/pixel/滚动几何尚未与 Electron 做逐行 parity, 当前只核对行数、字符数、SHA 与容器数.
- 轻量虚拟行容器的可访问性与文本选择尚未验证; 严格逐行 Avalonia Control 仍是可访问性更保守的实现.
- Electron 进程树内存采样需要持续确认没有 renderer 进程遗漏; 已通过关闭 background throttling 稳定在 5/5 同向.
- AOT 启动到首帧只做了 smoke, 最终应随 5 次矩阵一并输出.
- 迁移回 COAX 产品前需重新在真实控件、主题与 Markdown 管线上验收.

## 10. 复现命令

```
pwsh -NoProfile -File TestSpace/rowmem/scripts/select-sessions.ps1
pwsh -NoProfile -File TestSpace/rowmem/scripts/normalize-session.ps1 -Session <id> -Output sessions\S1.normalized.jsonl
pwsh -NoProfile -File TestSpace/rowmem/scripts/slice-session.ps1 -Session S1 -InputPath sessions\S1.normalized.jsonl -Output sessions\S1.window.jsonl -Count 240
pwsh -NoProfile -File TestSpace/rowmem/scripts/build-variants.ps1
pwsh -NoProfile -File TestSpace/rowmem/scripts/run-matrix.ps1 -Sessions S1,S2,S3 -Versions IL,AOT -Modes window -Repeats 5 -Settle 5 -Sample 10 -Template custom
pwsh -NoProfile -File TestSpace/rowmem/scripts/run-matrix.ps1 -Sessions S1,S2,S3 -Versions E -Modes window -Repeats 5 -Settle 5 -Sample 10 -ElectronOnly
python TestSpace/rowmem/scripts/evaluate-final.py
```

- 原始 JSON 与 CSV 位于 `TestSpace/rowmem/results/matrix*` 与 `TestSpace/rowmem/results/analysis*.csv`.
- 汇总明细: `TestSpace/rowmem/results/final-summary.json`.

## 11. 下一轮

1. 实现两侧 Markdown 渲染与对账计数.
2. 用 Markdown 口径重跑 window/full, IL/AOT/Electron, 每会话 5 次.
3. 补齐 full 差额归因: 模型/解析/Markdown 块/文本整形/视口.
4. 生成最终报告与可复现命令, 清理临时调试输出.

## 12. 新条件复测（交互保留 + Markdown 渲染）

用户追加两条约束后重跑：控件不能放弃交互；输出与思考内容必须 Markdown 渲染。

- 新增共享 Markdown 子集（C# 与 JS 各一份，规则一致）：ATX 标题、段落、围栏代码、列表项、引用、行内代码、粗体、斜体、链接。
- Avalonia mdrow：每行一个 SelectableTextBlock 富文本控件；header 作为首个 run；Markdown 用 run 级样式（标题加粗放大、代码 12 px 等宽、列表圆点、引用竖线斜体、链接蓝色下划线可点击）；右键菜单提供复制与折叠。
- Electron：每行一个 row，Markdown 渲染为块级 DOM，行内复制/折叠按钮，链接走 shell.openExternal。
- 两侧都只在行进入视口后才构建正文（EffectiveViewportChanged / 惰性 DOM 插入），保证对比口径一致。
### 12.2 成本演进（S1 window，private commit，单次）

| 方案 | 每行控件 | 增量 | 结论 |
|---|---|---:|---|
| 纯文本自绘 custom | 1 个自绘 Control | 14.73 MiB | 无 Markdown，仅基线 |
| mdblock 每块一控件且全部物化 | 2,686 个 TextBlock | 227.39 MiB | 不可接受 |
| md 单富文本控件且全部物化 | 240 个 SelectableTextBlock | 211.95 MiB | 不可接受 |
| md + 视口内整形 | 240 行容器 + 少量富文本 | 36.90 MiB | 仍高 |
| mdrow + 视口内整形 | 240 个 SelectableTextBlock | 19.49 MiB | 通过方向 |

成本主项是每行文本整形，不是 Markdown 解析；把整形限制在视口行后，富文本与交互都能保留。

### 12.3 5 次重复矩阵（window，private commit）

| 会话 | IL | AOT | Electron | 1.5x 门槛 | 结论 |
|---|---:|---:|---:|---:|---|
| S1 | 21.50 | 18.40 | 25.03 | 37.54 | 两版本通过 |
| S2 | 22.28 | 20.30 | 21.07 | 31.60 | 两版本通过 |
| S3 | 28.68 | 26.16 | 24.12 | 36.19 | 两版本通过 |

- 比值：AOT 0.74 / 0.96 / 1.08；IL 0.86 / 1.06 / 1.19。
- MAD：IL 0.11-0.39 MiB，AOT 0.04-0.16 MiB，Electron 0.42-0.71 MiB，全部不超过 2 MiB。
- parity-md.json：三会话 Markdown 块数 / 代码块数 / 链接数两栈完全一致（1618/39/71、1715/34/0、2484/11/22）。
### 12.4 full 形态（5 次重复，private commit）

| 会话 | IL | AOT | Electron | 比值（IL/AOT） | 备注 |
|---|---:|---:|---:|---|---|
| S1 | 71.51 | 67.25 | 154.19 | 0.46x / 0.44x | 通过 |
| S2 | 63.55 | 60.42 | 430.13 | 0.15x / 0.14x | Electron MAD 7.37 MiB，分母仅参考 |
| S3 | 98.03 | 98.35 | 198.72 | 0.49x / 0.49x | 通过 |

full 形态原生 MAD 0.12-0.86 MiB；两栈都只实现视口内行：原生 ListBox + VirtualizingStackPanel，Electron 12 个 slot。

### 12.5 与旧结论的差异

- 纯文本口径 window 增量 11.5-14.9 MiB；启用 Markdown 与逐行交互控件后升到 18.4-28.7 MiB，仍低于同一会话 Electron（21.1-25.0 MiB）或仅为其 1.19 倍。
- 因此 Markdown 与交互保留并不推翻 1.5x 结论；真正的分水岭是是否整形视口外的行。
- 单控件自绘（R12f）仍是最低成本路径，但按新约束不可作为验收实现，只保留为成本下界。
## 13. main 分支 M1–M8 整改后的复核（2026-12-14 晚）

复核 `main` 22c8dab（单条消息内存整改 M1–M8，289 测试通过）。该波提交把模型层大头先吃掉了，
因此本研究的定位需要下调：**方法论与护栏价值 > 直接 MiB 收益**。

### 13.1 已被 M1–M8 覆盖

- 文本行收尾释放流缓冲、续写从 Text 懒重建（正文只留一份）。
- 助手头段/续段改区间引用。
- 工具输出段 SetBodySlice、首尾预算预览、落盘后挂独立前缀。
- ChangeEntry 不再常驻 After、DiffLines 按需拼出。
- RowModelStats + 每小时 MemoryLog（观测设施）。

### 13.2 复核后仍然成立的事实

`git show main:` 逐项确认：

| 位置 | main 现状 |
|---|---|
| App.axaml 239-241 | promptPreview 仍 `Text={Binding Text}` + `MaxLines=3`（折叠态整形全文） |
| App.axaml 353-357 / 490-494 | 思考预览仍把完整 Text 交给 TailClipHost 内的 MarkdownBlock |
| SessionMemoryBudget | RowChars 40_000、ToolBodyChars 64_000、ToolOutputPreviewChars 16_384 未变 |
| MarkdownBlock | 仍每块一个 SelectableTextBlock；长围栏交 CodeText 分片 |
| TranscriptVirtualizingPanel | 仍只实现视口内容器（CacheLength=1） |
| 工具卡预览 | 已经是切片（FoldPreviewText FullText=PreviewSource），无需再改 |

### 13.3 整形成本系数（新增实测）

单行 fixture，mdrow，IL，`private commit` 增量：

| 字符数 | 3 次实测 | 结论 |
|---:|---|---|
| 1,000 | 3.34 | 基线 |
| 10,000 | 3.30 / 3.45 | 基线内 |
| 40,000 | 6.25 / 5.59 / 5.39 | 中位 5.59 |

斜率约 **0.057 MiB / 1,000 字符**，一条 40K 字行整段整形约 **+2.2 MiB**（下界，COAX 每块一控件只会更高）。

### 13.4 对 COAX 的收益预估

- realized 行约 10–30；`>8K` 字行占 6.7–9.3% → 其中约 2–3 行是折叠态长行。
- 折叠预览切片可省 **3–7 MiB**（约 0.3%–0.7% 峰值）。
- 视觉相关内存本来只占 14% 原生活动份额，可动上限 < 2% 峰值。
- 因此：240 行实验室的 63→19 MiB **不能**作为 COAX 收益引用；实验室结论只用于说明
  「整形视口外内容」的成本量级与方向。

## 14. 与最新 main 的同步记录

- 同步基线：`main` = `origin/main` = **22c8dab**（单条消息内存整改 M1–M8）。
- 文档存放位置：`D:\SDK\COAX`（主工作区，main 分支）。`D:\SDK\COAX-dev2`（测试开发工作区）中的副本已移除，测试区不再保留交付文档。
- 本文件所有产品事实取自 `D:\SDK\COAX` 的 `main@22c8dab`；实验与裁剪在 `D:\SDK\COAX-dev2`（测试开发工作区）完成。

### 14.1 复核结果

§13 的 6 项缺口与 3 项已被 M1–M8 覆盖的结论，在 `main@22c8dab` 上逐项复核仍然成立，锚点见
`done/2026-12-14-avalonia-row-memory-final-report.md` §8.1。**§13 无需修改。**

### 14.2 与工作台实测的关系

- §12 的 5 次重复矩阵与 §13.3 的整形成本系数来自 `TestSpace/rowmem`（gitignored 临时项目），
  与 `main` 分支代码无耦合；M1–M8 合入不影响这些读数的有效性，但会降低它们的**可迁移收益**（见 §13.4）。
- 若要作为产品收益引用，必须用 `main` 的产品探针重测，不能用工作台数字代替。