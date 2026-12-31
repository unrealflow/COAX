using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;
using Iciclecreek.Terminal;
using XTerm.Common;
using XTerm.Options;
using XTerm.Search;

namespace Coax.Desktop.Views;

/// <summary>
/// 终端面板（P4）：VT 解析 / 缓冲 / 选区 / 搜索 / 链接 / 鼠标编码由 <see cref="TerminalControl"/> 负责，
/// PTY 仍是 Coax 的 ConPTY（<see cref="TerminalHost"/>）。旧自绘面板封在
/// <c>COAX_TERMINAL_LEGACY=1</c> 后面（<see cref="LegacyTerminalPanel"/>）。
/// </summary>
public partial class TerminalPanel : UserControl
{
    /// <summary>关闭后回退到自绘面板（设计文档 §8.1，保留 2 个发布周期）。</summary>
    private static readonly bool LegacyMode = !TerminalViewModel.ControlRendering;

    /// <summary>回滚行数上限：与旧自绘路径（VtScreen 的 5000 行）同值，保证换控件后回看长度不变。</summary>
    private const int TerminalScrollback = 5000;

    private TerminalControl? _control;
    private TerminalViewModel? _vm;
    /// <summary>旧面板实例（仅 LEGACY 模式使用）。</summary>
    private LegacyTerminalPanel? _legacy;
    private readonly ContentControl _legacyHost = new();
    private TextBox? _searchBox;
    private Grid? _searchBar;
    private TextBlock? _searchCount;
    private Border? _pasteBar;
    private TextBlock? _pasteLabel;
    private Border? _body;
    private CheckBox? _searchCase;
    private bool _configured;
    private bool _attached;
    private bool _attachQueued;
    /// <summary>已请求后台启动、等 VM 的连接就绪事件。</summary>
    private bool _waitingStart;
    /// <summary>后台启动迟迟未落地时的补试次数（成功挂载后归零）。</summary>
    private int _startRetries;
    /// <summary>页签是否可见：隐藏时停光标动画与重绘，切回立即 Refresh（§11-12）。</summary>
    private bool _visible = true;
    private IBrush? _bellBrush;
    /// <summary>控件模板就绪前 <c>Terminal</c> 不可用；这份设置等模板就绪后再交给控件。</summary>
    private TerminalOptions? _options;
    private XTerm.Terminal? _wiredTerminal;
    private PasteRequestedEventArgs? _pendingPaste;
    private IDisposable? _pendingPasteDeferral;
    private DispatcherTimer? _searchDebounce;

    public TerminalPanel()
    {
        InitializeComponent();
        _control = this.FindControl<TerminalControl>("TermCtl");
        _searchBox = this.FindControl<TextBox>("TermSearchBox");
        _searchBar = this.FindControl<Grid>("TermSearchBar");
        _searchCount = this.FindControl<TextBlock>("TermSearchCount");
        _searchCase = FindCheck();
        _pasteBar = this.FindControl<Border>("TermPasteConfirm");
        _pasteLabel = this.FindControl<TextBlock>("TermPasteText");
        _body = this.FindControl<Border>("TermBody");
        if (LegacyMode)
        {
            _legacy = new LegacyTerminalPanel();
            _legacyHost.Content = _legacy;
            Content = _legacyHost;
            _control = null;
        }
        else
        {
            // 拖入文件：终端控件本身不处理拖放，面板按旧面板同一规则把路径加引号后粘贴（R2）。
            // LEGACY 形态由 LegacyTerminalPanel 自己注册，避免同一事件被两层各贴一遍。
            DragDrop.SetAllowDrop(this, true);
            AddHandler(DragDrop.DragOverEvent, OnTerminalDragOver);
            AddHandler(DragDrop.DropEvent, OnTerminalDrop);
        }
    }

    private void OnTerminalDragOver(object? sender, DragEventArgs e)
    {
        var files = e.DataTransfer?.TryGetFiles();
        e.DragEffects = files is { Length: > 0 } ? DragDropEffects.Copy : DragDropEffects.None;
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
    }

    private CheckBox? FindCheck()
    {
        // XAML 里这一枚没有 x:Name：搜索条第二列就是「Aa」。
        var bar = this.FindControl<Grid>("TermSearchBar");
        return bar?.Children.OfType<CheckBox>().FirstOrDefault();
    }

