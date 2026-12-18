using System.Globalization;
using System.Text;
using ChatACP.WorkerServer.Core.Text;

namespace Coax.Desktop.Services;

/// <summary>光标形状（DECSCUSR <c>CSI Ps SP q</c>）。</summary>
public enum VtCursorShape
{
    Block = 0,
    BlockBlink = 1,
    Underline = 2,
    UnderlineBlink = 3,
    Bar = 4,
    BarBlink = 5,
}

/// <summary>鼠标上报模式（<c>?1000/?1002/?1003</c>）。</summary>
public enum VtMouseMode
{
    None = 0,
    Click = 1000,
    Drag = 1002,
    Any = 1003,
}

/// <summary>
/// VT 屏幕缓冲（R0/R0.5/R2）：行引用网格 + 常用 CSI/SGR/OSC。
/// <para>
/// 行以 <c>Cell[]</c> 引用存放，「整屏上滚」只搬 30 个行引用并把滚出的那一行直接交给回滚区
/// （零拷贝）。改动前的实现每次换行都搬 30×Cols 个单元格，`seq 1 200000` 下解析耗时是
/// 渲染耗时的 20 倍以上，这是终端卡顿的第一根因。
/// </para>
/// <para>
/// 每个屏行带版本号（<see cref="RowVersion"/>），整屏结构变化（滚动 / 切屏 / 清屏 / 重排）走
/// <see cref="ScreenEpoch"/>；渲染方据此只重建真正变化的行。
/// </para>
/// </summary>
public sealed class VtScreen
{
    [Flags]
    public enum Attr : byte
    {
        None = 0,
        Bold = 1,
        Underline = 2,
        Reverse = 4,
        Italic = 8,
        Strike = 16,
        Hidden = 32,
        Overline = 64,
        Dim = 128,
    }

    private const byte F_WIDE = 1;   // 本格是双宽字符的主格（右侧一格是续格）
    private const byte F_CONT = 2;   // 续格：不占字形，只为列宽占位

    public struct Cell
    {
        public char Ch;
        public int Fg;
        public int Bg;
        public Attr Attr;
        public byte Flags;
        /// <summary>主格之上的附加文本：组合字符 / 代理对 / ZWJ 序列。</summary>
        public string? Extra;
        /// <summary>OSC 8 超链接 id（0 = 无）。</summary>
        public int Link;

        public static readonly Cell Blank = new() { Ch = ' ', Fg = -1, Bg = -1 };
        public bool IsBlank => Ch == ' ' && Extra is null && Fg < 0 && Bg < 0 && Attr == Attr.None;
    }

    public int Cols { get; private set; }
    public int Rows { get; private set; }

    private Cell[][] _main;
    private Cell[][] _alt;
    private Cell[][] _buf;
    private bool[] _mainWrapped;
    private bool[] _altWrapped;
    private bool[] _bufWrapped;
    private int[] _mainVer;
    private int[] _altVer;
    private int[] _bufVer;
    private int _epoch;

    private bool _altOn;
    private int _x, _y;
    private int _savedX = -1, _savedY = -1, _savedAltX = -1, _savedAltY = -1;
    private int _top, _bottom;
    private bool _wrap = true;
    private bool _originMode;
    private bool _insertMode;
    private bool _wrapNext;
    private int _lastCharW = 1;
    private char _lastChar = ' ';

    /// <summary>被数据块截断的 OSC 序列尾部（ESC ] 起），下一块拼接后再解析。</summary>
    private readonly StringBuilder _oscPending = new();
    private const int MaxOscPending = 8192;

    // 回滚历史（WT 的 scrollback）：行引用直接收下，超出上限从头部回收数组复用。
    private readonly List<ScrollRow> _scrollRows = [];
    private int _scrollHead;
    private long _scrollbackBytes;
    private const int MaxScrollback = Coax.Acp.SessionMemoryBudget.TerminalScrollback;
    /// <summary>回滚区字节预算：约 24 MB（5000 × 120 × 32B 的常态上限，超出仍按行数先裁）。</summary>
    private const long MaxScrollbackBytes = Coax.Acp.SessionMemoryBudget.TerminalBytes;
    private readonly Stack<Cell[]> _pool = new();
    private int _scrollbackEpoch;

    private readonly record struct ScrollRow(Cell[] Cells, int Used);

    /// <summary>已滚出主屏顶部的历史行数。</summary>
    public int ScrollbackCount => _scrollRows.Count - _scrollHead;

    /// <summary>从回滚区头部丢弃过的行数（流位置 = 丢弃数 + 列表下标）。</summary>
    public long ScrollbackDropped { get; private set; }

    /// <summary>回滚区结构变化（裁剪 / 重排 / 清空）时自增；渲染方据此整体重同步。</summary>
    public int ScrollbackEpoch => _scrollbackEpoch;

    /// <summary>整屏结构变化（滚动 / 切屏 / 清屏 / 重排）时自增。</summary>
    public int ScreenEpoch => _epoch;

    /// <summary>窗口标题：最近一次 <c>OSC 0/2</c> 设置的非空值。</summary>
    public string Title { get; private set; } = "";

    public event Action<string>? TitleChanged;

    /// <summary>工作目录：<c>OSC 7</c>（<c>file://host/path</c>）或 ConEmu <c>OSC 9;9;path</c>。</summary>
    public string WorkingDirectory { get; set; } = "";

    public event Action<string>? WorkingDirectoryChanged;

    /// <summary>bell（<c>\x07</c>）：面板据此闪一次页签 / 提示。</summary>
    public event Action? Bell;

    /// <summary>OSC 133 提示符分块标记（A=提示符开始，B=命令开始，C=命令输出开始，D=命令结束）。</summary>
    public event Action<char, int>? PromptMark;

    /// <summary>OSC 52：程序请求写系统剪贴板（已解码文本）。</summary>
    public event Action<string>? ClipboardWrite;

    /// <summary>OSC 10/11 查询的回包（调用方写回 PTY；TerminalViewModel 已接线）。</summary>
    public event Action<string>? OscResponse;

    /// <summary>OSC 10/11/4 改了默认色或调色板。</summary>
    public event Action? ColorsChanged;

    /// <summary>OSC 10 设置的前景（null = 跟随主题）。</summary>
    public (byte R, byte G, byte B)? DefaultForeground { get; private set; }

    /// <summary>OSC 11 设置的背景（null = 跟随主题）。</summary>
    public (byte R, byte G, byte B)? DefaultBackground { get; private set; }

    /// <summary>OSC 4 改写的调色板项（0–255）。</summary>
    private readonly Dictionary<int, (byte R, byte G, byte B)> _paletteOverrides = [];

    /// <summary>取调色板项：OSC 4 改写优先，否则用内置 ANSI 表。</summary>
    public (byte R, byte G, byte B) PaletteAt(int idx) =>
        _paletteOverrides.TryGetValue(idx, out var custom) ? custom : Palette(idx);

    public bool TryPaletteOverride(int idx, out (byte R, byte G, byte B) rgb) =>
        _paletteOverrides.TryGetValue(idx, out rgb);

    public int PaletteOverrideCount => _paletteOverrides.Count;

    /// <summary>光标列（0 基）。</summary>
    public int CursorX => _x;
    /// <summary>光标行（0 基）。</summary>
    public int CursorY => _y;
    public bool CursorVisible { get; private set; } = true;
    public VtCursorShape CursorShape { get; private set; } = VtCursorShape.BlockBlink;
    public bool CursorBlink => CursorShape is VtCursorShape.BlockBlink or VtCursorShape.UnderlineBlink or VtCursorShape.BarBlink;

    public bool AlternateScreen => _altOn;
    public bool BracketedPaste { get; private set; }
    /// <summary>同步输出（DECSET 2026）：程序在一帧的 <c>?2026h</c>…<c>?2026l</c> 之间要求宿主别落盘半帧。</summary>
    public bool SynchronizedOutput { get; private set; }
    public VtMouseMode MouseMode { get; private set; }
    public bool MouseSgr { get; private set; }
    public bool MouseTracking => MouseMode != VtMouseMode.None;

