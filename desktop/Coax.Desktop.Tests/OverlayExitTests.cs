using System;
using System.IO;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// 浮层进出场（2026-12-30）：<c>OverlayExit</c> 的入场 / 退场行为，以及 <c>MainWindow.axaml</c>
/// 中 11 个浮层根显式 <c>IsVisible="False"</c>（防止装载期整条浮层带参与首帧布局）。
/// </summary>
public sealed class OverlayExitTests
{
    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "desktop", "Coax.Desktop")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    private static string Read(params string[] parts) =>
        File.ReadAllText(Path.Combine(Root(), Path.Combine(parts)));

    [Fact]
    public void Open_Sets_Visible_HitTestable_And_Shown_Class()
    {
        var control = new Border { IsVisible = false, IsHitTestVisible = false };
        OverlayExit.SetIsOpen(control, true);

        Assert.True(control.IsVisible);
        Assert.True(control.IsHitTestVisible);
        Assert.Contains("shown", control.Classes);
    }

    [Fact]
    public void Close_Keeps_Control_Visible_Until_Exit_Timer_When_Motion_Enabled()
    {
        var previous = MotionPolicy.UserOverride;
        try
        {
            MotionPolicy.UserOverride = true;
            var control = new Border();
            OverlayExit.SetIsOpen(control, true);
            OverlayExit.SetIsOpen(control, false);

            Assert.True(control.IsVisible);
            Assert.DoesNotContain("shown", control.Classes);
            Assert.False(control.IsHitTestVisible);
        }
        finally
        {
            MotionPolicy.UserOverride = previous;
        }
    }

    [Fact]
    public void Setting_IsOpen_False_On_Fresh_Control_Does_Not_Trigger_Changed_Handler()
    {
        var control = new Border();
        OverlayExit.SetIsOpen(control, false);

        Assert.True(control.IsVisible);
        Assert.DoesNotContain("shown", control.Classes);
        Assert.True(control.IsHitTestVisible);
    }

    [Fact]
    public void Close_Hides_Immediately_When_Motion_Disabled()
    {
        var previous = MotionPolicy.UserOverride;
        try
        {
            MotionPolicy.UserOverride = false;
            var control = new Border();
            OverlayExit.SetIsOpen(control, true);
            OverlayExit.SetIsOpen(control, false);

            Assert.False(control.IsVisible);
            Assert.DoesNotContain("shown", control.Classes);
        }
        finally
        {
            MotionPolicy.UserOverride = previous;
        }
    }

    [Fact]
    public void MainWindow_Declares_IsVisible_False_On_Every_Overlay_Root()
    {
        var xaml = Read("desktop", "Coax.Desktop", "Views", "MainWindow.axaml");
        var matches = Regex.Matches(xaml, "<[A-Za-z]+[^>]*?svc:OverlayExit\\.IsOpen=\\\"[^\\\"]+\\\"[^>]*?>",
            RegexOptions.Singleline);
        Assert.Equal(11, matches.Count);
        foreach (Match match in matches)
        {
            var tag = match.Value;
            Assert.Contains("IsVisible=\"False\"", tag);
        }
    }
}
