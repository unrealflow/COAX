using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;

namespace Coax.Desktop.Controls;

/// <summary>
/// X-06：行内危险操作确认条（TODO / 自动化任务 / 通知渠道共用）。
/// 只负责呈现与焦点约束；是否已删除由页面 ViewModel 在确认命令里决定。
/// </summary>
public partial class InlineConfirmBar : UserControl
{
    public static readonly StyledProperty<string?> MessageProperty =
        AvaloniaProperty.Register<InlineConfirmBar, string?>(nameof(Message));

    public static readonly StyledProperty<string?> ConfirmTextProperty =
        AvaloniaProperty.Register<InlineConfirmBar, string?>(nameof(ConfirmText), "Delete");

    public static readonly StyledProperty<ICommand?> ConfirmCommandProperty =
        AvaloniaProperty.Register<InlineConfirmBar, ICommand?>(nameof(ConfirmCommand));

    public static readonly StyledProperty<ICommand?> CancelCommandProperty =
        AvaloniaProperty.Register<InlineConfirmBar, ICommand?>(nameof(CancelCommand));

    public InlineConfirmBar() => InitializeComponent();

    public string? Message
    {
        get => GetValue(MessageProperty);
        set => SetValue(MessageProperty, value);
    }

    public string? ConfirmText
    {
        get => GetValue(ConfirmTextProperty);
        set => SetValue(ConfirmTextProperty, value);
    }

    public ICommand? ConfirmCommand
    {
        get => GetValue(ConfirmCommandProperty);
        set => SetValue(ConfirmCommandProperty, value);
    }

    public ICommand? CancelCommand
    {
        get => GetValue(CancelCommandProperty);
        set => SetValue(CancelCommandProperty, value);
    }
}
