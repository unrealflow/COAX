using System.Collections.ObjectModel;

namespace Coax.Desktop.Services;

/// <summary>
/// 整表替换的行集合：一次 Reset 通知替代逐项 Clear/Add（ItemsControl 不必为每一行走
/// 一遍容器生命周期）；内容未变（同引用同顺序）时连 Reset 都不发，避免空操作重建可见容器。
/// </summary>
public class BulkObservableCollection<T> : ObservableCollection<T>
{
    public void ReplaceAll(IReadOnlyList<T> rows)
    {
        if (SameAs(rows)) return;
        CheckReentrancy();
        Items.Clear();
        if (Items is List<T> list) list.AddRange(rows);
        else foreach (var row in rows) Items.Add(row);
        OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new System.Collections.Specialized.NotifyCollectionChangedEventArgs(
            System.Collections.Specialized.NotifyCollectionChangedAction.Reset));
    }

    private bool SameAs(IReadOnlyList<T> rows)
    {
        if (rows.Count != Count) return false;
        for (var i = 0; i < rows.Count; i++)
        {
            if (!EqualityComparer<T>.Default.Equals(Items[i], rows[i])) return false;
        }
        return true;
    }
}
