using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Coax.Desktop.ViewModels;

public enum TokenKind { Plain, Keyword, String, Comment, Number, Symbol }

/// <summary>高亮片段（同一行内颜色分段）。</summary>
public sealed record CodeToken(string Text, TokenKind Kind)
{
    public bool IsKeyword => Kind == TokenKind.Keyword;
    public bool IsString => Kind == TokenKind.String;
    public bool IsComment => Kind == TokenKind.Comment;
    public bool IsNumber => Kind == TokenKind.Number;
    public bool IsSymbol => Kind == TokenKind.Symbol;
}

/// <summary>代码查看器的一行：行号 + 高亮片段。</summary>
public partial class ViewerLine : ObservableObject
{
    public ViewerLine(int lineNo, IReadOnlyList<CodeToken> tokens)
    {
        LineNo = lineNo;
        Tokens = tokens;
    }

    public int LineNo { get; }

    public IReadOnlyList<CodeToken> Tokens { get; }

    /// <summary>命中查找词（Ctrl+F）；行级布尔驱动行底色，不改写高亮片段。</summary>
    [ObservableProperty]
    private bool _isMatch;
}

public enum PreviewKind { Empty, Text, Markdown, Image }

/// <summary>面包屑一项（目录段或文件名）。</summary>
public sealed record CrumbItem(string Label, bool IsFile);

/// <summary>编辑器页签（多文件切换）。只读预览没有「未保存」态；<see cref="IsDirty"/> 表示
/// 该文件在打开期间被外部改动过（已自动重载，点开页签后清除）。</summary>
public sealed partial class EditorTab : ObservableObject
{
    public EditorTab(string path)
    {
        Path = path;
        Name = System.IO.Path.GetFileName(path);
    }

    public string Path { get; }

    public string Name { get; }

    [ObservableProperty]
    private bool _isActive;

    [ObservableProperty]
    private bool _isDirty;

    public string Tooltip => IsDirty ? Path + "（磁盘已更新）" : Path;
}

/// <summary>
/// 文件查看器（对标 ZCode Code Viewer）：路径面包屑 + 行号 + 轻量语法高亮，
/// Markdown 走 MarkdownBlock 渲染，图片走 Avalonia Bitmap 预览。
/// </summary>
public partial class FileViewerViewModel : ObservableObject
{
    // 各语言关键字（按需扩充）。
    private static readonly HashSet<string> CsKeywords = new()
    {
        "public","private","protected","internal","static","class","struct","interface","enum",
        "void","int","string","bool","var","new","return","if","else","for","foreach","while",
        "switch","case","break","continue","using","namespace","async","await","Task","override",
        "readonly","const","sealed","abstract","partial","this","base","true","false","null",
        "get","set","try","catch","finally","throw","delegate","event","ref","out","in","where",
        "is","as","typeof","nameof","default","record","init","required","lock","yield","params",
    };
    private static readonly HashSet<string> TsKeywords = new()
    {
        "interface","type","enum","const","let","var","function","return","if","else","for",
        "while","switch","case","break","continue","import","export","from","default","extends",
        "implements","new","class","this","true","false","null","undefined","async","await",
        "try","catch","finally","throw","typeof","instanceof","yield","in","of","readonly",
        "public","private","protected","static","abstract","override","get","set","namespace",
    };
    private static readonly HashSet<string> JsonKeywords = new()
    {
        "true", "false", "null",
    };
    private static readonly HashSet<string> PythonKeywords = new()
    {
        "def","class","return","import","from","if","elif","else","for","while","try","except",
        "finally","with","as","lambda","not","and","or","is","in","None","True","False","pass",
        "async","await","yield","global","nonlocal","raise","assert","del","continue","break",
    };
    private static readonly HashSet<string> ShellKeywords = new()
    {
        "if","then","else","fi","for","while","do","done","function","return","local","export",
        "case","esac","in","select","until","time",
    };

    public FileViewerViewModel(string root)
    {
        Root = root;
        Breadcrumbs = [];
        Lines = [];
    }

    public string Root { get; }

    public ObservableCollection<CrumbItem> Breadcrumbs { get; }

    public ObservableCollection<ViewerLine> Lines { get; }

    [ObservableProperty]
    private PreviewKind _kind;

    [ObservableProperty]
    private string _filePath = "";

    [ObservableProperty]
    private string _fileName = "";

    [ObservableProperty]
    private string _markdownText = "";

    /// <summary>相对图片路径的基准目录（Markdown 文件所在目录）。</summary>
    [ObservableProperty]
    private string _markdownBasePath = "";

