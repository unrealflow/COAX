using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Coax.Desktop.Services;

namespace Coax.Desktop.Controls;

/// <summary>
/// 会话流（消息气泡 / Worker transcript / agent 终端抽屉）的「钉底 + 平滑跟随」附加行为。
/// 参数与打断条件逐条对齐 ChatACP <c>webview-ui/src/chat/useScrollLifecycle.ts</c> 与
/// <c>components/Transcript.tsx</c>：
/// <list type="bullet">
/// <item>三态 <c>hydrating / following / browsing</c>；底距 <c>&lt; 48px</c> 才算停在底部（<c>AT_BOTTOM_EPSILON</c>）。</item>
/// <item>跟随是逐帧指数逼近：每 60fps 帧吃掉 25% 剩余距离（<c>FOLLOW_K</c>），按实际帧间隔换算，
///       <c>dt</c> 上限 100ms；每帧重读 <c>Extent - Viewport</c> 作为目标，连续 <c>chaseFrames</c> 帧
///       <c>|剩余| &lt; 1px</c> 自停（流式追加 2 帧 / 新尾行 12 帧，见 <c>TAIL_FOLLOW_CHASE_FRAMES</c>）。</item>
/// <item>用户上滚（滚轮向上 / 按住向上拖 / Home·↑·PageUp）立即转 browsing；内容增长本身不打断跟随；
///       下滚或 End·PageDown 只有在「最后一行完整进视口」时才恢复 following，估算底距不参与判定。</item>
/// <item>首屏贴底：立即钉底 + 600ms 保护窗 + 一次 160ms 重试，预算耗尽只转 following，
///       不再强制跳动（<c>HYDRATION_MS</c> / <c>HYDRATION_RETRY_MS</c>）。</item>
/// <item><see cref="MotionPolicy"/> 关闭动效（或 <c>RespectMotionOff</c> 生效且祖先带 <c>noMotion</c> 类）时退化为瞬时跳转。</item>
/// </list>
/// 接入方式：<c>ctl:TranscriptAutoScroll.IsEnabled="True"</c>（或兼容的 <c>Enabled</c>）+ 代码里
/// <c>TranscriptAutoScroll.NotifyNewTail(scroll)</c> / <c>NotifyStreaming(scroll)</c> / <c>Follow(scroll)</c> / <c>Rehydrate(scroll)</c>。
/// 状态投影：订阅 <see cref="StateChanged"/> 同步 VM 的 <c>AtBottom</c> / 未读数，避免出现两套独立状态源。
/// </summary>
public sealed class TranscriptAutoScroll : IDisposable
{
    // ── ChatACP 常量（数值即参考实现里写的值，不要按手感改）──

    /// <summary>底距小于它就算「停在底部」（ChatACP <c>AT_BOTTOM_EPSILON = 48</c>）。</summary>
    public const double AtBottomEpsilon = 48;

    /// <summary>每帧吃掉剩余距离的比例（ChatACP <c>FOLLOW_K = 0.25</c>，约 12 帧 / 200ms 吃掉 97%）。</summary>
    public const double FollowK = 0.25;

    /// <summary>指数的基准帧长（ChatACP <c>FOLLOW_FRAME_MS = 1000 / 60</c>）。</summary>
    public const double FollowFrameMs = 1000.0 / 60.0;

    /// <summary>流式追加的自停门槛：连续 2 帧 <c>&lt; 1px</c>（ChatACP <c>FOLLOW_CONVERGE_FRAMES</c>）。</summary>
    public const int FollowConvergeFrames = 2;

    /// <summary>
    /// 新尾行（工具卡 / 计划卡 / 新气泡）的自停门槛：连续 12 帧（ChatACP <c>TAIL_FOLLOW_CHASE_FRAMES</c>）。
    /// 虚拟化面板异步测高，新行高度会比触发信号晚几帧才进 <c>Extent</c>；2 帧门槛会在测高落定前停住。
    /// </summary>
    public const int TailConvergeFrames = 12;

    /// <summary>首屏贴底保护窗与一次重试间隔（ChatACP <c>HYDRATION_MS</c> / <c>HYDRATION_RETRY_MS</c>）。</summary>
    public const int HydrationMs = 600;
    public const int HydrationRetryMs = 160;

    /// <summary>单帧 <c>dt</c> 上限（ChatACP <c>Math.min(100, rawDt)</c>）：长帧后不做一次性大跳。</summary>
    internal const double MaxDtMs = 100;

    /// <summary>一格鼠标滚轮的目标位移（px）。只对分格滚轮生效，触控板小数 delta 走原生。</summary>
    internal const double WheelStepPx = 48;

    /// <summary>滚轮插值的时间常数（ms）：约 55 ms 吃掉 63%，总延迟控制在 ~120 ms 内。</summary>
    internal const double WheelTauMs = 55;

    /// <summary>滚轮插值重绘帧长（Render 优先级，与跟随共用 60 fps 基准）。</summary>
    internal const int WheelFrameMs = 16;

    /// <summary>指针按下后移动超过它才算拖动（px）；单击不触发滚动意图。</summary>
    private const double DragIntentPixels = 4;

    public enum Mode
    {
        /// <summary>首屏 / 历史重放：强制钉底窗口内。</summary>
        Hydrating,
        /// <summary>跟随：追加内容时滚到底。</summary>
        Following,
        /// <summary>浏览：用户离开了底部，不自动拽回。</summary>
        Browsing,
    }

    // ── 可附加属性 ──

    /// <summary>兼容开关（既有 XAML / CodeBehind 用这个名字）。与 <see cref="IsEnabledProperty"/> 等价。</summary>
    public static readonly AttachedProperty<bool> EnabledProperty =
        AvaloniaProperty.RegisterAttached<TranscriptAutoScroll, ScrollViewer, bool>("Enabled");

    /// <summary>本行为的规范开关：挂上即接管该 <see cref="ScrollViewer"/> 的钉底。</summary>
    public static readonly AttachedProperty<bool> IsEnabledProperty =
        AvaloniaProperty.RegisterAttached<TranscriptAutoScroll, ScrollViewer, bool>("IsEnabled");

    /// <summary>
    /// 钉底阈值（px）。默认 48 取自 ChatACP <c>AT_BOTTOM_EPSILON</c>；
    /// 需求初稿里写的 24px 只是估计值，以参考实现为准。
    /// </summary>
    public static readonly AttachedProperty<double> PinThresholdProperty =
        AvaloniaProperty.RegisterAttached<TranscriptAutoScroll, ScrollViewer, double>("PinThreshold", AtBottomEpsilon);

    /// <summary>
    /// 一次平滑跟随的时长预算（ms）。0 = 不设预算，纯指数衰减（ChatACP 行为，约 200ms 吃掉 97%）。
    /// &gt; 0 时，单次尚无新触发的追帧跑到预算即落到终点；期间任何新触发都会重新计时，
    /// 连续流式追加因此不会被硬切。用于需要「确定时长」的验收/调试场景。
    /// </summary>
    public static readonly AttachedProperty<int> SmoothDurationMsProperty =
        AvaloniaProperty.RegisterAttached<TranscriptAutoScroll, ScrollViewer, int>("SmoothDurationMs", 0);

    /// <summary>动效关闭时是否退化为瞬时跳转（默认 true）。关掉它则始终走平滑跟随。</summary>
    public static readonly AttachedProperty<bool> RespectMotionOffProperty =
        AvaloniaProperty.RegisterAttached<TranscriptAutoScroll, ScrollViewer, bool>("RespectMotionOff", true);

