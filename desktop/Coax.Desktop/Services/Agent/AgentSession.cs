using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Coax.Acp;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Services.Agent;

/// <summary>
/// Agent 的会话运行时：回合循环在独立进程 <c>Coax.AgentHost</c> 里跑，
/// 这里负责历史 / 归档、把事件流投影成 <see cref="Runtime"/> 的行集合，并把权限请求桥接到授权卡。
/// </summary>
public sealed partial class AgentSession
{
    private readonly SessionRuntime _runtime;
    private readonly IUiDispatcher _ui;
    private readonly IAgentToolHost _toolHost;
    private readonly AgentTools _tools;
    private readonly AgentStore _store;
    private readonly Action? _changed;
    private readonly Action<string>? _log;
    private readonly Action? _onUserMessage;
    private readonly Func<IReadOnlyList<AgentModel>>? _catalog;
    /// <summary>
    /// 回合传输：默认走独立进程的 NDJSON 流（<c>turn</c> / <c>compact</c>）；单测注入脚本化事件流验证行投影与落盘。
    /// </summary>
    private readonly Func<string, JsonObject, CancellationToken, IAsyncEnumerable<JsonObject>>? _transport;
    /// <summary>
    /// 确保独立进程就绪（拉起 + 握手）：单测注入以覆盖「未预热直接发送」与启动失败分支；
    /// 生产为 <see cref="AgentHostProcess.EnsureAsync"/>。
    /// </summary>
    private readonly Func<CancellationToken, Task<AgentHostInfo>>? _ensureHost;
    private readonly Action? _streamed;
    /// <summary>宿主 <c>permission_request</c> 的桌面桥：返回 <c>allow_once</c> / <c>allow_for_session</c> / <c>cancel</c> 等决定字符串。</summary>
    private readonly Func<AgentWire.PermissionRequestEvent, CancellationToken, Task<string>>? _permissionHandler;
    /// <summary>请求会话身份：对标 Grok Build 的 x-grok-session-id / agent-id，跨重启稳定。</summary>
    private readonly AgentConversationContext _headers;

    private readonly List<AgentTurn> _turns = [];
    private readonly List<AgentCompaction> _compactions = [];
    /// <summary>
    /// 每个回合在会话流里的首行对象：压缩卡按摘要边界插入 / 回放用。
    /// 存对象而不是行号：压缩卡插入与行预算裁头都会让绝对下标漂移，连续压缩时旧下标会插错位置。
    /// </summary>
    private readonly Dictionary<DateTimeOffset, TranscriptRow> _turnAnchors = new();
    private readonly object _saveGate = new();
    private readonly object _persistQueueGate = new();
    private readonly Queue<(string Label, Func<Task> Run)> _persistQueue = new();
    private bool _persistPumpRunning;
    private readonly object _ctsGate = new();
    private long _saveEpoch;
    /// <summary>对话代次：「新会话」自增；在途回合收尾时据此丢弃上一段对话的落盘。</summary>
    private int _conversationEpoch;

    /// <summary>宿主交回的会话句柄（<c>turn.end</c> / <c>compact</c> 的 <c>session_id</c>）：下一轮据此续接同一会话。</summary>
    private string? _agentSessionJson;
    /// <summary>已经送进模型的环境快照；未变化时不再附带，避免每轮多出几十个未命中 token。</summary>
    private string? _sentEnvironmentSnapshot;
    private AgentModel? _model;
    private string? _modelKey;
    private bool _missingCredentials;
    private bool _configured;
    /// <summary>独立进程二进制缺失：Agent 必须走进程外，缺失时不可发送并给出明确原因。</summary>
    private bool _hostMissing;
    private string? _hostError;
    private CancellationTokenSource? _cts;
    /// <summary>0 = 空闲，1 = 压缩中：Interlocked 抢占，只允许一个手动压缩。</summary>
    private int _compacting;
    /// <summary>压缩落盘日志：运行日志只存在内存里，重启后无法回答「为什么没触发 / 为什么没出卡」。</summary>
    private readonly AgentCompactionLog _compactLog = new();

    // ── 上下文用量（输入栏环 / hover 面板）──
    // 工具循环里每个回合会有多次调用：成本口径（输入 / 输出 / Cache）按调用累加；
    // 上下文口径只取「最近一次调用的 prompt」（_lastPromptTokens），对应 ACP 的 _meta.totalTokens。
    private readonly object _usageGate = new();
    private readonly Dictionary<string, AgentModelUsage> _sessionModels = new(StringComparer.Ordinal);
    private long _turnInput, _turnOutput, _turnApiMs;
    /// <summary>最近一次 API 调用的 prompt tokens（上下文占用）：只覆盖、不累加。</summary>
    private long _lastPromptTokens;
    private long? _turnCached, _turnCacheCreation;
    private int _turnCalls;
    private bool _turnCounted;
    private long _sessionInput, _sessionOutput, _sessionApiMs;
    private long? _sessionCached, _sessionCacheCreation;
    private int _sessionModelCalls, _sessionTurns;
    private ContextUsage? _turnUsage;
    private ContextUsage? _turnPersistUsage;

    /// <summary>能力通道坐标：每窗口一份，换窗口 / 重启后重新生成。</summary>
    private string? _capabilityUrl;
    private string? _capabilityToken;

    private readonly record struct CompactionNotice(long TokensBefore, long TokensAfter, string? Summary);

    public AgentSession(SessionRuntime runtime, IUiDispatcher ui, IAgentToolHost toolHost,
        AgentTools tools, AgentStore store, Action? changed = null, Action<string>? log = null,
        Action? onUserMessage = null, Func<IReadOnlyList<AgentModel>>? catalog = null,
        Func<string, JsonObject, CancellationToken, IAsyncEnumerable<JsonObject>>? transport = null,
        Action? streamed = null,
        Func<CancellationToken, Task<AgentHostInfo>>? ensureHost = null,
        Func<AgentWire.PermissionRequestEvent, CancellationToken, Task<string>>? permissionHandler = null)
    {
        _runtime = runtime;
        _ui = ui;
        _toolHost = toolHost;
        _tools = tools;
        _store = store;
        _changed = changed;
        _log = log;
        // 会话身份在启动恢复前读盘：恢复同一段对话时上游 session 也保持不变。
        _headers = new AgentConversationContext(_store.Root, _log);
        // 用户亲自发消息（非自动继续轮）由会话在开回合时回调：自动继续链清零。
        _onUserMessage = onUserMessage;
        // 模型目录只用于装配与「能否发送」判定；单测注入空目录即可走「模型未配置」分支。
        _catalog = catalog;
        // 单测注入回合传输：同一进程里验证发送 / 停止键取消。
        _transport = transport;
        _ensureHost = ensureHost;
        // 每个可见分片落行后通知宿主：视图据此走与普通会话相同的「跟随到底」节流。
        _streamed = streamed;
        _permissionHandler = permissionHandler;
        RefreshModel();
        LoadPersisted();
    }

    public SessionRuntime Runtime => _runtime;

    /// <summary>探针：已完成回合数。</summary>
    internal int TurnCountForProbe => _turns.Count;

    /// <summary>模型与凭据齐备、且独立进程可定位；否则输入禁用但仍保留会话。</summary>
    public bool Available => _configured;

    /// <summary>独立进程可定位：显式注入客户端（探针 / 单测）或 <c>Coax.AgentHost</c> 存在。</summary>
    private bool HostReady => _transport is not null || AgentHostProcess.Available;

    private const string MissingHostText =
        "Coordinator 必须通过独立进程运行：未找到 Coax.AgentHost（应用目录 / 开发产物 / COAX_AGENT_HOST_EXE）";

    /// <summary>独立进程缺失（与「模型未配置」分开显示，便于定位是构建产物问题）。</summary>
    public bool HostMissing => _hostMissing;

    /// <summary>独立进程缺失的可读原因；其余情况为 null。</summary>
    public string? HostError => _hostError;

    /// <summary>
    /// 最近一条真实用户消息（自动继续轮不算）：<c>create_session</c> 的 task 不得原样复制它。
    /// 启动恢复时取最后一条用户回合。
    /// </summary>
    public string? LastUserText { get; private set; }

    /// <summary>
    /// 重新读取选中的模型与模型目录，只更新「能否发送」与显示名；选择下一轮生效。
    /// </summary>
    public void RefreshModel()
    {
        var settings = AgentPolicy.Read();
        var model = FindModel(settings.ModelKey);
        var credentials = model is not null && model.HasCredentials;
        _missingCredentials = !credentials;
        _hostMissing = credentials && !HostReady;
        _hostError = _hostMissing ? MissingHostText : null;
        _configured = credentials && !_hostMissing;
        _model = model;
        _modelKey = model?.Key;
        _sentEnvironmentSnapshot = null;
    }

