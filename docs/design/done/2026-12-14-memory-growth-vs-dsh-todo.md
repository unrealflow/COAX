# COAX 桌面端每条消息的内存机制与优化（2026-12-14）

> 状态：分析完成，整改已落地（2026-12-14，M1–M8 全部实施，复测见 §9）。范围：单条消息在 UI 进程里的底层表示与优化。
> 行数上限、消息内容裁剪、会话淘汰、分页窗口属于容量策略，不在本文范围。
>
> 口径：单条消息用托管堆增量（`GC.Collect` + `GC.GetTotalMemory(true)`），进程用 private commit；
> 验收只看 agent 运行时峰值 `priv`。§1.1–§1.4 的数值来自 2026-12-13/14 分析会话，仓库里没有留下
> 当次工装；本轮把单条工装补进 `Coax.Desktop.Tests`，实施结论以复测为准。
>
> 复核记录见 §8（与正文冲突时以 §8 为准）。

## 0. 结论

1. 一条消息的常驻成本 = 一份正文 + 派生副本 + 行对象。COAX 的用户 / 思考 / 助手行保留 2–3 份正文，
   工具行最多 4–5 份；dsh 的消息是不可变对象，正文只有 1 份。
2. 2,000 字符实测：用户 8.7 KB、思考 8.4 KB、助手单段 8.4 KB / 双段 12.4 KB、
   工具（全文 + 内联 + 基线）12.9 KB；dsh 同形 2.4–4.5 KB。工具 200K + 基线 994 KB。
3. 1 GB 不由聊天正文构成。单个大会话满额约 92 MB；按用户实际最多 2 个会话，行模型约 110–184 MB。
   峰值 571 MB 堆里约 280–390 MB 在行模型之外（台账 / 缓存 / 未归属），需要日志确认。
4. 每条消息可优化的点集中在：正文收敛为一份不可变缓冲、分段 / 工具段 / 预览引用同一份、
   释放收尾后仍保留的 StringBuilder 容量、避免为每行创建命令与派生字符串。
5. 原生 472 MB 与空壳基线约 395 MB 属于进程层，不在单条消息机制内；本文只把它们作为
   「1 GB 的其余部分」的边界。

以上 1–4 描述整改前的状态；M1–M8 落地后的改法与复测值见 §9。

## 1. 证据与口径

### 1.1 小时内存记录

`MemoryLog` 每小时写 `%LOCALAPPDATA%\Coax\logs\memory-yyyyMMdd.log`，字段为
`ws= pwsp= priv= comm= heap= frag= gap= avail= faults=`（`desktop/Coax.Desktop/Services/MemoryLog.cs`）。
这些字段是进程级读数，还没有行数、正文字符等归属信息。

| 时刻 | priv | comm | heap | 托管外 | gap+frag | ws |
|---|---:|---:|---:|---:|---:|---:|
| 12-12 13:03 | 488 | 179 | 161 | 309 | 1+0 | 8 |
| 12-12 14:30 | 748 | 403 | 376 | 345 | 26+153 | 517 |
| 12-12 15:30 | 976 | 568 | 524 | 408 | 43+86 | 219 |
| 12-12 17:03（峰值） | 1069 | 597 | 571 | 472 | 26+7 | 661 |
| 12-13 12:03（最小化空闲） | 909 | 381 | 350 | 528 | 31+0 | 12 |
| 12-14 11:15（当前实例） | 497 | 209 | 196 | 288 | 12+6 | 325 |

- 峰值时托管提交 597 MB（55.8%），托管外 472 MB（44.2%）。
- 13:03 → 17:03：`priv` +581 MB，其中托管提交 +418 MB（71.9%）、托管外 +163 MB（28.1%）。
- 当前实例托管 42%、托管外 58%；`ws` 比 `priv` 少 172 MB，约三分之一专用字节当时不在工作集里。

### 1.2 1 GB 的比例

| 组成 | 估算 | 占峰值 1069 MB |
|---|---:|---:|
| 进程基线（托管约 70 + 原生约 325） | 约 395 MB | 37% |
| 会话行模型 + 变更台账 | 约 500 MB | 47% |
| 原生随活动增长（渲染表面 / 原生堆为主） | 约 147 MB | 14% |
| GC 空段 + 碎片 | 约 33 MB | 3% |

在「最多 2 个会话」的前提下，571 MB 堆的分解：

| 组成 | 估算 | 占 heap |
|---|---:|---:|
| 应用共享基线（样式 / 运行时 / 视图） | 40–75 MB | 7–13% |
| 2 个会话的行模型 | 110–184 MB | 19–32% |
| GC 空段 + 碎片 | 33 MB | 6% |
| 台账 / 缓存 / 未归属 | 280–390 MB | 49–68% |

