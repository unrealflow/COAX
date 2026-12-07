namespace Coax.Acp;

/// <summary>
/// 折叠三态（对齐 Grok Build 的 Collapsed / Truncated / Expanded）：
/// Collapsed 只有一行表头；Preview 显示按类型裁剪的首尾预览；Expanded 显示详情卡。
/// </summary>
public enum FoldMode
{
    Collapsed = 0,
    Preview,
    Expanded,
}

/// <summary>
/// 折叠状态机（纯函数，供桌面行模型与单测共用）：
/// 单击按 Collapsed → Preview → Expanded → Collapsed 循环；
/// 完成时只有用户没手动切换过才收回 Collapsed（Grok 的 respect_manual_folds）。
/// </summary>
public static class FoldContract
{
    /// <summary>单次切换。没有预览正文时跳过 Preview 档。</summary>
    public static FoldMode Next(FoldMode current, bool hasPreview)
    {
        return current switch
        {
            FoldMode.Collapsed => hasPreview ? FoldMode.Preview : FoldMode.Expanded,
            FoldMode.Preview => FoldMode.Expanded,
            _ => FoldMode.Collapsed,
        };
    }

    /// <summary>Read：Collapsed → Preview → Collapsed（Grok 的 Truncated，没有 Expanded 档）。</summary>
    public static FoldMode NextRead(FoldMode current) => current switch
    {
        FoldMode.Collapsed => FoldMode.Preview,
        _ => FoldMode.Collapsed,
    };

    /// <summary>其余工具：Collapsed ↔ Expanded。Preview 只作为运行中的流式态。</summary>
    public static FoldMode NextTool(FoldMode current) =>
        current == FoldMode.Collapsed ? FoldMode.Expanded : FoldMode.Collapsed;

    /// <summary>
    /// 思考：运行中 Collapsed / Preview → Expanded，Expanded → Preview；
    /// 结束后 Collapsed → Expanded，Preview / Expanded → Collapsed。
    /// </summary>
    public static FoldMode NextThought(FoldMode current, bool running) =>
        running
            ? current == FoldMode.Expanded ? FoldMode.Preview : FoldMode.Expanded
            : current == FoldMode.Collapsed ? FoldMode.Expanded : FoldMode.Collapsed;

    /// <summary>
    /// 工具完成 / 失败：Read 收回收起态；Edit / Write 失败收起；其余保持当前态
    /// （Grok 的 <c>finished_display_mode</c>，默认 respect_manual_folds=false）。
    /// </summary>
    public static FoldMode AfterToolDone(string kind, FoldMode current, bool failed) => kind switch
    {
        "read" => FoldMode.Collapsed,
        "edit" or "write" when failed => FoldMode.Collapsed,
        _ => current,
    };

    /// <summary>
    /// 思考结束：已展开的保持；其余套用会话粘性态（Ctrl+E 展开后为 Expanded）。
    /// Grok 在 respect_manual_folds 默认关闭时同样忽略手动折叠。
    /// </summary>
    public static FoldMode AfterThoughtDone(FoldMode current, FoldMode sticky) =>
        current == FoldMode.Expanded ? current : sticky;

    /// <summary>思考运行中默认显示尾部预览；结束后默认收起。</summary>
    public static FoldMode ThoughtInitial(bool isRunning) =>
        isRunning ? FoldMode.Preview : FoldMode.Collapsed;

    /// <summary>
    /// 其余通用工具（other / sent_message 等）：运行中在 Preview 与 Expanded 间切换；
    /// 结束后 Collapsed → Expanded，其余收回 Collapsed（Grok <c>tool/other.rs</c> 的 next_fold_mode）。
    /// </summary>
    public static FoldMode NextOther(FoldMode current, bool running) =>
        running
            ? current == FoldMode.Preview ? FoldMode.Expanded : FoldMode.Preview
            : current == FoldMode.Collapsed ? FoldMode.Expanded : FoldMode.Collapsed;

    /// <summary>
    /// 折叠目标态（Grok 的 <c>collapse_mode</c>）：默认 Collapsed；
    /// other / sent_message 运行中停在 Preview，与它们的运行中默认显示一致。
    /// </summary>
    public static FoldMode CollapseTarget(string kind, bool running) => kind switch
    {
        "other" or "sent_message" => running ? FoldMode.Preview : FoldMode.Collapsed,
        _ => FoldMode.Collapsed,
    };

    /// <summary>思考的折叠目标态：运行中收到 Preview，已结束收到 Collapsed。</summary>
    public static FoldMode ThoughtCollapseTarget(bool running) =>
        running ? FoldMode.Preview : FoldMode.Collapsed;
}