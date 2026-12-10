using System.Collections.Generic;
using System.Linq;

namespace Coax.Desktop.Services;

/// <summary>D1：右栏 pane 树的节点种类。</summary>
public enum PaneNodeKind
{
    Leaf = 0,
    Split = 1,
}

/// <summary>
/// D1：一个页签引用。kind 与 <c>DetailsTabsViewModel</c> 的编号空间一致
/// （0 工作台 / 1 文件 / 2 终端 / 3 检查器 / 4 Agent 运行 / 5 源代码管理）；
/// 终端页签额外带稳定 id，重启后按它从存档恢复。
/// </summary>
public sealed class PaneTabRef
{
    public int Kind { get; set; }

    public string? TerminalId { get; set; }

    public PaneTabRef Clone() => new() { Kind = Kind, TerminalId = TerminalId };
}

/// <summary>
/// D1：右栏 pane 树（对齐 Orca 的 <c>TabGroupLayoutNode</c>：leaf / split）。
/// Leaf 持有组内页签集合与活动下标；Split 持有左右子树与列宽比例。
/// 持久化格式保持扁平字段，旧布局文件缺失时由 <see cref="FromFlatTabs"/> 迁移。
/// </summary>
public sealed class PaneNode
{
    public PaneNodeKind Kind { get; set; }

    public List<PaneTabRef>? Tabs { get; set; }

    public int ActiveIndex { get; set; }

    public PaneNode? First { get; set; }

    public PaneNode? Second { get; set; }

    public double Ratio { get; set; } = 0.5;

    public bool IsLeaf => Kind == PaneNodeKind.Leaf;

    public static PaneNode Leaf(IEnumerable<PaneTabRef> tabs, int active = 0) => new()
    {
        Kind = PaneNodeKind.Leaf,
        Tabs = [..tabs],
        ActiveIndex = active,
    };

    /// <summary>旧布局文件的平铺 kind 列表 → 单 leaf（terminalIds 与 kind==2 的项按顺序对应）。</summary>
    public static PaneNode FromFlatTabs(IEnumerable<int> kinds, IReadOnlyList<string?>? terminalIds, int active)
    {
        var tabs = new List<PaneTabRef>();
        var terminalIndex = 0;
        foreach (var kind in kinds)
        {
            if (kind is < 0 or > LayoutState.MaxDetailsKind) continue;
            string? id = null;
            if (kind == 2 && terminalIds is { Count: > 0 })
                id = terminalIndex < terminalIds.Count ? terminalIds[terminalIndex] : null;
            if (kind == 2) terminalIndex++;
            tabs.Add(new PaneTabRef { Kind = kind, TerminalId = id });
        }
        return Leaf(tabs, Math.Clamp(active, 0, Math.Max(0, tabs.Count - 1)));
    }

    /// <summary>树的叶子（左 → 右）。</summary>
    public IEnumerable<PaneNode> Leaves()
    {
        if (IsLeaf)
        {
            yield return this;
            yield break;
        }
        if (First is not null)
        {
            foreach (var leaf in First.Leaves()) yield return leaf;
        }
        if (Second is not null)
        {
            foreach (var leaf in Second.Leaves()) yield return leaf;
        }
    }

    /// <summary>深拷贝：持久化与还原都不共享节点引用。</summary>
    public PaneNode Clone() => IsLeaf
        ? new PaneNode
        {
            Kind = PaneNodeKind.Leaf,
            Tabs = Tabs?.Select(t => t.Clone()).ToList() ?? [],
            ActiveIndex = ActiveIndex,
        }
        : new PaneNode
        {
            Kind = PaneNodeKind.Split,
            First = First?.Clone(),
            Second = Second?.Clone(),
            Ratio = Ratio,
        };

    /// <summary>读坏布局文件时兜底：单 leaf、页签为空（右栏空态）。</summary>
    public static PaneNode EmptyLeaf() => new() { Kind = PaneNodeKind.Leaf, Tabs = [], ActiveIndex = 0 };
}
