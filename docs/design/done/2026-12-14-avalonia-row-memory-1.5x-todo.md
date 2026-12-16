# Avalonia 原生行内存降到 Electron 1.5 倍以内（真实 Grok Session T1 + IL/AOT 双版本，2026-12-14）

> 复核：main 22c8dab「单条消息内存整改 M1–M8」已合入；本文件的收益预估已按该基线修订。

> 状态：已完成（2026-12-14 收口：§13.6 最终矩阵达成 1.5x，§15.1 状态表；迁回产品部分见 §15.3，用户提示头段切片与长段行窗口化转入 BACKLOG）。仓库：`D:\SDK\COAX-dev2`（分支 `dev2`）。
> 范围：只在 `TestSpace/rowmem` 临时项目里验证，不改 `desktop/Coax.Desktop` 与 server 源码。
> 验收口径 (2026-12-14 修订): 1.5x 只约束总专用字节增量, 即同一进程 T1-T0 的 PROCESS_MEMORY_COUNTERS_EX2.PrivateUsage (private commit, 进程树求和) 增量;
> pwsp, working set 与托管堆增量只作跟踪与归因, 不作为硬门槛; 所有结论标注会话 ID, 构建版本 (IL/AOT), 样本数, 环境与来源.

## 0. 目标与验收

要解决的问题：同一份 240 行内容、同布局、同字体、全部物化时，
Avalonia 原生从 T0 到 T1 增加 63.1 MiB，Electron 只增加 16.3 MiB。
本项目把 T1 改为真实 Grok Session：至少选取 3 个较长的会话，逐个测试；
Avalonia 临时项目必须支持 NativeAOT，同一份源码分别产出 IL 与 AOT 两个版本，
两个版本各自跑主验收矩阵（3 个会话 × window/full）并分别给出结果；归因 cell 在 IL 上全量执行，
AOT 上复跑关键子集. 目标是把 Avalonia 原生的总专用字节增量压到同一个会话 Electron 总专用字节增量的 1.5 倍以内;
每个会话由 IL 或 AOT 任一版本满足即可，两个版本都要给出结果。

历史校准（合成 240 行 fixture，2026-12-08 三栈基准）：

| 版本 | T0 pwsp | T1 pwsp | 增量 | 相对 Electron 16.3 MiB |
|---|---:|---:|---:|---:|
| IL | 57.3 MiB | 120.5 MiB | 63.1 MiB | 3.87× |
| AOT | 35.9 MiB | 95.6 MiB | 59.7 MiB | 3.66× |
| Electron | 89.3 MiB | 105.6 MiB | 16.3 MiB | 1.00× |

- 24.5 MiB 只是 IL 历史校准值的 1.5 倍; 真实会话按 1.5 x 同一会话 Electron 总专用字节增量逐个计算目标,
  不用 24.5 MiB 覆盖所有会话。
- 两个版本分别计算目标：`IL` 的目标是 `1.5 × Electron`，`AOT` 的目标也是 `1.5 × Electron`；
  AOT 的 T0 更低，不能把基线差当作增量达标。
- 每个会话、每个版本测两种形态：
  1. `S_i-window-V`：该会话固定 240 行连续切片，全部物化到视觉树；这是主验收，
     与历史 63.1 / 16.3 的口径直接可比。
  2. `S_i-full-V`：该会话全部行载入模型，视口固定 12 行；这是产品形态，验证总增长与模型成本。
- 硬门槛 (3 个会话; 每个会话由 IL 或 AOT 任一版本满足即可, 两个版本都要给出数据):
  1. 每个会话至少一个版本的 window 总专用字节增量中位 <= 1.5 x Electron S_i-window 总专用字节增量,
     该版本 5 次重复中至少 4 次同向; 另一个版本的数据照常列出.
  2. 5 次重复的总专用字节 MAD <= 2 MiB; 否则该 cell 判"噪声不足, 结论不可判定".
  3. 三个会话各自至少有一个版本通过; 某个会话两个版本都未通过, 整体结论写"未达标".
  4. 不取平均掩盖; 通过版本与未通过版本都要在报告中分列.
- 托管堆与 pwsp 仍按原协议采样并分列, 用于解释每行成本与验证没有换页/压缩造假,
  但不再决定 1.5x 是否达标.
- 跟踪项 (同样逐个会话, 逐个版本报告):
  1. S_i-window-V / S_i-full-V 的 pwsp, 总专用字节, working set 与托管堆增量;
  2. 两版本的行数, 字符数, 工具输出字节, 最大单行字符数, 图片数与字节数;
  3. S_i-full 的差额来自模型, 文本整形还是视口实现;
  4. AOT 发布日志, 裁剪警告数, 发布产物体积, 启动到首帧时间, 作为附带结果.
- 共同要求:
  1. 布局描述与 Electron 同会话对照一致: 行数, 面板 336/376/720, 13 px Inter, 滚动范围.
  2. 输出与思考内容必须启用 Markdown 渲染: user / thought / assistant / tool 的行正文都经 Markdown 解析后呈现;
     两栈读取同一份归一化正文, 使用同一 Markdown 子集, 不得为省内存先剥掉标记或替换成纯文本.
  3. Markdown 至少覆盖标题, 段落, 粗体/斜体, 行内代码, 代码块, 列表, 引用与链接;
     正文 13 px Inter, 代码块 12 px 等宽; 渲染后仍能滚动到任意行的全部内容.
  4. IL 与 AOT 的布局, 交互, 可访问内容一致; AOT 裁剪不得移除功能或改变行内容.
  5. 240 行切片内的行全部可达; full 会话滚动到任意行可见; 不隐藏行, 不裁剪正文, 不做内容替换.
  6. 5 次重复的总专用字节 MAD <= 2 MiB; 否则判"噪声不足, 结论不可判定".
- 历史口径提醒：三栈基准里 Electron 的 +16.3 MiB 本身低于当时 `E = 32 MiB` 的最小效应量，
  是按 3 次重复方向一致记录的事实，不是按 32 MiB 阈值确认的效应。本项目必须先把噪声带压到
  能分辨目标值的水平；压不下去时，结论写「不可判定」，不用旧阈值兜底。

## 1. 背景与证据

来源：`docs/design/done/2026-12-08-three-stack-memory-benchmark.md` §8.3–§8.4。

