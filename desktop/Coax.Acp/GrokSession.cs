using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core.Acp;
using ChatACP.WorkerServer.Core.Workers;

namespace Coax.Acp;

public sealed class GrokSessionOptions
{
    public required string Cwd { get; init; }
    public string? ExecutablePath { get; init; }
    public string? Model { get; init; }
    public string? ReasoningEffort { get; init; }

    /// <summary>决策 §11-4：默认自动批准（spawn 带 <c>--always-approve</c>）。</summary>
    public bool AlwaysApprove { get; init; } = true;

    public IReadOnlyList<string> ExtraArgs { get; init; } = [];

    /// <summary>逐字命令行（agent 预设）：非空时按原样 spawn，不再拼 grok 的开关组合。</summary>
    public string? CommandOverride { get; init; }

    /// <summary><see cref="CommandOverride"/> 生效时的完整参数表。</summary>
    public IReadOnlyList<string> ArgsOverride { get; init; } = [];

    public int MaxMcpOutputBytes { get; init; } = 10 * 1024 * 1024;
    public IReadOnlyDictionary<string, string> ExtraEnv { get; init; } = new Dictionary<string, string>();

    public IReadOnlyList<string> WorkspaceRoots { get; init; } = [];

    /// <summary>关闭后 initialize 仍声明 fs 能力，但反向 fs 请求会被拒绝（用于对照实验）。</summary>
    public bool FsBridgeEnabled { get; init; } = true;

    /// <summary>fs 写身份：hub（主会话）| worker（受 duty 门闩）。</summary>
    public string FsRole { get; init; } = "hub";

    /// <summary>fs 写职责（Role=worker 时生效）。</summary>
    public string FsDuty { get; init; } = "developer";

    public bool TerminalBridgeEnabled { get; init; } = true;
    public bool WriteGuardEnabled { get; init; } = true;
    public bool PreserveEol { get; init; } = true;

    public int InitializeTimeoutMs { get; init; } = 60_000;
    public int NewSessionTimeoutMs { get; init; } = 120_000;
    public int StopGraceMs { get; init; } = 3_000;

    public string ClientName { get; init; } = "coax-desktop";
    public string ClientVersion { get; init; } = "0.1.0";

    public Action<string>? Log { get; init; }
    public TranscriptRecorder? Transcript { get; init; }
}

/// <summary>
/// 单个 Grok ACP 会话：spawn <c>grok agent stdio</c>，跑 initialize / session/new /
/// session/prompt，处理 <c>session/update</c> 与 <c>_x.ai/*</c> 通知，并回答反向请求
/// （fs / terminal / permission / elicitation）。
/// 复用 Core 的 <see cref="AcpClient"/>（JSON-RPC over stdio、进程树终止止、stderr 排空）。
/// </summary>
public sealed class GrokSession : IAsyncDisposable
{
    private readonly GrokSessionOptions _options;
    private readonly AcpClient _client = new();
    private readonly GrokFsBridge? _fs;
    private readonly GrokTerminalBridge? _terminal;
    private readonly TranscriptRecorder _transcript;

    public GrokSession(GrokSessionOptions options)
    {
        _options = options;
        _transcript = options.Transcript ?? new TranscriptRecorder();

        if (options.FsBridgeEnabled)
        {
            _fs = new GrokFsBridge(options.Cwd)
            {
                WorkspaceRoots = options.WorkspaceRoots,
                Role = options.FsRole,
                Duty = options.FsDuty,
                GuardEnabled = options.WriteGuardEnabled,
                PreserveEol = options.PreserveEol,
                Log = options.Log,
            };
            _fs.FileWritten += e => FileWritten?.Invoke(e);
        }

        if (options.TerminalBridgeEnabled)
        {
            _terminal = new GrokTerminalBridge { Cwd = options.Cwd, Log = options.Log };
        }
    }

    // ───────────────────────────── 状态 ─────────────────────────────

    public GrokInitializeResult? InitializeResult { get; private set; }

