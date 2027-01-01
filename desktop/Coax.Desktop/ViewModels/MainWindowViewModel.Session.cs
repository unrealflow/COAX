using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core;
using ChatACP.WorkerServer.Core.Acp;
using ChatACP.WorkerServer.Core.Text;
using ChatACP.WorkerServer.Core.Workers;
using ChatACP.WorkerServer.Core.Workflow;
using Coax.Acp;
using Coax.Desktop.Messages;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.Services.Orchestrator;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;


namespace Coax.Desktop.ViewModels;

public partial class MainWindowViewModel
{
    // ── 控制层的载入钩子：换会话编排在 SessionController.LoadAsync ──

    public void OnLoadRejectedBusy() =>
        ShowToast("This session is running; stop it before loading history");

    public void PrepareLoadState(SessionRuntime runtime)
    {
        // 载入历史前清掉这条会话的复核目标：旧目标不能作用到新载入的会话。
        var owner = _host?.Residents.Values.FirstOrDefault(s => s.Sessions.Contains(runtime)) ?? _state;
        if (owner.ReviewLoop?.ClearGoalIfSession(runtime.SessionKey, "SESSION_LOAD") == true)
            ClearGoalProjection(owner);
        // 同一条连接只保留一条当前会话：换会话前把会话流与回合状态清空（对齐 ChatACP 的 clearChat）。
        runtime.Rows.Clear();
        runtime.ToolRows.Clear();
        // 子代理的 attempt 归并、旁观条目与暂存的 spawn 帧都按会话存活：同一条会话二次载入时
        // 旧状态会把新的 spawn 当成重复事件丢掉，工作台也会列出上一条会话的旁观。
        runtime.ClearSubagentState();
        _dismissedSpectators.Clear();
        if (SelectedSpectatorId is not null) SelectedSpectatorId = null;
        runtime.PlanEntries.Clear();
        runtime.PlanSummary = "";
        runtime.AssistantRow = null;
        runtime.ThoughtRow = null;
        runtime.UserRow = null;
        runtime.TurnAssistantText = "";
        runtime.TurnFinalText = "";
        runtime.TurnAssistant.Clear();
        runtime.RowWindowStart = 0;
        runtime.RowWindowPinned = false;
        runtime.Unread = 0;
        // 压缩配对按会话隔离：换会话后旧 checkpoint 标记 / 去重签名不能作用到新载入的流。
        _compactionPairing.Reset(runtime);
        // 排队消息属于被换掉的那条会话，不能投进新载入的会话；丢弃要留下可见记录（审计 D-02）。
        var dropped = runtime.Queue.Count;
        runtime.Queue.Clear();
        if (dropped > 0)
        {
            Post(() =>
            {
                AddLog($"载入历史会话：{dropped} 条未发出的排队消息已丢弃", "agent");
                ShowToast($"Session history loaded; {dropped} queued messages were not sent");
            });
        }
    }

    public void SetReplaySuppression(SessionRuntime runtime, bool suppress) =>
        runtime.SuppressReplay = suppress;

    /// <summary>载入成功：先排空回放队列再解除抑制，状态 / 标题 / 提示按结果收尾。</summary>
    public async Task ApplyLoadCompletedAsync(SessionRuntime runtime, string sessionId,
        string title, bool replay, SystemRow notice)
    {
        await _ui.InvokeAsync(async () =>
        {
            // 先排空队列再解除抑制：更新是批量排空的，若在 await 之后立刻清标志，
            // 还没应用的旧回放行会在之后漏进会话流。
            await runtime.Controller!.DrainAsync();
            runtime.SuppressReplay = false;
            runtime.Rows.Remove(notice);
            runtime.ReplayCount = 0;
            runtime.Replaying = false;
            // 以返回 id 为准（Grok 的 load 顶层为空，真值在 _meta.sessionId）；同时撤销在飞标记。
            runtime.CommitLoaded(runtime.Session!.SessionId ?? sessionId);
            // 跨工作区交接只带 sessionId，标题由回放里的 SessionInfoUpdate 给。
            if (!string.IsNullOrWhiteSpace(title)) runtime.Title = title;
            runtime.Unread = 0;
            runtime.LastUsedAt = DateTimeOffset.UtcNow;
            StartTrace.Mark($"session.load.in-agent.done local={runtime.LocalId} id={runtime.SessionId} {UiWorkScheduler.Ui.Describe()}");

            var fallback = runtime.Session.LastLoadFellBack ? runtime.Session.LastLoadError : null;
            if (fallback is not null)
            {
                // agent 不支持 / 会话不存在：GrokSession 已回退 session/new，这条运行时现在是一条新会话。
                runtime.Rows.Add(new SystemRow(
                    $"历史会话 {sessionId} 载入失败（{fallback}），agent 已改为新建会话。"));
                runtime.StatusPill = "Ready";
                runtime.StatusState = "ready";
                runtime.StatusText = $"Ready (history load failed; new session: {fallback}) · {runtime.SessionId}";
                AddLog($"session/load 回退 session/new：{fallback}", "agent");
                if (ReferenceEquals(runtime, _activeSession))
                {
                    SessionText = runtime.SessionId;
                    ActiveSessionTitle = runtime.Title;
                    ApplyRuntimeStatus(runtime);
                    ShowToast("Failed to load session history; started a new session");
                }
            }
            else
            {
                // 载入后的真实 cwd 已知：按它重写一次 claim（跨工作区交接也能对齐属主键，审计 D-04）。
                _ = Task.Run(() => ClaimLeaderSession(runtime));
                if (replay) runtime.Controller.FinishReplay();
                else runtime.Rows.Add(new SystemRow("已续接历史会话，上下文已装载，未重放历史消息。"));
                runtime.StatusPill = "Ready";
                runtime.StatusState = "ready";
                runtime.StatusText = (replay ? "Session loaded" : "Session resumed (no replay)") + " · " + runtime.SessionId;
                if (ReferenceEquals(runtime, _activeSession))
                {
                    SessionText = runtime.SessionId;
                    ActiveSessionTitle = runtime.Title;
                    ApplyRuntimeStatus(runtime);
                    var label = runtime.Title.Length > 0 ? runtime.Title : runtime.SessionId;
                    ShowToast(replay ? $"Loaded session: {label}" : $"Resumed session: {label}");
                }
            }
            UpdateReplayBanner();
            RefreshSessionTabs();
        });
    }

    /// <summary>载入失败：先把已到的回放应用掉，再恢复状态并给出错误行。</summary>
    public async Task ApplyLoadFailedAsync(SessionRuntime runtime, Exception ex, SystemRow notice)
    {
        await _ui.InvokeAsync(async () =>
        {
            await runtime.Controller!.DrainAsync();
            runtime.SuppressReplay = false;
            runtime.Replaying = false;
            runtime.ReplayCount = 0;
            runtime.FailLoad();
            runtime.Rows.Remove(notice);
            UpdateReplayBanner();
            runtime.Rows.Add(new ErrorRow("载入历史会话失败：" + ex.Message));
            if (ReferenceEquals(runtime, _activeSession))
            {
                runtime.StatusPill = "Error";
                runtime.StatusState = "error";
                runtime.StatusText = "Load failed: " + ex.Message;
                ApplyRuntimeStatus(runtime);
            }
            RefreshSessionTabs();
        });
    }


    /// <summary>
    /// 报文是否属于被更新的会话：判定走 <see cref="SessionRouting"/> 的同一份规则（网络层已先过滤一次），
    /// 这里覆盖直接注入 ApplyUpdate 的探针 / 回放路径。会话尚未拿到任何身份（启动早期 / 测试）时一律放行。
    /// </summary>
    private static bool AcceptsSession(SessionRuntime? runtime, string? sessionId)
    {
        if (runtime is null) return true;
        var state = new SessionRouteState(runtime.SessionId, runtime.LoadingSessionId, runtime.Session?.SessionId);
        return SessionRouting.Accepts(sessionId, state, allowWhenUnbound: true);
    }

    /// <summary>路由一条 ACP 更新：<paramref name="target"/> 非当前会话时只累积它自己的流与未读。</summary>
    private void Apply(GrokUpdate update, SessionRuntime? target = null)
    {
        var runtime = target ?? _activeSession;
        if (runtime is null) return;
        if (!AcceptsSession(runtime, update.SessionId)) return;
        var before = runtime.Rows.Count;
        ApplyCore(update, runtime);
        if (target is not null && target.Replaying)
        {
            target.ReplayCount++;
            // 状态栏给出可见进度：回放 1 万多条时，「装载历史会话…」长时间不动会被当成卡死。
            if (target.ReplayCount % 250 == 0)
            {
                target.StatusText = $"Loading session history… {target.ReplayCount} replayed";
                if (ReferenceEquals(target, _activeSession))
                {
                    ApplyRuntimeStatus(target);
                    UpdateReplayBanner();
                }
            }
        }
        // 未读按当前显示表面判定：Super 表面下工作区会话都在后台。
        if (target is not null && !ReferenceEquals(target, ChatSurface))
        {
            var added = target.Rows.Count - before;
            if (added > 0 && update.Kind is GrokUpdateKind.UserMessageChunk
                or GrokUpdateKind.AgentMessageChunk or GrokUpdateKind.AgentThoughtChunk
                or GrokUpdateKind.ToolCall)
            {
                target.Unread += added;
            }
            UpdateSessionTab(target);
        }
    }

    private void ApplyCore(GrokUpdate update, SessionRuntime runtime)
    {
        // 「免重放续会」：session/load 的回放行直接丢弃，只保留 agent 侧上下文。
        // 标记挂在这条会话上：并行载入的另一条会话收尾时不会把本会话的抑制状态清掉。
        // 压缩事件一并丢弃：磁盘档案已按真实时序回填卡片，agent 的 session/load 会把整段历史
        // （含 compaction_checkpoint / auto_compact_completed）再推一遍，放行会把重复卡片追加到末尾，
        // 还会让重放的标记配走后续 live 完成事件的 checkpoint。
        if (runtime.SuppressReplay
            && SessionRuntime.DropsDuringReplay(update.Kind))
        {
            return;
        }

        // wake 锁存活跃期间，任何回合帧都把兜底时限往后推（ChatACP `if (this.wakeTurnId) this.armWakeHold()`）。
        if (runtime.WakeTurnId is { } wakeId && IsTurnFrame(update.Kind))
        {
            runtime.WakeTurnSeenTicks = Environment.TickCount64;
            // 注入块本身没有 promptId：后续帧带着真实 id 时升级替身，终态才能按 prompt_id 对上。
            if (wakeId.StartsWith("injected", StringComparison.Ordinal)
                && PromptIdOf(update) is { Length: > 0 } realId)
            {
                runtime.WakeTurnId = realId;
            }
        }

        // auto-wake 回合结束：Grok 自己注入的合成 prompt 由 AdoptWakeTurn 记为 wake 锁存，
        // 客户端没有 prompt 请求可以收尾，只能按这条 <c>turn_completed</c> 的 prompt_id 释放。
        if (update.RawKind is GrokProtocol.NotificationKind.TurnCompleted)
        {
            // GrokUpdate.Payload 是内层 update 本体（Parse 里 Payload = update）。
            ReleaseWakeTurn(runtime, PromptIdOf(update.Payload), Json.StrOf(update.Payload, "stop_reason"));
        }

        // ChatACP maybeUpdateLiveUsage：回合中的实时值只认白名单节点的 params._meta.totalTokens，
        // 值变化 + ≥1500 ms 才推一次；回合结束由 OnTurnCompleted 用 prompt 结果的 _meta 覆盖。
        if (ContextBudget.LiveTotalOf(update.Meta) is { } liveTotal
            && Composer.TryAcceptLiveUsage(update.RawKind, liveTotal, Environment.TickCount64))
        {
            // 后台会话的实时用量写回它自己的 TurnUsage；只有中栏正在显示的表面才更新圆环与窗口字段。
            var onScreen = ProjectsToComposer(runtime);
            var baseline = onScreen ? Composer.TurnUsage : runtime.TurnUsage;
            var merged = ContextBudget.MergeLive(baseline, liveTotal);
            runtime.TurnUsage = merged;
            if (onScreen) SetTurnUsage(merged);
        }

        switch (update.Kind)
        {
            case GrokUpdateKind.UserMessageChunk:
                // leader 按 x.ai/userMessageEcho 把本端发出的 prompt 实时回显回来，
                // 而发送入口（OnSendBegin）已经落过一行；回放之外丢掉这份回显，避免两个「你」气泡。
                // agent 注入的 prompt（update._meta.hideFromScrollback）仍照常显示，但不是用户原话：
                // 标 Injected 后不可设为 Goal，也不进 LastUserText 回退。
                if (IsOwnPromptEcho(update, runtime)) break;
                // 后台任务 auto-wake：agent 在自己的回合结束后注入合成 prompt 并自行开新回合。
                // 客户端没有发 prompt、回合槽是空的，不占槽就没有「正在运行」与停止键。
                AdoptWakeTurn(update, runtime);
                AppendUser(runtime, update.Text ?? "",
                    IsInjectedUserBlock(update) ? UserRowSource.Injected : UserRowSource.User);
                break;

            case GrokUpdateKind.AgentMessageChunk:
                AppendAssistant(runtime, update.Text ?? "");
                break;

            case GrokUpdateKind.AgentThoughtChunk:
                AppendThought(runtime, update.Text ?? "");
                break;

            case GrokUpdateKind.ToolCall:
                // spawn_subagent 只渲染子代理链接行（ChatACP 同口径）：这里收下 prompt，不再建普通工具行。
                // 可见的 spawn 卡片是正文段边界，与 ChatACP 的 tool_call 分支一样先收束当前段。
                if (CaptureSubagentSpawn(update, runtime))
                {
                    CloseSegmentCore(runtime);
                    break;
                }
                UpsertTool(update, isUpdate: false, runtime);
                break;

            case GrokUpdateKind.ToolCallUpdate:
                if (!CaptureSubagentSpawn(update, runtime)) UpsertTool(update, isUpdate: true, runtime);
                break;

            case GrokUpdateKind.SubagentLifecycle:
                if (update.Subagent is { } lifecycle) ApplySubagent(lifecycle, runtime);
                break;

            case GrokUpdateKind.Plan:
                ApplyPlan(update.Payload, runtime);
                break;

            // 压缩标记按会话入队：完成事件消费队首，旧卡不会被后面的压缩串摘要。
            case GrokUpdateKind.CompactionCheckpoint:
                _compactionPairing.Observe(runtime, update.Compaction);
                break;

            case GrokUpdateKind.AutoCompactCompleted:
                ApplyCompaction(update, runtime);
                break;

            case GrokUpdateKind.AvailableCommandsUpdate:
                if (IsTargetActive(runtime)) ApplyCommands(update.Commands, runtime);
                break;

            case GrokUpdateKind.UsageUpdate:
                if (Json.Long(update.Payload["totalTokens"]) is { } tokens)
                {
                    runtime.UsageText = $"{tokens} tokens";
                    if (IsTargetActive(runtime))
                    {
                        // usage_update 只更新状态栏文案；环的分子按 ChatACP 只取 prompt 结果与白名单节点的 _meta。
                        UsageText = $"{tokens} tokens";
                    }
                }
                break;

            case GrokUpdateKind.SessionInfoUpdate:
                // 标题变化只在状态栏体现，不进会话流（与 ChatACP 一致：不刷屏）。
                if (Json.StrOf(update.Payload, "title") is { Length: > 0 } title)
                {
                    runtime.Title = title;
                    if (IsTargetActive(runtime))
                    {
                        // 标题只进标题栏。SessionText 是 ACP 会话 id：切走时按它回写运行时，
                        // 把标题写进去会让会话 id 变成一句话（恢复 / 去重都跟着错）。
                        ActiveSessionTitle = title;
                        RefreshSessionTabs();
                    }
                }
                break;

            default:
                if (update.RawKind.Length > 0) AddLog(update.RawKind, "update");
                break;
        }
    }

