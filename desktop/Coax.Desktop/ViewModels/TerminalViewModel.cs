using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.Services;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// 终端一行内的着色片段。<see cref="Cols"/> 是它在网格里占的列数（双宽字符 2、组合字符 0），
/// 光标与字符级选区按列切分，因此渲染层不必再猜宽度。
/// </summary>
public sealed record TerminalSegment(
    string Text, UiBrush? Fg, UiBrush? Bg, bool Bold, bool Underline = false,
    bool Italic = false, bool Strike = false, bool Hidden = false, bool Overline = false,
    int Link = 0, int Cols = 0);

/// <summary>终端输出的一行。</summary>
public sealed class TerminalLine : ObservableCollection<TerminalSegment>
{
    public TerminalLine() { }
    public TerminalLine(IEnumerable<TerminalSegment> segments) : base(segments) { }

    /// <summary>整行纯文本（复制 / 搜索用）。</summary>
    public string Text => string.Concat(this.Select(s => s.Text));
}

/// <summary>
/// 终端行集合：批量增删（回滚区裁剪 / 突发追加）只发一次 Reset 通知。
/// 逐项 Add/Remove 会让虚拟化面板为每一行走一遍容器生命周期，突发输出下这是次要瓶颈。
/// </summary>
public sealed class TerminalLines : ObservableCollection<TerminalRow>
{
    public void RemoveFirst(int count)
    {
        if (count <= 0) return;
        count = Math.Min(count, Count);
        if (count == 0) return;
        if (count == Count)
        {
            Clear();
            return;
        }
        CheckReentrancy();
        for (var i = 0; i < count; i++) Items.RemoveAt(0);
        OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new System.Collections.Specialized.NotifyCollectionChangedEventArgs(
            System.Collections.Specialized.NotifyCollectionChangedAction.Reset));
    }

    /// <summary>
    /// 头部裁剪 + 尾部追加。刷屏到回滚上限后每帧都会「丢 N 行 + 补 N 行」：
    /// Reset 会让虚拟化面板整体重建可见容器，所以这里发 Remove / Add 两个增量事件，
    /// 只让面板按区间搬动已实现的容器。
    /// </summary>
    public void TrimHeadAndAppend(int removeCount, IReadOnlyList<TerminalRow> rows)
    {
        removeCount = Math.Min(Math.Max(0, removeCount), Count);
        if (removeCount == 0 && rows.Count == 0) return;
        if (removeCount == 0)
        {
            AddMany(rows);
            return;
        }
        if (rows.Count == 0)
        {
            RemoveFirst(removeCount);
            return;
        }
        CheckReentrancy();
        var removed = new List<TerminalRow>(removeCount);
        for (var i = 0; i < removeCount; i++) removed.Add(Items[i]);
        if (Items is List<TerminalRow> list) list.RemoveRange(0, removeCount);
        else for (var i = 0; i < removeCount; i++) Items.RemoveAt(0);
        OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new System.Collections.Specialized.NotifyCollectionChangedEventArgs(
            System.Collections.Specialized.NotifyCollectionChangedAction.Remove, removed, 0));
        var start = Items.Count;
        foreach (var row in rows) Items.Add(row);
        OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new System.Collections.Specialized.NotifyCollectionChangedEventArgs(
            System.Collections.Specialized.NotifyCollectionChangedAction.Add, new List<TerminalRow>(rows), start));
    }

    public void AddMany(IReadOnlyList<TerminalRow> rows)
    {
        if (rows.Count == 0) return;
        if (rows.Count == 1)
        {
            Add(rows[0]);
            return;
        }
        CheckReentrancy();
        foreach (var row in rows) Items.Add(row);
        OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new System.Collections.Specialized.NotifyCollectionChangedEventArgs(
            System.Collections.Specialized.NotifyCollectionChangedAction.Reset));
    }

    /// <summary>
    /// 整表替换（resize reflow / 清屏后的全量重建）：只发一次 Reset。
    /// 逐项给索引器赋值会为每一行发 Replace 通知，5000 行时虚拟化面板要跟着走 5000 次容器核对。
    /// </summary>
    public void ReplaceAll(IReadOnlyList<TerminalRow> rows)
    {
        CheckReentrancy();
        Items.Clear();
        foreach (var row in rows) Items.Add(row);
        OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new System.Collections.Specialized.NotifyCollectionChangedEventArgs(
            System.Collections.Specialized.NotifyCollectionChangedAction.Reset));
    }
}

/// <summary>
/// 屏幕上的一行：<see cref="Line"/> 是「内容 + 选区 + 光标」合成后的分段集合。
/// 基础内容（<c>_base</c>）随脏行更新；选区 / 光标 / 焦点变化只重切受影响的行。
/// </summary>
public sealed partial class TerminalRow : ObservableObject
{
    private List<TerminalSegment> _base = [];
    private Func<List<TerminalSegment>>? _deferred;
    private (int Start, int End) _span = (-1, -1);
    private List<(int Start, int End)> _hits = [];
    private int _cursorCol = -1;
    private bool _cursorOn = true;
    private bool _focused = true;
    private bool _columnSelect;

    private readonly TerminalLine _line = new();

    /// <summary>
    /// 分段集合。回滚行只有被真正显示（虚拟化容器实例化）时才物化，
    /// 大输出下不会为几千条一次性走过屏幕之外的历史行付出构造成本。
    /// </summary>
    public TerminalLine Line
    {
        get
        {
            Materialize();
            return _line;
        }
    }

    public string Text
    {
        get
        {
            Materialize();
            return _text;
        }
    }

    private string _text = "";

    /// <summary>延迟内容：第一次读 <see cref="Line"/> / <see cref="Text"/> 时才取分段。</summary>
    public void Defer(Func<List<TerminalSegment>> provider)
    {
        _deferred = provider;
        _base = [];
        _text = "";
    }

    private void Materialize()
    {
        var provider = _deferred;
        if (provider is null) return;
        _deferred = null;
        var segments = provider();
        if (segments.Count == 0) segments = [new TerminalSegment("", null, null, false)];
        _base = segments;
        _text = string.Concat(segments.Select(s => s.Text));
        Rebuild();
    }

    /// <summary>行级选中标记（整行选择 / 旧调用方）。字符级选区走 <see cref="HasSpan"/>。</summary>
    [ObservableProperty]
    private bool _isSelected;

    /// <summary>命中终端内搜索。</summary>
    [ObservableProperty]
    private bool _isMatch;

    /// <summary>OSC 133 命令块的首行（左侧画一条命令起始标记）。</summary>
    [ObservableProperty]
    private bool _isPromptStart;

    public bool HasSpan => _span.Start >= 0 && _span.End > _span.Start;

    /// <summary>替换基础内容（脏行重建）。</summary>
    public void SetContent(List<TerminalSegment> segments)
    {
        _deferred = null;
        _base = segments;
        _text = string.Concat(segments.Select(s => s.Text));
        Rebuild();
    }

    /// <summary>
    /// 搜索命中的字符区间（行内列区间，升序）。命中按格上色，不再只给整行蒙一层底色；
    /// 区间没变时不重切分段（连续输入时上一行的命中会被反复刷新）。
    /// </summary>
    public void SetHits(List<(int Start, int End)> hits)
    {
        if (SameHits(_hits, hits)) return;
        _hits = hits;
        if (_deferred is not null) return;
        Rebuild();
    }

    private static bool SameHits(List<(int Start, int End)> a, List<(int Start, int End)> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
            if (a[i] != b[i]) return false;
        return true;
    }

    /// <summary>更新选区 / 光标装饰。[Start,End) 为列区间，-1 表示无选区。</summary>
    public void Decorate((int Start, int End) span, int cursorCol, bool cursorOn, bool focused, bool columnSelect)    {
        if (span == _span && cursorCol == _cursorCol && cursorOn == _cursorOn &&
            focused == _focused && columnSelect == _columnSelect) return;
        _span = span;
        _cursorCol = cursorCol;
        _cursorOn = cursorOn;
        _focused = focused;
        _columnSelect = columnSelect;
        if (_deferred is not null) return;   // 还没物化：装饰参数已记下，等取值时一并应用
        Rebuild();
    }

    private void Rebuild()
    {
        _line.Clear();
        if (_base.Count == 0) return;
        var col = 0;
        foreach (var seg in _base)
        {
            var width = seg.Cols > 0 ? seg.Cols : Math.Max(1, seg.Text.Length);
            BuildSegments(seg, col, width);
            col += width;
        }
    }

    /// <summary>
    /// 把一段按「选区 / 光标列」切成若干子段。宽度按 <see cref="VtScreen.RuneWidth"/> 推进，
    /// 双宽字符整格算一格，不会被光标劈成两半。
    /// </summary>
    private void BuildSegments(TerminalSegment seg, int startCol, int width)
    {
        if (!HasSpan && !IsCursorIn(startCol, width) && !HasHitIn(startCol, width))
        {
            _line.Add(seg with { Cols = width });
            return;
        }

        var sb = new StringBuilder();
        var col = startCol;
        var segStart = startCol;
        var state = 0;   // 位 1 = 光标，位 2 = 选区，位 4 = 搜索命中

        void Flush(int endCol)
        {
            if (sb.Length == 0) return;
            var cursor = (state & 1) != 0;
            var selected = (state & 2) != 0;
            var match = (state & 4) != 0;
            UiBrush? bg = seg.Bg;
            UiBrush? fg = seg.Fg;
            if (match) bg = TerminalThemeDefaults.Match;
            if (selected) bg = TerminalThemeDefaults.Selection;
            if (cursor)
            {
                if (_focused && _cursorOn)
                {
                    bg = TerminalThemeDefaults.Cursor;
                    fg = TerminalThemeDefaults.CursorText;
                }
                else bg = TerminalThemeDefaults.UnfocusedCursor;
            }
            _line.Add(seg with
            {
                Text = sb.ToString(),
                Bg = bg,
                Fg = fg,
                Cols = Math.Max(1, endCol - segStart),
            });
            sb.Clear();
            segStart = endCol;
        }

        foreach (var rune in seg.Text.EnumerateRunes())
        {
            var w = Math.Max(1, VtScreen.RuneWidth(rune.Value));
            var isCursor = IsCursorIn(col, w);
            var isSelected = !isCursor && IsColumnSelected(col, w);
            var isMatch = !isCursor && !isSelected && HasHitIn(col, w);
            var next = (isCursor ? 1 : 0) | (isSelected ? 2 : 0) | (isMatch ? 4 : 0);
            if (sb.Length > 0 && state != next)
            {
                Flush(col);
                state = next;
            }
            else if (sb.Length == 0) state = next;
            sb.Append(rune.ToString());
            col += w;
        }
        Flush(col);
    }

    private bool HasHitIn(int start, int width)
    {
        if (_hits.Count == 0) return false;
        var end = start + Math.Max(1, width);
        foreach (var (hitStart, hitEnd) in _hits)
        {
            if (hitStart < end && hitEnd > start) return true;
        }
        return false;
    }

