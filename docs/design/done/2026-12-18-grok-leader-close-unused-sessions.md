# Grok Leader 未使用会话关闭（COAX 设计）

日期：2026-12-18 · 状态：已完成（2026-12-18 归档）· 适用：COAX 桌面端与 `ChatACP.WorkerServer.Core` 的 grok leader 通道

> 配套文档：`D:\SDK\ChatACP\docs\design\2026-12-18-grok-leader-close-unused-sessions.md`（ChatACP 侧同题设计）。
> 两个宿主共用 `~/.chatacp/grok-leader/sessions/*.json` 归属声明与同一台 `grok agent leader`，判定规则保持一致。

## 0. 结论

1. **原则**：当 COAX 确认「不再使用」某个 leader 会话时（关闭页签、重启、回收、失败回滚、退出等），在断开连接之前主动向 leader 发 `session/close`，让 leader 卸载 resident actor 并回收会话级子进程（含 MCP 子进程，如 `DeepSeek Harness.exe --profile cua-mcp`）。磁盘历史保留，之后仍可按 `session/load` 从磁盘恢复。
2. **语义裁定（新会话）**：COAX 的「新会话」（Ctrl+N / `NewSessionInContextAsync`）会在同一工作区新建页签并保留旧页签，旧会话仍被页签引用，因此**不关闭**；只有旧运行时被移出会话列表（关闭页签、重启替换、回收、退出）时才关闭。若将来产品要求 Ctrl+N 同时关闭旧页签，再另行变更。
3. **覆盖事件**：关闭会话页签（含 Superagent `session.close` 与 `CloseReloadedTabsAsync`）、重启 agent（Ctrl+R / `RestartAsync` / `RestartLiveAgent`）、空闲与额度回收（`ReclaimAsync`）、启动失败清理、删除会话、关窗退出（`OnClosing` → `ShutdownWorkspaceAsync`）。
4. **不关闭**：被接管（`ReleaseAfterTakeoverAsync` / `DetachLeaderAsync`）、非属主只订阅状态、新会话仍保留的旧页签、Super 表面新会话（MAF 会话，不占 leader）、`ReloadAgents`（只重读预设）。
5. **多窗口与跨宿主安全**：以 claim 文件为唯一判据；仅当「本窗口是属主且无其它活窗口 takeover」或「属主已死 / 已 released」才关闭；他窗口活属主一律跳过。
6. **时限与幂等**：单次 close 1500 ms；关窗收尾对会话关闭阶段设总预算（≤ 2.5 s，并行关闭）；超时/失败继续 release 与 stop/dispose，不阻塞关窗。`notResident` / `superseded` 视为已达成。
7. **不改**：stdio / AcpHost 进程路径由停进程收尾；Super agent（MAF）会话不变；不新增配置项或 UI 开关。

## 1. 需求与验收

用户原话：「关闭会话、新会话、Reload、退出等一系列不再用到旧会话时，让 grok leader 关闭会话」。

| 需求 | 可判定的验收方式 |
|---|---|
| 关闭会话页签后 leader 关闭该会话 | 页签 × 关闭后，leader IPC `_x.ai/sessions/list` 中该 sessionId 不在 `resident: true`；对应 MCP 子进程退出 |
| 重启 agent / 重载页签后旧会话被关闭 | Ctrl+R / `RestartAsync` 后旧 sessionId 不在 resident，新 sessionId 在 resident |
| 空闲/额度回收后旧会话被关闭，再激活仍可用 | `ReclaimAsync` 后会话不在 resident；点击页签 `session/load` 从磁盘恢复成功并继续发消息 |
| 退出后本窗口全部 leader 会话被关闭 | 关闭 COAX 窗口后，本窗口（含后台驻留工作区）驱动过的 scope 内会话均不在 resident；`grok.exe agent leader` pid 不变 |
| 不误关其它窗口/宿主的会话 | ChatACP 或另一 COAX 窗口驱动的会话保持 resident；被接管的会话在本窗口脱离时不关闭 |
| 关闭后历史仍可恢复 | 从历史重新打开刚关闭的会话：回放成功、新回合正常；会话文件仍在磁盘 |
| 退出不被拖慢 | 关窗耗时增量 ≤ 1 s；close 超时不会卡住关窗 |
| 启动失败清理不留孤儿 | 新建/载入失败（如 daemon 侧异常）后，本次新建的会话不在 resident；`session/load` 失败不得关闭原有会话 |