    [ObservableProperty]
    private Bitmap? _previewBitmap;

    [ObservableProperty]
    private string? _errorText;

    public bool ShowEmpty => Kind == PreviewKind.Empty;

    public bool ShowText => Kind == PreviewKind.Text;

    public bool ShowMarkdown => Kind == PreviewKind.Markdown;

    public bool ShowImage => Kind == PreviewKind.Image;

    // Kind 是唯一状态源，Show* 是派生属性：不在 OnKindChanged 里补发通知的话，
    // Open 成功后查看器永远停在空态（面包屑有值、正文不渲染），表现为「点击没反应」。
    partial void OnKindChanged(PreviewKind value)
    {
        OnPropertyChanged(nameof(ShowEmpty));
        OnPropertyChanged(nameof(ShowText));
        OnPropertyChanged(nameof(ShowMarkdown));
        OnPropertyChanged(nameof(ShowImage));
    }

    // IsVisible 需要 bool：绑字符串在 Avalonia 里静默失效（错误提示永不出现）。
    public bool HasError => !string.IsNullOrEmpty(ErrorText);

    partial void OnErrorTextChanged(string? value) => OnPropertyChanged(nameof(HasError));

    [RelayCommand]
    private void Close()
    {
        if (ActiveTab is { } active)
        {
            CloseTab(active);
            return;
        }
        CloseAllTabs();
    }

    private void CloseCore()
    {
        DetachWatcher();
        Kind = PreviewKind.Empty;
        FilePath = "";
        ErrorText = null;
        FindOpen = false;
        FindText = "";
        Lines.Clear();
        Breadcrumbs.Clear();
        ActiveTab = null;
    }

    // ── 文件内查找（Ctrl+F）──

    [ObservableProperty]
    private bool _findOpen;

    [ObservableProperty]
    private string _findText = "";

    [ObservableProperty]
    private int _matchCount;

    [ObservableProperty]
    private int _matchCursor;

    public string MatchText => MatchCount == 0 ? "0 处" : $"{MatchCursor}/{MatchCount}";

    partial void OnFindTextChanged(string value) => RefreshFind();

    partial void OnMatchCountChanged(int value) => OnPropertyChanged(nameof(MatchText));

    partial void OnMatchCursorChanged(int value) => OnPropertyChanged(nameof(MatchText));

    private void RefreshFind()
    {
        var needle = FindText ?? "";
        var hits = 0;
        foreach (var line in Lines)
        {
            var hit = needle.Length > 0 &&
                      string.Concat(line.Tokens.Select(t => t.Text))
                          .Contains(needle, StringComparison.OrdinalIgnoreCase);
            line.IsMatch = hit;
            if (hit) hits++;
        }
        MatchCount = hits;
        MatchCursor = hits == 0 ? 0 : Math.Min(Math.Max(MatchCursor, 1), hits);
    }

    /// <summary>下一个/上一个命中行；返回行下标（0 基），无命中返回 -1。</summary>
    public int FindNext(int direction = 1)
    {
        if (MatchCount == 0) return -1;
        var hits = new List<int>();
        for (var i = 0; i < Lines.Count; i++) if (Lines[i].IsMatch) hits.Add(i);
        var cursor = Math.Clamp(MatchCursor, 1, hits.Count);
        var next = direction >= 0
            ? cursor % hits.Count
            : (cursor - 2 + hits.Count) % hits.Count;
        MatchCursor = next + 1;
        return hits[next];
    }

    [RelayCommand]
    private void ToggleFind()
    {
        FindOpen = !FindOpen;
        if (!FindOpen) { FindText = ""; }
    }

    // ── 文件监听（外部改动 → 自动重载）──

    private FileSystemWatcher? _watcher;
    private string? _watchedPath;
    private System.Threading.Timer? _reloadTimer;

