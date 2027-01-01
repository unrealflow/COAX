using System.Collections.Concurrent;
using System.Text;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Agent.Runtime.Compaction;
using CodeAlta.Agent.Runtime.Tools;
using Coax.AgentProtocol;

namespace Coax.AgentHost;

internal sealed class HostSession : IAsyncDisposable
{
    private const string ProviderKey = "coax";

    /// <summary>内置工具一律禁用：文件 / 检索 / 写入 / 命令统一走桌面能力通道（工作区执行后端）。</summary>
    /// <remarks>
    /// 通过 provider 的 <c>BuiltInToolOverrides</c> 逐项置 false 关闭：<c>DisabledBuiltInTools</c> 会连带
    /// 过滤掉能力通道里同名的 <c>read_file</c> / <c>write_file</c> / <c>shell_command</c> 等工具。
    /// </remarks>
    private static readonly IReadOnlyDictionary<string, bool> BuiltInToolsDisabled =
        AgentBuiltInToolFactory.BuiltInToolNames.ToDictionary(static name => name, static _ => false,
            StringComparer.Ordinal);

    private readonly Action<object> _emit;
    private readonly Action<string> _log;
    private readonly object _gate = new();
    private readonly AgentRuntime _runtime;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _inFlight = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<AgentPermissionDecision>> _pendingPermissions = new();
    private readonly ConcurrentDictionary<string, string> _pendingPermissionKinds = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _sessionAllowedKinds = new(StringComparer.Ordinal);
    private readonly AgentSecretMasker _secretMasker;

    private IAgentSession? _session;
    private IDisposable? _subscription;
    private McpToolBridge? _bridge;
    private string? _bridgeUrl;
    private string? _bridgeToken;
    private HostProjection? _currentProjection;
    private string? _activeTurnId;
    private long _lastActivity;

    public HostSession(Action<object> emit, Action<string> log)
    {
        _emit = emit;
        _log = log;
        _secretMasker = new AgentSecretMasker(CollectSecrets);
        var root = Path.Combine(SharedConfig.Home, "agent-host");
        Directory.CreateDirectory(root);
        _runtime = new AgentRuntime(
            new ModelProviderId(ProviderKey),
            "Coax",
            new AgentRuntimeOptions
            {
                StateRootPath = root,
                SecretMasker = _secretMasker,
                Providers =
                [
                    new AgentRuntimeProviderRegistration
                    {
                        Provider = new ModelProviderRuntimeDescriptor
                        {
                            ProtocolFamily = ProviderKey,
                            ProviderKey = ProviderKey,
                            DisplayName = "Coax",
                            TransportKind = AgentTransportKind.AnthropicMessages,
                            IsDefault = true,
                            Compaction = AgentCompactionSettings.Default,
                            Profile = new AgentProviderProfile
                            {
                                BuiltInToolOverrides = BuiltInToolsDisabled,
                            },
                        },
                        TurnExecutor = new ChatClientTurnExecutor(
                            ModelFactory.CreateChatClientAsync,
                            ModelFactory.ListModelsAsync,
                            configureOptions: ModelFactory.ConfigureOptions),
                    },
                ],
            });
        _lastActivity = Environment.TickCount64;
    }

    public long LastActivity => Volatile.Read(ref _lastActivity);

    public bool HasInFlight => !_inFlight.IsEmpty;

    public void Touch() => Volatile.Write(ref _lastActivity, Environment.TickCount64);

    public async Task TurnAsync(AgentWire.TurnRequest req, CancellationToken ct)
    {
        Touch();
        var turnCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_gate)
        {
            if (_activeTurnId is not null)
            {
                _emit(new AgentWire.ErrorEvent(req.Id, "SESSION_BUSY", $"turn '{_activeTurnId}' is still running"));
                _emit(new AgentWire.TurnEndEvent(req.Id, "error", null, req.SessionId, "SESSION_BUSY"));
                turnCts.Dispose();
                return;
            }

            _activeTurnId = req.Id;
        }