    private bool IsCursorIn(int start, int width) => _cursorCol >= start && _cursorCol < start + Math.Max(1, width);

    private bool IsColumnSelected(int start, int width) =>
        HasSpan && start < _span.End && start + Math.Max(1, width) > _span.Start;

    // 选区 / 光标 / 搜索命中画刷：主题色由 TerminalThemeDefaults 统一下发（浅色右栏也够对比度）。
    internal static UiBrush SelectionBrush => TerminalThemeDefaults.Selection;
    internal static UiBrush MatchBrush => TerminalThemeDefaults.Match;
    internal static UiBrush CursorBrush => TerminalThemeDefaults.Cursor;
    internal static UiBrush CursorTextBrush => TerminalThemeDefaults.CursorText;
    internal static UiBrush UnfocusedCursorBrush => TerminalThemeDefaults.UnfocusedCursor;
}

/// <summary>终端文本快照（<c>terminal_snapshot</c>）：字符网格尺寸 + 文本 + 是否被字符上限截断。</summary>
public sealed record TerminalTextSnapshot(string Text, bool Truncated, int Cols, int Rows);

/// <summary>
/// 内嵌终端面板（对标 Windows Terminal / ZCode 底部 Terminal）：
/// ConPTY 宿主（<see cref="TerminalHost"/>）+ VT 屏幕缓冲（<see cref="VtScreen"/>）网格渲染。
/// <para>
/// 输出路径：ConPTY 读线程 → <see cref="QueueOutput"/> 积压缓冲 → 每帧一次
/// <see cref="FlushOutput"/>（一次 Feed + 一次脏行渲染）。改动前每个 8 KB 读块都整屏重建，
/// 持续输出时 UI 线程被行对象分配占满，这是「卡顿」的直接来源。
/// </para>
/// </summary>
public partial class TerminalViewModel : ObservableObject
{
    private TerminalHost _host = new();

    /// <summary>A1：控件模式下的会话（进程内或独立宿主里的同一条 PTY）。</summary>
    private IPtySession? _ptySession;

    /// <summary>A1：进程级会话表的 key（页签 id）。为空时退回「宿主随 VM 存活」的旧模型。</summary>
    private readonly string _sessionId;

    private readonly ITerminalSessionRegistry _sessions;

    /// <summary>已分离：进程保留在会话表里，本 VM 不再持有读端。</summary>
    private bool _detached;

    private readonly VtScreen _screen = new(120, 30);

    // ── 控件模式（P4）：VT 解析 / 缓冲 / 选区由 Iciclecreek TerminalControl 持有 ──
    // 这些委托由面板在控件挂载后写入，读侧（快照 / 上下文 / 自动化文本）因此不需要知道控件。
    private Func<string>? _controlPlainText;
    private Func<bool>? _controlHasSelection;
    private Func<string>? _controlSelectedText;
    private Func<bool>? _controlAlternate;
    private Func<int>? _controlCols;
    private Func<int>? _controlRows;
    private Func<bool, int, int, TerminalTextSnapshot>? _controlSnapshot;
    private Func<string, bool, int>? _controlSearch;
    private Func<int, int>? _controlSearchStep;
    private string? _titleOverride;
    private string? _dirOverride;

    /// <summary>true = 终端控件接管渲染与缓冲（默认路径）；false = 旧自绘 VtScreen（COAX_TERMINAL_LEGACY）。</summary>
    public bool ControlMode { get; private set; }

    /// <summary>本进程用哪条渲染路径；面板与 VM 必须看同一个值，否则 PTY 的读者会对不上。</summary>
    public static bool ControlRendering { get; } =
        Environment.GetEnvironmentVariable("COAX_TERMINAL_LEGACY") != "1";

    /// <summary>控件模式下 <see cref="EnsureStarted"/> / <see cref="EnsureStartedAsync"/> 先起的宿主连接，等面板 Attach 时取走。</summary>
    private Services.TerminalHostPtyConnection? _controlConnection;

    /// <summary>控件模式启动请求在途（1 = 后台正在拉宿主 / 附着 PTY）。</summary>
    private int _startInFlight;

    /// <summary>启动代号：页签关闭 / 重启 / 分离后在途的异步结果作废。</summary>
    private int _startEpoch;

    /// <summary>控件模式的连接已就绪（UI 线程回调）：面板收到后取连接挂载。</summary>
    public event Action? ControlConnectionReady;

    /// <summary>取证：最近一次异步启动从请求到连接就绪的耗时（毫秒；0 = 还没量到）。</summary>
    public double ControlStartMs { get; private set; }

    /// <summary>控件模式重启后请求面板重新 AttachConnection（宿主已换新一代 conpty）。</summary>
    public event Action? ControlRestartRequested;

    /// <summary>控件模式：VM 侧写入走控件（它持有同一条 PTY 的输入路径）。</summary>
    public event Func<string, Task>? ControlInputRequested;

    /// <summary>取证：控件模式重启信号的发出次数。</summary>
    public int ControlRestartSignals { get; private set; }

    /// <summary>
    /// 最近一次排版得到的控件字符网格。新页签按它创建 PTY：右侧栏宽度对所有终端页签一致，
    /// 随包 OpenConsole 的 <c>--width/--height</c> 因此与面板一致，子进程不用先按 120x30 排版再被拉宽。
    /// </summary>
    public (int Cols, int Rows)? ControlGridHint { get; internal set; }

    /// <summary>排版完成后记录控件网格（面板在 <c>LayoutUpdated</c> 调用），供下一个终端页签起 PTY。</summary>
    public void NoteControlGrid(int cols, int rows)
    {
        if (cols > 0 && rows > 0) ControlGridHint = (cols, rows);
    }

    /// <summary>
    /// 控件模式把当前网格推给 PTY。Iciclecreek 只在 attach 之后网格再变化时才 Resize，
    /// 首次排版发生在 attach 之前，子进程会一直停在创建尺寸（实测 resizeHr 始终 -1）。
    /// </summary>
    public void SyncHostGrid(int cols, int rows)
    {
        if (!ControlMode || !Running || cols <= 0 || rows <= 0) return;
        // 独立 PTY 宿主 / SSH 会话下 _host 没有运行，尺寸只能走当前会话；
        // 只碰 _host 会让会话停在创建尺寸，全屏 TUI 按别的列宽排版后在本地面板里折行错乱。
        if (_ptySession is { } session)
        {
            if (cols == session.Columns && rows == session.Rows) return;
            session.Resize(cols, rows);
            return;
        }
        if (cols == _host.Columns && rows == _host.RowsCount) return;
        _host.Resize(cols, rows);
    }

    /// <summary>
    /// 接入控件侧的读侧表面：全文 / 选区 / 替代屏 / 网格 / 快照 / 搜索。控件挂载后由面板调用一次，
    /// 关闭页签时不需要复位（VM 随后一起释放）。<paramref name="search"/> 返回命中格数，
    /// <paramref name="searchStep"/> 按方向跳一处并返回 1 基当前序号（0 = 无命中）。
    /// </summary>
    public void UseControlSurface(
        Func<string> plainText,
        Func<bool> hasSelection,
        Func<string> selectedText,
        Func<bool> alternateScreen,
        Func<int> cols,
        Func<int> rows,
        Func<bool, int, int, TerminalTextSnapshot> snapshot,
        Func<string, bool, int>? search = null,
        Func<int, int>? searchStep = null)
    {
        _controlPlainText = plainText;
        _controlHasSelection = hasSelection;
        _controlSelectedText = selectedText;
        _controlAlternate = alternateScreen;
        _controlCols = cols;
        _controlRows = rows;
        _controlSnapshot = snapshot;
        _controlSearch = search;
        _controlSearchStep = searchStep;
    }
    private readonly Action<Action> _post;
    private readonly IUiScheduler _scheduler;
    private readonly IClipboardService _clipboard;
    private readonly Action<string>? _log;
    private readonly string _cwd;
    private readonly Osc133Parser? _history;
    private readonly TerminalProfileConfig? _profile;

    /// <summary>shell 集成 nonce（R3）：随机串写进启动环境，OSC 633/133 的 E/D 标记必须回带。</summary>
    private readonly string _nonce;

    /// <summary>已经并入 <see cref="Lines"/> 的回滚行数（含被裁掉的头部，见 <see cref="VtScreen.ScrollbackDropped"/>）。</summary>
    private int _renderedScrollback;

    /// <summary>未解析的 ConPTY 输出积压（生产方是读线程，消费方是 UI 线程）。</summary>
    private readonly StringBuilder _pending = new();
    private readonly object _pendingGate = new();
    private int _flushScheduled;

    /// <summary>屏行版本缓存（与 <see cref="Lines"/> 一一对应；回滚段恒为 0）。</summary>
    private readonly List<int> _rowVer = [];
    private bool _altSeen;
    private int _scrollEpochSeen;
    private long _droppedSeen;
    /// <summary>上一帧的光标行（列表下标）：滚动快速路径下用它清掉旧行的光标装饰。</summary>
    private int _cursorLineSeen = -1;

    /// <summary>OSC 133 命令块首行的流位置（流位置 = 丢弃数 + 列表下标，裁剪后仍稳定）。</summary>
    private readonly HashSet<long> _promptStarts = [];

    private bool _focused = true;
    private bool _cursorOn = true;

    /// <summary>用户关掉了失败命令条（下一条命令结束时复位）。</summary>
    private bool _quickFixDismissed;
    /// <summary>上一次见到的命令记录版本（Quick Fix 可见性据此刷新）。</summary>
    private int _recordVersion;

    // 字符级选区：锚点 + 光标格；列选择（Alt）时按列区间。
    private (int Row, int Col) _selAnchor = (-1, -1);
    private (int Row, int Col) _selCaret = (-1, -1);
    private (int Top, int Bottom) _decorated = (-1, -1);