    /// <summary>能力通道坐标：窗口进入 Agent 表面后注入；缺坐标时宿主没有工具清单。</summary>
    public void ApplyCapability(string url, string token)
    {
        _capabilityUrl = url;
        _capabilityToken = token;
    }

    /// <summary>
    /// 按目录选出模型并判定「能否发送」；独立进程缺失与模型缺失分开报。
    /// </summary>
    private bool EnsureModel()
    {
        var settings = AgentPolicy.Read();
        var model = FindModel(settings.ModelKey);
        if (model is null || !model.HasCredentials)
        {
            _configured = false;
            _missingCredentials = true;
            _hostMissing = false;
            _hostError = null;
            _model = model;
            _modelKey = null;
            return false;
        }
        if (!HostReady)
        {
            _configured = false;
            _missingCredentials = false;
            _hostMissing = true;
            _hostError = MissingHostText;
            _model = model;
            _modelKey = null;
            _log?.Invoke(MissingHostText);
            return false;
        }
        _configured = true;
        _missingCredentials = false;
        _hostMissing = false;
        _hostError = null;
        _model = model;
        _modelKey = model.Key;
        return true;
    }

    /// <summary>回合传输：默认是独立进程的 NDJSON 流；单测注入脚本化事件流。</summary>
    private IAsyncEnumerable<JsonObject> TurnTransport(string op, JsonObject payload, CancellationToken ct) =>
        _transport is { } transport
            ? transport(op, payload, ct)
            : AgentHostProcess.StreamAsync(op, payload, ct);

    /// <summary>最近一次压缩摘要：新会话首次播种时作为系统消息进模型上下文。</summary>
    private string? LatestSummary() =>
        _compactions.Count > 0 && !string.IsNullOrWhiteSpace(_compactions[^1].Summary)
            ? _compactions[^1].Summary
            : null;

    private static AgentWire.ModelEndpoint ToEndpoint(AgentModel model) => new(
        model.Key,
        model.DisplayName,
        model.ModelId,
        model.BaseUrl,
        model.ApiKey,
        model.ApiKeyEnv,
        model.ContextWindow,
        model.MaxOutputTokens,
        CopyMap(model.ReasoningEfforts),
        CopyMap(model.ExtraHeaders),
        model.Source);

