# Coax 桌面端：九条需求收口 + 额外问题核查（2026-11-26 · r26）

本轮对象是用户逐字提出的 9 条缺陷。判定只看终版发布包的窗口行为：
`artifacts\win-x64\Coax.Desktop.exe`（2026-11-26 13:18:26，folder / self-contained win-x64 / 0 PDB / 160.1 MiB），
证据在 `docs/evidence/2026-11-26-r26/`，时间全部晚于该 exe。

## 1 · 九条需求与证据

| # | 用户原话 | 现状 | 证据 |
|---|---|---|---|
| 1 | 很多按钮点击后会留下白框 | 已修 | `buttons/57-buttons.probe.txt`（51 颗可见按钮 × hover / pressed / focus 三态，控件外扩 4px 环纯白 `0`，`[BT9] fails=0 total=51`）；`realmouse/realmouse.probe.txt`（headless 桌面真实后台点击 10 次，每次截图，点击框外扩 4px 环纯白 `0`） |
| 2 | Chat 面板回车需要直接发送 | 已修 | `composer/55-composer-keys.probe.txt`：`[CK1] enter handled=True userRows=0->1 echoed=True composer=''`；`[CK2] shiftEnter handled=True sent=False composerLen=27`；`[CK3] imeComposing preedit='coax' handled=False sent=False`；`[CK4] emptyEnter handled=True userRows=1->1`；`[CK5] focusOnToolbar handled=True canSend=True sent=False queued=True composer=''`（回合进行中按回车 = 进队列，与 `SendTip` 的「排队」一致） |
| 3 | terminal 气泡条目对标 ChatACP 使用描述 | 已修 | `agentterm/51-agent-terminals.probe.txt` `[AT1] summary='1 个 agent 命令运行中 · 最近 Run powershell'`；命名口径在 `Services/TerminalEntryNaming.cs`，执行类工具有 `description` 时 `Run: 说明`（clamp 120），否则 `Run 程序名`（clamp 72，剥前置 `cd`/`pushd`）；`agentterm/58-entry-naming-postexe.probe.txt`（13:43:24 重跑 `Coax.Spike ti`，24 项断言全 PASS，含 `Run: 跑单元测试`） |
| 4 | 拖动 Chat 与右侧栏分界线有明显卡顿 | 已修 | `drag/54-drag.probe.txt`（终版 3 次：mean 11.09 / 11.52 / 11.38，p95 16.84 / 16.87 / 17.00，`gt33=1`，`[DR2] during saves=0 composerFits=0 workerFits=0 applies=0`）；`drag-baseline/54-drag.probe.txt`（同一 headless 环境、同样发布的 HEAD：mean 22.23，p95 45.25，`gt16=119`，`gt33=75`，`[DR2] during saves=11 composerFits=280 workerFits=280`） |
| 5 | 打开文件还是有明显卡顿 | 已修（单文件）；多标签偶发一次绘制尖峰待观察 | `fileopen/53-file-open.probe.txt`：`[FO2] legacy ui=52.0 paint=182.1 | new ui=3.5 paint=6.2`；`[FO3] repeatOpen new ui=1.0 paint=2.8 applies=0`；`[FO5b] multiTabLegacy totalMs=118.7` 对比 `[FO5] multiTab totalMs=204.6 worst=99.7`（`run.ps1` 单次 paint 97.8 ms，两次复跑仍在 61–98 ms，根因未定位，见 §3） |
| 6 | 右栏 + 号新建终端，多终端并存，其余面板唯一 | 已修 | `terminal/52-terminal-pages.probe.txt`：`[TP1] clicks=3 tabs=3 distinctAdds=3 activeIsNewest=True titles=[终端 1 | 终端 2 | 终端 3] singlePages=[workbench=True files=True inspector=False agentRuns=False]`；`[TP2] distinctPids=3/3`；`[TP3]` 关中间页签后 active 正确；`[TP5] restored tabs=2/2 titlesMatch=True`；`realmouse/06-new-terminal-3.png` 是真实鼠标点 3 次后的窗口（三个终端页签并存） |
| 7 | agent 运行记录改为独立页面，终端面板只给用户用 | 已修 | `agentterm/51-agent-terminals.probe.txt`：`[AT1a] page tab=4 agentRunsVisible=True terminalVisible=False terminals=1`；`[AT1c]` 从别的页签点 chip 回来仍落在 agent 运行页；`[AT1d] workspaceLabel vm='COAX' … bound=True`；`[AT1e] drawerScroll … follow=True`；`[AT2c] alive=False confirmed=yes` |
| 8 | Chat 输入栏上下文统计算法错误 | 已修 | `ctx/56-context.probe.txt`：`[CTX1] final used=138837 window=250000 pct=56 title='上下文：本回合 138,837 / 250,000 tokens（56%）'`；`[CTX2] liveAccepted=True used=45421 pct=18`；`[CTX3] dup=False throttled=False later=True nonLive=False`；`[CTX4] ok=True` |
| 9 | 先核查其他影响功能与体验的问题，一并修复 | 见 §2 | 逐条结论都附文件行号或探针输出 |