## 2. 现状核对（2026-12-18 证据）

### 2.1 `session/close` 语义（grok-build 上游）

- `crates/codegen/xai-grok-shell/src/agent/handlers/session.rs`：`"x.ai/session/close" => handle_session_close`；`mvp_agent/session_setup.rs` 同时处理 ACP 入口 `session/close`（结果 meta `x.ai/closeOutcome`）。返回 `{ success, outcome }`，`outcome ∈ { closed, notResident, superseded }`。
- `mvp_agent/session_lifecycle.rs` `close_active_session`：等 load 收敛 → 持久化 resume 状态 → `hard_stop_resident`（Cancel 子 agent、杀后台任务、Shutdown）→ `remove_session_terminal` → `take_session` 调 `scope.kill_all()` 回收子进程。`remove_session` 注释：会话仍是磁盘可恢复（`it stays resumable on disk`）。
- 2026-12-18 现场：ChatACP 清理 8 个孤儿会话全部 `outcome: "closed"`，roster residentCount 12 → 4，leader pid 113624 未受影响。

### 2.2 COAX 现有代码路径

| 事件 | 代码位置 | 现状 | 缺口 |
|---|---|---|---|
| 关闭会话页签 | `desktop/Coax.Desktop/ViewModels/MainWindowViewModel.Agent.cs` `CloseSessionTabAsync()`（约 1366） | `ReleaseLeaderSession` → `StopAsync` → `DisposeAsync` | 全程不发 `session/close`，leader 上保持 resident |
| Superagent `session.close` | `MainWindowViewModel.SuperagentCommands.cs`（约 61）→ `CloseSessionTabAsync` | 同上 | 同上 |
| 重载页签清理（取证/内存重放） | `MainWindowViewModel.Agent.cs` `CloseReloadedTabsAsync()`（约 684）→ `CloseSessionTabAsync` | 同上 | 同上 |
| 重启 agent（Ctrl+R / 重启按钮 / 切换预设） | `MainWindowViewModel.Agent.cs` `RestartAsync()`（约 1725）：移除旧 runtime、`ReleaseLeaderSession`、Stop/Dispose，随后 `CreateSessionAsync(null)` | 旧会话不 close，新会话另起 | 旧会话泄漏 |
| 空闲/额度回收（E1） | `MainWindowViewModel.Agent.cs` `ReclaimAsync()`（约 834） | 标记 `Reclaimed=true`、`ReleaseLeaderSession`、Stop/Dispose；保留页签 | 被回收会话仍 resident |
| 恢复替换（rehydrate） | `MainWindowViewModel.Agent.cs` `RetireReplacedRuntimeAsync()`（约 743）；`SessionController.CreateAsync(replacing:)` | 旧 runtime 在 `ReclaimAsync` 已断连；恢复成功后 Stop/Dispose 旧项 | 同一 sessionId 新连接在使用；此处不得关闭 |
| 接管脱离 | `MainWindowViewModel.Agent.cs` `ReleaseAfterTakeoverAsync()`（约 1068）→ `GrokSession.DetachLeaderAsync()`（`GrokSession.cs` 约 1002） | 只 `StopAsync` 断管，保留远端会话 | 正确，不关 |
| 退出（关窗） | `desktop/Coax.Desktop/Views/MainWindow.Lifecycle.cs` `OnClosing()`（约 90）→ `WorkspaceHost.ShutdownAllAsync` → `MainWindowViewModel.Inspector.cs` `ShutdownWorkspaceAsync()`（约 676）→ `StopSessionAsync()`（约 711） | `ReleaseLeaderSession` → `CancelAsync` → `StopAsync` → `DisposeAsync` | 所有驻留工作区的会话均不 close，退出后全部留在 leader |
| 删除会话 | `MainWindowViewModel.History.cs` `ConfirmDeleteSession()`（约 640）→ `GrokSessionDisk.DeleteSession`；`SuperagentCommands.cs` `SessionDeleteAsync`（约 120）拒绝已打开会话 | 只删磁盘；对无主常驻会话无处理 | 常驻会话未关闭；应关闭后再删 |
| 启动失败清理 | `desktop/Coax.Desktop/ViewModels/SessionController.cs` `CreateAsync` catch（约 291）、`RetireReplacedRuntimeAsync` | Stop/Dispose，不 close | 已新建的会话可能已经 resident |
| `GrokSession.StopAsync/DisposeAsync` | `desktop/Coax.Acp/GrokSession.cs`（约 1576 / 1587） | `_intentionalStop=true` → `CancelAsync` → `_client.StopAsync` → duplex 只 `CloseAsync`（关管道） | `GrokProtocol.SessionClose` 常量已存在于 `GrokProtocol.cs`，但从未发送 |
| `AcpClient.StopAsync`（leader 分支） | `server/ChatACP.WorkerServer.Core/Acp/AcpClient.cs`（约 567-578） | duplex 分支只 `duplex.CloseAsync()` + `HandleProcessExit` | 需要先发 `session/close`，或由上层 `GrokSession` 发 |
| 新会话（Ctrl+N） | `MainWindowViewModel.Superagent.cs` `NewSessionInContextAsync`（约 302）→ `CreateSessionAsync(null)` → `RegisterRuntime` 追加新页签 | 旧页签保留，旧会话仍在用 | 不关闭（见 §0 第 2 条） |
| Super 表面新会话 | `MainWindowViewModel.Superagent.cs` `StartSuperagentConversationAsync`（约 310） | MAF `ChatClientAgent` 会话，不占 grok leader | 不涉及 |
| `ReloadAgents` | `MainWindowViewModel.Settings.cs`（约 244） | 只重读 agents.json 预设 | 不涉及会话 |
| `RestartLiveAgent` | `MainWindowViewModel.Settings.cs`（约 639） | 调 `RestartAsync(null)` | 由 `RestartAsync` 覆盖 |

