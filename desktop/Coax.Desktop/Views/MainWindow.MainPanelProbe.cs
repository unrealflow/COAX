#if COAX_PROBE
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Coax.Desktop.Controls;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Mail;
using Coax.Desktop.Services.Notifications;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

/// <summary>
/// 主面板路由验收探针（<c>COAX_PROBE_MAINPANEL=1</c>，场景 <c>probe.ps1 shot mainpanel</c>）：
/// <list type="number">
/// <item>MP1 右栏此前打开 → 打开 TODO：details 列宽 0、ChatSplitter 与 DetailsFrame 隐藏、仅 mainPanel:todo 可见。</item>
/// <item>MP2 点自动化：TODO 隐藏、仅 mainPanel:automation 可见。</item>
/// <item>MP3 回 Conversation：右栏宽度与页签恢复、页面不可见。</item>
/// <item>MP4 顶层页打开时点当前会话 / 打开文件 / Super 入口：回 Conversation 且动作生效。</item>
/// <item>MP5 1024 / 980 窄窗各开一次页面：不横向溢出、右栏不高占中栏。</item>
/// <item>MP6 页面三钮存在、命中可点、最小化命令真的执行（可见性按当前窗口）。</item>
/// <item>MP10 / MP11 TODO 页打开时切到另一工作区再切回：主面板保持、TODO 页按所属 state 重绑、页面仍可见。</item>
/// </list>
/// 只走生产命令（ToggleTodoPage / ToggleAutomationPage / OpenAgent / ShowFilesPane / ActivateAgent），不另建路径。
/// 报告写 <c>90-mainpanel.probe.txt</c>；自接线路径用 <c>COAX_PROBE_MAINPANEL_OUT</c> /
/// <c>COAX_PROBE_MAINPANEL_EXIT</c>，给 <c>--shot</c> 时由 CaptureEvidenceAsync 的同一分发调用。
/// </summary>
public partial class MainWindow
{
    private const string MainPanelProbeFile = "90-mainpanel.probe.txt";
    private const string MainPanelProbeTrigger = "COAX_PROBE_MAINPANEL";
    private const string MainPanelProbeOut = "COAX_PROBE_MAINPANEL_OUT";
    private const string MainPanelProbeExit = "COAX_PROBE_MAINPANEL_EXIT";

    private static readonly string[] CaptionIds = ["CaptionMinimize", "CaptionMaximize", "CloseButton"];

    /// <summary>自接线：无 <c>--shot</c> 时窗口出现、VM 就位后跑；有 <c>--shot</c> 交给证据分发。</summary>
    private static void MainPanelProbeWire()
    {
        if (Environment.GetEnvironmentVariable(MainPanelProbeTrigger) != "1" ||
            Program.ShotDirectory is { Length: > 0 })
            return;
        try
        {
            Dispatcher.UIThread.Post(() => _ = MainPanelProbeBootstrapAsync(), DispatcherPriority.Background);
        }
        catch (Exception)
        {
            // 非 Avalonia 宿主（设计器 / 单测直接 new MainWindow）：探针不接。
        }
    }