    public IReadOnlyList<GrokModelInfo> Models { get; private set; } = [];

    /// <summary>当前模型 id（initialize / session/new / set_model / 厂商 models 更新上报）。</summary>
    public string? CurrentModelId { get; private set; }

    /// <summary>会话模式（<c>session/new</c> 的 <c>modes</c>；nx 的 MODE 下拉数据源）。</summary>
    public IReadOnlyList<GrokSessionMode> Modes { get; private set; } = [];

    /// <summary>当前模式 id（<c>current_mode_update</c> 通知会改写）。</summary>
    public string? CurrentModeId { get; private set; }

    /// <summary>会话级配置项（<c>configOptions</c>：reasoning_effort 等的当前值）。</summary>
    public IReadOnlyList<GrokConfigOption> ConfigOptions { get; private set; } = [];

    public string? SessionId { get; private set; }

    private readonly List<string> _sessionIds = [];

    /// <summary>
    /// 本连接上已创建的会话 id（ACP 允许一条 stdio 连接承载多个会话）。
    /// 与 nx 的 worker 会话标签页同源：一个 worker 进程可以有多个会话，焦点在其中切换。
    /// </summary>
    public IReadOnlyList<string> SessionIds
    {
        get
        {
            lock (_sessionIds) return [.. _sessionIds];
        }
    }

    /// <summary>把焦点切到某个已创建的会话：后续 prompt / cancel / set_model 都打给它（nx 的 focusSession）。</summary>
    public bool ActivateSession(string sessionId)
    {
        lock (_sessionIds)
        {
            if (!_sessionIds.Contains(sessionId)) return false;
        }

        SessionId = sessionId;
        Emit($"session/focus -> {sessionId}");
        return true;
    }

    public string Cwd => _options.Cwd;

    public int? ProcessId => _client.Pid;

    public bool IsAlive => _client.IsAlive;

    public TranscriptRecorder Transcript => _transcript;

    public GrokFsBridge? FsBridge => _fs;

    public GrokTerminalBridge? TerminalBridge => _terminal;

    public string? StderrTail => _client.StderrTail;

    /// <summary>报文抓取钩子（透传到 AcpClient）：诊断与 Inspector（§4.13）共用。</summary>
    public Action<string, string>? WireTap
    {
        get => _client.WireTap;
        set => _client.WireTap = value;
    }

    public GrokLaunchProfile? LaunchProfile { get; private set; }

    // ───────────────────────────── 事件 ─────────────────────────────

    /// <summary>流式会话更新（文本块、思考块、工具行、计划、命令表、用量）。</summary>
    public event Action<GrokUpdate>? Update;

    /// <summary><c>_x.ai/session_notification</c>（回合生命周期、用量、模型切换）。</summary>
    public event Action<GrokSessionNotification>? SessionNotification;

    /// <summary>其它 <c>_x.ai/*</c> 通知原样透出（未识别的软处理，UI 与日志可选消费）。</summary>
    public event Action<string, JsonObject>? VendorNotification;

    /// <summary>模型列表变化（<c>_x.ai/models/update</c>）。</summary>
    public event Action<IReadOnlyList<GrokModelInfo>>? ModelsChanged;

    /// <summary>模式或会话配置项变化（<c>current_mode_update</c> / <c>config_option_update</c>）。</summary>
    public event Action? SessionConfigChanged;

    /// <summary>在线会话列表变化（<c>_x.ai/sessions/changed</c>）。</summary>
    public event Action<IReadOnlyList<GrokLiveSession>>? LiveSessionsChanged;

    /// <summary>权限请求（默认由 <see cref="PermissionSelector"/> 自动选允许项；仅用于 UI 展示）。</summary>
    public event Action<GrokPermissionRequest>? PermissionRequested;

    public event Action<GrokFileWriteEvent>? FileWritten;

    public event Action<int?>? ProcessExited;

    public event Action<string>? Log;

    // ───────────────────────────── 可替换策略 ─────────────────────────────

