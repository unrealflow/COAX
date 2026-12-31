using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core.Acp;
using ChatACP.WorkerServer.Core.Workers;

namespace Coax.Acp;

/// <summary>
/// GrokSession 的 per-session 状态机（B4-3）：会话 id / 焦点与列表、initialize 与
/// session/new / load / prompt / cancel / set_model / set_mode / set_config_option、
/// 上下文窗口按会话缓存与并发去重（CAS 单飞）、交互卡片挂起表与取消域、反向请求分派。
/// 连接 / 传输由 <see cref="GrokConnection"/> 持有，公共门面为 <see cref="GrokSession"/>。
/// </summary>
internal sealed class GrokSessionState
{
    private readonly GrokSession _owner;

    private IReadOnlyList<JsonObject>? _sessionMcpServers;

    private sealed class PendingInteraction(string? toolCallId)
    {
        public string? ToolCallId { get; } = toolCallId;
        public TaskCompletionSource<object?> Dismissed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<object?> Completion { get; set; } = Task.FromResult<object?>(null);
    }

    private readonly Dictionary<string, PendingInteraction> _pendingInteractions =
        new(StringComparer.Ordinal);

    private readonly object _interactionGate = new();

    private readonly CancellationTokenSource _sessionCts = new();

    public GrokInitializeResult? InitializeResult { get; private set; }

    public IReadOnlyList<GrokModelInfo> Models { get; internal set; } = [];

    public string? CurrentModelId { get; internal set; }

    public IReadOnlyList<GrokSessionMode> Modes { get; internal set; } = [];

    public string? CurrentModeId { get; internal set; }

    public IReadOnlyList<GrokConfigOption> ConfigOptions { get; internal set; } = [];

    /// <summary>
    /// 每条会话的 mode / configOptions 快照。多会话连接（worker 标签页）各存一份：
    /// 后台会话的上报不再覆盖焦点会话的显示，切焦点时按快照还原。
    /// </summary>
    private sealed class SessionConfigSnapshot
    {
        public string? ModeId { get; set; }
        public IReadOnlyList<GrokConfigOption> Options { get; set; } = [];
    }

    private readonly Dictionary<string, SessionConfigSnapshot> _configBySession = new(StringComparer.Ordinal);

    /// <summary>指定会话的当前模式 id；没有快照时退回连接级值。</summary>
    public string? ModeIdForSession(string? sessionId)
    {
        var sid = string.IsNullOrEmpty(sessionId) ? SessionId : sessionId;
        if (sid is { Length: > 0 })
        {
            lock (_configBySession)
            {
                if (_configBySession.TryGetValue(sid, out var snapshot)
                    && snapshot.ModeId is { Length: > 0 } mode)
                    return mode;
            }
        }
        return CurrentModeId;
    }

    /// <summary>指定会话的配置项；没有快照时退回连接级值。</summary>
    public IReadOnlyList<GrokConfigOption> ConfigOptionsForSession(string? sessionId)
    {
        var sid = string.IsNullOrEmpty(sessionId) ? SessionId : sessionId;
        if (sid is { Length: > 0 })
        {
            lock (_configBySession)
            {
                if (_configBySession.TryGetValue(sid, out var snapshot) && snapshot.Options.Count > 0)
                    return snapshot.Options;
            }
        }
        return ConfigOptions;
    }

    private SessionConfigSnapshot SnapshotFor(string sessionId)
    {
        lock (_configBySession)
        {
            if (!_configBySession.TryGetValue(sessionId, out var snapshot))
            {
                snapshot = new SessionConfigSnapshot();
                _configBySession[sessionId] = snapshot;
            }
            return snapshot;
        }
    }

    /// <summary>把当前连接级 mode / configOptions 记到会话名下（session/new / load 成功时调用）。</summary>
    private void RememberSessionConfig(string? sessionId)
    {
        var sid = string.IsNullOrEmpty(sessionId) ? SessionId : sessionId;
        if (string.IsNullOrEmpty(sid)) return;
        var snapshot = SnapshotFor(sid);
        if (CurrentModeId is { Length: > 0 } mode) snapshot.ModeId = mode;
        if (ConfigOptions.Count > 0) snapshot.Options = ConfigOptions;
    }

    private bool IsFocusedSession(string? sessionId) =>
        string.IsNullOrEmpty(sessionId)
        || string.Equals(sessionId, SessionId, StringComparison.Ordinal)
        || (LoadingSessionId is { Length: > 0 } loading && string.Equals(sessionId, loading, StringComparison.Ordinal));

    public string? SessionId { get; internal set; }

    /// <summary><c>session/load</c> 在途的目标会话 id：加载期间该会话的回放帧要放行。</summary>
    public string? LoadingSessionId { get; internal set; }

    /// <summary>会话 id 是否属于本连接（<c>session/new</c> / <c>session/load</c> 登记过）。</summary>
    public bool KnowsSession(string sessionId)
    {
        lock (_sessionIds) return _sessionIds.Contains(sessionId);
    }

    private readonly List<string> _sessionIds = [];