行模型按本机最大会话样本（92 MB/会话）估算。若某个会话保留了多条 8M 字符工具输出，
单会话可以明显超过 92 MB，上表的「未归属」余量相应缩小。这一块需要用行数、字符数、
工具字符数与台账字节的日志来定界，不能继续靠假设。

### 1.3 单个大会话的内容构成

本机最大 COAX 会话 `01a142a2`：117.8 MB JSONL、24,355 行、6,438 次工具调用、3,809 段思考。

| 项 | 字符数 | 占最终文本 | 行模型估算 |
|---|---:|---:|---:|
| 思考 | 13,409,455 | 54% | 55 MB |
| 工具结果 | 约 1,130 万 | 46% | 37 MB |
| 助手正文 | 49,103 | 0.2% | 0.2 MB |
| 用户正文 | 3,920 | 0.02% | 0.03 MB |
| 合计 | 约 2,478 万 | 100% | 约 92 MB |

第二个大会话 `01a21734`：106.4 MB、20,620 行、5,479 次工具调用，思考 550 万字符、
工具结果约 910 万字符，行模型约 55 MB。两个样本说明：行模型的主要变量是思考与工具正文的量，
用户 / 助手聊天正文合计不到最终文本的 1%。

92 MB 与实测对得上：2026-12-03 回放 117.7 MB / 24,042 行会话，行预算裁掉 10,377 行后
托管提交 130 MB；按保留行重算约 91 MB 行模型，余下约 39 MB 是 Avalonia 样式 / 运行时 / 视图对象。

### 1.4 单条消息的边际成本

COAX 每行常驻托管字节（实测，行对象保持存活，不含视口实现）：

| 样式 | 测点（字符） | 字节/条 | 拟合 |
|---|---|---:|---|
| 用户 | 200 / 2,000 / 20,000 | 1,504 / 8,704 / 80,705 | 约 4 B/字符 + 0.7 KB |
| 思考（已结束） | 2,000 / 20,000 | 8,389 / 80,297 | 约 4 B/字符 + 0.4 KB |
| 助手（单段，收尾） | 2,000 | 8,368 | 约 4 B/字符 + 0.4 KB |
| 助手（双段，收尾） | 2,000 | 12,416 | 约 6 B/字符 + 0.3 KB |
| 系统 | 2,000 | 4,096 | 约 2 B/字符 + 0.1 KB |
| 日志 | 2,000 | 4,104 | 约 2 B/字符 + 0.1 KB |
| 错误 | 2,000 | 4,096 | 约 2 B/字符 + 0.1 KB |
| 压缩卡片 | 1,000 | 2,152 | 约 2 B/字符 + 0.15 KB |
| 计划卡片（10 步） | — | 1,572 | 约 0.1 KB/步 + 0.5 KB |
| 工具（仅头部） | — | 687 | — |
| 工具（2K 全文） | 2,000 | 4,712 | 约 2 B/字符 + 0.7 KB |
| 工具（2K 全文 + 2K 内联段） | 2,000 | 8,872 | 再 +2 B/字符 |
| 工具（2K 全文 + 内联 + 2K 基线） | 2,000 | 12,896 | 再 +2 B/字符 |
| 工具（64K 全文） | 64,000 | 194,280 | 全文 + 32K 预览 |
| 工具（200K 全文 + 64K 内联） | 200,000 | 594,441 | 全文 + 内联 + 32K 预览 |
| 工具（200K + 64K 内联 + 200K 基线） | 200,000 | 994,465 | 再 +全文基线 |

上表是整改前读数。§9.2 是按同一工装复测的整改后数值。

dsh 每条消息常驻 V8 堆字节（按 `packages/core/session/src/types.ts` 与
`packages/llm/llm/src/message.ts` 同形构造，Node `--expose-gc` 测量）：

| 样式 | 2,000 字符 ASCII | 2,000 字符 CJK | 拟合 |
|---|---:|---:|---|
| 用户 | 2,417 | 4,464 | 1 / 2 B/字符 + 0.42–0.47 KB |
| 助手 | 2,499 | 4,544 | 同上 |
| 思考（reasoning 块） | 2,453 | 4,496 | 同上 |
| 系统 | 2,433 | 4,480 | 同上 |
| 工具结果 | 2,507 | 4,552 | 1 / 2 B/字符 + 0.50 KB |
| 工具结果（20,000） | 20,499 | 40,520 | 1 / 2 B/字符 |
| 工具调用参数（200） | 362 | 528 | 1 / 2 B/字符 + 0.16 KB |

同长度对照（2,000 字符，COAX ÷ dsh）：

