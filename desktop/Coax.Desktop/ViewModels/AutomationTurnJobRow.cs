namespace Coax.Desktop.ViewModels;

/// <summary>Chat 顶栏 Automation 闪电弹层里的一行：当前工作区生效的已启用主回合后任务。</summary>
public sealed class AutomationTurnJobRow
{
    public AutomationTurnJobRow(string title, string meta, string tip)
    {
        Title = title;
        Meta = meta;
        Tip = tip;
    }

    public string Title { get; }

    public string Meta { get; }

    public string Tip { get; }
}