    /// <summary>应用一条 ACP 通知（INTERNAL 供单测直接投递，与读线程回调同一入口）。</summary>
    internal void ApplyNotification(GrokSessionNotification note, SessionRuntime? target = null)
    {
        if (!AcceptsSession(target ?? _activeSession, note.SessionId)) return;
        ApplyNotificationCore(note, target);
    }

    private void ApplyNotificationCore(GrokSessionNotification note, SessionRuntime? target = null)
    {
        var state = target ?? _activeSession;
        // 页头 / 输入栏投影只认中栏显示的表面：Super 表面下后台会话的通知不能改写它。
        var active = state is not null && ProjectsToComposer(state);
        if (note.Subagent is { } subagent)
        {
            ApplySubagent(subagent, state);
            return;
        }
        switch (note.Kind)
        {
            case GrokProtocol.NotificationKind.TurnCompleted:
                // 通知通道与 session/update 的 turn_completed 同义：wake 回合在这条通道上也能收尾。
                if (state is not null) ReleaseWakeTurn(state, note.PromptId, note.StopReason);
                if (note.Usage?.TotalTokens is { } total)
                {
                    if (state is not null) state.UsageText = $"{total:N0} tokens (this turn)";
                    if (active)
                    {
                        // turn_completed 的 usage 只做终态文案（ChatACP 同样不把它喂给环）。
                        UsageText = state?.UsageText ?? $"{total:N0} tokens (this turn)";
                    }
                }
                break;
            case "model_changed":
            {
                var update = Json.Obj(note.Payload["update"]) ?? note.Payload;
                if (Json.StrOf(update, "model_id") is { } id)
                {
                    var name = state?.Session!.Models.FirstOrDefault(m => m.ModelId == id)?.Name ?? id;
                    if (state is not null) state.ModelName = name;
                    if (active)
                    {
                        ModelText = name;
                        Composer.SyncModelMeta();
                    }
                }
                // 上下文窗口：用户在 grok 里选的 override 是权威；没选则回到模型默认，重问一次会话。
                if (state is not null)
                {
                    if (Json.IntOf(update, "context_window_selection") is { } chosen && chosen > 0)
                    {
                        state.Session!.SetSessionContextWindow(chosen);
                    }
                    else
                    {
                        _ = state.Session!.RefreshContextWindowAsync();
                    }
                }
                break;
            }
        }
    }

    /// <summary>
    /// 子代理生命周期：按 <c>(subagent_id, attempt_id)</c> 与通知序号归并（<see cref="SubagentAttemptTracker"/>），
    /// spawn 建行，progress 推进活动词，finished 落终态；完成先到会等 spawn 补齐，
    /// 旧 attempt 的完成不会覆盖新 attempt。
    /// 行按 <c>subagent:&lt;id&gt;[#attempt]</c> 记进会话自己的 <see cref="SessionRuntime.ToolRows"/>，
    /// 与工具行共用动词组（混合运行 / 完成态由 <see cref="ToolLabelContract"/> 汇总）。
    /// </summary>
    private void ApplySubagent(SubagentEvent evt, SessionRuntime? state)
    {
        if (evt.SubagentId.Length == 0 || state is null) return;

        var decision = state.SubagentTracker.Reduce(evt);
        switch (decision.Effect)
        {
            case SubagentLifecycleEffect.Apply:
            case SubagentLifecycleEffect.ApplyNewAttempt:
                // 新 attempt 接管：旧运行行按 Grok 的 ApplyNewAttempt → finish_running 收尾。
                RetireSubagentRow(state, evt.SubagentId, decision.RetiredAttempt);
                ApplySubagentFrame(decision.Event!, state);
                break;
            case SubagentLifecycleEffect.ApplyWithPendingFinish:
                RetireSubagentRow(state, evt.SubagentId, decision.RetiredAttempt);
                ApplySubagentFrame(decision.Event!, state);
                if (decision.PendingFinish is { } finish) ApplySubagentFrame(finish, state);
                break;
            default:
                return;
        }

        if (state.Replaying) return;
        NormalizeDisplayRuns(state.DisplayRows, state);
        if (ProjectsToComposer(state))
        {
            RefreshTrajectory();
            RequestFollow(state);
        }
    }

    /// <summary>
    /// 新 attempt 接管后，旧 attempt 的行不再运行（Grok <c>finish_running(retired_started_entry_id)</c>）：
    /// 行保留开始时的描述与活动词，只停掉运行动画与批头的运行计数。
    /// 已是终态的行不回退。
    /// </summary>
    private static void RetireSubagentRow(SessionRuntime state, string subagentId, string? retiredAttempt)
    {
        if (retiredAttempt is not { } attempt) return;
        var id = attempt.Length > 0
            ? $"subagent:{subagentId}#{attempt}"
            : $"subagent:{subagentId}";
        if (!state.ToolRows.TryGetValue(id, out var row) || !row.IsRunning) return;
        row.Status = "superseded";
    }

    /// <summary>一条已通过归并的子代理事件落到行上（attempt 不同的 spawn 建新行，旧行保持原有终态）。</summary>
    private void ApplySubagentFrame(SubagentEvent evt, SessionRuntime state)
    {
        var id = evt.AttemptId is { Length: > 0 } attempt
            ? $"subagent:{evt.SubagentId}#{attempt}"
            : $"subagent:{evt.SubagentId}";
        if (!state.ToolRows.TryGetValue(id, out var row))
        {
            // 没有 spawn 的 progress / finished 不会走到这里：归并层已把无主事件挡掉或缓存。
            if (evt.Kind != SubagentEventKind.Spawned) return;
            row = new ToolRow(id, "subagent", "subagent",
                SubagentLifecycle.RunningTitle(evt.Description, evt.Activity));
            row.SubagentId = evt.SubagentId;
            row.SubagentDescription = evt.Description;
            row.SubagentType = evt.SubagentType;
            state.ToolRows[id] = row;
            state.Rows.Add(row);
        }
        else
        {
            row.SubagentId = evt.SubagentId;
            if (evt.Description is { Length: > 0 } description) row.SubagentDescription = description;
            if (evt.SubagentType is { Length: > 0 } type) row.SubagentType = type;
        }

        switch (evt.Kind)
        {
            case SubagentEventKind.Spawned:
            case SubagentEventKind.Progress:
                row.Status = "in_progress";
                row.Title = SubagentLifecycle.RunningTitle(row.SubagentDescription, evt.Activity);
                break;
            case SubagentEventKind.Finished:
                row.Status = evt.Status is { Length: > 0 } status ? status : "completed";
                row.Title = SubagentLifecycle.FinishedTitle(
                    evt.Status, evt.DurationMs, row.SubagentDescription, evt.Error);
                break;
        }

        // C1：旁观条目按 child session id 绑定；进度计数与终态结论落进它自己的时间线。
        var spectator = BindSubagentSpectator(state, row, evt);
        if (spectator is null) return;
        if (evt.Kind == SubagentEventKind.Spawned) BindSpawnInput(state, spectator, evt);
        if (evt.Kind == SubagentEventKind.Progress) spectator.Model.SetProgress(evt);
        if (evt.Kind == SubagentEventKind.Finished)
        {
            spectator.Model.SetProgress(evt);
            spectator.Model.SetResult(evt.Output);
        }
        ScheduleSpectatorRefresh(state);
    }

    /// <summary>
    /// 取（或建）这条子代理行的旁观条目。child session id 是子会话流的唯一入口：spawn 通知带它；
    /// progress / finished 常常只带 <c>subagent_id</c>，按行反查已建的条目，避免再挂一份。
    /// 同一 child session 换了 attempt 时新行接管新条目，旧行的时间线保持原样。
    /// </summary>
    private static SubagentSpectator? BindSubagentSpectator(SessionRuntime state, ToolRow row, SubagentEvent evt)
    {
        foreach (var candidate in state.SubagentSpectators.Values)
        {
            if (!ReferenceEquals(candidate.Row, row)) continue;
            if (evt.Description is { Length: > 0 } description) candidate.Model.SetDescription(description);
            if (evt.SubagentType is { Length: > 0 } type) candidate.Model.SubagentType = type;
            return candidate;
        }
        var childSession = evt.ChildSessionId is { Length: > 0 } child ? child : evt.SubagentId;
        if (string.IsNullOrEmpty(childSession)) return null;
        var spectator = new SubagentSpectator(row, row.CallId, childSession);
        spectator.Model.SetDescription(row.SubagentDescription);
        spectator.Model.SubagentType = row.SubagentType ?? "";
        state.SubagentSpectators[childSession] = spectator;
        return spectator;
    }

    /// <summary>
    /// spawn_subagent 的 tool_call / tool_call_update 只做子代理登记，不再生成普通工具行。
    /// 历史回放没有子会话帧，<c>rawInput.prompt</c> 就是旁观时间线的唯一输入来源；
    /// 实时会话的输入由子会话自己的 <c>user_message_chunk</c> 回显，这里只丢弃 spawn 行。
    /// </summary>
    /// <returns>true 表示这条更新已被 spawn 帧消费，调用方不再走 <c>UpsertTool</c>。</returns>
    private bool CaptureSubagentSpawn(GrokUpdate update, SessionRuntime runtime)
    {
        if (!SubagentSpawnFrame.TryGetRequest(update.ToolCall, out var request)) return false;
        if (!runtime.Replaying) return true;

        // 生命周期先到（少见）：同名旁观条目已在，直接补输入，避免暂存悬空。
        if (request.Description.Length > 0)
        {
            foreach (var spectator in runtime.SubagentSpectators.Values)
            {
                if (!string.Equals(spectator.Model.Description, request.Description, StringComparison.Ordinal))
                    continue;
                if (spectator.Model.AppendInput(request.Prompt)) ScheduleSpectatorRefresh(runtime);
                return true;
            }
        }

        var pending = runtime.PendingSubagentSpawns;
        var index = pending.FindIndex(item =>
            string.Equals(item.ToolCallId, request.ToolCallId, StringComparison.Ordinal));
        var entry = new PendingSubagentSpawn(request.ToolCallId, request.Prompt, request.Description);
        if (index >= 0) pending[index] = entry;
        else pending.Add(entry);
        // 并行子代理再多也不会超过这个量；超出只保留最近的，避免回放异常帧把列表撑大。
        if (pending.Count > 16) pending.RemoveRange(0, pending.Count - 16);
        return true;
    }

    /// <summary>spawn 通知到达：取出暂存的 spawn 帧，把 prompt / 描述绑进旁观条目。</summary>
    private static void BindSpawnInput(SessionRuntime state, SubagentSpectator spectator, SubagentEvent evt)
    {
        var pending = TakePendingSpawn(state, evt);
        if (pending is null) return;
        if (pending.Description.Length > 0) spectator.Model.SetDescription(pending.Description);
        spectator.Model.AppendInput(pending.Prompt);
    }

    /// <summary>
    /// 取与这条 spawn 事件对应的暂存帧：描述相同者优先（并行子代理按描述区分），否则按到达顺序取最早一条。
    /// </summary>
    private static PendingSubagentSpawn? TakePendingSpawn(SessionRuntime state, SubagentEvent evt)
    {
        var pending = state.PendingSubagentSpawns;
        if (pending.Count == 0) return null;
        var index = 0;
        if (evt.Description is { Length: > 0 } description)
        {
            var match = pending.FindIndex(item =>
                string.Equals(item.Description, description, StringComparison.Ordinal));
            if (match >= 0) index = match;
        }
        var entry = pending[index];
        pending.RemoveAt(index);
        return entry;
    }

    /// <summary>
    /// 子代理子会话的流（C1）：按 child session id 只写进对应的时间线——不进主会话行、不计未读、
    /// 不动全局状态。条目还没建（spawn 未落到 UI 线程 / 非本端发起的子代理）时只计数。
    /// </summary>
    private void ApplyChildUpdate(SessionRuntime runtime, string childSessionId, GrokUpdate update)
    {
        if (!runtime.SubagentSpectators.TryGetValue(childSessionId, out var spectator))
        {
            runtime.SubagentFramesUnrouted++;
            return;
        }
        var model = spectator.Model;
        var changed = update.Kind switch
        {
            GrokUpdateKind.UserMessageChunk => model.AppendInput(update.Text),
            GrokUpdateKind.AgentThoughtChunk => model.AppendThought(update.Text),
            GrokUpdateKind.AgentMessageChunk => model.AppendMessage(update.Text),
            GrokUpdateKind.ToolCall or GrokUpdateKind.ToolCallUpdate => model.UpsertTool(update.ToolCall),
            _ => false,
        };
        if (changed) ScheduleSpectatorRefresh(runtime);
    }

