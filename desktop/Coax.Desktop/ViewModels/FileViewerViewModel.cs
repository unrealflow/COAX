using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Coax.Desktop.Controls;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;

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
    public ViewerLine(int lineNo, IReadOnlyList<CodeToken> tokens, string source = "")
    {
        LineNo = lineNo;
        Tokens = tokens;
        Source = source;
    }

    public int LineNo { get; }

    public IReadOnlyList<CodeToken> Tokens { get; }

    /// <summary>原始行文本：查找直接按它匹配，免去每次按键拼接 token。</summary>
    public string Source { get; }

    /// <summary>命中查找词（Ctrl+F）；行级布尔驱动行底色，不改写高亮片段。</summary>
    [ObservableProperty]
    private bool _isMatch;

    /// <summary>文件引用跳转的目标行（行底色高亮，滚动由视图完成）。</summary>
    [ObservableProperty]
    private bool _isTarget;
}

public enum PreviewKind { Empty, Loading, Text, Markdown, Image }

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

    /// <summary>已分词的文本行（切回页签直接复用，只有首次打开或磁盘变更后才重算）。</summary>
    public List<ViewerLine>? CachedLines { get; set; }

    /// <summary>已读入的 Markdown 正文；与 <see cref="CachedLines"/> 互斥。</summary>
    public string? CachedMarkdown { get; set; }

    /// <summary>以 YAML 形状展示的 JSON 文件原始正文；复制整份内容时仍给出磁盘原文。</summary>
    public string? CachedRawText { get; set; }

    /// <summary>缓存对应的文件长度与写入时间；磁盘变更时据此失效。</summary>
    public long CachedLength { get; set; }

    public DateTime CachedWriteTime { get; set; }

    /// <summary>缓存正文的字符数估算：页签组按它做总预算，超出时丢弃非活动页签的缓存。</summary>
    public long CachedChars { get; set; }

    public void Invalidate()
    {
        CachedLines = null;
        CachedMarkdown = null;
        CachedRawText = null;
        CachedChars = 0;
        CachedLength = 0;
        CachedWriteTime = default;
    }

    public string Tooltip => IsDirty ? Path + " (changed on disk)" : Path;
}

/// <summary>
/// 文件查看器（对标 ZCode Code Viewer）：路径面包屑 + 行号 + 轻量语法高亮，
/// Markdown 走 MarkdownBlock 渲染，图片走 Bitmap 预览。
/// </summary>
public partial class FileViewerViewModel : ObservableObject, IPaneFreezable
{
    // D4: an inactive workspace only marks the pending reload; unfreezing replays it once.
    private bool _frozen;
    private string? _deferredReloadPath;

    public bool IsFrozen
    {
        get => _frozen;
        set
        {
            if (_frozen == value) return;
            _frozen = value;
            if (value || _deferredReloadPath is not { } path) return;
            _deferredReloadPath = null;
            if (!string.Equals(_watchedPath, path, StringComparison.OrdinalIgnoreCase)) return;
            var keepFind = FindText;
            if (ActiveTab is { } tab) tab.IsDirty = true;
            LoadFile(path);
            if (keepFind.Length > 0) FindText = keepFind;
        }
    }

    /// <summary>PF1: detach the file watcher and drop preview buffers; tabs reopen lazily.</summary>
    public void ReleaseResources()
    {
        DetachWatcher();
        ClearPreviewBitmap();
        if (ActiveTab is { } tab) tab.IsDirty = true;
        Lines.Clear();
    }
    private readonly IUiDispatcher _ui;
    private readonly IClipboardService _clipboard;
    // 各语言关键字（按需扩充）。
    private static readonly HashSet<string> CsKeywords = new(StringComparer.Ordinal)
    {
        "public","private","protected","internal","static","class","struct","interface","enum",
        "void","int","string","bool","var","new","return","if","else","for","foreach","while",
        "switch","case","break","continue","using","namespace","async","await","Task","override",
        "readonly","const","sealed","abstract","partial","this","base","true","false","null",
        "get","set","try","catch","finally","throw","delegate","event","ref","out","in","where",
        "is","as","typeof","nameof","default","record","init","required","lock","yield","params",
    };
    private static readonly HashSet<string> TsKeywords = new(StringComparer.Ordinal)
    {
        "interface","type","enum","const","let","var","function","return","if","else","for",
        "while","switch","case","break","continue","import","export","from","default","extends",
        "implements","new","class","this","true","false","null","undefined","async","await",
        "try","catch","finally","throw","typeof","instanceof","yield","in","of","readonly",
        "public","private","protected","static","abstract","override","get","set","namespace",
    };
    private static readonly HashSet<string> JsonKeywords = new(StringComparer.Ordinal)
    {
        "true", "false", "null",
    };
    private static readonly HashSet<string> PythonKeywords = new(StringComparer.Ordinal)
    {
        "def","class","return","import","from","if","elif","else","for","while","try","except",
        "finally","with","as","lambda","not","and","or","is","in","None","True","False","pass",
        "async","await","yield","global","nonlocal","raise","assert","del","continue","break",
    };
    private static readonly HashSet<string> ShellKeywords = new(StringComparer.Ordinal)
    {
        "if","then","else","fi","for","while","do","done","function","return","local","export",
        "case","esac","in","select","until","time",
    };

