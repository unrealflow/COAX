using System.Text;

namespace Coax.Desktop.Services;

/// <summary>
/// VT 屏幕缓冲（批次 T1）：网格单元 + 常用 CSI（光标移动/清屏/清行/滚动区）、SGR（16/256 色/truecolor、
/// 粗体/下划线/反显）、alternate screen（?1049/?47/?1047）、DECAWM 自动换行、DECSTBM 滚动区。
/// ConPTY 输出流喂 <see cref="Feed"/>，整机状态用 <see cref="Render"/> 出行级分段给 Avalonia 渲染。
/// </summary>
public sealed class VtScreen
{
    public readonly struct Cell
    {
        public Cell(char ch, int fg, int bg, byte attr) { Ch = ch; Fg = fg; Bg = bg; Attr = attr; }
        public readonly char Ch;
        public readonly int Fg;
        public readonly int Bg;
        public readonly byte Attr;
        public static readonly Cell Blank = new(' ', -1, -1, 0);
    }

    private const int A_BOLD = 1;
    private const int A_UNDER = 2;
    private const int A_REVERSE = 4;

    public int Cols { get; private set; }
    public int Rows { get; private set; }

    private Cell[,] _main;
    private Cell[,] _alt;
    private Cell[,] _buf;
    private bool _altOn;
    private int _x, _y;
    private int _savedX = -1, _savedY = -1, _savedAltX = -1, _savedAltY = -1;
    private int _top, _bottom;
    private bool _wrap = true;

    /// <summary>被数据块截断的 OSC 序列尾部（ESC ] 起），下一块拼接后再解析。</summary>
    private readonly StringBuilder _oscPending = new();
    private const int MaxOscPending = 8192;

    // 回滚历史（WT 的 scrollback）：主屏整屏上滚时把顶行存入，最多 MaxScrollback 行。
    private readonly List<Cell[]> _scrollback = [];
    private const int MaxScrollback = 5000;

    /// <summary>已滚出主屏顶部的历史行数（alternate screen 的滚动不计入）。</summary>
    public int ScrollbackCount => _scrollback.Count;

    /// <summary>
    /// 窗口标题：最近一次被 <c>ESC ] 0 ; …</c> / <c>ESC ] 2 ; …</c> 设置的非空值。
    /// shell 与常驻程序（vim / ssh / 构建脚本）都靠它上报「现在在跑什么」，终端条目的命名
    /// 优先级里排第一。<c>ESC ] 1 ; …</c>（图标名）与其余 OSC 一律不进这里。
    /// </summary>
    public string Title { get; private set; } = "";

    /// <summary>标题变更（UI 线程上由 <see cref="Feed"/> 同步触发）。</summary>
    public event Action<string>? TitleChanged;

    /// <summary>
    /// 工作目录：<c>OSC 7</c>（<c>file://host/path</c>）或 ConEmu 的 <c>OSC 9;9;path</c> 上报；
    /// 宿主也可以在启动后直接赋值（ConPTY 的 cwd 是创建时给的）。空串表示未知。
    /// </summary>
    public string WorkingDirectory { get; set; } = "";

    /// <summary>工作目录变更（由 OSC 7 / OSC 9;9 触发；宿主赋值不会触发，谁改谁通知）。</summary>
    public event Action<string>? WorkingDirectoryChanged;

    private int _fg = -1;
    private int _bg = -1;
    private byte _attr;

    public VtScreen(int cols, int rows)
    {
        Cols = cols;
        Rows = rows;
        _main = NewBuf();
        _alt = NewBuf();
        _buf = _main;
        _top = 0;
        _bottom = rows - 1;
    }

    private Cell[,] NewBuf()
    {
        var b = new Cell[Rows, Cols];
        for (var y = 0; y < Rows; y++)
            for (var x = 0; x < Cols; x++)
                b[y, x] = Cell.Blank;
        return b;
    }

    /// <summary>
    /// 改网格尺寸（窗口/面板缩放回流）：保留左上角内容，光标夹到新范围，滚动区复位。
    /// 回滚历史行按其自身宽度保存，这里一并重新补齐到新宽度，保证 <see cref="RenderScrollbackRow"/> 的列数一致。
    /// </summary>
    public void Resize(int cols, int rows)
    {
        if (cols <= 0 || rows <= 0 || (cols == Cols && rows == Rows)) return;

        _main = Resized(_main, cols, rows);
        _alt = Resized(_alt, cols, rows);
        _buf = _altOn ? _alt : _main;

        for (var i = 0; i < _scrollback.Count; i++)
        {
            var old = _scrollback[i];
            var row = NewRow(cols);
            for (var x = 0; x < Math.Min(cols, old.Length); x++) row[x] = old[x];
            _scrollback[i] = row;
        }

        Cols = cols;
        Rows = rows;
        _x = Math.Clamp(_x, 0, cols - 1);
        _y = Math.Clamp(_y, 0, rows - 1);
        _top = 0;
        _bottom = rows - 1;
    }

