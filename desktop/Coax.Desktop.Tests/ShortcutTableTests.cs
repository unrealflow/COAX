using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Avalonia.Input;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// X-04：单一快捷键表（ShortcutTable）与 ShortcutCatalog / 命令面板键位 / OnKeyDown 与
/// FileViewerPanel.OnPanelKeyDown 分支的双向一致性。
/// </summary>
public sealed class ShortcutTableTests
{
    private static string Read(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "desktop", "Coax.Desktop")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!.FullName, Path.Combine(parts)));
    }

    private static string MethodBody(string source, string signature)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, "找不到方法：" + signature);
        start += signature.Length;
        var end = source.IndexOf("\n    private ", start, StringComparison.Ordinal);
        if (end < 0) end = source.IndexOf("\n    internal ", start, StringComparison.Ordinal);
        if (end < 0) end = source.Length;
        return source[start..end];
    }

    [Fact]
    public void Entries_Have_Unique_Ids_And_Complete_Chords()
    {
        var entries = ShortcutTable.Entries;
        Assert.NotEmpty(entries);
        Assert.Equal(entries.Count, entries.Select(entry => entry.Id).Distinct().Count());
        foreach (var entry in entries)
        {
            Assert.False(string.IsNullOrWhiteSpace(entry.Keys), $"{entry.Id} 缺少键位");
            Assert.False(string.IsNullOrWhiteSpace(entry.Action), $"{entry.Id} 缺少动作说明");
            if (entry.DigitRange)
            {
                Assert.Equal(ShortcutId.SwitchSession, entry.Id);
                Assert.Empty(entry.Chords);
            }
            else
            {
                Assert.NotEmpty(entry.Chords);
            }
        }
        Assert.Equal(Enum.GetValues<ShortcutId>().OrderBy(id => id), entries.Select(e => e.Id).OrderBy(id => id));
    }

    [Fact]
    public void Table_Chords_Are_Unique_Per_Scope_And_Is_Matches_Declared_Chords()
    {
        var all = ShortcutTable.Entries
            .Where(entry => !entry.DigitRange)
            .SelectMany(entry => entry.Chords.Select(chord => (entry, chord)))
            .ToList();
        foreach (var group in all.GroupBy(x => (x.entry.Scope, x.chord.Key, x.chord.Modifiers)))
        {
            var ids = group.Select(x => x.entry.Id).Distinct().ToList();
            if (ids.Count > 1)
            {
                // Ctrl+Shift+F 在同键分区：文件树（Files）与终端搜索（Terminal）按焦点决定归属。
                Assert.Equal([ShortcutId.SearchFileTree, ShortcutId.TerminalSearch], ids.OrderBy(id => id));
                Assert.Contains(group, x => x.entry.Scope == ShortcutScope.Files);
                Assert.Contains(group, x => x.entry.Scope == ShortcutScope.Terminal);
            }
        }
        foreach (var entry in ShortcutTable.Entries.Where(e => !e.DigitRange))
        {
            foreach (var chord in entry.Chords)
            {
                Assert.True(ShortcutTable.Is(chord.Key, chord.Modifiers, entry.Id),
                    $"{entry.Id} 未命中 {chord.Key}/{chord.Modifiers}");
                if (!chord.Modifiers.HasFlag(KeyModifiers.Alt))
                    Assert.False(ShortcutTable.Is(chord.Key, chord.Modifiers | KeyModifiers.Alt, entry.Id),
                        $"{entry.Id} 错误命中附加 Alt");
            }
        }
    }

    [Fact]
    public void Session_Digit_Range_Requires_Plain_Control_And_D1_To_D9()
    {
        var ctrl = new KeyEventArgs { Key = Key.D3, KeyModifiers = KeyModifiers.Control };
        Assert.True(ShortcutTable.TrySessionDigit(ctrl, out var index));
        Assert.Equal(2, index);
        Assert.False(ShortcutTable.TrySessionDigit(new KeyEventArgs { Key = Key.D3, KeyModifiers = KeyModifiers.None }, out _));
        Assert.False(ShortcutTable.TrySessionDigit(new KeyEventArgs
        {
            Key = Key.D3,
            KeyModifiers = KeyModifiers.Control | KeyModifiers.Shift,
        }, out _));
        Assert.False(ShortcutTable.TrySessionDigit(new KeyEventArgs { Key = Key.D0, KeyModifiers = KeyModifiers.Control }, out _));
    }

    [Fact]
    public void ShortcutCatalog_Groups_Project_Every_Entry_Once()
    {
        var groups = ShortcutCatalog.Groups;
        Assert.Equal(["Global", "Session & folding", "Composer", "Files & viewer", "Terminal"], groups.Select(g => g.Title).ToArray());
        Assert.All(groups, group => Assert.NotEmpty(group.Rows));
        Assert.Equal(ShortcutTable.Entries.Count, ShortcutCatalog.Rows.Count);
        Assert.Equal(
            ShortcutTable.Entries.Select(entry => (entry.Keys, entry.Action)),
            ShortcutCatalog.Rows.Select(row => (row.Keys, row.Action)));
    }

    [Fact]
    public void Window_Branches_And_Table_Are_Bidirectionally_Consistent()
    {
        var body = MethodBody(Read("desktop", "Coax.Desktop", "Views", "MainWindow.LayoutPersistence.cs"),
            "private void OnKeyDown(object? sender, KeyEventArgs e)");
        var referenced = Regex.Matches(body, @"ShortcutId\.(\w+)")
            .Select(match => Enum.Parse<ShortcutId>(match.Groups[1].Value))
            .ToHashSet();
        var windowEntries = ShortcutTable.Entries.Where(entry => entry.Handler == ShortcutHandler.Window).ToList();

        foreach (var entry in windowEntries)
        {
            if (entry.DigitRange)
                Assert.Contains("TrySessionDigit", body);
            else
                Assert.Contains(entry.Id, referenced);
        }
        var windowIds = windowEntries.Select(entry => entry.Id).ToHashSet();
        Assert.All(referenced, id => Assert.Contains(id, windowIds));
        Assert.DoesNotContain(ShortcutId.ViewerFind, referenced);
        Assert.DoesNotContain(ShortcutId.ViewerCopyAll, referenced);
    }

    [Fact]
    public void Viewer_Branches_And_Table_Are_Bidirectionally_Consistent()
    {
        var body = MethodBody(Read("desktop", "Coax.Desktop", "Views", "FileViewerPanel.axaml.cs"),
            "private void OnPanelKeyDown(object? sender, KeyEventArgs e)");
        var referenced = Regex.Matches(body, @"ShortcutId\.(\w+)")
            .Select(match => Enum.Parse<ShortcutId>(match.Groups[1].Value))
            .ToHashSet();
        var viewerEntries = ShortcutTable.Entries.Where(entry => entry.Handler == ShortcutHandler.Viewer).ToList();
        Assert.Equal(2, viewerEntries.Count);
        Assert.All(viewerEntries, entry => Assert.Contains(entry.Id, referenced));
        var viewerIds = viewerEntries.Select(entry => entry.Id).ToHashSet();
        Assert.All(referenced, id => Assert.Contains(id, viewerIds));
    }

    [Fact]
    public void Command_Palette_Uses_Table_Keys()
    {
        var overlays = Read("desktop", "Coax.Desktop", "ViewModels", "MainWindowViewModel.Overlays.cs");
        foreach (var command in Enum.GetValues<ShortcutCommand>())
        {
            var entries = ShortcutTable.Entries.Where(entry => entry.Command == command).ToList();
            var entry = Assert.Single(entries);
            Assert.Equal(entry.Keys, ShortcutTable.KeysFor(command));
            Assert.False(string.IsNullOrWhiteSpace(ShortcutTable.KeysFor(command)));
            Assert.Contains($"ShortcutTable.KeysFor(ShortcutCommand.{command})", overlays);
        }

        var noKeys = new CommandItem("命令", "说明", "app");
        Assert.Equal("", noKeys.Keys);
        Assert.False(noKeys.HasKeys);
        var withKeys = new CommandItem("新建会话", "清空会话流并重新开始当前会话", "app", ShortcutTable.KeysFor(ShortcutCommand.NewSession));
        Assert.Equal("Ctrl+N", withKeys.Keys);
        Assert.True(withKeys.HasKeys);
    }

    [Fact]
    public void Shortcut_Overlay_And_Palette_Templates_Bind_Grouping_And_Keys()
    {
        var xaml = Read("desktop", "Coax.Desktop", "Views", "MainWindow.axaml");
        Assert.Contains("ItemsSource=\"{Binding ShortcutGroups}\"", xaml);
        Assert.Contains("Text=\"{Binding Keys}\"", xaml);
        Assert.Contains("IsVisible=\"{Binding HasKeys}\"", xaml);
        Assert.DoesNotContain("OnKeyDown", xaml);
    }
}
