# 会话流历史档案与「显示更早」跨数据层（2026-12-07）

> 状态：已实现并在真实会话（`--load-session`，隐藏桌面）取证。
> 用户原话：「这里顶部怎么不能往上翻了？」（会话流已滚到顶，上方没有更多内容可加载）。

## 1. 问题

- 数据层 `SessionRuntime` 保留 400 行 / 120 万字符，超出后从头部丢弃（`MaxRows`、`MaxRowCharsTotal`）。
- 渲染窗口 `RowWindowStart` 到 0 后，`LoadEarlier` 没有可补的行，顶部永久停在最早的一条保留行。
- 翻页瞬间 `VirtualizingStackPanel` 用「已实现行均值」估算未实现行高（`EstimateElementSizeU`）；
  旧视口里的长正文行把均值拉高：91 行报 `extent=184574`，回顶后仍是 173184（`coax-hist9`），
  滚动条长度与顶部定位都不可靠。

## 2. 实现

数据层（`ViewModels/SessionRuntime.cs`）：

- `ArchivedRows`：裁剪前先 `Snapshot()` 成 `RowSnapshot`（最小副本），再释放行对象；
  档案预算 `MaxArchivedChars = 1_500_000`、`MaxArchivedRows = 4_000`，超出从最旧一端丢弃。
- `RevealArchived(count)`：取档案尾部（离当前窗口最近）一页并 `Restore()` 成行；
  `RevealedRows` / `RevealedChars` 同步抬高 `RowLimit` / `CharLimit`，翻出的行不会被下一轮裁剪立刻丢回去。
- 关闭 / 重置会话时 `ClearArchive()`。

视图模型（`ViewModels/MainWindowViewModel.cs`）：

- `HiddenEarlierCount = clamp(RowWindowStart, 0, Rows.Count) + ArchivedRemaining`，`HasEarlier` 随之变化。
- `LoadEarlier`：窗口头大于 0 时照旧前移一页；窗口头到 0 且档案非空时，复活
  `HistoryRevealStep = 400` 行，用 `SuppressRowEvents` 挂起逐行事件、插回 `Rows` 头部，再 `RebuildDisplay`。
- 真插入了行时发 `HistoryRevealed`；没有插入不发。

视图（`Views/MainWindow.axaml.cs`）：

- `OnHistoryRevealed`：换一个新的 `VirtualizingStackPanel` 实例（行高均值从新窗口顶端重新起算），
  `TranscriptAutoScroll.RestoreBrowsing(scroll, 0)` 回顶并 `UpdateLayout`，
  再以 `DispatcherPriority.Loaded` 钉一次偏移。

## 3. 取证（真实会话，隐藏桌面）

顶部（`coax-hist13/83-replay-top`）：

```
top offset=0 extent=17816 viewport=714 mode=Browsing
rows=400 shown=32 earlier=True hidden=972 archived=972 archivedChars=1499882 revealed=0
label='显示更早的 400 条（共 972 条未显示）'
```

三页翻页（`coax-hist13/82-replay-tail.probe.txt`）：

```
loadEarlier page=1 rows=800 shown=91 earlier=True hidden=572 revealed=400 label='显示更早的 400 条（共 572 条未显示）'
pageAfter offset=0 extent=4459 viewport=714
pageTop   offset=0 extent=4459 viewport=714
loadEarlier page=2 rows=1200 shown=183 earlier=True hidden=172 revealed=800 label='显示更早的 172 条'
pageAfter offset=0 extent=6387
pageTop   offset=0 extent=6387
loadEarlier page=3 rows=1372 shown=250 earlier=False hidden=0 revealed=972 label='显示更早的消息'
pageAfter offset=0 extent=6701
pageTop   offset=0 extent=6701
```

- 修复前（`coax-hist9`）：`pageAfter extent=184574`、`pageTop extent=184574`、`extentProbe.settled extent=173184`。
- 修复后：三页 `pageAfter/pageTop` 的 extent 依次 4459 / 6387 / 6701，与真实行数同量级。
- 面板重建的必要性（`coax-hist10` 试验）：同一状态 `extentProbe.recreated extent=4459 offset=0`；
  不重建时为 173184。
- OCR `83-replay-top.png`：按钮之后依次为「执行 21 条命令」「Write …」「执行 1 条命令」…，视口落在真实内容上。
- 手动滚动 300px 再回顶（`coax-hist14/83b2-after-scroll-back.png` 临时抓图）：extent 仍回到 173184，
  但 offset=0 的画面仍是「显示更早的 400 条（共 572 条未显示）」与「执行 6 条命令，读取 4 个文件，搜索 1 个模式」，内容不空白。
- 三页探针 `EXIT 0`、`err.txt` 0 字节；`build.ps1 -Dev -Fast` 0 Warning / 0 Error；
  `build.ps1 -Tests` 551 passed / 0 failed。

## 4. 未验证与限制

- 档案只在内存里：重启后更早的行仍不可达。会话磁盘日志
  （`~/.grok/sessions/<cwd>/<id>/updates.jsonl`）没有读取接口，`GrokSessionDisk` 只读 `summary.json`；
  要从磁盘回读需要新增解析层。
- 档案预算 1.5M 字符 / 4000 行：超出部分从最旧端丢弃。本会话 972 行 / 1,499,882 字符，在预算内。
- 虚拟化 `extent` 的均值估算在手动滚动后仍会虚高（173184）：影响滚动条长度与拖动精度，
  offset=0 的内容正确。本轮只在「翻页—回顶」路径重建面板，没有替换估算器。
- 面板重建发生在每次 `HistoryRevealed`；连续翻多页的耗时没有单独量测（三页探针各等 400–500ms 完成）。
- worker transcript 的「显示更早」没有单独取证。