    public TerminalViewModel(string cwd, Action<Action> post, bool shellIntegration = false,
        TerminalProfileConfig? profile = null, IUiScheduler? scheduler = null,
        IClipboardService? clipboard = null, string? sessionId = null,
        ITerminalSessionRegistry? sessions = null, Action<string>? log = null)
    {
        _cwd = cwd;
        _post = post;
        _scheduler = scheduler ?? UiDefaults.Scheduler;
        _clipboard = clipboard ?? UiDefaults.CopyPaste;
        _log = log;
        _sessionId = sessionId?.Trim() ?? "";
        _sessions = sessions ?? TerminalSessionRegistry.Shared;
        _profile = profile;
        _nonce = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8));
        if (shellIntegration && TerminalSettings.ShellIntegration)
            _history = new Osc133Parser { Nonce = _nonce };
        // 条目名的三路输入（OSC 0/2 标题 / OSC 133 命令行 / OSC 7 的 cwd）任一变化都要重算标题，
        // 订阅放在这里：Feed 与 Push 都在 UI 线程同步回调，转发不会跨线程。
        _screen.TitleChanged += _ => TitleInputChanged?.Invoke();
        _screen.WorkingDirectoryChanged += _ => TitleInputChanged?.Invoke();
        _screen.Bell += () => BellReceived?.Invoke();
        _screen.PromptMark += (kind, row) =>
        {
            if (kind is not ('A' or 'B' or 'M')) return;
            var stream = StreamPosition(row);
            if (!_promptStarts.Add(stream)) return;
            var at = (int)(stream - _screen.ScrollbackDropped);
            if (at >= 0 && at < Lines.Count) Lines[at].IsPromptStart = true;
            PromptBlocksChanged?.Invoke();
        };
        _screen.ClipboardWrite += text =>
        {
            // B1-3 / S-10：即使旧路径解析器放行，也只在策略允许时写剪贴板；写入失败记日志。
            if (!TerminalOscPolicy.ClipboardWriteEnabled) return;
            if (text.Length == 0 || text.Length > TerminalOscPolicy.MaxClipboardWriteBytes) return;
            _ = ApplyClipboardWriteAsync(text);
        };
        // OSC 10/11/4 的查询回包：程序（如 nvim / 主题探测脚本）等这一行才继续。
        _screen.OscResponse += text =>
        {
            if (!string.IsNullOrEmpty(text)) SendRaw(text);
        };
        _screen.ColorsChanged += () => OnPropertyChanged(nameof(DefaultBackgroundColor));
        if (_history is not null) _history.CommandChanged += _ => TitleInputChanged?.Invoke();
        Lines.CollectionChanged += (_, __) => HasOutput = Lines.Count > 0;
        _host.DataReceived += QueueOutput;
        _host.Exited += code => _post(() =>
        {
            Running = false;
            StatusText = $"Process exited (code {code})";
            FlushOutput();
        });
    }

    public string Cwd => _cwd;

    /// <summary>OSC 0/2 设置的窗口标题（空串表示没有设置过）。</summary>
    public string ScreenTitle => _titleOverride ?? _screen.Title;

    /// <summary>控件模式：标题来自控件的 <c>TitleChanged</c>（OSC 0/2）。</summary>
    public void SetScreenTitle(string title)
    {
        if (string.Equals(_titleOverride, title, StringComparison.Ordinal)) return;
        _titleOverride = title;
        OnPropertyChanged(nameof(ScreenTitle));
        TitleInputChanged?.Invoke();
    }

    /// <summary>控件模式：OSC 7 上报的 cwd。</summary>
    public void SetWorkingDirectory(string dir)
    {
        if (string.Equals(_dirOverride, dir, StringComparison.Ordinal)) return;
        _dirOverride = dir;
        OnPropertyChanged(nameof(WorkingDirectory));
        TitleInputChanged?.Invoke();
    }

    /// <summary>当前前台命令行（OSC 133 的 E/D 携带）；未注入 shell 集成时为空串。</summary>
    public string ForegroundCommand => _history?.ForegroundCommand ?? "";

    /// <summary>当前工作目录：OSC 7 / ConEmu 9;9 优先，其次创建终端时的 cwd。</summary>
    public string WorkingDirectory => _dirOverride ?? (_screen.WorkingDirectory is { Length: > 0 } live ? live : _cwd);

    /// <summary>标题、命令行或 cwd 变了：条目名需要按 <see cref="TerminalTitleFormatter.Format"/> 重算。</summary>
    public event Action? TitleInputChanged;

    /// <summary>bell：面板闪一次页签 / 边缘提示。</summary>
    public event Action? BellReceived;

    /// <summary>命令块变化（可跳到上一个 / 最后一个提示符）。</summary>
    public event Action? PromptBlocksChanged;

    /// <summary>面板需要把某一行滚进视口（命令导航 / 搜索命中）。</summary>
    public event Action<int>? ScrollToLineRequested;

    /// <summary>Ctrl+点击文件路径链接：交给宿主文件查看器打开（<c>path:line</c> 原样传）。</summary>
    public event Action<string>? FileReferenceRequested;

    /// <summary>失败命令 Quick Fix：上下文文本交给宿主写入会话输入框。</summary>
    public event Action<string>? QuickFixRequested;

    public void RequestFileReference(string reference) => FileReferenceRequested?.Invoke(reference);

    /// <summary>终端诊断日志出口（S-09 / S-10 拒绝原因等）。</summary>
    public void Log(string message) => _log?.Invoke(message);

    private async Task ApplyClipboardWriteAsync(string text)
    {
        try { await _clipboard.SetTextAsync(text).ConfigureAwait(false); }
        catch (Exception ex) { _log?.Invoke("[terminal] 写入剪贴板失败：" + ex.Message); }
    }

    public bool ShellIntegrationEnabled => _history is not null;

    /// <summary>子进程 pid（关闭确认文案 / 诊断用）。</summary>
    public int ChildPid => _ptySession?.ChildPid ?? _host.ChildPid;

    public IReadOnlyList<TerminalCommandRecord> History(int maxCommands) =>
        _history?.Snapshot(maxCommands) ?? [];

    // ── R3 / R8.3：失败命令 Quick Fix ──

    /// <summary>最近一条已结束的命令（null = 还没有命令结束）。</summary>
    private TerminalCommandRecord? LatestCommand
    {
        get
        {
            var records = _history?.Snapshot(1);
            return records is { Count: > 0 } ? records[^1] : null;
        }
    }

    /// <summary>最近一条命令失败（退出码非 0）且用户没关掉失败条。</summary>
    public bool HasFailedCommand => !_quickFixDismissed && LatestCommand is { ExitCode: int code } && code != 0;

    /// <summary>失败条上的摘要文本。</summary>
    public string FailedCommandSummary
    {
        get
        {
            var record = LatestCommand;
            if (record is null || record.ExitCode is null or 0) return "";
            var command = Services.GraphemeTruncation.Truncate(record.Command, 90);
            return "Command failed (exit " + record.ExitCode + "): " + command;
        }
    }

    /// <summary>把失败命令 + 退出码 + 末尾输出拼成会话上下文（解释 / 修复两个动作共用）。</summary>
    public string BuildFailureContext(string intent)
    {
        var record = LatestCommand;
        if (record is null) return "";
        var output = record.Output.TrimEnd();
        if (output.Length > 2000) output = "…" + output[^2000..];
        var sb = new StringBuilder(256 + output.Length);
        sb.Append(intent == "fix" ? "请定位并修复下面这条终端命令的失败：" : "请解释下面这条终端命令为什么失败：").Append('\n');
        sb.Append("命令：").Append(record.Command).Append('\n');
        sb.Append("退出码：").Append(record.ExitCode?.ToString() ?? "未知").Append('\n');
        sb.Append("输出（末尾）：\n").Append(output).Append('\n');
        return sb.ToString();
    }

    /// <summary>失败条动作：把上下文交给宿主插进会话输入框。</summary>
    public void RequestQuickFix(string intent)
    {
        var context = BuildFailureContext(intent);
        if (context.Length == 0) return;
        _quickFixDismissed = true;
        OnPropertyChanged(nameof(HasFailedCommand));
        QuickFixRequested?.Invoke(context);
    }

    /// <summary>关掉失败条；下一条命令结束时重新参与判定。</summary>
    public void DismissQuickFix()
    {
        _quickFixDismissed = true;
        OnPropertyChanged(nameof(HasFailedCommand));
    }

    public bool PromptReady => _history?.PromptReady ?? false;

    /// <summary>OSC 133 记录到的命令块起始行（当前列表下标，升序）。</summary>
    public IReadOnlyList<int> PromptStarts
    {
        get
        {
            var dropped = _screen.ScrollbackDropped;
            return _promptStarts.Select(s => (int)(s - dropped)).Where(v => v >= 0).OrderBy(v => v).ToArray();
        }
    }

    public TerminalLines Lines { get; } = [];

    [ObservableProperty]
    private bool _hasOutput;

    [ObservableProperty]
    private string _input = "";

    [ObservableProperty]
    private bool _running;

    /// <summary>
    /// 控件报告的 shell 是否正在跑一条命令（OSC 133 C→D）。关闭确认与页签标记用它区分
    /// 「空闲提示符」和「命令执行中」，两者都算进程在跑（§6.8）。
    /// </summary>
    [ObservableProperty]
    private bool _shellBusy;

    /// <summary>本页签是否注入了 OSC 133 shell 集成；没有时 <c>ShellState</c> 不变化，关闭确认退回进程存活判断。</summary>
    public bool ShellIntegrationOn => _history is not null;

    [ObservableProperty]
    private string _statusText = "Not started";

    public string ShellText => ShellNameText + (Running ? " ●" : "");

    /// <summary>取证/诊断：宿主存活、子进程 pid、最近一次写入失败原因与 ConPTY 后端。</summary>
    public string HostDiagnostics => _ptySession is { } session
        ? session.Diagnostics + " " + ConPtyApi.Diagnostics
        : $"alive={_host.IsRunning} pid={_host.ChildPid} writeErr='{_host.LastWriteError}' " +
          $"resizeHr=0x{_host.LastResizeHr:X8} size={_host.Columns}x{_host.RowsCount} " +
          $"enhRc={_host.EnhanceResultText} " + ConPtyApi.Diagnostics;

    private string ShellNameText => _host.ShellName.Length == 0
        ? "?"
        : char.ToUpperInvariant(_host.ShellName[0]) + _host.ShellName[1..];

    /// <summary>挂载时按需启动（幂等）。<paramref name="shellOverride"/> 仅诊断/实测用。</summary>
    public void EnsureStarted(string? shellOverride = null)
    {
        if (Running) return;
        if (ControlRendering)
        {
            // 异步启动已在途：结果由 ControlConnectionReady 交给面板，这里不再起第二条连接。
            if (Volatile.Read(ref _startInFlight) == 1) return;
            // 控件路径：PTY 先起来，连接留给面板 Attach；这里不启输出泵，避免两个读者抢同一条流。
            _controlConnection ??= StartControlSession(shellOverride);
            return;
        }
        try
        {
            var options = BuildStartOptions(shellOverride);
            _host.Start(options);
            Running = true;
            StatusText = TrustNotice is null ? "Connected (ConPTY)" : "Restricted mode: fell back to the default shell";
            if (TrustNotice is not null && !ControlMode) QueueOutput("\u001b[33m" + TrustNotice + "\u001b[0m\r\n");
            OnPropertyChanged(nameof(ShellText));
            OnPropertyChanged(nameof(TrustNotice));
        }
        catch (Exception ex)
        {
            StatusText = "Start failed: " + ex.Message;
        }
    }

    /// <summary>
    /// 非阻塞启动（UI 入口用）：控件模式下把「拉宿主 / 附着 PTY / ConPTY 拉起」整段放到后台线程，
    /// 主线程只翻一个「Starting…」状态；连接就绪后经 <see cref="ControlConnectionReady"/> 交给面板。
    /// 这样点「新建终端」不再把窗口主线程交给宿主握手（右侧面板不会跟着卡住）。
    /// </summary>
    public void EnsureStartedAsync(string? shellOverride = null)
    {
        if (Running) return;
        if (!ControlRendering)
        {
            EnsureStarted(shellOverride);
            return;
        }
        if (Interlocked.Exchange(ref _startInFlight, 1) == 1) return;
        StatusText = "Starting terminal…";
        var epoch = Volatile.Read(ref _startEpoch);
        // 标题 / 选项都在 UI 线程取好：后台只做「拉宿主 + 附着」这段真耗时。
        var title = ScreenTitle;
        var clock = Stopwatch.StartNew();
        _ = Task.Run(() =>
        {
            Services.TerminalHostPtyConnection? connection = null;
            string? error = null;
            try
            {
                connection = AttachControlSession(BuildStartOptions(shellOverride), title);
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
            _post(() => CompleteControlStart(connection, error, epoch, clock.Elapsed));
        });
    }

    /// <summary>异步启动落地（UI 线程）：成功时把连接挂上并通知面板，失败只写状态。</summary>
    private void CompleteControlStart(Services.TerminalHostPtyConnection? connection, string? error, int epoch,
        TimeSpan elapsed)
    {
        Interlocked.Exchange(ref _startInFlight, 0);
        if (epoch != Volatile.Read(ref _startEpoch))
        {
            // 页签已关 / 重启 / 分离：这条连接不该再挂到本页签上。
            connection?.Dispose();
            return;
        }
        if (connection is null)
        {
            StatusText = "Start failed: " + (error ?? "unknown");
            return;
        }
        ApplyControlAttachment(connection);
        _controlConnection = connection;
        ControlStartMs = elapsed.TotalMilliseconds;
        ControlConnectionReady?.Invoke();
    }

    /// <summary>面板取走已就绪的控件连接（取走后由面板 AttachConnection）。</summary>
    public Services.TerminalHostPtyConnection? TryTakeControlConnection()
    {
        var connection = _controlConnection;
        _controlConnection = null;
        return connection;
    }

    /// <summary>控件模式启动请求是否在途（面板据此等 <see cref="ControlConnectionReady"/> 而不是同步起）。</summary>
    public bool ControlStartPending => Volatile.Read(ref _startInFlight) == 1;


    /// <summary>
    /// P4/A1 控件模式启动：从会话表取得宿主与一条控件读端；宿主不在时启动，已分离时复用并回放日志。
    /// 返回的连接由面板 <c>AttachConnection</c>；失败返回 null，原因写在 <see cref="StatusText"/>。
    /// </summary>
    public Services.TerminalHostPtyConnection? StartControlSession(string? shellOverride = null)
    {
        if (_controlConnection is { } pending)
        {
            // 已经被 EnsureStarted 起过：把那条连接交给面板，保证只有一个读者。
            _controlConnection = null;
            return pending;
        }
        try
        {
            var connection = AttachControlSession(BuildStartOptions(shellOverride), ScreenTitle);
            ApplyControlAttachment(connection);
            return connection;
        }
        catch (Exception ex)
        {
            StatusText = "Start failed: " + ex.Message;
            return null;
        }
    }

    /// <summary>
    /// 控件模式附着（不碰可观察状态，可在后台线程跑）：宿主不在时拉起，已分离时复用并回放日志。
    /// 返回的连接由面板 <c>AttachConnection</c>；失败抛异常，原因由调用方写进状态。
    /// </summary>
    private Services.TerminalHostPtyConnection AttachControlSession(TerminalStartOptions options, string title)
    {
        if (_sessionId.Length > 0)
        {
            var lease = _sessions.Attach(_sessionId, title, _cwd, options);
            // 独立宿主在首次启动时生成 nonce：重挂接沿用会话里那一个，OSC 133 标记才认得出。
            if (_history is { } history && lease.Nonce is { Length: > 0 } nonce) history.Nonce = nonce;
            return new Services.TerminalHostPtyConnection(lease.Session, lease.Reader, lease.Journal);
        }
        // 无会话 id（单测 / 直接构造）：退回「本机宿主 + 控件直读」的旧路径。
        if (!_host.IsRunning) _host.StartForControl(options);
        return new Services.TerminalHostPtyConnection(new LocalPtySession(_host), _host.OutputStream ?? Stream.Null);
    }

    /// <summary>控件模式连接就绪：在 UI 线程把会话 / 状态落到 VM 上。</summary>
    private void ApplyControlAttachment(Services.TerminalHostPtyConnection connection)
    {
        _ptySession = connection.Session;
        ControlMode = true;
        Running = true;
        StatusText = TrustNotice is null ? "Connected (ConPTY)" : "Restricted mode: fell back to the default shell";
        OnPropertyChanged(nameof(ShellText));
        OnPropertyChanged(nameof(TrustNotice));
        _detached = false;
    }

    /// <summary>
    /// 启动参数（R5 门禁 + shell 集成 nonce）：自绘与控件两条路径共用，保证「受限模式退回默认 shell」
    /// 与「nonce 环境」不会在换控件后丢掉。预执行门禁脚本对 PowerShell 常驻注入，不依赖历史开关；
    /// internal：单测据此核对注入条件。
    /// </summary>
    internal TerminalStartOptions BuildStartOptions(string? shellOverride)
    {
        // SSH 远端模式：终端直接托管一台 ssh 交互会话（登录后在远端工作区里开 PowerShell）。
        if (shellOverride is null && Coax.Acp.Remote.SshRemote.Current is { IsConnected: true } remote)
        {
            TrustNotice = null;
            var (remoteCols, remoteRows) = ControlGridHint ?? (_host.Columns, _host.RowsCount);
            if (remoteCols <= 0) remoteCols = 120;
            if (remoteRows <= 0) remoteRows = 30;
            return BuildRemoteStartOptions(remote, remoteCols, remoteRows);
        }
        // R5 门禁：未信任工作区里，引用工作区脚本/程序的 profile 不执行，退回默认 shell 并说明原因。
        var (effectiveProfile, trustNotice) = TerminalTrustGate.Apply(_profile, _cwd);
        TrustNotice = trustNotice;
        // 网格用最近一次排版的结果：新页签与已有终端共用右侧栏宽度，ConPTY 创建尺寸直接对齐面板。
        var (startCols, startRows) = ControlGridHint ?? (_host.Columns, _host.RowsCount);
        var options = TerminalStartOptions.FromProfile(_cwd, effectiveProfile, null,
            startCols, startRows, shellOverride);
        // 命令历史（OSC 133）与预执行门禁都走 -EncodedCommand：门禁对 PowerShell 常驻，
        // 不跟 terminal.history 开关走，关掉历史也要拦破坏性命令。
        var initScript = _history is null ? "" : ShellIntegration.Script;
        if (Services.TerminalHost.IsPowerShell(options.ShellPath))
        {
            if (initScript.Length > 0) initScript += "\n";
            initScript += TerminalGuardScript.Build();
        }
        options = options with { InitScript = initScript.Length == 0 ? null : initScript };
        // nonce 走环境变量进 shell 集成脚本；受限工作区不追加工作区来源的环境（R5）。
        if (_history is not null)
        {
            var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (options.Env is not null)
                foreach (var (key, value) in options.Env) env[key] = value;
            env["COAX_TERM_NONCE"] = _nonce;
            options = options with { Env = env };
        }
        return options;
    }

    private TerminalStartOptions BuildRemoteStartOptions(Coax.Acp.Remote.SshRemote remote, int cols, int rows)
    {
        var shell = remote.Profile.ShellExe;
        var targetScript = string.IsNullOrWhiteSpace(_cwd)
            ? ""
            : "Set-Location -LiteralPath '" + _cwd.Replace("'", "''") + "'";
        // 远端默认终端是 pwsh，ssh 把命令行交给 pwsh -Command 解析：路径须用调用运算符 + 单引号，
        // 写双引号会在本地 ssh 参数解析时被剥掉，远端把 C:\Program 当成命令名。
        var invokeShell = "& '" + shell.Replace("'", "''") + "'";
        string remoteCommand;
        if (targetScript.Length > 0)
        {
            var enc = Convert.ToBase64String(Encoding.Unicode.GetBytes(targetScript));
            remoteCommand = invokeShell + " -NoLogo -NoProfile -NoExit -EncodedCommand " + enc;
        }
        else
        {
            remoteCommand = invokeShell + " -NoLogo -NoProfile -NoExit";
        }
        var sb = new StringBuilder();
        sb.Append("-tt -o BatchMode=yes -o ConnectTimeout=10 -o StrictHostKeyChecking=accept-new");
        sb.Append(" -o ServerAliveInterval=30 -o ServerAliveCountMax=3");
        if (remote.Options.Port is int port) sb.Append(" -p ").Append(port);
        if (!string.IsNullOrWhiteSpace(remote.Options.IdentityFile))
            sb.Append(" -i \"").Append(remote.Options.IdentityFile!.Replace("\"", "\\\"")).Append('"');
        sb.Append(" \"").Append(remote.Options.Target.Replace("\"", "\\\"")).Append("\" ").Append(remoteCommand);
        return new TerminalStartOptions
        {
            Cwd = Path.GetTempPath(),
            ShellPath = remote.SshExecutable,
            ShellArgs = sb.ToString(),
            Columns = cols,
            Rows = rows,
            ProfileId = "ssh-remote",
            PreserveShellProfile = true,
        };
    }

    /// <summary>受限模式拒绝执行 profile 的原因（null = 未触发）；启动后显示在终端首行。</summary>
    public string? TrustNotice { get; private set; }

    /// <summary>页签 profile（新建终端时选择；null = 默认探测结果）。</summary>
    public TerminalProfileConfig? Profile => _profile;

    public string ProfileName => _profile?.Name ?? "Default";

    [RelayCommand]
    private void Send()
    {
        var text = Input;
        if (text.Length == 0) return;
        Input = "";
        SendRaw(text + "\r");
    }

    /// <summary>发送控制字符（如 \x03 = Ctrl+C 中断当前命令）。</summary>
    public void SendControl(string control) => SendRaw(control);

    /// <summary>
    /// WT 式直通输入：按键/文本按原样写进 ConPTY，由 shell 自己处理 Tab 补全、
    /// ↑↓ 历史、行编辑与 Ctrl+C；面板只负责回显网格。
    /// </summary>
    public void SendRaw(string text)
    {
        if (!Running || string.IsNullOrEmpty(text)) return;
        // 控件模式由控件持有写端：VM 侧写入（agent、探针、历史回填）统一交给它，
        // 直写 host 会绕开控件的输入路径。
        if (ControlInputRequested is { } writer) { _ = writer(text); return; }
        if (ControlMode && _ptySession is { } session)
        {
            try
            {
                var bytes = Encoding.UTF8.GetBytes(text);
                session.WriterStream.Write(bytes, 0, bytes.Length);
                session.WriterStream.Flush();
            }
            catch (Exception) { /* 会话已分离 */ }
            return;
        }
        _ = _host.SendAsync(text);
    }

    /// <summary>把 conhost 挂到主窗口（R2 的 Reparent 入口）。</summary>
    public void AttachWindow(IntPtr handle) => _host.AttachWindow(handle);

    /// <summary>把 conhost 从窗口摘下（R2 的 Release 入口；跨窗口迁移的分离步骤）。</summary>
    public void DetachWindow() => _host.Detach();

    /// <summary>页签可见性同步到 conhost（R2 的 ShowHide 入口）。</summary>
    public void SetVisible(bool visible) => _host.SetVisible(visible);

    /// <summary>Ctrl+L 的本地清屏（R2 的 Clear 入口）。</summary>
    public void ClearScreenBuffer() => _host.ClearScreen();

    /// <summary>粘贴：按 bracketed paste 状态包裹（多行粘贴的第二道保险在面板里）。</summary>
    public void SendPaste(string text)
    {
        if (!Running || text.Length == 0) return;
        var payload = TerminalInputRouter.Paste(text, BracketedPaste);
        // 控件模式由控件持有写端：与 SendRaw 走同一条路径，绕开控件的输入管线会让 bracketed
        // paste / 输入态跟踪与实际按键不一致。
        if (ControlInputRequested is { } writer) { _ = writer(payload); return; }
        SendRaw(payload);
    }

    /// <summary>bracketed paste 实际生效状态：shell 请求了 2004 且用户没有忽略（R1）。</summary>
    public bool BracketedPaste => _screen.BracketedPaste && !TerminalSettings.IgnoreBracketedPasteMode;

    /// <summary>探针：屏幕侧是否收到 2004 请求（忽略开关之外的原值，R1 验收用）。</summary>
    public bool ScreenBracketedPaste => _screen.BracketedPaste;

    /// <summary>OSC 11 设置的背景色（null = 跟随主题）。</summary>
    public UiColor? DefaultBackgroundColor =>
        _screen.DefaultBackground is { } bg ? UiColor.FromRgb(bg.R, bg.G, bg.B) : null;    public bool MouseTracking => _screen.MouseTracking;
    public VtMouseMode MouseMode => _screen.MouseMode;
    public bool MouseSgr => _screen.MouseSgr;
    public bool AlternateScreen => _controlAlternate?.Invoke() ?? _screen.AlternateScreen;

    /// <summary>鼠标上报（SGR 编码；1015 走 X10 兼容编码）。</summary>
    public void SendMouse(int button, int col, int row, bool release, bool motion)
    {
        if (!Running || !_screen.MouseTracking) return;
        var cb = button;
        if (motion) cb += 32;
        if (_screen.MouseSgr)
                SendRaw($"\x1b[<{cb};{col + 1};{row + 1}{(release ? 'm' : 'M')}");
        else
        {
            var legacy = release ? 3 : cb;
            SendRaw("\x1b[M" + (char)(32 + legacy) + (char)(32 + Math.Clamp(col + 1, 1, 223)) +
                                (char)(32 + Math.Clamp(row + 1, 1, 223)));
        }
    }

    /// <summary>滚轮上报（button 64 = 上，65 = 下）。</summary>
    public void SendWheel(bool up, int col, int row)
    {
        if (!Running || !_screen.MouseTracking) return;
        SendMouse(up ? 64 : 65, col, row, release: false, motion: false);
    }

    public void SendFocus(bool focused)
    {
        if (!Running) return;
        SendRaw(focused ? "\x1b[I" : "\x1b[O");
    }

    [RelayCommand]
    private void Clear()
    {
        _screen.Reset();
        Lines.Clear();
        _rowVer.Clear();
        _renderedScrollback = 0;
        _promptStarts.Clear();
        ResetRenderCaches();
    }

    /// <summary>全文（历史 + 当前屏），复制/取证用。</summary>
    public string PlainText => _controlPlainText?.Invoke()
        ?? string.Join("\n", Lines.Select(line => line.Text).ToArray());

    /// <summary>缓冲总行数（控件模式的行集合在控件里，<see cref="Lines"/> 只有本地回显）。探针用。</summary>
    public int BufferRowCount
    {
        get
        {
            if (ControlMode && _controlSnapshot is { } snapshot)
            {
                var text = snapshot(true, 1 << 24, 1 << 24).Text;
                return text.Length == 0 ? 0 : text.Count(c => c == '\n') + 1;
            }
            return Lines.Count;
        }
    }

    /// <summary>
    /// 只读文本快照（<c>terminal_snapshot</c> 的数据源，设计文档 §8.1）：
    /// <paramref name="includeScrollback"/> 为真取「历史 + 当前屏」，否则只取当前视口行；
    /// 末尾截取最近 <paramref name="maxLines"/> 行，再按 <paramref name="maxChars"/> 从尾部截断。
    /// </summary>
    public TerminalTextSnapshot SnapshotText(bool includeScrollback, int maxLines, int maxChars)
    {
        if (_controlSnapshot is { } controlSnapshot)
            return controlSnapshot(includeScrollback, maxLines, maxChars);
        IEnumerable<string> rows = includeScrollback
            ? Lines.Select(line => line.Text)
            : _screen.Render().Select(segs => string.Concat(segs.Select(s => s.Text)));
        var list = rows.Select(TrimRow).ToList();
        var lineTrimmed = list.Count > maxLines;
        if (lineTrimmed) list = list[^Math.Max(0, maxLines)..];
        var text = string.Join("\n", list);
        var truncated = lineTrimmed;
        if (text.Length > maxChars)
        {
            var start = text.Length - maxChars;
            if (start > 0 && start < text.Length && char.IsLowSurrogate(text[start])) start++;
            text = text[start..];
            truncated = true;
        }
        return new TerminalTextSnapshot(text, truncated, _screen.Cols, _screen.Rows);

        static string TrimRow(string row) => row.TrimEnd();
    }

    /// <summary>重启宿主进程（先停后起，屏幕一并复位）。</summary>
    [RelayCommand]
    private void Restart()
    {
        if (ControlMode && _sessionId.Length > 0) _sessions.Kill(_sessionId);
        _ptySession = null;
        _host.Stop();
        _screen.Reset();
        _history?.Clear();
        Lines.Clear();
        _rowVer.Clear();
        _renderedScrollback = 0;
        _promptStarts.Clear();
        ResetRenderCaches();
        Running = false;
        _controlConnection = null;
        // 在途的异步启动作废：旧一代的结果不能落到重启后的页签上。
        Interlocked.Increment(ref _startEpoch);
        if (ControlMode)
        {
            // 控件模式：屏幕缓冲在控件里，旧一代 conpty 退出后由面板重新 attach（§6.5 实施约束 2）。
            StatusText = "Restarting terminal…";
            ControlRestartSignals++;
            ControlRestartRequested?.Invoke();
            return;
        }
        EnsureStarted();
    }

    /// <summary>Ctrl+Shift+K：杀掉当前 shell 并重开一个新进程。</summary>
    [RelayCommand]
    private void Kill() => Restart();

    /// <summary>
    /// A1：关闭页签时把宿主交回会话表（进程保留，输出进日志），重新打开同一页签时接回。
    /// 不可分离（自绘路径 / 无会话 id / 进程已退出）时退回 <see cref="Shutdown"/>。
    /// </summary>
    public void Park()
    {
        if (_detached) return;
        if (!ControlMode || _sessionId.Length == 0 || _ptySession is null || !_ptySession.IsRunning)
        {
            Shutdown();
            return;
        }
        _detached = true;
        _sessions.Park(_sessionId);
        _ptySession = null;
        Running = false;
        _controlConnection = null;
        Interlocked.Increment(ref _startEpoch);
        _hiddenTimer?.Stop();
        _hiddenDirty = false;
        StatusText = "Detached (the process keeps running; reopen to reconnect)";
    }

    public void Shutdown()
    {
        if (ControlMode && _sessionId.Length > 0) _sessions.Kill(_sessionId);
        else _host.Dispose();
        _ptySession = null;
        Running = false;
        _controlConnection = null;
        Interlocked.Increment(ref _startEpoch);
        _hiddenTimer?.Stop();
        _hiddenDirty = false;
    }

    // ───────────────────────── 渲染（脏行增量）─────────────────────────

    /// <summary>
    /// 回滚历史 → 行集合的增量同步。行集合保持不变量
    /// <c>Lines[i] = 流位置 (ScrollbackDropped + i)</c>：回滚区在前、屏行在后。
    /// 每帧成本 O(Rows + 头部裁剪 + 尾部新增)，与回滚长度无关；改动前每块输出都整屏重建。
    /// </summary>
    private void RenderScreen()
    {
        var sw = Stopwatch.StartNew();
        var alloc0 = GC.GetAllocatedBytesForCurrentThread();
        var rebuilt = 0;
        var scrollback = _screen.ScrollbackCount;
        var dropped = _screen.ScrollbackDropped;
        var droppedDelta = (int)Math.Max(0, dropped - _droppedSeen);

        if (_scrollEpochSeen != _screen.ScrollbackEpoch || _renderedScrollback > scrollback)
        {
            _scrollEpochSeen = _screen.ScrollbackEpoch;
            _droppedSeen = dropped;
            _altSeen = _screen.AlternateScreen;
            rebuilt += RebuildAll();
            HasOutput = Lines.Count > 0;
            StatsRowsRebuilt += rebuilt;
            NoteRenderCost(sw.ElapsedTicks, alloc0);
            StatsFrames++;
            return;
        }

        // 光标行跟踪要在裁剪之前取：裁剪会让列表下标整体前移。
        var cursorBefore = CursorLineIndex;
        if (cursorBefore != _cursorLineSeen)
        {
            DecorateRow(_cursorLineSeen);
            _cursorLineSeen = cursorBefore;
        }

        // 1) 头部裁剪与尾部补齐合成一次集合变更：滚动到上限后每帧都会「丢 N 行 + 补 N 行」，
        // 分两次发 Reset 会让虚拟化面板每帧重建两遍可见容器（§1.1 持续输出的帧尖峰来源）。
        var want = scrollback + _screen.Rows;
        var shrink = Lines.Count > want;
        var remove = Math.Min(Lines.Count, Math.Max(droppedDelta, shrink ? Lines.Count - want : 0));
        var afterRemove = Lines.Count - remove;
        List<TerminalRow>? fresh = null;
        if (afterRemove < want)
        {
            fresh = new List<TerminalRow>(want - afterRemove);
            for (var i = afterRemove; i < want; i++)
            {
                fresh.Add(MakeRowForStream(dropped + i, listIndex: i));
                rebuilt++;
            }
        }
        if (remove > 0 || fresh is { Count: > 0 })
            Lines.TrimHeadAndAppend(remove, fresh ?? []);
        if (remove > 0)
        {
            if (_cursorLineSeen >= 0)
                _cursorLineSeen = _cursorLineSeen >= remove ? _cursorLineSeen - remove : -1;
            if (_rowVer.Count > remove) _rowVer.RemoveRange(0, remove);
            else _rowVer.Clear();
            if (_renderedScrollback >= remove) _renderedScrollback -= remove;
            else _renderedScrollback = 0;
            _droppedSeen = dropped;
        }
        if (shrink)
        {
            if (_rowVer.Count > Lines.Count) _rowVer.RemoveRange(Lines.Count, _rowVer.Count - Lines.Count);
            for (var i = 0; i < _rowVer.Count; i++) _rowVer[i] = 0;
        }
        if (fresh is { Count: > 0 })
            for (var i = 0; i < fresh.Count; i++) _rowVer.Add(-1);
        _renderedScrollback = scrollback;

        // 3) 屏行：位移或内容变化就重做；只碰 Rows 行。
        // 备用屏切换会换掉整套行缓冲：整屏重建一次；普通滚动不再整屏重建，
        // 屏行版本随内容移动（VtScreen.ScrollUp），逐行比较即可命中缓存。
        var shifted = _screen.AlternateScreen != _altSeen || HasSelection;
        _altSeen = _screen.AlternateScreen;
        for (var y = 0; y < _screen.Rows; y++)
        {
            var at = scrollback + y;
            if (at >= Lines.Count) break;
            if (!shifted && _screen.RowVersion(y) == _rowVer[at] && Lines[at].Line.Count > 0) continue;
            // 原地换内容而不是换行对象：滚动时每个屏行每批都变，替换对象会让虚拟化面板
            // 反复走容器绑定与测量；行对象自己会通过 Line 的变更通知重绘。
            UpdateRow(Lines[at], at, y);
            _rowVer[at] = _screen.RowVersion(y);
            rebuilt++;
        }

        var cursorLineNow = CursorLineIndex;
        if (cursorLineNow != _cursorLineSeen)
        {
            DecorateRow(_cursorLineSeen);
            DecorateRow(cursorLineNow);
            _cursorLineSeen = cursorLineNow;
        }

        HasOutput = Lines.Count > 0;
        StatsRowsRebuilt += rebuilt;
        NoteRenderCost(sw.ElapsedTicks, alloc0);
        StatsFrames++;
    }

    /// <summary>
    /// 渲染耗时归档：累计、单次峰值与 &gt;33 ms 的次数。§1.1 的「连续输出最大帧 ≤100 ms」
    /// 需要区分「这一帧被渲染吃掉」与「线程被别的东西（GC / 输入泵）占住」，峰值与帧间隔要能对上。
    /// </summary>
    private void NoteRenderCost(long ticks, long alloc0)
    {
        StatsRenderTicks += ticks;
        StatsAllocRender += GC.GetAllocatedBytesForCurrentThread() - alloc0;
        if (ticks > StatsMaxRenderTicks) StatsMaxRenderTicks = ticks;
        if (ticks * 1000.0 / Stopwatch.Frequency > 33) StatsSlowRenders++;
    }

    /// <summary>按流位置取一行的内容（回滚区或屏上）。</summary>
    private TerminalRow MakeRowForStream(long stream, int listIndex)
    {
        var scrollback = _screen.ScrollbackCount;
        var local = stream - _screen.ScrollbackDropped;
        if (local < 0) return new TerminalRow();
        if (local < scrollback) return MakeDeferredScrollbackRow(stream, listIndex);
        var screenRow = (int)(local - scrollback);
        return screenRow < _screen.Rows
            ? MakeRow(_screen.RenderRow(screenRow), listIndex, CursorColFor(listIndex))
            : new TerminalRow();
    }

    private int RebuildAll()
    {
        var scrollback = _screen.ScrollbackCount;
        var total = scrollback + _screen.Rows;
        var next = new List<TerminalRow>(total);
        _rowVer.Clear();
        for (var i = 0; i < scrollback; i++)
        {
            next.Add(MakeDeferredScrollbackRow(_screen.ScrollbackDropped + i, i));
            _rowVer.Add(0);
        }
        _renderedScrollback = scrollback;
        for (var y = 0; y < _screen.Rows; y++)
        {
            var at = scrollback + y;
            next.Add(MakeRow(_screen.RenderRow(y), at, CursorColFor(at)));
            _rowVer.Add(_screen.RowVersion(y));
        }
        // 一次 Reset 换掉整表：resize reflow 后逐项赋值会发 total 次 Replace 通知。
        Lines.ReplaceAll(next);
        return next.Count;
    }

    /// <summary>屏上第 <paramref name="row"/> 行对应的流位置（裁剪后仍稳定）。</summary>
    private long StreamPosition(int screenRow) =>
        _screen.ScrollbackDropped + _screen.ScrollbackCount + screenRow;

    /// <summary>行集合下标 → 屏上行号（&lt;0 表示在回滚区里，鼠标上报不参与）。</summary>
    public int ScreenRowOf(int listIndex) => listIndex - (Lines.Count - _screen.Rows);

    private TerminalRow MakeRow(List<VtScreen.Seg> segs, int listIndex, int cursorCol)
    {
        var row = new TerminalRow();
        row.SetContent(ToSegments(segs));
        row.IsPromptStart = _promptStarts.Contains(_screen.ScrollbackDropped + listIndex);
        row.Decorate(SpanFor(listIndex), cursorCol, _cursorOn, _focused, ColumnSelect);
        return row;
    }

    /// <summary>把屏行内容写回已有行对象（滚动 / 输出时屏行内容每批都变，对象保持不变）。</summary>
    private void UpdateRow(TerminalRow row, int listIndex, int screenRow)
    {
        row.SetContent(ToSegments(_screen.RenderRow(screenRow)));
        row.IsPromptStart = _promptStarts.Contains(_screen.ScrollbackDropped + listIndex);
        row.Decorate(SpanFor(listIndex), CursorColFor(listIndex), _cursorOn, _focused, ColumnSelect);
    }

    /// <summary>
    /// 回滚行延迟物化：列表里先放占位行，被虚拟化容器真正显示时（读 <c>Line</c> / <c>Text</c>）
    /// 才按绝对流位置取分段。大输出下每帧新增几千行也不会在渲染路径上付出构造成本。
    /// </summary>
    private TerminalRow MakeDeferredScrollbackRow(long stream, int listIndex)
    {
        var row = new TerminalRow();
        row.Defer(() => SegmentsForStream(stream));
        row.IsPromptStart = _promptStarts.Contains(stream);
        row.Decorate(SpanFor(listIndex), -1, _cursorOn, _focused, ColumnSelect);
        return row;
    }

    private List<TerminalSegment> SegmentsForStream(long stream)
    {
        var local = stream - _screen.ScrollbackDropped;
        if (local < 0) return [];
        if (local < _screen.ScrollbackCount) return ToSegments(_screen.RenderScrollbackRow((int)local));
        var screenRow = (int)(local - _screen.ScrollbackCount);
        return screenRow < _screen.Rows ? ToSegments(_screen.RenderRow(screenRow)) : [];
    }

    private List<TerminalSegment> ToSegments(List<VtScreen.Seg> segs)
    {
        var segments = new List<TerminalSegment>(segs.Count == 0 ? 1 : segs.Count);
        if (segs.Count == 0) segments.Add(new TerminalSegment("", null, null, false));
        else
            foreach (var s in segs)
                segments.Add(new TerminalSegment(s.Text, FgOf(s.Fg), BgOf(s.Bg), s.Bold, s.Underline,
                    s.Italic, s.Strike, s.Hidden, s.Overline, s.Link, s.Cols));
        return segments;
    }

    /// <summary>面板尺寸变化 → 字符网格（含 reflow）。</summary>
    public void Resize(int cols, int rows)
    {
        if (cols <= 0 || rows <= 0) return;
        if (cols == _screen.Cols && rows == _screen.Rows) return;
        _screen.Resize(cols, rows);
        if (Running) { if (_ptySession is { } session) session.Resize(cols, rows); else _host.Resize(cols, rows); }
        RenderScreen();
    }

    /// <summary>当前字符网格（取证/状态展示用）。</summary>
    public string GridText => $"{_controlCols?.Invoke() ?? _screen.Cols}x{_controlRows?.Invoke() ?? _screen.Rows}";

    // ── 光标 ──

    /// <summary>面板焦点（失焦时画半透明光标）。</summary>
    public bool Focused
    {
        get => _focused;
        set
        {
            if (_focused == value) return;
            _focused = value;
            _cursorOn = true;
            RefreshDecorations();
        }
    }

    /// <summary>光标所在行的列表下标（-1 = 不可见）。</summary>
    public int CursorLineIndex
    {
        get
        {
            if (!_screen.CursorVisible) return -1;
            var at = (int)(StreamPosition(_screen.CursorY) - _screen.ScrollbackDropped);
            return at >= 0 && at < Lines.Count ? at : -1;
        }
    }

    public int CursorColumn => _screen.CursorX;

    /// <summary>光标闪烁一拍：只重切光标行。</summary>
    public void AdvanceCursorBlink()
    {
        if (!_screen.CursorBlink) return;
        _cursorOn = !_cursorOn;
        DecorateRow(CursorLineIndex);
    }

    /// <summary>让光标重新可见（键入 / 输出后由面板调用）。</summary>
    public void ShowCursor()
    {
        _cursorOn = true;
        DecorateRow(CursorLineIndex);
    }

    private int CursorColFor(int listIndex) => listIndex == CursorLineIndex ? _screen.CursorX : -1;

    private void DecorateRow(int at)
    {
        if (at < 0 || at >= Lines.Count) return;
        Lines[at].Decorate(SpanFor(at), CursorColFor(at), _cursorOn, _focused, ColumnSelect);
    }

    // ── 字符级选择 ──

    public bool HasSelection => _controlHasSelection?.Invoke() ?? (_selAnchor.Row >= 0 && _selCaret.Row >= 0 &&
                                (_selAnchor.Row != _selCaret.Row || _selAnchor.Col != _selCaret.Col));

    public bool ColumnSelect { get; set; }

    /// <summary>开始选区（按下时的行/列）。</summary>
    public void BeginSelection(int row, int col)
    {
        _selAnchor = (row, col);
        _selCaret = (row, col);
        RefreshDecorations();
    }

    /// <summary>拖选到（行/列）。</summary>
    public void ExtendSelection(int row, int col)
    {
        if (_selAnchor.Row < 0) return;
        _selCaret = (row, col);
        RefreshDecorations();
    }

    /// <summary>整行选择（拖过行号 / 旧调用方 / 探针）。</summary>
    public void SelectLines(int a, int b)
    {
        if (Lines.Count == 0) { ClearSelection(); return; }
        var lo = Math.Clamp(Math.Min(a, b), 0, Lines.Count - 1);
        var hi = Math.Clamp(Math.Max(a, b), 0, Lines.Count - 1);
        _selAnchor = (lo, 0);
        _selCaret = (hi, Math.Max(1, Lines[hi].Text.TrimEnd().Length));
        for (var i = 0; i < Lines.Count; i++) Lines[i].IsSelected = i >= lo && i <= hi;
        RefreshDecorations();
    }

    public void SelectAll()
    {
        if (Lines.Count == 0) return;
        var last = Lines.Count - 1;
        SelectLines(0, last);
    }

    public void ClearSelection()
    {
        if (_selAnchor.Row < 0 && _selCaret.Row < 0) return;
        _selAnchor = _selCaret = (-1, -1);
        foreach (var line in Lines) line.IsSelected = false;
        RefreshDecorations();
    }

    /// <summary>选中文本（按行裁剪尾部空白，与终端复制语义一致）。</summary>
    public string SelectedText
    {
        get
        {
            if (_controlSelectedText is { } controlSelected) return controlSelected();
            if (!HasSelection) return "";
            var (top, bottom, c0, c1) = Normalized();
            var list = new List<string>(bottom - top + 1);
            for (var r = top; r <= bottom; r++)
            {
                if (r < 0 || r >= Lines.Count) continue;
                var text = Lines[r].Text;
                int start, end;
                if (ColumnSelect)
                {
                    start = Math.Min(Math.Min(_selAnchor.Col, _selCaret.Col), text.Length);
                    end = Math.Min(Math.Max(_selAnchor.Col, _selCaret.Col), text.Length);
                }
                else
                {
                    start = r == top ? Math.Min(c0, text.Length) : 0;
                    end = r == bottom ? Math.Min(c1, text.Length) : text.Length;
                }
                if (end > start) list.Add(text[start..end].TrimEnd());
                else if (r > top && r < bottom) list.Add("");
            }
            return string.Join("\n", list);
        }
    }

    /// <summary>
    /// 选中内容转 HTML 片段（R2「复制为 HTML」）：逐行逐段保留前景色，空白用 pre 保住。
    /// 无选中返回空串（面板据此回退成纯文本复制）。
    /// </summary>
    public string SelectedHtml()
    {
        if (!HasSelection) return "";
        var (top, bottom, _, c1) = Normalized();
        var sb = new StringBuilder("<pre style=\"font-family:Consolas,'Cascadia Mono',monospace;font-size:12.5px;white-space:pre\">");
        for (var r = top; r <= bottom; r++)
        {
            if (r < 0 || r >= Lines.Count) continue;
            var row = Lines[r];
            var limit = r == bottom ? c1 : int.MaxValue;
            var offset = 0;
            foreach (var seg in row.Line)
            {
                var text = seg.Text;
                if (offset >= limit) break;
                if (limit != int.MaxValue && offset + text.Length > limit)
                    text = text[..Math.Max(0, limit - offset)];
                if (text.Length == 0) { offset += seg.Text.Length; continue; }
                var color = seg.Fg?.Color;
                if (color is { A: 255 } solid)
                    sb.Append("<span style=\"color:#")
                      .Append(solid.R.ToString("X2"))
                      .Append(solid.G.ToString("X2"))
                      .Append(solid.B.ToString("X2"))
                      .Append("\">");
                sb.Append(HtmlClipboard.Escape(text));
                if (color is { A: 255 }) sb.Append("</span>");
                offset += seg.Text.Length;
            }
            if (r < bottom) sb.Append('\n');
        }
        sb.Append("</pre>");
        return sb.ToString();
    }

    private (int Top, int Bottom, int C0, int C1) Normalized()    {
        var a = _selAnchor;
        var b = _selCaret;
        if (a.Row < b.Row || (a.Row == b.Row && a.Col <= b.Col)) return (a.Row, b.Row, a.Col, b.Col);
        return (b.Row, a.Row, b.Col, a.Col);
    }

    private (int Start, int End) SpanFor(int listIndex)
    {
        if (!HasSelection) return (-1, -1);
        var (top, bottom, c0, c1) = Normalized();
        if (listIndex < top || listIndex > bottom) return (-1, -1);
        if (ColumnSelect)
        {
            var lo = Math.Min(_selAnchor.Col, _selCaret.Col);
            var hi = Math.Max(_selAnchor.Col, _selCaret.Col);
            return (lo, hi);
        }
        var start = listIndex == top ? c0 : 0;
        var end = listIndex == bottom ? c1 : int.MaxValue;
        return (start, end);
    }

    /// <summary>选区 / 焦点变化后重切受影响的行（拖动时只碰区间内 + 区间外的旧区间）。</summary>
    public void RefreshDecorations()
    {
        var (top, bottom) = HasSelection ? (Normalized().Top, Normalized().Bottom) : (-1, -1);
        var lo = MinPositive(_decorated.Top, top);
        var hi = Math.Max(_decorated.Bottom, bottom);
        _decorated = (top, bottom);
        if (lo >= 0)
            for (var r = Math.Max(0, lo); r <= Math.Min(Lines.Count - 1, hi); r++) DecorateRow(r);
        else
        {
            var cursor = CursorLineIndex;
            if (cursor >= 0) DecorateRow(cursor);
        }
        var cursorRow = CursorLineIndex;
        if (cursorRow >= 0) DecorateRow(cursorRow);

        static int MinPositive(int a, int b) => a < 0 ? b : b < 0 ? a : Math.Min(a, b);
    }

    // ── 链接 ──

    /// <summary>行内普通文本链接（URL / 路径[:行[:列]]），按行文本缓存。</summary>
    private readonly Dictionary<string, (List<TerminalLinkSpan> Spans, int[] Map)> _linkCache = new();

    /// <summary>某行某列的超链接：OSC 8 显式链接优先，其次普通文本嗅探（URL / 文件路径）。</summary>
    public string LinkAt(int row, int col)
    {
        if (row < 0 || row >= Lines.Count) return "";
        var c = 0;
        foreach (var seg in Lines[row].Line)
        {
            var width = seg.Cols > 0 ? seg.Cols : Math.Max(1, seg.Text.Length);
            if (col >= c && col < c + width)
            {
                if (seg.Link > 0) return _screen.LinkOf(seg.Link);
                break;
            }
            c += width;
        }

        var text = Lines[row].Text;
        if (text.Length == 0) return "";
        var (spans, map) = LinkInfo(text);
        foreach (var span in spans)
        {
            var start = map[Math.Clamp(span.Start, 0, text.Length)];
            var end = map[Math.Clamp(span.Start + span.Length, 0, text.Length)];
            if (col >= start && col < end) return span.Target;
        }
        return "";
    }

    private (List<TerminalLinkSpan> Spans, int[] Map) LinkInfo(string text)
    {
        if (_linkCache.TryGetValue(text, out var cached)) return cached;
        if (_linkCache.Count > 512) _linkCache.Clear();
        var info = (TerminalLinks.Find(text), TerminalLinks.ColumnMap(text));
        _linkCache[text] = info;
        return info;
    }

    // ── 命令导航（OSC 133）──

    [RelayCommand]
    private void JumpToLastPrompt()
    {
        var starts = PromptStarts;
        if (starts.Count > 0) ScrollToLineRequested?.Invoke(starts[^1]);
    }

    [RelayCommand]
    private void JumpToPreviousPrompt()
    {
        var cursorLine = CursorLineIndex >= 0 ? CursorLineIndex : Lines.Count;
        var starts = PromptStarts;
        var target = -1;
        foreach (var v in starts) if (v < cursorLine - 1 && v > target) target = v;
        if (target >= 0) ScrollToLineRequested?.Invoke(target);
    }

    [RelayCommand]
    private void JumpToNextPrompt()
    {
        var cursorLine = CursorLineIndex >= 0 ? CursorLineIndex : 0;
        var starts = PromptStarts;
        var target = -1;
        foreach (var v in starts)
            if (v > cursorLine && (target < 0 || v < target)) target = v;
        if (target >= 0) ScrollToLineRequested?.Invoke(target);
    }

    // ── 输出入口（探针/测试与 ConPTY 共用）──

    /// <summary>已重建的行对象总数（流畅度探针读数）。</summary>
    public long StatsRowsRebuilt { get; private set; }

    /// <summary>行集合重建累计耗时（tick）。</summary>
    public long StatsRenderTicks { get; private set; }

    /// <summary>单次行集合重建的最长耗时（tick）；与帧间隔峰值对照，判断尖峰是否来自渲染。</summary>
    public long StatsMaxRenderTicks { get; private set; }

    /// <summary>单次行集合重建超过 33 ms 的次数。</summary>
    public int StatsSlowRenders { get; private set; }

    /// <summary>UI 线程在解析（Feed）上的累计分配字节（诊断：定位持续输出的 GC 压力来源）。</summary>
    public long StatsAllocFeed { get; private set; }

    /// <summary>UI 线程在行集合重建上的累计分配字节。</summary>
    public long StatsAllocRender { get; private set; }

    /// <summary>重置单次峰值 / 慢帧计数（探针按窗口取样）。</summary>
    public void ResetRenderPeak() => (StatsMaxRenderTicks, StatsSlowRenders) = (0, 0);

    /// <summary>渲染批次数（每次 Feed + 渲染算一批）。</summary>
    public long StatsFrames { get; private set; }

    /// <summary>搜索扫描次数（只在搜索文本变化时增加；输出路径应为 0）。</summary>
    public long StatsSearchScans { get; private set; }

    /// <summary>累计解析字符数。</summary>
    public long StatsBytesIn { get; private set; }

    /// <summary>最近一次 <see cref="FlushOutput"/> 中 Feed 的耗时（tick）。</summary>
    public long LastFeedTicks { get; private set; }

    /// <summary>
    /// 最近一次收到输出的时刻（<see cref="Environment.TickCount64"/>）。控件模式下没有
    /// <see cref="FlushOutput"/>，探针与「输出是否安静」的判断要用这个统一时钟。
    /// </summary>
    public long LastOutputTicks { get; private set; }

    /// <summary>积压未解析的输出（字符数）。</summary>
    public int PendingChars
    {
        get { lock (_pendingGate) return _pending.Length; }
    }

    private const int HiddenRenderIntervalMs = 250;

    private bool _visible = true;
    private bool _hiddenDirty;
    private long _hiddenRenderTicks;
    private IUiTimer? _hiddenTimer;
    // 同步输出（DECSET 2026）期间攒着的画面，等 ?2026l 或兜底计时器到达再落行集合。
    private bool _syncPending;
    private IUiTimer? _syncTimer;

    /// <summary>
    /// 页签是否可见。不可见时 VT 照常解析，但行集合按 4 Hz 同步（R7 后台页签节流）；
    /// 切回前台立刻补齐并恢复逐帧刷新。由窗口在挂/换页签时设置。
    /// </summary>
    public bool Visible
    {
        get => _visible;
        set
        {
            if (_visible == value) return;
            _visible = value;
            if (!_visible) return;
            _hiddenTimer?.Stop();
            if (!_hiddenDirty) return;
            _hiddenDirty = false;
            _hiddenRenderTicks = Environment.TickCount64;
            RenderScreen();
            ShowCursor();
        }
    }

    /// <summary>后台期间是否有尚未同步到行集合的输出（诊断用）。</summary>
    public bool HiddenRenderPending => _hiddenDirty;

    /// <summary>最近 <paramref name="maxLines"/> 行的纯文本（R6 文本恢复的存档口径）。</summary>
    public IReadOnlyList<string> SnapshotText(int maxLines = TerminalRestoreStore.MaxLines)
    {
        if (_controlSnapshot is { } control)
        {
            // 控件模式的文字真源在控件缓冲：VtScreen 只拿到本地回显，不能作为恢复存档。
            var snap = control(true, Math.Max(0, maxLines), 1 << 24);
            if (snap.Text.Length == 0) return [];
            return snap.Text.Replace("\r\n", "\n").Split('\n');
        }
        var count = Math.Min(Lines.Count, Math.Max(0, maxLines));
        if (count == 0) return [];
        var result = new List<string>(count);
        for (var i = Lines.Count - count; i < Lines.Count; i++) result.Add(Lines[i].Text.TrimEnd());
        return result;
    }

    /// <summary>
    /// 把上次会话的文本铺到滚动区（只恢复文本；PTY / 进程不恢复）。内容在新 shell 输出之上，
    /// 并以一行标注分隔，避免被误读成当前会话的输出。
    /// </summary>
    public void RestoreOutput(IReadOnlyList<string> lines)
    {
        if (lines.Count == 0) return;
        var sb = new StringBuilder(lines.Count * 60 + 96);
        sb.Append("\u001b[2m── Previous session output (text restore, ").Append(lines.Count).Append(" lines) ──\u001b[0m\r\n");
        foreach (var line in lines)
        {
            sb.Append(line);
            sb.Append("\r\n");
        }
        QueueOutput(sb.ToString());
    }

    /// <summary>
    /// 控件模式：控件的输出旁路（<c>OutputReceived</c>）喂给 OSC 133 文本源。
    /// 命令块显示用控件的 marks，这里只供 <c>ForegroundCommand</c> / quick fix / terminal_history / agent 上下文（§11-3）。
    /// </summary>
    public void FeedControlOutput(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        LastOutputTicks = Environment.TickCount64;
        StatsBytesIn += text.Length;
        if (_history is null) return;
        try { _history.Push(text); }
        catch (Exception) { /* 文本源解析失败不拦控件渲染 */ }
    }

    /// <summary>控件模式：bell / 通知。</summary>
    public void NotifyBell() => BellReceived?.Invoke();

    /// <summary>收到一段 ConPTY 输出：先进积压缓冲，下一次 <see cref="FlushOutput"/> 统一解析 + 渲染。</summary>
    public void QueueOutput(string raw)
    {
        if (raw.Length == 0) return;
        lock (_pendingGate) _pending.Append(raw);
        if (Interlocked.Exchange(ref _flushScheduled, 1) != 0) return;
        // 首块立刻投一拍：交互键入的回显不必等整帧；同帧后续块合并进这一次。
        _post(() =>
        {
            Volatile.Write(ref _flushScheduled, 0);
            FlushOutput();
        });
    }

    /// <summary>把积压输出解析进屏幕并刷新行集合（UI 线程；空闲时是空操作）。</summary>
    public void FlushOutput()
    {
        string batch;
        lock (_pendingGate)
        {
            if (_pending.Length == 0) return;
            batch = _pending.ToString();
            _pending.Clear();
        }
        var sw = Stopwatch.StartNew();
        var allocFeed0 = GC.GetAllocatedBytesForCurrentThread();
        var feed = _history?.Push(batch) ?? batch;
        if (feed.Length > 0) _screen.Feed(feed);
        LastFeedTicks = sw.ElapsedTicks;
        LastOutputTicks = Environment.TickCount64;
        StatsBytesIn += batch.Length;
        StatsAllocFeed += GC.GetAllocatedBytesForCurrentThread() - allocFeed0;
        // 新命令结束：复位「关掉失败条」，并刷新 Quick Fix 的可见性与摘要。
        if (_history is not null && _history.RecordVersion != _recordVersion)
        {
            _recordVersion = _history.RecordVersion;
            _quickFixDismissed = false;
            OnPropertyChanged(nameof(HasFailedCommand));
            OnPropertyChanged(nameof(FailedCommandSummary));
        }
        if (!_visible)
        {
            ThrottledRender();
            return;
        }
        // 同步输出（DECSET 2026）：grok 这类 TUI 在一帧的 ?2026h…?2026l 之间要求宿主别落半帧。
        // 期间只累积解析结果，等 ?2026l 到达的那一批再落行集合；120ms 兜底防程序异常停在 h。
        if (_screen.SynchronizedOutput)
        {
            _syncPending = true;
            EnsureSyncTimer();
            return;
        }
        if (_syncPending)
        {
            _syncPending = false;
            _syncTimer?.Stop();
        }
        RenderScreen(); ShowCursor();
    }

    /// <summary>
    /// 同步输出的兜底：程序开了 <c>?2026h</c> 却没等到 <c>?2026l</c>（异常退出 / 卡住）时，
    /// 最多 120ms 也要把已解析的画面落盘，避免页签停在旧帧。
    /// </summary>
    private void EnsureSyncTimer()
    {
        if (_syncTimer is null)
        {
            _syncTimer = _scheduler.Create(TimeSpan.FromMilliseconds(120), () =>
            {
                _syncTimer!.Stop();
                if (!_syncPending) return;
                _syncPending = false;
                RenderScreen();
                ShowCursor();
            });
        }
        if (!_syncTimer.IsEnabled) _syncTimer.Start();
    }

    /// <summary>
    /// 后台页签节流（R7）：VT 仍然完整解析（进度 / 标题 / 提示符不丢），行集合最多 4 Hz 同步一次。
    /// 切回前台时 <see cref="Visible"/> 立刻补齐，不会看到缺口。
    /// </summary>
    private void ThrottledRender()
    {
        _hiddenDirty = true;
        var now = Environment.TickCount64;
        if (now - _hiddenRenderTicks >= HiddenRenderIntervalMs)
        {
            _hiddenRenderTicks = now;
            _hiddenDirty = false;
            RenderScreen();
            return;
        }
        if (_hiddenTimer is null)
        {
            _hiddenTimer = _scheduler.Create(TimeSpan.FromMilliseconds(HiddenRenderIntervalMs), () =>
            {
                _hiddenTimer!.Stop();
                if (_visible || !_hiddenDirty) return;
                _hiddenDirty = false;
                _hiddenRenderTicks = Environment.TickCount64;
                RenderScreen();
            });
        }
        if (!_hiddenTimer.IsEnabled) _hiddenTimer.Start();
    }

    private void ResetRenderCaches()
    {
        _altSeen = _screen.AlternateScreen;
        _scrollEpochSeen = _screen.ScrollbackEpoch;
        _droppedSeen = _screen.ScrollbackDropped;
        _cursorLineSeen = -1;
        _rowVer.Clear();
        _selAnchor = _selCaret = (-1, -1);
        _decorated = (-1, -1);
    }

    // ── 终端内搜索（Ctrl+Shift+F）──

    [ObservableProperty]
    private string _searchText = "";

    /// <summary>区分大小写（默认关，与 VS Code 一致）。</summary>
    [ObservableProperty]
    private bool _searchCaseSensitive;

    /// <summary>整词匹配（字母/数字/下划线边界）。</summary>
    [ObservableProperty]
    private bool _searchWholeWord;

    /// <summary>正则匹配；无效表达式在 <see cref="SearchSummary"/> 里报错且不命中。</summary>
    [ObservableProperty]
    private bool _searchRegex;

    [ObservableProperty]
    private int _matchCount;

    [ObservableProperty]
    private int _matchCursor; // 当前命中序号（1 基，0=未定位）

    /// <summary>搜索摘要：命中格数 / 行数，或正则错误。</summary>
    [ObservableProperty]
    private string _searchSummary = "";

    partial void OnSearchTextChanged(string value) => RefreshSearchNow();

    /// <summary>所有行共享的空命中表（只读；<see cref="TerminalRow.SetHits"/> 只保存引用）。</summary>
    private static readonly List<(int Start, int End)> NoneHits = [];

    partial void OnSearchCaseSensitiveChanged(bool value) => RefreshSearchNow();

    partial void OnSearchWholeWordChanged(bool value) => RefreshSearchNow();

    partial void OnSearchRegexChanged(bool value) => RefreshSearchNow();

    /// <summary>
    /// 搜索只在这里算（搜索框输入 / 显式调用），不在渲染路径上：输出刷屏时不会重复扫描回滚区。
    /// 命中按单元格标出（R3），整行 <see cref="TerminalRow.IsMatch"/> 只用于「跳到命中行」。
    /// </summary>
    public void RefreshSearchNow()
    {
        StatsSearchScans++;
        var query = SearchText ?? "";
        if (_controlSearch is { } controlSearch)
        {
            // 控件模式：命中由控件缓冲算，MatchCount 记命中格数，MatchCursor 记当前序号（1 基）。
            MatchCount = query.Length == 0 ? 0 : controlSearch(query, SearchCaseSensitive);
            MatchCursor = MatchCount == 0 ? 0 : Math.Clamp(Math.Max(MatchCursor, 1), 1, MatchCount);
            SearchSummary = query.Length == 0 ? "" : $"{MatchCount} matches (control buffer)";
            return;
        }
        var hits = 0;
        var rows = 0;
        var regex = TerminalSearch.BuildRegex(query, SearchRegex, SearchWholeWord, SearchCaseSensitive, out var regexError);
        // 空查询 / 正则错误时所有行共用同一份空命中：不再每行新分配一个空 List。
        var shared = NoneHits;
        foreach (var line in Lines)
        {
            var spans = query.Length > 0 && regexError is null
                ? TerminalSearch.FindSpans(line.Text, query, regex, SearchWholeWord, SearchCaseSensitive)
                : shared;
            hits += spans.Count;
            line.SetHits(spans);
            var hit = spans.Count > 0;
            line.IsMatch = hit;
            if (hit) rows++;
        }
        MatchCount = rows;
        MatchCursor = rows == 0 ? 0 : Math.Min(Math.Max(MatchCursor, 1), rows);
        SearchSummary = regexError ?? (query.Length == 0 ? "" : $"{hits} matches / {rows} rows");
    }

    /// <summary>跳到下/上一个命中行；返回行号，-1 表示无命中。</summary>
    public int FindNext(int direction = 1)
    {
        if (_controlSearchStep is { } step)
        {
            // 控件自己滚动到命中；返回值换算成 0 基序号，与旧路径的「命中行下标」同义。
            MatchCursor = step(direction);
            return MatchCursor <= 0 ? -1 : MatchCursor - 1;
        }
        if (MatchCount == 0) return -1;
        var matches = new List<int>();
        for (var i = 0; i < Lines.Count; i++) if (Lines[i].IsMatch) matches.Add(i);
        if (matches.Count == 0) return -1;
        var cursor = Math.Clamp(MatchCursor, 1, matches.Count);
        var next = direction >= 0
            ? (cursor % matches.Count)
            : ((cursor - 2 + matches.Count) % matches.Count);
        MatchCursor = next + 1;
        SelectLines(matches[next], matches[next]);
        return matches[next];
    }

    // ── 主题画刷 ──

    private UiBrush? FgOf(int v) => TerminalBrushes.FgOf(_screen, v);

    private UiBrush? BgOf(int v) => TerminalBrushes.BgOf(_screen, v);
}
