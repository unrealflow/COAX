using System.Collections.ObjectModel;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// Ctrl+P 快速打开：输入即搜，回车打开；空查询先列最近打开 / agent 读写过的文件。
/// 扫描与排序都在后台线程，UI 只收最终的前 40 条（按键不阻塞）。
/// </summary>
public sealed partial class QuickOpenViewModel : ObservableObject
{
    private readonly Func<string> _root;
    private readonly Action<string> _open;
    private readonly IUiDispatcher _ui;
    private readonly IUiScheduler _scheduler;
    private readonly IUiTimer _debounce;
    private int _version;
    private string _lastQuery = "\u0000";
    private bool _disposed;

    public QuickOpenViewModel(Func<string> root, Action<string> open,
        IUiDispatcher? ui = null, IUiScheduler? scheduler = null)
    {
        _root = root;
        _open = open;
        _ui = ui ?? UiDefaults.Ui;
        _scheduler = scheduler ?? UiDefaults.Scheduler;
        _debounce = _scheduler.Create(TimeSpan.FromMilliseconds(45), RunSearch);
        _debounce.Stop();
    }

    public ObservableCollection<QuickOpenHit> Results { get; } = [];

    [ObservableProperty]
    private bool _isOpen;

    [ObservableProperty]
    private string _query = "";

    [ObservableProperty]
    private int _selectedIndex;

    [ObservableProperty]
    private bool _loading;

    [ObservableProperty]
    private string _statusText = "";

    public bool HasResults => Results.Count > 0;

    public bool IsEmpty => Results.Count == 0 && !Loading;

    public QuickOpenHit? SelectedItem =>
        SelectedIndex >= 0 && SelectedIndex < Results.Count ? Results[SelectedIndex] : null;

    partial void OnQueryChanged(string value)
    {
        if (_disposed) return;
        SelectedIndex = 0;
        _debounce.Stop();
        _debounce.Start();
    }

    partial void OnSelectedIndexChanged(int value) => OnPropertyChanged(nameof(SelectedItem));

    /// <summary>打开面板：立即显示最近文件，索引在后台补齐后自动重搜。</summary>
    public void Open()
    {
        IsOpen = true;
        _lastQuery = "\u0000";
        Results.Clear();
        Query = "";
        SelectedIndex = 0;
        Loading = true;
        StatusText = "Preparing file index…";
        Refresh(cancelDebounce: true);
        var root = _root();
        QuickOpenService.EnsureBuilt(root, () => _ui.Post(() =>
        {
            if (_disposed || !IsOpen) return;
            Loading = false;
            Refresh(cancelDebounce: true);
        }));
    }

    public void Close()
    {
        _debounce.Stop();
        IsOpen = false;
        Results.Clear();
        OnPropertyChanged(nameof(HasResults));
        OnPropertyChanged(nameof(IsEmpty));
    }

    [RelayCommand]
    private void MoveUp()
    {
        if (Results.Count == 0) return;
        SelectedIndex = (SelectedIndex - 1 + Results.Count) % Results.Count;
    }

    [RelayCommand]
    private void MoveDown()
    {
        if (Results.Count == 0) return;
        SelectedIndex = (SelectedIndex + 1) % Results.Count;
    }

    [RelayCommand]
    private void Commit()
    {
        var item = SelectedItem;
        if (item is null) return;
        var path = item.AbsolutePath;
        Close();
        _open(path);
    }

    private void Refresh(bool cancelDebounce)
    {
        if (cancelDebounce) _debounce.Stop();
        RunSearch();
    }

    private void RunSearch()
    {
        var root = _root();
        var query = Query.Trim();
        if (query == _lastQuery && Results.Count > 0) return;
        _lastQuery = query;
        var version = ++_version;
        if (query.Length == 0)
        {
            Apply(QuickOpenService.Search(root, "", 40), version);
            return;
        }
        _ = Task.Run(() =>
        {
            var hits = QuickOpenService.Search(root, query, 40);
            _ui.Post(() => Apply(hits, version));
        });
    }

    private void Apply(IReadOnlyList<QuickOpenHit> hits, int version)
    {
        if (_disposed || version != _version || !IsOpen) return;
        // Results.Clear() 会让 ListBox 把 SelectedIndex 双向写回 -1；先记住再恢复，
        // 否则每次查询刷新后高亮都会消失。
        var keep = SelectedIndex;
        Results.Clear();
        foreach (var hit in hits) Results.Add(hit);
        SelectedIndex = Results.Count == 0 ? -1 : Math.Clamp(keep < 0 ? 0 : keep, 0, Results.Count - 1);
        Loading = false;
        StatusText = Results.Count == 0
            ? (Query.Trim().Length == 0 ? "No recent files; type a file name to search" : "No matching files")
            : Query.Trim().Length == 0
                ? $"Last {Results.Count} files · type a file name to search all"
                : $"{Results.Count} results";
        OnPropertyChanged(nameof(HasResults));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(SelectedItem));
    }

    /// <summary>C-13：视图模型随窗口关闭释放（停掉去抖计时器，阻断在途回调，幂等）。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _version++;
        _debounce.Stop();
        _debounce.Dispose();
    }
}