| 样式 | ASCII | CJK | 差值来源 |
|---|---:|---:|---|
| 系统 | 1.7× | 0.9× | 两边都只有一份正文；COAX 行对象更小，ASCII 差在 UTF-16 |
| 用户 | 3.6× | 2.0× | 行内 `StringBuilder` 再存一份同长正文 |
| 思考 | 3.4× | 1.9× | 同上；`MarkDone` 不释放缓冲 |
| 助手（单段） | 3.3× | 1.8× | `Text` + 缓冲容量 |
| 助手（双段） | 5.0× | 2.7× | 再加 `BodyText` 前缀与 `TailMarkdown` 后缀 |
| 工具结果（仅全文） | 1.9× | 1.0× | 单份正文时接近持平 |
| 工具结果（+64K 内联） | 3.5× | 2.0× | 内联段是第二份正文 |
| 工具结果（+内联 +基线） | 5.1× | 2.8× | 基线是另一份文件内容 |

## 2. 每条消息的构成

### 2.1 用户、思考、助手

`desktop/Coax.Desktop/ViewModels/Rows.cs`：

- `UserRow` 构造时把正文同时写进 `Text` 与 `_stream`（`:193-211`）；`_stream` 用于流式追加，
  收尾后没有释放。2,000 字符实测 8.7 KB，约两份 UTF-16 正文加 0.7 KB 行对象。
- `ThoughtRow` 同样保留 `_stream`（`:713-731`）；`MarkDone`（`:796-805`）只改状态，
  不释放缓冲。2,000 字符实测 8.4 KB。
- `AssistantRow` 收尾 `_stream.Clear()`（`:563-582`）把长度归零，底层缓冲容量仍常驻；
  同时保留 `Text` 与已封口 `BodyText`、`TailMarkdown`（≤4,096 字符）、`TailPlainRest`
  （`:454-467`）。单段收尾实测 8.4 KB（两份），双段 12.4 KB（三份）。
- 三者都用 `StringBuilder` 做增量累积，收尾后再把整串复制到 `Text`；`Text` 是渲染数据源，
  `_stream` 是累积缓冲，生命周期结束后两者仍同时存在。

### 2.2 工具行

- `ToolRow` 持有 `_fullOutput`（`ToolOutputStore`，内存上限 8M 字符）、`Sections` 内联段、
  `_previewSource`（首尾各 16K 字符，约 32K 字符）、`ResultBaseline`（读结果的整文件基线）、
  `Snapshot()` 里的文本副本。
- `ToolSection` 构造时对正文做 `LooksLikeJson` 判定（`Rows.cs:892-900`，`JsonProbeMaxChars=256K`），
  正文换值时双向维护 JSON 判定（`:943-961`）。
- 真实链路 `MainWindowViewModel.Session.cs:884-897`：`row.SetFullOutput(result.Text)` 保存全文；
  `CapToolBody` 在 64K 以内返回同一实例，超过 64K 才生成新的 64K 前缀串（并追加内联截断提示）。
  `SetFullOutput` 在 `Rows.cs:1212-1226` 调 `BuildPreviewSource`，超过 32,771 字符时生成
  约 32K 字符的首尾预览。
- 读结果另有基线（`MainWindowViewModel.Session.cs:906-914`）：基线是文件原文，
  与工具输出是两份不同内容；真实链路里 `row.ResultBaseline` 与 `changes.NoteRead` 共享同一实例。
- 测得的 994 KB 是「200K 输出 + 64K 内联 + 32K 预览 + 200K 基线」四类内容的总和；
  内联与预览是输出的重复投影，基线是另一份文件内容。

### 2.3 行对象与派生结构

- 每行是 `ObservableObject`，带属性通知、命令字段、若干集合；空工具行 687 B，
  用户行基础开销约 0.6 KB。
- `UserRow.FoldPreview` 为长提示保存前 3 个视觉行的副本（`Rows.cs:347-359`）。
- `RowHeightCache` 为已测量行保存高度（`Dictionary<object,double>`，约 32 B/行）。
- `Trajectory` 为每条工具消息投影一个 `TrajectoryRow` 记录（约 50 B，字符串多数与 `ToolRow` 共享）。
- `Snapshot()` 在需要时把 `Text` 再放进 `RowSnapshot`；生命周期短，但同一份文本会短暂多一个引用。

### 2.4 编辑消息的台账

`desktop/Coax.Desktop/Services/ChangeTracker.cs`：

- `ChangeEntry` 持有 `_before`、`After`、`_diffLines`、`_hunks`（`:21-30`）。
- `Compute` 为每条 diff 行生成带 `+ / - / 空格` 前缀的新字符串（`:74-101`）。
- `RecordObserved` / `RecordTurnSnapshot` 每次写入新增或整条替换条目（`:554-595`）。
- 一次 20 文件 × 200 KB 的回合，before + after 约 8 MB，逐行 diff 字符串再加数 MB；
  这是「编辑消息」在 UI 侧的底层表示，不属于聊天正文。

