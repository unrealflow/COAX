using Avalonia.Controls;
using Avalonia.Input;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

/// <summary>源代码管理页：列表、树与 Git 操作全部走 <see cref="SourceControlViewModel"/>。</summary>
public partial class SourceControlPanel : UserControl
{
    public SourceControlPanel() => InitializeComponent();

    /// <summary>提交说明框里的 Ctrl+Enter（VS Code SCM 的同款快捷键）：提交已暂存的更改。</summary>
    private void OnCommitKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || !e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;
        if (DataContext is SourceControlViewModel vm && vm.CommitCommand.CanExecute(null))
        {
            vm.CommitCommand.Execute(null);
            e.Handled = true;
        }
    }
}