    /// <summary>权限选择器：返回 optionId；null 视为拒绝。默认按 allow_once → allow_always → 首项。</summary>
    public Func<GrokPermissionRequest, Task<string?>>? PermissionSelector { get; set; }

    /// <summary>elicitation 应答；默认拒绝（桌面版后续接表单 UI）。</summary>
    public Func<JsonObject, Task<JsonObject>>? ElicitationHandler { get; set; }

    /// <summary>
    /// 已识别的反向方法集合（用于诊断与测试断言）。
    /// 返回快照：写入发生在 ACP 读线程，UI/诊断线程会枚举它，直接暴露活动字典会抛
    /// <c>InvalidOperationException: Collection was modified</c>。
    /// </summary>
    public IReadOnlyDictionary<string, int> ReverseRequestCounts
    {
        get
        {
            lock (_reverseGate) return new Dictionary<string, int>(_reverseCounts, StringComparer.Ordinal);
        }
    }

    private readonly Dictionary<string, int> _reverseCounts = new(StringComparer.Ordinal);
    private readonly object _reverseGate = new();

    // ───────────────────────────── 生命周期 ─────────────────────────────

    public async Task StartAsync(CancellationToken ct = default)
    {
        LaunchProfile = GrokLaunchProfile.Create(new GrokLaunchOptions
        {
            Cwd = _options.Cwd,
            ExecutablePath = _options.ExecutablePath,
            Model = _options.Model,
            ReasoningEffort = _options.ReasoningEffort,
            AlwaysApprove = _options.AlwaysApprove,
            ExtraArgs = _options.ExtraArgs,
            CommandOverride = _options.CommandOverride,
            ArgsOverride = _options.ArgsOverride,
            MaxMcpOutputBytes = _options.MaxMcpOutputBytes,
            ExtraEnv = _options.ExtraEnv,
            Log = _options.Log,
        });

        _client.NotificationHandler = OnNotification;
        _client.RequestHandler = HandleReverseRequestAsync;
        _client.OnExited += code =>
        {
            Emit($"agent exited (code={code?.ToString() ?? "null"})");
            ProcessExited?.Invoke(code);
        };
        _client.OnProcessError += ex => Log?.Invoke($"[acp] process error: {ex.Message}");

        Emit($"spawn {LaunchProfile.Command} {LaunchProfile.ArgsForLog()} (cwd={_options.Cwd})");

        await _client.StartAsync(new AcpClient.SpawnOptions
        {
            Command = LaunchProfile.Command,
            Args = LaunchProfile.Args,
            Cwd = _options.Cwd,
            Env = new Dictionary<string, string>(LaunchProfile.Env),
            Log = _options.Log,
        }, ct).ConfigureAwait(false);

        var result = await _client.RequestAsync(GrokProtocol.Initialize, BuildInitializeParams(),
            _options.InitializeTimeoutMs, ct).ConfigureAwait(false);

        InitializeResult = GrokInitializeResult.Parse(result);
        Models = InitializeResult.Models.AvailableModels;
        CurrentModelId = InitializeResult.Models.CurrentModelId ?? _options.Model;
        Emit($"initialized: protocol={InitializeResult.ProtocolVersion} agent={InitializeResult.AgentVersion} " +
             $"fs_notify={Json.BoolOf(Json.Obj(InitializeResult.AgentCapabilities["_meta"]) ?? new JsonObject(), "x.ai/fs_notify")} " +
             $"models={Models.Count}");
    }

    private JsonObject BuildInitializeParams()
    {
        var caps = new JsonObject
        {
            // Grok 只有在读与写都为 true 时才启用 AcpSessionFs（否则走 LocalFs，Keep/Undo 拿不到数据）。
            ["fs"] = new JsonObject
            {
                ["readTextFile"] = _options.FsBridgeEnabled,
                ["writeTextFile"] = _options.FsBridgeEnabled,
            },
            ["terminal"] = _options.TerminalBridgeEnabled,
            ["session"] = new JsonObject { ["configOptions"] = true },
            ["elicitation"] = new JsonObject { ["form"] = new JsonObject(), ["url"] = new JsonObject() },
        };

        return new JsonObject
        {
            ["protocolVersion"] = GrokProtocol.ProtocolVersion,
            ["clientCapabilities"] = caps,
            ["clientInfo"] = new JsonObject
            {
                ["name"] = _options.ClientName,
                ["version"] = _options.ClientVersion,
            },
        };
    }

