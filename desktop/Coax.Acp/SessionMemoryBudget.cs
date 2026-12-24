namespace Coax.Acp;

/// <summary>
/// 每会话内存预算的唯一来源（2026-12-08 内存对照 P4 / §4 建议 3）。
/// <para>
/// 统一降级顺序：<b>行对象先裁</b>（渲染窗口）→ <b>进程字节租约超限继续裁</b>
/// （<see cref="PerSessionReservedBytes"/>）→ <b>工具正文落盘</b> → <b>摘要</b>
/// （第三态由 <c>SessionRuntime.CompactionSummary</c> 维护，上限见 <see cref="SummaryChars"/>）。
/// 历史正文只有 Grok 的 <c>updates.jsonl</c> 一份，被裁的行不再另存。
/// </para>
/// </summary>
public static class SessionMemoryBudget
{
    /// <summary>前台会话保留的行数：400 行覆盖首屏回顾，也让单会话对象图留在低位。</summary>
    public const int LiveRows = 400;

    /// <summary>
    /// 切到后台会话保留的行数：受保护前缀（折叠底 / 已展开页）使实际下限不低于 LiveRows，
    /// 单设 200 行是死常量；与前台保持一致，避免误导。
    /// </summary>
    public const int InactiveRows = LiveRows;

    /// <summary>前台会话正文总字符预算。</summary>
    public const long LiveChars = 1_200_000;

    /// <summary>单行正文上限。</summary>
    public const int RowChars = 96_000;

    /// <summary>工具正文内联段上限（再多也保留，内联只截断）。</summary>
    public const int ToolBodyChars = 64_000;

    /// <summary>
    /// 工具正文在内存里直接持有的字符上限；更大落盘，只留首尾预览。
    /// 128K 高于落盘后的稳态构成（≤64K 内联展示段 + 2×16K 预览 ≈ 96K 字符）；
    /// 降到 64K 会让 64–96K 的正文在落盘后反而多付一份内联段。
    /// </summary>
    public const int ToolOutputMemoryChars = 128 * 1024;

    /// <summary>工具正文落盘后预览片段的首 / 尾字符预算。</summary>
    public const int ToolOutputPreviewChars = 16 * 1024;

    /// <summary>
    /// 会话内所有工具正文在内存里直接持有的字符合计上限。
    /// 单行默认超过 <see cref="ToolOutputMemoryChars"/> 即落盘；多个工具叠加超过这里时，
    /// 从最旧的行开始强制落盘。
    /// </summary>
    public const int ToolOutputSessionChars = 8 * 1024 * 1024;

    /// <summary>待应用更新队列的内存溢出阈值（UTF-16 字节）：超过后把积压落到磁盘（先于背压触发）。</summary>
    public const long PendingUpdateSoftBytes = 6L * 1024 * 1024;

    /// <summary>待应用更新队列的总积压硬上限（UTF-16 字节）：超过后入队方短暂等待消费方。</summary>
    public const long PendingUpdateHardBytes = 8L * 1024 * 1024;

    /// <summary>会话记录层保留的条目上限。</summary>
    public const int TranscriptEntries = 2_000;

    /// <summary>会话记录层正文总量上限（字符）。</summary>
    public const long TranscriptChars = 1_000_000;

    /// <summary>压缩摘要（第三态）的正文上限：只保留早期请求片段与工具计数。</summary>
    public const int SummaryChars = 1_000;

    /// <summary>每个终端的回滚行数。</summary>
    public const int TerminalScrollback = 5_000;

    /// <summary>每个终端的回滚正文字节预算。</summary>
    public const long TerminalBytes = 24L * 1024 * 1024;

    /// <summary>图片共享缓存条目上限。</summary>
    public const int ImageCacheEntries = 10;

    /// <summary>图片共享缓存解码后像素字节上限（硬上限：无租约可淘汰时拒收新图）。</summary>
    public const long ImageCacheBytes = 16L * 1024 * 1024;

    /// <summary>单张图片文件字节上限。</summary>
    public const long ImageFileBytes = 16L * 1024 * 1024;

    /// <summary>单会话向进程额度租约预占的字节数；6 会话约 192 MiB。</summary>
    public const long PerSessionReservedBytes = 32L * 1024 * 1024;

    /// <summary>
    /// 保留但未实现渲染的行：视图模型字段 / 集合外壳的每行估算。
    /// 已实现渲染的行按 <see cref="RowRenderBytes"/> 另计，避免把「离屏行」也按布局树大小放大。
    /// </summary>
    public const long RowObjectBytes = 4L * 1024;

    /// <summary>
    /// 已实现渲染的行（控件 / 文本布局 / 样式）的每行估算：设计文档实测 663 行 ≈ 42 MiB 托管堆，
    /// 约 63 KiB／行；离屏行不保留这部分布局树。
    /// </summary>
    public const long RowRenderBytes = 63L * 1024;

    /// <summary>
    /// 单个 Worker 进程的字节租约。Worker 是独立进程、内存由它自己管理，
    /// 客户端只能按进程数预占一份上限，并在额度不足时和 primary 一样拒绝启动。
    /// </summary>
    public const long WorkerReservedBytes = 16L * 1024 * 1024;

    /// <summary>客户端级会话内存租约总上限。</summary>
    public const long ProcessReservedBytes = 256L * 1024 * 1024;
}