### 2.5 dsh 的对照机制

dsh 的会话消息是不可变值：`MessageBase { id, content: readonly ContentBlock[], source }`
（`packages/llm/llm/src/message.ts:137-179`），创建时 `deepFreeze(structuredClone(message))`
（`:208-212`）。一条消息只有一份正文；渲染器从 `content` 块派生视图，不在模型里保存
分段文本或预览副本。本文只对照这一条机制，不讨论它的分页或内容裁剪策略。

## 3. 机制问题

### 3.1 流式缓冲与最终正文双份

`UserRow` / `ThoughtRow` / `AssistantRow` 都用 `StringBuilder` 累积，收尾后 `Text` 与
`_stream` 的容量同时存在。2,000 字符时第二份约 4 KB，20,000 字符时约 40 KB；
行数越多，这部分越稳定地翻倍。

### 3.2 助手的分段产物

`BodyText`（已封口前缀）、`TailMarkdown`（尾部 Markdown）、`TailPlainRest`（尾部纯文本续段）
是同一段正文的三种视图。单段收尾保留 2 份，多段收尾保留 3 份；双段 2,000 字符实测 12.4 KB，
比单段多 4 KB。

### 3.3 工具行的多投影

全文、内联段、首尾预览是同一输出的三种表示。64K 输出实测 194 KB（全文 128 KB + 预览 64 KB）；
200K 输出 + 64K 内联 + 预览 594 KB。内联段在 64K 以内与全文同引用，超过 64K 才复制；
预览在 32,771 字符以上一定复制。

### 3.4 读结果的基线

工具输出是带行号 / 包装的读结果，基线是文件原文。两者是不同内容，不能合并；
机制问题是行与快照表各持有一个引用，需要确认只有一个所有者，避免同一内容出现两个实例。

### 3.5 行对象与每行命令

每行一个 `ObservableObject`、一组命令字段、若干集合。空工具行 687 B、用户行基础约 0.6 KB；
相比一份正文不算大，但在万行级别是数 MB 的固定开销。

### 3.6 派生字符串与重复解析

- `FoldPreview` 为长用户提示保存前 3 行副本。
- `LooksLikeJson` 对 256K 以内的正文做 `Trim` 与首字符判定；`JsonTree` 在展开时构建。
- `Snapshot()` 把 `Text` 再放进快照对象。
- 这些派生结构在单条消息上不大，但每条都多一次分配 / 一份引用。

### 3.7 编辑消息的全量台账

编辑消息的台账保存 before + after 全文，再保存逐行 diff 字符串。同一份变更在内存里有
三种表示（旧文、新文、逐行 diff），是编辑类消息最大的单项开销。

### 3.8 编码底价

.NET 字符串恒为 UTF-16（2 B/字符）；V8 对 ASCII 用 one-byte（1 B/字符）。纯英文内容上
COAX 的底价就是 dsh 的 2 倍；CJK 两边都是 2 B/字符，差距完全来自副本数。

## 4. 优化 TODO（只改单条消息的底层机制）

以下各项都不引入行数上限、不裁剪消息内容、不淘汰会话；只改变同一条消息的存储与引用方式。

### M1 文本行收尾为单份不可变正文

- 落点：`Rows.cs` 的 `UserRow` / `ThoughtRow` / `AssistantRow`。
- 做法：收尾时把 `_stream` 的内容交给 `Text`，随后释放缓冲引用；`Text` 作为唯一正文。
  `ThoughtRow.Resume` / 迟到分片需要续写时从 `Text` 懒重建缓冲（先补上已有正文再追加）。
- 验收：2,000 字符用户行 8.7 → 约 4.7 KB，思考 8.4 → 约 4.4 KB，助手单段 8.4 → 约 4.4 KB；
  流式追加、折叠、原始 Markdown 切换的探针全绿。

### M2 助手分段改为区间引用

- 落点：`AssistantRow.BodyText` / `TailMarkdown` / `TailPlainRest`。
- 做法：保存 `(start, length, kind)` 区间，区间指向当前 `Text`；绑定读取时切片成 string
  （控件接口是 string），不再为已封口段和尾部各常驻一份字符串。流式期间仍保持现有分块渲染行为。
- 验收：双段助手 12.4 → 约 4.7 KB；Markdown 块在流式期间不整体重建。

### M3 工具输出单缓冲 + 段引用

- 落点：`ToolRow.Sections`、`_previewSource`、`ToolSection.Body`、`ToolOutputStore`。
- 做法：`ToolOutputStore` 持有唯一全文；段正文用 `(offset, length)` 引用全文；
  预览按需从全文切片，不常驻 32K 副本；64K 内联不再产生第二份字符串。
