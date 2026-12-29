using System;
using System.Collections.Generic;
using System.Diagnostics;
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
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Compaction;
using Microsoft.Extensions.AI;

#pragma warning disable MAAI001 // MAF 1.29.0 上下文压缩仍标记 Experimental；AOT 与探针由发布链路验证。

namespace Coax.Desktop.Services.Superagent;

/// <summary>
/// Super agent 的会话运行时（设计文档 §4.1）：一个 MAF <see cref="ChatClientAgent"/>、
/// 自己的对话历史与行投影。B1 的窗口级 Chat 表面直接渲染 <see cref="Runtime"/> 的行集合。
/// </summary>
public sealed partial class SuperagentSession
{
    private readonly SessionRuntime _runtime;
    private readonly IUiDispatcher _ui;
    private readonly ISuperagentToolHost _toolHost;
    private readonly SuperagentTools _tools;
    private readonly SuperagentStore _store;
    private readonly Action? _changed;
    private readonly Action<string>? _log;
    private readonly Action? _onUserMessage;
    private readonly Func<IReadOnlyList<SuperagentModel>>? _catalog;
    private readonly Func<SuperagentModel, SuperagentConversationContext, IChatClient>? _clientFactory;
    private readonly Action? _streamed;
    /// <summary>请求会话身份：对标 Grok Build 的 x-grok-session-id / agent-id，跨重启稳定。</summary>
    private readonly SuperagentConversationContext _headers;

    private readonly List<SuperagentTurn> _turns = [];
    private readonly List<SuperagentCompaction> _compactions = [];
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

    private AIAgent? _agent;
    private ChatClientAgentSession? _agentSession;
    private string? _agentSessionJson;
    /// <summary>
    /// 会话历史由 <see cref="ChatClientAgentSession"/> 持有：首轮 / 压缩后 / 换模型时用完整重放播种一次，
    /// 之后每轮只送新消息。重复送整段历史会让 system 与正文每轮多一份，缓存前缀从第 0 个 token 失效。
    /// </summary>
    private bool _sessionNeedsSeed = true;
    /// <summary>已经送进模型的环境快照；未变化时不再重复发送，避免每轮多出几十个未命中 token。</summary>
    private string? _sentEnvironmentSnapshot;
    private SuperagentModel? _model;
    private string? _modelKey;
    private bool _missingCredentials;
    private bool _configured;
    /// <summary>独立进程二进制缺失：Super agent 必须走进程外，缺失时不可发送并给出明确原因。</summary>
    private bool _hostMissing;
    private string? _hostError;
    private CancellationTokenSource? _cts;
    /// <summary>0 = 空闲，1 = 压缩中：Interlocked 抢占，跨 UI / 后台线程只允许一个压缩。</summary>
    private int _compacting;
    private int _compactionFailures;
    private DateTimeOffset _compactionCooldownUntil;
    private int _compactionCooldownTurn;
    /// <summary>压缩落盘日志：运行日志只存在内存里，重启后无法回答「为什么没触发 / 为什么没出卡」。</summary>
    private readonly SuperagentCompactionLog _compactLog = new();

    // ── 上下文用量（输入栏环 / hover 面板）──
    // MAF 把 Anthropic 的 usage 折成 UsageContent 随 update 回来。本回合有工具循环时会有多次调用：
    // 成本口径（输入 / 输出 / Cache）按调用累加，对应 ACP 的 usage 子对象；
    // 上下文口径只取「最近一次调用的 prompt」（_lastPromptTokens），写进 ContextUsage.TotalTokens，
    // 对应 ACP 的 _meta.totalTokens。两者不能相加混用，否则环随工具调用次数线性膨胀。
    private readonly object _usageGate = new();
    private readonly Dictionary<string, SuperagentModelUsage> _sessionModels = new(StringComparer.Ordinal);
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

    public SuperagentSession(SessionRuntime runtime, IUiDispatcher ui, ISuperagentToolHost toolHost,
        SuperagentTools tools, SuperagentStore store, Action? changed = null, Action<string>? log = null,
        Action? onUserMessage = null, Func<IReadOnlyList<SuperagentModel>>? catalog = null,
        Func<SuperagentModel, SuperagentConversationContext, IChatClient>? clientFactory = null, Action? streamed = null)
    {
        _runtime = runtime;
        _ui = ui;
        _toolHost = toolHost;
        _tools = tools;
        _store = store;
        _changed = changed;
        _log = log;
        // 会话身份在启动恢复前读盘：恢复同一段对话时上游 session 也保持不变。
        _headers = new SuperagentConversationContext(_store.Root, _log);
        // 用户亲自发消息（非自动继续轮）由会话在开回合时回调：自动继续链清零（§3.6）。
        _onUserMessage = onUserMessage;
        // 模型目录只用于装配与「能否发送」判定；单测注入空目录即可走「模型未配置」分支。
        _catalog = catalog;
        // 单测注入替身客户端（阻塞到取消），覆盖发送 / 停止键取消，不触网。
        _clientFactory = clientFactory;
        // 每个可见分片落行后通知宿主：视图据此走与普通会话相同的「跟随到底」节流。
        _streamed = streamed;
        RefreshModel();
        LoadPersisted();
    }

    public SessionRuntime Runtime => _runtime;

    /// <summary>探针：已完成回合数（压缩触发门槛是 3）。</summary>
    internal int TurnCountForProbe => _turns.Count;

    /// <summary>模型与凭据齐备、且独立进程可定位；否则输入禁用但仍保留会话。</summary>
    public bool Available => _configured;

    /// <summary>独立进程可定位：显式注入客户端（探针 / 单测）或 <c>Coax.SuperAgent.exe</c> 存在。</summary>
    private bool HostReady => _clientFactory is not null || SuperagentHostProcess.Available;

    private const string MissingHostText =
        "Super agent 必须通过独立进程运行：未找到 Coax.SuperAgent.exe（应用目录 / 开发产物 / COAX_SUPERAGENT_EXE）";

    /// <summary>独立进程缺失（与「模型未配置」分开显示，便于定位是构建产物问题）。</summary>
    public bool HostMissing => _hostMissing;

    /// <summary>独立进程缺失的可读原因；其余情况为 null。</summary>
    public string? HostError => _hostError;

    /// <summary>
    /// 最近一条真实用户消息（自动继续轮不算）：<c>create_session</c> 的 task 不得原样复制它
    /// （命令面 §1 的 TASK_COPY_REJECTED 护栏）。启动恢复时取最后一条用户回合。
    /// </summary>
    public string? LastUserText { get; private set; }