    /// <summary>
    /// 调用 ACP <c>authenticate</c>（initialize 返回的 authMethods 之一）。
    /// 登出在 ACP 里没有对应方法，凭据由 agent 自己持有。
    /// </summary>
    public async Task<GrokAuthResult> AuthenticateAsync(string methodId, CancellationToken ct = default)
    {
        try
        {
            await _client.RequestAsync(GrokProtocol.Authenticate, new JsonObject { ["methodId"] = methodId },
                _options.NewSessionTimeoutMs, ct).ConfigureAwait(false);
            Emit($"authenticate({methodId}) -> ok");
            return new GrokAuthResult(true, null);
        }
        catch (Exception ex)
        {
            Emit($"authenticate({methodId}) -> failed: {ex.Message}");
            return new GrokAuthResult(false, ex.Message);
        }
    }

    public async Task<GrokSessionCreated> NewSessionAsync(
        IReadOnlyList<JsonObject>? mcpServers = null, CancellationToken ct = default)
    {
        var servers = new JsonArray();
        if (mcpServers is not null)
        {
            foreach (var s in mcpServers) servers.Add(s.DeepClone());
        }

        var result = await _client.RequestAsync(GrokProtocol.SessionNew, new JsonObject
        {
            ["cwd"] = _options.Cwd,
            ["mcpServers"] = servers,
        }, _options.NewSessionTimeoutMs, ct).ConfigureAwait(false);

        var created = GrokSessionCreated.Parse(result);
        SessionId = created.SessionId;
        lock (_sessionIds)
        {
            if (created.SessionId.Length > 0 && !_sessionIds.Contains(created.SessionId))
            {
                _sessionIds.Add(created.SessionId);
            }
        }

        Models = created.Models.AvailableModels;
        CurrentModelId = created.Models.CurrentModelId ?? CurrentModelId;
        Modes = created.Modes.AvailableModes;
        CurrentModeId = created.Modes.CurrentModeId ?? CurrentModeId;
        if (created.ConfigOptions.Count > 0) ConfigOptions = created.ConfigOptions;
        // 证据口径：数量 + 实际下发的服务器名，便于核对「预设声明的 MCP 是否真的带上了」。
        var serverNames = string.Join(",", servers.Select(s =>
            s is JsonObject o && o["name"] is { } n &&
            n.GetValueKind() == System.Text.Json.JsonValueKind.String
                ? n.GetValue<string>()
                : "?"));
        Emit($"session/new -> {created.SessionId} (models={Models.Count}, modes={Modes.Count}, " +
             $"mcpServers={servers.Count}[{serverNames}])");
        return created;
    }

    /// <summary>加载已有会话（Grok 声明 <c>loadSession=true</c>）。</summary>
    public async Task<GrokSessionCreated> LoadSessionAsync(string sessionId, CancellationToken ct = default)
    {
        var result = await _client.RequestAsync(GrokProtocol.SessionLoad, new JsonObject
        {
            ["sessionId"] = sessionId,
            ["cwd"] = _options.Cwd,
            ["mcpServers"] = new JsonArray(),
        }, _options.NewSessionTimeoutMs, ct).ConfigureAwait(false);

        var created = GrokSessionCreated.Parse(result);
        SessionId = string.IsNullOrEmpty(created.SessionId) ? sessionId : created.SessionId;
        lock (_sessionIds)
        {
            if (SessionId.Length > 0 && !_sessionIds.Contains(SessionId)) _sessionIds.Add(SessionId);
        }

        Models = created.Models.AvailableModels;
        CurrentModelId = created.Models.CurrentModelId ?? CurrentModelId;
        Modes = created.Modes.AvailableModes;
        CurrentModeId = created.Modes.CurrentModeId ?? CurrentModeId;
        if (created.ConfigOptions.Count > 0) ConfigOptions = created.ConfigOptions;
        Emit($"session/load -> {SessionId} (modes={Modes.Count})");
        return created;
    }

