using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// B3-8（X-01 / X-02 / X-05 / X-07 / X-08 / X-14 / X-15）：入口清单同源、术语与空态文案、
/// 图标钮可访问名、上下文用量键盘 / 复制路径、统一加载措辞与设置诊断门控的结构契约。
/// 运行期交互由 ui-surface / a11y / todo / automation-super / filetree / superagent / context-panel 探针验收。
/// </summary>
public sealed class B3_8UiRefactorTests
{
    private const string VpnCorePlaceholder =
        "Core download URL (mihomo.exe, https://…; the host must be in vpn.coreAllowedHosts and vpn.coreSha256 must be set)";

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "desktop", "Coax.Desktop")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine(Root(), Path.Combine(parts)));

    private static string StripComments(string xaml) => Regex.Replace(xaml, "<!--.*?-->", "", RegexOptions.Singleline);

    private static string VisibleText(string xaml)
    {
        var body = StripComments(xaml);
        return string.Join("\n", Regex.Matches(body, "(?:Text|Content|PlaceholderText|Header)\\s*=\\s*\"([^\"{][^\"]*)\"")
            .Select(m => m.Groups[1].Value));
    }

    private static string MethodBody(string source, string signature)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, "缺少方法：" + signature);
        var end = source.IndexOf("\n    }", start, StringComparison.Ordinal);
        Assert.True(end > start, "方法体不完整：" + signature);
        return source[start..end];
    }

    [Fact]
    public void X01_NavEntries_Single_Source_Drives_Rail_And_Expanded_Sidebar()
    {
        var nav = Read("desktop", "Coax.Desktop", "ViewModels", "MainWindowViewModel.Nav.cs");
        Assert.Contains("public IReadOnlyList<NavEntry> NavEntries", nav);
        Assert.Contains("if (_navEntries is not null) return;", nav);
        Assert.Contains("_navEntries = [_navAutomation, _navTodo, _navChannels, _navSuper];", nav);
        foreach (var id in new[] { "\"automation\"", "\"todo\"", "\"channels\"", "\"super\"" })
            Assert.Contains($"Id = {id},", nav);
        foreach (var rail in new[] { "automationRailBtn", "todoRailBtn", "channelsRailBtn", "superRailBtn" })
            Assert.Contains($"RailAutomationId = \"{rail}\"", nav);
        foreach (var row in new[] { "automationNavBtn", "todoNav", "channelsNav", "superEntryBtn" })
            Assert.Contains($"RowAutomationId = \"{row}\"", nav);
        foreach (var command in new[]
                 {
                     "ToggleAutomationPageCommand", "ToggleTodoPageCommand", "ToggleChannelsPageCommand",
                     "ActivateSuperAgentCommand",
                 })
            Assert.Contains($"Command = {command},", nav);

        var xaml = Read("desktop", "Coax.Desktop", "Views", "MainWindow.axaml");
        // U-06：窗口资源拆到 MainWindow.Resources.axaml（同一 ResourceInclude），模板与绑定断言读拆分后的资源文件。
        var resources = Read("desktop", "Coax.Desktop", "Views", "MainWindow.Resources.axaml");
        Assert.Contains("<ResourceInclude Source=\"avares://Coax.Desktop/Views/MainWindow.Resources.axaml\" />", xaml);
        Assert.Contains("<DataTemplate x:Key=\"NavRailTemplate\" x:DataType=\"vm:NavEntry\">", resources);
        Assert.Contains("<DataTemplate x:Key=\"NavRowTemplate\" x:DataType=\"vm:NavEntry\">", resources);
        Assert.Equal(2, Regex.Matches(xaml, Regex.Escape("ItemsSource=\"{Binding NavEntries}\"")).Count);
        Assert.Contains("ItemTemplate=\"{StaticResource NavRailTemplate}\"", xaml);
        Assert.Contains("ItemTemplate=\"{StaticResource NavRowTemplate}\"", xaml);
        Assert.Contains("AutomationProperties.AutomationId=\"{Binding RailAutomationId}\"", resources);
        Assert.Contains("AutomationProperties.AutomationId=\"{Binding RowAutomationId}\"", resources);
        Assert.Contains("ToolTip.Tip=\"{Binding ToolTip}\"", resources);
        Assert.Contains("Command=\"{Binding Command}\"", resources);
        // palette / theme / settings stay as low-frequency icon buttons in rail and expanded sidebar.
        foreach (var cmd in new[] { "TogglePaletteCommand", "ToggleThemeMenuCommand", "ToggleSettingsCommand" })
            Assert.Equal(2, Regex.Matches(xaml, Regex.Escape($"Command=\"{{Binding {cmd}}}\"")).Count);
        Assert.Contains("AutomationProperties.AutomationId=\"paletteRailBtn\"", xaml);
        Assert.Contains("x:Name=\"ThemeButton\"", xaml);
        Assert.Contains("AutomationProperties.AutomationId=\"settingsRailBtn\"", xaml);
        // 顶栏只保留会话级动作；自动化页入口不再出现在 ChatHeader。
        Assert.DoesNotContain("automationBtn", xaml);
        Assert.Contains("AutomationProperties.AutomationId=\"HistoryButton\"", xaml);
        Assert.Contains("ToolTip.Tip=\"New session (Ctrl+N)\"", xaml);
        Assert.Single(Regex.Matches(xaml, Regex.Escape("Command=\"{Binding NewSessionCommand}\"")));
        // 右栏开关两处同图标同文案。
        Assert.True(Regex.Matches(xaml, Regex.Escape("ToolTip.Tip=\"Details pane (Ctrl+Alt+B)\"")).Count >= 2);
        Assert.True(Regex.Matches(xaml, Regex.Escape("Data=\"{StaticResource IconPanelRight}\"")).Count >= 2);

        // P1-1：进入 Super 表面时先 MarkSeen 清零未读并通知，再同步导航清单，角标不会滞留。
        var superVm = Read("desktop", "Coax.Desktop", "ViewModels", "MainWindowViewModel.Superagent.cs");
        var show = MethodBody(superVm, "private void ShowSuperSurface(SessionRuntime runtime)");
        var seenAt = show.IndexOf("SuperSurfaceRouting.MarkSeen(runtime)", StringComparison.Ordinal);
        var notifyAt = show.IndexOf("OnPropertyChanged(nameof(HasSuperagentUnread))", StringComparison.Ordinal);
        var syncAt = show.IndexOf("SyncNavEntries();", StringComparison.Ordinal);
        Assert.True(seenAt >= 0 && notifyAt > seenAt && syncAt > notifyAt,
            "ShowSuperSurface 必须在 MarkSeen 与未读通知之后调用 SyncNavEntries()");
    }

    [Fact]
    public void X02_Visible_Labels_Use_Unified_Terms_And_Keep_English_Only_In_ToolTips()
    {
        string[] files =
        [
            Path.Combine("Views", "MainWindow.axaml"),
            Path.Combine("Views", "TodoPageView.axaml"),
            Path.Combine("Views", "AutomationPageView.axaml"),
            Path.Combine("Views", "AutomationToolsPanel.axaml"),
            Path.Combine("Views", "NotificationChannelsPageView.axaml"),
            Path.Combine("Views", "FileTreePanel.axaml"),
            Path.Combine("Views", "VpnPanel.axaml"),
            Path.Combine("Views", "AgentRunPageView.axaml"),
            Path.Combine("Views", "ContextUsagePanel.axaml"),
        ];
        string[] forbidden = ["Primary turn", "新进程 Tab", "新建对话", "脊柱"];
        foreach (var rel in files)
        {
            var visible = VisibleText(Read("desktop", "Coax.Desktop", rel));
            foreach (var term in forbidden)
                Assert.DoesNotContain(term, visible, StringComparison.Ordinal);
        }

        var xaml = Read("desktop", "Coax.Desktop", "Views", "MainWindow.axaml");
        Assert.Contains("Text=\"Goal\" ToolTip.Tip=\"GOAL\"", xaml);
        Assert.Contains("Text=\"Model\" ToolTip.Tip=\"MODEL\"", xaml);
        Assert.Contains("Text=\"Reasoning effort\" ToolTip.Tip=\"REASONING EFFORT\"", xaml);
        Assert.Contains("Text=\"agent\" ToolTip.Tip=\"AGENT\"", xaml);
        Assert.Contains("Content=\"Chat\" ToolTip.Tip=\"Chat\"", xaml);
        Assert.Contains("Content=\"Trajectory\" ToolTip.Tip=\"Trajectory\"", xaml);
        Assert.Contains("<TextBlock Text=\"Clear chat\" />", xaml);
        Assert.Contains("<TextBlock Text=\"New worker session\" />", xaml);
        Assert.Contains("Open another session tab on the same worker process", xaml);
        Assert.Contains("Clear this worker session's messages; keeps the process and tab", xaml);

        var overlays = Read("desktop", "Coax.Desktop", "ViewModels", "MainWindowViewModel.Overlays.cs");
        Assert.Contains("new CommandItem(\"New session\", \"Clears the transcript and starts this session over\", \"app\",", overlays);
        Assert.Contains("case \"New session\":", overlays);
        Assert.DoesNotContain("\"新进程 Tab\"", overlays);
        Assert.DoesNotContain("\"新建对话\"", overlays);

        var vpn = Read("desktop", "Coax.Desktop", "Views", "VpnPanel.axaml");
        foreach (var key in new[] { "enabled", "subscriptionUrl", "mixedPort", "externalController", "mode", "pid", "error" })
            Assert.Contains($"ToolTip.Tip=\"{key}\"", vpn);
        Assert.Contains("StringFormat='External controller {0}'", vpn);

        var auto = Read("desktop", "Coax.Desktop", "Views", "AutomationPageView.axaml");
        Assert.Contains("Text=\"Target primary job\" ToolTip.Tip=\"Formerly the Primary job\"", auto);
        Assert.Contains("Use 'After-turn Feishu push' preset", auto);
        var autoVm = Read("desktop", "Coax.Desktop", "ViewModels", "AutomationPageViewModel.cs");
        Assert.Contains("[\"Prompt / Script\", \"Toggle Main Job\"]", autoVm);
        Assert.Contains("[\"Scheduled\", \"After Turn\"]", autoVm);
        Assert.Contains("DraftName = \"Push Turn Answer\"", autoVm);
        var automation = Read("desktop", "Coax.Desktop", "Services", "AutomationService.cs");
        Assert.Contains("@all 只支持主回合触发", automation);
        Assert.DoesNotContain("Primary 触发", automation);
    }

    [Fact]
    public void X05_Empty_States_And_Headers_Avoid_Config_Paths()
    {
        string[] configTokens = ["agents.json", "tasks.json", "coax-channels.jsonc", "lark-cli", "oc_", ".exe"];
        var main = Read("desktop", "Coax.Desktop", "Views", "MainWindow.axaml");
        var settingsAt = main.IndexOf("Name=\"SettingsCard\"", StringComparison.Ordinal);
        Assert.True(settingsAt > 0);
        // 设置 / 诊断区是配置键的合法落点（SettingsPanelTests 已约束其可见文案），SettingsCard 之后的
        // 配置编辑器浮层（如「Agent 配置（~/.chatacp/agents.json）」）同属配置区白名单；此前的主窗口文案不得暴露配置路径。
        var mainVisible = VisibleText(main[..settingsAt]);
        foreach (var token in configTokens)
            Assert.DoesNotContain(token, mainVisible, StringComparison.Ordinal);
        Assert.Contains("Tool calls appear as collapsible steps.", main);

        string[] pages =
        [
            Path.Combine("Views", "TodoPageView.axaml"),
            Path.Combine("Views", "NotificationChannelsPageView.axaml"),
            Path.Combine("Views", "AutomationPageView.axaml"),
            Path.Combine("Views", "AutomationToolsPanel.axaml"),
            Path.Combine("Views", "FileTreePanel.axaml"),
            Path.Combine("Views", "VpnPanel.axaml"),
            Path.Combine("Views", "AgentRunPageView.axaml"),
        ];
        foreach (var rel in pages)
        {
            var visible = VisibleText(Read("desktop", "Coax.Desktop", rel));
            if (rel.EndsWith("VpnPanel.axaml", StringComparison.Ordinal))
            {
                // 白名单（P2-6）：VPN 高级配置的下载地址占位保留核心文件名与配置键提示，不属于空态 / 页头。
                Assert.Contains(VpnCorePlaceholder, visible);
                visible = visible.Replace(VpnCorePlaceholder, "", StringComparison.Ordinal);
            }
            foreach (var token in configTokens)
                Assert.DoesNotContain(token, visible, StringComparison.Ordinal);
        }

        var super = Read("desktop", "Coax.Desktop", "ViewModels", "MainWindowViewModel.Superagent.cs");
        Assert.Contains("The Super agent has no model yet: open Settings and pick one", super);
        Assert.Contains("public string ComposerInputTip => \"Model config: superagent.model in ~/.chatacp/agents.json\";", super);

        var todoVm = Read("desktop", "Coax.Desktop", "ViewModels", "Todo", "TodoPageViewModel.cs");
        Assert.Contains("Add a TODO; autopilot takes over after 30 minutes idle.", todoVm);
        Assert.Contains("EmptyTitle = hiddenByFilter ? \"No matching TODOs\" : \"Queue is empty\";", todoVm);
        var todoXaml = Read("desktop", "Coax.Desktop", "Views", "TodoPageView.axaml");
        Assert.Contains("ToolTip.Tip=\"Config: todoAutopilot.enabled in ~/.chatacp/agents.json\"", todoXaml);

        var chan = Read("desktop", "Coax.Desktop", "Views", "NotificationChannelsPageView.axaml");
        Assert.Contains("Create a channel, fill in the endpoint, then click Test to confirm delivery.", chan);
        Assert.Contains("Text=\"Endpoint (any one)\"", chan);
        Assert.Contains("Text=\"Chat ID\"", chan);
        Assert.Contains("Text=\"App ID\"", chan);
        Assert.Contains("Text=\"App secret\"", chan);
        Assert.Contains("Fill at least the endpoint or chat ID; the OpenAPI trio must be filled together.", chan);
        Assert.Contains("coax-channels.jsonc", chan);
        Assert.Contains("lark-cli", chan);

        var auto = Read("desktop", "Coax.Desktop", "Views", "AutomationPageView.axaml");
        Assert.Contains("No cross-workspace primary job yet; create one with the Prompt / Script action first.", auto);
        Assert.Contains("PlaceholderText=\"Task label; use this or the script\"", auto);
        Assert.Contains("ToolTip.Tip=\"The task list is in the workspace's .vscode/tasks.json\"", auto);

        var runVm = Read("desktop", "Coax.Desktop", "ViewModels", "AgentRunPageViewModel.cs");
        Assert.Contains("Terminal commands the agent runs through the host are listed here by turn; your own terminals are in the Terminal tab.", runVm);

        var tree = Read("desktop", "Coax.Desktop", "Views", "FileTreePanel.axaml");
        Assert.Contains("Files in this workspace are not loaded yet", tree);
        Assert.Contains("Use the button below to load the file list.", tree);
        Assert.Contains("Content=\"Load Files\"", tree);
    }

    [Fact]
    public void X07_Icon_Buttons_Have_ToolTip_And_Accessible_Name_And_Sidebar_Filter_Bindings()
    {
        var todo = Read("desktop", "Coax.Desktop", "Views", "TodoPageView.axaml");
        Assert.Equal(4, Regex.Matches(todo, Regex.Escape("AutomationProperties.Name=\"More actions\"")).Count);
        Assert.Equal(4, Regex.Matches(todo, Regex.Escape("ToolTip.Tip=\"More actions: ")).Count);
        Assert.Equal(3, Regex.Matches(todo, Regex.Escape("AutomationProperties.Name=\"Close drawer\"")).Count);

        var auto = Read("desktop", "Coax.Desktop", "Views", "AutomationPageView.axaml");
        Assert.Single(Regex.Matches(auto, Regex.Escape("AutomationProperties.Name=\"More actions\"")));
        Assert.Contains("ToolTip.Tip=\"More actions: enable, pause, delete task\"", auto);
        Assert.Single(Regex.Matches(auto, Regex.Escape("AutomationProperties.Name=\"Close drawer\"")));

        var chan = Read("desktop", "Coax.Desktop", "Views", "NotificationChannelsPageView.axaml");
        Assert.Single(Regex.Matches(chan, Regex.Escape("AutomationProperties.Name=\"More actions\"")));
        Assert.Contains("ToolTip.Tip=\"More actions: enable, disable, delete channel\"", chan);
        Assert.Single(Regex.Matches(chan, Regex.Escape("AutomationProperties.Name=\"Close drawer\"")));

        var main = Read("desktop", "Coax.Desktop", "Views", "MainWindow.axaml");
        foreach (var name in new[]
                 {
                     "Session history", "Export Markdown", "New session", "Restart agent", "Details pane",
                     "Expand sidebar", "Collapse sidebar", "Filter workspaces and sessions",
                 })
            Assert.Contains($"AutomationProperties.Name=\"{name}\"", main);
        Assert.Contains("Text=\"{Binding SidebarFilter}\"", main);
        Assert.Contains("PlaceholderText=\"Filter workspaces and sessions\"", main);
        Assert.Contains("ToolTip.Tip=\"Filter by name or path\"", main);
        Assert.Contains("IsVisible=\"{Binding Sidebar.FilterEmpty}\"", main);
        Assert.Contains("Text=\"No matching workspace or session\"", main);
        Assert.True(Regex.Matches(main, Regex.Escape("IsVisible=\"{Binding IsFilterVisible}\"")).Count >= 3);
    }

    [Fact]
    public void X08_Context_Donut_Is_Hover_Only_And_Panel_Is_Read_Only()
    {
        var main = Read("desktop", "Coax.Desktop", "Views", "MainWindow.axaml");
        Assert.Contains("<Border x:Name=\"ContextDonutHit\"", main);
        Assert.Contains("PointerEntered=\"OnContextDonutPointerEntered\"", main);
        Assert.Contains("PointerExited=\"OnContextDonutPointerExited\"", main);
        Assert.DoesNotContain("donutHitBtn", main);
        Assert.DoesNotContain("ToggleContextPanelCommand", main);
        Assert.DoesNotContain("ContextPanelPinned", main);
        Assert.DoesNotContain("上下文用量（Enter / Space 打开，Esc 关闭）", main);
        Assert.DoesNotContain("svc:FocusTrap.IsEnabled=\"{Binding ContextPanelPinned}\"", main);

        var panel = Read("desktop", "Coax.Desktop", "Views", "ContextUsagePanel.axaml");
        Assert.DoesNotContain("复制用量", panel);
        Assert.DoesNotContain("CopyContextUsageCommand", panel);
        Assert.DoesNotContain("<Button", panel);

        var nav = Read("desktop", "Coax.Desktop", "ViewModels", "MainWindowViewModel.Nav.cs");
        Assert.DoesNotContain("ContextPanelPinned", nav);
        Assert.DoesNotContain("ToggleContextPanel", nav);
        Assert.DoesNotContain("CloseContextPanel", nav);
        Assert.DoesNotContain("CopyContextUsage", nav);
        Assert.DoesNotContain("BuildCopyText", nav);

        var layout = Read("desktop", "Coax.Desktop", "Views", "MainWindow.LayoutPersistence.cs");
        Assert.DoesNotContain("ContextPanelPinned", layout);
        Assert.DoesNotContain("CloseContextPanelCommand", layout);
        Assert.Contains("e.Source is not Button && ComposerOf(e.Source)", layout);

        var flyout = Read("desktop", "Coax.Desktop", "Views", "MainWindow.FlyoutLayout.cs");
        Assert.DoesNotContain("ContextPanelPinned", flyout);
        Assert.Contains("TimeSpan.FromMilliseconds(140)", flyout);
        Assert.Contains("_vm.ContextPanelOpen = true;", flyout);
        Assert.Contains("_vm.ContextPanelOpen = false;", flyout);

        var trap = Read("desktop", "Coax.Desktop", "Services", "FocusTrap.cs");
        Assert.Contains("public void Detach()", trap);
        Assert.Contains("Traps.Remove(control);", trap);
        Assert.Contains("trap.Detach();", trap);
    }

    [Fact]
    public void X14_Loading_Text_Is_Shared_And_Suggestions_Only_Fill_Input()
    {
        var app = Read("desktop", "Coax.Desktop", "App.axaml");
        Assert.Contains("<sys:String x:Key=\"CoaxLoadingWorkspaceText\">Loading workspace…</sys:String>", app);

        var main = Read("desktop", "Coax.Desktop", "Views", "MainWindow.axaml");
        Assert.Equal(2, Regex.Matches(main, Regex.Escape("Text=\"{StaticResource CoaxLoadingWorkspaceText}\"")).Count);
        Assert.DoesNotContain("正在准备工作区", main);

        var vm = Read("desktop", "Coax.Desktop", "ViewModels", "MainWindowViewModel.cs");
        Assert.Contains("Survey this repository and point out the most valuable change to make first", vm);
        Assert.Contains("Explain the recent changes and call out the risks", vm);
        Assert.Contains("Write and run a workflow script (requires an existing workflow setup in the workspace)", vm);
        var use = MethodBody(vm, "private void UseSuggestion(");
        Assert.Contains("InputText = text;", use);
        Assert.DoesNotContain("Send", use);

        var overlays = Read("desktop", "Coax.Desktop", "ViewModels", "MainWindowViewModel.Overlays.cs");
        var workerUse = MethodBody(overlays, "private void UseWorkerSuggestion(");
        Assert.Contains("WorkerPrompt = text;", workerUse);
        Assert.DoesNotContain("Send", workerUse);
    }

    [Fact]
    public void X15_Settings_Diagnostics_Gate_And_Deferred_Facts_Are_Pinned()
    {
        var ui = Read("desktop", "Coax.Desktop", "ViewModels", "SettingsUi.cs");
        Assert.Contains("private void ResetDiagnosticsGate() => _workScheduler.SourceAttributionEnabled = false;", ui);
        Assert.Contains("if (value) RefreshSettingsFacts();", ui);

        var agent = Read("desktop", "Coax.Desktop", "ViewModels", "MainWindowViewModel.Agent.cs");
        Assert.Contains("DiagnosticsExpanded = false;", agent);
        Assert.Contains("ResetDiagnosticsGate();", agent);
        Assert.Contains("RefreshTerminalDirty();", agent);
        Assert.DoesNotContain("RefreshSettingsFacts()", MethodBody(agent, "partial void OnSettingsOpenChanged(bool value)"));

        var overlays = Read("desktop", "Coax.Desktop", "ViewModels", "MainWindowViewModel.Overlays.cs");
        Assert.Contains("if (SettingsOpen && DiagnosticsExpanded) RefreshSettingsFacts();", overlays);

        var probe = Read("desktop", "Coax.Desktop", "Views", "MainWindow.UiProbe.cs");
        Assert.Contains("settingsVm.WorkScheduler.SourceAttributionEnabled = false;", probe);
        Assert.Contains("var diagTextVisible =", probe);
        Assert.Contains("text.Contains(\"Host-only keys\", StringComparison.Ordinal)", probe);
        Assert.Contains("text.Contains(\"wci.llm\", StringComparison.Ordinal)", probe);
        Assert.Contains("!settingsVm.DiagnosticsExpanded &&", probe);
        Assert.Contains("!settingsVm.WorkScheduler.SourceAttributionEnabled &&", probe);
        Assert.Contains("!diagTextVisible);", probe);
    }

    [Fact]
    public void Markdown_RenderPhase_InvalidateMeasure_IsDeferredUntilAfterRender()
    {
        var view = Read("desktop", "Coax.Desktop", "Controls", "MarkdownView.cs");
        var renderStart = view.IndexOf("private void RenderCore(DrawingContext context)", StringComparison.Ordinal);
        var renderEnd = view.IndexOf("private void DrawBlock(", renderStart, StringComparison.Ordinal);
        Assert.True(renderStart > 0 && renderEnd > renderStart);
        var render = view[renderStart..renderEnd];
        Assert.Contains("_rendering = true;", render);
        Assert.Contains("_rendering = false;", render);
        var defer = view.IndexOf(
            "if (_rendering) Dispatcher.UIThread.Post(() => InvalidateMeasure(), DispatcherPriority.Background);",
            StringComparison.Ordinal);
        var sync = view.IndexOf("else InvalidateMeasure();", StringComparison.Ordinal);
        Assert.True(defer > 0 && sync > defer,
            "渲染期高度变化必须排到下一拍再 InvalidateMeasure，避免渲染过程内同步失效");
    }
}
