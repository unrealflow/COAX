# 压缩卡 live 不显示修复与斜杠命令不注入（2027-01-01）

## 任务 A：`/compact` 后压缩卡不显示

### 根因

真实 Grok 会话里，live 压缩事件走 `_x.ai/session_notification`（Grok 协议文档标明该通知负责 diff review / retry state / auto-compact），
落盘到 `updates.jsonl` 时才记为 `_x.ai/session/update`（`compaction_checkpoint` + `auto_compact_completed`）。

`GrokSession` 收到 `_x.ai/session_notification` 后只解析外层通知、转发 `SessionNotification` 事件；
压缩事件不在 `session/update` 分支里，因此既没有进入 `Update` 事件，也没有进入 `PendingUpdateQueue` / `ApplyCore` / `ApplyCompaction`，
会话流只剩用户气泡与 `(本回合无文本输出)`。历史回放读取 `updates.jsonl` 时方法名是 `_x.ai/session/update`，能被 `GrokUpdate.Parse` 接手，所以回放正常。

### 修改

- `desktop/Coax.Acp/GrokUpdate.cs`
  - 新增 `ParseCompactionNotification(JsonObject parameters)`：识别 `compaction_checkpoint` / `auto_compact_completed`，
    复用 `Parse` 归一为 `GrokUpdate`，其它通知返回 `null`。
- `desktop/Coax.Acp/GrokSession.cs`
  - `_x.ai/session_notification` 分支在 foreign session 过滤后命中压缩事件时，写入 transcript、跟踪会话配置并触发既有 `Update` 事件，
    与磁盘 `_x.ai/session/update` 共用下游更新链路。
- `desktop/Coax.Desktop/Views/MainWindow.CompactionProbe.cs`
  - 样本解析支持自动发现当前工作区尾部回放窗口内带 checkpoint 文件的真实压缩会话（也支持 `COAX_PROBE_COMPACTION_SESSION` 覆盖）；
  - 注入样本前 `runtime.BeginLoad(sessionId)` 让隔离样本 id 通过会话路由；
  - 增加 `compact.assert.notification`，直接以 `_x.ai/session_notification` 负载调用 `ParseCompactionNotification`，断言卡片进入 `Rows` 与 `DisplayRows` 且摘要非空。

### 验收证据

- `pwsh -NoProfile -File scripts/agent/probe.ps1 shot compaction -NoBuild -Full -Dir artifacts\probe\compaction-fix`
  - `probe.json`：`total=8 passed=8 failed=0 elapsedMs=41153`
  - 样本：真实会话 `01a2d09a-dc60-7c22-a619-c244aca1a6e0`（`ok sample=01a2d09a-dc60-7c22-a619-c244aca1a6e0`），插入第二次压缩夹具后回放：
    - `compact.assert.inject pass rows=5 marker=CompactionCheckpoint completed=AutoCompactCompleted tokens=234879->27664`
    - `compact.assert.card-shape pass rows=5 cards=1 displayCards=1 pending=False meta='234.9k → 27.7k tokens · 41.2s' summaryLen=24381 ...`
    - `compact.assert.expand pass clicked=raised open=True scroll=True h=320 block=True blockH=5230`
    - `compact.assert.on-screen pass visible=True y=76 h=418`
    - `compact.assert.notification pass before=1 ... cards=2 pending=False summaryLen=24381 meta='198.8k → 19.9k tokens' inDisplay=True`
    - `compact.assert.replay pass applied=293 ... cards=2 ... firstLen=24381 secondLen=15 secondMeta='15k → 900 tokens · 1.0s' ... display=True`
  - 产物截图 / 样式 / 树：`artifacts\probe\compaction-fix\62-compaction.png`、`62-compaction.style.txt`（`Border.compactionRow [0,2 1116x418]`、`TextBlock.compactionTitle text="CONTEXT COMPACTED"`、`TextBlock.compactionMeta text="234.9k → 27.7k tokens · 41.2s"`、`ScrollViewer.compactionScroll [0,0 1069x320]`）、`62-compaction.tree.txt`。