    /// <summary>
    /// 真实底部判定：由会话流宿主提供（它知道 DisplayRows 与末行容器）。
    /// 虚拟化面板的 <c>Extent</c> 是按已实现行平均高度估算的，滚动中会漂移几千像素，
    /// 不能用「估算底距 &lt; 48px」判断读者是否已经看到最后一行。
    /// </summary>
    public static readonly AttachedProperty<Func<bool>?> AtEndProbeProperty =
        AvaloniaProperty.RegisterAttached<TranscriptAutoScroll, ScrollViewer, Func<bool>?>("AtEndProbe");

    /// <summary>
    /// 只读状态：当前是否钉底（含义同 ChatACP <c>stickRef</c>，hydrating 也算钉住）。
    /// 由行为在 <c>Style</c> 优先级写入，不会覆盖外部 OneWay 绑定；VM 投影请用 <see cref="StateChanged"/>。
    /// </summary>
    public static readonly AttachedProperty<bool> IsPinnedProperty =
        AvaloniaProperty.RegisterAttached<TranscriptAutoScroll, ScrollViewer, bool>("IsPinned");

    public static bool GetEnabled(ScrollViewer host) => host.GetValue(EnabledProperty);
    public static void SetEnabled(ScrollViewer host, bool value) => host.SetValue(EnabledProperty, value);
    public static bool GetIsEnabled(ScrollViewer host) => host.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(ScrollViewer host, bool value) => host.SetValue(IsEnabledProperty, value);
    public static double GetPinThreshold(ScrollViewer host) => host.GetValue(PinThresholdProperty);

    public static int GetSmoothDurationMs(ScrollViewer host) => host.GetValue(SmoothDurationMsProperty);

    public static bool GetRespectMotionOff(ScrollViewer host) => host.GetValue(RespectMotionOffProperty);
    public static bool GetIsPinned(ScrollViewer host) => host.GetValue(IsPinnedProperty);
    public static Func<bool>? GetAtEndProbe(ScrollViewer host) => host.GetValue(AtEndProbeProperty);
    public static void SetAtEndProbe(ScrollViewer host, Func<bool>? value) => host.SetValue(AtEndProbeProperty, value);

    /// <summary>状态迁移通知（宿主, 新状态）。订阅方负责在窗口关闭时退订。</summary>
    public static event Action<ScrollViewer, Mode>? StateChanged;

    /// <summary>用户主动滚动的来源。布局锚定遇到这些输入必须立刻让路。</summary>
    public enum IntentKind
    {
        /// <summary>滚轮（任一方向）。</summary>
        Wheel,
        /// <summary>Home / End / ↑ / ↓ / PageUp / PageDown。</summary>
        Key,
        /// <summary>按住指针拖动超过阈值（滚动条、文本选择）；单击不算。</summary>
        PointerDrag,
    }

    /// <summary>
    /// 用户主动滚动通知（宿主, 来源）。宿主用来结束自己的布局锚定，
    /// 否则锚点定时器会在下一拍把偏移写回滚轮 / 拖动之前的位置。
    /// 订阅方负责在窗口关闭时退订。
    /// </summary>
    public static event Action<ScrollViewer, IntentKind>? ScrollIntent;

    private static readonly Dictionary<ScrollViewer, TranscriptAutoScroll> Live = [];

    static TranscriptAutoScroll()
    {
        EnabledProperty.Changed.AddClassHandler<ScrollViewer>((host, e) => ApplyEnabled(host, e.NewValue is true));
        IsEnabledProperty.Changed.AddClassHandler<ScrollViewer>((host, e) => ApplyEnabled(host, e.NewValue is true));
    }

    /// <summary>已挂上的行为数。用于验收「detach/attach N 次后不增长」。</summary>
    public static int LiveCount => Live.Count;

    /// <summary>当前行为（未挂载时为 null），供探针/状态栏读状态；不会创建实例。</summary>
    public static TranscriptAutoScroll? Of(ScrollViewer? host) =>
        host is not null && Live.TryGetValue(host, out var b) && !b._disposed ? b : null;

    /// <summary>该宿主是否正在追帧（ChatACP <c>isSmoothFollowActive</c>，调用方可据此让出滚动写入）。</summary>
    public static bool IsSmoothFollowActive(ScrollViewer? host) => Of(host)?._followTimer.IsEnabled == true;

    /// <summary>流式分片追加（DOM 同步写高）：2 帧门槛。</summary>
    public static void NotifyStreaming(ScrollViewer? host) => Notify(host, FollowConvergeFrames);

    /// <summary>新尾行（工具卡 / 计划卡 / 新气泡，虚拟化异步测高）：12 帧门槛。</summary>
    public static void NotifyNewTail(ScrollViewer? host) => Notify(host, TailConvergeFrames);

    /// <summary>既有调用点的别名，语义同 <see cref="NotifyStreaming"/>。</summary>
    public static void NotifyTail(ScrollViewer? host) => NotifyStreaming(host);

    /// <summary>强制回到底部并恢复跟随（发送 / 点「回到底部」/ 抽屉展开）。</summary>
    public static void Follow(ScrollViewer? host, bool immediate = false)
    {
        if (host is null || !CanAttach(host)) return;
        if (TryAttach(host) is { } behavior) behavior.Restore(immediate);
        else host.ScrollToEnd();
    }

    /// <summary>进入首屏贴底（切换会话、批量重放历史）。</summary>
    public static void Rehydrate(ScrollViewer? host)
    {
        if (host is null || !CanAttach(host)) return;
        if (TryAttach(host) is { } behavior) behavior.Hydrate();
        else host.ScrollToEnd();
    }

    /// <summary>滚到底。<paramref name="animate"/> 为 false 时瞬时跳转。</summary>
    public static void ScrollToEnd(ScrollViewer? host, bool animate = true)
    {
        if (host is null || !CanAttach(host)) return;
        if (TryAttach(host) is { } behavior) behavior.Restore(immediate: !animate);
        else host.ScrollToEnd();
    }

    /// <summary>
    /// 恢复一次「浏览位置」：显式离开钉底并写到指定偏移。切会话 / 切工作区回到用户上次阅读处时用，
    /// 与 <see cref="Rehydrate"/> 的区别是不钉底、不进入 hydrating 保护窗。
    /// </summary>
    public static void RestoreBrowsing(ScrollViewer? host, double offset)
    {
        if (host is null || !CanAttach(host)) return;
        if (TryAttach(host) is { } behavior) behavior.BrowseTo(offset);
        else host.Offset = new Vector(host.Offset.X, Math.Max(0, offset));
    }

    /// <summary>
    /// 虚拟化面板实测高度改写了视口上方的行高模型：等量挪动偏移，让读者正在看的行停在原屏幕位置。
    /// 只在浏览态生效；跟随态由贴底逻辑自己收敛。写入记为自身写入，不当成用户意图抬高浏览上界。
    /// </summary>
    public static void CompensateContentShift(ScrollViewer? host, double shift)
    {
        if (host is null || Math.Abs(shift) < 0.5) return;
        if (Live.TryGetValue(host, out var behavior) && !behavior._disposed)
            behavior.ApplyContentShift(shift);
    }