现场证据：清理前 roster 12 resident 中 4 个 cwd 为 `D:\SDK\COAX`；当时 COAX 有 4 个 `Coax.Desktop` 进程，但这 4 个会话的 claim 中无一属主为 `Coax.Desktop`（1 个属主为 ChatACP 的 VS Code 扩展宿主，3 个无 claim 文件，反映旧版本/断连后未清理的历史残留）。清理后这 4 个 COAX 目录会话已全部关闭。

## 3. 目标行为矩阵

| 事件 | 入口 | 判定 | 动作（顺序） |
|---|---|---|---|
| 关闭会话页签（× / 菜单关闭） | `CloseSessionTabAsync` | 会话在 leader，且 `CanClose`（本窗口属主、无外来活 takeover） | `CloseSessionAsync`（1500 ms）→ `ReleaseLeaderSession` → `StopAsync` → `DisposeAsync` → 现有清理 |
| Superagent `session.close` | `SuperagentCommandHost.SessionCloseAsync` | 同上（走 `CloseSessionTabAsync`） | 同上 |
| 重载页签（`CloseReloadedTabsAsync`） | 走 `CloseSessionTabAsync` | 同上 | 同上 |
| 重启 agent（Ctrl+R / 菜单） | `RestartAsync` | 旧 runtime 被移出列表；属主本窗口 | close 旧 → `ReleaseLeaderSession` → `Stop/Dispose` → `CreateSessionAsync(null)` |
| 空闲/额度回收 | `ReclaimAsync` | 受害者会话在 leader，属主本窗口 | close → `ReleaseLeaderSession` → `Stop/Dispose`；保留页签与 `Reclaimed=true` |
| 恢复（rehydrate） | `RehydrateSessionAsync` → `CreateAsync(replacing:)` → `RetireReplacedRuntimeAsync` | 旧连接已在回收时关闭；新连接加载同一 sessionId | `RetireReplacedRuntimeAsync` **不 close**（同一会话正在新连接中使用） |
| 启动失败回滚 | `CreateAsync` catch / `DetachFailedRuntimeAsync` | 本次尝试新建的会话（`loadSessionId == null`）已成功 `session/new` | 只 close 本次新建的 sessionId；`session/load` 失败不得关闭目标 sessionId |
| 关窗退出 | `OnClosing` → `ShutdownAllAsync` → `ShutdownWorkspaceAsync` → `StopSessionAsync` | 每个驻留工作区的活动会话；`CanClose` 为真 | close（并行，总预算 2.5 s）→ `ReleaseLeaderSession` → `CancelAsync` → `StopAsync` → `DisposeAsync` |
| 被接管 / 接管失败 | `ReleaseAfterTakeoverAsync` → `DetachLeaderAsync`；`OnLeaderClaimChanged` | 另一活窗口在使用 | **不 close**；只断连、释放 claim |
| 新会话（Ctrl+N） | `NewSessionInContextAsync` / `CreateSessionAsync(null)` | 旧页签仍存在，旧会话仍在使用 | **不 close**（除非旧页签同时被移除，按关闭页签规则处理） |
| 删除历史会话 | `ConfirmDeleteSession` / `SessionDeleteAsync` | 打开中的会话：本窗口属主先按页签关闭流程；他窗口活属主拒绝；无主常驻：临时控制连接 close | close → 删除磁盘目录；失败给出原因 |
| `ReloadAgents` | 设置页重读预设 | 不涉及会话 | 不 close |
| 崩溃 / 强杀 | 无法执行 | — | 无法 close；留待 §5.6 兜底（P2） |

