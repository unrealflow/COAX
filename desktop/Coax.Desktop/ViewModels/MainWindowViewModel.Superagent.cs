using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Coax.Acp;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Mail;
using Coax.Desktop.Services.Superagent;
using Coax.Desktop.Services.Todo;
using Coax.Desktop.Services.Ui;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Coax.Desktop.ViewModels;

/// <summary>Super 历史浮层的一行：归档 id、首条用户消息、时间 / 回合数 / 模型。</summary>
public sealed record SuperHistoryRow(string Id, string Title, string MetaText);

/// <summary>
/// Super agent 的全局会话（设计文档 §3.1 / §4.1）：窗口级「Chat 表面」槽位 + 会话运行时。
/// <para>
/// Super 运行时不进任何 <see cref="WorkspaceState.Sessions"/>、不走会话注册 / <c>Hook</c>、不占进程租约；
/// 面板（文件树 / 源代码管理 / 终端 / TODO / 右栏页签）仍绑 <see cref="_state"/>，这里只换中栏会话流与输入栏。
/// </para>
/// <para>
/// 本文件同时是 <see cref="ISuperagentToolHost"/> 的窗口实现：工具只经这里触达工作区与会话，
/// 所有成员在 UI 线程调用（工具侧负责封送）。
/// </para>
/// </summary>
public partial class MainWindowViewModel : ISuperagentToolHost, ISuperagentCommandHost
{
    /// <summary>Super 运行时的本地 id：不进工作区会话列表，只在窗口级槽位里。</summary>
    private const string SuperLocalId = "super";

    private const string SuperTitle = "Super agent";

    /// <summary>新建会话的默认标题：首条 prompt 截断（自动标题到达后由现有管线替换）。</summary>
    private const int SuperSessionTitleChars = 60;

    private SessionRuntime? _superRuntime;
    private bool _superSurfaceActive;
    private SuperagentSession? _superSession;
    private SuperagentStore? _superStore;
    private SuperagentTools? _superTools;
    /// <summary>通用能力通道（本机 loopback MCP）：工具清单来自命令注册表 + 通用工具面。</summary>
    private SuperagentCapabilityServer? _superCapability;
    private CoaxCommandRegistry? _superRegistry;

    /// <summary>独立进程缺失只提示一次（每个窗口），避免每次进 Super 表面重复 toast。</summary>
    private bool _superHostWarned;

    /// <summary>Super 历史浮层：只列 Super 自己的归档对话，不打开 <c>~/.grok/sessions</c> 的工作区历史。</summary>
    [ObservableProperty]
    private bool _superHistoryOpen;

    public ObservableCollection<SuperHistoryRow> SuperHistoryRows { get; } = [];

    public bool HasSuperHistory => SuperHistoryRows.Count > 0;

    /// <summary>本轮已创建的会话数：工具与 <c>coax_do("session.create")</c> 共用（§1 每轮最多 1 个）。</summary>
    private int _superCreateSessionCount;

    /// <summary>
    /// 中栏当前显示的会话：<c>_superSurfaceActive</c> 时是 Super 全局会话，否则是工作区活动会话。
    /// <c>_activeSession</c> 语义不变（永远是 <see cref="WorkspaceState.ActiveSession"/>），
    /// <see cref="WorkspaceState.SaveWorkspaceState"/> / 页签 / 复核回路不会把 Super 当成工作区会话。
    /// </summary>
    public SessionRuntime? ChatSurface => _superSurfaceActive ? _superRuntime : _activeSession;

    /// <summary>
    /// 这个运行时的用量 / 状态是否该投影到输入栏与页头：只认中栏正在显示的表面。
    /// 工作区会话在 Super 表面下继续收流，但它的用量 / 分母不能写进同一个环，
    /// 否则两路数据互相覆盖，环与标题来回跳。
    /// </summary>
    private bool ProjectsToComposer(SessionRuntime runtime) => ReferenceEquals(runtime, ChatSurface);

    /// <summary>中栏表面是否是 Super 全局会话。</summary>
    public bool IsSuperSurface => _superSurfaceActive;

    /// <summary>Super 会话已就绪（模型与凭据齐备、独立进程可定位）；未创建时为 false，输入禁用由 <see cref="ComposerInputEnabled"/> 承担。</summary>
    public bool SuperagentReady => _superSession is { Available: true };

    /// <summary>Super 表面不可用：模型缺失或独立进程缺失；发送键禁用，输入栏显示提示。</summary>
    private bool SuperagentInputBlocked => _superSurfaceActive && _superSession is { Available: false };

    /// <summary>输入框是否可编辑：Super 表面缺模型 / 凭据时禁用。</summary>
    public bool ComposerInputEnabled => !SuperagentInputBlocked;

    /// <summary>输入框占位文案：独立进程缺失 / 缺模型时给出可执行的修复口径（配置位置在输入框 ToolTip）。</summary>
    public string ComposerPlaceholderText => SuperagentInputBlocked
        ? (_superSession is { HostMissing: true }
            ? "Super agent requires Coax.SuperAgent.exe (missing) — rebuild with build.ps1"
            : "The Super agent has no model yet: open Settings and pick one")
        : "Message Grok… (Enter to send, Shift+Enter for a new line; / commands, @ mentions files)";

    /// <summary>X-05：模型配置位置收进 ToolTip，不占空态 / 占位文案。</summary>
    public string ComposerInputTip => "Model config: superagent.model in ~/.chatacp/agents.json";

    /// <summary>Super 表面的未读数（入口标记用；跨工作区可见性由它承担）。</summary>
    public int SuperagentUnread => _superRuntime?.Unread ?? 0;

    public bool HasSuperagentUnread => SuperagentUnread > 0;

    /// <summary>Super 表面且回合进行中：发送键禁用（不排队），停止键保留。</summary>
    public bool IsSuperBusy => _superSurfaceActive && _superRuntime?.Busy == true;

    // ───────────────────────────── 运行时装配 ─────────────────────────────

    /// <summary>
    /// <c>superagent.enabled</c>（默认 true）只表示「允许懒启动」：应用启动时不创建运行时、不拉起子进程，
    /// 首次点击 Super 入口（<see cref="ActivateSuperAgent"/>）才装配会话并拉起 <c>Coax.SuperAgent</c>。
    /// </summary>
    private static bool SuperagentLazyStartAllowed => SuperagentPolicy.Read().Enabled;