    /// <summary>登记本连接创建的会话 id（session/new / load 成功时；去重）。</summary>
    private void AddSessionId(string sessionId)
    {
        if (string.IsNullOrEmpty(sessionId)) return;
        lock (_sessionIds)
        {
            if (!_sessionIds.Contains(sessionId)) _sessionIds.Add(sessionId);
        }
    }

    public IReadOnlyList<string> SessionIds
    {
        get
        {
            lock (_sessionIds) return [.. _sessionIds];
        }
    }

    private readonly HashSet<string> _childSessions = new(StringComparer.Ordinal);

    /// <summary>
    /// 登记子代理的 child session id（<c>subagent_spawned</c> 通知；缺 <c>child_session_id</c> 时退回
    /// <c>subagent_id</c>，与 ChatACP 同口径）。子会话的流按它路由进子代理卡片，不进主会话流。
    /// </summary>
    public void RememberChildSession(string? childSessionId)
    {
        if (string.IsNullOrEmpty(childSessionId)) return;
        lock (_childSessions) _childSessions.Add(childSessionId);
    }

    /// <summary>报文是否来自本连接的子代理子会话（只进卡片，不落父档案）。</summary>
    public bool KnowsChildSession(string? sessionId)
    {
        if (string.IsNullOrEmpty(sessionId)) return false;
        lock (_childSessions) return _childSessions.Contains(sessionId);
    }

    public bool ActivateSession(string sessionId)
    {
        lock (_sessionIds)
        {
            if (!_sessionIds.Contains(sessionId)) return false;
        }

        SessionId = sessionId;
        // 切焦点按该会话的快照还原模式与配置：多会话连接共用一份连接级字段。
        lock (_configBySession)
        {
            if (_configBySession.TryGetValue(sessionId, out var snapshot))
            {
                if (snapshot.ModeId is { Length: > 0 } mode) CurrentModeId = mode;
                if (snapshot.Options.Count > 0) ConfigOptions = snapshot.Options;
            }
        }
        _owner.RaiseSessionConfigChanged();
        _owner.Emit($"session/focus -> {sessionId}");
        return true;
    }

    public string? LoadedCwd { get; internal set; }

    public bool LastLoadFellBack { get; private set; }

    public string? LastLoadError { get; private set; }

    public Func<GrokPermissionRequest, Task<string?>>? PermissionSelector { get; set; }

    public Func<JsonObject, Task<JsonObject>>? ElicitationHandler { get; set; }

    public Func<JsonObject, Task<JsonObject>>? ExitPlanModeHandler { get; set; }

    /// <summary>
    /// grok 原生提问（<c>x.ai/ask_user_question</c>）：返回 <c>AskUserQuestionExtResponse</c>
    /// （accepted / cancelled / skip_interview）。未接线时回 <c>cancelled</c>，空对象会让工具失败。
    /// </summary>
    public Func<JsonObject, Task<JsonObject>>? AskUserQuestionHandler { get; set; }

    public IReadOnlyDictionary<string, int> ReverseRequestCounts
    {
        get
        {
            lock (_reverseGate) return new Dictionary<string, int>(_reverseCounts, StringComparer.Ordinal);
        }
    }

    private readonly Dictionary<string, int> _reverseCounts = new(StringComparer.Ordinal);

    private readonly object _reverseGate = new();

    private readonly Dictionary<string, int> _sessionContextWindows = new(StringComparer.Ordinal);

    private readonly object _contextGate = new();

    private volatile bool _sessionInfoUnavailable;

    private sealed class ContextWindowRefreshSlot(string sessionId, Task<int?> task)
    {
        public string SessionId { get; } = sessionId;
        public Task<int?> Task { get; } = task;
    }

    private ContextWindowRefreshSlot? _contextWindowRefresh;

    public GrokSessionState(GrokSession owner)
    {
        _owner = owner;
    }


    internal IReadOnlyList<JsonObject>? SessionMcpServers
    {
        get => _sessionMcpServers;
        set => _sessionMcpServers = value;
    }

    /// <summary>把 initialize 结果落到会话状态（initialize 握手与重连候选共用）。</summary>
    internal void ApplyInitialize(GrokInitializeResult result)
    {
        InitializeResult = result;
        Models = result.Models.AvailableModels;
        CurrentModelId = result.Models.CurrentModelId ?? _owner.Options.Model;
    }

    /// <summary>DisposeAsync 编排：取消会话级取消令牌（终端桥在途操作随之收敛）。</summary>
    internal void CancelSessionToken()
    {
        try { _sessionCts.Cancel(); } catch { /* disposed */ }
    }

    internal void DisposeSessionToken()
    {
        try { _sessionCts.Dispose(); } catch { /* disposed */ }
    }


    public async Task<GrokAuthResult> AuthenticateAsync(string methodId, CancellationToken ct = default)
    {
        try
        {
            await _owner.Connection.Client.RequestAsync(GrokProtocol.Authenticate, new JsonObject { ["methodId"] = methodId },
                _owner.Options.NewSessionTimeoutMs, ct).ConfigureAwait(false);
            _owner.Emit($"authenticate({methodId}) -> ok");
            return new GrokAuthResult(true, null);
        }
        catch (Exception ex)
        {
            _owner.Emit($"authenticate({methodId}) -> failed: {ex.Message}");
            return new GrokAuthResult(false, ex.Message);
        }
    }