## 4. 多窗口与跨宿主安全规则

### 4.1 claim 文件判据

路径：`~/.chatacp/grok-leader/sessions/<sha1(normalize(cwd) + "\0" + sessionId)>.json`（`desktop/Coax.Desktop/Services/LeaderSessionClaim.cs`，与 ChatACP 同格式同目录）。

新增 `LeaderSessionClaimStore.CanClose(string sessionId, string cwd)`：

```csharp
claim = Read(sessionId, cwd)
if (claim is null) return false;                        // 无 claim 只能走严格孤儿流程
if (claim.Takeover is { } t && t.ByWindowId != WindowId && IsPidAlive(t.ByPid))
    return false;                                        // 外来活窗口正在接管：让出
if (claim.Owner is null) return true;
if (claim.Owner.WindowId == WindowId) return true;       // 本窗口属主
if (claim.ReleasedAt is not null) return true;
if (!IsPidAlive(claim.Owner.Pid)) return true;           // 属主已死
return false;                                            // 其它活窗口持有
```

- 当前运行时由本窗口创建/`session/load` 且已 `ClaimLeaderSession` 的会话，若 `claim == null`（极端竞态），按本窗口持有允许关闭。
- 另一窗口属主存活或接管中：一律不关，仅按现有逻辑释放自己的 claim / 断连。
- 关闭顺序：先 `session/close`（带超时），再 `ReleaseLeaderSession`，再停止连接。close 失败或超时仍继续释放与停止。
- 被接管路径（`DetachLeaderAsync`）永远不调用 close。

### 4.2 跨宿主

ChatACP 驱动且存活的会话（claim 属主是 Code 扩展宿主进程）在 COAX 退出/回收时不被关闭；判断只看 claim 和 pid 存活，不看工作目录。

## 5. 实现设计

### 5.1 `GrokSession.CloseSessionAsync`

在 `desktop/Coax.Acp/GrokSession.cs` 新增：

```csharp
/// <summary>向 leader 发送 session/close；仅 leader 通道有效，从不抛出，返回 outcome 字符串。</summary>
public async Task<string> CloseSessionAsync(int timeoutMs = 1500)
```

