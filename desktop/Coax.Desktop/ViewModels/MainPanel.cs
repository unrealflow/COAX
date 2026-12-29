namespace Coax.Desktop.ViewModels;

/// <summary>
/// 主区同一时刻只有一个面板（面板路由文档 §5.1）：会话 / TODO / 自动化任务 / 通知渠道 / 邮箱。
/// 窗口级选择，不写盘；重启回到 <see cref="Conversation"/>。
/// </summary>
public enum MainPanel
{
    Conversation,
    Todo,
    Automation,
    Channels,
    Mail,
}
