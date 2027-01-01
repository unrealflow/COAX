using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Coax.Acp;
using Coax.Acp.Leader;
using Coax.Desktop.Services;
using Coax.Desktop.Services.MasterWorker;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// 右栏状态栏的 Grok Leader 会话面板接线：注册状态栏按钮、真实 leader 列表 / 关闭后端，
/// 以及被关闭会话属于本窗口时的本地清理（关闭页签 / 释放归属 / 停连接）。
/// </summary>
public partial class MainWindowViewModel
{
    private LeaderSessionsStatusBarItem? _leaderSessions;

    public LeaderSessionsStatusBarItem LeaderSessions => _leaderSessions!;

    /// <summary>leader 面板是否打开（供 OverlayHost 命中与浮层定位判断）。</summary>
    public bool LeaderPanelOpen => _leaderSessions?.IsPanelOpen == true;

    private void InitLeaderSessions()
    {
        _leaderSessions = new LeaderSessionsStatusBarItem(
            ListLeaderSessionsAsync,
            CloseLeaderSessionFromPanelAsync,
            !Program.UseMockAgent && Program.UseLeader,
            CloseLocalLeaderSessionAsync,
            (sid, cwd) => LeaderSessionClaimDisplay.Describe(sid, cwd));
        _leaderSessions.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not nameof(LeaderSessionsStatusBarItem.IsPanelOpen)) return;
            OnPropertyChanged(nameof(LeaderPanelOpen));
            NotifyOverlayState();
        };
        // 右栏收起时状态栏按钮消失，面板一起收起，避免弹层失去锚点悬在空处。
        Details.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(DetailsTabsViewModel.DetailsOpen) && !Details.DetailsOpen)
                _leaderSessions?.ClosePanel();
        };
        StatusBar.Register(_leaderSessions);
    }

    private Task<IReadOnlyList<GrokLeaderSession>?> ListLeaderSessionsAsync()
    {
        // 私有 leader 尚未启动时不去探测共享 leader：直接按「没有会话」返回。
        if (!Program.UseMockAgent && Program.UseLeader
            && !Coax.Acp.Remote.SshRemote.IsActive
            && string.IsNullOrWhiteSpace(Program.LeaderPipe) && string.IsNullOrWhiteSpace(Program.LeaderSocket)
            && !GrokPrivateLeaderSupervisor.Shared.IsReady)
        {
            return Task.FromResult<IReadOnlyList<GrokLeaderSession>?>([]);
        }
        return GrokLeaderControl.ListSessionsAsync(BuildLeaderControlOptions(), GrokSession.LeaderListTimeoutMs);
    }

    private async Task<string> CloseLeaderSessionFromPanelAsync(string sessionId)
    {
        var outcome = await GrokLeaderControl.CloseRemoteAsync(sessionId, BuildLeaderControlOptions(),
            GrokSession.LeaderCloseTimeoutMs).ConfigureAwait(false);
        AddLog($"[leader-panel] close sid={sessionId} outcome={outcome}", "session");
        StartTrace.Mark($"leader.panel.close sid={sessionId} outcome={outcome}");
        return outcome;
    }

    /// <summary>面板里关闭的会话若属于本窗口（任驻留工作区运行时），同步本地清理。</summary>
    private async Task CloseLocalLeaderSessionAsync(string sessionId)
    {
        var states = new List<WorkspaceState>();
        if (Host is not null) states.AddRange(Host.Residents.Values);
        if (!states.Contains(_state)) states.Add(_state);
        foreach (var state in states)
        {
            var runtime = state.Sessions.FirstOrDefault(r =>
                string.Equals(r.SessionId, sessionId, StringComparison.Ordinal));
            if (runtime is null) continue;
            // 远端已关闭：本地收尾不再重复发 session/close，只释放归属与停连接。
            runtime.LeaderClosed = true;
            if (ReferenceEquals(state, _state))
            {
                var tab = SessionTabs.FirstOrDefault(t => t.LocalId == runtime.LocalId)
                          ?? new SessionTabRow(runtime.LocalId, runtime.TrajectoryTitle);
                await _ui.InvokeAsync(() => CloseSessionTabAsync(tab)).ConfigureAwait(true);
                return;
            }
            await _ui.InvokeAsync(async () =>
            {
                // 与活动工作区的 CloseSessionTabAsync 同口径：释放主从槽位绑定。
                if (runtime.SlotRole.Length > 0)
                    MasterWorkerStore.ReleaseSession(MasterWorkerStore.NormalizeRoot(state.Cwd),
                        runtime.LocalId, runtime.SessionId);
                state.Sessions.Remove(runtime);
                await TeardownSessionRuntimeAsync(runtime, state, "leaderPanel", "LEADER_CLOSED").ConfigureAwait(true);
                await StopServicesIfIdleAsync(state).ConfigureAwait(true);
                RefreshSessionTabsFor(state);
                Host?.NotifyChanged();
            }).ConfigureAwait(true);
            return;
        }
    }

    /// <summary>探针 / 单测注入假 leader 后端并启用按钮（不触碰真实 leader）。</summary>
    internal void ProbeSetLeaderBackend(
        Func<Task<IReadOnlyList<GrokLeaderSession>?>> list,
        Func<string, Task<string>> close)
    {
        _leaderSessions!.SetBackend(list, close);
        _leaderSessions.SetAvailable(true);
    }
}
