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
using Coax.Desktop.Services.MasterWorker;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.Services.Orchestrator;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;


namespace Coax.Desktop.ViewModels;

public partial class MainWindowViewModel
{
    // ───────────────────────────── 额度 ─────────────────────────────

    public async Task RefreshBillingAsync(GrokSession session)
    {
        try
        {
            var snap = await session.GetBillingAsync().ConfigureAwait(false);
            Post(() =>
            {
                if (!ShouldApplyBilling(ChatSurface, session)) return;
                var config = Json.Obj(snap.Raw["config"]) ?? snap.Raw;
                var percent = Json.Long(config["creditUsagePercent"]) ?? snap.UsedPercent ?? 0;
                var tier = Json.StrOf(snap.Raw, "subscription_tier") ?? snap.Tier ?? "Unknown tier";
                var period = Json.Obj(config["currentPeriod"]);
                var type = Json.StrOf(period, "type") ?? "";
                var end = Json.StrOf(period, "end");
                var endText = "";
                if (end is not null && DateTimeOffset.TryParse(end, out var when))
                {
                    endText = " · " + (when - DateTimeOffset.UtcNow).TotalDays.ToString("0.0") + " days until reset";
                }
                QuotaPercent = percent;
                InsUsageUnknown = percent <= 0;
                QuotaText = $"{tier} · {percent:0.#}% used{endText}";
                QuotaTooltip = $"{tier} · {PeriodName(type)} {percent:0.#}% used{endText}";
            });
        }
        catch (Exception ex)
        {
            Post(() =>
            {
                if (!ShouldApplyBilling(ChatSurface, session)) return;
                QuotaText = "Failed to read usage: " + ex.Message;
                QuotaTooltip = QuotaText;
                InsUsageUnknown = true;
            });
        }
    }

    internal static bool ShouldApplyBilling(SessionRuntime? surface, GrokSession session) =>
        surface?.Session is { } current && ReferenceEquals(current, session);

    private static string PeriodName(string type) => type switch
    {
        "USAGE_PERIOD_TYPE_WEEKLY" => "Weekly",
        "USAGE_PERIOD_TYPE_MONTHLY" => "Monthly",
        "USAGE_PERIOD_TYPE_DAILY" => "Daily",
        _ => type.Length > 0 ? type : "Usage",
    };

    // ───────────────────────────── 会话历史 ─────────────────────────────

    /// <summary>会话历史过滤词（标题 / sessionId 子串，大小写不敏感）。</summary>
    [ObservableProperty]
    private string _sessionFilter = "";

    /// <summary>磁盘上还有下一页（100 条/页，游标来自 <see cref="GrokSessionListResult.NextCursor"/>）。</summary>
    [ObservableProperty]
    private bool _hasMoreSessions;

    /// <summary>历史列表读取失败的原因（空表示正常）；面板据此在列表上方给出可读提示。</summary>
    [ObservableProperty]
    private string? _sessionLoadError;

    public bool HasSessionLoadError => !string.IsNullOrEmpty(SessionLoadError);

    partial void OnSessionLoadErrorChanged(string? value) =>
        OnPropertyChanged(nameof(HasSessionLoadError));

    /// <summary>首屏 1 页 + 后台再补 2 页：更早的历史留给 Load More，避免每次打开都把整盘旧档案解析一遍。</summary>
    private const int SessionPrefillPages = 3;

    /// <summary>
    /// 分批加载进度（例如「Loaded 100 recent sessions; reading older history… (128/1501 files)」）；
    /// 空字符串表示不在读取。
    /// </summary>
    [ObservableProperty]
    private string _sessionLoadProgress = "";

    public bool HasSessionLoadProgress => SessionLoadProgress.Length > 0;

    partial void OnSessionLoadProgressChanged(string value) =>
        OnPropertyChanged(nameof(HasSessionLoadProgress));

    /// <summary>当前工作区的置顶会话 id（R2）；持久化到 <c>&lt;workspace&gt;/.vscode/.wci/session-flags.json</c>。</summary>
    private HashSet<string> _pinnedSessions => _state.PinnedSessions;

    /// <summary>按工作区加载置顶/归档：每块工作区一份内存集合，切过去不会沿用上一块的标记。</summary>
    private static void LoadPins(WorkspaceState state)
    {
        state.PinnedSessions.Clear();
        state.ArchivedSessions.Clear();
        foreach (var id in SessionArchiveStore.Load(SharedConfig.Home, state.Cwd)) state.ArchivedSessions.Add(id);
        foreach (var id in SessionArchiveStore.LoadPinned(SharedConfig.Home, state.Cwd))
            state.PinnedSessions.Add(id);
    }

    private void SavePins()
    {
        try
        {
            SessionArchiveStore.SavePinned(SharedConfig.Home, _state.Cwd, _state.PinnedSessions);
        }
        catch (Exception ex)
        {
            AddLog("保存置顶失败：" + ex.Message, "session");
        }
    }

    // ── 归档（dsh 0.2.3-alpha.4「工作区菜单可归档该工作区全部会话」） ──

    /// <summary>当前工作区的归档集合（<see cref="WorkspaceState.ArchivedSessions"/> 的转发）。</summary>
    private HashSet<string> _archivedSessions => _state.ArchivedSessions;

    /// <summary>历史列表是否显示已归档会话（默认隐藏，与 dsh 的默认口径一致）。</summary>
    [ObservableProperty]
    private bool _showArchivedSessions;

    partial void OnShowArchivedSessionsChanged(bool value) => ApplySessionFilter();

    /// <summary>界面上「归档 / 取消归档」的那半个按钮文案由行内状态决定。</summary>
    public static string ArchiveTip(bool archived) => archived ? "Unarchive" : "Archive (hidden; keeps the on-disk session)";

    [RelayCommand]
    private void ArchiveSession(SessionListItem? item)
    {
        if (item is null) return;
        var archived = ArchiveSessions([item.SessionId]);
        if (archived == 0) return;
        ApplySessionFilter();
        ShowToast("Archived 1 session");
        AddAction("Archived session: " + item.SessionId, "session", "Session archived");
    }