    /// <summary>创建（或复用）Super 运行时、命令注册表、工具与回合运行时；恢复本地历史。</summary>
    private SessionRuntime EnsureSuperRuntime()
    {
        if (_superRuntime is { } existing) return existing;

        var runtime = CreateSuperRuntime();
        RegisterSuperRuntime(runtime);

#if COAX_PROBE
        _superStore ??= SuperagentProbeInjection.CreateStore();
#else
        _superStore ??= new SuperagentStore();
#endif
        _superRegistry = new CoaxCommandRegistry(_ui, line => AddLog(line, "superagent"));
        // 需授权命令弹卡等用户裁决（卡片落在 Super 会话流，设计 2026-12-29 §3）。
        _superRegistry.ApprovalHandler = RequestCommandApprovalAsync;
        _superTools = new SuperagentTools(this);
        // 能力通道先起来：会话循环在子进程里跑，工具经这里按 tools/list 声明调用。
        _superCapability = SuperagentCapabilityServer.Start(_superRegistry, _superTools,
            line => AddLog(line, "superagent"));
        CoaxCommandRegistry.RegisterSuperagentP0(_superRegistry, this);
        CoaxCommandRegistry.RegisterSuperagentP1(_superRegistry, this);
        MailCommands.Register(_superRegistry);
        RegisterSuperagentRuntimeCommand(_superRegistry);
        _superSession = new SuperagentSession(runtime, _ui, this, _superTools, _superStore,
            OnSuperSessionChanged, line => AddLog(line, "superagent"),
            onUserMessage: _superAutoContinue.OnUserMessage,
#if COAX_PROBE
            catalog: SuperagentProbeInjection.CatalogProvider,
            clientFactory: SuperagentProbeInjection.ClientFactoryProvider,
#endif
            streamed: OnSuperStreamed);
        _superSession.ApplyCapability(_superCapability.Url, _superCapability.Token);
        // 回合结束立刻补一次延迟派发出队尝试（设计文档 2026-12-16 §4.2）。
        _superSession.TurnEnded += OnSuperTurnEnded;
        _superSession.PersistFailed += OnSuperPersistFailed;
        // /history 归窗口的归档浮层：会话只发请求，浮层与 Ctrl+H 共用同一套行集合。
        _superSession.ShowHistoryRequested += OpenSuperHistoryFromCommand;
        runtime.StatusText = _superSession.Available
            ? (runtime.ModelName.Length > 0 ? "Super agent · " + runtime.ModelName : "Super agent · global session")
            : _superSession.HostMissing
                ? "Super agent · Coax.SuperAgent.exe missing"
                : "Super agent · model not configured";
        OnPropertyChanged(nameof(SuperagentReady));
        OnPropertyChanged(nameof(ComposerInputEnabled));
        OnPropertyChanged(nameof(ComposerPlaceholderText));
        PrewarmSuperagentRuntime();
        return runtime;
    }

