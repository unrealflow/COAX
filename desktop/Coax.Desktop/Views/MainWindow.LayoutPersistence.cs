using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Platform.Storage;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Coax.Acp;
using Coax.Desktop.Controls;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

public partial class MainWindow : Window
{
    /// <summary>
    /// 列几何的宿主：持有 ChatSplitter 的那个栅格。拖动改的是它的列，写回与采纳也必须落在它上面，
    /// 否则「拖动只改一份列定义、读回却读另一份」会让宽度在松手时弹回旧值。
    /// </summary>
    private Grid? LayoutGrid()
        => this.FindControl<GridSplitter>("ChatSplitter")?.Parent as Grid
           ?? this.FindControl<Grid>("AppShell");

    /// <summary>列宽快照（诊断用）：<c>[sidebar,center,splitter,details]</c> 的实际像素宽。</summary>
    private string LayoutColumnsText()
    {
        if (LayoutGrid() is not { } root || root.ColumnDefinitions.Count < 4) return "cols=<none>";
        var c = root.ColumnDefinitions;
        return $"cols=[{c[0].ActualWidth:0.#},{c[1].ActualWidth:0.#}," +
               $"{c[2].ActualWidth:0.#},{c[3].ActualWidth:0.#}] " +
               $"win={ClientSize.Width:0.#} eff={_effectiveDetailsWidth:0.#} applied={_appliedDetailsWidth:0.#}";
    }

    /// <summary>
    /// 布局稳定后的兜底：窗口宽度没变而 details 列宽变了，只可能是拖动中缝的结果。
    /// 此时把列上的实际宽度采纳为偏好，下一次切页签重算列宽才不会把它拨回旧值。
    /// 窗口缩放导致的收窄不采纳（那只是显示让位，偏好保留）。
    /// </summary>
    private void AdoptDetailsWidthFromLayout()
    {
        if (_vm is null || !_vm.DetailsOpen || _vm.DetailsMaximized) return;
        // 只认拖动：切工作区 / 换内容 / 窗口状态变化也会让某一拍的实际列宽与上次写下值不同，
        // 那些过渡值不是用户意图，采纳后会把宽度写回成过渡值（读作「切过去宽度就变了」）。
        if (!_detailsDragging) return;
        if (LayoutGrid() is not { } root || root.ColumnDefinitions.Count < 4) return;
        var actual = root.ColumnDefinitions[3].ActualWidth;
        if (!double.IsFinite(actual) || actual <= 1) return;
        var windowWidth = ClientSize.Width > 0 ? ClientSize.Width : Width;
        if (_appliedWindowWidth <= 0 || Math.Abs(windowWidth - _appliedWindowWidth) > 0.5) return;
        if (Math.Abs(actual - _appliedDetailsWidth) < 1) return;
        if (actual < DetailsCollapseBelow) return;

        var sidebar = root.ColumnDefinitions[0].ActualWidth;
        // 拖动期间只改内存里的偏好：落盘与整窗重排留到松手那一次。
        // 旧实现在这里每 400ms 同步写一次 coax-layout.json（tmp + rename），落点正好在拖动帧里。
        _detailsWidth = Math.Clamp(actual, DetailsMin, DetailsMaxFor(windowWidth, sidebar));
        _appliedDetailsWidth = actual;
        _dragFrames++;
    }

    /// <summary>
    /// 文件面板树列宽：上限跟着右栏宽度走（查看器保底 <see cref="FilesViewerMin"/>），
    /// 用户拖出的宽度记在 LayoutStore；右栏整列收起时按上次的值还原。
    /// </summary>
    private void ApplyFilesTreeWidth(double detailsWidth)
    {
        if (this.FindControl<Grid>("FilesPaneGrid") is not { } grid ||
            grid.ColumnDefinitions.Count < 3) return;
        var available = detailsWidth > 0
            ? detailsWidth
            : _layout.FileTreeWidth + SplitterWidth + FilesViewerMin;
        var max = Math.Max(FilesTreeMin, Math.Min(FilesTreeMax, available - FilesViewerMin - SplitterWidth));
        var width = Math.Clamp(_layout.FileTreeWidth, FilesTreeMin, max);
        grid.ColumnDefinitions[0].Width = new GridLength(width);
        grid.ColumnDefinitions[0].MinWidth = FilesTreeMin;
        grid.ColumnDefinitions[0].MaxWidth = max;
        grid.ColumnDefinitions[1].Width = new GridLength(SplitterWidth);
        grid.ColumnDefinitions[2].MinWidth = 0;
    }

    /// <summary>窄窗布局提示：只在可见性变化时改控件，避免每次布局都触发重绘。</summary>
    private void SetLayoutHint(bool visible, string text)
    {
        if (this.FindControl<Border>("LayoutHint") is not { } hint) return;
        if (hint.IsVisible == visible) return;
        hint.IsVisible = visible;
        if (visible && this.FindControl<TextBlock>("LayoutHintText") is { } label && text.Length > 0)
            label.Text = text;
    }
    /// <summary>把清单里的布局灌进当前工作区的 VM（切工作区时也走这里）。</summary>
    private void RestoreLayoutFor(MainWindowViewModel vm)
    {
        _restoringLayout = true;
        var restoreClock = Stopwatch.StartNew();
        try
        {
            var workspace = _layout.WorkspaceFor(vm.Cwd);
            _sidebarWidth = _layout.SidebarWidth;
            // 面板宽度 / 开合是窗口的属性：工作区只换内容，切过去列宽与开合必须保持不变
            // （按工作区记宽度会让每次切换都把面板改成另一块工作区的值，用户读作「布局被重置」）。
            _detailsWidth = _layout.DetailsWidth;
            vm.SidebarCollapsed = _layout.SidebarCollapsed;
            if (StartTrace.Enabled)
                StartTrace.Mark($"layout.restore.side {restoreClock.Elapsed.TotalMilliseconds:0.0}");
            // 页签集合与活动页签仍按工作区恢复：终端集合先摆好（避免补建多余的一条），
            // 显式空列表也不会被「设 DetailsTab 即打开」重新填上。
            vm.ApplyPaneLayoutState(workspace.DetailsKinds, workspace.DetailsTab, _layout.DetailsOpen,
                workspace.DetailsTerminalTitles, workspace.DetailsActiveTerminal, workspace.DetailsTerminalIds,
                workspace.DetailsTerminalColors, workspace.DetailsTerminalIcons, workspace.PaneTree);
            // 状态栏按钮的显隐是窗口级偏好：恢复清单里的隐藏集合，右键菜单切换时再写回。
            vm.StatusBar.RestoreHidden(_layout.HiddenStatusBarItems);
            // 源代码管理的折叠 / 视图 / 排序：面板懒加载，先挂到工作区状态，首次接线再灌进去。
            vm.PendingScmLayout = workspace.Scm;
            if (StartTrace.Enabled)
                StartTrace.Mark($"layout.restore.panes {restoreClock.Elapsed.TotalMilliseconds:0.0}");
            // 切过去就写盘：SaveLayout 只在切走前跑，写的是上一块工作区；少了这一笔，
            // 切过去直接退出，下次启动会回到上一块工作区。
            var switched = !string.Equals(LayoutStore.WorkspaceKey(_layout.ActiveWorkspace),
                LayoutStore.WorkspaceKey(vm.Cwd), StringComparison.OrdinalIgnoreCase);
            _layout.ActiveWorkspace = vm.Cwd;
            if (switched) ScheduleLayoutSave();
            TraceLayout($"restore cwd={vm.Cwd} window-details={_layout.DetailsWidth:0.#} " +
                        $"open={_layout.DetailsOpen} tab={workspace.DetailsTab} " +
                        $"kinds={(workspace.DetailsKinds is null ? "null" : string.Join(",", workspace.DetailsKinds))} " +
                        $"terms={vm.Terminals.Count} active={vm.ActiveTerminalId} " +
                        $"devAct={vm.ActiveTerminalIndex()}");
        }
        finally
        {
            _restoringLayout = false;
        }
        ApplyLayoutColumns();
        if (StartTrace.Enabled)
            StartTrace.Mark($"layout.restore.done {restoreClock.Elapsed.TotalMilliseconds:0.0}");
    }

    /// <summary>把当前列宽 / 页签 / 窗口 bounds 写回布局清单（原子替换）。</summary>
    /// <param name="persist">
    /// false：只更新内存快照，落盘推到本帧之后。切换工作区时用这一档，避免 UI 线程同步写 JSON。
    /// </param>
    private void SaveLayout(bool persist = true, [CallerMemberName] string caller = "")
    {
        if (_vm is null || _restoringLayout || _shutdownStarted) return;
        _layout.SidebarWidth = _sidebarWidth;
        _layout.SidebarCollapsed = _vm.SidebarCollapsed;
        _layout.DetailsWidth = _detailsWidth;
        _layout.DetailsOpen = _vm.DetailsOpen;
        _layout.DetailsTab = _vm.DetailsTab;
        _layout.HiddenStatusBarItems = _vm.StatusBar.HiddenIds.ToList();
        // 最大化时 Width / Height / Position 是最大化后的值，写回普通 bounds 会让下次还原成整屏。
        _layout.Maximized = WindowState == WindowState.Maximized;
        // 静默取证把窗口停在屏外（-32000）：那一组 bounds 写回用户布局后，下次真实启动会按停放位
        // 开在屏幕外，首帧列宽还会按错误的客户区宽度算一遍（实测 1440 的清单落到 1339 的窗口）。
        if (!Program.ShotQuiet && WindowState == WindowState.Normal)
        {
            if (double.IsFinite(Width) && Width >= 960) _layout.WindowWidth = Width;
            if (double.IsFinite(Height) && Height >= 540) _layout.WindowHeight = Height;
            _layout.WindowX = Position.X;
            _layout.WindowY = Position.Y;
        }
        _layout.ActiveWorkspace = _vm.Cwd;
        // 页签集合 / 活动页签 / 选中会话按工作区各记一份：切回来时恢复该工作区自己的页签。
        // 面板宽度与开合是窗口一份（上面已写），这里不再按工作区写：切工作区只换内容不改列宽。
        var workspace = _layout.WorkspaceFor(_vm.Cwd);
        workspace.DetailsTab = _vm.DetailsTab;
        // 页签条整条记住（终端按条数重复 2）：下次启动右栏摆回与退出时同形的页签。
        workspace.DetailsKinds = new List<int>(_vm.PaneStateSnapshot());
        // 终端的标题与活动项各记一份：只记条数会让多终端在重启后塌回「终端 N」并停在第 N 条。
        workspace.DetailsTerminalTitles = new List<string>(_vm.TerminalTitlesSnapshot());
        workspace.DetailsTerminalIds = new List<string>(_vm.TerminalIdsSnapshot());
        workspace.DetailsTerminalColors = new List<string>(_vm.TerminalColorsSnapshot());
        workspace.DetailsTerminalIcons = new List<string>(_vm.TerminalIconsSnapshot());
        workspace.DetailsActiveTerminal = _vm.ActiveTerminalIndex();
        // 源代码管理的折叠 / 视图 / 排序按工作区记一份（面板还没建过就不写，保持清单里的旧值）。
        if (_vm.SourceControlIfConstructed is { } scm) workspace.Scm = scm.SnapshotLayout();
        // 每次写回记一笔来源：切工作区后宽度被改掉时，靠 caller 判断是谁在 Attach 之后写的新键。
        // D1：主 / 副组分屏随工作区落盘（旧字段照写，兼容只读 DetailsKinds 的旧版本）。
        workspace.PaneTree = _vm.Details.BuildPaneTree();
        TraceLayout($"save caller={caller} persist={persist} cwd={_vm.Cwd} " +
                    $"side={_sidebarWidth:0.#} details={_detailsWidth:0.#} " +
                    $"open={_vm.DetailsOpen} tab={_vm.DetailsTab}");
        if (persist) TryPersistLayout();
        else ScheduleLayoutSave();
        _layoutSaveCount++;
    }