    // 制表位（HTS/TBC）
    private readonly bool[] _tabs = new bool[512];

    // OSC 8 超链接：id → URI（id 从 1 起；同一 URI 复用 id）
    private readonly List<string> _links = [""];
    private readonly Dictionary<string, int> _linkIds = new(StringComparer.Ordinal);
    private int _currentLink;

    private int _fg = -1;
    private int _bg = -1;
    private Attr _attr;

    public VtScreen(int cols, int rows)
    {
        Cols = cols;
        Rows = rows;
        _main = NewBuffer(rows, cols);
        _alt = NewBuffer(rows, cols);
        _mainWrapped = new bool[rows];
        _altWrapped = new bool[rows];
        _mainVer = new int[rows];
        _altVer = new int[rows];
        _buf = _main;
        _bufWrapped = _mainWrapped;
        _bufVer = _mainVer;
        _top = 0;
        _bottom = rows - 1;
        for (var i = 8; i < _tabs.Length; i += 8) _tabs[i] = true;
    }

    private static Cell[][] NewBuffer(int rows, int cols)
    {
        var b = new Cell[rows][];
        for (var y = 0; y < rows; y++) b[y] = BlankRow(cols);
        return b;
    }

    private static Cell[] BlankRow(int cols)
    {
        var row = new Cell[cols];
        for (var x = 0; x < cols; x++) row[x] = Cell.Blank;
        return row;
    }

    private Cell[] RentBlank(int cols)
    {
        while (_pool.Count > 0)
        {
            var row = _pool.Pop();
            if (row.Length != cols) continue;
            for (var x = 0; x < cols; x++) row[x] = Cell.Blank;
            return row;
        }
        return BlankRow(cols);
    }

    private void Recycle(Cell[] row)
    {
        if (row.Length == 0) return;
        _pool.Push(row);
    }

    /// <summary>屏行内容版本：同一行两次渲染之间版本不变即可跳过重建。</summary>
    public int RowVersion(int y) => (uint)y < (uint)Rows ? _bufVer[y] : 0;

    /// <summary>
    /// 整屏滚动的累计次数（R0.5 滚动快速路径）：版本号随内容一起移动后，滚动帧的
    /// 屏行版本与渲染方缓存一致，不需要整屏重建。
    /// </summary>
    public int ScrollSerial => _scrollSerial;

    private int _scrollSerial;

    private void BumpAll()
    {
        for (var y = 0; y < Rows; y++) _bufVer[y]++;
        _epoch++;
    }

    private void Bump(int y) => _bufVer[y]++;

    // ================= 尺寸 =================

    /// <summary>
    /// 改网格尺寸：按 WT/xterm 语义重排（reflow）——自动换行的行先拼回逻辑行，再按新宽度重新折行；
    /// 主屏高度变小则把上方多出的行推进回滚区。alternate screen（TUI 自绘）只做裁剪，由程序自己重绘。
    /// </summary>
    public void Resize(int cols, int rows)
    {
        if (cols <= 0 || rows <= 0 || (cols == Cols && rows == Rows)) return;
        if (_altOn) CropResize(cols, rows);
        else Reflow(cols, rows);
    }

    private void CropResize(int cols, int rows)
    {
        _main = Crop(_main, cols, rows);
        _alt = Crop(_alt, cols, rows);
        _mainWrapped = CropFlags(_mainWrapped, rows);
        _altWrapped = CropFlags(_altWrapped, rows);
        _mainVer = new int[rows];
        _altVer = new int[rows];
        _buf = _altOn ? _alt : _main;
        _bufWrapped = _altOn ? _altWrapped : _mainWrapped;
        _bufVer = _altOn ? _altVer : _mainVer;
        Cols = cols;
        Rows = rows;
        _x = Math.Clamp(_x, 0, cols - 1);
        _y = Math.Clamp(_y, 0, rows - 1);
        _top = 0;
        _bottom = rows - 1;
        _wrapNext = false;
        _scrollbackEpoch++;
        _epoch++;
    }

    private static Cell[][] Crop(Cell[][] src, int cols, int rows)
    {
        var dst = new Cell[rows][];
        for (var y = 0; y < rows; y++)
        {
            var row = src[y];
            if (row.Length == cols)
            {
                dst[y] = row;
                continue;
            }
            var next = BlankRow(cols);
            for (var x = 0; x < Math.Min(cols, row.Length); x++) next[x] = row[x];
            dst[y] = next;
        }
        return dst;
    }

    private static bool[] CropFlags(bool[] src, int rows)
    {
        var dst = new bool[rows];
        Array.Copy(src, dst, Math.Min(src.Length, rows));
        return dst;
    }

    private void Reflow(int cols, int rows)
    {
        // 回滚行每行自成一条逻辑行（回滚区不保存续接标记）。内容在新宽度下放得下就直接
        // 沿用原数组：不复制、不分配。变窄时这一步省掉几千次整行分配（5000×120 个 Cell
        // 约 19 MB），否则每次 resize 都打一轮 GC，单帧 30–40 ms 全耗在这里。
        var outRows = new List<Cell[]>(ScrollbackCount + Rows);
        var outWrapped = new List<bool>(ScrollbackCount + Rows);
        var lineStart = new List<int>(ScrollbackCount + Rows);
        for (var i = 0; i < ScrollbackCount; i++)
        {
            var sr = _scrollRows[_scrollHead + i];
            lineStart.Add(outRows.Count);
            if (sr.Used <= cols)
            {
                outRows.Add(sr.Cells);      // 沿用：步骤 4 不得回收这个数组
                outWrapped.Add(false);
                continue;
            }
            var cells = new List<Cell>(sr.Used);
            AppendCells(sr.Cells, cells, sr.Used);
            Fold(cells, cols, outRows, outWrapped);
        }

        // 主屏行：按续接标记拼回逻辑行，再按新宽度折行。
        var cur = new List<Cell>(Cols);
        var cursorLine = 0;
        var cursorOffset = 0;
        for (var y = 0; y < Rows; y++)
        {
            var startLine = lineStart.Count;
            var startOffset = cur.Count;
            if (y == _y)
            {
                cursorLine = startLine;
                cursorOffset = startOffset + _x;
            }
            AppendCells(_main[y], cur, TrimmedLength(_main[y]));
            var wrapped = y < _mainWrapped.Length && _mainWrapped[y];
            if (!wrapped)
            {
                lineStart.Add(outRows.Count);
                Fold(cur, cols, outRows, outWrapped);
                cur = new List<Cell>(Cols);
            }
        }
        if (cur.Count > 0)
        {
            lineStart.Add(outRows.Count);
            Fold(cur, cols, outRows, outWrapped);
        }

        // 3) 光标落位：光标所在逻辑行的偏移 ÷ 新宽度。
        var cursorRow = outRows.Count - 1;
        if (cursorLine < lineStart.Count) cursorRow = lineStart[cursorLine] + cursorOffset / Math.Max(1, cols);

        // 4) 旧数组回收，按新尺寸重建。沿用进 outRows 的回滚行数组不能回收（还在用）。
        foreach (var row in _main) Recycle(row);
        foreach (var row in _alt) Recycle(row);
        for (var i = 0; i < ScrollbackCount; i++)
        {
            var sr = _scrollRows[_scrollHead + i];
            if (sr.Used > cols) Recycle(sr.Cells);
        }
        _scrollRows.Clear();
        _scrollHead = 0;
        _scrollbackBytes = 0;
        ScrollbackDropped = 0;

        var screenRows = new Cell[rows][];
        var screenWrapped = new bool[rows];
        var screenStart = Math.Max(0, outRows.Count - rows);
        for (var i = 0; i < rows; i++)
        {
            var src = screenStart + i;
            if (src >= outRows.Count)
            {
                screenRows[i] = RentBlank(cols);
                continue;
            }
            var row = outRows[src];
            screenWrapped[i] = outWrapped[src];
            if (row.Length == cols)
            {
                screenRows[i] = row;
                continue;
            }
            // 沿用的回滚行可能比新网格宽或窄；屏行必须正好 cols 宽（写入按列下标）。
            var copy = RentBlank(cols);
            Array.Copy(row, copy, Math.Min(row.Length, cols));
            screenRows[i] = copy;
            Recycle(row);
        }
        for (var i = 0; i < screenStart; i++) AddScrollRow(outRows[i]);
        for (var i = screenStart + rows; i < outRows.Count; i++) Recycle(outRows[i]);

        _main = screenRows;
        _mainWrapped = screenWrapped;
        _mainVer = new int[rows];
        _alt = NewBuffer(rows, cols);
        _altWrapped = new bool[rows];
        _altVer = new int[rows];
        _buf = _main;
        _bufWrapped = _mainWrapped;
        _bufVer = _mainVer;
        _altOn = false;

        Cols = cols;
        Rows = rows;
        var screenRow = cursorRow - screenStart;
        _y = Math.Clamp(screenRow, 0, rows - 1);
        _x = screenRow < 0 ? 0 : Math.Clamp(cursorOffset % Math.Max(1, cols), 0, cols - 1);
        _top = 0;
        _bottom = rows - 1;
        _wrapNext = false;
        _scrollbackEpoch++;
        BumpAll();
    }