    private static Cell[] NewRow(int cols)
    {
        var row = new Cell[cols];
        for (var x = 0; x < cols; x++) row[x] = Cell.Blank;
        return row;
    }

    private Cell[,] Resized(Cell[,] src, int cols, int rows)
    {
        var dst = new Cell[rows, cols];
        for (var y = 0; y < rows; y++)
            for (var x = 0; x < cols; x++)
                dst[y, x] = Cell.Blank;
        var oldRows = src.GetLength(0);
        var oldCols = src.GetLength(1);
        for (var y = 0; y < Math.Min(rows, oldRows); y++)
            for (var x = 0; x < Math.Min(cols, oldCols); x++)
                dst[y, x] = src[y, x];
        return dst;
    }

    public void Reset()
    {
        _main = NewBuf();
        _alt = NewBuf();
        _buf = _main;
        _altOn = false;
        _scrollback.Clear();
        // 只丢未拼完的 OSC；Title / WorkingDirectory 是 shell 状态，清屏不该把条目改名。
        _oscPending.Clear();
        _x = _y = 0;
        _savedX = _savedY = _savedAltX = _savedAltY = -1;
        _top = 0;
        _bottom = Rows - 1;
        _fg = -1;
        _bg = -1;
        _attr = 0;
        _wrap = true;
    }

    // ================= 解析 =================

    /// <summary>喂一段 ConPTY 原始输出（UTF-8 解码后）。</summary>
    public void Feed(string data)
    {
        if (_oscPending.Length > 0)
        {
            // 上一块末尾的半个 OSC 与本块拼起来再解析，否则标题会随分块边界随机丢失。
            data = _oscPending.ToString() + data;
            _oscPending.Clear();
        }
        var i = 0;
        var n = data.Length;
        while (i < n)
        {
            var ch = data[i];
            if (ch == '\x1b' && i + 1 < n)
            {
                var next = data[i + 1];
                if (next == '[') { i = ParseCsi(data, i + 2); continue; }
                if (next == ']') { i = ParseOsc(data, i); continue; }
                if (next == '(' || next == ')' || next == '*') { i += 3; continue; } // 字符集选择 + 1 字节
                if (next == '7') { SaveCursor(); i += 2; continue; }
                if (next == '8') { RestoreCursor(); i += 2; continue; }
                if (next == 'D') { Index(); i += 2; continue; }
                if (next == 'M') { ReverseIndex(); i += 2; continue; }
                if (next == 'E') { _x = 0; Index(); i += 2; continue; }
                if (next == 'c') { Reset(); continue; }
                i += 2; // 其余单字符转义忽略
                continue;
            }
            switch (ch)
            {
                case '\r': _x = 0; i++; break;
                case '\n':
                case '\v':
                case '\f': Index(); i++; break;
                case '\b': if (_x > 0) _x--; i++; break;
                case '\t': _x = Math.Min(((_x / 8) + 1) * 8, Cols - 1); i++; break;
                case '\x7': i++; break;
                default:
                    if (ch < ' ') { i++; break; }
                    Put(ch);
                    i++;
                    break;
            }
        }
    }

    private void Put(char ch)
    {
        if (_x >= Cols)
        {
            if (!_wrap) { _x = Cols - 1; }
            else
            {
                _x = 0;
                Index();
            }
        }
        _buf[_y, _x] = new Cell(ch, _fg, _bg, _attr);
        _x++;
    }

    /// <summary>光标下移一格；越过滚动区底边时上滚一行。</summary>
    private void Index()
    {
        if (_y == _bottom) ScrollUp(1);
        else if (_y < Rows - 1) _y++;
    }

    private void ReverseIndex()
    {
        if (_y == _top) ScrollDown(1);
        else if (_y > 0) _y--;
    }

    private void SaveCursor()
    {
        if (_altOn) { _savedAltX = _x; _savedAltY = _y; }
        else { _savedX = _x; _savedY = _y; }
    }