    private void AppendUser(SessionRuntime runtime, string chunk, UserRowSource source = UserRowSource.User)
    {
        if (chunk.Length == 0) return;
        var rows = runtime.Rows;
        // 新一条用户消息是可见分段边界：上一条流式段到此结束，后续正文另起气泡（与 ChatACP 的 streamSeg 一致）。
        CloseSegmentCore(runtime);
        // 只续写同一来源的气泡：宿主注入块不能接在真实用户原话后面，反之亦然。
        if (runtime.UserRow is not null && rows.Count > 0 && ReferenceEquals(rows[^1], runtime.UserRow)
            && runtime.UserRow.Source == source)
        {
            runtime.UserRow.AppendStreaming(chunk);
        }
        else
        {
            runtime.UserRow = new UserRow(chunk, source: source);
            rows.Add(runtime.UserRow);
        }
        NoteStreamedText(runtime.UserRow);
        RequestFollow(runtime);
    }

    private void AppendAssistant(SessionRuntime runtime, string chunk)
    {
        if (chunk.Length == 0 || runtime.AssistantRow is null && !HasVisibleText(chunk)) return;
        var rows = runtime.Rows;
        // 回合缓冲只服务 live 回合的 auto-continue 结算。回放期的正文已在行里，
        // 再整段累加会让每个分片都把全部历史拷一遍（3000 轮实测单次 9.6 MB 死字符串）。
        if (runtime.Replaying == false) runtime.TurnAssistant.Append(chunk);
        // 宿主隐藏回合（编排规划）：正文只用于结算，不铺进会话流。
        if (runtime.SuppressAssistantOutput) return;
        // 正文开始只冻结思考（时长与运行态），不切段：同一段内后续思考续写同一行，
        // 正文分片也继续追加同一个气泡（ChatACP _s{seg} / _thought 键模型）。
        PauseThoughtSegment(runtime);
        AssistantRow row;
        if (runtime.AssistantRow is { } existing)
        {
            row = existing;
            row.AppendStreaming(chunk);
        }
        else
        {
            row = new AssistantRow(chunk);
            runtime.AssistantRow = row;
            rows.Add(row);
        }
        NoteStreamedText(row);
        RequestFollow(runtime);
    }

    private void AppendThought(SessionRuntime runtime, string chunk)
    {
        if (chunk.Length == 0) return;
        // 宿主隐藏回合（编排规划）：思考也不进会话流。
        if (runtime.SuppressAssistantOutput) return;
        var rows = runtime.Rows;
        if (runtime.ThoughtRow is { } previous)
        {
            // 段内同一思考行续写：正文 / 工具间隔期间被冻结的那一行重新进入运行态，时长续记。
            var wasDone = !previous.IsRunning;
            previous.AppendStreaming(chunk);
            if (wasDone)
            {
                previous.Resume();
                // 运行中的思考按时间片落盘（G4）；重新接上的行没有后续 flush，这里立即写入。
                previous.FlushStreaming();
                // 已入组的思考要当拍从收起组头里释放成独立断行，否则实时预览被组头盖住，
                // 要等下一次工具状态变化才露出。仅重跑归一不够：归一不检查组内思考的运行态。
                runtime.ThoughtRow = RevealRunningThought(runtime, previous);
            }
            NoteStreamedText(runtime.ThoughtRow);
            RequestFollow(runtime);
            return;
        }
        // 空白首片不建行：不占渲染窗口，也不提前起思考时钟（ChatACP appendChunk 同口径）。
        if (!HasVisibleText(chunk)) return;
        // 上一行已是已结束的思考（边界没有渲染出可见行）：折叠进尾行，不制造两条相邻思考。
        if (rows.Count > 0 && rows[^1] is ThoughtRow tail && !tail.IsAbsorbed)
        {
            tail.AppendStreaming(chunk);
            tail.FlushStreaming();
            NoteStreamedText(tail);
            RequestFollow(runtime);
            return;
        }
        // 回放不补造时长：历史行没有起止台账（V2.3）。
        var row = new ThoughtRow(chunk, timed: !IsTargetReplaying(runtime));
        runtime.ThoughtRow = row;
        rows.Add(row);
        NoteStreamedText(row);
        RequestFollow(runtime);
    }

    /// <summary>
    /// 上下文压缩完成：先落一张 pending 卡（输出段边界，后续正文另起气泡），再后台读
    /// 会话目录里的 checkpoint 回填摘要。摘要不走 wire，见 <see cref="CompactionCheckpoint"/>。
    /// 与顶部条 <see cref="SessionRuntime.CompactionSummary"/>（行预算裁掉的历史摘要）无关。
    /// </summary>
    private void ApplyCompaction(GrokUpdate update, SessionRuntime runtime)
    {
        var info = update.Compaction;
        var live = !runtime.Replaying;
        // 去重签名（ChatACP：tokensBefore|tokensAfter|elapsedMs，15 s 内重复不再插卡），按会话隔离。
        // 回放不做去重：档案里每次压缩各出一张。重复的完成事件会顺带清掉重试带来的重复标记。
        var signature = $"{info?.TokensBefore}|{info?.TokensAfter}|{info?.ElapsedMs}";
        var completion = _compactionPairing.Complete(runtime, signature, live, DateTime.UtcNow);
        if (completion.Skip) return;
        // 完成事件消费最近的前置 checkpoint 标记；多次压缩时旧卡按自己的文件读摘要。
        var marker = completion.Marker;

        // 输出段边界：后续 agent_message_chunk 必须另起一条气泡，不能续写卡片前正文。
        CloseSegmentCore(runtime);
        var row = new CompactionRow(info?.TokensBefore, info?.TokensAfter, info?.ElapsedMs);
        runtime.Rows.Add(row);
        RequestFollow(runtime);
        var sessionId = update.SessionId is { Length: > 0 } id ? id : runtime.SessionId;
        _ = FillCompactionSummaryAsync(row, sessionId, runtime, live, marker);
    }

    /// <summary>
    /// 压缩日志 → 持久记忆文档的后台合并。纯旁路：任何失败都只记日志，
    /// 不影响压缩卡本身（两个文件保持原样，下次压缩再试）。
    /// </summary>
    private async Task RunCompactionDigestAsync(string cwd)
    {
        try
        {
            var options = CompactionDigestOptions.FromSharedConfig();
            var result = await new CompactionDigestRunner(options, m => AddLog(m, "compaction"))
                .RunAsync(cwd).ConfigureAwait(false);
            if (!result.Ran && result.Reason is not ("too_few_entries" or "disabled" or "llm_unconfigured"))
                AddLog($"压缩记忆合并跳过：{result.Reason}", "compaction");
        }
        catch (Exception ex)
        {
            AddLog("压缩记忆合并异常：" + ex.GetType().Name + ": " + ex.Message, "compaction");
        }
    }

    /// <summary>后台回填压缩摘要；失败保留表头并把 Pending 归零，展开体显示空态。</summary>
    private async Task FillCompactionSummaryAsync(CompactionRow row, string? sessionId,
        SessionRuntime? runtime, bool live, CompactionMarker? marker)
    {
        try
        {
            var cwd = runtime?.Workspace?.Cwd;
            var dir = string.IsNullOrEmpty(sessionId)
                ? null
                : SessionDiscovery.FindSessionDirectory(sessionId, runtime?.ExecutionCwd ?? cwd);
            if (dir is null)
            {
                await _ui.InvokeAsync(() => row.Pending = false);
                return;
            }
            var found = await CompactionCheckpoint.ReadAsync(dir, marker, CancellationToken.None);
            // 记忆日志只在 live 回合写：回放重看历史不该再追加一条（ChatACP 同样只在事件里写）。
            var memoryPath = live && found is not null
                ? await CompactionMemoryLog.AppendAsync(cwd, sessionId, found, found.Summary,
                    runtime?.AgentName, row.TokensBefore, row.TokensAfter, row.ElapsedMs)
                : null;
            await _ui.InvokeAsync(() =>
            {
                if (found is not null) row.Summary = found.Summary;
                if (memoryPath is not null) row.MemoryPath = memoryPath;
                row.Pending = false;
            });
            // 日志攒够了就合并进 store.md（ChatACP compactionDigest）：后台跑，
            // 失败只留日志不写文件，下一次压缩再试（服务内部有失败退避）。
            if (memoryPath is not null && !string.IsNullOrWhiteSpace(cwd))
                _ = RunCompactionDigestAsync(cwd);
        }
        catch
        {
            try { await _ui.InvokeAsync(() => row.Pending = false); } catch { /* 会话已关 */ }
        }
    }

    /// <summary>
    /// 运行中的思考不能留在收起组头里：从组内条目按到达序号释放成独立断行，
    /// 前后工具各自重新成组，实时预览回到会话流原位。
    /// 截断组会二次包住组头，先整体还原；返回释放后承载正文的行（归一可能把相邻思考并入更早一行）。
    /// </summary>
    private ThoughtRow RevealRunningThought(SessionRuntime runtime, ThoughtRow thought)
    {
        // 回放期渲染窗口冻结：释放留到 FinishReplay 的整窗重建（那时思考仍按运行态作断行）。
        if (runtime.Replaying) return thought;
        var display = runtime.DisplayRows;
        if (!display.Any(row => HoldsThought(row, thought))) return thought;

        DissolveAllTruncations(display);
        for (var i = 0; i < display.Count; i++)
        {
            if (display[i] is not ToolBatchRow batch || !batch.Entries.Contains(thought)) continue;
            var entries = batch.TakeEntries();
            display.RemoveAt(i);
            batch.Dispose();
            var at = i;
            foreach (var entry in entries.OrderBy(item => item.Seq)) display.Insert(at++, entry);
            break;
        }
        NormalizeDisplayRuns(display, runtime);
        var revealed = runtime.ThoughtRow ?? thought;
        var revealAt = display.IndexOf(revealed);
        if (revealAt >= 0)
            CollapseTruncation(display, Math.Max(0, revealAt - 1), Math.Min(display.Count, revealAt + 2));
        else
            CollapseTruncation(display, 0, display.Count);
        return revealed;
    }

    /// <summary>行是否只是包着这条思考的壳（动词组条目 / 截断组嵌套）。</summary>
    private static bool HoldsThought(TranscriptRow row, ThoughtRow thought) => row switch
    {
        ToolBatchRow batch => batch.Entries.Contains(thought),
        TruncationRow truncation => truncation.Items.Any(item => HoldsThought(item, thought)),
        _ => false,
    };

    /// <summary>分片里是否有非空白字符（避免每片都 Trim 出临时串）。</summary>
    private static bool HasVisibleText(string chunk)
    {
        foreach (var c in chunk)
            if (!char.IsWhiteSpace(c)) return true;
        return false;
    }

    /// <summary>
    /// 思考段内正文开始：冻结当前思考（运行态与计时），保留段落引用供同段后续思考续写。
    /// 真正结束（折叠定档）由 <see cref="CloseSegment"/> 完成。
    /// </summary>
    private static void PauseThoughtSegment(SessionRuntime runtime)
    {
        if (runtime.ThoughtRow is not { } thought) return;
        if (!thought.IsRunning) return;
        thought.FlushStreaming(); // 冻结读 Text 前先落盘缓冲（G4）
        // Grok tracker.finish_thinking：没有实际 token 的思考块直接移除，
        // 避免留下「思考 0s」的空行；空行还会占渲染窗口与截断组名额。
        if (!HasVisibleText(thought.Text))
        {
            runtime.Rows.Remove(thought);
            runtime.ThoughtRow = null;
            return;
        }
        thought.Pause(runtime.ThinkingFoldMode);
        if (!runtime.Replaying) NormalizeDisplayRuns(runtime.DisplayRows, runtime);
    }

    /// <summary>
    /// 结束当前思考段（折叠定档，段落引用置空；后续 thought 分片另起一段）。
    /// </summary>
    private static void CloseThought(SessionRuntime runtime)
    {
        if (runtime.ThoughtRow is not { } thought) return;
        thought.FlushStreaming(); // 收尾读 Text 前先落盘缓冲（G4）
        // Grok tracker.finish_thinking：没有实际 token 的思考块直接移除，
        // 避免留下「思考 0s」的空行；空行还会占渲染窗口与截断组名额。
        if (!HasVisibleText(thought.Text))
        {
            runtime.Rows.Remove(thought);
            runtime.ThoughtRow = null;
            return;
        }
        thought.MarkDone(runtime.ThinkingFoldMode);
        runtime.ThoughtRow = null;
        if (!runtime.Replaying) NormalizeDisplayRuns(runtime.DisplayRows, runtime);
    }

    /// <summary>正文段收尾：尾部未封口文本并入当前正文段（同一气泡容器里一次性定稿，V2.7）。</summary>
    private static void FinalizeAssistantTail(SessionRuntime runtime)
    {
        if (runtime.AssistantRow is not { } row) return;
        row.FlushStreaming(); // 收尾读 Text 前先落盘缓冲（G4）
        row.FinalizeStreaming();
        // 定稿文本回写回合字段：置空段落引用后，派发观察窗 / 回合结算从这里读最后一段正文。
        runtime.TurnFinalText = row.Text;
        runtime.AssistantRow = null;
    }

    /// <summary>
    /// 可见分段边界（对齐 ChatACP streamSeg）：用户消息、非 patch 新工具行、计划更新、
    /// 压缩卡、回合结束。段内思考与正文共享同一行对象，边界之后各自另起一行。
    /// </summary>
    private static void CloseSegmentCore(SessionRuntime runtime)
    {
        FinalizeAssistantTail(runtime);
        CloseThought(runtime);
    }

    /// <summary>更新所属的会话是否就是当前显示的视图（决定是否触发滚动 / 全局状态）。</summary>
    private bool IsTargetActive(SessionRuntime? runtime) => runtime is not null && ProjectsToComposer(runtime);

    /// <summary>历史回放期间：滚动与轨迹重建都留到 <c>FinishReplay</c> 收尾，避免逐条 O(n²)。</summary>
    private static bool IsTargetReplaying(SessionRuntime? runtime) => runtime?.Replaying == true;

