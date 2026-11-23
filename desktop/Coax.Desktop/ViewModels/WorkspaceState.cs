using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using Coax.Desktop.Services;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// 一个工作区的状态与服务容器（§九「Workspace services」）。
/// 它不是 VM：没有会话流的绑定面，也不参与 <c>DataContext</c> 换绑。
/// 切工作区时窗口 VM 把当前字段写回这里、再把目标工作区的字段取出来
/// （见 <c>MainWindowViewModel.AttachWorkspace</c>），窗口的绑定对象始终是同一份。
/// 所有权：窗口持有布局、当前选择与提示的投影；本类持有工作区服务、会话集合与工作区草稿；
/// 执行状态（连接、回合、队列）归 <see cref="SessionRuntime"/>。恢复走字段直写，
/// 不经过属性 setter，因此不会隐式向 agent 发命令；投递这类应用层决策放在
/// <see cref="Services.CronReminderDelivery"/>，窗口只负责落实。
/// </summary>
public sealed class WorkspaceState
{
    public required string Cwd { get; init; }
    public required string WorkspaceId { get; init; }

    // ── 工作区级服务（按需建运行时） ──
    public WorkspaceRuntime? Runtime;
    public ReviewLoopService? ReviewLoop;
    public required AutomationService Automation { get; init; }
    public required VpnService Vpn { get; init; }
    public required FileTreeViewModel FileTree { get; init; }
    public required FileViewerViewModel FileViewer { get; init; }
    public required VpnPanelViewModel VpnPanel { get; init; }
    public required AutomationPanelViewModel AutomationPanel { get; init; }

    // ── 会话 ──
    public List<SessionRuntime> Sessions = [];
    public readonly ObservableCollection<SessionTabRow> SessionTabs = [];
    public SessionRuntime? ActiveSession;
    public readonly Dictionary<string, TaskCompletionSource<string?>> PendingPermissions = new(StringComparer.Ordinal);
    public readonly Dictionary<string, TaskCompletionSource<JsonObject>> PendingElicitations = new(StringComparer.Ordinal);
    public bool ServicesStarted;
    public readonly TaskCompletionSource ServicesReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool DeferredStartupDone;

    // ── 终端 ──
    public List<TerminalTabRow> Terminals = [];
    public string ActiveTerminalId = "";
    public int TerminalSeq;

    // ── 右栏 / 工作区布局 ──
    public bool DetailsOpen = true;
    public bool DetailsMaximized;
    public int DetailsTab = 1;
    public bool WorkbenchTabOpen = true;
    public bool FilesTabOpen = true;
    public bool InspectorTabOpen;
    public int WorkbenchTab;
    public bool SidePaneOpen;
    public int SidePaneTab;
    public bool TerminalOpen;
    public bool PaneStateApplied;
    public bool WorkbenchNavCollapsed;

    // ── 输入卡与会话选择 ──
    public string InputText = "";
    public string? SelectedModel;
    public string? SelectedReasoningEffort;
    public string? EffortId;
    public AgentPreset? SelectedAgent;
    public AgentPreset? SessionAgent;
    public bool ComposerCompact;
    public bool MentionOpen;
    public int MentionSeq;

    // ── 历史列表（右栏页签之外的浮层） ──
    public readonly ObservableCollection<SessionListItem> SessionList = [];
    public string SessionFilter = "";
    public bool HasMoreSessions;
    public string? SessionCursor;
    public bool SessionsLoading;
    public string? SessionLoadError;
    public readonly List<SessionListItem> SessionPage = [];

    // ── 回放 ──
    public bool ReplayActive;
    public string ReplayText = "";
    public SessionRuntime? SuppressReplayFor;

    // ── 工作台 / 工作流 / 检查器草稿 ──
    public string WorkflowScriptText = "";
    public string WorkflowNameInput = "";
    public string WorkflowStorageInput = "workspace";
    public string WorkflowPathInput = "";
    public string WorkflowInput = "";
    public string WorkflowStatusText = "未运行";
    public string WciQuery = "";
    public string WciStatusText = "输入关键词后搜索（discover）";
    public string WciExtractText = "";
    public string WorkerFilter = "";
    public WorkerRow? SelectedWorker;
    public WorkflowRow? SelectedWorkflow;
    public bool WorkflowMainMode;
    public bool CreateForceNew;
    public string WorkerPrompt = "";

    // ── 可见镜像（切回来时先用存下的值，随后按活动会话刷新） ──
    public int UnreadCount;
    public bool AtBottom = true;
    public bool ShowTrajectoryView;
    public long TurnTokens;
}