    public Task<GrokPromptResult> PromptAsync(string text, CancellationToken ct = default) =>
        PromptAsync([new JsonObject { ["type"] = "text", ["text"] = text }], ct);

    /// <summary>给指定会话发一条纯文本提示（多会话下由调用方点名，避免错投）。</summary>
    public Task<GrokPromptResult> PromptAsync(string? sessionId, string text, CancellationToken ct = default) =>
        PromptAsync(sessionId, [new JsonObject { ["type"] = "text", ["text"] = text }], ct);

    /// <summary>
    /// 发一轮提示。超时关闭（agent 可以合法地长时间工作），取消走 <see cref="CancelAsync"/>。
    /// </summary>
    public Task<GrokPromptResult> PromptAsync(IReadOnlyList<JsonObject> blocks, CancellationToken ct = default) =>
        PromptAsync(null, blocks, ct);

    /// <summary>
    /// 发一轮提示；<paramref name="sessionId"/> 为空时打给当前焦点会话。
    /// worker 多会话下由调用方显式指定，避免错投到别的会话。
    /// </summary>
    public async Task<GrokPromptResult> PromptAsync(string? sessionId, IReadOnlyList<JsonObject> blocks,
        CancellationToken ct = default)
    {
        var target = sessionId ?? SessionId;
        if (target is null) throw new InvalidOperationException("session not created");

        var prompt = new JsonArray();
        foreach (var b in blocks) prompt.Add(b.DeepClone());

        _transcript.Add(TranscriptEntryKind.UserPrompt,
            string.Join("\n", blocks.Where(b => Json.StrOf(b, "type") == "text").Select(b => Json.StrOf(b, "text") ?? "")));

        var result = await _client.RequestAsync(GrokProtocol.SessionPrompt, new JsonObject
        {
            ["sessionId"] = target,
            ["prompt"] = prompt,
        }, timeoutMs: 0, ct).ConfigureAwait(false);

        var parsed = GrokPromptResult.Parse(result);
        _transcript.AddPromptResult(parsed);
        Emit($"prompt -> stopReason={parsed.StopReason} tokens={parsed.Usage?.TotalTokens?.ToString() ?? "?"}");
        return parsed;
    }

    /// <summary>
    /// 取消当前回合：发 <c>session/cancel</c> 通知，并强制解锁挂起的 <c>session/prompt</c>
    /// （应答即使后续到达也已被丢弃，与 ChatACP 的取消语义一致）。
    /// </summary>
    public Task CancelAsync() => CancelAsync(null);

    /// <summary>取消某个会话的当前回合；<paramref name="sessionId"/> 为空时取消焦点会话。</summary>
    public Task CancelAsync(string? sessionId)
    {
        var target = sessionId ?? SessionId;
        if (target is not null)
        {
            _client.Notify(GrokProtocol.SessionCancel, new JsonObject { ["sessionId"] = target });
        }
        var released = _client.CancelPendingByMethod(GrokProtocol.SessionPrompt,
            new OperationCanceledException("session cancelled by user"));
        Emit($"session/cancel (released {released} pending prompt)");
        return Task.CompletedTask;
    }

    public Task SetModelAsync(string modelId, CancellationToken ct = default) =>
        SetModelAsync(modelId, null, ct);

    public async Task SetModelAsync(string modelId, string? sessionId, CancellationToken ct = default)
    {
        var target = sessionId ?? SessionId;
        if (target is null) throw new InvalidOperationException("session not created");
        await _client.RequestAsync(GrokProtocol.SessionSetModel, new JsonObject
        {
            ["sessionId"] = target,
            ["modelId"] = modelId,
        }, 30_000, ct).ConfigureAwait(false);
        CurrentModelId = modelId;
        Emit($"session/set_model -> {modelId}");
    }