    /// <summary>
    /// 本端 prompt 的实时回显（grok leader 在 advertise userMessageEcho 后逐条推送）：
    /// 非回放、本端回合槽在飞、且不带 hideFromScrollback 的 user 分片都是客户端自己已经画过的内容。
    /// 只看回合槽：wake 锁存期间到达的 user 块属于 agent 自发回合，不能当作自己的回显丢掉。
    /// </summary>
    private static bool IsOwnPromptEcho(GrokUpdate update, SessionRuntime runtime)
    {
        if (IsTargetReplaying(runtime)) return false;
        if (!runtime.HasTurnSlot) return false;
        return HiddenFromScrollback(update) != true;
    }

    /// <summary>agent 注入的用户块（hideFromScrollback）：照常显示，但不是用户原话。</summary>
    private static bool IsInjectedUserBlock(GrokUpdate update) => HiddenFromScrollback(update) == true;

    private static bool? HiddenFromScrollback(GrokUpdate update)
    {
        var updateMeta = Json.Obj(update.Payload["_meta"]);
        return Json.BoolOf(updateMeta, "hideFromScrollback")
               ?? Json.BoolOf(update.Meta, "hideFromScrollback");
    }

    /// <summary>回合内会产生流式 / 工具 / 计划帧的更新类型（用于刷新 wake 锁存的静默时限）。</summary>
    private static bool IsTurnFrame(GrokUpdateKind kind) => kind is
        GrokUpdateKind.UserMessageChunk or GrokUpdateKind.AgentMessageChunk
        or GrokUpdateKind.AgentThoughtChunk or GrokUpdateKind.ToolCall
        or GrokUpdateKind.ToolCallUpdate or GrokUpdateKind.Plan;

    /// <summary>合成 prompt 的 id 前缀（ChatACP <c>SYNTHETIC_PROMPT_PREFIXES</c>，实测 grok shell 同口径）。</summary>
    private static readonly string[] SyntheticPromptPrefixes =
    [
        "task-completed-", "subagent-completed-", "workflow-completed-", "parent-agent-message-",
        "parent-message-", "notifications-", "goal-summary-", "goal-classifier-nudge-",
        "scheduler-fired-", "plan-resume-",
    ];

    private static bool IsSyntheticPromptId(string promptId) =>
        SyntheticPromptPrefixes.Any(p => promptId.StartsWith(p, StringComparison.Ordinal));

    /// <summary>回合终态的 prompt_id（<c>prompt_id</c> 与 <c>promptId</c> 两种写法都收）。</summary>
    private static string? PromptIdOf(JsonObject? terminal) =>
        Json.StrOf(terminal, "prompt_id") ?? Json.StrOf(terminal, "promptId");

    /// <summary>用户块携带的 promptId：<c>GrokUpdate.Payload</c> 即内层 update，先读内层 <c>_meta</c>，再读外层。</summary>
    private static string? PromptIdOf(GrokUpdate update) =>
        Json.StrOf(Json.Obj(update.Payload["_meta"]), "promptId") ?? Json.StrOf(update.Meta, "promptId");

    /// <summary>
    /// agent 自发回合（后台任务 auto-wake、其他订阅者的 prompt）的锁存（ChatACP <c>wakeTurnId</c> 口径）：
    /// 客户端没有对应的 prompt 请求，因此不占回合槽，而是在沿用 <see cref="SessionRuntime.Busy"/> 的
    /// 独立锁存上计入忙碌态；该回合的 <c>turn_completed</c> 按 promptId 由
    /// <see cref="ReleaseWakeTurn"/> 释放。注入块在本端回合在飞时也照常认领。
    /// </summary>
    private void AdoptWakeTurn(GrokUpdate update, SessionRuntime runtime)
    {
        if (runtime.Replaying) return;
        var id = PromptIdOf(update);
        runtime.WakeTurnId = string.IsNullOrEmpty(id) ? "injected" + runtime.NextWakeTurnSeq() : id;
        StartWakeHoldTimer(runtime);
        runtime.StatusPill = "Working";
        runtime.StatusText = "Working";
        runtime.StatusState = "running";
        if (IsTargetActive(runtime)) ApplyRuntimeStatus(runtime);
        OnTurnBusyChanged(runtime);
    }

    /// <summary>
    /// Wake 回合收尾：终态 prompt_id 与锁存一致（或为合成前缀 / 缺失）时清锁存；
    /// 其他回合的 <c>turn_completed</c> 不触碰锁存。锁存清空且回合槽空闲后状态回 Ready 并排空队列。
    /// </summary>
    private void ReleaseWakeTurn(SessionRuntime runtime, string? promptId, string? stopReason)
    {
        var id = runtime.WakeTurnId;
        if (id is null) return;
        if (!string.IsNullOrEmpty(promptId) && promptId != id && !IsSyntheticPromptId(promptId)) return;
        runtime.ClearWakeTurn();
        DisarmWakeHold(runtime);
        if (!runtime.Busy)
        {
            runtime.StatusPill = "Ready";
            runtime.StatusText = stopReason is { Length: > 0 } ? $"Turn finished ({stopReason})" : "Turn finished";
            runtime.StatusState = "ready";
            if (IsTargetActive(runtime)) ApplyRuntimeStatus(runtime);
        }
        OnTurnBusyChanged(runtime);
        if (!runtime.Busy) DrainQueueObserved(runtime);
    }

    /// <summary>wake 锁存无帧更新的兜底时长：对齐 ChatACP 的 15 分钟 wake hold。</summary>
    private const long WakeHoldIdleMs = 15 * 60 * 1000;

    /// <summary>每个会话的 wake 兜底定时器：键与回调都只持弱引用，不延长已丢弃会话的生命。</summary>
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<SessionRuntime, System.Threading.Timer>
        _wakeHoldTimers = new();

    private void StartWakeHoldTimer(SessionRuntime runtime)
    {
        DisarmWakeHold(runtime);
        var weak = new WeakReference<SessionRuntime>(runtime);
        var timer = new System.Threading.Timer(_ =>
        {
            if (!weak.TryGetTarget(out var target)) return;
            try { Post(() => ExpireWakeHold(target)); }
            catch (Exception) { /* 窗口已关闭 */ }
        }, null, WakeHoldIdleMs, Timeout.Infinite);
        _wakeHoldTimers.Add(runtime, timer);
    }

    private void DisarmWakeHold(SessionRuntime runtime)
    {
        if (!_wakeHoldTimers.TryGetValue(runtime, out var timer)) return;
        _wakeHoldTimers.Remove(runtime);
        timer.Dispose();
    }

    /// <summary>兜底：wake 回合长时间没有帧（终态丢失 / 连接中断）时释放锁存，避免停止键永久停在运行态。</summary>
    private void ExpireWakeHold(SessionRuntime runtime)
    {
        DisarmWakeHold(runtime);
        if (runtime.WakeTurnId is null) return;
        // 期间有帧到达：重新计时。锁存本身已把 seen 推到最近一帧之后。
        if (Environment.TickCount64 - runtime.WakeTurnSeenTicks < WakeHoldIdleMs)
        {
            StartWakeHoldTimer(runtime);
            return;
        }
        AddLog($"[wake] {runtime.LocalId} 自回合长时间无更新，释放运行态", "agent");
        ReleaseWakeTurn(runtime, promptId: null, stopReason: "hold-expired");
    }

    /// <summary>测试缝：直接跑一次 wake 兜底检查。</summary>
    internal void ExpireWakeHoldForTest(SessionRuntime runtime) => ExpireWakeHold(runtime);

    private void UpsertTool(GrokUpdate update, bool isUpdate, SessionRuntime runtime)
    {
        var call = update.ToolCall;
        if (call is null) return;
        var id = call.ToolCallId ?? Guid.NewGuid().ToString();

        // 工具调用打断流式段：正文与思考都到此收束，工具行之后的分片另起气泡
        // （ChatACP 在 tool_call / tool_call_update 上都把两个 stream id 置空）。
        // 例外：对已有工具行的 patch 更新不切段（V2.1，ChatACP `e441936`）。
        var isPatch = isUpdate && runtime.ToolRows.ContainsKey(id);
        if (!isPatch)
        {
            CloseSegmentCore(runtime);
        }
        else
        {
            // 取证（V2.1）：patch 更新确实没有再切段。
            Coax.Desktop.Services.StartTrace.Mark($"tool.patch noclose id={id} kind={call.Kind}");
        }

        if (!runtime.ToolRows.TryGetValue(id, out var row))
        {
            row = TranscriptProjection.CreateToolRow(call, id, update.Meta);
            HookToolRow(row, Cwd);
            runtime.ToolRows[id] = row;
            runtime.Rows.Add(row);
        }

        var replay = IsTargetReplaying(runtime);
        var statusChanged = call.Status is { Length: > 0 } incomingStatus && row.Status != incomingStatus;
        TranscriptProjection.ApplyToolCall(row, call, isUpdate, allowTitleFromUpdate: !replay, update.Meta);

        // 运行页与气泡共用同一条命令的条目：描述只在 _meta 里时回填给注册表，两处名字保持同一口径。
        if (TranscriptProjection.IsTerminalTool(call)
            && TranscriptProjection.ToolDescriptionOf(call, update.Meta) is { } toolDescription
            && TranscriptProjection.ToolCommandOf(call) is { } toolCommand)
        {
            AgentTerminals.DescribeRunning(toolCommand, toolDescription);
        }

        // 需求 2：结果统一解析（diff → rawOutput → content text → rawInput），
        // 同时喂路径、输出段、Diff 段、最近读取基线与写盘台账。
        var result = GrokToolResult.Parse(call);
        ApplyGrokToolResult(row, result, isUpdate, runtime);

        // 完成 / 失败会改写折叠态（read 收起）：独立出来的成员要重新并回相邻动词组。
        if (statusChanged && (row.IsCompleted || row.IsFailed) && !runtime.Replaying)
            NormalizeDisplayRuns(runtime.DisplayRows, runtime);

        // 回放期间不逐条重建轨迹：RefreshTrajectory 每次都遍历全部行，1 万多次工具更新
        // 乘上不断增长的行数就是 O(n²)，正是载入时 UI 卡死的来源。收尾时统一重建一次。
        if (IsTargetActive(runtime) && !replay)
        {
            RefreshTrajectory();
            RequestFollow(runtime);
        }
    }

    // ── C13：工具调用轨迹（按会话流顺序列出每次工具调用的时刻/类别/状态/目标）──

    /// <summary>
    /// 需求 2：把 Grok 工具结果接到会话流与台账。
    /// 路径进 Quick Open，diff 进「修改」段，正文进输出段（完整正文留在 <see cref="ToolRow.ReadFullOutputAsync"/>），
    /// read 结果播种最近读取基线，write / edit 完成后记一条 observed 台账。
    /// 行的形状（Diff / Output / 图片 / 行区间）与 Worker 面板共用 <see cref="TranscriptProjection"/>。
    /// </summary>
    private void ApplyGrokToolResult(ToolRow row, GrokToolResult result, bool isUpdate, SessionRuntime runtime)
    {
        var changes = ChangeTrackerFor(runtime);
        // 历史回放只重建展示：不把旧会话的读 / 写回灌到当前工作区的索引与台账。
        var replay = IsTargetReplaying(runtime);
        var absolute = "";
        // 最终 tool_call_update 常只带 content、没有 rawInput：路径沿用这条工具行在建行时记下的。
        var toolPath = result.Path is { Length: > 0 } fromResult ? fromResult : row.Path;
        if (toolPath.Length > 0)
        {
            try { absolute = ResolveToolPath(toolPath, Cwd); }
            catch (Exception) { absolute = toolPath; }
            if (!replay && result.Operation is GrokToolOperation.Read or GrokToolOperation.Edit
                or GrokToolOperation.Write or GrokToolOperation.List or GrokToolOperation.Search)
            {
                try { QuickOpenService.Touch(Cwd, absolute); } catch (Exception) { /* 索引失败不影响工具行 */ }
            }
        }

        // 检索 / 列目录的命中列表：把结果里出现的文件路径也喂给 Quick Open（结果侧已限 200 条）。
        if (!replay && result.Locations.Count > 0)
        {
            foreach (var hit in result.Locations.Take(200))
            {
                string full;
                try { full = ResolveToolPath(hit, Cwd); }
                catch (Exception) { continue; }
                try { QuickOpenService.Touch(Cwd, full); } catch (Exception) { /* 索引失败不影响工具行 */ }
            }
        }

        var shape = TranscriptProjection.ApplyResult(row, result, isUpdate, absolute);
        if (absolute.Length == 0) return;

        if (result.Operation == GrokToolOperation.Read)
        {
            if (shape.HasReadBaseline && !replay) changes.NoteRead(absolute, shape.ReadBaseline);
            return;
        }

        if (!replay && result.Operation is GrokToolOperation.Write or GrokToolOperation.Edit
            && (row.IsCompleted || row.IsFailed))
        {
            RecordToolWrite(changes, row, result, absolute, runtime);
        }
    }

    /// <summary>工具结果所属工作区的台账：后台会话的结果进它自己的工作区，不串到前台。</summary>
    private ChangeTracker ChangeTrackerFor(SessionRuntime runtime) =>
        runtime.Workspace?.Runtime?.Changes ?? _changes;

    /// <summary>与台账同源的回合快照：写前整文基线取本轮发送时的 base。</summary>
    private TurnHistoryService TurnHistoryFor(SessionRuntime runtime) =>
        runtime.Workspace?.Runtime?.TurnHistory ?? Runtime.TurnHistory;

    /// <summary>本轮发送时拍的 base 提交；没有基线时为空（服务回退到最近一次提交）。</summary>
    private string TurnBaseFor(SessionRuntime runtime) =>
        runtime.TurnBaseline?.BaseCommit ?? "";

    /// <summary>工具结果的写盘台账：优先用最近读取 / 上一条目基线，其次是 rawInput 与磁盘回读。</summary>
    private void RecordToolWrite(ChangeTracker changes, ToolRow row, GrokToolResult result, string absolute,
        SessionRuntime runtime)
    {
        var before = changes.BaselineOf(absolute) ?? row.ResultBaseline;
        if (before is null && IsInsideWorkspace(changes, absolute))
        {
            // 写前整文由本轮的 base 快照提供；git 读取放后台，回来后回 UI 线程记账。
            _ = RecordToolWriteFromSnapshotAsync(changes, row, result, absolute, TurnBaseFor(runtime), runtime);
            return;
        }
        FinishToolWrite(changes, row, result, absolute, before, runtime);
    }

