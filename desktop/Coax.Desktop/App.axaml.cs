using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;
using Coax.Desktop.Views;

namespace Coax.Desktop;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        // 先把默认色板写进资源，样式里的 DynamicResource 才有值可解析；
        // 主题包随后在视图模型构造时覆盖同一批键。
        CoaxPalette.Fallback.Apply(this);

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new MainWindow
            {
                DataContext = new MainWindowViewModel(Program.StartupCwd, Program.AutoRunPrompt),
            };
            Program.ScheduleExit();
        }

        base.OnFrameworkInitializationCompleted();
    }
}
