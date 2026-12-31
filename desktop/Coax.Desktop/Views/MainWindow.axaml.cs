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
using Microsoft.Extensions.DependencyInjection;

namespace Coax.Desktop.Views;

public partial class MainWindow : Window
{
    private ScrollViewer? _scroll;

    /// <summary>粘性提示节流：滚动事件大量重复时只有偏移 / 视口 / extent 变化才重算。</summary>
    private double _stickyOffset = double.NaN;
    private double _stickyExtent = double.NaN;
    private double _stickyViewport = double.NaN;
    private int _stickyUpdatesForTest;
    internal int StickyUpdatesForTest => _stickyUpdatesForTest;

    // ── 会话流滚动锚定：用户改折叠 / 补历史时，把正在读的那一行钉在视口原位 ──
    private readonly List<(TranscriptRow Row, double Top, TranscriptRowHost? Presenter)> _anchorRows = [];
    private readonly DispatcherTimer _anchorTimer;
    /// <summary>左栏底部内存读数：5 s 刷新一次。</summary>
    private readonly DispatcherTimer _memoryReadoutTimer;
    private TextBlock? _memoryReadoutText;
    /// <summary>上一次写进读数的专用字节（MB）：值没变就不重写文本，避免每 5 s 一次无意义的布局失效。</summary>
    private long _memoryReadoutMb = -1;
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
    /// <summary>锚定窗口缓存主行 presenter，失效时才重查（避免每 16 ms 全树扫描）。</summary>
    private TranscriptRowHost? _anchorPrimaryPresenter;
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
    /// <summary>取证：soak 逐拍滚动日志（请求值 / 回读实际值 / 累计位移）。</summary>
    private ScrollSoakTrace? _scrollSoakLog;
    private double _soakObserved;
    private double _soakObservedMin = double.PositiveInfinity;
    private double _soakObservedMax = double.NegativeInfinity;
    private double _soakTravel;
    private int _soakTicks;
    private int _soakNoScroll;      // max<=1 的拍数：滚动条没有可用行程
    private int _soakStuck;         // 请求了位移但回读不动（|delta|<1）的拍数
    private int _soakUnmoved;       // 请求值与回读值不符的拍数
    private double _soakRequested;  // 上一拍请求写入的偏移
    private ItemsControl? _transcriptList;
    private int _soakEarlierTick;   // 上次触发「显示更早」的拍号
    private int _soakEarlierPages;
    private bool _abRuntimeScheduled;
    private bool _memSoakGcScheduled;
    /// <summary>当前会话流滚动位置属于哪条会话：切走时把偏移存回它，切回时按它恢复。</summary>
    private SessionRuntime? _scrollOwner;
    /// <summary>会话流顶部 Goal/Plan 留白高度，与 `MainWindow.axaml` 里那条 Border 的 Height 同值。</summary>
    private const double GoalSpacerHeight = 40;
    private bool _goalSpacerVisible;
    private double _goalSpacerShiftPending;
    /// <summary>留白翻转时属于哪条会话：同帧换了宿主说明是切会话，滚动位置由恢复路径决定。</summary>
    private SessionRuntime? _goalSpacerOwner;
    private Controls.TranscriptSelection? _transcriptSelection;
    private ScrollViewer? _workerTranscriptScroll;
    private System.Collections.Specialized.INotifyCollectionChanged? _workerTranscriptSource;
    private Control? _workbenchContent;

    /// <summary>
    /// 工作台内容根：面板内容改成懒加载模板后名字作用域属于模板，首帧 FindControl 拿不到，
    /// 第一次打开时按可视树补找。
    /// </summary>
    private Control? WorkbenchContent => _workbenchContent ??= FindNamed<Control>("WorkbenchContent");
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