    private async Task RecordToolWriteFromSnapshotAsync(ChangeTracker changes, ToolRow row, GrokToolResult result,
        string absolute, string commit, SessionRuntime runtime)
    {
        string? before = null;
        try
        {
            before = await TurnHistoryFor(runtime).BaselineOfFileAsync(absolute, commit).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 快照不可用（非 Git 工作区 / 文件被跳过）时按「无基线」记账。
        }
        Post(() => FinishToolWrite(changes, row, result, absolute, before, runtime));
    }

    private void FinishToolWrite(ChangeTracker changes, ToolRow row, GrokToolResult result, string absolute,
        string? before, SessionRuntime runtime)
    {
        // 右栏优先读磁盘：Grok 直接写盘，结果里的 content / diff 只是意图，
        // 实际编码、换行与后处理以磁盘为准；读不到时才退回计算结果与结果正文。
        var computed = result.Operation == GrokToolOperation.Edit && before is { } baseline
            ? ApplyDiffs(baseline, result.Diffs)
            : null;
        var after = TryReadText(absolute) ?? computed ?? result.After;
        if (after is null) return;

        var inside = IsInsideWorkspace(changes, absolute);
        var source = result.Operation == GrokToolOperation.Edit ? "grok edit" : "grok write";
        if (!inside) source += " (outside workspace)";
        var entry = changes.RecordObserved(absolute, before, after, source, outsideWorkspace: !inside);
        row.ResultBaseline = before;
        row.ResultSource = entry.SourceNote.Length > 0 ? entry.SourceNote : source;
        if (IsTargetActive(runtime))
        {
            OnPropertyChanged(nameof(HasChanges));
            OnPropertyChanged(nameof(ChangeTitle));
        }
        AddLog($"工具写盘 {entry.FileName} (+{entry.Added} -{entry.Removed})", "write");
    }

    private static bool IsInsideWorkspace(ChangeTracker changes, string absolute)
    {
        try
        {
            var root = changes.Cwd.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return Path.GetFullPath(absolute).StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>把 hunk 级 oldText/newText 逐块应用回整文件基线；有一块对不上就放弃。</summary>
    private static string? ApplyDiffs(string baseline, IReadOnlyList<GrokToolDiff> diffs)
    {
        if (diffs.Count == 0 || baseline.Length > MaxObservedToolBytes) return null;
        var text = baseline;
        foreach (var diff in diffs)
        {
            if (diff.Before is not { Length: > 0 } before || diff.After is not { } after) return null;
            var index = text.IndexOf(before, StringComparison.Ordinal);
            if (index < 0) return null;
            text = string.Concat(text.AsSpan(0, index), after, text.AsSpan(index + before.Length));
        }
        return text;
    }

    private static string? TryReadText(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length <= MaxObservedToolBytes ? File.ReadAllText(path) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>工具观测路径的读盘 / diff 上限：再大只保留条目与查看入口。</summary>
    private const long MaxObservedToolBytes = 8L * 1024 * 1024;

    /// <summary>工具正文超限截断：单行上限之外再给工具输入 / 输出一个可见的字符上限。</summary>
    private static string CapToolBody(string text) => TranscriptProjection.CapBody(text);

    public ObservableCollection<TrajectoryRow> Trajectory { get; } = [];

    /// <summary>
    /// 中栏页头第二个页签：工具调用时间线（dsh 会话头的 Chat / Trajectory）。页面本身复用
    /// <see cref="Trajectory"/> 的投影，不另建一份数据。
    /// </summary>
    [ObservableProperty]
    private bool _showTrajectoryView;

    public bool ShowChatView => !ShowTrajectoryView;

    partial void OnShowTrajectoryViewChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowChatView));
        // 打开时补一次重建：隐藏期间的更新只记账（_trajectoryDirty），列表停在旧快照上。
        if (value) FlushTrajectoryIfDirty();
    }

    [RelayCommand]
    private void ShowChatTab() => ShowTrajectoryView = false;

    [RelayCommand]
    private void ShowTrajectoryTab() => ShowTrajectoryView = true;


    public bool HasTrajectory => Trajectory.Count > 0;

    public string TrajectoryCountText => $"{Trajectory.Count} tool calls";

    /// <summary>轨迹列表当前是否有人看：中栏 Trajectory 页签。</summary>
    private bool TrajectoryOnScreen => ShowTrajectoryView;

    /// <summary>视图不可见期间来过工具更新：切回轨迹时补一次重建，避免看到旧快照。</summary>
    private bool _trajectoryDirty;

    /// <summary>上次投影进 <see cref="Trajectory"/> 的工具行（与集合逐项对齐，用于增量对比）。</summary>
    private readonly List<ToolRow> _trajectoryTools = [];

    /// <summary>
    /// 轨迹增量刷新：按行序对比上次的快照，只改变化的条目、只追加新条目。
    /// 之前每次都 Clear + 全量 Add，工具输出一分片就整表重建一次，长回合里这是可见的卡顿来源。
    /// </summary>
    public void RefreshTrajectory(bool force = false)
    {
        // 看不见的轨迹不值得每来一条工具更新就清表重填：回放外的大会话里这就是 O(n²) 的来源。
        if (!force && !TrajectoryOnScreen)
        {
            _trajectoryDirty = true;
            // 隐藏期间不保留对工具行的引用（工具段正文可能很大，行随时会被上限裁掉）：
            // 下次显示时整表重建一次。
            if (_trajectoryTools.Count > 0)
            {
                _trajectoryTools.Clear();
                Trajectory.Clear();
            }
            return;
        }
        _trajectoryDirty = false;

        if (StartTrace.Enabled) StartTrace.Mark($"traj.begin rows={Rows.Count} have={Trajectory.Count}");
        var index = 0;
        foreach (var row in Rows)
        {
            if (row is not ToolRow tool) continue;
            if (index < _trajectoryTools.Count && index < Trajectory.Count
                && ReferenceEquals(_trajectoryTools[index], tool))
            {
                var existing = Trajectory[index];
                if (existing.Title != tool.Title || existing.Kind != tool.KindTag
                    || existing.Status != tool.Status || existing.Path != tool.Path)
                {
                    Trajectory[index] = ProjectTrajectory(tool);
                }
            }
            else if (index >= _trajectoryTools.Count)
            {
                Trajectory.Add(ProjectTrajectory(tool));
                _trajectoryTools.Add(tool);
            }
            else
            {
                // 窗口头被裁掉 / 换了会话：从这里起整段重投影（只发生一次）。
                RebuildTrajectoryFrom(index);
                break;
            }

            index++;
        }

        if (_trajectoryTools.Count > index)
        {
            _trajectoryTools.RemoveRange(index, _trajectoryTools.Count - index);
            while (Trajectory.Count > index) Trajectory.RemoveAt(Trajectory.Count - 1);
        }

        OnPropertyChanged(nameof(HasTrajectory));
        OnPropertyChanged(nameof(TrajectoryCountText));
        if (StartTrace.Enabled) StartTrace.Mark($"traj.end n={Trajectory.Count}");
    }

    private static TrajectoryRow ProjectTrajectory(ToolRow tool) => new(
        tool.StartedAt.ToString("HH:mm:ss"),
        tool.Title,
        tool.KindTag,
        tool.Status,
        tool.Path);

    /// <summary>关卡（行被上限裁掉）时同步摘掉轨迹里的对应条目，快照不再持有已释放的工具行。</summary>
    private void DropTrajectoryEntry(TranscriptRow row)
    {
        if (row is not ToolRow tool) return;
        // 上限裁剪总是删最旧的行：命中的通常是轨迹快照的第一条，省掉一次全表查找。
        var index = _trajectoryTools.Count > 0 && ReferenceEquals(_trajectoryTools[0], tool)
            ? 0
            : _trajectoryTools.IndexOf(tool);
        if (index < 0) return;
        _trajectoryTools.RemoveAt(index);
        if (index < Trajectory.Count) Trajectory.RemoveAt(index);
        OnPropertyChanged(nameof(HasTrajectory));
        OnPropertyChanged(nameof(TrajectoryCountText));
    }

    /// <summary>从第 <paramref name="index"/> 条工具行起重投影尾巴（会话切换 / 头部被裁时用）。</summary>
    private void RebuildTrajectoryFrom(int index)
    {
        _trajectoryTools.RemoveRange(index, _trajectoryTools.Count - index);
        while (Trajectory.Count > index) Trajectory.RemoveAt(Trajectory.Count - 1);
        var at = 0;
        foreach (var row in Rows)
        {
            if (row is not ToolRow tool) continue;
            if (at++ < index) continue;
            Trajectory.Add(ProjectTrajectory(tool));
            _trajectoryTools.Add(tool);
        }
    }

    /// <summary>轨迹重新可见时补一次强制重建；隐藏期间没来过更新、或现在还看不见，都先不动。</summary>
    private void FlushTrajectoryIfDirty()
    {
        if (_trajectoryDirty && TrajectoryOnScreen) RefreshTrajectory(force: true);
    }

    private void ApplyPlan(JsonObject payload, SessionRuntime runtime)
    {
        if (payload["entries"] is not JsonArray entries) return;
        // 计划更新是输出段边界（ChatACP planUpdate 递增 streamSeg）：后续分片另起气泡与思考行。
        CloseSegmentCore(runtime);
        var list = new List<PlanEntryViewModel>();
        foreach (var item in entries.OfType<JsonObject>())
        {
            list.Add(new PlanEntryViewModel(
                Json.StrOf(item, "content") ?? "",
                Json.StrOf(item, "status") ?? "pending",
                Json.StrOf(item, "priority") ?? "medium"));
        }
        // 会话流里也留一份清单：ChatACP 同时有 .plan-row 与右上角悬浮胶囊两种呈现。
        // agent 连发 planUpdate 时原地刷新同一行（V3.8，ChatACP `1171876`）：位置与高度都不抖。
        // 胶囊与计划行共用同一批条目对象，Goal 行的 cancelled 切换因此直接反映到气泡（V3.7）。
        PlanRow target;
        if (runtime.Rows.LastOrDefault(r => r is PlanRow) is PlanRow existing)
        {
            existing.Update(list);
            target = existing;
        }
        else
        {
            target = new PlanRow(list);
            runtime.Rows.Add(target);
        }

        runtime.PlanEntries = target.Entries;
        runtime.PlanSummary = $"Plan {target.DoneCount}/{target.TotalCount}";
        if (IsTargetActive(runtime))
        {
            PlanEntries = runtime.PlanEntries;
            PlanSummary = runtime.PlanSummary;
            NotifyGoalChanged();
        }
    }

    /// <summary>
    /// agent 推来的可用命令表：先落到「这次更新所属的会话」自己的清单，再决定要不要投影到窗口级
    /// <see cref="Commands"/>。并行会话各自推表时互不覆盖，切回来时看到的是自己那份。
    /// </summary>
    private void ApplyCommands(IReadOnlyList<JsonObject> commands, SessionRuntime runtime)
    {
        var parsed = new List<CommandItem>();
        foreach (var c in commands)
        {
            var name = Json.StrOf(c, "name");
            if (string.IsNullOrEmpty(name)) continue;
            parsed.Add(new CommandItem(name!, Json.StrOf(c, "description") ?? "", "agent"));
        }
        runtime.Commands.Clear();
        runtime.Commands.AddRange(parsed);
        if (!IsTargetActive(runtime)) return;
        ProjectCommands(parsed);
    }

    /// <summary>把某条会话存下的命令表投影到窗口级 palette（切会话 / 切工作区时调用）。</summary>
    private void ProjectCommands(IReadOnlyList<CommandItem> commands)
    {
        Commands.Clear();
        foreach (var c in commands) Commands.Add(c);
        Composer.SetAgentCommands(commands);
        RefreshPaletteHits();
    }

    // ───────────────────────────── 权限与提问 ─────────────────────────────

    /// <summary>自动批准档位下代替用户做出的选择（allow_once 优先）。</summary>
    private static string? AutoOptionId(GrokPermissionRequest request) =>
        request.Options.FirstOrDefault(o =>
            string.Equals(o.Kind, "allow_once", StringComparison.OrdinalIgnoreCase))?.OptionId
        ?? request.Options.FirstOrDefault()?.OptionId;

    /// <summary>自动拒绝时选 reject 选项；没有拒绝项则返回 null（按取消处理）。</summary>
    private static string? RejectOptionId(GrokPermissionRequest request) =>
        request.Options.FirstOrDefault(o =>
            (o.Kind ?? "").StartsWith("reject", StringComparison.OrdinalIgnoreCase))?.OptionId;

    /// <summary>策略匹配的候选：工具标题、工具类别、_meta 里的目标路径。</summary>
    private static (string Title, string? Kind, string? Path) PermissionCandidates(GrokPermissionRequest request)
    {
        var title = Json.StrOf(request.ToolCall, "title") ?? "Tool call";
        var kind = Json.StrOf(request.ToolCall, "kind");
        var metaObject = Json.Obj(request.ToolCall["_meta"])?["x.ai/tool"] as JsonObject;
        var path = metaObject?["input"] is JsonObject input ? Json.StrOf(input, "path") : null;
        return (title, kind, path);
    }

    /// <summary>对外的策略判定入口（设置页与取证共用同一份匹配逻辑）。</summary>
    public (string Verdict, string Reason) ExplainPermission(string title, string? kind, string? path)
    {
        var (verdict, reason) = _confirmPolicy.Explain(title, kind, path);
        return (verdict.ToString().ToLowerInvariant(), reason);
    }