    /// <summary>探针入口：旧面板直接 EnsureStarted；控件模式由面板负责 attach。</summary>
    public void EnsureStarted()
    {
        if (_legacy is not null) { _legacy.DataContext ??= _vm; return; }
        EnsureAttached();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null)
        {
            _vm.ControlRestartRequested -= OnControlRestartRequested;
            _vm.ControlInputRequested -= WriteControlInputAsync;
            _vm.ControlConnectionReady -= OnControlConnectionReady;
            _waitingStart = false;
            TerminalSettings.Changed -= ApplySettings;
        }
        _vm = DataContext as TerminalViewModel;
        if (_legacy is not null)
        {
            _legacy.DataContext = _vm;
            return;
        }
        if (_vm is not null)
        {
            _vm.ControlRestartRequested += OnControlRestartRequested;
            _vm.ControlInputRequested += WriteControlInputAsync;
            TerminalSettings.Changed += ApplySettings;
            Configure();
            ApplySettings();
            EnsureAttached();
        }
    }

    /// <summary>VM 侧写入（agent / 探针 / 历史回填）走控件的输入路径，与按键同一条链路。</summary>
    private Task WriteControlInputAsync(string text) =>
        _control is { } control ? control.SendInputAsync(text, CancellationToken.None) : Task.CompletedTask;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_legacy is not null || _vm is null) return;
        ApplySettings();
        EnsureAttached();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        // 页签关闭时 DataContext 先变 null：静态事件在这里解绑，避免已关页签留在 Changed 链上。
        if (DataContext is null)
        {
            TerminalSettings.Changed -= ApplySettings;
            if (_vm is not null) _vm.ControlConnectionReady -= OnControlConnectionReady;
            _waitingStart = false;
        }
    }

    private void Configure()
    {
        if (_control is null || _configured) return;
        _configured = true;
        _control.SelectionBrush = Brush("CoaxSelectionBg") ?? Brushes.SteelBlue;
        _control.SearchHighlightBrush = Brush("CoaxAccent30") ?? Brushes.DarkOrange;
        _control.SearchCurrentBrush = Brush("CoaxAccent55") ?? Brushes.Orange;
        _control.GutterSuccessBrush = Brush("CoaxOk65") ?? Brushes.SeaGreen;
        _control.GutterFailureBrush = Brush("CoaxErrBorder") ?? Brushes.IndianRed;
        _control.GutterPromptBrush = Brush("CoaxAccent65") ?? Brushes.SteelBlue;
        _control.GutterWidth = 3;
        _control.ShortcutMode = ShortcutMode.Terminal;
        _control.LinkClickModifiers = KeyModifiers.Control;
        _control.UrlClicked += (_, e) => OpenLink(e.Url, e.FromSequence);
        _control.PasteRequested += OnPasteRequested;
        _control.OutputReceived += (_, e) => _vm?.FeedControlOutput(e.Output);
        _control.AttentionRequested += (_, _) =>
        {
            // 视觉 bell：按 bellDuration 闪一次外框（与旧面板同形），再转发给 VM 做通知。
            FlashBell();
            _vm?.NotifyBell();
        };
        // OSC 133 的 shell 状态：命令执行中（Running）与空闲提示符分开，供关闭确认使用。
        _control.ShellStateChanged += (_, _) => SyncShellState();
        // 排版完成才知道真实网格：同步给宿主，并留给下一个终端页签当创建尺寸。
        _control.LayoutUpdated += (_, _) => SyncControlGrid();
        _control.ProcessExited += (_, e) => Dispatcher.UIThread.Post(() =>
        {
            if (_vm is null) return;
            _vm.Running = false;
            _vm.StatusText = $"Process exited (code {e.ExitCode})";
        });
        // Terminal 与会话级事件都挂在模板部件上：模板就绪前访问会抛 NRE，必须先等这个事件。
        _control.TemplateApplied += (_, _) => OnTerminalReady();
        OnTerminalReady();
    }

    /// <summary>模板未应用时 <see cref="TerminalControl.Terminal"/> 抛 NRE；统一从这里取。</summary>
    private XTerm.Terminal? TryTerminal()
    {
        if (_control is null) return null;
        try
        {
            return _control.Terminal;
        }
        catch (NullReferenceException)
        {
            return null;
        }
    }

    /// <summary>模板就绪：补挂标题 / 目录事件，重放设置，再启动 PTY。</summary>
    private void OnTerminalReady()
    {
        var terminal = TryTerminal();
        if (terminal is null) return;
        if (!ReferenceEquals(terminal, _wiredTerminal))
        {
            _wiredTerminal = terminal;
            terminal.TitleChanged += (_, e) => Dispatcher.UIThread.Post(() => _vm?.SetScreenTitle(e.Title));
            terminal.DirectoryChanged += (_, e) => Dispatcher.UIThread.Post(() => _vm?.SetWorkingDirectory(e.Directory));
        }
        ApplyControlSettings();
        EnsureAttached();
    }

    /// <summary>字体 / 行高 / 光标 / 主题：控件拿着 TerminalOptions，应用级字体只给会话流用。</summary>
    private void ApplySettings()
    {
        if (_control is null) return;
        Configure();
        var theme = new ThemeOptions
        {
            Foreground = Hex("CoaxFg") ?? "#d4d4d4",
            Background = Hex("CoaxBg") ?? "#1e1e1e",
            Cursor = Hex("CoaxAccent") ?? "#d4d4d4",
            CursorAccent = Hex("CoaxBg") ?? "#1e1e1e",
            Selection = Hex("CoaxSelectionBg") ?? "#264f78",
            SelectionInactive = Hex("CoaxSelectionInactive") ?? "#3a3d41",
        };
        _options = new TerminalOptions
        {
            FontFamily = string.IsNullOrWhiteSpace(TerminalSettings.FontFamily)
                ? "Cascadia Mono,Consolas,monospace"
                : TerminalSettings.FontFamily,
            FontSize = (int)Math.Round(Math.Clamp(TerminalSettings.FontSize, 9, 28)),
            LineHeight = Math.Clamp(TerminalSettings.LineHeight <= 0 ? 1.0 : TerminalSettings.LineHeight, 0.8, 2.0),
            Scrollback = TerminalScrollback,
            CursorBlink = TerminalSettings.CursorBlink,
            CursorStyle = ParseCursorStyle(TerminalSettings.CursorStyle),
            MinimumContrastRatio = TerminalSettings.MinContrast ? 4.5 : 1,
            // 右键：copyPaste / selectWord 先选词，其余按终端默认（弹菜单 / 直接粘贴 / 不响应）。
            RightClickSelectsWord = TerminalSettings.RightClickBehavior
                is "copyPaste" or "selectWord",
            Theme = theme,
            // B1-3 / S-10：剪贴板读关闭、写跟随统一策略（默认关闭）、单次写入字节上限。
            ClipboardReadEnabled = false,
            ClipboardWriteEnabled = TerminalOscPolicy.ClipboardWriteEnabled,
            MaxClipboardBytes = TerminalOscPolicy.MaxClipboardWriteBytes,
        };
        ApplyControlSettings();
    }

    /// <summary>把主题 / 字体 / 光标交给控件；模板没就绪时先留着，等 OnTerminalReady 重放。</summary>
    private void ApplyControlSettings()
    {
        if (_control is null || _options is null || TryTerminal() is null) return;
        _control.Options = _options;
        _control.CursorBlink = TerminalSettings.CursorBlink;
        _control.CursorStyle = ParseCursorStyle(TerminalSettings.CursorStyle);
        _control.BufferSize = TerminalScrollback;
        _control.AutoScrollToBottom = true;
        // 字形度量按控件自身的 FontSize 算（Options.FontSize 不参与网格换算）：
        // 设置 0 = 跟随主题（清掉本地值，让 CoaxFsMono 的那个样式值生效），>0 用设置值。
        if (TerminalSettings.FontSize > 0) _control.FontSize = Math.Clamp(TerminalSettings.FontSize, 9, 28);
        else _control.ClearValue(TemplatedControl.FontSizeProperty);
    }

    private static CursorStyle ParseCursorStyle(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "block" => CursorStyle.Block,
        "underline" => CursorStyle.Underline,
        "bar" => CursorStyle.Bar,
        _ => CursorStyle.Bar,
    };

    /// <summary>页签可见性：隐藏只停渲染与光标动画，PTY 与 VT 解析继续（§11-12）。</summary>
    public bool Visible
    {
        get => _visible;
        set
        {
            if (_visible == value) return;
            _visible = value;
            if (_control is null) return;
            if (value)
            {
                _control.SuppressCursor = false;
                _control.Refresh();
            }
            else
            {
                _control.SuppressCursor = true;
            }
        }
    }

    /// <summary>控件报告的 shell 状态（OSC 133 C→D）。</summary>
    private void SyncShellState()
    {
        if (_control is null || _vm is null) return;
        _vm.ShellBusy = _control.ShellState.ToString() == "Running";
    }

    /// <summary>
    /// 排版后把控件网格交给 VM：新页签据此创建 PTY，运行中的宿主立即对齐。
    /// 控件在 attach 之前就排过版，Iciclecreek 不会为后来接上的连接补一次 resize。
    /// </summary>
    private void SyncControlGrid()
    {
        var terminal = TryTerminal();
        if (terminal is null || _vm is null) return;
        var cols = terminal.Cols;
        var rows = terminal.Rows;
        if (cols <= 0 || rows <= 0) return;
        _vm.NoteControlGrid(cols, rows);
        _vm.SyncHostGrid(cols, rows);
    }

    /// <summary>视觉 bell：按 <see cref="TerminalSettings.BellDuration"/> 闪一次外框，0 = 不闪。</summary>
    private void FlashBell()
    {
        var duration = TerminalSettings.BellDuration;
        if (duration <= 0 || _body is null) return;
        var body = _body;
        var before = body.BorderBrush;
        _bellBrush ??= Brush("CoaxBell") ?? new SolidColorBrush(Color.Parse("#e5c07b"));
        body.BorderBrush = _bellBrush;
        DispatcherTimer.RunOnce(
            () => { if (ReferenceEquals(_body, body)) body.BorderBrush = before; },
            TimeSpan.FromMilliseconds(duration), DispatcherPriority.Background);
    }

    /// <summary>Ctrl+Shift+F：焦点在终端里时直接打开滚动区搜索（§7.4）。</summary>
    public void OpenSearch()
    {
        if (_searchBar is null) return;
        _searchBar.IsVisible = true;
        _searchBox?.Focus();
        _searchBox?.SelectAll();
    }

    public void SearchNext() { _control?.FindNext(); UpdateSearchCount(); }
    public void SearchPrevious() { _control?.FindPrevious(); UpdateSearchCount(); }

    /// <summary>Ctrl+Shift+↑：跳到上一个命令块提示符；↓ 到下一个（OSC 133 标记，§7.4）。</summary>
    public void ScrollToPreviousCommand()
    {
        _control?.ScrollToPreviousPrompt();
        _control?.Refresh();
    }

    public void ScrollToNextCommand()
    {
        _control?.ScrollToNextPrompt();
        _control?.Refresh();
    }

    /// <summary>shell 是否已开启括号粘贴（2004h）；开启时多行粘贴由 shell 安全处理。</summary>
    private bool IsBracketedPasteActive()
    {
        try { return TryTerminal()?.BracketedPasteMode == true; }
        catch (NullReferenceException) { return false; }
    }

    private void EnsureAttached()
    {
        if (_attached || _control is null || _vm is null) return;
        if (_attachQueued) return;
        var terminal = TryTerminal();
        if (terminal is null)
        {
            // 模板还没应用：下一拍再试一次，避免在未挂载时 AttachConnection 抛「template not applied」。
            _attachQueued = true;
            Dispatcher.UIThread.Post(() =>
            {
                _attachQueued = false;
                EnsureAttached();
            }, DispatcherPriority.Loaded);
            return;
        }
        // 控件模式的拉起 / 附着是后台任务：连接就绪（同步起的或异步完成）后才在主线程挂控件，
        // 点「新建终端」不再把窗口主线程交给宿主握手。
        var connection = _vm.TryTakeControlConnection();
        if (connection is null)
        {
            if (!_waitingStart)
            {
                _waitingStart = true;
                _vm.ControlConnectionReady += OnControlConnectionReady;
            }
            _vm.EnsureStartedAsync();
            ScheduleStartRetry();
            return;
        }
        AttachConnection(connection, terminal);
    }

    /// <summary>后台启动完成（UI 线程）：回到同一条挂载路径。</summary>
    private void OnControlConnectionReady()
    {
        // 一次启动只等一次：重启后重新订阅，避免同一面板堆多份回调。
        if (_vm is not null) _vm.ControlConnectionReady -= OnControlConnectionReady;
        _waitingStart = false;
        EnsureAttached();
    }

    /// <summary>启动迟迟没有结果时补一次重试，避免面板永远停在空白（最多两拍）。</summary>
    private void ScheduleStartRetry()
    {
        if (_startRetries >= 2) return;
        _startRetries++;
        DispatcherTimer.RunOnce(() =>
        {
            if (_attached || _attachQueued || _control is null) return;
            EnsureAttached();
        }, TimeSpan.FromSeconds(2), DispatcherPriority.Background);
    }

    private void AttachConnection(TerminalHostPtyConnection connection, XTerm.Terminal terminal)
    {
        try
        {
            _control!.AttachConnection(connection);
            // A1 暖附着：分离期间的日志已作为读端首块入队（由控件的读循环解析）；
            // 这里只把同一份文本喂给 OSC 133 文本源，让命令块 / quick fix 接上。
            if (connection.ReplayText is { Length: > 0 } replay) _vm?.FeedControlOutput(replay);
            _attached = true;
            _startRetries = 0;
            AttachCount++;
            RegisterSurface(terminal);
            SyncShellState();
            // 后台页签在不可见时挂上：光标动画按页签可见性压住（§11-12）。
            if (!_visible) _control.SuppressCursor = true;
            // attach 前已经完成首次排版：挂上后立刻按当前控件网格对齐 PTY 尺寸。
            SyncControlGrid();
        }
        catch (Exception ex)
        {
            if (_vm is not null) _vm.StatusText = "Terminal initialization failed: " + ex.Message;
            _attached = false;
        }
    }

    /// <summary>把控件侧的读表面交给 VM：快照 / 上下文 / 自动化文本都走同一份。</summary>
    private void RegisterSurface(XTerm.Terminal terminal)
    {
        if (_vm is null) return;
        _vm.UseControlSurface(
            plainText: AllText,
            hasSelection: () => terminal.Selection.HasSelection,
            selectedText: () => terminal.Selection.GetSelectionText(),
            alternateScreen: () => terminal.IsAlternateBufferActive,
            cols: () => terminal.Cols,
            rows: () => terminal.Rows,
            snapshot: Snapshot,
            search: (query, caseSensitive) =>
            {
                if (_control is not { } control) return 0;
                control.ClearSearch();
                if (query.Length == 0) return 0;
                var hits = control.FindInBuffer(query, new SearchOptions { CaseSensitive = caseSensitive });
                UpdateSearchCount();
                return hits;
            },
            searchStep: direction =>
            {
                if (_control is not { } control) return 0;
                if (direction >= 0) control.FindNext();
                else control.FindPrevious();
                UpdateSearchCount();
                return control.SearchHitCount > 0 ? control.SearchCurrentIndex + 1 : 0;
            });
    }

    private string AllText()
    {
        var terminal = TryTerminal();
        if (terminal is null) return "";
        var buffer = terminal.Buffer;
        var sb = new StringBuilder();
        for (var i = 0; i < buffer.Length; i++)
        {
            if (i > 0) sb.Append('\n');
            sb.Append(LineText(buffer.Lines[i]));
        }
        return sb.ToString();
    }

    // TranslateToString 的列数用行自身的长度：缓冲列数在首次排版前可能是 0，
    // 用 buffer.Cols 会把整行裁成空串（控件模式下 agent 上下文因此读到 0 字符）。
    private static string LineText(XTerm.Buffer.BufferLine? line)
        => line?.TranslateToString(true, 0, line.Length) ?? "";

    private TerminalTextSnapshot Snapshot(bool includeScrollback, int maxLines, int maxChars)
    {
        var terminal = TryTerminal();
        if (terminal is null) return new TerminalTextSnapshot("", false, 0, 0);
        var buffer = terminal.Buffer;
        var rows = new List<string>();
        if (includeScrollback)
        {
            var count = buffer.Length;
            for (var i = 0; i < count; i++) rows.Add(LineText(buffer.Lines[i]));
        }
        else
        {
            rows.AddRange(terminal.GetVisibleLines());
        }
        var limit = Math.Max(0, maxLines);
        var lineTrimmed = rows.Count > limit;
        if (lineTrimmed) rows = rows[^limit..];
        var text = string.Join("\n", rows.Select(r => r.TrimEnd()));
        var truncated = lineTrimmed;
        if (text.Length > maxChars)
        {
            var start = text.Length - maxChars;
            if (start > 0 && char.IsLowSurrogate(text[start])) start++;
            text = text[start..];
            truncated = true;
        }
        return new TerminalTextSnapshot(text, truncated, terminal.Cols, terminal.Rows);
    }

    private void OnControlRestartRequested()
    {
        if (_control is null) return;
        RestartRequests++;
        try { _control.DetachConnection(); } catch { /* 未 attach 或已退出 */ }
        _attached = false;
        // 新一代替换宿主后 250 ms 再 attach：conpty 的启动与模板就绪都在这一拍内完成。
        DispatcherTimer.RunOnce(EnsureAttached, TimeSpan.FromMilliseconds(250));
    }

    // ── 顶栏动作 ──

    private async void OnCopySelection(object? sender, RoutedEventArgs e)
    {
        if (_control is null) return;
        try { await _control.CopyAsync(); } catch { /* 剪贴板被别的进程占用 */ }
    }

    private void OnClearScreen(object? sender, RoutedEventArgs e)
    {
        if (_control is null) return;
        _control.ClearScreen();
        _vm?.SendControl("\u000c");
    }

    private void OnRestartTerminal(object? sender, RoutedEventArgs e)
    {
        if (_vm?.RestartCommand.CanExecute(null) == true) _vm.RestartCommand.Execute(null);
    }

    private void OnQuickFixExplain(object? sender, RoutedEventArgs e) => _vm?.RequestQuickFix("explain");
    private void OnQuickFixFix(object? sender, RoutedEventArgs e) => _vm?.RequestQuickFix("fix");
    private void OnQuickFixDismiss(object? sender, RoutedEventArgs e) => _vm?.DismissQuickFix();

    private void OnShowRecentCommands(object? sender, RoutedEventArgs e)
    {
        if (_vm is null || sender is not Control anchor) return;
        var flyout = new MenuFlyout();
        var history = _vm.History(30);
        if (history.Count == 0)
        {
            flyout.Items.Add(new MenuItem { Header = "(No command history yet)", IsEnabled = false });
        }
        else
        {
            foreach (var record in history)
            {
                var label = record.Command.Length > 60 ? record.Command[..60] + "…" : record.Command;
                var item = new MenuItem { Header = string.IsNullOrWhiteSpace(label) ? "(empty command)" : label };
                item.Click += (_, _) => _ = _control?.SendInputAsync(record.Command, CancellationToken.None);
                flyout.Items.Add(item);
            }
        }
        flyout.ShowAt(anchor);
    }

    // ── 搜索 ──

    private void OnToggleSearch(object? sender, RoutedEventArgs e)
    {
        if (_searchBar is null) return;
        var open = !_searchBar.IsVisible;
        _searchBar.IsVisible = open;
        if (open)
        {
            _searchBox?.Focus();
            _searchBox?.SelectAll();
        }
        else
        {
            _control?.ClearSearch();
            if (_searchCount is not null) _searchCount.Text = "";
        }
    }

    private void OnSearchTextChanged(object? sender, TextChangedEventArgs e)
    {
        _searchDebounce ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(160) };
        _searchDebounce.Stop();
        _searchDebounce.Tick -= OnSearchDebounce;
        _searchDebounce.Tick += OnSearchDebounce;
        _searchDebounce.Start();
    }

    private void OnSearchDebounce(object? sender, EventArgs e)
    {
        _searchDebounce?.Stop();
        RunSearch();
    }

    private void OnSearchOptionChanged(object? sender, RoutedEventArgs e) => RunSearch();

    private void RunSearch()
    {
        if (_control is null) return;
        var needle = _searchBox?.Text ?? "";
        _control.ClearSearch();
        if (needle.Length == 0)
        {
            if (_searchCount is not null) _searchCount.Text = "";
            return;
        }
        var hits = _control.FindInBuffer(needle, new SearchOptions
        {
            CaseSensitive = _searchCase?.IsChecked == true,
        });
        if (_searchCount is not null)
            _searchCount.Text = hits > 0 ? $"{_control.SearchCurrentIndex + 1}/{hits}" : "0 matches";
    }

    private void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Return)
        {
            if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) _control?.FindPrevious();
            else _control?.FindNext();
            UpdateSearchCount();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            OnToggleSearch(sender, new RoutedEventArgs());
            e.Handled = true;
        }
    }

    private void OnSearchNext(object? sender, RoutedEventArgs e) { _control?.FindNext(); UpdateSearchCount(); }
    private void OnSearchPrev(object? sender, RoutedEventArgs e) { _control?.FindPrevious(); UpdateSearchCount(); }

    private void UpdateSearchCount()
    {
        if (_searchCount is null || _control is null) return;
        var hits = _control.SearchHitCount;
        _searchCount.Text = hits > 0 ? $"{_control.SearchCurrentIndex + 1}/{hits}" : "0 matches";
    }

    // ── 粘贴确认（控件的 PasteRequested + deferral）──

    private void OnPasteRequested(object? sender, PasteRequestedEventArgs e)
    {
        if (!TerminalSettings.PasteWarning) return;
        if (!e.Text.Contains('\n') && !e.Text.Contains('\r')) return;
        // ignoreBracketedPasteMode：shell 开了括号粘贴也照样逐次确认；
        // 未忽略时由 shell 的括号粘贴保证多行不会被逐行执行，无需打断。
        if (!TerminalSettings.IgnoreBracketedPasteMode && IsBracketedPasteActive()) return;
        _pendingPaste = e;
        _pendingPasteDeferral = e.GetDeferral();
        e.Cancel = true;
        if (_pasteLabel is not null)
        {
            var lines = e.Text.Count(c => c == '\n') + 1;
            _pasteLabel.Text = $"Paste {lines} lines of text (contains newlines; may run several commands)";
        }
        if (_pasteBar is not null) _pasteBar.IsVisible = true;
    }

    private void OnPasteConfirm(object? sender, RoutedEventArgs e) => CompletePaste(confirmed: true);

    private void OnPasteCancel(object? sender, RoutedEventArgs e) => CompletePaste(confirmed: false);

    private void CompletePaste(bool confirmed)
    {
        if (_pasteBar is not null) _pasteBar.IsVisible = false;
        var args = _pendingPaste;
        var deferral = _pendingPasteDeferral;
        _pendingPaste = null;
        _pendingPasteDeferral = null;
        if (args is not null && confirmed) args.Cancel = false;
        try { deferral?.Dispose(); } catch { /* 连接已更换 */ }
    }

    // ── 链接与主题 ──

    private void OpenLink(string link, bool fromOsc8 = false)
    {
        // B1-3 / S-10：http/https 走启动器；来自 OSC 8 的链接只允许 http/https；
        // 其余仅接受工作区内的 path[:line] 文件引用，其他一律忽略并记日志。
        if (TerminalOscPolicy.IsHttpLink(link) && (link.Length <= TerminalOscPolicy.MaxLinkUriLength || !fromOsc8))
        {
            if (TopLevel.GetTopLevel(this)?.Launcher is { } launcher) _ = launcher.LaunchUriAsync(new Uri(link));
            return;
        }
        if (!fromOsc8 && TerminalOscPolicy.TryResolveFileReference(link, _vm?.Cwd, out _))
        {
            _vm?.RequestFileReference(link);
            return;
        }
        _vm?.Log($"[terminal] 已忽略链接：{link}");
    }

    private static IBrush? Brush(string key) =>
        Application.Current is { } app && app.Resources.TryGetResource(key, null, out var value)
            ? value as IBrush
            : null;

    private static string? Hex(string key)
    {
        if (Application.Current is not { } app ||
            !app.Resources.TryGetResource(key, null, out var value) ||
            value is not ISolidColorBrush brush) return null;
        var c = brush.Color;
        return $"#{c.R:x2}{c.G:x2}{c.B:x2}";
    }

    internal string AutomationText() => _vm?.PlainText ?? "";

    /// <summary>取证入口：当前控件（旧面板模式下为 null）。</summary>
    internal TerminalControl? Control => _control;

    /// <summary>拖放探针的诊断入口：确认面板实际持有的 VM 与主终端是否为同一实例。</summary>
    internal TerminalViewModel? VmForProbe => _vm;

    /// <summary>取证入口：控件是否已经接管这条 PTY。</summary>
    internal bool Attached => _attached;

    /// <summary>取证入口：成功 AttachConnection 的次数（重启后应递增）。</summary>
    internal int AttachCount { get; private set; }

    /// <summary>取证入口：收到重启信号并开始重连的次数。</summary>
    internal int RestartRequests { get; private set; }

    /// <summary>取证入口：面板当前绑定的 VM。</summary>
    internal object? BoundViewModel => _vm;
}

