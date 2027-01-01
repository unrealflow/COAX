using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using ChatACP.WorkerServer.Core;
using ChatACP.WorkerServer.Core.Acp;
using ChatACP.WorkerServer.Core.Text;
using ChatACP.WorkerServer.Core.Workers;
using ChatACP.WorkerServer.Core.Workflow;
using Coax.Acp;
using Coax.Desktop.Messages;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Agent;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.Services.Orchestrator;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Coax.Desktop.ViewModels;

public partial class MainWindowViewModel
{
    /// <summary>F5: CLI goto — resolve a session by local or ACP id.</summary>
    internal bool CliActivateSession(string id)
    {
        // 面板路由 §5.5：TODO「会话」/ 回报链接与 CLI goto 都是导航动作，先回 Conversation。
        ShowMainPanel(MainPanel.Conversation);
        var runtime = _sessionRuntimes.FirstOrDefault(r =>
            string.Equals(r.LocalId, id, StringComparison.Ordinal) ||
            string.Equals(r.SessionId, id, StringComparison.Ordinal));
        if (runtime is null) return false;
        ActivateSession(runtime);
        return true;
    }

    /// <summary>F5: CLI goto — open a file in the viewer (workspace-relative paths allowed).</summary>
    internal bool CliOpenFile(string path)
    {
        var full = Path.IsPathRooted(path) ? path : Path.Combine(_state.Cwd, path);
        if (!File.Exists(full)) return false;
        FileViewer.Open(full);
        return true;
    }

    /// <summary>F5: <c>file open-changed</c> — reveal the source-control change list.</summary>
    internal bool CliOpenChanged()
    {
        Details.ShowPaneTab(DetailsTabsViewModel.SourceControlTabIndex);
        return true;
    }