    private void RestoreCursor()
    {
        if (_altOn)
        {
            if (_savedAltX >= 0) { _x = _savedAltX; _y = _savedAltY; }
        }
        else
        {
            if (_savedX >= 0) { _x = _savedX; _y = _savedY; }
        }
        _x = Math.Clamp(_x, 0, Cols - 1);
        _y = Math.Clamp(_y, 0, Rows - 1);
    }

    /// <summary>CSI 解析：入口在 ESC [ 之后，返回结束位置（final byte 之后）。</summary>
    private int ParseCsi(string s, int start)
    {
        var i = start;
        var n = s.Length;
        var priv = false;
        if (i < n && s[i] == '?') { priv = true; i++; }
        var pStart = i;
        while (i < n && (char.IsAsciiDigit(s[i]) || s[i] == ';')) i++;
        var paramText = i < n || pStart < i ? s[pStart..i] : "";
        if (i >= n) return n; // 流被截断，丢弃
        var final = s[i];
        i++;
        if (final >= ' ' && final <= '/') return i; // 带中间字节，忽略

        var ps = new List<int>();
        foreach (var part in paramText.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            if (int.TryParse(part, out var v)) ps.Add(v);
        }
        int P(int idx, int dflt) => idx < ps.Count ? (ps[idx] == 0 && dflt == 1 ? dflt : ps[idx]) : dflt;

        if (priv)
        {
            switch (final)
            {
                case 'h' or 'l':
                    var on = final == 'h';
                    for (var k = 0; k < ps.Count; k++)
                    {
                        switch (ps[k])
                        {
                            case 47 or 1047: SwitchAlt(on, clearOnly: true); break;
                            case 1049: SwitchAltFull(on); break;
                            case 7: _wrap = on; break;
                            // ?25 光标显隐、?12、?2004 括贴、?1006 鼠标：网格模型无感，忽略
                        }
                    }
                    break;
                case 'J' or 'K':
                    // 私有标记的擦除（如 ESC[?J）按标准擦除处理
                    HandleEdEl(final == 'J', ps.Count > 0 ? ps[0] : 0);
                    break;
            }
            return i;
        }

        switch (final)
        {
            case 'A': _y = Math.Max(_top, _y - P(0, 1)); break;
            case 'B': _y = Math.Min(_bottom, _y + P(0, 1)); break;
            case 'C': _x = Math.Min(Cols - 1, _x + P(0, 1)); break;
            case 'D': _x = Math.Max(0, _x - P(0, 1)); break;
            case 'E': _x = 0; _y = Math.Min(_bottom, _y + P(0, 1)); break;
            case 'F': _x = 0; _y = Math.Max(_top, _y - P(0, 1)); break;
            case 'G':
            case '`': _x = Math.Clamp(P(0, 1) - 1, 0, Cols - 1); break;
            case 'H':
            case 'f':
                _y = Math.Clamp(P(0, 1) - 1, _top, Math.Min(_bottom, Rows - 1));
                _x = Math.Clamp(P(1, 1) - 1, 0, Cols - 1);
                break;
            case 'J': HandleEdEl(true, ps.Count > 0 ? ps[0] : 0); break;
            case 'K': HandleEdEl(false, ps.Count > 0 ? ps[0] : 0); break;
            case 'm': ApplySgr(ps); break;
            case 'r':
                var t = Math.Clamp(P(0, 1) - 1, 0, Rows - 1);
                var b = Math.Clamp((ps.Count > 1 ? ps[1] : Rows) - 1, 0, Rows - 1);
                if (t < b) { _top = t; _bottom = b; _x = 0; _y = _top; }
                break;
            case 'S': ScrollUp(Math.Clamp(P(0, 1), 1, Rows - 1)); break;
            case 'T': ScrollDown(Math.Clamp(P(0, 1), 1, Rows - 1)); break;
            case 'd': _y = Math.Clamp(P(0, 1) - 1, 0, Rows - 1); break;
            case 'X': // 擦字符（不移动）
            {
                var cnt = Math.Min(P(0, 1), Cols - _x);
                for (var c = 0; c < cnt; c++) _buf[_y, _x + c] = Cell.Blank;
                break;
            }
            case 'P': // 删字符（右移补空）
            {
                var cnt = Math.Min(P(0, 1), Cols - _x);
                for (var c = _x; c + cnt < Cols; c++) _buf[_y, c] = _buf[_y, c + cnt];
                for (var c = Math.Max(_x, Cols - cnt); c < Cols; c++) _buf[_y, c] = Cell.Blank;
                break;
            }
            case '@': // 插字符
            {
                var cnt = Math.Min(P(0, 1), Cols - _x);
                for (var c = Cols - 1; c >= _x + cnt; c--) _buf[_y, c] = _buf[_y, c - cnt];
                for (var c = _x; c < Math.Min(_x + cnt, Cols); c++) _buf[_y, c] = Cell.Blank;
                break;
            }
            case 's': SaveCursor(); break;
            case 'u': RestoreCursor(); break;
        }
        return i;
    }

