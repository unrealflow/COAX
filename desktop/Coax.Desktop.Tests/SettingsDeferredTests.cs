using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Coax.Desktop.Controls;
using Coax.Desktop.ViewModels;
using Coax.Desktop.Views;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// 第 9 轮：设置卡延迟挂载控件与挂载策略——首次激活只构建一次、DataContext 继承父级、
/// 过滤只挂可见卡、诊断展开强制挂诊断卡、XAML 六张延迟卡（字体 / 终端各拆两子块）均走 DeferredContent。
/// </summary>
public sealed class SettingsDeferredTests
{
    private sealed class CountingTemplate : IDataTemplate
    {
        public int Builds { get; private set; }
        public object? LastParameter { get; private set; }

        public Control? Build(object? param)
        {
            Builds++;
            LastParameter = param;
            return new Border();
        }

        public bool Match(object? data) => true;
    }

    private static string Read(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "desktop", "Coax.Desktop")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!.FullName, Path.Combine(parts)));
    }

    [Fact]
    public void DeferredContent_Builds_Once_Keeps_Child_And_Inherits_DataContext()
    {
        var marker = new object();
        var template = new CountingTemplate();
        var host = new DeferredContent { DeferredTemplate = template };
        var parent = new StackPanel { DataContext = marker };
        parent.Children.Add(host);

        Assert.False(host.IsActive);
        Assert.False(host.IsRealized);
        Assert.Equal(0, template.Builds);
        Assert.Null(host.Child);

        host.IsActive = true;
        Assert.True(host.IsRealized);
        Assert.Equal(1, template.Builds);
        Assert.Same(marker, template.LastParameter);
        Assert.Same(marker, host.DataContext);
        Assert.NotNull(host.Child);
        Assert.Same(marker, host.Child!.DataContext);
        var first = host.Child;

        // 再次激活不重建；关闭后重开（IsActive=false → true）不卸载、不重复构建。
        host.IsActive = true;
        Assert.Equal(1, template.Builds);
        host.IsActive = false;
        Assert.Same(first, host.Child);
        host.IsActive = true;
        Assert.Equal(1, template.Builds);
        Assert.Same(first, host.Child);
        Assert.True(host.IsRealized);
    }

    [Fact]
    public void DeferredContent_Waits_For_Template_When_Activated_First()
    {
        var template = new CountingTemplate();
        var host = new DeferredContent();
        host.IsActive = true;
        Assert.False(host.IsRealized);

        host.DeferredTemplate = template;
        Assert.True(host.IsRealized);
        Assert.Equal(1, template.Builds);
    }

    [Fact]
    public void Filter_Mounts_Only_Visible_Deferred_Cards()
    {
        var visibility = new SettingsFilterState();
        Assert.Empty(SettingsDeferredPolicy.MountKeysForFilter("", visibility));
        Assert.Empty(SettingsDeferredPolicy.MountKeysForFilter("   ", visibility));

        visibility.Apply("terminal.ignoreBracketedPasteMode");
        Assert.Equal(["terminal"],
            SettingsDeferredPolicy.MountKeysForFilter("terminal.ignoreBracketedPasteMode", visibility));

        visibility.Apply("zzzz-no-such-setting");
        Assert.Empty(SettingsDeferredPolicy.MountKeysForFilter("zzzz-no-such-setting", visibility));

        // 「计算机操作」只命中立即挂载的 run 卡，不拉延迟卡。
        visibility.Apply("计算机操作");
        Assert.Empty(SettingsDeferredPolicy.MountKeysForFilter("计算机操作", visibility));

        visibility.Apply("agents.json");
        var keys = SettingsDeferredPolicy.MountKeysForFilter("agents.json", visibility);
        Assert.Contains("diagnostics", keys);
        Assert.DoesNotContain("terminal", keys);

        visibility.Apply("字体");
        Assert.Contains("font", SettingsDeferredPolicy.MountKeysForFilter("字体", visibility));
    }

    [Fact]
    public void Diagnostics_Expanded_Forces_Diagnostics_Card()
    {
        Assert.Null(SettingsDeferredPolicy.ForcedKey(false));
        Assert.Equal("diagnostics", SettingsDeferredPolicy.ForcedKey(true));
    }

    [Fact]
    public void Settings_Xaml_Defers_Six_Cards_And_Keeps_Run_Immediate()
    {
        var xaml = Read("desktop", "Coax.Desktop", "Views", "MainWindow.axaml");
        var start = xaml.IndexOf("Name=\"SettingsCard\"", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var end = xaml.IndexOf("<!-- agent 配置编辑器", start, StringComparison.Ordinal);
        Assert.True(end > start);
        var block = xaml[start..end];

        Assert.True(Regex.Matches(block, "<Border Classes=\"card\"").Count >= 7);
        // 字体 / 终端拆成两个串行子块：延迟卡共 8 个 DeferredContent + 8 个 DeferredTemplate。
        var leafCount = SettingsDeferredPolicy.CardSpecs.Sum(s => s.LeafNames.Length);
        Assert.Equal(8, leafCount);
        Assert.Equal(leafCount, Regex.Matches(block, "<ctl:DeferredContent x:Name=\"SettingsDeferred").Count);
        Assert.Equal(leafCount, Regex.Matches(block, "<ctl:DeferredContent.DeferredTemplate>").Count);
        foreach (var spec in SettingsDeferredPolicy.CardSpecs)
            foreach (var leaf in spec.LeafNames)
                Assert.Contains($"x:Name=\"{leaf}\"", block);
        Assert.DoesNotContain("SettingsDeferredRun", block);
        // 折叠诊断以 DeferredContent 自身可见性兜底，band 不再误命中。
        Assert.Contains($"x:Name=\"SettingsDeferredDiagnostics\" IsVisible=\"{{Binding DiagnosticsExpanded}}\"", block);

        // 六张延迟卡只在卡片外壳 + 标题保留在模板外，run 卡内容保持原样立即挂载。
        var runStart = block.IndexOf("<Border Classes=\"card\"", StringComparison.Ordinal);
        var runEnd = block.IndexOf("<!-- A19 登录 / 鉴权", runStart, StringComparison.Ordinal);
        Assert.True(runEnd > runStart);
        Assert.DoesNotContain("DeferredContent", block[runStart..runEnd]);
        Assert.Contains("Text=\"Runtime toggles\"", block[runStart..runEnd]);
    }

    [Fact]
    public void Band_Selects_Only_First_Card_When_Multiple_Enter_Preload_Band()
    {
        (string Key, double Top, double Height)[] cards =
        [
            ("auth", 100, 128),
            ("wallpaper", 260, 132),
            ("font", 420, 312),
        ];
        // 三张卡都在预加载带内：单帧只取按顺序的第一张，其余留给下一拍。
        Assert.Equal("auth", SettingsDeferredPolicy.SelectBandMountKey(cards, 0, 600));
        Assert.Equal("wallpaper", SettingsDeferredPolicy.SelectBandMountKey(cards, 240, 600));
        Assert.Null(SettingsDeferredPolicy.SelectBandMountKey(cards, 900, 1200));
    }

    [Fact]
    public void Timing_Records_Build_Layout_Source_And_Totals()
    {
        var timing = new SettingsDeferredTiming();
        Assert.Equal("mountMs= totalMountMs=0.0 totalBuildMs=0.0 totalLayoutMs=0.0", timing.Format());

        timing.Record("auth", "open", 2.34, 10.0);
        timing.Record("wallpaper", "scroll", 1.2, 4.4);
        Assert.True(timing.TryGetMs("auth", out var authMs));
        Assert.Equal(12.34, authMs, 3);
        Assert.True(timing.TryGetSplit("auth", out var authBuild, out var authLayout));
        Assert.Equal(2.34, authBuild, 3);
        Assert.Equal(10.0, authLayout, 3);
        Assert.Equal("open", timing.SourceOf("auth"));
        Assert.Equal("scroll", timing.SourceOf("wallpaper"));
        Assert.Equal(17.94, timing.TotalMs, 3);
        var text = timing.Format();
        Assert.Contains("mountMs=auth:build=2.3,layout=10.0:open,wallpaper:build=1.2,layout=4.4:scroll", text);
        Assert.Contains("totalMountMs=17.9", text);
        Assert.Contains("totalBuildMs=3.5", text);
        Assert.Contains("totalLayoutMs=14.4", text);
    }

    [Fact]
    public void Band_Candidates_Skip_Collapsed_Content_And_Outside_Cards()
    {
        // 折叠诊断卡内容 IsVisible=false：即使外壳在带内也不挂。
        Assert.False(SettingsDeferredPolicy.IsBandCandidate(true, realized: false, contentVisible: false));
        Assert.False(SettingsDeferredPolicy.IsBandCandidate(true, realized: true, contentVisible: true));
        Assert.False(SettingsDeferredPolicy.IsBandCandidate(false, realized: false, contentVisible: true));
        Assert.True(SettingsDeferredPolicy.IsBandCandidate(true, realized: false, contentVisible: true));

        // 定时器只从带内候选取卡；带外返回 null，不主动挂离屏卡。
        (string Key, double Top, double Height)[] cards = [("terminal", 800, 430), ("theme", 1240, 190)];
        Assert.Null(SettingsDeferredPolicy.SelectBandMountKey(cards, 0, 600));
        Assert.Equal("terminal", SettingsDeferredPolicy.SelectBandMountKey(cards, 300, 900));
        Assert.Null(SettingsDeferredPolicy.SelectBandMountKey([], 0, 600));
    }

    [Fact]
    public void Filter_Mount_Plan_Keeps_First_Sync_And_Queues_Rest()
    {
        var plan = SettingsDeferredPolicy.PlanFilterMounts(["auth", "wallpaper", "font"], []);
        Assert.Equal("auth", plan.First);
        Assert.Equal(["wallpaper", "font"], plan.Queued);

        var filtered = SettingsDeferredPolicy.PlanFilterMounts(["auth", "wallpaper", "font"], ["auth", "font"]);
        Assert.Equal("wallpaper", filtered.First);
        Assert.Empty(filtered.Queued);

        var none = SettingsDeferredPolicy.PlanFilterMounts(["auth"], ["auth"]);
        Assert.Null(none.First);
        Assert.Empty(none.Queued);
    }

    [Fact]
    public void Card_Mapping_Uses_Shell_Name_Or_Title_And_Xaml_Declares_Names()
    {
        Assert.Equal("auth", SettingsDeferredPolicy.ResolveCardKey("SettingsCardAuth", null));
        Assert.Equal("terminal", SettingsDeferredPolicy.ResolveCardKey(null, "Terminal appearance"));
        Assert.Equal("diagnostics", SettingsDeferredPolicy.ResolveCardKey("", "Diagnostics (config keys and runtime state)"));
        Assert.Null(SettingsDeferredPolicy.ResolveCardKey("UnknownCard", "未知标题"));

        var xaml = Read("desktop", "Coax.Desktop", "Views", "MainWindow.axaml");
        var start = xaml.IndexOf("Name=\"SettingsCard\"", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var end = xaml.IndexOf("<!-- agent 配置编辑器", start, StringComparison.Ordinal);
        var block = xaml[start..end];
        foreach (var spec in SettingsDeferredPolicy.CardSpecs)
            Assert.Contains($"Name=\"{spec.ShellName}\"", block);
    }

    [Fact]
    public void Height_Cache_Width_Tolerates_Scrollbar_And_Invalidation_Clears()
    {
        MainWindow.ClearSettingsDeferredHeightCacheForTest();
        MainWindow.SeedSettingsDeferredHeightCacheForTest("terminal", 600, 430);
        Assert.Equal(1, MainWindow.SettingsDeferredHeightCacheCountForTest);
        Assert.True(SettingsDeferredPolicy.WidthMatchesForCache(600, 600));
        Assert.True(SettingsDeferredPolicy.WidthMatchesForCache(600, 586));
        Assert.False(SettingsDeferredPolicy.WidthMatchesForCache(600, 420));

        MainWindow.InvalidateSettingsDeferredHeightCache();
        Assert.Equal(0, MainWindow.SettingsDeferredHeightCacheCountForTest);

        // 字体属性变化走属性通知；主题应用完成走 ShellTheme.ThemeApplied 同步回调。
        var layout = Read("desktop", "Coax.Desktop", "Views", "MainWindow.FlyoutLayout.cs");
        Assert.Contains("InvalidateSettingsDeferredHeights();", layout);
        Assert.Contains("nameof(MainWindowViewModel.UiFont)", layout);
        Assert.Contains("nameof(MainWindowViewModel.ChatFontSize)", layout);
        Assert.DoesNotContain("nameof(ShellTheme.ApplyVersion)", layout);
        var shell = Read("desktop", "Coax.Desktop", "Services", "Ui", "ShellTheme.cs");
        Assert.Contains("RaiseThemeApplied();", shell);
        Assert.Contains("NotifyThemeSubscribers", shell);
        var window = Read("desktop", "Coax.Desktop", "Views", "MainWindow.axaml.cs");
        Assert.Contains("ShellTheme.Shared.ThemeApplied += OnThemeApplied;", window);
        Assert.Contains("ShellTheme.Shared.ThemeApplied -= OnThemeApplied;", window);
        var deferred = Read("desktop", "Coax.Desktop", "Views", "MainWindow.SettingsDeferred.cs");
        Assert.Contains("private void OnThemeApplied() => InvalidateSettingsDeferredHeights();", deferred);
    }

    [Fact]
    public void Filter_Leaf_Aggregates_Track_Split_Subblocks()
    {
        var visibility = new SettingsFilterState();
        Assert.True(visibility.FontLeafAVisible);
        Assert.True(visibility.FontLeafBVisible);
        Assert.True(visibility.TerminalLeafAVisible);
        Assert.True(visibility.TerminalLeafBVisible);

        // 只命中 B 子块：对应 A 叶子聚合为 false，B 保持 true，卡片仍属于该节。
        visibility.Apply("inputFontSize");
        Assert.False(visibility.FontLeafAVisible);
        Assert.True(visibility.FontLeafBVisible);
        Assert.True(visibility.FontSectionVisible);
        Assert.False(visibility.TerminalLeafBVisible);

        visibility.Apply("closeConfirm");
        Assert.False(visibility.TerminalLeafAVisible);
        Assert.True(visibility.TerminalLeafBVisible);
        Assert.True(visibility.TerminalSectionVisible);
        visibility.Apply("cursorStyle");
        Assert.False(visibility.TerminalLeafAVisible);
        Assert.True(visibility.TerminalLeafBVisible);

        visibility.Apply("fontFamily");
        Assert.True(visibility.FontLeafAVisible);
        Assert.False(visibility.FontLeafBVisible);

        // 切回无过滤：四个叶子聚合回到全部可见。
        visibility.Apply("");
        Assert.True(visibility.FontLeafAVisible);
        Assert.True(visibility.FontLeafBVisible);
        Assert.True(visibility.TerminalLeafAVisible);
        Assert.True(visibility.TerminalLeafBVisible);
    }

    [Fact]
    public void Leaf_Awaiting_Measure_Finishes_Hidden_Leaves()
    {
        // 可见且零高度：等布局测量；不可见（叶子聚合为 false）：立即 Finish，不卡同步门。
        Assert.True(SettingsDeferredPolicy.LeafAwaitingMeasure(true, 0));
        Assert.False(SettingsDeferredPolicy.LeafAwaitingMeasure(true, 0.5));
        Assert.False(SettingsDeferredPolicy.LeafAwaitingMeasure(false, 0));
        Assert.False(SettingsDeferredPolicy.LeafAwaitingMeasure(false, 80));

        var xaml = Read("desktop", "Coax.Desktop", "Views", "MainWindow.axaml");
        Assert.Contains("x:Name=\"SettingsDeferredFontA\" IsVisible=\"{Binding SettingsVisibility.FontLeafAVisible}\"", xaml);
        Assert.Contains("x:Name=\"SettingsDeferredFontB\" IsVisible=\"{Binding SettingsVisibility.FontLeafBVisible}\"", xaml);
        Assert.Contains("x:Name=\"SettingsDeferredTerminalA\" IsVisible=\"{Binding SettingsVisibility.TerminalLeafAVisible}\"", xaml);
        Assert.Contains("x:Name=\"SettingsDeferredTerminalB\" IsVisible=\"{Binding SettingsVisibility.TerminalLeafBVisible}\"", xaml);
    }

    [Fact]
    public void Hidden_Leaf_Is_Skipped_And_Does_Not_Block_Filter_Mount_Queue()
    {
        var visibility = new SettingsFilterState();
        visibility.Apply("inputFontSize");
        Assert.False(visibility.FontLeafAVisible);
        Assert.True(visibility.FontLeafBVisible);

        // 只命中 B：A 隐藏不可挂，B 可挂；隐藏叶子不计入可见待挂。
        Assert.False(SettingsDeferredPolicy.IsMountCandidate(false, visibility.FontLeafAVisible));
        Assert.True(SettingsDeferredPolicy.IsMountCandidate(false, visibility.FontLeafBVisible));
        Assert.True(SettingsDeferredPolicy.HasVisibleUnrealizedLeaf(
            [(false, visibility.FontLeafAVisible), (false, visibility.FontLeafBVisible)]));
        Assert.False(SettingsDeferredPolicy.HasVisibleUnrealizedLeaf(
            [(false, visibility.FontLeafAVisible), (true, visibility.FontLeafBVisible)]));

        // 过滤清空：隐藏的 A 恢复可见并重新成为候选，由 band / timer 再挂。
        visibility.Apply("");
        Assert.True(visibility.FontLeafAVisible);
        Assert.True(SettingsDeferredPolicy.IsMountCandidate(false, visibility.FontLeafAVisible));
        Assert.True(SettingsDeferredPolicy.HasVisibleUnrealizedLeaf(
            [(false, visibility.FontLeafAVisible), (true, visibility.FontLeafBVisible)]));

        var deferred = Read("desktop", "Coax.Desktop", "Views", "MainWindow.SettingsDeferred.cs");
        Assert.Contains("HasUnrealizedVisibleLeaf", deferred);
        Assert.Contains("QueueSettingsPendingMount", deferred);
        Assert.Contains("if (_shutdownStarted)", deferred);
    }

    [Fact]
    public void Leaf_Awaiting_Measure_Finishes_After_Three_Layout_Passes()
    {
        Assert.True(SettingsDeferredPolicy.LeafAwaitingMeasure(true, 0));
        Assert.True(SettingsDeferredPolicy.LeafAwaitingMeasure(true, 0, 1));
        Assert.True(SettingsDeferredPolicy.LeafAwaitingMeasure(true, 0, 2));
        Assert.False(SettingsDeferredPolicy.LeafAwaitingMeasure(true, 0, 3));
        Assert.False(SettingsDeferredPolicy.LeafAwaitingMeasure(true, 40, 1));
        Assert.False(SettingsDeferredPolicy.LeafAwaitingMeasure(false, 0, 0));

        var deferred = Read("desktop", "Coax.Desktop", "Views", "MainWindow.SettingsDeferred.cs");
        Assert.Contains("PendingLayoutPasses", deferred);
    }

    [Fact]
    public void Settings_Xaml_Keeps_Font_And_Terminal_Action_Area_Outside_B_Leaf()
    {
        var xaml = Read("desktop", "Coax.Desktop", "Views", "MainWindow.axaml");

        var fontBStart = xaml.IndexOf("x:Name=\"SettingsDeferredFontB\"", StringComparison.Ordinal);
        Assert.True(fontBStart >= 0);
        var fontBEnd = xaml.IndexOf("</ctl:DeferredContent>", fontBStart, StringComparison.Ordinal);
        Assert.True(fontBEnd > fontBStart);
        var fontLeaf = xaml[fontBStart..fontBEnd];
        Assert.DoesNotContain("ApplyFontsWithSaveCommand", fontLeaf);
        Assert.DoesNotContain("Save mode: deferred", fontLeaf);
        var fontCardEnd = xaml.IndexOf("<!-- 终端外观", fontBEnd, StringComparison.Ordinal);
        Assert.True(fontCardEnd > fontBEnd);
        var fontShellTail = xaml[fontBEnd..fontCardEnd];
        Assert.Contains("Save mode: deferred · use the button below to write agents.json", fontShellTail);
        Assert.Contains("ApplyFontsWithSaveCommand", fontShellTail);

        var termBStart = xaml.IndexOf("x:Name=\"SettingsDeferredTerminalB\"", StringComparison.Ordinal);
        Assert.True(termBStart >= 0);
        var termBEnd = xaml.IndexOf("</ctl:DeferredContent>", termBStart, StringComparison.Ordinal);
        Assert.True(termBEnd > termBStart);
        var termLeaf = xaml[termBStart..termBEnd];
        Assert.DoesNotContain("TerminalSaveHint", termLeaf);
        Assert.DoesNotContain("ApplyTerminalAppearanceCommand", termLeaf);
        var termCardEnd = xaml.IndexOf("<Border Classes=\"card\" Name=\"SettingsCardTheme\"", termBEnd,
            StringComparison.Ordinal);
        Assert.True(termCardEnd > termBEnd);
        var termShellTail = xaml[termBEnd..termCardEnd];
        Assert.Contains("TerminalSaveHint", termShellTail);
        Assert.Contains("ApplyTerminalAppearanceCommand", termShellTail);
    }

    [Fact]
    public void Warmup_Is_Scheduled_Once_After_First_Frame_And_Reported()
    {
        var deferred = Read("desktop", "Coax.Desktop", "Views", "MainWindow.SettingsDeferred.cs");
        Assert.Contains("RunSettingsWarmupOnce", deferred);
        Assert.Contains("warmupMs=", deferred);
        Assert.Contains("headerSelect", deferred);
        Assert.Contains("IsEditable = true", deferred);
        Assert.Contains("ToolTip.SetTip", deferred);
        var window = Read("desktop", "Coax.Desktop", "Views", "MainWindow.axaml.cs");
        Assert.Contains("ScheduleSettingsWarmup();", window);
    }
}