    /// <summary>把一条逻辑行按 <paramref name="cols"/> 折成若干物理行，追加到输出序列。</summary>
    private void Fold(List<Cell> line, int cols, List<Cell[]> outRows, List<bool> outWrapped)
    {
        if (line.Count == 0)
        {
            outRows.Add(RentBlank(cols));
            outWrapped.Add(false);
            return;
        }
        var i = 0;
        while (i < line.Count)
        {
            var row = RentBlank(cols);
            var x = 0;
            while (i < line.Count && x < cols)
            {
                var cell = line[i];
                var wide = (cell.Flags & F_WIDE) != 0;
                if (wide && x == cols - 1) break;      // 双宽字符放不下：整格挪到下一行
                row[x] = cell;
                i++;
                if (wide)
                {
                    row[x + 1] = new Cell { Ch = ' ', Flags = F_CONT, Fg = cell.Fg, Bg = cell.Bg };
                    x += 2;
                }
                else x++;
            }
            outRows.Add(row);
            outWrapped.Add(i < line.Count);
        }
    }

    /// <summary>把一行里占字形的单元格追加到逻辑行（续格跳过，宽度由主格隐含）。</summary>
    private static void AppendCells(Cell[] row, List<Cell> into, int used = -1)
    {
        var n = used < 0 || used > row.Length ? row.Length : used;
        for (var x = 0; x < n; x++)
        {
            var cell = row[x];
            if ((cell.Flags & F_CONT) != 0) continue;
            into.Add(cell);
        }
    }

    /// <summary>
    /// 把一行整行收进回滚区（零拷贝：数组直接转交，用于写下一行的是从池里取的空白行）。
    /// 尾部空白只记录在 <see cref="ScrollRow.Used"/> 里，数组保持整行宽度，回收时才能复用。
    /// </summary>
    private void AddScrollRow(Cell[] row)
    {
        var len = TrimmedLength(row);
        _scrollRows.Add(new ScrollRow(row, len));
        _scrollbackBytes += row.Length * 32L + 40;
        TrimScrollback();
    }

    private static int TrimmedLength(Cell[] row)
    {
        var len = row.Length;
        while (len > 0)
        {
            var c = row[len - 1];
            if (c.Ch != ' ' || c.Extra is not null || c.Bg >= 0 || c.Attr != Attr.None || c.Link != 0) break;
            len--;
        }
        return len;
    }

    private void TrimScrollback()
    {
        // 逐行裁剪不动 ScrollbackEpoch：调用方按 ScrollbackDropped 的增量在列表头裁剪，
        // 这里再抬 epoch 会让 ViewModel 每帧整段重建几千行。
        while (ScrollbackCount > MaxScrollback) RemoveOldestScrollRow();
        while (_scrollbackBytes > MaxScrollbackBytes && ScrollbackCount > 1) RemoveOldestScrollRow();
    }

    private void RemoveOldestScrollRow()
    {
        var row = _scrollRows[_scrollHead];
        _scrollbackBytes -= row.Cells.Length * 32L + 40;
        _scrollRows[_scrollHead] = default;
        _scrollHead++;
        ScrollbackDropped++;
        // 攒到一定量再整体压缩，避免每行一次 RemoveAt(0)。
        if (_scrollHead >= 512 && _scrollHead * 2 >= _scrollRows.Count)
        {
            _scrollRows.RemoveRange(0, _scrollHead);
            _scrollHead = 0;
        }
    }

    public void ClearScrollback()
    {
        for (var i = 0; i < ScrollbackCount; i++) Recycle(_scrollRows[_scrollHead + i].Cells);
        _scrollRows.Clear();
        _scrollHead = 0;
        _scrollbackBytes = 0;
        ScrollbackDropped = 0;
        _scrollbackEpoch++;
    }

    public void Reset()
    {
        foreach (var row in _main) Recycle(row);
        foreach (var row in _alt) Recycle(row);
        _main = NewBuffer(Rows, Cols);
        _alt = NewBuffer(Rows, Cols);
        Array.Clear(_mainWrapped);
        Array.Clear(_altWrapped);
        _buf = _main;
        _bufWrapped = _mainWrapped;
        _bufVer = _mainVer;
        _altOn = false;
        ClearScrollback();
        // 只丢未拼完的 OSC；Title / WorkingDirectory 是 shell 状态，清屏不该把条目改名。
        _oscPending.Clear();
        _x = _y = 0;
        _savedX = _savedY = _savedAltX = _savedAltY = -1;
        _top = 0;
        _bottom = Rows - 1;
        _fg = -1;
        _bg = -1;
        _attr = Attr.None;
        _wrap = true;
        _originMode = false;
        _insertMode = false;
        _wrapNext = false;
        CursorVisible = true;
        CursorShape = BaseCursorShape();
        MouseMode = VtMouseMode.None;
        MouseSgr = false;
        BracketedPaste = false;
        SynchronizedOutput = false;
        _currentLink = 0;
        _links.Clear();
        _links.Add("");
        _linkIds.Clear();
        BumpAll();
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
                if (next == '#')
                {
                    if (i + 2 < n && data[i + 2] == '8') Decaln();
                    i += 3;
                    continue;
                }
                if (next == '7') { SaveCursor(); i += 2; continue; }
                if (next == '8') { RestoreCursor(); i += 2; continue; }
                if (next == 'D') { Index(); i += 2; continue; }
                if (next == 'M') { ReverseIndex(); i += 2; continue; }
                if (next == 'E') { _x = 0; Index(); i += 2; continue; }
                if (next == 'H') { SetTabStop(); i += 2; continue; }
                if (next == 'c') { Reset(); i += 2; continue; }
                if (next == '=' || next == '>') { i += 2; continue; }  // 键区模式
                i += 2; // 其余单字符转义忽略
                continue;
            }
            if (ch == '\x1b') { i++; continue; }

            // 代理对（emoji 等星系字符）合并成一个字形。
            if (char.IsHighSurrogate(ch) && i + 1 < n && char.IsLowSurrogate(data[i + 1]))
            {
                var pair = data.Substring(i, 2);
                PutText(pair, RuneWidth(char.ConvertToUtf32(ch, data[i + 1])));
                i += 2;
                continue;
            }
            if (char.IsLowSurrogate(ch)) { i++; continue; }

