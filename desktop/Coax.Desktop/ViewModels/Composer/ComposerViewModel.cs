using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Coax.Acp;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Agent;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// Composer（输入卡）对外部的依赖（plan §2.3 ComposerViewModel）：会话、目录、待发图片与
/// 窗口侧浮层 / 命令的可执行性都经这里，子 VM 不直接持有窗口 VM。
/// </summary>
public interface IComposerHost
{
    string Cwd { get; }

    bool IsBusy { get; }

    /// <summary>工作区状态恢复期间为 true：程序化赋值不回写 draft、不展开命令面板。</summary>
    bool IsApplyingState { get; }

    SessionRuntime? ActiveSession { get; }

    /// <summary>中栏表面是否是 Super 全局会话（模型菜单与推理强度按表面切换）。</summary>
    bool IsSuperSurface { get; }

    /// <summary>
    /// 当前表面的命令集是否由本机执行：true 时面板不随回合忙碌收起，选中后交给宿主执行、不插入文本；
    /// ACP 表面为 false，保持「选中插入文本、交给 agent 解析」的原口径。
    /// </summary>
    bool SurfaceCommandsRunLocally { get; }

    /// <summary>
    /// 把选中的斜杠命令交给当前表面执行；返回 true 表示命令已由本机接管（不再插入文本）。
    /// ACP 表面返回 false，由 composer 走插入文本。
    /// </summary>
    bool TryExecuteSurfaceCommand(string name);

    /// <summary>Super 表面当前选中的模型显示名；ACP 表面为 null。</summary>
    string? SuperModelName { get; }

    /// <summary>Agent 表面切换模型：写 <c>agent.model</c>，下一轮生效。</summary>
    void ApplySuperModel(string displayName);

    /// <summary>活动会话的 ACP 连接（模型 / 命令清单 / 输入历史都从它读）。</summary>
    GrokSession? Session { get; }

    /// <summary>当前投影目标的用量节流门（回放目标优先）；无会话时子 VM 用自己的兜底。</summary>
    ContextBudget.LiveUsageGate? LiveUsageGate { get; }

    /// <summary>没有活动会话时的待发图片队列（有会话时用 <see cref="SessionRuntime.PendingImages"/>）。</summary>
    ObservableCollection<ImageAttachment> IdleImages { get; }

    IReadOnlyList<SessionRuntime> SessionRuntimes { get; }

    void Post(Action action);

    void PostLoaded(Action action);

    void ShowToast(string text);

    void AddLog(string text, string category);

    /// <summary>页头 / 状态快照里的当前模型文案（窗口持有 ModelText 绑定）。</summary>
    void SetModelText(string value);

    /// <summary>输入变化：草稿按会话回写、slash 命令面板随 “/” 自动展开 / 收起。</summary>
    void OnComposerTextChanged(string value);

    /// <summary>发送键可执行性（CanSend 变化时窗口要通知 SendCommand）。</summary>
    void NotifyCanSendChanged();
}

/// <summary>
/// 中栏输入卡（plan §2.3 / Phase 3 第 3 步）：输入与历史、附件与图片、模型 / 推理强度下拉、
/// 排队消息、@ 文件提及、上下文用量环，以及 F2 的 diff 行内评论队列。
/// 窗口 VM 保留同名转发属性 / 命令，AXAML 绑定与探针读取路径不变。
/// </summary>
public sealed partial class ComposerViewModel : ObservableObject
{
    private readonly IComposerHost _host;

    public ComposerViewModel(IComposerHost host)
    {
        _host = host;
        ContextPanel.Update(null, ContextBudget.ResolveWindow(null, null));
    }

    /// <summary>hover 详细面板的数据源；环与面板共用 <see cref="_turnUsage"/>。</summary>
    public ContextUsagePanelViewModel ContextPanel { get; } = new();

