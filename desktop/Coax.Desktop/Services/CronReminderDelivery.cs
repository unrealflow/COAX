namespace Coax.Desktop.Services;

/// <summary>
/// 提醒投递只需要这几个字段：面板行实现它，回归时也可以用桩。
/// </summary>
public interface ICronReminder
{
    string JobId { get; }

    string Title { get; }

    string Prompt { get; }

    /// <summary>提示词确实被填进了输入框。</summary>
    bool Applied { get; set; }

    /// <summary>已经随切回工作区展示过（有草稿时只是展示，不算填入）。</summary>
    bool Delivered { get; set; }
}

/// <summary>
/// 切回工作区时把到点 cron 提醒落到窗口的决策（§4 第 6 步：应用层策略从窗口 VM 抽出）。
/// 纯函数，不碰 UI：所有未展示过的提醒都算「展示过」；只有输入框为空时才把最后一条
/// 标成「填入」，有草稿时保留草稿，提醒保持待处理状态。
/// </summary>
public static class CronReminderDelivery
{
    public sealed record DeliveryPlan(
        IReadOnlyList<ICronReminder> Delivered,
        ICronReminder? Fill,
        int PreservedCount);

    public static DeliveryPlan Build(IEnumerable<ICronReminder> reminders, string draft)
    {
        var pending = reminders.Where(r => !r.Delivered).ToList();
        if (pending.Count == 0) return new DeliveryPlan([], null, 0);
        if (string.IsNullOrWhiteSpace(draft)) return new DeliveryPlan(pending, pending[^1], 0);
        return new DeliveryPlan(pending, null, pending.Count);
    }
}
