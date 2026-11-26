using CommunityToolkit.Mvvm.ComponentModel;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// 页签行的运行态标记：agent 运行记录页在有条目正在跑时点亮页签条上的小圆点
/// （与左栏会话标签的 <c>tabBusyDot</c> 同一套视觉）。
/// 形状属于「页签行」这一模型，与页签定义分文件维护，避免把两种职责挤在同一份声明里。
/// </summary>
public sealed partial class DetailsTabRow
{
    [ObservableProperty]
    private bool _isBusy;
}