- 前置：`_client is not null` 且 `!string.IsNullOrEmpty(SessionId)`；`LeaderAttached || LeaderAddress is not null`（stdio 会话由停进程结束，不发 close）。若处于 leader 重连退避（`_leaderLost` / 无存活连接）→ 返回 `skipped`（无法到达 leader）。
- 发送：`_client.RequestAsync(GrokProtocol.SessionClose, new JsonObject { ["sessionId"] = SessionId }, timeoutMs)`（`GrokProtocol.SessionClose` 常量已存在，`desktop/Coax.Acp/GrokProtocol.cs`）。
- 解析：`result` 中读取 `outcome`（缺失时回退 `result._meta["x.ai/closeOutcome"]`）；`success == false` 记 `error`；`notResident` / `superseded` 记 info 并视为完成。
- 日志：`[leader-close] sid=<id> outcome=<...> ms=<n> reason=<...>`，失败只 `Emit` 不抛异常。
- 不改 `StopAsync()` 的既有语义（供非关闭路径如失败回滚复用）；close 由调用方在 stop 之前显式调用。

### 5.2 编排 helper（视图模型层）

在 `MainWindowViewModel.Agent.cs` 新增：

```csharp
/// <summary>本窗口不再使用该会话时，让 leader 关闭它；幂等，有超时，从不抛异常。</summary>
private async Task<bool> CloseLeaderSessionIfOwnedAsync(SessionRuntime runtime, string reason)
```

- `sid = runtime.SessionId`（空或 `LeaderAddress is null` → false）。
- claim 判定：`store = runtime.LeaderClaims ?? _state.LeaderClaims`；若 `store` 存在且 `sid` 非空，`CanClose(sid, cwd)` 为假 → 记日志并返回 false；`runtime.LeaderClosed` 为真 → 直接 true。
- 调 `runtime.Session!.CloseSessionAsync(1500)`，随后置 `runtime.LeaderClosed = true`。
- 统一日志与 `StartTrace.Mark($"leader.close reason={reason} sid={sid} outcome={outcome}")`。

### 5.3 调用点改动

| 位置 | 改动 |
|---|---|
| `CloseSessionTabAsync`（`Agent.cs` 约 1366） | 在 `ReleaseLeaderSession(runtime)` 之前 `await CloseLeaderSessionIfOwnedAsync(runtime, "closeTab")`；随后现有 Stop/Dispose 不变 |
| `RestartAsync`（`Agent.cs` 约 1725） | 在移除旧 runtime 后、`ReleaseLeaderSession(old)` 之前 close 旧会话（`reason="restart"`） |
| `ReclaimAsync`（`Agent.cs` 约 834） | 在 `ReleaseLeaderSession(victim)` 之前 close（`reason="reclaim"`）；随后保持 `Reclaimed=true`，激活走 `RehydrateSessionAsync` → `session/load` 从磁盘恢复 |
| `StopSessionAsync`（`Inspector.cs` 约 711） | 在 `ReleaseLeaderSession` 之前 close（`reason="exit"`）；多会话并行，由 `ShutdownWorkspaceAsync` 统一 `Task.WhenAll`，单会话 1500 ms 上限控制总时长 |
| `RetireReplacedRuntimeAsync`（`Agent.cs` 约 743） | **不 close**（注释说明同一 sessionId 新连接已加载） |
| `ReleaseAfterTakeoverAsync` / `DetachLeaderAsync` | **不改**，不 close |
| `SessionController.CreateAsync` catch（约 291） | 区分失败类型：仅当 `loadSessionId is null` 且 `runtime.SessionId` 非空（已 `session/new` 成功）时 close 本次新建会话；`loadSessionId` 非空失败不 close 目标 |
| `ConfirmDeleteSession`（`History.cs` 约 640） | 若该 session 在本窗口打开：先走页签关闭（含 close）；若在别窗口运行（有活属主且非本窗口）→ 提示拒绝；若为无主常驻 → 经 §5.4 控制连接 close 后再删磁盘目录 |
| `SessionDeleteAsync`（Superagent，约 120） | 保持拒绝已打开会话；对无主常驻会话同样先 close 再删 |
| `NewSessionInContextAsync` / `CreateSessionAsync(null)` | **不改**（旧页签保留，见 §0） |
| `ReloadAgents` | **不改** |
| `GrokSession.cs` | 新增 `CloseSessionAsync`；`StopAsync` / `DisposeAsync` 不改 |
| `LeaderSessionClaim.cs` | 新增 `CanClose` / `HasForeignLiveTakeover` + 单测 |

