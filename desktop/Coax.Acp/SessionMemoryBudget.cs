namespace Coax.Acp;

/// <summary>
/// 每会话内存预算的唯一来源（2026-12-08 内存对照 P4 / §4 建议 3）。
/// <para>
/// 统一降级顺序：<b>行对象先裁</b>（渲染窗口 → 磁盘档案）→ <b>进程字节租约超限继续裁</b>
/// （<see cref="PerSessionReservedBytes"/>）→ <b>工具正文落盘</b> → <b>摘要</b>
/// （第三态由 <c>SessionRuntime.CompactionSummary</c> 维护，上限见 <see cref="SummaryChars"/>）。
/// 各层预算由这里给出，避免「行 120 万字符 / 档案 150 万 / 回放 100 万」各写各的。
/// </para>
/// </summary>
public static class SessionMemoryBudget
{
    /// <summary>前台会话保留的行数：400 行覆盖首屏回顾，也让单会话对象图留在低位。</summary>
    public const int LiveRows = 400;

    /// <summary>切到后台会话保留的行数（与前台同值：超过前台上限的行本来就会被裁掉）。</summary>
    public const int InactiveRows = LiveRows;

    /// <summary>前台会话正文总字符预算。</summary>
    public const long LiveChars = 1_200_000;

    /// <summary>单行正文上限。</summary>
    public const int RowChars = 40_000;

    /// <summary>工具正文内联段上限（再多也保留，内联只截断）。</summary>
    public const int ToolBodyChars = 64_000;

    /// <summary>工具正文在内存里直接持有的字符上限；更大落盘。</summary>
    public const int ToolOutputMemoryChars = 8 * 1024 * 1024;

    /// <summary>工具正文落盘后预览片段的首 / 尾字符预算。</summary>
    public const int ToolOutputPreviewChars = 16 * 1024;

    /// <summary>
    /// 会话内所有工具正文在内存里直接持有的字符合计上限。
    /// 单个工具正文在 8M 字符以内都留在内存；多个工具叠加超过这里时，从最旧的行开始强制落盘。
    /// </summary>
    public const int ToolOutputSessionChars = 8 * 1024 * 1024;

    /// <summary>待应用更新队列的内存软上限（UTF-16 字节）：超过后把积压落到磁盘。</summary>
    public const long PendingUpdateSoftBytes = 8L * 1024 * 1024;

    /// <summary>待应用更新队列的总积压硬上限（UTF-16 字节）：超过后入队方短暂等待消费方。</summary>
    public const long PendingUpdateHardBytes = 6L * 1024 * 1024;

    /// <summary>会话记录层保留的条目上限。</summary>
    public const int TranscriptEntries = 2_000;

    /// <summary>会话记录层正文总量上限（字符）。</summary>
    public const long TranscriptChars = 1_000_000;

    /// <summary>磁盘档案保留的行数（档案不再占托管堆，只索引段文件）。</summary>
    public const int ArchiveRows = 4_000;

    /// <summary>磁盘档案单个段文件的行数：回收与回读都以段为粒度。</summary>
    public const int ArchiveSegmentRows = 128;

    /// <summary>磁盘档案单个段文件的正文预算：大行也能按段淘汰，不会一个段顶满总预算。</summary>
    public const long ArchiveSegmentChars = 256_000;

    /// <summary>磁盘档案保留的正文字符总量。</summary>
    public const long ArchiveChars = 1_500_000;

    /// <summary>压缩摘要（第三态）的正文上限：只保留早期请求片段与工具计数。</summary>
    public const int SummaryChars = 1_000;

    /// <summary>
    /// 持久会话日志（磁盘投影）保留的行数。日志不占托管堆，上限只约束磁盘；
    /// 超出后从最旧段开始删，当前窗口之前的极早历史会随之淘汰。
    /// </summary>
    public const int JournalRows = 20_000;

    /// <summary>持久会话日志保留的正文字符总量（磁盘）。</summary>
    public const long JournalChars = 8_000_000;

    /// <summary>持久会话日志单段行数：读取按段，同一段只打开一次。</summary>
    public const int JournalSegmentRows = 256;

    /// <summary>持久会话日志单段字符预算。</summary>
    public const long JournalSegmentChars = 512_000;

    /// <summary>
    /// 档案写链待写快照的行数上限：与档案自身行数上限同值，写链积压永远不会超过
    /// 「档案本来允许保留的量」；慢盘时超出即丢弃最新快照，避免无界积压。
    /// </summary>
    public const int ArchivePendingRows = ArchiveRows;

    /// <summary>档案写链待写快照的正文上限（字符）；与档案正文字符上限同值。</summary>
    public const long ArchivePendingChars = ArchiveChars;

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