    private void HandleEdEl(bool isEd, int mode)
    {
        void ClearRow(int y, int from, int to)
        {
            for (var x = from; x <= to; x++) _buf[y, x] = Cell.Blank;
        }
        if (!isEd)
        {
            switch (mode)
            {
                case 0: ClearRow(_y, _x, Cols - 1); break;
                case 1: ClearRow(_y, 0, Math.Min(_x, Cols - 1)); break;
                default: ClearRow(_y, 0, Cols - 1); break;
            }
            return;
        }
        switch (mode)
        {
            case 0:
                ClearRow(_y, _x, Cols - 1);
                for (var y = _y + 1; y < Rows; y++) ClearRow(y, 0, Cols - 1);
                break;
            case 1:
                ClearRow(_y, 0, Math.Min(_x, Cols - 1));
                for (var y = 0; y < _y; y++) ClearRow(y, 0, Cols - 1);
                break;
            default:
                for (var y = 0; y < Rows; y++) ClearRow(y, 0, Cols - 1);
                break;
        }
    }

    private void ApplySgr(List<int> ps)
    {
        if (ps.Count == 0) { _fg = -1; _bg = -1; _attr = 0; return; }
        for (var i = 0; i < ps.Count; i++)
        {
            switch (ps[i])
            {
                case 0: _fg = -1; _bg = -1; _attr = 0; break;
                case 1: _attr |= A_BOLD; break;
                case 4: _attr |= A_UNDER; break;
                case 7: _attr |= A_REVERSE; break;
                case 22: _attr = (byte)(_attr & ~A_BOLD); break;
                case 24: _attr = (byte)(_attr & ~A_UNDER); break;
                case 27: _attr = (byte)(_attr & ~A_REVERSE); break;
                case >= 30 and <= 37: _fg = ps[i] - 30; break;
                case 39: _fg = -1; break;
                case >= 40 and <= 47: _bg = ps[i] - 40; break;
                case 49: _bg = -1; break;
                case >= 90 and <= 97: _fg = ps[i] - 90 + 8; break;
                case >= 100 and <= 107: _bg = ps[i] - 100 + 8; break;
                case 38:
                case 48:
                    i = ApplyColorExt(ps, i, ps[i] == 38);
                    break;
            }
        }
    }

    /// <summary>38;5;n / 38;2;r;g;b 扩展色；返回消费后的下标。</summary>
    private int ApplyColorExt(List<int> ps, int i, bool isFg)
    {
        int Set(int v) { if (isFg) _fg = v; else _bg = v; return v; }
        if (i + 1 >= ps.Count) return i;
        switch (ps[i + 1])
        {
            case 5:
                if (i + 2 < ps.Count) { Set(Math.Clamp(ps[i + 2], 0, 255)); return i + 2; }
                return i;
            case 2:
                if (i + 4 < ps.Count)
                {
                    Set(0x01000000 | (Math.Clamp(ps[i + 2], 0, 255) << 16) | (Math.Clamp(ps[i + 3], 0, 255) << 8) | Math.Clamp(ps[i + 4], 0, 255));
                    return i + 4;
                }
                return i;
            default: return i + 1;
        }
    }

    private void SwitchAlt(bool on, bool clearOnly)
    {
        if (on == _altOn) return;
        if (on)
        {
            SaveCursor();
            if (clearOnly) for (var y = 0; y < Rows; y++) for (var x = 0; x < Cols; x++) _alt[y, x] = Cell.Blank;
            _buf = _alt;
            _altOn = true;
            _x = _y = 0;
        }
        else
        {
            _buf = _main;
            _altOn = false;
            RestoreCursor();
        }
    }

