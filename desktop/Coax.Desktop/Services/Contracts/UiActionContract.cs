namespace Coax.Desktop.Services.Contracts;

/// <summary>
/// UI 远程操作面（2026-12-11 设计，2026-12-12 落地）：六个动作与观察模式的固定名字。
/// 只登记名字与风险级别；参数解析在 <c>Services/Ui/UiActionRouter</c>。
/// </summary>
public static class UiActionContract
{
    public const string Tool = "ui";

    public const string Tree = "ui.tree";
    public const string Click = "ui.click";
    public const string Type = "ui.type";
    public const string Key = "ui.key";
    public const string Scroll = "ui.scroll";
    public const string Drag = "ui.drag";

    public static readonly IReadOnlyList<string> Actions = [Tree, Click, Type, Key, Scroll, Drag];

    public static readonly IReadOnlyList<string> WriteActions = [Click, Type, Key, Drag];

    public const string ObserveNone = "none";
    public const string ObserveSummary = "summary";
    public const string ObserveDelta = "delta";
    public const string ObservePatch = "patch";

    public static readonly IReadOnlyList<string> ObserveModes =
        [ObserveNone, ObserveSummary, ObserveDelta, ObservePatch];

    public static bool IsWrite(string action) =>
        WriteActions.Contains(action, StringComparer.Ordinal);

    /// <summary>Targets whose id or label hits these words require an explicit confirm (§7).
    /// 中英文都列：界面文案英文化后，菜单项的 label 只剩英文，危险门不能只认中文。</summary>
    public static readonly IReadOnlyList<string> DangerousWords =
    [
        "删除", "delete", "推送", "push", "强制", "force", "撤销", "undo", "退出", "quit",
        "关闭窗口", "close", "回收站", "recycle", "trash",
    ];

    /// <summary>Danger classification shared by the router and the contract tests.</summary>
    public static bool IsDangerousText(string id, string? label)
    {
        var text = (id + "\n" + label).ToLowerInvariant();
        return DangerousWords.Any(word =>
            text.Contains(word.ToLowerInvariant(), StringComparison.Ordinal));
    }
}
