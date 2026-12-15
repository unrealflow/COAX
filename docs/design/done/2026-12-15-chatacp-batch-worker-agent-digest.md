# Worker 面板附图 + cron 交给 agent + 压缩记忆合并（2026-12-15）

> 状态：已完成（代码 + 29 例单测 + 探针 58-context-window.probe.txt；面板附图只有静态取证，未做真机粘贴验收）。

本篇收纳同一轮 ChatACP 对齐里三件互相独立的事，都是「最后几次版本更新里有、COAX 没有」的部分。
参照锚点：ChatACP d91a12a（workers 粘贴发图 / agentFinalText）、54a7c14（runAgent / agentPrompt）、
compactionDigest.ts（压缩日志 → store.md）。

## 1. Worker 面板附图（d91a12a）

### 之前

只有主输入卡能附图：WorkerPool.SendAsync(workerId, prompt) 与底层 PromptAsync(sessionId, text) 只收文本，
worker 响应卡的输入框连粘贴通道都没有（Ctrl+V 只拦 ComposerInput）。

### 现在

| 层 | 落点 | 做了什么 |
|---|---|---|
| 服务 | Services/WorkerPool.cs | 新增 WorkerPanelInput(Text, Images)；SendAsync(..., IReadOnlyList<WorkerMessageImage>? images)；SendTurnAsync 把文本 + 每张图拼成 ACP content blocks（一个 text 块 + N 个 image 块）；回显只留 MimeType + dataUrl（全量 base64 只进 prompt，否则每条 snapshot / SSE 都会复制几倍） |
| 服务 | 同上 | 面板细调排队从 List<string> 改为 List<WorkerPanelInput>：排队期间粘的图跟着排队，不会在接续回合丢掉 |
| VM | MainWindowViewModel.Overlays.cs | WorkerPendingImages（只属于这张卡）、AttachWorkerImageCommand / AddWorkerImage(s) / RemoveWorkerImageCommand、WorkerImagePayload()；SendWorkerAsync 允许纯图片消息；切 worker 时清空（A 的图不会发给 B）；ToTranscriptRow 把记录里的图映射成 UserRow 的缩略图 |
| VM | ComposerViewModel | BuildImageAttachment(path) 抽出读盘 / 缩图 / 上限逻辑（worker 面板复用同一套 10 MB / 8 张 / 缩图规则，只是目标队列不同） |
| View | Views/MainWindow.axaml | worker 工具条加附件键（26×26，与主输入卡同形）、输入框上方加缩略图 chip 行（可单张移除）；Views/MainWindow.LayoutPersistence.cs 的 Ctrl+V 按焦点落到哪张卡分流：worker 卡里图片走附件队列，其余仍按 @路径 引用插入 |

### 口径

- 图片不回显全量字节：WorkerMessageImage.Data 只在发送时构造一次，记录里存 DataUrl（若有）；缩略图由 ImageAttachment.BeginLoadThumb() 后台解码（主输入卡的 ForEcho() 是同一口径）。
- 上限与主输入卡一致：8 张 / 单张 10 MB / 发送前缩图；超过就记一条 attach 日志而不是抛错。
- 纯图片消息合法：CanSendWorker 改为「有文本或有图」，与 ChatACP 的面板发送键同一判定。

## 2. cron：脚本跑完后交给 agent（54a7c14）

### 语义

脚本 / 任务先跑、日志落盘，然后把日志路径（绝不含正文）交给 agent 分析，agent 的最终回答才是推给飞书的卡片正文。
runAgent=false 时行为不变。

### 落点

| 层 | 落点 | 做了什么 |
|---|---|---|
| 模型 | Services/AutomationService.cs | CronJob 扩 RunAgent / AgentPrompt / AgentTimeoutMs；ReadDiskJobsLocked / PersistLocked 双向读写（只在非默认时落盘，旧文件的键形状不变）；UpsertJob 参数追加 |
| 服务 | Services/CronAgentChannel.cs | CronAgentRequest / CronAgentResult / CronAgentPrompt.Compose（{logPath} 替换，替换后仍不含路径就补一行 Log file path: …）/ ResolveTimeout / ShouldRun；默认超时 180,000 ms（与 ChatACP DEFAULT_AGENT_TIMEOUT_MS 同值） |
| 服务 | AutomationService.RunAgentSegmentAsync | 空模板 → skipped: runAgent=true 但 agentPrompt 为空；通道未注入 → skipped: agent 通道未就绪；超时 → skipped: agent timeout (Ns)；失败 → skipped: 原因；成功 → taskOk ? passed : failed + agent 正文 |
| VM | MainWindowViewModel.CronAgent.cs | WireCronAgent(state) 注入 RunAgentPrompt：回到 UI 线程 → 取本工作区会话（没有就地起一个）→ 忙则 skipped: session busy → 跑宿主回合（标签 cron:<jobId>）→ 取「回答段」 |
| 面板 | AutomationPageViewModel + Views/AutomationPageView.axaml | 抽屉新增「脚本跑完后交给 agent 分析日志」开关、agent 提示词（多行，示例里带 {logPath}）、超时（分钟，留空 = 3）；保存时校验「开了就必须填提示词」「超时必须是正数」 |

