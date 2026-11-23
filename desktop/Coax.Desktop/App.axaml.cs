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
        // 主题包随后在视图模型构造时覆盖同一批键。
        CoaxPalette.Fallback.Apply(this);

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // 没有 --cwd 时恢复上次退出时的工作区（S8）；路径失效由视图模型回退默认目录。
            var cwd = Program.StartupCwd;
            if (string.IsNullOrWhiteSpace(cwd))
            {
                cwd = LayoutStore.Load().ActiveWorkspace;
            }

            // 窗口先建、先显示；VM（会话池 / 主题 / 面板状态）等到 Opened 之后再构造。
            // 空 DataContext 期间由窗口的 StartupVeil 盖住，用户看到的是品牌 + 载入提示，
            // 不会看到未绑定数据的半成品布局。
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

        base.OnFrameworkInitializationCompleted();
        StartTrace.Mark("framework.completed");
    }
}