    /// <summary>切会话模式（ACP <c>session/set_mode</c>）。</summary>
    public Task SetModeAsync(string modeId, CancellationToken ct = default) =>
        SetModeAsync(modeId, null, ct);

    public async Task SetModeAsync(string modeId, string? sessionId, CancellationToken ct = default)
    {
        var target = sessionId ?? SessionId;
        if (target is null) throw new InvalidOperationException("session not created");
        await _client.RequestAsync(GrokProtocol.SessionSetMode, new JsonObject
        {
            ["sessionId"] = target,
            ["modeId"] = modeId,
        }, 30_000, ct).ConfigureAwait(false);
        CurrentModeId = modeId;
        Emit($"session/set_mode -> {modeId}");
        Safe(() => SessionConfigChanged?.Invoke(), "SessionConfigChanged");
    }

    public Task<JsonObject> SetConfigOptionAsync(string configId, string value, CancellationToken ct = default) =>
        SetConfigOptionAsync(configId, value, null, ct);

    /// <summary>
    /// 改一个会话级选项。文档口径的载荷是 <c>{sessionId,configId,value:{value:"&lt;id&gt;"}}</c>
    /// （grok 的 <c>value</c> 是对象而非裸字符串，见 docs/user-guide 的 17-sessions 示例与
    /// 15-agent-mode 的取值形状表）；响应是完整更新后的 configOptions 列表。
    /// </summary>
    public async Task<JsonObject> SetConfigOptionAsync(string configId, string value, string? sessionId,
        CancellationToken ct = default)
    {
        var target = sessionId ?? SessionId;
        if (target is null) throw new InvalidOperationException("session not created");
        var result = await _client.RequestAsync(GrokProtocol.SessionSetConfigOption, new JsonObject
        {
            ["sessionId"] = target,
            ["configId"] = configId,
            ["value"] = new JsonObject { ["value"] = value },
        }, 30_000, ct).ConfigureAwait(false);
        Emit($"session/set_config_option {configId}={value}");
        return result;
    }

    /// <summary>额度查询（<c>_x.ai/billing</c>，15s 超时）。</summary>
    public async Task<GrokBillingSnapshot> GetBillingAsync(CancellationToken ct = default)
    {
        var result = await _client.RequestAsync(GrokProtocol.Billing, new JsonObject(),
            GrokProtocol.BillingTimeoutMs, ct).ConfigureAwait(false);
        return new GrokBillingSnapshot(result);
    }

    public Task StopAsync() => _client.StopAsync(_options.StopGraceMs, _options.Log);

    public async ValueTask DisposeAsync()
    {
        try { await _client.DisposeAsync().ConfigureAwait(false); }
        catch { /* 进程已退出 */ }
        if (_terminal is not null) await _terminal.DisposeAsync().ConfigureAwait(false);
        await _transcript.DisposeAsync().ConfigureAwait(false);
    }

    // ───────────────────────────── agent → 客户端 ─────────────────────────────

    private void OnNotification(string method, JsonObject parameters)
    {
        switch (method)
        {
            case GrokProtocol.SessionUpdate:
            {
                var update = GrokUpdate.Parse(parameters);
                _transcript.AddUpdate(update);
                TrackSessionConfig(update);
                Safe(() => Update?.Invoke(update), "Update");
                return;
            }

            case GrokProtocol.SessionNotification:
            {
                var note = GrokSessionNotification.Parse(parameters);
                Safe(() => SessionNotification?.Invoke(note), "SessionNotification");
                return;
            }

            case GrokProtocol.Vendor.ModelsUpdate:
            {
                var state = GrokModelState.Parse(parameters);
                if (state.AvailableModels.Count > 0) Models = state.AvailableModels;
                if (state.CurrentModelId is { Length: > 0 } current) CurrentModelId = current;
                Safe(() => ModelsChanged?.Invoke(Models), "ModelsChanged");
                return;
            }

            case GrokProtocol.Vendor.SessionsChanged:
            {
                var live = GrokLiveSession.ParseUpserted(parameters);
                Safe(() => LiveSessionsChanged?.Invoke(live), "LiveSessionsChanged");
                return;
            }

            default:
                // 未识别的 vendor 方法一律软处理（实测共 12 种 _x.ai/* 通知）。
                Safe(() => VendorNotification?.Invoke(method, parameters), "VendorNotification");
                return;
        }
    }