    private static async Task MainPanelProbeBootstrapAsync()
    {
        var dir = MainPanelProbeResolveOutDir();
        Directory.CreateDirectory(dir);
        Console.WriteLine("[mainpanel] out=" + dir);
        try
        {
            for (var i = 0; i < 900; i++)
            {
                if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime
                        { MainWindow: MainWindow window } &&
                    window._vm is { } vm && !string.IsNullOrWhiteSpace(vm.Cwd))
                {
                    try
                    {
                        await window.RunMainPanelProbeAsync(dir);
                    }
                    catch (Exception ex)
                    {
                        WriteMainPanelProbeReport(dir,
                            "[MP0].assert.bootstrap fail " + ex.GetType().Name + ": " + ex.Message + "\n" +
                            (ex.StackTrace ?? "") + "\n[MP99] RESULT: FAIL\n");
                    }
                    finally
                    {
                        var exit = Program.ShotExit ||
                                   Environment.GetEnvironmentVariable(MainPanelProbeExit) == "1";
                        if (exit) Dispatcher.UIThread.Post(window.Close);
                    }
                    return;
                }
                await Task.Delay(100);
            }
            WriteMainPanelProbeReport(dir, "[MP0].assert.bootstrap fail 120 s 内没有等到 MainWindow 的 VM\n");
        }
        catch (Exception ex)
        {
            WriteMainPanelProbeReport(dir,
                "[MP0].assert.bootstrap fail " + ex.GetType().Name + ": " + ex.Message + "\n");
        }
    }

    private static string MainPanelProbeResolveOutDir()
    {
        var dir = Environment.GetEnvironmentVariable(MainPanelProbeOut);
        if (string.IsNullOrWhiteSpace(dir)) dir = Program.ShotDirectory;
        if (string.IsNullOrWhiteSpace(dir))
            dir = Path.Combine(Path.GetTempPath(), "coax-mainpanel-out-" + Guid.NewGuid().ToString("N")[..8]);
        return Path.GetFullPath(dir);
    }

    private static void WriteMainPanelProbeReport(string dir, string text)
    {
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, MainPanelProbeFile), text);
        }
        catch (Exception)
        {
            // 证据目录不可写不影响应用退出。
        }
    }

    // ───────────────────────────── 探针主体 ─────────────────────────────

    // 页面玻璃取证：BackdropGlass.FrostProbe 直接反映壁纸 alpha / 模糊半径 / 洗色是否落到画面上。
    private void AddPageGlassInfo(List<string> lines, string id, string hostName)
    {
        if (FindNamed<ContentControl>(hostName) is not { } host)
        {
            lines.Add($"[{id}/glass] host={hostName} <null>");
            return;
        }
        BackdropGlass? glass = null;
        foreach (var v in host.GetVisualDescendants())
        {
            if (v is BackdropGlass { Classes: { } cls } g && cls.Contains("glassLayer"))
            {
                glass = g;
                break;
            }
        }
        lines.Add(glass is null
            ? $"[{id}/glass] host={hostName} glass=<null>"
            : FormattableString.Invariant(
                $"[{id}/glass] host={hostName} artOpacity={glass.ArtOpacity:0.##} blur={glass.BlurRadius:0.##} frost={glass.FrostProbe}"));
    }

    // 页面样式取证：回读本轮新增的交互过渡 / 等宽数字 / 去嵌套边框是否真的命中（选择器失配是静默的）。
    private void AddPageStyleInfo(List<string> lines, string id, string hostName)
    {
        if (FindNamed<ContentControl>(hostName) is not { } host)
        {
            lines.Add($"[{id}/style] host={hostName} <null>");
            return;
        }
        var descendants = host.GetVisualDescendants().ToList();
        var borders = descendants.OfType<Border>().ToList();
        var buttons = descendants.OfType<Button>().ToList();
        var meta = descendants.OfType<TextBlock>()
            .FirstOrDefault(t => t.Classes.Contains("meta") && t.FontFeatures is { Count: > 0 });
        var tool = buttons.FirstOrDefault(b => b.Classes.Contains("tool"));
        var iconBtn = buttons.FirstOrDefault(b => b.Classes.Contains("iconBtn"));
        var listRow = borders.FirstOrDefault(b => b.Classes.Contains("listRow"));
        var emptyBox = borders.FirstOrDefault(b => b.Classes.Contains("emptyBox"));
        var emptyIcon = borders.FirstOrDefault(b => b.Classes.Contains("emptyIcon"));
        var rowIcon = borders.FirstOrDefault(b => b.Classes.Contains("rowIcon"));
        var tnum = meta?.FontFeatures?.Any(f => f.Tag == "tnum" && f.Value == 1) == true;
        var emptyBoxBorder = emptyBox is null ? "-" : emptyBox.BorderThickness.Left.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var emptyIconBorder = emptyIcon is null ? "-" : emptyIcon.BorderThickness.Left.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var rowIconBorder = rowIcon is null ? "-" : rowIcon.BorderThickness.Left.ToString(System.Globalization.CultureInfo.InvariantCulture);
        lines.Add(FormattableString.Invariant(
            $"[{id}/style] host={hostName} noMotion={Classes.Contains("noMotion")} motion={MotionPolicy.Enabled} tnum={tnum} toolTrans={tool?.Transitions?.Count ?? -1} iconBtnTrans={iconBtn?.Transitions?.Count ?? -1} listRowTrans={listRow?.Transitions?.Count ?? -1} emptyBoxBorder={emptyBoxBorder} emptyIconBorder={emptyIconBorder} rowIconBorder={rowIconBorder}"));
    }

    // 动效开启态回读：设置关闭动效时窗口带 noMotion，过渡按设计清空；
    // 这里切到开态确认选择器真的把过渡挂上，读完还原原状态。
    private async Task AddMotionStyleInfoAsync(List<string> lines, string id, string hostName)
    {
        if (_vm is null || FindNamed<ContentControl>(hostName) is not { } host)
        {
            lines.Add($"[{id}/style.motion] host={hostName} <null>");
            return;
        }
        var wasEnabled = _vm.MotionEnabled;
        if (!wasEnabled)
        {
            await Dispatcher.UIThread.InvokeAsync(() => _vm.MotionEnabled = true);
            await Task.Delay(150);
        }
        var descendants = host.GetVisualDescendants().ToList();
        var tool = descendants.OfType<Button>().FirstOrDefault(b => b.Classes.Contains("tool"));
        var iconBtn = descendants.OfType<Button>().FirstOrDefault(b => b.Classes.Contains("iconBtn"));
        var listRow = descendants.OfType<Border>().FirstOrDefault(b => b.Classes.Contains("listRow"));
        lines.Add(FormattableString.Invariant(
            $"[{id}/style.motion] host={hostName} noMotion={Classes.Contains("noMotion")} toolTrans={tool?.Transitions?.Count ?? -1} iconBtnTrans={iconBtn?.Transitions?.Count ?? -1} listRowTrans={listRow?.Transitions?.Count ?? -1}"));
        if (!wasEnabled)
        {
            await Dispatcher.UIThread.InvokeAsync(() => _vm.MotionEnabled = false);
            await Task.Delay(80);
        }
    }

    private async Task RunMainPanelProbeAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        var lines = new List<string>();
        var passed = 0;
        var failed = 0;
        void Add(string text) => lines.Add(text);
        void Check(string id, bool ok, string detail)
        {
            if (ok) passed++;
            else failed++;
            Add($"[{id}].assert.{id[(id.IndexOf('/') + 1)..]} {(ok ? "pass" : "fail")} {detail}");
        }
        void Save() => WriteMainPanelProbeReport(dir, string.Join('\n', lines) + Environment.NewLine);

        var vm = _vm;
        for (var i = 0; i < 200 && (vm is null || string.IsNullOrWhiteSpace(vm.Cwd)); i++)
        {
            await Task.Delay(100);
            vm = _vm;
        }
        Add("# 主面板路由验收（TODO / 自动化）：互斥、右栏释放与恢复、导航回退、窄窗、窗口三钮");
        Add($"time={DateTime.Now:yyyy-MM-dd HH:mm:ss} pid={Environment.ProcessId}");
        if (vm is null)
        {
            Add("[MP0].assert.vm fail vm=<null>");
            Save();
            return;
        }
        Save();

        // 起始状态：1440 宽、右栏打开、非最大化。
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            Width = 1440;
            vm.DetailsMaximized = false;
            vm.DetailsOpen = true;
        });
        await Task.Delay(900);
        var baseline = await MeasureMainPanelAsync();
        var baselineTab = vm.DetailsTab;
        Check("MP0/base", baseline.DetailsWidth > 0 && baseline.SplitterVisible && baseline.DetailsVisible &&
                         baseline.ConversationVisible,
            "panel=" + vm.CurrentMainPanel + " " + baseline.Describe());

        // ── MP1：打开 TODO ──
        await Dispatcher.UIThread.InvokeAsync(() => vm.ToggleTodoPageCommand.Execute(null));
        await Task.Delay(800);
        var todo = await MeasureMainPanelAsync();
        Check("MP1/todo",
            vm.CurrentMainPanel == MainPanel.Todo &&
            todo.DetailsWidth == 0 && !todo.SplitterVisible && !todo.DetailsVisible &&
            todo.TodoVisible && !todo.AutomationVisible && !todo.ConversationVisible &&
            todo.VisibleMainPanels == 1,
            "panel=" + vm.CurrentMainPanel + " " + todo.Describe());
        await ShotAsync(dir, "90-mainpanel-todo");
        await DumpTreeAsync(dir, "90-mainpanel-todo");
        AddPageGlassInfo(lines, "MP1", "TodoPageHost");
        AddPageStyleInfo(lines, "MP1", "TodoPageHost");
        Save();

        // ── MP2：点自动化（从 TODO 直接切） ──
        await Dispatcher.UIThread.InvokeAsync(() => vm.ToggleAutomationPageCommand.Execute(null));
        await Task.Delay(800);
        var automation = await MeasureMainPanelAsync();
        Check("MP2/automation",
            vm.CurrentMainPanel == MainPanel.Automation &&
            automation.DetailsWidth == 0 && !automation.SplitterVisible && !automation.DetailsVisible &&
            !automation.TodoVisible && automation.AutomationVisible && !automation.ConversationVisible &&
            automation.VisibleMainPanels == 1,
            "panel=" + vm.CurrentMainPanel + " " + automation.Describe());
        await ShotAsync(dir, "90-mainpanel-automation");
        await DumpTreeAsync(dir, "90-mainpanel-automation");
        AddPageGlassInfo(lines, "MP2", "AutomationPageHost");
        AddPageStyleInfo(lines, "MP2", "AutomationPageHost");
        Save();

        // ── MP3：返回 Conversation，右栏宽度 / 页签恢复 ──
        await Dispatcher.UIThread.InvokeAsync(() => vm.ToggleAutomationPageCommand.Execute(null));
        await Task.Delay(800);
        var restored = await MeasureMainPanelAsync();
        Check("MP3/conversation",
            vm.CurrentMainPanel == MainPanel.Conversation && vm.DetailsOpen &&
            Math.Abs(restored.DetailsWidth - baseline.DetailsWidth) <= 0.5 &&
            restored.SplitterVisible && restored.DetailsVisible && restored.ConversationVisible &&
            !restored.TodoVisible && !restored.AutomationVisible &&
            restored.DetailsTabCount == baseline.DetailsTabCount && restored.DetailsTab == baselineTab,
            "panel=" + vm.CurrentMainPanel + " tabs=" + restored.DetailsTabCount + "/" + baseline.DetailsTabCount +
            " tab=" + restored.DetailsTab + "/" + baselineTab + " " + restored.Describe());
        await ShotAsync(dir, "90-mainpanel-conversation");
        await DumpTreeAsync(dir, "90-mainpanel-conversation");
        Save();

        // ── MP4：顶层页打开时导航动作回 Conversation 且动作生效 ──
        var tab = vm.SessionTabs.FirstOrDefault();
        if (tab is null)
        {
            await vm.ProbeNewSessionAsync();
            for (var i = 0; i < 150 && vm.SessionTabs.Count == 0; i++) await Task.Delay(100);
            tab = vm.SessionTabs.FirstOrDefault();
        }
        await Dispatcher.UIThread.InvokeAsync(() => vm.ToggleTodoPageCommand.Execute(null));
        await Task.Delay(500);
        if (tab is not null) await Dispatcher.UIThread.InvokeAsync(() => vm.OpenAgentCommand.Execute(tab));
        await Task.Delay(700);
        Check("MP4/session",
            tab is not null && vm.CurrentMainPanel == MainPanel.Conversation && !vm.TodoPageOpen &&
            string.Equals(vm.ProbeActiveLocalId, tab.LocalId, StringComparison.Ordinal),
            $"panel={vm.CurrentMainPanel} tab={(tab is null ? "<null>" : tab.LocalId)} " +
            $"active={vm.ProbeActiveLocalId}");

        await Dispatcher.UIThread.InvokeAsync(() => vm.ToggleTodoPageCommand.Execute(null));
        await Task.Delay(500);
        await Dispatcher.UIThread.InvokeAsync(() => vm.ShowFilesPane());
        await Task.Delay(800);
        var fileNav = await MeasureMainPanelAsync();
        Check("MP4/file",
            vm.CurrentMainPanel == MainPanel.Conversation && vm.DetailsOpen && fileNav.DetailsVisible &&
            fileNav.DetailsTab == 1,
            $"panel={vm.CurrentMainPanel} detailsOpen={vm.DetailsOpen} tab={vm.DetailsTab} " +
            $"details={fileNav.DetailsWidth:0.#}");

        await Dispatcher.UIThread.InvokeAsync(() => vm.ToggleTodoPageCommand.Execute(null));
        await Task.Delay(500);
        await Dispatcher.UIThread.InvokeAsync(() => vm.ActivateAgentCommand.Execute(null));
        await Task.Delay(900);
        var superIn = vm.IsSuperSurface;
        Check("MP4/super",
            vm.CurrentMainPanel == MainPanel.Conversation && superIn,
            $"panel={vm.CurrentMainPanel} super={superIn}");
        // 回到工作区会话，避免后面窄窗 / 三钮检查停在 Super 表面。
        if (tab is not null)
            await Dispatcher.UIThread.InvokeAsync(() => vm.ActivateSessionTabCommand.Execute(tab));
        await Task.Delay(700);
        Save();

        // ── MP5：1024 / 980 窄窗各开一次页面 ──
        foreach (var narrowWidth in new[] { 1024, 980 })
        {
            await Dispatcher.UIThread.InvokeAsync(() => { Width = narrowWidth; vm.DetailsOpen = true; });
            await Task.Delay(900);
            await Dispatcher.UIThread.InvokeAsync(() => vm.ToggleTodoPageCommand.Execute(null));
            await Task.Delay(900);
            var narrow = await MeasureMainPanelAsync();
            // 页面宿主（中栏）不得宽过中栏，也不得把右栏重新占回来。
            var fits = narrow.PageHostWidth > 0 && narrow.PageHostWidth <= narrow.CenterWidth + 0.5;
            Check($"MP5/narrow-{narrowWidth}",
                vm.CurrentMainPanel == MainPanel.Todo && narrow.DetailsWidth == 0 && !narrow.SplitterVisible &&
                !narrow.DetailsVisible && narrow.TodoVisible && fits,
                $"panel={vm.CurrentMainPanel} " + narrow.Describe());
            await ShotAsync(dir, $"90-mainpanel-narrow-{narrowWidth}");
            Save();
            await Dispatcher.UIThread.InvokeAsync(() => vm.ToggleTodoPageCommand.Execute(null));
            await Task.Delay(500);
        }
        await Dispatcher.UIThread.InvokeAsync(() => { Width = 1440; vm.DetailsOpen = true; });
        await Task.Delay(900);

        // ── MP6：页面三钮存在、命中可点、最小化命令真的执行 ──
        await Dispatcher.UIThread.InvokeAsync(() => vm.ToggleTodoPageCommand.Execute(null));
        await Task.Delay(800);
        var captions = await MeasureMainPanelAsync();
        var captionOk = captions.CaptionVisible == CaptionIds.Length &&
                        captions.CaptionIdOrder == string.Join(",", CaptionIds) &&
                        captions.CaptionEnabled && captions.CaptionHitTest &&
                        captions.TitleStripHeight is > 41 and < 43;
        Check("MP6/captions", captionOk,
            $"strip={captions.TitleStripHeight:0.#} captions={captions.CaptionVisible} " +
            $"ids='{captions.CaptionIdOrder}' enabled={captions.CaptionEnabled} hit={captions.CaptionHitTest}");
        // 最小化命令真的执行（Click 处理器非空）→ 恢复窗口态。
        var minimize = await Dispatcher.UIThread.InvokeAsync(() =>
            this.GetVisualDescendants().OfType<Button>().FirstOrDefault(b =>
                b.IsEffectivelyVisible && AutomationProperties.GetAutomationId(b) == "CaptionMinimize"));
        await Dispatcher.UIThread.InvokeAsync(() =>
            minimize?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
        await Task.Delay(500);
        var minimized = WindowState == WindowState.Minimized;
        await Dispatcher.UIThread.InvokeAsync(() => WindowState = WindowState.Normal);
        await Task.Delay(700);
        Check("MP6/minimize-command", minimized && WindowState == WindowState.Normal,
            $"minimized={minimized} restored={WindowState == WindowState.Normal}");
        Save();

        // ── MP12：邮箱面板（账户 / 规则两块渲染、编辑器可展开） ──
        var home = SharedConfig.Home;
        var accountPath = MailFiles.Config(home);
        var rulesPath = MailFiles.Rules(home);
        var hadAccount = File.Exists(accountPath);
        var hadRules = File.Exists(rulesPath);
        var backupAccount = hadAccount ? File.ReadAllText(accountPath) : null;
        var backupRules = hadRules ? File.ReadAllText(rulesPath) : null;
        try
        {
            MailStore.SaveAccounts(home,
            [
                new MailAccount("probe", "Probe mailbox", "probe@example.com", "imap.example.com", 993,
                    "ssl", "password", "probe@example.com", "probe-secret", ""),
            ]);
            MailStore.SaveRules(home,
            [
                new MailRule("probe-rule", "Probe rule", true, 10,
                    new MailMatch("billing@", "", "", [], false, [], ""), "text",
                    MailPrompt.DefaultTemplate, new MailTarget(MailTarget.Super, "", ""),
                    MailRule.PolicyAuto, true, 0),
            ]);
            await Dispatcher.UIThread.InvokeAsync(() => vm.ToggleMailPageCommand.Execute(null));
            // 面板数据来自 Coax.MailService 子进程：等懒启动 + 握手 + 首次工具往返。
            await Task.Delay(2500);
            var mail = await MeasureMainPanelAsync();
            var rows = await Dispatcher.UIThread.InvokeAsync(() =>
                vm.MailPage is { } page ? page.Accounts.Count + "/" + page.Rules.Count : "<null>");
            var pageInfo = await Dispatcher.UIThread.InvokeAsync(() =>
                vm.MailPage is { } page ? page.StatusText + " | " + page.ConfigError : "<null>");
            var editor = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (vm.MailPage is not { } page || page.Accounts.Count == 0 || page.Rules.Count == 0) return false;
                page.EditRuleCommand.Execute(page.Rules[0]);
                page.EditAccountCommand.Execute(page.Accounts[0]);
                return page.IsEditingAccount && page.AccountEditorTitle.Contains("probe", StringComparison.Ordinal);
            });
            await Task.Delay(400);
            var draftFields = await Dispatcher.UIThread.InvokeAsync(() =>
                this.GetVisualDescendants().OfType<TextBox>().Count(t => t.IsEffectivelyVisible &&
                    t.Text is { } text && text.Contains("probe", StringComparison.OrdinalIgnoreCase)));
            var browse = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (vm.MailPage is not { } page) return "null";
                var combo = this.GetVisualDescendants().OfType<ComboBox>()
                    .FirstOrDefault(c => AutomationProperties.GetAutomationId(c) == "mail:browse:account");
                return $"combo={combo?.IsEffectivelyVisible} selected={page.SelectedBrowseAccount?.Id} " +
                       $"todoTarget={page.TargetOptions.Contains(MailTarget.Todo)}";
            });
            var browseOk = browse.Contains("combo=True", StringComparison.Ordinal) &&
                           browse.Contains("selected=probe", StringComparison.Ordinal) &&
                           browse.Contains("todoTarget=True", StringComparison.Ordinal);
            Check("MP12/mail",
                vm.CurrentMainPanel == MainPanel.Mail && mail.MailVisible && mail.DetailsWidth == 0 &&
                !mail.DetailsVisible && mail.VisibleMainPanels == 1 && rows == "1/1" && editor && draftFields > 0 &&
                browseOk,
                $"panel={vm.CurrentMainPanel} rows={rows} editor={editor} draftFields={draftFields} " +
                $"browse[{browse}] page='{pageInfo}' " + mail.Describe());
            await ShotAsync(dir, "90-mainpanel-mail");
        AddPageGlassInfo(lines, "MP12", "MailPageHost");
        AddPageStyleInfo(lines, "MP12", "MailPageHost");
        await AddMotionStyleInfoAsync(lines, "MP12", "MailPageHost");
            await DumpTreeAsync(dir, "90-mainpanel-mail");
            Save();
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() => vm.ToggleMailPageCommand.Execute(null));
            await Task.Delay(300);
            try
            {
                if (hadAccount) File.WriteAllText(accountPath, backupAccount!);
                else if (File.Exists(accountPath)) File.Delete(accountPath);
                if (hadRules) File.WriteAllText(rulesPath, backupRules!);
                else if (File.Exists(rulesPath)) File.Delete(rulesPath);
            }
            catch (Exception ex)
            {
                Add($"[CLEANUP] mail fixtures restore failed {ex.GetType().Name}: {ex.Message}");
            }
        }

        // ── MP13：通知渠道页（行列表容器 + 启停胶囊 + 行尾 ⋯） ──
        var channelsPath = FeishuChannelStore.FilePath;
        var hadChannels = File.Exists(channelsPath);
        var backupChannels = hadChannels ? File.ReadAllText(channelsPath) : null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(channelsPath)!);
            File.WriteAllText(channelsPath, """
                // probe fixture
                {
                  "channels": [
                    { "name": "probe-ops", "webhook": "https://example.com/hook/ops", "enabled": true },
                    { "name": "probe-lark", "domain": "lark", "chatId": "oc_probe", "appId": "cli_probe", "appSecret": "probe-secret", "enabled": false }
                  ]
                }
                """);
            await Dispatcher.UIThread.InvokeAsync(() => vm.ToggleChannelsPageCommand.Execute(null));
            await Task.Delay(600);
            var channels = await MeasureMainPanelAsync();
            var channelRows = await Dispatcher.UIThread.InvokeAsync(() =>
                this.GetVisualDescendants().OfType<Border>()
                    .Count(b => b.IsEffectivelyVisible &&
                                (AutomationProperties.GetAutomationId(b) ?? "").StartsWith("channel:", StringComparison.Ordinal)));
            var channelCount = await Dispatcher.UIThread.InvokeAsync(() =>
                vm.NotificationChannelsPage is { } page ? page.Channels.Count : -1);
            Check("MP13/channels",
                vm.CurrentMainPanel == MainPanel.Channels && channels.ChannelsVisible && channels.DetailsWidth == 0 &&
                !channels.DetailsVisible && channels.VisibleMainPanels == 1 &&
                channelRows == 2 && channelCount == 2,
                $"panel={vm.CurrentMainPanel} rows={channelRows} model={channelCount} " + channels.Describe());
            await ShotAsync(dir, "90-mainpanel-channels");
        AddPageGlassInfo(lines, "MP13", "NotificationChannelsPageHost");
        AddPageStyleInfo(lines, "MP13", "NotificationChannelsPageHost");
            await DumpTreeAsync(dir, "90-mainpanel-channels");
            Save();
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() => vm.ToggleChannelsPageCommand.Execute(null));
            await Task.Delay(300);
            try
            {
                if (hadChannels) File.WriteAllText(channelsPath, backupChannels!);
                else if (File.Exists(channelsPath)) File.Delete(channelsPath);
            }
            catch (Exception ex)
            {
                Add($"[CLEANUP] channel fixtures restore failed {ex.GetType().Name}: {ex.Message}");
            }
        }

        // ── MP10：TODO 页打开时切到另一个已知工作区：主面板保持、TODO 页重绑、仍可见 ──
        if (vm.CurrentMainPanel != MainPanel.Todo)
        {
            await Dispatcher.UIThread.InvokeAsync(() => vm.ToggleTodoPageCommand.Execute(null));
            await Task.Delay(600);
        }
        var switchBack = vm.Cwd;
        var otherWs = Path.Combine(Path.GetTempPath(), "coax-mainpanel-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(otherWs);
        var before = await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeTodoPageOf(switchBack));
        await OpenWorkspaceInProcessAsync(otherWs, null);
        var switched = await WaitAsync(() =>
            _vm is { } v && string.Equals(v.Cwd, otherWs, StringComparison.OrdinalIgnoreCase), 20000);
        await Task.Delay(800);
        var rebound = await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeTodoPageOf(otherWs));
        var leftBehind = await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeTodoPageOf(switchBack));
        var todoB = await MeasureMainPanelAsync();
        Check("MP10/workspace-rebind",
            switched && vm.CurrentMainPanel == MainPanel.Todo &&
            vm.ProbeWorkspaceAt(otherWs)?.TodoPage is not null &&
            before is { Open: true } beforePage && rebound is { Open: true } reboundPage &&
            reboundPage.Id != beforePage.Id && leftBehind is { Open: false } &&
            todoB.TodoVisible && todoB.DetailsWidth == 0 && !todoB.SplitterVisible && !todoB.DetailsVisible,
            $"cwd='{vm.Cwd}' panel={vm.CurrentMainPanel} before={before} left={leftBehind} rebound={rebound} " +
            todoB.Describe());
        await ShotAsync(dir, "90-mainpanel-workspace-rebind");
        await DumpTreeAsync(dir, "90-mainpanel-workspace-rebind");
        Save();

        // ── MP11：切回原工作区：TODO 页恢复所属 state、仍可见 ──
        await OpenWorkspaceInProcessAsync(switchBack, null);
        var backAgain = await WaitAsync(() =>
            _vm is { } v && string.Equals(v.Cwd, switchBack, StringComparison.OrdinalIgnoreCase), 20000);
        await Task.Delay(800);
        var restoredPage = await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeTodoPageOf(switchBack));
        var otherPage = await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeTodoPageOf(otherWs));
        var todoBack = await MeasureMainPanelAsync();
        Check("MP11/workspace-restore",
            backAgain && vm.CurrentMainPanel == MainPanel.Todo &&
            before is { } originalPage && restoredPage is { Open: true } restoredState &&
            restoredState.Id == originalPage.Id && otherPage is { Open: false } &&
            todoBack.TodoVisible && todoBack.DetailsWidth == 0 && !todoBack.SplitterVisible && !todoBack.DetailsVisible,
            $"cwd='{vm.Cwd}' panel={vm.CurrentMainPanel} restored={restoredPage} other={otherPage} " +
            todoBack.Describe());
        await ShotAsync(dir, "90-mainpanel-workspace-restore");
        await DumpTreeAsync(dir, "90-mainpanel-workspace-restore");
        Save();
        try { WorkspaceLauncher.Forget(otherWs); } catch (Exception) { /* 注册表不可写 */ }
        try { vm.RefreshWorkspacesCommand.Execute(null); } catch (Exception) { /* 刷新失败不影响结论 */ }
        try
        {
            var full = Path.GetFullPath(otherWs);
            var tempRoot = Path.GetFullPath(Path.GetTempPath());
            if (full.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase) && Directory.Exists(full))
                Directory.Delete(full, recursive: true);
        }
        catch (Exception ex)
        {
            Add($"[CLEANUP] workspace={otherWs} delete failed {ex.GetType().Name}: {ex.Message}");
        }

        // 收尾回 Conversation 并恢复右栏偏好。
        await Dispatcher.UIThread.InvokeAsync(() => vm.ToggleTodoPageCommand.Execute(null));
        await Task.Delay(500);
        await Dispatcher.UIThread.InvokeAsync(() => { vm.DetailsOpen = true; vm.DetailsMaximized = false; });
        await Task.Delay(500);
        var final = await MeasureMainPanelAsync();
        Check("MP7/final", vm.CurrentMainPanel == MainPanel.Conversation && final.ConversationVisible &&
                          final.DetailsVisible,
            "panel=" + vm.CurrentMainPanel + " " + final.Describe());
        Save();

        // ── MP14：界面动效是 COAX 自有开关（默认开、不跟随系统），切换后写入 agents.json 的 ui.motion ──
        var motionConfig = Coax.AgentProtocol.SharedConfig.Agents.FilePath;
        var motionDefault = await Dispatcher.UIThread.InvokeAsync(() =>
            _vm is { MotionEnabled: true } && MotionPolicy.Enabled && !Classes.Contains("noMotion"));
        await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleMotionCommand.Execute(null));
        await Task.Delay(180);
        var motionOff = await Dispatcher.UIThread.InvokeAsync(() =>
            _vm is { MotionEnabled: false } && !MotionPolicy.Enabled && Classes.Contains("noMotion"));
        bool? savedOff = null;
        try
        {
            savedOff = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(motionConfig))?["ui"]?["motion"]?.GetValue<bool>();
        }
        catch (Exception) { /* 读盘失败按 null 记失败 */ }
        await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleMotionCommand.Execute(null));
        await Task.Delay(180);
        var motionBackOn = await Dispatcher.UIThread.InvokeAsync(() =>
            _vm is { MotionEnabled: true } && MotionPolicy.Enabled && !Classes.Contains("noMotion"));
        bool? savedOn = null;
        try
        {
            savedOn = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(motionConfig))?["ui"]?["motion"]?.GetValue<bool>();
        }
        catch (Exception) { /* 读盘失败按 null 记失败 */ }
        var motionOk = motionDefault && motionOff && motionBackOn && savedOff == false && savedOn == true;
        Add($"[MP14/motion] ok={motionOk} defaultOn={motionDefault} offClass={motionOff} backOn={motionBackOn} " +
            $"savedOff={savedOff} savedOn={savedOn}");
        Check("MP14/motion", motionOk, "ui.motion persistence");
        Save();

        Add($"[MP99] RESULT: {(failed == 0 ? "PASS" : "FAIL")} pass={passed} fail={failed}");
        Save();
    }

    private readonly record struct MainPanelMeasurement(
        double DetailsWidth, double CenterWidth, double PageHostWidth,
        bool SplitterVisible, bool DetailsVisible,
        bool ConversationVisible, bool TodoVisible, bool AutomationVisible, bool MailVisible,
        bool ChannelsVisible,
        int DetailsTabCount, int DetailsTab, double TitleStripHeight,
        int CaptionVisible, bool CaptionEnabled, bool CaptionHitTest, string CaptionIdOrder)
    {
        public int VisibleMainPanels => (TodoVisible ? 1 : 0) + (AutomationVisible ? 1 : 0) + (MailVisible ? 1 : 0) +
                                        (ChannelsVisible ? 1 : 0);

        public string Describe() =>
            $"details={DetailsWidth:0.#} center={CenterWidth:0.#} page={PageHostWidth:0.#} " +
            $"splitter={SplitterVisible} detailsFrame={DetailsVisible} " +
            $"conversation={ConversationVisible} todo={TodoVisible} automation={AutomationVisible} " +
            $"mail={MailVisible} channels={ChannelsVisible} " +
            $"tabs={DetailsTabCount} tab={DetailsTab} strip={TitleStripHeight:0.#} " +
            $"captions={CaptionVisible} enabled={CaptionEnabled} hit={CaptionHitTest}";
    }

    private async Task<MainPanelMeasurement> MeasureMainPanelAsync() =>
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var shell = this.FindControl<Grid>("AppShell");
            var details = shell is { ColumnDefinitions.Count: >= 4 } grid
                ? grid.ColumnDefinitions[3].ActualWidth
                : -1;
            var center = shell is { ColumnDefinitions.Count: >= 4 } grid2
                ? grid2.ColumnDefinitions[1].ActualWidth
                : -1;
            var pageHost = this.FindControl<ContentControl>("TodoPageHost") is { IsVisible: true } todoHost
                ? todoHost
                : this.FindControl<ContentControl>("AutomationPageHost") is { IsVisible: true } automationHost
                    ? automationHost
                    : this.FindControl<ContentControl>("MailPageHost") is { IsVisible: true } mailHost
                        ? mailHost
                        : this.FindControl<ContentControl>("NotificationChannelsPageHost") is { IsVisible: true } channelsHost
                            ? channelsHost
                            : null;

            // 标题条 = 页面上标记了窗口拖动区的 42px Border；没有页面时高度记为 0。
            var strip = this.GetVisualDescendants().OfType<Border>()
                .Where(b => b.IsEffectivelyVisible && WindowDragRegion.GetIsEnabled(b))
                .Select(b => b.Bounds.Height)
                .DefaultIfEmpty(0)
                .Max();

            // 当前窗口里可见的三钮：ChatHeader / DetailsFrame 的三钮随自己隐藏，页面里只留一份。
            var captionButtons = this.GetVisualDescendants().OfType<Button>()
                .Where(b => b.IsEffectivelyVisible && CaptionIds.Contains(AutomationProperties.GetAutomationId(b)))
                .ToList();
            var close = captionButtons.FirstOrDefault(b => AutomationProperties.GetAutomationId(b) == "CloseButton");

            return new MainPanelMeasurement(
                details,
                center,
                pageHost?.Bounds.Width ?? 0,
                this.FindControl<GridSplitter>("ChatSplitter")?.IsVisible == true,
                this.FindControl<Border>("DetailsFrame")?.IsVisible == true,
                this.FindControl<Grid>("ConversationPanel")?.IsVisible == true,
                this.FindControl<ContentControl>("TodoPageHost")?.IsVisible == true,
                this.FindControl<ContentControl>("AutomationPageHost")?.IsVisible == true,
                this.FindControl<ContentControl>("MailPageHost")?.IsVisible == true,
                this.FindControl<ContentControl>("NotificationChannelsPageHost")?.IsVisible == true,
                _vm?.DetailsTabs.Count ?? 0,
                _vm?.DetailsTab ?? -1,
                strip,
                captionButtons.Count,
                captionButtons.Count == CaptionIds.Length && captionButtons.All(b => b.IsEffectivelyEnabled),
                captionButtons.Count == CaptionIds.Length && captionButtons.All(HitTestHits),
                string.Join(",", captionButtons.Select(AutomationProperties.GetAutomationId)));
        });

    /// <summary>按钮中心做命中测试，返回值是否落在该按钮自身（含其子元素）上。</summary>
    private bool HitTestHits(Button button)
    {
        var center = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), this);
        if (center is not { } point) return false;
        var hit = this.InputHitTest(point) as Visual;
        while (hit is not null)
        {
            if (ReferenceEquals(hit, button)) return true;
            hit = hit.GetVisualParent();
        }
        return false;
    }
}
#endif