    private void SwitchAltFull(bool on)
    {
        if (on == _altOn) return;
        if (on)
        {
            SaveCursor();
            _buf = _alt;
            _altOn = true;
            // xterm 1049 进入即清屏
            for (var y = 0; y < Rows; y++)
                for (var x = 0; x < Cols; x++)
                    _alt[y, x] = Cell.Blank;
            _x = _y = 0;
        }
        else
        {
            _buf = _main;
            _altOn = false;
            RestoreCursor();
        }
    }

    private void ScrollUp(int n)
    {
        for (var k = 0; k < n; k++)
        {
            // 只有「主屏整屏上滚」才进历史；DECSTBM 区内滚动与 alternate screen 都不算。
            if (_top == 0 && _bottom == Rows - 1 && !_altOn)
            {
                var row = new Cell[Cols];
                for (var x = 0; x < Cols; x++) row[x] = _buf[0, x];
                _scrollback.Add(row);
                if (_scrollback.Count > MaxScrollback) _scrollback.RemoveAt(0);
            }
            for (var y = _top; y < _bottom; y++)
                for (var x = 0; x < Cols; x++)
                    _buf[y, x] = _buf[y + 1, x];
            for (var x = 0; x < Cols; x++) _buf[_bottom, x] = Cell.Blank;
        }
    }

    private void ScrollDown(int n)
    {
        for (var k = 0; k < n; k++)
        {
            for (var y = _bottom; y > _top; y--)
                for (var x = 0; x < Cols; x++)
                    _buf[y, x] = _buf[y - 1, x];
            for (var x = 0; x < Cols; x++) _buf[_top, x] = Cell.Blank;
        }
    }

    /// <summary>
    /// OSC 解析：入口在 <c>ESC</c>（即 <c>ESC ]</c> 的第一个字节），返回终止符之后的位置。
    /// 只认三类负载：<c>0;标题</c> / <c>2;标题</c>（窗口标题）、<c>7;file://…</c> 与 ConEmu 的
    /// <c>9;9;目录</c>（cwd）。其余 OSC（133 标记、8 超链接、4 调色板、1 图标名…）照旧丢弃，
    /// 不进网格也不影响屏幕内容。找不到 BEL / ST 时把整段尾部留给下一块。
    /// </summary>
    private int ParseOsc(string s, int escIndex)
    {
        var start = escIndex + 2; // 跳过 ESC ]
        var i = start;
        var n = s.Length;
        while (i < n)
        {
            if (s[i] == '\x7') { HandleOsc(s[start..i]); return i + 1; }
            if (s[i] == '\x1b')
            {
                if (i + 1 >= n) break;                 // ST 被拆到下一块：整段留给下一块
                if (s[i + 1] == '\\') { HandleOsc(s[start..i]); return i + 2; }
            }
            i++;
        }
        // 未完：连同 ESC ] 一起存到下一块。超过上限直接丢（畸形流不占内存）。
        if (_oscPending.Length + (n - escIndex) <= MaxOscPending)
            _oscPending.Append(s, escIndex, n - escIndex);
        return n;
    }

    private void HandleOsc(string body)
    {
        var semi = body.IndexOf(';');
        if (semi <= 0) return;
        var code = body[..semi];
        var payload = body[(semi + 1)..];
        switch (code)
        {
            case "0":
            case "2":
                SetTitle(ChatACP.WorkerServer.Core.Text.AnsiText.Strip(payload).Trim());
                break;
            case "7":
                if (TryFileUriPath(payload, out var dir7)) SetWorkingDirectory(dir7);
                break;
            case "9":
                // ConEmu 约定：9;9;<路径>；其它 9;n 是通知，忽略。
                if (payload.StartsWith("9;", StringComparison.Ordinal))
                    SetWorkingDirectory(payload[2..].Trim());
                break;
        }
    }

    private void SetTitle(string title)
    {
        if (title.Length == 0 || string.Equals(title, Title, StringComparison.Ordinal)) return;
        Title = title;
        TitleChanged?.Invoke(title);
    }

    private void SetWorkingDirectory(string dir)
    {
        if (dir.Length == 0 || string.Equals(dir, WorkingDirectory, StringComparison.Ordinal)) return;
        WorkingDirectory = dir;
        WorkingDirectoryChanged?.Invoke(dir);
    }