- 验收：2K 工具行（无基线）实测 6.0 KB（正文一份 + 行对象与折叠预览）；带 2K 基线 10.0 KB；
  64K 194 → 130 KB；200K 594 → 402 KB；展开详情、复制全文、折叠预览的探针全绿。

### M4 读基线只保留一个所有者

- 落点：`ToolRow.ResultBaseline`、`ChangeTracker.NoteRead` / `BaselineOf`。
- 做法：保持行与快照表共享同一个 string 实例，并用断言钉住，不再新增副本。
  不采用弱引用：工具走 git 基线或回放行时快照表里没有这条基线，行侧引用是唯一副本，
  换成弱引用会让 diff 左栏退回空基线。
- 验收：200K 读行的行侧基线与快照表引用相等（只有一份实例）；Undo / diff 行为不变。

### M5 行对象瘦身

- 落点：`ToolRow.Sources`、`UserRow.Images`、`AssistantRow._scanner`、`UserRow.FoldPreview`。
- 做法：`Sources` 只在 WebSearch 行落地时创建；`Images` 懒创建（无图行不分配集合）；
  `_scanner` 收尾后释放，围栏状态缓存成布尔；`FoldPreview` 只在 `CanFold` 为真时计算。
  `[RelayCommand]` 已是懒初始化，不改成静态共享。
- 验收：空工具行与无图用户行的基础字节按工装实测下降，交互探针全绿。

### M6 编辑消息的台账改为紧凑变更表示

- 落点：`ChangeTracker.ChangeEntry`、`Compute`、`RecordObserved` / `RecordTurnSnapshot`。
- 做法：条目不再保留 `After` 全文，按 hunk 区间从 `Before` 重建（Undo 的磁盘核对、Diff 面板、
  hunk 还原都读重建后的文本）；`DiffLines` 的平铺视图按需从 hunk 拼出，不常驻第二份行列表。
  `Before` 仍由条目持有：工具结果条目没有第二份持久副本，整文件撤销依赖它；
  `turn-shadow` 条目的回滚已经走影子仓库。
- 验收：200 KB 文件编辑的条目从 before + after + 逐行 diff 降到 before + patch；
  Undo、Keep、Diff 面板与 hunk 还原的探针全绿。若要把 `Before` 也移出内存，
  需要给工具结果条目增加磁盘基线仓，另立一项。

### M7 派生解析结果不常驻

- 落点：`ToolSection.LooksLikeJson` / `JsonTree`、`RowSnapshot`、`FoldPreview`。
- 做法：JSON 判定只保留布尔值（已满足）；`Snapshot()` 共享 `Text` 引用（已满足）；
  `JsonTree` 随行离开视口一起回收（虚拟化面板会释放已实现行），`FoldPreview` 按需计算。
- 验收：大 JSON 工具行的托管增量不含第二份正文；展开 / 收起探针全绿。

### M8 单条消息的观测

- 落点：`SessionRuntime` 诊断属性、`MemoryLog`、`COAX_START_TRACE`。
- 做法：每小时日志追加 `sessions= rows= chars= toolChars= ledgerBytes= realized=`；
  trace 每分钟写一行同样的汇总（不按行打点，避免万行会话把 trace 刷爆）。
  计数在 UI 线程按分钟刷新进缓存，后台日志线程只读缓存，不跨线程枚举集合。
  这只做计数，不改任何容量策略。
- 验收：能从日志直接算出「每会话行模型」与「每 MB 正文的常驻字节」；
  1 GB 的「行模型 / 台账 / 未归属」三块能分开。

## 5. 实施顺序

1. M1（文本行双份）——收益确定、改动局部。
2. M3（工具多投影）——单条工具消息的最大头。
3. M2（助手分段）——多段助手常见，改动集中在渲染边界。
4. M6（编辑台账）——编辑消息的最大头，涉及 Undo / Diff 路径，单独验证。
5. M4 / M5（基线与行对象）——低风险瘦身。
6. M7 / M8（派生结构与观测）——收尾与后续定位。

## 6. 验收方案

| 场景 | 步骤 | 门槛 |
|---|---|---|
| 单条文本行 | 同一 2,000 / 20,000 字符分别构造 User / Thought / Assistant | 字节数达到 M1 / M2 目标；内容与折叠行为一致 |
| 单条工具行 | 2K / 64K / 200K 输出，含内联与基线 | 达到 M3 / M4 目标；展开、复制、预览一致 |
| 编辑消息 | 200 KB 文件一次编辑 | 台账 <200 KB；Undo / Keep / Diff 一致 |
| 回归 | `build.ps1 -Dev -Fast`、相关单测、`probe.ps1 shot` 覆盖的场景 | 0 error / 0 warning；探针全绿 |

