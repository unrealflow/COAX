using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// 右栏底部状态栏的聚合层：持有已注册按钮，按 Alignment 分组、Priority 排序，
/// 过滤掉用户隐藏与当前不可用的项；隐藏状态变化时通知宿主写回布局清单。
/// </summary>
public sealed class StatusBarViewModel : ObservableObject
{
    private readonly List<IStatusBarItem> _items = [];
    private readonly Dictionary<string, int> _order = new(StringComparer.Ordinal);
    private readonly HashSet<string> _hidden = new(StringComparer.Ordinal);
    private bool _restoringHidden;

    /// <summary>隐藏集合发生变化（右键菜单切换时触发；宿主据此写入 coax-layout.json）。</summary>
    public event Action? HiddenChanged;

    /// <summary>已注册的全部按钮（按注册顺序）。</summary>
    public IReadOnlyList<IStatusBarItem> AllItems => _items;

    /// <summary>最终显示在左侧的按钮：高优先级更靠左。</summary>
    public ObservableCollection<IStatusBarItem> LeftItems { get; } = [];

    /// <summary>最终显示在右侧的按钮：高优先级更靠右（集合末尾最贴右缘）。</summary>
    public ObservableCollection<IStatusBarItem> RightItems { get; } = [];

    /// <summary>被右键菜单隐藏的按钮 Id（稳定顺序，供布局清单持久化）。</summary>
    public IReadOnlyList<string> HiddenIds => _hidden.OrderBy(id => id, StringComparer.Ordinal).ToList();

    /// <summary>注册一个状态栏按钮；Id 重复时保留先注册的。</summary>
    public void Register(IStatusBarItem item)
    {
        if (_items.Any(existing => string.Equals(existing.Id, item.Id, StringComparison.Ordinal))) return;
        _order[item.Id] = _items.Count;
        _items.Add(item);
        item.PropertyChanged += OnItemPropertyChanged;
        if (_hidden.Contains(item.Id)) item.IsVisible = false;
        Rebuild();
    }

    /// <summary>移除一个状态栏按钮（后续动态增删按钮用）。</summary>
    public void Unregister(string id)
    {
        var item = _items.FirstOrDefault(existing => string.Equals(existing.Id, id, StringComparison.Ordinal));
        if (item is null) return;
        item.PropertyChanged -= OnItemPropertyChanged;
        _items.Remove(item);
        _order.Remove(id);
        Rebuild();
    }

    /// <summary>右键菜单切换某按钮的显隐。</summary>
    public void ToggleItem(string id)
    {
        var item = _items.FirstOrDefault(existing => string.Equals(existing.Id, id, StringComparison.Ordinal));
        if (item is not null) item.IsVisible = !item.IsVisible;
    }

    /// <summary>按布局清单恢复隐藏集合（启动与切工作区时由宿主调用；幂等）。</summary>
    public void RestoreHidden(IEnumerable<string>? ids)
    {
        var next = new HashSet<string>(StringComparer.Ordinal);
        if (ids is not null)
        {
            foreach (var id in ids)
            {
                if (string.IsNullOrWhiteSpace(id)) continue;
                next.Add(id.Trim());
            }
        }
        if (_hidden.SetEquals(next)) return;
        _restoringHidden = true;
        try
        {
            _hidden.Clear();
            foreach (var id in next) _hidden.Add(id);
            foreach (var item in _items)
            {
                var visible = !_hidden.Contains(item.Id);
                if (item.IsVisible != visible) item.IsVisible = visible;
            }
        }
        finally
        {
            _restoringHidden = false;
        }
        Rebuild();
    }

    private void OnItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not IStatusBarItem item) return;
        if (e.PropertyName == nameof(IStatusBarItem.IsVisible))
        {
            var changed = item.IsVisible ? _hidden.Remove(item.Id) : _hidden.Add(item.Id);
            Rebuild();
            if (changed && !_restoringHidden) HiddenChanged?.Invoke();
            return;
        }
        if (e.PropertyName is nameof(IStatusBarItem.IsAvailable)
            or nameof(IStatusBarItem.Alignment)
            or nameof(IStatusBarItem.Priority))
        {
            Rebuild();
        }
    }

    private void Rebuild()
    {
        var left = _items
            .Where(item => item.IsAvailable && item.IsVisible && item.Alignment == StatusBarAlignment.Left)
            .OrderByDescending(item => item.Priority)
            .ThenBy(item => _order[item.Id])
            .ToList();
        var right = _items
            .Where(item => item.IsAvailable && item.IsVisible && item.Alignment == StatusBarAlignment.Right)
            // 集合从左到右渲染：高优先级排在后面才更贴右缘。
            .OrderBy(item => item.Priority)
            .ThenBy(item => _order[item.Id])
            .ToList();
        Replace(LeftItems, left);
        Replace(RightItems, right);
    }

    private static void Replace(ObservableCollection<IStatusBarItem> target, List<IStatusBarItem> source)
    {
        if (target.SequenceEqual(source)) return;
        target.Clear();
        foreach (var item in source) target.Add(item);
    }
}