    /// <summary>源代码管理改了折叠 / 视图 / 排序：只更新内存快照，落盘推到本帧之后。</summary>
    private void OnLayoutSaveRequested() => SaveLayout(persist: false);

    /// <summary>B1-4：布局写盘失败不再静默吞掉，记录可读原因后继续运行。</summary>
    private void TryPersistLayout()    {
        try { LayoutStore.Save(_layout); }
        catch (Exception ex)
        {
            Trace.WriteLine($"[layout] 保存失败：{ex.GetType().Name} {ex.Message}");
        }
    }

    /// <summary>布局落盘次数（探针用：打开文件 / 拖动这类高频路径不该每次同步写 JSON）。</summary>
    private int _layoutSaveCount;

    /// <summary>主输入卡折叠计算次数（探针用：拖动期间应被跳过，手势结束补一次）。</summary>
    private int ComposerFits;

    /// <summary>worker 输入卡折叠计算次数（同上，拖动期间应被跳过）。</summary>
    private int WorkerComposerFits;

    private bool _layoutSaveScheduled;

    /// <summary>
    /// 布局落盘推到本帧渲染之后，并合并同一帧内的多次请求。切换工作区是热路径：
    /// 每次切都同步写一份 JSON 会把 40 ms 档的切换再拖长几毫秒。
    /// </summary>
    private void ScheduleLayoutSave()
    {
        if (_layoutSaveScheduled) return;
        _layoutSaveScheduled = true;
        Dispatcher.UIThread.Post(() =>
        {
            _layoutSaveScheduled = false;
            // 期间可能已进入退出流程：那时由 OnClosing 的同步 SaveLayout 负责。
            if (_shutdownStarted) return;
            TryPersistLayout();
        }, DispatcherPriority.Background);
    }

    /// <summary>details 中缝拖动结束：记住新宽度；拖过阈值就整列收起（子树保持挂载）。</summary>
    private void OnDetailsSplitterReleased(object? sender, PointerReleasedEventArgs e)
        => CommitDetailsWidthFromLayout();

    /// <summary>
    /// 把「列上实际拖出来的宽度」写回偏好。GridSplitter 的拖拽由它自己处理指针，
    /// 松手事件未必还能冒到我们的处理函数里 —— 那样只改了列宽、偏好还停在旧值，
    /// 下一次切页签重算列宽时就会把右栏拨回去（用户看到的「范围重置」）。
    /// 所以 PointerReleased / PointerCaptureLost 都以 handledEventsToo 注册，两处都走这里。
    /// </summary>
    private void CommitDetailsWidthFromLayout()
    {
        if (_vm is null || !_vm.DetailsOpen || _vm.DetailsMaximized) return;
        if (LayoutGrid() is not { } root || root.ColumnDefinitions.Count < 4) return;
        var width = root.ColumnDefinitions[3].ActualWidth;
        if (width <= 1) return;
        if (width < DetailsCollapseBelow)
        {
            // 拖到阈值以内即折叠：保留上一次有效宽度，下次打开回到那里。
            _vm.DetailsOpen = false;
            ApplyLayoutColumns();
            SaveLayout();
            return;
        }
        // 松手与丢失捕获各来一次：这一手势已经提交过、宽度也没变就跳过，
        // 免得同一次拖动跑两遍整窗重排 + 两次同步写布局 JSON。
        if (_dragFrames == 0 && Math.Abs(width - _lastCommittedDetailsWidth) < 0.5) return;
        var total = ClientSize.Width > 0 ? ClientSize.Width : Width;
        var sidebar = root.ColumnDefinitions[0].ActualWidth;
        _detailsWidth = Math.Clamp(width, DetailsMin, DetailsMaxFor(total, sidebar));
        TraceLayout($"commit actual={width:0.#} sidebar={sidebar:0.#} " +
                    $"pref={_detailsWidth:0.#} max={DetailsMaxFor(total, sidebar):0.#} dragFrames={_dragFrames}");
        _dragFrames = 0;
        _lastCommittedDetailsWidth = width;
        ApplyLayoutColumns();
        // 手势结束补一次精确跟随：拖动期间输入卡按 24px 量化、选择器折叠被跳过。
        SyncComposerWidthFromLayout();
        ApplyWorkerComposerFit();
        SaveLayout();
    }

    /// <summary>details 中缝双击：回到默认 720。</summary>
    private void OnDetailsSplitterDoubleTapped(object? sender, TappedEventArgs? e)
    {
        _detailsWidth = DetailsDefault;
        ApplyLayoutColumns();
        SaveLayout();
        if (e is not null) e.Handled = true;
    }
    // ── 左栏中缝：拖动改列宽、双击回默认 280 ──

    private bool _sidebarDragging;
    private double _sidebarDragStartX;
    private double _sidebarDragStartWidth;