    private void ShowPermissionCard(SessionRuntime runtime, GrokPermissionRequest request)
    {
        var (title, kind, path) = PermissionCandidates(request);
        var (verdict, reason) = _confirmPolicy.Explain(title, kind, path);
        var forcedAsk = reason.StartsWith("ask:", StringComparison.Ordinal);

        var options = request.Options.Select(o =>
            new PermissionOptionViewModel(o.OptionId, o.Name ?? o.OptionId, o.Kind ?? ""));

        string? auto = verdict switch
        {
            ConfirmVerdict.Deny => RejectOptionId(request),
            ConfirmVerdict.Allow => AutoOptionId(request),
            _ when forcedAsk => null,
            _ => ApprovalAskMode ? null : AutoOptionId(request),
        };
        var autoChosen = auto is null ? null : request.Options.FirstOrDefault(o => o.OptionId == auto);
        var detail = verdict switch
        {
            ConfirmVerdict.Deny => $"Approval policy matched {reason}; denied automatically.",
            ConfirmVerdict.Allow => $"Approval policy matched {reason}; allowed automatically.",
            _ when forcedAsk => $"Approval policy requires confirmation ({reason}).",
            _ => ApprovalAskMode ? "This tool requests permission confirmation." : "Handled by the auto-approve mode (switch to ask mode in Settings).",
        };
        // 卡片固定落在发起请求的那条会话流里：后台会话 / 后台工作区的审批不会写进当前 Rows。
        var row = new PermissionCardRow(title, detail, path, options,
            (r, optionId) => ResolvePermissionCard(runtime, r, optionId));
        // 自动档位下直接落定为已决，卡片只作审计记录，不再显示可点选项。
        if (auto is not null)
        {
            row.IsResolved = true;
            row.ResolvedText = (verdict == ConfirmVerdict.Deny ? "Auto-denied: " : "Auto-approved: ") +
                               (autoChosen?.Name ?? auto);
        }

        runtime.Rows.Add(row);
        // F3：需要用户决定的权限等待进入统一注意力收件箱（自动档位只留审计记录）。
        if (auto is null) NotifyAttention(runtime, "permission");
        // 自动交互内容交给普通新尾行链路（OnRowsChanged → RequestNewTail）：跟随态追底，
        // 浏览态只累计未读，不改变阅读位置。
        // 未读按当前显示表面判定：Super 表面下工作区会话都在后台。
        if (!ReferenceEquals(runtime, ChatSurface)) runtime.Unread++;
    }

    private void ResolvePermissionCard(SessionRuntime runtime, PermissionCardRow row, string? optionId)
    {
        row.IsResolved = true;
        var chosen = row.Options.FirstOrDefault(o => o.OptionId == optionId);
        row.ResolvedText = chosen is null
            ? "Cancelled"
            : (chosen.IsReject ? "Rejected" : "Allowed") + ": " + chosen.Name;
        if (runtime.PendingPermissions.TryGetValue(row.Title, out var tcs))
        {
            runtime.PendingPermissions.TryRemove(row.Title, out _);
            tcs.TrySetResult(optionId);
        }
    }

    /// <summary>
    /// leader 的 <c>interaction_resolved</c> / cancelAll：关闭本地卡片并让挂起的选择以取消结算。
    /// 会话层已经把这次交互的 JSON-RPC 回包吞掉，这里不能再发第二次应答。
    /// </summary>
    private void DismissInteractionCard(SessionRuntime runtime, string? toolCallId)
    {
        if (!string.IsNullOrEmpty(toolCallId) &&
            runtime.PendingInteractionCards.Remove(toolCallId, out var dismiss))
        {
            try { dismiss(); }
            catch (Exception ex) { AddLog("关闭交互卡失败：" + ex.Message, "agent"); }
        }
        else
        {
            foreach (var key in runtime.PendingInteractionCards.Keys.ToArray())
            {
                if (runtime.PendingInteractionCards.Remove(key, out var cancel))
                {
                    try { cancel(); } catch (Exception) { /* 已结算 */ }
                }
            }
        }

        foreach (var row in runtime.Rows.OfType<PermissionCardRow>().Where(r => !r.IsResolved).ToArray())
        {
            row.IsResolved = true;
            row.ResolvedText = "Handled in another window";
        }
        foreach (var row in runtime.Rows.OfType<ElicitationCardRow>().Where(r => !r.IsResolved).ToArray())
        {
            row.IsResolved = true;
            row.ResolvedText = "Handled in another window";
            // 被别的窗口接管 / 取消时，本窗口已填但未提交的内容同样不能丢（只对活动会话回灌草稿，
            // 后台会话的用户看不到这行提示，回灌会把别人的草稿冲掉）。
            if (ReferenceEquals(runtime, _activeSession)) StashElicitationAnswers(row);
        }
    }

    private async Task<string?> RequestPermissionAsync(SessionRuntime runtime, GrokPermissionRequest request)
    {
        var (title, kind, path) = PermissionCandidates(request);
        var (verdict, reason) = _confirmPolicy.Explain(title, kind, path);

        if (verdict == ConfirmVerdict.Deny)
        {
            Post(() => AddLog($"权限自动拒绝：{title}（{reason}）", "permission"));
            return RejectOptionId(request);
        }

        if (verdict == ConfirmVerdict.Allow)
        {
            Post(() => AddLog($"权限自动允许：{title}（{reason}）", "permission"));
            return AutoOptionId(request);
        }

        // ask 规则命中时即使处在自动批准档位也要等用户；未命中任何规则才沿用档位。
        if (!ApprovalAskMode && !reason.StartsWith("ask:", StringComparison.Ordinal)) return AutoOptionId(request);

        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.PendingPermissions[title] = tcs;
        // F3：串行权限选择路径同样汇总到注意力收件箱，侧栏徽标与任务栏闪烁共用。
        Post(() => NotifyAttention(runtime, "permission"));
        var toolCallId = request.ToolCallId;
        if (toolCallId is { Length: > 0 })
        {
            runtime.PendingInteractionCards[toolCallId] = () => tcs.TrySetResult(null);
        }
        try
        {
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            if (toolCallId is { Length: > 0 })
                runtime.PendingInteractionCards.Remove(toolCallId);
            runtime.PendingPermissions.TryRemove(title, out _);
            // F3：这条权限等待已经结算；没有其他待决权限时把会话条目从收件箱移除。
            if (runtime.PendingPermissions.IsEmpty)
                Post(() => _attention.Dismiss(runtime.Workspace?.Cwd ?? "", runtime.LocalId));
        }
    }

    private async Task<JsonObject> RequestElicitationAsync(SessionRuntime runtime, JsonObject parameters,
        TimeSpan? timeout = null)
    {
        var fields = ParseElicitationFields(parameters);
        var message = Json.StrOf(parameters, "message") ?? "More input required";
        var mode = Json.StrOf(parameters, "mode") ?? "form";

        if (Program.AutoElicitSeconds > 0)
        {
            // 取证钩子：自动化轮里让表单可见若干秒后自动提交，避免回合永久挂起。
            var delay = TimeSpan.FromSeconds(Program.AutoElicitSeconds);
            var pending = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
            Post(() =>
            {
                var row = new ElicitationCardRow(message, mode, fields, (r, action, answers) =>
                {
                    r.IsResolved = true;
                    r.ResolvedText = action == "accept" ? "Submitted (auto)" : "Done: " + action;
                    pending.TrySetResult(action == "accept"
                        ? new JsonObject { ["action"] = "accept", ["content"] = ToJson(answers) }
                        : new JsonObject { ["action"] = action });
                });
                // 表单写进发起请求的会话流；后台会话的 elicitation 不落到当前 Rows。
                runtime.Rows.Add(row);
                // 同 ShowPermissionCard：自动表单只走新尾行链路，浏览态不拽底。
                if (!ReferenceEquals(runtime, ChatSurface)) runtime.Unread++;
                _ = Task.Delay(delay).ContinueWith(_ => Post(() => row.SubmitCommand.Execute(null)));
            });
            return await pending.Task.ConfigureAwait(false);
        }

        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        var toolCallId = Json.StrOf(parameters, "toolCallId") ?? Json.StrOf(parameters, "tool_call_id")
            ?? Json.StrOf(Json.Obj(parameters["params"]) ?? new JsonObject(), "toolCallId");
        // 卡片实例要在「提前关闭」的结算路径里拿得到：那条路径不走 respond 回调。
        ElicitationCardRow? card = null;
        if (toolCallId is { Length: > 0 })
        {
            runtime.PendingInteractionCards[toolCallId] = () =>
            {
                // 卡片被提前关闭（切换会话 / 请求被接管）：先把已填内容暂存回草稿，再结算为 cancel。
                if (card is { } pending) Post(() => StashElicitationAnswers(pending));
                tcs.TrySetResult(new JsonObject { ["action"] = "cancel" });
            };
        }
        Post(() =>
        {
            var row = new ElicitationCardRow(message, mode, fields, (r, action, answers) =>
            {
                r.IsResolved = true;
                r.ResolvedText = action == "accept" ? "Submitted" : action == "decline" ? "Declined" : "Cancelled";
                // 未提交（拒绝 / 取消）但已填内容：暂存到输入卡，避免用户重填（dsh 0.3.0-rc.1 同类修复）。
                if (action != "accept") StashElicitationAnswers(r);
                tcs.TrySetResult(action == "accept"
                    ? new JsonObject { ["action"] = "accept", ["content"] = ToJson(answers) }
                    : new JsonObject { ["action"] = action });
            });
            card = row;
            runtime.Rows.Add(row);
            // 同 ShowPermissionCard：自动表单只走新尾行链路，浏览态不拽底。
            if (!ReferenceEquals(runtime, ChatSurface)) runtime.Unread++;
        });
        // 提问卡超时（ChatACP ASK_TIMEOUT_MS 同口径）：到点按 cancel 收尾，卡片标 Timed out，回合不永挂。
        CancellationTokenSource? timeoutCts = null;
        if (timeout is { } limit)
        {
            timeoutCts = new CancellationTokenSource();
            var timeoutToken = timeoutCts.Token;
            _ = Task.Delay(limit, timeoutToken).ContinueWith(delay =>
            {
                if (delay.IsCanceled) return;
                Post(() =>
                {
                    if (card is not { IsResolved: false } timedOut) return;
                    timedOut.IsResolved = true;
                    timedOut.ResolvedText = "Timed out";
                    tcs.TrySetResult(new JsonObject { ["action"] = "cancel" });
                });
            }, TaskScheduler.Default);
        }
        try
        {
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            if (timeoutCts is not null)
            {
                timeoutCts.Cancel();
                timeoutCts.Dispose();
            }
            if (toolCallId is { Length: > 0 })
                runtime.PendingInteractionCards.Remove(toolCallId);
        }
    }

    /// <summary>
    /// 未提交就结束的提问卡片：把已填内容暂存回输入卡草稿。
    /// 对应 dsh 0.3.0-rc.1「提问卡片提前关闭时已填写的答案丢失 … 丢失内容暂存至草稿框」；
    /// 这里只做提问卡片这一半（排队消息的丢失由队列编辑入口负责）。
    /// </summary>
    private void StashElicitationAnswers(ElicitationCardRow row)
    {
        var answered = row.Fields.Where(field => field.HasAnswer).ToList();
        if (answered.Count == 0) return;
        var builder = new StringBuilder();
        builder.Append("(Draft question below; edit before sending)");
        foreach (var field in answered)
        {
            var text = field.Value switch
            {
                null => "",
                string value => value,
                bool value => value ? "Yes" : "No",
                System.Collections.IEnumerable list => string.Join("、",
                    list.Cast<object?>().Select(item => item?.ToString() ?? "")),
                var value => value.ToString() ?? "",
            };
            if (string.IsNullOrWhiteSpace(text)) continue;
            builder.Append('\n').Append("- ").Append(field.Title).Append("：").Append(text.Trim());
        }
        Composer.AppendDraftBlock(builder.ToString());
        ShowToast("Saved the unanswered questions to the composer");
    }

    /// <summary>审批卡里展示的计划摘要上限（对齐 ChatACP <c>PLAN_EXCERPT_CHARS</c>）。</summary>
    private const int ExitPlanExcerptChars = 1_500;

