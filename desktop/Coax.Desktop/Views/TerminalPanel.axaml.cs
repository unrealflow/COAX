using System.Collections.Specialized;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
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

public partial class TerminalPanel : UserControl
{
    private TerminalViewModel? _vm;
    private ScrollViewer? _scroller;
    private TerminalKeySink? _sink;
    private ItemsControl? _items;
    private Border? _body;
    private Grid? _searchBar;
    private TextBox? _searchBox;

    /// <summary>拖选锚点（按下时的行号）；-1 = 未在拖选。</summary>
    private int _dragAnchor = -1;

    /// <summary>上一次可见性采样的值（在 false→true 时把键盘交给终端）。</summary>
    private bool _wasVisible;

    public TerminalPanel()
    {
        InitializeComponent();
        _sink = this.FindControl<TerminalKeySink>("TermKeySink");
        if (_sink is not null)
        {
            _sink.RawText += OnSinkText;
            _sink.RawKey += OnSinkKey;
        }
        // 终端正文的按下可能被 ScrollViewer / 行控件先标成 handled，XAML 上的冒泡处理器就收不到；
        // 在面板的隧道阶段先接一拍，保证点正文能把键盘交回终端。
        AddHandler(PointerPressedEvent, OnTerminalPointerPressed, RoutingStrategies.Tunnel,
            handledEventsToo: true);
    }

