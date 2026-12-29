using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Coax.Acp;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;
using Coax.Desktop.Views;
using Microsoft.Extensions.DependencyInjection;

namespace Coax.Desktop;

public partial class App : Application
{
    /// <summary>组合根容器：进程一份。VM / 服务从这里解析，不扫描程序集。</summary>
    public static ServiceProvider Services { get; } = AppServices.Build();

    /// <summary>
    /// 折叠表头的 Click：单击就是一次 next_fold_mode（ChatACP / Grok 的表头都是 onClick 切换，
    /// 没有「先选中、再双击」的中间态）。用 Click 而非 PointerPressed，避免 Button 的类处理器
    /// 把指针事件标为已处理后收不到。
    /// 滚动锚定和折叠后的 run 重组交给主窗口：它拿得到 TranscriptScroll 与行的容器。
    /// </summary>
    private void OnFoldHeaderClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control control || control.DataContext is not { } context) return;
        // 子代理行是只读链接行（ChatACP `tool-row--subagent`）：点开工作台的旁观会话。
        if (context is ToolRow { IsSubagentLink: true } subagent)
        {
            if (TopLevel.GetTopLevel(control) is MainWindow host) host.OpenSubagentSpectator(subagent);
            return;
        }
        // edit / write 拿到路径的行是整行动作行（ChatACP `.tool-row--action`）：单击开 Diff。
        if (context is ToolRow { IsOpenActionRow: true } action)
        {
            action.OpenPathCommand.Execute(null);
            return;
        }
        if (TopLevel.GetTopLevel(control) is MainWindow window)
        {
            window.ToggleRowFold(context);
            return;
        }
        // 独立窗口 / 设计器里没有主窗口：只切状态，不做滚动锚定。
        switch (context)
        {
            case ThoughtRow thought: thought.CycleFold(); break;
            case ToolRow tool: tool.CycleFold(); break;
            case ToolBatchRow batch: batch.IsOpen = !batch.IsOpen; break;
            case TruncationRow truncation: truncation.IsOpen = !truncation.IsOpen; break;
        }
    }

    /// <summary>
    /// 上下文压缩卡的表头 Click：只切本行 <see cref="CompactionRow.IsOpen"/>。
    /// 该卡不参与全局折叠 / 截断组（§4 折叠契约），因此不走 <see cref="MainWindow.ToggleRowFold"/>。
    /// </summary>
    private void OnCompactionHeaderClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: CompactionRow row }) row.IsOpen = !row.IsOpen;
    }

    /// <summary>工具行的「打开」图标：打开文件 / Diff，不触发表头折叠。</summary>
    private void OnToolPathOpen(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control { DataContext: ToolRow row }) return;
        row.OpenPathCommand.Execute(null);
        // 阻止冒泡到表头按钮：否则松手时按钮还会再抛一次 Click，把折叠一起切掉。
        e.Handled = true;
    }

    public override void Initialize()
    {
        StartTrace.Mark("app.init.begin");
        // 框架内存优化（本地 Avalonia 12.1.4 补丁）：顶层「类型 + 普通类」选择器按类延迟附加，
        // 避免每个控件为全站同类型的每条类样式各建一条 StyleInstance / DynamicResourceExpression。
        // 默认关闭以保持 Avalonia 原语义；COAX 在 UI 启动前显式开启。详见
        // docs/design/done/2026-12-17-style-frame-attribution-todo.md 与 desktop/third_party/avalonia。
        Avalonia.Styling.StyleSettings.DeferClassOnlyStyles = true;
        AvaloniaXamlLoader.Load(this);
        // 内存取证开关：去掉应用级样式（保留 Semi 控件主题），隔离「每个元素 × 每个同类选择器
        // 各建一条 StyleInstance」的成本。只在设置环境变量时生效。
        if (Environment.GetEnvironmentVariable("COAX_NO_APP_STYLES") == "1")
        {
            // 三个 StyleInclude 会被摊平成恰好是 Avalonia.Styling.Styles 的节点；SemiTheme 是
            // 它自己的子类，按精确类型过滤只摘掉应用自己的样式表，保留控件主题。
            for (var i = Styles.Count - 1; i >= 0; i--)
            {
                if (Styles[i].GetType() == typeof(Avalonia.Styling.Styles))
                    Styles.RemoveAt(i);
            }
        }
        StartTrace.Mark("app.xaml.loaded");
    }

    public override void OnFrameworkInitializationCompleted()
    {
        StartTrace.Mark("app.framework.begin");
        // 先把默认色板写进资源，样式里的 DynamicResource 才有值可解析；
        // 主题与字体随后在窗口创建前覆盖同一批键（P1）：没有窗口树时写键不触发重解析。
        CoaxPalette.Fallback.Apply(this);
        ShellTheme.Shared.PrimeBeforeWindow();
        ShellTheme.Ui = Services.GetRequiredService<IUiDispatcher>();
        CoaxFonts.Apply(this, CoaxFonts.ReadSpec());
        StartTrace.Mark("startup.primitives.ready");
        // U-05：MemoryGuard worker 的生命周期归组合根，窗口 / VM 不再自行 Start。
        Services.GetRequiredService<MemoryGuardHost>().Start();
        // B4-2：QuickOpen 索引 / 持久化由组合根显式初始化，退出路径按统一关闭顺序表 Shutdown。
        QuickOpenService.EnsureInitialized();

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // 没有 --cwd 时恢复上次退出时的工作区（S8）；路径失效由视图模型回退默认目录。
            var cwd = Program.StartupCwd;
            if (string.IsNullOrWhiteSpace(cwd))
            {
                cwd = LayoutStore.Load().ActiveWorkspace;
            }

            // 窗口先建、先显示；VM（会话池 / 主题 / 面板状态）等到 Opened 之后再构造。
            // 默认路径（P1）首帧就是三栏骨架，不需要整窗遮罩；`COAX_UI_SKELETON=0`
            // 才回到旧链路：空 DataContext 期间由 StartupVeil 盖住，VM 接管后再揭幕。
            var window = new MainWindow();
            desktop.MainWindow = window;
            StartTrace.Mark("window.created");
            // Opened 每次 Show() 都会再发（托盘恢复、第二实例转发），VM 只能在首次显示后接管一次；
            // 否则窗口只是隐藏后再显示，也会再建一份完整 VM 并把窗口 DataContext 换掉，
            // 覆盖层模板里已绑定的浮层仍指向旧 VM，状态栏按钮点击后浮层不出现。
            var vmAttached = false;
            window.Opened += (_, _) =>
            {
                if (vmAttached) return;
                vmAttached = true;
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    StartTrace.Mark("vm.ctor.begin");
                    var vm = Services.GetRequiredService<MainViewModelFactory>().Create(cwd, Program.AutoRunPrompt);
                    StartTrace.Mark("vm.ctor.done");
                    window.AttachViewModel(vm);
                    // 邮箱派发消费：接 Coax.MailService 的 mail_events_next，服务不在时只等不抛。
                    // 收信轮询在服务进程内；COAX_MAIL_DISABLE=1 可关闭消费循环。
                    Coax.Desktop.Services.Mail.MailInboxHost.Start();
                }, Avalonia.Threading.DispatcherPriority.Background);
            };
            Program.ScheduleExit();
        }

        StartTrace.Mark("framework.show.begin");
        base.OnFrameworkInitializationCompleted();
        StartTrace.Mark("framework.completed");
    }
}