    public async Task<GrokSessionCreated> NewSessionAsync(
        IReadOnlyList<JsonObject>? mcpServers = null, CancellationToken ct = default)
    {
        // 新会话用启动 cwd：清掉上一次 session/load 记下的真实 cwd（claim 键随之回到启动 cwd）。
        LoadedCwd = null;
        var servers = new JsonArray();
        if (mcpServers is not null)
        {
            foreach (var s in mcpServers) servers.Add(s.DeepClone());
        }
        // 宿主崩溃恢复时用同一份 MCP 声明 session/load，载回来的会话仍带宿主 MCP。
        _sessionMcpServers = servers.OfType<JsonObject>().Select(s => (JsonObject)s.DeepClone()).ToArray();

        var result = await _owner.Connection.Client.RequestAsync(GrokProtocol.SessionNew, new JsonObject
        {
            ["cwd"] = _owner.Options.Cwd,
            ["mcpServers"] = servers,
            ["_meta"] = BuildMcpConfigMeta(servers),
        }, _owner.Options.NewSessionTimeoutMs, ct).ConfigureAwait(false);

        var created = GrokSessionCreated.Parse(result);
        SessionId = created.SessionId;
        if (_owner.TerminalBridge is not null) _owner.TerminalBridge.SessionId = SessionId;
        AddSessionId(created.SessionId);

        Models = created.Models.AvailableModels;
        CurrentModelId = created.Models.CurrentModelId ?? CurrentModelId;
        Modes = created.Modes.AvailableModes;
        CurrentModeId = created.Modes.CurrentModeId ?? CurrentModeId;
        if (created.ConfigOptions.Count > 0) ConfigOptions = created.ConfigOptions;
        RememberSessionConfig(SessionId);
        // 证据口径：数量 + 实际下发的服务器名，便于核对「预设声明的 MCP 是否真的带上了」。
        var serverNames = string.Join(",", servers.Select(s =>
            s is JsonObject o && o["name"] is { } n &&
            n.GetValueKind() == System.Text.Json.JsonValueKind.String
                ? n.GetValue<string>()
                : "?"));
        _owner.Emit($"session/new -> {created.SessionId} (models={Models.Count}, modes={Modes.Count}, " +
             $"mcpServers={servers.Count}[{serverNames}])");
        // 新会话的有效窗口先按模型元数据算；异步问一次 agent 的 session/info（可能带 override）。
        SetSessionContextWindow(null);
        _ = RefreshContextWindowAsync();
        await ApplyLeaderSessionOptionsAsync(ct).ConfigureAwait(false);
        return created;
    }

    public async Task<GrokSessionCreated> LoadSessionAsync(
        string sessionId,
        IReadOnlyList<JsonObject>? mcpServers = null,
        CancellationToken ct = default)
    {
        if (mcpServers is not null)
            _sessionMcpServers = mcpServers.Select(s => (JsonObject)s.DeepClone()).ToArray();
        var created = await LoadSessionCoreAsync(_owner.Connection.Client, sessionId, mcpServers, allowFallback: true, ct)
            .ConfigureAwait(false);
        await ApplyLeaderSessionOptionsAsync(ct).ConfigureAwait(false);
        return created;
    }