            switch (ch)
            {
                case '\r': _x = 0; _wrapNext = false; _lastCharW = 1; i++; break;
                case '\n':
                case '\v':
                case '\f': LineFeed(); i++; break;
                case '\b':
                    if (_x > 0) _x--;
                    _wrapNext = false;
                    i++;
                    break;
                case '\t': NextTab(); i++; break;
                case '\x7': Bell?.Invoke(); i++; break;
                case '\0': i++; break;
                default:
                    if (ch < ' ') { i++; break; }
                    var w = RuneWidth(ch);
                    if (w == 0)
                    {
                        AppendCombining(ch);
                        i++;
                        break;
                    }
                    Put(ch, w);
                    i++;
                    break;
            }
        }
    }

    private void LineFeed()
    {
        _wrapNext = false;
        _lastCharW = 1;
        Index();
    }

    private void Put(char ch, int width)
    {
        if (_wrapNext)
        {
            _x = 0;
            Index();
            _wrapNext = false;
        }
        if (width == 2 && _x >= Cols - 1)
        {
            if (!_wrap) _x = Math.Max(0, Cols - 2);
            else { _x = 0; Index(); }
        }
        PutCell(ch, null, width);
    }

    private void PutText(string text, int width) =>
        PutCell(text[0], text.Length == 1 ? null : text[1..], width);

    /// <summary>
    /// 单格写入。<paramref name="extra"/> 是组合字符 / 代理对低位；普通字符走 char 入口，
    /// 省掉每字符一次 <c>ToString()</c> 分配（持续输出时它是 UI 线程分配的大头）。
    /// </summary>
    private void PutCell(char ch, string? extra, int width)
    {
        if (width <= 0) width = 1;
        if (_insertMode && width == 1 && _x < Cols - 1)
        {
            var row = _buf[_y];
            for (var c = Cols - 1; c > _x; c--) row[c] = row[c - 1];
            Bump(_y);
        }
        var cell = new Cell
        {
            // 主格存首字符，其余（组合字符 / 代理对的低位）挂 Extra：渲染时直接拼接就是原文。
            Ch = ch,
            Extra = extra,
            Fg = _fg,
            Bg = _bg,
            Attr = _attr,
            Flags = width == 2 ? F_WIDE : (byte)0,
            Link = _currentLink,
        };
        _buf[_y][_x] = cell;
        if (width == 2 && _x + 1 < Cols)
            _buf[_y][_x + 1] = new Cell { Ch = ' ', Flags = F_CONT, Fg = _fg, Bg = _bg };
        Bump(_y);
        _lastChar = extra is null ? ch : ' ';
        _lastCharW = width;
        _x += width;
        if (_x >= Cols)
        {
            _x = Cols - 1;
            if (_wrap)
            {
                _wrapNext = true;
                if (!_bufWrapped[_y]) { _bufWrapped[_y] = true; Bump(_y); }
            }
        }
    }

    /// <summary>组合字符 / 变体选择符：挂到左邻主格上，不占列。</summary>
    private void AppendCombining(char ch)
    {
        var x = _wrapNext ? Cols - 1 : Math.Max(0, _x - 1);
        var cell = _buf[_y][x];
        if ((cell.Flags & F_CONT) != 0 && x > 0) { x--; cell = _buf[_y][x]; }
        cell.Extra = (cell.Extra ?? "") + ch;
        _buf[_y][x] = cell;
        Bump(_y);
    }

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

    private void NextTab()
    {
        var x = _x + 1;
        while (x < Cols && !_tabs[x]) x++;
        if (x >= Cols) x = Cols - 1;
        _x = Math.Max(_x, x);
        _wrapNext = false;
    }

    private void PrevTab()
    {
        var x = _x - 1;
        while (x > 0 && !_tabs[x]) x--;
        _x = Math.Max(0, x);
        _wrapNext = false;
    }

    private void SetTabStop() { if (_x < _tabs.Length) _tabs[_x] = true; }

    private void ClearTabStops(int mode)
    {
        if (mode == 3) Array.Clear(_tabs);
        else if (_x < _tabs.Length) _tabs[_x] = false;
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
        _wrapNext = false;
    }

    private void Decaln()
    {
        for (var y = 0; y < Rows; y++)
        {
            for (var x = 0; x < Cols; x++) _buf[y][x] = new Cell { Ch = 'E', Fg = -1, Bg = -1 };
            Bump(y);
        }
        _top = 0;
        _bottom = Rows - 1;
        _x = _y = 0;
    }

    /// <summary>CSI 解析：入口在 ESC [ 之后，返回结束位置（final byte 之后）。</summary>
    private int ParseCsi(string s, int start)
    {
        var i = start;
        var n = s.Length;
        char prefix = '\0';
        if (i < n && (s[i] == '?' || s[i] == '>' || s[i] == '<' || s[i] == '=')) { prefix = s[i]; i++; }
        var pStart = i;
        while (i < n && (char.IsAsciiDigit(s[i]) || s[i] == ';' || s[i] == ':')) i++;
        var paramText = s[pStart..Math.Min(i, n)];
        // 中间字节（如 DECSCUSR 的 SP），最多 1 个。
        char intermediate = '\0';
        if (i < n && s[i] >= ' ' && s[i] <= '/') { intermediate = s[i]; i++; }
        if (i >= n) return n; // 流被截断，丢弃
        var final = s[i];
        i++;

        var ps = new List<int>(4);
        foreach (var part in paramText.Split(';'))
        {
            if (part.Length == 0) { ps.Add(0); continue; }
            if (int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)) ps.Add(v);
            else ps.Add(0);
        }
        int P(int idx, int dflt) => idx < ps.Count ? (ps[idx] == 0 && dflt == 1 ? dflt : ps[idx]) : dflt;

        if (intermediate == ' ')
        {
            if (final == 'q') CursorShape = (VtCursorShape)Math.Clamp(ps.Count > 0 ? ps[0] : 0, 0, 5);
            return i;
        }
        if (intermediate != '\0') return i;

        if (prefix is '?' or '>' or '<' or '=')
        {
            switch (final)
            {
                case 'h' or 'l':
                    var on = final == 'h';
                    if (prefix == '?')
                        foreach (var p in ps) SetPrivateMode(p, on);
                    else if (prefix == '=' && ps.Contains(4)) _insertMode = on;
                    break;
                case 'J' or 'K':
                    HandleEdEl(final == 'J', ps.Count > 0 ? ps[0] : 0);
                    break;
            }
            return i;
        }

        switch (final)
        {
            case 'A': _y = Math.Max(_top, _y - P(0, 1)); _wrapNext = false; break;
            case 'B': _y = Math.Min(_bottom, _y + P(0, 1)); _wrapNext = false; break;
            case 'C': _x = Math.Min(Cols - 1, _x + P(0, 1)); _wrapNext = false; break;
            case 'D': _x = Math.Max(0, _x - P(0, 1)); _wrapNext = false; break;
            case 'E': _x = 0; _y = Math.Min(_bottom, _y + P(0, 1)); _wrapNext = false; break;
            case 'F': _x = 0; _y = Math.Max(_top, _y - P(0, 1)); _wrapNext = false; break;
            case 'G':
            case '`': _x = Math.Clamp(P(0, 1) - 1, 0, Cols - 1); _wrapNext = false; break;
            case 'H':
            case 'f':
                var rowBase = _originMode ? _top : 0;
                var rowMax = _originMode ? _bottom : Rows - 1;
                _y = Math.Clamp(rowBase + P(0, 1) - 1, Math.Min(_top, rowBase), Math.Min(_bottom, rowMax));
                _x = Math.Clamp(P(1, 1) - 1, 0, Cols - 1);
                _wrapNext = false;
                break;
            case 'J': HandleEdEl(true, ps.Count > 0 ? ps[0] : 0); break;
            case 'K': HandleEdEl(false, ps.Count > 0 ? ps[0] : 0); break;
            case 'm': ApplySgr(ps); break;
            case 'r':
                var t = Math.Clamp(P(0, 1) - 1, 0, Rows - 1);
                var b = Math.Clamp((ps.Count > 1 && ps[1] > 0 ? ps[1] : Rows) - 1, 0, Rows - 1);
                if (t < b)
                {
                    _top = t;
                    _bottom = b;
                    _x = 0;
                    _y = _originMode ? _top : 0;
                    _wrapNext = false;
                }
                break;
            case 'S': ScrollUp(Math.Clamp(P(0, 1), 1, Rows - 1)); break;
            case 'T': ScrollDown(Math.Clamp(P(0, 1), 1, Rows - 1)); break;
            case 'L': InsertLines(Math.Clamp(P(0, 1), 1, Rows)); break;
            case 'M': DeleteLines(Math.Clamp(P(0, 1), 1, Rows)); break;
            case 'd': _y = Math.Clamp(P(0, 1) - 1, 0, Rows - 1); _wrapNext = false; break;
            case 'b': RepeatLast(Math.Min(P(0, 1), Cols * 4)); break;
            case 'g': ClearTabStops(ps.Count > 0 ? ps[0] : 0); break;
            case 'I':
                for (var k = P(0, 1); k > 0; k--) NextTab();
                break;
            case 'Z':
                for (var k = P(0, 1); k > 0; k--) PrevTab();
                break;
            case 'X': // 擦字符（不移动）
            {
                var cnt = Math.Min(P(0, 1), Cols - _x);
                for (var c = 0; c < cnt; c++) _buf[_y][_x + c] = Cell.Blank;
                Bump(_y);
                break;
            }
            case 'P': // 删字符（右移补空）
            {
                var cnt = Math.Min(P(0, 1), Cols - _x);
                var row = _buf[_y];
                for (var c = _x; c + cnt < Cols; c++) row[c] = row[c + cnt];
                for (var c = Math.Max(_x, Cols - cnt); c < Cols; c++) row[c] = Cell.Blank;
                Bump(_y);
                break;
            }
            case '@': // 插字符
            {
                var cnt = Math.Min(P(0, 1), Cols - _x);
                var row = _buf[_y];
                for (var c = Cols - 1; c >= _x + cnt; c--) row[c] = row[c - cnt];
                for (var c = _x; c < Math.Min(_x + cnt, Cols); c++) row[c] = Cell.Blank;
                Bump(_y);
                break;
            }
            case 's': SaveCursor(); break;
            case 'u': RestoreCursor(); break;
        }
        return i;
    }

    private void SetPrivateMode(int mode, bool on)
    {
        switch (mode)
        {
            case 47 or 1047: SwitchAlt(on, clearOnly: true); break;
            case 1049: SwitchAlt(on, clearOnly: on); break;
            case 7: _wrap = on; break;
            case 25: CursorVisible = on; BumpAll(); break;
            case 6: _originMode = on; _x = 0; _y = _originMode ? _top : 0; break;
            case 1000: MouseMode = on ? VtMouseMode.Click : VtMouseMode.None; break;
            case 1002: MouseMode = on ? VtMouseMode.Drag : VtMouseMode.None; break;
            case 1003: MouseMode = on ? VtMouseMode.Any : VtMouseMode.None; break;
            case 1006: MouseSgr = on; break;
            case 1015: MouseSgr = false; break;
            case 2004: BracketedPaste = on; break;
            case 2026: SynchronizedOutput = on; break;
            // ?1004 焦点上报 / ?12 光标闪烁：网格无感，忽略。
        }
    }

    private void RepeatLast(int count)
    {
        if (count <= 0) return;
        for (var k = 0; k < count; k++) Put(_lastChar, _lastCharW);
    }

    private void InsertLines(int count)
    {
        if (_y < _top || _y > _bottom) return;
        count = Math.Min(count, _bottom - _y + 1);
        for (var k = 0; k < count; k++)
        {
            Recycle(_buf[_bottom]);
            for (var y = _bottom; y > _y; y--)
            {
                _buf[y] = _buf[y - 1];
                _bufWrapped[y] = _bufWrapped[y - 1];
            }
            _buf[_y] = RentBlank(Cols);
            _bufWrapped[_y] = false;
        }
        _x = 0;
        BumpAll();
    }

    private void DeleteLines(int count)
    {
        if (_y < _top || _y > _bottom) return;
        count = Math.Min(count, _bottom - _y + 1);
        for (var k = 0; k < count; k++)
        {
            Recycle(_buf[_y]);
            for (var y = _y; y < _bottom; y++)
            {
                _buf[y] = _buf[y + 1];
                _bufWrapped[y] = _bufWrapped[y + 1];
            }
            _buf[_bottom] = RentBlank(Cols);
            _bufWrapped[_bottom] = false;
        }
        _x = 0;
        BumpAll();
    }

    private void HandleEdEl(bool isEd, int mode)
    {
        if (!isEd)
        {
            var row = _buf[_y];
            switch (mode)
            {
                case 0: for (var x = _x; x < Cols; x++) row[x] = Cell.Blank; break;
                case 1: for (var x = 0; x <= Math.Min(_x, Cols - 1); x++) row[x] = Cell.Blank; break;
                default: for (var x = 0; x < Cols; x++) row[x] = Cell.Blank; break;
            }
            Bump(_y);
            return;
        }
        switch (mode)
        {
            case 0:
                for (var x = _x; x < Cols; x++) _buf[_y][x] = Cell.Blank;
                Bump(_y);
                for (var y = _y + 1; y < Rows; y++) { Array.Fill(_buf[y], Cell.Blank); _bufWrapped[y] = false; Bump(y); }
                break;
            case 1:
                for (var x = 0; x <= Math.Min(_x, Cols - 1); x++) _buf[_y][x] = Cell.Blank;
                Bump(_y);
                for (var y = 0; y < _y; y++) { Array.Fill(_buf[y], Cell.Blank); _bufWrapped[y] = false; Bump(y); }
                break;
            default:
                for (var y = 0; y < Rows; y++)
                {
                    Array.Fill(_buf[y], Cell.Blank);
                    _bufWrapped[y] = false;
                    Bump(y);
                }
                // ED3：连回滚区一起清（xterm / WT 的 `\x1b[3J`）。
                if (!_altOn) ClearScrollback();
                break;
        }
    }

    private void ApplySgr(List<int> ps)
    {
        if (ps.Count == 0) { _fg = -1; _bg = -1; _attr = Attr.None; return; }
        for (var i = 0; i < ps.Count; i++)
        {
            switch (ps[i])
            {
                case 0: _fg = -1; _bg = -1; _attr = Attr.None; break;
                case 1: _attr |= Attr.Bold; break;
                case 2: _attr |= Attr.Dim; break;
                case 3: _attr |= Attr.Italic; break;
                case 4: _attr |= Attr.Underline; break;
                case 7: _attr |= Attr.Reverse; break;
                case 8: _attr |= Attr.Hidden; break;
                case 9: _attr |= Attr.Strike; break;
                case 21: _attr |= Attr.Underline; break;   // 双下划线：样式层按粗下划线呈现
                case 22: _attr &= ~(Attr.Bold | Attr.Dim); break;
                case 23: _attr &= ~Attr.Italic; break;
                case 24: _attr &= ~Attr.Underline; break;
                case 25: break;                              // 关闭慢闪：无逐格闪烁
                case 27: _attr &= ~Attr.Reverse; break;
                case 28: _attr &= ~Attr.Hidden; break;
                case 29: _attr &= ~Attr.Strike; break;
                case 53: _attr |= Attr.Overline; break;
                case 55: _attr &= ~Attr.Overline; break;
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
            if (clearOnly)
            {
                foreach (var row in _alt) Array.Fill(row, Cell.Blank);
                Array.Clear(_altWrapped);
            }
            _buf = _alt;
            _bufWrapped = _altWrapped;
            _bufVer = _altVer;
            _altOn = true;
            _x = _y = 0;
        }
        else
        {
            _buf = _main;
            _bufWrapped = _mainWrapped;
            _bufVer = _mainVer;
            _altOn = false;
            RestoreCursor();
        }
        _top = 0;
        _bottom = Rows - 1;
        _wrapNext = false;
        BumpAll();
    }

    private void ScrollUp(int n)
    {
        var fullScreen = _top == 0 && _bottom == Rows - 1 && !_altOn;
        for (var k = 0; k < n; k++)
        {
            // 只有「主屏整屏上滚」才进历史；DECSTBM 区内滚动与 alternate screen 都不算。
            // 滚出的是滚动区顶行（区内滚动时不是屏首行）。
            if (fullScreen) AddScrollRow(_buf[_top]);
            else Recycle(_buf[_top]);

            for (var y = _top; y < _bottom; y++)
            {
                _buf[y] = _buf[y + 1];
                _bufWrapped[y] = _bufWrapped[y + 1];
                // 版本随内容移动：屏上第 y 行现在是原第 y+1 行，绝对流位置的渲染缓存仍然有效。
                _bufVer[y] = _bufVer[y + 1];
            }
            _buf[_bottom] = RentBlank(Cols);
            _bufWrapped[_bottom] = false;
            _bufVer[_bottom]++;
            _epoch++;
        }
        _scrollSerial++;
    }

    private void ScrollDown(int n)
    {
        for (var k = 0; k < n; k++)
        {
            Recycle(_buf[_bottom]);
            for (var y = _bottom; y > _top; y--)
            {
                _buf[y] = _buf[y - 1];
                _bufWrapped[y] = _bufWrapped[y - 1];
                _bufVer[y] = _bufVer[y - 1];
            }
            _buf[_top] = RentBlank(Cols);
            _bufWrapped[_top] = false;
            _bufVer[_top]++;
            _epoch++;
        }
        _scrollSerial++;
    }

    /// <summary>
    /// OSC 解析：入口在 <c>ESC</c>（即 <c>ESC ]</c> 的第一个字节），返回终止符之后的位置。
    /// 认：标题（0/2）、cwd（7、ConEmu 9;9）、超链接（8）、剪贴板（52）、shell 集成标记（133）。
    /// 找不到 BEL / ST 时把整段尾部留给下一块。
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
        // 允许不带分号的 OSC（如 ESC ] 104 ST 全量复位调色板）。
        var semi = body.IndexOf(';');
        var code = semi < 0 ? body.Trim() : body[..semi];
        var payload = semi < 0 ? "" : body[(semi + 1)..];
        if (code.Length == 0) return;
        switch (code)
        {
            case "0":
            case "2":
                SetTitle(AnsiText.Strip(payload).Trim());
                break;
            case "7":
                if (TryFileUriPath(payload, out var dir7)) SetWorkingDirectory(dir7);
                break;
            case "8":
                HandleHyperlink(payload);
                break;
            case "9":
                // ConEmu 约定：9;9;<路径>；其它 9;n 是通知，忽略。
                if (payload.StartsWith("9;", StringComparison.Ordinal))
                    SetWorkingDirectory(payload[2..].Trim());
                break;
            case "52":
                HandleClipboard(payload);
                break;
            case "4":
                HandlePaletteSet(payload);
                break;
            case "104":
                HandlePaletteReset(payload);
                break;
            case "10":
                HandleDefaultColor(payload, foreground: true);
                break;
            case "11":
                HandleDefaultColor(payload, foreground: false);
                break;
            case "133":
                if (payload.Length > 0) PromptMark?.Invoke(payload[0], _y);
                break;
            case "633":
                // VS Code shell integration：C = 命令已执行（等同 133 的 B），P 是属性。
                if (payload.StartsWith("P;Cwd=", StringComparison.Ordinal))
                    SetWorkingDirectory(payload[6..].Trim('"'));
                else if (payload.Length > 0)
                    PromptMark?.Invoke(payload[0] == 'C' ? 'B' : payload[0], _y);
                break;
            case "1337":
                if (payload.StartsWith("SetMark", StringComparison.Ordinal)) PromptMark?.Invoke('M', _y);
                break;
        }
    }

    private void HandleHyperlink(string payload)
    {
        // 8;params;uri —— uri 为空表示结束当前链接。
        var sep = payload.IndexOf(';');
        var uri = sep >= 0 ? payload[(sep + 1)..] : "";
        if (uri.Length == 0) { _currentLink = 0; return; }
        // B1-3 / S-10：OSC 8 只接受长度受限的 http/https 链接，非法不入表。
        if (!TerminalOscPolicy.IsAllowedLinkUri(uri)) { _currentLink = 0; return; }
        if (!_linkIds.TryGetValue(uri, out var id))
        {
            if (_links.Count >= TerminalOscPolicy.MaxLinks) { _currentLink = 0; return; }
            id = _links.Count;
            _links.Add(uri);
            _linkIds[uri] = id;
        }
        _currentLink = id;
    }

    private void HandleClipboard(string payload)
    {
        // 52;<selection>;<base64>；空 base64 是「读取请求」，本终端不回应。
        var sep = payload.IndexOf(';');
        if (sep < 0) return;
        var selection = payload[..sep].Trim();
        var b64 = payload[(sep + 1)..].Trim();
        // B1-3 / S-10：默认关闭（TerminalOscPolicy.ClipboardWriteEnabled=false）；选择子白名单、
        // 超长 / 畸形 base64 一律丢弃，读请求不回应。
        if (!TerminalOscPolicy.TryDecodeClipboardWrite(selection, b64, out var text)) return;
        ClipboardWrite?.Invoke(text);
    }

    /// <summary>超链接 URI（无则空串）。</summary>
    public string LinkOf(int id) => id > 0 && id < _links.Count ? _links[id] : "";

    /// <summary>OSC 4：<c>idx;spec</c> 若干对；spec 为 <c>?</c> 时回包当前值。</summary>
    private void HandlePaletteSet(string payload)
    {
        var parts = payload.Split(';');
        for (var i = 0; i + 1 < parts.Length; i += 2)
        {
            if (!int.TryParse(parts[i].Trim(), out var idx) || idx is < 0 or > 255) continue;
            var spec = parts[i + 1].Trim();
            if (spec == "?")
            {
                var (r, g, b) = PaletteAt(idx);
                OscResponse?.Invoke($"\x1b]4;{idx};{RgbSpec(r, g, b)}\x1b\\");
                continue;
            }
            if (!TryParseColor(spec, out var rgb)) continue;
            _paletteOverrides[idx] = rgb;
            BumpAll();
            ColorsChanged?.Invoke();
        }
    }

    /// <summary>OSC 104：带索引只复位这些项，空负载复位全部。</summary>
    private void HandlePaletteReset(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            if (_paletteOverrides.Count == 0) return;
            _paletteOverrides.Clear();
            BumpAll();
            ColorsChanged?.Invoke();
            return;
        }
        var changed = false;
        foreach (var part in payload.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            if (int.TryParse(part.Trim(), out var idx)) changed |= _paletteOverrides.Remove(idx);
        }
        if (changed) BumpAll();
        if (changed) ColorsChanged?.Invoke();
    }

    /// <summary>OSC 10/11：设置或查询默认前景 / 背景。</summary>
    private void HandleDefaultColor(string payload, bool foreground)
    {
        var spec = payload.Trim();
        if (spec == "?")
        {
            if ((foreground ? DefaultForeground : DefaultBackground) is { } current)
                OscResponse?.Invoke($"\x1b]{(foreground ? 10 : 11)};{RgbSpec(current.R, current.G, current.B)}\x1b\\");
            return;
        }
        if (!TryParseColor(spec, out var color)) return;
        if (foreground) DefaultForeground = color;
        else DefaultBackground = color;
        BumpAll();
        ColorsChanged?.Invoke();
    }

    private static string RgbSpec(byte r, byte g, byte b) =>
        $"rgb:{r * 257:X4}/{g * 257:X4}/{b * 257:X4}";

    /// <summary>X11 颜色规格：<c>rgb:R/G/B</c>（1–4 位十六进制）或 <c>#RGB</c> / <c>#RRGGBB</c>。</summary>
    internal static bool TryParseColor(string spec, out (byte R, byte G, byte B) rgb)
    {
        rgb = default;
        if (spec.StartsWith("rgb:", StringComparison.OrdinalIgnoreCase))
        {
            var parts = spec[4..].Split('/');
            if (parts.Length != 3) return false;
            if (!ushort.TryParse(parts[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r) ||
                !ushort.TryParse(parts[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g) ||
                !ushort.TryParse(parts[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
                return false;
            rgb = (To8(r), To8(g), To8(b));
            return true;
        }
        if (spec.StartsWith('#'))
        {
            var hex = spec[1..];
            if (hex.Length == 3 &&
                byte.TryParse(hex.AsSpan(0, 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r3) &&
                byte.TryParse(hex.AsSpan(1, 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g3) &&
                byte.TryParse(hex.AsSpan(2, 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b3))
            {
                rgb = ((byte)(r3 * 17), (byte)(g3 * 17), (byte)(b3 * 17));
                return true;
            }
            if (hex.Length == 6 &&
                byte.TryParse(hex.AsSpan(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r6) &&
                byte.TryParse(hex.AsSpan(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g6) &&
                byte.TryParse(hex.AsSpan(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b6))
            {
                rgb = (r6, g6, b6);
                return true;
            }
        }
        return false;
    }

    private static byte To8(ushort value) => value > 255 ? (byte)Math.Clamp(value / 257, 0, 255) : (byte)value;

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

    // ================= 字符宽度 =================

    /// <summary>
    /// 列宽（Unicode 11 口径的近似表）：0 = 组合字符 / 变体选择符 / ZWJ，2 = East Asian Wide/Fullwidth
    /// 与常见 emoji，其余 1。表按区间判定，不依赖 ICU。
    /// </summary>
    public static int RuneWidth(int cp)
    {
        if (cp == 0) return 0;
        if (cp < 32 || (cp >= 0x7F && cp < 0xA0)) return 0;
        if (cp < 0x300) return Ambiguous(cp) ? 2 : 1;
        if (IsZeroWidth(cp)) return 0;
        // Unicode 6 的宽度表里 emoji 还是窄字符（R9 的 unicodeVersion 兼容开关）。
        if (cp >= 0x1F000 && TerminalSettings.UnicodeVersion < 9) return 1;
        if (IsWide(cp)) return 2;
        return Ambiguous(cp) ? 2 : 1;
    }

    /// <summary>East Asian Ambiguous（R9）：只在 <c>ambiguousIsWide</c> 打开时算双宽。</summary>
    private static bool Ambiguous(int cp)
    {
        if (!TerminalSettings.AmbiguousIsWide) return false;
        return cp is >= 0x00A1 and <= 0x00FF or >= 0x0391 and <= 0x03C9 or >= 0x0401 and <= 0x0451
            or >= 0x2010 and <= 0x201F or >= 0x2030 and <= 0x205E or >= 0x2100 and <= 0x21FF
            or >= 0x2200 and <= 0x22FF or >= 0x2460 and <= 0x24FF or >= 0x2500 and <= 0x259F
            or >= 0x25A0 and <= 0x25FF or >= 0x2600 and <= 0x26FF or >= 0x2700 and <= 0x27BF
            or >= 0x3000 and <= 0x303E or >= 0xFF01 and <= 0xFF60 or >= 0xFFE0 and <= 0xFFE6;
    }

    /// <summary>光标默认形状（R5）：用户设置打底，DECSCUSR 之后仍可覆盖。</summary>
    private static VtCursorShape BaseCursorShape()
    {
        var blink = TerminalSettings.CursorBlink;
        return TerminalSettings.CursorStyle switch
        {
            "bar" or "bar-outline" => blink ? VtCursorShape.BarBlink : VtCursorShape.Bar,
            "underline" or "underline-outline" => blink ? VtCursorShape.UnderlineBlink : VtCursorShape.Underline,
            _ => blink ? VtCursorShape.BlockBlink : VtCursorShape.Block,
        };
    }

    public static int RuneWidth(char ch) => RuneWidth((int)ch);

    private static bool IsZeroWidth(int cp) =>
        cp is >= 0x0300 and <= 0x036F or >= 0x0483 and <= 0x0489 or >= 0x0591 and <= 0x05BD
            or >= 0x0610 and <= 0x061A or >= 0x064B and <= 0x065F
            or >= 0x06D6 and <= 0x06DC or >= 0x0711 and <= 0x0711 or >= 0x0730 and <= 0x074A
            or >= 0x07A6 and <= 0x07B0 or >= 0x0816 and <= 0x082D or >= 0x0859 and <= 0x085B
            or >= 0x08E3 and <= 0x0902 or >= 0x093A and <= 0x093A or >= 0x093C and <= 0x093C
            or >= 0x0941 and <= 0x0948 or >= 0x094D and <= 0x094D or >= 0x0951 and <= 0x0957
            or >= 0x0962 and <= 0x0963 or >= 0x0981 and <= 0x0981 or >= 0x09BC and <= 0x09BC
            or >= 0x09C1 and <= 0x09C4 or >= 0x09CD and <= 0x09CD or >= 0x0A01 and <= 0x0A02
            or >= 0x0A3C and <= 0x0A3C or >= 0x0A41 and <= 0x0A42 or >= 0x0A47 and <= 0x0A48
            or >= 0x0A4B and <= 0x0A4D or >= 0x0A70 and <= 0x0A71 or >= 0x0B01 and <= 0x0B01
            or >= 0x0B3C and <= 0x0B3C or >= 0x0B3F and <= 0x0B3F or >= 0x0B41 and <= 0x0B44
            or >= 0x0B4D and <= 0x0B4D or >= 0x0BCD and <= 0x0BCD or >= 0x0C3E and <= 0x0C40
            or >= 0x0C46 and <= 0x0C48 or >= 0x0C4A and <= 0x0C4D or >= 0x0DCA and <= 0x0DCA
            or >= 0x0E31 and <= 0x0E31 or >= 0x0E34 and <= 0x0E3A or >= 0x0E47 and <= 0x0E4E
            or >= 0x0EB1 and <= 0x0EB1 or >= 0x0EB4 and <= 0x0EBC or >= 0x0EC8 and <= 0x0ECD
            or >= 0x0F71 and <= 0x0F84 or >= 0x0F86 and <= 0x0F87 or >= 0x0F8D and <= 0x0FBC
            or >= 0x102B and <= 0x103E or >= 0x1056 and <= 0x1059 or >= 0x135D and <= 0x135F
            or >= 0x1712 and <= 0x1714 or >= 0x1732 and <= 0x1734 or >= 0x1752 and <= 0x1753
            or >= 0x1772 and <= 0x1773 or >= 0x17B4 and <= 0x17D3 or >= 0x180B and <= 0x180D
            or >= 0x18A9 and <= 0x18A9 or >= 0x1920 and <= 0x192B or >= 0x1930 and <= 0x193B
            or >= 0x1A17 and <= 0x1A1B or >= 0x1AB0 and <= 0x1AFF or >= 0x1B00 and <= 0x1B04
            or >= 0x1B34 and <= 0x1B44 or >= 0x1B6B and <= 0x1B73 or >= 0x1DC0 and <= 0x1DFF
            or >= 0x200B and <= 0x200F or >= 0x202A and <= 0x202E or >= 0x2060 and <= 0x2064
            or >= 0x20D0 and <= 0x20F0 or >= 0x2CEF and <= 0x2CF1 or >= 0x2D7F and <= 0x2D7F
            or >= 0x302A and <= 0x302F or >= 0x3099 and <= 0x309A or >= 0xA66F and <= 0xA672
            or >= 0xA674 and <= 0xA67D or >= 0xA69E and <= 0xA69F or >= 0xA6F0 and <= 0xA6F1
            or >= 0xA802 and <= 0xA802 or >= 0xA806 and <= 0xA806 or >= 0xA80B and <= 0xA80B
            or >= 0xA825 and <= 0xA826 or >= 0xFB1E and <= 0xFB1E or >= 0xFE00 and <= 0xFE0F
            or >= 0xFE20 and <= 0xFE2F or >= 0xFEFF and <= 0xFEFF
            or >= 0x101FD and <= 0x101FD or >= 0x1D165 and <= 0x1D169 or >= 0x1D16D and <= 0x1D182
            or >= 0x1D185 and <= 0x1D18B or >= 0x1D1AA and <= 0x1D1AD or >= 0x1D242 and <= 0x1D244
            or >= 0xE0100 and <= 0xE01EF;

    private static bool IsWide(int cp) =>
        cp is >= 0x1100 and <= 0x115F or >= 0x2E80 and <= 0x303E or >= 0x3041 and <= 0x33FF
            or >= 0x3400 and <= 0x4DBF or >= 0x4E00 and <= 0x9FFF or >= 0xA000 and <= 0xA4CF
            or >= 0xA960 and <= 0xA97F or >= 0xAC00 and <= 0xD7A3 or >= 0xF900 and <= 0xFAFF
            or >= 0xFE10 and <= 0xFE19 or >= 0xFE30 and <= 0xFE6F or >= 0xFF00 and <= 0xFF60
            or >= 0xFFE0 and <= 0xFFE6 or >= 0x16FE0 and <= 0x16FE4 or >= 0x17000 and <= 0x18AFF
            or >= 0x1B000 and <= 0x1B12F or >= 0x1F004 and <= 0x1F004 or >= 0x1F0CF and <= 0x1F0CF
            or >= 0x1F18E and <= 0x1F18E or >= 0x1F191 and <= 0x1F19A or >= 0x1F200 and <= 0x1F320
            or >= 0x1F32D and <= 0x1F335 or >= 0x1F337 and <= 0x1F37C or >= 0x1F37E and <= 0x1F393
            or >= 0x1F3A0 and <= 0x1F3CA or >= 0x1F3CF and <= 0x1F3D3 or >= 0x1F3E0 and <= 0x1F3F0
            or >= 0x1F3F4 and <= 0x1F3F4 or >= 0x1F3F8 and <= 0x1F43E or >= 0x1F440 and <= 0x1F440
            or >= 0x1F442 and <= 0x1F4FC or >= 0x1F4FF and <= 0x1F53D or >= 0x1F54B and <= 0x1F54E
            or >= 0x1F550 and <= 0x1F567 or >= 0x1F57A and <= 0x1F57A or >= 0x1F595 and <= 0x1F596
            or >= 0x1F5A4 and <= 0x1F5A4 or >= 0x1F5FB and <= 0x1F64F or >= 0x1F680 and <= 0x1F6C5
            or >= 0x1F6CC and <= 0x1F6CC or >= 0x1F6D0 and <= 0x1F6D2 or >= 0x1F6D5 and <= 0x1F6D7
            or >= 0x1F6EB and <= 0x1F6EC or >= 0x1F6F4 and <= 0x1F6FC or >= 0x1F7E0 and <= 0x1F7EB
            or >= 0x1F90C and <= 0x1F93A or >= 0x1F93C and <= 0x1F945 or >= 0x1F947 and <= 0x1F9FF
            or >= 0x1FA70 and <= 0x1FAFF or >= 0x20000 and <= 0x2FFFD or >= 0x30000 and <= 0x3FFFD;

    // ================= 渲染 =================

    /// <summary>
    /// 一行的同色分段。Fg/Bg 为屏幕编码（-1 默认 / 0-255 调色板 / 0x01000000|RGB）。
    /// <see cref="Cols"/> 是这段文本在网格里占的列数（双宽字符 2、组合字符 0），供光标/选区定位。
    /// </summary>
    public readonly record struct Seg(
        string Text, int Fg, int Bg, bool Bold, bool Underline = false, bool Italic = false,
        bool Strike = false, bool Hidden = false, bool Overline = false, int Link = 0, int Cols = 0);

    public List<List<Seg>> Render()
    {
        var rows = new List<List<Seg>>(Rows);
        for (var y = 0; y < Rows; y++) rows.Add(RenderRow(y));
        return rows;
    }

    /// <summary>屏上第 <paramref name="y"/> 行（0 基）。</summary>
    public List<Seg> RenderRow(int y)
    {
        y = Math.Clamp(y, 0, Rows - 1);
        return RenderCells(_buf[y]);
    }

    /// <summary>回滚历史中的一行（索引 0 = 最早）。</summary>
    public List<Seg> RenderScrollbackRow(int index)
    {
        if (index < 0 || index >= ScrollbackCount) return [];
        var row = _scrollRows[_scrollHead + index];
        return RenderCells(row.Cells, row.Used);
    }

    private static List<Seg> RenderCells(Cell[] cells, int used = -1)
    {
        var segs = new List<Seg>();
        var sb = new StringBuilder();
        var n = used < 0 || used > cells.Length ? cells.Length : used;
        var cols = 0;
        int gFg = -2, gBg = -2, gLink = -1;
        var gBold = false;
        var gUnder = false;
        var gItalic = false;
        var gStrike = false;
        var gHidden = false;
        var gOver = false;

        void Flush()
        {
            if (sb.Length == 0) return;
            segs.Add(new Seg(sb.ToString(), gFg, gBg, gBold, gUnder, gItalic, gStrike, gHidden, gOver, gLink, cols));
            sb.Clear();
            cols = 0;
        }

        for (var x = 0; x < n; x++)
        {
            var c = cells[x];
            if ((c.Flags & F_CONT) != 0) continue;         // 续格不占字形
            var rev = (c.Attr & Attr.Reverse) != 0;
            var fg = rev ? c.Bg : c.Fg;
            var bg = rev ? c.Fg : c.Bg;
            var bold = (c.Attr & Attr.Bold) != 0;
            var under = (c.Attr & Attr.Underline) != 0;
            var italic = (c.Attr & Attr.Italic) != 0;
            var strike = (c.Attr & Attr.Strike) != 0;
            var hidden = (c.Attr & Attr.Hidden) != 0;
            var over = (c.Attr & Attr.Overline) != 0;
            if (!SameStyle(fg, bg, bold, under, italic, strike, hidden, over, c.Link,
                    gFg, gBg, gBold, gUnder, gItalic, gStrike, gHidden, gOver, gLink))
            {
                Flush();
                gFg = fg; gBg = bg; gBold = bold; gUnder = under; gItalic = italic;
                gStrike = strike; gHidden = hidden; gOver = over; gLink = c.Link;
            }
            sb.Append(c.Ch);
            if (c.Extra is not null) sb.Append(c.Extra);
            cols += (c.Flags & F_WIDE) != 0 ? 2 : 1;
        }
        Flush();
        return segs;
    }

    private static bool SameStyle(
        int fg, int bg, bool bold, bool under, bool italic, bool strike, bool hidden, bool over, int link,
        int gFg, int gBg, bool gBold, bool gUnder, bool gItalic, bool gStrike, bool gHidden, bool gOver, int gLink) =>
        fg == gFg && bg == gBg && bold == gBold && under == gUnder && italic == gItalic &&
        strike == gStrike && hidden == gHidden && over == gOver && link == gLink;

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
    [
        (0, 0, 0), (128, 0, 0), (0, 128, 0), (128, 128, 0),
        (0, 0, 128), (128, 0, 128), (0, 128, 128), (192, 192, 192),
        (128, 128, 128), (255, 0, 0), (0, 255, 0), (255, 255, 0),
        (0, 128, 255), (255, 0, 255), (0, 255, 255), (255, 255, 255),
    ];
}