取证工具：单条工装（`GC.GetTotalMemory` 前后差）、`MemoryLog` 小时行、`COAX_START_TRACE`、
`Probes.ProbeWindowState()`（已有 `rows / chars / revealed / protected / realized`）。
所有场景禁止用换页改善 `ws` / `pwsp`。

## 7. 未验证 / 边界

- 1 GB 里「2 个会话行模型 110–184 MB」按本机最大会话样本推算；某个会话保留多条 8M 字符
  工具输出时可以明显更大，未逐会话统计。
- 约 280–390 MB 的台账 / 缓存 / 未归属没有 CLRMD 归属。M8 已落地行模型字段，
  但本会话只验证了格式与单测；实际三块拆分要等运行实例积累小时日志。
- 原生 472 MB 与空壳基线约 395 MB 属于进程层，不在本文范围；原生内部比例未验证。
- dsh 的数字是 Node 同形结构测量，不是 dsh renderer / host 进程内读数。
- COAX 渲染层逐样式的字节未隔离；63 KiB/行是既有 663 行样本的均值。
- 单条工装用独立字符串实例模拟真实链路；真实链路里部分段与全文共享引用，
  实测值可能低于工装的最坏情况。

## 8. 复核记录（2026-12-14）

本节是实施前逐条核对 §1–§6 的结果；与正文冲突时以本节为准。

1. §3.1 成立：`UserRow` / `ThoughtRow` 收尾后 `_stream` 仍持有整份正文，
   `AssistantRow.FinalizeStreaming` 的 `Clear()` 只把长度归零、底层数组容量常驻。
   但 `Capacity = 0` 不能作为释放手段：`StringBuilder` 缩小容量会重新分配，行为随实现变化；
   改为释放缓冲引用、续写时从 `Text` 懒重建（M1）。
2. §2.2 / §3.3 的预览阈值是 32,771 字符（首尾各 16,384 + 3 字符省略标记），不是 32,773。
3. §2.4 / §3.7 成立，但条目里逐行 diff 与 hunk 共用同一批 `DiffLine` 实例：
   实际常驻是 `Before` + `After` + 每个改动行一份带前缀文本，不是三份完整行表。
4. M4 的前提需要修正：真实链路里 `row.ResultBaseline` 与 `Changes.NoteRead` 写进快照表的是
   同一个 string 实例（§2.2 已记录），不存在两个实例。行侧改弱引用会丢掉非快照表来源
   （git 基线、回放行）的 diff 左栏；M4 改为「保持单实例 + 补断言」。
5. M5 的前提需要修正：`CommunityToolkit.Mvvm` 8.4.2 的 `[RelayCommand]` 生成懒初始化属性，
   命令字段在首次绑定前是 null；可瘦身的是 `Sources`、`Images`、`_scanner` 与 `FoldPreview`。
6. M2 的区间引用在绑定层仍要物化成 string（控件接收 `string`）；省掉的是常驻副本，
   不是每次读取的临时串。
7. M7 已落地一半：`ToolSection.IsJson` 本身就是布尔值，`RowSnapshot.Text` 与行共享同一个
   string 引用；剩余是 `FoldPreview` 的按需计算与 `JsonTree` 的随行回收。
8. M3 的验收值按「行实际拥有几份正文」改写：2K 输出且无基线实测 6.0 KB（正文一份，
   余量是行对象与折叠预览）、带 2K 基线 10.0 KB（全文 + 基线两份，不再有预览 / 内联副本）。
9. 单条工装此前不在仓库里；本轮把 §6 的三组测量落进
   `desktop/Coax.Desktop.Tests/RowMemoryTests.cs`，阈值按 §4 目标断言。

## 9. 实施结果（2026-12-14）

M1–M8 全部落地：

| 项 | 落点 | 做法 |
|---|---|---|
| M1 | `Rows.cs` 的 `UserRow` / `ThoughtRow` / `AssistantRow` | 收尾把正文交给 `Text` 后释放 `_stream` 引用；续写时从 `Text` 懒重建缓冲 |
| M2 | `AssistantRow` | 头段 / 续段只存 `(start, length, kind)` 区间，绑定读取时从 `Text` 切片；流式分块行为不变 |
| M3 | `ToolRow` / `ToolSection` / `ToolOutputStore` | 全文只在 store 里一份；输出段存相对全文的区间，预览按首尾预算现切，不常驻副本 |
| M4 | `ToolRow.ResultBaseline` / `ChangeTracker.NoteRead` | 行与快照表共享同一 string 实例，用 `Assert.Same` 钉住 |
| M5 | `ToolRow.Sources` / `UserRow.Images` / `AssistantRow._scanner` / `UserRow.FoldPreview` | `Sources` / `Images` 懒创建；`_scanner` 收尾释放并转存围栏布尔；`FoldPreview` 只在 `CanFold` 时计算 |
| M6 | `ChangeTracker.ChangeEntry` / `DiffPayload` / `DiffLine` | 条目不再常驻 `After`，按 hunk 从 `Before` 重建；平铺 `DiffLines` 按需拼出；新增 `EstimatedChars` / `DiffLine.OwnedChars` |
| M7 | `ToolSection.IsJson` / `JsonCard` / `RowSnapshot` | JSON 只留布尔；`JsonTree` 随控件物化 / 回收；快照与行共享正文引用 |
| M8 | `RowModelStats` / `MemoryLog` / `MainWindowViewModel` | 每小时日志与每分钟 trace 追加 `sessions= rows= chars= toolChars= ledgerBytes= realized=`；UI 线程写缓存，后台只读 |