    internal async Task<GrokSessionCreated> LoadSessionCoreAsync(AcpClient client, string sessionId,
        IReadOnlyList<JsonObject>? mcpServers, bool allowFallback, CancellationToken ct)
    {
        LastLoadFellBack = false;
        LastLoadError = null;

        // 只有 agent 显式声明 loadSession=false 才跳过；缺这个键按「未声明」处理、照常尝试，
        // 否则会把支持 loadSession 的 agent 误判成不支持（Grok 1.0.77 声明为 true）。
        if (InitializeResult is { } caps &&
            caps.AgentCapabilities.ContainsKey("loadSession") &&
            !caps.LoadSession)
        {
            if (!allowFallback)
                throw new InvalidOperationException("agent declared loadSession=false");
            LastLoadFellBack = true;
            LastLoadError = "agent 声明 loadSession=false";
            _owner.Emit("session/load 跳过：agent 声明 loadSession=false，改为 session/new");
            return await NewSessionAsync(mcpServers, ct).ConfigureAwait(false);
        }

        // Grok 只认 summary.json 里记下的 cwd 形态：正斜杠 / 未规范化路径会 FS_NOT_FOUND。
        // 查找会扫磁盘（首个会话时可能上千条 summary），放到线程池，避免卡住 UI 线程。
        var loadCwd = _owner.Options.Remote is not null
            ? _owner.Options.Cwd
            : await Task.Run(() => GrokSessionDisk.ResolveLoadCwd(sessionId, _owner.Options.Cwd), ct)
                .ConfigureAwait(false);
        var servers = new JsonArray();
        if (mcpServers is not null)
        {
            // 与 session/new 同一份（DeepClone 避免 JsonNode 二主）。
            foreach (var s in mcpServers) servers.Add(s.DeepClone());
        }

        try
        {
            LoadingSessionId = sessionId;
            var result = await client.RequestAsync(GrokProtocol.SessionLoad, new JsonObject
            {
                ["sessionId"] = sessionId,
                ["cwd"] = loadCwd,
                ["mcpServers"] = servers,
                ["_meta"] = BuildMcpConfigMeta(servers),
            }, _owner.Options.LoadSessionTimeoutMs, ct).ConfigureAwait(false);

            var created = GrokSessionCreated.Parse(result);
            SessionId = string.IsNullOrEmpty(created.SessionId) ? sessionId : created.SessionId;
            if (_owner.TerminalBridge is not null) _owner.TerminalBridge.SessionId = SessionId;
            AddSessionId(SessionId);

            Models = created.Models.AvailableModels;
            CurrentModelId = created.Models.CurrentModelId ?? CurrentModelId;
            Modes = created.Modes.AvailableModes;
            CurrentModeId = created.Modes.CurrentModeId ?? CurrentModeId;
            if (created.ConfigOptions.Count > 0) ConfigOptions = created.ConfigOptions;
            RememberSessionConfig(SessionId);
            LoadedCwd = loadCwd;
            _owner.Emit($"session/load -> {SessionId} (cwd={loadCwd}, modes={Modes.Count}, mcpServers={servers.Count})");
            // 载回的会话有自己的有效窗口（可能带 override）：先按模型元数据，再异步问一次。
            SetSessionContextWindow(null);
            _ = RefreshContextWindowAsync();
            return created;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // 会话已被删 / 版本不兼容 / cwd 形态不合：回退新会话，至少留下可用输入框。
            // leader 重连路径禁止回退（allowFallback=false）：换新会话会丢用户的会话身份。
            if (!allowFallback)
                throw new InvalidOperationException("session/load failed: " + ex.Message, ex);
            LastLoadFellBack = true;
            LastLoadError = ex.Message;
            _owner.Emit($"session/load 失败（{sessionId}）：{ex.Message}；回退 session/new");
            return await NewSessionAsync(mcpServers, ct).ConfigureAwait(false);
        }
        finally
        {
            if (string.Equals(LoadingSessionId, sessionId, StringComparison.Ordinal))
                LoadingSessionId = null;
        }
    }

