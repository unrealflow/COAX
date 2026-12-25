using System.Collections.Specialized;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Coax.Desktop.Controls;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

public partial class LegacyTerminalPanel : UserControl
{
    /// <summary>滚轮一格滚多少行（VS Code 终端默认 3 行/格）。</summary>
    private const double WheelLinesPerNotch = 3;

    /// <summary>光标闪烁半周期（xterm 默认 600 ms，与 VS Code 终端一致）。</summary>
    private const int CursorBlinkMs = 600;

    private TerminalViewModel? _vm;
    private ScrollViewer? _scroller;
    private TerminalKeySink? _sink;
    private ItemsControl? _items;
    private Border? _body;
    private Grid? _searchBar;
    private TextBox? _searchBox;
    private Border? _pasteBar;
    private TextBlock? _pasteLabel;
    private Border? _imeOverlay;
    private TextBlock? _imeText;
    private Border? _sticky;
    private TextBlock? _stickyText;
    private int[] _stickyStarts = [];
    private bool _stickyVisible;
    private int _stickyIndex = -1;
    /// <summary>隐藏输入框模板里的 presenter：模板只建一次，缓存后不必每拍遍历视觉树。</summary>
    private TextPresenter? _imePresenter;
    private readonly DispatcherTimer _imePoll = new() { Interval = TimeSpan.FromMilliseconds(60) };

    private readonly DispatcherTimer _blink = new() { Interval = TimeSpan.FromMilliseconds(CursorBlinkMs) };

    private double _cellW;
    private double _cellH;

    /// <summary>拖选锚点（行/列）；行 -1 = 未在拖选。</summary>
    private (int Row, int Col) _dragAnchor = (-1, -1);
    private int _lastClickRow = -1;
    private int _clickStreak;

    /// <summary>待确认的多行粘贴（等用户在确认条上点「粘贴」）。</summary>
    private string? _pendingPaste;