    /// <summary>
    /// 会话模式与配置项随通知漂移：<c>current_mode_update</c> 带新模式 id，
    /// <c>config_option_update</c> 带完整 configOptions（nx 的 `sessionConfig` 同源）。
    /// </summary>
    private void TrackSessionConfig(GrokUpdate update)
    {
        switch (update.Kind)
        {
            case GrokUpdateKind.CurrentModeUpdate:
            {
                var modeId = Json.StrOf(update.Payload, "currentModeId") ?? Json.StrOf(update.Payload, "modeId");
                if (modeId is { Length: > 0 } && !string.Equals(CurrentModeId, modeId, StringComparison.Ordinal))
                {
                    CurrentModeId = modeId;
                    Safe(() => SessionConfigChanged?.Invoke(), "SessionConfigChanged");
                }
                return;
            }

            case GrokUpdateKind.ConfigOptionUpdate:
            {
                var options = GrokConfigOption.ParseList(update.Payload["configOptions"]);
                if (options.Count == 0) return;
                ConfigOptions = options;
                Safe(() => SessionConfigChanged?.Invoke(), "SessionConfigChanged");
                return;
            }
        }
    }

    private async Task<object?> HandleReverseRequestAsync(string method, JsonObject p)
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
                if (_fs is null)
                    throw new AcpException($"fs bridge disabled; cannot serve {method}");
                return await Task.Run(() => _fs.Handle(method, p)).ConfigureAwait(false);

            case GrokProtocol.TerminalCreate:
            case GrokProtocol.TerminalOutput:
            case GrokProtocol.TerminalWaitForExit:
            case GrokProtocol.TerminalKill:
            case GrokProtocol.TerminalRelease:
                if (_terminal is null)
                    throw new AcpException($"terminal bridge disabled; cannot serve {method}");
                return await _terminal.HandleAsync(method, p, CancellationToken.None).ConfigureAwait(false);

            case GrokProtocol.SessionRequestPermission:
            {
                var request = GrokPermissionRequest.Parse(p);
                Safe(() => PermissionRequested?.Invoke(request), "PermissionRequested");
                var optionId = PermissionSelector is not null
                    ? await PermissionSelector(request).ConfigureAwait(false)
                    : DefaultPermissionChoice(request);
                return new JsonObject
                {
                    ["outcome"] = optionId is null
                        ? new JsonObject { ["outcome"] = "cancelled" }
                        : new JsonObject { ["outcome"] = "selected", ["optionId"] = optionId },
                };
            }

            case GrokProtocol.ElicitationCreate:
            {
                var handler = ElicitationHandler;
                if (handler is null) return new JsonObject { ["action"] = "decline" };
                return await handler(p).ConfigureAwait(false);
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

    private static string? DefaultPermissionChoice(GrokPermissionRequest request)
    {
        foreach (var kind in new[] { "allow_once", "allow_always" })
        {
            var hit = request.Options.FirstOrDefault(o =>
                string.Equals(o.Kind, kind, StringComparison.OrdinalIgnoreCase));
            if (hit is not null) return hit.OptionId;
        }
        return request.Options.Count > 0 ? request.Options[0].OptionId : null;
    }

    private void Emit(string message)
    {
        Log?.Invoke(message);
        _options.Log?.Invoke(message);
    }

    private static void Safe(Action action, string name)
    {
        try { action(); }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[coax] handler {name} threw: {ex}");
        }
    }
}