    private async Task ApplyLeaderSessionOptionsAsync(CancellationToken ct)
    {
        if (!_owner.IsLeaderAttached || string.IsNullOrWhiteSpace(_owner.Options.ReasoningEffort)) return;
        try
        {
            await SetConfigOptionAsync("reasoning_effort", _owner.Options.ReasoningEffort, null, ct)
                .ConfigureAwait(false);
            _owner.Emit($"[leader] reasoning_effort={_owner.Options.ReasoningEffort}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _owner.Emit($"[leader] reasoning_effort 应用失败：{ex.Message}");
        }
    }

    private static JsonObject BuildMcpConfigMeta(JsonArray? servers)
    {
        var config = new JsonObject();
        if (servers is not null)
        {
            foreach (var node in servers)
            {
                if (node is not JsonObject server) continue;
                var name = Json.StrOf(server, "name");
                if (string.IsNullOrEmpty(name)) continue;
                config[name] = new JsonObject { ["startupTimeoutMs"] = GrokSession.McpStartupTimeoutMs };
            }
        }
        return new JsonObject { ["mcpConfig"] = config };
    }

    public async Task<bool> UpdateMcpServersAsync(
        IReadOnlyList<JsonObject> servers, int timeoutMs = 20_000, CancellationToken ct = default)
    {
        var sessionId = SessionId;
        if (string.IsNullOrEmpty(sessionId)) return false;
        var list = new JsonArray();
        foreach (var server in servers) list.Add(server.DeepClone());
        try
        {
            await _owner.Connection.Client.RequestAsync(GrokProtocol.Vendor.McpServersUpdateMethod, new JsonObject
            {
                ["sessionId"] = sessionId,
                ["mcpServers"] = list,
            }, timeoutMs, ct).ConfigureAwait(false);
            _owner.Emit($"_x.ai/session/update_mcp_servers -> ok ({list.Count})");
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _owner.Emit($"_x.ai/session/update_mcp_servers 失败：{ex.Message}");
            return false;
        }
    }

    public async Task<GrokPromptResult> PromptAsync(string? sessionId, IReadOnlyList<JsonObject> blocks,
        CancellationToken ct = default)
    {
        // 重连拥有连接期间，新回合在这里等它收敛；放弃重连后明确失败，
        // 避免把 prompt 打进已经断开的旧通道（ChatACP ensureReady §5.6）。
        if (_owner.IsRecovering) await _owner.WaitForReconnectAsync(ct).ConfigureAwait(false);
        if (_owner.LeaderUnavailable)
            throw new InvalidOperationException("leader 重连失败，回合未发送（会话不可用）");
        if (_owner.HostUnavailable)
            throw new InvalidOperationException("agent 宿主恢复失败，回合未发送（会话不可用）");

        // 真实的 live 回合是回放边界的终点：从这里起的帧一定是本回合的实时更新。
        _owner.ClearReplaySettle();

        var target = sessionId ?? SessionId;
        if (target is null) throw new InvalidOperationException("session not created");

        var prompt = new JsonArray();
        foreach (var b in blocks) prompt.Add(b.DeepClone());

        _owner.Transcript.Add(TranscriptEntryKind.UserPrompt,
            string.Join("\n", blocks.Where(b => Json.StrOf(b, "type") == "text").Select(b => Json.StrOf(b, "text") ?? "")));

        var result = await _owner.Connection.Client.RequestAsync(GrokProtocol.SessionPrompt, new JsonObject
        {
            ["sessionId"] = target,
            ["prompt"] = prompt,
        }, timeoutMs: 0, ct).ConfigureAwait(false);

        var parsed = GrokPromptResult.Parse(result);
        _owner.Transcript.AddPromptResult(parsed);
        _owner.Emit($"prompt -> stopReason={parsed.StopReason} tokens={parsed.Usage?.TotalTokens?.ToString() ?? "?"}");
        // 回合结束问一次会话窗口：override（如 grok-4.7 的 500k）只在这个扩展里可见。
        _ = RefreshContextWindowAsync();
        return parsed;
    }

    public Task CancelAsync(string? sessionId)
    {
        var target = sessionId ?? SessionId;
        if (target is not null)
        {
            _owner.Connection.Client.Notify(GrokProtocol.SessionCancel, new JsonObject { ["sessionId"] = target });
        }
        var released = _owner.Connection.Client.CancelPendingByMethod(GrokProtocol.SessionPrompt,
            new OperationCanceledException("session cancelled by user"), target);
        // A cancelled turn must not leave stale permission / elicitation cards behind.
        CancelInteractions();
        _owner.Emit($"session/cancel (released {released} pending prompt)");
        return Task.CompletedTask;
    }

    public async Task SetModelAsync(string modelId, string? sessionId, CancellationToken ct = default)
    {
        var target = sessionId ?? SessionId;
        if (target is null) throw new InvalidOperationException("session not created");
        await _owner.Connection.Client.RequestAsync(GrokProtocol.SessionSetModel, new JsonObject
        {
            ["sessionId"] = target,
            ["modelId"] = modelId,
        }, 30_000, ct).ConfigureAwait(false);
        CurrentModelId = modelId;
        _owner.Emit($"session/set_model -> {modelId}");
        SetSessionContextWindow(null);
        _ = RefreshContextWindowAsync();
    }

    public async Task SetModeAsync(string modeId, string? sessionId, CancellationToken ct = default)
    {
        var target = sessionId ?? SessionId;
        if (target is null) throw new InvalidOperationException("session not created");
        await _owner.Connection.Client.RequestAsync(GrokProtocol.SessionSetMode, new JsonObject
        {
            ["sessionId"] = target,
            ["modeId"] = modeId,
        }, 30_000, ct).ConfigureAwait(false);
        CurrentModeId = modeId;
        _owner.Emit($"session/set_mode -> {modeId}");
        _owner.RaiseSessionConfigChanged();
    }

    public async Task<JsonObject> SetConfigOptionAsync(string configId, string value, string? sessionId,
        CancellationToken ct = default)
    {
        var target = sessionId ?? SessionId;
        if (target is null) throw new InvalidOperationException("session not created");
        var result = await _owner.Connection.Client.RequestAsync(GrokProtocol.SessionSetConfigOption, new JsonObject
        {
            ["sessionId"] = target,
            ["configId"] = configId,
            ["value"] = new JsonObject { ["value"] = value },
        }, 30_000, ct).ConfigureAwait(false);
        _owner.Emit($"session/set_config_option {configId}={value}");
        // 响应是完整、更新后的 configOptions：先落盘再广播，下拉的选中值与服务端一致。
        var options = GrokConfigOption.ParseList(result["configOptions"]);
        if (options.Count > 0)
        {
            ConfigOptions = options;
            _owner.RaiseSessionConfigChanged();
        }
        // 模型选择走配置项时窗口同样可变；其余配置项不动分母（模型 id 由调用方维护）。
        if (configId.Contains("model", StringComparison.OrdinalIgnoreCase))
        {
            SetSessionContextWindow(null);
            _ = RefreshContextWindowAsync();
        }
        return result;
    }

    public int? ModelContextWindow(string? modelId = null)
    {
        var id = modelId ?? CurrentModelId;
        if (string.IsNullOrEmpty(id)) return null;
        var model = Models.FirstOrDefault(m => string.Equals(m.ModelId, id, StringComparison.Ordinal));
        if (model is null) return null;
        if (model.ContextWindows.Count > 0)
        {
            var max = model.ContextWindows.Max();
            if (max > 0) return max;
        }
        return model.TotalContextTokens is { } total && total > 0 ? total : null;
    }

    public int? ContextWindowTokens => ContextWindowTokensFor(SessionId);

    private int? ContextWindowTokensFor(string? sessionId)
    {
        if (!string.IsNullOrEmpty(sessionId))
        {
            lock (_contextGate)
            {
                if (_sessionContextWindows.TryGetValue(sessionId, out var cached)) return cached;
            }
        }
        return ModelContextWindow();
    }

    public void SetSessionContextWindow(int? tokens) => SetSessionContextWindow(SessionId, tokens);

    public void SetSessionContextWindow(string? sessionId, int? tokens)
    {
        if (string.IsNullOrEmpty(sessionId)) return;
        var next = tokens is { } n && n > 0 ? (int?)n : null;
        lock (_contextGate)
        {
            var had = _sessionContextWindows.TryGetValue(sessionId, out var previous);
            if (next is null)
            {
                if (!had) return;
                _sessionContextWindows.Remove(sessionId);
            }
            else
            {
                if (had && previous == next.Value) return;
                _sessionContextWindows[sessionId] = next.Value;
            }
        }
        _owner.RaiseContextWindowChanged(ContextWindowTokensFor(sessionId));
    }

    public Task<int?> RefreshContextWindowAsync(int timeoutMs = 4_000, CancellationToken ct = default) =>
        RefreshContextWindowAsync(SessionId, timeoutMs, ct);

    public Task<int?> RefreshContextWindowAsync(string? sessionId, int timeoutMs = 4_000, CancellationToken ct = default)
    {
        var target = sessionId ?? SessionId;
        if (target is null || !_owner.Connection.Client.IsAlive || _sessionInfoUnavailable)
            return Task.FromResult(ContextWindowTokensFor(target));
        while (true)
        {
            var existing = Volatile.Read(ref _contextWindowRefresh);
            if (existing is not null && string.Equals(existing.SessionId, target, StringComparison.Ordinal))
                return existing.Task;
            var tcs = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var slot = new ContextWindowRefreshSlot(target, tcs.Task);
            if (Interlocked.CompareExchange(ref _contextWindowRefresh, slot, existing) != existing) continue;
            _ = RunContextWindowRefreshAsync(slot, tcs, timeoutMs, ct);
            return slot.Task;
        }
    }

    private async Task RunContextWindowRefreshAsync(ContextWindowRefreshSlot slot, TaskCompletionSource<int?> tcs,
        int timeoutMs, CancellationToken ct)
    {
        try
        {
            var result = await RefreshContextWindowCoreAsync(slot.SessionId, timeoutMs, ct).ConfigureAwait(false);
            tcs.TrySetResult(result);
        }
        catch (OperationCanceledException oce)
        {
            tcs.TrySetCanceled(oce.CancellationToken);
        }
        catch (Exception ex)
        {
            tcs.TrySetException(ex);
        }
        finally
        {
            // 只清自己那一代：较新的刷新已替换槽位时保留它。
            Interlocked.CompareExchange(ref _contextWindowRefresh, null, slot);
        }
    }

    private async Task<int?> RefreshContextWindowCoreAsync(string target, int timeoutMs, CancellationToken ct)
    {
        try
        {
            var result = await _owner.Connection.Client.RequestAsync(GrokProtocol.Vendor.SessionInfo,
                new JsonObject { ["sessionId"] = target }, timeoutMs, ct).ConfigureAwait(false);
            // ACP 扩展响应可能把载荷包在 {result: …} 信封里（ChatACP unwrapExtResult 同理）。
            var payload = Json.Obj(result) ?? new JsonObject();
            if (payload["result"] is JsonObject wrapped) payload = wrapped;
            var context = Json.Obj(payload["context"]);
            var total = Json.IntOf(context, "total");
            var used = Json.IntOf(context, "used");
            SetSessionContextWindow(target, total);
            if (total is { } window && window > 0)
                _owner.Emit($"_x.ai/session/info -> context.total={window:N0} used={used?.ToString("N0") ?? "?"}");
            return ContextWindowTokensFor(target);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 只有「agent 未实现该扩展」（非 grok / 老版本）才整场跳过：超时、通道重建这类瞬态
            // 失败必须保留重试，否则建会话时一次 4 s 超时就让分母整场停在缺省 250,000。
            var permanent = IsMethodNotFound(ex);
            if (permanent) _sessionInfoUnavailable = true;
            _owner.Emit($"_x.ai/session/info unavailable: {ex.Message} (permanent={permanent})");
            return ContextWindowTokensFor(target);
        }
    }

    /// <summary>agent 明确表示没有该方法（JSON-RPC -32601 / method not found）。</summary>
    private static bool IsMethodNotFound(Exception ex) =>
        ex is AcpProtocolException { RpcCode: -32601 } ||
        ex.Message.Contains("method not found", StringComparison.OrdinalIgnoreCase);

    public async Task<GrokBillingSnapshot> GetBillingAsync(CancellationToken ct = default)
    {
        var result = await _owner.Connection.Client.RequestAsync(GrokProtocol.Billing, new JsonObject(),
            GrokProtocol.BillingTimeoutMs, ct).ConfigureAwait(false);
        return new GrokBillingSnapshot(result);
    }

    public async Task<GrokCompactOutcome> CompactAsync(string? summary, CancellationToken ct = default)
    {
        var target = SessionId;
        if (target is null || !_owner.Connection.Client.IsAlive) return GrokCompactOutcome.Unsupported;
        try
        {
            await _owner.Connection.Client.RequestAsync(GrokProtocol.Vendor.SessionCompact, new JsonObject
            {
                ["sessionId"] = target,
                ["summary"] = summary ?? "",
            }, 8_000, ct).ConfigureAwait(false);
            _owner.Emit("_x.ai/session/compact acknowledged");
            return GrokCompactOutcome.Compacted;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            var permanent = IsMethodNotFound(ex);
            _owner.Emit($"_x.ai/session/compact unavailable: {ex.Message} (permanent={permanent})");
            return permanent ? GrokCompactOutcome.Unsupported : GrokCompactOutcome.Failed;
        }
    }

    public async Task<string> CloseSessionAsync(int timeoutMs = GrokSession.LeaderCloseTimeoutMs)
    {
        var sid = SessionId ?? "";
        if (_owner.Connection.Client is null || string.IsNullOrEmpty(sid)
            || (!_owner.IsLeaderAttached && _owner.LeaderAddress is null))
            return "skipped";
        // leader 重连退避中 / 连接已断：发不出去，按 skipped 处理。
        if (_owner.LeaderUnavailable || !_owner.Connection.Client.IsAlive) return "skipped";

        var started = Environment.TickCount64;
        string outcome;
        string? error = null;
        try
        {
            var result = await _owner.Connection.Client.RequestAsync(GrokProtocol.SessionClose,
                new JsonObject { ["sessionId"] = sid }, Math.Max(1, timeoutMs)).ConfigureAwait(false);
            outcome = GrokSession.ParseCloseOutcome(result);
        }
        catch (TimeoutException)
        {
            outcome = "timeout";
        }
        catch (Exception ex)
        {
            outcome = "error";
            error = ex.Message;
        }
        var ms = Environment.TickCount64 - started;
        if (outcome is "timeout" or "error")
            _owner.Emit($"[leader-close] sid={sid} outcome={outcome} ms={ms}" +
                 (error is null ? "" : $" error={error}"));
        return outcome;
    }

    internal void TrackSessionConfig(GrokUpdate update)
    {
        var sid = string.IsNullOrEmpty(update.SessionId) ? SessionId : update.SessionId;
        switch (update.Kind)
        {
            case GrokUpdateKind.CurrentModeUpdate:
            {
                var modeId = Json.StrOf(update.Payload, "currentModeId") ?? Json.StrOf(update.Payload, "modeId");
                if (modeId is not { Length: > 0 }) return;
                if (sid is { Length: > 0 }) SnapshotFor(sid).ModeId = modeId;
                var focused = IsFocusedSession(sid);
                if (focused && string.Equals(CurrentModeId, modeId, StringComparison.Ordinal)) return;
                if (focused) CurrentModeId = modeId;
                // 后台会话也通知一次：worker 面板按焦点会话 id 重读快照。
                _owner.RaiseSessionConfigChanged();
                return;
            }

            case GrokUpdateKind.ConfigOptionUpdate:
            {
                var options = GrokConfigOption.ParseList(update.Payload["configOptions"]);
                if (options.Count == 0) return;
                if (sid is { Length: > 0 }) SnapshotFor(sid).Options = options;
                if (IsFocusedSession(sid)) ConfigOptions = options;
                _owner.RaiseSessionConfigChanged();
                return;
            }
        }
    }

    private Task<object?> RunInteractionAsync(string? toolCallId, Func<Task<object?>> respond)
    {
        lock (_interactionGate)
        {
            if (toolCallId is { Length: > 0 } &&
                _pendingInteractions.TryGetValue(toolCallId, out var existing))
            {
                _owner.Emit($"[leader] duplicate interaction joined: {toolCallId}");
                return existing.Completion;
            }

            var pending = new PendingInteraction(toolCallId);
            pending.Completion = AwaitInteractionAsync(pending, respond);
            if (toolCallId is { Length: > 0 }) _pendingInteractions[toolCallId] = pending;
            _ = pending.Completion.ContinueWith(_ =>
            {
                lock (_interactionGate)
                {
                    if (toolCallId is { Length: > 0 } &&
                        _pendingInteractions.TryGetValue(toolCallId, out var current) &&
                        ReferenceEquals(current, pending))
                    {
                        _pendingInteractions.Remove(toolCallId);
                    }
                }
            }, TaskScheduler.Default);
            return pending.Completion;
        }
    }

    private static async Task<object?> AwaitInteractionAsync(PendingInteraction pending, Func<Task<object?>> respond)
    {
        var answer = respond();
        var winner = await Task.WhenAny(answer, pending.Dismissed.Task).ConfigureAwait(false);
        return ReferenceEquals(winner, pending.Dismissed.Task)
            ? await pending.Dismissed.Task.ConfigureAwait(false)
            : await answer.ConfigureAwait(false);
    }

    internal void DismissInteraction(string? toolCallId)
    {
        PendingInteraction? pending = null;
        lock (_interactionGate)
        {
            if (toolCallId is { Length: > 0 } &&
                _pendingInteractions.TryGetValue(toolCallId, out var found))
            {
                _pendingInteractions.Remove(toolCallId);
                pending = found;
            }
        }
        pending?.Dismissed.TrySetResult(AcpClient.SkipReply);
    }

    public void CancelInteractions()
    {
        List<PendingInteraction> pending;
        lock (_interactionGate)
        {
            pending = _pendingInteractions.Values.ToList();
            _pendingInteractions.Clear();
        }
        foreach (var item in pending)
        {
            item.Dismissed.TrySetResult(AcpClient.SkipReply);
            var id = item.ToolCallId;
            _owner.RaiseInteractionResolved(id);
        }
    }

    private static string? InteractionToolCallId(JsonObject parameters)
    {
        var inner = Json.Obj(parameters["params"]) ?? parameters;
        return Json.StrOf(inner, "toolCallId")
               ?? Json.StrOf(inner, "tool_call_id")
               ?? Json.StrOf(Json.Obj(parameters["_meta"]) ?? new JsonObject(), "toolCallId");
    }

    internal async Task<object?> HandleReverseRequestAsync(string method, JsonObject p)
    {
        try
        {
            return await HandleReverseCoreAsync(method, p).ConfigureAwait(false);
        }
        catch (AcpException ex)
        {
            // 把 ACP 错误码透出给 agent（Core 按 RpcCode 生成 JSON-RPC error，data 带业务错误码）。
            throw new AcpProtocolException(ex.Message, ex.RpcCode, ex.Code);
        }
    }

    private async Task<object?> HandleReverseCoreAsync(string method, JsonObject p)
    {
        lock (_reverseGate)
        {
            _reverseCounts[method] = _reverseCounts.TryGetValue(method, out var n) ? n + 1 : 1;
        }

        switch (method)
        {
            case GrokProtocol.FsReadTextFile:
            case GrokProtocol.FsWriteTextFile:
                if (_owner.FsBridge is null)
                    throw new AcpException($"fs bridge disabled; cannot serve {method}");
                if (method == GrokProtocol.FsReadTextFile && !_owner.Options.FsReadEnabled)
                    throw new AcpException("fs read capability is disabled for this agent");
                if (method == GrokProtocol.FsWriteTextFile && !_owner.Options.FsWriteEnabled)
                    throw new AcpException("fs write capability is disabled for this agent");
                return await _owner.FsBridge.HandleAsync(method, p).ConfigureAwait(false);

            case GrokProtocol.TerminalCreate:
            case GrokProtocol.TerminalOutput:
            case GrokProtocol.TerminalWaitForExit:
            case GrokProtocol.TerminalKill:
            case GrokProtocol.TerminalRelease:
                if (_owner.TerminalBridge is null)
                    throw new AcpException($"terminal bridge disabled; cannot serve {method}");
                return await _owner.TerminalBridge.HandleAsync(method, p, _sessionCts.Token).ConfigureAwait(false);

            case GrokProtocol.SessionRequestPermission:
            {
                var request = GrokPermissionRequest.Parse(p);
                return await RunInteractionAsync(request.ToolCallId, async () =>
                {
                    _owner.RaisePermissionRequested(request);
                    var selector = PermissionSelector;
                    var optionId = selector is not null
                        ? await selector(request).ConfigureAwait(false)
                        : null;
                    return new JsonObject
                    {
                        ["outcome"] = optionId is null
                            ? new JsonObject { ["outcome"] = "cancelled" }
                            : new JsonObject { ["outcome"] = "selected", ["optionId"] = optionId },
                    };
                }).ConfigureAwait(false);
            }

            case GrokProtocol.ElicitationCreate:
            {
                var toolCallId = InteractionToolCallId(p);
                return await RunInteractionAsync(toolCallId, async () =>
                {
                    var handler = ElicitationHandler;
                    if (handler is null) return new JsonObject { ["action"] = "decline" };
                    return await handler(p).ConfigureAwait(false);
                }).ConfigureAwait(false);
            }

            // grok 原生提问（ChatACP grokAskUser.ts）：网关包裹 `_x.ai/ask_user_question` 与
            // 平铺 `x.ai/ask_user_question` 两种 wire 形态都接管。回包必须是强类型
            // AskUserQuestionExtResponse，兜底空对象会因 `missing field outcome` 让工具失败。
            case GrokProtocol.Vendor.AskUserQuestion:
            case "_" + GrokProtocol.Vendor.AskUserQuestion:
            {
                var toolCallId = InteractionToolCallId(p);
                return await RunInteractionAsync(toolCallId, async () =>
                {
                    var handler = AskUserQuestionHandler;
                    if (handler is null) return new JsonObject { ["outcome"] = "cancelled" };
                    return await handler(p).ConfigureAwait(false);
                }).ConfigureAwait(false);
            }

            case GrokProtocol.Vendor.ExitPlanMode:
            {
                var toolCallId = InteractionToolCallId(p);
                return await RunInteractionAsync(toolCallId, async () =>
                {
                    var handler = ExitPlanModeHandler;
                    if (handler is null) return new JsonObject { ["outcome"] = "cancelled" };
                    return await handler(p).ConfigureAwait(false);
                }).ConfigureAwait(false);
            }

            default:
                if (GrokProtocol.IsVendorExtensionMethod(method))
                {
                    // 未实现的 x.ai/* / _x.ai/* 反向请求：软 ack 空结果，不打断 agent。
                    return new JsonObject();
                }
                throw new AcpException($"method not found: {method}", rpcCode: -32601);
        }
    }
}
