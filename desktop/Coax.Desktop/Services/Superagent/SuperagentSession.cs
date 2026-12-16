using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Coax.Desktop.Services.Superagent;

/// <summary>
/// Super agent 的会话运行时（设计文档 §4.1）：一个 MAF <see cref="ChatClientAgent"/>、
/// 自己的对话历史与行投影。B1 的窗口级 Chat 表面直接渲染 <see cref="Runtime"/> 的行集合。
/// </summary>
public sealed class SuperagentSession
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
    private readonly Func<SuperagentModel, IChatClient>? _clientFactory;
    private readonly Action? _streamed;

    private readonly List<ChatMessage> _history = [];
    private readonly List<SuperagentTurn> _turns = [];
    private readonly object _saveGate = new();
    private long _saveEpoch;
    /// <summary>对话代次：「新会话」自增；在途回合收尾时据此丢弃上一段对话的落盘。</summary>
    private int _conversationEpoch;

    private AIAgent? _agent;
    private SuperagentModel? _model;
    private string? _modelKey;
    private bool _missingCredentials;
    private bool _configured;
    private CancellationTokenSource? _cts;

    // ── 上下文用量（输入栏环 / hover 面板）──
    // MAF 把 Anthropic 的 usage 折成 UsageContent 随 update 回来；这里按 API 调用累加成
    // 本回合 + 会话累计，口径与 ACP 的 _meta（totalTokens=本回合上下文、usage=会话累计）一致。
    private readonly object _usageGate = new();
    private readonly Dictionary<string, SuperagentModelUsage> _sessionModels = new(StringComparer.Ordinal);
    private long _turnInput, _turnOutput, _turnCached, _turnCacheCreation, _turnApiMs;
    private int _turnCalls;
    private bool _turnCounted;
    private long _sessionInput, _sessionOutput, _sessionCached, _sessionCacheCreation, _sessionApiMs;
    private int _sessionModelCalls, _sessionTurns;
    private ContextUsage? _turnUsage;
    private ContextUsage? _turnPersistUsage;

    public SuperagentSession(SessionRuntime runtime, IUiDispatcher ui, ISuperagentToolHost toolHost,
        SuperagentTools tools, SuperagentStore store, Action? changed = null, Action<string>? log = null,
        Action? onUserMessage = null, Func<IReadOnlyList<SuperagentModel>>? catalog = null,
        Func<SuperagentModel, IChatClient>? clientFactory = null, Action? streamed = null)
    {
        _runtime = runtime;
        _ui = ui;
        _toolHost = toolHost;
        _tools = tools;
        _store = store;
        _changed = changed;
        _log = log;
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

    /// <summary>模型与凭据齐备；否则输入禁用但仍保留会话。</summary>
    public bool Available => _configured;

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
        _configured = model is not null && model.HasCredentials;
        _missingCredentials = !_configured;
        _model = model;
        _modelKey = null;
        _agent = null;
    }

    public bool Busy => _runtime.Busy;

    public string ModelName => _model?.DisplayName ?? "";

    /// <summary>
    /// 用户发送一条消息：真实用户回合（落 UserRow），流式投影为助手 / 工具 / 系统行。
    /// 返回是否真正开了一个回合（忙碌早退 / 模型不可用返回 false，自动继续轮据此回退额度）。
    /// </summary>
    public async Task<bool> SendAsync(string prompt, bool autoContinue = false)
    {
        if (Busy || string.IsNullOrWhiteSpace(prompt)) return false;
        var conversation = Volatile.Read(ref _conversationEpoch);
        // 用户亲自发消息：自动继续链清零；自动继续轮不清零（同一入口由参数区分）。
        // 口径：按下发送即清零——模型未配置 / 装配失败也清零（用户确实发起了这一轮）。
        if (!autoContinue)
        {
            _onUserMessage?.Invoke();
            // 复制护栏只认真实用户消息：自动继续轮不改写最近用户文本。
            LastUserText = prompt;
        }
        if (!EnsureAgent())
        {
            await AppendSystemAsync(_missingCredentials
                ? "Super agent 模型未配置或缺少凭据：在 agents.json 的 superagent.model 选择可用模型。"
                : "Super agent 模型不可用：模型目录为空。");
            await SetIdleAsync();
            return false;
        }

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _tools.BeginTurn(autoContinue);
        ResetTurnUsage();
        await _ui.InvokeAsync(() =>
        {
            _runtime.Busy = true;
            _runtime.StatusPill = "运行中";
            _runtime.StatusText = "Super agent · " + ModelName;
            _runtime.StatusState = "running";
            _runtime.TurnUsage = null;
        });
        _changed?.Invoke();

        var reply = new StringBuilder();
        var toolCalls = new List<SuperagentStoredTool>();
        var toolNames = new Dictionary<string, string>(StringComparer.Ordinal);
        AssistantRow? assistant = null;
        ThoughtRow? thought = null;
        string? failure = null;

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

        try
        {
            // 自动继续产生的 Super 消息折叠成一条摘要；历史仍按真实用户消息进入模型上下文。
            await _ui.InvokeAsync(() => _runtime.Rows.Add(autoContinue
                ? new SystemRow("自动处理：收到派发会话的结果回报，正在跟进…")
                : new UserRow(prompt)));
            _history.Add(new ChatMessage(ChatRole.User, prompt));

            var messages = BuildMessages();
            await foreach (var update in _agent!.RunStreamingAsync(messages, null, null, ct).ConfigureAwait(false))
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
            else if (reply.Length > 0)
            {
                _history.Add(new ChatMessage(ChatRole.Assistant, reply.ToString()));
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
        finally
        {
            // 回合结束（完成 / 取消 / 异常）都要收口当前思考与正文段。
            await CloseThoughtAsync();
            await CloseAssistantAsync();
            await _ui.InvokeAsync(() =>
            {
                _runtime.Busy = false;
                if (failure is null)
                {
                    _runtime.StatusPill = "就绪";
                    _runtime.StatusText = Available ? "Super agent · " + ModelName : "Super agent · 模型未配置";
                    _runtime.StatusState = "ready";
                }
                else
                {
                    _runtime.StatusPill = "错误";
                    _runtime.StatusText = "Super agent · 回合失败";
                    _runtime.StatusState = "error";
                }
            });
            _cts?.Dispose();
            _cts = null;
            ContextUsage? turnUsage;
            lock (_usageGate) turnUsage = _turnPersistUsage;
            // 用户在回合收尾前点了「新会话」：上一段对话的回合不再写进新对话。
            if (conversation == Volatile.Read(ref _conversationEpoch))
                RecordTurn(prompt, reply.ToString(), toolCalls, autoContinue, turnUsage, segments);
            _changed?.Invoke();
        }
        return true;
    }

    /// <summary>取消在途回合（Chat 停止键）。</summary>
    public void Cancel()
    {
        try { _cts?.Cancel(); }
        catch (Exception) { /* 已结束 */ }
    }

    /// <summary>
    /// 开一段新对话（Super 表面的「新会话」）：清空会话流、模型上下文、用量与已落盘回合。
    /// Super 是全局单会话，新建不换运行时、也不落任何工作区。
    /// 在途回合先取消再清：旧回合的写回落进新对话就串了；等待窗口内没停下返回 false。
    /// </summary>
    public async Task<bool> StartNewConversationAsync()
    {
        if (Busy)
        {
            Cancel();
            for (var waited = 0; Busy && waited < 10_000; waited += 50)
                await Task.Delay(50).ConfigureAwait(true);
            if (Busy) return false;
        }

        // 代次先自增：与在途回合收尾时的落盘判定串起来，随后清空的是新对话的状态。
        Interlocked.Increment(ref _conversationEpoch);
        _history.Clear();
        _turns.Clear();
        LastUserText = null;
        lock (_usageGate)
        {
            _sessionModels.Clear();
            _turnInput = _turnOutput = _turnCached = _turnCacheCreation = _turnApiMs = 0;
            _turnCalls = 0;
            _turnCounted = false;
            _sessionInput = _sessionOutput = _sessionCached = _sessionCacheCreation = _sessionApiMs = 0;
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
            _runtime.TurnAssistant.Clear();
            _runtime.RowWindowStart = 0;
            _runtime.RowWindowPinned = false;
            _runtime.Unread = 0;
            _runtime.DraftText = "";
            _runtime.PendingImages.Clear();
            _runtime.TurnUsage = null;
            _runtime.UsageText = "";
            _runtime.StatusPill = "就绪";
            _runtime.StatusText = Available ? "Super agent · 全局会话" : "Super agent · 模型未配置";
            _runtime.StatusState = "ready";
        });

        // 写一份空回合：重启后不得把上一段对话恢复回来。epoch 自增让晚到的旧快照作废。
        var epoch = Interlocked.Increment(ref _saveEpoch);
        try
        {
            lock (_saveGate)
            {
                if (epoch == Volatile.Read(ref _saveEpoch)) _store.SaveTurns([]);
            }
        }
        catch (Exception ex)
        {
            _log?.Invoke("Super agent 新会话落盘失败：" + ex.Message);
        }

        _changed?.Invoke();
        return true;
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
            _agent = null;
            _model = model;
            _modelKey = null;
            return false;
        }
        _configured = true;
        _missingCredentials = false;
        if (_agent is not null && string.Equals(_modelKey, model.Key, StringComparison.Ordinal)) return true;

        _model = model;
        _modelKey = model.Key;
        var client = _clientFactory is { } factory
            ? factory(model!)
            : SuperagentClientFactory.CreateIChatClient(model!);
        _agent = client.AsAIAgent(
            instructions: null,
            name: "Super agent",
            description: null,
            tools: _tools.CreateTools().ToList());
        return true;
    }

    private List<ChatMessage> BuildMessages()
    {
        var messages = new List<ChatMessage>(_history.Count + 1)
        {
            new(ChatRole.System, BuildSystemPrompt()),
        };
        messages.AddRange(_history);
        return messages;
    }

    /// <summary>系统提示：全局身份、工作区清单、工具与硬约束（§4.1）。</summary>
    private string BuildSystemPrompt()
    {
        IReadOnlyList<SuperagentWorkspaceInfo> workspaces;
        try
        {
            workspaces = _ui.CheckAccess()
                ? _toolHost.SuperagentListWorkspaces()
                : _ui.InvokeAsync(_toolHost.SuperagentListWorkspaces).GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            workspaces = [];
        }

        var builder = new StringBuilder();
        builder.AppendLine("你是 Coax 桌面端的 Super agent：一个全局会话，替用户操作 Coax、跟进 TODO。");
        builder.AppendLine("工作区清单（label · path · 当前 · 运行中 · 会话数）：");
        foreach (var workspace in workspaces)
        {
            builder.AppendLine($"- {workspace.Label} · {workspace.Path}" +
                               (workspace.Active ? " · 当前" : "") +
                               (workspace.Busy ? " · 运行中" : "") +
                               $" · {workspace.SessionCount} 个会话");
        }
        builder.AppendLine("工具：list_workspaces / list_recent_sessions / list_todos / list_automations / read_file / list_dir / grep / " +
                           "create_session / send_message / stop_turn / create_todo / create_automation / coax_capabilities / coax_do。");
        builder.AppendLine("硬约束：");
        builder.AppendLine("- 不读会话正文，只用 list_recent_sessions 的标题与更新时间识别会话。");
        builder.AppendLine("- 每轮最多创建 1 个会话。create_session 的参数是 task：必须由你整理成可执行任务说明" +
                           "（目标 / 范围 / 验收 / 约束），可以引用用户原文，但不得只做转发；与用户最新消息完全相同会被拒绝（TASK_COPY_REJECTED）。");
        builder.AppendLine("- create_session 可选 todoId：传了会先认领该 TODO（仅 Pending / Paused）并成为执行者，" +
                           "完成后由该会话调 todo_complete；认领失败（TODO_UNKNOWN_ID / WORKSPACE_MISMATCH / " +
                           "TODO_ALREADY_RUNNING / TODO_NOT_CLAIMABLE）不建会话。不传 todoId 是普通派发。");
        builder.AppendLine("- 不伪造用户消息，不声称发布了不存在的命令结果；失败就如实说明。");
        builder.AppendLine("- 文件读取只接受工作区内的相对路径；终端、文件写入、工作区管理、设置修改走 coax_do 并等待用户授权。");
        return builder.ToString();
    }

    // ───────────────────────────── 行投影 ─────────────────────────────

    /// <summary>新回合开始：本回合用量清零，会话累计保留。</summary>
    private void ResetTurnUsage()
    {
        lock (_usageGate)
        {
            _turnInput = _turnOutput = _turnCached = _turnCacheCreation = _turnApiMs = 0;
            _turnCalls = 0;
            _turnCounted = false;
            _turnUsage = null;
            _turnPersistUsage = null;
        }
    }

    /// <summary>
    /// 一次模型调用的 usage（可能一个用户回合里多次：MAF 的工具循环会连续请求）：
    /// 累加到本回合与会话累计，并推给输入栏环 / hover 面板。
    /// Anthropic 的 <c>input_tokens</c> 不含缓存读写，上下文用量取三者之和。
    /// </summary>
    private void CaptureUsage(UsageDetails details)
    {
        var input = details.InputTokenCount is { } rawInput && rawInput > 0 ? rawInput : 0;
        var cached = details.CachedInputTokenCount is { } rawCached && rawCached > 0 ? rawCached : 0;
        var creation = CountOf(details, "cache_creation_input_tokens");
        var output = details.OutputTokenCount is { } rawOutput && rawOutput > 0 ? rawOutput : 0;
        var apiMs = CountOf(details, "api_duration_ms");
        var prompt = input + cached + creation;
        var model = string.IsNullOrWhiteSpace(_model?.DisplayName)
            ? _model?.ModelId ?? "Super agent"
            : _model!.DisplayName;

        lock (_usageGate)
        {
            _turnCalls++;
            _turnInput += prompt;
            _turnOutput += output;
            _turnCached += cached;
            _turnCacheCreation += creation;
            _turnApiMs += apiMs;

            _sessionModelCalls++;
            _sessionInput += prompt;
            _sessionOutput += output;
            _sessionCached += cached;
            _sessionCacheCreation += creation;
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
            modelUsage.Cached += cached;
            modelUsage.CacheCreation += creation;
            modelUsage.ApiMs += apiMs;
            modelUsage.Calls++;

            _turnUsage = new ContextUsage(
                model,
                _turnInput,
                _turnOutput,
                _turnInput,
                _turnCached,
                null,
                SessionSnapshotLocked());
            var perTurnModel = new Dictionary<string, ContextModelUsage>(1, StringComparer.Ordinal)
            {
                [model] = new ContextModelUsage(
                    _turnInput, _turnOutput, _turnInput, _turnCached, _turnCacheCreation,
                    null, _turnCalls, _turnApiMs > 0 ? ClampMs(_turnApiMs) : null),
            };
            _turnPersistUsage = new ContextUsage(
                model, _turnInput, _turnOutput, _turnInput, _turnCached, null,
                new ContextSessionUsage(_turnInput, _turnOutput, _turnInput, _turnCached, _turnCacheCreation,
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

    private ContextSessionUsage SessionSnapshotLocked()
    {
        Dictionary<string, ContextModelUsage>? models = null;
        if (_sessionModels.Count > 0)
        {
            models = new Dictionary<string, ContextModelUsage>(_sessionModels.Count, StringComparer.Ordinal);
            foreach (var (name, usage) in _sessionModels)
            {
                models[name] = new ContextModelUsage(
                    usage.Input, usage.Output, usage.Input, usage.Cached, usage.CacheCreation,
                    null, usage.Calls, usage.ApiMs > 0 ? ClampMs(usage.ApiMs) : null);
            }
        }
        return new ContextSessionUsage(
            _sessionInput, _sessionOutput, _sessionInput, _sessionCached, _sessionCacheCreation,
            null, _sessionModelCalls, _sessionApiMs > 0 ? ClampMs(_sessionApiMs) : null,
            _sessionTurns, models);
    }

    private static int ClampMs(long value) => value > int.MaxValue ? int.MaxValue : (int)value;

    private static long CountOf(UsageDetails details, string key) =>
        details.AdditionalCounts is { } counts && counts.TryGetValue(key, out var value) && value > 0
            ? value
            : 0;

    /// <summary>按模型累计（Super 会话目前单模型；模型切换后按名分桶，与会话累计同源）。</summary>
    private sealed class SuperagentModelUsage
    {
        public long Input { get; set; }
        public long Output { get; set; }
        public long Cached { get; set; }
        public long CacheCreation { get; set; }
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
            row.Sections.Add(new ToolSection("输入", "input", Cap(input.ToJsonString(), SessionRuntime.MaxToolBodyChars)));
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

    private async Task SetIdleAsync()
    {
        await _ui.InvokeAsync(() =>
        {
            _runtime.Busy = false;
            _runtime.StatusPill = "就绪";
            _runtime.StatusText = "Super agent 模型未配置";
            _runtime.StatusState = "ready";
        });
        _changed?.Invoke();
    }

    // ───────────────────────────── 持久化 ─────────────────────────────

    /// <summary>启动恢复：把历史回合还原成会话行与模型上下文（按预算裁剪）。</summary>
    private void LoadPersisted()
    {
        var turns = SuperagentStore.TrimTurns(_store.LoadTurns());
        for (var t = 0; t < turns.Count; t++)
        {
            var turn = turns[t];
            if (turn.Usage is { } storedUsage)
            {
                AccumulatePersistedUsage(storedUsage);
                _turnPersistUsage = storedUsage;
            }
            if (turn.Prompt.Length > 0)
            {
                // 自动继续轮恢复成系统摘要：重启后也不得伪装成用户消息（§4.1 硬约束）。
                _runtime.Rows.Add(turn.Auto
                    ? new SystemRow(Cap(turn.Prompt, 400))
                    : new UserRow(turn.Prompt));
                if (!turn.Auto) LastUserText = turn.Prompt;
                _history.Add(new ChatMessage(ChatRole.User, turn.Prompt));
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
            if (turn.Reply.Length > 0)
                _history.Add(new ChatMessage(ChatRole.Assistant, turn.Reply));
            _turns.Add(turn);
        }
        _runtime.StatusPill = "就绪";
        _runtime.StatusText = _configured ? "Super agent · 全局会话" : "Super agent · 模型未配置";
        _runtime.StatusState = "ready";

        // 恢复后输入栏环 / hover 面板显示最后一回合 + 保留回合的会话累计。
        ContextUsage? restored;
        lock (_usageGate)
        {
            _turnUsage = _turnPersistUsage is { } last ? last with { Session = SessionSnapshotLocked() } : null;
            restored = _turnUsage;
        }
        _runtime.TurnUsage = restored;
    }

    /// <summary>恢复落盘回合的用量：逐回合累加到会话累计（旧版本没有 usage 字段的回合跳过）。</summary>
    private void AccumulatePersistedUsage(ContextUsage usage)
    {
        var input = usage.InputTokens ?? usage.TotalTokens ?? 0;
        var output = usage.OutputTokens ?? 0;
        var cached = usage.CachedReadTokens ?? 0;
        var calls = usage.Session?.ModelCalls ?? 1;
        var apiMs = usage.Session?.ApiDurationMs ?? 0;
        var model = string.IsNullOrWhiteSpace(usage.ModelId) ? "Super agent" : usage.ModelId!;
        lock (_usageGate)
        {
            _sessionInput += input;
            _sessionOutput += output;
            _sessionCached += cached;
            _sessionModelCalls += calls;
            _sessionApiMs += apiMs;
            _sessionTurns++;
            if (!_sessionModels.TryGetValue(model, out var bucket))
                _sessionModels[model] = bucket = new SuperagentModelUsage();
            bucket.Input += input;
            bucket.Output += output;
            bucket.Cached += cached;
            bucket.ApiMs += apiMs;
            bucket.Calls += calls;
        }
    }

    private void RecordTurn(string prompt, string reply, List<SuperagentStoredTool> tools, bool auto,
        ContextUsage? usage = null, IReadOnlyList<SuperagentSegment>? segments = null)
    {
        _turns.Add(new SuperagentTurn(
            Cap(prompt, SessionRuntime.MaxRowChars),
            Cap(reply, SessionRuntime.MaxRowChars),
            tools, DateTimeOffset.UtcNow, auto, usage,
            segments is { Count: > 0 } ? segments.ToList() : null));
        var trimmed = SuperagentStore.TrimTurns(_turns);
        _turns.Clear();
        _turns.AddRange(trimmed);
        // 模型上下文与持久化保持同一份回合：被预算裁掉的回合不再送给模型。
        _history.Clear();
        foreach (var turn in _turns)
        {
            if (turn.Prompt.Length > 0) _history.Add(new ChatMessage(ChatRole.User, turn.Prompt));
            if (turn.Reply.Length > 0) _history.Add(new ChatMessage(ChatRole.Assistant, turn.Reply));
        }

        var snapshot = _turns.ToList();
        var epoch = Interlocked.Increment(ref _saveEpoch);
        _ = Task.Run(() =>
        {
            try
            {
                lock (_saveGate)
                {
                    // 只落最新一代快照：连续回合的旧快照晚到时不覆盖新回合。
                    if (epoch != Volatile.Read(ref _saveEpoch)) return;
                    _store.SaveTurns(snapshot);
                }
            }
            catch (Exception ex) { _log?.Invoke("Super agent 历史写盘失败：" + ex.Message); }
        });
    }

    // ───────────────────────────── 工具 ─────────────────────────────

    private static string ResultText(object? result) => result switch
    {
        null => "",
        string text => text,
        JsonNode node => node.ToJsonString(),
        JsonElement element => element.ValueKind is JsonValueKind.Undefined ? "" : element.GetRawText(),
        Exception failure => "error: " + failure.Message,
        _ => result.ToString() ?? "",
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