## 任务 B：`/` 开头命令不注入身份提示

### 修改

- `desktop/Coax.Desktop/ViewModels/MainWindowViewModel.MasterWorker.cs`
  - 新增 `IsSlashCommandText(string)`：`TrimStart()` 后以 `/` 开头即为斜杠命令。
- `desktop/Coax.Desktop/ViewModels/MainWindowViewModel.Send.cs`
  - `revisionEligible` 为真且不是斜杠命令时才调用 `ApplyMasterWorkerInjection`；因此：
    - Master / Worker 的身份注入都不生效，文本原样发往 agent；
    - 不调用 `TryMarkFirstPromptInjected` / `UpdateMasterContextCount`，不消耗首次注入状态、不改写 Master 的 dev* 数量基线；
    - 宿主内部注入通知 `revisionEligible=false` 走原有分支不变。

### 探针与隔离

- `desktop/Coax.Desktop/Views/MainWindow.MasterWorkerProbe.cs`
  - 新增 Worker 首条斜杠命令断言 `MW6/worker-slash-first-no-inject`，随后普通消息仍正常注入并完成通知；
  - 新增 Master 斜杠命令不改基线断言 `MW6aa/master-slash-keeps-count`；
  - 新增重启后新 Master 首条斜杠命令断言 `MW12e/slash-first-no-inject` 与后续普通消息注入断言 `MW12e/new-master-first-inject`；
  - 等待飞书通知体改为按目标内容轮询，兼容新增的 slash 完成通知。
- 并发隔离：`master-worker` 探针临时工作区前缀改为 `coax-mwp-<8hex>`，`scripts/agent/probe.ps1` 收尾只删除本轮报告记录的自己的临时工作区，避免多个工作树并行跑探针时旧脚本按 `coax-mw-<8hex>` 全局清理误删正在使用的 `.wci/master-worker.json`。

### 验收证据

- `pwsh -NoProfile -File scripts/agent/probe.ps1 build -Force`：影子探针产物构建 0 警告 0 错误。
- 后台运行 `scripts/agent/probe.ps1 shot master-worker -NoBuild -Full -Dir artifacts\probe\mw-fix`：
  - `probe.json`：`total=36 passed=36 failed=0 elapsedMs=95711`
  - `MW6/worker-slash-first-no-inject pass ... users=1 userEq=True agentEq=True first=False`
  - `MW6aa/master-slash-keeps-count pass count=2 ... ctxAfterSlash=1 ... ctxAfterReinject=2 ...`
  - `MW12e/slash-first-no-inject pass ... agent='  /compact [mock-stop:end_turn]' lastUserEq=True firstInjected=False ctx=1->1`
  - `MW12e/new-master-first-inject pass count=1 ... last='你作为Master管理.wci/worktrees下共1个工作区...'`
  - 既有断言全部 `ok=True`，`MW90/restore` 通过（临时工作区已删除）。
- 探针工作环境为 `%TEMP%\coax-mwp-662faefc`，真实 `.wci/master-worker.json` 无本轮探针 mock ID；探针于 23:02:19 启动，真实配置 23:01:28 的写入发生在探针之前。

## 构建

- `pwsh -NoProfile -File build.ps1 -Dev -Fast`：Release `Coax.Desktop` 及配套项目 0 警告 0 错误，`ELAPSED 18.8s`。

## 未验证项

- 未在本轮用真实 Grok CLI 重新发一次 `/compact` 做端到端实机复现（避免消耗额度）；live 通道由真实事件字段构造的通知帧断言与真实会话样本回放覆盖。
- 未对展开后的压缩卡在真实窗口做人工目视确认，展开/可见性由探针事件触发与布局树/样式/截图产物断言覆盖。