    /// <summary>Ctrl+悬停命中的链接（OSC 8）；只有 http/https 会真的打开。</summary>
    private string _hoverLink = "";
    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);

    /// <summary>上一次可见性采样的值（在 false→true 时把键盘交给终端）。</summary>
    private bool _wasVisible;

    public LegacyTerminalPanel()
    {
        InitializeComponent();
        // 屏幕阅读器读到的控件名与实时区域级别（R9）；文本经 AutomationText 的 Value 模式给出。
        AutomationProperties.SetName(this, "Terminal");
        AutomationProperties.SetLiveSetting(this, AutomationLiveSetting.Polite);
        _sink = this.FindControl<TerminalKeySink>("TermKeySink");
        if (_sink is not null)
        {
            _sink.RawText += OnSinkText;
            _sink.RawKey += OnSinkKey;
            _sink.GotFocus += (_, _) => SetFocus(true);
            _sink.LostFocus += (_, _) => SetFocus(false);
        }
        _blink.Tick += (_, _) => BlinkTick();
        _blink.Interval = TimeSpan.FromMilliseconds(CursorBlinkMs);
        // 终端正文的按下可能被 ScrollViewer / 行控件先标成 handled，XAML 上的冒泡处理器就收不到；
        // 在面板的隧道阶段先接一拍，保证点正文能把键盘交回终端。
        AddHandler(PointerPressedEvent, OnTerminalPointerPressed, RoutingStrategies.Tunnel,
            handledEventsToo: true);
        AddHandler(PointerWheelChangedEvent, OnTerminalWheel, RoutingStrategies.Tunnel,
            handledEventsToo: true);
        // 拖入文件：路径按 shell 习惯加引号后粘贴（R2）。
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnTerminalDragOver);
        AddHandler(DragDrop.DropEvent, OnTerminalDrop);
    }

    private void OnTerminalDragOver(object? sender, DragEventArgs e)
    {
        var files = e.DataTransfer?.TryGetFiles();
        e.DragEffects = files is not null && files.Any() ? DragDropEffects.Copy : DragDropEffects.None;
    }

    private void OnTerminalDrop(object? sender, DragEventArgs e)
    {
        var files = e.DataTransfer?.TryGetFiles();
        var paths = files?.Select(item => item.Path.LocalPath)
            .Where(path => !string.IsNullOrEmpty(path)).ToArray();
        if (paths is null || paths.Length == 0) return;
        var text = string.Join(' ', paths.Select(path => path.Contains(' ') ? "\"" + path + "\"" : path));
        _vm?.SendPaste(text);
        e.Handled = true;
        _sink?.Focus();
    }

    /// <summary>已实现（可见 / 缓存）的正文行，供 a11y 逐行子节点使用（R9）。</summary>
    internal IEnumerable<TerminalRowView> RealizedRows() =>
        this.GetVisualDescendants().OfType<TerminalRowView>().Take(AutomationLineLimit);

    private TerminalViewModel? Vm => _vm;

    /// <summary>拖放探针的诊断入口：确认面板实际持有的 VM 与主终端是否为同一实例。</summary>
    internal TerminalViewModel? VmForProbe => _vm;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        BindViewModel();
    }

    /// <summary>
    /// 把 DataContext 上的 <see cref="TerminalViewModel"/> 接成当前 VM：退订旧的、订阅新的并初始化控件句柄。
    /// 除 DataContextChanged 外，挂载时也要补一次——继承来的 DataContext 在挂载路径上可能不发变化通知，
    /// 只靠前者会让 <c>_vm</c> 停在 null，拖放、可见性启动与选区订阅都会静默失效。
    /// </summary>
    private void BindViewModel()
    {
        if (_vm is not null)
        {
            _vm.Lines.CollectionChanged -= OnLinesChanged;
            _vm.BellReceived -= OnBell;
            _vm.ScrollToLineRequested -= ScrollToLine;
            _vm.PromptBlocksChanged -= OnPromptBlocksChanged;
        }
        _vm = DataContext as TerminalViewModel;
        if (_vm is not null)
        {
            _vm.Lines.CollectionChanged += OnLinesChanged;
            _vm.BellReceived += OnBell;
            _vm.ScrollToLineRequested += ScrollToLine;
            _vm.PromptBlocksChanged += OnPromptBlocksChanged;
            _stickyStarts = [];
            _following = true;
            _pinning = false;
            _scroller = this.FindControl<ScrollViewer>("TermScroller");
            _items = this.FindControl<ItemsControl>("TermItems");
            _body = this.FindControl<Border>("TermBody");
            _searchBar = this.FindControl<Grid>("TermSearchBar");
            _searchBox = this.FindControl<TextBox>("TermSearchBox");
            _pasteBar = this.FindControl<Border>("TermPasteConfirm");
            _pasteLabel = this.FindControl<TextBlock>("TermPasteText");
            _imeOverlay = this.FindControl<Border>("TermImeOverlay");
            _imeText = this.FindControl<TextBlock>("TermImeText");
            _sticky = this.FindControl<Border>("TermSticky");
            _stickyText = this.FindControl<TextBlock>("TermStickyText");
            _imePoll.Tick -= OnImePoll;
            _imePoll.Tick += OnImePoll;
            _imePoll.Start();
            if (_scroller is not null)
            {
                _scroller.SizeChanged -= OnTermSized;
                _scroller.SizeChanged += OnTermSized;
                _scroller.ScrollChanged -= OnScrolled;
                _scroller.ScrollChanged += OnScrolled;
            }
            TerminalSettings.Changed -= OnTerminalSettingsChanged;
            TerminalSettings.Changed += OnTerminalSettingsChanged;
            // PTY 等面板真正可见再起：右栏关着时恢复出来的终端页签不该在后台拉起 shell。
            if (IsEffectivelyVisible) _vm.EnsureStarted();
            AttachWindowHandle();
            Dispatcher.UIThread.Post(ApplyGridSize, DispatcherPriority.Loaded); // 首帧按真实面板尺寸换算 cols/rows
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_vm is null) BindViewModel();
        // IsEffectivelyVisible 是普通属性（没有可订阅的变更通知），用布局回调采边沿：
        // 页签被切到前台（点页签 / 新建页签 / 打开右栏）后把键盘交给终端。
        LayoutUpdated -= OnLayoutForVisibility;
        LayoutUpdated += OnLayoutForVisibility;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        LayoutUpdated -= OnLayoutForVisibility;
        _blink.Stop();
        _imePoll.Stop();
        if (_vm is not null)
        {
            _vm.Lines.CollectionChanged -= OnLinesChanged;
            _vm.BellReceived -= OnBell;
            _vm.ScrollToLineRequested -= ScrollToLine;
        }
        TerminalSettings.Changed -= OnTerminalSettingsChanged;
        if (_scroller is not null)
        {
            _scroller.SizeChanged -= OnTermSized;
            _scroller.ScrollChanged -= OnScrolled;
        }
    }

    /// <summary>字体族 / 字号 / 行高变化：网格（PTY 尺寸）随字体一起重算。</summary>
    private void OnTerminalSettingsChanged() => Dispatcher.UIThread.Post(ApplyGridSize, DispatcherPriority.Loaded);

    /// <summary>把主窗口句柄交给 conhost（R2 的 ConptyReparentPseudoConsole）。</summary>
    private void AttachWindowHandle()
    {
        var handle = TopLevel.GetTopLevel(this)?.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (handle != IntPtr.Zero) _vm?.AttachWindow(handle);
    }

    private void OnLayoutForVisibility(object? sender, EventArgs e)
    {
        var visible = IsEffectivelyVisible;
        if (visible == _wasVisible) return;
        _wasVisible = visible;
        _vm?.SetVisible(visible);
        if (visible) AttachWindowHandle();
        // 用户正在别的输入框里打字时不抢焦点。
        if (visible) Dispatcher.UIThread.Post(FocusSinkIfIdle, DispatcherPriority.Loaded);
        // 光标闪烁只在可见 + 允许动效时跑（关闭动效 → 常亮，空闲 CPU 归零）。
        if (visible && MotionPolicy.Enabled) _blink.Start();
        else _blink.Stop();
    }

    private void BlinkTick()
    {
        if (!MotionPolicy.Enabled || !IsEffectivelyVisible)
        {
            _blink.Stop();
            return;
        }
        _vm?.AdvanceCursorBlink();
    }

    /// <summary>面板焦点进出：失焦画半透明光标，并按 DECSET ?1004 上报。</summary>
    private void SetFocus(bool focused)
    {
        if (_vm is null || _vm.Focused == focused) return;
        _vm.Focused = focused;
        _vm.SendFocus(focused);
        if (focused) _blink.Start();
    }

    /// <summary>点终端正文（隧道阶段先接一拍，子控件标 handled 也能收到）。</summary>
    private void OnTerminalPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_body is null || _sink is null) return;
        var kind = e.GetCurrentPoint(this).Properties.PointerUpdateKind;
        if (kind == PointerUpdateKind.RightButtonPressed)
        {
            if (e.Source is not Visual right || !right.GetSelfAndVisualAncestors().Contains(_body)) return;
            HandleRightClick(e);
            return;
        }
        if (kind != PointerUpdateKind.LeftButtonPressed) return;
        if (e.Source is not Visual source) return;
        if (!source.GetSelfAndVisualAncestors().Contains(_body)) return;
        if (!_sink.IsFocused) _sink.Focus();
    }

    /// <summary>
    /// 右键行为（R1）：<c>default</c> 交给 ContextMenu，其余按 <c>copyPaste</c> /
    /// <c>paste</c> / <c>selectWord</c> / <c>nothing</c> 执行并吃掉事件。
    /// </summary>
    private void HandleRightClick(PointerPressedEventArgs e)
    {
        var behavior = TerminalSettings.RightClickBehavior;
        if (behavior == "default" || _vm is null) return;
        e.Handled = true;
        _sink?.Focus();
        switch (behavior)
        {
            case "copyPaste":
                if (_vm.HasSelection) _ = CopySelectionAsync();
                else _ = PasteClipboardAsync();
                break;
            case "paste":
                _ = PasteClipboardAsync();
                break;
            case "selectWord":
            {
                var (row, col) = CellAt(e);
                if (row < 0 || row >= _vm.Lines.Count) break;
                var text = _vm.Lines[row].Text;
                if (text.Length == 0) break;
                var (start, end) = WordBounds(text, Math.Clamp(col, 0, text.Length));
                _vm.BeginSelection(row, start);
                _vm.ExtendSelection(row, Math.Max(start, end - 1));
                break;
            }
        }
    }

    /// <summary>没有别处在输入时，把键盘落到终端。</summary>
    private void FocusSinkIfIdle()
    {
        if (_sink is null) return;
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        if (focused is Visual visual)
        {
            if (visual.GetSelfAndVisualAncestors().Any(a => a is TerminalPanel)) return;
            // 输入框 / 搜索框里正在打字：等用户点到终端再切。
            if (visual is TextBox) return;
        }
        _sink.Focus();
    }

    private int _scrollPostQueued;
    /// <summary>视图在贴底跟随（刷屏常态）：此时不计算 sticky，避免中间态每帧切换可见性。</summary>
    private bool _following = true;
    /// <summary>本帧刚发起过 ScrollToEnd，随后的滚动事件属于这次贴底的中间态。</summary>
    private bool _pinning;

    private void OnLinesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // 输出到达只把视图贴回末尾（终端跟 shell 的滚动语义一致，没有「浏览态」）。
        // 一次帧里的多批输出合成一个 post：每批都排一次贴底会在刷屏时把 UI 线程压满，
        // 帧间隔被拉到 32 ms（§1.1 持续输出门槛）。
        if (Interlocked.Exchange(ref _scrollPostQueued, 1) != 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _scrollPostQueued, 0);
            _pinning = true;
            _scroller?.ScrollToEnd();
            NotifyAutomationText();
            UpdateStickyHeader();
        });
    }

    // ───────────────────────── sticky scroll（R3）─────────────────────────

    /// <summary>滚动时把当前命令的提示符行钉在顶部（VS Code 的 sticky scroll 同义）。</summary>
    private void OnScrolled(object? sender, ScrollChangedEventArgs e)
    {
        if (_scroller is null) return;
        var max = Math.Max(0, _scroller.Extent.Height - _scroller.Viewport.Height);
        var atBottom = max - _scroller.Offset.Y <= Math.Max(2, _cellH * 1.5);
        if (atBottom)
        {
            _following = true;
            _pinning = false;
            HideSticky();
            return;
        }
        if (_pinning) _pinning = false;
        else if (e.OffsetDelta.Y != 0) _following = false;
        if (_following)
        {
            HideSticky();
            return;
        }
        UpdateStickyHeader();
    }

    private void OnPromptBlocksChanged()
    {
        _stickyStarts = _vm?.PromptStarts.ToArray() ?? [];
        _stickyIndex = -1;
        UpdateStickyHeader();
    }

    private void HideSticky()
    {
        _stickyIndex = -1;
        if (!_stickyVisible || _sticky is null) return;
        _stickyVisible = false;
        _sticky.IsVisible = false;
    }

    /// <summary>
    /// 视口第一行落在某个命令块内部时，把该块起始的提示符行显示在顶部；
    /// 提示符行本身可见、或视图贴底跟随时不钉。贴底是刷屏的常态路径，这里先做常数级早退，
    /// 避免每帧遍历命令块 / 物化行文本。
    /// </summary>
    private void UpdateStickyHeader()
    {
        if (_sticky is null || _stickyText is null || _vm is null || _scroller is null || _cellH <= 0)
            return;
        if (_following)
        {
            HideSticky();
            return;
        }
        var max = Math.Max(0, _scroller.Extent.Height - _scroller.Viewport.Height);
        // 跟随时「贴底」是每次追加行后的中间态（下一拍才 ScrollToEnd），阈值要覆盖一行以上。
        if (max - _scroller.Offset.Y <= Math.Max(2, _cellH * 1.5))
        {
            HideSticky();
            return;
        }
        if (_stickyStarts.Length == 0) _stickyStarts = _vm.PromptStarts.ToArray();
        if (_stickyStarts.Length == 0)
        {
            HideSticky();
            return;
        }
        var first = (int)Math.Floor(Math.Max(0, _scroller.Offset.Y) / _cellH);
        var index = -1;
        foreach (var start in _stickyStarts)
        {
            if (start > first) break;
            index = start;
        }
        if (index <= first || index < 0 || index >= _vm.Lines.Count)
        {
            HideSticky();
            return;
        }
        if (index == _stickyIndex && _stickyVisible) return;
        var text = _vm.Lines[index].Text.TrimEnd();
        if (text.Length == 0)
        {
            HideSticky();
            return;
        }
        _stickyIndex = index;
        _stickyText.Text = text;
        if (_stickyVisible) return;
        _stickyVisible = true;
        _sticky.IsVisible = true;
    }

    // ───────────────────────── 可访问缓冲（R9）─────────────────────────

    /// <summary>可访问缓冲只暴露最近 200 行：屏幕阅读器逐行朗读，整段 5000 行没有意义。</summary>
    internal const int AutomationLineLimit = 200;

    private long _a11yNotifyTicks;
    private string? _a11yLast;

    protected override AutomationPeer OnCreateAutomationPeer() => new TerminalAutomationPeer(this);

    /// <summary>最近 <see cref="AutomationLineLimit"/> 行的纯文本（UIA Value 模式读取）。</summary>
    internal string AutomationText()
    {
        var lines = _vm?.Lines;
        if (lines is null || lines.Count == 0) return "";
        var start = Math.Max(0, lines.Count - AutomationLineLimit);
        var sb = new StringBuilder();
        for (var i = start; i < lines.Count; i++) sb.Append(lines[i].Text).Append('\n');
        return sb.ToString();
    }

    /// <summary>值变更通知最多每秒一次：刷屏时不向 UIA 客户端灌事件。</summary>
    private void NotifyAutomationText()
    {
        if (ControlAutomationPeer.FromElement(this) is not TerminalAutomationPeer peer) return;
        var now = Environment.TickCount64;
        if (now - _a11yNotifyTicks < 1000) return;
        _a11yNotifyTicks = now;
        var text = AutomationText();
        if (string.Equals(text, _a11yLast, StringComparison.Ordinal)) return;
        peer.RaiseValueChanged(_a11yLast, text);
        _a11yLast = text;
    }

    // ───────────────────────── 尺寸回流 ─────────────────────────

    private void OnTermSized(object? sender, SizeChangedEventArgs e) => ApplyGridSize();

    /// <summary>
    /// 用与输出行同字体的探针量出单元格宽高，把面板像素尺寸换算成字符网格后下发
    /// （`TerminalHost.Resize` 之前没有任何调用方，shell 一直以为自己是 120x30）。
    /// 字体族 / 字号 / 行高来自 <see cref="TerminalSettings"/>，与行渲染共用同一份测量。
    /// </summary>
    private void ApplyGridSize()
    {
        if (_vm is null || _scroller is null) return;
        var w = _scroller.Bounds.Width - 8;   // Padding=4 两侧
        var h = _scroller.Bounds.Height - 8;
        if (w <= 20 || h <= 20) return;

        var themeSize = this.TryFindResource("CoaxFsMono", out var fs) && fs is double d ? d : 12.5;
        var fontSize = TerminalSettings.FontSize > 0 ? TerminalSettings.FontSize : themeSize;
        var (cellW, cellH) = TerminalRowView.MeasureCell(TerminalSettings.FontFamily, fontSize,
            TerminalSettings.LineHeight);
        if (cellW < 1 || cellH < 1) return;
        // 行容器按设备像素向上取整（19.175 -> 20），行数与命中测试都用取整后的高度，
        // 否则 rows 行会比视口高出零点几像素 × 行数，空终端也显示滚动条并压在底部。
        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        var rowH = TerminalRowView.RoundRowHeight(cellH, scale);
        _cellW = cellW;
        _cellH = rowH;

        var cols = TerminalSettings.FixedDimensions
            ? TerminalSettings.FixedColumns
            : Math.Clamp((int)(w / cellW), 20, 400);
        var rows = TerminalSettings.FixedDimensions
            ? TerminalSettings.FixedRows
            : Math.Clamp((int)(h / rowH), 6, 200);
        _vm.Resize(cols, rows);
        UpdateStickyHeader();
    }

    // ───────────────────────── 选区（字符级 / 双击选词 / Alt 列选择）─────────────────────────

    /// <summary>点终端正文：开始拖选并把键盘交还给落点输入框。</summary>
    private void OnTermBodyPressed(object? sender, PointerPressedEventArgs e)
    {
        _sink?.Focus();
        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed) return;
        if (_vm is null) return;

        // 终端开了鼠标上报（vim / htop 等）：把点击交给远端，本地不选。
        if (_vm.MouseTracking && _body is not null)
        {
            var (mr, mc) = CellAt(e);
            var screenRow = _vm.ScreenRowOf(mr);
            if (screenRow >= 0 && mc >= 0)
            {
                _vm.SendMouse(0, mc, screenRow, release: false, motion: false);
                e.Pointer.Capture(_body);
                e.Handled = true;
                return;
            }
        }

        var (row, col) = CellAt(e);

        // Ctrl+点击链接：OSC 8 与普通文本嗅探共用；URL 走系统浏览器，文件引用交给文件查看器。
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && row >= 0
            && _vm.LinkAt(row, col) is { Length: > 0 } link)
        {
            OpenLink(link);
            e.Handled = true;
            return;
        }

        _vm.ColumnSelect = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
        if (row < 0)
        {
            _vm.ClearSelection();
            _dragAnchor = (-1, -1);
            e.Handled = true;
            return;
        }

        // 双击选词、三击选行（VS Code 终端同义）。
        if (row == _lastClickRow && e.ClickCount > 1) _clickStreak = Math.Min(3, _clickStreak + 1);
        else _clickStreak = Math.Min(3, Math.Max(1, e.ClickCount));
        _lastClickRow = row;

        if (_clickStreak == 2)
        {
            var (start, end) = WordBounds(_vm.Lines[row].Text, col);
            _vm.BeginSelection(row, start);
            _vm.ExtendSelection(row, end);
            _dragAnchor = (-1, -1);
            e.Handled = true;
            return;
        }
        if (_clickStreak >= 3)
        {
            _vm.SelectLines(row, row);
            _dragAnchor = (-1, -1);
            e.Handled = true;
            return;
        }

        _vm.BeginSelection(row, col);
        _dragAnchor = (row, col);
        e.Pointer.Capture(_body ?? (IInputElement)this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_vm is null) return;

        // 鼠标上报（拖拽模式）：按钮 0 左键 + motion 位。
        if (_vm.MouseTracking && _dragAnchor.Row < 0 && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            var (mr, mc) = CellAt(e);
            var screenRow = _vm.ScreenRowOf(mr);
            if (screenRow >= 0 && mc >= 0)
            {
                _vm.SendMouse(0, mc, screenRow, release: false, motion: true);
                return;
            }
        }

        if (_dragAnchor.Row < 0)
        {
            // Ctrl+悬停：命中 OSC 8 链接时给手型光标（VS Code 同义）。
            if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
            {
                var (hr, hc) = CellAt(e);
                var link = hr >= 0 ? _vm.LinkAt(hr, hc) : "";
                _hoverLink = link;
                Cursor = link.Length > 0 ? HandCursor : Cursor.Default;
            }
            else if (_hoverLink.Length > 0)
            {
                _hoverLink = "";
                Cursor = Cursor.Default;
            }
            return;
        }
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _dragAnchor = (-1, -1);
            return;
        }
        var (row, col) = CellAt(e);
        if (row >= 0) _vm.ExtendSelection(row, col);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_vm is { MouseTracking: true } && _dragAnchor.Row < 0)
        {
            var (mr, mc) = CellAt(e);
            var screenRow = _vm.ScreenRowOf(mr);
            if (screenRow >= 0 && mc >= 0) _vm.SendMouse(0, mc, screenRow, release: true, motion: false);
        }
        _dragAnchor = (-1, -1);
        e.Pointer.Capture(null);
    }

    /// <summary>从命中的可视元素上溯到终端行容器，取行下标与字符列。</summary>
    private (int Row, int Col) CellAt(PointerEventArgs e)
    {
        if (_vm is null || e.Source is not Visual source) return (-1, -1);
        Visual? rowHost = null;
        for (var v = source; v is not null && v != this; v = v.GetVisualParent())
        {
            if (v is Control { DataContext: TerminalRow }) { rowHost = v; break; }
        }
        if (rowHost is null) return (-1, -1);
        var row = _vm.Lines.IndexOf((TerminalRow)((Control)rowHost).DataContext!);
        if (row < 0) return (-1, -1);
        // 指针相对行容器的横坐标 → 字符列；行内正文从 x=6 起排（2px 标记条 + 4px 间距）。
        var x = e.GetPosition(rowHost).X - 6;
        var col = _cellW > 0 ? (int)Math.Floor(Math.Max(0, x) / _cellW) : 0;
        return (row, Math.Max(0, col));
    }

    private static (int Start, int End) WordBounds(string text, int col)
    {
        if (text.Length == 0) return (0, 0);
        var at = Math.Clamp(col, 0, text.Length - 1);
        if (!IsWordChar(text[at]))
        {
            // 落在空白上：选这一格空白，避免双击空白把整行选进来。
            return (at, Math.Min(text.Length, at + 1));
        }
        var start = at;
        while (start > 0 && IsWordChar(text[start - 1])) start--;
        var end = at;
        while (end < text.Length && IsWordChar(text[end])) end++;
        return (start, end);
    }

    private static bool IsWordChar(char c) =>
        !char.IsWhiteSpace(c) && c is not ('|' or '`' or '"' or '\'' or '(' or ')' or '[' or ']' or '{' or '}' or ',' or ';');

    // ───────────────────────── 滚轮 / 翻页 ─────────────────────────

    /// <summary>
    /// 滚轮：开了鼠标上报就转发给远端（vim / less）；Shift+滚轮按页翻；
    /// 其余交给 ScrollViewer 的默认行为（3 行/格由主题的 ScrollViewer 内插决定）。
    /// </summary>
    private void OnTerminalWheel(object? sender, PointerWheelEventArgs e)
    {
        if (_vm is null || _scroller is null) return;
        if (e.Source is Visual source && _body is not null &&
            !source.GetSelfAndVisualAncestors().Contains(_body)) return;

        if (_vm.MouseTracking)
        {
            var (row, col) = CellAt(e);
            var screenRow = _vm.ScreenRowOf(row);
            if (screenRow >= 0 && col >= 0)
            {
                _vm.SendWheel(e.Delta.Y > 0, col, screenRow);
                e.Handled = true;
                return;
            }
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            var page = Math.Max(1, _scroller.Viewport.Height - 2 * _cellH);
            var delta = e.Delta.Y > 0 ? -page : page;
            var max = Math.Max(0, _scroller.Extent.Height - _scroller.Viewport.Height);
            _scroller.Offset = new Vector(_scroller.Offset.X,
                Math.Clamp(_scroller.Offset.Y + delta, 0, max));
            e.Handled = true;
        }
    }

    private void ScrollByLines(int lines)
    {
        if (_scroller is null || _cellH <= 0) return;
        var max = Math.Max(0, _scroller.Extent.Height - _scroller.Viewport.Height);
        _scroller.Offset = new Vector(_scroller.Offset.X,
            Math.Clamp(_scroller.Offset.Y + lines * _cellH, 0, max));
    }

    private void ScrollToLine(int index)
    {
        if (_vm is null || _scroller is null) return;
        if (index < 0 || index >= _vm.Lines.Count) return;
        // 行高固定：未实例化时按行高直接算偏移，已实例化就让它自己 BringIntoView。
        _items?.UpdateLayout();
        if (_items?.ContainerFromIndex(index) is Control container)
        {
            container.BringIntoView();
            return;
        }
        if (_cellH > 0)
        {
            var max = Math.Max(0, _scroller.Extent.Height - _scroller.Viewport.Height);
            _scroller.Offset = new Vector(_scroller.Offset.X, Math.Clamp(index * _cellH, 0, max));
        }
    }

    // ───────────────────────── 复制 / 粘贴 / 搜索 ─────────────────────────

    private async void OnCopySelection(object? sender, RoutedEventArgs e)
    {
        try { await CopySelectionAsync(); }
        catch (Exception ex) { UiEventHandler.Report("terminal.legacy.copy", ex); }
    }

    /// <summary>复制为 HTML（R2）：保留分段前景色；失败时退回纯文本。</summary>
    private async void OnCopyHtml(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (_vm is null) return;
            var html = _vm.SelectedHtml();
            var plain = _vm.HasSelection ? _vm.SelectedText : _vm.PlainText;
            if (html.Length == 0 || HtmlClipboard.TrySet(html, plain)) return;
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is not null && plain.Length > 0) await clipboard.SetTextAsync(plain);
        }
        catch (Exception ex)
        {
            UiEventHandler.Report("terminal.legacy.copy-html", ex);
        }
    }

    /// <summary>有选中复制选中行，否则复制全文（含回滚历史）。</summary>
    private async Task CopySelectionAsync()
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null || _vm is null) return;
        var text = _vm.HasSelection ? _vm.SelectedText : _vm.PlainText;
        if (!string.IsNullOrEmpty(text)) await clipboard.SetTextAsync(text);
    }

    private async void OnPasteMenu(object? sender, RoutedEventArgs e)
    {
        try { await PasteClipboardAsync(); }
        catch (Exception ex) { UiEventHandler.Report("terminal.legacy.paste", ex); }
    }

    private void OnSelectAllMenu(object? sender, RoutedEventArgs e) => _vm?.SelectAll();

    private void OnToggleSearch(object? sender, RoutedEventArgs e)
    {
        if (_searchBar is null) return;
        _searchBar.IsVisible = !_searchBar.IsVisible;
        if (_searchBar.IsVisible) _searchBox?.Focus();
        else
        {
            if (_vm is not null) _vm.SearchText = "";
            _searchBar.IsVisible = false;
        }
    }

    private void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            GoToMatch((e.KeyModifiers & KeyModifiers.Shift) != 0 ? -1 : 1);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            if (_searchBar is not null) _searchBar.IsVisible = false;
            if (_vm is not null) _vm.SearchText = "";
            _sink?.Focus();
            e.Handled = true;
        }
    }

    private void OnSearchNext(object? sender, RoutedEventArgs e) => GoToMatch(1);

    private void OnSearchPrev(object? sender, RoutedEventArgs e) => GoToMatch(-1);

    /// <summary>最近命令（R3）：OSC 133 历史里取最近 30 条，点击写入终端但不执行（VS Code Alt+点击同义）。</summary>
    private void OnShowRecentCommands(object? sender, RoutedEventArgs e)
    {
        if (_vm is null || sender is not Control anchor) return;
        var flyout = new MenuFlyout();
        var history = _vm.History(30);
        if (history.Count == 0)
        {
            flyout.Items.Add(new MenuItem
            {
                Header = "No command history yet (enable Terminal command history in Settings)",
                IsEnabled = false,
            });
        }
        else
        {
            foreach (var record in history)
            {
                var text = record.Command;
                var header = text.Length > 72 ? text[..71] + "…" : text;
                var item = new MenuItem { Header = header };
                item.Click += (_, _) =>
                {
                    _vm.SendRaw(text);
                    _sink?.Focus();
                };
                flyout.Items.Add(item);
            }
        }
        flyout.ShowAt(anchor);
    }

    /// <summary>URL 交给系统浏览器；工作区内的 <c>path:line[:col]</c> 交给宿主的文件查看器（B1-3 / S-10）。</summary>
    private void OpenLink(string link)
    {
        if (TerminalOscPolicy.IsHttpLink(link))
        {
            if (TopLevel.GetTopLevel(this)?.Launcher is { } launcher) _ = launcher.LaunchUriAsync(new Uri(link));
            return;
        }
        if (TerminalOscPolicy.TryResolveFileReference(link, _vm?.Cwd, out _))
        {
            _vm?.RequestFileReference(link);
            return;
        }
        _vm?.Log($"[terminal] 已忽略链接：{link}");
    }

    private void GoToMatch(int direction)
    {
        var index = _vm?.FindNext(direction) ?? -1;
        if (index >= 0) ScrollToLine(index);
    }

    /// <summary>TextInput / IME 提交：原样写进 ConPTY（网格回显由 shell 负责）。</summary>
    private void OnSinkText(string text)
    {
        if (!string.IsNullOrEmpty(text)) Vm?.SendRaw(text);
    }

    /// <summary>终端键位 → VT 序列；返回 true 表示已消费（不再交给 TextBox 本地编辑）。</summary>
    private bool OnSinkKey(KeyEventArgs e)
    {
        var route = TerminalInputRouter.Route(e.Key, e.KeyModifiers, _vm?.HasSelection == true,
            TerminalSettings.SendSequences);
        switch (route.Action)
        {
            case TerminalInputAction.PassThrough:
            case TerminalInputAction.Consumed:
                return false;
            case TerminalInputAction.SendText:
                if (route.Payload is { Length: > 0 } payload) Vm?.SendRaw(payload);
                return true;
            case TerminalInputAction.CopyOrInterrupt:
                if (_vm?.HasSelection == true)
                {
                    _ = CopySelectionAsync();
                    return true;
                }
                if (route.Payload is { Length: > 0 } interrupt) Vm?.SendRaw(interrupt);
                return true;
            case TerminalInputAction.Paste:
                _ = PasteClipboardAsync();
                return true;
            case TerminalInputAction.ToggleSearch:
                OnToggleSearch(this, new RoutedEventArgs());
                return true;
            case TerminalInputAction.ClearScreen:
                Vm?.ClearScreenBuffer();
                Vm?.SendRaw(route.Payload ?? "\x0c");
                return true;
            case TerminalInputAction.Kill:
                if (_vm?.KillCommand.CanExecute(null) == true) _vm.KillCommand.Execute(null);
                return true;
            case TerminalInputAction.JumpPreviousPrompt:
                if (_vm?.JumpToPreviousPromptCommand.CanExecute(null) == true)
                    _vm.JumpToPreviousPromptCommand.Execute(null);
                return true;
            case TerminalInputAction.JumpNextPrompt:
                if (_vm?.JumpToNextPromptCommand.CanExecute(null) == true)
                    _vm.JumpToNextPromptCommand.Execute(null);
                return true;
            case TerminalInputAction.ScrollHome:
                _scroller?.ScrollToHome();
                return true;
            case TerminalInputAction.ScrollEnd:
                _scroller?.ScrollToEnd();
                return true;
            case TerminalInputAction.PageUp:
                ScrollByLines(-(int)Math.Max(1, (_scroller?.Viewport.Height ?? 300) / Math.Max(1, _cellH)));
                return true;
            case TerminalInputAction.PageDown:
                ScrollByLines((int)Math.Max(1, (_scroller?.Viewport.Height ?? 300) / Math.Max(1, _cellH)));
                return true;
            default:
                return false;
        }
    }

    private async Task PasteClipboardAsync()
    {
        if (_vm is null) return;
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null) return;
        var data = await clipboard.TryGetDataAsync();
        var text = data is null ? null : await data.TryGetTextAsync();
        if (string.IsNullOrEmpty(text)) return;

        var normalized = text.Replace("\r\n", "\r").Replace('\n', '\r');
        // 多行粘贴确认（VS Code：bracketed paste 关闭时默认先问一次）。
        if (TerminalSettings.PasteWarning && !_vm.BracketedPaste && normalized.Contains('\r'))
        {
            var lines = normalized.Count(c => c == '\r') + 1;
            _pendingPaste = normalized;
            if (_pasteBar is not null)
            {
                _pasteBar.IsVisible = true;
                if (_pasteLabel is not null)
                    _pasteLabel.Text = $"Paste {lines} lines into the terminal (contains newlines; may run immediately)";
            }
            return;
        }
        _vm.SendPaste(text);
    }

    private void OnPasteConfirm(object? sender, RoutedEventArgs e)
    {
        if (_pasteBar is not null) _pasteBar.IsVisible = false;
        if (_pendingPaste is null || _vm is null) return;
        _vm.SendPaste(_pendingPaste);
        _pendingPaste = null;
        _sink?.Focus();
    }

    private void OnPasteCancel(object? sender, RoutedEventArgs e)
    {
        if (_pasteBar is not null) _pasteBar.IsVisible = false;
        _pendingPaste = null;
        _sink?.Focus();
    }

    /// <summary>失败命令 Quick Fix（R3/R8.3）：把命令 + 输出送进会话输入框。</summary>
    private void OnQuickFixExplain(object? sender, RoutedEventArgs e) => _vm?.RequestQuickFix("explain");

    private void OnQuickFixFix(object? sender, RoutedEventArgs e) => _vm?.RequestQuickFix("fix");

    private void OnQuickFixDismiss(object? sender, RoutedEventArgs e) => _vm?.DismissQuickFix();

    // ───────────────────────── IME 组字浮层 ─────────────────────────

    /// <summary>
    /// Avalonia 把未提交的候选串挂在 <see cref="TextPresenter.PreeditText"/> 上，组字发生在
    /// 1×1 的 <see cref="TerminalKeySink"/> 里看不见；这里每 60 ms 采样一次，按光标格位置画到网格上。
    /// 提交后 <see cref="TerminalKeySink"/> 会收到文本并转发给 PTY，浮层随之消失。
    /// </summary>
    private void OnImePoll(object? sender, EventArgs e)
    {
        if (_imeOverlay is null || _imeText is null || _vm is null || _scroller is null || _sink is null) return;
        // 组字只可能发生在拿到焦点的终端上：其余页签（含后台 3 条）每拍遍历视觉树是纯开销。
        if (!_vm.Focused)
        {
            if (_imeOverlay.IsVisible) _imeOverlay.IsVisible = false;
            return;
        }
        var presenter = _imePresenter;
        if (presenter is null || !presenter.IsAttachedToVisualTree())
            _imePresenter = presenter = _sink.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault();
        var preedit = presenter?.PreeditText;
        if (string.IsNullOrEmpty(preedit))
        {
            if (_imeOverlay.IsVisible) _imeOverlay.IsVisible = false;
            return;
        }
        if (_imeText.Text != preedit) _imeText.Text = preedit;
        _imeOverlay.IsVisible = true;
        var row = _vm.CursorLineIndex;
        if (row < 0 || _cellH <= 0 || _cellW <= 0) return;
        var first = (int)Math.Floor(_scroller.Offset.Y / _cellH);
        var y = (row - first) * _cellH + 4;
        var x = _vm.CursorColumn * _cellW + 4 + 6;   // 4 = Scroller Padding，6 = 提示符标记列
        _imeOverlay.Margin = new Thickness(Math.Max(0, x), Math.Max(0, y), 0, 0);
    }

    // ───────────────────────── 提示（bell / OSC 52）─────────────────────────

    private void OnBell() => Dispatcher.UIThread.Post(() =>
    {
        if (_body is null) return;
        var duration = TerminalSettings.BellDuration;
        if (duration <= 0) return;
        var before = _body.BorderBrush;
        _body.BorderBrush = Avalonia.Application.Current?.TryFindResource("CoaxBell", out var bell) == true &&
                            bell is IBrush brush
            ? brush
            : new SolidColorBrush(Color.Parse("#e5c07b"));
        DispatcherTimer.RunOnce(() => { if (_body is not null) _body.BorderBrush = before; },
            TimeSpan.FromMilliseconds(duration), DispatcherPriority.Background);
    });

    /// <summary>OSC 52 写剪贴板已由 <c>IClipboardService</c> 在 VM 内处理。</summary>
}