    private void OnSidebarSplitterPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_vm is null || _vm.SidebarCollapsed) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _sidebarDragging = true;
        _sidebarDragStartX = e.GetPosition(this).X;
        _sidebarDragStartWidth = Math.Max(SidebarMin, _sidebarWidth);
        e.Pointer.Capture(sender as IInputElement);
        e.Handled = true;
    }

    private void OnSidebarSplitterMoved(object? sender, PointerEventArgs e)
    {
        if (!_sidebarDragging || _vm is null) return;
        var available = ClientSize.Width > 0 ? ClientSize.Width : Width;
        // 只有 details 真正占着宽度时才为它留位；窄窗下整列已自动关闭，不能再压 sidebar。
        var details = _vm.DetailsOpen && !_vm.DetailsMaximized && _effectiveDetailsWidth > 0
            ? Math.Clamp(_effectiveDetailsWidth, DetailsMin, DetailsMaxFor(available, _sidebarWidth))
            : 0;
        var hardMax = _vm is { DetailsMaximized: true, DetailsOpen: true }
            ? SidebarMaxCeiling
            : SidebarMaxFor(available, details);
        var raw = _sidebarDragStartWidth + e.GetPosition(this).X - _sidebarDragStartX;
        // 拖过阈值即收 rail：不再卡在 SidebarMin，「收到最左」与「折叠」是同一个手势。
        if (raw < SidebarCollapseBelow)
        {
            _sidebarDragging = false;
            e.Pointer.Capture(null);
            _narrowExpanded = false;
            _vm.SidebarCollapsed = true;
            ApplyLayoutColumns();
            SaveLayout();
            e.Handled = true;
            return;
        }
        var next = Math.Clamp(raw, SidebarMin, Math.Min(SidebarMaxCeiling, hardMax));
        if (Math.Abs(next - _sidebarWidth) < 0.5) return;
        _sidebarWidth = next;
        _narrowExpanded = available < AutoCollapseBelow;
        ApplyLayoutColumns();
        e.Handled = true;
    }
    private void OnSidebarSplitterReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_sidebarDragging) return;
        _sidebarDragging = false;
        e.Pointer.Capture(null);
        SaveLayout();
        e.Handled = true;
    }

    private void OnSidebarSplitterDoubleTapped(object? sender, TappedEventArgs? e)
    {
        _sidebarWidth = SidebarDefault;
        ApplyLayoutColumns();
        SaveLayout();
        if (e is not null) e.Handled = true;
    }

    /// <summary>文件面板中缝拖动结束：记住树列宽（与右栏共享同一套上限求值）。</summary>
    private void OnFilesTreeSplitterReleased(object? sender, PointerReleasedEventArgs e)
        => CommitFilesTreeWidth();

    /// <summary>把文件树列的实际宽度写回布局清单；松手与丢失捕获都走这里。</summary>
    private void CommitFilesTreeWidth()
    {
        if (this.FindControl<Grid>("FilesPaneGrid") is not { } grid ||
            grid.ColumnDefinitions.Count < 3) return;
        var width = grid.ColumnDefinitions[0].ActualWidth;
        if (width > 1) _layout.FileTreeWidth = Math.Clamp(width, FilesTreeMin, FilesTreeMax);
        ApplyLayoutColumns();
        SaveLayout();
    }

    private void OnFilesTreeSplitterDoubleTapped(object? sender, TappedEventArgs? e)
    {
        _layout.FileTreeWidth = 280;
        ApplyLayoutColumns();
        SaveLayout();
        if (e is not null) e.Handled = true;
    }
    // ── 右栏页签：关闭由每条页签自己的 × 负责（VS Code 式），不再挂整条的右键菜单 ──

    // 左栏的 agent 行按工作区分组，跨工作区没有「排序」语义：原先的会话标签拖动排序已随旧列表移除。

    /// <summary>C2 计划反馈：把焦点交回主 composer 输入框。</summary>
    private void OnComposerFocusRequested()
    {
        if (this.FindControl<TextBox>("ComposerInput") is not { } input) return;
        Dispatcher.UIThread.Post(() =>
        {
            input.Focus();
            input.CaretIndex = input.Text?.Length ?? 0;
        }, DispatcherPriority.Input);
    }

    /// <summary>
    /// 焦点交给输入卡并把光标落在指定位置（null = 末尾）：「添加到对话 / 插入引用」之后
    /// 必须停在新插入段之后，不能像 <see cref="OnComposerFocusRequested"/> 那样无条件跳到末尾。
    /// </summary>
    private void OnComposerFocusWithCaretRequested(int? caret)
    {
        if (this.FindControl<TextBox>("ComposerInput") is not { } input) return;
        Dispatcher.UIThread.Post(() =>
        {
            input.Focus();
            var length = input.Text?.Length ?? 0;
            var at = Math.Clamp(caret ?? length, 0, length);
            input.SelectionStart = at;
            input.SelectionEnd = at;
            input.CaretIndex = at;
        }, DispatcherPriority.Input);
    }

    /// <summary>
    /// 把输入卡的光标位置回写给 VM：插入引用按它落点（dsh 0.2.3-alpha.1「在当前光标处插入」）。
    /// TextBox 没有 SelectionChanged 事件，选区变化只能靠属性变更通知。
    /// </summary>
    private void HookComposerCaret()
    {
        var box = this.FindControl<TextBox>("ComposerInput");
        if (ReferenceEquals(box, _composerCaretBox)) return;
        if (_composerCaretBox is not null)
            _composerCaretBox.PropertyChanged -= OnComposerSelectionChanged;
        _composerCaretBox = box;
        if (box is not null) box.PropertyChanged += OnComposerSelectionChanged;
    }

    private TextBox? _composerCaretBox;

    private void OnComposerSelectionChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (_vm is not { } vm || sender is not TextBox box) return;
        if (e.Property != TextBox.SelectionStartProperty && e.Property != TextBox.SelectionEndProperty) return;
        // 主动作是「记住用户把光标放在哪」：之后从文件树 / 会话栏插入引用时用它。
        vm.Composer.CaretIndex = box.CaretIndex;
    }

    // ── agent 终端条带（P1/P2）：跨工作区跳转 + 输出抽屉自动滚到底 ──

    private void OnAgentTerminalFocusRequested(string path, string? entryId) =>
        _ = FocusAgentTerminalInWorkspaceAsync(path, entryId);

    private async Task FocusAgentTerminalInWorkspaceAsync(string path, string? entryId)
    {
        var vm = await OpenWorkspaceInProcessAsync(path, null).ConfigureAwait(true);
        vm?.FocusAgentTerminals(entryId);
    }

    /// <summary>
    /// 条目抽屉展开后把内层滚动条拉到底：抽屉在 DataTemplate 里，滚动条不在窗口 namescope 里，
    /// 只能按类名 + DataContext 在可视树里找（找到最后一个：嵌套时以最内层为准）。
    /// </summary>
    private void OnAgentTerminalDrawerOpened(AgentTerminalEntry entry)
    {
        if (!AgentEntryVisible(entry)) return;
        ScrollAgentTerminalDrawer(entry, immediate: true);
    }

    /// <summary>
    /// 抽屉展开期间每批新输出继续跟随（合批在注册表侧，100 ms / 4 KB）。
    /// 走平滑跟随：用户上翻查看历史后，新输出不得把他瞬时拽回底部（ChatACP 的 browsing 语义）。
    /// </summary>
    private void OnAgentTerminalOutputAppended(AgentTerminalEntry entry)
    {
        if (!entry.IsExpanded || !AgentEntryVisible(entry)) return;
        ScrollAgentTerminalDrawer(entry, immediate: false);
    }

    /// <summary>
    /// 只有当前工作区的记录、而且「Agent 运行」页真的在前台时才动抽屉滚动条。
    /// 后台工作区的输出仍在合批推送：不加这道闸，它会顺着可视树找到上一块工作区的旧页面，
    /// 把用户正在读的位置挪走。
    /// </summary>
    private bool AgentEntryVisible(AgentTerminalEntry entry)
    {
        if (_vm is not { ShowAgentRunsPanel: true } vm) return false;
        return entry.WorkspaceId is not { Length: > 0 } ws
            || string.Equals(ws, vm.WorkspaceId, StringComparison.Ordinal);
    }

    /// <summary>
    /// 把指定条目的抽屉滚到底：抽屉在 DataTemplate 里，滚动条不在窗口 namescope 里，
    /// 只能按类名 + DataContext 在可视树里找（找到最后一个：嵌套时以最内层为准）。
    /// <paramref name="immediate"/> 只在「刚展开」时用：直接落底并恢复跟随，之后的输出走平滑追帧。
    /// </summary>
    private void ScrollAgentTerminalDrawer(AgentTerminalEntry entry, bool immediate)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (TryScrollAgentDrawer(entry, immediate)) return;
            // 虚拟化把这一行回收了：先让页面把它滚进视口，下一拍再找抽屉。
            if (this.FindControl<AgentRunPageView>("AgentRunsView") is { } page &&
                page.ScrollToTurn(entry.Id))
            {
                Dispatcher.UIThread.Post(() => TryScrollAgentDrawer(entry, immediate), DispatcherPriority.Background);
            }
        }, DispatcherPriority.Background);
    }

    /// <summary>按行 id 在可视树里找这条记录的抽屉滚动条并拉到底；没实体化时返回 false。</summary>
    private bool TryScrollAgentDrawer(AgentTerminalEntry entry, bool immediate)
    {
        ScrollViewer? target = null;
        foreach (var viewer in this.GetVisualDescendants().OfType<ScrollViewer>())
        {
            if (!viewer.Classes.Contains("agentTermDrawerScroll")) continue;
            if (viewer.DataContext is not AgentRunTurnRow row) continue;
            if (!string.Equals(row.Id, entry.Id, StringComparison.Ordinal)) continue;
            target = viewer;
        }
        if (target is null) return false;
        target.UpdateLayout();
        TranscriptAutoScroll.SetEnabled(target, true);   // 模板实例首次出现时补挂（XAML 已声明，幂等）
        if (immediate)
            TranscriptAutoScroll.Follow(target, immediate: true);   // 刚展开：直接落底并恢复跟随
        else
            TranscriptAutoScroll.NotifyStreaming(target);           // 后续批量输出：只在 following 态平滑追
        return true;
    }


    /// <summary>C16：Ctrl+Shift+F 打开文件树后，把焦点放到筛选框并全选，直接输入即筛。</summary>
    /// <summary>文件树点击：先走合并落位，再把文件页签补进页签条与侧栏状态。</summary>
    private void OnFileOpenRequested(string file)
    {
        var vm = _vm;
        if (vm is null || !File.Exists(file)) return;
        OpenFileIn(vm, file);
        vm.ShowFilesPane();
    }

    private void OnFileTreeSearchFocusRequested()
    {
        // 面板宿主的 Content 只在可见时才赋值：刚打开文件页签的这一拍文件树视图还没挂上，
        // 先补一次宿主挂载，再交给面板自己聚焦（面板内部按帧重试到筛选框出现）。
        MaterializePaneHosts();
        var panel = this.GetVisualDescendants().OfType<FileTreePanel>()
            .FirstOrDefault(p => p.IsEffectivelyVisible);
        if (panel is not null)
        {
            panel.FocusFilter();
            return;
        }
        TryFocusFileTreeFilter(0);
    }

    /// <summary>
    /// 把焦点落到文件树筛选框。<c>FtFilter</c> 在懒加载模板里：第一次打开文件页签的那一拍
    /// 可视树里还没有它（原实现 Background 一拍找不到就直接 return，焦点留在输入卡，
    /// 探针 39b 长期是这个结果）。这里按帧重试几次，找到即聚焦。
    /// </summary>
    private void TryFocusFileTreeFilter(int attempt)
    {
        Dispatcher.UIThread.Post(() =>
        {
            // 只认右栏「文件」页签里那一个筛选框：副组页（SecondaryFilesTemplate）里还有一份
            // 同名 FtFilter，按可视树 FirstOrDefault 可能抓到那一份，焦点就落到别的窗口去了。
            var scope = FindNamed<ContentControl>("FilesTreeHost") is { } host ? (Visual)host : this;
            var filter = scope.GetVisualDescendants().OfType<TextBox>()
                .FirstOrDefault(t => t.Name == "FtFilter" && t.IsEffectivelyVisible);
            if (filter is null)
            {
                if (attempt < 6) TryFocusFileTreeFilter(attempt + 1);
                return;
            }
            filter.Focus();
            filter.SelectAll();
        }, attempt == 0 ? DispatcherPriority.Background : DispatcherPriority.Loaded);
    }

    /// <summary>焦点是否落在终端面板内（决定 Ctrl+Shift+F 归终端搜索还是文件树搜索）。</summary>
    private bool IsTerminalFocused()
    {
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        return focused is Visual visual &&
               visual.GetSelfAndVisualAncestors().Any(a => a is TerminalPanel);
    }

    /// <summary>当前可见的终端面板（页签切换只改可见性，所以可见的那一块就是活动页签）。</summary>
    private TerminalPanel? ActiveTerminalPanel() =>
        this.GetVisualDescendants().OfType<TerminalPanel>()
            .FirstOrDefault(p => p.IsEffectivelyVisible);

    /// <summary>点遮罩关掉全部覆盖层（与 ChatACP 的浮层行为一致）。</summary>
    private void OnScrimPressed(object? sender, PointerPressedEventArgs e)
    {
        _vm?.CloseOverlaysCommand.Execute(null);
        e.Handled = true;
    }

    private void OnQuickOpenScrimPressed(object? sender, PointerPressedEventArgs e)
    {
        _vm?.CloseQuickOpenCommand.Execute(null);
        e.Handled = true;
    }

    /// <summary>最近一次指针命中的可折叠行：`e` / `E` / `l` / `h` 的落点。</summary>
    private TranscriptRow? _foldTarget;

    /// <summary>最近一次指针命中的助手行：`r` 切换原始 markdown 的落点。</summary>
    private AssistantRow? _rawTarget;

    /// <summary>选中反白：同一时刻只保留一行。</summary>
    private TranscriptRow? _selectedRow;

    private void OnFoldPointerTarget(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is not Control source) return;
        // 「显示更早」按下的那一刻先记下阅读位置：命令在松手时才执行，锚点必须早于行插入。
        if (IsLoadEarlierControl(source))
        {
            BeginTranscriptAnchor(null, prepend: true);
            return;
        }
        if (source.DataContext is TranscriptRow row) SelectPointerTarget(row);
    }

    /// <summary>「显示更早」按钮本身或其内部文本：按下先锚定，命令随后把历史插到头部。</summary>
    private static bool IsLoadEarlierControl(Control source) =>
        source.Classes.Contains("loadEarlier") ||
        source.GetVisualAncestors().OfType<Control>().Any(a => a.Classes.Contains("loadEarlier"));

    /// <summary>U-03：自动化 peer 的 ISelectionItemProvider.Select 走与指针相同的落点选择路径。</summary>
    internal void SelectRowForAutomation(TranscriptRow row) => SelectPointerTarget(row);

    /// <summary>指针命中的落点选择（选中反白 + e/E/l/h/r 的目标）；键盘探针走同一条路径。</summary>
    private void SelectPointerTarget(TranscriptRow row)
    {
        if (!ReferenceEquals(_selectedRow, row))
        {
            if (_selectedRow is not null) _selectedRow.IsSelected = false;
            _selectedRow = row;
            row.IsSelected = true;
        }
        if (row is AssistantRow assistant) _rawTarget = assistant;
        if (row is ThoughtRow or ToolRow or ToolBatchRow or TruncationRow)
            _foldTarget = row;
    }

    /// <summary>
    /// 表头单击：一次 Click 走一次 next_fold_mode，并把被点的行锚在视口原位。
    /// 双击就是两次单击（ChatACP 的 onClick 语义），不再有 500 ms 双击窗口。
    /// </summary>
    public void ToggleRowFold(object context)
    {
        if (context is not TranscriptRow row) return;
        SelectPointerTarget(row);
        if (!IsMainTranscriptRow(row))
        {
            ToggleFold(row);
            return;
        }
        BeginTranscriptAnchor(row);
        if (ToggleFold(row)) _vm?.NormalizeDisplayRuns();
    }

    /// <summary>主会话流里点子代理行：打开工作台并切到该子代理的只读旁观会话。</summary>
    internal void OpenSubagentSpectator(ToolRow row) => _vm?.OpenWorkbenchSpectator(row);

    /// <summary>一次折叠切换（返回是否真的改了状态）；表头点击与 e / E 共用。</summary>
    private static bool ToggleFold(TranscriptRow row)
    {
        switch (row)
        {
            case ThoughtRow thought: thought.CycleFold(); return true;
            case ToolRow tool: tool.CycleFold(); return true;
            case ToolBatchRow batch: batch.IsOpen = !batch.IsOpen; return true;
            case TruncationRow truncation: truncation.IsOpen = !truncation.IsOpen; return true;
            default: return false;
        }
    }

    private void ToggleFoldTarget()
    {
        if (_foldTarget is not { } target)
        {
            ToggleAllFolds();
            return;
        }
        ToggleRowFold(target);
    }

    /// <summary>`r`：当前选中的助手行在渲染 markdown 与原始源文本之间切换。</summary>
    private void ToggleRawTarget()
    {
        if (_rawTarget is { } assistant) assistant.RawMode = !assistant.RawMode;
    }

    /// <summary>X-04：右键菜单里的折叠 / 原始 Markdown 入口，与 E / l / h / r 共用同一套目标。</summary>
    private void HookTranscriptMenu(Controls.TranscriptSelection selection)
    {
        selection.FoldRowRequested -= OnTranscriptMenuFoldRow;
        selection.FoldRowRequested += OnTranscriptMenuFoldRow;
        selection.RawRowRequested -= OnTranscriptMenuRawRow;
        selection.RawRowRequested += OnTranscriptMenuRawRow;
        selection.HintRequested -= OnTranscriptSelectionHint;
        selection.HintRequested += OnTranscriptSelectionHint;
    }

    private void OnTranscriptSelectionHint(string message) => _vm?.ShowToast(message);

    private void OnTranscriptMenuFoldRow(TranscriptRow? row)
    {
        if (row is null) return;
        if (row is not (ThoughtRow or ToolRow or ToolBatchRow or TruncationRow))
        {
            _vm?.ShowToast("This row has nothing to fold");
            return;
        }
        ToggleRowFold(row);
    }

    private void OnTranscriptMenuRawRow(AssistantRow? row)
    {
        if (row is not null) SelectPointerTarget(row);
        if (_rawTarget is null)
        {
            _vm?.ShowToast("Click an assistant reply first, then view the raw Markdown");
            return;
        }
        ToggleRawTarget();
    }

    private void SetFoldTarget(FoldMode mode)
    {
        if (_foldTarget is not { } target) return;
        if (IsMainTranscriptRow(target)) BeginTranscriptAnchor(target);
        switch (target)
        {
            // 收起走各块自己的 collapse_mode：运行中的思考 / Bash / 通用工具保留预览档。
            case ThoughtRow thought:
                thought.SetFoldMode(mode == FoldMode.Collapsed ? thought.CollapseTarget() : mode);
                break;
            case ToolRow tool:
                tool.SetFoldMode(mode == FoldMode.Collapsed ? tool.CollapseTarget() : mode);
                break;
            case ToolBatchRow batch: batch.IsOpen = mode == FoldMode.Expanded; break;
            case TruncationRow truncation: truncation.IsOpen = mode == FoldMode.Expanded; break;
        }
    }

    /// <summary>E：所有可折叠行一起展开 / 收起（Grok 的 ToggleExpandAll）。</summary>
    private void ToggleAllFolds()
    {
        if (_vm is not { } vm) return;
        // 焦点在右栏 worker 面板时，批量键作用于该面板的会话流（与主 Chat 同一套判定）。
        if (WorkerPanelFocused())
        {
            var workerExpand = vm.WorkerTranscript.Any(row => row switch
            {
                ThoughtRow thought => thought.FoldMode == FoldMode.Collapsed,
                ToolRow tool => tool.IsFoldable && tool.FoldMode == FoldMode.Collapsed,
                _ => false,
            });
            var workerMode = workerExpand ? FoldMode.Expanded : FoldMode.Collapsed;
            foreach (var row in vm.WorkerTranscript)
            {
                switch (row)
                {
                    case ThoughtRow thought: thought.SetFoldMode(workerMode); break;
                    case ToolRow tool: tool.SetFoldMode(workerMode); break;
                }
            }
            return;
        }
        BeginTranscriptAnchor(BulkAnchorRow());
        // Grok 只把 Collapsed 视为可展开：运行中的 Truncated（这里叫 Preview）不算折叠。
        var expand = vm.Rows.Any(row => row switch
        {
            ThoughtRow thought => thought.FoldMode == FoldMode.Collapsed,
            ToolRow tool => tool.IsFoldable && tool.FoldMode == FoldMode.Collapsed,
            _ => false,
        });
        vm.SetAllFolds(expand);
    }

    /// <summary>焦点是否落在右栏 worker 面板（头 / 会话标签 / 会话流）内部。</summary>
    private bool WorkerPanelFocused()
    {
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Visual;
        for (var visual = focused; visual is not null; visual = visual.GetVisualParent())
            if (string.Equals((visual as Control)?.Name, "WorkerView", StringComparison.Ordinal))
                return true;
        return false;
    }

    /// <summary>Ctrl+E：只切思考块（Grok 的 ExpandAllThinking；粘性态与截断组由 VM 统一处理）。</summary>
    private void ToggleAllThinking()
    {
        if (_vm is null) return;
        if (WorkerPanelFocused())
        {
            var thoughts = _vm.WorkerTranscript.OfType<ThoughtRow>().ToList();
            // 与主会话同一判定：存在 Collapsed 思考时展开，否则一律收起。
            var workerExpand = thoughts.Any(t => t.FoldMode == FoldMode.Collapsed);
            var workerTarget = workerExpand ? FoldMode.Expanded : FoldMode.Collapsed;
            _vm.WorkerThinkingFoldMode = workerTarget;
            foreach (var thought in thoughts) thought.SetFoldMode(workerTarget);
            return;
        }
        BeginTranscriptAnchor(BulkAnchorRow());
        _vm.ToggleAllThinkingCommand.Execute(null);
    }

    /// <summary>批量折叠（E / Ctrl+E）的锚点：优先选区，其次视口最上面的顶层行。</summary>
    private TranscriptRow? BulkAnchorRow()
    {
        if (_selectedRow is { } selected && IsMainTranscriptRow(selected) && PresenterTop(selected) is not null)
            return selected;
        var visible = VisibleTopLevelRows(1);
        return visible.Count > 0 ? visible[0].Row : null;
    }

    private bool IsMainTranscriptRow(TranscriptRow row)
    {
        if (_vm is null) return false;
        if (_vm.DisplayRows.Contains(row)) return true;
        foreach (var batch in _vm.DisplayRows.OfType<ToolBatchRow>())
            if (batch.Entries.Contains(row)) return true;
        foreach (var group in _vm.DisplayRows.OfType<TruncationRow>())
            if (group.Items.Contains(row)) return true;
        return false;
    }

    /// <summary>
    /// 用户主动改布局前记下视口锚点：首选被点的行（它的顶边在视口里的位置），
    /// 行被吞并 / 并进组头时退回视口最上面的顶层行；「显示更早」用内容高度差。
    /// 锚定期间挂起 TranscriptAutoScroll 的追底，否则展开后又被拽回底部。
    /// </summary>
    private void BeginTranscriptAnchor(TranscriptRow? row, bool prepend = false)
    {
        EndTranscriptAnchor();
        var scroll = _scroll;
        if (scroll is null || TranscriptList is null) return;

        _anchorActive = true;
        _anchorPrepend = prepend;
        _anchorOffset = scroll.Offset.Y;
        _anchorExtent = scroll.Extent.Height;
        _anchorExtentLast = scroll.Extent.Height;
        _anchorTicks = 0;
        _anchorStable = 0;
        _anchorTargetPending = false;
        _anchorShifted = false;
        _anchorPrimary = row;
        _anchorPrimaryTop = double.NaN;
        _anchorPrimaryPresenter = null;
        _anchorRows.Clear();

        if (!prepend)
        {
            var primaryPresenter = row is null ? null : FindRowPresenter(row);
            var rowTop = primaryPresenter is null ? null : PresenterTop(primaryPresenter);
            if (row is not null && primaryPresenter is not null && rowTop is { } top)
            {
                _anchorPrimaryPresenter = primaryPresenter;
                _anchorPrimaryTop = top;
                _anchorRows.Add((row, top, primaryPresenter));
            }
            foreach (var (candidate, candidateTop, candidatePresenter) in VisibleTopLevelRows(6))
            {
                if (row is not null && ReferenceEquals(candidate, row)) continue;
                // 只用点击行上方的行做备选：锚住下方的行会把视口往下拽，
                // 点击的表头反而跑出视口。
                if (rowTop is { } limit && candidateTop > limit + 1) continue;
                _anchorRows.Add((candidate, candidateTop, candidatePresenter));
            }
        }

        TranscriptAutoScroll.HoldForLayout(scroll);
        _anchorTimer.Start();
    }

    private void EndTranscriptAnchor()
    {
        if (!_anchorActive) return;
        _anchorActive = false;
        _anchorTimer.Stop();
        _anchorRows.Clear();
        _anchorPrimary = null;
        _anchorPrimaryPresenter = null;
        _anchorPrimaryTop = double.NaN;
        _anchorTargetPending = false;
        if (_scroll is not null)
        {
            TranscriptAutoScroll.ReleaseLayoutHold(_scroll);
            // 用户点开的内容把视口留在了原地：跟随态要松开，下一片流式内容不得把它拽回底部。
            if (_anchorShifted) TranscriptAutoScroll.DetachFollow(_scroll);
        }
        _anchorShifted = false;
    }

    /// <summary>
    /// 每帧读一次真实几何：锚点行回到点击时的视口位置即停。
    /// 只用可信几何写偏移：行未实现时等它重新实现，目标超出瞬时 extent 时等 extent 恢复。
    /// 连续 6 拍没有可信位移才提前结束，上限 90 拍。
    /// </summary>
    private void AnchorTick()
    {
        var scroll = _scroll;
        if (!_anchorActive || scroll is null)
        {
            EndTranscriptAnchor();
            return;
        }

        _anchorTicks++;
        if (_anchorPrepend) TickPrependAnchor(scroll);
        else TickRowAnchor(scroll);

        if (_anchorTicks >= 90 || _anchorStable >= 6)
        {
            // 收尾把最后一次未兑现的目标再写一次；仍不可达时由 ScrollViewer 自己夹住。
            if (_anchorTargetPending)
            {
                WriteAnchoredOffset(_anchorTarget);
                _anchorTargetPending = false;
            }
            EndTranscriptAnchor();
        }
    }

    /// <summary>头部补行：内容整体下移，偏移按 extent 增量同量右移；以点击前偏移为基准，多拍重复写同值幂等。</summary>
    private void TickPrependAnchor(ScrollViewer scroll)
    {
        var extentNow = scroll.Extent.Height;
        var extentMoved = Math.Abs(extentNow - _anchorExtentLast) > 0.5;
        _anchorExtentLast = extentNow;
        var delta = extentNow - _anchorExtent;
        if (Math.Abs(delta) > 0.5)
        {
            var before = scroll.Offset.Y;
            WriteAnchoredOffset(_anchorOffset + delta);
            if (Math.Abs(scroll.Offset.Y - before) > 0.5) _anchorShifted = true;
            _anchorStable = 0;
        }
        else if (extentMoved)
        {
            _anchorStable = 0;
        }
        else
        {
            _anchorStable++;
        }
    }

    /// <summary>
    /// 单行折叠：被点的行在自己的原位收缩 / 展开时行顶不变，任何行顶位移都来自
    /// 追底、内容上方增删或虚拟化重估。只按真实测到的行顶修正，目标必须落在当前 extent 内。
    /// </summary>
    private void TickRowAnchor(ScrollViewer scroll)
    {
        var extentNow = scroll.Extent.Height;
        var extentMoved = Math.Abs(extentNow - _anchorExtentLast) > 0.5;
        _anchorExtentLast = extentNow;

        if (TryMeasureAnchor(out var delta, out var trusted))
        {
            // 被点行被原位吸收（并进组头）时退回它在视口上方的行；这类行只用来兜底，
            // 位移超过一屏视为虚拟化重估，不写。
            var limit = trusted ? double.PositiveInfinity : Math.Max(scroll.Viewport.Height, 200);
            if (Math.Abs(delta) <= limit)
            {
                if (Math.Abs(delta) > 0.5)
                {
                    _anchorTarget = scroll.Offset.Y + delta;
                    if (!TryApplyAnchorTarget(scroll)) _anchorTargetPending = true;
                    _anchorStable = 0;
                    return;
                }
                // 行顶回到原位，但 extent 还在动时不收手：下一拍可能再次被夹。
                if (extentMoved)
                {
                    _anchorStable = 0;
                }
                else
                {
                    _anchorStable++;
                    _anchorTargetPending = false;
                }
                return;
            }
        }

        // 行被整理移出虚拟化窗口，或行顶位移过大：这一拍几何不可信，等布局落定。
        // 早写点击前偏移会被编排中的瞬时 extent 夹住，extent 恢复后也回不来。
        _anchorStable = 0;
        if (_anchorTicks >= 12)
        {
            _anchorTarget = _anchorOffset;
            if (!TryApplyAnchorTarget(scroll)) _anchorTargetPending = true;
        }
    }

    /// <summary>优先测被点的行（精确几何），其次用它上方的行兜底（虚拟化重估时不可全信）。</summary>
    private int _anchorPresenterLookups;

    internal int AnchorPresenterLookupsForTest => _anchorPresenterLookups;

    private bool TryMeasureAnchor(out double delta, out bool trusted)
    {
        var primaryPresenter = _anchorPrimaryPresenter;
        var ok = TryMeasureAnchorCore(_anchorPrimary, _anchorPrimaryTop, ref primaryPresenter, _anchorRows,
            FindRowPresenter, PresenterTop, IsUsableAnchorPresenter,
            out delta, out trusted, ref _anchorPresenterLookups);
        _anchorPrimaryPresenter = primaryPresenter;
        return ok;
    }

    /// <summary>锚定窗口测量核心（静态提取便于单测计数）：presenter 缓存可用时不重查。</summary>
    internal static bool TryMeasureAnchorCore(
        TranscriptRow? primary, double primaryTop,
        ref TranscriptRowHost? primaryPresenter,
        List<(TranscriptRow Row, double Top, TranscriptRowHost? Presenter)> anchorRows,
        Func<TranscriptRow, TranscriptRowHost?> findPresenter,
        Func<TranscriptRowHost, double?> presenterTop,
        Func<TranscriptRowHost?, TranscriptRow, bool> isUsable,
        out double delta, out bool trusted,
        ref int lookupCount)
    {
        if (primary is not null && !double.IsNaN(primaryTop))
        {
            var presenter = primaryPresenter;
            if (!isUsable(presenter, primary))
            {
                lookupCount++;
                presenter = findPresenter(primary);
            }
            if (presenter is not null)
            {
                primaryPresenter = presenter;
                if (presenterTop(presenter) is { } now)
                {
                    delta = now - primaryTop;
                    trusted = true;
                    return true;
                }
            }
        }
        for (var i = 0; i < anchorRows.Count; i++)
        {
            var (row, top, cached) = anchorRows[i];
            if (ReferenceEquals(row, primary)) continue;
            var presenter = cached;
            if (!isUsable(presenter, row))
            {
                lookupCount++;
                presenter = findPresenter(row);
            }
            if (presenter is null) continue;
            anchorRows[i] = (row, top, presenter);
            if (presenterTop(presenter) is not { } now) continue;
            delta = now - top;
            trusted = false;
            return true;
        }
        delta = 0;
        trusted = false;
        return false;
    }

    /// <summary>目标落在当前 extent 内才写；被瞬时 extent 夹住的保留目标，等 extent 恢复后补写。</summary>
    private bool TryApplyAnchorTarget(ScrollViewer scroll)
    {
        var max = Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height);
        if (_anchorTarget < -0.5 || _anchorTarget > max + 0.5) return false;
        var before = scroll.Offset.Y;
        WriteAnchoredOffset(_anchorTarget);
        if (Math.Abs(scroll.Offset.Y - before) > 0.5) _anchorShifted = true;
        _anchorTargetPending = false;
        return true;
    }

    private void WriteAnchoredOffset(double y)
    {
        var scroll = _scroll;
        if (scroll is null) return;
        var max = Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height);
        var next = Math.Clamp(y, 0, max);
        if (Math.Abs(next - scroll.Offset.Y) > 0.1)
            scroll.Offset = new Vector(scroll.Offset.X, next);
    }

    internal static bool IsUsableAnchorPresenter(TranscriptRowHost? presenter, TranscriptRow row) =>
        presenter is not null &&
        ReferenceEquals(presenter.DataContext, row) &&
        presenter.Bounds.Height > 0 &&
        presenter.IsEffectivelyVisible &&
        presenter.IsAttachedToVisualTree();

    private double? PresenterTop(TranscriptRow row) =>
        FindRowPresenter(row) is { } presenter ? PresenterTop(presenter) : null;

    private double? PresenterTop(TranscriptRowHost presenter)
    {
        var scroll = _scroll;
        return scroll is null ? null : presenter.TranslatePoint(default, scroll)?.Y;
    }

    /// <summary>会话流虚拟化面板（缓存）——粘性提示与锚点直接读它的已实现行快照，不再全树扫描。</summary>
    private TranscriptVirtualizingPanel? TranscriptPanel
    {
        get
        {
            if (_transcriptPanel is { } cached && cached.IsAttachedToVisualTree()) return cached;
            _transcriptPanel = TranscriptList?.GetVisualDescendants().OfType<TranscriptVirtualizingPanel>().FirstOrDefault();
            return _transcriptPanel;
        }
    }

    /// <summary>
    /// 读者是否真的看到会话流的最后一行：末行容器已实现、高度已量出，且底边落在视口内。
    /// 末行高于视口时上沿必然在视口上方，不能作为条件；滚到它的末尾同样要算到底。
    /// 虚拟化面板的 Extent 按已实现行的平均高度估算，滚动中会漂移几千像素，
    /// 「估算底距 &lt; 48px」可能停在长列表中间；三态回到底部只认这个真实几何。
    /// </summary>
    private bool IsTranscriptAtTrueEnd()
    {
        var scroll = _scroll;
        var vm = _vm;
        if (scroll is null || vm is null) return false;
        var rows = vm.DisplayRows;
        if (rows.Count == 0) return true;
        // 滚轮每格都会问一次：按索引取末行容器，不做全树扫描。
        if (TranscriptList?.ContainerFromIndex(rows.Count - 1) is not { } presenter) return false;
        if (!presenter.IsEffectivelyVisible) return false;
        // 高度为 0 = 新尾行刚入列、布局还没量：这一拍不判末尾，等下一次滚动再问。
        if (presenter.Bounds.Height <= 0) return false;
        if (presenter.TranslatePoint(new Point(0, presenter.Bounds.Height), scroll) is not { } bottom)
            return false;
        return TranscriptEndContract.IsAtEnd(bottom.Y, scroll.Viewport.Height);
    }

    /// <summary>行对应的已实现容器（批内成员也能命中）；虚拟化未实现时为 null。</summary>
    private TranscriptRowHost? FindRowPresenter(TranscriptRow row)
    {
        if (TranscriptList is null) return null;
        if (TranscriptPanel is { } panel)
        {
            foreach (var (_, candidate, container) in panel.RealizedRowSnapshot)
            {
                if (!ReferenceEquals(candidate, row)) continue;
                if (container is TranscriptRowHost top && top.IsEffectivelyVisible) return top;
                break;
            }
        }
        // 批内成员不在顶层已实现行快照里，沿用树扫描兜底（锚点窗口会缓存 presenter，不在每拍重扫）。
        foreach (var presenter in TranscriptList.GetVisualDescendants().OfType<TranscriptRowHost>())
        {
            if (!ReferenceEquals(presenter.DataContext, row)) continue;
            if (!presenter.IsEffectivelyVisible) continue;
            return presenter;
        }
        return null;
    }

    /// <summary>视口内的顶层行（批内成员不算），按顶边从上到下；优先读面板已实现行快照。</summary>
    private List<(TranscriptRow Row, double Top, TranscriptRowHost Presenter)> VisibleTopLevelRows(int limit)
    {
        var rows = new List<(TranscriptRow, double, TranscriptRowHost)>();
        var scroll = _scroll;
        if (TranscriptList is null || scroll is null) return rows;
        var viewport = scroll.Viewport.Height;
        if (TranscriptPanel is { } panel)
        {
            foreach (var (_, row, container) in panel.RealizedRowSnapshot)
            {
                if (container is not TranscriptRowHost presenter || !presenter.IsEffectivelyVisible) continue;
                var top = presenter.TranslatePoint(default, scroll)?.Y;
                if (top is null || top < -presenter.Bounds.Height || top > viewport) continue;
                rows.Add((row, top.Value, presenter));
            }
        }
        else
        {
            foreach (var presenter in TranscriptList.GetVisualDescendants().OfType<TranscriptRowHost>())
            {
                if (presenter.DataContext is not TranscriptRow row) continue;
                if (!presenter.IsEffectivelyVisible) continue;
                if (presenter.GetVisualAncestors().OfType<ItemsControl>().FirstOrDefault() != TranscriptList) continue;
                var top = presenter.TranslatePoint(default, scroll)?.Y;
                if (top is null || top < -presenter.Bounds.Height || top > viewport) continue;
                rows.Add((row, top.Value, presenter));
            }
        }
        rows.Sort((a, b) => a.Item2.CompareTo(b.Item2));
        if (rows.Count > limit) rows.RemoveRange(limit, rows.Count - limit);
        return rows;
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
#if COAX_PROBE
        ProbeKeyEvent(e);
#endif
        if (_vm is null)
        {
            // S0：VM 还没接管时输入卡仍可打字。回车把文本放进本地队列，接管后自动发出（§11-8），
            // 既不丢用户输入，也不需要一帧禁用态。
            if ((e.Key == Key.Enter || e.Key == Key.Return) &&
                ComposerOf(e.Source) is { } early &&
                ReferenceEquals(early, this.FindControl<TextBox>("ComposerInput")) &&
                !e.KeyModifiers.HasFlag(KeyModifiers.Shift) &&
                !e.KeyModifiers.HasFlag(KeyModifiers.Alt) &&
                !IsImeComposing(early))
            {
                if (!string.IsNullOrWhiteSpace(early.Text)) _queuedComposerTexts.Enqueue(early.Text);
                early.Text = "";
                e.Handled = true;
            }
            return;
        }
        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);

        // Ctrl+P：全局快速打开文件（终端聚焦时也让应用先接，不把它当 shell 的 Ctrl 组合）。
        if (ShortcutTable.Is(e, ShortcutId.QuickOpen))
        {
            _vm.OpenQuickOpenCommand.Execute(null);
            e.Handled = true;
            return;
        }
        if (_vm.QuickOpen is { IsOpen: true } quick)
        {
            if (e.Key is Key.Up or Key.Down)
            {
                if (e.Key == Key.Up) quick.MoveUpCommand.Execute(null);
                else quick.MoveDownCommand.Execute(null);
                e.Handled = true;
                return;
            }
            if (e.Key is Key.Enter or Key.Return)
            {
                quick.CommitCommand.Execute(null);
                e.Handled = true;
                return;
            }
            if (ShortcutTable.Is(e, ShortcutId.Dismiss))
            {
                quick.Close();
                e.Handled = true;
                return;
            }
        }

        // 终端聚焦时 Ctrl+字母 / Esc 是 shell 自己的行编辑与退出语义（Ctrl+R 反向搜索、
        // Ctrl+W 删词、Esc 退出 TUI…）：先让终端收，避免触发重启会话 / 关页签这类应用动作。
        if (IsTerminalFocused())
        {
            // F3 / Shift+F3：终端滚动区搜索的下一处 / 上一处（§7.4）。
            if (ShortcutTable.Is(e, ShortcutId.TerminalSearchNext))
            {
                ActiveTerminalPanel()?.SearchNext();
                e.Handled = true;
                return;
            }
            if (ShortcutTable.Is(e, ShortcutId.TerminalSearchPrevious))
            {
                ActiveTerminalPanel()?.SearchPrevious();
                e.Handled = true;
                return;
            }
            // Ctrl+Shift+↑/↓：跳到上一条 / 下一条命令块（OSC 133 标记，§7.4 默认开启）。
            if (ShortcutTable.Is(e, ShortcutId.TerminalPrevCommand))
            {
                ActiveTerminalPanel()?.ScrollToPreviousCommand();
                e.Handled = true;
                return;
            }
            if (ShortcutTable.Is(e, ShortcutId.TerminalNextCommand))
            {
                ActiveTerminalPanel()?.ScrollToNextCommand();
                e.Handled = true;
                return;
            }
            if (ShortcutTable.Is(e, ShortcutId.Dismiss)) return;
            if (ctrl && e.Key != Key.Enter
                && !e.KeyModifiers.HasFlag(KeyModifiers.Shift)
                && !e.KeyModifiers.HasFlag(KeyModifiers.Alt))
            {
                return;
            }
        }

        // 折叠短键（Grok：e 单条 / E 全部 / Ctrl+E 思考 / l 展开 / h 收起）：
        // 只在焦点不落在输入框、终端或任何文本编辑控件时接管，避免抢走正常键入。
        if (!ctrl && !e.KeyModifiers.HasFlag(KeyModifiers.Alt)
            && e.Source is not TextBox && ComposerOf(e.Source) is null && !IsTerminalFocused())
        {
            if (ShortcutTable.Is(e, ShortcutId.FoldAll))
            {
                ToggleAllFolds();
                e.Handled = true;
                return;
            }
            if (ShortcutTable.Is(e, ShortcutId.FoldCycle))
            {
                ToggleFoldTarget();
                e.Handled = true;
                return;
            }
            if (ShortcutTable.Is(e, ShortcutId.ExpandTarget))
            {
                SetFoldTarget(FoldMode.Expanded);
                e.Handled = true;
                return;
            }
            if (ShortcutTable.Is(e, ShortcutId.CollapseTarget))
            {
                SetFoldTarget(FoldMode.Collapsed);
                e.Handled = true;
                return;
            }
            if (ShortcutTable.Is(e, ShortcutId.ToggleRaw))
            {
                // X-04：r 没有目标行时给出提示，不再静默无响应。
                if (_rawTarget is not null) ToggleRawTarget();
                else _vm.ShowToast("Click an assistant reply first, then press r for the raw Markdown");
                e.Handled = true;
                return;
            }
        }
        // Ctrl+E 同样对输入框让路：焦点在 TextBox / composer 时它属于文本编辑，不触发全局思考切换。
        if (ShortcutTable.Is(e, ShortcutId.ToggleAllThinking)
            && e.Source is not TextBox && ComposerOf(e.Source) is null && !IsTerminalFocused())
        {
            ToggleAllThinking();
            e.Handled = true;
            return;
        }

        // ChatACP 的 composer 按键优先级（Composer.tsx:212-296）：IME 守卫 → @ 提及浮层 →
        // slash 命令面板 → Ctrl+Shift+Enter → Enter 发送 → ↑/↓ 历史。浮层打开时先由浮层消费
        // 方向键 / Enter / Tab / Esc：否则输入 “/” 后按 ↑ 会翻历史而不是选命令，Enter 也会直接发送。
        var gateBox = ComposerOf(e.Source);
        var onGate = gateBox is not null || e.Source is TextBox { Name: "PaletteQuery" };
        if (onGate && (gateBox is null || !IsImeComposing(gateBox)) && !ctrl
            && !e.KeyModifiers.HasFlag(KeyModifiers.Shift)
            && !e.KeyModifiers.HasFlag(KeyModifiers.Alt))
        {
            if (_vm.MentionOpen && _vm.MentionHits.Count > 0)
            {
                if (e.Key == Key.Up) { _vm.MoveMentionSelection(-1); e.Handled = true; return; }
                if (e.Key == Key.Down) { _vm.MoveMentionSelection(1); e.Handled = true; return; }
                if (e.Key == Key.Enter || e.Key == Key.Return || e.Key == Key.Tab)
                {
                    _vm.CommitMentionSelection();
                    e.Handled = true;
                    return;
                }
                if (ShortcutTable.Is(e, ShortcutId.Dismiss)) { _vm.CloseMention(); e.Handled = true; return; }
            }
            else if (gateBox is not null && !IsWorkerComposer(gateBox) && !_vm.PaletteOpen
                && _vm.SlashOpen && _vm.SlashHits.Count > 0)
            {
                if (e.Key == Key.Up) { _vm.MoveSlashSelection(-1); e.Handled = true; return; }
                if (e.Key == Key.Down) { _vm.MoveSlashSelection(1); e.Handled = true; return; }
                if (e.Key == Key.Enter || e.Key == Key.Return || e.Key == Key.Tab)
                {
                    _vm.CommitSlashSelection();
                    e.Handled = true;
                    return;
                }
                if (ShortcutTable.Is(e, ShortcutId.Dismiss)) { _vm.CloseSlash(); e.Handled = true; return; }
            }
            else if (_vm.PaletteOpen && _vm.PaletteHits.Count > 0)
            {
                if (e.Key == Key.Up) { _vm.MovePaletteSelection(-1); e.Handled = true; return; }
                if (e.Key == Key.Down) { _vm.MovePaletteSelection(1); e.Handled = true; return; }
                if (e.Key == Key.Enter || e.Key == Key.Return || e.Key == Key.Tab)
                {
                    _vm.CommitPaletteSelection();
                    e.Handled = true;
                    return;
                }
                if (ShortcutTable.Is(e, ShortcutId.Dismiss)) { _vm.ClosePalette(); e.Handled = true; return; }
            }
        }

        // composer：Enter 直接发送（Shift+Enter 换行）。输入法组字期间 Enter 是候选确认，
        // 既不能发送也不能插入换行；组字态以 TextPresenter.PreeditText 为准（Enter 前的最后一次采样）。
        // X-08：焦点在输入卡内的按钮（发送 / 停止等）时 Enter 属于按钮激活，不抢去发送。
        if (ShortcutTable.Is(e, ShortcutId.Send) && e.Source is not Button && ComposerOf(e.Source) is { } typing)
        {
            if (IsImeComposing(typing)) return;
            var send = ReferenceEquals(typing, this.FindControl<TextBox>("ComposerInput"))
                ? _vm.SendCommand
                : _vm.SendWorkerCommand;
            if (send.CanExecute(null)) send.Execute(null);
            // 空文本 / 忙碌排队之外的边界态也吞掉 Enter：不插入换行，也不发空消息。
            e.Handled = true;
            return;
        }

        // ChatACP C17：composer 里 ↑/↓ 切换历史回合输入。
        // ↑ 只在「光标在首行行首」时进历史（多行输入的行内移动不受影响），↓ 只在浏览态生效。
        // 「消费按键」与「改文本」分开：停在最早一条的 ↑ 文本不变，但必须吞掉按键
        // （ChatACP 在这些情况下同样 preventDefault）；两张输入卡各用一份历史。
        if (!ctrl && !e.KeyModifiers.HasFlag(KeyModifiers.Shift) && !e.KeyModifiers.HasFlag(KeyModifiers.Alt)
            && (e.Key == Key.Up || e.Key == Key.Down)
            && ComposerOf(e.Source) is { } historyBox
            && !IsImeComposing(historyBox))
        {
            var history = HistoryFor(historyBox);
            if (e.Key == Key.Up)
            {
                if (history.TryMoveUp(historyBox.Text ?? "", historyBox.SelectionStart, historyBox.SelectionEnd,
                        out var older))
                {
                    e.Handled = true;
                    if (older is not null) SetComposerText(historyBox, older, caretToEnd: false);
                    return;
                }
            }
            else if (history.TryMoveDown(out var newer))
            {
                e.Handled = true;
                if (newer is not null) SetComposerText(historyBox, newer, caretToEnd: true);
                return;
            }
        }

        if (ShortcutTable.Is(e, ShortcutId.Orchestrate))
        {
            // Ctrl+Shift+Enter：任务编排（主任务直发 Primary + 次要任务并行 + 复核门）。
            _vm.OrchestrateCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (ShortcutTable.Is(e, ShortcutId.SendNow))
        {
            if (_vm.SendCommand.CanExecute(null)) _vm.SendCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (ShortcutTable.Is(e, ShortcutId.Palette)) { _vm.TogglePaletteCommand.Execute(null); e.Handled = true; return; }
        if (ShortcutTable.Is(e, ShortcutId.ToggleThinkingVisibility))
        {
            _vm.ToggleThinkingVisibilityCommand.Execute(null);
            e.Handled = true;
            return;
        }
        // Ctrl+Shift+U：手动切换当前会话的已读 / 未读（dsh 0.2.3-alpha.3）。
        if (ShortcutTable.Is(e, ShortcutId.ToggleUnread))
        {
            _vm.ToggleSessionUnreadCommand.Execute(_vm.SessionTabs.FirstOrDefault(t => t.IsActive));
            e.Handled = true;
            return;
        }
        if (ShortcutTable.Is(e, ShortcutId.SessionHistory)) { _vm.ToggleHistoryCommand.Execute(null); e.Handled = true; return; }

        // C16：Ctrl+Shift+F 打开文件树并对筛选框聚焦；焦点在终端里时让终端做回滚搜索（同键分区，不冲突）。
        if (ShortcutTable.Is(e, ShortcutId.SearchFileTree) || ShortcutTable.Is(e, ShortcutId.TerminalSearch))
        {
            if (IsTerminalFocused())
            {
                ActiveTerminalPanel()?.OpenSearch();
                e.Handled = true;
                return;
            }
            _vm.FocusFileTreeSearchCommand.Execute(null);
            e.Handled = true;
            return;
        }
        if (ShortcutTable.Is(e, ShortcutId.Inspector)) { _vm.ToggleInspectorCommand.Execute(null); e.Handled = true; return; }
        if (ShortcutTable.Is(e, ShortcutId.ToggleWorkbench)) { _vm.ToggleWorkbenchCommand.Execute(null); e.Handled = true; return; }
        if (ShortcutTable.TrySessionDigit(e, out var sessionIndex))
        {
            // Ctrl+1..9：直接切到第 N 个打开的会话（标签顺序 = SessionTabs）。
            if (sessionIndex < _vm.SessionTabs.Count)
            {
                _vm.ActivateSessionTabCommand.Execute(_vm.SessionTabs[sessionIndex]);
                e.Handled = true;
            }
            return;
        }
        if (ShortcutTable.Is(e, ShortcutId.PrevWorkspace))
        {
            _vm.PreviousWorkspaceCommand.Execute(null);
            e.Handled = true;
            return;
        }
        if (ShortcutTable.Is(e, ShortcutId.NextWorkspace))
        {
            _vm.NextWorkspaceCommand.Execute(null);
            e.Handled = true;
            return;
        }
        if (ShortcutTable.Is(e, ShortcutId.Settings)) { _vm.ToggleSettingsCommand.Execute(null); e.Handled = true; return; }
        if (ShortcutTable.Is(e, ShortcutId.NewSession)) { _vm.NewSessionCommand.Execute(null); e.Handled = true; return; }
        if (ShortcutTable.Is(e, ShortcutId.RestartAgent)) { _vm.RestartCommand.Execute(null); e.Handled = true; return; }
        if (ShortcutTable.Is(e, ShortcutId.ToggleSidebar))
        {
            _ = ToggleSidebarAnimatedAsync();
            e.Handled = true;
            return;
        }
        if (ShortcutTable.Is(e, ShortcutId.ToggleDetails))
        {
            _vm.ToggleDetailsCommand.Execute(null);
            e.Handled = true;
            return;
        }
        if (ShortcutTable.Is(e, ShortcutId.OpenFilesPane))
        {
            _vm.ToggleSidePaneCommand.Execute(null);
            e.Handled = true;
            return;
        }
        if (ShortcutTable.Is(e, ShortcutId.TerminalPane)) { _vm.ToggleTerminalCommand.Execute(null); e.Handled = true; return; }
        if (ShortcutTable.Is(e, ShortcutId.ShortcutsHelp))
        {
            _vm.ToggleShortcutsCommand.Execute(null);
            e.Handled = true;
            return;
        }

        // 粘贴：剪贴板里有文件/位图时转成 @路径 引用（ChatACP 的粘贴文件解析），
        // 否则按纯文本粘到光标处。必须在隧道段拦截，这里拿不到 async 的默认粘贴时机。
        // 主输入卡与 worker 响应卡都要拦：后者粘贴图片时直接进 worker 的附件队列。
        if (ctrl && e.Key == Key.V && e.Source is TextBox { } composer && ComposerOf(composer) is { } pane)
        {
            e.Handled = true;
            _ = PasteAndReportAsync(_vm, pane);
            return;
        }

        if (ShortcutTable.Is(e, ShortcutId.Dismiss))
        {
            // X-06：页内待确认删除先取消（先于关抽屉 / 关页 / 关浮层）。
            if (MainWindowViewModel.CancelPendingPageDeletes(
                    _vm.TodoPage, _vm.AutomationPage, _vm.NotificationChannelsPage))
            {
                e.Handled = true;
                return;
            }
            // 灯箱在最上层，Esc 先关它；窗口隧道段先于浮层内部处理器，必须在这里转交。
            if (ImageLightbox.CloseTop(this)) { e.Handled = true; return; }
            // TODO 页同样盖住主区：先收行内编辑器 / 抽屉，再关整页。
            if (_vm.TodoPageOpen)
            {
                if (_vm.TodoPage is { HasInlineEdit: true } inlineEdit) inlineEdit.CancelEditCommand.Execute(null);
                else if (_vm.TodoPage is { SettingsOpen: true } settings) settings.CloseSettingsCommand.Execute(null);
                else if (_vm.TodoPage is { ImportOpen: true } import) import.CloseImportCommand.Execute(null);
                else _vm.CloseTodoPageCommand.Execute(null);
                e.Handled = true;
                return;
            }
            // 自动化任务页盖住主区：先收行内编辑器，再关整页，最后才落到右栏页签。
            if (_vm.AutomationPageOpen)
            {
                if (_vm.AutomationPage is { HasInlineEdit: true } inlineEdit) inlineEdit.CancelEditCommand.Execute(null);
                else _vm.CloseAutomationPageCommand.Execute(null);
                e.Handled = true;
                return;
            }
            // 先关闭可见浮层（palette/history/settings/diff/锚定弹层），再关 details 的当前页签。
            if (!_vm.OverlayHostInteractive)
            {
                if (_vm.ShowInspectorPanel) _vm.CloseInspectorCommand.Execute(null);
                else if (_vm.ShowTerminalPanel) _vm.ToggleTerminalCommand.Execute(null);
                else if (_vm.ShowFilesPanel) _vm.ToggleSidePaneCommand.Execute(null);
                else if (_vm.ShowWorkbenchPanel) _vm.ToggleWorkbenchCommand.Execute(null);
            }
            _vm.CloseOverlaysCommand.Execute(null);
            e.Handled = true;
        }
    }

    /// <summary>
    /// 键盘落点所属的 composer：主输入卡或工作台响应卡。真实键入时路由源就是 TextBox 本身，
    /// 模板子元素抢到事件时按祖先回溯。
    /// </summary>
    private TextBox? ComposerOf(object? source)
    {
        if (source is not Visual visual) return null;
        var chat = this.FindControl<TextBox>("ComposerInput");
        var worker = FindNamed<TextBox>("WorkerComposerInput");
        foreach (var ancestor in visual.GetSelfAndVisualAncestors())
        {
            if (ancestor is TextBox box)
            {
                if (ReferenceEquals(box, chat) || ReferenceEquals(box, worker)) return box;
                continue;
            }
            // 焦点在输入卡里的工具条按钮 / 下拉上时也算在这张卡里：两张卡靠外壳区分。
            if (ancestor is Control control && control.Classes.Contains("composerShell"))
                return control.Name == "WorkerComposerShell" ? worker : chat;
        }
        return null;
    }

    /// <summary>这张输入卡是不是 worker 响应卡（粘贴 / 附件落点不同）。</summary>
    private static bool IsWorkerComposer(TextBox box) => box.Name == "WorkerComposerInput";

    /// <summary>该输入卡自己的历史：主 Chat 与 Worker 响应卡互不串。</summary>
    private InputHistory HistoryFor(TextBox box) =>
        ReferenceEquals(box, FindNamed<TextBox>("WorkerComposerInput")) ? _vm!.WorkerInputHistory : _vm!.InputHistory;

    /// <summary>
    /// 输入法是否正在组字：Avalonia 把未提交的候选串挂在模板里的 <see cref="TextPresenter.PreeditText"/>，
    /// null 表示没有组字（空串是组字刚开始）。没有实例化模板时退回 <see cref="Key.ImeProcessed"/> 的调用方判断。
    /// </summary>
    private static bool IsImeComposing(TextBox box) =>
        box.GetVisualDescendants().OfType<TextPresenter>().Any(p => p.PreeditText is not null);

    /// <summary>用历史回合替换 composer 文本：光标落到行首（↑）或行尾（↓），选区收起。</summary>
    private static void SetComposerText(TextBox box, string text, bool caretToEnd)
    {
        box.Text = text;
        var caret = caretToEnd ? text.Length : 0;
        box.SelectionStart = caret;
        box.SelectionEnd = caret;
        box.CaretIndex = caret;
    }

    /// <summary>
    /// 把剪贴板内容粘进 composer：文件 → <c>@相对路径</c> 引用；位图 → 落盘为临时 PNG 后同样走引用；
    /// 纯文本 → 原位插入（替换选区）。三者在同一次粘贴里按「文件 &gt; 位图 &gt; 文本」取第一个非空来源。
    /// 返回空串表示已处理；非空表示剪贴板不可用（原因），调用方据此决定是否提示。
    /// </summary>
    private static async Task<string> PasteIntoComposerAsync(MainWindowViewModel vm, TextBox input)
    {
        var clipboard = TopLevel.GetTopLevel(input)?.Clipboard;
        if (clipboard is null) return "no-clipboard";

        // 剪贴板是全局独占资源：别的进程正打开时 Avalonia 会抛 CLIPBRD_E_CANT_OPEN。
        // 重试几次，仍失败就按「剪贴板不可用」返回，不让一次 Ctrl+V 把异常抛到 UI 线程顶层。
        IAsyncDataTransfer? data = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                data = await clipboard.TryGetDataAsync();
                break;
            }
            catch (COMException)
            {
                if (attempt == 2) return "clipboard-busy";
                await Task.Delay(120);
            }
        }

        if (data is null) return "clipboard-empty";
        return await PasteDataIntoComposerAsync(vm, input, data);
    }

    /// <summary>
    /// 粘贴的数据分支：文件 → <c>@相对路径</c> 引用；位图 → 落盘为临时 PNG 后同样走引用；
    /// 纯文本 → 原位插入（替换选区）。与剪贴板来源解耦，取证可构造内存 <see cref="IAsyncDataTransfer"/> 直接验证。
    /// </summary>
    internal static async Task<string> PasteDataIntoComposerAsync(
        MainWindowViewModel vm, TextBox input, IAsyncDataTransfer data)
    {
        // worker 响应卡：粘贴图片按附件直达（ChatACP d91a12a 的面板粘贴语义），不再转成 @路径。
        var worker = IsWorkerComposer(input);
        try
        {
            var files = await data.TryGetFilesAsync();
            if (files is { Length: > 0 })
            {
                var paths = files
                    .Select(f => f.TryGetLocalPath())
                    .Where(p => !string.IsNullOrEmpty(p))
                    .Select(p => p!)
                    .ToList();
                if (worker && paths.Count > 0 && vm.AddWorkerImages(paths) == paths.Count)
                    return "";
                // SSH 模式：本机剪贴板文件对远端 agent 不可见，先暂存到远端临时目录再引用；
                // worker 面板的图片附件走 base64，路径不用上传。
                if (!worker && RemoteStaging.IsRemote)
                    paths = (await Task.WhenAll(paths.Select(RemoteStaging.StageLocalFileAsync)).ConfigureAwait(true)).ToList();
                var mentions = paths
                    .Select(p => vm.MentionPath(p))
                    .Where(s => s.Length > 0)
                    .ToList();
                if (mentions.Count > 0)
                {
                    InsertText(input, string.Join(" ", mentions));
                    return "";
                }
            }

            var bitmap = await data.TryGetBitmapAsync();
            if (bitmap is not null)
            {
                var path = Path.Combine(Path.GetTempPath(),
                    $"coax-paste-{DateTime.Now:HHmmssfff}-{Guid.NewGuid().ToString("N")[..6]}.png");
                bitmap.Save(path, PngBitmapEncoderOptions.Default);
                if (worker)
                {
                    vm.AddWorkerImage(path);
                    return "";
                }
                if (RemoteStaging.IsRemote)
                {
                    // SSH 模式：粘贴图片要落到远端临时目录，输入里的 @路径 才是远端 agent 可读的路径。
                    try
                    {
                        var bytes = await Task.Run(() => File.ReadAllBytes(path)).ConfigureAwait(true);
                        var remotePath = await RemoteStaging.StagePasteImageAsync(bytes).ConfigureAwait(true);
                        try { File.Delete(path); } catch (Exception) { /* 本地临时副本清理失败不影响发送 */ }
                        path = remotePath;
                    }
                    catch (Exception ex)
                    {
                        vm.NoteUi("粘贴图片上传远端失败：" + ex.Message);
                    }
                }
                var mention = vm.MentionPath(path);
                if (mention.Length > 0) InsertText(input, mention);
                return "";
            }

            var text = await data.TryGetTextAsync();
            if (!string.IsNullOrEmpty(text)) InsertText(input, text);
        }
        catch (COMException)
        {
            return "clipboard-busy";
        }

        return "";
    }

    /// <summary>Ctrl+V 入口：剪贴板被别的进程占住时给一条提示，避免按下后毫无反应。</summary>
    private static async Task PasteAndReportAsync(MainWindowViewModel vm, TextBox input)
    {
        var status = await PasteIntoComposerAsync(vm, input);
        if (status.Length > 0) vm.NoteUi("剪贴板暂不可用：" + status);
    }

    /// <summary>按 Avalonia 的选区语义插入文本（有选区则替换）。</summary>
    private static void InsertText(TextBox input, string text)
    {
        if (input.SelectionStart != input.SelectionEnd)
        {
            input.SelectedText = text;
            return;
        }
        var caret = Math.Clamp(input.CaretIndex, 0, input.Text?.Length ?? 0);
        input.Text = (input.Text ?? "").Insert(caret, text);
        input.CaretIndex = caret + text.Length;
    }
}