    /// <summary>多工作区驻留：切工作区只换视图，旧工作区的会话进程继续运行（§5.7.1）。组合根注入。</summary>
    private readonly WorkspaceHost _workspaces;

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
        // A3：工作区宿主来自组合根（每进程一份），窗口构造时不自行 new。
        _workspaces = App.Services.GetRequiredService<WorkspaceHost>();
        InitializeComponent();
        // 左栏内存占用读数：5 s 一次，读的是进程专用字节（展示文案不提口径）。
        _memoryReadoutTimer = new DispatcherTimer(TimeSpan.FromSeconds(5), DispatcherPriority.Background,
            (_, _) => UpdateMemoryReadout());
        // 剪贴板 / 窗口服务需要一个窗口根：本窗口是主宿主，关闭时摘掉。
        AvaloniaClipboardService.Shared.RootProvider = () => TopLevel.GetTopLevel(this);
        AvaloniaWindowService.Shared.Attach(this);
        // UI 远程操作面：宿主桥属于每工作区 Runtime，窗口自注册；关闭时摘掉。
        UiActionRouter.Attach(this, () => _vm?.State.Cwd ?? Environment.CurrentDirectory);
        ShellTheme.Shared.ThemeApplied += OnThemeApplied;
        Closed += (_, _) =>
        {
            ShellTheme.Shared.ThemeApplied -= OnThemeApplied;
            _memoryReadoutTimer.Stop();
            _anchorTimer?.Stop();
            _memSoakTimer?.Stop();
            _scrollSoakLog?.Line($"# session end ticks={_soakTicks} travel={_soakTravel:0} " +
                                 $"pages={_soakEarlierPages} items={_transcriptList?.ItemCount ?? -1} " +
                                 $"observedMin={_soakObservedMin:0} observedMax={_soakObservedMax:0} " +
                                 $"stuck={_soakStuck} unmoved={_soakUnmoved} noScroll={_soakNoScroll}");
            StopContextPanelTimer();
            StopSettingsDeferredTimer();
            DetachSettingsDeferredHooked();
            AvaloniaClipboardService.Shared.RootProvider = null;
            AvaloniaWindowService.Shared.Detach(this);
            UiActionRouter.Detach(this);
        };
        // 定时器引用实例方法，字段初始化器里写不了（CS0236），放到构造里建。
        _anchorTimer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(16), DispatcherPriority.Render, (_, _) => AnchorTick());
        // 左栏内存占用读数：取 x:Name 控件（名称生成器字段被自定义 InitializeComponent 遮住）。
        _memoryReadoutText = this.FindControl<TextBlock>("MemoryUsageText");
        // 本类自写的 InitializeComponent 只做 AvaloniaXamlLoader.Load，XAML 名称生成器的字段
        // 赋值步骤被它遮住；直接引用的 x:Name 控件在这里按名取一次，否则字段恒为 null
        //（粘性提示头曾因此整段逻辑空转）。
        TranscriptList = this.FindControl<TranscriptItemsControl>("TranscriptList");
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
        // Super 派发会话的回报观察窗只认窗口内输入（§3.6）：补上滚轮这一路。
        AddHandler(PointerWheelChangedEvent, (_, _) => MarkInput("wheel"),
            RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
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
        // 正文里的 `path:line` 文件引用：MarkdownView 命中后冒泡到窗口，统一开在文件查看器里。
        AddHandler(MarkdownView.FileRefInvokedEvent, OnMarkdownFileRef);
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
            // 窗口重新回到前台：终端 / 外部工具可能改过 git 状态，补扫一次状态栏。
            _vm?.RefreshStatusBarGit();
        };
        Opened += (_, _) =>
        {
            _windowOpened = true;
            _memoryReadoutTimer.Start();
            UpdateMemoryReadout();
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
#if COAX_PROBE
        Opened += (_, _) => UiEventHandler.Fire(CaptureEvidenceAsync, "window.opened.evidence");
#endif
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
            // 首帧后一次性预热设置卡同款控件模板（Background 拍，失败不影响窗口）。
            ScheduleSettingsWarmup();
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
            _vm.UpdateChatWallpaperGeometry(chat.Bounds.Width, chat.Bounds.Height);
        }
        if (this.FindControl<Border>("MainWallpaperLayer") is { } main)
        {
            if (abNoWall) main.IsVisible = false;
            main.SizeChanged -= OnMainLayerSized;
            main.SizeChanged += OnMainLayerSized;
            _vm.UpdateMainWallpaperGeometry(main.Bounds.Width, main.Bounds.Height);
        }
    }

    private void OnChatLayerSized(object? sender, SizeChangedEventArgs e) =>
        _vm?.UpdateChatWallpaperGeometry(e.NewSize.Width, e.NewSize.Height);

    private void OnMainLayerSized(object? sender, SizeChangedEventArgs e) =>
        _vm?.UpdateMainWallpaperGeometry(e.NewSize.Width, e.NewSize.Height);

    // 四类页签共用一个外框（DetailsFrame）：workersUiTheme 主题包只挂一次，
    // 换主题只重挂外框，不再逐面板各克隆一份（此前四个面板各持一份字典）。
    // 主题帧在进程内按 key 复用，所以同一个源字典连续挂到多个工作区时跳过克隆：
    // 切工作区不该为了同一份主题再复制一次字典。
    private IResourceDictionary? _appliedWorkersSource;

    // 顶层四页与右栏共用同一份工作区主题（workersUiTheme）：背景、玻璃基色与 Coax* 令牌都从它解析。
    private static readonly string[] WorkersHostNames =
    [
        "TodoPageHost", "AutomationPageHost", "NotificationChannelsPageHost", "MailPageHost",
    ];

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
            // ResourceDictionary 每个实例只能挂一个宿主：右栏与四页宿主各克隆一份（主题帧按 key 复用，
            // 换主题才克隆，切工作区不走这里）。
            var applied = false;
            if (this.FindControl<Border>("DetailsFrame") is { } frame)
            {
                frame.Resources = (IResourceDictionary)CloneResources(res);
                applied = true;
            }
            foreach (var name in WorkersHostNames)
            {
                if (this.FindControl<ContentControl>(name) is { } host)
                {
                    host.Resources = (IResourceDictionary)CloneResources(res);
                    applied = true;
                }
            }
            _appliedWorkersSource = res;
            if (applied)
            {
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

    // TITLEBAR: 系统 chrome 关闭后的拖拽 / 双击最大化；窗口三钮本体在 Controls/WindowCaptionButtons。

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
        HookTranscriptMenu(Controls.TranscriptSelection.Attach(scroll));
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
            root.Items.Add(new MenuItem { Header = "(None)", IsEnabled = false });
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

    #if COAX_PROBE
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
    #endif

    /// <summary>左栏底部内存读数（专用字节口径，5 s 一拍；展示文案不提口径）。</summary>
    private void UpdateMemoryReadout()
    {
        if (_memoryReadoutText is not { } text) return;
        var mb = MemoryGuard.PrivateMb;
        // 5 s 一拍但读数只在真的变化时重写：同一 MB 值反复赋值会让文本重新测量、抬高 layouts。
        if (mb == _memoryReadoutMb) return;
        _memoryReadoutMb = mb;
        text.Text = mb > 0 ? $"MEMORY {mb:N0} MB" : "MEMORY —";
    }

    /// <summary>
    /// 取证模式：等待 <c>--shot-wait</c> 秒（外部探针可先经 MCP 造状态），
    /// 然后把会话主界面与工作台每个页签各渲染一张 PNG 落到 <c>--shot</c> 目录。
    /// </summary>
}
