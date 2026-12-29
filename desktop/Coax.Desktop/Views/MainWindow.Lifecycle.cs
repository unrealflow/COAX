using System.Collections.ObjectModel;
using System.Collections.Specialized;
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
    /// 托盘图标：左键点一下把窗口叫回来；右键「彻底退出」才真正收尾。
    /// </summary>
    private void InitTrayIcon()
    {
        if (_trayIcon is not null) return;
        var menu = new NativeMenu();
        var open = new NativeMenuItem("Show main window");
        open.Click += (_, _) => RestoreFromTray();
        var quit = new NativeMenuItem("Quit");
        quit.Click += (_, _) => QuitFromTray();
        menu.Items.Add(open);
        menu.Items.Add(quit);
        _trayIcon = new TrayIcon
        {
            Icon = Icon,
            ToolTipText = "Coax",
            Menu = menu,
        };
        // 左键：把窗口叫回前台（右键走上面的原生菜单）。
        _trayIcon.Clicked += (_, _) => RestoreFromTray();
        // Avalonia 12 只有挂进 Application 的 Icons 集合才会 Attach 出原生图标。
        if (Application.Current is { } app)
        {
            var icons = TrayIcon.GetIcons(app);
            if (icons is null)
            {
                icons = new TrayIcons();
                TrayIcon.SetIcons(app, icons);
            }
            icons.Add(_trayIcon);
        }
    }

    private void RestoreFromTray()
    {
        if (_shutdownStarted) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsVisible) Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
        });
    }

    /// <summary>托盘「彻底退出」：复用关窗的收尾链路（落盘 → 释放会话 / 终端 → Close）。</summary>
    private void QuitFromTray()
    {
        _quitRequested = true;
        Dispatcher.UIThread.Post(Close);
    }

    /// 关窗 = 先让窗口消失，再在后台收尾。
    /// 点击后的感知时延只取决于下一次渲染提交，agent / 终端 / VPN 的释放不再占着窗口；
    /// 收尾期间任何再次关闭的请求都保持 Cancel，只有收尾完成后的程序化 Close 才放行，
    /// 避免「连点两下 X」把收尾截断留下孤儿进程。
    /// </summary>
    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_closeApproved) return;
        // 第一次点击后窗口立即隐藏；重复点击时 _shutdownStarted 已为真，这里同样 Cancel。
        if (_vm is null) return;
        if (!_quitRequested && !Program.ShotExit)
        {
            // 默认「关闭」= 收进托盘：进程、会话与终端都留着；点托盘图标回来。
            e.Cancel = true;
            ExitTrace.Mark(_shutdownStarted ? "close.repeat" : "close.toTray");
            if (_shutdownStarted) return;
            SaveLayout();
            Hide();
            ExitTrace.Mark("close.hidden");
            return;
        }
        ExitTrace.Mark(_shutdownStarted ? "close.repeat" : "close.click");
        // 图片所有权计数：解码 / 离屏完成 / 缓存淘汰 / 灯箱持有（取证用，仅 trace 开启时落盘）。
        var ownership = ImageDecoder.DescribeOwnership();
        var cache = ImageDecoder.DescribeSharedCache();
        ExitTrace.Mark($"memory.images decodes={ownership.Decodes} offscreen={ownership.OffscreenDecodes} " +
                       $"evictions={ownership.CacheEvictions} deferred={ownership.EvictionBlocked} " +
                       $"lightbox={ownership.LightboxHolds} " +
                       $"cacheEntries={cache.Entries} cacheBytes={cache.Bytes}");
        if (_shutdownStarted)
        {
            e.Cancel = true;
            return;
        }
        // 先落盘再进入收尾态：SaveLayout 自身带 _shutdownStarted 守卫，先置位会让这次关机保存直接返回。
        SaveLayout();
        // 终端文本恢复（R6）：与布局同一次收尾写盘，下次启动回填滚动区。
        _vm.CaptureTerminalRestore();
        _shutdownStarted = true;
        // B4-2：统一关闭顺序表——先停进程级 worker 与计时器（MemoryGuard → AutomationCron），再停通道与反向桥。
        try
        {
            if (App.Services.GetService(typeof(AppShutdownHooks)) is AppShutdownHooks shutdown)
                AppShutdown.StopBeforeSessions(shutdown);
            else if (App.Services.GetService(typeof(MemoryGuardHost)) is MemoryGuardHost guardHost)
                guardHost.Stop();
        }
        catch (Exception) { /* 退出期竞态 */ }
        if (_detailsWindow is { } detached) { try { detached.Close(); } catch (Exception) { } }
        e.Cancel = true;
        Hide();
        ExitTrace.Mark("close.hidden");
        Dispatcher.UIThread.Post(async () =>
        {
            // 收尾会清空会话 / 页签 / 终端这些绑到 ItemsControl 的集合。窗口此时只隐藏、绑定还活着，
            // 容器生成器在枚举活集合期间再被同一拍的修改打断会抛 `Collection was modified`（实测在
            // `--shot` 的关机路径上）。先摘掉 DataContext：可视树退订，收尾只改 VM 字段。
            DataContext = null;
            ExitTrace.Mark("close.bindings.detached");
            // 关窗才统一收尾：所有驻留工作区的会话进程 / 终端 / 服务一起释放。
            try
            {
                // 关窗才统一收尾：所有驻留工作区的会话进程 / 终端 / 服务一起释放（顺序表第 4 步）。
                if (App.Services.GetService(typeof(AppShutdownHooks)) is AppShutdownHooks shutdown)
                {
                    await AppShutdown.StopSessionsAsync(shutdown, () =>
                        _vm is { } closing
                            ? _workspaces.ShutdownAllAsync(closing.ShutdownWorkspaceAsync)
                            : _workspaces.ShutdownAllAsync(_ => Task.CompletedTask));
                }
                else if (_vm is { } closing)
                {
                    await _workspaces.ShutdownAllAsync(closing.ShutdownWorkspaceAsync);
                }
                else
                {
                    await _workspaces.ShutdownAllAsync(_ => Task.CompletedTask);
                }
            }
            catch (Exception) { /* 退出期竞态 */ }
            // 注册表是窗口级的：关窗最后统一停计时器并清句柄（运行项已在 ShutdownAllAsync 里请求停止）。
            _vm?.StopAgentRunPage();
            // C-13：退订共享静态事件（主题 / 自动化表），关窗后共享事件表不再留住窗口视图模型。
            try { _vm?.DetachSharedEvents(); } catch (Exception) { /* 退出期竞态 */ }
            // Super 监视与观察窗：进程退出丢弃未完成的回报窗，不补报。
            try { _vm?.StopSuperagentMonitor(); } catch (Exception) { /* 退出期竞态 */ }
        try { _vm?.AgentTerminals.Dispose(); } catch (Exception) { /* 退出期竞态 */ }
            ExitTrace.Mark("close.cleanup.done");

            Program.Forwarded -= OnForwarded;
            // 静态事件持的是窗口实例：关窗必须摘掉，否则整个窗口被事件表留住。
            TranscriptAutoScroll.StateChanged -= OnTranscriptScrollStateChanged;
            TranscriptAutoScroll.ScrollIntent -= OnTranscriptScrollIntent;
            if (_vm is { } closingVm) closingVm.SessionAttention -= OnSessionAttention;
            _closeApproved = true;
            Close();
            ExitTrace.Mark("close.window.closed");
        });
    }

    /// <summary>
    /// 首帧后接管 VM（见 App.OnFrameworkInitializationCompleted）：设置 DataContext 会触发 <see cref="Hook"/>，
    /// 随后补做启动后的动作（最近工作区、命令行带来的文件、服务预热、覆盖层装载）。
    /// 启动遮罩要等两轮布局再收，避免揭幕那一帧还是空绑定。
    /// </summary>
    public void AttachViewModel(MainWindowViewModel vm)
    {
        // 窗口隐藏后再显示会再次触发 Opened；已接管过 VM 时保持同一实例，
        // 不重复构造也不替换 DataContext（否则覆盖层模板仍绑在旧 VM 上）。
        if (_vm is not null) return;
        // 诊断用打点（`COAX_START_TRACE` 才落盘）：整树绑定刷新发生在 SetValue 内部，
        // 与 VM 构造、Hook 分三段归属，启动预算超支时能直接看是哪段。
        StartTrace.Mark("vm.dc.begin");
        // 绑定刷新在 SetValue 里分配得多，实测会触发 gen0/1×3 + gen2×1，整段 300+ ms。
        // 以前用 64 MB 的 no-GC 区躲这次收集，但接管一次要分配 130 MB 以上，区内外两段提交
        // 叠在一起把私有提交顶到 305+（2026-12-03 实测 100 ms 采样）。让 GC 在分配过程中自己回收，
        // 峰值低一截；代价是接管路径多花一次 gen2。
        // 接管前私有提交已经到 200 以上时先压一次，从低水位起步。
        if (MemoryGuard.PrivateMb >= 200)
        {
            MemoryGuard.RequestFinishCollect();
            StartTrace.Mark($"vm.dc.trim mb={MemoryGuard.PrivateMb}");
        }
        var noGcClock = Stopwatch.StartNew();
        const bool noGc = false;
        StartTrace.Mark($"vm.dc.nogc {noGcClock.Elapsed.TotalMilliseconds:0.0} ok={noGc}");
        try { DataContext = vm; }
        finally { /* 不再预占 no-GC 区 */ }
        StartTrace.Mark($"vm.dc.end gc={GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}");
        StartTrace.Mark("vm.attached");
        // S0 队列：接管前在输入卡里回车的内容，在数据上下文就位后按顺序逐条发出。
        if (_queuedComposerTexts.Count > 0) _ = DrainQueuedComposerAsync(vm);
        // 启动目录即工作区：记进「最近工作区」，下次可直接从文件菜单打开。
        WorkspaceLauncher.Remember(vm.Cwd);
        // 「打开方式」带进来的文件：窗口出来后直接开在文件面板里。
        if (Program.StartupFile is { Length: > 0 } file) OpenFile(file);
        if (_windowOpened)
        {
            // 首帧 / 遮罩先走，服务预热排到最低优先级，避免占住揭幕那一帧。
            Dispatcher.UIThread.Post(() =>
            {
                if (_shutdownStarted) return;
                vm.StartDeferredStartup();
            }, DispatcherPriority.ContextIdle);
        }
        // 骨架态下三栏已经可见：这里只把同一份布局再写一次（同值）并撤掉占位块。
        // 每个区域各自 try/catch：一块抛错只留下自己的失败标记与重试入口（§4.4）。
        RunRegion("sidebar", () =>
        {
            if (this.FindControl<Grid>("AppShell") is { } shell && !shell.IsVisible)
            {
                shell.IsVisible = true;
                StartTrace.Mark("window.content.visible");
            }
            ApplyLayoutColumns();
            if (this.FindControl<Control>("SidebarSkeleton") is { } sidebar) sidebar.IsVisible = false;
        }, ApplyLayoutColumns);

        RunRegion("chat", () =>
        {
            SyncNarrowChrome();
            if (this.FindControl<Control>("ChatSkeleton") is { } chat) chat.IsVisible = false;
        }, SyncNarrowChrome);

        RunRegion("details", () =>
        {
            if (this.FindControl<Control>("DetailsTabSkeleton") is { } tabs) tabs.IsVisible = false;
            if (this.FindControl<Control>("DetailsBodySkeleton") is { } body) body.IsVisible = false;
        }, () => { });

        RunRegion("files", MaterializePaneHosts, MaterializePaneHosts);
        if (UiSkeleton)
        {
            // 骨架已经上屏：覆盖层整带等首次打开再实例化，启动不吃这段隐藏子树的实排与常驻。
            return;
        }
        // 旧路径：遮罩仍在，揭幕前不再预装覆盖层：命令面板 / 设置 / 历史按需装载。
        // 揭幕改到 ContextIdle 之后收尾：主题应用（ShellTheme.Adopt，实测 1.1 s）正好排在这一档，
        // 原先它落在揭幕之后 —— 用户刚看到界面就整窗冻住一秒，读作「启动后卡死」。
        // 这里先让 ContextIdle 队列（延迟启动 / 主题应用）跑完，再淡出遮罩；2 s 兜底仍保留。
        _veilFrames = 0;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_shutdownStarted) RevealStartupVeil();
        }, DispatcherPriority.ContextIdle);
        // 兜底：极端情况下 ContextIdle 一直排不上（窗口最小化 / 布局未失效），2 s 后也要揭幕。
        Avalonia.Threading.DispatcherTimer.RunOnce(RevealStartupVeil, TimeSpan.FromSeconds(2));
    }

    /// <summary>
    /// 把启动前排队的输入按回车顺序逐条发出：每条都等上一条发送结束，
    /// 连续回车不会互相覆盖，也不会插进用户的后续草稿。
    /// </summary>
    private async Task DrainQueuedComposerAsync(MainWindowViewModel vm)
    {
        while (_queuedComposerTexts.Count > 0 && !_shutdownStarted)
        {
            var text = _queuedComposerTexts.Dequeue();
            vm.InputText = text;
            if (!vm.SendCommand.CanExecute(null)) continue;
            vm.SendCommand.Execute(null);
            if (vm.SendCommand.ExecutionTask is { } running)
            {
                try { await running; }
                catch (Exception) { /* 单条发送失败不影响排队中的后续项 */ }
            }
        }
    }

    // ── 区域失败隔离（§4.4）──

    /// <summary>失败区域 → 它的重试动作；重试成功后从表里摘掉。</summary>
    private readonly Dictionary<string, Action> _regionRetries = new(StringComparer.Ordinal);

    /// <summary>本次启动累计的区域失败次数（诊断 / 探针用）。</summary>
    private int _regionFailures;

    /// <summary>内部：当前仍失败的区域名，按失败顺序。</summary>
    internal IReadOnlyCollection<string> FailedRegions => _regionRetries.Keys;

    /// <summary>内部：本次启动累计的区域失败次数。</summary>
    internal int RegionFailureCount => _regionFailures;

    /// <summary>已打过 <c>region.ready</c> 的区域名：同一区域重复 bring-up 不再刷重复标记。</summary>
    private readonly HashSet<string> _regionReady = new(StringComparer.Ordinal);

    /// <summary>
    /// 单个区域独立 bring-up：成功打 <c>region.ready:&lt;name&gt;</c>，抛错打
    /// <c>region.failed:&lt;name&gt;</c> 并只展示这一块的错误条，其它区域继续。
    /// </summary>
    private void RunRegion(string name, Action work, Action retry)
    {
        try
        {
            work();
            _regionRetries.Remove(name);
            if (_regionReady.Add(name)) StartTrace.Mark("region.ready:" + name);
        }
        catch (Exception ex)
        {
            _regionFailures++;
            _regionRetries[name] = retry;
            StartTrace.Mark($"region.failed:{name} {ex.GetType().Name}");
            ShowRegionFailure(name, ex);
        }
        if (_regionRetries.Count == 0) HideRegionFailure();
    }

    private void ShowRegionFailure(string name, Exception ex)
    {
        if (this.FindControl<Border>("RegionErrorBar") is not { } bar) return;
        if (this.FindControl<TextBlock>("RegionErrorText") is { } text)
            text.Text = $"「{RegionLabel(name)}」加载失败：{ex.Message}";
        bar.IsVisible = true;
    }

    private void HideRegionFailure()
    {
        if (this.FindControl<Border>("RegionErrorBar") is { } bar) bar.IsVisible = false;
    }

    private static string RegionLabel(string name) => name switch
    {
        "sidebar" => "左栏",
        "chat" => "会话栏",
        "details" => "右栏页签",
        "files" => "文件 / 终端面板",
        "overlays" => "浮层与设置",
        _ => name,
    };

    /// <summary>重试入口：把仍失败的区域再跑一遍，成功一条就收一条。</summary>
    private void OnRegionRetry(object? sender, RoutedEventArgs e)
    {
        if (_regionRetries.Count == 0) { HideRegionFailure(); return; }
        foreach (var (name, retry) in _regionRetries.ToList()) RunRegion(name, retry, retry);
        if (_regionRetries.Count == 0) HideRegionFailure();
    }

    private void OnRegionDismiss(object? sender, RoutedEventArgs e) => HideRegionFailure();


    private void RevealStartupVeil()
    {
        // 骨架路径没有遮罩：揭幕只服务 COAX_UI_SKELETON=0 的旧链路。
        if (UiSkeleton) return;
        _veilFrames = 0;
        // 揭幕由 ContextIdle 收尾任务与 2 s 兜底定时器两路触发，先到的那一路生效；
        // 重复进入不能再走一遍淡出（会二次记 trace、二次起定时器）。
        if (_veilRevealed) return;
        _veilRevealed = true;
        if (this.FindControl<Grid>("AppShell") is { IsVisible: false } hiddenShell)
        {
            // 兜底：VM 没接上（构造失败 / 布局没再触发）也要把三栏放出来，别留一块空白。
            hiddenShell.IsVisible = true;
            ApplyLayoutColumns();
            StartTrace.Mark("window.content.fallback");
        }
        if (this.FindControl<Border>("StartupVeil") is not { IsVisible: true } veil) return;
        // 硬切会让第一帧从整块纯色跳成三栏（观感上是「闪一下」）。内容在遮罩下已排好版，
        // 改成 160 ms 淡出；淡出期间遮罩不再吃点击，结束后才卸载。动效关闭时直接落终态。
        veil.IsHitTestVisible = false;
        if (!MotionPolicy.Enabled || _vm is { MotionOff: true })
        {
            veil.IsVisible = false;
            StartTrace.Mark("startup.veil.hidden");
            QueueSwitchPrewarm();
            return;
        }
        veil.Opacity = 0;
        DispatcherTimer.RunOnce(() =>
        {
            if (veil.IsVisible) veil.IsVisible = false;
            StartTrace.Mark("startup.veil.faded");
        }, TimeSpan.FromMilliseconds(170));
        StartTrace.Mark("startup.veil.hidden");
        QueueSwitchPrewarm();
    }

    /// <summary>
    /// 首刀切换的冷开销（JIT、首次绑定求值、重排列路径首次走）挪到揭幕后的一拍：
    /// 状态投影与 Hook 里的重排列各空跑一次，再拿另一个已登记的工作区走一个来回
    /// （Ensure → Attach → Hook → 切回），之后用户点切工作区只付热路径的钱。
    /// 来回在同一拍里同步完成，不会渲染中间态；不调 `StartDeferredStartup`，不起任何服务。
    /// </summary>
    private void QueueSwitchPrewarm()
    {
        if (_switchPrewarmed) return;
        _switchPrewarmed = true;
        Dispatcher.UIThread.Post(() =>
        {
            if (_shutdownStarted || _vm is not { } vm) return;
            var clock = Stopwatch.StartNew();
            vm.PrewarmStateProjection();
            // 同上：预热的空跑不改窄窗展开意图，否则窄窗首次切换就会从 rail 抬成覆盖层。
            SyncNarrowChrome();
            ApplyLayoutColumns();
            MaterializePaneHosts();
            RestoreLayoutFor(vm);
            var projected = clock.Elapsed.TotalMilliseconds;

            var other = vm.Workspaces.FirstOrDefault(row => !row.IsMissing &&
                !string.Equals(row.Path, vm.Cwd, StringComparison.OrdinalIgnoreCase));
            if (other is not null)
            {
                try
                {
                    var home = vm.State;
                    var temp = _workspaces.Ensure(other.Path);
                    vm.AttachWorkspace(temp);
                    ResetWorkspaceViewCaches();
                    Hook();
                    vm.AttachWorkspace(home);
                    ResetWorkspaceViewCaches();
                    Hook();
                }
                catch (Exception ex)
                {
                    // 预跑只影响速度：失败就退回「首刀自己付冷开销」。
                    StartTrace.Mark($"switch.prewarm.skip {ex.GetType().Name}");
                }
            }

            if (StartTrace.Enabled)
                StartTrace.Mark($"switch.prewarm {clock.Elapsed.TotalMilliseconds:0.0} " +
                                $"project={projected:0.0} other={other?.Path}");
        }, DispatcherPriority.Background);
    }

    /// <summary>
    /// G9：把输入事件与「下一帧渲染」配对。入口记录时间戳，随后投到 Render 优先级再打点——
    /// 这个差值就是「点下去到界面动起来」的时延，回归时可直接比对。
    /// </summary>
    private static void MarkInput(string kind)
    {
        // 有键鼠活动时把压缩回收往后推：回收只发生在安静窗口，不打断滚动 / 打字。
        MemoryGuard.NoteActivity();
        // TODO 自动驾驶的「COAX 内交互」源：OS 探测失败时也能判定应用正在被使用。
        Coax.Desktop.Services.Todo.UserActivityProbe.Shared.Touch();
        // Super 回报观察窗：只认应用内输入时间戳（不混入 OS 级 Idle）。
        Coax.Desktop.Services.Superagent.SuperagentInputClock.Shared.Touch();
        if (!StartTrace.Enabled) return;
        var entered = Environment.TickCount64;
        Dispatcher.UIThread.Post(
            () =>
            {
                StartTrace.Mark($"input.paint {kind} {Environment.TickCount64 - entered}ms");
            },
            DispatcherPriority.Render);
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    /// <summary>X-10：主树动态行集合变化后合并投递一次名称补全。</summary>
    private void OnAccessibilityCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        => ScheduleAccessibilityNames();

    private bool _a11yApplyScheduled;

    /// <summary>X-10：动态行集合变化后合并投递一次名称补全，避免每拍全树扫描。</summary>
    internal void ScheduleAccessibilityNames()
    {
        if (_a11yApplyScheduled) return;
        _a11yApplyScheduled = true;
        Dispatcher.UIThread.Post(() =>
        {
            _a11yApplyScheduled = false;
            if (_shutdownStarted) return;
            // 只补可读名；AutomationId 覆盖留给聚焦 / 探针的显式路径。
            AccessibilityNames.ApplyNames(this);
        }, DispatcherPriority.Background);
    }

    private ObservableCollection<TranscriptRow>? _displayRows;

    /// <summary>X-10：会话流 DisplayRows 随活动会话换实例，行增删也要补一次名称。</summary>
    private void HookDisplayRows()
    {
        var rows = _vm?.DisplayRows;
        if (ReferenceEquals(rows, _displayRows)) return;
        UnhookDisplayRows();
        _displayRows = rows;
        if (rows is not null) rows.CollectionChanged += OnAccessibilityCollectionChanged;
    }

    private void UnhookDisplayRows()
    {
        if (_displayRows is not null) _displayRows.CollectionChanged -= OnAccessibilityCollectionChanged;
        _displayRows = null;
    }

    /// <summary>G5：系统「显示动画」变更后刷新窗口绑定（UserOverride 保持原样）。</summary>
    private void OnMotionPolicyChanged() => _vm?.SyncMotionFromPolicy();

    private void UnhookWorkspace(MainWindowViewModel vm)
    {
        vm.StatusBar.HiddenChanged -= OnStatusBarHiddenChanged;
        vm.AgentLaunchRequested -= OnAgentLaunchRequested;
        vm.AgentOpenRequested -= OnAgentOpenRequested;
        vm.AgentCloseRequested -= OnAgentCloseRequested;
        vm.WorkspaceOpenRequested -= OnWorkspaceOpenRequested;
        vm.SessionAttention -= OnSessionAttention;
        vm.CrossWorkspaceSessionRequested -= OnCrossWorkspaceSessionRequested;
        vm.TranscriptSelectionClearRequested -= OnTranscriptSelectionClearRequested;
        vm.PropertyChanged -= OnViewModelPropertyChanged;
        // X-10：主树动态行（工作区 / 会话 / 页签）集合变化时合并投递一次名称补全。
        vm.Workspaces.CollectionChanged -= OnAccessibilityCollectionChanged;
        vm.Sessions.CollectionChanged -= OnAccessibilityCollectionChanged;
        vm.SessionTabs.CollectionChanged -= OnAccessibilityCollectionChanged;
        vm.Details.DetailsTabs.CollectionChanged -= OnAccessibilityCollectionChanged;
        vm.Details.SecondaryTabs.CollectionChanged -= OnAccessibilityCollectionChanged;
        vm.ScrollRequested -= OnScrollRequested;
        vm.FollowRequested -= OnFollowRequested;
        vm.HistoryRevealed -= OnHistoryRevealed;
        vm.LayoutSaveRequested -= OnLayoutSaveRequested;
        vm.ComposerFocusRequested -= OnComposerFocusRequested;
        vm.ComposerFocusWithCaretRequested -= OnComposerFocusWithCaretRequested;
        vm.FileTreeSearchFocusRequested -= OnFileTreeSearchFocusRequested;
        vm.CopyRequested -= OnCopyRequested;
        vm.NewTailRequested -= OnNewTailRequested;
        vm.SessionViewChanged -= OnSessionViewChanged;
        vm.AgentTerminalFocusRequested -= OnAgentTerminalFocusRequested;
        vm.AgentTerminalDrawerOpened -= OnAgentTerminalDrawerOpened;
        vm.TerminalFileRefRequested -= OnTerminalFileRefRequested;
        vm.AgentTerminals.OutputAppended -= OnAgentTerminalOutputAppended;
        UnhookDisplayRows();
        MotionPolicy.Changed -= OnMotionPolicyChanged;
        // 静态事件：换工作区时摘掉，避免同一窗口重复订阅。
        TranscriptAutoScroll.StateChanged -= OnTranscriptScrollStateChanged;
        TranscriptAutoScroll.ScrollIntent -= OnTranscriptScrollIntent;
    }

    private void Hook()
    {
        if (DataContext is not MainWindowViewModel vm) return;
        StartTrace.Mark("hook.begin");
        var hookClock = Stopwatch.StartNew();
        // 切工作区 = 换 DataContext：先把上一个工作区挂在窗口上的事件与视图缓存摘掉，
        // 否则按页签 id 缓存的终端宿主会继续显示旧工作区的进程。
        if (_vm is { } previous && !ReferenceEquals(previous, vm))
        {
            // 切走前把终端文本存档（R6）：切回来 / 重启后还能看到上次的输出。
            previous.CaptureTerminalRestore();
            UnhookWorkspace(previous);
            ResetWorkspaceViewCaches();
        }
        _vm = vm;
        vm.StatusBar.HiddenChanged -= OnStatusBarHiddenChanged;
        vm.StatusBar.HiddenChanged += OnStatusBarHiddenChanged;
        // F5：CLI 的 goto 由窗口承接（UI 线程，headless 同样可用）；click 走宿主桥的 ui.click。
        vm.CliGoToHandler = GoToFromCli;
        _workspaces.SetActive(vm.State);
        // 左栏「工作区 → agent」树：VM 通过宿主看到所有驻留工作区的 agent 列表。
        vm.Host = _workspaces;
        vm.AgentLaunchRequested -= OnAgentLaunchRequested;
        vm.AgentLaunchRequested += OnAgentLaunchRequested;
        vm.AgentOpenRequested -= OnAgentOpenRequested;
        vm.AgentOpenRequested += OnAgentOpenRequested;
        vm.AgentCloseRequested -= OnAgentCloseRequested;
        vm.AgentCloseRequested += OnAgentCloseRequested;
        // 驻留的 VM 可能停在几分钟前：切回来时把「当前工作区」标记刷新到最新。
        vm.SyncWorkspaceSelection();
        StartTrace.Mark($"hook.tree {hookClock.Elapsed.TotalMilliseconds:0.0}");
        RestoreLayoutFor(vm);
        StartTrace.Mark($"hook.layout {hookClock.Elapsed.TotalMilliseconds:0.0}");
        HookWallpapers();
        StartTrace.Mark($"hook.wallpaper {hookClock.Elapsed.TotalMilliseconds:0.0}");
        // 中缝拖动由 GridSplitter 改列宽；释放后 code-behind 把详情列写回像素值、Chat 列恢复 `*`。
        // 列几何只有 AppShell 一份（壁纸层也在里面，所以拖动时 cover 摆位跟着视口一起变）。
        if (this.FindControl<Grid>("AppShell") is { } appShell) _appShell = appShell;
        // 附件按钮的文件选择器：VM 侧只认一个「取路径」的回调，宿主 API 留在这里。
        vm.FilePicker = PickAttachmentPathAsync;
        vm.WorkspacePicker = PickWorkspacePathAsync;
        vm.ThemeZipPicker = PickThemeZipAsync;
        vm.ThemeFolderPicker = PickThemeFolderAsync;
        vm.WorkspaceOpenRequested -= OnWorkspaceOpenRequested;
        vm.WorkspaceOpenRequested += OnWorkspaceOpenRequested;
        vm.SessionAttention -= OnSessionAttention;
        vm.SessionAttention += OnSessionAttention;
        vm.CrossWorkspaceSessionRequested -= OnCrossWorkspaceSessionRequested;
        vm.CrossWorkspaceSessionRequested += OnCrossWorkspaceSessionRequested;
        vm.TranscriptSelectionClearRequested -= OnTranscriptSelectionClearRequested;
        vm.TranscriptSelectionClearRequested += OnTranscriptSelectionClearRequested;
        // 第二次启动可能在窗口建好之前就把请求发过来了（管道线程先于窗口）；这里补收。
        if (!_pendingForwardTaken)
        {
            _pendingForwardTaken = true;
            if (Program.TakePendingForward() is { } pending) OnForwarded(pending);
        }
        _scroll = this.FindControl<ScrollViewer>("TranscriptScroll");
        if (_scroll is not null)
        {
            _transcriptSelection = Controls.TranscriptSelection.Attach(_scroll);
            HookTranscriptMenu(_transcriptSelection);
            // 虚拟化的 Extent 是估算：是否真的看到最后一行由会话流按末行容器几何回答。
            TranscriptAutoScroll.SetAtEndProbe(_scroll, IsTranscriptAtTrueEnd);
        }
        // 切工作区时 AttachWorkspace 先于 Hook 发出会话切换事件，这里只补首挂时的归属。
        _scrollOwner = vm.ActiveSessionRuntime;
        if (!string.IsNullOrWhiteSpace(Program.MemSoakImages) && !_memSoakImagesStarted)
        {
            _memSoakImagesStarted = true;
            _ = RunImageSoakAsync(Program.MemSoakImages!);
        }
        // 取证：模拟连续键鼠输入（每一拍刷 NoteActivity）并连续滚动会话流，
        // 覆盖「输入窗口内 WS / private 仍要低于上限」的策略。
        if (Program.MemSoakInput && _memSoakTimer is null)
        {
            StartTrace.Mark("memory.soak.input");
            // 首次输入延迟：属性变更 → 绑定 → 布局 → 下一次 Render 派发。
            DispatcherTimer.RunOnce(() =>
            {
                if (_vm is null) return;
                var clock = Stopwatch.StartNew();
                _vm.InputText = "latency-" + clock.ElapsedTicks.ToString("x");
                Dispatcher.UIThread.Post(() => StartTrace.Mark(
                    $"input.first.latency ms={clock.Elapsed.TotalMilliseconds:0.0} " +
                    $"chars={_vm.InputText.Length}"), DispatcherPriority.Render);
            }, TimeSpan.FromSeconds(2.5));
            _memSoakTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Input,
                (_, _) =>
                {
                    MemoryGuard.NoteActivity();
                    if (_scroll is not { } scroll) return;
                    // 取证滚动必须真的移动视口：跟随态每帧把偏移写回底部，先按用户浏览处理，
                    // 否则整段扫描只会原地抖动（这也是「按到底/到顶才涨」的成因之一）。
                    TranscriptAutoScroll.DetachFollow(scroll);
                    var log = _scrollSoakLog ??= new ScrollSoakTrace();
                    var mode = TranscriptAutoScroll.Of(scroll)?.State.ToString() ?? "-";
                    var max = Math.Max(0, scroll.ScrollBarMaximum.Y);
                    var extent = scroll.Extent.Height;
                    var viewport = scroll.Viewport.Height;

                    // 上一拍设置后经过完整布局才读到的偏移，才是「到底有没有滚」的证据：
                    // 设置的当拍值可能还没被面板重排与夹取修正。
                    var nowOffset = scroll.Offset.Y;
                    var observedDelta = _soakTicks == 0 ? 0 : nowOffset - _soakObserved;
                    if (_soakTicks > 0)
                    {
                        _soakTravel += Math.Abs(observedDelta);
                        if (Math.Abs(observedDelta) < 1) _soakStuck++;
                        if (Math.Abs(nowOffset - _soakRequested) > 1) _soakUnmoved++;
                    }
                    _soakObserved = nowOffset;
                    _soakObservedMin = Math.Min(_soakObservedMin, nowOffset);
                    _soakObservedMax = Math.Max(_soakObservedMax, nowOffset);
                    _soakTicks++;

                    var list = _transcriptList ??= this.FindControl<ItemsControl>("TranscriptList");
                    var items = list?.ItemCount ?? -1;
                    var earlier = _vm?.HasEarlier == true;
                    // 到点停手：滚动写入全部停下，日志照写，用来量停手后对象是否被回收。
                    var stopped = Program.MemSoakScrollStopSec > 0 &&
                                  _soakTicks >= Program.MemSoakScrollStopSec * 4;
                    // 到顶时像用户一样翻「显示更早」：不翻页的 soak 只在一屏多的尾部窗口里来回，
                    // extent 只有几屏，测不出长列表滚动，也会让内存读数看起来「不增长」。
                    if (earlier && !stopped && nowOffset <= 1 && _soakTicks - _soakEarlierTick > 6 &&
                        (Program.MemSoakEarlierPages <= 0 || _soakEarlierPages < Program.MemSoakEarlierPages))
                    {
                        var command = _vm!.LoadEarlierCommand;
                        if (command.CanExecute(null))
                        {
                            _soakEarlierTick = _soakTicks;
                            _soakEarlierPages++;
                            command.Execute(null);
                        }
                    }

                    var from = nowOffset;
                    var requested = from;
                    if (max > 1 && !stopped)
                    {
                        // 连续滚动：每拍走 0.35 个视口，到底 / 到顶再反向。不瞬移，
                        // 更接近真实滚轮输入，避免每拍整篇重排把 WARP 表面内存顶爆。
                        var step = Math.Max(40, viewport * 0.35);
                        var next = from + (_memSoakUp ? -step : step);
                        if (next >= max) { next = max; _memSoakUp = true; }
                        else if (next <= 0) { next = 0; _memSoakUp = false; }
                        scroll.Offset = new Vector(0, next);
                        requested = next;
                    }
                    else
                    {
                        if (!stopped) _soakNoScroll++;
                    }
                    _soakRequested = requested;

                    var panel = scroll.GetVisualDescendants().OfType<TranscriptVirtualizingPanel>().FirstOrDefault();
                    var realized = panel is null ? "-1..-1" : $"{panel.FirstRealizedIndex}..{panel.LastRealizedIndex}";
                    var kids = panel?.Children.Count ?? -1;
                    log.Line($"t={Environment.TickCount64} tick={_soakTicks} mode={mode} " +
                             $"from={from:0} req={requested:0} max={max:0} ext={extent:0} vp={viewport:0} " +
                             $"d={observedDelta:0} items={items} earlier={earlier} pages={_soakEarlierPages} " +
                             $"halt={stopped} kids={kids} realized={realized}");
                    if (_soakTicks % 16 == 0)
                    {
                        log.Line($"sum ticks={_soakTicks} travel={_soakTravel:0} pages={_soakEarlierPages} " +
                                 $"observedMin={_soakObservedMin:0} observedMax={_soakObservedMax:0} " +
                                 $"stuck={_soakStuck} unmoved={_soakUnmoved} noScroll={_soakNoScroll} " +
                                 $"items={items} heap={GC.GetTotalMemory(false) / 1048576} priv={MemoryGuard.PrivateMb}" +
                                 TallestRowNote(list, panel));
                    }
                    if (StartTrace.Enabled)
                    {
                        StartTrace.Mark($"memory.soak.scroll from={from:0} to={scroll.Offset.Y:0} max={max:0} " +
                                        $"extent={extent:0} viewport={viewport:0} realized={realized}");
                    }
                });
            _memSoakTimer.Start();

            // 实测最高的那一行：上千像素的行会让视口一直停在同一行，滚动条在动而新行不再实现，
            // 表现就是「滚了但什么都看不到」。估高命中不了这种情况，必须读容器的 Bounds。
            static string TallestRowNote(ItemsControl? list, TranscriptVirtualizingPanel? panel)
            {
                if (list is null || panel is null) return " tall=-";
                var height = 0.0;
                var index = -1;
                Control? tallest = null;
                for (var i = panel.FirstRealizedIndex; i <= panel.LastRealizedIndex; i++)
                {
                    if (i < 0 || list.ContainerFromIndex(i) is not { } container) continue;
                    if (container.Bounds.Height <= height) continue;
                    height = container.Bounds.Height;
                    index = i;
                    tallest = container;
                }
                if (index < 0 || list.Items[index] is not TranscriptRow tall) return " tall=-";
                var what = tall switch
                {
                    ToolRow tool => $"tool fold={tool.FoldMode}",
                    ThoughtRow thought => $"thought fold={thought.FoldMode}",
                    ToolBatchRow batch => $"batch open={batch.IsOpen}",
                    _ => tall.GetType().Name,
                };
                // 正文排版宽度：宽度被压小时 Markdown 会按窄栏折行，行高会成倍虚高。
                var md = tallest?.GetVisualDescendants().OfType<MarkdownView>().FirstOrDefault();
                var mv = md is null ? "mv=-" : $"mv={md.Bounds.Width:0}x{md.Bounds.Height:0}";
                return $" tall={height:0}@{index}({what} est={tall.EstimatedRowHeight:0} chars={tall.EstimatedChars} {mv})";
            }
        }

        // 取证：到点投递一次收尾 GC 请求，给「首次滚动恢复」准备一次真实回收。
        if (Program.MemSoakGcAt > 0 && !_memSoakGcScheduled)
        {
            _memSoakGcScheduled = true;
            StartTrace.Mark($"memory.probe.gc.schedule at={Program.MemSoakGcAt}");
            DispatcherTimer.RunOnce(() =>
            {
                StartTrace.Mark($"memory.probe.gc.request pwsp={MemoryGuard.PwspMb} " +
                                $"private={MemoryGuard.PrivateMb}");
                MemoryGuard.RequestFinishCollect();
            }, TimeSpan.FromSeconds(Program.MemSoakGcAt));
        }
        // 取证：运行时关掉艺术层 / 模糊（不重启进程），量背景层对专用工作集的贡献。
        if (!string.IsNullOrWhiteSpace(Program.AbRuntime) && !_abRuntimeScheduled)
        {
            _abRuntimeScheduled = true;
            ScheduleRuntimeAb(Program.AbRuntimeTarget, Program.AbRuntimeAtSec);
        }
        // 取证：到点最小化 4 s 再还原，覆盖最小化与恢复后的首帧。
        if (Program.MemSoakMinimizeAt > 0 && !_memSoakMinimizeScheduled)
        {
            _memSoakMinimizeScheduled = true;
            ScheduleMinimizeProbe(Program.MemSoakMinimizeAt);
        }
        // 恢复布局可能直接停在某个页签：首帧前只实例化当前可见的那一块面板。
        MaterializePaneHosts();
        StartTrace.Mark($"hook.panes {hookClock.Elapsed.TotalMilliseconds:0.0}");
        Dispatcher.UIThread.Post(() =>
        {
            MaterializePaneHosts();
            // 切工作区后检查器面板是新模板实例：用量条的 SizeChanged 要重新挂上。
            HookInspectorUsage();
            _ = WorkbenchContent;
        }, DispatcherPriority.Loaded);
        // 工作台页签与检查器用量条都在懒加载模板里：切工作区时由 ResetWorkspaceViewCaches
        // 清掉旧引用，等新面板可见时再按可视树补找。
        SyncResizeHandles();
        SyncNarrowChrome();
        StartTrace.Mark($"hook.chrome.narrow {hookClock.Elapsed.TotalMilliseconds:0.0}");
        // 主区四个面板共用 workersUiTheme 主题包（ChatACP 原版：编辑器区各 webview 独立应用侧包）。
        ApplyWorkersResources(vm);
        StartTrace.Mark($"hook.chrome {hookClock.Elapsed.TotalMilliseconds:0.0}");

        // X4 取证：右栏外框与终端视图在切换前后的实例标记。外框是 XAML 里唯一一份，
        // 终端视图按「工作区 + 页签」缓存，切走再切回应挂回同一个控件。
        if (StartTrace.Enabled)
        {
            static string Ref(Control? c) =>
                c is null ? "-" : RuntimeHelpers.GetHashCode(c).ToString("x8");
            var terms = _terminalViews.Keys
                .Where(k => k.StartsWith(TerminalViewKey(vm.Cwd, ""), StringComparison.Ordinal))
                .OrderBy(k => k, StringComparer.Ordinal)
                .Select(k => k[(k.LastIndexOf('\u001f') + 1)..] + "=" + Ref(_terminalViews[k]));
            StartTrace.Mark($"details.tree frame={Ref(this.FindControl<Border>("DetailsFrame"))} " +
                            $"tabs={vm.DetailsTabs.Count} width={_effectiveDetailsWidth:0.#} " +
                            $"terms={string.Join(",", terms)}");
        }
        StartTrace.Mark($"hook.x4 {hookClock.Elapsed.TotalMilliseconds:0.0}");

        vm.PropertyChanged -= OnViewModelPropertyChanged;
        vm.PropertyChanged += OnViewModelPropertyChanged;
        // X-10：主树动态行（工作区 / 会话 / 页签）集合变化时合并投递一次名称补全。
        vm.Workspaces.CollectionChanged -= OnAccessibilityCollectionChanged;
        vm.Workspaces.CollectionChanged += OnAccessibilityCollectionChanged;
        vm.Sessions.CollectionChanged -= OnAccessibilityCollectionChanged;
        vm.Sessions.CollectionChanged += OnAccessibilityCollectionChanged;
        vm.SessionTabs.CollectionChanged -= OnAccessibilityCollectionChanged;
        vm.SessionTabs.CollectionChanged += OnAccessibilityCollectionChanged;
        vm.Details.DetailsTabs.CollectionChanged -= OnAccessibilityCollectionChanged;
        vm.Details.DetailsTabs.CollectionChanged += OnAccessibilityCollectionChanged;
        vm.Details.SecondaryTabs.CollectionChanged -= OnAccessibilityCollectionChanged;
        vm.Details.SecondaryTabs.CollectionChanged += OnAccessibilityCollectionChanged;
        HookDisplayRows();
        // G5：系统「显示动画」运行中变更时同步 noMotion / toast / 设置项（不改用户覆盖）。
        MotionPolicy.Changed -= OnMotionPolicyChanged;
        MotionPolicy.Changed += OnMotionPolicyChanged;
        vm.ScrollRequested -= OnScrollRequested;
        vm.ScrollRequested += OnScrollRequested;
        vm.HistoryRevealed -= OnHistoryRevealed;
        vm.HistoryRevealed += OnHistoryRevealed;
        // 源代码管理的折叠 / 视图 / 排序变化：并到同一条布局保存链（本帧后合并写盘）。
        vm.LayoutSaveRequested -= OnLayoutSaveRequested;
        vm.LayoutSaveRequested += OnLayoutSaveRequested;
        vm.FollowRequested -= OnFollowRequested;
        vm.FollowRequested += OnFollowRequested;
        vm.NewTailRequested -= OnNewTailRequested;
        vm.NewTailRequested += OnNewTailRequested;
        // 会话视图换了一条：清选区 + 按目标会话恢复滚动位置。
        vm.SessionViewChanged -= OnSessionViewChanged;
        vm.SessionViewChanged += OnSessionViewChanged;
        vm.ComposerFocusRequested -= OnComposerFocusRequested;
        vm.ComposerFocusRequested += OnComposerFocusRequested;
        vm.ComposerFocusWithCaretRequested -= OnComposerFocusWithCaretRequested;
        vm.ComposerFocusWithCaretRequested += OnComposerFocusWithCaretRequested;
        // 输入卡光标（插入引用落点）：一次接管，随窗口生命周期。
        HookComposerCaret();
        vm.FileTreeSearchFocusRequested -= OnFileTreeSearchFocusRequested;
        vm.FileTreeSearchFocusRequested += OnFileTreeSearchFocusRequested;
        vm.CopyRequested -= OnCopyRequested;
        vm.CopyRequested += OnCopyRequested;
        vm.AgentTerminalFocusRequested -= OnAgentTerminalFocusRequested;
        vm.AgentTerminalFocusRequested += OnAgentTerminalFocusRequested;
        vm.AgentTerminalDrawerOpened -= OnAgentTerminalDrawerOpened;
        vm.AgentTerminalDrawerOpened += OnAgentTerminalDrawerOpened;
        vm.FileOpenRequested -= OnFileOpenRequested;
        vm.FileOpenRequested += OnFileOpenRequested;
        vm.TerminalFileRefRequested -= OnTerminalFileRefRequested;
        vm.TerminalFileRefRequested += OnTerminalFileRefRequested;
        vm.AgentTerminals.OutputAppended -= OnAgentTerminalOutputAppended;
        vm.AgentTerminals.OutputAppended += OnAgentTerminalOutputAppended;
        if (_scroll is not null)
        {
            _scroll.ScrollChanged -= OnTranscriptScrollChanged;
            _scroll.ScrollChanged += OnTranscriptScrollChanged;
            // 钉底 / 平滑跟随：ChatACP useScrollLifecycle 的三态行为（显式挂载，参数见该文件常量）。
            TranscriptAutoScroll.SetEnabled(_scroll, true);
            // 状态投影：行为的三态是唯一状态源，VM 的 AtBottom / 未读浮标跟着它走。
            TranscriptAutoScroll.StateChanged -= OnTranscriptScrollStateChanged;
            TranscriptAutoScroll.StateChanged += OnTranscriptScrollStateChanged;
            TranscriptAutoScroll.ScrollIntent -= OnTranscriptScrollIntent;
            TranscriptAutoScroll.ScrollIntent += OnTranscriptScrollIntent;
        }
        // 用量条轨宽要回读给 VM：Avalonia 没有百分比宽度绑定（nx `.ins-usage-fill{width:pct}`）。
        HookInspectorUsage();
        StartTrace.Mark($"hook.subs {hookClock.Elapsed.TotalMilliseconds:0.0}");
        HookFlyouts();
        // 工作区行的双击在树级的隧道阶段识别：行模板会被单击重建、行内 Button 又会把
        // PointerPressed 标成 Handled，见 OnWorkspaceTreePressed。
        if (this.FindControl<ItemsControl>("WorkspaceTree") is { } workspaceTree)
        {
            workspaceTree.RemoveHandler(PointerPressedEvent, OnWorkspaceTreePressed);
            workspaceTree.AddHandler(PointerPressedEvent, OnWorkspaceTreePressed,
                RoutingStrategies.Tunnel, handledEventsToo: true);
        }
        // 页签条的滚轮横滚：ScrollViewer 的类处理器先吃掉纵向滚轮并标 Handled，XAML 上的实例处理器
        // 收不到，所以挂在隧道阶段。
        StartTrace.Mark($"hook.flyouts {hookClock.Elapsed.TotalMilliseconds:0.0}");
        if (this.FindControl<ScrollViewer>("DetailsTabScroll") is { } tabScroll)
        {
            tabScroll.RemoveHandler(PointerWheelChangedEvent, OnDetailsTabWheel);
            tabScroll.AddHandler(PointerWheelChangedEvent, OnDetailsTabWheel,
                RoutingStrategies.Tunnel, handledEventsToo: true);
        }
        StartTrace.Mark($"hook.end {hookClock.Elapsed.TotalMilliseconds:0.0} " +
                        $"gc={GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}");
    }

    /// <summary>
    /// 两枚锚定浮层（新建 Worker 弹层 / worker 头 ⋮ 菜单）的定位挂在它们自己的 `IsVisible` 变更上：
    /// Render 优先级高于 Background（见 `OnViewModelPropertyChanged` 那条兜底），若推迟一拍再量，
    /// 浮层会先在 Margin 的兜底值上渲染一帧再跳位。同步定位则第一帧就在锚点下方。
    /// </summary>
}
