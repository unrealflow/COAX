using System.Collections.Generic;
using System.Collections.Specialized;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>文件树可见行集合的整表替换：一次 Reset、内容未变不发通知、先复位在扫描里置位。</summary>
public sealed class FileTreeRowsTests
{
    [Fact]
    public void ReplaceAll_RaisesSingleResetAndSkipsUnchanged()
    {
        var rows = new FileTreeRows();
        var first = new FileTreeNode("a", "a", isDir: false, depth: 0);
        var second = new FileTreeNode("b", "b", isDir: false, depth: 0);
        var events = new List<NotifyCollectionChangedAction>();
        rows.CollectionChanged += (_, e) => events.Add(e.Action);

        rows.ReplaceAll([first, second]);
        Assert.Equal([NotifyCollectionChangedAction.Reset], events);
        Assert.Equal(2, rows.Count);

        // 同一批同顺序（面包屑定位、折叠已折叠目录）不应让 ItemsControl 重建容器。
        events.Clear();
        rows.ReplaceAll([first, second]);
        Assert.Empty(events);

        rows.ReplaceAll([second, first]);
        Assert.Equal([NotifyCollectionChangedAction.Reset], events);
        Assert.Same(second, rows[0]);
    }
}
