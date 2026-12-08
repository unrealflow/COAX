# Coax 桌面端：会话历史改读 Grok 档案（B+，2026-12-08）

B+ 口径：COAX 不再保留自己的历史正文。新建会话照常实时渲染；载入历史与「显示更早」
都直接读 Grok 的 `~/.grok/sessions/<urlencoded-cwd>/<sessionId>/updates.jsonl`。
`SessionJournal`（`%LOCALAPPDATA%\Coax\session-journal`）与删除会话时的日志清理一并移除。

## 1. 读取层

新增 `desktop/Coax.Desktop/Services/GrokTranscriptLog.cs`：

- 会话目录解析复用 `GrokSessionDisk.FindSessionDirectory(sessionId, cwd)`（本文件新增；
  与 `FindSession` 同样的作用域优先 + 全量回退）。`cwd` 只是缩小范围，跨工作区仍能找到。
- `ReadTail` / `ReadBefore(offset)` 按 **24 MiB 字节窗口** 读，起点对齐到行首，最多 4000 行；
  文件只 seek 窗口，不整段读入。`TranscriptSlice.ParseAt(i)` 逐行解析
  `{"method":"session/update","params":{...}}` 并复用 `GrokUpdate.Parse`。
- 跳过 `usage_update`、`Unknown` 与非 `session/update` 行；游标是**绝对字节偏移**，
  向前翻页时 `ReadBefore(cursor)`，`StartOffset == 0` 表示到档案头。

## 2. 载入链路

- `SessionController.ReplayTranscriptAsync()`：按 8 ms 时间片把尾部窗口逐条交给
  `ISessionControllerHost.ApplyUpdate`，与 live 回放共用同一渲染路径；收尾
  `FlushStreamingRows` + `AssistantRow.FinalizeStreaming` + `EnforceRowBudget`。
- `CreateAsync` / `LoadAsync`：`GrokTranscriptLog.Open(...)` 命中即先重建会话流，
  随后 `session/load` 的重放行由 `runtime.SuppressReplay` 丢弃（`ApplyCore` 早退）。
  `ApplySessionReadyAsync` / `ApplyLoadCompletedAsync` 排空队列后清除抑制，正常流继续。
- 档案缺失（只有 `chat_history.jsonl` 的旧会话）时 `restored == 0`，保留原 agent 重放路径。

## 3. 「显示更早」

- `SessionRuntime` 删除 `Journal*`，改为 `Transcript` / `TranscriptCursor` /
  `HasTranscriptEarlier`；`ArchivedRemaining` 只算本进程裁剪档案。
- `HiddenEarlierCount` 口径不变（窗口起点 + 档案），`HasEarlier` 追加档案游标。
  档案翻完后按钮文案回到「显示更早的消息」，`LoadEarlierTip` 说明来源是 Grok 档案。
- `MainWindowViewModel.RevealTranscriptPage`：把游标前的一页在**临时运行时**里重放
  （复用 `Apply`，不占进程额度、不动当前集合），按行数找到第一行被保留的事件作为新游标，
  只把最近 ≤400 行搬到真实集合（负数 `Seq`、`ReserveRevealed` 抬高预算）。
  工具 / 思考行按「历史回放」收尾，不留在转圈态。

## 4. 取证（2026-12-08）

- `Coax.Spike transcript`：临时 Grok home 里造 112 条可解析更新，
  `TRANSCRIPT-TAIL-PARSE / TAIL-ORDER / PAGE-BACK / EARLIER-FLAG / RESET / NO-PHANTOM` 全通过。
  可选 `COAX_TRANSCRIPT_REAL=<sessionId>` 只读真实档案：
  - 12.9 MB / 1299 行：解析 1268 条更新 166 ms；
  - 201.9 MB：尾部窗口 24 MiB = 3360 行 / 3299 条，解析 609 ms，`start=186603215`；
  - 117.8 MB：4000 行 / 3570 条，解析 402 ms。
- mock 真实宿主 `run.ps1 -Dev -LoadSession 01a21c22-… -Shot …`（201.9 MB 会话）：
  - 首屏 `rows=400`，`archived=486`，`transcriptCursor=186603215`，横幅「显示更早的 400 条（共 486 条未显示）」；
  - 第 1 次翻页耗尽本进程档案：`rows=800 revealed=400`；
  - 第 2 次翻页读 Grok：`rows=1286 revealed=886 cursor=181613169`；
  - 第 3 次：`rows=1481 revealed=1081 cursor=161303785`；布局树样式快照均为「显示更早的消息」。
- mock 真实宿主新建会话 + `-AutoRun 你好`：exit 0、123 张 PNG、err 0 字节，
  `45-turn.probe rows=42 assistants=5 tools=24`，48 份样式快照无「共 N 条未显示」变体。

## 5. 已知限制

- 单页同步读盘 + 解析在 UI 线程完成：201.9 MB 会话一次翻页约 0.5 s（24 MiB 窗口），
  暂无后台预取。
- 翻页页首页面可能从一条消息的中间开始（按事件边界切），该消息在页首只显示后半段。
- 会话没有 `updates.jsonl` 时仍走 agent 重放；`chat_history.jsonl` 保真度低，未接入。
