using System;
using System.Reflection;
using Coax.Desktop.Controls;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// Regressions for the 2026-12-18 selection crash: GetSelectedText indexed _entries with stale
/// selection offsets after a MarkdownView released its parsed state (row recycling / detach).
/// </summary>
public sealed class MarkdownSelectionCrashTests
{
    private static void SetField(object target, string name, int value) =>
        target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    private static void InvokePrivate(object target, string name) =>
        target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, null);

    [Fact]
    public void GetSelectedText_IsSafeAfterParsedStateReleased()
    {
        var view = new MarkdownView { Text = "alpha\n\nbeta" };
        view.Rebuild();
        Assert.True(view.BlockCount >= 2, "expected at least two blocks, got " + view.BlockCount);

        SetField(view, "_selAnchorBlock", 0);
        SetField(view, "_selAnchorChar", 1);
        SetField(view, "_selFocusBlock", view.BlockCount - 1);
        SetField(view, "_selFocusChar", 2);
        Assert.True(view.HasSelection);
        Assert.NotEmpty(view.GetSelectedText());

        InvokePrivate(view, "ReleaseParsedState");

        Assert.False(view.HasSelection);
        Assert.Equal("", view.GetSelectedText());
        Assert.Equal("", view.SelectedText);
    }

    [Fact]
    public void GetSelectedText_ClampsSelectionIndicesPastEntryCount()
    {
        var view = new MarkdownView { Text = "alpha\n\nbeta" };
        view.Rebuild();
        var count = view.BlockCount;
        Assert.True(count >= 2);

        SetField(view, "_selAnchorBlock", 0);
        SetField(view, "_selAnchorChar", 1);
        SetField(view, "_selFocusBlock", count + 99);
        SetField(view, "_selFocusChar", 9999);

        Assert.True(view.HasSelection);
        var text = view.GetSelectedText();
        Assert.NotEmpty(text);
        Assert.Contains("lpha", text);
        Assert.Contains("beta", text);
    }
}