    /// <summary>
    /// 首次点击 Super 入口时预热独立进程：拉起 + 握手。失败只记日志；真正发送时
    /// <see cref="SuperagentIpcChatClient"/> 会再试一次并抛出可读错误，不会静默变成「功能消失」。
    /// 探针替身档不拉进程：取证链路不该依赖发布产物。
    /// </summary>
    private void PrewarmSuperagentRuntime()
    {
#if COAX_PROBE
        if (SuperagentProbeInjection.Active) return;
#endif
        if (!SuperagentHostProcess.Available)
        {
            // Super agent 只走独立进程：缺二进制时给出一次明确提示，不静默回退进程内客户端。
            if (!_superHostWarned)
            {
                _superHostWarned = true;
                AddLog("Super agent 必须通过独立进程运行：未找到 Coax.SuperAgent.exe（应用目录或 COAX_SUPERAGENT_EXE）", "superagent");
                ShowToast("Super agent requires Coax.SuperAgent.exe (missing)");
            }
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                var info = await SuperagentHostProcess.EnsureAsync().ConfigureAwait(false);
                AddLog($"Super agent 独立进程就绪：build={info.Build} pid={info.Pid}", "superagent");
            }
            catch (SuperagentHostException ex)
            {
                AddLog($"Super agent 独立进程启动失败（{ex.Kind}）：{ex.Message}", "superagent");
            }
            catch (Exception ex)
            {
                AddLog("Super agent 独立进程启动失败：" + ex.Message, "superagent");
            }
        });
    }

    /// <summary>
    /// 免重启重载：先拉起新二进制并完成握手，成功后才替换旧进程；失败保留旧进程并明确报错。
    /// 会话历史与工具面都在桌面进程内，所以重载不丢会话、不重建会话流。
    /// </summary>
    internal async Task<SuperagentOutcome> ReloadSuperagentAsync(CancellationToken ct = default)
    {
        if (!SuperagentLazyStartAllowed)
            return SuperagentOutcome.Fail("SUPERAGENT_DISABLED", "Super agent 未启用（superagent.enabled=false）");
        if (!SuperagentHostProcess.Available)
            return SuperagentOutcome.Fail("SUPERAGENT_RELOAD_UNAVAILABLE",
                "未找到 Coax.SuperAgent.exe：先编译独立进程再重载");

        SuperagentHostInfo info;
        try
        {
            info = await SuperagentHostProcess.ReloadAsync(message => AddLog(message, "superagent"), ct)
                .ConfigureAwait(true);
        }
        catch (SuperagentHostException ex)
        {
            AddLog($"Super agent 重载失败（{ex.Kind}）：{ex.Message}", "superagent");
            if (_superRuntime is { Replaying: false } failed)
                failed.Rows.Add(new SystemRow("Super agent reload failed: " + ex.Message));
            return SuperagentOutcome.Fail("SUPERAGENT_RELOAD_FAILED", ex.Message);
        }

        if (_superRuntime is { Replaying: false } runtime)
            runtime.Rows.Add(new SystemRow($"Super agent runtime reloaded · build {ShortBuild(info.Build)}"));

        // 缺 exe 时输入被禁用；重载成功后按新的 HostReady 重新评估可用性（模型与凭据不变），
        // 让发送键、占位文案与页头状态立即恢复，无需重启应用或切换模型。
        // RefreshModel 会清空已装配 agent 与 agent session 状态（保留回合历史），下一轮重新播种上下文。
        _superSession?.RefreshModel();
        if (_superSession is { } session && _superRuntime is { } super)
        {
            super.StatusText = session.Available
                ? (super.ModelName.Length > 0 ? "Super agent · " + super.ModelName : "Super agent · global session")
                : session.HostMissing
                    ? "Super agent · Coax.SuperAgent.exe missing"
                    : "Super agent · model not configured";
        }
        OnPropertyChanged(nameof(SuperagentReady));
        OnPropertyChanged(nameof(ComposerInputEnabled));
        OnPropertyChanged(nameof(ComposerPlaceholderText));
        SendCommand.NotifyCanExecuteChanged();
        return SuperagentOutcome.Ok(new JsonObject
        {
            ["build"] = info.Build,
            ["version"] = info.Version,
            ["pid"] = info.Pid,
            ["protocol"] = info.Protocol,
            ["capabilities"] = new JsonArray(info.Capabilities.Select(c => (JsonNode?)c).ToArray()),
            ["exe"] = info.ExePath,
        });
    }

    private static string ShortBuild(string build) => build.Length > 10 ? build[..10] : build;

    /// <summary>
    /// 页头「Restart agent」(Ctrl+R)：Super 表面重载独立进程（模型层，等价 <c>superagent.reload</c>），
    /// 工作区表面仍是「重启当前工作区会话」。Super 的「新对话」由 Ctrl+N / New session 负责。
    /// </summary>
    private async Task RestartInContextAsync()
    {
        if (SuperSurfaceRouting.RoutesRestartToSuper(_superSurfaceActive))
        {
            var outcome = await ReloadSuperagentAsync().ConfigureAwait(true);
            if (outcome.Error is not null) ShowToast(outcome.Message ?? outcome.Error);
            return;
        }
        await RestartAsync(null).ConfigureAwait(true);
    }

    /// <summary>Super 历史列表：只读归档文件头（时间 / 首条用户消息 / 回合数 / 模型），不载入正文。</summary>
    [RelayCommand]
    private void RefreshSuperHistory()
    {
        SuperHistoryRows.Clear();
        if (_superStore is { } store)
        {
            foreach (var item in store.ListConversations())
                SuperHistoryRows.Add(new SuperHistoryRow(item.Id, item.Title,
                    $"{item.ArchivedAt.ToLocalTime():yyyy-MM-dd HH:mm} · {item.TurnCount} turns" +
                    (string.IsNullOrWhiteSpace(item.Model) ? "" : " · " + item.Model)));
        }
        OnPropertyChanged(nameof(HasSuperHistory));
    }

    /// <summary>打开 / 关闭 Super 历史浮层（只在 Super 表面使用；入口与 Ctrl+H 都汇到 ToggleHistory）。</summary>
    [RelayCommand]
    private void ToggleSuperHistory()
    {
        SuperHistoryOpen = !SuperHistoryOpen;
        if (SuperHistoryOpen) RefreshSuperHistory();
    }

    [RelayCommand]
    private void CloseSuperHistory() => SuperHistoryOpen = false;

    /// <summary>命令面的 /history：与入口 / Ctrl+H 同一套归档行，只负责把浮层展开。</summary>
    private void OpenSuperHistoryFromCommand()
    {
        SuperHistoryOpen = true;
        RefreshSuperHistory();
    }

    /// <summary>载入一条归档对话：当前对话先归档，再按启动恢复同一套投影重建行（不碰工作区会话）。</summary>
    [RelayCommand]
    private async Task OpenSuperHistoryRowAsync(SuperHistoryRow? row)
    {
        if (row is null) return;
        if (_superSession is not { } session)
        {
            ShowToast("Start the Super agent before opening history");
            return;
        }
        if (!await session.LoadConversationAsync(row.Id).ConfigureAwait(true))
        {
            ShowToast("That Super agent conversation could not be loaded");
            return;
        }
        var runtime = EnsureSuperRuntime();
        // 载入的历史从最新一条开始读：进入表面时直接停在底部。
        runtime.AtBottom = true;
        ShowSuperSurface(runtime);
        SuperHistoryOpen = false;
        AddLog($"Super agent 已载入历史对话 {row.MetaText}", "superagent");
    }

    /// <summary>注册 <c>superagent.reload</c>（免费域）：命令面板与 Super 自身的 <c>coax_do</c> 都能触发。</summary>
    private void RegisterSuperagentRuntimeCommand(CoaxCommandRegistry registry)
    {
        registry.Register(
            new CoaxCommandDescriptor("superagent.reload",
                "重载 Super agent 独立进程（免重启 Coax；替换 Coax.SuperAgent.exe 后生效）",
                "superagent", [], false, false),
            async (_, ct) =>
            {
                var outcome = await ReloadSuperagentAsync(ct).ConfigureAwait(true);
                return outcome.Data is null
                    ? CoaxCommandResult.Failure(outcome.Error ?? "SUPERAGENT_RELOAD_FAILED", outcome.Message)
                    : CoaxCommandResult.Success(outcome.Data);
            });
    }

    /// <summary>
    /// Super 回合的流式分片：与普通会话的 AppendThought / AppendAssistant 共用同一个「跟随到底」节流；
    /// 只在用户仍停在底部、且 Super 表面是当前视图时触发。
    /// </summary>
    private void OnSuperStreamed()
    {
        if (!_ui.CheckAccess())
        {
            _ui.Post(OnSuperStreamed);
            return;
        }
        if (_superSurfaceActive && _superRuntime is { Busy: true, Replaying: false }) RequestFollow();
    }

    /// <summary>Super 串行写盘失败（历史 / 压缩 / 新会话）：后台队列线程回调，回 UI 线程记日志并 toast。</summary>
    private void OnSuperPersistFailed(string message)
    {
        if (!_ui.CheckAccess())
        {
            _ui.Post(() => OnSuperPersistFailed(message));
            return;
        }
        AddLog("Super agent " + message, "superagent");
        ShowToast("Super agent " + message);
    }

    /// <summary>回合运行时的状态 / 忙碌变化：页头与发送键按当前表面刷新。</summary>
    private void OnSuperSessionChanged()
    {
        if (!_ui.CheckAccess())
        {
            _ui.Post(OnSuperSessionChanged);
            return;
        }
        if (_superRuntime is not { } runtime) return;
        ApplyRuntimeStatus(runtime);
        if (ReferenceEquals(ChatSurface, runtime)) SetTurnUsage(runtime.TurnUsage);
        SendCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(SuperagentReady));
        OnPropertyChanged(nameof(ComposerInputEnabled));
        OnPropertyChanged(nameof(ComposerPlaceholderText));
        if (runtime.ModelName.Length > 0 && ReferenceEquals(ChatSurface, runtime)) ModelText = runtime.ModelName;
    }

    /// <summary>
    /// 注册窗口级 Super 运行时：只订阅行集合（会话流由窗口渲染），
    /// 不进入工作区会话列表、不经过 <c>Hook</c>、不占进程额度。
    /// </summary>
    internal void RegisterSuperRuntime(SessionRuntime runtime)
    {
        if (_superRuntime is { } existing && ReferenceEquals(existing, runtime)) return;
        if (_superRuntime is { } previous)
        {
            previous.Rows.CollectionChanged -= OnSuperRowsChanged;
            Stream.DiscardPendingAppends(previous);
            Stream.ForgetUnreadPendingFor(previous);
            previous.FlushPendingRowAppends = null;
            previous.DiscardPendingRowAppends = null;
            previous.ForgetUnreadPending = null;
            previous.ForgetUnreadPendingRow = null;
        }
        _superRuntime = runtime;
        ArmRuntimeStreamCallbacks(runtime);
        runtime.Rows.CollectionChanged += OnSuperRowsChanged;
    }

    private void OnSuperRowsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_superRuntime is not { } runtime) return;
        // 后台回合的新行点亮入口未读；正在看 Super 时不累计。
        // 批量 Add 与逐行入口等价：每个非提示行各记一次；提示行（TODO / 回报）由
        // MarkSuperagentUnread 自己累计，这里跳过，避免同一行 +2。
        if (e.Action == NotifyCollectionChangedAction.Add && runtime.Busy && e.NewItems is { } added)
        {
            var arrived = 0;
            foreach (var item in added)
                if (item is not SuperagentNoticeRow) arrived++;
            if (arrived > 0) NoteSuperagentRowsArrived(runtime, arrived);
        }
        OnRowsChanged(runtime, e);
    }

    /// <summary>入口（rail + 展开树）点击：把 Chat 切到 Super 会话；首次点击才创建运行时。</summary>
    [RelayCommand]
    private void ActivateSuperAgent()
    {
        // 面板路由 §5.5：顶层页打开时任何会话类入口先回 Conversation，再切表面。
        ShowMainPanel(MainPanel.Conversation);
        if (!SuperagentLazyStartAllowed)
        {
            AddLog("Super agent 未启用（superagent.enabled=false）：在设置里允许后才懒启动", "superagent");
            return;
        }
        if (_superSurfaceActive)
        {
            // 已在 Super 表面：只把滚动 / 选区交给视图，不重写任何一份草稿。
            if (_superRuntime is { } current) SessionViewChanged?.Invoke(current);
            return;
        }

        if (_activeSession is { } leaving)
        {
            CaptureLeavingState(leaving);
            leaving.TrimInactive();
        }

        var runtime = EnsureSuperRuntime();
        runtime.LastUsedAt = DateTimeOffset.UtcNow;
        ShowSuperSurface(runtime);
    }

    /// <summary>
    /// 离开 Super 表面（点工作区会话 / 切工作区）：草稿、滚动与页头状态写回 Super 运行时。
    /// 必须在输入栏被换回工作区会话之前调用。
    /// </summary>
    internal void DeactivateSuperSurface()
    {
        if (!_superSurfaceActive) return;
        // 离开 Super 表面前先把合并尾追加按 Super 为活动会话落完。
        Stream.FlushPendingAppends();
        if (_superRuntime is { } leavingSuper) Stream.ForgetUnreadPendingFor(leavingSuper);
        _superSurfaceActive = false;
        // 历史浮层属于 Super 表面：离开时收起，回到工作区不再显示 Super 的归档列表。
        SuperHistoryOpen = false;
        if (_superRuntime is { } runtime)
        {
            CaptureLeavingState(runtime);
            runtime.TrimInactive();
        }
        OnPropertyChanged(nameof(IsSuperSurface));
        ToggleHistoryCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(IsSuperBusy));
        OnPropertyChanged(nameof(ComposerInputEnabled));
        OnPropertyChanged(nameof(ComposerPlaceholderText));
        SyncNavEntries();
        SendCommand.NotifyCanExecuteChanged();
    }

    /// <summary>首次进入 Super 表面时创建运行时：没有 ACP 连接，但有自己的草稿 / 队列 / 行预算。</summary>
    private SessionRuntime CreateSuperRuntime()
    {
        var models = SuperagentModelCatalog.Load();
        var selected = SuperagentModelCatalog.TryGet(SuperagentPolicy.Read().ModelKey ?? "")
                       ?? models.FirstOrDefault();
        return new SessionRuntime(_ui)
        {
            LocalId = SuperLocalId,
            IsSuperagent = true,
            Title = SuperTitle,
            // 没有进程租约：用单会话常量作为独立字节上限，行预算 / 落盘路径照常生效。
            StandaloneByteBudget = SessionMemoryBudget.PerSessionReservedBytes,
            EffortId = SuperagentReasoningEfforts.NormalizeId(SuperagentPolicy.Read().EffortId),
            ModelName = selected?.DisplayName ?? "",
            ContextWindowTokens = selected?.ContextWindow,
            StatusPill = "Ready",
            StatusText = models.Count == 0 ? "Model not configured" : "Global session",
            StatusState = "ready",
        };
    }

    /// <summary>把中栏与输入栏投影到 Super 运行时（与 <c>ActivateSession</c> 切会话同口径）。</summary>
    private void ShowSuperSurface(SessionRuntime runtime)
    {
        _superSurfaceActive = true;
        Stream.ForgetUnreadPendingExcept(runtime);
        Services.StartTrace.Mark($"super.activate local={runtime.LocalId}");
        _session = null;

        // 草稿 / 待发图片 / 浮层按表面换：重新点开时恢复上次的草稿与浏览位置。
        SuperSurfaceRouting.EnterComposer(Composer, runtime);
        PaletteOpen = false;
        // 工作区历史浮层不属于 Super 表面：进来先收起，避免两套历史同屏。
        HistoryOpen = false;
        HistoryWorkerId = null;
        if (GoalOpen) GoalOpen = false;
        OnPropertyChanged(nameof(HasSession));
        OnPropertyChanged(nameof(IsSuperSurface));
        ToggleHistoryCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(IsSuperBusy));
        OnPropertyChanged(nameof(SuperagentReady));
        OnPropertyChanged(nameof(ComposerInputEnabled));
        OnPropertyChanged(nameof(ComposerPlaceholderText));
        Composer.ResetLiveUsageGate();
        Composer.SetContextWindow(runtime.ContextWindowTokens);
        SetTurnUsage(runtime.TurnUsage);
        Composer.AdoptQueue(runtime.Queue);
        PlanEntries = runtime.PlanEntries;
        PlanSummary = runtime.PlanSummary;
        OnPropertyChanged(nameof(Rows));
        OnPropertyChanged(nameof(DisplayRows));
        OnPropertyChanged(nameof(IsTranscriptEmpty));
        NotifyEarlierChanged();
        NotifyGoalChanged();
        NotifyOrchestratorPanel();
        SessionText = runtime.LocalId;
        ActiveSessionTitle = runtime.Title;
        ApplyRuntimeStatus(runtime);
        // 模型菜单来源按表面切换：Super 用模型目录的显示名，选择写回 agents.json 的 superagent.model。
        ModelText = runtime.ModelName;
        Composer.ReplaceModels(SuperModelInfos(), runtime);
        // 命令表由 Super 会话发布（与 ACP 的 available_commands_update 同一契约）：
        // 进表面时投影一次，输入栏面板与 Ctrl+K 面板读的都是这份 runtime.Commands。
        runtime.Commands.Clear();
        if (_superSession is { } superSession)
            foreach (var command in superSession.AvailableCommands)
                runtime.Commands.Add(new CommandItem(command.Name, command.Description, "agent"));
        ProjectCommands(runtime.Commands);
        RefreshTrajectory();
        SuperSurfaceRouting.MarkSeen(runtime);
        OnPropertyChanged(nameof(SuperagentUnread));
        OnPropertyChanged(nameof(HasSuperagentUnread));
        UnreadCount = 0;
        // 未读在 MarkSeen 时清零：导航清单必须在清零之后同步，否则入口角标会滞留到下一次状态变化。
        SyncNavEntries();
        // 滚动位置随表面恢复；草稿 / 待发图片由 SuperSurfaceRouting.EnterComposer 换，页头由 ApplyRuntimeStatus 投影。
        AtBottom = SuperSurfaceRouting.Restore(runtime).AtBottom;
        SendCommand.NotifyCanExecuteChanged();
        RefreshSessionTabs();
        UpdateReplayBanner();
        SessionViewChanged?.Invoke(runtime);
    }

    /// <summary>
    /// 「新会话」的上下文分流：Super 表面开一段新的全局 Super 对话；工作区表面沿用原来的建会话。
    /// 导航「新建会话」/ 页头 / Ctrl+N 共用这一处，类型只由当前 Chat 表面决定。
    /// </summary>
    internal async Task NewSessionInContextAsync()
    {
        if (!_superSurfaceActive)
        {
            await CreateSessionAsync(null).ConfigureAwait(true);
            return;
        }
        await StartSuperagentConversationAsync().ConfigureAwait(true);
    }

    /// <summary>Super 表面「新会话」：仍是同一个全局 Super 会话，换一段空对话；不碰工作区与会话列表。</summary>
    private async Task StartSuperagentConversationAsync()
    {
        var runtime = EnsureSuperRuntime();
        if (_superSession is not { } session)
        {
            ShowSuperSurface(runtime);
            return;
        }
        if (!await session.StartNewConversationAsync().ConfigureAwait(true))
        {
            ShowToast("The Super agent turn is still running; try a new session later");
            return;
        }
        // 投影到中栏 / 输入栏：行已清空、草稿已清，输入框可立即发首条消息。
        ShowSuperSurface(runtime);
        AddLog("Super agent 已开始新建会话", "superagent");
    }

    /// <summary>Super 发送入口：真实用户回合，由 <see cref="SuperagentSession"/> 消费。返回是否开了回合。</summary>
    private async Task<bool> SendSuperagentAsync(string text, IReadOnlyList<ImageAttachment>? images = null)
    {
        if (_superSession is not { } session) return false;
        if (!session.Available)
        {
            ShowToast("Super agent model is not configured: check the model and key in ~/.grok/config.toml or .dsh/settings.yaml");
            return false;
        }
        // 附件与工作区会话同一口径：图片进 Super 的多模态 message（Anthropic image 块），发送后清空待发队列。
        if (Composer.HasPendingImages) Composer.ClearPendingImages();
        InputText = "";
        if (_superRuntime is { } runtime) runtime.DraftText = "";
        // 用户亲自发消息的清零由 SuperagentSession 在开回合时回调 _superAutoContinue（见 EnsureSuperRuntime）。
        return await session.SendAsync(text, images).ConfigureAwait(true);
    }

    /// <summary>Super 模型菜单的数据源：目录项映射成 ACP 模型条目（只用于显示名与选中回读）。</summary>
    private static IReadOnlyList<GrokModelInfo> SuperModelInfos()
    {
        var models = SuperagentModelCatalog.Load();
        var list = new List<GrokModelInfo>(models.Count);
        foreach (var model in models)
        {
            list.Add(new GrokModelInfo(
                ModelId: model.Key,
                Name: model.DisplayName,
                Description: null,
                TotalContextTokens: model.ContextWindow,
                AgentType: null,
                SupportsReasoningEffort: false,
                ReasoningEffort: null,
                Efforts: [],
                ContextWindows: []));
        }
        return list;
    }

    /// <summary>Super 表面模型菜单切换：写 <c>superagent.model</c>（存目录项 <c>Key</c>），下一轮生效。</summary>
    private void ApplySuperModel(string displayName)
    {
        var model = SuperagentModelCatalog.Load().FirstOrDefault(m =>
            string.Equals(m.DisplayName, displayName, StringComparison.Ordinal) ||
            string.Equals(m.Key, displayName, StringComparison.Ordinal));
        if (model is null)
        {
            ShowToast("The Super agent model catalog does not contain that model");
            return;
        }

        var saved = SuperagentPolicy.SaveModel(model.Key);
        _superSession?.RefreshModel();
        if (_superRuntime is { } runtime)
        {
            runtime.ModelName = model.DisplayName;
            runtime.ContextWindowTokens = model.ContextWindow;
            runtime.StatusText = _superSession is { Available: false }
                ? "Super agent · model not configured"
                : "Super agent · " + model.DisplayName;
            if (ReferenceEquals(ChatSurface, runtime))
            {
                ModelText = model.DisplayName;
                Composer.SetContextWindow(model.ContextWindow);
            }
        }
        OnPropertyChanged(nameof(SuperagentReady));
        OnPropertyChanged(nameof(ComposerInputEnabled));
        OnPropertyChanged(nameof(ComposerPlaceholderText));
        SendCommand.NotifyCanExecuteChanged();
        ShowToast(saved
            ? $"Super agent model switched to {model.DisplayName} (applies to the next turn)"
            : $"Super agent model switched to {model.DisplayName} (config not saved; the old value may return after restart)");
    }

    // ───────────────────────────── ISuperagentToolHost ─────────────────────────────

    IUiDispatcher ISuperagentToolHost.Ui => _ui;

    IReadOnlyList<SuperagentWorkspaceInfo> ISuperagentToolHost.SuperagentListWorkspaces()
    {
        var rows = Workspaces;
        var list = new List<SuperagentWorkspaceInfo>(rows.Count);
        foreach (var row in rows)
        {
            var state = Host?.Residents.TryGetValue(row.Path, out var resident) == true ? resident : null;
            list.Add(new SuperagentWorkspaceInfo(
                row.Path,
                row.DisplayName,
                string.Equals(WorkspaceLauncher.Normalize(_state.Cwd), WorkspaceLauncher.Normalize(row.Path), StringComparison.OrdinalIgnoreCase),
                state?.Sessions.Any(s => s.Busy) == true,
                state?.Sessions.Count ?? 0));
        }
        return list;
    }

    string? ISuperagentToolHost.SuperagentResolveWorkspace(string workspace)
    {
        if (string.IsNullOrWhiteSpace(workspace)) return null;
        var wanted = workspace.Trim();
        foreach (var row in Workspaces)
        {
            var full = WorkspaceLauncher.Normalize(row.Path);
            if (full is null) continue;
            if (string.Equals(full, WorkspaceLauncher.Normalize(wanted), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(row.DisplayName, wanted, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(WorkspaceLauncher.NameOf(new WorkspaceEntry { Path = full }), wanted,
                    StringComparison.OrdinalIgnoreCase))
                return full;
        }
        // 驻留但不在注册表里的工作区（外部打开过）：以驻留键兜底。
        if (Host?.Residents.Keys.FirstOrDefault(key =>
                string.Equals(key, WorkspaceLauncher.Normalize(wanted), StringComparison.OrdinalIgnoreCase)) is { } resident)
            return resident;
        return null;
    }

    async Task<SuperagentWorkspaceInfo?> ISuperagentToolHost.SuperagentEnterWorkspaceAsync(string workspace)
    {
        if (((ISuperagentToolHost)this).SuperagentResolveWorkspace(workspace) is not { } path) return null;
        if (!string.Equals(WorkspaceLauncher.Normalize(_state.Cwd), path, StringComparison.OrdinalIgnoreCase))
        {
            if (Host is not { } host) return null;
            WorkspaceLauncher.Remember(path);
            var state = host.Ensure(path);
            AttachWorkspace(state);
            host.SetActive(state);
        }
        return WorkspaceInfoOf(path);
    }

    bool ISuperagentToolHost.SuperagentCanCreateSession => _superCreateSessionCount < 1;

    void ISuperagentToolHost.SuperagentResetCreateLimit() => _superCreateSessionCount = 0;

    string? ISuperagentToolHost.SuperagentLatestUserText => _superSession?.LastUserText;

    async Task<SuperagentSessionDispatch> ISuperagentToolHost.SuperagentCreateSessionAsync(
        string workspace, string task, string? todoId)
    {
        // 每轮最多 1 个（§1）：工具与 coax_do("session.create") 都从这里过。
        if (_superCreateSessionCount >= 1)
        {
            AddLog("Super agent 本轮已创建过会话：限额 1 个/轮，请等本轮结束或用户发新消息", "superagent");
            return new SuperagentSessionDispatch(null, "LIMIT_CREATE_SESSION", "一轮最多创建 1 个会话");
        }
        if (((ISuperagentToolHost)this).SuperagentResolveWorkspace(workspace) is not { } path)
            return new SuperagentSessionDispatch(null, "WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);
        // 认领按目标工作区自己的队列判定（进入工作区之前），失败即返回，不接管自动驾驶会话。
        return await CreateBoundSessionAsync(path, task, todoId).ConfigureAwait(true);
    }

    private async Task<SuperagentSessionDispatch> CreateBoundSessionAsync(string path, string task, string? todoId)
    {
        var store = TodoStoreFor(path);
        TodoItem? claimedTodo = null;
        if (!string.IsNullOrWhiteSpace(todoId))
        {
            var claim = SuperagentBoundTodoLifecycle.Claim(store, todoId, OtherTodoStores(path));
            if (claim.Item is not { } item)
                return new SuperagentSessionDispatch(null, claim.ErrorCode, claim.Message);
            claimedTodo = item;
        }

        // 目标工作区按需建驻留状态（运行时由建会话时的 EnsureServicesStarted 一并建）；不切当前视图。
        if (!string.Equals(WorkspaceLauncher.Normalize(_state.Cwd), path, StringComparison.OrdinalIgnoreCase))
            WorkspaceLauncher.Remember(path);
        if (WorkspaceStateFor(path, create: true) is not { } state)
        {
            if (claimedTodo is not null) SuperagentBoundTodoLifecycle.Rollback(store, claimedTodo.Id);
            return new SuperagentSessionDispatch(null, "WORKSPACE_NOT_FOUND", "工作区不可进入：" + path);
        }

        var title = TruncateTitle(task);
        // 后台工作区不在前台：CreateAsync 的 autoRunPrompt 闸门（host.IsActive）不会放行，
        // 因此建好会话后自己发首回合。
        var runtime = await SessionController.CreateAsync(SessionHost, state,
            loadSessionId: null, title: title,
            sessionControllers: _sessionControllers).ConfigureAwait(true);
        if (runtime is null)
        {
            // 认领后建会话失败：回滚到 Paused，绝不留下 Running。
            if (claimedTodo is not null) SuperagentBoundTodoLifecycle.Rollback(store, claimedTodo.Id);
            return new SuperagentSessionDispatch(null, "SESSION_CREATE_FAILED",
                "会话未创建（额度已满或 agent 启动失败）");
        }

        _superCreateSessionCount++;
        try
        {
            await runtime.Controller!.SendAsync(task.Trim()).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AddLog($"派发会话首回合发送失败（{runtime.LocalId}）：{ex.Message}", "superagent");
        }
        if (claimedTodo is not null)
        {
            runtime.BoundTodoId = claimedTodo.Id;
            // 首回合已经结束：立刻按「回合结束」口径回收一次，条目不能停在 Running。
            // 后续 OnTurnEnded 看到 BoundTodoId=null 不再回收（幂等）。
            ReclaimBoundTodo(runtime);
        }
        var created = new SuperagentCreatedSessionInfo(
            runtime.SessionId, runtime.LocalId, runtime.TrajectoryTitle, path,
            claimedTodo?.Id, claimedTodo is not null);
        // 派发会话跟踪：每个助手回合结束开 5 分钟观察窗（结果回报）。
        TrackDispatchedSession(state, runtime, title);
        if (_superRuntime is { } super && !super.Replaying)
        {
            var workspaceLabel = WorkspaceLauncher.DisplayName(path);
            super.Rows.Add(new SystemRow(claimedTodo is not null
                ? $"Created: {workspaceLabel} · {created.Title} ({created.LocalId}, runs TODO {claimedTodo.ShortId})"
                : $"Created: {workspaceLabel} · {created.Title} ({created.LocalId})"));
        }
        return new SuperagentSessionDispatch(created, null, null);
    }

    private TodoStore TodoStoreFor(string path) =>
        Host?.Residents.TryGetValue(path, out var resident) == true
            ? resident.TodoStore
            : new TodoStore(path, log: message => AddLog(message, "superagent"));

    /// <summary>其它已知工作区的 TODO 队列：只在目标工作区找不到 id 时用于区分 WORKSPACE_MISMATCH。</summary>
    private IEnumerable<TodoStore> OtherTodoStores(string path)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { path };
        if (Host is { } host)
        {
            foreach (var (key, resident) in host.Residents)
            {
                var full = WorkspaceLauncher.Normalize(key) ?? key;
                if (seen.Add(full)) yield return resident.TodoStore;
            }
        }
        IReadOnlyList<WorkspaceEntry> entries;
        try { entries = WorkspaceLauncher.List(); }
        catch (Exception) { yield break; }
        foreach (var entry in entries)
        {
            if (WorkspaceLauncher.Normalize(entry.Path) is not { } full || !seen.Add(full)) continue;
            yield return new TodoStore(full);
        }
    }

    async Task<bool> ISuperagentToolHost.SuperagentSendMessageAsync(string sessionId, string text)
    {
        if (FindRuntime(sessionId) is not { } runtime) return false;
        if (runtime.Controller is not { } controller) return false;
        await controller.SendAsync(text).ConfigureAwait(true);
        return true;
    }

    async Task<bool> ISuperagentToolHost.SuperagentStopTurnAsync(string sessionId)
    {
        if (FindRuntime(sessionId) is not { } runtime) return false;
        if (runtime.Session is not { } session) return false;
        await session.CancelAsync().ConfigureAwait(true);
        return true;
    }

    IReadOnlyList<SuperagentRecentSessionInfo> ISuperagentToolHost.SuperagentListRecentSessions(
        string workspace, int limit)
    {
        var page = SessionDiscovery.ListSessions(workspace, null);
        // 未读数与忙标记只在已打开会话的运行时里：跨驻留工作区按会话 id 找。
        IEnumerable<SessionRuntime> sessions;
        if (Host?.Residents.TryGetValue(workspace, out var resident) == true) sessions = resident.Sessions;
        else if (string.Equals(WorkspaceLauncher.Normalize(_state.Cwd), workspace, StringComparison.OrdinalIgnoreCase))
            sessions = _state.Sessions;
        else sessions = [];
        var runtimes = sessions
            .Where(r => !string.IsNullOrEmpty(r.SessionId) || !string.IsNullOrEmpty(r.LoadingSessionId))
            .ToList();
        return page.Sessions
            .Take(Math.Clamp(limit, 1, 20))
            .Select(s =>
            {
                var runtime = runtimes.FirstOrDefault(r =>
                    string.Equals(r.SessionId, s.SessionId, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(r.LoadingSessionId, s.SessionId, StringComparison.OrdinalIgnoreCase));
                var busy = runtime?.Busy == true;
                var unread = runtime?.Unread ?? 0;
                return new SuperagentRecentSessionInfo(
                    s.SessionId,
                    string.IsNullOrWhiteSpace(s.Title) ? s.SessionId : s.Title,
                    DateTimeOffset.TryParse(s.UpdatedAt ?? s.CreatedAt, out var at) ? at : DateTimeOffset.MinValue,
                    busy,
                    unread,
                    busy ? "running" : unread > 0 ? "unread" : "idle");
            })
            .ToList();
    }

    IReadOnlyList<SuperagentTodoInfo> ISuperagentToolHost.SuperagentListTodos(
        string workspace, string status, int limit)
    {
        var store = new TodoStore(workspace, log: message => AddLog(message, "superagent"));
        var snapshot = store.Load();
        if (snapshot.LoadError is not null)
        {
            AddLog("TODO 队列不可用：" + snapshot.LoadError, "superagent");
            return [];
        }

        var includeAll = string.Equals(status, "all", StringComparison.OrdinalIgnoreCase);
        TodoStatus? wanted = null;
        if (!includeAll && !string.Equals(status, "needs-you", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var candidate in Enum.GetValues<TodoStatus>())
            {
                if (string.Equals(candidate.ToString(), status, StringComparison.OrdinalIgnoreCase))
                {
                    wanted = candidate;
                    break;
                }
            }
            if (wanted is null) return [];
        }

        return snapshot.Items
            .Where(item => includeAll
                || (wanted is { } single ? item.Status == single : TodoNeedsYou.IsNeedsYou(item.Status)))
            .OrderBy(item => item.Status is TodoStatus.Done ? 1 : 0)
            .ThenBy(item => item.Order)
            .ThenBy(item => item.CreatedAt)
            .Take(Math.Clamp(limit, 1, SuperagentTools.MaxTodos))
            .Select(item => new SuperagentTodoInfo(
                item.Id, item.EffectiveTitle, item.Status.ToString().ToLowerInvariant(),
                item.UpdatedAt, item.BlockedReason))
            .ToList();
    }

    SuperagentTodoWriteResult ISuperagentToolHost.SuperagentCreateTodo(string workspace, string title, string body,
        string? acceptance, IReadOnlyList<TodoCheck>? checks, int? order)
    {
        if (((ISuperagentToolHost)this).SuperagentResolveWorkspace(workspace) is not { } path)
            return new(null, "WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);
        var store = Host?.Residents.TryGetValue(path, out var resident) == true
            ? resident.TodoStore
            : new TodoStore(path, log: message => AddLog(message, "superagent"));
        var settings = TodoPolicy.Read();
        var snapshot = store.Load();
        if (snapshot.LoadError is not null)
            return new(null, "TODO_WRITE_FAILED", "TODO 队列不可读：" + snapshot.LoadError);
        if (snapshot.Items.Count(item => item.Status == TodoStatus.Pending) >= settings.MaxPendingItems)
            return new(null, "TODO_LIMIT", $"待做条目已达上限 {settings.MaxPendingItems}");
        var orderValue = order ?? snapshot.Items
            .Where(item => item.Status == TodoStatus.Pending)
            .Select(item => item.Order)
            .DefaultIfEmpty(0)
            .Max() + 1;
        if (!store.AddTodo(title, body, acceptance, checks, orderValue, TodoOrigin.Agent,
                out var created, out var error) || created is null)
        {
            var code = error?.Contains("limit", StringComparison.OrdinalIgnoreCase) == true ? "TODO_LIMIT" : "TODO_WRITE_FAILED";
            return new(null, code, error ?? "写入失败");
        }
        return new(new SuperagentTodoCreatedInfo(
            created.Id, created.EffectiveTitle, created.Status.ToString().ToLowerInvariant(),
            created.Order, created.BodyTruncated), null, null);
    }

    IReadOnlyList<CronJob> ISuperagentToolHost.SuperagentListAutomations() => AutomationService.AllJobs;

    SuperagentAutomationWriteResult ISuperagentToolHost.SuperagentCreateAutomation(string workspace, string id,
        string name, string prompt, string trigger, string cron, bool enabled, IReadOnlyList<string>? channels,
        CronJobAction? action, SuperagentAutomationFields? fields)
    {
        string path;
        if (AutomationService.IsSuperTarget(workspace)) path = AutomationService.SuperTarget;
        else if (AutomationService.IsAllWorkspacesTarget(workspace)) path = AutomationService.AllWorkspacesTarget;
        else if (AutomationService.IsControlTarget(workspace)) path = AutomationService.ControlTarget;
        else if (((ISuperagentToolHost)this).SuperagentResolveWorkspace(workspace) is { } resolved) path = resolved;
        else return new(null, "WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);
        try
        {
            // 渠道随作业落盘；空数组 = 不推送，"*"/"@all" = 全部启用渠道。可选字段由命令面透传，省略即服务默认值。
            var job = AutomationService.UpsertJob(id, name, cron, prompt, path, enabled,
                fields?.Precheck, fields?.ReuseSession ?? false, fields?.MissedRunGraceMinutes ?? 0,
                trigger: trigger, task: fields?.Task, script: fields?.Script, input: fields?.Input ?? "",
                channels: channels, runAgent: fields?.RunAgent ?? false,
                agentPrompt: fields?.AgentPrompt, agentTimeoutMs: fields?.AgentTimeoutMs, action: action);
            return new(job, null, null);
        }
        catch (Exception ex)
        {
            AddLog("Super agent 写入自动化失败：" + ex.Message, "superagent");
            return new(null, "AUTOMATION_WRITE_FAILED", ex.Message);
        }
    }

    private SessionRuntime? FindRuntime(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return null;
        IEnumerable<SessionRuntime> sessions = Host is { } host
            ? host.Residents.Values.SelectMany(state => state.Sessions)
            : _state.Sessions;
        return sessions.FirstOrDefault(r =>
            string.Equals(r.SessionId, sessionId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(r.LocalId, sessionId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(r.LoadingSessionId, sessionId, StringComparison.OrdinalIgnoreCase));
    }

    private SuperagentWorkspaceInfo WorkspaceInfoOf(string path)
    {
        var row = Workspaces.FirstOrDefault(r =>
            string.Equals(WorkspaceLauncher.Normalize(r.Path), path, StringComparison.OrdinalIgnoreCase));
        var state = Host?.Residents.TryGetValue(path, out var resident) == true ? resident : null;
        return new SuperagentWorkspaceInfo(
            path,
            row?.DisplayName ?? Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar)),
            string.Equals(WorkspaceLauncher.Normalize(_state.Cwd), path, StringComparison.OrdinalIgnoreCase),
            state?.Sessions.Any(s => s.Busy) == true,
            state?.Sessions.Count ?? 0);
    }

    private static string TruncateTitle(string prompt)
    {
        var line = prompt.Replace('\r', ' ').Split('\n', 2)[0].Trim();
        if (line.Length == 0) return "Session dispatched by Super";
        return line.Length <= SuperSessionTitleChars ? line : line[..SuperSessionTitleChars] + "…";
    }
}