### 5.4 无主常驻会话的关闭通道（删除 / 可选清扫）

COAX 在没有活跃会话时没有现成 leader 连接，需要一个临时控制连接：

```csharp
public static class GrokLeaderControl
{
    /// <summary>发现 leader 端点 → register → initialize → x.ai/session/close → disconnect。</summary>
    public static async Task<string> CloseRemoteAsync(string sessionId, int timeoutMs = 1500, CancellationToken ct = default);
}
```

- 端点发现与接入复用 `Coax.Acp.Leader.GrokLeaderEndpoint` / `GrokLeaderDiscovery` 与 `GrokLeaderClient.ConnectAsync`（与 `GrokSession` 启动路径同一套候选：显式 `leaderPipe` / `leaderSocket` → 自动发现 → 环境变量）。
- 握手复用 `GrokSession.BuildInitializeParams()` 同构参数；发送 `session/close { sessionId }`。
- 只用于「删除非打开的无主常驻会话」与 P2 清扫；正常运行时仍走会话自己的连接。

### 5.5 时间预算与顺序

- 单次 close 1500 ms；`CloseSessionAsync` 内部超时返回 `timeout`，不计入异常。
- 关窗：`ShutdownAllAsync` 并行停各工作区；每个会话先 close（1500 ms 上限），随后现有 `CancelAsync` + `StopAsync` + `DisposeAsync`；`OnClosing` 既有异步收尾路径不变。
- `CloseSessionTabAsync` / `ReclaimAsync` / `RestartAsync` 在 UI 线程外的既有 `ConfigureAwait(false)` 上下文执行；close 不持 UI 锁。
- 幂等：`SessionRuntime.LeaderClosed` 标记避免「页签关闭 + 关窗竞态」重复发送；重复 close 的 `notResident` 无害。

### 5.6 崩溃孤儿的兜底清理（P2，建议随后做）

- 新增命令/设置入口（或 Superagent 命令）触发清扫：读取 leader `x.ai/sessions/list` 的 `resident: true`，对每个会话按 claim 文件判定：只关闭「claim 文件存在且（`releasedAt != null` 或属主 pid 已死）且无外来活 takeover」的会话；无 claim 文件的历史遗留会话不自动关闭，只列出提示。
- 清扫复用 §5.4 的 `GrokLeaderControl`；结果 `AddLog` + toast 展示数量。
- 不在启动时自动执行（避免影响其它宿主正在冷启动的会话）；作为手动入口 + 后续可配置定时。

## 6. 兼容与回退

- stdio / AcpHost 模式：`LeaderAddress == null`，不调用 close，由停进程结束。
- 旧版 grok 不支持 `session/close`：记日志继续停连接；残留 resident 属旧版本限制。
- Super agent（MAF）会话、`ReloadAgents`、`NewSessionInContextAsync` 旧页签：行为不变。
- 新增配置：无。若需临时关闭该行为，可将 `CloseLeaderSessionIfOwnedAsync` 短路返回 false。

## 7. 测试

### 7.1 单元测试（`Coax.Desktop.Tests` / `Coax.Spike`）