    partial void OnInputTextChanged(string value)
    {
        // 草稿同步、slash 面板与发送键状态在窗口侧收口；本 VM 只维护自己的提及浮层。
        _host.OnComposerTextChanged(value);
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(HasDraft));
        _host.NotifyCanSendChanged();
        RefreshSlashCommands();
        RefreshMentions(value);
        RefreshPathPreviews(value);
    }

    /// <summary>当前会话的模型文案（不再落窗口字段：模型元信息以会话为准）。</summary>
    private string ModelText => _host.ActiveSession?.ModelName ?? "";

    /// <summary>当前投影目标的用量节流门；没有会话时用窗口级兜底。</summary>
    private ContextBudget.LiveUsageGate LiveGate => _host.LiveUsageGate ?? _defaultLiveUsageGate;

    // ── 工作区状态往返（与 DetailsTabsViewModel.RestoreFrom / SaveTo 同一契约） ──

    public void RestoreFrom(WorkspaceState s)
    {
#pragma warning disable MVVMTK0034 // 恢复状态直写后备字段：走 setter 会触发草稿回写与面板展开
        _inputText = s.ActiveSession?.DraftText ?? s.InputText;
        _selectedModel = s.SelectedModel;
        _selectedReasoningEffort = s.SelectedReasoningEffort;
        _effortId = s.ActiveSession?.EffortId ?? s.EffortId;
        _composerCompact = s.ComposerCompact;
        _mentionOpen = false;
        ResetSlashState();
        _mentionSeq = s.MentionSeq;
        _turnTokens = s.TurnTokens;
#pragma warning restore MVVMTK0034
        OnPropertyChanged(nameof(InputText));
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(HasDraft));
        OnPropertyChanged(nameof(SelectedModel));
        OnPropertyChanged(nameof(SelectedReasoningEffort));
        OnPropertyChanged(nameof(ComposerCompact));
        OnPropertyChanged(nameof(MentionOpen));
        OnPropertyChanged(nameof(SlashOpen));
        OnPropertyChanged(nameof(PendingImages));
        OnPropertyChanged(nameof(HasPendingImages));
        OnPropertyChanged(nameof(ImageCountText));
        RefreshPathPreviews(InputText);
    }

    public void SaveTo(WorkspaceState s)
    {
        s.InputText = InputText;
        s.SelectedModel = SelectedModel;
        s.SelectedReasoningEffort = SelectedReasoningEffort;
        s.ComposerCompact = ComposerCompact;
        s.MentionOpen = MentionOpen;
        s.MentionSeq = _mentionSeq;
        s.TurnTokens = _turnTokens;
    }

    // ── 会话 / 工作区切换的镜像（窗口在切换关键路径上调用） ──

    /// <summary>切换活动会话：输入、待发图片、排队条与输入历史都换成目标会话自己的。</summary>
    public void SwitchToSession(SessionRuntime? runtime)
    {
        InputText = runtime?.DraftText ?? "";
        if (MentionOpen) MentionOpen = false;
        CloseSlash();
        OnPropertyChanged(nameof(PendingImages));
        OnPropertyChanged(nameof(HasPendingImages));
        OnPropertyChanged(nameof(ImageCountText));
        OnPropertyChanged(nameof(CanSend));
        _host.NotifyCanSendChanged();
        // 切会话只退出浏览态；条目本身留在各自会话上（不再清空 = 本会话历史）。
        InputHistory.Reset();
        AdoptQueue(runtime?.Queue);
    }

    /// <summary>排队条换成给定会话的队列；null 表示空队列（无活动会话）。</summary>
    public void AdoptQueue(ObservableCollection<QueuedMessage>? queue)
    {
        QueuedMessages = queue ?? new ObservableCollection<QueuedMessage>();
        RefreshQueued();
    }

    public void ClearQueue() => AdoptQueue(null);

    /// <summary>会话切换 / 模型清单变化：重填下拉并按会话当前模型落一次选中。</summary>
    public void ReplaceModels(IReadOnlyList<GrokModelInfo> models, SessionRuntime? runtime)
    {
        Models.Clear();
        foreach (var m in models)
        {
            var name = m.Name ?? m.ModelId;
            if (!Models.Contains(name)) Models.Add(name);
        }
        if (runtime is not null)
        {
            if (runtime.ModelName.Length > 0) _host.SetModelText(runtime.ModelName);
            _effortId = runtime.EffortId;
        }
        SyncModelMeta();
        EnsureModelSelected();
    }

    public void ClearModels()
    {
        Models.Clear();
        ReasoningEfforts.Clear();
        _effortIds.Clear();
        HasReasoningEffort = false;
    }

    /// <summary>ItemsSource 重建后控件只接受「清空再落位」：排到布局之后再推一次。</summary>
    public void ScheduleReplayModelSelection(SessionRuntime runtime) => _host.PostLoaded(() =>
    {
        if (ReferenceEquals(runtime, _host.ActiveSession)) ReplayModelSelection();
    });

    public void ResetLiveUsageGate() => LiveGate.ResetForTurn();

    internal bool TryAcceptLiveUsage(string node, long total, long nowMs) => LiveGate.TryAccept(node, total, nowMs);

    // ── 上下文用量（ContextDonut；弧的几何仍留在窗口侧，子 VM 不引 UI 框架） ──

    internal ContextUsage? TurnUsage => _turnUsage;

    /// <summary>当前会话生效的推理强度 id（启动参数与镜像共用）。</summary>
    internal string? EffortId => _effortId;


    /// <summary>@ 文件提及候选。</summary>
    public ObservableCollection<MentionHit> MentionHits { get; } = [];

    /// <summary>@ 提及浮层的键盘选中项（-1 = 无）。</summary>
    public int MentionIndex { get; private set; } = -1;

    [ObservableProperty]
    private bool _mentionOpen;

    [ObservableProperty]
    private string _inputText = "";

    /// <summary>
    /// composer 的 ↑/↓ 历史回合输入（ChatACP <c>Composer.tsx</c> C17 语义）：
    /// 发送被接受（含忙碌 FIFO 入队）时入栈，切会话退出浏览态。
    /// <para>
    /// 历史挂在会话上（<see cref="SessionRuntime.InputHistory"/>），因此「本会话」语义成立
    /// （dsh 0.2.3-alpha.1）；没有活动会话时用一份兜底实例，保证窗口级调用方不会拿到 null。
    /// 工作台响应卡（Worker composer）用独立的一份，两张输入卡的回合不互相串。
    /// </para>
    /// </summary>
    public InputHistory InputHistory => _host.ActiveSession?.InputHistory ?? _fallbackInputHistory;

    private readonly InputHistory _fallbackInputHistory = new();

    /// <summary>Worker 响应卡的历史：与主 Chat 分开，避免 ↑ 取到另一张卡的回合。</summary>
    public InputHistory WorkerInputHistory { get; } = new();


    /// <summary>nx `disabled={!draft.trim() &amp;&amp; images.length === 0}`：空输入时发送键压暗。</summary>
    public bool CanSend => !string.IsNullOrWhiteSpace(InputText) || PendingImages.Count > 0;

    /// <summary>发送键提示：busy 时语义变为「排队」（dsh 排队消息 / ChatACP dequeueSend 行为）。</summary>
    public string SendTip => _host.IsBusy ? "Queued (sends automatically after this turn)" : "Send (Enter; Shift+Enter for a new line)";

    /// <summary>草稿是否非空（nx `:has(.composer-input:not(:placeholder-shown))`）：发送键据此描 accent 环。</summary>
    public bool HasDraft => !string.IsNullOrWhiteSpace(InputText);


    public ObservableCollection<string> Models { get; } = [];


    /// <summary>
    /// 当前模型的推理强度可选项（显示用标签，对应 ACP <c>reasoning_effort</c> 的字符串 id）。
    /// 模型不声明 <c>supportsReasoningEffort</c> 时为空，composer 上整组控件隐藏。
    /// </summary>
    public ObservableCollection<string> ReasoningEfforts { get; } = [];


    // ───────────────────────── 模型（composer 工具条的下拉） ─────────────────────────

    [ObservableProperty]
    private string? _selectedModel;

    /// <summary>当前模型是否声明了推理强度取值域（决定 composer 上 REASONING EFFORT 那组是否显示）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEffortLabel))]
    [NotifyPropertyChangedFor(nameof(ComposerShowEffortGroup))]
    [NotifyPropertyChangedFor(nameof(ComposerFoldEffort))]
    [NotifyPropertyChangedFor(nameof(HasComposerFoldedConfig))]
    [NotifyPropertyChangedFor(nameof(ComposerFoldedConfigCount))]
    private bool _hasReasoningEffort;

    /// <summary>
    /// 中栏窄到放不下两个微标签时收起标签，只留下拉（dsh 的工具条本来就只有下拉）。
    /// 由 MainWindow 按输入卡实际宽度设置；默认 false，宽栏保持 MODEL / REASONING EFFORT 文案。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowModelLabel))]
    [NotifyPropertyChangedFor(nameof(ShowEffortLabel))]
    [NotifyPropertyChangedFor(nameof(ComposerShowEffortGroup))]
    private bool _composerCompact;

    // ── 主输入卡的选择器退让（与 worker 卡同一套 `.config-more-btn` / `.config-drawer` 语义）──
    // 中栏 436 宽时两个下拉连微标签都排不下一行：先收标签，再把尾部的组折进卡片内的「更多」抽屉，
    // 不让 ComboBox 被压成只剩一个箭头。

    /// <summary>MODEL 组是否直接排在工具条上；false 时它只在「更多」抽屉里出现。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowModelLabel))]
    [NotifyPropertyChangedFor(nameof(ComposerFoldModel))]
    [NotifyPropertyChangedFor(nameof(HasComposerFoldedConfig))]
    [NotifyPropertyChangedFor(nameof(ComposerFoldedConfigCount))]
    private bool _composerModelInline = true;

    /// <summary>REASONING EFFORT 组是否直接排在工具条上；false 时它只在「更多」抽屉里出现。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEffortLabel))]
    [NotifyPropertyChangedFor(nameof(ComposerShowEffortGroup))]
    [NotifyPropertyChangedFor(nameof(ComposerFoldEffort))]
    [NotifyPropertyChangedFor(nameof(HasComposerFoldedConfig))]
    [NotifyPropertyChangedFor(nameof(ComposerFoldedConfigCount))]
    private bool _composerEffortInline = true;

    /// <summary>卡片内的「更多配置」抽屉是否展开（nx `.config-drawer`，不是系统弹出层）。</summary>
    [ObservableProperty]
    private bool _composerConfigDrawerOpen;

    /// <summary>窄中栏下隐藏 MODEL 标签（下拉本身仍在）。</summary>
    public bool ShowModelLabel => !ComposerCompact && ComposerModelInline;

    /// <summary>窄中栏下隐藏 REASONING EFFORT 标签：模型没给取值域时整组都不显示。</summary>
    public bool ShowEffortLabel => HasReasoningEffort && ComposerEffortInline && !ComposerCompact;

    public bool ComposerShowEffortGroup => HasReasoningEffort && ComposerEffortInline;

    public bool ComposerFoldModel => !ComposerModelInline;

    public bool ComposerFoldEffort => HasReasoningEffort && !ComposerEffortInline;

    /// <summary>推理强度下拉的提示：Super 走 Anthropic thinking budget，ACP 会话走 configOption。</summary>
    public string EffortTip => _host.IsSuperSurface
        ? "Reasoning effort (Coordinator · Anthropic thinking budget, applies to the next turn)"
        : "Reasoning effort (ACP session/set_config_option: reasoning_effort)";

    /// <summary>有组被折进抽屉时，工具条上出一枚「更多配置」按钮。</summary>
    public bool HasComposerFoldedConfig => ComposerFoldModel || ComposerFoldEffort;

    /// <summary>抽屉按钮上的计数（nx `.config-more-count`）。</summary>
    public int ComposerFoldedConfigCount => (ComposerFoldModel ? 1 : 0) + (ComposerFoldEffort ? 1 : 0);

    /// <summary>选中的推理强度标签；实际发给 agent 的是它对应的字符串 id。</summary>
    [ObservableProperty]
    private string? _selectedReasoningEffort;

    /// <summary>当前生效的推理强度 id（会话级，重启时经 <c>--reasoning-effort</c> 复用）。</summary>
    private string? _effortId;

    /// <summary>推理强度在会话 configOptions 里的 id（grok 为 reasoning_effort）。</summary>
    private string _effortOptionId = "reasoning_effort";

    /// <summary>下拉标签 → ACP 取值 id（configOptions 的 name/value 或模型元数据的 label/id）。</summary>
    private readonly Dictionary<string, string> _effortIds = new(StringComparer.Ordinal);

    /// <summary>抑制下拉的程序化赋值（同步取值域时不应触发一次 set_config_option）。</summary>
    private bool _effortSync;

    /// <summary>重放模型选中（清空再落位）期间，不应把中间的 null 当成用户切换模型。</summary>
    private bool _replayingModelSelection;

    partial void OnSelectedReasoningEffortChanged(string? value)
    {
        if (_host.IsApplyingState) return;
        _ = ApplyReasoningEffortAsync(value);
    }

    partial void OnSelectedModelChanged(string? value)
    {
        if (_host.IsApplyingState || _replayingModelSelection) return;
        _ = ApplyModelAsync(value);
    }

    private async Task ApplyModelAsync(string? name)
    {
        if (_host.IsSuperSurface)
        {
            // Super 没有 ACP session/set_model：选择写回 agents.json，下一轮生效（同值不重复写盘）。
            if (string.IsNullOrWhiteSpace(name) ||
                string.Equals(_host.SuperModelName, name, StringComparison.Ordinal)) return;
            _host.ApplySuperModel(name);
            return;
        }
        // 回包写回发起时那条会话：await 期间切走，不能把 A 的模型写进 B 的页头。
        var runtime = _host.ActiveSession;
        if (runtime?.Session is not { } session || session.SessionId is null || string.IsNullOrWhiteSpace(name)) return;
        var model = session.Models.FirstOrDefault(m =>
            string.Equals(m.Name, name, StringComparison.Ordinal) ||
            string.Equals(m.ModelId, name, StringComparison.Ordinal));
        if (model is null) return;
        var modelName = model.Name ?? model.ModelId;
        if (string.Equals(runtime.ModelName, modelName, StringComparison.Ordinal)) return;

        try
        {
            await session.SetModelAsync(model.ModelId).ConfigureAwait(false);
            runtime.ModelName = modelName;
            _host.Post(() =>
            {
                if (!ReferenceEquals(runtime, _host.ActiveSession)) return;
                _host.SetModelText(modelName);
                SyncModelMeta();
                _host.ShowToast($"Model switched to {modelName}");
            });
        }
        catch (Exception ex)
        {
            _host.Post(() => _host.ShowToast("Model switch failed: " + ex.Message));
        }
    }


    // ── 模型元信息与推理强度（composer 工具条的 MODEL / REASONING EFFORT）──

    /// <summary>
    /// 保证模型下拉有选中值。重建 ItemsSource（<c>Models.Clear()</c>）会把 SelectedItem 清空，
    /// 而 SelectedItem 是双向绑定，会把这个 null 回写成 <see cref="SelectedModel"/>；
    /// 因此填充完列表后必须按会话当前模型重新落一次。
    /// </summary>
    private void EnsureModelSelected()
    {
        var wanted = ResolveModelSelection();
        if (wanted.Length == 0 || string.Equals(SelectedModel, wanted, StringComparison.Ordinal)) return;
        SelectedModel = wanted;
    }

    /// <summary>按当前表面 / 会话的模型 id / 文案从 <see cref="Models"/> 里取应选中的名字；取不到用第一项。</summary>
    private string ResolveModelSelection()
    {
        if (Models.Count == 0) return "";
        if (_host.IsSuperSurface)
        {
            // Super：选中项就是模型目录里那一项的显示名（写坏的配置回落到第一项）。
            return _host.SuperModelName is { Length: > 0 } superName && Models.Contains(superName)
                ? superName
                : Models[0];
        }
        var id = _host.Session?.CurrentModelId;
        return
            _host.Session?.Models.FirstOrDefault(m => string.Equals(m.ModelId, id, StringComparison.Ordinal))?.Name
            ?? _host.Session?.Models.FirstOrDefault(m => ModelText.Length > 0 && string.Equals(m.Name, ModelText, StringComparison.Ordinal))?.Name
            ?? Models.FirstOrDefault(name => ModelText.Length > 0 && string.Equals(name, ModelText, StringComparison.Ordinal))
            ?? Models[0];
    }

    /// <summary>
    /// 重放一次下拉选中：先置空再落回目标模型。ItemsSource 重建后控件的选区要经过一次清空
    /// 才会接受同一个值（实测只补一次 PropertyChanged 会被丢弃，控件停在 index=-1）。
    /// </summary>
    private void ReplayModelSelection()
    {
        var wanted = ResolveModelSelection();
        if (wanted.Length == 0) return;
        _replayingModelSelection = true;
        try
        {
            SelectedModel = null;
            SelectedModel = wanted;
        }
        finally
        {
            _replayingModelSelection = false;
        }
    }

    /// <summary>当前模型的信息（<c>_meta</c> 里的上下文窗口与推理强度取值域）；Super 没有 ACP <c>_meta</c>。</summary>
    private GrokModelInfo? CurrentModelInfo()
    {
        if (_host.IsSuperSurface) return null;
        var models = _host.Session?.Models;
        if (models is null || models.Count == 0) return null;
        var id = _host.Session!.CurrentModelId;
        return models.FirstOrDefault(m => string.Equals(m.ModelId, id, StringComparison.Ordinal)) ?? models[0];
    }

    private static IReadOnlyList<GrokReasoningEffort> EffortsOf(GrokModelInfo? info) =>
        info?.Efforts ?? (IReadOnlyList<GrokReasoningEffort>)[];

    private static string LabelOf(GrokReasoningEffort effort) =>
        string.IsNullOrWhiteSpace(effort.Label) ? effort.Id : effort.Label!;

    /// <summary>ACP 会话配置项里的推理强度项：grok 用 <c>reasoning_effort</c>，旧 ACP 用 <c>thought_level</c> 分类。</summary>
    private static GrokConfigOption? EffortOptionOf(IReadOnlyList<GrokConfigOption> options) =>
        options.FirstOrDefault(o => string.Equals(o.Id, "reasoning_effort", StringComparison.Ordinal))
        ?? options.FirstOrDefault(o => string.Equals(o.Category, "thought_level", StringComparison.OrdinalIgnoreCase))
        ?? options.FirstOrDefault(o => string.Equals(o.Id, "thought_level", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 把推理强度取值域同步到 composer 下拉。取值域以 ACP 会话配置项为准（<c>session/new</c> 的
    /// <c>configOptions</c>，与 ChatACP 的 <c>SessionPickers</c> 同源）；模型元数据
    /// <c>_meta.reasoningEfforts</c> 只在配置项缺席时兜底 —— 桥接模型通常只报配置项。
    /// 没有取值域时整组隐藏。
    /// </summary>
    public void SyncModelMeta()
    {
        OnPropertyChanged(nameof(EffortTip));
        if (_host.IsSuperSurface)
        {
            // Super 走 Anthropic Messages：档位固定为 thinking budget 的三档，选中值持久化在
            // agents.json 的 agent.reasoningEffort，重启后从运行时 / 配置恢复。
            ReasoningEfforts.Clear();
            _effortIds.Clear();
            foreach (var effort in AgentReasoningPresets.All)
            {
                _effortIds[effort.Label] = effort.Id;
                ReasoningEfforts.Add(effort.Label);
            }
            HasReasoningEffort = true;
            var superId = AgentReasoningPresets.NormalizeId(
                _host.ActiveSession?.EffortId ?? AgentPolicy.Read().EffortId);
            _effortId = superId;
            if (_host.ActiveSession is { } superRuntime) superRuntime.EffortId = superId;
            _effortSync = true;
            SelectedReasoningEffort = AgentReasoningPresets.FromId(superId).Label;
            _effortSync = false;
            OnPropertyChanged(nameof(ContextDonutPercent));
            OnPropertyChanged(nameof(ContextDonutTitle));
            return;
        }

        var info = CurrentModelInfo();
        var option = EffortOptionOf(_host.Session?.ConfigOptions ?? []);
        var efforts = EffortsOf(info);
        ReasoningEfforts.Clear();
        _effortIds.Clear();
        string? currentId = null;
        if (option is not null && option.Options.Count > 1)
        {
            // 服务端已给出取值域：标签取 options[].name，下发用 options[].value。
            _effortOptionId = option.Id;
            foreach (var choice in option.Options)
            {
                if (string.IsNullOrWhiteSpace(choice.Value)) continue;
                var label = string.IsNullOrWhiteSpace(choice.Name) ? choice.Value : choice.Name!;
                if (_effortIds.ContainsKey(label)) continue;
                _effortIds[label] = choice.Value;
                ReasoningEfforts.Add(label);
            }
            currentId = option.CurrentValue;
        }
        else
        {
            _effortOptionId = "reasoning_effort";
            foreach (var e in efforts)
            {
                if (string.IsNullOrWhiteSpace(e.Id)) continue;
                var label = LabelOf(e);
                if (_effortIds.ContainsKey(label)) continue;
                _effortIds[label] = e.Id;
                ReasoningEfforts.Add(label);
            }
            currentId = info?.ReasoningEffort ?? efforts.FirstOrDefault(e => e.IsDefault)?.Id;
        }

        HasReasoningEffort = ReasoningEfforts.Count > 0;
        _effortId = currentId ?? _effortId
            ?? efforts.FirstOrDefault(e => e.IsDefault)?.Id
            ?? efforts.FirstOrDefault()?.Id;
        if (_host.ActiveSession is { } runtime && !string.IsNullOrWhiteSpace(_effortId)) runtime.EffortId = _effortId;
        // 会话里记的是 id（high），下拉里放的是标签（High）：按映射反查一次。
        string? selected = null;
        foreach (var (label, id) in _effortIds)
        {
            if (!string.Equals(id, _effortId, StringComparison.Ordinal)) continue;
            selected = label;
            break;
        }
        _effortSync = true;
        SelectedReasoningEffort = selected;
        _effortSync = false;
        OnPropertyChanged(nameof(ContextDonutPercent));
        OnPropertyChanged(nameof(ContextDonutTitle));
    }

    /// <summary>会话级推理强度：文档口径 <c>session/set_config_option{configId:"reasoning_effort"}</c>。</summary>
    private async Task ApplyReasoningEffortAsync(string? label)
    {
        if (_host.IsSuperSurface)
        {
            // Super 没有 ACP configOption：选择直接落 agents.json，下一轮由 AgentSession 读取。
            if (_effortSync || string.IsNullOrWhiteSpace(label)) return;
            var superEffortId = _effortIds.TryGetValue(label, out var superMapped) &&
                                !string.IsNullOrWhiteSpace(superMapped)
                ? superMapped
                : label;
            superEffortId = AgentReasoningPresets.NormalizeId(superEffortId);
            var superCurrentId = AgentReasoningPresets.NormalizeId(
                _host.ActiveSession?.EffortId ?? AgentPolicy.Read().EffortId);
            if (string.Equals(superCurrentId, superEffortId, StringComparison.Ordinal)) return;
            try
            {
                if (!AgentPolicy.SaveEffort(superEffortId))
                    _host.ShowToast("Coordinator reasoning effort not saved: failed to write agents.json");
            }
            catch (Exception ex)
            {
                _host.ShowToast("Failed to save Coordinator reasoning effort: " + ex.Message);
                SyncModelMeta();
                return;
            }
            _effortId = superEffortId;
            if (_host.ActiveSession is { } superRuntime) superRuntime.EffortId = superEffortId;
            _host.ShowToast($"Coordinator reasoning effort set to {label} (applies to the next turn)");
            return;
        }
        var runtime = _host.ActiveSession;
        if (_effortSync || runtime?.Session is not { } session || string.IsNullOrWhiteSpace(label)) return;
        // 下拉标签 → 下发 id；控件里已经是 id 时按原样发。
        var effortId = _effortIds.TryGetValue(label, out var mapped) && !string.IsNullOrWhiteSpace(mapped)
            ? mapped
            : label;
        if (string.Equals(runtime.EffortId, effortId, StringComparison.Ordinal)) return;
        try
        {
            await session.SetConfigOptionAsync(_effortOptionId, effortId).ConfigureAwait(false);
            // 强度先落会话：恢复路径读 runtime.EffortId，不依赖窗口当前字段。
            runtime.EffortId = effortId;
            _host.Post(() =>
            {
                if (!ReferenceEquals(runtime, _host.ActiveSession)) return;
                _effortId = effortId;
                _host.ShowToast($"Reasoning effort set to {label}");
            });
        }
        catch (Exception ex)
        {
            _host.Post(() =>
            {
                _host.ShowToast("Reasoning effort switch failed: " + ex.Message);
                if (ReferenceEquals(runtime, _host.ActiveSession)) SyncModelMeta();
            });
        }
    }

    // ── 附件（nx `.attach-btn`：把文件以 @路径 插进输入）──

    /// <summary>取文件的回调，由 View 用 <c>IStorageProvider</c> 注入。</summary>
    public Func<Task<string?>>? FilePicker { get; set; }

    [RelayCommand]
    private async Task AttachAsync()
    {
        if (FilePicker is null)
        {
            _host.ShowToast("No file picker available in this environment");
            return;
        }
        try
        {
            var path = await FilePicker().ConfigureAwait(true);
            if (!string.IsNullOrWhiteSpace(path))
                InsertMention(await RemoteStaging.StageLocalFileAsync(path!).ConfigureAwait(true));
        }
        catch (Exception ex)
        {
            _host.ShowToast("Failed to choose an attachment: " + ex.Message);
        }
    }

    // ── 图片直传（nx `images[]`：走 ACP content block，不落盘）──

    internal const int MaxImages = 8;
    internal const long MaxImageBytes = 10 * 1024 * 1024;

    /// <summary>一张消息最多几张图（worker 面板共用同一上限）。</summary>
    internal const int MaxImagesPerMessage = MaxImages;

    /// <summary>
    /// 待发送图片（发送成功后清空）。按会话各存一份：切换会话 / 工作区时连同草稿一起换，
    /// 图片不会跟着视图跨到另一条会话上。
    /// </summary>
    public ObservableCollection<ImageAttachment> PendingImages =>
        _host.ActiveSession?.PendingImages ?? _host.IdleImages;

    public bool HasPendingImages => PendingImages.Count > 0;

    public string ImageCountText => PendingImages.Count == 0 ? "" : $"{(PendingImages.Count == 1 ? "1 image" : PendingImages.Count + " images")}";

    /// <summary>
    /// 输入文本里 <c>@图片路径</c> 的只读预览：与待发附件分开，发送内容仍是路径文本。
    /// 文本里删掉路径即消失；点缩略图走与附件相同的灯箱。
    /// </summary>
    public ObservableCollection<ImageAttachment> PathPreviews { get; } = [];

    public bool HasPathPreviews => PathPreviews.Count > 0;

    private readonly Dictionary<string, ImageAttachment?> _pathPreviewCache = new(StringComparer.OrdinalIgnoreCase);
    private string _pathPreviewKey = "";

    /// <summary>命令行/取证口：直接把图片加进待发送队列（不等读盘完成，队列在后台线程补齐）。</summary>
    public void AddImageAttachment(string path) => _ = AddImageAttachmentAsync(path);

    /// <summary>
    /// 附加图片。读盘与 Base64 都放到线程池：10 MB 的上限意味着最坏一次要在 UI 线程上
    /// 读完 10 MB 再生成 13.3 MB 的字符串，两者叠加能顶掉好几帧（图片附加是主输入路径）。
    /// 校验仍在 UI 线程做（队列计数与提示文案），只有字节与编码下沉。
    /// </summary>
    public async Task AddImageAttachmentAsync(string path)
    {
        // 取盘前先钉住目标集合：读盘期间用户可能切了会话，图片应落在发起附加的那条会话草稿上。
        var target = PendingImages;
        try
        {
            var mime = ImageMimeOf(path);
            if (mime is null) { _host.AddLog($"Unsupported image type: {path}", "attach"); return; }
            if (!RemoteFs.TryFileInfo(path, out var length, out _, out _)) { _host.AddLog($"Image not found: {path}", "attach"); return; }
            if (length > MaxImageBytes) { _host.AddLog($"Image exceeds 10 MB and was not attached: {path}", "attach"); return; }
            if (target.Count >= MaxImages) { _host.AddLog($"Up to {MaxImages} images", "attach"); return; }
            var (bytes, base64, scaledWidth, scaledHeight, scaled) = await Task.Run(() =>
            {
                var raw = ReadAttachmentBytes(path);
                var base64 = Convert.ToBase64String(raw);
                // 发送前整形（尺寸 / 字节双阈值）：磁盘原文件不动，只有进 prompt 的这份缩过。
                var width = 0;
                var height = 0;
                if (AgentContentPolicy.TryReadPixelSize(raw, out var w, out var h))
                {
                    width = w;
                    height = h;
                }
                var shaped = ImageSendPolicy.Apply(raw, base64, width, height,
                    ImageSendPolicy.For(width, height, raw.LongLength));
                return (shaped.Bytes, shaped.Base64, shaped.Width, shaped.Height, shaped.Scaled);
            }).ConfigureAwait(true);
            // 并发边界：多个附加请求都能在 await 前通过上面的计数检查，回到 UI 线程后
            // 必须按目标队列再判一次，否则并发附加（连续粘贴/拖入 9 张）会突破上限。
            if (target.Count >= MaxImages) { _host.AddLog($"Up to {MaxImages} images", "attach"); return; }
            var attachment = new ImageAttachment(path, mime, base64, bytes.LongLength)
            {
                PixelWidth = scaledWidth,
                PixelHeight = scaledHeight,
                Scaled = scaled,
            };
            target.Add(attachment);
            attachment.BeginLoadThumb();
            if (!ReferenceEquals(target, PendingImages)) return;
            RefreshPathPreviews(InputText);
            OnPropertyChanged(nameof(HasPendingImages));
            OnPropertyChanged(nameof(ImageCountText));
            OnPropertyChanged(nameof(CanSend));
            _host.NotifyCanSendChanged();
        }
        catch (Exception ex)
        {
            _host.AddLog("Failed to attach image: " + ex.Message, "attach");
        }
    }

    /// <summary>
    /// 同步读盘构造一张图片附件（不落进任何队列）：worker 面板复用同一套
    /// 扩展名 / 体积 / 缩图规则，只是目标队列不同。失败返回 null 并已记日志。
    /// </summary>
    internal ImageAttachment? BuildImageAttachment(string path)
    {
        var mime = ImageMimeOf(path);
        if (mime is null) { _host.AddLog($"Unsupported image type: {path}", "attach"); return null; }
        if (!RemoteFs.TryFileInfo(path, out var length, out _, out _)) { _host.AddLog($"Image not found: {path}", "attach"); return null; }
        if (length > MaxImageBytes) { _host.AddLog($"Image exceeds 10 MB and was not attached: {path}", "attach"); return null; }
        var raw = ReadAttachmentBytes(path);
        var base64 = Convert.ToBase64String(raw);
        var width = 0;
        var height = 0;
        if (AgentContentPolicy.TryReadPixelSize(raw, out var w, out var h))
        {
            width = w;
            height = h;
        }
        var shaped = ImageSendPolicy.Apply(raw, base64, width, height,
            ImageSendPolicy.For(width, height, raw.LongLength));
        return new ImageAttachment(path, mime, shaped.Base64, shaped.Bytes.LongLength)
        {
            PixelWidth = shaped.Width,
            PixelHeight = shaped.Height,
            Scaled = shaped.Scaled,
        };
    }
    private static byte[] ReadAttachmentBytes(string path)
    {
        if (!RemoteFs.TryFileInfo(path, out var length, out _, out var isRemote))
            throw new FileNotFoundException("Image not found", path);
        if (isRemote)
            return RemoteFs.TryReadBytes(path, MaxImageBytes, out _)
                   ?? throw new IOException("Failed to read remote image: " + path);
        return File.ReadAllBytes(path);
    }

    private static string? ImageMimeOf(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".bmp" => "image/bmp",
        _ => null,
    };

    [RelayCommand]
    private async Task AttachImageAsync()
    {
        if (FilePicker is null)
        {
            _host.ShowToast("No file picker available in this environment");
            return;
        }
        try
        {
            var path = await FilePicker().ConfigureAwait(true);
            if (!string.IsNullOrWhiteSpace(path)) await AddImageAttachmentAsync(path!).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _host.ShowToast("Failed to choose an image: " + ex.Message);
        }
    }

    [RelayCommand]
    private void RemoveImage(ImageAttachment? image)
    {
        if (image is null) return;
        PendingImages.Remove(image);
        RefreshPathPreviews(InputText);
        OnPropertyChanged(nameof(HasPendingImages));
        OnPropertyChanged(nameof(ImageCountText));
        OnPropertyChanged(nameof(CanSend));
        _host.NotifyCanSendChanged();
    }

    public void ClearPendingImages()
    {
        if (PendingImages.Count == 0) return;
        PendingImages.Clear();
        RefreshPathPreviews(InputText);
        OnPropertyChanged(nameof(HasPendingImages));
        OnPropertyChanged(nameof(ImageCountText));
        OnPropertyChanged(nameof(CanSend));
        _host.NotifyCanSendChanged();
    }

    /// <summary>
    /// 按输入文本里的 <c>@图片路径</c> 重建只读预览。缓存按绝对路径复用 <see cref="ImageAttachment"/>（缩略图
    /// 只解码一次）；已作为待发附件的同一路径不重复出 chip。发送内容不经过这里。
    /// </summary>
    private void RefreshPathPreviews(string? text)
    {
        var tokens = ImagePathTokens(text);
        var pending = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var image in PendingImages)
            if (!string.IsNullOrEmpty(image.FilePath)) pending.Add(image.FilePath);
        // 附件增删 / 切工作区也要重建：同一段文本在「已附加 / 已移除」或不同 Cwd 下解析结果不同。
        var key = _host.Cwd + "\u0002" + string.Join('\n', tokens) + "\u0001" +
                  string.Join('\n', pending.OrderBy(p => p, StringComparer.OrdinalIgnoreCase));
        if (string.Equals(key, _pathPreviewKey, StringComparison.Ordinal)) return;
        _pathPreviewKey = key;
        PathPreviews.Clear();
        foreach (var token in tokens)
        {
            if (PathPreviews.Count >= MaxImages) break;
            // 已作为附件排队的同一路径不再出预览 chip；附件移除后 key 变化会重新走这里。
            if (pending.Contains(token)) continue;
            if (!_pathPreviewCache.TryGetValue(token, out var preview))
            {
                preview = BuildPathPreview(token);
                _pathPreviewCache[token] = preview;
            }
            if (preview is not null && !PathPreviews.Contains(preview)) PathPreviews.Add(preview);
        }
        OnPropertyChanged(nameof(HasPathPreviews));
    }

    /// <summary>从输入文本提取 <c>@token</c> 并解析成存在的图片绝对路径（去重、保持出现顺序）。</summary>
    private List<string> ImagePathTokens(string? text)
    {
        var list = new List<string>();
        if (string.IsNullOrEmpty(text) || text.IndexOf('@') < 0) return list;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '@') continue;
            // 只认行首 / 空白 / 左括号之后的 @，避免邮箱等正文被当成路径。
            if (i > 0 && !char.IsWhiteSpace(text[i - 1]) && text[i - 1] != '(') continue;
            var start = i + 1;
            var end = start;
            while (end < text.Length && !char.IsWhiteSpace(text[end])) end++;
            if (end == start) continue;
            var token = text[start..end].TrimEnd('"', '\'', ')', ']', '}', ',', ';', '.');
            if (token.Length > 2 && ResolvePreviewPath(token) is { } full &&
                !list.Contains(full, StringComparer.OrdinalIgnoreCase))
                list.Add(full);
            i = end;
        }
        return list;
    }

    private string? ResolvePreviewPath(string token)
    {
        try
        {
            var raw = token.Replace('/', Path.DirectorySeparatorChar);
            var full = Path.GetFullPath(Path.IsPathRooted(raw) ? raw : Path.Combine(_host.Cwd, raw));
            if (ImageMimeOf(full) is null) return null;
            if (!RemoteFs.TryFileInfo(full, out var length, out _, out _) || length > SessionMemoryBudget.ImageFileBytes)
                return null;
            return full;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static ImageAttachment? BuildPathPreview(string full)
    {
        var mime = ImageMimeOf(full);
        if (mime is null) return null;
        if (!RemoteFs.TryFileInfo(full, out var length, out _, out _) || length > SessionMemoryBudget.ImageFileBytes)
            return null;
        var preview = new ImageAttachment(full, mime, "", length);
        preview.BeginLoadThumb();
        return preview;
    }

    /// <summary>
    /// 以 <c>@相对路径</c> 插入输入。附件按钮与 <c>--attach</c> 取证钩子共用这一段，
    /// 结果形态与 @ 提及浮层选中一致。
    /// </summary>
    public void InsertMention(string path)
    {
        InsertAtCaret(MentionPath(path).TrimEnd());
    }

    /// <summary>
    /// 输入卡光标（由窗口在选区变化时回写）：插入引用按它落点；<c>-1</c> 表示未知，插入退回末尾。
    /// dsh 0.2.3-alpha.1 把「添加到对话 / 拖会话到输入框」都定义成「在当前光标处插入引用」。
    /// </summary>
    public int CaretIndex { get; set; } = -1;

    /// <summary>
    /// 在光标处插入一段文本（引用 / 片段）：插点两侧按需补一个空格，避免与相邻文字粘连；
    /// 未知光标（<c>CaretIndex &lt; 0</c>）时追加到末尾，与旧行为一致。插入后光标停在插入段之后。
    /// </summary>
    public void InsertAtCaret(string insertion)
    {
        if (string.IsNullOrEmpty(insertion)) return;
        var head = InputText ?? "";
        var caret = CaretIndex;
        if (caret < 0 || caret > head.Length) caret = head.Length;
        var before = head[..caret];
        var after = head[caret..];
        var builder = new StringBuilder(before);
        if (before.Length > 0 && !char.IsWhiteSpace(before[^1])) builder.Append(' ');
        builder.Append(insertion);
        var stop = builder.Length;
        if (after.Length > 0 && !char.IsWhiteSpace(after[0])) builder.Append(' ');
        builder.Append(after);
        InputText = builder.ToString();
        CaretIndex = stop;
        MentionOpen = false;
        _mentionSeq++; // 使在途查询过期
    }

    /// <summary>
    /// 把任意本地路径格式化成插入用的 <c>@相对路径</c> 记号（不含空白处理）。
    /// 粘贴文件/位图与附件按钮共用同一套路径口径；工作目录外的路径退回绝对路径。
    /// </summary>
    public string MentionPath(string path)
    {
        var rel = Path.GetRelativePath(_host.Cwd, path).Replace('\\', '/');
        return rel.StartsWith("..", StringComparison.Ordinal) ? "@" + path.Replace('\\', '/') + " " : "@" + rel + " ";
    }

    /// <summary>回合进行中提交的消息进队列，回合结束自动逐条发送（对标 dsh 排队消息 Edit/Remove、ChatACP dequeueSend）。</summary>
    /// <summary>当前会话的排队消息（每会话一份，切会话时换成目标会话的队列）。</summary>
    [ObservableProperty]
    private ObservableCollection<QueuedMessage> _queuedMessages = [];

    [ObservableProperty]
    private bool _queuedVisible;

    [ObservableProperty]
    private string _queuedCountText = "";

    public void RefreshQueued()
    {
        QueuedVisible = QueuedMessages.Count > 0;
        QueuedCountText = $"Queued (sent one by one after this turn) · {QueuedMessages.Count}";
    }

    public void RemoveQueued(QueuedMessage message)
    {
        if (QueuedMessages.Remove(message))
        {
            RefreshQueued();
            return;
        }
        // 排队条只显示当前会话的队列；其它会话的条目也从自己的队列里删掉（防御绑定串台）。
        foreach (var runtime in _host.SessionRuntimes)
        {
            if (runtime.Queue.Remove(message) && ReferenceEquals(runtime, _host.ActiveSession)) RefreshQueued();
        }
    }

    // ── 斜杠命令（agent 上报的 available_commands_update；对齐 ChatACP Composer slash palette）──
    private readonly List<SlashCommandEntry> _agentCommands = [];
    private bool _suppressSlashRefresh;

    private readonly record struct SlashCommandEntry(string Name, string Description);

    public ObservableCollection<SlashCommandHit> SlashHits { get; } = [];

    public int SlashIndex { get; private set; } = -1;

    [ObservableProperty]
    private bool _slashOpen;

    public void SetAgentCommands(IReadOnlyList<CommandItem> commands)
    {
        _agentCommands.Clear();
        foreach (var c in commands)
        {
            var name = BareCommandName(c.Name);
            if (name.Length == 0) continue;
            _agentCommands.Add(new SlashCommandEntry(name, c.Description ?? ""));
        }
        RefreshSlashCommands();
    }

    internal static string BareCommandName(string? name) =>
        (name ?? "").Trim().TrimStart('/');

    internal void RefreshSlashCommands()
    {
        var value = InputText ?? "";
        // 本机执行的命令集不随回合忙碌收起：在途回合里 `/stop` 必须可选；ACP 表面保持原口径。
        var candidate = !_suppressSlashRefresh && (_host.SurfaceCommandsRunLocally || !_host.IsBusy)
            && value.StartsWith('/') && !value.Contains('\n');
        SlashHits.Clear();
        if (candidate && _agentCommands.Count > 0)
        {
            var query = value.Trim()[1..].ToLowerInvariant();
            IEnumerable<SlashCommandEntry> matched = _agentCommands;
            if (query.Length > 0)
            {
                // 名字命中排在说明命中之前（对齐 Ctrl+K 的权重口径）：`/c` 时 /compact 稳定在首位。
                matched = _agentCommands
                    .Select(entry => (Entry: entry, Rank: SlashMatchRank(entry, query)))
                    .Where(x => x.Rank < int.MaxValue)
                    .OrderBy(x => x.Rank)
                    .Select(x => x.Entry);
            }
            foreach (var c in matched.Take(20))
                SlashHits.Add(new SlashCommandHit(c.Name, c.Description));
        }
        SelectSlashRow(SlashHits.Count > 0 ? 0 : -1);
        SlashOpen = SlashHits.Count > 0;
    }

    /// <summary>名称前缀 &lt; 名称包含 &lt; 说明包含；都不命中返回 <see cref="int.MaxValue"/>。</summary>
    private static int SlashMatchRank(in SlashCommandEntry entry, string query)
    {
        var name = entry.Name.ToLowerInvariant();
        if (name.StartsWith(query, StringComparison.Ordinal)) return 0;
        if (name.Contains(query, StringComparison.Ordinal)) return 1;
        if (entry.Description.ToLowerInvariant().Contains(query, StringComparison.Ordinal)) return 2;
        return int.MaxValue;
    }

    public void MoveSlashSelection(int delta)
    {
        if (SlashHits.Count == 0) return;
        var next = SlashIndex < 0 ? 0 : Math.Clamp(SlashIndex + delta, 0, SlashHits.Count - 1);
        SelectSlashRow(next);
    }

    public bool CommitSlashSelection()
    {
        if (SlashIndex < 0 || SlashIndex >= SlashHits.Count) return false;
        DispatchSlash(SlashHits[SlashIndex]);
        return true;
    }

    public void CloseSlash()
    {
        SlashOpen = false;
        SelectSlashRow(-1);
    }

    private void ResetSlashState()
    {
        SlashHits.Clear();
        SlashOpen = false;
        SelectSlashRow(-1);
    }

    private void SelectSlashRow(int index)
    {
        SlashIndex = index;
        for (var i = 0; i < SlashHits.Count; i++) SlashHits[i].IsSelected = i == index;
    }

    public void ApplySlashName(string name)
    {
        var bare = BareCommandName(name);
        if (bare.Length == 0) return;
        _suppressSlashRefresh = true;
        try { InputText = "/" + bare + " "; }
        finally { _suppressSlashRefresh = false; }
        ResetSlashState();
    }

    [RelayCommand]
    private void ApplySlash(SlashCommandHit? hit)
    {
        if (hit is null) return;
        DispatchSlash(hit);
    }

    /// <summary>选中一条命令：本机执行的命令集直接交给宿主执行（不改输入框）；ACP 命令仍是插入文本交给 agent。</summary>
    private void DispatchSlash(SlashCommandHit hit)
    {
        if (_host.TryExecuteSurfaceCommand(hit.Name))
        {
            // 先收起面板再交接：执行会改会话流 / 状态，面板不能停在旧选中项上。
            ResetSlashState();
            return;
        }
        ApplySlashName(hit.Name);
    }

    // ── @ 文件提及（对标 ZCode composer 的 @文件/技能提及）──
    private int _mentionSeq;

    private void RefreshMentions(string value)
    {
        var token = LastMentionToken(value);
        if (token is null)
        {
            if (MentionOpen) MentionOpen = false;
            SelectMentionRow(-1);
            return;
        }
        var seq = ++_mentionSeq;
        var q = token;
        _ = Task.Run(() =>
        {
            var hits = SearchMentions(q, 60);
            _host.Post(() =>
            {
                if (seq != _mentionSeq) return; // 输入已继续，丢弃过期结果
                MentionHits.Clear();
                foreach (var hit in hits) MentionHits.Add(hit);
                MentionOpen = MentionHits.Count > 0;
                SelectMentionRow(MentionHits.Count > 0 ? 0 : -1);
            });
        });
    }

    /// <summary>@ 提及浮层 ↑/↓：在候选之间循环移动高亮（ChatACP suggest 优先级）。</summary>
    public void MoveMentionSelection(int delta)
    {
        if (MentionHits.Count == 0) return;
        var next = MentionIndex < 0 ? 0 : MentionIndex + delta;
        next %= MentionHits.Count;
        if (next < 0) next += MentionHits.Count;
        SelectMentionRow(next);
    }

    /// <summary>Enter / Tab 采用当前高亮的提及；没有候选时返回 false。</summary>
    public bool CommitMentionSelection()
    {
        if (MentionIndex < 0 || MentionIndex >= MentionHits.Count) return false;
        ApplyMention(MentionHits[MentionIndex]);
        return true;
    }

    /// <summary>Esc 收起提及浮层；在途查询作废。</summary>
    public void CloseMention()
    {
        MentionOpen = false;
        _mentionSeq++;
        SelectMentionRow(-1);
    }

    private void SelectMentionRow(int index)
    {
        MentionIndex = index;
        for (var i = 0; i < MentionHits.Count; i++) MentionHits[i].IsSelected = i == index;
    }

    /// <summary>取输入尾部的 @ 提及 token（@ 前须为行首或空白）；无则 null。</summary>
    private static string? LastMentionToken(string value)
    {
        for (var i = value.Length - 1; i >= 0; i--)
        {
            if (value[i] == '@')
            {
                if (i == 0 || char.IsWhiteSpace(value[i - 1])) return value[(i + 1)..];
            }
            if (char.IsWhiteSpace(value[i])) return null;
        }
        return null;
    }

    private List<MentionHit> SearchMentions(string q, int limit)
    {
        // A13：与 ChatACP 的 fileSuggestQuery 对齐——先按「文件名前缀 > 文件名包含 > 目录包含」
        // 打分，再退化到子序列（保持字符顺序、允许间隔），最后按分数/长度排序取前 N。
        var candidates = new List<(int Score, string Rel, bool IsDir)>();
        try
        {
            void WalkDir(string dir, int depth)
            {
                if (candidates.Count >= 400 || depth > 4) return;
                IEnumerable<string> entries;
                try { entries = Directory.GetFileSystemEntries(dir); }
                catch (Exception) { return; }
                foreach (var e in entries)
                {
                    if (candidates.Count >= 400) return;
                    var name = Path.GetFileName(e);
                    if (name.StartsWith('.') || name is "bin" or "obj" or "node_modules" or "artifacts" or "sessions-export" or "TestSpace" or ".tmp")
                        continue;
                    var isDir = Directory.Exists(e);
                    var rel = Path.GetRelativePath(_host.Cwd, e).Replace('\\', '/');
                    var score = FuzzyScore(rel, q);
                    if (score > 0) candidates.Add((score, rel, isDir));
                    if (isDir) WalkDir(e, depth + 1);
                }
            }
            WalkDir(_host.Cwd, 0);
        }
        catch (Exception) { /* 无权限目录等静默 */ }

        return candidates
            .OrderByDescending(c => c.Score)
            .ThenBy(c => c.Rel.Length)
            .ThenBy(c => c.Rel, StringComparer.OrdinalIgnoreCase)
            .Take(limit)
            .Select(c => new MentionHit(c.IsDir ? "dir" : "file", c.Rel))
            .ToList();
    }

    /// <summary>@ 提及的匹配分：0 = 不匹配；分数越高越靠前。</summary>
    private static int FuzzyScore(string path, string query)
    {
        if (query.Length == 0) return 1;
        var name = Path.GetFileName(path);
        if (name.StartsWith(query, StringComparison.OrdinalIgnoreCase)) return 1000 - name.Length;
        if (name.Contains(query, StringComparison.OrdinalIgnoreCase)) return 800 - name.Length;
        var slash = path.LastIndexOf('/');
        if (slash > 0 && path[..slash].Contains(query, StringComparison.OrdinalIgnoreCase)) return 600 - path.Length;

        var inName = SubsequenceStart(name, query);
        if (inName >= 0) return 400 - inName * 2 - name.Length / 4;
        var inPath = SubsequenceStart(path, query);
        if (inPath >= 0) return 200 - inPath * 2 - path.Length / 4;
        return 0;
    }

    /// <summary>子序列匹配：返回首个命中字符下标，全部按顺序命中才返回；否则 -1。</summary>
    private static int SubsequenceStart(string text, string query)
    {
        var start = -1;
        var ti = 0;
        for (var qi = 0; qi < query.Length; qi++)
        {
            var found = -1;
            for (; ti < text.Length; ti++)
            {
                if (char.ToUpperInvariant(text[ti]) != char.ToUpperInvariant(query[qi])) continue;
                found = ti;
                break;
            }
            if (found < 0) return -1;
            if (start < 0) start = found;
            ti++;
        }
        return start;
    }

    [RelayCommand]
    private void ApplyMention(MentionHit? hit)
    {
        if (hit is null) return;
        var value = InputText ?? "";
        // 定位「光标所在」的那个 @token，而不是全文最后一个：光标停在前面某段时，
        // 替换最后一个会把别处的引用改掉（dsh 0.2.3-alpha.1 的「字符顺序打乱 / 光标错位」同一根因）。
        var caret = CaretIndex < 0 || CaretIndex > value.Length ? value.Length : CaretIndex;
        var at = MentionTokenStart(value, caret);
        if (at < 0) at = value.LastIndexOf('@');
        if (at < 0) return;
        var end = at + 1;
        while (end < value.Length && !char.IsWhiteSpace(value[end])) end++;
        // 只替换 @token 这一段：token 后面还有正文时（例如 “@foo 再看这里”）保留原样。
        var before = value[..at];
        var after = value[end..];
        InputText = before + "@" + hit.Path + " " + after;
        // 光标必须落在新 token 之后：原生 TextBox 会按旧偏移留在 token 中间，
        // 接着敲键就表现为「字符插进路径里 / 顺序乱」。视图按 ComposerFocusAt 落位。
        CaretIndex = before.Length + 1 + hit.Path.Length + 1;
        MentionOpen = false;
        _mentionSeq++; // 使在途查询过期
        SelectMentionRow(-1);
        _host.Post(() => FocusRequested?.Invoke(CaretIndex));
    }

    /// <summary>
    /// 光标位置（不含）往左找最近的 <c>@token</c> 起点：中间不能跨过空白，
    /// 且 <c>@</c> 前必须是行首或空白。没有则 -1。
    /// </summary>
    internal static int MentionTokenStart(string value, int caret)
    {
        for (var i = caret - 1; i >= 0; i--)
        {
            if (char.IsWhiteSpace(value[i])) return -1;
            if (value[i] != '@') continue;
            if (i == 0 || char.IsWhiteSpace(value[i - 1])) return i;
            return -1;
        }
        return -1;
    }

    /// <summary>
    /// 光标归位请求（参数 = 目标插入符位置）：输入卡由宿主视图订阅。
    /// 文本被程序化改写后必须显式落位，否则原生 TextBox 保留旧偏移。
    /// </summary>
    public event Action<int>? FocusRequested;

    /// <summary>
    /// nx ContextDonut：本回合已用上下文占模型窗口的百分比
    /// （<c>pct = used &gt; 0 ? clamp(round(used / max * 100), 0, 100) : 0</c>，<c>max</c> 缺省 250000）。
    /// 无用量时返回 0，环上不画弧。
    /// </summary>
    public double ContextDonutPercent
    {
        get
        {
            if (ContextBudget.ContextTokens(_turnUsage) is not { } used || used <= 0) return 0;
            return ContextBudget.Percent(used, ContextWindowTokens());
        }
    }

    public bool ContextDonutOk => ContextDonutPercent is > 0 and <= 70;

    public bool ContextDonutWarn => ContextDonutPercent is > 70 and <= 90;

    public bool ContextDonutError => ContextDonutPercent > 90;

    public string ContextDonutTitle => ContextBudget.Title(_turnUsage, ContextWindowTokens());


    /// <summary>本回合权威用量（prompt 结果 _meta；实时值经 MergeLive 合并）。null 表示还没有用量。</summary>
    private ContextUsage? _turnUsage;

    /// <summary>ChatACP maybeUpdateLiveUsage 的节流门：节点白名单 → 1500 ms → 值去重。没有会话时兜底。</summary>
    private readonly ContextBudget.LiveUsageGate _defaultLiveUsageGate = new();

    private long _turnTokens;

    /// <summary>本回合用量变化时刷新环的几何与分档。标题与弧共用同一份 ContextUsage，不在 UI 侧二次折算。</summary>
    public void SetTurnUsage(ContextUsage? usage)
    {
        _turnUsage = usage;
        // WorkspaceState 按标量落盘（切工作区 / 重启恢复仍只存一个数）：存上下文口径。
        _turnTokens = ContextBudget.ContextTokens(usage) ?? 0;
        ContextPanel.Update(usage, ContextWindowTokens());
        OnPropertyChanged(nameof(ContextDonutPercent));
        OnPropertyChanged(nameof(ContextDonutOk));
        OnPropertyChanged(nameof(ContextDonutWarn));
        OnPropertyChanged(nameof(ContextDonutError));
        OnPropertyChanged(nameof(ContextDonutTitle));
        }

    // ── 取证（COAX_PROBE_CTX）：只暴露读数与最小注入面，不改生产路径 ──
    internal long ProbeTurnUsed => ContextBudget.ContextTokens(_turnUsage) ?? 0;

    internal int ProbeContextWindow => ContextWindowTokens();

    internal void ProbeResetLiveUsage() => LiveGate.ResetForTurn();

    internal void ProbeApplyPromptUsage(JsonObject raw) =>
        SetTurnUsage(ContextBudget.FromPromptResult(raw));

    internal bool ProbeApplyLiveUsage(string node, long total, long nowMs)
    {
        if (!LiveGate.TryAccept(node, total, nowMs)) return false;
        SetTurnUsage(ContextBudget.MergeLive(_turnUsage, total));
        return true;
    }
    /// <summary>只拿到标量时的兼容入口（工作区恢复 / 旧调用点）：包成只含 TurnUsed 的用量。</summary>
    private void SetTurnTokens(long tokens) => SetTurnUsage(
        tokens > 0 ? new ContextUsage(null, null, null, tokens, null, null, null) : null);

    /// <summary>
    /// 分母：优先 agent 为本会话上报的窗口（含 context-window override），否则回落
    /// <c>chatacp.contextWindow</c> 等价缺省（250000，非正数同样回落）。
    /// </summary>
    private int ContextWindowTokens() => ContextBudget.ResolveWindow(null, _contextCeilingTokens);

    /// <summary>本会话 agent 上报的窗口（tokens）；null = 未上报。</summary>
    private int? _contextCeilingTokens;

    /// <summary>
    /// 换分母（agent 上报 / 切会话 / 模型切换）。只影响环的百分比与标题，不动分子。
    /// </summary>
    public void SetContextWindow(int? tokens)
    {
        var next = tokens is { } n && n > 0 ? (int?)n : null;
        if (_contextCeilingTokens == next) return;
        _contextCeilingTokens = next;
        ContextPanel.Update(_turnUsage, ContextWindowTokens());
        OnPropertyChanged(nameof(ContextDonutPercent));
        OnPropertyChanged(nameof(ContextDonutOk));
        OnPropertyChanged(nameof(ContextDonutWarn));
        OnPropertyChanged(nameof(ContextDonutError));
        OnPropertyChanged(nameof(ContextDonutTitle));
    }

    /// <summary>取证：当前分母（agent 上报值或缺省）。</summary>
    internal int ProbeContextWindowTokens => ContextWindowTokens();

    // ── F2：diff 行内评论（plan F2） ──

    /// <summary>评论队列：跨文件的条目按路径分组，一条消息批量发出；漂移由重定位吸收。</summary>
    public DiffAnnotationStore Annotations { get; } = new();

    /// <summary>按 diff 行区间建一条评论（锚定文本取区间首行，刷新后据此重定位）。</summary>
    public DiffAnnotation? CaptureAnnotation(string path, IReadOnlyList<DiffLine> lines,
        int startLine, int endLine, string? text = null)
    {
        if (lines.Count == 0) return null;
        var start = Math.Clamp(startLine, 1, lines.Count);
        var end = Math.Clamp(endLine, start, lines.Count);
        string? anchor = null;
        for (var i = start - 1; i < end; i++)
        {
            if (lines[i].IsGap) continue;
            anchor = lines[i].Text;
            break;
        }
        if (anchor is null) return null;
        var relative = Path.GetRelativePath(_host.Cwd, path).Replace('\\', '/');
        return Annotations.Add(path, relative, start, end, anchor, text);
    }

    /// <summary>
    /// 把一段独立内容追加到草稿末尾（与已有草稿之间留一个空行）。用于把「没提交就关掉」的表单答案
    /// 暂存回输入卡（dsh 0.3.0-rc.1：提问卡片提前关闭时已填写的内容不丢）。
    /// </summary>
    public void AppendDraftBlock(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var head = (InputText ?? "").TrimEnd();
        InputText = head.Length == 0 ? text : head + "\n\n" + text;
        CaretIndex = InputText.Length;
    }

    /// <summary>把评论并入输入框（批量发送复用 composer 的草稿与发送链路）。</summary>
    [RelayCommand]
    private void ComposeAnnotations() => _ = ComposeAnnotationsForSend();

    public bool ComposeAnnotationsForSend()
    {
        var text = Annotations.BuildPrompt();
        if (text.Length == 0) return false;
        var head = InputText?.TrimEnd() ?? "";
        InputText = head.Length == 0 ? text : head + "\n\n" + text;
        return true;
    }

    [RelayCommand]
    private void RemoveAnnotation(DiffAnnotation? annotation)
    {
        if (annotation is null) return;
        Annotations.Remove(annotation);
    }

    public void MarkAnnotationsSent() => Annotations.MarkSent();

    /// <summary>diff 刷新后重定位评论行号（漂移不落错行）。</summary>
    public void ReanchorAnnotations(string path, IReadOnlyList<DiffLine> lines) =>
        Annotations.Reanchor(path, lines);
}
