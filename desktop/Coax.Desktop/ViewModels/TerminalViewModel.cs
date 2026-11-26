using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Coax.Desktop.Services;

namespace Coax.Desktop.ViewModels;

/// <summary>终端一行内的着色片段。</summary>
public sealed record TerminalSegment(string Text, IBrush? Fg, IBrush? Bg, bool Bold, bool Underline = false)
{
    public FontWeight Weight => Bold ? FontWeight.Bold : FontWeight.Normal;
}

/// <summary>终端输出的一行。</summary>
public sealed class TerminalLine : ObservableCollection<TerminalSegment>
{
    public TerminalLine(IEnumerable<TerminalSegment> segments) : base(segments) { }

    /// <summary>整行纯文本（复制 / 搜索用）。</summary>
    public string Text => string.Concat(this.Select(s => s.Text));
}

/// <summary>
/// 屏幕上的一行（含行级状态）：<see cref="Line"/> 承载着色片段，选中/搜索命中由行级布尔驱动样式，
/// 避免把 UI 状态塞进不可通知的片段集合。
/// </summary>
public sealed partial class TerminalRow : ObservableObject
{
    public TerminalRow(TerminalLine line) => Line = line;

    public TerminalLine Line { get; }

    public string Text => Line.Text;

    /// <summary>落在当前拖选范围内（行级选择，WT 的「拖过即选整行」简化形态）。</summary>
    [ObservableProperty]
    private bool _isSelected;

    /// <summary>命中终端内搜索。</summary>
    [ObservableProperty]
    private bool _isMatch;
}

/// <summary>终端文本快照（<c>terminal_snapshot</c>）：字符网格尺寸 + 文本 + 是否被字符上限截断。</summary>
public sealed record TerminalTextSnapshot(string Text, bool Truncated, int Cols, int Rows);

/// <summary>
/// 内嵌终端面板（对标 Windows Terminal / ZCode 底部 Terminal）：
/// ConPTY 宿主（<see cref="TerminalHost"/>）+ VT 屏幕缓冲（<see cref="VtScreen"/>）网格渲染，
/// 光标定位/清屏/滚动区/alternate screen/256 色与 truecolor 都可达。
/// </summary>
public partial class TerminalViewModel : ObservableObject
{
    private readonly TerminalHost _host = new();
    private readonly VtScreen _screen = new(120, 30);
    private readonly Action<Action> _post;
    private readonly string _cwd;
    private readonly Osc133Parser? _history;

    /// <summary>已经并入 <see cref="Lines"/> 的历史行数（回滚区的粘性索引）。</summary>
    private int _renderedScrollback;

    public TerminalViewModel(string cwd, Action<Action> post, bool shellIntegration = false)
    {
        _cwd = cwd;
        _post = post;
        if (shellIntegration) _history = new Osc133Parser();
        // 条目名的三路输入（OSC 0/2 标题 / OSC 133 命令行 / OSC 7 的 cwd）任一变化都要重算标题，
        // 订阅放在这里：Feed 与 Push 都在 UI 线程同步回调，转发不会跨线程。
        _screen.TitleChanged += _ => TitleInputChanged?.Invoke();
        _screen.WorkingDirectoryChanged += _ => TitleInputChanged?.Invoke();
        if (_history is not null) _history.CommandChanged += _ => TitleInputChanged?.Invoke();
        Lines.CollectionChanged += (_, __) => HasOutput = Lines.Count > 0;
        _host.DataReceived += raw => _post(() =>
        {
            var feed = _history?.Push(raw) ?? raw;
            if (feed.Length > 0) _screen.Feed(feed);
            RenderScreen();
        });
        _host.Exited += code => _post(() =>
        {
            Running = false;
            StatusText = $"进程已退出（代码 {code}）";
        });
    }

    public string Cwd => _cwd;

    /// <summary>
    /// 终端条目名的第一路输入：OSC 0/2 设置的窗口标题（程序/ shell 自报「在干什么」）。
    /// 空串表示没有设置过。<see cref="TerminalTitleFormatter"/> 会把通用默认标题也当作没有。
    /// </summary>
    public string ScreenTitle => _screen.Title;

    /// <summary>第二路输入：当前前台命令行（OSC 133 的 E/D 携带）；未注入 shell 集成时为空串。</summary>
    public string ForegroundCommand => _history?.ForegroundCommand ?? "";

    /// <summary>
    /// 第三路输入：当前工作目录 —— OSC 7 / ConEmu 9;9 上报的值优先，其次创建终端时的 cwd。
    /// </summary>
    public string WorkingDirectory => _screen.WorkingDirectory is { Length: > 0 } live ? live : _cwd;

    /// <summary>
    /// 标题、命令行或 cwd 变了：条目名需要按 <see cref="TerminalTitleFormatter.Format"/> 重算。
    /// 订阅方（页签行）自己决定重算节流。
    /// </summary>
    public event Action? TitleInputChanged;

    /// <summary>P4：该页签是否注入了 OSC 133 shell 集成（单独一期、默认关闭）。</summary>
    public bool ShellIntegrationEnabled => _history is not null;

