using System.Collections.Generic;

namespace Coax.Desktop.Services;

/// <summary>
/// 流式追加时的块复用判定：解析器保留前缀块的实例身份，尾部未封口段落会换成新实例。
/// 只有前后两次解析里引用相同的块才能沿用旧的 InlineModel；尾部及其后一律重建。
/// </summary>
internal static class MarkdownAppendPolicy
{
    /// <summary>返回 <paramref name="current"/> 中可与 <paramref name="built"/> 逐项对齐的稳定前缀长度。</summary>
    public static int StablePrefixCount(IReadOnlyList<MdBlock>? built, IReadOnlyList<MdBlock> current)
    {
        if (built is null || built.Count == 0 || current.Count == 0) return 0;
        var limit = System.Math.Min(built.Count, current.Count);
        var i = 0;
        while (i < limit && ReferenceEquals(built[i], current[i])) i++;
        return i;
    }
}