    private static Dictionary<string, string>? CopyMap(IReadOnlyDictionary<string, string> map) =>
        map.Count == 0
            ? null
            : map.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);

    private static long FrameLong(JsonObject frame, string key)
    {
        if (frame[key] is not JsonValue value) return 0;
        if (value.TryGetValue<long>(out var wide)) return wide;
        return value.TryGetValue<int>(out var narrow) ? narrow : 0;
    }

    public bool Busy => _runtime.Busy;

    /// <summary>最近一次回合结束时刻（UTC）；尚未跑过回合为 null。延迟派发队列据此计算空闲。</summary>
    public DateTimeOffset? LastTurnEndedAt { get; private set; }

    /// <summary>回合结束（完成 / 取消 / 异常）。可能在非 UI 线程触发，订阅方自行回到 UI。</summary>
    public event Action? TurnEnded;

    /// <summary>最近一次串行写盘失败原因（历史 / 压缩 / 新会话）；只增不清，供 UI 与探针观察。</summary>
    public string? LastPersistError { get; private set; }

    /// <summary>串行写盘队列消费失败（回合 / 压缩 / 新会话）：参数为可直接展示的失败原因。</summary>
    public event Action<string>? PersistFailed;

    public string ModelName => _model?.DisplayName ?? "";

    /// <summary>
    /// 用户发送一条消息：真实用户回合（落 UserRow）。回合循环在 <c>Coax.AgentHost</c> 里跑，
    /// 这里只把事件流投影成行并把结果写进归档。
    /// 返回是否真正开了一个回合（忙碌早退 / 模型不可用返回 false，自动继续轮据此回退额度）。
    /// </summary>
    public async Task<bool> SendAsync(string prompt, IReadOnlyList<ImageAttachment>? images = null,
        bool autoContinue = false)
    {
        // 斜杠命令归本机执行：不落用户行、不发模型。面板关闭后手敲命令再回车也走这里，原文不会进入 prompt。
        if (!autoContinue && images is not { Count: > 0 } && AgentCommands.Match(prompt) is { } command)
        {
            await ExecuteCommandAsync(command).ConfigureAwait(true);
            return true;
        }
        // 图片附件可以和空正文一起发（纯图消息）：正文为空但带了图时仍要开回合。
        var attachments = images is { Count: > 0 } ? images : null;
        if (string.IsNullOrWhiteSpace(prompt) && attachments is null) return false;
        if (!_runtime.TryBeginTurn(out var slotToken)) return false;
        var conversation = Volatile.Read(ref _conversationEpoch);
        // 用户亲自发消息：自动继续链清零；自动继续轮不清零（同一入口由参数区分）。
        if (!autoContinue)
        {
            _onUserMessage?.Invoke();
            LastUserText = prompt;
        }

        var reply = new StringBuilder();
        var toolCalls = new List<AgentStoredTool>();
        List<AgentSegment> segments = [];
        var compactions = new List<CompactionNotice>();
        AssistantRow? assistant = null;
        ThoughtRow? thought = null;
        string? failure = null;
        var cancelled = false;
        var requestSent = false;
        TranscriptRow? turnAnchor = null;
        List<AgentTurnImage>? storedImages = null;
        string? agentSession = null;

        // 思考 / 正文 / 工具按宿主上报的顺序逐段成行：正文遇到工具调用即收口，
        // 工具结果之后的正文另起一条，避免整回合正文都写回第一条气泡。
        async Task CloseThoughtAsync()
        {
            if (thought is not { } row) return;
            thought = null;
            await _ui.InvokeAsync(() =>
            {
                if (string.IsNullOrWhiteSpace(row.Text))
                {
                    _runtime.Rows.Remove(row);
                }
                else
                {
                    row.MarkDone(_runtime.ThinkingFoldMode);
                }
                if (ReferenceEquals(_runtime.ThoughtRow, row)) _runtime.ThoughtRow = null;
            });
        }

        async Task CloseAssistantAsync()
        {
            if (assistant is not { } row) return;
            assistant = null;
            await _ui.InvokeAsync(row.FinalizeStreaming);
        }

        CancellationTokenSource? cts = null;
        var started = false;
        var modelUnavailable = false;
        try
        {
            if (!EnsureModel())
            {
                await AppendSystemAsync(_hostMissing
                    ? MissingHostText + "。用 build.ps1 编出独立进程后重试。"
                    : _missingCredentials
                        ? "Coordinator 模型未配置或缺少凭据：在 agents.json 里选择可用模型。"
                        : "Coordinator 模型不可用：模型目录为空。");
                modelUnavailable = true;
                return false;
            }

            // 图片在回合开始后才落侧车：模型没配置 / 回合没开起来不产生孤儿文件。
            var prepared = PrepareImages(attachments);
            var sendImages = prepared.Send;
            storedImages = prepared.Stored;

            cts = new CancellationTokenSource();
            lock (_ctsGate) _cts = cts;
            var ct = cts.Token;
            _tools.BeginTurn(autoContinue);
            ResetTurnUsage();
            await _ui.InvokeAsync(() =>
            {
                // 回合槽已在入口用 TryBeginTurn 原子占用；这里只同步 UI 状态，不再写 Busy。
                _runtime.StatusPill = "Running";
                _runtime.StatusText = "Coordinator · " + ModelName;
                _runtime.StatusState = "running";
                // 不清空 TurnUsage：上一回合的用量要一直显示到本回合首个 usage 上报。
            });
            _changed?.Invoke();
            started = true;

            try
            {
                // 自动继续产生的消息折叠成一条摘要；历史仍按真实用户消息进入模型上下文。
                await _ui.InvokeAsync(() =>
                {
                    var row = autoContinue
                        ? (TranscriptRow)new SystemRow("自动处理：收到派发会话的结果回报，正在跟进…")
                        : new UserRow(prompt, EchoImages(attachments));
                    turnAnchor = row;
                    _runtime.Rows.Add(row);
                });

                if (_transport is null)
                {
                    AgentHostInfo host;
                    try
                    {
                        host = await (_ensureHost ?? AgentHostProcess.EnsureAsync)(ct).ConfigureAwait(true);
                    }
                    catch (AgentHostException ex)
                    {
                        var reason = $"Coordinator 独立进程不可用（{ex.Kind}）：{ex.Message}";
                        failure = reason;
                        await AppendSystemAsync(reason);
                        return true;
                    }
                    if (!host.Capabilities.Contains("turn"))
                    {
                        var reason = "Coax.AgentHost 未提供 turn（协议 " +
                                     host.Protocol + "）：用 build.ps1 重编独立进程";
                        failure = reason;
                        await AppendSystemAsync(reason);
                        return true;
                    }
                }
                var (snapshot, workingDirectory) = await CaptureEnvironmentAsync().ConfigureAwait(true);
                // 环境快照只在变化时附带：未变化时重复发送会让每轮多出几十个未命中 token。
                var input = string.IsNullOrWhiteSpace(prompt) ? "（用户发送了图片）" : prompt;
                if (!string.Equals(snapshot, _sentEnvironmentSnapshot, StringComparison.Ordinal))
                    input = input + "\n\n【环境快照】\n" + snapshot;
                // 回合边界：配合宿主的「模型调用 #n」日志，判断缓存命中率下降发生在哪一次调用。
                _headers.BeginTurn(_turns.Count + 1);
                var identity = _headers.Snapshot();
                _log?.Invoke($"Coordinator 回合开始：历史回合={_turns.Count}，session={identity.SessionId}");
                var request = new AgentWire.TurnRequest(
                    Id: Guid.NewGuid().ToString("N"),
                    Model: ToEndpoint(_model!),
                    Effort: AgentReasoningPresets.NormalizeId(_runtime.EffortId),
                    System: null,
                    Input: input,
                    SessionId: _agentSessionJson,
                    WorkingDirectory: workingDirectory,
                    CapabilityUrl: _capabilityUrl,
                    CapabilityToken: _capabilityToken,
                    IdentitySessionId: identity.SessionId,
                    IdentityGroupId: identity.GroupId,
                    IdentityAgentId: identity.AgentId,
                    IdentityTurnIndex: identity.TurnIndex,
                    Summary: _agentSessionJson is null ? LatestSummary() : null,
                    ConversationReset: _agentSessionJson is null,
                    Images: sendImages);
                requestSent = true;
                _sentEnvironmentSnapshot = snapshot;
                var payload = JsonSerializer.SerializeToNode(request, AgentJsonContext.Default.TurnRequest) as JsonObject
                              ?? new JsonObject();
                await foreach (var frame in TurnTransport("turn", payload, ct).ConfigureAwait(false))
                {
                    var type = (string?)frame["type"] ?? "";
                    // 取消后仍要消费 turn.end：取消提示 / 会话句柄都在这一帧里。
                    if (ct.IsCancellationRequested && type != "turn.end") break;
                    switch (type)
                    {
                        case "thinking":
                        {
                            var text = (string?)frame["text"] ?? "";
                            if (text.Length == 0) break;
                            AppendSegment(segments, AgentSegmentKind.Thought, text);
                            // 思考块自成一段：后面的正文 / 工具从新行开始。
                            await CloseAssistantAsync();
                            await _ui.InvokeAsync(() =>
                            {
                                if (thought is not { } row)
                                {
                                    // 首个非空分片才建行；纯空白分片不制造空行。
                                    if (string.IsNullOrWhiteSpace(text)) return;
                                    row = new ThoughtRow(text);
                                    thought = row;
                                    _runtime.ThoughtRow = row;
                                    _runtime.Rows.Add(row);
                                }
                                else
                                {
                                    row.AppendStreaming(text);
                                    row.FlushStreaming();
                                }
                                _streamed?.Invoke();
                            });
                            break;
                        }
                        case "delta":
                        {
                            var text = (string?)frame["text"] ?? "";
                            if (text.Length == 0) break;
                            reply.Append(text);
                            AppendSegment(segments, AgentSegmentKind.Assistant, text);
                            await CloseThoughtAsync();
                            await _ui.InvokeAsync(() =>
                            {
                                if (assistant is not { } row)
                                {
                                    row = new AssistantRow("");
                                    assistant = row;
                                    _runtime.Rows.Add(row);
                                }
                                row.AppendStreaming(text);
                                row.FlushStreaming();
                                _streamed?.Invoke();
                            });
                            break;
                        }
                        case "tool.call":
                        {
                            var callId = (string?)frame["call_id"] ?? "";
                            var name = (string?)frame["name"] ?? "tool";
                            JsonObject? arguments = null;
                            if ((string?)frame["arguments_json"] is { Length: > 0 } raw)
                            {
                                try { arguments = JsonNode.Parse(raw) as JsonObject; }
                                catch (JsonException) { arguments = null; }
                            }
                            segments.Add(new AgentSegment(AgentSegmentKind.Tool, "", name, callId, false));
                            await CloseThoughtAsync();
                            await CloseAssistantAsync();
                            await _ui.InvokeAsync(() => AddToolRow(callId, name, arguments));
                            break;
                        }
                        case "tool.result":
                        {
                            var callId = (string?)frame["call_id"] ?? "";
                            var name = (string?)frame["name"] ?? "tool";
                            var content = (string?)frame["content"] ?? "";
                            var isError = (bool?)frame["is_error"] == true;
                            var diff = (string?)frame["diff"];
                            var capped = Cap(content, SessionRuntime.MaxToolBodyChars);
                            toolCalls.Add(new AgentStoredTool(name, capped));
                            CompleteToolSegment(segments, callId, name, capped, isError);
                            await _ui.InvokeAsync(() => CompleteToolRow(callId, content, isError, diff));
                            break;
                        }
                        case "usage":
                            CaptureUsage(
                                FrameLong(frame, "input_tokens"),
                                FrameLong(frame, "output_tokens"),
                                FrameLong(frame, "cache_read_tokens"),
                                FrameLong(frame, "cache_write_tokens"),
                                (string?)frame["model"],
                                0);
                            break;
                        case "status":
                        {
                            var kind = (string?)frame["kind"] ?? "";
                            var message = (string?)frame["message"] ?? "";
                            if (kind is "compacting" or "warning" or "reconnecting")
                            {
                                var text = kind switch
                                {
                                    "warning" => message.Length > 0 ? "Warning: " + message : "Warning",
                                    "reconnecting" => "Reconnecting…",
                                    _ => "Compacting context…",
                                };
                                await _ui.InvokeAsync(() => _runtime.StatusText = "Coordinator · " + text);
                            }
                            else if (kind == "compacted" && message.Length > 0 && message != "ok")
                            {
                                _log?.Invoke("Coordinator 上下文压缩：" + message);
                            }
                            break;
                        }
                        case "compaction":
                            compactions.Add(new CompactionNotice(
                                FrameLong(frame, "tokens_before"),
                                FrameLong(frame, "tokens_after"),
                                (string?)frame["summary"]));
                            break;
                        case "permission_request":
                        {
                            AgentWire.PermissionRequestEvent? permission = null;
                            try
                            {
                                permission = JsonSerializer.Deserialize(frame.ToJsonString(),
                                    AgentJsonContext.Default.PermissionRequestEvent);
                            }
                            catch (JsonException)
                            {
                                permission = null;
                            }
                            if (permission is null) break;
                            var decision = "cancel";
                            if (_permissionHandler is { } handler)
                            {
                                try
                                {
                                    decision = await handler(permission, ct).ConfigureAwait(true);
                                }
                                catch (Exception ex)
                                {
                                    _log?.Invoke("Coordinator 权限请求处理失败：" + ex.Message);
                                    decision = "cancel";
                                }
                            }
                            if (_transport is null)
                            {
                                var response = new AgentWire.PermissionResponseEvent(
                                    permission.InteractionId, decision, null, null);
                                if (JsonSerializer.SerializeToNode(response,
                                        AgentJsonContext.Default.PermissionResponseEvent) is JsonObject responseFrame)
                                    AgentHostProcess.Send("permission_response", responseFrame);
                            }
                            break;
                        }
                        case "turn.end":
                        {
                            var reason = (string?)frame["reason"] ?? "";
                            if (reason == "cancelled") cancelled = true;
                            if ((string?)frame["session_id"] is { Length: > 0 } sessionId) agentSession = sessionId;
                            if (reason == "error" && failure is null)
                                failure = (string?)frame["error_code"] ?? "回合失败";
                            if ((string?)frame["reply"] is { Length: > 0 } full && reply.Length == 0)
                                reply.Append(full);
                            break;
                        }
                        case "error":
                            failure = (string?)frame["message"] ?? "回合失败";
                            break;
                    }
                }
                if (cancelled) await AppendSystemAsync("已取消当前回合");
            }
            catch (OperationCanceledException)
            {
                await AppendSystemAsync("已取消当前回合");
            }
            catch (Exception ex)
            {
                failure = ex.Message;
                await _ui.InvokeAsync(() => _runtime.Rows.Add(new ErrorRow(ex.Message)));
                _log?.Invoke("Coordinator 回合失败：" + ex.Message);
            }
            return true;
        }
        finally
        {
            try
            {
                if (started)
                {
                    // 宿主交回的会话句柄是下一轮的续接依据：整段播种只发生在新对话 / 无句柄时。
                    if (requestSent && agentSession is { Length: > 0 } &&
                        conversation == Volatile.Read(ref _conversationEpoch))
                        _agentSessionJson = agentSession;
                    // 回合结束（完成 / 取消 / 异常）都要收口当前思考与正文段。
                    await CloseThoughtAsync();
                    await CloseAssistantAsync();
                }
                await _ui.InvokeAsync(() =>
                {
                    _runtime.EndTurn(slotToken);
                    if (!started)
                    {
                        _runtime.StatusPill = "Ready";
                        _runtime.StatusText = modelUnavailable
                            ? "Coordinator 模型未配置"
                            : (Available ? "Coordinator · " + ModelName : "Coordinator · Model not configured");
                        _runtime.StatusState = "ready";
                    }
                    else if (failure is null)
                    {
                        _runtime.StatusPill = "Ready";
                        _runtime.StatusText = Available ? "Coordinator · " + ModelName : "Coordinator · Model not configured";
                        _runtime.StatusState = "ready";
                    }
                    else
                    {
                        _runtime.StatusPill = "Error";
                        _runtime.StatusText = "Coordinator · Turn failed";
                        _runtime.StatusState = "error";
                    }
                });
            }
            finally
            {
                // UI 回调异常也必须释放回合槽，避免 Agent 会话永久忙碌。
                _runtime.EndTurn(slotToken);
                if (cts is not null)
                {
                    // CTS 代次：只清 / 释放自己持有的实例；后继回合已替换 _cts 时保留它。
                    lock (_ctsGate)
                    {
                        if (ReferenceEquals(_cts, cts)) _cts = null;
                    }
                    cts.Dispose();
                }
                if (started)
                {
                    ContextUsage? turnUsage;
                    lock (_usageGate) turnUsage = _turnPersistUsage;
                    // 用户在回合收尾前点了「新会话」：上一段对话的回合不再写进新对话。
                    if (conversation == Volatile.Read(ref _conversationEpoch))
                    {
                        RecordTurn(prompt, reply.ToString(), toolCalls, autoContinue, turnUsage, segments,
                            conversation, turnAnchor, storedImages, compactions);
                    }
                    LastTurnEndedAt = DateTimeOffset.UtcNow;
                }
                _changed?.Invoke();
                if (started)
                {
                    try { TurnEnded?.Invoke(); }
                    catch (Exception) { /* 订阅方的失败不掩盖回合结果 */ }
                }
            }
        }
    }

    /// <summary>取消在途回合（Chat 停止键）。</summary>
    public void Cancel()
    {
        CancellationTokenSource? cts;
        lock (_ctsGate) cts = _cts;
        try { cts?.Cancel(); }
        catch (Exception) { /* 已结束或已释放 */ }
    }

    /// <summary>
    /// 开一段新对话（Agent 表面的「新会话」）：先把当前对话归档，再清空会话流、模型上下文、用量与已落盘回合。
    /// Agent 是全局单会话，新建不换运行时、也不落任何工作区。
    /// 在途回合先取消再清：旧回合的写回落进新对话就串了；等待窗口内没停下返回 false。
    /// </summary>
    public async Task<bool> StartNewConversationAsync()
    {
        if (!await WaitForConversationIdleAsync()) return false;
        ArchiveCurrentConversation();
        await ResetConversationStateAsync();
        await PersistSnapshotAsync("新会话落盘失败", new AgentSnapshot([], [], null));
        _changed?.Invoke();
        return true;
    }

    /// <summary>
    /// 载入一段归档对话（历史面板）：当前对话先归档，再清空内存与会话流，把归档回合写回
    /// <c>session.json</c> 后按启动恢复同一套投影重建行。后续回合从头播种模型上下文。
    /// 归档不存在 / 损坏返回 false，当前对话不受影响。
    /// </summary>
    public async Task<bool> LoadConversationAsync(string conversationId)
    {
        var snapshot = _store.LoadConversation(conversationId);
        if (snapshot is null) return false;
        if (!await WaitForConversationIdleAsync()) return false;
        ArchiveCurrentConversation();
        await ResetConversationStateAsync();
        await PersistSnapshotAsync("历史对话载入失败", snapshot);
        // 与启动恢复同一入口：回合、压缩卡、用量与 LastUserText 都由这一条链路投影。
        LoadPersisted();
        _changed?.Invoke();
        return true;
    }

    /// <summary>在途回合先取消再等它收尾；10 s 内没停下返回 false（不动当前对话）。</summary>
    private async Task<bool> WaitForConversationIdleAsync()
    {
        if (!Busy) return true;
        Cancel();
        for (var waited = 0; Busy && waited < 10_000; waited += 50)
            await Task.Delay(50).ConfigureAwait(true);
        return !Busy;
    }

    /// <summary>把当前对话写进归档（空对话跳过）；归档失败只记日志，不阻断新会话 / 载入。</summary>
    private void ArchiveCurrentConversation()
    {
        try
        {
            _store.ArchiveConversation(_turns.ToList(), _compactions.ToList(), _model?.Key);
        }
        catch (Exception ex)
        {
            _log?.Invoke("Coordinator 历史对话归档失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 清空会话内存（回合 / 压缩 / 用量 / 会话身份 / 行集合），对应一段全新的空对话。
    /// 代次先自增：与在途回合收尾时的落盘判定串起来，随后清空的是新对话的状态。
    /// </summary>
    private async Task ResetConversationStateAsync()
    {
        Interlocked.Increment(ref _conversationEpoch);
        _turns.Clear();
        _compactions.Clear();
        _turnAnchors.Clear();
        _agentSessionJson = null;
        _sentEnvironmentSnapshot = null;
        LastUserText = null;
        // 新对话要换上游会话身份；agent 身份保持不变。
        _headers.NewConversation();
        lock (_usageGate)
        {
            _sessionModels.Clear();
            _turnInput = _turnOutput = _turnApiMs = 0;
            _lastPromptTokens = 0;
            _turnCached = _turnCacheCreation = null;
            _turnCalls = 0;
            _turnCounted = false;
            _sessionInput = _sessionOutput = _sessionApiMs = 0;
            _sessionCached = _sessionCacheCreation = null;
            _sessionModelCalls = 0;
            _sessionTurns = 0;
            _turnUsage = null;
            _turnPersistUsage = null;
        }

        await _ui.InvokeAsync(() =>
        {
            _runtime.Rows.Clear();
            _runtime.ToolRows.Clear();
            _runtime.PlanEntries.Clear();
            _runtime.PlanSummary = "";
            _runtime.AssistantRow = null;
            _runtime.ThoughtRow = null;
            _runtime.UserRow = null;
            _runtime.TurnAssistantText = "";
            _runtime.TurnFinalText = "";
            _runtime.TurnAssistant.Clear();
            _runtime.RowWindowStart = 0;
            _runtime.RowWindowPinned = false;
            _runtime.Unread = 0;
            _runtime.DraftText = "";
            _runtime.PendingImages.Clear();
            _runtime.TurnUsage = null;
            _runtime.UsageText = "";
            _runtime.StatusPill = "Ready";
            _runtime.StatusText = Available ? "Coordinator · Global session" : "Coordinator · Model not configured";
            _runtime.StatusState = "ready";
        });
    }

    /// <summary>
    /// 串行写一份会话快照并等本次写入完成（避免与在途回合写盘交错）；epoch 自增让晚到的旧快照作废。
    /// </summary>
    private async Task PersistSnapshotAsync(string label, AgentSnapshot snapshot)
    {
        var epoch = Interlocked.Increment(ref _saveEpoch);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EnqueuePersist(label, () =>
        {
            lock (_saveGate)
            {
                if (epoch == Volatile.Read(ref _saveEpoch))
                    _store.SaveSession(snapshot.Turns, snapshot.Compactions,
                        snapshot.AgentSessionJson, snapshot.AgentSessionModel);
            }
            return Task.CompletedTask;
        }, done);
        await done.Task.ConfigureAwait(false);
    }

    // ───────────────────────────── 模型装配 ─────────────────────────────

    /// <summary>模型目录快照：注入替身优先，默认读真实来源。</summary>
    private IReadOnlyList<AgentModel> Models() => (_catalog ?? AgentModelCatalog.Load)();

    /// <summary>按选中的模型 Key / id / 显示名查找；未命中回落目录首项。</summary>
    private AgentModel? FindModel(string? key)
    {
        var models = Models();
        if (!string.IsNullOrWhiteSpace(key))
        {
            var hit = models.FirstOrDefault(m => m.Key == key)
                      ?? models.FirstOrDefault(m => string.Equals(m.ModelId, key, StringComparison.OrdinalIgnoreCase))
                      ?? models.FirstOrDefault(m => string.Equals(m.DisplayName, key, StringComparison.OrdinalIgnoreCase));
            if (hit is not null) return hit;
        }
        return models.FirstOrDefault();
    }

    /// <summary>发送前把 composer 附件转成请求的 data URI 列表与落盘引用；坏 base64 / 非图片媒体类型跳过并记日志。</summary>
    private (List<string>? Send, List<AgentTurnImage>? Stored) PrepareImages(
        IReadOnlyList<ImageAttachment>? images)
    {
        if (images is not { Count: > 0 }) return (null, null);
        var send = new List<string>(images.Count);
        var stored = new List<AgentTurnImage>(images.Count);
        foreach (var image in images)
        {
            if (string.IsNullOrWhiteSpace(image.Base64)) continue;
            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(image.Base64);
            }
            catch (FormatException)
            {
                _log?.Invoke("Coordinator 附图跳过：base64 无效 " + image.Label);
                continue;
            }
            if (bytes.Length == 0) continue;
            // 缩图后的字节统一是 JPEG（ImageSendPolicy 输出），媒体类型必须跟实际字节一致。
            var mime = image.Scaled ? "image/jpeg" : image.MimeType;
            if (!mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) continue;
            send.Add($"data:{mime};base64,{Convert.ToBase64String(bytes)}");
            stored.Add(_store.Images.Save(bytes, mime, image.PixelWidth, image.PixelHeight));
        }
        return (send.Count > 0 ? send : null, stored.Count > 0 ? stored : null);
    }

    /// <summary>本回合用户消息的附图回显：只留名称 / MIME / 字节数与缩略图，不常驻 base64。</summary>
    private static IReadOnlyList<ImageAttachment> EchoImages(IReadOnlyList<ImageAttachment>? images)
    {
        if (images is not { Count: > 0 }) return [];
        var echo = new List<ImageAttachment>(images.Count);
        foreach (var image in images) echo.Add(image.ForEcho());
        return echo;
    }

    /// <summary>历史回合的附图回显：路径指向侧车文件，缩略图后台解码。</summary>
    private IReadOnlyList<ImageAttachment> EchoTurnImages(IReadOnlyList<AgentTurnImage>? images)
    {
        if (images is not { Count: > 0 }) return [];
        var echo = new List<ImageAttachment>(images.Count);
        foreach (var image in images)
        {
            if (_store.Images.Resolve(image) is not { } path) continue;
            var attachment = new ImageAttachment(path, image.MimeType, "", image.Bytes)
            {
                PixelWidth = image.Width,
                PixelHeight = image.Height,
            };
            attachment.BeginLoadThumb();
            echo.Add(attachment);
        }
        return echo;
    }

    /// <summary>
    /// 实时环境快照（只进本轮用户消息，不进 system）与当前工作区目录：同一份工作区清单只取一次。
    /// 后台线程调用时异步封送到 UI 线程。
    /// </summary>
    private async Task<(string Snapshot, string? WorkingDirectory)> CaptureEnvironmentAsync()
    {
        IReadOnlyList<AgentWorkspaceInfo> workspaces;
        try
        {
            workspaces = _ui.CheckAccess()
                ? _toolHost.AgentListWorkspaces()
                : await _ui.InvokeAsync(_toolHost.AgentListWorkspaces).ConfigureAwait(true);
        }
        catch (Exception)
        {
            workspaces = [];
        }

        var builder = new StringBuilder();
        builder.AppendLine("工作区清单（label · path · 当前 · 运行中 · 会话数）：");
        foreach (var workspace in workspaces)
        {
            builder.AppendLine($"- {workspace.Label} · {workspace.Path}" +
                               (workspace.Active ? " · 当前" : "") +
                               (workspace.Busy ? " · 运行中" : "") +
                               $" · {workspace.SessionCount} 个会话");
        }
        if (!_tools.SearchAvailable)
            builder.AppendLine("- search: unavailable（未配置 agents.json 顶层 search.apiKey，web_search 不在工具清单里）。");
        var active = workspaces.FirstOrDefault(workspace => workspace.Active);
        return (builder.ToString(), active?.Path);
    }

    // ───────────────────────────── 行投影 ─────────────────────────────

    private static void AppendSegment(List<AgentSegment> segments, AgentSegmentKind kind, string text)
    {
        if (segments.Count > 0 && segments[^1].Kind == kind)
            segments[^1] = segments[^1] with { Text = segments[^1].Text + text };
        else
            segments.Add(new AgentSegment(kind, text));
    }

    private static void CompleteToolSegment(List<AgentSegment> segments, string callId, string name,
        string output, bool failed)
    {
        for (var i = segments.Count - 1; i >= 0; i--)
        {
            if (segments[i].Kind != AgentSegmentKind.Tool) continue;
            if (!string.Equals(segments[i].CallId, callId, StringComparison.Ordinal)) continue;
            segments[i] = segments[i] with { Text = output, Failed = failed };
            return;
        }
        segments.Add(new AgentSegment(AgentSegmentKind.Tool, output, name, callId, failed));
    }

    /// <summary>新回合开始：本回合用量清零，会话累计保留。</summary>
    private void ResetTurnUsage()
    {
        lock (_usageGate)
        {
            _turnInput = _turnOutput = _turnApiMs = 0;
            _lastPromptTokens = 0;
            _turnCached = _turnCacheCreation = null;
            _turnCalls = 0;
            _turnCounted = false;
            _turnUsage = null;
            _turnPersistUsage = null;
        }
    }

    /// <summary>
    /// 一次模型调用的 usage（一个用户回合里工具循环会连续调用）：成本口径累加到本回合与会话累计；
    /// 上下文口径取最后一次调用的 prompt。<c>input_tokens</c> 已含缓存读写。
    /// </summary>
    private void CaptureUsage(long prompt, long output, long? cached, long? creation, string? modelId, long apiMs)
    {
        var model = string.IsNullOrWhiteSpace(modelId) ? "Coordinator" : modelId!;

        lock (_usageGate)
        {
            _turnCalls++;
            // 上下文占用 = 最近一次调用的 prompt；成本累加留在下面几个字段。
            _lastPromptTokens = prompt;
            _turnInput += prompt;
            _turnOutput += output;
            _turnCached = Sum(_turnCached, cached);
            _turnCacheCreation = Sum(_turnCacheCreation, creation);
            _turnApiMs += apiMs;

            _sessionModelCalls++;
            _sessionInput += prompt;
            _sessionOutput += output;
            _sessionCached = Sum(_sessionCached, cached);
            _sessionCacheCreation = Sum(_sessionCacheCreation, creation);
            _sessionApiMs += apiMs;
            if (!_turnCounted)
            {
                _sessionTurns++;
                _turnCounted = true;
            }

            var modelUsage = _sessionModels.TryGetValue(model, out var existing)
                ? existing
                : _sessionModels[model] = new AgentModelUsage();
            modelUsage.Input += prompt;
            modelUsage.Output += output;
            modelUsage.Cached = Sum(modelUsage.Cached, cached);
            modelUsage.CacheCreation = Sum(modelUsage.CacheCreation, creation);
            modelUsage.ApiMs += apiMs;
            modelUsage.Calls++;

            _turnUsage = new ContextUsage(
                model,
                _turnInput,
                _turnOutput,
                _lastPromptTokens,
                _turnCached,
                null,
                SessionSnapshotLocked());
            var perTurnModel = new Dictionary<string, ContextModelUsage>(1, StringComparer.Ordinal)
            {
                [model] = new ContextModelUsage(
                    _turnInput, _turnOutput, _turnInput + _turnOutput, _turnCached, _turnCacheCreation,
                    null, _turnCalls, _turnApiMs > 0 ? ClampMs(_turnApiMs) : null),
            };
            _turnPersistUsage = new ContextUsage(
                model, _turnInput, _turnOutput, _lastPromptTokens, _turnCached, null,
                new ContextSessionUsage(_turnInput, _turnOutput, _turnInput + _turnOutput, _turnCached, _turnCacheCreation,
                    null, _turnCalls, _turnApiMs > 0 ? ClampMs(_turnApiMs) : null, 1, perTurnModel));
        }
        PublishTurnUsage();
    }

    private void PublishTurnUsage()
    {
        ContextUsage? usage;
        lock (_usageGate) usage = _turnUsage;
        _ = _ui.InvokeAsync(() =>
        {
            _runtime.TurnUsage = usage;
            _changed?.Invoke();
        });
    }

    /// <summary>
    /// 取证：按生产 <see cref="CaptureUsage"/> 路径喂一个「工具循环」（N 次调用，每次同一 prompt），
    /// 让输入栏环 / hover 面板拿到与本回合真实多次请求同源的用量。只给探针用。
    /// </summary>
    internal void ProbeFeedToolLoop(int calls, long prompt, long output)
    {
        ResetTurnUsage();
        for (var i = 0; i < calls; i++)
        {
            CaptureUsage(prompt, output, null, null, "Probe", 0);
        }
    }

    /// <summary>取证读数：本回合调用次数 / 累计输入（成本）/ 最近一次 prompt（上下文）/ 环的分子。</summary>
    internal (int Calls, long Input, long LastPrompt, long? Context) ProbeUsageSnapshot
    {
        get
        {
            lock (_usageGate)
                return (_turnCalls, _turnInput, _lastPromptTokens, _turnUsage?.TotalTokens);
        }
    }

    private ContextSessionUsage SessionSnapshotLocked()
    {
        Dictionary<string, ContextModelUsage>? models = null;
        if (_sessionModels.Count > 0)
        {
            models = new Dictionary<string, ContextModelUsage>(_sessionModels.Count, StringComparer.Ordinal);
            foreach (var (name, usage) in _sessionModels)
            {
                models[name] = new ContextModelUsage(
                    usage.Input, usage.Output, usage.Input + usage.Output, usage.Cached, usage.CacheCreation,
                    null, usage.Calls, usage.ApiMs > 0 ? ClampMs(usage.ApiMs) : null);
            }
        }
        return new ContextSessionUsage(
            _sessionInput, _sessionOutput, _sessionInput + _sessionOutput, _sessionCached, _sessionCacheCreation,
            null, _sessionModelCalls, _sessionApiMs > 0 ? ClampMs(_sessionApiMs) : null,
            _sessionTurns, models);
    }

    private static int ClampMs(long value) => value > int.MaxValue ? int.MaxValue : (int)value;

    /// <summary>未上报保持 null；任一次上报（含 0）后按真实值累加。</summary>
    private static long? Sum(long? sum, long? value) => value is null ? sum : (sum ?? 0) + value;

    /// <summary>按模型累计（Agent 会话目前单模型；模型切换后按名分桶，与会话累计同源）。</summary>
    private sealed class AgentModelUsage
    {
        public long Input { get; set; }
        public long Output { get; set; }
        public long? Cached { get; set; }
        public long? CacheCreation { get; set; }
        public long ApiMs { get; set; }
        public int Calls { get; set; }
    }

    /// <summary>工具行：宿主上报的调用输入是原样 JSON（能力通道的 arguments），只做展示截断。</summary>
    private void AddToolRow(string callId, string name, JsonObject? arguments)
    {
        var row = new ToolRow(callId, name, "other", name)
        {
            Status = "in_progress",
        };
        if (arguments is { Count: > 0 })
        {
            row.Sections.Add(new ToolSection("输入", "input",
                Cap(arguments.ToDisplayJson(), SessionRuntime.MaxToolBodyChars)));
        }
        _runtime.ToolRows[callId] = row;
        _runtime.Rows.Add(row);
    }

    private void CompleteToolRow(string callId, string output, bool failed, string? diff)
    {
        if (!_runtime.ToolRows.TryGetValue(callId, out var row)) return;
        row.Status = failed ? "failed" : "completed";
        if (!string.IsNullOrWhiteSpace(diff))
        {
            var body = Cap(diff, SessionRuntime.MaxToolBodyChars);
            if (row.DiffSection is { } existing)
            {
                existing.UpdateBody(body);
            }
            else
            {
                row.DiffSection = new ToolSection("Changes", "diff", body);
                row.Sections.Add(row.DiffSection);
            }
        }
        row.BindOutputBody(output);
    }

    private async Task AppendSystemAsync(string text) =>
        await _ui.InvokeAsync(() => _runtime.Rows.Add(new SystemRow(text)));

    // ───────────────────────────── 持久化 ─────────────────────────────

    /// <summary>启动恢复：把历史回合、压缩卡与模型上下文还原（按预算裁剪）。</summary>
    private void LoadPersisted()
    {
        var snapshot = _store.LoadSnapshot();
        _agentSessionJson = snapshot.AgentSessionJson;
        if (!string.IsNullOrWhiteSpace(_agentSessionJson))
            _log?.Invoke($"Coordinator 会话已恢复：{snapshot.Turns.Count} 个回合，后续回合由宿主续接会话 {_agentSessionJson}");
        _compactions.AddRange(snapshot.Compactions.OrderBy(c => c.ToAt).ThenBy(c => c.At));
        var turns = AgentStore.TrimTurns(snapshot.Turns);
        var compactionIndex = 0;
        for (var t = 0; t < turns.Count; t++)
        {
            var turn = turns[t];
            // 摘要边界在被压缩段的最后一回合之后：卡落在第一个晚于它的保留回合之前，
            // 与 live 的插入口径一致（用 < 而不是 <=，否则刷新后卡会提前一个回合）。
            while (compactionIndex < _compactions.Count && _compactions[compactionIndex].ToAt < turn.At)
                AddCompactionRow(_compactions[compactionIndex++]);
            if (turn.Usage is { } storedUsage)
            {
                // 会话累计始终按成本口径累加；旧格式（Total 是累加和）不影响这里。
                AccumulatePersistedUsage(storedUsage);
                _turnPersistUsage = storedUsage;
            }
            var turnStart = _runtime.Rows.Count;
            if (turn.Prompt.Length > 0 || turn.Images is { Count: > 0 })
            {
                // 自动继续轮恢复成系统摘要：重启后也不得伪装成用户消息。
                _runtime.Rows.Add(turn.Auto
                    ? new SystemRow(Cap(turn.Prompt, 400))
                    : new UserRow(turn.Prompt, EchoTurnImages(turn.Images)));
                if (!turn.Auto && turn.Prompt.Length > 0) LastUserText = turn.Prompt;
            }
            if (turn.Segments is { Count: > 0 } segments)
            {
                // 按落盘顺序回放思考 / 正文 / 工具，思考与交错顺序都保留。
                var index = 0;
                foreach (var segment in segments)
                {
                    switch (segment.Kind)
                    {
                        case AgentSegmentKind.Thought:
                            if (string.IsNullOrWhiteSpace(segment.Text)) break;
                            var thought = new ThoughtRow(segment.Text);
                            thought.MarkDone();
                            _runtime.Rows.Add(thought);
                            break;
                        case AgentSegmentKind.Assistant:
                            if (segment.Text.Length == 0) break;
                            _runtime.Rows.Add(new AssistantRow(segment.Text));
                            break;
                        case AgentSegmentKind.Tool:
                            var tool = new ToolRow($"agent:{t}:{index++}", segment.Name ?? "tool", "other",
                                segment.Name ?? "tool")
                            {
                                Status = segment.Failed ? "failed" : "completed",
                            };
                            tool.BindOutputBody(segment.Text);
                            _runtime.Rows.Add(tool);
                            break;
                    }
                }
            }
            else
            {
                // 旧 schema（没有 segments）：按 [user][tools][reply] 尽力恢复。
                var index = 0;
                foreach (var tool in turn.Tools)
                {
                    var row = new ToolRow($"agent:{t}:{index++}", tool.Name, "other", tool.Name)
                    {
                        Status = "completed",
                    };
                    row.BindOutputBody(tool.Output);
                    _runtime.Rows.Add(row);
                }
                if (turn.Reply.Length > 0)
                    _runtime.Rows.Add(new AssistantRow(turn.Reply));
            }
            // 压缩卡插入按首行对象定位：恢复后与 live 用同一套锚点规则。
            if (_runtime.Rows.Count > turnStart) _turnAnchors[turn.At] = _runtime.Rows[turnStart];
            _turns.Add(turn);
        }
        while (compactionIndex < _compactions.Count)
            AddCompactionRow(_compactions[compactionIndex++]);
        _compactLog.Write($"restore turns={turns.Count} compactions={_compactions.Count}" +
                          (_compactions.Count > 0 ? $" lastTo={_compactions[^1].ToAt:O}" : " lastTo=-"));
        _runtime.StatusPill = "Ready";
        _runtime.StatusText = _configured ? "Coordinator · Global session" : "Coordinator · Model not configured";
        _runtime.StatusState = "ready";

        // 恢复后输入栏环 / hover 面板显示最后一回合 + 保留回合的会话累计。
        ContextUsage? restored;
        lock (_usageGate)
        {
            _turnUsage = _turnPersistUsage is { } last
                ? IsLegacyUsage(last)
                    // 旧格式的最后一次 prompt 不可还原：按「上下文未知」恢复，环不拿成本累加和冒充。
                    ? last with { InputTokens = null, TotalTokens = null, Session = SessionSnapshotLocked() }
                    : last with { Session = SessionSnapshotLocked() }
                : null;
            restored = _turnUsage;
        }
        _runtime.TurnUsage = restored;
    }

    /// <summary>
    /// 本次修复前的落盘把成本累加和写进 <c>TotalTokens</c>。新口径下 Total 是最后一次 prompt，
    /// 恒 ≤ 本回合累计输入；出现 <c>Total &gt; Input</c> 即旧格式（多出的部分是输出）。
    /// </summary>
    private static bool IsLegacyUsage(ContextUsage usage) =>
        usage.InputTokens is { } input && usage.TotalTokens is { } total && total > input;

    /// <summary>压缩卡：复用 <see cref="CompactionRow"/>，与逐回合投影顺序一致地插入摘要边界。</summary>
    private void AddCompactionRow(AgentCompaction compaction) =>
        _runtime.Rows.Add(new CompactionRow(
            compaction.TokensBefore, compaction.TokensAfter, compaction.ElapsedMs,
            pending: false, summary: compaction.Summary));

    /// <summary>
    /// 压缩卡插入点：第一个晚于 <paramref name="compactedThrough"/> 的保留回合的首行之前。
    /// 按行对象定位，压缩卡插入与行预算裁头都不会让这个位置漂移；没有更晚的保留回合时追加到末尾。
    /// </summary>
    private int ResolveCompactionInsertIndex(DateTimeOffset compactedThrough)
    {
        var keepFrom = _turns.Select(turn => (DateTimeOffset?)turn.At)
            .FirstOrDefault(at => at > compactedThrough);
        if (keepFrom is null) return _runtime.Rows.Count;
        if (_turnAnchors.TryGetValue(keepFrom.Value, out var anchor))
        {
            var index = _runtime.Rows.IndexOf(anchor);
            if (index >= 0) return index;
        }
        return 0;
    }

    /// <summary>恢复落盘回合的用量：逐回合累加到会话累计（旧版本没有 usage 字段的回合跳过）。</summary>
    private void AccumulatePersistedUsage(ContextUsage usage)
    {
        var input = usage.InputTokens ?? usage.TotalTokens ?? 0;
        var output = usage.OutputTokens ?? 0;
        var cached = usage.CachedReadTokens;
        var creation = usage.Session?.CacheCreationTokens;
        var calls = usage.Session?.ModelCalls ?? 1;
        var apiMs = usage.Session?.ApiDurationMs ?? 0;
        var model = string.IsNullOrWhiteSpace(usage.ModelId) ? "Coordinator" : usage.ModelId!;
        lock (_usageGate)
        {
            _sessionInput += input;
            _sessionOutput += output;
            _sessionCached = Sum(_sessionCached, cached);
            _sessionCacheCreation = Sum(_sessionCacheCreation, creation);
            _sessionModelCalls += calls;
            _sessionApiMs += apiMs;
            _sessionTurns++;
            if (!_sessionModels.TryGetValue(model, out var bucket))
                _sessionModels[model] = bucket = new AgentModelUsage();
            bucket.Input += input;
            bucket.Output += output;
            bucket.Cached = Sum(bucket.Cached, cached);
            bucket.CacheCreation = Sum(bucket.CacheCreation, creation);
            bucket.ApiMs += apiMs;
            bucket.Calls += calls;
        }
    }

    private void RecordTurn(string prompt, string reply, List<AgentStoredTool> tools, bool auto,
        ContextUsage? usage = null, IReadOnlyList<AgentSegment>? segments = null, int conversation = 0,
        TranscriptRow? anchor = null, IReadOnlyList<AgentTurnImage>? images = null,
        IReadOnlyList<CompactionNotice>? compactions = null)
    {
        var at = DateTimeOffset.UtcNow;
        if (compactions is { Count: > 0 })
        {
            var toAt = _turns.Count > 0 ? _turns[^1].At : at;
            var fromAt = _turns.Count > 0 ? _turns[0].At : toAt;
            foreach (var notice in compactions)
            {
                var created = new AgentCompaction(DateTimeOffset.UtcNow, notice.Summary ?? "", fromAt,
                    toAt, notice.TokensBefore, notice.TokensAfter, _model?.DisplayName, 0);
                _compactions.Add(created);
                if (_compactions.Count > 10) _compactions.RemoveRange(0, _compactions.Count - 10);
                var card = new CompactionRow(created.TokensBefore, created.TokensAfter, created.ElapsedMs,
                    pending: false, summary: created.Summary);
                // 回合内压缩发生在当前回合进行中：卡落在本回合首行之前，回放按同一口径插到同一位置。
                var index = anchor is not null ? _runtime.Rows.IndexOf(anchor) : -1;
                if (index >= 0) _runtime.Rows.Insert(index, card);
                else _runtime.Rows.Add(card);
            }
        }
        _turns.Add(new AgentTurn(
            Cap(prompt, SessionRuntime.MaxRowChars),
            Cap(reply, SessionRuntime.MaxRowChars),
            tools, at, auto, usage,
            segments is { Count: > 0 } ? segments.ToList() : null,
            images is { Count: > 0 } ? images.ToList() : null));
        if (anchor is not null) _turnAnchors[at] = anchor;
        var trimmed = AgentStore.TrimTurns(_turns);
        _turns.Clear();
        _turns.AddRange(trimmed);
        // 已裁掉回合的首行锚点不再需要：只有压缩卡插入会按保留回合查找。
        if (_turnAnchors.Count > trimmed.Count)
        {
            var live = new HashSet<DateTimeOffset>(trimmed.Select(turn => turn.At));
            foreach (var key in _turnAnchors.Keys.Where(key => !live.Contains(key)).ToList())
                _turnAnchors.Remove(key);
        }

        var snapshot = _turns.ToList();
        var compactionsSnapshot = _compactions.ToList();
        var agentSessionJson = _agentSessionJson;
        var modelKey = _modelKey;
        var epoch = Interlocked.Increment(ref _saveEpoch);
        EnqueuePersist("历史写盘失败", async () =>
        {
            lock (_saveGate)
            {
                // 只落最新一代快照：连续回合的旧快照晚到时不覆盖新回合。
                if (epoch != Volatile.Read(ref _saveEpoch)) return;
                if (conversation != Volatile.Read(ref _conversationEpoch)) return;
                _store.SaveSession(snapshot, compactionsSnapshot, agentSessionJson, modelKey);
            }
        });
    }

    // ───────────────────────────── 上下文压缩 ─────────────────────────────

    /// <summary>手动 /compact：命令面入口，回合进行中拒绝；压缩由宿主在原会话上就地完成。</summary>
    public Task<AgentOutcome> CompactContextAsync(CancellationToken ct) =>
        Busy
            ? Task.FromResult(AgentOutcome.Fail("SESSION_BUSY", "回合进行中：等本轮结束再压缩上下文"))
            : CompactAsync(ct);

    private async Task<AgentOutcome> CompactAsync(CancellationToken ct)
    {
        var conversation = Volatile.Read(ref _conversationEpoch);
        if (Interlocked.CompareExchange(ref _compacting, 1, 0) != 0)
            return AgentOutcome.Fail("COMPACTION_IN_PROGRESS", "已有压缩在进行中");
        try
        {
            var model = _model;
            if (model is null)
            {
                _compactLog.Write("fail stage=model-missing");
                return AgentOutcome.Fail("MODEL_UNAVAILABLE", "Coordinator 模型不可用");
            }
            if (_turns.Count == 0 || string.IsNullOrWhiteSpace(_agentSessionJson))
            {
                _compactLog.Write("fail stage=no-turns");
                return AgentOutcome.Fail("COMPACT_NO_TURNS", "没有可压缩的回合");
            }
            var fromAt = _turns[0].At;
            var toAt = _turns[^1].At;
            var request = new AgentWire.CompactRequest(
                Id: Guid.NewGuid().ToString("N"),
                SessionId: _agentSessionJson,
                ModelId: model.ModelId,
                Effort: AgentReasoningPresets.NormalizeId(_runtime.EffortId),
                System: null,
                Instructions: null,
                Model: ToEndpoint(model));
            var payload = JsonSerializer.SerializeToNode(request, AgentJsonContext.Default.CompactRequest) as JsonObject
                          ?? new JsonObject();
            _compactLog.Write($"start turns={_turns.Count}");

            var gotCompaction = false;
            string? summary = null;
            long tokensBefore = 0;
            long tokensAfter = 0;
            string? failure = null;
            var failureCode = "COMPACTION_FAILED";
            await foreach (var frame in TurnTransport("compact", payload, ct).ConfigureAwait(false))
            {
                switch ((string?)frame["type"])
                {
                    case "compaction":
                        summary = (string?)frame["summary"] ?? "";
                        tokensBefore = FrameLong(frame, "tokens_before");
                        tokensAfter = FrameLong(frame, "tokens_after");
                        gotCompaction = true;
                        break;
                    case "error":
                        failureCode = (string?)frame["code"] ?? "COMPACTION_FAILED";
                        failure = (string?)frame["message"] ?? "压缩失败";
                        break;
                    case "status":
                        if ((string?)frame["kind"] == "compacted" &&
                            (string?)frame["message"] is { Length: > 0 } status && status != "ok")
                            _log?.Invoke("Coordinator 上下文压缩：" + status);
                        break;
                }
            }
            if (!gotCompaction)
            {
                _compactLog.Write($"fail stage=host code={failureCode} {failure}");
                if (failureCode == "NO_SESSION")
                    return AgentOutcome.Fail("COMPACT_NO_TURNS", "没有可压缩的会话回合");
                if (failureCode == "COMPACTION_CANCELLED")
                    return AgentOutcome.Fail("COMPACTION_CANCELLED", failure ?? "压缩已取消");
                return AgentOutcome.Fail("COMPACTION_FAILED", failure ?? "子进程没有返回压缩结果");
            }
            if (conversation != Volatile.Read(ref _conversationEpoch))
            {
                _compactLog.Write("fail stage=stale");
                return AgentOutcome.Fail("STALE_CONVERSATION", "对话已切换：丢弃在途压缩");
            }

            var created = new AgentCompaction(DateTimeOffset.UtcNow, summary ?? "", fromAt, toAt,
                tokensBefore, tokensAfter, model.DisplayName, 0);
            var cardIndex = 0;
            await _ui.InvokeAsync(() =>
            {
                _compactions.Add(created);
                if (_compactions.Count > 10) _compactions.RemoveRange(0, _compactions.Count - 10);
                cardIndex = ResolveCompactionInsertIndex(created.ToAt);
                _runtime.Rows.Insert(cardIndex, new CompactionRow(
                    created.TokensBefore, created.TokensAfter, created.ElapsedMs,
                    pending: false, summary: created.Summary));
                _runtime.StatusText = Available ? "Coordinator · " + ModelName : "Coordinator · Model not configured";
                _changed?.Invoke();
            }).ConfigureAwait(false);

            await PersistSnapshotAsync().ConfigureAwait(false);
            _compactLog.Write($"done before={tokensBefore} after={tokensAfter} turns={_turns.Count} " +
                              $"cardIdx={cardIndex} compactions={_compactions.Count}");
            _log?.Invoke($"Coordinator 上下文已压缩：{tokensBefore} → {tokensAfter} tokens");
            return AgentOutcome.Ok(new JsonObject
            {
                ["summary"] = summary,
                ["tokensBefore"] = tokensBefore,
                ["tokensAfter"] = tokensAfter,
                ["turns"] = _turns.Count,
                ["elapsedMs"] = 0,
            });
        }
        catch (OperationCanceledException)
        {
            _compactLog.Write("fail stage=cancelled");
            return AgentOutcome.Fail("COMPACTION_CANCELLED", "压缩已取消");
        }
        catch (Exception ex)
        {
            _compactLog.Write($"fail stage=transport {ex.GetType().Name}: {ex.Message}");
            _log?.Invoke("Coordinator 上下文压缩失败：" + ex.Message);
            return AgentOutcome.Fail("COMPACTION_FAILED", ex.Message);
        }
        finally
        {
            Volatile.Write(ref _compacting, 0);
        }
    }

    /// <summary>压缩完成后的落盘：只写回合 / 摘要 / 会话句柄，不追加回合。</summary>
    private async Task PersistSnapshotAsync()
    {
        // 回合 / 摘要集合只允许 UI 线程读写：快照必须在 UI 线程取，写盘再交给后台。
        var captured = await _ui.InvokeAsync(() => (
            Turns: _turns.ToList(),
            Compactions: _compactions.ToList(),
            AgentSessionJson: _agentSessionJson,
            ModelKey: _modelKey,
            Conversation: Volatile.Read(ref _conversationEpoch))).ConfigureAwait(false);
        var epoch = Interlocked.Increment(ref _saveEpoch);
        EnqueuePersist("压缩落盘失败", async () =>
        {
            var agentSessionJson = captured.AgentSessionJson;
            lock (_saveGate)
            {
                if (epoch != Volatile.Read(ref _saveEpoch)) return;
                if (captured.Conversation != Volatile.Read(ref _conversationEpoch)) return;
                try
                {
                    _store.SaveSession(captured.Turns, captured.Compactions, agentSessionJson, captured.ModelKey);
                    _compactLog.Write($"persist ok compactions={captured.Compactions.Count}");
                }
                catch (Exception ex)
                {
                    _compactLog.Write($"persist fail compactions={captured.Compactions.Count} " +
                                      $"{ex.GetType().Name}: {ex.Message}");
                    throw;
                }
            }
        });
    }

    // ───────────────────────────── 串行写队列 ─────────────────────────────

    /// <summary>写盘任务入队（单消费者 FIFO）：回合 / 压缩 / 新会话落盘互不交错。</summary>
    private void EnqueuePersist(string label, Func<Task> run, TaskCompletionSource? done = null)
    {
        lock (_persistQueueGate)
        {
            _persistQueue.Enqueue((label, async () =>
            {
                try { await run().ConfigureAwait(false); }
                finally { done?.TrySetResult(); }
            }));
            if (_persistPumpRunning) return;
            _persistPumpRunning = true;
        }
        _ = Task.Run(PumpPersistQueueAsync);
    }

    private async Task PumpPersistQueueAsync()
    {
        while (true)
        {
            (string Label, Func<Task> Run) item;
            lock (_persistQueueGate)
            {
                if (_persistQueue.Count == 0)
                {
                    _persistPumpRunning = false;
                    return;
                }
                item = _persistQueue.Dequeue();
            }
            try
            {
                await item.Run().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await ReportPersistFailureAsync(item.Label, ex).ConfigureAwait(false);
            }
        }
    }

    /// <summary>写盘失败可见：记录状态、UI 错误行与事件；队列继续处理后续写入。</summary>
    private async Task ReportPersistFailureAsync(string label, Exception ex)
    {
        var message = label + "：" + ex.Message;
        LastPersistError = message;
        try
        {
            await _ui.InvokeAsync(() =>
            {
                _runtime.Rows.Add(new ErrorRow(message));
                _changed?.Invoke();
            }).ConfigureAwait(false);
        }
        catch (Exception) { /* UI 已关闭 */ }
        var handlers = PersistFailed;
        if (handlers is not null)
        {
            try { handlers(message); }
            catch (Exception) { /* 订阅方失败不影响队列 */ }
        }
        else
        {
            _log?.Invoke("Coordinator " + message);
        }
    }

    private static string Cap(string text, int max) => text.Length <= max ? text : text[..max];
}