### 与 ChatACP 的刻意差异

ChatACP runAgent=false 时完全忽略 channels（脚本结果从不外推）。COAX 的既有作业都只填了 channels
没有 runAgent，照搬会让这些推送静默消失；因此 runAgent=false 保留原来的「脚本结果卡片」语义（行为超集）。
这一点在 CronAgentChannel.cs 的类型注释里写进了契约。

## 3. 回答段：agentFinalText（d91a12a）

自动化投递与飞书卡片此前拿的是整回合助手文本：回合里常有「打算做什么 → 调工具 → 解释结果」的多段正文，
整段发出去会把过程叙述当结论。

Services/TurnAnswerSegment.cs 给出纯函数口径：从行尾往前找最后一段 AssistantRow——

- 尾部是工具 / 计划 / 压缩 / 思考行时跳过它们继续找（以工具收尾也能取到上一段结论）；
- 碰到上一轮的 UserRow 就停止（不把上一轮的回答当本轮结论）；
- 同一段的连续正文行用空行合并；
- 行里找不到正文（宿主隐藏回合）才回落到调用方给的整回合文本。

OnPrimaryTurnCompleted 改用这个口径，UserTurnRecord.AgentText 仍是整回合（编排细调要全过程）。

## 4. 压缩记忆合并进 store.md（compactionDigest.ts）

### 之前

COAX 只追加 .vscode/.wci/memory/compactions.md，从不合并——日志会无限增长，agent 下次读不到一份成型的记忆文档。

### 现在

Services/CompactionDigest.cs：日志超过 10 条时，把日志与既有 store.md 一起交给 wci.llm，模型返回完整文档替换
store.md，随后按已消费的字节截断日志（是截断不是重写：模型跑的时候新追加的条目会留下）。

| 常量 | 值 | 理由 |
|---|---|---|
| TriggerEntries | 10 | 太频繁只会烧 token |
| StoreTargetChars / StoreMaxChars | 40k / 80k | 1 字符按 1 token 算（中文摘要最坏情况）；硬上限以上再压一轮，仍超则放弃本次 |
| DefaultTimeoutMs | 30 min | 整篇文档重写可能跑几分钟 |
| LockStaleMs / LockWaitMs | 45 min / 2 s | 锁必须比一轮超时更长；抢不到锁说明别的窗口在合并，本轮跳过 |
| FailureBackoffMs | 10 min | 别让每次压缩都重试一个跑不通的合并 |

失败（HTTP 错 / 空文档 / 成品仍超硬上限 / 输入预算已满且压不动）时两个文件都不动，下一轮压缩后再试。
超长历史 store.md（≥80k）在进入提示词前先压一轮；输入预算按 contextTokens − (80k + 8k) − 2k 预留输出空间，
更大的日志分多批顺序合并（CompactionLogFormat.Batch）。

触发点：MainWindowViewModel.Session.cs 的 FillCompactionSummaryAsync 写完日志后 _ = RunCompactionDigestAsync(cwd)
（纯旁路，失败只记 compaction 日志，不影响压缩卡）。

## 5. 证据

| 测试 | 例数 | 覆盖 |
|---|---|---|
| WorkerImagePayloadTests | 7 | content blocks 形状（文本 + N 图 / 纯图不发空文本块）/ dataUrl 回落 / 无字节跳过 / MIME 兜底 / 回显丢弃全量 base64 |
| TurnAnswerSegmentTests | 6 | 最后一段正文 / 工具收尾回退 / 连续段合并 / 不跨上轮 / 空行兜底 / 思考行不算回答 |
| CronAgentPromptTests | 6 | {logPath} 替换（大小写不敏感）/ 缺路径补提示行 / 空路径 / 超时归一 / ShouldRun |
| CompactionLogFormatTests | 5 | 条目切分丢文件头 / 空日志 / 切批容量 / 单条超容量仍成批 / 预算口径 |
| CompactionDigestRunnerTests | 5 | 端到端（本地 HttpListener 桩）：写 store.md + 清空已消费日志 / LLM 失败两文件不动 / 条数不够不打模型 / 未配置跳过 / 合并期间追加的尾巴保留 |

全量：`dotnet test` 398 例（原 369 + 29）全绿；`dotnet build` 0 error；
标准 `-Shot` 回归 120 PNG / `err.txt` 0 字节（`32-diagram-math`、`35-validation` 两条为既有环境相关红）。

## 6. 未做 / 明确不做

- cron 配置搬到 .vscode/chatacp-cron.jsonc（ChatACP 6e0764b 的 JSONC 保注释改写 + SecretStorage 键名）：
  COAX 没有 SecretStorage，channels 一直从 agents.json 读；改文件位置会让既有 ~/.chatacp/cron.json 作业静默失效。
  「按任务启停」本身已经有了（自动化页每行开关 + 面板 ToggleJob），缺的只是文件格式，收益低于迁移风险，本轮不做。
- 面板附图的真机粘贴验收：本轮只做到「静态取证 + 单测级路径」，真实 Ctrl+V 位图 → worker 回合需要人工或
  低层输入脚本走一遍（验收口径同 §1 的三条规则）。