    [RelayCommand]
    private void UnarchiveSession(SessionListItem? item)
    {
        if (item is null) return;
        if (!_archivedSessions.Remove(item.SessionId)) return;
        if (!TryPersistArchivedSessions(SharedConfig.Home, _state.Cwd, _archivedSessions,
                [], [item.SessionId], out var error))
        {
            AddLog("取消归档失败：" + error, "session");
            ShowToast("Unarchive failed; the previous state was restored");
            return;
        }
        ApplySessionFilter();
        ShowToast("Unarchived");
    }

    /// <summary>
    /// 归档当前工作区里所有「未归档且在列表口径内」的会话：与「归档所有会话」菜单同义。
    /// 只归档已加载页（磁盘摘要本来就在分页里），分页之外的会话下次加载后再归档。
    /// </summary>
    [RelayCommand]
    private void ArchiveAllSessions()
    {
        var ids = _state.SessionPage
            .Where(item => !_archivedSessions.Contains(item.SessionId))
            .Select(item => item.SessionId)
            .ToList();
        if (ids.Count == 0)
        {
            ShowToast("No sessions to archive");
            return;
        }
        var added = ArchiveSessions(ids);
        if (added == 0) return;
        ApplySessionFilter();
        var archived = added == 1 ? "1 session" : $"{added} sessions";
        ShowToast($"Archived {archived}");
        AddAction($"Archived {archived}", "session", "Session archived");
    }

    /// <summary>把 id 批量写进归档集（内存 + 磁盘一致后才算成功；失败时回滚内存集）。</summary>
    private int ArchiveSessions(IReadOnlyList<string> ids)
    {
        var addedIds = new List<string>();
        foreach (var id in ids)
            if (_archivedSessions.Add(id)) addedIds.Add(id);
        if (addedIds.Count == 0) return 0;
        // 以内存集为准落盘：Store.Add 的返回值在「集合同步」的路径上不可靠，
        // 磁盘只应反映 VM 当前这一份（切工作区时它本来就是按分桶加载的）。
        if (!TryPersistArchivedSessions(SharedConfig.Home, _state.Cwd, _archivedSessions,
                addedIds, [], out var error))
        {
            AddLog("归档失败：" + error, "session");
            ShowToast("Archive failed; the previous state was restored");
            return 0;
        }
        return addedIds.Count;
    }

    /// <summary>
    /// 归档集落盘（P1-1）：锁超时 / rev 冲突 / 写盘失败时回滚内存集合，返回失败原因供调用点记日志与提示。
    /// </summary>
    internal static bool TryPersistArchivedSessions(string home, string cwd, HashSet<string> archived,
        IReadOnlyCollection<string> added, IReadOnlyCollection<string> removed, out string error)
    {
        try
        {
            SessionArchiveStore.Save(home, cwd, archived);
            error = "";
            return true;
        }
        catch (Exception ex)
        {
            foreach (var id in added) archived.Remove(id);
            foreach (var id in removed) archived.Add(id);
            error = ex.Message;
            return false;
        }
    }

    /// <summary>重命名中的条目与其草稿标题（R2）；null 表示没有打开重命名条。</summary>
    [ObservableProperty]
    private SessionListItem? _renamingSession;

    [ObservableProperty]
    private string _renameSessionTitle = "";

    public bool HasRenamingSession => RenamingSession is not null;

    partial void OnRenamingSessionChanged(SessionListItem? value) =>
        OnPropertyChanged(nameof(HasRenamingSession));

    /// <summary>快捷键一览浮层（Ctrl+/）。</summary>
    [ObservableProperty]
    private bool _shortcutsOpen;

    /// <summary>C4：非 null 时会话历史只显示该 worker 创建的磁盘会话。</summary>
    [ObservableProperty]
    private string? _historyWorkerId;

    public bool IsWorkerHistory => HistoryWorkerId is not null;

    public string HistoryTitle => HistoryWorkerId is null
        ? "Session history (~/.grok/sessions)"
        : $"Worker session history ({SelectedWorker?.Label ?? HistoryWorkerId})";

    public string HistoryScopeText => HistoryWorkerId is null
        ? ""
        : $"Scope: sessions for {HistoryWorkerId} ({WorkerSessionIds(HistoryWorkerId).Count} known); click an entry to attach it back to that worker.";