    /// <summary>
    /// grok <c>_x.ai/exit_plan_mode</c>：把计划摘要渲染成审批卡，回
    /// <c>{outcome: approved|cancelled|abandoned, feedback?}</c>。
    /// 线上有两种形状：平铺参数，或再包一层 <c>{method, params}</c>（网关形状）。
    /// </summary>
    private async Task<JsonObject> RequestExitPlanModeAsync(SessionRuntime runtime, JsonObject parameters)
    {
        var inner = Json.Obj(parameters["params"]) ?? parameters;
        var plan = Json.StrOf(inner, "planContent") ?? Json.StrOf(inner, "plan_content") ?? "";
        var excerpt = plan.Length > ExitPlanExcerptChars
            ? plan[..ExitPlanExcerptChars] + "\n…"
            : plan;
        var message = plan.Length > 0
            ? "Grok asks to exit plan mode.\n\n" + excerpt
            : "Grok asks to exit plan mode (no plan content attached).";

        // 审批卡进当前可见会话：后台会话请求时先切过去（与权限卡同一语义）。
        await ActivateForInteractionAsync(runtime).ConfigureAwait(true);

        var request = new JsonObject
        {
            ["message"] = message,
            ["mode"] = "form",
            ["requestedSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["decision"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["title"] = "Plan approval",
                        ["description"] = "Approve to continue; cancel with feedback to send it back to the model.",
                        ["oneOf"] = new JsonArray(
                            new JsonObject { ["const"] = "approved", ["title"] = "Approve plan" },
                            new JsonObject { ["const"] = "cancelled", ["title"] = "Reject" }),
                    },
                },
            },
        };

        var result = await RequestElicitationAsync(runtime, request).ConfigureAwait(true);
        var action = Json.StrOf(result, "action") ?? "cancel";
        if (action is "decline" or "cancel") return new JsonObject { ["outcome"] = "abandoned" };
        var content = Json.Obj(result["content"]) ?? new JsonObject();
        var decision = (Json.StrOf(content, "decision") ?? "").Trim();
        if (decision == "approved") return new JsonObject { ["outcome"] = "approved" };
        if (decision.Length == 0 || decision == "cancelled") return new JsonObject { ["outcome"] = "cancelled" };
        // 自定义自由文本 = 不批准并附反馈。
        return new JsonObject { ["outcome"] = "cancelled", ["feedback"] = decision };
    }

    /// <summary>
    /// grok 原生 <c>ask_user_question</c>（对齐 ChatACP <c>grokAskUser.ts</c>）：网关包裹与平铺两种
    /// wire 形态都解析，复用提问卡渲染与作答，回 <c>AskUserQuestionExtResponse</c>
    /// （accepted / cancelled / plan 模式 skip_interview）。没有可渲染的问题时回 cancelled，不挂住工具。
    /// </summary>
    private Task<JsonObject> RequestAskUserQuestionAsync(SessionRuntime runtime, JsonObject parameters) =>
        RequestAskUserQuestionCoreAsync(runtime, parameters, AskTimeout);

    /// <summary>
    /// 提问卡等待上限：默认 10 分钟（ChatACP <c>ASK_TIMEOUT_MS</c>）。
    /// <c>COAX_ASK_TIMEOUT_MS</c> 供单测 / 探针缩短等待，正式路径不设该变量。
    /// </summary>
    private static TimeSpan AskTimeout =>
        int.TryParse(Environment.GetEnvironmentVariable("COAX_ASK_TIMEOUT_MS"), out var ms) && ms > 0
            ? TimeSpan.FromMilliseconds(ms)
            : TimeSpan.FromSeconds(GrokAskUserQuestions.TimeoutSeconds);

    internal async Task<JsonObject> RequestAskUserQuestionCoreAsync(SessionRuntime runtime, JsonObject parameters,
        TimeSpan timeout)
    {
        var request = GrokAskUserQuestions.Parse(parameters);
        if (request.Questions.Count == 0) return new JsonObject { ["outcome"] = "cancelled" };
        var (elicitation, meta) = GrokAskUserQuestions.BuildElicitation(request);
        var result = await RequestElicitationAsync(runtime, elicitation, timeout).ConfigureAwait(true);
        var action = Json.StrOf(result, "action") ?? "cancel";
        return GrokAskUserQuestions.BuildResponse(meta, action, request.Mode, Json.Obj(result["content"]));
    }

    /// <summary>把请求方会话切到前台；已在 UI 线程时直接执行。</summary>
    private Task ActivateForInteractionAsync(SessionRuntime runtime)
    {
        if (ReferenceEquals(runtime, _activeSession)) return Task.CompletedTask;
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(() =>
        {
            try { if (!ReferenceEquals(runtime, _activeSession)) ActivateSession(runtime); }
            finally { tcs.TrySetResult(); }
        });
        return tcs.Task;
    }

    private static List<ElicitationFieldViewModel> ParseElicitationFields(JsonObject parameters)    {
        var fields = new List<ElicitationFieldViewModel>();
        var schema = Json.Obj(parameters["requestedSchema"]);
        var props = Json.Obj(schema?["properties"]);
        if (props is null) return fields;

        var required = new List<string>();
        if (schema?["required"] is JsonArray req)
        {
            foreach (var item in req)
            {
                if (Json.Str(item) is { } name) required.Add(name);
            }
        }

        foreach (var kv in props)
        {
            if (kv.Value is not JsonObject prop) continue;
            var fieldType = Json.StrOf(prop, "type") ?? "string";
            // JSON Schema 的 array + items.enum 就是多选；items.oneOf 同理（V3.3）。
            JsonObject choiceHost = prop;
            if (fieldType == "array" && prop["items"] is JsonObject items)
            {
                choiceHost = items;
                fieldType = "multiselect";
            }

            var choices = new List<ElicitationOptionViewModel>();
            if (choiceHost["oneOf"] is JsonArray oneOf)
            {
                foreach (var o in oneOf.OfType<JsonObject>())
                {
                    var value = Json.StrOf(o, "const") ?? Json.StrOf(o, "value") ?? "";
                    choices.Add(new ElicitationOptionViewModel(value,
                        Json.StrOf(o, "title") ?? value,
                        Json.StrOf(o, "description") ?? ""));
                }
            }
            else if (choiceHost["enum"] is JsonArray en)
            {
                foreach (var v in en)
                {
                    if (Json.Str(v) is { } s) choices.Add(new ElicitationOptionViewModel(s, s, ""));
                }
            }

            object? initial = null;
            if (prop["default"] is JsonValue dv)
            {
                if (dv.TryGetValue<bool>(out var b)) initial = b;
                else if (dv.TryGetValue<string>(out var s)) initial = s;
            }

            fields.Add(new ElicitationFieldViewModel(
                kv.Key,
                Json.StrOf(prop, "title") ?? kv.Key,
                Json.StrOf(prop, "description"),
                fieldType,
                required.Contains(kv.Key),
                choices,
                initial));
        }
        return fields;
    }

    private static JsonObject ToJson(IReadOnlyDictionary<string, object?> answers)
    {
        var o = new JsonObject();
        foreach (var kv in answers)
        {
            o[kv.Key] = kv.Value switch
            {
                null => null,
                bool b => JsonValue.Create(b),
                string s => JsonValue.Create(s),
                int i => JsonValue.Create(i),
                long l => JsonValue.Create(l),
                double d => JsonValue.Create(d),
                // 多选按数组回传（V3.3）。
                IReadOnlyList<string> many => new JsonArray([.. many.Select(v => (JsonNode?)JsonValue.Create(v))]),
                _ => JsonValue.Create(kv.Value.ToString()),
            };
        }
        return o;
    }

    // ───────────────────────────── 变更条动作 ─────────────────────────────

    [RelayCommand]
    private async Task KeepAllAsync()
    {
        await _changes.KeepAllAsync().ConfigureAwait(false);
        Post(() =>
        {
            _changes.PruneResolved();
            OnPropertyChanged(nameof(ChangeTitle));
            OnPropertyChanged(nameof(HasChanges));
        });
    }

    [RelayCommand]
    private async Task UndoAllAsync()
    {
        await _changes.UndoAllAsync().ConfigureAwait(false);
        Post(() =>
        {
            _changes.PruneResolved();
            OnPropertyChanged(nameof(ChangeTitle));
            OnPropertyChanged(nameof(HasChanges));
        });
    }

    [RelayCommand]
    private async Task KeepChangeAsync(ChangeEntry? entry)
    {
        if (entry is null) return;
        await _changes.KeepAsync(entry).ConfigureAwait(false);
        Post(() =>
        {
            _changes.PruneResolved();
            OnPropertyChanged(nameof(ChangeTitle));
            OnPropertyChanged(nameof(HasChanges));
        });
    }

    [RelayCommand]
    private async Task UndoChangeAsync(ChangeEntry? entry)
    {
        if (entry is null) return;
        await _changes.UndoAsync(entry).ConfigureAwait(false);
        Post(() =>
        {
            _changes.PruneResolved();
            OnPropertyChanged(nameof(ChangeTitle));
            OnPropertyChanged(nameof(HasChanges));
        });
    }

    [RelayCommand]
    private void ShowDiff(ChangeEntry? entry)
    {
        if (entry is null) return;
        SetDiffFiles(null);
        SelectedDiffFile = entry;
        DiffOpen = true;
    }

    /// <summary>让工具行的路径动作落到宿主上（nx 的 openFile / openDiff 的回调注册）。</summary>
    private void HookToolRow(ToolRow row, string basePath)
    {
        row.Activated += r => OpenToolPath(r, basePath);
        // agent 读 / 写 / 改过的文件进 Ctrl+P 的「最近」：读类按 basePath 解析，写入同样。
        if (row.Path.Length > 0 && row.KindTag is "read" or "edit" or "write" or "list")
        {
            try { QuickOpenService.Touch(basePath, ResolveToolPath(row.Path, basePath)); }
            catch (Exception) { /* 路径解析失败不影响会话流 */ }
        }
    }

    /// <summary>
    /// nx 的 <c>tool-row--action</c> 点击：读类工具开文件（<c>openFile</c>），
    /// 其余开 Diff（<c>openDiff</c>）。左栏按 ChatACP <c>resolveDiffBefore</c> 的三档取：
    /// 主会话台账的 Before → worker 槽位记的写前副本 → 空基线。
    /// </summary>
    private void OpenToolPath(ToolRow row, string basePath)
    {
        if (row.Path.Length == 0) return;
        var path = ResolveToolPath(row.Path, basePath);
        if (row.KindTag == "read")
        {
            // read 工具带 rawInput.line / limit：打开后滚动并高亮目标行范围（需求 1 的行号落位）。
            if (row.StartLine is > 0) FileViewer.OpenAt(path, row.StartLine, row.EndLine);
            else FileViewer.Open(path);
            OpenFilesTab();
            return;
        }

        var tracked = Changes.FirstOrDefault(e => string.Equals(e.Path, path, StringComparison.OrdinalIgnoreCase));
        if (tracked is not null)
        {
            ShowDiff(tracked);
            return;
        }
        // 来源优先级：工具结果里的写前基线 → 台账最近读取 → worker 槽位的写前副本 → 空基线。
        var changes = _activeSession is { } activeSession ? ChangeTrackerFor(activeSession) : _changes;
        var baseline = row.ResultBaseline ?? changes.BaselineOf(path);
        var source = row.ResultSource;
        if (baseline is null && _workers.GetWriteBaseline(path) is { } worker)
        {
            baseline = worker.Before;
            source = "worker pre-write copy";
        }
        OpenAdhocDiff(path, baseline, source);
    }

    /// <summary>Diff 左栏的单文件数据源（台账里没有 Before 的现场 diff）。</summary>
    private ObservableCollection<ChangeEntry>? _adhocDiffFiles;

    /// <summary>
    /// 台账 / worker 基线都没有该文件时仍然打开 Before ↔ Current：左栏用空基线
    /// （ChatACP <c>resolveDiffBefore</c> 的 empty 档），右侧是磁盘当前内容。
    /// 空基线的 diff 只有「新增」，hunk 还原因此不成立（保持禁用）。
    /// </summary>
    private void OpenAdhocDiff(string path, string? baseline = null, string source = "")
    {
        try
        {
            if (!File.Exists(path))
            {
                FileViewer.Open(path);
                OpenFilesTab();
                return;
            }
            var info = new FileInfo(path);
            if (info.Length > MaxAdhocDiffBytes)
            {
                ShowToast($"File too large ({info.Length / (1024.0 * 1024.0):0.0} MiB); opened it in the file viewer");
                FileViewer.Open(path);
                OpenFilesTab();
                return;
            }
            var after = File.ReadAllText(path);
            // resolveDiffBefore：与当前内容相同的基线不是「更早版本」，按空基线处理。
            var before = baseline is null || baseline.Length > MaxAdhocDiffBytes ||
                         string.Equals(baseline, after, StringComparison.Ordinal)
                ? null
                : baseline;
            var entry = new ChangeEntry(path, before, after) { Source = source };
            _adhocDiffFiles ??= [];
            _adhocDiffFiles.Clear();
            _adhocDiffFiles.Add(entry);
            SetDiffFiles(_adhocDiffFiles);
            SelectedDiffFile = entry;
            DiffOpen = true;
        }
        catch (Exception ex)
        {
            AddLog($"打开 diff 失败（{path}）：{ex.Message}", "diff");
            FileViewer.Open(path);
            OpenFilesTab();
        }
    }

    /// <summary>现场 diff 的读盘上限：再大就不值得在面板里展开（改为文件视图并提示）。</summary>
    private const long MaxAdhocDiffBytes = 4L * 1024 * 1024;

    /// <summary>宿主在外部入口（文件树点击）打开文件后调用：把文件页签纳入页签条并展开侧栏。</summary>
    public void ShowFilesPane() => OpenFilesTab();

    /// <summary>
    /// 压缩卡的「在右栏查看」：把压缩记忆日志（<c>.wci/memory/compactions.md</c>）开进文件查看器。
    /// 复用现成的打开链路，不另造面板：这份日志本来就是全部压缩记录的 Markdown 汇总。
    /// </summary>
    [RelayCommand]
    private void OpenCompactionMemory(CompactionRow? row)
    {
        var relative = row?.MemoryPath is { Length: > 0 } path ? path : CompactionMemoryLog.RelativePath;
        var full = ResolveToolPath(relative, Cwd);
        if (!WorkspaceStore.FileExists(full))
        {
            ShowToast("No compaction memory yet: " + relative);
            return;
        }
        FileViewer.Open(full);
        OpenFilesTab();
        ShowToast("Opened compaction memory in the details pane");
    }

    /// <summary>切到 details 的文件页签（保持其它页签挂载）。</summary>
    private void OpenFilesTab()
    {
        // 面板路由 §5.5：打开文件 / 回报文档都要先在 Conversation 里露出右栏。
        ShowMainPanel(MainPanel.Conversation);
        ShowPaneTab(1);
        SidePaneOpen = true;
        EnsureFileTreeLoaded();
    }

    /// <summary>
    /// 文件树只在第一次可见时铺一层根目录：之后每次开文件都重扫根目录会白付一次目录枚举
    /// （大仓库里是上百次 stat）。用户显式刷新仍走 <c>FileTree.RefreshCommand</c>。
    /// </summary>
    private void EnsureFileTreeLoaded()
    {
        if (!FileTree.Loaded) FileTree.LoadRoots();
        if (FileViewer.ActiveTab is { } active) FileTree.RevealAndSelect(active.Path);
    }

    /// <summary>
    /// 正文里的目录链接（<c>[docs](docs/)</c>）：在侧栏文件树里展开到目标目录，而不是当成文件打开。
    /// 对应 dsh 0.2.3-alpha.4「回复中指向目录的 Markdown 链接会在侧栏打开目录」。
    /// 指向工作区外 / 不存在的目录时返回 false，由调用方回退到文件解析链。
    /// </summary>
    public bool TryRevealDirectoryLink(string absolutePath)
    {
        if (string.IsNullOrWhiteSpace(absolutePath) || !Directory.Exists(absolutePath)) return false;
        var rel = Path.GetRelativePath(Cwd, absolutePath);
        if (rel.StartsWith("..", StringComparison.Ordinal))
        {
            // 工作区外的目录也能展开（工作树外树只读浏览），但相对路径要按根重新算。
            rel = absolutePath;
        }
        OpenFilesTab();
        FileTree.Reveal(rel.Replace('\\', '/'));
        ShowToast("Revealed in the file tree: " + Path.GetFileName(absolutePath.TrimEnd('\\', '/')));
        return true;
    }

    /// <summary>
    /// 把工具路径变成绝对路径：<c>file://</c> 形式的 locations 先取 LocalPath；带行号后缀（<c>:12</c> /
    /// <c>#L10</c>）的引用先交给 <see cref="FileRefParser"/> 取路径，其余相对 basePath 解析。
    /// </summary>
    private static string ResolveToolPath(string path, string basePath)
    {
        var raw = path.Trim();
        if (Uri.TryCreate(raw, UriKind.Absolute, out var uri) && uri.IsFile) raw = uri.LocalPath;
        if (FileRefParser.TryParse(raw, out var reference) && reference.Path.Length > 0) raw = reference.Path;
        var full = Path.IsPathRooted(raw) ? raw : Path.Combine(basePath, raw);
        try
        {
            return Path.GetFullPath(full);
        }
        catch (Exception)
        {
            return full;
        }
    }

    [RelayCommand]
    private void SelectDiffFile(ChangeEntry? entry)
    {
        if (entry is null) return;
        SelectedDiffFile = entry;
        DiffOpen = true;
    }

    /// <summary>
    /// Diff 标题栏「Open in Files」的可用性：当前这条 diff 的文件在磁盘上还能读到。
    /// 删除 / 重命名后的旧路径拿不到正文，按钮置灰，原因写在 <see cref="DiffOpenInFilesHint"/> 里。
    /// </summary>
    public bool CanOpenDiffInFiles =>
        _commitDiffSet is null && SelectedDiffFile is { } entry && !entry.GitIsDeleted &&
        DiffFileExists(entry.Path);

    /// <summary>按钮的 tooltip：可用时给动作说明，不可用时给具体原因（置灰后仍可悬停读到）。</summary>
    public string DiffOpenInFilesHint => _commitDiffSet is not null
        ? "History commit diff: this content is from the commit, not the working tree; open the file from the Files tab"
        : SelectedDiffFile switch
        {
            null => "Open the diff file in the Files tab",
            { GitIsDeleted: true } => "This file is deleted: nothing to open in the Files tab",
            { } entry when !DiffFileExists(entry.Path) =>
                "The file no longer exists on disk: nothing to open in the Files tab",
            _ => "Open this file in the Files tab",
        };

    private static bool DiffFileExists(string path)
    {
        try
        {
            return File.Exists(path);
        }
        catch (Exception)
        {
            // 非法路径（历史回放里的怪字符串）按不可打开处理。
            return false;
        }
    }

    /// <summary>
    /// Diff 覆盖层标题栏的「Open in Files」：收起 diff，右栏落到 Files 页签，
    /// 文件树展开到该文件并选中，查看器打开同一份文件。
    /// 落位走宿主的合并链（<c>OpenFileIn</c>）：先给查看器内容，再一次性改两个页签属性。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanOpenDiffInFiles))]
    private void OpenDiffInFiles()
    {
        if (SelectedDiffFile is not { } entry) return;
        var path = entry.Path;
        if (!DiffFileExists(path))
        {
            // 禁用态之外的兜底（命令面板 / 快捷键也能触发）：给可见提示，不静默。
            ShowToast($"Cannot open {entry.FileName} in the Files tab: the file no longer exists on disk");
            NotifyDiffOpenInFilesState();
            return;
        }
        if (FileOpenRequested is { } openInView)
        {
            openInView(path);
            OpenFilesTab();
        }
        else
        {
            // 没有宿主订阅（单测 / 探针自建 VM）时自己走同一条链路。
            FileViewer.Open(path);
            OpenFilesTab();
        }
        // 树是懒加载的：文件由 agent 刚写出、树又先于它加载时，行还不存在。
        // RevealAndSelectFresh 会重扫该文件所在的那一层再定位；工作区外的路径只开查看器。
        FileTree.RevealAndSelectFresh(path);
        DiffOpen = false;
        ShowToast("Opened " + entry.FileName + " in the Files tab");
    }

    private void NotifyDiffOpenInFilesState()
    {
        OnPropertyChanged(nameof(CanOpenDiffInFiles));
        OnPropertyChanged(nameof(DiffOpenInFilesHint));
        OpenDiffInFilesCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Diff 左栏的数据源覆盖（源代码管理打开时为该页的 git 变更集，null = agent 台账）。</summary>
    private ObservableCollection<ChangeEntry>? _diffFilesOverride;

    /// <summary>开/关 details 的文件页签（侧栏按钮 + Ctrl+Shift+E）。</summary>
    [RelayCommand]
    private void ToggleSidePane()
    {
        if (DetailsOpen && DetailsTab == 1 && FilesTabOpen)
        {
            DetailsOpen = false;
            return;
        }
        ShowPaneTab(1);
        SidePaneOpen = true;
        EnsureFileTreeLoaded();
    }

    /// <summary>C16：Ctrl+Shift+F 打开文件页签并聚焦筛选框（宿主侧负责真正 set focus）。</summary>
    public event Action? FileTreeSearchFocusRequested;

    /// <summary>
    /// 文件树点击的打开请求：宿主接过去走合并落位（<c>OpenFileIn</c>），
    /// 让树点击与工具行路径共用同一条打开链；没有订阅方时回到直接打开。
    /// </summary>
    public event Action<string>? FileOpenRequested;

    [RelayCommand]
    private void FocusFileTreeSearch()
    {
        ShowPaneTab(1);
        SidePaneOpen = true;
        EnsureFileTreeLoaded();
        FileTreeSearchFocusRequested?.Invoke();
    }

    /// <summary>开/关 details 的终端页签（Ctrl+`）：打开时聚焦当前终端页签，没有就新建一条。</summary>
    [RelayCommand]
    private void ToggleTerminal()
    {
        if (DetailsOpen && DetailsTab == 2 && HasTerminalTab)
        {
            DetailsOpen = false;
            return;
        }
        ShowPaneTab(2);
    }

    partial void OnSelectedDiffFileChanged(ChangeEntry? value)
    {
        foreach (var c in DiffFiles) c.IsSelected = ReferenceEquals(c, value);
        // 文件在不在磁盘上决定「Open in Files」的可用性与原因文案，跟着选中项一起重算。
        NotifyDiffOpenInFilesState();
        // F2: annotations belong to the file; drop the gutter range when switching files.
        _diffSelectionStart = 0;
        _diffSelectionEnd = 0;
        NotifyDiffSelectionChanged();
        if (value is null)
        {
            DiffTitle = "";
            ClearDiffCollections();
            DiffHunks.Clear();
            DiffDisplayNote = "";
            OnPropertyChanged(nameof(HasDiffHunks));
            OnPropertyChanged(nameof(ShowDiffHunks));
            OnPropertyChanged(nameof(ShowDiffSplitRows));
            return;
        }
        // 历史提交的单文件 diff 与源代码管理一样按需生成：点左侧那一行时才跑 git。
        if (_commitDiffSet is { } commit && commit.TryGet(value, out _) && !value.DiffReady)
            _ = commit.EnsureDiffAsync(value);
        FillDiffView(value);
    }

    /// <summary>
    /// 把一条变更的 diff 填进覆盖层。超过 <see cref="MaxDiffHunkLines"/> 行时退回扁平列表（按视口虚拟化）：
    /// 嵌套 ItemsControl 不虚拟化，几千行 TextBlock 会把窗口卡住。
    /// <para>
    /// 行序列由条目缓存（<see cref="ChangeEntry.SplitRows"/> / <see cref="ChangeEntry.BuildFullRows"/>），
    /// 切回同一文件不再重建；整份赋值而非逐行 Add，避免每行一次集合通知。
    /// </para>
    /// </summary>
    private void FillDiffView(ChangeEntry value)
    {
        var clock = Stopwatch.StartNew();
        var marks = new List<(string Name, double Ms)>(6);
        void Mark(string name)
        {
            marks.Add((name, clock.Elapsed.TotalMilliseconds));
            clock.Restart();
        }

        DiffTitle = (_diffTitlePrefix.Length > 0 ? _diffTitlePrefix + "  ·  " : "") +
                    $"{value.FileName}  ({value.Folder})   +{value.Added} -{value.Removed}";
        DiffLanguage = FileViewerViewModel.LanguageOf(value.Path);
        Mark("meta");

        if (!value.DiffReady)
        {
            ClearDiffCollections();
            DiffHunks.Clear();
            DiffDisplayNote = value.Note ?? "Generating diff…";
            OnPropertyChanged(nameof(HasDiffHunks));
            OnPropertyChanged(nameof(ShowDiffHunks));
            OnPropertyChanged(nameof(ShowDiffSplitRows));
            ProbeLastDiffFillMs = clock.Elapsed.TotalMilliseconds + SumMarks(marks);
            ProbeLastDiffFillRows = 0;
            ProbeLastDiffPhases = string.Join(' ', marks.Select(m => m.Name + '=' + m.Ms.ToString("0.0")));
            return;
        }

        // 扁平行视图按需拼出（M6），这里取一次快照给三条路径共享。
        var lines = value.DiffLines;
        var hunkLines = value.Hunks.Sum(h => h.Lines.Count);
        Mark("lines");

        if (DiffFullFile)
        {
            ClearDiffCollections();
            DiffHunks.Clear();
            Mark("clear");
            DiffDisplayNote = ShowFullFile(value);
            Mark("full");
            OnPropertyChanged(nameof(HasDiffHunks));
            OnPropertyChanged(nameof(ShowDiffHunks));
            OnPropertyChanged(nameof(ShowDiffSplitRows));
            ProbeLastDiffFillMs = SumMarks(marks);
            ProbeLastDiffFillRows = DiffFullRows.Count;
            ProbeLastDiffPhases = string.Join(' ', marks.Select(m => m.Name + '=' + m.Ms.ToString("0.0")));
            return;
        }

        if (hunkLines <= MaxDiffHunkLines)
        {
            // hunk 视图：每块可单独审核。行总数有界，卡内行列表不做虚拟化。
            SyncFullRows([]);
            Mark("fullRows");
            SyncDiffLines(lines);
            Mark("linesSet");
            if (DiffHunks.Count != value.Hunks.Count ||
                !ReferenceEquals(DiffHunks.FirstOrDefault(), value.Hunks.FirstOrDefault()))
            {
                DiffHunks.Clear();
                foreach (var hunk in value.Hunks) DiffHunks.Add(hunk);
            }
            Mark("hunks");
            DiffDisplayNote = "";
            // 无 hunk（内容无行级差异 / diff 不可用说明行）时卡列表不可见，正文走扁平列表。
            SyncSplitRows(DiffHunks.Count == 0 ? value.SplitRows : []);
        }
        else
        {
            // 大 diff：hunk 卡里的行列表无法虚拟化，改用按行虚拟化的扁平列表（PF2）。
            SyncFullRows([]);
            Mark("fullRows");
            SyncDiffLines(lines);
            Mark("linesSet");
            SyncSplitRows(value.SplitRows);
            Mark("splitRows");
            if (DiffHunks.Count > 0) DiffHunks.Clear();
            DiffDisplayNote = $"Large diff: virtualized to the viewport ({lines.Count} lines)";
        }
        Mark("rows");
        OnPropertyChanged(nameof(HasDiffHunks));
        OnPropertyChanged(nameof(ShowDiffHunks));
        OnPropertyChanged(nameof(ShowDiffSplitRows));
        Mark("notify");
        Composer.ReanchorAnnotations(value.Path, lines);
        Mark("anchor");
        ProbeLastDiffFillMs = SumMarks(marks);
        ProbeLastDiffFillRows = DiffSplitRows.Count;
        ProbeLastDiffPhases = string.Join(' ', marks.Select(m => m.Name + '=' + m.Ms.ToString("0.0")));
    }

    private static double SumMarks(List<(string Name, double Ms)> marks) => marks.Sum(m => m.Ms);

    /// <summary>切文件时超过这个行数整份换集合：逐行 Add 到已绑定控件在万行级会明显更慢。</summary>
    private const int DiffInPlaceRowLimit = 4_000;

    /// <summary>清空三条 diff 行集合（切到加载中 / 空选中 / 整篇 Markdown）。</summary>
    private void ClearDiffCollections()
    {
        DiffLinesSource = null;
        DiffLines.Clear();
        DiffSplitRowsSource = null;
        DiffSplitRows = [];
        DiffFullRowsSource = null;
        DiffFullRows = [];
        OnPropertyChanged(nameof(HasDiffFullRows));
    }

    private void SyncDiffLines(IReadOnlyList<DiffLine> lines)
    {
        if (ReferenceEquals(DiffLinesSource, lines)) return;
        DiffLinesSource = lines;
        DiffLines.Clear();
        foreach (var line in lines) DiffLines.Add(line);
    }

    private void SyncSplitRows(IReadOnlyList<DiffSplitRow> rows)
    {
        if (ReferenceEquals(DiffSplitRowsSource, rows)) return;
        DiffSplitRowsSource = rows;
        if (rows.Count > DiffInPlaceRowLimit)
        {
            DiffSplitRows = new ObservableCollection<DiffSplitRow>(rows);
            return;
        }
        DiffSplitRows.Clear();
        foreach (var row in rows) DiffSplitRows.Add(row);
    }

    private void SyncFullRows(IReadOnlyList<DiffSplitRow> rows)
    {
        if (!ReferenceEquals(DiffFullRowsSource, rows))
        {
            DiffFullRowsSource = rows;
            if (rows.Count > DiffInPlaceRowLimit)
            {
                DiffFullRows = new ObservableCollection<DiffSplitRow>(rows);
            }
            else
            {
                DiffFullRows.Clear();
                foreach (var row in rows) DiffFullRows.Add(row);
            }
        }
        OnPropertyChanged(nameof(HasDiffFullRows));
    }

    /// <summary>
    /// 整篇文件视图：左右两栏分别是修改前 / 修改后的完整正文（Markdown 也按原文并排，
    /// 不再切到单栏渲染）。返回标题栏说明文案。
    /// </summary>
    private string ShowFullFile(ChangeEntry value)
    {
        SyncFullRows(value.BuildFullRows());
        var total = ChangeEntry.SplitLines(value.After).Count;
        return $"Full file ({total} lines; unchanged lines shown for context, line numbers continue)";
    }

    [RelayCommand]
    private void ToggleDiffFullFile() => DiffFullFile = !DiffFullFile;

    [RelayCommand]
    private void AcceptDiffHunk(HunkRow? hunk)
    {
        if (hunk is null) return;
        hunk.IsAccepted = true;
    }

    [RelayCommand]
    private void UnacceptDiffHunk(HunkRow? hunk)
    {
        if (hunk is null) return;
        hunk.IsAccepted = false;
    }

    [RelayCommand]
    private async Task RevertDiffHunkAsync(HunkRow? hunk)
    {
        if (hunk is null || SelectedDiffFile is not { } entry) return;
        var fresh = await _changes.RevertHunkAsync(entry, hunk);
        if (fresh is not null && !ReferenceEquals(fresh, entry)) SelectedDiffFile = fresh;
        OnPropertyChanged(nameof(ChangeTitle));
        OnPropertyChanged(nameof(HasChanges));
    }

}
