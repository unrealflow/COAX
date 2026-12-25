using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// X-03：设置面板的过滤状态、去术语文案、单一路径写回（CheckBox OneWay + 既有 Toggle 命令）、
/// 保存提示与诊断节折叠结构。
/// </summary>
public sealed class SettingsPanelTests
{
    private static string Read(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "desktop", "Coax.Desktop")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!.FullName, Path.Combine(parts)));
    }

    private static string SettingsBlock(string xaml)
    {
        var start = xaml.IndexOf("Name=\"SettingsCard\"", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var end = xaml.IndexOf("<!-- agent 配置编辑器", start, StringComparison.Ordinal);
        Assert.True(end > start);
        return xaml[start..end];
    }

    [Fact]
    public void Filter_Empty_Shows_All_Sections_And_No_Empty_Hint()
    {
        var state = new SettingsFilterState();
        Assert.False(state.NoMatches);
        Assert.True(state.RunSectionVisible);
        Assert.True(state.AuthSectionVisible);
        Assert.True(state.WallpaperSectionVisible);
        Assert.True(state.FontSectionVisible);
        Assert.True(state.TerminalSectionVisible);
        Assert.True(state.ThemeSectionVisible);
        Assert.True(state.DiagnosticsSectionVisible);
    }

    [Fact]
    public void Filter_Matches_Label_Key_And_Reports_No_Matches()
    {
        var state = new SettingsFilterState();
        state.Apply("terminal.ignoreBracketedPasteMode");
        Assert.True(state.TerminalIgnoreBracketedVisible);
        Assert.True(state.TerminalSectionVisible);
        Assert.False(state.RunSectionVisible);
        Assert.False(state.WallpaperSectionVisible);
        Assert.False(state.NoMatches);

        state.Apply("自动继续");
        Assert.True(state.AutoContinueVisible);
        Assert.True(state.RunSectionVisible);
        Assert.False(state.FontSectionVisible);
        Assert.False(state.TerminalSectionVisible);

        state.Apply("zzzz-no-such-setting");
        Assert.True(state.NoMatches);
        Assert.False(state.RunSectionVisible);
        Assert.False(state.AuthSectionVisible);
        Assert.False(state.WallpaperSectionVisible);
        Assert.False(state.FontSectionVisible);
        Assert.False(state.TerminalSectionVisible);
        Assert.False(state.ThemeSectionVisible);
        Assert.False(state.DiagnosticsSectionVisible);

        state.Apply("   ");
        Assert.False(state.NoMatches);
        Assert.True(state.TerminalSectionVisible);
    }

    [Fact]
    public void Settings_Text_Has_No_Implementation_Jargon_On_Display()
    {
        var texts = new[]
        {
            SettingsText.ApprovalMode(true),
            SettingsText.ApprovalMode(false),
            SettingsText.WriteGuard(true),
            SettingsText.WriteGuard(false),
            SettingsText.Motion(true, true),
            SettingsText.Motion(false, false),
            SettingsText.AutoContinue(true, 3),
            SettingsText.AutoContinue(false, null),
            SettingsText.TerminalSnapshot(true),
            SettingsText.TerminalSnapshot(false),
            SettingsText.ShellIntegration(true),
            SettingsText.ShellIntegration(false),
            SettingsText.ComputerUse(true, "allow"),
            SettingsText.ComputerUse(true, "elicit"),
            SettingsText.ComputerUse(false, "allow"),
            SettingsText.ComputerUseConsent("allow"),
            SettingsText.ComputerUseConsent("elicit"),
            SettingsText.PrimaryCreateLock(true),
            SettingsText.PrimaryCreateLock(false),
        };
        string[] forbidden =
        [
            "--always-approve", "stale-write", "allow", "elicit",
            "maxConsecutive", "terminal_snapshot", "OSC 133", "ignoreBracketedPasteMode", "primary", "worker",
        ];
        foreach (var text in texts)
            foreach (var term in forbidden)
                Assert.DoesNotContain(term, text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Ask every time", SettingsText.ApprovalMode(true));
        Assert.Equal("On (reject stale writes)", SettingsText.WriteGuard(true));
        Assert.Equal("On (max 3 in a row)", SettingsText.AutoContinue(true, 3));
        Assert.Equal("Authorize for the session", SettingsText.ComputerUseConsent("allow"));
        Assert.Equal("Ask every time", SettingsText.ComputerUseConsent("elicit"));
    }

    [Fact]
    public void Settings_Xaml_Uses_Cards_Filter_CheckBoxes_And_Collapsed_Diagnostics()
    {
        var xaml = Read("desktop", "Coax.Desktop", "Views", "MainWindow.axaml");
        var block = SettingsBlock(xaml);

        Assert.Contains("MaxHeight=\"560\"", block);
        Assert.Contains("Width=\"{DynamicResource CoaxOverlayW640}\"", block);
        Assert.Contains("Text=\"{Binding SettingsFilter}\"", block);
        Assert.Contains("Text=\"No matching settings\"", block);
        Assert.True(Regex.Matches(block, "<Border Classes=\"card\"").Count >= 6);
        Assert.DoesNotContain("Content=\"切换\"", block);
        Assert.DoesNotContain("<Button Grid.Column=\"2\" Classes=\"optionBtn\" Content=\"切换\"", block);

        string[] toggleCommands =
        [
            "ToggleApprovalModeCommand", "ToggleWriteGuardCommand", "ToggleMotionCommand",
            "ToggleAutoContinueCommand", "TogglePrimaryCreateLockCommand", "ToggleTerminalSnapshotCommand",
            "ToggleComputerUseCommand", "ToggleComputerUseConsentCommand", "ToggleShellIntegrationCommand",
        ];
        foreach (var command in toggleCommands)
        {
            Assert.Contains(command, block);
            var at = block.IndexOf($"Command=\"{{Binding {command}}}\"", StringComparison.Ordinal);
            Assert.True(at > 0, "缺少切换命令：" + command);
            // 同一控件块里必须有 OneWay 的 IsChecked，避免双向绑定绕开 Toggle* 命令。
            var before = block[Math.Max(0, at - 260)..at];
            Assert.Contains("Mode=OneWay", before);
        }

        Assert.Contains("IsChecked=\"{Binding DiagnosticsExpanded}\"", block);
        Assert.Contains("ItemsSource=\"{Binding SettingsFacts}\"", block);
        Assert.Contains("IsVisible=\"{Binding DiagnosticsExpanded}\"", block);
        Assert.Contains("IsChecked=\"{Binding RunDocsExpanded}\"", block);
        Assert.Contains("IsVisible=\"{Binding RunDocsExpanded}\"", block);
        Assert.Contains("Text=\"{Binding TerminalSaveHint}\"", block);

        // 可见 Text / Content 字面量不直出实现术语；键名只留在 ToolTip 与诊断节。
        string[] forbidden =
        [
            "--always-approve", "stale-write", "allow", "elicit",
            "maxConsecutive", "terminal_snapshot", "OSC 133", "ignoreBracketedPasteMode", "primary", "worker",
        ];
        foreach (Match match in Regex.Matches(block, "(?:Text|Content)=\"([^\"{][^\"]*)\""))
        {
            var value = match.Groups[1].Value;
            foreach (var term in forbidden)
                Assert.DoesNotContain(term, value, StringComparison.OrdinalIgnoreCase);
        }
        // 过滤框以外不能硬编码色值（卡片内沿用主题令牌）。
        var settingsSection = block["Name=\"SettingsCard\"".Length..];
        Assert.DoesNotMatch(new Regex("#[0-9A-Fa-f]{6,8}"), settingsSection);
    }

    [Fact]
    public void Diagnostics_Source_Attribution_Only_Enabled_When_Expanded()
    {
        var settings = Read("desktop", "Coax.Desktop", "ViewModels", "MainWindowViewModel.Settings.cs");
        var ui = Read("desktop", "Coax.Desktop", "ViewModels", "SettingsUi.cs");
        Assert.DoesNotContain("SourceAttributionEnabled = true", settings);
        Assert.Contains("_workScheduler.SourceAttributionEnabled = value", ui);
        Assert.Contains("private bool _diagnosticsExpanded", ui);
        Assert.Contains("SettingsFacts.Add(new ToolSection(\"auto-continue（auto-continue.json）\"", settings);
    }

    [Fact]
    public void Terminal_Dirty_State_Resets_After_Apply_And_Refreshes_On_Open()
    {
        var settings = Read("desktop", "Coax.Desktop", "ViewModels", "MainWindowViewModel.Settings.cs");
        var ui = Read("desktop", "Coax.Desktop", "ViewModels", "SettingsUi.cs");
        var agent = Read("desktop", "Coax.Desktop", "ViewModels", "MainWindowViewModel.Agent.cs");
        Assert.Contains("TerminalDirty = !saved;", settings);
        Assert.Contains("TerminalSettings.DiffersFromDisk(", ui);
        Assert.Contains("RefreshTerminalDirty();", agent);
    }
}
