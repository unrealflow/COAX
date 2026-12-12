namespace Coax.Desktop.Views;

/// <summary>
/// F5：CLI 的 goto 落点。在 UI 线程上执行、不切前台：激活会话、打开文件或切页签。
/// click 的单一实现是 <c>UiActionRouter</c> / <c>UiInputSimulator</c>。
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

}