    /// <summary>
    /// 重新读取 <c>superagent.model</c> 与模型目录，只更新「能否发送」与显示名；
    /// 已装配的 agent 在下一轮由 <see cref="EnsureAgent"/> 按新的 Key 重建（选择下一轮生效）。
    /// </summary>
    public void RefreshModel()
    {
        var settings = SuperagentPolicy.Read();
        var model = FindModel(settings.ModelKey);
        var credentials = model is not null && model.HasCredentials;
        _missingCredentials = !credentials;
        _hostMissing = credentials && !HostReady;
        _hostError = _hostMissing ? MissingHostText : null;
        _configured = credentials && !_hostMissing;
        _model = model;
        _modelKey = null;
        _agent = null;
        // agent session 状态按模型 / provider 序列化：换模型后不得把旧状态交给新 agent。
        // 换模型后清空会话历史，下一轮用 BuildMessages 重新播种。
        _agentSession = null;
        _agentSessionJson = null;
        _sessionNeedsSeed = true;
        _sentEnvironmentSnapshot = null;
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
    /// 用户发送一条消息：真实用户回合（落 UserRow），流式投影为助手 / 工具 / 系统行。
    /// 返回是否真正开了一个回合（忙碌早退 / 模型不可用返回 false，自动继续轮据此回退额度）。
    /// </summary>
    public async Task<bool> SendAsync(string prompt, IReadOnlyList<ImageAttachment>? images = null,
        bool autoContinue = false)
    {
        // 斜杠命令归本机执行（ACP 里由 agent 自己解析命令文本，Super 的 agent 就是本会话）：
        // 不落用户行、不发模型。面板关闭后手敲命令再回车也走这里，原文不会进入 prompt。
        if (!autoContinue && images is not { Count: > 0 } && SuperagentCommands.Match(prompt) is { } command)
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
        // 口径：按下发送即清零——模型未配置 / 装配失败也清零（用户确实发起了这一轮）。
        if (!autoContinue)
        {
            _onUserMessage?.Invoke();
            // 复制护栏只认真实用户消息：自动继续轮不改写最近用户文本。
            LastUserText = prompt;
        }

        var reply = new StringBuilder();
        var toolCalls = new List<SuperagentStoredTool>();
        var toolNames = new Dictionary<string, string>(StringComparer.Ordinal);
        AssistantRow? assistant = null;
        ThoughtRow? thought = null;
        string? failure = null;
        TranscriptRow? turnAnchor = null;
        var requestSent = false;
        var seededThisTurn = false;
        List<SuperagentSendImage>? sendImages = null;
        List<SuperagentTurnImage>? storedImages = null;

        // 按真实到达顺序记录思考 / 正文 / 工具段：刷新后按同一顺序回放，思考不丢。
        var segments = new List<SuperagentSegment>();
        var toolSegments = new Dictionary<string, int>(StringComparer.Ordinal);
        void AppendSegment(SuperagentSegmentKind kind, string chunk)
        {
            if (string.IsNullOrEmpty(chunk)) return;
            if (segments.Count > 0 && segments[^1].Kind == kind)
            {
                var last = segments[^1];
                segments[^1] = last with { Text = Cap(last.Text + chunk, SessionRuntime.MaxRowChars) };
                return;
            }
            segments.Add(new SuperagentSegment(kind, Cap(chunk, SessionRuntime.MaxRowChars)));
        }

        // 思考 / 正文 / 工具按模型返回顺序逐段成行：正文遇到工具调用即收口，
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
            if (!EnsureAgent())
            {
                await AppendSystemAsync(_hostMissing
                    ? MissingHostText + "。用 build.ps1 编出独立进程后重试。"
                    : _missingCredentials
                        ? "Super agent 模型未配置或缺少凭据：在 agents.json 的 superagent.model 选择可用模型。"
                        : "Super agent 模型不可用：模型目录为空。");
                modelUnavailable = true;
                return false;
            }
            if (!await EnsureAgentSessionAsync())
            {
                await AppendSystemAsync("Super agent 会话状态初始化失败，请查看 Inspector 日志。");
                modelUnavailable = true;
                return false;
            }

            // 图片在会话就绪后才落侧车：模型没配置 / 会话初始化失败不产生孤儿文件。
            (sendImages, storedImages) = PrepareImages(attachments);

            cts = new CancellationTokenSource();
            lock (_ctsGate) _cts = cts;
            var ct = cts.Token;
            _tools.BeginTurn(autoContinue);
            ResetTurnUsage();
            await _ui.InvokeAsync(() =>
            {
                // 回合槽已在入口用 TryBeginTurn 原子占用；这里只同步 UI 状态，不再写 Busy。
                _runtime.StatusPill = "Running";
                _runtime.StatusText = "Super agent · " + ModelName;
                _runtime.StatusState = "running";
                // 不清空 TurnUsage：上一回合的用量要一直显示到本回合首个 usage 上报。
                // 普通 ACP 会话同样保留上一回合用量；发一次消息就让输入栏环 / hover 面板归零是回归。
            });
            _changed?.Invoke();
            started = true;

            try
            {
                // 自动继续产生的 Super 消息折叠成一条摘要；历史仍按真实用户消息进入模型上下文。
                await _ui.InvokeAsync(() =>
                {
                    var row = autoContinue
                        ? (TranscriptRow)new SystemRow("自动处理：收到派发会话的结果回报，正在跟进…")
                        : new UserRow(prompt, EchoImages(attachments));
                    turnAnchor = row;
                    _runtime.Rows.Add(row);
                });

                var replay = await BuildMessagesAsync(prompt, sendImages).ConfigureAwait(true);
                if (await ShouldCompactBeforeSendAsync(replay))
                {
                    await _ui.InvokeAsync(() => _runtime.StatusText = "Super agent · Compacting context…");
                    await CompactAsync(manual: false, ct, expectedEpoch: conversation);
                    replay = await BuildMessagesAsync(prompt, sendImages).ConfigureAwait(true);
                }
                // 会话已经有历史时只送新消息；整段重放会让 system 与正文每轮再复制一份，
                // 请求前缀每次从第 0 个 token 变化，cache 只能整段重建。
                seededThisTurn = _sessionNeedsSeed;
                var requestMessages = _sessionNeedsSeed
                    ? replay
                    : await BuildDeltaMessagesAsync(prompt, sendImages).ConfigureAwait(true);
                requestSent = true;
                // 回合边界：配合客户端的「模型调用 #n」日志，判断缓存命中率下降发生在哪一次调用。
                _headers.BeginTurn(_turns.Count + 1);
                var header = _headers.Snapshot();
                _log?.Invoke($"Super agent 回合开始：{(seededThisTurn ? "整段播种" : "增量发送")}，" +
                             $"历史回合={_turns.Count}，session={header.SessionId} turn={header.TurnIndex}");
                // 推理强度随运行时镜像：下拉切换后下一轮生效；启动时由 agents.json 的
                // superagent.reasoningEffort 恢复，普通 ACP 会话不受影响。
                var runOptions = SuperagentReasoningEfforts.CreateRunOptions(
                    _runtime.EffortId, _model?.MaxOutputTokens);
                await foreach (var update in _agent!.RunStreamingAsync(requestMessages, _agentSession, runOptions, ct).ConfigureAwait(false))
                {
                    if (ct.IsCancellationRequested) break;
                    foreach (var content in update.Contents)
                    {
                        switch (content)
                        {
                            case TextReasoningContent reasoning
                                when !string.IsNullOrEmpty(reasoning.Text):
                                // 思考块自成一段：后面的正文 / 工具从新行开始。
                                AppendSegment(SuperagentSegmentKind.Thought, reasoning.Text);
                                await CloseAssistantAsync();
                                await _ui.InvokeAsync(() =>
                                {
                                    if (thought is not { } row)
                                    {
                                        // 首个非空分片才建行；纯空白分片不制造空行。
                                        if (string.IsNullOrWhiteSpace(reasoning.Text)) return;
                                        row = new ThoughtRow(reasoning.Text);
                                        thought = row;
                                        _runtime.ThoughtRow = row;
                                        _runtime.Rows.Add(row);
                                    }
                                    else
                                    {
                                        row.AppendStreaming(reasoning.Text);
                                        row.FlushStreaming();
                                    }
                                    _streamed?.Invoke();
                                });
                                break;
                            case TextContent text when !string.IsNullOrEmpty(text.Text):
                                reply.Append(text.Text);
                                AppendSegment(SuperagentSegmentKind.Assistant, text.Text);
                                await CloseThoughtAsync();
                                await _ui.InvokeAsync(() =>
                                {
                                    if (assistant is not { } row)
                                    {
                                        row = new AssistantRow("");
                                        assistant = row;
                                        _runtime.Rows.Add(row);
                                    }
                                    row.AppendStreaming(text.Text);
                                    row.FlushStreaming();
                                    _streamed?.Invoke();
                                });
                                break;
                            case FunctionCallContent call:
                                toolNames[call.CallId] = call.Name;
                                toolSegments[call.CallId] = segments.Count;
                                segments.Add(new SuperagentSegment(
                                    SuperagentSegmentKind.Tool, string.Empty, call.Name, call.CallId));
                                await CloseThoughtAsync();
                                await CloseAssistantAsync();
                                await _ui.InvokeAsync(() => AddToolRow(call));
                                break;
                            case FunctionResultContent result:
                                var output = ResultText(result.Result);
                                toolCalls.Add(new SuperagentStoredTool(
                                    toolNames.GetValueOrDefault(result.CallId, "tool"),
                                    Cap(output, SessionRuntime.MaxToolBodyChars)));
                                if (toolSegments.TryGetValue(result.CallId, out var segmentIndex) &&
                                    segmentIndex < segments.Count)
                                {
                                    segments[segmentIndex] = segments[segmentIndex] with
                                    {
                                        Text = Cap(output, SessionRuntime.MaxToolBodyChars),
                                        Failed = result.Exception is not null,
                                    };
                                }
                                await _ui.InvokeAsync(() => CompleteToolRow(result.CallId, output,
                                    result.Exception is not null));
                                break;
                            case UsageContent { Details: { } details }:
                                CaptureUsage(details);
                                break;
                        }
                    }
                }

                if (ct.IsCancellationRequested)
                {
                    await AppendSystemAsync("已取消当前回合");
                }
            }
            catch (OperationCanceledException)
            {
                await AppendSystemAsync("已取消当前回合");
            }
            catch (Exception ex)
            {
                failure = ex.Message;
                await _ui.InvokeAsync(() => _runtime.Rows.Add(new ErrorRow(ex.Message)));
                _log?.Invoke("Super agent 回合失败：" + ex.Message);
            }
            return true;
        }
        finally
        {
            try
            {
                if (started)
                {
                    // 请求已交给会话（MAF 会把输入消息并入历史）：下一轮起只送新消息。
                    if (requestSent && _agentSession is not null &&
                        conversation == Volatile.Read(ref _conversationEpoch))
                    {
                        if (seededThisTurn) _sentEnvironmentSnapshot = await BuildEnvironmentSnapshotAsync().ConfigureAwait(true);
                        _sessionNeedsSeed = false;
                    }
                    // 回合结束（完成 / 取消 / 异常）都要收口当前思考与正文段。
                    await CloseThoughtAsync();
                    await CloseAssistantAsync();
                }
                await _ui.InvokeAsync(() =>
                {
                    // 释放自己那一代回合槽；与状态切换在同一 UI 回调内完成。
                    _runtime.EndTurn(slotToken);
                    if (!started)
                    {
                        _runtime.StatusPill = "Ready";
                        _runtime.StatusText = modelUnavailable
                            ? "Super agent 模型未配置"
                            : (Available ? "Super agent · " + ModelName : "Super agent · Model not configured");
                        _runtime.StatusState = "ready";
                    }
                    else if (failure is null)
                    {
                        _runtime.StatusPill = "Ready";
                        _runtime.StatusText = Available ? "Super agent · " + ModelName : "Super agent · Model not configured";
                        _runtime.StatusState = "ready";
                    }
                    else
                    {
                        _runtime.StatusPill = "Error";
                        _runtime.StatusText = "Super agent · Turn failed";
                        _runtime.StatusState = "error";
                    }
                });
            }
            finally
            {
                // UI 回调异常也必须释放回合槽，避免 Super 会话永久忙碌。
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
                        RecordTurn(prompt, reply.ToString(), toolCalls, autoContinue, turnUsage, segments, conversation, turnAnchor, storedImages);
                        ScheduleBackgroundCompaction(conversation);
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
    /// 开一段新对话（Super 表面的「新会话」）：先把当前对话归档，再清空会话流、模型上下文、用量与已落盘回合。
    /// Super 是全局单会话，新建不换运行时、也不落任何工作区。
    /// 在途回合先取消再清：旧回合的写回落进新对话就串了；等待窗口内没停下返回 false。
    /// </summary>
    public async Task<bool> StartNewConversationAsync()
    {
        if (!await WaitForConversationIdleAsync()) return false;
        ArchiveCurrentConversation();
        await ResetConversationStateAsync();
        await PersistSnapshotAsync("新会话落盘失败", new SuperagentSnapshot([], [], null));
        _changed?.Invoke();
        return true;
    }

    /// <summary>
    /// 载入一段归档对话（历史面板）：当前对话先归档，再清空内存与会话流，把归档回合写回
    /// <c>session.json</c> 后按启动恢复同一套投影重建行。会话身份换新，后续回合从头播种模型上下文。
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
            _log?.Invoke("Super agent 历史对话归档失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 清空会话内存（回合 / 压缩 / 模型上下文 / 用量 / 会话身份 / 行集合），对应一段全新的空对话。
    /// 代次先自增：与在途回合收尾时的落盘判定串起来，随后清空的是新对话的状态。
    /// </summary>
    private async Task ResetConversationStateAsync()
    {
        Interlocked.Increment(ref _conversationEpoch);
        _turns.Clear();
        _compactions.Clear();
        _turnAnchors.Clear();
        _agentSession = null;
        _agentSessionJson = null;
        _sessionNeedsSeed = true;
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
            _runtime.StatusText = Available ? "Super agent · Global session" : "Super agent · Model not configured";
            _runtime.StatusState = "ready";
        });
    }

    /// <summary>
    /// 串行写一份会话快照并等本次写入完成（避免与在途回合写盘交错）；epoch 自增让晚到的旧快照作废。
    /// </summary>
    private async Task PersistSnapshotAsync(string label, SuperagentSnapshot snapshot)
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
    private IReadOnlyList<SuperagentModel> Models() => (_catalog ?? SuperagentModelCatalog.Load)();

    /// <summary>按 <c>superagent.model</c> 的 Key / id / 显示名查找；未命中回落目录首项。</summary>
    private SuperagentModel? FindModel(string? key)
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

    /// <summary>按 <c>superagent.model</c> 装配 agent；模型变化在下一轮生效。</summary>
    private bool EnsureAgent()
    {
        var settings = SuperagentPolicy.Read();
        var model = FindModel(settings.ModelKey);
        if (model is null || !model.HasCredentials)
        {
            _configured = false;
            _missingCredentials = true;
            _hostMissing = false;
            _hostError = null;
            _agent = null;
            _model = model;
            _modelKey = null;
            return false;
        }
        if (!HostReady)
        {
            // Super agent 只走独立进程：二进制缺失时明确不可用，不装配任何进程内客户端。
            _configured = false;
            _missingCredentials = false;
            _hostMissing = true;
            _hostError = MissingHostText;
            _agent = null;
            _model = model;
            _modelKey = null;
            _log?.Invoke(MissingHostText);
            return false;
        }
        _configured = true;
        _missingCredentials = false;
        _hostMissing = false;
        _hostError = null;
        if (_agent is not null && string.Equals(_modelKey, model.Key, StringComparison.Ordinal)) return true;

        _model = model;
        _modelKey = model.Key;
        IChatClient client;
        try
        {
            client = _clientFactory is { } factory
                ? factory(model!, _headers)
                : SuperagentClientFactory.CreateIChatClient(model!, _log, _headers);
        }
        catch (SuperagentHostException ex) when (ex.Kind == SuperagentHostFailureKind.ExeMissing)
        {
            // 定位成功后被删 / 替换失败的竞态：按不可用处理，保留可读原因。
            _configured = false;
            _hostMissing = true;
            _hostError = ex.Message;
            _agent = null;
            _modelKey = null;
            _log?.Invoke(ex.Message);
            return false;
        }
        _agent = SuperagentClientFactory.CreateAgent(model!, new ChatClientAgentOptions
        {
            Id = "coax-superagent",
            Name = "Super agent",
            ChatOptions = new ChatOptions { Tools = _tools.CreateTools().ToList() },
        }, client);
        return true;
    }

    /// <summary>恢复或新建 MAF agent session：跨回合复用，持久化时序列化。</summary>
    private async Task<bool> EnsureAgentSessionAsync()
    {
        if (_agent is null) return false;
        if (_agentSession is not null) return true;
        if (!string.IsNullOrWhiteSpace(_agentSessionJson))
        {
            try
            {
                using var document = JsonDocument.Parse(_agentSessionJson);
                if (await _agent.DeserializeSessionAsync(document.RootElement.Clone()) is ChatClientAgentSession restored)
                {
                    _agentSession = restored;
                    return true;
                }
            }
            catch (Exception ex)
            {
                _log?.Invoke("Super agent 会话状态恢复失败（按新会话继续）：" + ex.Message);
            }
        }
        _agentSession = await _agent.CreateSessionAsync() as ChatClientAgentSession;
        return _agentSession is not null;
    }

    /// <summary>
    /// 模型上下文：基础 system → 最新摘要 system → 摘要边界之后的回合 → 本轮输入。
    /// 被压缩的回合仍留在 <c>_turns</c> 供会话流回放，只有摘要进入模型。
    /// </summary>
    private async Task<List<ChatMessage>> BuildMessagesAsync(string? currentPrompt = null,
        IReadOnlyList<SuperagentSendImage>? currentImages = null)
    {
        var messages = new List<ChatMessage>(_turns.Count * 2 + 3)
        {
            new(ChatRole.System, BuildSystemPrompt()),
        };
        var boundary = DateTimeOffset.MinValue;
        if (_compactions.Count > 0)
        {
            var latest = _compactions[^1];
            boundary = latest.ToAt;
            if (!string.IsNullOrWhiteSpace(latest.Summary))
                messages.Add(new ChatMessage(ChatRole.System, "【上下文摘要】\n" + latest.Summary));
        }
        foreach (var turn in _turns)
        {
            if (turn.At <= boundary) continue;
            // 纯图回合的 prompt 为空：只要还留着图，就必须保留这条 user 消息，否则引用会断。
            var turnImages = LoadTurnImages(turn.Images);
            if (turn.Prompt.Length > 0 || turnImages.Count > 0)
                messages.Add(BuildUserMessage(turn.Prompt, turnImages));
            if (turn.Reply.Length > 0) messages.Add(new ChatMessage(ChatRole.Assistant, turn.Reply));
        }
        var currentText = string.IsNullOrWhiteSpace(currentPrompt)
            ? ""
            : AppendEnvironment(currentPrompt, await BuildEnvironmentSnapshotAsync().ConfigureAwait(true));
        if (currentText.Length > 0 || currentImages is { Count: > 0 })
            messages.Add(BuildUserMessage(currentText, currentImages));
        return messages;
    }

    /// <summary>
    /// 追加型回合只送新消息。环境快照只在变化时附带：未变化时重复发送会让每轮多出几十个
    /// 未命中 token，长期会话的 Cache 命中率被这部分拖低。
    /// </summary>
    private async Task<List<ChatMessage>> BuildDeltaMessagesAsync(string prompt,
        IReadOnlyList<SuperagentSendImage>? images = null)
    {
        var snapshot = await BuildEnvironmentSnapshotAsync().ConfigureAwait(true);
        var text = prompt;
        if (!string.IsNullOrWhiteSpace(snapshot) &&
            !string.Equals(snapshot, _sentEnvironmentSnapshot, StringComparison.Ordinal))
        {
            _sentEnvironmentSnapshot = snapshot;
            text = AppendEnvironment(prompt, snapshot);
        }
        return [BuildUserMessage(text, images)];
    }

    /// <summary>用户消息：正文 + 每张图一个 <see cref="DataContent"/>（Anthropic 适配器映射成 image 块）。</summary>
    private static ChatMessage BuildUserMessage(string text, IReadOnlyList<SuperagentSendImage>? images)
    {
        if (images is not { Count: > 0 }) return new ChatMessage(ChatRole.User, text);
        var contents = new List<AIContent>(images.Count + 1);
        if (!string.IsNullOrEmpty(text)) contents.Add(new TextContent(text));
        foreach (var image in images)
        {
            contents.Add(new DataContent(image.Data, image.MimeType)
            {
                // 压缩门槛按像素估算图片 token；MAF 的分组估算只数文本，这里带上原始尺寸。
                AdditionalProperties = new AdditionalPropertiesDictionary
                {
                    ["pixelWidth"] = image.Width,
                    ["pixelHeight"] = image.Height,
                },
            });
        }
        return new ChatMessage(ChatRole.User, contents);
    }

    /// <summary>发送前把 composer 附件转成请求字节与落盘引用；坏 base64 / 非图片媒体类型跳过并记日志。</summary>
    private (List<SuperagentSendImage>? Send, List<SuperagentTurnImage>? Stored) PrepareImages(
        IReadOnlyList<ImageAttachment>? images)
    {
        if (images is not { Count: > 0 }) return (null, null);
        var send = new List<SuperagentSendImage>(images.Count);
        var stored = new List<SuperagentTurnImage>(images.Count);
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
                _log?.Invoke("Super agent 附图跳过：base64 无效 " + image.Label);
                continue;
            }
            if (bytes.Length == 0) continue;
            // 缩图后的字节统一是 JPEG（ImageSendPolicy 输出），媒体类型必须跟实际字节一致。
            var mime = image.Scaled ? "image/jpeg" : image.MimeType;
            if (!mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) continue;
            send.Add(new SuperagentSendImage(bytes, mime, image.PixelWidth, image.PixelHeight));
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
    private IReadOnlyList<ImageAttachment> EchoTurnImages(IReadOnlyList<SuperagentTurnImage>? images)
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

    /// <summary>重放历史回合：按引用回读侧车字节；文件缺失的图跳过（回合正文照常重放）。</summary>
    private List<SuperagentSendImage> LoadTurnImages(IReadOnlyList<SuperagentTurnImage>? images)
    {
        if (images is not { Count: > 0 }) return [];
        var list = new List<SuperagentSendImage>(images.Count);
        foreach (var image in images)
        {
            if (_store.Images.Read(image) is not { Length: > 0 } bytes) continue;
            list.Add(new SuperagentSendImage(bytes, image.MimeType, image.Width, image.Height));
        }
        return list;
    }

    /// <summary>图片 token 估算：Anthropic 的经验值 ≈ 像素 / 750；没有尺寸时按字节兜底。</summary>
    private static long EstimateImageTokens(IEnumerable<ChatMessage> messages)
    {
        long total = 0;
        foreach (var message in messages)
        {
            foreach (var content in message.Contents)
            {
                if (content is not DataContent data || !data.HasTopLevelMediaType("image")) continue;
                total += EstimateImageTokens(data);
            }
        }
        return total;
    }

    private static long EstimateImageTokens(DataContent data)
    {
        if (data.AdditionalProperties is { } props &&
            props.TryGetValue<int>("pixelWidth", out var width) &&
            props.TryGetValue<int>("pixelHeight", out var height) && width > 0 && height > 0)
            return Math.Max(1, (long)width * height / 750);
        return Math.Max(1, data.Data.Length / 1500L);
    }

    private static string AppendEnvironment(string prompt, string snapshot) =>
        string.IsNullOrWhiteSpace(snapshot) ? prompt : prompt + "\n\n【环境快照】\n" + snapshot;

    /// <summary>
    /// 系统提示：身份 + 全局 AGENT.md（最高优先级）+ 工具契约指针。
    /// 行为规则全部放 <c>~/.chatacp/AGENT.md</c>，代码只留身份与优先级，增删规则不用改代码。
    /// </summary>
    private string BuildSystemPrompt()
    {
        var builder = new StringBuilder();
        builder.AppendLine("你是 Coax 桌面端的 Super agent：一个全局会话，替用户操作 Coax、跟进 TODO。");
        // 全局行为约定：优先级高于内置提示；system 只在播种时发送，改动在新会话或换模型后生效。
        var instructions = SuperagentInstructions.Load(_log);
        if (instructions.Length > 0)
        {
            builder.AppendLine();
            builder.AppendLine("【最高优先级 · 全局 AGENT.md】");
            builder.AppendLine("以下是本会话的行为规则，优先级高于本提示的其余任何内容；发生冲突时一律按它执行。");
            builder.AppendLine(instructions);
        }
        builder.AppendLine();
        builder.AppendLine("【图片】");
        builder.AppendLine("- read_file 可读任意路径的文件；图片会作为图像内容返回（长边缩到 1568），直接看图判断，不要凭文件名猜内容。");
        builder.AppendLine("- 工作区内的图片路径可以写进 TODO 的正文 / 验收，后续会话按路径回看。");
        builder.AppendLine("- 临时目录（%TEMP% 等）的图片只在本回合读取内容；不要把临时路径写进 TODO（会被清理），" +
                           "需要留证时把结论或图片复制到工作区后再引用。");
        builder.AppendLine();
        builder.AppendLine("【工具契约】");
        builder.AppendLine("工具清单、参数与错误码以框架下发的各工具说明为准；本提示不重复工具规则。" +
                           (instructions.Length > 0
                               ? ""
                               : "AGENT.md 缺失时按默认行为：先结论后背景；失败如实说明；高风险操作走 coax_do 并等待用户授权。"));
        return builder.ToString();
    }

    /// <summary>实时环境快照：工作区清单与搜索可用性。只进本轮用户消息，不进 system。后台线程调用时异步封送到 UI 线程。</summary>
    private async Task<string> BuildEnvironmentSnapshotAsync()
    {
        IReadOnlyList<SuperagentWorkspaceInfo> workspaces;
        try
        {
            workspaces = _ui.CheckAccess()
                ? _toolHost.SuperagentListWorkspaces()
                : await _ui.InvokeAsync(_toolHost.SuperagentListWorkspaces).ConfigureAwait(true);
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
        return builder.ToString();
    }

    // ───────────────────────────── 行投影 ─────────────────────────────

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
    /// 一次模型调用的 usage（可能一个用户回合里多次：MAF 的工具循环会连续请求）：
    /// 成本口径累加到本回合与会话累计；上下文口径只记最后一次调用的 prompt。
    /// Anthropic 的 <c>input_tokens</c> 不含缓存读写，prompt 取三者之和。
    /// </summary>
    private void CaptureUsage(UsageDetails details)
    {
        // 未上报（null）与显式 0 必须区分：缓存字段未上报时面板显示 –，0 显示 0.0%。
        var input = details.InputTokenCount ?? 0;
        var cached = details.CachedInputTokenCount;
        var creation = CountOfNullable(details, "cache_creation_input_tokens");
        var output = details.OutputTokenCount ?? 0;
        var apiMs = CountOf(details, "api_duration_ms");
        var prompt = input + (cached ?? 0) + (creation ?? 0);
        var model = string.IsNullOrWhiteSpace(_model?.DisplayName)
            ? _model?.ModelId ?? "Super agent"
            : _model!.DisplayName;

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
                : _sessionModels[model] = new SuperagentModelUsage();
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
            CaptureUsage(new UsageDetails
            {
                InputTokenCount = prompt,
                OutputTokenCount = output,
                TotalTokenCount = prompt + output,
            });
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

    private static long CountOf(UsageDetails details, string key) =>
        CountOfNullable(details, key) ?? 0;

    private static long? CountOfNullable(UsageDetails details, string key) =>
        details.AdditionalCounts is { } counts && counts.TryGetValue(key, out var value) ? value : null;

    /// <summary>按模型累计（Super 会话目前单模型；模型切换后按名分桶，与会话累计同源）。</summary>
    private sealed class SuperagentModelUsage
    {
        public long Input { get; set; }
        public long Output { get; set; }
        public long? Cached { get; set; }
        public long? CacheCreation { get; set; }
        public long ApiMs { get; set; }
        public int Calls { get; set; }
    }

    private void AddToolRow(FunctionCallContent call)
    {
        var row = new ToolRow(call.CallId, call.Name, "other", call.Name)
        {
            Status = "in_progress",
        };
        if (call.Arguments is { Count: > 0 } arguments)
        {
            var input = new JsonObject();
            foreach (var (key, value) in arguments)
            {
                if (ToJsonNode(value) is { } node) input[key] = node;
            }
            row.Sections.Add(new ToolSection("输入", "input", Cap(input.ToDisplayJson(), SessionRuntime.MaxToolBodyChars)));
        }
        _runtime.ToolRows[call.CallId] = row;
        _runtime.Rows.Add(row);
    }

    private void CompleteToolRow(string callId, string output, bool failed)
    {
        if (!_runtime.ToolRows.TryGetValue(callId, out var row)) return;
        row.Status = failed ? "failed" : "completed";
        row.BindOutputBody(output);
    }

    private async Task AppendSystemAsync(string text) =>
        await _ui.InvokeAsync(() => _runtime.Rows.Add(new SystemRow(text)));

    // ───────────────────────────── 持久化 ─────────────────────────────

    /// <summary>启动恢复：把历史回合、压缩卡与模型上下文还原（按预算裁剪）。</summary>
    private void LoadPersisted()
    {
        var snapshot = _store.LoadSnapshot();
        // agent session 状态按模型序列化：换了模型就不还原，下一轮用 _turns 重新播种。
        var sameModel = string.IsNullOrWhiteSpace(snapshot.AgentSessionModel)
                        || string.Equals(snapshot.AgentSessionModel, _model?.Key, StringComparison.Ordinal);
        _agentSessionJson = sameModel ? snapshot.AgentSessionJson : null;
        // 有可恢复的会话历史时只送新消息；没有则首轮整段播种。
        _sessionNeedsSeed = string.IsNullOrWhiteSpace(_agentSessionJson);
        _sentEnvironmentSnapshot = null;
        if (!string.IsNullOrWhiteSpace(_agentSessionJson))
            _log?.Invoke($"Super agent 会话已恢复：{snapshot.Turns.Count} 个回合，后续回合只发送增量消息");
        if (!sameModel && !string.IsNullOrWhiteSpace(snapshot.AgentSessionJson))
            _log?.Invoke($"Super agent 会话状态来自模型 {snapshot.AgentSessionModel}，当前模型不同：按新会话继续");
        _compactions.AddRange(snapshot.Compactions.OrderBy(c => c.ToAt).ThenBy(c => c.At));
        var turns = SuperagentStore.TrimTurns(snapshot.Turns);
        var compactionIndex = 0;
        for (var t = 0; t < turns.Count; t++)
        {
            var turn = turns[t];
            // 摘要边界在被压缩段的最后一回合之后：卡落在第一个晚于它的保留回合之前，
            // 与 live 的 ResolveCompactionInsertIndex 同口径（用 < 而不是 <=，否则刷新后卡会提前一个回合）。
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
                // 自动继续轮恢复成系统摘要：重启后也不得伪装成用户消息（§4.1 硬约束）。
                _runtime.Rows.Add(turn.Auto
                    ? new SystemRow(Cap(turn.Prompt, 400))
                    : new UserRow(turn.Prompt, EchoTurnImages(turn.Images)));
                if (!turn.Auto && turn.Prompt.Length > 0) LastUserText = turn.Prompt;
            }
            if (turn.Segments is { Count: > 0 } segments)
            {
                // 新 schema：按落盘顺序回放思考 / 正文 / 工具，思考与交错顺序都保留。
                var index = 0;
                foreach (var segment in segments)
                {
                    switch (segment.Kind)
                    {
                        case SuperagentSegmentKind.Thought:
                            if (string.IsNullOrWhiteSpace(segment.Text)) break;
                            var thought = new ThoughtRow(segment.Text);
                            thought.MarkDone();
                            _runtime.Rows.Add(thought);
                            break;
                        case SuperagentSegmentKind.Assistant:
                            if (segment.Text.Length == 0) break;
                            _runtime.Rows.Add(new AssistantRow(segment.Text));
                            break;
                        case SuperagentSegmentKind.Tool:
                            var tool = new ToolRow($"super:{t}:{index++}", segment.Name ?? "tool", "other",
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
                    // CallId 带回合序号：跨回合不重复，与 ToolRows 的键语义一致。
                    var row = new ToolRow($"super:{t}:{index++}", tool.Name, "other", tool.Name)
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
        _runtime.StatusText = _configured ? "Super agent · Global session" : "Super agent · Model not configured";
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
    private void AddCompactionRow(SuperagentCompaction compaction) =>
        _runtime.Rows.Add(new CompactionRow(
            compaction.TokensBefore, compaction.TokensAfter, compaction.ElapsedMs,
            pending: false, summary: compaction.Summary));

    /// <summary>
    /// 压缩卡插入点：第一个晚于 <paramref name="compactedThrough"/> 的保留回合的首行之前。
    /// 按行对象定位，压缩卡插入与行预算裁头都不会让这个位置漂移；边界回合的首行已被裁掉时，
    /// 它之前的行也都不在集合里，返回 0（落在当前最早保留行之前）。没有更晚的保留回合时追加到末尾。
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
        var model = string.IsNullOrWhiteSpace(usage.ModelId) ? "Super agent" : usage.ModelId!;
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
                _sessionModels[model] = bucket = new SuperagentModelUsage();
            bucket.Input += input;
            bucket.Output += output;
            bucket.Cached = Sum(bucket.Cached, cached);
            bucket.CacheCreation = Sum(bucket.CacheCreation, creation);
            bucket.ApiMs += apiMs;
            bucket.Calls += calls;
        }
    }

    private void RecordTurn(string prompt, string reply, List<SuperagentStoredTool> tools, bool auto,
        ContextUsage? usage = null, IReadOnlyList<SuperagentSegment>? segments = null, int conversation = 0,
        TranscriptRow? anchor = null, IReadOnlyList<SuperagentTurnImage>? images = null)
    {
        var at = DateTimeOffset.UtcNow;
        _turns.Add(new SuperagentTurn(
            Cap(prompt, SessionRuntime.MaxRowChars),
            Cap(reply, SessionRuntime.MaxRowChars),
            tools, at, auto, usage,
            segments is { Count: > 0 } ? segments.ToList() : null,
            images is { Count: > 0 } ? images.ToList() : null));
        if (anchor is not null) _turnAnchors[at] = anchor;
        var trimmed = SuperagentStore.TrimTurns(_turns);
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
        var compactions = _compactions.ToList();
        var agentRef = _agent;
        var sessionRef = _agentSession;
        var modelKey = _modelKey;
        var epoch = Interlocked.Increment(ref _saveEpoch);
        EnqueuePersist("历史写盘失败", async () =>
        {
            string? agentSessionJson = null;
            if (agentRef is not null && sessionRef is not null)
            {
                try { agentSessionJson = (await agentRef.SerializeSessionAsync(sessionRef)).GetRawText(); }
                catch (Exception ex) { _log?.Invoke("Super agent 会话状态序列化失败：" + ex.Message); }
            }
            lock (_saveGate)
            {
                // 只落最新一代快照：连续回合的旧快照晚到时不覆盖新回合。
                if (epoch != Volatile.Read(ref _saveEpoch)) return;
                if (conversation != Volatile.Read(ref _conversationEpoch)) return;
                _store.SaveSession(snapshot, compactions, agentSessionJson, modelKey);
            }
        });
    }

    // ───────────────────────────── 上下文压缩（B1） ─────────────────────────────

    /// <summary>保留最近 2 个用户回合原文；更早的回合进入摘要。</summary>
    private const int CompactionKeepTurns = 2;

    /// <summary>摘要上限（字符）；超长截断并写日志。</summary>
    private const int MaxSummaryChars = 4000;

    private const string SummarizationPrompt =
        "你是 Coax Super agent 的上下文压缩器。请把下面的早期对话压缩成一段中文摘要，固定四段：\n" +
        "1. 任务与目标\n2. 关键决定\n3. 工具与结果\n4. 未完成与风险\n" +
        "只保留后续回合继续工作必需的事实，不要寒暄，不要编造。";

    /// <summary>输入预算 = 上下文窗口 − 最大输出；窗口缺失回落 ChatACP 缺省值。</summary>
    private int InputBudget()
    {
        var window = _model?.ContextWindow is { } configured && configured > 0
            ? configured
            : ContextBudget.DefaultContextWindowTokens;
        var output = _model?.MaxOutputTokens is { } max && max > 0 ? max : 8192;
        return Math.Max(1024, window - output);
    }

    /// <summary>手动 /compact：命令面入口，不受发送前的忙碌限制（回合进行中拒绝）。</summary>
    public Task<SuperagentOutcome> CompactContextAsync(CancellationToken ct) =>
        Busy
            ? Task.FromResult(SuperagentOutcome.Fail("SESSION_BUSY", "回合进行中：等本轮结束再压缩上下文"))
            : CompactAsync(manual: true, ct, expectedEpoch: null);

    private bool CompactionAllowed()
    {
        // 冷却字段同时被 UI（发送前判定）与后台压缩线程写：统一在用量锁下读写。
        lock (_usageGate)
            return DateTimeOffset.UtcNow >= _compactionCooldownUntil && _sessionTurns >= _compactionCooldownTurn;
    }

    /// <summary>冷却诊断文本（只进压缩日志）：时间与回合双重门槛的当前值。</summary>
    private string CompactionBlockText()
    {
        lock (_usageGate)
            return $"cooldownUntil={_compactionCooldownUntil:O} cooldownTurn={_compactionCooldownTurn} " +
                   $"sessionTurns={_sessionTurns}";
    }

    private void RegisterCompactionFailure(string message)
    {
        bool cooled;
        lock (_usageGate)
        {
            _compactionFailures++;
            cooled = _compactionFailures >= 2;
            if (cooled)
            {
                _compactionFailures = 0;
                _compactionCooldownUntil = DateTimeOffset.UtcNow.AddMinutes(10);
                _compactionCooldownTurn = _sessionTurns + 3;
            }
        }
        _log?.Invoke("Super agent 上下文压缩失败：" + message);
        if (cooled) _log?.Invoke("Super agent 上下文压缩连续失败：冷却 3 个回合 / 10 分钟");
    }

    private void ResetCompactionFailures()
    {
        lock (_usageGate)
        {
            _compactionFailures = 0;
            _compactionCooldownUntil = DateTimeOffset.MinValue;
            _compactionCooldownTurn = 0;
        }
    }

    private static int EstimateTokens(IEnumerable<ChatMessage> messages) =>
        BuildIndex(messages.ToList()).IncludedTokenCount;

    /// <summary>
    /// 手工构造消息分组（MAF 1.29.0 的 <c>Create*</c> 工厂是 internal）：system / 用户回合 / 助手文本 /
    /// 工具组，token 数按 UTF-8 字节 / 4 估算。
    /// </summary>
    private static CompactionMessageIndex BuildIndex(IReadOnlyList<ChatMessage> messages)
    {
        var index = new CompactionMessageIndex(new List<CompactionMessageGroup>());
        var turn = 0;
        foreach (var message in messages)
        {
            CompactionGroupKind kind;
            int? turnIndex;
            if (message.Role == ChatRole.System)
            {
                kind = CompactionGroupKind.System;
                turnIndex = null;
            }
            else if (message.Role == ChatRole.User)
            {
                turn++;
                kind = CompactionGroupKind.User;
                turnIndex = turn;
            }
            else
            {
                kind = message.Contents.Any(content => content is FunctionCallContent)
                    ? CompactionGroupKind.ToolCall
                    : CompactionGroupKind.AssistantText;
                turnIndex = turn;
            }
            index.AddGroup(kind, [message], turnIndex);
        }
        return index;
    }

    /// <summary>发送前估算 ≥90% 输入预算时同步压缩一次。</summary>
    private Task<bool> ShouldCompactBeforeSendAsync(List<ChatMessage> replay)
    {
        if (_turns.Count < 3 || !CompactionAllowed()) return Task.FromResult(false);
        // 会话已有历史时，实际上下文 = 上一次调用的 prompt + 本轮新增消息；
        // 整段重放只用于播种，拿它估算会漏掉工具轨迹。
        long context;
        lock (_usageGate) context = _lastPromptTokens;
        if (context > 0 && replay.Count > 0)
            context += EstimateTokens([replay[^1]]) + EstimateImageTokens([replay[^1]]);
        else
            context = EstimateTokens(replay) + EstimateImageTokens(replay);
        var budget = InputBudget();
        var due = context >= budget * 0.9;
        if (due) _compactLog.Write($"check pre-send ctx={context} budget={budget} turns={_turns.Count} -> compact");
        return Task.FromResult(due);
    }

    /// <summary>
    /// 后台压缩门槛（上下文口径）：可压缩回合 ≥ 4 且<b>最近一次 prompt</b> ≥ 70% 输入预算。
    /// 回合内工具循环的累加输入只进成本展示；拿累加和判门槛会让压缩提前击穿。
    /// </summary>
    internal static bool ShouldScheduleCompaction(long contextTokens, int inputBudget, int turnCount) =>
        turnCount - CompactionKeepTurns >= 4 && contextTokens >= inputBudget * 0.7;

    /// <summary>回合收尾达到门槛时后台压缩，不阻塞下一轮输入。</summary>
    private void ScheduleBackgroundCompaction(int conversation)
    {
        var budget = InputBudget();
        long contextTokens;
        lock (_usageGate) contextTokens = _lastPromptTokens;
        if (!CompactionAllowed())
        {
            _compactLog.Write($"check ctx={contextTokens} budget={budget} turns={_turns.Count} " +
                              $"allowed=False {CompactionBlockText()} -> skip");
            return;
        }
        if (!ShouldScheduleCompaction(contextTokens, budget, _turns.Count))
        {
            _compactLog.Write($"check ctx={contextTokens} budget={budget} turns={_turns.Count} " +
                              "allowed=True -> skip");
            return;
        }
        _compactLog.Write($"check ctx={contextTokens} budget={budget} turns={_turns.Count} " +
                          "allowed=True -> queue");
        _ = Task.Run(async () =>
        {
            try
            {
                var outcome = await CompactAsync(manual: false, CancellationToken.None, conversation).ConfigureAwait(false);
                if (outcome.Error is { } error && error != "COMPACTION_IN_PROGRESS" && error != "STALE_CONVERSATION")
                    _log?.Invoke("Super agent 后台压缩未执行：" + error);
            }
            catch (Exception ex)
            {
                RegisterCompactionFailure(ex.Message);
            }
        });
    }

    /// <summary>UI 线程取出的一致压缩输入：后台摘要调用期间不碰回合 / 摘要集合。</summary>
    private sealed record CompactionInput(
        IReadOnlyList<SuperagentTurn> Candidates,
        string? PreviousSummary,
        DateTimeOffset FromAt);

    private async Task<SuperagentOutcome> CompactAsync(bool manual, CancellationToken ct, int? expectedEpoch)
    {
        var conversation = Volatile.Read(ref _conversationEpoch);
        if (expectedEpoch is { } epoch && epoch != conversation)
            return SuperagentOutcome.Fail("STALE_CONVERSATION", "对话已切换：丢弃在途压缩");
        if (Interlocked.CompareExchange(ref _compacting, 1, 0) != 0)
            return SuperagentOutcome.Fail("COMPACTION_IN_PROGRESS", "已有压缩在进行中");
        var stage = "guard";
        long startContext;
        lock (_usageGate) startContext = _lastPromptTokens;
        _compactLog.Write($"start manual={manual} ctx={startContext} budget={InputBudget()}");
        try
        {
            if (!manual && !CompactionAllowed())
            {
                _compactLog.Write($"fail stage=cooldown {CompactionBlockText()}");
                return SuperagentOutcome.Fail("COMPACTION_COOLDOWN", "压缩失败冷却中");
            }
            var model = _model;
            if (model is null)
            {
                _compactLog.Write("fail stage=model-missing");
                return SuperagentOutcome.Fail("MODEL_UNAVAILABLE", "Super agent 模型不可用");
            }
            if (conversation != Volatile.Read(ref _conversationEpoch))
                return SuperagentOutcome.Fail("STALE_CONVERSATION", "对话已切换：丢弃在途压缩");

            // 回合正文与摘要列表只在 UI 线程写：先在 UI 线程取一致快照，后台只做摘要调用。
            var input = await _ui.InvokeAsync(() =>
            {
                if (conversation != Volatile.Read(ref _conversationEpoch)) return null;
                if (_turns.Count <= CompactionKeepTurns) return null;
                var candidates = _turns.Take(_turns.Count - CompactionKeepTurns).ToList();
                if (candidates.Count == 0) return null;
                return new CompactionInput(
                    candidates,
                    _compactions.Count > 0 ? _compactions[^1].Summary : null,
                    _compactions.Count > 0 ? _compactions[^1].FromAt : candidates[0].At);
            }).ConfigureAwait(false);
            if (input is null)
            {
                var stale = conversation != Volatile.Read(ref _conversationEpoch);
                _compactLog.Write(stale ? "fail stage=stale (snapshot)" : "fail stage=no-turns");
                return stale
                    ? SuperagentOutcome.Fail("STALE_CONVERSATION", "对话已切换：丢弃在途压缩")
                    : SuperagentOutcome.Fail("COMPACT_NO_TURNS", "没有可压缩的早期回合");
            }

            stage = "build";
            var clock = Stopwatch.StartNew();
            var budget = InputBudget();
            var messages = BuildCompactionInput(input.Candidates, input.PreviousSummary);
            var before = BuildIndex(messages);
            var tokensBefore = before.IncludedTokenCount;
            var minGroups = Math.Clamp(RecentGroupCount(before), 2, 32);
            _compactLog.Write($"input turns={input.Candidates.Count} before={tokensBefore} " +
                              $"minGroups={minGroups} budget={budget}");
            var client = _clientFactory is { } factory
                ? factory(model, _headers)
                : SuperagentClientFactory.CreateIChatClient(model, _log, _headers);
            var strategy = new PipelineCompactionStrategy(
                new ToolResultCompactionStrategy(
                    CompactionTriggers.TokensExceed((int)(budget * 0.5)), minGroups),
                new SummarizationCompactionStrategy(
                    client, CompactionTriggers.TokensExceed((int)(budget * 0.7)), minGroups,
                    SummarizationPrompt, CompactionTriggers.TokensBelow((int)(budget * 0.4))),
                new TruncationCompactionStrategy(
                    CompactionTriggers.TokensExceed((int)(budget * 0.9)), minGroups));
            stage = "strategy";
            var compacted = (await CompactionProvider.CompactAsync(strategy, messages, logger: null, ct)
                .ConfigureAwait(false)).ToList();
            stage = "summary";
            var summary = ExtractSummary(compacted);
            var summarySource = "pipeline";
            if (string.IsNullOrWhiteSpace(summary))
            {
                summarySource = "fallback";
                _log?.Invoke("Super agent 压缩产物没有可识别摘要：回退到自研摘要调用");
                summary = await SummarizeFallbackAsync(client, input.Candidates, ct).ConfigureAwait(false);
            }
            if (string.IsNullOrWhiteSpace(summary))
            {
                _compactLog.Write($"fail stage=summary-empty elapsed={clock.ElapsedMilliseconds}ms");
                RegisterCompactionFailure("摘要为空");
                return SuperagentOutcome.Fail("COMPACTION_EMPTY", "压缩后没有摘要");
            }
            if (summary.Length > MaxSummaryChars)
            {
                summary = summary[..MaxSummaryChars];
                _log?.Invoke($"Super agent 摘要超长：截断到 {MaxSummaryChars} 字符");
            }
            if (conversation != Volatile.Read(ref _conversationEpoch))
            {
                _compactLog.Write("fail stage=stale (summary)");
                return SuperagentOutcome.Fail("STALE_CONVERSATION", "对话已切换：丢弃在途压缩");
            }

            stage = "record";
            var tokensAfter = BuildIndex(compacted).IncludedTokenCount;
            _compactLog.Write($"summary source={summarySource} chars={summary.Length} " +
                              $"before={tokensBefore} after={tokensAfter} elapsed={clock.ElapsedMilliseconds}ms");
            var cardIndex = -1;
            // 摘要落库 / 压缩卡 / 冷却计数同样只在 UI 线程改。
            var record = await _ui.InvokeAsync(() =>
            {
                if (conversation != Volatile.Read(ref _conversationEpoch)) return null;
                var created = new SuperagentCompaction(
                    DateTimeOffset.UtcNow, summary, input.FromAt, input.Candidates[^1].At,
                    tokensBefore, tokensAfter, model.DisplayName, clock.ElapsedMilliseconds);
                _compactions.Add(created);
                if (_compactions.Count > 10) _compactions.RemoveRange(0, _compactions.Count - 10);
                // 摘要替换了历史边界：旧会话历史不能再复用，下一轮用摘要 + 保留回合重新播种。
                _agentSession = null;
                _agentSessionJson = null;
                _sessionNeedsSeed = true;
                _sentEnvironmentSnapshot = null;
                ResetCompactionFailures();
                // 压缩卡落在摘要边界：最近保留回合的第一行之前；边界回合已被 memory budget 裁掉时
                // 它之前的行都不在集合里，卡落在当前最早保留行之前。
                cardIndex = ResolveCompactionInsertIndex(created.ToAt);
                _runtime.Rows.Insert(cardIndex,
                    new CompactionRow(
                        created.TokensBefore, created.TokensAfter, created.ElapsedMs,
                        pending: false, summary: created.Summary));
                _runtime.StatusText = Available ? "Super agent · " + ModelName : "Super agent · Model not configured";
                _changed?.Invoke();
                return created;
            }).ConfigureAwait(false);
            if (record is null)
            {
                _compactLog.Write("fail stage=stale (record)");
                return SuperagentOutcome.Fail("STALE_CONVERSATION", "对话已切换：丢弃在途压缩");
            }

            stage = "persist";
            await PersistSnapshotAsync().ConfigureAwait(false);
            _compactLog.Write($"done before={tokensBefore} after={tokensAfter} turns={input.Candidates.Count} " +
                              $"cardIdx={cardIndex} compactions={_compactions.Count} " +
                              $"elapsed={record.ElapsedMs}ms");
            _log?.Invoke($"Super agent 上下文已压缩：{tokensBefore} → {tokensAfter} tokens，" +
                         $"{record.ElapsedMs}ms，覆盖 {input.Candidates.Count} 回合");
            return SuperagentOutcome.Ok(new JsonObject
            {
                ["summary"] = summary,
                ["tokensBefore"] = tokensBefore,
                ["tokensAfter"] = tokensAfter,
                ["turns"] = input.Candidates.Count,
                ["elapsedMs"] = record.ElapsedMs,
            });
        }
        catch (OperationCanceledException)
        {
            _compactLog.Write($"fail stage={stage} cancelled");
            return SuperagentOutcome.Fail("COMPACTION_CANCELLED", "压缩已取消");
        }
        catch (Exception ex)
        {
            _compactLog.Write($"fail stage={stage} {ex.GetType().Name}: {ex.Message}");
            RegisterCompactionFailure(ex.Message);
            return SuperagentOutcome.Fail("COMPACTION_FAILED", ex.Message);
        }
        finally
        {
            Volatile.Write(ref _compacting, 0);
        }
    }

    /// <summary>摘要输入：此前摘要 + 待压缩回合的正文 / 工具名与输出（工具输出每条截 2000 字符）。</summary>
    private List<ChatMessage> BuildCompactionInput(
        IReadOnlyList<SuperagentTurn> candidates, string? previousSummary)
    {
        var messages = new List<ChatMessage>(candidates.Count * 2 + 2);
        if (previousSummary is { Length: > 0 } summary)
            messages.Add(new ChatMessage(ChatRole.Assistant, "【此前摘要】\n" + summary));
        foreach (var turn in candidates)
        {
            var prompt = turn.Prompt.Length > 4000 ? turn.Prompt[..4000] : turn.Prompt;
            messages.Add(new ChatMessage(ChatRole.User, prompt));
            var reply = new StringBuilder(turn.Reply.Length > 4000 ? turn.Reply[..4000] : turn.Reply);
            if (turn.Segments is { Count: > 0 } segments)
            {
                foreach (var segment in segments.Where(s => s.Kind == SuperagentSegmentKind.Tool))
                {
                    reply.Append("\n\n[工具] ").Append(segment.Name ?? "tool").Append('\n')
                        .Append(segment.Text.Length > 2000 ? segment.Text[..2000] : segment.Text);
                }
            }
            messages.Add(new ChatMessage(ChatRole.Assistant, reply.ToString()));
        }
        return messages;
    }

    /// <summary>MAF 产物里识别 Summary 组（assistant + AdditionalProperties[summary]=true）。</summary>
    private static string? ExtractSummary(IReadOnlyList<ChatMessage> messages)
    {
        var parts = new List<string>();
        foreach (var message in messages)
        {
            if (message.Role != ChatRole.Assistant) continue;
            if (message.AdditionalProperties is not { } properties ||
                !properties.TryGetValue(CompactionMessageGroup.SummaryPropertyKey, out var marker) ||
                marker is not true)
                continue;
            foreach (var content in message.Contents)
            {
                if (content is TextContent { Text: { Length: > 0 } text }) parts.Add(text);
            }
        }
        return parts.Count == 0 ? null : string.Join("\n", parts);
    }

    private static int RecentGroupCount(CompactionMessageIndex index)
    {
        var turns = index.Groups
            .Where(group => group.TurnIndex is not null)
            .Select(group => group.TurnIndex!.Value)
            .Distinct()
            .OrderBy(turn => turn)
            .ToList();
        if (turns.Count == 0) return 4;
        var keepFrom = turns.Count >= CompactionKeepTurns ? turns[^CompactionKeepTurns] : turns[0];
        return index.Groups.Count(group => group.TurnIndex is { } turn && turn >= keepFrom);
    }

    /// <summary>MAF 摘要不可识别时的回退：同一 Super 模型、非流式、无工具、最多 800 tokens。</summary>
    private static async Task<string?> SummarizeFallbackAsync(IChatClient client,
        IReadOnlyList<SuperagentTurn> candidates, CancellationToken ct)
    {
        var transcript = new StringBuilder();
        foreach (var turn in candidates)
        {
            transcript.Append("用户：").Append(turn.Prompt).Append('\n');
            transcript.Append("助手：").Append(turn.Reply).Append('\n');
            if (turn.Segments is { Count: > 0 } segments)
            {
                foreach (var segment in segments.Where(s => s.Kind == SuperagentSegmentKind.Tool))
                {
                    transcript.Append("[工具] ").Append(segment.Name ?? "tool").Append("：")
                        .Append(segment.Text.Length > 2000 ? segment.Text[..2000] : segment.Text)
                        .Append('\n');
                }
            }
        }
        var response = await client.GetResponseAsync(
            [
                new ChatMessage(ChatRole.System, SummarizationPrompt),
                new ChatMessage(ChatRole.User, transcript.ToString()),
            ],
            new ChatOptions { MaxOutputTokens = 800 },
            ct).ConfigureAwait(false);
        var text = string.Concat(response.Messages.SelectMany(m => m.Contents)
            .OfType<TextContent>().Select(t => t.Text));
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    /// <summary>压缩完成后的落盘：只写回合 / 摘要 / agent session，不追加回合。</summary>
    private async Task PersistSnapshotAsync()
    {
        // 回合 / 摘要集合只允许 UI 线程读写：快照必须在 UI 线程取，写盘再交给后台。
        var captured = await _ui.InvokeAsync(() => (
            Turns: _turns.ToList(),
            Compactions: _compactions.ToList(),
            Agent: _agent,
            Session: _agentSession,
            ModelKey: _modelKey,
            Conversation: Volatile.Read(ref _conversationEpoch))).ConfigureAwait(false);
        var epoch = Interlocked.Increment(ref _saveEpoch);
        EnqueuePersist("压缩落盘失败", async () =>
        {
            string? agentSessionJson = null;
            if (captured.Agent is not null && captured.Session is not null)
            {
                try { agentSessionJson = (await captured.Agent.SerializeSessionAsync(captured.Session)).GetRawText(); }
                catch (Exception ex) { _log?.Invoke("Super agent 会话状态序列化失败：" + ex.Message); }
            }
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
            _log?.Invoke("Super agent " + message);
        }
    }

    // ───────────────────────────── 工具 ─────────────────────────────

    private static string ResultText(object? result) => result switch
    {
        null => "",
        string text => text,
        JsonNode node => node.ToDisplayJson(),
        JsonElement element => element.ValueKind is JsonValueKind.Undefined ? "" : element.GetRawText(),
        Exception failure => "error: " + failure.Message,
        AIContent content => DescribeContent(content),
        IEnumerable<AIContent> contents => string.Join("\n", contents.Select(DescribeContent)),
        _ => result.ToString() ?? "",
    };

    /// <summary>工具结果里的图片只回摘要（路径 / 类型 / 字节数由 read_file 的文本块给出），正文仍进模型。</summary>
    private static string DescribeContent(AIContent content) => content switch
    {
        TextContent text => text.Text ?? "",
        DataContent data when data.HasTopLevelMediaType("image") =>
            $"[图片] {data.MediaType ?? "image/*"} · {data.Data.Length} bytes",
        _ => content.ToString() ?? "",
    };

    private static JsonNode? ToJsonNode(object? value) => value switch
    {
        null => null,
        JsonNode node => node.DeepClone(),
        JsonElement element => element.ValueKind is JsonValueKind.Undefined ? null : JsonNode.Parse(element.GetRawText()),
        string text => JsonValue.Create(text),
        bool flag => JsonValue.Create(flag),
        int number => JsonValue.Create(number),
        long number => JsonValue.Create(number),
        double number => JsonValue.Create(number),
        _ => JsonValue.Create(value.ToString()),
    };

    private static string Cap(string text, int max) => text.Length <= max ? text : text[..max];
}

/// <summary>本轮发送的图片（内存字节）：只存在于请求构造路径，不落 session.json。</summary>
internal sealed record SuperagentSendImage(byte[] Data, string MimeType, int Width, int Height);

#pragma warning restore MAAI001
