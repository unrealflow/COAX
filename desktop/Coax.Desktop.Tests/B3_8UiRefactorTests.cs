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
        "核心下载地址（mihomo.exe，https://…；主机须在 vpn.coreAllowedHosts 内，且需配置 vpn.coreSha256）";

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
        Assert.Contains("ToolTip.Tip=\"新建会话 (Ctrl+N)\"", xaml);
        Assert.Single(Regex.Matches(xaml, Regex.Escape("Command=\"{Binding NewSessionCommand}\"")));
        // 右栏开关两处同图标同文案。
        Assert.True(Regex.Matches(xaml, Regex.Escape("ToolTip.Tip=\"右栏 (Ctrl+Alt+B)\"")).Count >= 2);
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
        string[] forbidden = ["Primary", "GOAL", "MODEL", "REASONING EFFORT", "新进程 Tab", "新建对话", "脊柱"];
        foreach (var rel in files)
        {
            var visible = VisibleText(Read("desktop", "Coax.Desktop", rel));
            foreach (var term in forbidden)
                Assert.DoesNotContain(term, visible, StringComparison.Ordinal);
        }

        var xaml = Read("desktop", "Coax.Desktop", "Views", "MainWindow.axaml");
        Assert.Contains("Text=\"目标\" ToolTip.Tip=\"GOAL\"", xaml);
        Assert.Contains("Text=\"模型\" ToolTip.Tip=\"MODEL\"", xaml);
        Assert.Contains("Text=\"推理强度\" ToolTip.Tip=\"REASONING EFFORT\"", xaml);
        Assert.Contains("Text=\"agent\" ToolTip.Tip=\"AGENT\"", xaml);
        Assert.Contains("Content=\"对话\" ToolTip.Tip=\"Chat\"", xaml);
        Assert.Contains("Content=\"轨迹\" ToolTip.Tip=\"Trajectory\"", xaml);
        Assert.Contains("<TextBlock Text=\"清空当前对话\" />", xaml);
        Assert.Contains("<TextBlock Text=\"新建 worker 会话\" />", xaml);
        Assert.Contains("在同一个 worker 进程上再开一个会话标签", xaml);
        Assert.Contains("清空这条 worker 会话的消息，进程与标签保留", xaml);

        var overlays = Read("desktop", "Coax.Desktop", "ViewModels", "MainWindowViewModel.Overlays.cs");
        Assert.Contains("new CommandItem(\"新建会话\", \"清空会话流并重新开始当前会话\", \"app\",", overlays);
        Assert.Contains("case \"新建会话\":", overlays);
        Assert.DoesNotContain("\"新进程 Tab\"", overlays);
        Assert.DoesNotContain("\"新建对话\"", overlays);

        var vpn = Read("desktop", "Coax.Desktop", "Views", "VpnPanel.axaml");
        foreach (var key in new[] { "enabled", "subscriptionUrl", "mixedPort", "externalController", "mode", "pid", "error" })
            Assert.Contains($"ToolTip.Tip=\"{key}\"", vpn);
        Assert.Contains("StringFormat='外部控制端口 {0}'", vpn);

        var auto = Read("desktop", "Coax.Desktop", "Views", "AutomationPageView.axaml");
        Assert.Contains("Text=\"目标主作业\" ToolTip.Tip=\"原名 Primary 作业\"", auto);
        Assert.Contains("使用「主回合推飞书」预设", auto);
        var autoVm = Read("desktop", "Coax.Desktop", "ViewModels", "AutomationPageViewModel.cs");
        Assert.Contains("[\"提示词 / 脚本\", \"启停主作业\"]", autoVm);
        Assert.Contains("[\"定时\", \"主回合后\"]", autoVm);
        Assert.Contains("DraftName = \"主回合推飞书\"", autoVm);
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
        Assert.Contains("工具调用会以可折叠的步骤行显示。", main);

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
        Assert.Contains("Super agent 还没选模型：打开「设置」选一个可用模型", super);
        Assert.Contains("public string ComposerInputTip => \"模型配置位置：~/.chatacp/agents.json 的 superagent.model\";", super);

        var todoVm = Read("desktop", "Coax.Desktop", "ViewModels", "Todo", "TodoPageViewModel.cs");
        Assert.Contains("新建一条 TODO；无人操作 30 分钟后自动驾驶会接管。", todoVm);
        Assert.Contains("EmptyTitle = hiddenByFilter ? \"没有匹配的 TODO\" : \"队列为空\";", todoVm);
        var todoXaml = Read("desktop", "Coax.Desktop", "Views", "TodoPageView.axaml");
        Assert.Contains("ToolTip.Tip=\"配置位置：~/.chatacp/agents.json 的 todoAutopilot.enabled\"", todoXaml);

        var chan = Read("desktop", "Coax.Desktop", "Views", "NotificationChannelsPageView.axaml");
        Assert.Contains("新建一个渠道，填好接收地址后点「测试」确认能收到消息。", chan);
        Assert.Contains("Text=\"接收地址（任选其一）\"", chan);
        Assert.Contains("Text=\"群标识\"", chan);
        Assert.Contains("Text=\"应用 ID\"", chan);
        Assert.Contains("Text=\"应用密钥\"", chan);
        Assert.Contains("至少填接收地址或群标识；应用方式三项要一起填。", chan);
        Assert.Contains("coax-channels.jsonc", chan);
        Assert.Contains("lark-cli", chan);

        var auto = Read("desktop", "Coax.Desktop", "Views", "AutomationPageView.axaml");
        Assert.Contains("还没有跨工作区的主作业；先在「提示词 / 脚本」动作里创建一个。", auto);
        Assert.Contains("PlaceholderText=\"填任务标签；与脚本二选一\"", auto);
        Assert.Contains("ToolTip.Tip=\"任务表位于工作区的 .vscode/tasks.json\"", auto);

        var runVm = Read("desktop", "Coax.Desktop", "ViewModels", "AgentRunPageViewModel.cs");
        Assert.Contains("agent 让宿主代跑的终端命令会按轮次列在这里；你自己开的终端在「终端」页签。", runVm);

        var tree = Read("desktop", "Coax.Desktop", "Views", "FileTreePanel.axaml");
        Assert.Contains("还没有加载这个工作区的文件", tree);
        Assert.Contains("点下面的按钮读取文件列表。", tree);
        Assert.Contains("Content=\"加载文件\"", tree);
    }

    [Fact]
    public void X07_Icon_Buttons_Have_ToolTip_And_Accessible_Name_And_Sidebar_Filter_Bindings()
    {
        var todo = Read("desktop", "Coax.Desktop", "Views", "TodoPageView.axaml");
        Assert.Equal(4, Regex.Matches(todo, Regex.Escape("AutomationProperties.Name=\"更多操作\"")).Count);
        Assert.Equal(4, Regex.Matches(todo, Regex.Escape("ToolTip.Tip=\"更多操作：")).Count);
        Assert.Equal(3, Regex.Matches(todo, Regex.Escape("AutomationProperties.Name=\"关闭抽屉\"")).Count);

        var auto = Read("desktop", "Coax.Desktop", "Views", "AutomationPageView.axaml");
        Assert.Single(Regex.Matches(auto, Regex.Escape("AutomationProperties.Name=\"更多操作\"")));
        Assert.Contains("ToolTip.Tip=\"更多操作：启用 / 暂停 / 删除任务\"", auto);
        Assert.Single(Regex.Matches(auto, Regex.Escape("AutomationProperties.Name=\"关闭抽屉\"")));

        var chan = Read("desktop", "Coax.Desktop", "Views", "NotificationChannelsPageView.axaml");
        Assert.Single(Regex.Matches(chan, Regex.Escape("AutomationProperties.Name=\"更多操作\"")));
        Assert.Contains("ToolTip.Tip=\"更多操作：启用 / 停用 / 删除渠道\"", chan);
        Assert.Single(Regex.Matches(chan, Regex.Escape("AutomationProperties.Name=\"关闭抽屉\"")));

        var main = Read("desktop", "Coax.Desktop", "Views", "MainWindow.axaml");
        foreach (var name in new[]
                 {
                     "会话历史", "导出 Markdown", "新建会话", "重启 agent", "右栏",
                     "展开左侧栏", "折叠左侧栏", "筛选工作区与会话",
                 })
            Assert.Contains($"AutomationProperties.Name=\"{name}\"", main);
        Assert.Contains("Text=\"{Binding SidebarFilter}\"", main);
        Assert.Contains("PlaceholderText=\"筛选工作区与会话\"", main);
        Assert.Contains("ToolTip.Tip=\"按名称或路径筛选工作区与会话\"", main);
        Assert.Contains("IsVisible=\"{Binding Sidebar.FilterEmpty}\"", main);
        Assert.Contains("Text=\"没有匹配的工作区或会话\"", main);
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
        Assert.Contains("<sys:String x:Key=\"CoaxLoadingWorkspaceText\">正在载入工作区…</sys:String>", app);

        var main = Read("desktop", "Coax.Desktop", "Views", "MainWindow.axaml");
        Assert.Equal(2, Regex.Matches(main, Regex.Escape("Text=\"{StaticResource CoaxLoadingWorkspaceText}\"")).Count);
        Assert.DoesNotContain("正在准备工作区", main);

        var vm = Read("desktop", "Coax.Desktop", "ViewModels", "MainWindowViewModel.cs");
        Assert.Contains("帮我梳理这个仓库，指出最值得先改的一处", vm);
        Assert.Contains("解释刚才的改动，指出其中的风险", vm);
        Assert.Contains("写一个工作流脚本并跑一遍（需要工作区里已有可用的工作流配置）", vm);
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
        Assert.Contains("text.Contains(\"宿主专用键\", StringComparison.Ordinal)", probe);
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