    /// <summary><c>file://host/C:/dir</c> / <c>file:///home/x</c> → 本机路径（解码 %XX）。</summary>
    private static bool TryFileUriPath(string uri, out string path)
    {
        path = "";
        const string Scheme = "file://";
        if (!uri.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase)) return false;
        var rest = uri[Scheme.Length..];
        var slash = rest.IndexOf('/');
        if (slash < 0) return false;                       // 只有主机名，没有路径
        string raw;
        try { raw = Uri.UnescapeDataString(rest[slash..]); }
        catch (UriFormatException) { return false; }
        // Windows：file://host/C:/dir → /C:/dir → C:\dir；file:////server/share → \\server\share
        if (raw.Length >= 3 && raw[0] == '/' && char.IsAsciiLetter(raw[1]) && raw[2] == ':') raw = raw[1..];
        else if (raw.StartsWith("//", StringComparison.Ordinal)) raw = raw[1..];
        path = raw.Replace('/', '\\');
        return path.Length > 0;
    }

    // ================= 渲染 =================

    /// <summary>一行的同色分段。Fg/Bg 为屏幕编码（-1 默认 / 0-255 调色板 / 0x01000000|RGB）。</summary>
    public readonly record struct Seg(string Text, int Fg, int Bg, bool Bold, bool Underline);

    public List<List<Seg>> Render()
    {
        var rows = new List<List<Seg>>(Rows);
        for (var y = 0; y < Rows; y++)
        {
            var cells = new Cell[Cols];
            for (var x = 0; x < Cols; x++) cells[x] = _buf[y, x];
            rows.Add(RenderRow(cells));
        }
        return rows;
    }

    /// <summary>回滚历史中的一行（索引 0 = 最早）。渲染口径与 <see cref="Render"/> 相同。</summary>
    public List<Seg> RenderScrollbackRow(int index) => RenderRow(_scrollback[index]);

    private List<Seg> RenderRow(Cell[] cells)
    {
        var segs = new List<Seg>();
        var sb = new StringBuilder();
        int gFg = -2, gBg = -2;
        var gBold = false;
        var gUnder = false;
        void Flush()
        {
            if (sb.Length == 0) return;
            segs.Add(new Seg(sb.ToString(), gFg, gBg, gBold, gUnder));
            sb.Clear();
        }
        for (var x = 0; x < Cols; x++)
        {
            var c = cells[x];
            var rev = (c.Attr & A_REVERSE) != 0;
            var fg = rev ? c.Bg : c.Fg;
            var bg = rev ? c.Fg : c.Bg;
            var bold = (c.Attr & A_BOLD) != 0;
            var under = (c.Attr & A_UNDER) != 0;
            if (x == 0 || !SameStyle(fg, bg, bold, under, gFg, gBg, gBold, gUnder))
            {
                Flush();
                gFg = fg; gBg = bg; gBold = bold; gUnder = under;
            }
            sb.Append(c.Ch);
        }
        Flush();
        return segs;
    }

    private static bool SameStyle(int fg, int bg, bool bold, bool under, int gFg, int gBg, bool gBold, bool gUnder) =>
        fg == gFg && bg == gBg && bold == gBold && under == gUnder;

    // ================= 调色板辅助（供 VM 解析成 IBrush） =================

    public const int Default = -1;
    public const int RgbMask = 0x01000000;

    public static bool IsRgb(int v, out byte r, out byte g, out byte b)
    {
        if ((v & RgbMask) != 0)
        {
            r = (byte)((v >> 16) & 0xFF);
            g = (byte)((v >> 8) & 0xFF);
            b = (byte)(v & 0xFF);
            return true;
        }
        r = g = b = 0;
        return false;
    }

    /// <summary>ANSI 0-255 调色板（16 基色 + 6×6×6 立方 + 24 级灰），返回 RGB。</summary>
    public static (byte r, byte g, byte b) Palette(int idx)
    {
        if (idx < 16) return Base16[idx];
        if (idx < 232)
        {
            var v = idx - 16;
            var r = v / 36; var g = (v % 36) / 6; var b = v % 6;
            return ((byte)(r * 255 / 5), (byte)(g * 255 / 5), (byte)(b * 255 / 5));
        }
        var gray = (idx - 232) * 10 + 8;
        return ((byte)gray, (byte)gray, (byte)gray);
    }

    private static readonly (byte r, byte g, byte b)[] Base16 =
    {
        (0, 0, 0), (128, 0, 0), (0, 128, 0), (128, 128, 0),
        (0, 0, 128), (128, 0, 128), (0, 128, 128), (192, 192, 192),
        (128, 128, 128), (255, 0, 0), (0, 255, 0), (255, 255, 0),
        (0, 128, 255), (255, 0, 255), (0, 255, 255), (255, 255, 255),
    };
}