- `LeaderSessionClaimStore.CanClose`：无 claim / 本窗口属主 / 他窗口活属主 / 他窗口死属主 / 已 released / 外来活 takeover / 外来死 takeover / 本窗口 takeover。
- `GrokSession.CloseSessionAsync`（mock / 线缆桩）：请求方法为 `session/close`、参数含 `sessionId`；解析 `closed` / `notResident` / `superseded` / 错误 / 超时；非 leader 返回 `skipped`；失败不抛。
- 视图模型/Spike 场景（mock session）：
  - `CloseSessionTabAsync` 在 `ReleaseLeaderSession`/`StopAsync` 之前调用 close，且 `CanClose=false` 时不调用；
  - `ReclaimAsync` 调用 close；`RetireReplacedRuntimeAsync` 不调用；
  - `RestartAsync` 旧会话 close，新会话创建；
  - `StopSessionAsync` 对多个会话并发 close，超时不阻塞；
  - `ReleaseAfterTakeoverAsync` 不调用 close；
  - `NewSessionInContextAsync` 保留旧页签时不调用 close；
  - `CreateAsync` 失败回滚：`loadSessionId == null` 且已拿到 sessionId → close；`loadSessionId` 非空失败 → 不 close；
  - 删除：打开中先关闭再删；他窗口活属主拒绝；无主常驻走控制连接。

### 7.2 真机验证（Windows 必测）

| 场景 | 操作 | 断言 |
|---|---|---|
| 关闭页签 | 新建会话发一轮，点 × 关闭 | 该 session 不在 leader resident 列表；关闭耗时正常 |
| 重启 | Ctrl+R | 旧 session 不在 resident，新 session 在；新会话可发消息 |
| 回收后恢复 | 两个会话触发空闲/额度回收，再点回被回收页签 | 回收后不在 resident；点击后 `session/load` 恢复历史并成功新回合 |
| 退出 | 开多个工作区/会话后关闭 COAX 窗口 | 本窗口驱动过的会话全部不在 resident；leader pid 不变；关闭总耗时无明显增加 |
| 接管 | ChatACP 窗口 A 驱动会话，COAX 窗口打开同一会话接管；A 退出、COAX 退出 | A 退出不关；COAX 退出后会话不在 resident |
| 跨宿主保护 | ChatACP 存活驱动会话，COAX 关闭/回收 | ChatACP 会话保持 resident 且可继续发送 |
| 历史恢复 | 关闭会话后从历史重新打开 | 回放完整、新回合正常 |
| 删除 | 删除打开中 / 他窗口运行中 / 无主常驻会话 | 分别：close 后删除；拒绝并提示；close 后删除 |
| cua 子进程 | 带 `dsh-cua` 的主会话关闭页签/退出 | `DeepSeek Harness.exe --profile cua-mcp` 随后退出 |
| 失败回滚 | 注入启动失败（如 daemon 不可用） | 不残留新建 session；原始 load 目标不被关闭 |

验收命令同 ChatACP 文档：leader IPC `_x.ai/sessions/list` 过滤 `resident === true`；`Get-CimInstance Win32_Process` 查 `DeepSeek Harness.exe`；`~/.grok/leader.lock` 核对 leader pid。

## 8. 风险与限制

- **关闭会中断在途工作**：close 会 cancel 回合并杀子 agent / 后台任务 / MCP 子进程；对退出、重启、回收是预期行为，但用户需知道运行中回合不会在关闭后继续跑完。
- **回收依赖磁盘可恢复**：`ReclaimAsync` 后立刻关闭会话，再激活依赖 `session/load` 从磁盘恢复；空白会话/损坏档案可能恢复失败（现有 `RestoreTranscript` 失败路径保留本地项与提示，不自动新建）。需真机验证回收→激活链路。
- **无 claim 的历史遗留会话**：当前残留无 claim 文件的会话不会被自动关闭（无法证明无主），只列提示；后续版本所有 leader 会话都会写 claim。
- **关闭/接管竞态**：`CanClose` 与 send 之间毫秒级间隙；接管方失败按现有提示处理，不做文件锁。
- **关窗预算**：`OnClosing` 收尾有窗口关闭时限；close 设 1500 ms 上限，多会话并行，避免阻塞关窗导致进程被强停。
- **leader 无调用方鉴权**：任何连接都能关任意 sessionId；安全边界在客户端 claim 判定，符合本机单用户模型。
- **失败回滚边界**：`session/load` 已成功但后续步骤失败时，不得关闭该 sessionId（可能是旧会话/另一窗口在用）；只有 `loadSessionId == null` 成功 `session/new` 的本次新会话才关。
- **旧版 grok / 协议差异**：`session/close` 方法不存在时只记日志，可能残留 resident。