    private void AttachWatcher(string fullPath)
    {
        DetachWatcher();
        try
        {
            var dir = Path.GetDirectoryName(fullPath);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
            _watcher = new FileSystemWatcher(dir, Path.GetFileName(fullPath))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size |
                               NotifyFilters.FileName | NotifyFilters.CreationTime,
                EnableRaisingEvents = true,
            };
            _watcher.Changed += OnWatched;
            _watcher.Created += OnWatched;
            _watcher.Renamed += OnWatched;
            _watcher.Deleted += OnWatched;
            _watchedPath = fullPath;
        }
        catch
        {
            // 监听不可用时查看器仍按打开时的快照显示。
        }
    }

    private void OnWatched(object sender, FileSystemEventArgs e)
    {
        // 编辑器保存常触发多次事件：150ms 合并后重载一次。
        _reloadTimer?.Dispose();
        _reloadTimer = new System.Threading.Timer(_ =>
        {
            var path = _watchedPath;
            if (path is null) return;
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (!string.Equals(_watchedPath, path, StringComparison.OrdinalIgnoreCase)) return;
                if (!File.Exists(path))
                {
                    ErrorText = "文件已被删除：" + path;
                    return;
                }
                var keepFind = FindText;
                if (ActiveTab is { } tab) tab.IsDirty = true;
                LoadFile(path);
                if (keepFind.Length > 0) FindText = keepFind;
            });
        }, null, 150, System.Threading.Timeout.Infinite);
    }

    private void DetachWatcher()
    {
        _reloadTimer?.Dispose();
        _reloadTimer = null;
        if (_watcher is not null)
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Dispose();
            _watcher = null;
        }
        _watchedPath = null;
    }

    // ── 页签组（多文件 / 关闭 / 全部关闭 / Ctrl+Tab）──

    public ObservableCollection<EditorTab> Tabs { get; } = [];

    public bool HasTabs => Tabs.Count > 0;

    [ObservableProperty]
    private EditorTab? _activeTab;

    /// <summary>打开文件：已有页签则激活，否则新建页签后载入。</summary>
    public void Open(string path)
    {
        var full = Path.GetFullPath(path);
        var tab = Tabs.FirstOrDefault(t => string.Equals(t.Path, full, StringComparison.OrdinalIgnoreCase));
        if (tab is null)
        {
            tab = new EditorTab(full);
            Tabs.Add(tab);
            OnPropertyChanged(nameof(HasTabs));
        }
        ActivateTab(tab);
    }

    private void ActivateTab(EditorTab tab)
    {
        foreach (var other in Tabs) other.IsActive = ReferenceEquals(other, tab);
        ActiveTab = tab;
        tab.IsDirty = false;
        LoadFile(tab.Path);
    }

    [RelayCommand]
    private void SelectTab(EditorTab? tab)
    {
        if (tab is not null) ActivateTab(tab);
    }

    [RelayCommand]
    private void CloseTab(EditorTab? tab)
    {
        if (tab is null) return;
        var index = Tabs.IndexOf(tab);
        if (index < 0) return;
        Tabs.RemoveAt(index);
        OnPropertyChanged(nameof(HasTabs));
        if (ReferenceEquals(ActiveTab, tab))
        {
            if (Tabs.Count == 0) CloseCore();
            else ActivateTab(Tabs[Math.Min(index, Tabs.Count - 1)]);
        }
    }

    [RelayCommand]
    private void CloseAllTabs()
    {
        Tabs.Clear();
        OnPropertyChanged(nameof(HasTabs));
        CloseCore();
    }

    /// <summary>Ctrl+Tab / Ctrl+Shift+Tab：在页签组里循环。</summary>
    public void CycleTab(int delta)
    {
        if (Tabs.Count < 2 || ActiveTab is null) return;
        var index = Tabs.IndexOf(ActiveTab);
        if (index < 0) index = 0;
        ActivateTab(Tabs[(index + delta + Tabs.Count) % Tabs.Count]);
    }

    /// <summary>载入单个文件：按扩展名路由到文本高亮 / Markdown / 图片预览。</summary>
    private void LoadFile(string path)
    {
        ErrorText = null;
        try
        {
            if (!File.Exists(path))
            {
                ErrorText = "文件不存在：\n" + path;
                Kind = PreviewKind.Empty;
                return;
            }
            FilePath = Path.GetFullPath(path);
            FileName = Path.GetFileName(path);
            BuildBreadcrumbs(FilePath);
            AttachWatcher(FilePath);
            var ext = Path.GetExtension(path).ToLowerInvariant();
            var imageExts = new[] { ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".ico" };
            if (imageExts.Contains(ext))
            {
                var bitmap = new Bitmap(path);
                PreviewBitmap?.Dispose();
                PreviewBitmap = bitmap;
                Kind = PreviewKind.Image;
                return;
            }
            if (ext is ".md" or ".markdown")
            {
                MarkdownText = File.ReadAllText(path);
                MarkdownBasePath = Path.GetDirectoryName(Path.GetFullPath(path)) ?? Root;
                Kind = PreviewKind.Markdown;
                return;
            }
            var text = File.ReadAllText(path);
            var lang = KindOf(path);
            Lines.Clear();
            var no = 0;
            foreach (var raw in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
            {
                no++;
                Lines.Add(new ViewerLine(no, Scan(raw, lang)));
            }
            Kind = PreviewKind.Text;
            RefreshFind();
        }
        catch (Exception ex)
        {
            ErrorText = "打开失败：\n" + ex.Message;
            Kind = PreviewKind.Empty;
        }
    }

    private void BuildBreadcrumbs(string fullPath)
    {
        Breadcrumbs.Clear();
        var dir = Path.GetDirectoryName(fullPath) ?? Root;
        var rel = Path.GetRelativePath(Root, dir);
        if (rel == "." || rel.StartsWith(".."))
        {
            // 根外的文件：直接展示绝对路径各段。
            var drive = Path.GetPathRoot(fullPath)?.TrimEnd('\\') ?? "";
            Breadcrumbs.Add(new CrumbItem(drive, false));
            var segs = dir[drive.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
            foreach (var s in segs) Breadcrumbs.Add(new CrumbItem(s, false));
        }
        else
        {
            var segs = rel.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
            foreach (var s in segs) Breadcrumbs.Add(new CrumbItem(s, false));
        }
        Breadcrumbs.Add(new CrumbItem(FileName, true));
    }

    private static string KindOf(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".cs" => "cs",
            ".ts" or ".tsx" or ".js" or ".jsx" or ".mjs" => "ts",
            ".json" or ".jsonc" => "json",
            ".xml" or ".axaml" or ".xaml" or ".html" or ".csproj" or ".slnx" or ".sln" or ".props" or ".targets" => "xml",
            ".py" => "py",
            ".ps1" or ".sh" or ".bat" or ".cmd" => "sh",
            _ => "txt",
        };
    }

    /// <summary>轻量逐行高亮：正则命中（注释/字符串/数字/关键字）按区间合并，其余为 Plain。</summary>
    public static IReadOnlyList<CodeToken> Scan(string line, string lang)
    {
        var hits = new List<(int Start, int End, TokenKind Kind)>();
        var keywords = lang switch
        {
            "cs" => CsKeywords,
            "ts" => TsKeywords,
            "json" => JsonKeywords,
            "py" => PythonKeywords,
            "sh" => ShellKeywords,
            _ => null,
        };
        var patterns = new List<(Regex Regex, TokenKind Kind)>();

        if (lang == "xml")
        {
            patterns.Add((new Regex("<!--.*$"), TokenKind.Comment));
            patterns.Add((new Regex("\"(?:[^\"\\\\]|\\\\.)*\"|'(?:[^'\\\\]|\\\\.)*'"), TokenKind.String));
        }
        else if (lang == "py" || lang == "sh")
        {
            patterns.Add((new Regex("#.*$"), TokenKind.Comment));
            patterns.Add((new Regex("\"(?:[^\"\\\\]|\\\\.)*\"|'(?:[^'\\\\]|\\\\.)*'"), TokenKind.String));
        }
        else
        {
            patterns.Add((new Regex("//.*$"), TokenKind.Comment));
            patterns.Add((new Regex("\"(?:[^\"\\\\]|\\\\.)*\"|'(?:[^'\\\\]|\\\\.)*'"), TokenKind.String));
        }
        patterns.Add((new Regex("\\b\\d[\\d_]*(?:\\.\\d+)?[fFdDmMuUlL]?\\b"), TokenKind.Number));

        foreach (var (rx, kind) in patterns)
        {
            foreach (Match m in rx.Matches(line)) hits.Add((m.Index, m.Index + m.Length, kind));
        }

        if (keywords is not null)
        {
            foreach (Match m in Regex.Matches(line, "[A-Za-z_$][A-Za-z0-9_$]*"))
            {
                if (keywords.Contains(m.Value)) hits.Add((m.Index, m.Index + m.Length, TokenKind.Keyword));
            }
        }

        if (hits.Count == 0) return line.Length == 0 ? [] : [new CodeToken(line, TokenKind.Plain)];

        var ordered = hits.OrderBy(h => h.Start).ThenByDescending(h => h.End - h.Start).ToList();
        var picked = new List<(int, int, TokenKind)>();
        var lastEnd = 0;
        foreach (var (s, e, k) in ordered)
        {
            if (s < lastEnd) continue;
            picked.Add((s, e, k));
            lastEnd = e;
            if (e == line.Length) break;
        }

        var tokens = new List<CodeToken>();
        var cursor = 0;
        foreach (var (s, e, k) in picked)
        {
            if (s > cursor) tokens.Add(new CodeToken(line[cursor..s], TokenKind.Plain));
            tokens.Add(new CodeToken(line[s..e], k));
            cursor = e;
        }
        if (cursor < line.Length) tokens.Add(new CodeToken(line[cursor..], TokenKind.Plain));
        return tokens;
    }
}