| cell | 栈 / 版本 | pwsp 中位 | private 中位 |
|---|---|---:|---:|
| N0-IL | Avalonia 原生 IL，T0 空壳 | 57.3 MiB | 130.8 MiB |
| N1f-IL | Avalonia 原生 IL，T1，240 行全部物化 | 120.5 MiB | 199.6 MiB |
| N0-AOT | Avalonia 原生 AOT，T0 空壳 | 35.9 MiB | 未记录 |
| N1f-AOT | Avalonia 原生 AOT，T1，240 行全部物化 | 95.6 MiB | 未记录 |
| E0 | Electron T0 空壳 | 89.3 MiB | 183.7 MiB |
| E1f | Electron T1，240 行全部 DOM | 105.6 MiB | 207.5 MiB |

- IL 增量：63.1 MiB；AOT 增量：59.7 MiB；Electron 增量：16.3 MiB。
- AOT 把整条曲线下移（T0 −21.4 MiB、T1 −24.9 MiB），240 行增量只降 3.4 MiB，
  说明 AOT 主要改变基线与代码生成，不改变每行成本。本项目仍要求两版本分别测试，
  用数据确认这条结论在真实会话上是否成立。
- 三栈数据来自隐藏桌面、软件渲染、3 次重复、P1 稳态；本轮沿用同一环境口径，避免与旧数据混用。
- 三栈样例源码与 fixture 已在 2026-12-08 收口时删除；本轮必须重建样例，并使用真实会话归一化后的内容。
- 合成 240 行 fixture 只保留 `R0` / `R1f` 作为历史校准，IL 与 AOT 各跑一次；主验收全部落在真实会话上。

## 2. 关键定义与公平性

### 2.1 构建版本

| 版本 | 构建方式 | 运行时 | 用途 |
|---|---|---|---|
| `IL` | `dotnet publish -c Release -r win-x64 --self-contained true -p:PublishAot=false` | CoreCLR / JIT | 与 AOT 对照；CLRMD 逐对象归因 |
| `AOT` | `dotnet publish -c Release -r win-x64 --self-contained true -p:PublishAot=true -p:TrimMode=full` | NativeAOT | 产品目标形态；与 IL 对照 |

- 两版本使用同一份源码、同一项目文件、同一 NuGet 版本、同一 fixture 哈希；
  源码提交号写入 `run.json`，构建脚本拒绝工作区有未提交改动时出报告。
- 允许添加 AOT 注解（`DynamicDependency`、`JsonSerializable`、`x:CompileBindings` 等），
  不允许用 `#if AOT` 分出行为不同的实现；条件编译只用于编译期注解，运行时逻辑保持一致。
- 两版本都自包含发布；GC 环境变量一致（`ServerGC=false`、`ConcurrentGC=true`、
  `GCConserveMemory=9`、`LOHThreshold` 与产品一致），差异只允许来自代码生成与裁剪。

### 2.2 T0 / T1

- T0：三栏空壳 + 右侧 Files / Details / Terminal 三页签，无会话、无行。
- T1：选定的真实 Grok Session 按 §4.3 归一化后载入；分 `window` 与 `full` 两种形态。
- 两次测量使用同一进程、同一窗口尺寸、同一 DPI、同一渲染后端；T0 在加载会话前采样，
  T1 在加载完成并静置后采样。

### 2.3 严格 cell 与产品 cell

| cell | 定义 | 用途 |
|---|---|---|
| `S_i-window-V` | 该会话固定 240 行连续切片，每行都有已实现的容器/视觉节点，全部在树内 | 主验收，对标 `N1f` / `E1f` |
| `S_i-full-V` | 该会话全部行在模型中，只实现视口 12 行的容器 | 产品形态，验证总增长与模型成本 |

- `window` 是硬目标。只靠不物化容器把增量压下去，结论写「`window` 未达标、`full` 达标」，两项分开报。
- 如果研究结论是「`window` 在当前 Avalonia 文本栈下无法达到 1.5×」，最终报告必须给出可复现的最低值，
  并说明是控件层、文本整形层还是样式层的地板；不用 `full` 的数字冒充 `window`。
- IL 与 AOT 的结论分开报；每个会话以任一版本达标为通过，另一个版本的结果仍然列出，便于比较。

### 2.4 真实会话的公平性

- 两个栈消费同一份归一化行流（§4.3.3）：相同的 `rowId`、`kind`、正文、工具元数据、行顺序、字符数。
- 240 行切片由确定性规则选取（§4.3.4），两个栈必须使用同一段行区间；区间写入 `run.json`。
- `full` 会话保留全部行与全部正文；只允许视口实现差异，不允许丢行、截断正文、替换内容。
- 切片是测量样本，不是产品的内容裁剪策略；报告必须写明切片区间与该会话总行数。
- 不修改 Electron / dsh 侧代码来抬高分母；Electron 只做同会话、同归一化文件的对照复测。

### 2.5 禁止的达标手段

- 不减少行数、不缩短正文、不替换内容、不隐藏行、不做显示级裁剪。
- 不用换页、`SetProcessWorkingSetSize`、GC 强制压缩等手段制造低读数；这些只作为诊断事件记录。
- 不在测量进程外持有正文副本再宣称省内存；所有正文必须在被测进程内可达。
- 不用 AOT 的基线优势代替增量达标；目标始终看 T1 − T0。

## 3. 研究假设

| 编号 | 假设 | 主要证据来源 | 预期信号 |
|---|---|---|---|
| H1 | 文本整形（`TextLayout` / `GlyphRun`）按整段文本执行，是每行最大成本 | R4f 对 R3f、R11f / R12f 对照 | 短文本行与长文本行的斜率差；按行分块后显著下降 |
| H2 | 每行视觉树、样式实例、绑定与命令的开销占显著比例 | R2f 对 R1f、R13f / R14f | 空固定高度行的成本；共享样式后下降 |
| H3 | 代码块与富文本产生大量 run / inline，单行成本高于纯文本 | R6f 对 R5f | 代码行成本高于同字符数纯文本 |
| H4 | 图片按 1200 宽解码、每行独立位图，占固定比例 | R7f、R15f | 解码宽度 480 后下降 |
| H5 | 自动行高与嵌套面板导致重复 measure / arrange | R1f 对固定行高 cell | 固定行高、扁平容器后下降 |
| H6 | 非虚拟化面板对 240 行全部 measure / arrange，即使不可见 | R1f 对 R1v、R0 诊断计数 | 视口外行仍持有布局与字形对象 |
| H7 | 大字符串进入 LOH、收尾后仍被行对象引用，抬高托管堆与碎片 | 托管堆增量、gcdump / CLRMD | LOH 字节与 gen2 留存随行数增长 |
| H8 | 行对象、每行命令、每行样式订阅等小对象按行累积 | 空行 cell、对象计数 | 每行固定几百字节以上的底价 |
| H9 | 真实会话的工具输出与思考块远长于合成 fixture，整段整形成本更突出 | `S1-window-IL` 对合成 `R1f` | 真实切片每行成本高于合成同字符数样本 |
| H10 | AOT 主要下移基线，每行增量与 IL 接近 | `S1-window-AOT` 对 `S1-window-IL`、历史 59.7 对 63.1 | 两版本增量差远小于增量本身；T0 差明显 |
| H11 | 裁剪与编译绑定会降低样式/模板的每行小对象 | `R13f` / `R14f` 的 IL / AOT 对照 | AOT 的小对象底价低于 IL |