        _inFlight[req.Id] = turnCts;
        var token = turnCts.Token;
        var projection = new HostProjection(req.Id, req.SessionId ?? "", _emit);
        try
        {
            if (req.Model is null)
            {
                Fail(projection, req.Id, req.SessionId, "MODEL_REQUIRED", "turn.model is required");
                return;
            }

            if (string.IsNullOrWhiteSpace(req.Input))
            {
                Fail(projection, req.Id, req.SessionId, "INPUT_REQUIRED", "turn.input is required");
                return;
            }

            RememberModelSecret(req.Model);

            var effortId = string.IsNullOrWhiteSpace(req.Effort) ? AgentReasoningPresets.DefaultId : req.Effort;
            var identity = new AgentHeaderSnapshot(
                string.IsNullOrWhiteSpace(req.IdentitySessionId) ? req.SessionId ?? "" : req.IdentitySessionId,
                req.IdentityGroupId ?? "",
                req.IdentityAgentId ?? "",
                req.IdentityTurnIndex);
            using var turnScope = ModelFactory.Push(new ActiveTurn(req.Model, identity, req.Id, effortId));

            var tools = await PrepareToolsAsync(req, token).ConfigureAwait(false);
            if (tools is null)
            {
                Fail(projection, req.Id, req.SessionId, "CAPABILITY_CHANNEL_UNAVAILABLE", "capability channel is unavailable");
                return;
            }

            var systemPrompt = BuildSystemPrompt(req.System);
            var session = await ResolveSessionAsync(req, systemPrompt, token).ConfigureAwait(false);
            projection = new HostProjection(req.Id, session.SessionId, _emit);
            lock (_gate) _currentProjection = projection;

            await session.SendAsync(new AgentSendOptions
            {
                Input = BuildInput(req),
                ModelOverride = req.Model.ModelId,
                ReasoningEffortOverride = ModelFactory.MapEffort(effortId),
                HasReasoningEffortOverride = true,
                AdditionalTools = tools.Count > 0 ? tools : null,
            }, token).ConfigureAwait(false);
            projection.FlushPendingResults();
            projection.EndIfNeeded(session.SessionId, "completed", null);
        }
        catch (OperationCanceledException)
        {
            projection.EndIfNeeded(null, "cancelled", null);
        }
        catch (Exception ex)
        {
            _log("回合失败：" + ex.Message);
            if (!projection.Ended)
                _emit(new AgentWire.ErrorEvent(req.Id, "agent_error", ex.Message));
            projection.EndIfNeeded(null, "error", "agent_error");
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_currentProjection, projection)) _currentProjection = null;
                if (_activeTurnId == req.Id) _activeTurnId = null;
            }
            _inFlight.TryRemove(req.Id, out var removed);
            if (removed is not null) removed.Dispose();
            turnCts.Dispose();
            Touch();
        }
    }

    public async Task CompactAsync(AgentWire.CompactRequest req, CancellationToken ct)
    {
        Touch();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _inFlight[req.Id] = cts;
        var token = cts.Token;
        var projection = new HostProjection(req.Id, req.SessionId ?? "", _emit);
        try
        {
            var effortId = string.IsNullOrWhiteSpace(req.Effort) ? AgentReasoningPresets.DefaultId : req.Effort;
            if (req.Model is not null) RememberModelSecret(req.Model);
            using var turnScope = req.Model is null
                ? null
                : ModelFactory.Push(new ActiveTurn(req.Model, new AgentHeaderSnapshot(req.SessionId ?? "", "", "", 0), req.Id, effortId));

            IAgentSession? session = null;
            if (!string.IsNullOrWhiteSpace(req.SessionId))
            {
                var current = _session;
                if (current is not null && string.Equals(current.SessionId, req.SessionId, StringComparison.Ordinal))
                    session = current;
                else
                {
                    try
                    {
                        session = await _runtime.ResumeSessionAsync(req.SessionId, NewResumeOptions(req.Model, effortId, null, null), token).ConfigureAwait(false);
                        await InstallSessionAsync(session).ConfigureAwait(false);
                    }
                    catch (KeyNotFoundException)
                    {
                        session = null;
                    }
                }
            }
            else
            {
                session = _session;
            }

            if (session is null)
            {
                _emit(new AgentWire.ErrorEvent(req.Id, "NO_SESSION", "no session to compact"));
                return;
            }

            projection = new HostProjection(req.Id, session.SessionId, _emit);
            lock (_gate) _currentProjection = projection;

            if (session is IAgentCompactionOutcomeProvider provider)
            {
                var outcome = await provider.CompactWithOutcomeAsync(new AgentCompactionOptions { Instructions = req.Instructions }, token).ConfigureAwait(false);
                if (outcome is { Success: false })
                {
                    _emit(new AgentWire.ErrorEvent(req.Id, "COMPACTION_FAILED", outcome.Message ?? "compaction failed"));
                }
                else
                {
                    if (!projection.CompactionEmitted)
                        _emit(new AgentWire.CompactionEvent(req.Id, "manual", outcome?.PreCompactionTokens ?? 0, outcome?.PostCompactionTokens ?? 0) { Summary = outcome?.Summary });
                    _emit(new AgentWire.StatusEvent(req.Id, "compacted", outcome?.Message ?? "ok"));
                }
            }
            else
            {
                await session.CompactAsync(token).ConfigureAwait(false);
                _emit(new AgentWire.StatusEvent(req.Id, "compacted", "ok"));
            }
        }
        catch (OperationCanceledException)
        {
            _emit(new AgentWire.ErrorEvent(req.Id, "COMPACTION_CANCELLED", "compaction cancelled"));
        }
        catch (Exception ex)
        {
            _log("压缩失败：" + ex.Message);
            _emit(new AgentWire.ErrorEvent(req.Id, "COMPACTION_FAILED", ex.Message));
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_currentProjection, projection)) _currentProjection = null;
            }
            _inFlight.TryRemove(req.Id, out var removed);
            if (removed is not null) removed.Dispose();
            cts.Dispose();
            Touch();
        }
    }

    public async Task ResumeAsync(AgentWire.ResumeRequest req, CancellationToken ct)
    {
        Touch();
        try
        {
            if (string.IsNullOrWhiteSpace(req.SessionId))
            {
                _emit(new AgentWire.ErrorEvent(req.Id, "SESSION_REQUIRED", "resume.sessionId is required"));
                return;
            }

            if (req.Model is not null) RememberModelSecret(req.Model);
            using var turnScope = req.Model is null
                ? null
                : ModelFactory.Push(new ActiveTurn(req.Model, new AgentHeaderSnapshot(req.SessionId, "", "", 0), req.Id, AgentReasoningPresets.DefaultId));
            var session = await _runtime.ResumeSessionAsync(req.SessionId, NewResumeOptions(req.Model, AgentReasoningPresets.DefaultId, null, null), ct).ConfigureAwait(false);
            await InstallSessionAsync(session).ConfigureAwait(false);
            _emit(new AgentWire.StatusEvent(req.Id, "resumed", session.SessionId));
        }
        catch (KeyNotFoundException ex)
        {
            _emit(new AgentWire.ErrorEvent(req.Id, "SESSION_NOT_FOUND", ex.Message));
        }
        catch (Exception ex)
        {
            _log("恢复会话失败：" + ex.Message);
            _emit(new AgentWire.ErrorEvent(req.Id, "RESUME_FAILED", ex.Message));
        }
        finally
        {
            Touch();
        }
    }

    public void Cancel(string id)
    {
        if (_inFlight.TryGetValue(id, out var cts))
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    public void CompletePermission(AgentWire.PermissionResponseEvent response)
    {
        if (!_pendingPermissions.TryRemove(response.InteractionId, out var pending)) return;
        var decision = MapDecision(response, out var rememberForSession);
        if (rememberForSession && _pendingPermissionKinds.TryRemove(response.InteractionId, out var kind))
            _sessionAllowedKinds[kind] = 0;
        pending.TrySetResult(decision);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var cts in _inFlight.Values)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
        foreach (var pending in _pendingPermissions.Values)
            pending.TrySetResult(new AgentPermissionDecision(AgentPermissionDecisionKind.Cancel) { Source = AgentPermissionDecisionSource.User });
        _sessionAllowedKinds.Clear();
        _pendingPermissionKinds.Clear();

        IAgentSession? session;
        IDisposable? subscription;
        McpToolBridge? bridge;
        lock (_gate)
        {
            session = _session;
            subscription = _subscription;
            bridge = _bridge;
            _session = null;
            _subscription = null;
            _bridge = null;
            _currentProjection = null;
        }
        subscription?.Dispose();
        if (session is not null) await session.DisposeAsync().ConfigureAwait(false);
        bridge?.Dispose();
        await _runtime.DisposeAsync().ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<AgentToolDefinition>?> PrepareToolsAsync(AgentWire.TurnRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.CapabilityUrl))
            return [];

        McpToolBridge? bridge;
        lock (_gate)
        {
            bridge = _bridge;
            if (bridge is null || !string.Equals(_bridgeUrl, req.CapabilityUrl, StringComparison.Ordinal) ||
                !string.Equals(_bridgeToken, req.CapabilityToken, StringComparison.Ordinal))
            {
                bridge?.Dispose();
                _bridge = null;
                _bridgeUrl = null;
                _bridgeToken = null;
                bridge = null;
            }
        }

        if (bridge is null)
        {
            bridge = await McpToolBridge.ConnectAsync(req.CapabilityUrl, req.CapabilityToken, ct).ConfigureAwait(false);
            if (bridge is null) return null;
            lock (_gate)
            {
                _bridge = bridge;
                _bridgeUrl = req.CapabilityUrl;
                _bridgeToken = req.CapabilityToken;
            }
        }

        return await bridge.ListToolsAsync(ct).ConfigureAwait(false);
    }

    private async Task<IAgentSession> ResolveSessionAsync(AgentWire.TurnRequest req, string systemPrompt, CancellationToken ct)
    {
        var requested = string.IsNullOrWhiteSpace(req.SessionId) ? null : req.SessionId;
        var current = _session;
        var reuse = current is not null && !req.ConversationReset &&
                    (requested is null || string.Equals(current.SessionId, requested, StringComparison.Ordinal));
        if (reuse) return current!;

        IAgentSession created;
        var sessionId = req.ConversationReset ? null : requested;
        if (sessionId is not null)
        {
            try
            {
                created = await _runtime.ResumeSessionAsync(sessionId, NewResumeOptions(req.Model, string.IsNullOrWhiteSpace(req.Effort) ? AgentReasoningPresets.DefaultId : req.Effort, systemPrompt, req.WorkingDirectory), ct).ConfigureAwait(false);
            }
            catch (KeyNotFoundException)
            {
                created = await _runtime.CreateSessionAsync(NewCreateOptions(req, sessionId, systemPrompt), ct).ConfigureAwait(false);
            }
        }
        else
        {
            created = await _runtime.CreateSessionAsync(NewCreateOptions(req, null, systemPrompt), ct).ConfigureAwait(false);
        }

        await InstallSessionAsync(created).ConfigureAwait(false);
        return created;
    }

    private async Task InstallSessionAsync(IAgentSession session)
    {
        IAgentSession? previous;
        IDisposable? previousSubscription;
        lock (_gate)
        {
            previous = _session;
            previousSubscription = _subscription;
            _session = session;
            _subscription = session.Subscribe(OnSessionEvent);
        }
        previousSubscription?.Dispose();
        if (previous is not null && !ReferenceEquals(previous, session))
        {
            _sessionAllowedKinds.Clear();
            try { await previous.DisposeAsync().ConfigureAwait(false); } catch (Exception ex) { _log("释放旧会话失败：" + ex.Message); }
        }
    }

    private void OnSessionEvent(AgentEvent evt) => _currentProjection?.OnEvent(evt);

    private async Task<AgentPermissionDecision> RequestPermissionAsync(AgentPermissionRequest request, CancellationToken ct)
    {
        if (!request.RequiresUserDecision && _sessionAllowedKinds.ContainsKey(request.Kind))
        {
            return new AgentPermissionDecision(AgentPermissionDecisionKind.AllowForSession) { Source = AgentPermissionDecisionSource.Policy };
        }
        var tcs = _pendingPermissions.GetOrAdd(request.InteractionId, static _ => new TaskCompletionSource<AgentPermissionDecision>(TaskCreationOptions.RunContinuationsAsynchronously));
        using var registration = ct.Register(static state =>
        {
            var pending = (TaskCompletionSource<AgentPermissionDecision>)state!;
            pending.TrySetResult(new AgentPermissionDecision(AgentPermissionDecisionKind.Cancel) { Source = AgentPermissionDecisionSource.User });
        }, tcs);
        _pendingPermissionKinds[request.InteractionId] = request.Kind;
        try
        {
            var id = _activeTurnId ?? ModelFactory.CurrentTurnId ?? string.Empty;
            _emit(MapPermission(request, id));
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            _pendingPermissions.TryRemove(request.InteractionId, out _);
            _pendingPermissionKinds.TryRemove(request.InteractionId, out _);
        }
    }

    private static AgentWire.PermissionRequestEvent MapPermission(AgentPermissionRequest request, string id)
    {
        var evt = new AgentWire.PermissionRequestEvent(
            id,
            request.InteractionId,
            request.Kind,
            Command: null,
            WorkingDirectory: null,
            Reason: null,
            GrantRoot: null,
            ReviewDescription: null,
            Detail: null,
            Server: null,
            SkillName: null,
            Browser: null,
            Profile: null,
            Site: null,
            Action: null,
            Subject: null,
            ActionsJson: null)
        {
            RequiresUserDecision = request.RequiresUserDecision,
        };
        return request switch
        {
            AgentCommandPermissionRequest command => evt with
            {
                Command = command.Command,
                WorkingDirectory = command.WorkingDirectory,
                Reason = command.Reason,
                OutsideSandbox = command.OutsideSandbox,
                ActionsJson = command.Actions?.Select(static a => a.Command).ToArray(),
            },
            AgentFileChangePermissionRequest file => evt with
            {
                GrantRoot = file.GrantRoot,
                Reason = file.Reason,
            },
            AgentSkillPermissionRequest skill => evt with
            {
                Server = skill.Server,
                SkillName = skill.SkillName,
                Detail = skill.Uri,
            },
            AgentBrowserPermissionRequest browser => evt with
            {
                Browser = browser.Browser,
                Profile = browser.Profile,
                Site = browser.Site,
            },
            AgentCredentialPermissionRequest credential => evt with
            {
                Action = credential.Action,
                Subject = credential.Subject,
                Detail = credential.Detail,
            },
            AgentSessionDeletionPermissionRequest deletion => evt with { Detail = deletion.Detail },
            AgentGenericPermissionRequest generic => evt with
            {
                ReviewDescription = generic.ReviewDescription,
                Detail = generic.Raw.GetRawText(),
            },
            _ => evt,
        };
    }

    private static AgentPermissionDecision MapDecision(AgentWire.PermissionResponseEvent response, out bool rememberForSession)
    {
        rememberForSession = false;
        var decision = response.Decision.Trim().ToLowerInvariant();
        switch (decision)
        {
            case "allow_once":
                return new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce) { Source = AgentPermissionDecisionSource.User };
            case "allow_for_session":
            case "allow_always":
                rememberForSession = true;
                return new AgentPermissionDecision(AgentPermissionDecisionKind.AllowForSession) { Source = AgentPermissionDecisionSource.User };
            case "cancel":
                return new AgentPermissionDecision(AgentPermissionDecisionKind.Cancel) { Source = AgentPermissionDecisionSource.User };
            default:
                return AgentPermissionDecision.DeniedByUser(response.Feedback);
        }
    }

    private AgentSessionCreateOptions NewCreateOptions(AgentWire.TurnRequest req, string? sessionId, string systemPrompt)
        => new()
        {
            SessionId = sessionId,
            ProviderKey = ProviderKey,
            Model = req.Model?.ModelId,
            ReasoningEffort = ModelFactory.MapEffort(string.IsNullOrWhiteSpace(req.Effort) ? AgentReasoningPresets.DefaultId : req.Effort),
            WorkingDirectory = req.WorkingDirectory,
            ProjectRoots = ValidRoots(req.WorkingDirectory),
            DeveloperInstructions = WorkspaceInstructions.Load(req.WorkingDirectory, _log),
            WriteGuard = BuildWriteGuard(req.WorkingDirectory),
            CommandGuard = GuardCommand,
            Environment = AgentProcessEnvironment.Empty,
            Streaming = true,
            HasInteractiveUser = true,
            InstructionsAlreadyComposed = false,
            SystemMessage = systemPrompt,
            OnPermissionRequest = RequestPermissionAsync,
        };

    private AgentSessionResumeOptions NewResumeOptions(AgentWire.ModelEndpoint? model, string effortId, string? systemPrompt, string? workingDirectory)
        => new()
        {
            ProviderKey = ProviderKey,
            Model = model?.ModelId,
            ReasoningEffort = ModelFactory.MapEffort(effortId),
            WorkingDirectory = workingDirectory,
            ProjectRoots = ValidRoots(workingDirectory),
            DeveloperInstructions = WorkspaceInstructions.Load(workingDirectory, _log),
            WriteGuard = BuildWriteGuard(workingDirectory),
            CommandGuard = GuardCommand,
            Environment = AgentProcessEnvironment.Empty,
            Streaming = true,
            HasInteractiveUser = true,
            InstructionsAlreadyComposed = false,
            SystemMessage = systemPrompt,
            OnPermissionRequest = RequestPermissionAsync,
        };

    private static IReadOnlyList<string> ValidRoots(string? workingDirectory)
        => string.IsNullOrWhiteSpace(workingDirectory) ? [] : [Path.GetFullPath(workingDirectory)];

    private static AgentWriteGuard? BuildWriteGuard(string? workingDirectory)
        => string.IsNullOrWhiteSpace(workingDirectory)
            ? null
            : new AgentWriteGuard(
                writableRoots: [Path.GetFullPath(workingDirectory)],
                protectedRoots: [],
                writableExceptions: [],
                homeDirectory: Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))
            {
                InSandbox = true,
            };

    private static ValueTask<string?> GuardCommand(string command, string workingDirectory, CancellationToken cancellationToken)
        => ValueTask.FromResult(DestructiveCommandPolicy.TryFindViolation(command, hostRules: true, out var reason)
            ? "命令被安全策略拒绝：" + reason
            : null);

    private IReadOnlyCollection<string> CollectSecrets()
    {
        var config = SharedConfig.Load("agents.json");
        var values = new List<string>();
        void Add(string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) values.Add(value.Trim());
        }

        Add(config.GetString("search", "apiKey"));
        Add(config.GetString("vpn", "secret"));
        Add(config.GetString("vpn", "subscriptionUrl"));
        Add(config.GetString("vpn", "externalController"));
        Add(config.GetString("orchestrator", "planner", "apiKey"));
        Add(config.GetString("wci", "llm", "apiKey"));
        Add(config.GetString("viewImage", "llm", "apiKey"));
        return values;
    }

    private void RememberModelSecret(AgentWire.ModelEndpoint model)
    {
        if (!string.IsNullOrWhiteSpace(model.ApiKey)) _secretMasker.Retain(model.ApiKey.Trim());
        if (!string.IsNullOrWhiteSpace(model.ApiKeyEnv))
        {
            var fromEnv = Environment.GetEnvironmentVariable(model.ApiKeyEnv.Trim());
            if (!string.IsNullOrWhiteSpace(fromEnv)) _secretMasker.Retain(fromEnv.Trim());
        }
        _secretMasker.Refresh();
    }

    private static AgentInput BuildInput(AgentWire.TurnRequest req)
    {
        var items = new List<AgentInputItem>();
        if (!string.IsNullOrWhiteSpace(req.Summary))
            items.Add(new AgentInputItem.HostContext("summary", "【上下文摘要】\n" + req.Summary));
        if (req.Images is { Count: > 0 } images)
        {
            foreach (var image in images)
            {
                if (!string.IsNullOrWhiteSpace(image))
                    items.Add(new AgentInputItem.ImageUrl(image));
            }
        }
        items.Add(new AgentInputItem.Text(req.Input));
        return new AgentInput(items);
    }

    private string BuildSystemPrompt(string? system)
    {
        if (!string.IsNullOrWhiteSpace(system)) return system;
        var builder = new StringBuilder();
        builder.AppendLine("你是 Coax 桌面端的 Coordinator：一个全局会话，替用户操作 Coax、跟进 TODO。");
        var instructions = GlobalInstructions.Load(_log);
        if (instructions.Length > 0)
        {
            builder.AppendLine();
            builder.AppendLine("【最高优先级 · 全局 AGENT.md】");
            builder.AppendLine("以下是本会话的行为规则，优先级高于本提示的其余任何内容；发生冲突时一律按它执行。");
            builder.AppendLine(instructions);
        }
        builder.AppendLine();
        builder.AppendLine("【图片】");
        builder.AppendLine("- view_image 可读任意路径的图片文件，直接返回图像内容，直接看图判断，不要凭文件名猜内容。");
        builder.AppendLine("- read_file 读文本文件；遇到图片同样返回图像内容（可直接查看）。");
        builder.AppendLine("- 工作区内的图片路径可以写进 TODO 的正文 / 验收，后续会话按路径回看。");
        builder.AppendLine("- 临时目录（%TEMP% 等）的图片只在本回合读取内容；不要把临时路径写进 TODO（会被清理），需要留证时把结论或图片复制到工作区后再引用。");
        builder.AppendLine("- 文件 / 检索 / 写入 / 命令工具统一经桌面能力通道执行，默认作用于当前工作区（SSH 模式下是远端主机）。");
        builder.AppendLine();
        builder.AppendLine("【工具契约】");
        builder.AppendLine("工具清单、参数与错误码以能力通道下发的各工具说明为准；本提示不重复工具规则。" + (instructions.Length > 0 ? string.Empty : "AGENT.md 缺失时按默认行为：先结论后背景；失败如实说明；高风险操作走 coax_do 并等待用户授权。"));
        return builder.ToString();
    }

    private void Fail(HostProjection projection, string id, string? sessionId, string code, string message)
    {
        _emit(new AgentWire.ErrorEvent(id, code, message));
        projection.EndIfNeeded(sessionId, "error", code);
    }
}
