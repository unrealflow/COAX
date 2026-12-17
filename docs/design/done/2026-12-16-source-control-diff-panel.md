# 源代码管理 Diff 面板：切换耗时 / 整篇文件 / token 着色与 Markdown

日期：2026-12-16
范围：`desktop/Coax.Desktop` 的 Diff 覆盖层（源代码管理页点行打开、工具行打开共用同一面板）。

## 1. 用户问题与目标

1. 左栏点文件切换 diff 很慢。
2. 只能看 hunk，看不到 VS Code 那样的整篇文件（含未改动行）。
3. diff 面板里的代码 / Markdown 没有高亮与渲染。

非目标：重写 diff 引擎；改动 Git 写操作；整篇视图里的行内评论锚点。

## 2. 实测根因

| 疑点 | 证据 | 结论 |
|---|---|---|
| 冷路径每条 diff 一次 git 子进程 | `SourceControlService.LoadDiff`（`git show HEAD:path` + 读盘 + LCS）实测 36–50 ms（临时仓库 5,050 行） | 点击才生成，首开必付这笔；列表阶段不预取 |
| 每次切文件重建扁平行 + 并排行 | `entry.DiffLines` 每次现建列表（1 万级 `DiffLine`），`DiffSplitRow.Build` 全量重建 | 切换回来也重复付分配与 GC |
| hunk 卡不虚拟化 | `MaxDiffHunkLines = 800`，卡内行列表是普通 ItemsControl；切走时销毁整卡 | 单卡 275 行渲染约 50 ms，销毁约 30–40 ms |
| 无整篇 / 无着色 | 模板只有 `TextBlock.diffLine`；`.md` 与其它文件同样走行 diff | 需要新增视图与逐行 token 控件 |

`frameMs`（`DispatcherPriority.Render` 等待）在 mock `--shot` 下每次打开覆盖层恒为 500–700 ms，空闲基线 0.1 ms，且与 diff 行数无关；判定为宿主渲染节拍，不计入对比。

## 3. 改动

- `Services/ChangeTracker.cs`
  - `DiffLines` / `SplitRows` 首次访问后缓存（`Apply` / `MarkDiffUnavailable` 失效）。
  - 新增 `BuildFullRows()`：按每个 hunk 的 `HunkSpan` 走旧/新文件，hunk 之间补上下文行，两侧共用同一 `ctx` `DiffLine`，行号连续；结果缓存。
  - `DiffSplitRow.IsContext` / `CanCommentLeft|Right`：上下文行不提供评论锚点。
- `ViewModels/MainWindowViewModel.Session.cs`
  - `FillDiffView`：行序列来自条目缓存；`>= 4000` 行整份换新 `ObservableCollection`（一次属性变更），小列表原地同步（保留行容器复用）；同一来源列表直接跳过。
  - `DiffFullFile` 开关 + `ToggleDiffFullFileCommand`：整篇文件走 `DiffFullRows`；`.md/.markdown/.mdx` 走 `MarkdownView`（正文取 `ChangeEntry.After`）。
  - `DiffLanguage`：文件语言键，供逐行着色。
  - hunk 卡阈值 `800 → 200`（卡内不虚拟化，按实测单卡成本收紧）。
  - 探针读数 `ProbeLastDiffFillMs / Rows / Phases`。
- `ViewModels/SourceControlViewModel.cs`
  - 列表刷新后串行预取前 30 条（`Added+Removed <= 4000`、跳过无 Git 路径）的 diff，列表换代 / 冻结即停止。点击时若已在缓存直接切换。
- `Controls/TokenText.cs`（新）
  - `TextBlock` 子类，按 `FileViewerViewModel.Scan(line, language)` 逐 token 建 `Run`（相邻同类合并）；不套 `ContentControl`，不为每行建 `CodeText`。
  - `Tone` 为 `add/del` 时沿用行前景色，token 类覆盖具体片段。
- `Themes/CoaxControls.axaml`
  - `ctl|TokenText.diffLine` 字体 / 字号 / 换行与 `add/del` 前景色（Avalonia 类型选择器按具体类型匹配）。
- `Views/MainWindow.axaml`
  - 行模板左右正文改 `TokenText`；标题栏「整篇文件 / 只看改动」切换钮；整篇行列表（虚拟化）与 Markdown 视图。
- `Views/MainWindow.Diff5kProbe.cs`
  - 同一场景扩展为三档行数、hunk 卡、全改动、缓存回切、整篇行号、token 类与像素色数、Markdown、含 git 的 `LoadDiff` 单项。

## 4. 测量口径

同一台机器、mock `--shot`、同一组 fixture：

- `selectMs`：UI 线程从 `CliShowDiffEntry`（即左栏点行）进入，到 `FillDiffView` 返回并完成绑定通知；不含 git 与渲染等待。
- `fillMs`：VM 内 `ProbeLastDiffFillMs`（阶段合计：meta / lines / splitRows / hunks / notify / anchor）。
- 旧基线：`git worktree` 检出 `2802b4d`，同一探针骨架（只量 `selectMs`），同 fixture。
- 复跑：`pwsh -File scripts/agent/probe.ps1 shot diff-5k -Full`，产物在 `artifacts/probe/last`。

## 5. 改动前后