假设按顺序验证；H1 与 H2 至少有一个被证伪，才进入组合候选阶段；H10 用真实会话确认 AOT 的定位。

## 4. 临时测试项目

### 4.1 位置与边界

- 根目录：`D:\SDK\COAX-dev2\TestSpace\rowmem\`（`TestSpace/` 已被 `.gitignore` 忽略）。
- 不引用 `Coax.Desktop` 项目、不复制其 ViewModel / 控件代码；只使用 Avalonia 12.1.4 包与归一化会话。
- 不修改 `build.ps1` / `run.ps1`；临时项目自带构建与采样脚本。
- 原始产物放 `TestSpace/rowmem/results/`；最终报告只提交汇总表与复现命令，原始 CSV 不入库。
- 会话正文含用户与工程的真实内容；只在本地读取，报告只写会话 ID、行数、字符数与统计量，
  不粘贴正文、不把归一化文件提交到仓库。

### 4.2 目录结构

```text
TestSpace/rowmem/
  src/Coax.RowMem.Native/        # Avalonia 12.1.4 / net10.0 最小工作台（同一份源码）
  src/Coax.RowMem.Electron/      # Electron 41.10.3 最小对照
  sessions/                      # 归一化后的会话行流（gitignored）
  fixture/calibration-v1/        # 合成 240 行校准 fixture（仅 R0 / R1f）
  scripts/new-calibration-fixture.ps1  # 固定种子生成校准 fixture
  scripts/select-sessions.ps1    # 按 §4.3.1 选取，输出清单与哈希
  scripts/normalize-session.ps1  # updates.jsonl -> session.normalized.jsonl
  scripts/slice-session.ps1      # 生成 240 行 window 切片
  scripts/build-variants.ps1     # 同一源码产出 IL / AOT 两个自包含产物
  scripts/measure.ps1            # pwsp / private / WS / 托管堆 / 进程树采样
  scripts/run-matrix.ps1         # cell 轮转、冷却、重复
  scripts/analyze.ps1            # 中位 / MAD / 配对差 / CI
  scripts/parity.ps1             # 布局描述与交互结果对照
  results/                       # 原始 CSV / JSON（gitignored）