    /// <summary>
    /// 用户主动改布局期间挂起尾部跟随：内容长高不追底、三态不被内容增长改写。
    /// 布局落定后由调用方 <see cref="ReleaseLayoutHold"/> 归还；结束时按最终几何重判 following / browsing。
    /// </summary>
    public static void HoldForLayout(ScrollViewer? host)
    {
        if (host is null) return;
        TryAttach(host)?.HoldLayout();
    }

    public static void ReleaseLayoutHold(ScrollViewer? host)
    {
        if (host is null) return;
        Of(host)?.ReleaseLayoutHoldCore();
    }

    /// <summary>
    /// 布局锚定已经把视口移开底部（点击展开 / 收起改变了阅读位置）：结束跟随但保留当前偏移。
    /// 不结束时，下一片流式内容会按 following 把视口拽回新底部，表现为「点开就被跳走」。
    /// </summary>
    public static void DetachFollow(ScrollViewer? host)
    {
        if (host is null) return;
        if (Of(host) is { _mode: Mode.Following } behavior) behavior.Browse();
    }

    private static void Notify(ScrollViewer? host, int chaseFrames)
    {
        if (host is null || !CanAttach(host)) return;
        if (TryAttach(host) is { } behavior) behavior.FollowSmooth(chaseFrames);
        else host.ScrollToEnd();
    }

    private static void ApplyEnabled(ScrollViewer host, bool enabled)
    {
        if (enabled)
        {
            if (CanAttach(host)) Ensure(host);
            return;
        }
        // 两个开关都关了才拆（Enabled 与 IsEnabled 可能同时被 XAML / CodeBehind 设置）。
        if (GetEnabled(host) || GetIsEnabled(host)) return;
        if (Live.Remove(host, out var behavior)) behavior.Dispose();
    }

    private static TranscriptAutoScroll Ensure(ScrollViewer host)
    {
        if (Live.TryGetValue(host, out var existing) && !existing._disposed) return existing;
        var behavior = new TranscriptAutoScroll(host);
        Live[host] = behavior;
        return behavior;
    }

    /// <summary>宿主离树时不再补建 / 写入滚动偏移（模板重建后重新挂载再恢复）。</summary>
    private static bool CanAttach(ScrollViewer host) => host.IsAttachedToVisualTree();

    /// <summary>测试缝：不依赖可视树直接创建行为（用于计时器 / 事件隔离单测）。</summary>
    internal static TranscriptAutoScroll EnsureForTest(ScrollViewer host) => Ensure(host);

    /// <summary>取已有行为；没有但开关为真时补建（模板实例重建后重新挂载）。</summary>
    private static TranscriptAutoScroll? TryAttach(ScrollViewer? host)
    {
        if (host is null || !CanAttach(host)) return null;
        if (Live.TryGetValue(host, out var existing) && !existing._disposed) return existing;
        return GetEnabled(host) || GetIsEnabled(host) ? Ensure(host) : null;
    }

    // ── 实例状态 ──

    private readonly ScrollViewer _host;
    private readonly DispatcherTimer _followTimer;
    private readonly Stopwatch _clock = new();
    private Mode _mode = Mode.Hydrating;
    private bool _disposed;
    private long _lastTickTicks;
    private int _converge;
    private int _chaseFrames = FollowConvergeFrames;
    private double _chaseElapsedMs;
    private bool _pointerActive;
    /// <summary>用户主动改布局（折叠 / 显示更早）期间挂起追底；内容长高也不把视口拽走。</summary>
    private int _layoutHold;
    /// <summary>行为接管前的底部内边距；收缩吸收只在其上叠加留白。</summary>
    private double _paddingBaseBottom;
    /// <summary>当前为吸收内容收缩而追加的底部留白（px）。新内容增长时等价回吐。</summary>
    private double _shrinkReserve;
    /// <summary>上一次 <c>ScrollChanged</c> 时的留白；用它把留白自身的变化从 Extent 变化里扣掉。</summary>
    private double _shrinkReserveSeen;
    /// <summary>夹回还原待办期间到来的内容增长量；还原兑现时按量交还留白（不记账留白会永久多留）。</summary>
    private double _deferredReclaim;
    /// <summary>夹回后要还原的偏移；留白计入布局后兑现（NaN = 无待办）。</summary>
    private double _pendingRestoreOffset = double.NaN;
    private bool _restoreHooked;
    /// <summary>还原尝试次数（布局拍与帧拍合计）；留白一直撑不到原位就按可达偏移兑现。</summary>
    private int _restoreAttempts;
    private double _pointerStartTop;
    private Point? _pointerStartPoint;
    private bool _dragIntentRaised;
    /// <summary>滚轮 / PageDown 表达过「想回到底部」：等真正看到最后一行再恢复 following。</summary>
    private bool _wheelWantsFollow;
    /// <summary>
    /// 浏览态下用户最后一次把视口放到的最靠下位置（偏移上限）。自动写入（还原待办 / 追帧 /
    /// 任何内部路径）都不得越过它：浏览态只允许用户自己把视口往下挪。
    /// </summary>
    private double _browseCeiling = double.NaN;
    /// <summary>上一次由行为自己写下的偏移：与它不同说明这次偏移是驱动方（滚轮 / 拖动 / 滚动条）改的。</summary>
    private double _lastSelfOffset = double.NaN;
    private bool _hydrationRetried;
    private int _hydrationGeneration;
    private int _hydrationTimerGeneration;
    private int _hydrationTimerAllocations;
    private long _hydrationDueAt;
    private DispatcherTimer? _hydrationTimer;

    /// <summary>滚轮插值：正在追赶的目标偏移与上一帧时间。</summary>
    private readonly DispatcherTimer _wheelTimer;
    private readonly Stopwatch _wheelClock = new();
    private bool _wheelSmoothing;
    private double _wheelTarget;
    private long _wheelLastTicks;

