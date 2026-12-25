using System.Collections.Generic;
using System.Linq;
using Coax.Desktop.Services;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// X-04：把单一快捷键表（<see cref="ShortcutTable"/>）投影成快捷键浮层的分组行，
/// 与命令面板键位列共用同一份键位定义。
/// </summary>
internal static class ShortcutCatalog
{
    public static IReadOnlyList<ShortcutGroup> Groups { get; } = BuildGroups();

    public static IReadOnlyList<ShortcutRow> Rows { get; } = Groups.SelectMany(group => group.Rows).ToList();

    private static List<ShortcutGroup> BuildGroups()
    {
        var groups = new List<ShortcutGroup>();
        Add(groups, "Global", ShortcutScope.Global);
        Add(groups, "Session & folding", ShortcutScope.Session);
        Add(groups, "Composer", ShortcutScope.Composer);
        Add(groups, "Files & viewer", ShortcutScope.Files, ShortcutScope.Viewer);
        Add(groups, "Terminal", ShortcutScope.Terminal);
        return groups;
    }

    private static void Add(List<ShortcutGroup> groups, string title, params ShortcutScope[] scopes)
    {
        var rows = ShortcutTable.Entries
            .Where(entry => scopes.Contains(entry.Scope))
            .Select(entry => new ShortcutRow(entry.Keys, entry.Action))
            .ToList();
        if (rows.Count > 0) groups.Add(new ShortcutGroup(title, rows));
    }
}
