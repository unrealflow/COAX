using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Coax.Acp.Leader;
using Coax.Desktop.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Coax.Desktop.ViewModels;

/// <summary>leader 面板里的一行：标题、cwd、activity、Claim 程序与短 sessionId。</summary>
public sealed class LeaderSessionRow
{
    public LeaderSessionRow(GrokLeaderSession session, LeaderSessionClaimInfo? claim = null)
    {
        SessionId = session.SessionId;
        Title = string.IsNullOrWhiteSpace(session.Title) ? "(Untitled session)" : session.Title!;
        Cwd = session.Cwd ?? "";
        Activity = string.IsNullOrWhiteSpace(session.Activity) ? "—" : session.Activity!;
        ShortId = session.SessionId.Length <= 8 ? session.SessionId : session.SessionId[..8];
        var info = claim ?? LeaderSessionClaimInfo.None;
        Claim = info.Text;
        HasClaim = info.Claimed;
    }

    public string SessionId { get; }
    public string Title { get; }
    public string Cwd { get; }
    public string Activity { get; }
    public string Claim { get; }
    public bool HasClaim { get; }
    public string ShortId { get; }
}

/// <summary>
/// 右栏状态栏的 Grok Leader 按钮：单图标（IconRadioTower），点击在按钮上方弹出锚定面板，
/// 实时读取 leader 在册会话并只列 <c>resident: true</c> 的条目；行尾「关闭」走 <c>session/close</c>。
/// 默认只在非 mock 的 leader 模式可用；<c>--no-leader</c> 或 mock 下从状态栏隐去。
/// </summary>
public sealed partial class LeaderSessionsStatusBarItem : StatusBarItemBase
{
    private Func<Task<IReadOnlyList<GrokLeaderSession>?>> _listSessions;
    private Func<string, Task<string>> _closeSession;
    private Func<string, string?, LeaderSessionClaimInfo> _describeClaim;
    private readonly Func<string, Task>? _onLocalClosed;
    private bool _available;

    public LeaderSessionsStatusBarItem(
        Func<Task<IReadOnlyList<GrokLeaderSession>?>> listSessions,
        Func<string, Task<string>> closeSession,
        bool available,
        Func<string, Task>? onLocalClosed = null,
        Func<string, string?, LeaderSessionClaimInfo>? describeClaim = null)
        : base("leader", "Grok Leader Sessions", StatusBarAlignment.Right, 200)
    {
        _listSessions = listSessions;
        _closeSession = closeSession;
        _describeClaim = describeClaim ?? ((_, _) => LeaderSessionClaimInfo.None);
        _available = available;
        _onLocalClosed = onLocalClosed;
        Command = new RelayCommand(TogglePanel);
    }

    public ObservableCollection<LeaderSessionRow> Sessions { get; } = [];

    public override bool IsAvailable => _available;

    public override string ToolTip => Title;

    /// <summary>单图标段：无文字，图标走 IconRadioTower。</summary>
    public override IReadOnlyList<StatusBarSegment> Segments { get; } = [new StatusBarSegment("", "IconRadioTower")];

    [ObservableProperty] private bool _isPanelOpen;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _isClosing;
    [ObservableProperty] private string _errorText = "";
    [ObservableProperty] private string _statusMessage = "";
    [ObservableProperty] private string _countText = "0 enabled";

    public bool HasError => ErrorText.Length > 0;

    public bool IsEmpty => !IsLoading && !HasError && Sessions.Count == 0;

    public bool HasSessions => Sessions.Count > 0;

    partial void OnIsLoadingChanged(bool value)
    {
        OnPropertyChanged(nameof(IsEmpty));
    }

    partial void OnErrorTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(IsEmpty));
    }

    /// <summary>点击状态栏图标：开 / 关面板；每次打开都实时拉一次 leader 列表。</summary>
    public void TogglePanel()
    {
        if (IsPanelOpen)
        {
            ClosePanel();
            return;
        }
        IsPanelOpen = true;
        StatusMessage = "";
        _ = LoadSessionsAsync();
    }

    public void ClosePanel() => IsPanelOpen = false;

    /// <summary>刷新按钮：重读 leader 当前在册会话。</summary>
    [RelayCommand]
    private Task RefreshAsync() => LoadSessionsAsync();

    /// <summary>行尾关闭：走 session/close（1500 ms）；成功后本地清理属主窗口的会话并刷新列表。</summary>
    [RelayCommand]
    private async Task CloseSessionAsync(LeaderSessionRow? row)
    {
        if (row is null || IsClosing) return;
        IsClosing = true;
        StatusMessage = $"Closing: {row.Title}";
        try
        {
            var outcome = await _closeSession(row.SessionId);
            if (outcome is "closed" or "notResident")
            {
                StatusMessage = outcome == "closed" ? $"Closed: {row.Title}" : $"Session is no longer resident: {row.Title}";
                if (_onLocalClosed is not null) await _onLocalClosed(row.SessionId);
                await LoadSessionsAsync();
            }
            else
            {
                StatusMessage = $"Close failed ({outcome}): {row.Title}";
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Close failed: {ex.Message}";
        }
        finally
        {
            IsClosing = false;
        }
    }

    private async Task LoadSessionsAsync()
    {
        if (IsLoading) return;
        IsLoading = true;
        ErrorText = "";
        try
        {
            var list = await _listSessions();
            Sessions.Clear();
            if (list is null)
            {
                ErrorText = "Cannot connect to Grok Leader";
            }
            else
            {
                foreach (var session in list.Where(s => s.Resident).OrderByDescending(s => s.LastChangeUnixMs ?? 0))
                    Sessions.Add(new LeaderSessionRow(session, _describeClaim(session.SessionId, session.Cwd)));
            }
        }
        catch (Exception ex)
        {
            Sessions.Clear();
            ErrorText = $"Load failed: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
            CountText = $"{Sessions.Count} enabled";
            OnPropertyChanged(nameof(HasSessions));
            OnPropertyChanged(nameof(IsEmpty));
        }
    }

    /// <summary>探针 / 单测置换后端与可用性（真实运行不调用）。</summary>
    internal void SetBackend(Func<Task<IReadOnlyList<GrokLeaderSession>?>> listSessions,
        Func<string, Task<string>> closeSession)
    {
        _listSessions = listSessions;
        _closeSession = closeSession;
    }

    internal void SetAvailable(bool available)
    {
        if (_available == available) return;
        _available = available;
        OnPropertyChanged(nameof(IsAvailable));
    }
}