    public FileViewerViewModel(string root, IUiDispatcher? ui = null, IClipboardService? clipboard = null)
    {
        Root = root;
        _ui = ui ?? UiDefaults.Ui;
        _clipboard = clipboard ?? UiDefaults.CopyPaste;
        Breadcrumbs = [];
        _ui = ui ?? UiDefaults.Ui;
    }

    public string Root { get; }

    /// <summary>页签组缓存正文总量上限（字符，约 24 MB UTF-16）：多开大文件不能无边界堆积。</summary>
    private const long MaxTabCacheChars = 12_000_000;

    private long _tabCacheChars;

    public ObservableCollection<CrumbItem> Breadcrumbs { get; }

    /// <summary>当前可见的行；整体替换而不是逐行追加，上万行时只触发一次集合变更。</summary>
    [ObservableProperty]
    private ObservableCollection<ViewerLine> _lines = [];

    /// <summary>大文件后台分词期间的状态文案。</summary>
    [ObservableProperty]
    private string _loadingText = "Parsing file…";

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

    /// <summary>读盘时检测到的编码（BOM 优先，其次 UTF-8 严格校验，最后 GB18030）。</summary>
    [ObservableProperty]
    private string _encodingLabel = "";

    [ObservableProperty]
    private UiImage? _previewBitmap;

    [ObservableProperty]
    private string? _errorText;

    public bool ShowEmpty => Kind == PreviewKind.Empty;

    public bool ShowLoading => Kind == PreviewKind.Loading;

    public bool ShowText => Kind == PreviewKind.Text;

    public bool ShowMarkdown => Kind == PreviewKind.Markdown;

    public bool ShowImage => Kind == PreviewKind.Image;

    // Kind 是唯一状态源，Show* 是派生属性：不在 OnKindChanged 里补发通知的话，
    // Open 成功后查看器永远停在空态（面包屑有值、正文不渲染），表现为「点击没反应」。
    partial void OnKindChanged(PreviewKind value)
    {
        OnPropertyChanged(nameof(ShowEmpty));
        OnPropertyChanged(nameof(ShowLoading));
        OnPropertyChanged(nameof(ShowText));
        OnPropertyChanged(nameof(ShowMarkdown));
        OnPropertyChanged(nameof(ShowImage));
    }

    // IsVisible 需要 bool：绑字符串在 UI 框架里静默失效（错误提示永不出现）。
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
        _loadGeneration++;
        DetachWatcher();
        ClearPreviewBitmap();
        Kind = PreviewKind.Empty;
        FilePath = "";
        ErrorText = null;
        EncodingLabel = "";
        FindOpen = false;
        FindText = "";
        _targetStartLine = null;
        _targetEndLine = null;
        _targetColumn = null;
        Lines = [];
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

    public string MatchText => MatchCount == 0 ? "0 matches" : $"{MatchCursor}/{MatchCount}";

    /// <summary>查找结果对应的输入；与 FindText 不一致表示防抖还没落定。</summary>
    private string _findQuery = "";

    /// <summary>命中行下标：RefreshFind 扫一次留下，FindNext 直接复用。</summary>
    private List<int> _findHits = [];

    /// <summary>命中索引所属的行集合：切页签/重载后旧下标会指到别的行，必须整表复位。</summary>
    private ObservableCollection<ViewerLine>? _findLines;

    private System.Threading.Timer? _findTimer;

    /// <summary>输入防抖：连打时只在停顿后扫一次，避免每个键都在 UI 线程全量遍历行。</summary>
    private const int FindDebounceMs = 140;

    partial void OnFindTextChanged(string value)
    {
        if (value.Length == 0)
        {
            CancelPendingFind();
            RefreshFind();
            return;
        }
        var generation = ++_findGeneration;
        _findTimer?.Dispose();
        _findTimer = new System.Threading.Timer(_ => _ui.Post(() =>
        {
            if (generation != _findGeneration) return;
            RefreshFind();
        }), null, FindDebounceMs, System.Threading.Timeout.Infinite);
    }

    private int _findGeneration;

    private void CancelPendingFind()
    {
        _findGeneration++;
        _findTimer?.Dispose();
        _findTimer = null;
    }

    partial void OnMatchCountChanged(int value) => OnPropertyChanged(nameof(MatchText));

    partial void OnMatchCursorChanged(int value) => OnPropertyChanged(nameof(MatchText));

    private void RefreshFind()
    {
        var needle = FindText ?? "";
        // 先灭上一轮命中的行：输入变长后命中集会收缩，只在扫描里置位会留下旧行不灭灯。
        // 行集合被整体换掉（切页签 / 重载）时旧下标指向的是别的行，只能整表复位。
        if (ReferenceEquals(_findLines, Lines))
        {
            foreach (var index in _findHits)
            {
                if (index < Lines.Count) Lines[index].IsMatch = false;
            }
        }
        else
        {
            foreach (var line in Lines) line.IsMatch = false;
            _findLines = Lines;
        }
        var hits = new List<int>();
        if (needle.Length > 0)
        {
            for (var i = 0; i < Lines.Count; i++)
            {
                if (!Lines[i].Source.Contains(needle, StringComparison.OrdinalIgnoreCase)) continue;
                hits.Add(i);
                Lines[i].IsMatch = true;
            }
        }
        _findHits = hits;
        _findQuery = needle;
        MatchCount = hits.Count;
        MatchCursor = hits.Count == 0 ? 0 : Math.Min(Math.Max(MatchCursor, 1), hits.Count);
    }