    private TranscriptAutoScroll(ScrollViewer host)
    {
        _host = host;
        _paddingBaseBottom = host.Padding.Bottom;
        _followTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(FollowFrameMs), DispatcherPriority.Render,
            (_, _) => Tick());
        _wheelTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(WheelFrameMs), DispatcherPriority.Render,
            (_, _) => WheelTick());
        _host.ScrollChanged += OnScrollChanged;
        _host.AddHandler(InputElement.PointerWheelChangedEvent, OnWheel, RoutingStrategies.Tunnel, handledEventsToo: true);
        _host.AddHandler(InputElement.PointerPressedEvent, OnPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        _host.AddHandler(InputElement.PointerMovedEvent, OnPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        _host.AddHandler(InputElement.PointerReleasedEvent, OnPointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        _host.AddHandler(InputElement.PointerCaptureLostEvent, OnPointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        _host.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
        _host.DetachedFromVisualTree += OnDetached;
        Hydrate();
    }

    public Mode State => _mode;

    public bool IsFollowing => _mode == Mode.Following;

    public bool IsBrowsing => _mode == Mode.Browsing;

    public bool IsHydrating => _mode == Mode.Hydrating;

    /// <summary>钉底（同 ChatACP <c>stickToBottom</c> 的语义：只有 browsing 算松开）。</summary>
    public bool IsPinned => _mode != Mode.Browsing;

    /// <summary>当前追帧要求的收敛帧数（2 = 流式，12 = 新尾行），供探针核对。</summary>
    public int ChaseFrames => _chaseFrames;

    /// <summary>为吸收内容收缩追加的底部留白（px），供探针核对。</summary>
    public double ShrinkReservePx => _shrinkReserve;

    /// <summary>当前布局锚定深度（用户改布局期间挂起追底），供探针核对。</summary>
    public int LayoutHoldDepth => _layoutHold;

    /// <summary>夹回补偿还差几次尝试才兑现（0 = 无待办），供探针核对。</summary>
    public int RestorePendingPasses => double.IsNaN(_pendingRestoreOffset) ? 0 : _restoreAttempts + 1;

    /// <summary>距底部还有多少像素（<c>Extent - Offset - Viewport</c>）。</summary>
    public double RemainingPixels => Remaining;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // 宿主控件可能被模板复用：把吸收收缩的留白还原，别把旧回合的空白留在新视图上。
        ResetShrinkReserve();
        _followTimer.Stop();
        _wheelTimer.Stop();
        _wheelSmoothing = false;
        CancelHydration();
        _host.ScrollChanged -= OnScrollChanged;
        _host.RemoveHandler(InputElement.PointerWheelChangedEvent, OnWheel);
        _host.RemoveHandler(InputElement.PointerPressedEvent, OnPointerPressed);
        _host.RemoveHandler(InputElement.PointerMovedEvent, OnPointerMoved);
        _host.RemoveHandler(InputElement.PointerReleasedEvent, OnPointerReleased);
        _host.RemoveHandler(InputElement.PointerCaptureLostEvent, OnPointerReleased);
        _host.RemoveHandler(InputElement.KeyDownEvent, OnKeyDown);
        _host.DetachedFromVisualTree -= OnDetached;
        // 必须摘掉登记项：否则旧实例滞留，模板重建后 TryAttach 拿到的是已释放对象。
        if (Live.TryGetValue(_host, out var current) && ReferenceEquals(current, this)) Live.Remove(_host);
        _host.SetCurrentValue(IsPinnedProperty, false);
    }

    /// <summary>从可视树摘掉即释放；重新挂载后由下一次静态调用按开关补建。</summary>
    private void OnDetached(object? sender, VisualTreeAttachmentEventArgs e) => Dispose();

    private double PinThreshold
    {
        get
        {
            var configured = GetPinThreshold(_host);
            return configured > 0 ? configured : AtBottomEpsilon;
        }
    }

    private double Remaining => _host.Extent.Height - (_host.Offset.Y + _host.Viewport.Height);

    private bool AtBottom => Remaining < PinThreshold;

    /// <summary>读者是否真的看到最后一行：优先走宿主的真实几何探针。</summary>
    private bool AtTrueEnd => GetAtEndProbe(_host)?.Invoke() ?? AtBottom;

    private double MaxOffset => Math.Max(0, _host.Extent.Height - _host.Viewport.Height);

    /// <summary>
    /// 跟随落点：内容末尾，不含吸收收缩追加的底部留白。留白只是夹回时的撑杆，
    /// 把视口追进留白会让整段内容逐轮上移。
    /// </summary>
    private double FollowTarget => Math.Max(0, MaxOffset - _shrinkReserve);

    /// <summary>动效是否应当退化为瞬时（<see cref="MotionPolicy"/> 关 / <c>noMotion</c> 类）。</summary>
    private bool MotionOff
    {
        get
        {
            if (!GetRespectMotionOff(_host)) return false;
            if (!MotionPolicy.Enabled) return true;
            foreach (var visual in _host.GetVisualAncestors())
                if (visual is Control { Classes: var classes } && classes.Contains("noMotion")) return true;
            return false;
        }
    }

    // ── 状态迁移 ──

    private void SetMode(Mode next)
    {
        if (_mode == next) return;
        if (Services.StartTrace.Enabled)
            Services.StartTrace.Mark($"scroll.mode {_mode}->{next} off={_host.Offset.Y:0} " +
                                      $"max={MaxOffset:0} reserve={_shrinkReserve:0}");
        _mode = next;
        if (next == Mode.Browsing)
            _browseCeiling = _host.Offset.Y;
        else
            _browseCeiling = double.NaN;
        _host.SetCurrentValue(IsPinnedProperty, next != Mode.Browsing);
        SafeInvoke(StateChanged, _host, next, "state");
    }

    private static void SafeInvoke<T>(Action<ScrollViewer, T>? handlers, ScrollViewer host, T value, string kind)
    {
        if (handlers is null) return;
        foreach (var item in handlers.GetInvocationList())
        {
            try
            {
                ((Action<ScrollViewer, T>)item)(host, value);
            }
            catch (Exception ex)
            {
                Services.StartTrace.Mark($"scroll.subscriber.fail kind={kind} err={ex.GetType().Name}:{ex.Message}");
            }
        }
    }

    internal void SetModeForTest(Mode mode) => SetMode(mode);

    internal void ScheduleHydrationForTest(int delayMs) => ScheduleHydration(delayMs);

    internal void CancelHydrationForTest() => CancelHydration();

    internal void SetHydrationDueAtForTest(long dueAtTickMs) => _hydrationDueAt = dueAtTickMs;

    internal int HydrationTimerGenerationForTest => _hydrationTimerGeneration;

    internal void OnHydrationElapsedForTest(int generation) => OnHydrationElapsed(generation);

    internal long HydrationDueAtForTest => _hydrationDueAt;

    internal object? HydrationTimerForTest => _hydrationTimer;

    internal int HydrationTimerAllocationsForTest => _hydrationTimerAllocations;

    internal void RaiseIntentForTest(IntentKind kind) => RaiseIntent(kind);

    private void Browse()
    {
        SetMode(Mode.Browsing);
        _followTimer.Stop();
    }

    /// <summary>
    /// 首屏贴底。对齐 ChatACP <c>hydrate()</c>：取消旧计时器，浏览态直接转 following，其余进 hydrating；
    /// 先瞬时钉底，再走 600ms 保护窗（一次 160ms 重试）。
    /// </summary>
    public void Hydrate()
    {
        CancelHydration();
        _hydrationRetried = false;
        _followTimer.Stop();
        StopWheelSmoothing();
        _converge = 0;
        ResetShrinkReserve();
        var wasBrowsing = _mode == Mode.Browsing;
        SetMode(wasBrowsing ? Mode.Following : Mode.Hydrating);
        JumpToEnd();
        if (wasBrowsing) return;    // 已经在底部语义上，交给后续 tail follow
        ScheduleHydration(HydrationMs);
    }

    /// <summary>恢复跟随并追到底（发送 / FAB / 切换会话）。</summary>
    public void Restore(bool immediate = false)
    {
        CancelHydration();
        _hydrationRetried = false;
        ResetShrinkReserve();
        SetMode(Mode.Following);
        _converge = 0;
        if (immediate || MotionOff) JumpToEnd();
        else StartFollow(FollowConvergeFrames);
    }

    private void HoldLayout()
    {
        _followTimer.Stop();
        _layoutHold++;
    }

    private const double MaxShrinkReserve = 1500;

    /// <summary>
    /// 留白上限：浏览态的读者在内容上方，底部留白看不见，不能用「贴底吸收」的 1500 px 上限截断
    /// 还原——被截断的还原会把读者丢到新的底部，正是「向上翻又被滚下来」。
    /// </summary>
    private double ShrinkReserveLimit => _mode == Mode.Browsing ? double.MaxValue : MaxShrinkReserve;

    /// <summary>
    /// 吸收一次夹回：先把夹回量补成底部留白，再在留白计入布局后把偏移还原到夹回前，
    /// 让折叠那一帧的视口完全不动。只加留白不还原偏移，视口会先被夹下去再追回来，
    /// 追帧未收敛时尤其明显。
    /// </summary>
    private void AbsorbShrink(double oldOffset)
    {
        if (oldOffset <= 0.5) return;
        if (Services.StartTrace.Enabled)
            Services.StartTrace.Mark($"scroll.absorb old={oldOffset:0} now={_host.Offset.Y:0} max={MaxOffset:0} mode={_mode}");
        // 夹回不是用户移动：还原目标就是夹回前的位置，浏览态上界不得低于它，
        // 否则留白撑起来之后还原仍会被上界截住，读者停在夹回处——正是视频里的自动下滚。
        if (_mode == Mode.Browsing && (double.IsNaN(_browseCeiling) || _browseCeiling < oldOffset))
            _browseCeiling = oldOffset;
        _pendingRestoreOffset = oldOffset;
        _restoreAttempts = 0;
        if (!_restoreHooked)
        {
            _restoreHooked = true;
            _host.LayoutUpdated += OnLayoutForRestore;
        }
        // 留白若已计入当前几何，立刻还原；否则等布局。
        TryRestoreOffset();
        // 不追帧的状态（browsing）没有每帧 Tick 兜底：在下一帧渲染前再试一次。
        ScheduleRestoreRetry();
    }

    private void OnLayoutForRestore(object? sender, EventArgs e) => TryRestoreOffset();

    private void ScheduleRestoreRetry()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed || double.IsNaN(_pendingRestoreOffset)) return;
            TryRestoreOffset();
            if (!double.IsNaN(_pendingRestoreOffset)) ScheduleRestoreRetry();
        }, DispatcherPriority.Render);
    }

    private void TryRestoreOffset()
    {
        if (_disposed || double.IsNaN(_pendingRestoreOffset)) return;
        var target = _pendingRestoreOffset;
        var max = MaxOffset;
        // 改写 Padding 要走过一拍布局才会抬到 Extent：只等一拍会在夹回值上原地兑现，
        // 留白随后生效却再没人来还原，折叠的 −101px 就成了净位移。留出几拍宽限。
        if (max + 1 < target)
        {
            if (++_restoreAttempts > 12)
            {
                if (Services.StartTrace.Enabled)
                    Services.StartTrace.Mark($"scroll.restore.giveup target={target:0} max={max:0} mode={_mode}");
                CancelPendingRestore();
                // 浏览态绝不能「按可达偏移兑现」：那时可达偏移就是新的底部，
                // 等于把读者从阅读位置拽回末尾。留白撑不起来就停在夹回后的位置。
                if (_mode != Mode.Browsing)
                    WriteOffset(FollowTarget);
            }
            return;
        }

        CancelPendingRestore();
        if (Services.StartTrace.Enabled)
            Services.StartTrace.Mark($"scroll.restore target={target:0} max={max:0} mode={_mode}");
        var want = Math.Min(target, max);
        var from = _host.Offset.Y;
        WriteOffset(want);
        var got = _host.Offset.Y;
        if (got - from > 1)
            RestoreAppliedPx += got - from;
        if (want - got > 1)
        {
            RestoreShortfallPx += want - got;
            if (Services.StartTrace.Enabled)
                Services.StartTrace.Mark($"scroll.restore.short want={want:0} got={got:0} lost={want - got:0}");
        }
    }

    /// <summary>夹回还原实际写回的像素累计；探针据此把「还原」从自动回增里扣掉（探针用）。</summary>
    public double RestoreAppliedPx { get; private set; }

    /// <summary>浏览态还原被上界截掉的像素累计；0 表示每次夹回都回到原位（探针用）。</summary>
    public double RestoreShortfallPx { get; private set; }

    private void CancelPendingRestore()
    {
        _pendingRestoreOffset = double.NaN;
        _restoreAttempts = 0;
        if (_restoreHooked)
        {
            _restoreHooked = false;
            _host.LayoutUpdated -= OnLayoutForRestore;
        }
        // 待办期间攒下的内容增长：还原已兑现，留白按量交还（偏移已回到夹回前的位置）。
        var deferred = _deferredReclaim;
        _deferredReclaim = 0;
        if (deferred > 0.5 && _shrinkReserve > 0)
            SetShrinkReserve(_shrinkReserve - Math.Min(deferred, _shrinkReserve));
    }

    /// <summary>吸收一次真实的内容收缩（仅在偏移确实被夹回时调用）。</summary>
    private void ReserveBottom(double amount)
    {
        if (amount <= 0.5 || _shrinkReserve >= ShrinkReserveLimit) return;
        SetShrinkReserve(_shrinkReserve + amount);
    }

    /// <summary>改写底部留白；留白计入 Extent 而不改 Viewport，因此偏移保持合法。</summary>
    private void SetShrinkReserve(double next)
    {
        next = Math.Max(0, Math.Min(ShrinkReserveLimit, next));
        if (Math.Abs(next - _shrinkReserve) < 0.5) return;
        _shrinkReserve = next;
        var p = _host.Padding;
        _host.Padding = new Thickness(p.Left, p.Top, p.Right, _paddingBaseBottom + _shrinkReserve);
    }

    /// <summary>显式导航 / 切会话：归还全部留白。调用方随后会重写偏移或钉底。</summary>
    private void ResetShrinkReserve()
    {
        _deferredReclaim = 0;
        CancelPendingRestore();
        if (_shrinkReserve <= 0.5) return;
        _shrinkReserve = 0;
        var p = _host.Padding;
        _host.Padding = new Thickness(p.Left, p.Top, p.Right, _paddingBaseBottom);
    }

    private void ReleaseLayoutHoldCore()
    {
        if (_layoutHold <= 0) return;
        _layoutHold--;
        if (_layoutHold > 0 || _disposed) return;
        // 锚定期间没有用户输入：不按估算几何改写三态。
        // 「视口停在接近估算底部」不等于读者选择回到底部；在这里提升 following，
        // 会让随后一次流式追加把刚展开的阅读位置拽走。跟随态保持跟随，浏览态保持浏览。
        if (_wheelWantsFollow && AtTrueEnd)
        {
            _wheelWantsFollow = false;
            SetMode(Mode.Following);
        }
    }

    /// <summary>回到一次保存的浏览位置：直接转 browsing，避免后续追加把视图拽回底部。</summary>
    private void BrowseTo(double offset)
    {
        CancelHydration();
        _followTimer.Stop();
        _converge = 0;
        ResetShrinkReserve();
        // 显式导航：目标是调用方（切会话 / 恢复阅读位置）定的，不受上一次浏览的上限约束。
        SetMode(Mode.Browsing);
        _browseCeiling = Math.Clamp(offset, 0, MaxOffset);
        WriteOffset(offset);
    }

    /// <summary>尾部追加：只在 following 追；hydrating 直接钉底；browsing 不动（未读浮标负责提示）。</summary>
    private void FollowSmooth(int chaseFrames)
    {
        if (_disposed || _layoutHold > 0) return;
        switch (_mode)
        {
            case Mode.Hydrating:
                JumpToEnd();
                break;
            case Mode.Following:
                StartFollow(chaseFrames);
                break;
        }
    }

    private void JumpToEnd()
    {
        _followTimer.Stop();
        _converge = 0;
        WriteOffset(FollowTarget);
    }

    /// <summary>
    /// 启动/续跑追帧。<paramref name="chaseFrames"/> 是该触发要求的收敛帧数；
    /// 已在追时不叠第二个循环，只重置收敛计数并抬到两者较大值（ChatACP re-arm 语义）。
    /// </summary>
    private void StartFollow(int chaseFrames)
    {
        if (_disposed) return;
        if (MotionOff)
        {
            JumpToEnd();
            return;
        }
        if (_followTimer.IsEnabled)
        {
            _chaseFrames = Math.Max(_chaseFrames, chaseFrames);
            _converge = 0;
            _chaseElapsedMs = 0;    // 新的触发重新计时：连续流式追加不会累计到时长预算而突然跳底
            return;
        }
        // 即使此刻差值 < 1px 也要进循环：新尾行的高度还没测出来，直接写终点会在测高后留下旧位置。
        _chaseFrames = Math.Max(FollowConvergeFrames, chaseFrames);
        _converge = 0;
        _chaseElapsedMs = 0;
        _lastTickTicks = 0;
        _clock.Restart();
        _followTimer.Start();
    }

    private void Tick()
    {
        if (_disposed || _mode != Mode.Following)
        {
            _followTimer.Stop();
            return;
        }
        // 夹回补偿还没把视口还原：此刻追帧会把视口从原位推走，等还原后再继续。
        if (!double.IsNaN(_pendingRestoreOffset))
        {
            TryRestoreOffset();
            return;
        }

        var now = _clock.Elapsed.Ticks;
        var rawDt = _lastTickTicks == 0 ? FollowFrameMs : (now - _lastTickTicks) * 1000.0 / Stopwatch.Frequency;
        _lastTickTicks = now;
        var dt = rawDt > 0 ? Math.Min(MaxDtMs, rawDt) : FollowFrameMs;
        _chaseElapsedMs += dt;

        var budget = GetSmoothDurationMs(_host);
        if (budget > 0 && _chaseElapsedMs >= budget)
        {
            WriteOffset(FollowTarget);
            _followTimer.Stop();
            return;
        }

        // 每帧重读目标：虚拟化异步测高会让 Extent 在追帧途中继续长高。
        var target = FollowTarget;
        var delta = target - _host.Offset.Y;
        if (delta < -1)
        {
            // 落点比当前偏移更靠上：底部是吸收收缩留下的留白，跟随不该把视口往回拽。
            _followTimer.Stop();
            return;
        }
        if (Math.Abs(delta) < 1)
        {
            if (++_converge >= _chaseFrames)
            {
                WriteOffset(target);
                _followTimer.Stop();     // 收敛后不占帧：空闲时零成本
            }
            return;
        }

        _converge = 0;
        var k = 1 - Math.Pow(1 - FollowK, dt / FollowFrameMs);
        WriteOffset(_host.Offset.Y + delta * k);
    }

    /// <summary>面板行高模型变化落在视口上方时等量挪动偏移；内容收缩时目标在旧上限之内。</summary>
    private void ApplyContentShift(double shift)
    {
        if (_mode != Mode.Browsing || _layoutHold > 0) return;
        var from = _host.Offset.Y;
        var target = Math.Max(0, from + shift);
        if (Math.Abs(target - from) < 0.5) return;
        if (Services.StartTrace.Enabled)
            Services.StartTrace.Mark($"scroll.compensate delta={shift:0} from={from:0} to={target:0} " +
                                      $"max={MaxOffset:0} ceiling={_browseCeiling:0} mode={_mode}");
        // 同一个阅读位置只是换了内容坐标：上界与待办还原目标都要跟着挪，否则后续自动写入会把它拉回去。
        if (!double.IsNaN(_browseCeiling) && target > _browseCeiling)
            _browseCeiling = target;
        if (!double.IsNaN(_pendingRestoreOffset))
            _pendingRestoreOffset += target - from;
        _lastSelfOffset = target;
        _host.Offset = new Vector(_host.Offset.X, target);
    }

    private void WriteOffset(double y, [System.Runtime.CompilerServices.CallerMemberName] string? source = null)
    {
        var clamped = Math.Clamp(y, 0, MaxOffset);
        if (Services.StartTrace.Enabled)
            Services.StartTrace.Mark($"scroll.write src={source} req={y:0} from={_host.Offset.Y:0} " +
                                      $"clamp={clamped:0} max={MaxOffset:0} ceil={_browseCeiling:0} mode={_mode}");
        // 浏览态：自动写入不得越过用户最后一次放下的位置。用户把视口往上挪了，
        // 任何延迟回调（还原待办、追帧残留、异步测高后的重定位）都不该把它拽回来。
        if (_mode == Mode.Browsing && !double.IsNaN(_browseCeiling))
            clamped = Math.Min(clamped, _browseCeiling);
        _lastSelfOffset = clamped;
        _host.Offset = new Vector(_host.Offset.X, clamped);
    }

    // ── 状态投影：首屏贴底保护窗 ──

    private void ScheduleHydration(int delayMs)
    {
        var generation = ++_hydrationGeneration;
        _hydrationTimerGeneration = generation;
        _hydrationDueAt = Environment.TickCount64 + Math.Max(0, delayMs);
        if (_hydrationTimer is not { } timer)
        {
            _hydrationTimerAllocations++;
            timer = new DispatcherTimer(TimeSpan.FromMilliseconds(delayMs), DispatcherPriority.Background,
                (_, _) => OnHydrationElapsed(_hydrationTimerGeneration));
            _hydrationTimer = timer;
        }
        else
        {
            timer.Stop();
        }
        timer.Interval = TimeSpan.FromMilliseconds(delayMs);
        timer.Start();
    }

    private void OnHydrationElapsed(int generation)
    {
        var timer = _hydrationTimer;
        timer?.Stop();
        // 代际不符说明已被新的 Hydrate/Restore 取代，旧回调不得提前结束新的保护窗。
        if (_disposed || generation != _hydrationGeneration || _mode != Mode.Hydrating) return;

        // 单定时器复用：Stop() 前已入队的旧 tick 可能晚到 / 早到；早到不结束保护窗，按剩余时间重排。
        var remaining = _hydrationDueAt - Environment.TickCount64;
        if (remaining > 1)
        {
            if (timer is not null)
            {
                timer.Interval = TimeSpan.FromMilliseconds(remaining);
                timer.Start();
            }
            return;
        }

        if (AtBottom)
        {
            SetMode(Mode.Following);
            return;
        }
        if (!_hydrationRetried)
        {
            // 一次重试：面板刚挂上时 Extent 可能还没量出来（ChatACP pinScrollToBottom）。
            _hydrationRetried = true;
            JumpToEnd();
            ScheduleHydration(HydrationRetryMs);
            return;
        }
        // 预算耗尽只转 following，不再强制跳动（ChatACP finishHydration）。
        SetMode(Mode.Following);
    }

    private void CancelHydration()
    {
        _hydrationGeneration++;     // 让已入队的旧回调失效
        _hydrationTimer?.Stop();
    }

    // ── 打断条件（对齐 ChatACP 的 intent 监听）──

    private void RaiseIntent(IntentKind kind)
    {
        // 用户已接管滚动：把吸收收缩用的底部留白交还，避免旧回合的空白拖到新位置。
        ResetShrinkReserve();
        SafeInvoke(ScrollIntent, _host, kind, "intent");
    }

    private void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        RaiseIntent(IntentKind.Wheel);
        if (_mode == Mode.Hydrating)
        {
            // 首屏保护窗内用户先滚了：立刻交还控制权，后续流式分片不得再执行 JumpToEnd。
            // 首屏贴底只保护「用户还没表达意图」的那段窗口。
            CancelHydration();
            _followTimer.Stop();
            if (e.Delta.Y > 0)
            {
                _wheelWantsFollow = false;
                SetMode(Mode.Browsing);
            }
            else if (e.Delta.Y < 0)
            {
                if (AtTrueEnd)
                {
                    _wheelWantsFollow = false;
                    SetMode(Mode.Following);
                }
                else
                {
                    _wheelWantsFollow = true;
                    SetMode(Mode.Browsing);
                }
            }
            return;
        }
        // 模式先按原有语义收口（滚轮表达了明确意图），随后再决定是否给分格滚轮插值。
        if (e.Delta.Y > 0)
        {
            _wheelWantsFollow = false;
            Browse();               // 向上滚：永远算离开底部
        }
        else if (e.Delta.Y < 0)
        {
            // 下滚只代表「想看更新的内容」。回到 following 必须真的看到最后一行；
            // 估算底距在虚拟化面板上不可信，先记下意图，等布局落定后的 ScrollChanged 再判。
            if (AtTrueEnd)
            {
                _wheelWantsFollow = false;
                SetMode(Mode.Following);
            }
            else
            {
                _wheelWantsFollow = true;
                SetMode(Mode.Browsing);
            }
        }
        if (TrySmoothWheel(e)) e.Handled = true;
    }

    /// <summary>
    /// 分格滚轮插值：一格的位移摊到 ~120 ms 内追上，避免一帧跳一整格。
    /// 精度滚动（小数 delta）、带修饰键、指针落在内层滚动容器（代码块 / 内嵌面板）时一律交给原生。
    /// </summary>
    private bool TrySmoothWheel(PointerWheelEventArgs e)
    {
        if (MotionOff) return false;
        if (e.KeyModifiers != KeyModifiers.None) return false;
        if (!IsNotchWheel(e.Delta.Y)) return false;
        if (HasInnerScrollable(e.Source as Visual)) return false;
        var max = MaxOffset;
        if (max <= 1) return false;
        var from = _wheelSmoothing ? _wheelTarget : _host.Offset.Y;
        var target = WheelTargetFor(from, e.Delta.Y, max);
        if (Math.Abs(target - _host.Offset.Y) < 0.5 && !_wheelSmoothing) return false;
        _wheelTarget = target;
        // 浏览态的上界就是「用户最后放下的位置」：滚轮本身就是用户在挪，必须同步上界，
        // 否则 WriteOffset 会把插值帧全部夹回起点。
        if (_mode == Mode.Browsing && (double.IsNaN(_browseCeiling) || target > _browseCeiling))
            _browseCeiling = target;
        if (!_wheelSmoothing)
        {
            _wheelSmoothing = true;
            _wheelLastTicks = 0;
            _wheelClock.Restart();
            _wheelTimer.Start();
        }
        return true;
    }

    private void WheelTick()
    {
        if (_disposed || !_wheelSmoothing)
        {
            _wheelTimer.Stop();
            _wheelSmoothing = false;
            return;
        }
        var ticks = _wheelClock.Elapsed.Ticks;
        var rawDt = _wheelLastTicks == 0 ? WheelFrameMs : (ticks - _wheelLastTicks) * 1000.0 / Stopwatch.Frequency;
        _wheelLastTicks = ticks;
        var dt = rawDt > 0 ? Math.Min(MaxDtMs, rawDt) : WheelFrameMs;
        var current = _host.Offset.Y;
        var k = 1 - Math.Exp(-dt / WheelTauMs);
        var next = current + (_wheelTarget - current) * k;
        if (Math.Abs(_wheelTarget - next) < 0.5)
        {
            WriteOffset(_wheelTarget, "wheel");
            _wheelSmoothing = false;
            _wheelTimer.Stop();
            return;
        }
        WriteOffset(next, "wheel");
    }

    private void StopWheelSmoothing()
    {
        _wheelSmoothing = false;
        _wheelTimer.Stop();
    }

    /// <summary>鼠标滚轮一格 ≈ |delta|=1；触控板是高频率小数 delta，交给原生（本来就连续）。</summary>
    internal static bool IsNotchWheel(double deltaY) =>
        Math.Abs(deltaY) >= 0.9 && Math.Abs(deltaY) <= 3.0;

    /// <summary>Avalonia 的 <c>Delta.Y &gt; 0</c> 是向上滚：偏移应当减小。</summary>
    internal static double WheelTargetFor(double baseOffset, double deltaY, double maxOffset) =>
        Math.Clamp(baseOffset - deltaY * WheelStepPx, 0, Math.Max(0, maxOffset));

    /// <summary>指针下方（宿主之前）还有别的 ScrollViewer：滚轮属于内层容器，不做插值。</summary>
    private bool HasInnerScrollable(Visual? source)
    {
        for (var visual = source; visual is not null && !ReferenceEquals(visual, _host);
             visual = visual.GetVisualParent())
        {
            if (visual is ScrollViewer) return true;
        }
        return false;
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _pointerActive = true;
        _pointerStartTop = _host.Offset.Y;
        _pointerStartPoint = e.GetPosition(_host);
        _dragIntentRaised = false;
        // 拖动滚动条 / 选中文本时滚轮插值必须让位：保持 1:1。
        StopWheelSmoothing();

        // 滚动条上的按下（Thumb 拖动起点 / Track 翻页）本身就是滚动意图。若等到 4px
        // 拖动阈值才结束保护窗，按下与阈值之间的流式分片仍会执行 JumpToEnd，
        // 把刚点到的位置拽回末尾。
        if (_mode == Mode.Hydrating && e.Source is Visual source && IsHostScrollBar(source))
        {
            CancelHydration();
            _followTimer.Stop();
            _wheelWantsFollow = false;
            SetMode(AtTrueEnd ? Mode.Following : Mode.Browsing);
        }
    }

    /// <summary>指针来源是否落在宿主自己的纵向滚动条上（排除工具输出等嵌套滚动条）。</summary>
    private bool IsHostScrollBar(Visual source)
    {
        var sawBar = source is ScrollBar;
        for (var visual = source.GetVisualParent(); visual is not null; visual = visual.GetVisualParent())
        {
            if (visual is ScrollBar)
            {
                sawBar = true;
                continue;
            }
            if (visual is ScrollViewer viewer)
                return sawBar && ReferenceEquals(viewer, _host);
        }
        return false;
    }

    /// <summary>
    /// 指针拖动超过阈值才算「用户在拖」：单击（复制 / 展开 / 滚动条轻点）不打断跟随，
    /// 但滚动条拖动、文本选择这类主动滚动必须让布局锚定让路。
    /// 只认指针移动，不认偏移变化：锚点自己写的偏移不能让锚点取消自己。
    /// </summary>
    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_pointerActive || _dragIntentRaised || _pointerStartPoint is not { } start) return;
        var now = e.GetPosition(_host);
        if (Math.Abs(now.Y - start.Y) < DragIntentPixels && Math.Abs(now.X - start.X) < DragIntentPixels) return;
        _dragIntentRaised = true;
        RaiseIntent(IntentKind.PointerDrag);
        if (_mode == Mode.Hydrating)
        {
            // 拖动是明确的阅读意图：结束首屏贴底保护窗，流式追加不得再把视口拽回末尾。
            CancelHydration();
            _followTimer.Stop();
            SetMode(Mode.Browsing);
        }
    }

    private void OnPointerReleased(object? sender, PointerEventArgs e)
    {
        if (!_pointerActive) return;
        _pointerActive = false;
        _pointerStartPoint = null;
        // 向下拖到底只在松手时兑现 following：拖动中途恢复跟随会被流式追帧拽走。
        if (_mode == Mode.Browsing && _host.Offset.Y - _pointerStartTop > 0.5 && AtTrueEnd)
            SetMode(Mode.Following);
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (_mode == Mode.Hydrating)
        {
            // 键盘同样是明确的用户意图：先结束首屏保护窗，再按浏览态规则处理。
            CancelHydration();
            _followTimer.Stop();
        }
        switch (e.Key)
        {
            case Key.Home or Key.Up or Key.PageUp:
                RaiseIntent(IntentKind.Key);
                Browse();
                break;
            case Key.End or Key.Down or Key.PageDown:
                RaiseIntent(IntentKind.Key);
                if (AtTrueEnd)
                {
                    _wheelWantsFollow = false;
                    SetMode(Mode.Following);
                }
                else
                {
                    _wheelWantsFollow = true;
                    SetMode(Mode.Browsing);
                }
                break;
        }
    }

    private void OnScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_disposed) return;

        // 内容收缩吸收：思考结束收成单行 / 工具收起会让内容高度骤减，ScrollViewer 随即把
        // 偏移夹到新底部，已读内容整体下移（与流式追底合在一起就是来回滚）。
        // 这里只补一段等量底部留白撑住 extent：折叠外观保持原样，视口不动；
        // 后续内容增长时留白按增长量回吐，视图也不会二次跳。
        //
        // 内容变化量 = 本拍 Extent 变化 − 本拍自己追加的留白变化。不能拿
        // `Extent − Padding` 直接当内容高度：留白写完到进 Extent 之间有一拍延迟，
        // 那一拍会被误判成收缩，等留白生效又会被误判成增长，刚补的留白当场被收回。
        var reserveDelta = _shrinkReserve - _shrinkReserveSeen;
        _shrinkReserveSeen = _shrinkReserve;
        var contentDelta = e.ExtentDelta.Y - reserveDelta;
        if (Services.StartTrace.Enabled)
            Services.StartTrace.Mark($"scroll.changed d={e.OffsetDelta.Y:0} ext={e.ExtentDelta.Y:0} " +
                                      $"cd={contentDelta:0} off={_host.Offset.Y:0} max={MaxOffset:0} " +
                                      $"reserve={_shrinkReserve:0} ceiling={_browseCeiling:0} " +
                                      $"self={_lastSelfOffset:0} mode={_mode} hold={_layoutHold}");

        // 驱动方（滚轮 / 拖动 / 滚动条）把视口挪了：浏览态的自动写入上限跟着用户的位置走。
        // 夹回（收缩把偏移顶到新底部）不算用户意图，不能借此抬高上限。
        // 本拍自己追加的底部留白同样不是用户位移：吸收夹回的那一拍 ScrollChanged
        // 是 d=0 / ext=+留白，若把它当用户移动，上界会被改写成夹回后的位置，
        // 随后的还原就被这个被压低的上界挡住——读者因此停在夹回处（视频里的「被滚下来」）。
        if (_mode == Mode.Browsing
            && Math.Abs(reserveDelta) < 0.5
            && Math.Abs(e.OffsetDelta.Y) > 0.5
            && (double.IsNaN(_lastSelfOffset) || Math.Abs(_host.Offset.Y - _lastSelfOffset) > 0.5)
            && !(contentDelta < -0.5 && e.OffsetDelta.Y < -0.5))
        {
            _browseCeiling = _host.Offset.Y;
        }
        if (_layoutHold == 0 && _mode != Mode.Hydrating)
        {
            // 夹回判定：ScrollViewer 只在「位移前的偏移超过新的最大偏移」时改写偏移，
            // 且一定写成新的最大偏移。此时差值就是被夹回的量；无论之前完全贴底还是
            // 追帧尚未收敛，把这部分补成底部留白，视口就不动。
            // 虚拟化重估与 ScrollIntoView 跳转不会同时满足「当前偏移 == 新底部」且
            // 「旧偏移 > 新底部」这两条，不会被误吸收。
            var oldOffset = _host.Offset.Y - e.OffsetDelta.Y;
            var maxOffset = MaxOffset;
            var clampedToFloor = contentDelta < -0.5
                                 && e.OffsetDelta.Y < -0.5
                                 && Math.Abs(_host.Offset.Y - maxOffset) <= 1
                                 && oldOffset > maxOffset + 1;
            if (clampedToFloor)
            {
                ReserveBottom(-e.OffsetDelta.Y);
                AbsorbShrink(oldOffset);
            }
            else if (contentDelta > 0.5 && _shrinkReserve > 0)
            {
                // 还原待办期间不回吐：那时留白要撑住夹回前的底部，偏移还没回到原位。
                // 先把增长量记账，还原兑现时再按量交还，否则这段留白会一直多留。
                if (double.IsNaN(_pendingRestoreOffset))
                    SetShrinkReserve(_shrinkReserve - Math.Min(contentDelta, _shrinkReserve));
                else
                    _deferredReclaim += contentDelta;
            }
        }

        // 锚定期间的高度变化是用户自己改的：不追底、也不改三态。
        if (_layoutHold > 0) return;
        if (_mode == Mode.Hydrating) return;

        // 内容变高（流式分片 / 抽屉文本增长）在跟随态继续追；浏览态不拽回。
        // 用扣掉留白变化的内容增量：留白本身抬高 Extent 不该启动追帧，否则视口会追进留白。
        if (contentDelta > 0.5 && _mode == Mode.Following) StartFollow(FollowConvergeFrames);

        // 三态只由用户输入改写。虚拟化面板的 Extent 是「已实现行平均高度 × 未实现条数」
        // 的估算，滚动时均值本身在变，Extent 会漂移几千像素；拿它判断「到底」并恢复
        // following，会把只是路过底部的读者在下一次流式追加时一路拽到新底部。
        if (!_pointerActive)
        {
            // 滚轮 / PageDown 表达过「想回到底部」：只有真的看到最后一行才兑现。
            // 只在这格滚动确实向下走时才问真实末尾：流式追加每片都会触发 ScrollChanged，
            // 标志位未兑现时不该每片都扫一遍末行容器。
            if (_wheelWantsFollow && e.OffsetDelta.Y > 0.5 && AtTrueEnd)
            {
                _wheelWantsFollow = false;
                SetMode(Mode.Following);
            }
            return;
        }

        // 指针拖拽：向上拖离开底部转 browsing。向下拖到真正的末尾只在松手时兑现
        //（OnPointerReleased），拖动中途恢复 following 会被流式追帧在手指下拽走。
        var moved = _host.Offset.Y - _pointerStartTop;
        if (moved < -0.5)
        {
            _wheelWantsFollow = false;
            if (_mode != Mode.Browsing) Browse();
        }
    }
}