    /// <summary>结构化命令历史（OSC 133）；未启用集成时为空。</summary>
    public IReadOnlyList<TerminalCommandRecord> History(int maxCommands) =>
        _history?.Snapshot(maxCommands) ?? [];

    /// <summary>提示符已完整渲染（测试/诊断用，避免在 prompt 未就绪时抢发下一条命令）。</summary>
    public bool PromptReady => _history?.PromptReady ?? false;

    public ObservableCollection<TerminalRow> Lines { get; } = [];

    /// <summary>空态开关（同文件树「未启动」句式；Clear 后回到空态）。</summary>
    [ObservableProperty]
    private bool _hasOutput;

    [ObservableProperty]
    private string _input = "";

    [ObservableProperty]
    private bool _running;

    [ObservableProperty]
    private string _statusText = "未启动";

    public string ShellText => ShellNameText + (Running ? " ●" : "");

    /// <summary>取证/诊断：宿主存活、子进程 pid 与最近一次写入失败原因。</summary>
    public string HostDiagnostics =>
        $"alive={_host.IsRunning} pid={_host.ChildPid} writeErr='{_host.LastWriteError}'";

    private string ShellNameText => char.ToUpperInvariant(_host.ShellName[0]) + _host.ShellName[1..];

    /// <summary>挂载时按需启动（幂等）。<paramref name="shellOverride"/> 仅诊断/实测用（如 Windows PowerShell 5.1）。</summary>
    public void EnsureStarted(string? shellOverride = null)
    {
        if (Running) return;
        try
        {
            _host.Start(_cwd, shellOverride, _history is null ? null : ShellIntegration.Script);
            Running = true;
            StatusText = "已连接（ConPTY）";
            OnPropertyChanged(nameof(ShellText));
        }
        catch (Exception ex)
        {
            StatusText = "启动失败: " + ex.Message;
        }
    }

    [RelayCommand]
    private void Send()
    {
        var text = Input;
        if (text.Length == 0) return;
        Input = "";
        _ = _host.SendAsync(text + "\r");
    }

    /// <summary>发送控制字符（如 \x03 = Ctrl+C 中断当前命令）。</summary>
    public void SendControl(string control) => _ = _host.SendAsync(control);

    /// <summary>
    /// WT 式直通输入：按键/文本按原样写进 ConPTY，由 shell 自己处理 Tab 补全、
    /// ↑↓ 历史、行编辑与 Ctrl+C；面板只负责回显网格。
    /// </summary>
    public void SendRaw(string text)
    {
        if (!Running || string.IsNullOrEmpty(text)) return;
        _ = _host.SendAsync(text);
    }

    [RelayCommand]
    private void Clear()
    {
        _screen.Reset();
        _renderedScrollback = 0;
        Lines.Clear();
    }

    /// <summary>全文（历史 + 当前屏），复制/取证用。</summary>
    public string PlainText => string.Join("\n", Lines.Select(line => line.Text).ToArray());

    /// <summary>
    /// 只读文本快照（<c>terminal_snapshot</c> 的数据源，设计文档 §8.1）：
    /// <paramref name="includeScrollback"/> 为真取「历史 + 当前屏」，否则只取当前视口行；
    /// 末尾截取最近 <paramref name="maxLines"/> 行，再按 <paramref name="maxChars"/> 从尾部截断
    /// （保留结尾：用户与 agent 关心的都是最后发生了什么）。
    /// </summary>
    public TerminalTextSnapshot SnapshotText(bool includeScrollback, int maxLines, int maxChars)
    {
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
        _host.Stop();
        _screen.Reset();
        _history?.Clear();
        _renderedScrollback = 0;
        Lines.Clear();
        Running = false;
        EnsureStarted();
    }

    public void Shutdown()
    {
        _host.Dispose();
        Running = false;
    }

    /// <summary>
    /// 回滚历史 → 行集合的增量同步：历史行只追加（粘性索引），尾部一屏原地替换。
    /// 之前每块输出都 Clear + 重加 30 行，既丢历史也让滚动位置每帧归零。
    /// </summary>
    private void RenderScreen()
    {
        while (_renderedScrollback < _screen.ScrollbackCount)
            Lines.Add(new TerminalRow(ToLine(_screen.RenderScrollbackRow(_renderedScrollback++))));

        var rows = _screen.Render();
        for (var i = 0; i < rows.Count; i++)
        {
            var row = new TerminalRow(ToLine(rows[i]));
            var at = _renderedScrollback + i;
            if (at < Lines.Count) Lines[at] = row;
            else Lines.Add(row);
        }
        HasOutput = Lines.Count > 0;
        if (SearchText.Length > 0) RefreshSearch();
    }

    /// <summary>
    /// 面板尺寸变化 → 字符网格。先改屏幕缓冲（保留内容），再下发 ResizePseudoConsole，
    /// 否则 shell 仍按 120x30 折行，窗口拉宽后右侧留白、TUI 布局不动。
    /// </summary>
    public void Resize(int cols, int rows)
    {
        if (cols <= 0 || rows <= 0) return;
        if (cols == _screen.Cols && rows == _screen.Rows) return;
        _screen.Resize(cols, rows);
        if (Running) _host.Resize(cols, rows);
        RenderScreen();
    }

