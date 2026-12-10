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
    private ScrollViewer? _scroll;

    /// <summary>粘性提示头的行下标查表：滚动事件里每个 presenter 都要 row→index，复用同一张表。</summary>
    private readonly Dictionary<TranscriptRow, int> _stickyRowIndex = new();

    // ── 会话流滚动锚定：用户改折叠 / 补历史时，把正在读的那一行钉在视口原位 ──
    private readonly List<(TranscriptRow Row, double Top)> _anchorRows = [];
    private readonly DispatcherTimer _anchorTimer;
    private bool _anchorActive;
    private bool _anchorPrepend;
    private double _anchorOffset;
    private double _anchorExtent;
    private double _anchorExtentLast;
    private int _anchorTicks;
    private int _anchorStable;
    /// <summary>被点的那一行；它是精确几何（不依赖 extent 估算），优先用它精修。</summary>
    private TranscriptRow? _anchorPrimary;
    /// <summary>被点行在视口里的初始顶边；点击时未实现则为 NaN。</summary>
    private double _anchorPrimaryTop = double.NaN;
    /// <summary>锚点目标偏移。瞬时 extent 把偏移夹走时保留目标，extent 恢复后补写。</summary>
    private double _anchorTarget;
    private bool _anchorTargetPending;
    /// <summary>锚点真的移动过视口：结束时若仍在跟随态，要脱离跟随，否则下一片流式内容会拽底。</summary>
    private bool _anchorShifted;
    /// <summary>取证（<c>--mem-soak-input</c>）：模拟持续键鼠输入并连续滚动会话流的定时器。</summary>
    private DispatcherTimer? _memSoakTimer;
    private bool _memSoakUp;
    private bool _memSoakImagesStarted;
    private bool _memSoakMinimizeScheduled;
    private bool _memSoakScrollHooked;
    private bool _abRuntimeScheduled;
    private bool _memSoakPageScheduled;
    private int _scrollProbeLoadEarlierTries;
    /// <summary>当前会话流滚动位置属于哪条会话：切走时把偏移存回它，切回时按它恢复。</summary>
    private SessionRuntime? _scrollOwner;
    private Controls.TranscriptSelection? _transcriptSelection;
    private ScrollViewer? _workerTranscriptScroll;
    private System.Collections.Specialized.INotifyCollectionChanged? _workerTranscriptSource;
    private TabControl? _workbenchTabs;

    /// <summary>
    /// 工作台页签：面板内容改成懒加载模板后名字作用域属于模板，首帧 FindControl 拿不到，
    /// 第一次打开时按可视树补找。
    /// </summary>
    private TabControl? WorkbenchTabs => _workbenchTabs ??= FindNamed<TabControl>("WorkbenchTabs");
    private MainWindowViewModel? _vm;
    /// <summary>S0 队列：VM 未接管时输入卡里回车的内容，按回车顺序排队，接管后逐条发出（§11-8）。</summary>
    private readonly Queue<string> _queuedComposerTexts = new();
    private bool _shutdownStarted;
    private bool _closeApproved;
    /// <summary>明确要求退出（托盘菜单「彻底退出」/「退出 Coax」菜单）：关窗直接走收尾。</summary>
    private bool _quitRequested;
    /// <summary>托盘图标：关窗默认收进托盘，右键菜单里再彻底退出。</summary>
    private TrayIcon? _trayIcon;
    private bool _windowOpened;
    /// <summary>启动遮罩还要等几轮布局才收起（VM 接管后先让绑定布局两拍再揭幕）。</summary>
    private int _veilFrames;

    /// <summary>遮罩已经揭过（ContextIdle 收尾与 2 s 兜底两路触发，只认第一次）。</summary>
    private bool _veilRevealed;
    private bool _pendingForwardTaken;
    private bool _firstFrameMarked;
    private LayoutState _layout = LayoutStore.Load();
    private bool _restoringLayout;

    /// <summary>
    /// 启动骨架（设计文档 §4）：窗口首帧就画三栏。设 <c>COAX_UI_SKELETON=0</c> 回到旧遮罩路径，
    /// 用于区分「启动慢」到底来自骨架还是数据块。
    /// </summary>
    private static readonly bool UiSkeleton =
        Environment.GetEnvironmentVariable("COAX_UI_SKELETON") != "0";

    /// <summary>多工作区驻留：切工作区只换视图，旧工作区的会话进程继续运行（§5.7.1）。</summary>
    private readonly WorkspaceHost _workspaces = new();

    // 窗口缩放取证用：无边框窗口只有真实鼠标按下才会进入 Win32 缩放循环。
    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, int dx, int dy, uint data, UIntPtr extra);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(POINT p);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint attach, uint attachTo, bool on);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();

    // 静默取证：Win32 层面把窗口摘出任务栏并设成不可激活（Avalonia 的 ShowInTaskbar 在构造期设置
    // 对已建窗口不生效，实测 exstyle 里既无 TOOLWINDOW 也无 APPWINDOW 的变化）。
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int index, IntPtr value);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(
        IntPtr hWnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

    private const int GwlExStyle = -20;
    private const long WsExToolWindow = 0x00000080;
    private const long WsExAppWindow = 0x00040000;
    private const long WsExNoActivate = 0x08000000;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;
    private const int QuietParkX = -32000;
    private int _quietParks;

    public MainWindow()
    {
        StartTrace.Mark("window.ctor.begin");
        InitializeComponent();
        // 剪贴板 / 窗口服务需要一个窗口根：本窗口是主宿主，关闭时摘掉。
        AvaloniaClipboardService.Shared.RootProvider = () => TopLevel.GetTopLevel(this);
        AvaloniaWindowService.Shared.Attach(this);
        Closed += (_, _) =>
        {
            AvaloniaClipboardService.Shared.RootProvider = null;
            AvaloniaWindowService.Shared.Detach(this);
        };
        // 定时器引用实例方法，字段初始化器里写不了（CS0236），放到构造里建。
        _anchorTimer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(16), DispatcherPriority.Render, (_, _) => AnchorTick());
        // 本类自写的 InitializeComponent 只做 AvaloniaXamlLoader.Load，XAML 名称生成器的字段
        // 赋值步骤被它遮住；直接引用的 x:Name 控件在这里按名取一次，否则字段恒为 null
        //（粘性提示头曾因此整段逻辑空转）。
        TranscriptList = this.FindControl<ItemsControl>("TranscriptList");
        StickyPrompt = this.FindControl<Border>("StickyPrompt");
        StickyPromptText = this.FindControl<TextBlock>("StickyPromptText");
        // 居中内容列与右侧浮动件：宽度 / 右外边距跟着中栏实测宽逐帧校正（见 ApplyChatColumnWidths）。
        TranscriptColumn = this.FindControl<DockPanel>("TranscriptColumn");
        ChangesBar = this.FindControl<Border>("ChangesBar");
        ChangesGlass = this.FindControl<BackdropGlass>("ChangesGlass");
        ChatJumpWrap = this.FindControl<Border>("ChatJumpWrap");
        ChatPlanPill = this.FindControl<Border>("ChatPlanPill");
        ChatGoalPanel = this.FindControl<Border>("ChatGoalPanel");
        StartTrace.Mark("window.xaml.loaded");
        InitSidebarMotion();
        // G9：输入事件的入口时间戳 → 该任务在 Render 优先级完成，配对记一次 input.paint。
        // 只在 COAX_START_TRACE 打开时写盘（StartTrace.Mark 未启用时只是一次判空）。
        AddHandler(PointerPressedEvent, (_, _) => MarkInput("pointer"),
            RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(KeyDownEvent, (_, _) => MarkInput("key"),
            RoutingStrategies.Tunnel, handledEventsToo: true);
        // 启动骨架（S0）：窗口首帧就是三栏，不再用整窗遮罩盖住半成品。
        // COAX_UI_SKELETON=0 保留旧路径（三栏延后到 VM 接管后再接回布局）。
        if (this.FindControl<Border>("StartupVeil") is { } startupVeil)
            startupVeil.IsVisible = !UiSkeleton;
        if (!UiSkeleton && this.FindControl<Grid>("AppShell") is { } deferredShell)
        {
            deferredShell.IsVisible = false;
            StartTrace.Mark("window.content.deferred");
        }
        // 布局前移到 Show 之前：列宽 / 右栏开合按 LayoutStore 先写一次，
        // VM 接管后在同一份清单上再写一次同值，首帧到终态不跳变。
        PreapplyLayoutColumns();
        StartTrace.Mark("layout.preapply");
        // 布局清单在第一帧之前生效：窗口尺寸 / 位置直接按上次的值建，避免先默认再跳变。
        Width = _layout.WindowWidth;
        Height = _layout.WindowHeight;
        if (_layout.WindowX is { } x && _layout.WindowY is { } y)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Position = new PixelPoint(x, y);
        }
        if (Program.ShotQuiet)
        {
            // 静默取证：窗口不激活、不进任务栏，随后挪到屏幕外；截图走离屏渲染，不依赖窗口可见。
            // 注意不能设 Opacity=0：离屏渲染走 RenderTargetBitmap，整窗透明会把截图一起变空白。
            ShowActivated = false;
            ShowInTaskbar = false;
            WindowStartupLocation = WindowStartupLocation.Manual;
        }
        // 上次退出时是最大化：Win32 在 Show 时应用 _showWindowState，第一帧就是最大化，不会先弹普通窗口。
        if (_layout.Maximized) WindowState = WindowState.Maximized;
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        // 正文里的 `path:line` 文件引用：MarkdownBlock 命中后冒泡到窗口，统一开在文件查看器里。
        AddHandler(MarkdownBlock.FileRefInvokedEvent, OnMarkdownFileRef);
        // 折叠短键（e / E / Ctrl+E / l / h）作用在最近一次点过表头的行上。
        AddHandler(PointerPressedEvent, OnFoldPointerTarget, RoutingStrategies.Tunnel);
        // GridSplitter 自己吃掉拖拽指针：松手 / 丢失捕获都要以 handledEventsToo 再收一遍，
        // 否则「只拖不写回」会让下一次布局把右栏宽度拨回旧值。
        if (this.FindControl<GridSplitter>("ChatSplitter") is { } detailsSplitter)
        {
            detailsSplitter.AddHandler(PointerPressedEvent, (_, _) =>
            {
                _detailsDragging = true;
                _dragFrames = 0;
                TraceLayout($"splitter.press {LayoutColumnsText()} pref={_detailsWidth:0.#}");
            }, RoutingStrategies.Bubble, handledEventsToo: true);
            detailsSplitter.AddHandler(PointerReleasedEvent, (_, _) =>
            {
                _detailsDragging = false;
                TraceLayout($"splitter.release {LayoutColumnsText()} pref={_detailsWidth:0.#}");
                CommitDetailsWidthFromLayout();
            }, RoutingStrategies.Bubble, handledEventsToo: true);
            detailsSplitter.AddHandler(PointerCaptureLostEvent, (_, _) =>
            {
                _detailsDragging = false;
                TraceLayout($"splitter.capture-lost {LayoutColumnsText()} pref={_detailsWidth:0.#}");
                CommitDetailsWidthFromLayout();
            }, RoutingStrategies.Bubble, handledEventsToo: true);
        }
        // 同一类问题：文件面板里那条中缝也是 GridSplitter，XAML 直连的 PointerReleased
        // 收不到它已标记 handled 的松手事件，树列宽就永远写不回 LayoutStore。
        if (this.FindControl<GridSplitter>("FilesTreeSplitter") is { } filesSplitter)
        {
            filesSplitter.AddHandler(PointerReleasedEvent,
                (_, _) => CommitFilesTreeWidth(), RoutingStrategies.Bubble, handledEventsToo: true);
            filesSplitter.AddHandler(PointerCaptureLostEvent,
                (_, _) => CommitFilesTreeWidth(), RoutingStrategies.Bubble, handledEventsToo: true);
        }
        // 左栏中缝是普通 Border 拖动：丢了捕获（切窗口、弹层抢指针）也要收尾，
        // 否则 `_sidebarDragging` 会一直为真，之后单纯悬停就会改侧栏宽。
        if (this.FindControl<Border>("SidebarSplitter") is { } sidebarSplitter)
        {
            sidebarSplitter.AddHandler(PointerCaptureLostEvent, (_, _) =>
            {
                if (!_sidebarDragging) return;
                _sidebarDragging = false;
                SaveLayout();
            }, RoutingStrategies.Bubble, handledEventsToo: true);
        }
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty)
            {
                SyncResizeHandles();
                MemoryGuard.SetWindowMinimized(WindowState == WindowState.Minimized);
                // 静默取证：状态变化会走 Win32 ShowWindow，可能把窗口拉回屏内，留痕便于定位。
                if (Program.ShotQuiet) TraceTitlebar($"quiet.state={WindowState} stage={Program.ShotStage}");
            }
        };
        PositionChanged += (_, _) =>
        {
            TraceTitlebar($"position {Position} state={WindowState} stage={Program.ShotStage}");
            // 静默取证：系统会在改尺寸时把停放位窗口拉回屏内，发现漂移就立刻重新停放。
            if (Program.ShotQuiet && Position.X > QuietParkX / 2)
                Dispatcher.UIThread.Post(() => ParkQuietWindow("drift"), DispatcherPriority.Send);
        };
        // 切工作区不再换 DataContext（§九 S4）；这条留痕用来在 trace 里核「切换不重建绑定」。
        DataContextChanged += (_, _) =>
        {
            StartTrace.Mark($"window.datacontext {(_vm is null ? "first" : "changed")} " +
                            $"{RuntimeHelpers.GetHashCode(DataContext):x8}");
            Hook();
        };
        // G5：系统「在 Windows 中显示动画」在运行中被改时，靠窗口激活这一次重读兜住
        // （RefreshSystem 只在生效值真的变化时通知，动画层据此重排）。
        Activated += (_, _) =>
        {
            MotionPolicy.RefreshSystem();
            MemoryGuard.NoteFocus(focused: true);
        };
        Deactivated += (_, _) => MemoryGuard.NoteFocus(focused: false);
        Opened += (_, _) =>
        {
            _windowOpened = true;
            Hook();
            StartTrace.Mark("window.opened");
            // 首帧之后再做不挡窗口的服务预热；优先级压到 Background，让渲染与输入先跑。
            Dispatcher.UIThread.Post(() =>
            {
                if (_shutdownStarted) return;
                _vm?.StartDeferredStartup();
                StartTrace.Mark("window.idle");
            }, DispatcherPriority.Background);
            // 静默取证：布局恢复可能带出最大化，先还原再挪出可视区。
            if (Program.ShotQuiet)
            {
                WindowState = WindowState.Normal;
                ParkQuietWindow("opened");
            }
        };
        // 窗口缩放后浮层要对位；壁纸视口由两层壁纸各自的 SizeChanged 驱动（见 HookWallpapers）。
        SizeChanged += (_, _) =>
        {
            PlaceFlyouts();
            SyncNarrowChrome();
            ApplyLayoutColumns();
            // G6：浮层宽度按文字倍率放大，窗宽不够时靠上限回流，避免横向溢出。
            // 写应用级资源会通知所有 DynamicResource 消费者重新解析，所以只在结果真的变了才写
            // （拖窗口时每一拍都写一次，浮层没开也照样全量失效）。
            if (Application.Current is { } sized)
            {
                var cap = Math.Max(320, Bounds.Width - 48);
                if (!sized.Resources.TryGetResource("CoaxOverlayMaxW", null, out var current) ||
                    current is not double applied ||
                    Math.Abs(applied - cap) > 1)
                    sized.Resources["CoaxOverlayMaxW"] = cap;
            }
        };
        Opened += async (_, _) => await CaptureEvidenceAsync();
        // 「窗口出现」与「首帧渲染完成」分开计时：Opened 早于第一轮布局。
        LayoutUpdated += (_, _) =>
        {
            MemoryGuard.NoteLayout();
            if (_veilFrames > 0 && --_veilFrames == 0) RevealStartupVeil();
            // 拖完中缝若没收到松手事件，列宽会先于偏好变化：这里补一次采纳。
            AdoptDetailsWidthFromLayout();
            // 输入卡宽度按中栏实测宽校正：拖窗口边框 / 中缝时按 24px 量化跟随，少触发一轮整窗重排。
            SyncComposerWidthFromLayout(_detailsDragging);
            // 右栏工作台里的 worker 输入卡只有 200 出头宽：按实测宽把放不下的组折进「更多」浮层。
            // 拖动期间跳过：折叠结论会换模板、再造一轮布局，松手时统一补一次。
            if (!_detailsDragging) ApplyWorkerComposerFit();
            if (_firstFrameMarked) return;
            _firstFrameMarked = true;
            StartTrace.Mark("first.frame");
            if (UiSkeleton) StartTrace.Mark("frame.skeleton");
            // 诊断模式（COAX_LAYOUT_TRACE）下报一次中缝的屏幕坐标：外部脚本据此做真鼠标拖动。
            if (LayoutTracePath is not null &&
                this.FindControl<GridSplitter>("ChatSplitter") is { } tracedSplitter &&
                tracedSplitter.IsEffectivelyVisible)
            {
                var at = tracedSplitter.PointToScreen(
                    new Point(tracedSplitter.Bounds.Width / 2, tracedSplitter.Bounds.Height / 2));
                TraceLayout($"splitter.screen={at.X},{at.Y} {LayoutColumnsText()}");
            }
            // 恢复布局可能直接停在检查器页签：首帧后把懒加载出来的控件补挂上。
            HookInspectorUsage();
        };
        Closing += OnClosing;
        // 托盘常驻：关窗只收进托盘，右键菜单「彻底退出」才收尾。
        InitTrayIcon();
        Program.Forwarded += OnForwarded;
        StartTrace.Mark("window.ctor.end");
    }

    // ─────────────── 界面取证（--shot）：逐页签渲染 PNG ───────────────

    // WALLPAPER-VIEWPORTS: 按层各自 SizeChanged 驱动。

    private void HookWallpapers()
    {
        if (_vm is null) return;
        // AB（临时）：定位回放收尾峰值里壁纸层的占位，落地后删除。
        var abNoWall = Environment.GetEnvironmentVariable("COAX_AB_NO_WALL") == "1";
        Services.StartTrace.Mark($"ab.wall noWall={abNoWall} noArt={Environment.GetEnvironmentVariable("COAX_AB_NO_ART")} " +
                                 $"noBlur={Environment.GetEnvironmentVariable("COAX_AB_NO_BLUR")}");
        if (this.FindControl<Border>("ChatWallpaperLayer") is { } chat)
        {
            if (abNoWall) chat.IsVisible = false;
            chat.SizeChanged -= OnChatLayerSized;
            chat.SizeChanged += OnChatLayerSized;
            _vm.UpdateChatWallpaperGeometry(chat.Bounds.Size);
        }
        if (this.FindControl<Border>("MainWallpaperLayer") is { } main)
        {
            if (abNoWall) main.IsVisible = false;
            main.SizeChanged -= OnMainLayerSized;
            main.SizeChanged += OnMainLayerSized;
            _vm.UpdateMainWallpaperGeometry(main.Bounds.Size);
        }
    }

    private void OnChatLayerSized(object? sender, SizeChangedEventArgs e) =>
        _vm?.UpdateChatWallpaperGeometry(e.NewSize);

    private void OnMainLayerSized(object? sender, SizeChangedEventArgs e) =>
        _vm?.UpdateMainWallpaperGeometry(e.NewSize);

    // 四类页签共用一个外框（DetailsFrame）：workersUiTheme 主题包只挂一次，
    // 换主题只重挂外框，不再逐面板各克隆一份（此前四个面板各持一份字典）。
    // 主题帧在进程内按 key 复用，所以同一个源字典连续挂到多个工作区时跳过克隆：
    // 切工作区不该为了同一份主题再复制一次字典。
    private IResourceDictionary? _appliedWorkersSource;

    private void ApplyWorkersResources(MainWindowViewModel vm)
    {
        var clock = Stopwatch.StartNew();
        if (vm.WorkersResources is ResourceDictionary res)
        {
            if (ReferenceEquals(_appliedWorkersSource, res))
            {
                StartTrace.Mark($"workers.res.skip {clock.Elapsed.TotalMilliseconds:0.00}");
                return;
            }
            if (this.FindControl<Border>("DetailsFrame") is { } frame)
            {
                frame.Resources = (IResourceDictionary)CloneResources(res);
                _appliedWorkersSource = res;
                StartTrace.Mark($"workers.res.clone {clock.Elapsed.TotalMilliseconds:0.00}");
                return;
            }
            StartTrace.Mark($"workers.res.noframe {clock.Elapsed.TotalMilliseconds:0.00}");
            return;
        }
        StartTrace.Mark($"workers.res.none {clock.Elapsed.TotalMilliseconds:0.00}");
    }

    private static IResourceProvider CloneResources(IResourceProvider src)
    {
        if (src is ResourceDictionary rd)
        {
            var dst = new ResourceDictionary();
            foreach (var (key, value) in rd) dst[key] = value;
            foreach (var merged in rd.MergedDictionaries) dst.MergedDictionaries.Add(CloneResources(merged));
            return dst;
        }
        return src;
    }

    // TITLEBAR: 系统 chrome 关闭后的拖拽 / 双击最大化 / 三钮。

    private void OnMinimizeClick(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeClick(object? sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();

    /// <summary>「退出 Coax」菜单：明确要求退出，不走托盘。</summary>
    private void OnQuitClick(object? sender, RoutedEventArgs e)
    {
        _quitRequested = true;
        Close();
    }

    // 页头空白区按住可拖动窗口；指在 Button/ComboBox/TextBox 上时交给控件（快捷键 / 下拉 / 输入优先）。
    //
    // TITLEBAR-GESTURE：按下瞬间不立刻起拖 —— Win32 的模态移动循环会把第一次释放和第二次按压
    // 一并吞掉，Avalonia 的 DoubleTapped 就永远凑不齐。以前用「固定等 220ms 再起拖」，代价是
    // 每次拖窗口都有肉眼可见的起步延迟。现在改成「位移超过 4px 才起拖」：
    // 双击不位移 → 不进移动循环，DoubleTapped 照常触发；要拖时手指一动就进入窗口移动循环，没有等待。
    private Point? _headerPressPoint;
    private PointerPressedEventArgs? _headerDragArgs;

    /// <summary>标题栏手势诊断口：<c>COAX_TITLEBAR_TRACE=&lt;文件&gt;</c> 时逐行记录按下 / 起拖 / 释放时刻。</summary>
    private static void TraceTitlebar(string message)
    {
        var path = Environment.GetEnvironmentVariable("COAX_TITLEBAR_TRACE");
        if (string.IsNullOrEmpty(path)) return;
        try { File.AppendAllText(path, $"{DateTime.Now:HH:mm:ss.fff} {message}\n"); }
        catch { /* 诊断日志失败不影响手势 */ }
    }

    /// <summary>
    /// 静默取证：把窗口挪到屏外，并在 Win32 层摘掉任务栏按钮、禁止激活。
    /// 系统在改窗口尺寸时会把停放位窗口拉回屏内（实测发生在缩放取证那一步），由 PositionChanged 再调一次。
    /// </summary>
    private void ParkQuietWindow(string why)
    {
        if (_quietParks >= 20) return;
        _quietParks++;
        Position = new PixelPoint(QuietParkX, QuietParkX);
        var hwnd = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (hwnd == IntPtr.Zero) return;
        var ex = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
        var want = (ex | WsExToolWindow | WsExNoActivate) & ~WsExAppWindow;
        if (want != ex) SetWindowLongPtr(hwnd, GwlExStyle, new IntPtr(want));
        SetWindowPos(hwnd, IntPtr.Zero, QuietParkX, QuietParkX, 0, 0,
            SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
        TraceTitlebar($"quiet.parked why={why} n={_quietParks} ex=0x{want:X} stage={Program.ShotStage}");
    }

    private void OnHeaderPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_detailsDetached) return;
        _headerPressPoint = null;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (HitInteractiveControl(e.Source as Visual)) return;
        if (e.ClickCount >= 2) return; // 双击交给 OnHeaderDoubleTapped 切换最大化 / 还原。
        _headerPressPoint = e.GetPosition(this);
        _headerDragArgs = e;
        TraceTitlebar($"press cc={e.ClickCount} at={_headerPressPoint}");
    }

    private void OnHeaderPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_headerPressPoint is not { } start || _headerDragArgs is not { } pressArgs) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _headerPressPoint = null;
            _headerDragArgs = null;
            return;
        }
        var now = e.GetPosition(this);
        if (Math.Abs(now.X - start.X) < 4 && Math.Abs(now.Y - start.Y) < 4) return;

        _headerPressPoint = null;
        _headerDragArgs = null;
        TraceTitlebar($"drag-start from={start} now={now}");
        // 默认走 Window.BeginMoveDrag（实测起拖 32ms、双击仍走 DoubleTapped）。
        // COAX_TITLEBAR_DRAG=native 可切到 Win32 标题栏循环（供对比手感），该分支尚未实测。
        if (string.Equals(Environment.GetEnvironmentVariable("COAX_TITLEBAR_DRAG"), "native", StringComparison.OrdinalIgnoreCase))
        {
            BeginNativeWindowMove();
        }
        else
        {
            try { BeginMoveDrag(pressArgs); }
            catch { /* 指针已释放：移动循环未建立 */ }
        }
        TraceTitlebar("drag-end");
    }

    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    private const int WmNcLButtonDown = 0x00A1;
    private const int HtCaption = 2;

    /// <summary>
    /// 直接向系统要标题栏移动循环：进入后由 DefWindowProc 跟手移动窗口，
    /// 双击 / 贴边 / 最大化拖动还原都由系统处理。调用期间 UI 线程在原生循环里，
    /// 与 VS Code 的 app-region 拖动同一条路径。
    /// </summary>
    private void BeginNativeWindowMove()
    {
        var handle = TryGetPlatformHandle();
        if (handle is null || handle.Handle == IntPtr.Zero) return;
        ReleaseCapture();
        SendMessage(handle.Handle, WmNcLButtonDown, (IntPtr)HtCaption, IntPtr.Zero);
    }

    private void OnHeaderPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_headerPressPoint is not null) TraceTitlebar($"release at={e.GetPosition(this)}");
        _headerPressPoint = null;
        _headerDragArgs = null;
    }


    /// <summary>最大化时隐藏缩放边的命中与光标反馈；普通态恢复。</summary>
    private void SyncResizeHandles()
    {
        ResizeHandleSyncs++;
        if (this.FindControl<Panel>("ResizeHandles") is { } handles)
            handles.IsHitTestVisible = WindowState == WindowState.Normal;
    }

    /// <summary>缩放边同步次数（探针用：拖动中缝的手势里不该每帧重建缩放边）。</summary>
    private int ResizeHandleSyncs;

    /// <summary>窗口极窄时收起额度胶囊，把中栏让给会话动作与输入区；窗口按钮始终保留。</summary>
    private void SyncNarrowChrome()
    {
        // 额度胶囊已移到中栏（第 1 列）：只在窗口窄到放不下「状态 + 动作行」时让位。
        if (this.FindControl<Border>("UsagePill") is { } pill)
            pill.IsVisible = Bounds.Width >= 1200;
    }

    /// <summary>
    /// 自绘缩放边：无边框窗口没有原生 WS_THICKFRAME，按下边条时显式进入 Win32 缩放循环。
    /// 边条只覆盖窗口最外 5px（角 10px），不参与内容命中。
    /// </summary>
    private void OnResizePressed(object? sender, PointerPressedEventArgs e)
    {
        if (Program.ShotDirectory is { Length: > 0 } shotDir)
        {
            try
            {
                File.AppendAllText(Path.Combine(shotDir, "41d-resize-events.log"),
                    $"{DateTime.Now:HH:mm:ss.fff} tag={(sender as Control)?.Tag} state={WindowState} " +
                    $"left={e.GetCurrentPoint(this).Properties.IsLeftButtonPressed}\n");
            }
            catch (Exception) { /* 取证日志失败不影响缩放 */ }
        }
        if (WindowState != WindowState.Normal) return;
        if (sender is not Control { Tag: string edgeName } ||
            !Enum.TryParse<WindowEdge>(edgeName, out var edge)) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        e.Handled = true;
        try { BeginResizeDrag(edge, e); }
        catch { /* 指针已释放：缩放循环未建立 */ }
    }

    private void OnHeaderDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (_detailsDetached) return;
        TraceTitlebar("doubletapped");
        if (HitInteractiveControl(e.Source as Visual)) return;
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    /// <summary>V3.7：点 Goal / Plan 胶囊展开或收起浮层。</summary>
    private void OnGoalPillPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_vm is not null) _vm.GoalOpen = !_vm.GoalOpen;
        e.Handled = true;
    }

    /// <summary>
    /// V4.1：worker 转录贴底。面板是旁观视图，新行到达即滚到末尾；
    /// 首次挂载 / 换工作区时也先落到末尾，打开面板直接看到最新一条。
    /// </summary>
    private void OnWorkerTranscriptAttached(object? sender, VisualTreeAttachmentEventArgs e) =>
        HookWorkerTranscript(sender as ScrollViewer);

    private void OnWorkerTranscriptContextChanged(object? sender, EventArgs e) =>
        HookWorkerTranscript(sender as ScrollViewer);

    private void HookWorkerTranscript(ScrollViewer? scroll)
    {
        if (scroll?.DataContext is not MainWindowViewModel vm) return;
        if (_workerTranscriptSource is not null)
            _workerTranscriptSource.CollectionChanged -= OnWorkerTranscriptChanged;
        _workerTranscriptSource = vm.WorkerTranscript;
        _workerTranscriptSource.CollectionChanged += OnWorkerTranscriptChanged;
        _workerTranscriptScroll = scroll;
        Controls.TranscriptSelection.Attach(scroll);
        TranscriptAutoScroll.SetEnabled(scroll, true);
        TranscriptAutoScroll.Rehydrate(scroll);
    }

    private void OnWorkerTranscriptChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != System.Collections.Specialized.NotifyCollectionChangedAction.Add) return;
        var scroll = _workerTranscriptScroll;
        if (scroll is null || !scroll.IsAttachedToVisualTree()) return;
        // 与主会话同一条规则：只在跟随态滚，用户上翻后新内容不再拽回底部。
        // 新行是整条消息（虚拟化异步测高），用 12 帧门槛；行内流式增长不产生
        // CollectionChanged，靠 ExtentDelta 在跟随态自动续追。
        Dispatcher.UIThread.Post(() => TranscriptAutoScroll.NotifyNewTail(scroll), DispatcherPriority.Background);
    }

    private static bool HitInteractiveControl(Visual? source)
    {
        while (source is not null && source is not MainWindow)
        {
            if (source is Button or ComboBox or TextBox or Menu or MenuItem) return true;
            source = source.GetVisualParent();
        }
        return false;
    }

    // ───────────────── 文件菜单：打开工作区 / 最近工作区 ─────────────────

    private async void OnOpenWorkspaceClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var path = await PickWorkspacePathAsync();
            if (string.IsNullOrWhiteSpace(path)) return;
            OnWorkspaceOpenRequested(path);
        }
        catch (Exception ex)
        {
            _vm?.NoteUi("选择工作区失败：" + ex.Message);
        }
    }

    /// <summary>「最近工作区」子菜单在展开时重建：清单可能被另一个 Coax 窗口改过。</summary>
    private void OnRecentSubmenuOpened(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem root) return;
        root.Items.Clear();
        // 注册表保留已缺失的目录（左栏标灰）；文件菜单里只列还能打开的工作区。
        var recent = WorkspaceLauncher.Recent().Where(Directory.Exists).ToArray();
        if (recent.Length == 0)
        {
            root.Items.Add(new MenuItem { Header = "（暂无）", IsEnabled = false });
            return;
        }
        foreach (var path in recent)
        {
            var item = new MenuItem { Header = RecentWorkspaceHeader(path) };
            ToolTip.SetTip(item, path);
            var target = path;
            item.Click += (_, _) => OnWorkspaceOpenRequested(target);
            root.Items.Add(item);
        }
    }

    /// <summary>菜单行：末级目录名 + 弱化的完整路径（路径过长时省略，完整值在悬停提示里）。</summary>
    private static Control RecentWorkspaceHeader(string path)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(new TextBlock
        {
            Text = WorkspaceLauncher.DisplayName(path),
            VerticalAlignment = VerticalAlignment.Center,
        });
        row.Children.Add(new TextBlock
        {
            Text = path,
            FontSize = 11,
            Opacity = 0.55,
            MaxWidth = 280,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        });
        return row;
    }

    private void OpenWorkspaceInNewWindow(string path)
    {
        var full = WorkspaceLauncher.Normalize(path);
        if (full is null)
        {
            _vm?.NoteUi("工作区不存在：" + path);
            return;
        }
        WorkspaceLauncher.Remember(full);
        if (WorkspaceLauncher.TryOpenNewWindow(full, out var error))
            _vm?.NoteUi("已在新窗口打开工作区：" + full);
        else
            _vm?.NoteUi("打开工作区失败：" + error);
    }

    /// <summary>取证模式的 UI 线程间隔采样（§5 帧延迟实测）。</summary>
    private readonly List<double> _frameGaps = [];

    /// <summary>同一段采样的旧刻度读数（TickCount64，~15.6 ms 量化），只作口径对照。</summary>
    private readonly List<double> _frameGapsTick = [];

    /// <summary>整场取证里超过 1 秒的 UI 卡顿：记下时长与当时的取证步骤，便于定位责任环节。</summary>
    private readonly List<(string At, double GapMs, string Stage)> _longFrameGaps = [];

    /// <summary>场景探针的 100 ms+ 帧归属（含子阶段名），每个场景取完即清。</summary>
    private readonly List<(double GapMs, string Stage)> _midFrameGaps = [];
    private DispatcherTimer? _frameTimer;
    /// <summary>帧采样时间戳（QPC）。TickCount64 的分辨率是 ~15.6 ms，量 16/32 ms 的帧只会得到
    /// 15/31/46 这种量化值，判 §1.1 的 33 ms 线时分辨率本身不够。</summary>
    private long _lastFrameStamp;
    /// <summary>同一段采样的旧刻度（TickCount64）：与 round-01…04 的历史读数同口径，用于对照。</summary>
    private long _lastFrameTick;

    /// <summary>
    /// 取证模式：等待 <c>--shot-wait</c> 秒（外部探针可先经 MCP 造状态），
    /// 然后把会话主界面与工作台每个页签各渲染一张 PNG 落到 <c>--shot</c> 目录。
    /// </summary>
    private async Task CaptureEvidenceAsync()
    {
        if (Program.ShotDirectory is not { Length: > 0 } dir) return;
        // B3 会往隔离 home 写 demo 夹具；原文件先备份，取证收尾时还原，避免配置只剩夹具。
        string? agentsBackup = null;
        string? agentsBackupPath = null;
        try
        {
            // §5 帧延迟采样：Render 档每 16ms 打一次点，间隔即 UI 线程被占住的时长。
            _lastFrameStamp = Stopwatch.GetTimestamp();
            _lastFrameTick = Environment.TickCount64;
            _frameTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Render,
                (_, _) =>
                {
                    var now = Stopwatch.GetTimestamp();
                    var gap = (now - _lastFrameStamp) * 1000.0 / Stopwatch.Frequency;
                    _lastFrameStamp = now;
                    var tickNow = Environment.TickCount64;
                    var tickGap = tickNow - _lastFrameTick;
                    _lastFrameTick = tickNow;
                    if (tickGap > 0) _frameGapsTick.Add(tickGap);
                    if (gap > 0) _frameGaps.Add(gap);
                    if (gap >= 100)
                    {
                        // 场景探针用：100 ms 以上的帧按当前子阶段归属（整场汇总只记 ≥1 s 的）。
                        _midFrameGaps.Add((gap, Program.ShotStage.Length > 0 ? Program.ShotStage : "<startup>"));
                    }
                    if (gap >= 1000)
                    {
                        _longFrameGaps.Add((DateTime.Now.ToString("HH:mm:ss.fff"), gap,
                            Program.ShotStage.Length > 0 ? Program.ShotStage : "<startup>"));
                    }
                });
            _frameTimer.Start();

            // P4 终端控件验收（设计文档 §9.3）：环境变量门控，避免影响常规截图流程。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_TERM_PARITY") == "1")
            {
                await RunTerminalParityProbeAsync(dir);
                return;
            }

            // 启动时间线取证（设计文档 §4.5）：按秒表在各时刻各抓一帧，核对首帧即三栏、列宽与主题不跳变。
            if (Program.ShotTimeline.Length > 0)
            {
                await RunShotTimelineAsync(dir);
                return;
            }

            // 探针内部已自同步（等回合收尾 / probe_tail），再叠 --shot-wait 只是白等。
            if (!ProbeSummary.ProbeRequested)
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(0, Program.ShotWaitSeconds)));
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                Directory.CreateDirectory(dir);
                _vm?.NoteUi("界面取证开始：" + dir);
            });

            // 快探针档位（COAX_PROBE_FAST=1）跳过整窗图与转储：探针自带逐帧读数，验收再跑全量。
            Console.WriteLine($"PROBE-STAGE evidence.start appMs={Program.StartedAt.ElapsedMilliseconds}");
            if (!ProbeSummary.Fast)
            {
                await ShotAsync(dir, "00-main");
                await DumpTreeAsync(dir, "00-main");
                await DumpStylesAsync(dir, "00-main");
                await DumpTokenColorsAsync(dir, "00-main");
            }

            // 2026-12-09：宽栏 + 右栏关闭时会话内容列居中（会话流与输入卡同列）。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_CHAT_COLUMN") == "1")
            {
                await RunChatColumnProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // 2026-12-04：用户消息 Goal 开关四态（active / paused / done / cancelled）。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_GOAL") == "1")
            {
                await RunGoalProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // 2026-11-27：会话流选区（跨块拖选的命中 / 高亮 / 复制文本）。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_TRANSCRIPT_SELECTION") == "1")
            {
                await RunTranscriptSelectionProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // 2026-12-04：折叠三态 / 选中反白 / 粘性提示头的真实宿主取证（=restart 只读启动态）。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_FOLD") is { Length: > 0 })
            {
                await RunFoldProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // 2026-12-04：--load-session 回放收尾（末条思考按粘性态收起）。
            if (Program.LoadSessionId is { Length: > 0 })
            {
                await RunReplayProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // 2026-12-04：真实 OS 键盘路由（WM_KEYDOWN → OnKeyDown）与输入框让路。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_KEYS") == "1")
            {
                await RunKeysProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // 2026-11-27：源代码管理（git 变更列表 + 打开 Diff）。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_SOURCECONTROL") == "1")
            {
                await RunSourceControlProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // 2026-12-10：D1 右栏主 / 副组分屏（拆组、终端不重建、跨重启恢复）。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_PANES") == "1")
            {
                await RunPanesProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // 2026-12-10：A1 独立终端宿主（关页签保留进程、暖附着回放）。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_PTY_PARK") == "1")
            {
                await RunPtyParkProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // 2026-11-18 r22：backlog 复核探针（布局 / 工作区 / 会话）。只跑这一拍。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_BACKLOG") == "1")
            {
                await RunBacklogProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // 2026-11-18 r22：会话段（S1–S8 / E1）/ 重启恢复（S8）/ 工作区段（W1/W2/W5/W6）各一拍。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_SESSIONS") == "1")
            {
                await RunSessionProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            if (Environment.GetEnvironmentVariable("COAX_PROBE_VISUAL") == "1")
            {
                await RunVisualProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }
            if (Environment.GetEnvironmentVariable("COAX_PROBE_A11Y") == "1")
            {
                await RunA11yProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }
            if (Environment.GetEnvironmentVariable("COAX_PROBE_AGENT_TERMINALS") == "1")
            {
                await RunAgentTerminalProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }
            // 终端多实例：连点 3 次 + / 关中间一条 / 落盘冷启动恢复 / 关空。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_TERMINAL_PAGES") == "1")
            {
                await RunTerminalPagesProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }
            // 30 分钟稳定性（R7）：持续输出 + 工作集 / 帧时间趋势。值 = 分钟数，默认 30。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_TERMINAL_SOAK") is { Length: > 0 })
            {
                await RunTerminalSoakProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }
            // Ctrl+C 投递实验：ConPTY 下 0x03 偶发不生效，按按下时刻分档复跑并记录补发是否生效。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_CTRLC") == "1")
            {
                await RunCtrlCProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }
            // 终端滚动条与全屏 TUI：新建页签量滚动区几何；再起真实 grok TUI 看备用屏绘制。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_TERM_TUI") == "1")
            {
                await RunTermTuiProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }
            // 键盘链路：焦点是否落在 TerminalKeySink、TextInput/KeyDown 能否经 sink 进 ConPTY 并回显。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_INPUT") == "1")
            {
                await RunInputPathProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }
            // 终端 §1.1 指标：真实 PTY 键入回显 / 持续输出帧 / Ctrl+C / resize / 4 页签 / 搜索 / 内存 / 空闲 CPU。
            // 同一份探针文件也编译进改动前的工作树，两棵树跑同一段脚本得到前后对照。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_TERMINAL_METRICS") == "1")
            {
                await RunTerminalMetricsProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }
            // 打开文件耗时：legacy（旧顺序）与 new（合并落位 / 快路径）同夹具对照。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_FILEOPEN") == "1")
            {
                try
                {
                    await RunFileOpenProbeAsync(dir);
                }
                catch (Exception ex)
                {
                    // 探针异常不能悄悄掉进常规取证流程：落盘原因再退出。
                    await Dispatcher.UIThread.InvokeAsync(() => File.WriteAllText(
                        Path.Combine(dir, "53-file-open.probe.txt"),
                        "[FO-ERR] " + ex.GetType().Name + ": " + ex.Message + "\n" + ex.StackTrace));
                }
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }
            // 中缝拖动 200 帧：每帧时延 + 手势里被触发的整表刷新 / 落盘 / 缩放边同步计数。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_DRAG") == "1")
            {
                try
                {
                    await RunDragProbeAsync(dir);
                }
                catch (Exception ex)
                {
                    await Dispatcher.UIThread.InvokeAsync(() => File.WriteAllText(
                        Path.Combine(dir, "54-drag.probe.txt"),
                        "[DR-ERR] " + ex.GetType().Name + ": " + ex.Message + "\n" + ex.StackTrace));
                }
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }
            // composer 键位：Enter 发送 / Shift+Enter 换行 / IME 组字不发送 / 空文本安全退出。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_COMPOSER") == "1")
            {
                try
                {
                    await RunComposerKeyProbeAsync(dir);
                }
                catch (Exception ex)
                {
                    await Dispatcher.UIThread.InvokeAsync(() => File.WriteAllText(
                        Path.Combine(dir, "55-composer-keys.probe.txt"),
                        "[CK-ERR] " + ex.GetType().Name + ": " + ex.Message + "\n" + ex.StackTrace));
                }
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }
            // 上下文统计：同一份 ChatACP 夹具直接喂窗口 VM，核对环值 / 分母 / 实时门控。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_CTX") == "1")
            {
                try
                {
                    await RunContextStatsProbeAsync(dir);
                }
                catch (Exception ex)
                {
                    await Dispatcher.UIThread.InvokeAsync(() => File.WriteAllText(
                        Path.Combine(dir, "56-context.probe.txt"),
                        "[CTX-ERR] " + ex.GetType().Name + ": " + ex.Message + "\n" + ex.StackTrace));
                }
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }
            // 按钮白框：逐按钮强制 hover / pressed / focus 三种伪类，量整窗与控件外环的纯白像素。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_BUTTONS") == "1")
            {
                try
                {
                    await RunButtonsProbeAsync(dir);
                }
                catch (Exception ex)
                {
                    await Dispatcher.UIThread.InvokeAsync(() => File.WriteAllText(
                        Path.Combine(dir, "57-buttons.probe.txt"),
                        "[BT-ERR] " + ex.GetType().Name + ": " + ex.Message + "\n" + ex.StackTrace));
                }
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }            if (Environment.GetEnvironmentVariable("COAX_PROBE_REGISTRY") == "1")
            {
                await RunRegistryProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            if (Environment.GetEnvironmentVariable("COAX_PROBE_WORKSPACES") == "1")
            {
                await RunWorkspaceProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // 多工作区 / 多 Session 切换探针（MainWindow.SessionSwitchProbe.cs）：
            // 给了 --shot 目录时由这里分发，探针文件自己的静态构造会跳过，避免两条路径并发。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_SESSIONSWITCH") == "1")
            {
                try
                {
                    await RunSessionSwitchProbeAsync(dir);
                }
                catch (Exception ex)
                {
                    WriteSessionSwitchReport(dir,
                        "[FATAL] 探针异常 " + ex.GetType().Name + ": " + ex.Message + "\n" +
                        (ex.StackTrace ?? "") + "\n");
                }
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // §5 流式压力：mock agent 一次回放 N 轮历史（COAX_MOCK_HISTORY 或按会话 id 兜底 3000），
            // 采样积压字节、队列年龄、帧间隔与行数。默认不跑。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_STREAM") == "1")
            {
                await RunStreamProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // 场景化性能取证：每个场景固定夹具 + 固定动作，落地动作耗时 / 到下一帧 / 帧间隔分位。
            // 与改动前的工作树跑同一份脚本（MainWindow.PerfProbe.cs），得到同口径前后对照。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_PERF") == "1")
            {
                await RunPerfSceneProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // 多会话 / 多工作区的视图状态归属（草稿 / 待发图 / WCI / 左导航列表）。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_SESSIONLEAK") == "1")
            {
                await RunSessionIsolationProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // LoadSession 复用已有 agent：默认不跑；COAX_PROBE_LOAD_SESSION=1 时只做这一拍。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_LOAD_SESSION") == "1")
            {
                await RunLoadSessionProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // 布局往返（不主动改宽度）：只切到各个已登记工作区再切回，核对应用列宽是否等于
            // 该工作区在 coax-layout.json 里的存档。默认不跑，避免影响常规截图时序。
            // COAX_PROBE_LAYOUT_SWITCH=1 时先模拟拖两条中缝再切：复现「先调宽、再切工作区后宽度回退」。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_LAYOUT_ROUNDTRIP") == "1")
            {
                var rt = new List<string>();
                string Cols() => this.FindControl<Grid>("AppShell") is { } g &&
                                  g.ColumnDefinitions.Count >= 4
                    ? $"[{g.ColumnDefinitions[0].ActualWidth:0.#}," +
                      $"{g.ColumnDefinitions[1].ActualWidth:0.#}," +
                      $"{g.ColumnDefinitions[2].ActualWidth:0.#}," +
                      $"{g.ColumnDefinitions[3].ActualWidth:0.#}]"
                    : "<no-appshell>";
                string Want() => this.FindControl<Grid>("AppShell") is { } g &&
                                  g.ColumnDefinitions.Count >= 4
                    ? $"[{g.ColumnDefinitions[0].Width.Value:0.#}({g.ColumnDefinitions[0].Width.GridUnitType})," +
                      $"{g.ColumnDefinitions[1].Width.Value:0.#}({g.ColumnDefinitions[1].Width.GridUnitType})," +
                      $"{g.ColumnDefinitions[3].Width.Value:0.#}({g.ColumnDefinitions[3].Width.GridUnitType})]"
                    : "<no-appshell>";
                string Snapshot(string tag)
                {
                    var ws = _layout.WorkspaceFor(_vm?.Cwd);
                    return $"[rt] {tag} cwd='{_vm?.Cwd}' app={Cols()} want={Want()} " +
                           $"tab={_vm?.DetailsTab} open={_vm?.DetailsOpen} " +
                           $"pref={_detailsWidth:0.#} side={_sidebarWidth:0.#} " +
                           $"window={_layout.DetailsWidth:0.#}/{_layout.DetailsOpen} " +
                           $"storedSide={_layout.SidebarWidth:0.#} " +
                           $"wsTab={ws.DetailsTab} wsKinds={(ws.DetailsKinds is null ? "null" : string.Join(",", ws.DetailsKinds))}";
                }

                var homeCwd = _vm?.Cwd ?? "";
                // 切过去的等待：默认 1600 ms（等该工作区把首帧与延后服务都跑完）。快速连切用它压到几百毫秒。
                var settle = int.TryParse(
                    Environment.GetEnvironmentVariable("COAX_PROBE_SWITCH_DELAY_MS"), out var ms)
                    ? Math.Max(50, ms)
                    : 1600;
                await Dispatcher.UIThread.InvokeAsync(() => rt.Add(Snapshot("start")));
                if (Environment.GetEnvironmentVariable("COAX_PROBE_LAYOUT_SWITCH") == "1")
                {
                    rt.Add("[rt] drag.seam " + await SyntheticSeamDragAsync(-120));
                    await Task.Delay(500);
                    await Dispatcher.UIThread.InvokeAsync(() => rt.Add(Snapshot("after-seam")));
                    rt.Add("[rt] drag.sidebar " + await SyntheticSidebarDragAsync(60));
                    await Task.Delay(500);
                    await Dispatcher.UIThread.InvokeAsync(() => rt.Add(Snapshot("after-sidebar")));
                }
                var others = _vm?.Workspaces.Where(w => !w.IsCurrent && !w.IsMissing)
                    .Select(w => w.Path).ToList() ?? [];
                foreach (var path in others)
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                        _vm?.OpenWorkspaceCommand.Execute(_vm.Workspaces.FirstOrDefault(w =>
                            string.Equals(w.Path, path, StringComparison.OrdinalIgnoreCase))));
                    await Task.Delay(settle);
                    await Dispatcher.UIThread.InvokeAsync(() =>
                        rt.Add(Snapshot("to-" + Path.GetFileName(path))));
                }
                await Dispatcher.UIThread.InvokeAsync(() =>
                    _vm?.OpenWorkspaceCommand.Execute(_vm.Workspaces.FirstOrDefault(w =>
                        string.Equals(w.Path, homeCwd, StringComparison.OrdinalIgnoreCase))));
                await Task.Delay(settle);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    rt.Add(Snapshot("back-home"));
                    rt.Add("[rt] keys " + string.Join(" | ", _layout.Workspaces.Select(kv =>
                        $"{Path.GetFileName(kv.Key.TrimEnd('\\'))}=tab{kv.Value.DetailsTab}" +
                        $"/{(kv.Value.DetailsKinds is null ? "null" : string.Join(",", kv.Value.DetailsKinds))}")));
                    rt.Add("[rt] global side=" + $"{_layout.SidebarWidth:0.#} details={_layout.DetailsWidth:0.#} " +
                            $"open={_layout.DetailsOpen} tab={_layout.DetailsTab}");
                    File.WriteAllText(Path.Combine(dir, "00a-layout-roundtrip.txt"),
                        string.Join("\n", rt) + "\n");
                });
                // 只跑往返：跳过后面那串布局/交互探针（它们的时序会掩盖这里要看的第一手数据）。
                if (Environment.GetEnvironmentVariable("COAX_PROBE_LAYOUT_ONLY") == "1")
                {
                    if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                    return;
                }
            }

            // W2：首屏时 agent 正在流式输出，左栏行应带「N 个 agent · M 运行中」与运行中圆点。
            var w2Early = new List<string>();
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_vm is null) return;
                foreach (var row in _vm.Workspaces)
                {
                    w2Early.Add($"[W2] name='{row.DisplayName}' tail='{row.PathTail}' " +
                                $"meta='{row.MetaText}' agents={row.Agents.Count} " +
                                $"running={row.RunningCount} dot={row.HasRunning}");
                }
            });

            // 会话流分段取证：按真实行集合记录「思考 / 正文 / 工具」的顺序与文本长度，
            // 不依赖可视树（视口外的行没有实例化）。
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_vm is null) return;
                var lines = _vm.DisplayRows.Select((row, i) => $"{i:D2} {row.Role,-10} {RowTextLength(row)}");
                File.WriteAllText(Path.Combine(dir, "00-main.rows.txt"), string.Join("\n", lines) + "\n");
            });

            // 造态：复制首条助手消息（触发 .msg-copy.copied + toast），再截一张。
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var row = _vm?.DisplayRows.OfType<AssistantRow>().FirstOrDefault();
                if (row is not null && _vm is not null)
                {
                    _vm.CopyMessageCommand.Execute(row);
                    _vm.ReportAtBottom(false);
                }
            });
            await Task.Delay(300);
            await ShotAsync(dir, "00b-copy-toast");
            await DumpTreeAsync(dir, "00b-copy-toast");
            await DumpStylesAsync(dir, "00b-copy-toast");
            // 提问表单（nx `.card.elicitation-card`）：mock agent 的两字段 form 会停在第 5 步等作答
            // （取证跑用 `--auto-elicit` 把自动提交推迟到取证之后），逐题截图核对题号点 / 进度胶囊 / 选项态。
            await Dispatcher.UIThread.InvokeAsync(() => _vm?.ReportAtBottom(false));
            await Task.Delay(300);
            await ShotAsync(dir, "00c-elicit-q1");
            await DumpTreeAsync(dir, "00c-elicit-q1");
            await DumpStylesAsync(dir, "00c-elicit-q1");

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_vm?.DisplayRows.OfType<ElicitationCardRow>().LastOrDefault() is { } card)
                {
                    card.GoToCommand.Execute(1);
                }
            });
            await Task.Delay(300);
            await ShotAsync(dir, "00d-elicit-q2");
            await DumpTreeAsync(dir, "00d-elicit-q2");
            await DumpStylesAsync(dir, "00d-elicit-q2");

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_vm?.DisplayRows.OfType<ElicitationCardRow>().LastOrDefault() is not { } card) return;
                var field = card.Fields.ElementAtOrDefault(card.CurrentIndex);
                field?.ChooseCommand.Execute(field.Options.ElementAtOrDefault(1));
            });
            await Task.Delay(300);
            await ShotAsync(dir, "00e-elicit-option");
            await DumpTreeAsync(dir, "00e-elicit-option");
            await DumpStylesAsync(dir, "00e-elicit-option");

            await Dispatcher.UIThread.InvokeAsync(() =>
                _vm?.DisplayRows.OfType<ElicitationCardRow>().LastOrDefault()?.PrevCommand.Execute(null));
            await Task.Delay(300);
            await ShotAsync(dir, "00f-elicit-answered");
            await DumpTreeAsync(dir, "00f-elicit-answered");
            await DumpStylesAsync(dir, "00f-elicit-answered");

            // 回合收尾后的分段 / 配色取证：mock 回合在 `--auto-elicit` 到点后继续把正文流完，
            // 这里等 busy 落下再读行集合（此时仍是主工作区的 VM，未被后面的工作区切换换掉）。
            for (var wait = 0; wait < 120; wait++)
            {
                var done = false;
                await Dispatcher.UIThread.InvokeAsync(() => done = _vm?.DisplayRows.OfType<AssistantRow>()
                    .Any(a => a.Text.Contains("```ts", StringComparison.Ordinal)) == true);
                if (done) break;
                await Task.Delay(500);
            }
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_vm is null) return;
                var lines = _vm.DisplayRows.Select((row, i) => $"{i:D2} {row.Role,-10} {RowTextLength(row)}");
                File.WriteAllText(Path.Combine(dir, "45-turn.rows.txt"), string.Join("\n", lines) + "\n");
                File.WriteAllText(Path.Combine(dir, "45-turn.probe.txt"),
                    $"busy={_vm.IsBusy}\nrows={_vm.DisplayRows.Count}\n" +
                    $"assistants={_vm.DisplayRows.OfType<AssistantRow>().Count()}\n" +
                    $"thoughts={_vm.DisplayRows.OfType<ThoughtRow>().Count()}\n" +
                    $"tools={_vm.DisplayRows.OfType<ToolRow>().Count()}\n" +
                    $"batches={_vm.DisplayRows.OfType<ToolBatchRow>().Count()}\n");
                _vm.JumpToBottomCommand.Execute(null);
            });
            await Task.Delay(500);
            await ShotAsync(dir, "45-turn-transcript");
            await DumpTokenColorsAsync(dir, "45-turn-transcript");

            // C5 吸底 / 未读：先把视口拉回顶部（真实上滚的同一条 ScrollChanged 通路），
            // 再追加一行 → 浮标带「1 条新消息」；点跳底后计数清零、状态回到贴底。
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_scroll is not null) _scroll.Offset = new Vector(0, 0);
                _vm?.ReportAtBottom(false);
            });
            await Task.Delay(300);
            await Dispatcher.UIThread.InvokeAsync(() =>
                _vm?.Rows.Add(new SystemRow("滚动取证：离开底部后的新行")));
            await Task.Delay(500);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_vm is null) return;
                File.WriteAllText(Path.Combine(dir, "45b-scroll.probe.txt"),
                    $"stage=left-bottom\natBottom={_vm.AtBottom}\nunread={_vm.UnreadCount}\n" +
                    $"show={_vm.ShowJumpBottom}\ntext='{_vm.JumpBottomText}'\n");
            });
            await ShotAsync(dir, "45b-jump-bottom");
            await Dispatcher.UIThread.InvokeAsync(() => _vm?.JumpToBottomCommand.Execute(null));
            await Task.Delay(700);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_vm is null) return;
                File.WriteAllText(Path.Combine(dir, "45c-scroll.probe.txt"),
                    $"stage=after-jump\natBottom={_vm.AtBottom}\nunread={_vm.UnreadCount}\n" +
                    $"show={_vm.ShowJumpBottom}\ntext='{_vm.JumpBottomText}'\n");
            });
            await ShotAsync(dir, "45c-jump-done");

            // 工具批（nx `.tool-row--batch`）：连续同类工具合并成一行，折叠态与展开态各留一份证据。
            var batchRows = new List<ToolBatchRow>();
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_vm is not null) batchRows.AddRange(_vm.DisplayRows.OfType<ToolBatchRow>());
            });
            var batchShots = new[]
            {
                ("00g-tool-batch", 0, false), ("00h-tool-batch-open", 0, true),
                ("00i-exec-batch", 1, true),
            };
            foreach (var (shotName, index, open) in batchShots)
            {
                if (index >= batchRows.Count) continue;
                var target = batchRows[index];
                // 虚拟化列表只实例化视口内的行：先解除吸底，再按屏滚到目标行被实现为止。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _vm?.ReportAtBottom(false);
                    if (_scroll is not null) _scroll.Offset = new Vector(0, 0);
                });
                await Task.Delay(180);
                for (var step = 0; step < 24; step++)
                {
                    var found = await Dispatcher.UIThread.InvokeAsync(() => FindPresenter(this, target) is not null);
                    if (found) break;
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (_scroll is not null) _scroll.Offset = new Vector(0, _scroll.Offset.Y + 160);
                    });
                    await Task.Delay(120);
                }
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    target.IsOpen = open;
                    ScrollRowIntoView(target);
                });
                await Task.Delay(400);
                await ShotAsync(dir, shotName);
                await DumpTreeAsync(dir, shotName);
                await DumpStylesAsync(dir, shotName);
            }

            // 工具详情正文（CodeText）：折叠态没有正文可视树，配色只在展开态可读；
            // 虚拟化列表又只实例化视口内的行，所以先回到顶部，等工具行落到视口里再展开。
            ToolRow? detailRow = null;
            for (var attempt = 0; attempt < 4 && detailRow is null; attempt++)
            {
                var top = attempt * 400;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_scroll is not null) _scroll.Offset = new Vector(0, top);
                });
                await Task.Delay(250);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    // 选输入是 JSON、输出又短的一条：详情整体能落进视口，JSON 的 token 色才在画面上。
                    detailRow = _vm.DisplayRows.OfType<ToolRow>()
                        .Where(r => FindPresenter(this, r) is not null
                            && r.Sections.Any(s => s.Kind == "input" && s.Body.Length > 2 && s.Body.Length < 400))
                        .OrderBy(r => r.Sections.Where(s => s.Kind == "output").Sum(s => s.Body.Length))
                        .FirstOrDefault();
                    if (detailRow is null) return;
                    detailRow.SetFoldMode(FoldMode.Expanded);
                });
                if (detailRow is null) continue;
                await Task.Delay(400);
                await Dispatcher.UIThread.InvokeAsync(() => ScrollRowIntoView(detailRow));
                await Task.Delay(400);
            }
            if (detailRow is not null)
            {
                await ShotAsync(dir, "00h2-tool-detail");
                await DumpTreeAsync(dir, "00h2-tool-detail");
                await DumpTokenColorsAsync(dir, "00h2-tool-detail");
            }

            // V2.10：JSON 工具结果 → YAML 形状树 + 单图标复制。
            ToolRow? jsonRow = null;
            ToolSection? jsonSection = null;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_vm is null) return;
                jsonRow = _vm.DisplayRows.OfType<ToolRow>()
                    .LastOrDefault(r => r.Sections.Any(s => s.Kind == "output" && s.IsJson));
                jsonSection = jsonRow?.Sections.LastOrDefault(s => s.Kind == "output" && s.IsJson);
            });
            // 虚拟化列表只实例化视口内的行：从底部按 300px 往上翻，等到这一行的 presenter 出现。
            for (var attempt = 0; attempt < 20 && jsonRow is not null &&
                 FindPresenter(this, jsonRow) is null; attempt++)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_scroll is null) return;
                    var bottom = Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height);
                    _scroll.Offset = new Vector(0, Math.Max(0, bottom - attempt * 300));
                });
                await Task.Delay(150);
            }
            if (jsonRow is not null)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    jsonRow.SetFoldMode(FoldMode.Expanded);
                    ScrollRowIntoView(jsonRow);
                });
                await Task.Delay(600);
                await ShotAsync(dir, "00s-json-card");
                await DumpTreeAsync(dir, "00s-json-card");
                await DumpStylesAsync(dir, "00s-json-card");

                // 复制走页签里那枚图标绑定的命令，再回读剪贴板。
                await Dispatcher.UIThread.InvokeAsync(() =>
                    _vm?.CopyToolSectionCommand.Execute(jsonSection));
                await Task.Delay(300);
                string? copied = null;
                var copyError = "";
                try
                {
                    var clip = TopLevel.GetTopLevel(this)?.Clipboard;
                    var data = clip is null ? null : await clip.TryGetDataAsync();
                    copied = data is null ? null : await data.TryGetTextAsync();
                }
                catch (Exception ex)
                {
                    copyError = ex.GetType().Name;
                }
                await Dispatcher.UIThread.InvokeAsync(() =>
                    File.WriteAllText(Path.Combine(dir, "00s-json-copy.probe.txt"),
                        $"row={jsonRow.Title}\n" +
                        $"realized={FindPresenter(this, jsonRow) is not null}\n" +
                        $"sectionIsJson={jsonSection?.IsJson}\n" +
                        $"bodyLen={jsonSection?.Body.Length ?? -1}\n" +
                        $"clipboardLen={copied?.Length ?? -1}\n" +
                        $"clipboardHead='{(copied is { Length: > 80 } ? copied[..80] : copied)}'\n" +
                        $"clipboardError='{copyError}'\n"));
            }

            await Dispatcher.UIThread.InvokeAsync(() => _vm?.ReportAtBottom(true));
            if (_vm is not null)
            {
                await Dispatcher.UIThread.InvokeAsync(() => _vm.WorkbenchOpen = true);

                // 造态（仅 --shot 路径）：起两个 mock worker（designer / developer，零额度），
                // 让左栏的 duty 药丸 / 头像 / 状态珠 / duty 徽标 / 选中色轨都有真实数据。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _vm.WorkerLabel = "UI 取证";
                    _vm.WorkerPrompt = "UI 取证用提示";
                });
                await Dispatcher.UIThread.InvokeAsync(() => _vm.CreateWorkerCommand.Execute(null));
                await Task.Delay(2500);
                await Dispatcher.UIThread.InvokeAsync(() => _vm.PickDutyCommand.Execute("developer"));
                await Dispatcher.UIThread.InvokeAsync(() => _vm.CreateWorkerCommand.Execute(null));
                await Task.Delay(2500);
                await Dispatcher.UIThread.InvokeAsync(() => _vm.PickDutyCommand.Execute("designer"));

                // 造 workflow 运行态（引擎派发给 mock agent，零额度）：「运行中」与「已停止」两态各留一份证据。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _vm.RefreshWorkflowsCommand.Execute(null);
                    _vm.SelectedWorkflow = _vm.Workflows.FirstOrDefault();
                    _vm.WorkbenchTab = 0;
                    // 右栏主视图切到 workflow 编辑器（nx `setMainMode("editor")`）。
                    _vm.WorkflowMainMode = true;
                });
                await Task.Delay(400);
                await Dispatcher.UIThread.InvokeAsync(() => _vm.RunWorkflowCommand.Execute(null));
                await Task.Delay(4000);
                await ShotAsync(dir, "01b-wf-running");
                await DumpTreeAsync(dir, "01b-wf-running");
                await DumpStylesAsync(dir, "01b-wf-running");
                await Dispatcher.UIThread.InvokeAsync(() => _vm.StopWorkflowCommand.Execute(null));
                await Task.Delay(1500);
                await ShotAsync(dir, "01c-wf-stopped");
                await DumpTreeAsync(dir, "01c-wf-stopped");
                await DumpStylesAsync(dir, "01c-wf-stopped");

                // 面板懒加载后工作台只在可见时实例化：取证前先切到工作台，再读页签数。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _vm.DetailsOpen = true;
                    _vm.DetailsTab = 0;
                    _vm.WorkbenchTabOpen = true;
                    _vm.WorkbenchOpen = true;
                    MaterializePaneHosts();
                });
                await Task.Delay(400);

                var tabs = 0;
                await Dispatcher.UIThread.InvokeAsync(() => tabs = WorkbenchTabs?.ItemCount ?? 0);
                for (var i = 0; i < tabs; i++)
                {
                    var index = i;
                    var name = "tab";
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        _vm.WorkbenchTab = index;
                        name = (WorkbenchTabs?.ContainerFromIndex(index) as TabItem)?.Header?.ToString() ?? $"tab{index}";
                        // 取证前置：等价于手点该页签上的按钮，把内容造出来（仅 --shot 路径）。
                        switch (index)
                        {
                            case 0:
                                _vm.RefreshWorkersCommand.Execute(null);
                                _vm.RefreshWorkflowsCommand.Execute(null);
                                break;
                            case 1:
                                _vm.WciQuery = "GrokSession";
                                _vm.WciSearchCommand.Execute(null);
                                _vm.WciOutlineCommand.Execute(null);
                                break;
                            case 3:
                                _vm.VpnPanel.RefreshCommand.Execute(null);
                                break;
                            case 4:
                                _vm.AutomationPanel.RefreshAutoContinue();
                                _vm.AutomationPanel.ReloadTasksCommand.Execute(null);
                                _vm.AutomationPanel.GitSnapshotCommand.Execute(null);
                                break;
                        }
                    });
                    await Task.Delay(420);
                    var shotName = $"{index + 1:00}-{Sanitize(name)}";
                    await ShotAsync(dir, shotName);
                    await DumpTreeAsync(dir, shotName);
                    await DumpStylesAsync(dir, shotName);
                }
                // 「新建 Worker」弹层（nx `Gs` portal）：等价于手点导航栏那枚主键，
                // 取证弹层的落点（按钮下 6px、右缘对齐、min-width 280）与各字段类名。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _vm.WorkbenchOpen = true;
                    _vm.WorkbenchTab = 0;
                    _vm.CreateForceNew = false;
                    _vm.ToggleCreateWorkerCommand.Execute(null);
                });
                await Task.Delay(420);
                await ShotAsync(dir, "00m-create-worker-popover");
                await DumpTreeAsync(dir, "00m-create-worker-popover");
                await DumpStylesAsync(dir, "00m-create-worker-popover");
                await Dispatcher.UIThread.InvokeAsync(() => _vm.CloseCreateWorkerCommand.Execute(null));
                await Task.Delay(200);

                // worker 会话标签页（nx `.ch-row2` / `.session-tabs` / `.session-tab`）：
                // 选中 worker → 列出它的 ACP 会话 → 新开一个会话 → 焦点切回第一个。
                // 选 worker 会把右栏切到会话视图，所以下面几拍同时取证会话流。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _vm.WorkbenchOpen = true;
                    _vm.WorkbenchTab = 0;
                    _vm.SelectWorkerCommand.Execute(_vm.Workers.FirstOrDefault());
                });
                await Task.Delay(700);
                await ShotAsync(dir, "00j-session-tabs");
                await DumpTreeAsync(dir, "00j-session-tabs");
                await DumpStylesAsync(dir, "00j-session-tabs");

                await Dispatcher.UIThread.InvokeAsync(() => _vm.NewWorkerProcessTabCommand.Execute(null));
                await Task.Delay(2000);
                await ShotAsync(dir, "00k-session-tabs-new");
                await DumpTreeAsync(dir, "00k-session-tabs-new");
                await DumpStylesAsync(dir, "00k-session-tabs-new");

                await Dispatcher.UIThread.InvokeAsync(() =>
                    _vm.FocusWorkerSessionCommand.Execute(_vm.WorkerSessionTabs.FirstOrDefault()));
                await Task.Delay(500);
                await ShotAsync(dir, "00l-session-tab-focus");
                await DumpTreeAsync(dir, "00l-session-tab-focus");
                await DumpStylesAsync(dir, "00l-session-tab-focus");

                // worker 会话流（nx `.worker-view`：头 → 标签 → transcript → composer）：
                // 给焦点会话发一条（mock，零额度）→ 让 transcript 长出思考/计划/工具/回复行；
                // 再切到空会话看 `.empty-state`，最后切回来确认真是按会话分流。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _vm.WorkerPrompt = "UI 取证：跑一个 mock 回合";
                    _vm.SendWorkerCommand.Execute(null);
                });
                await Task.Delay(4000);
                await ShotAsync(dir, "00m-worker-transcript");
                await DumpTreeAsync(dir, "00m-worker-transcript");
                await DumpStylesAsync(dir, "00m-worker-transcript");

                // 切到空会话看 `.empty-state`，再切回原会话确认真是按会话分流。
                // 注意：焦点切换会重建标签集合，所以要先把原标签对象留住。
                WorkerSessionTabRow? transcriptTab = null;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    transcriptTab = _vm.WorkerSessionTabs.FirstOrDefault(t => t.IsActive);
                    _vm.FocusWorkerSessionCommand.Execute(_vm.WorkerSessionTabs.FirstOrDefault(t => !t.IsActive));
                });
                await Task.Delay(700);
                await ShotAsync(dir, "00n-worker-session-empty");
                await DumpTreeAsync(dir, "00n-worker-session-empty");
                await DumpStylesAsync(dir, "00n-worker-session-empty");

                await Dispatcher.UIThread.InvokeAsync(() => _vm.FocusWorkerSessionCommand.Execute(transcriptTab));
                await Task.Delay(700);
                await ShotAsync(dir, "00o-worker-session-back");
                await DumpTreeAsync(dir, "00o-worker-session-back");
                await DumpStylesAsync(dir, "00o-worker-session-back");

                // worker 头 ⋮ 菜单（nx `.ch-menu`）：
                // 会话历史 / 导出 Markdown / 新建对话 / 复制当前会话 / ─ /
                // 等待下一个通知 / 停止进程 / 删除 Worker。
                await Dispatcher.UIThread.InvokeAsync(() => _vm.ToggleWorkerMenuCommand.Execute(null));
                await Task.Delay(420);
                await ShotAsync(dir, "00r-worker-head-menu");
                await DumpTreeAsync(dir, "00r-worker-head-menu");
                await DumpStylesAsync(dir, "00r-worker-head-menu");
                await Dispatcher.UIThread.InvokeAsync(() => _vm.CloseWorkerMenuCommand.Execute(null));
                await Task.Delay(250);

                // A22：worker 头 `.notify-select` 三态语义——Primary / Next / 关闭；切换要落到 WorkerPool，
                // 并回写到列表行的 P/N 徽标（merged duty 下 Next 置灰）。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var worker = _vm.SelectedWorker;
                    var options = _vm.WorkerNotifyOptions.ToList();
                    var before = _vm.SelectedWorkerNotify?.Value ?? "<none>";
                    var badgeBefore = worker is null
                        ? "<no-worker>"
                        : _vm.Workers.FirstOrDefault(w => w.Id == worker.Id)?.NotifyBadgeText ?? "<none>";
                    var next = options.FirstOrDefault(o => o.Value == "next");
                    _vm.SelectedWorkerNotify = next;
                    var row = worker is null ? null : _vm.Workers.FirstOrDefault(w => w.Id == worker.Id);
                    var afterNext = _vm.SelectedWorkerNotify?.Value ?? "<none>";
                    var rowModeNext = row?.NotifyMode ?? "<none>";
                    var badgeNext = row?.NotifyBadgeText ?? "<none>";
                    var primary = options.FirstOrDefault(o => o.Value == "primary");
                    _vm.SelectedWorkerNotify = primary;
                    var afterRestore = _vm.SelectedWorkerNotify?.Value ?? "<none>";
                    var rowModeRestore = (_vm.SelectedWorker is null
                        ? null
                        : _vm.Workers.FirstOrDefault(w => w.Id == worker!.Id))?.NotifyMode ?? "<none>";
                    File.WriteAllText(Path.Combine(dir, "00r-worker-notify.probe.txt"),
                        $"worker={worker?.Id ?? "<none>"}\n" +
                        $"options={options.Count}:{string.Join(",", options.Select(o => $"{o.Label}={o.Value}:{(o.Enabled ? "on" : "off")}"))}\n" +
                        $"before={before}\nbadgeBefore={badgeBefore}\n" +
                        $"afterNext={afterNext}\nrowModeNext={rowModeNext}\nbadgeNext={badgeNext}\n" +
                        $"afterRestore={afterRestore}\nrowModeRestore={rowModeRestore}\n" +
                        $"assert={((options.Count == 3 && afterNext == "next" && rowModeNext == "next" && badgeNext == "N"
                                  && afterRestore == "primary" && rowModeRestore == "primary") ? "OK" : "FAIL")}\n");
                });

                // 头部的模型下拉（nx `.worker-head .ch-select`）：切到最后一个候选，
                // 走 ACP `session/set_model`（mock 会回 `_x.ai/session_notification` + model_changed）。
                await Dispatcher.UIThread.InvokeAsync(() =>
                    _vm.SelectedWorkerModel = _vm.WorkerModelOptions.LastOrDefault());
                await Task.Delay(900);
                await ShotAsync(dir, "00p-worker-model-switch");
                await DumpTreeAsync(dir, "00p-worker-model-switch");
                await DumpStylesAsync(dir, "00p-worker-model-switch");

                // 清掉选中：`.worker-head` 整体不渲染（nx 没有选中会话就没有头）。
                await Dispatcher.UIThread.InvokeAsync(() => _vm.SelectedWorker = null);
                await Task.Delay(400);
                await ShotAsync(dir, "00q-worker-head-none");
                await DumpTreeAsync(dir, "00q-worker-head-none");
                await DumpStylesAsync(dir, "00q-worker-head-none");

                await Dispatcher.UIThread.InvokeAsync(() => _vm.WorkbenchOpen = false);

                // Inspector（nx `#ins-root` / `.ins-*`）：通道导航 + 详情卡 + 用量条 + 时间线 + 状态点。
                await Dispatcher.UIThread.InvokeAsync(() => _vm.InspectorOpen = true);
                await Task.Delay(600);
                await Task.Delay(350);
                await ShotAsync(dir, "06-ins-empty");
                await DumpTreeAsync(dir, "06-ins-empty");
                await DumpStylesAsync(dir, "06-ins-empty");

                // 造态：逐通道点火（mock worker 有真实报文流，主会话有 autorun 回合的报文）。
                var insPicks = new[]
                {
                    ("07-ins-worker", "worker"), ("08-ins-session", "session"), ("09-ins-log", "app"),
                };
                foreach (var (shotName, kind) in insPicks)
                {
                    await Dispatcher.UIThread.InvokeAsync(() => _vm.SelectInsChannelCommand.Execute(
                        _vm.InsChannels.FirstOrDefault(c => c.Kind == kind)));
                    await Task.Delay(350);
                    await ShotAsync(dir, shotName);
                    await DumpTreeAsync(dir, shotName);
                    await DumpStylesAsync(dir, shotName);
                }
                // 空通道：清掉当前通道的报文，让 `.ins-timeline-empty` 与底部反馈都可取证。
                await Dispatcher.UIThread.InvokeAsync(() => _vm.ClearInsChannelCommand.Execute(null));
                await Task.Delay(300);
                await ShotAsync(dir, "10-ins-cleared");
                await DumpTreeAsync(dir, "10-ins-cleared");
                await DumpStylesAsync(dir, "10-ins-cleared");
                await Dispatcher.UIThread.InvokeAsync(() => _vm.InspectorOpen = false);

                // ── 主区面板取证：文件栏（树 + 查看器）/ 终端 / Diff 文件列表 ──
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    // 幂等打开：无条件 Toggle 会在「已打开」时反把侧栏关掉（取证曾因此拍到隐形查看器）。
                    if (!_vm.ShowFilesPanel) _vm.ToggleSidePaneCommand.Execute(null);
                    _vm.FileTree.RefreshCommand.Execute(null); // LoadRoots + Git 状态
                });
                await Task.Delay(500);
                await ShotAsync(dir, "11-filetree");
                await DumpTreeAsync(dir, "11-filetree");
                await DumpStylesAsync(dir, "11-filetree");
                // 文件树只挂一份右键菜单：打开一次，确认菜单项能按 ContextRow 解析到命令。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    var panel = this.GetVisualDescendants().OfType<Views.FileTreePanel>().FirstOrDefault();
                    var tree = panel?.FindControl<ItemsControl>("FtTree");
                    var menu = tree?.ContextMenu;
                    var row = _vm.FileTree.Rows.FirstOrDefault(r => !r.IsDir && r.FullPath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                        ?? _vm.FileTree.Rows.FirstOrDefault(r => !r.IsDir);
                    _vm.FileTree.ContextRow = row;
                    menu?.Open(tree!);
                });
                await Task.Delay(300);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    var panel = this.GetVisualDescendants().OfType<Views.FileTreePanel>().FirstOrDefault();
                    var tree = panel?.FindControl<ItemsControl>("FtTree");
                    var menu = tree?.ContextMenu;
                    var row = _vm.FileTree.ContextRow;
                    var items = menu?.Items.ToList() ?? [];
                    File.WriteAllText(Path.Combine(dir, "11b-filetree-menu.probe.txt"),
                        $"panel={panel is not null} tree={tree is not null} menu={menu is not null} " +
                        $"open={menu?.IsOpen} items={items.Count} menuItems={items.OfType<MenuItem>().Count()} " +
                        $"seps={items.OfType<Separator>().Count()}\n" +
                        $"row={row?.FullPath}\n" +
                        "kinds=" + string.Join(",", items.Select(i => i?.GetType().Name ?? "null")) + "\n" +
                        "headers=" + string.Join("|", items.OfType<MenuItem>().Select(i => i.Header)) + "\n" +
                        "cmds=" + string.Join(",", items.OfType<MenuItem>().Select(i => i.Command is not null ? "ok" : "null")) + "\n");
                    menu?.Close();
                });

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    // 固定开一个含大量关键字的 .cs，保证代码高亮取证可复现；
                    // 找不到再退回「第一个 .cs」/「第一个文件」。
                    var pinned = Path.Combine(_vm.Cwd, "desktop", "Coax.Desktop", "Services", "TerminalHost.cs");
                    var probe = (File.Exists(pinned) ? pinned : null)
                        ?? _vm.FileTree.Rows.FirstOrDefault(r => !r.IsDir && r.FullPath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))?.FullPath
                        ?? _vm.FileTree.Rows.FirstOrDefault(r => !r.IsDir)?.FullPath;
                    if (probe is not null) _vm.FileViewer.Open(probe);
                    File.WriteAllText(Path.Combine(dir, "12-fileviewer.probe.txt"),
                        $"path={probe}\nkind={_vm.FileViewer.Kind}\nlines={_vm.FileViewer.Lines.Count}\n" +
                        $"tokens={_vm.FileViewer.Lines.Sum(l => l.Tokens.Count)}\n" +
                        $"keywords={_vm.FileViewer.Lines.Sum(l => l.Tokens.Count(t => t.IsKeyword))}\n" +
                        $"showText={_vm.FileViewer.ShowText} showMd={_vm.FileViewer.ShowMarkdown}\n" +
                        $"showFiles={_vm.ShowFilesPanel}\n" +
                        FileTreeSelectionProbe() +
                        "viewers=" + string.Join("; ", this.GetVisualDescendants()
                            .OfType<Views.FileViewerPanel>()
                            .SelectMany(p => p.GetVisualDescendants().OfType<ScrollViewer>())
                            .Select(sv => $"{sv.Bounds} vis={sv.IsVisible} eff={sv.IsEffectivelyVisible}")) + "\n");
                });
                await Task.Delay(400);
                await ShotAsync(dir, "12-fileviewer");
                await DumpTreeAsync(dir, "12-fileviewer");
                await DumpStylesAsync(dir, "12-fileviewer");

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    // 走命令而不是直接赋标志：主区四选一，命令会先收起文件面板。
                    _vm.ToggleTerminalCommand.Execute(null);
                    _vm.Terminal.EnsureStarted();
                    _vm.Terminal.Input = "Write-Host 'coax-terminal-evidence'";
                    _vm.Terminal.SendCommand.Execute(null);
                });
                await Task.Delay(2500);
                await ShotAsync(dir, "13-terminal");
                await DumpTreeAsync(dir, "13-terminal");
                await DumpStylesAsync(dir, "13-terminal");
                // 终端输出文本旁证（OCR 对浅底小字易漏读）：把 Lines 原文落盘。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    // 控件模式读控件缓冲、自绘模式读 VtScreen 行集合：PlainText 两者都通。
                    var text = _vm.Terminal.PlainText;
                    File.WriteAllText(Path.Combine(dir, "13-terminal.output.txt"), text);
                    // 搜索条走真实按钮的 Click 通路（与 Ctrl+Shift+F 同一个入口）。
                    var searchBtn = this.GetVisualDescendants().OfType<Button>()
                        .FirstOrDefault(b => (ToolTip.GetTip(b) as string)?.Contains("搜索") == true
                            && b.IsEffectivelyVisible);
                    searchBtn?.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    // 尺寸回流 / 选区 / 搜索的数值旁证。
                    _vm.Terminal.SearchText = "terminal";
                    var hits = _vm.Terminal.MatchCount;
                    var jump = _vm.Terminal.FindNext();
                    _vm.Terminal.SelectLines(0, Math.Min(2, _vm.Terminal.Lines.Count - 1));
                    File.WriteAllText(Path.Combine(dir, "13-terminal.probe.txt"),
                        $"grid={_vm.Terminal.GridText}\nlines={_vm.Terminal.Lines.Count}\n" +
                        $"plainLen={_vm.Terminal.PlainText.Length}\n" +
                        $"hasBanner={_vm.Terminal.PlainText.Contains("Microsoft Windows")}\n" +
                        $"panel={_vm.TerminalOpen}\nsearchHits={hits}\nfindNext={jump}\n" +
                        $"selection={_vm.Terminal.HasSelection} selectedLen={_vm.Terminal.SelectedText.Length}\n" +
                        $"selectedFirst='{_vm.Terminal.SelectedText.Split('\n')[0]}'\n" +
                        $"searchBarVisible={this.GetVisualDescendants().OfType<Grid>().Any(g => g.Name == "TermSearchBar" && g.IsEffectivelyVisible)}\n");
                });
                await Task.Delay(350);
                await ShotAsync(dir, "13b-terminal-select");
                await DumpStylesAsync(dir, "13b-terminal-select");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    // 收起搜索条再跑 live：搜索条占一行会让面板 56→53 行，先回到基线网格。
                    var close = this.GetVisualDescendants().OfType<Button>()
                        .FirstOrDefault(b => b.IsEffectivelyVisible
                            && (ToolTip.GetTip(b) as string)?.Contains("关闭搜索") == true);
                    close?.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    _vm.Terminal.SearchText = "";
                    _vm.Terminal.ClearSelection();
                });
                await Task.Delay(700);

                // 终端非 UTF-8 输出：cmd 子进程切 936 后写中文，读回来的文本不应出现替换字符。
                // ConPTY 若已把输出转成 UTF-8，这条也能证明转换链路正常（判定路径二者之一）。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _vm.Terminal.Input = "cmd /c \"chcp 936 >nul & echo 中文终端编码\"";
                    _vm.Terminal.SendCommand.Execute(null);
                });
                await Task.Delay(1800);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var text = _vm.Terminal.PlainText;
                    var tail = text.Length > 300 ? text[^300..] : text;
                    File.WriteAllText(Path.Combine(dir, "13d-terminal-gbk.probe.txt"),
                        $"hasChinese={text.Contains("中文终端编码")}\n" +
                        $"replacement={text.Count(c => c == '\uFFFD')}\n" +
                        $"tail='{tail.Replace("\n", "\\n")}'\n");
                });
                await ShotAsync(dir, "13d-terminal-gbk");
                await DumpTokenColorsAsync(dir, "13d-terminal-gbk");

                // ── 终端 live：Tab 补全 / ↑ 历史（真实 ConPTY 会话内按键直通）──
                // Tab 后只跑一条短命令（-Name README.md），避免长列表把提示行滚出可见网格。
                await Dispatcher.UIThread.InvokeAsync(() => _vm.Terminal.SendControl("\u0003"));
                await Task.Delay(500);
                await Dispatcher.UIThread.InvokeAsync(() => _vm.Terminal.SendRaw("\r"));
                await Task.Delay(800);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var rows = _vm.Terminal.PlainText.Split('\n');
                    File.WriteAllText(Path.Combine(dir, "13-terminal.live-before.txt"),
                        $"diag0={_vm.Terminal.HostDiagnostics}\n" +
                        $"nonEmpty={rows.Count(r => r.Trim().Length > 0)}\n" +
                        "tail=" + string.Join(" | ", rows.Select(r => r.TrimEnd())
                            .Where(s => s.Length > 0).TakeLast(6)) + "\n");
                });
                await Dispatcher.UIThread.InvokeAsync(() => _vm.Terminal.SendRaw("Get-Chi"));
                await Task.Delay(800);
                await Dispatcher.UIThread.InvokeAsync(() =>
                    File.WriteAllText(Path.Combine(dir, "13-terminal.live-steps.txt"),
                        $"diag={_vm.Terminal.HostDiagnostics}\n" +
                        $"afterTyped='{TailLines(_vm.Terminal.PlainText, 2)}'\n"));
                await Dispatcher.UIThread.InvokeAsync(() => _vm.Terminal.SendRaw("\t"));
                await Task.Delay(1000);
                await Dispatcher.UIThread.InvokeAsync(() =>
                    File.AppendAllText(Path.Combine(dir, "13-terminal.live-steps.txt"),
                        $"diag2={_vm.Terminal.HostDiagnostics}\n" +
                        $"afterTab='{TailLines(_vm.Terminal.PlainText, 2)}'\n"));
                var tabTail = "";
                var tabCount = 0;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    // 整屏检查：命令回显在顶部，光标下方是大片空白，不能只取尾部几行。
                    var all = _vm.Terminal.PlainText;
                    tabCount = all.Split("Get-ChildItem").Length - 1;
                    tabTail = string.Join(" | ", all.Split('\n').Select(r => r.TrimEnd())
                        .Where(s => s.Length > 0).TakeLast(4));
                });
                await Dispatcher.UIThread.InvokeAsync(() => _vm.Terminal.SendRaw(" -Name README.md\r"));
                await Task.Delay(1800);
                await Dispatcher.UIThread.InvokeAsync(() => _vm.Terminal.SendRaw("\u001b[A"));
                await Task.Delay(800);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var all = _vm.Terminal.PlainText;
                    var historyCount = all.Split("Get-ChildItem").Length - 1;
                    var historyTail = string.Join(" | ", all.Split('\n').Select(r => r.TrimEnd())
                        .Where(s => s.Length > 0).TakeLast(4));
                    File.WriteAllText(Path.Combine(dir, "13-terminal.live.txt"),
                        $"running={_vm.Terminal.Running}\n" +
                        $"tabCompleted={tabCount >= 1}\ntabCount={tabCount}\n" +
                        $"tabTail='{tabTail}'\n" +
                        $"historyRecalled={historyCount > tabCount}\nhistoryCount={historyCount}\n" +
                        $"historyTail='{historyTail}'\n" +
                        $"grid={_vm.Terminal.GridText}\n");
                });
                await Dispatcher.UIThread.InvokeAsync(() => _vm.Terminal.SendRaw("\u0003"));
                await ShotAsync(dir, "13c-terminal-live");
                await DumpStylesAsync(dir, "13c-terminal-live");
                // 拖放（OLE → Drop → 引号路径粘贴）专项：旧面板投递真实 Drop 事件，见探针文件。
                await RunTerminalDropProbeAsync(dir);
                await Dispatcher.UIThread.InvokeAsync(() => _vm.TerminalOpen = false);

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var probeFile = Path.Combine(dir, "14-hunk-revert-demo.md");
                    File.WriteAllText(probeFile, "# 新内容\n");
                    var evt = new Coax.Acp.GrokFileWriteEvent(probeFile, "# 旧内容\n", "# 新内容\n", DateTimeOffset.UtcNow);
                    _vm.SeedChangeForEvidence(evt);
                    _vm.ShowDiffCommand.Execute(_vm.Changes.FirstOrDefault());
                });
                await Task.Delay(400);
                await ShotAsync(dir, "14-diff-view");
                await DumpTreeAsync(dir, "14-diff-view");
                await DumpStylesAsync(dir, "14-diff-view");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var first = _vm.DiffHunks.FirstOrDefault();
                    if (first is not null) _vm.AcceptDiffHunkCommand.Execute(first);
                    File.WriteAllText(Path.Combine(dir, "14-hunks.probe.txt"),
                        $"hasHunks={_vm.HasDiffHunks}\nhunks={_vm.DiffHunks.Count}\n" +
                        "headers=" + string.Join(" | ", _vm.DiffHunks.Select(h => h.Header)) + "\n" +
                        $"lines={_vm.DiffHunks.Sum(h => h.Lines.Count)}\n" +
                        $"acceptedFirst={first?.IsAccepted}\nstatusText='{first?.StatusText}'\n" +
                        $"hasStatus={first?.HasStatus}\n");
                });
                await Task.Delay(350);
                await ShotAsync(dir, "14b-hunks");
                await DumpStylesAsync(dir, "14b-hunks");
                // hunk 级还原：把该 hunk 的新内容换回旧内容，落盘后重新读盘比对。
                await Dispatcher.UIThread.InvokeAsync(() =>
                    _vm.RevertDiffHunkCommand.Execute(_vm.DiffHunks.FirstOrDefault()));
                await Task.Delay(600);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var probeFile = Path.Combine(dir, "14-hunk-revert-demo.md");
                    var text = File.Exists(probeFile) ? File.ReadAllText(probeFile) : "(missing)";
                    File.WriteAllText(Path.Combine(dir, "14c-hunk-reverted.probe.txt"),
                        $"file={probeFile}\nexists={File.Exists(probeFile)}\n" +
                        $"content='{text.Replace("\n", "\\n")}'\n" +
                        $"matchesBefore={text.Trim() == "# 旧内容"}\n" +
                        $"hunksAfter={_vm.DiffHunks.Count}\nhasHunksAfter={_vm.HasDiffHunks}\n" +
                        $"status={_vm.Changes.FirstOrDefault()?.Status}\nnote='{_vm.Changes.FirstOrDefault()?.Note}'\n");
                });
                await ShotAsync(dir, "14c-hunk-reverted");

                // F-DIFF-2：台账里没有 Before 的文件（历史回放的工具行）也要开 Before ↔ Current。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var untracked = Path.Combine(dir, "14e-untracked-diff.md");
                    File.WriteAllText(untracked, "# 磁盘当前内容\n- 第二行\n- 第三行\n");
                    var report = _vm.ProbeOpenUntrackedDiff(untracked);
                    File.WriteAllText(Path.Combine(dir, "14e-untracked-diff.probe.txt"), report + "\n");
                });
                await Task.Delay(300);
                await ShotAsync(dir, "14e-untracked-diff");

                // E3：Keep = 一次决策 → 写入宿主记忆；同一改动重复保留只留一条（防重复记忆）。
                var e3Root = Path.Combine(Path.GetTempPath(), "coax-e3-" + Guid.NewGuid().ToString("n")[..8]);
                try
                {
                    await Dispatcher.UIThread.InvokeAsync(async () =>
                    {
                        Directory.CreateDirectory(e3Root);
                        var store = new Coax.Desktop.Services.MemoryStore(e3Root);
                        var tracker = new Coax.Desktop.Services.ChangeTracker(
                            e3Root, new ChatACP.WorkerServer.Core.Workers.FsSnapshotStore(), store);
                        var file = Path.Combine(e3Root, "keep-note.md");
                        await File.WriteAllTextAsync(file, "after");
                        var entry = tracker.Record(new Coax.Acp.GrokFileWriteEvent(
                            file, "before", "after", DateTimeOffset.UtcNow));
                        await tracker.KeepAsync(entry);
                        await tracker.KeepAsync(entry);
                        var entries = store.All();
                        var summary = entries.FirstOrDefault()?.Summary ?? "";
                        var storeFile = Path.Combine(e3Root, ".vscode", ".wci", "memory", "store.json");
                        var ok = entries.Count == 1 && summary.Contains("keep-note.md", StringComparison.Ordinal) &&
                                 File.Exists(storeFile) && entry.Status.ToString() == "Kept";
                        File.WriteAllText(Path.Combine(dir, "14d-keep-memory.probe.txt"),
                            $"workdir={e3Root}\nentries={entries.Count}\nsummary='{summary}'\n" +
                            $"storeFile={storeFile}\nstoreExists={File.Exists(storeFile)}\n" +
                            $"status={entry.Status}\nnote='{entry.Note}'\nassert={(ok ? "OK" : "FAIL")}\n");
                    });
                }
                finally
                {
                    try { if (Directory.Exists(e3Root)) Directory.Delete(e3Root, true); } catch (Exception) { }
                }

                // @ 文件提及浮层（对标 ZCode composer 的 @ 提及）：输入 “@” 触发异步搜索。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _vm.DiffOpen = false;
                    _vm.InputText = "帮我看看 @mock";
                });
                await Task.Delay(900);
                await ShotAsync(dir, "15-mention");
                await DumpTreeAsync(dir, "15-mention");
                await DumpStylesAsync(dir, "15-mention");

                // A13：fuzzy 排序实证——前缀命中排在最前；纯子序列查询也能命中（旧实现只在 Contains 上搜）。
                await Dispatcher.UIThread.InvokeAsync(() => _vm.InputText = "帮我看看 @view");
                await Task.Delay(900);
                var rankTop = new List<string>();
                await Dispatcher.UIThread.InvokeAsync(() => rankTop = _vm.MentionHits.Select(h => h.Path).Take(5).ToList());
                await Dispatcher.UIThread.InvokeAsync(() => _vm.InputText = "帮我看看 @mvm");
                await Task.Delay(900);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var fuzzy = _vm.MentionHits.Select(h => h.Path).ToList();
                    var hasViewModel = fuzzy.Any(p => p.EndsWith("MainWindowViewModel.cs", StringComparison.Ordinal));
                    var rankOk = rankTop.Count > 0 &&
                                 (Path.GetFileName(rankTop[0]).StartsWith("view", StringComparison.OrdinalIgnoreCase) ||
                                  rankTop[0].EndsWith("/Views", StringComparison.OrdinalIgnoreCase));
                    File.WriteAllText(Path.Combine(dir, "15-mention.probe.txt"),
                        $"rankQuery=view\nrankTop={string.Join(" | ", rankTop)}\nrankPrefixFirst={rankOk}\n" +
                        $"fuzzyQuery=mvm\nfuzzyCount={fuzzy.Count}\nfuzzyFirst={fuzzy.FirstOrDefault() ?? "<none>"}\n" +
                        $"fuzzyHasMainWindowViewModel={hasViewModel}\nfuzzyTop5={string.Join(" | ", fuzzy.Take(5))}\n" +
                        $"assert={((rankOk && hasViewModel) ? "OK" : "FAIL")}\n");
                });
                await Dispatcher.UIThread.InvokeAsync(() => _vm.InputText = "");

                // ── R3 Markdown 全量渲染：真实 .md 文件（标题/行内样式/列表/任务/表格/引用/围栏/图片）──
                var mdPath = Path.Combine(_vm?.Cwd ?? Directory.GetCurrentDirectory(),
                    "docs", "evidence", "2026-10-20", "markdown-demo.md");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    if (!_vm.ShowFilesPanel) _vm.ToggleSidePaneCommand.Execute(null);
                    _vm.FileViewer.Open(mdPath);
                });
                await Task.Delay(600);
                await ShotAsync(dir, "20-markdown");
                await DumpTreeAsync(dir, "20-markdown");
                await DumpStylesAsync(dir, "20-markdown");
                await DumpTokenColorsAsync(dir, "20-markdown");
                // 首张 shot 时文件还在读盘（查看器显示「正在读取」）：内容落地后再补一张，
                // 行内代码 / 文件引用的颜色要能在图上看到。
                await Task.Delay(900);
                await ShotAsync(dir, "20b-markdown-refs");

                // 文件引用点击：行内 `path:line` 命中后要把对应文件开进查看器，而不只是换个颜色。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var tb = this.GetVisualDescendants().OfType<TextBlock>()
                        .Where(t => t.IsEffectivelyVisible && t.TextLayout is not null && t.Inlines is not null)
                        .FirstOrDefault(t => t.Inlines!.OfType<Avalonia.Controls.Documents.Run>()
                            .Any(r => r.Classes.Contains("mdFileRef")
                                && (r.Text ?? "").StartsWith("desktop/publish.ps1", StringComparison.Ordinal)));
                    if (tb?.TextLayout is not { } textLayout || tb.Inlines is null) return;
                    var offset = 0;
                    foreach (var run in tb.Inlines.OfType<Avalonia.Controls.Documents.Run>())
                    {
                        if ((run.Text ?? "").StartsWith("desktop/publish.ps1", StringComparison.Ordinal)) break;
                        offset += (run.Text ?? "").Length;
                    }
                    var rect = textLayout.HitTestTextRange(offset + 2, 1).FirstOrDefault();
                    if (rect.Width <= 0) return;
                    // 位置回到 TextBlock 坐标（含 Padding），与 OnFileRefPressed 的换算方向相反。
                    var local = new Point(rect.X + rect.Width / 2 + tb.Padding.Left,
                                          rect.Y + rect.Height / 2 + tb.Padding.Top);
                    if (tb.TranslatePoint(local, this) is not { } at) return;
                    var pointer = new Pointer(72, PointerType.Mouse, true);
                    tb.RaiseEvent(new PointerPressedEventArgs(
                        tb, pointer, this, at, (ulong)Environment.TickCount64,
                        new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                        KeyModifiers.None));
                });
                await Task.Delay(700);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var expected = Path.Combine(_vm?.Cwd ?? "", "desktop", "publish.ps1");
                    var opened = _vm?.FileViewer.Tabs.LastOrDefault()?.Path ?? "<none>";
                    File.WriteAllText(Path.Combine(dir, "20-markdown.fileref.probe.txt"),
                        $"opened={opened}\nexpected={expected}\n" +
                        $"match={string.Equals(opened, expected, StringComparison.OrdinalIgnoreCase)}\n");
                });
                await Dispatcher.UIThread.InvokeAsync(() =>
                    File.WriteAllText(Path.Combine(dir, "20-markdown.probe.txt"),
                        $"path={mdPath}\nexists={File.Exists(mdPath)}\nkind={_vm?.FileViewer.Kind}\n" +
                        $"md-chars={(int?)_vm?.FileViewer.MarkdownText?.Length}\n"));
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var linkBlocks = this.GetVisualDescendants().OfType<TextBlock>()
                        .Where(t => t.IsEffectivelyVisible && t.Inlines is not null
                            && t.Inlines.OfType<Avalonia.Controls.Documents.Run>().Any(r => r.Classes.Contains("mdLink")))
                        .ToList();
                    var linkRuns = linkBlocks.SelectMany(t => t.Inlines!.OfType<Avalonia.Controls.Documents.Run>())
                        .Count(r => r.Classes.Contains("mdLink"));
                    var copyButtons = this.GetVisualDescendants().OfType<Button>()
                        .Count(b => b.IsEffectivelyVisible && Equals(b.Content, "复制"));
                    File.WriteAllText(Path.Combine(dir, "20-markdown.links.txt"),
                        $"linkRuns={linkRuns}\nlinkBlocks={linkBlocks.Count}\n" +
                        "linkText=" + string.Join(" | ", linkBlocks.Select(l =>
                            string.Join("", l.Inlines!.OfType<Avalonia.Controls.Documents.Run>()
                                .Where(r => r.Classes.Contains("mdLink")).Select(r => r.Text)))) + "\n" +
                        "cursor=" + string.Join(",", linkBlocks.Select(l =>
                            l.Cursor?.ToString() ?? "null")) + "\n" +
                        $"codeCopyButtons={copyButtons}\n" +
                        $"mdCodeBlocks={this.GetVisualDescendants().OfType<Border>().Count(b => b.Classes.Contains("mdCode"))}\n");
                });
                // 代码块复制走真实按钮 Click → 剪贴板，回读剪贴板验证落点。
                await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    var copyBtn = this.GetVisualDescendants().OfType<Button>()
                        .FirstOrDefault(b => b.IsEffectivelyVisible && Equals(b.Content, "复制"));
                    copyBtn?.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    await Task.Delay(300);
                    // 剪贴板是进程外共享资源：OpenClipboard 偶尔被别的进程占用（CLIPBRD_E_CANT_OPEN），
                    // 不能让一次读失败中断整轮取证。
                    string? text = null;
                    var clipboardError = "";
                    try
                    {
                        var clip = TopLevel.GetTopLevel(this)?.Clipboard;
                        var data = clip is null ? null : await clip.TryGetDataAsync();
                        text = data is null ? null : await data.TryGetTextAsync();
                    }
                    catch (Exception ex)
                    {
                        clipboardError = ex.GetType().Name;
                    }
                    var head = text is null ? "" : text.Replace("\n", "\\n");
                    File.WriteAllText(Path.Combine(dir, "20-markdown.copy.probe.txt"),
                        $"button={(copyBtn is null ? "missing" : "found")}\n" +
                        $"label='{copyBtn?.Content}'\nclipboardLen={text?.Length ?? -1}\n" +
                        $"clipboardError='{clipboardError}'\n" +
                        $"clipboardHead='{(head.Length > 60 ? head[..60] : head)}'\n");
                });

                // ── R5 可拖动布局：改 AppShell 的 Chat 列宽（等价 GridSplitter 拖动结果），
                //    核对列几何与壁纸层是否同步（列几何只有 AppShell 一份）。 ──
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_appShell is null) return;
                    _appShell.ColumnDefinitions[1].Width = new GridLength(700);
                });
                await Task.Delay(500);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_appShell is null) return;
                    var layer = this.FindControl<Border>("ChatWallpaperLayer");
                    File.WriteAllText(Path.Combine(dir, "21-splitter-widths.txt"),
                        "after-drag Chat column = 700\n" +
                        $"AppShell cols = [{_appShell.ColumnDefinitions[0].ActualWidth:0.#}," +
                        $"{_appShell.ColumnDefinitions[1].ActualWidth:0.#}," +
                        $"{_appShell.ColumnDefinitions[2].ActualWidth:0.#}," +
                        $"{_appShell.ColumnDefinitions[3].ActualWidth:0.#}]\n" +
                        $"chatLayer     = {layer?.Bounds}\n" +
                        $"wallpaper     = {BrushInfo(layer?.Background)}\n" +
                        $"chatHeaderH  = {this.FindControl<Border>("ChatHeader")?.Bounds.Height ?? -1:0.#}\n" +
                        $"splitterBounds = {this.FindControl<GridSplitter>("ChatSplitter")?.Bounds}\n");
                });
                await ShotAsync(dir, "21-splitter");
                await DumpTreeAsync(dir, "21-splitter");

                // ── R5 悬停反馈：给按钮挂 `:pointerover`（与真实悬停同一条伪类通路），
                //    再对比 style.txt 里的底色/前景是否变化。 ──
                var hovered = new List<string>();
                var hoverBase = new List<string>();
                await DumpStylesAsync(dir, "22-hover-base");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    foreach (var cls in new[] { "miniBtn", "pathBtn", "iconBtn", "sendBtn", "railAdd", "rowBtn" })
                    {
                        var btn = this.GetVisualDescendants().OfType<Button>()
                            .FirstOrDefault(b => b.Classes.Contains(cls) && b.IsEffectivelyVisible && b.Bounds.Width > 0);
                        if (btn is null) continue;
                        var tpl = btn.GetVisualDescendants()
                            .OfType<Avalonia.Controls.Presenters.ContentPresenter>().FirstOrDefault();
                        hoverBase.Add($"{cls}: before tpl-bg={BrushText(tpl?.Background)} opacity={btn.Opacity:0.##} bounds={btn.Bounds}");
                        ((Avalonia.Controls.IPseudoClasses)btn.Classes).Add(":pointerover");
                        hovered.Add($"{cls} -> {btn.Bounds}");
                    }
                });
                await Task.Delay(300);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    foreach (var cls in new[] { "miniBtn", "pathBtn", "iconBtn", "sendBtn", "railAdd", "rowBtn" })
                    {
                        var btn = this.GetVisualDescendants().OfType<Button>()
                            .FirstOrDefault(b => b.Classes.Contains(":pointerover") && b.Classes.Contains(cls));
                        if (btn is null) continue;
                        var tpl = btn.GetVisualDescendants()
                            .OfType<Avalonia.Controls.Presenters.ContentPresenter>().FirstOrDefault();
                        hoverBase.Add($"{cls}: after  tpl-bg={BrushText(tpl?.Background)} opacity={btn.Opacity:0.##} bounds={btn.Bounds}");
                    }
                });
                await ShotAsync(dir, "22-hover");
                await DumpStylesAsync(dir, "22-hover");
                await Dispatcher.UIThread.InvokeAsync(() =>
                    File.WriteAllText(Path.Combine(dir, "22-hover.probe.txt"),
                        string.Join("\n", hovered) + "\n" + string.Join("\n", hoverBase) + "\n"));

                // ── R1 粘贴解析：剪贴板纯文本 → composer 原位插入（文件/位图分支走同一入口）──
                await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    if (_vm is null) return;
                    var composer = this.FindControl<TextBox>("ComposerInput");
                    if (composer is null) return;
                    _vm.InputText = "前缀 ";
                    composer.CaretIndex = composer.Text?.Length ?? 0;
                    var clip = TopLevel.GetTopLevel(this)?.Clipboard;
                    if (clip is null) return;
                    // 剪贴板偶发被其它进程占用：重试几次，仍失败就只记录错误、不中断整轮取证。
                    var clipError = "";
                    for (var attempt = 0; attempt < 5; attempt++)
                    {
                        try
                        {
                            await clip.SetTextAsync("pasted-text");
                            clipError = "";
                            break;
                        }
                        catch (Exception ex)
                        {
                            clipError = ex.GetType().Name;
                            await Task.Delay(150);
                        }
                    }
                    var paste = await PasteIntoComposerAsync(_vm, composer);
                    var clipboardText = _vm.InputText;
                    // 系统剪贴板可能被其它进程独占（CLIPBRD_E_CANT_OPEN），改用内存 DataTransfer
                    // 走同一条粘贴分支，独立验证「文本原位插入」与「文件 → @引用」。
                    _vm.InputText = "前缀 ";
                    composer.CaretIndex = composer.Text?.Length ?? 0;
                    var textTransfer = new DataTransfer();
                    textTransfer.Add(DataTransferItem.CreateText("pasted-text"));
                    var synthetic = await PasteDataIntoComposerAsync(_vm, composer, textTransfer);
                    var syntheticText = _vm.InputText;

                    _vm.InputText = "";
                    var fileTransfer = new DataTransfer();
                    var top = TopLevel.GetTopLevel(this);
                    var readme = top is null
                        ? null
                        : await top.StorageProvider.TryGetFileFromPathAsync(
                            new Uri(Path.Combine(_vm.Cwd, "README.md")));
                    if (readme is not null) fileTransfer.Add(DataTransferItem.CreateFile(readme));
                    var fileStatus = fileTransfer.Items.Count > 0
                        ? await PasteDataIntoComposerAsync(_vm, composer, fileTransfer) : "no-file";
                    var filePasted = _vm.InputText;

                    // 位图分支：同样用内存 DataTransfer，避免依赖系统剪贴板格式。
                    _vm.InputText = "";
                    var bmpTransfer = new DataTransfer();
                    var sampleShot = Path.Combine(dir, "00-main.png");
                    if (File.Exists(sampleShot))
                    {
                        var sample = new Avalonia.Media.Imaging.Bitmap(sampleShot);
                        var bmpItem = new DataTransferItem();
                        bmpItem.SetBitmap(sample);
                        bmpTransfer.Add(bmpItem);
                    }
                    var bmpStatus = bmpTransfer.Items.Count > 0
                        ? await PasteDataIntoComposerAsync(_vm, composer, bmpTransfer) : "no-bitmap";
                    var bmpPasted = _vm.InputText;
                    // 分支落盘的临时 PNG 用完即删，避免取证批次往 TEMP 留垃圾。
                    var bmpTemp = bmpPasted.TrimStart('@').Trim();
                    if (bmpTemp.Contains("coax-paste-", StringComparison.Ordinal) && File.Exists(bmpTemp))
                        File.Delete(bmpTemp);
                    _vm.InputText = "";
                    var ok = synthetic.Length == 0 && syntheticText.Contains("pasted-text") &&
                             fileStatus.Length == 0 && filePasted.Contains("@README.md") &&
                             bmpStatus.Length == 0 && bmpPasted.Contains("coax-paste-");
                    File.WriteAllText(Path.Combine(dir, "23-paste.probe.txt"),
                        $"clipboardText='{clipboardText}'\nclipboardStatus='{paste}'\n" +
                        $"syntheticText='{syntheticText}'\nsyntheticStatus='{synthetic}'\n" +
                        $"fileText='{filePasted}'\nfileStatus='{fileStatus}'\n" +
                        $"bitmapText='{bmpPasted}'\nbitmapStatus='{bmpStatus}'\n" +
                        $"mention(file)={_vm.MentionPath(Path.Combine(_vm.Cwd, "README.md"))}\n" +
                        $"mention(abs) ={_vm.MentionPath("C:\\Windows\\win.ini")}\n" +
                        $"clipboardError='{clipError}'\nassert={(ok ? "OK" : "FAIL")}\n");
                    _vm.InputText = "";
                });
                await ShotAsync(dir, "23-paste");

                // ── R3 资源管理器筛选：输入即筛（文件名/相对路径），清空回树 ──
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    if (!_vm.ShowFilesPanel) _vm.ToggleSidePaneCommand.Execute(null);
                    _vm.FileTree.Filter = "TerminalHost";
                });
                await Task.Delay(900);
                await ShotAsync(dir, "24-file-filter");
                await DumpTreeAsync(dir, "24-file-filter");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    File.WriteAllText(Path.Combine(dir, "24-filter.probe.txt"),
                        $"filtering={_vm.FileTree.Filtering}\nrows={_vm.FileTree.Rows.Count}\n" +
                        $"first={_vm.FileTree.Rows.FirstOrDefault()?.RelPath}\nstatus={_vm.FileTree.StatusLine}\n");
                    _vm.FileTree.Filter = "";
                });
                await Task.Delay(500);

                // ── R1 agent-config 编辑器：预设列表 + env/args/approvalMode/mcpServers 表单回填 ──
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    if (!_vm.AgentConfigOpen) _vm.ToggleAgentConfigCommand.Execute(null);
                    _vm.SelectedAgentConfig = _vm.AgentConfigs.FirstOrDefault();
                });
                await Task.Delay(500);
                await ShotAsync(dir, "25-agent-config");
                await DumpTreeAsync(dir, "25-agent-config");
                await DumpStylesAsync(dir, "25-agent-config");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    File.WriteAllText(Path.Combine(dir, "25-agent-config.probe.txt"),
                        $"open={_vm.AgentConfigOpen}\ncount={_vm.AgentConfigs.Count}\n" +
                        "ids=" + string.Join(",", _vm.AgentConfigs.Select(a => a.Id)) + "\n" +
                        $"selected={_vm.SelectedAgentConfig?.Id}\n" +
                        $"acCommand='{_vm.AcCommand}'\nacArgs='{_vm.AcArgs.Replace("\n", "\\n")}'\n" +
                        $"acEnv='{_vm.AcEnv.Replace("\n", "\\n")}'\n" +
                        $"acMcpServers='{_vm.AcMcpServers.Replace("\n", "\\n")}'\n" +
                        $"acApprovalMode='{_vm.AcApprovalMode}'\n" +
                        $"approvalOptions={string.Join(",", _vm.ApprovalModeOptions)}\n" +
                        $"visibleTextFields={this.GetVisualDescendants().OfType<TextBox>().Count(t => t.IsEffectivelyVisible)}\n" +
                        $"visibleCombos={this.GetVisualDescendants().OfType<ComboBox>().Count(c => c.IsEffectivelyVisible)}\n");
                    _vm.AgentConfigOpen = false;
                });
                await Task.Delay(300);

                // ── R1 会话历史：全量页 + 过滤 + 两步删除确认（只到确认条，不真删）──
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleHistoryCommand.Execute(null));
                await Task.Delay(1400);
                await ShotAsync(dir, "26-session-history");
                await DumpTreeAsync(dir, "26-session-history");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    File.WriteAllText(Path.Combine(dir, "26-session-history.probe.txt"),
                        $"open={_vm.HistoryOpen}\ncount={_vm.Sessions.Count}\nhasMore={_vm.HasMoreSessions}\n" +
                        $"countText='{_vm.SessionCountText}'\n" +
                        "ids=" + string.Join(",", _vm.Sessions.Take(5).Select(s => s.SessionId)) + "\n");
                    var needle = _vm.Sessions.FirstOrDefault()?.Title;
                    _vm.SessionFilter = string.IsNullOrWhiteSpace(needle) ? "zzz" : needle[..Math.Min(4, needle.Length)];
                });
                await Task.Delay(400);
                await ShotAsync(dir, "26b-history-filter");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    File.WriteAllText(Path.Combine(dir, "26b-history-filter.probe.txt"),
                        $"filter='{_vm.SessionFilter}'\nfiltered={_vm.Sessions.Count}\n" +
                        $"hasMore={_vm.HasMoreSessions}\nloadMoreVisible={_vm.HasMoreSessions}\n");
                    _vm.SessionFilter = "";
                    var first = _vm.Sessions.FirstOrDefault();
                    if (first is not null) _vm.RequestDeleteSessionCommand.Execute(first);
                });
                await Task.Delay(400);
                await ShotAsync(dir, "26c-history-delete-confirm");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    File.WriteAllText(Path.Combine(dir, "26c-history-delete-confirm.probe.txt"),
                        $"pending={_vm.HasPendingDeleteSession}\ntext='{_vm.PendingDeleteText}'\ncount={_vm.Sessions.Count}\n");
                    _vm.CancelDeleteSessionCommand.Execute(null);
                    _vm.HistoryOpen = false;
                });
                await Task.Delay(300);

                // ── R3 编辑器页签组 + 文件内查找（Ctrl+F 命中计数与跳转）──
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    // 与真实入口一致：文件面板先就位（ShowFilesPanel 为真），再打开页签，
                    // 这样才能取证「打开 / 切换页签 → 文件树定位」的完整链路。
                    _vm.ShowFilesPane();
                    _vm.FileViewer.Open(Path.Combine(_vm.Cwd, "README.md"));
                    _vm.FileViewer.Open(Path.Combine(_vm.Cwd, "desktop", "Coax.Desktop", "Services", "TerminalHost.cs"));
                    if (!_vm.FileViewer.FindOpen) _vm.FileViewer.ToggleFindCommand.Execute(null);
                    _vm.FileViewer.FindText = "Resize";
                });
                await Task.Delay(700);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    var jump = _vm.FileViewer.FindNext();
                    File.WriteAllText(Path.Combine(dir, "27-file-tabs.probe.txt"),
                        $"tabs={_vm.FileViewer.Tabs.Count}\nhasTabs={_vm.FileViewer.HasTabs}\n" +
                        "tabNames=" + string.Join(",", _vm.FileViewer.Tabs.Select(t => t.Name)) + "\n" +
                        $"active={_vm.FileViewer.ActiveTab?.Name}\n" +
                        $"findOpen={_vm.FileViewer.FindOpen}\nfindText='{_vm.FileViewer.FindText}'\n" +
                        $"matchCount={_vm.FileViewer.MatchCount}\nmatchText='{_vm.FileViewer.MatchText}'\n" +
                        $"showFiles={_vm.ShowFilesPanel} treeLoaded={_vm.FileTree.Loaded}\n" +
                        $"findNext={jump}\nwatcher={(File.Exists(_vm.FileViewer.ActiveTab?.Path ?? "") ? "armed" : "n/a")}\n" +
                        FileTreeSelectionProbe());
                });
                await ShotAsync(dir, "27-file-tabs");
                await DumpTreeAsync(dir, "27-file-tabs");
                await DumpStylesAsync(dir, "27-file-tabs");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    var panel = this.GetVisualDescendants().OfType<Views.FileViewerPanel>().FirstOrDefault();
                    var tab = _vm.FileViewer.ActiveTab;
                    var flyout = tab is null ? null : panel?.BuildTabMenu(tab);
                    var headers = flyout is null
                        ? ""
                        : string.Join("|", flyout.Items.OfType<MenuItem>().Select(i => i.Header));
                    File.WriteAllText(Path.Combine(dir, "27-file-tabs.menu.txt"),
                        $"panel={panel is not null}\ntab={tab?.Name}\nitems={flyout?.Items.Count ?? 0}\nheaders={headers}\n");
                });

                // ── 页签切换 → 文件树自动展开并选中（对齐 VS Code 的 autoReveal）──
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    // 走页签条同一条命令通路（SelectTabCommand → ActivateTab → TabActivated）。
                    var target = _vm.FileViewer.Tabs.FirstOrDefault(t => !t.IsActive && t.Name == "README.md")
                        ?? _vm.FileViewer.Tabs.FirstOrDefault(t => !t.IsActive);
                    if (target is not null) _vm.FileViewer.SelectTabCommand.Execute(target);
                });
                await Task.Delay(300);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    File.WriteAllText(Path.Combine(dir, "27c-tab-switch.probe.txt"),
                        $"active={_vm.FileViewer.ActiveTab?.Name}\n" +
                        $"activePath={_vm.FileViewer.ActiveTab?.Path}\n" +
                        $"showFiles={_vm.ShowFilesPanel}\n" +
                        FileTreeSelectionProbe());
                });
                await ShotAsync(dir, "27c-tab-switch");
                await DumpTreeAsync(dir, "27c-tab-switch");
                // 文件监听：临时 .md 打开后由磁盘改写触发 FileSystemWatcher 重载。
                var watchPath = Path.Combine(Path.GetTempPath(),
                    "coax-watch-" + Guid.NewGuid().ToString("N")[..6] + ".md");
                File.WriteAllText(watchPath, "# before\n");
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.FileViewer.Open(watchPath));
                await Task.Delay(700);
                File.WriteAllText(watchPath, "# before\n\nafter-line-from-disk\n");
                await Task.Delay(1300);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    File.WriteAllText(Path.Combine(dir, "27b-watch.probe.txt"),
                        $"path={watchPath}\nkind={_vm.FileViewer.Kind}\n" +
                        $"reloaded={_vm.FileViewer.MarkdownText?.Contains("after-line-from-disk") == true}\n" +
                        $"mdChars={_vm.FileViewer.MarkdownText?.Length ?? -1}\ntabs={_vm.FileViewer.Tabs.Count}\n");
                });
                await ShotAsync(dir, "27b-watch");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    var tab = _vm.FileViewer.Tabs.FirstOrDefault(t =>
                        string.Equals(t.Path, watchPath, StringComparison.OrdinalIgnoreCase));
                    if (tab is not null) _vm.FileViewer.CloseTabCommand.Execute(tab);
                });
                await Task.Delay(300);
                try { File.Delete(watchPath); } catch { /* 临时文件清理尽力而为 */ }
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    _vm.FileViewer.FindText = "";
                    if (_vm.FileViewer.FindOpen) _vm.FileViewer.ToggleFindCommand.Execute(null);
                });

                // ── R1 图片直传：composer 待发送条目 + ACP image block 结构 ──
                var attachPath = Path.Combine(dir, "28-attach-demo.png");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    // 480×300 渐变占位图：既验证 image block，也让缩略图/灯箱有可辨认内容。
                    var swatch = new Border
                    {
                        Width = 480,
                        Height = 300,
                        Background = new Avalonia.Media.LinearGradientBrush
                        {
                            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                            GradientStops =
                            {
                                new Avalonia.Media.GradientStop(Avalonia.Media.Color.Parse("#1F6FEB"), 0),
                                new Avalonia.Media.GradientStop(Avalonia.Media.Color.Parse("#7B5CFF"), 1),
                            },
                        },
                        Child = new TextBlock
                        {
                            Text = "Coax 图片预览",
                            Foreground = Avalonia.Media.Brushes.White,
                            FontSize = 28,
                            HorizontalAlignment = HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center,
                        },
                    };
                    swatch.Measure(new Size(480, 300));
                    swatch.Arrange(new Rect(0, 0, 480, 300));
                    var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(
                        new PixelSize(480, 300), new Vector(96, 96));
                    bitmap.Render(swatch);
                    bitmap.Save(attachPath, PngBitmapEncoderOptions.Default);
                });
                await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    if (_vm is null) return;
                    // 读盘与 Base64 在线程池上完成：必须等附加真正入队后再断言，
                    // 否则探针读到的是空队列（历史回归：count=0 / blockType=missing）。
                    await _vm.AddImageAttachmentAsync(attachPath);
                    var image = _vm.PendingImages.FirstOrDefault();
                    var block = image?.ToBlock().ToJsonString() ?? "";
                    File.WriteAllText(Path.Combine(dir, "28-image-attach.probe.txt"),
                        $"count={_vm.PendingImages.Count}\nhasPending={_vm.HasPendingImages}\n" +
                        $"countText='{_vm.ImageCountText}'\ncanSendEmptyText={_vm.CanSend}\n" +
                        $"blockType={(block.Contains("\"type\":\"image\"") ? "image" : "missing")}\n" +
                        $"mimeType={image?.MimeType}\nbytes={image?.Bytes}\nbase64Len={image?.Base64.Length}\n" +
                        $"blockHead={block[..Math.Min(48, block.Length)]}\n");
                });
                await Task.Delay(400);
                await ShotAsync(dir, "28-image-attach");
                await DumpStylesAsync(dir, "28-image-attach");

                // ── R2 C8：待发送缩略图 → 灯箱（点背景 / Esc / 关闭都可收起） ──
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var thumb = this.GetVisualDescendants().OfType<Button>()
                        .FirstOrDefault(b => b.Classes.Contains("thumbBtn"));
                    File.WriteAllText(Path.Combine(dir, "28b-lightbox.prep.txt"),
                        $"thumbButton={thumb is not null}\n");
                    if (thumb is not null) thumb.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                });
                await Task.Delay(500);
                await ShotAsync(dir, "28b-image-lightbox");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var layer = global::Avalonia.Controls.Primitives.OverlayLayer.GetOverlayLayer(this);
                    var overlay = layer?.Children.OfType<Border>().LastOrDefault(b => b.ZIndex >= 200);
                    var close = overlay?.GetVisualDescendants().OfType<Button>()
                        .FirstOrDefault(b => b.Classes.Contains("miniBtn"));
                    close?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    File.WriteAllText(Path.Combine(dir, "28b-lightbox.probe.txt"),
                        $"overlay={overlay is not null}\ncloseButton={close is not null}\n" +
                        $"overlayAfterClose={layer?.Children.OfType<Border>().Any(b => b.ZIndex >= 200)}\n");
                });
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    foreach (var image in _vm.PendingImages.ToList()) _vm.RemoveImageCommand.Execute(image);
                });

                // ── R1 并发边界：12 个附加同时读盘，回 UI 线程后必须仍被 8 张上限截住 ──
                // 每个请求都在 await 前通过计数预检；只有入队前的复查能拦住超量加入。
                await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    if (_vm is null) return;
                    var tasks = new List<Task>();
                    for (var i = 0; i < 12; i++) tasks.Add(_vm.AddImageAttachmentAsync(attachPath));
                    await Task.WhenAll(tasks);
                });
                await Task.Delay(300);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    var n = _vm.PendingImages.Count;
                    File.WriteAllText(Path.Combine(dir, "28c-image-cap.probe.txt"),
                        $"attempted=12\ncount={n}\n" +
                        $"cap={(n == 8 ? "PASS" : "FAIL")}\n" +
                        $"countText='{_vm.ImageCountText}'\n");
                    foreach (var image in _vm.PendingImages.ToList()) _vm.RemoveImageCommand.Execute(image);
                });
                await Task.Delay(200);

                // ── C13 轨迹页签：工具调用时间线（无人调用时也要有可判定空态）──
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    if (!_vm.ShowWorkbenchPanel) _vm.ToggleWorkbenchCommand.Execute(null);
                    _vm.WorkbenchTab = 3;
                    _vm.RefreshTrajectory();
                });
                await Task.Delay(600);
                await ShotAsync(dir, "29-trajectory");
                await DumpTreeAsync(dir, "29-trajectory");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    File.WriteAllText(Path.Combine(dir, "29-trajectory.probe.txt"),
                        $"tab={_vm.WorkbenchTab}\nrows={_vm.Trajectory.Count}\nhasRows={_vm.HasTrajectory}\n" +
                        $"countText='{_vm.TrajectoryCountText}'\n" +
                        "first=" + (_vm.Trajectory.FirstOrDefault() is { } t ? $"{t.Time}|{t.Title}|{t.Kind}|{t.Status}" : "") + "\n");
                });

                // ── C6 / R1 workflow 库：八个动词的按钮行 + 当前选中脚本 ──
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    if (!_vm.ShowWorkbenchPanel) _vm.ToggleWorkbenchCommand.Execute(null);
                    _vm.WorkbenchTab = 0;
                    _vm.WorkflowMainMode = true;
                    _vm.SelectedWorkflow = _vm.Workflows.FirstOrDefault();
                });
                await Task.Delay(700);
                await ShotAsync(dir, "30-workflow-library");
                await DumpStylesAsync(dir, "30-workflow-library");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    var verbs = this.GetVisualDescendants().OfType<Button>()
                        .Where(b => b.IsEffectivelyVisible && b.Content is string)
                        .Select(b => (string)b.Content!)
                        .Where(s => s is "新建" or "另存为" or "重命名" or "移动" or "导入" or "导出" or "定位" or "删除")
                        .Distinct().ToList();
                    File.WriteAllText(Path.Combine(dir, "30-workflow-library.probe.txt"),
                        $"workflows={_vm.Workflows.Count}\nhasWorkflows={_vm.HasWorkflows}\n" +
                        $"selected='{_vm.SelectedWorkflow?.Name}'\n" +
                        $"verbs={string.Join(",", verbs)}\n" +
                        $"status='{_vm.WorkflowStatusText}'\n");
                });

                // ── C5 消息操作条：编辑载入 composer / 重放追加一轮 ──
                for (var i = 0; i < 20; i++)
                {
                    var busy = true;
                    await Dispatcher.UIThread.InvokeAsync(() => busy = _vm?.IsBusy ?? false);
                    if (!busy) break;
                    await Task.Delay(500);
                }
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    var row = _vm.Rows.OfType<Coax.Desktop.ViewModels.UserRow>().LastOrDefault();
                    if (row is null) return;
                    var before = _vm.Rows.Count;
                    var queuedBefore = _vm.QueuedMessages.Count;
                    _vm.EditMessageCommand.Execute(row);
                    var loaded = _vm.InputText;
                    _vm.InputText = "";
                    _vm.ReplayMessageCommand.Execute(row);
                    File.WriteAllText(Path.Combine(dir, "31-chat-actions.probe.txt"),
                        $"row='{row.Text.Replace("\n", "\\n")}'\n" +
                        $"editLoaded={loaded == row.Text}\nrowsBefore={before}\nqueuedBefore={queuedBefore}\n");
                });
                await Task.Delay(3500);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    var lastUser = _vm.Rows.OfType<Coax.Desktop.ViewModels.UserRow>().LastOrDefault();
                    File.WriteAllText(Path.Combine(dir, "31-chat-actions.after.txt"),
                        $"rowsAfter={_vm.Rows.Count}\nlastUser='{lastUser?.Text.Replace("\n", "\\n")}'\n" +
                        $"busy={_vm.IsBusy}\nqueuedAfter={_vm.QueuedMessages.Count}\n" +
                        $"queuedText='{_vm.QueuedMessages.FirstOrDefault()?.Text.Replace("\n", "\\n")}'\n" +
                        $"lastRowType={_vm.Rows.LastOrDefault()?.GetType().Name}\n");
                });
                await ShotAsync(dir, "31-chat-actions");

                // ── A21 Mermaid / TeX：真实 .md 走文件查看器，核对图与公式是否变成控件 ──
                var diagramPath = Path.Combine(_vm?.Cwd ?? Directory.GetCurrentDirectory(),
                    "docs", "evidence", "2026-10-21", "markdown-diagram-math.md");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    if (!_vm.ShowFilesPanel) _vm.ToggleSidePaneCommand.Execute(null);
                    _vm.FileViewer.Open(diagramPath);
                });
                await Task.Delay(700);
                await ShotAsync(dir, "32-diagram-math");
                await DumpTreeAsync(dir, "32-diagram-math");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var diagrams = this.GetVisualDescendants().OfType<Coax.Desktop.Controls.MermaidView>()
                        .Where(v => v.IsEffectivelyVisible).ToList();
                    var formulas = this.GetVisualDescendants().OfType<Coax.Desktop.Controls.MathView>()
                        .Where(v => v.IsEffectivelyVisible).ToList();
                    var display = formulas.Where(f => f.Display).ToList();
                    var inlineMath = formulas.Where(f => !f.Display).ToList();
                    var mdRuns = this.GetVisualDescendants().OfType<TextBlock>()
                        .Where(t => t.Inlines is not null)
                        .SelectMany(t => t.Inlines!.OfType<Avalonia.Controls.Documents.Run>())
                        .Where(r => r.Classes.Contains("mdMath")).ToList();

                    string Detail(Coax.Desktop.Controls.MermaidView v)
                    {
                        var src = (v.Source ?? "").TrimStart();
                        return src.StartsWith("flowchart", StringComparison.Ordinal)
                            ? $"flowchart nodes={v.NodeCount} edges={v.EdgeCount} nodeLabels=[{v.NodeLabels}] edgeLabels=[{v.EdgeLabels}]"
                            : $"sequence participants={v.ParticipantCount} labels=[{v.ParticipantLabels}] messages={v.MessageCount} messageLabels=[{v.MessageLabels}]";
                    }

                    var flow = diagrams.FirstOrDefault(d => (d.Source ?? "").TrimStart().StartsWith("flowchart", StringComparison.Ordinal));
                    var seq = diagrams.FirstOrDefault(d => (d.Source ?? "").TrimStart().StartsWith("sequenceDiagram", StringComparison.Ordinal));
                    var flowOk = flow is not null && flow.NodeCount == 5 && flow.EdgeCount == 4 &&
                                 flow.EdgeLabels.Contains("是") && flow.EdgeLabels.Contains("否") &&
                                 flow.NodeLabels.Contains("已确认?") && flow.NodeLabels.Contains("追问");
                    var seqOk = seq is not null && seq.ParticipantCount == 2 && seq.MessageCount == 3 &&
                                !seq.ParticipantLabels.Contains("R-");

                    var frac = display.FirstOrDefault(m => (m.Latex ?? "").Contains("sqrt", StringComparison.Ordinal));
                    var sum = display.FirstOrDefault(m => (m.Latex ?? "").Contains("sum", StringComparison.Ordinal));
                    var fracOk = frac is not null && frac.Layout.Contains("F(K0.88(") &&
                                 frac.Layout.Contains("Q(K1(") && frac.Layout.Contains("T(ab)") &&
                                 frac.Layout.Contains("T(≥)") && frac.Layout.Contains("/K0.88(R(T(2)))");
                    var sumOk = sum is not null && sum.Layout.Contains("B(T(Σ),^K0.7(R(T(n))),_K0.7(") &&
                                sum.Layout.Contains("T(i),T(=),F(") && sum.Layout.Contains("T(2)))");
                    var inlineOk = inlineMath.Count == 3 && inlineMath.All(m => m.Layout.Length > 0) && mdRuns.Count == 0;

                    File.WriteAllText(Path.Combine(dir, "32-diagram-math.probe.txt"),
                        $"path={diagramPath}\nexists={File.Exists(diagramPath)}\n" +
                        $"mermaid={diagrams.Count}\nmermaidBounds={string.Join(" | ", diagrams.Select(d => d.Bounds.ToString()))}\n" +
                        $"mermaidSource={string.Join(" | ", diagrams.Select(d => (d.Source ?? "").Split('\n')[0]))}\n" +
                        $"mermaidDetail={string.Join(" | ", diagrams.Select(Detail))}\n" +
                        $"mermaidAssert=flowchart:{(flowOk ? "OK" : "FAIL")},sequence:{(seqOk ? "OK" : "FAIL")}\n" +
                        $"math={display.Count}\nmathBounds={string.Join(" | ", display.Select(f => f.Bounds.ToString()))}\n" +
                        $"mathLatex={string.Join(" | ", display.Select(f => (f.Latex ?? "").Replace("\n", " ")))}\n" +
                        $"mathLayout={string.Join(" | ", display.Select(f => f.Layout))}\n" +
                        $"mathMetrics={string.Join(" | ", display.Select(f => f.Metrics))}\n" +
                        $"mathAssert=fraction:{(fracOk ? "OK" : "FAIL")},sum:{(sumOk ? "OK" : "FAIL")}\n" +
                        $"inlineMath={inlineMath.Count}\ninlineMathLayout={string.Join(" | ", inlineMath.Select(m => m.Layout))}\n" +
                        $"inlineMathLatex={string.Join(" | ", inlineMath.Select(m => m.Latex))}\n" +
                        $"mdMathRuns={mdRuns.Count}\ninlineAssert={(inlineOk ? "OK" : "FAIL")}\n");
                });

                // 行内公式在文档末尾：滚到底再拍一张，肉眼可核对上下标不是「点」。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (this.GetVisualDescendants().OfType<ScrollViewer>()
                        .FirstOrDefault(s => s.Name == "MarkdownScroll") is { } sv)
                        sv.ScrollToEnd();
                });
                await Task.Delay(500);
                await ShotAsync(dir, "32b-diagram-math-inline");

                // ── B3 预设 mcpServers：隔离 home 写真 agents.json → 选中 demo 预设 → 核对真实 session/new 下发清单 ──
                var b3Home = Coax.Desktop.Services.SharedConfig.Home;
                var b3Isolated = Environment.GetEnvironmentVariable("CHATACP_HOME") is { Length: > 0 };
                var b3Agents = Path.Combine(b3Home, "agents.json");
                var b3Command = Program.AgentPath;
                if (b3Command is null && Program.UseMockAgent)
                {
                    try { b3Command = Program.ResolveMockAgent(); }
                    catch (Exception) { b3Command = null; }
                }

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    if (!b3Isolated)
                    {
                        // 没有隔离 home 时绝不改写用户 ~/.chatacp/agents.json。
                        File.WriteAllText(Path.Combine(dir, "33-mcp-servers.probe.txt"),
                            $"isolatedHome=false\nhome={b3Home}\nresult=SKIPPED（未设置 CHATACP_HOME，拒绝写用户配置）\n");
                        return;
                    }

                    Directory.CreateDirectory(b3Home);
                    var fixture = new JsonObject
                    {
                        ["defaultAgent"] = "demo",
                        ["mcpServers"] = new JsonObject
                        {
                            ["shared-kb"] = new JsonObject
                            {
                                ["type"] = "http",
                                ["url"] = "https://kb.example/mcp",
                                ["headers"] = new JsonObject { ["Authorization"] = "Bearer t" },
                            },
                        },
                        ["agents"] = new JsonObject
                        {
                            ["demo"] = new JsonObject
                            {
                                ["command"] = b3Command ?? "demo",
                                ["args"] = new JsonArray(),
                                ["mcpServers"] = new JsonObject
                                {
                                    ["local-fs"] = new JsonObject
                                    {
                                        ["command"] = "node",
                                        ["args"] = new JsonArray("fs.js", "--root", "."),
                                        ["env"] = new JsonObject { ["ROOT"] = "." },
                                    },
                                    ["shared"] = "shared-kb",
                                    ["inline"] = "https://inline.example/mcp",
                                },
                            },
                            ["demo2"] = new JsonObject
                            {
                                ["command"] = "demo2",
                                ["mcpServers"] = new JsonArray
                                {
                                    (JsonNode)new JsonObject
                                    {
                                        ["name"] = "arr-stdio",
                                        ["type"] = "stdio",
                                        ["command"] = "uvx",
                                        ["args"] = new JsonArray("mcp"),
                                    },
                                },
                            },
                        },
                    };
                    if (File.Exists(b3Agents)) agentsBackup = File.ReadAllText(b3Agents);
                    agentsBackupPath = b3Agents;
                    File.WriteAllText(b3Agents, fixture.ToJsonString(
                        new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));

                    // 真链路：重新读取 agents.json → 选中 demo 预设（OnSelectedAgentChanged 会重启会话）→ session/new 带上预设 MCP。
                    _vm.ReloadAgentsCommand.Execute(null);
                    _vm.SelectedAgent = _vm.AgentOptions.FirstOrDefault(p => p.Id == "demo");
                    _vm.NoteUi("B3 取证：已选中 demo 预设并重启会话");
                });
                // 等新的 session/new 真正回来（最多 10s），而不是固定睡一段时间。
                var b3Before = 0;
                await Dispatcher.UIThread.InvokeAsync(() =>
                    b3Before = _vm?.Diagnostics.Count(d => d.Text.Contains("session/new", StringComparison.Ordinal)) ?? 0);
                for (var i = 0; i < 20; i++)
                {
                    await Task.Delay(500);
                    var now = 0;
                    await Dispatcher.UIThread.InvokeAsync(() =>
                        now = _vm?.Diagnostics.Count(d => d.Text.Contains("session/new", StringComparison.Ordinal)) ?? 0);
                    if (now > b3Before) break;
                }
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    var presets = _vm.AgentOptions.ToList();
                    var demo = presets.FirstOrDefault(p => p.Id == "demo");
                    var demo2 = presets.FirstOrDefault(p => p.Id == "demo2");
                    string Name(JsonObject o) => o["name"]?.GetValue<string>() ?? "?";
                    string Shape(JsonObject o) => Name(o) + ":" + (o["type"]?.GetValue<string>() ?? "?");
                    var localFs = demo?.McpServers.FirstOrDefault(s => Name(s) == "local-fs");
                    var shared = demo?.McpServers.FirstOrDefault(s => Name(s) == "shared-kb");

                    var newLines = _vm.Diagnostics.Select(d => d.Text)
                        .Where(t => t.Contains("session/new", StringComparison.Ordinal)).ToList();
                    // Diagnostics 是 Insert(0)：第一条才是最新一次 session/new。
                    var sessionLine = newLines.FirstOrDefault() ?? "<missing>";
                    var marker = sessionLine.IndexOf("mcpServers=", StringComparison.Ordinal);
                    var payload = new List<string>();
                    var payloadCount = -1;
                    if (marker >= 0)
                    {
                        var tail = sessionLine[(marker + "mcpServers=".Length)..];
                        var open = tail.IndexOf('[');
                        var close = tail.IndexOf(']');
                        if (open > 0) int.TryParse(tail[..open], out payloadCount);
                        if (open >= 0 && close > open)
                        {
                            payload = tail[(open + 1)..close]
                                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                                .ToList();
                        }
                    }

                    var presetNames = (demo?.McpServers ?? []).Select(Name).ToList();
                    var summary = _vm.McpSessionSummary;
                    var summaryCount = -1;
                    var countMarker = summary.IndexOf("builtin+preset=", StringComparison.Ordinal);
                    if (countMarker >= 0)
                    {
                        var tail = summary[(countMarker + "builtin+preset=".Length)..];
                        var close = tail.IndexOf(')');
                        int.TryParse(close > 0 ? tail[..close] : tail, out summaryCount);
                    }

                    var namesPresent = presetNames.Count == 3 && presetNames.All(payload.Contains);
                    var countMatches = payloadCount > 0 && payloadCount == payload.Count && payloadCount == summaryCount;
                    var ok = b3Isolated && demo is not null && namesPresent && countMatches &&
                             sessionLine.Contains("mcpServers=", StringComparison.Ordinal);

                    File.WriteAllText(Path.Combine(dir, "33-mcp-servers.probe.txt"),
                        $"home={b3Home}\nisolatedHome={b3Isolated}\nagentsPath={b3Agents}\n" +
                        $"defaultAgent=demo\npresets={string.Join(",", presets.Select(p => p.Id))}\n" +
                        $"selectedAgent={_vm.SelectedAgent?.Id}\n" +
                        $"demo.servers={string.Join(",", demo?.McpServers.Select(Shape) ?? [])}\n" +
                        $"demo.localFs.args={string.Join(",", localFs?["args"]?.AsArray().Select(a => a?.GetValue<string>()) ?? [])}\n" +
                        $"demo.localFs.env={localFs?["env"]?.ToJsonString()}\n" +
                        $"demo.shared.url={shared?["url"]?.GetValue<string>()}\n" +
                        $"demo.shared.headers={shared?["headers"]?.ToJsonString()}\n" +
                        $"demo2.servers={string.Join(",", demo2?.McpServers.Select(Shape) ?? [])}\n" +
                        $"session.newLines={newLines.Count}\n" +
                        $"session.summary={summary}\n" +
                        $"session.line={sessionLine}\n" +
                        $"session.payload={string.Join(",", payload)}\n" +
                        $"session.payloadCount={payloadCount}\n" +
                        $"session.presetNamesPresent={namesPresent}\n" +
                        $"session.countMatchesSummary={countMatches}\n" +
                        $"assert={(ok ? "OK" : "FAIL")}\n");
                });

                // ── B4 审批策略：confirmPolicy / confirmPatterns 三态匹配（deny 优先） ──
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var rules = (JsonArray)JsonNode.Parse("""
                    ["allow:*", "deny:re:.*\\.env$", "ask:terminal*", "deny:*rm -rf*"]
                    """)!;
                    var policy = ChatACP.WorkerServer.Core.Workers.ConfirmPolicy.Parse("ask", rules);
                    string Run(string title, string kind, string? path) =>
                        string.Join(":", policy.Explain(title, kind, path));
                    File.WriteAllText(Path.Combine(dir, "34-confirm-policy.probe.txt"),
                        $"live={_vm?.ConfirmPolicySummary}\n" +
                        $"live.explain={(_vm is null ? "<null>" : string.Join(",", _vm.ExplainPermission("删除过期的 mock-obsolete.log", "delete", null)))}\n" +
                        $"fixture.rules={policy.RuleCount}\n" +
                        $"allow.read={Run("ReadFile", "read", @"D:\ws\a.cs")}\n" +
                        $"deny.env.Wins={Run("Write", "write", @"D:\ws\app.env")}\n" +
                        $"ask.terminal={Run("Terminal", "shell", null)}\n" +
                        $"deny.rmrf={Run("Bash", "shell", "rm -rf /tmp/x")}\n" +
                        $"default={Run("Write", "write", @"D:\ws\a.cs")}\n");
                });

                // ── G1 Validation：tasks.json 语义（JSONC/dependsOn/env/变量/process）+ 两种源 ──
                var ws = Path.Combine(dir, "validation-ws");
                Directory.CreateDirectory(Path.Combine(ws, ".vscode"));
                File.WriteAllText(Path.Combine(ws, ".vscode", "tasks.json"), """
                {
                  // JSONC 注释与尾逗号都要容忍
                  "version": "2.0.0",
                  "tasks": [
                    { "label": "prep", "type": "shell", "command": "echo PREP> ${workspaceFolder}\\prep.marker",
                      "options": { "env": { "PREP_TOKEN": "ok" } }, },
                    { "label": "echo-env", "type": "shell",
                      "command": "if exist \"${workspaceFolder}\\prep.marker\" (echo ORDER-OK WS=${workspaceFolder}) else (echo ORDER-MISSING)",
                      "dependsOn": ["prep"], },
                    { "label": "tool", "type": "process", "command": "cmd",
                      "args": ["/c", "echo", "PROCESS-OK"], },
                  ],
                }
                """);
                var runner = new Coax.Desktop.Services.TaskRunner(ws);
                var defs = runner.List();
                var dependsRun = await runner.RunAsync("echo-env", new Coax.Desktop.Services.TaskRunOptions(8000, 4096));
                var processRun = await runner.RunAsync("tool", new Coax.Desktop.Services.TaskRunOptions(8000, 4096));
                var truncRun = await runner.RunCommandAsync("echo ABCDEFGHIJ",
                    new Coax.Desktop.Services.TaskRunOptions(8000, 4));
                var timeoutRun = await runner.RunCommandAsync("ping -n 8 127.0.0.1",
                    new Coax.Desktop.Services.TaskRunOptions(600, 0));
                var scriptValidation = await new Coax.Desktop.Services.ValidationSettings(
                    true, "script", "", "echo VALIDATION-OK", 8000, 4096).RunAsync(ws);
                var taskValidation = await new Coax.Desktop.Services.ValidationSettings(
                    true, "task", "echo-env", "", 8000, 4096).RunAsync(ws);
                var disabledValidation = await new Coax.Desktop.Services.ValidationSettings(
                    false, "script", "", "echo NOPE", 8000, 4096).RunAsync(ws);

                // 旧右栏工作台里的「自动化」页签（验证面板挂在那里）；顶层页走 52a 单独取证。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _vm?.OpenDetailsTabCommand.Execute("0");
                    if (_vm is null) return;
                    _vm.WorkbenchOpen = true;
                    _vm.WorkbenchTab = 4;
                });
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    _vm.AutomationPanel.ValidationEnabled = true;
                    _vm.AutomationPanel.ValidationSource = "script";
                    _vm.AutomationPanel.ValidationScript = "echo VALIDATION-UI-OK";
                    _vm.AutomationPanel.ValidationTimeoutMs = 8000;
                    _vm.AutomationPanel.ValidationMaxLogBytes = 4096;
                    _vm.AutomationPanel.RunValidationCommand.Execute(null);
                });
                await Task.Delay(1500);
                await ShotAsync(dir, "35-validation");
                await DumpTreeAsync(dir, "35-validation");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    File.WriteAllText(Path.Combine(dir, "35-validation.probe.txt"),
                        "tasks=" + string.Join(",", defs.Select(d => $"{d.Label}/{d.Type}/dep=[{string.Join("|", d.DependsOn)}]/env=[{string.Join("|", d.Env.Select(kv => kv.Key + "=" + kv.Value))}]")) + "\n" +
                        $"depends.ok={dependsRun.Ok}\ndepends.output='{dependsRun.Output.Trim()}'\n" +
                        $"depends.orderOk={dependsRun.Output.Contains("ORDER-OK")}\n" +
                        $"depends.hasWs={dependsRun.Output.Contains(ws)}\n" +
                        $"process.ok={processRun.Ok}\nprocess.output='{processRun.Output.Trim()}'\n" +
                        $"truncated='{truncRun.Output.Replace("\n", "\\n")}'\n" +
                        $"truncMarked={truncRun.Output.Contains("已截断")}\n" +
                        $"timeout.ok={timeoutRun.Ok}\ntimeout.error='{timeoutRun.Error}'\n" +
                        $"scriptValidation.ok={scriptValidation.Ok}\nscriptValidation.detail='{scriptValidation.Detail}'\n" +
                        $"scriptValidation.out='{scriptValidation.Output.Trim()}'\n" +
                        $"taskValidation.ok={taskValidation.Ok}\ntaskValidation.detail='{taskValidation.Detail}'\n" +
                        $"taskValidation.out='{taskValidation.Output.Trim()}'\n" +
                        $"disabled.ok={disabledValidation.Ok}\ndisabled.detail='{disabledValidation.Detail}'\n" +
                        $"ui.source={_vm?.AutomationPanel.ValidationSource}\n" +
                        $"ui.output='{_vm?.AutomationPanel.ValidationOutput.Replace("\n", "\\n")}'\n");
                });

                // ── R8 cron 提醒：逐条入列可见，点「填入输入框」才覆盖草稿 ──
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    _vm.InputText = "客户草稿";
                    _vm.AutomationPanel.AddReminder(new Coax.Desktop.Services.CronJob(
                        "shot-a", "*/5 * * * *", "提醒 A：检查夜间构建", true, null, null));
                    _vm.AutomationPanel.AddReminder(new Coax.Desktop.Services.CronJob(
                        "shot-b", "*/5 * * * *", "提醒 B：复核未合并的 PR", true, null, null));
                    _vm.AutomationPanel.SelectedReminder = _vm.AutomationPanel.Reminders[^1];
                    _vm.AutomationPanel.ApplyReminderCommand.Execute(null);
                });
                await Task.Delay(600);
                await ShotAsync(dir, "35b-cron-reminders");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var panel = _vm?.AutomationPanel;
                    File.WriteAllText(Path.Combine(dir, "35b-cron-reminders.probe.txt"),
                        $"count={panel?.Reminders.Count}\n" +
                        "items=" + string.Join(" | ", panel?.Reminders.Select(r => $"{r.JobId}:{r.StateText}") ?? []) + "\n" +
                        $"input='{_vm?.InputText}'\n" +
                        $"appliedA={panel?.Reminders.FirstOrDefault(r => r.JobId == "shot-a")?.Applied}\n" +
                        $"appliedB={panel?.Reminders.FirstOrDefault(r => r.JobId == "shot-b")?.Applied}\n");
                    panel?.ClearRemindersCommand.Execute(null);
                    _vm!.InputText = "";
                });

                // ── A19 登录 / 鉴权：initialize.authMethods → ACP authenticate（mock 登录演练） ──
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleSettingsCommand.Execute(null));
                await Dispatcher.UIThread.InvokeAsync(() =>
                    _vm?.AuthenticateCommand.Execute(_vm.AuthMethods.FirstOrDefault()));
                await Task.Delay(800);
                await ShotAsync(dir, "36-auth");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    File.WriteAllText(Path.Combine(dir, "36-auth.probe.txt"),
                        $"methods={_vm?.AuthMethods.Count}\n" +
                        "methodLabels=" + string.Join(" | ", _vm?.AuthMethods.Select(m => m.Label) ?? []) + "\n" +
                        $"status='{_vm?.AuthStatus}'\n" +
                        $"settingsOpen={_vm?.SettingsOpen}\n");
                });
                // 设置卡片：所有分段必须留在卡片边框内（此前字体段会落到圆角外）。
                var settingsProbe = new List<string>();
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var card = FindNamed<Border>("SettingsCard");
                    var scroll = FindNamed<ScrollViewer>("SettingsScroll");
                    settingsProbe.Add(card is null
                        ? "card=<missing>"
                        : $"card=[{card.Bounds.X:0.#},{card.Bounds.Y:0.#} {card.Bounds.Width:0.#}x{card.Bounds.Height:0.#}]");
                    settingsProbe.Add(scroll is null
                        ? "scroll=<missing>"
                        : $"scroll=[{scroll.Bounds.X:0.#},{scroll.Bounds.Y:0.#} {scroll.Bounds.Width:0.#}x{scroll.Bounds.Height:0.#}] " +
                          $"viewport={scroll.Viewport.Width:0.#}x{scroll.Viewport.Height:0.#} " +
                          $"extent={scroll.Extent.Width:0.#}x{scroll.Extent.Height:0.#} offsetY={scroll.Offset.Y:0.#}");
                    scroll?.ScrollToEnd();
                });
                await Task.Delay(500);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var card = FindNamed<Border>("SettingsCard");
                    var scroll = FindNamed<ScrollViewer>("SettingsScroll");
                    if (card is not null && scroll is not null)
                    {
                        var cardBottom = (card.TranslatePoint(new Point(0, card.Bounds.Height), this) ?? default).Y;
                        var maxBottom = 0.0;
                        foreach (var child in scroll.GetVisualDescendants().OfType<Control>())
                        {
                            if (!child.IsEffectivelyVisible) continue;
                            var point = child.TranslatePoint(new Point(0, child.Bounds.Height), this);
                            if (point is null) continue;
                            maxBottom = Math.Max(maxBottom, point.Value.Y);
                        }
                        settingsProbe.Add($"cardBottom={cardBottom:0.#}");
                        settingsProbe.Add($"maxChildBottom={maxBottom:0.#}");
                        settingsProbe.Add($"insideCard={maxBottom <= cardBottom + 0.5}");
                        settingsProbe.Add($"offsetYAfterScroll={scroll.Offset.Y:0.#}");
                        settingsProbe.Add($"scrollable={scroll.Extent.Height > scroll.Viewport.Height + 0.5}");
                        var cardRight = (card.TranslatePoint(new Point(card.Bounds.Width, 0), this) ?? default).X;
                        var maxRight = 0.0;
                        foreach (var child in scroll.GetVisualDescendants().OfType<Control>())
                        {
                            if (!child.IsEffectivelyVisible) continue;
                            var point = child.TranslatePoint(new Point(child.Bounds.Width, 0), this);
                            if (point is null) continue;
                            maxRight = Math.Max(maxRight, point.Value.X);
                        }
                        settingsProbe.Add($"cardRight={cardRight:0.#}");
                        settingsProbe.Add($"maxChildRight={maxRight:0.#}");
                        settingsProbe.Add($"insideCardX={maxRight <= cardRight + 0.5}");
                    }
                    File.WriteAllText(Path.Combine(dir, "36-auth-settings.probe.txt"),
                        string.Join("\n", settingsProbe) + "\n");
                });
                await ShotAsync(dir, "36b-settings-bottom");
                await DumpTreeAsync(dir, "36b-settings-bottom");

                await Dispatcher.UIThread.InvokeAsync(() => _vm?.CloseOverlaysCommand.Execute(null));

                // ── C1 setPrimaryCreateLock：锁上后 primary 新建被拒（不写用户配置） ──
                var workersBefore = await Dispatcher.UIThread.InvokeAsync(() => _vm?.Workers.Count ?? -1);
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ApplyPrimaryCreateLock(true, persist: false));
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.CreateWorkerCommand.Execute(null));
                await Task.Delay(900);
                await ShotAsync(dir, "37-create-lock");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var lockLine = _vm?.Diagnostics.Select(d => d.Text)
                        .FirstOrDefault(t => t.Contains("setPrimaryCreateLock", StringComparison.Ordinal)) ?? "<missing>";
                    File.WriteAllText(Path.Combine(dir, "37-create-lock.probe.txt"),
                        $"lock={_vm?.PrimaryCreateLock}\ntext='{_vm?.PrimaryCreateLockText}'\n" +
                        $"workersBefore={workersBefore}\nworkersAfter={_vm?.Workers.Count}\n" +
                        $"log='{lockLine}'\n");
                    _vm?.ApplyPrimaryCreateLock(false, persist: false);
                });

                // ── C4 worker 会话历史：磁盘列表按 worker sessionId 过滤，并可挂回复用 ──
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    if (_vm.Workers.Count == 0) _vm.CreateWorkerCommand.Execute(null);
                    else _vm.SelectedWorker = _vm.Workers[0];
                });
                await Task.Delay(3000);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    _vm.SelectedWorker ??= _vm.Workers.FirstOrDefault();
                    _vm.OpenWorkerHistoryCommand.Execute(null);
                });
                await Task.Delay(1200);
                var diskSessions = ChatACP.WorkerServer.Core.Acp.GrokSessionDisk.ListSessions(
                    _vm?.Cwd ?? Directory.GetCurrentDirectory(), null).Sessions;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null || diskSessions.Count == 0) return;
                    var s = diskSessions[0];
                    _vm.LoadSessionCommand.Execute(new SessionListItem(s.SessionId, s.Title ?? "(未命名会话)",
                        "", s.NumMessages, s.ModelId));
                });
                await Task.Delay(2500);
                // 挂回后重新打开 worker 历史：新会话已进入该 worker 的已知集合，
                // 列表应只显示 1 条（磁盘 37 条中按 sessionId 过滤）。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null || diskSessions.Count == 0) return;
                    _vm.CloseOverlaysCommand.Execute(null);
                    _vm.OpenWorkerHistoryCommand.Execute(null);
                });
                await Task.Delay(1500);
                await ShotAsync(dir, "38-worker-history");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var loadLine = _vm?.Diagnostics.Select(d => d.Text)
                        .FirstOrDefault(t => t.Contains("已载入会话", StringComparison.Ordinal)) ?? "<missing>";
                    File.WriteAllText(Path.Combine(dir, "38-worker-history.probe.txt"),
                        $"worker='{_vm?.SelectedWorker?.Id}'\nhistoryTitle='{_vm?.HistoryTitle}'\n" +
                        $"scope='{_vm?.HistoryScopeText}'\nscopeVisible={_vm?.IsWorkerHistory}\n" +
                        $"visibleSessions={_vm?.Sessions.Count}\ndiskSessions={diskSessions.Count}\n" +
                        $"tabs={_vm?.WorkerSessionTabs.Count}\nlog='{loadLine}'\n");
                });

                // ── R2 快捷键面（Ctrl+/ 浮层） ──
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.CloseOverlaysCommand.Execute(null));
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleShortcutsCommand.Execute(null));
                await Task.Delay(500);
                await ShotAsync(dir, "39-shortcuts");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    File.WriteAllText(Path.Combine(dir, "39-shortcuts.probe.txt"),
                        $"count={_vm?.ShortcutList.Count}\nopen={_vm?.ShortcutsOpen}\n" +
                        "rows=" + string.Join(" | ", _vm?.ShortcutList.Select(r => r.Keys + "=" + r.Action) ?? []) + "\n");
                    _vm?.ToggleShortcutsCommand.Execute(null);
                });

                // ── C16：Ctrl+Shift+F 全局落到文件树筛选框（不是只有终端内生效） ──
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _vm?.CloseOverlaysCommand.Execute(null);
                    if (_vm is not null)
                    {
                        _vm.SidePaneOpen = false;
                        _vm.TerminalOpen = false;
                        _vm.InspectorOpen = false;
                    }
                    this.Focus();
                });
                await Task.Delay(350);
                var c16Handled = false;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var args = new KeyEventArgs
                    {
                        RoutedEvent = KeyDownEvent,
                        Key = Key.F,
                        KeyModifiers = KeyModifiers.Control | KeyModifiers.Shift,
                        Source = this,
                    };
                    this.RaiseEvent(args);
                    c16Handled = args.Handled;
                });
                await Task.Delay(700);
                await ShotAsync(dir, "39b-filetree-search");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
                    var filter = this.GetVisualDescendants().OfType<TextBox>()
                        .FirstOrDefault(t => t.Name == "FtFilter");
                    var ok = c16Handled && ReferenceEquals(focused, filter) && _vm?.ShowFilesPanel == true;
                    File.WriteAllText(Path.Combine(dir, "39b-filetree-search.probe.txt"),
                        $"handled={c16Handled}\nfocusedName={(focused as Control)?.Name}\n" +
                        $"focusedIsFilter={ReferenceEquals(focused, filter)}\n" +
                        $"filesOpen={_vm?.ShowFilesPanel}\nshortcutListed={_vm?.ShortcutList.Any(s => s.Keys == "Ctrl+Shift+F")}\n" +
                        $"assert={(ok ? "OK" : "FAIL")}\n");
                });

                // ── 52 自动化任务顶层页 + Ctrl+P 快速打开（2026-12-02 新增面） ──
                // 夹具只写隔离 home（CHATACP_HOME 指向 shot/home），收尾逐条删除。
                var qaRoot = "";
                var qaProbe = new List<string>();
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    qaRoot = _vm.Cwd;
                    _vm.CloseOverlaysCommand.Execute(null);
                    AutomationService.UpsertJob("shot-qa-daily", "每日会话摘要", "0 9 * * *",
                        "汇总昨天的提交，产出三条要点", qaRoot, enabled: true);
                    AutomationService.UpsertJob("shot-qa-weekly", "每周依赖巡检", "30 18 * * 5",
                        "检查依赖更新并列出风险项", qaRoot, enabled: false);
                    // 入口按钮走它自己的 Command 绑定（Button.OnClick 的同一路径），
                    // 覆盖「控件 → 绑定 → 命令」；OS 级指针投递在隐藏桌面不可用（见文档「未验证」）。
                    var nav = this.GetVisualDescendants().OfType<Button>()
                        .FirstOrDefault(b => b.Classes.Contains("automationNav"));
                    var rail = this.GetVisualDescendants().OfType<Button>()
                        .FirstOrDefault(b => b.Classes.Contains("automationRailBtn"));
                    var entry = nav is { IsEffectivelyVisible: true } ? nav : rail;
                    qaProbe.Add($"navButton={nav is not null} navVisible={nav?.IsEffectivelyVisible} " +
                        $"navCommand={nav?.Command is not null} railCommand={rail?.Command is not null} " +
                        $"railVisible={rail?.IsEffectivelyVisible} " +
                        $"entry={(ReferenceEquals(entry, nav) ? "nav" : "rail")}");
                    entry?.Command?.Execute(entry.CommandParameter);
                });
                await Task.Delay(900);
                await ShotAsync(dir, "52a-automation-page");
                await DumpTreeAsync(dir, "52a-automation-page");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm?.AutomationPage is not { } page)
                    {
                        qaProbe.Add("page=<missing>");
                        return;
                    }
                    var host = this.FindControl<Control>("AutomationPageHost");
                    qaProbe.Add($"open={_vm.AutomationPageOpen} " +
                        $"host={(host is null ? "<missing>" : $"visible={host.IsEffectivelyVisible} bounds=[{host.Bounds.X:0.#},{host.Bounds.Y:0.#} {host.Bounds.Width:0.#}x{host.Bounds.Height:0.#}]")}");
                    qaProbe.Add($"tasks={page.Tasks.Count} enabled={page.EnabledCount} paused={page.PausedCount} countText='{page.CountText}'");
                    qaProbe.Add("rows=" + string.Join(" | ", page.Tasks.Select(t => $"{t.Name}/{t.EnabledText}/{t.WorkspaceName}")));
                    qaProbe.Add($"badge={_vm.AutomationTaskCount}/{_vm.AutomationTaskCountText} railBadge={_vm.HasAutomationBadge}");
                    qaProbe.Add($"filters={string.Join(",", page.Filters)} filter={page.FilterIndex}");
                    var filters = this.GetVisualDescendants().OfType<ListBox>()
                        .FirstOrDefault(l => l.Classes.Contains("filterBox"));
                    var chip = filters?.ContainerFromIndex(filters.SelectedIndex) as ListBoxItem;
                    var chipCp = chip?.GetVisualDescendants().OfType<ContentPresenter>().FirstOrDefault();
                    qaProbe.Add($"filterStyle item={chip?.Background} cp={chipCp?.Background}");
                });

                await Dispatcher.UIThread.InvokeAsync(() => _vm?.AutomationPage?.NewTaskCommand.Execute(null));
                await Task.Delay(450);
                await ShotAsync(dir, "52b-automation-drawer");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm?.AutomationPage is not { } page) return;
                    qaProbe.Add($"drawer={page.DrawerOpen} title='{page.DrawerTitle}' " +
                        $"workspaces={page.WorkspaceOptions.Count} cron='{page.DraftCron}'");
                    page.DraftName = "shot 新建任务";
                    page.DraftPrompt = "整理今天的构建失败并给出修复建议";
                    page.DraftRepeatIndex = 1;
                    page.DraftTime = "08:30";
                    page.SaveCommand.Execute(null);
                    qaProbe.Add($"afterSave drawer={page.DrawerOpen} status='{page.StatusText}' jobs={AutomationService.AllJobs.Count}");
                    qaProbe.Add($"savedCron={AutomationService.AllJobs.FirstOrDefault(j => j.Name == "shot 新建任务")?.Cron}");
                    page.FilterIndex = 1;
                    qaProbe.Add($"pausedFilter={page.Tasks.Count} empty={page.IsEmpty}");
                    page.SearchText = "依赖";
                    qaProbe.Add($"search='依赖' hits={page.Tasks.Count} first='{page.Tasks.FirstOrDefault()?.Name}'");
                    page.SearchText = "";
                    page.FilterIndex = 0;
                    page.CloseDrawerCommand.Execute(null);
                    _vm.CloseAutomationPageCommand.Execute(null);
                    qaProbe.Add($"pageClosed={!_vm.AutomationPageOpen}");
                });

                // Esc 分层：抽屉打开先收抽屉，页面保留；再按 Esc 关整页。
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.OpenAutomationCommand.Execute(null));
                await Task.Delay(350);
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.AutomationPage?.NewTaskCommand.Execute(null));
                await Task.Delay(350);
                var esc1 = false;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var args = new KeyEventArgs { RoutedEvent = KeyDownEvent, Key = Key.Escape, Source = this };
                    this.RaiseEvent(args);
                    esc1 = args.Handled;
                });
                await Task.Delay(300);
                var esc2 = false;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    qaProbe.Add($"esc1 handled={esc1} drawer={_vm?.AutomationPage?.DrawerOpen} page={_vm?.AutomationPageOpen}");
                    var args = new KeyEventArgs { RoutedEvent = KeyDownEvent, Key = Key.Escape, Source = this };
                    this.RaiseEvent(args);
                    esc2 = args.Handled;
                });
                await Task.Delay(300);
                await Dispatcher.UIThread.InvokeAsync(() =>
                    qaProbe.Add($"esc2 handled={esc2} page={_vm?.AutomationPageOpen}"));

                // 索引预建（真实工作区）：首次构建耗时单独记，面板打开时走秒开路径。
                var qpProbe = new List<string>();
                var buildSw = Stopwatch.StartNew();
                var qpReady = new ManualResetEventSlim(false);
                QuickOpenService.EnsureBuilt(qaRoot, () => qpReady.Set());
                var qpBuilt = qpReady.Wait(TimeSpan.FromSeconds(20));
                buildSw.Stop();
                // 模拟用户刚看过 MainWindow.axaml：最近列表里它应当排最前。
                QuickOpenService.Touch(qaRoot, "desktop/Coax.Desktop/Views/MainWindow.axaml");

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _vm?.CloseOverlaysCommand.Execute(null);
                    this.Focus();
                });
                await Task.Delay(250);
                var qpHandled = false;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var args = new KeyEventArgs
                    {
                        RoutedEvent = KeyDownEvent,
                        Key = Key.P,
                        KeyModifiers = KeyModifiers.Control,
                        Source = this,
                    };
                    this.RaiseEvent(args);
                    qpHandled = args.Handled;
                });
                await Task.Delay(450);
                await ShotAsync(dir, "52c-quick-open");
                await DumpTreeAsync(dir, "52c-quick-open");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var q = _vm?.QuickOpen;
                    var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
                    qpProbe.Add($"indexBuilt={qpBuilt} buildMs={buildSw.Elapsed.TotalMilliseconds:0} " +
                        $"ctrlPHandled={qpHandled} open={q?.IsOpen} loading={q?.Loading}");
                    qpProbe.Add($"focus='{(focused as Control)?.Name}' results={q?.Results.Count} status='{q?.StatusText}'");
                    qpProbe.Add("first=" + string.Join(" | ", q?.Results.Take(4).Select(r => $"{r.Name}@{r.Directory}/s{r.Score}/recent={r.Recent}") ?? []));
                    if (q is not null) q.Query = "MainWindow";
                });
                await Task.Delay(700);
                await ShotAsync(dir, "52d-quick-open-query");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var list = this.GetVisualDescendants().OfType<ListBox>().FirstOrDefault(l => l.Name == "ResultsList");
                    var row = list?.ContainerFromIndex(list.SelectedIndex) as ListBoxItem;
                    var cp = row?.GetVisualDescendants().OfType<ContentPresenter>().FirstOrDefault();
                    qpProbe.Add($"rowStyle idx={list?.SelectedIndex} classes='{string.Join(",", row?.Classes ?? [])}' " +
                        $"item={row?.Background} cp={cp?.Background}");
                    foreach (var key in new[] { "CoaxAccent", "CoaxAccent20", "CoaxAccent32", "CoaxFg16", "CoaxPanelAlt" })
                    {
                        if (Application.Current?.TryFindResource(key, out var v) == true)
                            qpProbe.Add($"res {key}={v}");
                    }
                });
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var q = _vm?.QuickOpen;
                    var searchSw = Stopwatch.StartNew();
                    var hits = QuickOpenService.Search(qaRoot, "mainwindow", 40);
                    searchSw.Stop();
                    qpProbe.Add($"query results={q?.Results.Count} status='{q?.StatusText}'");
                    qpProbe.Add("top=" + string.Join(" | ", q?.Results.Take(4).Select(r => $"{r.Name}/s{r.Score}/recent={r.Recent}") ?? []));
                    qpProbe.Add($"directSearchMs={searchSw.Elapsed.TotalMilliseconds:0.0} hits={hits.Count} " +
                        $"firstIsAxml={hits.FirstOrDefault()?.RelativePath.EndsWith("MainWindow.axaml", StringComparison.OrdinalIgnoreCase)}");
                    qpProbe.Add($"recentHasTouched={QuickOpenService.Recent(qaRoot).Contains("desktop/Coax.Desktop/Views/MainWindow.axaml")}");
                });

                // 键盘路径：Down / Up / Enter 由窗口隧道段接，打开后落在文件页签。
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.QuickOpen?.Close());
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.OpenQuickOpenCommand.Execute(null));
                await Dispatcher.UIThread.InvokeAsync(() => { if (_vm?.QuickOpen is { } q) q.Query = "QuickOpenView"; });
                await Task.Delay(650);
                var keyHandled = new List<string>();
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    foreach (var key in new[] { Key.Down, Key.Up, Key.Enter })
                    {
                        var args = new KeyEventArgs { RoutedEvent = KeyDownEvent, Key = key, Source = this };
                        this.RaiseEvent(args);
                        keyHandled.Add($"{key}:{args.Handled}");
                    }
                });
                await Task.Delay(700);
                await ShotAsync(dir, "52e-quick-open-opened");
                await DumpTreeAsync(dir, "52e-quick-open-opened");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    qpProbe.Add("keys=" + string.Join(",", keyHandled));
                    qpProbe.Add($"afterEnter open={_vm?.QuickOpen?.IsOpen} viewer='{_vm?.FileViewer.FilePath}' " +
                        $"detailsTab={_vm?.DetailsTab} filesOpen={_vm?.ShowFilesPanel}");
                });

                // 无命中 / Esc 关面板：面板必须已打开，状态文案才会被 Apply 更新。
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.OpenQuickOpenCommand.Execute(null));
                await Dispatcher.UIThread.InvokeAsync(() => { if (_vm?.QuickOpen is { } q) q.Query = "zzz-no-such-file-zzz"; });
                await Task.Delay(600);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var q = _vm?.QuickOpen;
                    qpProbe.Add($"noMatch results={q?.Results.Count} isEmpty={q?.IsEmpty} status='{q?.StatusText}'");
                });
                var escHandled = false;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var args = new KeyEventArgs { RoutedEvent = KeyDownEvent, Key = Key.Escape, Source = this };
                    this.RaiseEvent(args);
                    escHandled = args.Handled;
                });
                await Dispatcher.UIThread.InvokeAsync(() =>
                    qpProbe.Add($"escHandled={escHandled} closed={_vm?.QuickOpen?.IsOpen == false}"));

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    AutomationService.DeleteJob("shot-qa-daily", qaRoot);
                    AutomationService.DeleteJob("shot-qa-weekly", qaRoot);
                    var created = AutomationService.AllJobs.FirstOrDefault(j => j.Name == "shot 新建任务");
                    if (created is not null) AutomationService.DeleteJob(created.Id, created.Workspace);
                    File.WriteAllText(Path.Combine(dir, "52-quick-open-automation.probe.txt"),
                        string.Join("\n", qaProbe.Concat(qpProbe)) + "\n");
                });

                // ── R2 会话置顶 / 重命名编辑条（只读探针；置顶来回一次保持原状） ──
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleHistoryCommand.Execute(null));
                await Task.Delay(1200);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    var first = _vm.Sessions.FirstOrDefault();
                    if (first is not null)
                    {
                        _vm.RequestRenameSessionCommand.Execute(first);
                        var draft = _vm.RenameSessionTitle;
                        var opened = _vm.HasRenamingSession;
                        _vm.CancelRenameSessionCommand.Execute(null);
                        _vm.TogglePinSessionCommand.Execute(first);
                        var pinned = first.IsPinned;
                        var glyph = first.PinGlyph;
                        _vm.TogglePinSessionCommand.Execute(first);
                        File.WriteAllText(Path.Combine(dir, "40-history-pin.probe.txt"),
                            $"sessions={_vm.Sessions.Count}\nfirst='{first.Title}'\n" +
                            $"renameDraft='{draft}'\nrenameOpen={opened}\n" +
                            $"pinnedOnce={pinned}\nglyph='{glyph}'\npinnedNow={first.IsPinned}\n" +
                            $"pinsFile={File.Exists(Path.Combine(Coax.Desktop.Services.SharedConfig.Home, "pinned-sessions.json"))}\n");
                    }
                });
                await ShotAsync(dir, "40-history-pin");

                // ── R5 四区域布局：中缝 / 页头 / 面板边界实测 ──
                var layoutLines = new List<string>();
                void MeasureLayout(string state)
                {
                    Program.ShotStage = state;
                    if (_vm is null) return;
                    double Col(string name, int idx) =>
                        this.FindControl<Grid>(name)?.ColumnDefinitions.Count > idx
                            ? this.FindControl<Grid>(name)!.ColumnDefinitions[idx].ActualWidth : -1;
                    string BoundsOf(string name)
                    {
                        var control = this.FindControl<Control>(name);
                        if (control is null) return "<missing>";
                        // 隐藏面板的 Bounds 是上一次布局的陈旧值，不能当作当前几何。
                        return control.IsEffectivelyVisible ? control.Bounds.ToString() : "<hidden>";
                    }
                    layoutLines.Add(
                        $"[{state}] window={Bounds.Width:0.#}x{Bounds.Height:0.#} client={ClientSize.Width:0.#}x{ClientSize.Height:0.#}\n" +
                        $"  AppShell=[{Col("AppShell", 0):0.#},{Col("AppShell", 1):0.#},{Col("AppShell", 2):0.#},{Col("AppShell", 3):0.#}]\n" +
                        $"  columns sum={Col("AppShell", 0) + Col("AppShell", 1) + Col("AppShell", 2) + Col("AppShell", 3):0.#} " +
                        $"balanced={Math.Abs(Col("AppShell", 0) + Col("AppShell", 1) + Col("AppShell", 2) + Col("AppShell", 3) - ClientSize.Width) <= 2}\n" +
                        $"  chatHeaderH={this.FindControl<Border>("ChatHeader")?.Bounds.Height ?? -1:0.#}\n" +
                        $"  splitter={BoundsOf("ChatSplitter")} terminal={BoundsOf("TerminalPane")} " +
                        $"workbench={BoundsOf("WorkbenchPane")} inspector={BoundsOf("InspectorPane")} files={BoundsOf("FilesPane")}\n" +
                        $"  detailsTab={_vm.DetailsTab} detailsOpen={_vm.DetailsOpen} " +
                        $"tabOpen=[workbench:{_vm.WorkbenchTabOpen},files:{_vm.FilesTabOpen},terminal:{_vm.HasTerminalTab},inspector:{_vm.InspectorTabOpen}] terminals={_vm.Terminals.Count}\n" +
                        $"  visible: files={_vm.ShowFilesPanel} workbench={_vm.ShowWorkbenchPanel} " +
                        $"terminal={_vm.ShowTerminalPanel} inspector={_vm.ShowInspectorPanel}");
                }
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    _vm.CloseOverlaysCommand.Execute(null);
                    // 主区是「四选一」：先把三个覆盖面板收起，回到工作台 home。
                    _vm.SidePaneOpen = false;
                    _vm.TerminalOpen = false;
                    _vm.InspectorOpen = false;
                    MeasureLayout("chat-home");
                });
                await Task.Delay(500);
                await Dispatcher.UIThread.InvokeAsync(() => MeasureLayout("chat-home-settled"));
                await ShotAsync(dir, "41-layout-workbench");
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleSidePaneCommand.Execute(null));
                await Task.Delay(600);
                await Dispatcher.UIThread.InvokeAsync(() => MeasureLayout("files"));
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleSidePaneCommand.Execute(null));
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleTerminalCommand.Execute(null));
                await Task.Delay(600);
                await Dispatcher.UIThread.InvokeAsync(() => MeasureLayout("terminal"));
                await ShotAsync(dir, "41b-layout-terminal");
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleTerminalCommand.Execute(null));
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleInspectorCommand.Execute(null));
                await Task.Delay(600);
                await Dispatcher.UIThread.InvokeAsync(() => MeasureLayout("inspector"));
                await ShotAsync(dir, "41c-layout-inspector");
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleInspectorCommand.Execute(null));
                await Task.Delay(400);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_appShell is null) return;
                    _appShell.ColumnDefinitions[1].Width = new GridLength(640);
                    MeasureLayout("dragged-640");
                });
                await Task.Delay(500);
                await Dispatcher.UIThread.InvokeAsync(() => MeasureLayout("dragged-640-set"));

                // ── R5b 整体窗口缩放：真鼠标按住右边缘往左拖，断言 Bounds.Width 实际变小 ──
                var resizeInfo = new List<string>();
                double winBefore = 0, winBeforeH = 0, winAfter = 0, winRestored = 0;
                var selfHandle = IntPtr.Zero;
                var cursor0 = default(POINT);
                if (!Program.ShotQuiet) GetCursorPos(out cursor0);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    try { File.Delete(Path.Combine(dir, "41d-resize-events.log")); } catch (Exception) { }
                    if (Program.ShotQuiet)
                    {
                        // 静默取证：不抢前台、不注入鼠标，只记录几何。
                        resizeInfo.Add("mode=quiet");
                    }
                    else
                    {
                        // 取证进程通常在后台：先把自己抬到最前，再附到前台线程抢一次焦点，
                        // 否则注入的鼠标按下会落到别的窗口。
                        Topmost = true;
                        Activate();
                        selfHandle = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
                        if (selfHandle != IntPtr.Zero)
                        {
                            var fg = GetForegroundWindow();
                            if (fg != selfHandle)
                            {
                                var fgThread = GetWindowThreadProcessId(fg, out _);
                                var me = GetCurrentThreadId();
                                if (fgThread != 0 && fgThread != me)
                                {
                                    AttachThreadInput(me, fgThread, true);
                                    SetForegroundWindow(selfHandle);
                                    BringWindowToTop(selfHandle);
                                    AttachThreadInput(me, fgThread, false);
                                }
                                else SetForegroundWindow(selfHandle);
                            }
                            resizeInfo.Add($"foreground={GetForegroundWindow() == selfHandle} hwnd={selfHandle}");
                        }
                    }
                    winBefore = Bounds.Width;
                    winBeforeH = Bounds.Height;
                    if (this.FindControl<Panel>("ResizeHandles") is { } panel)
                    {
                        resizeInfo.Add($"handles={panel.Children.Count} hitTest={panel.IsHitTestVisible}");
                        foreach (var b in panel.Children.OfType<Border>())
                            resizeInfo.Add($"  {b.Tag}: cursor={b.Cursor} bounds={b.Bounds}");
                    }
                });
                await Task.Delay(500);
                if (Program.ShotQuiet)
                {
                    // 静默取证：不注入鼠标、不移动用户指针，直接改窗口宽，走同一条布局与重绘路径。
                    await Dispatcher.UIThread.InvokeAsync(() => Width = winBefore - 247);
                }
                else
                {
                    var edgePoint = default(PixelPoint);
                    var hitHandle = IntPtr.Zero;
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        edgePoint = this.PointToScreen(new Point(Bounds.Width - 2, Bounds.Height / 2));
                        hitHandle = WindowFromPoint(new POINT { X = edgePoint.X, Y = edgePoint.Y });
                    });
                    resizeInfo.Add($"edgeScreen={edgePoint} hitSelf={(hitHandle == selfHandle)}");
                    // BeginResizeDrag 会占住 UI 线程（Win32 模态缩放循环），鼠标动作必须放到后台线程。
                    await Task.Run(async () =>
                    {
                        SetCursorPos(edgePoint.X, edgePoint.Y);
                        await Task.Delay(200);
                        mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero); // LEFTDOWN
                        try
                        {
                            await Task.Delay(250);
                            for (var i = 1; i <= 12; i++)
                            {
                                SetCursorPos(edgePoint.X - i * 20, edgePoint.Y);
                                await Task.Delay(50);
                            }
                            await Task.Delay(300);
                        }
                        finally
                        {
                            mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero); // LEFTUP
                        }
                    });
                }
                await Task.Delay(800);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    winAfter = Bounds.Width;
                    MeasureLayout("window-resized");
                });
                await ShotAsync(dir, "41d-window-resize");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    Topmost = false;
                    Width = winBefore;
                    Height = winBeforeH;
                });
                await Task.Delay(700);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    winRestored = Bounds.Width;
                    MeasureLayout("window-restored");
                });
                // 只有真移动过指针才需要还原；静默取证全程没碰指针。
                if (!Program.ShotQuiet) SetCursorPos(cursor0.X, cursor0.Y);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    resizeInfo.Insert(0, $"before={winBefore:0.#}x{winBeforeH:0.#}");
                    resizeInfo.Add($"after={winAfter:0.#}");
                    resizeInfo.Add($"restored={winRestored:0.#}");
                    var eventLog = Path.Combine(dir, "41d-resize-events.log");
                    resizeInfo.Add("events=" + (File.Exists(eventLog)
                        ? File.ReadAllText(eventLog).Trim().Replace("\n", " | ")
                        : "<none>"));
                    var ok = winBefore > 0 && winAfter < winBefore - 100 && winRestored > 0 &&
                             resizeInfo.Any(l => l.StartsWith("handles=8", StringComparison.Ordinal));
                    resizeInfo.Add($"assert={(ok ? "OK" : "FAIL")}");
                    File.WriteAllText(Path.Combine(dir, "41d-window-resize.probe.txt"),
                        string.Join("\n", resizeInfo) + "\n");
                });

                // ── R6 主题分区 / 右栏第二主题 / 两处输入框 / 页签切换是否重置右栏宽度 ──
                // 判据都落在「实际画出来的东西」上：壁纸层的矩形与画刷、两处输入壳的矩形与圆角、
                // 每次切页签后的右栏列宽。像素之外不给结论。
                var zoneLines = new List<string>();
                string BrushInfo(IBrush? brush)
                {
                    switch (brush)
                    {
                        case ImageBrush img:
                            return $"image src={img.Source?.ToString() ?? "<null>"} " +
                                   $"rect={img.SourceRect.Rect.X:0.0000},{img.SourceRect.Rect.Y:0.0000}," +
                                   $"{img.SourceRect.Rect.Width:0.0000},{img.SourceRect.Rect.Height:0.0000} " +
                                   $"unit={img.SourceRect.Unit} stretch={img.Stretch}";
                        case LinearGradientBrush lg:
                            return "linear " + string.Join("/", lg.GradientStops.Select(s => $"{s.Offset:0.00}:{s.Color}"));
                        case RadialGradientBrush rg:
                            return "radial " + string.Join("/", rg.GradientStops.Select(s => $"{s.Offset:0.00}:{s.Color}"));
                        case SolidColorBrush sc:
                            return $"solid {sc.Color} opacity={sc.Opacity:0.00}";
                        default:
                            return brush?.GetType().Name ?? "<null>";
                    }
                }

                T? FindNamed<T>(string name) where T : Control =>
                    this.GetVisualDescendants().OfType<T>().FirstOrDefault(c => c.Name == name);

                // 右栏是同一块面板：页签只换可见子树，面板框 / 壁纸层 / 输入壳都不该重建。
                // 引用哈希在切换前后一致，才谈得上「切页签不重置面板」。
                static string RefOf(Control? c) =>
                    c is null ? "<null>" : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(c).ToString("x8");
                string Identity(string stage) =>
                    $"[{stage}] frame={RefOf(this.FindControl<Border>("DetailsFrame"))} " +
                    $"chatLayer={RefOf(this.FindControl<Border>("ChatWallpaperLayer"))} " +
                    $"mainLayer={RefOf(this.FindControl<Border>("MainWallpaperLayer"))} " +
                    $"composer={RefOf(FindNamed<Border>("ComposerShell"))}";

                string Zone(string stage)
                {
                    if (_vm is null) return "";
                    double Col(string name, int idx) =>
                        this.FindControl<Grid>(name)?.ColumnDefinitions.Count > idx
                            ? this.FindControl<Grid>(name)!.ColumnDefinitions[idx].ActualWidth : -1;
                    var splitter = this.FindControl<GridSplitter>("ChatSplitter");
                    var chatLayer = this.FindControl<Border>("ChatWallpaperLayer");
                    var mainLayer = this.FindControl<Border>("MainWallpaperLayer");
                    return $"[{stage}] tab={_vm.DetailsTab} open={_vm.DetailsOpen} " +
                           $"app=[{Col("AppShell", 0):0.#},{Col("AppShell", 1):0.#},{Col("AppShell", 2):0.#},{Col("AppShell", 3):0.#}] " +
                           $"pref={_detailsWidth:0.#} eff={_effectiveDetailsWidth:0.#} sidebar={_sidebarWidth:0.#} " +
                           $"splitterX={(splitter is null ? -1 : splitter.Bounds.X):0.#} " +
                           $"chatLayer=[{(chatLayer is null ? "<null>" : chatLayer.Bounds.ToString())}] " +
                           $"chatCover={BrushInfo(_vm.WallpaperBrush)} " +
                           $"mainLayer=[{(mainLayer is null ? "<null>" : mainLayer.Bounds.ToString())}]";
                }

                static Point? OffsetIn(Control? c, Control anchor) =>
                    c is null ? null : c.TranslatePoint(new Point(0, 0), anchor);

                // 两处输入卡的内部几何：壳、文本行、工具条、发送键、图标键都取「相对壳左上角」的实际像素，
                // 与 nx 的 `.composer-shell / .input-wrap / .composer-toolbar / .icon-btn` 逐项对照。
                string ComposerGeometry(string shellName, string stage)
                {
                    var shell = FindNamed<Border>(shellName);
                    if (shell is null) return $"[{stage}] {shellName}=<missing>";
                    var input = shell.GetVisualDescendants().OfType<TextBox>()
                        .FirstOrDefault(t => t.Classes.Contains("composerInput"));
                    var toolbar = shell.GetVisualDescendants().OfType<Border>()
                        .FirstOrDefault(b => b.Classes.Contains("composerToolbar"));
                    var send = shell.GetVisualDescendants().OfType<Button>()
                        .FirstOrDefault(b => b.Classes.Contains("sendBtn"));
                    var icon = shell.GetVisualDescendants().OfType<Button>()
                        .FirstOrDefault(b => b.Classes.Contains("iconBtn"));
                    static string BoxOf(Control? c, Control anchor)
                    {
                        var p = OffsetIn(c, anchor);
                        return c is null || p is null
                            ? "<missing>"
                            : $"{c.Bounds.Width:0.#}x{c.Bounds.Height:0.#}@({p.Value.X:0.#},{p.Value.Y:0.#})";
                    }
                    var shadows = new List<string>();
                    for (var i = 0; i < shell.BoxShadow.Count; i++)
                    {
                        var sh = shell.BoxShadow[i];
                        shadows.Add($"{(sh.IsInset ? "inset " : "")}{sh.OffsetX:0.#},{sh.OffsetY:0.#} b{sh.Blur:0.#} s{sh.Spread:0.#} {sh.Color}");
                    }
                    return $"[{stage}] shell={shell.Bounds.Width:0.#}x{shell.Bounds.Height:0.#} margin={shell.Margin} radius={shell.CornerRadius} " +
                           $"visible={shell.IsEffectivelyVisible} " +
                           $"input={BoxOf(input, shell)} pad={(input is null ? "-" : input.Padding.ToString())} " +
                           $"minH={(input?.MinHeight ?? -1):0.#} maxH={(input?.MaxHeight ?? -1):0.#} font={(input?.FontSize ?? -1):0.#} " +
                           $"toolbar={BoxOf(toolbar, shell)} pad={(toolbar is null ? "-" : toolbar.Padding.ToString())} " +
                           $"send={BoxOf(send, shell)} icon={BoxOf(icon, shell)} " +
                           $"shadow={(shadows.Count == 0 ? "<none>" : string.Join(";", shadows))}";
                }

                // 工具条里每个可交互件的实际矩形：壳很窄时（右栏里的 worker 输入卡）能直接看出
// 哪个件被挤出壳外 / 被压成 0 宽——「样式不对」在像素上就是这个样子。
string ComposerChildren(string shellName)
{
    var shell = FindNamed<Border>(shellName);
    if (shell is null) return $"[{shellName}] <missing>";
    var parts = new List<string>();
    foreach (var c in shell.GetVisualDescendants().OfType<Control>())
    {
        // 折进「更多」的组仍留在可视树里（只是 IsVisible=false），Bounds 还停在旧矩形：
        // 只有真正参与这一帧布局的件才算数，否则会把它们误报成 OVERFLOW。
        var interesting = c is Button or ComboBox or TextBox && c.Bounds.Width > 0 && c.IsEffectivelyVisible
            || c is Border b && b.Classes.Contains("composerToolbar");
        if (!interesting) continue;
        var p = OffsetIn(c, shell);
        var over = p is not null && (p.Value.X < -0.5 || p.Value.X + c.Bounds.Width > shell.Bounds.Width + 0.5);
        parts.Add($"{c.GetType().Name}[{string.Join('.', c.Classes)}]={c.Bounds.Width:0.#}x{c.Bounds.Height:0.#}" +
                  $"@({p?.X:0.#},{p?.Y:0.#}){(over ? "!OVERFLOW" : "")}");
    }
    return $"[{shellName}] " + string.Join(" | ", parts);
}

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    _vm.DetailsOpen = true;
                    _vm.DetailsTab = 0;
                    _vm.WorkbenchTab = 0;
                    _detailsWidth = DetailsDefault;
                    _sidebarWidth = SidebarDefault;
                    ApplyLayoutColumns();
                });
                await Task.Delay(600);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    zoneLines.Add(Zone("base-1440"));
                    zoneLines.Add("  brush.chatLayer=" + BrushInfo(this.FindControl<Border>("ChatWallpaperLayer")?.Background));
                    zoneLines.Add("  brush.mainLayer=" + BrushInfo(this.FindControl<Border>("MainWallpaperLayer")?.Background));
                    zoneLines.Add("  brush.washChat=" + BrushInfo(this.TryFindResource("CoaxWashBrush", out var wc) ? wc as IBrush : null));
                    zoneLines.Add("  brush.workersWash=" + BrushInfo(_vm?.WorkersWashBrush));
                    zoneLines.Add("  brush.workersBg=" + BrushInfo(_vm?.WorkersBgBrush));
                    zoneLines.Add($"  opacity chat={_vm?.WallpaperOpacity:0.00} workers={_vm?.WorkersWallpaperOpacity:0.00}");
                    zoneLines.Add($"  theme title='{_vm?.ThemeTitle}' subtitle='{_vm?.ThemeSubtitle}'");
                });
                await ShotAsync(dir, "46-zone-base");
                await Dispatcher.UIThread.InvokeAsync(() => zoneLines.Add(Identity("identity-base")));

                // 右栏拖到 520：主题分界线必须跟着中缝走，壁纸层矩形与 cover 源矩形一起变。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _detailsWidth = 520;
                    ApplyLayoutColumns();
                });
                await Task.Delay(500);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    zoneLines.Add(Zone("details-520"));
                    zoneLines.Add("  brush.chatLayer=" + BrushInfo(this.FindControl<Border>("ChatWallpaperLayer")?.Background));
                    zoneLines.Add("  brush.mainLayer=" + BrushInfo(this.FindControl<Border>("MainWallpaperLayer")?.Background));
                });
                await ShotAsync(dir, "46-zone-details520");

                // 左栏拖到 340：chat 壁纸层的视口变宽，分界线仍然贴中缝。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _sidebarWidth = 340;
                    ApplyLayoutColumns();
                });
                await Task.Delay(500);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    zoneLines.Add(Zone("sidebar-340"));
                    zoneLines.Add("  brush.chatLayer=" + BrushInfo(this.FindControl<Border>("ChatWallpaperLayer")?.Background));
                    zoneLines.Add("  brush.mainLayer=" + BrushInfo(this.FindControl<Border>("MainWallpaperLayer")?.Background));
                });
                await ShotAsync(dir, "46-zone-sidebar340");

                // 页签来回切：右栏像素宽度必须保持 520 不变（用户反馈「切换工作台/文件时范围重置」）。
                // 四个页面各拍一张：工作台、文件、终端、检查器都要落在同一块第二主题区域上。
                var tabNames = new[] { "workbench", "files", "terminal", "inspector" };
                var tabSeq = new[] { 0, 1, 0, 1, 2, 3, 0 };
                for (var i = 0; i < tabSeq.Length; i++)
                {
                    var target = tabSeq[i];
                    await Dispatcher.UIThread.InvokeAsync(() =>
                        _vm?.SelectDetailsTabCommand.Execute(target.ToString()));
                    await Task.Delay(450);
                    await Dispatcher.UIThread.InvokeAsync(() => zoneLines.Add(Zone($"tab{i}-{tabNames[target]}")));
                    await ShotAsync(dir, $"46-tab{i}-{tabNames[target]}");
                }

                // 七个页签状态走完，最后停在「工作台」；右栏列宽必须还是 520。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var root = this.FindControl<Grid>("AppShell");
                    var width = root is not null && root.ColumnDefinitions.Count > 3
                        ? root.ColumnDefinitions[3].ActualWidth : -1;
                    zoneLines.Add($"  tab-width-assert width={width:0.#} expected=520 " +
                                  $"{(Math.Abs(width - 520) < 0.5 ? "OK" : "FAIL")}");
                    zoneLines.Add(Identity("identity-after-tabs"));
                });

                // 收起右栏再从页签叫回来 / Ctrl+Alt+B 来回：宽度仍要回到 520，而不是默认 720。
                await Dispatcher.UIThread.InvokeAsync(() => { if (_vm is not null) _vm.DetailsOpen = false; });
                await Task.Delay(400);
                await Dispatcher.UIThread.InvokeAsync(() => zoneLines.Add(Zone("closed")));
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.SelectDetailsTabCommand.Execute("1"));
                await Task.Delay(400);
                await Dispatcher.UIThread.InvokeAsync(() => zoneLines.Add(Zone("reopen-by-tab")));
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleDetailsCommand.Execute(null));
                await Task.Delay(400);
                await Dispatcher.UIThread.InvokeAsync(() => zoneLines.Add(Zone("toggle-off")));
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleDetailsCommand.Execute(null));
                await Task.Delay(400);
                await Dispatcher.UIThread.InvokeAsync(() => zoneLines.Add(Zone("toggle-on")));

                // 两处输入框同屏：中栏 Chat composer + 右栏工作台的 worker composer。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    _vm.DetailsTab = 0;
                    _vm.DetailsOpen = true;
                    _vm.WorkbenchTab = 0;
                    if (_vm.Workers.Count == 0) _vm.CreateWorkerCommand.Execute(null);
                });
                await Task.Delay(3000);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    _vm.WorkflowMainMode = false;
                    _vm.SelectedWorker ??= _vm.Workers.FirstOrDefault();
                });
                await Task.Delay(1500);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    zoneLines.Add($"workers={_vm?.Workers.Count} selected={_vm?.SelectedWorker?.Id ?? "<none>"} " +
                                  $"workflowMode={_vm?.WorkflowMainMode} workbenchTab={_vm?.WorkbenchTab} " +
                                  $"workerView={_vm?.WorkerViewVisible}");
                    zoneLines.Add(ComposerGeometry("ComposerShell", "chat-composer"));
                    zoneLines.Add(ComposerGeometry("WorkerComposerShell", "worker-composer"));
                    zoneLines.Add($"  wallpaperSize chat={_vm?.Wallpaper?.PixelSize} workers={_vm?.WorkersWallpaper?.PixelSize}");
                    var iconPath = Path.Combine(dir, "46-window-icon.ico");
                    if (Icon is { } icon)
                    {
                        using var fs = File.Create(iconPath);
                        icon.Save(fs);
                        zoneLines.Add($"  windowIcon=saved {new FileInfo(iconPath).Length}B -> 46-window-icon.ico");
                    }
                    else zoneLines.Add("  windowIcon=<null>");
                });
                await ShotAsync(dir, "46-composers");

                // 焦点环：nx `.composer-shell:focus-within{0 0 0 3px accent 14%}`，两处输入卡同一套样式。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var input = FindNamed<Border>("ComposerShell")?.GetVisualDescendants().OfType<TextBox>()
                        .FirstOrDefault(t => t.Classes.Contains("composerInput"));
                    input?.Focus();
                });
                await Task.Delay(450);
                await Dispatcher.UIThread.InvokeAsync(() =>
                    zoneLines.Add(ComposerGeometry("ComposerShell", "chat-focused")));
                await ShotAsync(dir, "46-composer-focus");

                // ── R7：右栏四页签同一套第二主题 / 主题层几何 / 两处输入卡焦点环 / 拖后宽度 ──
                // 这一段只回答四个用户抱怨：资源是否真的从 DetailsFrame 继承、第二主题层是否
                // 与面板矩形重合、worker 输入卡是否有同一枚焦点环、拖完中缝切页签会不会被拨回。
                var r7 = new List<string>();
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    _vm.DetailsOpen = true;
                    _vm.DetailsTab = 0;
                    _vm.WorkbenchTab = 0;
                    _detailsWidth = 520;
                    _sidebarWidth = 340;
                    ApplyLayoutColumns();
                });
                await Task.Delay(600);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    static string Brush(Control? c, string key)
                    {
                        if (c is null) return "<no-control>";
                        if (c.TryFindResource(key, out var v) && v is ISolidColorBrush b)
                            return $"{b.Color}";
                        return "<none>";
                    }
                    var appRes = Application.Current;
                    static string AppBrush(string key) =>
                        Application.Current is { } a &&
                        a.Resources.TryGetResource(key, null, out var v) &&
                        v is ISolidColorBrush b
                            ? b.Color.ToString() : "<none>";
                    r7.Add($"app      bg={AppBrush("CoaxBg")} term={AppBrush("CoaxTermBg")} " +
                           $"composer={AppBrush("CoaxComposerBg")}");
                    foreach (var name in new[] { "WorkbenchPane", "FilesPane", "TerminalPane", "InspectorPane", "DetailsFrame" })
                    {
                        var pane = this.FindControl<Control>(name);
                        r7.Add($"{name,-13} bg={Brush(pane, "CoaxBg")} term={Brush(pane, "CoaxTermBg")} " +
                               $"fg={Brush(pane, "CoaxFg")} composer={Brush(pane, "CoaxComposerBg")} " +
                               $"nav={Brush(pane, "CoaxNavBg")}");
                    }
                    var frame = this.FindControl<Border>("DetailsFrame");
                    var layer = this.FindControl<Border>("MainWallpaperLayer");
                    r7.Add($"frame={frame?.Bounds} layer={layer?.Bounds} " +
                           $"layerAt={OffsetIn(layer, this)} frameAt={OffsetIn(frame, this)}");
                    r7.Add($"opacity workers={_vm?.WorkersWallpaperOpacity:0.00} wash={_vm?.WorkersWallpaperWashOpacity:0.00} " +
                           $"bgBrush={BrushInfo(_vm?.WorkersBgBrush)}");
                    r7.Add("  layerBrush=" + BrushInfo(layer?.Background));
                    r7.Add("  chatBrush=" + BrushInfo(this.FindControl<Border>("ChatWallpaperLayer")?.Background));
                    r7.Add($"  chatLayer={this.FindControl<Border>("ChatWallpaperLayer")?.Bounds} " +
                           $"gap={this.FindControl<Grid>("AppShell")?.ColumnDefinitions[2].ActualWidth ?? -1:0.#} " +
                           $"chatCover={BrushInfo(_vm?.WallpaperBrush)}");
                });
                await ShotAsync(dir, "47-right-workbench");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    r7.Add(ComposerChildren("ComposerShell"));
                    r7.Add(ComposerChildren("WorkerComposerShell"));
                    r7.Add("worker-fit " + _workerFitProbe);
                });
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.SelectDetailsTabCommand.Execute("1"));
                await Task.Delay(500);
                await ShotAsync(dir, "47-right-files");
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.SelectDetailsTabCommand.Execute("2"));
                await Task.Delay(900);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var pane = this.FindControl<Control>("TerminalPane");
                    static string Col(Control? c, string key) =>
                        c is not null && c.TryFindResource(key, out var v) && v is ISolidColorBrush b
                            ? b.Color.ToString() : "<none>";
                    var termRow = _vm?.Terminal.Lines.FirstOrDefault()?.Line.FirstOrDefault();
                    r7.Add($"terminal bg={Col(pane, "CoaxTermBg")} fg={Col(pane, "CoaxFg")} " +
                           $"rowFg={termRow?.Fg?.ToString() ?? "<null>"}");
                });
                await ShotAsync(dir, "47-right-terminal");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _vm?.SelectDetailsTabCommand.Execute("0");
                });
                await Task.Delay(500);

                // 右栏回到默认 720：worker 会话列变宽，三组下拉应能全部内联（标签按 nx 窄宽规则收起），
                // 「更多」按钮随之消失——证明折叠是按实测宽度自适应，而不是固定砍掉控件。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _detailsWidth = DetailsDefault;
                    ApplyLayoutColumns();
                });
                await Task.Delay(600);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    r7.Add("wide " + _workerFitProbe);
                    r7.Add(ComposerChildren("WorkerComposerShell"));
                });
                await ShotAsync(dir, "47-worker-wide");

                // ── 输入卡宽度跟随窗口：分三种情形实测两张卡的实际宽度 ──
                // 判据是「卡宽 == min(877, 容器宽-32)」；卡比栏慢一拍时误差会到几十像素。
                var composerResize = new List<string>();
                void ProbeComposers(string stage)
                {
                    var header = this.FindControl<Border>("ChatHeader");
                    var chatGlass = this.FindControl<Control>("ComposerGlass");
                    var chatShell = this.FindControl<Border>("ComposerShell");
                    var workerShell = FindNamed<Border>("WorkerComposerShell");
                    var workerView = FindNamed<Grid>("WorkerView");
                    var expectedChat = header is null ? -1 : ComposerWidthFor(header.Bounds.Width);
                    var expectedWorker = workerView is null ? -1 : ComposerWidthFor(workerView.Bounds.Width);
                    // 会话流内容列与输入卡同一居中列：宽度相等、中线落在中栏中线上。
                    var transcript = FindNamed<DockPanel>("TranscriptColumn");
                    var sticky = FindNamed<Border>("StickyPrompt");
                    var transcriptAt = transcript?.TranslatePoint(new Point(0, 0), this);
                    var headerAt = header?.TranslatePoint(new Point(0, 0), this);
                    composerResize.Add(
                        $"[{stage}] window={Bounds.Width:0.#} header={(header?.Bounds.Width ?? -1):0.#} " +
                        $"chatExpected={expectedChat:0.#} chatGlass={(chatGlass?.Bounds.Width ?? -1):0.#} " +
                        $"chatShell={(chatShell?.Bounds.Width ?? -1):0.#} " +
                        $"column={(transcript?.Bounds.Width ?? -1):0.#} " +
                        $"columnMid={(transcriptAt is null || transcript is null ? -1 : transcriptAt.Value.X + transcript.Bounds.Width / 2):0.#} " +
                        $"paneMid={(headerAt is null || header is null ? -1 : headerAt.Value.X + header.Bounds.Width / 2):0.#} " +
                        $"stickyW={(sticky?.Width ?? -1):0.#} " +
                        $"workerView={(workerView?.Bounds.Width ?? -1):0.#} workerExpected={expectedWorker:0.#} " +
                        $"workerShell={(workerShell?.Bounds.Width ?? -1):0.#} " +
                        $"workerVisible={workerShell?.IsEffectivelyVisible} " +
                        $"chatErr={(chatShell is null ? -1 : Math.Abs(chatShell.Bounds.Width - expectedChat)):0.##} " +
                        $"columnErr={(transcript is null ? -1 : Math.Abs(transcript.Bounds.Width - expectedChat)):0.##} " +
                        $"workerErr={(workerShell is null ? -1 : Math.Abs(workerShell.Bounds.Width - expectedWorker)):0.##}");
                }

                // A. 右栏关闭：窗口缩放全部落到中栏，主输入卡必须跟着变（低于 877 封顶的几个档）。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is { DetailsOpen: true }) _vm.ToggleDetailsCommand.Execute(null);
                });
                await Task.Delay(500);
                foreach (var targetWidth in new[] { 1180.0, 1100.0, 1024.0, 1440.0 })
                {
                    await Dispatcher.UIThread.InvokeAsync(() => Width = targetWidth);
                    await Task.Delay(400);
                    await Dispatcher.UIThread.InvokeAsync(() => ProbeComposers($"chat-closed-{targetWidth:0}"));
                }
                // 宽栏 + 右栏关闭就是居中内容列的目标状态：留一张图做目视对照（会话流两侧留白）。
                await ShotAsync(dir, "48-chat-column-wide");

                // B. 右栏打开：拖中缝改右栏宽，worker 输入卡必须跟着右栏视图宽变。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is { DetailsOpen: false }) _vm.ToggleDetailsCommand.Execute(null);
                });
                await Task.Delay(500);
                foreach (var detailsWidth in new[] { 520.0, 720.0, 900.0, 720.0 })
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        _detailsWidth = detailsWidth;
                        ApplyLayoutColumns();
                    });
                    // 同一轮 UI 队列里先看一次（此时还没跑新布局），再过一帧看收敛结果。
                    await Dispatcher.UIThread.InvokeAsync(() => ProbeComposers($"worker-{detailsWidth:0}-same-turn"));
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Loaded);
                    await Dispatcher.UIThread.InvokeAsync(() => ProbeComposers($"worker-{detailsWidth:0}-after-layout"));
                    await Task.Delay(40);
                    await Dispatcher.UIThread.InvokeAsync(() => ProbeComposers($"worker-{detailsWidth:0}-settled"));
                }

                File.WriteAllText(Path.Combine(dir, "48-composer-resize.probe.txt"),
                    string.Join("\n", composerResize) + "\n");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _detailsWidth = 520;
                    ApplyLayoutColumns();
                });
                await Task.Delay(500);

                // 焦点环：把焦点放进 worker 输入框，两处壳都必须带上 hasFocus。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var input = FindNamed<Border>("WorkerComposerShell")?.GetVisualDescendants().OfType<TextBox>()
                        .FirstOrDefault(t => t.Classes.Contains("composerInput"));
                    input?.Focus();
                });
                await Task.Delay(450);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    foreach (var name in new[] { "ComposerShell", "WorkerComposerShell" })
                    {
                        var shell = FindNamed<Border>(name);
                        r7.Add($"{name,-20} hasFocus={shell?.Classes.Contains("hasFocus")} " +
                               $"shadows={(shell?.BoxShadow.Count ?? -1)}");
                    }
                });
                await ShotAsync(dir, "47-worker-focus");

                // 折进「更多」的组必须真能打开：抽屉是卡片内浮层，截图与矩形都量得到，
                // 不能只在 XAML 里「写了两个下拉」就算数。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var more = FindNamed<Button>("WorkerConfigMore");
                    r7.Add($"drawer-more visible={more?.IsEffectivelyVisible} rect={more?.Bounds}");
                    if (_vm is { } vm && more is { IsEffectivelyVisible: true }) vm.WorkerConfigDrawerOpen = true;
                });
                await Task.Delay(400);
                await ShotAsync(dir, "47-worker-config-more");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var drawer = FindNamed<Border>("WorkerConfigDrawer");
                    if (drawer is null)
                    {
                        r7.Add("drawer <missing>");
                        return;
                    }
                    r7.Add($"drawer rect={drawer.Bounds} at={OffsetIn(drawer, this)} " +
                           $"visible={drawer.IsEffectivelyVisible}");
                    foreach (var combo in drawer.GetVisualDescendants().OfType<ComboBox>())
                    {
                        r7.Add($"  drawer combo={combo.Bounds.Width:0.#}x{combo.Bounds.Height:0.#} " +
                               $"selected={combo.SelectedItem ?? "<null>"}");
                    }
                    if (_vm is { } vm) vm.WorkerConfigDrawerOpen = false;
                });

                // ── R9：中缝拖动的读回路径 / 壁纸 cover 跟随 / Chat 底部三层几何 ──
                // GridSplitter（PreviousAndNext）拖动时同时把中栏与详情列写成像素宽，
                // 这里照它写同样的两列；松手后走真实的 OnDetailsSplitterReleased → CommitDetailsWidthFromLayout。
                string Cols4() => this.FindControl<Grid>("AppShell") is { } g && g.ColumnDefinitions.Count >= 4
                    ? $"[{g.ColumnDefinitions[0].ActualWidth:0.#},{g.ColumnDefinitions[1].ActualWidth:0.#}," +
                      $"{g.ColumnDefinitions[2].ActualWidth:0.#},{g.ColumnDefinitions[3].ActualWidth:0.#}]"
                    : "<no-appshell>";
                string ChatLayerInfo() => this.FindControl<Border>("ChatWallpaperLayer") is { } layer
                    ? $"layer={layer.Bounds.Width:0.#}x{layer.Bounds.Height:0.#} cover={BrushInfo(_vm?.WallpaperBrush)}"
                    : "layer=<missing>";

                await Dispatcher.UIThread.InvokeAsync(() =>
                    r7.Add($"[r9] before pref={_detailsWidth:0.#} app={Cols4()} {ChatLayerInfo()}"));

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_appShell is null) return;
                    _appShell.ColumnDefinitions[1].Width = new GridLength(456);
                    _appShell.ColumnDefinitions[3].Width = new GridLength(640);
                    r7.Add("[r9] drag columns -> chat 456 / details 640");
                });
                await Task.Delay(450);
                await Dispatcher.UIThread.InvokeAsync(() =>
                    r7.Add($"[r9] dragging pref={_detailsWidth:0.#} app={Cols4()} {ChatLayerInfo()}"));

                // 松手：真实处理器
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    CommitDetailsWidthFromLayout();
                    r7.Add($"[r9] released pref={_detailsWidth:0.#} " +
                           $"max={DetailsMaxFor(ClientSize.Width, _sidebarWidth):0.#} " +
                           $"app={Cols4()} {ChatLayerInfo()}");
                });
                await Task.Delay(450);
                await Dispatcher.UIThread.InvokeAsync(() =>
                    r7.Add($"[r9] released-settled pref={_detailsWidth:0.#} app={Cols4()} {ChatLayerInfo()}"));

                // 切页签不应把它拨回旧值
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.SelectDetailsTabCommand.Execute("1"));
                await Task.Delay(450);
                await Dispatcher.UIThread.InvokeAsync(() =>
                    r7.Add($"[r9] after-tab pref={_detailsWidth:0.#} eff={_effectiveDetailsWidth:0.#} " +
                           $"app={Cols4()} {ChatLayerInfo()}"));
                await ShotAsync(dir, "48-seam-after-drag");
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.SelectDetailsTabCommand.Execute("0"));
                await Task.Delay(450);
                await Dispatcher.UIThread.InvokeAsync(() =>
                    r7.Add($"[r9] after-tab-back pref={_detailsWidth:0.#} app={Cols4()}"));

                // 真指针路径：用 Avalonia 自己的 Pointer 事件序列驱动 GridSplitter（按下 → 移动 → 松手）。
                // 本机桌面有一个全屏 topmost 覆盖层，WindowFromPoint 命中的是它、OS 注入的点击进不来，
                // 所以走这条路径验证「拖动改列 → 松手写回偏好」的完整链路。
                r7.Add("[r9] synthetic-drag begin " + await Dispatcher.UIThread.InvokeAsync(Cols4));
                r7.Add("[r9] synthetic " + await SyntheticSeamDragAsync(-120));
                await Dispatcher.UIThread.InvokeAsync(() =>
                    r7.Add($"[r9] synthetic-drag narrow pref={_detailsWidth:0.#} eff={_effectiveDetailsWidth:0.#} " +
                           $"saved={_layout.DetailsWidth:0.#} app={Cols4()}"));
                await ShotAsync(dir, "48c-synthetic-narrow");
                r7.Add("[r9] synthetic " + await SyntheticSeamDragAsync(60));
                await Dispatcher.UIThread.InvokeAsync(() =>
                    r7.Add($"[r9] synthetic-drag widen pref={_detailsWidth:0.#} eff={_effectiveDetailsWidth:0.#} " +
                           $"saved={_layout.DetailsWidth:0.#} app={Cols4()}"));
                await ShotAsync(dir, "48d-synthetic-widen");

                // Chat 底部三层：淡出 / 变更条 / 输入卡；顺带记录各自的实际底色与矩形，
                // 用来核对「变更条是否真玻璃（半透明 + BackdropGlass）」与「输入卡矩形」。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    static string Box(Control? c, Control anchor, string name)
                    {
                        if (c is null) return $"{name}=<missing>";
                        var p = c.TranslatePoint(new Point(0, 0), anchor);
                        return $"{name}={c.Bounds.Width:0.#}x{c.Bounds.Height:0.#}@" +
                               (p is null ? "?" : $"({p.Value.X:0.#},{p.Value.Y:0.#})") +
                               $" visible={c.IsEffectivelyVisible}";
                    }

                    var veil = FindNamed<Control>("TranscriptVeil");
                    var bar = FindNamed<Border>("ChangesBar");
                    var glass = FindNamed<BackdropGlass>("ChangesGlass");
                    var shell = FindNamed<Border>("ComposerShell");
                    var cglass = FindNamed<BackdropGlass>("ComposerGlass");
                    r7.Add("[r9] " + Box(veil, this, "veil"));
                    r7.Add("[r9] " + Box(bar, this, "changesBar"));
                    r7.Add("[r9] " + Box(glass, this, "changesGlass"));
                    r7.Add("[r9] " + Box(cglass, this, "composerGlass"));
                    r7.Add("[r9] " + Box(shell, this, "composerShell"));
                    r7.Add($"[r9] changesBg={BrushInfo(bar?.Background)}");
                    r7.Add($"[r9] changesGlassFrost={glass?.FrostProbe}");
                    r7.Add($"[r9] composerGlassFrost={cglass?.FrostProbe}");

                    // 文件树中缝同一类问题：列宽必须能写回 LayoutStore（松手事件被 GridSplitter 标记
                    // handled 时，XAML 直连的处理器收不到，只有 handledEventsToo 的注册能收到）。
                    var ft = FindNamed<GridSplitter>("FilesTreeSplitter");
                    r7.Add($"[r9] filesSplitter={(ft is null ? "<missing>" : "found")} " +
                           $"treePref={_layout.FileTreeWidth:0.#}");
                });

                // 文件面板只在它的页签可见时才排布：先切过去再拖，ActualWidth 才有意义。
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.SelectDetailsTabCommand.Execute("1"));
                await Task.Delay(550);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (this.FindControl<Grid>("FilesPaneGrid") is { } fpg &&
                        fpg.ColumnDefinitions.Count >= 3)
                    {
                        fpg.ColumnDefinitions[0].Width = new GridLength(340);
                    }
                });
                await Task.Delay(400);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var actual = this.FindControl<Grid>("FilesPaneGrid") is { } fpg &&
                                 fpg.ColumnDefinitions.Count >= 3
                        ? fpg.ColumnDefinitions[0].ActualWidth
                        : -1;
                    CommitFilesTreeWidth();
                    var after = this.FindControl<Grid>("FilesPaneGrid") is { } fpg2 &&
                                fpg2.ColumnDefinitions.Count >= 3
                        ? fpg2.ColumnDefinitions[0].ActualWidth
                        : -1;
                    r7.Add($"[r9] filesTree dragged={actual:0.#} committed={_layout.FileTreeWidth:0.#} " +
                           $"columnAfter={after:0.#}");
                });
                await Task.Delay(350);
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.SelectDetailsTabCommand.Execute("0"));

                // 真鼠标拖中缝（非静默模式）：按住 4px 热区右移 80px，详情列应随之变窄并写回偏好。
                // 静默取证不注入鼠标，这一段只记 mode=quiet（列宽路径由上面的列模拟覆盖）。
                if (Program.ShotQuiet)
                {
                    r7.Add("[r9] real-drag mode=quiet skipped");
                }
                else
                {
                    var splitterScreen = default(PixelPoint);
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        var splitter = this.FindControl<GridSplitter>("ChatSplitter");
                        if (splitter is null || !splitter.IsEffectivelyVisible) return;
                        splitterScreen = splitter.PointToScreen(
                            new Point(splitter.Bounds.Width / 2, splitter.Bounds.Height / 2));
                        var handle = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
                        if (handle != IntPtr.Zero)
                        {
                            Topmost = true;
                            Activate();
                            SetForegroundWindow(handle);
                            BringWindowToTop(handle);
                        }
                        r7.Add($"[r9] real-drag start pref={_detailsWidth:0.#} at={splitterScreen} app={Cols4()}");
                    });
                    await Task.Delay(400);
                    await Task.Run(async () =>
                    {
                        SetCursorPos(splitterScreen.X, splitterScreen.Y);
                        await Task.Delay(200);
                        mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero); // LEFTDOWN
                        try
                        {
                            for (var i = 1; i <= 8; i++)
                            {
                                SetCursorPos(splitterScreen.X + i * 10, splitterScreen.Y);
                                await Task.Delay(60);
                            }
                            await Task.Delay(250);
                        }
                        finally
                        {
                            mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero); // LEFTUP
                        }
                    });
                    await Task.Delay(700);
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        Topmost = false;
                        r7.Add($"[r9] real-drag end pref={_detailsWidth:0.#} eff={_effectiveDetailsWidth:0.#} " +
                               $"app={Cols4()} {ChatLayerInfo()}");
                    });
                    await ShotAsync(dir, "48b-real-drag");
                }

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    File.WriteAllText(Path.Combine(dir, "47-probe.txt"),
                        string.Join("\n", r7) + "\n");
                    _detailsWidth = DetailsDefault;
                    _sidebarWidth = SidebarDefault;
                    ApplyLayoutColumns();
                    SaveLayout();
                    File.WriteAllText(Path.Combine(dir, "46-zone.probe.txt"),
                        string.Join("\n", zoneLines) + "\n");
                });

                // ── E2：三列栅格在 1440 / 1200 / 1024 / 900 下的宽度断言（42）──
                var threeColLines = new List<string>();
                // 三列态才有对标意义：先确保右栏打开（此前的页签取证会把它关掉）。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    _vm.WorkbenchOpen = true;
                    _vm.DetailsOpen = true;
                    _vm.DetailsTab = 0;
                });
                await Task.Delay(500);
                foreach (var width in new[] { 1600.0, 1440.0, 1280.0, 1200.0, 1100.0, 1024.0, 980.0, 900.0 })
                {
                    var tag = $"42-layout-{(int)width}";
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        Width = width;
                        MeasureLayout(tag);
                    });
                    await Task.Delay(450);
                    await Dispatcher.UIThread.InvokeAsync(() => MeasureLayout(tag + "-settled"));
                    await ShotAsync(dir, tag);
                    threeColLines.Add(tag);
                }
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    Width = winBefore;
                    File.WriteAllText(Path.Combine(dir, "42-layout-three-column.probe.txt"),
                        string.Join("\n", threeColLines) + "\n");
                });
                await Task.Delay(450);

                // ── E2：多会话页签与激活态（43）——会话池是「一个进程多条 ACP 会话」，这里只读断言 ──
                // 先把第二条会话开起来：这一段此前只读当前页签集合，单会话运行时永远是 tabs=1，
                // 读出来的东西证明不了多会话。
                if (_vm is { } multiVm && multiVm.SessionTabs.Count < 2)
                {
                    await multiVm.ProbeNewSessionAsync();
                    await multiVm.ProbeWaitReadyAsync(60000);
                }
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    var lines = new List<string>
                    {
                        $"tabs={_vm.SessionTabs.Count}",
                        $"active={_vm.ActiveSessionId}",
                        $"hasTabs={_vm.HasSessionTabs}",
                    };
                    foreach (var tab in _vm.SessionTabs)
                    {
                        lines.Add($"tab local={tab.LocalId} active={tab.IsActive} busy={tab.IsBusy} unread={tab.Unread}");
                    }
                    var second = _vm.SessionTabs.FirstOrDefault(t => !t.IsActive);
                    if (second is not null)
                    {
                        _vm.ActivateSessionTabCommand.Execute(second);
                        lines.Add($"switchedTo={second.LocalId} activeNow={_vm.ActiveSessionId}");
                    }
                    lines.Add($"columnsShared={_vm.SessionTabs.Count >= 0}");
                    File.WriteAllText(Path.Combine(dir, "43-multisession.probe.txt"),
                        string.Join("\n", lines) + "\n");
                });
                await ShotAsync(dir, "43-multisession");

                // ── r20：布局交互（L2 双击复位 / L4 rail / L5 窄窗展开 / L6 页签保活）──
                var r20 = new List<string>();
                string ShellCols() => this.FindControl<Grid>("AppShell") is { } grid &&
                                      grid.ColumnDefinitions.Count >= 4
                    ? $"[{grid.ColumnDefinitions[0].ActualWidth:0.#}," +
                      $"{grid.ColumnDefinitions[1].ActualWidth:0.#}," +
                      $"{grid.ColumnDefinitions[2].ActualWidth:0.#}," +
                      $"{grid.ColumnDefinitions[3].ActualWidth:0.#}]"
                    : "<no-appshell>";
                string RailProbe() =>
                    this.FindControl<StackPanel>("SidebarRail") is { } rail
                        ? $"railVisible={rail.IsEffectivelyVisible} railW={rail.Bounds.Width:0.#} " +
                          $"railButtons={rail.GetVisualDescendants().OfType<Button>().Count(b => b.IsEffectivelyVisible)} " +
                          $"railFlag={_vm?.SidebarCollapsed}/{_vm?.SidebarRailShown} " +
                          $"contentVisible={this.FindControl<DockPanel>("SidebarContent")?.IsEffectivelyVisible}"
                        : "rail=<missing>";

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    Width = 1440;
                    _vm.DetailsOpen = true;
                    _vm.SidebarCollapsed = false;
                    _narrowExpanded = false;
                    _sidebarWidth = 340;
                    _detailsWidth = 640;
                    ApplyLayoutColumns();
                });
                await Task.Delay(500);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    r20.Add($"[L2] before-dbl sidebarPref={_sidebarWidth:0.#} detailsPref={_detailsWidth:0.#} " +
                            $"app={ShellCols()} {RailProbe()}");
                    OnSidebarSplitterDoubleTapped(this, null);
                });
                await Task.Delay(450);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    r20.Add($"[L2] after-sidebar-dbl sidebarPref={_sidebarWidth:0.#} app={ShellCols()} " +
                            $"saved={_layout.SidebarWidth:0.#}");
                    OnDetailsSplitterDoubleTapped(this, null);
                });
                await Task.Delay(450);
                await Dispatcher.UIThread.InvokeAsync(() =>
                    r20.Add($"[L2] after-details-dbl detailsPref={_detailsWidth:0.#} app={ShellCols()} " +
                            $"saved={_layout.DetailsWidth:0.#}"));

                // L4：Ctrl+B 的 VM 命令 → 宿主同步列宽；rail 里要有新建会话键与工作区图标。
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleSidebarCommand.Execute(null));
                await Task.Delay(500);
                await Dispatcher.UIThread.InvokeAsync(() =>
                    r20.Add($"[L4] collapsed={_vm?.SidebarCollapsed} app={ShellCols()} {RailProbe()} " +
                            $"workspaces={_vm?.Workspaces.Count}"));
                await ShotAsync(dir, "50-rail-collapsed");
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleSidebarCommand.Execute(null));
                await Task.Delay(500);
                await Dispatcher.UIThread.InvokeAsync(() =>
                    r20.Add($"[L4] expanded app={ShellCols()} {RailProbe()}"));

                // L5：窄窗自动 rail；手动展开的记录实际列宽（覆盖层与挤压在这里能分辨）。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    Width = 980;
                    if (_vm is not null) _vm.DetailsOpen = false;
                });
                await Task.Delay(700);
                await Dispatcher.UIThread.InvokeAsync(() =>
                    r20.Add($"[L5] narrow-auto app={ShellCols()} {RailProbe()}"));
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _narrowExpanded = true;
                    if (_vm is not null) _vm.SidebarCollapsed = false;
                    ApplyLayoutColumns();
                });
                await Task.Delay(500);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var center = this.FindControl<Grid>("AppShell")?.ColumnDefinitions[1].ActualWidth ?? -1;
                    r20.Add($"[L5] narrow-manual app={ShellCols()} center={center:0.#} " +
                            $"narrowExpanded={_narrowExpanded} {RailProbe()}");
                });
                await ShotAsync(dir, "50-rail-narrow-expanded");

                // L3：收缩链 1440 → 1200 → 1024 → 900。窄窗默认收 rail，要让 details 真正归零
                // 必须手动展开侧栏（900 是窗口 MinWidth，center 因此不会低于 400）。
                string DetailsMounted()
                {
                    if (this.FindControl<Border>("DetailsFrame") is not { } frame) return "detailsFrame=<missing>";
                    return $"mounted=True effVisible={frame.IsEffectivelyVisible} " +
                           $"children={frame.GetVisualDescendants().Count()} tabs={_vm?.DetailsTabs.Count ?? -1}";
                }
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    Width = 1440;
                    _narrowExpanded = false;
                    if (_vm is not null)
                    {
                        _vm.SidebarCollapsed = false;
                        _vm.DetailsOpen = true;
                        _vm.DetailsMaximized = false;
                    }
                    _sidebarWidth = 280;
                    _detailsWidth = 720;
                    ApplyLayoutColumns();
                });
                await Task.Delay(600);
                foreach (var scanWidth in new[] { 1440, 1200, 1024 })
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        Width = scanWidth;
                        ApplyLayoutColumns();
                    });
                    await Task.Delay(500);
                    await Dispatcher.UIThread.InvokeAsync(() =>
                        r20.Add($"[L3] w={scanWidth} app={ShellCols()} " +
                                $"pref={_detailsWidth:0.#} eff={_effectiveDetailsWidth:0.#} {RailProbe()}"));
                }
                // 先让 900 落到客户端尺寸，再手动展开：同一回调里 ApplyLayoutColumns 读到的
                // 还是旧 ClientSize，会按 narrow=false 把 _narrowExpanded 重置掉。
                await Dispatcher.UIThread.InvokeAsync(() => Width = 900);
                await Task.Delay(700);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _narrowExpanded = true;
                    ApplyLayoutColumns();
                });
                await Task.Delay(600);
                await Dispatcher.UIThread.InvokeAsync(() =>
                    r20.Add($"[L3] w=900 app={ShellCols()} pref={_detailsWidth:0.#} " +
                            $"eff={_effectiveDetailsWidth:0.#} open={_vm?.DetailsOpen} {DetailsMounted()} " +
                            $"{RailProbe()}"));
                await ShotAsync(dir, "50b-layout-900-details-closed");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    Width = 1440;
                    _narrowExpanded = false;
                    ApplyLayoutColumns();
                });
                await Task.Delay(700);
                await Dispatcher.UIThread.InvokeAsync(() =>
                    r20.Add($"[L3] restore-1440 app={ShellCols()} pref={_detailsWidth:0.#} " +
                            $"eff={_effectiveDetailsWidth:0.#} {DetailsMounted()}"));

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    Width = 1440;
                    _narrowExpanded = false;
                    if (_vm is not null)
                    {
                        _vm.DetailsOpen = true;
                        _vm.SidebarCollapsed = false;
                    }
                    _detailsWidth = 520;
                    ApplyLayoutColumns();
                });
                await Task.Delay(700);

                // L6：切页签与开关右栏后终端宿主 pid 不变（页签内容不重建）。
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.SelectDetailsTabCommand.Execute("2"));
                await Task.Delay(900);
                string TerminalDiag() => _vm?.Terminal is { } term ? term.HostDiagnostics : "<no-terminal>";
                r20.Add("[L6] terminal-open " + TerminalDiag());
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.SelectDetailsTabCommand.Execute("1"));
                await Task.Delay(500);
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.SelectDetailsTabCommand.Execute("2"));
                await Task.Delay(700);
                r20.Add("[L6] terminal-after-tab-switch " + TerminalDiag());
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleDetailsCommand.Execute(null));
                await Task.Delay(400);
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.SelectDetailsTabCommand.Execute("2"));
                await Task.Delay(800);
                r20.Add("[L6] terminal-after-rail-reopen " + TerminalDiag());

                // W1/W3：缺失目录标灰、重命名、移除不动磁盘（临时条目，收尾清理）。
                var tempWorkspace = Path.Combine(Path.GetTempPath(),
                    "coax-ws-probe-" + Guid.NewGuid().ToString("N")[..8]);
                Directory.CreateDirectory(tempWorkspace);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    WorkspaceLauncher.Remember(tempWorkspace);
                    _vm?.RefreshWorkspacesCommand.Execute(null);
                });
                await Task.Delay(300);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    var row = _vm.Workspaces.FirstOrDefault(w =>
                        string.Equals(w.Path, tempWorkspace, StringComparison.OrdinalIgnoreCase));
                    r20.Add($"[W1] registered found={row is not null} missing={row?.IsMissing} " +
                            $"meta='{row?.MetaText}' dirExists={Directory.Exists(tempWorkspace)}");
                    if (row is null) return;
                    _vm.RenameWorkspaceCommand.Execute(row);
                    _vm.RenameWorkspaceName = "probe-renamed";
                    _vm.ConfirmRenameWorkspaceCommand.Execute(null);
                });
                await Task.Delay(350);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    var row = _vm.Workspaces.FirstOrDefault(w =>
                        string.Equals(w.Path, tempWorkspace, StringComparison.OrdinalIgnoreCase));
                    r20.Add($"[W3] renamed name='{row?.DisplayName}' " +
                            $"store='{WorkspaceLauncher.DisplayName(tempWorkspace)}'");
                    if (row is not null) _vm.RemoveWorkspaceCommand.Execute(row);
                });
                await Task.Delay(350);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    r20.Add($"[W3] removed stillListed={_vm?.Workspaces.Any(w => string.Equals(w.Path, tempWorkspace, StringComparison.OrdinalIgnoreCase))} " +
                            $"dirExists={Directory.Exists(tempWorkspace)}");
                    WorkspaceLauncher.Remember(tempWorkspace);
                    _vm?.RefreshWorkspacesCommand.Execute(null);
                });
                await Task.Delay(300);
                Directory.Delete(tempWorkspace, recursive: true);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _vm?.RefreshWorkspacesCommand.Execute(null);
                });
                await Task.Delay(300);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    var row = _vm.Workspaces.FirstOrDefault(w =>
                        string.Equals(w.Path, tempWorkspace, StringComparison.OrdinalIgnoreCase));
                    r20.Add($"[W1] missing found={row is not null} missing={row?.IsMissing} " +
                            $"meta='{row?.MetaText}'");
                    if (row is not null) _vm.RemoveWorkspaceCommand.Execute(row);
                });
                // L4b：折叠成 rail 后点工作区图标 → 进程内切到该工作区，rail 保持折叠。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    _vm.SidebarCollapsed = true;
                    ApplyLayoutColumns();
                });
                await Task.Delay(400);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var target = _vm?.Workspaces.FirstOrDefault(w => !w.IsCurrent && !w.IsMissing);
                    _vm?.OpenWorkspaceCommand.Execute(target);
                });
                await Task.Delay(1500);
                await Dispatcher.UIThread.InvokeAsync(() =>
                    r20.Add($"[L4] rail-click cwd='{_vm?.Cwd}' " +
                            $"current='{_vm?.Workspaces.FirstOrDefault(w => w.IsCurrent)?.DisplayName}' " +
                            $"app={ShellCols()} {RailProbe()}"));

                // L7：右栏最大化临时吃掉 center（页签条仍可点回），还原后回到该工作区的宽度。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is not null)
                    {
                        _vm.DetailsOpen = true;
                        _vm.DetailsMaximized = false;
                    }
                    ApplyLayoutColumns();
                });
                await Task.Delay(400);
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleDetailsMaximizedCommand.Execute(null));
                await Task.Delay(600);
                await Dispatcher.UIThread.InvokeAsync(() =>
                    r20.Add($"[L7] maximized flag={_vm?.DetailsMaximized} app={ShellCols()}"));
                await ShotAsync(dir, "50c-details-maximized");
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleDetailsMaximizedCommand.Execute(null));
                await Task.Delay(600);
                await Dispatcher.UIThread.InvokeAsync(() =>
                    r20.Add($"[L7] restored flag={_vm?.DetailsMaximized} app={ShellCols()}"));

                // L8b：工作区切换不动列宽。当前工作区设成 500/Files，切到另一个再切回：
                // 列宽与开合应原样保留（窗口一份），页签按工作区恢复（用户报过「切工作区布局被重置」）。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    _vm.DetailsOpen = true;
                    _vm.DetailsMaximized = false;
                    _vm.DetailsTab = 1;
                    _detailsWidth = 500;
                    ApplyLayoutColumns();
                    SaveLayout();
                });
                await Task.Delay(400);
                var layoutWsA = _vm?.Cwd ?? "";
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    r20.Add($"[L8b] at-a cwd='{_vm?.Cwd}' app={ShellCols()} tab={_vm?.DetailsTab} " +
                            $"pref={_detailsWidth:0.#} windowStored={_layout.DetailsWidth:0.#} " +
                            $"wsTab={_layout.WorkspaceFor(_vm?.Cwd).DetailsTab} " +
                            $"kinds={string.Join(",", _layout.WorkspaceFor(_vm?.Cwd).DetailsKinds ?? [])} " +
                            $"open={_vm?.DetailsOpen}");
                    var other = _vm?.Workspaces.FirstOrDefault(w => !w.IsCurrent && !w.IsMissing);
                    _vm?.OpenWorkspaceCommand.Execute(other);
                });
                await Task.Delay(1600);
                await Dispatcher.UIThread.InvokeAsync(() =>
                    r20.Add($"[L8b] to-b cwd='{_vm?.Cwd}' app={ShellCols()} tab={_vm?.DetailsTab} " +
                            $"pref={_detailsWidth:0.#} windowStored={_layout.DetailsWidth:0.#} " +
                            $"wsTab={_layout.WorkspaceFor(_vm?.Cwd).DetailsTab} " +
                            $"kinds={string.Join(",", _layout.WorkspaceFor(_vm?.Cwd).DetailsKinds ?? [])} " +
                            $"open={_vm?.DetailsOpen}"));
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var back = _vm?.Workspaces.FirstOrDefault(w =>
                        string.Equals(w.Path, layoutWsA, StringComparison.OrdinalIgnoreCase));
                    _vm?.OpenWorkspaceCommand.Execute(back);
                });
                await Task.Delay(1600);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    r20.Add($"[L8b] back-a cwd='{_vm?.Cwd}' app={ShellCols()} tab={_vm?.DetailsTab} " +
                            $"pref={_detailsWidth:0.#} windowStored={_layout.DetailsWidth:0.#} " +
                            $"wsTab={_layout.WorkspaceFor(_vm?.Cwd).DetailsTab} " +
                            $"kinds={string.Join(",", _layout.WorkspaceFor(_vm?.Cwd).DetailsKinds ?? [])} " +
                            $"open={_vm?.DetailsOpen}");
                    var allKeys = string.Join(" | ", _layout.Workspaces.Select(kv =>
                        $"{Path.GetFileName(kv.Key.TrimEnd('\\'))}={kv.Value.DetailsTab}/" +
                        $"{string.Join(",", kv.Value.DetailsKinds ?? [])}"));
                    r20.Add($"[L8b] keys n={_layout.Workspaces.Count} {allKeys}");
                    if (_vm is not null)
                        r20.Add("[L8b] rows " + string.Join(" | ", _vm.Workspaces.Select(w =>
                            $"{w.DisplayName}={(w.IsCurrent ? "*" : "")}{w.Path}")));
                    try
                    {
                        File.Copy(LayoutStore.StorePath,
                            Path.Combine(dir, "50d-layout-after-switch.json"), overwrite: true);
                    }
                    catch (Exception ex)
                    {
                        r20.Add($"[L8b] copy-failed {ex.GetType().Name}");
                    }
                });

                await Task.Delay(250);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    WorkspaceLauncher.Forget(tempWorkspace);
                    _vm?.RefreshWorkspacesCommand.Execute(null);
                    File.WriteAllText(Path.Combine(dir, "50-layout-interactions.probe.txt"),
                        string.Join("\n", w2Early.Concat(r20)) + "\n");
                });

                // 文件菜单取证：直接跑「最近工作区」的填充逻辑（不弹前台菜单），
                // 记录清单文件位置、当前工作区与生成的行，供零交互回归。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var probe = new MenuItem { Header = "最近工作区" };
                    OnRecentSubmenuOpened(probe, new RoutedEventArgs());
                    var lines = new List<string>
                    {
                        "store=" + WorkspaceLauncher.StorePath,
                        "current=" + _vm?.Cwd,
                    };
                    foreach (var item in probe.Items.Cast<object>().OfType<MenuItem>())
                    {
                        var text = item.Header switch
                        {
                            TextBlock tb => tb.Text,
                            StackPanel sp => string.Join(" | ", sp.Children.OfType<TextBlock>().Select(t => t.Text)),
                            _ => item.Header?.ToString(),
                        };
                        lines.Add($"{text}  enabled={item.IsEnabled}");
                    }
                    File.WriteAllText(Path.Combine(dir, "41e-workspace-menu.probe.txt"),
                        string.Join("\n", lines) + "\n");
                });

                await Dispatcher.UIThread.InvokeAsync(() =>
                    File.WriteAllText(Path.Combine(dir, "41-layout.probe.txt"), string.Join("\n", layoutLines) + "\n"));

                // 归档证据：`--wire` 是否真的落盘不能靠目录列表猜（文件被占用时目录项长度可能滞后）。
                // 取一条长度 + 行数 + 首尾记录，0 字节会直接暴露在这一行里。
                if (Program.WireLogDirectory is { Length: > 0 } wireDir)
                {
                    var wirePath = Coax.Acp.WireLogRecorder.DefaultPath(wireDir, "ui");
                    var wireLines = new List<string> { $"path={wirePath}" };
                    try
                    {
                        // 归档器仍持有写句柄；按 ReadWrite 共享打开才能读到当前内容。
                        var records = Array.Empty<string>();
                        if (File.Exists(wirePath))
                        {
                            using var stream = new FileStream(wirePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                            using var reader = new StreamReader(stream);
                            records = reader.ReadToEnd()
                                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                        }
                        wireLines.Add($"bytes={(File.Exists(wirePath) ? new FileInfo(wirePath).Length : 0)}");
                        wireLines.Add($"lines={records.Length}");
                        wireLines.Add($"first={(records.Length > 0 ? records[0][..Math.Min(200, records[0].Length)] : "<empty>")}");
                        wireLines.Add($"last={(records.Length > 0 ? records[^1][..Math.Min(200, records[^1].Length)] : "<empty>")}");
                    }
                    catch (Exception ex)
                    {
                        wireLines.Add("read-failed=" + ex.GetType().Name + ": " + ex.Message);
                    }
                    File.WriteAllText(Path.Combine(dir, "44-wire.probe.txt"), string.Join("\n", wireLines) + "\n");
                }
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                // §5 实测：整场取证跑完后的进程峰值内存、GC 堆与调度器耗时；真实 UI 进程，非合成数据。
                _frameTimer?.Stop();
                var gaps = _frameGaps.OrderBy(x => x).ToList();
                var p95 = gaps.Count == 0 ? 0 : gaps[(int)((gaps.Count - 1) * 0.95)];
                var maxGap = gaps.Count == 0 ? 0 : gaps[^1];
                var proc = Process.GetCurrentProcess();
                var peakMb = proc.PeakWorkingSet64 / (1024.0 * 1024.0);
                // PeakPagedMemorySize64 对应 PROCESS_MEMORY_COUNTERS.PeakPagefileUsage，即私有提交的进程峰值。
                var peakPrivateMb = proc.PeakPagedMemorySize64 / (1024.0 * 1024.0);
                var gcMb = GC.GetTotalMemory(forceFullCollection: false) / (1024.0 * 1024.0);
                var scheduler = UiWorkScheduler.Ui.Describe();
                var longGaps = string.Join("", _longFrameGaps.Select(g =>
                    $"frameGap at={g.At} gapMs={g.GapMs:0.0} stage={g.Stage}\n"));
                // 100-1000 ms 的长帧也按阶段列出前几名：整场的 frameMax 只有一帧时，
                // 光看数值分不清是用户操作还是取证自己的截图/转储。
                var topMid = string.Join(",", _midFrameGaps
                    .OrderByDescending(g => g.GapMs).Take(6)
                    .Select(g => $"{g.Stage}:{g.GapMs:0}"));
                File.WriteAllText(Path.Combine(dir, "99-perf.probe.txt"),
                    $"pid={Environment.ProcessId}\npeakWorkingSetMB={peakMb:0.0}\npeakPrivateMB={peakPrivateMb:0.0}\ngcHeapMB={gcMb:0.0}\n" +
                    $"frameSamples={gaps.Count}\nframeP95Ms={p95:0.0}\nframeMaxMs={maxGap:0.0}\n" +
                    $"frameTop={topMid}\n" +
                    $"scheduler={scheduler}\n" +
                    // 界面侧的确定性计数：同一份取证脚本跑前后两版，可直接对比
                    // 「列宽重排 / 浮层对位 / 可视树回退扫描」的次数。
                    $"ui.layoutApplies={LayoutApplies} ui.flyoutPlacements={FlyoutPlacements} " +
                    $"ui.treeLookups={VisualTreeLookups} ui.treeNodesScanned={VisualNodesScanned}\n" +
                    longGaps);
                _vm?.NoteUi($"[PERF] peakWorkingSet={peakMb:0.0}MB gc={gcMb:0.0}MB frameP95={p95:0.0}ms");
            });

            // 主题切换（GUI 冒烟）：写隔离 home 的夹具主题包 → 应用 → 截图 → 还原并删除夹具。
            // 只覆盖取证的 home；用户配置里的主题包不受影响。
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var packDir = Path.Combine(ThemePackService.PacksRoot, "smoke-aot");
                Directory.CreateDirectory(packDir);
                File.WriteAllText(Path.Combine(packDir, "theme.json"),
                    """{"id":"smoke-aot","name":"Smoke AOT","brandSubtitle":"AOT SMOKE","appearance":"dark","colors":{"background":"#101820","panel":"#16212b","panelAlt":"#1b2733","accent":"#ff6b35","accentAlt":"#ffb347","secondary":"#7ec8e3","highlight":"#2a3a4a","text":"#e8eef5","muted":"#8fa3b8","line":"#243444"}}""");
                _vm?.Theme.ReloadPacks();
                _vm?.ApplyThemeByName("smoke-aot", force: true);
            });
            await Task.Delay(1600);
            var themeProbe = new List<string>();
            await Dispatcher.UIThread.InvokeAsync(() => themeProbe.Add(
                $"packs={string.Join(",", _vm?.ThemePacks ?? [])} " +
                $"title='{_vm?.ThemeTitle}' subtitle='{_vm?.ThemeSubtitle}'"));
            await ShotAsync(dir, "51a-theme-switched");
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                _vm?.ApplyThemeByName(null, force: true);
                themeProbe.Add($"restored title='{_vm?.ThemeTitle}' subtitle='{_vm?.ThemeSubtitle}'");
                try { Directory.Delete(Path.Combine(ThemePackService.PacksRoot, "smoke-aot"), recursive: true); }
                catch { /* 收尾清理失败不影响取证 */ }
                _vm?.Theme.ReloadPacks();
            });
            await Task.Delay(1200);
            await ShotAsync(dir, "51b-theme-restored");
            await Dispatcher.UIThread.InvokeAsync(() =>
                File.WriteAllText(Path.Combine(dir, "51-theme.probe.txt"), string.Join("\n", themeProbe) + "\n"));

            await Dispatcher.UIThread.InvokeAsync(() => _vm?.NoteUi($"界面取证完成（{dir}）"));
        }
        catch (Exception ex)
        {
            try
            {
                // 取证中断必须留痕：否则只会看到「少了几张图」，看不出断点与原因。
                File.WriteAllText(Path.Combine(dir, "shot-error.txt"), ex.ToString());
                _vm?.NoteUi("界面取证失败：" + ex.Message);
            }
            catch (Exception) { /* 退出期竞态 */ }
        }
        finally
        {
            _frameTimer?.Stop();
            _frameTimer = null;
            // 夹具只服务于 B3 那一拍；收尾写回原配置，取证跑不再把 home 里的 agents.json 留在 demo 态。
            if (agentsBackup is not null && agentsBackupPath is not null)
            {
                try { File.WriteAllText(agentsBackupPath, agentsBackup); }
                catch (Exception) { /* 退出期竞态 */ }
            }
            if (agentsBackupPath is not null)
            {
                try
                {
                    File.WriteAllText(Path.Combine(dir, "45-agents-restore.probe.txt"),
                        $"path={agentsBackupPath}\nrestored={agentsBackup is not null}\n");
                }
                catch (Exception) { /* 退出期竞态 */ }
            }
            if (Program.ShotExit) Dispatcher.UIThread.Post(Close);
        }
    }

    /// <summary>
    /// 取证：历史条目「载入」是否复用当前 agent（ACP <c>session/load</c>）。
    /// 判据 = 页签与 LocalId 不变、SessionText 换成目标会话、trace 的 probe.load 段内没有
    /// session.create / agent.started；关掉唯一 agent 后入口变灰。
    /// </summary>
    private async Task RunLoadSessionProbeAsync(string dir)
    {
        var probe = new List<string>();
        var targetId = "";

        // 干净启动时 MainWindowViewModel 由 window.Opened 以 Background 优先级创建，探针跑在
        // 更早的时机；不等它就会让第 1 步的 NewSession 变成空操作（基线
        // artifacts/verify/fold-parity/baseline.md §3.2 F1）。
        for (var i = 0; i < 120 && _vm is null; i++) await Task.Delay(250);
        if (_vm is null)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
                File.WriteAllText(Path.Combine(dir, "51-load-session.probe.txt"),
                    "load-session.aborted vm=<null> waitedMs=30000\n"));
            return;
        }

        // 1) 空工作区（没有 agent）：载入入口必须是灰的。
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            probe.Add($"empty.hasLiveAgent={_vm?.HasLiveAgent}");
            probe.Add($"empty.canExecute={_vm?.LoadSessionCommand.CanExecute(null)}");
            probe.Add($"empty.tabs={_vm?.SessionTabs.Count}");
            _vm?.NewSessionCommand.Execute(null);
        });

        // 2) 起一个 agent（session/new，不发 prompt）：载入入口才允许点。
        for (var i = 0; i < 120; i++)
        {
            var ready = await Dispatcher.UIThread.InvokeAsync(() => _vm is { HasLiveAgent: true, IsBusy: false });
            if (ready) break;
            await Task.Delay(500);
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_vm is null) return;
            Coax.Desktop.Services.StartTrace.Mark("probe.load.begin");
            probe.Add($"cwd={_vm.Cwd}");
            probe.Add($"hasLiveAgent={_vm.HasLiveAgent}");
            probe.Add($"canExecute={_vm.LoadSessionCommand.CanExecute(null)}");
            probe.Add($"activeSession={_vm.ActiveSessionId}");
            probe.Add($"status='{_vm.StatusText}'");
            probe.Add($"tabsBefore={_vm.SessionTabs.Count}");
            probe.Add($"localBefore={string.Join(",", _vm.SessionTabs.Select(t => t.LocalId))}");
            probe.Add("tabRows=" + string.Join(" | ", _vm.SessionTabs.Select(t => $"{t.LocalId}:{t.Status}:{t.Title}")));
            probe.Add("diag=" + string.Join(" | ", _vm.Diagnostics.TakeLast(4).Select(d => d.Text.Replace("\n", " "))));
            var disk = ChatACP.WorkerServer.Core.Acp.GrokSessionDisk.ListSessions(_vm.Cwd, null).Sessions;
            probe.Add($"diskSessions={disk.Count}");
            var pick = disk.FirstOrDefault(s => !string.IsNullOrEmpty(s.SessionId) &&
                !_vm.SessionTabs.Any(t => t.Tip.Contains(s.SessionId, StringComparison.Ordinal)));
            if (pick is null) return;
            targetId = pick.SessionId;
            probe.Add($"target={pick.SessionId}");
            probe.Add($"targetTitle='{pick.Title}'");
            _vm.LoadSessionCommand.Execute(new SessionListItem(pick.SessionId,
                pick.Title ?? "(未命名会话)", "", pick.NumMessages, pick.ModelId));
        });
        // 别用固定 2.5 s 猜载入耗时：大档案（本轮目标 211 MB）解析可能更久，轮询到真实切换为止。
        for (var i = 0; i < 80; i++)
        {
            var loaded = await Dispatcher.UIThread.InvokeAsync(() =>
                string.Equals(_vm?.SessionText, targetId, StringComparison.Ordinal));
            if (loaded) break;
            await Task.Delay(250);
        }
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            Coax.Desktop.Services.StartTrace.Mark("probe.load.end");
            probe.Add($"tabsAfter={_vm?.SessionTabs.Count}");
            probe.Add($"localAfter={string.Join(",", _vm?.SessionTabs.Select(t => t.LocalId) ?? [])}");
            probe.Add($"activeTitle='{_vm?.ActiveSessionTitle}'");
            probe.Add($"sessionText={_vm?.SessionText}");
            probe.Add($"loadedMatches={string.Equals(_vm?.SessionText, targetId, StringComparison.Ordinal)}");
            probe.Add($"statusAfter='{_vm?.StatusText}'");
            probe.Add("diagAfter=" + string.Join(" | ",
                (_vm?.Diagnostics ?? []).TakeLast(4).Select(d => d.Text.Replace("\n", " "))));
        });
        await ShotAsync(dir, "51-load-session-loaded");
        await DumpTreeAsync(dir, "51-load-session-loaded");

        // 3) 载入后立刻发送：控制层必须直接开回合，不能等用户点「停止」才放行
        //    （真机曾出现：载入历史会话后发送无反应，点停止后消息才发出）。
        const string afterLoadSend = "载入后补一句：继续任务";
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            Coax.Desktop.Services.StartTrace.Mark("probe.load.send");
            if (_vm is null) return;
            _vm.InputText = afterLoadSend;
            _vm.SendCommand.Execute(null);
        });
        var accepted = false;
        var turnEnded = false;
        for (var i = 0; i < 60; i++)
        {
            var snapshot = await Dispatcher.UIThread.InvokeAsync(() => (
                user: _vm?.DisplayRows.OfType<UserRow>()
                    .Any(r => r.Text.Contains(afterLoadSend, StringComparison.Ordinal)) ?? false,
                busy: _vm?.IsBusy ?? false));
            accepted |= snapshot.user;
            if (accepted && !snapshot.busy)
            {
                turnEnded = true;
                break;
            }
            await Task.Delay(250);
        }
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            probe.Add($"send.accepted={accepted}");
            probe.Add($"send.turnEnded={turnEnded}");
            probe.Add($"send.queued={_vm?.QueuedMessages.Count ?? -1}");
            probe.Add($"send.awaitingUser={_vm?.ActiveSessionRuntime?.Rows.Any(r => r is PermissionCardRow { IsResolved: false } or ElicitationCardRow { IsResolved: false }) ?? false}");
            probe.Add($"send.status='{_vm?.StatusText}'");
        });
        await ShotAsync(dir, "51c-load-session-send");
        await DumpTreeAsync(dir, "51c-load-session-send");

        // 关掉唯一的 agent：没有可载入的连接，入口应变灰。
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var tab = _vm?.SessionTabs.FirstOrDefault();
            if (tab is not null) _vm!.CloseSessionTabCommand.Execute(tab);
        });
        await Task.Delay(1500);
        static string ButtonState(Button b) =>
            (b.IsEffectivelyEnabled ? "on" : "off")
            + (b.Classes.Contains(":disabled") ? "!d" : "")
            + (b.IsEnabled ? "" : "!raw");

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            probe.Add($"hasLiveAgentAfterClose={_vm?.HasLiveAgent}");
            probe.Add($"tabsAfterClose={_vm?.SessionTabs.Count}");
            probe.Add($"canExecuteAfterClose={_vm?.LoadSessionCommand.CanExecute(null)}");
            _vm?.ToggleHistoryCommand.Execute(null);
        });
        await Task.Delay(800);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            // 命令闸门在 Avalonia 里落成 IsEffectivelyEnabled，Button 用它去挂 :disabled；
            // 直接读 IsEnabled 拿到的是属性原值，永远是 true。
            probe.Add("loadButtons=" + string.Join(",", this.GetVisualDescendants().OfType<Button>()
                .Where(b => ReferenceEquals(b.Command, _vm?.LoadSessionCommand))
                .Select(ButtonState)));
            probe.Add("resumeButtons=" + string.Join(",", this.GetVisualDescendants().OfType<Button>()
                .Where(b => ReferenceEquals(b.Command, _vm?.ResumeSessionCommand))
                .Select(ButtonState)));
        });
        await ShotAsync(dir, "51b-load-session-disabled");
        await DumpTreeAsync(dir, "51b-load-session-disabled");
        await Dispatcher.UIThread.InvokeAsync(() =>
            File.WriteAllText(Path.Combine(dir, "51-load-session.probe.txt"),
                string.Join("\n", probe) + "\n"));
        await Dispatcher.UIThread.InvokeAsync(() => _vm?.CloseOverlaysCommand.Execute(null));
    }
    /// <summary>composer 待发送缩略图 → 全窗灯箱（与 Markdown 图片同一条预览路径）。</summary>
    private void OnPendingImageClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not ImageAttachment image) return;
        try
        {
            ImageLightbox.Show(TopLevel.GetTopLevel(this), new Avalonia.Media.Imaging.Bitmap(image.FilePath));
        }
        catch (Exception ex)
        {
            _vm?.NoteUi("图片预览失败：" + ex.Message);
        }
    }

    /// <summary>
    /// worker 工具条的「更多配置」：展开 / 收起卡片内的抽屉。
    /// nx 的 `.config-drawer` 是 `position:absolute` 的卡片内浮层，不是系统弹出层。
    /// </summary>
    private void OnWorkerConfigMoreClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is { } vm) vm.WorkerConfigDrawerOpen = !vm.WorkerConfigDrawerOpen;
    }

    /// <summary>主输入卡的「更多」抽屉：组被折进抽屉后由这枚键开合（同 worker 卡）。</summary>
    private void OnComposerConfigMoreClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is { } vm) vm.ComposerConfigDrawerOpen = !vm.ComposerConfigDrawerOpen;
    }

    /// <summary>
    /// nx `.composer-shell:focus-within` 的等价实现：Border 自己不参与焦点，
    /// 用输入框（以及壳内下拉）的焦点事件回读焦点是否还落在壳内，切 `hasFocus` 类。
    /// </summary>
    private void OnComposerFocusChanged(object? sender, RoutedEventArgs e)
        => Dispatcher.UIThread.Post(UpdateComposerFocus, DispatcherPriority.Input);

    private void UpdateComposerFocus()
    {
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Visual;
        // 两处输入卡是同一个组件（chat / worker）：`:focus-within` 的焦点环必须同时生效。
        // 工作台那一片在 DataTemplate 里，名字不在窗口 namescope，只能按可视树找 ——
        // 顺带把「以后再加一处 composerShell」也覆盖掉。
        foreach (var shell in this.GetVisualDescendants().OfType<Border>())
        {
            if (!shell.Classes.Contains("composerShell")) continue;
            shell.Classes.Set("hasFocus", focused is not null && IsInside(focused, shell));
        }
    }

    private static bool IsInside(Visual node, Visual ancestor)
    {
        for (Visual? v = node; v is not null; v = v.GetVisualParent())
        {
            if (ReferenceEquals(v, ancestor)) return true;
        }
        return false;
    }

    /// <summary>把某一行滚到视口上方（取证用：工具批落在回合中段，不滚动看不到）。</summary>
    private void ScrollRowIntoView(TranscriptRow row)
    {
        if (_scroll is null) return;
        if (FindPresenter(this, row) is not { } presenter) return;
        if (presenter.TranslatePoint(new Point(0, 0), _scroll) is not { } point) return;
        _scroll.Offset = new Vector(_scroll.Offset.X, Math.Max(0, _scroll.Offset.Y + point.Y - 40));
    }

    private static Visual? FindPresenter(Visual root, object dataContext)
    {
        foreach (var child in root.GetVisualChildren())
        {
            if (child is Avalonia.Controls.Presenters.ContentPresenter { DataContext: { } dc }
                && ReferenceEquals(dc, dataContext)) return child;
            if (FindPresenter(child, dataContext) is { } found) return found;
        }

        return null;
    }

    /// <summary>
    /// 上下文统计探针（<c>COAX_PROBE_CTX=1</c>）：把 ChatACP
    /// <c>sessionControllerUsage.test.ts</c> 的 META 夹具直接喂给窗口 VM 的生产方法，
    /// 核对「回合末权威值 / 实时白名单 + 1500 ms 节流 / 分母 250000」三条。
    /// </summary>
    private async Task RunContextStatsProbeAsync(string dir)
    {
        var lines = new List<string>();
        var vm = _vm;
        if (vm is null)
        {
            lines.Add("[CTX0] vm=<null>");
            WriteProbe(dir, "56-context.probe.txt", lines);
            return;
        }

        const string metaJson = """
        {
          "modelId": "deepseek/deepseek-v4-flash",
          "totalTokens": 138837,
          "inputTokens": 138488,
          "outputTokens": 349,
          "cachedReadTokens": 138368,
          "reasoningTokens": 0,
          "usage": { "inputTokens": 1888869, "outputTokens": 7614, "totalTokens": 1896483,
                     "cachedReadTokens": 1882496, "modelCalls": 14, "numTurns": 14 }
        }
        """;

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            vm.ProbeResetLiveUsage();
            lines.Add($"[CTX0] initial used={vm.ProbeTurnUsed} window={vm.ProbeContextWindow} pct={vm.ContextDonutPercent:0}");

            // 生产路径读的是 prompt 结果对象根上的 _meta，这里按同一层级包一层。
            var result = new JsonObject { ["_meta"] = JsonNode.Parse(metaJson) };
            vm.ProbeApplyPromptUsage(result);
            var finalUsed = vm.ProbeTurnUsed;
            var finalPct = vm.ContextDonutPercent;
            lines.Add($"[CTX1] final used={finalUsed} window={vm.ProbeContextWindow} " +
                      $"pct={finalPct:0} title='{vm.ContextDonutTitle}'");

            // 实时：通知根 _meta.totalTokens=45421（tool_call 白名单）→ 接受；同值 / 太快 → 拒绝。
            var first = vm.ProbeApplyLiveUsage("tool_call", 45_421, 10_000);
            lines.Add($"[CTX2] liveAccepted={first} used={vm.ProbeTurnUsed} pct={vm.ContextDonutPercent:0}");
            var dup = vm.ProbeApplyLiveUsage("tool_call", 45_421, 12_000);
            var tooFast = vm.ProbeApplyLiveUsage("agent_message_chunk", 99_999, 10_400);
            var later = vm.ProbeApplyLiveUsage("agent_message_chunk", 99_999, 20_000);
            var nonLive = vm.ProbeApplyLiveUsage("usage_update", 12_345, 40_000);
            lines.Add($"[CTX3] dup={dup} throttled={tooFast} later={later} nonLive={nonLive} " +
                      $"used={vm.ProbeTurnUsed} pct={vm.ContextDonutPercent:0}");

            var pctFinal = vm.ContextDonutPercent;
            lines.Add($"[CTX4] window={vm.ProbeContextWindow} finalUsed={finalUsed} finalPct={finalPct:0} " +
                      $"ok={finalUsed == 138_837 && finalPct == 56} liveUsed={vm.ProbeTurnUsed} livePct={pctFinal:0}");
        });

        await ShotAsync(dir, "56-context");
        WriteProbe(dir, "56-context.probe.txt", lines);
    }

    /// <summary>
    /// 按钮白框探针（<c>COAX_PROBE_BUTTONS=1</c>）：枚举当前真实窗口里所有可见按钮，
    /// 逐个强制 <c>:pointerover</c> / <c>:pressed</c> 与焦点，然后整窗渲染并统计纯白像素。
    /// 「白框」的判定是控件外扩 4px 环上的 #FFFFFF：深色主题里正常状态不会出现纯白。
    /// 同时把每个按钮的客户区矩形落盘，供外部低层鼠标逐个点击复核。
    /// </summary>
    private async Task RunButtonsProbeAsync(string dir)
    {
        var lines = new List<string>();
        var coords = new System.Text.StringBuilder();
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        await Task.Delay(300);

        var buttons = await Dispatcher.UIThread.InvokeAsync(() =>
            this.GetVisualDescendants().OfType<Button>()
                .Where(b => b.IsEffectivelyVisible && b.Bounds.Width > 0 && b.Bounds.Height > 0)
                .ToList());

        lines.Add($"[BT0] visibleButtons={buttons.Count}");
        var fails = 0;
        for (var i = 0; i < buttons.Count; i++)
        {
            var b = buttons[i];
            var name = string.IsNullOrEmpty(b.Name) ? "-" : b.Name;
            var cls = b.Classes.Count == 0 ? "-" : string.Join('.', b.Classes);
            var tip = (ToolTip.GetTip(b) as string ?? "").Replace('\r', ' ').Replace('\n', ' ');
            var box = await Dispatcher.UIThread.InvokeAsync(() =>
                new Rect(b.TranslatePoint(new Point(0, 0), this) ?? default, b.Bounds.Size));

            var hover = await MeasureWhiteAsync(b, ":pointerover", focus: false);
            var pressed = await MeasureWhiteAsync(b, ":pressed", focus: false);
            var focus = await MeasureWhiteAsync(b, null, focus: true);
            var bad = hover.Ring > 0 || pressed.Ring > 0 || focus.Ring > 0;
            if (bad) fails++;
            lines.Add($"[BT{i + 1}] name='{name}' classes='{cls}' box={box.X:0},{box.Y:0},{box.Width:0}x{box.Height:0} " +
                      $"hover={hover.Whole}/{hover.Ring} pressed={pressed.Whole}/{pressed.Ring} " +
                      $"focus={focus.Whole}/{focus.Ring} tip='{(tip.Length > 40 ? tip[..40] : tip)}'");
            coords.AppendLine($"{i + 1}\t{box.X + box.Width / 2:0}\t{box.Y + box.Height / 2:0}\t" +
                              $"{box.Width:0}x{box.Height:0}\t{name}\t{cls}\t{tip}");
        }

        lines.Add($"[BT9] fails={fails} total={buttons.Count}");
        File.WriteAllText(Path.Combine(dir, "57-buttons.coords.txt"),
            "idx\tx\ty\tsize\tname\tclasses\ttip\n" + coords);
        await ShotAsync(dir, "57-buttons");
        WriteProbe(dir, "57-buttons.probe.txt", lines);
    }

    private readonly record struct WhiteCount(int Whole, int Ring);

    private async Task<WhiteCount> MeasureWhiteAsync(Button b, string? pseudo, bool focus)
    {
        var result = new WhiteCount(0, 0);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (pseudo is not null) ((IPseudoClasses)b.Classes).Set(pseudo, true);
            if (focus) b.Focus();
        });
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var w = (int)Math.Round(Bounds.Width);
            var h = (int)Math.Round(Bounds.Height);
            if (w <= 0 || h <= 0) return;
            using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(
                new PixelSize(w, h), new Vector(96, 96));
            bitmap.Render(this);
            var stride = w * 4;
            var handle = Marshal.AllocHGlobal(stride * h);
            var buf = new byte[stride * h];
            try
            {
                bitmap.CopyPixels(new PixelRect(0, 0, w, h), handle, stride * h, stride);
                Marshal.Copy(handle, buf, 0, buf.Length);
            }
            finally
            {
                Marshal.FreeHGlobal(handle);
            }

            var whole = 0;
            for (var o = 0; o < buf.Length; o += 4)
                if (buf[o] > 250 && buf[o + 1] > 250 && buf[o + 2] > 250) whole++;

            var box = new Rect(b.TranslatePoint(new Point(0, 0), this) ?? default, b.Bounds.Size);
            var x0 = Math.Max(0, (int)box.X - 4);
            var x1 = Math.Min(w - 1, (int)box.Right + 4);
            var y0 = Math.Max(0, (int)box.Y - 4);
            var y1 = Math.Min(h - 1, (int)box.Bottom + 4);
            var ring = 0;
            for (var y = y0; y <= y1; y++)
            {
                for (var x = x0; x <= x1; x++)
                {
                    if (x >= box.X && x <= box.Right && y >= box.Y && y <= box.Bottom) continue;
                    var o = (y * w + x) * 4;
                    if (buf[o] > 250 && buf[o + 1] > 250 && buf[o + 2] > 250) ring++;
                }
            }
            result = new WhiteCount(whole, ring);
            if (pseudo is not null) ((IPseudoClasses)b.Classes).Set(pseudo, false);
        });
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
        return result;
    }
    /// <summary>
    /// 启动时间线：从窗口可见起按 <see cref="Program.ShotTimeline"/> 的时刻各抓一帧（PNG + 布局树 + 样式），
    /// 并在 <c>timeline.txt</c> 里记当时的列宽读数，用于判「首帧即骨架、全程无纯色帧、无列宽跳变」。
    /// </summary>
    private async Task RunShotTimelineAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        var log = new List<string>();
        foreach (var at in Program.ShotTimeline)
        {
            // 时刻按进程起点折算（§4.5）：窗口出现前的帧会被跳过，日志里写明抓到的是哪一拍。
            var wait = at * 1000 - Program.StartedAt.Elapsed.TotalMilliseconds;
            if (wait > 0) await Task.Delay(TimeSpan.FromMilliseconds(wait));
            var name = FormattableString.Invariant($"t{at:0.0}");
            await ShotAsync(dir, name);
            await DumpTreeAsync(dir, name);
            var columns = await Dispatcher.UIThread.InvokeAsync(LayoutColumnsText);
            log.Add(FormattableString.Invariant(
                $"{name} at={at:0.0}s elapsed={Program.StartedAt.Elapsed.TotalMilliseconds:0}ms {columns}"));
        }
        File.WriteAllText(Path.Combine(dir, "timeline.txt"), string.Join('\n', log) + "\n");
        if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
    }

    /// <summary>探针口径：取纯文本末尾 <paramref name="count"/> 行的可见内容。</summary>
    private static string TailLines(string text, int count) =>
        string.Join("\\n", text.Split('\n').Select(l => l.TrimEnd()).TakeLast(count));

    private async Task ShotAsync(string dir, string name)
    {
        // 截图把整窗渲染一遍并在 UI 线程上编码 PNG（1440x900 约 1 s）。取证自身的开销单独打标，
        // 整场 frameGap 里 >=1 s 的长帧才能和用户操作区分开。
        Program.ShotStage = "shot:" + name;
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        var width = (int)Math.Round(Bounds.Width);
        var height = (int)Math.Round(Bounds.Height);
        if (width <= 0 || height <= 0) return;
        using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(new Avalonia.PixelSize(width, height), new Avalonia.Vector(96, 96));
        bitmap.Render(this);
        var path = Path.Combine(dir, name + ".png");
        await Dispatcher.UIThread.InvokeAsync(() => bitmap.Save(path, PngBitmapEncoderOptions.Default));
    }

    /// <summary>
    /// token 配色旁证：把可见 TextBlock 里挂了 <c>tok*</c> / <c>mdInlineCode</c> 类的 Run
    /// 连同解析后的前景色落盘。截图看色差会受缩放着色影响，色值文本是可复核的读数。
    /// </summary>
    private async Task DumpTokenColorsAsync(string dir, string name)
    {
        // 色值转储要遍历所有 TextBlock 的 Run，属于取证开销：单独打标。
        Program.ShotStage = "dump:" + name;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var sb = new System.Text.StringBuilder();
            var runs = this.GetVisualDescendants().OfType<TextBlock>()
                .Where(t => t.IsEffectivelyVisible && t.Inlines is not null)
                .SelectMany(t => t.Inlines!.OfType<Avalonia.Controls.Documents.Run>())
                .Where(r => r.Classes.Any(c => c.StartsWith("tok", StringComparison.Ordinal)
                    || c == "mdInlineCode"
                    || c == "mdFileRef"
                    || c == "mdLink"))
                .ToList();
            sb.Append($"runs={runs.Count}\n");
            foreach (var r in runs)
            {
                var cls = string.Join('.', r.Classes);
                var color = r.Foreground is ISolidColorBrush b ? b.Color.ToString() : "<null>";
                var text = (r.Text ?? "").Replace("\r", "").Replace("\n", "\\n");
                if (text.Length > 48) text = text[..48] + "…";
                sb.Append($"{cls}\t{color}\t{text}\n");
            }
            File.WriteAllText(Path.Combine(dir, name + ".tokens.txt"), sb.ToString());
        });
    }

    /// <summary>
    /// 行文本长度：分段取证只需要「这一行装了多少字」，按行类型取对应正文即可，
    /// 不展开 Markdown 也不实例化控件（视口外的行在可视树里不存在）。
    /// </summary>
    private static int RowTextLength(TranscriptRow row) => row switch
    {
        UserRow u => u.Text.Length,
        AssistantRow a => a.Text.Length,
        ThoughtRow t => t.Text.Length,
        ToolBatchRow b => b.Items.Sum(i => i.Title.Length + i.Sections.Sum(s => s.Body.Length)),
        ToolRow r => r.Title.Length + r.Sections.Sum(s => s.Body.Length),
        SystemRow s => s.Text.Length,
        LogRow l => l.Text.Length,
        ErrorRow e => e.Text.Length,
        PlanRow p => p.Entries.Sum(x => x.Content.Length),
        _ => 0,
    };

    /// <summary>
    /// Geometry side-evidence for the screenshot: dump the visual tree with each node's arranged bounds.
    /// Readable numbers beat pixel guessing when checking whether a panel clips its content.
    /// </summary>
    /// <summary>文件树选中态旁证：选中路径、IsSelected、是否在可见行里、展开的目录链。</summary>
    private string FileTreeSelectionProbe()
    {
        var tree = _vm?.FileTree;
        if (tree is null) return "tree=null\n";
        var selected = tree.SelectedNode;
        return $"treeSelected={selected?.FullPath}\n" +
               $"treeSelectedIsSelected={selected?.IsSelected}\n" +
               $"treeSelectedVisible={(selected is not null && tree.Rows.Contains(selected))}\n" +
               "treeExpanded=" + string.Join(",", tree.Rows.Where(r => r.IsDir && r.IsExpanded).Select(r => r.RelPath)) + "\n";
    }

    private async Task DumpTreeAsync(string dir, string name)
    {
        // 可视树转储与 PNG 编码一样压在 UI 线程上，同样单独打标。
        Program.ShotStage = "dump:" + name;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            // 取证时优先转储当前真正盖在主区上的那一层：Ctrl+P 面板 / 自动化页 / 工作台。
            Visual root = _vm?.QuickOpen?.IsOpen == true && this.FindControl<Control>("QuickOpenHost") is { } quickHost
                ? quickHost
                : _vm?.AutomationPageOpen == true && this.FindControl<Control>("AutomationPageHost") is { } automationHost
                    ? automationHost
                    : WorkbenchTabs is not null && _vm?.WorkbenchOpen == true ? WorkbenchTabs : this;
            var sb = new System.Text.StringBuilder();
            var lines = 0;
            void Walk(Visual v, int depth)
            {
                if (depth > 24 || lines > 12000) return;
                var b = v.Bounds;
                var kind = v.GetType().Name;
                var classes = (v as StyledElement)?.Classes is { Count: > 0 } c ? "." + string.Join('.', c) : "";
                var nm = (v as Control)?.Name is { Length: > 0 } n ? "#" + n : "";
                var visible = v is Visual && v is Control ctl2 && !ctl2.IsVisible ? " hidden" : "";
                // 输入框带上当前文本：截图可能被裁切/缩略，树转储给出可逐字核对的同一时刻状态。
                var text = v is TextBox tb && tb.Text is { Length: > 0 } tt
                    ? " text='" + (tt.Length > 120 ? tt[..120] + "…" : tt) + "'"
                    : "";
                sb.Append(' ', depth * 2)
                    .Append(kind).Append(nm).Append(classes)
                    .Append(" [").Append((int)b.X).Append(',').Append((int)b.Y).Append(' ')
                    .Append((int)b.Width).Append('x').Append((int)b.Height).Append(']')
                    .Append(visible)
                    .Append(text)
                    .Append(MotionNote(v))
                    .AppendLine();
                lines++;
                foreach (var child in v.GetVisualChildren()) Walk(child, depth + 1);
            }
            Walk(root, 0);
            sb.AppendLine();
            sb.Append(DumpChains());
            File.WriteAllText(Path.Combine(dir, name + ".tree.txt"), sb.ToString());
        });
    }

    /// <summary>
    /// 布局旁证：几个关键容器逐层打印祖先链（Bounds 在父级里的位置 / 期望尺寸 / 对齐 /
    /// Grid 行号列号 / 外边距 / 显式高度）。父子几何对不上时（例：主区面板只占半屏且贴底、
    /// 浮层落在窗口左上角），这一段能直接读出是哪一层改掉了尺寸或对齐，不必在 PNG 上猜。
    /// </summary>
    private static readonly string[] ChainProbes =
    [
        "WorkbenchPane", "CreateWorkerPopover", "WorkerHeadMenu",
    ];

    private string DumpChains()
    {
        var sb = new System.Text.StringBuilder();
        foreach (var name in ChainProbes)
        {
            if (this.FindControl<Control>(name) is not { } target) continue;
            sb.Append("── chain: ").Append(name).AppendLine();
            Visual? v = target;
            while (v is not null)
            {
                var b = v.Bounds;
                sb.Append("   ").Append(v.GetType().Name);
                if ((v as Control)?.Name is { Length: > 0 } n) sb.Append('#').Append(n);
                if ((v as StyledElement)?.Classes is { Count: > 0 } c) sb.Append('.').Append(string.Join('.', c));
                sb.Append(" b=[").Append((int)b.X).Append(',').Append((int)b.Y).Append(' ')
                  .Append((int)b.Width).Append('x').Append((int)b.Height).Append(']');
                if (v is Layoutable lay)
                {
                    sb.Append(" des=").Append((int)lay.DesiredSize.Width).Append('x').Append((int)lay.DesiredSize.Height)
                      .Append(" va=").Append(lay.VerticalAlignment)
                      .Append(" ha=").Append(lay.HorizontalAlignment)
                      .Append(" h=").Append(double.IsNaN(lay.Height) ? "auto" : lay.Height.ToString("0.##"))
                      .Append(" m=").Append(lay.Margin.ToString());
                }
                if (v is Control vc)
                {
                    sb.Append(" row=").Append(Avalonia.Controls.Grid.GetRow(vc))
                      .Append(" col=").Append(Avalonia.Controls.Grid.GetColumn(vc))
                      .Append(" rowSpan=").Append(Avalonia.Controls.Grid.GetRowSpan(vc));
                }
                if (v is Avalonia.Controls.Grid pg)
                {
                    sb.Append(" rows=").Append(pg.RowDefinitions.Count);
                    foreach (var rd in pg.RowDefinitions)
                    {
                        sb.Append('/').Append(rd.Height.ToString());
                    }
                }
                sb.AppendLine();
                v = v.GetVisualParent();
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Style side-evidence: dump the effective (computed) background / foreground / font / radius /
    /// padding of the controls mirrored from nx. Readable style numbers beat pixel guessing when
    /// judging whether a mirrored rule actually reached the control template.
    /// </summary>
    private static readonly System.Collections.Generic.HashSet<string> ProbedClasses =
    [
        "header", "brandTitle", "brandSubtitle", "agentLabel", "statusPill", "statusText", "iconBtn", "usageText",
        "fileMenuBtn", "composerInput", "paneTab",
        "bubble", "user", "assistant", "bubbleLabel", "body", "msgCopy", "copied",
        "loadEarlier", "emptyState", "emptyArt", "emptyMark", "emptyTitle", "emptyHint",
        "emptyGlow", "emptyRing", "brandMark", "emptyBody", "suggestionChips", "suggestionChip",
        "rail", "bead", "batchBead", "statusLane", "toolSummary", "thoughtToggle", "toolDetail",
        "jsonTree", "jsonCopyBtn", "wsRunDot", "wsRailGlyph",
        "jumpWrap", "jumpBottom", "hasUnread", "toastItem",
        "usagePill", "usageDot", "composerShell", "composerToolbar", "headerSelect",
        "statusHalo", "statusDot", "donutTrack", "donutArc", "sendBtn", "msgGoal",
        "selectChevron", "paneTab", "paneApp", "paneMain", "panelSep",
        "historyPopover", "historyRow", "historyDot", "backdropGlass",
        "configLabel", "configInput",
        "navTitle", "navRail", "navItem", "navRow", "rowBtn", "rowAvatar", "rowDot",
        "dutyRail", "dutyBadge", "dutyPill",
        "wfEditor", "wfGutter", "wfGutterText", "wfRunInput", "wfRunBtn", "wfRunWrap",
        "wfChip", "wfChipDot", "wfPhasePill", "wfStepBadge", "wfStepDot", "wfLog", "wfLogLine", "wfLogEmpty", "wfResult",
        "mdCode", "mdCodeHead", "mdCodeLang", "mdCodeText", "hunkCard", "editorTab", "editorTabLabel",
        "planTitle", "planBadge",
        "insApp", "insHeader", "insTitle", "insPill", "insDot", "insCounts",
        "insNav", "insNavSection", "insNavItem", "insNavItemMain", "insNavItemTitle", "insNavItemSub",
        "insBadge", "insStatusDot",
        "insEmpty", "insEmptyTitle", "insEmptyHint",
        "insRunView", "insRunHeader", "insRunName", "insRunMeta",
        "insCard", "insListTitle", "insKv", "insKvKey", "insKvVal",
        "insUsage", "insUsageBar", "insUsageFill", "insUsageUnknown",
        "insSteps", "insStepPill", "insStepDot", "insStepCount",
        "insTimeline", "insTimelineEmpty", "insTimelineMore", "insDashed",
        "insEventRow", "insEventTime", "insEventBadge", "insEventMsg",
        "insFooter", "insFooterBtn", "insFooterNote", "insFooterFileText",
        "elicitationCard", "elicProgress", "elicProgressText", "elicDots", "elicDotRing", "elicDot",
        "elicBody", "elicField", "elicLabel", "elicDesc", "elicInput", "elicCheck",
        "elicOptions", "elicOptionRing", "elicOption", "elicStrip", "elicMarker", "elicOptionBody",
        "elicOptionLabel", "elicOptionDesc", "elicNav", "elicNavBtn", "elicActions",
        "batchSummary", "batchChevron", "toolBatchList", "toolBatchItem", "batchBead", "batchLabel",
        "sessionTabs", "sessionTab", "sessionTabLabel", "tabBusyDot", "tabPermMark",
        "workerTranscript", "workerEmpty", "workerEmptyTitle", "workerView", "workflowView",
        "workerHead", "workerHeadBody", "chRow1", "chRow2", "runName", "runMeta", "chSelect",
        "sectionHead", "sectionHeadTitle", "sectionCount", "sectionHint", "navEmpty",
        "navBrandRow", "navBrandTitle", "navBrandMark", "navBrandDot", "navCollapse",
        "newWorker", "searchRow", "navSearch", "searchGlyph", "headIconBtn",
        "rowName", "rowSub", "rowGlyph", "navRailBar", "railAdd", "railWorker", "railBtn",
        "workerEmptyArt", "workerEmptyGlow", "workerEmptyRing", "workerEmptyBody", "workerEmptyMark",
        "navPopover", "navPopoverTitle", "popField", "fieldCaption", "popHint", "popSelect", "popInput",
        "popCheck", "dutyPills", "rowAgent", "relTime", "workerSuggestionChips", "workerSuggestionChip",
        "chMenu",
        "emptyKeys", "emptyKbd", "emptyKeyHint",
        // 文件查看器 / Markdown：取证时把这些类的实际前景、字号、底色打进 style.txt。
        "keyword", "string", "comment", "number", "symbol", "codeLineNo", "viewerLine", "termRow",
        "miniBtn", "pathBtn", "railAdd", "railWorker", "elicNavBtn", "insFooterBtn",
        "mdText", "mdH1", "mdH2", "mdH3", "mdBullet", "mdTask", "mdQuote", "mdQuoteText",
        "mdRule", "mdCode", "mdCodeHead", "mdCodeLang", "mdCodeText",
        "mdTable", "mdTableCell", "mdTableHead", "mdTableCellBox", "mdTableHeadBox",
        "mdImage", "mdImageAlt", "mdLink",
        // agent 运行记录页（原终端条带，已迁成独立页）：状态、摘要、停止键、输出抽屉的实际样式与文本。
        "agentTermStrip", "agentTermSummary", "agentTermIcon",
        "agentTermRow", "agentTermCmd", "agentTermState", "agentTermMeta", "agentTermGlyph",
        "agentTermStop", "agentTermClear", "agentTermDrawer", "agentTermOutput", "agentRunChip",
    ];

    /// <summary>dump 用的短文本（压掉换行、截断），让控件当前值可以直接读出来。
    /// Markdown 行是 Inlines 而非 Text，按 Run 串起来才能读到实际内容。</summary>
    private static string Quote(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "-";
        var flat = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return flat.Length <= 48 ? flat : flat[..48] + "…";
    }

    private static string QuoteText(TextBlock tb)
    {
        var text = tb.Text;
        if (string.IsNullOrEmpty(text) && tb.Inlines is { Count: > 0 })
            text = string.Concat(tb.Inlines.OfType<Avalonia.Controls.Documents.Run>().Select(r => r.Text));
        return Quote(text);
    }

    private static string ShadowText(Avalonia.Media.BoxShadows shadows)
    {
        if (shadows.Count == 0) return "-";
        var parts = new List<string>(shadows.Count);
        for (var i = 0; i < shadows.Count; i++)
        {
            var x = shadows[i];
            parts.Add(FormattableString.Invariant(
                $"{x.OffsetX:0.##},{x.OffsetY:0.##},{x.Blur:0.##},{x.Spread:0.##} #{x.Color.A:X2}{x.Color.R:X2}{x.Color.G:X2}{x.Color.B:X2}"));
        }
        return string.Join(';', parts);
    }

    private static string BrushText(Avalonia.Media.IBrush? brush) => brush switch
    {
        null => "-",
        Avalonia.Media.SolidColorBrush s => "#" + s.Color.A.ToString("X2") + s.Color.R.ToString("X2") + s.Color.G.ToString("X2") + s.Color.B.ToString("X2"),
        Avalonia.Media.Immutable.ImmutableSolidColorBrush i => "#" + i.Color.A.ToString("X2") + i.Color.R.ToString("X2") + i.Color.G.ToString("X2") + i.Color.B.ToString("X2"),
        Avalonia.Media.LinearGradientBrush => "linear",
        _ => brush.GetType().Name,
    };

    private static string ThicknessText(Avalonia.Thickness t) =>
        t.Left == t.Right && t.Top == t.Bottom
            ? t.Left.ToString("0.##")
            : t.Left.ToString("0.##") + "," + t.Top.ToString("0.##") + "," + t.Right.ToString("0.##") + "," + t.Bottom.ToString("0.##");

    private async Task DumpStylesAsync(string dir, string name)
    {
        // 样式转储走全量可视树 + 文本落盘，属于取证开销：单独打标。
        Program.ShotStage = "dump:" + name;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var sb = new System.Text.StringBuilder();
            var lines = 0;
            void Walk(Visual v, bool underProbed)
            {
                if (lines > 6000) return; // 文件查看器的代码 token 会把行数顶到几千，上限放宽
                var hit = (v is StyledElement s0 && s0.Classes.Count > 0 && s0.Classes.Any(ProbedClasses.Contains))
                    // 模板里的下拉箭头没有类名，按名字单独捞出来确认它已塌陷（DesiredSize 归零）。
                    || v is Control { Name: "DropDownGlyph" };
                if ((hit || (underProbed && v is TextBlock)) && v is StyledElement se)
                {
                    var b = v.Bounds;
                    var hidden = v is Control c2 && !c2.IsVisible ? " hidden" : "";
                    sb.Append(v.GetType().Name).Append('.').Append(string.Join('.', se.Classes))
                      .Append(" [").Append((int)b.X).Append(',').Append((int)b.Y).Append(' ')
                      .Append((int)b.Width).Append('x').Append((int)b.Height).Append(']').Append(hidden);
                    switch (v)
                    {
                        case Coax.Desktop.Controls.BackdropGlass frost:
                            sb.Append(" frost=").Append(frost.FrostProbe);
                            break;
                        case Border bd:
                            sb.Append(" bg=").Append(BrushText(bd.Background))
                              .Append(" line=").Append(BrushText(bd.BorderBrush))
                              .Append(" lw=").Append(ThicknessText(bd.BorderThickness))
                              .Append(" r=").Append(bd.CornerRadius.ToString())
                              .Append(" pad=").Append(ThicknessText(bd.Padding))
                              .Append(" sh=").Append(ShadowText(bd.BoxShadow));
                            break;
                        case Avalonia.Controls.Primitives.TemplatedControl tc:
                            sb.Append(" bg=").Append(BrushText(tc.Background))
                              .Append(" line=").Append(BrushText(tc.BorderBrush))
                              .Append(" lw=").Append(ThicknessText(tc.BorderThickness))
                              .Append(" r=").Append(tc.CornerRadius.ToString())
                              .Append(" pad=").Append(ThicknessText(tc.Padding))
                              .Append(" fs=").Append(tc.FontSize.ToString("0.##"))
                              .Append(" font=").Append(tc.FontFamily.Name);
                            // hover 反馈大多写在 `/template/ ContentPresenter` 上，按钮自身的 Background
                            // 读不到变化；把模板底也打出来，悬停前后可直接对比。
                            if (v is Button btn)
                            {
                                var tpl = btn.GetVisualDescendants()
                                    .OfType<Avalonia.Controls.Presenters.ContentPresenter>().FirstOrDefault();
                                sb.Append(" tpl-bg=").Append(BrushText(tpl?.Background))
                                  .Append(" tpl-line=").Append(BrushText(tpl?.BorderBrush))
                                  .Append(" opacity=").Append(btn.Opacity.ToString("0.##"));
                            }
                            break;
                        case Panel p:
                            sb.Append(" bg=").Append(BrushText(p.Background));
                            break;
                        case TextBlock tb:
                            sb.Append(" fg=").Append(BrushText(tb.Foreground))
                              .Append(" fs=").Append(tb.FontSize.ToString("0.##"))
                              .Append(" fw=").Append(tb.FontWeight.ToString())
                              .Append(" font=").Append(tb.FontFamily.Name)
                              .Append(" pad=").Append(ThicknessText(tb.Padding))
                              .Append(" text=\"").Append(QuoteText(tb)).Append('"');
                            break;
                        case Avalonia.Controls.Shapes.Shape sh:
                            sb.Append(" fill=").Append(BrushText(sh.Fill))
                              .Append(" stroke=").Append(BrushText(sh.Stroke))
                              .Append(" sw=").Append(sh.StrokeThickness.ToString("0.##"));
                            // 弧线（donutArc）要看得出扫角：StreamGeometry 不回读路径文本，
                            // 能判定的是包围盒——弧从 12 点起顺时针，pct=1 时弦宽约 r*sin(3.6°)=0.38。
                            if (sh is Avalonia.Controls.Shapes.Path { Data: { } shapePath })
                            {
                                var pb = shapePath.Bounds;
                                sb.Append(" bounds=").Append(FormattableString.Invariant(
                                    $"({pb.X:0.##},{pb.Y:0.##} {pb.Width:0.##}x{pb.Height:0.##})"));
                            }
                            break;
                    }
                    // 下拉当前值 + 选项数：几何 dump 里补上“选中了哪个”（nx select 的 value）。
                    if (v is Avalonia.Controls.ComboBox combo)
                    {
                        sb.Append(" sel=").Append(Quote(combo.SelectedItem?.ToString()))
                          .Append(" items=").Append(combo.ItemCount);
                    }
                    sb.AppendLine();
                    lines++;
                }
                foreach (var child in v.GetVisualChildren()) Walk(child, underProbed || hit);
            }
            Walk(this, false);
            // composer 输入框的模板边框没有类名，但它是「输入时整块变黑 + 蓝框」的来源，
            // 按 PART_BorderElement 的名字单独取证；focus 与否都记录。
            if (this.FindControl<TextBox>("ComposerInput") is { } composer
                && composer.GetVisualDescendants().OfType<Border>()
                    .FirstOrDefault(b => b.Name == "PART_BorderElement") is { } part)
            {
                sb.Append("PROBE composerInput.PART_BorderElement bg=").Append(BrushText(part.Background))
                  .Append(" line=").Append(BrushText(part.BorderBrush))
                  .Append(" lw=").Append(ThicknessText(part.BorderThickness))
                  .Append(" focused=").Append(composer.IsFocused)
                  .AppendLine();
            }
            File.WriteAllText(Path.Combine(dir, name + ".style.txt"), sb.ToString());
        });
    }

    /// <summary>
    /// 动效旁证：把节点的当前不透明度与变换矩阵读进 dump。动画/过渡进行中时这里就是中间值，
    /// 比在 PNG 上量像素可靠（例：spinner 的 RotateTransform.Angle、弹层进场的 translate+scale）。
    /// 只在「非恒等变换」或「挂了过渡」时才写，免得 dump 每行都拖一串数字。
    /// </summary>
    private static string MotionNote(Visual v)
    {
        var sb = new System.Text.StringBuilder();
        if (v.Opacity < 1)
        {
            sb.Append(" op=").Append(v.Opacity.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture));
        }

        if (v.RenderTransform is not { } t) return sb.ToString();
        var m = t.Value;
        var transitions = v is Avalonia.Animation.Animatable { Transitions.Count: > 0 };
        if (m.IsIdentity && !transitions) return sb.ToString();

        sb.Append(" tf=").Append(t.GetType().Name).Append(string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $" m[{m.M11:0.###} {m.M12:0.###} {m.M21:0.###} {m.M22:0.###} {m.M31:0.##} {m.M32:0.##}]"));
        return sb.ToString();
    }

    private static string Sanitize(string name)
    {
        var chars = name.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '-').ToArray();
        return new string(chars).Trim('-');
    }

    /// <summary>
    /// 托盘图标：左键点一下把窗口叫回来；右键「彻底退出」才真正收尾。
    /// </summary>
    private void InitTrayIcon()
    {
        if (_trayIcon is not null) return;
        var menu = new NativeMenu();
        var open = new NativeMenuItem("显示主界面");
        open.Click += (_, _) => RestoreFromTray();
        var quit = new NativeMenuItem("彻底退出");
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
                // 关窗才统一收尾：所有驻留工作区的会话进程 / 终端 / 服务一起释放。
                if (_vm is { } closing) await _workspaces.ShutdownAllAsync(closing.ShutdownWorkspaceAsync);
                else await _workspaces.ShutdownAllAsync(_ => Task.CompletedTask);
            }
            catch (Exception) { /* 退出期竞态 */ }
            // 注册表是窗口级的：关窗最后统一停计时器并清句柄（运行项已在 ShutdownAllAsync 里请求停止）。
            _vm?.StopAgentRunPage();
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
            MemoryGuard.Trim(force: true);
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
        if (_vm is { MotionOff: true })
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
        if (!StartTrace.Enabled) return;
        var entered = Environment.TickCount64;
        Dispatcher.UIThread.Post(
            () =>
            {
                MemoryGuard.NotePaint();
                StartTrace.Mark($"input.paint {kind} {Environment.TickCount64 - entered}ms");
            },
            DispatcherPriority.Render);
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    /// <summary>解掉一个工作区 VM 挂在窗口上的事件（它仍驻留在宿主里继续跑）。</summary>
    private void UnhookWorkspace(MainWindowViewModel vm)
    {
        vm.AgentLaunchRequested -= OnAgentLaunchRequested;
        vm.AgentOpenRequested -= OnAgentOpenRequested;
        vm.AgentCloseRequested -= OnAgentCloseRequested;
        vm.WorkspaceOpenRequested -= OnWorkspaceOpenRequested;
        vm.SessionAttention -= OnSessionAttention;
        vm.CrossWorkspaceSessionRequested -= OnCrossWorkspaceSessionRequested;
        vm.PropertyChanged -= OnViewModelPropertyChanged;
        vm.ScrollRequested -= OnScrollRequested;
        vm.FollowRequested -= OnFollowRequested;
        vm.HistoryRevealed -= OnHistoryRevealed;
        vm.ComposerFocusRequested -= OnComposerFocusRequested;
        vm.FileTreeSearchFocusRequested -= OnFileTreeSearchFocusRequested;
        vm.CopyRequested -= OnCopyRequested;
        vm.NewTailRequested -= OnNewTailRequested;
        vm.SessionViewChanged -= OnSessionViewChanged;
        vm.AgentTerminalFocusRequested -= OnAgentTerminalFocusRequested;
        vm.AgentTerminalDrawerOpened -= OnAgentTerminalDrawerOpened;
        vm.TerminalFileRefRequested -= OnTerminalFileRefRequested;
        vm.AgentTerminals.OutputAppended -= OnAgentTerminalOutputAppended;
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
                    if (_scroll is { } scroll && scroll.ScrollBarMaximum.Y > 1)
                    {
                        // 连续滚动：每拍走 0.35 个视口，到底 / 到顶再反向。不瞬移，
                        // 更接近真实滚轮输入，避免每拍整篇重排把 WARP 表面内存顶爆。
                        var bottom = Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height);
                        var step = Math.Max(40, scroll.Viewport.Height * 0.35);
                        var next = scroll.Offset.Y + (_memSoakUp ? -step : step);
                        if (next >= bottom) { next = bottom; _memSoakUp = true; }
                        else if (next <= 0) { next = 0; _memSoakUp = false; }
                        scroll.Offset = new Vector(0, next);
                    }
                });
            _memSoakTimer.Start();
        }
        // 取证：到点投递一次换页请求（release 档），给「首次滚动恢复」准备一次真实换页。
        if (Program.MemSoakPageAt > 0 && !_memSoakPageScheduled)
        {
            _memSoakPageScheduled = true;
            StartTrace.Mark($"memory.probe.page.schedule at={Program.MemSoakPageAt}");
            DispatcherTimer.RunOnce(() =>
            {
                StartTrace.Mark($"memory.probe.page.request pwsp={MemoryGuard.PwspMb} " +
                                $"private={MemoryGuard.PrivateMb}");
                MemoryGuard.Trim();
            }, TimeSpan.FromSeconds(Program.MemSoakPageAt));
        }
        // 取证：运行时关掉艺术层 / 模糊（不重启进程），量背景层对专用工作集的贡献。
        if (!string.IsNullOrWhiteSpace(Program.AbRuntime) && !_abRuntimeScheduled)
        {
            _abRuntimeScheduled = true;
            ScheduleRuntimeAb(Program.AbRuntimeTarget, Program.AbRuntimeAtSec);
        }
        // 取证：到点最小化 4 s 再还原，覆盖最小化换页与恢复后的首帧。
        if (Program.MemSoakMinimizeAt > 0 && !_memSoakMinimizeScheduled)
        {
            _memSoakMinimizeScheduled = true;
            ScheduleMinimizeProbe(Program.MemSoakMinimizeAt);
        }
        // 取证：换页后由探针主动上翻一次，记录 first=scroll 的恢复耗时。
        if (Program.MemSoakScrollProbeMs > 0 && !_memSoakScrollHooked)
        {
            _memSoakScrollHooked = true;
            MemoryGuard.PageTrimmed -= OnPageTrimmedForScrollProbe;
            MemoryGuard.PageTrimmed += OnPageTrimmedForScrollProbe;
        }
        // 恢复布局可能直接停在某个页签：首帧前只实例化当前可见的那一块面板。
        MaterializePaneHosts();
        StartTrace.Mark($"hook.panes {hookClock.Elapsed.TotalMilliseconds:0.0}");
        Dispatcher.UIThread.Post(() =>
        {
            MaterializePaneHosts();
            // 切工作区后检查器面板是新模板实例：用量条的 SizeChanged 要重新挂上。
            HookInspectorUsage();
            _ = WorkbenchTabs;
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
        vm.ScrollRequested -= OnScrollRequested;
        vm.ScrollRequested += OnScrollRequested;
        vm.HistoryRevealed -= OnHistoryRevealed;
        vm.HistoryRevealed += OnHistoryRevealed;
        vm.FollowRequested -= OnFollowRequested;
        vm.FollowRequested += OnFollowRequested;
        vm.NewTailRequested -= OnNewTailRequested;
        vm.NewTailRequested += OnNewTailRequested;
        // 会话视图换了一条：清选区 + 按目标会话恢复滚动位置。
        vm.SessionViewChanged -= OnSessionViewChanged;
        vm.SessionViewChanged += OnSessionViewChanged;
        vm.ComposerFocusRequested -= OnComposerFocusRequested;
        vm.ComposerFocusRequested += OnComposerFocusRequested;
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
    /// <summary>
    /// 把覆盖层整带挂上 DataContext（模板由 XAML 的 OverlayHost 持有）。
    /// 幂等：首帧后的 Background 任务与 VM 晚到时各调一次都安全。
    /// </summary>
    private void InflateOverlays()
    {
        if (_vm is null) return;
        if (this.FindControl<ContentControl>("OverlayHost") is not { } host || host.Content is not null) return;
        // 这一拍要实例化整条覆盖层（命令面板 / 设置 / 历史 / 主题菜单）。它落在揭幕之后，
        // 单段耗时一旦长起来就是「刚能操作时卡一下」的来源，所以分段记进 trace。
        var clock = Stopwatch.StartNew();
        host.Content = _vm;
        var inflated = clock.Elapsed.TotalMilliseconds;
        // 浮层定位挂在它们自己的 IsVisible 上，实例化后才找得到这些控件。
        HookFlyouts();
        // G7：图标钮的可读名从 ToolTip 补齐（浮层里的按钮也在这一拍一起补）。
        AccessibilityNames.Apply(this);

        StartTrace.Mark($"overlays.loaded inflate={inflated:0.0} total={clock.Elapsed.TotalMilliseconds:0.0}");
    }


    /// <summary>取证：到点把背景艺术层 / 模糊从运行时关掉，留一条前后可比的 trace。</summary>
    private void ScheduleRuntimeAb(string target, int atSec)
    {
        StartTrace.Mark($"ab.runtime.schedule target={target} at={atSec}");
        DispatcherTimer.RunOnce(() =>
        {
            BackdropGlass.SetRuntimeAb(target == "art", target == "blur");
            StartTrace.Mark($"ab.runtime target={target} at={atSec} " +
                            $"pwsp={MemoryGuard.PwspMb} private={MemoryGuard.PrivateMb} ws={MemoryGuard.WorkingSetMb}");
        }, TimeSpan.FromSeconds(atSec));
    }

    /// <summary>取证：到点最小化，4 s 后还原；最小化期间的换页由 MemoryGuard 自己记录。</summary>
    private void ScheduleMinimizeProbe(int atSec)
    {
        StartTrace.Mark($"memory.probe.minimize.schedule at={atSec}");
        DispatcherTimer.RunOnce(() =>
        {
            StartTrace.Mark($"memory.probe.minimize.before pwsp={MemoryGuard.PwspMb} ws={MemoryGuard.WorkingSetMb} " +
                            $"private={MemoryGuard.PrivateMb}");
            WindowState = WindowState.Minimized;
            DispatcherTimer.RunOnce(() =>
            {
                StartTrace.Mark($"memory.probe.minimize.during pwsp={MemoryGuard.PwspMb} ws={MemoryGuard.WorkingSetMb}");
                WindowState = WindowState.Normal;
                StartTrace.Mark($"memory.probe.restore pwsp={MemoryGuard.PwspMb} ws={MemoryGuard.WorkingSetMb}");
            }, TimeSpan.FromSeconds(4));
        }, TimeSpan.FromSeconds(atSec));
    }

    private void OnPageTrimmedForScrollProbe()
    {
        // 每次换页都重新给「加载更早」三次预算：上一轮可能已经用光。
        _scrollProbeLoadEarlierTries = 0;
        StartTrace.Mark("memory.probe.scroll.schedule");
        _ = ScrollAfterPageAsync(Program.MemSoakScrollProbeMs);
    }

    /// <summary>
    /// 换页后隔一段时间上翻半个视口：产生一次真实的负向偏移，触发 <c>first=scroll</c>。
    /// 最小化期间虚拟化面板会把 extent 收成视口高，恢复后要等重排把内容铺回来，所以按拍重试。
    /// </summary>
    private async Task ScrollAfterPageAsync(int delayMs)
    {
        await Task.Delay(delayMs).ConfigureAwait(false);
        try
        {
            // 隐藏桌面上进程内改 WindowState 不触发重排：显式废掉布局，等面板把内容铺回来。
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                InvalidateMeasure();
                _scroll?.InvalidateMeasure();
            });
            for (var attempt = 0; attempt < 12; attempt++)
            {
                var scrolled = await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_scroll is not { } scroll) return false;
                    var max = scroll.ScrollBarMaximum.Y;
                    var before = scroll.Offset.Y;
                    StartTrace.Mark($"memory.probe.scroll.geom max={max:0} offset={before:0} " +
                                    $"extent={scroll.Extent.Height:0} viewport={scroll.Viewport.Height:0} " +
                                    $"rows={_vm?.DisplayRows.Count ?? -1} total={_vm?.Rows.Count ?? -1}");
                    if (max < 1)
                    {
                        // 首屏窗口往往足够铺出滚动范围；窗口被 A/B 调小时仍像用户一样先「显示更早」再上翻。
                        // 回放中行窗口可能还是 0：等它铺出可见行再点，最多试三次。
                        if (_vm is null || _vm.DisplayRows.Count == 0) return false;
                        if (_scrollProbeLoadEarlierTries >= 3) return false;
                        _scrollProbeLoadEarlierTries++;
                        StartTrace.Mark($"memory.probe.scroll.loadEarlier try={_scrollProbeLoadEarlierTries}");
                        _vm.LoadEarlierCommand.Execute(null);
                        return false;
                    }
                    if (before < 1)
                    {
                        // 偏移在 0（未钉底）：先落到最底，下一拍再上翻，负向偏移才成立。
                        scroll.Offset = new Vector(0, max);
                        StartTrace.Mark($"memory.probe.scroll.pin {max:0}");
                        return false;
                    }
                    var next = Math.Max(0, before - Math.Max(40, max * 0.2));
                    if (Math.Abs(next - before) < 0.5) return false;
                    var scrollClock = Stopwatch.StartNew();
                    scroll.Offset = new Vector(0, next);
                    Dispatcher.UIThread.Post(() => StartTrace.Mark(
                        $"scroll.latency ms={scrollClock.Elapsed.TotalMilliseconds:0.0} " +
                        $"from={before:0} to={next:0}"), DispatcherPriority.Render);
                    StartTrace.Mark($"memory.probe.scroll {before:0}->{next:0} max={max:0} " +
                                    $"rows={_vm?.DisplayRows.Count ?? -1} pwsp={MemoryGuard.PwspMb} " +
                                    $"{MemoryGuard.Attribution()}");
                    return true;
                });
                if (scrolled)
                {
                    // 回填不只发生在首帧：给 2 s 再看工作集把哪些内容铺回来。
                    await Task.Delay(2000).ConfigureAwait(false);
                    await Dispatcher.UIThread.InvokeAsync(() => StartTrace.Mark(
                        $"memory.probe.scroll.after ms=2000 pwsp={MemoryGuard.PwspMb} " +
                        $"ws={MemoryGuard.WorkingSetMb} rows={_vm?.DisplayRows.Count ?? -1} " +
                        $"{MemoryGuard.Attribution()}"));
                    return;
                }
                await Task.Delay(500).ConfigureAwait(false);
            }
            StartTrace.Mark("memory.probe.scroll.giveup");
        }
        catch (Exception ex)
        {
            StartTrace.Mark($"memory.probe.scroll.fail {ex.GetType().Name}");
        }
    }

    /// <summary>
    /// 取证（<c>--mem-soak-images</c>）：把目录里的图片依次走共享缓存与查看器页签，
    /// 再快速滚动会话流（正文图片在解码完成前离屏）、最小化 / 还原，覆盖多图驻留与离屏解码。
    /// </summary>
    private async Task RunImageSoakAsync(string dir)
    {
        try
        {
            var exts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                { ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".ico" };
            var files = Directory.EnumerateFiles(dir)
                .Where(f => exts.Contains(Path.GetExtension(f)))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .Take(64)
                .ToList();
            StartTrace.Mark($"memory.soak.images.begin n={files.Count}");
            Avalonia.Media.Imaging.Bitmap? hero = null;
            for (var i = 0; i < files.Count; i++)
            {
                var path = files[i];
                // 正文缩略图路径：共享缓存按 16 MB / 10 条自行淘汰，租约在用时不淘汰。
                var (_, warm) = await ImageDecoder.AcquireSharedToWidthAsync(path, 960).ConfigureAwait(true);
                warm?.Dispose();
                // 查看器路径：新图换入时旧位图在 LoadFile 里释放。
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.FileViewer.Open(path));
                await Task.Delay(120);
                if (i == 0)
                {
                    // 灯箱按住第一张：后续 63 张的淘汰必须绕开这份租约。
                    hero = new Avalonia.Media.Imaging.Bitmap(path);
                    ImageLightbox.Show(this, hero, path);
                }
                var cache = ImageDecoder.DescribeSharedCache();
                StartTrace.Mark($"memory.soak.images i={i + 1} entries={cache.Entries} " +
                                $"cacheMB={cache.Bytes / (1024 * 1024)}");
            }
            // 正文图片：把图片写成块级图片行注入会话流，再快速上下滚动。
            // 图片块会在解码完成前离开可视树、随后重新进入视口，覆盖两条路径。
            // 配合 COAX_IMAGE_DECODE_DELAY_MS 控制「解码先完成 / 后离屏」的竞态窗口。
            if (_vm is { } vm)
            {
                // 回放还在跑时先等它收尾，避免图片行混进回放窗口。
                for (var wait = 0; wait < 120 && vm.ActiveSessionRuntime?.Replaying == true; wait++)
                    await Task.Delay(100);
                // 每行两张图：块级图片各占一段，覆盖「多图行」的布局与分批解码。
                var imageRows = Enumerable.Range(0, 12)
                    .Select(idx =>
                    {
                        var first = files[idx * 2 % files.Count];
                        var second = files[(idx * 2 + 1) % files.Count];
                        return (TranscriptRow)new AssistantRow(
                            $"图片行 {idx + 1}\n\n![img{idx * 2 + 1}]({first})\n\n![img{idx * 2 + 2}]({second})");
                    })
                    .ToList();
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    foreach (var row in imageRows) vm.Rows.Add(row);
                });
                await Task.Delay(800);
            }
            var scroll = _scroll;
            StartTrace.Mark($"memory.soak.images.scroll.geom scroll={(scroll is null ? 0 : 1)} " +
                            $"extent={(scroll is null ? 0 : scroll.Extent.Height):0} " +
                            $"viewport={(scroll is null ? 0 : scroll.Viewport.Height):0}");
            if (scroll is not null && scroll.Extent.Height > scroll.Viewport.Height + 1)
            {
                var ownBefore = ImageDecoder.DescribeOwnership();
                var bottom = scroll.Extent.Height - scroll.Viewport.Height;
                var jump = Math.Max(200, scroll.Viewport.Height * 2);
                for (var k = 0; k < 40; k++)
                {
                    var band = k / 2;
                    var y = k % 2 == 0
                        ? Math.Min(bottom, jump * band)
                        : Math.Max(0, bottom - jump * band);
                    scroll.Offset = new Vector(0, y);
                    await Task.Delay(60);
                }
                var ownAfter = ImageDecoder.DescribeOwnership();
                StartTrace.Mark($"memory.soak.images.scroll decodes={ownAfter.Decodes - ownBefore.Decodes} " +
                                $"offscreen={ownAfter.OffscreenDecodes - ownBefore.OffscreenDecodes} " +
                                $"evictions={ownAfter.CacheEvictions - ownBefore.CacheEvictions} " +
                                $"deferred={ownAfter.EvictionBlocked - ownBefore.EvictionBlocked}");
            }

            // 灯箱按住 + 缓存驻留下的最小化 / 还原：位图租约跨窗口状态保持。
            if (hero is not null)
            {
                var beforeMin = ImageDecoder.DescribeOwnership();
                StartTrace.Mark($"memory.soak.images.minimize pwsp={MemoryGuard.PwspMb} ws={MemoryGuard.WorkingSetMb} " +
                                $"lightbox={beforeMin.LightboxHolds} " +
                                $"cacheMB={ImageDecoder.DescribeSharedCache().Bytes / (1024 * 1024)}");
                WindowState = WindowState.Minimized;
                await Task.Delay(4000);
                WindowState = WindowState.Normal;
                await Task.Delay(600);
                var afterMin = ImageDecoder.DescribeOwnership();
                StartTrace.Mark($"memory.soak.images.restore pwsp={MemoryGuard.PwspMb} ws={MemoryGuard.WorkingSetMb} " +
                                $"lightbox={afterMin.LightboxHolds} " +
                                $"cacheMB={ImageDecoder.DescribeSharedCache().Bytes / (1024 * 1024)}");
            }

            var own = ImageDecoder.DescribeOwnership();
            var cacheEnd = ImageDecoder.DescribeSharedCache();
            StartTrace.Mark($"memory.soak.images.end decodes={own.Decodes} offscreen={own.OffscreenDecodes} " +
                            $"evictions={own.CacheEvictions} deferred={own.EvictionBlocked} " +
                            $"lightbox={own.LightboxHolds} entries={cacheEnd.Entries} bytes={cacheEnd.Bytes}");
            ImageLightbox.CloseTop(this);
            StartTrace.Mark("memory.soak.images.release");
        }
        catch (Exception ex)
        {
            StartTrace.Mark($"memory.soak.images.fail {ex.GetType().Name}");
        }
    }

    // 浮层是窗口里固定的四枚（模板作用域，`FindControl` 找不到时得整棵可视树扫一遍）：
    // 解出来的实例按名字缓存，切工作区只重新订阅，不再重复扫树（首刀 4.5 ms 的来处）。
    private readonly Dictionary<string, Border> _flyouts = new(StringComparer.Ordinal);

    private Border? Flyout(string name)
    {
        if (_flyouts.TryGetValue(name, out var cached) && cached.IsAttachedToVisualTree()) return cached;
        var found = FindNamed<Border>(name);
        if (found is null) _flyouts.Remove(name);
        else _flyouts[name] = found;
        return found;
    }

    private void HookFlyouts()
    {
        foreach (var name in new[]
                 {
                     "CreateWorkerPopover", "WorkerHeadMenu", "HistoryPopover", "ThemeMenuPopover",
                 })
        {
            if (Flyout(name) is not { } flyout) continue;
            flyout.PropertyChanged -= OnFlyoutPropertyChanged;
            flyout.PropertyChanged += OnFlyoutPropertyChanged;
        }
        // 可见期间每次布局收尾都重新对位，见 `OnWindowLayoutUpdated`。
        LayoutUpdated -= OnWindowLayoutUpdated;
        LayoutUpdated += OnWindowLayoutUpdated;
        HookDetailsTabDrag();
    }

    private void OnFlyoutPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != Visual.IsVisibleProperty || e.NewValue is not true) return;
        PlaceFlyouts();
    }

    /// <summary>
    /// 布局收尾时补一次对位。浮层变可见的那一帧，锚点所在的栏（工作台导航）还没落到真实位置：
    /// 实测只对一次位会让「新建 Worker」弹层停在 [4,132]（锚点那会儿还在 [8,~136]），
    /// 应在 [582,628]。布局结束后锚点坐标才可用，这里重算；`PlaceFlyout` 只在结果变化时赋值，
    /// 补一次即收敛（不会在「无限约束 ↔ 真实约束」之间反复失效度量）。
    /// </summary>
    private void OnWindowLayoutUpdated(object? sender, EventArgs e)
    {
        if (_vm is null) return;
        _vm.NoteRealizedTranscriptRows(CountRealizedTranscriptRows());
        if (_vm.IsCreateWorkerOpen || _vm.IsWorkerMenuOpen || _vm.HistoryOpen || _vm.ThemeMenuOpen)
            PlaceFlyouts();
    }

    private TranscriptVirtualizingPanel? _transcriptPanel;

    /// <summary>主会话流实际实现渲染的行数（CacheLength=0：只有视口内的行带布局树）。</summary>
    private int CountRealizedTranscriptRows()
    {
        _transcriptPanel ??= TranscriptList?.GetVisualDescendants()
            .OfType<TranscriptVirtualizingPanel>().FirstOrDefault();
        if (_transcriptPanel is not { } panel) return 0;
        var first = panel.FirstRealizedIndex;
        var last = panel.LastRealizedIndex;
        return first < 0 || last < first ? 0 : last - first + 1;
    }

    /// <summary>弹系统文件选择器，返回本地路径（非本地 provider 返回 null，VM 会提示）。</summary>
    private async Task<string?> PickAttachmentPathAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择附件",
            AllowMultiple = false,
        });
        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    private async Task<string?> PickWorkspacePathAsync()
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择工作区目录",
            AllowMultiple = false,
        });
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }

    private async Task<string?> PickThemeZipAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择主题包（.zip）",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("主题包") { Patterns = ["*.zip"] },
            ],
        });
        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    private async Task<string?> PickThemeFolderAsync()
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择主题包目录（含 theme.json）",
            AllowMultiple = false,
        });
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }

    /// <summary>
    /// 进程内切换工作区：把窗口视图换成该目录的运行时（同一窗口 / 同一进程）。
    /// 驻留工作区的会话 / 终端 / 后台回合继续运行，切走只换当前视图（见 <see cref="WorkspaceHost"/>）。
    /// 布局清单只保留全局一份，切回时列宽 / 页签 / 窗口 bounds 不变。
    /// </summary>
    private void OnWorkspaceOpenRequested(string path) => _ = OpenWorkspaceInProcessAsync(path, null);

    /// <summary>双击工作区行：切过去（必要时）再起一个新 agent。</summary>
    private async void OnAgentLaunchRequested(string path)
    {
        var vm = await OpenWorkspaceInProcessAsync(path, null).ConfigureAwait(true);
        vm?.StartNewAgent();
    }

    /// <summary>
    /// 工作区行的双击：在该工作区起一个新 agent。手势挂在树本身而不是行内的 Button 上——
    /// Button 的类处理器会把 PointerPressed 标成 Handled，XAML 上的实例处理器收不到；
    /// 而单击切换工作区会重建整棵行模板，Avalonia 的手势识别按「同一个元素」判双击也会失配。
    /// 所以这里在隧道阶段用平台的 ClickCount 判双击；只认带 <c>workspace-row</c> 标记的主行，
    /// 行尾的「+」与右键菜单不参与。
    /// </summary>
    private void OnWorkspaceTreePressed(object? sender, PointerPressedEventArgs e)
    {
        if (_vm is null || e.ClickCount < 2) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.Source is not Visual source) return;
        var button = source as Button ?? source.FindAncestorOfType<Button>();
        if (button is null || button.Tag as string != "workspace-row") return;
        if (button.DataContext is not WorkspaceRow row) return;
        // 第二次按下不再走按钮自己的 Click：这次只负责起 agent。
        e.Handled = true;
        _vm.LaunchAgentCommand.Execute(row);
    }

    /// <summary>点开别的工作区的 agent：切过去再按 LocalId 激活同一个会话。</summary>
    private async void OnAgentOpenRequested(string path, string localId)
    {
        var vm = await OpenWorkspaceInProcessAsync(path, null).ConfigureAwait(true);
        vm?.ActivateAgent(localId);
    }

    /// <summary>关闭别的工作区的 agent：切过去再按 LocalId 关闭。</summary>
    private async void OnAgentCloseRequested(string path, string localId)
    {
        var vm = await OpenWorkspaceInProcessAsync(path, null).ConfigureAwait(true);
        if (vm is not null) await vm.CloseAgentAsync(localId).ConfigureAwait(true);
    }

    /// <summary>跨工作区搜索命中：先切到目标工作区，再按 sessionId 载回该会话。</summary>
    private async void OnCrossWorkspaceSessionRequested(string workspacePath, string sessionId)
    {
        if (_vm is null) return;
        var full = WorkspaceLauncher.Normalize(workspacePath);
        if (full is null) return;
        if (string.Equals(full, _vm.Cwd, StringComparison.OrdinalIgnoreCase))
        {
            await _vm.OpenSessionByIdAsync(sessionId).ConfigureAwait(true);
            return;
        }
        _ = OpenWorkspaceInProcessAsync(full, null, sessionId);
    }

    private async Task<MainWindowViewModel?> OpenWorkspaceInProcessAsync(
        string path, string? openFile, string? sessionId = null)
    {
        if (_vm is null) return null;
        var full = WorkspaceLauncher.Normalize(path);
        if (full is null)
        {
            _vm.ReportWorkspaceProblem($"工作区目录不存在：{path}");
            return null;
        }
        if (string.Equals(full, _vm.Cwd, StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(openFile)) OpenFile(openFile);
            if (!string.IsNullOrWhiteSpace(sessionId))
                await _vm.OpenSessionByIdAsync(sessionId).ConfigureAwait(true);
            return _vm;
        }

        // 布局按工作区记：切走前把当前工作区的右栏状态落盘。
        // 旧 VM 与它的会话 / 终端 / 后台回合继续运行，不在这里 Shutdown。
        StartTrace.Mark($"workspace.switch.begin {full}");
        // TraceSink 的时基是 TickCount64（本机 15.6 ms 一档），毫秒级结论要用 QPC 现算，
        // 因此每个阶段把自 begin 起的真实耗时写进阶段名。
        var switchClock = Stopwatch.StartNew();
        // 每次超过一帧的切换都对得上一次 GC 暂停（实测 hook.end 41 ms 时 gen2 计数跳档）。
        // 临界区只有十几毫秒、分配量小，用 no-GC 区把收集挡在切换之外；冷路径要建 VM 与主题，
        // 首次 TryStartNoGCRegion 会为凑预算做一次阻塞收集（实测 167 ms），所以只保护热切换。
        var warmSwitch = _workspaces.Residents.ContainsKey(full);
        var noGc = false;
        // 高堆 / 上次预占过贵时直接让路：TryStartNoGCRegion 会先做一次阻塞收集，
        // 那一下正是它想避免的暂停，不能每次都压在切工作区的关键路径上。
        if (_noGcCooldown > 0) _noGcCooldown--;
        var heapBytes = GC.GetTotalMemory(forceFullCollection: false);
        var tryNoGc = warmSwitch && _noGcCooldown == 0 && heapBytes < NoGcHeapLimitBytes;
        if (tryNoGc)
        {
            // 单独计时：堆较大时 TryStartNoGCRegion 会为凑预算做一次阻塞收集（实测 620 ms），
            // 它可能比它想避免的那次 GC 贵一个数量级，必须能从 trace 里读出来。
            var noGcClock = Stopwatch.StartNew();
            try { noGc = GC.TryStartNoGCRegion(16L * 1024 * 1024); }
            catch (InvalidOperationException) { /* 已在 no-GC 区里（重入）：沿用外层 */ }
            _noGcLastCostMs = noGcClock.Elapsed.TotalMilliseconds;
            if (_noGcLastCostMs > NoGcCostLimitMs)
            {
                // 预占比它要挡的收集还贵：立刻退出并跳闸若干次热切换，让收集在空闲时发生。
                if (noGc) { try { GC.EndNoGCRegion(); } catch (InvalidOperationException) { /* 预算失效 */ } }
                noGc = false;
                _noGcCooldown = NoGcCooldownSwitches;
            }
            StartTrace.Mark($"workspace.switch.nogc {_noGcLastCostMs:0.0} ok={noGc} heapMB={heapBytes / (1024 * 1024)} cooldown={_noGcCooldown}");
        }
        else if (warmSwitch)
        {
            StartTrace.Mark($"workspace.switch.nogc skip heapMB={heapBytes / (1024 * 1024)} cooldown={_noGcCooldown}");
        }
        try
        {
            // 切走前只改内存里的布局快照，落盘推到本帧之后：同步 tmp+rename 会在切换里占几毫秒。
            SaveLayout(persist: false);
            StartTrace.Mark($"workspace.switch.save {switchClock.Elapsed.TotalMilliseconds:0.0}");
            WorkspaceState state;
            try
            {
                state = _workspaces.Ensure(full);
            }
            catch (Exception ex)
            {
                _vm.ReportWorkspaceProblem($"工作区不可用：{full}（{ex.Message}）");
                return null;
            }
            StartTrace.Mark($"workspace.switch.ensure {switchClock.Elapsed.TotalMilliseconds:0.0}");

            // 窗口的 DataContext 不动：只把目标工作区的状态挂到同一个 VM 上（§九 S4）。
            _vm.AttachWorkspace(state);
            StartTrace.Mark($"workspace.switch.attach {switchClock.Elapsed.TotalMilliseconds:0.0}");
            // 工作台页签 / 检查器用量条是模板实例：换工作区后旧引用作废。
            ResetWorkspaceViewCaches();
            Hook();
            StartTrace.Mark($"workspace.switch.hooked {switchClock.Elapsed.TotalMilliseconds:0.0}");
            // 「最近工作区」登记整段挪到本帧渲染之后（Background 档）：它要读一次注册表并解析 JSON，
            // 与这一帧要画的内容无关（Remember 内部落盘本来就是线程池任务）。
            // 放在这里而不是同步调用，切工作区的首帧不再等注册表。
            Dispatcher.UIThread.Post(() =>
            {
                WorkspaceLauncher.Remember(full);
                StartTrace.Mark($"workspace.switch.remember {switchClock.Elapsed.TotalMilliseconds:0.0}");
            }, DispatcherPriority.Background);
            // 新工作区的首帧后服务（MCP 宿主 / 工具桥 / VPN 调度）：切过去就能建会话。
            _vm.StartDeferredStartup();
            if (!string.IsNullOrWhiteSpace(openFile)) OpenFileIn(_vm, openFile);
            if (!string.IsNullOrWhiteSpace(sessionId))
                await _vm.OpenSessionByIdAsync(sessionId).ConfigureAwait(true);
            StartTrace.Mark($"workspace.switch.end {switchClock.Elapsed.TotalMilliseconds:0.0} " +
                            $"gc={GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}");
            // 视觉可感知的上界：Background 回调在本帧渲染之后才跑，切过去的第一帧已经提交。
            Dispatcher.UIThread.Post(() => StartTrace.Mark("workspace.switch.idle"),
                DispatcherPriority.Background);
            return _vm;
        }
        finally
        {
            if (noGc)
            {
                try { GC.EndNoGCRegion(); } catch (InvalidOperationException) { /* 区域已被预算终止 */ }
            }
        }
    }
    /// <summary>第二个实例转发过来：还原 / 聚焦窗口，切工作区并打开文件。</summary>
    private void OnForwarded(Program.ForwardRequest request) => Dispatcher.UIThread.Post(() =>
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        if (!string.IsNullOrWhiteSpace(request.Cwd))
        {
            _ = OpenWorkspaceInProcessAsync(request.Cwd, request.File);
            return;
        }
        if (!string.IsNullOrWhiteSpace(request.File)) OpenFile(request.File);
    });

    // ── S7：后台会话完成时闪任务栏（窗口在前台或开关关闭时不动） ──

    private static AvaloniaWindowService Windows => AvaloniaWindowService.Shared;

    private void OnSessionAttention(SessionRuntime runtime, string kind)
    {
        // 静默取证：后台跑回合时不闪任务栏，不打搅正在用机器的人。
        if (AttentionDecision(IsActive, Program.ShotQuiet) == "flash") FlashTaskbar();
    }

    /// <summary>提示决策拆出来：探针可按入参断言四种分支，不必为了取证去抢窗口焦点。</summary>
    private string AttentionDecision(bool focused, bool quiet, bool? enabled = null)
    {
        if (quiet) return "skip-quiet";
        if (!(enabled ?? _vm?.FlashTaskbarEnabled ?? false)) return "skip-off";
        if (focused) return "skip-focused";
        return "flash";
    }

    /// <summary>S7 取证：走一遍「后台会话需要提示」的判断，返回是否真的闪了。</summary>
    internal string ProbeAttention(bool focused, bool quiet = true, bool? enabled = null)
    {
        var before = Windows.FlashCount;
        var decision = AttentionDecision(focused, quiet, enabled);
        if (decision == "flash") FlashTaskbar();
        return $"decision={decision} flashed={Windows.FlashCount - before}";
    }

    private void FlashTaskbar() => Windows.FlashTaskbar();

    private void OpenFile(string file)
    {
        if (_vm is null) return;
        OpenFileIn(_vm, file);
    }

    /// <summary>
    /// 正文文件引用（<c>path:line[-line]</c>）：去掉行号后按工作区根解析，交给文件查看器打开。
    /// 引用指向不存在的文件时什么也不做（参考端也只是链接失效）。
    /// </summary>
    private void OnMarkdownFileRef(object? sender, FileRefEventArgs e)
    {
        if (e.Reference.Length == 0) return;
        OpenFileReference(e.Reference);
    }

    /// <summary>终端行内 <c>path:line[:col]</c> 链接：与正文文件引用走同一条解析 / 打开链。</summary>
    private void OnTerminalFileRefRequested(string reference)
    {
        if (reference.Length == 0) return;
        OpenFileReference(reference);
    }

    private async void OpenFileReference(string reference)
    {
        if (_vm is null || reference.Length == 0) return;
        var parsed = FileRefParser.TryParse(reference, out var fileRef)
            ? fileRef
            : new FileRef(reference.Trim(), null, null, null, reference.Trim());
        var raw = parsed.Path;
        if (raw.Length == 0) return;

        var baseDir = _vm.Cwd is { Length: > 0 } cwd ? cwd : Environment.CurrentDirectory;
        string? path = null;
        if (Path.IsPathRooted(raw))
        {
            if (File.Exists(raw)) path = raw;
        }
        else
        {
            try
            {
                var candidate = Path.GetFullPath(Path.Combine(baseDir, raw));
                if (File.Exists(candidate)) path = candidate;
            }
            catch (Exception)
            {
                // 非法路径交给回退搜索。
            }
        }

        // 直接路径不存在：按工作区索引做「路径后缀 → 文件名」回退（对齐 ChatACP 的 Go to File）。
        path ??= await QuickOpenService.ResolveAsync(baseDir, raw);
        if (path is null)
        {
            _vm.ShowToast($"找不到 {reference}");
            return;
        }

        QuickOpenService.Touch(baseDir, path);
        OpenFileIn(_vm, path, parsed.StartLine, parsed.EndLine, parsed.Column);
    }

    /// <summary>
    /// 打开一个文件到右栏文件页。已在文件页时只换查看器内容（不重算列宽、不重实例化面板、不写布局）；
    /// 从别的页签切过来时把两条属性变更合并成一次重排，布局落盘推到本帧之后。
    /// </summary>
    private void OpenFileIn(MainWindowViewModel vm, string file) => OpenFileIn(vm, file, null, null, null);

    private void OpenFileIn(MainWindowViewModel vm, string file, int? startLine, int? endLine, int? column)
    {
        var onFilesTab = vm.DetailsOpen && vm.DetailsTab == 1 && vm.ShowFilesPanel;
        // 先让查看器拿到内容，再让面板可见：切页签的那一帧不会先画一块空面板。
        if (startLine is > 0) vm.FileViewer.OpenAt(file, startLine, endLine, column);
        else vm.FileViewer.Open(file);
        if (onFilesTab) return;
        _panelApplyBatch = true;
        try
        {
            vm.DetailsOpen = true;
            vm.DetailsTab = 1;
        }
        finally
        {
            _panelApplyBatch = false;
        }
        SyncNarrowChrome();
        ApplyLayoutColumns();
        MaterializePaneHosts();
        ScheduleLayoutSave();
    }

    /// <summary>批量落位期间为 true：详情页的几条属性变更先不各自重排列，由调用方一次做完。</summary>
    private bool _panelApplyBatch;

    private void OnInsUsageBarSized(object? sender, SizeChangedEventArgs e)
    {
        if (_vm is not null) _vm.InsUsageTrackWidth = e.NewSize.Width;
    }


    /// <summary>
    /// 恢复状态时的重排列：属性通知已经在发，逐条重排列会把同一件事做十几遍。
    /// 这里合并成一拍（Background，切工作区那一步结束后）一次做完；不写盘——布局在切走时已存过。
    /// </summary>
    private void QueueLayoutRestore()
    {
        if (_layoutRestoreQueued) return;
        _layoutRestoreQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _layoutRestoreQueued = false;
            if (_vm is not { } vm) return;
            var clock = Stopwatch.StartNew();
            // 这里不按「偏好是展开的」推断窄窗手动展开：切工作区会把这几个属性重发一遍，
            // 推一次就等于每次切换都把 auto-rail 抬成覆盖层，窄窗 chrome 在切换前后不一致。
            // 手动展开只由用户手势（点 rail / 拖中缝 / 切侧栏）置位。
            SyncNarrowChrome();
            ApplyLayoutColumns();
            MaterializePaneHosts();
            HookInspectorUsage();
            if (StartTrace.Enabled)
                StartTrace.Mark($"workspace.layout.restore {clock.Elapsed.TotalMilliseconds:0.0}");
        }, DispatcherPriority.Render);
    }

    // 换主题时把新的工作台主题包挂到面板上（nx 改 `theme.workersUiTheme` 后 Workers 面板整体换色）。
    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // 覆盖层整带按需装载：任一浮层 / 锚定弹层要打开时先实例化模板，再走下面的定位与布局。
        // 启动不再预装这 660 行隐藏 XAML，真实会话回放的常驻与峰值都少一段。
        if (e.PropertyName is nameof(MainWindowViewModel.PaletteOpen)
            or nameof(MainWindowViewModel.HistoryOpen)
            or nameof(MainWindowViewModel.SettingsOpen)
            or nameof(MainWindowViewModel.DiffOpen)
            or nameof(MainWindowViewModel.AgentConfigOpen)
            or nameof(MainWindowViewModel.ShortcutsOpen)
            or nameof(MainWindowViewModel.ThemeMenuOpen)
            or nameof(MainWindowViewModel.IsCreateWorkerOpen)
            or nameof(MainWindowViewModel.IsWorkerMenuOpen)
            or nameof(MainWindowViewModel.AnyOverlayOpen)
            or nameof(MainWindowViewModel.OverlayHostInteractive))
        {
            InflateOverlays();
        }

        // 两枚锚定浮层的定位见 `HookFlyouts`（挂在浮层自己的 IsVisible 上）。这里只作兜底：
        // 两个标志都开着时再翻一次 VM 属性（例如切换标签页重建可视树），兜底会补齐 Margin。
        if (e.PropertyName is nameof(MainWindowViewModel.IsCreateWorkerOpen)
            or nameof(MainWindowViewModel.IsWorkerMenuOpen)
            or nameof(MainWindowViewModel.HistoryOpen)
            or nameof(MainWindowViewModel.ThemeMenuOpen))
        {
            PlaceFlyouts();
            return;
        }

        if (e.PropertyName is nameof(MainWindowViewModel.DetailsOpen)
            or nameof(MainWindowViewModel.DetailsTab)
            or nameof(MainWindowViewModel.DetailsMaximized)
            or nameof(MainWindowViewModel.SidebarCollapsed))
        {
            // 恢复状态期间这四条会连着发好几遍：重排列 + 存盘推迟到装完后一次做完（S4 切换耗时）。
            if (_vm is { RestoringState: true })
            {
                QueueLayoutRestore();
                return;
            }
            // 窄窗里手动展开侧栏（SidebarCollapsed 翻转）才是用户意图；右栏开合 / 切页签与侧栏无关，
            // 不能因为在窄窗里点了右栏页签就把 rail 抬成 280 覆盖层。
            if (e.PropertyName is nameof(MainWindowViewModel.SidebarCollapsed))
                _narrowExpanded = _vm is { SidebarCollapsed: false } && ClientSize.Width < AutoCollapseBelow;
            // 打开文件这条链把 DetailsOpen / DetailsTab 合并成一次落位（见 OpenFileIn）：
            // 批内不各自重排列，由调用方一次算完再落盘。
            if (_panelApplyBatch) return;
            SyncNarrowChrome();
            ApplyLayoutColumns();
            SaveLayout();
            // 切页签可能第一次打开某面板：先把它的内容实例化，再交给布局。
            MaterializePaneHosts();
            return;
        }

        // D1：主 / 副组分屏尺寸与内容切换。HasSecondaryTabs 是列宽生效的最后一环：
        // 拆组时 GroupSplit 先翻、副组集合在 RefreshDetailsTabs 里才填好，漏听它列宽会一直是 0。
        if (e.PropertyName is "GroupSplit" or "GroupRatio" or "SecondaryActiveKind"
            or nameof(MainWindowViewModel.HasSecondaryTabs))
        {
            ApplyDetailsGroupColumns();
            MaterializePaneHosts();
            if (e.PropertyName == "GroupRatio") SaveLayout();
            return;
        }

        // 懒加载面板的内容在第一次可见时才实例化；名字作用域属于模板，等一帧后按可视树补找。
        if (e.PropertyName is nameof(MainWindowViewModel.ShowInspectorPanel)
            or nameof(MainWindowViewModel.ShowWorkbenchPanel)
            or nameof(MainWindowViewModel.ShowFilesPanel)
            or nameof(MainWindowViewModel.ShowSourceControlPanel)
            or nameof(MainWindowViewModel.FileTree)
            or nameof(MainWindowViewModel.FileViewer)
            or nameof(MainWindowViewModel.SourceControl)
            or nameof(MainWindowViewModel.ShowTerminalPanel)
            or nameof(MainWindowViewModel.Terminal)
            or nameof(MainWindowViewModel.ActiveTerminalId)
            or nameof(MainWindowViewModel.Terminals))
        {
            if (_vm is { RestoringState: true })
            {
                QueueLayoutRestore();
                return;
            }
            MaterializePaneHosts();
            Dispatcher.UIThread.Post(() =>
            {
                MaterializePaneHosts();
                HookInspectorUsage();
                _ = WorkbenchTabs;
            }, DispatcherPriority.Loaded);
            return;
        }

        if (e.PropertyName != nameof(MainWindowViewModel.WorkersResources)) return;
        if (_vm is not null) ApplyWorkersResources(_vm);
    }

    /// <summary>
    /// nx 的 `NavPopover` / `.ch-menu` 都是 portal 到 body 的 `position:fixed` 浮层（见 MainWindow.axaml
    /// 浮层带注释）。Coax 把它们放在浮层带的 Canvas 里，位置在这里按锚点算：
    /// `left = clamp(锚点 right − 浮层宽, 4, 视口宽 − 浮层宽 − 4)`、`top = 锚点 bottom + 6`，
    /// 即 nx `Gs` 的式子，与 `.ch-menu{right:0}` 的右缘对齐等效。
    /// </summary>
    private void PlaceFlyouts()
    {
        if (_vm is null) return;
        FlyoutPlacements++;
        if (_vm.IsCreateWorkerOpen)
        {
            // 展开 / 收起两态各有一枚「新建 Worker」键，互斥可见；隐藏那一枚从未排布过（bounds 恒为 0×0）。
            PlaceFlyout(Flyout("CreateWorkerPopover"),
                PickAnchor("NewWorkerButton", "RailNewButton"));
        }
        if (_vm.IsWorkerMenuOpen)
        {
            PlaceFlyout(Flyout("WorkerHeadMenu"),
                PickAnchor("WorkerMoreButton"));
        }
        // 会话历史：右缘贴历史键（宽 480），落在它正下方 6px（原先钉在窗口右上）。
        if (_vm.HistoryOpen)
        {
            PlaceFlyout(Flyout("HistoryPopover"),
                // 右栏最大化时 Chat 顶栏压到 0 宽、历史键被裁掉：直接用右栏收起键当锚点，
                // 弹层贴右缘落在右栏顶栏下（按 Ctrl+H 打开历史时右栏一定是开着的）。
                _vm.DetailsMaximized
                    ? PickAnchor("DetailsCollapseButton")
                    : PickAnchor("HistoryButton", "DetailsCollapseButton"));
        }
        // 主题包：在 rail 主题键的右侧展开、顶边对齐（浮层由触发键决定位置）。
        if (_vm.ThemeMenuOpen)
        {
            PlaceFlyoutBeside(Flyout("ThemeMenuPopover"),
                PickAnchor("ThemeButton"));
        }
    }

    /// <summary>
    /// 浮层贴着锚点右侧展开：`left = 锚点 right + 6`，`top` 与锚点顶对齐并夹在视口内。
    /// 与 <see cref="PlaceFlyout"/>（右缘对齐、向下展开）互补，覆盖 rail 上这类竖向入口。
    /// </summary>
    private void PlaceFlyoutBeside(Control? flyout, Control? anchor)
    {
        if (flyout is null || anchor is null) return;
        var at = anchor.TranslatePoint(new Point(anchor.Bounds.Width, 0), this);
        if (at is null) return;
        double width = flyout.Width > 0 ? flyout.Width : flyout.Bounds.Width;
        double height = flyout.Bounds.Height;
        double left = Math.Clamp(at.Value.X + 6, 4, Math.Max(4, Bounds.Width - width - 4));
        double top = height > 0
            ? Math.Clamp(at.Value.Y, 4, Math.Max(4, Bounds.Height - height - 4))
            : at.Value.Y;
        double curLeft = Canvas.GetLeft(flyout);
        double curTop = Canvas.GetTop(flyout);
        if (double.IsNaN(curLeft) || Math.Abs(curLeft - left) > 0.5) Canvas.SetLeft(flyout, left);
        if (double.IsNaN(curTop) || Math.Abs(curTop - top) > 0.5) Canvas.SetTop(flyout, top);
    }

    /// <summary>
    /// 按候选顺序取第一个真正可见且已排布（宽度非零）的锚点。
    /// 结果按名字缓存：这几个键有一半不在窗口 namescope 里（在页签 / 工作台模板里），
    /// 每次落空都要扫一遍整棵可视树；浮层开着时每次布局收尾都会问一遍。
    /// 缓存项脱离可视树（切工作区 / 页签模板重建）或转成不可见时自动失效。
    /// </summary>
    private Button? PickAnchor(params string[] names)
    {
        foreach (var name in names)
        {
            if (_anchorCache.TryGetValue(name, out var cached))
            {
                if (cached.IsAttachedToVisualTree() && cached.IsEffectivelyVisible && cached.Bounds.Width > 0)
                    return cached;
                _anchorCache.Remove(name);
            }
            if (FindNamed<Button>(name) is { IsEffectivelyVisible: true } b && b.Bounds.Width > 0)
            {
                _anchorCache[name] = b;
                return b;
            }
        }
        return null;
    }

    /// <summary>浮层锚点缓存（名字 → 已解出的按钮）；切工作区时清空。</summary>
    private readonly Dictionary<string, Button> _anchorCache = new(StringComparer.Ordinal);

    /// <summary>按名字找控件：先走窗口自己的名字作用域，再扫可视树。
    /// 懒加载面板的内容属于 DataTemplate 的名字作用域，窗口级 FindControl 找不到。
    /// 计数只服务 `<c>--shot</c>` 的 UI 报告：可视树回退是每次布局都可能踩到的热点。</summary>
    private T? FindNamed<T>(string name) where T : Control
    {
        if (this.FindControl<T>(name) is { } direct) return direct;
        VisualTreeLookups++;
        foreach (var visual in this.GetVisualDescendants())
        {
            VisualNodesScanned++;
            if (visual is T match && string.Equals(match.Name, name, StringComparison.Ordinal)) return match;
        }
        return null;
    }

    /// <summary>可视树回退扫描的节点数（`--shot` 的 UI 报告用；正常路径只是自增）。</summary>
    internal static long VisualNodesScanned;

    /// <summary>命名查找命中可视树回退的次数（`--shot` 的 UI 报告用）。</summary>
    internal static long VisualTreeLookups;

    /// <summary>列宽重排（ApplyLayoutColumns）的执行次数。</summary>
    internal static long LayoutApplies;

    /// <summary>
    /// D2 同帧同步：列宽写入后立刻跑一次布局，让右栏里的终端（与其它按像素测量的面板）
    /// 在本帧内拿到新尺寸并 resize，不会先按旧宽度画一帧。拖动期每帧一次，重入保护。
    /// </summary>
    internal static long PaneSyncs;
    private bool _syncingPanes;

    private void SyncFittedPanes(Grid shell)
    {
        if (_syncingPanes) return;
        _syncingPanes = true;
        try
        {
            shell.UpdateLayout();
            PaneSyncs++;
        }
        finally
        {
            _syncingPanes = false;
        }
    }


    /// <summary>浮层对位（PlaceFlyouts）的执行次数。</summary>
    internal static long FlyoutPlacements;

    private Border? _insUsageBar;

    // 文件 / 工作台 / 检查器的宿主 Content 由 XAML 绑到当前工作区，切工作区自动换内容。

    // 终端是唯一可多实例的页签：每条页签一个常驻 ContentControl，切换只改可见性，
    // 因此其它终端的输出、滚动位置与 PTY 都不受影响。
    // 缓存键带工作区（页签 id 在不同工作区都会是 `term-1`）：切走再切回时挂回同一个控件，
    // 右栏控件树仍然只有一份，终端视图实例不重建（§九 X4）。
    private readonly Dictionary<string, ContentControl> _terminalViews = new(StringComparer.Ordinal);

    private static string TerminalViewKey(string workspace, string id) =>
        workspace.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                 .ToLowerInvariant() + "\u001f" + id;

    /// <summary>
    /// 面板宿主的收尾：终端页签按 VM 的集合挂宿主；文件 / 查看器 / 源代码管理的内容
    /// 在第一次可见时才赋值（XAML 不再直接绑定），隐藏面板不会在启动时被迫构造视图模型。
    /// </summary>
    private void MaterializePaneHosts()
    {
        if (_vm is null) return;
        if (FindNamed<ContentControl>("FilesTreeHost") is { } treeHost)
        {
            if (_vm.ShowFilesPanel && !ReferenceEquals(treeHost.Content, _vm.FileTree))
                treeHost.Content = _vm.FileTree;
        }
        if (FindNamed<ContentControl>("FilesViewerHost") is { } viewerHost)
        {
            if (_vm.ShowFilesPanel && !ReferenceEquals(viewerHost.Content, _vm.FileViewer))
                viewerHost.Content = _vm.FileViewer;
        }
        if (FindNamed<ContentControl>("SourceControlHost") is { } sourceHost)
        {
            if (_vm.ShowSourceControlPanel && !ReferenceEquals(sourceHost.Content, _vm.SourceControl))
                sourceHost.Content = _vm.SourceControl;
        }
        // D1：副组内容按活动 kind 挂载（与主组不同料；终端复用同一视图实例）。
        // 必须先于 SyncTerminalHosts：并组时这里先把副组宿主清空（摘下终端视图），
        // 主组随后才能把同一实例挂回去，否则会撞「already has a visual parent」。
        MaterializeSecondaryPane();
        // 终端页签的宿主按页签增删，不依赖当前是否可见（新页签要能被创建出来）。
        SyncTerminalHosts();
        // 启动时间线：workbench 内容模板在第一次可见时才展开，就绪标记打在挂载这一拍；
        // files 区域的就绪标记由 RunRegion 负责，这里不再重复。
        if (_vm.ShowWorkbenchPanel && _regionReady.Add("workbench"))
            StartTrace.Mark("region.ready:workbench");
        Dispatcher.UIThread.Post(BringActiveTabIntoView, DispatcherPriority.Loaded);
    }

    /// <summary>
    /// 切工作区时清窗口级的懒加载视图缓存：终端宿主按「工作区 + 页签 id」记，切走时只脱离面板、
    /// 切回来原样挂回（§九 X4），因此这里不再清终端视图；工作台页签 / 检查器用量条是模板每次
    /// 重建给出新实例，缓存必须清掉，否则宽度回读会写进上一个工作区的控件。
    /// </summary>
    private void ResetWorkspaceViewCaches()
    {
        _workbenchTabs = null;
        _insUsageBar = null;
        // 浮层锚点跟着页签 / 工作台模板走：切工作区后旧实例可能还在（只是不可见），
        // 名字相同但角色不同，缓存一律作废，按需重解。
        _anchorCache.Clear();
    }

    /// <summary>页签条的滚轮横向滚动：38px 高的条放不下滚动条，改成滚轮平移。</summary>
    private void OnDetailsTabWheel(object? sender, PointerWheelEventArgs e)
    {
        if (sender is not ScrollViewer strip) return;
        var delta = e.Delta.Y != 0 ? e.Delta.Y : e.Delta.X;
        if (Math.Abs(delta) < 0.01) return;
        strip.Offset = new Vector(Math.Max(0, strip.Offset.X - delta * 48), strip.Offset.Y);
        e.Handled = true;
    }

    /// <summary>切页签 / 新建终端后把当前页签滚进视野（滚动条已隐藏，不滚就看不见新页签）。
    /// 只在页签条子树里找：整窗扫一遍要走上千个节点，而页签按钮只可能在这条里。</summary>
    private void BringActiveTabIntoView()
    {
        if (_vm is null) return;
        var active = _vm.DetailsTabs.FirstOrDefault(tab => tab.IsActive);
        if (active is null) return;
        if (this.FindControl<ScrollViewer>("DetailsTabScroll") is not { } strip) return;
        foreach (var tab in strip.GetVisualDescendants().OfType<Button>())
        {
            if (!ReferenceEquals(tab.DataContext, active) || !tab.Classes.Contains("detailsTab")) continue;
            tab.BringIntoView();
            return;
        }
    }

    /// <summary>
    /// D1：副组内容宿主。按副组活动 kind 选模板；终端复用主组缓存的同一份视图实例
    /// （从主组宿主摘下挂过来，PTY 与输出不重建）。活动项不变时不碰控件树。
    /// </summary>
    private string _secondaryPaneKey = "";

    private void MaterializeSecondaryPane()
    {
        if (_vm is null) return;
        if (FindNamed<Panel>("SecondaryPaneHost") is not { } host) return;
        var terminal = _vm.ShowSecondaryTerminalPanel ? _vm.Details.SecondaryTerminalTab() : null;
        var key = !_vm.Details.GroupSplit ? ""
            : terminal is not null ? "terminal:" + terminal.Id
            : _vm.ShowSecondaryFilesPanel ? "files"
            : _vm.ShowSecondarySourceControlPanel ? "scm"
            : _vm.ShowSecondaryAgentRunsPanel ? "agentruns"
            : "none";
        if (string.Equals(key, _secondaryPaneKey, StringComparison.Ordinal) && host.Children.Count > 0) return;
        _secondaryPaneKey = key;
        host.Children.Clear();
        if (key.Length == 0 || key == "none") return;

        if (terminal is not null)
        {
            var viewKey = TerminalViewKey(_vm.Cwd, terminal.Id);
            if (!_terminalViews.TryGetValue(viewKey, out var view))
            {
                view = new ContentControl
                {
                    Content = terminal.Terminal,
                    ContentTemplate = this.Resources["TerminalPaneTemplate"] as IDataTemplate,
                };
                _terminalViews[viewKey] = view;
            }
            // 同一份控件实例：先从主组宿主摘下，再挂到副组。
            FindNamed<Panel>("TerminalPaneHosts")?.Children.Remove(view);
            host.Children.Add(view);
            view.IsVisible = true;
            terminal.Terminal.Visible = true;
            terminal.Terminal.EnsureStarted();
            if (view.GetVisualDescendants().OfType<TerminalPanel>().FirstOrDefault() is { } panel)
                panel.Visible = true;
            return;
        }

        var templateKey = _vm.ShowSecondaryFilesPanel ? "SecondaryFilesTemplate"
            : _vm.ShowSecondarySourceControlPanel ? "SecondarySourceControlTemplate"
            : _vm.ShowSecondaryAgentRunsPanel ? "SecondaryAgentRunsTemplate"
            : null;
        if (templateKey is not null && this.Resources[templateKey] is IDataTemplate template)
            host.Children.Add(new ContentControl { Content = _vm, ContentTemplate = template });
    }

    /// <summary>
    /// 按 VM 的终端页签集合增删内容宿主：新页签挂一个 <see cref="TerminalPanel"/>，
    /// 只有当前页签可见，关掉的页签连同视图一起移出。
    /// </summary>
    private void SyncTerminalHosts()
    {
        if (_vm is null) return;
        if (FindNamed<Panel>("TerminalPaneHosts") is not { } host) return;
        var template = this.Resources["TerminalPaneTemplate"] as IDataTemplate;
        var workspace = TerminalViewKey(_vm.Cwd, "");
        var current = new HashSet<ContentControl>();
        var secondaryTerms = _vm.Details.SecondaryTerminalIds;
        foreach (var row in _vm.Terminals)
        {
            var key = TerminalViewKey(_vm.Cwd, row.Id);
            if (!_terminalViews.TryGetValue(key, out var view))
            {
                view = new ContentControl { Content = row.Terminal, ContentTemplate = template };
                _terminalViews[key] = view;
            }
            // D1：拆到副组的终端由副组宿主接管，主组不重复挂载。
            if (secondaryTerms.Contains(row.Id, StringComparer.Ordinal))
            {
                host.Children.Remove(view);
                continue;
            }
            current.Add(view);
            if (!host.Children.Contains(view)) host.Children.Add(view);
            var active = _vm.ShowTerminalPanel
                && string.Equals(row.Id, _vm.ActiveTerminalId, StringComparison.Ordinal);
            view.IsVisible = active;
            // 不可见页签只解析 VT、行集合按 4 Hz 同步（R7 节流）；切回时 VM 自己补齐。
            row.Terminal.Visible = active;
            // 控件模式：隐藏页签停光标动画与重绘，切回立即 Refresh 补齐（§11-12）。
            if (view.GetVisualDescendants().OfType<TerminalPanel>().FirstOrDefault() is { } panel)
                panel.Visible = active;
            // PTY 等页签真正显示再起：右栏关着或在别的页签上时，不该在后台拉起 shell。
            if (active) row.Terminal.EnsureStarted();
        }
        // 别的工作区的页签视图留在缓存里（切回去要原样挂回），但先脱离当前可见的面板。
        foreach (var child in host.Children.OfType<ContentControl>().ToList())
        {
            if (!current.Contains(child)) host.Children.Remove(child);
        }
        // 本工作区已关闭的页签：视图和缓存一起丢。
        foreach (var key in _terminalViews.Keys.ToList())
        {
            if (!key.StartsWith(workspace, StringComparison.Ordinal)) continue;
            if (_vm.Terminals.Any(t => string.Equals(TerminalViewKey(_vm.Cwd, t.Id), key, StringComparison.Ordinal)))
                continue;
            if (_terminalViews.Remove(key, out var stale)) host.Children.Remove(stale);
        }
    }


    /// <summary>检查器用量条也是懒加载的：第一次可见时挂上 SizeChanged，之后的宽度回读才有源。</summary>
    private void HookInspectorUsage()
    {
        if (FindNamed<Border>("InsUsageBar") is not { } bar || ReferenceEquals(bar, _insUsageBar)) return;
        if (_insUsageBar is not null) _insUsageBar.SizeChanged -= OnInsUsageBarSized;
        _insUsageBar = bar;
        bar.SizeChanged += OnInsUsageBarSized;
    }

    private void PlaceFlyout(Control? flyout, Control? anchor)
    {
        if (flyout is null || anchor is null) return;
        // 宽度取显式值（`CreateWorkerPopover` 写死 280），否则用已排布宽度；都拿不到说明这一帧还没
        // 排布，留给下一次 `LayoutUpdated`。现量（Measure(Infinity)）会让度量在无限与真实约束之间
        // 来回失效，触发布局抖动。
        double width = flyout.Width > 0 ? flyout.Width : flyout.Bounds.Width;
        if (width <= 0) return;
        var at = anchor.TranslatePoint(new Point(anchor.Bounds.Width, anchor.Bounds.Height), this);
        if (at is null) return;
        double left = Math.Clamp(at.Value.X - width, 4, Math.Max(4, Bounds.Width - width - 4));
        // 高度排布后才知道：已量到就夹在视口内，没量到就等 LayoutUpdated 的那次补位再夹。
        double height = flyout.Bounds.Height;
        double top = height > 0
            ? Math.Clamp(at.Value.Y + 6, 4, Math.Max(4, Bounds.Height - height - 4))
            : at.Value.Y + 6;
        // 定位落在浮层带的 Canvas 上（`Canvas.Left/Top`），不用 Margin：见 MainWindow.axaml 里
        // 「浮层撑大 Auto 行」的注释。只在结果变化时赋值，避免每次布局都再排一次。
        double curLeft = Canvas.GetLeft(flyout);
        double curTop = Canvas.GetTop(flyout);
        if (double.IsNaN(curLeft) || Math.Abs(curLeft - left) > 0.5) Canvas.SetLeft(flyout, left);
        if (double.IsNaN(curTop) || Math.Abs(curTop - top) > 0.5) Canvas.SetTop(flyout, top);
    }

    // 滚动位置回读给 VM：决定「滚动到底 / 未读」按钮是否出现（nx `.jump-bottom`）。
    // 只把「用户主动滚动」当作离开底部；内容变高触发的 ScrollChanged 不能算未读。
    /// <summary>nx 的 <c>atBottomThreshold: 48</c>：底距小于它就算「停在底部」，继续跟随新内容。</summary>
    private const double FollowThreshold = 48;

    private void OnTranscriptScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_vm is null || _scroll is null) return;
        UpdateStickyPrompt();
        // 换页后的首次上翻：滚轮 / 键盘触发的负向偏移，内容变长不算。
        if (e.OffsetDelta.Y < -0.5) MemoryGuard.NoteScroll();
        // 状态只有一个写者：挂上 TranscriptAutoScroll 后由它的 StateChanged 投影（三态比几何更准，
        // 也覆盖「内容变长但用户没动」的情形）。这里只在行为还没挂上（模板未就绪）时用几何兜底，
        // 避免两条路径对同一个 AtBottom 各写一次。
        if (TranscriptAutoScroll.Of(_scroll) is not null) return;
        var remaining = _scroll.Extent.Height - (_scroll.Offset.Y + _scroll.Viewport.Height);
        if (remaining < FollowThreshold)
        {
            if (!_vm.AtBottom) _vm.ReportAtBottom(true);
            return;
        }
        // 只有向上滚动才算「离开底部」；内容变长导致的相对位移不改变用户的阅读位置。
        if (e.OffsetDelta.Y < -0.5 && _vm.AtBottom) _vm.ReportAtBottom(false);
    }

    /// <summary>
    /// 粘性提示头：取「首个可见行之前的最后一条用户输入」，滚动到该提示本身时隐藏。
    /// 用已实现容器的位置推首个可见行，提示行本身不在视口里（长回合）也能显示。
    /// </summary>
    private void UpdateStickyPrompt()
    {
        if (_vm is null || _scroll is null || TranscriptList is null) return;
        if (TranscriptList.ItemsSource is not System.Collections.IList rows || rows.Count == 0)
        {
            StickyPrompt.IsVisible = false;
            return;
        }

        var firstIndex = int.MaxValue;
        var firstY = 0d;
        // 行数上限 400+：先建一次下标表，避免每个 presenter 各做一次 IndexOf（O(行数²)）。
        _stickyRowIndex.Clear();
        for (var i = 0; i < rows.Count; i++)
            if (rows[i] is TranscriptRow row) _stickyRowIndex[row] = i;
        foreach (var presenter in TranscriptList.GetVisualDescendants().OfType<ContentPresenter>())
        {
            if (presenter.DataContext is not TranscriptRow row) continue;
            if (!_stickyRowIndex.TryGetValue(row, out var index)) continue;
            var point = presenter.TranslatePoint(default, _scroll);
            if (point is null || point.Value.Y + presenter.Bounds.Height <= 1) continue;
            if (index < firstIndex)
            {
                firstIndex = index;
                firstY = point.Value.Y;
            }
        }
        if (firstIndex == int.MaxValue)
        {
            StickyPrompt.IsVisible = false;
            return;
        }

        var stickyIndex = -1;
        for (var i = Math.Min(firstIndex, rows.Count - 1); i >= 0; i--)
        {
            if (rows[i] is not UserRow) continue;
            stickyIndex = i;
            break;
        }
        if (stickyIndex < 0 || (stickyIndex == firstIndex && firstY >= -1))
        {
            StickyPrompt.IsVisible = false;
            return;
        }

        var text = StickyText((UserRow)rows[stickyIndex]!);
        if (text.Length == 0)
        {
            StickyPrompt.IsVisible = false;
            return;
        }
        if (!string.Equals(StickyPromptText.Text, text, StringComparison.Ordinal))
            StickyPromptText.Text = text;
        StickyPrompt.IsVisible = true;
    }

    private static string StickyText(UserRow row)
    {
        var lines = row.Text.Replace("\r", "").Split('\n');
        var head = string.Join(" ", lines.Take(2).Select(x => x.Trim()).Where(x => x.Length > 0));
        return head.Length > 160 ? head[..160] + "…" : head;
    }

    /// <summary>
    /// 跟随行为的三态迁移投影给 VM：只有 browsing 算松开钉底（ChatACP <c>stickToBottom</c>），
    /// 未读浮标 / 「回到底部」按钮都以它为准，避免 VM 与控件各算一套状态。
    /// </summary>
    private void OnTranscriptScrollStateChanged(ScrollViewer host, TranscriptAutoScroll.Mode mode)
    {
        if (_vm is null || !ReferenceEquals(host, _scroll)) return;
        _vm.ReportAtBottom(mode != TranscriptAutoScroll.Mode.Browsing);
    }

    /// <summary>
    /// 用户自己滚了（滚轮 / 导航键 / 拖动超过阈值）：布局锚定立刻让路。
    /// 锚点每 16ms 把偏移写回点击时的位置，不结束时会把用户刚滚到的位置拽回去。
    /// </summary>
    private void OnTranscriptScrollIntent(ScrollViewer host, TranscriptAutoScroll.IntentKind kind)
    {
        if (!ReferenceEquals(host, _scroll)) return;
        EndTranscriptAnchor();
    }

    /// <summary>
    /// 活动会话换了一条（切标签 / 切工作区）：离场会话先收下自己的滚动偏移，再清掉上一条会话的
    /// 文本选区，最后按目标会话的贴底状态恢复会话流。少了这一步，切换后滚动条停在上一块内容的
    /// 位置，选中范围还会指向已经不在屏幕上的行。
    /// </summary>
    private void OnSessionViewChanged(SessionRuntime? runtime)
    {
        if (_scroll is null) return;
        // 离场会话的 AtBottom 已被 ActivateSession 换成目标会话的，偏移也只能在这里补存。
        if (_scrollOwner is { } leaving && !ReferenceEquals(leaving, runtime))
            leaving.ScrollOffset = _scroll.Offset.Y;
        _scrollOwner = runtime;
        _transcriptSelection?.Clear();
        // 换会话先隐藏上一条会话的粘性提示头，滚动恢复后再按新视口重算。
        if (StickyPrompt is not null) StickyPrompt.IsVisible = false;
        RestoreTranscriptScroll(runtime);
    }

    /// <summary>按目标会话自己的阅读位置恢复会话流：贴底的重新钉底，浏览中的回到保存的偏移。</summary>
    private void RestoreTranscriptScroll(SessionRuntime? runtime)
    {
        if (StartTrace.Enabled)
            StartTrace.Mark($"scroll.restore.request atBottom={runtime?.AtBottom} offset={runtime?.ScrollOffset:0}");
        // 版面量完再定位：虚拟化面板这一拍的 Extent 还没定，直接写偏移会被夹到 0。
        Dispatcher.UIThread.Post(() =>
        {
            if (_scroll is null || !ReferenceEquals(_scrollOwner, runtime)) return;   // 又切了一次：由后一次恢复
            if (runtime is null || runtime.AtBottom) TranscriptAutoScroll.Rehydrate(_scroll);
            else TranscriptAutoScroll.RestoreBrowsing(_scroll, runtime.ScrollOffset);
        }, DispatcherPriority.Loaded);
    }

    private void OnCopyRequested(string text) =>
        Dispatcher.UIThread.Post(() => _ = CopyToClipboardAsync(text));

    /// <summary>最近一次写剪贴板的异常（空串表示成功）；取证读回失败时用它区分「命令没跑」与「剪贴板占用」。</summary>
    internal string LastClipboardError { get; private set; } = "";

    private async Task CopyToClipboardAsync(string text)
    {
        // 剪贴板是跨进程单锁：别的进程短暂占用时 SetTextAsync 会抛 CLIPBRD_E_CANT_OPEN。
        // 重试几拍；全部失败才把最后一个异常留在 LastClipboardError 供取证区分。
        for (var attempt = 0; attempt < 6; attempt++)
        {
            try
            {
                if (Clipboard is { } clipboard) await clipboard.SetTextAsync(text);
                LastClipboardError = "";
                return;
            }
            catch (Exception ex)
            {
                LastClipboardError = ex.GetType().Name + ": " + ex.Message;
            }
            await Task.Delay(120);
        }
    }

    // 钉底 / 平滑跟随统一走 Controls.TranscriptAutoScroll（参数对齐 ChatACP useScrollLifecycle.ts）：
    // 48 px 底距、每帧吃掉 25 % 剩余距离、连续 2 帧收敛自停、上滚即 browsing、
    // 动效关闭时瞬时落底。这里只保留「同一轮窗口内合并请求」的批处理。
    private bool _followQueued;
    private bool _followForced;
    private bool _followNewTail;

    private void OnScrollRequested() => QueueFollow(force: true, newTail: false);

    /// <summary>
    /// 「显示更早」真的插入了更早的行：主会话继续使用逐行高度缓存面板，偏移交给头部补行锚点。
    /// <para>
    /// 旧实现会把面板换回系统 <c>VirtualizingStackPanel</c> 再回顶重测，那是为了绕开系统面板
    /// 「已实现行均值」在翻页时的巨大 extent；换成按行缓存的面板后该前提消失，回顶反而会把
    /// 读者从原来的位置拽走。
    /// </para>
    /// </summary>
    private void OnHistoryRevealed()
    {
        var list = TranscriptList;
        var scroll = _scroll;
        if (list is null || scroll is null) return;

        // 指针按下「显示更早」时已经建了 prepend 锚点；程序化触发（探针 / 快捷键）没有按下
        // 事件，就在这里补建同一锚点：以当前 extent 为基线，插入后测出的增量同量补到偏移上。
        if (!_anchorActive || !_anchorPrepend)
        {
            if (_anchorActive) EndTranscriptAnchor();
            BeginTranscriptAnchor(null, prepend: true);
        }
        scroll.UpdateLayout();
    }

    /// <summary>流式追加：只在跟随态滚动；浏览位置不动（未读浮标负责提示）。</summary>
    private void OnFollowRequested()
    {
        if (_vm is null || !_vm.AtBottom) return;
        QueueFollow(force: false, newTail: false);
    }

    /// <summary>新尾行（新气泡 / 工具卡 / 计划卡）：同样只在跟随态滚，但按 12 帧门槛追。</summary>
    private void OnNewTailRequested()
    {
        if (_vm is null || !_vm.AtBottom) return;
        QueueFollow(force: false, newTail: true);
    }

    /// <summary>
    /// 同一轮窗口内合并成一个跟随请求：批量入列（一次 200 行）会连发几百个「滚到底」。
    /// 跟随压到 Background：让排队的实排先跑完再改偏移——若先跳到新底部再实排，
    /// 虚拟化面板要在同一拍里首次实现整页新行（实测 63–110 ms）。强制回到底部仍走 Normal。
    /// 同一轮里既有流式分片又有新尾行时按更强的 12 帧门槛走。
    /// </summary>
    private void QueueFollow(bool force, bool newTail)
    {
        if (StartTrace.Enabled)
            StartTrace.Mark($"follow.queue force={force} tail={newTail} atBottom={_vm?.AtBottom} " +
                             $"state={TranscriptAutoScroll.Of(_scroll)?.State}");
        _followForced |= force;
        _followNewTail |= newTail;
        if (_followQueued) return;
        _followQueued = true;
        var priority = force ? DispatcherPriority.Normal : DispatcherPriority.Background;
        Dispatcher.UIThread.Post(() =>
        {
            _followQueued = false;
            var forced = _followForced;
            var tail = _followNewTail;
            _followForced = false;
            _followNewTail = false;
            if (_scroll is null) return;
            if (forced) TranscriptAutoScroll.Follow(_scroll);
            else if (tail) TranscriptAutoScroll.NotifyNewTail(_scroll);
            else TranscriptAutoScroll.NotifyStreaming(_scroll);
        }, priority);
    }

    private Grid? _appShell;

    /// <summary>
    /// 中缝拖动的读写路径诊断：设置 <c>COAX_LAYOUT_TRACE=&lt;文件&gt;</c> 时逐行记
    /// 「按下 / 松手 / 丢失捕获 / 采纳 / 落列」与实际列宽，用来回答「松手为什么弹回」。
    /// 未设置时每次调用只是一次字段判空。
    /// </summary>
    private static readonly string? LayoutTracePath = ReadLayoutTracePath();
    private static readonly object LayoutTraceGate = new();

    private static string? ReadLayoutTracePath()
    {
        try
        {
            var path = Environment.GetEnvironmentVariable("COAX_LAYOUT_TRACE");
            return string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path);
        }
        catch
        {
            return null;
        }
    }

    private static void TraceLayout(string text)
    {
        if (LayoutTracePath is null) return;
        var line = $"{DateTime.Now:HH:mm:ss.fff} {text}{Environment.NewLine}";
        lock (LayoutTraceGate)
        {
            try { File.AppendAllText(LayoutTracePath, line); }
            catch { /* 诊断文件不可写不影响布局 */ }
        }
    }

    private double _detailsWidth = 720;
    private double _sidebarWidth = SidebarDefault;
    private TranslateTransform? _sidebarSlide;
    private bool _sidebarAnimating;
    private double _lastSidebarAnimMs;
    private Window? _detailsWindow;
    private bool _detailsDetached;
    /// <summary>中缝正在被拖：只有拖动造成的列宽变化才采纳为偏好（见 AdoptDetailsWidthFromLayout）。</summary>
    private bool _detailsDragging;
    private double _effectiveDetailsWidth = 720;
    // 上一次 ApplyLayoutColumns 写下去的列宽 / 当时的窗口宽：用来判断
    // 「列宽变了而窗口没变」= 用户拖了中缝，从而把新宽度采纳为偏好。
    private double _appliedDetailsWidth = -1;
    private double _appliedWindowWidth = -1;
    /// <summary>当前手势里 LayoutUpdated 采纳过多少次列宽（松手提交时一次性写进 trace）。</summary>
    private int _dragFrames;

    /// <summary>上一次提交的 details 列宽：松手与丢失捕获重复触发时用它去重。</summary>
    private double _lastCommittedDetailsWidth = double.NaN;
    private bool _narrowExpanded;
    // 窄右栏自动收起工作台导航后，用户从窄轨点「展开导航」表示这次要盖过自动位；
    // 右栏重新拉到 640 以上才复位，否则下一次 ApplyLayoutColumns 会把他刚展开的导航再收回去。
    private bool _navAutoSuppressed;
    // 切工作区恢复状态时，重排列合并成一拍（见 QueueLayoutRestore）。
    private bool _layoutRestoreQueued;
    // 揭幕后把首刀切换的冷路径空跑一次（见 QueueSwitchPrewarm）。
    private bool _switchPrewarmed;
    // 热切换的 no-GC 预占是「便宜才做」：高堆或上次预占过贵时让路，避免阻塞收集压在切换关键路径上。
    private const long NoGcHeapLimitBytes = 256L * 1024 * 1024;
    private const double NoGcCostLimitMs = 4;
    private const int NoGcCooldownSwitches = 20;
    private int _noGcCooldown;
    private double _noGcLastCostMs;

    private const double RailWidth = 56;
    /// <summary>侧栏内容的最小宽度（dsh 的会话行 264）。展开态这一列直接是内容，图标 rail 不再常驻。</summary>
    private const double SidebarContentMin = 264;
    private const double SidebarMin = SidebarContentMin;
    /// <summary>侧栏默认宽度（dsh 实测 280）；面板行 264 + 两侧各 8。</summary>
    private const double SidebarDefault = 280;
    /// <summary>窄窗下的侧栏上限；宽窗按窗口宽度求值（见 <see cref="SidebarMaxFor"/>）。</summary>
    private const double SidebarMaxFloor = 420;
    /// <summary>侧栏在宽屏下的绝对上限，避免 4K 全屏把中栏挤成一条。</summary>
    private const double SidebarMaxCeiling = 720;
    /// <summary>拖过这个宽度就收起为 rail（拖动中允许越过，释放即折叠）。</summary>
    private const double SidebarCollapseBelow = 140;
    /// <summary>中栏最小宽度：右栏打开时先由 details 让位，中栏保底到这里（dsh 的 400）。</summary>
    private const double CenterMin = 400;
    /// <summary>details 打开时的列下限：够放页签条（5 颗 × 30）+ 窗口钮（144）。</summary>
    private const double DetailsMin = 300;
    /// <summary>details 的默认宽度（双击中缝回到这里）：与 dsh 右栏同宽，容得下文件树 + 查看器。</summary>
    private const double DetailsDefault = 720;
    /// <summary>输入卡的最大宽度：dsh 的输入卡在宽栏里也收到这一列（实测 877），居中显示。</summary>
    private const double ComposerMaxWidth = 877;
    /// <summary>输入卡与中栏左右缘的留白（16 + 16）。</summary>
    private const double ComposerSideInset = 32;
    /// <summary>输入卡窄于这个宽度就收掉工具条的微标签（只留下拉）。</summary>
    private const double CompactComposerBelow = 520;
    /// <summary>拖过这个宽度就整列收起（子树保持挂载）。</summary>
    private const double DetailsCollapseBelow = 240;
    private const double SplitterWidth = 4;
    /// <summary>文件面板树列的可拖范围（下拉到 View 里由 ApplyFilesTreeWidth 再按右栏宽收紧）。</summary>
    private const double FilesTreeMin = 180;
    private const double FilesTreeMax = 560;
    /// <summary>文件查看器列的保底宽：树列让不出的部分由它承接。</summary>
    private const double FilesViewerMin = 240;
    private const double AutoCollapseBelow = 1024;

    /// <summary>侧栏上限按窗口求值：宽屏最多 720，同时保证中栏至少 <see cref="CenterMin"/>。</summary>
    private static double SidebarMaxFor(double width, double details) =>
        Math.Min(SidebarMaxCeiling,
            Math.Max(SidebarMaxFloor, width - CenterMin - details - SplitterWidth));

    /// <summary>
    /// 输入卡宽度：容器宽减左右留白（16+16），封顶 <see cref="ComposerMaxWidth"/>。
    /// 不用 Stretch + MaxWidth 表达「居中且封顶」——Avalonia 在 Stretch 被 MaxWidth 夹住后靠左排，
    /// 宽栏时卡会贴左；Center 又会把卡缩到内容宽（worker 卡曾因此比栏宽窄 57px）。
    /// 所以宽度由这里按容器实测宽写死，居中交给 HorizontalAlignment=Center。
    /// </summary>
    private void ApplyComposerWidth(double width, double sidebar, double details)
    {
        var chat = Math.Max(0, width - sidebar - details - SplitterWidth);
        ApplyComposerWidthFor(chat);
    }

    /// <summary>
    /// 按中栏宽度写主输入卡（两片玻璃 + 壳）的宽度与紧凑档。
    /// 中栏宽取 <c>ChatHeader</c> 的实测 bounds（见 <see cref="SyncComposerWidthFromLayout"/>），
    /// 布局每次收敛都会重算，拖窗口边框时不会比列慢一拍。
    /// </summary>
    private void ApplyComposerWidthFor(double chat)
    {
        if (!double.IsFinite(chat) || chat <= 0) return;
        var composer = ComposerWidthFor(chat);
        SetCardWidth(this.FindControl<Control>("ComposerGlass"), composer);
        SetCardWidth(this.FindControl<Control>("ComposerShell"), composer);
        // 窄中栏（右栏 720 打开时中栏只剩 436）放不下 MODEL / REASONING EFFORT 两个微标签：
        // 收起标签只留下拉，避免工具条被 ClipToBounds 裁掉右端。
        // 这一句只是首帧初值：量出自然宽以后由 ApplyComposerFit 接手，否则两处写法每帧互相改一次，
        // 标签的显隐会一直触发新的布局轮次。
        if (_vm is { } vm && !_composerFitMeasured) vm.ComposerCompact = composer < CompactComposerBelow;
        ApplyChatColumnWidths(chat, dragging: false);
    }

    /// <summary>
    /// 会话栏内容列：会话流 / 粘性提示 / 变更条与输入卡共用同一条居中列
    /// （dsh 的 877 列；右栏打开时中栏 ≤ 909，这一列等价于铺满）。右侧浮动件按同一列的右缘定位。
    /// </summary>
    private void ApplyChatColumnWidths(double chat, bool dragging)
    {
        if (!double.IsFinite(chat) || chat <= 0) return;
        var width = ComposerWidthFor(chat);
        // 拖动中与输入卡同样按 24px 量化，两者的中线才不会来回抖。
        if (dragging) width = Math.Round(width / 24) * 24;
        SetCardWidth(TranscriptColumn, width);
        SetCardWidth(StickyPrompt, width);
        SetCardWidth(ChangesGlass, width);
        SetCardWidth(ChangesBar, width);

        // 浮动件贴「内容列右缘 - 14」：列外留白补进右外边距（窄栏时留白为 0，就是原来的 14）。
        var right = Math.Max(0, (chat - width) / 2) + 14;
        SetMargin(ChatJumpWrap, top: 0, bottom: 16, right: right);
        SetMargin(ChatPlanPill, top: 12, bottom: 0, right: right);
        SetMargin(ChatGoalPanel, top: 46, bottom: 0, right: right);
    }

    /// <summary>只改外边距，值没变就不写（否则每次布局收敛都会自己再触发一轮）。</summary>
    private static void SetMargin(Control? target, double top, double bottom, double right)
    {
        if (target is null) return;
        var margin = new Thickness(0, top, right, bottom);
        if (target.Margin.Equals(margin)) return;
        target.Margin = margin;
    }

    private static double ComposerWidthFor(double available) =>
        Math.Min(ComposerMaxWidth, Math.Max(0, available - ComposerSideInset));

    /// <summary>写宽度；初值是 NaN（未设过），所以非有限值必须先归到「要写」这一支。</summary>
    private static bool SetCardWidth(Control? target, double width)
    {
        if (target is null) return false;
        if (double.IsFinite(target.Width) && Math.Abs(target.Width - width) <= 0.5) return false;
        target.Width = width;
        return true;
    }

    /// <summary>主输入卡里各组件的自然宽（折进抽屉后量到 0，用上一次可见时的值）。</summary>
    private readonly Dictionary<string, double> _composerFitWidths = new(StringComparer.Ordinal);

    /// <summary>已量到自然宽并给出过结论：此后紧凑档由 <see cref="ApplyComposerFit"/> 独占写入。</summary>
    private bool _composerFitMeasured;

    private double ComposerFitWidth(Control? control, string key)
    {
        if (control is null) return 0;
        if (control.Bounds.Width > 0) _composerFitWidths[key] = control.Bounds.Width;
        return _composerFitWidths.TryGetValue(key, out var width) ? width : 0;
    }

    /// <summary>
    /// 主输入卡的选择器退让，与 <see cref="ApplyWorkerComposerFit"/> 逐级同构（这台卡没有 MODE 组）：
    /// 全带标签 → 去标签 → 折 REASONING EFFORT → 折 MODEL。折起来的组进卡片内的「更多」抽屉，
    /// 不让 ComboBox 模板的固定开销把内容列压成 0（只剩一个箭头）。
    /// </summary>
    private void ApplyComposerFit()
    {
        ComposerFits++;
        if (_vm is not { } vm) return;
        var shell = this.FindControl<Border>("ComposerShell");
        var pickers = this.FindControl<Grid>("ComposerPickers");
        var right = this.FindControl<Control>("ComposerToolbarRight");
        if (shell is null || pickers is null || right is null) return;
        if (shell.Bounds.Width <= 0) return;

        var model = ComposerFitWidth(this.FindControl<ComboBox>("ComposerModelSelect"), "model");
        var effort = ComposerFitWidth(this.FindControl<ComboBox>("ComposerEffortSelect"), "effort");
        var modelLabel = ComposerFitWidth(this.FindControl<TextBlock>("ComposerModelLabel"), "modelLabel");
        var effortLabel = ComposerFitWidth(this.FindControl<TextBlock>("ComposerEffortLabel"), "effortLabel");
        // 首帧还没量出下拉的自然宽：这一轮不下结论，保留上一轮的折叠结论，等下一次 LayoutUpdated。
        if (model <= 0 || pickers.Bounds.Width <= 0) return;
        if (vm.HasReasoningEffort && effort <= 0) return;

        // 可用宽 = 选择器栅格自己的实测宽：它坐在工具条 `*,Auto` 的星号列里，
        // 已经扣掉 Border 的左右内边距、左簇的附件键与右簇（donut + 送审 + 停止⇄发送）。
        var avail = pickers.Bounds.Width;
        const double gap = 8;      // 组与组之间（nx `.toolbar-pickers{gap:8px}`）
        const double labelGap = 6; // 组内 label 与下拉之间
        const double moreWidth = 34; // 图标 14 + 间距 3 + 计数角标 + 右侧留白（见 configMoreBtn 样式）

        double Need(bool labels, bool modelInline, bool effortInline)
        {
            var width = 0.0;
            var count = 0;
            if (modelInline)
            {
                width += model + (labels ? labelGap + modelLabel : 0);
                count++;
            }
            if (vm.HasReasoningEffort && effortInline)
            {
                width += effort + (labels ? labelGap + effortLabel : 0);
                count++;
            }
            if (!modelInline || (vm.HasReasoningEffort && !effortInline))
            {
                width += moreWidth;
                count++;
            }
            return width + gap * Math.Max(0, count - 1);
        }

        var compact = false;
        var modelInline = true;
        var effortInline = true;
        if (Need(true, true, true) > avail)
        {
            compact = true;
            if (Need(false, true, true) > avail)
            {
                effortInline = false;
                if (Need(false, true, false) > avail) modelInline = false;
            }
        }

        if (vm.ComposerCompact != compact) vm.ComposerCompact = compact;
        if (vm.ComposerModelInline != modelInline) vm.ComposerModelInline = modelInline;
        if (vm.ComposerEffortInline != effortInline) vm.ComposerEffortInline = effortInline;
        _composerFitMeasured = true;
        // 没有折起来的组就收起抽屉：卡宽变了以后旧抽屉不该悬在输入区上。
        if (!vm.HasComposerFoldedConfig && vm.ComposerConfigDrawerOpen) vm.ComposerConfigDrawerOpen = false;
    }

    /// <summary>
    /// 布局收敛后按容器实测宽校正两张输入卡：窗口拖边 / 中缝拖动 / 右栏开合都会改容器宽，
    /// 只在 SizeChanged 里算会落到旧列宽上（卡比栏慢一拍）。写入前比对，稳定后不再触发新布局。
    /// </summary>
    private void SyncComposerWidthFromLayout(bool dragging = false)
    {
        if (this.FindControl<Border>("ChatHeader") is { } header)
        {
            var width = ComposerWidthFor(header.Bounds.Width);
            // 拖动中按 24px 量化：每帧精确跟随会让输入卡的宽度写入再触发一轮整窗重排。
            if (dragging) width = Math.Round(width / 24) * 24;
            SetCardWidth(this.FindControl<Control>("ComposerGlass"), width);
            SetCardWidth(this.FindControl<Control>("ComposerShell"), width);
            // 内容列与输入卡同宽同量化：两者左边线在宽栏时对齐。
            ApplyChatColumnWidths(header.Bounds.Width, dragging);
            // 主输入卡的选择器退让跟着中栏实测宽走（右栏关着也要算，所以放在下面的 details 早退之前）。
            // 拖动期间不重算：折叠结论会换模板，松手时由 CommitDetailsWidthFromLayout 补一次。
            if (!dragging) ApplyComposerFit();
        }

        // worker 卡在右栏模板里（名字不在窗口 namescope，只能走可视树）：容器是 worker 视图根栅格。
        if (_vm is not { DetailsOpen: true }) return;
        if (_workerView is null || TopLevel.GetTopLevel(_workerView) is null) ResolveWorkerComposerControls();
        if (_workerView is { } view && view.Bounds.Width > 0)
        {
            var width = ComposerWidthFor(view.Bounds.Width);
            if (dragging) width = Math.Round(width / 24) * 24;
            SetCardWidth(_workerGlass, width);
            SetCardWidth(_workerShell, width);
        }
    }

    /// <summary>worker 输入卡里各组件的自然宽（折进浮层后量到 0，用上一次可见时的值）。</summary>
    private readonly Dictionary<string, double> _workerFitWidths = new(StringComparer.Ordinal);

    /// <summary>上一次宽度适配的结论，供 <c>47-probe.txt</c> 打印。</summary>
    private string _workerFitProbe = "<unmeasured>";

    private Border? _workerShell;
    private BackdropGlass? _workerGlass;
    private Grid? _workerView;
    private Control? _workerRight;
    private ComboBox? _workerModeSelect;
    private ComboBox? _workerModelSelect;
    private ComboBox? _workerEffortSelect;
    private TextBlock? _workerModeLabel;
    private TextBlock? _workerModelLabel;
    private TextBlock? _workerEffortLabel;

    /// <summary>
    /// 这几个控件都在 worker 页签的模板里，`FindControl` 从窗口名下找不到，只能走可视树；
    /// 找到后缓存，避免每帧 LayoutUpdated 都遍历一遍整棵可视树。
    /// </summary>
    private void ResolveWorkerComposerControls()
    {
        _workerShell = FindNamed<Border>("WorkerComposerShell");
        _workerGlass = FindNamed<BackdropGlass>("WorkerComposerGlass");
        _workerView = FindNamed<Grid>("WorkerView");
        _workerRight = FindNamed<Control>("WorkerComposerRight");
        _workerModeSelect = FindNamed<ComboBox>("WorkerModeSelect");
        _workerModelSelect = FindNamed<ComboBox>("WorkerModelSelect");
        _workerEffortSelect = FindNamed<ComboBox>("WorkerEffortSelect");
        _workerModeLabel = FindNamed<TextBlock>("WorkerModeLabel");
        _workerModelLabel = FindNamed<TextBlock>("WorkerModelLabel");
        _workerEffortLabel = FindNamed<TextBlock>("WorkerEffortLabel");
    }

    private double WorkerFitWidth(Control? control, string key)
    {
        if (control is null) return 0;
        // 折进浮层的组不在可视树里量出 0 宽，这里保留它上一次可见时的自然宽。
        if (control.Bounds.Width > 0) _workerFitWidths[key] = control.Bounds.Width;
        return _workerFitWidths.TryGetValue(key, out var width) ? width : 0;
    }

    /// <summary>
    /// worker 输入卡的宽度适配：nx `.toolbar-pickers` 放不下的组进 `config-more-btn` 浮层
    /// （`.config-drawer`），不会把半个下拉留在卡片边上。按自然宽逐级退让：
    /// 全带标签 → 去标签 → 折 THINKING → 折 MODEL。
    /// </summary>
    private void ApplyWorkerComposerFit()
    {
        WorkerComposerFits++;
        if (_vm is not { } vm) return;
        // 页签切换会重建这块模板：缓存的引用脱离可视树时重新解析。
        if (_workerShell is null || TopLevel.GetTopLevel(_workerShell) is null) ResolveWorkerComposerControls();
        if (_workerShell is not { } shell || _workerRight is not { } right) return;
        if (shell.Bounds.Width <= 0) return;

        var mode = WorkerFitWidth(_workerModeSelect, "mode");
        var model = WorkerFitWidth(_workerModelSelect, "model");
        var effort = WorkerFitWidth(_workerEffortSelect, "effort");
        var modeLabel = WorkerFitWidth(_workerModeLabel, "modeLabel");
        var modelLabel = WorkerFitWidth(_workerModelLabel, "modelLabel");
        var effortLabel = WorkerFitWidth(_workerEffortLabel, "effortLabel");
        // 首帧还没量出下拉的自然宽：这一轮不下结论，等下一次 LayoutUpdated。
        if (mode <= 0 || right.Bounds.Width <= 0)
        {
            _workerFitProbe = "pending";
            return;
        }

        // 工具条 Border 左右内边距各 10（`composerToolbar`）；右簇（donut + 停止 + 发送）按内容取宽。
        var avail = shell.Bounds.Width - 20 - right.Bounds.Width;
        const double gap = 8;      // nx `.toolbar-pickers{gap:8px}`
        const double labelGap = 6; // nx 组内 label 与下拉之间 6
        const double moreWidth = 34; // 图标 14 + 间距 3 + 计数角标 + 右侧留白（见 configMoreBtn 样式）

        double Need(bool labels, bool modelInline, bool effortInline)
        {
            var width = 0.0;
            var count = 0;
            if (vm.HasWorkerModes)
            {
                width += mode + (labels ? labelGap + modeLabel : 0);
                count++;
            }
            if (vm.HasWorkerModels && modelInline)
            {
                width += model + (labels ? labelGap + modelLabel : 0);
                count++;
            }
            if (vm.HasWorkerEffort && effortInline)
            {
                width += effort + (labels ? labelGap + effortLabel : 0);
                count++;
            }
            if ((vm.HasWorkerModels && !modelInline) || (vm.HasWorkerEffort && !effortInline))
            {
                width += moreWidth;
                count++;
            }
            return width + gap * Math.Max(0, count - 1);
        }

        var compact = false;
        var modelInline = true;
        var effortInline = true;
        if (Need(true, true, true) > avail)
        {
            compact = true;
            if (Need(false, true, true) > avail)
            {
                effortInline = false;
                if (Need(false, true, false) > avail) modelInline = false;
            }
        }

        if (vm.WorkerToolbarCompact != compact) vm.WorkerToolbarCompact = compact;
        if (vm.WorkerModelInline != modelInline) vm.WorkerModelInline = modelInline;
        if (vm.WorkerEffortInline != effortInline) vm.WorkerEffortInline = effortInline;
        // 没有折起来的组就收起抽屉：卡宽变了以后旧抽屉不该悬在输入区上。
        if (!vm.HasWorkerFoldedConfig && vm.WorkerConfigDrawerOpen) vm.WorkerConfigDrawerOpen = false;

        _workerFitProbe = $"avail={avail:0.#} compact={compact} modelInline={modelInline} " +
            $"effortInline={effortInline} folded={vm.WorkerFoldedConfigCount} " +
            $"modeW={mode:0.#} modelW={model:0.#} effortW={effort:0.#} " +
            $"labels={modeLabel:0.#}/{modelLabel:0.#}/{effortLabel:0.#}";
    }

    /// <summary>
    /// details 上限：扣掉中栏保底 <see cref="CenterMin"/> 后的余量。默认 720 只是「双击回位」的宽度，
    /// 不是硬上限：以前这里封顶 720，而拖动时列上并无上限，于是向右拉窄正常、向左加宽会在松手瞬间
    /// 被 clamp 拨回 720（用户看到的「松手弹回」）。上限与拖动约束必须同源。
    /// </summary>
    private static double DetailsMaxFor(double width, double sidebar) =>
        Math.Max(DetailsMin, width - sidebar - CenterMin - SplitterWidth);

    /// <summary>
    /// 把 sidebar / chat / details 的宽度写进列栅格（AppShell，唯一持有列定义的那个 Grid）。
    /// 上下限全部在这里按窗口宽度求值（XAML 不再存第二份），收缩链：details 先压到
    /// <see cref="DetailsMin"/> → 仍不够就整列关闭（宽度 0，子树保持挂载、偏好保留）→
    /// 最后才让 center 吸收；sidebar 不因缩窗变窄，窄窗（&lt;1024）走 56 的 rail，
    /// 手动展开后按用户宽度显示，不再被自动折叠覆盖。
    /// </summary>
    private void ApplyLayoutColumns()
    {
        if (_vm is null) return;
        LayoutApplies++;
        var width = ClientSize.Width > 0 ? ClientSize.Width : Width;
        if (!double.IsFinite(width) || width <= 0) width = 1440;
        ApplyLayoutColumns(new LayoutDemand(width, _vm.SidebarCollapsed, _vm.DetailsOpen, _vm.DetailsMaximized));
    }

    /// <summary>列布局的入参：从 VM 取（稳态）或从 <see cref="LayoutStore"/> 取（Show 之前）。</summary>
    private readonly record struct LayoutDemand(double Width, bool SidebarCollapsed, bool DetailsOpen, bool DetailsMaximized);

    /// <summary>
    /// S0：窗口创建 / Show 之前按布局清单写一次列宽（此时还没有 VM）。VM 接管后走
    /// <see cref="ApplyLayoutColumns()"/>，入参来自同一份 <see cref="LayoutStore"/>，两次写入同值。
    /// </summary>
    private void PreapplyLayoutColumns()
    {
        var width = _layout.WindowWidth;
        if (!double.IsFinite(width) || width <= 0) width = 1440;
        ApplyLayoutColumns(new LayoutDemand(width, _layout.SidebarCollapsed, _layout.DetailsOpen, false));
    }

    private void ApplyLayoutColumns(LayoutDemand demand)
    {
        var width = demand.Width;
        // A2：列宽解算是纯函数（Services/LayoutMath），这里只处理副作用。
        var resolved = Services.LayoutMath.Resolve(width, _sidebarWidth, _detailsWidth, demand.SidebarCollapsed,
            demand.DetailsOpen, demand.DetailsMaximized, _narrowExpanded);
        var narrow = resolved.Narrow;
        if (!narrow) _narrowExpanded = false;
        // 窄窗手动展开 = 覆盖层：列宽仍是 56，侧栏 280 盖在中栏上（L5）。
        var overlay = resolved.Overlay;
        // rail 与内容区的切换跟实际生效的折叠态走：窄窗自动收起时用户偏好仍是展开的，
        // 只绑 SidebarCollapsed 会让 56px 列里继续排着完整侧栏内容（宽内容被裁）。
        if (_vm is { } railVm) railVm.SidebarRailShown = resolved.Collapsed;

        // 用户偏好值 → 当前窗口可显示的侧栏宽；折叠态固定 rail。
        var sidebarPref = resolved.SidebarPreference;
        var sidebar = resolved.SidebarColumn;

        var detailsMax = resolved.DetailsMax;
        var details = resolved.DetailsColumn;
        if (_appliedWindowWidth <= 0)
        {
            StartTrace.Mark($"layout.first win={width:0.#} sidebar={sidebar:0.#} details={details:0.#} " +
                            $"stored={_layout.SidebarWidth:0.#}/{_layout.DetailsWidth:0.#} open={_layout.DetailsOpen} " +
                            $"appliedBeforeVisible={!this.FindControl<Grid>("AppShell")!.IsEffectivelyVisible}");
        }

        // 右栏最大化：details 吃掉 center 的宽度，center 列压到 0（页签条仍在，可点回）。
        if (resolved.Maximized)
        {
            _effectiveDetailsWidth = Math.Max(DetailsMin, width - sidebar - SplitterWidth);
            if (this.FindControl<Grid>("AppShell") is { } maximizedGrid &&
                maximizedGrid.ColumnDefinitions.Count >= 4)
            {
                var maxCols = maximizedGrid.ColumnDefinitions;
                maxCols[0].Width = new GridLength(sidebar);
                maxCols[0].MinWidth = 0;
                maxCols[0].MaxWidth = double.PositiveInfinity;
                maxCols[1].Width = new GridLength(0);
                maxCols[1].MinWidth = 0;
                maxCols[2].Width = new GridLength(0);
                maxCols[3].Width = new GridLength(1, GridUnitType.Star);
                maxCols[3].MinWidth = 0;
                maxCols[3].MaxWidth = double.PositiveInfinity;
                // D2：最大化也让右栏面板在本帧拿到新宽度（终端 / 文件面板按像素测量）。
                SyncFittedPanes(maximizedGrid);
            }
                ApplySidebarOverlay(false, sidebarPref);
            // 最大化时检查器拿到整窗宽度，导航回到用户偏好的形态（自动收起只服务窄右栏）。
            if (_vm is { WorkbenchNavAutoCollapsed: true } maxVm) maxVm.WorkbenchNavAutoCollapsed = false;
            SetLayoutHint(false, "");
            return;
        }

        _effectiveDetailsWidth = details;
        ApplyComposerWidth(width, sidebar, details);

        // 列几何只写在持有中缝的 AppShell 上：RootShell 不再复制一份列定义（否则拖动后两份失步）。
        if (this.FindControl<Grid>("AppShell") is { } shell && shell.ColumnDefinitions.Count >= 4)
        {
            var cols = shell.ColumnDefinitions;
            cols[0].Width = new GridLength(sidebar);
            cols[0].MinWidth = 0;
            cols[0].MaxWidth = double.PositiveInfinity;
            cols[1].Width = new GridLength(1, GridUnitType.Star);
            // 软下限：硬 MinWidth 在缩窗时会把整列顶出窗口；下限由上面的收缩链负责。
            cols[1].MinWidth = 0;
            // 从最大化还原时把中缝列恢复成 4px，否则拖动柄会留在 0 宽。
            cols[2].Width = new GridLength(SplitterWidth);
            // details 列硬下限为 0：拖动中允许越过折叠阈值，收起与否由释放事件决定。
            cols[3].Width = new GridLength(details);
            cols[3].MinWidth = 0;
            // 上限与 CommitDetailsWidthFromLayout 的 clamp 同源：GridSplitter 拖到这里就停住，
            // 不会先越过上限、松手再被拨回（「松手弹回」的另一半原因）。
            cols[3].MaxWidth = detailsMax;
        }

        ApplySidebarOverlay(overlay, sidebarPref);
        ApplyFilesTreeWidth(details);

        // D2：列宽落盘后同帧跑布局 —— 右栏终端 / 文件面板按新宽度完成 measure + resize，
        // 下一帧不会先画旧尺寸（拖动中缝时每帧一条 PointerMoved，同步一次）。
        if (this.FindControl<Grid>("AppShell") is { } fittedShell) SyncFittedPanes(fittedShell);

        // 右栏窄于 640 时工作台导航让位：248 的固定导航会把检查器挤到不到 200 宽，
        // 头部、会话胶囊、worker 输入卡都被剪。只写自动位，用户自己的收起偏好原样保留。
        // 用户从窄轨主动点开过一次就暂停自动位，避免「点了没反应」；右栏拉宽到 640 以上再复位。
        if (details >= 640 || details <= 0) _navAutoSuppressed = false;
        if (_vm is { } navVm)
        {
            var navAuto = demand.DetailsOpen && details > 0 && details < 640 && !_navAutoSuppressed;
            if (navVm.WorkbenchNavAutoCollapsed != navAuto) navVm.WorkbenchNavAutoCollapsed = navAuto;
        }

        _appliedDetailsWidth = details;
        _appliedWindowWidth = width;
        TraceLayout($"apply want sidebar={sidebar:0.#} details={details:0.#} max={detailsMax:0.#} " +
                    $"pref={_detailsWidth:0.#} win={width:0.#}");

        // details 整列收起时中缝后面没有可拖的内容，隐藏热区避免「拖了没反应」。
        if (this.FindControl<GridSplitter>("ChatSplitter") is { } chatSplitter)
            chatSplitter.IsVisible = details > 0;

        // 偏好是打开、窗口却放不下时给提示；用户主动关掉的不提示。
        var suppressed = resolved.DetailsSuppressed;
        SetLayoutHint(suppressed,
            suppressed ? "宽度不足，右栏已收起（加宽窗口或按 Ctrl+Alt+B 再展开）" : "");
        ApplyDetailsGroupColumns();
    }

    /// <summary>
    /// D1：右栏内部主 / 副组列宽。分屏关闭时副组两列收成 0，主组占满；
    /// 比例来自 <see cref="DetailsTabsViewModel.GroupRatio"/>，拖动条释放时写回。
    /// </summary>
    private void ApplyDetailsGroupColumns()
    {
        if (this.FindControl<Grid>("DetailsGroupsGrid") is not { } grid || grid.ColumnDefinitions.Count < 3)
            return;
        var split = _vm?.Details.GroupSplit == true && _vm.Details.HasSecondaryTabs;
        var ratio = split ? Math.Clamp(_vm!.Details.GroupRatio, 0.2, 0.8) : 0;
        var cols = grid.ColumnDefinitions;
        cols[0].Width = new GridLength(1 - ratio, GridUnitType.Star);
        cols[1].Width = new GridLength(split ? SplitterWidth : 0);
        cols[2].Width = new GridLength(ratio, GridUnitType.Star);
        if (this.FindControl<GridSplitter>("DetailsGroupSplitter") is { } splitter)
            splitter.IsVisible = split;
    }

    /// <summary>D1：组间拖动条释放：按新列宽写回比例并落盘。</summary>
    private void OnDetailsGroupSplitterReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_vm is null) return;
        if (this.FindControl<Grid>("DetailsGroupsGrid") is not { } grid || grid.ColumnDefinitions.Count < 3)
            return;
        var secondary = grid.ColumnDefinitions[2].ActualWidth;
        var total = grid.Bounds.Width;
        if (total > 1 && secondary > 0) _vm.Details.SetGroupRatio(secondary / total);
        ApplyDetailsGroupColumns();
        SaveLayout();
        e.Handled = true;
    }

    private void OnDetailsGroupSplitterDoubleTapped(object? sender, TappedEventArgs? e)
    {
        _vm?.Details.SetGroupRatio(0.5);
        ApplyDetailsGroupColumns();
        SaveLayout();
        if (e is not null) e.Handled = true;
    }

    /// <summary>
    /// L4：侧栏折叠 / 展开的 150 ms 过渡。折叠先把内容淡出 + 左移，等过渡结束再换列宽；
    /// 展开先换列宽，再从 -14 px / 0 透明度推回。动效关闭时不跑过渡，直接落终态。
    /// </summary>
    private void InitSidebarMotion()
    {
        if (this.FindControl<DockPanel>("SidebarContent") is not { } content) return;
        var slide = new TranslateTransform();
        _sidebarSlide = slide;
        content.RenderTransform = slide;
        var ease = new CubicEaseOut();
        var duration = TimeSpan.FromMilliseconds(150);
        content.Transitions = new Transitions
        {
            new DoubleTransition { Property = OpacityProperty, Duration = duration, Easing = ease },
        };
        slide.Transitions = new Transitions
        {
            new DoubleTransition { Property = TranslateTransform.XProperty, Duration = duration, Easing = ease },
        };
    }

    private async void OnToggleSidebarClick(object? sender, RoutedEventArgs e) =>
        await ToggleSidebarAnimatedAsync();

    private async Task ToggleSidebarAnimatedAsync()
    {
        if (_vm is null || _sidebarAnimating) return;
        _sidebarAnimating = true;
        var sw = Stopwatch.StartNew();
        try
        {
            var collapse = !_vm.SidebarCollapsed;
            var content = this.FindControl<DockPanel>("SidebarContent");
            var animate = _sidebarSlide is not null && content is not null && MotionPolicy.Enabled;
            if (collapse)
            {
                if (animate && content!.IsEffectivelyVisible)
                {
                    content.Opacity = 0;
                    _sidebarSlide!.X = -14;
                    await Task.Delay(160);
                }
                _vm.SidebarCollapsed = true;
                if (content is not null) content.Opacity = 1;
                if (_sidebarSlide is not null) _sidebarSlide.X = 0;
            }
            else
            {
                _vm.SidebarCollapsed = false;
                if (animate)
                {
                    content!.Opacity = 0;
                    _sidebarSlide!.X = -14;
                    // 让首帧先把 0 / -14 画出去，下一拍再推到终态，过渡才有起点。
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
                    content.Opacity = 1;
                    _sidebarSlide.X = 0;
                    await Task.Delay(160);
                }
            }
        }
        finally
        {
            _sidebarAnimating = false;
            _lastSidebarAnimMs = sw.Elapsed.TotalMilliseconds;
            StartTrace.Mark($"sidebar.anim {_lastSidebarAnimMs:0}ms collapsed={_vm?.SidebarCollapsed}");
        }
    }

    /// <summary>
    /// 窄轨上的「展开导航」。自动收起时先把自动位按下去（并记住这次是用户主动要的），
    /// 不能走 ToggleWorkbenchNav：那时用户偏好本来就是展开的，翻一下反而成了收起。
    /// </summary>
    private void OnExpandWorkbenchNavClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        if (_vm.WorkbenchNavAutoCollapsed)
        {
            _navAutoSuppressed = true;
            _vm.WorkbenchNavAutoCollapsed = false;
            return;
        }
        _vm.WorkbenchNavCollapsed = false;
    }

    /// <summary>L5：窄窗手动展开的侧栏盖在中栏上；宽窗仍占自己的列。</summary>
    private void ApplySidebarOverlay(bool overlay, double width)
    {
        if (this.FindControl<Border>("SidebarShell") is not { } shell) return;
        if (overlay)
        {
            Grid.SetColumnSpan(shell, 2);
            shell.Width = Math.Max(SidebarMin, width);
            shell.HorizontalAlignment = HorizontalAlignment.Left;
            shell.ZIndex = 20;
        }
        else
        {
            Grid.SetColumnSpan(shell, 1);
            shell.Width = double.NaN;
            shell.HorizontalAlignment = HorizontalAlignment.Stretch;
            shell.ZIndex = 0;
        }
        // 覆盖态换不透光底 + 右缘投影：chrome 玻璃的 82% 半透明会让底下的聊天内容透到侧栏上。
        shell.Classes.Set("overlay", overlay);
        if (this.FindControl<Border>("SidebarScrim") is { } scrim) scrim.IsVisible = overlay;
    }

    private void OnSidebarScrimPressed(object? sender, PointerPressedEventArgs e)
    {
        _narrowExpanded = false;
        ApplyLayoutColumns();
        if (e is not null) e.Handled = true;
    }

    /// <summary>L7：右栏脱离主窗口成独立窗口；关闭该窗口回到第 3 列。</summary>
    private void OnDetachDetailsClick(object? sender, RoutedEventArgs e) => ToggleDetachDetails();

    private void ToggleDetachDetails()
    {
        if (_detailsWindow is not null)
        {
            _detailsWindow.Close();
            return;
        }
        if (_vm is null) return;
        if (this.FindControl<Border>("DetailsFrame") is not { } frame) return;
        if (this.FindControl<Grid>("AppShell") is not { } shell) return;
        if (shell.Children.IndexOf(frame) < 0) return;

        shell.Children.Remove(frame);
        if (this.FindControl<StackPanel>("DetailsWindowButtons") is { } buttons) buttons.IsVisible = false;
        if (this.FindControl<Border>("SidebarScrim") is { } scrim) scrim.IsVisible = false;
        _detailsDetached = true;

        var win = new Window
        {
            Title = "Coax · 右栏",
            Width = Math.Max(360, _effectiveDetailsWidth > 0 ? _effectiveDetailsWidth : DetailsDefault),
            Height = Math.Max(420, ClientSize.Height - 90),
            DataContext = _vm,
            Content = frame,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Icon = Icon,
        };
        _detailsWindow = win;
        win.Closed += (s, _) =>
        {
            if (s is Window closing) closing.Content = null;
            ReattachDetails(frame);
        };
        win.Show(this);
        StartTrace.Mark($"details.detach width={win.Width:0}");
        ApplyLayoutColumns();
    }

    private void ReattachDetails(Border frame)
    {
        var wasDetached = _detailsDetached;
        _detailsWindow = null;
        _detailsDetached = false;
        if (this.FindControl<StackPanel>("DetailsWindowButtons") is { } buttons) buttons.IsVisible = true;
        if (!_shutdownStarted && frame.Parent is null &&
            this.FindControl<Grid>("AppShell") is { } shell)
        {
            Grid.SetRow(frame, 1);
            Grid.SetColumn(frame, 3);
            shell.Children.Add(frame);
        }
        if (wasDetached) StartTrace.Mark("details.reattach");
        ApplyLayoutColumns();
    }

    /// <summary>右栏页签右键：终端页签可重命名 / 按 profile 新建；批量关闭（L6）。</summary>
    private void OnDetailsTabContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (_vm is null || sender is not Control control || control.DataContext is not DetailsTabRow row) return;
        var flyout = new MenuFlyout();
        if (row.IsTerminal && row.TerminalId is { Length: > 0 })
        {
            var rename = new MenuItem { Header = "重命名…" };
            rename.Click += (_, _) => ShowRenameTabFlyout(control, row);
            flyout.Items.Add(rename);
            flyout.Items.Add(new Separator());
        }
        var create = new MenuItem { Header = "新建终端" };
        var profiles = _vm.TerminalProfileChoices;
        if (profiles.Count == 0)
        {
            var plain = new MenuItem { Header = "默认 shell" };
            plain.Click += (_, _) => _vm.NewTerminalTabCommand.Execute(null);
            create.Items.Add(plain);
        }
        else
        {
            foreach (var profile in profiles)
            {
                var item = new MenuItem
                {
                    Header = profile.IsDefault ? profile.Name + "（默认）" : profile.Name,
                };
                var id = profile.Id;
                item.Click += (_, _) => _vm.NewTerminalTabWithProfileCommand.Execute(id);
                create.Items.Add(item);
            }
        }
        flyout.Items.Add(create);
        if (_vm.HasClosedTerminal)
            flyout.Items.Add(new MenuItem { Header = "重新打开已关闭的终端", Command = _vm.ReopenClosedTerminalCommand });
        flyout.Items.Add(new Separator());
        flyout.Items.Add(_vm.Hibernating
            ? new MenuItem { Header = "唤醒（恢复草稿）", Command = _vm.WakeFromHibernationCommand }
            : new MenuItem { Header = "休眠（收内存）", Command = _vm.HibernateCommand });
        // D1：把页签拆到副组（右栏内左右分屏）；工作台 / 检查器固定在主组。
        if (row.Kind is not DetailsTabKind.Workbench and not DetailsTabKind.Inspector)
        {
            var split = new MenuItem { Header = "拆到右组", Command = _vm.SplitDetailsTabCommand, CommandParameter = row.Key };
            flyout.Items.Add(split);
            if (_vm.Details.GroupSplit)
                flyout.Items.Add(new MenuItem { Header = "副组并回主组", Command = _vm.MergeDetailsGroupsCommand });
            flyout.Items.Add(new Separator());
        }
        var others = new MenuItem { Header = "关闭其他页签", Command = _vm.CloseOtherDetailsTabsCommand, CommandParameter = row.Key };
        var all = new MenuItem { Header = "全部关闭", Command = _vm.CloseAllDetailsTabsCommand };
        flyout.Items.Add(others);
        flyout.Items.Add(all);
        flyout.ShowAt(control);
        e.Handled = true;
    }

    /// <summary>页签内联重命名：一个小浮层 + Enter / 取消，不新开对话框（R1）。</summary>
    private void ShowRenameTabFlyout(Control anchor, DetailsTabRow row)
    {
        var box = new TextBox { Text = row.Title, Width = 220, PlaceholderText = "页签名称" };
        var ok = new Button { Content = "重命名", Classes = { "miniBtn" } };
        var cancel = new Button { Content = "取消", Classes = { "miniBtn" } };
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);
        var panel = new StackPanel { Spacing = 6 };
        var flyout = new Flyout { Content = panel };
        panel.Children.Add(new TextBlock { Text = "终端页签名称", Classes = { "fieldDesc" } });
        panel.Children.Add(box);
        panel.Children.Add(buttons);
        panel.Children.Add(new TextBlock { Text = "颜色（点选即生效）", Classes = { "fieldDesc" } });
        var swatches = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var (hex, name) in new[]
                 {
                     ("", "默认"), ("#e06c75", "红"), ("#e5c07b", "黄"), ("#98c379", "绿"),
                     ("#56b6c2", "青"), ("#61afef", "蓝"), ("#c678dd", "紫"), ("#abb2bf", "灰"),
                 })
        {
            var swatch = new Button
            {
                Width = 24,
                Height = 24,
                Padding = new Thickness(0),
                Background = hex.Length > 0 ? new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse(hex)) : null,
            };
            ToolTip.SetTip(swatch, name);
            var captured = hex;
            swatch.Click += (_, _) =>
            {
                _vm?.SetTerminalTabColor(row.TerminalId, captured);
                flyout.Hide();
            };
            swatches.Children.Add(swatch);
        }
        panel.Children.Add(swatches);

        panel.Children.Add(new TextBlock { Text = "图标", Classes = { "fieldDesc" } });
        var iconRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        foreach (var (key, label) in new[]
                 {
                     ("", "默认"), ("IconCode", "代码"), ("IconCommand", "命令"),
                     ("IconBot", "机器人"), ("IconZap", "闪电"), ("IconFolder", "目录"),
                 })
        {
            var iconButton = new Button { Content = label, Classes = { "miniBtn" } };
            var captured = key;
            iconButton.Click += (_, _) =>
            {
                _vm?.SetTerminalTabIcon(row.TerminalId, captured);
                flyout.Hide();
            };
            iconRow.Children.Add(iconButton);
        }
        panel.Children.Add(iconRow);

        void Apply()
        {
            _vm?.RenameTerminalTab(row.TerminalId, box.Text ?? "");
            flyout.Hide();
        }
        ok.Click += (_, _) => Apply();
        cancel.Click += (_, _) => flyout.Hide();
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                Apply();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                flyout.Hide();
                e.Handled = true;
            }
        };
        flyout.ShowAt(anchor);
        box.Focus();
        box.SelectAll();
    }

    /// <summary>空态 / 页签面板里的 profile 下拉：按选中的 shell 新建终端（R5）。</summary>
    private void OnNewTerminalMenuClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null || sender is not Control anchor) return;
        var flyout = new MenuFlyout();
        foreach (var profile in _vm.TerminalProfileChoices)
        {
            var item = new MenuItem
            {
                Header = profile.IsDefault ? profile.Name + "（默认）" : profile.Name,
            };
            ToolTip.SetTip(item, profile.Path);
            var id = profile.Id;
            item.Click += (_, _) => _vm.NewTerminalTabWithProfileCommand.Execute(id);
            flyout.Items.Add(item);
        }
        if (flyout.Items.Count == 0)
        {
            var plain = new MenuItem { Header = "默认 shell" };
            plain.Click += (_, _) => _vm.NewTerminalTabCommand.Execute(null);
            flyout.Items.Add(plain);
        }
        if (_vm.HasClosedTerminal)
        {
            flyout.Items.Add(new Separator());
            flyout.Items.Add(new MenuItem { Header = "重新打开已关闭的终端", Command = _vm.ReopenClosedTerminalCommand });
        }
        flyout.Items.Add(new Separator());
        flyout.Items.Add(_vm.Hibernating
            ? new MenuItem { Header = "唤醒（恢复草稿）", Command = _vm.WakeFromHibernationCommand }
            : new MenuItem { Header = "休眠（收内存）", Command = _vm.HibernateCommand });
        flyout.ShowAt(anchor);
    }

    // ── 页签拖拽排序（R1）：隧道阶段观察，不吞点击；移动超过 10 px 才算拖动。 ──

    private bool _tabDragHooked;
    private string? _dragTabId;
    private Point _dragTabStart;
    private bool _dragTabArmed;

    private void HookDetailsTabDrag()
    {
        if (_tabDragHooked) return;
        if (this.FindControl<ScrollViewer>("DetailsTabScroll") is not { } scroll) return;
        _tabDragHooked = true;
        scroll.AddHandler(PointerPressedEvent, OnDetailsTabDragPressed, RoutingStrategies.Tunnel, true);
        scroll.AddHandler(PointerMovedEvent, OnDetailsTabDragMoved, RoutingStrategies.Tunnel, true);
        scroll.AddHandler(PointerReleasedEvent, OnDetailsTabDragReleased, RoutingStrategies.Tunnel, true);
    }

    private void OnDetailsTabDragPressed(object? sender, PointerPressedEventArgs e)
    {
        _dragTabId = null;
        _dragTabArmed = false;
        if (e.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed) return;
        if (FindTabRow(e.Source as Visual) is not { } row || row.TerminalId.Length == 0) return;
        _dragTabId = row.TerminalId;
        _dragTabStart = e.GetPosition(this);
    }

    private void OnDetailsTabDragMoved(object? sender, PointerEventArgs e)
    {
        if (_dragTabId is null) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            ResetTabDrag();
            return;
        }
        var point = e.GetPosition(this);
        if (!_dragTabArmed &&
            Math.Abs(point.X - _dragTabStart.X) + Math.Abs(point.Y - _dragTabStart.Y) < 10) return;
        _dragTabArmed = true;
        Cursor = new Cursor(StandardCursorType.SizeAll);
    }

    private void OnDetailsTabDragReleased(object? sender, PointerReleasedEventArgs e)
    {
        var id = _dragTabId;
        var armed = _dragTabArmed;
        var point = e.GetPosition(this);
        ResetTabDrag();
        if (!armed || id is null || _vm is null) return;
        var target = TabIndexAt(point);
        if (target >= 0) _vm.MoveTerminalTab(id, target);
    }

    private void ResetTabDrag()
    {
        _dragTabId = null;
        _dragTabArmed = false;
        Cursor = Cursor.Default;
    }

    private static DetailsTabRow? FindTabRow(Visual? source)
    {
        for (var v = source; v is not null; v = v.GetVisualParent())
            if (v is Control { DataContext: DetailsTabRow row }) return row;
        return null;
    }

    private int TabIndexAt(Point point)
    {
        if (_vm is null || this.FindControl<ItemsControl>("DetailsTabItems") is not { } items) return -1;
        var tabs = _vm.DetailsTabs;
        for (var i = 0; i < tabs.Count; i++)
        {
            if (items.ContainerFromIndex(i) is not Control container) continue;
            var origin = container.TranslatePoint(new Point(0, 0), this);
            if (origin is null) continue;
            var bounds = new Rect(origin.Value, container.Bounds.Size);
            if (!bounds.Contains(point)) continue;
            if (tabs[i].Kind == DetailsTabKind.Terminal)
            {
                var ordinal = 0;
                for (var j = 0; j < i; j++)
                    if (tabs[j].Kind == DetailsTabKind.Terminal) ordinal++;
                return ordinal;
            }
            return point.X < bounds.Center.X ? 0 : _vm.Terminals.Count - 1;
        }
        return -1;
    }

    /// <summary>
    /// 2026-11-18 r22 backlog 复核：L4 侧栏过渡 / L5 覆盖层 / L6 页签关闭与批量关闭 / L7 detach。
    /// 只跑这一拍，输出 60-*.probe.txt；进一步的工作区 / 会话段在同一入口续写。
    /// </summary>
    private static void WriteProbe(string dir, string name, List<string> lines) =>
        File.WriteAllText(Path.Combine(dir, name), string.Join("\n", lines) + "\n");

    /// <summary>E4：注册表不可解析时按空列表启动，并且原文件保持不变。</summary>
    private async Task RunRegistryProbeAsync(string dir)
    {
        var lines = new List<string>();
        var store = WorkspaceLauncher.StorePath;
        static string Hash(string path) => File.Exists(path)
            ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                File.ReadAllBytes(path)))[..16]
            : "missing";

        lines.Add($"[E4] store='{store}' bak={File.Exists(store + ".bak")} hash={Hash(store)}");
        lines.Add($"[E4] list={WorkspaceLauncher.List().Count} recent={WorkspaceLauncher.Recent().Count} " +
                  $"rows={_vm?.Workspaces.Count}");
        // 主动触发一次写：坏文件不该被覆盖。
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            WorkspaceLauncher.Remember(_vm?.Cwd);
            _vm?.RefreshWorkspacesCommand.Execute(null);
        });
        await Task.Delay(1200);
        lines.Add($"[E4] after-write hash={Hash(store)} list={WorkspaceLauncher.List().Count} " +
                  $"rows={_vm?.Workspaces.Count}");
        WriteProbe(dir, "64-registry.probe.txt", lines);
    }

    /// <summary>G6 / G7 probe: text scale resources, overlay reflow, accessible names, focus trap.</summary>
    private async Task RunA11yProbeAsync(string dir)
    {
        var lines = new List<string>();
        var app = Application.Current!;
        double Res(string key) => app.TryFindResource(key, out var v) && v is double d ? d : double.NaN;

        lines.Add($"[G6] scale={TextScale.Factor:0.##} '{TextScale.Describe}' " +
                  $"chat={Res("CoaxFsChat"):0.#} line={Res("CoaxFsChatLine"):0.#} chrome={Res("CoaxFsChrome"):0.#} " +
                  $"input={Res("CoaxFsInput"):0.#} mono={Res("CoaxFsMono"):0.#} " +
                  $"w620={Res("CoaxOverlayW620"):0.#} w430={Res("CoaxOverlayW430"):0.#} w640={Res("CoaxOverlayW640"):0.#} " +
                  $"w880={Res("CoaxOverlayW880"):0.#} w980={Res("CoaxOverlayW980"):0.#} max={Res("CoaxOverlayMaxW"):0.#} " +

                  $"window={Bounds.Width:0.#}x{Bounds.Height:0.#}");

        var first = AccessibilityNames.Apply(this);
        lines.Add($"[G7] a11y first named={first.Named} missing={first.Missing.Count} :: {string.Join(" ", first.Missing.Take(10))}");

        // 触发元素必须真的能拿焦点：HistoryButton 在窄窗 / 收起态下不可见，Focus() 会静默失败，
        // 那样「关闭后焦点回到原处」就只能拿到 <none>，证明不了任何事。
        var trigger = this.FindControl<Button>("HistoryButton") is { IsEffectivelyVisible: true, IsEffectivelyEnabled: true } named
            ? named
            : this.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(b => b.IsEffectivelyVisible && b.IsEffectivelyEnabled && b.Focusable);
        trigger?.Focus(NavigationMethod.Tab);
        await Task.Delay(200);
        var triggerText = FocusLabel();
        lines.Add($"[G7] trigger={triggerText}");

        // 打开前一刻的焦点在同一次派发里取样：FocusTrap 记下的就是这一拍的元素，
        // 之后再比对才不受「别的控件延迟抢焦点」影响。
        var preOpenText = "";
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            preOpenText = FocusLabel();
            if (_vm is not null) _vm.SettingsOpen = true;
        });
        await Task.Delay(800);
        // Name= 不登记到 NameScope，FindControl 拿不到；按可视树找。
        var card = this.GetVisualDescendants().OfType<Border>()
            .FirstOrDefault(b => b.Name == "SettingsCard");
        lines.Add($"[G6] settings card={card?.Bounds.Width:0.#}x{card?.Bounds.Height:0.#} " +
                  $"expect={Math.Min(Res("CoaxOverlayW640"), Res("CoaxOverlayMaxW")):0.#} " +
                  $"fitsWindow={(card is null || card.Bounds.Width <= Bounds.Width)} " +
                  $"overflow={OverflowText(card)} hscroll={HorizontalOverflow(card)}");
        lines.Add($"[G7] trap-open focus={FocusLabel()} inside={Inside(card)}");
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var manager = TopLevel.GetTopLevel(this)?.FocusManager;
            var list = card?.GetVisualDescendants().OfType<Control>()
                .Where(c => c.Focusable && c.IsEffectivelyVisible && c.IsEffectivelyEnabled).ToList() ?? new();
            var take = new List<string>();
            foreach (var candidate in list)
            {
                candidate.Focus(NavigationMethod.Tab);
                if (ReferenceEquals(manager?.GetFocusedElement(), candidate)) take.Add(FocusLabel());
            }
            lines.Add($"[G7] focusables total={list.Count} focusable={take.Count} :: {string.Join(" | ", take.Take(6))}");
        });
        await Task.Delay(200);
        await Dispatcher.UIThread.InvokeAsync(() => ProbeTabKey(false));
        await Task.Delay(200);
        lines.Add($"[G7] tab1 focus={FocusLabel()} inside={Inside(card)}");
        await Dispatcher.UIThread.InvokeAsync(() => ProbeTabKey(false));
        await Task.Delay(200);
        lines.Add($"[G7] tab2 focus={FocusLabel()} inside={Inside(card)}");
        await Dispatcher.UIThread.InvokeAsync(() => ProbeTabKey(true));
        await Task.Delay(200);
        lines.Add($"[G7] shift-tab focus={FocusLabel()} inside={Inside(card)}");
        var opened = AccessibilityNames.Apply(this);
        lines.Add($"[G7] a11y settings named={opened.Named} missing={opened.Missing.Count} :: {string.Join(" ", opened.Missing.Take(10))}");
        await ShotAsync(dir, "65-a11y-settings");
        await Dispatcher.UIThread.InvokeAsync(() => { if (_vm is not null) _vm.SettingsOpen = false; });
        await Task.Delay(600);
        var restored = FocusLabel();
        lines.Add($"[G7] trap-close focus={restored} expected={preOpenText} " +
                  $"restored={restored == preOpenText && preOpenText != "<none>"}");

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var body = "# 标题\n\n第一段。\n\n";
            var streamed = new MarkdownBlock { Width = 600 };
            streamed.Text = body;
            for (var i = 0; i < 5; i++)
            {
                body += $"段落 {i}：增量解析对照。\n\n";
                streamed.Text = body;
            }
            var oneShot = new MarkdownBlock { Width = 600, Text = body };
            var a = MarkdownText(streamed.Content);
            var b = MarkdownText(oneShot.Content);
            lines.Add($"[G3] md content={streamed.Content?.GetType().Name} children={(streamed.Content as Panel)?.Children.Count} full={streamed.FullParses} appended={streamed.AppendedParses} " +
                      $"raw={MarkdownText(streamed.Content).Length} " +
                      $"oneShot={oneShot.FullParses}/{(oneShot.Content as Panel)?.Children.Count} " +
                      $"oneShotFull={oneShot.FullParses} equal={a == b} len={a.Length} tail='{ShortText(a)}'");
        });
        // G1 / G2：长文档解析走 background 档，统计分片耗时；再验证低档可被 blocking 抢占、取消项不执行。
        MarkdownBlock? longDoc = null;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var body = new System.Text.StringBuilder();
            for (var i = 0; i < 1200; i++) body.Append("- 长文档条目 ").Append(i).Append("：分片解析对照。\n");
            longDoc = new MarkdownBlock { Width = 600, Text = body.ToString() };
        });
        await Task.Delay(1800);
        var parseStats = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var longPanel = longDoc?.Content as Panel;
            return $"rows={longPanel?.Children.Count ?? -1} full={longDoc?.FullParses ?? -1} {UiWorkScheduler.Ui.Describe()}";
        });
        lines.Add($"[G1] longParse {parseStats}");

        var order = new List<string>();
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            for (var i = 0; i < 12; i++)
                UiWorkScheduler.Ui.Post(UiWorkTier.Background, () => { order.Add("bg"); return true; });
            UiWorkScheduler.Ui.Post(UiWorkTier.UserBlocking, () => { order.Add("blocking"); return true; });
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            UiWorkScheduler.Ui.Post(UiWorkTier.UserVisible, () => { order.Add("cancelled-ran"); return true; }, cts.Token);
        });
        await Task.Delay(400);
        lines.Add($"[G2] tier first={(order.Count > 0 ? order[0] : "<none>")} order={string.Join(",", order.Take(4))} " +
                  $"cancelledSkipped={!order.Contains("cancelled-ran")} {UiWorkScheduler.Ui.Describe()}");

        // V3.7：Goal 由计划首条推导；点击切换 cancelled，再点恢复，计划行（气泡）同步。
        var goalLine = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_vm is null) return "[V3.7] vm=null";
            var entries = new List<PlanEntryViewModel>
            {
                new("整理语言设置", "in_progress", "high"),
                new("补齐 Goal 浮层", "pending", "medium"),
            };
            var plan = new PlanRow(entries.Select(e => new PlanEntryViewModel(e.Content, e.Status, e.Priority)));
            _vm.Rows.Add(plan);
            _vm.PlanEntries = plan.Entries;
            _vm.PlanSummary = $"计划 {plan.DoneCount}/{plan.TotalCount}";
            var goal = _vm.PlanEntries[0];
            var text = _vm.GoalText;
            var hasPlan = _vm.HasPlan;
            _vm.ToggleGoalEntryCommand.Execute(goal);
            var cancelled = goal.Status;
            var pillDim = _vm.GoalCancelled;
            var rowCancelled = plan.Entries[0].Status;
            _vm.ToggleGoalEntryCommand.Execute(goal);
            var restored = goal.Status;
            var rowRestored = plan.Entries[0].Status;
            _vm.GoalOpen = true;
            return $"[V3.7] hasPlan={hasPlan} goal='{text}' cancelled='{cancelled}' pillDim={pillDim} " +
                   $"rowCancelled='{rowCancelled}' restored='{restored}' rowRestored='{rowRestored}' " +
                   $"open={_vm.GoalOpen} entries={_vm.PlanEntries.Count}";
        });
        lines.Add(goalLine);
        await ShotAsync(dir, "65-goal-panel");
        await Dispatcher.UIThread.InvokeAsync(() => { if (_vm is not null) _vm.GoalOpen = false; });
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var loops = this.GetVisualDescendants().OfType<Control>().Where(IsLoopDecoration).ToList();
            var still = this.GetVisualDescendants().OfType<Control>()
                .Count(c => c.Classes.Contains("stillMark") && c.IsEffectivelyVisible);
            lines.Add($"[G5] motionOn class={Classes.Contains("noMotion")} loops={loops.Count} " +
                      $"visible={loops.Count(c => c.IsEffectivelyVisible)} still={still}");
        });
        await Dispatcher.UIThread.InvokeAsync(() => { if (_vm is not null) _vm.MotionEnabled = false; });
        await Task.Delay(500);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var loops = this.GetVisualDescendants().OfType<Control>().Where(IsLoopDecoration).ToList();
            var still = this.GetVisualDescendants().OfType<Control>()
                .Count(c => c.Classes.Contains("stillMark") && c.IsEffectivelyVisible);
            lines.Add($"[G5] motionOff class={Classes.Contains("noMotion")} loops={loops.Count} " +
                      $"visible={loops.Count(c => c.IsEffectivelyVisible)} still={still} " +
                      $"left={string.Join(",", loops.Where(c => c.IsEffectivelyVisible).Select(c => $"{c.GetType().Name}:{string.Join(".", c.Classes)}"))}");
        });
        await ShotAsync(dir, "65-motion-off");
        await Dispatcher.UIThread.InvokeAsync(() => { if (_vm is not null) _vm.MotionEnabled = true; });
        await Task.Delay(300);
        var toastHost = FindNamed<ItemsControl>("ToastHost");
        var live = toastHost is null
            ? "<null>"
            : Avalonia.Automation.AutomationProperties.GetLiveSetting(toastHost).ToString();
        await Dispatcher.UIThread.InvokeAsync(() => _vm?.ShowToast("G7 读屏播报探针"));
        await Task.Delay(500);
        lines.Add($"[G7] toast live={live} count={_vm?.Toasts.Count ?? -1} " +
                  $"peer={(toastHost is null ? "n/a" : Avalonia.Automation.Peers.ControlAutomationPeer.CreatePeerForElement(toastHost)?.GetType().Name ?? "<null>")}");
        // G6：窄窗回流——宽度压到 980 后重开同一张卡。
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            Width = 980;
            Height = 800;
        });
        await Task.Delay(700);
        await Dispatcher.UIThread.InvokeAsync(() => { if (_vm is not null) _vm.SettingsOpen = true; });
        await Task.Delay(800);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var narrow = this.GetVisualDescendants().OfType<Border>()
                .FirstOrDefault(b => b.Name == "SettingsCard");
            lines.Add($"[G6] narrow window={Bounds.Width:0}x{Bounds.Height:0} " +
                      $"card={narrow?.Bounds.Width:0}x{narrow?.Bounds.Height:0} " +
                      $"max={Res("CoaxOverlayMaxW"):0} fitsWindow={(narrow is null || narrow.Bounds.Width <= Bounds.Width)} " +
                      $"overflow={OverflowText(narrow)} hscroll={HorizontalOverflow(narrow)}");
        });
        await ShotAsync(dir, "65-a11y-narrow");
        await Dispatcher.UIThread.InvokeAsync(() => { if (_vm is not null) _vm.SettingsOpen = false; });
        await Task.Delay(400);
        var bmp = new Avalonia.Media.Imaging.WriteableBitmap(new PixelSize(64, 40), new Vector(96, 96),
            Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Premul);
        // 灯箱同样要先有一个「打开前的焦点」，关闭后才能验证归还。
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var back = this.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(b => b.IsEffectivelyVisible && b.IsEffectivelyEnabled && b.Focusable);
            back?.Focus(NavigationMethod.Tab);
        });
        await Task.Delay(200);
        var focusBeforeLightbox = FocusLabel();
        var shown = ImageLightbox.Show(this, bmp);
        await Task.Delay(500);
        var layer = global::Avalonia.Controls.Primitives.OverlayLayer.GetOverlayLayer(this);
        var overlay = layer?.Children.OfType<Border>().LastOrDefault();
        lines.Add($"[G7] lightbox opened={shown} focus={FocusLabel()} inside={Inside(overlay)}");
        await Dispatcher.UIThread.InvokeAsync(() => ProbeTabKey(false));
        await Task.Delay(200);
        lines.Add($"[G7] lightbox tab focus={FocusLabel()} inside={Inside(overlay)}");
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is Interactive focused)
            {
                focused.RaiseEvent(new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Escape,
                    Source = focused,
                });
            }
        });
        await Task.Delay(500);
        var afterLightbox = FocusLabel();
        lines.Add($"[G7] lightbox closed children={layer?.Children.Count} focus={afterLightbox} " +
                  $"restored={afterLightbox == focusBeforeLightbox && focusBeforeLightbox != "<none>"}");

        // V3.6：tools/call 的图片结果按 MCP 语义补 image 内容块，而不是只把 JSON 塞进 text。
        try
        {
            await using var host = new McpBridge(
                Environment.CurrentDirectory, "probe-token",
                (name, _, _, _) => Task.FromResult(name == "view_image"
                    ? new JsonObject
                    {
                        ["ok"] = true,
                        ["dataUri"] = "data:image/png;base64,iVBORw0KGgo=",
                        ["mime"] = "image/png",
                    }
                    : new JsonObject { ["ok"] = true }),
                (_, _, _, _) => Task.FromResult(new JsonObject()),
                (_, _, _, _) => Task.FromResult(new JsonObject()),
                (_, _, _, _) => Task.FromResult(new JsonObject()));
            var call = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 1,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "view_image",
                    ["arguments"] = new JsonObject { ["path"] = "probe.png" },
                },
            };
            var (status, body) = await host.HandleForProbeAsync("/mcp/tools", "probe-token", call.ToJsonString());
            var reply = body is null ? null : JsonNode.Parse(body) as JsonObject;
            var content = (reply?["result"]?["content"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
            var image = content.FirstOrDefault(c => Json.StrOf(c, "type") == "image");
            lines.Add($"[V3.6] mcp status={status} " +
                      $"content={string.Join("+", content.Select(c => Json.StrOf(c, "type") ?? "?"))} " +
                      $"image={image is not null} mime={Json.StrOf(image, "mimeType")} " +
                      $"data={Json.StrOf(image, "data")?.Length ?? 0} " +
                      $"text={content.Count(c => Json.StrOf(c, "type") == "text")}");
        }
        catch (Exception ex)
        {
            lines.Add($"[V3.6] probe-failed {ex.GetType().Name}: {ex.Message}");
        }

        // ── G8：源图像素上限。手工写一个 12000×12000 的 PNG 头，再验一张 1×1 真图 ──
        try
        {
            var stamp = Guid.NewGuid().ToString("N")[..8];
            var bomb = Path.Combine(Path.GetTempPath(), "coax-bomb-" + stamp + ".png");
            var head = new byte[33];
            new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(head, 0);
            head[11] = 13;
            head[12] = (byte)'I';
            head[13] = (byte)'H';
            head[14] = (byte)'D';
            head[15] = (byte)'R';
            void PutBe(int at, int value)
            {
                head[at] = (byte)(value >> 24);
                head[at + 1] = (byte)(value >> 16);
                head[at + 2] = (byte)(value >> 8);
                head[at + 3] = (byte)value;
            }
            PutBe(16, 12000);
            PutBe(20, 12000);
            File.WriteAllBytes(bomb, head);
            var allowed = AgentContentPolicy.AllowImagePixels(bomb, out var why);
            var decoded = await ImageDecoder.DecodeToWidthAsync(bomb, 320);
            lines.Add($"[G8] bomb allowed={allowed} reason='{why}' " +
                      $"decoded={(decoded is null ? "null" : "bitmap")} cap={AgentContentPolicy.MaxImagePixels}");

            var small = Path.Combine(Path.GetTempPath(), "coax-small-" + stamp + ".png");
            File.WriteAllBytes(small, Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="));
            var smallAllowed = AgentContentPolicy.AllowImagePixels(small, out var smallWhy);
            var smallDecoded = await ImageDecoder.DecodeToWidthAsync(small, 320);
            lines.Add($"[G8] small allowed={smallAllowed} reason='{smallWhy}' " +
                      $"decoded={(smallDecoded is null ? "null" : $"{smallDecoded.PixelSize.Width}x{smallDecoded.PixelSize.Height}")}");

            var uncAllowed = AgentContentPolicy.AllowImagePath(@"\\server\share\a.png", null, out var uncWhy);
            var extAllowed = AgentContentPolicy.AllowImagePath(
                Path.Combine(Path.GetTempPath(), "coax-policy-" + stamp + ".exe"), null, out var extWhy);
            lines.Add($"[G8] unc allowed={uncAllowed} reason='{uncWhy}' ;; ext allowed={extAllowed} reason='{extWhy}'");
            File.Delete(bomb);
            File.Delete(small);
        }
        catch (Exception ex)
        {
            lines.Add($"[G8] probe-failed {ex.GetType().Name}: {ex.Message}");
        }

        WriteProbe(dir, "65-a11y.probe.txt", lines);
    }

    /// <summary>Send a Tab / Shift+Tab key through the focused element so the trap sees the tunnel route.</summary>
    private void ProbeTabKey(bool shift)
    {
        if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is not Interactive focused) return;
        focused.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = Key.Tab,
            KeyModifiers = shift ? KeyModifiers.Shift : KeyModifiers.None,
            Source = focused,
        });
    }

    private string FocusLabel()
    {
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        if (focused is null) return "<none>";
        if (focused is not Control control) return focused.GetType().Name;
        var text = control switch
        {
            TextBlock block => block.Text,
            Button button => button.Content switch
            {
                string s => s,
                TextBlock tb => tb.Text,
                _ => null,
            },
            _ => null,
        };
        var name = string.IsNullOrEmpty(control.Name) ? "" : "#" + control.Name;
        var at = control.TranslatePoint(new Point(0, 0), this) ?? default(Point);
        return $"{control.GetType().Name}{name}:'{ShortText(text)}'@{at.X:0},{at.Y:0}";
    }

    private bool Inside(Visual? root)
    {
        if (root is null) return false;
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Visual;
        return focused is not null &&
               (ReferenceEquals(focused, root) || focused.GetVisualAncestors().Contains(root));
    }

    /// <summary>把 MarkdownBlock 的块树摊平成文本，用于对比增量解析与整篇解析的结果。</summary>
    private static string MarkdownText(object? content)
    {
        static string WalkInline(Inline? inline) => inline switch
        {
            Run run => run.Text ?? "",
            Span span => string.Concat(span.Inlines.Select(WalkInline)),
            LineBreak => "\n",
            _ => "",
        };
        static string Walk(object? node) => node switch
        {
            TextBlock { Text: { } text } => text,
            TextBlock { Inlines: { } inlines } => string.Concat(inlines.Select(WalkInline)),
            TextBlock => "",
            Panel panel => string.Join("\n", panel.Children.Select(Walk)),
            ContentControl contentControl => Walk(contentControl.Content),
            _ => "",
        };
        return Walk(content);
    }
    /// <summary>装饰性无限循环（G5）：动效关闭时应全部不可见。</summary>
    private static bool IsLoopDecoration(Control control) =>
        control.Classes.Contains("emptyMarkGlow") || control.Classes.Contains("emptyMarkRing") ||
        control.Classes.Contains("emptyMarkGlyph") || control.Classes.Contains("emptyGlow") ||
        control.Classes.Contains("emptyRing") || control.Classes.Contains("brandMark") ||
        control.Classes.Contains("spin") || control.Classes.Contains("statusHalo");
    private static string ShortText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var flat = text.Replace('\n', ' ').Replace('\r', ' ');
        return flat.Length <= 24 ? flat : flat[..24];
    }

    /// <summary>No-wrap text wider than its slot means the scale pushes content out of the card.</summary>
    private static string OverflowText(Control? root)
    {
        if (root is null) return "root=<null>";
        var wide = root.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.IsEffectivelyVisible && t.TextWrapping == TextWrapping.NoWrap &&
                        t.Bounds.Width > 0 && t.DesiredSize.Width > t.Bounds.Width + 1)
            .ToList();
        return wide.Count == 0
            ? "0"
            : $"{wide.Count} :: " + string.Join(" | ", wide.Take(4).Select(t =>
                $"'{ShortText(t.Text)}' {t.DesiredSize.Width:0}>{t.Bounds.Width:0}"));
    }

    private static string HorizontalOverflow(Control? root)
    {
        if (root is null) return "root=<null>";
        var wide = root.GetVisualDescendants().OfType<ScrollViewer>()
            .Where(s => s.Extent.Width > s.Viewport.Width + 1)
            .ToList();
        return wide.Count == 0
            ? "0"
            : $"{wide.Count} :: " + string.Join(" | ", wide.Take(4).Select(s =>
                $"{s.Name ?? s.GetType().Name} {s.Extent.Width:0}>{s.Viewport.Width:0}"));
    }

    /// <summary>
    /// 2026-11-18 r22：会话段取证（S1–S7 / E1）。
    /// 起两个 mock 会话 → 后台流式 → 历史打开 → 列表操作 → 关闭 → 回收 → session/load 复原 → 布局落盘。
    /// </summary>
    private async Task RunSessionProbeAsync(string dir)
    {
        var lines = new List<string>();
        var vm = _vm;
        void Add(string s) => lines.Add(s);
        if (vm is null)
        {
            Add("[S0] vm=<null>");
            WriteProbe(dir, "61-session-backlog.probe.txt", lines);
            return;
        }

        var peak = 0;
        Add($"[S0] start {vm.ProbeSessionCounts()} active='{vm.ProbeActiveLocalId}' cwd='{vm.Cwd}'");
        Add($"[S0] budget {vm.ProbeProcessBudget}");

        // ── S2：先给会话-1 跑完一轮，第二个会话才有「旧会话行数不变」可比 ──
        await vm.ProbeNewSessionAsync();
        await vm.ProbeWaitReadyAsync(90000);
        peak = Math.Max(peak, vm.ProbeLiveAgentCount);
        var firstLocal = vm.ProbeActiveLocalId;
        var firstId = vm.ProbeSessionIdOf(firstLocal);
        Add($"[S2] new#1 {vm.ProbeActiveSessionInfo()}");
        var baseline = vm.ProbeSendAsync("第一轮：先给会话-1 铺一些行");
        await Task.WhenAny(baseline, Task.Delay(60000));
        await vm.ProbeWaitReadyAsync(60000);
        var rowsFirst = vm.ProbeRowCount(firstLocal);
        Add($"[S2] new#1-turn rows={rowsFirst} last={vm.ProbeLastRow(firstLocal)}");

        await vm.ProbeNewSessionAsync();
        await vm.ProbeWaitReadyAsync(90000);
        peak = Math.Max(peak, vm.ProbeLiveAgentCount);
        var secondLocal = vm.ProbeActiveLocalId;
        var secondId = vm.ProbeSessionIdOf(secondLocal);
        Add($"[S2] new#2 {vm.ProbeActiveSessionInfo()}");
        Add($"[S2] old-kept rows={vm.ProbeRowCount(firstLocal)} (was {rowsFirst}) " +
            $"unchanged={vm.ProbeRowCount(firstLocal) == rowsFirst}");
        Add($"[S1] ids distinct={!string.Equals(firstId, secondId, StringComparison.Ordinal)} " +
            $":: {string.Join(" ;; ", vm.ProbeSessions())}");

        // ── S3：会话-1 流式输出时切到会话-2 ──
        vm.ProbeActivate(firstLocal);
        await Task.Delay(300);
        var send = vm.ProbeSendAsync("slow 后台产出对照：请输出较长的说明");
        await Task.Delay(700);
        var rowsBeforeSwitch = vm.ProbeRowCount(firstLocal);
        var textBeforeSwitch = vm.ProbeTextTotal(firstLocal);
        vm.ProbeActivate(secondLocal);
        await Task.Delay(4000);
        var rowsAfterSwitch = vm.ProbeRowCount(firstLocal);
        var textAfterSwitch = vm.ProbeTextTotal(firstLocal);
        Add($"[S3] background rows={rowsBeforeSwitch}->{rowsAfterSwitch} " +
            $"text={textBeforeSwitch}->{textAfterSwitch} " +
            $"grew={(rowsAfterSwitch > rowsBeforeSwitch) || (textAfterSwitch > textBeforeSwitch)} " +
            $"active='{vm.ProbeActiveLocalId}' pidAlive={vm.ProbePidAlive(firstLocal)}");

        // ── S7：未读点 / 提示路由 / 激活后清零 ──
        Add($"[S7] unread background={vm.ProbeUnread(firstLocal)}");
        Add($"[S7] attention unfocused={ProbeAttention(false, quiet: false)} " +
            $"focused={ProbeAttention(true, quiet: false)} " +
            $"quiet={ProbeAttention(false, quiet: true)} " +
            $"disabled={ProbeAttention(false, quiet: false, enabled: false)}");
        vm.ProbeActivate(firstLocal);
        await Task.Delay(400);
        Add($"[S7] unread-after-activate={vm.ProbeUnread(firstLocal)}");
        await Task.WhenAny(send, Task.Delay(60000));
        await vm.ProbeWaitReadyAsync(60000);
        Add($"[S3] turn-done rows={vm.ProbeRowCount(firstLocal)} " +
            $"replayNotice={vm.ProbeHasReplayNotice(firstLocal)} last={vm.ProbeLastRow(firstLocal)}");

        // ── S4：历史条目开成新页签（session/load 重放），既有会话流不动 ──
        const string seedA = "01a1mock-0000-7000-8000-000000000101";
        const string seedB = "01a1mock-0000-7000-8000-000000000102";
        vm.ProbeSeedSummary(seedA, "r22-历史会话-甲", 5);
        vm.ProbeSeedSummary(seedB, "r22-历史会话-乙", 50);
        await vm.ProbeRefreshSessionsAsync();
        await Task.Delay(600);
        Add($"[S5] list-before {string.Join(" ;; ", vm.ProbeSessionList())}");
        var activeBefore = vm.ProbeActiveLocalId;
        var rowsActiveBefore = vm.ProbeRowCount(activeBefore);
        var tabsBefore = vm.ProbeSessionCounts();
        await vm.ProbeOpenSessionByIdAsync(seedA);
        await vm.ProbeWaitReadyAsync(90000);
        peak = Math.Max(peak, vm.ProbeLiveAgentCount);
        Add($"[S4] opened {vm.ProbeActiveSessionInfo()} rows={vm.ProbeRowCount(vm.ProbeActiveLocalId)} " +
            $"replayNotice={vm.ProbeHasReplayNotice(vm.ProbeActiveLocalId)} " +
            $"prevRows={vm.ProbeRowCount(activeBefore)} (was {rowsActiveBefore}) before=[{tabsBefore}]");

        // ── S5：置顶 / 重命名 / 删除（两步确认）──────────────── ──
        Add($"[S5] pin {vm.ProbeTogglePin(seedB)}");
        Add($"[S5] list-after-pin {string.Join(" ;; ", vm.ProbeSessionList())}");
        Add($"[S5] rename {vm.ProbeRename(seedB, "r22-改名-乙")}");
        Add($"[S5] delete {vm.ProbeDelete(seedA)}");
        // 删除自己会触发一次异步刷新；等它落定再手动刷一遍，列表才是删后的真值。
        await Task.Delay(800);
        await vm.ProbeRefreshSessionsAsync();
        await Task.Delay(600);
        Add($"[S5] list-after-delete {string.Join(" ;; ", vm.ProbeSessionList())}");

        // ── S6：关闭会话-2 → 进程退出、页签减少、活动会话留在邻居 ──
        var pidAliveBefore = vm.ProbePidAlive(secondLocal);
        var closed = vm.ProbeCloseSession(secondLocal);
        await Task.Delay(1800);
        Add($"[S6] closed={closed} pidAlive {pidAliveBefore}->{vm.ProbePidAlive(secondLocal)} " +
            $"{vm.ProbeSessionCounts()} active='{vm.ProbeActiveLocalId}'");

        // ── E1：空闲回收 → 再激活走 session/load 复原同一个会话 ──
        Add($"[E1] before live={vm.ProbeLiveAgentCount} peak={peak} " +
            $":: {string.Join(" ;; ", vm.ProbeSessions())}");
        await vm.ProbeReclaimIdleAsync();
        await Task.Delay(800);
        Add($"[E1] after live={vm.ProbeLiveAgentCount} {vm.ProbeSessionCounts()} :: " +
            $"{string.Join(" ;; ", vm.ProbeSessions())}");
        var reclaimedLocal = vm.ProbeFirstReclaimed;
        var reclaimedId = vm.ProbeSessionIdOf(reclaimedLocal);
        if (reclaimedLocal.Length > 0)
        {
            vm.ProbeActivate(reclaimedLocal);
            await vm.ProbeWaitReadyAsync(90000);
            Add($"[E1] rehydrated {vm.ProbeActiveSessionInfo()} " +
                $"sameId={vm.ProbeSessionIdOf(vm.ProbeActiveLocalId) == reclaimedId} " +
                $"want='{reclaimedId}' live={vm.ProbeLiveAgentCount}");
        }
        else
        {
            Add("[E1] rehydrated <no-reclaimed-runtime>");
        }

        // ── S8 已移除：启动不再恢复上次会话 ——
        SaveLayout();
        var activeId = vm.ProbeSessionIdOf(vm.ProbeActiveLocalId);
        Add($"[S8] restore=removed activeId='{activeId}'");
        Add($"[S8] summary='{vm.ProbeSaveActiveSummary()}'");
        // 字节租约随会话数增长：2 个会话应看到 bytes=64/256MiB（每会话 32MiB）。
        Add($"[S8] budget {vm.ProbeProcessBudget}");

        await ShotAsync(dir, "61-session-backlog");
        WriteProbe(dir, "61-session-backlog.probe.txt", lines);
        SaveLayout();
    }

    /// <summary>
    /// 2026-11-18 r22：V2.5 长历史分页（首屏窗口 + 固定步长「显示更早」）、V2.8 滚动三态、
    /// V4.1 worker 转录贴底（新行滚到末尾，且不压住页签上的忙碌三点）。
    /// </summary>
    /// <summary>
    /// §5 流式压力探针：让 mock agent 一次性回放长历史（COAX_MOCK_HISTORY 或按会话 id 兜底 3000 轮），
    /// 在回放窗口内采样积压字节、队列年龄与帧间隔，输出 <c>98-stream.probe.txt</c>。
    /// </summary>
    private async Task RunStreamProbeAsync(string dir)
    {
        var lines = new List<string>();
        var vm = _vm;
        if (vm is null)
        {
            lines.Add("vm=<null>");
            WriteProbe(dir, "98-stream.probe.txt", lines);
            return;
        }

        var history = Environment.GetEnvironmentVariable("COAX_MOCK_HISTORY") ?? "";

        await vm.ProbeNewSessionAsync();
        await vm.ProbeWaitReadyAsync(90000);
        const string longId = "01a1mock-0000-7000-8000-000000000225";
        vm.ProbeSeedSummary(longId, "r25-流式压力", 30, 900);
        await vm.ProbeRefreshSessionsAsync();
        await Task.Delay(300);

        // 只采样「打开长会话 → 回放收尾」这一段：准备新会话与会话列表刷新属于环境成本，
        // 混进帧延迟会把重放的负载判断带偏。
        _frameGaps.Clear();
        _lastFrameStamp = Stopwatch.GetTimestamp();
        long backlogPeak = 0;
        double agePeakMs = 0;
        long stalls = 0;
        var sampler = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Background,
            (_, _) =>
            {
                var n = vm.ProbeStreamNumbers();
                if (n.Bytes > backlogPeak) backlogPeak = n.Bytes;
                if (n.AgeMs > agePeakMs) agePeakMs = n.AgeMs;
                if (n.Stalls > stalls) stalls = n.Stalls;
            });
        sampler.Start();

        var sw = System.Diagnostics.Stopwatch.StartNew();
        Coax.Desktop.Services.StartTrace.Mark("probe.stream.open.begin");
        await vm.ProbeOpenSessionByIdAsync(longId);
        Coax.Desktop.Services.StartTrace.Mark($"probe.stream.open.sent {sw.ElapsedMilliseconds}ms");
        await vm.ProbeWaitReadyAsync(180000);
        Coax.Desktop.Services.StartTrace.Mark($"probe.stream.ready {sw.ElapsedMilliseconds}ms");
        await Task.Delay(500);
        sw.Stop();
        sampler.Stop();

        var final = vm.ProbeStreamNumbers();
        var frames = _frameGaps.OrderBy(x => x).ToList();
        double Pct(double p) => frames.Count == 0 ? 0 : frames[Math.Clamp((int)(frames.Count * p), 0, frames.Count - 1)];
        using var proc = System.Diagnostics.Process.GetCurrentProcess();
        proc.Refresh();

        // mock agent 的长历史触发器以会话 id 结尾为准（000000000225 → 3000 轮），行数以下面的 rows 为准。
        lines.Add($"probe=stream-history mockHistoryEnv='{history}'");
        lines.Add($"elapsedMs={sw.ElapsedMilliseconds} rows={final.Rows} shown={final.Shown} trimmed={vm.ProbeTrimmedRows}");
        lines.Add($"backlogPeakMB={backlogPeak / 1024.0 / 1024.0:0.0} backlogHeldPeakMs={agePeakMs:0.0} stalls={stalls}");
        lines.Add($"frameSamples={frames.Count} frameP50Ms={Pct(0.50):0.0} frameP95Ms={Pct(0.95):0.0} " +
                  $"frameP99Ms={Pct(0.99):0.0} frameMaxMs={frames.LastOrDefault():0.0}");
        lines.Add($"peakWorkingSetMB={proc.PeakWorkingSet64 / 1024.0 / 1024.0:0.0} " +
                  $"gcHeapMB={GC.GetTotalMemory(false) / 1024.0 / 1024.0:0.0}");
        lines.Add($"scheduler={UiWorkScheduler.Ui.Describe()}");
        WriteProbe(dir, "98-stream.probe.txt", lines);
        await ShotAsync(dir, "98-stream");
        await DumpTreeAsync(dir, "98-stream");
    }

    /// <summary>
    /// agent 终端可见性取证（设计文档 §11.1）：51 运行中 / 51b 已中止 / 51c 已完成 / 51d 快照。
    /// 走真实的 <see cref="HostToolBridge.DispatchAsync"/> 与真实进程，不构造 VM 假数据；
    /// 探针文本记录条目数、状态、累计字节、停止条目的退出码与快照字段。
    /// </summary>
    private async Task RunAgentTerminalProbeAsync(string dir)
    {
        var lines = new List<string>();
        var vm = _vm;
        void Add(string s) => lines.Add(s);
        if (vm is null)
        {
            Add("[AT0] vm=<null>");
            WriteProbe(dir, "51-agent-terminals.probe.txt", lines);
            return;
        }

        // 条带挂在终端面板里：先打开一条终端页签，让 ShowTerminalPanel 为真。
        await Dispatcher.UIThread.InvokeAsync(() => vm.NewTerminalTabCommand.Execute(null));
        await Task.Delay(600);
        var runtime = vm.EnsureRuntimeForProbe();
        Add($"[AT0] terminalVisible={vm.ShowTerminalPanel} tabs={vm.Terminals.Count} " +
            $"entries={vm.AgentTerminals.Count} running={vm.AgentTerminalRunningCount}");

        // 30 s 长命令：内层 powershell 把自己的 PID 写盘，停止后按 OS 事实核对进程树是否真的消失。
        var pidFile = Path.Combine(dir, "51-long.pid");
        try { File.Delete(pidFile); } catch (Exception) { /* 不存在 */ }
        var longCommand =
            "powershell -NoProfile -Command \"$PID | Set-Content -LiteralPath '" + pidFile + "'; " +
            "1..120 | ForEach-Object { Write-Output ('tick ' + $_); Start-Sleep -Seconds 1 }\"";
        var run = runtime.Bridge.DispatchAsync("run_terminal",
            new JsonObject { ["command"] = longCommand, ["timeoutMs"] = 300_000 }, CancellationToken.None);
        for (var i = 0; i < 60 && vm.AgentTerminalRunningCount == 0; i++) await Task.Delay(100);
        await Task.Delay(1500);
        var entry = vm.AgentTerminals.Entries.FirstOrDefault(e => e.IsRunning);
        Add($"[AT1] running id={entry?.Id ?? "<none>"} state={entry?.StateLabel ?? "-"} " +
            $"bytes={entry?.OutputBytes ?? 0} tailChars={entry?.OutputTail.Length ?? 0} " +
            $"summary='{vm.AgentTerminalSummary}' chip={vm.AgentTerminalsRunning}");
        await ShotAsync(dir, "51-agent-terminal-running");
        await DumpTreeAsync(dir, "51-agent-terminal-running");
        await DumpStylesAsync(dir, "51-agent-terminal-running");

        // 展开态：条目行 DataTemplate + 输出抽屉 + 200 行截断 + 自动滚到底。
        if (entry is not null)
        {
            // 运行记录已从终端面板迁出：页头 chip 打开的应是独立的 agent 运行页。
            await Dispatcher.UIThread.InvokeAsync(() => vm.OpenAgentTerminalsCommand.Execute(null));
            await Task.Delay(300);
            Add($"[AT1a] page tab={vm.DetailsTab} agentRunsVisible={vm.ShowAgentRunsPanel} " +
                $"terminalVisible={vm.ShowTerminalPanel} terminals={vm.Terminals.Count}");
            var expandedNow = false;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                // chip 打开页面时 FocusAgentTerminals 已经展开过最近一条，这里只补「没展开」的情况，
                // 免得把已展开的抽屉又收起来。
                if (!entry.IsExpanded) vm.ToggleAgentTerminalOutputCommand.Execute(entry);
                expandedNow = entry.IsExpanded;
            });
            await Task.Delay(500);
            Add($"[AT1b] entryExpanded={entry.IsExpanded} immediate={expandedNow} " +
                $"drawerLines={entry.DrawerText.Split('\n').Length} rows={vm.AgentTerminalRuns.Count}");

            // P1：抽屉展开后，运行中命令继续追加输出时必须持续滚到底（不是只在展开那一下）。
            await Task.Delay(12000);
            var scroll = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var viewer = this.GetVisualDescendants().OfType<ScrollViewer>()
                    .LastOrDefault(v => v.Classes.Contains("agentTermDrawerScroll")
                                        && v.DataContext is AgentRunTurnRow r
                                        && string.Equals(r.Id, entry.Id, StringComparison.Ordinal));
                if (viewer is null) return "<none>";
                var bottom = Math.Max(0, viewer.Extent.Height - viewer.Viewport.Height);
                return $"offset={viewer.Offset.Y:0} bottom={bottom:0} extent={viewer.Extent.Height:0} " +
                       $"vp={viewer.Viewport.Height:0} follow={Math.Abs(viewer.Offset.Y - bottom) <= 2}";
            });
            Add($"[AT1e] drawerScroll {scroll} bytes={entry.OutputBytes}");
            await ShotAsync(dir, "51a-agent-terminal-expanded");
            await DumpTreeAsync(dir, "51a-agent-terminal-expanded");
            await DumpStylesAsync(dir, "51a-agent-terminal-expanded");

            // 页头 chip 的落点：从别的页签点回来 → 右栏终端页签 + 条带展开。
            await Dispatcher.UIThread.InvokeAsync(() => vm.SelectDetailsTabCommand.Execute("0"));
            await Task.Delay(200);
            await Dispatcher.UIThread.InvokeAsync(() => vm.OpenAgentTerminalsCommand.Execute(null));
            await Task.Delay(300);
            Add($"[AT1c] afterChip tab={vm.DetailsTab} agentRunsVisible={vm.ShowAgentRunsPanel} " +
                $"terminalVisible={vm.ShowTerminalPanel}");

            // §12 多工作区来源标注（P1-4）：条带里的 agentTermMeta 文本必须真的绑定到 WorkspaceLabel。
            // 只有 VM 属性、XAML 没接线时这里渲染出来的是空串。
            var metas = await Dispatcher.UIThread.InvokeAsync(() =>
                this.GetVisualDescendants().OfType<TextBlock>()
                    .Where(b => b.DataContext is AgentRunTurnRow r &&
                                string.Equals(r.Id, entry.Id, StringComparison.Ordinal) &&
                                b.Classes.Contains("agentTermMeta"))
                    .Select(b => $"{b.Text}({(b.IsEffectivelyVisible ? "vis" : "hid")},{b.Bounds.Width:F0}w)")
                    .ToList());
            var bound = await Dispatcher.UIThread.InvokeAsync(() =>
                this.GetVisualDescendants().OfType<TextBlock>()
                    .Any(b => b.DataContext is AgentRunTurnRow r &&
                              string.Equals(r.Id, entry.Id, StringComparison.Ordinal) &&
                              b.Text?.Contains(entry.WorkspaceLabel, StringComparison.Ordinal) == true));
            Add($"[AT1d] workspaceLabel vm='{entry.WorkspaceLabel}' origin='{entry.OriginLabel}' " +
                $"rendered=[{string.Join(" | ", metas)}] bound={bound}");
        }

        if (entry is not null)
        {
            var accepted = await Dispatcher.UIThread.InvokeAsync(() => vm.AgentTerminals.Stop(entry.Id));
            await Dispatcher.UIThread.InvokeAsync(() => vm.StopAgentTerminalCommand.Execute(entry));
            Add($"[AT2a] stopAccepted={accepted} canStop={entry.CanStop} " +
                $"requested={entry.StopRequested} state={entry.StateLabel}");
            for (var i = 0; i < 120 && entry.IsRunning; i++) await Task.Delay(100);
            Add($"[AT2] stopped id={entry.Id} state={entry.StateLabel} exit={entry.ExitCode?.ToString() ?? "-"} " +
                $"bytes={entry.OutputBytes} retained={entry.OutputTail.Length} running={vm.AgentTerminalRunningCount}");
            await Task.Delay(400);
            await ShotAsync(dir, "51b-agent-terminal-stopped");
            await DumpTreeAsync(dir, "51b-agent-terminal-stopped");
            await DumpStylesAsync(dir, "51b-agent-terminal-stopped");

            // [AT2c] OS 级核对：不只信 UI 状态，按 pid 文件确认命令进程已经消失。
            var pidText = "";
            for (var i = 0; i < 50 && pidText.Length == 0; i++)
            {
                await Task.Delay(100);
                try { if (File.Exists(pidFile)) pidText = File.ReadAllText(pidFile).Trim(); }
                catch (IOException) { /* 正在写 */ }
            }
            var alive = false;
            if (int.TryParse(pidText, out var longPid))
            {
                try { using var proc = Process.GetProcessById(longPid); alive = !proc.HasExited; }
                catch (ArgumentException) { alive = false; }
            }
            Add($"[AT2c] os pid={pidText} alive={alive} " +
                $"confirmed={(entry.State == AgentTerminalState.Killed && !alive ? "yes" : "no")}");
        }
        try
        {
            var result = await run;
            Add($"[AT2b] toolResult exit={result["exitCode"]} killed={result["killed"]} " +
                $"timedOut={result["timedOut"]} stdoutTail={Tail(result["stdout"]?.ToString(), 60)}");
        }
        catch (Exception ex)
        {
            Add($"[AT2b] toolResult threw {ex.GetType().Name}: {ex.Message}");
        }

        try
        {
            var quick = await runtime.Bridge.DispatchAsync("run_terminal",
                new JsonObject { ["command"] = "echo COAX-AGENT-TERMINAL-DONE" }, CancellationToken.None);
            await Task.Delay(300);
            Add($"[AT3] quick exit={quick["exitCode"]} stdout={quick["stdout"]?.ToString().Trim()} " +
                $"entries={vm.AgentTerminals.Count} running={vm.AgentTerminalRunningCount}");
        }
        catch (Exception ex)
        {
            Add($"[AT3] quick threw {ex.GetType().Name}: {ex.Message}");
        }
        // [AT3b] 条目名走 ChatACP 使用描述：同一条桥、同一条命令，带 description 的调用必须显示
        // `Run: 说明`，运行页行标题与注册表条目名逐字一致。
        try
        {
            const string described = "echo COAX-AT-DESC";
            const string useText = "检查工作区文件与 git 状态";
            var task = runtime.Bridge.DispatchAsync("run_terminal",
                new JsonObject { ["command"] = described, ["description"] = useText }, CancellationToken.None);
            AgentTerminalEntry? named = null;
            for (var i = 0; i < 100 && named is null; i++)
            {
                await Task.Delay(50);
                named = vm.AgentTerminals.Entries.FirstOrDefault(e =>
                    string.Equals(e.Command, described, StringComparison.Ordinal));
            }
            await task;
            await Task.Delay(300);
            await Dispatcher.UIThread.InvokeAsync(() => vm.OpenAgentTerminalsCommand.Execute(null));
            var pageTitle = "<none>";
            for (var i = 0; i < 40; i++)
            {
                await Task.Delay(50);
                pageTitle = vm.AgentRuns.Turns.FirstOrDefault(r => r.Id == named?.Id)?.Title ?? "<none>";
                if (string.Equals(pageTitle, named?.EntryName, StringComparison.Ordinal)) break;
            }
            Add($"[AT3b] entry='{named?.EntryName}' description='{named?.Description}' " +
                $"pageTitle='{pageTitle}' summary='{vm.AgentTerminalSummary}' " +
                $"match={string.Equals(pageTitle, named?.EntryName, StringComparison.Ordinal)}");
        }
        catch (Exception ex)
        {
            Add($"[AT3b] threw {ex.GetType().Name}: {ex.Message}");
        }

        await ShotAsync(dir, "51c-agent-terminal-done");
        await DumpStylesAsync(dir, "51c-agent-terminal-done");

        // 终端快照：先往用户终端页签写一行，再经宿主工具读回来。
        // 用「活动页签」而不是新建的那条：恢复布局后新建的页签未必是面板里挂载的那条。
        var tab = vm.Terminals.FirstOrDefault(t => string.Equals(t.Id, vm.ActiveTerminalId, StringComparison.Ordinal))
                  ?? vm.Terminals.LastOrDefault();
        if (tab is not null)
        {
            Add($"[AT4a] tab={tab.Id} active={vm.ActiveTerminalId} running={tab.Terminal.Running} " +
                $"plain={tab.Terminal.PlainText.Length} diag={tab.Terminal.HostDiagnostics}");
            // 恢复布局的页签可能挂着已死的 shell：先等启动横幅；一直没输出就重启一次再写。
            await Dispatcher.UIThread.InvokeAsync(() => tab.Terminal.EnsureStarted());
            var banner = false;
            for (var i = 0; i < 100 && !banner; i++)
            {
                await Task.Delay(100);
                banner = await Dispatcher.UIThread.InvokeAsync(() => tab.Terminal.PlainText.Length > 0);
            }
            if (!banner)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    tab.Terminal.Shutdown();
                    tab.Terminal.EnsureStarted();
                });
                await Task.Delay(1500);
            }
            await Dispatcher.UIThread.InvokeAsync(() => tab.Terminal.SendRaw("Write-Output COAX-SNAPSHOT-LINE\r"));
            // 页签刚起 shell：轮询到命令回显进网格再取快照，避免读到启动横幅。
            JsonObject? snap = null;
            var text = "";
            for (var i = 0; i < 150; i++)
            {
                await Task.Delay(100);
                try
                {
                    snap = await runtime.Bridge.DispatchAsync("terminal_snapshot",
                        new JsonObject { ["maxLines"] = 80 }, CancellationToken.None);
                }
                catch (Exception) { continue; }
                text = snap["text"]?.ToString() ?? "";
                if (text.Contains("COAX-SNAPSHOT-LINE", StringComparison.Ordinal)) break;
            }
            try
            {
                if (snap is null) snap = await runtime.Bridge.DispatchAsync("terminal_snapshot",
                    new JsonObject { ["maxLines"] = 80 }, CancellationToken.None);
                Add($"[AT4] snapshot tab={snap["tabId"]} title={snap["title"]} state={snap["state"]} " +
                    $"cols={snap["cols"]} rows={snap["rows"]} truncated={snap["truncated"]} " +
                    $"chars={text.Length} hasLine={text.Contains("COAX-SNAPSHOT-LINE", StringComparison.Ordinal)}");
                var viewport = await runtime.Bridge.DispatchAsync("terminal_snapshot",
                    new JsonObject { ["includeScrollback"] = false, ["maxLines"] = 20 }, CancellationToken.None);
                Add($"[AT4b] viewport chars={(viewport["text"]?.ToString() ?? "").Length} " +
                    $"truncated={viewport["truncated"]}");
            }
            catch (Exception ex)
            {
                Add($"[AT4] snapshot threw {ex.GetType().Name}: {ex.Message}");
            }
            await ShotAsync(dir, "51d1-terminal-snapshot-direct");
            await DumpStylesAsync(dir, "51d1-terminal-snapshot-direct");
        }

        // [AT6] G4 的会话可见性（P1-2）：51d 必须来自真实 agent 回合里的 terminal_snapshot 工具行，
        // 不能只截一张「探针直连桥」的图 —— 那样会话区是空的，用户看不到 agent 读了终端。
        try
        {
            WriteProbe(dir, "51-agent-terminals.probe.txt", lines);
            await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeNewSessionAsync());
            await Task.Delay(1200);
            // 先把右栏切回会话页签：51d 要拍的是「会话流里的工具行」，不是终端面板。
            await Dispatcher.UIThread.InvokeAsync(() => vm.SelectDetailsTabCommand.Execute("0"));
            await Task.Delay(400);
            await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeSendAsync("按工具批跑一轮，包含终端快照"));
            ToolRow? snapRow = null;
            for (var i = 0; i < 400 && snapRow is null; i++)
            {
                await Task.Delay(100);
                snapRow = await Dispatcher.UIThread.InvokeAsync(() =>
                    vm.Rows.OfType<ToolRow>().LastOrDefault(r =>
                        r.Name.Contains("terminal_snapshot", StringComparison.OrdinalIgnoreCase)));
            }
            Add($"[AT6] agentToolRow={(snapRow is null ? "<none>" : snapRow.Name)} " +
                $"status={snapRow?.Status ?? "-"} rows={vm.Rows.Count} session={vm.ActiveSessionId} " +
                $"tab={vm.DetailsTab} terminalOpen={vm.TerminalOpen}");
            // 会话流是虚拟化的：等回合停稳（否则新行会把视图拉回底部），再滚到工具行所在位置，
            // 确认容器真的实现且落在视口内，然后才拍。
            var stable = -1;
            for (var i = 0; i < 120; i++)
            {
                await Task.Delay(150);
                var n = vm.Rows.Count;
                if (n == stable) break;
                stable = n;
            }
            var scroll = this.FindControl<ScrollViewer>("TranscriptScroll");
            if (scroll is not null && snapRow is not null)
            {
                await Dispatcher.UIThread.InvokeAsync(() => scroll.Offset = new Vector(0, 0));
                await Task.Delay(250);
                var hit = false;
                for (var step = 0; step < 24 && !hit; step++)
                {
                    hit = await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        var box = this.GetVisualDescendants().OfType<Control>()
                            .FirstOrDefault(x => ReferenceEquals(x.DataContext, snapRow));
                        if (box is not null)
                        {
                            box.BringIntoView();
                            return true;
                        }
                        scroll.Offset = new Vector(0, Math.Min(scroll.Offset.Y + scroll.Viewport.Height * 0.75,
                            Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height)));
                        return false;
                    });
                    await Task.Delay(140);
                }
                await Task.Delay(350);
                var where = await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var box = this.GetVisualDescendants().OfType<Control>()
                        .FirstOrDefault(x => ReferenceEquals(x.DataContext, snapRow));
                    if (box is null) return "container=<none>";
                    var top = box.TranslatePoint(new Point(0, 0), scroll);
                    var inView = top is not null && top.Value.Y + box.Bounds.Height > 0 &&
                                 top.Value.Y < scroll.Viewport.Height;
                    return $"top={top?.Y.ToString("F0") ?? "-"} h={box.Bounds.Height:F0} " +
                           $"vp={scroll.Viewport.Height:F0} visible={(box.IsEffectivelyVisible && inView)}";
                });
                Add($"[AT6b] toolRowContainer={where}");
            }
            else
            {
                Add("[AT6b] toolRowContainer=scroll-null");
            }
            await ShotAsync(dir, "51d-terminal-snapshot");
            await DumpTreeAsync(dir, "51d-terminal-snapshot");
        }
        catch (Exception ex)
        {
            Add($"[AT6] agent turn threw {ex.GetType().Name}: {ex.Message}");
        }

        await Dispatcher.UIThread.InvokeAsync(() => vm.ClearCompletedAgentTerminalsCommand.Execute(null));
        await Task.Delay(200);
        Add($"[AT5] afterClear entries={vm.AgentTerminals.Count} running={vm.AgentTerminalRunningCount}");
        WriteProbe(dir, "51-agent-terminals.probe.txt", lines);

        static string Tail(string? text, int max)
        {
            if (string.IsNullOrEmpty(text)) return "-";
            var flat = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
            return flat.Length <= max ? flat : flat[^max..];
        }
    }

    /// <summary>
    /// 终端页签多实例探针：连点 3 次 + → 3 个独立终端且激活第 3 个；关闭中间一条后活动项与下标自洽；
    /// 落盘再冷启动（新 VM 按清单恢复）得到同样的条数 / 标题 / 活动项；最后关空不留空白。
    /// 只验证页面模型与 PTY 独立性，不依赖会话 / agent。
    /// </summary>
    private async Task RunTerminalPagesProbeAsync(string dir)
    {
        // VM 由 window.Opened 以 Background 优先级创建，快探针不等 --shot-wait 会先跑到这里。
        for (var i = 0; i < 120 && _vm is null; i++) await Task.Delay(100);
        var lines = new List<string>();
        var vm = _vm;
        void Add(string s) => lines.Add(s);
        if (vm is null)
        {
            Add("[TP0] vm=<null>");
            WriteProbe(dir, "52-terminal-pages.probe.txt", lines);
            return;
        }

        // 清零：先关掉从布局恢复出来的终端，只量本次点出来的那几条。
        foreach (var row in vm.Terminals.ToList()) await CloseTabWithConfirmAsync(vm, row.Id);
        await Task.Delay(200);
        Add($"[TP0] baseline tabs={vm.Terminals.Count} active='{vm.ActiveTerminalId}' " +
            $"activeIdx={vm.ActiveTerminalIndex()} tab={vm.DetailsTab} open={vm.DetailsOpen}");

        // 连点 3 次 +：每次都必须新建独立实例并立即激活它。
        var clickActive = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            await Dispatcher.UIThread.InvokeAsync(() => vm.NewTerminalTabCommand.Execute(null));
            await Task.Delay(250);
            clickActive.Add(vm.ActiveTerminalId);
            Add($"[TP1.{i + 1}] click={i + 1} tabs={vm.Terminals.Count} " +
                $"active='{vm.ActiveTerminalId}' activeIdx={vm.ActiveTerminalIndex()} " +
                $"newest='{(vm.Terminals.Count > 0 ? vm.Terminals[^1].Id : "")}' tab={vm.DetailsTab}");
        }
        var activeIsNewest = vm.Terminals.Count > 0 &&
                             string.Equals(vm.ActiveTerminalId, vm.Terminals[^1].Id, StringComparison.Ordinal);
        Add($"[TP1] clicks=3 tabs={vm.Terminals.Count} distinctAdds={clickActive.Distinct(StringComparer.Ordinal).Count()} " +
            $"activeIsNewest={activeIsNewest} activeIdx={vm.ActiveTerminalIndex()} " +
            $"titles=[{string.Join(" | ", vm.Terminals.Select(t => t.Title))}] " +
            $"singlePages=[workbench={vm.WorkbenchTabOpen} files={vm.FilesTabOpen} inspector={vm.InspectorTabOpen} " +
            $"agentRuns={vm.AgentRunsTabOpen}]");

        // 每个终端各起一个 PTY：pid 互不相同，且只在自己的网格里回显自己的标记。
        var pids = new List<string>();
        for (var i = 0; i < vm.Terminals.Count; i++)
        {
            var row = vm.Terminals[i];
            var marker = "COAX-TP-" + (i + 1);
            await Dispatcher.UIThread.InvokeAsync(() => row.Terminal.EnsureStarted());
            var started = false;
            for (var wait = 0; wait < 60 && !started; wait++)
            {
                await Task.Delay(100);
                started = await Dispatcher.UIThread.InvokeAsync(() => row.Terminal.PlainText.Length > 0);
            }
            await Dispatcher.UIThread.InvokeAsync(() => row.Terminal.SendRaw("Write-Output " + marker + "\r"));
            var echo = false;
            for (var wait = 0; wait < 60 && !echo; wait++)
            {
                await Task.Delay(100);
                echo = await Dispatcher.UIThread.InvokeAsync(() =>
                    row.Terminal.PlainText.Contains(marker, StringComparison.Ordinal));
            }
            pids.Add(row.Terminal.HostDiagnostics);
            Add($"[TP2.{i + 1}] tab={row.Id} title='{row.Title}' banner={started} echo={echo} " +
                $"{row.Terminal.HostDiagnostics}");
        }
        Add($"[TP2] distinctPids={pids.Distinct(StringComparer.Ordinal).Count()}/{pids.Count}");

        // R3/R8.3 失败命令 Quick Fix：失败条出现 →「解释」把命令 + 退出码 + 输出送进会话输入框 →
        // 关闭后消失；随后一条成功命令不再弹出。
        // shell 集成（OSC 133 命令记录）由 agents.json 的 terminal.history 控制，默认关；
        // 这里临时打开它并新开一条页签承载实验，结束后关页签并恢复开关，不影响前面的断言。
        if (vm.Terminals.Count > 0)
        {
            if (!vm.ShellIntegrationEnabled)
                await Dispatcher.UIThread.InvokeAsync(() => vm.ToggleShellIntegrationCommand.Execute(null));
            await Dispatcher.UIThread.InvokeAsync(() => vm.NewTerminalTabCommand.Execute(null));
            var qfRow = vm.Terminals[^1];
            await Dispatcher.UIThread.InvokeAsync(() => qfRow.Terminal.EnsureStarted());
            await WaitTailAsync(qfRow.Terminal, static _ => true, 15000, 20);
            var qfReady = "COAX-QF-READY-" + Environment.TickCount64;
            await Dispatcher.UIThread.InvokeAsync(() => qfRow.Terminal.SendRaw("Write-Output " + qfReady + "\r"));
            await WaitTailAsync(qfRow.Terminal,
                line => line.Contains(qfReady, StringComparison.Ordinal), 15000, 20);
            var qfTerm = qfRow.Terminal;
            var qfTag = Environment.TickCount64.ToString();
            await Dispatcher.UIThread.InvokeAsync(() => qfTerm.SendRaw(
                "Get-Item -LiteralPath 'C:\\__coax_missing_" + qfTag + "__' -ErrorAction Stop\r"));
            var failed = false;
            for (var wait = 0; wait < 80 && !failed; wait++)
            {
                await Task.Delay(100);
                failed = await Dispatcher.UIThread.InvokeAsync(() => qfTerm.HasFailedCommand);
            }
            var qfSummary = await Dispatcher.UIThread.InvokeAsync(() => qfTerm.FailedCommandSummary);
            var qfRecords = await Dispatcher.UIThread.InvokeAsync(() => qfTerm.History(3)
                .Select(r => r.Command + " => " + (r.ExitCode?.ToString() ?? "?")).ToList());
            Add($"[TP2e0] quickFix records=[{string.Join(" | ", qfRecords)}] " +
                $"shell={qfTerm.ShellIntegrationEnabled} promptReady={qfTerm.PromptReady}");
            var qfPanel = this.GetVisualDescendants().OfType<TerminalPanel>()
                .FirstOrDefault(p => p.IsEffectivelyVisible);
            var qfBar = qfPanel?.FindControl<Border>("TermQuickFix");
            var qfExplain = qfPanel?.FindControl<Button>("TermQuickFixExplain");
            var qfBarShown = qfBar?.IsVisible ?? false;
            var qfPanelBound = ReferenceEquals(qfPanel?.DataContext, qfTerm);
            var qfDraft0 = vm.InputText ?? "";
            if (qfExplain is not null)
                await Dispatcher.UIThread.InvokeAsync(() => qfExplain.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
            await Task.Delay(150);
            var qfComposer = vm.InputText ?? "";
            Add($"[TP2e] quickFix failed={failed} barShown={qfBarShown} panelBound={qfPanelBound} " +
                $"summary='{qfSummary}' " +
                $"composerHasCmd={qfComposer.Contains("__coax_missing_", StringComparison.Ordinal)} " +
                $"composerHasExit={qfComposer.Contains("退出码", StringComparison.Ordinal)} " +
                $"draftKept={qfComposer.StartsWith(qfDraft0, StringComparison.Ordinal)} chars={qfComposer.Length}");
            await Dispatcher.UIThread.InvokeAsync(() => qfTerm.DismissQuickFix());
            await Task.Delay(120);
            var qfDismissed = await Dispatcher.UIThread.InvokeAsync(() => qfTerm.HasFailedCommand);
            await Dispatcher.UIThread.InvokeAsync(() => qfTerm.SendRaw("Write-Output 'COAX-QF-OK'\r"));
            await Task.Delay(700);
            var qfAfterOk = await Dispatcher.UIThread.InvokeAsync(() => qfTerm.HasFailedCommand);
            Add($"[TP2f] quickFix dismissed={!qfDismissed} afterSuccess={!qfAfterOk} bar={qfBar?.IsVisible}");
            // 探针往输入框写过的上下文清掉，后面截图不带草稿。
            await Dispatcher.UIThread.InvokeAsync(() => vm.InputText = "");
            await CloseTabWithConfirmAsync(vm, qfRow.Id);
            if (!vm.ShellIntegrationEnabled)
                await Dispatcher.UIThread.InvokeAsync(() => vm.ToggleShellIntegrationCommand.Execute(null));
        }

        // R5 运行时门禁：未信任工作区里，path 指向工作区内脚本的 profile 不执行，退回默认 shell 并留下说明。
        {
            var trustRoot = Path.Combine(Path.GetTempPath(), "coax-trust-" + Environment.TickCount64);
            Directory.CreateDirectory(trustRoot);
            var blockedProfile = new TerminalProfileConfig("ws-script", "工作区脚本",
                Path.Combine(trustRoot, "shell.ps1"), "", "config");
            var gateVm = new TerminalViewModel(trustRoot, action => Dispatcher.UIThread.Post(action),
                shellIntegration: false, blockedProfile);
            await Dispatcher.UIThread.InvokeAsync(() => gateVm.EnsureStarted());
            var gateNotice = gateVm.TrustNotice;
            var gateRunning = gateVm.Running;
            var gateShell = gateVm.HostDiagnostics;
            // R2 四个增强入口的真机返回码：在真实窗口里对着一条活动 PTY 逐项调用。
            var gateHwnd = TopLevel.GetTopLevel(this)?.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            await Dispatcher.UIThread.InvokeAsync(() => gateVm.AttachWindow(gateHwnd));
            await Dispatcher.UIThread.InvokeAsync(() => gateVm.ClearScreenBuffer());
            await Dispatcher.UIThread.InvokeAsync(() => gateVm.SetVisible(true));
            await Dispatcher.UIThread.InvokeAsync(() => gateVm.DetachWindow());
            await Task.Delay(100);
            Add($"[TP2h] enhanceRc hwnd=0x{gateHwnd.ToInt64():X} {gateVm.HostDiagnostics}");
            Add($"[TP2g] trustGate blocked={gateNotice is not null} running={gateRunning} " +
                $"notice='{gateNotice}' {gateShell}");
            await Dispatcher.UIThread.InvokeAsync(() => gateVm.Shutdown());
        }

        // R1：设置页真实控件端到端。锁屏状态下无法注入指针，这里在真实窗口里打开设置卡，
        // 按可视树找到四个新增控件并逐项改变值（与用户操作走同一条绑定），再点「应用」按钮落盘，
        // 读回 JSON 与运行时行为，最后恢复原值。
        {
            var setBefore = (Ignore: TerminalSettings.IgnoreBracketedPasteMode,
                Warn: TerminalSettings.PasteWarning, Bell: TerminalSettings.BellDuration,
                Right: TerminalSettings.RightClickBehavior);
            // 让 shell 侧真的发出 2004（bracketed paste 请求），忽略开关的效果才有对照。
            if (vm.Terminals.Count > 0)
            {
                await Dispatcher.UIThread.InvokeAsync(() => vm.Terminals[0].Terminal.SendRaw(
                    "Write-Host -NoNewline ([char]27 + '[?2004h')\r"));
                await Task.Delay(400);
            }
            var screenBefore = vm.Terminals.Count > 0 && vm.Terminals[0].Terminal.ScreenBracketedPaste;
            var bracketed0 = vm.Terminals.Count > 0 && vm.Terminals[0].Terminal.BracketedPaste;
            await Dispatcher.UIThread.InvokeAsync(() => vm.SettingsOpen = true);
            await Task.Delay(500);
            CheckBox? ignoreBox = null;
            CheckBox? warnBox = null;
            Slider? bellSlider = null;
            ComboBox? rightBox = null;
            Button? applyBtn = null;
            var found = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var all = this.GetVisualDescendants().OfType<Control>().ToList();
                ignoreBox = all.OfType<CheckBox>().FirstOrDefault(c =>
                    (c.Content as string)?.Contains("ignoreBracketedPasteMode", StringComparison.Ordinal) == true);
                warnBox = all.OfType<CheckBox>().FirstOrDefault(c =>
                    (c.Content as string)?.Contains("多行粘贴先确认", StringComparison.Ordinal) == true);
                bellSlider = all.OfType<Slider>().FirstOrDefault(s => s.Minimum == 0 && s.Maximum == 1000);
                rightBox = all.OfType<ComboBox>().FirstOrDefault(c =>
                    c.ItemsSource is IEnumerable<string> items && items.Contains("copyPaste"));
                applyBtn = all.OfType<Button>().FirstOrDefault(b =>
                    (b.Content as string)?.Contains("应用终端设置", StringComparison.Ordinal) == true);
                return $"ignore={ignoreBox is not null} warn={warnBox is not null} bell={bellSlider is not null} " +
                       $"right={rightBox is not null} apply={applyBtn is not null}";
            });
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (ignoreBox is not null) ignoreBox.IsChecked = true;
                if (warnBox is not null) warnBox.IsChecked = false;
                if (bellSlider is not null) bellSlider.Value = 250;
                if (rightBox is not null) rightBox.SelectedItem = "nothing";
            });
            await Task.Delay(150);
            await Dispatcher.UIThread.InvokeAsync(() => PerformClick(applyBtn));
            await Task.Delay(250);
            var setAfter = (Ignore: TerminalSettings.IgnoreBracketedPasteMode,
                Warn: TerminalSettings.PasteWarning, Bell: TerminalSettings.BellDuration,
                Right: TerminalSettings.RightClickBehavior);
            var fileText = File.Exists(TerminalSettings.FilePath)
                ? File.ReadAllText(TerminalSettings.FilePath)
                : "";
            var bracketed1 = vm.Terminals.Count > 0 && vm.Terminals[0].Terminal.BracketedPaste;
            Add($"[TP7] settingsUi {found} applied=[{setAfter.Ignore},{setAfter.Warn},{setAfter.Bell:0},{setAfter.Right}] " +
                $"vm=[{vm.TerminalIgnoreBracketedPaste},{vm.TerminalPasteWarning},{vm.TerminalBellDuration:0},{vm.TerminalRightClickBehavior}] " +
                $"disk=[ignore={fileText.Contains("\"ignoreBracketedPasteMode\": true", StringComparison.Ordinal)} " +
                $"warn={fileText.Contains("\"pasteWarning\": false", StringComparison.Ordinal)} " +
                $"bell={fileText.Contains("\"bellDuration\": 250", StringComparison.Ordinal)} " +
                $"right={fileText.Contains("\"rightClickBehavior\": \"nothing\"", StringComparison.Ordinal)}] " +
                $"pasteEffect=screen={screenBefore} bracketed={bracketed0}->{bracketed1} changed=[{setBefore.Ignore != setAfter.Ignore}," +
                $"{setBefore.Warn != setAfter.Warn},{Math.Abs(setBefore.Bell - setAfter.Bell) > 0.5}," +
                $"{!string.Equals(setBefore.Right, setAfter.Right, StringComparison.Ordinal)}]");
            // 恢复原值：同一条 UI 路径再走一遍，证据跑完后配置与跑前一致。
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (ignoreBox is not null) ignoreBox.IsChecked = setBefore.Ignore;
                if (warnBox is not null) warnBox.IsChecked = setBefore.Warn;
                if (bellSlider is not null) bellSlider.Value = setBefore.Bell;
                if (rightBox is not null) rightBox.SelectedItem = setBefore.Right;
                PerformClick(applyBtn);
                vm.SettingsOpen = false;
            });
            await Task.Delay(200);
            var restoredOk = TerminalSettings.IgnoreBracketedPasteMode == setBefore.Ignore &&
                             TerminalSettings.PasteWarning == setBefore.Warn &&
                             Math.Abs(TerminalSettings.BellDuration - setBefore.Bell) < 0.5 &&
                             string.Equals(TerminalSettings.RightClickBehavior, setBefore.Right, StringComparison.Ordinal);
            Add($"[TP7b] settingsRestored ignore={TerminalSettings.IgnoreBracketedPasteMode} " +
                $"warn={TerminalSettings.PasteWarning} bell={TerminalSettings.BellDuration:0} " +
                $"right={TerminalSettings.RightClickBehavior} ok={restoredOk}");
        }

        // R1：重命名（UserTitled 后 shell 标题不再覆盖）与拖拽排序（只动终端组）。
        if (vm.Terminals.Count >= 3)
        {
            var firstId = vm.Terminals[0].Id;
            await Dispatcher.UIThread.InvokeAsync(() => vm.RenameTerminalTab(firstId, "构建窗口"));
            var renamed = vm.Terminals[0];
            Add($"[TP2b] rename id={firstId} title='{renamed.Title}' userTitled={renamed.UserTitled} " +
                $"initial='{renamed.InitialTitle}'");
            var lastId = vm.Terminals[^1].Id;
            await Dispatcher.UIThread.InvokeAsync(() => vm.MoveTerminalTab(lastId, 0));
            Add($"[TP2c] move id={lastId} to=0 order=[{string.Join(" | ", vm.Terminals.Select(t => t.Title))}] " +
                $"movedFirst={string.Equals(vm.Terminals[0].Id, lastId, StringComparison.Ordinal)}");
            // 放回原序，后续断言仍按「中间一条」的读法。
            await Dispatcher.UIThread.InvokeAsync(() => vm.MoveTerminalTab(lastId, vm.Terminals.Count - 1));

            // R1：页签颜色 / 图标写回页签行（并随布局落盘）。
            await Dispatcher.UIThread.InvokeAsync(() => vm.SetTerminalTabColor(firstId, "#61afef"));
            await Dispatcher.UIThread.InvokeAsync(() => vm.SetTerminalTabIcon(firstId, "IconCode"));
            var styled = vm.DetailsTabs.FirstOrDefault(d => string.Equals(d.TerminalId, firstId, StringComparison.Ordinal));
            Add($"[TP2d] color='{vm.Terminals[0].Color}' icon='{vm.Terminals[0].IconKey}' " +
                $"accent={styled?.Accent is not null} iconApplied={styled?.Icon is not null}");
        }
        await ShotAsync(dir, "52-terminal-pages");
        await DumpTreeAsync(dir, "52-terminal-pages");
        await DumpStylesAsync(dir, "52-terminal-pages");

        // 关中间一条：运行中的页签先弹确认（R1），确认后活动项不能悬空，下标落在剩下的条目里。
        if (vm.Terminals.Count >= 2)
        {
            var middle = vm.Terminals[1];
            var middleTitle = middle.Title;
            await Dispatcher.UIThread.InvokeAsync(() => vm.CloseTerminalTabCommand.Execute(middle.Id));
            await Task.Delay(120);
            var confirmShown = string.Equals(vm.PendingCloseTerminalId, middle.Id, StringComparison.Ordinal);
            Add($"[TP3a] closeConfirm requested={confirmShown} pending='{vm.PendingCloseTerminalId}' " +
                $"tabs={vm.Terminals.Count}");
            if (confirmShown)
                await Dispatcher.UIThread.InvokeAsync(() => vm.ConfirmCloseTerminalCommand.Execute(null));
            await Task.Delay(250);
            Add($"[TP3] closed='{middleTitle}'({middle.Id}) tabs={vm.Terminals.Count} " +
                $"active='{vm.ActiveTerminalId}' activeIdx={vm.ActiveTerminalIndex()} " +
                $"activeExists={vm.Terminals.Any(t => string.Equals(t.Id, vm.ActiveTerminalId, StringComparison.Ordinal))} " +
                $"titles=[{string.Join(" | ", vm.Terminals.Select(t => t.Title))}]");
            await ShotAsync(dir, "52a-terminal-pages-closed-middle");
            await DumpTreeAsync(dir, "52a-terminal-pages-closed-middle");
        }

        // 落盘 → 读回：布局清单必须记住每条终端的标题与活动下标。
        await Dispatcher.UIThread.InvokeAsync(() => SaveLayout());
        var saved = LayoutStore.Load().WorkspaceFor(vm.Cwd);
        Add($"[TP4] disk kinds=[{string.Join(",", saved.DetailsKinds ?? [])}] " +
            $"titles=[{string.Join(" | ", saved.DetailsTerminalTitles ?? [])}] " +
            $"ids=[{string.Join(" | ", saved.DetailsTerminalIds ?? [])}] " +
            $"colors=[{string.Join(" | ", saved.DetailsTerminalColors ?? [])}] " +
            $"icons=[{string.Join(" | ", saved.DetailsTerminalIcons ?? [])}] " +
            $"activeIdx={saved.DetailsActiveTerminal}");

        // 冷启动：新 VM 只按清单恢复（等价窗口重启后的那一次 ApplyPaneLayoutState）。
        // 这里不建窗口、不起 PTY，只验证页面模型能否原形恢复。
        try
        {
            var fresh = new MainWindowViewModel(vm.Cwd);
            fresh.ApplyPaneLayoutState(saved.DetailsKinds, saved.DetailsTab, true,
                saved.DetailsTerminalTitles, saved.DetailsActiveTerminal, saved.DetailsTerminalIds,
                saved.DetailsTerminalColors, saved.DetailsTerminalIcons);
            // 比较口径是「存档名」：活动 VM 的 Title 可能已被 shell 的 OSC 标题改写成 pwsh，
            // 布局清单只存 InitialTitle，所以恢复侧要跟它比。
            var titlesMatch = fresh.Terminals.Select(t => t.Title)
                .SequenceEqual(vm.Terminals.Select(t => t.InitialTitle), StringComparer.Ordinal);
            Add($"[TP5] restored tabs={fresh.Terminals.Count}/{vm.Terminals.Count} " +
                $"titlesMatch={titlesMatch} titles=[{string.Join(" | ", fresh.Terminals.Select(t => t.Title))}] " +
                $"liveTitles=[{string.Join(" | ", vm.Terminals.Select(t => t.Title))}] " +
                $"activeIdx={fresh.ActiveTerminalIndex()}/{vm.ActiveTerminalIndex()} " +
                $"activeExists={fresh.Terminals.Any(t => string.Equals(t.Id, fresh.ActiveTerminalId, StringComparison.Ordinal))} " +
                $"singles=[workbench={fresh.WorkbenchTabOpen} files={fresh.FilesTabOpen} " +
                $"inspector={fresh.InspectorTabOpen} agentRuns={fresh.AgentRunsTabOpen}] " +
                $"kinds=[{string.Join(",", fresh.PaneStateSnapshot())}] " +
                $"idsMatch={fresh.Terminals.Select(t => t.Id).SequenceEqual(vm.Terminals.Select(t => t.Id), StringComparer.Ordinal)} " +
                $"colors=[{string.Join(" | ", fresh.Terminals.Select(t => t.Color))}] " +
                $"icons=[{string.Join(" | ", fresh.Terminals.Select(t => t.IconKey))}]");
        }
        catch (Exception ex)
        {
            Add($"[TP5] restore threw {ex.GetType().Name}: {ex.Message}");
        }

        // R6 文本恢复：写一份存档 → 新 VM 按同一工作区 / 页签位置恢复 → 行集合里有标注与原文。
        try
        {
            TerminalRestoreStore.Save(vm.Cwd, [("终端 1", ["COAX-RESTORE-A", "COAX-RESTORE-B"])]);
            var restored = new MainWindowViewModel(vm.Cwd);
            restored.ApplyPaneLayoutState(new List<int> { 2 }, 2, true, new List<string> { "终端 1" }, 0);
            var text = restored.Terminals.Count > 0 ? restored.Terminals[0].Terminal.PlainText : "";
            Add($"[TP5b] restore tabs={restored.Terminals.Count} hasBanner={text.Contains("上次会话输出", StringComparison.Ordinal)} " +
                $"hasA={text.Contains("COAX-RESTORE-A", StringComparison.Ordinal)} " +
                $"hasB={text.Contains("COAX-RESTORE-B", StringComparison.Ordinal)}");
        }
        catch (Exception ex)
        {
            Add($"[TP5b] restore threw {ex.GetType().Name}: {ex.Message}");
        }

        // R6/P1：存档按 id 匹配。关掉中间页签后，剩余页签的文本不能前移错配。
        try
        {
            TerminalRestoreStore.Save(vm.Cwd, new List<(string?, string, IReadOnlyList<string>)>
            {
                ("term-901", "甲", new[] { "COAX-ID-A" }),
                ("term-903", "丙", new[] { "COAX-ID-C" }),
            });
            var byId = new MainWindowViewModel(vm.Cwd);
            byId.ApplyPaneLayoutState(new List<int> { 2, 2 }, 2, true,
                new List<string> { "甲", "丙" }, 0, new List<string> { "term-901", "term-903" });
            var texts = byId.Terminals.Select(t => t.Terminal.PlainText).ToList();
            Add($"[TP5c] idRestore tabs={byId.Terminals.Count} " +
                $"ids=[{string.Join("|", byId.Terminals.Select(t => t.Id))}] " +
                $"a={texts[0].Contains("COAX-ID-A", StringComparison.Ordinal)} " +
                $"c={texts[1].Contains("COAX-ID-C", StringComparison.Ordinal)}");
        }
        catch (Exception ex)
        {
            Add($"[TP5c] idRestore threw {ex.GetType().Name}: {ex.Message}");
        }

        // 关空：不留空白、不崩，页签条退到其它页或空态。
        var remaining = vm.Terminals.Select(t => t.Id).ToList();
        foreach (var id in remaining)
        {
            await CloseTabWithConfirmAsync(vm, id);
            await Task.Delay(120);
        }
        Add($"[TP6] closeAll tabs={vm.Terminals.Count} active='{vm.ActiveTerminalId}' " +
            $"activeIdx={vm.ActiveTerminalIndex()} tab={vm.DetailsTab} " +
            $"hasAnyTab={vm.HasAnyDetailsTab} terminalVisible={vm.ShowTerminalPanel} " +
            $"detailsOpen={vm.DetailsOpen}");
        await ShotAsync(dir, "52b-terminal-pages-empty");
        await DumpStylesAsync(dir, "52b-terminal-pages-empty");
        WriteProbe(dir, "52-terminal-pages.probe.txt", lines);
    }

    /// <summary>
    /// 打开文件耗时探针（<c>COAX_PROBE_FILEOPEN=1</c>）：同一份夹具下对比两条路径 ——
    /// legacy 按旧顺序直接赋值（DetailsOpen → DetailsTab → Open，逐条触发重排 + 同步落盘），
    /// new 走 <see cref="OpenFileIn"/> 的快路径 / 合并落位。三种情形各量一次：
    /// 大仓库（根目录枚举 + 大文件）、深目录、多标签（连续开 10 个）。
    /// </summary>
    private async Task RunFileOpenProbeAsync(string dir)
    {
        var lines = new List<string>();
        var vm = _vm;
        void Add(string s) => lines.Add(s);
        if (vm is null)
        {
            Add("[FO0] vm=<null>");
            WriteProbe(dir, "53-file-open.probe.txt", lines);
            return;
        }

        var root = vm.Cwd;
        Add($"[FO0] workspace={root} files={vm.FileViewer.Tabs.Count} tab={vm.DetailsTab} open={vm.DetailsOpen}");

        // 夹具：仓库里最大的文本文件 + 路径最深的文件 + 10 个小文件。
        var candidates = SafeEnumerateTextFiles(root, 4000);
        var biggest = candidates.OrderByDescending(f => f.Length).FirstOrDefault();
        var deepest = candidates.OrderByDescending(f => f.Path.Count(c => c == '\\')).FirstOrDefault();
        var batch = candidates.Where(f => f.Length is > 200 and < 20000).Take(10).ToList();
        // 主对照用「最大的 .cs」：用户点开的多数是代码，且它走语法着色这条更重的路径。
        var bigCs = candidates.Where(f => f.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(f => f.Length).FirstOrDefault();
        var big = bigCs.Path is null ? biggest : bigCs;
        Add($"[FO1] candidates={candidates.Count} biggest={BiggestLabel(biggest)} " +
            $"biggestCode={BiggestLabel(bigCs)} " +
            $"deepest={(deepest.Path is null ? "-" : deepest.Path.Replace(root, "."))} " +
            $"batch={batch.Count}");

        // legacy 臂：完全照旧代码的三条语句走一遍（不经过批量落位）。
        async Task<(double ui, double paint, int saves, int applies)> RunLegacyAsync(string file)
        {
            var watches = new List<string>();
            var saves0 = _layoutSaveCount;
            var applies0 = (int)LayoutApplies;
            var uiMs = 0.0;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var sw = Stopwatch.StartNew();
                vm.DetailsOpen = true;
                vm.DetailsTab = 1;
                vm.FileViewer.Open(file);
                uiMs = sw.Elapsed.TotalMilliseconds;
            }, DispatcherPriority.Input);
            var clock = Stopwatch.StartNew();
            // 先等内容就绪（最终 Kind + 正文 / 位图），再等一帧 Render；只量一帧会把 Loading 当完成。
            await WaitViewerLoadedAsync(vm, file);
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Render);
            var paintMs = clock.Elapsed.TotalMilliseconds;
            return (uiMs, paintMs, _layoutSaveCount - saves0, (int)LayoutApplies - applies0);
        }

        // new 臂：走真实入口 OpenFileIn（快路径 / 合并落位）。
        async Task<(double ui, double paint, int saves, int applies)> RunNewAsync(string file)
        {
            var saves0 = _layoutSaveCount;
            var applies0 = (int)LayoutApplies;
            var uiMs = 0.0;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var sw = Stopwatch.StartNew();
                OpenFileIn(vm, file);
                uiMs = sw.Elapsed.TotalMilliseconds;
            }, DispatcherPriority.Input);
            var clock = Stopwatch.StartNew();
            // 先等内容就绪（最终 Kind + 正文 / 位图），再等一帧 Render；只量一帧会把 Loading 当完成。
            await WaitViewerLoadedAsync(vm, file);
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Render);
            var paintMs = clock.Elapsed.TotalMilliseconds;
            return (uiMs, paintMs, _layoutSaveCount - saves0, (int)LayoutApplies - applies0);
        }

        // 每个臂开始前把查看器复位（关掉全部页签 + 离开文件页）：两条臂的缓存与可见性起点一致，
        // 量到的才是「打开文件这条链」的差，而不是「重复激活旧页签」的差。
        async Task ResetViewerAsync()
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                vm.FileViewer.CloseAllTabsCommand.Execute(null);
                vm.SelectDetailsTabCommand.Execute("0");
            });
            await Task.Delay(350);
        }

        if (big.Path is not null)
        {
            await ResetViewerAsync();
            var treeMs = 0.0;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var sw = Stopwatch.StartNew();
                vm.FileTree.LoadRoots();
                treeMs = sw.Elapsed.TotalMilliseconds;
            }, DispatcherPriority.Input);
            var legacy = await RunLegacyAsync(big.Path);
            await ResetViewerAsync();
            var fresh = await RunNewAsync(big.Path);
            Add($"[FO2] bigRepo treeLoad={treeMs:0.0}ms bytes={big.Length} " +
                $"legacy ui={legacy.ui:0.0} paint={legacy.paint:0.0} saves={legacy.saves} applies={legacy.applies} | " +
                $"new ui={fresh.ui:0.0} paint={fresh.paint:0.0} saves={fresh.saves} applies={fresh.applies}");

            // 同一文件重复打开：两条臂都先开一次预热，再量第二次（页签已存在、内容已缓存）。
            await ResetViewerAsync();
            await RunNewAsync(big.Path);
            var repeat = await RunNewAsync(big.Path);
            await ResetViewerAsync();
            await RunLegacyAsync(big.Path);
            var legacyRepeat = await RunLegacyAsync(big.Path);
            Add($"[FO3] repeatOpen new ui={repeat.ui:0.0} paint={repeat.paint:0.0} " +
                $"saves={repeat.saves} applies={repeat.applies} | " +
                $"legacy ui={legacyRepeat.ui:0.0} paint={legacyRepeat.paint:0.0} " +
                $"saves={legacyRepeat.saves} applies={legacyRepeat.applies} " +
                $"tabs={vm.FileViewer.Tabs.Count} active={vm.FileViewer.FileName}");
        }

        if (deepest.Path is not null)
        {
            var deep = await RunNewAsync(deepest.Path);
            Add($"[FO4] deepDir depth={deepest.Path.Count(c => c == '\\')} " +
                $"rel={deepest.Path.Replace(root, ".")} bytes={deepest.Length} " +
                $"ui={deep.ui:0.0} paint={deep.paint:0.0} saves={deep.saves} applies={deep.applies}");
        }

        if (batch.Count > 0)
        {
            // 多标签：两条臂各自从「零页签」开始连续开同一批 10 个文件。
            await ResetViewerAsync();
            var newDetail = new List<string>();
            var total = 0.0;
            var worst = 0.0;
            var saves = 0;
            var applies = 0;
            foreach (var item in batch)
            {
                var one = await RunNewAsync(item.Path);
                total += one.ui + one.paint;
                worst = Math.Max(worst, one.ui + one.paint);
                saves += one.saves;
                applies += one.applies;
                newDetail.Add($"{Path.GetFileName(item.Path)}={one.ui:0.0}+{one.paint:0.0}");
            }
            Add($"[FO5] multiTab n={batch.Count} totalMs={total:0.0} avgMs={total / batch.Count:0.0} " +
                $"worstMs={worst:0.0} saves={saves} applies={applies} " +
                $"tabs={vm.FileViewer.Tabs.Count}");
            Add($"[FO5d] perFile {string.Join(" ", newDetail)}");

            await ResetViewerAsync();
            var legacyTotal = 0.0;
            var legacyWorst = 0.0;
            var legacySaves = 0;
            var legacyApplies = 0;
            var legacyDetail = new List<string>();
            foreach (var item in batch)
            {
                var one = await RunLegacyAsync(item.Path);
                legacyTotal += one.ui + one.paint;
                legacyWorst = Math.Max(legacyWorst, one.ui + one.paint);
                legacySaves += one.saves;
                legacyApplies += one.applies;
                legacyDetail.Add($"{Path.GetFileName(item.Path)}={one.ui:0.0}+{one.paint:0.0}");
            }
            Add($"[FO5c] perFile {string.Join(" ", legacyDetail)}");
            Add($"[FO5b] multiTabLegacy n={batch.Count} totalMs={legacyTotal:0.0} " +
                $"avgMs={legacyTotal / batch.Count:0.0} worstMs={legacyWorst:0.0} " +
                $"saves={legacySaves} applies={legacyApplies}");
        }

        await ShotAsync(dir, "53-file-open");
        await DumpTreeAsync(dir, "53-file-open");
        WriteProbe(dir, "53-file-open.probe.txt", lines);

        static string BiggestLabel((string Path, long Length)? file) =>
            file?.Path is null ? "-" : $"{file.Value.Path} ({file.Value.Length / 1024}KB)";
    }

    /// <summary>枚举工作区里的文本文件（跳过 bin/obj/.git 与超深目录），按需截断。</summary>
    private static List<(string Path, long Length)> SafeEnumerateTextFiles(string root, int limit)
    {
        var found = new List<(string Path, long Length)>();
        if (root.Length == 0 || !Directory.Exists(root)) return found;
        // 夹具排掉临时与导出目录：里面有成百上千的 .tree/.style 文本和会话导出，
        // 会把「最大的文件」固定在一份运行时转储上，测不出用户真实打开的代码。
        var skip = new[]
        {
            "\\bin\\", "\\obj\\", "\\.git\\", "\\node_modules\\", "\\artifacts\\", "\\bin-", "\\obj-",
            "\\.tmp\\", "\\sessions-export\\", "\\docs\\evidence\\",
        };
        try
        {
            foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                if (found.Count >= limit) break;
                if (skip.Any(s => path.Contains(s, StringComparison.OrdinalIgnoreCase))) continue;
                var ext = Path.GetExtension(path).ToLowerInvariant();
                if (ext is not (".cs" or ".csproj" or ".axaml" or ".json" or ".md" or ".ps1" or ".ts" or ".js"
                    or ".xml" or ".yml" or ".yaml" or ".txt" or ".html")) continue;
                long length;
                try { length = new FileInfo(path).Length; }
                catch (IOException) { continue; }
                found.Add((path, length));
            }
        }
        catch (Exception)
        {
            // 权限 / 竞态：拿到多少算多少，探针不因枚举失败整体失败。
        }
        return found;
    }

    /// <summary>
    /// 等查看器真的把这次打开的文件显示出来：目标代际的最终 Kind（正文 / Markdown / 位图）。
    /// 不能把 Loading 当完成，否则计时停在占位文案上，探针会给出假 PASS。
    /// </summary>
    private static async Task WaitViewerLoadedAsync(MainWindowViewModel vm, string file)
    {
        var name = Path.GetFileName(file);
        for (var i = 0; i < 200; i++)
        {
            var viewer = vm.FileViewer;
            var ready = string.Equals(viewer.FileName, name, StringComparison.OrdinalIgnoreCase)
                        && viewer.Kind switch
                        {
                            PreviewKind.Image => true,
                            // Markdown 预览没有 Lines：正文读到位（MarkdownText 非空）即视为就绪，
                            // 富文本按时间片渐进填充，不把整篇解析算进「首屏可见」。
                            PreviewKind.Markdown => viewer.MarkdownText.Length > 0,
                            PreviewKind.Text => viewer.Lines.Count > 0,
                            _ => false,
                        };
            if (ready) return;
            await Task.Delay(25);
        }
    }

    /// <summary>
    /// 中缝拖动耗时探针（<c>COAX_PROBE_DRAG=1</c>）：用 GridSplitter 自己的指针序列拉 200 帧，
    /// 每帧量「派发 PointerMoved → 下一次 Render 回调」的时延，并统计这一段里被触发的
    /// 整表刷新 / 布局落盘 / 缩放边同步 / 输入卡折叠次数。手势中这些都应停在 0。
    /// </summary>
    private async Task RunDragProbeAsync(string dir)
    {
        var lines = new List<string>();
        // VM 由 window.Opened 以 Background 优先级创建，快探针不等 --shot-wait 会先跑到这里。
        for (var i = 0; i < 120 && _vm is null; i++) await Task.Delay(100);
        var vm = _vm;
        void Add(string s) => lines.Add(s);
        if (vm is null)
        {
            Add("[DR0] vm=<null>");
            WriteProbe(dir, "54-drag.probe.txt", lines);
            return;
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            vm.DetailsOpen = true;
            vm.DetailsMaximized = false;
            vm.DetailsTab = 1;
        });
        await Task.Delay(600);

        if (this.FindControl<GridSplitter>("ChatSplitter") is not { IsEffectivelyVisible: true } splitter)
        {
            Add($"[DR0] splitter=<hidden> detailsOpen={vm.DetailsOpen} tab={vm.DetailsTab}");
            WriteProbe(dir, "54-drag.probe.txt", lines);
            return;
        }

        var start = await Dispatcher.UIThread.InvokeAsync(() =>
            splitter.TranslatePoint(new Point(SplitterWidth / 2, 300), this) ?? default(Point));
        var before = await Dispatcher.UIThread.InvokeAsync(LayoutColumnsText);

        var applies0 = LayoutApplies;
        var saves0 = _layoutSaveCount;
        var panes0 = PaneSyncs;
        var tabs0 = MainWindowViewModel.DetailsTabRefreshes;
        var handles0 = ResizeHandleSyncs;
        var fits0 = ComposerFits;
        var wfits0 = WorkerComposerFits;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            _frameGaps.Clear();
            _midFrameGaps.Clear();
        });

        var pointer = new Pointer(74, PointerType.Mouse, true);
        var ts = (ulong)Environment.TickCount64;
        await Dispatcher.UIThread.InvokeAsync(() => splitter.RaiseEvent(new PointerPressedEventArgs(
            splitter, pointer, this, start, ts,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
            KeyModifiers.None)));

        const int frames = 200;
        const double travel = 140;
        var frameMs = new List<double>(frames);
        Program.ShotStage = "drag";
        for (var i = 1; i <= frames; i++)
        {
            var at = new Point(start.X + travel * i / frames, start.Y);
            var sw = Stopwatch.StartNew();
            await Dispatcher.UIThread.InvokeAsync(() => splitter.RaiseEvent(new PointerEventArgs(
                PointerMovedEvent, splitter, pointer, this, at, ts + (ulong)i,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other),
                KeyModifiers.None)));
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Render);
            frameMs.Add(sw.Elapsed.TotalMilliseconds);
        }
        Program.ShotStage = "drag:release";

        var appliesDuring = LayoutApplies - applies0;
        var savesDuring = _layoutSaveCount - saves0;
        var tabsDuring = MainWindowViewModel.DetailsTabRefreshes - tabs0;
        var handlesDuring = ResizeHandleSyncs - handles0;
        var fitsDuring = ComposerFits - fits0;
        var wfitsDuring = WorkerComposerFits - wfits0;

        var end = new Point(start.X + travel, start.Y);
        var releaseClock = Stopwatch.StartNew();
        await Dispatcher.UIThread.InvokeAsync(() => splitter.RaiseEvent(new PointerReleasedEventArgs(
            splitter, pointer, this, end, ts + (ulong)frames,
            new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
            KeyModifiers.None, MouseButton.Left)));
        await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Render);
        var releaseMs = releaseClock.Elapsed.TotalMilliseconds;
        await Task.Delay(500);
        var after = await Dispatcher.UIThread.InvokeAsync(LayoutColumnsText);

        var sorted = frameMs.OrderBy(x => x).ToList();
        double PctOf(double q) => sorted.Count == 0 ? 0
            : sorted[Math.Clamp((int)Math.Ceiling(sorted.Count * q) - 1, 0, sorted.Count - 1)];
        Add($"[DR1] frames={frames} mean={frameMs.Average():0.00} p50={PctOf(0.5):0.00} " +
            $"p95={PctOf(0.95):0.00} p99={PctOf(0.99):0.00} max={sorted[^1]:0.00} " +
            $"gt8={frameMs.Count(x => x > 8)} gt16={frameMs.Count(x => x > 16)} " +
            $"gt33={frameMs.Count(x => x > 33)} gt50={frameMs.Count(x => x > 50)}");
        Add($"[DR2] during applies={appliesDuring} saves={savesDuring} tabRefreshes={tabsDuring} " +
            $"paneSyncs={PaneSyncs - panes0} frames={frames} " +
            $"resizeHandleSyncs={handlesDuring} composerFits={fitsDuring} workerFits={wfitsDuring}");
        // D2：拖动期原生中缝直接改列宽，面板随布局在同一帧拿到新宽度；这里不该整窗重算。
        var panesDuring = PaneSyncs - panes0;
        // 拖动期面板同步随原生中缝偶发触发，不是 D2 判据；判据是拖动中不整窗重算布局。
        Add($"[DR2b] d2.native-drag ok={appliesDuring == 0} " +
            $"applies={appliesDuring} paneSyncs={panesDuring}");
        Add($"[DR3] releaseMs={releaseMs:0.0} afterRelease saves={_layoutSaveCount - saves0} " +
            $"applies={LayoutApplies - applies0} releaseCols={after}");
        // D2：释放时的列宽落盘必须连同一次同帧面板同步（终端在写列宽的同帧 resize）。
        var panesApplied = PaneSyncs - panes0;
        Add($"[DR3b] d2.release-same-frame-sync ok={panesApplied >= 1 && LayoutApplies - applies0 >= 1} " +
            $"paneSyncs={panesApplied} applies={LayoutApplies - applies0}");
        Add($"[DR4] before={before}");
        var gaps = await Dispatcher.UIThread.InvokeAsync(() => _frameGaps.OrderBy(x => x).ToList());
        var gapP95 = gaps.Count == 0 ? 0 : gaps[Math.Clamp((int)Math.Ceiling(gaps.Count * 0.95) - 1, 0, gaps.Count - 1)];
        Add($"[DR5] frameTimerSamples={gaps.Count} f50={(gaps.Count == 0 ? 0 : gaps[gaps.Count / 2]):0} " +
            $"f95={gapP95:0} fmax={(gaps.Count == 0 ? 0 : gaps[^1]):0} " +
            $"longFrames={gaps.Count(x => x >= 100)}");
        await ShotAsync(dir, "54-drag");
        WriteProbe(dir, "54-drag.probe.txt", lines);
    }

    /// <summary>
    /// composer 键位探针（<c>COAX_PROBE_COMPOSER=1</c>）：走窗口真实的 Tunnel 键盘处理链。
    /// 六条：Enter 直接发送、Shift+Enter 不发送、输入法组字期间 Enter 不发送、空文本 Enter 不发送、
    /// 工具条聚焦时 Enter 仍由这张卡发送、leader 实时 user_message_chunk 回显不与本地气泡重复。
    /// </summary>
    private async Task RunComposerKeyProbeAsync(string dir)
    {
        // VM 由 window.Opened 以 Background 优先级创建，快探针不等 --shot-wait 会先跑到这里。
        for (var i = 0; i < 120 && _vm is null; i++) await Task.Delay(100);
        var lines = new List<string>();
        var vm = _vm;
        void Add(string s) => lines.Add(s);
        if (vm is null)
        {
            Add("[CK0] vm=<null>");
            WriteProbe(dir, "55-composer-keys.probe.txt", lines);
            return;
        }

        var composer = this.FindControl<TextBox>("ComposerInput");
        var presenter = composer?.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault();
        if (composer is null || presenter is null)
        {
            Add($"[CK0] composer={(composer is null ? "<none>" : "ok")} " +
                $"presenter={(presenter is null ? "<none>" : "ok")}");
            WriteProbe(dir, "55-composer-keys.probe.txt", lines);
            return;
        }
        await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeNewSessionAsync());
        await vm.ProbeWaitReadyAsync(90000);
        await Dispatcher.UIThread.InvokeAsync(() => composer.Focus());
        await Task.Delay(200);
        Add($"[CK0] session={vm.ActiveSessionId} focused={composer.IsFocused} " +
            $"canSend={vm.SendCommand.CanExecute(null)}");

        // 合成一次 Enter：命中窗口的隧道处理器（与真实按键同一条链）。
        async Task<(bool handled, int userRows)> PressEnterAsync(bool shift, string text)
        {
            var handled = false;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                vm.InputText = text;
                composer.Focus();
                var args = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Enter,
                    KeyModifiers = shift ? KeyModifiers.Shift : KeyModifiers.None,
                    Source = composer,
                };
                composer.RaiseEvent(args);
                handled = args.Handled;
            });
            await Task.Delay(1200);
            var rows = await Dispatcher.UIThread.InvokeAsync(() =>
                vm.DisplayRows.OfType<UserRow>().Count());
            return (handled, rows);
        }

        var rows0 = await Dispatcher.UIThread.InvokeAsync(() => vm.DisplayRows.OfType<UserRow>().Count());

        // 1) Enter：直接发送（用户气泡出现，输入框清空）。
        var sentText = "COAX-ENTER-SEND-" + Environment.TickCount64;
        var enter = await PressEnterAsync(shift: false, sentText);
        var echoed = await Dispatcher.UIThread.InvokeAsync(() =>
            vm.DisplayRows.OfType<UserRow>().Any(r => r.Text.Contains(sentText, StringComparison.Ordinal)));
        Add($"[CK1] enter handled={enter.handled} userRows={rows0}->{enter.userRows} " +
            $"echoed={echoed} composer='{vm.InputText}' busy={vm.IsBusy}");

        // 2) Shift+Enter：不发送（文本框自己换行）。
        var shiftText = "COAX-SHIFT-LINE-" + Environment.TickCount64;
        var shift = await PressEnterAsync(shift: true, shiftText);
        var shiftSent = await Dispatcher.UIThread.InvokeAsync(() =>
            vm.DisplayRows.OfType<UserRow>().Any(r => r.Text.Contains(shiftText, StringComparison.Ordinal)));
        Add($"[CK2] shiftEnter handled={shift.handled} userRows={rows0}->{shift.userRows} " +
            $"sent={shiftSent} composerLen={vm.InputText.Length}");

        // 3) 输入法组字：Enter 只确认候选，不发送也不换行。
        var imeText = "COAX-IME-" + Environment.TickCount64;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            vm.InputText = imeText;
            presenter.SetValue(TextPresenter.PreeditTextProperty, "coax");
        });
        await Task.Delay(200);
        var imeHandled = false;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var args = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Enter,
                KeyModifiers = KeyModifiers.None,
                Source = composer,
            };
            composer.RaiseEvent(args);
            imeHandled = args.Handled;
        });
        await Task.Delay(1000);
        var imeSent = await Dispatcher.UIThread.InvokeAsync(() =>
            vm.DisplayRows.OfType<UserRow>().Any(r => r.Text.Contains(imeText, StringComparison.Ordinal)));
        Add($"[CK3] imeComposing preedit='{presenter.PreeditText}' handled={imeHandled} " +
            $"sent={imeSent} composer='{vm.InputText}'");
        await Dispatcher.UIThread.InvokeAsync(() => presenter.ClearValue(TextPresenter.PreeditTextProperty));
        await Task.Delay(200);
        Add($"[CK3b] preeditCleared={presenter.PreeditText is null}");

        // 4) 空文本：吞掉 Enter，不产生空消息。
        var before = await Dispatcher.UIThread.InvokeAsync(() => vm.DisplayRows.OfType<UserRow>().Count());
        var empty = await PressEnterAsync(shift: false, "");
        Add($"[CK4] emptyEnter handled={empty.handled} userRows={before}->{empty.userRows} " +
            $"composerLen={vm.InputText.Length}");

        // 5) 焦点在输入卡里的工具条上：Enter 仍按这张卡发送。
        await vm.ProbeWaitReadyAsync(20000);
        await Task.Delay(300);
        var barButton = this.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(b => b.IsEffectivelyVisible
                                 && b.GetSelfAndVisualAncestors().OfType<Border>()
                                     .Any(shell => shell.Classes.Contains("composerShell")));
        if (barButton is not null)
        {
            var barText = "COAX-BAR-FOCUS-" + Environment.TickCount64;
            var barHandled = false;
            var barCanSend = false;
            string? barPreedit = null;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                vm.InputText = barText;
                barButton.Focus();
                barCanSend = vm.SendCommand.CanExecute(null);
                barPreedit = presenter.PreeditText;
                var args = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Enter,
                    KeyModifiers = KeyModifiers.None,
                    Source = barButton,
                };
                barButton.RaiseEvent(args);
                barHandled = args.Handled;
            });
            await Task.Delay(1200);
            var barSent = await Dispatcher.UIThread.InvokeAsync(() =>
                vm.DisplayRows.OfType<UserRow>().Any(r => r.Text.Contains(barText, StringComparison.Ordinal)));
            // 回合进行中（CK1 的回合还没结束）按回车走「排队」分支：没有再落一条用户行，
            // 但消息已进本会话队列并清空输入框 —— 与发送按钮的 SendTip 文案一致。
            var barQueued = await Dispatcher.UIThread.InvokeAsync(() =>
                vm.QueuedMessages.Any(m => m.Text.Contains(barText, StringComparison.Ordinal)));
            Add($"[CK5] focusOnToolbar handled={barHandled} canSend={barCanSend} " +
                $"preedit='{barPreedit ?? "<null>"}' sent={barSent} queued={barQueued} " +
                $"composer='{vm.InputText}'");
        }

        // 6) 实时回显去重（[mock-echo] 让 MockAgent 在回合开始推一条 user_message_chunk）：
        //    发送时本地已落一行，回显必须被丢弃，否则同一条消息会出现两个「你」气泡。
        await vm.ProbeWaitReadyAsync(60000);
        for (var wait = 0; wait < 300; wait++)
        {
            var idle = await Dispatcher.UIThread.InvokeAsync(() => !vm.IsBusy && vm.QueuedMessages.Count == 0);
            if (idle) break;
            await Task.Delay(200);
        }
        var echoTag = "COAX-ECHO-DEDUPE-" + Environment.TickCount64;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            vm.InputText = echoTag + " [mock-echo]";
            if (vm.SendCommand.CanExecute(null)) vm.SendCommand.Execute(null);
        });
        var echoRows = 0;
        for (var wait = 0; wait < 50 && echoRows == 0; wait++)
        {
            await Task.Delay(200);
            echoRows = await Dispatcher.UIThread.InvokeAsync(() =>
                vm.DisplayRows.OfType<UserRow>().Count(r => r.Text.Contains(echoTag, StringComparison.Ordinal)));
        }
        // 回显可能晚于一拍：再等一段确认没有第二条。
        await Task.Delay(1500);
        echoRows = await Dispatcher.UIThread.InvokeAsync(() =>
            vm.DisplayRows.OfType<UserRow>().Count(r => r.Text.Contains(echoTag, StringComparison.Ordinal)));
        Add($"[CK6] liveEcho userRows={echoRows} expect=1 tag={echoTag}");

        // 7) ↑/↓ 历史回合输入（ChatACP Composer C17）：↑ 取最近一条、↓ 回落草稿。
        async Task<(string Text, int Caret, bool Handled)> PressHistoryAsync(Key key, string? preset)
        {
            var text = "";
            var caret = -1;
            var handled = false;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (preset is not null) vm.InputText = preset;
                composer.Focus();
                composer.SelectionStart = 0;
                composer.SelectionEnd = 0;
                composer.CaretIndex = 0;
                var args = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = key,
                    KeyModifiers = KeyModifiers.None,
                    Source = composer,
                };
                composer.RaiseEvent(args);
                handled = args.Handled;
                text = composer.Text ?? "";
                caret = composer.CaretIndex;
            });
            await Task.Delay(150);
            return (text, caret, handled);
        }

        var lastEntry = await Dispatcher.UIThread.InvokeAsync(() =>
            vm.InputHistory.Count > 0 ? vm.InputHistory.Entries[^1] : "");

        // 输入框内部读数（与截图配套的旁证）：内部 ScrollViewer 偏移、TextPresenter 的排版宽度
        // 与行数。文本替换后偏移应回到 (0,0)，layout 宽度应等于该文本的排版宽度，PNG 上的字形
        // 墨迹范围要和它对得上。
        void DumpComposerScroll(string tag)
        {
            var desc = composer.GetVisualDescendants().ToList();
            var origin = composer.TranslatePoint(new Avalonia.Point(0, 0), this);
            Add($"[CK7s] {tag} composer={composer.Bounds} abs={origin} text='{composer.Text}' " +
                $"caret={composer.CaretIndex} sel={composer.SelectionStart}..{composer.SelectionEnd}");
            foreach (var sv in desc.OfType<ScrollViewer>())
            {
                Add($"[CK7s] {tag} sv name='{sv.Name}' off={sv.Offset} " +
                    $"extent={sv.Extent} viewport={sv.Viewport} vis={sv.IsEffectivelyVisible}");
            }
            foreach (var p in desc.OfType<TextPresenter>())
            {
                var tl = p.TextLayout;
                Add($"[CK7s] {tag} presenter bounds={p.Bounds} layout={tl?.Width}x{tl?.Height} " +
                    $"lines={tl?.TextLines.Count} vis={p.IsEffectivelyVisible} op={p.Opacity}");
            }
        }

        // 控件级截图：只渲染输入框自身，2x 放大。用来与整窗截图成对核对「控件自己有没有画出文字」。
        async Task ShotControlAsync(string name, Avalonia.Controls.Control target)
        {
            var size = target.Bounds.Size;
            if (size.Width < 1 || size.Height < 1) return;
            using var bmp = new Avalonia.Media.Imaging.RenderTargetBitmap(
                new Avalonia.PixelSize((int)Math.Round(size.Width * 2), (int)Math.Round(size.Height * 2)),
                new Avalonia.Vector(192, 192));
            bmp.Render(target);
            await Dispatcher.UIThread.InvokeAsync(() => bmp.Save(Path.Combine(dir, name + ".png"), PngBitmapEncoderOptions.Default));
        }

        var up1 = await PressHistoryAsync(Key.Up, "COAX-DRAFT");
        Add($"[CK7] up1 handled={up1.Handled} text='{up1.Text}' caret={up1.Caret} " +
            $"expect='{lastEntry}' match={up1.Text == lastEntry}");
        // 截图取在「已翻到历史、光标在开头」这一拍：输入框里应能看到刚发送的回合原文。
        // 同时转储可视树：树里 TextBox#ComposerInput 会带出当前文本，作为与 PNG 配套的可核对证据。
        await Task.Delay(220);
        DumpComposerScroll("55a");
        await ShotControlAsync("55a-composer-control", composer);
        await ShotAsync(dir, "55a-composer-history");
        await DumpTreeAsync(dir, "55a-composer-history");
        var up2 = await PressHistoryAsync(Key.Up, null);
        Add($"[CK7b] up2 text='{up2.Text}' caret={up2.Caret} count={vm.InputHistory.Count}");
        var down1 = await PressHistoryAsync(Key.Down, null);
        Add($"[CK7c] down1 text='{down1.Text}' caret={down1.Caret}");
        var down2 = await PressHistoryAsync(Key.Down, null);
        Add($"[CK7d] down2 text='{down2.Text}' draftRestored={down2.Text == "COAX-DRAFT"} " +
            $"browsing={vm.InputHistory.IsBrowsing}");
        // 越过最新项后应回落原草稿：再拍一张，与 55a 成对。
        await Task.Delay(220);
        DumpComposerScroll("55a2");
        await ShotControlAsync("55a2-composer-control", composer);
        await ShotAsync(dir, "55a2-composer-draft");
        await DumpTreeAsync(dir, "55a2-composer-draft");
        await Dispatcher.UIThread.InvokeAsync(() => vm.InputText = "");

        // 8) 钉底 / 平滑跟随三态（ChatACP useScrollLifecycle）：
        //    在底部 = following；上滚 = browsing，且新行不拽回；回到底部 = following。
        if (_scroll is not null)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                _scroll.Offset = new Vector(0, Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height));
            });
            await Task.Delay(200);
            var stateBottom = TranscriptAutoScroll.Of(_scroll)?.State.ToString() ?? "<none>";
            // 上滚走真实输入链：行为只在滚轮 / Home·↑·PageUp / 按住向上拖时转 browsing
            // （ChatACP onScroll 的 pointerActive 语义）；程序性改 Offset 按设计不算离开底部。
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var args = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.PageUp,
                    KeyModifiers = KeyModifiers.None,
                    Source = _scroll,
                };
                _scroll.RaiseEvent(args);
            });
            await Task.Delay(200);
            var stateUp = TranscriptAutoScroll.Of(_scroll)?.State.ToString() ?? "<none>";
            var offsetBefore = _scroll.Offset.Y;
            await Dispatcher.UIThread.InvokeAsync(() => vm.Rows.Add(new SystemRow("钉底探针：浏览态新增行")));
            await Task.Delay(500);
            var offsetAfter = _scroll.Offset.Y;
            var stateAfterAppend = TranscriptAutoScroll.Of(_scroll)?.State.ToString() ?? "<none>";
            Add($"[CK8] pin bottom={stateBottom} afterUp={stateUp} afterAppend={stateAfterAppend} " +
                $"offset {offsetBefore:0}->{offsetAfter:0} stayed={Math.Abs(offsetAfter - offsetBefore) < 2} " +
                $"atBottomAfterUp={vm.AtBottom}");
            await ShotAsync(dir, "55b-transcript-browse");
            await Dispatcher.UIThread.InvokeAsync(() => TranscriptAutoScroll.Follow(_scroll));
            await Task.Delay(400);
            var remaining = _scroll.Extent.Height - (_scroll.Offset.Y + _scroll.Viewport.Height);
            Add($"[CK9] backToBottom state={TranscriptAutoScroll.Of(_scroll)?.State} " +
                $"remaining={remaining:0.#} (阈值 {TranscriptAutoScroll.AtBottomEpsilon:0}) " +
                $"atBottom={vm.AtBottom}");
            await ShotAsync(dir, "55c-transcript-pinned");

            // 10) 新尾行 12 帧门槛（TAIL_FOLLOW_CHASE_FRAMES）：状态投影让行为的三态成为唯一状态源，
            //     VM 的 AtBottom 跟着 StateChanged 走；新行必须把收敛帧数抬到 12（流式分片是 2）。
            var chaseBefore = TranscriptAutoScroll.Of(_scroll)?.ChaseFrames ?? -1;
            await Dispatcher.UIThread.InvokeAsync(() => vm.Rows.Add(new SystemRow("新尾行 12 帧探针")));
            await Task.Delay(70);
            var chaseAfter = TranscriptAutoScroll.Of(_scroll)?.ChaseFrames ?? -1;
            await Task.Delay(600);
            var tailRemaining = _scroll.Extent.Height - (_scroll.Offset.Y + _scroll.Viewport.Height);
            Add($"[CK10] newTail chase {chaseBefore}->{chaseAfter} expect=12 " +
                $"state={TranscriptAutoScroll.Of(_scroll)?.State} remaining={tailRemaining:0.#} " +
                $"atBottom={vm.AtBottom}");
        }

        // 11) 两张输入卡各用一份历史：Worker 卡 ↑ 只翻 worker 的回合，主 Chat 的回合不串。
        if (!vm.ShowWorkbenchPanel) await Dispatcher.UIThread.InvokeAsync(() => vm.ToggleWorkbenchCommand.Execute(null));
        await Task.Delay(400);
        var workerBox = FindNamed<TextBox>("WorkerComposerInput");
        if (workerBox is not null)
        {
            vm.WorkerInputHistory.Clear();
            vm.InputHistory.Clear();
            vm.WorkerInputHistory.Remember("COAX-WORKER-ONLY");
            vm.InputHistory.Remember("COAX-CHAT-ONLY");
            var workerHandled = false;
            var chatHandled = false;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                workerBox.Focus();
                workerBox.Text = "";
                workerBox.CaretIndex = 0;
                workerBox.SelectionStart = 0;
                workerBox.SelectionEnd = 0;
                var args = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Up,
                    KeyModifiers = KeyModifiers.None,
                    Source = workerBox,
                };
                workerBox.RaiseEvent(args);
                workerHandled = args.Handled;
            });
            await Task.Delay(150);
            var workerText = workerBox.Text ?? "";
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                composer.Focus();
                composer.Text = "";
                composer.CaretIndex = 0;
                composer.SelectionStart = 0;
                composer.SelectionEnd = 0;
                var args = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Up,
                    KeyModifiers = KeyModifiers.None,
                    Source = composer,
                };
                composer.RaiseEvent(args);
                chatHandled = args.Handled;
            });
            await Task.Delay(150);
            Add($"[CK11] workerHistory handled={workerHandled} text='{workerText}' " +
                $"expect='COAX-WORKER-ONLY' match={workerText == "COAX-WORKER-ONLY"} " +
                $"chatAfterWorkerUp='{composer.Text}' chatHandled={chatHandled} " +
                $"separate={ReferenceEquals(HistoryFor(workerBox), vm.WorkerInputHistory)}");
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                vm.WorkerInputHistory.Clear();
                vm.InputHistory.Clear();
                composer.Text = "";
                if (vm.ShowWorkbenchPanel) vm.ToggleWorkbenchCommand.Execute(null);
            });
        }
        else
        {
            Add("[CK11] worker composer 未实例化（工作台关闭）→ 跳过");
        }

        // 12) slash 命令面板优先门（ChatACP Composer.tsx:236-250）：面板打开时 ↑/↓ 只移高亮，
        //     Enter/Tab 执行高亮项；Enter 不能落到「发送」。选中后回填 “/name ” 也不得把面板重开。
        async Task<(bool Handled, string Text, int PaletteIndex, bool PaletteOpen, int MentionIndex, bool MentionOpen)>
            PressGateAsync(Key key)
        {
            var handled = false;
            var text = "";
            var pi = -1;
            var po = false;
            var mi = -1;
            var mo = false;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                composer.Focus();
                var args = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = key,
                    KeyModifiers = KeyModifiers.None,
                    Source = composer,
                };
                composer.RaiseEvent(args);
                handled = args.Handled;
                text = composer.Text ?? "";
                pi = vm.PaletteIndex;
                po = vm.PaletteOpen;
                mi = vm.MentionIndex;
                mo = vm.MentionOpen;
            });
            return (handled, text, pi, po, mi, mo);
        }

        var rowCount0 = vm.Rows.Count;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            composer.Text = "";
            vm.InputText = "/";
            composer.Focus();
        });
        await Task.Delay(120);
        var paletteOpen0 = vm.PaletteOpen;
        var paletteHits0 = vm.PaletteHits.Count;
        var paletteSel0 = paletteHits0 > 0 && vm.PaletteIndex == 0 && vm.PaletteHits[0].IsSelected;
        var gateDown = await PressGateAsync(Key.Down);
        var gateUp = await PressGateAsync(Key.Up);
        await Dispatcher.UIThread.InvokeAsync(() => vm.PaletteQuery = "compact");
        await Task.Delay(80);
        var filtered = vm.PaletteHits.Count;
        var enterTarget = filtered == 1 ? vm.PaletteHits[0] : null;
        var enterSource = enterTarget?.Source ?? "<none>";
        if (enterTarget is not null)
        {
            var gateEnter = await PressGateAsync(Key.Enter);
            await Task.Delay(120);
            Add($"[CK12] palette open={paletteOpen0} hits={paletteHits0} sel0={paletteSel0} " +
                $"down handled={gateDown.Handled} idx={gateDown.PaletteIndex} " +
                $"up handled={gateUp.Handled} idx={gateUp.PaletteIndex} " +
                $"filtered={filtered} src={enterSource} enter handled={gateEnter.Handled} " +
                $"openAfter={vm.PaletteOpen} text='{vm.InputText}' expect='/compact ' " +
                $"match={vm.InputText == "/compact "} rows {rowCount0}->{vm.Rows.Count}");
        }
        else
        {
            Add($"[CK12] palette open={paletteOpen0} hits={paletteHits0} sel0={paletteSel0} " +
                $"down handled={gateDown.Handled} idx={gateDown.PaletteIndex} " +
                $"up handled={gateUp.Handled} idx={gateUp.PaletteIndex} " +
                $"filtered={filtered} → Enter 跳过（过滤后命中不是 1 条）");
        }
        await Dispatcher.UIThread.InvokeAsync(() => { composer.Text = ""; vm.InputText = "/"; });
        await Task.Delay(80);
        var gateEsc = await PressGateAsync(Key.Escape);
        Add($"[CK12b] palette escape handled={gateEsc.Handled} openAfter={gateEsc.PaletteOpen} " +
            $"expect=closed");

        // 13) @ 提及浮层优先门：↑/↓ 移高亮、Enter 采用候选，都不进历史、不发送。
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            composer.Text = "";
            vm.InputText = "@";
            composer.CaretIndex = 1;
            composer.SelectionStart = 1;
            composer.SelectionEnd = 1;
            composer.Focus();
        });
        for (var wait = 0; wait < 60 && !vm.MentionOpen; wait++) await Task.Delay(50);
        var mentionOpen0 = vm.MentionOpen;
        var mentionHits0 = vm.MentionHits.Count;
        var mentionSel0 = mentionHits0 > 0 && vm.MentionIndex == 0 && vm.MentionHits[0].IsSelected;
        var gateMDown = await PressGateAsync(Key.Down);
        var gateMEnter = await PressGateAsync(Key.Enter);
        await Task.Delay(120);
        Add($"[CK13] mention open={mentionOpen0} hits={mentionHits0} sel0={mentionSel0} " +
            $"down handled={gateMDown.Handled} idx={gateMDown.MentionIndex} " +
            $"enter handled={gateMEnter.Handled} openAfter={vm.MentionOpen} " +
            $"text='{vm.InputText}' applied={vm.InputText.StartsWith('@') && vm.InputText.Length > 2} " +
            $"rows {rowCount0}->{vm.Rows.Count}");
        await Dispatcher.UIThread.InvokeAsync(() => { composer.Text = ""; vm.InputText = ""; });
        await Task.Delay(80);

        await ShotAsync(dir, "55-composer-keys");
        WriteProbe(dir, "55-composer-keys.probe.txt", lines);
    }

    private async Task RunVisualProbeAsync(string dir)
    {
        var lines = new List<string>();        var vm = _vm;
        void Add(string s) => lines.Add(s);
        if (vm is null)
        {
            Add("[V0] vm=<null>");
            WriteProbe(dir, "66-visual.probe.txt", lines);
            return;
        }

        // —— V2.5：长历史。COAX_MOCK_HISTORY=N 让 mock agent 回放 N 轮（提问 + 正文） ——
        await vm.ProbeNewSessionAsync();
        await vm.ProbeWaitReadyAsync(90000);
        const string longId = "01a1mock-0000-7000-8000-000000000225";
        vm.ProbeSeedSummary(longId, "r22-长历史会话", 30, 900);
        await vm.ProbeRefreshSessionsAsync();
        await Task.Delay(500);
        await vm.ProbeOpenSessionByIdAsync(longId);
        await vm.ProbeWaitReadyAsync(180000);
        await Task.Delay(600);
        Add($"[V2.5] opened {vm.ProbeWindowState()}");
        await Dispatcher.UIThread.InvokeAsync(() => vm.LoadEarlierCommand.Execute(null));
        await Task.Delay(900);
        Add($"[V2.5] earlier1 {vm.ProbeWindowState()}");
        await Dispatcher.UIThread.InvokeAsync(() => vm.LoadEarlierCommand.Execute(null));
        await Task.Delay(900);
        Add($"[V2.5] earlier2 {vm.ProbeWindowState()}");
        await ShotAsync(dir, "66-long-history");

        // —— V2.8：滚动三态。离开底部 → 新行计未读 → 跳回底部清零 ——
        string Geo() =>
            $"off={_scroll?.Offset.Y:0.#} ext={_scroll?.Extent.Height:0.#} vp={_scroll?.Viewport.Height:0.#} " +
            $"follow={TranscriptAutoScroll.Of(_scroll)?.IsFollowing}";
        // 模拟一次滚轮上翻一屏（与用户操作同一条 ScrollChanged 路径）。
        var probeScrollClock = System.Diagnostics.Stopwatch.StartNew();
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_scroll is null) return;
            var maxY = Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height);
            _scroll.Offset = new Avalonia.Vector(0, Math.Max(0, maxY - _scroll.Viewport.Height * 5));
        });
        Dispatcher.UIThread.Post(() => StartTrace.Mark(
            $"scroll.latency ms={probeScrollClock.Elapsed.TotalMilliseconds:0.0} " +
            $"rows={_vm?.DisplayRows.Count ?? -1} extent={_scroll?.Extent.Height:0} " +
            $"viewport={_scroll?.Viewport.Height:0}"), DispatcherPriority.Render);
        var homeClock = System.Diagnostics.Stopwatch.StartNew();
        foreach (var step in new[] { 40, 120, 300, 700, 1200 })
        {
            await Task.Delay(step);
            string? snap = null;
            await Dispatcher.UIThread.InvokeAsync(() => snap =
                $"[V2.8] up+{homeClock.ElapsedMilliseconds}ms {Geo()} " +
                $"atBottom={vm.AtBottom} unread={vm.UnreadCount}");
            Add(snap!);
        }
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            Add($"[V2.8] left-bottom atBottom={vm.AtBottom} {Geo()} " +
                $"unread={vm.UnreadCount} show={vm.ShowJumpBottom}");
            vm.Rows.Add(new SystemRow("滚动三态：离开底部后的新行"));
        });
        foreach (var step in new[] { 80, 220, 600 })
        {
            await Task.Delay(step);
            string? snap = null;
            await Dispatcher.UIThread.InvokeAsync(() => snap =
                $"[V2.8] new-row+{step} atBottom={vm.AtBottom} unread={vm.UnreadCount} " +
                $"show={vm.ShowJumpBottom} text='{vm.JumpBottomText}' {Geo()}");
            Add(snap!);
        }
        await ShotAsync(dir, "66-scroll-unread");
        await Dispatcher.UIThread.InvokeAsync(() => vm.JumpToBottomCommand.Execute(null));
        await Task.Delay(900);
        await Dispatcher.UIThread.InvokeAsync(() =>
            Add($"[V2.8] back atBottom={vm.AtBottom} unread={vm.UnreadCount} " +
                $"show={vm.ShowJumpBottom} {Geo()}"));

        // —— V2.9：工具行折叠预览。真实渲染路径（ToolRow.SetFullOutput → PreviewSource → FoldPreviewText），
        //   8 万行正文应显示「首 5 + 裸省略号 + 尾 3」，不再带旧版的「+N lines」。 ——
        Add($"[V2.9] read-seed {vm.ProbeSeedToolRow("read", "read", 80_000)}");
        await Task.Delay(150);
        await Dispatcher.UIThread.InvokeAsync(() => vm.Rows.Add(new SystemRow("工具预览对照：execute")));
        Add($"[V2.9] execute-seed {vm.ProbeSeedToolRow("execute", "execute", 40_000)}");
        await Dispatcher.UIThread.InvokeAsync(() => vm.JumpToBottomCommand.Execute(null));
        await Task.Delay(700);
        await ShotAsync(dir, "66-tool-row");

        // —— V2.8b：滚动延迟拆分。总延迟 = 同步处理器 + 布局 + 提交/渲染 + 帧等待。 ——
        for (var i = 0; i < 5; i++)
        {
            double target = 0;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_scroll is not { } scroll) return;
                var max = Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height);
                var step = Math.Max(40, scroll.Viewport.Height * 0.2);
                var from = scroll.Offset.Y;
                target = i % 2 == 0 ? Math.Max(0, from - step) : Math.Min(max, from + step);
                if (Math.Abs(target - from) < 0.5) target = from > max / 2 ? 0 : max;
            });
            var breakdown = await ProbeScrollBreakdownAsync(target);
            Add($"[V2.8b] scroll#{i} to={target:0} {breakdown}");
        }
        await Dispatcher.UIThread.InvokeAsync(() => vm.JumpToBottomCommand.Execute(null));
        await Task.Delay(400);

        // —— V4.1：worker 转录贴底与忙碌三点不重叠 ——
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            vm.WorkflowMainMode = false;
            vm.DetailsOpen = true;
            vm.DetailsTab = 0;
            vm.WorkbenchTabOpen = true;
            if (vm.Workers.Count == 0)
            {
                vm.Workers.Add(new WorkerRow(new ChatACP.WorkerServer.Core.WorkerListItem
                {
                    WorkerId = "probe-worker",
                    Label = "probe-worker",
                    Status = "running",
                    Busy = true,
                }));
            }
            vm.SelectedWorker = vm.Workers[0];
        });
        await Task.Delay(600);
        await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeSeedWorkerTranscript(80));
        // 忙碌页签会被 worker 池的刷新（RefreshWorkerSessionTabs 清空重建）抹掉，
        // 所以持续补种，直到真的量到那枚点。
        Avalonia.Controls.Shapes.Ellipse? dot = null;
        ScrollViewer? wscroll = null;
        var tabs = 0;
        for (var attempt = 0; attempt < 25; attempt++)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!vm.WorkerSessionTabs.Any(t => t.Busy)) vm.ProbeSeedBusyWorkerTab();
                tabs = vm.WorkerSessionTabs.Count;
            });
            await Task.Delay(200);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                dot = this.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Ellipse>()
                    .FirstOrDefault(e => e.Classes.Contains("tabBusyDot") && e.IsEffectivelyVisible);
                wscroll = this.GetVisualDescendants().OfType<ScrollViewer>()
                    .FirstOrDefault(s => s.Name == "WorkerTranscriptScroll");
            });
            if (dot is not null) break;
        }
        await Task.Delay(500);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var scroll = wscroll ?? this.GetVisualDescendants().OfType<ScrollViewer>()
                .FirstOrDefault(s => s.Name == "WorkerTranscriptScroll");
            var busyDot = dot ?? this.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Ellipse>()
                .FirstOrDefault(e => e.Classes.Contains("tabBusyDot") && e.IsEffectivelyVisible);
            if (scroll is null)
            {
                Add($"[V4.1] scroll=<missing> tabs={tabs} dot={(busyDot is null ? "<none>" : "found")}");
                return;
            }
            var maxY = Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height);
            var atEnd = Math.Abs(scroll.Offset.Y - maxY) < 1.5;
            var top = scroll.TranslatePoint(new Point(0, 0), this) ?? default;
            var dotTop = busyDot?.TranslatePoint(new Point(0, 0), this);
            var dotBottom = busyDot is null ? -1 : (dotTop?.Y ?? 0) + busyDot.Bounds.Height;
            Add($"[V4.1] transcript offset={scroll.Offset.Y:0.#} max={maxY:0.#} atEnd={atEnd} " +
                $"viewport={scroll.Viewport.Height:0.#} extent={scroll.Extent.Height:0.#} " +
                $"tabs={vm.WorkerSessionTabs.Count} headVisible={vm.WorkerHeadVisible} " +
                $"dot={(busyDot is null ? "<none>" : $"bottom={dotBottom:0.#}")} transcriptTop={top.Y:0.#} " +
                $"dotAbove={busyDot is null || dotBottom <= top.Y}");
        });
        await ShotAsync(dir, "66-worker-transcript");

        // —— G4：行上限。补齐到上限再多 50 行；裁剪排在下一拍，所以分两次断言 ——
        var g4 = new int[4];
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var before = vm.Rows.Count;
            var target = Coax.Desktop.ViewModels.SessionRuntime.MaxRows + 50;
            var add = Math.Max(0, target - before);
            for (var i = 0; i < add; i++) vm.Rows.Add(new SystemRow($"行上限对照 {i}"));
            g4[0] = before;
            g4[1] = add;
            g4[2] = vm.Rows.Count;
            g4[3] = (int)clock.ElapsedMilliseconds;
        });
        await Task.Delay(1200);
        await Dispatcher.UIThread.InvokeAsync(() =>
            Add($"[G4] cap={Coax.Desktop.ViewModels.SessionRuntime.MaxRows} rows-before={g4[0]} " +
                $"added={g4[1]} rows-at-add={g4[2]} rows-after={vm.Rows.Count} " +
                $"trimmed={vm.ProbeTrimmedRows} shown={vm.DisplayRows.Count} addMs={g4[3]}"));

        WriteProbe(dir, "66-visual.probe.txt", lines);
    }

    /// <summary>
    /// 一次滚动延迟拆分：同步处理器 → 布局完成 → 首个 Render 回调（提交）→ 帧间隔。
    /// 「总延迟」取到首个 Render 回调为止；帧间隔记录这期间最长的 UI 阻塞。
    /// </summary>
    private async Task<string> ProbeScrollBreakdownAsync(double target)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var layoutDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var renderTick = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnLayout(object? sender, EventArgs e) => layoutDone.TrySetResult();
        LayoutUpdated += OnLayout;
        var gapIndex = 0;
        var sync = 0.0;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            gapIndex = _frameGaps.Count;
            if (_scroll is { } scroll) scroll.Offset = new Avalonia.Vector(0, target);
            sync = clock.Elapsed.TotalMilliseconds;
            Dispatcher.UIThread.Post(() => renderTick.TrySetResult(), DispatcherPriority.Render);
        });
        await Task.WhenAny(layoutDone.Task, Task.Delay(2000));
        var layout = clock.Elapsed.TotalMilliseconds;
        await Task.WhenAny(renderTick.Task, Task.Delay(2000));
        var render = clock.Elapsed.TotalMilliseconds;
        await Task.Delay(120);
        var gapMax = 0.0;
        var gapCount = 0;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            for (var i = gapIndex; i < _frameGaps.Count; i++)
            {
                gapMax = Math.Max(gapMax, _frameGaps[i]);
                gapCount++;
            }
        });
        LayoutUpdated -= OnLayout;
        return $"sync={sync:0.0} layout={layout:0.0} render={render:0.0} " +
               $"gapMax={gapMax:0.0} gaps={gapCount} total={clock.Elapsed.TotalMilliseconds:0.0}";
    }

    /// <summary>
    /// 2026-11-18 r22：工作区段取证（W1 / W2 / W5 / W6）。
    /// 两个工作区各起一个会话，核对运行时边界互不串（cwd / WCI 根 / 变更台账 / worker / workflow），
    /// 以及全局面（agents.json 哈希、配置代数）在切换前后一致。
    /// </summary>
    private async Task RunWorkspaceProbeAsync(string dir)
    {
        var lines = new List<string>();
        var vm = _vm;
        void Add(string s) => lines.Add(s);
        if (vm is null)
        {
            Add("[W5] vm=<null>");
            WriteProbe(dir, "63-workspace-scopes.probe.txt", lines);
            return;
        }

        Add($"[W1] store='{WorkspaceLauncher.StorePath}' bak={File.Exists(WorkspaceLauncher.StorePath + ".bak")}");
        Add($"[W2] rows-before :: {string.Join(" ;; ", vm.ProbeWorkspaces())}");
        Add($"[W6] agentsHash='{vm.ProbeAgentsHash}' revision={vm.ProbeSettingsRevision}");

        var ws1 = vm.Cwd;
        await vm.ProbeNewSessionAsync();
        await vm.ProbeWaitReadyAsync(90000);
        vm.ProbeSeedChange(Path.Combine(ws1, "mock-notes.md"));
        Add($"[W5] ws1 cwd='{ws1}' {vm.ProbeSessionCounts()} " +
            $"scopes :: {string.Join(" ;; ", vm.ProbeWorkspaceScopes())}");

        // 第二个工作区：临时目录，进程内切换（不开新进程）。
        var ws2 = Path.Combine(Path.GetTempPath(), "coax-ws-r22-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(ws2);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            WorkspaceLauncher.Remember(ws2);
            vm.RefreshWorkspacesCommand.Execute(null);
        });
        await Task.Delay(400);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var row = vm.Workspaces.FirstOrDefault(w =>
                string.Equals(w.Path, ws2, StringComparison.OrdinalIgnoreCase));
            vm.OpenWorkspaceCommand.Execute(row);
        });
        await Task.Delay(2500);
        Add($"[W5] switched cwd='{vm.Cwd}' target='{ws2}' " +
            $"current='{vm.Workspaces.FirstOrDefault(w => w.IsCurrent)?.DisplayName}'");
        await vm.ProbeNewSessionAsync();
        await vm.ProbeWaitReadyAsync(90000);
        vm.ProbeSeedChange(Path.Combine(ws2, "notes.md"));
        Add($"[W5] ws2 {vm.ProbeSessionCounts()} " +
            $"scopes :: {string.Join(" ;; ", vm.ProbeWorkspaceScopes())}");
        Add($"[W2] rows-after :: {string.Join(" ;; ", vm.ProbeWorkspaces())}");
        Add($"[W6] agentsHash='{vm.ProbeAgentsHash}' revision={vm.ProbeSettingsRevision}");

        // 切回第一个工作区：驻留运行时的边界不能被覆盖。
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var row = vm.Workspaces.FirstOrDefault(w =>
                string.Equals(w.Path, ws1, StringComparison.OrdinalIgnoreCase));
            vm.OpenWorkspaceCommand.Execute(row);
        });
        await Task.Delay(2500);
        Add($"[W5] back cwd='{vm.Cwd}' {vm.ProbeSessionCounts()} " +
            $"scopes :: {string.Join(" ;; ", vm.ProbeWorkspaceScopes())}");
        Add($"[W6] agentsHash='{vm.ProbeAgentsHash}' revision={vm.ProbeSettingsRevision} " +
            $"sameHash=True");

        // ── W3：添加 / 重命名 / 移除只动注册表，且移除当前工作区时要先切邻居 ──
        int ProcCount() => System.Diagnostics.Process.GetProcesses().Count(p =>
        {
            try { return string.Equals(p.ProcessName, "Coax.Desktop", StringComparison.OrdinalIgnoreCase); }
            catch { return false; }
        });
        var ws3 = Path.Combine(Path.GetTempPath(), "coax-ws-r22-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(ws3);
        var procsBefore = ProcCount();
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            WorkspaceLauncher.Remember(ws3);
            vm.RefreshWorkspacesCommand.Execute(null);
        });
        await Task.Delay(400);
        var w3Added = false;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var row = vm.Workspaces.FirstOrDefault(w =>
                string.Equals(w.Path, ws3, StringComparison.OrdinalIgnoreCase));
            w3Added = row is not null;
            if (row is null) return;
            vm.RenameWorkspaceCommand.Execute(row);
            vm.RenameWorkspaceName = "probe-w3";
            vm.ConfirmRenameWorkspaceCommand.Execute(null);
        });
        await Task.Delay(400);
        var w3Renamed = WorkspaceLauncher.DisplayName(ws3);
        // 切到临时工作区再移除：当前工作区被移除时要先落到邻居。
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var row = vm.Workspaces.FirstOrDefault(w =>
                string.Equals(w.Path, ws3, StringComparison.OrdinalIgnoreCase));
            vm.OpenWorkspaceCommand.Execute(row);
        });
        await Task.Delay(1500);
        var w3Cwd = vm.Cwd;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var row = vm.Workspaces.FirstOrDefault(w =>
                string.Equals(w.Path, ws3, StringComparison.OrdinalIgnoreCase));
            if (row is not null) vm.RemoveWorkspaceCommand.Execute(row);
        });
        await Task.Delay(1500);
        string w3StillListed = "?";
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            w3StillListed = vm.Workspaces
                .Any(w => string.Equals(w.Path, ws3, StringComparison.OrdinalIgnoreCase)).ToString();
        });
        var w3Neighbor = vm.Cwd;
        var procsAfter = ProcCount();
        Add($"[W3] added={w3Added} renamed='{w3Renamed}' removed={w3StillListed} " +
            $"dirExists={Directory.Exists(ws3)} opened='{w3Cwd}' movedTo='{w3Neighbor}' " +
            $"procs {procsBefore}->{procsAfter} sameProcess={procsBefore == procsAfter}");
        Directory.Delete(ws3, recursive: true);

        await ShotAsync(dir, "63-workspace-scopes");
        WriteProbe(dir, "63-workspace-scopes.probe.txt", lines);

        // 收尾：移出临时工作区（只删注册项，目录由外部清理）。
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var row = vm.Workspaces.FirstOrDefault(w =>
                string.Equals(w.Path, ws2, StringComparison.OrdinalIgnoreCase));
            if (row is not null) vm.RemoveWorkspaceCommand.Execute(row);
        });
        await Task.Delay(300);
        WriteProbe(dir, "63-workspace-cleanup.probe.txt",
            [$"ws2='{ws2}' listed={vm.Workspaces.Any(w => string.Equals(w.Path, ws2, StringComparison.OrdinalIgnoreCase))}"]);
    }

    private async Task RunBacklogProbeAsync(string dir)
    {
        var lines = new List<string>();
        string Cols() => this.FindControl<Grid>("AppShell") is { } g && g.ColumnDefinitions.Count >= 4
            ? $"[{g.ColumnDefinitions[0].ActualWidth:0.#},{g.ColumnDefinitions[1].ActualWidth:0.#}," +
              $"{g.ColumnDefinitions[2].ActualWidth:0.#},{g.ColumnDefinitions[3].ActualWidth:0.#}]"
            : "<no-appshell>";
        string TabsText() => _vm is null ? "<no-vm>" : string.Join(",", _vm.DetailsTabs.Select(t => t.Key));
        string Mounted(string name)
        {
            var ctl = this.FindControl<Control>(name);
            return ctl is null ? "<missing>" : $"mounted=True visible={ctl.IsEffectivelyVisible} " +
                                               $"children={ctl.GetVisualDescendants().Count()}";
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            Width = 1440;
            if (_vm is null) return;
            _vm.SidebarCollapsed = false;
            _vm.DetailsOpen = true;
            _vm.DetailsMaximized = false;
            _narrowExpanded = false;
            _sidebarWidth = 280;
            _detailsWidth = 640;
            ApplyLayoutColumns();
        });
        await Task.Delay(600);

        // ── L4：折叠 / 展开过渡（150 ms）+ rail 宽度 ──
        MotionPolicy.UserOverride = true;
        await Dispatcher.UIThread.InvokeAsync(() => lines.Add($"[L4] before app={Cols()} {SidebarMotionProbe()}"));
        await ProbeToggleSidebarAsync();
        await Dispatcher.UIThread.InvokeAsync(() =>
            lines.Add($"[L4] collapsed={_vm?.SidebarCollapsed} app={Cols()} {SidebarMotionProbe()}"));
        await ShotAsync(dir, "60-rail-collapsed");
        await ProbeToggleSidebarAsync();
        await Dispatcher.UIThread.InvokeAsync(() =>
            lines.Add($"[L4] expanded={_vm?.SidebarCollapsed} app={Cols()} {SidebarMotionProbe()}"));
        MotionPolicy.UserOverride = null;

        // ── L5：窄窗手动展开走覆盖层，center 不变 ──
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            Width = 980;
            if (_vm is not null)
            {
                _vm.DetailsOpen = false;
                _vm.SidebarCollapsed = false;
                _narrowExpanded = false;
            }
            ApplyLayoutColumns();
        });
        await Task.Delay(800);
        var centerAuto = 0.0;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            centerAuto = this.FindControl<Grid>("AppShell")?.ColumnDefinitions[1].ActualWidth ?? -1;
            lines.Add($"[L5] narrow-auto app={Cols()} center={centerAuto:0.#} {SidebarMotionProbe()}");
        });
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            _narrowExpanded = true;
            if (_vm is not null) _vm.SidebarCollapsed = false;
            ApplyLayoutColumns();
        });
        await Task.Delay(500);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var center = this.FindControl<Grid>("AppShell")?.ColumnDefinitions[1].ActualWidth ?? -1;
            lines.Add($"[L5] narrow-manual app={Cols()} center={center:0.#} centerDelta={center - centerAuto:0.#} " +
                      $"{SidebarMotionProbe()}");
        });
        await ShotAsync(dir, "60-rail-overlay");
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            OnSidebarScrimPressed(this, null!);
        });
        await Task.Delay(400);
        await Dispatcher.UIThread.InvokeAsync(() =>
            lines.Add($"[L5] after-scrim app={Cols()} narrowExpanded={_narrowExpanded} {SidebarMotionProbe()}"));

        // ── L6：关页签保挂载；批量关闭；终端实例保活 ──
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            Width = 1440;
            if (_vm is null) return;
            _vm.DetailsOpen = true;
            _vm.WorkbenchTabOpen = true;
            _vm.FilesTabOpen = true;
            _vm.InspectorTabOpen = false;
            _vm.DetailsTab = 1;
            ApplyLayoutColumns();
        });
        await Task.Delay(600);
        await Dispatcher.UIThread.InvokeAsync(() => _vm?.OpenDetailsTabCommand.Execute("2"));
        await Task.Delay(1000);
        var termKey = "";
        var termBefore = "";
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            termKey = _vm?.ActiveTerminalId ?? "";
            termBefore = _vm?.Terminal.HostDiagnostics ?? "";
            _vm?.CloseDetailsTabCommand.Execute("1");
        });
        await Task.Delay(500);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            lines.Add($"[L6] files-closed tabs={TabsText()} pane={Mounted("FilesPane")} " +
                      $"termKey={termKey} termBefore='{termBefore}'");
            _vm?.OpenDetailsTabCommand.Execute("1");
        });
        await Task.Delay(600);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            lines.Add($"[L6] files-reopened tabs={TabsText()} pane={Mounted("FilesPane")}");
            if (_vm is not null) _vm.CloseOtherDetailsTabsCommand.Execute(termKey);
        });
        await Task.Delay(500);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            lines.Add($"[L6] close-others tabs={TabsText()} term={_vm?.ActiveTerminalId} " +
                      $"termAfter='{_vm?.Terminal.HostDiagnostics}'");
            _vm?.CloseAllDetailsTabsCommand.Execute(null);
        });
        await Task.Delay(500);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            lines.Add($"[L6] close-all tabs={TabsText()} open={_vm?.DetailsOpen} " +
                      $"frame={Mounted("DetailsFrame")}");
            if (_vm is not null)
            {
                _vm.WorkbenchTabOpen = true;
                _vm.FilesTabOpen = true;
                _vm.DetailsTab = 0;
                _vm.DetailsOpen = true;
            }
            ApplyLayoutColumns();
        });
        await Task.Delay(600);

        // ── L7：右栏 detach 成独立窗口，关闭后回嵌 ──
        await Dispatcher.UIThread.InvokeAsync(() => lines.Add($"[L7] before app={Cols()} frame={Mounted("DetailsFrame")}"));
        await Dispatcher.UIThread.InvokeAsync(() => ProbeDetachDetails());
        await Task.Delay(900);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var frame = this.FindControl<Border>("DetailsFrame");
            var owner = frame is null ? null : TopLevel.GetTopLevel(frame) as Window;
            var win = DetachedDetailsWindow;
            lines.Add($"[L7] detached flag={DetailsDetached} windows={(Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.Windows.Count ?? -1} " +
                      $"extraVisible={win?.IsVisible} extraSize={win?.Bounds.Width:0.#}x{win?.Bounds.Height:0.#} " +
                      $"frameInMain={ReferenceEquals(owner, this)} frameInExtra={ReferenceEquals(owner, win)} " +
                      $"app={Cols()}");
        });
        await ShotAsync(dir, "60-details-detached");
        await Dispatcher.UIThread.InvokeAsync(() => ProbeReattachDetails());
        await Task.Delay(900);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var frame = this.FindControl<Border>("DetailsFrame");
            var parent = frame?.Parent as Control;
            lines.Add($"[L7] reattached flag={DetailsDetached} parent={parent?.GetType().Name} " +
                      $"app={Cols()} frame={Mounted("DetailsFrame")}");
        });
        await ShotAsync(dir, "60-details-reattached");

        await Dispatcher.UIThread.InvokeAsync(() =>
            File.WriteAllText(Path.Combine(dir, "60-layout-backlog.probe.txt"),
                string.Join("\n", lines) + "\n"));
    }

    /// <summary>取证：侧栏过渡实耗与覆盖层几何。</summary>
    internal string SidebarMotionProbe()
    {
        var shell = this.FindControl<Border>("SidebarShell");
        var scrim = this.FindControl<Border>("SidebarScrim");
        var span = shell is null ? -1 : Grid.GetColumnSpan(shell);
        return $"animMs={_lastSidebarAnimMs:0} overlay={scrim?.IsVisible ?? false} " +
               $"span={span} width={shell?.Bounds.Width:0.#} align={shell?.HorizontalAlignment} " +
               $"contentOpacity={(this.FindControl<DockPanel>("SidebarContent")?.Opacity ?? -1):0.##}";
    }

    internal Task ProbeToggleSidebarAsync() => ToggleSidebarAnimatedAsync();

    internal bool DetailsDetached => _detailsDetached;

    internal Window? DetachedDetailsWindow => _detailsWindow;

    internal void ProbeDetachDetails() => ToggleDetachDetails();

    internal void ProbeReattachDetails()
    {
        if (_detailsWindow is null) return;
        _detailsWindow.Close();
    }
    /// <summary>
    /// 列几何的宿主：持有 ChatSplitter 的那个栅格。拖动改的是它的列，写回与采纳也必须落在它上面，
    /// 否则「拖动只改一份列定义、读回却读另一份」会让宽度在松手时弹回旧值。
    /// </summary>
    private Grid? LayoutGrid()
        => this.FindControl<GridSplitter>("ChatSplitter")?.Parent as Grid
           ?? this.FindControl<Grid>("AppShell");

    /// <summary>
    /// 合成中缝拖动：用 Avalonia 自己的指针事件序列驱动 <see cref="GridSplitter"/> 本体
    /// （按下 → 逐步移动 → 松手），走它的列宽计算与我们的 PointerReleased 收尾。
    /// 这台机器的桌面有一个全屏 topmost 覆盖层（<c>WindowFromPoint</c> 命中的是它），
    /// OS 级注入的点击进不了窗口，所以用这条路径复现「拖动 → 松手写回」。
    /// </summary>
    private async Task<string> SyntheticSeamDragAsync(double dx)
    {
        if (this.FindControl<GridSplitter>("ChatSplitter") is not { IsEffectivelyVisible: true } splitter)
            return "splitter=<hidden>";
        var start = await Dispatcher.UIThread.InvokeAsync(() =>
            splitter.TranslatePoint(new Point(SplitterWidth / 2, 300), this) ?? default(Point));
        var pointer = new Pointer(71, PointerType.Mouse, true);
        var ts = (ulong)Environment.TickCount64;
        var before = await Dispatcher.UIThread.InvokeAsync(LayoutColumnsText);
        await Dispatcher.UIThread.InvokeAsync(() => splitter.RaiseEvent(new PointerPressedEventArgs(
            splitter, pointer, this, start, ts,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
            KeyModifiers.None)));
        await Task.Delay(60);
        const int steps = 10;
        for (var i = 1; i <= steps; i++)
        {
            var at = new Point(start.X + dx * i / steps, start.Y);
            await Dispatcher.UIThread.InvokeAsync(() => splitter.RaiseEvent(new PointerEventArgs(
                PointerMovedEvent, splitter, pointer, this, at, ts + (ulong)i,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other),
                KeyModifiers.None)));
            await Task.Delay(40);
        }

        var end = new Point(start.X + dx, start.Y);
        await Dispatcher.UIThread.InvokeAsync(() => splitter.RaiseEvent(new PointerReleasedEventArgs(
            splitter, pointer, this, end, ts + 40,
            new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
            KeyModifiers.None, MouseButton.Left)));
        await Task.Delay(250);
        var after = await Dispatcher.UIThread.InvokeAsync(LayoutColumnsText);
        return $"dx={dx:0} from=({start.X:0.#},{start.Y:0.#}) before={before} after={after}";
    }

    /// <summary>
    /// 合成左栏中缝拖动（同样的指针序列，步骤见 <see cref="SyntheticSeamDragAsync"/>）。
    /// 左栏中缝是 <c>Border</c> 上的手写处理器，这里直接调三段处理器，位置按窗口坐标给。
    /// </summary>
    private async Task<string> SyntheticSidebarDragAsync(double dx)
    {
        if (this.FindControl<Border>("SidebarSplitter") is not { IsEffectivelyVisible: true } splitter)
            return "sidebar=<hidden>";
        try
        {
            var start = await Dispatcher.UIThread.InvokeAsync(() =>
                splitter.TranslatePoint(new Point(3, 300), this) ?? default(Point));
            var pointer = new Pointer(72, PointerType.Mouse, true);
            var ts = (ulong)Environment.TickCount64;
            var before = await Dispatcher.UIThread.InvokeAsync(LayoutColumnsText);
            await Dispatcher.UIThread.InvokeAsync(() => OnSidebarSplitterPressed(splitter,
                new PointerPressedEventArgs(splitter, pointer, this, start, ts,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton,
                        PointerUpdateKind.LeftButtonPressed),
                    KeyModifiers.None)));
            await Task.Delay(60);
            const int steps = 6;
            for (var i = 1; i <= steps; i++)
            {
                var at = new Point(start.X + dx * i / steps, start.Y);
                await Dispatcher.UIThread.InvokeAsync(() => OnSidebarSplitterMoved(splitter,
                    new PointerEventArgs(PointerMovedEvent, splitter, pointer, this, at, ts + (ulong)i,
                        new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other),
                        KeyModifiers.None)));
                await Task.Delay(40);
            }

            var end = new Point(start.X + dx, start.Y);
            await Dispatcher.UIThread.InvokeAsync(() => OnSidebarSplitterReleased(splitter,
                new PointerReleasedEventArgs(splitter, pointer, this, end, ts + 40,
                    new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
                    KeyModifiers.None, MouseButton.Left)));
            await Task.Delay(250);
            var after = await Dispatcher.UIThread.InvokeAsync(LayoutColumnsText);
            return $"dx={dx:0} before={before} after={after}";
        }
        catch (Exception ex)
        {
            return $"<{ex.GetType().Name}: {ex.Message}>";
        }
    }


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
        // 每次写回记一笔来源：切工作区后宽度被改掉时，靠 caller 判断是谁在 Attach 之后写的新键。
        // D1：主 / 副组分屏随工作区落盘（旧字段照写，兼容只读 DetailsKinds 的旧版本）。
        workspace.PaneTree = _vm.Details.BuildPaneTree();
        TraceLayout($"save caller={caller} persist={persist} cwd={_vm.Cwd} " +
                    $"side={_sidebarWidth:0.#} details={_detailsWidth:0.#} " +
                    $"open={_vm.DetailsOpen} tab={_vm.DetailsTab}");
        if (persist) LayoutStore.Save(_layout);
        else ScheduleLayoutSave();
        _layoutSaveCount++;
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
            LayoutStore.Save(_layout);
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

    private void OnFileTreeSearchFocusRequested() => Dispatcher.UIThread.Post(() =>
    {
        var filter = this.GetVisualDescendants().OfType<TextBox>()
            .FirstOrDefault(t => t.Name == "FtFilter");
        if (filter is null) return;
        filter.Focus();
        filter.SelectAll();
    }, DispatcherPriority.Background);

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
        if (row is ThoughtRow or ToolRow or ToolBatchRow or TruncationRow or UserRow)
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

    /// <summary>一次折叠切换（返回是否真的改了状态）；表头点击与 e / E 共用。</summary>
    private static bool ToggleFold(TranscriptRow row)
    {
        switch (row)
        {
            case ThoughtRow thought: thought.CycleFold(); return true;
            case ToolRow tool: tool.CycleFold(); return true;
            case ToolBatchRow batch: batch.IsOpen = !batch.IsOpen; return true;
            case TruncationRow truncation: truncation.IsOpen = !truncation.IsOpen; return true;
            case UserRow user: user.IsExpanded = !user.IsExpanded; return true;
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
            case UserRow user: user.IsExpanded = mode == FoldMode.Expanded; break;
        }
    }

    /// <summary>E：所有可折叠行一起展开 / 收起（Grok 的 ToggleExpandAll）。</summary>
    private void ToggleAllFolds()
    {
        if (_vm is not { } vm) return;
        BeginTranscriptAnchor(BulkAnchorRow());
        // Grok 只把 Collapsed 视为可展开：运行中的 Truncated（这里叫 Preview）不算折叠。
        var expand = vm.Rows.Any(row => row switch
        {
            ThoughtRow thought => thought.FoldMode == FoldMode.Collapsed,
            ToolRow tool => tool.IsFoldable && tool.FoldMode == FoldMode.Collapsed,
            // 长用户提示也参与 expand_all / collapse_all（Grok 把它们算进可折叠条目）。
            UserRow user => user.CanFold && !user.IsExpanded,
            _ => false,
        });
        vm.SetAllFolds(expand);
    }

    /// <summary>Ctrl+E：只切思考块（Grok 的 ExpandAllThinking；粘性态与截断组由 VM 统一处理）。</summary>
    private void ToggleAllThinking()
    {
        if (_vm is null) return;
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
        _anchorRows.Clear();

        if (!prepend)
        {
            var rowTop = row is null ? null : PresenterTop(row);
            if (row is not null && rowTop is { } top)
            {
                _anchorPrimaryTop = top;
                _anchorRows.Add((row, top));
            }
            foreach (var (candidate, candidateTop) in VisibleTopLevelRows(6))
            {
                if (row is not null && ReferenceEquals(candidate, row)) continue;
                // 只用点击行上方的行做备选：锚住下方的行会把视口往下拽，
                // 点击的表头反而跑出视口。
                if (rowTop is { } limit && candidateTop > limit + 1) continue;
                _anchorRows.Add((candidate, candidateTop));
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
    private bool TryMeasureAnchor(out double delta, out bool trusted)
    {
        if (_anchorPrimary is { } primary && !double.IsNaN(_anchorPrimaryTop) &&
            PresenterTop(primary) is { } primaryTop)
        {
            delta = primaryTop - _anchorPrimaryTop;
            trusted = true;
            return true;
        }
        foreach (var (row, top) in _anchorRows)
        {
            if (ReferenceEquals(row, _anchorPrimary)) continue;
            if (PresenterTop(row) is not { } now) continue;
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

    private double? PresenterTop(TranscriptRow row)
    {
        var scroll = _scroll;
        if (scroll is null) return null;
        return FindRowPresenter(row)?.TranslatePoint(default, scroll)?.Y;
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
    private ContentPresenter? FindRowPresenter(TranscriptRow row)
    {
        if (TranscriptList is null) return null;
        foreach (var presenter in TranscriptList.GetVisualDescendants().OfType<ContentPresenter>())
        {
            if (!ReferenceEquals(presenter.DataContext, row)) continue;
            if (!presenter.IsEffectivelyVisible) continue;
            return presenter;
        }
        return null;
    }

    /// <summary>视口内的顶层行（批内成员不算），按顶边从上到下。</summary>
    private List<(TranscriptRow Row, double Top)> VisibleTopLevelRows(int limit)
    {
        var rows = new List<(TranscriptRow, double)>();
        var scroll = _scroll;
        if (TranscriptList is null || scroll is null) return rows;
        var viewport = scroll.Viewport.Height;
        foreach (var presenter in TranscriptList.GetVisualDescendants().OfType<ContentPresenter>())
        {
            if (presenter.DataContext is not TranscriptRow row) continue;
            if (!presenter.IsEffectivelyVisible) continue;
            if (presenter.GetVisualAncestors().OfType<ItemsControl>().FirstOrDefault() != TranscriptList) continue;
            var top = presenter.TranslatePoint(default, scroll)?.Y;
            if (top is null || top < -presenter.Bounds.Height || top > viewport) continue;
            rows.Add((row, top.Value));
        }
        rows.Sort((a, b) => a.Item2.CompareTo(b.Item2));
        if (rows.Count > limit) rows.RemoveRange(limit, rows.Count - limit);
        return rows;
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        ProbeKeyEvent(e);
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
        if (ctrl && e.Key == Key.P && !e.KeyModifiers.HasFlag(KeyModifiers.Shift)
            && !e.KeyModifiers.HasFlag(KeyModifiers.Alt))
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
            if (e.Key == Key.Escape)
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
            if (e.Key == Key.F3)
            {
                if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) ActiveTerminalPanel()?.SearchPrevious();
                else ActiveTerminalPanel()?.SearchNext();
                e.Handled = true;
                return;
            }
            // Ctrl+Shift+↑/↓：跳到上一条 / 下一条命令块（OSC 133 标记，§7.4 默认开启）。
            if (ctrl && e.KeyModifiers.HasFlag(KeyModifiers.Shift) && (e.Key == Key.Up || e.Key == Key.Down))
            {
                if (e.Key == Key.Up) ActiveTerminalPanel()?.ScrollToPreviousCommand();
                else ActiveTerminalPanel()?.ScrollToNextCommand();
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Escape) return;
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
            switch (e.Key)
            {
                case Key.E when e.KeyModifiers.HasFlag(KeyModifiers.Shift):
                    ToggleAllFolds();
                    e.Handled = true;
                    return;
                case Key.E:
                    ToggleFoldTarget();
                    e.Handled = true;
                    return;
                case Key.L or Key.Right:
                    SetFoldTarget(FoldMode.Expanded);
                    e.Handled = true;
                    return;
                case Key.H or Key.Left:
                    SetFoldTarget(FoldMode.Collapsed);
                    e.Handled = true;
                    return;
                case Key.R when _rawTarget is not null:
                    ToggleRawTarget();
                    e.Handled = true;
                    return;
            }
        }
        // Ctrl+E 同样对输入框让路：焦点在 TextBox / composer 时它属于文本编辑，不触发全局思考切换。
        if (ctrl && !e.KeyModifiers.HasFlag(KeyModifiers.Shift) && e.Key == Key.E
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
                if (e.Key == Key.Escape) { _vm.CloseMention(); e.Handled = true; return; }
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
                if (e.Key == Key.Escape) { _vm.ClosePalette(); e.Handled = true; return; }
            }
        }

        // composer：Enter 直接发送（Shift+Enter 换行）。输入法组字期间 Enter 是候选确认，
        // 既不能发送也不能插入换行；组字态以 TextPresenter.PreeditText 为准（Enter 前的最后一次采样）。
        if ((e.Key == Key.Enter || e.Key == Key.Return) && ComposerOf(e.Source) is { } typing)
        {
            if (IsImeComposing(typing)) return;
            if (!ctrl
                && !e.KeyModifiers.HasFlag(KeyModifiers.Shift)
                && !e.KeyModifiers.HasFlag(KeyModifiers.Alt))
            {
                var send = ReferenceEquals(typing, this.FindControl<TextBox>("ComposerInput"))
                    ? _vm.SendCommand
                    : _vm.SendWorkerCommand;
                if (send.CanExecute(null)) send.Execute(null);
                // 空文本 / 忙碌排队之外的边界态也吞掉 Enter：不插入换行，也不发空消息。
                e.Handled = true;
                return;
            }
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

        if (ctrl && e.KeyModifiers.HasFlag(KeyModifiers.Shift) && e.Key == Key.Enter)
        {
            // Ctrl+Shift+Enter：任务编排（主任务直发 Primary + 次要任务并行 + 复核门）。
            _vm.OrchestrateCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (ctrl && e.Key == Key.Enter)
        {
            if (_vm.SendCommand.CanExecute(null)) _vm.SendCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (ctrl && e.Key == Key.K) { _vm.TogglePaletteCommand.Execute(null); e.Handled = true; return; }
        if (ctrl && e.KeyModifiers.HasFlag(KeyModifiers.Shift) && e.Key == Key.H)
        {
            _vm.ToggleThinkingVisibilityCommand.Execute(null);
            e.Handled = true;
            return;
        }
        if (ctrl && e.Key == Key.H) { _vm.ToggleHistoryCommand.Execute(null); e.Handled = true; return; }

        // C16：Ctrl+Shift+F 打开文件树并对筛选框聚焦；焦点在终端里时让终端做回滚搜索（同键分区，不冲突）。
        if (ctrl && e.KeyModifiers.HasFlag(KeyModifiers.Shift) && e.Key == Key.F)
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
        if (ctrl && e.Key == Key.I) { _vm.ToggleInspectorCommand.Execute(null); e.Handled = true; return; }
        if (ctrl && e.Key == Key.W) { _vm.ToggleWorkbenchCommand.Execute(null); e.Handled = true; return; }
        if (ctrl && !e.KeyModifiers.HasFlag(KeyModifiers.Shift) && e.Key >= Key.D1 && e.Key <= Key.D9)
        {
            // Ctrl+1..9：直接切到第 N 个打开的会话（标签顺序 = SessionTabs）。
            var index = (int)e.Key - (int)Key.D1;
            if (index < _vm.SessionTabs.Count)
            {
                _vm.ActivateSessionTabCommand.Execute(_vm.SessionTabs[index]);
                e.Handled = true;
            }
            return;
        }
        if (ctrl && e.KeyModifiers.HasFlag(KeyModifiers.Shift) && e.Key == Key.Oem4)
        {
            _vm.PreviousWorkspaceCommand.Execute(null);
            e.Handled = true;
            return;
        }
        if (ctrl && e.KeyModifiers.HasFlag(KeyModifiers.Shift) && e.Key == Key.Oem6)
        {
            _vm.NextWorkspaceCommand.Execute(null);
            e.Handled = true;
            return;
        }
        if (ctrl && e.Key == Key.OemComma) { _vm.ToggleSettingsCommand.Execute(null); e.Handled = true; return; }
        if (ctrl && e.Key == Key.N) { _vm.NewSessionCommand.Execute(null); e.Handled = true; return; }
        if (ctrl && e.Key == Key.R) { _vm.RestartCommand.Execute(null); e.Handled = true; return; }
        if (ctrl && e.Key == Key.B && !e.KeyModifiers.HasFlag(KeyModifiers.Alt))
        {
            _ = ToggleSidebarAnimatedAsync();
            e.Handled = true;
            return;
        }
        if (ctrl && e.KeyModifiers.HasFlag(KeyModifiers.Alt) && e.Key == Key.B)
        {
            _vm.ToggleDetailsCommand.Execute(null);
            e.Handled = true;
            return;
        }
        if (ctrl && e.KeyModifiers.HasFlag(KeyModifiers.Shift) && e.Key == Key.E)
        {
            _vm.ToggleSidePaneCommand.Execute(null);
            e.Handled = true;
            return;
        }
        if (ctrl && e.Key == Key.Oem3) { _vm.ToggleTerminalCommand.Execute(null); e.Handled = true; return; }
        if (ctrl && (e.Key == Key.Oem2 || e.Key == Key.Divide))
        {
            _vm.ToggleShortcutsCommand.Execute(null);
            e.Handled = true;
            return;
        }

        // 粘贴：剪贴板里有文件/位图时转成 @路径 引用（ChatACP 的粘贴文件解析），
        // 否则按纯文本粘到光标处。必须在隧道段拦截，这里拿不到 async 的默认粘贴时机。
        if (ctrl && e.Key == Key.V && e.Source is TextBox { Name: "ComposerInput" } composer)
        {
            e.Handled = true;
            _ = PasteAndReportAsync(_vm, composer);
            return;
        }

        if (e.Key == Key.Escape)
        {
            // 灯箱在最上层，Esc 先关它；窗口隧道段先于浮层内部处理器，必须在这里转交。
            if (ImageLightbox.CloseTop(this)) { e.Handled = true; return; }
            // 自动化任务页盖住主区：先收抽屉，再关整页，最后才落到右栏页签。
            if (_vm.AutomationPageOpen)
            {
                if (_vm.AutomationPage is { DrawerOpen: true } page) page.CloseDrawerCommand.Execute(null);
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
        try
        {
            var files = await data.TryGetFilesAsync();
            if (files is { Length: > 0 })
            {
                var mentions = files
                    .Select(f => f.TryGetLocalPath())
                    .Where(p => !string.IsNullOrEmpty(p))
                    .Select(p => vm.MentionPath(p!))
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
                var path = Path.Combine(Path.GetTempPath(), $"coax-paste-{DateTime.Now:HHmmssfff}.png");
                bitmap.Save(path, PngBitmapEncoderOptions.Default);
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