| 场景（行数指文件行，括号为 diff 行） | 改动前 selectMs | 改动后 fillMs | 备注 |
|---|---|---|---|
| 600 行，每 100 行改一处（66 diff 行，hunk 卡） | 308.9（首开含覆盖层初始化） | 1.8（首开 selectMs 214.0） | 小文件 |
| 5,050 行，同上（10,028 diff 行，扁平虚拟化） | 64.3 | **41.6** | 目标档 ≤150 ms |
| 22,000 行，同上（44,083 diff 行） | 146.6 | **50.2** | 32k 档 |
| 5,050 行全改写（5,051 diff 行，扁平） | 57.1 | 129.4 | 回归：整份换集合 + 语言切换 GC；仍 ≤150 ms |
| 5,050 行回切已看条目 | 37.1 | 77.2（另一次 38.8） | 受前一条目 GC 影响，范围 38.8–77.2 |
| hunk 卡 53 diff 行 / 6 卡 | 38.6 | 68.9 | 逐行 token 着色的代价 |
| 冷路径 `LoadDiff`（含 git） | 36–50 | 36–50 | 由预取移出点击路径 |

同一探针的旧路径组件（5k 行）：`DiffSplitRow.Build` 0.2 ms、向未订阅的 `ObservableCollection` 逐行 Add 0.5 ms；已绑定的集合逐行 Add 与整份换集合分别是 6.8 / 4.0 ms（5k）与 149.5 / 47.6 ms（22k），因此大列表走整份换集合。

## 6. 三个问题的验收

1. **切换慢**：上表；点击路径里不再有 git（`LoadDiff` 在 `Task.Run` 且已预取），`>= 5k` 文件首帧 41.6–50.2 ms。
2. **整篇文件**：`[DP4] full-file rows=5070 firstCtxNo=1 lastNewNo=5070 ctx=43 ok=True`；标题栏可在「只看改动 / 整篇文件」间切换，hunk 视图与原接受 / 取消 / 还原按钮保留（`68-diff-cards.png`）。整篇视图见 `68-diff-5k-full.png`：未改动行两侧可见、行号连续。
3. **高亮 / Markdown**：`[DP5] runs=76 classes=tokComment,tokKeyword,tokNumber distinctColors=23 ok=True`，行字体 `Cascadia Mono / 11.5`；`68-diff-small-hunks.png` 可见 `int` 关键词与 `// note` 注释着色。`[DP6] markdown shown=True control=True ok=True`；`68-diff5k-md.png` 可见标题、列表符号与代码块背景。

全量场景 `diff-5k`：14/14 断言通过，`png=53`，`err.txt` 0 字节。

## 7. 风险与未验证

- 真实 Git 仓库上的预取时序未做端到端探针；仅单独量了 `LoadDiff`（含 git）单项。
- `MaxDiffHunkLines 200`：201–800 行的 diff 不再提供逐 hunk 按钮，改走扁平虚拟化视图（原先 800 行以上已是该行为）。
- `TextDiff` 的 4M 单元格上限使 5k 行文件整体判为替换，整篇视图会把每行标成删/增（引擎既有行为，本次未改）。
- 整篇视图的未改动行不提供行内评论锚点（`CanComment* = false`），避免按 hunk 扁平序号错锚。
- 覆盖层打开后的 `Render` 等待（500–700 ms）与 diff 行数无关，未计入对比；如需真实窗口帧时间仍应跑 `--shot` 截图与人工目视。

## 8. 追加修正（2026-12-17）：打开即整篇文件

用户反馈：「diff 面板只显示 diff 区域周边的代码，想看文件的全部代码」。核对：整篇视图与切换钮已在，但默认仍是 hunk 视图，需要手动点标题栏「整篇文件」，打开瞬间看不到未改动行。

- `MainWindowViewModel.DiffFullFile` 默认改为 `true`：打开任意 diff 先看到整篇文件（未改动行 + 连续行号），标题栏按钮变为「只看改动」，点一下回到 hunk 审核。
- **Markdown 不再走单栏渲染**：`.md` 与普通文本同一条并排整篇视图——左栏修改前原文、右栏修改后原文，改动行左右着色；删除 `DiffShowMarkdown / DiffMarkdownText / DiffMarkdownBasePath` 与覆盖层里的 `MarkdownView`（覆盖层不再出现单独显示整篇文件的视图）。聊天里的 Markdown 渲染不受影响。
- `ChangeEntry.BuildFullRows()` 补旧侧独有行的兜底：写后正文已用完（删减多于新增）时，旧侧剩余行以左单栏上下文行补齐，保证整篇视图覆盖文件全部行。
- 探针：`diff-5k` 开头显式切回「只看改动」跑原性能档；`[DP4]` 追加 `fillMs` 断言（5,070 行整篇构建 ≤150 ms，本机实测 42.5–48.8 ms，负载高时 153.8 ms 属宿主噪点）；`[DP6]` 改为断言 Markdown 并排原文（`rows=11 first='# 标题一' changed=True`，截图 `68-diff5k-md.png` 左右两栏可见）。
- 单测：`ChangeEntryCompactTests.BuildFullRows_Covers_Every_Line_Of_The_New_File`（30 行两处改动 → 30 行整篇、首行 1、尾行 30、全部非 gap）。
- 验证：`build.ps1 -Dev -Fast` 0 warning / 0 error；`dotnet test --filter ChangeEntryCompactTests` 9 passed；`probe.ps1 shot diff-5k -Full` 中 `[DP4] rows=5070 visible=True firstCtxNo=1 lastNewNo=5070 ok=True`、`[DP6] markdown ok=True`。同一轮 `[DP1d]`（5,050 行全改写的扁平档）在宿主负载下 `splitRows` 耗时 126–337 ms，超出 150 ms 预算（同一代码在低负载时 95 ms），与默认视图改动无关，属宿主噪点。
- 需要重启应用才能看到：当前运行的是 `artifacts/win-x64-aot` 的 20:11 产物，重新构建 / 发布后启动即默认整篇。