```

### 4.3 真实会话选取与归一化

#### 4.3.1 选取规则

- 来源：`C:\Users\Administrator\.grok\sessions\<workspace>\<sessionId>\updates.jsonl`。
- 规模：`updates.jsonl` ≥ 50 MB 且更新条数 ≥ 10,000；优先按更新条数排序。
- 多样性：至少覆盖 2 个工作区；至少 1 个思考密集、1 个工具密集、1 个混合型。
- 排除：无法解析的行 > 0.5%；缺少 `updates.jsonl`；会话在测量期仍在写入（`updated_at` 距今 < 1 小时）。
- 数量：3 个主会话 + 2 个备份；主会话全部测试，备份只在主会话损坏或无法归一化时替换。
- 选择脚本输出 `sessions.json`：会话 ID、工作区、`updates.jsonl` 大小、更新条数、聊天消息数、
  思考字符数、工具调用数、工具输出字符数、SHA256、选取理由。

#### 4.3.2 候选会话

以下数字来自 2026-12-14 本机扫描；主会话 3 个，备份 2 个。

| 角色 | 会话 ID | 工作区 | updates.jsonl | 更新条数 | 聊天消息 | 形态 |
|---|---|---|---:|---:|---:|---|
| S1 | `01a142a2-2a99-7030-aed1-cae61a084be5` | `D:\SDK\COAX` | 117.8 MB | 24,355 | 125 | 思考密集：思考 13.4M 字符（54%），工具约 11.3M（46%） |
| S2 | `01a21734-6a8a-7890-bff5-5fcc2d336652` | `D:\SDK\COAX` | 106.4 MB | 20,620 | 293 | 混合：思考 5.5M，工具约 9.1M |
| S3 | `01a2559e-d8d3-7940-99b5-0353a1d0e882` | `E:\SDK\kuaishou-ue5-engine-code` | 284.8 MB | 28,679 | 177 | 工具密集：5,414 段思考、7,223 次工具调用、14,421 条工具更新 |
| B1 | `01a235a6-7878-7e82-831c-de630d634cec` | `D:\SDK\COAX` | 99.9 MB | 19,961 | 342 | 工具密集：3,695 段思考、5,228 次工具调用 |
| B2 | `01a23ef6-5889-74b3-98a3-8c876a2ebee5` | `D:\SDK\COAX` | 77.8 MB | 14,818 | 41 | 长回合：41 条聊天消息、14,818 条更新 |

- S1 / S2 的字符构成来自既有分析；S3 / B1 的计数来自本轮扫描，字符构成在归一化时补齐。
- 三个主会话覆盖 COAX 与 UE5 两个工作区、思考密集 / 混合 / 工具密集三种形态。
- 如果 S3 的归一化失败，按 B1 → B2 顺序替换，并在报告中写明替换原因。

#### 4.3.3 归一化

- 逐行读取 `updates.jsonl`，只取 `method=session/update` 的 `params.update`。
- 行映射：
  - `user_message_chunk` → `user`
  - `agent_thought_chunk` → `thought`
  - `agent_message_chunk` → `assistant`
  - `tool_call` / `tool_call_update` → `tool`（同 `toolCallId` 合并；保留 `kind`、`title`、
    `rawInput`、`content` 中的文本、状态）
  - 其余类型 → `meta`（只保留类型与时间，不进入行模型）
- 输出 `session.normalized.jsonl`，每行一个对象：
  `{"rowId","kind","text","toolCallId","toolName","toolStatus","sourceLine","sourceTimestamp"}`。
- 正文保持原样；不做换行折叠、不做 Markdown 重写、不做长度截断。
- 同一会话连续解析两次，行数、字符数、SHA256 必须一致；不一致判归一化失败。
- 归一化文件同时供 Avalonia 与 Electron 使用；两侧读取同一文件、同一 SHA256。

#### 4.3.4 240 行 window 切片

- 确定性规则：`start = floor(totalRows × 0.25)`，向后取 240 行；不足 240 行时取全部并记录。
- 切片必须包含至少 1 条用户、1 条思考、1 条助手、1 条工具；不满足时向后顺延到满足为止。
- 切片写入 `session.window.jsonl`，记录 `sourceSession`、`startRow`、`endRow`、`totalRows`、SHA256。
- Avalonia 与 Electron 使用同一 `session.window.jsonl`；行顺序、行高、文本完全一致。
- 切片是测量样本；报告同时给出它占该会话总行数与总字符数的比例。

#### 4.3.5 full 会话

- `session.full.jsonl` 包含归一化后的全部行；两个栈都加载全部行。
- 视口固定 12 行；滚动到任意行可见；不丢行、不截断。
- 记录行数、字符数、工具输出字符数、最大单行字符数、图片数与图片字节数。

### 4.4 三个样例

- `Coax.RowMem.Native`：Avalonia 12.1.4，`WithInterFont()`；支持 `--tier T0|T1`、
  `--session <id>`、`--mode window|full`、`--cell`、`--row-window`、
  `--template naive|shared|chunked|custom`、`--targets`、`--report`；
  启动后导出布局描述、容器计数、`GC.GetGCMemoryInfo()` 与托管堆快照。
- `Coax.RowMem.Native` 的同一 csproj 支持两种发布：
  - IL：`-p:PublishAot=false --self-contained true`
  - AOT：`-p:PublishAot=true -p:TrimMode=full --self-contained true`
  - 两版本共用同一 `Program.cs` / XAML / 行模型；只允许 AOT 注解与裁剪配置差异。
- `Coax.RowMem.Electron`：Electron 41.10.3（Chromium 146，`package-lock.json` 锁定），
  与原生共用同一归一化文件与同一 HTML/CSS/JS 布局；`--user-data-dir` 每次全新；
  `--disable-extensions --no-first-run --disable-sync --disable-background-networking`。
- 三栈都禁用动画、网络、后台任务；测量期间窗口前台可见、未最小化。
- 两栈必须用同一 Markdown 子集渲染 user / thought / assistant / tool 正文; 这是 T1 内容口径的一部分,
  不能用纯文本替代; Markdown 解析后的块数量, 代码块数量与链接数量写入对账 JSON.
- 复测 Electron 的 `E0` / `E1f` 作为历史校准；真实会话的 Electron 分母按同一 `session.window.jsonl`
  与 `session.full.jsonl` 重新测量，不用历史 16.3 MiB 代替。

### 4.5 AOT 支持清单

- 项目属性：`PublishAot=true`、`TrimMode=full`、`AvaloniaUseCompiledBindingsByDefault=true`、
  `InvariantGlobalization` 按需、`IlcOptimizationPreference=Speed`（内存优先时可用 `Size`，但需两档都记录）。
- XAML：`x:CompileBindings="True"`；不用反射绑定、`Binding` 字符串路径、`DynamicResource` 以外的动态查找。
- 序列化：`System.Text.Json` 源生成上下文；不依赖运行时代码生成。
- 资源：Inter 字体、图片、图标全部走 `AvaloniaResource`；发布后逐项验证加载。
- 发布门禁：`dotnet publish` 0 error；裁剪警告逐条列出，未处理的警告必须写明影响；
  发布产物启动、加载 window / full、滚动、复制、图片显示全部通过。
- 诊断：IL 用 CLRMD / `dotnet-gcdump` 做逐对象归属；AOT 先验证 `dotnet-counters` / EventPipe 是否可用，
  不可用时用进程内 `GC.GetGCMemoryInfo()` + 分阶段探针，逐对象归属标「未验证」。
- 两版本都记录：发布命令、SDK 版本、RuntimeIdentifier、产物大小、启动到首帧时间、裁剪警告数。

## 5. 实验矩阵

轴：会话 `S1`、`S2`、`S3` × 版本 `IL`、`AOT` × 形态 `window`、`full`。
归因 cell 在 `S1-window-IL` 与 `S1-window-AOT` 上执行；候选机制在三个会话、两个版本上复测。

| cell | 内容 | 隔离对象 |
|---|---|---|
| `R0` | T0 空壳，IL / AOT 各一次 | 基线 |
| `S1-window-IL` / `S1-window-AOT` | S1 的 240 行切片，全部物化 | 主验收；真实每行成本 |
| `S2-window-IL` / `S2-window-AOT` | S2 的 240 行切片，全部物化 | 主验收 |
| `S3-window-IL` / `S3-window-AOT` | S3 的 240 行切片，全部物化 | 主验收 |
| `S1-full-IL` / `S1-full-AOT` | S1 全部行，12 行视口 | 产品形态；模型总成本 |
| `S2-full-IL` / `S2-full-AOT` | S2 全部行，12 行视口 | 产品形态 |
| `S3-full-IL` / `S3-full-AOT` | S3 全部行，12 行视口 | 产品形态 |
| `E0` / `E1-window` / `E1-full` | Electron 空壳 / 同切片 / 同全量 | 分母 |
| `R1f-IL` / `R1f-AOT` | 合成 240 行，`StackPanel` + `DataTemplate` + `TextBlock`，全部物化 | 历史校准 63.1 / 59.7 MiB |
| `R1v` | 合成 240 行，`VirtualizingStackPanel`，视口 12 行 | 虚拟化差 |
| `R2f` | 240 个固定高度空 `Border`，无文本 | 视觉树 / 容器底价 |
| `R3f` | 240 行短文本（每行 40 字符） | 短文本整形底价 |
| `R4f` | 240 行完整文本 | 文本长度斜率 |
| `R5f` | 仅用户 / 助手文本行，无代码、图片、工具 | 纯文本成本 |
| `R6f` | 仅代码块行 | 富文本 run / inline 成本 |
| `R7f` | 仅图片行，1200 宽解码、480 显示 | 图片解码与位图成本 |
| `R8f` | 仅工具结果行 | 工具行容器与文本成本 |
| `R9f` | `TextBlock` 对 `SelectableTextBlock` | 可选文本控件成本 |
| `R10f` | `TextWrapping=NoWrap` 对 `Wrap` | 换行整形成本 |
| `R11f` | 单 `TextBlock` 对逐行分块 `TextBlock` | 整段整形对可见行整形 |
| `R12f` | 自定义绘制：只为可见行创建 `TextLayout` / `GlyphRun` | 控件树与整形解耦 |
| `R13f` | 每行内联样式对共享 `Style` / `DataTemplate` | 样式实例与模板成本 |
| `R14f` | 每行 `ICommand` / 绑定对共享命令、编译绑定 | 行对象小对象底价 |
| `R15f` | 图片解码宽度 1200 对 480 | 图片解码成本 |
| `R16f` | 组合候选（按 P1/P2 结论选择） | 最终达标验证 |

- `R2f`–`R8f` 用 `S1-window` 的行型比例重建 240 行同型样本，便于逐类归因；
  行型比例与字符分布必须与 `S1-window` 一致。
- `R1f`–`R15f` 默认在 IL 上跑；关键单元格（`R2f`、`R4f`、`R6f`、`R11f`、`R12f`、`R13f`、`R14f`）
  在 AOT 上复跑，用于验证 H10 / H11。全量 cell 的 IL / AOT 双跑只在 `S1-window` 上执行；
  `S2` / `S3` 只跑主验收与组合候选，控制机器时间。
- `R11f` / `R12f` 保留全文可达；`R12f` 只在严格 cell 允许时计入 `S_i-window`，
  否则归入 `S_i-full` 并单列。
- `R16f` 在三个会话 × 两个版本的 `window` 与 `full` 上都要复测；只在 S1 达标不算通过；每个会话至少一个版本达标即可。
- 每个候选实现都要过 `parity.ps1`；IL / AOT 之间也要过同一套布局与交互对照。

## 6. 测量协议

### 6.1 指标与采样

- 进程：`GetProcessMemoryInfo` / `PROCESS_MEMORY_COUNTERS_EX2` 读 pwsp、private、WS、页错误；
  250 ms 采样；T0 静置 10 s 后取 30 s 中位；T1 加载完成后静置 10 s 再取 30 s 中位。
- 托管：T0 / T1 各执行一次 `GC.Collect()` + `WaitForPendingFinalizers()` + `GC.Collect()`，
  记录 `GC.GetTotalMemory(true)`、`GC.GetGCMemoryInfo()` 的 `HeapSizeBytes` / `FragmentedBytes` /
  `TotalCommittedBytes`；大对象堆压缩只在测量前执行一次，并记录事件。
- 归因：IL 用 `dotnet-counters` 记录 gen0/1/2、LOH、分配速率；`dotnet-gcdump` 或 CLRMD 在 T1 取一次堆快照，
  统计 `TextLayout`、`GlyphRun`、`StyleInstance`、`DataTemplate` 实例、行对象与字符串的 retained size。
- AOT 归因：先验证 `dotnet-counters` / EventPipe 是否可用；可用时同样记录 GC 与分配；
  不可用时只保留进程内 `GC.GetGCMemoryInfo()`、分阶段 `GC.GetTotalMemory(true)` 与容器计数，
  逐对象归属标「未验证」，不伪造对象表。
- 容器计数：原生侧记录 `Visual.VisualChildren` 总数、行容器数、已实现 `TextBlock` 数；
  Electron 侧记录 DOM 节点数、`document.querySelectorAll('[data-row]').length`。
- 会话统计与 Markdown 对账: 行数, 字符数 (UTF-16 code units), 工具输出字符数, 最大单行字符数, 图片数与字节数, Markdown 块/代码块/链接数量;
  两侧, 两版本必须一致, 不一致判该 cell 无效.
- 渲染后端：记录 `libEGL.dll` / `libGLESv2.dll` / `D3D10Warp.dll` 模块与 PresentMon `Runtime`；
  本阶段固定隐藏桌面软件渲染，GPU 结论不在本轮范围。

### 6.2 重复与统计

- 每个 `S_i-window-V` 5 次；每个 `S_i-full-V` 5 次；每次全新进程、全新 profile；轮转顺序，奇偶轮正逆序。
- IL 与 AOT 交错执行，避免同一版本连续跑导致的热机偏差；每个 run 记录版本、发布哈希、会话哈希。
- 取 5 次中位；MAD 作为噪声；配对差按重复序号计算；bootstrap 10,000 次给中位差 95% CI。
- 判定: 总专用字节增量中位 <= 1.5 x 该会话 Electron 总专用字节增量, 5 次中至少 4 次同向, MAD <= 2 MiB; pwsp/托管堆只作跟踪.
- 无效：进程退出、客户区 / DPI 不符、渲染后端变化、出现非本次 run 的目标进程、
  发生未声明的换页 / 压缩、窗口被遮挡或最小化、两侧行数 / 字符数 / SHA256 不一致、
  IL / AOT 布局描述不一致。

### 6.3 环境

| 项 | 值 |
|---|---|
| OS | Windows 10 22H2 x64（19045） |
| 显示 | 1440×900 客户区，96 DPI，隐藏桌面 |
| CPU / RAM | i9-13900K / 63.64 GB |
| .NET | SDK 10.0.300，运行时 10.0.8 |
| Avalonia | 12.1.4（NuGet 缓存已有） |
| Electron | 41.10.3（Chromium 146），需 `npm ci` 安装 |
| 字体 | Inter 13 px / 20 px，代码 12 px |
| 渲染 | 隐藏桌面软件渲染；记录实际后端 |
| AOT | `PublishAot=true`、`TrimMode=full`、`win-x64`、自包含 |

## 7. 候选机制（待验证，不是承诺）

| 方向 | 具体做法 | 预期影响 | 风险 |
|---|---|---|---|
| 文本按行分块 | 每行一个 `TextBlock`，只为可见行创建布局 | 降低整段整形成本 | 行数对象增加；滚动性能需回归 |
| 自定义绘制 | 单控件 `Render`，只为可见行 `DrawTextLayout` | 去掉每行控件树 | 命中测试 / 选择 / 无障碍需另做 |
| 共享模板与样式 | 共享 `DataTemplate`、`Style`、画刷；编译绑定 | 降低每行样式实例 | 动态主题切换需验证 |
| 去每行命令 | 共享静态 `ICommand` / 事件委托 | 降低行对象底价 | 命令参数解析路径变化 |
| 固定行高 | 由会话行高映射指定，关闭自动测量 | 降低 measure/arrange | 长文本换行行为变化 |
| 图片按显示宽解码 | 480 宽解码，共享缓存 | 降低位图内存 | 放大清晰度下降 |
| 收尾释放缓冲 | 行对象只保留一份正文，释放 `StringBuilder` 容量 | 降低 LOH / gen2 | 流式续写需重建 |
| Markdown 渲染 | 两栈同子集解析 Markdown, 块级/行内元素分别物化 | 输出与思考内容按产品语义显示 | 块对象与样式实例增加内存, 仍需逐行缓存策略 |
| 轻量虚拟行容器 | 单控件绘制 + 行边界命中测试, 不为每行创建 Avalonia Control | 去掉每行控件树固定底价 | 可访问性与选择需另行验证 |
| 虚拟化 / 回收 | 只保留视口容器，滚出即回收 | 截断每行成本 | `window` 不再成立，只能算 `full` |

- 每条候选必须给出「单独增量」「组合增量」「布局 / 交互回归」三组数据，并分 IL / AOT 两列。
- 优先验证 H1 / H2；如果文本整形不是主项，候选重心转向视觉树与样式。
- 真实会话的工具输出可能达到单行 8M 字符，候选必须按行分块，禁止整段进入单个 `TextBlock`。
- 每条候选必须在 AOT 下通过裁剪与运行验证；AOT 不可用的候选不能进入最终组合。

## 8. 阶段与门禁

| 阶段 | 工作 | 退出条件 |
|---|---|---|
| P0 构建与复现 | 搭两栈样例；同一源码产出 IL / AOT；按 §4.3 选取 3 个主会话；归一化；生成 window / full；跑 `R0/R1f-IL/R1f-AOT/E0/E1f` 与 `S_i-window` 首轮 | 两版本都能启动并加载全部 cell；`R1f-IL` 落在 63.1 ± 5 MiB、`R1f-AOT` 落在 59.7 ± 5 MiB；`E1f` 落在 16.3 ± 3 MiB；布局一致 |
| P1 归因 | 在 `S1-window-IL` 上跑 `R2f`–`R8f` 并用 CLRMD；在 `S1-window-AOT` 上跑关键 cell 与可用诊断 | 找出贡献 ≥80% 增量的前 3 项；IL / AOT 的差异有数据 |
| P2 候选 | 在 `S1-window-IL` / `S1-window-AOT` 上跑 `R9f`–`R15f`；逐项做 A/B | 每项给出增量、AOT 可用性、交互回归、是否保留 |
| P3 组合 | 组合候选到 `R16f`；在 S1 / S2 / S3 × IL / AOT 的 window 与 full 上复测 | 三个会话各自至少一个版本的 window 达到 1.5 倍目标，或给出可复现地板 |
| P4 验收 | 每会话 × 每版本各 5 次配对；private / 托管堆 / parity | §0 硬门槛全部满足；full 跟踪项齐全；AOT 发布与裁剪记录齐全 |
| P5 报告 | 写研究过程与最终报告；整理复现命令 | 报告可按命令复现；IL / AOT 分表；原始产物可追溯 |

- 时间盒：P0 约 1–1.5 人日（含 AOT 发布调试），P1 约 0.5–1 人日，P2–P3 约 1–2 人日，
  P4–P5 约 1 人日；3 个会话 × 2 形态 × 2 版本 × 5 次 × 2 栈的机器时间约 8–12 h，超出先报再继续。
- 停止条件：连续 3 个候选轮次仍高于 1.5×，停止加码，报告当前地板与原因；
  不用 `full`、AOT 基线优势或换页读数掩盖 `window` 的失败。

## 9. 交付物

| 文件 | 内容 |
|---|---|
| `docs/design/done/2026-12-14-avalonia-row-memory-1.5x-todo.md` | 本文，研究方案 |
| `docs/design/done/2026-12-14-avalonia-row-memory-research.md` | 研究过程：会话选取、归一化、IL / AOT 构建、假设、cell、原始数值、失败路径、决策 |
| `docs/design/done/2026-12-14-avalonia-row-memory-final-report.md` | 最终报告：逐会话 × 版本目标对实际、逐 cell 表、选定机制、porting 注意、未验证项 |
| `TestSpace/rowmem/` | 临时项目与复现脚本（gitignored，不并入产品） |
| `docs/evidence/2026-12-14-rowmem/` | 原始 CSV / JSON / 堆快照（gitignored，本地留存） |

研究报告必须包含逐会话 × 版本表：

| 字段 | 内容 |
|---|---|
| 会话 | ID、工作区、`updates.jsonl` 大小、更新条数、聊天消息数 |
| 归一化 | 总行数、字符数、工具输出字符数、最大单行字符数、SHA256 |
| 构建 | 版本（IL / AOT）、发布命令、产物哈希、产物大小、裁剪警告数、启动到首帧 |
| window | 切片区间、行数、字符数、T0/T1/增量、Electron 同会话增量、比值、是否 ≤1.5× |
| full | 总行数、T0/T1/增量、Electron 同会话增量、比值、是否 ≤1.5× |
| 结论 | 该会话 × 版本通过 / 未通过 / 不可判定，原因 |

- IL 与 AOT 分表列出；三个会话分表列出；再给汇总；汇总不得替代分表。
- `window` 与 `full` 的数字分表；不用一个数字覆盖两种形态或两个版本。
- 报告必须回答：AOT 相对 IL 的基线差、增量差、每行成本差，以及 AOT 裁剪是否影响布局与交互。
- 报告给出「把结论迁回 COAX 产品」的接口清单（行模型、模板、绘制、文本布局、AOT 注解），
  但本阶段不改 COAX 源码。

## 10. 风险与边界

- 真实会话含用户与工程内容：只在本地读取；报告只写统计量与 ID，不粘贴正文；归一化文件不提交。
- 16.3 MiB 与 24.5 MiB 都低于三栈基准的 32 MiB 最小效应量；本轮必须用 5 次配对与进程内堆增量把噪声压下来。
  压不到 2 MiB MAD 时，结论只能写「不可判定」，不能写「达标」。
- AOT 构建可能因反射、动态绑定、序列化或第三方包裁剪失败；必须在临时项目内解决并保持同一份源码。
  AOT 发布失败时，结论写「AOT 未构建成功」，不能只报 IL。
- NativeAOT 的诊断能力有限；`dotnet-counters` / CLRMD 可能不可用。AOT 的逐对象归因可能缺失，
  报告必须区分「进程级实测」与「对象级未验证」。
- AOT 与 IL 的 GC、启动、代码布局不同；目标始终看增量，不用 AOT 的低 T0 代替达标。
- `full` 会话的文本量可能达到数百 MB，Avalonia 与 Electron 的模型成本都会很高；
  `full` 只做 12 行视口，不做全物化。`window` 的 240 行切片是严格 cell 的唯一形态。
- 会话选取有样本偏差；三个主会话覆盖两种工作区与三种形态，报告逐会话给结论，不只看汇总。
- 归一化映射可能改变 COAX 真实行模型的分组（例如工具调用的多段更新合并）；报告必须写明映射规则，
  并给出「归一化行数 / 字符数」与源文件的对照。
- 隐藏桌面走 WARP / 软件合成；真机 GPU 与可见桌面的结果未验证，不能外推。
- 最小样例与产品代码量不同；样例达标不等于 COAX 全量达标，迁回产品需单独验收。
- Avalonia 12.1.4 的文本栈与 AOT 行为与后续版本可能不同；本轮锁 12.1.4。
- Electron 41.10.3 需联网安装；离线时用已缓存安装包，并在报告中记录实际 Chromium 版本。
- 不改 COAX 源码；不改 Electron 源码；不做框架迁移结论。

## 11. 明确不做

- 不修改 `desktop/Coax.Desktop`、`Coax.AcpHost`、server 与现有探针。
- 不减少行数、不裁剪正文、不折叠掉内容、不做会话淘汰或分页策略。
- 不把 240 行切片当成产品的内容策略；切片只用于测量。
- 不优化 Electron / dsh，不用抬高分母的方式达标。
- 不把 AOT 当成唯一手段；IL 与 AOT 都测、都报，每个会话按任一版本达标判定。
- 不在本阶段合并临时项目到产品，不替换 COAX 的控件或主题。
- 不做 GPU / 可见桌面帧与内存结论，除非另行获得批准。

## 12. 开工前门禁

按 `agent.md` §0，在第一处代码修改前一次性确认：

1. 是否自动执行编译检查？
2. 是否自动运行测试？
3. 是否允许新增和修改测试代码？

推荐答案：编译检查自动执行；临时项目的自检脚本随构建运行；测试代码允许新增与修改。
本轮只写文档，未触发门禁；开工时再确认。


## 13. 执行进展与口径修订（2026-12-14 晚）

### 13.1 口径修订

- 用户确认: 1.5x 只约束**总专用字节增量**, 即 `PrivateUsage` (private commit, 进程树求和) 的 T1-T0 增量.
- pwsp / working set / 托管堆增量继续采样并分列, 但只作跟踪与归因, 不参与达标判定.
- 已同步修订 §0 硬门槛与 §6.2 判定行.

### 13.2 阶段性结论（window, private commit, 5 次重复）

| 会话 | IL MiB | AOT MiB | Electron MiB | 1.5x 门槛 | 结论 |
|---|---:|---:|---:|---:|---|
| S1 | 14.73 | 11.88 | 45.86 | 68.79 | 通过（两版本） |
| S2 | 13.16 | 11.64 | 43.52 | 65.28 | 通过（两版本） |
| S3 | 14.86 | 13.18 | 52.27 | 78.40 | 通过（两版本） |

- MAD: IL <= 2.31 MiB, AOT <= 0.19 MiB, Electron <= 0.42 MiB; 方向 5/5.
- full 形态（每会话 5 次）: IL 60.57-93.46, AOT 59.78-92.38, Electron 142.01-225.40 MiB, 同样远低于 1.5x.

### 13.3 未闭合项

1. **Markdown 渲染**: 用户新增要求, 两栈的 user/thought/assistant/tool 正文必须经 Markdown 解析渲染;
   当前工作台仍是纯文本, 上面的数字属于纯文本口径, 需在 Markdown 口径下重跑.
2. 逐行 pixel/滚动 parity 与可访问性验证.
3. full 差额归因与启动到首帧的 5 次配对统计.
4. 阶段性报告: `docs/design/done/2026-12-14-avalonia-row-memory-research.md`.


### 13.4 新条件修订（用户确认）

1. 控件不能放弃交互：不接受整段会话一个自绘控件的达标路径；行内复制、重发、折叠、链接、图片、工具卡、选择与无障碍要尽量保留完整。
2. 输出与思考内容必须 Markdown 渲染：user/thought/assistant/tool 正文按同一 Markdown 子集渲染。

因此 single / canvas 模板降级为成本下界参考，不参与验收判定。新增 mdrow 候选：每行一个 SelectableTextBlock 富文本控件，行内保留选择、右键复制、右键折叠与链接点击，Markdown 以 run 级样式渲染；另设 md（行容器 + 单富文本控件）与 mdblock（每个 Markdown 块一个控件）为对照。

### 13.5 新条件下首轮结论

| 方案 | 每行控件 | S1 window private 增量 | 结论 |
|---|---|---:|---|
| custom（纯文本自绘） | 1 个自绘 Control | 14.73 MiB | 无 Markdown，仅作基线 |
| mdblock（每块一控件，全部物化） | 2,686 个 TextBlock | 227.39 MiB | 不可接受 |
| md（单富文本控件，全部物化） | 240 个 SelectableTextBlock | 211.95 MiB | 不可接受 |
| md + 视口内才整形 | 240 行容器 + 少量富文本 | 36.90 MiB | 仍高于门槛 |
| mdrow + 视口内才整形 | 240 个 SelectableTextBlock | 19.49 MiB | 首轮通过（1.12x） |
| Electron（Markdown + 视口内才插入正文） | 240 行 DOM | 17.33 MiB | 分母 |

结论：Avalonia 的主要成本不是 Markdown 解析，而是每行文本整形；只有把整形限制在视口行，才能在保留交互与 Markdown 的同时压到 1.5x 以内。
### 13.6 新条件下最终矩阵（window，private commit，5 次重复）

| 会话 | IL | AOT | Electron | 门槛 1.5x | 结论 |
|---|---:|---:|---:|---:|---|
| S1 | 21.50 | 18.40 | 25.03 | 37.54 | IL 与 AOT 均通过 |
| S2 | 22.28 | 20.30 | 21.07 | 31.60 | IL 与 AOT 均通过 |
| S3 | 28.68 | 26.16 | 24.12 | 36.19 | IL 与 AOT 均通过 |

- MAD：IL 0.11-0.39 MiB，AOT 0.04-0.16 MiB，Electron 0.42-0.71 MiB。
- full：IL 63.55/71.51/98.03，AOT 60.42/67.25/98.35，Electron 154.19/430.13/198.72 MiB。
- Markdown 对账：三会话块数/代码块/链接数两栈一致。
- 结论：交互保留 + Markdown 渲染下，1.5x 目标达成；`single`/`canvas` 仅作成本下界，不参与验收。
- 最终报告：`docs/design/done/2026-12-14-avalonia-row-memory-final-report.md`。
## 14. main 分支 M1–M8 内存整改后的复核与收益预估

复核对象：`main` 22c8dab `feat(desktop): 单条消息内存整改 M1–M8`（2026-12-14 17:33，289 测试通过）。

### 14.1 已实现项（本研究的建议已被覆盖）

| M1–M8 变更 | 对研究的含义 |
|---|---|
| 文本行收尾释放流缓冲，续写从 Text 懒重建 | 「正文只保留一份」已落地，去掉重复副本的收益已被吃掉 |
| 助手头段 / 续段改区间引用 | 模型层重复字符串已收敛 |
| 工具输出段 SetBodySlice + 首尾预算预览，落盘后段挂独立前缀 | 工具正文重复持有已收敛，预览已是切片（FoldPreviewText FullText=PreviewSource） |
| ChangeEntry 不再常驻 After，按 hunk 重建；DiffLines 按需 | 变更账本大头已砍 |
| RowModelStats + 每小时 MemoryLog | 观测设施已就位，可直接用于 A/B 采样 |

### 14.2 仍未变化（研究仍然适用）

| 位置 | 现状 | 说明 |
|---|---|---|
| App.axaml 239-241 promptPreview | SelectableTextBlock Text={Binding Text} MaxLines=3 | 折叠态仍整形全文 |
| App.axaml 353-357、490-494 | TailClipHost 内 MarkdownBlock Text={Binding Text} | 思考预览整段整形后再裁切 |
| SessionMemoryBudget | RowChars 40_000 / ToolBodyChars 64_000 / Preview 16_384 | 单行上限未变 |
| MarkdownBlock | 每个块一个 SelectableTextBlock，长围栏交 CodeText | 每行仍是多控件，未变 |
| TranscriptVirtualizingPanel | 仅实现视口内容器（CacheLength=1） | 行级虚拟化已是产品现状 |

### 14.3 量化系数（Avalonia 12.1.4 工作台实测，mdrow，IL）

单行 fixture，`private commit` 增量（3 次）：

| 单行字符数 | 增量 | 说明 |
|---:|---:|---|
| 1,000 | 3.34 MiB | 含窗口与控件基线 |
| 10,000 | 3.30 / 3.45 MiB | 基线内，未见显著增量 |
| 40,000 | 6.25 / 5.59 / 5.39 MiB | 中位 5.59 |

- 增量斜率约 **0.057 MiB / 1,000 字符**；一条 40K 字行整段整形约 **+2.2 MiB**。
- 该系数来自「单行 + run 级富文本」，COAX 的 MarkdownBlock 是「每块一个控件」，同字数的成本只会更高，因此可作**下界**使用。

### 14.4 收益预估（以 COAX 1 GB 专用提交峰值口径）

假设：视口 + 上下各一屏 realized 行约 10–30 行；`>8K` 字行占比 6.7–9.3%（S1/S2/S3 实测），故 realized 集合里约 2–3 行属于长行且处于折叠态。

| 项 | 预估 | 置信度 |
|---|---|---|
| 折叠预览只整形切片（用户提示 + 思考） | **3–7 MiB**（0.3%–0.7% 峰值） | 中：依赖 realized 行里长行的实际数量 |
| 展开态超长段改行窗口化 | 首次展开时 few MiB，稳态取决于是否同时展开多行 | 低 |
| 展开行改单富文本控件（替代每块一控件） | 单行成本约降 1.9x，视口内 few MiB | 低：需重做链接命中与选择 |
| 整段会话单控件自绘 | **不计入收益**（按新约束不可用） | — |
| 上述合计上限 | 视觉相关内存本就在 14% 原生活动份额内，可动部分 < 2% 峰值 | 高 |

结论：M1–M8 已经吃掉模型层大头（此前 47% 份额），研究对 COAX 的**直接 MiB 收益是单数字量级（约 0.3%–1%）**；
研究的主要价值是「不要整形看不见的内容」这条护栏、以及可直接复用的采样/对账方法，而不是把 240 行实验室的 63→19 MiB 搬到产品。

### 14.5 建议的下一步（按性价比）

1. 折叠预览切片：`promptPreview` 与思考预览改绑模型层尾段/头段切片，展开态仍全文；改动小、可 A/B。
2. 用已就位的 RowModelStats/MemoryLog 做前后同位置对照（5 次中位 + MAD），确认是否落在 3–7 MiB 预估区间。
3. 展开态长段窗口化与「单富文本行」先做原型测量，不达标再放弃。

## 15. 与最新 main 的同步记录

- 同步基线：`main` = `origin/main` = **22c8dab**（单条消息内存整改 M1–M8）。
- 文档存放位置：`D:\SDK\COAX`（主工作区，main 分支）。`D:\SDK\COAX-dev2`（测试开发工作区）中的副本已移除，测试区不再保留交付文档。
- 本文所有产品事实取自 `D:\SDK\COAX` 的 `main@22c8dab`；实验与裁剪在 `D:\SDK\COAX-dev2`（测试开发工作区）完成。

### 15.1 状态

| 项 | 状态 |
|---|---|
| §0 验收口径（private commit 增量 ≤ 1.5× 同会话 Electron） | 达成（§13.6，工作台 5 次重复） |
| 交互保留 + Markdown 渲染（§13.4） | 达成（`mdrow`） |
| 对 COAX 的可迁移收益 | **单数字 MiB（0.3%–1% 峰值）**，见 §14.4 / 最终报告 §7.4 |
| 剩余大头 | LOH 碎片 153 MB、原生 345–412 MB、行对象图 63 KB/行 —— 属 COAX 的 P2/P3/P4，不属本研究 |

### 15.2 本研究已关闭

本文的验收目标（Avalonia 行内存降到 Electron 1.5 倍以内）已在 §13.6 关闭，可在文档头标记为完成。
后续若继续内存治理，入口是 `docs/design/done/2026-12-12-memory-architecture-todo.md` 的 §11 与 `BACKLOG.md` §2.13，
不是本文。

### 15.3 迁回产品状态（2026-12-14）

- **已迁回**：折叠思考尾部切片已落地 `main`（`ThoughtRow.DisplayMarkdown` 预览态只渲染尾部切片，见 memory TODO §7.11）。
  fold 探针长思考 26,202 → 16,244 字符（ratio 0.62），仅证明切片生效；**未在 1 GB 真实会话实测 `priv`**，
  可迁移收益仍按最终报告 §7.4 的 3–7 MiB（0.3%–0.7% 峰值）口径，不引用实验室数字。
- **未迁回**：用户提示头段切片未做；长段行窗口化未做（原型测量达标前不排期）。
- 本文 §13 的实验室数字（如 mdrow 19.49 MiB 全量物化）是研究口径，不作为 COAX 收益。