    /// <summary>
    /// F5: <c>file diff [--staged] [path]</c> — open the diff pane for a changed file.
    /// Without <paramref name="path"/> the first change (staged or any) is selected.
    /// </summary>
    internal bool CliShowDiff(string? path, bool staged)
    {
        // 数据源取源代码管理的 git 变更集：只有它带 index/worktree 两列，能区分暂存区。
        // agent 台账没有暂存语义，指定 path 时也要走同一份列表。
        var files = SourceControl.Changes;
        ChangeEntry? target = null;
        if (!string.IsNullOrWhiteSpace(path))
        {
            var full = Path.IsPathRooted(path) ? path : Path.Combine(_state.Cwd, path);
            var relative = path.Replace('\\', '/');
            target = staged
                ? files.FirstOrDefault(e => e.IsStaged &&
                    (string.Equals(e.Path, full, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(e.GitPath, relative, StringComparison.OrdinalIgnoreCase)))
                : files.FirstOrDefault(e => !e.IsStaged &&
                    (string.Equals(e.Path, full, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(e.GitPath, relative, StringComparison.OrdinalIgnoreCase)))
                  ?? files.FirstOrDefault(e =>
                      string.Equals(e.Path, full, StringComparison.OrdinalIgnoreCase) ||
                      string.Equals(e.GitPath, relative, StringComparison.OrdinalIgnoreCase));
            // 指定 path 时 --staged 仍然是过滤条件：该文件没有暂存改动就不打开。
            if (target is not null && staged && !IsStaged(target)) target = null;
        }
        else
        {
            target = staged
                ? files.FirstOrDefault(IsStaged)
                : files.FirstOrDefault(e => !e.IsStaged) ?? files.FirstOrDefault();
        }
        if (target is null) return false;
        Details.ShowPaneTab(DetailsTabsViewModel.SourceControlTabIndex);
        OpenSourceControlDiff(target);
        // 选中条目不会自动取内容：按 --staged 语义显式加载（已加载的工作树 diff 对暂存请求要重取）。
        // Load on demand with the group semantics: EnsureDiffAsync dispatches by IsStaged.
        _ = SourceControl.EnsureDiffAsync(target);
        return true;
    }

    /// <summary>git porcelain 的 index 列（XY 的第一位）非空且不是未跟踪。</summary>
    private static bool IsStaged(ChangeEntry entry) => entry.IsStaged;

    /// <summary>F5 / PF2: open the diff pane for a prepared entry (probe feeds a synthetic 5k-line diff).</summary>
    internal bool CliShowDiffEntry(ChangeEntry? entry)
    {
        if (entry is null) return false;
        Details.ShowPaneTab(DetailsTabsViewModel.SourceControlTabIndex);
        ShowDiff(entry);
        return true;
    }

    /// <summary>F5: <c>terminal list</c> — tab id / title / active flag for the current workspace.</summary>
    internal IReadOnlyList<(string Id, string Title, bool Active)> CliTerminalList()
    {
        var active = Workbench.ActiveTerminalId;
        return Workbench.Terminals.Select(t => (t.Id, t.Title, string.Equals(t.Id, active, StringComparison.Ordinal)))
            .ToList();
    }

    /// <summary>F5: <c>terminal split</c> — move a terminal tab into the secondary pane group.</summary>
    internal void CliSplitTerminal(string? id)
    {
        var key = string.IsNullOrWhiteSpace(id) ? Workbench.ActiveTerminalId : id;
        if (string.IsNullOrWhiteSpace(key)) return;
        SplitDetailsTabCommand.Execute(key);
    }

    /// <summary>F5: <c>terminal send</c> — write text into a terminal tab (besides the active one by default).</summary>
    internal bool CliSendTerminal(string? id, string text) => Workbench.SendToTerminal(id, text);

    /// <summary>F5: <c>terminal wait --for tui-idle</c> — run state and latest output tick of a tab.</summary>
    internal (bool Running, long LastOutputTicks) CliTerminalIdleState(string? id) =>
        Workbench.TerminalIdleState(id);

    /// <summary>按 cwd 取驻留工作区（探针用）；未驻留返回 null。</summary>
    internal WorkspaceState? ProbeWorkspaceAt(string cwd)
    {
        var full = WorkspaceLauncher.Normalize(cwd);
        return full is not null && _host?.Residents.TryGetValue(full, out var state) == true ? state : null;
    }

    /// <summary>给后台工作区的会话发一轮（不切视图）：验证回合产物 / 用量不落到当前会话。</summary>
    internal async Task ProbeSendInAsync(string cwd, string localId, string text)
    {
        if (ProbeWorkspaceAt(cwd)?.Sessions.FirstOrDefault(r => r.LocalId == localId)?.Controller is { } controller)
            await controller.SendAsync(text).ConfigureAwait(false);
    }

    /// <summary>视图每帧布局收尾回报的已实现渲染行数（虚拟化面板 CacheLength=0，只有视口内的行带布局树）。</summary>
    internal void NoteRealizedTranscriptRows(int realized)
    {
        if (_activeSession is { } runtime) runtime.RealizedRenderRows = Math.Max(0, realized);
    }

    /// <summary>本进程的 leader 属主标识：同一进程内所有工作区共用一份身份。</summary>
    private static readonly string LeaderWindowId = LeaderSessionClaimStore.MakeWindowId();

    /// <summary>
    /// 首次用到文件树时接线（幂等）。只订阅文件树自己的事件；
    /// 跨面板回调在事件真正触发时才取另一个面板，避免「点开文件树就把查看器也建出来」。
    /// </summary>
    private void WireFileTree(WorkspaceState state)
    {
        if (state.FileTreeWired) return;
        state.FileTreeWired = true;
        // 「添加到对话」：把路径插进输入卡光标处并聚焦，不自动发送（dsh 0.2.3-alpha.1）。
        state.FileTree.AddToChatRequested += file => Post(() =>
        {
            if (!ReferenceEquals(state, _state)) return;
            Composer.InsertAtCaret(Composer.MentionPath(file).TrimEnd());
            FocusComposerAt(Composer.CaretIndex);
            AddAction("Added to chat: " + Path.GetFileName(file), "chat", "File reference inserted");
        });
        // 右键「复制路径 / 复制相对路径」：原实现只发事件、全仓没有订阅方，
        // 菜单点了没有任何效果（真 bug）。这里落到进程级剪贴板实现上，
        // 带重试与失败提示：剪贴板被其它进程占用时不能静默。
        state.FileTree.RequestClipboardText += text => Post(() => _ = CopyTextFeedbackAsync(text, "path"));
        // 文件树的打开事件只对当前工作区起效：后台工作区的树不在屏幕上。
        state.FileTree.FileOpened += file => Post(() =>
        {
            if (!ReferenceEquals(state, _state)) return;
            // 树点击与工具行共用同一个打开入口：视图层负责把页签切换合并成一次重排。
            if (FileOpenRequested is { } openInView)
            {
                openInView(file);
                return;
            }
            FileViewer.Open(file);
            OpenFilesTab();
        });
    }

    /// <summary>
    /// 复制族（文件树 / 文件查看器页签菜单）：带重试地写剪贴板；失败弹 toast，
    /// 不再出现「菜单点了、剪贴板没变」的静默状态。
    /// </summary>
    private async Task CopyTextFeedbackAsync(string text, string label)
    {
        if (string.IsNullOrEmpty(text)) return;
        if (await UiDefaults.CopyPaste.TrySetTextAsync(text).ConfigureAwait(true))
        {
            AddAction($"Copied {label}", "files", $"{char.ToUpperInvariant(label[0])}{label[1..]} copied");
            return;
        }
        AddAction($"Failed to copy {label}", "files", "");
        ShowToast($"Failed to copy {label}: the clipboard is busy or unavailable, try again");
    }

    /// <summary>首次用到查看器时接线（幂等）。</summary>
    private void WireFileViewer(WorkspaceState state)
    {
        if (state.FileViewerWired) return;
        state.FileViewerWired = true;
        // 「最近打开」对文件树 / 工具行 / Ctrl+P 一视同仁：查看器每打开一个文件就记一次。
        state.FileViewer.Opened += path => QuickOpenService.Touch(state.Cwd, path);
        // 页签切换即定位文件树（VS Code autoReveal）：文件面板可见时强制定位；面板隐藏时只在已加载后定位。
        state.FileViewer.TabActivated += path => Post(() =>
        {
            if (!ReferenceEquals(state, _state)) return;
            if (state.FileTree.Loaded || ShowFilesPanel) state.FileTree.RevealAndSelect(path);
        });
        // 「添加到对话」：查看器页签 / 工具条的同一入口，插到输入卡光标处并聚焦，不自动发送。
        state.FileViewer.AddToChatRequested += path => Post(() =>
        {
            if (!ReferenceEquals(state, _state)) return;
            Composer.InsertAtCaret(Composer.MentionPath(path).TrimEnd());
            FocusComposerAt(Composer.CaretIndex);
            AddAction("Added to chat: " + Path.GetFileName(path), "chat", "File reference inserted");
        });
        // 「在文件树中定位」：展开文件面板并选中目标，即使树从未加载也执行。
        state.FileViewer.RevealInTreeRequested += path => Post(() =>
        {
            if (!ReferenceEquals(state, _state)) return;
            OpenFilesTab();
            state.FileTree.RevealAndSelect(path);
        });
        // 页签右键的复制族：与文件树同一条带重试 / 失败提示的路径（此前是静默 fire-and-forget）。
        state.FileViewer.ClipboardTextRequested += (text, label) =>
            Post(() => _ = CopyTextFeedbackAsync(text, label));
    }

    /// <summary>首次用到源代码管理时接线（幂等）。</summary>
    private void WireSourceControl(WorkspaceState state)
    {
        if (state.SourceControlWired) return;
        state.SourceControlWired = true;
        // 布局清单里的折叠 / 视图 / 排序：面板懒加载，恢复时先存在工作区状态里，这里首次接线灌进来。
        state.SourceControl.ApplyLayout(state.PendingScmLayout);
        state.PendingScmLayout = null;
        // 折叠 / 视图 / 排序变了：走与页签同一条布局保存链（当前工作区才写，后台工作区不覆盖）。
        state.SourceControl.LayoutChanged += () => Post(() =>
        {
            if (ReferenceEquals(state, _state)) LayoutSaveRequested?.Invoke();
        });
        // 源代码管理：点行开 Diff（左侧文件列表切到本页的 git 变更集）；右键 / 外部入口开文件。
        state.SourceControl.DiffRequested += entry => Post(() =>
        {
            if (!ReferenceEquals(state, _state)) return;
            OpenSourceControlDiff(entry);
        });
        // Graph 点提交：同一个 Diff 覆盖层，左侧换成该提交的变更文件（列表先出，单文件 diff 点开才生成）。
        state.SourceControl.CommitDiffRequested += set => Post(() =>
        {
            if (!ReferenceEquals(state, _state)) return;
            OpenCommitDiff(set);
        });
        state.SourceControl.CommitDiffLoaded += set => Post(() =>
        {
            if (!ReferenceEquals(state, _state)) return;
            ApplyCommitDiffLoaded(set);
        });
        // 回合快照：列表 / diff / 恢复都走工作区的影子 Git 服务。
        state.SourceControl.TurnHistoryRequested += () => Post(() =>
        {
            if (!ReferenceEquals(state, _state)) return;
            OpenTurnHistoryCommand.Execute(null);
        });
        // git 写操作（提交 / 暂存 / 丢弃 / 切分支 / 贮藏）改的是同一棵工作树：
        // 文件面板若已构造就刷新一次装饰，提交后徽章自动消失，不必再手点刷新。
        // 用 FileTreeIfConstructed 是为了不把还没打开过的文件面板顺手建出来。
        state.SourceControl.WorktreeChanged += () => Post(() =>
        {
            if (state.FileTreeIfConstructed is { Loaded: true } tree) _ = tree.RefreshGitStatusAsync();
            if (ReferenceEquals(state, _state)) RefreshStatusBarGit();
        });
        // SCM 每次重扫完成（打开页签 / 手动刷新 / git 写操作后）都同步一次状态栏读数。
        state.SourceControl.Refreshed += () => Post(() =>
        {
            if (ReferenceEquals(state, _state)) RefreshStatusBarGit();
        });
        // diff 是点开后才在后台生成的：生成完再刷新一次正在展示的 Diff 面板。
        state.SourceControl.DiffUpdated += entry => Post(() =>
        {
            if (!ReferenceEquals(state, _state)) return;
            if (ReferenceEquals(SelectedDiffFile, entry)) FillDiffView(entry);
        });
        // 刷新重建了 ChangeEntry 列表：选中项按 GitPath 接到新条目，别让行高亮和覆盖层停在旧对象上。
        state.SourceControl.ChangesRebuilt += _ => Post(() =>
        {
            if (!ReferenceEquals(state, _state)) return;
            RemapSourceControlSelection(state.SourceControl);
        });
        state.SourceControl.FileRequested += entry => Post(() =>
        {
            if (!ReferenceEquals(state, _state)) return;
            if (FileOpenRequested is { } openInView)
            {
                openInView(entry.Path);
                return;
            }
            FileViewer.Open(entry.Path);
            OpenFilesTab();
        });
        // F1：AI 起草提交说明走现有 ACP 会话——把请求放进该工作区的输入框，不另开 agent。
        state.SourceControl.AiDraftRequested += prompt => Post(() =>
        {
            if (!ReferenceEquals(state, _state)) return;
            InputText = prompt;
            ComposerFocusRequested?.Invoke();
            ShowToast("Commit message request loaded into the input; the agent drafts it when you send");
        });
    }

    /// <summary>
    /// 建一个工作区的状态与轻量服务（文件树 / 文件查看器 / 自动化与 VPN 面板）。
    /// 运行时不在这里建：首个 agent、终端或服务请求才走 <see cref="BuildRuntime"/>（§九 X1）。
    /// </summary>
    private WorkspaceState CreateWorkspaceState(string path)
    {
        var automation = _workspaceServices.CreateAutomation(path, message => AddLog(message, "automation"));
        // 手动「直接运行」turn 作业：从该工作区已激活且最近回合完成的会话取最后一条回答。
        automation.TurnRunNowInputProvider = workspace => _ui.CheckAccess()
            ? Task.FromResult(LastCompletedTurnForAutomationOnUi(workspace))
            : _ui.InvokeAsync(() => LastCompletedTurnForAutomationOnUi(workspace));
        var vpn = VpnService.Shared(path, message => AddLog(message, "vpn"));
        // 面板的「填入输入框」回调要按工作区判定是不是当前视图；state 还没构造完，用托管变量承接。
        WorkspaceState? panelOwner = null;
        var state = new WorkspaceState
        {
            Cwd = path,
            WorkspaceId = WorkspaceIdOf(path),
            Automation = automation,
            Vpn = vpn,
            LeaderClaims = new LeaderSessionClaimStore(LeaderWindowId),
            Ui = _ui,
        };
        panelOwner = state;
        // 文件树 / 查看器 / 源代码管理 / VPN / 自动化五个面板都按首次访问构造：
        // 启动路径不再为每个工作区建全部视图模型与事件订阅；自动化面板的窗口回调在首次访问时再接。
        state.AutomationPanelFactory = () => new AutomationPanelViewModel(automation, path,
            () => AutoContinueEnabled, value => SetAutoContinueEnabled(value),
            prompt => Post(() =>
            {
                // 「填入输入框」是用户显式动作：这里覆盖草稿是预期行为。
                if (panelOwner is null || !ReferenceEquals(panelOwner, _state)) return;
                InputText = prompt;
                ComposerFocusRequested?.Invoke();
            }));
        // 文件树 / 查看器 / 源代码管理三个面板的事件在首次用到时各自接线
        //（见 WireFileTree / WireFileViewer / WireSourceControl）：
        // 不打开文件面板的工作区不建这三份视图模型，启动路径少一段构造与订阅。
        // cron 到点：逐条记进本工作区的提醒列表；当前工作区顺手处理（输入框为空才填），
        // 后台工作区只入列，切回来时逐条展示。
        // cron 的 agent 段（runAgent）：日志路径交给本工作区会话，最终回答进飞书卡片。
        WireCronAgent(state);
        // turn 校验失败：日志路径回传发起作业的原会话，修完一轮再复检。
        WireTurnFix(state);
        state.Automation.JobFired += job => Post(() =>
        {
            state.AutomationPanel.AddReminder(job);
            if (ReferenceEquals(state, _state)) OnCronFired(job);
        });
        // 自动化运行事件写进会话流（对齐 ChatACP validationEvent）：回调可能来自后台线程，统一回 UI。
        automation.EventRaised += evt => Post(() => ApplyAutomationEvent(state, evt));
        // 置顶按工作区装载：切过去按它自己的标记重排历史列表。
        LoadPins(state);
        return state;
    }

    /// <summary>
    /// 切工作区：把当前字段写回旧状态，再取目标工作区的字段与镜像。
    /// 窗口的 <c>DataContext</c> 与可视化树都不动（§九 S4），只发属性变更通知。
    /// </summary>
    public void AttachWorkspace(WorkspaceState state)
    {
        if (ReferenceEquals(state, _state)) return;
        // 旧工作区的 SCM 提示浮层（分支枚举 / 提交说明）不跟着切换：收起并按代次号丢弃在途枚举。
        if (_state is { } leaving && leaving.SourceControl.PromptOpen)
            leaving.SourceControl.PromptCancelCommand.Execute(null);
        // 切走的工作区里的会话也按后台口径收口：多工作区驻留时不让每条会话都带满量会话流。
        if (_state is { } leavingWorkspace)
        {
            // TODO 页的轮询计时器只服务可见页面：页面保持打开，但切走时先停旧工作区这份。
            if (CurrentMainPanel == MainPanel.Todo) leavingWorkspace.TodoPage?.ClosePage();
            foreach (var session in leavingWorkspace.Sessions) session.TrimInactive();
            // D4：切走的工作区面板冻结后台刷新（git 扫描 / 服务事件），切回来补一次。
            leavingWorkspace.RegisterWindowPanels(Details, Workbench, AgentRuns);
            // 历史分批读取只服务「当前打开的历史面板」：切走后取消，切回来由打开面板重新发起。
            CancelSessionStream(leavingWorkspace);
            leavingWorkspace.SetPanelsFrozen(true);
            leavingWorkspace.IsActive = false;
            leavingWorkspace.LastActiveUtc = DateTime.UtcNow;
            // PF1: a workspace that stayed off screen releases its heavy panels and rebuilds on return.
            var cutoff = DateTime.UtcNow.AddMinutes(-WorkspaceState.HeavyPanelIdleMinutes);
            foreach (var idle in LiveSessions().Select(pair => pair.State)
                         .Distinct()
                         .Where(state => !ReferenceEquals(state, leavingWorkspace) &&
                                         !state.IsActive && state.LastActiveUtc < cutoff)
                         .ToList())
                idle.ReleaseHeavyPanels();
        }
        SaveWorkspaceState();
        _state = state;
        state.IsActive = true;
        state.LastActiveUtc = DateTime.UtcNow;
        state.RegisterWindowPanels(Details, Workbench, AgentRuns);
        state.SetPanelsFrozen(false);
        ApplyWorkspaceState();
        // 主面板是窗口级选择：切工作区保持页面，内容按新工作区重绑（TODO）/ 刷新（自动化）。
        if (CurrentMainPanel == MainPanel.Todo)
        {
            // 深闲释放（PF1）会把页面实例也收掉：新工作区没有实例时走按需创建路径。
            if (state.TodoPage is null) OpenTodoPageCommand.Execute(null);
            else state.TodoPage.Open();
        }
        else if (CurrentMainPanel == MainPanel.Automation)
        {
            AutomationPage?.RefreshCommand.Execute(null);
        }
        UiMessages.WorkspaceChanged(_state.Cwd);
        // 后台工作区的 cron 提醒已经逐条记进它的面板列表；切回来时按列表补放：
        // 每一条都落在「自动化 → cron 提醒」里可见，输入框仅在为空时取最后一条，草稿不动。
        var delivery = CronReminderDelivery.Build(_state.AutomationPanel.Reminders, InputText);
        foreach (var reminder in delivery.Delivered)
        {
            reminder.Delivered = true;
            Post(() => AddAction($"cron reminder {reminder.Title} → {Truncate(reminder.Prompt, 80)}",
                "automation", $"cron {reminder.JobId} reminder"));
        }
        if (delivery.Fill is { } fill)
        {
            fill.Applied = true;
            InputText = fill.Prompt;
        }
        else if (delivery.PreservedCount > 0)
            Post(() => ShowToast($"This workspace has {delivery.PreservedCount} cron reminders; the draft was kept"));
        // 切工作区会带走一批行与图片；在后台线程收一次，不卡当前切换。
        _ = Task.Run(MemoryGuard.TrimIfHigh);
    }

    /// <summary>把当前的右栏 / 草稿 / 会话画面状态写回 <see cref="_state"/>。</summary>
    private void SaveWorkspaceState()
    {
        if (_state is null) return;
        var s = _state;
        s.Runtime = _state.Runtime;
        s.ReviewLoop = _state.ReviewLoop;
        Details.SaveTo(s);
        s.SidePaneOpen = SidePaneOpen;
        s.SidePaneTab = SidePaneTab;
        s.TerminalOpen = TerminalOpen;
        s.WorkbenchNavCollapsed = WorkbenchNavCollapsed;
        // Super 表面显示时输入栏 / 滚动 / 未读属于 Super 运行时，不能写进工作区状态；
        // 工作区会话那份草稿在切进 Super 时已收进它自己的运行时，这里按它落盘。
        if (!_superSurfaceActive) Composer.SaveTo(s);
        else if (_activeSession is { } background)
        {
            s.InputText = background.DraftText;
            s.UnreadCount = background.Unread;
            s.AtBottom = background.AtBottom;
        }
        // 草稿与滚动位置按会话各记一份：切回来时恢复的是这条会话自己的，不会把 A 的草稿带进 B。
        if (!_superSurfaceActive && _activeSession is { } activeDraft)
        {
            activeDraft.DraftText = InputText;
            activeDraft.AtBottom = AtBottom;
        }
        s.SelectedAgent = SelectedAgent;
        s.SessionAgent = _sessionAgent;
        s.SessionFilter = SessionFilter;
        s.HasMoreSessions = HasMoreSessions;
        s.SessionLoadError = SessionLoadError;
        s.ReplayActive = ReplayActive;
        s.ReplayText = ReplayText;
        s.WorkflowScriptText = WorkflowScriptText;
        s.WorkflowNameInput = WorkflowNameInput;
        s.WorkflowStorageInput = WorkflowStorageInput;
        s.WorkflowPathInput = WorkflowPathInput;
        s.WorkflowInput = WorkflowInput;
        s.WorkflowStatusText = WorkflowStatusText;
        s.WorkerFilter = WorkerFilter;
        s.SelectedWorker = SelectedWorker;
        s.SelectedWorkflow = SelectedWorkflow;
        s.WorkflowMainMode = WorkflowMainMode;
        s.CreateForceNew = CreateForceNew;
        s.WorkerPrompt = WorkerPrompt;
        if (!_superSurfaceActive)
        {
            s.UnreadCount = UnreadCount;
            s.AtBottom = AtBottom;
        }
        s.ShowTrajectoryView = ShowTrajectoryView;

    }

    /// <summary>
    /// 启动后空闲时把状态投影空跑一遍：首刀切换不再付 JIT 与首次绑定求值的钱。
    /// 投影本身幂等（值都来自当前 <see cref="_state"/>），副作用由 `RestoringState` 兜住。
    /// </summary>
    public void PrewarmStateProjection()
    {
        var clock = Stopwatch.StartNew();
        ApplyWorkspaceState();
        if (StartTrace.Enabled) StartTrace.Mark($"workspace.prewarm {clock.Elapsed.TotalMilliseconds:0.0}");
    }

    /// <summary>把 <see cref="_state"/> 的值装进字段并发出绑定通知；随后按活动会话补一次镜像。</summary>
#pragma warning disable MVVMTK0034 // 恢复状态必须直写后备字段：走属性 setter 会触发对 agent 的写操作
    private void ApplyWorkspaceState()
    {
        var s = _state;
        var stateClock = Stopwatch.StartNew();
        // 切工作区离开 Super 表面：必须赶在 Composer.RestoreFrom 覆盖输入栏之前收下 Super 的草稿 / 滚动。
        DeactivateSuperSurface();
        RestoringState = true;
        // 恢复期间抑制下拉的程序化赋值：不能因为换工作区给 agent 发一次 set_config_option。
        _applyingState = true;
        try
        {
            Details.RestoreFrom(s);
            Composer.RestoreFrom(s);
            _sidePaneOpen = s.SidePaneOpen;
            _terminalOpen = s.TerminalOpen;
            _workbenchNavCollapsed = s.WorkbenchNavCollapsed;
            _sidePaneTab = s.SidePaneTab;


            _sessionAgent = s.SessionAgent;
            _selectedAgent = s.SelectedAgent;



            _sessionFilter = s.SessionFilter;
            _hasMoreSessions = s.HasMoreSessions;
            _sessionLoadError = s.SessionLoadError;
            _sessionLoadProgress = s.SessionLoadProgress;
            _replayActive = s.ReplayActive;
            _replayText = s.ReplayText;
            _workflowScriptText = s.WorkflowScriptText;
            _workflowNameInput = s.WorkflowNameInput;
            _workflowStorageInput = s.WorkflowStorageInput;
            _workflowPathInput = s.WorkflowPathInput;
            _workflowInput = s.WorkflowInput;
            _workflowStatusText = s.WorkflowStatusText;
            _workerFilter = s.WorkerFilter;
            _selectedWorker = s.SelectedWorker;
            _selectedWorkflow = s.SelectedWorkflow;
            _workflowMainMode = s.WorkflowMainMode;
            _createForceNew = s.CreateForceNew;
            _workerPrompt = s.WorkerPrompt;
            Stream.RestoreFrom(s);
            _showTrajectoryView = s.ShowTrajectoryView;

        }
        finally { _applyingState = false; }
        if (StartTrace.Enabled) StartTrace.Mark($"workspace.state.scalars {stateClock.Elapsed.TotalMilliseconds:0.0}");

        OnPropertyChanged(nameof(DetailsOpen));
        // 外框可见性 = DetailsOpen && !MainPanelActive：切工作区是直接写字段再补通知，这里一并补。
        OnPropertyChanged(nameof(DetailsPanelVisible));
        OnPropertyChanged(nameof(DetailsMaximized));
        if (StartTrace.Enabled) StartTrace.Mark($"workspace.state.g0a {stateClock.Elapsed.TotalMilliseconds:0.0}");
        OnPropertyChanged(nameof(DetailsTab));
        if (StartTrace.Enabled) StartTrace.Mark($"workspace.state.g0b {stateClock.Elapsed.TotalMilliseconds:0.0}");
        OnPropertyChanged(nameof(WorkbenchTabOpen));
        OnPropertyChanged(nameof(FilesTabOpen));
        OnPropertyChanged(nameof(InspectorTabOpen));
        OnPropertyChanged(nameof(SourceControlTabOpen));
        OnPropertyChanged(nameof(AgentRunsTabOpen));
        OnPropertyChanged(nameof(SidePaneOpen));
        OnPropertyChanged(nameof(SidePaneTab));
        OnPropertyChanged(nameof(TerminalOpen));
        OnPropertyChanged(nameof(WorkbenchNavCollapsed));
        // 切工作区时这一组是直接写字段再补通知，派生属性要跟着补一次（否则窄轨态停在上一份布局）。
        OnPropertyChanged(nameof(WorkbenchNavRailShown));
        if (StartTrace.Enabled) StartTrace.Mark($"workspace.state.g0 {stateClock.Elapsed.TotalMilliseconds:0.0}");

        OnPropertyChanged(nameof(SelectedAgent));
        OnPropertyChanged(nameof(AgentText));
        // TODO 页按工作区：切换后内容与开关都要按目标工作区重投影。
        OnPropertyChanged(nameof(TodoPage));
        OnPropertyChanged(nameof(TodoPageOpen));

        OnPropertyChanged(nameof(SessionFilter));
        OnPropertyChanged(nameof(HasMoreSessions));
        OnPropertyChanged(nameof(SessionLoadError));
        OnPropertyChanged(nameof(ReplayActive));
        OnPropertyChanged(nameof(ReplayText));
        OnPropertyChanged(nameof(WorkflowScriptText));
        OnPropertyChanged(nameof(ScriptGutterText));
        OnPropertyChanged(nameof(WorkflowNameInput));
        OnPropertyChanged(nameof(WorkflowStorageInput));
        OnPropertyChanged(nameof(WorkflowPathInput));
        OnPropertyChanged(nameof(WorkflowInput));
        OnPropertyChanged(nameof(WorkflowStatusText));
        OnPropertyChanged(nameof(WorkerFilter));
        OnPropertyChanged(nameof(SelectedWorker));
        OnPropertyChanged(nameof(SelectedWorkflow));
        OnPropertyChanged(nameof(WorkflowMainMode));
        OnPropertyChanged(nameof(WorkerViewVisible));
        OnPropertyChanged(nameof(CreateForceNew));
        OnPropertyChanged(nameof(WorkerPrompt));
        OnPropertyChanged(nameof(CanSendWorker));
        OnPropertyChanged(nameof(UnreadCount));
        OnPropertyChanged(nameof(AtBottom));
        OnPropertyChanged(nameof(ShowTrajectoryView));
        OnPropertyChanged(nameof(ShowChatView));
        NotifyMainPanels();
        if (StartTrace.Enabled) StartTrace.Mark($"workspace.state.g1 {stateClock.Elapsed.TotalMilliseconds:0.0}");

        OnPropertyChanged(nameof(Cwd));
        OnPropertyChanged(nameof(WorkspaceName));
        OnPropertyChanged(nameof(FileTree));
        OnPropertyChanged(nameof(FileViewer));
        // 源代码管理页每个工作区一份：不通知的话右栏的 ContentControl 还挂在旧工作区的 VM 上，
        // 列表、Git 菜单与行点击都会落在后台工作区（点击开 Diff 的回调按当前工作区判定后丢弃）。
        OnPropertyChanged(nameof(SourceControl));
        OnPropertyChanged(nameof(VpnPanel));
        OnPropertyChanged(nameof(AutomationPanel));
        OnPropertyChanged(nameof(Changes));
        OnPropertyChanged(nameof(HasChanges));
        OnPropertyChanged(nameof(Terminals));
        OnPropertyChanged(nameof(ActiveTerminalId));
        OnPropertyChanged(nameof(HasTerminalTab));
        OnPropertyChanged(nameof(SessionTabs));
        OnPropertyChanged(nameof(HasSessionTabs));
        OnPropertyChanged(nameof(Sessions));
        OnPropertyChanged(nameof(Rows));
        OnPropertyChanged(nameof(DisplayRows));
        OnPropertyChanged(nameof(HasSession));
        OnPropertyChanged(nameof(IsTranscriptEmpty));
        NotifyEarlierChanged();
        OnPropertyChanged(nameof(HasPlan));
        OnPropertyChanged(nameof(ShellTitle));
        OnPropertyChanged(nameof(BridgeEndpointText));
        OnPropertyChanged(nameof(McpRunning));
        OnPropertyChanged(nameof(McpEndpointText));
        OnPropertyChanged(nameof(McpSummaryText));
        OnPropertyChanged(nameof(StatusTip));
        if (StartTrace.Enabled) StartTrace.Mark($"workspace.state.g2 {stateClock.Elapsed.TotalMilliseconds:0.0}");
        RefreshDetailsTabs();
        if (StartTrace.Enabled) StartTrace.Mark($"workspace.state.tabs {stateClock.Elapsed.TotalMilliseconds:0.0}");
        RestoreSessionSurface();
        // 编排状态归工作区：按该工作区服务的最新快照重投影（后台期间的推送可能没落到卡上）。
        ProjectOrchestratorCard(s);
        // 历史列表按工作区恢复：分页缓存与置顶都挂在状态上，切回来直接重投影（无扫描）。
        ApplySessionFilter();
        RestoringState = false;
        // Diff 左栏回到 agent 台账（切工作区后旧的 git 变更集不再属于当前视图）。
        SetDiffFiles(null);
        // 覆盖层里选中的那条属于上一个工作区：收起并清空，等在新工作区里重新点开，
        // 避免画面停在别的仓库的 diff 上。
        if (DiffOpen) DiffOpen = false;
        if (SelectedDiffFile is not null) SelectedDiffFile = null;
        // 命令面板 / @ 提及 / Goal 浮层 / 会话历史都属于切换前的工作区：收起，避免旧查询或旧条目
        // 在新工作区里继续显示；输入历史也按工作区清空，↑ 不会取到另一块仓库的回合。
        PaletteOpen = false;
        if (MentionOpen) MentionOpen = false;
        Composer.CloseSlash();
        if (GoalOpen) GoalOpen = false;
        if (HistoryOpen) HistoryOpen = false;
        HistoryWorkerId = null;
        RenamingSession = null;
        PendingDeleteSession = null;
        InputHistory.Reset();
        WorkerInputHistory.Reset();
        // 活动会话换了一条：宿主据此清选区、按目标会话恢复会话流滚动位置。
        SessionViewChanged?.Invoke(_activeSession);
        // worker 池 / workflow 目录 / 检查器通道都是按工作区建的运行时，窗口级列表要在切过来之后
        // 按本工作区的运行时重建；排到本帧之后，切换关键路径上不加目录扫描。
        QueueWorkspaceRuntimeProjection();
        // 停在该工作区的源代码管理页时补一次扫描。
        if (ShowSourceControlPanel) _ = SourceControl.RefreshAsync();
        RefreshAutomationTurnMarker();
        // 状态栏的 Git 按钮跟着工作区换根目录，后台刷新仓库名 / 分支 / ahead-behind。
        _gitStatus.SetRoot(s.Cwd);
        if (StartTrace.Enabled) StartTrace.Mark($"workspace.state.surface {stateClock.Elapsed.TotalMilliseconds:0.0}");
    }
#pragma warning restore MVVMTK0034

    /// <summary>切工作区后把页头 / 输入卡 / 会话流的镜像指回该工作区自己的活动会话。</summary>
    private void RestoreSessionSurface()
    {
        _session = _activeSession?.Session;
        var runtime = _activeSession;
        if (runtime is not null)
        {
            var pendingApplied = HibernationDraftRouting.ApplyPending(runtime, _pendingHibernationDrafts);
            if (pendingApplied && InputText.Length == 0) InputText = runtime.DraftText;
            if (runtime.HibernationReleased) _ = EnsureHibernatedRestoredAsync(runtime);
        }
        if (runtime is null)
        {
            SetIdleStatus();
            SetTurnUsage(null);
            SessionText = "";
            ActiveSessionTitle = "";
            Composer.ClearQueue();
            PlanEntries = [];
            PlanSummary = "";
            Composer.ClearModels();
            ProjectCommands([]);
            ModelText = "";
            RefreshSessionTabs();
            RefreshTrajectory();
            UpdateReplayBanner();
            return;
        }
        // 工作区切换不经过 ActivateSession：圆环和实时门控在这里按目标会话补一次投影。
        Composer.ResetLiveUsageGate();
        SetTurnUsage(runtime.TurnUsage);
        Composer.AdoptQueue(runtime.Queue);
        PlanEntries = runtime.PlanEntries;
        PlanSummary = runtime.PlanSummary;
        SessionText = string.IsNullOrEmpty(runtime.SessionId) ? runtime.LocalId : runtime.SessionId;
        ActiveSessionTitle = runtime.Title;
        ApplyRuntimeStatus(runtime);
        Composer.ReplaceModels(runtime.Session is { } session ? session.Models : [], runtime);
        // 控件的选区在 ItemsSource Reset 的那一拍被清掉，同一拍再推值会被吞掉（实测切工作区后
        // VM 已是目标模型、ComboBox 仍 index=-1）；排到布局之后清空再落位一次才被接受。
        Composer.ScheduleReplayModelSelection(runtime);
        ProjectCommands(runtime.Commands);
        SyncSessionAgent(runtime);
        AtBottom = runtime.AtBottom;
        RefreshSessionTabs();
        RefreshTrajectory();
        UpdateReplayBanner();
        // 编排状态归工作区：切工作区时胶囊 / 面板按目标工作区的快照重投影。
        NotifyOrchestratorPanel();
    }

    /// <summary>
    /// 建该工作区的运行时（终端 PTY / worker 池 / workflow / 宿主工具桥 / MCP / 记忆与变更台账）。
    /// 只有真的起 agent、开终端、打开 TODO 页或发服务请求时才走到这里；空工作区切过去只换视图与布局（§九 X1）。
    /// </summary>
    private WorkspaceRuntime BuildRuntime(WorkspaceState state)
    {
        var clock = Stopwatch.StartNew();
        // 运行时归工作区：闭包必须捕获这份状态，后台工作区的服务不能读「当前」工作区的会话。
        var runtime = _runtimeFactory.Create(new WorkspaceRuntimeOptions
        {
            Cwd = state.Cwd,
            WorkspaceId = state.WorkspaceId,
            Session = () => state.ActiveSession?.Session,
            Post = Post,
            Log = AddLog,
            McpServersForRole = role => BuildSessionMcpServers(state, role),
            AskUser = (args, ct) => AskUserFromMcpAsync(state, args, ct),
            AppSnapshot = () => BuildAppSnapshot(state),
            // 快照读 / Keep / Undo 都落在这份状态自己的台账上，后台工作区动不到当前工作区的改动。
            ChangeSnapshot = args => ChangeSnapshotFromMcpAsync(state, args),
            ExportSession = (caller, workerId, cwd, includeThoughts, ct) =>
                ExportSessionFromMcpAsync(state, caller, workerId, cwd, includeThoughts, ct),
            ExecutablePath = Program.AgentPath ?? (Program.UseMockAgent ? Program.ResolveMockAgent() : null),
            // worker 与 primary 会话同一条 leader 通道（对齐 ChatACP）：mock agent 不接，
            // 因为 leader 背后是真 grok；--no-leader / --leader-pipe / --leader-socket 一起生效。
            LeaderEnabled = !Program.UseMockAgent && Program.UseLeader,
            LeaderPipe = Program.LeaderPipe,
            LeaderSocket = Program.LeaderSocket,
            Remote = Coax.Acp.Remote.SshRemote.Current is { IsConnected: true } remote ? remote : null,
            LeaderSupervisor = Coax.Acp.Remote.SshRemote.IsActive
                ? null
                : !Program.UseMockAgent && Program.UseLeader
                    ? Coax.Acp.Leader.GrokPrivateLeaderSupervisor.Shared
                    : null,
            MaxWorkers = _agentsConfig.GetInt("workers", "maxWorkers") ?? 0,
            WorkersEnabled = _agentsConfig.GetBool("workers", "enabled") ?? true,
            AllowWorkerSpawn = _agentsConfig.GetBool("workers", "allowWorkerSpawn") ?? false,
            InjectMcpToWorkers = _agentsConfig.GetString("workers", "injectMcpToWorkers") ?? "readonly",
            InjectMcpToPrimary = _agentsConfig.GetBool("workers", "injectMcpToPrimary") ?? true,
            PrimaryCreateLock = PrimaryCreateLock,
            Terminals = AgentTerminals,
            State = state,
            TerminalSnapshotEnabled = TerminalSnapshotEnabled,
            TerminalHistoryEnabled = ShellIntegrationEnabled,
            ShellIntegration = ShellIntegrationEnabled,
            // 命令类工具（run_terminal / terminal_send）只取全局审批策略里的 deny。
            ConfirmPolicy = _confirmPolicy,
            // 宿主 MCP 的目录 / 检索命中路径也进 Quick Open。
            PathSeen = path => QuickOpenService.Touch(state.Cwd, path),
            // A3：MCP 工具面经组合根的工厂构造。
            SurfaceFactory = (options, log) => _mcpSurfaces.Create(options, log),
            // dsh-cua HTTP 中转按需启动：AcpHost 走管道实时取当前工作区的配置快照。
            CuaConfig = () => ResolveCuaRelayConfig(state.Cwd),
            // F5：CLI 的 goto / click 投到 UI 线程；headless 桌面可用，不抢焦点。
            GoTo = (kind, id) => Post(() =>
            {
                if (kind is "file") CliOpenFile(id);
                else CliActivateSession(id);
            }),
            // F5：file / terminal 命令族。同样封送到 UI 线程，headless 下不抢焦点。
            FileOpen = path => Post(() => CliOpenFile(path)),
            FileDiff = (path, staged) => _ui.InvokeAsync(() => CliShowDiff(path, staged)),
            OpenChanged = () => _ui.InvokeAsync(CliOpenChanged),
            TerminalList = () => _ui.InvokeAsync(CliTerminalList),
            TerminalSplit = id => Post(() => CliSplitTerminal(id)),
            TerminalSend = (id, text) => _ui.InvokeAsync(() => CliSendTerminal(id, text)),
            // tui-idle：桥线程按 100 ms 轮询，这里只读运行态与最近输出时刻。
            TerminalIdle = id => _ui.InvokeAsync(() => CliTerminalIdleState(id)),
            // TODO 自动驾驶：调度器需要的会话 / 忙闲 / git 端口都由窗口侧实现。
            TodoHost = () => CreateTodoHost(state),
            // 主从工作区：Master 会话的 worker_* MCP 工具落到窗口侧的槽位 / 会话管理。
            MasterWorker = (name, args, caller, ct) => MasterWorkerMcpAsync(state, name, args, caller, ct),
        });
        state.Runtime = runtime;
        // F8：MCP 工具面的审计结果汇入检查器的「MCP 审计」通道（展示层，落盘由 McpAuditLog 负责）。
        runtime.Surface.AuditRecorded += entry =>
        {
            if (ReferenceEquals(state, _state)) Post(() => Inspector.NoteAudit(entry));
        };
        // 源代码管理页同时列出 Git 表达不了的台账条目（工作区外 / 非 Git 工作区）。
        state.SourceControl.AttachChanges(runtime.Changes);
        StartTrace.Mark($"vm.runtime.built {clock.Elapsed.TotalMilliseconds:0.0}");
        // 改动台账的集合从占位空表换成运行时那份；不通知的话右栏会一直显示空列表。
        if (ReferenceEquals(state, _state))
        {
            OnPropertyChanged(nameof(Changes));
            OnPropertyChanged(nameof(HasChanges));
        }
        if (StartTrace.Enabled && Environment.GetEnvironmentVariable("COAX_LAZY_TRACE") is { Length: > 0 })
        {
            var frames = Environment.StackTrace.Split('\n')
                .Where(line => line.Contains("Coax.Desktop", StringComparison.Ordinal))
                .Take(8).Select(line => line.Trim());
            StartTrace.Mark("vm.runtime.built.stack " + string.Join(" <- ", frames));
        }

        // E3：保留改动要写决策记忆，ChangeTracker 与 MCP 的 host_context 共用同一份 MemoryStore。
        runtime.Changes.Resolved += (_, note) => Post(() => AddLog(note, "churn"));
        // 界面刷新只对该工作区是当前视图时执行：后台工作区的变化由切回去时的镜像补上。
        runtime.Workers.Changed += _ =>
        {
            if (ReferenceEquals(state, _state)) Post(RefreshWorkers);
        };
        // worker 通道：报文进 Inspector，状态变化轻量刷新通道行（AppendInsEvent 里做时间线）。
        // 只收当前工作区的 worker：后台工作区的通道行不在列表里，攒报文只会占内存。
        runtime.Workers.Wire += (id, direction, raw) =>
        {
            if (ReferenceEquals(state, _state)) OnWire(InspectorViewModel.WorkerPrefix + id, direction, raw);
        };
        runtime.Workers.Changed += _ =>
        {
            if (ReferenceEquals(state, _state)) Post(Inspector.RefreshChannelsLight);
        };
        runtime.Workers.Completed += notice =>
        {
            if (ReferenceEquals(state, _state)) Post(() => OnWorkerCompleted(notice));
        };
        runtime.Workflows.Changed += () =>
        {
            if (ReferenceEquals(state, _state)) Post(RefreshWorkflows);
        };

        // 空工作区阶段跳过 worker / workflow 预热（那时还没有运行时）；建好后补一次列表。
        if (state.DeferredStartupDone && ReferenceEquals(state, _state))
        {
            Post(() =>
            {
                RefreshWorkers();
                RefreshWorkflows();
            });
        }
        return runtime;
    }

    /// <summary>
    /// 复核回路（§4.2-2）：送审 → reviewer 出 JSON 裁决 → FAIL 把意见文件注回主会话再进入下一轮。
    /// 送审需要 worker 池，所以按需建（空工作区连页头按钮都不放行）。
    /// 目标工厂在点击时被调用一次：之后的捕获与返工都绑定那个会话。
    /// </summary>
    private ReviewLoopService CreateReviewLoop(WorkspaceState workspace)
    {
        // 回路归创建它的工作区（编排 FAIL 可能来自后台工作区）：worker 池、cwd、目标工厂
        // 与状态投影都必须取这份 state 自己的运行时，不能读「当前」工作区。
        var workers = (workspace.Runtime ?? BuildRuntime(workspace)).Workers;
        // worker 池收成数据接缝：服务只依赖 List / Create / Send / Remove，服务级测试用脚本化替身。
        var ops = workers.ToReviewOps();
        var loop = new ReviewLoopService(
            ops,
            action => Post(action),
            (message, channel) => Post(() => AddLog(message, channel)),
            workspace.Cwd,
            SharedConfig.Home,
            () => workspace.ActiveSession is { } runtime ? CreateReviewTarget(runtime) : null);
        loop.Changed += state =>
        {
            // 目标四态与宿主快照同一帧更新：后台工作区写它自己的 SnapshotCache，不能统一写 _state。
            void Apply()
            {
                ProjectReviewGoal(workspace, state);
                UpdateReviewLoopSnapshot(workspace, state);
            }
            if (_ui.CheckAccess()) Apply();
            else Post(Apply);
        };
        return loop;
    }

    /// <summary>把会话固定成复核目标：快照在会话自己的 UI 线程生成，返工显式投递给它。</summary>
    private ReviewTarget CreateReviewTarget(SessionRuntime runtime) => new(
        runtime.SessionKey,
        runtime.TurnSeq,
        () => new ReviewSnapshot(BuildTranscriptMarkdown(runtime), LastUserText(runtime)),
        () => LastUserText(runtime),
        // 复核返工是宿主回合（ChatACP PromptKind=review_loop）：可见消息，不占用户回合号、
        // 不被编排细调采纳，但它必须驱动下一次捕获（FAIL → 返工 → 再送审）。
        text => SendTextAsync(text, target: runtime, revisionEligible: false, reviewChain: true),
        // C-25 过渡期双匹配：已武装目标同时登记工作区局部键，避免切换期间归属悬空。
        LegacyKey: runtime.LocalId);

    /// <summary>最后一条真实用户原话；宿主注入 / 复核返工 / 恢复通知不算（对齐 hostPromptLedger）。</summary>
    private static string? LastUserText(SessionRuntime runtime) =>
        runtime.Rows.OfType<UserRow>().LastOrDefault(r => r.Source == UserRowSource.User && r.HasText)?.Text;

    /// <summary>
    /// 会话回合结束：真实用户回合与复核回路自己注入的返工回合才让回路捕获；
    /// 普通宿主注入与 auto-continue 都不触发（规格 §3.4）。
    /// 后台工作区 / 后台会话完成后照样触发，不依赖当前视图选中了谁。
    /// 每次结束推进会话自己的回合序号，复核回路按「武装时序号之后的那一回合」判定归属。
    /// </summary>
    private void OnSessionTurnEnd(SessionRuntime runtime)
    {
        var turn = ++runtime.TurnSeq;
        if (!runtime.LastTurnReview) return;
        var owner = _host?.Residents.Values.FirstOrDefault(s => s.Sessions.Contains(runtime)) ?? _state;
        if (owner.ReviewLoop is not { } loop || !loop.WantsTurnEnd(runtime.SessionKey, turn)) return;
        var snapshot = new ReviewSnapshot(BuildTranscriptMarkdown(runtime), LastUserText(runtime));
        loop.OnTurnEnd(runtime.SessionKey, turn, snapshot);
    }

    /// <summary>
    /// 首帧之后的启动预热：cron 调度、worker / workflow 列表、文件树根、自动续跑状态。
    /// 这些都不参与首帧布局，放到 Background 优先级可把窗口出现时间提前。
    /// </summary>
    public void StartDeferredStartup()
    {
        if (_deferredStartupDone) return;
        _deferredStartupDone = true;
        StartTrace.Mark("startup.deferred.begin");
        try
        {
            // loopback 服务（宿主工具桥 + MCP）只在真正起 agent 时才绑端口（EnsureServicesStarted）：
            // 空工作区只需要界面，切过去不该顺手起两个监听。运行时也是按需建的，没建就跳过列表预热。
            // cron 作业按工作区归属：先把作业目标工作区的状态备好，否则到点会按「未驻留」跳过。
            EnsureCronWorkspaceStates();
            if (_cronHost is not null) _cronHost.Start();
            else _automation.StartScheduler();
            if (_state.Runtime is not null)
            {
                RefreshWorkers();
                RefreshWorkflows();
            }
            // 文件树 / 自动化面板按首次可见构造：启动时面板本来就可见才铺根目录，
            // 否则等用户第一次打开（ShowFilesPane → EnsureFileTreeLoaded）。
            if (ShowFilesPanel) EnsureFileTreeLoaded();
        }
        catch (Exception ex)
        {
            AddLog("启动预热失败：" + ex.Message, "startup");
        }
        StartTrace.Mark("startup.deferred.end");
    }

    /// <summary>
    /// 启动指定工作区的 loopback 服务（宿主工具桥 / MCP / VPN 调度）。幂等。
    /// 由首个 agent 或 workflow / worker 调用触发；没有 agent 的工作区一直不启动。
    /// </summary>
    private void EnsureServicesStarted(WorkspaceState workspace)
    {
        // C-21：状态机单飞（0→1）；失败复位到 0 并记录错误，后续调用可重试。
        if (!workspace.TryBeginServicesStart()) return;
        StartTrace.Mark("services.start.begin");
        try
        {
            (workspace.Runtime ??= BuildRuntime(workspace)).StartDeferredServices();
            // VPN 客户端挂在 VM 上（不随运行时建），自动连接同样等首个 agent。
            workspace.Vpn.StartDeferred();
            workspace.CompleteServicesStart();
        }
        catch (Exception ex)
        {
            workspace.FailServicesStart(ex);
            AddLog("服务启动失败：" + ex.Message, "startup");
        }
        StartTrace.Mark("services.start.end");
    }

    private void EnsureServicesStarted() => EnsureServicesStarted(_state);

    /// <summary>
    /// 该工作区最后一个 agent 关闭后停掉两个 loopback 监听（端口 + 清单一起释放）。
    /// 再起 agent 时 <see cref="EnsureServicesStarted(WorkspaceState)"/> 会重新绑端口。
    /// </summary>
    private async Task StopServicesIfIdleAsync(WorkspaceState workspace)
    {
        if (!workspace.ServicesStarted || workspace.Sessions.Count > 0) return;
        workspace.ResetServicesStart();
        StartTrace.Mark("services.stop.begin");
        try
        {
            if (workspace.Runtime is { } runtime) await runtime.StopLoopbackServicesAsync().ConfigureAwait(true);
        }
        catch (Exception ex) { AddLog("服务停止失败：" + ex.Message, "startup"); }
        StartTrace.Mark("services.stop.end");
    }

    /// <summary>首帧后的服务就绪门槛：会话创建要等 MCP 端口分配完成才能构造 mcpServers。</summary>
    private bool _deferredStartupDone
    {
        get => _state.DeferredStartupDone;
        set => _state.DeferredStartupDone = value;
    }
}