    private TerminalViewModel? Vm => _vm;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null) _vm.Lines.CollectionChanged -= OnLinesChanged;
        _vm = DataContext as TerminalViewModel;
        if (_vm is not null)
        {
            _vm.Lines.CollectionChanged += OnLinesChanged;
            _scroller = this.FindControl<ScrollViewer>("TermScroller");
            _items = this.FindControl<ItemsControl>("TermItems");
            _body = this.FindControl<Border>("TermBody");
            _searchBar = this.FindControl<Grid>("TermSearchBar");
            _searchBox = this.FindControl<TextBox>("TermSearchBox");
            if (_scroller is not null)
            {
                _scroller.SizeChanged -= OnTermSized;
                _scroller.SizeChanged += OnTermSized;
            }
            // PTY 等面板真正可见再起：右栏关着时恢复出来的终端页签不该在后台拉起 shell。
            if (IsEffectivelyVisible) _vm.EnsureStarted();
            Dispatcher.UIThread.Post(ApplyGridSize, DispatcherPriority.Loaded); // 首帧按真实面板尺寸换算 cols/rows
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        // IsEffectivelyVisible 是普通属性（没有可订阅的变更通知），用布局回调采边沿：
        // 页签被切到前台（点页签 / 新建页签 / 打开右栏）后把键盘交给终端。
        LayoutUpdated -= OnLayoutForVisibility;
        LayoutUpdated += OnLayoutForVisibility;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        LayoutUpdated -= OnLayoutForVisibility;
        if (_vm is not null) _vm.Lines.CollectionChanged -= OnLinesChanged;
        if (_scroller is not null) _scroller.SizeChanged -= OnTermSized;
    }

    private void OnLayoutForVisibility(object? sender, EventArgs e)
    {
        var visible = IsEffectivelyVisible;
        if (visible == _wasVisible) return;
        _wasVisible = visible;
        // 用户正在别的输入框里打字时不抢焦点。
        if (visible) Dispatcher.UIThread.Post(FocusSinkIfIdle, DispatcherPriority.Loaded);
    }

    /// <summary>点终端正文（隧道阶段先接一拍，子控件标 handled 也能收到）。</summary>
    private void OnTerminalPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_body is null || _sink is null) return;
        if (e.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed) return;
        if (e.Source is not Visual source) return;
        if (!source.GetSelfAndVisualAncestors().Contains(_body)) return;
        if (!_sink.IsFocused) _sink.Focus();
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

    private void OnLinesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        Dispatcher.UIThread.Post(() => _scroller?.ScrollToEnd());
    }

    // ───────────────────────── 尺寸回流 ─────────────────────────

    private void OnTermSized(object? sender, SizeChangedEventArgs e) => ApplyGridSize();

    /// <summary>
    /// 用与输出行同字体的探针量出单元格宽高，把面板像素尺寸换算成字符网格后下发
    /// （`TerminalHost.Resize` 之前没有任何调用方，shell 一直以为自己是 120x30）。
    /// </summary>
    private void ApplyGridSize()
    {
        if (_vm is null || _scroller is null) return;
        var w = _scroller.Bounds.Width - 8;   // Padding=4 两侧
        var h = _scroller.Bounds.Height - 8;
        if (w <= 20 || h <= 20) return;

        var fontSize = this.TryFindResource("CoaxFsMono", out var fs) && fs is double d ? d : 12.5;
        var probe = new TextBlock
        {
            Text = new string('M', 10),
            FontFamily = FontFamily.Parse("Cascadia Mono,Consolas,monospace"),
            FontSize = fontSize,
        };
        probe.Measure(Size.Infinity);
        var cellW = probe.DesiredSize.Width / 10.0;
        var cellH = probe.DesiredSize.Height;
        if (cellW < 1 || cellH < 1) return;

        var cols = Math.Clamp((int)(w / cellW), 20, 400);
        var rows = Math.Clamp((int)(h / cellH), 6, 200);
        _vm.Resize(cols, rows);
    }

    // ───────────────────────── 选区 ─────────────────────────

    /// <summary>点终端正文：开始拖选并把键盘交还给落点输入框。</summary>
    private void OnTermBodyPressed(object? sender, PointerPressedEventArgs e)
    {
        _sink?.Focus();
        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed) return;

        var index = RowIndexAt(e.Source as Visual ?? this);
        _vm?.ClearSelection();
        _dragAnchor = index;
        if (index >= 0)
        {
            _vm?.SelectLines(index, index);
            e.Pointer.Capture(_body ?? (IInputElement)this);
        }
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_dragAnchor < 0 || _vm is null) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) { _dragAnchor = -1; return; }
        var index = RowIndexAt(e.Source as Visual ?? this);
        if (index >= 0) _vm.SelectLines(_dragAnchor, index);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        _dragAnchor = -1;
        e.Pointer.Capture(null);
    }

    /// <summary>从命中的可视元素上溯到终端行容器，取它在 Lines 里的下标。</summary>
    private int RowIndexAt(Visual? source)
    {
        if (_vm is null) return -1;
        for (var v = source; v is not null && v != this; v = v.GetVisualParent())
        {
            if (v is Control { DataContext: TerminalRow row }) return _vm.Lines.IndexOf(row);
        }
        return -1;
    }

    // ───────────────────────── 复制 / 搜索 ─────────────────────────

    private async void OnCopySelection(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => await CopySelectionAsync();

    /// <summary>有选中复制选中行，否则复制全文（含回滚历史）。</summary>
    private async Task CopySelectionAsync()
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null || _vm is null) return;
        var text = _vm.HasSelection ? _vm.SelectedText : _vm.PlainText;
        if (!string.IsNullOrEmpty(text)) await clipboard.SetTextAsync(text);
    }

    private void OnToggleSearch(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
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

    private void OnSearchNext(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => GoToMatch(1);

    private void OnSearchPrev(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => GoToMatch(-1);

    private void GoToMatch(int direction)
    {
        var index = _vm?.FindNext(direction) ?? -1;
        if (index < 0 || _items is null) return;
        var container = _items.ContainerFromIndex(index);
        (container as Control)?.BringIntoView();
    }

    /// <summary>TextInput / IME 提交：原样写进 ConPTY（网格回显由 shell 负责）。</summary>
    private void OnSinkText(string text)
    {
        if (!string.IsNullOrEmpty(text)) Vm?.SendRaw(text);
    }

    /// <summary>终端键位 → VT 序列；返回 true 表示已消费（不再交给 TextBox 本地编辑）。</summary>
    private bool OnSinkKey(KeyEventArgs e)
    {
        if (e.Key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift
            or Key.LeftAlt or Key.RightAlt or Key.None)
        {
            return false;
        }

        var ctrl = (e.KeyModifiers & KeyModifiers.Control) != 0;
        var shift = (e.KeyModifiers & KeyModifiers.Shift) != 0;
        var alt = (e.KeyModifiers & KeyModifiers.Alt) != 0;

        // Ctrl+C：有选中先复制（WT 语义），无选中才发中断。
        if (ctrl && !shift && e.Key == Key.C)
        {
            if (_vm?.HasSelection == true)
            {
                _ = CopySelectionAsync();
                return true;
            }
            Vm?.SendRaw("\x03");
            return true;
        }

        // Ctrl+Shift+F：终端内搜索。
        if (ctrl && shift && e.Key == Key.F)
        {
            OnToggleSearch(this, new Avalonia.Interactivity.RoutedEventArgs());
            return true;
        }

        // Ctrl+Shift+C 也按复制处理（部分终端习惯）。
        if (ctrl && shift && e.Key == Key.C)
        {
            _ = CopySelectionAsync();
            return true;
        }

        // Ctrl+V / Ctrl+Shift+V：系统剪贴板粘贴（换行统一成 CR，与终端行约定一致）。
        if (ctrl && e.Key == Key.V)
        {
            _ = PasteClipboardAsync();
            return true;
        }

        // Ctrl+字母 → 控制字符（0x01–0x1A 的终端惯例；Ctrl+C / Ctrl+V 上面已单独处理）。
        if (ctrl && !shift && !alt && e.Key >= Key.A && e.Key <= Key.Z)
        {
            Vm?.SendRaw(((char)((int)e.Key - (int)Key.A + 1)).ToString());
            return true;
        }

        // 可打印字符不在此表（走 TextInput 原文透传）。
        var sequence = TerminalKeys.Map(e.Key, e.KeyModifiers);
        if (sequence is null) return false;

        Vm?.SendRaw(sequence);
        return true;
    }

    private async Task PasteClipboardAsync()
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null) return;
        var data = await clipboard.TryGetDataAsync();
        var text = data is null ? null : await data.TryGetTextAsync();
        if (!string.IsNullOrEmpty(text))
            Vm?.SendRaw(text.Replace("\r\n", "\r").Replace('\n', '\r'));
    }
}