## 9. 实施清单

| 文件 | 改动 |
|---|---|
| `desktop/Coax.Acp/GrokSession.cs` | 新增 `CloseSessionAsync()`；复用既有 `GrokProtocol.SessionClose`；`StopAsync`/`DisposeAsync` 不动 |
| `desktop/Coax.Desktop/Services/LeaderSessionClaim.cs` | 新增 `CanClose` / `HasForeignLiveTakeover` |
| `desktop/Coax.Desktop/ViewModels/MainWindowViewModel.Agent.cs` | 新增 `CloseLeaderSessionIfOwnedAsync`；`CloseSessionTabAsync`、`RestartAsync`、`ReclaimAsync` 调用；`RetireReplacedRuntimeAsync` 不关 |
| `desktop/Coax.Desktop/ViewModels/MainWindowViewModel.Inspector.cs` | `StopSessionAsync` 先 close（并行、总预算） |
| `desktop/Coax.Desktop/ViewModels/SessionController.cs` | 失败回滚只关闭本次新建会话；`RehydrateSessionAsync` 路径保持 `session/load` |
| `desktop/Coax.Desktop/ViewModels/MainWindowViewModel.History.cs` | `ConfirmDeleteSession` 删除前 close / 属主检查 |
| `desktop/Coax.Desktop/ViewModels/MainWindowViewModel.SuperagentCommands.cs` | `SessionDeleteAsync` 无主常驻先 close 再删 |
| `desktop/Coax.Acp/Leader/GrokLeaderControl.cs`（新增，可选） | 临时控制连接：发现 → register → initialize → `session/close` → disconnect |
| `desktop/Coax.Desktop.Tests` / `Coax.Spike` | `CanClose`、`CloseSessionAsync`、生命周期场景用例 |
| `docs/design/README.md` | todo 索引登记本文（实现完成后移入 `done/`） |

## 10. 验收记录（2026-12-18 归档）

| 项 | 结果 |
|---|---|
| 编译 | `build.ps1 -Dev -Fast` 0 warning / 0 error |
| 定向单测 | `LeaderSessionCloseTests` / `ViewModelUiLiteralTests` / `ViewModelDependencyTests` 共 23 通过、0 失败（含 `CanClose` 矩阵、`ParseCloseOutcome`、`CloseSessionAsync` 线缆桩：参数与 `session/close` 方法、`closed` / `notResident` / `superseded`、`_meta` 回退、`success=false` / JSON-RPC 错误 / 超时 / 发送失败、stdio 与 leader 丢失返回 `skipped`） |
| Spike r3 | 新增 `R3-LEADER-CLOSE-*`：`R3-LEADER-CLOSE-TIMEOUT`（1500）、`NOCLAIM`、`OTHER-LIVE`、`SELF`、`OTHER-DEAD`、`RELEASED`、`FOREIGN-TAKEOVER`、`PARSE` 全部 PASS，r3 整体 PASS |
| 实现口径 | 关闭顺序 close（1500 ms）→ `ReleaseLeaderSession` → `StopAsync` → `DisposeAsync`；关窗由 `ShutdownAllAsync` 并行工作区、`ShutdownWorkspaceAsync` 并行会话，close 阶段总上限约 1.5 s（未另设 2.5 s 聚合令牌）；失败回滚只关闭 `loadSessionId == null` 且已有 sessionId 的本次新建会话；删除走临时控制连接 `GrokLeaderControl.CloseRemoteAsync` |
| 未验证（转 BACKLOG 验收缺口） | §7.2 真机矩阵（关闭页签 / 重启 / 回收恢复 / 退出 / 接管 / 跨宿主保护 / 历史恢复 / 删除 / cua 子进程 / 失败回滚）未在真实 `grok agent leader` 上执行；§7.1 视图模型层生命周期顺序与并行关闭无专门单测（由 `CanClose`、`CloseSessionAsync`、Spike 契约与代码走查覆盖）；§5.6 崩溃孤儿兜底清扫（P2）未实现 |