### 9.1 复测（整改后）

同一工装（`RowMemoryTests`，`GC.GetTotalMemory(true)` 前后差，行保持存活，64 条平均）：

| 样式 | 整改前 | 整改后 | 变化 |
|---|---:|---:|---:|
| 用户 2K | 8,704 | 4,439 | −49% |
| 思考 2K（已结束） | 8,389 | 4,120 | −51% |
| 助手 2K 单段 | 8,368 | 4,120 | −51% |
| 助手 2K 双段 | 12,416 | 4,120 | −67% |
| 工具 2K（全文 + 内联段） | 8,872 | 6,015 | −32% |
| 工具 2K + 2K 基线 | 12,896 | 10,025 | −22% |
| 工具 64K | 194,280 | 130,032 | −33% |
| 工具 200K | 594,441 | 402,368 | −32% |
| 工具 200K + 内联 + 基线 | 994,465 | 802,024 | −19% |
| 编辑 200K 局部改动 | — | 7,248 | 新增读数 |
| 编辑 200K 全量重写（最坏） | — | 1,476,152 | 新增读数 |
| 大 JSON 工具行 109K | — | 1,976 | 新增读数（复核 Round 2 后） |

说明：

- 工具 2K 的对照取整改前的「全文 + 内联段」8,872：新工装会读一次预览绑定，拿旧的纯全文读数对照不可比。
- 编辑台账整改前没有保留同输入的工装读数；全量重写在 `TextDiff` 的 4M DP 单元上限内退化为整段替换，
  条目仍要保存 5,000 行新增文本，这是内容本身的下限；局部改动的收益来自不再保存 `After` 与逐行视图。
- JSON 用例的源串在测量前已存在，读数只含行对象与段结构，用来证明 JSON 判定不产生第二份正文。
  同一实测里 `OutputSection.IsJson` 为 true。

### 9.2 验证

- `dotnet test`（`RowMemoryTests` / `RowRangeSemanticsTests` / `ChangeEntryCompactTests` / `RowModelStatsTests`）：37/37 通过。
- 完整桌面单测 `Coax.Desktop.Tests`：289/289 通过。
- `probe.ps1 shot`（默认 `fold` 场景，快档）：33/33 通过，exit 0（`artifacts\probe\last`）。
- 探针构建 `Coax.Desktop` Release：0 warning / 0 error。
- 运行中的 Coax 实例（两个 `artifacts\win-x64-aot` 进程）全程未终止。

### 9.3 未验证

- 真实宿主里逐行的常驻字节没有 CLRMD 归属；§9.1 是工装口径。
- 每小时日志的新字段只验证了格式与纯函数输出，尚未等到真实实例的下一个整点采样；
  「行模型 / 台账 / 未归属」三块的实际拆分要等日志积累。
- `JsonTree` 的回收依赖虚拟化面板释放已实现行；探针覆盖折叠 / 展开交互，未对大 JSON 单独计时。

#### 已知限制（本轮未改）

- `ChangeEntry.DiffLines` 每次访问重建平铺列表（`ChangeTracker.cs:380-395`）。影响面：Diff 面板选区、
  `Diff5kProbe` 等读一次 `.Count` / 枚举就整份拼一遍。不修理由：平铺视图与 hunk 视图共用 `DiffLine`
  实例（选区状态挂在行上），缓存要为条目补一套失效链路，比每帧的短列表分配更难维护。
- `DiffLine.Text` / `Content` 每次读取分配带前缀字符串（`ChangeTracker.cs:536-558`）。影响面：Diff 面板
  逐行渲染与复制。不修理由：面板只渲染可视窗口、单行短，收益低于改接口（`Text` 被 XAML 与撤销守卫复用）。
- 收尾后的助手行 `Text` 再被改写时走一次全量重扫（`Rows.cs:602-609`）。影响面：worker 改写已收尾行时
  的一次 O(n) CPU。不修理由：定稿行改写频率低；保留增量切分器会为一次性路径增加状态量与出错面。
