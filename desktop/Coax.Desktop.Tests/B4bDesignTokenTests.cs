using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// B4-B（B4-7：X-09…X-13）：焦点环、可访问名与稳定 AutomationId、字号与色值令牌、
/// noMotion 覆盖的结构契约。运行期交互与像素 / 对比度读数由 a11y、ui-surface 等探针验收。
/// </summary>
public sealed class B4bDesignTokenTests
{
    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "desktop", "Coax.Desktop")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine(Root(), Path.Combine(parts)));

    private static string StripXmlComments(string xaml) =>
        Regex.Replace(xaml, "<!--.*?-->", "", RegexOptions.Singleline);

    private static string StyleBlocks(string xaml, string selector)
    {
        var pattern = "Selector=\"" + selector + "\"";
        var parts = new List<string>();
        var pos = 0;
        while (true)
        {
            var start = xaml.IndexOf(pattern, pos, StringComparison.Ordinal);
            if (start < 0) break;
            var end = xaml.IndexOf("</Style>", start, StringComparison.Ordinal);
            Assert.True(end > start, "样式块不完整：" + selector);
            parts.Add(xaml[start..end]);
            pos = end + "</Style>".Length;
        }
        Assert.NotEmpty(parts);
        return string.Join("\n", parts);
    }

    private static string StyleBlock(string xaml, string selector)
    {
        var pattern = "Selector=\"" + selector + "\"";
        var start = xaml.IndexOf(pattern, StringComparison.Ordinal);
        Assert.True(start >= 0, "缺少样式选择器：" + selector);
        var end = xaml.IndexOf("</Style>", start, StringComparison.Ordinal);
        Assert.True(end > start, "样式块不完整：" + selector);
        return xaml[start..end];
    }

    private static IEnumerable<string> AxamlFiles(string subdir, bool excludeIcons = false)
    {
        var dir = new DirectoryInfo(Path.Combine(Root(), "desktop", "Coax.Desktop", subdir));
        return dir.EnumerateFiles("*.axaml", SearchOption.TopDirectoryOnly)
            .Where(f => !excludeIcons || f.Name != "CoaxIcons.axaml")
            .Select(f => f.FullName)
            .OrderBy(f => f, StringComparer.Ordinal);
    }

    [Fact]
    public void X09_Custom_Button_Classes_Declare_Same_Source_Focus_Visible_Ring()
    {
        var palette = Read("desktop", "Coax.Desktop", "Services", "CoaxPalette.cs");
        Assert.Contains("B(\"CoaxFocusVisibleBrush\", Accent);", palette);
        var app = Read("desktop", "Coax.Desktop", "App.axaml");
        Assert.Contains("<Thickness x:Key=\"CoaxFocusVisibleThickness\">1</Thickness>", app);

        (string File, string Class)[] targets =
        [
            ("Themes/CoaxControls.axaml", "iconBtn"),
            ("Themes/Scoped.Sidebar.axaml", "railBtn"),
            ("Themes/Scoped.Sidebar.axaml", "crumbBtn"),
            ("Themes/Scoped.Sidebar.axaml", "ftRow"),
            ("Themes/Scoped.Details.axaml", "railBtn"),
            ("Themes/Scoped.Details.axaml", "headIconBtn"),
            ("Themes/Scoped.Details.axaml", "workerSuggestionChip"),
            ("Themes/Scoped.Details.axaml", "tabClose"),
            ("Themes/Scoped.Details.axaml", "ftRow"),
            ("Themes/Scoped.Chat.axaml", "chatTab"),
            ("Themes/Scoped.Chat.axaml", "suggestionChip"),
        ];
        var cache = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (file, cls) in targets)
        {
            if (!cache.TryGetValue(file, out var xaml))
                cache[file] = xaml = StripXmlComments(Read("desktop", "Coax.Desktop", file.Replace('/', Path.DirectorySeparatorChar)));
            Assert.Contains("Selector=\"Button." + cls + "\"", xaml);
            var baseBlock = StyleBlocks(xaml, "Button." + cls);
            Assert.Contains("Property=\"FocusAdorner\" Value=\"{x:Null}\"", baseBlock);
            var focusBlock = StyleBlock(xaml, "Button." + cls + ":focus-visible");
            Assert.Contains("CoaxFocusVisibleBrush", focusBlock);
            Assert.DoesNotContain("BoxShadow", focusBlock);
            if (cls is "railBtn" or "crumbBtn" or "ftRow" or "tabClose" or "chatTab")
                Assert.Contains("CoaxFocusVisibleThickness", focusBlock);
            if (cls == "tabClose")
                Assert.Contains("Opacity", focusBlock);
        }
    }

    [Fact]
    public void X10_Six_Views_Declare_Stable_AutomationIds_And_Dynamic_Rows_Are_Named()
    {
        string[] ids =
        [
            "QuickOpenSearch", "QuickOpenResults", "quickopen:",
            "viewerTab:", "viewerTabClose:", "ViewerCloseAll", "ViewerAddRef", "ViewerCopyAll",
            "ViewerFind", "ViewerClose", "ViewerFindBox", "ViewerFindPrev", "ViewerFindNext", "ViewerFindClose",
            "TermRecent", "TermSearchToggle", "TermCopySelection", "TermClearScreen", "TermRestart",
            "TermSearchBox", "TermSearchCase", "TermSearchPrev", "TermSearchNext", "TermSearchClose",
            "TermPasteConfirm", "TermPasteCancel", "TermQuickFixExplain", "TermQuickFixFix", "TermQuickFixDismiss",
            "ScmViewToggle", "ScmMore", "ScmRefresh", "ScmCommitBox", "ScmCommitDraft", "ScmCommit",
            "ScmPromptCollapse", "ScmPromptText", "ScmPromptSecondText", "ScmPromptOptions", "ScmPromptCancel",
            "ScmPromptAccept", "ScmGraphCollapse", "ScmOutputCollapse", "scm-list:", "scm-tree:",
            "VpnStart", "VpnStop", "VpnUpdateSubscription", "VpnDownloadCore", "VpnRefresh",
            "VpnSubscriptionUrl", "VpnCoreAllowedHosts", "VpnCoreSha256", "VpnSaveCorePolicy", "VpnMode",
            "ContextUsageCopy",
        ];
        string[] views =
        [
            "QuickOpenView.axaml", "FileViewerPanel.axaml", "TerminalPanel.axaml",
            "SourceControlPanel.axaml", "VpnPanel.axaml", "ContextUsagePanel.axaml",
        ];
        var joined = string.Join("\n", views.Select(v => Read("desktop", "Coax.Desktop", "Views", v)))
            + "\n" + Read("desktop", "Coax.Desktop", "Views", "QuickOpenView.axaml.cs");
        foreach (var id in ids) Assert.Contains(id, joined);
        var quickOpen = Read("desktop", "Coax.Desktop", "Views", "QuickOpenView.axaml");
        Assert.DoesNotContain("AutomationProperties.AutomationId=\"{Binding RelativePath", quickOpen);
        Assert.Contains("ResultsList.ContainerPrepared += OnResultContainerPrepared;",
            Read("desktop", "Coax.Desktop", "Views", "QuickOpenView.axaml.cs"));

        var names = Read("desktop", "Coax.Desktop", "Services", "AccessibilityNames.cs");
        Assert.Contains("Button or CheckBox or RadioButton or ToggleButton or MenuItem or ListBoxItem or TabItem", names);
        Assert.Contains("ToolTip.GetTip(control)", names);
        var lifecycle = Read("desktop", "Coax.Desktop", "Views", "MainWindow.Lifecycle.cs");
        Assert.Contains("ScheduleAccessibilityNames", lifecycle);
        Assert.Contains("vm.Workspaces.CollectionChanged += OnAccessibilityCollectionChanged;", lifecycle);
        Assert.Contains("vm.Sessions.CollectionChanged += OnAccessibilityCollectionChanged;", lifecycle);
        Assert.Contains("vm.Details.DetailsTabs.CollectionChanged += OnAccessibilityCollectionChanged;", lifecycle);
        Assert.Contains("HookDisplayRows();", lifecycle);
        Assert.Contains("nameof(MainWindowViewModel.DisplayRows)",
            Read("desktop", "Coax.Desktop", "Views", "MainWindow.FlyoutLayout.cs"));
        Assert.Contains("MotionPolicy.Changed += OnMotionPolicyChanged;", lifecycle);
        Assert.Contains("MotionPolicy.Changed -= OnMotionPolicyChanged;", lifecycle);
        Assert.Contains("AccessibilityNames.Apply(this);", lifecycle);
        Assert.Contains("AccessibilityNames.Apply(this)", Read("desktop", "Coax.Desktop", "Views", "FileViewerPanel.axaml.cs"));
        Assert.Contains("AccessibilityNames.Apply(ResultsList)", Read("desktop", "Coax.Desktop", "Views", "QuickOpenView.axaml.cs"));
    }

    [Fact]
    public void X11_View_FontSize_Literals_Move_To_Theme_Tokens_And_Small_Floors_Hold()
    {
        foreach (var path in AxamlFiles(Path.Combine("Views"), excludeIcons: true))
        {
            var code = StripXmlComments(File.ReadAllText(path));
            Assert.DoesNotMatch("FontSize=\"[0-9]", code);
        }
        var fonts = Read("desktop", "Coax.Desktop", "Services", "CoaxFonts.cs");
        foreach (var key in new[] { "CoaxFsBadge", "CoaxFsCaption", "CoaxFsMonoSmall", "CoaxFsBrand" })
            Assert.Contains(key, fonts);
        var app = Read("desktop", "Coax.Desktop", "App.axaml");
        foreach (var key in new[] { "CoaxFsBadge", "CoaxFsCaption", "CoaxFsMonoSmall", "CoaxFsBrand" })
            Assert.Contains("x:Key=\"" + key + "\"", app);

        foreach (var path in AxamlFiles("Views", true).Concat(AxamlFiles("Themes", true)))
        {
            var code = StripXmlComments(File.ReadAllText(path));
            foreach (Match m in Regex.Matches(code, "<Setter\\s+Property=\"FontSize\"\\s+Value=\"([0-9.]+)\""))
            {
                var value = double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                Assert.True(value >= 11, $"{Path.GetFileName(path)} 仍有 < 11px 的 Setter FontSize={value}");
            }
        }
    }

    [Fact]
    public void X12_No_Hardcoded_Hex_In_Themes_And_Views_And_File_Type_Colors_Are_Single_Source()
    {
        foreach (var path in AxamlFiles("Views", true).Concat(AxamlFiles("Themes", true)))
        {
            var code = StripXmlComments(File.ReadAllText(path));
            var match = Regex.Match(code, "#[0-9A-Fa-f]{3,8}\\b");
            Assert.False(match.Success, $"{Path.GetFileName(path)} 仍有硬编码色值：{match.Value}");
        }
        var palette = Read("desktop", "Coax.Desktop", "Services", "CoaxPalette.cs");
        foreach (var key in new[]
                 {
                     "CoaxShadowPop", "CoaxShadowPopSoft", "CoaxShadowCard", "CoaxShadowCardAlt", "CoaxShadowBtn",
                     "CoaxShadowComposer", "CoaxShadowPopPlain", "CoaxShadowToast", "CoaxShadowToastSm",
                     "CoaxShadowUp", "CoaxShadowRail", "CoaxShadowQuick", "CoaxOkHalo",
                     "CoaxScrim40", "CoaxScrim55", "CoaxScrimB0", "CoaxScrimAA",
                     "CoaxFtCode", "CoaxFtCfg", "CoaxFtScript", "CoaxFtDoc", "CoaxFtImg", "CoaxFtProj",
                     "CoaxCapCloseHover", "CoaxAvatarFg",
                 })
            Assert.Contains(key, palette);
        var sidebar = Read("desktop", "Coax.Desktop", "Themes", "Scoped.Sidebar.axaml");
        var details = Read("desktop", "Coax.Desktop", "Themes", "Scoped.Details.axaml");
        foreach (var key in new[] { "CoaxFtCode", "CoaxFtCfg", "CoaxFtScript", "CoaxFtDoc", "CoaxFtImg", "CoaxFtProj" })
        {
            Assert.Contains(key, sidebar);
            Assert.Contains(key, details);
        }
    }

    [Fact]
    public void X13_NoMotion_Covers_Empty_Animations_StartupVeil_And_Remaining_Transitions()
    {
        var chat = Read("desktop", "Coax.Desktop", "Themes", "Scoped.Chat.axaml");
        var details = Read("desktop", "Coax.Desktop", "Themes", "Scoped.Details.axaml");
        var agentRun = Read("desktop", "Coax.Desktop", "Themes", "Scoped.AgentRun.axaml");
        var controls = Read("desktop", "Coax.Desktop", "Themes", "CoaxControls.axaml");
        var app = Read("desktop", "Coax.Desktop", "App.axaml");
        foreach (var xaml in new[] { chat, details })
            Assert.Contains(".noMotion ctl|CoaxIcon.stillMark", xaml);
        Assert.Contains(".noMotion Border.contextPopover", controls);
        Assert.Contains(".noMotion Button.goalRow", chat);
        foreach (var xaml in new[] { chat, details, agentRun })
            Assert.Contains(".noMotion Button.msgGoal", xaml);
        Assert.Contains("Selector=\"Border.toastItem.motion\"", app);
        Assert.Contains(".noMotion Border.toastItem", app);
        Assert.Contains("Selector=\"Border.startupVeil\"", app);
        Assert.Contains(".noMotion Border.startupVeil", app);
        var main = Read("desktop", "Coax.Desktop", "Views", "MainWindow.axaml");
        Assert.Contains("Classes=\"startupVeil\"", main);
        Assert.DoesNotContain("<Border.Transitions>", main);
        Assert.Contains("Classes.motion=\"{Binding $parent[Window].((vm:MainWindowViewModel)DataContext).MotionEnabled}\"", main);
        var lifecycle = Read("desktop", "Coax.Desktop", "Views", "MainWindow.Lifecycle.cs");
        Assert.Contains("if (!MotionPolicy.Enabled || _vm is { MotionOff: true })", lifecycle);

        // 所有带 Transitions / Style.Animations 的样式选择器都必须有 noMotion 对应规则，
        // 或显式走 MotionPolicy 门控（toast 进场 .motion）。
        var sources = AxamlFiles("Themes", true)
            .Append(Path.Combine(Root(), "desktop", "Coax.Desktop", "App.axaml"))
            .Select(File.ReadAllText)
            .ToList();
        var all = string.Join("\n", sources);
        var noMotionTargets = Regex.Matches(all, "Selector=\"\\.noMotion ([^\"]+)\"")
            .Select(m => m.Groups[1].Value)
            .ToList();
        var animated = new List<string>();
        foreach (Match style in Regex.Matches(all, "<Style\\s+Selector=\"([^\"]+)\">(?:(?!</Style>).)*?</Style>",
                     RegexOptions.Singleline))
        {
            var body = style.Value;
            if (!body.Contains("<Style.Animations>", StringComparison.Ordinal) &&
                !body.Contains("Property=\"Transitions\"", StringComparison.Ordinal))
                continue;
            var selector = style.Groups[1].Value;
            if (selector.StartsWith(".noMotion ", StringComparison.Ordinal)) continue;
            if (selector == "Border.toastItem.motion") continue;
            animated.Add(selector);
        }
        foreach (var selector in animated)
        {
            var covered = noMotionTargets.Any(target =>
                selector == target ||
                selector.StartsWith(target + ".", StringComparison.Ordinal) ||
                selector.EndsWith(" " + target, StringComparison.Ordinal) ||
                selector.Contains(" " + target + ".", StringComparison.Ordinal));
            Assert.True(covered, "未纳入 noMotion 或 MotionPolicy 的动画 / 过渡：" + selector);
        }
    }
}
