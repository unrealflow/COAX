using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;
using Coax.Desktop.Views;

namespace Coax.Desktop;

public partial class App : Application
{
    public override void Initialize()
    {
        StartTrace.Mark("app.init.begin");
        AvaloniaXamlLoader.Load(this);
        StartTrace.Mark("app.xaml.loaded");
    }

    public override void OnFrameworkInitializationCompleted()
    {
        StartTrace.Mark("app.framework.begin");
        // 先把默认色板写进资源，样式里的 DynamicResource 才有值可解析；
        // 主题与字体随后在窗口创建前覆盖同一批键（P1）：没有窗口树时写键不触发重解析。
        CoaxPalette.Fallback.Apply(this);
        ShellTheme.Shared.PrimeBeforeWindow();
        CoaxFonts.Apply(this, CoaxFonts.ReadSpec());
        StartTrace.Mark("startup.primitives.ready");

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
            window.Opened += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                StartTrace.Mark("vm.ctor.begin");
                var vm = new MainWindowViewModel(cwd, Program.AutoRunPrompt);
                StartTrace.Mark("vm.ctor.done");
                window.AttachViewModel(vm);
            }, Avalonia.Threading.DispatcherPriority.Background);
            Program.ScheduleExit();
        }

        StartTrace.Mark("framework.show.begin");
        base.OnFrameworkInitializationCompleted();
        StartTrace.Mark("framework.completed");
    }
}