- JSON 探测在首字符为括号且预算内时每片做一次瞬时物化（`Rows.cs:1219-1256`）。影响面：每条更新的
  一份 ≤64K 临时字符串（用完即弃，常驻为 0）。不修理由：改 span 解析要动 `JsonText.TryParse` 的接口。


### 9.4 复核整改（Round 2，2026-12-14）

Reviewer 指出 M3 的「全文只在 store 里一份」在落盘后不成立，另有三处行为回退。整改如下：

- 落盘释放：`ToolRow.SpillOutputToDisk` 先把输出段改挂独立内联前缀（≤64K + 截断说明）再 `ForceSpill`，
  `BindOutputBody` 在 store 已落盘时直接挂前缀副本。store 落盘只丢自己那份引用，段落不再钉住全文；
  `OutputMemoryChars` 明确为「store 持有的字符数」，段落前缀计入行的 `EstimatedChars`。
- 新文件撤销：`ChangeEntry.RebuildAfter` 在无写前基线时按 hunk 顺序拼 `add` + `ctx`
  （旧侧是 `SplitLines("")` 的一行空内容，新文件里的空行以 ctx 行出现），撤销时与磁盘比对不再误判。
- 助手尾部通知：`SplitStreaming` 对尾部三个区间做逐字符区间比较（不分配字符串），同长改写也发通知。
- 收尾后区间：切分器释放后 `Text` 再被替换时走 `StreamingMarkdown.ScanRangesOnce` 一次性重算区间。
- 工具段正文读取：`ToolSection.Body` 物化结果按区间缓存（换区间 / 换正文时置空），流式更新每片只物化一份。
- 观测收口：台账字节先宽化为 `long`；`EstimatedChars` 计入未算 diff 时的写后文本；
  `_rowStatsTimer` 随窗口收尾停止；去掉每分钟一条的 `rowmodel` trace（每小时 `MemoryLog` 已有同样读数）。

#### 9.4.1 第二轮复审整改

- JSON 判定与截断：内联段按 64K 截断时尾部字符落在 token 中间，退出判定不再看闭合符；
  落盘后段挂的独立前缀（末尾是截断说明）同样按截断处理。大 JSON 行的 `IsJson` 在连续更新与落盘后
  保持为 true，不再随更新次数翻转或永久退回原始文本。
- 缓存范围：`RefreshJson` 改走不写 `_bodyView` 的 `MaterializeBody()`，只有绑定读取才缓存。
  大 JSON 工具行回到 1,976 B（无第二份内联副本），`tool JSON 109K` 用例上限按实测收紧到 2,215 B。
- 正文段通知：`BodyText` 也改用 `SameRange` 逐字符比较，收尾后等长替换不再漏通知。
- 收尾后重切：`ScanRangesOnce` 路径重置 `_tailHeadFrozen`，>4K 尾部改写不会沿用旧串的切点。
- `AdoptSpilledOutput` 递增 `_outputVersion`，与 `SetFullOutput` / `SpillOutputToDisk` 一致。
- `UserRow.Images` 改为 `IReadOnlyList` + `Array.Empty`，无图行共享只读空集合。

#### 9.4.2 第四轮复审整改（P2-A..P2-E，2026-12-14）

- 占位行实例策略：无行级差异的 `DiffLines` 改回「按条目缓存一份」（`ChangeTracker.cs:396-410`）。
  Diff 面板持有打开时的快照，选区命令却重新取列表写 `IsSelected`；按条目复用时两边落到同一实例，
  条目之间各持一份，不会串选中态。`DiffLine.Content` 与 `Text` 对无前缀行统一返回原文。
- `EstimatedChars` 缓存：字段 `_estimatedChars` 在构造（跳过 diff）、`Apply`、`MarkDiffUnavailable`
  三处重算，`CaptureRowModelStats` 读缓存（O(1)），口径不变（写前 + 未算 diff 的写后 + 新增行 `OwnedChars`）。
- 截断退出门槛：`RefreshJson` 按「是否截断」选预算——未截断用 `JsonExitProbeMaxChars`（64K），
  截断正文用 `JsonProbeMaxChars`（256K）整段确认，不再依赖内联上限与尾注之间千余字符的余量。
- 日志区域性：`MemoryLog.BuildLine` 的全部数值字段显式 `CultureInfo.InvariantCulture`；
  `RowModelStatsTests` 在 `ar-SA` 区域下生成整行，再按 InvariantCulture 逐字段解析。
- 测试上限口径：`RowMemoryTests` 上限按实测值留 10–15 % 余量（实际取约 +12 %），
  并在头注释写明读数口径（`GC.GetTotalMemory` 近似值）。





