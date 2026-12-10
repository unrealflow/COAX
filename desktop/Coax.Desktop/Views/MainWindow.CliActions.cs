using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Coax.Desktop.Views;

/// <summary>
/// F5：CLI 的 goto / click 落点。两者都在 UI 线程上执行、不切前台：
/// goto 激活会话或打开文件；click 按控件名走一次按钮点击或指针按下 / 抬起。
/// </summary>
public partial class MainWindow
{
    private void GoToFromCli(string kind, string id)
    {
        if (_vm is null) return;
        switch (kind)
        {
            case "file":
                _vm.CliOpenFile(id);
                break;
            case "workspace":
                _vm.OpenWorkspaceCommand.Execute(_vm.Workspaces.FirstOrDefault(w =>
                    string.Equals(w.Path, id, StringComparison.OrdinalIgnoreCase)));
                break;
            case "tab":
                _vm.DetailsTab = int.TryParse(id, out var tab) ? tab : _vm.DetailsTab;
                break;
            default:
                _vm.CliActivateSession(id);
                break;
        }
    }

    private bool ClickControlFromCli(string target)
    {
        if (FindNamed<Control>(target) is not { } control) return false;
        if (control is Button button)
        {
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            return true;
        }

        var center = control.TranslatePoint(
            new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), this);
        if (center is not { } point) return false;
        var pointer = new Pointer(0, PointerType.Mouse, true);
        var stamp = (ulong)Environment.TickCount64;
        control.RaiseEvent(new PointerPressedEventArgs(control, pointer, this, point, stamp,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
            KeyModifiers.None));
        control.RaiseEvent(new PointerReleasedEventArgs(control, pointer, this, point, stamp,
            new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
            KeyModifiers.None, MouseButton.Left));
        return true;
    }
}