## 2 · 额外问题清单

### 成立，已修（性能 / 外观 / 重构）

1. **回合进行中按回车 / 点发送没有任何反应**，与按钮提示「排队（当前回合结束后自动发送）」矛盾。
   `MainWindowViewModel.cs:5348` 的 `SendCommand` 原先受 `AsyncRelayCommand.IsRunning` 限制（`SendAsync` 一直 `await` 到回合结束），
   而 `SessionController.SendAsync` 本来就有忙碌入队分支（`SessionController.cs:239`）。
   改为 `AllowConcurrentExecutions = true` 后，回合进行中的第二次发送走队列，证据 `[CK5] queued=True composer=''`。
2. **Agent 运行页整表实体化**：旧内联 `ItemsControl` 没有虚拟化面板，200 条上限会一次建满。
   页控件 `Views/AgentRunPageView.axaml:53` 用 `VirtualizingStackPanel CacheLength="0.5"`，行对象按条目 id 原地复用
   （`ViewModels/AgentRunPageViewModel.cs` 的 `Rebuild`）。
3. **Agent 运行页在不可见时也全量投影**：新接线只在页面可见时投影，且有运行中的命令时 1 s 节拍刷新进行中耗时
   （`MainWindowViewModel.cs:2309` `BuildAgentRunSnapshot`、`:2378` `UpdateAgentRunTicker`）。
4. **Agent 运行页摘要用命令文本而不是使用描述**：`AgentTerminalSummary` 改用 `EntryName`，与条目名同口径（`[AT1]`）。
5. **大文件打开在 UI 线程同步分词**：`FileViewerViewModel.cs:645` 的同步分词阈值 256 KiB → 32 KiB，
   超过即走后台分词；`[FO2]` 单文件 956 KB 的 UI 线程耗时 52.0 ms → 3.5 ms。
6. **拖动中缝期间整列重排 + 每帧落盘**：HEAD 发布包在同一次拖动里 `saves=11`、`composerFits=280`、`workerFits=280`；
   现版本拖动期全 0，松手才 `SaveLayout` 一次。
7. **右栏页签条整表替换**：同键时只就地更新标题 / 图标 / 高亮（`MainWindowViewModel.cs:2586-2600`）；
   结构变化后按 key 恢复选中，终端页签关掉后落到相邻页签（`:2612 NormalizeDetailsSelection`）。

### 成立，功能缺失 / 需产品确认（写入待审，不在本轮自作主张实现）

1. **Agent 运行页没有搜索与导出**：文件页有 `Ctrl+F` 与导出，运行记录页只能滚动。是否要对标 ChatACP 的命令历史搜索，待确认。
2. **点页头 chip 会自动展开最近一条的输出**（`MainWindowViewModel.cs:2296`）：用户收起后再点 chip 会再次展开。
   这是「定位最近一条」的现有行为，是否改成「只切页不展开」待确认。
3. **Agent 运行页按命令条目分页，而不是按对话轮次聚合**：同一次对话里多条命令是并列条目。
   若要按轮次分组（ChatACP 的 turn 视角），需要新的数据契约，待确认。

### 不成立

1. **「白框是按钮背景色没设」**：实测是 Fluent 主题的 `ButtonBackgroundPointerOver=#FFFFFFFF`、
   `ButtonBackgroundPressed=#66FFFFFF` 与焦点 Adorner 的白色主刷；已在 `Services/CoaxPalette.cs` 覆盖资源键、
   `App.axaml` 同步模板底样式收口（详见 `docs/evidence/2026-11-26-r26/focusbox/`）。
2. **「+ 号会跳到前一个终端」**：现版本每次点击都是新实例（`[TP1.1]`–`[TP1.3]`，三个独立 pid）。
3. **「上下文统计错误」**：与 ChatACP 夹具一致（`[CTX1]`/`[CTX4]`，计数与百分比都可复算）。

## 3 · 未验证 / 待观察

- **有壁纸时的拖动帧耗**：本轮 fixture 的 `BackdropGlass` 是 `frost=off:no-master`（无壁纸层），
  测不到背景玻璃在拖动期的重算成本。真实壁纸下的帧耗未验证。
- **多标签打开文件的偶发绘制尖峰**：`run.ps1` 在 `[FO5]` 里两次出现 61–98 ms 的 paint（旧路径同文件 10.9 ms）。
  单文件与重复打开路径都已是 3–6 ms，尖峰只在连续开 10 个标签时出现，根因未定位（疑似 GC / 首次布局）。
- **200 条运行记录上限下的滚动帧耗**：页控件已虚拟化，但未造 200 条夹具量测。
- **多显示器 / 不同 DPI 下的拖动与打开文件**：只在 1440×900 / DPI 96 的 headless 桌面取证。