    /// <summary>当前字符网格（取证/状态展示用）：面板尺寸变化后应随之变化。</summary>
    public string GridText => $"{_screen.Cols}x{_screen.Rows}";

    // ── 行级选择（拖选 → Ctrl+C / 右键复制）──

    public bool HasSelection => _selStart >= 0 && _selEnd >= 0;

    private int _selStart = -1;
    private int _selEnd = -1;

    /// <summary>选中 [a, b] 行（闭区间）；越界自动夹取，-1 清空。</summary>
    public void SelectLines(int a, int b)
    {
        var count = Lines.Count;
        if (count == 0 || a < 0 || b < 0) { ClearSelection(); return; }
        var lo = Math.Clamp(Math.Min(a, b), 0, count - 1);
        var hi = Math.Clamp(Math.Max(a, b), 0, count - 1);
        for (var i = 0; i < count; i++) Lines[i].IsSelected = i >= lo && i <= hi;
        _selStart = lo;
        _selEnd = hi;
    }

    public void ClearSelection()
    {
        if (_selStart < 0 && _selEnd < 0) return;
        foreach (var line in Lines) line.IsSelected = false;
        _selStart = _selEnd = -1;
    }

    /// <summary>选中行文本（逐行去掉尾部补空格，与终端复制语义一致）。</summary>
    public string SelectedText
    {
        get
        {
            if (!HasSelection) return "";
            return string.Join("\n", Lines.Skip(_selStart).Take(_selEnd - _selStart + 1)
                .Select(l => l.Text.TrimEnd()));
        }
    }

    // ── 终端内搜索（Ctrl+Shift+F）──

    [ObservableProperty]
    private string _searchText = "";

    [ObservableProperty]
    private int _matchCount;

    [ObservableProperty]
    private int _matchCursor; // 当前命中序号（1 基，0=未定位）

    partial void OnSearchTextChanged(string value) => RefreshSearch();

    private void RefreshSearch()
    {
        var query = SearchText ?? "";
        var hits = 0;
        foreach (var line in Lines)
        {
            var hit = query.Length > 0 && line.Text.Contains(query, StringComparison.OrdinalIgnoreCase);
            line.IsMatch = hit;
            if (hit) hits++;
        }
        MatchCount = hits;
        MatchCursor = hits == 0 ? 0 : Math.Min(Math.Max(MatchCursor, 1), hits);
    }

    /// <summary>跳到下/上一个命中行并选中该行（面板负责把它滚进视口）。返回行号，-1 表示无命中。</summary>
    public int FindNext(int direction = 1)
    {
        if (MatchCount == 0) return -1;
        var matches = new List<int>();
        for (var i = 0; i < Lines.Count; i++) if (Lines[i].IsMatch) matches.Add(i);
        var cursor = Math.Clamp(MatchCursor, 1, matches.Count);
        var next = direction >= 0
            ? (cursor % matches.Count)
            : ((cursor - 2 + matches.Count) % matches.Count);
        MatchCursor = next + 1;
        SelectLines(matches[next], matches[next]);
        return matches[next];
    }

    private static TerminalLine ToLine(IReadOnlyList<VtScreen.Seg> segs) =>
        new(segs.Count == 0
            ? [new TerminalSegment("", null, null, false)]
            : segs.Select(s => new TerminalSegment(s.Text, FgOf(s.Fg), BgOf(s.Bg), s.Bold, s.Underline)));

    private static readonly Dictionary<int, IBrush> BrushCache = new();

    private static IBrush? FgOf(int v)
    {
        if (v == VtScreen.Default) return DefaultFg;
        return BrushOf(v);
    }

    private static IBrush? BgOf(int v)
    {
        if (v == VtScreen.Default) return null; // 保持 terminalBody 底色
        return BrushOf(v);
    }

    private static IBrush BrushOf(int v)
    {
        if (BrushCache.TryGetValue(v, out var cached)) return cached;
        IBrush b;
        if (VtScreen.IsRgb(v, out var r, out var g, out var bb))
            b = new SolidColorBrush(Color.FromRgb(r, g, bb));
        else
        {
            var (pr, pg, pb) = VtScreen.Palette(v);
            b = new SolidColorBrush(Color.FromRgb(pr, pg, pb));
        }
        BrushCache[v] = b;
        return b;
    }

    /// <summary>
    /// 默认前景（SGR 未着色或 0 复位）。终端只出现在右栏，所以字色跟
    /// <c>theme.workersUiTheme</c> 的前景走，而不是启动时那份 Application 级调色板 ——
    /// 早先在这里缓存死色值，浅色右栏一挂上就成了浅底浅字。
    /// 用一个可变的共享画刷：主题切换后所有既有行跟着变，不必重建 transcript。
    /// </summary>
    private static readonly SolidColorBrush DefaultFg =
        new(Color.Parse("#d4d4d4"));

    /// <summary>主题切换时由 <c>MainWindowViewModel.ApplyThemeByName</c> 调用。</summary>
    public static void SetDefaultForeground(Color color) => DefaultFg.Color = color;
}