    partial void OnHistoryWorkerIdChanged(string? value)
    {
        LoadSessionCommand.NotifyCanExecuteChanged();
        ResumeSessionCommand.NotifyCanExecuteChanged();
        ToggleHistoryCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(IsWorkerHistory));
        OnPropertyChanged(nameof(HistoryTitle));
        OnPropertyChanged(nameof(HistoryScopeText));
    }

    private HashSet<string> WorkerSessionIds(string workerId) =>
        _workers.Sessions(workerId)
            .Select(s => s.SessionId)
            .Where(id => !string.IsNullOrEmpty(id))
            .Select(id => id!)
            .ToHashSet(StringComparer.Ordinal);

    private string? HistoryActiveSessionId()
    {
        if (HistoryWorkerId is not { } workerId) return _session?.SessionId;
        var activeLocal = WorkerSessionTabs.FirstOrDefault(t => t.IsActive)?.LocalId;
        return _workers.Sessions(workerId)
            .FirstOrDefault(s => activeLocal is not null && s.LocalId == activeLocal)?.SessionId;
    }

    public string SessionCountText => Sessions.Count == 0
        ? "0 sessions"
        : (Sessions.Count == 1 ? "1 session" : $"{Sessions.Count} sessions") + (HasMoreSessions ? " (load more available)" : "");

    partial void OnSessionFilterChanged(string value)
    {
        ApplySessionFilter();
        if (SearchAllWorkspaces) QueueCrossWorkspaceSearch();
    }

    // ── 跨工作区搜索（P2）：会话历史浮层里可选，扫其它已注册工作区的磁盘摘要 ──

    /// <summary>是否同时搜索其它工作区（只读磁盘摘要，不启动它们的运行时）。</summary>
    [ObservableProperty]
    private bool _searchAllWorkspaces;

    public BulkObservableCollection<CrossWorkspaceHit> CrossWorkspaceHits { get; } = [];

    public bool HasCrossWorkspaceHits => CrossWorkspaceHits.Count > 0;

    /// <summary>跨工作区打开会话：宿主先切工作区，再按 sessionId 载入。</summary>
    public event Action<string, string>? CrossWorkspaceSessionRequested;

    private CancellationTokenSource? _crossSearchCts;

    partial void OnSearchAllWorkspacesChanged(bool value) => QueueCrossWorkspaceSearch();

    [RelayCommand]
    private void OpenCrossWorkspaceHit(CrossWorkspaceHit? hit)
    {
        if (hit is null) return;
        HistoryOpen = false;
        CrossWorkspaceSessionRequested?.Invoke(hit.WorkspacePath, hit.SessionId);
    }

    /// <summary>按 sessionId 打开一条历史会话（跨工作区搜索的交接入口）。</summary>
    public Task OpenSessionByIdAsync(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return Task.CompletedTask;
        // 面板路由 §5.5：历史 / 跨工作区搜索选中会话是导航动作，先回 Conversation。
        ShowMainPanel(MainPanel.Conversation);
        // 同一会话已经打开（或正在载入）时只切视图：再建一个运行时等于同一条历史重放多遍。
        if (RuntimeWithSession(sessionId) is { } existing)
        {
            ActivateSession(existing);
            return Task.CompletedTask;
        }
        // 本工作区已有活着的 agent 时复用连接：同一个进程 session/load，不额外起进程。
        // 只有切换到「空工作区」再打开历史时才需要新建运行时来承载 session/load。
        // 主从工作区的 Worker 会话绑定 devN 目录：不能在主会话连接上载入，按槽位新建绑定的运行时。
        if (_activeSession is { } live && live.Session?.IsAlive == true &&
            !MasterWorkerStore.IsWorkerSession(_state.Cwd, sessionId))
        {
            return LoadIntoAgentAsync(live, sessionId, null, replay: true);
        }

        if (!_loadingSessions.Add(sessionId)) return Task.CompletedTask;
        return OpenLoadedAsync(sessionId);

        async Task OpenLoadedAsync(string id)
        {
            try
            {
                await CreateSessionAsync(id, null).ConfigureAwait(false);
            }
            finally
            {
                _loadingSessions.Remove(id);
            }
        }
    }

    /// <summary>跨工作区搜索防抖：每键都会扫最多 8 个已注册工作区的磁盘摘要，停顿后才真正开跑。</summary>
    private int _crossSearchDebounce;

    private void QueueCrossWorkspaceSearch()
    {
        var token = ++_crossSearchDebounce;
        UiRun.Once(TimeSpan.FromMilliseconds(200), () =>
        {
            if (token != _crossSearchDebounce) return;
            _ = RunCrossWorkspaceSearchAsync();
        });
    }

    private async Task RunCrossWorkspaceSearchAsync()
    {
        // C-13：上一轮搜索的 CTS 取消后立即释放；本轮结束（含早退 / 异常）在 finally 释放。
        var previous = _crossSearchCts;
        _crossSearchCts = null;
        if (previous is not null)
        {
            previous.Cancel();
            previous.Dispose();
        }
        var needle = (SessionFilter ?? "").Trim();
        if (!SearchAllWorkspaces || needle.Length < 2)
        {
            CrossWorkspaceHits.Clear();
            OnPropertyChanged(nameof(HasCrossWorkspaceHits));
            return;
        }

        var cts = new CancellationTokenSource();
        _crossSearchCts = cts;
        try
        {
            var own = Cwd;
            var workspaces = WorkspaceLauncher.List()
                .Where(w => Directory.Exists(w.Path))
                .Where(w => !string.Equals(w.Path, own, StringComparison.OrdinalIgnoreCase))
                .Take(8)
                .Select(w => (w.Path, Name: WorkspaceLauncher.DisplayName(w.Path)))
                .ToArray();
            if (workspaces.Length == 0)
            {
                CrossWorkspaceHits.Clear();
                OnPropertyChanged(nameof(HasCrossWorkspaceHits));
                return;
            }

            List<CrossWorkspaceHit> hits;
            try
            {
                hits = await Task.Run(() => SearchAcrossWorkspaces(workspaces, needle, cts.Token), cts.Token)
                    .ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
                return;
            }
            if (cts.IsCancellationRequested) return;
            CrossWorkspaceHits.ReplaceAll(hits);
            OnPropertyChanged(nameof(HasCrossWorkspaceHits));
        }
        catch (Exception ex)
        {
            UiEventHandler.Report("history.cross-search", ex);
        }
        finally
        {
            if (ReferenceEquals(_crossSearchCts, cts)) _crossSearchCts = null;
            cts.Dispose();
        }
    }

    private static List<CrossWorkspaceHit> SearchAcrossWorkspaces(
        (string Path, string Name)[] workspaces, string needle, CancellationToken ct)
    {
        var hits = new List<CrossWorkspaceHit>();
        foreach (var (path, name) in workspaces)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                // 每个工作区只看第一页（100 条），避免为搜索把整盘摘要扫一遍。
                foreach (var s in Services.SessionDiscovery.ListSessions(path, null).Sessions)
                {
                    var title = string.IsNullOrWhiteSpace(s.Title) ? "(Untitled session)" : s.Title!;
                    if (title.IndexOf(needle, StringComparison.OrdinalIgnoreCase) < 0 &&
                        s.SessionId.IndexOf(needle, StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        continue;
                    }
                    hits.Add(new CrossWorkspaceHit(path, name, s.SessionId, title,
                        Short(s.UpdatedAt ?? s.CreatedAt)));
                    if (hits.Count >= 30) return hits;
                }
            }
            catch
            {
                // 单个工作区读不了（权限 / 目录被删）不影响其它工作区。
            }
        }
        return hits;
    }

    partial void OnHasMoreSessionsChanged(bool value) => OnPropertyChanged(nameof(SessionCountText));

    /// <summary>待确认删除的会话（两步删除：先选中，再点确认，避免误删磁盘历史）。</summary>
    [ObservableProperty]
    private SessionListItem? _pendingDeleteSession;

    public bool HasPendingDeleteSession => PendingDeleteSession is not null;

    public string PendingDeleteText => PendingDeleteSession is null
        ? ""
        : $"Delete {PendingDeleteSession.Title}? The on-disk folder is removed too; this cannot be undone.";

    partial void OnPendingDeleteSessionChanged(SessionListItem? value)
    {
        OnPropertyChanged(nameof(HasPendingDeleteSession));
        OnPropertyChanged(nameof(PendingDeleteText));
    }

    private Task RefreshSessionsAsync(WorkspaceState? workspace = null) =>
        StartSessionStreamAsync(workspace ?? _state, restart: true);

    /// <summary>补齐首屏后后台收手，更早的历史由 Load More 从这里续读。</summary>
    [RelayCommand]
    private Task LoadMoreSessionsAsync() =>
        _state.HasMoreSessions && !_state.SessionsLoading
            ? StartSessionStreamAsync(_state, restart: false)
            : Task.CompletedTask;

    private void CancelSessionStream(WorkspaceState workspace)
    {
        var cts = workspace.SessionStreamCts;
        workspace.SessionStreamCts = null;
        workspace.SessionsLoading = false;
        workspace.SessionLoadProgress = "";
        if (ReferenceEquals(workspace, _state) && _ui.CheckAccess()) SessionLoadProgress = "";
        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 已经结束：没有在飞任务。
        }
    }

    /// <summary>
    /// 分批加载会话历史（从新到旧）：首屏只解析最近的一批就渲染，其余按批在后台补齐、
    /// 增量插进列表；补齐首屏 <see cref="SessionPrefillPages"/> 页后收手，更早的历史等 Load More 续读。
    /// 分页缓存、游标与加载态挂在发起方工作区上，回包只写它自己；慢回包按代次丢弃。
    /// </summary>
    private Task StartSessionStreamAsync(WorkspaceState workspace, bool restart)
    {
        CancelSessionStream(workspace);
        var seq = ++workspace.SessionPageSeq;
        workspace.SessionsLoading = true;
        workspace.SessionStreamDone = false;
        if (restart) workspace.SessionStreamFileOffset = 0;
        var cts = new CancellationTokenSource();
        workspace.SessionStreamCts = cts;
        Post(() =>
        {
            // 首帧就有可读的加载态：面板打开不再是一片空白等第一批解析完。
            workspace.SessionLoadProgress = "Reading session history…";
            if (!ReferenceEquals(workspace, _state)) return;
            SessionLoadProgress = workspace.SessionLoadProgress;
        });

        var scopeIds = HistoryWorkerId is { } workerId ? WorkerSessionIds(workerId) : null;
        var agentName = workspace.SelectedAgent?.DisplayName;
        var cwd = workspace.Cwd;
        var ct = cts.Token;
        var startFile = workspace.SessionStreamFileOffset;
        var cap = SessionPrefillPages * GrokSessionDisk.DefaultPage;
        // 刷新期间继续显示上一轮结果：第一批到达时才整表替换，打开面板不会先闪一帧空列表。
        var replacePending = restart;

        return Task.Run(async () =>
        {
            string? error = null;
            var known = new HashSet<string>(StringComparer.Ordinal);
            if (!restart)
                foreach (var item in workspace.SessionPage) known.Add(item.SessionId);
            var finished = false;
            var parkedAt = startFile;
            try
            {
                foreach (var batch in Services.SessionDiscovery.ReadBatches(
                             cwd, Services.SessionDiscovery.DefaultBatchFiles, startFile, ct))
                {
                    var fresh = new List<SessionListItem>(batch.Items.Count);
                    foreach (var session in batch.Items)
                    {
                        if (scopeIds is not null && !scopeIds.Contains(session.SessionId)) continue;
                        // 跨批去重：续读会重读上一批没插进列表的文件，已发出的 id 不再插一次。
                        if (!known.Add(session.SessionId)) continue;
                        fresh.Add(new SessionListItem(
                            session.SessionId,
                            string.IsNullOrWhiteSpace(session.Title) ? "(Untitled session)" : session.Title!,
                            Short(session.UpdatedAt ?? session.CreatedAt),
                            session.NumMessages,
                            session.ModelId,
                            agentName) { UpdatedMs = Services.SessionDiscovery.TimestampMs(session.UpdatedAt ?? session.CreatedAt) });
                    }

                    var replace = replacePending;
                    var inserted = 0;
                    await _ui.InvokeAsync(() =>
                    {
                        if (seq != workspace.SessionPageSeq) return;
                        replacePending = false;
                        inserted = ApplySessionBatch(workspace, fresh, replace, cap,
                            batch.FilesRead, batch.FilesTotal, batch.Done);
                    }).ConfigureAwait(false);

                    // 后发起的刷新已经接管：这一代停在原地，不再写状态。
                    if (seq != workspace.SessionPageSeq) return;
                    if (batch.Done)
                    {
                        finished = true;
                        parkedAt = batch.FilesRead;
                        break;
                    }
                    if (inserted < fresh.Count)
                    {
                        // 撞上首屏上限被截断：这批没进的条目下次从这批开头重读。
                        parkedAt = batch.StartFile;
                        break;
                    }
                    parkedAt = batch.FilesRead;
                    if (Volatile.Read(ref workspace.SessionRevealed) >= cap) break;
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                // 磁盘不可读 / 目录被删：保留已加载的页，把原因暴露到面板上方而不是静默空列表。
                error = ex.Message;
            }

            await _ui.InvokeAsync(() =>
            {
                if (seq != workspace.SessionPageSeq) return;
                workspace.SessionStreamFileOffset = parkedAt;
                workspace.SessionStreamDone = finished;
                workspace.SessionCursor = finished ? null : parkedAt.ToString();
                workspace.SessionLoadError = error;
                workspace.SessionLoadProgress = "";
                workspace.HasMoreSessions = !finished;
                // 无论读取成败都要结束加载态，否则列表会永远停在「加载中」。
                workspace.SessionsLoading = false;
                if (!ReferenceEquals(workspace, _state)) return;
                // 不在当前工作区：缓存已更新，切过去时 ApplyWorkspaceState 会重投影可见列表。
                HasMoreSessions = workspace.HasMoreSessions;
                SessionLoadError = error;
                SessionLoadProgress = "";
                ApplySessionFilter();
            }).ConfigureAwait(false);
        }, ct);
    }

    /// <summary>
    /// 把一批摘要按从新到旧插进分页缓存并增量追加可见行；返回真正插入的条数。
    /// 首屏上限之外的新批会被截断（后台据此从这批开头重读）。
    /// </summary>
    private int ApplySessionBatch(WorkspaceState workspace, List<SessionListItem> items, bool replace, int cap,
        int filesRead, int filesTotal, bool done)
    {
        var page = workspace.SessionPage;
        if (replace) page.Clear();

        var appended = new List<SessionListItem>();
        // 整表替换后可见列表要整表重投影；插到已加载前缀里面也要。
        var reordered = replace;
        var inserted = 0;
        foreach (var item in items)
        {
            if (page.Count >= cap) break;
            item.IsPinned = _pinnedSessions.Contains(item.SessionId);
            var index = InsertIndexFor(page, item);
            page.Insert(index, item);
            inserted++;
            if (index != page.Count - 1 || item.IsPinned) reordered = true;
            else appended.Add(item);
        }
        workspace.SessionRevealed = page.Count;
        workspace.SessionLoadProgress = done
            ? ""
            : $"Loaded {page.Count} recent sessions; reading older history… ({filesRead}/{filesTotal})";
        workspace.HasMoreSessions = !done && !workspace.SessionStreamDone;

        if (!ReferenceEquals(workspace, _state)) return inserted;
        if (reordered) ApplySessionFilter();
        else
        {
            foreach (var item in appended) AppendHistoryRow(item);
            OnPropertyChanged(nameof(SessionCountText));
        }
        HasMoreSessions = workspace.HasMoreSessions;
        SessionLoadProgress = workspace.SessionLoadProgress;
        return inserted;
    }

    /// <summary>从新到旧的二分插入位置（时间戳相同时按 sessionId 升序，与全量排序同一口径）。</summary>
    private static int InsertIndexFor(List<SessionListItem> page, SessionListItem item)
    {
        var lo = 0;
        var hi = page.Count;
        while (lo < hi)
        {
            var mid = lo + (hi - lo) / 2;
            var row = page[mid];
            var byTime = item.UpdatedMs.CompareTo(row.UpdatedMs);
            var order = byTime != 0
                ? -byTime
                : string.CompareOrdinal(item.SessionId, row.SessionId);
            if (order >= 0) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    /// <summary>增量追加一行（顺序已经在尾部）：过滤口径与 <see cref="ApplySessionFilter"/> 一致。</summary>
    private void AppendHistoryRow(SessionListItem item)
    {
        var scopeIds = HistoryWorkerId is { } workerId ? WorkerSessionIds(workerId) : null;
        if (scopeIds is not null && !scopeIds.Contains(item.SessionId)) return;
        // ChatACP 的默认过滤：磁盘没记消息数（null）视为可见，显式少于 5 条的会话不进列表。
        if (item.Messages is int messages && messages < MinHistoryMessages) return;
        item.IsPinned = _pinnedSessions.Contains(item.SessionId);
        item.IsArchived = _archivedSessions.Contains(item.SessionId);
        if (item.IsArchived && !ShowArchivedSessions) return;
        var needle = (SessionFilter ?? "").Trim();
        if (needle.Length > 0 && !SessionMatchesFilter(item, needle)) return;
        var active = HistoryActiveSessionId();
        item.IsActive = active is not null && string.Equals(item.SessionId, active, StringComparison.Ordinal);
        Sessions.Add(item);
    }

    /// <summary>会话历史默认过滤的阈值，与 ChatACP <c>historyList.tsx</c> 的 <c>numMessages &gt;= 5</c> 同源。</summary>
    private const int MinHistoryMessages = 5;

    private void ApplySessionFilter()
    {
        var needle = (SessionFilter ?? "").Trim();
        var active = HistoryActiveSessionId();
        var scopeIds = HistoryWorkerId is { } workerId ? WorkerSessionIds(workerId) : null;
        var page = _state.SessionPage;
        var pinned = _state.PinnedSessions;
        // 过滤在每次按键上跑：整表一次 Reset，逐项 Clear/Add 会让列表为每一行走一遍容器生命周期。
        var rows = new List<SessionListItem>(page.Count);
        foreach (var item in page.OrderByDescending(i => i.IsPinned))
        {
            if (scopeIds is not null && !scopeIds.Contains(item.SessionId)) continue;
            // ChatACP 的默认过滤：磁盘没记消息数（null）视为可见，显式少于 5 条的会话不进列表。
            if (item.Messages is int messages && messages < MinHistoryMessages) continue;
            item.IsPinned = pinned.Contains(item.SessionId);
            item.IsArchived = _archivedSessions.Contains(item.SessionId);
            // 归档态默认折叠在列表之外；用户显式打开「显示已归档」时才回到列表（dsh 口径）。
            if (item.IsArchived && !ShowArchivedSessions) continue;
            if (needle.Length > 0 && !SessionMatchesFilter(item, needle)) continue;
            item.IsActive = active is not null && string.Equals(item.SessionId, active, StringComparison.Ordinal);
            rows.Add(item);
        }
        Sessions.ReplaceAll(rows);
        OnPropertyChanged(nameof(SessionCountText));
    }

    /// <summary>
    /// 会话历史过滤：sessionId 按子串（精确，便于粘贴 id 定位），标题先子串再退化到模糊子序列，
    /// 这样拼错一个字母 / 少打几个字母仍能找到（dsh 0.2.3-alpha.1 的搜索改进）。
    /// </summary>
    private static bool SessionMatchesFilter(SessionListItem item, string needle) =>
        item.SessionId.Contains(needle, StringComparison.OrdinalIgnoreCase)
        || item.Title.Contains(needle, StringComparison.OrdinalIgnoreCase)
        || FuzzyMatcher.Matches(item.Title, needle);

    /// <summary>
    /// 复制会话 ID（历史行按钮 / 命令面板）：ACP session id 是粘贴进 CLI、日志与 MCP 的唯一句柄，
    /// 之前只能从行内小字肉眼抄。复制的写盘由视图执行（见 <see cref="CopyRequested"/>）。
    /// </summary>
    [RelayCommand]
    private void CopySessionId(SessionListItem? item)
    {
        var id = item?.SessionId ?? SessionText;
        if (string.IsNullOrWhiteSpace(id) || string.Equals(id, "unknown", StringComparison.OrdinalIgnoreCase))
        {
            ShowToast("No session ID to copy");
            return;
        }
        CopyRequested?.Invoke(id);
        ShowToast("Session ID copied");
        AddAction("Copied session ID: " + id, "session", "Session ID copied");
    }

    /// <summary>第一步：把条目挂到确认条上（不落盘）。</summary>
    [RelayCommand]
    private void RequestDeleteSession(SessionListItem? item)
    {
        PendingDeleteSession = item;
    }

    [RelayCommand]
    private void CancelDeleteSession() => PendingDeleteSession = null;

    /// <summary>R2：置顶 / 取消置顶（持久化后重排列表）。</summary>
    [RelayCommand]
    private void TogglePinSession(SessionListItem? item)
    {
        if (item is null) return;
        if (!_pinnedSessions.Add(item.SessionId)) _pinnedSessions.Remove(item.SessionId);
        item.IsPinned = _pinnedSessions.Contains(item.SessionId);
        SavePins();
        ApplySessionFilter();
        AddAction(item.IsPinned ? $"Pinned {item.Title}" : $"Unpinned {item.Title}", "session", "");
    }

    /// <summary>R2：把会话标题的编辑条挂到条目上（保存时才写磁盘）。</summary>
    [RelayCommand]
    private void RequestRenameSession(SessionListItem? item)
    {
        if (item is null) return;
        RenamingSession = item;
        RenameSessionTitle = item.Title;
    }

    [RelayCommand]
    private void CancelRenameSession()
    {
        RenamingSession = null;
        RenameSessionTitle = "";
    }

    [RelayCommand]
    private void ConfirmRenameSession()
    {
        var item = RenamingSession;
        var title = RenameSessionTitle.Trim();
        if (item is null || title.Length == 0) return;
        var ok = Services.RemoteSessions.Rename(item.SessionId, title, Cwd);
        RenamingSession = null;
        AddLog(ok ? $"已重命名会话 {item.SessionId} → {title}" : $"重命名失败（未找到）: {item.SessionId}", "session");
        if (ok) AddAction($"Session renamed to {title}", "session", "Session title updated");
        _ = RefreshSessionsAsync();
    }

    /// <summary>R2 / C16：快捷键一览（Ctrl+/ 打开，Esc 关闭）。</summary>
    [RelayCommand]
    private void ToggleShortcuts() => ShortcutsOpen = !ShortcutsOpen;

    /// <summary>X-04：快捷键一览的平铺投影（由单一快捷键表 <see cref="ShortcutTable"/> 生成）。</summary>
    public IReadOnlyList<ShortcutRow> ShortcutList { get; } = ShortcutCatalog.Rows;

    /// <summary>X-04：按作用域分组的快捷键一览（快捷键浮层渲染用）。</summary>
    public IReadOnlyList<ShortcutGroup> ShortcutGroups { get; } = ShortcutCatalog.Groups;

    /// <summary>第二步：按 claim 判定属主并关闭会话后，删除磁盘会话目录并刷新列表（设计 2026-12-18 §5.3）。</summary>
    [RelayCommand]
    private async Task ConfirmDeleteSessionAsync()
    {
        var item = PendingDeleteSession;
        if (item is null) return;
        PendingDeleteSession = null;
        // 另一活窗口持有属主 / 正在接管：不能替它关闭会话，直接拒绝。
        var store = _state.LeaderClaims;
        var claim = store?.Read(item.SessionId, Cwd);
        if (store is not null && (store.IsOwnedByOther(claim) || store.HasForeignLiveTakeover(claim)))
        {
            ShowToast("This session is in use by another window and cannot be deleted");
            AddLog($"拒绝删除正被其它窗口使用的会话 {item.SessionId}", "session");
            return;
        }
        if (FindRuntime(item.SessionId) is { } live)
        {
            // 本窗口打开的会话：先走页签关闭流程（含 leader session/close），再删磁盘目录。
            await CloseSessionRuntimeForDeleteAsync(live).ConfigureAwait(true);
            if (FindRuntime(item.SessionId) is not null)
            {
                ShowToast($"Failed to close the session ({live.LocalId}); try again later");
                AddLog($"删除中止：会话未能关闭 {item.SessionId}", "session");
                return;
            }
        }
        else
        {
            // 无主常驻会话：经临时控制连接让 leader 关闭（无 claim / 他窗口属主不关）。
            await CloseLeaderSessionRemotelyAsync(item.SessionId, Cwd, "delete").ConfigureAwait(true);
        }
        // 主从工作区：删除 Worker 会话后释放槽位（下次新建复用 devN）。
        MasterWorkerStore.ReleaseSession(Cwd, null, item.SessionId);
        var ok = Services.RemoteSessions.Delete(item.SessionId, Cwd);
        AddLog(ok ? $"已删除会话 {item.SessionId}" : $"删除会话失败（未找到或目录被占用）: {item.SessionId}", "session");
        if (ok) AddAction($"Deleted session {item.Title}", "session", "Session removed from disk");
        _ = RefreshSessionsAsync();
    }

    private static string Short(string? iso)
    {
        if (iso is null || !DateTimeOffset.TryParse(iso, out var when)) return iso ?? "-";
        return when.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    }

    [RelayCommand(CanExecute = nameof(CanLoadSession))]
    private async Task LoadSessionAsync(SessionListItem? item)
    {
        if (item is null) return;

        // C4：worker 作用域下把磁盘会话挂回该 worker 的进程（session/load → 新标签页）。
        if (HistoryWorkerId is { } workerId)
        {
            HistoryOpen = false;
            try
            {
                var info = await _workers.LoadSessionAsync(workerId, item.SessionId).ConfigureAwait(false);
                Post(() =>
                {
                    RefreshWorkerSessionTabs();
                    AddAction($"worker {workerId} loaded session {item.Title}", "worker",
                        $"Worker session loaded: {item.Title}");
                    if (info is not null) SelectedWorker = Workers.FirstOrDefault(w => w.Id == workerId);
                });
            }
            catch (Exception ex)
            {
                Post(() => AddLog($"worker 载入会话失败：{ex.Message}", "worker"));
            }
            return;
        }

        if (RuntimeWithSession(item.SessionId) is { } existing)
        {
            HistoryOpen = false;
            ActivateSession(existing);
            return;
        }

        // 主从工作区 Worker 历史：按槽位目录新建绑定运行时并载入，不挤进 Master 的连接。
        if (MasterWorkerStore.IsWorkerSession(_state.Cwd, item.SessionId))
        {
            HistoryOpen = false;
            await CreateSessionAsync(item.SessionId, item.Title, workspace: _state).ConfigureAwait(false);
            return;
        }

        // session/load 只能发给已建立的连接：本工作区没有在跑的 agent 就载不进来。入口此时是灰的
        //（CanOpenHistory / CanLoadSession）；这里再兜一次，覆盖快捷键 / 代码调用。
        var runtime = _activeSession;
        if (runtime is null || runtime.Session?.IsAlive != true)
        {
            HistoryOpen = false;
            ShowToast("No running agent in this workspace; cannot load the session");
            return;
        }

        HistoryOpen = false;
        // 复用当前 agent 连接：在同一个进程上发 session/load 换掉这条连接的当前会话，
        // 不再为一条历史新起 agent（旧实现走 CreateSessionAsync，每点一次都多一个进程）。
        // 载入在飞时 LoadingSessionId 会让 RuntimeWithSession 命中，重复点击只切视图。
        await LoadIntoAgentAsync(runtime, item.SessionId, item.Title, replay: true).ConfigureAwait(false);
    }

    /// <summary>正在载入（session/load 在飞）的会话 id，防止同一历史条目被重复点开。</summary>
    private readonly HashSet<string> _loadingSessions = new(StringComparer.Ordinal);

    /// <summary>
    /// 回放进度浮条：session/load 期间整段历史由 agent 逐条推回，会话流几十秒是空的，
    /// 一条不会变的「正在载入」提示会被当成卡死。浮条每秒刷新条数与秒数，让「还在动」可见。
    /// </summary>
    [ObservableProperty]
    private bool _replayActive;

    // 回放期渲染窗口冻结、会话流是空的：空态要跟着回放开关收起，避免「开始对话」叠在进度浮条上。
    partial void OnReplayActiveChanged(bool value) => OnPropertyChanged(nameof(IsTranscriptEmpty));

    [ObservableProperty]
    private string _replayText = "";

    private readonly IUiTimer _replayTicker;

    /// <summary>回放浮条：有回放会话时每秒重算；条数为 0 也走秒数，避免「看着像卡死」。</summary>
    public void UpdateReplayBanner()
    {
        var target = _activeSession;
        if (target is null || !target.Replaying)
        {
            ReplayActive = false;
            _replayTicker.Stop();
            return;
        }

        var seconds = Math.Max(0, (int)(DateTimeOffset.UtcNow - target.ReplayStartedAt).TotalSeconds);
        var count = target.ReplayCount > 0 ? $"{target.ReplayCount:N0} received · " : "";
        ReplayActive = true;
        ReplayText = $"{target.ReplayLabel}… {count}{seconds}s";
        if (!_replayTicker.IsEnabled) _replayTicker.Start();
    }

    /// <summary>按 ACP sessionId 找已打开的会话（历史列表去重用）。</summary>
    /// <summary>按 agent 侧 sessionId 找运行时；`session/load` 在飞的会话靠 <see cref="SessionRuntime.LoadingSessionId"/> 命中。</summary>
    private SessionRuntime? RuntimeWithSession(string sessionId)
        => string.IsNullOrEmpty(sessionId)
            ? null
            : _sessionRuntimes.FirstOrDefault(r =>
                string.Equals(r.SessionId, sessionId, StringComparison.Ordinal) ||
                string.Equals(r.LoadingSessionId, sessionId, StringComparison.Ordinal));

    /// <summary>
    /// 免重放续会：与 <see cref="LoadSessionAsync"/> 同样装上下文，但丢掉回放行，续会后会话流为空。
    /// 对齐 ChatACP 历史列表的 resume 行内动作。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanLoadSession))]
    private async Task ResumeSessionAsync(SessionListItem? item)
    {
        if (item is null) return;
        // worker 作用域的续会仍走 worker 标签页（其历史本就不进主会话流）。
        if (HistoryWorkerId is not null)
        {
            await LoadSessionAsync(item).ConfigureAwait(false);
            return;
        }
        // 主从工作区 Worker 历史：按槽位目录新建绑定运行时并续会。
        if (MasterWorkerStore.IsWorkerSession(_state.Cwd, item.SessionId))
        {
            HistoryOpen = false;
            await CreateSessionAsync(item.SessionId, item.Title, workspace: _state).ConfigureAwait(false);
            return;
        }
        // 与载入同一条门槛：session/load 只能发给已建立的连接。
        if (_activeSession is not { } runtime || runtime.Session?.IsAlive != true)
        {
            HistoryOpen = false;
            ShowToast("No running agent in this workspace; cannot resume the session");
            return;
        }
        HistoryOpen = false;
        await LoadIntoAgentAsync(runtime, item.SessionId, item.Title, replay: false).ConfigureAwait(false);
    }

    /// <summary>当前工作区是否有在跑的 agent：主会话的 session/load 只作用于已建立的连接。</summary>
    [ObservableProperty]
    private bool _hasLiveAgent;

    /// <summary>历史条目的「载入」能否点：worker 作用域挂回 worker 进程，主会话要求本工作区有 agent。</summary>
    private bool CanLoadSession() => HistoryWorkerId is not null || HasLiveAgent;

    /// <summary>按 agent 进程存活性刷新载入入口（建会话 / 进程退出 / 关会话都要过一遍）。</summary>
    private void RefreshAgentAvailability()
    {
        var live = _sessionRuntimes.Any(r => r.Session?.IsAlive == true);
        if (live == HasLiveAgent) return;
        HasLiveAgent = live;
        LoadSessionCommand.NotifyCanExecuteChanged();
        ResumeSessionCommand.NotifyCanExecuteChanged();
        ToggleHistoryCommand.NotifyCanExecuteChanged();
        if (!live && HistoryWorkerId is null) HistoryOpen = false;
    }

    /// <summary>在已启动的连接上换会话：清空会话流与重放收尾编排归 <see cref="SessionController.LoadAsync"/>。</summary>
    private Task LoadIntoAgentAsync(SessionRuntime runtime, string sessionId, string? title, bool replay)
        => runtime.Controller!.LoadAsync(sessionId, title ?? "", replay);
    // ───────────────────────────── 导出 ─────────────────────────────

    private async Task ExportAsync()
    {
        // Agent 表面导出 Agent 自己的会话：落到 Agent 存储根下的 exports，不写工作区、不读工作区会话。
        if (SuperSurfaceRouting.RoutesExportToSuper(_superSurfaceActive))
        {
            if (_superStore is not { } superStore)
            {
                ShowToast("Start the Coordinator before exporting");
                return;
            }
            var superDir = Path.Combine(superStore.Root, "exports");
            Directory.CreateDirectory(superDir);
            var superPath = Path.Combine(superDir, $"agent-{DateTime.Now:yyyyMMdd-HHmmss}.md");
            var superText = new StringBuilder();
            superText.Append("# Coax Coordinator export\n\n");
            superText.Append("- agent: Coordinator\n");
            if (SessionText.Length > 0) superText.Append("- session_id: ").Append(SessionText).Append('\n');
            if (ActiveSessionTitle.Length > 0) superText.Append("- title: ").Append(ActiveSessionTitle).Append('\n');
            superText.Append("- exportedAt: ").Append(DateTimeOffset.UtcNow.ToString("O")).Append("\n\n");
            TranscriptMarkdown.Append(superText, Rows);
            await File.WriteAllTextAsync(superPath, superText.ToString()).ConfigureAwait(false);
            Post(() => AddAction("Exported " + superPath, "export", "Exported " + Path.GetFileName(superPath)));
            return;
        }

        // 导出落到当前工作区的 .vscode/exports，不再写 ~/.chatacp/exports。
        var dir = Path.Combine(Cwd, ".vscode", "exports");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"coax-{DateTime.Now:yyyyMMdd-HHmmss}.md");

        var sb = new StringBuilder();
        // 头部字段与 ChatACP buildSessionExportMarkdown 同构（agent / session_id / title / exportedAt）；
        // 会话流部分由 AppendTranscriptMarkdown 冻结成同一套标记。
        sb.Append("# Coax session export\n\n");
        sb.Append("- agent: ").Append(AgentText).Append('\n');
        if (SessionText.Length > 0) sb.Append("- session_id: ").Append(SessionText).Append('\n');
        if (ActiveSessionTitle.Length > 0) sb.Append("- title: ").Append(ActiveSessionTitle).Append('\n');
        sb.Append("- exportedAt: ").Append(DateTimeOffset.UtcNow.ToString("O")).Append("\n\n");

        TranscriptMarkdown.Append(sb, Rows);

        await File.WriteAllTextAsync(path, sb.ToString()).ConfigureAwait(false);
        Post(() => AddAction("Exported " + path, "export", "Exported " + Path.GetFileName(path)));
    }

    /// <summary>session_export MCP 入口：按 caller / workerId / cwd 取目标会话并落盘。</summary>
    private async Task<JsonObject> ExportSessionFromMcpAsync(WorkspaceState state, string caller,
        string? workerId, string? cwd, bool includeThoughts, CancellationToken ct)
    {
        var service = new SessionExportService(state.Cwd,
            (role, id, targetCwd) => ResolveSessionForExport(state, role, id, targetCwd),
            line => AddLog(line, "session-export"));
        var result = await service.ExportAsync(caller, workerId, cwd, includeThoughts, ct).ConfigureAwait(false);
        return new JsonObject
        {
            ["ok"] = result.Ok,
            ["error"] = result.Error,
            ["path"] = result.Path,
            ["relativePath"] = result.RelativePath,
            ["session_id"] = result.SessionId,
            ["agent"] = result.AgentName,
            ["records"] = result.Records,
            ["bytes"] = result.Bytes,
            ["exportedAt"] = result.ExportedAt,
        };
    }

    /// <summary>primary → 自身会话；worker → 指定 / 焦点 worker 的会话。</summary>
    private SessionExportSnapshot? ResolveSessionForExport(WorkspaceState state, string caller,
        string? workerId, string? cwd)
    {
        var target = state;
        if (!string.IsNullOrWhiteSpace(cwd))
        {
            var normalized = NormalizeExportPath(cwd);
            target = _sessionRuntimes
                .Select(r => r.Workspace)
                .Where(w => w is not null)
                .Select(w => w!)
                .FirstOrDefault(w => string.Equals(NormalizeExportPath(w.Cwd), normalized,
                    StringComparison.OrdinalIgnoreCase)) ?? state;
        }

        var isWorker = string.Equals(caller, McpPolicy.WorkerCaller, StringComparison.Ordinal)
                       || !string.IsNullOrWhiteSpace(workerId);
        if (isWorker)
        {
            var pool = target.Runtime?.Workers;
            if (pool is null) return null;
            var item = workerId is { Length: > 0 }
                ? pool.List().FirstOrDefault(w => string.Equals(w.WorkerId, workerId, StringComparison.Ordinal))
                : pool.List().FirstOrDefault();
            if (item is null) return null;
            var localId = pool.ActiveSessionLocalId(item.WorkerId) ?? "";
            var rows = pool.Messages(item.WorkerId, localId)
                .Select(m => ToTranscriptRow(m, item.Cwd ?? target.Cwd)).ToList();
            return new SessionExportSnapshot(item.AgentName, null, item.Label, rows,
                item.WorkerId, item.Duty, item.Cwd);
        }

        var runtime = _sessionRuntimes.FirstOrDefault(r => ReferenceEquals(r, target.ActiveSession))
                      ?? _sessionRuntimes.FirstOrDefault(r => ReferenceEquals(r.Workspace, target));
        if (runtime is null) return null;
        return new SessionExportSnapshot(AgentText, runtime.Session!.SessionId, runtime.TrajectoryTitle,
            runtime.Rows.ToList());
    }

    private static string NormalizeExportPath(string path)
    {
        try { return Path.GetFullPath(path).TrimEnd('\\', '/'); }
        catch (Exception) { return path.TrimEnd('\\', '/'); }
    }
}