    /// <summary>下一个/上一个命中行；返回行下标（0 基），无命中返回 -1。</summary>
    public int FindNext(int direction = 1)
    {
        // 刚输入就按 Next / Enter：防抖还没落定时先同步算一次，避免按到上一轮的结果。
        if (!string.Equals(_findQuery, FindText ?? "", StringComparison.Ordinal))
        {
            CancelPendingFind();
            RefreshFind();
        }
        if (_findHits.Count == 0) return -1;
        var cursor = Math.Clamp(MatchCursor, 1, _findHits.Count);
        var next = direction >= 0
            ? cursor % _findHits.Count
            : (cursor - 2 + _findHits.Count) % _findHits.Count;
        MatchCursor = next + 1;
        return _findHits[next];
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

    /// <summary>载入代号：切页签 / 再打开时旧的后台分词结果据此丢弃。</summary>
    private int _loadGeneration;

    private void AttachWatcher(string fullPath)
    {
        DetachWatcher();
        // SSH 远端文件无法用本机 FileSystemWatcher 监听；远端模式按打开时快照显示。
        if (RemoteFs.IsRemote) return;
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
            _ui.Post(() =>
            {
                if (!string.Equals(_watchedPath, path, StringComparison.OrdinalIgnoreCase)) return;
                if (_frozen)
                {
                    _deferredReloadPath = path;
                    return;
                }
                if (!File.Exists(path))
                {
                    ErrorText = "File was deleted: " + path;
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

    /// <summary>复制路径类菜单项：交给宿主带重试写剪贴板并可弹失败提示；没有订阅方（单测）时直写。</summary>
    public event Action<string, string>? ClipboardTextRequested;

    private void CopyText(string text, string label)
    {
        if (text.Length == 0) return;
        if (ClipboardTextRequested is { } handler) handler(text, label);
        else _ = _clipboard.SetTextAsync(text);
    }

    /// <summary>页签激活（点击页签 / 打开 / 关闭后接替）：宿主据此在文件树里定位。</summary>
    public event Action<string>? TabActivated;

    /// <summary>文件引用跳转：文本行已就位后请求视图滚动到该行（0 基）。</summary>
    public event Action<int>? ScrollToLineRequested;

    /// <summary>「在文件树中定位」菜单项：宿主展开文件面板并选中。</summary>
    public event Action<string>? RevealInTreeRequested;

    /// <summary>
    /// 「添加到对话」：把当前预览的文件作为引用插到输入卡光标处（dsh 0.2.3-alpha.1
    /// 「支持将侧栏会话、指定文件作为引用添加到对话草稿」）。事件只报路径，插引用仍是宿主的活。
    /// </summary>
    public event Action<string>? AddToChatRequested;

    [RelayCommand]
    public void RequestAddToChat(EditorTab? tab)
    {
        var target = tab ?? ActiveTab;
        if (target is not null) AddToChatRequested?.Invoke(target.Path);
    }

    [ObservableProperty]
    private EditorTab? _activeTab;

    /// <summary>打开文件：已有页签则激活，否则新建页签后载入。</summary>
    public void Open(string path)
    {
        _targetStartLine = null;
        _targetEndLine = null;
        _targetColumn = null;
        OpenCore(path);
    }

    /// <summary>
    /// 打开到指定行（1 起算，<paramref name="endLine"/> 为闭区间）。文本文件载入后滚动到目标行
    /// 并加行底色；Markdown / 图片只打开不选行。行号来自 <see cref="Coax.Acp.FileRefParser"/>。
    /// </summary>
    public void OpenAt(string path, int? startLine, int? endLine = null, int? column = null)
    {
        _targetStartLine = startLine is > 0 ? startLine : null;
        _targetEndLine = endLine is > 0 ? endLine : null;
        _targetColumn = column is > 0 ? column : null;
        OpenCore(path);
    }

    private void OpenCore(string path)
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
        Opened?.Invoke(full);
    }

    private int? _targetStartLine;
    private int? _targetEndLine;
    private int? _targetColumn;

    /// <summary>文件被打开（树 / 工具行 / Ctrl+P 共用）：宿主据此更新「最近打开」。</summary>
    public event Action<string>? Opened;

    private void ActivateTab(EditorTab tab)
    {
        // 切页签即作废上一份后台分词，避免旧结果盖到新页签的视图上。
        _loadGeneration++;
        foreach (var other in Tabs) other.IsActive = ReferenceEquals(other, tab);
        ActiveTab = tab;
        TabActivated?.Invoke(tab.Path);
        tab.IsDirty = false;
        if (TryRestoreTab(tab)) return;
        LoadFile(tab.Path);
    }

    /// <summary>页签已有与磁盘一致的缓存时直接换回视图，避免重读 + 重新分词 + 重建控件。</summary>
    private bool TryRestoreTab(EditorTab tab)
    {
        if (tab.CachedLines is null && tab.CachedMarkdown is null) return false;
        try
        {
            long cachedLength;
            DateTime cachedWrite;
            if (RemoteFs.IsRemote)
            {
                var st = RemoteFs.Stat(tab.Path);
                cachedLength = st.Exists ? st.Length : -1;
                cachedWrite = st.Exists ? new DateTime(st.LastWriteUtcTicks, DateTimeKind.Utc) : default;
                if (!st.Exists || cachedLength != tab.CachedLength || cachedWrite != tab.CachedWriteTime)
                {
                    _tabCacheChars -= tab.CachedChars;
                    tab.Invalidate();
                    return false;
                }
            }
            else
            {
                var info = new FileInfo(tab.Path);
                if (!info.Exists || info.Length != tab.CachedLength || info.LastWriteTimeUtc != tab.CachedWriteTime)
                {
                    _tabCacheChars -= tab.CachedChars;
                    tab.Invalidate();
                    return false;
                }
            }
        }
        catch
        {
            _tabCacheChars -= tab.CachedChars;
            tab.Invalidate();
            return false;
        }

        FilePath = tab.Path;
        FileName = tab.Name;
        ErrorText = null;
        EncodingLabel = "";
        BuildBreadcrumbs(FilePath);
        AttachWatcher(FilePath);
        if (tab.CachedMarkdown is { } markdown)
        {
            ClearPreviewBitmap();
            MarkdownText = markdown;
            MarkdownBasePath = Path.GetDirectoryName(FilePath) ?? Root;
            Kind = PreviewKind.Markdown;
        }
        else
        {
            ClearPreviewBitmap();
            Lines = new ObservableCollection<ViewerLine>(tab.CachedLines!);
            Kind = PreviewKind.Text;
            RefreshFind();
            ApplyTargetLines();
        }
        return true;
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
        _tabCacheChars -= tab.CachedChars;
        tab.Invalidate();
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
        foreach (var tab in Tabs) tab.Invalidate();
        _tabCacheChars = 0;
        Tabs.Clear();
        OnPropertyChanged(nameof(HasTabs));
        CloseCore();
    }

    /// <summary>关闭其他页签，保留 keep 并激活它。</summary>
    public void CloseOtherTabs(EditorTab? keep)
    {
        if (keep is null) return;
        foreach (var tab in Tabs.Where(t => !ReferenceEquals(t, keep)).ToList())
        {
            _tabCacheChars -= tab.CachedChars;
            tab.Invalidate();
            Tabs.Remove(tab);
        }
        OnPropertyChanged(nameof(HasTabs));
        ActivateTab(keep);
    }

    /// <summary>关闭 anchor 右侧的页签；活动页签被关掉时回到 anchor。</summary>
    public void CloseTabsToRight(EditorTab? anchor)
    {
        if (anchor is null) return;
        var index = Tabs.IndexOf(anchor);
        if (index < 0) return;
        var activeRemoved = false;
        for (var i = Tabs.Count - 1; i > index; i--)
        {
            var tab = Tabs[i];
            if (ReferenceEquals(tab, ActiveTab)) activeRemoved = true;
            _tabCacheChars -= tab.CachedChars;
            tab.Invalidate();
            Tabs.RemoveAt(i);
        }
        OnPropertyChanged(nameof(HasTabs));
        if (Tabs.Count == 0) CloseCore();
        else if (activeRemoved) ActivateTab(anchor);
    }

    public void CopyPathOf(EditorTab? tab)
    {
        if (tab is not null) CopyText(tab.Path, "path");
    }

    public void CopyRelativePathOf(EditorTab? tab)
    {
        if (tab is null) return;
        CopyText(Path.GetRelativePath(Root, tab.Path), "relative path");
    }

    public void CopyNameOf(EditorTab? tab)
    {
        if (tab is not null) CopyText(tab.Name, "file name");
    }

    /// <summary>「已复制」提示（按钮旁短暂显示，1.8 s 后自清）。</summary>
    [ObservableProperty]
    private string _copiedNotice = "";

    public bool HasCopiedNotice => CopiedNotice.Length > 0;

    partial void OnCopiedNoticeChanged(string value) => OnPropertyChanged(nameof(HasCopiedNotice));

    /// <summary>
    /// 一键复制整份预览正文（dsh 0.3.0-alpha.1 的 CodeMirror 预览「一键复制」）。
    /// 优先用页签缓存，缓存被预算丢掉时临时读盘；图片 / 空页签没有可复制的正文。
    /// </summary>
    [RelayCommand]
    public void CopyContent(EditorTab? tab)
    {
        tab ??= ActiveTab;
        if (tab is null) return;
        string? text = tab.CachedRawText ?? tab.CachedMarkdown;
        if (text is null && tab.CachedLines is { Count: > 0 } lines)
            text = string.Join("\n", lines.Select(line => line.Source));
        if (text is null)
        {
            try
            {
                if (RemoteFs.IsRemote)
                {
                    if (RemoteFs.FileExists(tab.Path)) text = RemoteFs.ReadAllText(tab.Path);
                }
                else if (File.Exists(tab.Path)) text = File.ReadAllText(tab.Path);
            }
            catch (Exception ex)
            {
                ErrorText = "Read failed: " + ex.Message;
                return;
            }
        }
        if (string.IsNullOrEmpty(text)) return;
        CopyText(text, "file text");
        CopiedNotice = $"Copied {tab.Name} ({text.Length} chars)";
        _ = Task.Delay(1800).ContinueWith(_ => _ui.Post(() =>
        {
            if (CopiedNotice.StartsWith("Copied " + tab.Name, StringComparison.Ordinal)) CopiedNotice = "";
        }));
    }

    public void RevealInExplorerOf(EditorTab? tab)
    {
        if (tab is null || RemoteFs.IsRemote || !File.Exists(tab.Path)) return;
        Process.Start(new ProcessStartInfo("explorer.exe", "/select, \"" + tab.Path + "\"")
        {
            UseShellExecute = true,
        });
    }

    public void RequestRevealInTree(EditorTab? tab)
    {
        if (tab is not null) RevealInTreeRequested?.Invoke(tab.Path);
    }

    /// <summary>Ctrl+Tab / Ctrl+Shift+Tab：在页签组里循环。</summary>
    public void CycleTab(int delta)
    {
        if (Tabs.Count < 2 || ActiveTab is null) return;
        var index = Tabs.IndexOf(ActiveTab);
        if (index < 0) index = 0;
        ActivateTab(Tabs[(index + delta + Tabs.Count) % Tabs.Count]);
    }

    /// <summary>
    /// 载入单个文件：按扩展名路由到文本高亮 / Markdown / 图片预览。
    /// 读盘、图片解码与分词都在后台线程；UI 线程只切状态、替换集合，代际号丢弃过期结果。
    /// </summary>
    private async void LoadFile(string path)
    {
        ErrorText = null;
        try
        {
            if (!RemoteFs.FileExists(path))
            {
                ErrorText = "File not found:\n" + path;
                Kind = PreviewKind.Empty;
                return;
            }

            _loadGeneration++;
            var generation = _loadGeneration;
            var full = Path.GetFullPath(path);
            FilePath = full;
            FileName = Path.GetFileName(full);
            BuildBreadcrumbs(full);
            AttachWatcher(full);
            var ext = Path.GetExtension(full).ToLowerInvariant();
            var imageExts = new[] { ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".ico" };
            if (imageExts.Contains(ext))
            {
                // 按视口宽度解码（宿主回填 SetImageViewport），不为看一张图把原图整张解进内存。
                LoadingText = "Decoding image…";
                Kind = PreviewKind.Loading;
                var bitmap = await Task.Run(() => DecodeImage(full)).ConfigureAwait(true);
                if (generation != _loadGeneration)
                {
                    bitmap?.Dispose();
                    return;
                }
                ClearPreviewBitmap();
                PreviewBitmap = bitmap;
                if (bitmap is null)
                {
                    ErrorText = "Image decode failed:\n" + full;
                    Kind = PreviewKind.Empty;
                }
                else
                {
                    Kind = PreviewKind.Image;
                }
                return;
            }
            long length;
            DateTime writeTime;
            if (RemoteFs.IsRemote)
            {
                var st = RemoteFs.Stat(full);
                length = st.Exists ? st.Length : 0;
                writeTime = st.Exists ? new DateTime(st.LastWriteUtcTicks, DateTimeKind.Utc) : default;
            }
            else
            {
                var info = new FileInfo(full);
                length = info.Exists ? info.Length : 0;
                writeTime = info.Exists ? info.LastWriteTimeUtc : default;
            }
            var tab = TabFor(full);

            // 文本预览上限：整篇读盘 + Replace/Split 分词会在托管堆上留好几份文本；
            // 不设上限时打开几百 MB 的日志会把进程顶到 GB 级（GC 提交上限 176 MB 时直接 OOM）。
            if (length > MaxTextPreviewBytes)
            {
                ErrorText = $"File too large ({length / (1024.0 * 1024.0):0.0} MiB), over the " +
                            $"{MaxTextPreviewBytes / (1024 * 1024)} MiB preview limit.";
                Kind = PreviewKind.Empty;
                return;
            }

            if (ext is ".md" or ".markdown")
            {
                LoadingText = $"Reading {FileName}…";
                Kind = PreviewKind.Loading;
                var (markdown, encoding, isBinary) =
                    await Task.Run(() => ReadText(full)).ConfigureAwait(true);
                if (generation != _loadGeneration) return;
                if (isBinary)
                {
                    ShowBinary(full);
                    return;
                }
                EncodingLabel = LabelOf(encoding);
                ClearPreviewBitmap();
                MarkdownText = markdown;
                MarkdownBasePath = Path.GetDirectoryName(full) ?? Root;
                Kind = PreviewKind.Markdown;
                if (tab is not null)
                {
                    CacheMarkdown(tab, markdown, length, writeTime);
                }
                return;
            }

            // 先给「正在读取」的反馈，再读盘：大文件读盘不再冻结帧。
            LoadingText = $"Reading {FileName}…";
            Kind = PreviewKind.Loading;
            var (text, detectedEncoding, binary) = await Task.Run(() => ReadText(full)).ConfigureAwait(true);
            if (generation != _loadGeneration) return;
            if (binary)
            {
                ShowBinary(full);
                return;
            }
            EncodingLabel = LabelOf(detectedEncoding);
            // >2 MiB 的文本只按纯文本展示，不再跑语法高亮（大文件高亮是最贵的一段）。
            var lang = text.Length > HighlightLimit ? PlainLang : KindOf(full);
            var jsonView = lang == "json";
            // 分词一律放后台：几十 KB 的语法高亮也可能占住 UI 线程十几毫秒。
            // 小文件不切「正在解析」文案，避免一次多余的占位闪烁。
            if (text.Length > InlineTokenLimit)
            {
                LoadingText = $"{FileName}: {text.Length / 1024} KB, parsing…";
                Kind = PreviewKind.Loading;
            }

            var token = generation;
            _ = Task.Run(() =>
            {
                List<ViewerLine> lines;
                string? rawText = null;
                try
                {
                    // JSON 复用 JsonTree 的 YAML 形状行模型（与工具详情共用）；解析失败或超出预算时回退普通分词。
                    if (jsonView && TryBuildJsonLines(text, out var jsonLines))
                    {
                        lines = jsonLines;
                        rawText = text;
                    }
                    else
                    {
                        lines = Tokenize(text, lang);
                    }
                }
                catch (Exception ex)
                {
                    _ui.Post(() =>
                    {
                        if (token != _loadGeneration) return;
                        ErrorText = "Parse failed:\n" + ex.Message;
                        Kind = PreviewKind.Empty;
                    });
                    return;
                }

                _ui.Post(() =>
                {
                    if (token != _loadGeneration)
                    {
                        // 视图已切走，但页签还在：结果留在缓存里供切回时复用。
                        if (tab is not null && Tabs.Contains(tab)) CacheLines(tab, lines, length, writeTime, rawText);
                        return;
                    }
                    ApplyLines(lines, tab, length, writeTime, rawText);
                });
            });
        }
        catch (Exception ex)
        {
            ClearPreviewBitmap();
            ErrorText = "Open failed:\n" + ex.Message;
            Kind = PreviewKind.Empty;
        }
    }

    /// <summary>图片预览的解码宽度（像素）：宿主按视口 × 渲染缩放回填，缺省 1440。</summary>
    private int _imagePixelWidth = 1440;

    /// <summary>宿主在图片视口尺寸变化时回填；下一次打开按这个宽度降采样解码。</summary>
    public void SetImageViewport(double dipWidth, double renderScale)
    {
        if (!double.IsFinite(dipWidth) || dipWidth <= 0) return;
        if (!double.IsFinite(renderScale) || renderScale <= 0) renderScale = 1.0;
        // 预览按视口降采样；上限 1600 像素，4K 屏也只为这一张图付 1600 宽的位图。
        var pixels = (int)Math.Round(Math.Clamp(dipWidth, 160, 1600) * renderScale);
        if (pixels >= 160) _imagePixelWidth = pixels;
    }

    /// <summary>按视口宽度降采样解码；失败返回 null，由调用方落到错误空态。</summary>
    private UiImage? DecodeImage(string path)
    {
        if (RemoteFs.IsRemote)
        {
            var bytes = RemoteFs.ReadAllBytesOrNull(path);
            return bytes is null ? null : UiImageLoader.LoadHighQualityBytes(bytes, _imagePixelWidth);
        }
        return UiImageLoader.LoadHighQuality(path, _imagePixelWidth);
    }

    /// <summary>超过此长度的文本转到后台分词，避免打开大文件时卡住 UI 线程。</summary>
    // UI 线程同步分词的阈值。256 KiB 时一屏打开仍会吃掉 30–60 ms；压到 32 KiB
    // （实测最坏约 5 ms）后，更大的文本一律走后台分词，打开文件不再掉帧。
    private const int InlineTokenLimit = 32 * 1024;

    /// <summary>超过此长度的文本只按纯文本展示，不再跑语法高亮（2 MiB 是首屏时延的分水岭）。</summary>
    private const int HighlightLimit = 2 * 1024 * 1024;

    /// <summary>文本预览上限：更大的文件只给提示，不整篇读进内存。</summary>
    private const long MaxTextPreviewBytes = 8L * 1024 * 1024;

    /// <summary>无高亮的语言标记：<see cref="Scan"/> 见到它直接返回整行一个 Plain 片段。</summary>
    private const string PlainLang = "plain";

    private void ApplyLines(List<ViewerLine> lines, EditorTab? tab, long length, DateTime writeTime,
        string? rawText = null)
    {
        ClearPreviewBitmap();
        Lines = new ObservableCollection<ViewerLine>(lines);
        Kind = PreviewKind.Text;
        RefreshFind();
        if (tab is not null) CacheLines(tab, lines, length, writeTime, rawText);
        ApplyTargetLines();
    }

    /// <summary>把 <see cref="OpenAt"/> 的目标行落到当前行集合：行底色 + 请求视图滚动。</summary>
    private void ApplyTargetLines()
    {
        if (_targetStartLine is not { } start || Lines.Count == 0) return;
        var end = Math.Max(start, _targetEndLine ?? start);
        var from = Math.Clamp(start - 1, 0, Lines.Count - 1);
        var to = Math.Clamp(end - 1, 0, Lines.Count - 1);
        for (var i = 0; i < Lines.Count; i++) Lines[i].IsTarget = i >= from && i <= to;
        _targetStartLine = null;
        _targetEndLine = null;
        _targetColumn = null;
        ScrollToLineRequested?.Invoke(from);
    }

    private void CacheLines(EditorTab tab, List<ViewerLine> lines, long length, DateTime writeTime,
        string? rawText = null)
    {
        long chars = rawText?.Length ?? 0;
        foreach (var line in lines) chars += line.Source.Length + (long)line.Tokens.Count * 4;
        SetTabCache(tab, chars);
        tab.CachedLines = lines;
        tab.CachedMarkdown = null;
        tab.CachedRawText = rawText;
        tab.CachedLength = length;
        tab.CachedWriteTime = writeTime;
        TrimTabCaches(tab);
    }

    private void CacheMarkdown(EditorTab tab, string markdown, long length, DateTime writeTime)
    {
        SetTabCache(tab, markdown.Length);
        tab.CachedMarkdown = markdown;
        tab.CachedLines = null;
        tab.CachedRawText = null;
        tab.CachedLength = length;
        tab.CachedWriteTime = writeTime;
        TrimTabCaches(tab);
    }

    private void SetTabCache(EditorTab tab, long chars)
    {
        _tabCacheChars -= tab.CachedChars;
        tab.CachedChars = chars;
        _tabCacheChars += chars;
    }

    /// <summary>超出总预算时丢弃非活动页签的缓存；切回该页签时按磁盘内容重读。</summary>
    private void TrimTabCaches(EditorTab keep)
    {
        if (_tabCacheChars <= MaxTabCacheChars) return;
        foreach (var tab in Tabs)
        {
            if (ReferenceEquals(tab, keep) || ReferenceEquals(tab, ActiveTab)) continue;
            _tabCacheChars -= tab.CachedChars;
            tab.Invalidate();
            if (_tabCacheChars <= MaxTabCacheChars) return;
        }
    }

    /// <summary>文本 / Markdown 顶替图片预览时释放位图（全尺寸解码的大图很占内存）。</summary>
    private void ClearPreviewBitmap()
    {
        PreviewBitmap?.Dispose();
        PreviewBitmap = null;
    }

    private EditorTab? TabFor(string full) =>
        Tabs.FirstOrDefault(t => string.Equals(t.Path, full, StringComparison.OrdinalIgnoreCase));

    private static List<ViewerLine> Tokenize(string text, string lang)
    {
        var lines = new List<ViewerLine>();
        var no = 0;
        foreach (var raw in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            no++;
            lines.Add(new ViewerLine(no, Scan(raw, lang), raw));
        }
        return lines;
    }

    /// <summary>JSON 按已有 JsonTree 的 YAML 形状行模型展开；失败返回 false 交给普通分词回退。</summary>
    private static bool TryBuildJsonLines(string text, out List<ViewerLine> lines)
    {
        lines = [];
        if (!JsonTree.TryBuildLines(text, out var rows)) return false;
        foreach (var row in rows)
        {
            var tokens = new List<CodeToken>(row.Count);
            var source = new StringBuilder();
            foreach (var segment in row)
            {
                if (segment.Text.Length == 0) continue;
                source.Append(segment.Text);
                tokens.Add(new CodeToken(segment.Text, JsonTokenKind(segment.Class)));
            }
            lines.Add(new ViewerLine(lines.Count + 1, tokens, source.ToString()));
        }
        return lines.Count > 0;
    }

    private static TokenKind JsonTokenKind(string? segmentClass) => segmentClass switch
    {
        "tokKeyword" => TokenKind.Keyword,
        "tokString" => TokenKind.String,
        "tokComment" => TokenKind.Comment,
        "tokNumber" => TokenKind.Number,
        "tokSymbol" => TokenKind.Symbol,
        _ => TokenKind.Plain,
    };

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

    /// <summary>读盘并按检测到的编码解码（GB18030 / UTF-16 不再整段变成 U+FFFD）。</summary>
    private static (string Text, string Encoding, bool IsBinary) ReadText(string fullPath)
    {
        var text = ChatACP.WorkerServer.Core.Text.TextCodec.ReadOrNull(fullPath, out var encoding, out var binary);
        // 测试 / 终端日志里带 ANSI 颜色与清行序列：查看器是纯文本视图，控制序列会显示成
        // 「[1m[30m」这类噪声，按显示文本剥掉（磁盘内容不动）。
        return (ChatACP.WorkerServer.Core.Text.AnsiText.Strip(text), encoding, binary);
    }

    /// <summary>编码名的展示写法（面包屑右侧的编码角标）。</summary>
    private static string LabelOf(string encoding) => encoding switch
    {
        "utf-8-bom" => "UTF-8 BOM",
        "gb18030" => "GB18030",
        "utf-16le" => "UTF-16 LE",
        "utf-16be" => "UTF-16 BE",
        "binary" => "Binary",
        _ => "UTF-8",
    };

    /// <summary>二进制文件不渲染（避免把 NUL 与编码噪声铺满面板），只给文件名与停止原因。</summary>
    private void ShowBinary(string fullPath)
    {
        ClearPreviewBitmap();
        EncodingLabel = "Binary";
        ErrorText = "Not a text file; preview stopped: " + fullPath;
        Kind = PreviewKind.Empty;
    }

    /// <summary>按扩展名推断语言键；Diff 面板与代码块着色共用（<c>txt</c> = 只做通用 token）。</summary>
    public static string LanguageOf(string path) => KindOf(path);

    private static string KindOf(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".cs" => "cs",
            ".ts" or ".tsx" or ".js" or ".jsx" or ".mjs" => "ts",
            ".json" or ".jsonc" or ".json5" => "json",
            ".xml" or ".axaml" or ".xaml" or ".html" or ".csproj" or ".slnx" or ".sln" or ".props" or ".targets" => "xml",
            ".py" => "py",
            ".ps1" or ".sh" or ".bat" or ".cmd" => "sh",
            _ => "txt",
        };
    }

    private static readonly Regex RxXmlComment = new("<!--.*$", RegexOptions.Compiled);
    private static readonly Regex RxHashComment = new("#.*$", RegexOptions.Compiled);
    private static readonly Regex RxSlashComment = new("//.*$", RegexOptions.Compiled);
    private static readonly Regex RxQuoted = new("\"(?:[^\"\\\\]|\\\\.)*\"|'(?:[^'\\\\]|\\\\.)*'", RegexOptions.Compiled);
    private static readonly Regex RxNumber = new("\\b\\d[\\d_]*(?:\\.\\d+)?[fFdDmMuUlL]?\\b", RegexOptions.Compiled);
    private static readonly Regex RxIdentifier = new("[A-Za-z_$][A-Za-z0-9_$]*", RegexOptions.Compiled);

    private readonly record struct ScanHit(int Start, int End, TokenKind Kind, int Order);

    [ThreadStatic] private static List<ScanHit>? _scanHits;
    [ThreadStatic] private static List<CodeToken>? _scanTokens;

    private static readonly Comparison<ScanHit> ScanHitComparison = static (a, b) =>
    {
        var start = a.Start.CompareTo(b.Start);
        if (start != 0) return start;
        var length = (b.End - b.Start).CompareTo(a.End - a.Start);
        return length != 0 ? length : a.Order.CompareTo(b.Order);
    };

    private static void AddScanMatches(List<ScanHit> hits, ref int order, Regex rx, ReadOnlySpan<char> line,
        TokenKind kind)
    {
        foreach (var match in rx.EnumerateMatches(line))
            hits.Add(new ScanHit(match.Index, match.Index + match.Length, kind, order++));
    }

    /// <summary>可复用缓冲的逐行高亮：清空 <paramref name="tokens"/> 后写入本行片段。</summary>
    public static void ScanInto(ReadOnlySpan<char> line, string lang, List<CodeToken> tokens)
    {
        tokens.Clear();
        if (lang == PlainLang)
        {
            if (line.Length > 0) tokens.Add(new CodeToken(line.ToString(), TokenKind.Plain));
            return;
        }
        if (line.Length == 0) return;

        var hits = _scanHits ??= new List<ScanHit>();
        hits.Clear();
        var order = 0;
        if (lang == "xml")
        {
            AddScanMatches(hits, ref order, RxXmlComment, line, TokenKind.Comment);
            AddScanMatches(hits, ref order, RxQuoted, line, TokenKind.String);
        }
        else if (lang == "py" || lang == "sh")
        {
            AddScanMatches(hits, ref order, RxHashComment, line, TokenKind.Comment);
            AddScanMatches(hits, ref order, RxQuoted, line, TokenKind.String);
        }
        else
        {
            AddScanMatches(hits, ref order, RxSlashComment, line, TokenKind.Comment);
            AddScanMatches(hits, ref order, RxQuoted, line, TokenKind.String);
        }
        AddScanMatches(hits, ref order, RxNumber, line, TokenKind.Number);

        var keywords = lang switch
        {
            "cs" => CsKeywords,
            "ts" => TsKeywords,
            "json" => JsonKeywords,
            "py" => PythonKeywords,
            "sh" => ShellKeywords,
            _ => null,
        };
        if (keywords is not null)
        {
            var lookup = keywords.GetAlternateLookup<ReadOnlySpan<char>>();
            foreach (var match in RxIdentifier.EnumerateMatches(line))
            {
                if (lookup.Contains(line.Slice(match.Index, match.Length)))
                    hits.Add(new ScanHit(match.Index, match.Index + match.Length, TokenKind.Keyword, order++));
            }
        }

        if (hits.Count == 0)
        {
            tokens.Add(new CodeToken(line.ToString(), TokenKind.Plain));
            return;
        }
        hits.Sort(ScanHitComparison);
        var cursor = 0;
        foreach (var hit in hits)
        {
            if (hit.Start < cursor) continue;
            if (hit.Start > cursor)
                tokens.Add(new CodeToken(line.Slice(cursor, hit.Start - cursor).ToString(), TokenKind.Plain));
            tokens.Add(new CodeToken(line.Slice(hit.Start, hit.End - hit.Start).ToString(), hit.Kind));
            cursor = hit.End;
            if (cursor == line.Length) break;
        }
        if (cursor < line.Length)
            tokens.Add(new CodeToken(line.Slice(cursor).ToString(), TokenKind.Plain));
    }

    /// <summary>轻量逐行高亮：正则命中（注释/字符串/数字/关键字）按区间合并，其余为 Plain。</summary>
    public static IReadOnlyList<CodeToken> Scan(string line, string lang)
    {
        var tokens = _scanTokens ??= new List<CodeToken>();
        ScanInto(line.AsSpan(), lang, tokens);
        // 调用方会保存返回列表：复制一份，线程缓冲留给下一次扫描。
        return tokens.ToArray();
    }
}